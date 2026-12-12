using AgentBroker.Protocol;

namespace DesktopAICompanion.AgentBroker;

public sealed partial class AgentBrokerModule
{
    private string pairingStatus = "";
    private bool pairingFailed;
    private string pairingActivity = "";
    private PairingPeerIdentity? pairingActivityPeer;
    private string? unscopedPairingFailure;
    private readonly Dictionary<PairingPeerIdentity, string> pairingFailures = [];

    private readonly record struct PairingPeerIdentity(Guid BrokerId, string CertificateSha256);

    private static PairingPeerIdentity? PairingIdentity(PeerView? peer) => peer is not null && peer.BrokerId != Guid.Empty &&
        peer.CertificateSha256 is { Length: 64 } certificate && certificate.All(char.IsAsciiHexDigit)
            ? new(peer.BrokerId, certificate.ToUpperInvariant()) : null;

    private static PairingPeerIdentity? PairingSubject(ControlRequest request, BrokerSnapshot? view) =>
        PairingIdentity(request.Operation == "pair-request" ? request.Peer :
            view?.PairingOffers.FirstOrDefault(offer => offer.RequestId == request.Id)?.Peer);

    private static bool HasTrustedPairingPeer(BrokerSnapshot? view, PairingPeerIdentity? peer) => peer is not null &&
        view?.Paired.Any(paired => PairingIdentity(paired) == peer) == true;

    private bool IsTrustedPairingPeer(PairingPeerIdentity? peer) => HasTrustedPairingPeer(snapshot, peer);

