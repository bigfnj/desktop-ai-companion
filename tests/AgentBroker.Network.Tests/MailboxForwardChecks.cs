using System.Net;
using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Security;

internal static class MailboxForwardChecks
{
    internal static async Task RunAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        await using var a = await Node.Create(Path.Combine(scratch, "mailbox-forward-a"), TimeProvider.System, identity, attachments: true);
        await using var b = await Node.Create(Path.Combine(scratch, "mailbox-forward-b"), TimeProvider.System, identity, attachments: true);
        await a.Federation.RequestPairAsync(b.Advertisement, default);
        await b.Federation.ApprovePairAsync(b.Federation.PairingOffers.Single().RequestId, default);
        await a.Federation.ApprovePairAsync(a.Federation.PairingOffers.Single().RequestId, default);
        var target = b.Register("mailbox-forward-recipient");
        var sender = a.Register("mailbox-forward-sender");
        var trust = a.Store.Peers().Single();
        await using var worker = new BrokerRuntime(a.Store, a.Federation, []);
        int ordinaryPosts = 0, mailboxPosts = 0, probes = 0;
        bool hasRoute = false;
        (Guid Broker, int Version)? alternate = null;
        b.Pairing.BeforeMessages = _ => { ordinaryPosts++; return Task.FromResult(false); };
        b.Pairing.BeforeMailbox = async context =>
        {
            if (HttpMethods.IsGet(context.Request.Method))
            {
                probes++;
                if (alternate is { } reply)
                {
                    await context.Response.WriteAsJsonAsync(new { brokerId = reply.Broker, mailboxOnlyVersion = reply.Version });
                    return true;
                }
            }
            if (HttpMethods.IsPost(context.Request.Method)) mailboxPosts++;
            if (!hasRoute) context.Response.StatusCode = 404;
            return !hasRoute;
        };
        var sent = a.Store.Send(sender.Address, target.Address, Guid.NewGuid(), "Fixture mail", null, 0,
            a.Store.BrokerId, SenderPrincipal.Unverified);
        await worker.RefreshMailboxPeersAsync(a.Federation, default);
        check(probes == 1 && ordinaryPosts == 0 && mailboxPosts == 0 && a.Store.BeginDeliveryClaim() is null &&
            a.Store.FindReceipt(sent.Message.Id) is { Status: MessageStatus.Accepted, Attempts: 0, Reason: SenderAdmission.PeerSupportRequired } &&
            b.Store.FindReceipt(sent.Message.Id) is null,
            "MAILBOX_OLD_PEER_HOLDS: an authenticated peer without the v1 endpoint receives a capability check and zero message submissions");

        using (var client = a.Client(b.Identity))
        using (var response = await client.GetAsync("federation/receipts/" + sent.Message.Id))
            check(response.StatusCode == HttpStatusCode.NotFound,
                "MAILBOX_HOLD_RECEIPT_PRIVATE: the older receipt endpoint does not disclose the text of an outbound hold");
        foreach (var answer in new[] { (Guid.NewGuid(), 1), (b.Store.BrokerId, 2) })
        {
            alternate = answer;
            await worker.RefreshMailboxPeersAsync(a.Federation, default);
            check(a.Store.BeginDeliveryClaim() is null && ordinaryPosts == 0 && mailboxPosts == 0,
                "MAILBOX_CAPABILITY_ID_VERSION: the authenticated answer must name this peer and the supported protocol version");
        }
        alternate = null;
        // With a current answer in hand, change versions between probe and send. Both endpoint names are counted.
        hasRoute = true;
        await worker.RefreshMailboxPeersAsync(a.Federation, default);
        check(a.Store.FindReceipt(sent.Message.Id) is { Status: MessageStatus.Accepted, Reason: SenderAdmission.UnverifiedReason },
            "MAILBOX_SUPPORT_CONFIRMED: a waiting receipt stops asking for peer support once that support has been verified");
        var race = a.Store.BeginDeliveryClaim() ?? throw new InvalidOperationException("Missing restricted candidate after upgrade");
        hasRoute = false;
        await worker.DeliverAsync(race, default);
        check(mailboxPosts == 1 && ordinaryPosts == 0 && a.Store.BeginDeliveryClaim() is null &&
            a.Store.FindReceipt(sent.Message.Id) is { Status: MessageStatus.Accepted, Attempts: 0, Reason: SenderAdmission.PeerSupportRequired } &&
            b.Store.FindReceipt(sent.Message.Id) is null,
            "MAILBOX_DOWNGRADE_RACE: an absent protected submit endpoint restores the hold without falling back to ordinary delivery");

