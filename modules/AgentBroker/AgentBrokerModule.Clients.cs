using System.Globalization;
using AgentBroker.Protocol;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

/// <summary>
/// Separate onboarding states per client (N-agentbroker-client-onboarding-01): broker running, client
/// configured, endpoint, tools, inbox and native wake. Each state comes from its own evidence and none
/// is inferred from another: a saved entry is not a connection, a connection is not an inbox, and a
/// label is never evidence of anything.
/// </summary>
public sealed partial class AgentBrokerModule
{
    private ClientInspection? claudeInspection, codexInspection;
    private bool clientCheckOpen;
    private readonly Dictionary<string, string> clientSetupResults = new(StringComparer.Ordinal);
    // Post-push audit U5: client verdicts are matched against the live worker's endpoint, so ApplyStatus drops them (and bumps
    // clientEpoch, which an in-flight check compares) when that endpoint or this companion's worker ownership changes.
    private string? verdictEndpoint;
    private int clientEpoch;
    // ConfigurationInvoked false: the outcome is final as written (the module stopped before the helper, or the helper stopped
    // itself on a connection change), so ConnectAndCheckAsync adds no obsolete-operation suffix and runs no follow-up check.
    private sealed record ClientSetupOutcome(string Text, bool ConfigurationInvoked);
    private const string ClientSetupCancelledBeforeCommand =
        "Client setup was cancelled because the broker connection changed before a client command started. " +
        "When AgentBroker is running, choose Check client setup before retrying.";

    private static string ClientName(string client) => client == "claude" ? "Claude Code" : "Codex";
    private ClientInspection? Inspection(string client) => client == "claude" ? claudeInspection : codexInspection;
    private static string WorkerExecutable() =>
        Path.Combine(Path.GetDirectoryName(typeof(AgentBrokerModule).Assembly.Location)!, "worker", "AgentBroker.Worker.exe");
    private static string? SnapshotMcpEndpoint(BrokerSnapshot? view)
    {
        if (view?.LoopbackEndpoint is not { } endpoint) return null;
        string candidate = endpoint + "/mcp";
        return AgentClientSetup.IsCanonicalLoopbackEndpoint(candidate) ? candidate : null;
    }
    private static string? UsableClientHttpEndpoint(ControlResponse? connection) =>
        AgentClientSetup.HasVerifiedConnection(connection) ? AgentClientSetup.EndpointFromConnection(connection) : null;

    /// <summary>On demand only (the pane action, the tray item, after a Connect action). The status poll
    /// never launches a vendor CLI: a check spawns the client's CLI, and Claude's get also runs its own
    /// connection check against the entry.</summary>
    private async Task<string> CheckClientSetupAsync(string? only = null)
    {
        if (shutDown || !settings.Enabled || dataDirectory is null || run is null)
            return "Enable AgentBroker before checking client setup.";
        if (clientCheckOpen) return "A client setup check is already running.";
        clientCheckOpen = true;
        int current = generation, epoch = clientEpoch;
        CancellationToken token = run.Token;
        string directory = dataDirectory, worker = WorkerExecutable();
        try
        {
            ControlResponse? connection = await SendAsync(new("connection"));
            if (shutDown || generation != current || clientEpoch != epoch || token.IsCancellationRequested)
                return "The client setup check was cancelled because the broker connection changed.";
            string endpoint = UsableClientHttpEndpoint(connection) ?? "";
            foreach (string client in only is null ? new[] { "claude", "codex" } : new[] { only })
            {
                ClientInspection inspection = await ClientSetup.InspectAsync(client, worker, directory, endpoint, McpNow(), token,
                    httpConnectionVerified: AgentClientSetup.HasVerifiedConnection(connection));
                if (shutDown || generation != current || clientEpoch != epoch || token.IsCancellationRequested)
                    return "The client setup check was cancelled because the broker connection changed.";
                if (client == "claude") claudeInspection = inspection; else codexInspection = inspection;
                NotifyInfoChanged();
            }
            return only is null
                ? "Client setup checked. " + ClientName("claude") + ": " + ClientHeadline("claude") + " " + ClientName("codex") + ": " + ClientHeadline("codex")
                : ClientName(only) + ": " + ClientHeadline(only);
        }
        finally { clientCheckOpen = false; }
    }

