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
// An unreadable or invalid file grants nothing and says so (Unavailable), never silently.

internal sealed record CodexAutomaticGrant(Guid Thread, string Home, uint Pid, ulong Created, DateTimeOffset At);
internal sealed record CodexOwnerGrant(Guid Thread, string Home, DateTimeOffset ExpiresAt);
internal sealed record CodexWakeTombstone(Guid Thread, string Home, uint Pid, ulong Created, DateTimeOffset At);
internal sealed record CodexWakeGrantsView(IReadOnlyList<CodexAutomaticGrant> Automatic, IReadOnlyList<CodexOwnerGrant> Owner,
    IReadOnlyList<CodexWakeTombstone> Tombstones, bool Available);

internal interface ICodexWakeGrants
{
    // False when the file at start could not be read or validated: every query then grants nothing.
    bool Available { get; }
    bool IsEligible(Guid thread, string home, CodexEngine engine, DateTimeOffset now);
    bool IsTombstoned(Guid thread, string home, CodexEngine engine);
    // granted, refreshed, tombstoned, full or unavailable.
    string RecordAutomatic(Guid thread, string home, CodexEngine engine, DateTimeOffset now);
    // The new expiry, or null when the store is unavailable or full.
    DateTimeOffset? GrantOwner(Guid thread, string home, DateTimeOffset now);
    // Deletes the owner grant and every automatic grant of (thread, home), tombstoning each automatic key. Returns how many went.
    int Revoke(Guid thread, string home, DateTimeOffset now);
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
    internal static readonly TimeSpan OwnerLifetime = TimeSpan.FromDays(7);

    private readonly string? path;
    private readonly object gate = new();
    private List<CodexAutomaticGrant> automatic = [];
    private List<CodexOwnerGrant> owner = [];
    private List<CodexWakeTombstone> tombstones = [];
    private bool available = true;
    // A8: a revocation that could not be written durably. Fail closed: nothing is eligible and nothing new is granted in this
    // process, and the file was removed if it could be, so a restart cannot bring the revoked grant back either.
    private bool revocationUnsaved;

    // path null: in memory only (checks). Otherwise <data>\codex-wake-grants.json, read once here.
    internal CodexWakeGrantStore(string? dataDirectory)
    {
        if (dataDirectory is null) return;
        path = Path.Combine(dataDirectory, FileName);
        try
        {
            if (!File.Exists(path)) return;
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length > 1024 * 1024) { available = false; return; }
            var document = JsonSerializer.Deserialize<GrantDocument>(bytes, Json);
            if (document is null || document.Schema != SchemaVersion || !Valid(document)) { available = false; return; }
            automatic = document.Automatic!.Select(g => new CodexAutomaticGrant(g.Thread, g.Home!, g.Pid, g.Created, g.At)).ToList();
            owner = document.Owner!.Select(g => new CodexOwnerGrant(g.Thread, g.Home!, g.ExpiresAt)).ToList();
            tombstones = document.Tombstones!.Select(g => new CodexWakeTombstone(g.Thread, g.Home!, g.Pid, g.Created, g.At)).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        { available = false; automatic = []; owner = []; tombstones = []; }
    }

