using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using AgentBroker.ClaudeAdapter;
using AgentBroker.Core;
using Microsoft.AspNetCore.Http;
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
            // The enrollment wiring's factory (Check's peer, the sender's peer and stdin origin) is the other permitting open;
            // what it admits is confined by the decisions checked below on inert evidence.
            bool wired;
            try { using var peer = EnrollmentProcesses.Windows.Open(4242); wired = peer.Elevated; }
            catch (Win32Exception) { wired = false; }
            check(wired,
                "R3_ENROLLMENT_WIRING_OPENS_ELEVATED (WindowsCodexEnrollmentEvidence.cs): the production enrollment wiring observes an elevated caller instead of failing the open");
        }
        finally { KernelProcessImage.OperationsOverride.Value = null; }
        EnrollmentAndSender(check);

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
        LimitedComparisonFailsClosed(check);
        await WorkerImageAcquiredAtConstruction(check);
    }

    // Integration 1201-ab1114 (Codex B's review of d0fbb78d): the production factory takes the worker image reference when it
    // constructs the evidence, as 1.10.13 did. Checked in a fresh child process, because checks earlier in this one may
    // already have read the process-wide lazy reference. The child runs under dotnet, so the reference it takes is null (the
    // process is not AgentBroker.Worker.exe); what is checked is when it was taken, not what it holds.
    private static async Task WorkerImageAcquiredAtConstruction(Action<bool, string> check)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        info.ArgumentList.Add(typeof(ElevatedCodexWakeChecks).Assembly.Location);
        info.ArgumentList.Add("--worker-image-construction-child");
        using var child = Process.Start(info) ?? throw new IOException("Worker image construction child not started.");
        Task<string> output = child.StandardOutput.ReadToEndAsync();
        Task<string> error = child.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try { await child.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException) { child.Kill(true); await child.WaitForExitAsync(); }
        string observed = (await output).Trim();
        await error;
        check(child.ExitCode == 0 && observed == "WORKER_IMAGE_CONSTRUCTION before=False after=True",
            "WORKER_IMAGE_ACQUIRED_AT_CONSTRUCTION (WindowsCodexEnrollmentEvidence.cs): in a fresh process the production evidence factory takes the worker image reference as it constructs the evidence");
    }

    // The child half (Program.cs, --worker-image-construction-child).
    internal static int WorkerImageConstructionChild()
    {
        bool before = WindowsCodexEnrollmentEvidence.WorkerImageAcquired;
        _ = CodexQueueWiring.EnrollmentEvidence();
        bool after = WindowsCodexEnrollmentEvidence.WorkerImageAcquired;
        Console.WriteLine("WORKER_IMAGE_CONSTRUCTION before=" + before + " after=" + after);
        return 0;
    }

    // R2 (Codex A's review): the limited comparison refuses wherever the running image's identity cannot be established.
    private static void LimitedComparisonFailsClosed(Action<bool, string> check)
    {
        using var file = File.OpenHandle(Environment.ProcessPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var process = new SafeProcessHandle(new IntPtr(99), ownsHandle: false);
        var facts = new CodexImageFile.ImageFacts(4096, 0x1234, 0x8664);
        int Denied(SafeProcessHandle _, int __, IntPtr ___, int ____, out int returned) { returned = 0; return unchecked((int)0xC0000022); }
        int Answered(SafeProcessHandle _, int __, IntPtr buffer, int ____, out int returned)
        {
            Marshal.WriteInt16(buffer, 0x30, unchecked((short)facts.Machine));
            Marshal.WriteInt32(buffer, 0x38, (int)facts.FileSize);
            Marshal.WriteInt32(buffer, 0x3C, (int)facts.CheckSum);
            returned = 64; return 0;
        }
        check(CodexImageFile.CompareLimited(process, file, 500, Denied, _ => new CodexImageFile.ImageFacts(1, 1, 1), _ => 100) == "image_section_unavailable" &&
            CodexImageFile.CompareLimited(process, file, 500, null, _ => facts, _ => 100) == "image_section_unavailable",
            "LIMITED_COMPARE_SECTION_UNAVAILABLE_REFUSED (CodexImageFile.cs): a running image whose class 37 cannot be read is refused");
        check(CodexImageFile.CompareLimited(process, file, 500, Answered, _ => facts, _ => 100) == "ok" &&
            CodexImageFile.CompareLimited(process, file, 500, Answered, _ => facts, _ => 0) == "image_changed_after_start",
            "LIMITED_COMPARE_UNREADABLE_WRITE_TIME_REFUSED (CodexImageFile.cs): a held file whose write time cannot be read is refused");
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

    // The full enrollment and sender-identification boundary, production decisions on inert evidence: a bridge (6100) whose
    // parent and observed stdin origin is the engine (6200) that holds the thread's writer lock.
    private const int BridgePid = 6100, HolderPid = 6200, OtherEnginePid = 6300;
    private const ulong HolderStart = 100, BridgeStart = 200;

    private static void EnrollmentAndSender(Action<bool, string> check)
    {
        using var workerFile = File.OpenHandle(Environment.ProcessPath!, FileMode.Open, FileAccess.Read, FileShare.Read);
        var brokerId = Guid.NewGuid();
        var thread = Guid.NewGuid();
        var target = new CodexQueueTarget(thread, @"C:\Synthetic\home", new CodexEngine(HolderPid, HolderStart, CodexEngineHost.Code),
            @"C:\Synthetic\ext\codex.exe");
        var address = new SessionAddress(brokerId, "codex:" + thread.ToString("D"), Guid.NewGuid());
        Ops World(bool bridgeElevated, bool holderElevated)
        {
            var ops = new Ops();
            ops.Known[BridgePid] = (@"C:\Synthetic\AgentBroker.Worker.exe", BridgeStart);
            ops.Known[HolderPid] = (@"C:\Synthetic\ext\codex.exe", HolderStart);
            if (bridgeElevated) ops.ElevatedPids.Add(BridgePid);
            if (holderElevated) ops.ElevatedPids.Add(HolderPid);
            return ops;
        }
        EnrollmentProcesses Os(Ops ops, int owner) => new((_, _) => owner, pid => new KernelProcessImage(pid, ops, allowElevated: true),
            pid => pid == BridgePid ? HolderPid : 0, (_, _) => "ok", () => workerFile);
        DefaultHttpContext Request(int? originPid, CodexCallIdentity? identity)
        {
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Loopback; context.Connection.RemotePort = 50000;
            context.Connection.LocalIpAddress = IPAddress.Loopback; context.Connection.LocalPort = 50001;
            context.Items["agentbroker.identity"] = brokerId;
            if (originPid is int origin) context.Request.Headers[CodexStdinOrigin.HeaderName] = new CodexStdinOrigin(origin, HolderStart).HeaderValue;
            if (identity is not null) context.Items[CodexQueueAdapter.CallIdentityKey] = identity;
            return context;
        }
        var verified = new CodexCallIdentity(thread, CodexEnrollmentRoute.StdioBridge, "ok", "home", target, address);
        var unverified = new CodexCallIdentity(thread, CodexEnrollmentRoute.None, "stdin_origin_unverified", "home", null, null);
        var elevated = World(bridgeElevated: true, holderElevated: true);

        // Enrollment (Check): an elevated caller is admitted only through the holder's route and engine verification.
        int engineChecks = 0;
        var enrolled = WindowsCodexEnrollmentEvidence.Check(Request(HolderPid, null), brokerId, thread, target, default,
            Os(elevated, BridgePid), _ => { engineChecks++; return "ok"; });
        check(OperatingSystem.IsWindows() && enrolled is { Route: CodexEnrollmentRoute.StdioBridge, Reason: "ok" } && engineChecks == 1,
            "R5C_ENROLLMENT_ELEVATED_HOLDER_ROUTE (WindowsCodexEnrollmentEvidence.cs): the elevated bridge of the holder engine enrolls through the holder route and engine verification");
        var stranger = WindowsCodexEnrollmentEvidence.Check(Request(OtherEnginePid, null), brokerId, thread, target, default,
            Os(elevated, BridgePid), _ => { engineChecks++; return "ok"; });
        check(stranger.Route == CodexEnrollmentRoute.None && engineChecks == 1,
            "R3_ENROLLMENT_ELEVATED_OTHER_ORIGIN_REFUSED (WindowsCodexEnrollmentEvidence.cs): an elevated bridge whose stdin origin is not the holder is refused before engine verification");

        // Sender identification: unelevated callers are unchanged; an elevated one is wake-capable only with this request's
        // own verified call identity, otherwise mailbox-only.
        check(WindowsCodexEnrollmentEvidence.IdentifyLocalSender(Request(HolderPid, null), Os(World(false, false), BridgePid)) == SenderPrincipal.StdioOrigin,
            "SENDER_UNELEVATED_UNCHANGED (WindowsCodexEnrollmentEvidence.cs): an unelevated bridge with observed stdin is a verified sender as before");
        check(WindowsCodexEnrollmentEvidence.IdentifyLocalSender(Request(HolderPid, null), Os(elevated, BridgePid)) == SenderPrincipal.Unverified,
            "R5C_SENDER_ELEVATED_UNBOUND_MAILBOX_ONLY (WindowsCodexEnrollmentEvidence.cs): an elevated bridge without a verified call identity stays mailbox-only");
        check(WindowsCodexEnrollmentEvidence.IdentifyLocalSender(Request(HolderPid, unverified), Os(elevated, BridgePid)) == SenderPrincipal.Unverified,
            "R5C_SENDER_UNVERIFIED_IDENTITY_MAILBOX_ONLY (WindowsCodexEnrollmentEvidence.cs): a call identity that failed verification gives an elevated sender nothing");
        check(WindowsCodexEnrollmentEvidence.IdentifyLocalSender(Request(HolderPid, null), Os(World(false, true), BridgePid)) == SenderPrincipal.Unverified,
            "R5C_SENDER_ELEVATED_ORIGIN_UNBOUND_MAILBOX_ONLY (WindowsCodexEnrollmentEvidence.cs): an unelevated bridge under an elevated origin stays mailbox-only without a verified identity");
        // Integration 1201-ab1114: a direct caller must also be a verified client image (56f647cf). Both direct checks
        // accept the image, so the elevation rule alone decides and a mutant that drops it reaches a wake-capable principal.
        check(WindowsCodexEnrollmentEvidence.IdentifyLocalSender(Request(null, null), Os(elevated, HolderPid), _ => true) == SenderPrincipal.Unverified,
            "R3_SENDER_ELEVATED_DIRECT_UNBOUND (WindowsCodexEnrollmentEvidence.cs): an elevated direct caller without a verified identity stays mailbox-only");
        var direct = new CodexCallIdentity(thread, CodexEnrollmentRoute.DirectHttp, "ok", "home", target, address);
        check(WindowsCodexEnrollmentEvidence.IdentifyLocalSender(Request(null, direct), Os(elevated, HolderPid), _ => true) == SenderPrincipal.Unverified,
            "R5C_SENDER_ELEVATED_DIRECT_ROUTE_MAILBOX_ONLY (WindowsCodexEnrollmentEvidence.cs): an elevated engine calling directly stays mailbox-only even with a verified direct-route identity");
        check(WindowsCodexEnrollmentEvidence.IdentifyLocalSender(Request(HolderPid, verified), Os(elevated, BridgePid)) == SenderPrincipal.StdioOrigin,
            "R5C_SENDER_ELEVATED_HOLDER_BOUND (WindowsCodexEnrollmentEvidence.cs): an elevated bridge on a request whose call identity was verified is a verified sender");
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
        internal readonly Dictionary<int, (string Image, ulong Start)> Known = [];
        public SafeProcessHandle Open(int processId, uint access) => new(new IntPtr(processId), ownsHandle: false);
        private static int Pid(SafeProcessHandle handle) => (int)handle.DangerousGetHandle();
        public bool QueryImagePath(SafeProcessHandle handle, uint flags, StringBuilder path, ref uint length)
        {
            string image = Known.TryGetValue(Pid(handle), out var known) ? known.Image
                : Pid(handle) == ParentPid ? @"C:\Synthetic\VS Code\Code.exe" : EngineImage;
            path.Clear().Append(image); length = (uint)image.Length; return true;
        }
        internal static string EngineImage = "";
        public ulong StartFileTime(SafeProcessHandle handle) => Known.TryGetValue(Pid(handle), out var known) ? known.Start
            : Pid(handle) == ParentPid ? ParentStart : EngineStart;
        public uint ExitCode(SafeProcessHandle handle) => 259;
        public bool IsCurrentUser(SafeProcessHandle handle) => true;
        public bool IsElevated(SafeProcessHandle handle)
        {
            if (UnknownPids.Contains(Pid(handle))) throw new Win32Exception(5);
            return ElevatedPids.Contains(Pid(handle));
        }
    }
}
