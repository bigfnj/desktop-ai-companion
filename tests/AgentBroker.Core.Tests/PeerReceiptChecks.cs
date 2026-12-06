using AgentBroker.Core;

// N-agentbroker-peer-expired-01: a paired broker's verified Expired was recorded as Refused with reason recipient_receipt,
// so the sender's notice said its recipient refused a message that had expired unread over there. Each label names the rule
// a mutation of BrokerStore.RecordPeerReceipt or the notice wording must break.
internal static class PeerReceiptChecks
{
    public static int Run(string root)
    {
        int passed = 0;
        void Check(bool condition, string label)
        {
            if (!condition) throw new InvalidOperationException(label);
            passed++;
        }
        var clock = new Clock();
        using var store = new BrokerStore(Path.Combine(root, "peer-receipt"), clock: clock);
        Guid peerId = Guid.NewGuid();
        store.AuthorizePeer(new(peerId, "Synthetic peer", "https://192.0.2.9/", new string('F', 64), clock.GetUtcNow()));
        var sender = new BrokerSession(new(store.BrokerId, "claude:peer-receipt-sender", Guid.NewGuid()), "Synthetic sender", "claude-native",
            // Busy, so the notices this check expects stay queued instead of being claimed ahead of the next forward.
            SessionCapabilities.Receive | SessionCapabilities.WakeIdle | SessionCapabilities.Reply, SessionActivity.Busy, clock.GetUtcNow().AddMinutes(2));
        store.Register(sender);
        var remote = new SessionAddress(peerId, "codex:peer-receipt-recipient", Guid.NewGuid());
        BrokerMessage Forwarded(string text)
        {
            var message = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, sender.Address, remote, text, clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(30));
            store.Accept(message, store.BrokerId);
            if (store.BeginDelivery()?.Message.Id != message.Id) throw new InvalidOperationException("Synthetic forward was not claimed.");
            store.CompleteDelivery(store.FindReceipt(message.Id)!, MessageStatus.Submitted, "peer_receipt");
            return message;
        }
        string? NoticeAbout(BrokerMessage message) => store.Messages(sender.Address)
            .Where(r => r.Message.Sender.SessionId == BrokerStore.NoticeSessionId && r.Message.Text.Contains(message.Id.ToString(), StringComparison.Ordinal))
            .Select(r => r.Message.Text).SingleOrDefault();

        var lapsed = Forwarded("Synthetic message the paired broker lets expire.");
        var settled = store.RecordPeerReceipt(store.FindReceipt(lapsed.Id)!, remote, peerId, MessageStatus.Expired);
        Check(settled.Status == MessageStatus.Refused && settled.Reason == "peer_expired",
            "PEER_EXPIRED_REASON: a paired broker's Expired is recorded as Refused with reason peer_expired");
        Check(NoticeAbout(lapsed) is { } expiredNotice && expiredNotice.Contains("expired at the recipient's paired broker", StringComparison.Ordinal) &&
            !expiredNotice.Contains("was refused by its recipient", StringComparison.Ordinal),
            "PEER_EXPIRED_NOTICE: the sender's notice says the message expired at the paired broker, not that its recipient refused it");

