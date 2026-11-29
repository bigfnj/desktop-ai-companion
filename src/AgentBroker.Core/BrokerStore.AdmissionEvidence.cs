using System.Text.Json;

namespace AgentBroker.Core;

public sealed partial class BrokerStore
{
    // Positive evidence applies only to a previously staged, complete message. Only admission publishes it.
    // A missing entry is never authority. A damaged journal remains available for diagnosis and is never truncated.
    internal sealed class AdmissionEvidence
    {
        internal const string FileName = "broker-admission.jsonl";
        private const int EntryBytes = 512;
        private const int CompactionSlack = 1024;
        private sealed record Header(int Version, Guid BrokerId);
        private sealed record Entry(Guid Id, string Identity, SenderPrincipal Principal, DateTimeOffset ExpiresAt);
        private readonly string path;
        private readonly Guid broker;
        private readonly int maximum;
        private readonly Func<DateTimeOffset> now;
        private readonly Dictionary<Guid, Entry> proofs = [];
        private long length;
        private int lines;
        private DateTime lastWrite;
        private bool recheckAfterSharingFailure;
        internal string? Failure { get; private set; }

        internal AdmissionEvidence(string directory, Guid broker, int maximum, Func<DateTimeOffset> now)
        {
            path = Path.Combine(directory, FileName);
            this.broker = broker;
            this.maximum = maximum;
            this.now = now;
            try { Load(); }
            catch (FileNotFoundException) { }
            catch (Exception error) when (StorageError(error)) { Failure = "sender_evidence_unreadable"; }
        }

        private static bool StorageError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException;

        private void Load()
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long maximumBytes = (2L * maximum + CompactionSlack + 2) * EntryBytes;
            // A crash immediately after creating the file leaves no proofs to recover.
            if (stream.Length == 0) return;
            if (stream.Length > maximumBytes) throw new InvalidDataException("Invalid admission journal size.");
            var buffer = new byte[8192];
            var line = new byte[EntryBytes];
            int used = 0, count;
            bool header = false;
            while ((count = stream.Read(buffer)) > 0)
            {
                length += count;
                if (length > maximumBytes) throw new InvalidDataException("Admission journal grew past its bound.");
                foreach (byte value in buffer.AsSpan(0, count))
                {
                    if (value != (byte)'\n')
                    {
                        if (used == line.Length) throw new InvalidDataException("Oversized admission record.");
                        line[used++] = value;
                        continue;
                    }
                    if (!header)
                    {
                        if (JsonSerializer.Deserialize<Header>(line.AsSpan(0, used), JournalJson) != new Header(1, broker))
                            throw new InvalidDataException("Admission journal identity mismatch.");
                        header = true;
                    }
                    else
                    {
                        var entry = JsonSerializer.Deserialize<Entry>(line.AsSpan(0, used), JournalJson);
                        if (entry is null || entry.Id == Guid.Empty || entry.Identity is not { Length: 64 } ||
                            !entry.Identity.All(Uri.IsHexDigit) || !SenderAdmission.CanActuate(entry.Principal))
                            throw new InvalidDataException("Invalid admission record.");
                        if (entry.ExpiresAt > now() - RecordGrace)
                        {
                            if (proofs.TryGetValue(entry.Id, out var previous) && previous != entry)
                                throw new InvalidDataException("Conflicting admission records.");
                            proofs[entry.Id] = entry;
                        }
                        if (proofs.Count > maximum) throw new InvalidDataException("Too many retained admissions.");
                        lines++;
                    }
                    used = 0;
                }
            }
            if (!header || used != 0) throw new InvalidDataException("Incomplete admission journal.");
            lastWrite = File.GetLastWriteTimeUtc(path);
        }

        internal SenderPrincipal Lookup(BrokerMessage message, string? tombstoneTextHash = null) =>
            Failure is null && proofs.TryGetValue(message.Id, out var entry) && entry.ExpiresAt > now() - RecordGrace &&
            string.Equals(entry.Identity, SenderAdmission.Fingerprint(broker, message, tombstoneTextHash), StringComparison.Ordinal)
                ? entry.Principal : SenderPrincipal.Legacy;