    private string PairedTrustSummary()
    {
        PeerView[] paired = snapshot?.Paired.Where(peer => PairingIdentity(peer) is not null).ToArray() ?? [];
        if (paired.Length == 0) return "";
        string names = string.Join(", ", paired.OrderBy(SafeBrokerName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(peer => peer.BrokerId).Take(4).Select(peer =>
            {
                string name = Safe(StripDisplayIdentity(peer.Name), 48);
                return string.IsNullOrWhiteSpace(name) ? "broker " + peer.BrokerId.ToString("N")[..8] : name;
            }));
        if (paired.Length > 4) names += " and " + (paired.Length - 4) + " more";
        return "Paired with " + names + ". Trust is saved on this PC; current reachability is not verified.";
    }

    private string PairingDisplayText()
    {
        string paired = PairedTrustSummary();
        string text;
        if (snapshot is null)
        {
            text = UnavailablePairingText();
            if (pairingStatus.Length != 0) text += " " + pairingStatus;
        }
        else text = paired.Length != 0 ? paired + (pairingStatus.Length == 0 ? "" : " " + pairingStatus)
            : pairingStatus.Length != 0 ? pairingStatus : "No paired brokers. Pairing saves trust after both workstations approve.";
        string health = PairingHealthText();
        if (health.Length != 0) text += " " + health;
        // PANE-POPUP (1.10.5): a waiting offer leads the live Pairing row instead of raising a question.
        string offers = PendingOfferText();
        if (offers.Length == 0) return text;
        if (paired.Length != 0 || pairingStatus.Length != 0) return offers + " " + text;
        return health.Length == 0 ? offers : offers + " " + health;
    }

    // The Pairing row's first sentence while there is no status. L28 (Codex L's review of d13da6a5, finding 3): the Approve
    // button's result says the same then (ShownDecision).
    private string UnavailablePairingText() => settings.Enabled ? "Paired broker status is unavailable. Wait for the worker or refresh status."
        : "Enable AgentBroker to view paired brokers.";

    private string PairingHealthText()
    {
        if (snapshot is null) return "";
        var lines = new List<string>();
        if (snapshot.AdapterNotes?.TryGetValue(ControlProtocol.PeerDiscoveryNoteKey, out var discovery) == true)
            lines.Add(Safe(StripCode(discovery), 320));
        // Lane 1211-revoke: what other brokers said about their pairing with this one, including brokers with no current row.
        string notices = PairingNoticesText();
        if (notices.Length != 0) lines.Add(notices);
        bool clockWarned = false;
        foreach (var peer in snapshot.Paired.OrderBy(SafeBrokerName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(peer => peer.BrokerId).Take(BrokerGroupLimit))
        {
            PeerClockView? clock = snapshot.PeerClocks?.FirstOrDefault(value => value.BrokerId == peer.BrokerId);
            if (clock is null || clock.Warning || clock.State != "observed")
            {
                lines.Add(BrokerRowName(peer) + ": " + PeerClockText(clock, out bool peerWarned));
                clockWarned |= peerWarned;
            }
        }
        // Each peer keeps its own offset and age; the remedy follows them once, and only when one of them is a warning.
        if (clockWarned) lines.Add(PeerClockRemedy);
        if (snapshot.Paired.Length > BrokerGroupLimit)
            lines.Add("Showing " + BrokerGroupLimit + " of " + snapshot.Paired.Length + " saved brokers.");
        return string.Join(" ", lines);
    }

    private void ResetPairingStatus()
    {
        pairingStatus = ""; pairingFailed = false; pairingActivity = ""; pairingActivityPeer = null;
        unscopedPairingFailure = null; pairingFailures.Clear(); offerNotes.Clear(); successLines.Clear(); cancelledRequests.Clear();
        approveDecisions.Clear();
    }

    // r5b (design H2): a saved trust never suppresses a pairing result any more. A pairing the other side never learned was
    // revoked would make every such inference claim success, so each text stays until its own request's outcome replaces it.
    private void ReconcilePairingStatus()
    {
        ReconcileOfferNotes();
        RefreshPairingStatus();
    }

    private void RefreshPairingStatus()
    {
        ComputePairingStatus();
        NotifyInfoChanged();
    }

    // r5f (design N1 to N3): the pairing text from what is held now, without notifying, so a status that clears the snapshot
    // can recompute it before Status notifies once: the success lines (none while there is no status), then what each advice
    // note shows (ShownNoteText). L28 (Codex L's side note on d13da6a5): the restart-only rule covers approval advice;
    // request-level texts (a pair-request's activity and failures) are that request's own answer and stay as they are.
    private void ComputePairingStatus()
    {
        BrokerSnapshot? view = snapshot;
        OfferNote[] shown = offerNotes.Values.Where(note => ShownNoteText(view, note) is not null)
            .OrderBy(note => note.ExpiresAt ?? DateTimeOffset.MaxValue).ThenBy(note => note.RequestId).ToArray();
        pairingFailed = pairingFailures.Count != 0 || unscopedPairingFailure is not null || shown.Any(note => note.Failed);
        IEnumerable<string> texts = successLines.Values.Concat(shown.Select(note => ShownNoteText(view, note)!)).Concat(pairingFailures.Values);
        if (unscopedPairingFailure is not null) texts = texts.Append(unscopedPairingFailure);
        pairingStatus = string.Join(" ", (pairingActivity.Length == 0 ? texts : texts.Prepend(pairingActivity)).Distinct(StringComparer.Ordinal));
    }

    // r5f (design N3): what the Pairing row shows for one advice note, or null for nothing. With a status: its text, unless
    // that status lists its identity under Paired and no longer lists its offer (the list wins). With none: its restart step,
    // if it has one. L28: the Approve button shows the same (ShownDecision).
    private static string? ShownNoteText(BrokerSnapshot? view, OfferNote note) => view is null ? note.Recovery
        : note.Peer is { } peer && HasTrustedPairingPeer(view, peer) && !view.PairingOffers.Any(offer => offer.RequestId == note.RequestId) ? null
        : note.Text;

    // r5b (design H3): what the last approval said about one offer, bound to that offer's request ID (and its peer and deadline
    // as the snapshot showed them when it was pressed, unknown when it was not listed). Expires: a retry note that no longer
    // applies once its deadline passes. Recovery (r5f, design N3): the step that still applies with no status, or null. Since
    // (r5e, Codex L's review of 449c64c2, finding 2): an observation id allocated when the note was set, so only a status that
    // started after the note's answer changes or retires it. r5f: no note says a pairing was saved; that is a success line.
    // Press (L28, Codex L's review of d13da6a5, finding 2): the send id of the approval that produced it; only a reply from that
    // press or a later one replaces or removes it.
    private sealed record OfferNote(Guid RequestId, PairingPeerIdentity? Peer, DateTimeOffset? ExpiresAt, string Text, bool Failed, bool Expires,
        string? Recovery, long Since, long Press);
    private readonly Dictionary<Guid, OfferNote> offerNotes = [];

    // r5f (design N2, Codex L's review of 12a60a14): what a success answer (paired, paired_local) or a save observed under the
    // request established, one past-tense line per request led by the local time this pane received that answer or saw that
    // save (L26: a late reply cannot date the save itself). None asserts the current state: the first status applied after it,
    // whoever started that status, retires it (ApplyStatus), and none is kept while there is no status (StatusUnavailable,
    // ReportApproveResult).
    private readonly Dictionary<Guid, string> successLines = [];

    // L26 (Codex L's design check of r5f): the observation id allocated when a cancel of each request succeeded, recorded
    // whether or not a note existed then. An approval of that request already in flight then started under a lower id, and its
    // advice is dropped when it arrives (ReportApproveResult).
    private readonly Dictionary<Guid, long> cancelledRequests = [];

    // L28 (Codex L's review of d13da6a5, finding 3): what one approval's answer was decided to show, kept by the send id of a
    // press whose caller reads it (the Approve button), so the button never formats the raw answer itself. Approved: the text
    // is this press's own approval outcome, shown with its code and the sharing scope; Saved: a saved pairing's past-tense line.
    private sealed record ApproveDecision(string Text, bool Approved, bool Saved);
    private readonly Dictionary<long, ApproveDecision> approveDecisions = [];

    private void SetOfferNote(Guid requestId, PairingView? offer, string text, bool failed, bool expires, long press, string? recovery = null)
    {
        offerNotes[requestId] = new(requestId, PairingIdentity(offer?.Peer), offer?.ExpiresAt, text, failed, expires, recovery, NextObservation(), press);
        RefreshPairingStatus();
    }

    // r5e: the pairings read row whose agreed pair id is exactly this request (the worker saved this offer's pairing), or null.
    // L26: only a nonempty pair id credits a request; a row without one, like a Paired row, names only the broker.
    private static PairingTokenView? SavedUnderRequest(PairingsView? pairings, Guid requestId) =>
        pairings?.Pairings.Where(row => row is not null && row.PairingId != Guid.Empty && row.PairingId == requestId &&
            PairingIdentity(row.Peer) is not null).ToArray() is [var only] ? only : null;

    // Each note goes once its offer is replaced (another offer for the same identity is listed). A note about an offer never
    // listed (a stale tray press) goes at the next snapshot. Otherwise a note whose offer left the list before its deadline goes
    // (completed or cancelled); a retry note whose offer is first seen gone after its deadline says only that the offer is no
    // longer waiting, because the snapshot does not show why it went. Only a status that started after the note's answer acts
    // on it (r5e). r5f (design N1 and N2): a note whose request the pairings read made under this same observation reports saved
    // here gives way to one past-tense line; a read an action's status kept from an earlier observation proves nothing now
    // (L26: a status-only update never adopts a kept read as its own).
    private void ReconcileOfferNotes()
    {
        if (snapshot is not { } view) return;
        DateTimeOffset now = McpNow();
        PairingsView? pairings = pairingsObservation == lastAppliedObservation ? UsablePairings(view, pairingsAnswer) : null;
        foreach (var note in offerNotes.Values.ToArray())
        {
            if (lastAppliedObservation <= note.Since) continue;
            bool listed = view.PairingOffers.Any(offer => offer.RequestId == note.RequestId);
            if (note.Peer is { } peer && view.PairingOffers.Any(offer => offer.RequestId != note.RequestId && PairingIdentity(offer.Peer) == peer))
                offerNotes.Remove(note.RequestId);
            else if (SavedUnderRequest(pairings, note.RequestId) is { } saved)
            {
                offerNotes.Remove(note.RequestId);
                successLines[note.RequestId] = ObservedSaveLine(saved.Peer, now);
            }
            else if (note.ExpiresAt is not { } deadline)
            { if (!listed) offerNotes.Remove(note.RequestId); }
            else if (listed) { }
            else if (now >= deadline)
            { if (note.Expires) offerNotes[note.RequestId] = note with { Text = OfferGoneText, Failed = true, Expires = false }; }
            else offerNotes.Remove(note.RequestId);
        }
    }

    // OfferExpiredText only for an expiry the worker observed (its offer_expired). OfferEndedText is the worker's offer_ended,
    // which it answers only when this request is not saved there. OfferGoneText, for an offer the pane finds gone after its
    // deadline, and OfferDeadlinePassedText, for a press on a row whose shown deadline passed, name no cause and claim nothing
    // about what was saved (r5e, Codex L's review of 449c64c2, findings 3 and 4).
    internal const string OfferExpiredText = "This offer expired here before pairing was confirmed. Check Paired on both PCs.";
    internal const string OfferEndedText = "This offer is no longer waiting here, so this approval saved nothing. Press Refresh brokers and check Awaiting approval and Paired on both PCs.";
    internal const string OfferGoneText = "This offer is no longer waiting here. Press Refresh brokers and check Awaiting approval and Paired on both PCs.";
    internal const string OfferDeadlinePassedText = "The deadline shown for this offer has passed, so nothing was sent. Press Refresh brokers to see its current state.";
    internal const string LocalNoAnswerText = "This PC's broker did not answer. Press Refresh brokers to see whether the approval was sent.";
    // L28: the Approve button's result for an approval that was already on its way when a cancel of its offer succeeded.
    internal const string ApproveCancelledText = "This offer was cancelled while this approval was on its way, so its answer no longer applies. Press Refresh brokers to see the current state.";

    // r5f (design N2): the success lines, each in the past tense. Only "paired" says both workstations approved (H2); a save
    // observed under the request is this PC's alone. L26: each is led by what its time is, when this pane received the answer
    // or saw the save, because a late reply cannot date the save itself.
    internal static string PairedLine(string who, DateTimeOffset at) => ReceivedAt(at) + "both workstations approved the pairing with " + who + ".";
    internal static string SavedHereLine(string who, DateTimeOffset at) =>
        ReceivedAt(at) + "this PC saved the pairing with " + who + "; check that " + who + " lists it too.";
    internal static string ObservedSaveLine(PeerView peer, DateTimeOffset at) => "Seen " + NoticeTime(at) + ": this PC found its pairing with " +
        BrokerRowName(peer) + " saved under this offer; check that " + BrokerRowName(peer) + " lists it too.";
    private static string ReceivedAt(DateTimeOffset at) => "Answer received " + NoticeTime(at) + ": ";

    private static string OfferPeerName(PairingView? offer) => offer is null ? "the other PC" : BrokerRowName(offer.Peer);
    private static string OfferDeadline(PairingView? offer) => offer is null ? "it expires" : NoticeTime(offer.ExpiresAt);

    // r5b (design H2 and H3): the text for one pair-approve answer that arrived at `at`. Only "paired" says both workstations
    // approved; a lost local answer claims nothing.
    internal static string ApproveOutcomeText(ControlResponse? response, PairingView? offer, DateTimeOffset at)
    {
        string who = OfferPeerName(offer);
        if (response is null) return LocalNoAnswerText;
        if (response.Success)
            return response.Code switch
            {
                PairApproveOutcome.Paired => PairedLine(who, at),
                PairApproveOutcome.PairedLocal => SavedHereLine(who, at),
                PairApproveOutcome.ApprovedWaiting => "Approved here. Waiting for " + who + " to approve before " + OfferDeadline(offer) + ".",
                _ => "Approval sent. If " + who + " also approved, the pairing appears under Paired; check both PCs."
            };
        return response.Code switch
        {
            PairApproveOutcome.NoAnswer => who + " did not answer. If the offer is still under Awaiting approval, press " + ApprovePairingLabel +
                " again before " + OfferDeadline(offer) + "; a retry can complete it if " + who + " still holds it.",
            PairApproveOutcome.OfferExpired => OfferExpiredText,
            PairApproveOutcome.OfferEnded => OfferEndedText,
            PairApproveOutcome.SaveFailed => "Both approvals were received, but this PC could not save the pairing. Press " + ApprovePairingLabel +
                " again before " + OfferDeadline(offer) + " to retry saving.",
            PairApproveOutcome.PeerSaveFailed => who + " received both approvals but could not save the pairing there. Press " + ApprovePairingLabel +
                " again before " + OfferDeadline(offer) + " to retry.",
            // r5e (Codex L's review of 449c64c2, findings 1 and 8): neither is a missing answer or a rejected invitation, and a retry
            // or a new invitation cannot help. r5f (design N4, Codex L's review of 12a60a14, finding 6): the worker also answers
            // approval_local_state_unknown for an offer the other PC never approved, so it says only what could not be read.
            PairApproveOutcome.LocalStateUnknown => LocalStateUnknownText,
            PairApproveOutcome.PeerStateUnknown => who + " received both approvals but could not read its own saved state, so it cannot tell whether it saved the pairing. Nothing was saved on this PC. Restart AgentBroker on " +
                who + ", then check Brokers on both PCs.",
            PairApproveOutcome.WitnessExhausted => "This PC's pairing record cannot issue another pairing, so nothing was saved here; " + who +
                " may have saved it. A new invitation cannot change this. Check Brokers on both PCs.",
            PairApproveOutcome.PeerWitnessExhausted => "The pairing record on " + who + " cannot issue another pairing, so it saved nothing, and nothing was saved here. A new invitation cannot change this. Check Brokers on both PCs.",
            PairApproveOutcome.Refused => who + " refused this approval. Compare the pending code on both PCs; the offer may have ended there.",
            PairApproveOutcome.IdentityChanged => "The identity of " + who + " differs from this offer's, so nothing was saved here. Copy a current invitation and compare the complete code again.",
            PairApproveOutcome.TlsFailed => "The secure connection to " + who + " failed, so the approval was not sent. Copy a current invitation and verify the complete code. Never bypass the certificate check.",
            PairApproveOutcome.Cancelled => "This PC's broker stopped before " + who + " answered. Press Refresh brokers to see whether the approval was sent.",
            _ => PairingFailureText(response.Code ?? "")
        };
    }

    internal const string LocalStateUnknownText = "This PC's broker could not read its own saved pairing record, so it cannot tell whether this approval saved anything here. Restart AgentBroker, then check Brokers on both PCs.";

    // r5f (design N3): the one step of an advice text that does not depend on the list, shown in its place while there is no
    // status: restarting the broker that could not read its own pairing record. Null for every other answer.
    private static string? ApproveRecoveryText(ControlResponse? response, PairingView? offer) => response is { Success: false } ? response.Code switch
    {
        PairApproveOutcome.LocalStateUnknown => "This PC's broker could not read its own saved pairing record; restart AgentBroker.",
        PairApproveOutcome.PeerStateUnknown => OfferPeerName(offer) + " could not read its own saved pairing record; restart AgentBroker on " + OfferPeerName(offer) + ".",
        _ => null
    } : null;

    // The result of one pair-approve, from the pane or the tray, bound to its offer, and what it shows. A pending approval needs
    // no note: the live Pairing row already says it is approved here and waiting. started: the send id of this press. L28 (Codex
    // L's review of d13da6a5): stored advice belongs to the press that produced it, so a reply from an earlier press never
    // replaces or removes it (finding 2); the decision returned is what the Approve button shows, the text the Pairing row now
    // shows for this press (finding 3).
    private ApproveDecision ReportApproveResult(Guid requestId, ControlResponse? response, PairingView? offer, long started)
    {
        string code = response?.Code ?? "";
        bool superseded = offerNotes.TryGetValue(requestId, out OfferNote? held) && held.Press > started;
        // L26 (Codex L's design check of r5f): an approval already in flight when a cancel of its request succeeded; its answer
        // no longer applies, so it brings no advice back after that cancel. One sent later reports.
        bool dropped = cancelledRequests.TryGetValue(requestId, out long cancelled) && started < cancelled;
        if (response is { Success: true } && code is PairApproveOutcome.ApprovedWaiting or PairApproveOutcome.Paired or PairApproveOutcome.PairedLocal)
        {
            if (!superseded) offerNotes.Remove(requestId);
            string? line = null;
            if (code != PairApproveOutcome.ApprovedWaiting)
            {
                // A saved pairing is that identity's request outcome, so it replaces the identity's earlier request text.
                if (PairingIdentity(offer?.Peer) is { } identity)
                {
                    pairingFailures.Remove(identity);
                    if (pairingActivityPeer == identity) { pairingActivity = ""; pairingActivityPeer = null; }
                }
                // r5f (design N2): its past-tense line, kept only beside a status (the list's result says it either way).
                if (snapshot is not null) successLines[requestId] = line = ApproveOutcomeText(response, offer, McpNow());
            }
            RefreshPairingStatus();
            if (code != PairApproveOutcome.ApprovedWaiting) return line is null ? new(UnavailablePairingText(), false, false) : new(line, true, true);
            // "Waiting for" only while the status on screen still lists this offer.
            return dropped ? new(ApproveCancelledText, false, false) : superseded ? ShownDecision(held!) : snapshot is null ? new(UnavailablePairingText(), false, false)
                : snapshot.PairingOffers.Any(listed => listed.RequestId == requestId) ? new(ApproveOutcomeText(response, offer, McpNow()), true, false)
                : new(OfferGoneText, false, false);
        }
        if (dropped) return new(ApproveCancelledText, false, false);
        if (superseded) return ShownDecision(held!);
        SetOfferNote(requestId, offer, ApproveOutcomeText(response, offer, McpNow()), failed: response is not { Success: true },
            expires: response is null || code is PairApproveOutcome.NoAnswer or PairApproveOutcome.Cancelled or PairApproveOutcome.SaveFailed or
                PairApproveOutcome.PeerSaveFailed,
            press: started, recovery: ApproveRecoveryText(response, offer));
        ApproveDecision shown = ShownDecision(offerNotes[requestId]);
        return response is { Success: true } && snapshot is not null ? shown with { Approved = true } : shown;
    }

    // L28 (finding 3): the Approve button's text for an advice note, the one the Pairing row shows for it: with no status, the
    // unavailable sentence and the restart step; under a status where the list wins, only that the offer is no longer waiting.
    private ApproveDecision ShownDecision(OfferNote note) => new(snapshot is null
        ? UnavailablePairingText() + (ShownNoteText(null, note) is { } step ? " " + step : "")
        : ShownNoteText(snapshot, note) ?? OfferGoneText, false, false);

    // The passive waiting-mail suffix precedes pairing errors and dropped notices. Incoming offers appear in Pairing and
    // on the tray root, so Status does not repeat that signal.
    private string DisplayedStatus() => status + (settings.Enabled ? " " + McpDisplay().Summary : "") +
        WaitingMailStatusSignal(WaitingMailSignalSessions()) +
        (snapshot?.Attachments is { Enabled: true, QuarantineUnavailable: true } ? " " + AttachmentStorageWarning : "") +
        (pairingFailed ? " " + pairingStatus : "") + (settings.Enabled ? NoticeDropText(snapshot?.DroppedNotices) : "");

    // N-agentbroker-notice-loss-signal-01 (1.5.0): a delivery notice that could not be admitted before its message's
    // record was pruned is dropped. Status counts them since the worker started, by why they were refused, and names no
    // message or session. Empty while none was dropped.
    internal static string NoticeDropText(NoticeDropView? drops)
    {
        if (drops is null) return "";
        int total = drops.SenderUnavailable + drops.StoreFull + drops.QueueFull;
        if (total <= 0) return "";
        var reasons = new List<string>();
        if (drops.SenderUnavailable > 0) reasons.Add(drops.SenderUnavailable + " while the sender was away");
        if (drops.StoreFull > 0) reasons.Add(drops.StoreFull + " while the store was full");
        if (drops.QueueFull > 0) reasons.Add(drops.QueueFull + " while the sender's queue was full");
        // The worker has sent the time of the last drop since 1.5.0 and nothing showed it (A-broker-06); local time, with the
        // date, because the count runs for the worker's whole life.
        return " Since the broker started, " + total + (total == 1 ? " delivery notice was" : " delivery notices were") +
            " dropped undelivered (" + string.Join(", ", reasons) + ")." + (drops.LastUtc is { } last
                ? " The most recent was at " + last.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) + "."
                : "");
    }

    private void SetPairingStatus(string value, bool failed, PairingPeerIdentity? peer = null, bool clearFailure = false)
    {
        if (failed)
        {
            if (peer is { } identity) pairingFailures[identity] = value;
            else unscopedPairingFailure = value;
            if (pairingActivityPeer == peer) { pairingActivity = ""; pairingActivityPeer = null; }
        }
        else
        {
            pairingActivity = value; pairingActivityPeer = peer;
            if (clearFailure)
            {
                if (peer is { } identity) pairingFailures.Remove(identity);
            }
        }
        RefreshPairingStatus();
    }

    // r5b (design H2): a pair-request's own answer, never inferred from a saved trust (an approval's is ReportApproveResult's).
    private void ReportPairingResult(ControlResponse response, PairingPeerIdentity? peer)
    {
        if (!response.Success)
        {
            SetPairingStatus(PairingFailureText(response.Code), response.Code != "pairing_in_progress", peer,
                clearFailure: response.Code == "pairing_in_progress");
            return;
        }
        SetPairingStatus("Pairing requested. Compare the complete code on both workstations, then approve on both. The request alone does not share sessions.",
            false, peer, clearFailure: true);
    }

    private static string PairingFailureText(string code) => code switch
    {
        "pairing_in_progress" =>
            "Both brokers requested pairing together. Compare the current incoming offer's complete code on both workstations; a superseded code grants no access. Do not request another offer.",
        "pairing_network_timeout" or "pairing_connection_failed" or "pairing_connection_refused" =>
            "Pairing could not reach the other broker's LAN HTTPS port. Check the invitation address and its TCP port (default 7433) on both workstations. Discovery alone does not prove that connection.",
        "pairing_tls_failed" or "pairing_identity_refused" =>
            "Pairing refused the TLS identity. Copy a current invitation and verify both brokers' complete comparison code. Never bypass the certificate check.",
        "pairing_peer_refused" =>
            "The other broker refused this pairing identity or confirmation. Check the current invitation and pending code on both workstations.",
        "pairing_offer_invalid" =>
            "The invitation or pairing offer was rejected or expired. Check current pairing state before requesting a new offer.",
        "pairing_outcome_unknown" =>
            "Pairing did not report a result before its deadline. Refresh status and check pending or paired brokers before retrying; the outcome is unconfirmed.",
        "pairing_control_unavailable" =>
            "This companion could not reach its local broker to confirm the pairing result. Refresh status before retrying.",
        _ => "The broker could not complete that pairing action. Check pending or paired brokers and LAN HTTPS reachability before retrying."
    };
}
