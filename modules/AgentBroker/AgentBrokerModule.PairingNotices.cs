using System.Globalization;
using AgentBroker.Protocol;

namespace DesktopAICompanion.AgentBroker;

// Lane 1211-revoke (AgentBroker 2.1.0, design r3): Revoke sharing now tells the other broker, and what each broker learned
// about a pairing from the other side shows here. Both rest on the worker's separate "pairings" read (each saved trust's
// pairing token, and the notices), made after each connected status in the same poll and applied in the same
// generation-guarded post, as waiting mail is, and again by Refresh brokers; nothing about it is in the ordinary status, so no
// older reader of that status changes. Every notice is listed in the Pairing row, so a broker with no current advertisement
// still shows; a Brokers row repeats it only for the exact identity (and, for a refusal, the exact pairing).
public sealed partial class AgentBrokerModule
{
    // The answer read with the status the module last applied (or by Refresh brokers), or null when none was read.
    private ControlResponse? pairingsAnswer;
    // r5e: the observation id that answer was read under; an action's status keeps both, and then (r5f, design N1) the answer
    // is from an earlier observation than the status on screen, so it proves no request's save.
    private long pairingsObservation;

    // The answer's view, only when it is a successful pairings answer from the broker identity of this status.
    private static PairingsView? UsablePairings(BrokerSnapshot? status, ControlResponse? answer) =>
        status is not null && answer is { Success: true, Code: "ok", Pairings: { } view } && view.BrokerId == status.BrokerId &&
        view.Pairings is not null && view.Notices is not null ? view : null;

    internal static PairingNoticeView[] UsablePairingNotices(BrokerSnapshot? status, ControlResponse? answer) =>
        UsablePairings(status, answer) is { } view
            ? view.Notices.Where(notice => notice is not null && notice.Kind is PairingNoticeView.RevokedByPeer or PairingNoticeView.RefusedByPeer &&
                PairingIdentity(NoticePeer(notice)) is not null)
                // r5 (Codex L's finding 2): refusals first, then the newest revokes, shown oldest first.
                .OrderBy(notice => notice.Kind == PairingNoticeView.RefusedByPeer ? 0 : 1).ThenByDescending(notice => notice.AtUtc)
                .Take(BrokerGroupLimit).OrderBy(notice => notice.AtUtc).ToArray()
            : [];

    // The pairing token the worker reported for exactly this trust record (broker ID, name, endpoint and certificate, as the
    // status lists it), or null: no usable answer, not listed, or listed only as it is now rather than as this row shows it.
    internal static Guid? PairingTokenFor(BrokerSnapshot? status, ControlResponse? answer, PeerView peer) =>
        UsablePairings(status, answer) is { } view && PairingIdentity(peer) is not null &&
        view.Pairings.Where(pairing => pairing is not null && pairing.Token != Guid.Empty && pairing.Peer == peer).ToArray() is [var only]
            ? only.Token : null;

    private PairingNoticeView[] CurrentPairingNotices() => UsablePairingNotices(snapshot, pairingsAnswer);

    private static PeerView NoticePeer(PairingNoticeView notice) => new(notice.BrokerId, notice.Name ?? "", "", notice.CertificateSha256 ?? "");

    // A revoke by that broker, about exactly this identity: only a Discovered (unpaired) row is marked with it.
    private static bool RevokedBy(IReadOnlyList<PairingNoticeView> notices, PeerView peer) => PairingIdentity(peer) is { } identity &&
        notices.Any(notice => notice.Kind == PairingNoticeView.RevokedByPeer && PairingIdentity(NoticePeer(notice)) == identity);

    // A refusal observed under exactly this pairing (identity AND token), so a refusal of an earlier pairing never marks a
    // later one with the same certificate.
    private static bool RefusedBy(IReadOnlyList<PairingNoticeView> notices, PeerView peer, Guid? token) =>
        token is { } current && PairingIdentity(peer) is { } identity &&
        notices.Any(notice => notice.Kind == PairingNoticeView.RefusedByPeer && notice.Token == current &&
            PairingIdentity(NoticePeer(notice)) == identity);

