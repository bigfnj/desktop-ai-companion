using System.Globalization;
using AgentBroker.Protocol;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

// Lane 1109-q (AgentBroker 1.10.9, DESIGN sections 4 and 5, amendments A3, A9, A13 and R2): queued Codex wake in the pane.
// The switch row, the owner's grants (a pick list of the discovered VS Code chats, or a pasted thread ID), and the Codex
// client's short lines: discovery, reading and queued wake kept apart, the two restart lines, and the administrator line.
// Lane 1129-wake (the owner's decisions of 2026-11-29): every eligible VS Code chat is wakeable with no grant, so the list shows
// the chats the owner stopped, and the grant button became Wake this chat again, which ends a stop.
// Every host member used here predates host 1.6.1 (SettingKind.Enum, Text, Info and Bool; PaneAction.InvokeWithPendingAsync),
// and no PaneAction.EnabledWhen or SettingField.VisibleWhen is set (PANE_ABI_FLOOR). The text is short: the owner asked
// for less to read.
public sealed partial class AgentBrokerModule
{
    internal const string CodexQueueWakeLabel = "Wake idle Codex chats with a queued notice";
    internal const string CodexWakeGroup = "Coding agents";
    internal const string CodexWakeChooseOption = "Choose a chat";
    internal const string CodexWakePasteOption = "Paste a thread ID";
    internal const string CodexWakeDefaultHome = "Default Codex home";
    internal const string CodexWakeAdditionalHome = "Additional Codex home";
    internal const string CodexWakeGrantLabel = "Wake this chat again";
    internal const string CodexWakeRevokeLabel = "Stop waking this chat";

    // The pane's Codex lines, verbatim (CODEX_WAKE_PANE_LINES).
    internal const string CodexDesktopLine = "Desktop chats: found and readable; queued wake is not yet supported.";
    // Lane 1129-wake (Codex code review, finding 4): enrolment is recorded evidence of who called; it no longer decides wake.
    internal const string CodexBridgeUnmatchedLine = "⚠ AgentBroker could not match the program some Codex chats use to reach it. Restart Codex so their calls can be identified.";
    internal const string CodexEngineUnmatchedLine = "⚠ AgentBroker could not match the Codex program in a VS Code window. Restart that window so its chats can be woken.";
    internal const string CodexElevatedLine = "⚠ AgentBroker is running as administrator, so it does not wake Codex chats.";
    // P3: the direct HTTP route is not affected; only chats connected through the bridge (the worker's own program) are.
    internal const string CodexWorkerImageLine = "\u26A0 AgentBroker could not verify its own program file, so Codex chats connected through it cannot enrol automatically; they can still be woken.";
    internal const string CodexElevationUnknownLine = "⚠ AgentBroker could not check whether it is running as administrator, so it does not wake Codex chats.";

    private SettingField? codexWakeChatField;

    private IEnumerable<SettingField> CodexWakeSchemaRows() =>
    [
        new() { Id = "codexWakeGrants", Label = "Stopped Codex chats", Kind = SettingKind.Info, Group = CodexWakeGroup },
        codexWakeChatField = new() { Id = "codexWakeChat", Label = "Codex chat", Kind = SettingKind.Enum,
            Options = [CodexWakeChooseOption, CodexWakePasteOption], Group = CodexWakeGroup },
        new() { Id = "codexWakeThreadId", Label = "Thread ID", Kind = SettingKind.Text, Group = CodexWakeGroup,
            EnabledWhen = "codexWakeChat=" + CodexWakePasteOption },
        new() { Id = "codexWakeHome", Label = "Codex home", Kind = SettingKind.Enum, Options = [CodexWakeDefaultHome, CodexWakeAdditionalHome],
            Group = CodexWakeGroup, EnabledWhen = "codexWakeChat=" + CodexWakePasteOption }
    ];

    private IEnumerable<PaneAction> CodexWakeActions() =>
    [
        new PaneAction { Label = CodexWakeGrantLabel, Group = CodexWakeGroup, ReloadPaneAfter = true, InvokeWithPendingAsync = values => CodexWakeAsync(values, grant: true) },
        new PaneAction { Label = CodexWakeRevokeLabel, Group = CodexWakeGroup, ReloadPaneAfter = true, InvokeWithPendingAsync = values => CodexWakeAsync(values, grant: false) }
    ];

