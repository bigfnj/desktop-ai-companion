using AgentBroker.Core;
using AgentBroker.Protocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Net;
using System.Text.Json.Nodes;

namespace AgentBroker.Worker;

internal enum McpObservedOperation { Other, Initialize, ListTools, CallTool }

/// <summary>Passive, process-local protocol evidence. Retains three fixed rows, UTC times and a bounded
/// list of inbox addresses whose own registration call carried a verified Claude or Codex identity.</summary>
internal sealed class McpActivityTracker
{
    // Matches the store's registration bound, so a full directory of generic inboxes stays attributable.
    internal const int MaximumAttributedInboxes = 256;
    private readonly object gate = new();
    private readonly McpClientActivityView[] clients = [new(McpClientFamily.Other), new(McpClientFamily.Claude), new(McpClientFamily.Codex)];
    // Oldest first. Holds a session ID, an incarnation and a family only: no label, no client name.
    private readonly List<McpInboxAttributionView> inboxes = [];
    // Lane 1130-pane (AgentBroker 1.10.12, the owner's decision of 2026-11-30): the endpoint is stateless, so only an
    // initialize carries the client's name. A later request that names no client, on the SAME loopback connection, is
    // credited to the family that connection's own successful initialize named, never to another connection's; a request
    // that names an unrecognized client stays Other. Kestrel connection IDs, oldest first, one entry each, bounded; a
    // label only, never an authentication, routing or authorization input, and never an inbox attribution.
    internal const int MaximumRememberedConnections = 256;
    private readonly Dictionary<string, McpClientFamily> connectionFamilies = new(StringComparer.Ordinal);
    private readonly Queue<string> connectionOrder = new();
    private bool ready;
    private DateTimeOffset? lastRequest, lastToolsList;

    public void SetReady(bool value) { lock (gate) ready = value; }
    public McpStatusView Snapshot()
    {
        lock (gate) return new(ready, lastRequest, lastToolsList, [.. clients], inboxes.Count == 0 ? null : [.. inboxes]);
    }

    /// <summary>Attributes an inbox only to the family that the successful registration request itself
    /// identified. An Other registration (an older stateless request) leaves any earlier attribution of
    /// the same address untouched rather than inheriting a family from another request.</summary>
    public void ObserveRegistration(McpClientFamily family, string sessionId, Guid incarnation)
    {
        if (family is not (McpClientFamily.Claude or McpClientFamily.Codex) || incarnation == Guid.Empty ||
            !sessionId.StartsWith("mcp:", StringComparison.Ordinal) || sessionId.Length > 64) return;
        lock (gate)
        {
            if (!ready) return;
            inboxes.RemoveAll(inbox => inbox.SessionId == sessionId && inbox.Incarnation == incarnation);
            if (inboxes.Count >= MaximumAttributedInboxes) inboxes.RemoveAt(0);
            inboxes.Add(new(sessionId, incarnation, family));
        }
    }
    public void Observe(McpClientFamily family, McpObservedOperation operation)
    {
        lock (gate)
        {
            if (!ready) return;
            var now = DateTimeOffset.UtcNow;
            if (lastRequest is { } previousUtc && previousUtc > now) now = previousUtc;
            lastRequest = now;
            int index = family is McpClientFamily.Claude or McpClientFamily.Codex ? (int)family : 0;
            var previous = clients[index];
            clients[index] = previous with
            {
                LastSuccessfulRequestUtc = now,
                LastInitializeUtc = operation == McpObservedOperation.Initialize ? now : previous.LastInitializeUtc,
                LastToolsListUtc = operation == McpObservedOperation.ListTools ? now : previous.LastToolsListUtc,
                LastSuccessfulToolUtc = operation == McpObservedOperation.CallTool ? now : previous.LastSuccessfulToolUtc
            };
            if (operation == McpObservedOperation.ListTools) lastToolsList = now;
        }
    }

    /// <summary>Records the family a connection's own SUCCESSFUL initialize named. A later successful initialize on the same
    /// connection replaces it, an Other one included, so a connection never keeps a name it stopped giving. Each connection
    /// has exactly one entry in the order, so eviction removes only the oldest connection (Codex's review of f2e689d1).</summary>
    public void RememberConnection(string connectionId, McpClientFamily family)
    {
        if (string.IsNullOrEmpty(connectionId) || connectionId.Length > 128) return;
        if (family is not (McpClientFamily.Claude or McpClientFamily.Codex)) family = McpClientFamily.Other;
        lock (gate)
        {
            if (!connectionFamilies.ContainsKey(connectionId))
            {
                // Other is the lookup default, so a connection that never named a recognized client takes no entry and
                // anonymous churn cannot evict useful labels (Codex, 4207).
                if (family == McpClientFamily.Other) return;
                while (connectionOrder.Count >= MaximumRememberedConnections)
                    connectionFamilies.Remove(connectionOrder.Dequeue());
                connectionOrder.Enqueue(connectionId);
            }
            connectionFamilies[connectionId] = family;
        }
    }