    private static string NoticeTime(DateTimeOffset at) =>
        at.ToLocalTime().ToString("h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant();

    // The Pairing row's line for one notice. Revoked and refused never share text: only the first is a confirmed removal. L28
    // (Codex L's review of d13da6a5, finding 1): current is whether the notice was read under the status on screen; only then
    // does a refusal say the pairing remains saved here. Otherwise it is history: the refusal and its time.
    internal static string PairingNoticeText(PairingNoticeView notice, bool current = true)
    {
        string who = BrokerRowName(NoticePeer(notice));
        if (notice.Kind == PairingNoticeView.RevokedByPeer)
            return who + " revoked sharing with this PC at " + NoticeTime(notice.AtUtc) + ", so its saved trust was removed here.";
        string refused = who + " refused this PC's directory access at " + NoticeTime(notice.AtUtc) + ".";
        return current ? refused + " The pairing remains saved here; Revoke sharing removes it if that PC no longer shares." : refused;
    }

    internal const string RevokedHere = "Sharing revoked here.";
    internal const string RevokeStaleText = "That pairing changed after it was shown, so nothing was revoked. Press Refresh brokers and choose again.";
    internal const string RevokeUnconfirmedText =
        "The broker did not answer, so this PC cannot tell whether sharing was revoked. Press Refresh brokers to see whether it is still paired.";

    // The answer to Revoke sharing. Every answer for a committed revoke starts with RevokedHere, whatever the other broker said;
    // only "notified" (its exact 204) confirms the removal there.
    internal static string RevokeResultText(ControlResponse? response, PeerView peer)
    {
        // r5 (Codex L): no answer at all (a timeout or a lost pipe) can follow a revoke the worker committed, so it claims nothing.
        if (response is null) return RevokeUnconfirmedText;
        if (response.Success != true) return "The broker could not revoke sharing. Press Refresh brokers and check it again.";
        string who = BrokerRowName(peer);
        string code = response.Code ?? "";
        if (code == PeerRevokeNotice.Stale) return RevokeStaleText;
        if (!code.StartsWith(PeerRevokeNotice.PeerRevokedPrefix, StringComparison.Ordinal))
            return "Sharing is off on this PC. This version cannot tell " + who + "; remove this PC there too.";
        const string Check = "check whether this PC is still listed there.";
        string told = code[PeerRevokeNotice.PeerRevokedPrefix.Length..] switch
        {
            PeerRevokeNotice.Notified => who + " confirmed it removed this PC.",
            PeerRevokeNotice.NotSupported => who + " runs an older AgentBroker that cannot be told; remove this PC there too.",
            PeerRevokeNotice.Refused => who + " refused the notice; " + Check,
            PeerRevokeNotice.Mismatch => "That PC did not confirm removal of this pairing. Check whether this PC is still listed there.",
            PeerRevokeNotice.Legacy => "No verifiable pairing ID is available, so " + who + " was not told; remove this PC there too.",
            PeerRevokeNotice.NoAnswer => who + " did not answer in time; its state is unknown, so " + Check,
            PeerRevokeNotice.Unreachable => who + " could not be reached; its state is unknown, so " + Check,
            PeerRevokeNotice.TlsFailed => "The secure connection failed before the notice was sent; " + Check,
            _ => "Telling " + who + " failed; remove this PC there too."
        };
        return RevokedHere + " " + told;
    }

    // The notices line of the Pairing row, oldest first, empty while there are none. L28: present tense only for notices read
    // under the status on screen, the same test as save attribution (ReconcileOfferNotes); a read an action's status kept from
    // an earlier observation is history. Its token stays a guarded control input either way (PairingTokenFor).
    private string PairingNoticesText()
    {
        bool current = pairingsObservation == lastAppliedObservation;
        return string.Join(" ", CurrentPairingNotices().Select(notice => PairingNoticeText(notice, current)));
    }
}