    private void LoadCodexWakeValues(IDictionary<string, string> values)
    {
        if (codexWakeChatField is not null)
            codexWakeChatField.Options = [CodexWakeChooseOption, .. CodexWakeChoices(snapshot?.CodexWake).Keys, CodexWakePasteOption];
        values["codexWakeGrants"] = CodexWakeGrantsText();
        values["codexWakeChat"] = CodexWakeChooseOption;
        values["codexWakeThreadId"] = "";
        values["codexWakeHome"] = CodexWakeDefaultHome;
    }

    // One choice in the Codex chat list. A live row (GrantId empty) names a discovered VS Code chat and its home index; a saved
    // grant names its own stable GrantId (R5) and, when its home is still configured, that home's index (else -1).
    internal sealed record CodexWakeChoiceTarget(Guid Thread, int Home, Guid GrantId, string Kind = "");
    // What an action sends: the control operation, the request Id (thread, or GrantId for CodexWakeControl.StopRetry) and the
    // home index for the index routes.
    internal sealed record CodexWakeOperation(string Operation, Guid Id, int? HomeIndex, Guid Thread, int Home);

    internal const string CodexWakeStaleChoice = "That choice is out of date. Press Refresh status and choose again.";
    internal const string CodexWakeAlreadyStopped = "That chat is already stopped.";
    // Lane 1129-wake (Codex code review, finding 1): a 1.10.9 worker grants instead of stopping, and its "saved" for a Stop of a
    // chat with no grant records nothing. Only a worker whose view says Stops (1.10.10 and later) gets stop or allow controls.
    internal const string CodexWakeOlderWorker = "The running AgentBroker is older than this pane. Restart AgentBroker to finish the update.";
    internal const string CodexWakeNotReported = "The running AgentBroker has not reported Codex wake yet. Press Refresh status.";
    internal static bool CodexWakeStopsPolicy(CodexWakeView? view) => view?.Stops == true;
    // The kinds a 1.10.10 worker sends; any other kind is never shown as a stop.
    internal static bool CodexWakeStopKind(string? kind) => kind is "stopped" or "revocation_not_saved";
    // Lane 1129-wake (Codex review finding 5): Wake this chat again names a listed stop by its own id, never a home index.
    internal const string CodexWakeChooseStopped = "Choose the chat from the stopped list.";

    // P1 and P4 (round 3): every choice's text names its exact identity: the full thread ID, the home, and for a saved grant
    // its own id, so no two saved grants share a choice (two former homes of one thread, two threads alike in eight digits)
    // and a list rendered from an older snapshot can never select another chat. Every discovered VS Code chat and every saved
    // grant is listed, with no cap (the worker's view is bounded by the grant store: at most 64 owner and 256 automatic
    // grants, and an unsaved stop only for a grant it removed). Desktop chats are not offered: their wake is gated (D4).
    internal static IReadOnlyDictionary<string, CodexWakeChoiceTarget> CodexWakeChoices(CodexWakeView? view)
    {
        var result = new Dictionary<string, CodexWakeChoiceTarget>(StringComparer.Ordinal);
        foreach (var row in (view?.Rows ?? []).Where(row => row is not null && row.Host == "vscode" && row.ThreadId != Guid.Empty && row.HomeIndex is 0 or 1)
            .OrderBy(row => row.ThreadId).ThenBy(row => row.HomeIndex))
            result.TryAdd(CodexWakeChatPrefix + row.ThreadId.ToString("D") + (row.HomeIndex == 1 ? ", additional home" : ""),
                new(row.ThreadId, row.HomeIndex, Guid.Empty));
        foreach (var grant in (CodexWakeStopsPolicy(view) ? view!.Grants : []).Where(grant => grant is not null && grant.ThreadId != Guid.Empty &&
            grant.GrantId != Guid.Empty && CodexWakeStopKind(grant.Kind))
            .OrderBy(grant => grant.ThreadId).ThenBy(grant => grant.GrantId))
            result.TryAdd(CodexWakeGrantChoice(grant), new(grant.ThreadId, grant.HomeIndex is 0 or 1 ? grant.HomeIndex : -1, grant.GrantId, grant.Kind));
        return result;
    }

