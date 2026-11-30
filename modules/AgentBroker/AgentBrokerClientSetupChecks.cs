using AgentBroker.Protocol;

namespace DesktopAICompanion.AgentBroker;

public sealed partial class AgentBrokerModule
{
    private static void RunClientSetupChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        string worker = typeof(AgentBrokerModule).Assembly.Location;
        string directory = Path.Combine(Path.GetTempPath(), "agentbroker-client-setup-synthetic");
        string Codex(string fields, string? executable = null) => "{" + fields + ",\"transport\":{\"type\":\"stdio\",\"command\":" +
            System.Text.Json.JsonSerializer.Serialize(executable ?? worker) + ",\"args\":[\"--mcp-stdio\",\"--data\"," +
            System.Text.Json.JsonSerializer.Serialize(directory) + "]}}";
        const string privateReason = "SYNTHETIC_SETUP_DISABLED_PRIVATE_VALUE";
        foreach (var sample in new[]
        {
            (Fields: "\"enabled\":false", Expected: "disabled in Codex", Label: "CLIENT_SETUP_EXISTING_DISABLED"),
            (Fields: "\"enabled\":true,\"disabled_reason\":\"requirements\"", Expected: "policy owner", Label: "CLIENT_SETUP_EXISTING_REQUIREMENTS"),
            (Fields: "\"enabled\":true,\"disabled_reason\":\"" + privateReason + "\"", Expected: "disabled in Codex", Label: "CLIENT_SETUP_EXISTING_UNKNOWN_REASON"),
            (Fields: "\"enabled\":\"yes\"", Expected: "unrecognized", Label: "CLIENT_SETUP_EXISTING_BAD_ENABLED"),
            (Fields: "\"enabled\":true,\"disabled_reason\":17", Expected: "unrecognized", Label: "CLIENT_SETUP_EXISTING_BAD_REASON")
        })
        {
            var command = new ClientSetupCommand(new(0, Codex(sample.Fields), ""));
            string result = new AgentClientSetup(command).ConfigureAsync("codex", worker, directory, CancellationToken.None).GetAwaiter().GetResult();
            check(result.Contains(sample.Expected, StringComparison.Ordinal) &&
                !result.Contains("already configured", StringComparison.Ordinal) && !result.Contains(privateReason, StringComparison.Ordinal) &&
                command.Calls == 1, sample.Label + ": existing ineffective configuration is explained without an add or private diagnostic");
        }
        var ordinary = new ClientSetupCommand(new(0, Codex("\"enabled\":true"), ""));
        check(new AgentClientSetup(ordinary).ConfigureAsync("codex", worker, directory, CancellationToken.None).GetAwaiter().GetResult()
            .Contains("already configured", StringComparison.Ordinal) && ordinary.Calls == 1,
            "CLIENT_SETUP_EXISTING_ENABLED: an effective matching entry still reports configured without another add");