    // Lane 1130-pane (the owner's decision of 2026-11-30): "Configuration: not checked" until someone pressed a button made a
    // working setup look unfinished. The module now runs the same read-only check once per broker connection: after the
    // broker first reports ready, and again when a settings restart, a new endpoint or a change of worker ownership drops
    // the verdicts (Restart, clientEpoch, U5). The status poll itself still launches nothing; a manual check or a running one is not repeated.
    internal bool AutoCheckClients;
    private int automaticCheckEpoch = -1;
    internal int AutomaticClientChecks;
    // The running automatic check, so a Connect that finishes meanwhile waits for it instead of skipping its follow-up.
    private Task automaticCheck = Task.CompletedTask;

    private void StartAutomaticClientCheck(WorkerStatus state)
    {
        if (!AutoCheckClients || !state.Connected || snapshot?.Mcp?.EndpointReady != true || automaticCheckEpoch == clientEpoch ||
            clientCheckOpen || shutDown || !settings.Enabled) return;
        automaticCheckEpoch = clientEpoch;
        AutomaticClientChecks++;
        automaticCheck = AutomaticClientCheckAsync();
    }

    private async Task AutomaticClientCheckAsync()
    {
        // The pane shows the outcome as the Configuration line; a failure leaves "not checked" or the check's own failure
        // text there, which is what the owner would see after pressing the button.
        try { await CheckClientSetupAsync(); }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidOperationException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
    }

    private async Task<string> ConnectAndCheckAsync(string client)
    {
        if (shutDown || !settings.Enabled || dataDirectory is null || run is null)
            return "Enable AgentBroker before connecting a client.";
        int current = generation, epoch = clientEpoch;
        CancellationToken token = run.Token;
        ClientSetupOutcome result = await ConfigureClientAsync(client);
        // The module can finish before entering client setup, including cancellation during the control probe, and the helper
        // can stop itself before an add when the connection changes. That outcome already describes the action; do not
        // append an obsolete-vendor-operation suffix.
        if (!result.ConfigurationInvoked)
        {
            if (!shutDown && generation == current && clientEpoch == epoch && !token.IsCancellationRequested)
            {
                clientSetupResults[client] = result.Text;
                NotifyInfoChanged();
            }
            return result.Text;
        }
        if (shutDown || generation != current || clientEpoch != epoch || token.IsCancellationRequested)
            return ObsoleteSetupResult(result.Text);
        // Lane 1130-pane (Codex 4213): an automatic check still open would make the follow-up return "already running"
        // and leave this client's line stale, so the follow-up waits for it first.
        if (!automaticCheck.IsCompleted)
        {
            await automaticCheck;
            // Codex 4216: a restart or a new endpoint during that wait makes this Connect obsolete; its follow-up must not
            // launch a vendor check against the new connection.
            if (shutDown || generation != current || clientEpoch != epoch || token.IsCancellationRequested)
                return ObsoleteSetupResult(result.Text);
        }
        await CheckClientSetupAsync(client);
        if (shutDown || generation != current || clientEpoch != epoch || token.IsCancellationRequested)
            return ObsoleteSetupResult(result.Text);
        clientSetupResults[client] = result.Text;
        NotifyInfoChanged();
        return result.Text;
    }

    // ConfigureAsync returns application-owned guidance, never raw vendor diagnostics. Its completed or uncertain
    // outcome still matters when a restart prevents publishing it into the new connection's cached status.
    private static string ObsoleteSetupResult(string result) => result +
        " The broker connection changed while this action was running. When AgentBroker is running, choose Check client setup before retrying.";