    internal const string CodexWakeChatPrefix = "VS Code chat ";

    internal static string CodexWakeGrantChoice(CodexWakeGrantView grant) =>
        (grant.Kind == "stopped" ? "Stopped " : "Stop not saved ") + grant.ThreadId.ToString("D") +
        (grant.HomeIndex switch { 0 => ", default home", 1 => ", additional home", _ => ", home no longer set up" }) + ", id " + grant.GrantId.ToString("N");

    // P4: the chosen text is looked up in the choices of the NEWEST snapshot. Because the text holds the whole identity, it is
    // either the same chat or grant that was rendered, or it is missing and the action does nothing. The paste route names the
    // thread and home itself.
    internal static CodexWakeOperation? CodexWakeResolve(IReadOnlyDictionary<string, string> values, CodexWakeView? current, bool grant, out string refusal)
    {
        refusal = "";
        if (!CodexWakeStopsPolicy(current)) { refusal = current is null ? CodexWakeNotReported : CodexWakeOlderWorker; return null; }
        values.TryGetValue("codexWakeChat", out string? chosen);
        if (chosen == CodexWakePasteOption)
        {
            values.TryGetValue("codexWakeThreadId", out string? pasted);
            string text = (pasted ?? "").Trim();
            if (text.Length != 36 || !Guid.TryParseExact(text, "D", out var thread) || thread == Guid.Empty)
            { refusal = "Paste the chat's thread ID: 36 characters with hyphens."; return null; }
            if (grant) { refusal = CodexWakeChooseStopped; return null; }
            values.TryGetValue("codexWakeHome", out string? home);
            int index = home == CodexWakeAdditionalHome ? 1 : 0;
            return new(CodexWakeControl.Stop, thread, index, thread, index);
        }
        if (chosen is null || chosen == CodexWakeChooseOption || chosen.Length == 0) { refusal = "Choose a chat, or paste its thread ID."; return null; }
        if (!CodexWakeChoices(current).TryGetValue(chosen, out var target)) { refusal = CodexWakeStaleChoice; return null; }
        if (target.GrantId != Guid.Empty)
        {
            // Lane 1129-wake: a listed stop is woken again by its own id, whatever its home; a stop that was not saved is retried
            // with Stop by its id (R7); a saved stop needs nothing more.
            if (grant) return new(CodexWakeControl.Allow, target.GrantId, null, target.Thread, target.Home);
            if (target.Kind == "revocation_not_saved") return new(CodexWakeControl.StopRetry, target.GrantId, null, target.Thread, target.Home);
            refusal = CodexWakeAlreadyStopped; return null;
        }
        if (grant) { refusal = CodexWakeChooseStopped; return null; }
        if (target.Home < 0) { refusal = "That chat's Codex home is no longer set up here."; return null; }
        return new(CodexWakeControl.Stop, target.Thread, target.Home, target.Thread, target.Home);
    }

    private async Task<string> CodexWakeAsync(IReadOnlyDictionary<string, string> values, bool grant)
    {
        // Nothing is sent unless the broker can be reached; past this point a missing answer means the outcome is unknown (P2).
        if (BrokerActionUnavailable() is { } unavailable) return unavailable;
        // Lane 1129-wake: Wake this chat again only ends a stop, so it needs no switch.
        if (CodexWakeResolve(values, snapshot?.CodexWake, grant, out string refusal) is not { } operation) return refusal;
        int current = generation;
        ControlResponse? response = await SendAsync(new(operation.Operation, operation.Id, HomeIndex: operation.HomeIndex));
        if (shutDown || generation != current) return BrokerActionRestarted;
        if (response is null)
        {
            // P2 extra: the change may have been saved before the reply was lost; a fresh status can say which.
            ControlResponse? status = await SendAsync(new("status"));
            if (shutDown || generation != current) return BrokerActionRestarted;
            return CodexWakeRefreshedOutcome(status?.Snapshot?.CodexWake, operation, grant) ?? CodexWakeNoAnswer;
        }
        return CodexWakeResultText(response, grant, operation.Thread, operation.Home);
    }

