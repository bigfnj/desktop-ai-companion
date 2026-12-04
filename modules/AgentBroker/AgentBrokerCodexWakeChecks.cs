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
        // Lane 1129-wake (the owner's decisions of 2026-11-29, reversing D5): both wake switches default on for fresh settings.
        string[] fresh = Launch(defaults);
        check(defaults.CodexQueueWake && defaults.ClaudePeerCredentials && defaults.Values()["codexQueueWake"] == "true" &&
            defaults.Values()["claudePeerCredentials"] == "true" &&
            fresh.SkipWhile(argument => argument != "--codex-queue-wake").Take(2).SequenceEqual(["--codex-queue-wake", "true"]) &&
            fresh.SkipWhile(argument => argument != "--claude-peer-credentials").Take(2).SequenceEqual(["--claude-peer-credentials", "true"]),
            "CODEX_QUEUE_WAKE_DEFAULT_ON: fresh settings wake Codex and Claude sessions and pass both flags on to the worker");
        check(upgraded.CodexPeerMessages && upgraded.CodexQueueWake,
            "CODEX_QUEUE_WAKE_UPGRADE_RETIRED_SWITCH: an upgrade with the retired Codex switch on reads the new default, on");
        // Lane 1129-wake, Codex review of draft 1 finding 3: no write at Init or on read. A saved false without the marker (1.10.9
        // saved every switch) READS as on; Claude's saved value stands; a read writes nothing.
        var legacy = new DiskSettings.Disk();
        legacy.Values["codexQueueWake"] = "false";
        legacy.Values["claudePeerCredentials"] = "false";
        var handleOne = legacy.Open();
        var readLegacy = BrokerSettings.Read(handleOne);
        check(readLegacy.CodexQueueWake && !readLegacy.ClaudePeerCredentials && handleOne.Sets == 0 && handleOne.Saves == 0 &&
            Launch(readLegacy).Contains("--codex-queue-wake"),
            "CODEX_WAKE_UPGRADE_READS_ON: an upgrader's saved Codex off without the marker reads on, Claude keeps its saved value, and reading writes nothing");
        // Two handles: the first read the legacy false; the owner then saves an explicit off through a second handle (with the
        // marker); a third handle reads off, and the first handle wrote nothing in between.
        var handleTwo = legacy.Open();
        bool savedOff = BrokerSettings.TryEdit(BrokerSettings.Read(handleTwo), new Dictionary<string, string> { ["codexQueueWake"] = "false" }, out var chosenOff);
        BrokerSettings.SetChoice(handleTwo, chosenOff);
        savedOff &= handleTwo.Save();
        var handleThree = BrokerSettings.Read(legacy.Open());
        check(savedOff && !handleThree.CodexQueueWake && handleOne.Saves == 0 && legacy.Values[BrokerSettings.WakeDefaultsMarker] == "1" &&
            !Launch(handleThree).Contains("--codex-queue-wake"),
            "CODEX_WAKE_UPGRADE_TWO_HANDLES: an explicit off saved through another handle stays off, and the handle that read the legacy value wrote nothing");
        // A failed explicit save changes nothing on disk, so the next start still reads on; an explicit off saved after it stays off.
        var failingDisk = new DiskSettings.Disk();
        failingDisk.Values["codexQueueWake"] = "false";
        var failing = failingDisk.Open();
        failingDisk.Fail = true;
        BrokerSettings.TryEdit(BrokerSettings.Read(failing), new Dictionary<string, string> { ["name"] = "Renamed" }, out var renamed);
        BrokerSettings.SetChoice(failing, renamed);
        bool failedSave = failing.Save();
        failingDisk.Fail = false;
        var restarted = failingDisk.Open();
        bool onAfterFailure = BrokerSettings.Read(restarted).CodexQueueWake;
        // An unrelated save that succeeds writes the migrated on with the marker, so the legacy false never comes back.
        BrokerSettings.TryEdit(BrokerSettings.Read(restarted), new Dictionary<string, string> { ["name"] = "Renamed again" }, out var renamedAgain);
        BrokerSettings.SetChoice(restarted, renamedAgain);
        bool renameSaved = restarted.Save();
        var afterRename = failingDisk.Open();
        bool onAfterRename = BrokerSettings.Read(afterRename).CodexQueueWake;
        BrokerSettings.TryEdit(BrokerSettings.Read(afterRename), new Dictionary<string, string> { ["codexQueueWake"] = "false" }, out var offAfter);
        BrokerSettings.SetChoice(afterRename, offAfter);
        bool offSaved = afterRename.Save();
        check(!failedSave && onAfterFailure && renameSaved && onAfterRename && offSaved && !BrokerSettings.Read(failingDisk.Open()).CodexQueueWake,
            "CODEX_WAKE_UPGRADE_SAVE_FAILS: after a failed save the next start still reads on, an unrelated save keeps it on, and an explicit off saved after it stays off");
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
        var flagged = Module(Current(true, 1, rows, [], BridgeUnmatched: true, EngineUnmatched: true, GrantsUnavailable: false,
            Elevation: "worker_elevated", WorkerImageUnverified: true));
        string[] lines = flagged.ClientStateLines("codex").ToArray();
        string pane = flagged.ClientDisplay("codex");
        check(lines.Contains("\u2713 Codex: 2 open chats found; 1 can be woken by a queued notice; the rest read mail when they check.") &&
            lines.Contains(CodexDesktopLine) && lines.Contains(CodexElevatedLine) && !lines.Contains(CodexElevationUnknownLine) &&
            lines.Contains(CodexBridgeUnmatchedLine) && lines.Contains(CodexEngineUnmatchedLine) && lines.Contains(CodexWorkerImageLine) &&
            pane.Contains(CodexBridgeUnmatchedLine, StringComparison.Ordinal) && pane.Contains(CodexEngineUnmatchedLine, StringComparison.Ordinal) &&
            pane.Contains("wake 1/2", StringComparison.Ordinal),
            "CODEX_WAKE_PANE_LINES: the Codex lines keep discovery, reading and queued wake apart and name each cause the owner can act on");
        var unknown = Module(Current(true, 1, rows, [], false, false, false, "worker_elevation_unknown")).ClientStateLines("codex").ToArray();
        check(unknown.Contains(CodexElevationUnknownLine) && !unknown.Contains(CodexElevatedLine),
            "CODEX_WAKE_ELEVATION_LINES: worker_elevation_unknown has its own line, distinct from worker_elevated (A13, R3)");
        var cleared = Module(Current(true, 1, rows, [], false, false, false)).ClientStateLines("codex").ToArray();
        check(!cleared.Contains(CodexBridgeUnmatchedLine) && !cleared.Contains(CodexEngineUnmatchedLine) && !cleared.Contains(CodexWorkerImageLine) &&
            !cleared.Any(line => line.Contains("administrator", StringComparison.Ordinal)),
            "CODEX_WAKE_RESTART_LINES_CLEAR: with no cause reported now, no restart or administrator line is shown (A9)");

        // The worker can repeat the note code when the complete counts exceed one description.
        const string firstSummary = "Not wakeable: check cancelled 1, unexpected check failure 1, check timed out 1, " +
            "file comparison denied 1, file comparison failed 1, file comparison unavailable 1, file comparison unsupported 1, " +
            "program file access denied 1, program file in use 1, program file not found 1, program file open failed 1.";
        const string secondSummary = "Not wakeable: program path not verified 1, process open failed 1, " +
            "process details unavailable 1, signature check failed 1, program not verified 1.";
        var mixed = Module(null);
        mixed.snapshot = mixed.snapshot! with
        {
            AdapterNotes = new Dictionary<string, string>
            {
                ["codex-native"] = "codex_wake_not_eligible: " + firstSummary + ControlProtocol.NoteSeparator +
                    "codex_wake_not_eligible: " + secondSummary
            }
        };
        var countLines = mixed.BuildOptions().Load()["codexClient"].Split('\n')
            .Where(line => line.Contains("Not wakeable:", StringComparison.Ordinal));
        check(countLines.SequenceEqual(["\u26A0 " + firstSummary, "\u26A0 " + secondSummary]),
            "CODEX_WAKE_PANE_REASON_COUNTS: Options displays both warning lines with each reason and count intact");

        // P1 (round 3): every discovered VS Code chat and every saved grant has its own choice naming its full identity: the
        // same thread in two former homes, two threads alike in eight digits, and grants past the 64th all stay reachable.
        var first = Guid.Parse("aaaaaaaa-1111-4111-8111-111111111111");
        var second = Guid.Parse("aaaaaaaa-2222-4222-8222-222222222222");
        var third = Guid.Parse("bbbbbbbb-3333-4333-8333-333333333333");
        var expires = new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero);
        Guid formerA = Guid.NewGuid(), formerB = Guid.NewGuid(), unsavedId = Guid.NewGuid(), liveGrant = Guid.NewGuid();
        var many = Enumerable.Range(0, 70).Select(_ => new CodexWakeGrantView(Guid.NewGuid(), 0, "stopped", null, Guid.NewGuid())).ToArray();
        var wide = Current(true, 2, [new(first, "vscode", 0, false), new(second, "vscode", 0, false), new(third, "vscode", 1, false),
            new(Guid.NewGuid(), "desktop", 0, false)],
            [new(first, -1, "stopped", null, formerA), new(first, -1, "stopped", null, formerB), new(second, 0, "stopped", null, liveGrant),
                new(third, 0, "revocation_not_saved", null, unsavedId), .. many], false, false, false);
        var choices = CodexWakeChoices(wide);
        CodexWakeOperation? Wake(CodexWakeGrantView grant) =>
            CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakeGrantChoice(grant) }, wide, grant: true, out _);
        var everyStop = wide.Grants.Select(Wake).ToArray();
        check(choices.Count == 3 + wide.Grants.Length && choices.ContainsKey("VS Code chat " + first.ToString("D")) &&
            choices.ContainsKey("VS Code chat " + third.ToString("D") + ", additional home") &&
            everyStop.Zip(wide.Grants).All(pair => pair.First is { Operation: "codex-wake-allow", HomeIndex: null } op && op.Id == pair.Second.GrantId),
            "CODEX_WAKE_CHOICES_DISTINCT: every discovered chat and every stop has its own choice, and Wake again on a stop routes by its id (P1) " + choices.Count);

        // P4: a choice rendered from an older snapshot is resolved against the newest one; if its exact identity is gone, the
        // action does nothing and asks for Refresh status, even when another chat shares its first eight digits.
        var renderedA = Current(true, 1, [new(first, "vscode", 0, false)], [new(first, 0, "stopped", null, formerA)], false, false, false);
        var refreshedB = Current(true, 1, [new(second, "vscode", 0, false)], [new(second, 0, "stopped", null, liveGrant)], false, false, false);
        string rowA = CodexWakeChoices(renderedA).Keys.First(key => key.StartsWith(CodexWakeChatPrefix, StringComparison.Ordinal));
        string grantA = CodexWakeChoices(renderedA).Keys.First(key => !key.StartsWith(CodexWakeChatPrefix, StringComparison.Ordinal));
        var staleGrant = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = rowA }, refreshedB, grant: true, out string staleText);
        var staleStop = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = grantA }, refreshedB, grant: true, out _);
        var sameStillThere = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = rowA }, renderedA, grant: false, out _);
        check(staleGrant is null && staleStop is null && staleText == CodexWakeStaleChoice &&
            sameStillThere is { Operation: CodexWakeControl.Stop, HomeIndex: 0 } && sameStillThere.Id == first,
            "CODEX_WAKE_STALE_CHOICE_REFUSED: a chat or grant choice whose identity left the newest snapshot does nothing, even beside a chat with the same prefix (P4)");

        var pastedUpper = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakePasteOption,
            ["codexWakeThreadId"] = " " + second.ToString("D").ToUpperInvariant() + " ", ["codexWakeHome"] = CodexWakeAdditionalHome }, wide, grant: false, out _);
        var pastedWake = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakePasteOption,
            ["codexWakeThreadId"] = second.ToString("D"), ["codexWakeHome"] = CodexWakeAdditionalHome }, wide, grant: true, out string pastedWakeRefusal);
        var rowWake = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakeChatPrefix + first.ToString("D") }, wide, grant: true, out string rowWakeRefusal);
        var badPaste = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakePasteOption, ["codexWakeThreadId"] = "aaaaaaaa" }, wide, grant: true, out string pasteRefusal);
        var nothing = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakeChooseOption }, wide, grant: true, out string chooseRefusal);
        var stoppedAgain = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakeGrantChoice(wide.Grants[0]) }, wide, grant: false, out string stoppedRefusal);
        check(pastedUpper is { Operation: CodexWakeControl.Stop, HomeIndex: 1 } && pastedUpper.Id == second && badPaste is null && nothing is null &&
            stoppedAgain is null && stoppedRefusal == CodexWakeAlreadyStopped && pastedWake is null && rowWake is null &&
            pastedWakeRefusal == CodexWakeChooseStopped && rowWakeRefusal == CodexWakeChooseStopped &&
            pasteRefusal == "Paste the chat's thread ID: 36 characters with hyphens." && chooseRefusal == "Choose a chat, or paste its thread ID.",
            "CODEX_WAKE_CHOICE: a pasted thread ID stops that chat in its home; wake again only names a listed stop by its id; anything else is refused with a reason");

        // R2 and P2: only a saved change reads as done; no answer after sending is an unknown outcome; the expiry is this home's.
        check(CodexWakeResultText(new(true, CodexWakeControl.Allowed), grant: true, first, 0) == "Chat aaaaaaaa can be woken again." &&
            CodexWakeResultText(new(true, CodexWakeControl.Stopped), grant: false, first, 0) == "Chat aaaaaaaa is no longer woken." &&
            CodexWakeResultText(new(false, "codex_wake_revoke_not_saved"), grant: false, first, 0) == "Stopped for now, but not saved: it may come back after a restart." &&
            CodexWakeResultText(new(false, "codex_wake_revoke_full"), grant: false, first, 0) == "Too many chats are stopped. Wake one again first." &&
            CodexWakeResultText(new(false, "codex_wake_not_saved"), grant: true, first, 0) == "Not saved: the chat is still stopped." &&
            CodexWakeResultText(null, grant: true, first, 0) == "The broker did not answer, so the change may or may not have been made. Press Refresh status and check the list.",
            "CODEX_WAKE_RESULT_TEXT: a saved wake-again or stop says so, a full stop list says what to do, an unsaved change never reads as done, and no answer reads as unknown (R2, P2)");
        // P2 extra: a pending stop's Wake points to the retry; a status read after a lost reply says what happened.
        var pendingHome = Current(true, 1, [], [new(third, 0, "revocation_not_saved", null, unsavedId)], false, false, false);
        var pendingStop = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakeGrantChoice(pendingHome.Grants[0]) },
            pendingHome, grant: false, out _);
        var allowOp = new CodexWakeOperation(CodexWakeControl.Allow, first, 0, first, 0);
        var stopOp = new CodexWakeOperation(CodexWakeControl.Stop, second, 0, second, 0);
        var stillStopped = Current(true, 1, [], [new(first, 1, "stopped", null, formerB), new(first, 0, "stopped", null, formerA)], false, false, false);
        var afterStop = Current(true, 1, [], [new(second, 0, "stopped", null, liveGrant)], false, false, false);
        var none = Current(true, 1, [], [], false, false, false);
        check(pendingStop is { Operation: CodexWakeControl.StopRetry } && pendingStop.Id == unsavedId &&
            CodexWakeRefreshedOutcome(stillStopped, allowOp, grant: true) == "No answer from the broker. The refreshed list still shows chat aaaaaaaa stopped." &&
            CodexWakeRefreshedOutcome(none, allowOp, grant: true) == "No answer from the broker, but the refreshed list shows chat aaaaaaaa is no longer stopped." &&
            CodexWakeRefreshedOutcome(none, stopOp, grant: false) == "No answer from the broker. The refreshed list does not show chat aaaaaaaa stopped." &&
            CodexWakeRefreshedOutcome(afterStop, stopOp, grant: false) == "No answer from the broker, but the refreshed list shows chat aaaaaaaa is stopped." &&
            CodexWakeRefreshedOutcome(null, stopOp, grant: false) is null,
            "CODEX_WAKE_LOST_REPLY_RESOLVED: a pending stop's Stop retries it by its id, and after a lost reply the pane reports what the refreshed list shows, never an outcome it cannot see (P2, DOCS-AUDIT-1109)");
        // P2-b: an unreadable ledger proves nothing by absence; an automatic grant is reported as what is seen now.
        var unreadable = Current(true, 1, [], [], false, false, GrantsUnavailable: true);
        var unreadableWithPending = Current(true, 1, [], [new(second, 0, "revocation_not_saved", null, liveGrant)], false, false, GrantsUnavailable: true);
        check(CodexWakeRefreshedOutcome(unreadable, stopOp, grant: false) is null && CodexWakeRefreshedOutcome(unreadable, allowOp, grant: true) is null &&
            CodexWakeRefreshedOutcome(unreadableWithPending, stopOp, grant: false) == "Stopped for now, but not saved: it may come back after a restart.",
            "CODEX_WAKE_LOST_REPLY_LEDGER_SCOPED: with the stop list unreadable a missing entry stays unconfirmed and a pending stop still counts (P2-b)");
        check(CodexWorkerImageLine.Contains("Codex chats connected through it cannot enrol automatically", StringComparison.Ordinal),
            "CODEX_WAKE_WORKER_IMAGE_SCOPED: the worker-image line speaks of chats connected through the bridge only (P3)");

        var listed = Module(Current(true, 2, rows, [new(first, 0, "stopped"), new(third, 1, "revocation_not_saved")], false, false, false));
        check(listed.CodexWakeGrantsText() == "aaaaaaaa: stopped; bbbbbbbb (additional home): stop not saved." &&
            Module(Current(true, 1, rows, [], false, false, false)).CodexWakeGrantsText() == "No chats are stopped.",
            "CODEX_WAKE_GRANTS_LIST: the pane lists each stopped chat, and with none says no chats are stopped");

        // P7: with queued wake off by default, a healthy Codex client gives its count and that wake is off, with no warning,
        // in the pane and in the tray, and the Clients band stays folded.
        var off = Module(Current(false, 1, rows, [], false, false, false));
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
        var savedOffRunningOn = Module(Current(true, 1, rows, [], false, false, false));
        savedOffRunningOn.settings = savedOffRunningOn.settings with { CodexQueueWake = false };
        string[] onLines = savedOffRunningOn.ClientStateLines("codex").ToArray();
        var savedOnRunningOff = Module(null);
        string[] offLines = savedOnRunningOff.ClientStateLines("codex").ToArray();
        check(onLines.Contains("\u2713 Codex: 2 open chats found; 1 can be woken by a queued notice; the rest read mail when they check.") &&
            onLines.Contains(CodexSavedOffRunningOnLine) && savedOffRunningOn.CodexWakeGrantsText() != "Off." &&
            offLines.Contains("Codex: 2 open chats found; queued wake is off.") && offLines.Contains(CodexSavedOnRunningOffLine),
            "CODEX_WAKE_RUNNING_WORKER_STATE: the Codex line follows the running broker, and a short line says when the saved switch differs (P8)");
        // P8-b: with the saved switch off the chat list is still usable, so a grant the running broker holds can be stopped.
        var picker = Module(Current(true, 1, rows, [], false, false, false));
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
            [], [], [], [], new Dictionary<string, string>(), CodexWake: Current(true, 1, [new(thread, "vscode", 0, true)],
                [new(thread, 0, "stopped", null, grantId)], false, false, false));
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
            Run(stop, rowA);
            bool witness = Operations() == 1 && control.Requests.Last() is { Operation: CodexWakeControl.Stop, HomeIndex: 0 } sent && sent.Id == a;
            supervisor.View = Snapshot(b, grantB);
            module.snapshot = supervisor.View;
            string staleWake = Run(stop, rowA);
            string staleStop = Run(wake, grantChoiceA);
            check(witness && Operations() == 1 && staleWake == CodexWakeStaleChoice && staleStop == CodexWakeStaleChoice,
                "CODEX_WAKE_STALE_BUTTON_NO_OPERATION: after a background refresh replaces a rendered chat with one sharing its prefix, neither button sends anything (P4)");
        }
        finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
    }

    // Lane 1129-wake: a model of the host's settings file. Each handle copies the disk when opened; Save writes the handle's whole
    // map (as CompanionHost's ModuleSettings does) unless the disk fails; Set changes only the handle. Counts each handle's writes.
    private sealed class DiskSettings : IModuleSettings
    {
        internal sealed class Disk
        {
            internal readonly Dictionary<string, string> Values = new(StringComparer.Ordinal);
            internal bool Fail;
            internal DiskSettings Open() => new(this);
        }
        private readonly Disk disk;
        private readonly Dictionary<string, string> values;
        internal int Sets, Saves;
        private DiskSettings(Disk disk) { this.disk = disk; values = new(disk.Values, StringComparer.Ordinal); }
        public string Get(string key, string fallback) => values.TryGetValue(key, out var value) ? value : fallback;
        public int GetInt(string key, int fallback) => int.TryParse(Get(key, ""), out int value) ? value : fallback;
        public bool GetBool(string key, bool fallback) => bool.TryParse(Get(key, ""), out bool value) ? value : fallback;
        public void Set(string key, string value) { Sets++; values[key] = value ?? ""; }
        public bool Save()
        {
            Saves++;
            if (disk.Fail) return false;
            disk.Values.Clear();
            foreach (var pair in values) disk.Values[pair.Key] = pair.Value;
            return true;
        }
    }

    // Lane 1129-wake: a view as a 1.10.10 worker sends it (Stops true). Named like the record's members, so the call sites read
    // as before.
    private static CodexWakeView Current(bool Enabled, int Homes, CodexWakeRowView[] Rows, CodexWakeGrantView[] Grants, bool BridgeUnmatched,
        bool EngineUnmatched, bool GrantsUnavailable, string? Elevation = null, bool WorkerImageUnverified = false) =>
        new(Enabled, Homes, Rows, Grants, BridgeUnmatched, EngineUnmatched, GrantsUnavailable, Elevation, WorkerImageUnverified, Stops: true);

    // Lane 1129-wake round 3 (Codex code review, findings 1 and 2): a newer pane attached to a 1.10.9 worker, an unknown kind
    // from a current worker, and an unreadable stop list. The 1.10.9 records are synthetic, shaped as old
    // CodexQueueAdapter.View wrote them: kinds "owner" and "automatic", and no Stops member.
    private static void RunCodexWakeMixedVersionChecks(Action<bool, string> check)
    {
        DateTimeOffset now = new(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);
        var chat = Guid.Parse("dddddddd-1111-4111-8111-111111111111");
        var other = Guid.Parse("eeeeeeee-2222-4222-8222-222222222222");
        var old = new CodexWakeView(true, 1, [new(chat, "vscode", 0, true)],
            [new(chat, 0, "owner", now.AddDays(7), Guid.NewGuid()), new(other, 0, "automatic", null, Guid.NewGuid())], false, false, false);
        AgentBrokerModule Attached(CodexWakeView view)
        {
            var reported = new BrokerSnapshot(Guid.NewGuid(), "Synthetic mixed versions", "http://127.0.0.1:7432", null, [], [], [], [],
                new Dictionary<string, string>(), CodexWake: view);
            return new(new PaneControl(), new StatusSupervisor(reported))
            {
                settings = new BrokerSettings(true, "Synthetic mixed versions", 7432, 7433, false, true, true, true, false, true),
                snapshot = reported, ownsWorker = true
            };
        }
        var oldPane = Attached(old);
        var stopRow = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakeChatPrefix + chat.ToString("D") }, old, grant: false, out string rowRefusal);
        var stopPaste = CodexWakeResolve(new Dictionary<string, string> { ["codexWakeChat"] = CodexWakePasteOption, ["codexWakeThreadId"] = other.ToString("D") },
            old, grant: false, out string pasteRefusal);
        check(stopRow is null && stopPaste is null && rowRefusal == CodexWakeOlderWorker && pasteRefusal == CodexWakeOlderWorker &&
            !CodexWakeChoices(old).Keys.Any(key => key.StartsWith("Stop", StringComparison.Ordinal)) &&
            oldPane.CodexWakeGrantsText() == CodexWakeOlderWorker && oldPane.ClientStateLines("codex").Contains(CodexWakeOlderWorker),
            "CODEX_WAKE_OLDER_WORKER_NO_CONTROLS: with a 1.10.9 worker's owner and automatic grants, nothing is listed as stopped, Stop sends nothing, and the pane asks for a restart");
        // The 1.10.9 reply to a Stop of a chat with no grant: success, recording nothing, its view without Stops.
        var oldReply = new ControlResponse(true, "ok", new BrokerSnapshot(Guid.NewGuid(), "x", "http://127.0.0.1:7432", null, [], [], [], [],
            new Dictionary<string, string>(), CodexWake: new CodexWakeView(true, 1, [], [], false, false, false)));
        check(CodexWakeResultText(oldReply, grant: false, chat, 0) == CodexWakeOlderWorker,
            "CODEX_WAKE_OLDER_REPLY_NOT_SAVED: a 1.10.9 worker's success for a Stop that recorded nothing is never reported as saved");
        var mixed = Current(true, 1, [], [new(chat, 0, "stopped", null, Guid.NewGuid()), new(other, 0, "owner", now.AddDays(7), Guid.NewGuid()),
            new(other, 0, "future_kind", null, Guid.NewGuid())], false, false, false);
        check(Attached(mixed).CodexWakeGrantsText() == "dddddddd: stopped." && CodexWakeChoices(mixed).Keys.Count(key => !key.StartsWith(CodexWakeChatPrefix, StringComparison.Ordinal)) == 1,
            "CODEX_WAKE_UNKNOWN_KIND_NOT_A_STOP: a current worker's unknown or legacy grant kind is never listed or offered as a stop");
        var unreadable = Attached(Current(true, 1, [], [], false, false, GrantsUnavailable: true));
        var healthy = Attached(Current(true, 1, [], [], false, false, false));
        const string unreadableReason = "saved stops could not be read";
        string unreadableText = unreadable.CodexWakeGrantsText();
        check(unreadableText.Contains(unreadableReason, StringComparison.Ordinal) &&
            unreadableText.Contains("See the Codex line for how to recover", StringComparison.Ordinal) &&
            healthy.CodexWakeGrantsText() == "No chats are stopped.",
            "CODEX_WAKE_UNREADABLE_NOT_EMPTY: an unreadable stop list says so and points at the recovery, never that no chats are stopped");

        // Round 5, Codex's second code review. M: the unreadable list is reported with both switches off too (and on).
        var offUnreadable = Attached(Current(false, 1, [], [], false, false, GrantsUnavailable: true));
        offUnreadable.settings = offUnreadable.settings with { CodexQueueWake = false };
        var onUnreadable = Attached(Current(true, 1, [], [], false, false, GrantsUnavailable: true));
        var offHealthy = Attached(Current(false, 1, [], [], false, false, false));
        offHealthy.settings = offHealthy.settings with { CodexQueueWake = false };
        check(offUnreadable.CodexWakeGrantsText().Contains(unreadableReason, StringComparison.Ordinal) &&
            onUnreadable.CodexWakeGrantsText().Contains(unreadableReason, StringComparison.Ordinal) &&
            offHealthy.CodexWakeGrantsText() == "Off.",
            "CODEX_WAKE_UNREADABLE_WHEN_OFF: with both switches off or on, an unreadable stop list is reported, and a healthy one with wake off reads Off.");
        // H1: the lost-reply refresh follows the main list's rules, for Stop and for Allow.
        Guid ownerId = Guid.NewGuid(), futureId = Guid.NewGuid();
        var stopChat = new CodexWakeOperation(CodexWakeControl.Stop, chat, 0, chat, 0);
        var oldRefresh = new CodexWakeView(true, 1, [], [new(chat, 0, "owner", now.AddDays(7), ownerId)], false, false, false);
        var allowOld = new CodexWakeOperation(CodexWakeControl.Allow, ownerId, null, chat, 0);
        check(CodexWakeRefreshedOutcome(oldRefresh, stopChat, grant: false) == CodexWakeOlderWorker &&
            CodexWakeRefreshedOutcome(oldRefresh, allowOld, grant: true) == CodexWakeOlderWorker,
            "CODEX_WAKE_LOST_REPLY_OLDER_WORKER: after a lost reply, an older worker's owner grant is read as neither a stop nor an allow");
        var futureRefresh = Current(true, 1, [], [new(chat, 0, "future_kind", null, futureId)], false, false, false);
        var allowFuture = new CodexWakeOperation(CodexWakeControl.Allow, futureId, null, chat, 0);
        check(CodexWakeRefreshedOutcome(futureRefresh, stopChat, grant: false) is null && CodexWakeRefreshedOutcome(futureRefresh, allowFuture, grant: true) is null,
            "CODEX_WAKE_LOST_REPLY_UNKNOWN_KIND: after a lost reply, an unknown row for the chat establishes neither a stop nor an allow");
        // H2: success is the worker's own confirmation.
        check(CodexWakeResultText(new(false, "unknown_control_operation"), grant: false, chat, 0) == CodexWakeOlderWorker &&
            CodexWakeResultText(new(false, "unknown_control_operation"), grant: true, chat, 0) == CodexWakeOlderWorker,
            "CODEX_WAKE_REPLY_WORKER_CHANGED: a worker replaced by an older one between showing the list and sending refuses the operation, and the pane asks for a restart");
        check(CodexWakeResultText(new(true, "ok"), grant: false, chat, 0) == CodexWakeUnconfirmed &&
            CodexWakeResultText(new(true, "ok"), grant: true, chat, 0) == CodexWakeUnconfirmed,
            "CODEX_WAKE_REPLY_UNCONFIRMED_OLD: a success with no confirmation and no Codex view, as a 1.10.9 worker sends with wake off, never reads as stopped or allowed");
        check(CodexWakeResultText(new(true, CodexWakeControl.Allowed), grant: true, chat, 0) == "Chat dddddddd can be woken again.",
            "CODEX_WAKE_REPLY_FINAL_ALLOW: a confirmed final allow reads as done even when the worker omits its now-empty view");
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
