using AgentBroker.CodexDesktopAdapter;
using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Adapters;
using AgentBroker.Protocol;
using Microsoft.AspNetCore.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

// Lane 1109-q (AgentBroker 1.10.9, Codex queue wake, the delivery side; DESIGN revision 2 section 6.2 and amendments A5-A11).
// Policy checks with fakes of CodexQueueContracts.cs only: no codex.exe, no Codex profile, no %USERPROFILE%\.codex, no engine
// process, no Restart Manager query. The homes below are names, never touched on disk. --codex-engine-queue-only.
internal static class CodexEngineQueueWakeChecks
{
    internal static async Task<bool> LaunchAttemptConsumesSlotAsync()
    {
        await using var fixture = Fixture.Create();
        Guid thread = Guid.NewGuid();
        var row = await fixture.EligibleRowAsync(thread);
        fixture.Gate.Result = _ => new(CodexQueueRunState.NotStarted, null, "", false, "not_started");
        fixture.Send(row.Address);
        var attempted = await fixture.AttemptAsync();
        // Even a run reported as NotStarted consumed an attempt. At exactly the spacing boundary the same mail can try again.
        var immediate = await fixture.AttemptAsync();
        fixture.Clock.Advance(CodexQueueAdapter.PerThreadSpacing);
        await fixture.PassAsync();
        var next = await fixture.AttemptAsync();
        return attempted?.Reason == "codex_wake_not_started" && immediate?.Reason == "codex_wake_rate_limited" &&
            next?.Reason == "codex_wake_not_started" && fixture.Gate.Runs == 2;
    }

    private const string HomeA = @"C:\synthetic-codex\home-a";
    private const string HomeB = @"C:\synthetic-codex\home-b";
    private const string EngineImage = @"C:\synthetic-codex\extensions\openai.chatgpt-26.1.2-win32-x64\bin\codex.exe";

    internal static async Task RunAsync(Action<bool, string> check)
    {
        Pure(check);
        LockDirectoryPages(check);
        await DiscoveryAsync(check);
        await RuntimeLifecycleChecks.QueueLeaseTraceAsync(check);
        await DeliveryOutcomesAsync(check);
        await GatesAsync(check);
        await BoundaryAsync(check);
        await LimitsAsync(check);
        await EnrollmentAsync(check);
        GrantStore(check);
        await MigrationAsync(check);
        await PreflightAsync(check);
        await RetiredRouterAsync(check);
        await EndToEndAsync(check);
        await RecoveryTextAsync(check);
        await HomeScopedPreflightAsync(check);
        AccountingReclaimed(check);
        await BusyAndSelfImageAsync(check);
        SaveAdmitsWhatRestartReads(check);
        await OrphanGrantRevokeAsync(check);
        await HomeTurnsUnverifiedAsync(check);
        await UnsavedRevocationRetryAsync(check);
        await DefaultOnAsync(check);
        await ImageReasonsAsync(check);
        await PartialCensusAsync(check);
        await PartialPageQueriesAsync(check);
    }

