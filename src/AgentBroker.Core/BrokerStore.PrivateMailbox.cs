using System.Text.Json;

namespace AgentBroker.Core;

public sealed partial class BrokerStore
{
    private sealed record PrivateFull(MessageReceipt Receipt, SenderPrincipal Principal, bool ProtectedConversation,
        bool IncompletePublication, bool SettleParentOnRetry);
    private sealed record PrivateHistory(Tombstone Receipt, SenderPrincipal Principal, bool ProtectedConversation);
    private sealed record MailOrder(Guid Id, string Identity);
    private sealed record PrivateSnapshot(int Version, Guid BrokerId, List<PrivateFull> Messages,
        List<PrivateHistory> History, List<MailOrder> Order);

    private string PrivateMailboxPath => Path.Combine(Path.GetDirectoryName(path)!, "broker-private-mail.json");
    private bool reopenRequired;

    // Save the ordering of the combined inbox when the private snapshot changes. Any schema-1 records
    // admitted later append in that file's original order. Deleted records and reused IDs do not inherit an ordinal.
    private void LoadPrivateMailbox()
    {
        FileStream stream;
        try { stream = new FileStream(PrivateMailboxPath, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return; }
        PrivateSnapshot? snapshot;
        using (stream)
        {
            if (stream.Length > maximumStateBytes + (long)limits.MaximumTombstones * MaximumJournalLineBytes)
                throw InvalidPrivateMailbox();
            snapshot = JsonSerializer.Deserialize<PrivateSnapshot>(stream, JournalJson);
        }
        if (snapshot is not { Version: 1 } || snapshot.BrokerId != state.BrokerId || snapshot.Messages is null ||
            snapshot.History is null || snapshot.Order is null ||
            !FitsPrivateFile(limits, snapshot.Messages.Count, snapshot.History.Count, snapshot.Order.Count))
            throw InvalidPrivateMailbox();

        var messages = state.Messages.ToDictionary(r => r.Message.Id);
        var privateIds = new HashSet<Guid>();
        bool retireDuplicates = false;
        foreach (var entry in snapshot.Messages)
        {
            if (entry?.Receipt is not { } receipt || !ValidReceipt(receipt) || receipt.Message.AmendsMessageId.HasValue ||
                !(ValidPrivateAdmission(entry.Principal, entry.ProtectedConversation) ||
                    entry.IncompletePublication && SenderAdmission.CanActuate(entry.Principal)) || !privateIds.Add(receipt.Message.Id))
                throw InvalidPrivateMailbox();
            if (ResolveExisting(receipt.Message.Id, entry, null)) { retireDuplicates = true; continue; }
            messages.Add(receipt.Message.Id, receipt with { InPrivateMailbox = true, Principal = entry.Principal,
                ProtectedConversation = entry.ProtectedConversation, IncompletePublication = entry.IncompletePublication,
                SettleParentOnRetry = entry.SettleParentOnRetry });
        }

        foreach (var entry in snapshot.History)
        {
            if (entry?.Receipt is not { } receipt || !ValidTombstone(receipt) || receipt.AmendsMessageId.HasValue || !ValidPrivateAdmission(entry.Principal, entry.ProtectedConversation) ||
                !privateIds.Add(receipt.Id)) throw InvalidPrivateMailbox();
            if (ResolveExisting(receipt.Id, null, entry)) { retireDuplicates = true; continue; }
            if (receipt.ExpiresAt > Now - RecordGrace)
                AddTombstone(receipt with { InPrivateMailbox = true, Principal = entry.Principal, ProtectedConversation = entry.ProtectedConversation });
        }
        // Each reader enforced its own file's bounds. A downlevel worker could have filled the ordinary
        // queue without seeing the private one. Keep every readable record and enforce combined limits at admission.

        var sorted = new List<MessageReceipt>(messages.Count);
        var seen = new HashSet<Guid>();
        foreach (var item in snapshot.Order)
        {
            if (item is null || !seen.Add(item.Id) || item.Identity is not { Length: 64 } || !item.Identity.All(Uri.IsHexDigit))
                throw InvalidPrivateMailbox();
            if (messages.TryGetValue(item.Id, out var receipt) &&
                string.Equals(item.Identity, SenderAdmission.Fingerprint(state.BrokerId, receipt.Message), StringComparison.Ordinal))
            {
                sorted.Add(receipt);
                messages.Remove(item.Id);
            }
        }
        if (messages.Values.Any(r => r.InPrivateMailbox)) throw InvalidPrivateMailbox();
        sorted.AddRange(state.Messages.Where(r => messages.ContainsKey(r.Message.Id)).Select(r => messages[r.Message.Id]));
        state = state with { Messages = sorted };
        if (retireDuplicates) WritePrivateMailbox(sorted, [], force: true);

        bool ResolveExisting(Guid id, PrivateFull? full, PrivateHistory? history)
        {
            if (messages.TryGetValue(id, out var ordinary))
            {
                ResolveRollbackId(ordinary.Message, null, full, history);
                messages[id] = ordinary with { Principal = SenderPrincipal.Legacy };
                return true;
            }
            if (!tombstones.TryGetValue(id, out var tomb)) return false;
            ResolveRollbackId(Render(tomb, "").Message, tomb.TextSha256, full, history);
            tombstones[id] = tomb with { Principal = SenderPrincipal.Legacy };
            return true;
        }
    }

    private static bool ValidPrivateAdmission(SenderPrincipal principal, bool protectedConversation) =>
        Enum.IsDefined(principal) && (!SenderAdmission.CanActuate(principal) || protectedConversation);

    internal static bool FitsPrivateFile(BrokerLimits limits, int messages, int history, int order) =>
        messages <= limits.MaximumMessages && (long)messages + history <= limits.MaximumTombstones &&
        order <= 2L * limits.MaximumMessages;

    private static InvalidDataException InvalidPrivateMailbox() =>
        new("Protected mailbox state is incompatible or invalid. Its files were preserved for recovery.");

    private bool WritePrivateMailbox(List<MessageReceipt> messages, List<Tombstone> added, bool force = false)
    {
        var retained = messages.Where(r => r.Message.AmendsMessageId is null && r.InPrivateMailbox).ToList();
        var acknowledged = added.Where(t => t.AmendsMessageId is null && t.InPrivateMailbox).ToList();
        if (!force && acknowledged.Count == 0 && retained.SequenceEqual(state.Messages.Where(r => r.Message.AmendsMessageId is null && r.InPrivateMailbox))) return false;
        var snapshot = new PrivateSnapshot(1, state.BrokerId,
            retained.Select(r => new PrivateFull(r, r.Principal, r.ProtectedConversation, r.IncompletePublication, r.SettleParentOnRetry)).ToList(),
            tombstones.Values.Where(t => t.AmendsMessageId is null && t.InPrivateMailbox && t.ExpiresAt > Now - RecordGrace).Concat(acknowledged)
                .Select(t => new PrivateHistory(t, t.Principal, t.ProtectedConversation)).ToList(),
            retained.Count == 0 ? [] : messages.Where(r => r.Message.AmendsMessageId is null).Select(r => new MailOrder(r.Message.Id, SenderAdmission.Fingerprint(state.BrokerId, r.Message))).ToList());

        if (!FitsPrivateFile(limits, retained.Count, snapshot.History.Count, snapshot.Order.Count)) throw InvalidPrivateMailbox();
        WritePrivateFile(PrivateMailboxPath, snapshot);
        return true;
    }
}
