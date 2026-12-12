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
            // r5d (Codex L, finding 4) and r5e (Codex L's review of 449c64c2, finding 7, with that review's nine offers 25 seconds
            // apart): every offer the other brokers approved is named beside its own deadline, none counted instead.
            PeerView[] nine = Enumerable.Range(1, 9).Select(i => new PeerView(Guid.NewGuid(), "Desk" + i.ToString("00", System.Globalization.CultureInfo.InvariantCulture),
                "https://192.0.2." + (70 + i) + ":7433/", cert('A'))).ToArray();
            DateTimeOffset Due(int i) => now.AddSeconds((i + 1) * 25);
            Apply(empty with { PairingOffers = nine.Select((peer, i) => new PairingView(Guid.NewGuid(), peer, codeY, Due(i), false, RemoteApproved: true)).ToArray() });
            string nineText = module.PendingOfferText();
            bool allNine = nine.Select((peer, i) => i < 4
                    ? BrokerRowName(peer) + " approved. Compare the full code under Awaiting approval on both PCs, then press " + ApprovePairingLabel + " here before " + NoticeTime(Due(i)) + "."
                    : peer.Name + " (" + ShortBrokerId(peer.BrokerId) + ", until " + NoticeTime(Due(i)) + ")")
                .All(part => nineText.Contains(part, StringComparison.Ordinal)) && !nineText.Contains(" more", StringComparison.Ordinal);
            check(allNine && offers.Contains(xLine, StringComparison.Ordinal) && !offers.Contains(BrokerRowName(y) + " approved", StringComparison.Ordinal) &&
                offers.Contains("Pairing request waiting from Yankee (", StringComparison.Ordinal) &&
                !offers.Contains("Xray (" + ShortBrokerId(x.BrokerId) + ", until", StringComparison.Ordinal) &&
                !offers.Contains(codeX, StringComparison.Ordinal) &&
                rows.Single(row => row.Id.Contains(offerX.RequestId.ToString("N"), StringComparison.Ordinal)).Detail == codeX,
                "PAIRING_REMOTE_APPROVAL_SHOWN: the offer the other broker approved gets its own line with its peer and local deadline, no code prefix, and is not counted again; the other offer stays in the generic sentence; the fifth to ninth are each named with their deadline too: " + offers + " / " + nineText);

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

            // H3: expiry. The worker's offer_expired gives the expiry guidance. r5e (Codex L's review of 449c64c2, findings 3 and 4): a
            // press on a row whose shown deadline passed (checked in PAIRING_DEADLINE_PASSED_ROW below) and a retry text whose offer
            // is first seen gone after its deadline claim no cause and nothing about what was saved.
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
            bool OldOfferText() => Status().Contains(OfferGoneText, StringComparison.Ordinal) || Status().Contains(OfferEndedText, StringComparison.Ordinal) ||
                Status().Contains(OfferExpiredText, StringComparison.Ordinal) || Status().Contains("did not answer", StringComparison.Ordinal);
            Apply(empty);
            bool expiredKept = OldOfferText();
            Apply(empty with { PairingOffers = [offerY with { RequestId = Guid.NewGuid(), ExpiresAt = offerY.ExpiresAt.AddMinutes(5) }] });
            bool expiredDroppedOnReplace = expiredKept && !OldOfferText();
            module.McpNow = () => now;
            check(noAnswer == retryY && keptBesideOther && droppedOnReplace && shownAgain && droppedOnComplete && droppedOnCancel && expiredDroppedOnReplace,
                "PAIRING_RETRY_TEXT_BOUND_TO_OFFER: the retry text names its offer's peer and deadline and is dropped once that offer is replaced, completes or is cancelled, never by another broker's offer; the expiry text goes when a new offer replaces it");
            Apply(empty with { PairingOffers = [offerY] });
            string endedAnswer = Approve(offerY, new(false, PairApproveOutcome.OfferEnded));
            check(expiredAnswer == OfferExpiredText && endedAnswer == OfferEndedText &&
                afterDeadline.Contains(OfferGoneText, StringComparison.Ordinal) && !afterDeadline.Contains(OfferExpiredText, StringComparison.Ordinal) &&
                !afterDeadline.Contains("saved nothing", StringComparison.Ordinal) && !afterDeadline.Contains("did not answer", StringComparison.Ordinal),
                "PAIRING_OFFER_EXPIRED_GUIDANCE: the worker's offer_expired says the offer expired here and its offer_ended that this approval saved nothing; a retry text whose offer is first seen gone after its deadline says only that it is no longer waiting (r5e): " + afterDeadline);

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
            // r5e: the display alone would hide it while unlisted; retired, it stays gone when that identity is listed as paired
            // again (a later pairing, and no pairings read to tell the two apart).
            Apply(empty with { Paired = [x] });
            goneAfterRevoke &= !Status().Contains(PairingCompleteSentence, StringComparison.Ordinal);
            module.McpNow = () => now;
            control.Respond = null; control.Response = new(false, PairApproveOutcome.NoAnswer);
            module.SendAsync(new("pair-approve", Guid.NewGuid())).GetAwaiter().GetResult();
            bool staleShown = Status().Contains("did not answer", StringComparison.Ordinal);
            Apply(empty);
            bool staleGone = !Status().Contains("did not answer", StringComparison.Ordinal);
            check(keptWhileSaved && goneAfterRevoke && staleShown && staleGone,
                "PAIRING_TEXT_RETIRED: a text that the pairing was saved goes once the snapshot no longer lists that pairing, whatever the deadline, and a text about an offer never listed goes at the next snapshot (" +
                keptWhileSaved + " " + goneAfterRevoke + " " + staleShown + " " + staleGone + ")");

            // r5e (Codex L's review of 449c64c2): that review's pane schedules (runs\codexl-pane-449c64c2\probe2-input.patch), with
            // each saved pairing's pair id in the pairings read where the worker now reports it beside the token.
            {
                var near = offerX with { RequestId = Guid.NewGuid(), ExpiresAt = now.AddSeconds(1), RemoteApproved = false };
                var waitingNear = empty with { PairingOffers = [near] };
                var saved = empty with { Paired = [x] };
                void Reset()
                {
                    module.McpNow = () => now;
                    control.Pending = null; control.Respond = null; control.Response = new(true, "ok");
                    module.ResetPairingStatus();
                    module.ApplyStatus(new(true, false, "standby", empty), module.NextObservation(), null, null);
                }
                void SavedPoll(Guid token, Guid pairId) => module.ApplyStatus(new(true, false, "standby", saved), module.NextObservation(), null,
                    new(true, "ok", Pairings: new(saved.BrokerId, [new(x, token, pairId)], [])));
                bool HasCompletion(string text) => text.Contains(PairingCompleteSentence, StringComparison.Ordinal);
                string Revoke()
                {
                    control.Respond = null;
                    control.Response = new(true, PeerRevokeNotice.PeerRevokedPrefix + PeerRevokeNotice.Notified, empty);
                    string arm = PressBrokerAction(pane, RevokeSharingLabel, row => row.Group == PairedGroup);
                    return arm + " / " + Invoke(card, RevokeSharingLabel);
                }

                // Finding 2: a tray approval's answer arrives after a newer poll saw the pairing and a confirmed revoke removed it.
                // Then a poll that started while an approval was in flight arrives after its answer, having read before the save.
                Reset();
                Apply(waitingNear);
                var delayed = new TaskCompletionSource<ControlResponse>();
                control.Pending = delayed;
                var approval = module.SendAsync(new("pair-approve", near.RequestId));
                control.Pending = null;
                bool inFlight = !approval.IsCompleted;
                module.McpNow = () => near.ExpiresAt.AddSeconds(1);
                SavedPoll(Guid.NewGuid(), near.RequestId);
                string revoked = Revoke();
                delayed.SetResult(new(true, PairApproveOutcome.Paired, saved));
                Pump(() => approval.IsCompleted, dispatcher);
                string afterLate = Status();
                bool lateHidden = inFlight && revoked.Contains(RevokedHere, StringComparison.Ordinal) && module.snapshot!.Paired.Length == 0 && !HasCompletion(afterLate);
                Reset();
                var held = offerX with { RequestId = Guid.NewGuid(), RemoteApproved = false };
                Apply(empty with { PairingOffers = [held] });
                var delayed2 = new TaskCompletionSource<ControlResponse>();
                control.Pending = delayed2;
                var approval2 = module.SendAsync(new("pair-approve", held.RequestId));
                control.Pending = null;
                long during = module.NextObservation();
                delayed2.SetResult(new(true, PairApproveOutcome.Paired, saved));
                Pump(() => approval2.IsCompleted, dispatcher);
                bool shownAtAnswer = HasCompletion(Status());
                module.ApplyStatus(new(true, false, "standby", empty with { PairingOffers = [held] }), during, null, null);
                bool hiddenBeforeSave = !HasCompletion(Status());
                Apply(saved);
                bool shownWhenListed = HasCompletion(Status());
                check(lateHidden && shownAtAnswer && hiddenBeforeSave && shownWhenListed,
                    "PAIRING_DELAYED_ANSWER_ORDERED: an approval answer older than the status on screen never claims a pairing that status does not list, and a status read before the save neither shows the note nor retires it, so the next status that lists the pairing shows it (" +
                    lateHidden + " " + shownAtAnswer + " " + hiddenBeforeSave + " " + shownWhenListed + "; right after the late answer: " + afterLate + ")");

                // Finding 3: this PC's answer was lost after the worker saved the offer; the first poll after the deadline reports the
                // pairing saved under exactly this request. With no pair id reported nothing claims a save (the offer's own wording
                // after its deadline is PAIRING_OFFER_EXPIRED_GUIDANCE's).
                Reset();
                Apply(waitingNear);
                Guid workerSaved = Guid.Empty;
                control.Respond = request =>
                {
                    if (request.Operation != "pair-approve") return new(true, "ok");
                    workerSaved = request.Id;
                    throw new IOException("synthetic lost response after saving");
                };
                string lost = PressBrokerAction(pane, ApprovePairingLabel, row => row.Group == AwaitingGroup);
                control.Respond = null;
                module.McpNow = () => near.ExpiresAt.AddSeconds(1);
                SavedPoll(Guid.NewGuid(), workerSaved);
                string observed = Status();
                Reset();
                Apply(waitingNear);
                control.Respond = request => request.Operation == "pair-approve" ? throw new IOException("synthetic lost response") : new(true, "ok");
                PressBrokerAction(pane, ApprovePairingLabel, row => row.Group == AwaitingGroup);
                control.Respond = null;
                module.McpNow = () => near.ExpiresAt.AddSeconds(1);
                SavedPoll(Guid.NewGuid(), Guid.Empty);
                string unproven = Status();
                check(lost == LocalNoAnswerText && workerSaved == near.RequestId &&
                    observed.Contains(SavedObservedText(x), StringComparison.Ordinal) && !observed.Contains("saved nothing", StringComparison.Ordinal) &&
                    !observed.Contains(LocalNoAnswerText, StringComparison.Ordinal) &&
                    unproven.Contains("This offer is no longer waiting here", StringComparison.Ordinal) && !unproven.Contains(SavedObservedText(x), StringComparison.Ordinal),
                    "PAIRING_SAVED_OFFER_OBSERVED: once the pairings read reports this exact request saved here the uncertain text gives way to what that shows, and a read without a pair id claims no save: " +
                    observed + " / " + unproven);

                // Finding 4: another control client completed or cancelled the offer before its deadline while this pane kept its
                // list; a press on the old row after the shown deadline sends nothing and claims no cause.
                var rowTexts = new List<string>();
                bool rowsQuiet = true;
                foreach (string elsewhere in new[] { "pair-approve", "pair-reject" })
                {
                    Reset();
                    Apply(waitingNear);
                    IReadOnlyList<ListItem> stale = card.LoadItems();
                    card.SetChecked(stale.Single().Id, true);
                    var otherClient = new PaneControl { Response = elsewhere == "pair-approve" ? new(true, PairApproveOutcome.Paired, saved) : new(true, "ok", empty) };
                    ControlResponse other = otherClient.SendAsync("unused synthetic path", new(elsewhere, near.RequestId), CancellationToken.None).GetAwaiter().GetResult();
                    module.McpNow = () => near.ExpiresAt.AddSeconds(1);
                    int before = PairingRequestCount(control);
                    rowTexts.Add(Invoke(card, ApprovePairingLabel));
                    rowsQuiet &= other.Success && PairingRequestCount(control) == before;
                }
                check(rowRefused && expiredRow == OfferDeadlinePassedText && rowsQuiet && rowTexts.All(text => text == OfferDeadlinePassedText),
                    "PAIRING_DEADLINE_PASSED_ROW: a press on a row whose shown deadline passed sends nothing and says only that, also when another client completed or cancelled the offer; only the worker's answer says it expired (" +
                    expiredRow + " / " + string.Join(" / ", rowTexts) + ")");

                // Finding 5: the same broker and certificate paired again under another request between two polls. A pairings read
                // made after the note that reports another pair id retires it; a read made before the note (which an action's status
                // keeps) does not; with no pair id reported, the note stays bound to the listed identity.
                Reset();
                SavedPoll(Guid.NewGuid(), Guid.NewGuid());
                var again = near with { RequestId = Guid.NewGuid(), ExpiresAt = now.AddMinutes(4) };
                Apply(saved with { PairingOffers = [again] });
                Approve(again, new(true, PairApproveOutcome.Paired, saved));
                Apply(saved);
                bool keptOverOlderRead = HasCompletion(Status());
                Guid ownToken = Guid.NewGuid();
                SavedPoll(ownToken, again.RequestId);
                bool keptOnOwnId = HasCompletion(Status());
                SavedPoll(Guid.NewGuid(), Guid.NewGuid());
                bool retiredOnOtherId = !HasCompletion(Status());
                Reset();
                Apply(waitingNear);
                Approve(near, new(true, PairApproveOutcome.Paired, saved));
                SavedPoll(Guid.NewGuid(), Guid.Empty);
                bool keptWithoutPairId = HasCompletion(Status());
                check(keptOverOlderRead && keptOnOwnId && retiredOnOtherId && keptWithoutPairId,
                    "PAIRING_NEW_PAIR_ID_RETIRES: a saved note goes when a pairings read made after it reports another pair id for that broker and certificate, never on a read made before it, and stays with the listed identity when no pair id is reported (" +
                    keptOverOlderRead + " " + keptOnOwnId + " " + retiredOnOtherId + " " + keptWithoutPairId + ")");

                // Finding 6: a no-answer text, a failed cancel that keeps it, then a cancel that succeeds with its answer arriving just
                // after the offer's deadline.
                Reset();
                Apply(waitingNear);
                string retry = Approve(near, new(false, PairApproveOutcome.NoAnswer));
                control.Respond = null; control.Response = new(false, "control_request_failed");
                string failedCancel = PressBrokerAction(pane, CancelPairingLabel, row => row.Group == AwaitingGroup);
                bool keptOnFailure = Status().Contains(retry, StringComparison.Ordinal);
                control.Respond = _ => { module.McpNow = () => near.ExpiresAt.AddSeconds(1); return new(true, "ok", empty); };
                string cancelled = PressBrokerAction(pane, CancelPairingLabel, row => row.Group == AwaitingGroup);
                control.Respond = null;
                string afterCancel = Status();
                check(retry.Contains("did not answer", StringComparison.Ordinal) && failedCancel.Contains("could not cancel", StringComparison.Ordinal) && keptOnFailure &&
                    cancelled.Contains("Pairing request cancelled", StringComparison.Ordinal) && !afterCancel.Contains(retry, StringComparison.Ordinal) &&
                    !afterCancel.Contains(OfferGoneText, StringComparison.Ordinal) && !afterCancel.Contains("saved nothing", StringComparison.Ordinal),
                    "PAIRING_CANCEL_CLEARS_NOTE: a cancel that succeeded removes its offer's text, also when its answer arrives after the deadline, and a failed cancel keeps it: " +
                    failedCancel + " / " + cancelled + " / " + afterCancel);

                // Findings 1 and 8: this PC's or the other broker's state that could not be read after a failed save, and a pairing
                // record that cannot issue another pairing, each have their own text: no retry advice and no new invitation.
                Reset();
                string Outcome(string code) { Apply(empty with { PairingOffers = [offerY] }); return Approve(offerY, new(false, code)); }
                string who = BrokerRowName(y);
                string localUnknown = Outcome(PairApproveOutcome.LocalStateUnknown), peerUnknown = Outcome(PairApproveOutcome.PeerStateUnknown);
                string localFull = Outcome(PairApproveOutcome.WitnessExhausted), peerFull = Outcome(PairApproveOutcome.PeerWitnessExhausted);
                check(localUnknown == "This PC's broker could not read its own saved state after both approvals, so it cannot tell whether the pairing was saved here; " +
                        who + " may already have saved it. Restart AgentBroker, then check Brokers on both PCs." &&
                    peerUnknown == who + " received both approvals but could not read its own saved state, so it cannot tell whether it saved the pairing. Nothing was saved on this PC. Restart AgentBroker on " +
                        who + ", then check Brokers on both PCs." &&
                    localFull == "This PC's pairing record cannot issue another pairing, so nothing was saved here; " + who + " may have saved it. A new invitation cannot change this. Check Brokers on both PCs." &&
                    peerFull == "The pairing record on " + who + " cannot issue another pairing, so it saved nothing, and nothing was saved here. A new invitation cannot change this. Check Brokers on both PCs.",
                    "PAIRING_STORAGE_GUIDANCE: a state that could not be read after a failed save, here or there, and a pairing record that cannot issue another pairing, here or there, each say which PC and what is known, and send the owner to both PCs, never to a new invitation: " +
                    localUnknown + " / " + peerUnknown + " / " + localFull + " / " + peerFull);
                Reset();
            }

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