    // R2 and P2: only a saved change reads as done; a missing answer after sending is an unknown outcome, never "nothing
    // changed"; a grant's expiry is read for this thread AND this home.
    internal const string CodexWakeNoAnswer = "The broker did not answer, so the change may or may not have been made. Press Refresh status and check the list.";

    // P2 extra: what a status read after a lost reply shows, or null when it cannot say (no status, no Codex view).
    internal static string? CodexWakeRefreshedOutcome(CodexWakeView? view, CodexWakeOperation operation, bool grant)
    {
        if (view is null) return null;
        // Codex's second code review (H1): the same rules as the main list. Only a worker with the stop policy is read at all,
        // only the stop kinds count, and an unknown row for this chat establishes neither a stop nor an allow.
        if (!CodexWakeStopsPolicy(view)) return CodexWakeOlderWorker;
        string chat = "chat " + operation.Thread.ToString("N")[..8];
        bool Matches(CodexWakeGrantView g) => operation.HomeIndex is null ? g.GrantId == operation.Id : g.ThreadId == operation.Thread && g.HomeIndex == operation.Home;
        if (view.Grants.Any(g => g is not null && !CodexWakeStopKind(g.Kind) && Matches(g))) return null;
        var stops = view.Grants.Where(g => g is not null && CodexWakeStopKind(g.Kind)).ToArray();
        // P2-b (round 3): an unreadable ledger proves no absence; only an entry that is there counts.
        bool ledger = !view.GrantsUnavailable;
        // Lane 1129-wake: the list holds the owner's stops. An operation without a home index names a stop by its own id.
        var here = stops.Where(Matches).ToArray();
        if (grant)
        {
            if (here.Length > 0) return "No answer from the broker. The refreshed list still shows " + chat + " stopped.";
            // DOCS-AUDIT-1109 (lane 1109-q round 4): a list without the entry proves nothing while the ledger is unreadable.
            return ledger ? "No answer from the broker, but the refreshed list shows " + chat + " is no longer stopped." : null;
        }
        if (here.Length > 0 && here.All(g => g.Kind == "revocation_not_saved")) return "Stopped for now, but not saved: it may come back after a restart.";
        if (here.Length > 0) return "No answer from the broker, but the refreshed list shows " + chat + " is stopped.";
        return ledger ? "No answer from the broker. The refreshed list does not show " + chat + " stopped." : null;
    }

    internal const string CodexWakeUnconfirmed = "The broker did not confirm the change. Press Refresh status and check again.";

    internal static string CodexWakeResultText(ControlResponse? response, bool grant, Guid thread, int home)
    {
        string chat = thread == Guid.Empty ? "That chat" : "Chat " + thread.ToString("N")[..8];
        if (response is null) return CodexWakeNoAnswer;
        if (response.Success && response.Snapshot?.CodexWake is { } replied && !CodexWakeStopsPolicy(replied)) return CodexWakeOlderWorker;
        // Codex's second code review (H2): only the worker's own confirmation of this operation is success. "ok", or a success
        // with no Codex view (what a 1.10.9 worker sends with wake off and no grants), confirms nothing.
        if (response.Success && response.Code == (grant ? CodexWakeControl.Allowed : CodexWakeControl.Stopped))
            return grant ? chat + " can be woken again." : chat + " is no longer woken.";
        if (response.Success) return CodexWakeUnconfirmed;
        // A worker that does not know the operation is older than this pane (it changed between showing the list and sending).
        if (response.Code == "unknown_control_operation") return CodexWakeOlderWorker;
        return response.Code switch
        {
            "codex_wake_not_saved" => "Not saved: the chat is still stopped.",
            "codex_wake_revoke_not_saved" => "Stopped for now, but not saved: it may come back after a restart.",
            // Lane 1129-wake: at the bound a new stop is refused and changes nothing; no older stop is dropped to make room.
            "codex_wake_revoke_full" => "Too many chats are stopped. Wake one again first.",
            "codex_wake_unknown_home" => "That Codex home is not set up here.",
            "codex_wake_off" => "The running broker does not wake Codex chats. It does after it restarts with " + CodexQueueWakeLabel + " on.",
            _ => "The broker did not confirm the change. Press Refresh status and check again.",
        };
    }

