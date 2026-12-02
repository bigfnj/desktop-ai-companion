using AgentBroker.Core;
using AgentBroker.CodexDesktopAdapter;
using Microsoft.AspNetCore.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentBroker.Worker.Adapters;

// Lane 1109-q (AgentBroker 1.10.9, DESIGN revision 2): Codex chats are addressed by the engine's writer locks and woken by
// running the holder engine's own codex.exe "queue" command through lane V's verified, held image. This adapter owns
// discovery, eligibility, grants, the delivery gates and the receipt mapping; every Windows fact about images, the bridge and
// the child process comes through CodexQueueContracts.cs (lane V's), never from here. Nothing here starts a process.
//
// The store side the adapter reads (production: BrokerStore, through CodexQueueStoreView).
internal interface ICodexQueueStoreView
{
    // A7: action runs under the same lock acknowledgement and settlement take, only while the claim is current.
    bool RunIfClaimCurrent(DeliveryClaim claim, Action action);
    bool IsListening(SessionAddress address);
    // DESIGN 2.3: a recent, unacknowledged wake of this thread on any incarnation, other than the message being attempted.
    bool HasOutstandingWake(Guid brokerId, Guid thread, Guid attemptedMessage, DateTimeOffset since);
    void AppendEvent(JsonObject line);
}

internal sealed class CodexQueueStoreView(BrokerStore store) : ICodexQueueStoreView
{
    public bool RunIfClaimCurrent(DeliveryClaim claim, Action action) => store.RunIfClaimCurrent(claim, action);
    public bool IsListening(SessionAddress address) => store.IsListening(address);
    public bool HasOutstandingWake(Guid brokerId, Guid thread, Guid attemptedMessage, DateTimeOffset since)
    {
        string session = CodexQueueAdapter.SessionIdOf(thread);
        return store.AnyReceipt(receipt => receipt.Message.Recipient.BrokerId == brokerId &&
            receipt.Message.Recipient.SessionId == session && receipt.Message.Id != attemptedMessage &&
            receipt.UpdatedAt > since && CodexQueueAdapter.Outstanding(receipt.Status, receipt.Reason));
    }
    public void AppendEvent(JsonObject line) => store.AppendEvent(line);
}

// Lane V's reason codes this lane acts on, in one place (A13, A15). ImageSide: the AcquireAsync refusals the pane and the
// events name as they are; any other refusal reads image_unverified.
internal static class CodexLaneVReasons
{
    internal const string WorkerElevated = "worker_elevated";
    internal const string WorkerElevationUnknown = "worker_elevation_unknown";
    internal const string ImageCheckBusy = "image_check_busy";
    internal const string HomeUnverified = "home_unverified";
    internal const string WorkingDirectoryUnverified = "working_directory_unverified";
    internal const string WorkerImageUnverified = "worker_image_unverified";
    internal static readonly string[] ImageSide = ["image_mismatch_or_gone", "image_identity_unavailable", "preflight_busy", ImageCheckBusy,
        WorkerElevated, WorkerElevationUnknown, HomeUnverified, WorkingDirectoryUnverified];

    // Only these new fixed reasons can reach the pane or wake event. Never display an exception message.
    internal static string? ImageFailureText(string? reason) => reason switch
    {
        "image_check_timeout" => "check timed out",
        "image_check_cancelled" => "check cancelled",
        "image_process_open_failed" => "process open failed",
        "image_process_query_failed" => "process details unavailable",
        "image_file_in_use" => "program file in use",
        "image_file_access_denied" => "program file access denied",
        "image_file_not_found" => "program file not found",
        "image_file_open_failed" => "program file open failed",
        "image_held_path_failed" => "program path not verified",
        "image_comparison_unavailable" => "file comparison unavailable",
        "image_comparison_unsupported" => "file comparison unsupported",
        "image_comparison_denied" => "file comparison denied",
        "image_comparison_failed" => "file comparison failed",
        "image_signature_check_failed" => "signature check failed",
        "image_check_failed" => "unexpected check failure",
        // Lane elevwake (R4): an elevated engine is a wake target now; only elevation that cannot be read is a cause, and it
        // is named as that, never as "process open failed".
        CodexEngineImage.EngineElevationUnknown => "administrator status unknown",
        CodexEngineImage.ParentElevationUnknown => "VS Code administrator status unknown",
        "image_section_unavailable" => "running program details unavailable",
        "image_section_mismatch" => "running program differs from its file",
        "image_changed_after_start" => "program file changed after start",
        _ => null
    };
}

// One call's verified identity (DESIGN 1.5.2, D8): never stored, never reused for another call.
internal sealed record CodexCallIdentity(Guid Thread, CodexEnrollmentRoute Route, string Result, string HomeLabel,
    CodexQueueTarget? Target, SessionAddress? Address)
{
    public bool Verified => Route != CodexEnrollmentRoute.None && Target is not null && Address is not null;
}

