using System.IO.Pipes;
using AgentBroker.CodexDesktopAdapter;

// N-broker-native-eligibility-reason-01 (lane 1108-n): a codex-ipc router the pipe listing does not show is named at once
// (codex_router_absent), and a listed router, or a listing that failed, still goes to the pipe connect exactly as before.
// Every check passes WindowsDesktopConnection.ConnectAsync a listing and a pipe factory; the factory throws a sentinel instead
// of creating a pipe, so no check here creates, opens or connects to a real pipe. Stops at its first failure, in label order.
internal static class RouterPresenceChecks
{
    internal const string AbsentNamed = "CODEX_ROUTER_ABSENT_NAMED: a router the pipe listing does not show refuses codex_router_absent before any pipe is created";
    internal const string ListedConnects = "CODEX_ROUTER_LISTED_CONNECTS: a listed router goes on to the pipe connect as before";
    internal const string UnknownConnects = "CODEX_ROUTER_LISTING_FAILED_CONNECTS: a listing that failed goes on to the pipe connect, never to a refusal";
    internal const string Matching = "CODEX_ROUTER_LISTING_MATCH: only the exact codex-ipc pipe name, in any letter case, counts as listed";

    internal static async Task RunAsync(Action<bool, string> check)
    {
        Console.WriteLine("WITNESS: CODEX_ROUTER_PRESENCE_EXECUTED");
        int created = 0;
        NamedPipeClientStream Sentinel() { created++; throw new SentinelException(); }
        check(await OutcomeAsync(() => false, Sentinel) == "codex_router_absent" && created == 0, AbsentNamed);
        check(await OutcomeAsync(() => true, Sentinel) == "sentinel" && created == 1, ListedConnects);
        check(await OutcomeAsync(() => null, Sentinel) == "sentinel" && created == 2, UnknownConnects);
        check(WindowsDesktopConnection.PipeListed([@"\\.\pipe\other", @"\\.\pipe\CODEX-IPC"], "codex-ipc") &&
            !WindowsDesktopConnection.PipeListed([@"\\.\pipe\codex-ipc-2", @"\\.\pipe\xcodex-ipc", @"\\.\pipe\"], "codex-ipc") &&
            !WindowsDesktopConnection.PipeListed([], "codex-ipc"), Matching);
    }

    private static async Task<string> OutcomeAsync(Func<bool?> listed, Func<NamedPipeClientStream> create)
    {
        try
        {
            await WindowsDesktopConnection.ConnectAsync(TimeSpan.FromSeconds(5), true, true, listed, create, CancellationToken.None);
            return "connected";
        }
        catch (DesktopAdapterException error) { return error.Code; }
        catch (SentinelException) { return "sentinel"; }
    }

    private sealed class SentinelException : Exception { }
}
