using AgentBroker.TestSupport;
using System.Diagnostics;

internal static class ScratchLifetimeChecks
{
    internal static void VerifyAuditCompletion()
    {
        var keyError = new IOException("Synthetic fixture-key audit failed.");
        int rootReads = 0;
        var failing = new ScratchAudit(() => throw keyError,
            () => ++rootReads == 1 ? [] : ["synthetic-leftover"]);
        var healthy = new ScratchAudit(null, () => []);
        using var output = new StringWriter();
        using var errorOutput = new StringWriter();
        var originalOutput = Console.Out;
        var originalError = Console.Error;
        try
        {
            Console.SetOut(output);
            Console.SetError(errorOutput);
            failing.PassAfterCleanup(5);
            AggregateException? failure = null;
            try { failing.Dispose(); } catch (Exception error) { failure = error as AggregateException; }
            if (failure?.InnerExceptions.Count != 2 || !failure.InnerExceptions.Contains(keyError) || rootReads != 2 ||
                !failure.InnerExceptions.Any(e => e.Message.Contains("synthetic-leftover", StringComparison.Ordinal)))
                throw new InvalidOperationException("FIXTURE_SCRATCH_BOTH_AUDITS");
            string failed = output.ToString();
            if (failed.Contains("RESULT=PASS", StringComparison.Ordinal) || !failed.Contains("RESULT=FAIL", StringComparison.Ordinal))
                throw new InvalidOperationException("FIXTURE_SCRATCH_RESULT_ORDER");
            output.GetStringBuilder().Clear();
            healthy.PassAfterCleanup(7);
            if (output.GetStringBuilder().Length != 0) throw new InvalidOperationException("FIXTURE_SCRATCH_RESULT_ORDER");
            healthy.Dispose();
            if (output.ToString().TrimEnd() != "RESULT=PASS assertions=7") throw new InvalidOperationException("FIXTURE_SCRATCH_RESULT_ORDER");
        }
        finally
        {
            Console.SetOut(originalOutput);
            Console.SetError(originalError);
        }
        Console.WriteLine("PASS FIXTURE_SCRATCH_AUDIT_COMPLETION");
    }

