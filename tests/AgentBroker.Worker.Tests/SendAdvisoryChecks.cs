using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBroker.Core;
using AgentBroker.Worker;

// N-agentbroker-send-advisory-01: a sender to a generic mailbox was not told that nothing can wake it. Through the real HTTP
// MCP endpoint, send now adds a second text block for such a recipient and keeps the receipt as the first block, in the shape
// send_message returns. Each label names the rule a mutation of BrokerTools.SendTool or PollingOnly must break.
internal static class SendAdvisoryChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        using var scratchOwner = OwnedScratch.Create("send-advisory");
        string scratch = scratchOwner.Root;
        Guid brokerId;
        using (var seed = new BrokerStore(Path.Combine(scratch, "store"))) brokerId = seed.BrokerId;
        string keyName = FixtureKeyAudit.Reserve(scratch, brokerId);
        try
        {
            var adapter = new FirstContactChecks.ProcessAdapter();
            using var self = Process.GetCurrentProcess();
            var ownAddress = new SessionAddress(brokerId, "synthetic-advisory-client", Guid.NewGuid());
            adapter.Owned.Add((self.Id, (ulong)self.StartTime.ToFileTimeUtc()), ownAddress);
            await using var worker = await WorkerApplication.CreateAsync(new(scratch, "Synthetic send advisory test", LoopbackPort: 0,
                EnableLan: false) { EnableBrokerDiscovery = false }, [adapter]);
            await worker.StartAsync();
            string endpoint = worker.Application.Urls.Single(url => url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal));
            using var client = new HttpClient { BaseAddress = new Uri(endpoint + "/mcp"), Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
            await Rpc(client, "initialize", new
            { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "synthetic-send-advisory", version = "1" } });

            var whoami = new { name = "whoami", arguments = new { } };
            var absent = (await Rpc(client, "tools/call", whoami, allowError: true)).GetProperty("result");
            worker.Runtime.Store.Register(new(ownAddress, "Synthetic guide caller", adapter.Id, SessionCapabilities.Receive,
                SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(1)));
            var present = (await Rpc(client, "tools/call", whoami, allowError: true)).GetProperty("result");

            var sender = worker.Runtime.RegisterPollingAgent(Guid.NewGuid(), Guid.NewGuid(), "Synthetic advisory sender", false);
            var mailbox = worker.Runtime.RegisterPollingAgent(Guid.NewGuid(), Guid.NewGuid(), "Synthetic advisory mailbox", false);
            // Busy, so the started runtime leaves the message queued instead of trying an adapter that does not exist.
            var wakeable = new BrokerSession(new(worker.Runtime.Store.BrokerId, "codex:" + Guid.NewGuid().ToString("D"), Guid.NewGuid()),
                "Synthetic wakeable session", "synthetic", SessionCapabilities.Receive | SessionCapabilities.WakeIdle | SessionCapabilities.Reply,
                SessionActivity.Busy, DateTimeOffset.UtcNow.AddMinutes(1));
            worker.Runtime.Store.Register(wakeable);
            async Task<JsonElement> Send(BrokerSession to) => (await Rpc(client, "tools/call", new
            {
                name = "send",
                arguments = new { sender = sender.Address, recipient = to.Address, messageId = Guid.NewGuid(), text = "Synthetic advisory text." }
            })).GetProperty("result");

            var toMailbox = (await Send(mailbox)).GetProperty("content");
            check(toMailbox.GetArrayLength() >= 3 && Text(toMailbox[1]) == BrokerTools.SendAdvisory &&
                HintCount(toMailbox, "agentbroker.pending_messages") == 1,
                "SEND_ADVISORY_MAILBOX: a send to a generic mailbox returns a second block saying nothing can wake it");
            var toWakeableResult = await Send(wakeable);
            AdvisoryKindChecks.ObserveProtocolCases(absent, present, toWakeableResult, ownAddress, wakeable.Address);
            var toWakeable = toWakeableResult.GetProperty("content");
            check(toWakeable.GetArrayLength() >= 2 && HintCount(toWakeable, "agentbroker.pending_messages") == 1 &&
                !toWakeable.EnumerateArray().Skip(1).Any(block => Text(block) == BrokerTools.SendAdvisory),
                "SEND_ADVISORY_WAKEABLE: a send to a session with WakeIdle returns the receipt and sender's pending hint, without a mailbox advisory");
            // A Codex row whose engine check could not complete lists Receive alone (N-broker-next-02); it is no mailbox.
            var pendingNative = new BrokerSession(new(worker.Runtime.Store.BrokerId, "codex:" + Guid.NewGuid().ToString("D"), Guid.NewGuid()),
                "Synthetic pending Codex row", "codex-native", SessionCapabilities.Receive, SessionActivity.Unknown, DateTimeOffset.UtcNow.AddMinutes(1));
            worker.Runtime.Store.Register(pendingNative);
            var toPending = (await Send(pendingNative)).GetProperty("content");
            check(toPending.GetArrayLength() >= 2 && HintCount(toPending, "agentbroker.pending_messages") == 1 &&
                !toPending.EnumerateArray().Skip(1).Any(block => Text(block) == BrokerTools.SendAdvisory),
                "SEND_ADVISORY_PENDING_NATIVE: a native row listed with Receive alone gets the receipt and pending hint, never the mailbox advisory (" +
                toPending.GetArrayLength() + " blocks)");
            // Lane 1109-q (DESIGN 1.6 item 6): that Codex row cannot be woken, and the send says so in its own block.
            check(toPending.EnumerateArray().Skip(1).Count(block => Text(block) == BrokerTools.CodexReceiveOnlyAdvisory) == 1 &&
                !toWakeable.EnumerateArray().Skip(1).Any(block => Text(block) == BrokerTools.CodexReceiveOnlyAdvisory) &&
                !toMailbox.EnumerateArray().Skip(1).Any(block => Text(block) == BrokerTools.CodexReceiveOnlyAdvisory),
                "CODEX_WAKE_RECEIVE_ONLY_ADVISORY: a send to a Codex row without WakeIdle says the chat cannot be woken; wakeable rows and mailboxes do not");

            var now = DateTimeOffset.UtcNow;
            var legacy = (await Rpc(client, "tools/call", new
            {
                name = "send_message",
                arguments = new
                {
                    message = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, sender.Address, wakeable.Address,
                        "Synthetic legacy text.", now, now.AddMinutes(5))
                }
            })).GetProperty("result").GetProperty("content");
            using var sent = JsonDocument.Parse(toMailbox[0].GetProperty("text").GetString()!);
            using var classic = JsonDocument.Parse(legacy[0].GetProperty("text").GetString()!);
            check(Shape(sent.RootElement) == Shape(classic.RootElement) && sent.RootElement.TryGetProperty("message", out var sentMessage) &&
                sentMessage.GetProperty("recipient").GetProperty("sessionId").GetString() == mailbox.Address.SessionId,
                "SEND_ADVISORY_SHAPE: send's first block is the receipt, in exactly the shape send_message returns");

            // The sender's compact receipt on the wire (lane broker-163, N-broker-compact-receipts-01): the SDK serializes what
            // get_message_receipt returns without the text, and binds includeText.
            var sentReceipt = sent.RootElement.GetProperty("message");
            Guid sentId = sentReceipt.GetProperty("id").GetGuid();
            async Task<JsonElement> Receipt(object arguments)
            {
                var content = (await Rpc(client, "tools/call", new { name = "get_message_receipt", arguments })).GetProperty("result").GetProperty("content");
                using var parsed = JsonDocument.Parse(content[0].GetProperty("text").GetString()!);
                return parsed.RootElement.Clone();
            }
            var compact = await Receipt(new { messageId = sentId });
            var full = await Receipt(new { messageId = sentId, includeText = true });
            check(!sentReceipt.TryGetProperty("text", out _) && !compact.GetProperty("message").TryGetProperty("text", out _) &&
                compact.GetProperty("textBytes").GetInt32() == "Synthetic advisory text.".Length &&
                full.GetProperty("message").GetProperty("text").GetString() == "Synthetic advisory text.",
                "COMPACT_WIRE: over MCP, send and get_message_receipt leave the text out, and includeText brings it back");
        }
        finally
        {
            if (CngKey.Exists(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent))
            { using var key = CngKey.Open(keyName, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent); key.Delete(); }
        }
    }

    private static string? Text(JsonElement block) => block.ValueKind == JsonValueKind.Object &&
        block.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "text" &&
        block.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : null;

    private static int HintCount(JsonElement content, string kind)
    {
        int count = 0;
        foreach (var block in content.EnumerateArray().Skip(1))
        {
            if (Text(block) is not { } text) continue;
            try
            {
                using var hint = JsonDocument.Parse(text);
                if (hint.RootElement.ValueKind == JsonValueKind.Object && hint.RootElement.TryGetProperty("kind", out var found) &&
                    found.ValueKind == JsonValueKind.String && found.GetString() == kind) count++;
            }
            catch (JsonException) { } // The existing mailbox advisory is ordinary text.
        }
        return count;
    }

    // Property names of the receipt and of its message, sorted: the shape a client parses, without the values.
    private static string Shape(JsonElement receipt) =>
        string.Join(",", receipt.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)) + "|" +
        (receipt.TryGetProperty("message", out var message)
            ? string.Join(",", message.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)) : "no message");

    private static async Task<JsonElement> Rpc(HttpClient client, string method, object parameters, bool allowError = false)
    {
        using var response = await client.PostAsJsonAsync("", new { jsonrpc = "2.0", id = Guid.NewGuid().ToString("N"), method, @params = parameters });
        response.EnsureSuccessStatusCode();
        string body = await response.Content.ReadAsStringAsync();
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            body = string.Join("\n", body.Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal)).Select(line => line[6..]));
        using var document = JsonDocument.Parse(body);
        AdvisoryKindChecks.ObserveResponse(document.RootElement);
        if (!allowError && document.RootElement.TryGetProperty("result", out var result) && result.TryGetProperty("isError", out var isError) && isError.GetBoolean())
            throw new InvalidOperationException("Synthetic MCP call failed: " + result.GetRawText());
        return document.RootElement.Clone();
    }
}
