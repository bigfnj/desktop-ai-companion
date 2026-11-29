using System.Diagnostics;

// One control-pipe round trip's budget in this harness (N-bd-w7-coordinator-01, AgentBroker 1.10.8 lane T). It was a fixed
// 5 s in each of the three copies of the round trip (OnboardingChecks, McpActivityChecks, Program), and the burn-down's
// integration gate, on a box where another lane was building and running mutations, cancelled a LAN profile Status round
// trip at it (TaskCanceledException) with nothing wrong: the same build's harness alone passed. 30 s still bounds a worker
// that never answers; a round trip slower than the old 5 s is printed, so load shows in the log without failing the run.
internal static class ControlRoundTrip
{
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(5);

    internal static Stopwatch Start() => Stopwatch.StartNew();

    internal static T Done<T>(string operation, Stopwatch watch, T response)
    {
        if (watch.Elapsed > Slow)
            Console.WriteLine("NOTE: control round trip " + operation + " took " + (long)watch.Elapsed.TotalMilliseconds +
                " ms, over the 5 s it used to be allowed");
        return response;
    }
}
