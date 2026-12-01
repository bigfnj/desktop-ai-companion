using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentBroker.CodexDesktopAdapter;

// Lane 1109-q (AgentBroker 1.10.9, Codex queue wake, DESIGN 1.4): the writer locks are now the ADDRESS of a Codex chat, not
// a report beside one. A row exists for a thread whose <home>\thread-writer-locks\<thread>.lock has exactly one holder in
// exactly one configured home, and that holder is a recognised engine (CodexEngineBinding.ClassifyHolding). Read-only, as the
// report-only source was: lock NAMES are listed, no lock file is opened, a stale one is never deleted, and a reparse point on
// the path is reported, never followed. No conversation content, title, rollout or state database is read.

/// <summary>One listing of every configured home's lock names. Homes[0] is the default home, the rest the configured
/// additional homes, each canonical (see <see cref="WindowsCodexLockSource.CanonicalHome"/>) or, when the folder is absent,
/// its normalized path (an absent home is never occupied). Failure is a pass-level code, or null.</summary>
public sealed record CodexLockListing(IReadOnlyList<Guid> Threads, IReadOnlyList<string> Homes, string? Failure, int Truncated = 0)
{
    public bool IsPartialPage { get; init; }
}

/// <summary>One fresh query of some threads in every configured home. A thread absent from Holdings was not reached before
/// the token ended. LiveEngines is the engine selection the holders were matched against, or null when it was not read or
/// failed (then nothing may be concluded about which engines exited).</summary>
public sealed record CodexLockQuery(IReadOnlyDictionary<Guid, CodexLockHolding> Holdings, IReadOnlyList<string> Homes,
    IReadOnlyList<CodexEngine>? LiveEngines, string? Failure = null, IReadOnlySet<uint>? Unreadable = null,
    IReadOnlySet<int>? UnverifiedHomes = null);
// UnverifiedHomes (round 2, R4): indexes of configured homes whose canonical path could not be read; Homes then holds their
// lexical spelling only so indexes line up. Such a home is never part of a grant, a target or a row's wake.
// Unreadable: codex.exe processes that looked like engines but could not be read. Their grants and tombstones are kept: an
// unreadable process proves no exit (amendment A8).

/// <summary>The queue-wake adapter's lock seam. Production is <see cref="WindowsCodexLockSource"/>; checks use synthetic
/// listings and holders. Never throws for a lock: a failure is a holding reason or a pass-level Failure code.</summary>
public interface ICodexLockSource
{
    CodexLockListing List(CancellationToken token);
    CodexLockQuery Query(IReadOnlyList<Guid> threads, CancellationToken token);
}

public static class CodexLockNames
{
    public const int MaximumThreads = 256;

    internal static bool TryParse(string? name, out Guid thread)
    {
        thread = default;
        return name is { Length: 41 } && name.EndsWith(".lock", StringComparison.Ordinal) &&
            Guid.TryParseExact(name.AsSpan(0, 36), "D", out thread) && thread != Guid.Empty &&
            name.AsSpan(0, 36).SequenceEqual(thread.ToString("D"));
    }

    /// <summary>Pure: the thread IDs named by lock files. Only "&lt;canonical lowercase D GUID&gt;.lock" counts; anything
    /// else (another case, braces, no extension, a non-empty GUID in another format, the empty GUID) is ignored. Distinct,
    /// in the order seen, cut at <paramref name="bound"/>; Truncated says how many were left out.</summary>
    public static (IReadOnlyList<Guid> Threads, int Truncated) Parse(IEnumerable<string> fileNames, int bound = MaximumThreads)
    {
        var result = new List<Guid>();
        var seen = new HashSet<Guid>();
        int truncated = 0;
        foreach (string name in fileNames)
        {
            if (!TryParse(name, out var thread) || !seen.Add(thread)) continue;
            if (result.Count >= bound) { truncated++; continue; }
            result.Add(thread);
        }
        return (result, truncated);
    }
}

/// <summary>Production lock source: the default home and the configured additional homes, one Restart Manager query per
/// thread and home (WindowsCodexEngineBindingSource.Query), and one engine selection per query call.</summary>
public sealed class WindowsCodexLockSource : ICodexLockSource, IDisposable
{
    private readonly string[] additionalHomes;
    private readonly string? defaultHome;
    private readonly object listingGate = new();
    private string[] cursorDirectories = [];
    private IEnumerator<string>? cursor;
    private bool disposed;
    public WindowsCodexLockSource(IReadOnlyList<string>? additionalHomes = null)
        => this.additionalHomes = CodexHomePaths.NormalizeAdditional(additionalHomes ?? []);

    internal WindowsCodexLockSource(string defaultHome, IReadOnlyList<string> additionalHomes) : this(additionalHomes)
        => this.defaultHome = defaultHome;

    private string[]? ConfiguredHomes() => ConfiguredHomes(out _);

