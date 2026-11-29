using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentBroker.CodexDesktopAdapter;

// REPORT ONLY (owner's decision 2026-10-30, N-agentbroker-code-owner-provenance-01). Which process holds a Codex thread's
// writer lock, %USERPROFILE%\.codex\thread-writer-locks\<threadId>.lock, and whether it is an engine the broker recognises.
// The 2026-10-29 read-only audit found nothing a view, the router or a discovery answer carries that ties a router client to
// a process; the engine's writer lock is the one identity that ties a thread to an engine. The owner chose to REPORT the
// binding (Status and receipts say bound or unbound) and not to ENFORCE it: nothing here refuses, defers or routes a
// delivery, and DesktopOwnerBinding.NativeSessionIncarnation and every address stay exactly as they were (changing the
// address strands queued messages, DesktopProtocol.cs). The ENFORCE design (exactly one matching holder required before
// and after thread-follower-start-turn, the incarnation derived from the holder) is recorded, not built. The view hop
// (which webview of a window answered) stays a vendor limit: see docs/DESIGN-REGISTER.md, feature/broker-163.

/// <summary>The kind of engine that can hold a thread's writer lock: a codex.exe whose parent is a running Code.exe (the
/// engines the VS Code profile check reads), or one whose parent is the Codex desktop package's ChatGPT.exe.</summary>
public enum CodexEngineHost { Code, Desktop }

/// <summary>A running engine, identified by process ID AND creation time, so a reused ID never matches.</summary>
public sealed record CodexEngine(uint Pid, ulong CreationFileTime, CodexEngineHost Host);

/// <summary>One process Restart Manager names as using a lock file, with its start time as Restart Manager reports it.</summary>
public sealed record WriterLockHolder(uint Pid, ulong StartFileTime);

public enum WriterLockState { Queried, Missing, Reparse, Failed }

/// <summary>What one read-only query of a thread's lock file found.</summary>
public sealed record WriterLockObservation(WriterLockState State, IReadOnlyList<WriterLockHolder> Holders)
{
    public static readonly WriterLockObservation Missing = new(WriterLockState.Missing, []);
    public static readonly WriterLockObservation Reparse = new(WriterLockState.Reparse, []);
    public static readonly WriterLockObservation Failed = new(WriterLockState.Failed, []);
}

/// <summary>Bound, and why: code_engine or desktop_engine when bound; otherwise the reason it is not. ObservedAt is when
/// this thread's own query ran, when the source knows it; the broker otherwise stamps the end of the observation.</summary>
public sealed record CodexEngineBindingVerdict(bool Bound, string Reason, DateTimeOffset? ObservedAt = null);

/// <summary>The engines running now, and the codex.exe processes that looked like engines but could not be read (one that
/// exited between the snapshot and the read, another user's, an elevated VS Code's). Only a lock held by one of those reads
/// query_failed; every other lock is classified as usual (review of 25a0c65, finding 4: one unreadable process used to
/// spoil every lock, the A-broker-03 shape).
/// Incomplete: the selection stopped at its bound, so an unmatched holder may be an engine it never reached and reads
/// query_failed, not foreign_holder.</summary>
public sealed record CodexEngineSet(IReadOnlyList<CodexEngine> Engines, IReadOnlySet<uint> Unreadable, bool Incomplete = false,
    IReadOnlyDictionary<uint, string>? Images = null);
// Images (lane 1109-q): each engine's OS-reported image path by process ID, kept BESIDE CodexEngine and never in it, so the
// public record's equality stays (Pid, CreationFileTime, Host) (amendment A1 of the 1.10.9 design).

/// <summary>Lane 1109-q (Codex queue wake): one thread's writer lock with the holder kept. Bound only when exactly one
/// configured home is occupied and its single holder is a recognised engine (the ClassifyHomes rule); HomeIndex is that
/// home's index in the list the observation was made over, HolderImage the engine's OS-reported image path (null when the
/// selection did not read one). Unbound rows carry the ClassifyHomes reason and no holder.</summary>
public sealed record CodexLockHolding(Guid ThreadId, int HomeIndex, CodexEngine? Holder, string? HolderImage, string Reason)
{
    public bool Bound => Holder is not null && HomeIndex >= 0;
}

