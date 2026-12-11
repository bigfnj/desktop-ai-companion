using AgentBroker.Protocol;
using AgentBroker.Worker;
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Xml.Linq;

internal static class AgentBrokerVersionChecks
{
    private const string Stamp = "AgentBroker.Version";

    internal static void Run(Action<bool, string> check, string repo, string payload)
    {
        const string props = "packaging/AgentBrokerVersion.props";
        string expected = XDocument.Load(Path.Combine(repo, props)).Descendants("AgentBrokerVersion").Single().Value;
        string loaded = typeof(BrokerRuntime).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(attribute => attribute.Key == Stamp)?.Value ?? "";
        check(expected == loaded && expected == AgentBrokerVersion.Current,
            "AGENTBROKER_VERSION_ONE_SOURCE: loaded worker and generated constant match " + props);

        foreach (string file in new[] { "modules-dist/modules.json", "catalog.json" })
        {
            using var data = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repo, file)));
            var row = data.RootElement.GetProperty("modules").EnumerateArray()
                .Single(value => value.GetProperty("id").GetString() == "agentbroker");
            check(row.GetProperty("version").GetString() == expected, "AGENTBROKER_VERSION_ONE_SOURCE: " + file);
        }
        string project = Path.Combine(repo, "modules", "AgentBroker", "AgentBroker.csproj");
        check(XDocument.Load(project).Descendants("ModulePayloadInput").Any(item =>
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(project)!, (string)item.Attribute("Include")!)) ==
            Path.GetFullPath(Path.Combine(repo, props))), "AGENTBROKER_VERSION_ONE_SOURCE: module payload inputs include " + props);

        using var archive = Directory.Exists(payload) ? null : ZipFile.OpenRead(payload);
        foreach (string relative in new[] { "AgentBroker.dll", "worker/AgentBroker.Worker.dll" })
        {
            using Stream input = archive is null ? File.OpenRead(Path.Combine(payload, relative))
                : archive.Entries.Single(entry => entry.FullName == relative).Open();
            using var image = new MemoryStream();
            input.CopyTo(image);
            image.Position = 0;
            using var pe = new PEReader(image);
            var reader = pe.GetMetadataReader();
            check(reader.GetString(reader.GetAssemblyDefinition().Name) == Path.GetFileNameWithoutExtension(relative) &&
                ReadStamps(reader).SequenceEqual([expected]), "AGENTBROKER_VERSION_ONE_SOURCE: packaged " + relative);
        }
    }

    private static IEnumerable<string?> ReadStamps(MetadataReader reader)
    {
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var ctor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (ctor.Parent.Kind != HandleKind.TypeReference) continue;
            var type = reader.GetTypeReference((TypeReferenceHandle)ctor.Parent);
            if (reader.GetString(type.Namespace) != "System.Reflection" || reader.GetString(type.Name) != nameof(AssemblyMetadataAttribute))
                continue;
            var blob = reader.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() == 1 && blob.ReadSerializedString() == Stamp) yield return blob.ReadSerializedString();
        }
    }
}