        // A recipient's own Refused acknowledgement reaches this broker as the paired broker's receipt with reason
        // recipient_receipt (BrokerStore.RecordRecipientReceipt), in every release since the first.
        var refused = Forwarded("Synthetic message the remote recipient refuses.");
        var declined = store.RecordPeerReceipt(store.FindReceipt(refused.Id)!, remote, peerId, MessageStatus.Refused, "recipient_receipt");
        Check(declined.Status == MessageStatus.Refused && declined.Reason == "recipient_receipt" &&
            NoticeAbout(refused) is { } refusedNotice && refusedNotice.Contains("was refused by its recipient", StringComparison.Ordinal),
            "PEER_REFUSED_UNCHANGED: a remote recipient's own refusal still reads as refused by its recipient");
        foreach (string reason in new[] { "recipient_replaced", "recipient_unavailable", "recipient_cannot_receive", "private_session", "recipient_queue_full", "message_limit" })
        {
            var message = Forwarded("Synthetic known peer refusal.");
            Check(store.RecordPeerReceipt(store.FindReceipt(message.Id)!, remote, peerId, MessageStatus.Refused, reason).Reason == reason,
                "PEER_KNOWN_REASON: only recognized refusal metadata survives receipt reconciliation");
            // X2 (AgentBroker next campaign 2026-11-08): the paired broker refused it, so the notice must not blame this one.
            if (reason != "recipient_replaced")
                Check(NoticeAbout(message) is { } peerNotice && peerNotice.Contains("refused by the recipient's paired broker " + peerId, StringComparison.Ordinal) &&
                    peerNotice.Contains("(" + reason + ")", StringComparison.Ordinal) && !peerNotice.Contains("refused by this broker", StringComparison.Ordinal),
                    "PEER_REFUSAL_ATTRIBUTED: a paired broker's refusal reason is attributed to that broker, not this one");
        }
        // Lane 1108-f (N-audit-1106-060): a refusal the paired broker made itself before delivery (adapter_unavailable,
        // native_admission_refused) or one this broker cannot read is that broker's, so it is recorded as peer_receipt and its
        // notice no longer says the recipient refused a message no recipient saw.
        foreach (string? reason in new[] { "unknown_future_code", "bad\nprivate_reason", "RECIPIENT_REPLACED", new string('x', 81), null,
            "adapter_unavailable", "native_admission_refused" })
        {
            var message = Forwarded("Synthetic unrecognized peer refusal.");
            Check(store.RecordPeerReceipt(store.FindReceipt(message.Id)!, remote, peerId, MessageStatus.Refused, reason).Reason == "peer_receipt",
                "PEER_UNKNOWN_REASON: malformed or unrecognized peer text never becomes receipt metadata");
            Check(NoticeAbout(message) is { } peerNotice && peerNotice.Contains("ended at the recipient's paired broker without a Delivered receipt (peer_receipt)",
                StringComparison.Ordinal) && !peerNotice.Contains("was refused by its recipient", StringComparison.Ordinal),
                "PEER_OWN_REFUSAL_NOT_RECIPIENT: a refusal the recipient did not make never reads as refused by its recipient");
        }
        var expiredWithReason = Forwarded("Synthetic expired peer metadata.");
        Check(store.RecordPeerReceipt(store.FindReceipt(expiredWithReason.Id)!, remote, peerId, MessageStatus.Expired, "recipient_replaced").Reason == "peer_expired",
            "PEER_EXPIRED_REASON_PRIORITY: expiry keeps its special meaning regardless of supplied refusal metadata");
        var deliveredWithReason = Forwarded("Synthetic successful peer metadata.");
        Check(store.RecordPeerReceipt(store.FindReceipt(deliveredWithReason.Id)!, remote, peerId, MessageStatus.Delivered, "recipient_replaced").Reason == "recipient_receipt",
            "PEER_REASON_STATUS_SCOPE: refusal metadata never decorates a successful receipt");

