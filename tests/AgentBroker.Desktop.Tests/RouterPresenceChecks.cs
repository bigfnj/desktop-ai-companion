using System.IO.Pipes;
using AgentBroker.CodexDesktopAdapter;

// N-broker-native-eligibility-reason-01 (lane 1108-n): a configured Codex endpoint name the pipe listing does not show is named
// at once (codex_endpoint_not_listed), and a listed endpoint, or a listing that failed, still goes to the pipe connect exactly
// as before. A cancelled caller sees its cancellation: before any listing when it was already cancelled, and instead of the
// refusal when it was cancelled while the listing ran. Every check passes WindowsDesktopConnection.ConnectAsync a listing and a
// pipe factory; the factory throws a sentinel instead of creating a pipe, so no check here lists, creates, opens or connects
// to a real pipe. Stops at its first failure, in label order.
internal static class RouterPresenceChecks
{
    internal const string NotListedNamed = "CODEX_ENDPOINT_NOT_LISTED_NAMED: an endpoint the pipe listing does not show refuses codex_endpoint_not_listed before any pipe is created";
    internal const string ListedConnects = "CODEX_ENDPOINT_LISTED_CONNECTS: a listed endpoint goes on to the pipe connect as before";
    internal const string UnknownConnects = "CODEX_ENDPOINT_LISTING_FAILED_CONNECTS: a listing that failed goes on to the pipe connect, never to a refusal";
    internal const string Matching = "CODEX_ENDPOINT_LISTING_MATCH: only the exact codex-ipc pipe name, in any letter case, counts as listed";
    internal const string PreCancelled = "CODEX_ENDPOINT_PRECANCELLED: an already-cancelled call ends cancelled before any listing or pipe";
    internal const string CancelledDuringListing = "CODEX_ENDPOINT_CANCELLED_DURING_LISTING: a call cancelled while the listing ran ends cancelled, never as an endpoint not listed";

    internal static async Task RunAsync(Action<bool, string> check)
    {
        Console.WriteLine("WITNESS: CODEX_ROUTER_PRESENCE_EXECUTED");
        int created = 0, listings = 0;
        NamedPipeClientStream Sentinel() { created++; throw new SentinelException(); }
        Func<bool?> Listing(bool? answer, Action? during = null) => () => { listings++; during?.Invoke(); return answer; };
        check(await OutcomeAsync(Listing(false), Sentinel, default) == "codex_endpoint_not_listed" && created == 0, NotListedNamed);
        check(await OutcomeAsync(Listing(true), Sentinel, default) == "sentinel" && created == 1, ListedConnects);
        check(await OutcomeAsync(Listing(null), Sentinel, default) == "sentinel" && created == 2, UnknownConnects);
        check(WindowsDesktopConnection.PipeListed([@"\\.\pipe\other", @"\\.\pipe\CODEX-IPC"], "codex-ipc") &&
            !WindowsDesktopConnection.PipeListed([@"\\.\pipe\codex-ipc-2", @"\\.\pipe\xcodex-ipc", @"\\.\pipe\"], "codex-ipc") &&
            !WindowsDesktopConnection.PipeListed([], "codex-ipc"), Matching);

        int listedBefore = listings;
        using (var cancelled = new CancellationTokenSource())
        {
            cancelled.Cancel();
            check(await OutcomeAsync(Listing(false), Sentinel, cancelled.Token) == "cancelled" && listings == listedBefore && created == 2,
                PreCancelled);
        }
        using (var cancelling = new CancellationTokenSource())
        {
            check(await OutcomeAsync(Listing(false, cancelling.Cancel), Sentinel, cancelling.Token) == "cancelled" &&
                listings == listedBefore + 1 && created == 2, CancelledDuringListing);
        }
    }

    private static async Task<string> OutcomeAsync(Func<bool?> listed, Func<NamedPipeClientStream> create, CancellationToken token)
    {
        try
        {
            await WindowsDesktopConnection.ConnectAsync(TimeSpan.FromSeconds(5), true, true, listed, create, token);
            return "connected";
        }
        catch (DesktopAdapterException error) { return error.Code; }
        catch (SentinelException) { return "sentinel"; }
        catch (OperationCanceledException) { return "cancelled"; }
    }

    private sealed class SentinelException : Exception { }
}