        internal void CheckAvailability()
        {
            if (length == 0 || (Failure is not null && !recheckAfterSharingFailure)) return;
            try
            {
                using var current = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                bool unchanged = current.Length == length && File.GetLastWriteTimeUtc(path) == lastWrite;
                if (unchanged && recheckAfterSharingFailure)
                {
                    // The held read handle excludes writers throughout a new bounded parse. A matching
                    // size and timestamp alone cannot restore sender authority after a read failure.
                    var disk = new AdmissionEvidence(Path.GetDirectoryName(path)!, broker, maximum, now);
                    var cutoff = now() - RecordGrace;
                    var retained = proofs.Values.Where(entry => entry.ExpiresAt > cutoff).ToArray();
                    unchanged = disk.Failure is null && disk.lines == lines && disk.proofs.Count == retained.Length &&
                        retained.All(entry => disk.proofs.TryGetValue(entry.Id, out var found) && entry == found);
                }
                recheckAfterSharingFailure = false;
                Failure = unchanged ? null : "sender_evidence_changed";
            }
            catch (Exception error) when (StorageError(error))
            {
                Failure = "sender_evidence_unreadable";
                recheckAfterSharingFailure = true;
            }
        }

        internal bool Confirm(BrokerMessage message, SenderPrincipal principal)
        {
            CheckAvailability();
            if (Failure is not null || !SenderAdmission.CanActuate(principal)) return false;
            var entry = new Entry(message.Id, SenderAdmission.Fingerprint(broker, message), principal, message.ExpiresAt);
            if (proofs.TryGetValue(entry.Id, out var known) && known.ExpiresAt > now() - RecordGrace) return known == entry;
            try
            {
                if (proofs.Count >= maximum || lines >= 2L * maximum + CompactionSlack) Compact();
                if (proofs.Count >= maximum) return false;
                using (var stream = new FileStream(path, length == 0 ? FileMode.OpenOrCreate : FileMode.Open,
                    FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    if (stream.Length != length) throw new InvalidDataException("Admission journal changed during use.");
                    stream.Position = length;
                    if (length == 0) WriteJournalLine(stream, new Header(1, broker));
                    WriteJournalLine(stream, entry);
                    stream.Flush(true);
                    length = stream.Length;
                }
                lastWrite = File.GetLastWriteTimeUtc(path);
                proofs[entry.Id] = entry;
                lines++;
                return true;
            }
            catch (Exception error) when (StorageError(error))
            {
                Failure = "sender_evidence_not_saved";
                return false;
            }
        }

        private void Compact()
        {
            var cutoff = now() - RecordGrace;
            Rewrite(proofs.Values.Where(entry => entry.ExpiresAt > cutoff).ToArray());
        }

        // The destination refused replacement before publication. Remove only the corresponding
        // bound proofs, preserving older lifetimes and every unrelated admission.
        internal void Withdraw(IEnumerable<BrokerMessage> unpublished)
        {
            var remove = unpublished.Where(message => proofs.TryGetValue(message.Id, out var proof) &&
                    proof.Identity == SenderAdmission.Fingerprint(broker, message))
                .Select(message => message.Id).ToHashSet();
            if (remove.Count == 0) return;
            CheckAvailability();
            if (Failure is not null) throw new IOException("Preserve the unavailable admission journal and staged mail for recovery.");
            Rewrite(proofs.Values.Where(entry => !remove.Contains(entry.Id)).ToArray());
        }

        private void Rewrite(Entry[] retained)
        {
            string temporary = path + ".next";
            try
            {
                long newLength;
                using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    WriteJournalLine(stream, new Header(1, broker));
                    foreach (var entry in retained) WriteJournalLine(stream, entry);
                    stream.Flush(true);
                    newLength = stream.Length;
                }
                ReplaceFile(temporary, path);
                lastWrite = File.GetLastWriteTimeUtc(path);
                proofs.Clear();
                foreach (var entry in retained) proofs.Add(entry.Id, entry);
                length = newLength;
                lines = retained.Length;
            }
            finally
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (StorageError(error)) { }
            }
        }
    }
}
