using System.Diagnostics;
using AgentBroker.Protocol;

namespace DesktopAICompanion.AgentBroker;

/// <summary>Failure-path lifecycle checks with synthetic children. One check (WORKER_CHILD_EXIT_CODE) starts a short-lived
/// cmd.exe to read a real exit code; nothing else starts a process.</summary>
internal static class AgentBrokerSupervisorChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        WorkerLaunch Launch() => new(typeof(AgentBrokerModule).Assembly.Location,
            Path.Combine(Path.GetTempPath(), "agentbroker-supervisor-synthetic"),
            new(true, "Synthetic", 7432, 7433, true, true, false, false, false, false), 1, 1);

        var child = new Child { CancelWait = true };
        var launcher = new Launcher(child);
        var control = new Control { RefusedStatuses = 1, StopRefused = true, Existing = () => launcher.Starts > 0 };
        var supervisor = new WorkerSupervisor(control, launcher);
        WorkerStatus status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        check(status.Code == "starting" && status.OwnsWorker && !status.Connected,
            "starting returns promptly after one child launch instead of many inline status timeouts");
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        check(status.Connected && status.OwnsWorker && launcher.Starts == 1,
            "a refused control status does not abandon supervision");
        await supervisor.StopOwnedAsync(Launch().DataDirectory, CancellationToken.None).ConfigureAwait(false);

        check(child.ForcedStops == 1 && child.Disposals == 1 && control.LastRequiredPid == child.Id,
            "refused control and canceled exit waiting still stop and dispose the exact owned child");
        await supervisor.StopOwnedAsync(Launch().DataDirectory, CancellationToken.None).ConfigureAwait(false);
        check(child.ForcedStops == 1 && child.Disposals == 1 && control.Stops == 1,
            "repeated shutdown never touches an already released child");

        child = new Child(); launcher = new Launcher(child);
        control = new Control { Existing = () => true };
        supervisor = new WorkerSupervisor(control, launcher);
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        await supervisor.StopOwnedAsync(Launch().DataDirectory, CancellationToken.None).ConfigureAwait(false);
        check(status.Connected && !status.OwnsWorker && launcher.Starts == 0 && control.Stops == 0 && child.ForcedStops == 0,
            "a companion attached in standby never stops another broker");

        child = new Child { FailWait = true }; launcher = new Launcher(child);
        control = new Control { Existing = () => launcher.Starts > 0 };
        supervisor = new WorkerSupervisor(control, launcher);
        await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        bool faultReported = false;
        try { await supervisor.StopOwnedAsync(Launch().DataDirectory, CancellationToken.None).ConfigureAwait(false); }
        catch (IOException) { faultReported = true; }
        check(faultReported && child.ForcedStops == 1 && child.Disposals == 1,
            "an exit-wait failure is reported after exact-child cleanup");

        child = new Child(); launcher = new Launcher(child);
        control = new Control { Existing = () => launcher.Starts > 0 };
        supervisor = new WorkerSupervisor(control, launcher);
        await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        child.FailLiveness = true;
        faultReported = false;
        try { await supervisor.StopOwnedAsync(Launch().DataDirectory, CancellationToken.None).ConfigureAwait(false); }
        catch (IOException) { faultReported = true; }
        check(faultReported && child.ForcedStops == 1 && child.Disposals == 1,
            "unavailable process metadata cannot bypass cleanup of the retained child handle");

        child = new Child(); launcher = new Launcher(child);
        control = new Control { Existing = () => launcher.Starts > 0, OnStop = () => child.Alive = false };
        supervisor = new WorkerSupervisor(control, launcher);
        await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        await supervisor.StopOwnedAsync(Launch().DataDirectory, CancellationToken.None).ConfigureAwait(false);
        check(child.ForcedStops == 0 && child.Disposals == 1,
            "a gracefully stopped child is disposed without forced termination");

        var clock = new Clock();
        child = new Child(); launcher = new Launcher(child);
        control = new Control { Existing = () => launcher.Starts > 0, TimeoutOwnedStatuses = true };
        supervisor = new WorkerSupervisor(control, launcher, clock);
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        clock.Advance(TimeSpan.FromSeconds(14));
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        check(status.Code == "starting" && child.ForcedStops == 0 && control.UnboundStatusCalls == 1,
            "a timed-out owned status never falls back to its own unbound pipe or kills the healthy child");
        clock.Advance(TimeSpan.FromSeconds(1));
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        check(status.Code == "worker_unresponsive" && status.OwnsWorker && !status.Connected && launcher.Starts == 1,
            "an alive unresponsive child leaves Starting at the fifteen-second monotonic deadline without relaunch");
        control.TimeoutOwnedStatuses = false;
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        check(status.Connected && status.OwnsWorker && child.ForcedStops == 0 && launcher.Starts == 1,
            "the original unresponsive child can recover through its bound status without replacement");
        control.TimeoutOwnedStatuses = true;
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        check(status.Code == "worker_unresponsive" && control.LastRequiredPid == child.Id,
            "a previously ready child's lost status is unresponsive immediately and remains exact-PID bound");
        child.Alive = false;
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        await supervisor.StopOwnedAsync(Launch().DataDirectory, CancellationToken.None).ConfigureAwait(false);
        check(status.Connected && !status.OwnsWorker && child.Disposals == 1 && child.ForcedStops == 0 && control.Stops == 0,
            "only an exited owned child releases ownership and attaches to the existing standby without sending stop");

        clock = new Clock(); child = new Child(); launcher = new Launcher(child) { StartFailures = 1 };
        control = new Control { Existing = () => launcher.Starts > 1 };
        supervisor = new WorkerSupervisor(control, launcher, clock);
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        check(status.Code == "worker_start_failed" && !status.OwnsWorker && launcher.Starts == 1,
            "SUPERVISION_LAUNCH_FAILURE: a failed process start becomes a retryable bounded status");
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        check(status.Code == "restart_backoff" && launcher.Starts == 1,
            "SUPERVISION_LAUNCH_BACKOFF: repeated polls do not retry a process start during backoff");
        clock.Advance(TimeSpan.FromSeconds(2));
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        check(status.Code == "starting" && status.OwnsWorker && launcher.Starts == 2,
            "SUPERVISION_LAUNCH_RECOVERS: the same supervisor retries after its launch backoff");
        await supervisor.StopOwnedAsync(Launch().DataDirectory, CancellationToken.None).ConfigureAwait(false);

        foreach (TimeSpan adjustment in new[] { TimeSpan.FromHours(-1), TimeSpan.FromHours(1) })
        {
            clock = new Clock(); child = new Child(); launcher = new Launcher(child) { StartFailures = 1 };
            control = new Control { Existing = () => launcher.Starts > 1 };
            supervisor = new WorkerSupervisor(control, launcher, clock);
            await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
            clock.UtcAdjustment = adjustment;
            clock.Advance(TimeSpan.FromSeconds(1));
            status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
            check(status.Code == "restart_backoff" && launcher.Starts == 1,
                "SUPERVISION_BACKOFF_CLOCK_BOUND: a wall-clock adjustment cannot shorten monotonic restart backoff");
            clock.Advance(TimeSpan.FromSeconds(1));
            status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
            check(status.Code == "starting" && launcher.Starts == 2,
                "SUPERVISION_BACKOFF_CLOCK_RECOVERS: a wall-clock adjustment cannot prolong monotonic restart backoff");
            await supervisor.StopOwnedAsync(Launch().DataDirectory, CancellationToken.None).ConfigureAwait(false);
        }

        // BSM-4 (1.10.5): the waiting-mail read goes to the owned worker's exact PID, as its status does, and a read that fails
        // in transport is no answer rather than an exception that would end supervision.
        child = new Child(); launcher = new Launcher(child);
        control = new Control { Existing = () => launcher.Starts > 0 };
        supervisor = new WorkerSupervisor(control, launcher);
        await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        // Called through the interface, as RunAsync calls it: a class method that stops implementing it leaves the interface's
        // default (no answer), which this check refuses.
        IWorkerSupervisor polled = supervisor;
        ControlResponse? read = await polled.ReadWaitingMailAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        control.FailWaitingMail = true;
        ControlResponse? failedRead = await polled.ReadWaitingMailAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        await supervisor.StopOwnedAsync(Launch().DataDirectory, CancellationToken.None).ConfigureAwait(false);
        check(status.Connected && status.OwnsWorker && read is { Success: false, Code: "unknown_control_operation" } && failedRead is null &&
            control.WaitingMailReads.SequenceEqual(new int?[] { child.Id, child.Id }),
            "WAITING_READ_BOUND: the waiting-mail read is sent to the owned worker's exact PID, as its status is, and a failed read is no answer");

        // N-audit-1106-077: an owned worker's exit code reaches the exited status and the backoff after it, and belongs to that
        // child: the backoff after a later failed start names no code. No worker answers status here, so every poll that is
        // not a launch observes the owned child.
        clock = new Clock(); child = new Child(); launcher = new Launcher(child);
        control = new Control();
        supervisor = new WorkerSupervisor(control, launcher, clock);
        await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        child.Alive = false; child.Exit = 73;
        WorkerStatus exited = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        WorkerStatus waiting = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        check(exited is { Code: "worker_exited", LastExitCode: 73 } && child.Disposals == 1,
            "SUPERVISION_EXIT_CODE_REPORTED: an owned worker that exited reports its exit code with worker_exited, code=73");
        check(waiting is { Code: "restart_backoff", LastExitCode: 73 } && launcher.Starts == 1,
            "SUPERVISION_EXIT_CODE_IN_BACKOFF: the restart backoff after an exit keeps that exit's code, code=73");
        launcher.StartFailures = 1;
        clock.Advance(TimeSpan.FromSeconds(2));
        status = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        WorkerStatus afterFailedStart = await supervisor.RefreshAsync(Launch(), CancellationToken.None).ConfigureAwait(false);
        check(status.Code == "worker_start_failed" && afterFailedStart is { Code: "restart_backoff", LastExitCode: null } && launcher.Starts == 2,
            "SUPERVISION_EXIT_CODE_PER_CHILD: the backoff after a later failed start names no earlier child's exit code");

        // The production child reads the code from its retained CreateProcess handle. A real short-lived process is the only
        // way to see that read: cmd.exe with AutoRun off exits at once with the code it is given. This check owns it by that
        // handle, waits at most ten seconds, and its cleanup touches nothing else.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        { UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "/d", "/c", "exit 73" } };
        IWorkerChild real = new WorkerChildLauncher().Start(start);
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try { await real.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            check(!real.IsAlive && real.ExitCode == 73,
                "WORKER_CHILD_EXIT_CODE: the launcher's child reads a real process's exit code from its retained handle, code=73");
        }
        finally { real.StopForcefully(); real.Dispose(); }
    }

    private sealed class Launcher(Child child) : IWorkerChildLauncher
    {
        public int Starts;
        public int StartFailures;
        public IWorkerChild Start(ProcessStartInfo start)
        {
            Starts++;
            if (StartFailures-- > 0) throw new System.ComponentModel.Win32Exception(2);
            return child;
        }
    }
    private sealed class Child : IWorkerChild
    {
        public int Id => 4242;
        public bool Alive = true;
        public bool CancelWait, FailWait, FailLiveness;
        public int ForcedStops, Disposals;
        public int? Exit;
        public bool IsAlive => FailLiveness ? throw new IOException("Synthetic metadata failure.") : Alive;
        public int? ExitCode => Alive ? null : Exit;
        public Task WaitForExitAsync(CancellationToken token) => FailWait
            ? Task.FromException(new IOException("Synthetic exit-wait failure."))
            : CancelWait ? Task.FromCanceled(new CancellationToken(true)) : Task.CompletedTask;
        public void StopForcefully() { if (Alive) { ForcedStops++; Alive = false; } }
        public void Dispose() { Disposals++; }
    }
    private sealed class Control : IBrokerControlClient
    {
        public int RefusedStatuses, Stops;
        public int UnboundStatusCalls;
        public bool StopRefused, TimeoutOwnedStatuses;
        public int? LastRequiredPid;
        public Func<bool> Existing = () => false;
        public Action? OnStop;
        // BSM-4: the PID each waiting-mail read was bound to; the fake answers as a worker without the operation does. It matches
        // the wire name literally, as the worker's LocalControlServer case does, never the module's own constant: a renamed
        // operation would be unknown to every worker.
        public List<int?> WaitingMailReads = [];
        public bool FailWaitingMail;
        public Task<ControlResponse> SendAsync(string directory, ControlRequest request,
            CancellationToken token, int? requiredServerPid = null)
        {
            if (request.Operation == "waiting-mail")
            {
                WaitingMailReads.Add(requiredServerPid);
                if (FailWaitingMail) throw new IOException("Synthetic closed control pipe.");
                return Task.FromResult(new ControlResponse(false, "unknown_control_operation"));
            }
            LastRequiredPid = requiredServerPid;
            if (request.Operation == "stop")
            {
                Stops++;
                if (StopRefused) throw new UnauthorizedAccessException("Synthetic refused pipe authority.");
                OnStop?.Invoke();
                return Task.FromResult(new ControlResponse(true, "stopping"));
            }
            if (requiredServerPid is null) UnboundStatusCalls++;
            if (requiredServerPid is not null && TimeoutOwnedStatuses)
                throw new OperationCanceledException("Synthetic request deadline.");
            if (RefusedStatuses-- > 0) throw new UnauthorizedAccessException("Synthetic refused pipe authority.");
            return Task.FromResult(Existing() ? new ControlResponse(true, "ok", new(Guid.NewGuid(), "Synthetic",
                "http://127.0.0.1:7432", null, [], [], [], [], new Dictionary<string, string>())) : new(false, "unavailable"));
        }
    }

    private sealed class Clock : TimeProvider
    {
        private long ticks;
        public TimeSpan UtcAdjustment;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(ticks).Add(UtcAdjustment);
        public void Advance(TimeSpan elapsed) => ticks += elapsed.Ticks;
    }
}