    public bool Available { get { lock (gate) return available && !revocationUnsaved; } }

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
            // A8: tombstones are never evicted to make room. While they are at their cap a later revocation could not be
            // recorded, so no NEW automatic grant is made (existing ones may still refresh, below).
            int index = automatic.FindIndex(g => Same(thread, home, engine, g.Thread, g.Home, g.Pid, g.Created));
            if (index >= 0)
            {
                // A refresh within the hour writes nothing: the key is what grants, and its time is only for eviction order.
                if (now - automatic[index].At < TimeSpan.FromHours(1)) return "refreshed";
                automatic[index] = automatic[index] with { At = now };
                Save();
                return "refreshed";
            }
            if (tombstones.Count >= MaximumTombstones) return "full";
            // Bounded: the least recently refreshed automatic grant gives way; its chat enrols again by its own next call.
            if (automatic.Count >= MaximumAutomatic) automatic.Remove(automatic.MinBy(g => g.At)!);
            automatic.Add(new(thread, home, engine.Pid, engine.CreationFileTime, now));
            Save();
            return "granted";
        }
    }

    public DateTimeOffset? GrantOwner(Guid thread, string home, DateTimeOffset now)
    {
        if (thread == Guid.Empty || string.IsNullOrWhiteSpace(home)) return null;
        lock (gate)
        {
            if (!available || revocationUnsaved) return null;
            owner.RemoveAll(g => g.ExpiresAt <= now);
            var expires = now + OwnerLifetime;
            int index = owner.FindIndex(g => g.Thread == thread && SameHome(g.Home, home));
            if (index >= 0) owner[index] = owner[index] with { ExpiresAt = expires };
            else if (owner.Count >= MaximumOwner) return null;
            else owner.Add(new(thread, home, expires));
            Save();
            return expires;
        }
    }

    public int Revoke(Guid thread, string home, DateTimeOffset now)
    {
        lock (gate)
        {
            if (!available) return 0;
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
            if (removed > 0 && !Save())
            {
                // A8: fail closed. The previous file still holds the revoked grant, so remove it if possible (a restart then
                // grants nothing) and stop granting in this process either way.
                revocationUnsaved = true;
                try { if (path is not null) File.Delete(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
            return removed;
        }
    }

    public void PruneExited(IReadOnlyCollection<CodexEngine> live, IReadOnlySet<uint> unreadable)
    {
        lock (gate)
        {
            if (!available || revocationUnsaved) return;
            bool Alive(uint pid, ulong created) => unreadable.Contains(pid) || live.Any(e => e.Pid == pid && e.CreationFileTime == created);
            int before = automatic.Count + tombstones.Count;
            automatic.RemoveAll(g => !Alive(g.Pid, g.Created));
            tombstones.RemoveAll(t => !Alive(t.Pid, t.Created));
            if (automatic.Count + tombstones.Count != before) Save();
        }
    }

    public CodexWakeGrantsView View(DateTimeOffset now)
    {
        lock (gate) return new(automatic.ToArray(), owner.Where(g => g.ExpiresAt > now).ToArray(), tombstones.ToArray(), available && !revocationUnsaved);
    }

    // One writer (the gate), write-to-temp then replace. A write that fails leaves the in-memory state and the previous file;
    // the next change writes the whole state again.
    private bool Save()
    {
        if (path is null) return true;
        var document = new GrantDocument
        {
            Schema = SchemaVersion,
            Automatic = automatic.Select(g => new GrantRow { Thread = g.Thread, Home = g.Home, Pid = g.Pid, Created = g.Created, At = g.At }).ToList(),
            Owner = owner.Select(g => new GrantRow { Thread = g.Thread, Home = g.Home, ExpiresAt = g.ExpiresAt }).ToList(),
            Tombstones = tombstones.Select(g => new GrantRow { Thread = g.Thread, Home = g.Home, Pid = g.Pid, Created = g.Created, At = g.At }).ToList(),
        };
        string temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(document, Json));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("AgentBroker: the Codex wake grants could not be saved.");
            return false;
        }
    }

    private static bool Valid(GrantDocument document) =>
        document.Automatic is { Count: <= MaximumAutomatic } && document.Owner is { Count: <= MaximumOwner } &&
        // Past MaximumTombstones only by revoking grants that already exist (A8), so the file can hold at most both bounds.
        document.Tombstones is { Count: <= MaximumTombstones + MaximumAutomatic } &&
        document.Automatic.All(g => g.Thread != Guid.Empty && ValidHome(g.Home) && g.Pid > 0 && g.Created > 0) &&
        document.Owner.All(g => g.Thread != Guid.Empty && ValidHome(g.Home)) &&
        document.Tombstones.All(g => g.Thread != Guid.Empty && ValidHome(g.Home) && g.Pid > 0 && g.Created > 0);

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
        public List<GrantRow>? Automatic { get; set; }
        public List<GrantRow>? Owner { get; set; }
        public List<GrantRow>? Tombstones { get; set; }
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
