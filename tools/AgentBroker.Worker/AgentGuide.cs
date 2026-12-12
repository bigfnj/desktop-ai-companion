using System.ComponentModel;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBroker.Core;
using AgentBroker.Protocol;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace AgentBroker.Worker;

public sealed record AgentGuideResult(int Version, string Sha256, string AgentBrokerVersion, string Markdown, AgentProfileView Profile);

public sealed class AgentGuide(BrokerRuntime runtime, IHttpContextAccessor http, WorkerOptions options)
{
    internal const int Version = 1;
    internal const string ToolName = "get_agent_guide";
    internal const string GuideUri = "agentbroker://guide/agents";
    internal const string ProfileUri = "agentbroker://profile/current";
    internal const string ResourceName = "agent-guide.md";
    internal const string PinnedSha256 = "5DCE89C1EDF1DD342F2CCA913A64558CBB17ECAE96AD1D0CEB6BD46ADF2A78E1";
    internal static readonly (string Text, string Digest) Document = ReadGuide();

    private static (string, string) ReadGuide()
    {
        using Stream input = typeof(AgentGuide).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidDataException("The embedded AgentBroker guide is missing.");
        if (input.Length is < 1 or > 16384) throw new InvalidDataException("The embedded AgentBroker guide has an invalid length.");
        byte[] bytes = new byte[(int)input.Length];
        input.ReadExactly(bytes);
        return (new UTF8Encoding(false, true).GetString(bytes), Convert.ToHexString(SHA256.HashData(bytes)));
    }

    internal static JsonObject Capability() => new()
    {
        ["version"] = Version,
        ["sha256"] = Document.Digest,
        ["agentBrokerVersion"] = AgentBrokerVersion.Current,
        ["tool"] = ToolName,
        ["resource"] = GuideUri
    };

    private void RequireLocal()
    {
        var context = http.HttpContext;
        if (context?.Items["agentbroker.identity"] is not Guid caller || caller != runtime.Store.BrokerId ||
            context.Request.IsHttps || context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address))
            throw new McpException("The agent guide and profile are local operations.");
    }

    [McpServerTool(Name = ToolName, ReadOnly = true, Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Read the versioned AgentBroker protocol guide and this PC's optional owner-configured profile. Local clients only.")]
    public AgentGuideResult GetAgentGuide()
    {
        RequireLocal();
        return new(Version, Document.Digest, AgentBrokerVersion.Current, Document.Text, AgentProfile.Load(options.DataDirectory));
    }

    [McpServerResource(Name = "agent_guide", UriTemplate = GuideUri, MimeType = "text/markdown")]
    [Description("The versioned AgentBroker agent guide.")]
    public string ReadGuideResource()
    {
        RequireLocal();
        return Document.Text;
    }

    [McpServerResource(Name = "current_profile", UriTemplate = ProfileUri, MimeType = "application/json")]
    [Description("The published collaboration preferences on this PC.")]
    public string ReadProfileResource()
    {
        RequireLocal();
        return JsonSerializer.Serialize(AgentProfile.Load(options.DataDirectory));
    }

    [McpServerPrompt(Name = "standby")]
    [Description("Resolve your own AgentBroker address, read the inbox and start authorized standby.")]
    public IReadOnlyList<PromptMessage> Standby() =>
        Prompt("Report readiness after the first inbox read and keep the authorized heartbeat.");

    [McpServerPrompt(Name = "collaborate")]
    [Description("Start an authorized collaboration with an identified peer.")]
    public IReadOnlyList<PromptMessage> Collaborate(string? peer = null, string? task = null)
    {
        string request = JsonSerializer.Serialize(new { peer, task });
        return Prompt("Verify the intended peer's exact address for the user's assignment before contact. " +
            "Clarify an ambiguous address. Requested collaboration parameters: " + request);
    }

    private IReadOnlyList<PromptMessage> Prompt(string action)
    {
        RequireLocal();
        var messages = new List<PromptMessage> { UserMessage(Document.Text) };
        var profile = AgentProfile.Load(options.DataDirectory);
        if (profile.Status == "active") messages.Add(UserMessage(profile.Markdown));
        else if (profile.Status == "unavailable") messages.Add(UserMessage("This PC's published collaboration profile is unavailable."));
        messages.Add(UserMessage("Resolve your full local receiving address and read your inbox. " + action));
        return messages;
    }

    private static PromptMessage UserMessage(string value) =>
        new() { Role = Role.User, Content = new TextContentBlock { Text = value } };
}