        hasRoute = true;
        await worker.RefreshMailboxPeersAsync(a.Federation, default);
        var upgraded = a.Store.BeginDeliveryClaim() ?? throw new InvalidOperationException("Missing held message on second upgrade");
        await worker.DeliverAsync(upgraded, default);
        var accepted = b.Store.FindReceipt(sent.Message.Id);
        check(ordinaryPosts == 0 && mailboxPosts == 2 && accepted?.Message == sent.Message &&
            accepted is { Status: MessageStatus.Accepted, Reason: SenderAdmission.PairedMailboxReason } &&
            b.Store.AcceptedForDelivery(target.Address, 16).Count == 0 && b.Store.BeginDeliveryClaim() is null &&
            b.Store.AcceptedIncoming(target.Address, 16).Single().Message.Id == sent.Message.Id &&
            a.Store.FindReceipt(sent.Message.Id) is { Status: MessageStatus.Submitted, Reason: SenderAdmission.PairedMailboxReason },
            "MAILBOX_UPGRADED_MANUAL: the very same message crosses the protected route and remains available only for manual reading");
        b.Store.RecordRecipientReceipt(sent.Message.Id, target.Address, b.Store.BrokerId, MessageStatus.Delivered, SenderPrincipal.SameWindowsUser);
        var ack = await a.Federation.GetReceiptAsync(trust, sent.Message.Id, default);
        check(ack?.Message == sent.Message && ack.Status == MessageStatus.Delivered,
            "MAILBOX_MANUAL_RECEIPT: the original paired sender can reconcile the recipient's manual acknowledgement");

        await using (var returning = new BrokerRuntime(b.Store, b.Federation, []))
        {
            var reply = b.Store.AcceptReply(sent.Message.Id, Guid.NewGuid(), "Protected fixture reply", b.Store.BrokerId, SenderPrincipal.BrokerToken);
            bool waitsForPeer = b.Store.FindReceipt(reply.Message.Id)?.Reason == SenderAdmission.PeerSupportRequired && b.Store.BeginDeliveryClaim() is null;
            await returning.RefreshMailboxPeersAsync(b.Federation, default);
            var returningClaim = b.Store.BeginDeliveryClaim() ?? throw new InvalidOperationException("Missing protected reply after capability confirmation");
            await returning.DeliverAsync(returningClaim, default);
            check(waitsForPeer && b.Store.FindReceipt(reply.Message.Id)?.Status == MessageStatus.Submitted &&
                a.Store.AcceptedIncoming(sender.Address, 16).Any(r => r.Message == reply.Message) &&
                a.Store.AcceptedForDelivery(sender.Address, 16).Count == 0,
                "MAILBOX_PROTECTED_REPLY: a verified reply to a private paired parent reaches the original sender for manual reading");
        }

        var ordinary = a.Store.Send(sender.Address, target.Address, Guid.NewGuid(), "Eligible control", null, 0,
            a.Store.BrokerId, SenderPrincipal.SameWindowsUser);
        var normal = a.Store.BeginDeliveryClaim() ?? throw new InvalidOperationException("Missing ordinary control");
        await worker.DeliverAsync(normal, default);
        check(ordinaryPosts == 1 && mailboxPosts == 2 && b.Store.BeginDeliveryClaim()?.Message.Id == ordinary.Message.Id,
            "MAILBOX_ORDINARY_FORWARD_CONTROL: verified mail still takes the ordinary route and is eligible at the receiver");

        var reader = b.Register("mailbox-attachment-recipient");
        b.Attachments!.Policy.Set(b.Store.Peers().Single(), true);
        var file = Path.Combine(scratch, "mailbox-fixture.txt");
        File.WriteAllText(file, "Synthetic mailbox attachment");
        Guid id = Guid.NewGuid();
        string envelope = a.Attachments!.Stage(id, "Fixture attachment", [file], out _);
        a.Store.Send(sender.Address, reader.Address, id, envelope, null, 0, a.Store.BrokerId, SenderPrincipal.Unverified);
        check(a.Store.BeginDeliveryClaim() is null && a.Store.FindReceipt(id)?.Reason == SenderAdmission.PeerSupportRequired,
            "MAILBOX_NEW_BATCH_PROBES: a new batch cannot reuse capability evidence from a completed message");
        await worker.RefreshMailboxPeersAsync(a.Federation, default);
        var attachmentClaim = a.Store.BeginDeliveryClaim() ?? throw new InvalidOperationException("Missing protected attachment claim");
        await worker.DeliverAsync(attachmentClaim, default);
        check(a.Store.FindReceipt(id)?.Status == MessageStatus.Submitted && b.Store.AcceptedIncoming(reader.Address, 16).Single().Message.Id == id &&
            b.Store.AcceptedForDelivery(reader.Address, 16).Count == 0 &&
            File.ReadAllText(Path.Combine(b.Attachments.InboxFolder(a.Store.BrokerId, id), "0-mailbox-fixture.txt")) == "Synthetic mailbox attachment",
            "MAILBOX_ATTACHMENT_MANUAL: a staged synthetic file reaches the approved receiver and its envelope remains manual");
    }
}
