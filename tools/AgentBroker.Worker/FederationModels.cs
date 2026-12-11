using AgentBroker.Core;
using AgentBroker.Protocol;

namespace AgentBroker.Worker;

public sealed record BrokerAdvertisement(Guid BrokerId, string Name, string Endpoint,
    string CertificateSha256, DateTimeOffset SeenAt);
public sealed record PairingOffer(Guid RequestId, BrokerAdvertisement Peer,
    string VerificationCode, DateTimeOffset ExpiresAt, bool Outbound,
    bool LocalApproved = false, bool RemoteApproved = false);
public sealed record PeerDirectory(Guid BrokerId, IReadOnlyList<BrokerSession> Sessions);
// Lane 1211-revoke: what this broker learned about a pairing from the other side; Kind is a PairingNoticeView constant.
// CertificateSha256 is the pinned identity of the trust the notice is about, so the pane attributes it by broker ID AND
// certificate (design r2, J's finding 5).
// Token: for a refusal, BrokerStore.PairingToken of the pairing generation it was observed under; empty for a revoke.
public sealed record PeerPairingNotice(Guid BrokerId, string Name, string CertificateSha256, string Kind, DateTimeOffset AtUtc,
    Guid Token = default);

public interface IMailboxOnlyPeerFederation
{
    Task<bool> SupportsMailboxOnlyAsync(PeerTrust peer, CancellationToken token);
    Task<MessageReceipt?> SubmitMailboxOnlyAsync(PeerTrust peer, BrokerMessage message, CancellationToken token);

}

public interface IPeerFederation : IAsyncDisposable
{
    string? DiscoveryStatus => null;
    IReadOnlyList<PeerClockView> ClockObservations => [];
    IReadOnlyList<BrokerAdvertisement> Discovered { get; }
    IReadOnlyList<PairingOffer> PairingOffers { get; }
    BrokerAdvertisement LocalAdvertisement { get; }
    Guid? AuthenticatePeer(HttpContext context);
    void MapEndpoints(WebApplication application);
    Task StartAsync(CancellationToken token);
    // Requests an offer only. Both local users must separately compare and approve its full code.
    Task RequestPairAsync(BrokerAdvertisement peer, CancellationToken token);
    Task ApprovePairAsync(Guid requestId, CancellationToken token);
    // Lane 1211-revoke r5b (design H2): the same approval with its outcome, a PairApproveOutcome success code, or a BrokerException
    // whose Code is the concrete failure class. A federation without outcomes approves and answers "ok", as before 2.1.0.
    async Task<string> ApprovePairOutcomeAsync(Guid requestId, CancellationToken token)
    { await ApprovePairAsync(requestId, token); return "ok"; }
    void RejectPair(Guid requestId);
    void RevokePeer(Guid brokerId);
    // Lane 1211-revoke: RevokePeer (offers for that broker cancelled whether or not a trust is saved) that also returns the
    // exact trust removed and its pair id, read under the pairing lock, for NotifyRevokedAsync to send after every lock is
    // released. A federation without notices revokes and returns null (nothing to tell).
    // With selected (design r3), only a saved trust it accepts is revoked, under the pairing lock; otherwise nothing changes.
    RevokedPairing? RevokePeerForNotice(Guid brokerId, Func<PeerTrust, bool>? selected = null)
    { if (selected is null) RevokePeer(brokerId); return null; }
    // A PeerRevokeNotice code: what the other broker answered. Called only after the local revoke committed.
    Task<string> NotifyRevokedAsync(RevokedPairing revoked, CancellationToken token) => Task.FromResult(PeerRevokeNotice.NotSupported);
    IReadOnlyList<PeerPairingNotice> PairingNotices => [];
    Task<PeerDirectory> GetDirectoryAsync(PeerTrust peer, CancellationToken token);
    Task<MessageReceipt> SubmitAsync(PeerTrust peer, BrokerMessage message, CancellationToken token);
    Task<MessageReceipt?> GetReceiptAsync(PeerTrust peer, Guid messageId, CancellationToken token);
    Task<MessageReceipt?> SubmitAmendmentAsync(PeerTrust peer, BrokerMessage message, bool mailboxOnly, CancellationToken token)
        => Task.FromResult<MessageReceipt?>(null);
    Task<MessageReceipt?> GetAmendmentReceiptAsync(PeerTrust peer, BrokerMessage expected, CancellationToken token)
        => Task.FromResult<MessageReceipt?>(null);
}
