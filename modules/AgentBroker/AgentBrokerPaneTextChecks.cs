using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using AgentBroker.Protocol;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

// PANE-TEXT (1.10.5): short static text, the consent row beside its switch, the compact client summary and the offline guide,
// through the real module Init, pane and actions. Each label below has a killing mutation in tests/mutate-selftest-guards.py
// ("broker-pane: text: ...").
public sealed partial class AgentBrokerModule
{
    private static int Sentences(string text) => Regex.Matches(text, @"[.!?](\s|$)").Count;

    private static void RunPaneTextChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        RunStaticTextChecks(check, dispatcher);
        RunClientSummaryChecks(check, dispatcher);
        RunClientPaneShortChecks(check, dispatcher);
        RunGuideChecks(check, dispatcher);
    }

    // Lane 1108-u (N-broker-pane-text-01): ordinary client states show in the pane as the fact (and, where the owner has
    // something to do, the next step) only, and the tray keeps the whole sentence. The owner-chosen native states promise
    // nothing (Codex review 005, finding 1): a discovered session can lack any wake route (CanWake false, as a Codex session
    // does when its IPC pipe is absent), and zero sessions can be discovered, so neither surface says the switch would wake
    // anything; the tray names the real switch. One fixture per state; each has a killing mutation in
    // tests/mutate-selftest-guards.py ("broker-pane: short: ..."), and the tray WITNESS has its own.
    private static void RunClientPaneShortChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        string warn = ((char)0x26A0).ToString(), cross = ((char)0x2717).ToString();
        // Setup A: Claude wake at its default (off) with one discovered Claude session that has no wake route; Codex discovery
        // on, Codex wake at its default (off) and no Codex session discovered.
        var noRoute = new SessionView("claude:" + Guid.NewGuid().ToString("D"), Guid.NewGuid(), "Synthetic Claude", "claude-native", "Idle",
            CanReceive: true, CanWake: false, IsPrivate: false, IsMuted: false);
        var a = RenderClients(dispatcher, [noRoute], codexDiscovery: true, "agentbroker-client-short-synthetic");
        // Setup B: Codex discovery off.
        var b = RenderClients(dispatcher, [], codexDiscovery: false, "agentbroker-client-short-off-synthetic");
        var fixtures = new (string Name, string[] Pane, string[] Tray, string Short, string Whole)[]
        {
            ("config-not-checked", a.Claude, a.Tray, warn + " Configuration: not checked. Choose Check client setup.",
                warn + " Configuration: not checked. Choose Check client setup; it runs Claude Code's read-only mcp get for this entry only."),
            ("inbox-none", a.Codex, a.Tray, cross + " Inbox: none registered. An agent registers with register_agent.",
                cross + " Inbox: none registered. An agent registers with register_agent; an MCP connection alone is not an inbox."),
            ("wake-off-no-route", a.Claude, a.Tray, warn + " Native wake off: 1 open Claude session discovered.",
                warn + " Native wake off: 1 open Claude session discovered. Enable Wake existing Claude sessions to allow idle wake."),
            ("discovery-off", b.Codex, b.Tray, warn + " Native: discovery of open Codex sessions is off.",
                warn + " Native: discovery of open Codex sessions is off; MCP agents still wait or poll."),
        };
        string[] failed = fixtures.Where(fixture => !fixture.Pane.Contains(fixture.Short) || fixture.Pane.Contains(fixture.Whole))
            .Select(fixture => fixture.Name).ToArray();
        check(failed.Length == 0,
            "CLIENT_PANE_LINES_SHORT[" + string.Join(",", failed) + "]: the pane gives these client states as the fact and the next step, without the tray's explanation");
        // The tray keeps each whole sentence, exactly, and so carries no delivery promise either; it is at most the 120
        // characters a tray item shows, so its last words are never cut.
        string[] lost = fixtures.Where(fixture => !fixture.Tray.Contains(fixture.Whole) || fixture.Whole.Length > 120)
            .Select(fixture => fixture.Name).ToArray();
        check(lost.Length == 0,
            "WITNESS: CLIENT_PANE_LINES_SHORT: the tray keeps each whole sentence" + (lost.Length == 0 ? "" : " (lost: " + string.Join(", ", lost) + ")"));
    }

    // One module with the given sessions and Codex discovery switch; its two client rows as the pane draws them and both
    // clients' tray state lines.
    private static (string[] Claude, string[] Codex, string[] Tray) RenderClients(TestDispatcher dispatcher, SessionView[] sessions,
        bool codexDiscovery, string folder)
    {
        var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null, [], [], [], sessions,
            new Dictionary<string, string>());
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), folder)));
        host.SettingsFor(Id).Set("enabled", "true");
        host.SettingsFor(Id).Set("codexDiscovery", codexDiscovery ? "true" : "false");
        // Lane 1129-wake: Claude wake defaults on since 1.10.10; these fixtures show the wake-off states, so the owner's off is saved.
        host.SettingsFor(Id).Set("claudePeerCredentials", "false");
        var module = new AgentBrokerModule(new StatusControl(), new StatusSupervisor(view)) { ClientSetup = new(new TestClientCommand()) };
        try
        {
            module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
            var values = host.OptionsPanes.Single().Load();
            return (values["claudeClient"].Split('\n'), values["codexClient"].Split('\n'),
                module.ClientStateLines("claude").Concat(module.ClientStateLines("codex")).ToArray());
        }
        finally
        {
            module.Shutdown();
            Pump(() => module.pending.IsCompleted, dispatcher);
        }
    }

    private static void RunStaticTextChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-pane-text-synthetic")));
        var module = new AgentBrokerModule(new StatusControl(), new TestSupervisor());
        try
        {
            module.Init(host);
            Pump(() => module.pending.IsCompleted, dispatcher);
            var pane = host.OptionsPanes.Single();
            var values = pane.Load();
            string[] tooLong = PaneTextRows.Where(id => !values.TryGetValue(id, out string? text) || text.Length == 0 ||
                text.Length > 280 || Sentences(text) > 2 || !pane.Schema.Any(field => field.Id == id && field.Kind == SettingKind.Info)).ToArray();
            // Removal contracts have dedicated owners: BROKERS_ONE_CARD, lifetime help and WORDING_DELIVERY_STATES.
            // This check owns text length and sentence count, so restoring a removed row does not masquerade as length failure.
            check(PaneTextRows.SequenceEqual(new[] { "claudeWakeConsent", "desktopChatHelp" }, StringComparer.Ordinal) &&
                tooLong.Length == 0,
                "PANE_TEXT_SHORT: each static explanation row is at most two sentences and 280 characters" +
                (tooLong.Length == 0 ? "" : " (over: " + string.Join(", ", tooLong) + ")"));

            var schema = pane.Schema.ToList();
            int toggle = schema.FindIndex(field => field.Id == "claudePeerCredentials");
            int consent = schema.FindIndex(field => field.Id == "claudeWakeConsent");
            check(toggle >= 0 && consent == toggle + 1 && schema[consent] is { Kind: SettingKind.Info, Group: "Coding agents" } &&
                values.TryGetValue("claudeWakeConsent", out string? shown) &&
                shown.Contains("sensitive local peer credentials", StringComparison.Ordinal) &&
                shown.Contains("permission controls still apply", StringComparison.Ordinal),
                "CONSENT_BESIDE_SWITCH: the Claude wake-up consent is the row directly under its switch and names both facts");
        }
        finally
        {
            module.Shutdown();
            Pump(() => module.pending.IsCompleted, dispatcher);
        }
    }

    private static void RunClientSummaryChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        var wakeable = new SessionView("claude:" + Guid.NewGuid().ToString("D"), Guid.NewGuid(), "Synthetic Claude", "claude-native", "Idle", true, true, false, false);
        var mailbox = new SessionView("mcp:" + Guid.NewGuid().ToString("D"), Guid.NewGuid(), "Synthetic", "mcp", "Idle", true, false, false, false);
        var mcp = new McpStatusView(true, now, now, [new(McpClientFamily.Other), new(McpClientFamily.Claude, LastInitializeUtc: now, LastToolsListUtc: now),
            new(McpClientFamily.Codex)], [new(mailbox.SessionId, mailbox.Incarnation, McpClientFamily.Claude)]);
        var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", null, [], [], [], [wakeable, mailbox],
            new Dictionary<string, string>(), Mcp: mcp);
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-client-summary-synthetic")));
        host.SettingsFor(Id).Set("enabled", "true");
        host.SettingsFor(Id).Set("claudePeerCredentials", "true");
        var module = new AgentBrokerModule(new StatusControl(), new StatusSupervisor(view)) { McpNow = () => now, ClientSetup = new(new TestClientCommand()) };
        try
        {
            module.Init(host);
            Pump(() => module.snapshot is not null, dispatcher);
            module.claudeInspection = new ClientInspection(ClientConfiguration.Configured, "user", "http", "connected", 0, now);
            string healthy = module.ClientDisplay("claude");
            check(!healthy.Contains('\n', StringComparison.Ordinal) && healthy.StartsWith("Claude Code: configured, with an inbox registered", StringComparison.Ordinal) &&
                new[] { "✓ broker", "✓ config", "✓ endpoint", "✓ tools", "✓ inbox 1", "✓ wake 1/1" }
                    .All(token => healthy.Contains(token, StringComparison.Ordinal)) &&
                !healthy.Contains("✗", StringComparison.Ordinal) && !healthy.Contains("⚠", StringComparison.Ordinal),
                "CLIENT_SUMMARY_COMPACT: a healthy client is one line that starts with its name, with a glyph and token per state");
            string[] tray = module.ClientStateLines("claude").ToArray();
            check(tray.Length == 6 && tray.All(line => line.StartsWith('✓')) &&
                tray.Any(line => line.StartsWith("✓ Native wake on: 1 of 1", StringComparison.Ordinal)),
                "CLIENT_SUMMARY_COMPACT: the tray still lists every state of a healthy client as its own sentence");

            module.claudeInspection = new ClientInspection(ClientConfiguration.Absent, CheckedUtc: now);
            string[] absent = module.ClientDisplay("claude").Split('\n');
            check(absent.Length == 2 && absent[0].StartsWith("Claude Code: not configured.", StringComparison.Ordinal) &&
                absent[0].Contains("✗ config", StringComparison.Ordinal) &&
                absent[1].StartsWith("✗ Configuration: absent.", StringComparison.Ordinal) &&
                absent.Count(line => line.Contains("Connect Claude MCP", StringComparison.Ordinal)) == 1,
                "CLIENT_SUMMARY_COMPACT: an error state adds exactly one line with its glyph and its action");

            module.ApplyStatus(new(true, true, "running", view with { Mcp = mcp with { Clients = [new(McpClientFamily.Other),
                new(McpClientFamily.Claude), new(McpClientFamily.Codex)] } }));
            module.claudeInspection = new ClientInspection(ClientConfiguration.Configured, "user", "http", "connected", 0, now);
            string[] quiet = module.ClientDisplay("claude").Split('\n');
            string[] quietTray = module.ClientStateLines("claude").ToArray();
            const string noTraffic = "⚠ Tools: no traffic from this client since the broker started.";
            check(quiet.Length == 2 && quiet[0].Contains("⚠ tools", StringComparison.Ordinal) &&
                quiet[1] == noTraffic + " " + ReconnectAction("claude") && ReconnectAction("claude").Contains("/mcp", StringComparison.Ordinal) &&
                quietTray.Contains(noTraffic),
                "CLIENT_SUMMARY_COMPACT: a Tools warning keeps a short reconnect action in the pane, and the tray keeps its sentence");
        }
        finally
        {
            module.Shutdown();
            Pump(() => module.pending.IsCompleted, dispatcher);
        }
    }

    private static void RunGuideChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        string[] names = typeof(AgentBrokerModule).Assembly.GetManifestResourceNames()
            .Where(name => name.EndsWith("." + GuideResourceName, StringComparison.Ordinal)).ToArray();
        byte[]? bytes = GuideBytes();
        string guide = bytes is null ? "" : Encoding.UTF8.GetString(bytes);
        string[] missing = GuideSections.Where(section => !guide.Contains("id=\"" + section + "\"", StringComparison.Ordinal)).ToArray();
        // The release watch set excludes Markdown, so the compiled guide must stay the Guide folder's .html; whether the watch
        // set covers that source is a packaging check (lane evidence p2, RELEASE-CHECK-PROPOSAL.md).
        check(names.Length == 1 && names[0].EndsWith(".Guide." + GuideResourceName, StringComparison.Ordinal) &&
            bytes is { Length: > 0 } && GuideSections.Length == 6 && missing.Length == 0 &&
            guide.StartsWith("<!doctype html>", StringComparison.OrdinalIgnoreCase) &&
            !guide.Contains("<script", StringComparison.OrdinalIgnoreCase) && !guide.Contains("<link", StringComparison.OrdinalIgnoreCase) &&
            !guide.Contains(" src=", StringComparison.OrdinalIgnoreCase),
            "GUIDE_EMBEDDED: the module assembly carries one self-contained HTML guide with every section the pane points to" +
            (missing.Length == 0 ? "" : " (missing: " + string.Join(", ", missing) + ")"));

        RunGuideRecipeChecks(check, guide);
        RunGuideContractChecks(check, guide);

        string root = Path.Combine(Path.GetTempPath(), "agentbroker-guide-synthetic-" + Guid.NewGuid().ToString("N"));
        string storage = Path.Combine(root, "storage"), linked = Path.Combine(root, "linked"), outside = Path.Combine(root, "outside");
        string junction = Path.Combine(linked, GuideFolder);
        var opened = new List<string>();
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(storage));
        var module = new AgentBrokerModule(new StatusControl(), new TestSupervisor()) { GuideOpener = path => { opened.Add(path); return true; } };
        try
        {
            Directory.CreateDirectory(storage);
            module.Init(host);
            Pump(() => module.pending.IsCompleted, dispatcher);
            var pane = host.OptionsPanes.Single();
            PaneAction action = pane.Actions.Single(item => item.Label == GuideActionLabel);
            string result = action.InvokeAsync!().GetAwaiter().GetResult();
            string expected = Path.Combine(storage, GuideFolder, GuideResourceName);
            check(action.Group == "AgentBroker" && opened.Count == 1 && opened[0] == expected && File.Exists(expected) &&
                bytes is not null && File.ReadAllBytes(expected).AsSpan().SequenceEqual(bytes) &&
                result.Contains(expected, StringComparison.Ordinal) && !result.Contains("is open", StringComparison.OrdinalIgnoreCase),
                "GUIDE_ACTION: the guide is copied into module storage and the starter opens exactly that copy, once");
            byte[]? agentGuide = GuideBytes(AgentGuideResource);
            string markdownPath = Path.Combine(storage, GuideFolder, AgentGuideResource);
            var markdownAction = pane.Actions.Single(item => item.Label == AgentGuideActionLabel);
            string markdownResult = markdownAction.InvokeAsync!().GetAwaiter().GetResult();
            check(markdownAction.Group == "AgentBroker" && opened.Count == 2 && opened[1] == markdownPath &&
                markdownResult.Contains(markdownPath, StringComparison.Ordinal) && File.Exists(markdownPath) &&
                agentGuide is { Length: > 0 } && agentGuide.AsSpan().StartsWith("AgentBroker agent guide, version "u8) &&
                agentGuide[^1] == (byte)'\n' && File.ReadAllBytes(markdownPath).AsSpan().SequenceEqual(agentGuide),
                "GUIDE_SERVED: the agent guide pane action opens the identical embedded Markdown bytes through their final LF");
            check(GuideTarget(storage, GuideFolder) == expected && GuideTarget(storage, "..") is null &&
                GuideTarget(storage, Path.Combine("..", "outside")) is null,
                "GUIDE_ACTION: a guide folder that leaves module storage is refused");

            // A guide folder that is a junction to somewhere else: nothing is written through it and nothing is opened.
            Directory.CreateDirectory(linked); Directory.CreateDirectory(outside);
            using (var mklink = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c mklink /J \"" + junction + "\" \"" + outside + "\"")
                { StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                  UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true }))
            {
                mklink?.WaitForExit(10000);
            }
            bool made = Directory.Exists(junction) && (File.GetAttributes(junction) & FileAttributes.ReparsePoint) != 0;
            check(made, "WITNESS: GUIDE_ACTION junction fixture was created (a missing fixture fails here, never skips the next check)");
            int before = opened.Count;
            string refused = CopyAndOpenGuide(linked, bytes ?? [1], path => { opened.Add(path); return true; });
            check(made && opened.Count == before && !File.Exists(Path.Combine(outside, GuideResourceName)) &&
                refused.StartsWith("The guide was not opened", StringComparison.Ordinal),
                "GUIDE_ACTION: a guide folder that is a link is refused, and the starter is not called");
        }
        finally
        {
            module.Shutdown();
            Pump(() => module.pending.IsCompleted, dispatcher);
            try { if (Directory.Exists(junction)) Directory.Delete(junction); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
