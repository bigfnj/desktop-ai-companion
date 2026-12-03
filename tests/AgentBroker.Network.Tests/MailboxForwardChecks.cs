using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Attachments;
using AgentBroker.Worker.Security;

internal static class MailboxForwardChecks
{
    internal static async Task RunAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new MailboxClock();
        await using var a = await Node.Create(Path.Combine(scratch, "mailbox-forward-a"), clock, identity, attachments: true);
        await using var b = await Node.Create(Path.Combine(scratch, "mailbox-forward-b"), clock, identity, attachments: true);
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
        string envelope = StageFixture(a.Attachments!, id, file, scratch, Console.WriteLine);
        a.Store.Send(sender.Address, reader.Address, id, envelope, null, 0, a.Store.BrokerId, SenderPrincipal.Unverified);
        check(a.Store.BeginDeliveryClaim() is null && a.Store.FindReceipt(id)?.Reason == SenderAdmission.PeerSupportRequired,
            "MAILBOX_NEW_BATCH_PROBES: a new batch cannot reuse capability evidence from a completed message");
        using (var client = a.Client(b.Identity))
        using (var response = await client.GetAsync($"federation/attachments/{id}/0"))
            check(response.StatusCode == HttpStatusCode.NotFound && (await response.Content.ReadAsByteArrayAsync()).Length == 0,
                "MAILBOX_HELD_FILE: a staged file returns an empty not-found response while its envelope waits for peer support");
        await worker.RefreshMailboxPeersAsync(a.Federation, default);
        var attachmentClaim = a.Store.BeginDeliveryClaim() ?? throw new InvalidOperationException("Missing protected attachment claim");
        await worker.DeliverAsync(attachmentClaim, default);
        check(a.Store.FindReceipt(id)?.Status == MessageStatus.Submitted && b.Store.AcceptedIncoming(reader.Address, 16).Single().Message.Id == id &&
            b.Store.AcceptedForDelivery(reader.Address, 16).Count == 0 &&
            File.ReadAllText(Path.Combine(b.Attachments.InboxFolder(a.Store.BrokerId, id), "0-mailbox-fixture.txt")) == "Synthetic mailbox attachment",
            "MAILBOX_ATTACHMENT_MANUAL: a staged synthetic file reaches the approved receiver and its envelope remains manual");
        await LegacyForwardAsync(scratch, identity, b, check);
    }

    // Stage intentionally replaces low-level IO errors at its public boundary. Keep the synchronous
    // call's original exception sites for a failed fixture; emit no observations on success.
    private static string StageFixture(AttachmentStore store, Guid id, string source, string scratch, Action<string> write)
    {
        int caller = Environment.CurrentManagedThreadId;
        var storageErrors = new List<Exception>();
        void OnThrow(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs args)
        {
            if (Environment.CurrentManagedThreadId == caller &&
                args.Exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                storageErrors.Add(args.Exception);
        }

        try
        {
            AppDomain.CurrentDomain.FirstChanceException += OnThrow;
            try { return store.Stage(id, "Fixture attachment", [source], out _); }
            finally { AppDomain.CurrentDomain.FirstChanceException -= OnThrow; }
        }
        catch (Exception error)
        {
            ScratchStorageDiagnostics.Report(write, "STAGE_PROBE", scratch, store.OutboxFolder(id),
                () => string.Join(",", storageErrors.Where(ReachedStage).Append(error).Select(ScratchStorageDiagnostics.Site).Distinct()));
            throw;
        }

        // Optional source metadata may be absent and handled inside its reader. Keep the errors
        // that actually unwound to Stage, where the public storage exception replaced them.
        static bool ReachedStage(Exception observed) => new System.Diagnostics.StackTrace(observed).GetFrames().Any(frame =>
            frame.GetMethod() is { } method && method.DeclaringType == typeof(AttachmentStore) && method.Name == nameof(AttachmentStore.Stage));
    }

    internal static void CheckStageDiagnostics(string scratch, Action<bool, string> check)
    {
        string directory = Path.Combine(scratch, "stage-diagnostic-store");
        using var store = new BrokerStore(directory);
        var attachments = new AttachmentStore(directory, store, true);
        string source = Path.Combine(scratch, "stage-diagnostic-fixture.txt");
        File.WriteAllText(source, "Synthetic diagnostic control");
        var output = new List<string>();
        StageFixture(attachments, Guid.NewGuid(), source, scratch, output.Add);
        check(output.Count == 0, "STORAGE_STAGE_QUIET: successful staging emits no storage diagnostic");

        // This ordinary file occupies a fresh synthetic directory name. Stage wraps the storage exception.
        Guid blocked = Guid.NewGuid();
        string occupied = attachments.OutboxFolder(blocked);
        using (new FileStream(occupied, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
        bool refused = false;
        try { StageFixture(attachments, blocked, source, scratch, output.Add); }
        catch (BrokerException error) when (error.Code == AttachmentCodes.StorageUnavailable) { refused = true; }
        finally { File.Delete(occupied); }
        check(refused && output.Count == 1 && ScratchStorageDiagnostics.IsFixtureReport(output[0], "STAGE_PROBE", scratch) &&
            !output[0].Contains("AttachmentSource.ZoneOf/", StringComparison.Ordinal) &&
            (output[0].Contains("IOException@", StringComparison.Ordinal) || output[0].Contains("InvalidDataException@", StringComparison.Ordinal)),
            "STORAGE_STAGE_FAILURE: a wrapped synthetic staging refusal identifies the underlying storage failure");
    }

    // Keep the first positive observation fresh throughout the real TLS exchanges so only a new batch can invalidate it.
    private sealed class MailboxClock : TimeProvider
    {
        public override long GetTimestamp() => 0;
    }

    private static async Task LegacyForwardAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Node receiver, Action<bool, string> check)
    {
        string directory = Path.Combine(scratch, "legacy-mailbox-sender");
        var target = receiver.Register("legacy-mailbox-reader").Address;
        BrokerMessage original;
        await using (var earlier = await Node.Create(directory, TimeProvider.System, identity))
        {
            await earlier.Federation.RequestPairAsync(receiver.Advertisement, default);
            await receiver.Federation.ApprovePairAsync(receiver.Federation.PairingOffers.Single().RequestId, default);
            await earlier.Federation.ApprovePairAsync(earlier.Federation.PairingOffers.Single().RequestId, default);
            var sender = earlier.Register("legacy-mailbox-writer").Address;
            Guid id = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            original = new(id, id, null, sender, target, "Synthetic pre-upgrade letter", now, now.AddMinutes(15));
        }
        // Add one schema-1 fixture record to the closed synthetic store, retaining its real test pairing.
        string file = Path.Combine(directory, "broker-state.json");
        var snapshot = JsonNode.Parse(File.ReadAllBytes(file))!;
        snapshot["Messages"]!.AsArray().Add(JsonSerializer.SerializeToNode(
            new MessageReceipt(original, MessageStatus.Accepted, original.CreatedAt, AttachmentCodes.FetchPending)));
        File.WriteAllText(file, snapshot.ToJsonString());
        byte[] before = File.ReadAllBytes(file);

        await using var upgraded = await Node.Create(directory, TimeProvider.System, identity);
        await using var runtime = new BrokerRuntime(upgraded.Store, upgraded.Federation, []);
        int ordinary = 0, restricted = 0;
        bool supported = false;
        receiver.Pairing.BeforeMessages = _ => { ordinary++; return Task.FromResult(false); };
        receiver.Pairing.BeforeMailbox = context =>
        {
            if (HttpMethods.IsPost(context.Request.Method)) restricted++;
            if (!supported) context.Response.StatusCode = 404;
            return Task.FromResult(!supported);
        };
        await runtime.RefreshMailboxPeersAsync(upgraded.Federation, default);
        var held = upgraded.Store.FindReceipt(original.Id);
        check(held?.Message == original && held is { Attempts: 0, Reason: SenderAdmission.PeerSupportRequired } &&
            upgraded.Store.BeginDeliveryClaim() is null && ordinary == 0 && restricted == 0 && before.SequenceEqual(File.ReadAllBytes(file)),
            "MAILBOX_LEGACY_HOLD: an old paired original waits with a read-time reason and no change to the ordinary snapshot");
        using (var client = upgraded.Client(receiver.Identity))
        using (var response = await client.GetAsync("federation/receipts/" + original.Id))
            check(response.StatusCode == HttpStatusCode.NotFound && !upgraded.Store.MayServePeerAttachment(held!, AttachmentCodes.FetchPending),
                "MAILBOX_LEGACY_PENDING_READ: the ordinary peer receipt and attachment paths keep the pending original private");
        supported = true;
        await runtime.RefreshMailboxPeersAsync(upgraded.Federation, default);
        var pending = upgraded.Store.FindReceipt(original.Id);
        check(pending?.Reason == AttachmentCodes.FetchPending && !upgraded.Store.MayServePeerAttachment(pending, AttachmentCodes.FetchPending),
            "MAILBOX_LEGACY_OLD_FETCH: an old attachment deferral remains visible and waits for a current restricted submission");
        var first = upgraded.Store.BeginDeliveryClaim() ?? throw new InvalidOperationException("Missing eligible legacy mailbox claim.");
        check(upgraded.Store.MayServePeerAttachment(first.Receipt, AttachmentCodes.FetchPending),
            "MAILBOX_LEGACY_CURRENT_FETCH: a capable peer can fetch during the current restricted claim");
        supported = false;
        await runtime.DeliverAsync(first, default);
        check(restricted == 1 && ordinary == 0 && upgraded.Store.FindReceipt(original.Id) is
            { Status: MessageStatus.Accepted, Attempts: 0, Reason: SenderAdmission.PeerSupportRequired },
            "MAILBOX_LEGACY_RETRY: an unsupported restricted POST releases the original with no ordinary submission");
        supported = true;
        await runtime.RefreshMailboxPeersAsync(upgraded.Federation, default);
        var claim = upgraded.Store.BeginDeliveryClaim() ?? throw new InvalidOperationException("Missing legacy retry after peer upgrade.");
        await runtime.DeliverAsync(claim, default);
        check(ordinary == 0 && restricted == 2 && upgraded.Store.FindReceipt(original.Id)?.Status == MessageStatus.Submitted &&
            receiver.Store.ReadPendingInbox(target).Entries.Single().Receipt.Message == original &&
            receiver.Store.AcceptedForDelivery(target, 16).Count == 0,
            "MAILBOX_LEGACY_MANUAL: the receiver gets the original ID, text and deadline through the restricted route for manual reading");
    }
}
