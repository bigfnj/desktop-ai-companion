using System.Globalization;
using AgentBroker.Protocol;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

// Lane 1109-q (AgentBroker 1.10.9, DESIGN sections 4 and 5, amendments A3, A9, A13 and R2): queued Codex wake in the pane.
// The switch row, the owner's grants (a pick list of the discovered VS Code chats, or a pasted thread ID), and the Codex
// client's short lines: discovery, reading and queued wake kept apart, the two restart lines, and the administrator line.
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
    internal const string CodexWakeGrantLabel = "Wake this chat for 7 days";
    internal const string CodexWakeRevokeLabel = "Stop waking this chat";

    // The pane's Codex lines, verbatim (CODEX_WAKE_PANE_LINES).
    internal const string CodexDesktopLine = "Desktop chats: found and readable; queued wake is not yet supported.";
    internal const string CodexBridgeUnmatchedLine = "⚠ AgentBroker could not match the program some Codex chats use to reach it. Restart Codex so they can be enrolled for wake.";
    internal const string CodexEngineUnmatchedLine = "⚠ AgentBroker could not match the Codex program in a VS Code window. Restart that window so its chats can be woken.";
    internal const string CodexElevatedLine = "⚠ AgentBroker is running as administrator, so it does not wake Codex chats.";
    // P3: the direct HTTP route is not affected; only chats connected through the bridge (the worker's own program) are.
    internal const string CodexWorkerImageLine = "\u26A0 AgentBroker could not verify its own program file, so Codex chats connected through it cannot enrol automatically; owner grants still work.";
    internal const string CodexElevationUnknownLine = "⚠ AgentBroker could not check whether it is running as administrator, so it does not wake Codex chats.";

    private SettingField? codexWakeChatField;

    private IEnumerable<SettingField> CodexWakeSchemaRows() =>
    [
        new() { Id = "codexWakeGrants", Label = "Woken Codex chats", Kind = SettingKind.Info, Group = CodexWakeGroup },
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
    // What an action sends: the control operation, the request Id (thread, or GrantId for codex-wake-revoke-grant) and the
    // home index for the index routes.
    internal sealed record CodexWakeOperation(string Operation, Guid Id, int? HomeIndex, Guid Thread, int Home);

    internal const string CodexWakeStaleChoice = "That choice is out of date. Press Refresh status and choose again.";
    internal const string CodexWakePendingStop = "Stopping this chat was not saved yet. Press Stop waking this chat to try again.";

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
        foreach (var grant in (view?.Grants ?? []).Where(grant => grant is not null && grant.ThreadId != Guid.Empty && grant.GrantId != Guid.Empty)
            .OrderBy(grant => grant.ThreadId).ThenBy(grant => grant.GrantId))
            result.TryAdd(CodexWakeGrantChoice(grant), new(grant.ThreadId, grant.HomeIndex is 0 or 1 ? grant.HomeIndex : -1, grant.GrantId, grant.Kind));
        return result;
    }

    internal const string CodexWakeChatPrefix = "VS Code chat ";

    internal static string CodexWakeGrantChoice(CodexWakeGrantView grant) =>
        (grant.Kind switch { "owner" => "Owner grant ", "automatic" => "Automatic grant ", _ => "Stop not saved " }) + grant.ThreadId.ToString("D") +
        (grant.HomeIndex switch { 0 => ", default home", 1 => ", additional home", _ => ", home no longer set up" }) + ", id " + grant.GrantId.ToString("N");

    // P4: the chosen text is looked up in the choices of the NEWEST snapshot. Because the text holds the whole identity, it is
    // either the same chat or grant that was rendered, or it is missing and the action does nothing. The paste route names the
    // thread and home itself.
    internal static CodexWakeOperation? CodexWakeResolve(IReadOnlyDictionary<string, string> values, CodexWakeView? current, bool grant, out string refusal)
    {
        refusal = "";
        values.TryGetValue("codexWakeChat", out string? chosen);
        if (chosen == CodexWakePasteOption)
        {
            values.TryGetValue("codexWakeThreadId", out string? pasted);
            string text = (pasted ?? "").Trim();
            if (text.Length != 36 || !Guid.TryParseExact(text, "D", out var thread) || thread == Guid.Empty)
            { refusal = "Paste the chat's thread ID: 36 characters with hyphens."; return null; }
            values.TryGetValue("codexWakeHome", out string? home);
            int index = home == CodexWakeAdditionalHome ? 1 : 0;
            return new(grant ? "codex-wake-grant" : "codex-wake-revoke", thread, index, thread, index);
        }
        if (chosen is null || chosen == CodexWakeChooseOption || chosen.Length == 0) { refusal = "Choose a chat, or paste its thread ID."; return null; }
        if (!CodexWakeChoices(current).TryGetValue(chosen, out var target)) { refusal = CodexWakeStaleChoice; return null; }
        if (target.GrantId != Guid.Empty && !grant) return new("codex-wake-revoke-grant", target.GrantId, null, target.Thread, target.Home);
        // P2 extra (round 3): a stop that was not saved is retried with Stop, whatever its home.
        if (target.Kind == "revocation_not_saved") { refusal = CodexWakePendingStop; return null; }
        if (target.Home < 0) { refusal = "That chat's Codex home is no longer set up here."; return null; }
        return new(grant ? "codex-wake-grant" : "codex-wake-revoke", target.Thread, target.Home, target.Thread, target.Home);
    }

    private async Task<string> CodexWakeAsync(IReadOnlyDictionary<string, string> values, bool grant)
    {
        // Nothing is sent unless the broker can be reached; past this point a missing answer means the outcome is unknown (P2).
        if (BrokerActionUnavailable() is { } unavailable) return unavailable;
        // P8: what decides is the running worker; saving the switch never changes one that is already running.
        if (grant && !RunningCodexWake)
            return settings.CodexQueueWake ? CodexSavedOnRunningOffLine : "Turn on " + CodexQueueWakeLabel + ", save, then try again.";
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
        string chat = "chat " + operation.Thread.ToString("N")[..8];
        var grants = view.Grants.Where(g => g is not null).ToArray();
        // P2-b (round 3): an unreadable grant ledger proves no absence; only an entry that is there counts.
        bool ledger = !view.GrantsUnavailable;
        if (grant)
        {
            var here = grants.Where(g => g.ThreadId == operation.Thread && g.HomeIndex == operation.Home).ToArray();
            if (here.FirstOrDefault(g => g.Kind == "owner")?.ExpiresAt is { } until)
                return "No answer from the broker, but the refreshed list shows " + chat + " can be woken until " + LocalTime(until) + ".";
            if (here.Any(g => g.Kind == "automatic"))
                return "No answer from the broker. The refreshed list shows only an automatic grant for " + chat + ", not yours.";
            // DOCS-AUDIT-1109 (lane 1109-q round 4): a list without the grant does not prove the request was never made.
            return ledger ? "No answer from the broker. The refreshed list shows no grant for " + chat + "." : null;
        }
        var left = operation.Operation == "codex-wake-revoke-grant"
            ? grants.Where(g => g.GrantId == operation.Id).ToArray()
            : grants.Where(g => g.ThreadId == operation.Thread && g.HomeIndex == operation.Home).ToArray();
        if (left.Length > 0 && left.All(g => g.Kind == "revocation_not_saved")) return "Stopped for now, but not saved: it may come back after a restart.";
        if (left.Length > 0) return "No answer from the broker. The refreshed list still shows a grant for " + chat + ".";
        return ledger ? "No answer from the broker, but the refreshed list shows " + chat + " is no longer woken." : null;
    }

    internal static string CodexWakeResultText(ControlResponse? response, bool grant, Guid thread, int home)
    {
        string chat = thread == Guid.Empty ? "That chat" : "Chat " + thread.ToString("N")[..8];
        if (response is null) return CodexWakeNoAnswer;
        if (response.Success)
        {
            if (!grant) return chat + " is no longer woken.";
            var expires = response.Snapshot?.CodexWake?.Grants.FirstOrDefault(g => g.ThreadId == thread && g.HomeIndex == home && g.Kind == "owner")?.ExpiresAt;
            return expires is { } until ? chat + " can be woken until " + LocalTime(until) + "." : chat + " can be woken for 7 days.";
        }
        return response.Code switch
        {
            "codex_wake_not_saved" => "Not saved: the grant could not be written. Nothing changed.",
            "codex_wake_revoke_not_saved" => "Stopped for now, but not saved: it may come back after a restart.",
            "codex_wake_full" => "Too many chats are granted. Stop one first.",
            "codex_wake_unknown_home" => "That Codex home is not set up here.",
            "codex_wake_off" => "The running broker does not wake Codex chats. It does after it restarts with " + CodexQueueWakeLabel + " on.",
            _ => "The broker did not confirm the change. Press Refresh status and check again.",
        };
    }

    internal string CodexWakeGrantsText()
    {
        var view = snapshot?.CodexWake;
        // P8: "Off." only when neither the saved switch nor the running worker wakes chats and nothing is granted.
        if (!settings.CodexQueueWake && view is not { Enabled: true } && (view is null || view.Grants.Length == 0)) return "Off.";
        if (view is null) return "Unknown until the broker reports.";
        var grants = view.Grants.Where(grant => grant is not null).ToArray();
        if (grants.Length == 0) return "None yet. Choose a chat, then " + CodexWakeGrantLabel + ".";
        var lines = grants.Take(8).Select(grant => grant.ThreadId.ToString("N")[..8] + (grant.HomeIndex == 1 ? " (additional home)" : "") + ": " +
            (grant.Kind == "revocation_not_saved" ? "stop not saved" :
                grant.Kind == "owner" && grant.ExpiresAt is { } until ? "until " + LocalTime(until) : "while its Codex runs"));
        return string.Join("; ", lines) + (grants.Length > 8 ? "; and " + (grants.Length - 8).ToString(CultureInfo.InvariantCulture) + " more." : ".");
    }

    private static string LocalTime(DateTimeOffset value) =>
        value.ToLocalTime().ToString("MMM d, h:mm tt", CultureInfo.InvariantCulture);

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
        if (view.Rows.Any(row => row?.Host == "desktop")) yield return new ClientState(null, CodexDesktopLine, NoAction: true);
        if (view.Elevation == "worker_elevated") yield return new ClientState(null, CodexElevatedLine);
        else if (view.Elevation == "worker_elevation_unknown") yield return new ClientState(null, CodexElevationUnknownLine);
        if (view.WorkerImageUnverified) yield return new ClientState(null, CodexWorkerImageLine);
        if (view.BridgeUnmatched) yield return new ClientState(null, CodexBridgeUnmatchedLine);
        if (view.EngineUnmatched) yield return new ClientState(null, CodexEngineUnmatchedLine);
    }
}
