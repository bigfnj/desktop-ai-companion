using AgentBroker.Core;
using AgentBroker.Worker;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using System.Text.Json;

internal static class PendingInboxExplanationChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        await using var fixture = new ToolFixture("pending-explanation");
        var reader = fixture.Register("Synthetic reader").Address;
        var writer = fixture.Register("Synthetic writer").Address;
        var store = fixture.Store;
        MessageReceipt Send(SessionAddress from, SessionAddress to, SenderPrincipal principal) =>
            store.Send(from, to, Guid.NewGuid(), "Synthetic message", null, 0, store.BrokerId, principal);

        JsonElement Hint(HttpContext context)
        {
            var result = new CallToolResult { Content = [new TextContentBlock { Text = "primary" }] };
            McpInboxHints.Append(result, context, fixture.Runtime);
            using var doc = JsonDocument.Parse(((TextContentBlock)result.Content[^1]).Text);
            return doc.RootElement.Clone();
        }

        var first = fixture.NewRequest();
        var empty = await first.Tools.WaitForMessages(reader, default, 0);
        var restricted = Send(writer, reader, SenderPrincipal.Unverified);
        var beforeArrival = Hint(first.Context);
        var blocked = fixture.NewRequest();
        var onlyPrivate = await blocked.Tools.WaitForMessages(reader, default, 0);
        var blockedHint = Hint(blocked.Context);

        var question = Send(reader, writer, SenderPrincipal.SameWindowsUser);
        var reply = store.AcceptReply(question.Message.Id, Guid.NewGuid(), "Synthetic answer", store.BrokerId, SenderPrincipal.SameWindowsUser);
        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        Send(writer, reader, SenderPrincipal.SameWindowsUser);
        var mixed = fixture.NewRequest();
        var limited = await mixed.Tools.WaitForMessages(reader, default, 0, 1);
        store.RecordRecipientReceipt(reply.Message.Id, reader, store.BrokerId, MessageStatus.Held, SenderPrincipal.SameWindowsUser);
        var beforeAck = Hint(mixed.Context);
        var current = fixture.NewRequest();
        var page = current.Tools.ReadInboxPage(reader);
        var afterAck = Hint(current.Context);
        store.Disconnect(reader);
        var unavailable = Hint(current.Context);

        bool passed = empty.Count == 0 && beforeArrival.GetProperty("pendingCount").GetInt32() == 0 &&
            !beforeArrival.TryGetProperty("emptyBecause", out _) && onlyPrivate.Count == 0 &&
            blockedHint.GetProperty("emptyBecause").GetString() == "pending_mail_needs_read_inbox_page" &&
            blockedHint.GetProperty("waitExcludedReasons").GetProperty(SenderAdmission.UnverifiedReason).GetInt32() == 1 &&
            limited.Single().Message.Id == reply.Message.Id && beforeAck.GetProperty("pendingCount").GetInt32() == 3 &&
            beforeAck.GetProperty("eligibleCount").GetInt32() == 2 && beforeAck.GetProperty("waitExcludedCount").GetInt32() == 1 &&
            beforeAck.GetProperty("mailboxOnlyCount").GetInt32() == 1 && !beforeAck.TryGetProperty("emptyBecause", out _) &&
            page.PendingCount == 2 && afterAck.GetProperty("pendingCount").GetInt32() == 2 &&
            afterAck.GetProperty("mailboxOnlyReasons").GetProperty(SenderAdmission.UnverifiedReason).GetInt32() == 1 &&
            afterAck.GetProperty("mailboxOnlyAdvice").GetString()!.Contains("read_inbox_page", StringComparison.Ordinal) &&
            !afterAck.TryGetProperty("waitExcludedCount", out _) && unavailable.GetProperty("status").GetString() == "unavailable" &&
            unavailable.GetProperty("mailboxOnlyCount").ValueKind == JsonValueKind.Null && !unavailable.TryGetProperty("emptyBecause", out _);
        check(passed && Reasons(restricted) && RecoveredPublication(reader, writer),
            "PENDING_MAILBOX_ONLY: policy, exclusion reasons and uncapped eligibility come from the decisive wait read; other hints report current visible mail");
    }

    private static bool Reasons(MessageReceipt seed)
    {
        var observed = new PendingInboxObservation();
        var ordinary = seed with { InPrivateMailbox = false, Principal = SenderPrincipal.SameWindowsUser };
        var incomplete = ordinary with { InPrivateMailbox = true, IncompletePublication = true };
        var amendment = ordinary with { AmendmentOrigin = ordinary.Principal, Principal = SenderPrincipal.Legacy };
        observed.Count(seed, false, false, false);
        observed.Count(ordinary with { Principal = SenderPrincipal.Legacy }, false, false, false);
        observed.Count(seed with { Principal = SenderPrincipal.PairedMailboxOnly }, false, false, false);
        observed.Count(ordinary with { ProtectedConversation = true, InPrivateMailbox = true }, false, false, false);
        observed.Count(seed with { Status = MessageStatus.Uncertain }, false, false, true);
        observed.Count(seed with { Status = MessageStatus.Submitted }, false, true, false);
        observed.Count(ordinary with { Status = MessageStatus.Submitting }, false, false, false);
        observed.Count(incomplete with { Reason = SenderAdmission.IncompleteReason }, false, false, false);
        observed.Count(incomplete with { Reason = SenderAdmission.EvidenceReason }, false, false, true);
        observed.Count(amendment, false, false, false);
        observed.Count(ordinary with { Principal = SenderPrincipal.Legacy }, false, false, true);
        observed.Count(incomplete, false, true, true);
        return observed.PendingCount == 12 && observed.EligibleCount == 0 && observed.WaitExcludedCount == 12 &&
            observed.MailboxOnlyCount == 5 && observed.MailboxOnlyReasons.Count == 4 &&
            observed.MailboxOnlyReasons[SenderAdmission.UnverifiedReason] == 2 &&
            observed.MailboxOnlyReasons[SenderAdmission.LegacyReason] == 1 &&
            observed.MailboxOnlyReasons[SenderAdmission.ConversationReason] == 1 &&
            observed.MailboxOnlyReasons[SenderAdmission.PairedMailboxReason] == 1 &&
            observed.WaitExcludedReasons.Values.Sum() == observed.WaitExcludedCount &&
            observed.WaitExcludedReasons["not_accepted"] == 3 && observed.WaitExcludedReasons[BrokerStore.IdentityConflict] == 1 &&
            observed.WaitExcludedReasons[SenderAdmission.EvidenceReason] == 3 && observed.WaitExcludedReasons[SenderAdmission.IncompleteReason] == 1;
    }

    private static bool RecoveredPublication(SessionAddress first, SessionAddress second)
    {
        using var scratch = OwnedScratch.Create("pending-publication");
        var id = Guid.NewGuid();
        var folder = Path.Combine(scratch.Root, "store");
        BrokerSession Register(BrokerStore store, SessionAddress address)
        {
            var session = new BrokerSession(address with { BrokerId = store.BrokerId }, "Synthetic session", "mcp",
                SessionCapabilities.Receive | SessionCapabilities.Reply, SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(1));
            store.Register(session);
            return session;
        }
        MessageReceipt Publish(BrokerStore store, BrokerSession sender, BrokerSession reader) =>
            store.Send(sender.Address, reader.Address, id, "Synthetic publication", null, 0, store.BrokerId, SenderPrincipal.SameWindowsUser);
        using (var store = new BrokerStore(folder))
        {
            var sender = Register(store, first);
            var reader = Register(store, second);
            store.CommitStageProbe = stage => { if (stage == "admission-staged") throw new IOException("synthetic interrupted publication"); };
            try { Publish(store, sender, reader); return false; }
            catch (IOException e) when (e.Message == "synthetic interrupted publication") { }
        }
        using var reopened = new BrokerStore(folder);
        var source = Register(reopened, first);
        var destination = Register(reopened, second);
        var before = reopened.AcceptedForDelivery(destination.Address, 1, out var prior);
        Publish(reopened, source, destination);
        var after = reopened.AcceptedForDelivery(destination.Address, 1, out var current);
        return before.Length == 0 && prior.MailboxOnlyCount == 0 && prior.WaitExcludedReasons[SenderAdmission.IncompleteReason] == 1 &&
            after.Single().Message.Id == id && current.EligibleCount == 1 && current.WaitExcludedCount == 0;
    }
}
