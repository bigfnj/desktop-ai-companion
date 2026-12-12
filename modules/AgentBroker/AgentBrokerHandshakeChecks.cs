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
            // trust the other side may never have learned was revoked) never earns "both workstations approved". r5f (design N2): a
            // saved pairing's result is its past-tense line led by the local time the answer was received (L26).
            var pairedX = empty with { Paired = [x], PairingOffers = [offerX] };
            Apply(pairedX);
            string bilateral = Approve(offerX, new(true, PairApproveOutcome.Paired, empty with { Paired = [x] }));
            Apply(pairedX);
            string local = Approve(offerX, new(true, PairApproveOutcome.PairedLocal, empty with { Paired = [x] }));
            Apply(pairedX);
            string older = Approve(offerX, new(true, "ok", pairedX));
            Apply(pairedX);
            string waiting = Approve(offerX, new(true, PairApproveOutcome.ApprovedWaiting, pairedX with { PairingOffers = [offerX with { LocalApproved = true }] }));
            check(bilateral.StartsWith("Approved code " + codeX + ". Answer received " + NoticeTime(now) + ": both workstations approved the pairing with " + BrokerRowName(x) + ".", StringComparison.Ordinal) &&
                local.StartsWith("Approved code " + codeX + ". Answer received " + NoticeTime(now) + ": this PC saved the pairing with " + BrokerRowName(x) + "; check that " +
                    BrokerRowName(x) + " lists it too.", StringComparison.Ordinal) &&
                older.Contains("Approval sent. If " + BrokerRowName(x) + " also approved, the pairing appears under Paired; check both PCs.", StringComparison.Ordinal) &&
                waiting.Contains("Approved here. Waiting for " + BrokerRowName(x) + " to approve before " + NoticeTime(offerX.ExpiresAt) + ".", StringComparison.Ordinal) &&
                new[] { local, older, waiting }.All(text => !text.Contains("both workstations approved", StringComparison.Ordinal)),
                "PAIRING_COMPLETION_THIS_OFFER: only a paired answer says both workstations approved, in the past tense led by the time the answer was received; paired_local, an older worker's ok and approved_waiting say what they know, even while the broker is listed as paired: " +
                bilateral + " / " + local);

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

            // r5d (Codex L, finding 2): a stale tray approval of an offer never listed leaves no text behind at the next snapshot. r5f
            // (design N2): no text says a pairing is saved now, so the saved-text half of this check is PAIRING_SUCCESS_LINE_RETIRED's.
            control.Respond = null; control.Response = new(false, PairApproveOutcome.NoAnswer);
            module.SendAsync(new("pair-approve", Guid.NewGuid())).GetAwaiter().GetResult();
            bool staleShown = Status().Contains("did not answer", StringComparison.Ordinal);
            Apply(empty);
            bool staleGone = !Status().Contains("did not answer", StringComparison.Ordinal);
            check(staleShown && staleGone,
                "PAIRING_TEXT_RETIRED: a text about an offer never listed goes at the next snapshot (" + staleShown + " " + staleGone + ")");

            // r5f (design N1 to N5, Codex L's review of 12a60a14): that review's pane schedules (runs\codexl-ui-12a60a14: cases.patch,
            // stamp-case.patch, cached-read-case.patch, stale-menu-case.patch) as named checks, adapted where design N2 changed what the
            // pane says. No text claims a pairing is saved or shared now. A success answer, or a save observed under its request, is
            // one past-tense line led by the local time it was received or seen, gone at the next applied status; the Paired list says
            // what is saved.
            {
                var near = offerX with { RequestId = Guid.NewGuid(), ExpiresAt = now.AddSeconds(1), RemoteApproved = false };
                var waitingNear = empty with { PairingOffers = [near] };
                var saved = empty with { Paired = [x] };
                string xName = BrokerRowName(x);
                Guid tokenA = Guid.NewGuid(), tokenB = Guid.NewGuid(), pairB = Guid.NewGuid();
                void Reset()
                {
                    module.McpNow = () => now;
                    control.Pending = null; control.Respond = null; control.Response = new(true, "ok");
                    module.ResetPairingStatus();
                    module.ApplyStatus(new(true, false, "standby", empty), module.NextObservation(), null, null);
                }
                ControlResponse PairAnswer(Guid pairId, Guid token) => new(true, "ok", Pairings: new(saved.BrokerId, [new(x, token, pairId)], []));
                void SavedPoll(Guid pairId, Guid token) =>
                    module.ApplyStatus(new(true, false, "standby", saved), module.NextObservation(), null, PairAnswer(pairId, token));
                // The texts of r5e and before that claimed a current pairing, and the Paired list's own line for Xray.
                static bool ClaimsNow(string text) => text.Contains("sharing has started", StringComparison.Ordinal) ||
                    text.Contains("Pairing saved on this PC", StringComparison.Ordinal) || text.Contains("is now saved", StringComparison.Ordinal);
                static bool ListsX(string text) => text.Contains("Paired with Xray. Trust is saved on this PC", StringComparison.Ordinal);
                string Revoke()
                {
                    control.Respond = null;
                    control.Response = new(true, PeerRevokeNotice.PeerRevokedPrefix + PeerRevokeNotice.Notified, empty);
                    string arm = PressBrokerAction(pane, RevokeSharingLabel, row => row.Group == PairedGroup);
                    return arm + " / " + Invoke(card, RevokeSharingLabel);
                }
                string Manual(BrokerSnapshot view, ControlResponse? answer)
                {
                    control.Respond = request => request.Operation == "status" ? new(true, "ok", view)
                        : request.Operation == ControlProtocol.PairingsOperation ? answer ?? throw new IOException("synthetic missing pairings read")
                        : new(true, "ok");
                    return Invoke(card, RefreshBrokersLabel);
                }
                void StartA()
                {
                    Reset();
                    Apply(waitingNear);
                    Approve(near, new(true, PairApproveOutcome.Paired, saved));
                }
                TrayItem OldTrayApprove() => module.BuildTray().Single(item => item.Label.StartsWith("Pairing code ", StringComparison.Ordinal)).BuildChildren!().First();
                string lineA = PairedLine(xName, now);

                // Finding 1: a confirmed A, then Refresh brokers after another client paired the same broker again under B. Its
                // status is held until its pairings read is in, then both are applied as one observation (N5): during the read the
                // pane still has the previous status, and right after it the Refresh's status, the read's token and no line for A.
                StartA();
                string atAnswer = Status();
                var refreshView = saved with { Discovered = [] };
                BrokerSnapshot? duringRead = null;
                control.Respond = request =>
                {
                    if (request.Operation == "status") return new(true, "ok", refreshView);
                    if (request.Operation != ControlProtocol.PairingsOperation) return new(true, "ok");
                    duringRead = module.snapshot;
                    return PairAnswer(pairB, tokenB);
                };
                int beforeFresh = control.Requests.Count;
                string freshResult = Invoke(card, RefreshBrokersLabel);
                string afterFresh = Status();
                string[] freshOperations = control.Requests.Skip(beforeFresh).Select(request => request.Operation).ToArray();
                check(atAnswer.Contains(lineA, StringComparison.Ordinal) && freshResult == "Broker list refreshed." &&
                    freshOperations.SequenceEqual(["status", ControlProtocol.PairingsOperation]) && duringRead is not null &&
                    !ReferenceEquals(duringRead, refreshView) && ReferenceEquals(module.snapshot, refreshView) &&
                    PairingTokenFor(module.snapshot, module.pairingsAnswer, x) == tokenB && ListsX(afterFresh) &&
                    !afterFresh.Contains(lineA, StringComparison.Ordinal) && !ClaimsNow(afterFresh),
                    "MANUAL_FRESH_PAIR_B_IMMEDIATE: Refresh brokers holds its status until its pairings read is in and applies both as one observation, so right after it the pane has that status, that read's token and no line for the earlier pairing (" +
                    (duringRead is not null && !ReferenceEquals(duringRead, refreshView)) + "): " + afterFresh);

                // Finding 1, second input: this PC's answer to A was lost after the worker saved A, and the one Refresh brokers read
                // proves it. Applied with its status (N5), the read that reports this exact request saved here gives way to one
                // past-tense line and no advice, and the list shows the pairing (N1); the next status retires the line, never the list.
                bool ExactLost(bool pastDeadline, out string detail)
                {
                    Reset();
                    Apply(waitingNear);
                    control.Respond = request => request.Operation == "pair-approve" ? throw new IOException("synthetic missing local reply") : new(true, "ok");
                    PressBrokerAction(pane, ApprovePairingLabel, row => row.Group == AwaitingGroup);
                    control.Respond = null;
                    string pressed = Status();
                    DateTimeOffset seen = pastDeadline ? near.ExpiresAt.AddSeconds(1) : now;
                    module.McpNow = () => seen;
                    Manual(saved, PairAnswer(near.RequestId, tokenA));
                    string immediate = Status();
                    Apply(saved);
                    string following = Status();
                    string line = ObservedSaveLine(x, seen);
                    detail = immediate + " / next status: " + following;
                    return pressed.Contains(LocalNoAnswerText, StringComparison.Ordinal) && ListsX(immediate) && immediate.Contains(line, StringComparison.Ordinal) &&
                        !immediate.Contains(LocalNoAnswerText, StringComparison.Ordinal) && !immediate.Contains(OfferGoneText, StringComparison.Ordinal) && !ClaimsNow(immediate) &&
                        ListsX(following) && !following.Contains(line, StringComparison.Ordinal) && !following.Contains(LocalNoAnswerText, StringComparison.Ordinal) &&
                        !following.Contains(OfferGoneText, StringComparison.Ordinal);
                }
                check(ExactLost(true, out string lostAfter),
                    "MANUAL_EXACT_LOST_AFTER_DEADLINE: a lost answer, then Refresh brokers after the deadline whose read reports this exact request saved: one past-tense line, no advice, the list shows it; the next status keeps only the list: " + lostAfter);
                check(ExactLost(false, out string lostBefore),
                    "MANUAL_EXACT_LOST_BEFORE_DEADLINE: the same before the deadline: the save is shown by the Paired list (N1) and one past-tense line, never removed unseen; the next status keeps only the list: " + lostBefore);

                // Finding 2: A's positive answer arrives after a status and pairings read showed B for the same broker. It is history:
                // one past-tense line naming the offer pressed, with the time it was received, beside B's read; the next status, which keeps
                // that read, retires it.
                Reset();
                Apply(waitingNear);
                var heldA = new TaskCompletionSource<ControlResponse>();
                control.Pending = heldA;
                var pendingA = module.SendAsync(new("pair-approve", near.RequestId));
                control.Pending = null;
                SavedPoll(pairB, tokenB);
                DateTimeOffset arrived = now.AddMinutes(2);
                module.McpNow = () => arrived;
                heldA.SetResult(new(true, PairApproveOutcome.Paired, saved));
                Pump(() => pendingA.IsCompleted, dispatcher);
                string afterLateA = Status();
                bool stillB = module.pairingsAnswer?.Pairings?.Pairings.Single().PairingId == pairB && PairingTokenFor(module.snapshot, module.pairingsAnswer, x) == tokenB;
                Apply(saved);
                string afterHeldRead = Status();
                SavedPoll(pairB, tokenB);
                string afterFreshB = Status();
                check(stillB && afterLateA.Contains(PairedLine(xName, arrived), StringComparison.Ordinal) && ListsX(afterLateA) && !ClaimsNow(afterLateA) &&
                    !afterHeldRead.Contains("both workstations approved", StringComparison.Ordinal) && !afterFreshB.Contains("both workstations approved", StringComparison.Ordinal),
                    "DELAYED_A_AFTER_KNOWN_DIFFERENT_B: a late answer for A after B's read is one past-tense line naming A's broker and the time it was received, never a current claim, and the next status retires it: " +
                    afterLateA + " / " + afterHeldRead);

                // Finding 3: a tray item kept from when A was listed, pressed after the read last showed A saved (another client
                // completed it), its answer lost. Neither Refresh brokers whose read is unavailable nor an action's status, which keeps
                // the earlier read, confirms A with that earlier read (N1).
                bool StaleAux(bool refresh, out string detail)
                {
                    Reset();
                    Apply(waitingNear);
                    TrayItem oldApprove = OldTrayApprove();
                    SavedPoll(near.RequestId, tokenA);
                    control.Respond = request => request.Operation == "pair-approve" ? throw new IOException("synthetic old-menu lost reply") : new(true, "ok", saved);
                    oldApprove.Click!();
                    string lostReply = Status();
                    string result = refresh ? Manual(saved, null) : module.SendAsync(new("status")).GetAwaiter().GetResult()?.Code ?? "no answer";
                    string after = Status();
                    detail = result + ": " + after;
                    return lostReply.Contains(LocalNoAnswerText, StringComparison.Ordinal) && ListsX(after) &&
                        !after.Contains("saved under this offer", StringComparison.Ordinal) && !ClaimsNow(after);
                }
                bool staleRefresh = StaleAux(true, out string staleRefreshDetail), staleStatus = StaleAux(false, out string staleStatusDetail);
                check(staleRefresh && staleStatus,
                    "STALE_AUX_CANNOT_CONFIRM_OLD_TRAY_OFFER: an old tray approval whose answer was lost is never confirmed by a pairings read from an earlier observation, through Refresh brokers with no read or an action's status (" +
                    staleRefresh + " " + staleStatus + "): " + staleRefreshDetail + " / " + staleStatusDetail);

                // Finding 4: a tray item kept from when A was listed sends A after A was saved, and its paired_local answer is held
                // until after a confirmed revoke. It is reported as history, a past-tense line for an offer this pane no longer lists,
                // beside a list with no pairing; nothing says a pairing is saved now.
                Reset();
                Apply(waitingNear);
                TrayItem staleApprove = OldTrayApprove();
                SavedPoll(near.RequestId, tokenA);
                var heldConsumed = new TaskCompletionSource<ControlResponse>();
                control.Pending = heldConsumed;
                int beforeStalePress = control.Requests.Count;
                staleApprove.Click!();
                bool staleSent = control.Requests.Skip(beforeStalePress).Single().Id == near.RequestId;
                control.Pending = null;
                string consumedRevoked = Revoke();
                heldConsumed.SetResult(new(true, PairApproveOutcome.PairedLocal, saved));
                dispatcher.Drain();
                string afterConsumed = Status();
                check(staleSent && consumedRevoked.Contains(RevokedHere, StringComparison.Ordinal) && module.snapshot?.Paired.Length == 0 &&
                    afterConsumed.Contains(SavedHereLine("the other PC", now), StringComparison.Ordinal) && !ListsX(afterConsumed) && !ClaimsNow(afterConsumed),
                    "STALE_TRAY_CONSUMED_LOCAL_AFTER_REVOKE: a held paired_local answer to an old tray item, after a confirmed revoke, is one past-tense line beside a list with no pairing: " + afterConsumed);

                // Finding 5: a worker status with no snapshot after a confirmed A shows the unavailable text and nothing computed
                // against the last snapshot.
                StartA();
                string confirmed = Status();
                module.ApplyStatus(new(false, false, "worker_unresponsive", null), module.NextObservation(), null, null);
                string disconnected = Status();
                check(confirmed.Contains(lineA, StringComparison.Ordinal) && ListsX(confirmed) &&
                    disconnected.StartsWith("Paired broker status is unavailable.", StringComparison.Ordinal) && !disconnected.Contains(lineA, StringComparison.Ordinal) &&
                    !ListsX(disconnected) && !ClaimsNow(disconnected),
                    "UNAVAILABLE_STATUS_HIDES_OLD_CONFIRMATION: a status with no snapshot shows the unavailable text and no success line computed before it: " + disconnected);

                // Finding 5 through Refresh brokers whose status fails. Adapted: L's sequence put a poll between the answer and the
                // press, which under N2 already retires the line, so here the press follows the answer with its line and list shown.
                StartA();
                string beforeFailure = Status();
                control.Respond = request => request.Operation == "status" ? new(false, "control_request_failed") : throw new InvalidOperationException("no read after a failed status");
                string failedPress = Invoke(card, RefreshBrokersLabel);
                string afterFailure = Status();
                check(beforeFailure.Contains(lineA, StringComparison.Ordinal) && ListsX(beforeFailure) &&
                    failedPress == "The broker is unavailable. Try again after it reconnects." && module.snapshot is null &&
                    afterFailure.StartsWith("Paired broker status is unavailable.", StringComparison.Ordinal) && !afterFailure.Contains(lineA, StringComparison.Ordinal) &&
                    !ListsX(afterFailure) && !ClaimsNow(afterFailure),
                    "FAILED_MANUAL_STATUS_HIDES_CURRENT_SHARING: Refresh brokers whose status fails shows the unavailable text, with no Paired line and no success line: " + afterFailure);

                // L's stamp control (codexl-ui-12a60a14 REVIEW.md): status, pairings, status. The Refresh read carries the Refresh's own
                // observation, the one applied with it; the action's status after it keeps that read (its token) under that earlier
                // id, so the read no longer counts as made under the status on screen (N1).
                StartA();
                Guid stampPair = Guid.NewGuid(), stampToken = Guid.NewGuid();
                control.Respond = request => request.Operation == "status" ? new(true, "ok", saved) : PairAnswer(stampPair, stampToken);
                int beforeStamp = control.Requests.Count;
                string stampRefresh = Invoke(card, RefreshBrokersLabel);
                bool stampedWithRefresh = module.pairingsObservation == module.lastAppliedObservation;
                long refreshStamp = module.pairingsObservation;
                control.Respond = _ => new(true, "ok", saved);
                ControlResponse? stampStatus = module.SendAsync(new("status")).GetAwaiter().GetResult();
                string[] stampOperations = control.Requests.Skip(beforeStamp).Select(request => request.Operation).ToArray();
                string afterStamp = Status();
                check(stampRefresh == "Broker list refreshed." && stampStatus?.Success == true &&
                    stampOperations.SequenceEqual(["status", ControlProtocol.PairingsOperation, "status"]) && stampedWithRefresh &&
                    module.pairingsObservation == refreshStamp && module.lastAppliedObservation > refreshStamp &&
                    PairingTokenFor(module.snapshot, module.pairingsAnswer, x) == stampToken && stampPair != stampToken &&
                    !afterStamp.Contains(lineA, StringComparison.Ordinal) && !ClaimsNow(afterStamp),
                    "L23_MANUAL_REFRESH_GENERATION_STAMP: status, pairings, status: the Refresh read carries the observation it was applied with, and the action's status after it keeps that read and its token under that earlier id (" +
                    string.Join(",", stampOperations) + " " + stampedWithRefresh + "): " + afterStamp);

                // N2: a success line, in the past tense with its local time, is gone after the next applied status from any source: a
                // poll with its pairings read, Refresh status, Refresh brokers. One that arrives while there is no status is never
                // shown, and the status after it does not bring it back.
                var retiredBy = new List<string>();
                void Retire(string source, Action status)
                {
                    StartA();
                    bool lineShown = Status().Contains(lineA, StringComparison.Ordinal);
                    status();
                    if (lineShown && !Status().Contains("both workstations approved", StringComparison.Ordinal)) retiredBy.Add(source);
                }
                Retire("poll", () => SavedPoll(near.RequestId, tokenA));
                Retire("Refresh status", () => { control.Respond = _ => new(true, "ok", saved); module.RefreshStatusAsync().GetAwaiter().GetResult(); });
                Retire("Refresh brokers", () => Manual(saved, PairAnswer(near.RequestId, tokenA)));
                Reset();
                Apply(waitingNear);
                var heldWhileDown = new TaskCompletionSource<ControlResponse>();
                control.Pending = heldWhileDown;
                var pendingDown = module.SendAsync(new("pair-approve", near.RequestId));
                control.Pending = null;
                module.ApplyStatus(new(false, false, "worker_unresponsive", null), module.NextObservation(), null, null);
                heldWhileDown.SetResult(new(true, PairApproveOutcome.Paired, saved));
                Pump(() => pendingDown.IsCompleted, dispatcher);
                string whileDown = Status();
                Apply(saved);
                string backUp = Status();
                check(retiredBy.SequenceEqual(["poll", "Refresh status", "Refresh brokers"]) &&
                    whileDown.StartsWith("Paired broker status is unavailable.", StringComparison.Ordinal) && !whileDown.Contains("both workstations approved", StringComparison.Ordinal) &&
                    ListsX(backUp) && !backUp.Contains("both workstations approved", StringComparison.Ordinal),
                    "PAIRING_SUCCESS_LINE_RETIRED: a success line goes at the next applied status, from a poll, Refresh status or Refresh brokers, and one that arrives while there is no status is never shown (" +
                    string.Join(", ", retiredBy) + "): " + whileDown + " / " + backUp);

                // N3: an advice text stays bound to its offer and is not shown while the status on screen lists that broker under
                // Paired and no longer lists the offer (the list wins); it shows again once the list no longer does. With no status (a
                // Refresh status that failed), advice gives way to the unavailable text and the restart step, the one part that does not
                // depend on the list.
                Reset();
                Apply(empty with { PairingOffers = [offerY] });
                string retryAdvice = Approve(offerY, new(false, PairApproveOutcome.NoAnswer));
                module.McpNow = () => offerY.ExpiresAt.AddSeconds(1);
                Apply(empty with { Paired = [y] });
                string listWins = Status();
                Apply(empty);
                string unlisted = Status();
                module.McpNow = () => now;
                Apply(empty with { PairingOffers = [offerY] });
                Approve(offerY, new(false, PairApproveOutcome.LocalStateUnknown));
                control.Respond = _ => new(false, "control_request_failed");
                module.RefreshStatusAsync().GetAwaiter().GetResult();
                control.Respond = null;
                string noStatus = Status();
                Apply(empty with { PairingOffers = [offerY] });
                string statusBack = Status();
                const string RestartHere = "This PC's broker could not read its own saved pairing record; restart AgentBroker.";
                check(retryAdvice.Contains("did not answer", StringComparison.Ordinal) && listWins.Contains("Paired with Yankee", StringComparison.Ordinal) &&
                    !listWins.Contains(OfferGoneText, StringComparison.Ordinal) && !listWins.Contains("did not answer", StringComparison.Ordinal) &&
                    unlisted.Contains(OfferGoneText, StringComparison.Ordinal) &&
                    noStatus.StartsWith("Paired broker status is unavailable.", StringComparison.Ordinal) && noStatus.Contains(RestartHere, StringComparison.Ordinal) &&
                    !noStatus.Contains(LocalStateUnknownText, StringComparison.Ordinal) &&
                    statusBack.Contains(LocalStateUnknownText, StringComparison.Ordinal) && !statusBack.Contains(RestartHere, StringComparison.Ordinal),
                    "PAIRING_ADVICE_LIST_WINS: advice is not shown while the list shows that broker paired and the offer gone, shows again when it does not, and with no status gives way to its restart step: " +
                    listWins + " / " + unlisted + " / " + noStatus);

                // N4 (finding 6): approval_local_state_unknown says only that this PC's own pairing record could not be read, and what
                // to do: the worker also answers it for an offer the other PC never approved.
                Reset();
                Apply(empty with { PairingOffers = [offerY] });
                string unreadable = Approve(offerY, new(false, PairApproveOutcome.LocalStateUnknown));
                check(unreadable == "This PC's broker could not read its own saved pairing record, so it cannot tell whether this approval saved anything here. Restart AgentBroker, then check Brokers on both PCs.",
                    "PAIRING_LOCAL_STATE_UNKNOWN_TEXT: an unreadable local pairing record says what could not be read and what to do, and never that both approvals arrived: " + unreadable);

                // r5e finding 3, r5f (N1 and N2): a tray approval of an offer this pane no longer lists, its answer lost after the worker
                // saved it. The next poll's pairings read, made under that poll's own observation, reports this exact request saved
                // here, and that gives way to one past-tense line led by the time it was seen; a read row without a pair id claims no
                // save (L26), not even for a request whose id is empty.
                string TrayLost(PairingView offer, Guid pairId, out string pressed)
                {
                    Reset();
                    Apply(empty with { PairingOffers = [offer] });
                    TrayItem trayApprove = OldTrayApprove();
                    Apply(empty);
                    control.Respond = request => request.Operation == "pair-approve" ? throw new IOException("synthetic lost response after saving") : new(true, "ok");
                    trayApprove.Click!();
                    control.Respond = null;
                    pressed = Status();
                    SavedPoll(pairId, tokenA);
                    return Status();
                }
                string observed = TrayLost(near, near.RequestId, out string observedPress), unproven = TrayLost(near, Guid.Empty, out _),
                    blank = TrayLost(near with { RequestId = Guid.Empty }, Guid.Empty, out _);
                check(observedPress.Contains(LocalNoAnswerText, StringComparison.Ordinal) &&
                    observed.Contains("Seen " + NoticeTime(now) + ": this PC found its pairing with " + xName + " saved under this offer; check that " + xName + " lists it too.", StringComparison.Ordinal) &&
                    !observed.Contains(LocalNoAnswerText, StringComparison.Ordinal) && !observed.Contains("saved nothing", StringComparison.Ordinal) &&
                    new[] { unproven, blank }.All(text => !text.Contains("saved under this offer", StringComparison.Ordinal) && !text.Contains("saved nothing", StringComparison.Ordinal) && !ClaimsNow(text)),
                    "PAIRING_SAVED_OFFER_OBSERVED: a poll whose own pairings read reports this exact request saved here gives way to one past-tense line led by the time it was seen, and a read row without a pair id credits no request, not even one whose id is empty: " +
                    observed + " / " + unproven + " / " + blank);

                // r5e finding 4: another control client completed or cancelled the offer before its deadline while this pane kept its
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

                // r5e finding 6: a no-answer text, a failed cancel that keeps it, then a cancel that succeeds with its answer arriving
                // just after the offer's deadline.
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

                // L26 (Codex L's design check of r5f): a tray approval of A held in flight, a cancel of A that succeeds (the offer
                // gone, no broker paired), then the old no-answer. Before any poll the pane shows no advice for A, because the
                // paired-identity rule never applies there; an approval sent after the cancel, from a tray item kept from before
                // it, still reports its own answer.
                Reset();
                Apply(waitingNear);
                TrayItem inFlight = OldTrayApprove(), sentLater = OldTrayApprove();
                var heldBeforeCancel = new TaskCompletionSource<ControlResponse>();
                control.Pending = heldBeforeCancel;
                inFlight.Click!();
                control.Pending = null;
                string sending = Status();
                control.Respond = _ => new(true, "ok", empty);
                string cancelledInFlight = PressBrokerAction(pane, CancelPairingLabel, row => row.Group == AwaitingGroup);
                control.Respond = null;
                bool cancelledA = control.Requests.Last(request => request.Operation == "pair-reject").Id == near.RequestId &&
                    module.snapshot is { } cancelView && !cancelView.PairingOffers.Any() && !cancelView.Paired.Any();
                heldBeforeCancel.SetResult(new(false, PairApproveOutcome.NoAnswer));
                dispatcher.Drain();
                string afterOldAnswer = Status();
                control.Response = new(false, PairApproveOutcome.OfferEnded);
                sentLater.Click!();
                dispatcher.Drain();
                string afterLaterPress = Status();
                check(sending.Contains("Sending this workstation's confirmation", StringComparison.Ordinal) && cancelledA &&
                    cancelledInFlight.StartsWith("Pairing request cancelled for ", StringComparison.Ordinal) &&
                    cancelledInFlight.EndsWith("No pairing was created.", StringComparison.Ordinal) &&
                    !afterOldAnswer.Contains("did not answer", StringComparison.Ordinal) && !afterOldAnswer.Contains("Sending this workstation", StringComparison.Ordinal) &&
                    afterLaterPress.Contains(OfferEndedText, StringComparison.Ordinal),
                    "PAIRING_CANCEL_BEATS_LATE_ADVICE: the answer to an approval already in flight when a cancel of its request succeeded brings no advice back before the next poll, and an approval sent after the cancel still reports its own answer (" +
                    cancelledA + "): " + afterOldAnswer + " / " + afterLaterPress);

                // L28 (Codex L's review of d13da6a5): every pairing text passes the same current-state filter, and stored advice
                // belongs to the press that produced it. The Approve button is pressed through the list's own action, held while the
                // tray acts (runs\codexl-advice-d13da6a5 fixture.patch).
                Task<string> BeginList(TaskCompletionSource<ControlResponse> hold)
                {
                    foreach (var item in card.LoadItems()) card.SetChecked(item.Id, item.Group == AwaitingGroup);
                    control.Pending = hold;
                    Task<string> pressing = card.Actions.Single(action => action.Label == ApprovePairingLabel).InvokeAsync();
                    control.Pending = null;
                    return pressing;
                }
                string Finish(TaskCompletionSource<ControlResponse> hold, Task<string> pressing, ControlResponse answer)
                {
                    hold.SetResult(answer);
                    Pump(() => pressing.IsCompleted, dispatcher);
                    return pressing.GetAwaiter().GetResult();
                }
                ControlResponse waitingAnswer = new(true, PairApproveOutcome.ApprovedWaiting, empty with { PairingOffers = [near with { LocalApproved = true }] });

                // Finding 2, first input: an approval in flight, a cancel that succeeds, a later press from a tray item kept from
                // before the cancel (its offer_ended shown), then the first approval's held no-answer. The obsolete answer leaves the
                // row as the later press left it. Whether the later press reports at all is PAIRING_CANCEL_BEATS_LATE_ADVICE's.
                Reset();
                Apply(waitingNear);
                TrayItem firstPress = OldTrayApprove(), laterPress = OldTrayApprove();
                var heldFirst = new TaskCompletionSource<ControlResponse>();
                control.Pending = heldFirst;
                firstPress.Click!();
                control.Pending = null;
                control.Respond = _ => new(true, "ok", empty);
                string cancelFirst = PressBrokerAction(pane, CancelPairingLabel, row => row.Group == AwaitingGroup);
                control.Respond = null;
                control.Response = new(false, PairApproveOutcome.OfferEnded);
                laterPress.Click!();
                dispatcher.Drain();
                string laterShown = Status();
                heldFirst.SetResult(new(false, PairApproveOutcome.NoAnswer));
                dispatcher.Drain();
                string afterObsolete = Status();
                check(cancelFirst.StartsWith("Pairing request cancelled for ", StringComparison.Ordinal) && afterObsolete == laterShown &&
                    !afterObsolete.Contains("did not answer", StringComparison.Ordinal),
                    "PAIRING_OBSOLETE_ANSWER_KEEPS_LATER_ADVICE: an answer from an approval sent before a successful cancel, arriving after a later press's answer, leaves the row as that later press left it (later text shown " +
                    laterShown.Contains(OfferEndedText, StringComparison.Ordinal) + "): " + laterShown + " / " + afterObsolete);

                // Finding 2, second input, no cancel: the Approve button's answer is held, a later tray press reports no answer, then
                // the button's older answer arrives, approved_waiting or a failure. The later press's retry advice stays.
                string OlderAnswerLast(ControlResponse older, out string newer)
                {
                    Reset();
                    Apply(waitingNear);
                    var heldOlder = new TaskCompletionSource<ControlResponse>();
                    Task<string> olderButton = BeginList(heldOlder);
                    control.Respond = null;
                    control.Response = new(false, PairApproveOutcome.NoAnswer);
                    OldTrayApprove().Click!();
                    dispatcher.Drain();
                    newer = Status();
                    Finish(heldOlder, olderButton, older);
                    return Status();
                }
                string waitingLast = OlderAnswerLast(waitingAnswer, out string newerRetry);
                string failureLast = OlderAnswerLast(new(false, PairApproveOutcome.OfferExpired), out _);
                check(newerRetry.Contains("did not answer", StringComparison.Ordinal) && waitingLast.Contains("did not answer", StringComparison.Ordinal) &&
                    failureLast.Contains("did not answer", StringComparison.Ordinal) && !failureLast.Contains(OfferExpiredText, StringComparison.Ordinal),
                    "PAIRING_OLDER_ANSWER_KEEPS_NEWER_ADVICE: an older press's approved_waiting or failure, arriving after a later press's no-answer, leaves that later advice in place: " +
                    waitingLast + " / " + failureLast);

                // Finding 3: the Approve button's result is the decision made after the current state is applied, never the raw
                // answer formatted again. A cancel through the tray succeeds while the button's press is in flight.
                string ButtonAfterTrayCancel(ControlResponse answer)
                {
                    Reset();
                    Apply(waitingNear);
                    var held = new TaskCompletionSource<ControlResponse>();
                    Task<string> button = BeginList(held);
                    control.Respond = null;
                    control.Response = new(true, "ok", empty);
                    module.BuildTray().Single(item => item.Label.StartsWith("Pairing code ", StringComparison.Ordinal)).BuildChildren!().Last().Click!();
                    dispatcher.Drain();
                    return Finish(held, button, answer);
                }
                string cancelledWaiting = ButtonAfterTrayCancel(waitingAnswer);
                bool trayCancelled = control.Requests.Last(request => request.Operation == "pair-reject").Id == near.RequestId &&
                    module.snapshot is { } trayCancelView && !trayCancelView.PairingOffers.Any();
                // The same late approved_waiting with no cancel, after a newer status no longer lists the offer.
                Reset();
                Apply(waitingNear);
                var heldGone = new TaskCompletionSource<ControlResponse>();
                Task<string> goneButton = BeginList(heldGone);
                Apply(empty);
                string goneWaiting = Finish(heldGone, goneButton, waitingAnswer);
                check(trayCancelled && cancelledWaiting == ApproveCancelledText && goneWaiting == OfferGoneText &&
                    !cancelledWaiting.Contains("Waiting for", StringComparison.Ordinal) && !goneWaiting.Contains("Waiting for", StringComparison.Ordinal),
                    "PAIRING_BUTTON_LATE_WAITING: a late approved_waiting on the Approve button says waiting only while the status on screen lists the offer: after a successful cancel it says the answer no longer applies, and after a status without the offer only that it is no longer waiting (" +
                    trayCancelled + "): " + cancelledWaiting + " / " + goneWaiting);

                string cancelledRetry = ButtonAfterTrayCancel(new(false, PairApproveOutcome.NoAnswer));
                string retryRow = Status();
                check(cancelledRetry == ApproveCancelledText && !cancelledRetry.Contains("again before", StringComparison.Ordinal) &&
                    !retryRow.Contains("did not answer", StringComparison.Ordinal),
                    "PAIRING_BUTTON_LATE_RETRY: a late no-answer on the Approve button after a successful cancel gives no retry advice for the cancelled offer, on the button or in the row: " +
                    cancelledRetry + " / " + retryRow);

                // Finding 3, unavailable: the status is lost while the button's press is in flight and the answer is
                // approval_local_state_unknown. The button says what the row says: the unavailable text and the restart step.
                Reset();
                Apply(waitingNear);
                var heldDown = new TaskCompletionSource<ControlResponse>();
                Task<string> downButton = BeginList(heldDown);
                control.Respond = null;
                control.Response = new(false, "control_request_failed");
                module.RefreshStatusAsync().GetAwaiter().GetResult();
                string downResult = Finish(heldDown, downButton, new(false, PairApproveOutcome.LocalStateUnknown));
                string downRow = Status();
                check(module.snapshot is null && downResult == downRow && downResult.Contains("unavailable", StringComparison.OrdinalIgnoreCase) &&
                    downResult.Contains("restart AgentBroker", StringComparison.OrdinalIgnoreCase),
                    "PAIRING_BUTTON_UNAVAILABLE_SAME_AS_ROW: with no status the Approve button's result is the Pairing row's text, the unavailable text and the restart step: " +
                    downResult + " / " + downRow);

                // Finding 1: a refusal read with a status that listed Xray, then an action's status from the same broker with no
                // paired peer, which keeps that read under its earlier observation. The refusal is history then: its event and time,
                // never "The pairing remains saved here" beside an empty Paired list.
                Reset();
                PairingNoticeView priorRefusal = new(x.BrokerId, x.Name, x.CertificateSha256, PairingNoticeView.RefusedByPeer, now, tokenA);
                module.ApplyStatus(new(true, false, "standby", saved), module.NextObservation(), null,
                    new ControlResponse(true, "ok", Pairings: new(saved.BrokerId, [new(x, tokenA, near.RequestId)], [priorRefusal])));
                string withRefusal = Status();
                control.Respond = _ => new(true, "ok", empty);
                module.SendAsync(new("status")).GetAwaiter().GetResult();
                control.Respond = null;
                string afterRemoval = Status();
                bool keptOlderRead = module.pairingsAnswer is not null && module.pairingsObservation < module.lastAppliedObservation;
                int pairedRows = card.LoadItems().Count(item => item.Group == PairedGroup);
                string refusedAt = BrokerRowName(x) + " refused this PC's directory access at " + NoticeTime(now) + ".";
                const string SavedClaim = "The pairing remains saved here";
                check(withRefusal.Contains(refusedAt + " " + SavedClaim, StringComparison.Ordinal) && ListsX(withRefusal) && keptOlderRead && pairedRows == 0 &&
                    afterRemoval.Contains(refusedAt, StringComparison.Ordinal) && !afterRemoval.Contains(SavedClaim, StringComparison.Ordinal),
                    "PAIRING_REFUSAL_AFTER_STATUS_ONLY_REMOVAL: a refusal read under an earlier observation is history after an action's status lists no paired peer: its time, never that the pairing remains saved (" +
                    keptOlderRead + " " + pairedRows + "): " + afterRemoval);

                // r5e findings 1 and 8: the other broker's state that could not be read after a failed save, and a pairing record that
                // cannot issue another pairing, here or there, each have their own text: no retry advice and no new invitation. This
                // PC's unreadable record is PAIRING_LOCAL_STATE_UNKNOWN_TEXT's (r5f, N4).
                Reset();
                string Outcome(string code) { Apply(empty with { PairingOffers = [offerY] }); return Approve(offerY, new(false, code)); }
                string who = BrokerRowName(y);
                string peerUnknown = Outcome(PairApproveOutcome.PeerStateUnknown);
                string localFull = Outcome(PairApproveOutcome.WitnessExhausted), peerFull = Outcome(PairApproveOutcome.PeerWitnessExhausted);
                check(peerUnknown == who + " received both approvals but could not read its own saved state, so it cannot tell whether it saved the pairing. Nothing was saved on this PC. Restart AgentBroker on " +
                        who + ", then check Brokers on both PCs." &&
                    localFull == "This PC's pairing record cannot issue another pairing, so nothing was saved here; " + who + " may have saved it. A new invitation cannot change this. Check Brokers on both PCs." &&
                    peerFull == "The pairing record on " + who + " cannot issue another pairing, so it saved nothing, and nothing was saved here. A new invitation cannot change this. Check Brokers on both PCs.",
                    "PAIRING_STORAGE_GUIDANCE: the other broker's state that could not be read after a failed save, and a pairing record that cannot issue another pairing, here or there, each say which PC and what is known, and send the owner to both PCs, never to a new invitation: " +
                    peerUnknown + " / " + localFull + " / " + peerFull);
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
