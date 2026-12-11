using System.Net;
using System.Text;
using AgentBroker.Core;
using AgentBroker.Protocol;
using AgentBroker.Worker;
using AgentBroker.Worker.Security;
using Microsoft.AspNetCore.Builder;

// Lane 1211-revoke r5b (design rev 3, H2 and H5): the pairing handshake says what each side knows. Every pair-approve answer here
// comes from the real LocalControlServer over the real federation of two paired nodes, so the outcome code is the one the pane
// reads. "paired" only with this call's own same-request positive answer and this call's own commit; every other saved completion
// is "paired_local"; "approved_waiting" only for a pending offer; a stale trust of the same identity earns none of them.
internal static class PairingHandshakeChecks
{
    internal static async Task RunAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        Console.WriteLine("WITNESS: PAIRING_HANDSHAKE_EXECUTED");
        await ApproveOutcomeAsync(scratch, identity, check);
        await RetryBoundAsync(scratch, identity, check);
        await OfferWindowAsync(scratch, identity, check);
    }

    private static async Task ApproveOutcomeAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        await using var a = await Node.Create(Path.Combine(scratch, "handshake-a"), clock, identity);
        await using var b = await Node.Create(Path.Combine(scratch, "handshake-b"), clock, identity);
        await using var controlA = new Control(a);
        await using var controlB = new Control(b);
        Guid idA = a.Store.BrokerId, idB = b.Store.BrokerId;
        var seen = new List<string>();
        bool Is(ControlResponse answer, bool success, string code, string step)
        {
            seen.Add(step + "=" + (answer.Success ? "" : "!") + answer.Code);
            return answer.Success == success && answer.Code == code;
        }
        bool BothSavedUnder(Guid request) => a.Store.PairingId(idB) == request && b.Store.PairingId(idA) == request;
        void RevokeBoth() { a.Federation.RevokePeer(idB); b.Federation.RevokePeer(idA); }
        async Task<Guid> Offer() { await a.Federation.RequestPairAsync(b.Advertisement, default); return a.Federation.PairingOffers.Single().RequestId; }

        // 1. B approves first: its offer is still pending, so it waits. A then approves and receives B's positive answer for this
        // request, and commits it itself: bilateral. A second press on either side adds no certainty.
        Guid first = await Offer();
        bool waiting = Is(await controlB.Approve(first), true, PairApproveOutcome.ApprovedWaiting, "b-first") &&
            b.Federation.PairingOffers.Single().LocalApproved && b.Store.Peers().Count == 0;
        bool bilateral = Is(await controlA.Approve(first), true, PairApproveOutcome.Paired, "a-second") && BothSavedUnder(first);
        bool pressedAgain = Is(await controlA.Approve(first), true, PairApproveOutcome.PairedLocal, "a-again") &&
            Is(await controlB.Approve(first), true, PairApproveOutcome.PairedLocal, "b-again");

        // 2. A approves first; B's approval commits A through A's inbound handler, and A's reply to B is lost. B rechecks and
        // learns nothing saved here (no answer). A's next press hits its consumed record: paired_local, never paired. B's retry
        // receives A's answer for this request and commits it itself: paired.
        RevokeBoth();
        Guid lost = await Offer();
        bool lostWaiting = Is(await controlA.Approve(lost), true, PairApproveOutcome.ApprovedWaiting, "a-lost-first");
        a.Pairing.DropNextApprovalResponse = true;
        bool noAnswer = Is(await controlB.Approve(lost), false, PairApproveOutcome.NoAnswer, "b-lost") &&
            a.Store.PairingId(idB) == lost && b.Store.Peers().Count == 0;
        bool afterInbound = Is(await controlA.Approve(lost), true, PairApproveOutcome.PairedLocal, "a-after-inbound");
        bool retried = Is(await controlB.Approve(lost), true, PairApproveOutcome.Paired, "b-retry") && BothSavedUnder(lost);

        // 3. Simultaneous: A's approval is held at B while B's approval commits both A (inbound) and B (its own answer). A's own
        // answer then arrives for a request already saved here by the inbound handler: paired_local.
        RevokeBoth();
        Guid together = await Offer();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int holds = 0;
        b.Pairing.BeforeApprove = async () => { if (Interlocked.Exchange(ref holds, 1) == 0) { held.TrySetResult(); await release.Task; } };
        Task<ControlResponse> aTogether = controlA.Approve(together);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        bool bTogether = Is(await controlB.Approve(together), true, PairApproveOutcome.Paired, "b-together");
        release.TrySetResult();
        bool aInbound = Is(await aTogether.WaitAsync(TimeSpan.FromSeconds(15)), true, PairApproveOutcome.PairedLocal, "a-together") &&
            BothSavedUnder(together);
        b.Pairing.BeforeApprove = null;

        // 4. The same, but A's own answer is lost after the inbound handler committed A: the recheck finds this request saved here.
        RevokeBoth();
        Guid recheck = await Offer();
        var held2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        holds = 0;
        b.Pairing.BeforeApprove = async () => { if (Interlocked.Exchange(ref holds, 1) == 0) { held2.TrySetResult(); await release2.Task; } };
        Task<ControlResponse> aRecheck = controlA.Approve(recheck);
        await held2.Task.WaitAsync(TimeSpan.FromSeconds(10));
        bool bRecheck = Is(await controlB.Approve(recheck), true, PairApproveOutcome.Paired, "b-recheck");
        b.Pairing.DropNextApprovalResponse = true;
        release2.TrySetResult();
        bool aRechecked = Is(await aRecheck.WaitAsync(TimeSpan.FromSeconds(15)), true, PairApproveOutcome.PairedLocal, "a-recheck") &&
            BothSavedUnder(recheck);
        b.Pairing.BeforeApprove = null;

        // 5. A stale trust of the same identity: the first request is still remembered as completed, and a trust with the same
        // certificate is saved, but under another request. Pressing the old request earns none of the success outcomes.
        ControlResponse stale = await controlA.Approve(first);
        seen.Add("a-stale=" + (stale.Success ? "" : "!") + stale.Code);
        bool staleNone = !stale.Success && stale.Code == PairApproveOutcome.OfferExpired && a.Store.PairingId(idB) == recheck;

        check(waiting && bilateral && pressedAgain && lostWaiting && noAnswer && afterInbound && retried && bTogether && aInbound &&
            bRecheck && aRechecked && staleNone,
            "PAIRING_CONTROL_APPROVE_OUTCOME: paired only with this call's own same-request positive answer and its own commit; a second press, an inbound completion and the recheck after a lost answer are paired_local; approved_waiting only while pending; a stale trust of the same identity earns none (" +
            string.Join(", ", seen) + ")");
    }

    // The inbound retry path answers a completed request only while the saved pairing is that request.
    private static async Task RetryBoundAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        await using var a = await Node.Create(Path.Combine(scratch, "handshake-retry-a"), clock, identity);
        await using var b = await Node.Create(Path.Combine(scratch, "handshake-retry-b"), clock, identity);
        Guid idA = a.Store.BrokerId, idB = b.Store.BrokerId;
        await a.Federation.RequestPairAsync(b.Advertisement, default);
        Guid old = a.Federation.PairingOffers.Single().RequestId;
        await b.Federation.ApprovePairAsync(old, default);
        await a.Federation.ApprovePairAsync(old, default);
        string replay = b.Pairing.LastApproval!;
        async Task<HttpStatusCode> Replay()
        {
            using var caller = b.Client(a.Identity);
            using var body = new StringContent(replay, Encoding.UTF8, "application/json");
            using var answer = await caller.PostAsync("pair/approve", body);
            return answer.StatusCode;
        }
        HttpStatusCode same = await Replay();
        a.Federation.RevokePeer(idB); b.Federation.RevokePeer(idA);
        await a.Federation.RequestPairAsync(b.Advertisement, default);
        Guid later = a.Federation.PairingOffers.Single().RequestId;
        await b.Federation.ApprovePairAsync(later, default);
        await a.Federation.ApprovePairAsync(later, default);
        HttpStatusCode afterRepair = await Replay();
        check(same == HttpStatusCode.OK && afterRepair == HttpStatusCode.Forbidden && later != old &&
            b.Store.PairingId(idA) == later && b.Store.Peers().Count == 1,
            "PAIRING_RETRY_BOUND_TO_PAIR_ID: a retried approval of a completed request is answered while that request is the saved pairing, and refused once a later pairing with the same certificate replaced it (" +
            same + ", " + afterRepair + ")");
    }

    // H5: each broker's own offer lasts exactly five minutes on its own clock: the requester's and the receiver's, apart.
    private static async Task OfferWindowAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clockA = new TestClock();
        var clockB = new TestClock();
        clockB.Advance(TimeSpan.FromMinutes(37));
        await using var a = await Node.Create(Path.Combine(scratch, "handshake-window-a"), clockA, identity);
        await using var b = await Node.Create(Path.Combine(scratch, "handshake-window-b"), clockB, identity);
        DateTimeOffset startA = clockA.GetUtcNow(), startB = clockB.GetUtcNow();
        await a.Federation.RequestPairAsync(b.Advertisement, default);
        PairingOffer requester = a.Federation.PairingOffers.Single(), receiver = b.Federation.PairingOffers.Single();
        bool exact = requester.ExpiresAt == startA + TimeSpan.FromMinutes(5) && receiver.ExpiresAt == startB + TimeSpan.FromMinutes(5);
        clockA.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromTicks(1));
        bool aBefore = a.Federation.PairingOffers.Count == 1;
        clockA.Advance(TimeSpan.FromTicks(1));
        bool aAfter = a.Federation.PairingOffers.Count == 0, bUnmoved = b.Federation.PairingOffers.Count == 1;
        clockB.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromTicks(1));
        bool bBefore = b.Federation.PairingOffers.Count == 1;
        clockB.Advance(TimeSpan.FromTicks(1));
        bool bAfter = b.Federation.PairingOffers.Count == 0;
        check(exact && aBefore && aAfter && bUnmoved && bBefore && bAfter,
            "PAIRING_OFFER_WINDOW: the requester's and the receiver's offers each expire at exactly five minutes on their own clocks (" +
            (requester.ExpiresAt - startA) + ", " + (receiver.ExpiresAt - startB) + ")");
    }

    // The real local control handler over a node's real federation, answering as its pipe listener does.
    private sealed class Control(Node node) : IAsyncDisposable
    {
        private readonly ControlWorker worker = new(node);
        internal async Task<ControlResponse> Approve(Guid requestId)
        {
            await using var server = new LocalControlServer(worker);
            try { return await server.HandleAsync(new("pair-approve", requestId), default); }
            catch (BrokerException error) { return new(false, error.Code); }
            catch (Exception error) when (error is not OutOfMemoryException) { return new(false, "threw " + error.GetType().Name); }
        }
        public ValueTask DisposeAsync() => worker.Runtime.DisposeAsync();
    }

    private sealed class ControlWorker(Node node) : ILocalControlWorker
    {
        public BrokerRuntime Runtime { get; } = new(node.Store, node.Federation, []);
        public WorkerOptions Options { get; } = new(node.Directory, "Synthetic handshake", 0, 0, false);
        public WebApplication Application => node.App;
        public string LocalAccessToken => "synthetic-unused";
        public McpStatusView McpStatus => new(false, null, null, []);
        public LanProfileMonitor LanProfile => throw new InvalidOperationException("LAN observation was not requested.");
    }
}
