using AgentBroker.Protocol;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

// Lane 1211-revoke (AgentBroker 2.1.0, design r3): Revoke sharing's answers, the pairing token it carries, its one allowed
// fallback to an older worker, and pairing notices in the pane, through the real module Init, pane and ListCard delegates
// with an injected control client.
public sealed partial class AgentBrokerModule
{
    private static void RunRevokeNoticeChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        string cert(char ch) => new(ch, 64);
        var b = new PeerView(Guid.NewGuid(), "Bravo", "https://192.0.2.32:7433/", cert('B'));
        var c = new PeerView(Guid.NewGuid(), "Charlie", "https://192.0.2.33:7433/", cert('C'));
        var x = new PeerView(Guid.NewGuid(), "Xray", "https://192.0.2.34:7433/", cert('F'));
        Guid tokenB = Guid.NewGuid(), tokenC = Guid.NewGuid(), laterB = Guid.NewGuid();
        string bravo = "Bravo (" + b.BrokerId.ToString("N")[..8] + ")";

        // Every answer that reports a committed revoke says "sharing was revoked here" and each outcome has its own text; only
        // notified claims the other side removed anything. r5h (S2): each is the past-tense body of the press's receipt.
        const string RevokedHere = "sharing was revoked here; ";
        string[] codes = [PeerRevokeNotice.Notified, PeerRevokeNotice.NotSupported, PeerRevokeNotice.Refused, PeerRevokeNotice.Mismatch,
            PeerRevokeNotice.Legacy, PeerRevokeNotice.NoAnswer, PeerRevokeNotice.Unreachable, PeerRevokeNotice.TlsFailed, PeerRevokeNotice.Failed,
            "some_future_code"];
        string[] texts = codes.Select(code => RevokeReceiptBody(new(true, PeerRevokeNotice.PeerRevokedPrefix + code))).ToArray();
        string olderWorker = RevokeReceiptBody(new(true, "ok"));
        string failed = RevokeReceiptBody(new(false, "control_request_failed"));
        check(texts.All(text => text.StartsWith(RevokedHere, StringComparison.Ordinal)) &&
            texts.Take(codes.Length - 1).Distinct(StringComparer.Ordinal).Count() == codes.Length - 1 &&
            texts[^1] == texts[^2] &&
            texts.Count(text => text.Contains("confirmed", StringComparison.Ordinal)) == 1 &&
            texts[0] == RevokedHere + "the other PC confirmed it removed this PC." &&
            olderWorker == RevokedHere + "this worker version could not tell the other PC." &&
            texts[4] == RevokedHere + "no verifiable pairing ID was available, so the other PC was not told." &&
            failed == "this PC's broker could not revoke sharing.",
            "REVOKE_NOTICE_TEXTS: every committed revoke says sharing was revoked here, each notice outcome has its own text, only notified claims the other side removed it, an unknown code reads as failed");

