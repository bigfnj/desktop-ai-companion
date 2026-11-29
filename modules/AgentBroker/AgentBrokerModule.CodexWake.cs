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
    internal const string CodexWorkerImageLine = "\u26A0 AgentBroker could not verify its own program file, so Codex chats cannot enrol automatically; owner grants still work.";
    internal const string CodexElevationUnknownLine = "⚠ AgentBroker could not check whether it is running as administrator, so it does not wake Codex chats.";

    private SettingField? codexWakeChatField;
    // The pick list shown at the last load: option text to (thread, home index). Read by the two actions.
    private IReadOnlyDictionary<string, (Guid Thread, int Home)> codexWakePicker = new Dictionary<string, (Guid, int)>();
    // R5: saved grants whose home is no longer configured, offered so they can still be stopped (by the grant's own id).
    private IReadOnlyDictionary<string, Guid> codexWakeOrphans = new Dictionary<string, Guid>();

    private IEnumerable<SettingField> CodexWakeSchemaRows() =>
    [
        new() { Id = "codexWakeGrants", Label = "Woken Codex chats", Kind = SettingKind.Info, Group = CodexWakeGroup },
        codexWakeChatField = new() { Id = "codexWakeChat", Label = "Codex chat", Kind = SettingKind.Enum,
            Options = [CodexWakeChooseOption, CodexWakePasteOption], Group = CodexWakeGroup, EnabledWhen = "codexQueueWake=true" },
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
        codexWakePicker = CodexWakePicker(snapshot?.CodexWake);
        codexWakeOrphans = CodexWakeOrphans(snapshot?.CodexWake);
        if (codexWakeChatField is not null)
            codexWakeChatField.Options = [CodexWakeChooseOption, .. codexWakePicker.Keys, .. codexWakeOrphans.Keys, CodexWakePasteOption];
        values["codexWakeGrants"] = CodexWakeGrantsText();
        values["codexWakeChat"] = CodexWakeChooseOption;
        values["codexWakeThreadId"] = "";
        values["codexWakeHome"] = CodexWakeDefaultHome;
    }

    // A3: one option per discovered VS Code chat, named by the shortest thread prefix (at least 8 hex digits) that no other
    // listed chat shares, so two chats whose first 8 digits collide still read differently. Desktop chats are not offered:
    // their wake is gated (D4).
    internal static IReadOnlyDictionary<string, (Guid Thread, int Home)> CodexWakePicker(CodexWakeView? view)
    {
        var result = new Dictionary<string, (Guid, int)>(StringComparer.Ordinal);
        var rows = (view?.Rows ?? []).Where(row => row is not null && row.Host == "vscode" && row.ThreadId != Guid.Empty && row.HomeIndex is 0 or 1)
            .DistinctBy(row => (row.ThreadId, row.HomeIndex)).Take(64).ToArray();
        var hex = rows.Select(row => row.ThreadId.ToString("N")).ToArray();
        for (int index = 0; index < rows.Length; index++)
        {
            int length = 8;
            while (length < 32 && hex.Where((other, at) => at != index && other != hex[index]).Any(other => other[..length] == hex[index][..length])) length++;
            string option = "VS Code chat " + hex[index][..length] + (rows[index].HomeIndex == 1 ? ", additional home" : "");
            result.TryAdd(option, (rows[index].ThreadId, rows[index].HomeIndex));
        }
        return result;
    }

    // R5 and R7: one option per saved grant whose home index is no longer configured (-1), and per stop that could not be
    // saved (offered again so it can be retried), named by its thread prefix.
    internal static IReadOnlyDictionary<string, Guid> CodexWakeOrphans(CodexWakeView? view)
    {
        var result = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var grant in (view?.Grants ?? []).Where(g => g is not null && g.GrantId != Guid.Empty &&
            (g.HomeIndex < 0 || g.Kind == "revocation_not_saved")).Take(64))
            result.TryAdd((grant.Kind == "revocation_not_saved" ? "Chat " : "Granted chat ") + grant.ThreadId.ToString("N")[..8] +
                (grant.Kind == "revocation_not_saved" ? " (stop not saved)" : " (home no longer set up)"), grant.GrantId);
        return result;
    }

    // The thread and home an action names, or why it cannot: a pick from the list, or a pasted thread ID (lowercase or
    // uppercase, with hyphens) and the chosen home.
    internal static (Guid Thread, int Home)? CodexWakeChoice(IReadOnlyDictionary<string, string> values,
        IReadOnlyDictionary<string, (Guid Thread, int Home)> picker, out string refusal)
    {
        refusal = "";
        values.TryGetValue("codexWakeChat", out string? chosen);
        if (chosen is not null && picker.TryGetValue(chosen, out var picked)) return picked;
        if (chosen != CodexWakePasteOption) { refusal = "Choose a chat, or paste its thread ID."; return null; }
        values.TryGetValue("codexWakeThreadId", out string? pasted);
        string text = (pasted ?? "").Trim();
        if (text.Length != 36 || !Guid.TryParseExact(text, "D", out var thread) || thread == Guid.Empty)
        { refusal = "Paste the chat's thread ID: 36 characters with hyphens."; return null; }
        values.TryGetValue("codexWakeHome", out string? home);
        return (thread, home == CodexWakeAdditionalHome ? 1 : 0);
    }

    private async Task<string> CodexWakeAsync(IReadOnlyDictionary<string, string> values, bool grant)
    {
        if (BrokerActionUnavailable() is { } unavailable) return unavailable;
        if (grant && !settings.CodexQueueWake) return "Turn on " + CodexQueueWakeLabel + ", save, then try again.";
        int current = generation;
        if (values.TryGetValue("codexWakeChat", out string? chosenOrphan) && chosenOrphan is not null && codexWakeOrphans.TryGetValue(chosenOrphan, out Guid grantId))
        {
            if (grant) return "That chat's Codex home is no longer set up here.";
            ControlResponse? stopped = await SendAsync(new("codex-wake-revoke-grant", grantId));
            if (shutDown || generation != current) return BrokerActionRestarted;
            return CodexWakeResultText(stopped, grant: false, Guid.Empty);
        }
        if (CodexWakeChoice(values, codexWakePicker, out string refusal) is not { } choice) return refusal;
        ControlResponse? response = await SendAsync(new(grant ? "codex-wake-grant" : "codex-wake-revoke", choice.Thread, HomeIndex: choice.Home));
        if (shutDown || generation != current) return BrokerActionRestarted;
        return CodexWakeResultText(response, grant, choice.Thread);
    }

    // R2: only a saved change reads as done; every other answer says what did not happen.
    internal static string CodexWakeResultText(ControlResponse? response, bool grant, Guid thread)
    {
        string chat = thread == Guid.Empty ? "That chat" : "Chat " + thread.ToString("N")[..8];
        if (response is null) return "The broker is not running here. Nothing changed.";
        if (response.Success)
        {
            if (!grant) return chat + " is no longer woken.";
            var expires = response.Snapshot?.CodexWake?.Grants.FirstOrDefault(g => g.ThreadId == thread && g.Kind == "owner")?.ExpiresAt;
            return expires is { } until ? chat + " can be woken until " + LocalTime(until) + "." : chat + " can be woken for 7 days.";
        }
        return response.Code switch
        {
            "codex_wake_not_saved" => "Not saved: the grant could not be written. Nothing changed.",
            "codex_wake_revoke_not_saved" => "Stopped for now, but not saved: it may come back after a restart.",
            "codex_wake_full" => "Too many chats are granted. Stop one first.",
            "codex_wake_unknown_home" => "That Codex home is not set up here.",
            "codex_wake_off" => "Turn on " + CodexQueueWakeLabel + " first.",
            _ => "The broker did not confirm the change. Press Refresh status and check again.",
        };
    }

    internal string CodexWakeGrantsText()
    {
        var view = snapshot?.CodexWake;
        if (!settings.CodexQueueWake) return "Off.";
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

    // The Codex client's queued-wake lines after its native line. Desktop and restart lines name what the owner can do.
    private IEnumerable<ClientState> CodexWakeStates()
    {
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
