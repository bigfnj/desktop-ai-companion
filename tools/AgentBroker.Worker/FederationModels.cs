using AgentBroker.Core;
using AgentBroker.Protocol;

namespace AgentBroker.Worker;

public sealed record BrokerAdvertisement(Guid BrokerId, string Name, string Endpoint,
    string CertificateSha256, DateTimeOffset SeenAt);
public sealed record PairingOffer(Guid RequestId, BrokerAdvertisement Peer,
    string VerificationCode, DateTimeOffset ExpiresAt, bool Outbound,
    bool LocalApproved = false, bool RemoteApproved = false);
public sealed record PeerDirectory(Guid BrokerId, IReadOnlyList<BrokerSession> Sessions);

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
    void RejectPair(Guid requestId);
    void RevokePeer(Guid brokerId);
    Task<PeerDirectory> GetDirectoryAsync(PeerTrust peer, CancellationToken token);
    Task<MessageReceipt> SubmitAsync(PeerTrust peer, BrokerMessage message, CancellationToken token);
    Task<MessageReceipt?> GetReceiptAsync(PeerTrust peer, Guid messageId, CancellationToken token);
    Task<MessageReceipt?> SubmitAmendmentAsync(PeerTrust peer, BrokerMessage message, bool mailboxOnly, CancellationToken token)
        => Task.FromResult<MessageReceipt?>(null);
    Task<MessageReceipt?> GetAmendmentReceiptAsync(PeerTrust peer, BrokerMessage expected, CancellationToken token)
        => Task.FromResult<MessageReceipt?>(null);
}
