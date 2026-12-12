using AgentBroker.Protocol;

namespace DesktopAICompanion.AgentBroker;

// Lane 1211-revoke r5h (DESIGN-r5h-notes.md, the owner's decision of 12 December 2026, with Codex L's L34 clarifications):
// the Pairing field keeps no stored reply state. Its first line is a pure function of the applied status, the pairings read
// applied under that same observation, and the clock (S1), and every instruction in it comes from those alone (S3). Each
// answer to a pairing press, from the list or the tray, is one past-tense receipt naming that press, its press time and its
// answer time (S2). Receipts sit under the first line, newest first by the order their answers were handled, at most five;
// no applied status clears them (they claim nothing current), and a restart does. Worker refusal and revoke notices from the
// same read follow them as dated events.
public sealed partial class AgentBrokerModule
{
    private readonly record struct PairingPeerIdentity(Guid BrokerId, string CertificateSha256);

    private static PairingPeerIdentity? PairingIdentity(PeerView? peer) => peer is not null && peer.BrokerId != Guid.Empty &&
        peer.CertificateSha256 is { Length: 64 } certificate && certificate.All(char.IsAsciiHexDigit)
            ? new(peer.BrokerId, certificate.ToUpperInvariant()) : null;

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

    internal const int PairingReceiptLimit = 5;
    private readonly List<string> pairingReceipts = [];

    // The whole Pairing field: the state line, then the receipts, then the notices of the same-observation read, one per line.
    private string PairingDisplayText() => string.Join("\n", pairingReceipts.Prepend(PairingStateText()).Concat(PairingNoticeLines()));

    // S1 and S3: the status line, from the applied status and the clock only.
    private string PairingStateText()
    {
        if (snapshot is null) return UnavailablePairingText();
        string paired = PairedTrustSummary();
        string text = paired.Length != 0 ? paired : "No paired brokers. Pairing saves trust after both workstations approve.";
        string health = PairingHealthText();
        if (health.Length != 0) text += " " + health;
        // PANE-POPUP (1.10.5): a waiting offer leads the live Pairing row instead of raising a question.
        string offers = PendingOfferText();
        if (offers.Length == 0) return text;
        if (paired.Length != 0) return offers + " " + text;
        return health.Length == 0 ? offers : offers + " " + health;
    }

    // S3 (L34 point 3): an enabled broker whose status is unavailable gets the restart step; one turned off says so instead.
    private string UnavailablePairingText() => settings.Enabled
        ? "Paired broker status is unavailable. Wait for the worker or refresh status; if it stays unavailable, restart AgentBroker."
        : "Enable AgentBroker to view paired brokers.";

