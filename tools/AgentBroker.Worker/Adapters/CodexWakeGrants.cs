using AgentBroker.CodexDesktopAdapter;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBroker.Worker.Adapters;

// Lane 1109-q (DESIGN 1.5.3, review finding 5, decisions D2 and D3): which Codex chats may be woken by a queued notice.
// Automatic grants are keyed by thread, canonical home AND engine incarnation (Pid, CreationFileTime), so a grant never
// outlives the engine that proved it and never moves to another home holding the same UUID; owner grants by thread and home,
// for seven days from the owner's action. Revoking an automatic grant writes a tombstone with the same key, so the next
// unrelated tool call from that engine cannot silently re-create it; a new engine is a new key and may enrol again by its own
// call. Turning the switch off deletes nothing. Local only (never broker-state.json, whose schema a 1.0.4 worker reads).
// An unreadable, oversized or invalid file grants nothing and says so (Available false), never silently, and never stops
// the worker from starting (round 2, R1).
//
// Round 2, R2: every change reports whether it was saved. A grant that could not be saved is undone in memory, so nothing
// is live that a restart would not also see. A revocation that could not be saved stays in force in memory and stops all
// granting in this process (fail closed), and the file on disk is left as it was: deleting it would also throw away the
// tombstones of earlier revocations, letting those grants come back after a restart.
//
// Lane 1129-wake (the owner's decisions of 2026-11-29): grants no longer decide wake. Every eligible VS Code chat is wakeable
// unless the owner stopped it. A stop is keyed by thread and canonical home only (never by engine), so engine-exit pruning
// never removes it and it holds across worker and Codex engine restarts; only Allow (the pane's Wake this chat again) ends it.
// A new distinct stop is refused ("full") while MaximumStopped are held, never evicting one, because eviction would silently wake
// a chat the owner stopped. Up to MaximumStoppedRead load, so every pair a 1.10.9 file can hold survives migration (Codex review
// of draft 1, finding 1). Automatic grants are still recorded as the record of a verified enrolment (evidence, not permission);
// owner grants are no longer made, and existing ones load and lapse as before.

internal sealed record CodexAutomaticGrant(Guid Thread, string Home, uint Pid, ulong Created, DateTimeOffset At);
internal sealed record CodexOwnerGrant(Guid Thread, string Home, DateTimeOffset ExpiresAt);
internal sealed record CodexWakeTombstone(Guid Thread, string Home, uint Pid, ulong Created, DateTimeOffset At);
// Lane 1129-wake: the owner's durable opt-out for one chat in one Codex home.
internal sealed record CodexWakeStop(Guid Thread, string Home, DateTimeOffset At);
internal sealed record CodexWakeGrantsView(IReadOnlyList<CodexAutomaticGrant> Automatic, IReadOnlyList<CodexOwnerGrant> Owner,
    IReadOnlyList<CodexWakeTombstone> Tombstones, bool Available)
{
    // R7: revocations in force in memory whose save failed, until a later save succeeds.
    public IReadOnlyList<(Guid Thread, string Home)> UnsavedRevocations { get; init; } = [];
    public IReadOnlyList<CodexWakeStop> Stopped { get; init; } = [];
}
// Outcome: saved, not_saved, unavailable or full. Expires is set only when saved.
internal sealed record CodexOwnerGrantResult(DateTimeOffset? Expires, string Outcome);
// Outcome: saved (also when nothing matched), not_saved (in force in memory, granting stopped), full (at MaximumStopped, nothing
// changed) or unavailable. Allow: saved, not_saved (undone: the chat stays stopped) or unavailable.
internal sealed record CodexRevokeResult(int Removed, string Outcome);

internal interface ICodexWakeGrants
{
    // False when the file at start could not be read or validated, or a revocation could not be saved: nothing is granted.
    bool Available { get; }
    // Lane 1129-wake: Available and not stopped by the owner. No grant is needed; engine and now no longer decide anything.
    bool IsEligible(Guid thread, string home, CodexEngine engine, DateTimeOffset now);
    bool IsStopped(Guid thread, string home);
    // Ends the owner's stop of (thread, home) and that pair's tombstones.
    CodexRevokeResult Allow(Guid thread, string home);
    bool IsTombstoned(Guid thread, string home, CodexEngine engine);
    // granted, refreshed, tombstoned, full, not_saved or unavailable.
    string RecordAutomatic(Guid thread, string home, CodexEngine engine, DateTimeOffset now);
    CodexOwnerGrantResult GrantOwner(Guid thread, string home, DateTimeOffset now);
    // Deletes the owner grant and every automatic grant of (thread, home), tombstoning each automatic key, and records the
    // durable stop of (thread, home).
    CodexRevokeResult Revoke(Guid thread, string home, DateTimeOffset now);
    // Automatic grants and tombstones whose engine is neither in the complete live set nor among the processes that could not be
    // read go (an engine that exited is a new key next time). A8: an unreadable process proves no exit. Stops never go here.
    void PruneExited(IReadOnlyCollection<CodexEngine> live, IReadOnlySet<uint> unreadable);
    CodexWakeGrantsView View(DateTimeOffset now);
}

