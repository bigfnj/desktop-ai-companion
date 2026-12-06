namespace AgentBroker.Core;

public sealed partial class BrokerStore
{
    // A positive answer belongs to this pairing. Restart, revocation or a fresh pairing requires a new probe.
    private readonly Dictionary<Guid, (Guid Pairing, long ObservedAt)> mailboxForwardSupport = new();

    // Route and storage are independent. An older ordinary original keeps this route across claims and restarts.
    // Only Accepted records can start delivery. A previously submitted original stays in receipt reconciliation.
    public bool IsMailboxOnlyOutbound(MessageReceipt receipt) =>
        !receipt.IncompletePublication && (receipt.InPrivateMailbox || receipt.Principal == SenderPrincipal.Legacy) &&
        receipt.Message.Sender.BrokerId == BrokerId && receipt.Message.Recipient.BrokerId != BrokerId;

    private bool MayForwardMailbox(MessageReceipt receipt) =>
        IsMailboxOnlyOutbound(receipt) && !IsConflicted(receipt.Message.Id) &&
        (receipt.InPrivateMailbox || evidence.Failure is null);

    private bool MayStartDelivery(MessageReceipt receipt)
    {
        if (receipt.Message.AmendsMessageId.HasValue && receipt.Message.Recipient.BrokerId != state.BrokerId &&
            receipt.Status == MessageStatus.Accepted && receipt.Reason is
                ("peer_amendment_required" or "amendment_predecessor_unavailable" or "amendment_evidence_unavailable") &&
            Now - receipt.UpdatedAt < TimeSpan.FromMinutes(1))
            return false;
        return MayDispatch(receipt) || MayForwardMailbox(receipt) && MailboxPeerSupported(receipt.Message.Recipient.BrokerId);
    }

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
                MayForwardMailbox(r)).Select(r => r.Message.Recipient.BrokerId).ToHashSet();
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

    public MessageReceipt? PeerReceiptWithText(Guid id, Guid peer) => PeerReceiptWithText(id, peer, amendment: false);

    public MessageReceipt? PeerReceiptWithText(Guid id, Guid peer, bool amendment)
    {
        lock (gate)
        {
            EnsureOpen();
            ExpireReceipts();
            var receipt = state.Messages.Find(r => r.Message.Id == id);
            if (receipt is null || IsConflicted(id) || receipt.IncompletePublication) return null;
            if (receipt.Message.AmendsMessageId.HasValue != amendment) return null;
            // A remote sender already knows its message and may reconcile the recipient's manual acknowledgement.
            // A remote recipient must never retrieve the held outbound text through the old receipt endpoint.
            return receipt.Message.Sender.BrokerId == peer || receipt.Message.Recipient.BrokerId == peer &&
                !receipt.InPrivateMailbox && !IsMailboxOnlyOutbound(receipt)
                ? receipt : null;
        }
    }

    public bool MayServePeerAttachment(MessageReceipt receipt, string pendingFetchReason)
    {
        lock (gate)
        {
            if (!receipt.InPrivateMailbox && !IsMailboxOnlyOutbound(receipt)) return true;
            return MayForwardMailbox(receipt) &&
                MailboxPeerSupported(receipt.Message.Recipient.BrokerId) &&
                (receipt.Status == MessageStatus.Submitting || receipt.Status == MessageStatus.Accepted &&
                    receipt.Reason == pendingFetchReason && (receipt.InPrivateMailbox || receipt.ClaimNonce != Guid.Empty));
        }
    }

}
