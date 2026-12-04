using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentBroker.Core;

public sealed partial class BrokerStore
{
    private const string IdentityConflict = "sender_identity_conflict";
    private const string ConflictFile = "broker-mail-conflicts.json";
    private sealed record RollbackId(Guid Id, string OrdinaryIdentity, DateTimeOffset RetainUntil, bool Conflict,
        PrivateFull? PrivateMessage, PrivateHistory? PrivateTombstone);
    private sealed record RollbackIds(int Version, Guid BrokerId, List<RollbackId> Entries);
    private readonly Dictionary<Guid, RollbackId> rollbackIds = new();
    private string ConflictPath => Path.Combine(Path.GetDirectoryName(path)!, ConflictFile);
    private bool IsConflicted(Guid id) =>
        rollbackIds.TryGetValue(id, out var retained) && retained.Conflict && retained.RetainUntil > Now ||
        amendmentConflicts.TryGetValue(id, out var amendment) && amendment.ConflictUntil > Now;

    private IEnumerable<MessageReceipt> AlternativeMessages() => rollbackIds.Values
        .Where(row => row.PrivateMessage is not null && row.PrivateMessage.Receipt.Message.ExpiresAt + RecordGrace > Now)
        .Select(row => row.PrivateMessage!.Receipt)
        .Concat(amendmentConflicts.Values.Where(row => row.Full?.Message.ExpiresAt + RecordGrace > Now).Select(row => row.Full!));
    private int AlternativeTextCount => AlternativeMessages().Count();
    private int AlternativeRecordCount => AlternativeTextCount + rollbackIds.Values.Count(row => row.PrivateTombstone?.Receipt.ExpiresAt + RecordGrace > Now) +
        amendmentConflicts.Values.Count(row => row.ConflictUntil > Now && !(row.Full?.Message.ExpiresAt + RecordGrace > Now));
    private int AlternativePending(SessionAddress recipient) =>
        AlternativeMessages().Count(r => r.Message.Recipient == recipient && r.Message.ExpiresAt > Now && IsOutstanding(r.Status));

    private void LoadRollbackIds()
    {
        FileStream stream;
        try { stream = new FileStream(ConflictPath, FileMode.Open, FileAccess.Read, FileShare.Read); }
        catch (FileNotFoundException) { return; }
        RollbackIds? saved;
        using (stream)
        {
            if (stream.Length > maximumStateBytes + (long)limits.MaximumTombstones * MaximumJournalLineBytes) throw InvalidPrivateMailbox();
            saved = JsonSerializer.Deserialize<RollbackIds>(stream, JournalJson);
        }
        if (saved is not { Version: 1 } || saved.BrokerId != state.BrokerId || saved.Entries is null ||
            saved.Entries.Count > limits.MaximumTombstones) throw InvalidPrivateMailbox();
        foreach (var row in saved.Entries)
        {
            if (row is null || row.Id == Guid.Empty || row.OrdinaryIdentity is not { Length: 64 } || !row.OrdinaryIdentity.All(Uri.IsHexDigit) ||
                (!row.Conflict || row.PrivateTombstone is not null) && row.PrivateMessage is not null ||
                !row.Conflict && row.PrivateTombstone is not null ||
                row.PrivateMessage is { } full && (full.Receipt is null || !ValidReceipt(full.Receipt) || full.Receipt.Message.AmendsMessageId.HasValue || full.Receipt.Message.Id != row.Id) ||
                row.PrivateTombstone is { } history && (history.Receipt is null || !ValidTombstone(history.Receipt) || history.Receipt.AmendsMessageId.HasValue || history.Receipt.Id != row.Id) ||
                !rollbackIds.TryAdd(row.Id, row)) throw InvalidPrivateMailbox();
        }
        PruneRollbackIds();
        state = state with { Messages = state.Messages.Select(r =>
            RollbackBlocked(r.Message) ? r with { Principal = SenderPrincipal.Legacy } : r).ToList() };
        foreach (var id in rollbackIds.Keys)
            if (tombstones.TryGetValue(id, out var t) && RollbackBlocked(Render(t, "").Message, t.TextSha256))
                tombstones[id] = t with { Principal = SenderPrincipal.Legacy };
    }

    private bool RollbackBlocked(BrokerMessage message, string? textHash = null) =>
        rollbackIds.TryGetValue(message.Id, out var row) && row.RetainUntil > Now &&
        (row.Conflict || row.OrdinaryIdentity == SenderAdmission.Fingerprint(state.BrokerId, message, textHash));

    // Called under the store's ownership lock, before retiring either private copy. Only the private
    // file retains the alternative payload. The ordinary public message remains the one manually indexed.
    private void ResolveRollbackId(BrokerMessage ordinary, string? ordinaryTextHash, PrivateFull? full, PrivateHistory? history)
    {
        var other = full?.Receipt.Message ?? Render(history!.Receipt, "").Message;
        string ordinaryKey = SenderAdmission.Fingerprint(state.BrokerId, ordinary, ordinaryTextHash);
        bool conflict = ordinaryKey != SenderAdmission.Fingerprint(state.BrokerId, other, history?.Receipt.TextSha256);
        var until = (ordinary.ExpiresAt > other.ExpiresAt ? ordinary.ExpiresAt : other.ExpiresAt) + RecordGrace;
        if (rollbackIds.TryGetValue(ordinary.Id, out var previous) && previous.RetainUntil > Now &&
            (previous.Conflict || previous.OrdinaryIdentity == ordinaryKey && previous.Conflict == conflict)) return;
        bool keepVariant = conflict && other.ExpiresAt + RecordGrace > Now;
        var row = new RollbackId(ordinary.Id, ordinaryKey, until, conflict, keepVariant ? full : null, keepVariant ? history : null);
        var updated = new Dictionary<Guid, RollbackId>(rollbackIds) { [ordinary.Id] = row };
        SaveRollbackIds(updated);
        AppendEvent(new JsonObject { ["event"] = conflict ? IdentityConflict : "sender_duplicate_retired",
            ["messageId"] = ordinary.Id.ToString("D"), ["privateFile"] = keepVariant ? ConflictFile : null });
    }

    private void PruneRollbackIds()
    {
        if (rollbackIds.Count == 0) return;
        var fresh = new Dictionary<Guid, RollbackId>();
        bool changed = false;
        foreach (var (id, row) in rollbackIds)
        {
            if (row.RetainUntil <= Now) { changed = true; continue; }
            var expiry = row.PrivateMessage?.Receipt.Message.ExpiresAt ?? row.PrivateTombstone?.Receipt.ExpiresAt;
            if (expiry + RecordGrace <= Now) { fresh[id] = row with { PrivateMessage = null, PrivateTombstone = null }; changed = true; }
            else fresh[id] = row;
        }
        if (changed) SaveRollbackIds(fresh);
    }

    private void SaveRollbackIds(Dictionary<Guid, RollbackId> updated)
    {
        if (updated.Count > limits.MaximumTombstones || updated.Values.Count(r => r.PrivateMessage is not null) > limits.MaximumMessages)
            throw InvalidPrivateMailbox();
        WritePrivateFile(ConflictPath, new RollbackIds(1, state.BrokerId, updated.Values.ToList()));
        rollbackIds.Clear();
        foreach (var pair in updated) rollbackIds.Add(pair.Key, pair.Value);
    }
}