    private string PairingHealthText()
    {
        if (snapshot is null) return "";
        var lines = new List<string>();
        if (snapshot.AdapterNotes?.TryGetValue(ControlProtocol.PeerDiscoveryNoteKey, out var discovery) == true)
            lines.Add(Safe(StripCode(discovery), 320));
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

    private void AddPairingReceipt(string receipt)
    {
        pairingReceipts.Insert(0, receipt);
        if (pairingReceipts.Count > PairingReceiptLimit) pairingReceipts.RemoveRange(PairingReceiptLimit, pairingReceipts.Count - PairingReceiptLimit);
        NotifyInfoChanged();
    }

    // S2: "<press>, pressed <time>, answered <time>: <what the answer reported>". With no answer from this PC's own broker it
    // says so with the time the attempt ended, and before any dispatch why nothing was sent; neither invents an answer time.
    private static string Receipt(string press, DateTimeOffset pressed, DateTimeOffset answered, string body) =>
        press + ", pressed " + NoticeTime(pressed) + ", answered " + NoticeTime(answered) + ": " + body;
    private static string NoAnswerReceipt(string press, DateTimeOffset pressed, DateTimeOffset ended) =>
        press + ", pressed " + NoticeTime(pressed) + ", no answer from this PC's broker by " + NoticeTime(ended) + ".";
    private static string OfferPress(string kind, PairingView offer) =>
        kind + " for " + BrokerRowName(offer.Peer) + ", code " + Safe(offer.VerificationCode, 35);

    // One pairing press, from the list or the tray: sends it, then records its own receipt and returns it. A press made while
    // AgentBroker is off or restarting sends nothing, and one whose answer arrives after a restart records nothing (the restart
    // cleared the history); both return null. pressedAt: the press time a caller already read (r5i: one clock read per press).
    private async Task<string?> PairingPressAsync(string press, Func<Task<ControlResponse?>> send, Func<ControlResponse, string> body,
        DateTimeOffset? pressedAt = null)
    {
        if (shutDown || !settings.Enabled || dataDirectory is null || run is null) return null;
        int current = generation;
        DateTimeOffset pressed = pressedAt ?? McpNow();
        ControlResponse? response = await send();
        if (shutDown || generation != current) return null;
        DateTimeOffset at = McpNow();
        string receipt = response is null ? NoAnswerReceipt(press, pressed, at) : Receipt(press, pressed, at, body(response));
        AddPairingReceipt(receipt);
        return receipt;
    }

    // S3 at dispatch (L34 point 3): an offer whose deadline has been reached, equality included, is never approved. r5i (Codex L's
    // review of defb7edb, finding 4): one clock read decides the press, the list's own (pressedAt) or this one for the tray; it is
    // both the deadline test and the receipt's press time, and the send follows it with no other read. A press it refuses records
    // and returns its not-sent receipt.
    private Task<string?> ApproveOfferAsync(PairingView offer, DateTimeOffset? pressedAt = null)
    {
        string press = OfferPress("Approval", offer);
        DateTimeOffset now = pressedAt ?? McpNow();
        if (now >= offer.ExpiresAt)
        {
            string refused = press + ", pressed " + NoticeTime(now) + ": not sent, because the offer's deadline of " + NoticeTime(offer.ExpiresAt) + " had been reached.";
            AddPairingReceipt(refused);
            return Task.FromResult<string?>(refused);
        }
        return PairingPressAsync(press, () => SendAsync(new("pair-approve", offer.RequestId)), ApproveReceiptBody, now);
    }

    private Task<string?> CancelOfferAsync(PairingView offer) =>
        PairingPressAsync(OfferPress("Cancel", offer), () => SendAsync(new("pair-reject", offer.RequestId)), CancelReceiptBody);

    private Task<string?> RequestPairingAsync(PeerView peer, DateTimeOffset? pressedAt = null) =>
        PairingPressAsync("Pairing request for " + BrokerRowName(peer), () => SendAsync(new("pair-request", Peer: peer)), RequestReceiptBody, pressedAt);

    // r5i (finding 4): a list press that recorded nothing, which only a generation change (restart or shutdown) causes after a send.
    private string PressEnded(int current) => generation != current ? BrokerActionRestarted : BrokerListUnavailable;

    // What each pair-approve answer reported, in the past tense (L34 point 2): only "paired" says both workstations approved,
    // paired_local and an older worker's ok stay distinct, and approved_waiting dates nothing the other PC did.
    internal static string ApproveReceiptBody(ControlResponse response) => response.Success ? response.Code switch
    {
        PairApproveOutcome.Paired => "both workstations approved the pairing.",
        PairApproveOutcome.PairedLocal => "this PC saved the pairing; the answer did not confirm a save on the other PC.",
        PairApproveOutcome.ApprovedWaiting => "this PC recorded the approval for this offer; its broker had no confirmation of the other PC's approval when it answered.",
        _ => "this PC's broker accepted the approval and reported no outcome (an older worker)."
    } : response.Code switch
    {
        PairApproveOutcome.NoAnswer => "the other PC did not answer.",
        PairApproveOutcome.OfferExpired => "the offer had expired on this PC.",
        // r5i (finding 6): the worker's recheck covers only this PC's store, so nothing is said of what the other PC saved.
        PairApproveOutcome.OfferEnded => "the offer had ended on this PC, and nothing was saved here under it.",
        PairApproveOutcome.SaveFailed => "both approvals arrived, but this PC could not save the pairing.",
        PairApproveOutcome.PeerSaveFailed => "both approvals arrived, but the other PC could not save the pairing.",
        PairApproveOutcome.LocalStateUnknown => "this PC's broker could not read its own saved pairing record, so it could not tell whether this approval saved anything.",
        PairApproveOutcome.PeerStateUnknown => "the other PC could not read its own saved state after both approvals; nothing was saved on this PC.",
        PairApproveOutcome.WitnessExhausted => "this PC's pairing record could not issue another pairing, so nothing was saved here; the other PC may have saved it.",
        PairApproveOutcome.PeerWitnessExhausted => "the other PC's pairing record could not issue another pairing, so neither PC saved it.",
        PairApproveOutcome.Refused => "the other PC refused this approval.",
        PairApproveOutcome.IdentityChanged => "the other PC's identity differed from this offer's, so nothing was saved here.",
        PairApproveOutcome.TlsFailed => "the secure connection to the other PC failed, so the approval was not sent.",
        PairApproveOutcome.Cancelled => "this PC's broker stopped before the other PC answered.",
        _ => "this PC's broker reported that the approval failed."
    };

    // A successful pair-request may have reused an offer already open (L34 point 2).
    internal static string RequestReceiptBody(ControlResponse response) => response.Success
        ? "this PC's broker accepted the request; it may have reused an offer already open."
        : response.Code switch
        {
            "pairing_in_progress" => "both brokers requested pairing at the same time.",
            // r5i (finding 6): a timeout can follow an answered first exchange, and an identity refusal is not a TLS failure.
            "pairing_network_timeout" => "the pairing request timed out.",
            "pairing_connection_failed" or "pairing_connection_refused" => "this PC could not reach the other broker's LAN HTTPS port.",
            "pairing_tls_failed" => "the other broker's TLS identity was refused.",
            "pairing_identity_refused" => "the pairing identity verification failed.",
            "pairing_peer_refused" => "the other broker refused this pairing identity or confirmation.",
            "pairing_offer_invalid" => "the invitation or pairing offer was rejected or had expired.",
            "pairing_outcome_unknown" => "pairing reported no result before its deadline.",
            _ => "this PC's broker could not complete the request."
        };

    // pair-reject also succeeds for an offer already gone, and never removes saved trust (review FU-2).
    internal static string CancelReceiptBody(ControlResponse response) => response.Success
        ? "this PC's broker removed the offer or found it already gone; cancelling removed no saved trust."
        : "this PC's broker could not cancel the offer.";

    // The passive waiting-mail suffix precedes dropped notices. Incoming offers appear in Pairing and on the tray root, so
    // Status does not repeat that signal, and no pairing answer is shown here (r5h: those are receipts in Pairing).
    private string DisplayedStatus() => status + (settings.Enabled ? " " + McpDisplay().Summary : "") +
        WaitingMailStatusSignal(WaitingMailSignalSessions()) +
        (snapshot?.Attachments is { Enabled: true, QuarantineUnavailable: true } ? " " + AttachmentStorageWarning : "") +
        (settings.Enabled ? NoticeDropText(snapshot?.DroppedNotices) : "");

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
}
