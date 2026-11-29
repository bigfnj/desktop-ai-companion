using AgentBroker.Protocol;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

public sealed partial class AgentBrokerModule
{
    /// <summary>Real options/status producers with synthetic control, storage and supervision only.</summary>
    private static void RunStatusChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-status-synthetic")));
        var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null,
            [], [], [], [], new Dictionary<string, string>());
        var control = new StatusControl { Response = new(true, "ok", view) };
        var supervisor = new StatusSupervisor(view);
        // A synthetic client command, as every other module check uses: a regression that checks client setup on a status
        // poll is then caught by the control requests below without starting the real vendor CLIs.
        var module = new AgentBrokerModule(control, supervisor) { ClientSetup = new(new TestClientCommand()) };
        try
        {
            module.Init(host);
            var pane = host.OptionsPanes.Single();
            int notifications = 0;
            string observedStatus = "", observedNative = "";
            pane.InfoChanged += () => {
                notifications++;
                var values = pane.Load();
                observedStatus = values["status"]; observedNative = values["nativeStatus"];
            };
            check(pane.Save(new Dictionary<string, string> { ["enabled"] = "true" }),
                "status: enabling an idle synthetic module saves its actual setting change");
            Pump(() => pane.Load()["status"].StartsWith("Running", StringComparison.Ordinal), dispatcher);
            check(observedStatus.StartsWith("Running", StringComparison.Ordinal) && observedNative == "No adapter errors reported.",
                "status: background readiness notifies the existing pane with both fresh Info values");

            int generation = module.generation;
            int saved = host.SettingsFor(Id).SaveCount;
            int previousNotifications = notifications;
            int stops = supervisor.Stops;
            var lifetime = module.run;
            var snapshot = module.snapshot;
            check(pane.Save(pane.Load()) && pane.Save(new Dictionary<string, string>()) &&
                host.SettingsFor(Id).SaveCount == saved && module.generation == generation &&
                ReferenceEquals(module.run, lifetime) && ReferenceEquals(module.snapshot, snapshot) &&
                notifications == previousNotifications && supervisor.Stops == stops,
                "status: unchanged full or empty saves preserve data, generation, snapshot, lifetime and worker");
            module.ApplyStatus(new(true, false, "attached_standby", view));
            module.ApplyStatus(new(true, false, "attached_standby", view));
            check(notifications == previousNotifications + 1 && observedStatus.StartsWith("Connected", StringComparison.Ordinal),
                "status: changed ownership notifies once and identical poll results do not notify repeatedly");
            previousNotifications = notifications;
            var errorView = view with { AdapterErrors = new Dictionary<string, string> { ["codex-native"] = "adapter_unavailable" } };
            module.ApplyStatus(new(true, false, "attached_standby", errorView));
            module.ApplyStatus(new(true, false, "attached_standby", errorView));
            check(notifications == previousNotifications + 1 && observedNative == "codex-native: adapter_unavailable",
                "status: native-adapter changes notify even when main status is identical, without duplicate notifications");

            module.ApplyStatus(new(false, true, "worker_unresponsive"));
            check(pane.Load()["status"].Contains("not responding", StringComparison.Ordinal) &&
                pane.Load()["status"] != "Starting" && pane.Load()["nativeStatus"] == "No worker status yet.",
                "status: a live unresponsive worker has an explicit unavailable state and no stale adapter result");

            // N-audit-1106-077: the owned worker's exit code reaches Status, on the exit and through the backoff after it.
            module.ApplyStatus(new(false, true, "worker_exited", LastExitCode: 73));
            string durableExit = pane.Load()["status"];
            module.ApplyStatus(new(false, true, "restart_backoff", LastExitCode: 73));
            string durableWait = pane.Load()["status"];
            // The displayed Status appends the client summary (DisplayedStatus), so the sentence is its exact prefix.
            check(durableExit.StartsWith("The worker stopped: it could not start or could not save its data (exit 73). Retrying with a delay.", StringComparison.Ordinal) &&
                durableWait.StartsWith("The worker stopped: it could not start or could not save its data (exit 73). Waiting before restarting it.", StringComparison.Ordinal),
                "STATUS_WORKER_EXIT_DURABLE: exit 73 names a startup or storage failure on the exit and through the backoff");
            check(WorkerExitText(null, "plain", "then") == "plain" && WorkerExitText(0, "plain", "then") == "plain" &&
                WorkerExitText(2, "plain", "then") == "The worker stopped with exit code 2. then" &&
                WorkerExitText(unchecked((int)0xE0434352), "plain", "then") == "The worker stopped with exit code 0xE0434352. then",
                "STATUS_WORKER_EXIT_OTHER_CODES: a clean or unread exit keeps the plain text; another code is shown, in hex past 255");

            PaneAction refresh = pane.Actions.Single(action => action.Label == "Refresh status");
            module.ApplyStatus(new(false, true, "starting"));
            control.Failure = new OperationCanceledException("Synthetic per-request timeout.");
            previousNotifications = notifications;
            string result = refresh.InvokeAsync().GetAwaiter().GetResult();
            check(result.Contains("unavailable", StringComparison.Ordinal) && observedStatus.Contains("timed out", StringComparison.Ordinal) &&
                observedStatus != "Starting" && notifications == previousNotifications + 1 &&
                module.generation == generation && !lifetime!.IsCancellationRequested &&
                host.SettingsFor(Id).SaveCount == saved && control.Requests.SequenceEqual(new[] { "status" }),
                "status: refresh timeout updates the visible Info, sends only status, and neither saves nor restarts");

            control.Failure = new IOException("Synthetic unavailable control pipe.");
            result = refresh.InvokeAsync().GetAwaiter().GetResult();
            check(result.Contains("unavailable", StringComparison.Ordinal) && pane.Load()["status"].Contains("connection is unavailable", StringComparison.Ordinal),
                "status: refresh connection failure replaces stale startup text with a truthful failure");
            control.Failure = null;
            control.Response = new(false, "synthetic_refusal");
            result = refresh.InvokeAsync().GetAwaiter().GetResult();
            check(result.Contains("unavailable", StringComparison.Ordinal) && pane.Load()["status"].Contains("did not return", StringComparison.Ordinal),
                "status: a refused status response is not shown as successful refresh");
            control.Response = new(true, "ok");
            result = refresh.InvokeAsync().GetAwaiter().GetResult();
            check(result.Contains("unavailable", StringComparison.Ordinal) && pane.Load()["nativeStatus"] == "No worker status yet.",
                "status: a successful response without a snapshot cannot claim status was refreshed");
            control.Response = new(true, "ok", view);
            result = refresh.InvokeAsync().GetAwaiter().GetResult();
            check(result == "Status refreshed." && observedStatus.StartsWith("Running", StringComparison.Ordinal) &&
                observedNative == "No adapter errors reported." && module.generation == generation &&
                host.SettingsFor(Id).SaveCount == saved && supervisor.Stops == stops,
                "status: explicit refresh recovers live Info on the same module lifetime without saving or restarting");

            control.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<string> lateRefresh = refresh.InvokeAsync();
            module.Shutdown();
            previousNotifications = notifications;
            control.Pending.SetResult(new(true, "ok", errorView));
            Pump(() => lateRefresh.IsCompleted && module.pending.IsCompleted, dispatcher);
            check(notifications == previousNotifications && module.snapshot is null,
                "status: a late control result after shutdown cannot notify a closed pane or restore stale status");
        }
        finally
        {
            module.Shutdown();
            Pump(() => module.pending.IsCompleted, dispatcher);
        }
    }

    private sealed class StatusControl : IBrokerControlClient
    {
        internal ControlResponse Response = new(false, "unavailable");
        internal Exception? Failure;
        internal TaskCompletionSource<ControlResponse>? Pending;
        internal List<string> Requests { get; } = [];
        // Runs inside a request, before it answers, with the operation name: lets a check change module state mid-request.
        internal Action<string>? OnRequest;
        public Task<ControlResponse> SendAsync(string directory, ControlRequest request,
            CancellationToken token, int? requiredServerPid = null)
        {
            token.ThrowIfCancellationRequested();
            Requests.Add(request.Operation);
            OnRequest?.Invoke(request.Operation);
            if (Failure is not null) return Task.FromException<ControlResponse>(Failure);
            return Pending?.Task ?? Task.FromResult(Response);
        }
    }

    private sealed class StatusSupervisor(BrokerSnapshot view) : IWorkerSupervisor
    {
        internal int Stops;
        public Task<WorkerStatus> RefreshAsync(WorkerLaunch launch, CancellationToken token)
        { token.ThrowIfCancellationRequested(); return Task.FromResult(new WorkerStatus(true, true, "running", view)); }
        public Task StopOwnedAsync(string directory, CancellationToken token)
        { Interlocked.Increment(ref Stops); return Task.CompletedTask; }
    }
}