internal sealed class CodexQueueAdapter : ILocalAgentAdapter
{
    internal const string IncarnationTag = "codex-queue-v1";
    // HttpContext.Items key of one call's CodexCallIdentity (set by McpActivityFilters.CallTool, read by whoami).
    internal const string CallIdentityKey = "agentbroker.codex-call-identity";
    internal const string WakeEvent = "codex_wake";
    internal const string EnrollmentEvent = "codex_enrollment";
    // DESIGN 2.3, the initial limits (D9). Caps are process-local, per worker lifetime; the outstanding rule is durable.
    internal static readonly TimeSpan OutstandingWindow = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan PerThreadSpacing = TimeSpan.FromSeconds(60);
    internal const int PerThreadHourly = 12, GlobalHourly = 30;
    internal static readonly TimeSpan AcquireBudget = TimeSpan.FromSeconds(6);
    internal static readonly TimeSpan RunLimit = TimeSpan.FromSeconds(12);
    internal static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);

    private readonly ICodexLockSource locks;
    private readonly ICodexQueueImageGate images;
    private readonly ICodexEnrollmentEvidence? evidence;
    private readonly ICodexWakeGrants grants;
    private readonly ICodexQueueStoreView? store;
    private readonly TimeProvider clock;
    private volatile bool queueWake;
    private volatile bool disposed;

    // Discovery: one pass at a time. Delivery never takes this gate.
    private readonly SemaphoreSlim gate = new(1, 1);
    // DESIGN 2.2 gate 8 and INTERFACE.md: admission to launch is serialized against grant and switch changes. Held only for the
    // synchronous part of RunNoticeAsync, never across the child's wait.
    private readonly object admission = new();
    // DESIGN 2.1: covers only the caps and the launched set, never a store call or a process.
    private readonly object accounting = new();

    private sealed record QueueRow(SessionAddress Address, Guid Thread, int HomeIndex, string Home, CodexEngine Engine,
        string? Image, bool Eligible, string? Cause, DateTimeOffset ObservedAt, int Unreached = 0);
    private volatile IReadOnlyDictionary<SessionAddress, QueueRow> rows = new Dictionary<SessionAddress, QueueRow>();
    // R4 and R6: the homes the last pass observed and the indexes whose canonical path could not be read (never a grant, a
    // target or a row's wake), published together as one object so a reader never sees one pass's homes with another's flags.
    private sealed record HomeState(IReadOnlyList<string> Homes, IReadOnlySet<int> Unverified);
    private volatile HomeState homeState = new([], new HashSet<int>());
    private readonly Dictionary<Guid, DateTimeOffset> lastObserved = [];
    private CodexLockListing? pendingPage;
    private bool startPageWithKnown;
    // DESIGN 1.5.1: the discovery-time image check, reused while the engine's PID, creation time and image path are unchanged
    // (the DiscoveryReuse shape). A refusal is never reused; a refusal at gate 7 forgets the success.
    // R4: V's AcquireAsync also verifies the target home, so a success is reused only for the same canonical home.
    private readonly record struct ImageKey(uint Pid, ulong Created, string Image, string Home);
    private readonly Dictionary<ImageKey, bool> imageReuse = [];
    private readonly object imageGate = new();
    private volatile bool discoveryCensusComplete;
    private IReadOnlyList<AdapterDiscoveryDiagnostic> diagnostics = [];
    private volatile IReadOnlyList<DiscoveryTraceRow>? lastTrace;

    private readonly HashSet<(Guid Message, Guid Admission)> launched = [];
    private readonly Dictionary<Guid, List<long>> threadLaunches = [];
    private readonly List<long> globalLaunches = [];
    // A2: codex_enrollment on a change of (thread, route, result), otherwise once per thread per hour.
    private readonly Dictionary<Guid, (CodexEnrollmentRoute Route, string Result, long At)> enrollmentWritten = [];

    internal CodexQueueAdapter(ICodexLockSource locks, ICodexQueueImageGate images, ICodexWakeGrants grants,
        ICodexQueueStoreView? store, bool queueWake, ICodexEnrollmentEvidence? evidence = null, TimeProvider? clock = null)
    {
        this.locks = locks; this.images = images; this.grants = grants; this.store = store; this.evidence = evidence;
        this.queueWake = queueWake; this.clock = clock ?? TimeProvider.System;
    }

    public string Id => "codex-native";
    public bool DiscoveryCensusComplete => discoveryCensusComplete;
    public IReadOnlyList<AdapterDiscoveryDiagnostic> DiscoveryDiagnostics => diagnostics;
    public IReadOnlyList<DiscoveryTraceRow>? LastDiscoveryTrace => lastTrace;
    internal ICodexWakeGrants Grants => grants;
    internal IReadOnlyList<string> Homes => homeState.Homes;

    // The switch. In production it is the launch argument; the module restarts the worker when it changes. Changing it goes
    // through the admission guard, so a launch boundary never sees it half changed.
    internal bool QueueWake
    {
        get => queueWake;
        set { lock (admission) queueWake = value; }
    }

    internal static string SessionIdOf(Guid thread) => "codex:" + thread.ToString("D");

    internal async Task<CodexThreadEligibility> DescribeThreadAsync(Guid thread, BrokerSession? listed, string? failure,
        string callerCheck, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            var trace = LastDiscoveryTrace?.FirstOrDefault(item => item.SessionId == SessionIdOf(thread));
            string? cause = listed is not null && rows.TryGetValue(listed.Address, out var row) ? row.Cause : null;
            bool? receive = listed?.Capabilities.HasFlag(SessionCapabilities.Receive);
            bool? wake = listed?.Capabilities.HasFlag(SessionCapabilities.WakeIdle);
            string status = (wake, cause) switch
            {
                (true, _) => "available",
                (false, "switch_off" or "stopped") => "disabled",
                (false, "desktop_gated") => "unsupported",
                (false, not null) => "unavailable",
                _ => "unknown",
            };
            return new(thread, trace?.Outcome ?? "not_observed", failure, callerCheck, listed is not null, receive, wake, status, cause);
        }
        finally { gate.Release(); }
    }

    // DESIGN 1.4 step 3 with amendment A5: first 16 bytes of
    // SHA-256("codex-queue-v1|{pid}|{creation}|{thread:D}|{HomeKey(home)}"). Stable for one engine and home across passes and
    // adapter instances; a restarted engine, or the same thread and engine in another home, is a new incarnation, so mail to one
    // home's row can never wake a chat in another. Never a router address.
    internal static Guid Incarnation(CodexEngine engine, Guid thread, string home)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(IncarnationTag + "|" + engine.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture) +
            "|" + engine.CreationFileTime.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + thread.ToString("D") +
            "|" + HomeKey(home)));
        return new Guid(digest.AsSpan(0, 16));
    }

    // A5: the one case-insensitive home identity, the grant store's (CodexWakeGrantStore compares OrdinalIgnoreCase, which is
    // ordinal comparison of the invariant upper case).
    internal static string HomeKey(string home) => home.ToUpperInvariant();

    // Amendment A1: engines compare only here, on Pid and CreationFileTime; the image path travels beside them.
    internal static bool SameEngine(CodexEngine a, CodexEngine b) => a.Pid == b.Pid && a.CreationFileTime == b.CreationFileTime;

    // DESIGN 2.3: what holds the outstanding rule. Acknowledged mail is Delivered, Held or Refused and never matches.
    internal static bool Outstanding(MessageStatus status, string? reason) =>
        status == MessageStatus.Submitted && reason == "codex_wake_queued" ||
        status == MessageStatus.Uncertain && reason is not null &&
            (reason.StartsWith("codex_wake_", StringComparison.Ordinal) || reason == "restart_during_submission");

    public async Task<IReadOnlyList<BrokerSession>> DiscoverAsync(Guid brokerId, CancellationToken token)
    {
        if (brokerId == Guid.Empty) throw new BrokerException("invalid_session", "Broker identity is required.");
        await gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            discoveryCensusComplete = false;
            var listing = pendingPage ?? locks.List(token);
            if (listing.Failure is { } listFailure) throw new AdapterDiscoveryException(DescribeFailure(listFailure));
            // Oldest observation first, never-observed first of all, so a pass cut short reaches the others next time.
            var order = listing.IsPartialPage ? PageQueryOrder(listing.Threads) :
                listing.Threads.OrderBy(thread => lastObserved.TryGetValue(thread, out var at) ? at : DateTimeOffset.MinValue).ToArray();
            if (listing.IsPartialPage) pendingPage = listing;
            var query = locks.Query(order, token);
            if (query.Failure == "codex_lock_query_failed") throw new AdapterDiscoveryException(DescribeFailure(query.Failure));
            if (listing.IsPartialPage)
            {
                var remaining = listing.Threads.Where(thread => !query.Holdings.ContainsKey(thread)).ToArray();
                pendingPage = remaining.Length == 0 ? null : listing with { Threads = remaining };
            }
            homeState = new(query.Homes.ToArray(), query.UnverifiedHomes ?? new HashSet<int>());
            var previousRows = rows;
            var now = clock.GetUtcNow();
            var previous = rows.Values.GroupBy(row => row.Thread).ToDictionary(group => group.Key, group => group.First());
            var next = new Dictionary<SessionAddress, QueueRow>();
            var sessions = new List<BrokerSession>();
            var trace = new List<DiscoveryTraceRow>();
            var causes = new Dictionary<string, int>(StringComparer.Ordinal);
            int unreached = 0;
            bool locksConclusive = true;
            foreach (var thread in order)
            {
                if (!query.Holdings.TryGetValue(thread, out var holding))
                {
                    // Not reached before the deadline: the previous row keeps its place for at most one more pass.
                    unreached++;
                    if (previous.TryGetValue(thread, out var kept) && kept.Unreached == 0)
                    {
                        var carried = kept with { Unreached = 1 };
                        next[carried.Address] = carried;
                        sessions.Add(Session(carried));
                        trace.Add(new(carried.Address.SessionId, carried.Address.Incarnation, "skipped_unreached"));
                    }
                    else trace.Add(new(SessionIdOf(thread), null, "skipped_unreached"));
                    continue;
                }
                lastObserved[thread] = now;
                if (!holding.Bound || holding.HomeIndex >= query.Homes.Count)
                {
                    // Only a verified absence of an engine holder can end an earlier busy observation.
                    locksConclusive &= !holding.Bound && holding.Reason is ("lock_missing" or "no_holder" or "foreign_holder");
                    trace.Add(new(SessionIdOf(thread), null, holding.Reason));
                    continue;
                }
                var engine = holding.Holder!;
                string home = query.Homes[holding.HomeIndex];
                var address = new SessionAddress(brokerId, SessionIdOf(thread), Incarnation(engine, thread, home));
                // R4: a home whose canonical path could not be read is never part of a grant or a target.
                string? cause = query.UnverifiedHomes?.Contains(holding.HomeIndex) == true ? CodexLaneVReasons.HomeUnverified
                    : await IneligibleAsync(thread, home, engine, holding.HolderImage, now, token);
                bool eligible = cause is null;
                // A15: a busy check is no verdict: the row keeps what the previous pass decided and no cause is counted.
                if (Busy(cause)) { eligible = previousRows.TryGetValue(address, out var before) && before.Eligible; cause = eligible ? null : cause; }
                else if (cause is not null && queueWake) causes[cause] = causes.GetValueOrDefault(cause) + 1;
                var row = new QueueRow(address, thread, holding.HomeIndex, home, engine, holding.HolderImage, eligible, cause, now);
                next[address] = row;
                sessions.Add(Session(row));
                trace.Add(new(address.SessionId, address.Incarnation, "renewed"));
            }
            // Threads no longer listed lose their observation time, so the map stays within the listing's bound.
            foreach (var gone in lastObserved.Keys.Where(thread => !listing.Threads.Contains(thread)).ToArray()) lastObserved.Remove(gone);
            // DESIGN 1.5.3 with A8: a pass that does not find an engine running deletes its automatic grants and tombstones. Only
            // from a complete engine selection, and never for an entry whose own process could not be read: a failed or cut scan
            // proves no exit, and an unreadable process keeps only its own entries (CodexWakeGrants.PruneExited).
            if (query.LiveEngines is { } live) grants.PruneExited(live, query.Unreadable ?? new HashSet<uint>());
            rows = next;
            diagnostics = Diagnostics(listing, query, causes, unreached);
            lastTrace = trace.OrderBy(row => row.SessionId, StringComparer.Ordinal).ToArray();
            discoveryCensusComplete = locksConclusive && unreached == 0 && !token.IsCancellationRequested && listing.Truncated == 0 && !listing.IsPartialPage &&
                query.Failure is null && query.LiveEngines is not null;
            return sessions;
        }
        finally { gate.Release(); }
    }

    // A large directory can contain mostly stale names. Keep refreshing recent live rows while advancing through
    // the page. Alternate who goes first so even a deadline that permits just one query serves both groups.
    private Guid[] PageQueryOrder(IReadOnlyList<Guid> page)
    {
        var known = rows.Values.OrderBy(row => row.ObservedAt).Select(row => row.Thread).ToArray();
        var fresh = page.Except(known).ToArray();
        var order = new List<Guid>(CodexLockNames.MaximumThreads);
        startPageWithKnown = !startPageWithKnown;
        var first = startPageWithKnown ? known : fresh;
        var second = startPageWithKnown ? fresh : known;
        for (int i = 0; i < Math.Max(first.Length, second.Length); i++)
        {
            if (i < first.Length && order.Count < CodexLockNames.MaximumThreads) order.Add(first[i]);
            if (i < second.Length && order.Count < CodexLockNames.MaximumThreads) order.Add(second[i]);
        }
        return order.ToArray();
    }

    private BrokerSession Session(QueueRow row) => new(row.Address,
        (row.Engine.Host == CodexEngineHost.Code ? "Codex (VS Code) " : "Codex (desktop) ") + row.Thread.ToString("N")[..8],
        Id, row.Eligible
            ? SessionCapabilities.Receive | SessionCapabilities.Reply | SessionCapabilities.WakeIdle | SessionCapabilities.NativeIdleGuard
            : SessionCapabilities.Receive | SessionCapabilities.Reply,
        SessionActivity.Unknown, clock.GetUtcNow() + Lease);

    // DESIGN 1.5.1: null when wake-eligible, else the first cause. Recomputed every pass and again at the launch boundary.
    private async Task<string?> IneligibleAsync(Guid thread, string home, CodexEngine engine, string? image, DateTimeOffset now, CancellationToken token)
    {
        if (!queueWake) return "switch_off";
        if (engine.Host != CodexEngineHost.Code) return "desktop_gated";
        if (!grants.Available) return "grants_unavailable";
        // Lane 1129-wake: no grant is needed; the owner's Stop waking is the only per-chat block.
        if (grants.IsStopped(thread, home)) return "stopped";
        if (image is null) return "image_unverified";
        var key = new ImageKey(engine.Pid, engine.CreationFileTime, image, HomeKey(home));
        lock (imageGate) if (imageReuse.ContainsKey(key)) return null;
        // The lease is disposed at once: discovery decides eligibility, never launch (INTERFACE.md: a cached discovery pass
        // cannot authorize launch). V creates no process at acquire time.
        var check = await AcquireBoundedAsync(new CodexQueueTarget(thread, home, engine, image), token);
        check.Image?.Dispose();
        if (!Busy(check.Reason)) NoteElevation(check.Image is null ? check.Reason : null);
        if (check.Image is null)
        {
            string reason = ImageCause(check.Reason);
            if (reason == "image_mismatch_or_gone") MarkSeen(imageGone, engine);
            return reason;
        }
        lock (imageGate)
        {
            if (imageReuse.Count >= 256) imageReuse.Clear();
            imageReuse[key] = true;
        }
        ClearSeen(imageGone, engine); // A9: fresh success for this engine clears its restart line at once.
        return null;
    }

    // A13: lane V refuses every image while the worker itself runs elevated (the queue child would run above the unelevated GUI
    // engine), or when it cannot tell (both confirmed by Codex).
    internal static readonly string[] WorkerElevationReasons = [CodexLaneVReasons.WorkerElevated, CodexLaneVReasons.WorkerElevationUnknown];

    // The cause a refused image is counted and written under: V's own code where the pane or events tell them apart.
    private static string ImageCause(string? reason) => reason is not null &&
        (CodexLaneVReasons.ImageSide.Contains(reason) || CodexLaneVReasons.ImageFailureText(reason) is not null)
        ? reason : "image_unverified";

    // A15: V's image_check_busy (two verifications at a time) and this adapter's own preflight bound are not verdicts.
    internal static bool Busy(string? reason) => reason is "preflight_busy" or CodexLaneVReasons.ImageCheckBusy;

    // A13: the elevation reason of the last image check that ended (worker_elevated or worker_elevation_unknown), or null, for
    // the pane's own line. Any other answer, a success included, clears it.
    internal bool WorkerElevationRefused => workerElevation is not null;
    internal string? WorkerElevation => workerElevation;
    private volatile string? workerElevation;
    // A15: lane V could not hold or match the worker's own executable, so automatic (stdio) enrolment is off for this worker's
    // lifetime. Owner grants still work. The pane says so.
    private volatile bool workerImageUnverified;
    internal bool WorkerImageUnverified => workerImageUnverified;
    private void NoteElevation(string? reason) =>
        workerElevation = reason is not null && WorkerElevationReasons.Contains(reason) ? reason : null;

    // A10: at most MaximumPreflights AcquireAsync calls outstanding, counting ones whose attempt already gave up on them. An
    // attempt waits at most AcquireBudget (or its own token); a lease that arrives after that is disposed by the continuation
    // below and never reaches a launch. The bound keeps a gate that ignores cancellation from piling up held images.
    internal const int MaximumPreflights = 2; // A15: V allows two concurrent verifications
    private int outstandingPreflights;
    internal int OutstandingPreflights => Volatile.Read(ref outstandingPreflights);

    private async Task<CodexImageCheck> AcquireBoundedAsync(CodexQueueTarget target, CancellationToken token)
    {
        if (Interlocked.Increment(ref outstandingPreflights) > MaximumPreflights)
        {
            Interlocked.Decrement(ref outstandingPreflights);
            return new(null, "preflight_busy");
        }
        Task<CodexImageCheck> acquire;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(AcquireBudget);
        try { acquire = images.AcquireAsync(target, budget.Token).AsTask(); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            Interlocked.Decrement(ref outstandingPreflights);
            return new(null, FailureReason(error));
        }
        // The count is returned when the call itself ends, however late; a late lease is disposed there.
        _ = acquire.ContinueWith(static (task, state) => Interlocked.Decrement(ref ((CodexQueueAdapter)state!).outstandingPreflights),
            this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            var result = await acquire.WaitAsync(budget.Token);
            // The inner gate sees the linked token. Only this caller can distinguish its own timeout.
            return result is { Image: null, Reason: "image_check_cancelled" } && budget.IsCancellationRequested && !token.IsCancellationRequested
                ? new(null, "image_check_timeout") : result;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            _ = acquire.ContinueWith(static task => { if (task.IsCompletedSuccessfully) task.Result.Image?.Dispose(); },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new(null, FailureReason(error));
        }

        string FailureReason(Exception error) => error switch
        {
            TimeoutException => "image_check_timeout",
            OperationCanceledException when budget.IsCancellationRequested && !token.IsCancellationRequested => "image_check_timeout",
            OperationCanceledException => "image_check_cancelled",
            _ => "image_check_failed"
        };
    }

    // A9: the actionable restart lines are per engine. Seen marks a refusal; a fresh success for the same engine clears it at
    // once (no 30-minute wait after the owner restarted); the line shows while any entry is younger than 30 minutes.
    private readonly Dictionary<(uint Pid, ulong Created), long> bridgeOutdated = [];
    private readonly Dictionary<(uint Pid, ulong Created), long> imageGone = [];
    private void MarkSeen(Dictionary<(uint Pid, ulong Created), long> seen, CodexEngine engine)
    {
        lock (seen)
        {
            if (seen.Count >= 64) seen.Remove(seen.MinBy(pair => pair.Value).Key);
            seen[(engine.Pid, engine.CreationFileTime)] = clock.GetTimestamp();
        }
    }
    private void ClearSeen(Dictionary<(uint Pid, ulong Created), long> seen, CodexEngine engine)
    {
        lock (seen) seen.Remove((engine.Pid, engine.CreationFileTime));
    }
    private bool AnyRecent(Dictionary<(uint Pid, ulong Created), long> seen)
    {
        lock (seen) return seen.Values.Any(at => clock.GetElapsedTime(at) < TimeSpan.FromMinutes(30));
    }

    private void ForgetImage(CodexEngine engine, string? image, string home)
    {
        if (image is null) return;
        lock (imageGate) imageReuse.Remove(new(engine.Pid, engine.CreationFileTime, image, HomeKey(home)));
    }

    public Task<AdapterResult> SubmitAsync(BrokerMessage message, CancellationToken token) =>
        // No claim, no launch: the claim read at gate 8 is required (DESIGN 2.2). The runtime always passes the claim.
        Task.FromResult(Deferred("codex_wake_claim_lost"));

    public async Task<AdapterResult> SubmitClaimAsync(DeliveryClaim claim, PeerSenderInfo? sender, CancellationToken token)
    {
        if (disposed) return Deferred("codex_wake_unavailable");
        var message = claim.Message;
        // Gate 1: the switch, and the row as the last pass published it.
        if (!queueWake || !rows.TryGetValue(message.Recipient, out var row) || !row.Eligible) return Deferred("codex_wake_unavailable");
        // Gate 2, defence in depth: never a second queue call for one admission of one message in this process.
        lock (accounting) if (launched.Contains((message.Id, claim.AdmissionEpoch))) return new(AdapterAdmission.Uncertain, "codex_wake_already_attempted");
        // Without the store view nothing below can be confirmed, so nothing launches.
        if (store is null) return Deferred("codex_wake_unavailable");
        // Gate 3: a reader is waiting on this row and will take the message itself.
        if (store.IsListening(message.Recipient)) return Deferred("codex_wake_reader_waiting");
        var now = clock.GetUtcNow();
        // Gate 4: the durable outstanding rule.
        if (store.HasOutstandingWake(message.Recipient.BrokerId, row.Thread, message.Id, now - OutstandingWindow))
            return Deferred("codex_wake_outstanding");
        // Gate 5: caps, a slot reserved under the accounting lock and returned if a later gate fails.
        long? slot = Reserve(row.Thread);
        if (slot is null) return Deferred("codex_wake_rate_limited");
        bool keepSlot = false;
        long started = clock.GetTimestamp();
        try
        {
            // Gate 6: a fresh observation, from which the target is built (INTERFACE.md: independently observed).
            var target = FreshTarget(row, token);
            if (target is null) return Deferred("codex_wake_not_loaded");
            // Gate 7: lane V's verified, held image, bounded (A10).
            var check = await AcquireBoundedAsync(target, token);
            if (!Busy(check.Reason)) NoteElevation(check.Image is null ? check.Reason : null);
            if (check.Image is null)
            {
                if (!Busy(check.Reason)) ForgetImage(row.Engine, row.Image, row.Home);
                if (ImageCause(check.Reason) == "image_mismatch_or_gone") MarkSeen(imageGone, row.Engine);
                var refused = Deferred(Busy(check.Reason) ? "codex_wake_preflight_busy" : "codex_wake_image_refused");
                WriteWake(message, row, refused.Reason!, "ImageRefused", ImageCause(check.Reason), null, false, started);
                return refused;
            }
            ClearSeen(imageGone, row.Engine);
            using var image = check.Image;
            Task<CodexQueueRun>? run = null;
            lock (admission)
            {
                // Gate 8, the launch boundary: switch, the owner's stop, holder and the claim, read again after the
                // expensive verification and immediately before the process is created. A token that ended while verifying
                // launches nothing: the lease is disposed by the using above.
                if (token.IsCancellationRequested) return Deferred("codex_wake_unavailable");
                if (!queueWake || !grants.IsEligible(row.Thread, target.CodexHome, target.Engine, clock.GetUtcNow()))
                    return Deferred("codex_wake_unavailable");
                var holder = FreshTarget(row, token);
                if (holder is null || !SameEngine(holder.Engine, target.Engine) || HomeKey(holder.CodexHome) != HomeKey(target.CodexHome))
                    return Deferred("codex_wake_not_loaded");
                // A7: the claim check and the synchronous decision to launch are ONE boundary with acknowledgement (the store's
                // gate, which RecordRecipientReceipt takes) and with revocation and the switch (this admission lock). Lock order:
                // admission, then the store gate, then accounting. Both are released before the child is awaited below.
                bool current = store.RunIfClaimCurrent(claim, () =>
                {
                    lock (accounting) { launched.Add((message.Id, claim.AdmissionEpoch)); if (launched.Count > 4096) launched.Clear(); }
                    keepSlot = true;
                    // INTERFACE.md: the decision to start and the creation itself complete before the task returns. A
                    // synchronous throw is after a decision V did not report: treated as possibly started.
                    try { run = image.RunNoticeAsync(RunLimit, token); }
                    catch (Exception error) when (error is not OutOfMemoryException)
                    { run = Task.FromResult(new CodexQueueRun(CodexQueueRunState.Indeterminate, null, "", false, "run_raised")); }
                });
                if (!current || run is null) return Deferred("codex_wake_claim_lost");
            }
            CodexQueueRun result;
            try { result = await run; }
            catch (Exception error) when (error is not OutOfMemoryException)
            { result = new(CodexQueueRunState.Indeterminate, null, "", false, "run_raised"); }
            var outcome = Classify(result, row.Thread);
            // NotStarted is positive evidence no queue process ran: the mail stays pullable and a later attempt may launch, so
            // this admission leaves the launched set. Its cap slot stays consumed (DESIGN 3.5).
            if (result.State == CodexQueueRunState.NotStarted) lock (accounting) launched.Remove((message.Id, claim.AdmissionEpoch));
            WriteWake(message, row, outcome.Reason!, result.State.ToString(), BoundedCode(result.Reason), result.ExitCode,
                result.State == CodexQueueRunState.Exited && result.ExitCode == 0 && !result.OutputTruncated && SuccessLine(result.StandardOutput, row.Thread),
                started);
            // StandardOutput is not kept: result goes out of scope here and nothing above copied it (lead review item 10).
            return outcome;
        }
        finally { if (!keepSlot) Release(row.Thread, slot.Value); }
    }

    // Gate 6 and 8: T's lock, in every configured home, has exactly the single holder E in exactly the row's home.
    private CodexQueueTarget? FreshTarget(QueueRow row, CancellationToken token)
    {
        CodexLockQuery query;
        try { query = locks.Query([row.Thread], token); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { return null; }
        if (!query.Holdings.TryGetValue(row.Thread, out var holding) || !holding.Bound || holding.HomeIndex >= query.Homes.Count ||
            !SameEngine(holding.Holder!, row.Engine) || holding.Holder!.Host != CodexEngineHost.Code || holding.HolderImage is null) return null;
        if (query.UnverifiedHomes?.Contains(holding.HomeIndex) == true) return null;
        string home = query.Homes[holding.HomeIndex];
        if (HomeKey(home) != HomeKey(row.Home)) return null;
        return new CodexQueueTarget(row.Thread, home, holding.Holder, holding.HolderImage);
    }

    // DESIGN 3.5 (D7). Submitted only for the exact success line for this thread; everything after a possible start is
    // Uncertain and never retried; only positive pre-start evidence defers. No branch on stderr.
    internal static AdapterResult Classify(CodexQueueRun run, Guid thread) => run.State switch
    {
        CodexQueueRunState.NotStarted => Deferred("codex_wake_not_started"),
        CodexQueueRunState.Exited when run.ExitCode is null => new(AdapterAdmission.Uncertain, "codex_wake_indeterminate"),
        CodexQueueRunState.Exited when run.ExitCode == 0 && !run.OutputTruncated && SuccessLine(run.StandardOutput, thread)
            => new(AdapterAdmission.Submitted, "codex_wake_queued"),
        CodexQueueRunState.Exited when run.ExitCode == 0 => new(AdapterAdmission.Uncertain, "codex_wake_unconfirmed"),
        CodexQueueRunState.Exited => new(AdapterAdmission.Uncertain, "codex_wake_exit_nonzero"),
        CodexQueueRunState.TimedOut => new(AdapterAdmission.Uncertain, "codex_wake_timeout"),
        _ => new(AdapterAdmission.Uncertain, "codex_wake_indeterminate"),
    };

    // Exactly "Queued message <uuid> for thread <T>." with at most one line ending after it. The message ID is a canonical
    // lowercase UUID; the thread is this target's, in "D" form.
    internal static bool SuccessLine(string? output, Guid thread)
    {
        if (output is null) return false;
        string line = output.EndsWith("\r\n", StringComparison.Ordinal) ? output[..^2] : output.EndsWith('\n') ? output[..^1] : output;
        const string prefix = "Queued message ";
        string suffix = " for thread " + thread.ToString("D") + ".";
        if (!line.StartsWith(prefix, StringComparison.Ordinal) || !line.EndsWith(suffix, StringComparison.Ordinal) ||
            line.Length != prefix.Length + 36 + suffix.Length) return false;
        string id = line.Substring(prefix.Length, 36);
        return Guid.TryParseExact(id, "D", out var parsed) && parsed != Guid.Empty && string.Equals(parsed.ToString("D"), id, StringComparison.Ordinal);
    }

    // F1: for the checks, how many threads the accounting map holds.
    internal int AccountingThreads { get { lock (accounting) return threadLaunches.Count; } }

    internal long? Reserve(Guid thread)
    {
        lock (accounting)
        {
            long now = clock.GetTimestamp();
            var hour = TimeSpan.FromHours(1);
            globalLaunches.RemoveAll(at => clock.GetElapsedTime(at, now) >= hour);
            if (globalLaunches.Count >= GlobalHourly) return null; // before any per-thread entry exists (F1)
            if (!threadLaunches.TryGetValue(thread, out var mine)) threadLaunches[thread] = mine = [];
            mine.RemoveAll(at => clock.GetElapsedTime(at, now) >= hour);
            if (globalLaunches.Count >= GlobalHourly || mine.Count >= PerThreadHourly ||
                mine.Any(at => clock.GetElapsedTime(at, now) < PerThreadSpacing)) return null;
            globalLaunches.Add(now); mine.Add(now);
            if (threadLaunches.Count > 1024)
                foreach (var pair in threadLaunches.ToArray())
                {
                    pair.Value.RemoveAll(at => clock.GetElapsedTime(at, now) >= hour);
                    if (pair.Value.Count == 0) threadLaunches.Remove(pair.Key);
                }
            return now;
        }
    }

    private void Release(Guid thread, long slot)
    {
        lock (accounting)
        {
            globalLaunches.Remove(slot);
            if (threadLaunches.TryGetValue(thread, out var mine)) mine.Remove(slot);
        }
    }

    // ---- enrollment (DESIGN 1.5.2 and 1.5.4; INTERFACE.md "Enrollment") ----

    // Pure: params._meta.threadId as a canonical, non-empty, lowercase "D" UUID, or null. Only the metadata object of the
    // current call is read; arguments, declarations and headers never stand in (D2, D3, D8).
    internal static Guid? MetadataThread(JsonObject? meta)
    {
        if (meta is null || !meta.TryGetPropertyValue("threadId", out var node) || node is not JsonValue value ||
            !value.TryGetValue<string>(out var text) || text is null || text.Length != 36 ||
            !Guid.TryParseExact(text, "D", out var thread) || thread == Guid.Empty ||
            !string.Equals(thread.ToString("D"), text, StringComparison.Ordinal)) return null;
        return thread;
    }

    // Per call: a fresh holder observation for T, the target built from it, and lane V's evidence. Never throws.
    internal CodexCallIdentity VerifyCall(HttpContext request, Guid brokerId, Guid thread, CancellationToken stop, bool reportOnly = false)
    {
        CodexCallIdentity Refused(string reason, string home = "unknown") => new(thread, CodexEnrollmentRoute.None, reason, home, null, null);
        if (disposed || evidence is null) return Refused("caller_unresolved");
        CodexLockQuery query;
        try { query = locks.Query([thread], stop); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { return Refused("holder_mismatch"); }
        if (!query.Holdings.TryGetValue(thread, out var holding) || !holding.Bound || holding.HomeIndex >= query.Homes.Count)
            // "unknown": no lock names this thread as held, so A9's bound on unknown-thread diagnostics applies to its event.
            return Refused(holding?.Reason == "ambiguous_homes" ? "home_ambiguous" : "holder_mismatch", "unknown");
        string label = holding.HomeIndex == 0 ? "default" : "additional";
        if (query.UnverifiedHomes?.Contains(holding.HomeIndex) == true) return Refused(CodexLaneVReasons.HomeUnverified, label);
        if (holding.Holder!.Host != CodexEngineHost.Code) return Refused("not_vscode_engine", label);
        if (holding.HolderImage is null) return Refused("holder_mismatch", label);
        var target = new CodexQueueTarget(thread, query.Homes[holding.HomeIndex], holding.Holder, holding.HolderImage);
        CodexEnrollmentCheck check;
        try { check = evidence.Check(request, brokerId, thread, target, stop) ?? new(CodexEnrollmentRoute.None, "caller_unresolved"); }
        catch (Exception error) when (error is not OutOfMemoryException) { check = new(CodexEnrollmentRoute.None, "caller_unresolved"); }
        // A6: a route is never enough by itself. Only DirectHttp or StdioBridge WITH "ok" (V's evidence, which includes the
        // holder's verified signed running image for this call) identifies the caller; a route with any other reason is refused.
        if (check.Route is not (CodexEnrollmentRoute.DirectHttp or CodexEnrollmentRoute.StdioBridge) || check.Reason != "ok")
        {
            string reason = check.Route == CodexEnrollmentRoute.None ? BoundedCode(check.Reason) : "caller_unresolved";
            if (!reportOnly)
            {
                if (reason == "bridge_outdated") MarkSeen(bridgeOutdated, target.Engine);
                if (reason == CodexLaneVReasons.WorkerImageUnverified) workerImageUnverified = true;
            }
            return Refused(reason, label);
        }
        if (!reportOnly) ClearSeen(bridgeOutdated, target.Engine); // A9: clear the line on a regular verified call.
        return new(thread, check.Route, "ok", label, target,
            new(brokerId, SessionIdOf(thread), Incarnation(target.Engine, thread, target.CodexHome)));
    }

    // After the tool call: a verified identity records or refreshes the automatic grant when the switch is on, the chat is not
    // stopped and the key is not tombstoned; every call carrying a thread writes codex_enrollment under the A2 rule. Returns the
    // result written. Lane 1129-wake: the automatic grant is only the record of a verified enrolment; it decides no wake.
    internal string CompleteCall(CodexCallIdentity identity, bool callSucceeded)
    {
        string result = identity.Result;
        if (identity.Verified)
        {
            if (!callSucceeded) result = "call_failed";
            else
                lock (admission)
                {
                    if (!queueWake) result = "switch_off";
                    // Lane 1129-wake: an automatic grant no longer decides wake; a stopped chat records none and says so.
                    else if (grants.IsStopped(identity.Thread, identity.Target!.CodexHome)) result = "stopped";
                    else
                    {
                        string recorded = grants.RecordAutomatic(identity.Thread, identity.Target!.CodexHome, identity.Target.Engine, clock.GetUtcNow());
                        // Lane 1129-wake: the record is evidence of a verified call, not permission to wake, so the event says "recorded".
                        result = recorded == "granted" ? "recorded"
                            : recorded is "refreshed" or "tombstoned" or "full" or "not_saved" ? recorded : "grants_unavailable";
                    }
                }
        }
        WriteEnrollment(identity.Thread, identity.Route.ToString(), result, identity.HomeLabel);
        return result;
    }

    // whoami (D8): the row of the thread this call was verified for, only from this call's identity, never a stored grant.
    internal SessionAddress? AddressOf(CodexCallIdentity? identity) => identity is { Verified: true } ? identity.Address : null;

    // ---- the owner's route (DESIGN 1.5.3 and 1.5.4, over the control pipe) ----

    // Lane 1129-wake: the owner's Wake this chat again ends one stop, named by its own id (GrantIdOf: thread and canonical home as
    // saved), never by a home index, so a list rendered before the additional home changed can never allow another pair, and a
    // stop whose home is no longer configured can still be ended. R2: an allow that could not be saved is undone. It needs no
    // switch: it only ends an opt-out. Under the admission lock, like Stop and gate 8.
    internal CodexRevokeResult AllowStopped(Guid stopId)
    {
        var saved = grants.View(clock.GetUtcNow());
        var match = saved.Stopped.FirstOrDefault(stop => GrantIdOf(stop.Thread, stop.Home) == stopId);
        if (match is null) return new(0, "unknown_grant");
        CodexRevokeResult result;
        lock (admission) result = grants.Allow(match.Thread, match.Home);
        WriteEnrollment(match.Thread, "owner", result.Outcome == "saved" ? "allowed" : "allowed_" + result.Outcome, "unknown", force: true);
        return result;
    }

    // R5: a stable id for one saved grant: its thread and its canonical home as saved (HomeKey), never a settings index.
    internal static Guid GrantIdOf(Guid thread, string home) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes("codex-wake-grant-v1|" + thread.ToString("D") + "|" + HomeKey(home))).AsSpan(0, 16));

    // R5: revoke the saved grants of exactly one (thread, home) pair named by GrantIdOf, even when that home is no longer
    // configured; the same thread's grants in other homes are untouched.
    internal CodexRevokeResult RevokeGrant(Guid grantId)
    {
        var saved = grants.View(clock.GetUtcNow());
        var match = saved.Owner.Select(g => (g.Thread, g.Home)).Concat(saved.Automatic.Select(g => (g.Thread, g.Home)))
            .Concat(saved.Stopped.Select(g => (g.Thread, g.Home)))
            .FirstOrDefault(pair => GrantIdOf(pair.Thread, pair.Home) == grantId);
        if (match.Home is null)
        {
            // R7: a revocation already in force in memory but not saved is retried by the same id.
            var unsaved = saved.UnsavedRevocations.FirstOrDefault(pair => GrantIdOf(pair.Thread, pair.Home) == grantId);
            if (unsaved.Home is null) return new(0, "unknown_grant");
            match = unsaved;
        }
        CodexRevokeResult result;
        lock (admission) result = grants.Revoke(match.Thread, match.Home, clock.GetUtcNow());
        WriteEnrollment(match.Thread, "owner", result.Outcome == "saved" ? "revoked" : "revoked_" + result.Outcome, "unknown", force: true);
        return result;
    }

    // R2: a revocation is in force at once; its outcome says whether it was also saved.
    internal CodexRevokeResult RevokeOwner(Guid thread, int homeIndex)
    {
        var known = homeState.Homes;
        if (thread == Guid.Empty || homeIndex < 0 || homeIndex >= known.Count) return new(0, "unknown_home");
        CodexRevokeResult result;
        lock (admission) result = grants.Revoke(thread, known[homeIndex], clock.GetUtcNow());
        WriteEnrollment(thread, "owner", result.Outcome == "saved" ? "revoked" : "revoked_" + result.Outcome, homeIndex == 0 ? "default" : "additional", force: true);
        return result;
    }

    // Section 4 with A9: whether an unmatched bridge or engine image was seen in the last 30 minutes and not since cleared by
    // fresh success for that engine.
    internal bool BridgeImageUnmatched => AnyRecent(bridgeOutdated);
    internal bool EngineImageUnmatched => AnyRecent(imageGone);

    // ---- events (report only; DESIGN 3.5): never stdout, stderr, the notice, message text, headers or metadata ----

    private void WriteWake(BrokerMessage message, QueueRow row, string reason, string state, string? runReason, int? exitCode,
        bool successLine, long started)
    {
        var recipient = message.Recipient;
        store?.AppendEvent(new JsonObject
        {
            ["event"] = WakeEvent,
            ["recipient"] = recipient.BrokerId.ToString("D") + "/" + recipient.SessionId + "/" + recipient.Incarnation.ToString("D"),
            ["messageId"] = message.Id.ToString("D"),
            ["reason"] = reason,
            ["state"] = state,
            ["runReason"] = runReason,
            ["exitCode"] = exitCode,
            ["successLine"] = successLine,
            ["elapsedMs"] = (long)clock.GetElapsedTime(started).TotalMilliseconds,
            ["host"] = row.Engine.Host == CodexEngineHost.Code ? "vscode" : "desktop",
            ["extensionVersion"] = ExtensionVersion(row.Image),
        });
    }

    private long unknownEnrollmentAt;

    private void WriteEnrollment(Guid thread, string route, string result, string home, bool force = false)
    {
        if (store is null) return;
        long now = clock.GetTimestamp();
        lock (accounting)
        {
            // A9: a thread no lock names (any caller can put any UUID in _meta) is bounded globally, one line a minute, and never
            // takes a slot in the per-thread map, so random IDs cannot flood the file or evict real chats' entries.
            if (home == "unknown")
            {
                if (unknownEnrollmentAt != 0 && clock.GetElapsedTime(unknownEnrollmentAt, now) < TimeSpan.FromMinutes(1)) return;
                unknownEnrollmentAt = now;
            }
            else
            {
                // A2: on a change of (thread, route, result), otherwise at most once per thread per hour. The first result for
                // a thread, a refusal included, is always written. Owner actions are always written (force).
                var routeValue = Enum.TryParse<CodexEnrollmentRoute>(route, out var parsed) ? parsed : CodexEnrollmentRoute.None;
                if (!force && enrollmentWritten.TryGetValue(thread, out var last) && last.Route == routeValue && last.Result == result &&
                    clock.GetElapsedTime(last.At, now) < TimeSpan.FromHours(1)) return;
                if (enrollmentWritten.Count >= 256 && !enrollmentWritten.ContainsKey(thread))
                    enrollmentWritten.Remove(enrollmentWritten.MinBy(pair => pair.Value.At).Key);
                enrollmentWritten[thread] = (routeValue, result, now);
            }
        }
        store.AppendEvent(new JsonObject
        {
            ["event"] = EnrollmentEvent,
            ["route"] = route,
            ["result"] = result,
            ["threadId"] = thread.ToString("D"),
            ["home"] = home,
        });
    }

    // The extension version from the engine's path (...\extensions\openai.chatgpt-<version>-<platform>\...), or null.
    internal static string? ExtensionVersion(string? image)
    {
        if (image is null) return null;
        foreach (string part in image.Split('\\', '/'))
            if (part.StartsWith("openai.chatgpt-", StringComparison.OrdinalIgnoreCase))
            {
                string version = part["openai.chatgpt-".Length..];
                return version.Length is > 0 and <= 64 && version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ? version : null;
            }
        return null;
    }

    // Reason codes from lane V are bounded fixed ASCII; anything else is reduced to one code so no path or text is written.
    private static string BoundedCode(string? code) =>
        code is { Length: > 0 and <= 48 } && code.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_') ? code : "unrecognised";

    // ---- report ----

    public EngineBinding? EngineBindingOf(SessionAddress address) => rows.TryGetValue(address, out var row)
        ? new EngineBinding(true, row.Engine.Host == CodexEngineHost.Code ? CodexEngineBinding.CodeEngine : CodexEngineBinding.DesktopEngine, row.ObservedAt)
        : null;

    private IReadOnlyList<AdapterDiscoveryDiagnostic> Diagnostics(CodexLockListing listing, CodexLockQuery query,
        Dictionary<string, int> causes, int unreached)
    {
        var result = new List<AdapterDiscoveryDiagnostic>();
        if (query.Failure == "codex_engine_snapshot_failed") result.Add(DescribeFailure("codex_engine_snapshot_failed"));
        if (unreached > 0) result.Add(new("codex_lock_query_unreached", unreached + " Codex chat" + (unreached == 1 ? " was" : "s were") +
            " not checked this pass. A previously resolved chat keeps its row on the first consecutive miss."));
        if (listing.IsPartialPage) result.Add(new("codex_lock_bound", "Codex lock names are being checked across multiple discovery passes.") { Note = true });
        else if (listing.Truncated > 0) result.Add(new("codex_lock_bound", listing.Truncated + " more Codex chats were left out at the 256-chat bound.") { Note = true });
        if (grants is CodexWakeGrantStore { RevocationUnsaved: true })
            result.Add(new("codex_wake_grants_unsaved", "A Stop waking change could not be saved, so no Codex chat is woken now. Once AgentBroker's data folder can be written, choose the chat marked stop not saved and press Stop waking this chat again; a restart before that lets it be woken again.") { Note = true });
        else if (grants is CodexWakeGrantStore { MigrationUnsaved: true })
            result.Add(new("codex_wake_stops_unsaved", "AgentBroker could not save the Codex stops in their new form, so no Codex chat is woken. Make AgentBroker's data folder writable, then restart AgentBroker.") { Note = true });
        else if (!grants.Available)
            result.Add(new("codex_wake_grants_unreadable", "The saved Codex wake stops could not be read, so no Codex chat is woken. Turn off Wake idle Codex chats, restore codex-wake-grants.json from a backup or repair it, then restart AgentBroker. Deleting it forgets every stop.") { Note = true });
        const string prefix = "Not wakeable: ";
        string line = "";
        foreach (var pair in causes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            string group = CauseText(pair.Key) + " " + pair.Value;
            string next = line.Length == 0 ? prefix + group : line + ", " + group;
            if (next.Length >= AdapterDiscoveryDiagnostic.MaximumDescriptionLength)
            {
                result.Add(new("codex_wake_not_eligible", line + ".") { Note = true });
                next = prefix + group;
            }
            line = next;
        }
        if (line.Length != 0) result.Add(new("codex_wake_not_eligible", line + ".") { Note = true });
        return result;
    }

    // The not-wakeable note in plain words (the owner asked for less to read); one word or two per cause.
    internal static string CauseText(string cause) => cause switch
    {
        "stopped" => "stopped",
        "desktop_gated" => "desktop",
        "grants_unavailable" => "grants unreadable",
        "image_unverified" => "program not verified",
        "image_mismatch_or_gone" => "program not matched",
        "image_identity_unavailable" => "program not checked",
        "preflight_busy" => "check busy",
        "worker_elevated" => "administrator",
        "worker_elevation_unknown" => "administrator unknown",
        "home_unverified" => "home not verified",
        "working_directory_unverified" => "work folder not verified",
        _ => CodexLaneVReasons.ImageFailureText(cause) ?? "other",
    };

    // The pane's view (ControlProtocol.CodexWakeView), or null while the switch is off and nothing is granted or flagged, so the
    // snapshot an older module reads is unchanged. Bounded by the row and grant bounds.
    internal AgentBroker.Protocol.CodexWakeView? View()
    {
        var now = clock.GetUtcNow();
        var known = homeState.Homes;
        var saved = grants.View(now);
        int IndexOf(string home)
        {
            for (int index = 0; index < known.Count; index++) if (HomeKey(known[index]) == HomeKey(home)) return index;
            return -1;
        }
        var listed = rows.Values.OrderBy(row => row.Thread).Take(256).Select(row => new AgentBroker.Protocol.CodexWakeRowView(row.Thread,
            row.Engine.Host == CodexEngineHost.Code ? "vscode" : "desktop", row.HomeIndex, row.Eligible)).ToArray();
        // Lane 1129-wake: the owner's stops, each with its own id so it can be allowed again whatever homes are configured now.
        // Grants decide nothing any more and are not listed. A stop whose save failed is listed once, as not saved.
        var granted = saved.Stopped.Where(stop => !saved.UnsavedRevocations.Any(pair => pair.Thread == stop.Thread && HomeKey(pair.Home) == HomeKey(stop.Home)))
            .Select(stop => new AgentBroker.Protocol.CodexWakeGrantView(stop.Thread, IndexOf(stop.Home), "stopped", null, GrantIdOf(stop.Thread, stop.Home)))
            // R7: listed until a save succeeds, so the owner can retry the stop by the same id.
            .Concat(saved.UnsavedRevocations.Select(pair => new AgentBroker.Protocol.CodexWakeGrantView(pair.Thread, IndexOf(pair.Home), "revocation_not_saved", null, GrantIdOf(pair.Thread, pair.Home))))
            .Take(CodexWakeGrantStore.MaximumStopped + CodexWakeGrantStore.MaximumAutomatic).ToArray();
        bool bridge = BridgeImageUnmatched, engine = EngineImageUnmatched, selfImage = workerImageUnverified;
        string? elevation = workerElevation;
        if (!queueWake && granted.Length == 0 && !bridge && !engine && elevation is null && saved.Available && !selfImage) return null;
        return new(queueWake, known.Count, listed, granted, bridge, engine, !saved.Available, elevation, selfImage, Stops: true);
    }

    internal static AdapterDiscoveryDiagnostic DescribeFailure(string code) => code switch
    {
        "codex_lock_directory_unavailable" => new(code, "AgentBroker could not list the Codex chat locks; no Codex chat is listed this pass."),
        "codex_engine_snapshot_failed" => new(code, "AgentBroker could not read the running Codex engines; no Codex chat is listed this pass."),
        "codex_lock_query_failed" => new(code, "AgentBroker could not check the Codex chat locks; no Codex chat is listed this pass."),
        _ => new(code, "Codex discovery failed."),
    };

    private static AdapterResult Deferred(string reason) => new(AdapterAdmission.DeferredNotSubmitted, reason);

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (disposed) return;
            disposed = true;
            pendingPage = null;
            rows = new Dictionary<SessionAddress, QueueRow>();
            (locks as IDisposable)?.Dispose();
        }
        finally { gate.Release(); }
    }
}
