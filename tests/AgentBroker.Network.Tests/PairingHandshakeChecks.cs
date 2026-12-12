using System.Net;
using System.Text;
using System.Text.Json.Nodes;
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
        await EndedOfferAsync(scratch, identity, check);
        await ApproveOutcomeAsync(scratch, identity, check);
        await SaveFailureAsync(scratch, identity, check);
        await StateUnknownAsync(scratch, identity, check);
        await WitnessExhaustedAsync(scratch, identity, check);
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
        // r5e (Codex L's review of 449c64c2, findings 3 and 5): the pairings read names the request each saved pairing completed,
        // beside its token, which is a generation stamp and never the request.
        ControlResponse read = await controlA.Pairings();
        check(read.Pairings?.Pairings is [var row] && row.Peer.BrokerId == idB && row.PairingId == first && row.Token != Guid.Empty && row.Token != first,
            "PAIRINGS_READ_CARRIES_PAIR_ID: the pairings read reports the saved pairing's agreed pair id (the request both brokers saved), beside its token (" +
            string.Join(", ", read.Pairings?.Pairings.Select(p => p.PairingId + "/" + p.Token) ?? []) + ")");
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
        bool staleNone = !stale.Success && stale.Code == PairApproveOutcome.OfferEnded && a.Store.PairingId(idB) == recheck;

        check(waiting && bilateral && pressedAgain && lostWaiting && noAnswer && afterInbound && retried && bTogether && aInbound &&
            bRecheck && aRechecked && staleNone,
            "PAIRING_CONTROL_APPROVE_OUTCOME: paired only with this call's own same-request positive answer and its own commit; a second press, an inbound completion and the recheck after a lost answer are paired_local; approved_waiting only while pending; a stale trust of the same identity earns none (" +
            string.Join(", ", seen) + ")");
    }

    // r5d (Codex L's review of c66f783f, finding 1 and the bilateral conjunct): a save that fails here after both approvals arrived
    // is its own class, here and on the other broker, and a retry completes; an answer prepared before the other broker approved
    // never reads bilateral, even when a recovered local save completes the pairing from approvals observed earlier.
    private static async Task SaveFailureAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        await using var a = await Node.Create(Path.Combine(scratch, "handshake-save-a"), clock, identity);
        await using var b = await Node.Create(Path.Combine(scratch, "handshake-save-b"), clock, identity);
        await using var controlA = new Control(a);
        await using var controlB = new Control(b);
        Guid idA = a.Store.BrokerId, idB = b.Store.BrokerId;
        string Next(Node node) => Path.Combine(node.Directory, "broker-pairings-v1.json.next");
        // The pairing file's temporary is held open, so this broker's own save fails with an IOException and nothing is written.
        FileStream HoldSave(Node node) => new(Next(node), FileMode.Create, FileAccess.Write, FileShare.None);
        void RevokeBoth() { a.Federation.RevokePeer(idB); b.Federation.RevokePeer(idA); }
        async Task<Guid> Offer() { await a.Federation.RequestPairAsync(b.Advertisement, default); return a.Federation.PairingOffers.Single().RequestId; }
        string Seen(ControlResponse answer) => (answer.Success ? "" : "!") + answer.Code;

        // Local: B approves first; A receives B's positive answer for this request, and A's own save fails.
        Guid local = await Offer();
        ControlResponse waiting = await controlB.Approve(local);
        ControlResponse saveFailed;
        using (HoldSave(a)) saveFailed = await controlA.Approve(local);
        bool localState = a.Store.Peers().Count == 0 && b.Store.PairingId(idA) == local;
        ControlResponse localRetry = await controlA.Approve(local);
        check(waiting.Code == PairApproveOutcome.ApprovedWaiting && saveFailed is { Success: false, Code: PairApproveOutcome.SaveFailed } && localState &&
            localRetry is { Success: true, Code: PairApproveOutcome.Paired } && a.Store.PairingId(idB) == local && b.Store.PairingId(idA) == local,
            "PAIRING_APPROVE_SAVE_FAILED: when the other broker's positive answer for this request arrived but this PC's own save failed, the answer is approval_save_failed, and a retry pairs both (" +
            Seen(waiting) + ", " + Seen(saveFailed) + ", " + localState + ", " + Seen(localRetry) + ")");

        // Inbound: A approved first; B's approval reaches A, whose own save is denied (a directory stands where its temporary
        // goes). A answers 409 pairing_save_failed, never a refusal, and B reports the other broker's save failure; a retry pairs.
        RevokeBoth();
        Guid inbound = await Offer();
        ControlResponse aFirst = await controlA.Approve(inbound);
        Directory.CreateDirectory(Next(a));
        ControlResponse peerFailed = await controlB.Approve(inbound);
        bool inboundState = a.Store.Peers().Count == 0 && b.Store.Peers().Count == 0;
        Directory.Delete(Next(a));
        ControlResponse inboundRetry = await controlB.Approve(inbound);
        check(aFirst.Code == PairApproveOutcome.ApprovedWaiting && peerFailed is { Success: false, Code: PairApproveOutcome.PeerSaveFailed } && inboundState &&
            inboundRetry is { Success: true, Code: PairApproveOutcome.Paired } && a.Store.PairingId(idB) == inbound && b.Store.PairingId(idA) == inbound,
            "PAIRING_APPROVE_PEER_SAVE_FAILED: a save the receiving broker could not make answers pairing_save_failed, reported there as approval_peer_save_failed and never as a refusal, and a retry pairs both (" +
            Seen(aFirst) + ", " + Seen(peerFailed) + ", " + inboundState + ", " + Seen(inboundRetry) + ")");

        // The crossing order: A approves and B computes a negative answer (B has not approved), held before it is sent. B then
        // approves; A records B's approval but its save fails, so B learns only that. A's storage recovers, B's old negative answer
        // arrives, and A saves from the approvals it observed: saved here, but this call's own answer was negative, so paired_local.
        RevokeBoth();
        Guid crossing = await Offer();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Pairing.HoldNextApprovalResponse = async () => { held.TrySetResult(); await release.Task; };
        Task<ControlResponse> aCrossing = controlA.Approve(crossing);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        ControlResponse bCrossing;
        using (HoldSave(a)) bCrossing = await controlB.Approve(crossing);
        release.TrySetResult();
        ControlResponse aRecovered = await aCrossing.WaitAsync(TimeSpan.FromSeconds(15));
        check(bCrossing is { Success: false, Code: PairApproveOutcome.PeerSaveFailed } && aRecovered is { Success: true, Code: PairApproveOutcome.PairedLocal } &&
            a.Store.PairingId(idB) == crossing && b.Store.Peers().Count == 0,
            "PAIRING_BILATERAL_NEEDS_OWN_ANSWER: a pairing saved here from approvals observed earlier, while this call's own answer was negative, reads paired_local, never paired (" +
            Seen(bCrossing) + ", " + Seen(aRecovered) + ")");
    }

    // r5e (Codex L's review of 449c64c2, finding 1): another reader holds this PC's published state while its save runs, so the
    // store must reopen and cannot answer the recheck. The answer is approval_local_state_unknown, never a transport failure,
    // although the other broker saved this request. The same at the receiving broker answers 409 pairing_state_unknown, which
    // the approving broker reports as approval_peer_state_unknown, never as a failed save there.
    private static async Task StateUnknownAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        string State(Node node) => Path.Combine(node.Directory, "broker-state.json");
        FileStream HoldState(Node node) => new(State(node), FileMode.Open, FileAccess.Read, FileShare.None);
        bool NeedsReopen(Node node) { try { node.Store.Peers(); return false; } catch (IOException) { return true; } }
        string Seen(ControlResponse answer) => (answer.Success ? "" : "!") + answer.Code;
        {
            await using var a = await Node.Create(Path.Combine(scratch, "handshake-state-a"), clock, identity);
            await using var b = await Node.Create(Path.Combine(scratch, "handshake-state-b"), clock, identity);
            await using var controlA = new Control(a);
            await using var controlB = new Control(b);
            Guid idA = a.Store.BrokerId;
            await a.Federation.RequestPairAsync(b.Advertisement, default);
            Guid request = a.Federation.PairingOffers.Single().RequestId;
            ControlResponse waiting = await controlB.Approve(request);
            byte[] before = File.ReadAllBytes(State(a));
            ControlResponse unknown;
            using (HoldState(a)) unknown = await controlA.Approve(request);
            bool unchanged = File.ReadAllBytes(State(a)).AsSpan().SequenceEqual(before);
            bool reopen = NeedsReopen(a);
            check(waiting.Code == PairApproveOutcome.ApprovedWaiting && unknown is { Success: false, Code: PairApproveOutcome.LocalStateUnknown } &&
                b.Store.PairingId(idA) == request && reopen,
                "PAIRING_APPROVE_LOCAL_STATE_UNKNOWN: when this PC's store cannot be read after its save failed, the answer is approval_local_state_unknown, never a transport failure, while the other broker saved this request (" +
                Seen(waiting) + ", " + Seen(unknown) + ", published state unchanged " + unchanged + ", needs reopen " + reopen + ")");
        }
        {
            await using var a = await Node.Create(Path.Combine(scratch, "handshake-peerstate-a"), clock, identity);
            await using var b = await Node.Create(Path.Combine(scratch, "handshake-peerstate-b"), clock, identity);
            await using var controlA = new Control(a);
            await using var controlB = new Control(b);
            await a.Federation.RequestPairAsync(b.Advertisement, default);
            Guid request = a.Federation.PairingOffers.Single().RequestId;
            ControlResponse aFirst = await controlA.Approve(request);
            ControlResponse peerUnknown;
            using (HoldState(a)) peerUnknown = await controlB.Approve(request);
            bool reopen = NeedsReopen(a);
            check(aFirst.Code == PairApproveOutcome.ApprovedWaiting && peerUnknown is { Success: false, Code: PairApproveOutcome.PeerStateUnknown } &&
                b.Store.Peers().Count == 0 && reopen,
                "PAIRING_APPROVE_PEER_STATE_UNKNOWN: a receiving broker whose store cannot be read after its save failed answers pairing_state_unknown, reported as approval_peer_state_unknown and never as a failed save or a refusal (" +
                Seen(aFirst) + ", " + Seen(peerUnknown) + ", needs reopen " + reopen + ")");
        }
    }

    // r5e (Codex L's review of 449c64c2, finding 8): B's pairing record already holds the highest witness it can issue (synthetic,
    // written while B was closed). Its refusal keeps its meaning at both ends: A reads approval_peer_witness_exhausted, never an
    // invalid or expired offer, and B's own retry reads pairing_witness_exhausted, with B's pairing record left byte for byte.
    private static async Task WitnessExhaustedAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        string dirB = Path.Combine(scratch, "handshake-witness-b");
        string ledger = Path.Combine(dirB, "broker-pairings-v1.json");
        using (var seed = new BrokerStore(dirB, clock: clock))
        {
            var earlier = new PeerTrust(Guid.NewGuid(), "Synthetic earlier pairing", "https://192.0.2.90:7433/", new string('9', 64), clock.GetUtcNow());
            seed.AuthorizePeer(earlier, Guid.NewGuid());
            seed.RevokePeer(earlier.BrokerId);
        }
        var file = (JsonObject)JsonNode.Parse(File.ReadAllText(ledger))!;
        // The highest witness instant a writer issues: its local time at the marker offset is exactly DateTimeOffset.MaxValue.
        file["LastIssuedUtcTicks"] = DateTimeOffset.MaxValue.UtcTicks - TimeSpan.FromMinutes(1).Ticks;
        File.WriteAllText(ledger, file.ToJsonString());
        byte[] ledgerBefore = File.ReadAllBytes(ledger);
        await using var a = await Node.Create(Path.Combine(scratch, "handshake-witness-a"), clock, identity);
        await using var b = await Node.Create(dirB, clock, identity);
        await using var controlA = new Control(a);
        await using var controlB = new Control(b);
        Guid idB = b.Store.BrokerId;
        string Seen(ControlResponse answer) => (answer.Success ? "" : "!") + answer.Code;
        bool initialEmpty = a.Store.Peers().Count == 0 && b.Store.Peers().Count == 0;
        await a.Federation.RequestPairAsync(b.Advertisement, default);
        Guid request = a.Federation.PairingOffers.Single().RequestId;
        ControlResponse bFirst = await controlB.Approve(request);
        ControlResponse aApprove = await controlA.Approve(request);
        bool neitherSaved = a.Store.Peers().Count == 0 && b.Store.Peers().Count == 0;
        ControlResponse bRetry = await controlB.Approve(request);
        bool ledgerKept = File.ReadAllBytes(ledger).AsSpan().SequenceEqual(ledgerBefore);
        check(initialEmpty && bFirst.Code == PairApproveOutcome.ApprovedWaiting &&
            aApprove is { Success: false, Code: PairApproveOutcome.PeerWitnessExhausted } && neitherSaved &&
            bRetry is { Success: false, Code: PairApproveOutcome.WitnessExhausted } && a.Store.PairingId(idB) == request &&
            b.Store.Peers().Count == 0 && ledgerKept,
            "PAIRING_APPROVE_WITNESS_EXHAUSTED: a broker whose pairing record cannot issue another pairing refuses as pairing_witness_exhausted, the other broker reports approval_peer_witness_exhausted (never an invalid or expired offer), and its record is unchanged (" +
            Seen(bFirst) + ", " + Seen(aApprove) + ", " + neitherSaved + ", " + Seen(bRetry) + ", A saved " + (a.Store.PairingId(idB) == request) +
            ", B paired " + b.Store.Peers().Count + ", ledger kept " + ledgerKept + ")");
    }

    // r5d (Codex L, finding 3): offer_expired only for an expiry this broker observed. An offer cancelled here, before or while an
    // approval of it is in flight, is offer_ended; one that passed its own deadline is offer_expired.
    private static async Task EndedOfferAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var clock = new TestClock();
        await using var a = await Node.Create(Path.Combine(scratch, "handshake-ended-a"), clock, identity);
        await using var b = await Node.Create(Path.Combine(scratch, "handshake-ended-b"), clock, identity);
        await using var controlA = new Control(a);
        async Task<Guid> Offer() { await a.Federation.RequestPairAsync(b.Advertisement, default); return a.Federation.PairingOffers.Single().RequestId; }
        Guid cancelled = await Offer();
        a.Federation.RejectPair(cancelled);
        ControlResponse afterCancel = await controlA.Approve(cancelled);
        Guid racing = await Offer();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Pairing.BeforeApprove = async () => { held.TrySetResult(); await release.Task; };
        Task<ControlResponse> raced = controlA.Approve(racing);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        a.Federation.RejectPair(racing);
        release.TrySetResult();
        ControlResponse duringCancel = await raced.WaitAsync(TimeSpan.FromSeconds(15));
        b.Pairing.BeforeApprove = null;
        Guid expiring = await Offer();
        clock.Advance(TimeSpan.FromMinutes(5));
        ControlResponse afterExpiry = await controlA.Approve(expiring);
        check(afterCancel is { Success: false, Code: PairApproveOutcome.OfferEnded } && duringCancel is { Success: false, Code: PairApproveOutcome.OfferEnded } &&
            afterExpiry is { Success: false, Code: PairApproveOutcome.OfferExpired } && a.Store.Peers().Count == 0,
            "PAIRING_APPROVE_ENDED_NOT_EXPIRED: an approval of an offer cancelled before or during it is offer_ended; only an offer that passed its own deadline here is offer_expired (" +
            afterCancel.Code + ", " + duringCancel.Code + ", " + afterExpiry.Code + ")");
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
        internal async Task<ControlResponse> Pairings()
        {
            await using var server = new LocalControlServer(worker);
            return await server.HandleAsync(new(ControlProtocol.PairingsOperation), default);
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
