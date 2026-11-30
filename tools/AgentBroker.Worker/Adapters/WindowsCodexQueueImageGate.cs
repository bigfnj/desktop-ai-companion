using AgentBroker.ClaudeAdapter;
using Microsoft.Win32.SafeHandles;

namespace AgentBroker.Worker.Adapters;

internal delegate SafeFileHandle? OpenCodexEngineImage(CodexQueueTarget target, out string reason);

internal sealed class WindowsCodexQueueImageGate(string workingDirectory, OpenCodexEngineImage openEngine,
    Func<bool> readWorkerElevation) : ICodexQueueImageGate
{
    internal WindowsCodexQueueImageGate(string workingDirectory) : this(workingDirectory, CodexEngineImage.Open,
        KernelProcessImage.IsCurrentProcessElevated) { }
    // WinVerifyTrust is synchronous. A timed-out verifier owns its eventual result and cannot
    // launch. Bound those outstanding operations even if an OS trust provider stops responding.
    private readonly SemaphoreSlim verificationSlots = new(2);

    public ValueTask<CodexImageCheck> AcquireAsync(CodexQueueTarget target, CancellationToken stop)
    {
        if (!OperatingSystem.IsWindows())
            return ValueTask.FromResult(new CodexImageCheck(null, "image_identity_unavailable"));
        if (stop.IsCancellationRequested) return ValueTask.FromResult(new CodexImageCheck(null, "image_check_cancelled"));
        if (!verificationSlots.Wait(0)) return ValueTask.FromResult(new CodexImageCheck(null, "image_check_busy"));
        var pending = Task.Run(() =>
        {
            try { return Acquire(target, stop); }
            finally { verificationSlots.Release(); }
        });
        return AwaitVerificationAsync(pending, TimeSpan.FromSeconds(6), stop);
    }

    internal static async ValueTask<CodexImageCheck> AwaitVerificationAsync(Task<CodexImageCheck> pending,
        TimeSpan timeout, CancellationToken stop)
    {
        try { return await pending.WaitAsync(timeout, stop).ConfigureAwait(false); }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            _ = DisposeLateAsync(pending);
            return new(null, error is TimeoutException ? "image_check_timeout" : "image_check_cancelled");
        }
    }

    private static async Task DisposeLateAsync(Task<CodexImageCheck> pending) =>
        (await pending.ConfigureAwait(false)).Image?.Dispose();

    private CodexImageCheck Acquire(CodexQueueTarget target, CancellationToken stop)
    {
        SafeFileHandle? image = null, home = null, cwd = null;
        string canonicalCwd = "", unavailable = "image_check_failed";
        try
        {
            if (stop.IsCancellationRequested) return new(null, "image_check_cancelled");
            // CreateProcess uses the worker's token. The pane distinguishes an elevated
            // broker from one whose token Windows could not identify.
            bool elevated;
            try { elevated = readWorkerElevation(); }
            catch (Exception error) when (CodexImageFile.ObservationError(error) || error is System.Security.SecurityException)
            { return new(null, "worker_elevation_unknown"); }
            if (elevated) return new(null, "worker_elevated");
            image = openEngine(target, out string reason);
            if (image is null) return new(null, reason);
            unavailable = "home_unverified";
            home = CodexImageFile.HoldDirectory(target.CodexHome, out string canonicalHome);
            unavailable = "working_directory_unverified";
            cwd = CodexImageFile.CreateAttemptDirectory(workingDirectory, out canonicalCwd);
            if (Directory.EnumerateFileSystemEntries(canonicalCwd).Any()) return new(null, "working_directory_unverified");
            if (stop.IsCancellationRequested) return new(null, "image_check_cancelled");
            var lease = new HeldCodexQueueImage(target.ThreadId, canonicalHome, canonicalCwd, image, home, cwd);
            image = home = cwd = null;
            return new(lease, "ok");
        }
        catch (CodexImageObservationException error) { return new(null, error.Reason); }
        catch (Exception error) when (CodexImageFile.ObservationError(error)) { return new(null, unavailable); }
        finally
        {
            if (cwd is not null) CodexImageFile.ReleaseAttemptDirectory(cwd, canonicalCwd);
            image?.Dispose(); home?.Dispose();
        }
    }
}

internal sealed class HeldCodexQueueImage(Guid thread, string homePath, string cwdPath,
    SafeFileHandle image, SafeFileHandle home, SafeFileHandle cwd) : IHeldCodexQueueImage
{
    private int claimed;

    public Task<CodexQueueRun> RunNoticeAsync(TimeSpan timeout, CancellationToken stop)
    {
        if (Interlocked.Exchange(ref claimed, 1) != 0)
            return Task.FromResult(new CodexQueueRun(CodexQueueRunState.NotStarted, null, "", false, "lease_spent"));
        // Ownership moves to the returned task here. Disposing the outer lease concurrently
        // cannot close a file or directory while an admitted invocation is using it.
        return RunAndReleaseAsync(timeout, stop);
    }

    private async Task<CodexQueueRun> RunAndReleaseAsync(TimeSpan timeout, CancellationToken stop)
    {
        try { return await CodexNoticeProcess.RunAsync(image, thread, homePath, cwdPath, timeout, stop).ConfigureAwait(false); }
        finally { Release(); }
    }

    public void Dispose() { if (Interlocked.Exchange(ref claimed, 1) == 0) Release(); }
    private void Release() { image.Dispose(); home.Dispose(); CodexImageFile.ReleaseAttemptDirectory(cwd, cwdPath); }
}
