using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using AgentBroker.ClaudeAdapter;
using AgentBroker.CodexDesktopAdapter;
using AgentBroker.Worker.Adapters;
using Microsoft.Win32.SafeHandles;

// Lane elevwake (owner decision 2026-12-01): a same-user ELEVATED VS Code Codex engine is a wake target. Synthetic: no
// elevated process, no codex.exe, no Codex profile. Each check names the file its killing mutant changes.
internal static class ElevatedCodexWakeChecks
{
    private const uint EnginePid = 4100, ParentPid = 4200;
    private const ulong EngineStart = 133_000_000_000_000_500, ParentStart = 133_000_000_000_000_100;

    internal static async Task RunAsync(Action<bool, string> check)
    {
        Console.WriteLine("WITNESS: ELEVATED_CODEX_WAKE_EXECUTED");
        using var scratch = OwnedScratch.Create("elevated-codex-wake");
        string home = Directory.CreateDirectory(Path.Combine(scratch.Root, "home")).FullName;
        string cwd = Path.Combine(scratch.Root, "cwd");
        string enginePath = Path.Combine(scratch.Root, "ext", "codex.exe");
        var target = new CodexQueueTarget(Guid.NewGuid(), home, new CodexEngine(EnginePid, EngineStart, CodexEngineHost.Code), enginePath);
        Ops.EngineImage = enginePath;

        // R1/R2: an elevated engine whose full query is denied (error 5) takes the limited comparison and is admitted.
        var elevated = new Fake(engineElevated: true, parentElevated: false);
        using (var image = CodexEngineImage.Open(target, (_, _) => true, elevated.Processes, out string reason))
            check(image is not null && reason == "ok" && elevated.LimitedCompares == 1 && elevated.FullCompares == 0 &&
                elevated.Accesses.SequenceEqual([0x0400u, 0x1000u]),
                "ELEVATED_ENGINE_LIMITED_PATH (CodexEngineImage.cs): 0x0400 denied with 0x1000 working takes the limited comparison and admits the elevated engine");
        var gate = new WindowsCodexQueueImageGate(cwd, (CodexQueueTarget t, out string r) =>
            CodexEngineImage.Open(t, (_, _) => true, new Fake(engineElevated: true, parentElevated: false).Processes, out r), () => false);
        var lease = await gate.AcquireAsync(target, default);
        check(lease is { Image: not null, Reason: "ok" },
            "ELEVATED_ENGINE_ELIGIBLE (CodexEngineImage.cs): the wake gate leases an elevated engine's image, so its row is wake-eligible");
        lease.Image?.Dispose();

        var both = new Fake(engineElevated: true, parentElevated: true);
        using (var image = CodexEngineImage.Open(target, (_, _) => true, both.Processes, out string reason))
            check(image is not null && reason == "ok",
                "ELEVATED_PARENT_ELIGIBLE (CodexEngineImage.cs): an elevated Code.exe parent of an elevated engine is admitted too");

        // Kept: an unelevated engine still uses class 44; a denied full query is a real open failure unless the engine is
        // positively elevated, and any other error stays one.
        var plain = new Fake(engineElevated: false, parentElevated: false) { FullError = 0 };
        using (var image = CodexEngineImage.Open(target, (_, _) => true, plain.Processes, out string reason))
            check(image is not null && reason == "ok" && plain.FullCompares == 1 && plain.LimitedCompares == 0,
                "UNELEVATED_ENGINE_KEEPS_CLASS44 (CodexEngineImage.cs): an engine that grants the full query is compared by class 44 only");
        var deniedPlain = new Fake(engineElevated: false, parentElevated: false);
        using (var image = CodexEngineImage.Open(target, (_, _) => true, deniedPlain.Processes, out string reason))
            check(image is null && reason == "image_process_open_failed" && deniedPlain.LimitedCompares == 0,
                "FULL_DENIED_UNELEVATED_STAYS_OPEN_FAILED (CodexEngineImage.cs): a denied full query of an unelevated engine is still a process open failure");
        var otherError = new Fake(engineElevated: true, parentElevated: false) { FullError = 87 };
        using (var image = CodexEngineImage.Open(target, (_, _) => true, otherError.Processes, out string reason))
            check(image is null && reason == "image_process_open_failed" && otherError.LimitedCompares == 0,
                "FULL_OTHER_ERROR_STAYS_OPEN_FAILED (CodexEngineImage.cs): only access denied, not any failure, takes the limited path");
        var unsigned = new Fake(engineElevated: true, parentElevated: false);
        using (var image = CodexEngineImage.Open(target, (_, _) => false, unsigned.Processes, out string reason))
            check(image is null && reason == "image_unverified" && unsigned.LimitedCompares == 1,
                "ELEVATED_ENGINE_STILL_SIGNED (CodexEngineImage.cs): the limited path still requires the signature on the held file");
        var wrongStart = new Fake(engineElevated: true, parentElevated: false);
        using (var image = CodexEngineImage.Open(target with { Engine = target.Engine with { CreationFileTime = EngineStart + 1 } },
            (_, _) => true, wrongStart.Processes, out string reason))
            check(image is null && reason == "holder_mismatch" && wrongStart.LimitedCompares == 0,
                "ELEVATED_ENGINE_STILL_HOLDER (CodexEngineImage.cs): an elevated process that is not the lock holder's start time is refused");

        // R4: elevation that cannot be read has its own code and words, never "process open failed".
        // The engine is unelevated here, so only the unknown-elevation mapping of the production open is exercised.
        var unknownEngine = new Fake(engineElevated: false, parentElevated: false, productionOpen: true) { EngineUnknown = true };
        using (var image = CodexEngineImage.Open(target, (_, _) => true, unknownEngine.Processes, out string reason))
            check(image is null && reason == CodexEngineImage.EngineElevationUnknown &&
                CodexLaneVReasons.ImageFailureText(reason) == "administrator status unknown",
                "ENGINE_ELEVATION_UNKNOWN_NAMED (CodexEngineImage.cs): an engine whose elevation cannot be read is named as that");
        var unknownParent = new Fake(engineElevated: false, parentElevated: false, productionOpen: true) { ParentUnknown = true };
        using (var image = CodexEngineImage.Open(target, (_, _) => true, unknownParent.Processes, out string reason))
            check(image is null && reason == CodexEngineImage.ParentElevationUnknown &&
                CodexLaneVReasons.ImageFailureText(reason) == "VS Code administrator status unknown",
                "PARENT_ELEVATION_UNKNOWN_NAMED (CodexEngineImage.cs): a VS Code parent whose elevation cannot be read is named as that");
        check(new[] { "image_section_unavailable", "image_section_mismatch", "image_changed_after_start" }
                .All(code => CodexLaneVReasons.ImageFailureText(code) is { } text && text != "process open failed"),
            "LIMITED_REASONS_NAMED (CodexQueueAdapter.cs): each limited-comparison refusal has its own pane words");

        // R3: each production call site's own factory, driven with an elevated fake. Only the Codex engine open admits it.
        var elevatedOps = new Ops { ElevatedPids = { 4242 } };
        KernelProcessImage.OperationsOverride.Value = elevatedOps;
        try
        {
            check(Refused(() => new WindowsClaudeDiscoverySource().OpenProcess(4242)),
                "R3_CLAUDE_DISCOVERY_REFUSES_ELEVATED (ClaudeDiscoverySource.cs): Claude discovery still refuses an elevated process");
            check(Refused(() => new WindowsNativePeerConnectionFactory().OpenProcessForChecks(4242)),
                "R3_NATIVE_PEER_REFUSES_ELEVATED (WindowsNativePeerConnection.cs): the Claude native peer connection still refuses an elevated process");
            bool admitted;
            try { using var engine = CodexEngineImage.OpenProcess(4242, CodexEngineImage.EngineElevationUnknown); admitted = engine.Elevated; }
            catch (Exception error) when (error is IOException or Win32Exception) { admitted = false; }
            check(admitted,
                "R3_CODEX_ENGINE_OPEN_ADMITS_ELEVATED (CodexEngineImage.cs): the Codex engine and parent open admits an elevated process and says so");
        }
        finally { KernelProcessImage.OperationsOverride.Value = null; }
        check(!WindowsCodexEnrollmentEvidence.ElevatedSenderAllowed(false, true, false, null),
            "R3_ELEVATED_DIRECT_SENDER_UNVERIFIED (WindowsCodexEnrollmentEvidence.cs): an elevated direct HTTP caller stays an unverified sender");
        check(!WindowsCodexEnrollmentEvidence.ElevatedSenderAllowed(true, true, true, @"C:\Synthetic\claude.exe"),
            "R3_ELEVATED_NON_CODEX_BRIDGE_UNVERIFIED (WindowsCodexEnrollmentEvidence.cs): an elevated bridge under a non-Codex origin stays unverified");
        check(WindowsCodexEnrollmentEvidence.ElevatedSenderAllowed(true, true, true, @"C:\Synthetic\codex.exe") &&
            WindowsCodexEnrollmentEvidence.ElevatedSenderAllowed(false, false, false, null),
            "R5C_ELEVATED_CODEX_BRIDGE_SENDER (WindowsCodexEnrollmentEvidence.cs): the bridge of an elevated codex.exe is a verified sender; unelevated callers are unchanged");

        // R5 (c): the bridge comparison. An elevated bridge whose full query is denied takes the limited comparison; an
        // unelevated one whose full query is denied stays unverified.
        using var workerImage = File.OpenHandle(Environment.ProcessPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
        int limitedBridge = 0;
        (SafeProcessHandle?, int) DenyFull(uint access, uint pid) => access == 0x0400 ? (null, 5) : (new SafeProcessHandle(new IntPtr(77), false), 0);
        string elevatedBridge = WindowsCodexEnrollmentEvidence.CheckBridge(5000, @"C:\Synthetic\AgentBroker.Worker.exe", 9, true, workerImage,
            DenyFull, _ => 9, (_, _) => "class44", (_, _, _, _) => { limitedBridge++; return "ok"; });
        check(elevatedBridge == "ok" && limitedBridge == 1,
            "R5C_ELEVATED_BRIDGE_LIMITED (WindowsCodexEnrollmentEvidence.cs): an elevated bridge denied the full query is compared by the limited check");
        string plainBridge = WindowsCodexEnrollmentEvidence.CheckBridge(5000, @"C:\Synthetic\AgentBroker.Worker.exe", 9, false, workerImage,
            DenyFull, _ => 9, (_, _) => "class44", (_, _, _, _) => { limitedBridge++; return "ok"; });
        check(plainBridge == "bridge_unverified" && limitedBridge == 1,
            "R5C_UNELEVATED_BRIDGE_DENIED_UNVERIFIED (WindowsCodexEnrollmentEvidence.cs): an unelevated bridge denied the full query stays unverified");

        LiveLimitedComparison(check);
    }

    // The real class 37 query and file reads, on this test process and its own program file.
    private static void LiveLimitedComparison(Action<bool, string> check)
    {
        string own = Environment.ProcessPath!;
        var (process, error) = CodexImageFile.TryOpenProcess(CodexImageFile.ProcessQueryLimited, (uint)Environment.ProcessId);
        using var limited = process ?? throw new Win32Exception(error);
        ulong started = CodexImageFile.Created(limited);
        using var held = CodexImageFile.OpenImage(own, FileShare.Read);
        string same = CodexImageFile.CompareLimited(limited, held, started);
        check(same == "ok",
            "LIMITED_COMPARE_LIVE_MATCH (CodexImageFile.cs): the running image and its own held file agree on size, checksum, machine and write time");
        // Not a sibling apphost: every .NET apphost has the same size and checksum, so it would not be a different image.
        string other = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        string differs = "no_fixture";
        if (File.Exists(other) && new FileInfo(other).Length != new FileInfo(own).Length)
            using (var otherFile = File.OpenHandle(other, FileMode.Open, FileAccess.Read, FileShare.Read))
                differs = CodexImageFile.CompareLimited(limited, otherFile, started);
        check(differs == "image_section_mismatch",
            "LIMITED_COMPARE_LIVE_MISMATCH (CodexImageFile.cs): a different program file is refused as a section mismatch");
        ulong written = CodexImageFile.LastWriteTime(held);
        check(written != 0 && CodexImageFile.CompareLimited(limited, held, written - 1) == "image_changed_after_start",
            "LIMITED_COMPARE_WRITE_TIME (CodexImageFile.cs): a file written after the process started is refused");
        check(WindowsCodexEnrollmentEvidence.CompareBridgeLimited(limited, held, own, started) == "ok" &&
            WindowsCodexEnrollmentEvidence.CompareBridgeLimited(limited, held, Path.Combine(Path.GetTempPath(), "AgentBroker.Worker.exe"), started) == "bridge_outdated",
            "R5C_BRIDGE_LIMITED_PATH (WindowsCodexEnrollmentEvidence.cs): a limited bridge check needs the held worker file's own path");
    }

    private static bool Refused(Func<object> open)
    {
        try { (open() as IDisposable)?.Dispose(); return false; }
        catch (Win32Exception error) when (error.NativeErrorCode == 5) { return true; }
    }

    private sealed class Fake
    {
        internal int LimitedCompares, FullCompares;
        internal int FullError = 5;
        internal bool EngineUnknown, ParentUnknown;
        internal readonly List<uint> Accesses = [];
        private readonly Ops ops;
        internal CodexEngineProcesses Processes { get; }

        // productionOpen: the engine and parent go through CodexEngineImage.OpenProcess itself (its unknown-elevation
        // mapping is what R4 checks); otherwise an allow-elevated open of the fake, so a mutant of the production open fails
        // only R3_CODEX_ENGINE_OPEN_ADMITS_ELEVATED.
        internal Fake(bool engineElevated, bool parentElevated, bool productionOpen = false)
        {
            ops = new Ops();
            if (engineElevated) ops.ElevatedPids.Add((int)EnginePid);
            if (parentElevated) ops.ElevatedPids.Add((int)ParentPid);
            Processes = new CodexEngineProcesses(
                (pid, unknown) =>
                {
                    if (pid == EnginePid && EngineUnknown || pid == ParentPid && ParentUnknown) ops.UnknownPids.Add(pid);
                    if (!productionOpen) return new KernelProcessImage(pid, ops, allowElevated: true);
                    KernelProcessImage.OperationsOverride.Value = ops;
                    try { return CodexEngineImage.OpenProcess(pid, unknown); }
                    finally { KernelProcessImage.OperationsOverride.Value = null; }
                },
                pid => pid == EnginePid ? (int)ParentPid : 0,
                (access, pid) =>
                {
                    Accesses.Add(access);
                    return access == 0x0400 && FullError != 0 ? (null, FullError) : (new SafeProcessHandle(new IntPtr(88), false), 0);
                },
                _ => EngineStart,
                _ => File.OpenHandle(Environment.ProcessPath!, FileMode.Open, FileAccess.Read, FileShare.Read),
                (_, _) => { FullCompares++; return "ok"; },
                (_, _, created) => { LimitedCompares++; return created == EngineStart ? "ok" : "image_changed_after_start"; });
        }
    }

    // Per-process fake kernel answers. Engine and parent differ by handle value, which is the process ID.
    private sealed class Ops : IKernelProcessOperations
    {
        internal readonly HashSet<int> ElevatedPids = [], UnknownPids = [];
        public SafeProcessHandle Open(int processId, uint access) => new(new IntPtr(processId), ownsHandle: false);
        private static int Pid(SafeProcessHandle handle) => (int)handle.DangerousGetHandle();
        public bool QueryImagePath(SafeProcessHandle handle, uint flags, StringBuilder path, ref uint length)
        {
            string image = Pid(handle) == ParentPid ? @"C:\Synthetic\VS Code\Code.exe" : EngineImage;
            path.Clear().Append(image); length = (uint)image.Length; return true;
        }
        internal static string EngineImage = "";
        public ulong StartFileTime(SafeProcessHandle handle) => Pid(handle) == ParentPid ? ParentStart : EngineStart;
        public uint ExitCode(SafeProcessHandle handle) => 259;
        public bool IsCurrentUser(SafeProcessHandle handle) => true;
        public bool IsElevated(SafeProcessHandle handle)
        {
            if (UnknownPids.Contains(Pid(handle))) throw new Win32Exception(5);
            return ElevatedPids.Contains(Pid(handle));
        }
    }
}
