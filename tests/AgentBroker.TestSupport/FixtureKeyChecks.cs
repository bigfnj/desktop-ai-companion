using System.Security.Cryptography;
using System.Text.Json;
using AgentBroker.Worker.Security;

namespace AgentBroker.TestSupport;

internal static class FixtureKeyChecks
{
    private sealed record Holder(string Directory, Guid BrokerId, string Name);

    internal static void Run(Action<bool, string> check)
    {
        using var owned = OwnedScratch.Create("fixture-key-normal");
        Guid brokerId = Guid.NewGuid();
        string name = FixtureKeyAudit.Reserve(owned.Root, brokerId);
        using (var identity = BrokerIdentity.LoadOrCreate(owned.Root, brokerId))
            check(identity.KeyName == name, "FIXTURE_KEY_EXACT_INTENT: the created identity has its reserved name");
        bool detected = false;
        try { FixtureKeyAudit.Finish(); }
        catch (IOException error) when (error.Message.StartsWith("FIXTURE_KEY_LEAK:", StringComparison.Ordinal)
            && error.Message.Contains(name, StringComparison.Ordinal)) { detected = true; }
        check(detected && !CngKey.Exists(name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent),
            "FIXTURE_KEY_MANAGED_CLEANUP: a leftover exact fixture key is reported and removed");
    }

    // The parent reserves first, holds the proof independently, then launches the disposable child.
    internal static int ReserveHolder()
    {
        if (Environment.GetEnvironmentVariable(FixtureKeyAudit.RunVariable) is null)
            throw new InvalidOperationException("A supervised fixture run is required.");
        string directory = OwnedScratch.AllocatePath("fixture-key-holder");
        Guid id = Guid.NewGuid();
        string name = FixtureKeyAudit.Reserve(directory, id);
        Console.WriteLine(JsonSerializer.Serialize(new Holder(directory, id, name)));
        return 0;
    }

    internal static async Task<int> HoldAsync()
    {
        if (Environment.GetEnvironmentVariable(FixtureKeyAudit.RunVariable) is null)
            throw new InvalidOperationException("A supervised fixture run is required.");
        var line = await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var proof = JsonSerializer.Deserialize<Holder>(line ?? "") ?? throw new IOException("Missing parent fixture record.");
        string directory = Path.GetFullPath(proof.Directory);
        const string prefix = "fixture-key-holder-";
        string leaf = Path.GetFileName(directory);
        if (!string.Equals(Path.GetDirectoryName(directory), FixtureKeyAudit.RunRoot(), StringComparison.OrdinalIgnoreCase)
            || !leaf.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(leaf[prefix.Length..], "N", out _)
            || proof.BrokerId == Guid.Empty || proof.Name != BrokerIdentity.KeyNameFor(directory, proof.BrokerId)
            || Path.Exists(directory) || CngKey.Exists(proof.Name, CngProvider.MicrosoftSoftwareKeyStorageProvider, CngKeyOpenOptions.Silent))
            throw new IOException("The holder requires a fresh, private test identity.");
        using var identity = BrokerIdentity.LoadOrCreate(directory, proof.BrokerId);
        string assembly = typeof(FixtureKeyChecks).Assembly.Location;
        Console.WriteLine("FIXTURE_KEY_HOLDER_SHA256=" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(assembly))));
        Console.WriteLine("FIXTURE_KEY_HOLDER_READY");
        Console.Out.Flush();
        // The parent owns finalization, including when it kills this process before this wait returns.
        await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45));
        return 0;
    }
}
