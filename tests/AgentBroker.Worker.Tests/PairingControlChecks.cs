using System.Text.Json;
using AgentBroker.Core;
using AgentBroker.Protocol;
using AgentBroker.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Previous = AgentBroker.Worker.Tests.PreDiscoveryStatus;

// Lane 1211-revoke (AgentBroker 2.1.0, design r3): the worker's side of the pane's Revoke sharing, through the real
// LocalControlServer over a real store. peer-revoke-notify revokes only the pairing the pane armed (its broker, certificate and
// pairing token) and tells the other broker only then; the old peer-revoke keeps its behaviour; the separate pairings read
// carries each saved trust's token; the ordinary status gains no member, so an older pane's strict reader still reads it.
// The federation here delegates the revoke to the store and records each notice instead of sending it; the real federation's
// notice is checked between paired nodes (tests/AgentBroker.Network.Tests, PeerRevocationChecks).
internal static class PairingControlChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        var federation = new RecordingFederation();
        await using var fixture = new ToolFixture("pairing-control", federation: federation);
        federation.Store = fixture.Store;
        DateTimeOffset now = fixture.Clock.GetUtcNow();
        string cert(char ch) => new(ch, 64);
        PeerTrust b = fixture.Store.AuthorizePeer(new(Guid.NewGuid(), "Synthetic Bravo", "https://192.0.2.41:7433/", cert('B'), now), Guid.NewGuid());
        PeerTrust c = fixture.Store.AuthorizePeer(new(Guid.NewGuid(), "Synthetic Charlie", "https://192.0.2.42:7433/", cert('C'), now), Guid.NewGuid());
        PeerTrust d = fixture.Store.AuthorizePeer(new(Guid.NewGuid(), "Synthetic Delta", "https://192.0.2.43:7433/", cert('D'), now), Guid.NewGuid());
        federation.Notices = [new(c.BrokerId, c.Name, c.CertificateSha256, PairingNoticeView.RefusedByPeer, now, fixture.Store.PairingToken(c)!.Value)];
        await using var worker = new PairingControlWorker(fixture);
        await using var control = new LocalControlServer(worker);
        static PeerView View(PeerTrust trust) => new(trust.BrokerId, trust.Name, trust.Endpoint, trust.CertificateSha256);
        bool Saved(PeerTrust trust) => fixture.Store.Peers().Any(peer => peer.BrokerId == trust.BrokerId);
        // A handler that throws fails the label of the request that made it throw, never the whole run.
        async Task<ControlResponse> Ask(ControlRequest request)
        {
            try { return await control.HandleAsync(request, default); }
            catch (Exception error) when (error is not OutOfMemoryException) { return new(false, "threw " + error.GetType().Name); }
        }

        // The ordinary status: no new member, and the frozen older pane's strict reader still reads all of it.
        ControlResponse status = await Ask(new("status"));
        string json = JsonSerializer.Serialize(status, ControlProtocol.Json);
        Previous.ControlResponse? older = null;
        try { older = JsonSerializer.Deserialize<Previous.ControlResponse>(json, Previous.ControlProtocol.Json); }
        catch (JsonException) { }
        check(status.Success && !json.Contains("\"pairings\"", StringComparison.Ordinal) &&
            !json.Contains("\"pairingNotices\"", StringComparison.Ordinal) && !json.Contains("\"token\"", StringComparison.Ordinal) &&
            older?.Snapshot?.BrokerId == fixture.Store.BrokerId && older.Snapshot.Paired.Length == 3,
            "PAIRING_CONTROL_STATUS_SHAPE: the status carries no pairings, notices or tokens, and an older pane's strict reader reads it");

        // The pairings read: this broker's ID, every saved trust exactly as the status lists it with its token, and the notices
        // with theirs; no snapshot.
        ControlResponse pairings = await Ask(new(ControlProtocol.PairingsOperation));
        check(pairings is { Success: true, Code: "ok", Snapshot: null, Pairings: { } view } && view.BrokerId == fixture.Store.BrokerId &&
            view.Pairings.Length == 3 && fixture.Store.Peers().All(trust => view.Pairings.Count(row => row.Peer == View(trust) &&
                row.Token == fixture.Store.PairingToken(trust)) == 1) &&
            status.Snapshot?.Paired.All(peer => view.Pairings.Count(row => row.Peer == peer) == 1) == true &&
            view.Notices.SingleOrDefault() is { Kind: PairingNoticeView.RefusedByPeer } notice && notice.BrokerId == c.BrokerId &&
            notice.Token == fixture.Store.PairingToken(c),
            "PAIRING_CONTROL_PAIRINGS_READ: the pairings read reports each saved trust as the status lists it with its token, each notice's token, and this broker's ID");
        Guid Token(PeerTrust trust) => pairings.Pairings!.Pairings.Single(row => row.Peer.BrokerId == trust.BrokerId).Token;

        // A token the read did not report (a pairing that changed after it was shown) revokes and tells nothing.
        ControlResponse wrongToken = await Ask(new(ControlProtocol.PeerRevokeNotifyOperation, Guid.NewGuid(), View(b)));
        check(wrongToken is { Success: true, Code: PeerRevokeNotice.Stale } && Saved(b) && federation.Told.Count == 0,
            "PAIRING_CONTROL_STALE_TOKEN: a revoke naming another pairing token answers stale, keeps the pairing and tells nobody");

        // The right token under another certificate revokes and tells nothing.
        ControlResponse otherCert = await Ask(new(ControlProtocol.PeerRevokeNotifyOperation, Token(b),
            View(b) with { CertificateSha256 = cert('E') }));
        check(otherCert is { Success: true, Code: PeerRevokeNotice.Stale } && Saved(b) && federation.Told.Count == 0,
            "PAIRING_CONTROL_STALE_CERT: a revoke naming the pairing token under another certificate answers stale and changes nothing");

        // No selection at all (no peer, no token, or a broker that is not saved) revokes and tells nothing.
        ControlResponse[] unselected =
        [
            await Ask(new(ControlProtocol.PeerRevokeNotifyOperation, Token(b))),
            await Ask(new(ControlProtocol.PeerRevokeNotifyOperation, Guid.Empty, View(b))),
            await Ask(new(ControlProtocol.PeerRevokeNotifyOperation, Token(b), View(b) with { BrokerId = Guid.NewGuid() })),
        ];
        check(unselected.All(answer => answer is { Success: true, Code: PeerRevokeNotice.Stale }) && fixture.Store.Peers().Count == 3 &&
            federation.Told.Count == 0,
            "PAIRING_CONTROL_STALE_UNSELECTED: a revoke with no peer, no token or an unsaved broker answers stale and changes nothing");

        // A re-pair between the read and the revoke issues a new token, so the token the pane was shown no longer matches.
        Guid shownD = Token(d);
        PeerTrust repaired = fixture.Store.AuthorizePeer(d with { PairedAt = now }, Guid.NewGuid());
        ControlResponse afterRepair = await Ask(new(ControlProtocol.PeerRevokeNotifyOperation, shownD, View(d)));
        check(fixture.Store.PairingToken(repaired) != shownD && afterRepair is { Code: PeerRevokeNotice.Stale } && Saved(d) &&
            federation.Told.Count == 0,
            "PAIRING_CONTROL_STALE_REPAIRED: a revoke armed before the same broker was paired again answers stale and keeps the new pairing");

        // The exact pairing: revoked here, then told, and the answer carries what the other broker said. A certificate in
        // another letter case is the same certificate.
        ControlResponse selected = await Ask(new(ControlProtocol.PeerRevokeNotifyOperation, Token(b),
            View(b) with { CertificateSha256 = b.CertificateSha256.ToLowerInvariant() }));
        check(selected is { Success: true } && selected.Code == PeerRevokeNotice.PeerRevokedPrefix + PeerRevokeNotice.Notified &&
            !Saved(b) && federation.Told.SingleOrDefault() is { } told && told.Peer == b && told.PairingId is not null &&
            selected.Snapshot?.Paired.All(peer => peer.BrokerId != b.BrokerId) == true,
            "PAIRING_CONTROL_SELECTED_REVOKE: the armed pairing is revoked here, then the other broker is told once, and the answer names its reply");

        // The old peer-revoke: by broker ID, "ok", and nobody is told.
        ControlResponse legacy = await Ask(new(ControlProtocol.PeerRevokeOperation, c.BrokerId));
        check(legacy is { Success: true, Code: "ok" } && !Saved(c) && federation.Told.Count == 1 && federation.Revoked.SequenceEqual([c.BrokerId]),
            "PAIRING_CONTROL_LEGACY_REVOKE: the old peer-revoke still revokes by broker ID, answers ok and tells nobody");

        // r5 (Codex L's finding 2): a current refusal listed after 32 newer past revokes still reaches the pane.
        var refusal = new PeerPairingNotice(d.BrokerId, d.Name, d.CertificateSha256, PairingNoticeView.RefusedByPeer, now, Guid.NewGuid());
        federation.Notices = [.. Enumerable.Range(0, 32).Select(i => new PeerPairingNotice(Guid.NewGuid(), "Past " + i, cert('A'),
            PairingNoticeView.RevokedByPeer, now.AddMinutes(1 + i))), refusal];
        ControlResponse prioritized = await Ask(new(ControlProtocol.PairingsOperation));
        check(prioritized.Pairings?.Notices is { Length: 32 } shown && shown.Count(n => n.Kind == PairingNoticeView.RefusedByPeer && n.BrokerId == d.BrokerId) == 1 &&
            shown.Select(n => n.AtUtc).SequenceEqual(shown.Select(n => n.AtUtc).Order()),
            "PAIRING_CONTROL_REFUSALS_FIRST: the pairings read keeps a current refusal ahead of past revokes, at most 32, oldest first");

        // Lane 1211-revoke r5b (design H2): pair-approve answers Success with the snapshot and the federation's outcome as its Code;
        // a classified failure is the federation's BrokerException, whose Code the pipe listener answers. The outcomes themselves
        // are decided by the real federation between two nodes (tests/AgentBroker.Network.Tests, PairingHandshakeChecks).
        Guid approveId = Guid.NewGuid();
        var answered = new List<ControlResponse>();
        foreach (string outcome in new[] { PairApproveOutcome.Paired, PairApproveOutcome.PairedLocal, PairApproveOutcome.ApprovedWaiting })
        {
            federation.Outcome = outcome;
            answered.Add(await Ask(new("pair-approve", approveId)));
        }
        federation.Outcome = null;
        ControlResponse failed = await Ask(new("pair-approve", approveId));
        check(answered.Select(answer => answer.Code).SequenceEqual([PairApproveOutcome.Paired, PairApproveOutcome.PairedLocal, PairApproveOutcome.ApprovedWaiting]) &&
            answered.All(answer => answer.Success && answer.Snapshot?.BrokerId == fixture.Store.BrokerId) &&
            failed.Code == "threw BrokerException" && federation.Approved.Count == 4 && federation.Approved.All(id => id == approveId),
            "PAIRING_CONTROL_APPROVE_CODE: pair-approve answers Success with the snapshot and the federation's outcome as its Code, and a failure is the federation's classified BrokerException");
    }

    private sealed class RecordingFederation : IPeerFederation
    {
        internal BrokerStore? Store;
        internal List<RevokedPairing> Told { get; } = [];
        internal List<Guid> Revoked { get; } = [];
        internal IReadOnlyList<PeerPairingNotice> Notices = [];
        public IReadOnlyList<PeerPairingNotice> PairingNotices => Notices;
        public IReadOnlyList<BrokerAdvertisement> Discovered => [];
        public IReadOnlyList<PairingOffer> PairingOffers => [];
        public BrokerAdvertisement LocalAdvertisement => throw new NotSupportedException();
        public Guid? AuthenticatePeer(HttpContext context) => null;
        public void MapEndpoints(WebApplication application) { }
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task RequestPairAsync(BrokerAdvertisement peer, CancellationToken token) => throw new NotSupportedException();
        public Task ApprovePairAsync(Guid requestId, CancellationToken token) => throw new NotSupportedException();
        // r5b: the outcome to answer, or null to fail with a classified BrokerException.
        internal string? Outcome;
        internal List<Guid> Approved { get; } = [];
        public Task<string> ApprovePairOutcomeAsync(Guid requestId, CancellationToken token)
        {
            Approved.Add(requestId);
            return Outcome is { } outcome ? Task.FromResult(outcome)
                : Task.FromException<string>(new BrokerException(PairApproveOutcome.NoAnswer, "Synthetic failure."));
        }
        public void RejectPair(Guid requestId) { }
        public void RevokePeer(Guid brokerId) { Revoked.Add(brokerId); Store!.RevokePeer(brokerId); }
        public RevokedPairing? RevokePeerForNotice(Guid brokerId, Func<PeerTrust, bool>? selected = null) =>
            Store!.RevokePeerForNotice(brokerId, selected);
        public Task<string> NotifyRevokedAsync(RevokedPairing revoked, CancellationToken token)
        { Told.Add(revoked); return Task.FromResult(PeerRevokeNotice.Notified); }
        public Task<PeerDirectory> GetDirectoryAsync(PeerTrust peer, CancellationToken token) => throw new NotSupportedException();
        public Task<MessageReceipt> SubmitAsync(PeerTrust peer, BrokerMessage message, CancellationToken token) => throw new NotSupportedException();
        public Task<MessageReceipt?> GetReceiptAsync(PeerTrust peer, Guid messageId, CancellationToken token) => Task.FromResult<MessageReceipt?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class PairingControlWorker : ILocalControlWorker, IAsyncDisposable
    {
        public BrokerRuntime Runtime { get; }
        public WorkerOptions Options { get; }
        public WebApplication Application { get; }
        public string LocalAccessToken => "synthetic-unused";
        public McpStatusView McpStatus => new(false, null, null, []);
        public LanProfileMonitor LanProfile => throw new InvalidOperationException("LAN observation was not requested.");
        internal PairingControlWorker(ToolFixture fixture)
        {
            Runtime = fixture.Runtime;
            Options = new(fixture.Root, "Synthetic pairing control", 0, 0, false) { EnableBrokerDiscovery = false };
            Application = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = fixture.Root }).Build();
        }
        public ValueTask DisposeAsync() => Application.DisposeAsync();
    }
}
