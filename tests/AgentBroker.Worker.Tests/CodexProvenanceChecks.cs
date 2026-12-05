using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentBroker.CodexDesktopAdapter;
using AgentBroker.Worker;
using AgentBroker.Worker.Adapters;
using Microsoft.Extensions.Primitives;
using Microsoft.Win32.SafeHandles;

internal static class CodexProvenanceChecks
{
    // Kept independent of production so a changed notice cannot turn its own test green.
    private const string ExpectedNotice = "AgentBroker queued this notice automatically. Check this conversation's AgentBroker inbox for pending mail. Handle new messages under the owner's existing instructions and permissions. If the inbox is empty, finish this turn.";
    private static readonly Guid Slow = Guid.Parse("19ca2dba-fd37-4e23-90e5-e50ad2f6cf51");
    private static readonly Guid Flood = Guid.Parse("683f0d00-d769-4e3a-9f0c-ddd6ca9ba013");
    private static readonly Guid Nonzero = Guid.Parse("a4436184-b77e-4e8a-86d4-4c1907d25dac");

    internal static async Task<int> FixtureAsync(string[] args)
    {
        if (args is ["--codex-provenance-stdin"]) { Console.WriteLine(CodexStdinOrigin.Observe()?.HeaderValue); return 0; }
        string? home = Environment.GetEnvironmentVariable("CODEX_HOME");
        // Admit only this harness's invocation-owned synthetic root. A malformed fixture run
        // never opens a broker, vendor executable, state database or real conversation directory.
        if (home is null || !IsFixtureHome(home)) return 65;
        if (args is not ["queue", "--thread", var id, "--message", var notice] || !Guid.TryParseExact(id, "D", out var thread))
            return 64;
        // Cancellation may stop this process as soon as "ran" exists. Publish only a complete PID.
        string ready = Path.Combine(home, "ran"), writing = ready + "." + Environment.ProcessId;
        File.WriteAllText(writing, Environment.ProcessId.ToString());
        File.Move(writing, ready, overwrite: true);
        if (thread == Slow) { await Task.Delay(TimeSpan.FromMinutes(1)); return 98; }
        if (thread == Flood) { await Console.Error.WriteAsync(new string('e', 65536)); await Console.Out.WriteAsync(new string('o', 65536)); return 0; }
        if (thread == Nonzero) return 37;
        string[] marker = File.ReadAllLines(Path.Combine(home, "event"));
        using var named = EventWaitHandle.OpenExisting(marker[1]);
        bool inherited = CompareObjectHandles((IntPtr)long.Parse(marker[0]), named.SafeWaitHandle.DangerousGetHandle());
        Console.Write(JsonSerializer.Serialize(new { id, notice, home, cwd = Environment.CurrentDirectory,
            stdin = Console.OpenStandardInput().ReadByte(), inherited,
            sqlite = Environment.GetEnvironmentVariable("CODEX_SQLITE_HOME"), endpoint = Environment.GetEnvironmentVariable("CODEX_EXEC_SERVER_URL") }));
        return 0;
    }