internal sealed class CodexWakeGrantStore : ICodexWakeGrants
{
    internal const string FileName = "codex-wake-grants.json";
    internal const int SchemaVersion = 1;
    internal const int MaximumAutomatic = 256, MaximumOwner = 64, MaximumTombstones = 256, MaximumStopped = 256;
    // Lane 1129-wake: the most tombstones a valid 1.10.9 file holds (see Valid), so a migration never drops a legacy stop.
    internal const int MaximumStoppedRead = MaximumTombstones + MaximumAutomatic;
    internal const long MaximumFileBytes = 1024 * 1024;
    internal static readonly TimeSpan OwnerLifetime = TimeSpan.FromDays(7);

    private readonly string? path;
    private readonly object gate = new();
    private List<CodexAutomaticGrant> automatic = [];
    private List<CodexOwnerGrant> owner = [];
    private List<CodexWakeTombstone> tombstones = [];
    private List<CodexWakeStop> stopped = [];
    private bool available = true;
    // A8 and R2: a revocation that could not be saved. Fail closed in this process: nothing is eligible and nothing is granted
    // until a later revocation's save succeeds.
    private bool revocationUnsaved;
    // Lane 1129-wake: a 1.10.9 file's tombstones became stops but the new form could not be saved. Fail closed like an unsaved
    // revocation (nothing is woken) until a save succeeds; a restart retries the migration from the unchanged file.
    private bool migrationUnsaved;
    private readonly List<(Guid Thread, string Home)> unsavedRevocations = [];

    // path null: in memory only (checks). Otherwise <data>\codex-wake-grants.json, read once here. Never throws for the file.
    internal CodexWakeGrantStore(string? dataDirectory)
    {
        if (dataDirectory is null) return;
        path = Path.Combine(dataDirectory, FileName);
        try
        {
            byte[]? bytes = ReadBounded(path);
            if (bytes is null) return; // genuinely absent: an empty store
            var document = bytes.Length > MaximumFileBytes ? null : JsonSerializer.Deserialize<GrantDocument>(bytes, Json);
            if (document is null || document.Schema != SchemaVersion || !Valid(document)) { available = false; return; }
            automatic = document.Automatic!.Select(g => new CodexAutomaticGrant(g!.Thread, g.Home!, g.Pid, g.Created, g.At)).ToList();
            owner = document.Owner!.Select(g => new CodexOwnerGrant(g!.Thread, g.Home!, g.ExpiresAt)).ToList();
            tombstones = document.Tombstones!.Select(g => new CodexWakeTombstone(g!.Thread, g.Home!, g.Pid, g.Created, g.At)).ToList();
            // Lane 1129-wake: a file written before stops existed (1.10.9) has no "stopped" member. Tombstones are made only by the
            // owner's Stop, so each tombstoned chat becomes a stop and stays stopped now that no grant is needed. Idempotent: every
            // later Stop writes a stop with its tombstone, and Allow removes both.
            if (document.Stopped is { } saved) stopped = saved.Select(g => new CodexWakeStop(g!.Thread, g.Home!, g.At)).ToList();
            else if (tombstones.Count > 0)
            {
                // Every distinct (thread, canonical home), none dropped; the converted tombstones leave the file, so the new form is
                // never larger than the 1.10.9 file. Saved at once: a store that could not save it wakes nothing (finding 1).
                stopped = tombstones.GroupBy(t => (t.Thread, CodexQueueAdapter.HomeKey(t.Home)))
                    .Select(group => group.MaxBy(t => t.At)!).Select(t => new CodexWakeStop(t.Thread, t.Home, t.At)).ToList();
                tombstones = [];
                migrationUnsaved = !Save();
            }
        }
        // R1: whatever the file holds, the worker starts with grants unavailable rather than failing to start.
        catch (Exception error) when (error is not OutOfMemoryException)
        { available = false; automatic = []; owner = []; tombstones = []; stopped = []; }
    }

