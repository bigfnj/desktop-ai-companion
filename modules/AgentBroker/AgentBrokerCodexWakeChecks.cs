using System.Diagnostics;
using AgentBroker.Protocol;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

// Lane 1109-q round 2 (AgentBroker 1.10.9): the queued-wake switch, the Codex client's lines, the owner's pick list and the
// result text of the two grant actions. Pure module checks over synthetic snapshots; no worker, no pipe, no Codex.
public sealed partial class AgentBrokerModule
{
    private static void RunCodexWakeChecks(Action<bool, string> check)
    {
        // D5: off by default, never opted in by the retired switches, and sent to the worker only when on.
        var defaults = BrokerSettings.Read(new TestHost().SettingsFor(Id));
        var upgradeHost = new TestHost();
        upgradeHost.SettingsFor(Id).Set("codexPeerMessages", "true");
        upgradeHost.SettingsFor(Id).Set("codexUpdateTolerantDelivery", "true");
        var upgraded = BrokerSettings.Read(upgradeHost.SettingsFor(Id));
        string[] Launch(BrokerSettings value)
        {
            var start = new ProcessStartInfo();
            WorkerSupervisor.AddArguments(start, new("worker.exe", @"C:\synthetic-data", value, 1, 1));
            return start.ArgumentList.ToArray();
        }
        check(!defaults.CodexQueueWake && defaults.Values()["codexQueueWake"] == "false" && !Launch(defaults).Contains("--codex-queue-wake"),
            "CODEX_QUEUE_WAKE_DEFAULT_OFF: queued Codex wake defaults off and its flag is absent from the worker launch");
        check(upgraded.CodexPeerMessages && !upgraded.CodexQueueWake && !Launch(upgraded).Contains("--codex-queue-wake"),
            "CODEX_QUEUE_WAKE_UPGRADE_STAYS_OFF: an upgrade with the retired Codex wake switch on does not opt in");
        check(BrokerSettings.TryEdit(defaults, new Dictionary<string, string> { ["codexQueueWake"] = "true" }, out var on) && on.CodexQueueWake &&
            on.Values()["codexQueueWake"] == "true" && Launch(on).SkipWhile(argument => argument != "--codex-queue-wake").Take(2).SequenceEqual(["--codex-queue-wake", "true"]),
            "CODEX_QUEUE_WAKE_FLAG_WHEN_ON: turning it on saves it and passes --codex-queue-wake true to the worker");

        // The Codex client's lines: the three facts, the desktop note, both administrator lines, both restart lines.
        DateTimeOffset now = new(2026, 11, 28, 20, 0, 0, TimeSpan.Zero);
        var wakeable = new SessionView("codex:" + Guid.NewGuid().ToString("D"), Guid.NewGuid(), "Codex (VS Code) 1", "codex-native", "Unknown", true, true, false, false);
        var readOnly = new SessionView("codex:" + Guid.NewGuid().ToString("D"), Guid.NewGuid(), "Codex (desktop) 2", "codex-native", "Unknown", true, false, false, false);
        AgentBrokerModule Module(CodexWakeView? wake)
        {
            var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic Codex wake", "http://127.0.0.1:7432", null, [], [], [], [wakeable, readOnly],
                new Dictionary<string, string>(), CodexWake: wake);
            return new AgentBrokerModule(new PaneControl(), new StatusSupervisor(view))
            {
                settings = new BrokerSettings(true, "Synthetic Codex wake", 7432, 7433, false, true, true, true, false, false) with { CodexQueueWake = true },
                snapshot = view, ownsWorker = true, McpNow = () => now
            };
        }
        CodexWakeRowView[] rows = [new(Guid.Parse(wakeable.SessionId[6..]), "vscode", 0, true), new(Guid.Parse(readOnly.SessionId[6..]), "desktop", 0, false)];
        var flagged = Module(new CodexWakeView(true, 1, rows, [], BridgeUnmatched: true, EngineUnmatched: true, GrantsUnavailable: false,
            Elevation: "worker_elevated", WorkerImageUnverified: true));
        string[] lines = flagged.ClientStateLines("codex").ToArray();
        string pane = flagged.ClientDisplay("codex");
        check(lines.Contains("\u2713 Codex: 2 open chats found; 1 can be woken by a queued notice; the rest read mail when they check.") &&
            lines.Contains(CodexDesktopLine) && lines.Contains(CodexElevatedLine) && !lines.Contains(CodexElevationUnknownLine) &&
            lines.Contains(CodexBridgeUnmatchedLine) && lines.Contains(CodexEngineUnmatchedLine) && lines.Contains(CodexWorkerImageLine) &&
            pane.Contains(CodexBridgeUnmatchedLine, StringComparison.Ordinal) && pane.Contains(CodexEngineUnmatchedLine, StringComparison.Ordinal) &&
            pane.Contains("wake 1/2", StringComparison.Ordinal),
            "CODEX_WAKE_PANE_LINES: the Codex lines keep discovery, reading and queued wake apart and name each cause the owner can act on");
        var unknown = Module(new CodexWakeView(true, 1, rows, [], false, false, false, "worker_elevation_unknown")).ClientStateLines("codex").ToArray();
        check(unknown.Contains(CodexElevationUnknownLine) && !unknown.Contains(CodexElevatedLine),
            "CODEX_WAKE_ELEVATION_LINES: worker_elevation_unknown has its own line, distinct from worker_elevated (A13, R3)");
        var cleared = Module(new CodexWakeView(true, 1, rows, [], false, false, false)).ClientStateLines("codex").ToArray();
        check(!cleared.Contains(CodexBridgeUnmatchedLine) && !cleared.Contains(CodexEngineUnmatchedLine) && !cleared.Contains(CodexWorkerImageLine) &&
            !cleared.Any(line => line.Contains("administrator", StringComparison.Ordinal)),
            "CODEX_WAKE_RESTART_LINES_CLEAR: with no cause reported now, no restart or administrator line is shown (A9)");

