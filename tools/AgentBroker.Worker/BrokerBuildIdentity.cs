using System.Reflection;
using System.Text.Json.Nodes;

namespace AgentBroker.Worker;

internal static class BrokerBuildIdentity
{
    internal const string Capability = "agentbroker/build";

    // Each initialize response identifies the assembly that answered it. A channel bridge can connect to a different worker.
    internal static JsonObject Describe(string component) =>
        Describe(component, typeof(BrokerBuildIdentity).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>());

    internal static JsonObject Describe(string component, IEnumerable<AssemblyMetadataAttribute> metadata)
    {
        string? digest = metadata.FirstOrDefault(attribute => attribute.Key == "AgentBroker.SourceContentSha256")?.Value;
        string? parent = metadata.FirstOrDefault(attribute => attribute.Key == "AgentBroker.SourceParentCommit")?.Value;
        bool stamped = digest is { Length: 64 } && digest.All(char.IsAsciiHexDigitUpper) &&
            parent is { Length: 40 } && parent.All(char.IsAsciiHexDigitLower);
        return new JsonObject
        {
            ["component"] = component,
            ["status"] = stamped ? "available" : "unavailable",
            ["sourceContentSha256"] = stamped ? digest : null,
            ["sourceParentCommit"] = stamped ? parent : null,
        };
    }
}