/// <summary>The broker's source of engine-binding observations, one verdict per thread. Never throws: a failure is a
/// verdict (query_failed). Threads not reached before the token is cancelled are absent from the answer, so a slow
/// observation is cut short instead of running past its budget.</summary>
public interface ICodexEngineBindingSource
{
    IReadOnlyDictionary<Guid, CodexEngineBindingVerdict> Observe(IReadOnlyCollection<Guid> threadIds, CancellationToken token);
}

public static class CodexEngineBinding
{
    public const string CodeEngine = "code_engine";
    public const string DesktopEngine = "desktop_engine";

    /// <summary>Pure: the verdict for one lock observation against the engines running now. Bound only for exactly one holder
    /// whose process ID AND start time are a recognised engine's.</summary>
    public static CodexEngineBindingVerdict Classify(WriterLockObservation observation, IReadOnlyList<CodexEngine> engines,
        IReadOnlySet<uint>? unreadable = null, bool incomplete = false)
    {
        switch (observation.State)
        {
            case WriterLockState.Reparse: return new(false, "lock_path_reparse");
            case WriterLockState.Missing: return new(false, "lock_missing");
            case WriterLockState.Failed: return new(false, "query_failed");
        }
        if (observation.Holders.Count == 0) return new(false, "no_holder");
        if (observation.Holders.Count > 1) return new(false, "multiple_holders");
        var holder = observation.Holders[0];
        if (unreadable?.Contains(holder.Pid) == true) return new(false, "query_failed");
        var engine = engines.FirstOrDefault(candidate => candidate.Pid == holder.Pid);
        // A selection cut at its bound cannot say a holder is no engine: it may be one never reached.
        if (engine is null) return new(false, incomplete ? "query_failed" : "foreign_holder");
        if (engine.CreationFileTime != holder.StartFileTime) return new(false, "start_time_mismatch");
        return new(true, engine.Host == CodexEngineHost.Code ? CodeEngine : DesktopEngine);
    }

    /// <summary>The lock file's path under a default or explicitly configured Codex home. The worker does not infer
    /// what CODEX_HOME an engine was started with from its own environment.</summary>
    public static string LockPath(string codexHome, Guid threadId)
        => Path.Combine(codexHome, "thread-writer-locks", threadId.ToString("D") + ".lock");

    /// <summary>Several explicit homes can carry the same thread ID. Conflicting occupied homes never pick a winner.</summary>
    public static CodexEngineBindingVerdict ClassifyHomes(IReadOnlyList<WriterLockObservation> observations,
        IReadOnlyList<CodexEngine> engines, IReadOnlySet<uint>? unreadable = null, bool incomplete = false)
    {
        if (observations.Any(o => o.State == WriterLockState.Reparse)) return new(false, "lock_path_reparse");
        if (observations.Any(o => o.State == WriterLockState.Failed)) return new(false, "query_failed");
        var occupied = observations.Where(o => o.State == WriterLockState.Queried && o.Holders.Count > 0).ToArray();
        if (occupied.Length > 1) return new(false, "ambiguous_homes");
        var observation = occupied.SingleOrDefault() ?? observations.FirstOrDefault(o => o.State == WriterLockState.Queried)
            ?? WriterLockObservation.Missing;
        return Classify(observation, engines, unreadable, incomplete);
    }

