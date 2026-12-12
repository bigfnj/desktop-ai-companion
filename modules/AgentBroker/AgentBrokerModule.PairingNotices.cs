using System.Globalization;
using AgentBroker.Protocol;

namespace DesktopAICompanion.AgentBroker;

// Lane 1211-revoke (AgentBroker 2.1.0, design r3): Revoke sharing now tells the other broker, and what each broker learned
// about a pairing from the other side shows here. Both rest on the worker's separate "pairings" read (each saved trust's
// pairing token, and the notices), made after each connected status in the same poll and applied in the same
// generation-guarded post, as waiting mail is, and again by Refresh brokers; nothing about it is in the ordinary status, so no
// older reader of that status changes. r5h (S1, L34 point 1): the notices and any row marker come only from the read applied
// under the observation on screen; a read an action's status kept from an earlier observation still supplies the revoke
// control token (the worker compares it again), never a line or a marker.
public sealed partial class AgentBrokerModule
{
    // The answer read with the status the module last applied (or by Refresh brokers), or null when none was read.
    private ControlResponse? pairingsAnswer;
    // r5e: the observation id that answer was read under; an action's status keeps both, and then the answer is from an
    // earlier observation than the status on screen.
    private long pairingsObservation;

    // The answer's view, only when it is a successful pairings answer from the broker identity of this status.
    private static PairingsView? UsablePairings(BrokerSnapshot? status, ControlResponse? answer) =>
        status is not null && answer is { Success: true, Code: "ok", Pairings: { } view } && view.BrokerId == status.BrokerId &&
        view.Pairings is not null && view.Notices is not null ? view : null;

    // r5h (S1): the read applied with the status on screen, or null.
    private PairingsView? SameObservationPairings() =>
        pairingsObservation == lastAppliedObservation ? UsablePairings(snapshot, pairingsAnswer) : null;

    internal static PairingNoticeView[] UsablePairingNotices(PairingsView? view) => view is null ? []
        : view.Notices.Where(notice => notice is not null && notice.Kind is PairingNoticeView.RevokedByPeer or PairingNoticeView.RefusedByPeer &&
                PairingIdentity(NoticePeer(notice)) is not null)
            // r5 (Codex L's finding 2): refusals first, then the newest revokes, shown oldest first.
            .OrderBy(notice => notice.Kind == PairingNoticeView.RefusedByPeer ? 0 : 1).ThenByDescending(notice => notice.AtUtc)
            .Take(BrokerGroupLimit).OrderBy(notice => notice.AtUtc).ToArray();

    // The read's one row for exactly this trust record (broker ID, name, endpoint and certificate, as the status lists it), when
    // that row has a token, or null. r5i (Codex L's review of defb7edb, finding 2): the row count comes first, so a tokenless
    // row beside a matching one makes the read inconsistent for this peer and links nothing.
    private static PairingTokenView? PairingRowFor(PairingsView? view, PeerView peer) =>
        view is not null && PairingIdentity(peer) is not null &&
        view.Pairings.Where(pairing => pairing is not null && pairing.Peer == peer).ToArray() is [var only] && only.Token != Guid.Empty
            ? only : null;

    // The revoke control token for this row, from the read last held (kept across an action's status).
    internal static Guid? PairingTokenFor(BrokerSnapshot? status, ControlResponse? answer, PeerView peer) =>
        PairingRowFor(UsablePairings(status, answer), peer)?.Token;

    // r5h (S1, L34 point 1): the newest refusal of exactly this listed pairing in the same-observation read: that read's unique
    // row for this peer, and a refusal notice from the same identity carrying that row's token. An agreed pair id alone never
    // links a refusal.
    private static PairingNoticeView? RefusalIn(PairingsView? view, PeerView peer) =>
        PairingRowFor(view, peer) is { } row && PairingIdentity(peer) is { } identity
            ? view!.Notices.Where(notice => notice is not null && notice.Kind == PairingNoticeView.RefusedByPeer && notice.Token == row.Token &&
                PairingIdentity(NoticePeer(notice)) == identity).MaxBy(notice => notice.AtUtc)
            : null;

    private static PeerView NoticePeer(PairingNoticeView notice) => new(notice.BrokerId, notice.Name ?? "", "", notice.CertificateSha256 ?? "");

    private static string NoticeTime(DateTimeOffset at) =>
        at.ToLocalTime().ToString("h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant();

    // One notice as a dated worker event. Revoked and refused never share text: only the first is a confirmed removal.
    internal static string PairingNoticeText(PairingNoticeView notice)
    {
        string who = BrokerRowName(NoticePeer(notice));
        return notice.Kind == PairingNoticeView.RevokedByPeer
            ? who + " revoked sharing with this PC at " + NoticeTime(notice.AtUtc) + "; its saved trust was removed here."
            : who + " refused this PC's directory access at " + NoticeTime(notice.AtUtc) + ".";
    }

    private IEnumerable<string> PairingNoticeLines() => UsablePairingNotices(SameObservationPairings()).Select(PairingNoticeText);

    // The refusal before any send, when the row's token no longer matches the read.
    internal const string RevokeStaleText = "That pairing changed after it was shown, so nothing was revoked. Press Refresh brokers and choose again.";

    // What a revoke answer reported. Every answer for a committed revoke says sharing was revoked here, whatever the other
    // broker said; only "notified" (its exact 204) confirms the removal there.
    internal static string RevokeReceiptBody(ControlResponse response)
    {
        if (response.Success != true) return "this PC's broker could not revoke sharing.";
        string code = response.Code ?? "";
        if (code == PeerRevokeNotice.Stale) return "the pairing had changed after it was shown, so nothing was revoked.";
        const string Here = "sharing was revoked here; ";
        if (!code.StartsWith(PeerRevokeNotice.PeerRevokedPrefix, StringComparison.Ordinal))
            return Here + "this worker version could not tell the other PC.";
        return Here + code[PeerRevokeNotice.PeerRevokedPrefix.Length..] switch
        {
            PeerRevokeNotice.Notified => "the other PC confirmed it removed this PC.",
            PeerRevokeNotice.NotSupported => "the other PC ran an older AgentBroker that could not be told.",
            PeerRevokeNotice.Refused => "the other PC refused the notice.",
            PeerRevokeNotice.Mismatch => "the other PC did not confirm removal of this pairing.",
            PeerRevokeNotice.Legacy => "no verifiable pairing ID was available, so the other PC was not told.",
            PeerRevokeNotice.NoAnswer => "the other PC did not answer in time.",
            PeerRevokeNotice.Unreachable => "the other PC could not be reached.",
            PeerRevokeNotice.TlsFailed => "the secure connection failed before the notice was sent.",
            _ => "telling the other PC failed."
        };
    }
}
