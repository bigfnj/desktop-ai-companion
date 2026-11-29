using AgentBroker.Core;
using AgentBroker.CodexDesktopAdapter;
using System.Text;

namespace AgentBroker.Worker.Adapters;

/// <summary>
/// The provider's delivery verdict for one owner binding. <see cref="ObservationOnly"/> is a publisher-signed
/// build under strict pins; <see cref="UnsupportedCapability"/> is the opt-in update-tolerant policy finding an
/// unmet publisher, protocol or capability check. <see cref="VerificationUnavailable"/> is the broker's own check that
/// could not complete for a binding that would otherwise qualify (N-agentbroker-refusal-transience-01): a transient state,
/// decided before any turn frame, that defers instead of refusing. Only the two admitting values permit model input.
/// </summary>
public enum CodexDeliveryAuthority { None, ExactPinned, UpdateTolerant, ObservationOnly, UnsupportedCapability, VerificationUnavailable }

public interface ICodexNativeProvider : IAsyncDisposable
{
    bool NativeIdleGuard { get; }
    // True while the broker's own checks could not complete (an engine check failed with an IO or access error, or the
    // owner connection is down after a failed lookup): NativeIdleGuard is false for a reason a retry can clear.
    bool VerificationPending => false;
    IReadOnlyList<AdapterDiscoveryDiagnostic> DiscoveryDiagnostics => Array.Empty<AdapterDiscoveryDiagnostic>();
    // Report-only completion after the pass saves its bindings. The actual adapter mode also gates reporting.
    void CompleteDiscovery(bool updateTolerantDelivery) { }
    bool IsDeliveryAuthorized(DesktopOwnerBinding binding) => NativeIdleGuard;
    // A provider without the update-tolerant policy can only ever report the reviewed exact path.
    CodexDeliveryAuthority Authorize(DesktopOwnerBinding binding)
        => IsDeliveryAuthorized(binding) ? CodexDeliveryAuthority.ExactPinned : CodexDeliveryAuthority.None;
    // Wait only for a reconnect already running; the next owner lookup remains its sole adopter.
    Task PrepareDiscoveryAsync(TimeSpan maximumWait, CancellationToken stop) => Task.CompletedTask;
    Task<IReadOnlyList<DesktopDirectorySession>> ObserveAsync(CancellationToken token);
    // An independently owned submission provider prepares its own verification state without touching discovery's
    // connection or pass diagnostics. The actual submission still performs its fresh checks before model input.
    Task PrepareDeliveryAsync(CancellationToken token) => Task.CompletedTask;
    // Production performs its fresh profile verdict inside SubmitAsync, immediately before native input.
    // This flag moves that check; it grants no delivery authority to a binding.
    bool VerifiesDeliveryAtSubmission => false;
    Task<DesktopOwnerBinding?> ResolveOwnerAsync(Guid conversationId, CancellationToken token);
    Task<DesktopSubmissionResult> SubmitAsync(DesktopOwnerBinding binding, Guid messageId, string text, CancellationToken token);
}