    /// <summary>Lane 1109-q: ClassifyHomes, keeping which home and which engine. The verdict is exactly ClassifyHomes'; the
    /// holder is returned only on its bound branch, matched by process ID AND creation time.</summary>
    public static CodexLockHolding ClassifyHolding(Guid threadId, IReadOnlyList<WriterLockObservation> observations, CodexEngineSet engines)
    {
        var verdict = ClassifyHomes(observations, engines.Engines, engines.Unreadable, engines.Incomplete);
        if (!verdict.Bound) return new(threadId, -1, null, null, verdict.Reason);
        int home = -1;
        for (int index = 0; index < observations.Count; index++)
            if (observations[index] is { State: WriterLockState.Queried, Holders.Count: > 0 }) { home = index; break; }
        if (home < 0) return new(threadId, -1, null, null, "no_holder");
        var holder = observations[home].Holders[0];
        var engine = engines.Engines.FirstOrDefault(candidate => candidate.Pid == holder.Pid && candidate.CreationFileTime == holder.StartFileTime);
        if (engine is null) return new(threadId, -1, null, null, "start_time_mismatch");
        return new(threadId, home, engine, engines.Images?.GetValueOrDefault(engine.Pid), verdict.Reason);
    }

    /// <summary>The lock path's state before any query: Reparse if the file or any directory above it is a reparse point
    /// (reported, never followed), Missing if it does not exist, Failed if its attributes cannot be read, else Queried. Walked
    /// from the root down, so a missing lock under a junctioned directory reads lock_path_reparse, not lock_missing.</summary>
    public static WriterLockState CheckPath(string lockPath, Func<string, FileAttributes> attributes)
    {
        try
        {
            var components = new List<string>();
            for (string? path = Path.GetFullPath(lockPath); !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
            {
                components.Add(path);
                if (Path.GetPathRoot(path) == path) break;
            }
            components.Reverse();
            foreach (string path in components)
                if ((attributes(path) & FileAttributes.ReparsePoint) != 0) return WriterLockState.Reparse;
            return WriterLockState.Queried;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return WriterLockState.Missing; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return WriterLockState.Failed; }
    }
}

/// <summary>
/// The production source: one process snapshot per call (only when some lock has exactly one holder), one Restart Manager
/// session per thread and configured home (RmStartSession, RmRegisterResources, RmGetList, RmEndSession). Read-only: the lock file is never
/// opened, for write or otherwise, by this code, a stale lock file is never deleted, and a reparse point anywhere on the
/// path is reported instead of followed.
/// </summary>
public sealed class WindowsCodexEngineBindingSource : ICodexEngineBindingSource
{
    public static readonly WindowsCodexEngineBindingSource Instance = new();
    private readonly string[] additionalHomes;
    public WindowsCodexEngineBindingSource(IReadOnlyList<string>? additionalHomes = null)
        => this.additionalHomes = CodexHomePaths.NormalizeAdditional(additionalHomes ?? []);
    // A lock held by more processes than this is reported as multiple_holders without reading them all.
    private const int MaximumHolders = 16;

    public IReadOnlyDictionary<Guid, CodexEngineBindingVerdict> Observe(IReadOnlyCollection<Guid> threadIds, CancellationToken token)
    {
        var result = new Dictionary<Guid, CodexEngineBindingVerdict>();
        if (threadIds.Count == 0) return result;
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!OperatingSystem.IsWindows() || !Path.IsPathFullyQualified(profile))
        {
            foreach (var thread in threadIds) result[thread] = new(false, "query_failed");
            return result;
        }
        string[] homes = new[] { Path.Combine(profile, ".codex") }.Concat(additionalHomes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return ObserveAtHomes(threadIds, homes, Query, WindowsClientProcesses.ReadCodexEngines, () => DateTimeOffset.UtcNow, token);
    }