    private static bool IsFixtureHome(string home)
    {
        // The queue child receives CODEX_HOME and TEMP, but never inherits the test-only key manifest.
        // A supervised child's TEMP belongs to its own run. Other invocations' directories stay out of scope.
        string shared = OwnedScratch.SharedRoot;
        string temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        string? run = Path.GetDirectoryName(Path.GetDirectoryName(temp));
        string expected = shared;
        if (run is not null && string.Equals(Path.GetDirectoryName(run), shared, StringComparison.OrdinalIgnoreCase) &&
            HasFixtureId(Path.GetFileName(run), "run-") &&
            string.Equals(temp, Path.Combine(run, "process", "temp"), StringComparison.OrdinalIgnoreCase))
            expected = run;
        if (!string.Equals(Path.GetDirectoryName(home), expected, StringComparison.OrdinalIgnoreCase) ||
            !HasFixtureId(Path.GetFileName(home), "codex-provenance-")) return false;

        try
        {
            return IsPlain(shared, FileAttributes.Directory) && (expected == shared || IsPlain(expected, FileAttributes.Directory)) &&
                IsPlain(home, FileAttributes.Directory) && IsPlain(Path.Combine(home, "fixture"), 0);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }

        static bool HasFixtureId(string name, string prefix) =>
            name.StartsWith(prefix, StringComparison.Ordinal) && name.Length == prefix.Length + 32 &&
            Guid.TryParseExact(name.AsSpan(prefix.Length), "N", out var id) && id != Guid.Empty;

        static bool IsPlain(string path, FileAttributes kind) =>
            (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == kind;
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        await CheckTransportAsync(check);
        CheckPublisherCache(check);
        bool elevated = AgentBroker.ClaudeAdapter.KernelProcessImage.IsCurrentProcessElevated();
        bool admitted = false;
        try
        {
            using var selfImage = new AgentBroker.ClaudeAdapter.KernelProcessImage(Environment.ProcessId);
            admitted = selfImage.IsCurrentUser;
        }
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 5) { }
        check(elevated != admitted,
            "CODEX_WAKE_WORKER_TOKEN: the current worker token agrees with the existing kernel elevation admission check");
        using var scratch = OwnedScratch.Create("codex-provenance");
        string home = scratch.Root, cwd = Directory.CreateDirectory(Path.Combine(home, "cwd")).FullName;
        string exe = Path.Combine(AppContext.BaseDirectory, "AgentBroker.Worker.Tests.exe");
        File.WriteAllText(Path.Combine(home, "fixture"), "");
        string eventName = @"Local\CodexQueueWitness-" + Guid.NewGuid().ToString("N");
        using var witness = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);
        if (!SetHandleInformation(witness.SafeWaitHandle, 1, 1)) throw new InvalidOperationException("Cannot mark fixture handle inheritable");
        File.WriteAllLines(Path.Combine(home, "event"), [witness.SafeWaitHandle.DangerousGetHandle().ToInt64().ToString(), eventName]);
        using var image = CodexImageFile.OpenImage(exe, FileShare.Read);
        check(CodexStdinOrigin.Observe(image.DangerousGetHandle()) is null,
            "CODEX_WAKE_FILE_STDIN: an ordinary file cannot report a pipe creator");
        using var self = Process.GetCurrentProcess();
        using var liveProcess = CodexImageFile.OpenProcess((uint)self.Id);
        using var liveImage = CodexImageFile.OpenImage(Environment.ProcessPath!, FileShare.Read | FileShare.Delete);
        string copyPath = Path.Combine(home, "identical.exe");
        File.Copy(Environment.ProcessPath!, copyPath);
        using (var copy = CodexImageFile.OpenImage(copyPath, FileShare.Read))
        {
            check(CodexImageFile.Compare(liveProcess, liveImage) == "ok", "CODEX_WAKE_IMAGE_BOUND_LAUNCHES: the running process matches its held image");
            check(CodexImageFile.Compare(liveProcess, copy) == "image_mismatch_or_gone", "CODEX_WAKE_IMAGE_COPY_REFUSES: a byte-identical copy does not match the running process");
        }
        check(CodexImageFile.Compare(liveProcess, liveImage, null) == "image_comparison_unavailable" &&
            CodexImageFile.Reason(unchecked((int)0xc0000022)) == "image_comparison_denied" &&
            CodexImageFile.Reason(unchecked((int)0xc0000003)) == "image_comparison_unsupported",
            "CODEX_WAKE_CLASS44_UNAVAILABLE: access and unsupported class results both refuse identity");
        await CodexWakeImageReasonChecks.RunAsync(check, home, liveProcess, liveImage);
        using (var refused = CodexEngineImage.OpenCandidate(Environment.ProcessPath!, liveProcess, (_, _) => false, out var reason))
            check(refused is null && reason == "image_unverified", "CODEX_WAKE_REFUSES_UNSIGNED: a rejected publisher verdict refuses the held candidate");
        check(!VsCodeCompatibilityProfile.IsQueueEngineLocation(exe) && !VsCodeCompatibilityProfile.VerifyHeldQueueImage(exe, image),
            "CODEX_WAKE_REFUSES_NON_EXTENSION_PATH: the fixture outside the extension layout cannot acquire real approval");
        await CodexStdioTransportChecks.RunAsync(check);

