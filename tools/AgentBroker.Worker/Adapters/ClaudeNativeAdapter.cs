using AgentBroker.Core;
using AgentBroker.ClaudeAdapter;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AgentBroker.Worker.Adapters;

// UpdateTolerant: a PublisherSignedObservation discovered while update-tolerant delivery is in effect (the owner's
// decision of 2026-11-02). It is deliverable only through an adapter that has the mode on too (ClaudeNativeAdapter.Deliverable).
public enum ClaudeDiscoveryProvenance { Unverified, ExactPinned, PublisherSignedObservation, UpdateTolerant }

public sealed record ClaudeNativeCandidate(NativeTarget Target, string? Status)
{
    // The historical constructor grants no authority to an unpinned target.
    public ClaudeDiscoveryProvenance Provenance { get; init; } =
        EngineProfile.Find(Target.EngineVersion, Target.ImageSha256) is not null
            ? ClaudeDiscoveryProvenance.ExactPinned : ClaudeDiscoveryProvenance.Unverified;
    public bool CanDeliver => Provenance == ClaudeDiscoveryProvenance.ExactPinned &&
        EngineProfile.Find(Target.EngineVersion, Target.ImageSha256) is not null;
    public Guid NativeSessionIncarnation
    {
        get
        {
            string pipe = CanonicalPeerTarget.Parse(Target.PipePath).CanonicalPath;
            string identity = string.Create(CultureInfo.InvariantCulture, $"claude-peer-v1|{Target.ProcessId}|{Target.StartFileTime}|{pipe}|{Target.SessionId}");
            return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16));
        }
    }
}

public interface IClaudeNativeProvider : IAsyncDisposable
{
    IReadOnlyList<AdapterDiscoveryDiagnostic> DiscoveryDiagnostics => Array.Empty<AdapterDiscoveryDiagnostic>();
    bool DiscoveryCensusComplete => true;
    Task<IReadOnlyList<ClaudeNativeCandidate>> DiscoverAsync(CancellationToken token);
    Task<ClaudeNativeCandidate?> RefreshAsync(int processId, CancellationToken token);
    Task<SubmissionResult> SubmitAsync(NativeTarget target, NativeMessage message, CancellationToken token);
}

/// <summary>Registry hints plus unchanged native peer admission. Credentials are opt-in and Submit-only.</summary>
public sealed class ClaudeNativeAdapter : ILocalAgentAdapter
{
    private readonly IClaudeNativeProvider provider;
    private readonly bool enablePeerCredentials;
    private readonly bool updateTolerant;
    private readonly TimeProvider clock;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<SessionAddress, ClaudeNativeCandidate> candidates = [];
    // The last discovery pass's process bindings, replaced whole so whoami reads it without the async gate.
    private volatile (SessionAddress Address, long ProcessId, ulong StartFileTime)[] processIndex = [];
    private bool disposed;
    private bool discoveryCensusComplete;
    // The trace reports this pass's observed rows. Only a complete census can establish an absence.
    private volatile IReadOnlyList<DiscoveryTraceRow>? lastDiscoveryTrace;
    // Most recently observed IDs first, with ordinal session ID breaking ties within a pass.
    private KeyValuePair<string, Guid>[] traceCensus = [];
    public IReadOnlyList<DiscoveryTraceRow>? LastDiscoveryTrace => lastDiscoveryTrace;
    public string Id => "claude-native";
    public IReadOnlyList<AdapterDiscoveryDiagnostic> DiscoveryDiagnostics => provider.DiscoveryDiagnostics;
    public bool DiscoveryCensusComplete => discoveryCensusComplete;

    public ClaudeNativeAdapter(bool enablePeerCredentials = false, bool updateTolerantDelivery = false)
        : this(new ClaudeNativeProvider(enablePeerCredentials, updateTolerantDelivery), enablePeerCredentials,
            updateTolerantDelivery: updateTolerantDelivery) { }
    public ClaudeNativeAdapter(IClaudeNativeProvider provider, bool enablePeerCredentials = false, TimeProvider? clock = null,
        bool updateTolerantDelivery = false)
    {
        this.provider = provider; this.enablePeerCredentials = enablePeerCredentials; this.clock = clock ?? TimeProvider.System;
        updateTolerant = enablePeerCredentials && updateTolerantDelivery;
    }

    /// <summary>Whether update-tolerant delivery is in effect here (the module's claudeUpdateTolerantDelivery, with credentials).</summary>
    internal bool UpdateTolerantDelivery => updateTolerant;

