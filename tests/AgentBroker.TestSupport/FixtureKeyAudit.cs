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
    private static bool reportedRegistrationGap;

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

    private sealed record KeyIntent(string? Directory, Guid? BrokerId, string? Name);

    private static void AppendIntent(string path, Guid? brokerId, string? name)
    {
        string root = RunRoot();
        string relative = Path.GetRelativePath(root, path);
        ValidateRelative(root, relative);
        string? manifest = Environment.GetEnvironmentVariable(RunVariable);
        if (manifest is null)
        {
            // Watch and Reserve hold the same lock for every append in this process.
            if (!reportedRegistrationGap)
            {
                Console.Error.WriteLine("FIXTURE_KEY_REGISTRATION_GAP: no fixture-key supervisor; a killed run cannot be finalized.");
                reportedRegistrationGap = true;
            }
            return;
        }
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
            Console.WriteLine("FIXTURE_KEY_NEW_UNRELATED=" + result.NewUnrelated);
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
        string manifest = Path.Combine(root, ManifestFile);
        Environment.SetEnvironmentVariable(RunVariable, manifest);
        try
        {
            if (Supervisor("prepare") != 0) return 2;
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8,
                RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8
            };
            start.ArgumentList.Add(typeof(FixtureKeyAudit).Assembly.Location);
            foreach (string argument in arguments) start.ArgumentList.Add(argument);
            start.Environment["TEMP"] = start.Environment["TMP"] = Path.Combine(root, "process", "temp");
            start.Environment["DESKTOP_AI_COMPANION_DATA_ROOT"] = Path.Combine(root, "process", "data");
            start.Environment["DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT"] = "1";
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            using Process suite = StartPreparedChild(() => Process.Start(start), () => Supervisor("finish"));
            async Task<int> ExitCodeAsync()
            {
                await suite.WaitForExitAsync();
                return suite.ExitCode;
            }
            bool StopTree()
            {
                if (suite.HasExited) return false;
                suite.Kill(entireProcessTree: true);
                return true;
            }
            return await FinishAfterExitAsync(ExitCodeAsync, () => Task.WhenAll(
                suite.StandardOutput.BaseStream.CopyToAsync(Console.OpenStandardOutput()),
                suite.StandardError.BaseStream.CopyToAsync(Console.OpenStandardError())),
                StopTree, TimeSpan.FromSeconds(20), manifest, () => Supervisor("finish"), Console.Error);
        }
        finally { Environment.SetEnvironmentVariable(RunVariable, inherited); }
    }

    private static Process StartPreparedChild(Func<Process?> start, Func<int> finish)
    {
        Process? child;
        try { child = start(); }
        // Windows rejected the executable before creating any process. Other launch errors retain the manifest.
        catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode is 2 or 3 or 5 or 193)
        {
            finish();
            throw;
        }
        if (child is not null) return child;
        finish();
        throw new IOException("The supervised fixture did not start.");
    }

    private static async Task<int> FinishAfterExitAsync(Func<Task<int>> exit, Func<Task> drain, Func<bool> stopTree,
        TimeSpan limit, string manifest, Func<int> finish, TextWriter diagnostics)
    {
        Task? streams = null;
        int outcome;
        try
        {
            streams = drain();
            outcome = await exit();
            await streams.WaitAsync(limit);
        }
        catch (Exception error)
        {
            diagnostics.WriteLine("Fixture suite supervision failed: " + error.Message);
            try
            {
                // A child that has already exited cannot identify the owner of a still-open pipe.
                if (!stopTree()) throw new IOException("The direct child is no longer running.");
                await exit().WaitAsync(limit);
                if (streams is null) throw new IOException("The redirected streams were not available.");
                await streams.WaitAsync(limit);
            }
            catch (Exception stopError)
            {
                diagnostics.WriteLine($"Fixture key audit deferred because tree exit is unconfirmed. Retained {manifest}. {stopError.Message}");
                return 2;
            }
            outcome = 2;
        }
        int audit = finish();
        return outcome == 0 ? audit : outcome;
    }

    internal static void VerifySupervisorTimeout()
    {
        const string manifest = "synthetic-retained-key-intents.jsonl";
        var pipe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var diagnostics = new StringWriter();
        int finalized = 0;
        Task<int> Exited() => Task.FromResult(0);
        int Finish() { finalized++; return 0; }
        int result = FinishAfterExitAsync(Exited, () => pipe.Task, () => false, TimeSpan.Zero, manifest, Finish, diagnostics)
            .GetAwaiter().GetResult();
        if (result == 0 || finalized != 0 ||
            !diagnostics.ToString().Contains("tree exit is unconfirmed. Retained " + manifest, StringComparison.Ordinal))
            throw new InvalidOperationException("FIXTURE_KEY_SUPERVISOR_DRAIN");
        pipe.SetResult();
        result = FinishAfterExitAsync(Exited, () => pipe.Task, () => false, TimeSpan.Zero, manifest, Finish, diagnostics)
            .GetAwaiter().GetResult();
        if (result != 0 || finalized != 1)
            throw new InvalidOperationException("FIXTURE_KEY_SUPERVISOR_DRAIN");
        var missing = new System.ComponentModel.Win32Exception(2);
        bool keptStartupError = false;
        try { StartPreparedChild(() => throw missing, () => { finalized++; return 2; }); }
        catch (System.ComponentModel.Win32Exception error) when (ReferenceEquals(error, missing)) { keptStartupError = true; }
        if (finalized != 2 || !keptStartupError) throw new InvalidOperationException("FIXTURE_KEY_SUPERVISOR_START");
        Console.WriteLine("PASS FIXTURE_KEY_SUPERVISOR_DRAIN");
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
                Console.WriteLine("FIXTURE_KEY_RUN=" + manifest);
                string assembly = typeof(FixtureKeyAudit).Assembly.Location;
                Console.WriteLine($"FIXTURE_KEY_FINISH=After confirming all fixture processes have exited, use a fresh PowerShell: $env:{RunVariable}='{manifest.Replace("'", "''")}'; dotnet '{assembly.Replace("'", "''")}' --fixture-key-supervisor finish");
                foreach (string previous in PreviousManifests(OwnedScratch.SharedRoot, root))
                    Console.WriteLine("FIXTURE_KEY_PREVIOUS_RUN=" + previous);
                return 0;
            }
            if (mode != "finish") throw new ArgumentException("Unknown fixture-key supervisor operation.");
            Plain(snapshot);
            Plain(manifest);
            var baseline = File.ReadAllLines(snapshot).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (baseline.Any(s => s.Length != 64 || !s.All(char.IsAsciiHexDigit)))
                throw new IOException("Invalid fixture-key baseline.");
            var (paths, reservations, invalid) = ParseManifest(root, File.ReadAllText(manifest));
            var result = Recover(paths, reservations, baseline);
            foreach (var failure in invalid) result.Failed.Add(failure.Key, failure.Value);
            try { OwnedScratch.RemoveProcessEnvironment(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { result.Failed["process directory"] = error.Message; }
            Console.WriteLine("FIXTURE_KEY_RESULT=" + JsonSerializer.Serialize(result));
            if (result.HasResidue)
            {
                string status = result.Failed.Count == 0 && result.Unregistered.Count == 0
                    ? "FIXTURE_KEY_RECOVERED: the suite left registered keys; all were removed."
                    : "FIXTURE_KEY_INCOMPLETE: fixture-key cleanup needs attention.";
                Console.Error.WriteLine($"{status} Retained {manifest}");
                return 1;
            }
            // Keep test output left by a stopped child. Remove only the supervisor's metadata.
            File.Delete(manifest);
            File.Delete(snapshot);
            if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine("FIXTURE_KEY_AUDIT_FAILED: " + error.Message); return 2; }
    }

    // Validation returns data and numbered input errors. The parser never opens a key provider.
    private static (HashSet<string> Paths, HashSet<string> Reservations, Dictionary<string, string> Invalid)
        ParseManifest(string root, string text)
    {
        var paths = new HashSet<string>(Paths);
        var reservations = new HashSet<string>(StringComparer.Ordinal);
        var invalid = new Dictionary<string, string>();
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (lines[i].Length == 0) continue;
            try
            {
                if (i == lines.Length - 1) throw new IOException("Unterminated fixture-key record.");
                var record = JsonSerializer.Deserialize<KeyIntent>(lines[i]) ?? throw new IOException("Empty fixture-key record.");
                if (record.Directory is null) throw new IOException("Missing fixture-key directory.");
                string path = ValidateRelative(root, record.Directory);
                if (record is { BrokerId: null, Name: null }) { paths.Add(path); continue; }
                if (!paths.Contains(path) || record.BrokerId is not Guid id || id == Guid.Empty ||
                    record.Name != BrokerIdentity.KeyNameFor(path, id)) throw new IOException("Invalid exact-name reservation.");
                reservations.Add(record.Name);
            }
            catch (Exception error) when (error is JsonException or IOException or ArgumentException or UnauthorizedAccessException)
            { invalid["manifest line " + (i + 1)] = error.Message; }
        }
        return (paths, reservations, invalid);
    }

    internal static void VerifyManifestParser()
    {
        string root = Path.Combine(Path.GetTempPath(), "fixture-parser-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(root, "holder");
        Guid id = Guid.NewGuid();
        string name = BrokerIdentity.KeyNameFor(path, id);
        string directory = JsonSerializer.Serialize(new KeyIntent("holder", null, null));
        string reservation = JsonSerializer.Serialize(new KeyIntent("holder", id, name));
        string text = string.Join('\n', new[] {
            "{", "{}", reservation, directory, JsonSerializer.Serialize(new KeyIntent(" ", null, null)),
            JsonSerializer.Serialize(new KeyIntent("holder", id, "invalid-fixture-name")), reservation, "{}"
        });
        var records = ParseManifest(root, text);
        string[] expectedErrors = { "manifest line 1", "manifest line 2", "manifest line 3",
                                    "manifest line 5", "manifest line 6", "manifest line 8" };
        if (!records.Paths.SetEquals(new[] { path }) || !records.Reservations.SetEquals(new[] { name }) ||
            !records.Invalid.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(expectedErrors))
            throw new InvalidOperationException("FIXTURE_KEY_MANIFEST_PARSER: invalid lines must not hide later valid records.");
        Console.WriteLine("PASS FIXTURE_KEY_MANIFEST_PARSER");
    }

    private static IEnumerable<string> PreviousManifests(string scratch, string current)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string entry in Directory.EnumerateDirectories(scratch, "run-*", options).Order(Paths))
        {
            string leaf = Path.GetFileName(entry);
            if (Paths.Equals(entry, current) || !leaf.StartsWith("run-", StringComparison.Ordinal) ||
                !Guid.TryParseExact(leaf[4..], "N", out Guid id) || id == Guid.Empty) continue;
            string previous = Path.Combine(entry, ManifestFile);
            if (File.Exists(previous)) yield return previous;
        }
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
        public int NewUnrelated { get; set; }
        public bool HasResidue => Deleted.Count + Unregistered.Count + Failed.Count != 0;
    }

    // Directory hashes only identify residue to report. Deletion iterates the exact manifest,
    // never a provider listing, and refuses any name that was already present at entry.
    private static CleanupReport Recover(IEnumerable<string> paths, HashSet<string> reservations, HashSet<string> baseline)
        => Recover(paths, reservations, baseline, Names(), DeleteExact);

    private static CleanupReport Recover(IEnumerable<string> paths, HashSet<string> reservations, HashSet<string> baseline,
        HashSet<string> present, Func<string, bool> deleteExact)
    {
        var report = new CleanupReport();
        var owners = paths.ToLookup(p => Digest(p.ToUpperInvariant())[..16], StringComparer.Ordinal);
        bool MatchesDirectory(string name)
        {
            string[] fields = name.Split('.');
            return fields.Length == 4 && Guid.TryParseExact(fields[2], "N", out Guid id) && id != Guid.Empty &&
                owners[fields[3]].Any(path => string.Equals(BrokerIdentity.KeyNameFor(path, id), name, StringComparison.Ordinal));
        }
        var newUnrelated = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in present.Order(StringComparer.Ordinal))
        {
            string fingerprint = NameFingerprint(name);
            if (baseline.Contains(fingerprint) || reservations.Contains(name)) continue;
            if (MatchesDirectory(name)) report.Unregistered.Add(name);
            else newUnrelated.Add(fingerprint);
        }
        // A provider can list another casing of a known fixture name. Ignore its fingerprint in the count only.
        newUnrelated.ExceptWith(reservations.Concat(report.Unregistered).Select(NameFingerprint));
        report.NewUnrelated = newUnrelated.Count;
        foreach (string name in reservations.Order(StringComparer.Ordinal))
        {
            if (baseline.Contains(NameFingerprint(name)))
            {
                report.Failed[name] = "The exact-name reservation was present in the fixture-key baseline.";
                continue;
            }
            if (!MatchesDirectory(name))
            {
                report.Failed[name] = "The name does not match its recorded directory.";
                continue;
            }
            try
            {
                if (deleteExact(name)) report.Deleted.Add(name);
                else report.NotFound.Add(name);
            }
            catch (Exception error) when (error is CryptographicException or IOException or UnauthorizedAccessException)
            { report.Failed[name] = error.Message; }
        }
        return report;
    }

    private static bool DeleteExact(string name)
    {
        var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        if (!CngKey.Exists(name, provider, CngKeyOpenOptions.Silent)) return false;
        using var key = CngKey.Open(name, provider, CngKeyOpenOptions.Silent);
        key.Delete();
        if (CngKey.Exists(name, provider, CngKeyOpenOptions.Silent))
            throw new IOException("FIXTURE_KEY_REMAINS: " + name);
        return true;
    }

    internal static void VerifyBaselineRefusal()
    {
        string path = Path.Combine(Path.GetTempPath(), "synthetic-owned");
        string stale = BrokerIdentity.KeyNameFor(path, Guid.NewGuid());
        string fresh = BrokerIdentity.KeyNameFor(path, Guid.NewGuid());
        string unregistered = BrokerIdentity.KeyNameFor(path, Guid.NewGuid());
        string other = BrokerIdentity.KeyNameFor(Path.Combine(Path.GetTempPath(), "synthetic-other"), Guid.NewGuid());
        var present = new HashSet<string>(StringComparer.Ordinal)
        {
            stale, fresh, fresh.ToUpperInvariant(), unregistered, unregistered.ToUpperInvariant(), other, other.ToUpperInvariant()
        };
        var attempted = new List<string>();
        bool RemoveFake(string name) { attempted.Add(name); return present.Remove(name); }
        var report = Recover([path], [stale, fresh], [NameFingerprint(stale)], present, RemoveFake);
        if (!attempted.SequenceEqual([fresh]) || !present.Contains(stale) || !present.Contains(other) ||
            !report.Failed.ContainsKey(stale))
            throw new InvalidOperationException("FIXTURE_KEY_BASELINE_REFUSAL");
        if (present.Contains(fresh) || !report.Deleted.SequenceEqual([fresh]))
            throw new InvalidOperationException("FIXTURE_KEY_REGISTERED_DELETE");
        if (report.NewUnrelated != 1 || !report.Unregistered.SequenceEqual([unregistered]))
            throw new InvalidOperationException("FIXTURE_KEY_UNRELATED_COUNT");
        Console.WriteLine("PASS FIXTURE_KEY_BASELINE_REFUSAL");
    }

    private static HashSet<string> Names() => FixtureProviderNames.List().ToHashSet(StringComparer.Ordinal);
}
