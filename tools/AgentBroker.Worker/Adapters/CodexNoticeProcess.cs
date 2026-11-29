using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentBroker.Worker.Adapters;

internal static class CodexNoticeProcess
{
    internal const string Notice = "AgentBroker queued this notice automatically. Check this conversation's AgentBroker inbox for pending mail. Handle new messages under the owner's existing instructions and permissions. If the inbox is empty, finish this turn.";
    private const int MaximumStdout = 4096;

    internal static async Task<CodexQueueRun> RunAsync(SafeFileHandle image, Guid threadId, string home,
        string cwd, TimeSpan timeout, CancellationToken stop,
        Func<SafeProcessHandle, SafeFileHandle, string>? compareChild = null)
    {
        if (stop.IsCancellationRequested || timeout <= TimeSpan.Zero) return NotStarted("cancelled_before_start");
        var elapsed = Stopwatch.StartNew();
        // The advertised timeout covers cleanup too. Leave up to two seconds inside it for the
        // job to close and the pipe readers to finish after a timed-out or cancelled run.
        TimeSpan reserve = TimeSpan.FromMilliseconds(Math.Min(2000, timeout.TotalMilliseconds / 4));
        TimeSpan limit = Min(timeout - reserve, TimeSpan.FromSeconds(12));
        SafeProcessHandle? child = null;
        bool resumed = false;
        try
        {
            string path = CodexImageFile.FinalPath(image);
            // Windows takes one mutable command line. The path comes from the held file, the
            // UUID is canonical, and the fixed notice contains neither a quote nor a backslash.
            var commandLine = new StringBuilder($"\"{path}\" queue --thread {threadId:D} --message \"{Notice}\"");
            using var job = CodexNoticeNative.NewJob();
            using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            using var error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            var startup = new CodexNoticeNative.ExtendedInfo
            {
                Startup = new()
                {
                    Size = Marshal.SizeOf<CodexNoticeNative.ExtendedInfo>(),
                    Flags = 0x100, // STARTF_USESTDHANDLES
                    StdIn = input.ClientSafePipeHandle.DangerousGetHandle(),
                    StdOut = output.ClientSafePipeHandle.DangerousGetHandle(),
                    StdErr = error.ClientSafePipeHandle.DangerousGetHandle()
                }
            };
            using var inherit = new CodexNoticeNative.StartupAttributes(startup.Startup.StdIn, startup.Startup.StdOut, startup.Startup.StdErr, job);
            startup.Attributes = inherit.List;
            IntPtr environment = Marshal.StringToHGlobalUni(EnvironmentBlock(home));
            CodexNoticeNative.ChildInfo info;
            try
            {
                if (stop.IsCancellationRequested || elapsed.Elapsed >= limit) return NotStarted("cancelled_before_start");
                if (!CodexNoticeNative.CreateProcessW(path, commandLine, 0, 0, true,
                    CodexNoticeNative.CreateSuspended | CodexNoticeNative.ExtendedStartup |
                    CodexNoticeNative.NoWindow | CodexNoticeNative.UnicodeEnvironment,
                    environment, cwd, ref startup, out info)) return NotStarted("process_create_failed");
            }
            finally { Marshal.FreeHGlobal(environment); }

            child = new SafeProcessHandle(info.Process, true);
            using var thread = new SafeWaitHandle(info.Thread, true);
            input.DisposeLocalCopyOfClientHandle(); input.Dispose();
            output.DisposeLocalCopyOfClientHandle(); error.DisposeLocalCopyOfClientHandle();
            string match = (compareChild ?? CodexImageFile.Compare)(child, image);
            if (match != "ok")
                return await AbortSuspendedAsync(child, match == "image_mismatch_or_gone" ? "child_image_mismatch" : "image_identity_unavailable", elapsed, timeout).ConfigureAwait(false);
            if (!CodexNoticeNative.IsProcessInJob(child, job, out bool member) || !member)
                return await AbortSuspendedAsync(child, "job_unavailable", elapsed, timeout).ConfigureAwait(false);
            if (stop.IsCancellationRequested || elapsed.Elapsed >= limit)
                return await AbortSuspendedAsync(child, "cancelled_before_start", elapsed, timeout).ConfigureAwait(false);
            uint previous = CodexNoticeNative.ResumeThread(thread);
            if (previous == uint.MaxValue) return await AbortSuspendedAsync(child, "resume_failed", elapsed, timeout).ConfigureAwait(false);
            resumed = true;
            // Another suspension count would make the actual execution uncertain. The process
            // belongs to our job, whose disposal still terminates it.
            if (previous != 1) return Indeterminate();
            return await Task.Run(() => ObserveAsync(child, job, output, error, elapsed, limit, timeout, stop)).ConfigureAwait(false);
        }
        catch (Exception ex) when (CodexImageFile.ObservationError(ex))
        {
            if (child is null) return NotStarted("process_prepare_failed");
            return resumed ? Indeterminate() : await AbortSuspendedAsync(child, "process_prepare_failed", elapsed, timeout).ConfigureAwait(false);
        }
        finally { child?.Dispose(); }
    }

