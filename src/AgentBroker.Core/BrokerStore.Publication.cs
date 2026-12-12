using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBroker.Core;

public sealed partial class BrokerStore
{
    private sealed record StagedAdmission(MessageReceipt Receipt, SenderPrincipal Principal, string Identity, bool SettleParent);
    private sealed record PublicationBatch(int Version, Guid BrokerId, List<StagedAdmission> Entries);
    private readonly AdmissionEvidence evidence;
    private bool publicationOnDisk;
    private bool publicationCleanupPending;
    private PublicationBatch? inFlightPublication;
    private sealed record PrivateFileFingerprint(long Length, byte[] Hash);
    // A null entry means the store observed an absent file. No entry means its state is unknown.
    private readonly Dictionary<string, PrivateFileFingerprint?> publishedPrivateFiles = new(StringComparer.Ordinal);
    private string PublicationPath => Path.Combine(Path.GetDirectoryName(path)!, "broker-publishing.json");

    public string? SenderVerificationDiagnostic
    {
        get
        {
            lock (gate)
            {
                EnsureOpen();
                evidence.CheckAvailability();
                var issues = new List<string>();
                if (publicationCleanupPending)
                    issues.Add("The last admission was saved. New verified mail must wait until AgentBroker can remove broker-publishing.json.");
                if (evidence.Failure is { } problem)
                    issues.Add($"{problem}. Automatic delivery is paused. Read or acknowledge messages in the inbox.");
                var amendmentConflict = amendmentConflicts.Values.FirstOrDefault(row => row.ConflictUntil > Now);
                if (amendmentConflict is not null)
                {
                    bool retained = (amendmentConflict.Full?.Message.ExpiresAt ?? amendmentConflict.History?.ExpiresAt) + RecordGrace > Now;
                    issues.Add($"{IdentityConflict}. A restored message shares an amendment ID. " +
                        (retained ? $"See {AmendmentFile} for the retained amendment record." : "The amendment record's retention period has ended."));
                }
                var conflict = rollbackIds.Values.FirstOrDefault(row => row.Conflict && row.RetainUntil > Now);
                if (conflict is not null)
                {
                    bool retained = conflict.PrivateMessage?.Receipt.Message.ExpiresAt + RecordGrace > Now ||
                        conflict.PrivateTombstone?.Receipt.ExpiresAt + RecordGrace > Now;
                    issues.Add($"{IdentityConflict}. Message {conflict.Id:D} is read-only. " +
                        (retained ? $"The private record is in {ConflictFile}." : "The private record's retention period has ended."));
                }
                if (state.Messages.Count + AlternativeTextCount > limits.MaximumMessages ||
                    (long)state.Messages.Count + tombstones.Count + AlternativeRecordCount > limits.MaximumTombstones)
                    issues.Add("message_limit. Restored mail exceeds the combined storage limit. Existing mail remains readable.");
                if (state.Messages.Concat(AlternativeMessages()).Where(r => r.Message.ExpiresAt > Now && IsOutstanding(r.Status))
                    .GroupBy(r => r.Message.Recipient).Any(g => g.Count() > limits.MaximumPendingPerSession))
                    issues.Add("recipient_queue_full. A restored inbox exceeds its pending limit. Read or acknowledge existing mail to free space.");
                return issues.Count == 0 ? null : string.Join(" ", issues);
            }
        }
    }