/// <summary>Exact native owner routing. Directory observation alone grants no wake capability.</summary>
public sealed class CodexNativeAdapter : ILocalAgentAdapter
{
    private readonly ICodexNativeProvider provider;
    private readonly ICodexNativeProvider deliveryProvider;
    private readonly bool independentDelivery;
    private readonly bool enableDelivery;
    private readonly bool updateTolerant;
    private readonly TimeProvider clock;
    // Report only (N-agentbroker-code-owner-provenance-01): who holds each thread's writer lock. Null observes nothing.
    private readonly ICodexEngineBindingSource? engineBindings;
    // The latest observation of each listed row, replaced whole (under engineGate) so the runtime reads it without either
    // lock. Observed OFF the discovery gate, in the background (review of 25a0c65, finding 3): about 0.1 s per held lock, so
    // at the 256-row bound an inline observation outlasted the 10-second pass deadline and held the gate a delivery waits on.
    // The shape of the house's background probes: an Interlocked single-flight gate, Task.Run, a budget; a pass that finds
    // one still running starts none. Rows not reached within the budget keep their previous observation, whose ObservedAt
    // says how old it is; the oldest observations are taken first, so every row is reached in turn.
    private volatile IReadOnlyDictionary<SessionAddress, EngineBinding> engineByRow = new Dictionary<SessionAddress, EngineBinding>();
    private readonly object engineGate = new();
    private IReadOnlySet<SessionAddress> engineListed = new HashSet<SessionAddress>();
    private int engineObserving;
    private readonly CancellationTokenSource engineStop = new();
    internal TimeSpan EngineObservationBudget { get; init; } = TimeSpan.FromSeconds(10);
    internal TimeSpan EngineDisposeMargin { get; init; } = TimeSpan.FromSeconds(5);
    // The observation started by the latest pass that started one; for the checks, which wait for it.
    internal Task EngineObservation { get; private set; } = Task.CompletedTask;
    public EngineBinding? EngineBindingOf(SessionAddress address) => engineByRow.GetValueOrDefault(address);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim deliveryGate;
    private readonly Dictionary<SessionAddress, DesktopOwnerBinding> bindings = [];
    private sealed record BindingObservation(DesktopOwnerBinding Binding, CodexDeliveryAuthority Authority);
    // Discovery alone writes this immutable snapshot. Delivery never reads discovery's mutable provider state.
    private volatile IReadOnlyDictionary<SessionAddress, BindingObservation> publishedBindings = new Dictionary<SessionAddress, BindingObservation>();
    // Conversations whose owner lookup failed or ran out of time on the last pass that reached them. They are looked up
    // last on the next pass, so one slow conversation cannot again hold up the renewal of every one after it.
    private readonly HashSet<Guid> slowLookups = [];
    // Keep the unattempted suffix's order across passes; re-sorting its members by directory order can starve
    // the third candidate when a pass reaches only one. This queue contains at most the current 256 candidates.
    private readonly List<Guid> lookupOrder = [];
    // When each row's engine check was first found unable to complete, in the current run of passes that did not complete
    // it. A failed pass leaves it in place: it completed no check either, so the run is not broken.
    private readonly Dictionary<SessionAddress, DateTimeOffset> pendingSince = [];
    // How long a row whose check cannot complete keeps Receive (see DiscoverAsync). Past it the row is listed without
    // capabilities and its queue refuses as it did before 1.6.1.
    internal static readonly TimeSpan VerificationPendingBound = TimeSpan.FromMinutes(5);
    // Consecutive pre-frame deferrals (see PreFrameOutcome), per message lifetime and exact recipient; read and written only
    // under deliveryGate. An entry ends at the bound, at a provider answer that restarts the count (ResetsPreFrameCount),
    // after PreFrameDeferralRetention without an update (monotonic), or by eviction at PreFrameDeferralCapacity (least
    // recently updated first). Per adapter instance: a worker restart starts every message at zero.
    private readonly record struct PreFrameKey(Guid MessageId, DateTimeOffset CreatedAt, SessionAddress Recipient);
    private static PreFrameKey KeyOf(BrokerMessage message) => new(message.Id, message.CreatedAt, message.Recipient);
    // What restarts a message's pre-frame count (design v3 section A's list, amended in lane N round 1 for the provider's own
    // deferrals): an answer that reached the owner or settled the attempt, namely accepted, rejected, uncertain, the owner's
    // busy deferral, or owner_unavailable from the rediscovery. The provider's own deferrals that write nothing
    // (native_not_submitted when the token ran out in the fresh profile hash, native_verification_unavailable, and
    // native_receipt_capacity_reconnect, the library's receipt-capacity refusal before its rediscovery) neither count nor
    // reset, like adapter-level deferrals, so an attempt budget spent sometimes in the hash and sometimes in the rediscovery
    // still reaches the bound.
    private static bool ResetsPreFrameCount(DesktopSubmissionResult result) =>
        result.Outcome != DesktopSubmissionOutcome.DeferredNotSubmitted || result.ErrorCode is "native_context_busy" or "owner_unavailable";
    private readonly Dictionary<PreFrameKey, (int Count, long At)> preFrameDeferrals = [];
    internal const int PreFrameDeferralBound = 3;
    internal const int PreFrameDeferralCapacity = 4096;
    internal static readonly TimeSpan PreFrameDeferralRetention = TimeSpan.FromMinutes(10);
    // For the checks: how many messages currently hold a pre-frame count.
    internal int PreFrameDeferralEntries { get { deliveryGate.Wait(); try { return preFrameDeferrals.Count; } finally { deliveryGate.Release(); } } }
    private int skippedLastPass;
    private int staleLastPass, missingLastPass, invalidLastPass;
    // Report only (lane N round 2): the last completed pass's per-conversation outcomes, a fresh array of immutable rows
    // written under gate as the last statement before a successful return, so a failed pass keeps the previous one.
    private volatile IReadOnlyList<DiscoveryTraceRow>? lastDiscoveryTrace;
    public IReadOnlyList<DiscoveryTraceRow>? LastDiscoveryTrace => lastDiscoveryTrace;
    private volatile bool disposed;
    public string Id => "codex-native";
    public bool DiscoveryCensusComplete => skippedLastPass == 0;
    // A pass that skipped conversations says so on every pass that does (a degraded pass is never silent).
    public IReadOnlyList<AdapterDiscoveryDiagnostic> DiscoveryDiagnostics
    {
        get
        {
            var result = new List<AdapterDiscoveryDiagnostic>();
            if (skippedLastPass != 0) result.Add(new("codex_owner_lookup_skipped", skippedLastPass + " Codex conversation" +
                (skippedLastPass == 1 ? " was" : "s were") + " not renewed this pass: the owner lookup did not finish in time or failed."));
            if (staleLastPass != 0) result.Add(new("codex_directory_observation_stale", staleLastPass + " directory observations were outside the allowed time window; no row was renewed from them."));
            if (missingLastPass != 0) result.Add(new("codex_owner_not_found", missingLastPass + " conversations had no current owner; no row was renewed from an earlier binding."));
            if (invalidLastPass != 0) result.Add(new("codex_owner_binding_invalid", invalidLastPass + " directory or owner bindings failed validation; no row was renewed from them."));
            result.AddRange(provider.DiscoveryDiagnostics);
            return result;
        }
    }

    public CodexNativeAdapter(bool enableDelivery = false, bool updateTolerantDelivery = false)
        : this(enableDelivery, updateTolerantDelivery, null) { }

    public CodexNativeAdapter(bool enableDelivery, bool updateTolerantDelivery, IReadOnlyList<string>? additionalCodexHomes)
        : this(new CodexNativeProvider(enableDelivery, updateTolerantDelivery), enableDelivery, updateTolerantDelivery: updateTolerantDelivery,
            engineBindings: additionalCodexHomes is null ? WindowsCodexEngineBindingSource.Instance : new WindowsCodexEngineBindingSource(additionalCodexHomes),
            deliveryProvider: new CodexNativeProvider(enableDelivery, updateTolerantDelivery)) { }