    private string ClientHeadline(string client)
    {
        if (!settings.Enabled) return "AgentBroker is disabled.";
        var inspection = Inspection(client);
        return inspection?.State switch
        {
            null => "configuration not checked yet.",
            ClientConfiguration.CliMissing => "CLI not found.",
            ClientConfiguration.PolicyBlocked => "blocked by managed policy.",
            ClientConfiguration.Absent => "not configured.",
            ClientConfiguration.DifferentEntry => "an entry with AgentBroker's name needs review.",
            ClientConfiguration.ConnectionUnverified => "HTTP entry not verified; the broker connection is unavailable.",
            ClientConfiguration.Disabled => "configured but disabled.",
            ClientConfiguration.Unrecognized => "configuration not recognized (unsupported CLI output).",
            ClientConfiguration.Configured => InboxCounts(client).Attributed > 0
                ? "configured, with an inbox registered through this client."
                : NativeReceivers(client) > 0 ? "configured; its chats receive on their own addresses."
                : "configured; no inbox registered through this client yet.",
            _ => "configuration check did not complete."
        };
    }

    // PANE-TEXT (1.10.5): one state per line of evidence. Token names the state in the pane's summary line; Action is a short
    // pane-only next step for a warning whose tray line has no room for one. A plain string converts to a state with no
    // token, which notes, the engine report and the last setup result use. Pane (lane 1108-u, N-broker-pane-text-01) is the
    // pane's own short form of a state whose tray sentence goes on to explain itself: the fact and the next step only. The
    // tray keeps Line whole, and the guide carries the explanation.
    private readonly record struct ClientState(string? Token, string Line, string? Action = null, bool NoAction = false, string? Pane = null)
    {
        internal bool Ok => Line.StartsWith('\u2713');
        internal bool NeedsAttention => !NoAction && (Token is not null ? !Ok :
            Line.StartsWith('\u26A0') || Line.StartsWith('\u2717'));
        public static implicit operator ClientState(string line) => new(null, line);
    }

    // The pane's compact form: one summary line that starts with the client's name, its headline and a glyph per state, then
    // one line for each state that is not ok, with its action. A healthy client is a single line unless it has supplementary
    // notes or a stored setup result (review FU-3). The tray keeps one item per state (ClientStateLines), so the full
    // sentence for each state stays one click away.
    private string ClientDisplay(string client)
    {
        var states = ClientStates(client).ToList();
        // A plain line (no glyph, P7) shows its token without one.
        string tokens = string.Join(" \u00B7 ", states.Where(state => state.Token is not null).Select(state =>
            (state.Line[0] is '\u2713' or '\u26A0' or '\u2717' ? state.Line[..1] + " " : "") + state.Token));
        var lines = new List<string> { ClientName(client) + ": " + ClientHeadline(client) + (tokens.Length == 0 ? "" : " " + tokens) };
        lines.AddRange(states.Where(state => !state.Ok).Select(state => (state.Pane ?? state.Line) + (state.Action is null ? "" : " " + state.Action)));
        return string.Join("\n", lines);
    }

    private bool ClientsAreHealthy()
    {
        if (snapshot is null || snapshot.AdapterErrors.Count != 0 ||
            ClientNotes().Any(note => note.Adapter is not ("claude-native" or "codex-native"))) return false;
        return new[] { "claude", "codex" }.All(client => !ClientNeedsAttention(client));
    }

    private bool ClientNeedsAttention(string client)
    {
        ClientState[] states = ClientStates(client).ToArray();
        string adapter = client == "claude" ? "claude-native" : "codex-native";
        // The pane bounds note rendering. A truncated list remains attention even when its visible notes need no action.
        return !states.Any(state => state.Token is not null) || states.Any(state => state.NeedsAttention) ||
            ClientNotes().Count(note => note.Adapter == adapter) > 8;
    }

    private IEnumerable<(string Adapter, string Text)> ClientNotes()
    {
        if (snapshot?.AdapterNotes is not { } notes) yield break;
        foreach (var pair in notes)
        {
            if (pair.Key == ControlProtocol.PeerDiscoveryNoteKey) continue;
            string[] parts = pair.Value.Split(ControlProtocol.NoteSeparator, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) yield return (pair.Key, "");
            foreach (string text in parts) yield return (pair.Key, text);
        }
    }

    // Codes are compared before StripCode or display truncation. Unrecognized codes need attention.
    private static bool IsNoActionClientNote(string adapter, string note)
    {
        int separator = note.IndexOf(": ", StringComparison.Ordinal);
        string code = separator < 0 ? "" : note[..separator];
        return (adapter == "claude-native" && code == "claude_update_tolerant_delivery") ||
            (adapter == "codex-native" && code == "codex_update_tolerant_delivery");
    }