    private static Task<CodexQueueRun> AbortSuspendedAsync(SafeProcessHandle child, string reason, Stopwatch elapsed, TimeSpan budget) =>
        ConfirmSuspendedAbortAsync(reason, () =>
        {
            _ = CodexNoticeNative.TerminateProcess(child, 1);
            return CodexNoticeNative.WaitForSingleObject(child,
                (uint)Min(budget - elapsed.Elapsed, TimeSpan.FromSeconds(2)).TotalMilliseconds);
        });

    internal static async Task<CodexQueueRun> ConfirmSuspendedAbortAsync(string reason, Func<uint> terminateAndWait)
    {
        // The creation decision is final. Give the global message-store gate back before waiting
        // for Windows to confirm exit. RunAsync retains the suspended child and job across this await.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        return SuspendedOutcome(terminateAndWait(), reason);
    }

    internal static CodexQueueRun SuspendedOutcome(uint wait, string reason) =>
        wait == CodexNoticeNative.Signaled ? NotStarted(reason) : Indeterminate();

    private static async Task<CodexQueueRun> ObserveAsync(SafeProcessHandle child, SafeFileHandle job, Stream output,
        Stream error, Stopwatch elapsed, TimeSpan limit, TimeSpan budget, CancellationToken stop)
    {
        var stdout = DrainAsync(output, MaximumStdout);
        var stderr = DrainAsync(error, 0);
        // The child handle outlives this borrowed wait handle and every bounded wait below.
        using var ready = new BorrowedWait(child);
        int wait = WaitHandle.WaitAny([ready, stop.WaitHandle], Min(limit - elapsed.Elapsed, limit));
        job.Dispose(); // Closes all descendants' copies of the pipe writers as well.
        bool exited = CodexNoticeNative.WaitForSingleObject(child,
            (uint)Min(budget - elapsed.Elapsed, TimeSpan.FromSeconds(2)).TotalMilliseconds) == CodexNoticeNative.Signaled;
        try { await Task.WhenAll(stdout, stderr).WaitAsync(Min(budget - elapsed.Elapsed, TimeSpan.FromSeconds(1))).ConfigureAwait(false); }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException) { return Indeterminate(); }
        if (!exited) return Indeterminate();
        if (wait != 0) return new(CodexQueueRunState.TimedOut, null, "", false, "queue_timeout");
        if (!CodexNoticeNative.GetExitCodeProcess(child, out int code)) return Indeterminate();
        var captured = await stdout.ConfigureAwait(false);
        string text;
        try { text = new UTF8Encoding(false, true).GetString(captured.Bytes); }
        catch (DecoderFallbackException) { return new(CodexQueueRunState.Exited, code, "", true, "stdout_invalid"); }
        return new(CodexQueueRunState.Exited, code, text, captured.Truncated, "exited");
    }

    private sealed class BorrowedWait : WaitHandle
    {
        internal BorrowedWait(SafeProcessHandle process) => SafeWaitHandle = new(process.DangerousGetHandle(), false);
    }

    private static async Task<(byte[] Bytes, bool Truncated)> DrainAsync(Stream stream, int cap)
    {
        byte[] buffer = new byte[4096];
        using var retained = new MemoryStream(cap);
        bool truncated = false;
        int count;
        while ((count = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            int keep = Math.Min(count, cap - (int)retained.Length);
            if (keep > 0) retained.Write(buffer, 0, keep);
            if (count > keep) truncated = true;
        }
        return (retained.ToArray(), truncated);
    }

    internal static string EnvironmentBlock(string home)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string system = Environment.SystemDirectory;
        string temp = Path.GetTempPath();
        var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["CODEX_HOME"] = home, ["SystemRoot"] = windows, ["WINDIR"] = windows,
            ["PATH"] = system + ";" + windows, ["COMSPEC"] = Path.Combine(system, "cmd.exe"),
            ["USERPROFILE"] = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ["APPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            ["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ["ProgramData"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            ["TEMP"] = temp, ["TMP"] = temp
        };
        if (values.Values.Any(value => value.Length == 0 || value.Contains('\0'))) throw new IOException("environment_unavailable");
        return string.Join('\0', values.Select(pair => pair.Key + "=" + pair.Value)) + "\0\0";
    }

    private static CodexQueueRun NotStarted(string reason) => new(CodexQueueRunState.NotStarted, null, "", false, reason);
    private static CodexQueueRun Indeterminate() => new(CodexQueueRunState.Indeterminate, null, "", false, "outcome_unknown");
    private static TimeSpan Min(TimeSpan remaining, TimeSpan maximum) =>
        remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining < maximum ? remaining : maximum;
}