    /// <summary>Test seam, null in production: runs with the connection id just before a successful initialize is
    /// recorded, so a check can read the family the connection had until then (lane 1130-pane, Codex 4211).</summary>
    internal Action<string>? BeforeConnectionRecorded { get; set; }

    /// <summary>The family this connection's own initialize named, or Other.</summary>
    public McpClientFamily ConnectionFamily(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId)) return McpClientFamily.Other;
        lock (gate) return connectionFamilies.TryGetValue(connectionId, out var family) ? family : McpClientFamily.Other;
    }

    internal static McpClientFamily Classify(string? name)
    {
        if (name is null || name.Length > 64) return McpClientFamily.Other;
        // Verified public client implementation names. These are self-reported UI labels,
        // never an authentication, session-routing or authorization input.
        if (name.Equals("claude-code", StringComparison.OrdinalIgnoreCase)) return McpClientFamily.Claude;
        if (name.Equals("codex-mcp-client", StringComparison.OrdinalIgnoreCase)) return McpClientFamily.Codex;
        return McpClientFamily.Other;
    }
}

internal sealed class McpActivityFilters(McpActivityTracker tracker, Guid brokerId, BrokerRuntime? runtime = null)
{
    private const string ObservationKey = "agentbroker.mcp-observation";

    // This object lives only in one HTTP request's Items. It contains no request id,
    // client name/version, header, label, text or server reference. A successful register_agent
    // call adds only the session ID and incarnation that call created.
    // RequestFamily is what THIS request itself named (inbox attribution uses only that); Family may also come from the
    // connection's own initialize (activity rows use it).
    private sealed class Observation(McpClientFamily family, McpClientFamily requestFamily, McpObservedOperation operation,
        string connection)
    {
        public string Connection { get; } = connection;
        private int successful = operation is McpObservedOperation.Initialize or McpObservedOperation.Other ? 1 : 0;
        private int recorded;
        public McpClientFamily Family = family;
        public McpClientFamily RequestFamily = requestFamily;
        public McpObservedOperation Operation { get; } = operation;
        public (string SessionId, Guid Incarnation)? Registration;
        public void MarkSuccessful(McpClientFamily value)
        {
            // A request that named itself keeps that name; one that did not keeps what its connection named.
            if (value != McpClientFamily.Other) { Family = value; RequestFamily = value; }
            Volatile.Write(ref successful, 1);
        }
        public bool TakeSuccess() => Volatile.Read(ref successful) == 1 && Interlocked.Exchange(ref recorded, 1) == 0;
    }

    public McpMessageFilter Incoming() => next => async (context, token) =>
    {
        if (context.JsonRpcMessage is JsonRpcRequest request && LocalContext(context) is { } http)
        {
            var operation = request.Method switch
            {
                RequestMethods.Initialize => McpObservedOperation.Initialize,
                RequestMethods.ToolsList => McpObservedOperation.ListTools,
                RequestMethods.ToolsCall => McpObservedOperation.CallTool,
                _ => McpObservedOperation.Other
            };
            string? named = context.Server.ClientInfo?.Name;
            if (operation == McpObservedOperation.Initialize && request.Params is JsonObject parameters &&
                parameters["clientInfo"] is JsonObject client && client["name"] is JsonValue name &&
                name.TryGetValue<string>(out var value)) named = value;
            var family = McpActivityTracker.Classify(named);
            var own = family;
            string connection = http.Connection.Id;
            // Only a request that names no client at all inherits its connection's; one that names an unrecognized client
            // stays Other. An initialize is recorded for its connection only once it succeeds (Outgoing).
            if (operation != McpObservedOperation.Initialize && named is null) family = tracker.ConnectionFamily(connection);
            http.Items[ObservationKey] = new Observation(family, own, operation, connection);
        }
        await next(context, token).ConfigureAwait(false);
    };

    public McpMessageFilter Outgoing() => next => async (context, token) =>
    {
        if (context.JsonRpcMessage is JsonRpcResponse response && LocalContext(context) is { } local)
            BrokerRecoveryGuidance.AppendError(response.Result, local);
        await next(context, token).ConfigureAwait(false);
        if (!token.IsCancellationRequested && context.JsonRpcMessage is JsonRpcResponse &&
            LocalContext(context) is { } http && !http.RequestAborted.IsCancellationRequested &&
            http.Response.StatusCode < 400 && http.Items.TryGetValue(ObservationKey, out var value) &&
            value is Observation observation && observation.TakeSuccess())
        {
            tracker.Observe(observation.Family, observation.Operation);
            if (observation.Operation == McpObservedOperation.Initialize)
            {
                tracker.BeforeConnectionRecorded?.Invoke(observation.Connection);
                tracker.RememberConnection(observation.Connection, observation.RequestFamily);
            }
            if (observation.Registration is { } registration)
                tracker.ObserveRegistration(observation.RequestFamily, registration.SessionId, registration.Incarnation);
        }
    };