    public async Task<IReadOnlyList<BrokerSession>> DiscoverAsync(Guid brokerId, CancellationToken token)
    {
        if (brokerId == Guid.Empty) throw new BrokerException("invalid_session", "Broker identity is required.");
        await gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            discoveryCensusComplete = false;
            var rows = await provider.DiscoverAsync(token);
            bool complete = provider.DiscoveryCensusComplete;
            if (rows.Count > 32) throw new BrokerException("session_limit", "Native Claude directory exceeded its bound.");
            var found = new Dictionary<SessionAddress, ClaudeNativeCandidate>();
            var result = new List<BrokerSession>();
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                if (!Valid(row)) { complete = false; continue; }
                var address = new SessionAddress(brokerId, "claude:" + row.Target.SessionId, row.NativeSessionIncarnation);
                if (!found.TryAdd(address, row)) { complete = false; continue; }
                result.Add(new(address, "Claude " + row.Target.SessionId[..8], Id, enablePeerCredentials && Deliverable(row)
                    ? SessionCapabilities.Receive | SessionCapabilities.WakeIdle | SessionCapabilities.Reply : SessionCapabilities.None,
                    Activity(row.Status), clock.GetUtcNow().AddSeconds(30)));
            }
            candidates.Clear(); foreach (var pair in found) candidates.Add(pair.Key, pair.Value);
            processIndex = found.Select(pair => (pair.Key, (long)pair.Value.Target.ProcessId, pair.Value.Target.StartFileTime)).ToArray();
            discoveryCensusComplete = complete;
            var renewed = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var session in result) renewed[session.Address.SessionId] = session.Address.Incarnation;
            var omitted = traceCensus.Where(pair => !renewed.ContainsKey(pair.Key));
            lastDiscoveryTrace = renewed.Select(pair => new DiscoveryTraceRow(pair.Key, pair.Value, "renewed"))
                .Concat(omitted.Where(pair => complete)
                    .Select(pair => new DiscoveryTraceRow(pair.Key, pair.Value, "absent")))
                .OrderBy(row => row.SessionId, StringComparer.Ordinal).ToArray();
            var observed = renewed.OrderBy(pair => pair.Key, StringComparer.Ordinal);
            // History evicted during partial scans has no evidence of closure. A complete scan
            // has just reported its missing IDs and must not report them again.
            traceCensus = complete ? observed.ToArray()
                : observed.Concat(omitted).Take(ClaudeNativeProvider.MaximumCandidateCount).ToArray();
            return result;
        }
        finally { gate.Release(); }
    }

    public Task<AdapterResult> SubmitAsync(BrokerMessage message, CancellationToken token) => SubmitAsync(message, null, token);

    // One Claude process hosts one session, so the process ID and exact OS creation time name it; a reused ID never matches.
    public SessionAddress? FindSessionByProcess(int processId, ulong startFileTime)
    {
        var matches = processIndex.Where(entry => entry.ProcessId == processId && entry.StartFileTime == startFileTime).ToArray();
        return matches.Length == 1 ? matches[0].Address : null;
    }

    public async Task<AdapterResult> SubmitAsync(BrokerMessage message, PeerSenderInfo? sender, CancellationToken token)
    {
        try { await gate.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return Deferred("native_submission_wait_cancelled"); }
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!enablePeerCredentials) return new(AdapterAdmission.Refused, "claude_credentials_disabled");
            if (!candidates.TryGetValue(message.Recipient, out var previous)) return Deferred("native_session_unavailable");
            // A signature alone permits observation only. Refuse before refresh, transport or credentials.
            if (!Deliverable(previous)) return new(AdapterAdmission.Refused, "claude_observation_only");
            ClaudeNativeCandidate? fresh;
            try { fresh = await provider.RefreshAsync(previous.Target.ProcessId, token); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            { return Deferred("native_metadata_unavailable"); }
            if (fresh is null || !Valid(fresh) || fresh.NativeSessionIncarnation != message.Recipient.Incarnation)
                return Deferred("native_owner_changed");
            if (!Deliverable(fresh)) return new(AdapterAdmission.Refused, "claude_observation_only");
            // An unpinned build is trusted for the image discovery attested, never for whatever the refresh found since.
            if (!fresh.CanDeliver && !string.Equals(fresh.Target.ImageSha256, previous.Target.ImageSha256, StringComparison.OrdinalIgnoreCase))
                return new(AdapterAdmission.Refused, "claude_image_changed");
            if (fresh.Status != "idle") return Deferred(fresh.Status switch
            {
                "busy" or "shell" => "native_recipient_busy",
                "waiting" => "native_recipient_awaiting_approval",
                _ => "native_recipient_activity_unknown",
            });
            // Immediate metadata refresh occurred before any credential handling. The native gate is
            // authoritative for actual mode/settings and the idle snapshot can race with GUI activity.
            var native = new NativeMessage(message.Id, fresh.Target.SessionId, PeerMessageFormatter.Format(message, sender), RecipientMode.Unknown,
                DelegateNativeAdmission: true, Activity: NativeActivity.Idle);
            try
            {
                var result = await provider.SubmitAsync(fresh.Target, native, token);
                return result.Status switch
                {
                    SubmissionStatus.SubmittedUnconfirmed => new(AdapterAdmission.Submitted, "native_write_unconfirmed"),
                    SubmissionStatus.Held => Deferred("native_not_submitted"),
                    SubmissionStatus.Refused when result.Reason == "native_transport_unavailable" => Deferred("native_transport_unavailable"),
                    SubmissionStatus.Refused => new(AdapterAdmission.Refused, RefusalReason(result.Reason)),
                    _ => new(AdapterAdmission.Uncertain, "native_admission_unconfirmed"),
                };
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or TimeoutException)
            { return new(AdapterAdmission.Uncertain, RaisedReason(ex)); }
        }
        finally { gate.Release(); }
    }

    // An exception out of the native submission, recorded with its cause (N-broker-161-03), as 1.6.1 does for Codex
    // (CodexNativeAdapter.RaisedReason, A-broker-08): each one carried the generic native_submission_uncertain, which
    // N-agentbroker-uncertain-parked-01 cannot diagnose. The outcome stays Uncertain. Only the library's typed
    // native_transport_unavailable result proves that no user frame was started. An arbitrary
    // IClaudeNativeProvider.SubmitAsync exception promises no such boundary. The library raises
    // no coded exception, so there is no _<code> form; access is Claude's own case.
    private static string RaisedReason(Exception error) => error switch
    {
        IOException => "native_uncertain_raised_io",
        UnauthorizedAccessException => "native_uncertain_raised_access",
        OperationCanceledException => "native_uncertain_raised_cancelled",
        TimeoutException => "native_uncertain_raised_timeout",
        _ => "native_submission_uncertain",
    };

    private static string RefusalReason(string reason) => reason switch
    {
        "unsupported_engine_profile" or "invalid_native_message" or "native_inbound_denied" or
        "invalid_native_target" or "native_identity_mismatch" or "native_publisher_unverified" or
        "credential_start_mismatch" or "native_identity_changed" or "native_image_path_mismatch" or
        "invalid_credential" => reason,
        _ => "native_admission_refused",
    };

    private static bool Valid(ClaudeNativeCandidate candidate) => candidate.Target.ProcessId > 1 && candidate.Target.StartFileTime > 0 &&
        Guid.TryParseExact(candidate.Target.SessionId, "D", out Guid id) && id != Guid.Empty && id.ToString("D") == candidate.Target.SessionId &&
        (candidate.CanDeliver || candidate.Provenance is ClaudeDiscoveryProvenance.PublisherSignedObservation or ClaudeDiscoveryProvenance.UpdateTolerant &&
            candidate.Target.ImageSha256.Length == 64 && candidate.Target.ImageSha256.All(Uri.IsHexDigit));
    // An exact pin, or under update-tolerant delivery (the owner's decision of 2026-11-02) a signed image discovery attested.
    // The provider's refresh before each send and NativePeerAdapter's publisher check on the connected image still decide it.
    private bool Deliverable(ClaudeNativeCandidate candidate) => candidate.CanDeliver ||
        updateTolerant && candidate.Provenance == ClaudeDiscoveryProvenance.UpdateTolerant;
    private static SessionActivity Activity(string? status) => status switch
    {
        "idle" => SessionActivity.Idle,
        "busy" or "shell" => SessionActivity.Busy,
        "waiting" => SessionActivity.ApprovalRequired,
        _ => SessionActivity.Unknown,
    };
    private static AdapterResult Deferred(string reason) => new(AdapterAdmission.DeferredNotSubmitted, reason);
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try { if (disposed) return; disposed = true; candidates.Clear(); processIndex = []; await provider.DisposeAsync(); }
        finally { gate.Release(); }
    }
}