        var threadId = Guid.NewGuid();
        string? oldHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        string? oldDb = Environment.GetEnvironmentVariable("CODEX_SQLITE_HOME");
        string? oldServer = Environment.GetEnvironmentVariable("CODEX_EXEC_SERVER_URL");
        CodexQueueRun result;
        try
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(home, "wrong-home"));
            Environment.SetEnvironmentVariable("CODEX_SQLITE_HOME", "fixture-other-db");
            Environment.SetEnvironmentVariable("CODEX_EXEC_SERVER_URL", "fixture-other-server");
            string alias = Path.Combine(home, "fixture-bin");
            HandoffClientChecks.CreateJunction(alias, Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
            try
            {
                // Class 44 requires an executable file handle. File.OpenHandle(FileAccess.Read)
                // suffices for final-path inspection but does not grant FILE_EXECUTE.
                const uint readExecute = 0x80000000 | 0x20 | 0x100000;
                using var fromAlias = CreateFileW(Path.Combine(alias, Path.GetFileName(exe)), readExecute,
                    FileShare.Read, IntPtr.Zero, 3, 0, IntPtr.Zero);
                string? final = null;
                try { final = CodexImageFile.FinalPath(fromAlias); } catch (IOException) { }
                check(string.Equals(final, exe, StringComparison.OrdinalIgnoreCase),
                    "CODEX_WAKE_LAUNCH_FINAL_PATH: a held fixture opened through a directory junction resolves to its canonical image");
                result = await CodexNoticeProcess.RunAsync(fromAlias, threadId, home, cwd, TimeSpan.FromSeconds(10), default);
            }
            finally { Directory.Delete(alias); }
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", oldHome);
            Environment.SetEnvironmentVariable("CODEX_SQLITE_HOME", oldDb);
            Environment.SetEnvironmentVariable("CODEX_EXEC_SERVER_URL", oldServer);
        }
        Console.WriteLine($"Queue fixture state={result.State} exit={result.ExitCode} reason={result.Reason}");
        check(result.State == CodexQueueRunState.Exited && result.ExitCode == 0 && !result.OutputTruncated,
            "CODEX_WAKE_ARGV_EXACT: the fixture accepts exactly the fixed invocation and exits normally");
        using var doc = JsonDocument.Parse(result.StandardOutput);
        var value = doc.RootElement;
        check(value.GetProperty("id").GetString() == threadId.ToString("D") && value.GetProperty("notice").GetString() == ExpectedNotice,
            "CODEX_WAKE_NOTICE_FIXED: the fixture receives the exact notice and canonical target");
        check(value.GetProperty("home").GetString() == home && value.GetProperty("cwd").GetString() == cwd &&
            value.GetProperty("sqlite").ValueKind == JsonValueKind.Null && value.GetProperty("endpoint").ValueKind == JsonValueKind.Null,
            "CODEX_WAKE_ENV_HOME_EXPLICIT: selected home and cwd reach the child without inherited redirections");
        check(!value.GetProperty("inherited").GetBoolean() && value.GetProperty("stdin").GetInt32() == -1,
            "CODEX_WAKE_INHERIT_LIST: an unrelated inheritable event is absent and stdin has reached EOF");

        string ran = Path.Combine(home, "ran");
        File.Delete(ran);
        using var differentImage = CodexImageFile.OpenImage(copyPath, FileShare.Read);
        var mismatch = await CodexNoticeProcess.RunAsync(image, threadId, home, cwd, TimeSpan.FromSeconds(10),
            default, (process, _) => CodexImageFile.Compare(process, differentImage));
        check(mismatch.State == CodexQueueRunState.NotStarted && mismatch.Reason == "child_image_mismatch" && !File.Exists(ran),
            "CODEX_WAKE_SUSPENDED_CHILD_MISMATCH: the mismatched suspended fixture never reaches its entry point");
        check(CodexNoticeProcess.SuspendedOutcome(258, "child_image_mismatch").State == CodexQueueRunState.Indeterminate &&
            CodexNoticeProcess.SuspendedOutcome(uint.MaxValue, "child_image_mismatch").State == CodexQueueRunState.Indeterminate,
            "CODEX_WAKE_TERMINATION_UNCONFIRMED: failure or timeout while waiting for termination is indeterminate");
        using (var allowExit = new ManualResetEventSlim())
        {
            var confirming = CodexNoticeProcess.ConfirmSuspendedAbortAsync("child_image_mismatch",
                () => allowExit.Wait(TimeSpan.FromSeconds(2)) ? 0u : 258u);
            bool returnedBeforeExit = !confirming.IsCompleted;
            allowExit.Set();
            check(returnedBeforeExit && (await confirming).State == CodexQueueRunState.NotStarted,
                "CODEX_WAKE_REFUSAL_RELEASES_STORE: a suspended-child refusal returns its task before waiting for confirmed exit");
        }
        var cancelled = await Run(threadId, stop: new CancellationToken(true));
        check(cancelled.State == CodexQueueRunState.NotStarted && !File.Exists(ran),
            "CODEX_WAKE_PRECANCEL: a cancelled attempt never enters the fixture");
        var nonzero = await Run(Nonzero);
        check(nonzero.State == CodexQueueRunState.Exited && nonzero.ExitCode == 37,
            "CODEX_WAKE_POSTSTART_NONZERO: the actual fixture exit code reaches policy");
        var flood = await Run(Flood);
        check(flood.State == CodexQueueRunState.Exited && flood.ExitCode == 0 && flood.OutputTruncated &&
            flood.StandardOutput.Length == 4096 && flood.StandardOutput.All(c => c == 'o'),
            "CODEX_WAKE_OUTPUT_BOUND: both full pipes drain and retained stdout stops at 4096 bytes");
        File.Delete(ran);
        // Observe the exact child during the real image comparison. Its managed entry point
        // may not get CPU time before this short deadline. The next run proves managed entry.
        using (var deadlineChild = new ObservedChild())
        {
            var slow = await CodexNoticeProcess.RunAsync(image, Slow, home, cwd, TimeSpan.FromSeconds(3), default,
                deadlineChild.CompareAndObserve);
            check(deadlineChild.Seen, "CODEX_WAKE_DEADLINE_CHILD: the verified deadline fixture was observed before resume");
            check(slow.State == CodexQueueRunState.TimedOut, "CODEX_WAKE_DEADLINE_STATE: the natural execution deadline returns TimedOut");
            check(deadlineChild.HasExited, "CODEX_WAKE_DEADLINE_REAPED: the observed deadline fixture has exited when the run returns");
        }
        File.Delete(ran);
        using var cancelledChild = new ObservedChild();
        using var afterStart = new CancellationTokenSource();
        var running = CodexNoticeProcess.RunAsync(image, Slow, home, cwd, TimeSpan.FromSeconds(18), afterStart.Token,
            cancelledChild.CompareAndObserve);
        bool entered;
        try
        {
            entered = SpinWait.SpinUntil(() => File.Exists(ran), 5000) &&
                uint.TryParse(File.ReadAllText(ran), out uint markerPid) && cancelledChild.Seen && markerPid == cancelledChild.ProcessId;
        }
        catch (IOException) { entered = false; }
        afterStart.Cancel();
        bool responded = await Task.WhenAny(running, Task.Delay(TimeSpan.FromSeconds(4))) == running;
        var stopped = await running;
        check(entered, "CODEX_WAKE_CANCEL_ENTERED: the observed fixture published its own PID before cancellation");
        check(responded, "CODEX_WAKE_CANCEL_RESPONSE: cancellation completes before the longer execution deadline");
        check(stopped.State == CodexQueueRunState.TimedOut, "CODEX_WAKE_CANCEL_STATE: cancelling the running fixture returns TimedOut");
        check(cancelledChild.HasExited, "CODEX_WAKE_CANCEL_REAPED: the observed cancelled fixture has exited when the run returns");
        await CheckAttemptDirectoriesAsync(check, exe, home);
        await CheckLeaseAsync(check, exe, home, cwd);

        Task<CodexQueueRun> Run(Guid id, TimeSpan? timeout = null, CancellationToken stop = default) =>
            CodexNoticeProcess.RunAsync(image, id, home, cwd, timeout ?? TimeSpan.FromSeconds(10), stop);
    }

    private sealed class PublisherClock : TimeProvider
    {
        internal long Seconds { get; set; }
        public override long TimestampFrequency => 1;
        public override long GetTimestamp() => Seconds;
    }

    private static void CheckPublisherCache(Action<bool, string> check)
    {
        var clock = new PublisherClock();
        var cache = new CodexEnrollmentPublisherCache(clock);
        var key = new CodexEnrollmentPublisherCache.Key(47, 22, "fixture-image", 1, 2, 3);
        int calls = 0;
        bool Verified() { calls++; return true; }
        bool Denied() { calls++; return false; }
        bool first = cache.Verify(key, Verified), second = cache.Verify(key, Denied);
        check(first && second && calls == 1, "CODEX_WAKE_PUBLISHER_CACHE: repeated identical verified file and engine reuse the publisher verdict");
        bool misses = new[] { key with { Created = 23 }, key with { FileHigh = 4 }, key with { Volume = 5 },
            key with { Path = "other-image" }, key with { Pid = 54 } }.All(k => !cache.Verify(k, Denied));
        clock.Seconds = 3600;
        check(misses && !cache.Verify(key, Denied) && cache.Verify(key, Verified),
            "CODEX_WAKE_PUBLISHER_CACHE_SCOPE: changed identity, expiry and an earlier refusal each require a new check");
        var slowKey = key with { Pid = 801 };
        long started = clock.Seconds;
        bool delayed = cache.Verify(slowKey, () => { clock.Seconds += 2; return true; });
        clock.Seconds = started + 3600;
        check(delayed && !cache.Verify(slowKey, Denied),
            "CODEX_WAKE_PUBLISHER_CACHE_START: time spent verifying counts toward the one-hour positive lease");
    }

    private static async Task CheckLeaseAsync(Action<bool, string> check, string exe, string home, string cwd)
    {
        SafeFileHandle? observed = null;
        bool? workerElevated = true;
        var gate = new WindowsCodexQueueImageGate(cwd, (CodexQueueTarget target, out string reason) =>
        {
            reason = "ok";
            return observed = CodexImageFile.OpenImage(exe, FileShare.Read);
        }, () => workerElevated ?? throw new System.ComponentModel.Win32Exception(5));
        var target = new CodexQueueTarget(Nonzero, home, new CodexEngine(42, 43, CodexEngineHost.Code), exe);
        var refused = await gate.AcquireAsync(target, default);
        using (refused.Image)
            check(refused.Image is null && refused.Reason == "worker_elevated" && observed is null,
                "CODEX_WAKE_WORKER_PRIVILEGE: a worker without an eligible token refuses before opening an engine");
        workerElevated = null;
        var unknown = await gate.AcquireAsync(target, default);
        using (unknown.Image)
            check(unknown.Image is null && unknown.Reason == "worker_elevation_unknown" && observed is null,
                "CODEX_WAKE_WORKER_ELEVATION_UNKNOWN: an unreadable worker token refuses with its own reason before opening an engine");
        workerElevated = false;
        using var first = (await gate.AcquireAsync(target, default)).Image;
        bool held = observed is { IsClosed: false };
        var run = first is null ? null : await first.RunNoticeAsync(TimeSpan.FromSeconds(8), default);
        check(held && run is { State: CodexQueueRunState.Exited, ExitCode: 37 } && observed is { IsClosed: true },
            "CODEX_WAKE_LEASE_NOT_CACHED: the per-attempt handle remains held during launch and closes on exit");
        using var second = (await gate.AcquireAsync(target, default)).Image;
        var again = first is null ? null : await first.RunNoticeAsync(TimeSpan.FromSeconds(8), default);
        second?.Dispose();
        var disposed = second is null ? null : await second.RunNoticeAsync(TimeSpan.FromSeconds(8), default);
        check(again is { State: CodexQueueRunState.NotStarted, Reason: "lease_spent" } &&
            disposed is { State: CodexQueueRunState.NotStarted, Reason: "lease_spent" } && observed is { IsClosed: true },
            "CODEX_WAKE_VERIFY_LAUNCH_GAP_REFUSES: a spent or disposed per-attempt lease refuses a new start");

        // The fixture retains the same lease for teardown even if the late-disposal check fails.
        using var lateLease = (await gate.AcquireAsync(target, default)).Image;
        bool heldAfterVerification = lateLease is not null && observed is { IsClosed: false };
        var completion = new TaskCompletionSource<CodexImageCheck>(TaskCreationOptions.RunContinuationsAsynchronously);
        var expired = await WindowsCodexQueueImageGate.AwaitVerificationAsync(completion.Task, TimeSpan.Zero, default);
        completion.SetResult(new(lateLease, "ok"));
        check(heldAfterVerification && expired is { Image: null, Reason: "image_check_timeout" } && SpinWait.SpinUntil(() => observed is { IsClosed: true }, 4000),
            "CODEX_WAKE_EXPIRED_PREFLIGHT: a successful lease arriving after the preflight deadline is disposed");

        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        SafeFileHandle? late = null;
        var slowGate = new WindowsCodexQueueImageGate(cwd, (CodexQueueTarget _, out string reason) =>
        {
            reason = "ok"; started.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) return null;
            return late = CodexImageFile.OpenImage(exe, FileShare.Read);
        }, () => false);
        var pending = slowGate.AcquireAsync(target, cancel.Token);
        try
        {
            if (!started.Wait(TimeSpan.FromSeconds(4))) throw new InvalidOperationException("fixture_preflight_unavailable");
            cancel.Cancel();
            var aborted = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(2));
            release.Set();
            check(aborted is { Image: null, Reason: "image_check_cancelled" } && SpinWait.SpinUntil(() => Volatile.Read(ref late) is { IsClosed: true }, 4000),
                "CODEX_WAKE_LATE_PREFLIGHT: cancellation returns before verification completes and its late file closes");
        }
        finally { release.Set(); }
    }

    private static async Task CheckAttemptDirectoriesAsync(Action<bool, string> check, string exe, string home)
    {
        string root = Directory.CreateDirectory(Path.Combine(home, "attempts")).FullName;
        string leftover = Path.Combine(root, "old-output");
        File.WriteAllText(leftover, "previous run");
        SafeFileHandle? Open(CodexQueueTarget _, out string reason)
        {
            reason = "ok";
            return CodexImageFile.OpenImage(exe, FileShare.Read);
        }
        var gate = new WindowsCodexQueueImageGate(root, Open, () => false);
        var target = new CodexQueueTarget(Guid.NewGuid(), home, new CodexEngine(42, 43, CodexEngineHost.Code), exe);
        var acquired = await gate.AcquireAsync(target, default);
        using var first = acquired.Image;
        string? firstPath = Directory.EnumerateDirectories(root).SingleOrDefault();
        check(first is not null && firstPath is not null && Guid.TryParseExact(Path.GetFileName(firstPath), "N", out _) &&
            !Directory.EnumerateFileSystemEntries(firstPath).Any() && File.ReadAllText(leftover) == "previous run",
            "CODEX_WAKE_FRESH_DIRECTORY: a leftover in the parent permits a new empty attempt directory");
        using var second = (await gate.AcquireAsync(target, default)).Image;
        string? secondPath = Directory.EnumerateDirectories(root).SingleOrDefault(path => path != firstPath);
        check(second is not null && secondPath is not null && !Directory.EnumerateFileSystemEntries(secondPath).Any(),
            "CODEX_WAKE_DISTINCT_DIRECTORIES: simultaneous leases hold distinct empty working directories");
        File.WriteAllText(Path.Combine(secondPath!, "keep"), "fixture");
        second!.Dispose();
        var run = await first!.RunNoticeAsync(TimeSpan.FromSeconds(8), default);
        string? actualCwd = null;
        if (run is { State: CodexQueueRunState.Exited, ExitCode: 0 })
        {
            using var result = JsonDocument.Parse(run.StandardOutput);
            actualCwd = result.RootElement.GetProperty("cwd").GetString();
        }
        check(actualCwd == firstPath && !Directory.Exists(firstPath) &&
            File.ReadAllText(Path.Combine(secondPath!, "keep")) == "fixture",
            "CODEX_WAKE_DIRECTORY_RELEASE: the child receives its own directory and cleanup preserves a nonempty sibling");
        string replacement = Directory.CreateDirectory(Path.Combine(root, "replacement")).FullName;
        CodexImageFile.FileId other;
        using (var hold = CodexImageFile.HoldDirectory(secondPath!, out _))
            if (!CodexImageFile.TryReadId(hold, out other)) throw new IOException("fixture_directory_id_unavailable");
        CodexImageFile.DeleteEmptyAttempt(replacement, other);
        check(Directory.Exists(replacement),
            "CODEX_WAKE_DIRECTORY_ID: cleanup preserves an empty directory with a different file identity");

        var missing = await gate.AcquireAsync(target with { CodexHome = Path.Combine(home, "absent-home") }, default);
        using (missing.Image)
            check(missing.Image is null && missing.Reason == "home_unverified",
                "CODEX_WAKE_HOME_REASON: an unavailable home has its own refusal reason");
        var blocked = new WindowsCodexQueueImageGate(leftover, Open, () => false);
        var wrongCwd = await blocked.AcquireAsync(target, default);
        using (wrongCwd.Image)
            check(wrongCwd.Image is null && wrongCwd.Reason == "working_directory_unverified",
                "CODEX_WAKE_CWD_REASON: an unavailable working directory has its own refusal reason");
        using var workers = new CountdownEvent(2);
        using var release = new ManualResetEventSlim();
        SafeFileHandle? SlowOpen(CodexQueueTarget _, out string reason)
        {
            reason = "test_verification_finished";
            workers.Signal();
            release.Wait(TimeSpan.FromSeconds(8));
            return null;
        }
        var busyGate = new WindowsCodexQueueImageGate(root, SlowOpen, () => false);
        var a = busyGate.AcquireAsync(target, default);
        var b = busyGate.AcquireAsync(target, default);
        try
        {
            if (!workers.Wait(TimeSpan.FromSeconds(4))) throw new IOException("fixture_verifiers_unavailable");
            var full = await busyGate.AcquireAsync(target, default);
            using (full.Image)
                check(full.Image is null && full.Reason == "image_check_busy",
                    "CODEX_WAKE_QUEUE_BUSY: two active verifications cause a transient busy reason");
        }
        finally { release.Set(); (await a).Image?.Dispose(); (await b).Image?.Dispose(); }
        using var saturated = new SemaphoreSlim(0, 2);
        check(WindowsCodexEnrollmentEvidence.VerifyEngine(target, default, saturated, new(TimeProvider.System)) == "image_check_busy",
            "CODEX_WAKE_ENROLLMENT_BUSY: saturated enrollment returns the same transient reason");
    }

    private static async Task CheckTransportAsync(Action<bool, string> check)
    {
        var holder = new CodexEngine(43, 120, CodexEngineHost.Code);
        var header = new CodexStdinOrigin(43, 120).HeaderValue;
        using var reference = CodexImageFile.OpenImage(Environment.ProcessPath!, FileShare.Read | FileShare.Delete);
        CodexEnrollmentCheck Route(int pid, ulong creation, StringValues h, string bridge = "ok", int parent = 43) =>
            WindowsCodexEnrollmentEvidence.CheckRoute(holder, pid, creation, h, reference, _ => bridge, () => parent);
        CodexEnrollmentCheck WithoutReference(int pid, ulong creation, StringValues h) =>
            WindowsCodexEnrollmentEvidence.CheckRoute(holder, pid, creation, h, null,
                _ => throw new InvalidOperationException("unexpected_bridge_check"), () => 43);
        check(Route(43, 120, StringValues.Empty).Route == CodexEnrollmentRoute.DirectHttp &&
            Route(87, 220, header).Route == CodexEnrollmentRoute.StdioBridge,
            "CODEX_WAKE_ENROLLMENT_ROUTES: direct holder and a verified holder-created bridge are distinguished");
        check(WithoutReference(87, 220, header).Reason == "worker_image_unverified" &&
            WithoutReference(43, 120, StringValues.Empty).Route == CodexEnrollmentRoute.DirectHttp &&
            Route(87, 220, header, "bridge_unverified").Reason == "bridge_unverified",
            "CODEX_WAKE_WORKER_IMAGE_REASON: an unavailable worker reference affects the bridge route only");
        check(Route(87, 220, "1/44/120").Reason == "stdin_origin_unverified" && Route(87, 220, "1/43/121").Reason == "stdin_origin_unverified",
            "CODEX_WAKE_PARENT_MATCH_CREATOR_DIFFERS: parent alone cannot establish stdin origin");
        check(Route(87, 220, header, "bridge_unverified").Route == CodexEnrollmentRoute.None &&
            Route(87, 220, header, parent: 44).Reason == "parent_mismatch",
            "CODEX_WAKE_ORIGIN_HEADER_FROM_OTHER_PEER: both bridge identity and direct parent are required");
        check(CodexStdinOrigin.Parse(new StringValues([header, header])) is null &&
            CodexStdinOrigin.Parse("1/043/120") is null && CodexStdinOrigin.Parse("v2/43/120") is null,
            "CODEX_WAKE_HEADER_FORMAT: duplicate, noncanonical and unknown header versions are refused");
        string executable = Path.Combine(AppContext.BaseDirectory, "AgentBroker.Worker.Tests.exe");
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
        start.ArgumentList.Add("--codex-provenance-stdin");
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start stdin witness");
        try
        {
            child.StandardInput.Close();
            string output = (await child.StandardOutput.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(8))).Trim();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            check(CodexStdinOrigin.Parse(output) == new CodexStdinOrigin(Environment.ProcessId, WindowsCallerProcessResolver.StartTime(Environment.ProcessId)),
                "CODEX_WAKE_STDIN_ORIGIN_REQUIRED: redirected fixture stdin identifies its creating process and start time");
        }
        finally { if (!child.HasExited) { child.Kill(); child.WaitForExit(2000); } }
        foreach (var address in new[] { IPAddress.Loopback, IPAddress.IPv6Loopback })
        {
            using var listener = new TcpListener(address, 0);
            listener.Start();
            var server = (IPEndPoint)listener.LocalEndpoint;
            using var client = new TcpClient(address.AddressFamily);
            await client.ConnectAsync(server);
            using var accepted = await listener.AcceptTcpClientAsync();
            var local = (IPEndPoint)client.Client.LocalEndPoint!;
            check(LoopbackConnectionOwner.Resolve(local, server) == Environment.ProcessId,
                "CODEX_WAKE_LOOPBACK_FAMILY: a live fixture has exact client and worker endpoints " + address.AddressFamily);
            var outgoing = new OwnedTcpConnection(local, server, 82, 5);
            var incoming = new OwnedTcpConnection(server, local, 85, 5);
            var other = new IPEndPoint(IPAddress.Parse(address.Equals(IPAddress.Loopback) ? "127.0.0.2" : "::2"), server.Port);
            check(LoopbackConnectionOwner.Match([outgoing, incoming], local, server, 85) == 82 &&
                LoopbackConnectionOwner.Match([outgoing with { Remote = other }, incoming], local, server, 85) is null &&
                LoopbackConnectionOwner.Match([outgoing, incoming, outgoing], local, server, 85) is null &&
                LoopbackConnectionOwner.Match([outgoing, incoming with { Pid = 84 }], local, server, 85) is null &&
                LoopbackConnectionOwner.Match([outgoing with { State = 3 }, incoming], local, server, 85) is null,
                "CODEX_WAKE_TCP_OWNER_EXACT: ambiguous, non-established and foreign reverse rows refuse " + address.AddressFamily);
        }
    }

    private sealed class ObservedChild : IDisposable
    {
        private SafeProcessHandle? handle;
        internal uint ProcessId { get; private set; }
        internal bool Seen => handle is { IsInvalid: false } && ProcessId != 0;
        internal bool HasExited => handle is { IsInvalid: false } child &&
            CodexNoticeNative.WaitForSingleObject(child, 0) == CodexNoticeNative.Signaled;

        internal string CompareAndObserve(SafeProcessHandle child, SafeFileHandle image)
        {
            string match = CodexImageFile.Compare(child, image);
            if (match == "ok")
            {
                // A wait-only duplicate keeps the kernel identity stable even after the runner
                // closes its own handle. The PID associates this object with the fixture's marker.
                const uint synchronize = 0x00100000;
                IntPtr currentProcess = new(-1);
                if (DuplicateHandle(currentProcess, child, currentProcess, out var copy, synchronize, false, 0))
                {
                    handle = copy;
                    ProcessId = GetProcessId(child);
                }
                else copy?.Dispose();
            }
            return match;
        }

        public void Dispose() => handle?.Dispose();
    }
    [DllImport("kernel32.dll")] private static extern uint GetProcessId(SafeProcessHandle process);
    [DllImport("kernel32.dll")] private static extern bool DuplicateHandle(IntPtr sourceProcess, SafeProcessHandle source,
        IntPtr targetProcess, out SafeProcessHandle target, uint access, bool inherit, uint options);
    [DllImport("kernelbase.dll")] private static extern bool CompareObjectHandles(IntPtr first, IntPtr second);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] private static extern bool SetHandleInformation(SafeWaitHandle handle, uint mask, uint flags);
}
