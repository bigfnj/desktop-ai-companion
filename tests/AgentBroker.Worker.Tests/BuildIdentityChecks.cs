using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBroker.Worker;

internal static class BuildIdentityChecks
{
    internal static void CheckMetadata(Action<bool, string> check)
    {
        const string digest = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";
        const string parent = "0123456789abcdef0123456789abcdef01234567";
        JsonObject Report(string sourceDigest, string? sourceParent)
        {
            List<AssemblyMetadataAttribute> metadata = [new("AgentBroker.SourceContentSha256", sourceDigest)];
            if (sourceParent is not null)
                metadata.Add(new("AgentBroker.SourceParentCommit", sourceParent));
            return BrokerBuildIdentity.Describe("worker", metadata);
        }

        var available = new JsonObject
        {
            ["component"] = "worker", ["status"] = "available",
            ["sourceContentSha256"] = digest, ["sourceParentCommit"] = parent,
        };
        var unavailable = new JsonObject
        {
            ["component"] = "worker", ["status"] = "unavailable",
            ["sourceContentSha256"] = null, ["sourceParentCommit"] = null,
        };
        check(JsonNode.DeepEquals(Report(digest, parent), available),
            "INIT_BUILD_IDENTITY_VALID_STAMP: both released metadata values are reported exactly");
        check(JsonNode.DeepEquals(Report(digest.ToLowerInvariant(), parent), unavailable),
            "INIT_BUILD_IDENTITY_DIGEST_CASE: a lowercase digest suppresses both values");
        check(JsonNode.DeepEquals(Report(digest, parent.ToUpperInvariant()), unavailable),
            "INIT_BUILD_IDENTITY_PARENT_CASE: an uppercase parent suppresses both values");
        check(JsonNode.DeepEquals(Report(digest, null), unavailable),
            "INIT_BUILD_IDENTITY_MISSING_PARENT: a partial stamp suppresses both values");
    }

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