    private string ClientsSummaryText()
    {
        string[] clients = ["claude", "codex"];
        int ok = clients.Count(client => !ClientNeedsAttention(client));
        int notes = ClientNotes().Count();
        int off = (!settings.ClaudeDiscovery || !settings.ClaudePeerCredentials ? 1 : 0) +
            (!settings.CodexDiscovery || !settings.CodexQueueWake ? 1 : 0);
        return Count(ok) + " OK, " + Count(notes) + (notes == 1 ? " note" : " notes") +
            (off == 0 ? "" : ", " + Count(off) + " off");
    }

    private IEnumerable<string> ClientStateLines(string client, bool wrapTrayNotes = false) =>
        ClientStates(client, wrapTrayNotes).Select(state => state.Line);

    private IEnumerable<ClientState> ClientStates(string client, bool wrapTrayNotes = false)
    {
        string name = ClientName(client);
        // Broker running.
        if (!settings.Enabled) { yield return new ClientState("broker", "\u2717 Broker: disabled. Enable AgentBroker first."); yield break; }
        yield return new ClientState("broker", snapshot is null ? "\u2717 Broker: not running (" + Safe(status, 80) + ")."
            : ownsWorker ? "\u2713 Broker: running." : "\u2713 Broker: running in another companion; this one is on standby.");

        // Client configured: the exact entry and its effective scope, from the client's own read command.
        var inspection = Inspection(client);
        string exit = inspection is null ? "" : inspection.Health == "timed_out" ? "timed out"
            : "exit " + inspection.ExitCode.ToString(CultureInfo.InvariantCulture);
        yield return new ClientState("config", inspection?.State switch
        {
            null => "\u26A0 Configuration: not checked. Choose Check client setup; it runs " + name + "'s read-only mcp get for this entry only.",
            ClientConfiguration.CliMissing => client == "claude"
                ? "\u2717 Configuration: the Claude Code CLI was not found. The companion starts claude.exe from PATH or the standard user install, never a script shim such as claude.cmd."
                : "\u2717 Configuration: the Codex CLI was not found. The companion starts codex.exe from PATH, never a script shim such as codex.cmd.",
            ClientConfiguration.PolicyBlocked => inspection.Health == "disabled_by_requirements"
                ? "\u2717 Configuration: Codex reports this entry disabled by requirements. Ask the policy owner to permit this exact local server, then start a fresh chat."
                : "\u2717 Configuration: blocked by managed policy (" + exit + "). Ask the policy owner to approve this exact local server.",
            ClientConfiguration.Absent => "\u2717 Configuration: absent. Use Connect " + (client == "claude" ? "Claude" : "Codex") + " MCP to add it for this user.",
            ClientConfiguration.DifferentEntry => "\u2717 Configuration: an entry named " + AgentClientSetup.ServerName +
                " exists but does not match this broker's supported connection. Review it in " + name + "'s MCP settings; AgentBroker never replaces it.",
            ClientConfiguration.ConnectionUnverified => "\u26A0 Configuration: HTTP entry not verified because the broker connection is unavailable. Refresh status, then check client setup again.",
            ClientConfiguration.Disabled => client == "claude"
                ? "\u2717 Configuration: this broker's entry exists, but Claude Code reports it rejected or disabled in its settings."
                : inspection.Health == "disabled_reason_reported"
                    ? "\u2717 Configuration: Codex reports this entry disabled. Review its MCP settings and disabled reason; no setting was changed."
                    : "\u2717 Configuration: this broker's entry exists, but it is disabled in Codex (enabled = false).",
            ClientConfiguration.Unrecognized => "\u26A0 Configuration: " + name + "'s report was not in a recognized form, so this CLI version is unsupported here. Nothing was changed.",
            ClientConfiguration.Configured => "\u2713 Configuration: the exact entry for this broker, " + ScopeText(inspection!.Scope) + ", " +
                (inspection.Transport == "http" ? "local HTTP" : "stdio bridge") + ". Checked " + Age(inspection.CheckedUtc, McpNow()) + ".",
            ClientConfiguration.Cancelled => "\u26A0 Configuration: the check was cancelled.",
            _ => "\u26A0 Configuration: the check did not complete (" + exit + "). Try again."
        }, Pane: inspection is null ? ConfigNotCheckedPane : null);

        // Endpoint: the worker's own listener readiness, plus Claude's own connection check when it ran one.
        var mcp = snapshot?.Mcp;
        const string Endpoint = "endpoint";
        if (mcp is null) yield return new ClientState(Endpoint, "\u26A0 Endpoint: status unknown.");
        else if (!mcp.EndpointReady) yield return new ClientState(Endpoint, "\u2717 Endpoint: the broker's MCP endpoint is not accepting connections.");
        else if (inspection?.State == ClientConfiguration.ConnectionUnverified)
            yield return new ClientState(Endpoint, "\u26A0 Endpoint: the broker last reported ready, but this HTTP entry could not be verified. Refresh status, then check client setup again.");
        else if (inspection?.State == ClientConfiguration.DifferentEntry) yield return new ClientState(Endpoint, "\u2717 Endpoint: ready, but this client's entry is not verified for this connection.");
        else if (client == "claude" && inspection?.State == ClientConfiguration.Configured && inspection!.Health != "unknown")
            yield return new ClientState(Endpoint, inspection.Health == "connected"
                ? "\u2713 Endpoint: reachable; the Claude CLI connected and listed tools during the check."
                : "\u2717 Endpoint: ready, but the Claude CLI reported " + HealthText(inspection.Health) + " during the check.");
        else if (SnapshotMcpEndpoint(snapshot) is { } endpoint)
            yield return new ClientState(Endpoint, "\u2713 Endpoint: ready at " + endpoint + ".");
        else yield return new ClientState(Endpoint, "\u26A0 Endpoint: ready; its address is not verified.");

        // Tools available: only traffic this client identified itself in, never another client's. A client with no tool list
        // since the broker started is the session the reconnect advice is for, so its pane line says how.
        string tools = ToolsLine(mcp, client == "claude" ? McpClientFamily.Claude : McpClientFamily.Codex, out bool reconnect, out bool unnamed);
        yield return new ClientState("tools", tools, reconnect ? ReconnectAction(client) : null, NoAction: unnamed);

        // Live inbox: generic sessions in the directory, attributed only by their own registration request.
        var inbox = InboxCounts(client);
        int nativeReceivers = NativeReceivers(client);
        string inboxToken = inbox.Attributed > 0 ? "inbox " + Count(inbox.Attributed) : "inbox";
        if (inbox.Unknown) yield return new ClientState(inboxToken, "\u26A0 Inbox: unknown until the broker reports its sessions.");
        else if (inbox.Attributed > 0)
            yield return new ClientState(inboxToken, "\u2713 Inbox: " + Count(inbox.Attributed) + " registered through this client (" + Count(inbox.AttributedPresent) +
                " present, " + Count(inbox.Attributed - inbox.AttributedPresent) + " away).");
        // Lane 1130-pane (the owner's decision of 2026-11-30): a chat that receives on its own native address needs no
        // registered mailbox, so a client with one is not missing an inbox.
        else if (nativeReceivers > 0)
            yield return new ClientState(inboxToken, "\u2713 Inbox: not needed; " + Count(nativeReceivers) +
                (nativeReceivers == 1 ? " chat here receives on its own address." : " chats here receive on their own addresses."));
        else if (inbox.Unattributed > 0)
            yield return new ClientState(inboxToken, "\u26A0 Inbox: none identified as " + name + ". " + Count(inbox.Unattributed) + " MCP inbox" + (inbox.Unattributed == 1 ? " here carries" : "es here carry") +
                " no client identity (" + Count(inbox.UnattributedPresent) + " present, " + Count(inbox.Unattributed - inbox.UnattributedPresent) + " away).");
        else yield return new ClientState(inboxToken, "\u2717 Inbox: none registered. An agent registers with register_agent; an MCP connection alone is not an inbox.", Pane: InboxNonePane);

        // Native receive and wake support.
        yield return NativeState(client) with { Pane = NativePane(client) };
        // A note about some sessions (lane broker-163: elevated Claude Code sessions), beside the healthy line, not instead.
        // The pane keeps each note whole within the worker's description bound; the tray uses bounded continuation items.
        string adapter = client == "claude" ? "claude-native" : "codex-native";
        foreach (var note in ClientNotes().Where(note => note.Adapter == adapter).Take(8))
        {
            string description = Safe(StripCode(note.Text), 320);
            bool noAction = IsNoActionClientNote(adapter, note.Text);
            if (wrapTrayNotes)
                foreach (string part in TrayNoteLines(description))
                    yield return new ClientState(null, part, NoAction: noAction);
            // Lane 1130-pane: a note that asks for nothing (a publisher-verified build woken by its signature) is information,
            // so it carries no warning sign.
            else yield return new ClientState(null, (noAction ? "" : "\u26A0 ") + description, NoAction: noAction);
        }
        // Lane 1109-q: the report-only engine-binding line is gone for Codex (DESIGN section 4): a row now exists only for a bound
        // lock holder, so it would always read bound. Its queued-wake lines take its place.
        if (client == "codex") foreach (var state in CodexWakeStates()) yield return state;

        if (clientSetupResults.TryGetValue(client, out string? result)) yield return "Last setup action: " + result;
    }

