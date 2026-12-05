using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBroker.Core;
using AgentBroker.Worker.Security;

namespace AgentBroker.TestSupport;

// A supervisor can recover this invocation after killing a timed-out child. Only a fresh run
// below this test executable's scratch directory can supply directory records for recovery.
internal static class FixtureKeyAudit
{
    internal const string RunVariable = "AGENTBROKER_TEST_KEY_MANIFEST";
    private const string ManifestFile = "key-intents.jsonl";
    private static readonly StringComparer Paths = StringComparer.OrdinalIgnoreCase;
    private static readonly HashSet<string> directories = new(Paths);
    private static readonly HashSet<string> intendedNames = new(StringComparer.Ordinal);
    private static HashSet<string>? before;

    internal static string RunRoot(string? sharedRoot = null)
    {
        string scratch = sharedRoot ?? OwnedScratch.SharedRoot;
        string? manifest = Environment.GetEnvironmentVariable(RunVariable);
        if (manifest is null) return scratch;
        string? root = Path.GetDirectoryName(manifest);
        string? leaf = Path.GetFileName(root);
        if (root is null || leaf is null || !leaf.StartsWith("run-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(leaf[4..], "N", out Guid id) || id == Guid.Empty ||
            !Paths.Equals(manifest, Path.Combine(scratch, "run-" + id.ToString("N"), ManifestFile)))
            throw new IOException("Invalid fixture-key manifest path.");
        return Path.Combine(scratch, "run-" + id.ToString("N"));
    }

    internal static void Watch(string directory)
    {
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!OwnedScratch.Owns(path)) throw new IOException("Key fixture must use a directory allocated by this invocation.");
        lock (directories)
        {
            if (directories.Contains(path)) return;
            before ??= Fingerprints();
            AppendIntent(path, null, null);
            directories.Add(path);
        }
    }

    // Reserve an exact name before the test creates it. A directory hash is useful for
    // discovering unregistered residue, but can never authorize opening or deleting a key.
    internal static string Reserve(string directory, Guid brokerId)
    {
        Watch(directory);
        string name = BrokerIdentity.KeyNameFor(directory, brokerId);
        lock (directories)
        {
            if (intendedNames.Contains(name)) return name;
            var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
            if (before!.Contains(NameFingerprint(name)) || CngKey.Exists(name, provider, CngKeyOpenOptions.Silent))
                throw new IOException("Fixture refuses a key that predates its exact-name reservation.");
            AppendIntent(Path.GetFullPath(directory), brokerId, name);
            intendedNames.Add(name);
            return name;
        }
    }

    private sealed record KeyIntent(string Directory, Guid? BrokerId, string? Name);

