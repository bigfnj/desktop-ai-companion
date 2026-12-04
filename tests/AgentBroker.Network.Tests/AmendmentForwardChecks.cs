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
        await source.Federation.SubmitAsync(peer, laterParent.Message, default);
        Advance(TimeSpan.FromMinutes(1));
        await runtime.DeliverAsync(source.Store.BeginDeliveryClaim()!, default);
        check(target.Store.FindReceipt(early.Message.Id)?.Message == early.Message, "AMENDMENT_AFTER_PREDECESSOR_ARRIVES");

        var waitingEvidence = source.Store.Send(sender.Address, recipient.Address, Guid.NewGuid(), "Wait for storage", null, 0,
            source.Store.BrokerId, trusted, laterParent.Message.Id);
        using (File.Open(Path.Combine(target.Directory, "broker-admission.jsonl"), FileMode.Open, FileAccess.Read, FileShare.None))
            await runtime.DeliverAsync(source.Store.BeginDeliveryClaim()!, default);
        check(target.Store.FindReceipt(waitingEvidence.Message.Id) is null && source.Store.FindReceipt(waitingEvidence.Message.Id) is
            { Status: MessageStatus.Accepted, Reason: "amendment_evidence_unavailable", Attempts: 0 }, "AMENDMENT_PEER_EVIDENCE_OUTAGE");
        Advance(TimeSpan.FromMinutes(1));
        await runtime.DeliverAsync(source.Store.BeginDeliveryClaim()!, default);
        check(target.Store.FindReceipt(waitingEvidence.Message.Id)?.Message == waitingEvidence.Message, "AMENDMENT_AFTER_EVIDENCE_RECOVERS");
    }
}
