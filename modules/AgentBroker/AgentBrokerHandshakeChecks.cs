using AgentBroker.Protocol;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

// Lane 1211-revoke r5b (design rev 3, H1 to H4 and H6): what the pane says about each side of the pairing handshake, through
// the real module Init, pane and ListCard delegates with an injected control client and clock. The worker's outcome codes are
// decided by the real federation (tests/AgentBroker.Network.Tests, PairingHandshakeChecks); here each code's text is checked.
public sealed partial class AgentBrokerModule
{
    private static void RunHandshakeChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-handshake-synthetic")));
        host.SettingsFor(Id).Set("enabled", "true");
        string cert(char ch) => new(ch, 64);
        var x = new PeerView(Guid.NewGuid(), "Xray", "https://192.0.2.51:7433/", cert('A'));
        var y = new PeerView(Guid.NewGuid(), "Yankee", "https://192.0.2.52:7433/", cert('B'));
        var now = new DateTimeOffset(2026, 12, 11, 21, 7, 0, TimeSpan.Zero);
        const string codeX = "01234567 89ABCDEF FEDCBA98 76543210", codeY = "AAAAAAAA BBBBBBBB CCCCCCCC DDDDDDDD";
        var offerX = new PairingView(Guid.NewGuid(), x, codeX, now.AddMinutes(4), false, RemoteApproved: true);
        var offerY = new PairingView(Guid.NewGuid(), y, codeY, now.AddMinutes(3), false);
        var empty = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", "https://192.0.2.10:7433/",
            [], [], [], [], new Dictionary<string, string>(), cert('E'));
        var control = new PaneControl();
        var module = new AgentBrokerModule(control, new StatusSupervisor(empty)) { ClientSetup = new(new TestClientCommand()) };
        module.McpNow = () => now;
        void Apply(BrokerSnapshot view) => module.ApplyStatus(new(true, false, "standby", view));
        try
        {
            module.Init(host); Pump(() => module.snapshot is not null, dispatcher);
            OptionsPane pane = host.OptionsPanes.Single();
            ListCard card = pane.Lists!.Single();
            string Status() => pane.Load()["pairingStatus"];
            string Approve(PairingView offer, ControlResponse answer)
            {
                control.Respond = null; control.Response = answer;
                return PressBrokerAction(pane, ApprovePairingLabel, row => row.Id.Contains(offer.RequestId.ToString("N"), StringComparison.Ordinal));
            }

            // H1: two offers, one approved by the other broker. Its line keeps its peer and deadline together, carries no code
            // prefix, and it is not counted again in the generic waiting sentence; the other offer is.
            Apply(empty with { PairingOffers = [offerX, offerY] });
            string offers = module.PendingOfferText();
            string xLine = BrokerRowName(x) + " approved. Compare the full code under Awaiting approval on both PCs, then press " +
                ApprovePairingLabel + " here before " + NoticeTime(offerX.ExpiresAt) + ".";
            IReadOnlyList<ListItem> rows = card.LoadItems();
            // r5d (Codex L, finding 4): six offers the other brokers approved; every one is named with its deadline, none dropped.
            PeerView[] six = Enumerable.Range(0, 6).Select(i => new PeerView(Guid.NewGuid(), "Remote" + i, "https://192.0.2." + (60 + i) + ":7433/",
                new string((char)('A' + i), 64))).ToArray();
            Apply(empty with { PairingOffers = six.Select((peer, i) => new PairingView(Guid.NewGuid(), peer, codeY, now.AddMinutes(1 + i), false, RemoteApproved: true)).ToArray() });
            string sixText = module.PendingOfferText();
            bool allSix = six.Select((peer, i) => peer.Name + " (" + ShortBrokerId(peer.BrokerId)).All(name => sixText.Contains(name, StringComparison.Ordinal)) &&
                six.Select((peer, i) => NoticeTime(now.AddMinutes(1 + i))).All(time => sixText.Contains(time, StringComparison.Ordinal));
            check(allSix && offers.Contains(xLine, StringComparison.Ordinal) && !offers.Contains(BrokerRowName(y) + " approved", StringComparison.Ordinal) &&
                offers.Contains("Pairing request waiting from Yankee (", StringComparison.Ordinal) &&
                !offers.Contains("Xray (" + ShortBrokerId(x.BrokerId) + ", until", StringComparison.Ordinal) &&
                !offers.Contains(codeX, StringComparison.Ordinal) &&
                rows.Single(row => row.Id.Contains(offerX.RequestId.ToString("N"), StringComparison.Ordinal)).Detail == codeX,
                "PAIRING_REMOTE_APPROVAL_SHOWN: the offer the other broker approved gets its own line with its peer and local deadline, no code prefix, and is not counted again; the other offer stays in the generic sentence; a fifth and sixth are named too: " + offers + " / " + sixText);

            // H2: each approve result says what its own answer established. A snapshot that lists the broker as paired (a stale
            // trust the other side may never have learned was revoked) never earns "sharing has started".
            var pairedX = empty with { Paired = [x], PairingOffers = [offerX] };
            Apply(pairedX);
            string bilateral = Approve(offerX, new(true, PairApproveOutcome.Paired, empty with { Paired = [x] }));
            Apply(pairedX);
            string local = Approve(offerX, new(true, PairApproveOutcome.PairedLocal, empty with { Paired = [x] }));
            Apply(pairedX);
            string older = Approve(offerX, new(true, "ok", pairedX));
            Apply(pairedX);
            string waiting = Approve(offerX, new(true, PairApproveOutcome.ApprovedWaiting, pairedX with { PairingOffers = [offerX with { LocalApproved = true }] }));
            check(bilateral.Contains(codeX, StringComparison.Ordinal) && bilateral.Contains(PairingCompleteSentence, StringComparison.Ordinal) &&
                local.Contains("Both approvals were received. Pairing saved on this PC; check that " + BrokerRowName(x) + " lists it too.", StringComparison.Ordinal) &&
                older.Contains("Approval sent. If " + BrokerRowName(x) + " also approved, the pairing appears under Paired; check both PCs.", StringComparison.Ordinal) &&
                waiting.Contains("Approved here. Waiting for " + BrokerRowName(x) + " to approve before " + NoticeTime(offerX.ExpiresAt) + ".", StringComparison.Ordinal) &&
                new[] { local, older, waiting }.All(text => !text.Contains(PairingCompleteSentence, StringComparison.Ordinal)),
                "PAIRING_COMPLETION_THIS_OFFER: only a paired answer says sharing has started; paired_local, an older worker's ok and approved_waiting say what they know, even while the broker is listed as paired");

            // H3: no answer from this PC's own broker claims nothing, in the result and in Pairing.
            Apply(empty with { PairingOffers = [offerY] });
            control.Respond = _ => throw new IOException("synthetic lost control pipe");
            string lostPipe = PressBrokerAction(pane, ApprovePairingLabel, row => row.Group == AwaitingGroup);
            string lostPipeStatus = Status();
            control.Respond = _ => throw new OperationCanceledException("synthetic local timeout");
            string lostTimeout = PressBrokerAction(pane, ApprovePairingLabel, row => row.Group == AwaitingGroup);
            control.Respond = null;
            check(lostPipe == LocalNoAnswerText && lostTimeout == LocalNoAnswerText && lostPipeStatus.Contains(LocalNoAnswerText, StringComparison.Ordinal) &&
                !lostPipeStatus.Contains("Sending this workstation", StringComparison.Ordinal),
                "PAIRING_LOCAL_NO_ANSWER_CLAIMS_NOTHING: a lost answer from this PC's own broker says only that it did not answer: " + lostPipe);

            // H3: the retry text names its own offer and deadline, and goes when that offer is replaced, completes or is cancelled;
            // another identity's offer leaves it alone.
            string retryY = BrokerRowName(y) + " did not answer. If the offer is still under Awaiting approval, press " + ApprovePairingLabel +
                " again before " + NoticeTime(offerY.ExpiresAt) + "; a retry can complete it if " + BrokerRowName(y) + " still holds it.";
            Apply(empty with { PairingOffers = [offerY] });
            string noAnswer = Approve(offerY, new(false, PairApproveOutcome.NoAnswer));
            Apply(empty with { PairingOffers = [offerY, offerX] });
            bool keptBesideOther = Status().Contains(retryY, StringComparison.Ordinal);
            var replacement = offerY with { RequestId = Guid.NewGuid(), VerificationCode = codeX };
            Apply(empty with { PairingOffers = [replacement] });
            bool droppedOnReplace = !Status().Contains("did not answer", StringComparison.Ordinal);
            Approve(replacement, new(false, PairApproveOutcome.NoAnswer));
            bool shownAgain = Status().Contains("did not answer", StringComparison.Ordinal);
            Apply(empty);
            bool droppedOnComplete = !Status().Contains("did not answer", StringComparison.Ordinal);
            Apply(empty with { PairingOffers = [offerY] });
            Approve(offerY, new(false, PairApproveOutcome.NoAnswer));
            // r5d (Codex L, finding 3): a failed cancel leaves the offer, so its advice stays; a cancel that worked retires it.
            control.Respond = null; control.Response = new(false, "control_request_failed");
            int rejectsBefore = control.Requests.Count(request => request.Operation == "pair-reject");
            PressBrokerAction(pane, CancelPairingLabel, row => row.Group == AwaitingGroup);
            bool keptOnFailedCancel = control.Requests.Count(request => request.Operation == "pair-reject") == rejectsBefore + 1 &&
                Status().Contains("did not answer", StringComparison.Ordinal);
            control.Response = new(true, "ok", empty);
            PressBrokerAction(pane, CancelPairingLabel, row => row.Group == AwaitingGroup);
            bool droppedOnCancel = keptOnFailedCancel && control.Requests.Count(request => request.Operation == "pair-reject") == rejectsBefore + 2 &&
                !Status().Contains("did not answer", StringComparison.Ordinal);

            // H3: expiry. A press on a row whose offer expired, the worker's offer_expired, and a retry text whose offer passed its
            // deadline all give the expiry guidance.
            Apply(empty with { PairingOffers = [offerY] });
            foreach (var item in card.LoadItems()) card.SetChecked(item.Id, true);
            module.McpNow = () => offerY.ExpiresAt;
            int sent = PairingRequestCount(control);
            string expiredRow = Invoke(card, ApprovePairingLabel);
            bool rowRefused = PairingRequestCount(control) == sent;
            module.McpNow = () => now;
            string expiredAnswer = Approve(offerY, new(false, PairApproveOutcome.OfferExpired));
            Apply(empty with { PairingOffers = [offerY] });
            Approve(offerY, new(false, PairApproveOutcome.NoAnswer));
            module.McpNow = () => offerY.ExpiresAt.AddSeconds(1);
            Apply(empty);
            string afterDeadline = Status();
            // The expiry text stays with its offer, past its deadline, until a new offer for that broker replaces it.
            bool OldOfferText() => Status().Contains(OfferEndedText, StringComparison.Ordinal) || Status().Contains(OfferExpiredText, StringComparison.Ordinal) ||
                Status().Contains("did not answer", StringComparison.Ordinal);
            Apply(empty);
            bool expiredKept = OldOfferText();
            Apply(empty with { PairingOffers = [offerY with { RequestId = Guid.NewGuid(), ExpiresAt = offerY.ExpiresAt.AddMinutes(5) }] });
            bool expiredDroppedOnReplace = expiredKept && !OldOfferText();
            module.McpNow = () => now;
            check(noAnswer == retryY && keptBesideOther && droppedOnReplace && shownAgain && droppedOnComplete && droppedOnCancel && expiredDroppedOnReplace,
                "PAIRING_RETRY_TEXT_BOUND_TO_OFFER: the retry text names its offer's peer and deadline and is dropped once that offer is replaced, completes or is cancelled, never by another broker's offer; the expiry text goes when a new offer replaces it");
            Apply(empty with { PairingOffers = [offerY] });
            string endedAnswer = Approve(offerY, new(false, PairApproveOutcome.OfferEnded));
            check(rowRefused && expiredRow == OfferExpiredText && expiredAnswer == OfferExpiredText && endedAnswer == OfferEndedText &&
                afterDeadline.Contains(OfferEndedText, StringComparison.Ordinal) && !afterDeadline.Contains(OfferExpiredText, StringComparison.Ordinal) &&
                !afterDeadline.Contains("did not answer", StringComparison.Ordinal),
                "PAIRING_OFFER_EXPIRED_GUIDANCE: an expired row and the worker's offer_expired say the offer expired here; offer_ended, and a retry text whose offer is first seen gone after its deadline, say only that it ended (r5d)");

            // r5d (Codex L, finding 1): this PC's save failure and the other broker's are their own texts, each to retry, never
            // a missing answer or a claim that sharing started.
            Apply(empty with { PairingOffers = [offerY] });
            string saveFailed = Approve(offerY, new(false, PairApproveOutcome.SaveFailed));
            Apply(empty with { PairingOffers = [offerY] });
            string peerSaveFailed = Approve(offerY, new(false, PairApproveOutcome.PeerSaveFailed));
            check(saveFailed == "Both approvals were received, but this PC could not save the pairing. Press " + ApprovePairingLabel + " again before " +
                    NoticeTime(offerY.ExpiresAt) + " to retry saving." &&
                peerSaveFailed == BrokerRowName(y) + " received both approvals but could not save the pairing there. Press " + ApprovePairingLabel +
                    " again before " + NoticeTime(offerY.ExpiresAt) + " to retry.",
                "PAIRING_SAVE_FAILED_GUIDANCE: a save failure here or on the other broker says both approvals arrived, which PC could not save, and to approve again before the deadline");

            // r5d (Codex L, finding 2): a text that says the pairing was saved lives only while that pairing is saved. Paired one
            // second before the deadline, the first poll after the deadline still lists the pairing; after a revoke the next
            // snapshot has none, and the text goes. A stale tray approval of an offer never listed leaves no text behind either.
            var lastSecond = offerX with { RequestId = Guid.NewGuid(), ExpiresAt = now.AddSeconds(1), RemoteApproved = false };
            Apply(empty with { PairingOffers = [lastSecond] });
            Approve(lastSecond, new(true, PairApproveOutcome.Paired, empty with { Paired = [x] }));
            module.McpNow = () => now.AddSeconds(2);
            Apply(empty with { Paired = [x] });
            bool keptWhileSaved = Status().Contains(PairingCompleteSentence, StringComparison.Ordinal);
            Apply(empty);
            bool goneAfterRevoke = !Status().Contains(PairingCompleteSentence, StringComparison.Ordinal);
            module.McpNow = () => now;
            control.Respond = null; control.Response = new(false, PairApproveOutcome.NoAnswer);
            module.SendAsync(new("pair-approve", Guid.NewGuid())).GetAwaiter().GetResult();
            bool staleShown = Status().Contains("did not answer", StringComparison.Ordinal);
            Apply(empty);
            bool staleGone = !Status().Contains("did not answer", StringComparison.Ordinal);
            check(keptWhileSaved && goneAfterRevoke && staleShown && staleGone,
                "PAIRING_TEXT_RETIRED: a text that the pairing was saved goes once the snapshot no longer lists that pairing, whatever the deadline, and a text about an offer never listed goes at the next snapshot (" +
                keptWhileSaved + " " + goneAfterRevoke + " " + staleShown + " " + staleGone + ")");

            // H4: the invitation refusal for an identity paired here names the route to revoke here, and first how to get the
            // Paired row back while an offer for the same identity is current (and hides it).
            PairingPeerIdentity identityX = PairingIdentity(x)!.Value;
            string plain = InvitationAlreadyPairedText(empty with { Paired = [x] }, identityX, now);
            string withOffer = InvitationAlreadyPairedText(empty with { Paired = [x], PairingOffers = [offerX] }, identityX, now);
            string withExpired = InvitationAlreadyPairedText(empty with { Paired = [x], PairingOffers = [offerX] }, identityX, offerX.ExpiresAt);
            check(plain == InvitationAlreadyPaired + " " + InvitationRevokeRoute &&
                withOffer == InvitationAlreadyPaired + " " + InvitationOfferFirst + " " + InvitationRevokeRoute && withExpired == plain,
                "INVITATION_ALREADY_PAIRED_ROUTE: an already-paired invitation says to revoke here if the other PC no longer lists this one, and first to cancel or let expire a current offer that hides the Paired row");

            // H6: a press that finds no ticked row adds counts only: the list's age and renders, ticks and unticks received since
            // that render, and restarts since.
            Apply(empty with { Discovered = [y] });
            IReadOnlyList<ListItem> shown = card.LoadItems();
            card.SetChecked(shown.Single().Id, true);
            card.SetChecked(shown.Single().Id, false);
            module.McpNow = () => now.AddSeconds(130);
            string noTick = Invoke(card, RequestPairingLabel);
            module.McpNow = () => now;
            // r5d (Codex L): the render count is read from two refusals with two renders between them, never from the module field.
            static int Renders(string refusal) => System.Text.RegularExpressions.Regex.Match(refusal, @"; renders: (\d+);") is { Success: true } m
                ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : -1;
            card.LoadItems(); card.LoadItems();
            string afterTwoRenders = Invoke(card, RequestPairingLabel);
            bool renderDelta = Renders(noTick) >= 1 && Renders(afterTwoRenders) == Renders(noTick) + 2 &&
                afterTwoRenders.EndsWith("; ticks received since: 0; unticks received since: 0; restarts since: 0)", StringComparison.Ordinal);
            module.Restart();
            Pump(() => module.snapshot is not null, dispatcher);
            card.SetChecked(shown.Single().Id, true);
            card.SetChecked(shown.Single().Id, false);
            string afterReset = Invoke(card, RequestPairingLabel);
            check(renderDelta && System.Text.RegularExpressions.Regex.IsMatch(noTick, "^Tick one broker under " + DiscoveredGroup +
                    @" first\. \(list shown 2 minutes ago; renders: \d+; ticks received since: 1; unticks received since: 1; restarts since: 0\)$") &&
                afterReset.StartsWith(BrokerListResetText + " (", StringComparison.Ordinal) &&
                afterReset.EndsWith("; ticks received since: 1; unticks received since: 1; restarts since: 1)", StringComparison.Ordinal),
                "BROKER_TICK_REFUSAL_COUNTS: a press with no ticked row quotes the list's age and the counts of renders, ticks, unticks and restarts since it was shown: " + noTick);
        }
        finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
    }
}
