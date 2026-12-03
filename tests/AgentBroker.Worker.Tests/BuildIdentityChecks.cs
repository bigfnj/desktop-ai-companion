using System.Reflection;
using System.Text.Json;
using AgentBroker.Worker;

internal static class BuildIdentityChecks
{
    internal static bool Matches(JsonElement initialize, string expectedComponent)
    {
        var attributes = typeof(WorkerApplication).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
        string? Attribute(string key) => attributes.SingleOrDefault(attribute => attribute.Key == key)?.Value;
        string? expectedDigest = Attribute("AgentBroker.SourceContentSha256");
        string? expectedParent = Attribute("AgentBroker.SourceParentCommit");
        bool stamped = expectedDigest is { Length: 64 } && expectedDigest.All(char.IsAsciiHexDigitUpper) &&
            expectedParent is { Length: 40 } && expectedParent.All(char.IsAsciiHexDigitLower);
        return initialize.TryGetProperty("capabilities", out var capabilities) &&
            capabilities.TryGetProperty("experimental", out var experimental) &&
            experimental.TryGetProperty("agentbroker/build", out var build) &&
            build.TryGetProperty("component", out var component) && component.GetString() == expectedComponent &&
            build.TryGetProperty("status", out var status) && status.GetString() == (stamped ? "available" : "unavailable") &&
            build.TryGetProperty("sourceContentSha256", out var digest) && digest.GetString() == (stamped ? expectedDigest : null) &&
            build.TryGetProperty("sourceParentCommit", out var parent) && parent.GetString() == (stamped ? expectedParent : null);
    }
}