    private bool MayDispatch(MessageReceipt receipt) => MayDispatch(receipt, IsConflicted(receipt.Message.Id));
    private bool MayDispatch(MessageReceipt receipt, bool conflicted) => evidence.Failure is null && receipt.CanActuate && !conflicted;
    private MessageReceipt WithAdmissionHealth(MessageReceipt receipt)
    {
        if (IsConflicted(receipt.Message.Id)) return receipt with { Reason = IdentityConflict };
        if (receipt.Status == MessageStatus.Accepted && IsMailboxOnlyOutbound(receipt))
        {
            if (!receipt.InPrivateMailbox && evidence.Failure is not null) return receipt with { Reason = SenderAdmission.EvidenceReason };
            if (!MailboxPeerSupported(receipt.Message.Recipient.BrokerId)) return receipt with { Reason = SenderAdmission.PeerSupportRequired };
            if (receipt.Reason is null or SenderAdmission.PeerSupportRequired)
                return receipt with { Reason = SenderAdmission.MailboxReason(receipt.Principal, receipt.ProtectedConversation) };
            return receipt;
        }
        if (receipt.Status != MessageStatus.Accepted || receipt.InPrivateMailbox) return receipt;
        string? reason = evidence.Failure is not null ? SenderAdmission.EvidenceReason :
            SenderAdmission.MailboxReason(receipt.Principal, receipt.ProtectedConversation);
        return reason is null ? receipt : receipt with { Reason = reason };
    }

    private bool PreparePublicSnapshot(State next, string temporary)
    {
        var ordinary = next.Messages.Where(r => !r.InPrivateMailbox && !Tombstoned(r)).ToList();
        ordinary.RemoveAll(r => r.Message.AmendsMessageId.HasValue);
        if (File.Exists(path) && ReferenceEquals(next.Peers, state.Peers) &&
            ordinary.SequenceEqual(state.Messages.Where(r => r.Message.AmendsMessageId is null && !r.InPrivateMailbox))) return false;
        using var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        JsonSerializer.Serialize(stream, next with { Messages = ordinary }, Json);
        stream.Flush(true);
        return true;
    }

    private void LoadSenderEvidence()
    {
        state = state with { Messages = state.Messages.Select(receipt =>
            receipt with { Principal = receipt.Message.Sender.SessionId == NoticeSessionId && receipt.Reason == SenderAdmission.UnverifiedReason
                ? SenderPrincipal.Unverified : evidence.Lookup(receipt.Message) }).ToList() };
    }

    private bool StagePublication(ref State next)
    {
        var before = state.Messages.ToDictionary(r => r.Message.Id);
        var settled = next.Messages.Where(r => r.Status == MessageStatus.Delivered && r.Reason == "reply_receipt" &&
            before.TryGetValue(r.Message.Id, out var previous) && previous.Status != MessageStatus.Delivered)
            .Select(r => r.Message.Id).ToHashSet();
        var entries = next.Messages.Where(r => r.Message.AmendsMessageId is null && r.CanActuate &&
                (!before.TryGetValue(r.Message.Id, out var existing) || existing.IncompletePublication))
            .Select(r => new StagedAdmission(r, r.Principal, SenderAdmission.Fingerprint(state.BrokerId, r.Message),
                r.Message.ReplyTo is Guid parent && settled.Contains(parent))).ToList();
        if (entries.Count == 0) return false;
        if (publicationCleanupPending) RetirePublication();
        if (publicationOnDisk) throw new IOException("Recover the previous staged publication before admitting another batch.");
        var batch = new PublicationBatch(1, state.BrokerId, entries);
        WritePrivateFile(PublicationPath, batch);
        inFlightPublication = batch;
        publicationOnDisk = true;
        CommitStageProbe?.Invoke("admission-staged");
        if (entries.All(entry => evidence.Confirm(entry.Receipt.Message, entry.Principal)))
        {
            CommitStageProbe?.Invoke("admission-confirmed");
            return true;
        }

        // Leave the whole batch readable with its original principal. A reply whose admission could not
        // be confirmed cannot spend its parent's pending receipt. Nothing from this batch enters schema 1.
        var restricted = entries.ToDictionary(entry => entry.Receipt.Message.Id);
        var restore = entries.Where(entry => entry.SettleParent).Select(entry => entry.Receipt.Message.ReplyTo!.Value).ToHashSet();
        next = next with { Messages = next.Messages.Select(r => restricted.TryGetValue(r.Message.Id, out var entry)
            ? AsIncomplete(r, entry, SenderAdmission.EvidenceReason)
            : restore.Contains(r.Message.Id) ? before[r.Message.Id] : r).ToList() };
        return true;
    }