        // X2 control: a local recipient that lost Receive after admission is refused by THIS broker at delivery, and its notice
        // still says so. (One that cannot receive is refused at admission, before any record or notice exists.)
        var mute = new BrokerSession(new(store.BrokerId, "codex:peer-receipt-local-mute", Guid.NewGuid()), "Synthetic local recipient", "codex-native",
            SessionCapabilities.Receive | SessionCapabilities.WakeIdle, SessionActivity.Busy, clock.GetUtcNow().AddMinutes(2));
        store.Register(mute);
        var local = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, sender.Address, mute.Address, "Synthetic local refusal.",
            clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(30));
        store.Accept(local, store.BrokerId);
        store.Register(mute with { Capabilities = SessionCapabilities.WakeIdle });
        store.BeginDelivery();
        Check(store.FindReceipt(local.Id) is { Status: MessageStatus.Refused, Reason: "recipient_cannot_receive" } &&
            NoticeAbout(local) is { } localNotice && localNotice.Contains("was refused by this broker before delivery (recipient_cannot_receive)", StringComparison.Ordinal) &&
            !localNotice.Contains("paired broker", StringComparison.Ordinal),
            "LOCAL_REFUSAL_ATTRIBUTED: a local refusal still reads as refused by this broker");
        var now = clock.GetUtcNow();
        BrokerMessage Incoming(DateTimeOffset created) => new(Guid.NewGuid(), Guid.NewGuid(), null, remote, sender.Address,
            "Synthetic paired clock check.", created, created.AddMinutes(10));
        MessageReceipt? Admit(BrokerMessage message, out string? reason)
        {
            reason = null;
            try { return store.Accept(message, message.Sender.BrokerId); }
            catch (BrokerException error) { reason = error.Code; return null; }
        }
        var ahead = Incoming(now.AddMinutes(5));
        var accepted = Admit(ahead, out _);
        var retry = Admit(ahead, out _);
        Check(accepted is { Status: MessageStatus.Accepted } && accepted.Message == ahead && retry == accepted &&
            store.Messages(sender.Address).Count(r => r.Message.Id == ahead.Id) == 1,
            "PEER_CLOCK_LEAD_ACCEPTED: five minutes ahead preserves the original message and same-id retry");
        var localAhead = ahead with { Id = Guid.NewGuid(), Sender = sender.Address, Recipient = remote };
        Check(Admit(localAhead, out var localReason) is null && localReason == "invalid_message",
            "PEER_CLOCK_LOCAL_BOUND: a local caller five minutes ahead is still refused");
        var boundary = Incoming(now.AddMinutes(10));
        var beyond = Incoming(boundary.CreatedAt.AddTicks(1));
        Check(Admit(boundary, out _) is { Status: MessageStatus.Accepted } &&
            Admit(beyond, out var leadReason) is null && leadReason == "sender_clock_ahead" && store.FindReceipt(beyond.Id) is null,
            "PEER_CLOCK_LEAD_BOUND: ten minutes is accepted and one tick beyond it is refused before admission");
        bool FinalRetryRetires(MessageStatus outcome)
        {
            var incoming = Incoming(clock.GetUtcNow());
            store.Register(sender with { LeaseUntil = clock.GetUtcNow().AddMinutes(2) });
            store.Accept(incoming, peerId);
            var first = store.RecordRecipientReceipt(incoming.Id, sender.Address, store.BrokerId, outcome, SenderPrincipal.BrokerToken, out bool changed);
            var deadline = incoming.ExpiresAt.AddDays(1);
            clock.Now = deadline.AddTicks(-1);
            store.Register(sender with { LeaseUntil = deadline.AddMinutes(1) });
            var retained = store.RecordRecipientReceipt(incoming.Id, sender.Address, store.BrokerId, outcome, SenderPrincipal.BrokerToken, out bool repeated);
            clock.Now = deadline;
            try { store.RecordRecipientReceipt(incoming.Id, sender.Address, store.BrokerId, outcome, SenderPrincipal.BrokerToken); }
            catch (BrokerException error) when (error.Code == "recipient_mismatch")
            {
                return changed && !repeated && retained.Status == outcome && retained.UpdatedAt == first.UpdatedAt &&
                    store.FindReceipt(incoming.Id) is null;
            }
            return false;
        }
        Check(FinalRetryRetires(MessageStatus.Delivered) && FinalRetryRetires(MessageStatus.Refused),
            "ACK_FINAL_RETENTION: a paired message's duplicate final acknowledgement is retained one tick before its deadline and absent at the deadline");
        foreach (bool amendment in new[] { false, true })
            foreach (bool peerFirst in new[] { false, true })
                Check(PeerReadBoundaries(root, amendment, peerFirst),
                    "PEER_RECEIPT_READ_BOUNDARY: a paired receipt read expires and prunes ordinary and corrected messages on the local deadline while preserving peer visibility");

        return passed;
    }

    private static bool PeerReadBoundaries(string root, bool amendment, bool peerFirst)
    {
        var clock = new Clock();
        using var store = new BrokerStore(Path.Combine(root, $"peer-read-{amendment}-{peerFirst}"), clock: clock);
        var peer = Guid.NewGuid();
        var otherPeer = Guid.NewGuid();
        var remote = new SessionAddress(peer, "codex:peer-author", Guid.NewGuid());
        var recipient = new BrokerSession(new(store.BrokerId, "codex:peer-reader", Guid.NewGuid()), "Reader", "codex-native",
            SessionCapabilities.Receive | SessionCapabilities.WakeIdle, SessionActivity.Idle, clock.Now.AddMinutes(2));
        store.AuthorizePeer(new(peer, "Peer", "https://192.0.2.9/", new string('F', 64), clock.Now));
        store.AuthorizePeer(new(otherPeer, "Other peer", "https://192.0.2.10/", new string('E', 64), clock.Now));
        store.Register(recipient);
        var original = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, remote, recipient.Address, "Synthetic original.",
            clock.Now, clock.Now.AddMinutes(1));
        store.Accept(original, peer);
        var target = original;
        if (amendment)
        {
            target = original with { Id = Guid.NewGuid(), Text = "Synthetic correction.", AmendsMessageId = original.Id };
            store.Accept(target, peer);
        }
        store.RecordRecipientReceipt(target.Id, recipient.Address, store.BrokerId, MessageStatus.Held);
        var privateOutbound = original with { Id = Guid.NewGuid(), Sender = recipient.Address, Recipient = remote };
        store.Accept(privateOutbound, store.BrokerId, SenderPrincipal.Unverified);
        var tombstoned = original with { Id = Guid.NewGuid(), Sender = recipient.Address, Recipient = remote };
        var outbound = store.Accept(tombstoned, store.BrokerId);
        store.RecordPeerReceipt(outbound, remote, peer, MessageStatus.Delivered);
        if (store.PeerReceiptWithText(privateOutbound.Id, peer) is not null ||
            store.PeerReceiptWithText(tombstoned.Id, peer) is not null || store.FindReceipt(tombstoned.Id)?.Message.Text != "") return false;

        var cutoff = target.ExpiresAt.AddDays(1);
        foreach (var now in new[] { target.ExpiresAt.AddTicks(-1), target.ExpiresAt, cutoff.AddTicks(-1), cutoff })
        {
            clock.Now = now;
            // Capture the first result before the other lookup can advance this store.
            MessageReceipt? local = null;
            if (!peerFirst) local = store.FindReceipt(target.Id);
            var paired = store.PeerReceiptWithText(target.Id, peer, amendment);
            if (peerFirst) local = store.FindReceipt(target.Id);
            if (now == cutoff)
            {
                if (paired is not null || local is not null) return false;
            }
            else
            {
                var expected = now < target.ExpiresAt ? MessageStatus.Held : MessageStatus.Expired;
                if (paired?.Status != expected || paired.Message != target ||
                    local?.Status != expected || local.Message != target) return false;
            }
            if (store.PeerReceiptWithText(target.Id, otherPeer, amendment) is not null ||
                store.PeerReceiptWithText(target.Id, peer, !amendment) is not null) return false;
        }
        return true;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 29, 4, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