        // A stale answer means the worker revoked nothing: it never says sharing was revoked.
        string stale = RevokeReceiptBody(new(true, PeerRevokeNotice.Stale));
        check(stale == "the pairing had changed after it was shown, so nothing was revoked." && !stale.Contains("revoked here", StringComparison.Ordinal),
            "REVOKE_STALE_TEXT: a stale answer says the pairing changed and nothing was revoked, never that sharing was revoked");

        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-revoke-notice-synthetic")));
        host.SettingsFor(Id).Set("enabled", "true");
        var now = new DateTimeOffset(2026, 12, 11, 16, 0, 0, TimeSpan.Zero);
        var empty = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", "https://192.0.2.10:7433/",
            [], [], [], [], new Dictionary<string, string>(), cert('E'));
        var control = new PaneControl();
        var module = new AgentBrokerModule(control, new StatusSupervisor(empty)) { ClientSetup = new(new TestClientCommand()) };
        module.McpNow = () => now;
        void Apply(BrokerSnapshot view, ControlResponse? pairings) =>
            module.ApplyStatus(new(true, false, "standby", view), module.NextObservation(), null, pairings);
        static PairingTokenView Token(PeerView peer, Guid token) => new(peer, token);
        static ControlResponse Answer(Guid broker, PairingTokenView[] pairings, params PairingNoticeView[] notices) =>
            new(true, "ok", Pairings: new(broker, pairings, notices));
        string unconfirmed = NoAnswerReceipt("Revoke for " + bravo, now, now.AddSeconds(30));
        check(unconfirmed == "Revoke for " + bravo + ", pressed " + NoticeTime(now) + ", no answer from this PC's broker by " + NoticeTime(now.AddSeconds(30)) + "." &&
            !unconfirmed.Contains("revoked", StringComparison.Ordinal) && !unconfirmed.Contains("could not", StringComparison.Ordinal),
            "REVOKE_UNCONFIRMED_TEXT: no answer from the broker claims neither a revoke nor a failure");
        try
        {
            module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
            OptionsPane pane = host.OptionsPanes.Single();
            ListCard card = pane.Lists!.Single();
            string PressRevoke(PeerView peer) => PressBrokerAction(pane, RevokeSharingLabel, row => row.Group == PairedGroup &&
                row.Id.Contains(peer.BrokerId.ToString("N"), StringComparison.Ordinal));
            string RevokeRow(PeerView peer) { PressRevoke(peer); return Invoke(card, RevokeSharingLabel); }
            (string Operation, Guid Id, PeerView? Peer)[] SentSince(int start) =>
                control.Requests.Skip(start).Select(request => (request.Operation, request.Id, request.Peer)).ToArray();

            // An older worker answers unknown_control_operation to peer-revoke-notify having done nothing: exactly one
            // fallback to peer-revoke (by broker ID, as before), and the answer claims only the local revoke. The first request
            // carried the armed row's pairing token and its exact broker and certificate.
            var paired = empty with { Paired = [b, c] };
            Apply(paired, Answer(paired.BrokerId, [Token(b, tokenB), Token(c, tokenC)]));
            control.Respond = request => request.Operation == ControlProtocol.PeerRevokeNotifyOperation
                ? new(false, "unknown_control_operation") : new(true, "ok");
            int before = control.Requests.Count;
            string fellBack = RevokeRow(b);
            var sent = SentSince(before);
            check(sent.Length == 2 && sent[0] == (ControlProtocol.PeerRevokeNotifyOperation, tokenB, b) &&
                sent[1] == (ControlProtocol.PeerRevokeOperation, b.BrokerId, null) &&
                fellBack.StartsWith("Revoke for " + bravo + ", pressed ", StringComparison.Ordinal) && fellBack.EndsWith(": " + olderWorker, StringComparison.Ordinal),
                "REVOKE_FALLBACK_UNKNOWN_ONLY: peer-revoke-notify carries the row's token and identity; an older worker's unknown_control_operation falls back to peer-revoke once, and the answer claims only the local revoke");

            // Any other failure (a timeout reads as control_request_failed) is never replayed.
            Apply(paired, Answer(paired.BrokerId, [Token(b, tokenB), Token(c, tokenC)]));
            control.Respond = request => new(false, "control_request_failed");
            before = control.Requests.Count;
            string notReplayed = RevokeRow(c);
            sent = SentSince(before);
            check(sent.Length == 1 && sent[0] == (ControlProtocol.PeerRevokeNotifyOperation, tokenC, c) && notReplayed.EndsWith(": " + failed, StringComparison.Ordinal),
                "REVOKE_NO_REPLAY: a failed or timed-out peer-revoke-notify is reported, never replayed as peer-revoke");

            // With no pairings answer the press knows no token and sends none: never the broker ID or any other guess.
            Apply(paired, null);
            control.Respond = request => new(true, PeerRevokeNotice.Stale);
            before = control.Requests.Count;
            string noToken = RevokeRow(b);
            sent = SentSince(before);
            check(sent.Length == 1 && sent[0] == (ControlProtocol.PeerRevokeNotifyOperation, Guid.Empty, b) && !noToken.StartsWith("Press", StringComparison.Ordinal),
                "REVOKE_TOKEN_ABSENT: with no pairings answer the revoke carries no token (the worker answers stale), never the broker ID or another guess");

            // Design r4 (J's finding 1 on r3): the row carries the token it was rendered with. A re-pair the worker reports
            // after the render, before the first press or between the two presses, is refused at that press: nothing is armed,
            // nothing is sent, and the answer says nothing was revoked.
            Apply(paired, Answer(paired.BrokerId, [Token(b, tokenB), Token(c, tokenC)]));
            control.Respond = request => new(true, PeerRevokeNotice.PeerRevokedPrefix + PeerRevokeNotice.Notified);
            before = control.Requests.Count;
            IReadOnlyList<ListItem> shown = card.LoadItems();
            foreach (var item in shown)
                card.SetChecked(item.Id, item.Group == PairedGroup && item.Id.Contains(b.BrokerId.ToString("N"), StringComparison.Ordinal));
            Apply(paired, Answer(paired.BrokerId, [Token(b, laterB), Token(c, tokenC)]));
            string firstStale = Invoke(card, RevokeSharingLabel);
            string firstAgain = Invoke(card, RevokeSharingLabel);
            Apply(paired, Answer(paired.BrokerId, [Token(b, tokenB), Token(c, tokenC)]));
            string armed = PressRevoke(b);
            Apply(paired, Answer(paired.BrokerId, [Token(b, laterB), Token(c, tokenC)]));
            string secondStale = Invoke(card, RevokeSharingLabel);
            // The stale press disarmed: with the shown pairing current again, the next press only arms.
            Apply(paired, Answer(paired.BrokerId, [Token(b, tokenB), Token(c, tokenC)]));
            string reArmed = Invoke(card, RevokeSharingLabel);
            sent = SentSince(before);
            check(firstStale == RevokeStaleText && firstAgain == RevokeStaleText && armed.StartsWith("Press Revoke sharing again", StringComparison.Ordinal) &&
                secondStale == RevokeStaleText && reArmed.StartsWith("Press Revoke sharing again", StringComparison.Ordinal) && sent.Length == 0,
                "REVOKE_ROW_TOKEN_BOUND: a pairing replaced after the row was rendered is refused at the first press and at the second, with nothing armed or sent");

            // A render after the re-pair gives the row a new Id, so a tick made on the earlier pairing's row does not carry over.
            Apply(paired, Answer(paired.BrokerId, [Token(b, tokenB), Token(c, tokenC)]));
            foreach (var item in card.LoadItems())
                card.SetChecked(item.Id, item.Group == PairedGroup && item.Id.Contains(b.BrokerId.ToString("N"), StringComparison.Ordinal));
            // Positive control: a render with the same pairing keeps the tick.
            bool keptOnSameToken = card.LoadItems().Single(item => item.Group == PairedGroup &&
                item.Id.Contains(b.BrokerId.ToString("N"), StringComparison.Ordinal)).Checked;
            Apply(paired, Answer(paired.BrokerId, [Token(b, laterB), Token(c, tokenC)]));
            IReadOnlyList<ListItem> rerendered = card.LoadItems();
            before = control.Requests.Count;
            string unticked = Invoke(card, RevokeSharingLabel);
            check(keptOnSameToken && rerendered.Count(item => item.Group == PairedGroup) == 2 && rerendered.All(item => !item.Checked) &&
                unticked.StartsWith("Tick one broker under " + PairedGroup + " first.", StringComparison.Ordinal) && control.Requests.Count == before,
                "REVOKE_ROW_TICK_DROPPED: a render after the pairing was replaced drops the tick made on the earlier pairing's row");
            control.Respond = null;

            // Notices: a refusal about Bravo's exact pairing marks its Paired row with its time, and every notice, Charlie's revoke
            // and Xray's with no row at all included, is listed in the Pairing row as a dated event. r5h (S1, L34 point 1): a past
            // revoke marks no row, because it cannot show why a broker is unpaired now.
            PairingNoticeView refusedB = new(b.BrokerId, b.Name, b.CertificateSha256, PairingNoticeView.RefusedByPeer, now, tokenB);
            PairingNoticeView revokedC = new(c.BrokerId, c.Name, c.CertificateSha256, PairingNoticeView.RevokedByPeer, now.AddMinutes(1));
            PairingNoticeView revokedX = new(x.BrokerId, x.Name, x.CertificateSha256, PairingNoticeView.RevokedByPeer, now.AddMinutes(2));
            var listed = empty with { Paired = [b], Discovered = [c] };
            Apply(listed, Answer(listed.BrokerId, [Token(b, tokenB)], refusedB, revokedC, revokedX));
            var rows = card.LoadItems();
            string pairing = module.PairingDisplayText();
            string refusedAt = ", refused this PC at " + NoticeTime(now);
            check(rows.Single(row => row.Group == PairedGroup).Detail.EndsWith(refusedAt, StringComparison.Ordinal) &&
                rows.Single(row => row.Group == DiscoveredGroup).Detail == "not paired" &&
                pairing.Split('\n').Contains(PairingNoticeText(refusedB)) && pairing.Split('\n').Contains(PairingNoticeText(revokedC)) &&
                pairing.Split('\n').Contains(PairingNoticeText(revokedX)) &&
                PairingNoticeText(revokedX).Contains("revoked sharing with this PC at " + NoticeTime(now.AddMinutes(2)), StringComparison.Ordinal) &&
                PairingNoticeText(refusedB) == bravo + " refused this PC's directory access at " + NoticeTime(now) + "." &&
                !PairingNoticeText(refusedB).Contains("revoked sharing with this PC", StringComparison.Ordinal),
                "REVOKE_NOTICES_SHOWN: a refusal marks its exact Paired row with its time, every notice is its own dated line in the Pairing row, a revoke marks no row, and refused never reads as revoked");

            // A refusal observed under an earlier pairing never marks a later pairing with the same broker and certificate,
            // and a row whose token is not reported is never marked.
            Apply(listed, Answer(listed.BrokerId, [Token(b, laterB)], refusedB));
            bool laterPairing = !card.LoadItems().Single(row => row.Group == PairedGroup).Detail.Contains("refused", StringComparison.Ordinal);
            Apply(listed, Answer(listed.BrokerId, [], refusedB));
            check(laterPairing && !card.LoadItems().Single(row => row.Group == PairedGroup).Detail.Contains("refused", StringComparison.Ordinal),
                "REVOKE_REFUSAL_PAIRING_BOUND: a refusal marks the Paired row only under the pairing token it was observed with");

            // A row gets a token only when the pairings read lists the trust exactly as the row shows it: the same broker and
            // certificate under another endpoint (a read made across an endpoint change) give the row none, so the refusal
            // observed under that token does not mark it; listed as shown, it does.
            PairingNoticeView refusedLater = refusedB with { Token = laterB };
            Apply(listed, Answer(listed.BrokerId, [Token(b with { Endpoint = "https://192.0.2.35:7433/" }, laterB)], refusedLater));
            bool movedUnmarked = !card.LoadItems().Single(row => row.Group == PairedGroup).Detail.Contains("refused", StringComparison.Ordinal);
            Apply(listed, Answer(listed.BrokerId, [Token(b with { Name = "Bravo renamed" }, laterB)], refusedLater));
            bool renamedUnmarked = !card.LoadItems().Single(row => row.Group == PairedGroup).Detail.Contains("refused", StringComparison.Ordinal);
            Apply(listed, Answer(listed.BrokerId, [Token(b, laterB)], refusedLater));
            check(movedUnmarked && renamedUnmarked && card.LoadItems().Single(row => row.Group == PairedGroup).Detail.EndsWith(refusedAt, StringComparison.Ordinal),
                "REVOKE_ROW_TOKEN_SNAPSHOT: a Paired row gets a pairing token only when the pairings read lists that trust exactly as the row shows it");

            // The same broker IDs under other certificates inherit nothing.
            Apply(listed, Answer(listed.BrokerId, [Token(b, tokenB)], refusedB with { CertificateSha256 = cert('D') },
                revokedC with { CertificateSha256 = cert('D') }));
            rows = card.LoadItems();
            check(!rows.Single(row => row.Group == PairedGroup).Detail.Contains("refused", StringComparison.Ordinal) &&
                rows.Single(row => row.Group == DiscoveredGroup).Detail == "not paired",
                "REVOKE_NOTICES_IDENTITY: a notice is attributed to a row only by broker ID AND certificate");

            // An answer from another broker identity is discarded whole, and no answer shows no notices.
            Apply(listed, Answer(Guid.NewGuid(), [Token(b, tokenB)], refusedB, revokedC, revokedX));
            bool otherBroker = !module.PairingDisplayText().Contains("revoked sharing with this PC", StringComparison.Ordinal) &&
                !card.LoadItems().Single(row => row.Group == PairedGroup).Detail.Contains("refused", StringComparison.Ordinal);
            Apply(listed, null);
            check(otherBroker && !module.PairingDisplayText().Contains("refused this PC's directory", StringComparison.Ordinal),
                "REVOKE_NOTICES_SCOPED: notices from another broker identity, or no answer, show nothing");

            // Refresh brokers reads the pairings too, after a status that succeeded, so its rebuilt list shows them.
            control.Respond = request => request.Operation == "status" ? new(true, "ok", listed)
                : request.Operation == ControlProtocol.PairingsOperation ? Answer(listed.BrokerId, [Token(b, tokenB)], refusedB)
                : new(true, "ok");
            before = control.Requests.Count;
            string refreshed = Invoke(card, RefreshBrokersLabel);
            string[] operations = control.Requests.Skip(before).Select(request => request.Operation).ToArray();
            check(refreshed == "Broker list refreshed." && operations.SequenceEqual(["status", ControlProtocol.PairingsOperation]) &&
                card.LoadItems().Single(row => row.Group == PairedGroup).Detail.EndsWith(refusedAt, StringComparison.Ordinal),
                "REVOKE_REFRESH_READS_PAIRINGS: Refresh brokers reads the pairings after its status, and the list it rebuilds shows them");

            // A worker without the pairings read (or a failed read) costs only the tokens and notices: the status it just
            // applied and the module status stay, and the refusal the previous read showed is not kept (r5, Codex L's finding 1).
            control.Respond = request => request.Operation == "status" ? new(true, "ok", listed)
                : new(false, "unknown_control_operation");
            string refreshedOld = Invoke(card, RefreshBrokersLabel);
            check(refreshedOld == "Broker list refreshed." && module.snapshot is not null &&
                !module.status.Contains("could not apply", StringComparison.Ordinal) && !module.status.StartsWith("Worker unavailable", StringComparison.Ordinal) &&
                !card.LoadItems().Single(row => row.Group == PairedGroup).Detail.Contains("refused", StringComparison.Ordinal),
                "REVOKE_REFRESH_PAIRINGS_QUIET: a failed pairings read keeps the applied status and module status, and shows no notices");

            // A Refresh brokers read that arrives after a newer status was applied (a poll in between) never replaces that
            // status's own answer.
            ControlResponse newer = Answer(listed.BrokerId, [Token(b, tokenB)], refusedB);
            control.Respond = request => request.Operation == "status" ? new(true, "ok", listed)
                : request.Operation == ControlProtocol.PairingsOperation
                    ? (module.ApplyStatus(new(true, false, "standby", listed), module.NextObservation(), null, newer) ? Answer(listed.BrokerId, [Token(b, tokenB)]) : Answer(listed.BrokerId, [Token(b, tokenB)]))
                    : new(true, "ok");
            string refreshedLate = Invoke(card, RefreshBrokersLabel);
            check(refreshedLate == "Broker list refreshed." &&
                card.LoadItems().Single(row => row.Group == PairedGroup).Detail.EndsWith(refusedAt, StringComparison.Ordinal),
                "REVOKE_REFRESH_ORDERED: a pairings answer that arrives after a newer status was applied does not replace that status's answer");

            // r5c (Codex L, gh372): Refresh brokers' own status loses to a newer poll that shows a refusal (the poll is applied
            // while the status reply is still on its way). That status is dropped, so its press reads no pairings: neither a
            // failed nor an empty answer can change the newer poll's row, and the module keeps the newer poll's snapshot.
            var droppedView = listed with { Discovered = [] };
            var keptNewer = new List<string>();
            foreach (ControlResponse lateAnswer in new[] { new ControlResponse(false, "unknown_control_operation"), Answer(listed.BrokerId, [Token(b, tokenB)]) })
            {
                control.Respond = request =>
                {
                    if (request.Operation == "status")
                    {
                        module.ApplyStatus(new(true, false, "standby", listed), module.NextObservation(), null, Answer(listed.BrokerId, [Token(b, tokenB)], refusedB));
                        return new(true, "ok", droppedView);
                    }
                    return request.Operation == ControlProtocol.PairingsOperation ? lateAnswer : new(true, "ok");
                };
                before = control.Requests.Count;
                string refreshedDropped = Invoke(card, RefreshBrokersLabel);
                string[] sentOperations = control.Requests.Skip(before).Select(request => request.Operation).ToArray();
                bool rowKept = card.LoadItems().Single(row => row.Group == PairedGroup).Detail.EndsWith(refusedAt, StringComparison.Ordinal);
                if (refreshedDropped == "Broker list refreshed." && sentOperations.SequenceEqual(["status"]) && module.snapshot == listed && rowKept)
                    keptNewer.Add(lateAnswer.Code);
            }
            control.Respond = null;
            check(keptNewer.Count == 2,
                "REVOKE_REFRESH_REJECTED_STATUS_KEEPS_NEWER: a Refresh brokers status that lost to a newer poll reads no pairings, so a failed or empty answer never changes the newer poll's refusal or snapshot (" +
                string.Join(", ", keptNewer) + ")");

            // A current refusal is shown even behind a full list of past revokes (r5, Codex L's finding 2).
            var history = Enumerable.Range(0, 32).Select(i => new PairingNoticeView(Guid.NewGuid(), "Past " + i, cert('A'),
                PairingNoticeView.RevokedByPeer, now.AddMinutes(10 + i))).ToArray();
            Apply(listed, Answer(listed.BrokerId, [Token(b, tokenB)], [.. history, refusedB]));
            check(module.PairingDisplayText().Split('\n').Contains(PairingNoticeText(refusedB)) &&
                card.LoadItems().Single(row => row.Group == PairedGroup).Detail.EndsWith(refusedAt, StringComparison.Ordinal),
                "REVOKE_NOTICES_REFUSALS_FIRST: a current refusal is kept ahead of 32 past revokes in the pane");

            // No answer at all to the revoke (the pipe failed after the request) claims nothing and is not replayed.
            Apply(paired, Answer(paired.BrokerId, [Token(b, tokenB), Token(c, tokenC)]));
            control.Respond = request => request.Operation == ControlProtocol.PeerRevokeNotifyOperation
                ? throw new IOException("synthetic lost pipe") : new(true, "ok");
            before = control.Requests.Count;
            string lost = RevokeRow(b);
            sent = SentSince(before);
            // The exact text is REVOKE_UNCONFIRMED_TEXT's; here: sent once, never replayed, and no claim that anything was revoked.
            check(!lost.Contains("revoked here", StringComparison.Ordinal) && lost.Contains(", no answer from this PC's broker by ", StringComparison.Ordinal) &&
                lost != RevokeStaleText && sent.Length == 1 &&
                sent[0].Operation == ControlProtocol.PeerRevokeNotifyOperation,
                "REVOKE_UNCONFIRMED_PRESS: a revoke whose answer is lost is sent once, never replayed, and claims no revoke");
            control.Respond = null;
        }
        finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
    }
}
