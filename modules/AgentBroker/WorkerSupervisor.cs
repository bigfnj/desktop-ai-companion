using System.Diagnostics;
using System.Globalization;
using AgentBroker.Protocol;

namespace DesktopAICompanion.AgentBroker;

internal sealed record WorkerLaunch(string Executable, string DataDirectory, BrokerSettings Settings,
    int ParentPid, long ParentCreationFileTime);
// LastExitCode: the exit code of the owned worker that last exited, on worker_exited and on the restart_backoff after it
// (N-audit-1106-077); null otherwise, and when the code could not be read.
internal sealed record WorkerStatus(bool Connected, bool OwnsWorker, string Code, BrokerSnapshot? Snapshot = null, int? LastExitCode = null);

internal interface IWorkerSupervisor
{
    Task<WorkerStatus> RefreshAsync(WorkerLaunch launch, CancellationToken token);
    Task StopOwnedAsync(string dataDirectory, CancellationToken token);
    // BSM-4 (1.10.5): the worker's separate waiting-mail read, made after a connected status in the same poll. Null is no
    // answer. A supervisor without the read reports none, which the pane shows as "measurement unavailable", never as zero.
    Task<ControlResponse?> ReadWaitingMailAsync(WorkerLaunch launch, CancellationToken token) => Task.FromResult<ControlResponse?>(null);
    // Lane 1211-revoke: the worker's separate pairings read (tokens and notices), the same way. Null is no answer.
    Task<ControlResponse?> ReadPairingsAsync(WorkerLaunch launch, CancellationToken token) => Task.FromResult<ControlResponse?>(null);
}

