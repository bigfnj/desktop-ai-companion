namespace AgentBroker.TestSupport;

// Invocation-owned test data only. Never enumerate or remove another invocation's scratch directory.
internal sealed class OwnedScratch : IDisposable
{
    private static readonly string parent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "scratch"));
    internal static string SharedRoot => parent;
    private static readonly string runRoot = FixtureKeyAudit.RunRoot(parent);
    private static readonly HashSet<string> allocated = new(StringComparer.OrdinalIgnoreCase);
    private bool disposed;
    internal string Root { get; }

    private OwnedScratch(string prefix)
    {
        Directory.CreateDirectory(runRoot);
        Plain(runRoot);
        Root = AllocatePath(prefix);
        if (Path.Exists(Root)) throw new IOException("The owned scratch path already exists.");
        Directory.CreateDirectory(Root);
    }

    internal static OwnedScratch Create(string prefix) => new(prefix);

    internal static bool IsDirectChild(string path) =>
        string.Equals(Path.GetDirectoryName(path), runRoot, StringComparison.OrdinalIgnoreCase);

    internal static bool Owns(string path)
    {
        lock (allocated)
            return allocated.Any(root => string.Equals(root, path, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    // Some fixtures manage their own cleanup or require the path to start absent.
    internal static string AllocatePath(string prefix)
    {
        if (prefix.Length == 0 || prefix.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            throw new ArgumentException("A plain scratch prefix is required.");
        string path = Path.Combine(runRoot, prefix + "-" + Guid.NewGuid().ToString("N"));
        if (Path.Exists(path)) throw new IOException("The allocated scratch path already exists.");
        lock (allocated) allocated.Add(path);
        FixtureKeyAudit.Watch(path);
        return path;
    }

    internal static HashSet<string> ExistingRoots()
    {
        lock (allocated) return allocated.Where(Exists).ToHashSet(allocated.Comparer);

        static bool Exists(string path)
        {
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        RemoveDirectTree(Root, runRoot);
        disposed = true;
    }

    internal static void RemoveProcessEnvironment()
    {
        if (Environment.GetEnvironmentVariable(FixtureKeyAudit.RunVariable) is null)
            throw new IOException("A supervised run is required to remove its process directory.");
        string supervised = FixtureKeyAudit.RunRoot();
        RemoveDirectTree(Path.Combine(supervised, "process"), supervised);
    }

    private static void RemoveDirectTree(string path, string parentDirectory)
    {
        string resolved = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(resolved), parentDirectory, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Owned scratch cleanup requires a direct child of its parent.");
        Plain(parentDirectory);
        try { Plain(resolved); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        var files = new List<string>(); var directories = new List<string>();
        Collect(resolved);
        // Preflight the complete tree before deleting anything. Recheck every path before its own mutation.
        foreach (string file in files) { CheckParents(file); Plain(file); File.Delete(file); }
        foreach (string directory in directories.AsEnumerable().Reverse())
        { CheckParents(directory); Plain(directory); Directory.Delete(directory); }
        if (Path.Exists(resolved)) throw new IOException("Owned scratch cleanup left its root behind.");

        void Collect(string directory)
        {
            Plain(directory); directories.Add(directory);
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = Plain(entry);
                if ((attributes & FileAttributes.Directory) != 0) Collect(entry);
                else files.Add(entry);
            }
        }
        void CheckParents(string path)
        {
            string? current = Path.GetDirectoryName(path);
            while (current is not null && current.Length >= resolved.Length)
            { Plain(current); if (current == resolved) break; current = Path.GetDirectoryName(current); }
        }
    }

    private static FileAttributes Plain(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Owned scratch cleanup refuses linked paths.");
        return attributes;
    }
}

internal sealed class ScratchAudit : IDisposable
{
    internal bool PrimaryFailureReported { get; set; }

    internal void ReportFailure(Exception error, string? context = null)
    {
        PrimaryFailureReported = true;
        WriteFailure(error, context);
    }

    internal static void WriteFailure(Exception error, string? context = null)
    {
        // Mutation graders consume the original exception and stack from stderr.
        Console.Error.WriteLine(error);
        string detail = error.GetType().Name + ": " + error.Message;
        Console.WriteLine("FAIL: " + (context is null ? detail : context + ": " + detail));
    }

    private readonly HashSet<string> before;
    private readonly Action? finishKeys;
    private readonly Func<HashSet<string>> existingRoots;
    private int? passingAssertions;

    internal ScratchAudit(bool auditKeys = false) : this(auditKeys ? FixtureKeyAudit.Finish : null, OwnedScratch.ExistingRoots) { }

    internal ScratchAudit(Action? finishKeys, Func<HashSet<string>> existingRoots)
    {
        this.finishKeys = finishKeys;
        this.existingRoots = existingRoots;
        before = existingRoots();
    }

    // The enclosing suite disposes its owned scratch before this audit. Only the completed audit emits a pass.
    internal void PassAfterCleanup(int assertions) => passingAssertions = assertions;

    public void Dispose()
    {
        var failures = new List<Exception>();
        try { finishKeys?.Invoke(); }
        catch (Exception error) { failures.Add(error); }
        try
        {
            var remaining = existingRoots().Except(before, StringComparer.OrdinalIgnoreCase).ToArray();
            if (remaining.Length != 0)
            {
                string message = "SCRATCH_INVOCATION_CLEAN: test-data roots remain: " + string.Join(", ", remaining.Select(Path.GetFileName));
                if (PrimaryFailureReported) Console.Error.WriteLine("SCRATCH_RETAINED_AFTER_FAILURE: " + message);
                else failures.Add(new IOException(message));
            }
        }
        catch (Exception error) { failures.Add(error); }

        if (PrimaryFailureReported)
        {
            foreach (var error in failures) Console.Error.WriteLine(error);
            return;
        }
        if (failures.Count != 0)
        {
            Exception failure = failures.Count == 1 ? failures[0] : new AggregateException("Fixture cleanup failed.", failures);
            if (passingAssertions.HasValue) { WriteFailure(failure); Console.WriteLine("RESULT=FAIL"); }
            throw failure;
        }
        if (passingAssertions is int count)
        {
            passingAssertions = null;
            Console.WriteLine($"RESULT=PASS assertions={count}");
        }
    }
}