    private static string ScopeText(string scope) => scope switch
    {
        "user" => "user scope (every project)",
        "project" => "project scope (that project only)",
        "local" => "local scope (that project only, this user)",
        "managed" => "managed by policy",
        "" => "scope not reported by Codex",
        _ => "scope not recognized"
    };

    private static string HealthText(string health) => health switch
    {
        "tools_unavailable" => "a connection whose tool list failed",
        "needs_authentication" => "that it needs authentication",
        "failed" => "a failed connection",
        "connection_error" => "a connection error",
        "pending_approval" => "that the entry is pending approval",
        "rejected" => "that the entry is rejected in its settings",
        "disabled" => "that the entry is disabled",
        _ => "an unrecognized state"
    };

    // Pane only (lane 1108-u, N-broker-pane-text-01): the two fixed short forms. Their tray sentences go on to say that the
    // check runs the client's read-only mcp get for this entry only, and that an MCP connection alone is not an inbox.
    internal const string ConfigNotCheckedPane = "\u26A0 Configuration: not checked. Choose Check client setup.";
    internal const string InboxNonePane = "\u2717 Inbox: none registered. An agent registers with register_agent.";

    // Pane only: the short reconnect step; the guide carries the full client connection instructions.
    internal static string ReconnectAction(string client) => client == "claude"
        ? "To reconnect, use /mcp or restart the session." : "To reconnect, restart the session.";