    private string[]? ConfiguredHomes(out HashSet<int> unverified)
    {
        unverified = [];
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(profile)) return null;
        var configured = new[] { defaultHome ?? Path.Combine(profile, ".codex") }.Concat(additionalHomes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var result = new string[configured.Length];
        for (int index = 0; index < configured.Length; index++)
        {
            string? canonical = CanonicalHome(configured[index]);
            if (canonical is null) unverified.Add(index);
            result[index] = canonical ?? Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured[index]));
        }
        return result;
    }

    public CodexLockListing List(CancellationToken token)
    {
        lock (listingGate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return ListPage(token);
        }
    }

    private CodexLockListing ListPage(CancellationToken token)
    {
        var homes = ConfiguredHomes();
        if (homes is null) return new([], [], "codex_lock_directory_unavailable");
        var directories = new List<string>();
        foreach (string home in homes)
        {
            string directory = Path.Combine(home, "thread-writer-locks");
            switch (CodexEngineBinding.CheckPath(directory, File.GetAttributes))
            {
                case WriterLockState.Missing: continue; // A missing folder is an empty home.
                case WriterLockState.Queried: directories.Add(directory); break;
                default: ResetCursor(); return new([], homes, "codex_lock_directory_unavailable");
            }
        }
        if (!cursorDirectories.SequenceEqual(directories, StringComparer.OrdinalIgnoreCase)) ResetCursor();
        var threads = new HashSet<Guid>();
        bool continuation = cursor is not null;
        try
        {
            if (token.IsCancellationRequested)
            {
                ResetCursor();
                return new([], homes, null) { IsPartialPage = true };
            }
            if (cursor is null)
            {
                cursorDirectories = directories.ToArray();
                cursor = cursorDirectories.SelectMany(directory => Directory.EnumerateFiles(directory, "*.lock",
                    SearchOption.TopDirectoryOnly)).GetEnumerator();
                if (!cursor.MoveNext()) ResetCursor();
            }
            // Keep one name of lookahead. Exactly 256 names can still be a complete census.
            for (int raw = 0; cursor is not null && raw < CodexLockNames.MaximumThreads * 4 &&
                threads.Count < CodexLockNames.MaximumThreads && !token.IsCancellationRequested; raw++)
            {
                if (CodexLockNames.TryParse(Path.GetFileName(cursor.Current), out var thread)) threads.Add(thread);
                if (!cursor.MoveNext()) ResetCursor();
            }
            bool partial = continuation || cursor is not null || token.IsCancellationRequested;
            if (token.IsCancellationRequested) ResetCursor();
            return new(threads.ToArray(), homes, null) { IsPartialPage = partial };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ResetCursor();
            return new([], homes, "codex_lock_directory_unavailable");
        }
    }

    private void ResetCursor()
    {
        cursor?.Dispose();
        cursor = null;
        cursorDirectories = [];
    }

    public void Dispose()
    {
        lock (listingGate) { disposed = true; ResetCursor(); }
    }

    public CodexLockQuery Query(IReadOnlyList<Guid> threads, CancellationToken token)
    {
        var homes = ConfiguredHomes(out var unverified);
        var holdings = new Dictionary<Guid, CodexLockHolding>();
        if (homes is null) return new(holdings, [], null, "codex_lock_query_failed");
        CodexEngineSet? engines = null;
        bool snapshotFailed = false;
        foreach (var thread in threads.Distinct())
        {
            if (token.IsCancellationRequested) break;
            var observations = new List<WriterLockObservation>();
            foreach (string home in homes)
            {
                if (token.IsCancellationRequested) break;
                observations.Add(WindowsCodexEngineBindingSource.Query(CodexEngineBinding.LockPath(home, thread)));
            }
            if (observations.Count != homes.Length) break; // An incomplete home scan cannot assert a unique holder.
            if (engines is null && !snapshotFailed)
            {
                try { engines = WindowsClientProcesses.ReadCodexEngines(); }
                catch (Exception error) when (error is DesktopAdapterException or Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
                { snapshotFailed = true; }
            }
            holdings[thread] = snapshotFailed || engines is null
                ? new(thread, -1, null, null, "query_failed")
                : CodexEngineBinding.ClassifyHolding(thread, observations, engines);
        }
        if (engines is null && !snapshotFailed && threads.Count == 0)
        {
            // An empty query still reports the live engines, so grants of engines that exited can be pruned.
            try { engines = WindowsClientProcesses.ReadCodexEngines(); }
            catch (Exception error) when (error is DesktopAdapterException or Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
            { snapshotFailed = true; }
        }
        return new(holdings, homes, snapshotFailed || engines is null || engines.Incomplete ? null : engines.Engines,
            snapshotFailed ? "codex_engine_snapshot_failed" : null, engines?.Unreadable, unverified);
    }

    /// <summary>The home's canonical path (DESIGN 1.5.3): null unless no component of it is a reparse point (the CheckPath
    /// rule) and the directory opened without following one; then the final path read from that handle, without the
    /// \\?\ prefix. Two spellings of one folder give one string; a junction never becomes a home.</summary>
    public static string? CanonicalHome(string home)
    {
        if (!OperatingSystem.IsWindows()) return null;
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        if (CodexEngineBinding.CheckPath(full, File.GetAttributes) != WriterLockState.Queried) return null;
        using var handle = Native.CreateFileW(full, Native.FileReadAttributes, Native.ShareAll, IntPtr.Zero, Native.OpenExisting,
            Native.BackupSemantics | Native.OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var final = new StringBuilder(1024);
        uint length = Native.GetFinalPathNameByHandleW(handle, final, (uint)final.Capacity, 0);
        if (length == 0 || length >= final.Capacity) return null;
        string path = final.ToString();
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return null;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        return Path.TrimEndingDirectorySeparator(path);
    }

    private static class Native
    {
        internal const uint FileReadAttributes = 0x80;
        internal const uint ShareAll = 0x7;
        internal const uint OpenExisting = 3;
        internal const uint BackupSemantics = 0x02000000;
        internal const uint OpenReparsePoint = 0x00200000;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint count, uint flags);
    }
}