        // P1 (round 3): every discovered VS Code chat and every saved grant has its own choice naming its full identity: the
        // same thread in two former homes, two threads alike in eight digits, and grants past the 64th all stay reachable.
        var first = Guid.Parse("aaaaaaaa-1111-4111-8111-111111111111");
        var second = Guid.Parse("aaaaaaaa-2222-4222-8222-222222222222");
        var third = Guid.Parse("bbbbbbbb-3333-4333-8333-333333333333");
        var expires = new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero);
        Guid formerA = Guid.NewGuid(), formerB = Guid.NewGuid(), unsavedId = Guid.NewGuid(), liveGrant = Guid.NewGuid();
        var many = Enumerable.Range(0, 70).Select(_ => new CodexWakeGrantView(Guid.NewGuid(), 0, "owner", expires, Guid.NewGuid())).ToArray();
        var wide = new CodexWakeView(true, 2, [new(first, "vscode", 0, false), new(second, "vscode", 0, false), new(third, "vscode", 1, false),
            new(Guid.NewGuid(), "desktop", 0, false)],
            [new(first, -1, "owner", expires, formerA), new(first, -1, "owner", expires, formerB), new(second, 0, "owner", expires, liveGrant),
                new(third, 0, "revocation_not_saved", null, unsavedId), .. many], false, false, false);
        var choices = CodexWakeChoices(wide);
        CodexWakeOperation? Stop(CodexWakeGrantView grant) =>
            CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakeGrantChoice(grant) }, wide, grant: false, out _);
        var everyGrant = wide.Grants.Select(Stop).ToArray();
        check(choices.Count == 3 + wide.Grants.Length && choices.ContainsKey("VS Code chat " + first.ToString("D")) &&
            choices.ContainsKey("VS Code chat " + third.ToString("D") + ", additional home") &&
            everyGrant.Zip(wide.Grants).All(pair => pair.First is { Operation: "codex-wake-revoke-grant" } op && op.Id == pair.Second.GrantId),
            "CODEX_WAKE_CHOICES_DISTINCT: every discovered chat and every saved grant has its own choice, and Stop on a grant routes by its id (P1) " + choices.Count);

        // P4: a choice rendered from an older snapshot is resolved against the newest one; if its exact identity is gone, the
        // action does nothing and asks for Refresh status, even when another chat shares its first eight digits.
        var renderedA = new CodexWakeView(true, 1, [new(first, "vscode", 0, false)], [new(first, 0, "owner", expires, formerA)], false, false, false);
        var refreshedB = new CodexWakeView(true, 1, [new(second, "vscode", 0, false)], [new(second, 0, "owner", expires, liveGrant)], false, false, false);
        string rowA = CodexWakeChoices(renderedA).Keys.First(key => key.StartsWith(CodexWakeChatPrefix, StringComparison.Ordinal));
        string grantA = CodexWakeChoices(renderedA).Keys.First(key => !key.StartsWith(CodexWakeChatPrefix, StringComparison.Ordinal));
        var staleGrant = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = rowA }, refreshedB, grant: true, out string staleText);
        var staleStop = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = grantA }, refreshedB, grant: false, out _);
        var sameStillThere = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = rowA }, renderedA, grant: true, out _);
        check(staleGrant is null && staleStop is null && staleText == CodexWakeStaleChoice &&
            sameStillThere is { Operation: "codex-wake-grant", HomeIndex: 0 } && sameStillThere.Id == first,
            "CODEX_WAKE_STALE_CHOICE_REFUSED: a chat or grant choice whose identity left the newest snapshot does nothing, even beside a chat with the same prefix (P4)");

        var pastedUpper = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakePasteOption,
            ["codexWakeThreadId"] = " " + second.ToString("D").ToUpperInvariant() + " ", ["codexWakeHome"] = CodexWakeAdditionalHome }, wide, grant: true, out _);
        var badPaste = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakePasteOption, ["codexWakeThreadId"] = "aaaaaaaa" }, wide, grant: true, out string pasteRefusal);
        var nothing = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakeChooseOption }, wide, grant: true, out string chooseRefusal);
        var formerGrant = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakeGrantChoice(wide.Grants[0]) }, wide, grant: true, out string formerRefusal);
        check(pastedUpper is { Operation: "codex-wake-grant", HomeIndex: 1 } && pastedUpper.Id == second && badPaste is null && nothing is null &&
            formerGrant is null && formerRefusal == "That chat's Codex home is no longer set up here." &&
            pasteRefusal == "Paste the chat's thread ID: 36 characters with hyphens." && chooseRefusal == "Choose a chat, or paste its thread ID.",
            "CODEX_WAKE_CHOICE: a pasted thread ID names the chat and its home; a former home cannot be granted; anything else is refused with a reason");

        // R2 and P2: only a saved change reads as done; no answer after sending is an unknown outcome; the expiry is this home's.
        var otherHome = new DateTimeOffset(2026, 12, 1, 20, 0, 0, TimeSpan.Zero);
        var savedGrant = new ControlResponse(true, "ok", new BrokerSnapshot(Guid.NewGuid(), "x", "http://127.0.0.1:7432", null, [], [], [], [],
            new Dictionary<string, string>(), CodexWake: new CodexWakeView(true, 2, [], [new(first, 1, "owner", otherHome), new(first, 0, "owner", expires)], false, false, false)));
        string granted = CodexWakeResultText(savedGrant, grant: true, first, 0);
        check(granted == "Chat aaaaaaaa can be woken until " + expires.ToLocalTime().ToString("MMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture) + "." &&
            CodexWakeResultText(new(true, "ok"), grant: false, first, 0) == "Chat aaaaaaaa is no longer woken." &&
            CodexWakeResultText(new(false, "codex_wake_revoke_not_saved"), grant: false, first, 0) == "Stopped for now, but not saved: it may come back after a restart." &&
            CodexWakeResultText(new(false, "codex_wake_not_saved"), grant: true, first, 0) == "Not saved: the grant could not be written. Nothing changed." &&
            CodexWakeResultText(null, grant: true, first, 0) == "The broker did not answer, so the change may or may not have been made. Press Refresh status and check the list.",
            "CODEX_WAKE_RESULT_TEXT: a saved grant names its own home's expiry, a saved revocation says so, an unsaved change never reads as done, and no answer reads as unknown (R2, P2)");
        // P2 extra: a pending stop's Wake points to the retry; a status read after a lost reply says what happened.
        var pendingHome = new CodexWakeView(true, 1, [], [new(third, 0, "revocation_not_saved", null, unsavedId)], false, false, false);
        var pendingGrant = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakeGrantChoice(pendingHome.Grants[0]) },
            pendingHome, grant: true, out string pendingRefusal);
        var grantOp = new CodexWakeOperation("codex-wake-grant", first, 0, first, 0);
        var stopOp = new CodexWakeOperation("codex-wake-revoke-grant", liveGrant, null, second, 0);
        var afterGrant = new CodexWakeView(true, 1, [], [new(first, 1, "owner", otherHome), new(first, 0, "owner", expires)], false, false, false);
        var afterStop = new CodexWakeView(true, 1, [], [new(second, 0, "owner", expires, liveGrant)], false, false, false);
        string localExpiry = expires.ToLocalTime().ToString("MMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture);
        check(pendingGrant is null && pendingRefusal == CodexWakePendingStop &&
            CodexWakeRefreshedOutcome(afterGrant, grantOp, grant: true) == "No answer from the broker, but the refreshed list shows chat aaaaaaaa can be woken until " + localExpiry + "." &&
            CodexWakeRefreshedOutcome(new CodexWakeView(true, 1, [], [], false, false, false), grantOp, grant: true) == "No answer from the broker. The refreshed list shows no grant for chat aaaaaaaa." &&
            CodexWakeRefreshedOutcome(new CodexWakeView(true, 1, [], [], false, false, false), stopOp, grant: false) == "No answer from the broker, but the refreshed list shows chat aaaaaaaa is no longer woken." &&
            CodexWakeRefreshedOutcome(afterStop, stopOp, grant: false) == "No answer from the broker. The refreshed list still shows a grant for chat aaaaaaaa." &&
            CodexWakeRefreshedOutcome(null, stopOp, grant: false) is null,
            "CODEX_WAKE_LOST_REPLY_RESOLVED: a pending stop's Wake points to the retry, and after a lost reply the pane reports what the refreshed list shows, never an outcome it cannot see (P2, DOCS-AUDIT-1109)");
        // P2-b: an unreadable ledger proves nothing by absence; an automatic grant is reported as what is seen now.
        var unreadable = new CodexWakeView(true, 1, [], [], false, false, GrantsUnavailable: true);
        var unreadableWithPending = new CodexWakeView(true, 1, [], [new(second, 0, "revocation_not_saved", null, liveGrant)], false, false, GrantsUnavailable: true);
        var automaticOnly = new CodexWakeView(true, 1, [], [new(first, 0, "automatic", null, Guid.NewGuid())], false, false, false);
        check(CodexWakeRefreshedOutcome(unreadable, stopOp, grant: false) is null && CodexWakeRefreshedOutcome(unreadable, grantOp, grant: true) is null &&
            CodexWakeRefreshedOutcome(unreadableWithPending, stopOp, grant: false) == "Stopped for now, but not saved: it may come back after a restart." &&
            CodexWakeRefreshedOutcome(automaticOnly, grantOp, grant: true) == "No answer from the broker. The refreshed list shows only an automatic grant for chat aaaaaaaa, not yours.",
            "CODEX_WAKE_LOST_REPLY_LEDGER_SCOPED: with the grant ledger unreadable a missing entry stays unconfirmed, a pending stop still counts, and an automatic grant is named as such (P2-b)");
        check(CodexWorkerImageLine.Contains("Codex chats connected through it cannot enrol automatically", StringComparison.Ordinal),
            "CODEX_WAKE_WORKER_IMAGE_SCOPED: the worker-image line speaks of chats connected through the bridge only (P3)");

        var listed = Module(new CodexWakeView(true, 2, rows, [new(first, 0, "owner", expires), new(third, 1, "automatic")], false, false, false));
        check(listed.CodexWakeGrantsText() == "aaaaaaaa: until " + expires.ToLocalTime().ToString("MMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture) +
                "; bbbbbbbb (additional home): while its Codex runs." &&
            Module(new CodexWakeView(true, 1, rows, [], false, false, false)).CodexWakeGrantsText() == "None yet. Choose a chat, then " + CodexWakeGrantLabel + ".",
            "CODEX_WAKE_GRANTS_LIST: the pane lists each grant with its expiry or engine lifetime");

        // P7: with queued wake off by default, a healthy Codex client gives its count and that wake is off, with no warning,
        // in the pane and in the tray, and the Clients band stays folded.
        var off = Module(new CodexWakeView(false, 1, rows, [], false, false, false));
        off.settings = off.settings with { CodexQueueWake = false };
        off.codexInspection = new(ClientConfiguration.Configured, "user", "stdio", "unknown", 0, now);
        string[] offTray = off.ClientStateLines("codex").ToArray();
        string offPane = off.ClientDisplay("codex");
        const string offLine = "Codex: 2 open chats found; queued wake is off.";
        check(offTray.Contains(offLine) && offPane.Contains(offLine, StringComparison.Ordinal) &&
            offPane.Contains(" wake off", StringComparison.Ordinal) && !offPane.Contains("\u26A0 wake off", StringComparison.Ordinal) &&
            !offTray.Any(line => line.Contains("Native wake off", StringComparison.Ordinal) || line.Contains("Turn on " + CodexQueueWakeLabel, StringComparison.Ordinal)) &&
            !off.ClientStates("codex").Any(state => state.NeedsAttention && state.Line == offLine),
            "CODEX_WAKE_DEFAULT_OFF_PLAIN: a healthy Codex client with queued wake off says so without a warning, in the pane and the tray (P7)");
        check(!offPane.Contains("C wake off", StringComparison.Ordinal) && offPane.Split('\n')[0].Contains("\u00B7 wake off", StringComparison.Ordinal) &&
            !offTray.Contains(CodexSavedOnRunningOffLine) && !offTray.Contains(CodexSavedOffRunningOnLine),
            "CODEX_WAKE_DEFAULT_OFF_SUMMARY: the rendered summary shows the plain wake-off token, and with both switches off there is no mismatch line (P7)");

        // P8: the Codex state is the reporting worker's, and a short line says when the saved switch differs from it.
        var savedOffRunningOn = Module(new CodexWakeView(true, 1, rows, [], false, false, false));
        savedOffRunningOn.settings = savedOffRunningOn.settings with { CodexQueueWake = false };
        string[] onLines = savedOffRunningOn.ClientStateLines("codex").ToArray();
        var savedOnRunningOff = Module(null);
        string[] offLines = savedOnRunningOff.ClientStateLines("codex").ToArray();
        check(onLines.Contains("\u2713 Codex: 2 open chats found; 1 can be woken by a queued notice; the rest read mail when they check.") &&
            onLines.Contains(CodexSavedOffRunningOnLine) && savedOffRunningOn.CodexWakeGrantsText() != "Off." &&
            offLines.Contains("Codex: 2 open chats found; queued wake is off.") && offLines.Contains(CodexSavedOnRunningOffLine),
            "CODEX_WAKE_RUNNING_WORKER_STATE: the Codex line follows the running broker, and a short line says when the saved switch differs (P8)");
        // P8-b: with the saved switch off the chat list is still usable, so a grant the running broker holds can be stopped.
        var picker = Module(new CodexWakeView(true, 1, rows, [], false, false, false));
        picker.settings = picker.settings with { CodexQueueWake = false };
        check(picker.CodexWakeSchemaRows().Single(field => field.Id == "codexWakeChat").EnabledWhen is null or "",
            "CODEX_WAKE_PICKER_USABLE_WHEN_SAVED_OFF: the chat list does not depend on the saved switch, so a running grant can be stopped (P8-b)");
    }

    // P4 through the real pane action (round 3): render chat A, a background refresh replaces it with chat B that shares A's
    // first eight digits, then both buttons are pressed with the list as rendered. Positive witness first: while A is current,
    // the button sends exactly one operation, for A.
    private static void RunCodexWakeActionChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        DateTimeOffset now = new(2026, 11, 28, 20, 0, 0, TimeSpan.Zero);
        var a = Guid.Parse("cccccccc-1111-4111-8111-111111111111");
        var b = Guid.Parse("cccccccc-2222-4222-8222-222222222222");
        Guid grantA = Guid.NewGuid(), grantB = Guid.NewGuid();
        BrokerSnapshot Snapshot(Guid thread, Guid grantId) => new(Guid.NewGuid(), "Synthetic Codex wake actions", "http://127.0.0.1:7432", null,
            [], [], [], [], new Dictionary<string, string>(), CodexWake: new CodexWakeView(true, 1, [new(thread, "vscode", 0, true)],
                [new(thread, 0, "owner", now.AddDays(7), grantId)], false, false, false));
        var control = new PaneControl();
        var supervisor = new SwitchableSupervisor { View = Snapshot(a, grantA) };
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-codex-wake-actions-synthetic")));
        host.SettingsFor(Id).Set("enabled", "true");
        host.SettingsFor(Id).Set("codexQueueWake", "true");
        var module = new AgentBrokerModule(control, supervisor) { McpNow = () => now, ClientSetup = new(new TestClientCommand()) };
        string Run(PaneAction action, string choice)
        {
            var task = action.InvokeWithPendingAsync(new Dictionary<string, string> { ["codexWakeChat"] = choice });
            Pump(() => task.IsCompleted, dispatcher);
            return task.Result;
        }
        try
        {
            module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
            OptionsPane pane = host.OptionsPanes.Single();
            pane.Load();
            string[] options = pane.Schema.Single(field => field.Id == "codexWakeChat").Options;
            string rowA = options.Single(option => option == CodexWakeChatPrefix + a.ToString("D"));
            string grantChoiceA = options.Single(option => option.EndsWith(", id " + grantA.ToString("N"), StringComparison.Ordinal));
            var wake = pane.Actions.Single(action => action.Label == CodexWakeGrantLabel);
            var stop = pane.Actions.Single(action => action.Label == CodexWakeRevokeLabel);
            int Operations() => control.Requests.Count(request => request.Operation.StartsWith("codex-wake-", StringComparison.Ordinal));
            Run(wake, rowA);
            bool witness = Operations() == 1 && control.Requests.Last() is { Operation: "codex-wake-grant", HomeIndex: 0 } sent && sent.Id == a;
            supervisor.View = Snapshot(b, grantB);
            module.snapshot = supervisor.View;
            string staleWake = Run(wake, rowA);
            string staleStop = Run(stop, grantChoiceA);
            check(witness && Operations() == 1 && staleWake == CodexWakeStaleChoice && staleStop == CodexWakeStaleChoice,
                "CODEX_WAKE_STALE_BUTTON_NO_OPERATION: after a background refresh replaces a rendered chat with one sharing its prefix, neither button sends anything (P4)");
        }
        finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
    }

    // A status source whose answer the check can change, so a background refresh brings the newer snapshot, not the first one.
    private sealed class SwitchableSupervisor : IWorkerSupervisor
    {
        internal BrokerSnapshot? View;
        public Task<WorkerStatus> RefreshAsync(WorkerLaunch launch, CancellationToken token)
        { token.ThrowIfCancellationRequested(); return Task.FromResult(new WorkerStatus(true, true, "running", View)); }
        public Task StopOwnedAsync(string directory, CancellationToken token) => Task.CompletedTask;
    }
}
