using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Federation;
using AgentBroker.Worker.Security;

internal static class AmendmentForwardChecks
{
    internal static async Task PairAsync(Node source, Node destination)
    {
        await source.Federation.RequestPairAsync(destination.Advertisement, default);
        await destination.Federation.ApprovePairAsync(destination.Federation.PairingOffers.Single().RequestId, default);
        await source.Federation.ApprovePairAsync(source.Federation.PairingOffers.Single().RequestId, default);
    }

    internal static async Task RunAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        await using var source = await Node.Create(Path.Combine(scratch, "amend-source"), clock, identity);
        await using var target = await Node.Create(Path.Combine(scratch, "amend-target"), clock, identity);
        await PairAsync(source, target);
        var sender = source.Register("revision-author");
        var recipient = target.Register("revision-reader");
        void Advance(TimeSpan elapsed)
        {
            clock.Advance(elapsed);
            source.Store.Register(sender with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
            target.Store.Register(recipient with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
        }
        var trusted = new LocalSenderAssessment(SenderPrincipal.StdioOrigin);
        await using var runtime = new BrokerRuntime(source.Store, source.Federation, []);
        var peer = source.Store.Peers().Single();
        int ordinaryPosts = 0, linkedPosts = 0, mailboxPosts = 0;
        bool supportsAmendments = false;
        target.Pairing.BeforeMessages = _ => { ordinaryPosts++; return Task.FromResult(false); };
        target.Pairing.BeforeAmendment = context =>
        {
            if (context.Request.Method == "POST")
            {
                if (context.Request.Path.Value!.EndsWith("/mailbox-only/messages", StringComparison.Ordinal)) mailboxPosts++;
                else linkedPosts++;
            }
            if (!supportsAmendments) context.Response.StatusCode = 404;
            return Task.FromResult(!supportsAmendments);
        };
        var first = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "First version", null, 0, source.Store.BrokerId, trusted);
        await runtime.DeliverAsync(source.Store.BeginDeliveryClaim()!, default);
        var revision = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Second version", null, 0,
            source.Store.BrokerId, trusted, first.Message.Id);
        await runtime.DeliverAsync(source.Store.BeginDeliveryClaim()!, default);
        check(ordinaryPosts == 1 && linkedPosts == 1 && target.Store.FindReceipt(revision.Message.Id) is null &&
            source.Store.FindReceipt(revision.Message.Id) is { Status: MessageStatus.Accepted, Reason: "peer_amendment_required", Attempts: 0 },
            "AMENDMENT_UNSUPPORTED_PEER_HOLDS");
        supportsAmendments = true;
        var following = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Ordinary follow-up", null, 0,
            source.Store.BrokerId, trusted);
        Advance(TimeSpan.FromSeconds(6));
        var followingClaim = source.Store.BeginDeliveryClaim();
        check(followingClaim?.Message == following.Message, "AMENDMENT_HELD_PEER_ALLOWS_FOLLOWING_MAIL");
        await runtime.DeliverAsync(followingClaim!, default);
        check(target.Store.FindReceipt(following.Message.Id)?.Message == following.Message && source.Store.BeginDeliveryClaim() is null,
            "AMENDMENT_HELD_PEER_BACKOFF");
        Advance(TimeSpan.FromSeconds(54));
        await runtime.DeliverAsync(source.Store.BeginDeliveryClaim()!, default);
        check(ordinaryPosts == 2 && linkedPosts == 2 && target.Store.FindReceipt(revision.Message.Id)?.Message == revision.Message &&
            source.Store.FindReceipt(revision.Message.Id)?.Status == MessageStatus.Submitted, "AMENDMENT_PAIRED_LINKED_SUBMISSION");
        check(await source.Federation.GetReceiptAsync(peer, revision.Message.Id, default) is null &&
            (await source.Federation.GetAmendmentReceiptAsync(peer, revision.Message, default))?.Message == revision.Message,
            "AMENDMENT_RECEIPT_ROUTE");
        var restricted = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Manual correction", null, 0,
            source.Store.BrokerId, new LocalSenderAssessment(SenderPrincipal.Unverified), first.Message.Id);
        await runtime.RefreshMailboxPeersAsync(source.Federation, default);
        await runtime.DeliverAsync(source.Store.BeginDeliveryClaim()!, default);
        check(mailboxPosts == 1 && ordinaryPosts == 2 && linkedPosts == 2 &&
            target.Store.FindReceipt(restricted.Message.Id) is { Reason: SenderAdmission.PairedMailboxReason } manual &&
            manual.Message == restricted.Message && !target.Store.AcceptedForDelivery(recipient.Address, 16).Any(r => r.Message.Id == restricted.Message.Id),
            "AMENDMENT_PAIRED_MAILBOX_ONLY");
        bool wrongReference = false;
        try { await source.Federation.GetAmendmentReceiptAsync(peer, revision.Message with { AmendsMessageId = Guid.NewGuid() }, default); }
        catch (InvalidDataException) { wrongReference = true; }
        check(wrongReference, "AMENDMENT_PEER_RECEIPT_BINDS_REFERENCE");

        var laterParent = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Next topic", null, 0,
            source.Store.BrokerId, trusted);
        var early = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Updated next topic", null, 0,
            source.Store.BrokerId, trusted, laterParent.Message.Id);
        // Model a submitted predecessor absent from the receiver's restored store. Run the child
        // through the real delivery loop and the peer, then restore the parent by its normal route.
        var parentClaim = source.Store.BeginDeliveryClaim()!;
        if (parentClaim.Message != laterParent.Message || !source.Store.TryCompleteDelivery(parentClaim, MessageStatus.Submitted, null, out _))
            throw new InvalidOperationException("Could not establish the submitted predecessor fixture.");
        await runtime.DeliverAsync(source.Store.BeginDeliveryClaim()!, default);
        check(target.Store.FindReceipt(early.Message.Id) is null && source.Store.FindReceipt(early.Message.Id) is
            { Status: MessageStatus.Accepted, Reason: "amendment_predecessor_unavailable", Attempts: 0 },
            "AMENDMENT_PEER_NEEDS_RETAINED_PREDECESSOR");
        // A fresh selector has no process-local five-second exclusion. The stored retry time still applies.
        var selector = new DeferredDeliveryClaims(source.Store);
        Advance(TimeSpan.FromSeconds(6));
        check(selector.BeginDelivery() is null, "AMENDMENT_PREDECESSOR_HOLDS_DURING_RETRY");
        await source.Federation.SubmitAsync(peer, laterParent.Message, default);
        Advance(TimeSpan.FromSeconds(54));
        await runtime.DeliverAsync(source.Store.BeginDeliveryClaim()!, default);
        check(target.Store.FindReceipt(early.Message.Id)?.Message == early.Message, "AMENDMENT_AFTER_PREDECESSOR_ARRIVES");

        var waitingEvidence = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Wait for storage", null, 0,
            source.Store.BrokerId, trusted, laterParent.Message.Id);
        using (File.Open(Path.Combine(target.Directory, "broker-admission.jsonl"), FileMode.Open, FileAccess.Read, FileShare.None))
            await runtime.DeliverAsync(source.Store.BeginDeliveryClaim()!, default);
        check(target.Store.FindReceipt(waitingEvidence.Message.Id) is null && source.Store.FindReceipt(waitingEvidence.Message.Id) is
            { Status: MessageStatus.Accepted, Reason: "amendment_evidence_unavailable", Attempts: 0 }, "AMENDMENT_PEER_EVIDENCE_OUTAGE");
        Advance(TimeSpan.FromSeconds(6));
        check(selector.BeginDelivery() is null, "AMENDMENT_EVIDENCE_HOLDS_DURING_RETRY");
        var newest = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Final wording", null, 0,
            source.Store.BrokerId, trusted, laterParent.Message.Id);
        var unrelated = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Ordinary while waiting", null, 0,
            source.Store.BrokerId, trusted);
        var ordinaryClaim = selector.BeginDelivery();
        check(ordinaryClaim?.Message == unrelated.Message, "AMENDMENT_HELD_CORRECTIONS_KEEP_ORDER");
        await runtime.DeliverAsync(ordinaryClaim!, default);
        check(selector.BeginDelivery() is null && target.Store.FindReceipt(unrelated.Message.Id)?.Message == unrelated.Message,
            "AMENDMENT_SECOND_CORRECTION_STILL_WAITING");
        Advance(TimeSpan.FromSeconds(54));
        await runtime.DeliverAsync(selector.BeginDelivery()!, default);
        check(target.Store.FindReceipt(waitingEvidence.Message.Id)?.Message == waitingEvidence.Message, "AMENDMENT_AFTER_EVIDENCE_RECOVERS");
        await runtime.DeliverAsync(selector.BeginDelivery()!, default);
        var corrections = target.Store.Messages(recipient.Address).Select(r => r.Message.Id)
            .Where(id => id == waitingEvidence.Message.Id || id == newest.Message.Id);
        check(corrections.SequenceEqual(new[] { waitingEvidence.Message.Id, newest.Message.Id }),
            "AMENDMENT_PEER_RECEIVES_CORRECTIONS_IN_ORDER");

        // A fresh mailbox-only batch also waits until the peer's capability has been checked.
        var mailboxFirst = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Mailbox-only wording", null, 0,
            source.Store.BrokerId, new LocalSenderAssessment(SenderPrincipal.Unverified), laterParent.Message.Id);
        var mailboxNext = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Following wording", null, 0,
            source.Store.BrokerId, trusted, laterParent.Message.Id);
        check(mailboxFirst.Reason == SenderAdmission.PeerSupportRequired && selector.BeginDelivery() is null,
            "AMENDMENT_MAILBOX_CAPABILITY_HOLD_PRESERVES_ORDER");
        await runtime.RefreshMailboxPeersAsync(source.Federation, default);
        await runtime.DeliverAsync(selector.BeginDelivery()!, default);
        await runtime.DeliverAsync(selector.BeginDelivery()!, default);
        var afterCapability = target.Store.Messages(recipient.Address).Select(r => r.Message.Id)
            .Where(id => id == mailboxFirst.Message.Id || id == mailboxNext.Message.Id);
        check(afterCapability.SequenceEqual(new[] { mailboxFirst.Message.Id, mailboxNext.Message.Id }),
            "AMENDMENT_MAILBOX_CAPABILITY_RESUMES_IN_ORDER");

        MessageReceipt SendTo(SessionAddress address, string text, Guid? parent = null, int minutes = 0) =>
            source.Store.Send(sender.Address, address, Guid.NewGuid(), text, null, minutes, source.Store.BrokerId, trusted, parent);
        string? FreshRefusal(SessionAddress to, Guid parent)
        {
            try { SendTo(to, "Fresh correction", parent); return null; }
            catch (BrokerException error) { return error.Code; }
        }

        DeliveryClaim? NextOutbound()
        {
            // Read the sender's delivery notices as their local recipient so they do not become the next test claim.
            foreach (var notice in source.Store.Messages(sender.Address).Where(row => row.Status == MessageStatus.Accepted &&
                         row.Message.Recipient == sender.Address && row.Message.Sender.SessionId == BrokerStore.NoticeSessionId))
                source.Store.RecordRecipientReceipt(notice.Message.Id, sender.Address, source.Store.BrokerId,
                    MessageStatus.Delivered, SenderPrincipal.StdioOrigin);
            return selector.BeginDelivery();
        }

        var expired = SendTo(recipient.Address, "Short original", minutes: 1);
        var shortChild = SendTo(recipient.Address, "Correction queued before expiry", expired.Message.Id);
        Advance(TimeSpan.FromMinutes(2));
        check(FreshRefusal(recipient.Address, expired.Message.Id) == "amendment_predecessor_not_delivered",
            "AMENDMENT_FRESH_UNSENT_EXPIRY_REFUSED");
        var nextValid = SendTo(recipient.Address, "Correction to a retained original", first.Message.Id);
        var nextValidClaim = NextOutbound();
        check(nextValidClaim?.Message == nextValid.Message && source.Store.FindReceipt(shortChild.Message.Id) is
            { Status: MessageStatus.Refused, Reason: "amendment_predecessor_not_delivered", Attempts: 0 },
            "AMENDMENT_QUEUED_UNSENT_EXPIRY_RELEASES_PAIR");
        await runtime.DeliverAsync(nextValidClaim!, default);

        var returning = recipient with { Address = recipient.Address with { SessionId = "returning-reader", Incarnation = Guid.NewGuid() } };
        var absent = SendTo(returning.Address, "Before registration");
        await runtime.DeliverAsync(NextOutbound()!, default);
        MessageReceipt missing;
        try { missing = SendTo(returning.Address, "Correction after peer admission refusal", absent.Message.Id); }
        catch (BrokerException error) { throw new InvalidOperationException("AMENDMENT_AMBIGUOUS_REFUSAL_WAITS_FOR_PEER", error); }
        check(target.Store.FindReceipt(absent.Message.Id) is null && source.Store.FindReceipt(absent.Message.Id) is
            { Status: MessageStatus.Refused, Reason: "recipient_unavailable", Attempts: 1 } && missing.Status == MessageStatus.Accepted,
            "AMENDMENT_AMBIGUOUS_REFUSAL_WAITS_FOR_PEER");
        void RenewReader() => target.Store.Register(returning with { LeaseUntil = clock.GetUtcNow().AddMinutes(1) });
        RenewReader();
        await runtime.DeliverAsync(NextOutbound()!, default); // The peer's first missing reply starts the wait.
        var admitted = SendTo(returning.Address, "After registration");
        var admittedClaim = NextOutbound();
        check(admittedClaim?.Message == admitted.Message && source.Store.FindReceipt(missing.Message.Id) is
            { Status: MessageStatus.Accepted, Reason: "amendment_predecessor_unavailable", Attempts: 0 },
            "AMENDMENT_MISSING_REPLY_ALLOWS_ORDINARY_MAIL");
        await runtime.DeliverAsync(admittedClaim!, default);
        target.Store.RecordRecipientReceipt(admitted.Message.Id, returning.Address, target.Store.BrokerId,
            MessageStatus.Refused, SenderPrincipal.StdioOrigin);
        var remote = await source.Federation.GetReceiptAsync(peer, admitted.Message.Id, default);
        source.Store.RecordPeerReceipt(source.Store.FindReceipt(admitted.Message.Id)!, returning.Address, peer.BrokerId,
            remote!.Status, remote.Reason);
        var followingCorrection = SendTo(returning.Address, "Clarification after recipient refusal", admitted.Message.Id);
        for (int reply = 2; reply <= 3; reply++)
        {
            if (NextOutbound() is not null || source.Store.FindReceipt(missing.Message.Id)?.Status != MessageStatus.Accepted)
                throw new InvalidOperationException("A transient missing reply must preserve order through backoff.");
            Advance(TimeSpan.FromMinutes(1));
            RenewReader();
            var retry = NextOutbound();
            if (retry?.Message != missing.Message) throw new InvalidOperationException("Expected the held correction on retry.");
            await runtime.DeliverAsync(retry, default);
        }
        var followingClaimAfterBound = NextOutbound();
        check(source.Store.FindReceipt(missing.Message.Id) is
            { Status: MessageStatus.Refused, Reason: "amendment_predecessor_missing_at_peer", Attempts: 0 } &&
            followingClaimAfterBound?.Message == followingCorrection.Message, "AMENDMENT_MISSING_PEER_RELEASES_PAIR_AFTER_THREE_REPLIES");
        await runtime.DeliverAsync(followingClaimAfterBound!, default);
        check(remote.Status == MessageStatus.Refused &&
            target.Store.FindReceipt(followingCorrection.Message.Id)?.Message == followingCorrection.Message,
            "AMENDMENT_STORED_REFUSAL_ACCEPTS_LINK");
    }
}