    public CodexNativeAdapter(ICodexNativeProvider provider, bool enableDelivery = false, TimeProvider? clock = null,
        bool updateTolerantDelivery = false, ICodexEngineBindingSource? engineBindings = null,
        ICodexNativeProvider? deliveryProvider = null)
    {
        this.provider = provider; this.enableDelivery = enableDelivery; this.clock = clock ?? TimeProvider.System;
        this.deliveryProvider = deliveryProvider ?? provider;
        independentDelivery = !ReferenceEquals(provider, this.deliveryProvider);
        // Existing injected providers may deliberately model both roles. Production always owns separate providers.
        deliveryGate = independentDelivery ? new(1, 1) : gate;
        this.engineBindings = engineBindings;
        // Strict exact pins stay the default; update tolerance is a separate opt-in on top of delivery.
        updateTolerant = enableDelivery && updateTolerantDelivery;
    }

    public async Task PrepareDiscoveryAsync(TimeSpan maximumWait, CancellationToken stop)
    {
        await gate.WaitAsync(stop);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            await provider.PrepareDiscoveryAsync(maximumWait, stop);
        }
        finally { gate.Release(); }
    }

    public async Task<IReadOnlyList<BrokerSession>> DiscoverAsync(Guid brokerId, CancellationToken token)
    {
        if (brokerId == Guid.Empty) throw new BrokerException("invalid_session", "Broker identity is required.");
        await gate.WaitAsync(token);
        // Report only (LastDiscoveryTrace): the branch that decided each conversation in this pass, and the incarnation of
        // each row the pass renewed or kept. Published only by a pass that completes, just before its return below.
        var outcome = new Dictionary<Guid, string>();
        var kept = new Dictionary<Guid, Guid>();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var rows = await provider.ObserveAsync(token);
            if (rows.Count > 256) throw new BrokerException("session_limit", "Native directory exceeded its bound.");
            var found = new Dictionary<SessionAddress, DesktopOwnerBinding>();
            var observations = new Dictionary<SessionAddress, BindingObservation>();
            var sessions = new List<BrokerSession>();
            int stale = 0, missing = 0, invalid = 0;
            // skipped: not renewed this pass; slow: the lookups that themselves timed out or failed. A conversation merely not
            // reached before the deadline keeps its place, mark included: it used to lose a mark it had, so a conversation
            // whose lookup times out on every pass went first again on the pass after one that did not reach it, and ended
            // that pass too (N-broker-162-01).
            var skipped = new HashSet<Guid>();
            var unreached = new HashSet<Guid>();
            var slow = new HashSet<Guid>();
            void NotReached(Guid conversation)
            {
                skipped.Add(conversation);
                unreached.Add(conversation);
                if (slowLookups.Contains(conversation)) slow.Add(conversation);
                outcome[conversation] = "skipped_unreached";
            }
            var pendingNow = new Dictionary<SessionAddress, DateTimeOffset>();
            // Failed lookups remain last. Within each class, resume the previous queue before directory-new IDs.
            var orderIndex = lookupOrder.Select((thread, index) => (thread, index)).ToDictionary(pair => pair.thread, pair => pair.index);
            var ordered = rows.DistinctBy(r => r.ConversationId)
                .OrderBy(r => slowLookups.Contains(r.ConversationId))
                .ThenBy(r => orderIndex.GetValueOrDefault(r.ConversationId, int.MaxValue)).ToArray();
            foreach (var row in ordered)
            {
                // The Guid.Empty sentinel is counted but not traced: it names no conversation.
                if (row.ConversationId == Guid.Empty) { invalid++; continue; }
                if (row.LastSeenAt > clock.GetUtcNow().AddSeconds(5) ||
                    row.LastSeenAt <= clock.GetUtcNow().AddMinutes(-2)) { stale++; outcome[row.ConversationId] = "stale"; continue; }
                // Past the pass deadline nothing more is looked up; what was resolved is still returned and renewed.
                if (token.IsCancellationRequested) { NotReached(row.ConversationId); continue; }
                DesktopOwnerBinding? binding;
                // One conversation's lookup timing out (a pinned router can spend its whole discovery timeout, which
                // outlasts the pass deadline) or its transport failing used to fail the whole pass, so no conversation was
                // renewed and every Codex row lapsed while its chat was live (N-agentbroker-native-flicker-01). Now that
                // conversation alone is skipped. A complete answer with an invalid owner identity or missing capability
                // is also about this conversation, not every healthy owner already observed in the pass.
                try { binding = await provider.ResolveOwnerAsync(row.ConversationId, token); }
                // The pass ran out while this lookup waited for the owner connection: the time was the reconnect's, and
                // marking this conversation slow put the one whose lookup really times out first on the next pass
                // (N-broker-162-01). It is treated as not reached.
                catch (CodexReconnectOutlastedPassException) { NotReached(row.ConversationId); continue; }
                catch (Exception error) when (error is OperationCanceledException or IOException or
                    DesktopAdapterException { Code: "owner_discovery_rejected" or "owner_capability_mismatch" or "invalid_protocol_identity" })
                {
                    skipped.Add(row.ConversationId); slow.Add(row.ConversationId);
                    // Both land in slow above; the trace keeps them apart: a lookup that ran out of time, or one that failed.
                    outcome[row.ConversationId] = error is OperationCanceledException ? "skipped_slow" : "skipped_failed";
                    continue;
                }
                if (binding is null) { missing++; outcome[row.ConversationId] = "missing"; continue; }
                if (!ValidBinding(binding, row.ConversationId)) { invalid++; outcome[row.ConversationId] = "invalid"; continue; }
                var address = new SessionAddress(brokerId, "codex:" + row.ConversationId.ToString("D"), binding!.NativeSessionIncarnation);
                found.Add(address, binding);
                // Capture this row while its verified connection is still live. A later row can retire that connection
                // without changing the authority that was actually observed for this one.
                var authority = provider.Authorize(binding);
                observations.Add(address, new(binding, authority));
                bool guarded = enableDelivery && provider.NativeIdleGuard && binding.SupportsUntrustedAppInput && provider.IsDeliveryAuthorized(binding) &&
                    Refusal(binding) is null;
                var activity = row.ActivityObservedAt is { } observed && observed <= clock.GetUtcNow().AddSeconds(5) && observed > clock.GetUtcNow().AddMinutes(-2)
                    ? MapActivity(row.Activity) : SessionActivity.Unknown;
                // An engine check that could not complete (IO or access) is not a verdict (N-broker-next-02). Listed without
                // capabilities, the row made BrokerStore.BeginDelivery refuse its Accepted messages recipient_cannot_receive: a
                // final refusal for the transience SubmitAsync defers. Such a row now keeps Receive alone, so its queue waits
                // (Ready needs WakeIdle) and nothing is advertised that this pass did not verify: no wake, no idle guard,
                // and every delivery still takes the full fresh checks. Only for an owner that would otherwise qualify
                // (Pending: delivery on, the native capability advertised, no verdict found); an owner without the capability,
                // a verified mismatch and a publisher refusal stay listed without capabilities. Bounded, because a waiting
                // message holds its sender's later ones to this row behind it (per-pair order) and a check that never
                // completes would hold them for the message lifetime: past VerificationPendingBound of unbroken incomplete
                // checks for this row the row loses Receive and its queue refuses as before. Refused: keeping the earlier
                // pass's verified capabilities, which would advertise a wake nobody verified this pass and claim (two state
                // writes) every five seconds only for SubmitAsync to defer it.
                bool pending = !guarded && enableDelivery && Pending(binding);
                if (pending) pendingNow[address] = pendingSince.TryGetValue(address, out var since) ? since : clock.GetUtcNow();
                var capabilities = guarded
                    ? SessionCapabilities.Receive | SessionCapabilities.WakeIdle | SessionCapabilities.Reply | SessionCapabilities.NativeIdleGuard
                    : pending && clock.GetUtcNow() - pendingNow[address] < VerificationPendingBound ? SessionCapabilities.Receive
                    : SessionCapabilities.None;
                sessions.Add(new(address, row.DisplayLabel, Id, capabilities, activity, clock.GetUtcNow().AddSeconds(30)));
                outcome[row.ConversationId] = "renewed";
            }
            // A skipped conversation keeps its earlier binding for as long as it keeps being skipped, as it did when a failed
            // pass left every binding in place; submission resolves the owner afresh before any input either way. Its
            // pending-since time is kept with it, so a skip never restarts the bound.
            foreach (var pair in bindings)
                if (skipped.Contains(pair.Value.ConversationId) && !found.ContainsKey(pair.Key))
                {
                    found.Add(pair.Key, pair.Value);
                    if (publishedBindings.TryGetValue(pair.Key, out var earlier)) observations.Add(pair.Key, earlier);
                }
            foreach (var pair in pendingSince)
                if (!pendingNow.ContainsKey(pair.Key) && Guid.TryParseExact(pair.Key.SessionId["codex:".Length..], "D", out var thread) &&
                    skipped.Contains(thread)) pendingNow.Add(pair.Key, pair.Value);
            pendingSince.Clear(); foreach (var pair in pendingNow) pendingSince.Add(pair.Key, pair.Value);
            bindings.Clear(); foreach (var pair in found) bindings.Add(pair.Key, pair.Value);
            publishedBindings = observations;
            slowLookups.Clear(); slowLookups.UnionWith(slow);
            lookupOrder.Clear();
            lookupOrder.AddRange(ordered.Where(row => unreached.Contains(row.ConversationId))
                .Concat(ordered.Where(row => !unreached.Contains(row.ConversationId))).Select(row => row.ConversationId));
            skippedLastPass = skipped.Count;
            staleLastPass = stale; missingLastPass = missing; invalidLastPass = invalid;
            // Reporting cannot prevent a successfully resolved binding from being saved. Empty passes still report
            // publisher verification; a note never grants delivery authority.
            provider.CompleteDiscovery(updateTolerant);
            // Report only: each listed row's thread writer lock, observed after every capability and address above was decided,
            // in the background and kept beside the rows, never in them, so it can neither change one nor delay the pass.
            // A skipped conversation keeps its old observation while its binding is retained, but its lease is not renewed.
            BeginEngineObservation(sessions.Select(session => session.Address).ToArray(), found.Keys.ToArray());
            // Report only: found holds exactly the rows this pass renewed and the skipped rows that kept an earlier binding,
            // so a renewed row carries the incarnation it renewed, a skipped row the one it kept (or none), and a stale,
            // missing or invalid row none. Any throw above skips this, so a failed pass keeps the previous trace.
            foreach (var address in found.Keys)
                if (Guid.TryParseExact(address.SessionId["codex:".Length..], "D", out var keptThread)) kept[keptThread] = address.Incarnation;
            lastDiscoveryTrace = TraceOf(outcome, kept);
            return sessions;
        }
        catch (DesktopAdapterException error)
        {
            bindings.Clear();
            publishedBindings = new Dictionary<SessionAddress, BindingObservation>();
            throw new AdapterDiscoveryException(DescribeDiscoveryFailure(error), error);
        }
        finally { gate.Release(); }
    }

    public Task<AdapterResult> SubmitAsync(BrokerMessage message, CancellationToken token) => SubmitAsync(message, null, token);

    // No FindSessionByProcess: one Codex server process hosts every chat of its window, including chats discovery has not
    // seen or whose observation aged out, so a server process never proves which chat is asking. Claiming the one
    // discovered chat returned another chat's row (Codex 01a1855c's review of 47adf9a, 2026-10-29). A Codex agent finds
    // its row as codex:<CODEX_THREAD_ID>.

    public async Task<AdapterResult> SubmitAsync(BrokerMessage message, PeerSenderInfo? sender, CancellationToken token)
    {
        try { await deliveryGate.WaitAsync(token); }
        catch (OperationCanceledException) { return Deferred("native_delivery_wait_cancelled"); }
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            // Under update tolerance an unmet guard reaches the binding check below and refuses with its reason. A guard that
            // is down only because the broker's own check could not complete defers below instead
            // (N-agentbroker-refusal-transience-01).
            if (!enableDelivery)
                return new(AdapterAdmission.Refused, "native_delivery_disabled");
            string formatted = PeerMessageFormatter.Format(message, sender);
            if (Encoding.UTF8.GetByteCount(formatted) > 32 * 1024) return new(AdapterAdmission.Refused, "native_message_too_large");
            if (!publishedBindings.TryGetValue(message.Recipient, out var seen)) return Deferred("native_session_unavailable");
            var previous = seen.Binding;
            var observedAuthority = independentDelivery ? seen.Authority : provider.Authorize(previous);
            // A publisher signature permits observation only. Refuse before owner rediscovery, transport or model input.
            if (previous.RouterTrust != DesktopRouterTrust.ExactPinned && !updateTolerant)
                return new(AdapterAdmission.Refused, "codex_observation_only");
            // A discovery check that did not complete is not delivery authority. Wait for a verified discovery snapshot;
            // the independently owned delivery connection never grants an old observation fresh directory authority.
            if (observedAuthority == CodexDeliveryAuthority.VerificationUnavailable) return Deferred("native_verification_unavailable");
            // The opt-in policy refuses an unmet publisher, protocol or capability check just as early.
            if (updateTolerant && Refusal(observedAuthority, previous) is { } unmet) return new(AdapterAdmission.Refused, unmet);
            DesktopOwnerBinding? current;
            try
            {
                if (independentDelivery && !deliveryProvider.VerifiesDeliveryAtSubmission) await deliveryProvider.PrepareDeliveryAsync(token);
                else if (!independentDelivery && !deliveryProvider.NativeIdleGuard && !updateTolerant && !deliveryProvider.VerificationPending)
                    return new(AdapterAdmission.Refused, "native_delivery_disabled");
                current = await deliveryProvider.ResolveOwnerAsync(previous.ConversationId, token);
            }
            catch (Exception ex) when (ex is DesktopAdapterException or IOException or OperationCanceledException)
            { return Deferred("native_owner_unavailable"); } // No model-input method has been called.
            if (!ValidBinding(current, previous.ConversationId) || current!.NativeSessionIncarnation != message.Recipient.Incarnation)
                return Deferred("native_owner_changed");
            // An independent delivery provider may have found its own verification incomplete during preparation.
            if (independentDelivery && deliveryProvider.VerifiesDeliveryAtSubmission)
            {
                // The provider checks profiles once, afresh inside SubmitAsync. Only the freshly resolved exact owner
                // reaches it; unsupported owners and observation-only routers still refuse before any input method.
                if (!current.SupportsUntrustedAppInput) return new(AdapterAdmission.Refused, "unsupported_capability");
                if (current.RouterTrust != DesktopRouterTrust.ExactPinned && !updateTolerant)
                    return new(AdapterAdmission.Refused, "codex_observation_only");
            }
            else
            {
                if (Pending(current, deliveryProvider)) return Deferred("native_verification_unavailable");
                if (!deliveryProvider.IsDeliveryAuthorized(current))
                    return new(AdapterAdmission.Refused, updateTolerant ? Refusal(current, deliveryProvider) ?? "unsupported_capability" : "native_client_profile_unverified");
                if (Refusal(current, deliveryProvider) is { } changed) return new(AdapterAdmission.Refused, changed);
            }
            // Binding.Incarnation belongs to this delivery connection. The native tuple above must still match discovery.
            // Report only: the latest discovery observation of this row, for the attempt's receipt (its ObservedAt says when it
            // was made). Not a fresh query: one costs about 0.1 s plus a process snapshot, and it would sit between the owner
            // re-check above and the write below, widening the window those fresh checks exist to close (review of 25a0c65,
            // finding 3). A dictionary read, and nothing below reads it.
            var observed = EngineBindingOf(message.Recipient);
            try
            {
                var result = await deliveryProvider.SubmitAsync(current, message.Id, formatted, token);
                if (result.Outcome == DesktopSubmissionOutcome.DeferredNotSubmitted && result.ErrorCode is "rediscovery_timeout" or "attempt_cancelled" or "rediscovery_io")
                    return Observed(PreFrameOutcome(message, result.ErrorCode!), observed);
                if (ResetsPreFrameCount(result)) preFrameDeferrals.Remove(KeyOf(message));
                return Observed(result.Outcome switch
                {
                    DesktopSubmissionOutcome.Accepted => new(AdapterAdmission.Submitted, "native_admission_unconfirmed"),
                    DesktopSubmissionOutcome.DeferredNotSubmitted => Deferred(result.ErrorCode switch
                    {
                        "owner_unavailable" => "native_owner_unavailable",
                        // The provider's fresh engine check at submission could not complete; nothing was written.
                        "native_verification_unavailable" => "native_verification_unavailable",
                        "native_context_busy" => "native_context_busy",
                        "native_receipt_capacity_reconnect" => "native_receipt_capacity_reconnect",
                        _ => "native_not_submitted",
                    }),
                    DesktopSubmissionOutcome.Rejected => new(AdapterAdmission.Refused, "native_admission_refused"),
                    _ => new(AdapterAdmission.Uncertain, UncertainReason(result.ErrorCode)),
                }, observed);
            }
            catch (DesktopAdapterException ex) when (ex.Code is "message_frame_too_large" or "invalid_message" or "frame_too_large")
            { return Observed(new(AdapterAdmission.Refused, "native_message_too_large"), observed); } // Native library proves these before its first model-input write.
            catch (Exception ex) when (ex is DesktopAdapterException or IOException or OperationCanceledException)
            { return Observed(new(AdapterAdmission.Uncertain, RaisedReason(ex)), observed); }
        }
        finally { deliveryGate.Release(); }
    }

    private static Guid ThreadOf(SessionAddress address) => Guid.ParseExact(address.SessionId["codex:".Length..], "D");

    // One row per conversation the pass decided, ordered by session ID. Iterating the outcomes, not the directory, means an
    // unclassified row is absent from the trace rather than a lookup failure.
    private static DiscoveryTraceRow[] TraceOf(Dictionary<Guid, string> outcome, Dictionary<Guid, Guid> kept) =>
        outcome.Select(pair => new DiscoveryTraceRow("codex:" + pair.Key.ToString("D"),
                kept.TryGetValue(pair.Key, out var incarnation) ? incarnation : (Guid?)null, pair.Value))
            .OrderBy(row => row.SessionId, StringComparer.Ordinal).ToArray();

    private static AdapterResult Observed(AdapterResult result, EngineBinding? engine) => engine is null ? result : result with { EngineBinding = engine };

    // Called under the discovery gate with the pass's listed rows (observed now) and every row it keeps (listed, or skipped
    // with its earlier binding). A row in neither loses its observation now; the rest keep theirs until the background
    // observation replaces them.
    private void BeginEngineObservation(IReadOnlyList<SessionAddress> listed, IReadOnlyList<SessionAddress> kept)
    {
        if (engineBindings is null) return;
        lock (engineGate)
        {
            engineListed = kept.Concat(listed).ToHashSet();
            engineByRow = engineByRow.Where(pair => engineListed.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
        }
        if (listed.Count == 0 || engineStop.IsCancellationRequested || Interlocked.CompareExchange(ref engineObserving, 1, 0) != 0) return;
        var current = engineByRow;
        // Oldest first (never observed before anything), so a budget that runs out reaches the others on the next pass.
        var order = listed.OrderBy(address => current.TryGetValue(address, out var seen) ? seen.ObservedAt : DateTimeOffset.MinValue).ToArray();
        EngineObservation = Task.Run(() =>
        {
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(engineStop.Token);
                budget.CancelAfter(EngineObservationBudget);
                var observed = ObserveEngines(order.Select(ThreadOf).ToArray(), budget.Token);
                lock (engineGate)
                {
                    var next = new Dictionary<SessionAddress, EngineBinding>(engineByRow);
                    foreach (var address in order)
                        if (engineListed.Contains(address) && observed.TryGetValue(ThreadOf(address), out var engine)) next[address] = engine;
                    engineByRow = next;
                }
            }
            finally { Volatile.Write(ref engineObserving, 0); }
        });
    }

    // Report only (N-agentbroker-code-owner-provenance-01): one engine binding per thread reached, stamped with this
    // adapter's clock when the observation ended. The source promises never to throw; if one does anyway (or answers null),
    // every thread reads query_failed for this observation, so a failed observation is never silent and fails nothing.
    private Dictionary<Guid, EngineBinding> ObserveEngines(IReadOnlyCollection<Guid> threads, CancellationToken token)
    {
        var result = new Dictionary<Guid, EngineBinding>();
        if (engineBindings is null || threads.Count == 0) return result;
        IReadOnlyDictionary<Guid, CodexEngineBindingVerdict> verdicts;
        try { verdicts = engineBindings.Observe(threads, token) ?? Failed(threads); }
        catch (Exception) { verdicts = Failed(threads); }
        var now = clock.GetUtcNow();
        foreach (var thread in threads)
            if (verdicts.TryGetValue(thread, out var verdict) && verdict is not null)
                result[thread] = new(verdict.Bound, verdict.Reason, verdict.ObservedAt ?? now);
        return result;
    }

    private static Dictionary<Guid, CodexEngineBindingVerdict> Failed(IEnumerable<Guid> threads) =>
        threads.Distinct().ToDictionary(thread => thread, _ => new CodexEngineBindingVerdict(false, "query_failed"));

    // The library proved no model input was written (only discovery control frames may have been): owner rediscovery ran
    // out of its own time (rediscovery_timeout), the attempt's
    // token ran out first (attempt_cancelled), or the rediscovery request failed on I/O (N-broker-native-confirmation-01).
    // Such a message defers PreFrameDeferralBound consecutive times; the next consecutive pre-frame result (the fourth)
    // settles Uncertain with the stage named, as every one did before 1.10.6. The bound counts attempts, not time: each
    // attempt has the 20 s token, but reconnect adoption runs outside it. Bounded, because a failure that recurs on every
    // attempt (an attempt budget spent on reconnect adoption, the first lookup, the profile hash and this lookup) would
    // otherwise hold the sender's later messages to this row (per-pair order) and the one delivery gate until the message
    // expires. Uncertain, not Refused: the recipient may have pulled the message from its inbox meanwhile, and its own receipt
    // still settles it. The count belongs to one message lifetime (ID and CreatedAt) to one exact recipient incarnation.
    private AdapterResult PreFrameOutcome(BrokerMessage message, string code)
    {
        long now = clock.GetTimestamp();
        foreach (var stale in preFrameDeferrals.Where(pair => clock.GetElapsedTime(pair.Value.At, now) > PreFrameDeferralRetention)
            .Select(pair => pair.Key).ToArray())
            preFrameDeferrals.Remove(stale);
        var key = KeyOf(message);
        int count = (preFrameDeferrals.TryGetValue(key, out var seen) ? seen.Count : 0) + 1;
        if (count <= PreFrameDeferralBound)
        {
            if (!preFrameDeferrals.ContainsKey(key) && preFrameDeferrals.Count >= PreFrameDeferralCapacity)
                preFrameDeferrals.Remove(preFrameDeferrals.MinBy(pair => pair.Value.At).Key);
            preFrameDeferrals[key] = (count, now);
            return Deferred("native_owner_rediscovery_unavailable");
        }
        preFrameDeferrals.Remove(key);
        return new(AdapterAdmission.Uncertain, code switch
        {
            "rediscovery_timeout" => "native_uncertain_rediscovery_timeout",
            "rediscovery_io" => "native_uncertain_raised_io",
            _ => "native_uncertain_raised_cancelled",
        });
    }

    // An exception out of the library's submission, recorded with its cause (A-broker-08): all of them carried the one
    // generic native_submission_uncertain, the reason N-agentbroker-uncertain-parked-01 cannot diagnose. Since 1.10.6 the
    // library answers a cancellation or I/O failure before its turn frame with the typed pre-frame deferral above instead
    // (PreFrameOutcome). What still raises here (a coded library fault, or an exception the library did not type) stays
    // Uncertain and is never retried: ICodexOwnerConnection.SubmitAsync promises no "nothing was written" boundary for it.
    private static string RaisedReason(Exception error) => error switch
    {
        DesktopAdapterException { Code: { Length: > 0 and <= 48 } code } when code.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_')
            => "native_uncertain_raised_" + code,
        IOException => "native_uncertain_raised_io",
        OperationCanceledException => "native_uncertain_raised_cancelled",
        _ => "native_submission_uncertain",
    };

    // The library's typed cause of an uncertain submission, kept in the receipt so the next one can be diagnosed: two
    // messages to a chat parked on a prompt ended with only the generic reason (N-agentbroker-uncertain-parked-01).
    private static string UncertainReason(string? code) => code switch
    {
        "response_timeout_or_cancelled" => "native_uncertain_timeout",
        "native_error_unconfirmed" => "native_uncertain_native_error",
        "owner_changed_after_submission" => "native_uncertain_owner_changed",
        "connection_io_unconfirmed" => "native_uncertain_connection",
        _ => "native_submission_uncertain",
    };

    private bool Pending(DesktopOwnerBinding binding, ICodexNativeProvider? authority = null) =>
        (authority ?? provider).Authorize(binding) == CodexDeliveryAuthority.VerificationUnavailable;

    // A publisher-signed owner stays observable without the native capability; an exact one never lacks it.
    private static bool ValidBinding(DesktopOwnerBinding? binding, Guid thread) => binding is not null && binding.ConversationId == thread &&
        binding.OwnerClientId != Guid.Empty && binding.ServerPid > 1 && binding.ServerCreationFileTime > 0 &&
        binding.Incarnation != Guid.Empty && binding.RouterTrust != DesktopRouterTrust.Unverified &&
        (binding.SupportsUntrustedAppInput || binding.RouterTrust == DesktopRouterTrust.PublisherSigned);

    // Null when this adapter admits the binding. Both the provider's verdict and the binding's own router trust
    // must agree, so a provider that reports the exact path cannot lend it to a publisher-signed router.
    private string? Refusal(DesktopOwnerBinding binding, ICodexNativeProvider? authority = null) => Refusal((authority ?? provider).Authorize(binding), binding);
    private string? Refusal(CodexDeliveryAuthority authority, DesktopOwnerBinding binding) => authority switch
    {
        CodexDeliveryAuthority.ExactPinned when binding.RouterTrust == DesktopRouterTrust.ExactPinned => null,
        CodexDeliveryAuthority.UpdateTolerant when updateTolerant && binding.RouterTrust != DesktopRouterTrust.Unverified => null,
        CodexDeliveryAuthority.ObservationOnly => "codex_observation_only",
        CodexDeliveryAuthority.UnsupportedCapability => "unsupported_capability",
        _ => updateTolerant ? "unsupported_capability" : "native_client_profile_unverified",
    };
    private static SessionActivity MapActivity(DesktopSessionActivity activity) => activity switch
    {
        DesktopSessionActivity.Idle => SessionActivity.Idle,
        DesktopSessionActivity.Busy => SessionActivity.Busy,
        DesktopSessionActivity.ApprovalRequired => SessionActivity.ApprovalRequired,
        DesktopSessionActivity.Interrupted => SessionActivity.Interrupted,
        _ => SessionActivity.Unknown,
    };
    private static AdapterResult Deferred(string reason) => new(AdapterAdmission.DeferredNotSubmitted, reason);
    internal static AdapterDiscoveryDiagnostic DescribeDiscoveryFailure(DesktopAdapterException error)
    {
        string installed = error.InstalledVersion is { } version ? version + " installed" : "installed version unknown";
        // A build newer than every pin is the update case the owner asked the pane to name (lane broker-pins).
        string? newer = error.Code switch
        {
            "unsupported_desktop_version" when DesktopCompatibilityProfile.IsNewerThanEveryVerified(error.InstalledVersion)
                => AdapterDiscoveryDiagnostic.NewerThanVerified("Codex desktop", error.InstalledVersion!, DesktopCompatibilityProfile.VerifiedVersions),
            "unsupported_vscode_router" when VsCodeRouterCompatibilityProfile.IsNewerThanEveryVerified(error.InstalledVersion)
                => AdapterDiscoveryDiagnostic.NewerThanVerified("VS Code", error.InstalledVersion!, VsCodeRouterCompatibilityProfile.VerifiedVersions),
            "unsupported_vscode_profile" or "unsupported_running_vscode_profile" when VsCodeCompatibilityProfile.IsNewerThanEveryVerified(error.InstalledVersion)
                => AdapterDiscoveryDiagnostic.NewerThanVerified("Codex VS Code", error.InstalledVersion!, VsCodeCompatibilityProfile.VerifiedVersions),
            _ => null,
        };
        if (newer is not null) return new(error.Code, newer);
        string description = error.Code switch
        {
            "unsupported_desktop_version" => $"Codex desktop {installed}; verified {DesktopCompatibilityProfile.VerifiedVersions}.",
            "desktop_image_mismatch" => $"Codex desktop {installed}; public image does not match verified {DesktopCompatibilityProfile.VerifiedVersions}.",
            "unsupported_vscode_router" => $"VS Code {installed}; verified router {VsCodeRouterCompatibilityProfile.VerifiedVersions}.",
            "unsupported_vscode_profile" => $"Codex VS Code {installed}; verified extension {VsCodeCompatibilityProfile.VerifiedVersions} is unavailable.",
            "vscode_image_mismatch" => $"Codex VS Code {installed}; extension public image does not match verified {VsCodeCompatibilityProfile.VerifiedVersions}.",
            "unsupported_running_vscode_profile" => $"Codex VS Code {installed}; running engine does not match verified extension {VsCodeCompatibilityProfile.VerifiedVersions}.",
            "running_vscode_image_mismatch" => $"Codex VS Code {installed}; running engine public image does not match verified extension {VsCodeCompatibilityProfile.VerifiedVersions}.",
            "public_image_signature_untrusted" => $"Codex {installed}; Windows did not verify the public image signature.",
            "public_image_publisher_mismatch" => $"Codex {installed}; the public image is not signed by the expected publisher.",
            "public_image_location_unprotected" => $"Codex desktop {installed}; package files are writable outside the protected app location.",
            "public_image_trust_unavailable" => $"Codex {installed}; public image publisher trust could not be established.",
            // Fails closed: not an exact-pin mismatch, so no publisher evidence stands in and nothing is observed or woken.
            "pin_document_invalid" => "AgentBroker's pin document was refused (" + (DesktopCompatibilityProfile.PinDocumentError ?? "unknown reason")
                + "); Codex native discovery and wake are off until an AgentBroker module update replaces it.",
            // Lane 1108-n (N-broker-native-eligibility-reason-01): the configured Codex endpoint was not in the pipe listing, named
            // at once instead of a connect timeout read as adapter_unavailable (WindowsDesktopConnection.ConnectAsync). It says
            // no more than that: not which Codex build runs, nor why the endpoint was missing.
            "codex_endpoint_not_listed" => "AgentBroker did not find the Codex connection it needs. Native discovery and wake are "
                + "unavailable for this pass. Use the chat's mailbox if it registered one.",
            _ => "Codex native discovery failed" + (error.InstalledVersion is { } known ? "; installed version " + known : "") + "."
        };
        return new(error.Code, description);
    }
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        if (independentDelivery) await deliveryGate.WaitAsync();
        try
        {
            if (disposed) return;
            disposed = true; bindings.Clear(); publishedBindings = new Dictionary<SessionAddress, BindingObservation>();
            // The background observation stops at its next thread (each query is about 0.1 s), and is waited for so nothing
            // queries a lock after disposal.
            engineStop.Cancel();
            // Bounded (review of d9c2967, item 7): a Restart Manager call that hangs must not hang disposal under the gate. The
            // query was cancelled above; past its budget and a margin, disposal goes on and says so in the trace.
            try { await EngineObservation.WaitAsync(EngineObservationBudget + EngineDisposeMargin); }
            catch (TimeoutException) { System.Diagnostics.Trace.TraceWarning("AgentBroker: a Codex engine observation outlived disposal's wait."); }
            catch (Exception) { }
            var failures = new List<Exception>();
            try { await provider.DisposeAsync(); }
            catch (Exception error) { failures.Add(error); }
            if (independentDelivery)
                try { await deliveryProvider.DisposeAsync(); }
                catch (Exception error) { failures.Add(error); }
            if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
            if (failures.Count > 1) throw new AggregateException("Codex adapter shutdown failed.", failures);
        }
        finally { if (independentDelivery) deliveryGate.Release(); gate.Release(); }
    }
}
