using System.Net;
using System.Net.Http.Json;
using System.Text;
using AgentBroker.Core;
using AgentBroker.Protocol;
using AgentBroker.Worker;
using AgentBroker.Worker.Security;

// Lane 1211-revoke (AgentBroker 2.1.0, design r2 after J's review gh363): Revoke sharing tells the other broker, which ends
// exactly the pairing named by the pair id both agreed AND authenticated by TLS; every other notice changes nothing; the
// revoking side reports what the other side answered; and a broker not told learns from its own pairing check loop.
internal static class PeerRevocationChecks
{
    private const string Route = "federation/revoke/v1";

    internal static async Task RunAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        Console.WriteLine("WITNESS: PEER_REVOCATION_EXECUTED");
        var clock = new TestClock();
        string aPath = Path.Combine(scratch, "revoke-a"), bPath = Path.Combine(scratch, "revoke-b");
        var a = await Node.Create(aPath, clock, identity);
        var b = await Node.Create(bPath, clock, identity);
        try
        {
            Guid idA = a.Store.BrokerId, idB = b.Store.BrokerId;

            // Agreed pair id, durable, outside broker-state.json.
            await Pair(a, b);
            Guid? first = a.Store.PairingId(idB);
            check(first is { } agreed && agreed != Guid.Empty && b.Store.PairingId(idA) == agreed &&
                File.Exists(Path.Combine(aPath, "broker-pairings-v1.json")) && File.Exists(Path.Combine(bPath, "broker-pairings-v1.json")) &&
                !File.ReadAllText(Path.Combine(aPath, "broker-state.json")).Contains(agreed.ToString(), StringComparison.OrdinalIgnoreCase),
                "REVOKE_PAIR_ID_AGREED: both brokers save the same pair id for a completed pairing, in the pairing file and not in broker-state.json");
            // Restart both. A restarted listener has a new port, so A's saved endpoint for B is refreshed the way a pinned
            // rediscovery would (same trust record, so the same PairedAt and pair id).
            await b.DisposeAsync();
            b = await Node.Create(bPath, clock, identity);
            var savedB = a.Store.Peers().Single();
            check(a.Store.TryRefreshPeerEndpoint(savedB, a.Store.CapturePeerAuthorization(savedB)!, b.Endpoint),
                "REVOKE_FIXTURE_ENDPOINT_REFRESHED: the fixture points A at B's restarted listener");
            await a.DisposeAsync();
            a = await Node.Create(aPath, clock, identity);
            check(b.Store.PairingId(idA) == first && a.Store.PairingId(idB) == first,
                "REVOKE_PAIR_ID_REOPEN: the pair id survives a restart of either broker");

            // Told: the other broker drops exactly this pairing and records who revoked it.
            var removed = a.Federation.RevokePeerForNotice(idB);
            string told = await a.Federation.NotifyRevokedAsync(removed!, default);
            check(removed is { PairingId: { } sent } && sent == first && told == PeerRevokeNotice.Notified &&
                a.Store.Peers().Count == 0 && b.Store.Peers().Count == 0 && b.Store.PairingId(idA) is null &&
                b.Federation.PairingNotices.SingleOrDefault() is { Kind: PairingNoticeView.RevokedByPeer } notice &&
                notice.BrokerId == idA && notice.CertificateSha256 == a.Identity.Fingerprint,
                "REVOKE_NOTIFIED: a revoke here ends the pairing on the other broker, which records a revoked_by_peer notice with the pinned identity");
            await Pair(a, b);
            check(b.Federation.PairingNotices.Count == 0 && a.Store.PairingId(idB) is { } second && second != first,
                "REVOKE_NOTICE_CLEARED_BY_PAIRING: pairing again clears the notice and agrees a new pair id");

            // A stale notice for an earlier pairing, after the same brokers paired again, changes nothing.
            var stale = a.Federation.RevokePeerForNotice(idB)!;
            await Pair(a, b);
            var bTrust = b.Store.Peers().Single();
            int offersBefore = b.Federation.PairingOffers.Count;
            told = await a.Federation.NotifyRevokedAsync(stale, default);
            check(told == PeerRevokeNotice.Mismatch && b.Store.Peers().SingleOrDefault() == bTrust && a.Store.Peers().Count == 1 &&
                b.Federation.PairingNotices.Count == 0 && b.Federation.PairingOffers.Count == offersBefore,
                "REVOKE_STALE_AFTER_REPAIR: a delayed notice about an earlier pairing of the same brokers answers mismatch and leaves trust, offers and notices alone");

            // The decision under one lock, after authentication: an authorization captured for the old pairing cannot end the
            // new one with either id, and the new authorization cannot end it with the old id.
            var oldAuthorization = b.Store.CapturePeerAuthorization(bTrust)!;
            Guid oldId = b.Store.PairingId(idA)!.Value;
            a.Federation.RevokePeer(idB); b.Federation.RevokePeer(idA);
            await Pair(a, b);
            var current = b.Store.CapturePeerAuthorization(b.Store.Peers().Single())!;
            Guid newId = b.Store.PairingId(idA)!.Value;
            check(b.Store.RevokePeerIfPairing(oldAuthorization, oldId) == PeerRevokeDecision.Changed &&
                b.Store.RevokePeerIfPairing(oldAuthorization, newId) == PeerRevokeDecision.Changed &&
                b.Store.RevokePeerIfPairing(current, oldId) == PeerRevokeDecision.Mismatch &&
                b.Store.RevokePeerIfPairing(current, Guid.Empty) == PeerRevokeDecision.Mismatch &&
                b.Store.Peers().Count == 1 && b.Store.PairingId(idA) == newId,
                "REVOKE_DECISION_GENERATION_AND_ID: only the current generation with the current pair id ends a pairing; every other combination changes nothing");

            // The receiver's own checks, through the wire.
            using (var anonymous = b.Client())
            using (var noCert = await anonymous.PostAsJsonAsync(Route, new { brokerId = idA, pairingId = newId }))
            using (var caller = b.Client(a.Identity))
            using (var otherBroker = await caller.PostAsJsonAsync(Route, new { brokerId = Guid.NewGuid(), pairingId = newId }))
            using (var emptyId = await caller.PostAsJsonAsync(Route, new { brokerId = idA, pairingId = Guid.Empty }))
            using (var wrongId = await caller.PostAsJsonAsync(Route, new { brokerId = idA, pairingId = Guid.NewGuid() }))
            {
                string wrongBody = await wrongId.Content.ReadAsStringAsync();
                check(noCert.StatusCode == HttpStatusCode.Forbidden && otherBroker.StatusCode == HttpStatusCode.BadRequest &&
                    emptyId.StatusCode == HttpStatusCode.BadRequest && wrongId.StatusCode == HttpStatusCode.Conflict &&
                    wrongBody.Contains("pairing_mismatch", StringComparison.Ordinal) &&
                    b.Store.Peers().Count == 1 && b.Federation.PairingNotices.Count == 0,
                    "REVOKE_RECEIVER_REFUSES: no paired certificate 403, another broker ID or an empty id 400, a wrong id 409 pairing_mismatch, and none changes anything");
            }

            // Outcomes the revoking side reports, each distinct. A notice this side cannot name (made before 2.1.0) is not sent.
            check(await a.Federation.NotifyRevokedAsync(new RevokedPairing(a.Store.Peers().Single(), null), default) == PeerRevokeNotice.Legacy &&
                b.Store.Peers().Count == 1, "REVOKE_LEGACY_NOT_SENT: a pairing with no pair id here is not told, and nothing changes there");
            var live = new RevokedPairing(a.Store.Peers().Single(), newId);
            async Task<string> Answer(Func<HttpContext, Task<bool>> hook)
            {
                b.Pairing.BeforeRevoke = hook;
                try { return await a.Federation.NotifyRevokedAsync(live, default); }
                finally { b.Pairing.BeforeRevoke = null; }
            }
            string notFound = await Answer(async c => { c.Response.StatusCode = 404; await c.Response.CompleteAsync(); return true; });
            string otherSuccess = await Answer(async c => { c.Response.StatusCode = 200; await c.Response.CompleteAsync(); return true; });
            string serverError = await Answer(async c => { c.Response.StatusCode = 500; await c.Response.CompleteAsync(); return true; });
            string plainConflict = await Answer(async c => { c.Response.StatusCode = 409; await c.Response.WriteAsync("pairing_mismatch"); return true; });
            string jsonForbidden = await Answer(async c => { c.Response.StatusCode = 403; await c.Response.CompleteAsync(); return true; });
            var started = System.Diagnostics.Stopwatch.StartNew();
            string slow = await Answer(async c => { await Task.Delay(TimeSpan.FromSeconds(8), c.RequestAborted).ContinueWith(_ => { }); return true; });
            var waited = started.Elapsed;
            string badPin = await a.Federation.NotifyRevokedAsync(live with { Peer = live.Peer with { CertificateSha256 = new string('F', 64) } }, default);
            check(notFound == PeerRevokeNotice.NotSupported && otherSuccess == PeerRevokeNotice.Failed && serverError == PeerRevokeNotice.Failed &&
                plainConflict == PeerRevokeNotice.Failed && jsonForbidden == PeerRevokeNotice.Refused &&
                slow == PeerRevokeNotice.NoAnswer && waited < TimeSpan.FromSeconds(7) && badPin == PeerRevokeNotice.TlsFailed &&
                b.Store.Peers().Count == 1 && b.Store.PairingId(idA) == newId,
                "REVOKE_OUTCOMES: 404 not_supported, another 2xx or status failed, an unrecognised 409 failed, 403 refused, a connected silent peer no_answer within the 5 s bound, a wrong pin tls_failed, and none changed the pairing there");

            // Refused: the other broker no longer trusts this one.
            b.Federation.RevokePeer(idA);
            check(await a.Federation.NotifyRevokedAsync(live, default) == PeerRevokeNotice.Refused,
                "REVOKE_REFUSED: a broker that no longer trusts this one answers 403, reported as refused, never as notified");

            // A broker not told sees the refusal on its next directory read, shown only: the pairing stays.
            try { await a.Federation.GetDirectoryAsync(a.Store.Peers().Single(), default); } catch (HttpRequestException) { }
            check(a.Store.Peers().Count == 1 && a.Federation.PairingNotices.SingleOrDefault() is { Kind: PairingNoticeView.RefusedByPeer } refusal &&
                refusal.BrokerId == idB && refusal.CertificateSha256 == b.Identity.Fingerprint &&
                refusal.Token == a.Store.PairingToken(a.Store.Peers().Single()),
                "REVOKE_REFUSAL_SHOWN_NOT_ACTED: a refused directory read records refused_by_peer for the pinned identity and the pairing token it was read under, and keeps the pairing");

            // Unreachable: nothing listening.
            var lastTrust = a.Store.Peers().Single();
            await b.DisposeAsync();
            check(await a.Federation.NotifyRevokedAsync(new RevokedPairing(lastTrust, newId), default) == PeerRevokeNotice.Unreachable,
                "REVOKE_UNREACHABLE: no connection is reported as unreachable, distinct from no answer");
        }
        finally
        {
            await a.DisposeAsync();
            await b.DisposeAsync();
        }

