using AgentBroker.CodexDesktopAdapter;
using AgentBroker.Core;
using AgentBroker.Worker.Adapters;

internal static partial class RuntimeLifecycleChecks
{
    internal static async Task QueueLeaseTraceAsync(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("queue-lease-trace");
        using var store = new BrokerStore(scratch.Root);
        await using var federation = new SlowDirectoryFederation(Guid.Empty);
        Guid affected = Guid.NewGuid(), control = Guid.NewGuid();
        string id = CodexQueueAdapter.SessionIdOf(affected), other = CodexQueueAdapter.SessionIdOf(control);
        var engine = new CodexEngine(250, 9300, CodexEngineHost.Code);
        int queries = 0;
        var leases = new List<DateTimeOffset?>();
        var locks = new CodexEngineQueueWakeChecks.Locks
        {
            SkipHolding = thread =>
            {
                if (thread != affected) return false;
                leases.Add(store.Directory().SingleOrDefault(row => row.Address.SessionId == id)?.LeaseUntil);
                return Interlocked.Increment(ref queries) is 2 or 3 or 5;
            }
        };
        locks.Hold(affected, engine);
        locks.Hold(control, engine);
        var adapter = new CodexQueueAdapter(locks, new CodexEngineQueueWakeChecks.Gate(),
            new CodexWakeGrantStore(scratch.Root), null, queueWake: false);
        var runtime = TraceRuntime(store, federation, adapter);
        bool finished;
        runtime.Start(default);
        try { finished = await TraceUntilAsync(() => Volatile.Read(ref queries) >= 7); }
        finally { await TraceDisposeAsync(runtime); }

        Guid kept = CodexQueueAdapter.Incarnation(engine, affected, locks.Homes[0]);
        Guid otherIncarnation = CodexQueueAdapter.Incarnation(engine, control, locks.Homes[0]);
        var lines = TraceLines(scratch.Root, "discovery_pass");
        check(finished && leases.Count >= 7 && leases[0] is null && leases[1] < leases[2] && leases[2] == leases[3] &&
            leases[3] < leases[4] && leases[4] < leases[5] && leases[5] < leases[6] &&
            lines is [var first, var carried, var missed, var recovered, var carriedAgain, var last] &&
            TraceChanged(first, (id, kept, "renewed"), (other, otherIncarnation, "renewed")) &&
            TraceChanged(carried, (id, kept, "skipped_unreached")) && TraceChanged(missed, (id, null, "skipped_unreached")) &&
            TraceChanged(recovered, (id, kept, "renewed")) && TraceChanged(carriedAgain, (id, kept, "skipped_unreached")) &&
            TraceChanged(last, (id, kept, "renewed")),
            "CODEX_QUEUE_LEASE_ONE_PASS: only the first unreached pass carries the same incarnation, recovery resets the allowance and the other row stays renewed");

        var transitions = new List<bool>();
        var timestamps = new List<DateTimeOffset>();
        foreach (var line in lines)
        {
            bool unreached = TraceStrings(line["diagnostics"])?.Contains("codex_lock_query_unreached") == true;
            if (transitions.Count == 0 || transitions[^1] != unreached) transitions.Add(unreached);
            if (DateTimeOffset.TryParse(TraceText(line, "eventAt"), out var instant)) timestamps.Add(instant);
        }
        check(finished && transitions.SequenceEqual([false, true, false, true, false]) && timestamps.Count == lines.Count &&
            timestamps.SequenceEqual(timestamps.Order()),
            "CODEX_QUEUE_LEASE_DIAGNOSTIC: timestamped discovery events record when the lock query first misses a chat and when it reaches it again");
    }
}
