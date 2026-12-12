using System.Globalization;
using AgentBroker.Protocol;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

public sealed partial class AgentBrokerModule
{
    // PANE-POPUP (1.10.5, N-broker-pairing-popups-01). Discovery and pairing offers raise no question any more: the
    // "Another broker discovered" card and the "Share with" offer card are gone, with their prompt state. A discovered
    // broker shows only in the Brokers list. An incoming offer is a passive signal: the tray root reads "AgentBroker:
    // pairing request waiting" when the menu opens, and the live Pairing row names the requester. These are pure functions
    // of the current snapshot and clock, so nothing here can send a control request,
    // and no episode cache exists to keep in step. Approval stays an explicit press on one offer, in the pane or the tray,
    // after the owner compares the same complete code on both workstations.
    // Every unexpired offer with a usable identity, in the Brokers list's order.
    private PairingView[] WaitingOffers()
    {
        BrokerSnapshot? view = snapshot;
        if (view is null || !settings.Enabled) return [];
        DateTimeOffset now = McpNow();
        return view.PairingOffers.Where(offer => offer.ExpiresAt > now &&
            PairingIdentity(offer.Peer) is not null).OrderBy(offer => offer.ExpiresAt).ThenBy(offer => offer.RequestId).ToArray();
    }

    // An incoming request this workstation has not approved yet: the only offer that raises the passive signals.
    private PairingView[] IncomingOffers() => WaitingOffers().Where(offer => !offer.Outbound && !offer.LocalApproved).ToArray();

    // "Name (1a2b3c4d, until 2:32 pm)", with the certificate hint where the broker ID is paired under another certificate.
    private string OfferNames(PairingView[] offers, int limit = 4)
    {
        string names = string.Join(", ", offers.Take(limit).Select(offer => SafeBrokerName(offer.Peer) + " (" + ShortBrokerId(offer.Peer.BrokerId) +
            ", until " + NoticeTime(offer.ExpiresAt) +
            (CertificateDiffers(snapshot, offer.Peer) ? ", " + CertificateDiffersHint : "") + ")"));
        return offers.Length > limit ? names + " and " + (offers.Length - limit) + " more" : names;
    }

    // The live Pairing row's offer lines: who is waiting, in which direction and until when (the list's Detail holds only
    // the complete code), and the sharing scope, so it is visible on both workstations before either presses approve
    // (review LP-SAFE-2). The outgoing and approved-here lines never say "Pairing request waiting", which is the incoming
    // signal alone.
    private string PendingOfferText()
    {
        PairingView[] waiting = WaitingOffers();
        if (waiting.Length == 0) return "";
        // r5b (design H1): an offer the other broker already approved gets its own line, with its peer and deadline together, and
        // is not counted again in the generic waiting sentences. No code prefix, so the full code is what gets compared.
        PairingView[] remoteApproved = waiting.Where(offer => offer.RemoteApproved && !offer.LocalApproved).ToArray();
        PairingView[] incoming = waiting.Where(offer => !offer.Outbound && !offer.LocalApproved && !offer.RemoteApproved).ToArray();
        PairingView[] outgoing = waiting.Where(offer => offer.Outbound && !offer.LocalApproved && !offer.RemoteApproved).ToArray();
        PairingView[] approved = waiting.Where(offer => offer.LocalApproved && !offer.RemoteApproved).ToArray();
        // r5i (Codex L's review of defb7edb, finding 1): an open offer with both flags has both approvals recorded, which is not
        // a saved pairing (the worker keeps it open while its approval is in flight and after a failed save).
        PairingView[] bothRecorded = waiting.Where(offer => offer.LocalApproved && offer.RemoteApproved).ToArray();
        var parts = new List<string>();
        foreach (var offer in remoteApproved.Take(4))
            parts.Add(BrokerRowName(offer.Peer) + " approved. Compare the full code under Awaiting approval on both PCs, then press " +
                ApprovePairingLabel + " here before " + NoticeTime(offer.ExpiresAt) + ".");
        // r5d (Codex L, finding 4): no silent cap. Beyond four lines the rest are named together, each with its deadline. r5e
        // (Codex L's review of 449c64c2, finding 7): every one the list can show, not four and a count.
        if (remoteApproved.Length > 4)
            parts.Add(OfferNames(remoteApproved.Skip(4).ToArray(), BrokerGroupLimit) + " also approved. Compare each full code under Awaiting approval on both PCs, then press " +
                ApprovePairingLabel + " here before each one's time.");
        if (incoming.Length != 0)
            parts.Add((incoming.Length == 1 ? "Pairing request waiting from " : incoming.Length + " pairing requests waiting, from ") + OfferNames(incoming) + ".");
        if (outgoing.Length != 0) parts.Add("Your pairing request to " + OfferNames(outgoing) + " also needs approval here.");
        if (approved.Length != 0) parts.Add("Approved here; waiting for " + OfferNames(approved) + " to approve.");
        if (bothRecorded.Length != 0)
            parts.Add("Both approvals are recorded for " + OfferNames(bothRecorded) + "; an open offer does not show that either PC saved the pairing.");
        if (incoming.Length + outgoing.Length != 0)
            parts.Add("Press Refresh brokers, compare the full code under Awaiting approval on both workstations, then press Codes match: approve on both.");
        if (waiting.Any(offer => CertificateDiffers(snapshot, offer.Peer)))
            parts.Add("A request whose " + CertificateDiffersHint + " cannot complete while that pairing is saved.");
        parts.Add(PairingScopeSentence);
        return string.Join(" ", parts);
    }

    internal const string TrayRootWaitingLabel = "AgentBroker: pairing request waiting";

    // The tray's approve item for one current offer, worded from its flags as the Pairing line words them.
    private static string TrayApproveLabel(PairingView offer) => !offer.LocalApproved ? "Codes match; allow sharing"
        : offer.RemoteApproved ? "Both approvals recorded; retry confirmation" : "Waiting for the other broker; retry confirmation";

    internal const string TrayOfferGoneLabel = "This offer is no longer listed. Open the menu again for current offers.";

    // r5i (finding 5): a submenu is built when it first opens, which can be after its offer expired or was replaced. Its text
    // comes from that offer as the status and clock show it then, and its actions stay bound to that same offer.
    private TrayItem[] TrayOfferChildren(PairingView shown)
    {
        PairingView? offer = WaitingOffers().FirstOrDefault(current => current.RequestId == shown.RequestId &&
            current.VerificationCode == shown.VerificationCode && current.Peer == shown.Peer);
        if (offer is null) return [new TrayItem { Label = TrayOfferGoneLabel }];
        return [new TrayItem { Label = TrayApproveLabel(offer), Click = () => _ = ApproveOfferAsync(offer) },
            new TrayItem { Label = "Cancel pairing", Click = () => _ = CancelOfferAsync(offer) }];
    }

    // BSM-4 (1.10.5): mail waiting past the notice threshold for a busy session adds its own passive part, after the pairing
    // signal and never in place of it.
    private string TrayRootLabel()
    {
        string root = !shutDown && IncomingOffers().Length != 0 ? TrayRootWaitingLabel : "AgentBroker";
        return WaitingMailTrayLabel(root, WaitingMailSignalSessions());
    }
}