    internal static async Task<int> HoldRootAsync()
    {
        using var owned = OwnedScratch.Create("audit-peer");
        // The root sits under the checkout, and the parent reads this line as UTF-8; the console code page would
        // replace a non-ASCII checkout path's characters, so this private stream is written as UTF-8 too.
        await using var output = new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false));
        await output.WriteLineAsync(owned.Root);
        await output.FlushAsync();
        await Console.In.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return 0;
    }

    private static async Task CheckConcurrentOwnerAsync(Action<bool, string> check)
    {
        using var environment = OwnedScratch.Create("audit-peer-environment");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        start.ArgumentList.Add(typeof(ScratchLifetimeChecks).Assembly.Location);
        start.ArgumentList.Add("--scratch-audit-holder");
        start.Environment["TEMP"] = start.Environment["TMP"] = Directory.CreateDirectory(Path.Combine(environment.Root, "temp")).FullName;
        start.Environment["DESKTOP_AI_COMPANION_DATA_ROOT"] = Directory.CreateDirectory(Path.Combine(environment.Root, "data")).FullName;
        using var audit = new ScratchAudit();
        using var peer = Process.Start(start) ?? throw new IOException("The scratch audit peer did not start.");
        string root;
        bool clean = true;
        try
        {
            root = await peer.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15))
                ?? throw new IOException("The scratch audit peer exited before allocating its root.");
            if (!Directory.Exists(root)) throw new IOException("The scratch audit peer did not create its root.");
            try { audit.Dispose(); }
            catch (IOException e) when (e.Message.Contains(Path.GetFileName(root), StringComparison.Ordinal)) { clean = false; }
        }
        finally
        {
            peer.StandardInput.Close();
            if (!peer.WaitForExit(10000)) { peer.Kill(entireProcessTree: true); throw new IOException("The scratch audit peer did not exit."); }
        }
        check(clean && peer.ExitCode == 0 && !Directory.Exists(root),
            "SCRATCH_CONCURRENT_OWNER: the audit ignores a live root that another process creates and removes");
    }

    internal static async Task RunAsync(Action<bool, string> check)
    {
        Console.WriteLine("WITNESS: POSTPUSH_SCRATCH_LIFETIME_EXECUTED");
        string root;
        using (var owned = OwnedScratch.Create("lifetime"))
        {
            root = owned.Root;
            Directory.CreateDirectory(Path.Combine(root, "nested"));
            File.WriteAllText(Path.Combine(root, "nested", "synthetic.txt"), "Synthetic fixture bytes.");
        }
        check(!Path.Exists(root), "SCRATCH_OWNED_REMOVED: disposal removes and verifies the exact created tree");
        var fixture = new ToolFixture("fixture-lifetime");
        string fixtureRoot = fixture.Root;
        fixture.Register("Synthetic cleanup witness");
        await fixture.DisposeAsync();
        check(!Path.Exists(fixtureRoot), "SCRATCH_FIXTURE_WIRING: the real shared fixture closes the store and removes its root");
        // N-bd-int-w3-31 (2): limits the store refuses make the fixture's constructor throw after it created its scratch root;
        // that root is gone afterwards. WITNESS in the same check: the constructor did throw, so the count is not unchanged
        // because nothing was created.
        string scratchParent = Path.GetDirectoryName(fixtureRoot)!;
        int refusedBefore = Directory.GetDirectories(scratchParent, "fixture-refused-*").Length;
        bool constructorThrew = false;
        try
        {
            var unexpected = new ToolFixture("fixture-refused", new AgentBroker.Core.BrokerLimits(MaximumMessages: 0));
            await unexpected.DisposeAsync();
        }
        catch (ArgumentOutOfRangeException) { constructorThrew = true; }
        check(constructorThrew && Directory.GetDirectories(scratchParent, "fixture-refused-*").Length == refusedBefore,
            "SCRATCH_FIXTURE_CONSTRUCTOR_FAILURE: a fixture whose constructor throws removes the scratch root it created");

        using (var audit = new ScratchAudit())
        {
            var leaked = OwnedScratch.Create("audit-witness");
            bool refused = false;
            try { audit.Dispose(); }
            catch (IOException error) when (error.Message.StartsWith("SCRATCH_INVOCATION_CLEAN", StringComparison.Ordinal)) { refused = true; }
            finally { leaked.Dispose(); }
            check(refused, "SCRATCH_AUDIT_FIRES: a newly leaked invocation root fails the actual cleanup audit");
        }

        using (var audit = new ScratchAudit())
        {
            string manual = OwnedScratch.AllocatePath("manual-cleanup");
            Directory.CreateDirectory(manual);
            bool detected = false;
            try { audit.Dispose(); }
            catch (IOException error) when (error.Message.Contains(Path.GetFileName(manual), StringComparison.Ordinal)) { detected = true; }
            finally { Directory.Delete(manual); }
            check(detected, "SCRATCH_MANUAL_ROOT: fixtures with their own cleanup remain covered by the audit");
        }
        await CheckConcurrentOwnerAsync(check);

        using var target = OwnedScratch.Create("link-target");
        using var linked = OwnedScratch.Create("link-root");
        string sentinel = Path.Combine(target.Root, "synthetic-sentinel.txt");
        File.WriteAllText(sentinel, "Synthetic sentinel.");
        string link = Path.Combine(linked.Root, "linked-child");
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
        {
            Arguments = "/d /c mklink /J \"" + link + "\" \"" + target.Root + "\"",
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        using (var process = System.Diagnostics.Process.Start(start) ?? throw new IOException("Synthetic junction did not start."))
        {
            var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAll(output, error);
            if (process.ExitCode != 0) throw new IOException("Synthetic junction creation failed.");
        }
        bool linkedRefused = false;
        try { linked.Dispose(); }
        catch (IOException error) when (error.Message.Contains("linked", StringComparison.Ordinal)) { linkedRefused = true; }
        finally
        {
            // Remove this exact created link itself, without recursive traversal, before retrying its owned parent.
            if (Directory.Exists(link)) Directory.Delete(link);
            linked.Dispose();
        }
        check(linkedRefused && File.ReadAllText(sentinel) == "Synthetic sentinel.",
            "SCRATCH_LINK_REFUSED: cleanup refuses a linked child before touching the separate owned target");
    }
}
