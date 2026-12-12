using AgentBroker.Core;
using AgentBroker.Protocol;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace AgentBroker.Worker;

// Tests replace the application boundary while retaining the actual control handler and snapshot mapping.
internal interface ILocalControlWorker
{
    WorkerOptions Options { get; }
    BrokerRuntime Runtime { get; }
    WebApplication Application { get; }
    string LocalAccessToken { get; }
    McpStatusView McpStatus { get; }
    LanProfileMonitor LanProfile { get; }
    void RequestExternalStop() => Application.Lifetime.StopApplication();
}

/// <summary>Local administration never shares the LAN listener or its trust domain.</summary>
public sealed class LocalControlServer : IAsyncDisposable
{
    private readonly ILocalControlWorker worker;
    public LocalControlServer(WorkerApplication worker) : this(new ApplicationControlWorker(worker)) { }
    internal LocalControlServer(ILocalControlWorker worker) => this.worker = worker;
    private sealed class ApplicationControlWorker(WorkerApplication worker) : ILocalControlWorker
    {
        public WorkerOptions Options => worker.Options;
        public BrokerRuntime Runtime => worker.Runtime;
        public WebApplication Application => worker.Application;
        public string LocalAccessToken => worker.LocalAccessToken;
        public McpStatusView McpStatus => worker.McpStatus;
        public LanProfileMonitor LanProfile => worker.LanProfile;
        public void RequestExternalStop() => worker.RequestExternalStop();
    }
    private readonly CancellationTokenSource stop = new();
    private Task[] listeners = [];
    public void Start()
    {
        if (listeners.Length != 0) throw new InvalidOperationException("Local control already started.");
        listeners = Enumerable.Range(0, 4).Select(_ => ListenAsync(stop.Token)).ToArray();
    }
    private async Task ListenAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var pipe = ControlPipeSecurity.CreateServer(worker.Options.ControlPipeName);
                await pipe.WaitForConnectionAsync(cancellationToken);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(20));
                ControlResponse response;
                ControlRequest? request = null;
                bool shouldStop = false;
                try
                {
                    request = JsonSerializer.Deserialize<ControlRequest>(await ReadFrameAsync(pipe, deadline.Token),
                        ControlProtocol.Json) ?? throw new InvalidDataException("Empty control request.");
                    deadline.CancelAfter(ControlProtocol.ServerTimeout(request.Operation));
                    response = await HandleAsync(request, deadline.Token);
                    shouldStop = request.Operation == "stop" && response.Success;
                }
                catch (Exception e) when (e is JsonException or ArgumentException or InvalidDataException or
                    IOException or UnauthorizedAccessException or BrokerException or HttpRequestException or OperationCanceledException)
                { response = new(false, e is BrokerException b ? b.Code : ControlProtocol.FailureCode(request?.Operation, e)); }
                byte[] frame = JsonSerializer.SerializeToUtf8Bytes(response, ControlProtocol.Json);
                if (frame.Length > ControlProtocol.MaximumFrameBytes)
                    frame = JsonSerializer.SerializeToUtf8Bytes(new ControlResponse(false, "control_response_limit"), ControlProtocol.Json);
                await pipe.WriteAsync(frame, deadline.Token);
                await pipe.WriteAsync("\n"u8.ToArray(), deadline.Token);
                await pipe.FlushAsync(deadline.Token);
                if (shouldStop) worker.RequestExternalStop();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or OperationCanceledException)
            { await Task.Delay(250, cancellationToken).ConfigureAwait(false); }
        }
    }
    public async Task<ControlResponse> HandleAsync(ControlRequest request, CancellationToken token)
    {
        switch (request.Operation)
        {
            case "status": return new(true, "ok", Snapshot());
            case "waiting-mail":
                var mail = worker.Runtime.Store.ReadWaitingMail();
                return new(true, "ok", WaitingMail: new(mail.BrokerId, mail.ObservedAtUtc, mail.NoticeAfterSeconds,
                    mail.Sessions.Select(row => new WaitingMailSessionView(row.Session.SessionId, row.Session.Incarnation,
                        row.PendingCount, row.QueuedCount, row.BlockedCount, row.BusyCount, row.UnobservedBlockedCount,
                        row.OldestBusyObservedAtUtc, row.OldestBusyObservedAgeMilliseconds)).ToArray()));
            case "peer-diagnostics":
                return new(true, "ok", PeerDiagnostics: await PeerDiagnostics.CollectAsync(worker.Runtime, token));
            case "connection":
                return new(true, "ok", Connection: new(LoopbackEndpoint() + "/mcp",
                    worker.Options.AllowUnauthenticatedLoopback ? null : worker.LocalAccessToken));
            case "pair-request" when request.Peer is { } peer:
                await worker.Runtime.Federation.RequestPairAsync(new(peer.BrokerId, peer.Name, peer.Endpoint,
                    peer.CertificateSha256, DateTimeOffset.UtcNow), token); break;
            // Lane 1211-revoke r5b (design H2): Success and the snapshot as before; the Code says what this approval established
            // (PairApproveOutcome). A failure is the federation's BrokerException, whose Code is its concrete class.
            case "pair-approve" when request.Id != Guid.Empty:
                return new(true, await worker.Runtime.Federation.ApprovePairOutcomeAsync(request.Id, token), Snapshot());
            case "pair-reject" when request.Id != Guid.Empty:
                worker.Runtime.Federation.RejectPair(request.Id); break;
            case ControlProtocol.PeerRevokeOperation when request.Id != Guid.Empty:
                worker.Runtime.Federation.RevokePeer(request.Id); break;
            case ControlProtocol.PeerRevokeNotifyOperation:
            {
                // Lane 1211-revoke (design r3): only the pairing the owner armed (broker, certificate and token, compared under the
                // pairing and store locks) is revoked here, and the other broker is told after every lock is released. A pairing
                // that changed since it was shown, or none at all: peer_revoke_stale, nothing changed. No token (Guid.Empty, the
                // pane's answer when it never read one) and no certificate match no saved trust, so they are stale here too. The
                // token is the pairing's generation (design r4), so a revoke armed before this worker restarted is stale as well.
                if (request.Peer is not { } selected) return new(true, PeerRevokeNotice.Stale, Snapshot());
                RevokedPairing? revoked = worker.Runtime.Federation.RevokePeerForNotice(selected.BrokerId, trust =>
                    string.Equals(trust.CertificateSha256, selected.CertificateSha256, StringComparison.OrdinalIgnoreCase) &&
                    worker.Runtime.Store.PairingToken(trust) == request.Id);
                if (revoked is null) return new(true, PeerRevokeNotice.Stale, Snapshot());
                string told = await worker.Runtime.Federation.NotifyRevokedAsync(revoked, token);
                return new(true, PeerRevokeNotice.PeerRevokedPrefix + told, Snapshot());
            }
            case ControlProtocol.PairingsOperation:
            {
                var notices = worker.Runtime.Federation.PairingNotices;
                return new(true, "ok", Pairings: new(worker.Runtime.Store.BrokerId,
                    worker.Runtime.Store.PairingTokens().Take(32).Select(p => new PairingTokenView(PairedView(p.Peer), p.Token, p.PairingId ?? Guid.Empty)).ToArray(),
                    // r5 (Codex L's finding 2): current refusals first, then the newest revokes.
                    AgentBroker.Worker.Federation.PeerFederation.SelectPairingNotices(
                        notices.Where(n => n.Kind == PairingNoticeView.RefusedByPeer), notices.Where(n => n.Kind != PairingNoticeView.RefusedByPeer), 32)
                        .Select(n => new PairingNoticeView(n.BrokerId, n.Name, n.CertificateSha256, n.Kind, n.AtUtc, n.Token)).ToArray()));
            }
            // Lane attach-pairing (the owner's decision of 2026-12-04): pairing grants file permission, so the per-broker choice
            // is gone. A pane that predates this lane still sends this operation from its "Allow or stop attachments" action; it
            // gets this answer, never "ok", and its own failure text, so nothing reads as a saved change. Nothing is read or
            // written, whatever the Id or Value.
            case PeerAttachmentsOperation: return new(false, PeerAttachmentsRetired);
            case "session-private" when request.SessionId is not null:
                worker.Runtime.SetSessionPreference(request.SessionId, request.Value, null); break;
            case "session-muted" when request.SessionId is not null:
                worker.Runtime.SetSessionPreference(request.SessionId, null, request.Value); break;
            // Lane 1109-q (DESIGN 1.5.3, 1.5.4): the owner's wake controls. The control pipe admits the current Windows account
            // (ControlPipeSecurity), so a change authorizes the account, not a click. No MCP tool reaches any of them.
            // Lane 1129-wake: every eligible chat is wakeable unless stopped, so the owner's grant became Wake this chat again:
            // codex-wake-allow ends one stop named by its own id (never a home index, so a stale list cannot allow another pair).
            // It needs no switch, because it only ends an opt-out.
            case CodexWakeControl.Allow when request.Id != Guid.Empty && request.HomeIndex is null:
                if (worker.Runtime.CodexQueue is not { } allowing) throw new BrokerException("codex_wake_off", "Queued Codex wake is off.");
                // R2: only a saved change is success; the code names why not (codex_wake_not_saved, codex_wake_unknown_grant,
                // codex_wake_unavailable).
                if (allowing.AllowStopped(request.Id) is { Outcome: not "saved" } refusedAllow)
                    throw new BrokerException("codex_wake_" + refusedAllow.Outcome, "The change was not saved.");
                return new(true, CodexWakeControl.Allowed, Snapshot());
            // Lane 1129-wake: the 1.10.9 names codex-wake-revoke and codex-wake-revoke-grant are gone. Only a 1.10.9 pane sent
            // them, and it cannot read this worker's view anyway; a 1.10.9 worker rejects these new names.
            case CodexWakeControl.Stop when request.Id != Guid.Empty && request.HomeIndex is { } revokeHome:
                if (worker.Runtime.CodexQueue is not { } revoking) throw new BrokerException("codex_wake_off", "Queued Codex wake is off.");
                // In force in memory either way; not saved is reported, never shown as done.
                if (revoking.RevokeOwner(request.Id, revokeHome) is { Outcome: not "saved" } unsavedRevoke)
                    throw new BrokerException("codex_wake_revoke_" + unsavedRevoke.Outcome, "The revocation was not saved.");
                return new(true, CodexWakeControl.Stopped, Snapshot());
            // R5 and R7: a stop by its own id, whatever homes are configured now; only that thread-and-home pair is touched.
            case CodexWakeControl.StopRetry when request.Id != Guid.Empty:
                if (worker.Runtime.CodexQueue is not { } clearing) throw new BrokerException("codex_wake_off", "Queued Codex wake is off.");
                if (clearing.RevokeGrant(request.Id) is { Outcome: not "saved" } unsavedClear)
                    throw new BrokerException("codex_wake_revoke_" + unsavedClear.Outcome, "The revocation was not saved.");
                return new(true, CodexWakeControl.Stopped, Snapshot());
            case "approval-observation":
                worker.Runtime.SetApprovalObservation(request.ApprovalPromptCount, request.ApprovalObservedAtUtc); break;
            case "stop": return new(true, "stopping");
            default: return new(false, "unknown_control_operation");
        }
        return new(true, "ok", Snapshot());
    }
    private string LoopbackEndpoint() => worker.Application.Urls.FirstOrDefault(u => u.StartsWith("http://127.0.0.1:", StringComparison.Ordinal))
        ?? "http://127.0.0.1:" + worker.Options.LoopbackPort;
    public BrokerSnapshot Snapshot()
    {
        var runtime = worker.Runtime;
        var local = worker.Options.EnableLan ? runtime.Federation.LocalAdvertisement : null;
        string? lanEndpoint = local?.Endpoint;
        var directory = runtime.Store.Directory();
        // Lane attach-pairing R3: one read of the pairings for both the Paired list and the attachment view, so the pane can
        // never see this worker's AllowedBrokers differ from its Paired list and call it an older worker.
        var peers = runtime.Store.Peers();
        var mcp = worker.McpStatus;
        // Attributions travel only for generic inboxes still in the directory, so the snapshot stays bounded
        // by the directory rather than by the tracker's history.
        var listed = directory.Where(s => s.Adapter == "mcp").Select(s => (s.Address.SessionId, s.Address.Incarnation)).ToHashSet();
        var attributed = mcp.Inboxes?.Where(inbox => listed.Contains((inbox.SessionId, inbox.Incarnation))).ToArray();
        mcp = mcp with { Inboxes = attributed is { Length: > 0 } ? attributed : null };
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (runtime.Store.SenderVerificationDiagnostic is { } senderIssue) errors["sender_verification"] = senderIssue;
        foreach (var error in runtime.AdapterErrors) errors.TryAdd(error.Key, error.Value);
        var notes = new Dictionary<string, string>(runtime.AdapterNotes, StringComparer.Ordinal);
        var discovery = runtime.Federation.DiscoveryStatus;
        string? discoveryText = discovery switch
        {
            "discovery_waiting_for_private_lan" => "Automatic broker discovery is waiting for a private LAN.",
            "discovery_unavailable_manual_pairing_available" => "Automatic broker discovery is unavailable. AgentBroker will retry. You can still pair by invitation.",
            "manual_pairing_available" => "Use an invitation to pair brokers while automatic discovery is off.",
            _ => null
        };
        if (discoveryText is not null) notes[ControlProtocol.PeerDiscoveryNoteKey] = discovery + ": " + discoveryText;
        return new(runtime.Store.BrokerId, worker.Options.Name, LoopbackEndpoint(), lanEndpoint,
            runtime.Federation.Discovered.Take(32).Select(Peer).ToArray(),
            peers.Select(PairedView).ToArray(),
            runtime.Federation.PairingOffers.Take(32).Select(p => new PairingView(p.RequestId, Peer(p.Peer),
                p.VerificationCode, p.ExpiresAt, p.Outbound, p.LocalApproved, p.RemoteApproved)).ToArray(),
            directory.Select(s => new SessionView(s.Address.SessionId, s.Address.Incarnation,
                s.Label, s.Adapter, s.Activity.ToString(), s.Capabilities.HasFlag(SessionCapabilities.Receive),
                s.Capabilities.HasFlag(SessionCapabilities.WakeIdle), s.IsPrivate, runtime.IsMuted(s.Address.SessionId),
                runtime.EngineBindingOf(s) is { } engine ? new EngineBindingView(engine.Bound, engine.Reason) : null)).ToArray(),
            errors,
            local?.CertificateSha256, mcp, LanProfile(lanEndpoint),
            DroppedNotices(runtime.Store.DroppedNotices()),
            notes.Count == 0 ? null : notes,
            runtime.Federation.ClockObservations is { Count: > 0 } clocks ? clocks.Take(32).ToArray() : null,
            runtime.ApprovalObservationView is { } approval ? new ApprovalPromptView(approval.State, approval.VisiblePromptCount, approval.ObservedAtUtc) : null,
            AttachmentsSnapshot(runtime, peers), runtime.CodexQueue?.View());
    }

    // The retired per-broker attachment choice (lane attach-pairing) and the code that answers it.
    internal const string PeerAttachmentsOperation = "peer-attachments";
    internal const string PeerAttachmentsRetired = "attachments_follow_pairing";

    // Absent while attachments are off and leave nothing behind, so that snapshot is exactly the one before lane F.
    private static AttachmentsView? AttachmentsSnapshot(BrokerRuntime runtime, IReadOnlyList<PeerTrust> peers) =>
        runtime.Attachments?.View(peers) is { } view && (view.Enabled || view.InboxFiles > 0 || view.QuarantineUnavailable == true)
            ? view : null;

    // Absent while none was dropped, so the snapshot is unchanged for a worker that has nothing to report.
    public static NoticeDropView? DroppedNotices(NoticeDrops drops) => drops.Total == 0 ? null
        : new(drops.SenderUnavailable, drops.StoreFull, drops.QueueFull, drops.LastUtc);
    // The rule Allow LAN access creates names this executable and the advertised port. Hosted inside another
    // process (the test harnesses) the rule read is refused as unavailable; the category is still read.
    private LanProfileView? LanProfile(string? lanEndpoint) =>
        Uri.TryCreate(lanEndpoint, UriKind.Absolute, out var endpoint) && System.Net.IPAddress.TryParse(endpoint.Host, out var address)
            ? worker.LanProfile.Snapshot(address, Environment.ProcessPath ?? "", endpoint.Port) : null;
    private static PeerView Peer(BrokerAdvertisement peer) => new(peer.BrokerId, peer.Name, peer.Endpoint, peer.CertificateSha256);
    // A saved trust as the status lists it and as the pairings read pairs it with its token: one builder, so they always agree.
    private static PeerView PairedView(PeerTrust peer) => new(peer.BrokerId, peer.Name, peer.Endpoint, peer.CertificateSha256);
    internal static async Task<byte[]> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        using var frame = new MemoryStream();
        var buffer = new byte[1];
        while (await stream.ReadAsync(buffer, token) == 1)
        {
            if (buffer[0] == (byte)'\n')
            {
                if (frame.Length == 0) throw new InvalidDataException("Empty control frame.");
                return frame.ToArray();
            }
            if (frame.Length >= ControlProtocol.MaximumFrameBytes) throw new InvalidDataException("Control frame exceeds limit.");
            frame.WriteByte(buffer[0]);
        }
        throw new IOException("Incomplete control frame.");
    }
    public async ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { await Task.WhenAll(listeners); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        stop.Dispose();
    }
}