internal sealed class WorkerSupervisor(IBrokerControlClient control, IWorkerChildLauncher? launcher = null,
    TimeProvider? clock = null) : IWorkerSupervisor
{
    private static readonly TimeSpan StartupGrace = TimeSpan.FromSeconds(15);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly IWorkerChildLauncher launcher = launcher ?? new WorkerChildLauncher();
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    private IWorkerChild? owned;
    private long retryStarted;
    private TimeSpan retryDelay;
    private long ownedStarted;
    private bool ownedResponded;
    private int failures;
    // The exit code of the owned child released last, read before its handle is disposed (ReleaseExited). It belongs to that
    // child: every launch attempt clears it, so a backoff after a failed start never names an earlier child's exit.
    private int? lastExitCode;

    public async Task<WorkerStatus> RefreshAsync(WorkerLaunch launch, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            BrokerSnapshot? existing;
            if (IsOwnedAlive())
            {
                existing = await StatusAsync(launch.DataDirectory, token, owned!.Id).ConfigureAwait(false);
                if (existing is not null)
                {
                    ownedResponded = true; failures = 0;
                    return new(true, true, "running", existing);
                }
                // A transient failure is not proof that another worker owns the pipe. An unbound
                // retry can reach this SAME child and must never cause its forced termination.
                return new(false, true, ownedResponded || clock.GetElapsedTime(ownedStarted) >= StartupGrace
                    ? "worker_unresponsive" : "starting");
            }
            existing = await StatusAsync(launch.DataDirectory, token).ConfigureAwait(false);
            if (existing is not null)
            {
                owned?.Dispose(); owned = null;
                return new(true, false, "attached_standby", existing);
            }
            if (owned is not null && !IsOwnedAlive())
            {
                ReleaseExited();
                ScheduleRetry();
                return new(false, false, "worker_exited", LastExitCode: lastExitCode);
            }
            if (retryDelay > TimeSpan.Zero && clock.GetElapsedTime(retryStarted) < retryDelay)
                return new(false, false, "restart_backoff", LastExitCode: lastExitCode);
            if (!File.Exists(launch.Executable)) return new(false, false, "worker_not_packaged");
            token.ThrowIfCancellationRequested();
            var start = new ProcessStartInfo(launch.Executable)
            {
                UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(launch.Executable)!
            };
            AddArguments(start, launch);
            lastExitCode = null;
            try { owned = launcher.Start(start); }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or
                UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
            {
                ScheduleRetry();
                return new(false, false, "worker_start_failed");
            }
            ownedStarted = clock.GetTimestamp();
            ownedResponded = false;
            // Cancellation after launch still leaves this instance owning its exact child, so shutdown
            // can stop it. The outer poll, rather than many inline pipe timeouts, observes readiness.
            // The worker also watches the parent's PID and creation FILETIME.
            if (!IsOwnedAlive())
            {
                ReleaseExited();
                ScheduleRetry();
                return new(false, false, "worker_exited", LastExitCode: lastExitCode);
            }
            return new(false, true, "starting");
        }
        finally { gate.Release(); }
    }

    public async Task StopOwnedAsync(string dataDirectory, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            IWorkerChild? child = owned;
            if (child is null) { failures = 0; retryDelay = default; return; }
            try
            {
                if (child.IsAlive)
                {
                    try { await control.SendAsync(dataDirectory, new("stop"), token, child.Id).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                        OperationCanceledException or System.Text.Json.JsonException) { }
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(4));
                    try { await child.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }
            }
            finally
            {
                // Refused control, canceled waiting, and metadata failures all converge here. The
                // retained process handle can only stop our original child, never a standby or PID reuse.
                try { child.StopForcefully(); }
                finally { child.Dispose(); owned = null; failures = 0; retryDelay = default; }
            }
        }
        finally { gate.Release(); }
    }

    public async Task<ControlResponse?> ReadWaitingMailAsync(WorkerLaunch launch, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Bound to the owned child exactly as its status is, so the answer never comes from another process (a child
            // that exited fails the bound read); a standby reads unbound, as its status does.
            return await control.SendAsync(launch.DataDirectory, new(AgentBrokerModule.WaitingMailOperation), token, owned?.Id).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            OperationCanceledException or System.Text.Json.JsonException)
        { token.ThrowIfCancellationRequested(); return null; }
        finally { gate.Release(); }
    }

    // Lane 1211-revoke: bound to the owned child exactly as the waiting-mail read is.
    public async Task<ControlResponse?> ReadPairingsAsync(WorkerLaunch launch, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await control.SendAsync(launch.DataDirectory, new(ControlProtocol.PairingsOperation), token, owned?.Id).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            OperationCanceledException or System.Text.Json.JsonException)
        { token.ThrowIfCancellationRequested(); return null; }
        finally { gate.Release(); }
    }

    private async Task<BrokerSnapshot?> StatusAsync(string directory, CancellationToken token, int? expectedPid = null)
    {
        try
        {
            ControlResponse response = await control.SendAsync(directory, new("status"), token, expectedPid).ConfigureAwait(false);
            return response.Success ? response.Snapshot : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            OperationCanceledException or System.Text.Json.JsonException)
        { token.ThrowIfCancellationRequested(); return null; }
    }

    private bool IsOwnedAlive()
    {
        return owned?.IsAlive == true;
    }
    private void ScheduleRetry()
    {
        retryStarted = clock.GetTimestamp();
        retryDelay = TimeSpan.FromSeconds(Math.Min(60, 2 << Math.Min(5, failures++)));
    }
    private void ReleaseExited()
    {
        if (owned is not null && !IsOwnedAlive()) { lastExitCode = owned.ExitCode; owned.Dispose(); owned = null; }
    }

    internal static void AddArguments(ProcessStartInfo start, WorkerLaunch launch)
    {
        void Add(string key, object value) { start.ArgumentList.Add(key); start.ArgumentList.Add(Convert.ToString(value, CultureInfo.InvariantCulture)!); }
        static string Bool(bool value) => value ? "true" : "false";
        Add("--data", launch.DataDirectory); Add("--name", launch.Settings.Name);
        Add("--loopback-port", launch.Settings.LoopbackPort); Add("--lan-port", launch.Settings.LanPort);
        Add("--lan", Bool(launch.Settings.EnableLan));
        Add("--allow-unauthenticated-loopback", Bool(launch.Settings.NoAuthLoopback));
        Add("--parent-pid", launch.ParentPid); Add("--parent-start", launch.ParentCreationFileTime);
        Add("--codex-discovery", Bool(launch.Settings.CodexDiscovery));
        Add("--claude-discovery", Bool(launch.Settings.ClaudeDiscovery));
        Add("--codex-peer-messages", Bool(launch.Settings.CodexPeerMessages));
        Add("--claude-peer-credentials", Bool(launch.Settings.ClaudePeerCredentials));
        // Sent only when the switch is on (the default since 1.5.0); off launches the worker in its strict default.
        if (launch.Settings.CodexUpdateTolerantDelivery) Add("--codex-update-tolerant-delivery", Bool(true));
        // The same for Claude (on by default, the owner's decision of 2026-11-02); off launches the worker with exact pins only.
        if (launch.Settings.ClaudeUpdateTolerantDelivery) Add("--claude-update-tolerant-delivery", Bool(true));
        // Lane 1109-q (D5): sent only when the owner turned queued Codex wake on; off launches the worker with it off (its
        // default). --codex-peer-messages and --codex-update-tolerant-delivery above still travel for rollback and opt nothing in.
        if (launch.Settings.CodexQueueWake) Add("--codex-queue-wake", Bool(true));
        Add("--message-lifetime-minutes", launch.Settings.MessageLifetimeHours * 60);
        if (launch.Settings.AdditionalCodexHome.Length > 0)
            Add("--codex-additional-homes", System.Text.Json.JsonSerializer.Serialize(new[] { launch.Settings.AdditionalCodexHome }));
        // Lane F: sent only when the owner turned attachments on; off launches the worker in its default (no attachments).
        if (launch.Settings.AttachmentsEnabled) Add("--attachments", Bool(true));
    }
}