    private string ToolsLine(McpStatusView? mcp, McpClientFamily family, out bool reconnect, out bool unnamed)
    {
        reconnect = false;
        unnamed = false;
        var clients = mcp?.Clients;
        if (clients is null || clients.Length != 3 || clients.Any(row => row is null || !Enum.IsDefined(row.Family)) ||
            clients.Select(row => row.Family).Distinct().Count() != 3)
            return "\u26A0 Tools: client traffic unknown.";
        var now = McpNow();
        var row = clients.Single(item => item.Family == family);
        var other = clients.Single(item => item.Family == McpClientFamily.Other).LastToolsListUtc;
        string unidentified = other is { } seen && seen <= now.AddSeconds(5)
            ? "; MCP traffic not attributed to Claude or Codex listed tools " + Age(seen, now) : "";
        if (row.LastToolsListUtc is { } listed && listed <= now.AddSeconds(5))
            return "\u2713 Tools: listed by this client " + Age(listed, now) + ".";
        // Lane 1130-pane (the owner's decision of 2026-11-30): when MCP traffic not attributed to Claude or Codex listed
        // tools, this client may be part of it (an older client, or a request off its own initialize's connection), so
        // the line is information without a reconnect step. The warning and its advice stay when no list is attributable
        // to this client and no unattributed list was seen; a list from the other client alone leaves them.
        if (unidentified.Length != 0)
        {
            unnamed = true;
            return "Tools: not attributed to this client" + unidentified + ".";
        }
        DateTimeOffset? contact = new[] { row.LastInitializeUtc, row.LastSuccessfulRequestUtc, row.LastSuccessfulToolUtc }.Max();
        reconnect = true;
        return contact is { } any && any <= now.AddSeconds(5)
            ? "\u26A0 Tools: this client connected " + Age(any, now) + ", but no tool list was attributed to it."
            : "\u26A0 Tools: no traffic from this client since the broker started.";
    }

