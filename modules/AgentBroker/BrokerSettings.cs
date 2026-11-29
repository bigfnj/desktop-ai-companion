using System.Globalization;
using DesktopAICompanion.Modules;
using AgentBroker.CodexDesktopAdapter;

namespace DesktopAICompanion.AgentBroker;

internal sealed record BrokerSettings(bool Enabled, string Name, int LoopbackPort, int LanPort,
    bool EnableLan, bool NoAuthLoopback, bool CodexDiscovery, bool ClaudeDiscovery,
    bool CodexPeerMessages, bool ClaudePeerCredentials, int MessageLifetimeHours = 24,
    bool CodexUpdateTolerantDelivery = true, bool ClaudeUpdateTolerantDelivery = true, string AdditionalCodexHome = "",
    bool AttachmentsEnabled = false, bool CodexQueueWake = true)
{
    // Off by default (lane F, 1.10.5): file attachments between paired brokers are an explicit owner choice.
    // Lane 1109-q: queued Codex wake has its own key; the retired "Wake existing Codex sessions" (codexPeerMessages) opts nothing
    // in. The retired keys are still read and saved for rollback.
    // Lane 1129-wake (the owner's decisions of 2026-11-29, reversing D5): queued Codex wake and Claude wake default ON. A saved
    // claudePeerCredentials stands. codexQueueWake: 1.10.9's Values() saved every switch, so a saved value without the marker is
    // an ambiguous one the owner decided to migrate, and it READS as on. Nothing is written here or at Init (Codex review of
    // draft 1, finding 3: a second settings handle must never overwrite a newer choice); the marker is saved with the user's
    // next explicit save (SetChoice), and from then on the saved value is theirs.
    internal static BrokerSettings Read(IModuleSettings settings) =>
        ReadCore(settings) with { AttachmentsEnabled = settings.GetBool("attachmentsEnabled", false),
            CodexQueueWake = settings.Get(WakeDefaultsMarker, "") != "1" || settings.GetBool("codexQueueWake", true) };

    internal const string WakeDefaultsMarker = "wakeDefaultsOn";

    // What the pane saves (AgentBrokerModule.SaveOptions): every value and the marker together, so the user's choice and the
    // marker reach the disk in one save or not at all. The caller saves.
    internal static void SetChoice(IModuleSettings settings, BrokerSettings edited)
    {
        foreach (var pair in edited.Values()) settings.Set(pair.Key, pair.Value);
        settings.Set(WakeDefaultsMarker, "1");
    }

    private static BrokerSettings ReadCore(IModuleSettings settings) => new(
        settings.GetBool("enabled", false), settings.Get("name", Environment.MachineName),
        settings.GetInt("loopbackPort", 7432), settings.GetInt("lanPort", 7433),
        settings.GetBool("enableLan", true), settings.GetBool("noAuthLoopback", true),
        settings.GetBool("codexDiscovery", true), settings.GetBool("claudeDiscovery", true),
        settings.GetBool("codexPeerMessages", false), settings.GetBool("claudePeerCredentials", true),
        settings.GetInt("messageLifetimeHours", 24),
        // On by default since 1.5.0 (the owner's decision of 2026-10-29): publisher trust plus the runtime checks is the
        // normal Codex policy once Codex delivery is on. Off is the strict mode, exact pins only.
        settings.GetBool("codexUpdateTolerantDelivery", true),
        // On by default (the owner's decision of 2026-11-02): an Anthropic-signed Claude Code build that is not exactly
        // pinned is woken once Claude wake is on, so an update every few days does not make every Claude row
        // observation-only until a re-pin ships. Off is the strict mode, exact pins only.
        settings.GetBool("claudeUpdateTolerantDelivery", true), settings.Get("additionalCodexHome", ""));

    internal bool Valid => Name.Length is > 0 and <= 80 && !string.IsNullOrWhiteSpace(Name) &&
        !Name.Any(char.IsControl) && LoopbackPort is >= 1 and <= 65535 && LanPort is >= 1 and <= 65535 &&
        (!EnableLan || LoopbackPort != LanPort) && MessageLifetimeHours is >= 1 and <= 24 && CodexHomePaths.IsValidOptional(AdditionalCodexHome);

    internal Dictionary<string, string> Values() => new(StringComparer.Ordinal)
    {
        ["enabled"] = Bool(Enabled), ["name"] = Name,
        ["loopbackPort"] = LoopbackPort.ToString(CultureInfo.InvariantCulture),
        ["lanPort"] = LanPort.ToString(CultureInfo.InvariantCulture), ["enableLan"] = Bool(EnableLan),
        ["noAuthLoopback"] = Bool(NoAuthLoopback), ["codexDiscovery"] = Bool(CodexDiscovery),
        ["claudeDiscovery"] = Bool(ClaudeDiscovery), ["codexPeerMessages"] = Bool(CodexPeerMessages),
        ["claudePeerCredentials"] = Bool(ClaudePeerCredentials),
        ["codexUpdateTolerantDelivery"] = Bool(CodexUpdateTolerantDelivery),
        ["claudeUpdateTolerantDelivery"] = Bool(ClaudeUpdateTolerantDelivery),
        ["messageLifetimeHours"] = MessageLifetimeHours.ToString(CultureInfo.InvariantCulture),
        ["additionalCodexHome"] = AdditionalCodexHome,
        ["attachmentsEnabled"] = Bool(AttachmentsEnabled),
        ["codexQueueWake"] = Bool(CodexQueueWake)
    };

    internal static bool TryEdit(BrokerSettings current, IReadOnlyDictionary<string, string> edit,
        out BrokerSettings result)
    {
        var values = current.Values();
        foreach (string key in values.Keys.ToArray()) if (edit.TryGetValue(key, out string? value)) values[key] = value;
        result = current;
        if (!bool.TryParse(values["enabled"], out bool enabled) ||
            !int.TryParse(values["loopbackPort"], NumberStyles.None, CultureInfo.InvariantCulture, out int local) ||
            !int.TryParse(values["lanPort"], NumberStyles.None, CultureInfo.InvariantCulture, out int lan) ||
            !int.TryParse(values["messageLifetimeHours"], NumberStyles.None, CultureInfo.InvariantCulture, out int messageLifetimeHours) ||
            !bool.TryParse(values["enableLan"], out bool enableLan) ||
            !bool.TryParse(values["noAuthLoopback"], out bool noAuth) ||
            !bool.TryParse(values["codexDiscovery"], out bool codexDiscovery) ||
            !bool.TryParse(values["claudeDiscovery"], out bool claudeDiscovery) ||
            !bool.TryParse(values["codexPeerMessages"], out bool codexMessages) ||
            !bool.TryParse(values["claudePeerCredentials"], out bool claudeCredentials) ||
            !bool.TryParse(values["codexUpdateTolerantDelivery"], out bool codexUpdateTolerant) ||
            !bool.TryParse(values["claudeUpdateTolerantDelivery"], out bool claudeUpdateTolerant) ||
            !bool.TryParse(values["attachmentsEnabled"], out bool attachmentsEnabled) ||
            !bool.TryParse(values["codexQueueWake"], out bool codexQueueWake)) return false;
        result = new(enabled, values["name"].Trim(), local, lan, enableLan, noAuth,
            codexDiscovery, claudeDiscovery, codexMessages, claudeCredentials, messageLifetimeHours, codexUpdateTolerant,
            claudeUpdateTolerant, values["additionalCodexHome"].Trim());
        result = result with { AttachmentsEnabled = attachmentsEnabled, CodexQueueWake = codexQueueWake };
        return result.Valid;
    }

    private static string Bool(bool value) => value ? "true" : "false";
}
