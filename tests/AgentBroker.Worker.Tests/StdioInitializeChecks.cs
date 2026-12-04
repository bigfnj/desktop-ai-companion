using System.Diagnostics;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBroker.Core;
using AgentBroker.Protocol;
using AgentBroker.Worker;
using AgentBroker.Worker.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static class StdioInitializeChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        RefusalDetailContracts(check);
        using var scratch = OwnedScratch.Create("stdio-initialize");
        Guid brokerId;
        using (var store = new BrokerStore(Path.Combine(scratch.Root, "store"))) brokerId = store.BrokerId;
        string keyName = BrokerIdentity.KeyNameFor(scratch.Root, brokerId);
        var options = new WorkerOptions(scratch.Root, "Synthetic startup", LoopbackPort: 0, EnableLan: false,
            AllowUnauthenticatedLoopback: false) { EnableBrokerDiscovery = false };
        var input = new Pipe();
        var output = new Pipe();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var bridgeInput = input.Reader.AsStream();
        using var bridgeOutput = output.Writer.AsStream();
        using var reader = new StreamReader(output.Reader.AsStream(), Encoding.UTF8);
        var bridge = McpStdioBridge.RunAsync(scratch.Root, bridgeInput, bridgeOutput, stop.Token);
        using var port = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        // Own the port without listening on it: a discovery response can repeat the same stale endpoint reliably.
        port.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var unavailable = new ControlResponse(true, "ok", Connection: new($"http://127.0.0.1:{((IPEndPoint)port.LocalEndPoint!).Port}/mcp", null));
        try
        {
            await using (var worker = await WorkerApplication.CreateAsync(options, []))
            {
                Task firstDiscovery = ReplyToDiscoveryAsync(unavailable, stop.Token);
                await SendAsync(301, "initialize");
                await firstDiscovery;
                // The first endpoint cannot accept a POST. Starting the real worker now gives only a fresh discovery
                // its new loopback port and token. Success cannot be a single ConnectAsync waiting on the first pipe.
                await worker.StartAsync();
                var ready = await ReplyAsync();
                check(HasId(ready, 301) && ready.TryGetProperty("result", out var result) &&
                    result.TryGetProperty("instructions", out var card) && card.GetString() == BrokerInstructions.Text,
                    "STDIO_INITIALIZE_RECOVERS: the original initialize reaches the worker that started after its first discovery");
            }

            var elapsed = Stopwatch.StartNew();
            await SendAsync(302, "initialize");
            var down = await ReplyAsync();
            check(HasId(down, 302) && HasError(down, -32002, "could not reach the local worker") &&
                elapsed.Elapsed < TimeSpan.FromSeconds(8),
                "STDIO_INITIALIZE_UNREACHABLE: an absent worker returns the original ID and startup-specific error inside the client budget");

            Task refusedDiscovery = ReplyToDiscoveryAsync(new(false, "refused"), stop.Token);
            await SendAsync(303, "initialize");
            await refusedDiscovery;
            var refused = await ReplyAsync();
            check(HasId(refused, 303) && HasError(refused, -32003, "initialization was refused"),
                "STDIO_INITIALIZE_REFUSED: an explicit control refusal is final and distinct from an outage");
            // Lane elevwake (R6): the refusal names its substage; the fixture's "refused" is no reviewed worker code, so "other".
            check(HasError(refused, -32003, "(stage: control_pipe; reason: control_refused:other)"),
                "STDIO_INITIALIZE_REFUSAL_STAGE_CONTROL (McpStdioBridge.cs): a control refusal names stage control_pipe, and an unreviewed worker code as other");

            Task staleDiscovery = ReplyToDiscoveryAsync(unavailable, stop.Token);
            await SendAsync(304, "tools/call");
            await staleDiscovery;
            using var duplicateStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            Task duplicate = ReplyToDiscoveryAsync(new(false, "unexpected_second_attempt"), duplicateStop.Token);
            var submission = await ReplyAsync();
            await duplicateStop.CancelAsync();
            bool replayed;
            try { await duplicate; replayed = true; }
            catch (OperationCanceledException) { replayed = false; }
            check(!replayed && HasId(submission, 304) && HasError(submission, -32001, "check its receipt"),
                "STDIO_CALL_SINGLE_ATTEMPT: a failed tool submission performs one discovery and keeps receipt guidance");

            // The first verified worker disappears after reading the request. Only a fresh connection can read the refusal.
            Task disconnected = ReplyToDiscoveryAsync(null, stop.Token);
            await SendAsync(305, "initialize");
            await disconnected;
            using var secondStop = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            Task nextWorker = ReplyToDiscoveryAsync(new(false, "refused"), secondStop.Token);
            var afterExit = await ReplyAsync();
            await secondStop.CancelAsync();
            try { await nextWorker; }
            catch (OperationCanceledException) { /* The check below owns the missing retry's label. */ }
            check(HasId(afterExit, 305) && HasError(afterExit, -32003, "initialization was refused"),
                "STDIO_INITIALIZE_DROPPED_CONTROL: a worker exit during discovery retries and returns the next worker's refusal");

            // Lane elevwake (R6): a control pipe whose descriptor does not admit this user (the shape a bridge running as
            // another account meets) is refused at open, and the refusal says so.
            var denying = new PipeSecurity();
            denying.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            await using (var closed = NamedPipeServerStreamAcl.Create(ControlProtocol.PipeName(scratch.Root), PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous, 4096, 4096, denying))
            {
                await SendAsync(306, "initialize");
                var denied = await ReplyAsync();
                check(HasId(denied, 306) && HasError(denied, -32003, "(stage: control_pipe; reason: control_pipe_open_denied)"),
                    "STDIO_INITIALIZE_REFUSAL_STAGE_PIPE_OPEN (McpStdioBridge.cs): a control pipe this user may not open is named as that substage");
            }

            const string first = """{"jsonrpc":"2.0","method":"notifications/first"}""";
            const string second = """{"jsonrpc":"2.0","method":"notifications/second"}""";
            const string final = """{"jsonrpc":"2.0","id":307,"result":{"content":[{"type":"text","text":"\"decoded\""}]}}""";
            const string media = "Text/Event-Stream";
            string events = "event: message\ndata:" + first + "\n\n" +
                "event: message\r\ndata: " + second + "\r\n\r\n" +
                "event: message\rdata: " + final + "\r\r";
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = scratch.Root });
            builder.Logging.ClearProviders();
            await using var eventServer = builder.Build();
            eventServer.Urls.Add("http://127.0.0.1:0");
            eventServer.MapPost("/mcp", () => Results.Text(events, media));
            await eventServer.StartAsync(stop.Token);
            Task eventDiscovery = ReplyToDiscoveryAsync(new(true, "ok", Connection: new(eventServer.Urls.Single() + "/mcp", null)), stop.Token);
            await SendAsync(307, "tools/call");
            await eventDiscovery;
            bool notifications = HasMethod(await ReplyAsync(), "notifications/first") &&
                HasMethod(await ReplyAsync(), "notifications/second");
            var forwarded = notifications ? await ReplyAsync() : default;
            using var expected = JsonDocument.Parse(final);
            bool ordered = forwarded.ValueKind == JsonValueKind.Object && JsonElement.DeepEquals(forwarded, expected.RootElement);

            using var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(events, Encoding.UTF8, media) };
            string? decoded;
            try { decoded = await ChannelBrokerClient.ReadResponseAsync<string>("synthetic", response, stop.Token); }
            catch (Exception error) when (error is JsonException or ChannelBrokerException) { decoded = null; }
            check(ordered && decoded == "decoded",
                "BRIDGE_EVENT_FRAMING: stdio forwards ordered events and channel reads the result with mixed-case media and LF, CRLF, CR endings");
        }
        finally
        {
            await input.Writer.CompleteAsync();
            await stop.CancelAsync();
            await bridge.WaitAsync(TimeSpan.FromSeconds(5));
            if (CngKey.Exists(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent))
            { using var key = CngKey.Open(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent); key.Delete(); }
        }

        async Task ReplyToDiscoveryAsync(ControlResponse? response, CancellationToken token)
        {
            await using var pipe = ControlPipeSecurity.CreateServer(ControlProtocol.PipeName(scratch.Root));
            await pipe.WaitForConnectionAsync(token);
            using var request = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            if (await request.ReadLineAsync(token) is not { } line ||
                JsonSerializer.Deserialize<ControlRequest>(line, ControlProtocol.Json)?.Operation != "connection")
                throw new InvalidDataException("Expected a local connection request.");
            if (response is null) return;
            await pipe.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(response, ControlProtocol.Json), token);
            await pipe.WriteAsync("\n"u8.ToArray(), token);
            await pipe.FlushAsync(token);
        }

        async Task SendAsync(int id, string method)
        {
            object parameters = method == "initialize"
                ? new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "synthetic-stdio", version = "1" } }
                : new { name = "list_sessions", arguments = new { } };
            string frame = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
            await input.Writer.WriteAsync(Encoding.UTF8.GetBytes(frame + "\n"), stop.Token);
        }

        async Task<JsonElement> ReplyAsync()
        {
            try
            {
                string? line = await reader.ReadLineAsync(stop.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(9));
                if (line is null) return default;
                using var json = JsonDocument.Parse(line);
                return json.RootElement.Clone();
            }
            catch (TimeoutException) { return default; }
        }
    }

    // Lane elevwake (R6): the pure mapping, for the shapes a live check cannot produce here.
    internal static void RefusalDetailContracts(Action<bool, string> check)
    {
        check(McpStdioBridge.RefusalDetail(new HttpRequestException("x", null, HttpStatusCode.Unauthorized)) == "stage: http; reason: status_401",
            "STDIO_INITIALIZE_REFUSAL_STAGE_HTTP (McpStdioBridge.cs): an HTTP 4xx refusal names stage http and its status");
        check(McpStdioBridge.RefusalDetail(new UnauthorizedAccessException(@"Access to the path 'C:\Users\someone' is denied.")) ==
            "stage: unknown; reason: unclassified",
            "STDIO_INITIALIZE_REFUSAL_NO_FREE_TEXT (McpStdioBridge.cs): an exception message that is not a fixed code never reaches the client");
        // Codex A's review: placeholders with a code's shape must not pass through either.
        check(new[] { "gardenlantern", "garden_lantern", "control_refused:gardenlantern", "control_refused:refused" }
                .All(code => McpStdioBridge.RefusalDetail(new UnauthorizedAccessException(code)) == "stage: unknown; reason: unclassified"),
            "STDIO_INITIALIZE_REFUSAL_UNKNOWN_CODE_FIXED (McpStdioBridge.cs): an unknown code of any shape renders as the fixed unclassified text");
        check(McpStdioBridge.ControlRefusal("gardenlantern") == "control_refused:other" && McpStdioBridge.ControlRefusal(null) == "control_refused:other" &&
            McpStdioBridge.ControlRefusal("control_response_limit") == "control_refused:control_response_limit" &&
            McpStdioBridge.RefusalDetail(new UnauthorizedAccessException(McpStdioBridge.ControlRefusal("garden_lantern"))) ==
                "stage: control_pipe; reason: control_refused:other",
            "STDIO_INITIALIZE_REFUSAL_UNKNOWN_SUFFIX_FIXED (McpStdioBridge.cs): a worker refusal code outside the reviewed set renders as other");
    }

    private static bool HasId(JsonElement reply, int id) =>
        reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("id", out var value) && value.GetInt32() == id;

    private static bool HasMethod(JsonElement reply, string expected) =>
        reply.ValueKind == JsonValueKind.Object && reply.TryGetProperty("method", out var method) && method.GetString() == expected;

    private static bool HasError(JsonElement reply, int code, string message) =>
        reply.TryGetProperty("error", out var error) && error.GetProperty("code").GetInt32() == code &&
        error.GetProperty("message").GetString()?.Contains(message, StringComparison.Ordinal) == true;
}