    internal static IReadOnlyDictionary<Guid, CodexEngineBindingVerdict> ObserveAtHomes(IReadOnlyCollection<Guid> threadIds,
        string[] homes, Func<string, WriterLockObservation> query, Func<CodexEngineSet> readEngines,
        Func<DateTimeOffset> now, CancellationToken token)
    {
        var result = new Dictionary<Guid, CodexEngineBindingVerdict>();
        CodexEngineSet? engines = null;
        bool snapshotFailed = false;
        foreach (var thread in threadIds.Distinct())
        {
            // Each query costs about 0.1 s; the caller's budget ends the pass, and what was not reached is simply absent.
            if (token.IsCancellationRequested) break;
            var observations = new List<WriterLockObservation>();
            foreach (string home in homes)
            {
                if (token.IsCancellationRequested) break;
                observations.Add(query(CodexEngineBinding.LockPath(home, thread)));
            }
            // An incomplete home scan cannot assert a unique owner. Keep the previous row observation until a full scan.
            if (observations.Count != homes.Length) break;
            // The engines are read once, and only when a holder needs matching. Only the process snapshot itself failing
            // spoils every lock; a single unreadable process is in Unreadable and affects only a lock it holds.
            if (observations.Any(o => o is { State: WriterLockState.Queried, Holders.Count: 1 }) && engines is null && !snapshotFailed)
            {
                try { engines = readEngines(); }
                catch (Exception error) when (error is DesktopAdapterException or Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
                { snapshotFailed = true; }
            }
            // Stamped per thread, when its own query ran (review of d9c2967, item 5): the observation can last its whole budget.
            var verdict = observations.Any(o => o is { State: WriterLockState.Queried, Holders.Count: 1 }) && snapshotFailed
                ? new(false, "query_failed") : CodexEngineBinding.ClassifyHomes(observations, engines?.Engines ?? [], engines?.Unreadable,
                    engines?.Incomplete == true);
            result[thread] = verdict with { ObservedAt = now() };
        }
        return result;
    }

    /// <summary>One read-only Restart Manager query of one lock file. Internal so the lane's live check can call it.</summary>
    internal static WriterLockObservation Query(string lockPath)
    {
        var state = CodexEngineBinding.CheckPath(lockPath, File.GetAttributes);
        if (state != WriterLockState.Queried) return new(state, []);
        var key = new StringBuilder(Native.SessionKeyLength + 1);
        if (Native.RmStartSession(out uint session, 0, key) != 0) return WriterLockObservation.Failed;
        try
        {
            if (Native.RmRegisterResources(session, 1, [lockPath], 0, null, 0, null) != 0) return WriterLockObservation.Failed;
            uint count = MaximumHolders;
            var holders = new Native.ProcessInfo[MaximumHolders];
            int status = Native.RmGetList(session, out uint needed, ref count, holders, out _);
            if (status == Native.ErrorMoreData)
                return new(WriterLockState.Queried, Enumerable.Repeat(new WriterLockHolder(0, 0), MaximumHolders + 1).ToArray());
            if (status != 0 || count > MaximumHolders) return WriterLockObservation.Failed;
            return new(WriterLockState.Queried, holders.Take((int)count)
                .Select(holder => new WriterLockHolder(holder.Process.ProcessId,
                    ((ulong)holder.Process.StartHigh << 32) | holder.Process.StartLow)).ToArray());
        }
        finally { Native.RmEndSession(session); }
    }

    private static class Native
    {
        internal const int SessionKeyLength = 32; // CCH_RM_SESSION_KEY: sizeof(GUID) * 2
        internal const int ErrorMoreData = 234;

        [StructLayout(LayoutKind.Sequential)]
        internal struct UniqueProcess
        {
            internal uint ProcessId;
            internal uint StartLow, StartHigh; // FILETIME ProcessStartTime
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        internal struct ProcessInfo
        {
            internal UniqueProcess Process;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string AppName;        // CCH_RM_MAX_APP_NAME + 1
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string ServiceShortName; // CCH_RM_MAX_SVC_NAME + 1
            internal int ApplicationType;
            internal uint AppStatus;
            internal uint TerminalSessionId;
            [MarshalAs(UnmanagedType.Bool)] internal bool Restartable;
        }

        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        internal static extern int RmStartSession(out uint session, int flags, StringBuilder sessionKey);
        [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
        internal static extern int RmRegisterResources(uint session, uint files, string[] fileNames, uint applications,
            UniqueProcess[]? processes, uint services, string[]? serviceNames);
        [DllImport("rstrtmgr.dll")]
        internal static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] ProcessInfo[]? holders, out uint rebootReasons);
        [DllImport("rstrtmgr.dll")]
        internal static extern int RmEndSession(uint session);
    }
}