    // Lane 1130-pane: this client's native chats that receive mail on their own address (Receive), from the worker's directory.
    private int NativeReceivers(string client)
    {
        string adapter = client == "claude" ? "claude-native" : "codex-native";
        return snapshot?.Sessions is { } sessions ? sessions.Count(session => session is not null && session.Adapter == adapter && session.CanReceive) : 0;
    }

    private (bool Unknown, int Attributed, int AttributedPresent, int Unattributed, int UnattributedPresent) InboxCounts(string client)
    {
        var sessions = snapshot?.Sessions;
        if (sessions is null || sessions.Any(session => session is null)) return (true, 0, 0, 0, 0);
        var family = client == "claude" ? McpClientFamily.Claude : McpClientFamily.Codex;
        var attributions = (snapshot!.Mcp?.Inboxes ?? []).Where(inbox => inbox is not null)
            .GroupBy(inbox => (inbox.SessionId, inbox.Incarnation)).ToDictionary(group => group.Key, group => group.Last().Family);
        int attributed = 0, attributedPresent = 0, unattributed = 0, unattributedPresent = 0;
        foreach (var session in sessions.Where(session => session.Adapter == "mcp"))
        {
            bool present = session.Activity != "Away";
            if (!attributions.TryGetValue((session.SessionId, session.Incarnation), out var owner))
            { unattributed++; if (present) unattributedPresent++; }
            else if (owner == family) { attributed++; if (present) attributedPresent++; }
        }
        return (false, attributed, attributedPresent, unattributed, unattributedPresent);
    }

    // The wake token carries the count the owner asked for ("wake 3/3"), or why there is none.
    private ClientState NativeState(string client)
    {
        string line = NativeLine(client);
        bool claude = client == "claude";
        bool discovery = claude ? settings.ClaudeDiscovery : settings.CodexDiscovery;
        bool wake = claude ? settings.ClaudePeerCredentials : RunningCodexWake;
        string adapter = claude ? "claude-native" : "codex-native";
        if (!discovery) return new("discovery off", line, NoAction: true);
        if (snapshot is null || snapshot.AdapterErrors.ContainsKey(adapter)) return new("wake", line);
        if (!wake) return new("wake off", line, NoAction: true);
        var native = snapshot.Sessions.Where(session => session?.Adapter == adapter).ToArray();
        string token = "wake " + Count(native.Count(session => session.CanWake)) + "/" + Count(native.Length);
        // With wake on and no session discovered yet there is nothing for the owner to do: a session is discovered when one
        // runs. It folds like the unwakeable case and the folded header still names it ("wake 0/0"); adapter or discovery
        // errors stay actionable above (DECISIONS 107, U-q1).
        return native.Length == 0 ? new(token, line, NoAction: true) : new(token, line);
    }

    private string NativeLine(string client) => NativeLine(client, out _);

    // The pane's short form of the two owner-chosen native states (lane 1108-u): the fact alone, since the owner chose it;
    // null where the tray line is the pane's line.
    private string? NativePane(string client)
    {
        NativeLine(client, out string? pane);
        return pane;
    }

