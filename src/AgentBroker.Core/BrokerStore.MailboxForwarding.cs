namespace AgentBroker.Core;

public sealed partial class BrokerStore
{
    // A positive answer belongs to this pairing. Restart, revocation or a fresh pairing requires a new probe.
    private readonly Dictionary<Guid, (Guid Pairing, long ObservedAt)> mailboxForwardSupport = new();

    public bool IsMailboxOnlyOutbound(MessageReceipt receipt) =>
        receipt.InPrivateMailbox && !receipt.IncompletePublication &&
        receipt.Message.Sender.BrokerId == BrokerId && receipt.Message.Recipient.BrokerId != BrokerId;

    private bool MayStartDelivery(MessageReceipt receipt) =>
        MayDispatch(receipt) || IsMailboxOnlyOutbound(receipt) && !IsConflicted(receipt.Message.Id) &&
        MailboxPeerSupported(receipt.Message.Recipient.BrokerId);

    private bool MailboxPeerSupported(Guid peer) =>
        mailboxForwardSupport.TryGetValue(peer, out var observation) &&
        peerAuthorizations.GetValueOrDefault(peer) == observation.Pairing &&
        clock.GetElapsedTime(observation.ObservedAt) < TimeSpan.FromSeconds(30);

    public IReadOnlyList<PeerTrust> PeersWithWaitingMailboxMail()
    {
        lock (gate)
        {
            EnsureOpen();
            var waiting = state.Messages.Where(r => r.Status == MessageStatus.Accepted && r.Message.ExpiresAt > Now &&
                IsMailboxOnlyOutbound(r) && !IsConflicted(r.Message.Id)).Select(r => r.Message.Recipient.BrokerId).ToHashSet();
            return state.Peers.Where(p => waiting.Contains(p.BrokerId)).ToArray();
        }
    }

    public void ObserveMailboxPeer(PeerAuthorization pairing, bool supported)
    {
        lock (gate)
        {
            if (!IsPeerAuthorized(pairing)) return;
            if (supported) mailboxForwardSupport[pairing.BrokerId] = (pairing.Stamp, clock.GetTimestamp());
            else mailboxForwardSupport.Remove(pairing.BrokerId);
        }
    }

    public MessageReceipt? PeerReceiptWithText(Guid id, Guid peer)
    {
        lock (gate)
        {
            var receipt = FindReceiptWithText(id);
            if (receipt is null || IsConflicted(id) || receipt.IncompletePublication) return null;
            // A remote sender already knows its message and may reconcile the recipient's manual acknowledgement.
            // A remote recipient must never retrieve the held outbound text through the old receipt endpoint.
            return receipt.Message.Sender.BrokerId == peer || !receipt.InPrivateMailbox && receipt.Message.Recipient.BrokerId == peer
                ? receipt : null;
        }
    }

    public bool MayServePeerAttachment(MessageReceipt receipt, string pendingFetchReason)
    {
        lock (gate)
        {
            if (!receipt.InPrivateMailbox) return true;
            return IsMailboxOnlyOutbound(receipt) && !IsConflicted(receipt.Message.Id) &&
                MailboxPeerSupported(receipt.Message.Recipient.BrokerId) &&
                (receipt.Status == MessageStatus.Submitting || receipt.Status == MessageStatus.Accepted && receipt.Reason == pendingFetchReason);
        }
    }

}
