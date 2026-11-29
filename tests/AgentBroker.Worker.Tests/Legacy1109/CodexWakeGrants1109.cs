// Lane 1129-wake (Codex review of the default-on design, finding 6): the 1.10.9 reader, verbatim from
// `git show 0dcb3995:tools/AgentBroker.Worker/Adapters/CodexWakeGrants.cs` (SHA-256 4861262750bfe6af03a8655d7137f3bbed22eb3eb92281dd272e63c4510c4304),
// with only its namespace changed and one using added, so the rollback check runs the real 1.10.9 code against a file the
// new store wrote. Do not edit the code below; replace it from git if the pinned commit changes.
using AgentBroker.CodexDesktopAdapter;
using System.Text.Json;
using System.Text.Json.Serialization;

using AgentBroker.Worker.Adapters;

namespace AgentBroker.Worker.Tests.Legacy1109;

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

internal sealed record CodexAutomaticGrant(Guid Thread, string Home, uint Pid, ulong Created, DateTimeOffset At);
internal sealed record CodexOwnerGrant(Guid Thread, string Home, DateTimeOffset ExpiresAt);
internal sealed record CodexWakeTombstone(Guid Thread, string Home, uint Pid, ulong Created, DateTimeOffset At);
internal sealed record CodexWakeGrantsView(IReadOnlyList<CodexAutomaticGrant> Automatic, IReadOnlyList<CodexOwnerGrant> Owner,
    IReadOnlyList<CodexWakeTombstone> Tombstones, bool Available)
{
    // R7: revocations in force in memory whose save failed, until a later save succeeds.
    public IReadOnlyList<(Guid Thread, string Home)> UnsavedRevocations { get; init; } = [];
}
// Outcome: saved, not_saved, unavailable or full. Expires is set only when saved.
internal sealed record CodexOwnerGrantResult(DateTimeOffset? Expires, string Outcome);
// Outcome: saved (also when nothing matched), not_saved (in force in memory, granting stopped) or unavailable.
internal sealed record CodexRevokeResult(int Removed, string Outcome);

internal interface ICodexWakeGrants
{
    // False when the file at start could not be read or validated, or a revocation could not be saved: nothing is granted.
    bool Available { get; }
    bool IsEligible(Guid thread, string home, CodexEngine engine, DateTimeOffset now);
    bool IsTombstoned(Guid thread, string home, CodexEngine engine);
    // granted, refreshed, tombstoned, full, not_saved or unavailable.
    string RecordAutomatic(Guid thread, string home, CodexEngine engine, DateTimeOffset now);
    CodexOwnerGrantResult GrantOwner(Guid thread, string home, DateTimeOffset now);
    // Deletes the owner grant and every automatic grant of (thread, home), tombstoning each automatic key.
    CodexRevokeResult Revoke(Guid thread, string home, DateTimeOffset now);
    // Automatic grants and tombstones whose engine is neither in the complete live set nor among the processes that could not be
    // read go (an engine that exited is a new key next time). A8: an unreadable process proves no exit.
    void PruneExited(IReadOnlyCollection<CodexEngine> live, IReadOnlySet<uint> unreadable);
    CodexWakeGrantsView View(DateTimeOffset now);
}

internal sealed class CodexWakeGrantStore : ICodexWakeGrants
{
    internal const string FileName = "codex-wake-grants.json";
    internal const int SchemaVersion = 1;
    internal const int MaximumAutomatic = 256, MaximumOwner = 64, MaximumTombstones = 256;
    internal const long MaximumFileBytes = 1024 * 1024;
    internal static readonly TimeSpan OwnerLifetime = TimeSpan.FromDays(7);

    private readonly string? path;
    private readonly object gate = new();
    private List<CodexAutomaticGrant> automatic = [];
    private List<CodexOwnerGrant> owner = [];
    private List<CodexWakeTombstone> tombstones = [];
    private bool available = true;
    // A8 and R2: a revocation that could not be saved. Fail closed in this process: nothing is eligible and nothing is granted
    // until a later revocation's save succeeds.
    private bool revocationUnsaved;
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
        }
        // R1: whatever the file holds, the worker starts with grants unavailable rather than failing to start.
        catch (Exception error) when (error is not OutOfMemoryException)
        { available = false; automatic = []; owner = []; tombstones = []; }
    }

    public bool Available { get { lock (gate) return available && !revocationUnsaved; } }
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
        lock (gate)
        {
            if (!available || revocationUnsaved) return false;
            if (owner.Any(g => g.Thread == thread && SameHome(g.Home, home) && g.ExpiresAt > now)) return true;
            return automatic.Any(g => Same(thread, home, engine, g.Thread, g.Home, g.Pid, g.Created)) &&
                !tombstones.Any(t => Same(thread, home, engine, t.Thread, t.Home, t.Pid, t.Created));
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
            if (!available || revocationUnsaved) return "unavailable";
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
            if (!available || revocationUnsaved) return new(null, "unavailable");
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
            if (removed == 0 && !revocationUnsaved) return new(0, "saved");
            if (Save()) { revocationUnsaved = false; unsavedRevocations.Clear(); return new(removed, "saved"); }
            // A retry reference only for a stop that removed a grant, and one per (thread, home): a stop of a chat with no grant,
            // or a failed retry, adds nothing.
            if (removed > 0 && !unsavedRevocations.Any(pair => pair.Thread == thread && SameHome(pair.Home, home))) unsavedRevocations.Add((thread, home));
            // R2: in force in memory, granting stopped in this process, the file on disk left as it was.
            revocationUnsaved = true;
            return new(removed, "not_saved");
        }
    }

    public void PruneExited(IReadOnlyCollection<CodexEngine> live, IReadOnlySet<uint> unreadable)
    {
        lock (gate)
        {
            if (!available || revocationUnsaved) return;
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
        lock (gate) return new(automatic.ToArray(), owner.Where(g => g.ExpiresAt > now).ToArray(), tombstones.ToArray(), available && !revocationUnsaved)
        { UnsavedRevocations = unsavedRevocations.ToArray() };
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
        document.Tombstones.All(g => g is not null && g.Thread != Guid.Empty && ValidHome(g.Home) && g.Pid > 0 && g.Created > 0);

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