    private string NativeLine(string client, out string? pane)
    {
        pane = null;
        bool claude = client == "claude";
        bool discovery = claude ? settings.ClaudeDiscovery : settings.CodexDiscovery;
        bool wake = claude ? settings.ClaudePeerCredentials : RunningCodexWake;
        string adapter = claude ? "claude-native" : "codex-native", name = claude ? "Claude" : "Codex";
        if (!discovery)
        {
            string off = "\u26A0 Native: discovery of open " + name + " sessions is off";
            pane = off + ".";
            return off + "; MCP agents still wait or poll.";
        }
        if (snapshot is null) return "\u26A0 Native: unknown until the broker reports.";
        if (snapshot.AdapterErrors.TryGetValue(adapter, out string? error))
            return "\u2717 Native: the " + name + " adapter reports " + Safe(error, 160) + ".";
        var native = snapshot.Sessions.Where(session => session?.Adapter == adapter).ToArray();
        int wakeable = native.Count(session => session.CanWake);
        // Codex review 005: wake off states the fact only. A discovered session can have no wake route (the worker's CanWake,
        // counted below once wake is on), and the count can be zero, so neither line says the switch would wake anything; the
        // tray names the switch, at most 120 characters so the tray item shows all of it, and the guide gives its conditions.
        if (!wake && !claude)
        {
            // P7 (round 3): Codex's queued wake is off by default and asks for nothing; a real fault still warns above.
            string off = "Codex: " + Count(native.Length) + (native.Length == 1 ? " open chat found" : " open chats found") + "; queued wake is off.";
            pane = off;
            return off;
        }
        if (!wake)
        {
            string wakeOff = "\u26A0 Native wake off: " + Count(native.Length) + " open " + name + " session" + (native.Length == 1 ? "" : "s") + " discovered.";
            pane = wakeOff;
            return wakeOff + WakeOffAction(client);
        }
        if (native.Length == 0) return "\u26A0 Native wake on; no open " + name + " session is discovered yet.";
        // Lane 1109-q (DESIGN section 4): for Codex the three facts in one line: found, woken by a queued notice, reading mail.
        if (!claude) return "\u2713 Codex: " + Count(native.Length) + (native.Length == 1 ? " open chat found; " : " open chats found; ") +
            Count(wakeable) + " can be woken by a queued notice; the rest read mail when they check.";
        return "\u2713 Native wake on: " + Count(wakeable) + " of " + Count(native.Length) + " discovered " + name + " sessions can be woken.";
    }

    // What a wake-off tray line asks for: Claude's own switch, or Codex's queued wake (lane 1109-q, D5). Within the tray's
    // 120 characters for either client's longest fact line.
    internal static string WakeOffAction(string client) => client == "claude"
        ? " Enable Wake existing Claude sessions to allow idle wake." : " Turn on " + CodexQueueWakeLabel + ".";

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);

    // A note's status text is "code: description"; the pane shows the description.
    private static string StripCode(string note) => note.IndexOf(": ", StringComparison.Ordinal) is int at and >= 0 ? note[(at + 2)..] : note;

    private static IEnumerable<string> TrayNoteLines(string description)
    {
        string remaining = description;
        bool first = true;
        do
        {
            string prefix = first ? "\u26A0 " : "  ";
            int length = Math.Min(120 - prefix.Length, remaining.Length);
            if (length < remaining.Length)
            {
                int space = remaining.LastIndexOf(' ', length - 1, length);
                if (space > 0) length = space;
                // Keep a Unicode scalar together when an unbroken word needs a hard wrap.
                if (char.IsHighSurrogate(remaining[length - 1]) && char.IsLowSurrogate(remaining[length])) length--;
            }
            yield return prefix + remaining[..length];
            remaining = remaining[length..].TrimStart(' ');
            first = false;
        } while (remaining.Length > 0);
    }

    private IEnumerable<TrayItem> ClientTrayItems()
    {
        foreach (string client in new[] { "claude", "codex" })
        {
            string current = client;
            yield return new TrayItem
            {
                Label = Safe(ClientName(current) + ": " + ClientHeadline(current), 120),
                BuildChildren = () =>
                {
                    var children = ClientStateLines(current, wrapTrayNotes: true).Select(line => new TrayItem { Label = Safe(line, 120) }).ToList();
                    children.Add(new TrayItem { Label = "Check client setup", Click = () => _ = CheckClientSetupAsync() });
                    if (Inspection(current)?.State == ClientConfiguration.Absent)
                        children.Add(new TrayItem { Label = "Connect " + (current == "claude" ? "Claude" : "Codex") + " MCP",
                            Click = () => _ = ConnectAndCheckAsync(current) });
                    return children;
                }
            };
        }
    }
}
