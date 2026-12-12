using System.Globalization;
using System.Text.RegularExpressions;
using AgentBroker.Protocol;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

// Lane 1211-revoke r5h (DESIGN-r5h-notes.md S1 to S3, with Codex L's L34 clarifications): one property check per rule over a
// corpus of pairing schedules: every schedule in Codex L's transcripts (L18's 11, L23's six, L28's, L33's seven and its six tray
// schedules) and the shipping handshake schedules. A press that went straight to SendAsync there is a retained tray item here,
// the only other press that exists. After every step the pane is read through the real Init, pane, ListCard and tray delegates
// and compared with an oracle that never calls the renderer: rows, markers, notices and instructions come from the status and
// pairings read the fixture applied (its own model of which read belongs to the status on screen) and the injected clock;
// receipts come from a ledger of the presses the fixture made and the answers it released. A fresh module given only that
// status, read and clock must render the same first line, notices and rows. Each rule is one label, and its message counts the
// subcases that keep it from passing vacuously, with the rule's condition present and absent.
public sealed partial class AgentBrokerModule
{
    // Serves one connected status per run, then waits for that run's cancellation, so no background poll lands mid-schedule.
    private sealed class OnePollSupervisor(BrokerSnapshot view) : IWorkerSupervisor
    {
        private CancellationToken served;
        private bool any;
        public async Task<WorkerStatus> RefreshAsync(WorkerLaunch launch, CancellationToken token)
        {
            if (any && served == token) await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false);
            any = true; served = token;
            return new WorkerStatus(true, false, "standby", view);
        }
        public Task StopOwnedAsync(string dataDirectory, CancellationToken token) => Task.CompletedTask;
    }

    // r5i (Codex L's review of defb7edb, finding 7): each press is identified apart from what the module did with it: its number,
    // the operation and target the fixture meant, and the requests the test control actually received while it was dispatched.
    private sealed record HandshakePress(string Kind, string Text, DateTimeOffset At, long Sent, int Gen, int Number, string Operation,
        Guid? TargetId, PeerView? TargetPeer, int RequestsBefore)
    {
        internal ControlRequest[] Dispatched { get; set; } = [];
    }
    private sealed record HeldListPress(Task<string> Task, HandshakePress Press, TaskCompletionSource<ControlResponse> Hold, int RecordedAtStart);
    private sealed record HeldTrayPress(HandshakePress Press, TaskCompletionSource<ControlResponse> Hold);
    private sealed record HeldRefresh(Task<string> Task, long Id, TaskCompletionSource<ControlResponse> Hold, BrokerSnapshot View);

    // The oracle's own formatting and phrases, written apart from the renderer's helpers, so a mutated helper cannot move both.
    private static string OracleTime(DateTimeOffset at) => at.ToLocalTime().ToString("h:mm tt", CultureInfo.InvariantCulture).ToLowerInvariant();
    private static string OracleId(Guid id) => id.ToString("N")[..8];
    private static string OracleWho(PeerView peer) => peer.Name + " (" + OracleId(peer.BrokerId) + ")";
    private static string OracleUntil(PairingView offer) => offer.Peer.Name + " (" + OracleId(offer.Peer.BrokerId) + ", until " + OracleTime(offer.ExpiresAt);
    private static bool OracleIdentity(PeerView? peer) => peer is not null && peer.BrokerId != Guid.Empty &&
        peer.CertificateSha256 is { Length: 64 } certificate && certificate.All(Uri.IsHexDigit);
    private static string OracleKey(PeerView peer) => peer.BrokerId.ToString("N") + ":" + peer.CertificateSha256.ToUpperInvariant();

    private const string UnavailableOracle = "Paired broker status is unavailable. Wait for the worker or refresh status; if it stays unavailable, restart AgentBroker.";
    private const string DisabledOracle = "Enable AgentBroker to view paired brokers.";
    private const string CompareOracle = "Press Refresh brokers, compare the full code under Awaiting approval on both workstations, then press Codes match: approve on both.";
    private const string ScopeOracle = "Sharing starts when both workstations approve the same code.";
    private const string DeadlineOracle = "The deadline shown for this offer has passed, so nothing was sent. Press Refresh brokers to see its current state.";
    private const string RestartedOracle = "The broker restarted during that action. Press Refresh brokers to see the current state.";
    private const string OfferGoneOracle = "This offer is no longer listed, so nothing was sent. Press Refresh brokers to see the current state.";
    private const string TrayGoneOracle = "This offer is no longer listed. Open the menu again for current offers.";
    private static string TrayApproveOracle(PairingView offer) => !offer.LocalApproved ? "Codes match; allow sharing"
        : offer.RemoteApproved ? "Both approvals recorded; retry confirmation" : "Waiting for the other broker; retry confirmation";

    // S3 (r5i, Codex L's review of defb7edb, finding 7): the whole first line from the fixture's status and clock, written apart
    // from the renderer, so any sentence it adds (an instruction above all) is a miss whatever its wording, healthy empty included.
    private static string OracleFirstLine(BrokerSnapshot? view, bool enabled, DateTimeOffset clock)
    {
        if (view is null || !enabled) return enabled ? UnavailableOracle : DisabledOracle;
        if (view.AdapterNotes is not null || view.PeerClocks is not null || view.Paired.Concat(view.PairingOffers.Select(offer => offer.Peer))
                .Any(peer => peer.Name.Length is 0 or > 20 || !peer.Name.All(ch => ch is >= ' ' and <= '~' and not '&')))
            throw new InvalidOperationException("The first-line oracle has no phrase for notes, clocks or unusual names.");
        string? Key(PeerView peer) => OracleIdentity(peer) ? OracleKey(peer) : null;
        PeerView[] paired = view.Paired.Where(OracleIdentity).OrderBy(peer => peer.Name, StringComparer.OrdinalIgnoreCase).ThenBy(peer => peer.BrokerId).ToArray();
        string summary = paired.Length == 0 ? "" : "Paired with " + string.Join(", ", paired.Take(4).Select(peer => peer.Name)) +
            (paired.Length > 4 ? " and " + (paired.Length - 4) + " more" : "") + ". Trust is saved on this PC; current reachability is not verified.";
        var health = view.Paired.OrderBy(peer => peer.Name, StringComparer.OrdinalIgnoreCase).ThenBy(peer => peer.BrokerId).Take(32)
            .Select(peer => OracleWho(peer) + ": Clock: not checked by this worker.").ToList();
        if (view.Paired.Length > 32) health.Add("Showing 32 of " + view.Paired.Length + " saved brokers.");
        string text = (summary.Length != 0 ? summary : "No paired brokers. Pairing saves trust after both workstations approve.") +
            (health.Count != 0 ? " " + string.Join(" ", health) : "");
        PairingView[] live = view.PairingOffers.Where(offer => offer.ExpiresAt > clock && OracleIdentity(offer.Peer))
            .OrderBy(offer => offer.ExpiresAt).ThenBy(offer => offer.RequestId).ToArray();
        if (live.Length == 0) return text;
        bool differs(PeerView peer) => view.Paired.Any(other => other.BrokerId == peer.BrokerId && Key(other) != Key(peer));
        string names(IEnumerable<PairingView> offers, int limit = 4)
        {
            PairingView[] all = offers.ToArray();
            return string.Join(", ", all.Take(limit).Select(offer => OracleUntil(offer) + (differs(offer.Peer) ? ", certificate differs from the paired one" : "") + ")")) +
                (all.Length > limit ? " and " + (all.Length - limit) + " more" : "");
        }
        PairingView[] remote = live.Where(offer => offer.RemoteApproved && !offer.LocalApproved).ToArray();
        PairingView[] incoming = live.Where(offer => !offer.Outbound && !offer.LocalApproved && !offer.RemoteApproved).ToArray();
        PairingView[] outgoing = live.Where(offer => offer.Outbound && !offer.LocalApproved && !offer.RemoteApproved).ToArray();
        PairingView[] here = live.Where(offer => offer.LocalApproved && !offer.RemoteApproved).ToArray();
        PairingView[] both = live.Where(offer => offer.LocalApproved && offer.RemoteApproved).ToArray();
        var parts = remote.Take(4).Select(offer => OracleWho(offer.Peer) + " approved. Compare the full code under Awaiting approval on both PCs, then press Codes match: approve here before " +
            OracleTime(offer.ExpiresAt) + ".").ToList();
        if (remote.Length > 4) parts.Add(names(remote.Skip(4), 32) + " also approved. Compare each full code under Awaiting approval on both PCs, then press Codes match: approve here before each one's time.");
        if (incoming.Length != 0) parts.Add((incoming.Length == 1 ? "Pairing request waiting from " : incoming.Length + " pairing requests waiting, from ") + names(incoming) + ".");
        if (outgoing.Length != 0) parts.Add("Your pairing request to " + names(outgoing) + " also needs approval here.");
        if (here.Length != 0) parts.Add("Approved here; waiting for " + names(here) + " to approve.");
        if (both.Length != 0) parts.Add("Both approvals are recorded for " + names(both) + "; an open offer does not show that either PC saved the pairing.");
        if (incoming.Length + outgoing.Length != 0) parts.Add(CompareOracle);
        if (live.Any(offer => differs(offer.Peer))) parts.Add("A request whose certificate differs from the paired one cannot complete while that pairing is saved.");
        parts.Add(ScopeOracle + " Pairing shares current and future discoverable sessions; private sessions stay hidden and muted sessions cannot receive.");
        string offers = string.Join(" ", parts);
        return summary.Length != 0 ? offers + " " + text : health.Count == 0 ? offers : offers + " " + string.Join(" ", health);
    }

    // A read the oracle may use: a successful pairings answer from the broker identity of the status it was applied with.
    private static PairingsView? OracleRead(BrokerSnapshot? status, ControlResponse? answer) =>
        status is not null && answer is { Success: true, Code: "ok", Pairings: { } view } && view.BrokerId == status.BrokerId &&
        view.Pairings is not null && view.Notices is not null ? view : null;

    // S1 (L34 point 1): the read's one row for exactly this listed peer, which must carry a token (r5i: the count comes first), and
    // the newest refusal from the same identity carrying that token.
    private static PairingNoticeView? OracleRefusal(PairingsView? read, PeerView peer)
    {
        if (read is null || !OracleIdentity(peer)) return null;
        PairingTokenView[] rows = read.Pairings.Where(row => row is not null && row.Peer == peer).ToArray();
        if (rows.Length != 1 || rows[0].Token == Guid.Empty) return null;
        return read.Notices.Where(notice => notice is not null && notice.Kind == PairingNoticeView.RefusedByPeer && notice.Token == rows[0].Token &&
                notice.BrokerId == peer.BrokerId && string.Equals(notice.CertificateSha256, peer.CertificateSha256, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(notice => notice.AtUtc).FirstOrDefault();
    }

    private static string[] OracleNotices(PairingsView? read) => read is null ? [] : read.Notices
        .Where(notice => notice is not null && (notice.Kind == PairingNoticeView.RevokedByPeer || notice.Kind == PairingNoticeView.RefusedByPeer) &&
            OracleIdentity(new PeerView(notice.BrokerId, notice.Name ?? "", "", notice.CertificateSha256 ?? "")))
        .OrderBy(notice => notice.Kind == PairingNoticeView.RefusedByPeer ? 0 : 1).ThenByDescending(notice => notice.AtUtc).Take(32)
        .OrderBy(notice => notice.AtUtc)
        .Select(notice => notice.Name + " (" + OracleId(notice.BrokerId) + ")" + (notice.Kind == PairingNoticeView.RevokedByPeer
            ? " revoked sharing with this PC at " + OracleTime(notice.AtUtc) + "; its saved trust was removed here."
            : " refused this PC's directory access at " + OracleTime(notice.AtUtc) + ".")).ToArray();

    // S2: what each answer reported, as the design's receipts word it (L34 point 2).
    private static string OracleBody(string kind, ControlResponse answer) => (kind, answer.Success, answer.Code) switch
    {
        ("Approval", true, "paired") => "both workstations approved the pairing.",
        ("Approval", true, "paired_local") => "this PC saved the pairing; the answer did not confirm a save on the other PC.",
        ("Approval", true, "approved_waiting") => "this PC recorded the approval for this offer; its broker had no confirmation of the other PC's approval when it answered.",
        ("Approval", true, "ok") => "this PC's broker accepted the approval and reported no outcome (an older worker).",
        ("Approval", false, "approval_no_answer") => "the other PC did not answer.",
        ("Approval", false, "offer_expired") => "the offer had expired on this PC.",
        ("Approval", false, "offer_ended") => "the offer had ended on this PC, and nothing was saved here under it.",
        ("Approval", false, "approval_save_failed") => "both approvals arrived, but this PC could not save the pairing.",
        ("Approval", false, "approval_peer_save_failed") => "both approvals arrived, but the other PC could not save the pairing.",
        ("Approval", false, "approval_local_state_unknown") => "this PC's broker could not read its own saved pairing record, so it could not tell whether this approval saved anything.",
        ("Approval", false, "approval_peer_state_unknown") => "the other PC could not read its own saved state after both approvals; nothing was saved on this PC.",
        ("Approval", false, "pairing_witness_exhausted") => "this PC's pairing record could not issue another pairing, so nothing was saved here; the other PC may have saved it.",
        ("Approval", false, "approval_peer_witness_exhausted") => "the other PC's pairing record could not issue another pairing, so neither PC saved it.",
        ("Approval", false, "approval_refused") => "the other PC refused this approval.",
        ("Approval", false, "pairing_identity_changed") => "the other PC's identity differed from this offer's, so nothing was saved here.",
        ("Approval", false, "approval_tls_failed") => "the secure connection to the other PC failed, so the approval was not sent.",
        ("Approval", false, "approval_cancelled") => "this PC's broker stopped before the other PC answered.",
        ("Approval", false, _) => "this PC's broker reported that the approval failed.",
        ("Cancel", true, _) => "this PC's broker removed the offer or found it already gone; cancelling removed no saved trust.",
        ("Cancel", false, _) => "this PC's broker could not cancel the offer.",
        ("Pairing request", true, _) => "this PC's broker accepted the request; it may have reused an offer already open.",
        ("Pairing request", false, "pairing_in_progress") => "both brokers requested pairing at the same time.",
        ("Pairing request", false, "pairing_network_timeout") => "the pairing request timed out.",
        ("Pairing request", false, "pairing_identity_refused") => "the pairing identity verification failed.",
        ("Pairing request", false, _) => "this PC's broker could not complete the request.",
        ("Revoke", true, "peer_revoked_notified") => "sharing was revoked here; the other PC confirmed it removed this PC.",
        ("Revoke", true, "peer_revoked_legacy") => "sharing was revoked here; no verifiable pairing ID was available, so the other PC was not told.",
        _ => throw new InvalidOperationException("The oracle has no phrase for " + kind + " " + answer.Code + ".")
    };

    private const string ReceiptTime = "(?:1[0-2]|[1-9]):[0-5][0-9] (?:am|pm)";
    private static readonly Regex ReceiptGrammar = new(
        @"^(?:(?:Approval|Cancel) for [^,()]+ \([0-9a-f]{8}\), code [0-9A-F]{8}(?: [0-9A-F]{8}){3}|(?:Pairing request|Revoke) for [^,()]+ \([0-9a-f]{8}\)), pressed " + ReceiptTime +
        "(?:, answered " + ReceiptTime + @": [a-z][^\n]*\.|, no answer from this PC's broker by " + ReceiptTime + @"\.|: not sent, because the offer's deadline of " + ReceiptTime + @" had been reached\.)$");
    private static readonly Regex ReceiptImperative = new(@"\b(?:[Pp]ress|[Cc]ompare|[Cc]heck|[Cc]opy|[Rr]estart|[Rr]etry|again|[Rr]efresh|[Ww]ait|[Ee]nable|[Uu]se|[Tt]ick|[Nn]ever|[Tt]ry)\b");
    private static readonly Regex ReceiptPresent = new(@"\b(?:is|are|remains|still|now|currently|waiting|[Pp]aired|[Ss]ending)\b|has started|\b[Ss]ent at\b");
    private static readonly Regex ReceiptCode = new(@"[0-9A-F]{8}(?: [0-9A-F]{8}){3}");
    private static readonly Regex ReceiptBroker = new(@"\([0-9a-f]{8}\)");

    private static void RunHandshakeChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        string cert(char ch) => new(ch, 64);
        var x = new PeerView(Guid.NewGuid(), "Xray", "https://192.0.2.51:7433/", cert('A'));
        var y = new PeerView(Guid.NewGuid(), "Yankee", "https://192.0.2.52:7433/", cert('B'));
        var now = new DateTimeOffset(2026, 12, 11, 21, 7, 0, TimeSpan.Zero);
        const string codeX = "01234567 89ABCDEF FEDCBA98 76543210", codeY = "AAAAAAAA BBBBBBBB CCCCCCCC DDDDDDDD";
        var offerX = new PairingView(Guid.NewGuid(), x, codeX, now.AddMinutes(4), false, RemoteApproved: true);
        var offerY = new PairingView(Guid.NewGuid(), y, codeY, now.AddMinutes(3), false);
        var near = new PairingView(Guid.NewGuid(), x, codeX, now.AddSeconds(30), false);
        var empty = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", "https://192.0.2.10:7433/",
            [], [], [], [], new Dictionary<string, string>(), cert('E'));
        var waitingNear = empty with { PairingOffers = [near] };
        var saved = empty with { Paired = [x] };
        Guid tokenA = Guid.NewGuid(), tokenB = Guid.NewGuid(), pairB = Guid.NewGuid();
        ControlResponse Read(PeerView peer, Guid pairId, Guid token, params PairingNoticeView[] notices) =>
            new(true, "ok", Pairings: new(empty.BrokerId, [new(peer, token, pairId)], notices));
        ControlResponse PairAnswer(Guid pairId, Guid token, params PairingNoticeView[] notices) => Read(x, pairId, token, notices);
        PairingNoticeView Refusal(PeerView peer, Guid token, DateTimeOffset at) =>
            new(peer.BrokerId, peer.Name, peer.CertificateSha256, PairingNoticeView.RefusedByPeer, at, token);
        static ControlResponse No(string code) => new(false, code);
        ControlResponse waitingAnswer = new(true, PairApproveOutcome.ApprovedWaiting, empty with { PairingOffers = [near with { LocalApproved = true }] });
        ControlResponse notified = new(true, PeerRevokeNotice.PeerRevokedPrefix + PeerRevokeNotice.Notified, empty);

        string storage = Path.Combine(Path.GetTempPath(), "agentbroker-handshake-synthetic");
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(storage));
        host.SettingsFor(Id).Set("enabled", "true");
        var control = new PaneControl();
        var module = new AgentBrokerModule(control, new OnePollSupervisor(empty)) { ClientSetup = new(new TestClientCommand()) };
        DateTimeOffset clock = now;
        module.McpNow = () => clock;

        // The fixture's model of the screen: the status applied last, the read applied with it (null when that status kept an
        // earlier read or had none), the read the module holds at all, and the observation order that decides which wins.
        BrokerSnapshot? shownS = null;
        ControlResponse? shownRaw = null, lastRaw = null;
        long modelNext = 0, modelApplied = 0;
        int modelGen = 0;
        bool enabled = true;
        var ledger = new List<string>();
        int recorded = 0, approvesExpected = 0, pressNumber = 0;
        // r5i (finding 7): what the test control answered to each request it received, and every offer the fixture has shown.
        var answered = new List<(ControlRequest Request, ControlResponse? Response)>();
        var knownOffers = new Dictionary<Guid, PairingView>();
        string schedule = "", step = "";
        int schedules = 0, steps = 0;
        var misses = new Dictionary<string, List<string>> { ["S1"] = [], ["S2R"] = [], ["S2B"] = [], ["S3"] = [] };
        var missCount = new Dictionary<string, int> { ["S1"] = 0, ["S2R"] = 0, ["S2B"] = 0, ["S3"] = 0 };
        int markerShown = 0, markerWithheld = 0, noticeShown = 0, noticeWithheld = 0, disagree = 0, purity = 0, inconsistentRows = 0;
        int maxReceipts = 0, evicted = 0, noAnswers = 0, notSentQuiet = 0, restarts = 0, emptySteps = 0;
        int buttons = 0, interleaved = 0, refusedButtons = 0, restartedButtons = 0, goneButtons = 0, targetChecks = 0;
        int liveSteps = 0, noLiveSteps = 0, atDeadline = 0, pastDeadline = 0, unavailableSteps = 0, disabledSteps = 0, approvedHere = 0, outbound = 0;
        int healthyEmpty = 0, bothRecorded = 0, lateLive = 0, lateGone = 0;
        bool rowRefused = false, rowsQuiet = true;
        string expiredRow = "";
        var rowTexts = new List<string>();

        void Miss(string rule, string detail)
        {
            missCount[rule]++;
            if (misses[rule].Count < 3) misses[rule].Add(schedule + " after " + step + ": " + detail.Replace('\n', '|'));
        }
        long Alloc() => ++modelNext;
        void Show(long id, BrokerSnapshot? view, ControlResponse? read, bool keepsRead = false)
        {
            if (id < modelApplied) return;
            modelApplied = id;
            shownS = view;
            foreach (var offer in view?.PairingOffers ?? []) knownOffers[offer.RequestId] = offer;
            shownRaw = view is null || keepsRead ? null : read;
            if (view is null) lastRaw = null;
            else if (!keepsRead) lastRaw = read;
        }
        void ModelRestart() { modelGen++; ledger.Clear(); shownS = null; shownRaw = null; lastRaw = null; }
        void Record(string receipt)
        {
            recorded++;
            ledger.Insert(0, receipt);
            if (ledger.Count > 5) { ledger.RemoveRange(5, ledger.Count - 5); evicted++; }
        }
        static bool IsReceipt(string line) => line.Contains(", pressed ", StringComparison.Ordinal);

        try
        {
            module.Init(host);
            Pump(() => module.snapshot is not null, dispatcher);
            Show(Alloc(), empty, null);
            OptionsPane pane = host.OptionsPanes.Single();
            ListCard card = pane.Lists!.Single();
            string[] Receipts() => pane.Load()["pairingStatus"].Split('\n').Skip(1).Where(IsReceipt).ToArray();

            List<(string Group, string Label, string Detail, DateTimeOffset? Marker)> OracleRows(BrokerSnapshot? view, PairingsView? read)
            {
                var rows = new List<(string Group, string Label, string Detail, DateTimeOffset? Marker)>();
                if (view is null || !enabled) return rows;
                var seen = new HashSet<string>();
                foreach (var offer in view.PairingOffers.Where(offer => OracleIdentity(offer.Peer)).OrderBy(offer => offer.ExpiresAt).ThenBy(offer => offer.RequestId).Take(32))
                { seen.Add(OracleKey(offer.Peer)); rows.Add(("Awaiting approval", offer.Peer.Name, offer.VerificationCode, null)); }
                foreach (var peer in view.Paired.Where(peer => OracleIdentity(peer) && seen.Add(OracleKey(peer))).ToArray()
                    .OrderBy(peer => peer.Name, StringComparer.OrdinalIgnoreCase).ThenBy(peer => peer.BrokerId).Take(32))
                    rows.Add(("Paired", OracleId(peer.BrokerId) + " " + peer.Name, "", OracleRefusal(read, peer)?.AtUtc));
                foreach (var peer in view.Discovered.Where(peer => peer.BrokerId != view.BrokerId && OracleIdentity(peer) && seen.Add(OracleKey(peer))).ToArray()
                    .OrderBy(peer => peer.Name, StringComparer.OrdinalIgnoreCase).ThenBy(peer => peer.BrokerId).Take(32))
                    rows.Add(("Discovered", OracleId(peer.BrokerId) + " " + peer.Name,
                        view.Paired.Any(paired => paired.BrokerId == peer.BrokerId) ? "certificate differs from the paired one" : "not paired", null));
                return rows;
            }

            void Observe(string name)
            {
                step = name; steps++;
                var values = pane.Load();
                string[] lines = values["pairingStatus"].Split('\n');
                string first = lines[0];
                string[] receipts = lines.Skip(1).Where(IsReceipt).ToArray();
                string[] notices = lines.Skip(1).Where(line => !IsReceipt(line)).ToArray();
                PairingsView? read = OracleRead(shownS, shownRaw), held = OracleRead(shownS, lastRaw);

                // S1: the first line, the notices and the rows are a function of the status, its own read and the clock.
                if (!ReferenceEquals(module.snapshot, shownS)) Miss("S1", "the applied status is not the one the fixture applied last");
                string[] wantNotices = enabled ? OracleNotices(read) : [];
                if (!notices.SequenceEqual(wantNotices)) Miss("S1", "notices [" + string.Join(" | ", notices) + "], expected [" + string.Join(" | ", wantNotices) + "]");
                if (wantNotices.Length != 0) noticeShown++;
                if (read is null && OracleNotices(held).Length != 0) noticeWithheld++;
                if (first.Contains(", pressed ", StringComparison.Ordinal) || first.Contains("refused this PC", StringComparison.Ordinal) ||
                    first.Contains("revoked sharing", StringComparison.Ordinal))
                    Miss("S1", "the first line carries a receipt or a notice: " + first);
                PeerView[] paired = shownS is null ? [] : shownS.Paired.Where(OracleIdentity).ToArray();
                IReadOnlyList<ListItem> rows = card.LoadItems();
                var wantRows = OracleRows(shownS, read);
                bool rowsMatch = rows.Count == wantRows.Count && rows.Zip(wantRows).All(pair => pair.First.Group == pair.Second.Group &&
                    pair.First.Label == pair.Second.Label && !pair.First.Detail.Contains("revoked", StringComparison.Ordinal) &&
                    (pair.Second.Group == "Paired"
                        ? (pair.Second.Marker is { } at ? pair.First.Detail.EndsWith(", refused this PC at " + OracleTime(at), StringComparison.Ordinal)
                            : !pair.First.Detail.Contains("refused", StringComparison.Ordinal))
                        : pair.First.Detail == pair.Second.Detail));
                if (!rowsMatch) Miss("S1", "rows [" + string.Join(" | ", rows.Select(row => row.Group + ": " + row.Label + ": " + row.Detail)) + "]");
                markerShown += wantRows.Count(row => row.Marker is not null);
                if (shownS is not null)
                {
                    markerWithheld += paired.Count(peer => OracleRefusal(read, peer) is null && OracleRefusal(held, peer) is not null);
                    if (read is not null && read.Pairings.Any(row => row is not null && shownS.Paired.All(peer => peer != row.Peer))) disagree++;
                    if (read is not null) inconsistentRows += paired.Count(peer => read.Pairings.Count(row => row is not null && row.Peer == peer) > 1 &&
                        read.Notices.Any(notice => notice is not null && notice.Kind == PairingNoticeView.RefusedByPeer && notice.Token != Guid.Empty &&
                            read.Pairings.Any(row => row is not null && row.Peer == peer && row.Token == notice.Token)));
                }
                if (enabled)
                {
                    // r5i (finding 7): a new module for every observation, given only this status, its read and the clock.
                    (string Field, string[] Rows) fresh = FreshRender();
                    string mine = string.Join("\n", notices.Prepend(first));
                    bool sameRows = rows.Select(row => row.Group + "|" + row.Label + "|" + row.Detail).SequenceEqual(fresh.Rows);
                    if (fresh.Field != mine || !sameRows) Miss("S1", "a fresh module given the same status, read and clock renders " + fresh.Field + " (rows equal " + sameRows + "), this one " + mine);
                    purity++;
                }

                // S2: the receipts are the ledger's, in order, worded in the past tense, and nowhere else but the tray's newest.
                if (!receipts.SequenceEqual(ledger)) Miss("S2R", "receipts [" + string.Join(" | ", receipts) + "], expected [" + string.Join(" | ", ledger) + "]");
                if (lines.Skip(1).TakeWhile(IsReceipt).Count() != receipts.Length) Miss("S2R", "a receipt below a notice");
                foreach (string line in receipts)
                {
                    if (!ReceiptGrammar.IsMatch(line)) Miss("S2R", "not one receipt: " + line);
                    if (ReceiptImperative.Match(line) is { Success: true } command) Miss("S2R", "an instruction (" + command.Value + "): " + line);
                    if (ReceiptPresent.Match(line) is { Success: true } claim) Miss("S2R", "a current-state word (" + claim.Value + "): " + line);
                    if (ReceiptCode.Matches(line).Count > 1 || ReceiptBroker.Matches(line).Count > 1) Miss("S2R", "another offer or press: " + line);
                }
                if (values["status"].Contains(", pressed ", StringComparison.Ordinal)) Miss("S2R", "a receipt in Status: " + values["status"]);
                TrayItem[] tray = module.BuildTray().ToArray();
                string[] trayReceipts = tray.Where(item => IsReceipt(item.Label)).Select(item => item.Label).ToArray();
                if (!trayReceipts.SequenceEqual(ledger.Take(1))) Miss("S2R", "tray receipts [" + string.Join(" | ", trayReceipts) + "]");
                maxReceipts = Math.Max(maxReceipts, receipts.Length);
                if (receipts.Length == 0 && shownS is not null) emptySteps++;

                // S3: instructions from the status and the clock only; nothing offered or sent at or after a deadline.
                PairingView[] live = shownS is null || !enabled ? [] : shownS.PairingOffers.Where(offer => offer.ExpiresAt > clock && OracleIdentity(offer.Peer))
                    .OrderBy(offer => offer.ExpiresAt).ThenBy(offer => offer.RequestId).ToArray();
                if (shownS is null)
                {
                    if (first != (enabled ? UnavailableOracle : DisabledOracle)) Miss("S3", "no status: " + first);
                    if (enabled) unavailableSteps++; else disabledSteps++;
                }
                else
                {
                    // r5i (finding 7): the whole line, so no sentence outside what the status and the clock give can pass.
                    string wantFirst = OracleFirstLine(shownS, enabled, clock);
                    if (first != wantFirst) Miss("S3", "first line " + first + ", expected " + wantFirst);
                    PairingView[] needing = live.Where(offer => !offer.LocalApproved && !offer.RemoteApproved).ToArray();
                    PairingView[] here = live.Where(offer => offer.LocalApproved).ToArray();
                    if (live.Length == 0 && shownS.Paired.Length == 0) healthyEmpty++;
                    if (here.Any(offer => offer.RemoteApproved)) bothRecorded++;
                    if (live.Length != 0) liveSteps++; else noLiveSteps++;
                    if (shownS.PairingOffers.Any(offer => offer.ExpiresAt == clock)) atDeadline++;
                    if (shownS.PairingOffers.Any(offer => offer.ExpiresAt < clock)) pastDeadline++;
                    if (here.Length != 0) approvedHere++;
                    if (needing.Any(offer => offer.Outbound)) outbound++;
                }
                string root = host.TrayItems.Single().DynamicText!();
                if (root.StartsWith("AgentBroker: pairing request waiting", StringComparison.Ordinal) != live.Any(offer => !offer.Outbound && !offer.LocalApproved))
                    Miss("S3", "tray root " + root);
                string[] trayOffers = tray.Where(item => item.Label.StartsWith("Pairing code ", StringComparison.Ordinal))
                    .Select(item => item.Label + " > " + string.Join(" | ", item.BuildChildren!().Select(child => child.Label))).ToArray();
                string[] wantTray = live.Take(32).Select(offer => "Pairing code " + offer.VerificationCode + " for " + offer.Peer.Name + " > " +
                    TrayApproveOracle(offer) + " | Cancel pairing").ToArray();
                if (!trayOffers.SequenceEqual(wantTray)) Miss("S3", "tray offers [" + string.Join(" | ", trayOffers) + "]");
                int approves = control.Requests.Count(request => request.Operation == "pair-approve");
                if (approves != approvesExpected) Miss("S3", "pair-approve sent " + approves + " times, expected " + approvesExpected);
            }

            (string Field, string[] Rows) FreshRender()
            {
                var freshHost = new TestHost();
                freshHost.UseStorage(Id, new TestStorage(storage));
                freshHost.SettingsFor(Id).Set("enabled", "true");
                var fresh = new AgentBrokerModule(new PaneControl(), new OnePollSupervisor(shownS ?? empty)) { ClientSetup = new(new TestClientCommand()), McpNow = () => clock };
                try
                {
                    fresh.Init(freshHost);
                    Pump(() => fresh.snapshot is not null, dispatcher);
                    fresh.ApplyStatus(shownS is null ? new(false, false, "worker_unresponsive", null) : new(true, false, "standby", shownS),
                        fresh.NextObservation(), null, shownS is null ? null : shownRaw);
                    OptionsPane freshPane = freshHost.OptionsPanes.Single();
                    return (freshPane.Load()["pairingStatus"], freshPane.Lists!.Single().LoadItems().Select(row => row.Group + "|" + row.Label + "|" + row.Detail).ToArray());
                }
                finally { fresh.Shutdown(); Pump(() => fresh.pending.IsCompleted, dispatcher); }
            }

            // r5i (finding 5): a submenu first opened late shows its offer as the status and clock give it now, or that it is gone.
            void LateSubmenu(TrayItem parent, PairingView offer)
            {
                TrayItem[] children = parent.BuildChildren!().ToArray();
                PairingView? current = shownS is null || !enabled ? null : shownS.PairingOffers.FirstOrDefault(candidate => candidate.ExpiresAt > clock &&
                    OracleIdentity(candidate.Peer) && candidate.RequestId == offer.RequestId && candidate.VerificationCode == offer.VerificationCode && candidate.Peer == offer.Peer);
                string[] want = current is null ? [TrayGoneOracle] : [TrayApproveOracle(current), "Cancel pairing"];
                if (!children.Select(child => child.Label).SequenceEqual(want) || children.Any(child => (child.Click is null) != (current is null)))
                    Miss("S3", "a submenu opened late shows [" + string.Join(" | ", children.Select(child => child.Label)) + "], expected [" + string.Join(" | ", want) + "]");
                if (current is null) lateGone++; else lateLive++;
            }

            // Presses, each identified at its press time; its receipt comes from what the test control received and answered for it.
            void Script(string operation, ControlResponse? answer, Exception? fault = null, Action? during = null)
            {
                control.Pending = null;
                control.Respond = request =>
                {
                    if (request.Operation != operation) return new(true, "ok");
                    during?.Invoke();
                    answered.Add((request, answer));
                    return answer ?? throw (fault ?? new IOException("synthetic lost answer"));
                };
            }
            string OfferSubject(PairingView offer) => OracleWho(offer.Peer) + ", code " + offer.VerificationCode;
            Func<ListItem, bool> RowOf(PairingView offer) => row => row.Id.Contains(offer.RequestId.ToString("N"), StringComparison.Ordinal);
            HandshakePress Begin(string kind, string subject, string operation, Guid? targetId = null, PeerView? targetPeer = null)
            {
                if (kind == "Approval") approvesExpected++;
                return new(kind, kind + " for " + subject, clock, Alloc(), modelGen, ++pressNumber, operation, targetId, targetPeer, control.Requests.Count);
            }
            HandshakePress BeginOffer(string kind, PairingView offer)
            {
                knownOffers[offer.RequestId] = offer;
                return Begin(kind, OfferSubject(offer), kind == "Cancel" ? "pair-reject" : "pair-approve", targetId: offer.RequestId);
            }
            // The pairing requests the control received since the press began; called right after its synchronous dispatch.
            void Bind(HandshakePress press) => press.Dispatched = control.Requests.Skip(press.RequestsBefore).Where(request =>
                request.Operation is "pair-request" or "pair-approve" or "pair-reject" || request.Operation == ControlProtocol.PeerRevokeNotifyOperation ||
                request.Operation == ControlProtocol.PeerRevokeOperation).ToArray();
            void Complete(HandshakePress press, ControlResponse? answer)
            {
                if (press.Gen != modelGen) return;
                // r5i (finding 7): the receipt the ledger expects is built from the request the control actually received for this press
                // and the answer it gave that request, and the request must be the press's own operation and target.
                ControlRequest? sent = press.Dispatched.FirstOrDefault();
                targetChecks++;
                if (sent is null || sent.Operation != press.Operation || press.Dispatched.Length != 1 ||
                    (press.TargetId is { } id && sent.Id != id) || (press.TargetPeer is { } target && sent.Peer != target))
                    Miss("S2R", "press " + press.Number + " (" + press.Text + ", " + press.Operation + ") made the control receive [" +
                        string.Join(" | ", press.Dispatched.Select(request => request.Operation + " " + request.Id + " " + request.Peer?.Name)) + "]");
                if (sent is not null && answered.LastOrDefault(entry => ReferenceEquals(entry.Request, sent)) is { Request: not null } logged)
                {
                    if (!Equals(logged.Response, answer)) Miss("S2R", "press " + press.Number + "'s request was answered " + logged.Response?.Code + ", planned " + answer?.Code);
                    answer = logged.Response;
                }
                string subject = sent is null ? press.Text[(press.Kind.Length + 5)..]
                    : sent.Operation is "pair-approve" or "pair-reject" ? (knownOffers.TryGetValue(sent.Id, out var target2) ? OfferSubject(target2) : "an unknown request " + sent.Id)
                    : sent.Peer is { } named ? OracleWho(named) : "no peer";
                if (answer is { Success: true, Snapshot: { } view }) Show(press.Sent, view, null, keepsRead: true);
                if (answer is null) noAnswers++;
                Record(press.Kind + " for " + subject + ", pressed " + OracleTime(press.At) + (answer is null
                    ? ", no answer from this PC's broker by " + OracleTime(clock) + "."
                    : ", answered " + OracleTime(clock) + ": " + OracleBody(press.Kind, answer)));
            }
            // S2: the list button returns exactly the receipt its own completion added, or a fixed text when nothing was added.
            void ButtonCheck(string button, string[] before, HandshakePress? press, string? constant)
            {
                buttons++;
                string[] after = Receipts();
                bool ok = constant is not null ? button == constant && after.SequenceEqual(before)
                    : press is not null && after.Length != 0 && after[0] == button && after.Skip(1).SequenceEqual(before.Take(4)) &&
                        button.StartsWith(press.Text + ", pressed " + OracleTime(press.At), StringComparison.Ordinal);
                if (!ok) Miss("S2B", "button \"" + button + "\" against receipts [" + string.Join(" | ", after) + "]" + (constant is null ? "" : ", expected \"" + constant + "\""));
            }
            string ListPress(string label, Func<ListItem, bool> pick, string operation, string kind, string subject, ControlResponse? answer,
                Exception? fault = null, Action? during = null, Guid? targetId = null, PeerView? targetPeer = null)
            {
                Script(operation, answer, fault, during);
                string[] before = Receipts();
                HandshakePress press = Begin(kind, subject, operation, targetId, targetPeer);
                string button = PressBrokerAction(pane, label, pick);
                Bind(press);
                control.Respond = null;
                Complete(press, answer);
                ButtonCheck(button, before, press, null);
                return button;
            }
            string ListApprove(PairingView offer, ControlResponse? answer, Exception? fault = null)
            {
                knownOffers[offer.RequestId] = offer;
                if (clock < offer.ExpiresAt) return ListPress(ApprovePairingLabel, RowOf(offer), "pair-approve", "Approval", OfferSubject(offer), answer, fault, targetId: offer.RequestId);
                string[] before = Receipts();
                string refusal = PressBrokerAction(pane, ApprovePairingLabel, RowOf(offer));
                ButtonCheck(refusal, before, null, DeadlineOracle);
                refusedButtons++;
                return refusal;
            }
            string ListCancel(PairingView offer, ControlResponse? answer, Action? during = null) =>
                ListPress(CancelPairingLabel, RowOf(offer), "pair-reject", "Cancel", OfferSubject(offer), answer, during: during, targetId: offer.RequestId);
            HeldListPress BeginListApprove(PairingView offer)
            {
                foreach (var item in card.LoadItems()) card.SetChecked(item.Id, RowOf(offer)(item));
                var hold = new TaskCompletionSource<ControlResponse>();
                HandshakePress press = BeginOffer("Approval", offer);
                control.Pending = hold;
                Task<string> task = card.Actions.Single(action => action.Label == ApprovePairingLabel).InvokeAsync();
                control.Pending = null;
                Bind(press);
                return new(task, press, hold, recorded);
            }
            string FinishList(HeldListPress held, ControlResponse? answer)
            {
                string[] before = Receipts();
                bool other = recorded > held.RecordedAtStart;
                if (answer is null) held.Hold.SetException(new IOException("synthetic lost answer")); else held.Hold.SetResult(answer);
                Pump(() => held.Task.IsCompleted, dispatcher);
                string button = held.Task.GetAwaiter().GetResult();
                bool restarted = held.Press.Gen != modelGen;
                Complete(held.Press, answer);
                ButtonCheck(button, before, held.Press, restarted ? RestartedOracle : null);
                if (restarted) restartedButtons++;
                else if (other) interleaved++;
                return button;
            }
            TrayItem TrayFor(PairingView offer, bool cancel) => module.BuildTray()
                .Single(item => item.Label == "Pairing code " + offer.VerificationCode + " for " + offer.Peer.Name).BuildChildren!().ElementAt(cancel ? 1 : 0);
            void TrayClick(TrayItem item, PairingView offer, bool cancel, ControlResponse? answer)
            {
                if (!cancel && clock >= offer.ExpiresAt)
                {
                    int sent = control.Requests.Count;
                    item.Click!();
                    dispatcher.Drain();
                    Record("Approval for " + OfferSubject(offer) + ", pressed " + OracleTime(clock) + ": not sent, because the offer's deadline of " +
                        OracleTime(offer.ExpiresAt) + " had been reached.");
                    if (control.Requests.Count == sent) notSentQuiet++; else Miss("S3", "a tray approval at its deadline was sent");
                    return;
                }
                Script(cancel ? "pair-reject" : "pair-approve", answer);
                HandshakePress press = BeginOffer(cancel ? "Cancel" : "Approval", offer);
                item.Click!();
                Bind(press);
                dispatcher.Drain();
                control.Respond = null;
                Complete(press, answer);
            }
            HeldTrayPress TrayBegin(TrayItem item, PairingView offer)
            {
                var hold = new TaskCompletionSource<ControlResponse>();
                HandshakePress press = BeginOffer("Approval", offer);
                control.Pending = hold;
                item.Click!();
                control.Pending = null;
                Bind(press);
                return new(press, hold);
            }
            void TrayFinish(HeldTrayPress held, ControlResponse? answer)
            {
                if (answer is null) held.Hold.SetException(new IOException("synthetic lost answer")); else held.Hold.SetResult(answer);
                dispatcher.Drain();
                Complete(held.Press, answer);
            }
            void TrayRequest(PeerView peer, ControlResponse? answer)
            {
                Script("pair-request", answer);
                HandshakePress press = Begin("Pairing request", OracleWho(peer), "pair-request", targetPeer: peer);
                module.BuildTray().Single(item => item.Label == "Pair a broker").BuildChildren!().Single(child => child.Label == peer.Name).Click!();
                Bind(press);
                dispatcher.Drain();
                control.Respond = null;
                Complete(press, answer);
            }
            string Revoke(PeerView peer, ControlResponse answer)
            {
                PressBrokerAction(pane, RevokeSharingLabel, row => row.Group == PairedGroup && row.Label == OracleId(peer.BrokerId) + " " + peer.Name);
                Script(ControlProtocol.PeerRevokeNotifyOperation, answer);
                string[] before = Receipts();
                HandshakePress press = Begin("Revoke", OracleWho(peer), ControlProtocol.PeerRevokeNotifyOperation, targetPeer: peer);
                string button = Invoke(card, RevokeSharingLabel);
                Bind(press);
                control.Respond = null;
                Complete(press, answer);
                ButtonCheck(button, before, press, null);
                return button;
            }

            // Statuses: a poll with its read, Refresh brokers (status and read as one observation), Refresh status (an action's
            // status, which keeps the earlier read), and a restart.
            void Poll(BrokerSnapshot? view, ControlResponse? read = null)
            {
                module.ApplyStatus(view is null ? new(false, false, "worker_unresponsive", null) : new(true, false, "standby", view), module.NextObservation(), null, read);
                Show(Alloc(), view, read);
            }
            string Manual(BrokerSnapshot? view, ControlResponse? read, Action? duringRead = null)
            {
                long id = Alloc();
                control.Pending = null;
                control.Respond = request =>
                {
                    if (request.Operation == "status") return view is null ? No("control_request_failed") : new(true, "ok", view);
                    if (request.Operation != ControlProtocol.PairingsOperation) return new(true, "ok");
                    duringRead?.Invoke();
                    return read ?? throw new IOException("synthetic missing pairings read");
                };
                string result = Invoke(card, RefreshBrokersLabel);
                control.Respond = null;
                Show(id, view, read is { Success: true } ? read : null);
                return result;
            }
            HeldRefresh BeginManual(BrokerSnapshot view)
            {
                long id = Alloc();
                var hold = new TaskCompletionSource<ControlResponse>();
                control.Pending = null;
                control.Respond = request =>
                {
                    if (request.Operation == "status") control.Pending = hold;
                    return request.Operation == "status" ? new(true, "ok", view) : new(true, "ok");
                };
                Task<string> task = card.Actions.Single(action => action.Label == RefreshBrokersLabel).InvokeAsync();
                control.Pending = null;
                control.Respond = null;
                return new(task, id, hold, view);
            }
            void FinishManual(HeldRefresh held, ControlResponse read)
            {
                held.Hold.SetResult(read);
                Pump(() => held.Task.IsCompleted, dispatcher);
                Show(held.Id, held.View, read.Success ? read : null);
            }
            string RefreshStatus(BrokerSnapshot? view)
            {
                long id = Alloc();
                control.Pending = null;
                control.Respond = request => request.Operation != "status" ? new(true, "ok") : view is null ? No("control_request_failed") : new(true, "ok", view);
                string result = module.RefreshStatusAsync().GetAwaiter().GetResult();
                control.Respond = null;
                Show(id, view, null, keepsRead: true);
                return result;
            }
            void Restart()
            {
                module.Restart();
                ModelRestart();
                restarts++;
                Pump(() => module.snapshot is not null, dispatcher);
                Show(Alloc(), empty, null);
            }
            void Run(string name, Action body)
            {
                schedule = name; step = "start"; schedules++;
                clock = now;
                control.Pending = null; control.Respond = null; control.Response = new(true, "ok");
                module.pairingReceipts.Clear();
                ledger.Clear();
                Poll(empty);
                try { body(); }
                catch (Exception error) { Miss("S1", "the schedule threw " + error.GetType().Name + ": " + error.Message); }
            }
            void StartA() { Poll(waitingNear); ListApprove(near, new(true, PairApproveOutcome.Paired, saved)); Observe("approved, paired"); }

            // ---- Shipping handshake schedules (r5b H1 to H3, r5d to r5g), each mapped in the lane record.
            Run("SHIP_H1_REMOTE_APPROVED_AND_NINE", () =>
            {
                Poll(empty with { PairingOffers = [offerX, offerY] });
                Observe("two offers, one approved by the other broker");
                string offers = module.PendingOfferText();
                string xLine = BrokerRowName(x) + " approved. Compare the full code under Awaiting approval on both PCs, then press " +
                    ApprovePairingLabel + " here before " + NoticeTime(offerX.ExpiresAt) + ".";
                IReadOnlyList<ListItem> rows = card.LoadItems();
                // r5d (Codex L, finding 4) and r5e (Codex L's review of 449c64c2, finding 7, with that review's nine offers 25 seconds
                // apart): every offer the other brokers approved is named beside its own deadline, none counted instead.
                PeerView[] nine = Enumerable.Range(1, 9).Select(i => new PeerView(Guid.NewGuid(), "Desk" + i.ToString("00", CultureInfo.InvariantCulture),
                    "https://192.0.2." + (70 + i) + ":7433/", cert('A'))).ToArray();
                DateTimeOffset Due(int i) => now.AddSeconds((i + 1) * 25);
                Poll(empty with { PairingOffers = nine.Select((peer, i) => new PairingView(Guid.NewGuid(), peer, codeY, Due(i), false, RemoteApproved: true)).ToArray() });
                Observe("nine offers approved by the other brokers");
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
            });
            Run("SHIP_H2_EVERY_APPROVE_OUTCOME", () =>
            {
                var pairedX = empty with { Paired = [x], PairingOffers = [offerX] };
                ControlResponse[] answers =
                [
                    new(true, PairApproveOutcome.Paired, empty with { Paired = [x] }), new(true, PairApproveOutcome.PairedLocal, empty with { Paired = [x] }),
                    new(true, "ok", pairedX), new(true, PairApproveOutcome.ApprovedWaiting, pairedX with { PairingOffers = [offerX with { LocalApproved = true }] }),
                    No(PairApproveOutcome.NoAnswer), No(PairApproveOutcome.OfferExpired), No(PairApproveOutcome.OfferEnded), No(PairApproveOutcome.SaveFailed),
                    No(PairApproveOutcome.PeerSaveFailed), No(PairApproveOutcome.LocalStateUnknown), No(PairApproveOutcome.PeerStateUnknown),
                    No(PairApproveOutcome.WitnessExhausted), No(PairApproveOutcome.PeerWitnessExhausted), No(PairApproveOutcome.Refused),
                    No(PairApproveOutcome.IdentityChanged), No(PairApproveOutcome.TlsFailed), No(PairApproveOutcome.Cancelled), No("control_request_failed")
                ];
                foreach (var answer in answers)
                {
                    Poll(pairedX);
                    ListApprove(offerX, answer);
                    Observe(answer.Code);
                }
                // H3: no answer from this PC's own broker, a lost pipe and a local timeout.
                Poll(pairedX);
                ListApprove(offerX, null);
                Observe("lost local answer");
                ListApprove(offerX, null, new OperationCanceledException("synthetic local timeout"));
                Observe("local timeout");
            });
            Run("SHIP_H3_OFFER_REPLACED_COMPLETED_OR_CANCELLED", () =>
            {
                Poll(empty with { PairingOffers = [offerY] });
                ListApprove(offerY, No(PairApproveOutcome.NoAnswer));
                Observe("no answer");
                Poll(empty with { PairingOffers = [offerY, offerX] });
                Observe("another broker's offer");
                var replacement = offerY with { RequestId = Guid.NewGuid(), VerificationCode = codeX };
                Poll(empty with { PairingOffers = [replacement] });
                Observe("replaced");
                ListApprove(replacement, No(PairApproveOutcome.NoAnswer));
                Poll(empty);
                Observe("completed elsewhere");
                Poll(empty with { PairingOffers = [offerY] });
                ListApprove(offerY, No(PairApproveOutcome.NoAnswer));
                ListCancel(offerY, No("control_request_failed"));
                Observe("failed cancel");
                ListCancel(offerY, new(true, "ok", empty));
                Observe("cancelled");
            });
            Run("SHIP_H3_EXPIRY", () =>
            {
                Poll(empty with { PairingOffers = [offerY] });
                clock = offerY.ExpiresAt;
                int sent = PairingRequestCount(control);
                expiredRow = ListApprove(offerY, null);
                rowRefused = PairingRequestCount(control) == sent;
                Observe("pressed at the deadline");
                clock = now;
                ListApprove(offerY, No(PairApproveOutcome.OfferExpired));
                Observe("the worker's offer_expired");
                Poll(empty with { PairingOffers = [offerY] });
                ListApprove(offerY, No(PairApproveOutcome.NoAnswer));
                clock = offerY.ExpiresAt.AddSeconds(1);
                Poll(empty);
                Observe("first seen gone after the deadline");
                Poll(empty with { PairingOffers = [offerY with { RequestId = Guid.NewGuid(), ExpiresAt = offerY.ExpiresAt.AddMinutes(5) }] });
                Observe("a new offer for the same broker");
            });
            Run("SHIP_FRESH_PAIR_B", () =>
            {
                StartA();
                var refreshView = saved with { Discovered = [] };
                BrokerSnapshot? duringRead = null;
                int before = control.Requests.Count;
                string fresh = Manual(refreshView, PairAnswer(pairB, tokenB), () => duringRead = module.snapshot);
                string[] operations = control.Requests.Skip(before).Select(request => request.Operation).ToArray();
                Observe("Refresh brokers read pairing B");
                check(fresh == "Broker list refreshed." && operations.SequenceEqual(["status", ControlProtocol.PairingsOperation]) && duringRead is not null &&
                    !ReferenceEquals(duringRead, refreshView) && ReferenceEquals(module.snapshot, refreshView) &&
                    PairingTokenFor(module.snapshot, module.pairingsAnswer, x) == tokenB,
                    "MANUAL_FRESH_PAIR_B_IMMEDIATE: Refresh brokers holds its status until its pairings read is in and applies both as one observation, so right after it the pane has that status and that read's token (" +
                    string.Join(",", operations) + " " + (duringRead is not null && !ReferenceEquals(duringRead, refreshView)) + ")");
            });
            foreach (bool late in new[] { true, false })
                Run(late ? "SHIP_EXACT_LOST_AFTER_DEADLINE" : "SHIP_EXACT_LOST_BEFORE_DEADLINE", () =>
                {
                    Poll(waitingNear);
                    ListApprove(near, null);
                    Observe("lost answer");
                    clock = late ? near.ExpiresAt.AddSeconds(1) : now;
                    Manual(saved, PairAnswer(near.RequestId, tokenA));
                    Observe("Refresh brokers read this request saved");
                    Poll(saved);
                    Observe("next status");
                });
            Run("SHIP_DELAYED_A_AFTER_KNOWN_DIFFERENT_B", () =>
            {
                Poll(waitingNear);
                HeldTrayPress held = TrayBegin(TrayFor(near, false), near);
                Poll(saved, PairAnswer(pairB, tokenB));
                Observe("pairing B read while A is in flight");
                clock = now.AddMinutes(2);
                TrayFinish(held, new(true, PairApproveOutcome.Paired, saved));
                Observe("A's late paired answer");
                Poll(saved);
                Observe("a status keeping B's read");
                Poll(saved, PairAnswer(pairB, tokenB));
                Observe("B again");
            });
            foreach (bool refresh in new[] { true, false })
                Run(refresh ? "SHIP_STALE_AUX_REFRESH_WITHOUT_READ" : "SHIP_STALE_AUX_ACTION_STATUS", () =>
                {
                    Poll(waitingNear);
                    TrayItem old = TrayFor(near, false);
                    Poll(saved, PairAnswer(near.RequestId, tokenA));
                    Observe("saved under A elsewhere");
                    TrayClick(old, near, false, null);
                    Observe("old tray approval lost");
                    if (refresh) Manual(saved, null); else RefreshStatus(saved);
                    Observe(refresh ? "Refresh brokers with no read" : "an action's status");
                });
            Run("SHIP_STALE_TRAY_CONSUMED_LOCAL_AFTER_REVOKE", () =>
            {
                Poll(waitingNear);
                TrayItem stale = TrayFor(near, false);
                Poll(saved, PairAnswer(near.RequestId, tokenA));
                HeldTrayPress held = TrayBegin(stale, near);
                Revoke(x, notified);
                Observe("revoked while the old tray approval is in flight");
                TrayFinish(held, new(true, PairApproveOutcome.PairedLocal, saved));
                Observe("its paired_local answer");
            });
            Run("SHIP_UNAVAILABLE_AFTER_CONFIRMATION", () => { StartA(); Poll(null); Observe("worker status with no snapshot"); });
            Run("SHIP_FAILED_MANUAL_STATUS", () =>
            {
                StartA();
                string failed = Manual(null, null);
                Observe("Refresh brokers whose status failed (" + failed + ")");
            });
            Run("SHIP_GENERATION_STAMP", () =>
            {
                StartA();
                Guid stampPair = Guid.NewGuid(), stampToken = Guid.NewGuid();
                int before = control.Requests.Count;
                string stampRefresh = Manual(saved, PairAnswer(stampPair, stampToken));
                bool stampedWithRefresh = module.pairingsObservation == module.lastAppliedObservation;
                long refreshStamp = module.pairingsObservation;
                Observe("Refresh brokers");
                string stampStatus = RefreshStatus(saved);
                string[] stampOperations = control.Requests.Skip(before).Select(request => request.Operation).ToArray();
                Observe("an action's status after it");
                check(stampRefresh == "Broker list refreshed." && stampStatus == "Status refreshed." &&
                    stampOperations.SequenceEqual(["status", ControlProtocol.PairingsOperation, "status"]) && stampedWithRefresh &&
                    module.pairingsObservation == refreshStamp && module.lastAppliedObservation > refreshStamp &&
                    PairingTokenFor(module.snapshot, module.pairingsAnswer, x) == stampToken && stampPair != stampToken,
                    "L23_MANUAL_REFRESH_GENERATION_STAMP: status, pairings, status: the Refresh read carries the observation it was applied with, and the action's status after it keeps that read and its token under that earlier id (" +
                    string.Join(",", stampOperations) + " " + stampedWithRefresh + ")");
            });
            Run("SHIP_SUCCESS_LINE_RETIRED_POLL", () => { StartA(); Poll(saved, PairAnswer(near.RequestId, tokenA)); Observe("poll"); });
            Run("SHIP_SUCCESS_LINE_RETIRED_REFRESH_STATUS", () => { StartA(); RefreshStatus(saved); Observe("Refresh status"); });
            Run("SHIP_SUCCESS_LINE_RETIRED_REFRESH_BROKERS", () => { StartA(); Manual(saved, PairAnswer(near.RequestId, tokenA)); Observe("Refresh brokers"); });
            Run("SHIP_SUCCESS_WHILE_DOWN", () =>
            {
                Poll(waitingNear);
                HeldTrayPress held = TrayBegin(TrayFor(near, false), near);
                Poll(null);
                Observe("status lost while the approval is in flight");
                TrayFinish(held, new(true, PairApproveOutcome.Paired, saved));
                Observe("paired answer with no status");
                Poll(saved);
                Observe("status back");
            });
            Run("SHIP_ADVICE_LIST_WINS", () =>
            {
                Poll(empty with { PairingOffers = [offerY] });
                ListApprove(offerY, No(PairApproveOutcome.NoAnswer));
                clock = offerY.ExpiresAt.AddSeconds(1);
                Poll(empty with { Paired = [y] });
                Observe("listed as paired, offer gone");
                Poll(empty);
                Observe("not listed");
                clock = now;
                Poll(empty with { PairingOffers = [offerY] });
                ListApprove(offerY, No(PairApproveOutcome.LocalStateUnknown));
                RefreshStatus(null);
                Observe("Refresh status failed");
                Poll(empty with { PairingOffers = [offerY] });
                Observe("status back");
            });
            foreach (var (offer, pairId, label) in new[] { (near, near.RequestId, "EXACT"), (near, Guid.Empty, "NO_PAIR_ID"), (near with { RequestId = Guid.Empty }, Guid.Empty, "EMPTY_REQUEST") })
                Run("SHIP_SAVED_OFFER_OBSERVED_" + label, () =>
                {
                    Poll(empty with { PairingOffers = [offer] });
                    TrayItem item = TrayFor(offer, false);
                    Poll(empty);
                    TrayClick(item, offer, false, null);
                    Observe("tray approval of an unlisted offer lost");
                    Poll(saved, PairAnswer(pairId, tokenA));
                    Observe("a poll whose read names the pair id");
                });
            Run("SHIP_CANCEL_BEATS_LATE_ADVICE", () =>
            {
                Poll(waitingNear);
                TrayItem inFlight = TrayFor(near, false), later = TrayFor(near, false);
                HeldTrayPress held = TrayBegin(inFlight, near);
                Observe("approval in flight");
                ListCancel(near, new(true, "ok", empty));
                Observe("cancelled");
                TrayFinish(held, No(PairApproveOutcome.NoAnswer));
                Observe("the old no-answer");
                TrayClick(later, near, false, No(PairApproveOutcome.OfferEnded));
                Observe("a later press from the same menu");
            });

            // ---- Codex L's L18 schedules (runs\codexl-ui-12a60a14 cases.patch; the r5f probe block).
            Run("L18_CONFIRMED_REVOKE_CLEARS_PREDEADLINE_SUCCESS", () =>
            {
                StartA();
                clock = near.ExpiresAt.AddSeconds(1);
                Poll(saved, PairAnswer(near.RequestId, tokenA));
                Observe("saved");
                Revoke(x, notified);
                Observe("revoked");
                Poll(empty);
                Observe("next poll");
            });
            Run("L18_DELAYED_SUCCESS_AFTER_CONFIRMED_REVOKE", () =>
            {
                Poll(waitingNear);
                HeldTrayPress held = TrayBegin(TrayFor(near, false), near);
                clock = near.ExpiresAt.AddSeconds(1);
                Poll(saved, PairAnswer(near.RequestId, tokenA));
                Revoke(x, notified);
                Observe("revoked while approval in flight");
                TrayFinish(held, new(true, PairApproveOutcome.Paired, saved));
                Observe("late paired answer");
                Poll(empty);
                Observe("next poll");
            });
            Run("L18_LOST_REPLY_SAME_REQUEST_SAVED", () =>
            {
                Poll(waitingNear);
                ListApprove(near, null);
                clock = near.ExpiresAt.AddSeconds(1);
                Poll(saved, PairAnswer(near.RequestId, tokenA));
                Observe("late poll reads this request saved");
            });
            foreach (string elsewhere in new[] { "pair-approve", "pair-reject" })
                Run(elsewhere == "pair-approve" ? "L18_STALE_ROW_ALREADY_COMPLETED" : "L18_STALE_ROW_ALREADY_CANCELLED", () =>
                {
                    Poll(waitingNear);
                    Observe("listed");
                    IReadOnlyList<ListItem> stale = card.LoadItems();
                    card.SetChecked(stale.Single().Id, true);
                    var otherClient = new PaneControl { Response = elsewhere == "pair-approve" ? new(true, PairApproveOutcome.Paired, saved) : new(true, "ok", empty) };
                    ControlResponse other = otherClient.SendAsync("unused synthetic path", new(elsewhere, near.RequestId), CancellationToken.None).GetAwaiter().GetResult();
                    clock = near.ExpiresAt.AddSeconds(1);
                    int before = PairingRequestCount(control);
                    string[] receiptsBefore = Receipts();
                    string text = Invoke(card, ApprovePairingLabel);
                    ButtonCheck(text, receiptsBefore, null, DeadlineOracle);
                    refusedButtons++;
                    rowTexts.Add(text);
                    rowsQuiet &= other.Success && PairingRequestCount(control) == before;
                    Observe("pressed on the old row after the deadline");
                    Poll(elsewhere == "pair-approve" ? saved : empty, elsewhere == "pair-approve" ? PairAnswer(near.RequestId, tokenA) : null);
                    Observe("the next poll");
                });
            check(rowRefused && expiredRow == OfferDeadlinePassedText && rowsQuiet && rowTexts.Count == 2 && rowTexts.All(text => text == OfferDeadlinePassedText),
                "PAIRING_DEADLINE_PASSED_ROW: a press on a row whose shown deadline passed sends nothing and says only that, also when another client completed or cancelled the offer; only the worker's answer says it expired (" +
                expiredRow + " / " + string.Join(" / ", rowTexts) + ")");
            Run("L18_DISTINCT_WORKER_END_AND_EXPIRY", () =>
            {
                Poll(waitingNear);
                ListApprove(near, No(PairApproveOutcome.OfferExpired));
                Observe("offer_expired");
                Poll(waitingNear);
                ListApprove(near, No(PairApproveOutcome.OfferEnded));
                Observe("offer_ended");
            });
            Run("L18_NEW_PAIRING_ID_RETIRES_OLD_APPROVAL", () =>
            {
                StartA();
                Poll(saved, PairAnswer(near.RequestId, tokenA));
                Observe("saved under A");
                Poll(saved, PairAnswer(Guid.NewGuid(), tokenB));
                Observe("the same identity under a new pairing id");
            });
            Run("L18_FAILED_CANCEL_THEN_CANCEL_OVER_DEADLINE", () =>
            {
                Poll(waitingNear);
                ListApprove(near, No(PairApproveOutcome.NoAnswer));
                ListCancel(near, No("control_request_failed"));
                Observe("failed cancel");
                ListCancel(near, new(true, "ok", empty), () => clock = near.ExpiresAt.AddSeconds(1));
                Observe("cancel answered after the deadline");
            });

            // ---- Codex L's L23 schedules (the r5f probe block).
            Run("L23_MANUAL_STAMP_NEXT_ACTION_ONLY", () =>
            {
                StartA();
                Manual(saved, PairAnswer(pairB, tokenB));
                Observe("Refresh brokers read B");
                Poll(saved);
                Observe("one status later");
            });
            foreach (var (aux, label) in new[] { ((ControlResponse?)null, "MISSING"), (No("unknown_control_operation"), "FAILED"), (PairAnswer(Guid.Empty, tokenB), "LEGACY") })
                Run("L23_MANUAL_" + label + "_AUX", () => { StartA(); Manual(saved, aux); Observe("Refresh brokers with no agreed id"); });
            Run("L23_OLDER_POLL_CANNOT_RETIRE_NEW_APPROVAL", () =>
            {
                Poll(saved, PairAnswer(pairB, tokenB));
                Poll(saved with { PairingOffers = [near] });
                Observe("saved B and an offer for the same broker");
                HeldTrayPress held = TrayBegin(TrayFor(near, false), near);
                long oldPoll = module.NextObservation(), oldModel = Alloc();
                TrayFinish(held, new(true, PairApproveOutcome.Paired, saved));
                Observe("paired answer");
                module.ApplyStatus(new(true, false, "standby", saved), oldPoll, null, PairAnswer(pairB, tokenB));
                Show(oldModel, saved, PairAnswer(pairB, tokenB));
                Observe("a poll started before the answer, applied after it");
                Poll(saved, PairAnswer(near.RequestId, tokenA));
                Observe("matching newer state");
            });
            Run("L23_MANUAL_AUX_LOSES_TO_NEWER_POLL", () =>
            {
                StartA();
                Manual(saved, PairAnswer(near.RequestId, tokenA), () => Poll(saved, PairAnswer(pairB, tokenB)));
                Observe("a newer poll during the Refresh read");
            });

            // ---- Codex L's L28 schedules (CODEX-L-REVIEW-d13da6a5 findings 1 to 3; runs\codexl-advice- and codexl-ui-d13da6a5).
            Run("L28_F1_REFUSAL_AFTER_STATUS_ONLY_REMOVAL", () =>
            {
                Poll(saved, PairAnswer(near.RequestId, tokenA, Refusal(x, tokenA, now)));
                Observe("a refusal read with the status that lists Xray");
                RefreshStatus(empty);
                Observe("an action's status with no paired peer");
                Manual(empty, new(true, "ok", Pairings: new(empty.BrokerId, [], [])));
                Observe("the next complete read");
            });
            Run("L28_F2_OBSOLETE_ANSWER", () =>
            {
                Poll(waitingNear);
                TrayItem firstPress = TrayFor(near, false), laterPress = TrayFor(near, false);
                HeldTrayPress held = TrayBegin(firstPress, near);
                ListCancel(near, new(true, "ok", empty));
                Observe("cancelled with an approval in flight");
                TrayClick(laterPress, near, false, No(PairApproveOutcome.OfferEnded));
                Observe("a later press from the old menu");
                TrayFinish(held, No(PairApproveOutcome.NoAnswer));
                Observe("the first approval's answer last");
            });
            foreach (var (older, label) in new[] { (waitingAnswer, "WAITING"), (No(PairApproveOutcome.OfferExpired), "FAILURE") })
                Run("L28_F2_OLDER_ANSWER_LAST_" + label, () =>
                {
                    Poll(waitingNear);
                    HeldListPress button = BeginListApprove(near);
                    TrayClick(TrayFor(near, false), near, false, No(PairApproveOutcome.NoAnswer));
                    Observe("a later tray press answered first");
                    FinishList(button, older);
                    Observe("the button's older answer");
                });
            foreach (var (answer, label) in new[] { (waitingAnswer, "WAITING"), (No(PairApproveOutcome.NoAnswer), "NO_ANSWER") })
                Run("L28_F3_BUTTON_AFTER_TRAY_CANCEL_" + label, () =>
                {
                    Poll(waitingNear);
                    HeldListPress button = BeginListApprove(near);
                    TrayClick(TrayFor(near, true), near, true, new(true, "ok", empty));
                    Observe("tray cancel while the button waits");
                    FinishList(button, answer);
                    Observe("the button's answer");
                });
            Run("L28_F3_GONE_WAITING", () =>
            {
                Poll(waitingNear);
                HeldListPress button = BeginListApprove(near);
                Poll(empty);
                Observe("a status without the offer");
                FinishList(button, waitingAnswer);
                Observe("late approved_waiting");
            });
            Run("L28_F3_BUTTON_UNAVAILABLE", () =>
            {
                Poll(waitingNear);
                HeldListPress button = BeginListApprove(near);
                RefreshStatus(null);
                Observe("status lost");
                FinishList(button, No(PairApproveOutcome.LocalStateUnknown));
                Observe("approval_local_state_unknown with no status");
            });
            foreach (bool laterPoll in new[] { false, true })
                Run(laterPoll ? "L28_REJECTED_MANUAL_PRESERVES_NEW_RECEIPT" : "L28_ACCEPTED_MANUAL_RETIRES_RECEIPT", () =>
                {
                    Poll(waitingNear);
                    HeldTrayPress held = TrayBegin(TrayFor(near, false), near);
                    HeldRefresh manual = BeginManual(saved);
                    Observe("approval and Refresh brokers read in flight");
                    if (laterPoll) { Poll(saved, PairAnswer(pairB, tokenB)); Observe("a newer poll"); }
                    clock = now.AddMinutes(2);
                    TrayFinish(held, new(true, PairApproveOutcome.Paired, saved));
                    Observe("paired answer");
                    FinishManual(manual, PairAnswer(near.RequestId, tokenA));
                    Observe("the Refresh read");
                });
            Run("L28_OBSERVATION_AGE_AROUND_LOST_REPLY", () =>
            {
                Poll(waitingNear);
                HeldTrayPress held = TrayBegin(TrayFor(near, false), near);
                HeldRefresh manual = BeginManual(saved);
                TrayFinish(held, null);
                Observe("answer lost while the read is pending");
                FinishManual(manual, PairAnswer(near.RequestId, tokenA));
                Observe("the pending read");
                clock = now.AddMinutes(6);
                Manual(saved, PairAnswer(near.RequestId, tokenA));
                Observe("a fresh read");
            });
            foreach (string kind in new[] { "MISSING", "UNAVAILABLE", "LEGACY", "DIFFERENT_REQUEST", "OTHER_PEER", "OTHER_WORKER" })
                Run("L28_UNPROVEN_" + kind, () =>
                {
                    Poll(waitingNear);
                    ListApprove(near, null);
                    ControlResponse? noProof = kind switch
                    {
                        "MISSING" => null,
                        "UNAVAILABLE" => No("unknown_control_operation"),
                        "LEGACY" => PairAnswer(Guid.Empty, tokenA),
                        "DIFFERENT_REQUEST" => PairAnswer(pairB, tokenB),
                        "OTHER_PEER" => Read(y, pairB, tokenB),
                        _ => new(true, "ok", Pairings: new(Guid.NewGuid(), [new(x, tokenA, near.RequestId)], []))
                    };
                    Manual(kind == "OTHER_PEER" ? empty with { Paired = [y] } : saved, noProof);
                    Observe("Refresh brokers with an unproven read");
                });

            // ---- Codex L's L33 schedules (runs\codexl-advice-, codexl-ui- and codexl-tray-56d224ea).
            Run("L33_OLDER_FAILURE_AFTER_NEWER_WAITING", () =>
            {
                Poll(waitingNear);
                HeldListPress button = BeginListApprove(near);
                TrayClick(TrayFor(near, false), near, false, waitingAnswer);
                Observe("tray approval answered approved_waiting");
                FinishList(button, No(PairApproveOutcome.NoAnswer));
                Observe("the button's older no-answer");
            });
            Run("L33_FAILED_ADVICE_AFTER_SUCCESS_AND_REVOKE", () =>
            {
                Poll(waitingNear);
                HeldTrayPress stale = TrayBegin(TrayFor(near, false), near);
                ListApprove(near, new(true, PairApproveOutcome.Paired, saved));
                Poll(saved, PairAnswer(near.RequestId, tokenA));
                Revoke(x, notified);
                Observe("paired, then revoked");
                TrayFinish(stale, No(PairApproveOutcome.SaveFailed));
                Observe("the old tray press's save failure");
            });
            Run("L33_COMPLETED_BUTTON_BORROWS_IN_PROGRESS", () =>
            {
                Poll(waitingNear);
                HeldListPress button = BeginListApprove(near);
                HeldTrayPress tray = TrayBegin(TrayFor(near, false), near);
                Observe("two presses in flight");
                FinishList(button, No(PairApproveOutcome.NoAnswer));
                Observe("the button completes first");
                TrayFinish(tray, waitingAnswer);
                Observe("the tray press completes");
            });
            Run("L33_OLDER_SAVED_HISTORY_ALLOWED", () =>
            {
                Poll(waitingNear);
                HeldListPress button = BeginListApprove(near);
                TrayClick(TrayFor(near, false), near, false, No(PairApproveOutcome.NoAnswer));
                Observe("a later no-answer");
                FinishList(button, new(true, PairApproveOutcome.PairedLocal, saved));
                Observe("the button's older paired_local");
            });
            Run("L33_REPLACEMENT_WITHOUT_NEW_PRESS", () =>
            {
                Poll(waitingNear);
                HeldListPress button = BeginListApprove(near);
                var freshB = near with { RequestId = Guid.NewGuid(), VerificationCode = codeY, ExpiresAt = now.AddMinutes(3) };
                Poll(empty with { PairingOffers = [freshB] });
                Observe("replaced by a new request");
                FinishList(button, No(PairApproveOutcome.SaveFailed));
                Observe("the old press's save failure");
                Poll(empty with { PairingOffers = [freshB] });
                Observe("the next status");
            });
            Guid aId = Guid.NewGuid(), aToken = Guid.NewGuid(), bId = Guid.NewGuid(), bToken = Guid.NewGuid();
            Run("L33_REPAIRED_ROW_REFUSAL", () =>
            {
                Manual(saved, PairAnswer(aId, aToken, Refusal(x, aToken, now)));
                Observe("pairing A refused, in the same read");
                RefreshStatus(saved);
                Observe("pairing B by status only");
                Manual(saved, PairAnswer(bId, bToken));
                Observe("pairing B with its own read");
                // L34 point 4: the same identity in a new generation, with the earlier generation's refusal still in the read.
                Manual(saved, PairAnswer(bId, bToken, Refusal(x, aToken, now)));
                Observe("pairing B's read carrying A's refusal");
            });
            Run("L33_SEPARATE_CALLS_IN_ONE_MANUAL_READ", () =>
            {
                Manual(empty, PairAnswer(bId, bToken, Refusal(x, bToken, now)));
                Observe("an older status with a newer read");
                Manual(saved, PairAnswer(bId, bToken, Refusal(x, bToken, now)));
                Observe("a consistent pair");
            });
            Run("L33_WAITING_RECEIPT_ACROSS_DISPLAYED_DEADLINE", () =>
            {
                Poll(waitingNear);
                HeldListPress button = BeginListApprove(near);
                clock = near.ExpiresAt.AddMinutes(2);
                FinishList(button, waitingAnswer);
                Observe("approved_waiting received after the deadline");
            });
            Run("L33_THREE_SECOND_BOUNDARY", () =>
            {
                var cutoff = near with { ExpiresAt = now.AddSeconds(59) };
                clock = now.AddSeconds(58);
                Poll(empty with { PairingOffers = [cutoff] });
                Observe("one second before the deadline");
                HeldListPress button = BeginListApprove(cutoff);
                clock = now.AddSeconds(61);
                FinishList(button, new(true, PairApproveOutcome.ApprovedWaiting, empty with { PairingOffers = [cutoff with { LocalApproved = true }] }));
                Observe("answered two seconds after it");
            });
            foreach (string outcome in new[] { "LOST", "ENDED" })
                foreach (string mode in new[] { "RETAINED_AFTER_PAIR_B", "KNOWN_AT_PRESS_THEN_PAIR_B", "RETAINED_NO_PAIRED_PEER" })
                    Run("L33_TRAY_" + mode + "_" + outcome, () =>
                    {
                        var trayOffer = new PairingView(Guid.NewGuid(), x, codeX, now.AddMinutes(4), false, RemoteApproved: true);
                        Poll(empty with { PairingOffers = [trayOffer] });
                        Observe("offered");
                        TrayItem retained = TrayFor(trayOffer, false);
                        ControlResponse? answer = outcome == "LOST" ? null : No(PairApproveOutcome.OfferEnded);
                        bool pairedB = mode != "RETAINED_NO_PAIRED_PEER";
                        if (mode == "KNOWN_AT_PRESS_THEN_PAIR_B")
                        {
                            HeldTrayPress held = TrayBegin(retained, trayOffer);
                            Poll(saved, PairAnswer(pairB, tokenB));
                            Observe("pairing B while the press waits");
                            TrayFinish(held, answer);
                        }
                        else
                        {
                            Poll(pairedB ? saved : empty, pairedB ? PairAnswer(pairB, tokenB) : null);
                            Observe(pairedB ? "pairing B" : "offer gone");
                            TrayClick(retained, trayOffer, false, answer);
                        }
                        Observe("the retained item's answer");
                    });

            // ---- L34 point 4's required cases.
            Run("L34_SAME_MINUTE_REVERSED", () =>
            {
                var offerX2 = new PairingView(Guid.NewGuid(), x, codeX, now.AddMinutes(2), false);
                var offerY2 = new PairingView(Guid.NewGuid(), y, codeY, now.AddMinutes(2), true);
                Poll(empty with { PairingOffers = [offerX2, offerY2] });
                Observe("an incoming and an outgoing offer");
                HeldListPress button = BeginListApprove(offerX2);
                HeldTrayPress tray = TrayBegin(TrayFor(offerY2, false), offerY2);
                Observe("both pressed");
                clock = now.AddSeconds(20);
                TrayFinish(tray, new(true, PairApproveOutcome.ApprovedWaiting, empty with { PairingOffers = [offerX2, offerY2 with { LocalApproved = true }] }));
                Observe("the later press answered first");
                clock = now.AddSeconds(40);
                FinishList(button, No(PairApproveOutcome.NoAnswer));
                Observe("the earlier press answered last");
            });
            Run("L34_CLOCK_ONLY_EXPIRY", () =>
            {
                var edge = new PairingView(Guid.NewGuid(), y, codeY, now.AddMinutes(1), false);
                Poll(empty with { PairingOffers = [edge] });
                clock = edge.ExpiresAt.AddSeconds(-1);
                Observe("-1 s");
                TrayItem kept = TrayFor(edge, false);
                HeldListPress button = BeginListApprove(edge);
                clock = edge.ExpiresAt;
                Observe("0 s");
                TrayClick(kept, edge, false, null);
                Observe("the menu opened at -1 s, clicked at 0 s");
                clock = edge.ExpiresAt.AddSeconds(1);
                Observe("+1 s");
                FinishList(button, new(true, PairApproveOutcome.ApprovedWaiting, empty with { PairingOffers = [edge with { LocalApproved = true }] }));
                Observe("the -1 s press answered at +1 s");
            });
            Run("L34_MISSING_AND_DISAGREEING_READS", () =>
            {
                Poll(saved);
                Observe("no read");
                Poll(saved, Read(y, pairB, tokenB, Refusal(y, tokenB, now)));
                Observe("the read lists another broker");
                Poll(saved, new(true, "ok", Pairings: new(empty.BrokerId, [new(x, tokenA, aId), new(x, tokenA, pairB)], [Refusal(x, tokenA, now)])));
                Observe("two rows for the listed broker");
                Poll(saved, new(true, "ok", Pairings: new(empty.BrokerId, [new(x, Guid.Empty, aId)], [Refusal(x, Guid.Empty, now)])));
                Observe("a row with no token");
                // r5i (Codex L's review of defb7edb, finding 2): a tokenless row beside a matching one, in either order, links nothing.
                Poll(saved, new(true, "ok", Pairings: new(empty.BrokerId, [new(x, Guid.Empty, aId), new(x, tokenA, pairB)], [Refusal(x, tokenA, now)])));
                Observe("a tokenless row, then a matching one");
                Poll(saved, new(true, "ok", Pairings: new(empty.BrokerId, [new(x, tokenA, pairB), new(x, Guid.Empty, aId)], [Refusal(x, tokenA, now)])));
                Observe("a matching row, then a tokenless one");
                Poll(saved, PairAnswer(aId, tokenA, new PairingNoticeView(x.BrokerId, x.Name, cert('C'), PairingNoticeView.RefusedByPeer, now, tokenA)));
                Observe("a refusal under another certificate");
                Poll(saved, PairAnswer(aId, tokenA, Refusal(x, tokenA, now.AddMinutes(-3)), Refusal(x, tokenA, now.AddMinutes(-1))));
                Observe("this row's refusals");
                Poll(empty with { Discovered = [x] }, new(true, "ok", Pairings: new(empty.BrokerId, [],
                    [new PairingNoticeView(x.BrokerId, x.Name, x.CertificateSha256, PairingNoticeView.RevokedByPeer, now, tokenA)])));
                Observe("a revoke notice beside a discovered broker");
            });
            Run("L34_REQUESTS_AND_LEGACY_REVOKE", () =>
            {
                Poll(empty with { Discovered = [y] });
                Func<ListItem, bool> discoveredY = row => row.Group == DiscoveredGroup && row.Label == OracleId(y.BrokerId) + " " + y.Name;
                ListPress(RequestPairingLabel, discoveredY, "pair-request", "Pairing request", OracleWho(y), new(true, "ok"), targetPeer: y);
                Observe("requested");
                ListPress(RequestPairingLabel, discoveredY, "pair-request", "Pairing request", OracleWho(y), No("pairing_in_progress"), targetPeer: y);
                Observe("requested at the same time");
                TrayRequest(y, No("pairing_network_timeout"));
                Observe("requested from the tray");
                TrayRequest(y, No("pairing_identity_refused"));
                Observe("the identity verification failed");
                Poll(saved, PairAnswer(aId, tokenA));
                Revoke(x, new(true, PeerRevokeNotice.PeerRevokedPrefix + PeerRevokeNotice.Legacy, empty));
                Observe("revoked with no verifiable pairing id");
            });
            Run("L34_RESTART_BEFORE_ANSWER", () =>
            {
                Poll(waitingNear);
                ListApprove(near, No(PairApproveOutcome.NoAnswer));
                Observe("one receipt");
                HeldListPress button = BeginListApprove(near);
                HeldTrayPress tray = TrayBegin(TrayFor(near, false), near);
                Restart();
                Observe("restarted with two presses in flight");
                FinishList(button, new(true, PairApproveOutcome.Paired, saved));
                TrayFinish(tray, waitingAnswer);
                Observe("their answers after the restart");
            });
            // ---- Codex L's L39 cases (CODEX-L-REVIEW-defb7edb.md, runs\codexl-ui-defb7edb).
            Run("L39_TICKED_OFFER_GONE", () =>
            {
                foreach (BrokerSnapshot after in new[] { empty, empty with { PairingOffers = [near with { RequestId = Guid.NewGuid(), VerificationCode = codeY }] } })
                {
                    Poll(waitingNear);
                    foreach (var item in card.LoadItems()) card.SetChecked(item.Id, RowOf(near)(item));
                    Poll(after);
                    string[] before = Receipts();
                    int sent = PairingRequestCount(control);
                    string button = Invoke(card, ApprovePairingLabel);
                    ButtonCheck(button, before, null, OfferGoneOracle);
                    if (PairingRequestCount(control) != sent) Miss("S2B", "a press on an offer no longer listed sent a request");
                    refusedButtons++; goneButtons++;
                    Observe(after.PairingOffers.Length == 0 ? "the ticked offer gone, then pressed" : "the ticked offer replaced, then pressed");
                }
            });
            Run("L39_RETAINED_SUBMENU", () =>
            {
                var replacement = near with { RequestId = Guid.NewGuid(), VerificationCode = codeY };
                foreach (string change in new[] { "expired", "replaced", "approved here", "unchanged" })
                {
                    clock = now;
                    Poll(waitingNear);
                    TrayItem parent = module.BuildTray().Single(item => item.Label == "Pairing code " + near.VerificationCode + " for " + near.Peer.Name);
                    if (change == "expired") clock = near.ExpiresAt;
                    else if (change == "replaced") Poll(empty with { PairingOffers = [replacement] });
                    else if (change == "approved here") Poll(empty with { PairingOffers = [near with { LocalApproved = true }] });
                    Observe("the parent menu kept, then " + change);
                    LateSubmenu(parent, near);
                    if (change == "approved here")
                    {
                        TrayClick(parent.BuildChildren!().First(), near with { LocalApproved = true }, false, waitingAnswer);
                        Observe("the late submenu's retry");
                    }
                }
            });
            Run("L34_UNAVAILABLE_AND_DISABLED", () =>
            {
                Poll(null);
                Observe("unavailable");
                module.SaveOptions(new Dictionary<string, string> { ["enabled"] = "false" });
                enabled = false;
                ModelRestart();
                Observe("disabled");
                module.SaveOptions(new Dictionary<string, string> { ["enabled"] = "true" });
                enabled = true;
                ModelRestart();
                Pump(() => module.snapshot is not null, dispatcher);
                Show(Alloc(), empty, null);
                Observe("enabled again");
            });

            string Witness(string rule) => missCount[rule] == 0 ? "" : ": " + missCount[rule] + " misses, first " + string.Join(" // ", misses[rule]);
            check(missCount["S1"] == 0 && markerShown > 0 && markerWithheld > 0 && noticeShown > 0 && noticeWithheld > 0 && disagree > 0 && purity > 0 && inconsistentRows > 0,
                "PAIRING_RULE_S1: after every step of " + schedules + " schedules (" + steps + " steps), the Pairing first line carries no receipt or notice, its notice lines and every Brokers row are what the applied status, the read applied with it and the clock give, and a new module made for that step and given only those renders the same; a refusal marker needs that read's one row for the listed peer, carrying the notice's token (markers shown " +
                markerShown + ", withheld while only an earlier read had one " + markerWithheld + ", notice steps " + noticeShown + ", notices withheld " + noticeWithheld +
                ", read and status disagreeing " + disagree + ", a tokenless row beside a matching one " + inconsistentRows + ", fresh-module comparisons " + purity + ")" + Witness("S1"));
            check(missCount["S2R"] == 0 && maxReceipts == 5 && evicted > 0 && noAnswers > 0 && notSentQuiet > 0 && restarts > 0 && emptySteps > 0 && targetChecks > 0,
                "PAIRING_RULE_S2_RECEIPTS: every press's answer is one past-tense receipt with its press and answer times, or the time the attempt ended, or why nothing was sent; newest first, at most five, exactly the press ledger, which is built from the operation, request ID or peer and answer the test control actually received for each separately numbered press and requires them to be that press's own, with no instruction, no current-state word and no other offer, never in Status, the tray showing the newest (most shown " +
                maxReceipts + ", evicted " + evicted + ", no-answer " + noAnswers + ", not sent " + notSentQuiet + ", restarts " + restarts + ", steps with none " + emptySteps + ", dispatches matched to their press " + targetChecks + ")" + Witness("S2R"));
            check(missCount["S2B"] == 0 && buttons > 0 && interleaved > 0 && refusedButtons > 0 && restartedButtons > 0 && goneButtons > 0,
                "PAIRING_RULE_S2_BUTTON: each list press returns exactly the receipt its own completion added, or its fixed refusal before any send (a neutral one when the ticked offer is no longer listed), or the restart text, never another press's (presses " +
                buttons + ", completed after another press's answer " + interleaved + ", refused before sending " + refusedButtons + ", of them offers no longer listed " + goneButtons + ", restarted " + restartedButtons + ")" + Witness("S2B"));
            check(missCount["S3"] == 0 && liveSteps > 0 && noLiveSteps > 0 && atDeadline > 0 && pastDeadline > 0 && unavailableSteps > 0 && disabledSteps > 0 &&
                    approvedHere > 0 && outbound > 0 && notSentQuiet > 0 && healthyEmpty > 0 && bothRecorded > 0 && lateLive > 0 && lateGone > 0,
                "PAIRING_RULE_S3: instructions come only from the status and the clock: the whole first line is what they give, so nothing else, an instruction above all, can appear (healthy and empty included); an offer before its deadline gets its approve instruction, one approved here says so and gets none, one with both approvals recorded says only that, one at or past its deadline gets nothing and leaves the tray, an unavailable status gets the restart step and a disabled one its own sentence, a tray submenu first opened late shows its offer as it is then or that it is gone, and no approval is sent at or after its deadline (steps with live offers " +
                liveSteps + ", without " + noLiveSteps + ", healthy and empty " + healthyEmpty + ", at a deadline " + atDeadline + ", past one " + pastDeadline + ", unavailable " + unavailableSteps + ", disabled " + disabledSteps +
                ", approved here " + approvedHere + ", both approvals recorded " + bothRecorded + ", outgoing " + outbound + ", tray presses refused unsent " + notSentQuiet +
                ", late submenus live " + lateLive + ", gone " + lateGone + ")" + Witness("S3"));

            // H4: the invitation refusal for an identity paired here names the route to revoke here, and first how to get the
            // Paired row back while the list shows an offer for the same identity (and hides that row). r5i (Codex L's review of
            // defb7edb, finding 3): the route and a list built from the same status agree, also with the clock at the offer's deadline.
            PairingPeerIdentity identityX = PairingIdentity(x)!.Value;
            var routes = new List<string>();
            bool routesAgree = true;
            foreach (var (status, at) in new[] { (empty with { Paired = [x], PairingOffers = [offerX] }, now), (empty with { Paired = [x], PairingOffers = [offerX] }, offerX.ExpiresAt),
                (empty with { Paired = [x] }, now), (empty with { Paired = [x] }, offerX.ExpiresAt) })
            {
                clock = at;
                Poll(status);
                bool pairedRow = card.LoadItems().Any(row => row.Group == PairedGroup && row.Label == OracleId(x.BrokerId) + " " + x.Name);
                string route = InvitationAlreadyPairedText(module.snapshot!, identityX);
                routes.Add(route);
                routesAgree &= route == InvitationAlreadyPaired + " " + (pairedRow ? "" : InvitationOfferFirst + " ") + InvitationRevokeRoute;
            }
            clock = now;
            check(routesAgree && routes[0] == routes[1] && routes[1] != routes[2] && routes[2] == routes[3],
                "INVITATION_ALREADY_PAIRED_ROUTE: an already-paired invitation says to revoke here if the other PC no longer lists this one, and first to cancel or let expire an offer the list shows, which hides the Paired row; the list built from the same status agrees, also at the offer's deadline (" +
                string.Join(" / ", routes) + ")");

            // H6: a press that finds no ticked row adds counts only: the list's age and renders, ticks and unticks received since
            // that render, and restarts since.
            clock = now;
            Poll(empty with { Discovered = [y] });
            IReadOnlyList<ListItem> shown = card.LoadItems();
            card.SetChecked(shown.Single().Id, true);
            card.SetChecked(shown.Single().Id, false);
            clock = now.AddSeconds(130);
            string noTick = Invoke(card, RequestPairingLabel);
            clock = now;
            // r5d (Codex L): the render count is read from two refusals with two renders between them, never from the module field.
            static int Renders(string refusal) => Regex.Match(refusal, @"; renders: (\d+);") is { Success: true } m
                ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : -1;
            card.LoadItems(); card.LoadItems();
            string afterTwoRenders = Invoke(card, RequestPairingLabel);
            bool renderDelta = Renders(noTick) >= 1 && Renders(afterTwoRenders) == Renders(noTick) + 2 &&
                afterTwoRenders.EndsWith("; ticks received since: 0; unticks received since: 0; restarts since: 0)", StringComparison.Ordinal);
            module.Restart();
            Pump(() => module.snapshot is not null, dispatcher);
            card.SetChecked(shown.Single().Id, true);
            card.SetChecked(shown.Single().Id, false);
            string afterReset = Invoke(card, RequestPairingLabel);
            check(renderDelta && Regex.IsMatch(noTick, "^Tick one broker under " + DiscoveredGroup +
                    @" first\. \(list shown 2 minutes ago; renders: \d+; ticks received since: 1; unticks received since: 1; restarts since: 0\)$") &&
                afterReset.StartsWith(BrokerListResetText + " (", StringComparison.Ordinal) &&
                afterReset.EndsWith("; ticks received since: 1; unticks received since: 1; restarts since: 1)", StringComparison.Ordinal),
                "BROKER_TICK_REFUSAL_COUNTS: a press with no ticked row quotes the list's age and the counts of renders, ticks, unticks and restarts since it was shown: " + noTick);
        }
        finally
        {
            module.Shutdown();
            Pump(() => module.pending.IsCompleted, dispatcher);
        }
    }

    // r5i (Codex L's review of defb7edb, finding 4): one clock read decides each approval press, from the list or the tray. The
    // clock here returns its first value once and the deadline at every later read, so any second read before the send crosses it.
    private static void RunPressClockChecks(Action<bool, string> check, TestDispatcher dispatcher)
    {
        var peer = new PeerView(Guid.NewGuid(), "Clock peer", "https://192.0.2.61:7433/", new string('C', 64));
        var deadline = new DateTimeOffset(2026, 12, 12, 20, 8, 0, TimeSpan.Zero);
        DateTimeOffset before = deadline.AddMilliseconds(-100);
        var view = new BrokerSnapshot(Guid.NewGuid(), "Synthetic", "http://127.0.0.1:7432", "https://192.0.2.10:7433/",
            [], [], [], [], new Dictionary<string, string>(), new string('E', 64));
        var offer = new PairingView(Guid.NewGuid(), peer, "13579BDF 2468ACE0 13579BDF 2468ACE0", deadline, false);
        var host = new TestHost();
        host.UseStorage(Id, new TestStorage(Path.Combine(Path.GetTempPath(), "agentbroker-press-clock-synthetic")));
        host.SettingsFor(Id).Set("enabled", "true");
        var control = new PaneControl { Response = new(true, PairApproveOutcome.ApprovedWaiting, view) };
        Func<DateTimeOffset> clock = () => before;
        var module = new AgentBrokerModule(control, new OnePollSupervisor(view)) { ClientSetup = new(new TestClientCommand()), McpNow = () => clock() };
        var results = new List<string>();
        bool ok = true;
        try
        {
            module.Init(host);
            Pump(() => module.snapshot is not null, dispatcher);
            ListCard card = host.OptionsPanes.Single().Lists!.Single();
            string press = "Approval for " + BrokerRowName(peer) + ", code " + offer.VerificationCode + ", pressed ";
            int generation = module.generation;
            // One case: the offer listed, the row ticked and the tray item built while the clock reads `before`; then the first read
            // at the press returns `first` and every later one the deadline.
            (string Button, string Receipt, int Sent) Case(DateTimeOffset first, bool tray)
            {
                clock = () => before;
                module.ApplyStatus(new(true, false, "standby", view with { PairingOffers = [offer] }));
                foreach (var item in card.LoadItems()) card.SetChecked(item.Id, item.Group == AwaitingGroup);
                TrayItem approve = module.BuildTray().Single(item => item.Label.StartsWith("Pairing code ", StringComparison.Ordinal)).BuildChildren!().First();
                int sentBefore = control.Requests.Count(request => request.Operation == "pair-approve" && request.Id == offer.RequestId);
                int reads = 0;
                clock = () => reads++ == 0 ? first : deadline;
                string button = "";
                if (tray) { approve.Click!(); dispatcher.Drain(); }
                else button = Invoke(card, ApprovePairingLabel);
                clock = () => before;
                string receipt = module.pairingReceipts.FirstOrDefault() ?? "";
                return (button, receipt, control.Requests.Count(request => request.Operation == "pair-approve" && request.Id == offer.RequestId) - sentBefore);
            }
            string Answered(DateTimeOffset at) => press + NoticeTime(at) + ", answered " + NoticeTime(deadline) + ": " + ApproveReceiptBody(control.Response);
            var list = Case(before, tray: false);
            ok &= list.Sent == 1 && list.Button == list.Receipt && list.Receipt == Answered(before);
            int receiptsBefore = module.pairingReceipts.Count;
            var listAt = Case(deadline, tray: false);
            ok &= listAt.Sent == 0 && listAt.Button == OfferDeadlinePassedText && module.pairingReceipts.Count == receiptsBefore;
            var trayed = Case(before, tray: true);
            ok &= trayed.Sent == 1 && trayed.Receipt == Answered(before);
            var trayAt = Case(deadline, tray: true);
            ok &= trayAt.Sent == 0 && trayAt.Receipt == press + NoticeTime(deadline) + ": not sent, because the offer's deadline of " + NoticeTime(deadline) + " had been reached.";
            ok &= module.generation == generation;
            results.AddRange([list.Button, listAt.Button, trayed.Receipt, trayAt.Receipt]);
        }
        catch (Exception error) { ok = false; results.Add(error.GetType().Name + ": " + error.Message); }
        finally { module.Shutdown(); Pump(() => module.pending.IsCompleted, dispatcher); }
        check(ok, "PAIRING_PRESS_ONE_CLOCK_READ: an approval press, list or tray, reads the clock once: before the deadline that reading is the receipt's press time and the send follows even when the clock reaches the deadline at once; at the deadline nothing is sent and the button or receipt says so, never that the broker restarted (" +
            string.Join(" / ", results) + ")");
    }
}