    private static MessageReceipt AsIncomplete(MessageReceipt receipt, StagedAdmission entry, string reason) => receipt with
    {
        Principal = entry.Principal, InPrivateMailbox = true, IncompletePublication = true,
        SettleParentOnRetry = entry.SettleParent, Reason = receipt.Status == MessageStatus.Accepted ? reason : receipt.Reason
    };

    private void RecoverPublication()
    {
        byte[] data;
        try { data = ReadBounded(PublicationPath); }
        catch (FileNotFoundException) { publishedPrivateFiles[PublicationPath] = null; return; }
        var batch = JsonSerializer.Deserialize<PublicationBatch>(data, JournalJson);
        if (batch is not { Version: 1 } || batch.BrokerId != state.BrokerId || batch.Entries is not { Count: > 0 } ||
            batch.Entries.Count > limits.MaximumMessages) throw InvalidPrivateMailbox();
        publishedPrivateFiles[PublicationPath] = new(data.LongLength, SHA256.HashData(data));
        publicationOnDisk = true;
        var messages = state.Messages.ToList();
        var seen = new HashSet<Guid>();
        foreach (var entry in batch.Entries)
        {
            if (entry?.Receipt is not { Status: MessageStatus.Accepted } fresh || !ValidReceipt(fresh) || fresh.Message.AmendsMessageId.HasValue ||
                !SenderAdmission.CanActuate(entry.Principal) || !seen.Add(fresh.Message.Id) ||
                !string.Equals(entry.Identity, SenderAdmission.Fingerprint(state.BrokerId, fresh.Message), StringComparison.Ordinal))
                throw InvalidPrivateMailbox();
            int index = messages.FindIndex(r => r.Message.Id == fresh.Message.Id);
            var privateEntry = new PrivateFull(fresh, entry.Principal, false, true, entry.SettleParent);
            if (index >= 0 && !messages[index].InPrivateMailbox)
            {
                ResolveRollbackId(messages[index].Message, null, privateEntry, null);
                messages[index] = messages[index] with { Principal = SenderPrincipal.Legacy };
                continue;
            }
            if (tombstones.TryGetValue(fresh.Message.Id, out var tomb))
            {
                if (!tomb.InPrivateMailbox)
                {
                    ResolveRollbackId(Render(tomb, "").Message, tomb.TextSha256, privateEntry, null);
                    tombstones[tomb.Id] = tomb with { Principal = SenderPrincipal.Legacy };
                }
                continue;
            }
            if (index >= 0 && messages[index].Message != fresh.Message) throw InvalidPrivateMailbox();
            if (index >= 0 && messages[index].Status != MessageStatus.Accepted) continue;
            var restored = AsIncomplete(index < 0 ? fresh : messages[index], entry, SenderAdmission.IncompleteReason);
            if (index < 0) messages.Add(restored); else messages[index] = restored;
        }
        // A staged reply can survive together with the parent whose acknowledgement would have
        // funded its last text slot. Keep both; the next fresh admission observes the combined bound.
        // The complete private batch remains durable while its restricted replacement is committed.
        Commit(state with { Messages = messages });
        RetirePublication();
    }

