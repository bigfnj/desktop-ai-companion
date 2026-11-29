using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBroker.Worker;
using AgentBroker.Worker.Security;

// N-broker-long-outage-client-recovery-01 (lane 1108-n): the broker's side of an HTTP client's reconnect. Claude Code's HTTP
// entry talks to the worker's loopback MCP endpoint directly (modules/AgentBroker/AgentClientSetup.cs:88), and that endpoint
// is stateless (WorkerApplication.cs, SessionMode), so a restarted worker holds no session the client could lose. Worker 1
// answers initialize, the initialized notification and tools/list; it stops; worker 2 starts on the same data root (a newly
// drawn port, which the client is pointed at); the client's next tools/list, sent with whatever Mcp-Session-Id worker 1 gave
// (none while stateless) and no new initialize, must be answered with the same tools. A stateful endpoint gives a session
// worker 2 does not know, and refuses that request. Unauthenticated loopback only, no LAN, no broker discovery; the identity
// key this check creates is deleted by its exact name. The worker is disposed before the checks, one label per check.
internal static class HttpRestartChecks
{
    private const string FirstWorkerAnswers = "HTTP_RESTART_FIRST_WORKER_ANSWERS: the first worker answers initialize and tools/list over unauthenticated loopback HTTP";
    private const string NoSessionToLose = "HTTP_RESTART_NO_SESSION_TO_LOSE: a worker restarted on the same data root answers the same client's next tools/list with no new initialize";

    internal static async Task RunAsync(Action<bool, string> check)
    {
        Console.WriteLine("WITNESS: HTTP_RESTART_EXECUTED");
        using var scratchOwner = OwnedScratch.Create("http-restart");
        string scratch = scratchOwner.Root;
        var options = new WorkerOptions(scratch, "Synthetic HTTP restart", LoopbackPort: 0, LanPort: 0,
            EnableLan: false, AllowUnauthenticatedLoopback: true) { EnableBrokerDiscovery = false };
        string? keyName = null;
        WorkerApplication? worker = null;
        int firstTools = -1, secondTools = -2;
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            worker = await WorkerApplication.CreateAsync(options, []);
            keyName = BrokerIdentity.KeyNameFor(scratch, worker.Runtime.Store.BrokerId);
            await worker.StartAsync();
            Uri first = McpEndpoint(worker);
            var (initialized, session) = await PostAsync(client, first, null, new
            {
                jsonrpc = "2.0", id = 1, method = "initialize",
                @params = new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "agentbroker-restart-check", version = "1" } }
            });
            await PostAsync(client, first, session, new { jsonrpc = "2.0", method = "notifications/initialized" });
            var (listed, _) = await PostAsync(client, first, session, new { jsonrpc = "2.0", id = 2, method = "tools/list" });
            firstTools = initialized is not null ? ToolCount(listed) : -1;
            await worker.DisposeAsync();
            worker = null;
            worker = await WorkerApplication.CreateAsync(options, []);
            await worker.StartAsync();
            var (relisted, _) = await PostAsync(client, McpEndpoint(worker), session, new { jsonrpc = "2.0", id = 3, method = "tools/list" });
            secondTools = ToolCount(relisted);
        }
        finally
        {
            if (worker is not null) await worker.DisposeAsync();
            if (keyName is not null && CngKey.Exists(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent))
            { using var key = CngKey.Open(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent); key.Delete(); }
        }
        check(firstTools > 0, FirstWorkerAnswers);
        check(secondTools == firstTools, NoSessionToLose);
    }

    private static Uri McpEndpoint(WorkerApplication worker) =>
        new(new Uri(worker.Application.Urls.Single(url => url.StartsWith("http://", StringComparison.Ordinal))), "/mcp");

    // The JSON-RPC body (or null for a refused request or a notification) and the Mcp-Session-Id the answer carried, if any.
    private static async Task<(JsonElement? Body, string? Session)> PostAsync(HttpClient client, Uri endpoint, string? session, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(body) };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (session is not null) request.Headers.Add("Mcp-Session-Id", session);
        try
        {
            using var response = await client.SendAsync(request);
            string? issued = response.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.FirstOrDefault() : null;
            string text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode || text.Length == 0) return (null, issued ?? session);
            if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                text = string.Concat(text.Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal)).Select(line => line[6..]));
            using var document = JsonDocument.Parse(text);
            return (document.RootElement.Clone(), issued ?? session);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or TaskCanceledException) { return (null, session); }
    }

    private static int ToolCount(JsonElement? reply) =>
        reply is { } root && root.TryGetProperty("result", out var result) && result.TryGetProperty("tools", out var tools) &&
        tools.ValueKind == JsonValueKind.Array ? tools.GetArrayLength() : -1;
}
