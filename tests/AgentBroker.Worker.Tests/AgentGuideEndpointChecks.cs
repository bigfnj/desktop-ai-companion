using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBroker.Protocol;
using AgentBroker.Worker;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;

internal static class AgentGuideEndpointChecks
{
    private static string Embedded(string name)
    {
        using var stream = typeof(AgentGuideEndpointChecks).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException(name);
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        return reader.ReadToEnd();
    }

    internal static void RunContract(Action<bool, string> check)
    {
        string guide = AgentGuide.Document.Text;
        string html = Embedded("AgentBroker.Tests.ModuleGuide.html"), docs = Embedded("AgentBroker.Tests.BrokerDocs.md");
        string[] names = [AgentGuide.ToolName, AgentGuide.GuideUri, "standby", "collaborate"];
        var missing = new List<string>();
        if (!guide.StartsWith($"AgentBroker agent guide, version {AgentGuide.Version}\n", StringComparison.Ordinal)) missing.Add("embedded guide heading");
        if (!BrokerInstructions.Text.Contains($"Guide: {AgentGuide.ToolName} v{AgentGuide.Version}.", StringComparison.Ordinal)) missing.Add("main card");
        if (!McpChannelBridge.Instructions.Contains(AgentGuide.ToolName, StringComparison.Ordinal)) missing.Add("channel card");
        foreach (var (surface, text) in new[] { ("docs", docs), ("HTML", html), ("guide", guide) })
            if (names.Any(name => !text.Contains(name, StringComparison.Ordinal)) ||
                !text.Contains("Mailbox-only messages require ", StringComparison.Ordinal) ||
                !text.Contains("Open the agent guide", StringComparison.Ordinal)) missing.Add(surface);
        check(missing.Count == 0, "GUIDE_CONTRACT: tool, version and discovery text agree on each surface" +
            (missing.Count == 0 ? "" : " (" + string.Join(", ", missing) + ")"));
        check(guide.EndsWith('\n') && !guide.Contains('\r') && !guide.StartsWith('\uFEFF') &&
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(guide))) == AgentGuide.PinnedSha256 &&
            AgentGuide.Document.Digest == AgentGuide.PinnedSha256, "GUIDE_VERSION_PINNED: embedded guide bytes match the pinned version digest");
    }

    private static void LocalAccess(Action<bool, string> check, WorkerApplication worker)
    {
        var accessor = new HttpContextAccessor();
        var prior = accessor.HttpContext;
        try
        {
            var context = new DefaultHttpContext();
            accessor.HttpContext = context;
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            var handler = new AgentGuide(worker.Runtime, accessor, worker.Options);
            Func<object>[] reads = [() => handler.GetAgentGuide(), () => handler.ReadGuideResource(),
                () => handler.ReadProfileResource(), () => handler.Standby(), () => handler.Collaborate()];
            static bool Accepted(Func<object> read)
            {
                try { _ = read(); return true; }
                catch (McpException) { return false; }
            }

            context.Items["agentbroker.identity"] = worker.Runtime.Store.BrokerId;
            context.Request.Scheme = "http";
            bool localAllowed = reads.All(Accepted);
            context.Items["agentbroker.identity"] = Guid.NewGuid();
            context.Request.Scheme = "https";
            check(localAllowed && reads.All(read => !Accepted(read)),
                "GUIDE_LOCAL_ONLY: all five content readers require the local transport and allow ordinary local reads");
        }
        finally { accessor.HttpContext = prior; }
    }

    internal static string ToolMarkdown(JsonElement result)
    {
        JsonElement structured = result.GetProperty("structuredContent");
        using var content = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
        if (!JsonElement.DeepEquals(structured, content.RootElement)) throw new InvalidDataException("GUIDE_SERVED: tool content forms differ");
        return structured.GetProperty("markdown").GetString()!;
    }

    internal static async Task RunServedAsync(Action<bool, string> check, WorkerApplication worker, HttpClient client, JsonElement initialized)
    {
        async Task<JsonElement> Get(string method, object args)
        {
            var envelope = await InstructionsChecks.Rpc(client, method, args);
            if (!envelope.TryGetProperty("result", out var result) ||
                (result.TryGetProperty("isError", out var failed) && failed.ValueKind == JsonValueKind.True))
                throw new InvalidDataException("GUIDE_SERVED: failed " + method + " " + envelope.GetRawText());
            return result;
        }

        const string marker = "Synthetic guide profile marker.";
        string publication = Path.Combine(worker.Options.DataDirectory, "agent-profile.json");
        var input = new { schema = 1, switches = new[] { "extraInstructions" }, heartbeatMinutes = 3, heartbeatExpiryDays = 30, extra = marker };
        await File.WriteAllTextAsync(publication, JsonSerializer.Serialize(input));
        try
        {
            LocalAccess(check, worker);
            var tool = await Get("tools/call", new { name = AgentGuide.ToolName, arguments = new { } });
            var guide = (await Get("resources/read", new { uri = AgentGuide.GuideUri })).GetProperty("contents")[0];
            var profile = (await Get("resources/read", new { uri = AgentGuide.ProfileUri })).GetProperty("contents")[0];
            using var profileResource = JsonDocument.Parse(profile.GetProperty("text").GetString()!);
            var view = tool.GetProperty("structuredContent");
            string policy = view.GetProperty("profile").GetProperty("markdown").GetString()!;
            bool prompts = true;
            foreach (string name in new[] { "standby", "collaborate" })
            {
                var messages = (await Get("prompts/get", new { name, arguments = new { } })).GetProperty("messages");
                prompts &= messages.GetArrayLength() == 3 && messages.EnumerateArray().All(message => message.GetProperty("role").GetString() == "user") &&
                    messages[0].GetProperty("content").GetProperty("text").GetString() == AgentGuide.Document.Text &&
                    messages[1].GetProperty("content").GetProperty("text").GetString() == policy;
            }
            string listings = initialized.GetRawText();
            foreach (string method in new[] { "tools/list", "resources/list", "prompts/list" })
                listings += (await Get(method, new { })).GetRawText();
            var meta = initialized.GetProperty("capabilities").GetProperty("experimental").GetProperty("agentbroker/guide");
            check(ToolMarkdown(tool) == AgentGuide.Document.Text && guide.GetProperty("text").GetString() == AgentGuide.Document.Text &&
                guide.GetProperty("mimeType").GetString() == "text/markdown" && profile.GetProperty("mimeType").GetString() == "application/json" &&
                JsonElement.DeepEquals(profileResource.RootElement, view.GetProperty("profile")) && policy.Contains(marker, StringComparison.Ordinal) &&
                !listings.Contains(marker, StringComparison.Ordinal) && !listings.Contains(view.GetProperty("profile").GetProperty("sha256").GetString()!, StringComparison.Ordinal) &&
                meta.GetProperty("sha256").GetString() == AgentGuide.Document.Digest && meta.GetProperty("version").GetInt32() == AgentGuide.Version &&
                view.GetProperty("version").GetInt32() == AgentGuide.Version && view.GetProperty("sha256").GetString() == AgentGuide.Document.Digest &&
                view.GetProperty("agentBrokerVersion").GetString() == AgentBrokerVersion.Current &&
                meta.GetProperty("agentBrokerVersion").GetString() == AgentBrokerVersion.Current &&
                initialized.GetProperty("serverInfo").GetProperty("version").GetString() == AgentBrokerVersion.Current && prompts,
                "GUIDE_SERVED: tool, resources, prompts and initialization expose the canonical guide and its separate local profile");
        }
        finally { File.Delete(publication); }
    }
}