    private void CompletePublication()
    {
        publicationCleanupPending = true;
        try { RetirePublication(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private void RetirePublication()
    {
        File.Delete(PublicationPath);
        publishedPrivateFiles[PublicationPath] = null;
        publicationCleanupPending = false;
        publicationOnDisk = false;
        inFlightPublication = null;
    }

    private void WithdrawUnpublished()
    {
        if (inFlightPublication is not { } batch) return;
        evidence.Withdraw(batch.Entries.Select(entry => entry.Receipt.Message));
        RetirePublication();
    }

    private bool OriginalSnapshotStillPublished()
    {
        // Replacement can report a sharing violation or access denied depending on the filesystem.
        // Roll back only if the complete ordinary snapshot still matches the state before this commit.
        try
        {
            var persisted = JsonSerializer.Deserialize<State>(ReadBounded(path), Json);
            return persisted is not null && persisted.Version == state.Version && persisted.BrokerId == state.BrokerId &&
                persisted.Peers.SequenceEqual(state.Peers) && persisted.Messages.SequenceEqual(state.Messages.Where(r => r.Message.AmendsMessageId is null && !r.InPrivateMailbox));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        { return false; }
    }

    private MessageReceipt RetryPublication(MessageReceipt receipt)
    {
        if (evidence.Failure is not null) evidence.CheckAvailability();
        var messages = Expire(state.Messages);
        int index = messages.FindIndex(r => r.Message.Id == receipt.Message.Id);
        if (index < 0 || messages[index].Status != MessageStatus.Accepted || evidence.Failure is not null) return receipt;
        if (receipt.Message.ReplyTo is Guid parent)
        {
            var original = Stored(parent, null, out _);
            if (original is null || original.InPrivateMailbox || IsConflicted(parent)) return receipt;
            if (receipt.SettleParentOnRetry && sessions.TryGetValue(receipt.Message.Sender, out var owner) && Live(owner))
                StageLocalReplyReceipt(messages, parent);
        }
        var eligible = receipt with { IncompletePublication = false, InPrivateMailbox = false, SettleParentOnRetry = false, Reason = null };
        messages[index] = eligible;
        if (messages.Count(r => !r.InPrivateMailbox && !Tombstoned(r)) > limits.MaximumMessages) return receipt;
        Commit(state with { Messages = messages });
        return Stored(eligible.Message.Id, null, out _)!;
    }

    private T? ReadPrivateSnapshot<T>(string file, Func<InvalidDataException> invalid) where T : class
    {
        FileStream input;
        try { input = File.OpenRead(file); }
        catch (FileNotFoundException) { publishedPrivateFiles[file] = null; return null; }
        using (input)
        {
            if (input.Length > maximumStateBytes + (long)limits.MaximumTombstones * MaximumJournalLineBytes) throw invalid();
            using var hash = SHA256.Create();
            using var reader = new CryptoStream(input, hash, CryptoStreamMode.Read, leaveOpen: true);
            var result = JsonSerializer.Deserialize<T>(reader, JournalJson) ?? throw invalid();
            reader.CopyTo(Stream.Null);
            publishedPrivateFiles[file] = new(input.Length, hash.Hash!);
            return result;
        }
    }

    private bool OriginalPrivateFileStillPublished(string file)
    {
        if (!publishedPrivateFiles.TryGetValue(file, out var previous)) return false;
        try
        {
            using var current = File.OpenRead(file);
            return previous is not null && current.Length == previous.Length &&
                SHA256.HashData(current).AsSpan().SequenceEqual(previous.Hash);
        }
        catch (FileNotFoundException) { return previous is null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private void WritePrivateFile<T>(string file, T value)
    {
        string temporary = file + ".next";
        try
        {
            PrivateFileFingerprint replacement;
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                using var hash = SHA256.Create();
                using var writer = new CryptoStream(output, hash, CryptoStreamMode.Write, leaveOpen: true);
                JsonSerializer.Serialize(writer, value, JournalJson);
                writer.FlushFinalBlock();
                output.Flush(true);
                replacement = new(output.Length, hash.Hash!);
            }
            CommitStageProbe?.Invoke("private-file-ready");
            try { ReplaceFile(temporary, file); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A missing scratch file can mean the replacement took effect before the error.
                if (!File.Exists(temporary) || !OriginalPrivateFileStillPublished(file)) reopenRequired = true;
                throw;
            }
            publishedPrivateFiles[file] = replacement;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