    public McpRequestFilter<ListToolsRequestParams, ListToolsResult> ListTools() => next => async (context, token) =>
    {
        var result = await next(context, token).ConfigureAwait(false);
        MarkSuccessful(context, McpObservedOperation.ListTools, token);
        return result;
    };

    public McpRequestFilter<CallToolRequestParams, CallToolResult> CallTool() => next => async (context, token) =>
    {
        if (LocalContext(context) is { } requestContext)
            requestContext.Items[BrokerRecoveryGuidance.OperationKey] = context.Params?.Name;
        // Lane 1109-q (DESIGN 1.5.2, D8, A6): a local call that carries params._meta.threadId is verified for THIS call only,
        // before the tool runs, so whoami can answer from it; the identity lives in this request's Items and nowhere else. Only
        // the metadata object is read, never arguments or headers. Run when the switch is on (a grant may follow) or for whoami
        // (independent of the switch); every other call pays nothing.
        Adapters.CodexCallIdentity? codexCall = null;
        if (context.Params?.Name == BrokerTools.InspectCodexThreadTool && LocalContext(context) is { } diagnosticContext)
        {
            // This report can verify its own metadata, but never enrolls the caller or completes a wake grant.
            diagnosticContext.Items[BrokerTools.ReportThreadKey] = Adapters.CodexQueueAdapter.MetadataThread(context.Params.Meta);
        }
        else if (runtime?.CodexQueue is { } queue && LocalContext(context) is { } callContext &&
            Adapters.CodexQueueAdapter.MetadataThread(context.Params?.Meta) is { } thread &&
            (queue.QueueWake || context.Params?.Name == "whoami"))
        {
            codexCall = queue.VerifyCall(callContext, brokerId, thread, token);
            callContext.Items[Adapters.CodexQueueAdapter.CallIdentityKey] = codexCall;
        }
        CallToolResult result;
        try { result = await next(context, token).ConfigureAwait(false); }
        catch
        {
            if (codexCall is not null) runtime!.CodexQueue!.CompleteCall(codexCall, callSucceeded: false);
            throw;
        }
        // A grant is recorded only after a successful call, and only by the adapter's own switch and tombstone check.
        if (codexCall is not null) runtime!.CodexQueue!.CompleteCall(codexCall, callSucceeded: result.IsError is not true);
        if (result.IsError is not true)
        {
            MarkSuccessful(context, McpObservedOperation.CallTool, token);
            // The tool itself derives the inbox address from these two arguments ("mcp:" + clientId),
            // so a successful call proves exactly this session was registered by this request.
            if (context.Params is { Name: "register_agent", Arguments: { } arguments } &&
                Identifier(arguments, "clientId") is { } clientId && Identifier(arguments, "incarnation") is { } incarnation &&
                LocalContext(context) is { } http && http.Items.TryGetValue(ObservationKey, out var value) &&
                value is Observation observation && observation.Operation == McpObservedOperation.CallTool)
                observation.Registration = ("mcp:" + clientId.ToString("D"), incarnation);
            if (runtime is not null && LocalContext(context) is { } local)
            {
                BrokerRecoveryGuidance.AppendReceipt(result, local);
                McpInboxHints.Append(result, local, runtime);
            }
        }
        return result;
    };

    private static Guid? Identifier(IDictionary<string, System.Text.Json.JsonElement> arguments, string name) =>
        arguments.TryGetValue(name, out var element) && element.ValueKind == System.Text.Json.JsonValueKind.String &&
        Guid.TryParse(element.GetString(), out var value) && value != Guid.Empty ? value : null;

    private void MarkSuccessful(MessageContext context, McpObservedOperation operation, CancellationToken token)
    {
        if (!token.IsCancellationRequested && LocalContext(context) is { } http &&
            http.Items.TryGetValue(ObservationKey, out var value) && value is Observation observation &&
            observation.Operation == operation)
            observation.MarkSuccessful(McpActivityTracker.Classify(context.Server.ClientInfo?.Name));
    }

    private HttpContext? LocalContext(MessageContext context)
    {
        var http = context.Services?.GetService<IHttpContextAccessor>()?.HttpContext;
        return http is not null && !http.Request.IsHttps && http.Connection.RemoteIpAddress is { } address &&
            IPAddress.IsLoopback(address) && http.Items.TryGetValue("agentbroker.identity", out var identity) &&
            identity is Guid id && id == brokerId ? http : null;
    }
}
