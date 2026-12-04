using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBroker.Core;

public sealed partial class BrokerStore
{
    private const string AmendmentFile = "broker-amendments-v1.json";
    private const int MissingPredecessorReplyLimit = 3;
    private sealed record AmendmentRow(Guid Id, string Identity, SenderPrincipal Principal, bool MailboxOnly,
        bool ProtectedConversation, MessageReceipt? Full, Tombstone? History, DateTimeOffset? ConflictUntil,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int MissingPredecessorReplies = 0);
    private sealed record AmendmentSnapshot(int Version, Guid BrokerId, List<AmendmentRow> Rows, List<MailOrder> Order);
    private readonly Dictionary<Guid, AmendmentRow> amendmentConflicts = new();
    private bool amendmentsLoaded;
    private bool amendmentHistoryDirty;
    private string AmendmentPath => Path.Combine(Path.GetDirectoryName(path)!, AmendmentFile);

    private static InvalidDataException InvalidAmendments() =>
        new("Amendment storage is incompatible or invalid. Its files were preserved for recovery.");

    private string? AmendmentPredecessorFailure(BrokerMessage child, MessageReceipt? parent)
    {
        if (parent is null || parent.Message.ExpiresAt <= Now - RecordGrace) return "amendment_predecessor_unavailable";
        if (IsConflicted(parent.Message.Id) || parent.Message.Sender != child.Sender || parent.Message.Recipient != child.Recipient ||
            parent.Message.ConversationId != child.ConversationId) return "amendment_predecessor_mismatch";
        if (child.Recipient.BrokerId != state.BrokerId && parent.Attempts == 0 &&
            (parent.Status == MessageStatus.Expired ||
             parent.Status == MessageStatus.Accepted && parent.Message.ExpiresAt <= Now))
            return "amendment_predecessor_not_delivered";
        return null;
    }

    private MessageReceipt AfterMissingPredecessor(MessageReceipt pending, Guid parentId)
    {
        // A predecessor still waiting to leave this broker can arrive later. Count only definite
        // missing replies after it leaves the queue. Other peer and evidence waits spend no retries.
        var parent = Stored(parentId, null, out _);
        if (parent is { Status: MessageStatus.Accepted or MessageStatus.Submitting } && parent.Message.ExpiresAt > Now)
            return pending;
        int replies = pending.MissingPredecessorReplies + 1;
        return replies >= MissingPredecessorReplyLimit
            ? pending with { Status = MessageStatus.Refused, Reason = "amendment_predecessor_missing_at_peer" }
            : pending with { MissingPredecessorReplies = replies };
    }

    // The complete child is durable before confirmation, so a failed store write cannot reserve
    // its ID against a retry with fresh timestamps. A crash before proof leaves a restricted row.
    private void ConfirmNewAmendments(List<MessageReceipt> messages, HashSet<Guid> previousIds)
    {
        for (int i = 0; i < messages.Count; i++)
        {
            var receipt = messages[i];
            if (receipt.Message.AmendsMessageId.HasValue && !previousIds.Contains(receipt.Message.Id) &&
                SenderAdmission.CanActuate(receipt.Principal) && !evidence.Confirm(receipt.Message, receipt.Principal))
                messages[i] = receipt with { AmendmentOrigin = receipt.Principal, Principal = SenderPrincipal.Legacy,
                    Reason = SenderAdmission.EvidenceReason };
        }
    }

    private AmendmentRow AmendmentFull(MessageReceipt receipt) => new(receipt.Message.Id,
        SenderAdmission.Fingerprint(state.BrokerId, receipt.Message), receipt.AmendmentOrigin ?? receipt.Principal, receipt.InPrivateMailbox,
        receipt.ProtectedConversation, receipt, null, null, receipt.MissingPredecessorReplies);

    private AmendmentRow AmendmentHistory(Tombstone receipt) => new(receipt.Id,
        SenderAdmission.Fingerprint(state.BrokerId, Render(receipt, "").Message, receipt.TextSha256),
        receipt.AmendmentOrigin ?? receipt.Principal, receipt.InPrivateMailbox, receipt.ProtectedConversation, null, receipt, null);