        void CompletionCase(bool duringCheck, string change, string label)
        {
            if (!File.Exists(WorkerExecutable())) throw new IOException("CLIENT_SETUP_FIXTURE_PACKAGED_WORKER_REQUIRED");
            var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null,
                [], [], [], [], new Dictionary<string, string>());
            var host = new TestHost();
            host.UseStorage(Id, new TestStorage(directory));
            host.SettingsFor(Id).Set("enabled", "true");
            var command = new ClientSetupCommand(new(0, Codex("\"enabled\":true", WorkerExecutable()), "")) { DelayCall = duringCheck ? 2 : 1 };
            var module = new AgentBrokerModule(new StatusControl { Response = new(true, "ok", view) }, new StatusSupervisor(view))
                { ClientSetup = new(command) };
            Task<string>? action = null;
            try
            {
                module.Init(host);
                Pump(() => module.snapshot is not null, dispatcher);
                int notifications = 0;
                host.OptionsPanes.Single().InfoChanged += () => notifications++;
                action = module.ConnectAndCheckAsync("codex");
                Pump(() => command.Calls == command.DelayCall, dispatcher);
                if (change == "restart")
                {
                    module.Restart();
                    Pump(() => module.snapshot is not null, dispatcher);
                }
                else if (change == "shutdown") module.Shutdown();
                else if (change == "cancel") module.run!.Cancel();
                int beforeCompletion = notifications;
                // An already completing vendor operation can report success even after cancellation.
                command.Completion.SetResult(command.Result);
                Pump(() => action.IsCompleted, dispatcher);
                string result = action.GetAwaiter().GetResult();
                if (change == "none")
                    check(result.Contains("already configured", StringComparison.Ordinal) &&
                        module.clientSetupResults.TryGetValue("codex", out string? recorded) && recorded == result &&
                        module.codexInspection?.State == ClientConfiguration.Configured && command.Calls == 2,
                        label + ": a current completion checks configuration and publishes its result");
                else
                    check(result.StartsWith("AgentBroker is already configured.", StringComparison.Ordinal) &&
                        result.Contains("broker connection changed", StringComparison.Ordinal) && result.Contains("Check client setup before retrying", StringComparison.Ordinal) &&
                        module.clientSetupResults.Count == 0 && module.codexInspection is null && command.Calls == command.DelayCall && notifications == beforeCompletion,
                        label + ": an obsolete completion neither checks a new run nor publishes its result");
            }
            finally
            {
                if (!command.Completion.Task.IsCompleted) command.Completion.TrySetResult(command.Result);
                if (action is not null) Pump(() => action.IsCompleted, dispatcher);
                module.Shutdown();
                Pump(() => module.pending.IsCompleted, dispatcher);
            }
        }

        CompletionCase(false, "restart", "CLIENT_SETUP_STALE_CONFIGURE_RESTART");
        CompletionCase(true, "restart", "CLIENT_SETUP_STALE_CHECK_RESTART");
        CompletionCase(false, "shutdown", "CLIENT_SETUP_STALE_CONFIGURE_SHUTDOWN");
        CompletionCase(false, "cancel", "CLIENT_SETUP_CANCELLED_TOKEN");
        CompletionCase(true, "none", "CLIENT_SETUP_CURRENT_COMPLETION");
        RunClientConnectionCancellationChecks(check, dispatcher);
        RunClientAddCompletionChecks(check, dispatcher);
        RunClientHttpSetupChecks(check, dispatcher);
        RunClientHttpConnectionChecks(check, dispatcher);
        RunClientUnavailableConnectionChecks(check, dispatcher);
        RunClientPreHelperOutcomeChecks(check, dispatcher);
        RunClientLiveEndpointChecks(check, dispatcher);
        RunClientVerdictInvalidationChecks(check, dispatcher);
        RunClientConnectEpochChecks(check, dispatcher);
        RunAutomaticClientCheckChecks(check, dispatcher);
    }

    // Lane 1130-pane (the owner's decision of 2026-11-30): the module checks client setup by itself once per broker
    // connection. The second check is counted inside the status that changes the endpoint, before any queued poll (which
    // still reports the fixture's own endpoint) can run.
    private static void RunAutomaticClientCheckChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        string directory = Path.Combine(Path.GetTempPath(), "agentbroker-client-autocheck-synthetic");
        var mcp = new McpStatusView(true, null, null, [new(McpClientFamily.Other), new(McpClientFamily.Claude), new(McpClientFamily.Codex)]);
        var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null, [], [], [], [],
            new Dictionary<string, string>(), Mcp: mcp);
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(directory));
        host.SettingsFor(Id).Set("enabled", "true");
        var command = new ClientSetupCommand(new(0, "{}", ""));
        var module = new AgentBrokerModule(new StatusControl { Response = new(true, "ok", view) }, new StatusSupervisor(view))
            { ClientSetup = new(command), AutoCheckClients = true };
        try
        {
            module.Init(host);
            // A bounded wait that answers false instead of throwing, so a check that never runs fails by its own name.
            var watch = System.Diagnostics.Stopwatch.StartNew();
            bool Done() => module.snapshot is not null && module.AutomaticClientChecks == 1 && !module.clientCheckOpen &&
                module.claudeInspection is not null && module.codexInspection is not null;
            while (!Done() && watch.Elapsed < TimeSpan.FromSeconds(5)) { dispatcher.Drain(); Thread.Sleep(5); }
            dispatcher.Drain();
            bool firstChecked = Done();
            // The same broker reported again (what every poll does) checks nothing new.
            module.ApplyStatus(new(true, module.ownsWorker, "running", view));
            module.ApplyStatus(new(true, module.ownsWorker, "running", view));
            int repeated = module.AutomaticClientChecks;
            // A worker that reappears on another endpoint drops the verdicts (U5) and earns one new check at once.
            module.ApplyStatus(new(true, module.ownsWorker, "running", view with { LoopbackEndpoint = "http://127.0.0.1:7499" }));
            check(firstChecked && repeated == 1 && module.AutomaticClientChecks == 2,
                "CLIENTS_AUTO_CHECK_ONCE: the module checks client setup once per broker connection, never on every status");
        }
        finally { module.Shutdown(); }
        // Not ready, not checked: an endpoint the worker does not report ready launches nothing.
        var unready = new AgentBrokerModule(new StatusControl { Response = new(true, "ok", view) }, new StatusSupervisor(view))
            { ClientSetup = new(new ClientSetupCommand(new(0, "{}", ""))), AutoCheckClients = true };
        unready.settings = unready.settings with { Enabled = true };
        unready.ApplyStatus(new(true, true, "running", view with { Mcp = mcp with { EndpointReady = false } }));
        int beforeReady = unready.AutomaticClientChecks;
        // The same module counts a start once the endpoint is ready, so the zero above is the readiness gate, not a fixture
        // that could never start one. (No host is attached, so the check itself stops at once: Enable AgentBroker first.)
        unready.ApplyStatus(new(true, true, "running", view));
        check(beforeReady == 0 && unready.AutomaticClientChecks == 1,
            "CLIENTS_AUTO_CHECK_WAITS_FOR_READY: no client check starts before the endpoint is ready, and one starts once it is");
        // Codex's review of 6655df48: a settings restart clears the verdicts; a standby companion that reconnects to the same
        // endpoint (no ownership or endpoint change, so no clientEpoch bump) must still check again by itself.
        string standbyDirectory = Path.Combine(Path.GetTempPath(), "agentbroker-client-autocheck-standby-synthetic");
        var standbyHost = new TestHost();
        standbyHost.UseStorage(Id, new TestStorage(standbyDirectory));
        standbyHost.SettingsFor(Id).Set("enabled", "true");
        var standby = new AgentBrokerModule(new StatusControl { Response = new(true, "ok", view) }, new TestSupervisor { View = view })
            { ClientSetup = new(new ClientSetupCommand(new(0, "{}", ""))), AutoCheckClients = true };
        try
        {
            standby.Init(standbyHost);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            bool Checked(int count) => standby.snapshot is not null && standby.AutomaticClientChecks == count && !standby.clientCheckOpen &&
                standby.claudeInspection is not null && standby.codexInspection is not null;
            while (!Checked(1) && watch.Elapsed < TimeSpan.FromSeconds(5)) { dispatcher.Drain(); Thread.Sleep(5); }
            bool first = Checked(1) && !standby.ownsWorker;
            standby.Restart();
            watch.Restart();
            while (!Checked(2) && watch.Elapsed < TimeSpan.FromSeconds(5)) { dispatcher.Drain(); Thread.Sleep(5); }
            dispatcher.Drain();
            check(first && Checked(2) && !standby.ownsWorker,
                "CLIENTS_AUTO_CHECK_AFTER_RESTART: a settings restart on the same standby endpoint checks client setup again");
        }
        finally { standby.Shutdown(); }
        // Codex 4213: a Connect that finishes while the automatic check is open still runs its own follow-up check.
        string connectDirectory = Path.Combine(Path.GetTempPath(), "agentbroker-client-autocheck-connect-synthetic");
        var connectHost = new TestHost();
        connectHost.UseStorage(Id, new TestStorage(connectDirectory));
        connectHost.SettingsFor(Id).Set("enabled", "true");
        string codexEntry = "{\"enabled\":true,\"transport\":{\"type\":\"stdio\",\"command\":" +
            System.Text.Json.JsonSerializer.Serialize(WorkerExecutable()) + ",\"args\":[\"--mcp-stdio\",\"--data\"," +
            System.Text.Json.JsonSerializer.Serialize(connectDirectory) + "]}}";
        var held = new ClientSetupCommand(new(0, codexEntry, "")) { DelayCall = 1 };
        var connecting = new AgentBrokerModule(new StatusControl { Response = new(true, "ok", view) }, new StatusSupervisor(view))
            { ClientSetup = new(held), AutoCheckClients = true };
        try
        {
            connecting.Init(connectHost);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!(connecting.AutomaticClientChecks == 1 && held.Calls == 1) && watch.Elapsed < TimeSpan.FromSeconds(5)) { dispatcher.Drain(); Thread.Sleep(5); }
            bool automaticHeld = connecting.AutomaticClientChecks == 1 && held.Calls == 1 && connecting.clientCheckOpen;
            Task<string> connect = connecting.ConnectAndCheckAsync("codex");
            watch.Restart();
            // Connect's configure step makes its own call(s); then the follow-up either waits (fixed) or returns at once.
            while (held.Calls < 2 && watch.Elapsed < TimeSpan.FromSeconds(5)) { dispatcher.Drain(); Thread.Sleep(5); }
            watch.Restart();
            while (watch.Elapsed < TimeSpan.FromMilliseconds(300)) { dispatcher.Drain(); Thread.Sleep(5); }
            int beforeRelease = held.Calls;
            held.Completion.SetResult(held.Result);
            watch.Restart();
            while (!(connect.IsCompleted && !connecting.clientCheckOpen) && watch.Elapsed < TimeSpan.FromSeconds(5)) { dispatcher.Drain(); Thread.Sleep(5); }
            dispatcher.Drain();
            check(automaticHeld && connect.IsCompleted && held.Calls - beforeRelease == 2 && connecting.codexInspection is not null,
                "CLIENTS_CONNECT_WAITS_FOR_AUTOMATIC_CHECK: a Connect that finishes during the automatic check still runs its own follow-up check");
        }
        finally { connecting.Shutdown(); }
        // Codex 4216: a settings restart during that wait makes the Connect obsolete, and its follow-up launches nothing.
        string staleDirectory = Path.Combine(Path.GetTempPath(), "agentbroker-client-autocheck-stale-synthetic");
        var staleHost = new TestHost();
        staleHost.UseStorage(Id, new TestStorage(staleDirectory));
        staleHost.SettingsFor(Id).Set("enabled", "true");
        string staleEntry = "{\"enabled\":true,\"transport\":{\"type\":\"stdio\",\"command\":" +
            System.Text.Json.JsonSerializer.Serialize(WorkerExecutable()) + ",\"args\":[\"--mcp-stdio\",\"--data\"," +
            System.Text.Json.JsonSerializer.Serialize(staleDirectory) + "]}}";
        var staleHeld = new ClientSetupCommand(new(0, staleEntry, "")) { DelayCall = 1 };
        var stale = new AgentBrokerModule(new StatusControl { Response = new(true, "ok", view) }, new StatusSupervisor(view))
            { ClientSetup = new(staleHeld), AutoCheckClients = true };
        try
        {
            stale.Init(staleHost);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!(stale.AutomaticClientChecks == 1 && staleHeld.Calls == 1) && watch.Elapsed < TimeSpan.FromSeconds(5)) { dispatcher.Drain(); Thread.Sleep(5); }
            bool heldFirst = stale.AutomaticClientChecks == 1 && staleHeld.Calls == 1 && stale.clientCheckOpen;
            // No further automatic check after the restart, so every later call could only be this Connect's.
            stale.AutoCheckClients = false;
            Task<string> connect = stale.ConnectAndCheckAsync("codex");
            watch.Restart();
            while (staleHeld.Calls < 2 && watch.Elapsed < TimeSpan.FromSeconds(5)) { dispatcher.Drain(); Thread.Sleep(5); }
            watch.Restart();
            while (watch.Elapsed < TimeSpan.FromMilliseconds(300)) { dispatcher.Drain(); Thread.Sleep(5); }
            bool waiting = !connect.IsCompleted;
            stale.Restart();
            int beforeRelease = staleHeld.Calls;
            staleHeld.Completion.SetResult(staleHeld.Result);
            watch.Restart();
            while (!connect.IsCompleted && watch.Elapsed < TimeSpan.FromSeconds(5)) { dispatcher.Drain(); Thread.Sleep(5); }
            dispatcher.Drain();
            check(heldFirst && waiting && connect.IsCompleted && staleHeld.Calls == beforeRelease &&
                connect.Result.Contains("The broker connection changed while this action was running", StringComparison.Ordinal),
                "CLIENTS_CONNECT_STALE_AFTER_WAIT: a restart during Connect's wait leaves it obsolete with no follow-up command");
        }
        finally { stale.Shutdown(); }
        check(new AgentBrokerModule().AutoCheckClients && !new AgentBrokerModule(new StatusControl(), new StatusSupervisor(view)).AutoCheckClients,
            "CLIENTS_AUTO_CHECK_DEFAULT: the installed module checks by itself; a fixture does not unless it asks");
    }

    // Post-push audit U5 follow-up: Connect plans its vendor add from one connection probe. When the live worker moves to
    // another port while that probe, the vendor get or a refused first add is outstanding, no add may follow: for Claude it
    // would write the old address, and Codex's stdio add belongs to the old connection's setup. A move during a get
    // that finds an existing entry, or during Connect's own follow-up check, must not publish the obsolete result either, and
    // Check client setup stops at its probe the same way. Each hook runs inside the awaited call it names, so the order is
    // fixed, not raced.
    private static void RunClientConnectEpochChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        const string live = "http://127.0.0.1:7432/mcp";
        const string moved = "http://127.0.0.1:17432";
        string existingHttp = "{\"enabled\":true,\"transport\":{\"type\":\"streamable_http\",\"url\":\"" + live + "\"}}";
        foreach (var (client, boundary) in new[] { ("claude", "PROBE"), ("codex", "PROBE"), ("claude", "GET"), ("codex", "GET"),
            ("claude", "RETRY"), ("codex", "RESULT"), ("codex", "FOLLOWUP"), ("codex", "CHECK") })
        {
            var command = new HttpSetupCommand { Existing = boundary == "RESULT" ? existingHttp : null };
            var host = new TestHost();
            host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-client-connect-epoch-synthetic")));
            host.SettingsFor(Id).Set("enabled", "true");
            var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null,
                [], [], [], [], new Dictionary<string, string>());
            var supervisor = new MutableSupervisor(new WorkerStatus(true, true, "running", view));
            var control = new StatusControl { Response = new(true, "ok", Connection: new(live, null)) };
            var module = new AgentBrokerModule(control, supervisor) { ClientSetup = new(command) };
            try
            {
                module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
                void Move()
                {
                    var state = new WorkerStatus(true, true, "running", view with { LoopbackEndpoint = moved });
                    supervisor.State = state; module.ApplyStatus(state);
                }
                int gets = 0;
                switch (boundary)
                {
                    case "PROBE": case "CHECK": control.OnRequest = operation => { if (operation == "connection") Move(); }; break;
                    case "GET": case "RESULT": command.OnGet = Move; break;
                    case "FOLLOWUP": command.OnGet = () => { if (++gets == 2) Move(); }; break; // the follow-up check's own get
                    default:
                        command.AddResult = new(1, "", "Server URL " + live + " is not allowed by enterprise policy.");
                        command.OnAdd = Move;
                        break;
                }
                Task<string> action = boundary == "CHECK" ? module.CheckClientSetupAsync(client) : module.ConnectAndCheckAsync(client);
                Pump(() => action.IsCompleted, dispatcher);
                string result = action.GetAwaiter().GetResult();
                string[] verbs = command.Calls.Select(call => call[1]).ToArray();
                (string expected, string[] expectedVerbs, int probes, string purpose) = boundary switch
                {
                    "PROBE" => (ClientSetupCancelledBeforeCommand, Array.Empty<string>(), 1, "during its probe sends no add, runs no check and publishes nothing"),
                    "GET" => (AgentClientSetup.StaleSetupStopped, new[] { "get" }, 1, "during its get sends no add, runs no check and publishes nothing"),
                    "RETRY" => (AgentClientSetup.StaleRetryStopped, new[] { "get", "add" }, 1,
                        "during a policy-refused first add sends no further add, runs no check and publishes nothing"),
                    "RESULT" => (ObsoleteSetupResult("AgentBroker is already configured. Reconnect MCP or restart the client to load it."),
                        new[] { "get" }, 1, "during a get that finds an existing entry marks that result obsolete, runs no check and publishes nothing"),
                    "FOLLOWUP" => (ObsoleteSetupResult("AgentBroker MCP was added for this user. Reconnect MCP or restart the client to load its reply tools."),
                        new[] { "get", "add", "get" }, 2, "during its own follow-up check marks the add result obsolete and publishes nothing"),
                    _ => ("The client setup check was cancelled because the broker connection changed.", Array.Empty<string>(), 1,
                        "during its probe runs no vendor command and stores no verdict"),
                };
                check(result == expected && verbs.SequenceEqual(expectedVerbs) && module.snapshot?.LoopbackEndpoint == moved &&
                    control.Requests.Count(operation => operation == "connection") == probes && !module.clientSetupResults.ContainsKey(client) &&
                    module.Inspection(client) is null,
                    (boundary == "CHECK" ? "CLIENT_CHECK_EPOCH_PROBE_" : "CLIENT_CONNECT_EPOCH_" + boundary + "_") + client.ToUpperInvariant() +
                    (boundary == "CHECK" ? ": a Check client setup whose live worker moves " : ": a Connect whose live worker moves ") + purpose);
            }
            finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
        }
        // The stale-stop texts are the follow-up's user-facing claims, so their content is pinned, not only their identity:
        // before the first add only a read-only get has run; after a refused first add only "no further add" is claimed, and
        // no order between the refusal and the connection change is stated.
        string setupStop = AgentClientSetup.StaleSetupStopped, retryStop = AgentClientSetup.StaleRetryStopped;
        check(setupStop.Contains("No configuration was changed.", StringComparison.Ordinal) &&
            setupStop.Contains("choose Check client setup before retrying", StringComparison.Ordinal) &&
            retryStop.Contains("no further add was attempted", StringComparison.Ordinal) &&
            retryStop.Contains("Review the client's MCP settings", StringComparison.Ordinal) &&
            retryStop.Contains("choose Check client setup before retrying", StringComparison.Ordinal) &&
            !retryStop.Contains("No configuration was changed", StringComparison.Ordinal) &&
            !retryStop.Contains("after Claude Code refused", StringComparison.Ordinal),
            "CLIENT_CONNECT_STALE_STOP_WORDING: a stop before the first add says nothing changed; a stop after a refused add claims only that no further add was attempted, in no order");
    }

    // Post-push audit U5: a client verdict is matched against the live worker's endpoint, so it must not survive that worker
    // moving to another port or this companion's ownership changing, while the same endpoint seen again keeps it. The
    // supervisor reports whatever state the check last applied, so the background poll agrees with every step and cannot
    // clear a verdict on its own.
    private static void RunClientVerdictInvalidationChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        const string live = "http://127.0.0.1:7432/mcp";
        var command = new HttpSetupCommand { Existing = "{\"enabled\":true,\"transport\":{\"type\":\"streamable_http\",\"url\":\"" + live + "\"}}" };
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-client-verdict-synthetic")));
        host.SettingsFor(Id).Set("enabled", "true");
        var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null,
            [], [], [], [], new Dictionary<string, string>());
        var supervisor = new MutableSupervisor(new WorkerStatus(true, true, "running", view));
        var control = new StatusControl { Response = new(true, "ok", Connection: new(live, null)) };
        var module = new AgentBrokerModule(control, supervisor) { ClientSetup = new(command) };
        try
        {
            module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
            void Apply(WorkerStatus state) { supervisor.State = state; module.ApplyStatus(state); }
            void Inspect() { Task<string> action = module.CheckClientSetupAsync("codex"); Pump(() => action.IsCompleted, dispatcher); _ = action.GetAwaiter().GetResult(); }
            // Both clients' verdicts and a stored setup result: ApplyStatus keeps or drops all three together.
            bool Prime()
            {
                Task<string> action = module.CheckClientSetupAsync(); Pump(() => action.IsCompleted, dispatcher); _ = action.GetAwaiter().GetResult();
                module.clientSetupResults["claude"] = "SYNTHETIC_PRIOR_SETUP_RESULT";
                return module.codexInspection?.State == ClientConfiguration.Configured && module.claudeInspection is not null;
            }
            bool AllCleared() => module.codexInspection is null && module.claudeInspection is null && module.clientSetupResults.Count == 0;
            bool primed = Prime();
            Apply(new WorkerStatus(true, true, "running", view));
            check(primed && module.codexInspection?.State == ClientConfiguration.Configured && module.claudeInspection is not null &&
                module.clientSetupResults.ContainsKey("claude"),
                "CLIENT_VERDICT_SAME_ENDPOINT_KEPT: the same live endpoint seen again keeps both client verdicts and the setup result");
            Apply(new WorkerStatus(true, true, "running", view with { LoopbackEndpoint = "http://127.0.0.1:17432" }));
            check(AllCleared(),
                "CLIENT_VERDICT_ENDPOINT_CHANGE_CLEARED: a live endpoint on another port drops both client verdicts and the setup result");
            bool reinspected = Prime();
            Apply(new WorkerStatus(true, false, "attached_standby", view with { LoopbackEndpoint = "http://127.0.0.1:17432" }));
            check(reinspected && AllCleared(),
                "CLIENT_VERDICT_OWNERSHIP_CHANGE_CLEARED: a change of worker ownership on the same endpoint drops both client verdicts and the setup result");
            // In flight: the live worker moves while the vendor CLI answers the get (the hook runs inside it, so this is a
            // fixed order, not a race). The finished inspection belongs to the old worker and must not be stored.
            Inspect();
            bool freshVerdict = module.codexInspection?.State == ClientConfiguration.Configured;
            command.OnGet = () => Apply(new WorkerStatus(true, false, "attached_standby", view with { LoopbackEndpoint = "http://127.0.0.1:27432" }));
            Inspect();
            command.OnGet = null;
            check(freshVerdict && module.codexInspection is null,
                "CLIENT_VERDICT_INFLIGHT_DROPPED: a check whose live worker changes while it runs stores no verdict");
            // A status without a snapshot says nothing about the endpoint. On a standby, whose ownership it leaves unchanged, it
            // keeps every verdict, and the endpoint seen before it stays the one a later status is compared with. (For an owning
            // module a supervision retry reports OwnsWorker false, which the ownership clause treats as a change.)
            bool primedForGap = Prime();
            Apply(new WorkerStatus(false, false, "supervision_retry"));
            bool keptAcrossGap = module.codexInspection is not null && module.claudeInspection is not null && module.clientSetupResults.Count == 1;
            Apply(new WorkerStatus(true, false, "attached_standby", view with { LoopbackEndpoint = "http://127.0.0.1:37432" }));
            check(primedForGap && keptAcrossGap && AllCleared(),
                "CLIENT_VERDICT_ENDPOINT_CHANGE_ACROSS_GAP: on a standby, a status without a snapshot keeps the verdicts, and a later live endpoint on another port still drops them");
        }
        finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
    }

    private sealed class MutableSupervisor(WorkerStatus initial) : IWorkerSupervisor
    {
        internal volatile WorkerStatus State = initial;
        public Task<WorkerStatus> RefreshAsync(WorkerLaunch launch, CancellationToken token)
        { token.ThrowIfCancellationRequested(); return Task.FromResult(State); }
        public Task StopOwnedAsync(string directory, CancellationToken token) => Task.CompletedTask;
    }

    private static void RunClientLiveEndpointChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        const string live = "http://127.0.0.1:7432/mcp";
        const string stale = "http://127.0.0.1:17432/mcp";
        string directory = Path.Combine(Path.GetTempPath(), "agentbroker-client-live-port-synthetic");
        foreach (bool matchesLive in new[] { true, false })
        {
            string url = matchesLive ? live : stale;
            var command = new HttpSetupCommand { Existing = "{\"enabled\":true,\"transport\":{\"type\":\"streamable_http\",\"url\":\"" + url + "\"}}" };
            var host = new TestHost();
            host.UseStorage(Id, new TestStorage(directory)); host.SettingsFor(Id).Set("enabled", "true");
            host.SettingsFor(Id).Set("loopbackPort", "17432");
            var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null,
                [], [], [], [], new Dictionary<string, string>());
            var control = new StatusControl { Response = new(true, "ok", Connection: new(live, null)) };
            var module = new AgentBrokerModule(control, new StatusSupervisor(view)) { ClientSetup = new(command) };
            try
            {
                module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
                var expected = matchesLive ? ClientConfiguration.Configured : ClientConfiguration.DifferentEntry;
                string suffix = matchesLive ? "LIVE" : "STALE_SETTINGS";
                Task<string> action = module.CheckClientSetupAsync("codex"); Pump(() => action.IsCompleted, dispatcher);
                string inspected = action.GetAwaiter().GetResult();
                check(module.settings.LoopbackPort == 17432 && module.codexInspection?.State == expected &&
                    inspected.Contains(matchesLive ? "configured" : "needs review", StringComparison.Ordinal) &&
                    command.Calls.Count == 1 && command.Calls[0][1] == "get" &&
                    control.Requests.Count(item => item == "connection") == 1,
                    "CLIENT_HTTP_LIVE_PORT_CHECK_" + suffix + ": inspection uses the verified live port when stored settings differ");
                command.Calls.Clear(); control.Requests.Clear();
                action = module.ConnectAndCheckAsync("codex"); Pump(() => action.IsCompleted, dispatcher);
                string connected = action.GetAwaiter().GetResult();
                check(connected.Contains(matchesLive ? "already configured" : "Review it", StringComparison.Ordinal) &&
                    module.codexInspection?.State == expected && command.Calls.Count == 2 &&
                    command.Calls.All(call => call[1] == "get") && control.Requests.Count(item => item == "connection") == 2,
                    "CLIENT_HTTP_LIVE_PORT_CONNECT_" + suffix + ": Connect compares existing HTTP entries with the verified live port without replacing them");
            }
            finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
        }

        var absent = new HttpSetupCommand();
        var addHost = new TestHost();
        addHost.UseStorage(Id, new TestStorage(directory)); addHost.SettingsFor(Id).Set("enabled", "true");
        addHost.SettingsFor(Id).Set("loopbackPort", "17432");
        var addView = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null,
            [], [], [], [], new Dictionary<string, string>());
        var addModule = new AgentBrokerModule(new StatusControl { Response = new(true, "ok", Connection: new(live, null)) },
            new StatusSupervisor(addView)) { ClientSetup = new(absent) };
        try
        {
            addModule.Init(addHost); Pump(() => addModule.snapshot is not null, dispatcher);
            Task<string> action = addModule.ConnectAndCheckAsync("claude"); Pump(() => action.IsCompleted, dispatcher);
            string result = action.GetAwaiter().GetResult();
            string[][] additions = absent.Calls.Where(call => call[1] == "add").ToArray();
            check(result.Contains("was added", StringComparison.Ordinal) && additions.Length == 1 &&
                additions[0][^1] == live && !additions[0].Contains(stale) && addModule.settings.LoopbackPort == 17432,
                "CLIENT_HTTP_LIVE_PORT_CLAUDE_ADD: an absent Claude entry is added with the verified live URL rather than stale stored settings");
        }
        finally { addModule.Shutdown(); Pump(() => addModule.pending.IsCompleted, dispatcher); }
    }

    private static void RunClientConnectionCancellationChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        const string endpoint = "http://127.0.0.1:7432/mcp";
        const string privateDiagnostic = "SYNTHETIC_CONNECTION_CANCELLATION_PRIVATE_VALUE";
        foreach (string client in new[] { "claude", "codex" })
        foreach (string change in new[] { "restart", "shutdown", "cancel" })
        foreach (bool cancelledReply in new[] { false, true })
        {
            var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null,
                [], [], [], [], new Dictionary<string, string>());
            var host = new TestHost();
            host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-client-connection-synthetic")));
            host.SettingsFor(Id).Set("enabled", "true");
            var control = new ClientConnectionControl(new(true, "ok", Connection: new(endpoint, null)));
            var command = new ClientSetupCommand(new(0, privateDiagnostic, privateDiagnostic));
            var module = new AgentBrokerModule(control, new StatusSupervisor(view)) { ClientSetup = new(command) };
            Task<string>? action = null;
            try
            {
                module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
                int notifications = 0;
                host.OptionsPanes.Single().InfoChanged += () => notifications++;
                action = module.ConnectAndCheckAsync(client);
                Pump(() => control.Requests.Contains("connection"), dispatcher);
                if (change == "restart")
                {
                    if (!host.OptionsPanes.Single().Save(new Dictionary<string, string> { ["loopbackPort"] = "17432" }))
                        throw new InvalidOperationException("Synthetic connection-probe settings change was not applied.");
                    Pump(() => module.snapshot is not null, dispatcher);
                }
                else if (change == "shutdown") module.Shutdown();
                else module.run!.Cancel();
                int beforeCompletion = notifications;
                if (cancelledReply) control.Completion.SetException(new OperationCanceledException(privateDiagnostic));
                else control.Completion.SetResult(control.Response);
                Pump(() => action.IsCompleted, dispatcher);
                string result = action.GetAwaiter().GetResult();
                check(result.Split("broker connection changed", StringSplitOptions.None).Length == 2 &&
                    result.Contains("before a client command started", StringComparison.Ordinal) &&
                    result.Contains("Check client setup before retrying", StringComparison.Ordinal) &&
                    !result.Contains(privateDiagnostic, StringComparison.Ordinal) && command.Calls == 0 &&
                    module.clientSetupResults.Count == 0 && module.claudeInspection is null && module.codexInspection is null &&
                    notifications == beforeCompletion,
                    "CLIENT_SETUP_CONNECTION_CANCELLED_" + client.ToUpperInvariant() + "_" + change.ToUpperInvariant() +
                    (cancelledReply ? "_CANCELLED_REPLY" : "_LATE_REPLY") +
                    ": cancellation before client setup gives one connection-change explanation, no vendor call and no cached client state");
            }
            finally
            {
                control.Completion.TrySetCanceled();
                if (action is not null) Pump(() => action.IsCompleted, dispatcher);
                module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher);
            }
        }
    }

    private sealed class ClientConnectionControl(ControlResponse response) : IBrokerControlClient
    {
        internal ControlResponse Response { get; } = response;
        internal List<string> Requests { get; } = [];
        internal TaskCompletionSource<ControlResponse> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ControlResponse> SendAsync(string directory, ControlRequest request, CancellationToken token, int? requiredServerPid = null)
        {
            token.ThrowIfCancellationRequested(); Requests.Add(request.Operation);
            return request.Operation == "connection" ? Completion.Task : Task.FromResult(Response);
        }
    }

    private static void RunClientAddCompletionChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        const string endpoint = "http://127.0.0.1:7432/mcp";
        const string privateDiagnostic = "SYNTHETIC_ADD_COMPLETION_PRIVATE_VALUE";
        foreach (bool cancelled in new[] { false, true })
        {
            var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null,
                [], [], [], [], new Dictionary<string, string>());
            var host = new TestHost();
            host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-add-completion-synthetic")));
            host.SettingsFor(Id).Set("enabled", "true");
            var command = new AddCompletionCommand(privateDiagnostic);
            var control = new StatusControl { Response = new(true, "ok", view, Connection: new(endpoint, null)) };
            var module = new AgentBrokerModule(control, new StatusSupervisor(view)) { ClientSetup = new(command) };
            Task<string>? action = null;
            try
            {
                module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
                var pane = host.OptionsPanes.Single();
                int notifications = 0;
                pane.InfoChanged += () => notifications++;
                action = pane.Actions.Single(item => item.Label == "Connect Claude MCP").InvokeAsync();
                Pump(() => command.Calls.Count == 2 && command.Calls[1][1] == "add", dispatcher);
                if (!pane.Save(new Dictionary<string, string> { ["loopbackPort"] = "17432" }))
                    throw new InvalidOperationException("Synthetic port change was not applied.");
                Pump(() => module.snapshot is not null, dispatcher);
                int beforeCompletion = notifications;
                command.CompleteAfterWrite(cancelled);
                Pump(() => action.IsCompleted, dispatcher);
                string result = action.GetAwaiter().GetResult();
                string expected = cancelled ? "Setup was cancelled or timed out. Check the client's MCP settings before retrying."
                    : "AgentBroker MCP was added for this user in Claude Code";
                check(result.StartsWith(expected, StringComparison.Ordinal) &&
                    result.Contains("broker connection changed", StringComparison.Ordinal) && result.Contains("Check client setup before retrying", StringComparison.Ordinal) &&
                    !result.Contains(privateDiagnostic, StringComparison.Ordinal) && command.Entries[AgentClientSetup.ServerName] == endpoint &&
                    command.Calls.Count == 2 && module.settings.LoopbackPort == 17432 && module.clientSetupResults.Count == 0 &&
                    module.claudeInspection is null && notifications == beforeCompletion,
                    cancelled ? "CLIENT_SETUP_ADD_UNCERTAIN_AFTER_CHANGE: a cancelled submitted add preserves its retry guidance without stale status or private diagnostics"
                        : "CLIENT_SETUP_ADD_SUCCESS_AFTER_CHANGE: a completed add preserves its outcome and recheck guidance without publishing into the new connection");
            }
            finally
            {
                command.Completion.TrySetCanceled();
                if (action is not null) Pump(() => action.IsCompleted, dispatcher);
                module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher);
            }
        }
    }

    private sealed class AddCompletionCommand(string diagnostic) : IAgentClientCommand
    {
        internal List<string[]> Calls { get; } = [];
        internal Dictionary<string, string> Entries { get; } = new(StringComparer.Ordinal);
        internal TaskCompletionSource<ClientCommandResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void CompleteAfterWrite(bool cancelled)
        {
            string[] add = Calls.Single(call => call[1] == "add");
            Entries[AgentClientSetup.ServerName] = add[^1];
            if (cancelled) Completion.SetException(new OperationCanceledException(diagnostic));
            else Completion.SetResult(new(0, diagnostic, diagnostic));
        }
        public Task<ClientCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Calls.Add(arguments.ToArray());
            if (arguments[1] == "add") return Completion.Task;
            return Task.FromResult(Entries.TryGetValue(AgentClientSetup.ServerName, out string? url)
                ? new ClientCommandResult(0, AgentClientSetup.ServerName + ":\n  Scope: User config\n  Status: √ Connected\n  Type: http\n  URL: " + url + "\n", diagnostic)
                : new ClientCommandResult(1, diagnostic, "No MCP server named " + AgentClientSetup.ServerName + " found."));
        }
    }

    private static void RunClientHttpSetupChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        const string endpoint = "http://127.0.0.1:7432/mcp";
        string directory = Path.Combine(Path.GetTempPath(), "agentbroker-client-http-synthetic");
        foreach (var sample in new[]
        {
            (Port: 7432, Url: endpoint, Fields: "\"enabled\":true", State: ClientConfiguration.Configured, Expected: "already configured", Label: "CLIENT_HTTP_SETUP_EXACT"),
            (Port: 7432, Url: "http://localhost:7432/mcp", Fields: "\"enabled\":true", State: ClientConfiguration.Configured, Expected: "already configured", Label: "CLIENT_HTTP_SETUP_LOCALHOST"),
            (Port: 17432, Url: "http://127.0.0.1:17432/mcp", Fields: "\"enabled\":true", State: ClientConfiguration.Configured, Expected: "already configured", Label: "CLIENT_HTTP_SETUP_CUSTOM_PORT"),
            (Port: 7432, Url: "http://127.0.0.1:7999/mcp", Fields: "\"enabled\":true", State: ClientConfiguration.DifferentEntry, Expected: "Review it", Label: "CLIENT_HTTP_SETUP_FOREIGN_PORT"),
            (Port: 7432, Url: "http://192.0.2.10:7432/mcp", Fields: "\"enabled\":true", State: ClientConfiguration.DifferentEntry, Expected: "Review it", Label: "CLIENT_HTTP_SETUP_REMOTE"),
            (Port: 7432, Url: endpoint, Fields: "\"enabled\":false", State: ClientConfiguration.Disabled, Expected: "disabled in Codex", Label: "CLIENT_HTTP_SETUP_DISABLED"),
            (Port: 7432, Url: endpoint, Fields: "\"enabled\":true,\"disabled_reason\":\"requirements\"", State: ClientConfiguration.PolicyBlocked, Expected: "policy owner", Label: "CLIENT_HTTP_SETUP_REQUIREMENTS")
        })
        {
            string json = "{" + sample.Fields + ",\"transport\":{\"type\":\"streamable_http\",\"url\":" + System.Text.Json.JsonSerializer.Serialize(sample.Url) + "}}";
            var command = new HttpSetupCommand { Existing = json };
            var host = new TestHost();
            host.UseStorage(Id, new TestStorage(directory)); host.SettingsFor(Id).Set("enabled", "true");
            host.SettingsFor(Id).Set("loopbackPort", sample.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:" + sample.Port, null,
                [], [], [], [], new Dictionary<string, string>());
            var module = new AgentBrokerModule(new StatusControl { Response = new(true, "ok", view,
                Connection: new("http://127.0.0.1:" + sample.Port + "/mcp", null)) }, new StatusSupervisor(view))
                { ClientSetup = new(command) };
            try
            {
                module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
                Task<string> action = module.ConnectAndCheckAsync("codex");
                Pump(() => action.IsCompleted, dispatcher);
                string result = action.GetAwaiter().GetResult();
                check(result.Contains(sample.Expected, StringComparison.Ordinal) && module.codexInspection?.State == sample.State &&
                    command.Calls.Count == 2 && command.Calls.All(call => call[1] == "get"),
                    sample.Label + ": the real connect action agrees with inspection and never replaces an existing HTTP entry");
            }
            finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
        }
        string worker = typeof(AgentBrokerModule).Assembly.Location;
        var absent = new HttpSetupCommand();
        string added = new AgentClientSetup(absent).ConfigureAsync("codex", worker, directory, CancellationToken.None,
            inspectionMcpEndpoint: endpoint).GetAwaiter().GetResult();
        check(added.Contains("was added", StringComparison.Ordinal) && absent.Calls.Count == 2 &&
            absent.Calls[1].SequenceEqual(new[] { "mcp", "add", AgentClientSetup.ServerName, "--", worker, "--mcp-stdio", "--data", directory }),
            "CLIENT_HTTP_SETUP_ADD_STAYS_STDIO: an inspection endpoint never changes Codex's add transport or typed arguments");
        foreach (var invalid in new[] { (Url: endpoint + "?private=synthetic", Label: "CLIENT_HTTP_SETUP_INVALID_QUERY"),
            (Url: "http://192.0.2.10:7432/mcp", Label: "CLIENT_HTTP_SETUP_INVALID_REMOTE") })
        {
            var invalidCommand = new HttpSetupCommand { Existing = "{\"transport\":{\"type\":\"streamable_http\",\"url\":" + System.Text.Json.JsonSerializer.Serialize(invalid.Url) + "}}" };
            string result = new AgentClientSetup(invalidCommand).ConfigureAsync("codex", worker, directory, CancellationToken.None,
                inspectionMcpEndpoint: invalid.Url).GetAwaiter().GetResult();
            check(result.Contains("invalid inspection MCP endpoint", StringComparison.Ordinal) && invalidCommand.Calls.Count == 0,
                invalid.Label + ": an untrusted inspection endpoint cannot bless an existing entry or invoke the CLI");
        }
    }

    private static void RunClientHttpConnectionChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        const string endpoint = "http://127.0.0.1:7432/mcp";
        const string privateToken = "SYNTHETIC_HTTP_CONNECTION_PRIVATE_TOKEN";
        foreach (var sample in new[]
        {
            (NoAuth: true, Connection: new LocalConnection(endpoint, null), Url: endpoint, State: ClientConfiguration.Configured, Expected: "already configured", Label: "TOKEN_FREE"),
            (NoAuth: false, Connection: new LocalConnection(endpoint, privateToken), Url: endpoint, State: ClientConfiguration.DifferentEntry, Expected: "Review it", Label: "TOKEN_REQUIRED"),
            (NoAuth: true, Connection: new LocalConnection(endpoint, privateToken), Url: endpoint, State: ClientConfiguration.DifferentEntry, Expected: "Review it", Label: "ACTUAL_TOKEN_REQUIRED"),
            // An unverifiable connection leaves a LOOPBACK entry unverified (its port could be the worker's)...
            (NoAuth: true, Connection: new LocalConnection("http://192.0.2.10:7432/mcp", null), Url: endpoint, State: ClientConfiguration.ConnectionUnverified, Expected: "Could not verify this HTTP entry", Label: "UNVERIFIED_CONNECTION"),
            // ...but an entry whose URL could never be this broker's stays a different entry needing review (post-push audit U7).
            (NoAuth: true, Connection: new LocalConnection("http://192.0.2.10:7432/mcp", null), Url: "http://192.0.2.10:7432/mcp", State: ClientConfiguration.DifferentEntry, Expected: "Review it", Label: "UNVERIFIED_CONNECTION_REMOTE_ENTRY")
        })
        {
            string existing = "{\"enabled\":true,\"transport\":{\"type\":\"streamable_http\",\"url\":" +
                System.Text.Json.JsonSerializer.Serialize(sample.Url) + "}}";
            var command = new HttpSetupCommand { Existing = existing };
            var host = new TestHost();
            host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-client-http-connection-synthetic")));
            host.SettingsFor(Id).Set("enabled", "true");
            host.SettingsFor(Id).Set("noAuthLoopback", sample.NoAuth ? "true" : "false");
            var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null,
                [], [], [], [], new Dictionary<string, string>(), Mcp: new(true, null, null, []));
            var control = new StatusControl { Response = new(true, "ok", Connection: sample.Connection) };
            var module = new AgentBrokerModule(control, new StatusSupervisor(view)) { ClientSetup = new(command) };
            try
            {
                module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
                Task<string> inspection = module.CheckClientSetupAsync("codex");
                Pump(() => inspection.IsCompleted, dispatcher);
                string inspected = inspection.GetAwaiter().GetResult();
                check(module.codexInspection?.State == sample.State && command.Calls.Count == 1 &&
                    command.Calls[0][1] == "get" && control.Requests.Count(item => item == "connection") == 1 &&
                    !inspected.Contains(privateToken, StringComparison.Ordinal),
                    "CLIENT_HTTP_CHECK_" + sample.Label + ": inspection recognizes HTTP only from a verified token-free live connection");
                if (sample.State == ClientConfiguration.DifferentEntry)
                {
                    string display = module.ClientDisplay("codex");
                    string[] trayLines = module.ClientStateLines("codex").ToArray();
                    check(inspected.Contains("needs review", StringComparison.Ordinal) &&
                        display.Contains("does not match this broker's supported connection", StringComparison.Ordinal) &&
                        trayLines.Any(line => line.Contains("not verified for this connection", StringComparison.Ordinal)) &&
                        !display.Contains("points elsewhere", StringComparison.Ordinal) &&
                        !display.Contains("does not point at this broker", StringComparison.Ordinal),
                        "CLIENT_HTTP_CHECK_" + sample.Label + "_WORDING: an incompatible entry needs review without falsely claiming its URL points elsewhere");
                }
                command.Calls.Clear(); control.Requests.Clear();
                Task<string> action = module.ConnectAndCheckAsync("codex");
                Pump(() => action.IsCompleted, dispatcher);
                string result = action.GetAwaiter().GetResult();
                check(result.Contains(sample.Expected, StringComparison.Ordinal) && module.codexInspection?.State == sample.State &&
                    command.Calls.Count == 2 && command.Calls.All(call => call[1] == "get") &&
                    control.Requests.Count(item => item == "connection") == 2 &&
                    !result.Contains(privateToken, StringComparison.Ordinal),
                    "CLIENT_HTTP_CONNECT_" + sample.Label + ": Connect preserves token-incompatible or unverified existing entries without claiming configured");
            }
            finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
        }
    }

    // Post-push audit of 1.10.2 (U7, Claude half): Claude's own report parser decides LoopbackUrl. With the connection probe
    // unavailable, a Claude HTTP entry whose URL could never be this broker's stays an entry needing review; only the canonical
    // loopback URLs (covered by the loop below) read as not verified. Check client setup only: Connect Claude stops at the
    // failed probe before any vendor command.
    private static void RunClaudeRemoteEntryUnavailableCheck(Action<bool, string> check, TestDispatcher dispatcher, string directory,
        string privateDiagnostic)
    {
        var command = new HttpSetupCommand
        {
            Existing = AgentClientSetup.ServerName + ":\n  Scope: User config\n  Status: √ Connected\n  Type: http\n  URL: http://192.0.2.10:7432/mcp\n"
        };
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(directory)); host.SettingsFor(Id).Set("enabled", "true");
        var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null,
            [], [], [], [], new Dictionary<string, string>(), Mcp: new(true, null, null, []));
        var control = new StatusControl { Failure = new IOException(privateDiagnostic) };
        var module = new AgentBrokerModule(control, new StatusSupervisor(view)) { ClientSetup = new(command) };
        try
        {
            module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
            Task<string> action = module.CheckClientSetupAsync("claude");
            Pump(() => action.IsCompleted, dispatcher);
            string result = action.GetAwaiter().GetResult();
            string display = module.ClientDisplay("claude");
            var tray = module.ClientTrayItems().Single(item => item.Label.StartsWith(ClientName("claude") + ":", StringComparison.Ordinal));
            check(module.Inspection("claude")?.State == ClientConfiguration.DifferentEntry && command.Calls.Count == 1 &&
                command.Calls[0][1] == "get" && control.Requests.Count(item => item == "connection") == 1 &&
                display.Contains("needs review", StringComparison.Ordinal) && !display.Contains("could not be verified", StringComparison.Ordinal) &&
                !result.Contains("HTTP entry not verified", StringComparison.Ordinal) && !display.Contains(privateDiagnostic, StringComparison.Ordinal) &&
                !tray.BuildChildren!().Any(item => item.Label.Contains("HTTP entry not verified", StringComparison.Ordinal)),
                "CLIENT_CONNECTION_UNAVAILABLE_CLAUDE_HTTP_REMOTE_ENTRY: an unavailable probe leaves a Claude HTTP entry whose URL could never be this broker's needing review, not unverified");
        }
        finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
    }

    private static void RunClientUnavailableConnectionChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        const string endpoint = "http://127.0.0.1:7432/mcp";
        const string privateDiagnostic = "SYNTHETIC_UNAVAILABLE_CONNECTION_PRIVATE_VALUE";
        string directory = Path.Combine(Path.GetTempPath(), "agentbroker-client-unavailable-synthetic");
        RunClaudeRemoteEntryUnavailableCheck(check, dispatcher, directory, privateDiagnostic);
        foreach (string client in new[] { "claude", "codex" })
        foreach (string transport in new[] { "http", "stdio" })
        foreach (string failure in new[] { "FAULT", "NEGATIVE", "MISSING", "INVALID" })
        {
            string worker = WorkerExecutable();
            string existing = client == "claude"
                ? AgentClientSetup.ServerName + ":\n  Scope: User config\n  Status: √ Connected\n  Type: " + transport + "\n" +
                    (transport == "http" ? "  URL: " + endpoint + "\n" : "  Command: " + worker + "\n  Args: --mcp-stdio --data " + directory + "\n")
                : "{\"enabled\":true,\"transport\":" + (transport == "http"
                    ? "{\"type\":\"streamable_http\",\"url\":\"" + endpoint + "\"}}"
                    : "{\"type\":\"stdio\",\"command\":" + System.Text.Json.JsonSerializer.Serialize(worker) +
                        ",\"args\":[\"--mcp-stdio\",\"--data\"," + System.Text.Json.JsonSerializer.Serialize(directory) + "]}}");
            var command = new HttpSetupCommand { Existing = existing };
            var host = new TestHost();
            host.UseStorage(Id, new TestStorage(directory)); host.SettingsFor(Id).Set("enabled", "true");
            var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null,
                [], [], [], [], new Dictionary<string, string>(), Mcp: new(true, null, null, []));
            var control = new StatusControl
            {
                Failure = failure == "FAULT" ? new IOException(privateDiagnostic) : null,
                Response = failure switch
                {
                    "NEGATIVE" => new(false, privateDiagnostic, Connection: new(endpoint, null)),
                    "INVALID" => new(true, "ok", Connection: new("http://192.0.2.10:7432/mcp", null)),
                    _ => new(true, "ok")
                }
            };
            var module = new AgentBrokerModule(control, new StatusSupervisor(view)) { ClientSetup = new(command) };
            try
            {
                module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
                string statusBefore = host.OptionsPanes.Single().Load()["status"];
                Task<string> action = module.CheckClientSetupAsync(client);
                Pump(() => action.IsCompleted, dispatcher);
                string result = action.GetAwaiter().GetResult();
                string display = module.ClientDisplay(client);
                var tray = module.ClientTrayItems().Single(item => item.Label.StartsWith(ClientName(client) + ":", StringComparison.Ordinal));
                var expected = transport == "http" ? ClientConfiguration.ConnectionUnverified : ClientConfiguration.Configured;
                // Post-push audit U6: the read-only probe's own failure is reported in the action's result, never as a module
                // status that says an action failed.
                if (transport == "http" && failure == "FAULT")
                    check(host.OptionsPanes.Single().Load()["status"] == statusBefore &&
                        !statusBefore.Contains("could not apply", StringComparison.Ordinal),
                        "CLIENT_CONNECTION_PROBE_STATUS_KEPT_" + client.ToUpperInvariant() +
                        ": a failed connection probe from Check client setup leaves the module status unchanged");
                check(module.Inspection(client)?.State == expected && command.Calls.Count == 1 && command.Calls[0][1] == "get" &&
                    control.Requests.Count(item => item == "connection") == 1 &&
                    !display.Contains(privateDiagnostic, StringComparison.Ordinal) &&
                    (transport != "http" || result.Contains("HTTP entry not verified", StringComparison.Ordinal) &&
                        display.Contains("could not be verified", StringComparison.Ordinal) &&
                        !display.Contains("does not match", StringComparison.Ordinal) && !display.Contains("needs review", StringComparison.Ordinal) &&
                        tray.BuildChildren!().Any(item => item.Label.Contains("HTTP entry not verified", StringComparison.Ordinal))),
                    "CLIENT_CONNECTION_UNAVAILABLE_" + client.ToUpperInvariant() + "_" + transport.ToUpperInvariant() + "_" + failure +
                    ": an unavailable broker probe leaves HTTP unverified while exact stdio stays configured in pane and tray");
                if (client == "codex" && transport == "http")
                {
                    command.Calls.Clear(); control.Requests.Clear();
                    action = module.ConnectAndCheckAsync(client); Pump(() => action.IsCompleted, dispatcher);
                    string connected = action.GetAwaiter().GetResult();
                    check(connected.StartsWith("Could not verify this HTTP entry", StringComparison.Ordinal) &&
                        module.codexInspection?.State == ClientConfiguration.ConnectionUnverified && command.Calls.Count == 2 &&
                        command.Calls.All(call => call[1] == "get") && !connected.Contains(privateDiagnostic, StringComparison.Ordinal),
                        "CLIENT_CONNECTION_UNAVAILABLE_CODEX_CONNECT_" + failure + ": Connect preserves an existing HTTP entry with unverified guidance");
                    if (failure == "FAULT")
                        check(host.OptionsPanes.Single().Load()["status"] == statusBefore,
                            "CLIENT_CONNECTION_PROBE_STATUS_KEPT_CODEX_CONNECT: a failed connection probe from Connect leaves the module status unchanged");
                }
                control.Failure = null; control.Response = new(true, "ok", Connection: new(endpoint, null));
                action = module.CheckClientSetupAsync(client); Pump(() => action.IsCompleted, dispatcher);
                check(module.Inspection(client)?.State == ClientConfiguration.Configured &&
                    !module.ClientDisplay(client).Contains("HTTP entry not verified", StringComparison.Ordinal),
                    "CLIENT_CONNECTION_AVAILABLE_AGAIN_" + client.ToUpperInvariant() + "_" + transport.ToUpperInvariant() + "_" + failure +
                    ": a fresh verified check replaces an unavailable result without a module restart");
            }
            finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
        }
    }

    private static void RunClientPreHelperOutcomeChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        const string endpoint = "http://127.0.0.1:7432/mcp";
        const string privateDiagnostic = "SYNTHETIC_PREHELPER_CONNECTION_PRIVATE_VALUE";
        foreach (string failure in new[] { "NEGATIVE", "FAULT", "MISSING", "INVALID" })
        {
            var host = new TestHost();
            host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-client-prehelper-synthetic")));
            host.SettingsFor(Id).Set("enabled", "true");
            var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null,
                [], [], [], [], new Dictionary<string, string>());
            var control = new StatusControl { Response = new(true, "ok", Connection: new(endpoint, null)) };
            var command = new HttpSetupCommand();
            var module = new AgentBrokerModule(control, new StatusSupervisor(view)) { ClientSetup = new(command) };
            try
            {
                module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
                Task<string> inspection = module.CheckClientSetupAsync("claude"); Pump(() => inspection.IsCompleted, dispatcher);
                if (module.claudeInspection?.State != ClientConfiguration.Absent) throw new InvalidOperationException("Synthetic tray Connect action was not exposed.");
                module.clientSetupResults["claude"] = "Earlier setup guidance.";
                command.Calls.Clear(); control.Requests.Clear();
                control.Failure = failure == "FAULT" ? new IOException(privateDiagnostic) : null;
                control.Response = failure switch
                {
                    "NEGATIVE" => new(false, privateDiagnostic, Connection: new(endpoint, null)),
                    "INVALID" => new(true, "ok", Connection: new("http://192.0.2.10:7432/mcp", null)),
                    _ => new(true, "ok")
                };
                int outcomeNotifications = 0;
                host.OptionsPanes.Single().InfoChanged += () =>
                {
                    if (module.clientSetupResults.TryGetValue("claude", out string? published) &&
                        published.StartsWith("Could not verify the broker connection.", StringComparison.Ordinal)) outcomeNotifications++;
                };
                var tray = module.ClientTrayItems().Single(item => item.Label.StartsWith("Claude Code:", StringComparison.Ordinal));
                // These already-completed fake responses finish the async action before Click returns.
                tray.BuildChildren!().Single(item => item.Label == "Connect Claude MCP").Click!.Invoke();
                check(module.clientSetupResults.TryGetValue("claude", out string? result) &&
                    result.StartsWith("Could not verify the broker connection.", StringComparison.Ordinal) &&
                    !result.Contains("broker connection changed", StringComparison.Ordinal) && !result.Contains(privateDiagnostic, StringComparison.Ordinal) &&
                    module.ClientDisplay("claude").Contains("Last setup action: " + result, StringComparison.Ordinal) &&
                    tray.BuildChildren!().Any(item => item.Label.StartsWith("Last setup action: Could not verify", StringComparison.Ordinal)) &&
                    outcomeNotifications == 1 && command.Calls.Count == 0 && control.Requests.SequenceEqual(new[] { "connection" }) &&
                    module.claudeInspection.State == ClientConfiguration.Absent,
                    "CLIENT_SETUP_PREHELPER_CURRENT_" + failure + ": a tray Connect failure replaces stale guidance and notifies without any vendor command");
            }
            finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
        }
    }

    private sealed class HttpSetupCommand : IAgentClientCommand
    {
        internal string? Existing;
        // Runs inside a "get" or an "add", before it answers: lets a check change module state while that command is in flight.
        internal Action? OnGet, OnAdd;
        // What every "add" answers; null is success.
        internal ClientCommandResult? AddResult;
        internal List<string[]> Calls { get; } = [];
        public Task<ClientCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Calls.Add(arguments.ToArray());
            if (arguments[1] == "get") OnGet?.Invoke();
            if (arguments[1] == "add") OnAdd?.Invoke();
            return Task.FromResult(arguments[1] == "get"
                ? Existing is null ? new ClientCommandResult(1, "", "No MCP server named " + AgentClientSetup.ServerName + " found.") : new(0, Existing, "")
                : AddResult ?? new ClientCommandResult(0, "", ""));
        }
    }

    private sealed class ClientSetupCommand(ClientCommandResult result) : IAgentClientCommand
    {
        internal ClientCommandResult Result { get; } = result;
        internal int Calls;
        internal int DelayCall;
        internal TaskCompletionSource<ClientCommandResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ClientCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Calls++;
            return Calls == DelayCall ? Completion.Task : Task.FromResult(Result);
        }
    }
}