    public bool Available { get { lock (gate) return available && !revocationUnsaved && !migrationUnsaved; } }
    internal bool MigrationUnsaved { get { lock (gate) return migrationUnsaved; } }
    // R2: which unavailable state, for the recovery text: a file that could not be read at start, or a revocation not saved.
    internal bool RevocationUnsaved { get { lock (gate) return revocationUnsaved; } }

    // R1: null only when the file (or its folder) does not exist. Any other failure to open or read throws, and the caller
    // reads that as unavailable. At most MaximumFileBytes + 1 bytes are ever read, so an oversized file costs no more than that.
    private static byte[]? ReadBounded(string path)
    {
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.SequentialScan); }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        using (stream)
        {
            var buffer = new byte[MaximumFileBytes + 1];
            int total = 0, read;
            while (total < buffer.Length && (read = stream.Read(buffer, total, buffer.Length - total)) > 0) total += read;
            // One byte past the bound is enough to know the file is too large; the rest is never read.
            return total > MaximumFileBytes ? buffer : buffer.AsSpan(0, total).ToArray();
        }
    }

    // A5: one home identity for grants and incarnations (CodexQueueAdapter.HomeKey).
    private static bool SameHome(string a, string b) => string.Equals(CodexQueueAdapter.HomeKey(a), CodexQueueAdapter.HomeKey(b), StringComparison.Ordinal);
    private static bool Same(Guid thread, string home, CodexEngine engine, Guid t, string h, uint pid, ulong created) =>
        t == thread && SameHome(h, home) && pid == engine.Pid && created == engine.CreationFileTime;

    public bool IsEligible(Guid thread, string home, CodexEngine engine, DateTimeOffset now)
    {
        lock (gate) return available && !revocationUnsaved && !migrationUnsaved && !StoppedLocked(thread, home);
    }

    public bool IsStopped(Guid thread, string home)
    {
        lock (gate) return StoppedLocked(thread, home);
    }

    private bool StoppedLocked(Guid thread, string home) => stopped.Any(s => s.Thread == thread && SameHome(s.Home, home));

    public CodexRevokeResult Allow(Guid thread, string home)
    {
        lock (gate)
        {
            if (!available) return new(0, "unavailable");
            var (previousStopped, previousTombstones) = (stopped.ToList(), tombstones.ToList());
            int removed = stopped.RemoveAll(s => s.Thread == thread && SameHome(s.Home, home));
            tombstones.RemoveAll(t => t.Thread == thread && SameHome(t.Home, home));
            if (removed == 0 && tombstones.Count == previousTombstones.Count && !revocationUnsaved && !migrationUnsaved) return new(0, "saved");
            if (Save())
            {
                // A successful save writes every stop still in memory, so no earlier stop is unsaved any more.
                revocationUnsaved = false; migrationUnsaved = false; unsavedRevocations.Clear();
                return new(removed, "saved");
            }
            // R2: nothing is live that a restart would not also see: the chat stays stopped.
            (stopped, tombstones) = (previousStopped, previousTombstones);
            return new(0, "not_saved");
        }
    }

    public bool IsTombstoned(Guid thread, string home, CodexEngine engine)
    {
        lock (gate) return tombstones.Any(t => Same(thread, home, engine, t.Thread, t.Home, t.Pid, t.Created));
    }

    public string RecordAutomatic(Guid thread, string home, CodexEngine engine, DateTimeOffset now)
    {
        lock (gate)
        {
            if (!available || revocationUnsaved || migrationUnsaved) return "unavailable";
            if (tombstones.Any(t => Same(thread, home, engine, t.Thread, t.Home, t.Pid, t.Created))) return "tombstoned";
            int index = automatic.FindIndex(g => Same(thread, home, engine, g.Thread, g.Home, g.Pid, g.Created));
            if (index >= 0)
            {
                // A refresh within the hour writes nothing: the key is what grants, and its time is only for eviction order.
                if (now - automatic[index].At < TimeSpan.FromHours(1)) return "refreshed";
                var before = automatic[index];
                automatic[index] = before with { At = now };
                if (Save()) return "refreshed";
                automatic[index] = before;
                return "not_saved";
            }
            // A8: tombstones are never evicted to make room. While they are at their cap a later revocation could not be
            // recorded, so no NEW automatic grant is made (existing ones may still refresh, above).
            if (tombstones.Count >= MaximumTombstones) return "full";
            var previous = automatic.ToList();
            // Bounded: the least recently refreshed automatic grant gives way; its chat enrols again by its own next call.
            if (automatic.Count >= MaximumAutomatic) automatic.Remove(automatic.MinBy(g => g.At)!);
            automatic.Add(new(thread, home, engine.Pid, engine.CreationFileTime, now));
            if (Save()) return "granted";
            automatic = previous; // R2: nothing is live that a restart would not also see
            return "not_saved";
        }
    }

    public CodexOwnerGrantResult GrantOwner(Guid thread, string home, DateTimeOffset now)
    {
        if (thread == Guid.Empty || string.IsNullOrWhiteSpace(home)) return new(null, "unavailable");
        lock (gate)
        {
            if (!available || revocationUnsaved || migrationUnsaved) return new(null, "unavailable");
            var previous = owner.ToList();
            owner.RemoveAll(g => g.ExpiresAt <= now);
            var expires = now + OwnerLifetime;
            int index = owner.FindIndex(g => g.Thread == thread && SameHome(g.Home, home));
            if (index >= 0) owner[index] = owner[index] with { ExpiresAt = expires };
            else if (owner.Count >= MaximumOwner) { owner = previous; return new(null, "full"); }
            else owner.Add(new(thread, home, expires));
            if (Save()) return new(expires, "saved");
            owner = previous; // R2: a grant the owner cannot rely on after a restart is not reported or kept
            return new(null, "not_saved");
        }
    }

    public CodexRevokeResult Revoke(Guid thread, string home, DateTimeOffset now)
    {
        lock (gate)
        {
            if (!available) return new(0, "unavailable");
            // Lane 1129-wake: at the bound a new stop is refused and nothing changes (no eviction: that would wake a stopped chat).
            bool already = StoppedLocked(thread, home);
            if (!already && stopped.Count >= MaximumStopped) return new(0, "full");
            if (!already) stopped.Add(new(thread, home, now));
            int removed = owner.RemoveAll(g => g.Thread == thread && SameHome(g.Home, home));
            foreach (var grant in automatic.Where(g => g.Thread == thread && SameHome(g.Home, home)).ToArray())
            {
                automatic.Remove(grant);
                removed++;
                // Never evicted, never refused: RecordAutomatic stops making new grants at the cap, so a tombstone for a grant
                // that exists always has room (at most one per automatic grant beyond the cap, and those go when E exits).
                if (!tombstones.Any(t => t.Thread == grant.Thread && SameHome(t.Home, grant.Home) && t.Pid == grant.Pid && t.Created == grant.Created))
                    tombstones.Add(new(grant.Thread, grant.Home, grant.Pid, grant.Created, now));
            }
            // A revocation with nothing to remove still retries a save while an earlier one is unsaved (R7: the retry).
            if (removed == 0 && already && !revocationUnsaved && !migrationUnsaved) return new(0, "saved");
            if (Save()) { revocationUnsaved = false; migrationUnsaved = false; unsavedRevocations.Clear(); return new(removed, "saved"); }
            // A retry reference only for a stop that changed something (lane 1129-wake: a new stop always does), and one per
            // (thread, home): a failed retry of the same stop adds nothing.
            if ((removed > 0 || !already) && !unsavedRevocations.Any(pair => pair.Thread == thread && SameHome(pair.Home, home))) unsavedRevocations.Add((thread, home));
            // R2: in force in memory, granting stopped in this process, the file on disk left as it was.
            revocationUnsaved = true;
            return new(removed, "not_saved");
        }
    }

    public void PruneExited(IReadOnlyCollection<CodexEngine> live, IReadOnlySet<uint> unreadable)
    {
        lock (gate)
        {
            if (!available || revocationUnsaved || migrationUnsaved) return;
            bool Alive(uint pid, ulong created) => unreadable.Contains(pid) || live.Any(e => e.Pid == pid && e.CreationFileTime == created);
            var keptAutomatic = automatic.Where(g => Alive(g.Pid, g.Created)).ToList();
            var keptTombstones = tombstones.Where(t => Alive(t.Pid, t.Created)).ToList();
            if (keptAutomatic.Count == automatic.Count && keptTombstones.Count == tombstones.Count) return;
            var (previousAutomatic, previousTombstones) = (automatic, tombstones);
            (automatic, tombstones) = (keptAutomatic, keptTombstones);
            // An unsaved prune keeps everything, so memory never claims less than the file still holds.
            if (!Save()) (automatic, tombstones) = (previousAutomatic, previousTombstones);
        }
    }

    public CodexWakeGrantsView View(DateTimeOffset now)
    {
        lock (gate) return new(automatic.ToArray(), owner.Where(g => g.ExpiresAt > now).ToArray(), tombstones.ToArray(), available && !revocationUnsaved && !migrationUnsaved)
        { UnsavedRevocations = unsavedRevocations.ToArray(), Stopped = stopped.ToArray() };
    }

    // One writer (the gate), write-to-temp then replace. True only when the new file is in place. Round 2 (R2, writer and reader
    // limits): a state the constructor would refuse at the next start (a row it rejects, or more than MaximumFileBytes once
    // serialized) is never written; the previous file stays and the caller reports not saved.
    private bool Save()
    {
        var document = new GrantDocument
        {
            Schema = SchemaVersion,
            Automatic = automatic.Select(g => (GrantRow?)new GrantRow { Thread = g.Thread, Home = g.Home, Pid = g.Pid, Created = g.Created, At = g.At }).ToList(),
            Owner = owner.Select(g => (GrantRow?)new GrantRow { Thread = g.Thread, Home = g.Home, ExpiresAt = g.ExpiresAt }).ToList(),
            Tombstones = tombstones.Select(g => (GrantRow?)new GrantRow { Thread = g.Thread, Home = g.Home, Pid = g.Pid, Created = g.Created, At = g.At }).ToList(),
            // Lane 1129-wake: absent while empty, so a file with no stops is exactly a 1.10.9 file. A 1.10.9 worker refuses a file
            // holding stops (it disallows unknown members) and then wakes nothing: a rollback fails closed.
            Stopped = stopped.Count == 0 ? null : stopped.Select(g => (GrantRow?)new GrantRow { Thread = g.Thread, Home = g.Home, At = g.At }).ToList(),
        };
        if (!Valid(document)) return false;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(document, Json);
        if (bytes.Length > MaximumFileBytes) return false;
        if (path is null) return true;
        string temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("AgentBroker: the Codex wake grants could not be saved.");
            return false;
        }
    }

    // R1: a null element anywhere is invalid, not an exception.
    private static bool Valid(GrantDocument document) =>
        document.Automatic is { Count: <= MaximumAutomatic } && document.Owner is { Count: <= MaximumOwner } &&
        // Past MaximumTombstones only by revoking grants that already exist (A8), so the file can hold at most both bounds.
        document.Tombstones is { Count: <= MaximumTombstones + MaximumAutomatic } &&
        document.Automatic.All(g => g is not null && g.Thread != Guid.Empty && ValidHome(g.Home) && g.Pid > 0 && g.Created > 0) &&
        document.Owner.All(g => g is not null && g.Thread != Guid.Empty && ValidHome(g.Home)) &&
        document.Tombstones.All(g => g is not null && g.Thread != Guid.Empty && ValidHome(g.Home) && g.Pid > 0 && g.Created > 0) &&
        (document.Stopped is null || document.Stopped.Count <= MaximumStoppedRead &&
            document.Stopped.All(g => g is not null && g.Thread != Guid.Empty && ValidHome(g.Home)) &&
            // Codex code review, finding 3: a tombstone is only ever written with its stop, so a tombstone whose (thread, home) is
            // not in a present stop list means a repaired or damaged file: refused (fail closed), never read as fewer stops.
            document.Tombstones.All(t => document.Stopped.Any(s => s!.Thread == t!.Thread && SameHome(s.Home!, t.Home!))));

    private static bool ValidHome(string? home) => home is { Length: > 2 and <= 1024 } && Path.IsPathFullyQualified(home) && !home.Any(char.IsControl);

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed class GrantDocument
    {
        public int Schema { get; set; }
        public List<GrantRow?>? Automatic { get; set; }
        public List<GrantRow?>? Owner { get; set; }
        public List<GrantRow?>? Tombstones { get; set; }
        public List<GrantRow?>? Stopped { get; set; }
    }

    private sealed class GrantRow
    {
        public Guid Thread { get; set; }
        public string? Home { get; set; }
        public uint Pid { get; set; }
        public ulong Created { get; set; }
        public DateTimeOffset At { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
    }
}