    internal const string CodexWakeStopsUnreadable = "Unknown: the saved stops could not be read, so no Codex chat is woken. See the Codex line for how to recover.";

    internal string CodexWakeGrantsText()
    {
        var view = snapshot?.CodexWake;
        // Codex's second code review (M): an unreadable list is reported whatever the switches say, so an owner can see before
        // turning wake back on that the stops could not be read.
        if (CodexWakeStopsPolicy(view) && view!.GrantsUnavailable && !view.Grants.Any(grant => grant is not null && CodexWakeStopKind(grant.Kind)))
            return CodexWakeStopsUnreadable;
        // P8: "Off." only when neither the saved switch nor the running worker wakes chats and nothing is granted.
        if (!settings.CodexQueueWake && view is not { Enabled: true } && (view is null || view.Grants.Length == 0)) return "Off.";
        if (view is null) return "Unknown until the broker reports.";
        if (!CodexWakeStopsPolicy(view)) return CodexWakeOlderWorker;
        var grants = view.Grants.Where(grant => grant is not null && CodexWakeStopKind(grant.Kind)).ToArray();
        // Codex code review, finding 2: an unreadable list is not an empty one; the Codex line keeps the worker's recovery advice.
        if (grants.Length == 0) return view.GrantsUnavailable ? CodexWakeStopsUnreadable : "No chats are stopped.";
        var lines = grants.Take(8).Select(grant => grant.ThreadId.ToString("N")[..8] + (grant.HomeIndex == 1 ? " (additional home)" : "") + ": " +
            (grant.Kind == "revocation_not_saved" ? "stop not saved" : "stopped"));
        return string.Join("; ", lines) + (grants.Length > 8 ? "; and " + (grants.Length - 8).ToString(CultureInfo.InvariantCulture) + " more." : ".");
    }

    // P8 (round 3): whether the REPORTING worker wakes Codex chats. An attached standby worker, or one not yet restarted after a
    // settings change, can differ from the saved switch; with no report yet the saved switch stands in.
    internal bool RunningCodexWake => snapshot is null ? settings.CodexQueueWake : snapshot.CodexWake?.Enabled == true;

    internal const string CodexSavedOffRunningOnLine = "Saved off, but the running broker still wakes Codex chats until it restarts.";
    internal const string CodexSavedOnRunningOffLine = "Saved on, but the running broker does not wake Codex chats until it restarts.";

    // The Codex client's queued-wake lines after its native line. Desktop and restart lines name what the owner can do.
    private IEnumerable<ClientState> CodexWakeStates()
    {
        if (snapshot is not null && settings.CodexQueueWake != RunningCodexWake)
            yield return new ClientState(null, settings.CodexQueueWake ? CodexSavedOnRunningOffLine : CodexSavedOffRunningOnLine, NoAction: true);
        var view = snapshot?.CodexWake;
        if (view is null) yield break;
        if (!CodexWakeStopsPolicy(view)) yield return new ClientState(null, CodexWakeOlderWorker);
        if (view.Rows.Any(row => row?.Host == "desktop")) yield return new ClientState(null, CodexDesktopLine, NoAction: true);
        if (view.Elevation == "worker_elevated") yield return new ClientState(null, CodexElevatedLine);
        else if (view.Elevation == "worker_elevation_unknown") yield return new ClientState(null, CodexElevationUnknownLine);
        if (view.WorkerImageUnverified) yield return new ClientState(null, CodexWorkerImageLine);
        if (view.BridgeUnmatched) yield return new ClientState(null, CodexBridgeUnmatchedLine);
        if (view.EngineUnmatched) yield return new ClientState(null, CodexEngineUnmatchedLine);
    }
}