    private static async Task PartialPageQueriesAsync(Action<bool, string> check)
    {
        await using var f = Fixture.Create();
        var live = Guid.NewGuid();
        await f.EligibleRowAsync(live);
        var stale = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var thread in stale) f.Locks.Holdings.Add(thread, new(thread, -1, null, null, "unheld"));
        f.Locks.Page = stale;
        f.Locks.QueryLimit = 1;
        bool renewed = false;
        var reached = new HashSet<Guid>();
        for (int pass = 0; pass < 8; pass++)
        {
            var sessions = await f.PassAsync();
            reached.UnionWith(f.Locks.LastQuery);
            if (f.Locks.LastQuery.Contains(live) && sessions.Any(s => s.Address.SessionId == CodexQueueAdapter.SessionIdOf(live)))
                renewed = true;
            f.Locks.Page = [];
        }
        check(stale.All(reached.Contains), "CODEX_LOCK_PAGE_DEADLINE: an unfinished page reaches its remaining names before the next listing");
        check(renewed, "CODEX_LOCK_PAGE_LIVE: a previously bound chat is freshly queried while other pages pass");
        check(!f.Adapter.DiscoveryCensusComplete && f.Adapter.DiscoveryDiagnostics.Any(d => d.Code == "codex_lock_bound"),
            "CODEX_LOCK_PAGE_CENSUS: a fully queried partial page still reports a partial directory");
    }

    private static void LockDirectoryPages(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("codex-lock-pages");
        string first = Path.Combine(scratch.Root, "first");
        string second = Path.Combine(scratch.Root, "second");
        string firstLocks = Directory.CreateDirectory(Path.Combine(first, "thread-writer-locks")).FullName;
        string secondLocks = Directory.CreateDirectory(Path.Combine(second, "thread-writer-locks")).FullName;
        var expected = new HashSet<Guid>();
        for (int i = 1; i <= CodexLockNames.MaximumThreads * 4 + 3; i++)
        {
            var thread = new Guid(i, 0, 0, new byte[8]);
            expected.Add(thread);
            File.WriteAllBytes(Path.Combine(firstLocks, thread.ToString("D") + ".lock"), []);
        }
        var last = Guid.NewGuid();
        File.WriteAllBytes(Path.Combine(secondLocks, last.ToString("D") + ".lock"), []);
        expected.Add(last);
        ICodexLockSource source = new WindowsCodexLockSource(first, [second]);
        using var lifetime = source as IDisposable;
        var seen = new HashSet<Guid>();
        bool boundedPages = true;
        for (int pass = 0; pass < 8 && seen.Count < expected.Count; pass++)
        {
            var page = source.List(default);
            boundedPages &= page.Failure is null && page.Threads.Count <= CodexLockNames.MaximumThreads && page.IsPartialPage;
            seen.UnionWith(page.Threads);
        }
        check(seen.SetEquals(expected), "CODEX_LOCK_PAGES_ADVANCE: bounded passes reach every stable lock name and the later home");
        check(boundedPages, "CODEX_LOCK_PAGES_PARTIAL: even the last page of a multi-pass listing cannot prove absence");
        var firstPage = source.List(default);
        var canceled = source.List(new CancellationToken(true));
        var resumedPage = source.List(default);
        check(canceled.IsPartialPage && canceled.Threads.Count == 0 &&
            firstPage.Threads.Union(resumedPage.Threads).Count() > CodexLockNames.MaximumThreads,
            "CODEX_LOCK_PAGE_CANCELED: a discovery deadline preserves progress for the next healthy listing");
        ICodexLockSource small = new WindowsCodexLockSource(second, []);
        using var smallLifetime = small as IDisposable;
        var complete = small.List(default);
        check(complete.Failure is null && complete.Threads.SequenceEqual([last]) && !complete.IsPartialPage,
            "CODEX_LOCK_PAGES_COMPLETE: a small directory returns a complete fresh census");
        for (int i = 1; i < CodexLockNames.MaximumThreads; i++)
            File.WriteAllBytes(Path.Combine(secondLocks, new Guid(i, 0, 0, new byte[8]).ToString("D") + ".lock"), []);
        var exact = small.List(default);
        check(exact.Threads.Count == CodexLockNames.MaximumThreads && !exact.IsPartialPage,
            "CODEX_LOCK_PAGES_EXACT_BOUND: exactly 256 distinct names fit in one complete listing");

        string sparse = Path.Combine(scratch.Root, "sparse");
        string sparseLocks = Directory.CreateDirectory(Path.Combine(sparse, "thread-writer-locks")).FullName;
        for (int i = 0; i <= CodexLockNames.MaximumThreads * 4; i++)
            File.WriteAllBytes(Path.Combine(sparseLocks, $"placeholder-{i}.lock"), []);
        ICodexLockSource sparseSource = new WindowsCodexLockSource(sparse, [second]);
        using var sparseLifetime = sparseSource as IDisposable;
        var skipped = sparseSource.List(default);
        var resumed = sparseSource.List(default);
        check(skipped.Threads.Count == 0 && skipped.IsPartialPage && resumed.Threads.Contains(last),
            "CODEX_LOCK_PAGES_RAW_BOUND: invalid names consume bounded work and a later pass still reaches the next home");
    }

    private static async Task PartialCensusAsync(Action<bool, string> check)
    {
        await using var f = Fixture.Create();
        var thread = Guid.NewGuid();
        await f.EligibleRowAsync(thread);
        f.Locks.Holdings.Clear();
        f.Locks.Truncated = 1;
        check((await f.PassAsync()).Count == 0 && !f.Adapter.DiscoveryCensusComplete &&
            f.Adapter.DiscoveryDiagnostics.Any(d => d.Code == "codex_lock_bound"),
            "CODEX_CENSUS_TRUNCATED: an omitted lock name cannot establish the absence of a busy recipient");

        f.Locks.Truncated = 0;
        f.Locks.SnapshotFailed = true;
        check((await f.PassAsync()).Count == 0 && !f.Adapter.DiscoveryCensusComplete &&
            f.Adapter.DiscoveryDiagnostics.Any(d => d.Code == "codex_engine_snapshot_failed"),
            "CODEX_CENSUS_SNAPSHOT_FAILED: unbound results from a failed process snapshot cannot establish absence");

        f.Locks.SnapshotFailed = false;
        await f.EligibleRowAsync(thread);
        var engine = f.Locks.Holdings[thread].Holder!;
        f.Locks.Live = [engine];
        f.Locks.Holdings[thread] = CodexEngineBinding.ClassifyHolding(thread, [WriterLockObservation.Failed],
            new CodexEngineSet([engine], new HashSet<uint>()));
        check((await f.PassAsync()).Count == 0 && !f.Adapter.DiscoveryCensusComplete &&
            f.Adapter.LastDiscoveryTrace?.Single().Outcome == "query_failed",
            "CODEX_CENSUS_LOCK_READ_FAILED: one unreadable lock cannot clear busy evidence even when its engine was found");
        bool ambiguous = true;
        foreach (var reason in new[] { "lock_path_reparse", "multiple_holders", "ambiguous_homes", "start_time_mismatch", "unknown_result" })
        {
            f.Locks.Holdings[thread] = new(thread, -1, null, null, reason);
            ambiguous &= (await f.PassAsync()).Count == 0 && !f.Adapter.DiscoveryCensusComplete;
        }
        check(ambiguous, "CODEX_CENSUS_INDETERMINATE: ambiguous or unknown holder evidence cannot establish absence");
        bool conclusive = true;
        foreach (var reason in new[] { "lock_missing", "no_holder", "foreign_holder" })
        {
            f.Locks.Holdings[thread] = new(thread, -1, null, null, reason);
            conclusive &= (await f.PassAsync()).Count == 0 && f.Adapter.DiscoveryCensusComplete;
        }
        check(conclusive, "CODEX_CENSUS_CONCLUSIVE_LOCK: missing, unheld or solely foreign-held locks can establish absence");
        var other = Guid.NewGuid();
        f.Locks.Holdings[other] = new(other, -1, null, null, "no_holder");
        await f.PassAsync();
        bool mixed = true;
        foreach (var (failed, unheld) in new[] { (thread, other), (other, thread) })
        {
            f.Locks.Holdings[failed] = new(failed, -1, null, null, "query_failed");
            f.Locks.Holdings[unheld] = new(unheld, -1, null, null, "no_holder");
            mixed &= (await f.PassAsync()).Count == 0 && !f.Adapter.DiscoveryCensusComplete;
        }
        check(mixed, "CODEX_CENSUS_MIXED_LOCKS: one indeterminate result keeps a whole pass partial in either query order");
        f.Locks.Holdings.Clear();
        check((await f.PassAsync()).Count == 0 && f.Adapter.DiscoveryCensusComplete,
            "CODEX_CENSUS_COMPLETE_EMPTY: a subsequent complete empty pass can end a busy observation");
    }

    private static async Task ImageReasonsAsync(Action<bool, string> check)
    {
        (string Cause, string Label)[] reasons =
        {
            ("image_process_open_failed", "process open failed"),
            ("image_process_query_failed", "process details unavailable"),
            ("image_file_in_use", "program file in use"),
            ("image_file_access_denied", "program file access denied"),
            ("image_file_not_found", "program file not found"),
            ("image_file_open_failed", "program file open failed"),
            ("image_held_path_failed", "program path not verified"),
            ("image_comparison_unavailable", "file comparison unavailable"),
            ("image_comparison_unsupported", "file comparison unsupported"),
            ("image_comparison_denied", "file comparison denied"),
            ("image_comparison_failed", "file comparison failed"),
            ("image_signature_check_failed", "signature check failed"),
            ("image_check_timeout", "check timed out"),
            ("image_check_cancelled", "check cancelled"),
            ("image_check_failed", "unexpected check failure"),
            ("private fixture detail", "program not verified")
        };
        foreach (var (cause, label) in reasons)
        {
            await using var f = Fixture.Create();
            var row = await f.EligibleRowAsync(Guid.NewGuid());
            var message = f.Send(row.Address);
            f.Gate.Refuse = cause;
            var attempt = await f.AttemptAsync();
            var observed = (await f.PassAsync()).Single();
            var wakeEvent = f.Events.Single(e => e["event"]?.GetValue<string>() == CodexQueueAdapter.WakeEvent);
            string expectedCode = cause == "private fixture detail" ? "image_unverified" : cause;
            check(attempt is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_image_refused" }
                && f.Gate.Runs == 0 && observed.Capabilities.HasFlag(SessionCapabilities.Receive)
                && !observed.Capabilities.HasFlag(SessionCapabilities.WakeIdle)
                && f.Store.ReadPendingInbox(row.Address).Entries.Any(e => e.Receipt.Message.Id == message.Id)
                && wakeEvent["runReason"]?.GetValue<string>() == expectedCode
                && f.Adapter.DiscoveryDiagnostics.Any(d => d.Code == "codex_wake_not_eligible" && d.Description == $"Not wakeable: {label} 1."),
                $"CODEX_WAKE_IMAGE_REASON_{expectedCode}: the pane and event explain refusal while mail stays readable");
        }

        await using (var many = Fixture.Create())
        {
            var byThread = new Dictionary<Guid, string>();
            foreach (var item in reasons)
            {
                var thread = Guid.NewGuid();
                byThread.Add(thread, item.Cause);
                many.Locks.Hold(thread, Engine(400, 4000));
            }
            many.Gate.RefuseFor = target => byThread[target.ThreadId];
            await many.PassAsync();
            var notes = many.Adapter.DiscoveryDiagnostics.Where(d => d.Code == "codex_wake_not_eligible").ToList();
            var groups = notes.SelectMany(d => d.Description["Not wakeable: ".Length..^1].Split(", ")).Order().ToArray();
            check(notes.Count > 1 && notes.All(d => d.Note && d.ToStatusText() == d.Code + ": " + d.Description) &&
                groups.SequenceEqual(reasons.Select(item => item.Label + " 1").Order()),
                "CODEX_WAKE_COMPLETE_REASON_COUNTS: every group fits the actual status formatter when several causes coexist");
            Console.WriteLine("WITNESS: CODEX_WAKE_CAUSE_NOTES " + JsonSerializer.Serialize(notes.Select(d => d.ToStatusText())));
        }

        foreach (var (error, reason) in new (Exception, string)[]
        {
            (new TimeoutException("private fixture detail"), "image_check_timeout"),
            (new OperationCanceledException("private fixture detail"), "image_check_cancelled"),
            (new InvalidOperationException("private fixture detail"), "image_check_failed")
        })
        {
            await using var f = Fixture.Create();
            var row = await f.EligibleRowAsync(Guid.NewGuid());
            f.Send(row.Address);
            f.Gate.OnAcquire = _ => Task.FromException(error);
            var attempt = await f.AttemptAsync();
            check(attempt?.Outcome == AdapterAdmission.DeferredNotSubmitted && f.Gate.Runs == 0 &&
                f.Events.Any(e => e["event"]?.GetValue<string>() == CodexQueueAdapter.WakeEvent &&
                    e["runReason"]?.GetValue<string>() == reason),
                $"CODEX_WAKE_ACQUIRE_EXCEPTION_{reason}: a faulted preflight produces the fixed reason");
        }

        await using var waiting = Fixture.Create();
        var waitingRow = await waiting.EligibleRowAsync(Guid.NewGuid());
        waiting.Send(waitingRow.Address);
        waiting.Gate.OnAcquire = token => Task.Delay(Timeout.InfiniteTimeSpan, token);
        var expired = await waiting.AttemptAsync();
        check(expired?.Outcome == AdapterAdmission.DeferredNotSubmitted && waiting.Gate.Runs == 0 &&
            waiting.Events.Any(e => e["event"]?.GetValue<string>() == CodexQueueAdapter.WakeEvent &&
                e["runReason"]?.GetValue<string>() == "image_check_timeout"),
            "CODEX_WAKE_ACQUIRE_BUDGET: expiration of the adapter's own budget is reported as a timeout");
    }

    // Lane 1129-wake round 2: a label is a stable name the mutation harness matches exactly; the observed value goes to its own
    // DETAIL line, printed only when the check fails.
    private static void CheckDetail(Action<bool, string> check, bool ok, string label, Func<object?> detail)
    {
        if (!ok) Console.WriteLine("DETAIL " + label[..label.IndexOf(':')] + ": " + detail());
        check(ok, label);
    }

    // ---- lane 1129-wake: wake is on by default, every eligible chat is wakeable with no grant, and the owner's Stop waking is a
    // durable per-chat opt-out keyed by thread and Codex home ----
    private static async Task DefaultOnAsync(Action<bool, string> check)
    {
        // No grant: an eligible VS Code chat is woken exactly once.
        {
            var t = Guid.NewGuid();
            await using var f = Fixture.Create();
            var row = await f.EligibleRowAsync(t);
            f.Send(row.Address);
            var result = await f.AttemptAsync();
            var saved = f.Grants.View(f.Clock.GetUtcNow());
            CheckDetail(check, saved.Owner.Count == 0 && saved.Automatic.Count == 0 && row.Capabilities.HasFlag(SessionCapabilities.WakeIdle) &&
                result?.Reason == "codex_wake_queued" && f.Gate.Runs == 1,
                "CODEX_WAKE_NO_GRANT_NEEDED: an eligible VS Code chat with no grant of any kind is woken by one queue call", () => result?.Reason + ":" + f.Gate.Runs);
        }
        // Stopped: no WakeIdle, the pane's cause says stopped, a send defers with zero queue calls and stays readable; a stop pressed
        // after the pass and before the launch boundary also starts nothing. Witness first: the same chat unstopped is woken.
        {
            var t = Guid.NewGuid();
            await using var f = Fixture.Create();
            await f.EligibleRowAsync(t);
            f.Adapter.RevokeOwner(t, 0);
            var row = (await f.PassAsync()).Single(r => r.Address.SessionId == "codex:" + t.ToString("D"));
            var message = f.Send(row.Address);
            var result = await f.AttemptAsync();
            bool readable = f.Store.ReadPendingInbox(row.Address).Entries.Any(entry => entry.Receipt.Message.Id == message.Id);
            string note = f.Adapter.DiscoveryDiagnostics.FirstOrDefault(d => d.Code == "codex_wake_not_eligible")?.Description ?? "";
            var view = f.Adapter.View()!;
            CheckDetail(check, !row.Capabilities.HasFlag(SessionCapabilities.WakeIdle) && row.Capabilities.HasFlag(SessionCapabilities.Receive) &&
                f.Gate.Runs == 0 && (result is null || result.Outcome == AdapterAdmission.DeferredNotSubmitted) && readable &&
                note == "Not wakeable: stopped 1." && view.Rows.Single(r => r.ThreadId == t).Eligible == false &&
                view.Grants.Single(g => g.ThreadId == t).Kind == "stopped",
                "CODEX_WAKE_STOPPED_NOT_WOKEN: a stopped chat has no WakeIdle, is listed as stopped, starts nothing and keeps its mail readable", () => note);
            var u = Guid.NewGuid();
            var other = await f.EligibleRowAsync(u);
            f.Send(other.Address);
            f.Gate.OnAcquire = _ => { f.Adapter.RevokeOwner(u, 0); return Task.CompletedTask; };
            var late = await f.AttemptAsync();
            CheckDetail(check, f.Gate.Runs == 0 && late?.Reason == "codex_wake_unavailable",
                "CODEX_WAKE_STOP_AT_LAUNCH: a stop pressed after the pass and before the launch boundary starts nothing", () => late?.Reason);
        }
        // Durable: the stop survives engine-exit pruning (complete scan, nothing live), a worker restart, and a new engine for the same
        // thread; an MCP enrolment of the stopped chat records nothing and reports stopped.
        {
            var t = Guid.NewGuid();
            await using var f = Fixture.Create();
            var e = Engine(1700, 17000);
            f.Locks.Hold(t, e);
            await f.PassAsync();
            var stop = f.Adapter.RevokeOwner(t, 0);
            f.Grants.PruneExited([], new HashSet<uint>());
            var restarted = new CodexWakeGrantStore(f.ScratchRoot);
            var newEngine = Engine(1701, 17100);
            restarted.PruneExited([newEngine], new HashSet<uint>());
            await using var g = f.Reopen();
            g.Locks.Hold(t, newEngine);
            var row = (await g.PassAsync()).Single(r => r.Address.SessionId == "codex:" + t.ToString("D"));
            g.Evidence.Answer = _ => new(CodexEnrollmentRoute.DirectHttp, "ok");
            var call = g.Adapter.VerifyCall(new DefaultHttpContext(), g.Store.BrokerId, t, CancellationToken.None);
            string enrolled = g.Adapter.CompleteCall(call, true);
            CheckDetail(check, stop.Outcome == "saved" && f.Grants.IsStopped(t, HomeA) && restarted.IsStopped(t, HomeA) && !restarted.IsEligible(t, HomeA, newEngine, f.Clock.GetUtcNow()) &&
                !row.Capabilities.HasFlag(SessionCapabilities.WakeIdle) && enrolled == "stopped" && g.Grants.View(g.Clock.GetUtcNow()).Automatic.Count == 0,
                "CODEX_WAKE_STOP_SURVIVES_PRUNE_AND_RESTART: a stop outlives engine-exit pruning, a worker restart and a new engine, and enrolment records nothing", () => enrolled);
            // Wake this chat again: the stop and its tombstones go, saved for the next restart.
            var allowed = g.Adapter.AllowStopped(CodexQueueAdapter.GrantIdOf(t, HomeA));
            var again = (await g.PassAsync()).Single(r => r.Address.SessionId == "codex:" + t.ToString("D"));
            CheckDetail(check, allowed.Outcome == "saved" && allowed.Removed == 1 && again.Capabilities.HasFlag(SessionCapabilities.WakeIdle) &&
                !new CodexWakeGrantStore(f.ScratchRoot).IsStopped(t, HomeA) && g.Grants.View(g.Clock.GetUtcNow()).Tombstones.Count == 0,
                "CODEX_WAKE_ALLOW_AGAIN: Wake this chat again ends the stop and its tombstones, the row is wakeable, and a restart agrees", () => allowed.Outcome);
        }
        // An allow that cannot be saved is undone: the chat stays stopped (R2).
        {
            using var scratch = OwnedScratch.Create("codex-wake-allow-unsaved");
            var t = Guid.NewGuid();
            var store = new CodexWakeGrantStore(scratch.Root);
            store.Revoke(t, HomeA, DateTimeOffset.UtcNow);
            Directory.CreateDirectory(Path.Combine(scratch.Root, CodexWakeGrantStore.FileName + ".tmp"));
            var refused = store.Allow(t, HomeA);
            CheckDetail(check, refused.Outcome == "not_saved" && store.IsStopped(t, HomeA) && new CodexWakeGrantStore(scratch.Root).IsStopped(t, HomeA),
                "CODEX_WAKE_ALLOW_UNSAVED_UNDONE: a wake-again that cannot be saved leaves the chat stopped, in memory and after a restart", () => refused.Outcome);
        }
        // The bound: 256 stops are saved and round-trip; the 257th distinct stop is refused and changes nothing; stopping one already
        // stopped is still fine.
        {
            using var scratch = OwnedScratch.Create("codex-wake-stop-bound");
            var now = DateTimeOffset.Parse("2026-11-29T12:00:00Z");
            var store = new CodexWakeGrantStore(scratch.Root);
            var threads = Enumerable.Range(0, CodexWakeGrantStore.MaximumStopped).Select(_ => Guid.NewGuid()).ToArray();
            int saved = threads.Count(thread => store.Revoke(thread, HomeA, now).Outcome == "saved");
            var extra = Guid.NewGuid();
            var full = store.Revoke(extra, HomeA, now);
            var repeat = store.Revoke(threads[0], HomeA, now);
            var reopened = new CodexWakeGrantStore(scratch.Root);
            CheckDetail(check, saved == CodexWakeGrantStore.MaximumStopped && full.Outcome == "full" && !store.IsStopped(extra, HomeA) && store.Available &&
                repeat.Outcome == "saved" && reopened.Available && reopened.View(now).Stopped.Count == CodexWakeGrantStore.MaximumStopped &&
                threads.All(thread => reopened.IsStopped(thread, HomeA)),
                "CODEX_WAKE_STOP_BOUND: 256 stops round-trip a restart; the next new stop is refused as full and nothing is evicted", () => full.Outcome);
        }
        // 1.10.9 files: each tombstone (made only by the owner's Stop) becomes a durable stop; a file without tombstones has none.
        {
            using var scratch = OwnedScratch.Create("codex-wake-tombstone-migration");
            var t = Guid.NewGuid();
            var other = Guid.NewGuid();
            string home = HomeA.Replace(@"\", @"\\");
            File.WriteAllText(Path.Combine(scratch.Root, CodexWakeGrantStore.FileName),
                "{\"schema\":1,\"automatic\":[{\"thread\":\"" + other.ToString("D") + "\",\"home\":\"" + home + "\",\"pid\":5,\"created\":6,\"at\":\"2026-11-28T12:00:00+00:00\"}]," +
                "\"owner\":[],\"tombstones\":[{\"thread\":\"" + t.ToString("D") + "\",\"home\":\"" + home + "\",\"pid\":7,\"created\":8,\"at\":\"2026-11-28T12:00:00+00:00\"}]}");
            var migrated = new CodexWakeGrantStore(scratch.Root);
            check(migrated.Available && migrated.IsStopped(t, HomeA) && !migrated.IsStopped(other, HomeA) && migrated.IsEligible(other, HomeA, Engine(5, 6), DateTimeOffset.UtcNow),
                "CODEX_WAKE_TOMBSTONE_MIGRATES: a 1.10.9 file's revoked chat stays stopped and a chat it never stopped is wakeable");
        }
        await DraftTwoAsync(check);
    }

    // A 1.10.9 grants document with the given tombstones (thread, home, at) and nothing else, as its writer would save it.
    private static string LegacyFile(IEnumerable<(Guid Thread, string Home, DateTimeOffset At)> tombstones, uint pid = 7) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            schema = 1, automatic = Array.Empty<object>(), owner = Array.Empty<object>(),
            tombstones = tombstones.Select(t => new { thread = t.Thread, home = t.Home, pid, created = 8UL, at = t.At }).ToArray(),
        });

    // Lane 1129-wake, Codex review of draft 1 (findings 1, 5 and 6).
    private static async Task DraftTwoAsync(Action<bool, string> check)
    {
        var now = DateTimeOffset.Parse("2026-11-29T12:00:00Z");
        // Finding 1: a valid 1.10.9 file with 257 distinct pairs loads all of them, a new distinct stop is full, and the oldest pair
        // survives a complete prune and a restart.
        {
            using var scratch = OwnedScratch.Create("codex-wake-legacy-257");
            var pairs = Enumerable.Range(0, 257).Select(i => (Guid.NewGuid(), HomeA, now.AddMinutes(i))).ToArray();
            string file = Path.Combine(scratch.Root, CodexWakeGrantStore.FileName);
            File.WriteAllText(file, LegacyFile(pairs));
            var store = new CodexWakeGrantStore(scratch.Root);
            var full = store.Revoke(Guid.NewGuid(), HomeA, now);
            store.PruneExited([], new HashSet<uint>());
            var restarted = new CodexWakeGrantStore(scratch.Root);
            CheckDetail(check, store.Available && store.View(now).Stopped.Count == 257 && full.Outcome == "full" && restarted.Available &&
                restarted.View(now).Stopped.Count == 257 && restarted.IsStopped(pairs[0].Item1, HomeA) && pairs.All(pair => restarted.IsStopped(pair.Item1, HomeA)),
                "CODEX_WAKE_LEGACY_257_PAIRS: every distinct 1.10.9 pair loads, a new stop is full, and the oldest survives prune and restart", () => full.Outcome);
        }
        // Finding 1: a 1.10.9 file near the 1 MiB cap (long homes) migrates losslessly and its new form stays under the cap.
        {
            using var scratch = OwnedScratch.Create("codex-wake-legacy-bytes");
            string longHome = @"C:\" + new string('\u754C', 600);
            var pairs = Enumerable.Range(0, 270).Select(i => (Guid.NewGuid(), longHome, now)).ToArray();
            string file = Path.Combine(scratch.Root, CodexWakeGrantStore.FileName);
            File.WriteAllText(file, LegacyFile(pairs));
            long before = new FileInfo(file).Length;
            var store = new CodexWakeGrantStore(scratch.Root);
            long after = new FileInfo(file).Length;
            var restarted = new CodexWakeGrantStore(scratch.Root);
            CheckDetail(check, before > 700 * 1024 && before <= CodexWakeGrantStore.MaximumFileBytes && store.Available && !store.MigrationUnsaved &&
                after <= before && restarted.View(now).Stopped.Count == 270 && pairs.All(pair => restarted.IsStopped(pair.Item1, longHome)),
                "CODEX_WAKE_LEGACY_NEAR_BYTE_CAP: a 1.10.9 file near 1 MiB migrates every pair and its new form is no larger", () => before + "->" + after);
        }
        // Finding 1: a migration whose save fails wakes nothing, names its recovery, and keeps the 1.10.9 bytes for a retry.
        {
            using var scratch = OwnedScratch.Create("codex-wake-legacy-unsaved");
            var t = Guid.NewGuid();
            string file = Path.Combine(scratch.Root, CodexWakeGrantStore.FileName);
            File.WriteAllText(file, LegacyFile([(t, HomeA, now)]));
            byte[] legacy = File.ReadAllBytes(file);
            Directory.CreateDirectory(file + ".tmp");
            var store = new CodexWakeGrantStore(scratch.Root);
            var locks = new Locks();
            locks.Hold(Guid.NewGuid(), Engine(1800, 18000));
            await using var adapter = new CodexQueueAdapter(locks, new Gate(), store, null, queueWake: true);
            var rows = await adapter.DiscoverAsync(Guid.NewGuid(), CancellationToken.None);
            bool kept = File.ReadAllBytes(file).AsSpan().SequenceEqual(legacy);
            Directory.Delete(file + ".tmp");
            var retried = new CodexWakeGrantStore(scratch.Root);
            check(store.MigrationUnsaved && !store.Available && store.IsStopped(t, HomeA) && kept && rows.All(row => !row.Capabilities.HasFlag(SessionCapabilities.WakeIdle)) &&
                adapter.DiscoveryDiagnostics.Any(d => d.Code == "codex_wake_stops_unsaved" && d.Description.Contains("Make AgentBroker's data folder writable", StringComparison.Ordinal)) &&
                retried.Available && retried.IsStopped(t, HomeA),
                "CODEX_WAKE_MIGRATION_SAVE_FAILS: an unsaved migration wakes nothing, says how to recover, and the next start migrates the kept file");
        }
        // Finding 5: stop A cannot be saved, then an allow of B fails too: both stay stopped and A stays listed for its retry.
        {
            using var scratch = OwnedScratch.Create("codex-wake-allow-keeps-stops");
            Guid a = Guid.NewGuid(), b = Guid.NewGuid();
            var store = new CodexWakeGrantStore(scratch.Root);
            store.Revoke(b, HomeA, now);
            Directory.CreateDirectory(Path.Combine(scratch.Root, CodexWakeGrantStore.FileName + ".tmp"));
            var stopA = store.Revoke(a, HomeA, now);
            var allowB = store.Allow(b, HomeA);
            check(stopA.Outcome == "not_saved" && allowB.Outcome == "not_saved" && store.IsStopped(a, HomeA) && store.IsStopped(b, HomeA) &&
                store.View(now).UnsavedRevocations.Any(pair => pair.Thread == a) && !store.Available,
                "CODEX_WAKE_ALLOW_UNSAVED_KEEPS_EVERY_STOP: a failed allow keeps every stop, saved or not, and the unsaved one stays listed");
        }
        // Finding 6: the real 1.10.9 reader refuses a file holding stops, changes none of its bytes when it tries to write, and the
        // new store still reads every stop; an empty stop list is the compatible positive control.
        {
            using var scratch = OwnedScratch.Create("codex-wake-rollback");
            var t = Guid.NewGuid();
            string file = Path.Combine(scratch.Root, CodexWakeGrantStore.FileName);
            var empty = new CodexWakeGrantStore(scratch.Root);
            empty.RecordAutomatic(Guid.NewGuid(), HomeA, Engine(1900, 19000), now);
            bool controlReads = new AgentBroker.Worker.Tests.Legacy1109.CodexWakeGrantStore(scratch.Root).Available;
            empty.Revoke(t, HomeA, now);
            byte[] withStops = File.ReadAllBytes(file);
            var old = new AgentBroker.Worker.Tests.Legacy1109.CodexWakeGrantStore(scratch.Root);
            string oldWrite = old.RecordAutomatic(Guid.NewGuid(), HomeA, Engine(1901, 19100), now);
            var oldGrant = old.GrantOwner(Guid.NewGuid(), HomeA, now);
            old.Revoke(t, HomeA, now);
            old.PruneExited([], new HashSet<uint>());
            bool unchanged = File.ReadAllBytes(file).AsSpan().SequenceEqual(withStops);
            var back = new CodexWakeGrantStore(scratch.Root);
            check(controlReads && !old.Available && oldWrite == "unavailable" && oldGrant.Outcome == "unavailable" && unchanged &&
                back.Available && back.IsStopped(t, HomeA),
                "CODEX_WAKE_ROLLBACK_1109_READER: the 0dcb3995 reader accepts a file with no stops, refuses one with stops without writing, and 1.10.10 reads every stop after");
        }
        // Codex code review, finding 3: a present stop list with a tombstone outside it is a repaired or damaged file. It is refused
        // (no chat is woken, the recovery line shows); a tombstone with its stop, and the empty file, still load.
        {
            using var scratch = OwnedScratch.Create("codex-wake-contradictory");
            Guid stoppedThread = Guid.NewGuid(), orphanThread = Guid.NewGuid();
            string home = HomeA.Replace(@"\", @"\\");
            string Row(Guid thread, bool tombstone) => "{\"thread\":\"" + thread.ToString("D") + "\",\"home\":\"" + home + "\"," +
                (tombstone ? "\"pid\":7,\"created\":8," : "") + "\"at\":\"2026-11-29T12:00:00+00:00\"}";
            string Document(string tombstones, string stops) =>
                "{\"schema\":1,\"automatic\":[],\"owner\":[],\"tombstones\":[" + tombstones + "],\"stopped\":[" + stops + "]}";
            string file = Path.Combine(scratch.Root, CodexWakeGrantStore.FileName);
            File.WriteAllText(file, Document(Row(stoppedThread, true), Row(stoppedThread, false)));
            var consistent = new CodexWakeGrantStore(scratch.Root);
            File.WriteAllText(file, Document(Row(orphanThread, true), Row(stoppedThread, false)));
            var contradictory = new CodexWakeGrantStore(scratch.Root);
            var locks = new Locks();
            locks.Hold(orphanThread, Engine(2000, 20000));
            await using var adapter = new CodexQueueAdapter(locks, new Gate(), contradictory, null, queueWake: true);
            var rows = await adapter.DiscoverAsync(Guid.NewGuid(), CancellationToken.None);
            File.WriteAllText(file, "{\"schema\":1,\"automatic\":[],\"owner\":[],\"tombstones\":[]}");
            var empty = new CodexWakeGrantStore(scratch.Root);
            check(consistent.Available && consistent.IsStopped(stoppedThread, HomeA) && !contradictory.Available &&
                !contradictory.IsEligible(orphanThread, HomeA, Engine(2000, 20000), now) && rows.All(row => !row.Capabilities.HasFlag(SessionCapabilities.WakeIdle)) &&
                adapter.DiscoveryDiagnostics.Any(d => d.Code == "codex_wake_grants_unreadable" && d.Description.Contains("restore codex-wake-grants.json from a backup or repair it", StringComparison.Ordinal)) &&
                empty.Available,
                "CODEX_WAKE_CONTRADICTORY_FILE_REFUSED: a stop list with a tombstone outside it wakes nothing and names the recovery; a consistent file and the empty file load");
        }
    }

    // Round 2, R6: a home that stops being verified after the pass, or after the preflight and before gate 8, launches nothing.
    private static async Task HomeTurnsUnverifiedAsync(Action<bool, string> check)
    {
        var verdicts = new List<string>();
        foreach (string when in new[] { "before-gate-6", "before-gate-8" })
        {
            var t = Guid.NewGuid();
            await using var f = Fixture.Create();
            var row = await f.EligibleRowAsync(t);
            f.Send(row.Address);
            if (when == "before-gate-6") f.Locks.UnverifiedHomes = [0];
            else f.Gate.OnAcquire = _ => { f.Locks.UnverifiedHomes = [0]; return Task.CompletedTask; };
            var result = await f.AttemptAsync();
            verdicts.Add(when + ":" + result?.Reason + ":" + f.Gate.Runs);
        }
        check(verdicts.SequenceEqual(["before-gate-6:codex_wake_not_loaded:0", "before-gate-8:codex_wake_not_loaded:0"]),
            "CODEX_WAKE_HOME_UNVERIFIED_AT_LAUNCH: a home that stops being verified after the pass or after the preflight launches nothing (R6) " +
            string.Join(",", verdicts));
    }

    // Round 2, R7: a stop whose save failed stays listed and is retried by its id once storage is writable; after a restart the
    // grant stays gone, and the row disappears only after the successful save.
    private static async Task UnsavedRevocationRetryAsync(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        await using var f = Fixture.Create();
        var row = await f.EligibleRowAsync(t);
        string file = Path.Combine(f.ScratchRoot, CodexWakeGrantStore.FileName);
        var phantom = Guid.NewGuid();
        var phantomSaved = f.Adapter.RevokeOwner(phantom, 0);
        Directory.CreateDirectory(file + ".tmp");
        var id = CodexQueueAdapter.GrantIdOf(t, HomeA);
        var failed = f.Adapter.RevokeOwner(t, 0); // lane 1129-wake: the chat has no grant; the stop itself is what fails to save
        var listed = f.Adapter.View()!.Grants.Where(g => g.GrantId == id).Select(g => g.Kind).ToArray();
        var stillFailing = f.Adapter.RevokeGrant(id);
        bool listedAfterSecondFailure = f.Adapter.View()!.Grants.Any(g => g.GrantId == id && g.Kind == "revocation_not_saved");
        f.Adapter.RevokeOwner(phantom, 0);
        f.Adapter.RevokeOwner(phantom, 0);
        int retryRows = f.Adapter.View()!.Grants.Count(g => g.Kind == "revocation_not_saved");
        bool phantomListed = f.Adapter.View()!.Grants.Any(g => g.ThreadId == phantom && g.Kind == "revocation_not_saved");
        check(phantomSaved.Outcome == "saved" && retryRows == 1 && !phantomListed,
            "CODEX_WAKE_RETRY_ROWS_ONLY_FOR_REAL_STOPS: while saves fail, stopping a chat whose stop is already saved adds no retry row and a repeated stop keeps one " + retryRows);
        Directory.Delete(file + ".tmp");
        var retried = f.Adapter.RevokeGrant(id);
        bool goneFromList = !f.Adapter.View()!.Grants.Any(g => g.GrantId == id && g.Kind == "revocation_not_saved") &&
            f.Adapter.View()!.Grants.Any(g => g.GrantId == id && g.Kind == "stopped");
        bool notLiveAfterRestart = !new CodexWakeGrantStore(f.ScratchRoot).IsEligible(t, HomeA, Engine(400, 4000), f.Clock.GetUtcNow());
        check(failed.Outcome == "not_saved" && listed.SequenceEqual(["revocation_not_saved"]) && stillFailing.Outcome == "not_saved" &&
            listedAfterSecondFailure && retried.Outcome == "saved" && goneFromList && notLiveAfterRestart && row.Address.SessionId.Length > 0,
            "CODEX_WAKE_UNSAVED_REVOKE_RETRY: a stop that could not be saved stays listed, is retried by its id, and after the retry and a restart the grant stays gone (R7)");
    }

    // Round 2, R2 (writer and reader limits): what is saved is exactly what a restart reads. Long non-ASCII homes fill the
    // 1 MiB bound; the grants saved before it round-trip, and the one past it is refused at save time, never at restart.
    private static void SaveAdmitsWhatRestartReads(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("codex-wake-grant-limit");
        string longHome = @"C:\" + new string('\u754C', 697);
        var now = DateTimeOffset.Parse("2026-11-28T12:00:00Z");
        var store = new CodexWakeGrantStore(scratch.Root);
        var engine = Engine(1500, 15000);
        int saved = 0;
        string last = "";
        for (int index = 0; index < CodexWakeGrantStore.MaximumAutomatic; index++)
        {
            last = store.RecordAutomatic(Guid.NewGuid(), longHome, engine, now);
            if (last != "granted") break;
            saved++;
        }
        var reopened = new CodexWakeGrantStore(scratch.Root);
        check(last == "not_saved" && saved > 0 && reopened.Available && reopened.View(now).Automatic.Count == saved && store.View(now).Automatic.Count == saved,
            "CODEX_WAKE_SAVE_ADMITS_WHAT_RESTART_READS: grants up to the 1 MiB bound round-trip a restart and the next is refused at save time (R2) " + saved);
    }

    // Round 2, R5: a saved owner grant whose additional home was removed from settings can still be stopped by its own id; the
    // same thread's grant in another home stays.
    private static async Task OrphanGrantRevokeAsync(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        await using var f = Fixture.Create();
        f.Locks.Hold(t, Engine(1600, 16000));
        f.Grants.Revoke(t, HomeA, f.Clock.GetUtcNow());
        f.Grants.Revoke(t, HomeB, f.Clock.GetUtcNow());
        f.Locks.Homes.Remove(HomeB); // the additional home left the settings
        await f.PassAsync();
        var orphan = f.Adapter.View()!.Grants.Single(g => g.ThreadId == t && g.HomeIndex == -1);
        var byIndex = f.Adapter.AllowStopped(CodexQueueAdapter.GrantIdOf(t, @"C:\synthetic-codex\never-saved"));
        var byId = f.Adapter.AllowStopped(orphan.GrantId);
        var after = f.Grants.View(f.Clock.GetUtcNow()).Stopped;
        check(orphan.Kind == "stopped" && byIndex.Outcome == "unknown_grant" && byId == new CodexRevokeResult(1, "saved") &&
            after.Count == 1 && after[0].Thread == t && CodexQueueAdapter.HomeKey(after[0].Home) == CodexQueueAdapter.HomeKey(HomeA),
            "CODEX_WAKE_ORPHAN_STOP_ALLOWED: a stop whose home left the settings is ended by its own id; the same chat's stop in the other home stays (R5)");
    }

    // A15: image_check_busy is a plain deferral: no reuse is forgotten, no row loses wake, no cause is counted. And
    // worker_image_unverified from the evidence turns the pane's own line on.
    private static async Task BusyAndSelfImageAsync(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        var fresh = Guid.NewGuid();
        await using var f = Fixture.Create();
        var row = await f.EligibleRowAsync(t);
        f.Send(row.Address);
        f.Gate.Refuse = "image_check_busy";
        var attempt = await f.AttemptAsync();
        int acquiresBefore = f.Gate.Targets.Count;
        var again = (await f.PassAsync()).Single(r => r.Address == row.Address);
        bool reused = f.Gate.Targets.Count == acquiresBefore;
        f.Locks.Hold(fresh, Engine(1400, 14000));
        f.Grants.GrantOwner(fresh, HomeA, f.Clock.GetUtcNow());
        var busyNew = (await f.PassAsync()).Single(r => r.Address.SessionId == "codex:" + fresh.ToString("D"));
        check(attempt is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_preflight_busy" } && f.Gate.Runs == 0 && reused &&
            again.Capabilities.HasFlag(SessionCapabilities.WakeIdle) && !busyNew.Capabilities.HasFlag(SessionCapabilities.WakeIdle) &&
            !f.Adapter.DiscoveryDiagnostics.Any(d => d.Code == "codex_wake_not_eligible"),
            "CODEX_WAKE_BUSY_IS_NO_VERDICT: image_check_busy defers, forgets no reuse, keeps a row's wake and counts no cause (A15)");
        f.Evidence.Answer = _ => new(CodexEnrollmentRoute.None, "worker_image_unverified");
        f.Gate.Refuse = null;
        var call = f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, t, CancellationToken.None);
        check(!call.Verified && call.Result == "worker_image_unverified" && f.Adapter.View() is { WorkerImageUnverified: true },
            "CODEX_WAKE_WORKER_IMAGE_UNVERIFIED: the worker-image refusal reaches the pane's view (A15)");
    }

    // Round 2, R2 extra: the diagnostic names the real recovery for each unavailable state, never "grant again".
    private static async Task RecoveryTextAsync(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("codex-wake-recovery");
        string file = Path.Combine(scratch.Root, CodexWakeGrantStore.FileName);
        var e = Engine(1200, 12000);
        var t = Guid.NewGuid();
        File.WriteAllText(file, "{\"schema\":1,\"automatic\":[],\"owner\":[],\"tombstones\":[]}");
        var store = new CodexWakeGrantStore(scratch.Root);
        store.GrantOwner(t, HomeA, DateTimeOffset.UtcNow);
        Directory.CreateDirectory(file + ".tmp");
        store.Revoke(t, HomeA, DateTimeOffset.UtcNow);
        Directory.Delete(file + ".tmp");
        var locks = new Locks();
        locks.Hold(t, e);
        await using var unsaved = new CodexQueueAdapter(locks, new Gate(), store, null, queueWake: true);
        await unsaved.DiscoverAsync(Guid.NewGuid(), CancellationToken.None);
        File.WriteAllText(file, "{not json");
        await using var unreadable = new CodexQueueAdapter(locks, new Gate(), new CodexWakeGrantStore(scratch.Root), null, queueWake: true);
        await unreadable.DiscoverAsync(Guid.NewGuid(), CancellationToken.None);
        check(unsaved.DiscoveryDiagnostics.Any(d => d.Code == "codex_wake_grants_unsaved" && d.Description.Contains("choose the chat marked stop not saved and press Stop waking this chat again", StringComparison.Ordinal)) &&
            unreadable.DiscoveryDiagnostics.Any(d => d.Code == "codex_wake_grants_unreadable" && d.Description.Contains("restore codex-wake-grants.json from a backup or repair it", StringComparison.Ordinal)) &&
            !unsaved.DiscoveryDiagnostics.Concat(unreadable.DiscoveryDiagnostics).Any(d => d.Description.Contains("granted again", StringComparison.Ordinal)),
            "CODEX_WAKE_RECOVERY_TEXT: an unsaved revocation and an unreadable file each name their own recovery, never granting again (R2)");
    }

    // Round 2, R4: a preflight success for one home never stands in for another home on the same engine, in either discovery
    // order; a home whose canonical path could not be read is outside every grant and target.
    private static async Task HomeScopedPreflightAsync(Action<bool, string> check)
    {
        var inA = Guid.NewGuid();
        var inB = Guid.NewGuid();
        var e = Engine(1300, 13000);
        var verdicts = new List<string>();
        foreach (bool aFirst in new[] { true, false })
            await using (var f = Fixture.Create())
            {
                f.Gate.RefuseFor = target => target.CodexHome == HomeB ? "home_unverified" : null;
                if (aFirst) { f.Locks.Hold(inA, e, home: 0); f.Locks.Hold(inB, e, home: 1); }
                else { f.Locks.Hold(inB, e, home: 1); f.Locks.Hold(inA, e, home: 0); }
                f.Grants.GrantOwner(inA, HomeA, f.Clock.GetUtcNow());
                f.Grants.GrantOwner(inB, HomeB, f.Clock.GetUtcNow());
                var rows = await f.PassAsync();
                bool a = rows.Single(r => r.Address.SessionId == "codex:" + inA.ToString("D")).Capabilities.HasFlag(SessionCapabilities.WakeIdle);
                bool b = rows.Single(r => r.Address.SessionId == "codex:" + inB.ToString("D")).Capabilities.HasFlag(SessionCapabilities.WakeIdle);
                verdicts.Add((aFirst ? "A-first:" : "B-first:") + (a ? "A" : "-") + (b ? "B" : "-"));
            }
        check(verdicts.SequenceEqual(["A-first:A-", "B-first:A-"]),
            "CODEX_WAKE_PREFLIGHT_SCOPED_BY_HOME: a check that passed for home A never stands in for home B on the same engine, in either order (R4) " +
            string.Join(",", verdicts));
        await using (var f = Fixture.Create())
        {
            f.Locks.UnverifiedHomes = [1];
            f.Locks.Hold(inB, e, home: 1);
            f.Grants.GrantOwner(inB, HomeB, f.Clock.GetUtcNow());
            f.Evidence.Answer = _ => new(CodexEnrollmentRoute.StdioBridge, "ok");
            var row = (await f.PassAsync()).Single();
            var call = f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, inB, CancellationToken.None);
            check(!row.Capabilities.HasFlag(SessionCapabilities.WakeIdle) && !call.Verified &&
                call.Result == "home_unverified" && f.Evidence.Targets.Count == 0 &&
                f.Adapter.DiscoveryDiagnostics.Any(d => d.Description.Contains("home not verified 1", StringComparison.Ordinal)),
                "CODEX_WAKE_UNVERIFIED_HOME_OUTSIDE_GRANTS: a home whose canonical path could not be read wakes nothing and reaches no evidence check (R4)");
        }
    }

    // Round 2, F1: expired reservations of one-off threads are reclaimed across the map; live ones stay.
    private static void AccountingReclaimed(Action<bool, string> check)
    {
        var clock = new Clock();
        var adapter = new CodexQueueAdapter(new Locks(), new Gate(), new CodexWakeGrantStore(null), null, queueWake: true, clock: clock);
        Guid last = Guid.Empty;
        for (int index = 0; index < 1100; index++)
        {
            last = Guid.NewGuid();
            if (adapter.Reserve(last) is null) { clock.Advance(TimeSpan.FromHours(1)); adapter.Reserve(last); }
        }
        int size = adapter.AccountingThreads;
        var capped = new CodexQueueAdapter(new Locks(), new Gate(), new CodexWakeGrantStore(null), null, queueWake: true, clock: new Clock());
        for (int index = 0; index < CodexQueueAdapter.GlobalHourly; index++) capped.Reserve(Guid.NewGuid());
        int beforeCapped = capped.AccountingThreads;
        bool refused = capped.Reserve(Guid.NewGuid()) is null;
        check(refused && capped.AccountingThreads == beforeCapped,
            "CODEX_WAKE_CAPPED_RESERVE_LEAVES_NO_ENTRY: a reservation refused by the global cap leaves no per-thread entry behind (F1)");
        check(size <= 1025 && adapter.Reserve(last) is null,
            "CODEX_WAKE_ACCOUNTING_RECLAIMED: thousands of one-off threads leave the accounting map bounded while a live reservation still holds (F1) " + size);
    }

    // Round 2, Q-retire (D1) with R1: the production composition builds the queue adapter for codex-native and never the router
    // adapter, and a broken grants file does not stop it. Only constructed and disposed: no pass runs, so no real lock, engine
    // or profile is read.
    private static async Task RetiredRouterAsync(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("codex-router-retired");
        File.WriteAllText(Path.Combine(scratch.Root, CodexWakeGrantStore.FileName), "{\"schema\":1,\"automatic\":[null],\"owner\":[],\"tombstones\":[]}");
        var options = new WorkerOptions(scratch.Root, "Synthetic composition") { EnableClaudeNativeDiscovery = false, EnableCodexPeerMessages = true };
        IReadOnlyList<ILocalAgentAdapter> adapters = [];
        string failure = "";
        try { adapters = WorkerApplication.CreateNativeAdapters(options); }
        catch (Exception error) { failure = error.GetType().Name; }
        try
        {
            check(failure.Length == 0 && adapters.Count == 1 && adapters[0] is CodexQueueAdapter { Id: "codex-native" } queue &&
                !queue.QueueWake && !queue.Grants.Available && !adapters.OfType<CodexNativeAdapter>().Any(),
                "CODEX_WAKE_ROUTER_NOT_CONSTRUCTED: CreateNativeAdapters builds the queue adapter for codex-native, never the router adapter, even with the old switch on and a broken grants file" + (failure.Length == 0 ? "" : " " + failure));
        }
        finally { foreach (var adapter in adapters) await adapter.DisposeAsync(); }
    }

    // Round 2, item 5: through the real HTTP endpoint, the MCP call-tool filter and whoami, with fake evidence and a fake lock
    // source. Also the owner's route over the real control pipe. No real Codex, lock, engine or profile.
    private static async Task EndToEndAsync(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("codex-engine-queue-e2e");
        Guid brokerId;
        using (var seed = new BrokerStore(Path.Combine(scratch.Root, "store"))) brokerId = seed.BrokerId;
        string keyName = FixtureKeyAudit.Reserve(scratch.Root, brokerId);
        var t = Guid.NewGuid();
        var e = Engine(950, 9500);
        var locks = new Locks();
        locks.Hold(t, e);
        var evidence = new Evidence { Answer = _ => new(CodexEnrollmentRoute.StdioBridge, "ok") };
        var grants = new CodexWakeGrantStore(scratch.Root);
        var adapter = new CodexQueueAdapter(locks, new Gate(), grants, null, queueWake: true, evidence);
        try
        {
            var options = new WorkerOptions(scratch.Root, "Synthetic queue wake end to end", LoopbackPort: 0, EnableLan: false) { EnableBrokerDiscovery = false };
            await using var worker = await WorkerApplication.CreateAsync(options, [adapter]);
            await worker.StartAsync();
            var expected = new SessionAddress(worker.Runtime.Store.BrokerId, "codex:" + t.ToString("D"), CodexQueueAdapter.Incarnation(e, t, HomeA));
            await WorkerTestWait.UntilAsync(() => worker.Runtime.Store.Directory().Any(row => row.Address == expected),
                "CODEX_QUEUE_WAKE_WAIT_DIRECTORY: the expected synthetic recipient was not listed", seconds: 15, pollMilliseconds: 50);
            string endpoint = worker.Application.Urls.Single(url => url.StartsWith("http://127.0.0.1:", StringComparison.Ordinal));
            using var client = new HttpClient { BaseAddress = new Uri(endpoint + "/mcp"), Timeout = TimeSpan.FromSeconds(10) };
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
            await Rpc(client, "initialize", new { protocolVersion = "2025-11-25", capabilities = new { }, clientInfo = new { name = "synthetic-codex-queue", version = "1" } });
            object Meta(object arguments, bool withThread, string tool = "whoami") => withThread
                ? new { name = tool, arguments, _meta = new { threadId = t.ToString("D") } } : new { name = tool, arguments };

            async Task<CodexThreadEligibility> Report(Guid requested, bool withThread)
            {
                string raw = await Rpc(client, "tools/call", Meta(new { threadId = requested }, withThread, "inspect_codex_thread"));
                using var document = JsonDocument.Parse(raw);
                string payload = document.RootElement.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
                return JsonSerializer.Deserialize<CodexThreadEligibility>(payload, JsonSerializerOptions.Web)!;
            }
            var supported = await Report(t, true);
            check(supported is { CallerCheck: "ok", Discovery: "renewed", Listed: true, Receive: true, WakeIdle: true, WakeStatus: "available" } &&
                grants.View(DateTimeOffset.UtcNow).Automatic.Count == 0 &&
                !(File.Exists(Path.Combine(scratch.Root, "store", "broker-events.jsonl")) &&
                    File.ReadAllText(Path.Combine(scratch.Root, "store", "broker-events.jsonl")).Contains("\"codex_enrollment\"", StringComparison.Ordinal)),
                "CODEX_THREAD_REPORT_READ_ONLY: the exact verified chat reports its inbox and wake without enrollment, grants or notices");
            Guid absent = Guid.NewGuid();
            int beforeReport = evidence.Targets.Count;
            var unknown = await Report(absent, true);
            var noMetadata = await Report(t, false);
            check(unknown.ThreadId == absent && unknown is { CallerCheck: "different_thread_metadata", Discovery: "not_observed",
                    Listed: false, Receive: null, WakeIdle: null, WakeStatus: "unknown" } &&
                noMetadata is { CallerCheck: "no_thread_metadata", Receive: true } && evidence.Targets.Count == beforeReport,
                "CODEX_THREAD_REPORT_UNKNOWN: an unobserved thread and missing or mismatched call metadata grant no identity");
            string verified = await Rpc(client, "tools/call", Meta(new { }, withThread: true));
            check(verified.Contains(expected.Incarnation.ToString("D"), StringComparison.Ordinal) && !verified.Contains("\"isError\":true", StringComparison.Ordinal),
                "CODEX_WAKE_E2E_WHOAMI_VERIFIED: whoami over HTTP with _meta.threadId and ok evidence returns that chat's row");
            evidence.Answer = _ => new(CodexEnrollmentRoute.None, "stdin_origin_unverified");
            string refused = await Rpc(client, "tools/call", Meta(new { }, withThread: true));
            check(!refused.Contains(expected.Incarnation.ToString("D"), StringComparison.Ordinal) && refused.Contains("\"isError\":true", StringComparison.Ordinal),
                "CODEX_WAKE_E2E_WHOAMI_REFUSED: the same call with refused evidence gets no row");
            var refusedReport = await Report(t, true);
            check(refused.Contains("inspect_codex_thread", StringComparison.Ordinal) &&
                refusedReport is { CallerCheck: "stdin_origin_unverified", Receive: true, WakeIdle: true },
                "CODEX_THREAD_REPORT_REFUSAL: whoami preserves its refusal and points to the exact caller evidence independently of the directory row");
            evidence.Answer = _ => new(CodexEnrollmentRoute.StdioBridge, "ok");
            int checkedBefore = evidence.Targets.Count;
            string argumentOnly = await Rpc(client, "tools/call", Meta(new { threadId = t.ToString("D") }, withThread: false, tool: "list_sessions"));
            string whoamiArgumentOnly = await Rpc(client, "tools/call", Meta(new { }, withThread: false));
            check(evidence.Targets.Count == checkedBefore && !whoamiArgumentOnly.Contains(expected.Incarnation.ToString("D"), StringComparison.Ordinal),
                "CODEX_WAKE_E2E_ARGUMENT_THREAD_IGNORED: a thread only in the arguments, or no thread at all, identifies nothing");
            await Rpc(client, "tools/call", Meta(new { }, withThread: true, tool: "list_sessions"));
            check(grants.View(DateTimeOffset.UtcNow) is { Owner.Count: 0, Automatic.Count: 1 },
                "CODEX_WAKE_OWNER_GRANT_MCP_NEVER: MCP calls create only the automatic grant, never an owner grant (end to end)");

            var oldName = await Control(options, new ControlRequest("codex-wake-revoke", t, HomeIndex: 0));
            var revoked = await Control(options, new ControlRequest(CodexWakeControl.Stop, t, HomeIndex: 0));
            await Rpc(client, "tools/call", Meta(new { }, withThread: true, tool: "list_sessions"));
            var stopListed = revoked.Snapshot?.CodexWake?.Grants.SingleOrDefault(g => g.ThreadId == t);
            // Lane 1129-wake round 5: the stop is confirmed by its own code, and the 1.10.9 name is no longer an operation.
            check(revoked.Success && revoked.Code == CodexWakeControl.Stopped && stopListed is { Kind: "stopped", HomeIndex: 0 } &&
                grants.IsTombstoned(t, HomeA, e) && grants.IsStopped(t, HomeA) && grants.View(DateTimeOffset.UtcNow).Automatic.Count == 0 &&
                !oldName.Success && oldName.Code == "unknown_control_operation",
                "CODEX_WAKE_OWNER_REVOKE_CONTROL: stopping over the control pipe lists the stop, removes the grant, and the next MCP call does not re-create one");
            // Lane 1129-wake: Wake this chat again over the control pipe ends the stop, by thread and home or by the stop's id.
            var allowed = await Control(options, new ControlRequest("codex-wake-allow", CodexQueueAdapter.GrantIdOf(t, HomeA)));
            var unknownStop = await Control(options, new ControlRequest("codex-wake-allow", Guid.NewGuid()));
            CheckDetail(check, allowed.Success && allowed.Code == CodexWakeControl.Allowed && allowed.Snapshot?.CodexWake?.Grants.Any(g => g.ThreadId == t) == false && !grants.IsStopped(t, HomeA) &&
                !grants.IsTombstoned(t, HomeA, e) && new CodexWakeGrantStore(scratch.Root).IsEligible(t, HomeA, e, DateTimeOffset.UtcNow) &&
                !unknownStop.Success && unknownStop.Code == "codex_wake_unknown_grant",
                "CODEX_WAKE_ALLOW_CONTROL: the control pipe wakes a stopped chat again, saved for a restart, and an unknown stop id is refused", () => unknownStop.Code);
            var byIndex = await Control(options, new ControlRequest("codex-wake-allow", t, HomeIndex: 0));
            CheckDetail(check, !byIndex.Success && byIndex.Code == "unknown_control_operation",
                "CODEX_WAKE_ALLOW_BY_ID_ONLY: wake again by thread and home index is refused, so a stale list never allows another pair", () => byIndex.Code);
            _ = argumentOnly;
        }
        finally
        {
            if (System.Security.Cryptography.CngKey.Exists(keyName, System.Security.Cryptography.CngProvider.MicrosoftSoftwareKeyStorageProvider,
                System.Security.Cryptography.CngKeyOpenOptions.Silent))
            {
                using var key = System.Security.Cryptography.CngKey.Open(keyName, System.Security.Cryptography.CngProvider.MicrosoftSoftwareKeyStorageProvider,
                    System.Security.Cryptography.CngKeyOpenOptions.Silent);
                key.Delete();
            }
        }
    }

    private static async Task<string> Rpc(HttpClient client, string method, object parameters)
    {
        using var response = await client.PostAsJsonAsync("", new { jsonrpc = "2.0", id = Guid.NewGuid().ToString("N"), method, @params = parameters });
        response.EnsureSuccessStatusCode();
        string body = await response.Content.ReadAsStringAsync();
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            body = string.Join("\n", body.Split('\n').Where(line => line.StartsWith("data: ", StringComparison.Ordinal)).Select(line => line[6..]));
        using var document = JsonDocument.Parse(body);
        AdvisoryKindChecks.ObserveResponse(document.RootElement);
        return document.RootElement.GetRawText();
    }

    private static async Task<ControlResponse> Control(WorkerOptions options, ControlRequest request)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = ControlPipeSecurity.CreateClient(options.ControlPipeName);
        await pipe.ConnectAsync(deadline.Token);
        ControlPipeSecurity.ValidateConnectedServer(pipe, Environment.ProcessId);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(request, ControlProtocol.Json);
        await pipe.WriteAsync(json, deadline.Token);
        await pipe.WriteAsync("\n"u8.ToArray(), deadline.Token);
        await pipe.FlushAsync(deadline.Token);
        using var frame = new MemoryStream();
        var one = new byte[1];
        while (await pipe.ReadAsync(one, deadline.Token) == 1 && one[0] != (byte)'\n')
        {
            if (frame.Length >= ControlProtocol.MaximumFrameBytes) throw new InvalidDataException();
            frame.WriteByte(one[0]);
        }
        return JsonSerializer.Deserialize<ControlResponse>(frame.ToArray(), ControlProtocol.Json) ?? throw new InvalidDataException();
    }

    // ---- pure rules ----

    private static void Pure(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        var other = Guid.NewGuid();
        string id = Guid.NewGuid().ToString("D");
        check(CodexQueueAdapter.Classify(Exited(0, $"Queued message {id} for thread {t:D}.\n"), t) is { Outcome: AdapterAdmission.Submitted, Reason: "codex_wake_queued" } &&
            CodexQueueAdapter.Classify(Exited(0, $"Queued message {id} for thread {t:D}."), t).Outcome == AdapterAdmission.Submitted,
            "CODEX_WAKE_OUTPUT_PARSE: the exact success line for this thread is Submitted codex_wake_queued");
        check(new[]
            {
                Exited(0, $"Queued message {id} for thread {other:D}.\n"),
                Exited(0, $"Queued message {id} for thread {t:D}.\nQueued message {id} for thread {t:D}.\n"),
                Exited(0, new string('x', 8192)),
                Exited(0, $"Queued message {id} for thread {t:D}.\n") with { OutputTruncated = true },
                Exited(0, $"Queued message {id.ToUpperInvariant()} for thread {t:D}.\n"),
                Exited(0, ""),
            }.All(run => CodexQueueAdapter.Classify(run, t) is { Outcome: AdapterAdmission.Uncertain, Reason: "codex_wake_unconfirmed" }),
            "CODEX_WAKE_OUTPUT_PARSE: exit 0 with another thread's line, two lines, 8 KiB, truncation or no line is Uncertain codex_wake_unconfirmed");
        check(CodexQueueAdapter.Classify(Exited(3, ""), t) is { Outcome: AdapterAdmission.Uncertain, Reason: "codex_wake_exit_nonzero" } &&
            CodexQueueAdapter.Classify(new(CodexQueueRunState.TimedOut, null, "", false, "timeout"), t) is { Outcome: AdapterAdmission.Uncertain, Reason: "codex_wake_timeout" } &&
            CodexQueueAdapter.Classify(new(CodexQueueRunState.Indeterminate, null, "", false, "x"), t) is { Outcome: AdapterAdmission.Uncertain, Reason: "codex_wake_indeterminate" } &&
            CodexQueueAdapter.Classify(new(CodexQueueRunState.Exited, null, "", false, "x"), t) is { Outcome: AdapterAdmission.Uncertain, Reason: "codex_wake_indeterminate" },
            "CODEX_WAKE_NO_RETRY_NONZERO: every post-start ambiguity is Uncertain (non-zero, timeout, indeterminate)");
        check(CodexQueueAdapter.Classify(new(CodexQueueRunState.NotStarted, null, "", false, "child_image_mismatch"), t) is
            { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_not_started" },
            "CODEX_WAKE_NOT_STARTED_DEFERS: positive pre-start evidence defers and the mail stays pullable");
        var meta = new JsonObject { ["threadId"] = t.ToString("D") };
        check(CodexQueueAdapter.MetadataThread(meta) == t &&
            CodexQueueAdapter.MetadataThread(new JsonObject { ["threadId"] = t.ToString("D").ToUpperInvariant() }) is null &&
            CodexQueueAdapter.MetadataThread(new JsonObject { ["threadId"] = t.ToString("B") }) is null &&
            CodexQueueAdapter.MetadataThread(new JsonObject { ["threadId"] = Guid.Empty.ToString("D") }) is null &&
            CodexQueueAdapter.MetadataThread(new JsonObject { ["threadid"] = t.ToString("D") }) is null &&
            CodexQueueAdapter.MetadataThread(new JsonObject { ["threadId"] = 5 }) is null && CodexQueueAdapter.MetadataThread(null) is null,
            "CODEX_WAKE_META_THREAD_CANONICAL: only a canonical lowercase non-empty threadId in _meta is read");
        var (names, cut) = CodexLockNames.Parse([t.ToString("D") + ".lock", t.ToString("D").ToUpperInvariant() + ".lock", "{" + other + "}.lock",
            other.ToString("D"), Guid.Empty.ToString("D") + ".lock", t.ToString("D") + ".lock", other.ToString("D") + ".LOCK"], 256);
        check(names.SequenceEqual([t]) && cut == 0, "CODEX_WAKE_LOCK_NAMES_CANONICAL: only <lowercase D GUID>.lock names a thread");
        var e = Engine(100, 5000);
        var a = CodexQueueAdapter.Incarnation(e, t, HomeA);
        check(a == CodexQueueAdapter.Incarnation(Engine(100, 5000), t, HomeA.ToUpperInvariant()) &&
            a != CodexQueueAdapter.Incarnation(Engine(100, 5001), t, HomeA) && a != CodexQueueAdapter.Incarnation(e, t, HomeB) &&
            a != CodexQueueAdapter.Incarnation(e, other, HomeA),
            "CODEX_WAKE_INCARNATION: the hash takes engine PID, creation time, thread and the case-insensitive home (A5)");
        check(CodexQueueAdapter.ExtensionVersion(EngineImage) == "26.1.2-win32-x64" && CodexQueueAdapter.ExtensionVersion(@"C:\npm\codex.exe") is null,
            "CODEX_WAKE_EXTENSION_VERSION: the event's version comes from the extension folder only");
    }

    // ---- discovery ----

    private static async Task DiscoveryAsync(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        var desktop = Guid.NewGuid();
        await using (var neverResolved = Fixture.Create())
        {
            neverResolved.Locks.Hold(t, Engine(203, 9100));
            neverResolved.Locks.SkipHolding = _ => true;
            var rows = await neverResolved.PassAsync();
            check(rows.Count == 0 && neverResolved.Adapter.DiscoveryDiagnostics.Any(d => d.Code == "codex_lock_query_unreached" &&
                d.Description == "1 Codex chat was not checked this pass. A previously resolved chat keeps its row on the first consecutive miss."),
                "CODEX_QUEUE_LEASE_DESCRIPTION: a first sighting with no lock result does not claim the chat has a retained row");
        }
        await using (var f = Fixture.Create())
        {
            var e = Engine(200, 9000);
            f.Locks.Hold(t, e);
            f.Locks.Hold(desktop, Engine(201, 9001, CodexEngineHost.Desktop));
            var first = await f.PassAsync();
            var second = await f.PassAsync();
            var row = first.Single(s => s.Address.SessionId == "codex:" + t.ToString("D"));
            check(row.Address.Incarnation == CodexQueueAdapter.Incarnation(e, t, HomeA) &&
                second.Single(s => s.Address.SessionId == row.Address.SessionId).Address == row.Address &&
                row.Adapter == "codex-native" && row.Label == "Codex (VS Code) " + t.ToString("N")[..8] && row.Activity == SessionActivity.Unknown,
                "CODEX_WAKE_INCARNATION: the same engine gives the same codex: address across passes " + row.Address.Incarnation);
            check(row.Capabilities == (SessionCapabilities.Receive | SessionCapabilities.Reply | SessionCapabilities.WakeIdle | SessionCapabilities.NativeIdleGuard),
                "CODEX_WAKE_ELIGIBLE_ROW: a VS Code chat with no grant and the switch on lists Receive, Reply, WakeIdle and NativeIdleGuard (lane 1129-wake)");
            var desk = first.Single(s => s.Address.SessionId == "codex:" + desktop.ToString("D"));
            check(desk.Capabilities == (SessionCapabilities.Receive | SessionCapabilities.Reply) && desk.Label.StartsWith("Codex (desktop) ", StringComparison.Ordinal),
                "CODEX_WAKE_DESKTOP_GATED: a desktop_engine holder lists Receive and Reply only");
            var unsupported = await f.Adapter.DescribeThreadAsync(desktop, desk, null, "not_checked", default);
            check(unsupported is { Listed: true, Receive: true, WakeIdle: false, WakeStatus: "unsupported", WakeReason: "desktop_gated" },
                "CODEX_THREAD_REPORT_DESKTOP: a gated Desktop chat can receive mail and its wake is reported as unsupported");
            f.Locks.Hold(t, Engine(200, 9100));
            var restarted = (await f.PassAsync()).Single(s => s.Address.SessionId == row.Address.SessionId);
            check(restarted.Address.Incarnation != row.Address.Incarnation, "CODEX_WAKE_INCARNATION: an engine restart gives a new incarnation");
            f.Grants.Revoke(desktop, HomeA, f.Clock.GetUtcNow());
            f.Adapter.QueueWake = false;
            var off = (await f.PassAsync()).Single(s => s.Address.SessionId == row.Address.SessionId);
            var disabled = await f.Adapter.DescribeThreadAsync(t, off, null, "not_checked", default);
            check(disabled is { Listed: true, Receive: true, WakeIdle: false, WakeStatus: "disabled", WakeReason: "switch_off" },
                "CODEX_THREAD_REPORT_DISABLED: a disabled wake switch leaves the exact chat listed and able to receive");
            check(off.Capabilities == (SessionCapabilities.Receive | SessionCapabilities.Reply) && f.Grants.View(f.Clock.GetUtcNow()).Stopped.Count == 1,
                "CODEX_WAKE_SWITCH_OFF_ROW: with the switch off the row keeps Receive and Reply, loses WakeIdle, and no stop is deleted");
        }
        // Review finding 5 and A5: the same UUID in two homes. Lane 1129-wake: a stop of (T, homeB) never stops T in homeA, and
        // the two homes are two addresses.
        await using (var f = Fixture.Create())
        {
            var e = Engine(300, 7000);
            f.Grants.Revoke(t, HomeB, f.Clock.GetUtcNow());
            f.Locks.Hold(t, e, home: 0);
            var inA = (await f.PassAsync()).Single();
            f.Locks.Hold(t, e, home: 1);
            var inB = (await f.PassAsync()).Single();
            check(inA.Capabilities.HasFlag(SessionCapabilities.WakeIdle) && !inB.Capabilities.HasFlag(SessionCapabilities.WakeIdle),
                "CODEX_WAKE_STOP_SCOPE_TWO_HOMES: a stop of (T, homeB) stops T only while its holder is in homeB, never in homeA");
            check(inA.Address != inB.Address, "CODEX_WAKE_HOME_IN_ADDRESS: the same thread and engine in another home is another address (A5)");
            // Old homeA mail is never claimed for homeB: its row is gone, so it waits; nothing launches.
            f.Locks.Hold(t, e, home: 0);
            await f.PassAsync();
            f.Send(inA.Address);
            f.Locks.Hold(t, e, home: 1);
            f.Grants.Allow(t, HomeB);
            await f.PassAsync();
            var attempt = await f.AttemptAsync();
            check(f.Gate.Runs == 0 && (attempt is null || attempt.Outcome == AdapterAdmission.DeferredNotSubmitted),
                "CODEX_WAKE_HOME_IN_ADDRESS: mail to the homeA row never launches for the homeB holder");
        }
    }

    // ---- outcomes through a real store ----

    private static async Task DeliveryOutcomesAsync(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        await using (var f = Fixture.Create())
        {
            var row = await f.EligibleRowAsync(t);
            f.Gate.Result = target => Exited(0, $"Queued message {Guid.NewGuid():D} for thread {target.ThreadId:D}.\n");
            var message = f.Send(row.Address);
            var first = await f.AttemptAsync();
            for (int pass = 0; pass < 5; pass++) { await f.PassAsync(); await f.AttemptAsync(); }
            check(first is { Outcome: AdapterAdmission.Submitted, Reason: "codex_wake_queued" } && f.Gate.Runs == 1 &&
                f.Store.FindReceipt(message.Id) is { Status: MessageStatus.Submitted, Reason: "codex_wake_queued" },
                "CODEX_WAKE_ONE_CALL_PER_MESSAGE: one launch for a message over many delivery passes, Submitted codex_wake_queued runs=" + f.Gate.Runs);
            check(f.Gate.Targets.Last() is { } target && target.ThreadId == t && target.CodexHome == HomeA && target.ImagePath == EngineImage &&
                CodexQueueAdapter.SameEngine(target.Engine, Engine(400, 4000)),
                "CODEX_WAKE_TARGET_FROM_FRESH_LOCK: the target carries the thread, the lock's home, the holder and its image");
            check(f.Gate.LeasesDisposed == f.Gate.LeasesIssued && f.Gate.LeasesIssued >= 2,
                "CODEX_WAKE_LEASE_NOT_CACHED: every lease is disposed, discovery's at once and the launch's after the run");
            var pending = f.Store.ReadPendingInbox(row.Address);
            check(pending.Entries.Any(entry => entry.Receipt.Message.Id == message.Id),
                "CODEX_WAKE_SUBMITTED_STAYS_READABLE: a Submitted wake's message is still in the row's pending inbox");
            var events = f.Events.Where(e => e["event"]?.GetValue<string>() == CodexQueueAdapter.WakeEvent).ToArray();
            check(events.Length == 1 && events[0].Select(p => p.Key).SequenceEqual(["event", "recipient", "messageId", "reason", "state",
                    "runReason", "exitCode", "successLine", "elapsedMs", "host", "extensionVersion"]) &&
                events[0]["successLine"]!.GetValue<bool>() && events[0]["state"]!.GetValue<string>() == "Exited",
                "CODEX_WAKE_LOG_NO_CONTENT: codex_wake has exactly its keys, one per launch, success as a boolean");
        }
        await using (var f = Fixture.Create())
        {
            var row = await f.EligibleRowAsync(t);
            f.Gate.Result = _ => new(CodexQueueRunState.Exited, 3, "STDOUT-MARKER-" + "SYNTH", false, "exited");
            var message = f.Send(row.Address, "BODY-MARKER-SYNTH");
            var result = await f.AttemptAsync();
            for (int pass = 0; pass < 3; pass++) { await f.PassAsync(); await f.AttemptAsync(); }
            check(result is { Outcome: AdapterAdmission.Uncertain, Reason: "codex_wake_exit_nonzero" } && f.Gate.Runs == 1 &&
                f.Store.FindReceipt(message.Id) is { Status: MessageStatus.Uncertain } &&
                f.Store.ReadPendingInbox(row.Address).Entries.Any(entry => entry.Receipt.Message.Id == message.Id),
                "CODEX_WAKE_NO_RETRY_NONZERO: exit 3 settles Uncertain codex_wake_exit_nonzero after one launch, the mail stays readable");
            check(f.EventText.Count > 0 && !f.EventText.Any(line => line.Contains("STDOUT-MARKER", StringComparison.Ordinal) ||
                line.Contains("BODY-MARKER", StringComparison.Ordinal) || line.Contains("AgentBroker queued", StringComparison.Ordinal)),
                "CODEX_WAKE_LOG_NO_CONTENT: no standard output, message text or notice reaches the events");
        }
        await using (var f = Fixture.Create())
        {
            var row = await f.EligibleRowAsync(t);
            f.Gate.Result = _ => new(CodexQueueRunState.NotStarted, null, "", false, "child_image_mismatch");
            var message = f.Send(row.Address);
            var result = await f.AttemptAsync();
            check(result is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_not_started" } &&
                f.Store.FindReceipt(message.Id) is { Status: MessageStatus.Accepted } &&
                f.Store.ReadPendingInbox(row.Address).Entries.Any(entry => entry.Receipt.Message.Id == message.Id),
                "CODEX_WAKE_NOT_STARTED_DEFERS: NotStarted defers, the message stays Accepted and readable");
        }
    }

    // ---- gates 1-8 ----

    private static async Task GatesAsync(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        // Gate 6: the holder replaced between the pass and the attempt.
        await using (var f = Fixture.Create())
        {
            var row = await f.EligibleRowAsync(t);
            f.Send(row.Address);
            f.Locks.Hold(t, Engine(401, 4000));
            var result = await f.AttemptAsync();
            check(result is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_not_loaded" } && f.Gate.Runs == 0,
                "CODEX_WAKE_HOLDER_RECHECK: a holder replaced between pass and attempt starts nothing, codex_wake_not_loaded");
        }
        // Gate 3: a reader is waiting on the row.
        await using (var f = Fixture.Create())
        {
            var row = await f.EligibleRowAsync(t);
            var message = f.Send(row.Address);
            f.Store.EnterListening(row.Address);
            var result = await f.AttemptAsync();
            check(result is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_reader_waiting" } && f.Gate.Runs == 0 &&
                f.Store.AcceptedIncoming(row.Address, 8).Any(r => r.Message.Id == message.Id),
                "CODEX_WAKE_READER_WAITING: an active incoming wait starts nothing and the waiter still gets the message");
        }
        // Gate 1 and A6/D5: the switch off at the attempt.
        await using (var f = Fixture.Create())
        {
            var row = await f.EligibleRowAsync(t);
            var message = f.Send(row.Address);
            var claim = f.Store.BeginDeliveryClaim()!;
            f.Adapter.QueueWake = false;
            var result = await f.Adapter.SubmitClaimAsync(claim, null, CancellationToken.None);
            f.Settle(claim, result);
            check(result is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_unavailable" } && f.Gate.Runs == 0 &&
                f.Store.FindReceipt(message.Id) is { Status: MessageStatus.Accepted },
                "CODEX_WAKE_SWITCH_OFF_AFTER_CLAIM: switch off after the claim defers with zero starts and the message stays Accepted");
        }
        // Gate 8: the switch turned off, or the grant revoked, DURING verification (inside AcquireAsync).
        foreach (string change in new[] { "switch", "revoke" })
            await using (var f = Fixture.Create())
            {
                var row = await f.EligibleRowAsync(t);
                var message = f.Send(row.Address);
                f.Gate.OnAcquire = _ =>
                {
                    if (change == "switch") f.Adapter.QueueWake = false;
                    else f.Adapter.RevokeOwner(t, 0);
                    return Task.CompletedTask;
                };
                var result = await f.AttemptAsync();
                f.Gate.OnAcquire = null;
                var rows = await f.PassAsync();
                check(result is { Outcome: AdapterAdmission.DeferredNotSubmitted } && f.Gate.Runs == 0 &&
                    f.Store.FindReceipt(message.Id) is { Status: MessageStatus.Accepted } &&
                    f.Store.ReadPendingInbox(row.Address).Entries.Any(entry => entry.Receipt.Message.Id == message.Id) &&
                    rows.Single().Capabilities.HasFlag(SessionCapabilities.Receive) && !rows.Single().Capabilities.HasFlag(SessionCapabilities.WakeIdle),
                    "CODEX_WAKE_SWITCH_OFF_AFTER_CLAIM: " + change + " during verification starts nothing, the mail stays pullable and the row keeps Receive");
            }
        // Gate 7: an image refusal defers and forgets the discovery reuse.
        await using (var f = Fixture.Create())
        {
            var row = await f.EligibleRowAsync(t);
            f.Send(row.Address);
            f.Gate.Refuse = "image_mismatch_or_gone";
            var result = await f.AttemptAsync();
            var rows = await f.PassAsync();
            check(result is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_image_refused" } && f.Gate.Runs == 0 &&
                !rows.Single().Capabilities.HasFlag(SessionCapabilities.WakeIdle) && f.Adapter.EngineImageUnmatched,
                "CODEX_WAKE_REFUSES_UNSIGNED: an image refusal starts nothing and the next pass drops WakeIdle");
            f.Gate.Refuse = null;
            await f.PassAsync();
            check(!f.Adapter.EngineImageUnmatched, "CODEX_WAKE_UPDATE_REFUSAL_LINE: fresh image success for the engine clears its line at once (A9)");
        }
        // A13: lane V refuses every image while the worker runs elevated; a deferral like any refused image, counted by its own cause.
        foreach (string elevation in CodexQueueAdapter.WorkerElevationReasons)
            await using (var f = Fixture.Create())
            {
                var row = await f.EligibleRowAsync(t);
                var message = f.Send(row.Address);
                f.Gate.Refuse = elevation;
                var result = await f.AttemptAsync();
                await f.PassAsync();
                check(result is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_image_refused" } && f.Gate.Runs == 0 &&
                    f.Store.FindReceipt(message.Id) is { Status: MessageStatus.Accepted } &&
                    f.Store.ReadPendingInbox(row.Address).Entries.Any(entry => entry.Receipt.Message.Id == message.Id) &&
                    f.Adapter.WorkerElevationRefused && f.Adapter.View()?.Elevation == elevation &&
                    f.Adapter.DiscoveryDiagnostics.Any(d => d.Code == "codex_wake_not_eligible" &&
                        d.Description.Contains(CodexQueueAdapter.CauseText(elevation) + " 1", StringComparison.Ordinal)),
                    "CODEX_WAKE_WORKER_ELEVATED_DEFERS: an elevated worker launches nothing, the mail stays pullable and the cause is counted (A13) " + elevation);
            }
    }

    // ---- A7: one serialization boundary with acknowledgement and revocation ----

    private static async Task BoundaryAsync(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        // Acknowledged immediately before admission (inside the last pre-boundary step): zero starts.
        await using (var f = Fixture.Create())
        {
            var row = await f.EligibleRowAsync(t);
            var message = f.Send(row.Address);
            f.Gate.OnAcquire = _ =>
            {
                f.Store.RecordRecipientReceipt(message.Id, row.Address, f.Store.BrokerId, MessageStatus.Delivered);
                return Task.CompletedTask;
            };
            var claim = f.Store.BeginDeliveryClaim()!;
            var result = await f.Adapter.SubmitClaimAsync(claim, null, CancellationToken.None);
            check(result is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_claim_lost" } && f.Gate.Runs == 0,
                "CODEX_WAKE_CLAIM_LOST_AT_BOUNDARY: an acknowledgement during verification starts nothing");
        }
        // After the launch: acknowledgement and revocation proceed during the child's wait without blocking on it.
        await using (var f = Fixture.Create())
        {
            var row = await f.EligibleRowAsync(t);
            var message = f.Send(row.Address);
            var child = new TaskCompletionSource<CodexQueueRun>(TaskCreationOptions.RunContinuationsAsynchronously);
            f.Gate.Pending = child.Task;
            var claim = f.Store.BeginDeliveryClaim()!;
            var attempt = f.Adapter.SubmitClaimAsync(claim, null, CancellationToken.None);
            var acknowledge = Task.Run(() => f.Store.RecordRecipientReceipt(message.Id, row.Address, f.Store.BrokerId, MessageStatus.Delivered));
            var revoke = Task.Run(() => f.Adapter.RevokeOwner(t, 0));
            bool proceeded = await Task.WhenAll(acknowledge, revoke).WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(task => task.IsCompletedSuccessfully);
            bool stillRunning = !attempt.IsCompleted;
            child.SetResult(Exited(0, $"Queued message {Guid.NewGuid():D} for thread {t:D}.\n"));
            var result = await attempt.WaitAsync(TimeSpan.FromSeconds(5));
            check(proceeded && stillRunning && f.Gate.Runs == 1 && result.Outcome == AdapterAdmission.Submitted,
                "CODEX_WAKE_ADMISSION_BOUNDARY: acknowledgement and revocation after the launch proceed during the child wait");
        }
    }

    // ---- 2.3 limits ----

    private static async Task LimitsAsync(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        await using (var f = Fixture.Create())
        {
            var row = await f.EligibleRowAsync(t);
            f.Gate.Result = target => Exited(0, $"Queued message {Guid.NewGuid():D} for thread {target.ThreadId:D}.\n");
            var m1 = f.Send(row.Address);
            await f.AttemptAsync();
            f.Clock.Advance(TimeSpan.FromSeconds(90));
            await f.PassAsync();
            var m2 = f.Send(row.Address);
            var held = await f.AttemptAsync();
            check(held is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_outstanding" } && f.Gate.Runs == 1,
                "CODEX_WAKE_OUTSTANDING_COALESCES: a second message within 10 minutes of an unacknowledged wake is deferred");
            f.Store.RecordRecipientReceipt(m1.Id, row.Address, f.Store.BrokerId, MessageStatus.Delivered);
            var next = await f.AttemptAsync();
            check(next is { Outcome: AdapterAdmission.Submitted } && f.Gate.Runs == 2 && f.Store.FindReceipt(m2.Id)?.Status == MessageStatus.Submitted,
                "CODEX_WAKE_HEARTBEAT_DRAIN: after the first wake's mail is acknowledged, the next message queues its own notice at once");
            // Restart: a new store over the same files and a new adapter; the recent wake still holds the thread.
            var m3 = f.Send(row.Address);
            await using var restarted = f.Reopen();
            await restarted.PassAsync();
            var afterRestart = await restarted.AttemptAsync();
            check(afterRestart is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_outstanding" } && restarted.Gate.Runs == 0 &&
                restarted.Grants.Available,
                "CODEX_WAKE_RESTART_WINDOW: after a restart a thread with a recent wake gets no launch, and the wake store reads back");
            _ = m3;
        }
        // Per-thread spacing, then the global cap under four concurrent loops over 40 recipients.
        await using (var f = Fixture.Create())
        {
            var threads = Enumerable.Range(0, 40).Select(_ => Guid.NewGuid()).ToArray();
            int pid = 500;
            foreach (var thread in threads) { f.Locks.Hold(thread, Engine((uint)pid++, 5000)); f.Grants.GrantOwner(thread, HomeA, f.Clock.GetUtcNow()); }
            f.Gate.Result = target => Exited(0, $"Queued message {Guid.NewGuid():D} for thread {target.ThreadId:D}.\n");
            var rows = await f.PassAsync();
            foreach (var row in rows) f.Send(row.Address);
            var results = new System.Collections.Concurrent.ConcurrentBag<AdapterResult>();
            // A rate-limited message returns to Accepted and is claimed again, so each loop is bounded by attempts, not by an
            // empty queue.
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 30 && await f.AttemptAsync() is { } result; attempt++) results.Add(result);
            })));
            check(f.Gate.Runs == CodexQueueAdapter.GlobalHourly &&
                results.Count(r => r.Reason == "codex_wake_rate_limited") >= 40 - CodexQueueAdapter.GlobalHourly,
                "CODEX_WAKE_GLOBAL_CAP_CONCURRENT: four loops over 40 recipients start exactly 30 in the hour runs=" + f.Gate.Runs);
        }
        // A slot reserved and then failed at a later gate is returned.
        await using (var f = Fixture.Create())
        {
            var row = await f.EligibleRowAsync(t);
            f.Send(row.Address);
            f.Gate.Refuse = "image_unverified";
            await f.AttemptAsync();
            f.Gate.Refuse = null;
            await f.PassAsync();
            var retry = await f.AttemptAsync();
            check(retry is { Outcome: AdapterAdmission.Submitted } && f.Gate.Runs == 1,
                "CODEX_WAKE_SLOT_RETURNED: a later gate's failure returns its cap slot, so the next attempt is not rate limited");
        }
    }

    // ---- enrollment, A6, revocation, A8 ----

    private static async Task EnrollmentAsync(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        foreach (var route in new[] { CodexEnrollmentRoute.DirectHttp, CodexEnrollmentRoute.StdioBridge })
        {
            await using var f = Fixture.Create();
            var e = Engine(600, 6000);
            f.Locks.Hold(t, e);
            f.Evidence.Answer = target => new(route, "ok");
            var ok = f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, t, CancellationToken.None);
            string granted = f.Adapter.CompleteCall(ok, callSucceeded: true);
            check(ok.Verified && ok.Address == new SessionAddress(f.Store.BrokerId, "codex:" + t.ToString("D"), CodexQueueAdapter.Incarnation(e, t, HomeA)) &&
                granted == "recorded" && f.Grants.IsEligible(t, HomeA, e, f.Clock.GetUtcNow()) && f.Evidence.Targets.Last().ImagePath == EngineImage,
                "CODEX_WAKE_STDIN_ORIGIN_REQUIRED: a verified " + route + " call grants and answers whoami");
            check(f.Grants.View(f.Clock.GetUtcNow()) is { Owner.Count: 0, Automatic.Count: 1 },
                "CODEX_WAKE_OWNER_GRANT_MCP_NEVER: an MCP call's grant is automatic, never an owner grant " + route);
            f.Evidence.Answer = _ => new(CodexEnrollmentRoute.None, "holder_mismatch");
            var wrongHolder = f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, t, CancellationToken.None);
            f.Evidence.Answer = _ => new(CodexEnrollmentRoute.None, "image_unverified");
            var badImage = f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, t, CancellationToken.None);
            f.Evidence.Answer = _ => new(route, "image_unverified");
            var routeOnly = f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, t, CancellationToken.None);
            check(!wrongHolder.Verified && !badImage.Verified && !routeOnly.Verified && f.Adapter.AddressOf(routeOnly) is null &&
                f.Adapter.AddressOf(badImage) is null,
                "CODEX_WAKE_ROUTE_NOT_ENOUGH: a wrong holder, a rejected image, or a route without ok verifies nothing on " + route);
        }
        await using (var f = Fixture.Create())
        {
            var e = Engine(610, 6100);
            f.Locks.Hold(t, e);
            f.Evidence.Answer = _ => new(CodexEnrollmentRoute.StdioBridge, "ok");
            f.Adapter.QueueWake = false;
            var call = f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, t, CancellationToken.None);
            check(call.Verified && f.Adapter.CompleteCall(call, true) == "switch_off" && f.Grants.View(f.Clock.GetUtcNow()).Automatic.Count == 0,
                "CODEX_WAKE_WHOAMI_SWITCH_INDEPENDENT: with the switch off a verified call still identifies the chat and grants nothing");
            f.Adapter.QueueWake = true;
            check(f.Adapter.CompleteCall(call, false) == "call_failed" && f.Grants.View(f.Clock.GetUtcNow()).Automatic.Count == 0,
                "CODEX_WAKE_GRANT_AFTER_SUCCESS: a failed tool call grants nothing");
            f.Locks.Holdings.Remove(t);
            var unknown = f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, Guid.NewGuid(), CancellationToken.None);
            check(!unknown.Verified && unknown.HomeLabel == "unknown" && f.Evidence.Targets.Count == 1,
                "CODEX_WAKE_UNKNOWN_THREAD: a thread no lock names reaches no evidence check");
        }
        // Revocation sticks (finding 5) and survives an unreadable engine scan (A8).
        await using (var f = Fixture.Create())
        {
            var e = Engine(620, 6200);
            f.Locks.Hold(t, e);
            f.Evidence.Answer = _ => new(CodexEnrollmentRoute.StdioBridge, "ok");
            await f.PassAsync(); // the pane's Revoke names a home by its index in the homes a pass observed
            f.Adapter.CompleteCall(f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, t, CancellationToken.None), true);
            f.Adapter.RevokeOwner(t, 0);
            f.Locks.Live = [];
            f.Locks.Unreadable = [e.Pid];
            await f.PassAsync();
            f.Locks.Live = null; f.Locks.Unreadable = null;
            string again = f.Adapter.CompleteCall(f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, t, CancellationToken.None), true);
            check(again == "stopped" && !f.Grants.IsEligible(t, HomeA, e, f.Clock.GetUtcNow()),
                "CODEX_WAKE_REVOKE_STICKS: after revocation and an unreadable engine scan, the same engine's next call stays stopped");
            f.Locks.Hold(t, Engine(620, 6300));
            string fresh = f.Adapter.CompleteCall(f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, t, CancellationToken.None), true);
            // Lane 1129-wake: a stop is the owner's, keyed by thread and home, so a new engine of the same chat stays stopped.
            CheckDetail(check, fresh == "stopped", "CODEX_WAKE_REVOKE_STICKS: a new engine incarnation of a stopped chat stays stopped", () => fresh);
            f.Adapter.AllowStopped(CodexQueueAdapter.GrantIdOf(t, HomeA));
            string enrolled = f.Adapter.CompleteCall(f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, t, CancellationToken.None), true);
            CheckDetail(check, enrolled == "recorded", "CODEX_WAKE_REVOKE_STICKS: after Wake this chat again the chat enrols by its own call", () => enrolled);
            var lines = f.Events.Where(line => line["event"]?.GetValue<string>() == CodexQueueAdapter.EnrollmentEvent).ToArray();
            check(lines.Length > 0 && lines.All(line => line.Select(p => p.Key).SequenceEqual(["event", "route", "result", "threadId", "home"])),
                "CODEX_WAKE_LOG_NO_CONTENT: codex_enrollment has exactly its keys");
            int before = lines.Length;
            for (int i = 0; i < 5; i++)
                f.Adapter.CompleteCall(f.Adapter.VerifyCall(new DefaultHttpContext(), f.Store.BrokerId, t, CancellationToken.None), true);
            check(f.Events.Count(line => line["event"]?.GetValue<string>() == CodexQueueAdapter.EnrollmentEvent) == before + 1,
                "CODEX_WAKE_ENROLLMENT_EVENTS_BOUNDED: unchanged results write at most once per thread per hour (A2)");
        }
    }

    private static void GrantStore(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        var e = Engine(700, 7000);
        var now = DateTimeOffset.Parse("2026-11-28T12:00:00Z");
        using var scratch = OwnedScratch.Create("codex-wake-grants");
        var store = new CodexWakeGrantStore(scratch.Root);
        // Lane 1129-wake: owner grants decide nothing any more; one saved by 1.10.9 still loads and lapses after 7 days.
        var expires = store.GrantOwner(t, HomeA, now);
        check(store.View(now.AddDays(6)).Owner.Count == 1 && store.View(now.AddDays(7).AddSeconds(1)).Owner.Count == 0,
            "CODEX_WAKE_OWNER_GRANT_LIFETIME: an owner grant is listed before 7 days and not after");
        store.GrantOwner(t, HomeA, now.AddDays(6));
        check(expires == new CodexOwnerGrantResult(now.AddDays(7), "saved") && store.View(now.AddDays(12)).Owner.Count == 1,
            "CODEX_WAKE_OWNER_GRANT_LIFETIME: Renew extends the owner grant from the owner's action");
        store.RecordAutomatic(t, HomeB, e, now);
        store.Revoke(t, HomeB, now);
        var reopened = new CodexWakeGrantStore(scratch.Root);
        check(reopened.Available && reopened.IsEligible(t, HomeA, e, now.AddDays(12)) && reopened.IsTombstoned(t, HomeB, e) &&
            reopened.RecordAutomatic(t, HomeB, e, now) == "tombstoned",
            "CODEX_WAKE_RESTART_WINDOW: grants and tombstones survive a restart");
        reopened.PruneExited([], new HashSet<uint> { e.Pid });
        check(new CodexWakeGrantStore(scratch.Root).IsTombstoned(t, HomeB, e),
            "CODEX_WAKE_TOMBSTONE_KEPT_UNREADABLE: an unreadable process keeps its tombstone (A8)");
        File.WriteAllText(Path.Combine(scratch.Root, CodexWakeGrantStore.FileName), "{not json");
        var broken = new CodexWakeGrantStore(scratch.Root);
        check(!broken.Available && !broken.IsEligible(t, HomeA, e, now) && broken.RecordAutomatic(t, HomeA, e, now) == "unavailable",
            "CODEX_WAKE_GRANTS_FAIL_CLOSED: an unreadable grants file grants nothing and says so");
        var full = new CodexWakeGrantStore(null);
        for (int i = 0; i < CodexWakeGrantStore.MaximumTombstones; i++)
        {
            var thread = Guid.NewGuid();
            full.RecordAutomatic(thread, HomeA, e, now);
            full.Revoke(thread, HomeA, now);
        }
        var last = Guid.NewGuid();
        check(full.RecordAutomatic(last, HomeA, e, now) == "full" && full.View(now).Tombstones.Count == CodexWakeGrantStore.MaximumTombstones,
            "CODEX_WAKE_TOMBSTONE_CAP_REFUSES: at the tombstone cap a new automatic grant is refused, no tombstone evicted (A8)");
        GrantFileFailures(check, t, e, now);
    }

    // Round 2, R1 and R2 (Codex's review of round 1): a grants file can never stop the worker from starting, and a change that
    // could not be saved is never reported or kept as done.
    private static void GrantFileFailures(Action<bool, string> check, Guid t, CodexEngine e, DateTimeOffset now)
    {
        using var scratch = OwnedScratch.Create("codex-wake-grant-files");
        string file = Path.Combine(scratch.Root, CodexWakeGrantStore.FileName);
        const string empty = "{\"schema\":1,\"automatic\":[],\"owner\":[],\"tombstones\":[]}";
        string[] bad =
        [
            "{\"schema\":1,\"automatic\":[null],\"owner\":[],\"tombstones\":[]}",
            "{\"schema\":1,\"automatic\":[],\"owner\":[null],\"tombstones\":[]}",
            "{\"schema\":1,\"automatic\":[],\"owner\":[],\"tombstones\":[null]}",
            empty + new string(' ', 2 * 1024 * 1024),
            "{\"schema\":1,\"automatic\":[{\"thread\":5}],\"owner\":[],\"tombstones\":[]}",
            "directory", "locked",
        ];
        var verdicts = new List<string>();
        foreach (string content in bad)
        {
            FileStream? held = null;
            if (content == "directory") { File.Delete(file); Directory.CreateDirectory(file); }
            else
            {
                if (Directory.Exists(file)) Directory.Delete(file);
                File.WriteAllText(file, content == "locked" ? empty : content);
                if (content == "locked") held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None);
            }
            try
            {
                var store = new CodexWakeGrantStore(scratch.Root);
                verdicts.Add(store.Available || store.IsEligible(t, HomeA, e, now) ? "available" : "unavailable");
            }
            catch (Exception error) { verdicts.Add(error.GetType().Name); }
            finally { held?.Dispose(); }
        }
        if (Directory.Exists(file)) Directory.Delete(file);
        bool missingIsEmpty = new CodexWakeGrantStore(scratch.Root).Available;
        File.WriteAllText(file, empty);
        check(verdicts.All(verdict => verdict == "unavailable") && missingIsEmpty && new CodexWakeGrantStore(scratch.Root).Available,
            "CODEX_WAKE_GRANTS_FILE_NEVER_STOPS_START: null rows in each list, a 2 MiB file, a wrong-typed member, a folder or a locked file leave grants unavailable without a throw; a missing file starts empty (R1) " +
            string.Join(",", verdicts));

        // Durable state before the failure: owner grant for t, and a saved revocation of another thread's automatic grant.
        var durable = new CodexWakeGrantStore(scratch.Root);
        var revoked = Guid.NewGuid();
        var other = Guid.NewGuid();
        durable.GrantOwner(t, HomeA, now);
        durable.RecordAutomatic(revoked, HomeA, e, now);
        durable.Revoke(revoked, HomeA, now);
        byte[] onDisk = File.ReadAllBytes(file);
        // Every save now fails: a directory stands where the temporary file is written.
        string blocker = file + ".tmp";
        Directory.CreateDirectory(blocker);
        string automaticOutcome = durable.RecordAutomatic(other, HomeA, e, now);
        var ownerOutcome = durable.GrantOwner(other, HomeB, now);
        bool notLiveBeforeRevoke = !durable.View(now).Automatic.Any(g => g.Thread == other) && !durable.View(now).Owner.Any(g => g.Thread == other);
        var revokeOutcome = durable.Revoke(t, HomeA, now);
        check(automaticOutcome == "not_saved" && ownerOutcome == new CodexOwnerGrantResult(null, "not_saved") && notLiveBeforeRevoke &&
            revokeOutcome.Outcome == "not_saved" && !durable.Available && !durable.IsEligible(t, HomeA, e, now),
            "CODEX_WAKE_GRANT_SAVE_FAILURE_REPORTED: a grant, an owner grant and a revocation that cannot be saved report not_saved and nothing stays live (R2) " +
            automaticOutcome + "/" + ownerOutcome.Outcome + "/" + revokeOutcome.Outcome);
        bool kept = File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(onDisk);
        Directory.Delete(blocker);
        check(kept && durable.RevocationUnsaved,
            "CODEX_WAKE_FAILED_SAVE_KEEPS_BYTES: after failed saves the previous document is on disk byte for byte, and the store says the revocation is unsaved (R2)");
        var restarted = new CodexWakeGrantStore(scratch.Root);
        check(restarted.Available && restarted.IsTombstoned(revoked, HomeA, e) && !restarted.IsEligible(revoked, HomeA, e, now) &&
            !restarted.View(now).Automatic.Any(g => g.Thread == other) && !restarted.View(now).Owner.Any(g => g.Thread == other),
            "CODEX_WAKE_FAILED_SAVE_KEEPS_FILE: after failed saves and a restart, an earlier revocation's tombstone survives and nothing unsaved is live (R2)");
        // Pinned, and what the pane's "may come back after a restart" says: the unsaved revocation's grant is on disk still.
        check(restarted.IsEligible(t, HomeA, e, now),
            "CODEX_WAKE_UNSAVED_REVOKE_RETURNS_AT_RESTART: a revocation that was never saved is not in the file, so its grant is back after a restart (R2)");
    }

    // ---- 1.6 and A11: mailbox to native row, exactly once ----

    private static async Task MigrationAsync(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        await using var f = Fixture.Create();
        var mailbox = new BrokerSession(new(f.Store.BrokerId, "mcp:" + Guid.NewGuid().ToString("D"), Guid.NewGuid()), "Synthetic mailbox", "mcp",
            SessionCapabilities.Receive | SessionCapabilities.Reply, SessionActivity.Idle, f.Clock.GetUtcNow().AddMinutes(2));
        f.Store.Register(mailbox);
        var m1 = f.Send(mailbox.Address);
        f.Gate.Result = target => Exited(0, $"Queued message {Guid.NewGuid():D} for thread {target.ThreadId:D}.\n");
        var row = await f.EligibleRowAsync(t);
        var m2 = f.Send(row.Address);
        while (await f.AttemptAsync() is not null) { }
        var seen = new Dictionary<Guid, int>();
        void DualRead()
        {
            foreach (var address in new[] { mailbox.Address, row.Address })
                foreach (var entry in f.Store.ReadPendingInbox(address).Entries)
                    if (!seen.ContainsKey(entry.Receipt.Message.Id))
                    {
                        seen[entry.Receipt.Message.Id] = 1;
                        f.Store.RecordRecipientReceipt(entry.Receipt.Message.Id, address, f.Store.BrokerId, MessageStatus.Delivered);
                    }
                    else seen[entry.Receipt.Message.Id]++;
        }
        DualRead();
        var m3 = f.Send(mailbox.Address); // A11: a late message to the old mailbox after the first dual read
        DualRead();
        DualRead();
        check(f.Gate.Runs == 1 && seen.Keys.ToHashSet().SetEquals([m1.Id, m2.Id, m3.Id]) && seen.Values.All(count => count == 1) &&
            f.Store.FindReceipt(m1.Id)?.Message.Recipient == mailbox.Address && f.Store.FindReceipt(m2.Id)?.Message.Recipient == row.Address,
            "CODEX_WAKE_MAILBOX_TO_NATIVE_EXACTLY_ONCE: one start for the native message only; old, new and late mail each read once, never re-addressed");
    }

    // ---- A10: slow preflight and cancellation ----

    private static async Task PreflightAsync(Action<bool, string> check)
    {
        var t = Guid.NewGuid();
        await using var f = Fixture.Create();
        var row = await f.EligibleRowAsync(t);
        f.Send(row.Address);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Gate.OnAcquire = _ => release.Task; // ignores the token, as a gate stuck in a slow check would
        using var attemptToken = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var claim = f.Store.BeginDeliveryClaim()!;
        var result = await f.Adapter.SubmitClaimAsync(claim, null, attemptToken.Token).WaitAsync(TimeSpan.FromSeconds(10));
        f.Settle(claim, result);
        int issuedBefore = f.Gate.LeasesIssued;
        release.SetResult();
        await Task.Delay(100);
        check(result.Outcome == AdapterAdmission.DeferredNotSubmitted && f.Gate.Runs == 0 && f.Gate.LeasesIssued == issuedBefore + 1 &&
            f.Gate.LeasesDisposed == f.Gate.LeasesIssued && f.Adapter.OutstandingPreflights == 0,
            "CODEX_WAKE_LATE_PREFLIGHT_DISPOSED: a lease that arrives after the attempt gave up is disposed and never runs (A10)");
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hanging = new List<Task<AdapterResult>>();
        var targets = Enumerable.Range(0, CodexQueueAdapter.MaximumPreflights).Select(i => Guid.NewGuid()).ToArray();
        var extraThread = Guid.NewGuid();
        int pid = 800;
        foreach (var thread in targets.Append(extraThread)) { f.Locks.Hold(thread, Engine((uint)pid++, 8000)); f.Grants.GrantOwner(thread, HomeA, f.Clock.GetUtcNow()); }
        f.Gate.OnAcquire = null;
        var rows = await f.PassAsync(); // every row's discovery check completes before any preflight hangs
        var extraRow = rows.Single(r => r.Address.SessionId == "codex:" + extraThread.ToString("D"));
        f.Gate.OnAcquire = _ => stuck.Task;
        foreach (var target in rows.Where(r => targets.Any(x => r.Address.SessionId == "codex:" + x.ToString("D"))))
            hanging.Add(f.Adapter.SubmitClaimAsync(DeliveryClaim.Capture(new MessageReceipt(
                new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, f.Sender.Address, target.Address, "x", f.Clock.GetUtcNow(), f.Clock.GetUtcNow().AddHours(1)),
                MessageStatus.Submitting, f.Clock.GetUtcNow())), null, CancellationToken.None));
        await Task.Delay(100);
        var extra = await f.Adapter.SubmitClaimAsync(DeliveryClaim.Capture(new MessageReceipt(
            new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, f.Sender.Address, extraRow.Address, "x", f.Clock.GetUtcNow(), f.Clock.GetUtcNow().AddHours(1)),
            MessageStatus.Submitting, f.Clock.GetUtcNow())), null, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        stuck.SetResult();
        await Task.WhenAll(hanging).WaitAsync(TimeSpan.FromSeconds(20));
        check(extra is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "codex_wake_preflight_busy" } && f.Gate.Runs == 0,
            "CODEX_WAKE_PREFLIGHT_BOUND: past " + CodexQueueAdapter.MaximumPreflights + " outstanding preflights the next attempt defers at once (A10)");
    }

    // ---- fakes ----

    private static CodexQueueRun Exited(int code, string output) => new(CodexQueueRunState.Exited, code, output, false, "exited");
    private static CodexEngine Engine(uint pid, ulong created, CodexEngineHost host = CodexEngineHost.Code) => new(pid, created, host);

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.Parse("2026-11-28T12:00:00Z");
        private long ticks = 1_000_000_000;
        public override DateTimeOffset GetUtcNow() { lock (this) return now; }
        public override long GetTimestamp() { lock (this) return ticks; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        internal void Advance(TimeSpan by) { lock (this) { now += by; ticks += by.Ticks; } }
    }

    internal sealed class Locks : ICodexLockSource
    {
        internal readonly List<string> Homes = [HomeA, HomeB];
        internal readonly Dictionary<Guid, CodexLockHolding> Holdings = [];
        internal List<CodexEngine>? Live;
        internal HashSet<uint>? Unreadable;
        internal HashSet<int>? UnverifiedHomes;
        internal Func<Guid, bool>? SkipHolding;
        internal int Truncated;
        internal Guid[]? Page;
        internal int QueryLimit = int.MaxValue;
        internal Guid[] LastQuery = [];
        internal bool SnapshotFailed;
        internal void Hold(Guid thread, CodexEngine engine, int home = 0)
        { lock (Holdings) Holdings[thread] = new(thread, home, engine, EngineImage, engine.Host == CodexEngineHost.Code ? "code_engine" : "desktop_engine"); }
        public CodexLockListing List(CancellationToken token)
        {
            lock (Holdings) return new(Page ?? Holdings.Keys.ToArray(), Homes.ToList(), null, Truncated) { IsPartialPage = Page is not null };
        }
        public CodexLockQuery Query(IReadOnlyList<Guid> threads, CancellationToken token)
        {
            lock (Holdings)
            {
                LastQuery = threads.Take(QueryLimit).ToArray();
                var found = LastQuery.Where(thread => Holdings.ContainsKey(thread) && SkipHolding?.Invoke(thread) != true)
                    .ToDictionary(thread => thread, thread => Holdings[thread]);
                if (SnapshotFailed) return new(found, Homes.ToList(), null, "codex_engine_snapshot_failed");
                var live = Live ?? Holdings.Values.Where(h => h.Holder is not null).Select(h => h.Holder!).Distinct().ToList();
                return new(found, Homes.ToList(), live, null, Unreadable, UnverifiedHomes);
            }
        }
    }

    internal sealed class Gate : ICodexQueueImageGate
    {
        internal int Runs, LeasesIssued, LeasesDisposed;
        internal string? Refuse;
        internal Func<CodexQueueTarget, string?>? RefuseFor;
        internal Func<CancellationToken, Task>? OnAcquire;
        internal Func<CodexQueueTarget, CodexQueueRun> Result = target => new(CodexQueueRunState.Exited, 0,
            $"Queued message {Guid.NewGuid():D} for thread {target.ThreadId:D}.\n", false, "exited");
        internal Task<CodexQueueRun>? Pending;
        internal readonly List<CodexQueueTarget> Targets = [];
        public async ValueTask<CodexImageCheck> AcquireAsync(CodexQueueTarget target, CancellationToken stop)
        {
            lock (Targets) Targets.Add(target);
            if (OnAcquire is { } hook) await hook(stop);
            if (Refuse is { } reason) return new(null, reason);
            if (RefuseFor?.Invoke(target) is { } scoped) return new(null, scoped);
            Interlocked.Increment(ref LeasesIssued);
            return new(new Lease(this, target), "ok");
        }
        private sealed class Lease(Gate gate, CodexQueueTarget target) : IHeldCodexQueueImage
        {
            private int used, disposed;
            public Task<CodexQueueRun> RunNoticeAsync(TimeSpan timeout, CancellationToken stop)
            {
                if (Volatile.Read(ref disposed) != 0 || Interlocked.Exchange(ref used, 1) != 0)
                    return Task.FromResult(new CodexQueueRun(CodexQueueRunState.NotStarted, null, "", false, "lease_used"));
                Interlocked.Increment(ref gate.Runs);
                return gate.Pending ?? Task.FromResult(gate.Result(target));
            }
            public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) Interlocked.Increment(ref gate.LeasesDisposed); }
        }
    }

    private sealed class Evidence : ICodexEnrollmentEvidence
    {
        internal Func<CodexQueueTarget, CodexEnrollmentCheck> Answer = _ => new(CodexEnrollmentRoute.None, "caller_unresolved");
        internal readonly List<CodexQueueTarget> Targets = [];
        public CodexEnrollmentCheck Check(HttpContext request, Guid localBrokerId, Guid metadataThreadId, CodexQueueTarget target, CancellationToken stop)
        {
            Targets.Add(target);
            return metadataThreadId == target.ThreadId ? Answer(target) : new(CodexEnrollmentRoute.None, "holder_mismatch");
        }
    }

    private sealed class RecordingView(BrokerStore store, List<JsonObject> events, List<string> text) : ICodexQueueStoreView
    {
        private readonly CodexQueueStoreView inner = new(store);
        public bool RunIfClaimCurrent(DeliveryClaim claim, Action action) => inner.RunIfClaimCurrent(claim, action);
        public bool IsListening(SessionAddress address) => inner.IsListening(address);
        public bool HasOutstandingWake(Guid brokerId, Guid thread, Guid attemptedMessage, DateTimeOffset since) =>
            inner.HasOutstandingWake(brokerId, thread, attemptedMessage, since);
        public void AppendEvent(JsonObject line)
        {
            lock (events) { events.Add((JsonObject)line.DeepClone()); text.Add(line.ToJsonString()); }
            inner.AppendEvent(line);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly OwnedScratch? scratch;
        private readonly bool ownsScratch;
        internal readonly Clock Clock;
        internal readonly BrokerStore Store;
        internal readonly Locks Locks;
        internal readonly Gate Gate = new();
        internal readonly Evidence Evidence = new();
        internal readonly CodexWakeGrantStore Grants;
        internal readonly CodexQueueAdapter Adapter;
        internal readonly BrokerSession Sender;
        internal readonly List<JsonObject> Events = [];
        internal readonly List<string> EventText = [];

        private Fixture(OwnedScratch scratch, bool owns, Clock clock, Locks locks)
        {
            this.scratch = scratch; ownsScratch = owns; Clock = clock; Locks = locks;
            Store = new BrokerStore(Path.Combine(scratch.Root, "store"), null, clock);
            Grants = new CodexWakeGrantStore(scratch.Root);
            Adapter = new CodexQueueAdapter(locks, Gate, Grants, new RecordingView(Store, Events, EventText), queueWake: true, Evidence, clock);
            Sender = new BrokerSession(new(Store.BrokerId, "synthetic-codex-sender", Guid.NewGuid()), "Synthetic sender", "synthetic",
                SessionCapabilities.Receive | SessionCapabilities.Reply, SessionActivity.Idle, clock.GetUtcNow().AddMinutes(2));
            Store.Register(Sender);
        }

        internal string ScratchRoot => scratch!.Root;

        internal static Fixture Create()
        {
            var owned = OwnedScratch.Create("codex-engine-queue");
            try { return new(owned, true, new Clock(), new Locks()); }
            catch { owned.Dispose(); throw; }
        }

        // A worker restart: the store and the grants are reopened from the same files; the adapter and its caps are new.
        internal Fixture Reopen()
        {
            Store.Dispose();
            reopened = true;
            return new Fixture(scratch!, false, Clock, Locks);
        }
        private bool reopened;

        internal async Task<IReadOnlyList<BrokerSession>> PassAsync()
        {
            var rows = await Adapter.DiscoverAsync(Store.BrokerId, CancellationToken.None);
            foreach (var row in rows) Store.Register(row);
            return rows;
        }

        internal async Task<BrokerSession> EligibleRowAsync(Guid thread)
        {
            Locks.Hold(thread, Engine(400, 4000));
            return (await PassAsync()).Single(row => row.Address.SessionId == "codex:" + thread.ToString("D"));
        }

        internal BrokerMessage Send(SessionAddress recipient, string text = "Synthetic queue wake probe.")
        {
            var now = Clock.GetUtcNow();
            var message = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, Sender.Address, recipient, text, now, now.AddHours(2));
            Store.Accept(message, Store.BrokerId);
            return message;
        }

        // One delivery attempt, settled exactly as BrokerRuntime.DeliverAsync settles it.
        internal async Task<AdapterResult?> AttemptAsync(CancellationToken token = default)
        {
            var claim = Store.BeginDeliveryClaim();
            if (claim is null) return null;
            var result = await Adapter.SubmitClaimAsync(claim, null, token);
            Settle(claim, result);
            return result;
        }

        internal void Settle(DeliveryClaim claim, AdapterResult result)
        {
            if (result.Outcome == AdapterAdmission.DeferredNotSubmitted) Store.TryReleaseUnsubmittedClaim(claim, result.Reason, out _);
            else Store.TryCompleteDelivery(claim, result.Outcome switch
            {
                AdapterAdmission.Submitted => MessageStatus.Submitted,
                AdapterAdmission.Refused => MessageStatus.Refused,
                AdapterAdmission.Delivered => MessageStatus.Delivered,
                _ => MessageStatus.Uncertain,
            }, result.Reason, out _);
        }

        public async ValueTask DisposeAsync()
        {
            await Adapter.DisposeAsync();
            if (!reopened) Store.Dispose();
            if (ownsScratch) scratch?.Dispose();
        }
    }
}