    private void LoadAmendments()
    {
        amendmentsLoaded = true;
        FileStream stream;
        try { stream = new FileStream(AmendmentPath, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return; }
        AmendmentSnapshot? saved;
        using (stream)
        {
            if (stream.Length > maximumStateBytes + (long)limits.MaximumTombstones * MaximumJournalLineBytes)
                throw InvalidAmendments();
            saved = JsonSerializer.Deserialize<AmendmentSnapshot>(stream, JournalJson);
        }
        if (saved is not { Version: 1 } || saved.BrokerId != state.BrokerId || saved.Rows is null || saved.Order is null ||
            saved.Rows.Count > limits.MaximumTombstones || saved.Order.Count > 3L * limits.MaximumMessages ||
            saved.Rows.Count(row => row?.Full is not null) > limits.MaximumMessages) throw InvalidAmendments();

        var messages = state.Messages.ToDictionary(r => r.Message.Id);
        var seen = new HashSet<Guid>();
        foreach (var row in saved.Rows)
        {
            if (row is null || !seen.Add(row.Id) || row.Id == Guid.Empty || row.Identity is not { Length: 64 } ||
                !row.Identity.All(Uri.IsHexDigit) || !Enum.IsDefined(row.Principal) ||
                (row.Full is not null && row.History is not null) || row.ProtectedConversation && !row.MailboxOnly ||
                row.MissingPredecessorReplies is < 0 or >= MissingPredecessorReplyLimit ||
                row.MissingPredecessorReplies != 0 && (row.Full?.Message?.Recipient is not { } recipient || recipient.BrokerId == state.BrokerId))
                throw InvalidAmendments();
            if (row.Full is null && row.History is null)
            {
                if (!row.ConflictUntil.HasValue) throw InvalidAmendments();
                if (row.ConflictUntil > Now) amendmentConflicts.Add(row.Id, row);
                else amendmentHistoryDirty = true;
                continue;
            }
            if (row.Full is { } full && !ValidReceipt(full) || row.History is { } history && !ValidTombstone(history))
                throw InvalidAmendments();
            var message = row.Full?.Message ?? Render(row.History!, "").Message;
            if (!message.AmendsMessageId.HasValue || message.Id != row.Id ||
                row.Identity != SenderAdmission.Fingerprint(state.BrokerId, message, row.History?.TextSha256) ||
                !row.MailboxOnly && !SenderAdmission.CanActuate(row.Principal) && row.Principal != SenderPrincipal.Legacy)
                throw InvalidAmendments();

            var otherExpiry = messages.GetValueOrDefault(row.Id)?.Message.ExpiresAt ?? tombstones.GetValueOrDefault(row.Id)?.ExpiresAt;
            var until = row.ConflictUntil;
            if (otherExpiry is { } ordinaryExpiry)
            {
                var both = (ordinaryExpiry > message.ExpiresAt ? ordinaryExpiry : message.ExpiresAt) + RecordGrace;
                if (!until.HasValue || until < both) until = both;
            }
            if (until.HasValue)
            {
                if (until > Now) amendmentConflicts.Add(row.Id, row with { ConflictUntil = until });
                if (until != row.ConflictUntil || until <= Now) amendmentHistoryDirty = true;
                continue;
            }
            if (message.ExpiresAt <= Now - RecordGrace) { amendmentHistoryDirty = true; continue; }
            var principal = row.Principal;
            if (SenderAdmission.CanActuate(principal) && evidence.Lookup(message, row.History?.TextSha256) != principal)
                principal = SenderPrincipal.Legacy;
            if (row.Full is not null)
                messages.Add(row.Id, row.Full with { Principal = principal, AmendmentOrigin = row.Principal, InPrivateMailbox = row.MailboxOnly,
                    ProtectedConversation = row.ProtectedConversation, MissingPredecessorReplies = row.MissingPredecessorReplies });
            else
                AddTombstone(row.History! with { Principal = principal, AmendmentOrigin = row.Principal, InPrivateMailbox = row.MailboxOnly,
                    ProtectedConversation = row.ProtectedConversation });
        }

        // A rollback worker may have appended ordinary records. Restore known identities in order,
        // then append those new records in the original queue order. An ID alone is not a match.
        var restored = new List<MessageReceipt>(messages.Count);
        seen.Clear();
        foreach (var item in saved.Order)
        {
            if (item is null || !seen.Add(item.Id) || item.Identity is not { Length: 64 } || !item.Identity.All(Uri.IsHexDigit))
                throw InvalidAmendments();
            if (messages.TryGetValue(item.Id, out var receipt) && item.Identity == SenderAdmission.Fingerprint(state.BrokerId, receipt.Message))
            {
                restored.Add(receipt);
                messages.Remove(item.Id);
            }
        }
        if (messages.Values.Any(r => r.Message.AmendsMessageId.HasValue)) throw InvalidAmendments();
        restored.AddRange(state.Messages.Where(r => messages.ContainsKey(r.Message.Id)));
        state = state with { Messages = restored };
        WriteAmendments(restored, []);
    }

    private void WriteAmendments(List<MessageReceipt> messages, List<Tombstone> added)
    {
        if (!amendmentsLoaded) return;
        var retainedAfter = Now - RecordGrace;
        foreach (var (id, row) in amendmentConflicts.ToArray())
        {
            if (row.ConflictUntil <= Now) { amendmentConflicts.Remove(id); amendmentHistoryDirty = true; }
            else if ((row.Full?.Message.ExpiresAt ?? row.History?.ExpiresAt) <= retainedAfter)
            {
                amendmentConflicts[id] = row with { Full = null, History = null, MissingPredecessorReplies = 0 };
                amendmentHistoryDirty = true;
            }
        }
        var retained = messages.Where(r => r.Message.AmendsMessageId.HasValue).ToList();
        var acknowledged = added.Where(t => t.AmendsMessageId.HasValue).ToList();
        if (!amendmentHistoryDirty && acknowledged.Count == 0 &&
            retained.SequenceEqual(state.Messages.Where(r => r.Message.AmendsMessageId.HasValue))) return;
        var rows = retained.Select(AmendmentFull).Concat(tombstones.Values.Where(t =>
                t.AmendsMessageId.HasValue && t.ExpiresAt > retainedAfter).Concat(acknowledged).Select(AmendmentHistory))
            .Concat(amendmentConflicts.Values).ToList();
        var order = retained.Count == 0 ? new List<MailOrder>() :
            messages.Select(r => new MailOrder(r.Message.Id, SenderAdmission.Fingerprint(state.BrokerId, r.Message))).ToList();
        if (rows.Count > limits.MaximumTombstones || rows.Count(r => r.Full is not null) > limits.MaximumMessages ||
            order.Count > 3L * limits.MaximumMessages) throw InvalidAmendments();
        WritePrivateFile(AmendmentPath, new AmendmentSnapshot(1, state.BrokerId, rows, order));
        amendmentHistoryDirty = false;
    }
}