    private static void AppendIntent(string path, Guid? brokerId, string? name)
    {
        string root = RunRoot();
        string relative = Path.GetRelativePath(root, path);
        ValidateRelative(root, relative);
        string? manifest = Environment.GetEnvironmentVariable(RunVariable);
        if (manifest is null) return;
        Plain(root);
        Plain(manifest);
        byte[] line = Encoding.UTF8.GetBytes("\n" + JsonSerializer.Serialize(new KeyIntent(relative, brokerId, name)) + "\n");
        // A short, exclusive writer section prevents interleaved JSON from sibling test processes.
        // A leading LF separates the next intact entry if a previous writer died during its write.
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            FileStream stream;
            try { stream = new FileStream(manifest, FileMode.Open, FileAccess.Write, FileShare.Read); }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 && waiting.Elapsed < TimeSpan.FromSeconds(5))
            { Thread.Sleep(10); continue; }
            using (stream)
            {
                stream.Seek(0, SeekOrigin.End);
                stream.Write(line);
                stream.Flush(flushToDisk: true);
            }
            return;
        }
    }

    // The Worker takes its broker ID from this ordinary persistent store on startup.
    // Closing the seed before launch also preserves the Worker's exclusive ownership.
    internal static string ReserveWorker(string directory, TimeProvider? clock = null)
    {
        Watch(directory);
        using var seed = new BrokerStore(Path.Combine(directory, "store"), clock: clock);
        return Reserve(directory, seed.BrokerId);
    }

    // Managed exits have already executed fixture finally blocks. A residue still fails the
    // run even if recovery succeeds. The first enumeration occurred before its first identity.
    internal static void Finish()
    {
        lock (directories)
        {
            if (before is null) return;
            var result = Recover(directories, intendedNames, before);
            if (result.HasResidue) throw new IOException("FIXTURE_KEY_LEAK: " + JsonSerializer.Serialize(result));
        }
    }

    // The PowerShell release runner can use the same write-ahead protocol as the two
    // Python runners without adding a dependency on a Python installation.
    internal static async Task<int> RunSuiteAsync(string[] arguments)
    {
        if (arguments.Contains("--fixture-key-run", StringComparer.Ordinal))
            throw new ArgumentException("A fixture supervisor cannot supervise another fixture supervisor.");
        string scratch = OwnedScratch.SharedRoot;
        Directory.CreateDirectory(scratch);
        Plain(scratch);
        string root = Path.Combine(scratch, "run-" + Guid.NewGuid().ToString("N"));
        if (Path.Exists(root)) throw new IOException("Fixture run already exists.");
        Directory.CreateDirectory(root);
        string? inherited = Environment.GetEnvironmentVariable(RunVariable);
        Environment.SetEnvironmentVariable(RunVariable, Path.Combine(root, ManifestFile));
        Process? suite = null;
        bool prepared = false;
        int outcome = 1, audit = 1;
        try
        {
            if (Supervisor("prepare") != 0) return 2;
            prepared = true;
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add(typeof(FixtureKeyAudit).Assembly.Location);
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            start.Environment["TEMP"] = start.Environment["TMP"] = Path.Combine(root, "process", "temp");
            start.Environment["DESKTOP_AI_COMPANION_DATA_ROOT"] = Path.Combine(root, "process", "data");
            start.Environment["DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT"] = "1";
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            suite = Process.Start(start) ?? throw new IOException("The supervised fixture did not start.");
            Task streams = Task.WhenAll(suite.StandardOutput.BaseStream.CopyToAsync(Console.OpenStandardOutput()),
                                        suite.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError()));
            await suite.WaitForExitAsync();
            await streams.WaitAsync(TimeSpan.FromSeconds(20));
            outcome = suite.ExitCode;
        }
        finally
        {
            try
            {
                if (suite is not null && !suite.HasExited)
                {
                    suite.Kill(entireProcessTree: true);
                    await suite.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
                }
                if (prepared) audit = Supervisor("finish");
            }
            finally
            {
                suite?.Dispose();
                Environment.SetEnvironmentVariable(RunVariable, inherited);
            }
        }
        return outcome == 0 ? audit : outcome;
    }

    internal static int Supervisor(string mode)
    {
        try
        {
            if (Environment.GetEnvironmentVariable(RunVariable) is null) throw new IOException("Missing fixture-key run identifier.");
            string root = RunRoot();
            Plain(OwnedScratch.SharedRoot);
            Plain(root);
            string snapshot = Path.Combine(root, "key-baseline");
            string manifest = Path.Combine(root, ManifestFile);
            if (mode == "prepare")
            {
                if (Directory.EnumerateFileSystemEntries(root).Any()) throw new IOException("Fixture-key run directory must start empty.");
                using (var file = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    file.Write(Encoding.UTF8.GetBytes(string.Join("\n", Fingerprints())));
                    file.Flush(flushToDisk: true);
                }
                using var empty = new FileStream(manifest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                empty.Flush(flushToDisk: true);
                Directory.CreateDirectory(Path.Combine(root, "process", "temp"));
                Directory.CreateDirectory(Path.Combine(root, "process", "data"));
                return 0;
            }
            if (mode != "finish") throw new ArgumentException("Unknown fixture-key supervisor operation.");
            Plain(snapshot);
            Plain(manifest);
            var baseline = File.ReadAllLines(snapshot).ToHashSet(StringComparer.Ordinal);
            if (baseline.Any(s => s.Length != 64 || !s.All(char.IsAsciiHexDigit)))
                throw new IOException("Invalid fixture-key baseline.");
            var paths = new HashSet<string>(Paths);
            var reservations = new HashSet<string>(StringComparer.Ordinal);
            var invalid = new Dictionary<string, string>();
            string[] lines = File.ReadAllText(manifest).Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                if (lines[i].Length == 0) continue;
                try
                {
                    if (i == lines.Length - 1) throw new IOException("Unterminated fixture-key record.");
                    var record = JsonSerializer.Deserialize<KeyIntent>(lines[i]) ?? throw new IOException("Empty fixture-key record.");
                    string path = ValidateRelative(root, record.Directory);
                    if (record is { BrokerId: null, Name: null }) { paths.Add(path); continue; }
                    if (!paths.Contains(path) || record.BrokerId is not Guid id || id == Guid.Empty ||
                        record.Name != BrokerIdentity.KeyNameFor(path, id)) throw new IOException("Invalid exact-name reservation.");
                    reservations.Add(record.Name);
                }
                catch (Exception error) when (error is JsonException or IOException or ArgumentException or UnauthorizedAccessException)
                { invalid["manifest line " + (i + 1)] = error.Message; }
            }
            var result = Recover(paths, reservations, baseline);
            foreach (var failure in invalid) result.Failed.Add(failure.Key, failure.Value);
            try { OwnedScratch.RemoveProcessEnvironment(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { result.Failed["process directory"] = error.Message; }
            Console.WriteLine("FIXTURE_KEY_RESULT=" + JsonSerializer.Serialize(result));
            if (result.HasResidue) return 1;
            // Keep test output left by a stopped child. Remove only the supervisor's metadata.
            File.Delete(manifest);
            File.Delete(snapshot);
            if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FIXTURE_KEY_AUDIT_FAILED: " + error.Message); return 2; }
    }

    private static string ValidateRelative(string root, string relative)
    {
        string[] parts = relative.Split(Path.DirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            parts.Any(p => p.Length == 0 || p is "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new IOException("Invalid fixture-key relative path.");
        string path = Path.GetFullPath(Path.Combine(root, relative));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Fixture-key directory escaped its run.");
        for (string? at = path; !Paths.Equals(at, root); at = Path.GetDirectoryName(at!))
        {
            if (at is null) throw new IOException("Fixture-key directory escaped its run.");
            try { Plain(at); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return path;
    }

    private static void Plain(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Fixture-key audit refuses a linked path.");
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static string NameFingerprint(string name) => Digest(name.ToUpperInvariant());
    private static HashSet<string> Fingerprints() => Names().Select(NameFingerprint).ToHashSet(StringComparer.Ordinal);

    private sealed class CleanupReport
    {
        public List<string> Deleted { get; } = [];
        public List<string> NotFound { get; } = [];
        public List<string> Unregistered { get; } = [];
        public Dictionary<string, string> Failed { get; } = new(StringComparer.Ordinal);
        public bool HasResidue => Deleted.Count + Unregistered.Count + Failed.Count != 0;
    }

    // Directory hashes only identify residue to report. Deletion iterates the exact manifest,
    // never a provider listing, and refuses any name that was already present at entry.
    private static CleanupReport Recover(IEnumerable<string> paths, HashSet<string> reservations, HashSet<string> baseline)
    {
        var report = new CleanupReport();
        var owners = paths.ToLookup(p => Digest(p.ToUpperInvariant())[..16], StringComparer.Ordinal);
        if (owners.Count == 0 && reservations.Count == 0) return report;
        var present = Names();
        bool MatchesDirectory(string name)
        {
            string[] fields = name.Split('.');
            return fields.Length == 4 && Guid.TryParseExact(fields[2], "N", out Guid id) && id != Guid.Empty &&
                owners[fields[3]].Any(path => string.Equals(BrokerIdentity.KeyNameFor(path, id), name, StringComparison.Ordinal));
        }
        foreach (string name in present.Order(StringComparer.Ordinal))
            if (!reservations.Contains(name) && !baseline.Contains(NameFingerprint(name)) && MatchesDirectory(name))
                report.Unregistered.Add(name);
        foreach (string name in reservations.Order(StringComparer.Ordinal))
        {
            if (!MatchesDirectory(name) || baseline.Contains(NameFingerprint(name)))
            {
                report.Failed[name] = "The name predates this run or does not match its recorded directory.";
                continue;
            }
            try
            {
                var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
                if (!CngKey.Exists(name, provider, CngKeyOpenOptions.Silent)) { report.NotFound.Add(name); continue; }
                using var key = CngKey.Open(name, provider, CngKeyOpenOptions.Silent);
                key.Delete();
                if (CngKey.Exists(name, provider, CngKeyOpenOptions.Silent))
                    throw new IOException("FIXTURE_KEY_REMAINS: " + name);
                report.Deleted.Add(name);
            }
            catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException)
            { report.Failed[name] = error.Message; }
        }
        return report;
    }

    private static HashSet<string> Names() => FixtureProviderNames.List().ToHashSet(StringComparer.Ordinal);
}