        await SequencingAsync(scratch, identity, check, clock);
        await LoopAsync(scratch, identity, check, clock);
        await FairnessAsync(scratch, identity, check, clock);
        await ClassificationAsync(scratch, identity, check, clock);
        await SilentFairnessAsync(scratch, identity, check, clock);
        await SelectedStaleAsync(scratch, identity, check, clock);
        NoticeSelection(check);
        // Lane 1211-revoke r5b: the handshake's outcome codes, retry binding and offer window, in the same lane run.
        await PairingHandshakeChecks.RunAsync(scratch, identity, check);
        await StopTwiceAsync(scratch, identity, check, clock);
    }

    // r5d (independent review): the pairing check loop stops once; disposing a started federation twice, and then the node
    // (a third time), is quiet.
    private static async Task StopTwiceAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check, TestClock clock)
    {
        // No await using: a failing cleanup while the check's own exception unwinds would replace it. The node's own dispose
        // (the federation's third stop) is made and recorded here instead.
        var a = await Node.Create(Path.Combine(scratch, "revoke-stop-twice"), clock, identity);
        var failures = new List<string>();
        for (int stop = 1; stop <= 2; stop++)
        {
            try { await a.Federation.DisposeAsync(); }
            catch (Exception error) when (error is not OutOfMemoryException) { failures.Add(stop + ": " + error.GetType().Name); }
        }
        try { await a.DisposeAsync(); }
        catch (Exception error) when (error is not OutOfMemoryException) { failures.Add("node: " + error.GetType().Name); }
        check(failures.Count == 0, "REVOKE_STOP_TWICE_QUIET: disposing a started federation twice, then its node, is quiet (" + string.Join(", ", failures) + ")");
    }

    // Design r3 (J's finding 4): only a 403 or a valid directory from the pinned broker changes what is shown. A 500 and an
    // invalid body after a refusal keep the refusal; a valid directory then clears it.
    private static async Task ClassificationAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check, TestClock clock)
    {
        await using var a = await Node.Create(Path.Combine(scratch, "revoke-class-a"), clock, identity);
        await using var b = await Node.Create(Path.Combine(scratch, "revoke-class-b"), clock, identity);
        Guid idA = a.Store.BrokerId, idB = b.Store.BrokerId;
        await Pair(a, b);
        PeerTrust aOnB = b.Store.Peers().Single();
        b.Federation.RevokePeer(idA);
        async Task Read() { try { await a.Federation.GetDirectoryAsync(a.Store.Peers().Single(), default); } catch (Exception error) when (error is HttpRequestException or InvalidDataException or System.Text.Json.JsonException or BrokerException) { } }
        bool Refused() => a.Federation.PairingNotices.Any(n => n.Kind == PairingNoticeView.RefusedByPeer && n.BrokerId == idB);
        await Read();
        bool refused = Refused();
        b.Pairing.InterceptDirectory = async c => { c.Response.StatusCode = 500; await c.Response.CompleteAsync(); return true; };
        await Read();
        bool keptAfterError = Refused();
        b.Pairing.InterceptDirectory = async c =>
        { c.Response.StatusCode = 200; c.Response.ContentType = "application/json"; await c.Response.WriteAsync("{\"sessions\":7}"); return true; };
        await Read();
        bool keptAfterMalformed = Refused();
        // Well-formed, so it reaches the validity check, but for another broker.
        b.Pairing.InterceptDirectory = async c =>
        {
            c.Response.StatusCode = 200; c.Response.ContentType = "application/json";
            await c.Response.WriteAsync("{\"brokerId\":\"" + Guid.NewGuid() + "\",\"sessions\":[]}"); return true;
        };
        await Read();
        bool keptAfterInvalid = keptAfterMalformed && Refused();
        b.Pairing.InterceptDirectory = null;
        b.Store.AuthorizePeer(aOnB);
        await Read();
        check(refused && keptAfterError && keptAfterInvalid && !Refused() && a.Store.Peers().Count == 1,
            "REVOKE_CLASSIFICATION_DEFINITIVE_ONLY: a refusal stays across a 500 and an invalid body, and only a valid directory from that broker clears it");
    }

    // Design r3 (J's finding 4): an attempt counts when it starts, so brokers that never answer age forward and cannot keep a
    // fifth from being read. Five silent brokers: four on the first pass, the fifth on the next, none twice.
    private static async Task SilentFairnessAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check, TestClock clock)
    {
        await using var a = await Node.Create(Path.Combine(scratch, "revoke-silent-a"), clock, identity);
        var peers = new List<Node>();
        try
        {
            for (int i = 0; i < 5; i++)
            {
                var peer = await Node.Create(Path.Combine(scratch, "revoke-silent-" + i), clock, identity);
                peers.Add(peer);
                await Pair(a, peer);
                peer.Pairing.InterceptDirectory = async c =>
                { await Task.Delay(TimeSpan.FromSeconds(8), c.RequestAborted).ContinueWith(_ => { }); return true; };
            }
            int[] Counts() => peers.Select(peer => peer.Pairing.DirectoryRequests).ToArray();
            int[] start = Counts();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await a.Federation.CheckPairingsAsync(default);
            var firstPass = watch.Elapsed;
            int[] afterFirst = Counts();
            await a.Federation.CheckPairingsAsync(default);
            int[] afterSecond = Counts();
            check(Enumerable.Range(0, 5).Sum(i => afterFirst[i] - start[i]) == 4 &&
                Enumerable.Range(0, 5).All(i => afterSecond[i] - start[i] == 1) && firstPass < TimeSpan.FromSeconds(7),
                "REVOKE_LOOP_SILENT_FAIR: five brokers that never answer are read four on the first pass (inside its bound) and the fifth on the next, none twice");
        }
        finally { foreach (var peer in peers) await peer.DisposeAsync(); }
    }

    // Design r3 (J's finding 2) through the real federation: a selected revoke that no longer matches the saved pairing (the
    // same brokers paired again, same certificate) removes nothing, cancels no offer and tells nobody; the matching one
    // revokes and cancels that broker's offers as the legacy revoke does.
    private static async Task SelectedStaleAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check, TestClock clock)
    {
        await using var a = await Node.Create(Path.Combine(scratch, "revoke-select-a"), clock, identity);
        await using var b = await Node.Create(Path.Combine(scratch, "revoke-select-b"), clock, identity);
        Guid idA = a.Store.BrokerId, idB = b.Store.BrokerId;
        await Pair(a, b);
        Guid shown = a.Store.PairingToken(a.Store.Peers().Single())!.Value;
        a.Federation.RevokePeer(idB); b.Federation.RevokePeer(idA);
        await Pair(a, b);
        PeerTrust current = a.Store.Peers().Single();
        await a.Federation.RequestPairAsync(b.Advertisement, default);
        int offers = a.Federation.PairingOffers.Count(offer => offer.Peer.BrokerId == idB);
        bool SameSelection(PeerTrust trust) => a.Store.PairingToken(trust) == shown &&
            string.Equals(trust.CertificateSha256, b.Identity.Fingerprint, StringComparison.OrdinalIgnoreCase);
        RevokedPairing? stale = a.Federation.RevokePeerForNotice(idB, SameSelection);
        bool staleKept = stale is null && a.Store.Peers().SingleOrDefault() == current && offers == 1 &&
            a.Federation.PairingOffers.Count(offer => offer.Peer.BrokerId == idB) == 1 && b.Pairing.RevokeRequests == 0;
        Guid now = a.Store.PairingToken(current)!.Value;
        RevokedPairing? selected = a.Federation.RevokePeerForNotice(idB, trust => a.Store.PairingToken(trust) == now);
        check(staleKept && shown != now && selected?.Peer == current && a.Store.Peers().Count == 0 &&
            a.Federation.PairingOffers.All(offer => offer.Peer.BrokerId != idB),
            "REVOKE_SELECTED_STALE_NO_SIDE_EFFECTS: a revoke selected under an earlier pairing of the same brokers removes nothing and keeps the offer; the current one revokes and cancels it");
    }

    // r5 (Codex L's finding 2): the federation keeps current refusals ahead of past revokes at its cap, shown oldest first.
    private static void NoticeSelection(Action<bool, string> check)
    {
        var at = new DateTimeOffset(2026, 12, 11, 18, 0, 0, TimeSpan.Zero);
        var refusal = new PeerPairingNotice(Guid.NewGuid(), "Current", new string('B', 64), PairingNoticeView.RefusedByPeer, at);
        var past = Enumerable.Range(0, 40).Select(i => new PeerPairingNotice(Guid.NewGuid(), "Past " + i, new string('A', 64),
            PairingNoticeView.RevokedByPeer, at.AddMinutes(1 + i))).ToArray();
        PeerPairingNotice[] kept = AgentBroker.Worker.Federation.PeerFederation.SelectPairingNotices([refusal], past, 32);
        check(kept.Length == 32 && kept.Contains(refusal) && kept.Where(n => n != refusal).All(n => n.AtUtc >= at.AddMinutes(10)) &&
            kept.Select(n => n.AtUtc).SequenceEqual(kept.Select(n => n.AtUtc).Order()),
            "REVOKE_NOTICES_REFUSALS_FIRST: at the cap a current refusal is kept and the newest past revokes fill the rest, oldest first");
    }

    // An older read's late 200 never clears a newer read's 403, and a read whose pairing ended here meanwhile is discarded.
    private static async Task SequencingAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check, TestClock clock)
    {
        await using var a = await Node.Create(Path.Combine(scratch, "revoke-seq-a"), clock, identity);
        await using var b = await Node.Create(Path.Combine(scratch, "revoke-seq-b"), clock, identity);
        Guid idA = a.Store.BrokerId, idB = b.Store.BrokerId;
        await Pair(a, b);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int delayed = 0;
        b.Pairing.BeforeResponse = async c =>
        {
            if (c.Request.Path == "/federation/directory" && Interlocked.Exchange(ref delayed, 1) == 0) { held.TrySetResult(); await release.Task; }
        };
        var older = a.Federation.GetDirectoryAsync(a.Store.Peers().Single(), default);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        b.Federation.RevokePeer(idA);
        try { await a.Federation.GetDirectoryAsync(a.Store.Peers().Single(), default); } catch (HttpRequestException) { }
        bool refusedFirst = a.Federation.PairingNotices.Any(n => n.Kind == PairingNoticeView.RefusedByPeer && n.BrokerId == idB);
        release.TrySetResult();
        try { await older.WaitAsync(TimeSpan.FromSeconds(10)); } catch (HttpRequestException) { }
        b.Pairing.BeforeResponse = null;
        check(refusedFirst && a.Federation.PairingNotices.Any(n => n.Kind == PairingNoticeView.RefusedByPeer && n.BrokerId == idB),
            "REVOKE_SEQUENCED: a directory read started before a newer refused read cannot clear that refusal when its 200 arrives late");

        // A local revoke during a probe: the late refusal belongs to a pairing that ended here, so nothing is recorded.
        a.Federation.RevokePeer(idB);
        await Pair(a, b);
        b.Federation.RevokePeer(idA);
        var release2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        b.Pairing.BeforeResponse = async c =>
        {
            if (c.Request.Path == "/federation/directory") { held2.TrySetResult(); await release2.Task; }
        };
        var probe = a.Federation.GetDirectoryAsync(a.Store.Peers().Single(), default);
        await held2.Task.WaitAsync(TimeSpan.FromSeconds(10));
        a.Federation.RevokePeer(idB);
        release2.TrySetResult();
        try { await probe.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception error) when (error is HttpRequestException or BrokerException or UnauthorizedAccessException or InvalidDataException) { }
        b.Pairing.BeforeResponse = null;
        check(a.Federation.PairingNotices.Count == 0,
            "REVOKE_PROBE_DISCARDED_AFTER_LOCAL_REVOKE: a refusal that arrives after this broker revoked that pairing records nothing");
    }

    // The loop runs with discovery off, a manual pairing and an unchanged endpoint.
    private static async Task LoopAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check, TestClock clock)
    {
        await using var a = await Node.Create(Path.Combine(scratch, "revoke-loop-a"), clock, identity,
            pairingCheckPass: TimeSpan.FromMilliseconds(100), pairingCheckInterval: TimeSpan.FromMilliseconds(200));
        await using var b = await Node.Create(Path.Combine(scratch, "revoke-loop-b"), clock, identity);
        await Pair(a, b);
        string endpoint = a.Store.Peers().Single().Endpoint;
        b.Federation.RevokePeer(a.Store.BrokerId);
        bool seen = await Until(() => a.Federation.PairingNotices.Any(n => n.Kind == PairingNoticeView.RefusedByPeer), TimeSpan.FromSeconds(15));
        check(seen && a.Store.Peers().Single().Endpoint == endpoint && a.Store.Peers().Count == 1,
            "REVOKE_LOOP_WITHOUT_DISCOVERY: with discovery off and an unchanged endpoint, the pairing check still finds the refusal by itself and keeps the pairing");
    }

    // Four per pass, the longest-unchecked first, an on-demand read counting as a check; nothing re-read inside the interval.
    private static async Task FairnessAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check, TestClock clock)
    {
        await using var a = await Node.Create(Path.Combine(scratch, "revoke-fair-a"), clock, identity);
        var peers = new List<Node>();
        try
        {
            for (int i = 0; i < 6; i++)
            {
                var peer = await Node.Create(Path.Combine(scratch, "revoke-fair-" + i), clock, identity);
                peers.Add(peer);
                await Pair(a, peer);
            }
            int[] Counts() => peers.Select(peer => peer.Pairing.DirectoryRequests).ToArray();
            int[] start = Counts();
            await a.Federation.CheckPairingsAsync(default);
            int[] afterFirst = Counts();
            await a.Federation.CheckPairingsAsync(default);
            int[] afterSecond = Counts();
            await a.Federation.CheckPairingsAsync(default);
            int[] afterThird = Counts();
            // Saved order is P0..P5. At 50 s, inside every broker's interval, P0, P1 and P2 are read on demand: each read runs
            // and restarts that broker's interval (r5, Codex L). At 65 s P3..P5 are due and P0..P2 are not, so a pass with room
            // for four reads exactly those three. At 135 s all six are due and the four longest unchecked (P0..P2, then one of
            // P3..P5) go first.
            clock.Advance(TimeSpan.FromSeconds(50));
            var saved = a.Store.Peers();
            foreach (var peer in peers.Take(3))
                await a.Federation.GetDirectoryAsync(saved.Single(trust => trust.BrokerId == peer.Store.BrokerId), default);
            int[] afterDemand = Counts();
            clock.Advance(TimeSpan.FromSeconds(15));
            await a.Federation.CheckPairingsAsync(default);
            int[] afterInterval = Counts();
            clock.Advance(TimeSpan.FromSeconds(70));
            await a.Federation.CheckPairingsAsync(default);
            int[] afterAll = Counts();
            int Delta(int[] later, int[] earlier, int i) => later[i] - earlier[i];
            check(Enumerable.Range(0, 6).Sum(i => Delta(afterFirst, start, i)) == 4 &&
                Enumerable.Range(0, 6).Sum(i => Delta(afterSecond, afterFirst, i)) == 2 &&
                Enumerable.Range(0, 6).Sum(i => Delta(afterThird, afterSecond, i)) == 0 &&
                Enumerable.Range(0, 6).All(i => afterSecond[i] - start[i] == 1) &&
                Enumerable.Range(0, 6).All(i => Delta(afterDemand, afterThird, i) == (i < 3 ? 1 : 0)) &&
                Enumerable.Range(0, 6).All(i => Delta(afterInterval, afterDemand, i) == (i < 3 ? 0 : 1)) &&
                Enumerable.Range(0, 3).All(i => Delta(afterAll, afterInterval, i) == 1) &&
                Enumerable.Range(3, 3).Sum(i => Delta(afterAll, afterInterval, i)) == 1,
                "REVOKE_LOOP_FAIR: six saved brokers are read four then two and none again inside the interval; an on-demand read always runs and restarts that broker's interval, so a pass with room skips it, and the longest unchecked go first");
        }
        finally { foreach (var peer in peers) await peer.DisposeAsync(); }
    }

    private static async Task Pair(Node a, Node b)
    {
        await a.Federation.RequestPairAsync(b.Advertisement, default);
        await b.Federation.ApprovePairAsync(b.Federation.PairingOffers.Single().RequestId, default);
        await a.Federation.ApprovePairAsync(a.Federation.PairingOffers.Single().RequestId, default);
    }

    private static async Task<bool> Until(Func<bool> condition, TimeSpan limit)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.Elapsed < limit) { if (condition()) return true; await Task.Delay(50); }
        return condition();
    }
}
