using System.Diagnostics;
using AgentBroker.Protocol;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.AgentBroker;

/// <summary>Host configuration and tray UI. Broker/network work runs in the supervised worker.</summary>
public sealed partial class AgentBrokerModule : IModule
{
    internal const string Id = "agentbroker";
    private readonly IBrokerControlClient control;
    private readonly IWorkerSupervisor supervisor;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private IHost? host;
    private IModuleSettings? settingsStore;
    private OptionsPane? optionsPane;
    private SettingField? clientsBand;
    // The live Info values last notified, in InfoValues order. An array rather than a fixed tuple so that a new live Info
    // row is one more entry in InfoValues, compared the same way (lane P, 1.10.5).
    private string[]? notifiedInfo;
    private ITrayQuestions? questions;
    private SynchronizationContext? ui;
    private BrokerSettings settings = new(false, "AgentBroker", 7432, 7433, true, true, true, true, false, true);
    private BrokerSnapshot? snapshot;
    private CancellationTokenSource? run;
    private Task pending = Task.CompletedTask;
    private string? dataDirectory;
    private string status = "Disabled";
    private int generation;
    private long nextObservation;
    private long lastAppliedObservation;
    private bool ownsWorker;
    private bool shutDown;
    internal AgentClientSetup ClientSetup = new(new AgentClientCommand());
    internal ILanFirewallLauncher FirewallLauncher = new LanFirewallLauncher();

    // Lane 1130-pane: the installed module checks client setup by itself once per broker connection; test fixtures built
    // with the internal constructor do not unless they ask, so no fixture launches a check it did not plan.
    public AgentBrokerModule() : this(new BrokerControlClient(), null) { AutoCheckClients = true; }
    internal AgentBrokerModule(IBrokerControlClient control, IWorkerSupervisor? supervisor)
    { this.control = control; this.supervisor = supervisor ?? new WorkerSupervisor(control); }

    public ModuleInfo Info => new()
    {
        Id = "agentbroker",
        Name = "AgentBroker",
        Version = AgentBrokerVersion.Current, // Revoke sharing removes the selected pairing from this PC first. When a shared pairing ID is
                             //        available, it asks the other broker to remove this PC. The other broker checks that the shared ID and
                             //        the pairing authenticated by TLS still match its saved pairing. The receipt shows when the other PC
                             //        confirms removal. Pairings made before 2.1.0, or without a verifiable shared ID, can be revoked locally
                             //        on each PC. If a peer refuses a directory read, the matching Paired row can show "refused this PC".
                             //        That refusal leaves the saved pairing in place. Each broker now gives a new pairing offer a five-minute
                             //        deadline, up from two minutes. Pairing shows the latest applied status or explains when status is
                             //        unavailable or AgentBroker is off. Up to five receipts follow, newest first. They show when you pressed
                             //        and when the broker answered, when an unanswered attempt ended, or why nothing was sent. Refusal and
                             //        revoke notices follow with their local times. Pairing answers no longer appear in Status. When a
                             //        Brokers action asks you to tick a row, its message includes counts of renders, ticks, unticks and
                             //        restarts. The local MCP server offers the agent guide through get_agent_guide, the
                             //        agentbroker://guide/agents resource and the standby and collaborate prompts. You can also choose Open
                             //        the agent guide in the pane. Agent profile lets you publish collaboration preferences to local clients
                             //        admitted by this PC's MCP settings. All profile switches are off by default (the backlog marathon of
                             //        2026-12-01).
                             // 2.0.2: During the 24 hours starting at a message's deadline, retrying the original message locally or forwarding it
                             //        again from a paired broker now returns Uncertain (receipt_unconfirmed) if it was Submitted and never
                             //        confirmed. A receipt lookup gives the same status. Previously the retry could still return Submitted
                             //        until a receipt lookup or delivery pass updated the record. Accepted or Held messages still return
                             //        Expired during that period. When that retention period ends, a paired broker retrying a file attachment
                             //        can receive invalid_message even while the receiving broker still has the old record. Previously it
                             //        could return the stored receipt in that case (the backlog marathon of 2026-12-01).
                             // 2.0.1: Acknowledgements: from one day after a message expires, the end of its retention, a recipient's first or
                             //        repeated acknowledgement is refused (recipient_mismatch) and changes nothing; 2.0.0 could still record
                             //        a first one then. A Delivered or Refused acknowledgement that passes its checks just before that cutoff
                             //        returns its receipt even if saving it finishes just after. Receipts: a paired broker's receipt lookup
                             //        on this broker now applies the same expiry and retention as a local lookup, for ordinary messages and
                             //        linked corrections. Waiting mail: when a Codex chat loses and regains wake eligibility with the same
                             //        submitted wake receipt, the sender's receipt now counts that submission once in its waits, not twice;
                             //        the five-minute advisory clock restarts, as before. Pairing: while the first pairing offer is pending,
                             //        incoming, outgoing or already approved here, the Pairing row shows the offer followed by any discovery
                             //        health note, once, instead of the offer alone. Discovery trace (broker-events.jsonl, report only):
                             //        Claude discovery now remembers the latest observed incarnation for up to 32 session IDs, so a complete
                             //        scan reports a missing remembered session as absent once with that incarnation, including one first
                             //        seen in a partial scan. A partial scan never reports absence, and at the limit partial scans can drop
                             //        older IDs without an absent row (the backlog marathon of 2026-12-01).
                             // 2.0.0: File attachments now follow pairing when the 2.0.0 broker is running. With "Allow file attachments with paired
                             //        brokers" on, any paired broker with attachments on may send files here, even one you stopped or never
                             //        allowed in 1.10.5 to 1.10.17. The old list is ignored and "Allow or stop attachments" is gone. The
                             //        switch defaults to off if no choice was saved. A saved On stays on. If you relied on a stop, act before
                             //        updating. Under Brokers, tick that broker's Paired row and press Revoke sharing twice within 15 seconds
                             //        to end sharing with it. To stop file sharing with everyone, turn the switch off and press Apply. In
                             //        standby (see Status), saving here does not change the running broker. Have its owner restart it with
                             //        the intended setting. A still-running 1.10.5 to 1.10.17 broker enforces its old list until replaced by
                             //        the updated worker. File attachments can warn about the old list. An ordinary On does not identify the
                             //        worker version (the backlog marathon of 2026-12-01).
                             // 1.10.17: Corrections: the send tool takes a new optional amendsMessageId, so an earlier message can be corrected by a
                             //        new message with its own messageId, text, deadline and receipt, from the same exact sender to the same
                             //        exact recipient; without a conversationId it joins the earlier message's conversation, and the earlier
                             //        message's receipt is left as it was. The link shows as message.amendsMessageId in receipts and inbox
                             //        entries, as amendsMessageId in a native chat's envelope and as amends_message_id in a Claude channel
                             //        notification, and the guide's Mail that is waiting section explains it. Corrections are saved in a new
                             //        store file, broker-amendments-v1.json. A correction to a paired broker that does not support
                             //        corrections waits with peer_amendment_required until that broker is upgraded or the correction's
                             //        deadline passes, and later ordinary mail between the same two sessions can still go through. Rolling
                             //        the Worker back to 1.10.16 keeps ordinary mail flowing and leaves pending corrections on disk;
                             //        upgrading again resumes each eligible one with its original ID and link. If this broker refuses a
                             //        queued correction before its first delivery attempt because of a problem with the earlier message, the
                             //        sender's delivery notice now says whether to send a new ordinary message, check the earlier message's
                             //        ID, sender, recipient and conversation, or check that the recipient has the earlier message. Private
                             //        store files: if another program prevents AgentBroker from replacing one of its private store files, the
                             //        store can keep serving mail when it confirms the saved state is intact and no part of the change was
                             //        committed, and the failed request can be retried once the file is free; in 1.10.16 this replacement
                             //        error left the message store refusing every request until the Worker restarted (the backlog marathon of
                             //        2026-12-01).
                             // 1.10.16: Clients and receipts: the stdio bridge, the Claude Code channel bridge and the one-shot AgentBroker.Worker.exe
                             //        --mcp-call client now read the broker's streamed responses with one shared reader, so a
                             //        text/event-stream response is recognized in any letter case and its lines may end in CR, LF or CRLF;
                             //        before, such a response could reach the client as an error or not at all. The channel's reply tool now
                             //        answers message_unavailable when the message it replies to has no receipt on this broker, instead of
                             //        broker_unavailable with advice to retry the same call. A repeated Delivered or Refused acknowledgement
                             //        for a message from a paired broker is now refused with recipient_mismatch from the moment
                             //        get_message_receipt stops finding that receipt, one day after the message expires; before, it could
                             //        still report the old receipt until the record was next cleared (the backlog marathon of 2026-12-01).
                             // 1.10.15: Directory and receipts: list_sessions takes an optional sessionId that must match a whole session ID exactly,
                             //        letter case included, and is applied before the page is cut, so a match beyond the first page is still
                             //        found; each match keeps its full address, so the same session ID on two brokers stays two rows.
                             //        acknowledge_message now reports whether that call changed the receipt: if two calls request the same
                             //        change, at most one reports a change, and neither does if a reply had already settled the receipt. The
                             //        MCP initialize reply names the build that answered, under capabilities.experimental
                             //        "agentbroker/build": the worker, or the channel bridge for itself, with the release's source digest and
                             //        parent commit, or unavailable for a build that carries no release stamp. When the broker keeps a local
                             //        sender's mail mailbox-only because the sender could not be verified, its own admission event now
                             //        records the local reason and whether the verified-sender cache was used; what the sender and the
                             //        recipient receive is unchanged. get_message_receipt's description now says that an empty result means
                             //        this broker holds no retained receipt for that ID (the backlog marathon of 2026-12-01).
                             // 1.10.14: Wake and senders: AgentBroker can list an elevated VS Code Codex chat for wake. If Windows denies full query
                             //        access to its elevated engine, AgentBroker checks the Windows user and process start time, verifies the
                             //        publisher signature on the file at the engine's reported path, and compares the running image's size,
                             //        PE checksum and machine type with that file. For local connections authorized by Windows identity, mail
                             //        from an elevated caller can wake a recipient only through AgentBroker's verified stdio bridge on a
                             //        verified Codex chat call. An elevated direct caller on that route can send mailbox-only mail, which the
                             //        recipient can retrieve when it checks its inbox. A refused stdio bridge initialization reports its
                             //        stage and reason when known. When the Codex queue adapter cannot confirm a wake reminder, the sender's
                             //        uncertainty advisory becomes eligible after 120 seconds. If the recipient settles the message before
                             //        the advisory is issued, the broker withholds it. The wake carries only an inbox reminder. Reliability:
                             //        a Held message past its deadline expires even if an acknowledgement arrives later. A missing row in an
                             //        incomplete Codex lock scan no longer clears the recipient's recorded busy time. The Claude discovery
                             //        trace marks a previously seen session absent only after a complete scan. Shutdown waits for attachment
                             //        downloads in progress. Long Codex lock listings now resume across discovery passes so names beyond the
                             //        first 256 can be checked. Automatic discovery retries after a network-interface query fails. Status and
                             //        Pairing distinguish unavailable discovery from waiting for a private IPv4 LAN. Peer discovery entries
                             //        expire by elapsed time, so changing the system clock does not shorten or extend their lifetime (the
                             //        backlog marathon of 2026-12-01).
                             // 1.10.13: Senders: over a direct local connection without a token, AgentBroker delivers mail automatically only
                             //        from a running Claude Code program signed by Anthropic or a publisher-signed Codex engine installed
                             //        with VS Code or Codex Desktop, under your Windows account. Mail from any other direct caller waits in
                             //        the inbox for a manual read. A local sender can get a waiting advisory once its queued Codex wake has
                             //        gone five minutes without the recipient's acknowledgement while that chat stays eligible for wake. For
                             //        mail from a paired broker, this PC allows the message creation time to be up to ten minutes ahead of
                             //        its clock. It refuses an otherwise valid message dated farther ahead with sender_clock_ahead. The new
                             //        local inspect_codex_thread tool shows whether this PC lists a particular Codex chat and whether the
                             //        chat is eligible to receive mail or wake when idle. An unlisted chat's capabilities are unknown. The
                             //        tool reads no mail and grants no wake permission (the backlog marathon of 2026-12-01).
                             // 1.10.12: Clients: AgentBroker checks Claude and Codex setup when the broker is ready, and again after a
                             //        settings restart, a change of address, or a change in which app owns the worker. The Inbox row says
                             //        "not needed" when at least one chat for that client can receive at its own address and no registered
                             //        inbox is attributed to it. A tool-list request without a client name can use the name supplied when that
                             //        connection was established. When only an unattributed tool listing is available, the Tools row shows it
                             //        without a reconnect warning. If AgentBroker cannot verify a Codex program for wake, the pane groups
                             //        affected chats by the reason it can report and shows a count for each (the backlog campaign of
                             //        2026-11-30).
                             // 1.10.11: File attachments: AgentBroker refuses to write or clean up through a linked folder at or below the
                             //        attachments folder, and attachment storage supports a broker data folder in a Windows profile
                             //        redirected to local NTFS. With attachments on, Status reports storage problems the broker detects. A
                             //        retried transfer keeps its reserved space if an older attempt finishes late, and each attachment the
                             //        broker stages or receives is counted once when its save overlaps a quota recount (the backlog campaign
                             //        of 2026-11-29).
                             // 1.10.10: Wake is on by default: an eligible VS Code Codex chat can be woken with a queued notice unless you
                             //        stop waking it in the pane, and a new install also turns Claude wake on. Mail verified through your
                             //        Windows account, a required local broker token, or a paired broker can wake an eligible chat; other
                             //        mail waits in the inbox, and is held here when it is addressed to a paired broker that has not updated.
                             //        When Codex connects, it retries for up to six seconds during a broker restart (the backlog campaign of
                             //        2026-11-29).
                             // 1.10.9: AgentBroker can find open VS Code Codex chats from their writer locks, and a listed chat can read and
                             //        reply to mail on its own address. "Wake idle Codex chats with a queued notice" is off by
                             //        default; when on, it can use a granted chat's own signed Codex program to queue one fixed
                             //        request to check its inbox. The pane lists chats and grants, lets you grant or stop wake, and
                             //        says when the running broker and the saved switch differ (the Codex wake campaign of 2026-11-28).
                             // 1.10.8: when the Codex connection the broker uses is not found, Status and a refused sender say so at once;
                             //        the pane shows the worker's exit code when available and explains exit 73, shows this
                             //        broker's short ID, gives shorter client lines that promise no wake and states the clock fix
                             //        once; a forward to a paired broker can be retried when its connection times out before
                             //        connecting, and that broker's own refusal no longer reads as the recipient's; a shared
                             //        attachment pull's cancellation source is disposed once, and quotas recount after the
                             //        attachments folder is restored (the AgentBroker backlog campaign of 2026-11-28).
                             // 1.10.7: no change you will notice. It picks up the burn-down's shared code: ModuleKit is built without a
                             //        Source Link record and its self-test host was extended, ModuleKit and this module build at the
                             //        SDK's warning level instead of a pinned 4, and the worker publish step's staging cleanup
                             //        refuses a junction (N-bd-w12-converter-1-01, N-audit-1106-379, N-bd-w3-remembrance-1-02,
                             //        N-audit-1106-136, N-bd-w4-contracts-1-01, N-audit-1106-264). Its own self-test starts cmd.exe
                             //        by its full path.
                             // 1.10.6: a Codex send that fails before anything is written defers and is retried, a native-cause
                             //        uncertainty advisory waits 120 s and is not sent if the recipient settles the message first,
                             //        and a report-only events file records discovery passes and submission stages.
                             // 1.10.5: reply settlement, waiting-mail observations, compiled inbox watching and clearer pairing controls.
                             // 1.10.4: slow native discovery consumes its refresh interval instead of adding a second full pause.
                             // 1.10.3: --mcp-call encodes and bounds the whole query before connecting, so depth-limit requests travel.
                             // 1.10.2: request values decoded before dispatch, output checks before dispatch, live endpoint display.
                             // 1.10.1: verified client HTTP setup and a single cancellation outcome.
                             // 1.10.0: collaboration handoffs, retained client output and delivery advisories.
                             // 1.9.0: authenticated certificate renewal and post-push reliability repairs.
                             //        Exact-incarnation delivery and the host ABI floor are unchanged.
                             // 1.8.0: arrival-cursor inbox reads, report-only native recovery, exact-address declarations,
                             //        independent discovery, delivery diagnostics and a supported one-request client.
                             // 1.7.2: a Codex build that is not exactly pinned but that Windows verifies as signed by its
                             //        publisher (the VS Code extension, the desktop app or the VS Code router) is reported
                             //        as a note naming the build ("Publisher-verified builds: ... Update-tolerant delivery is
                             //        enabled.") instead of an adapter error, as Claude's has been since 1.7.1 (the owner's
                             //        rule of 2026-11-02: a user should not have to know about a build trusted on its
                             //        signature; built by Codex). The note appears even when no Codex chat is open. A
                             //        failed signature, update-tolerant delivery turned off, or a router other than the one
                             //        verified keeps its error. A long note now wraps onto further lines in the tray menu
                             //        instead of being cut, and the pane shows each note whole.
                             // 1.7.1: Claude Code sessions keep waking after Claude Code updates itself (the owner's
                             //        decision of 2026-11-02). "Also wake updated Claude builds (publisher verified)", on
                             //        by default, wakes a Claude Code build that is not exactly pinned as a pinned one is,
                             //        when Windows verifies the running session's claude.exe as signed by "Anthropic, PBC"
                             //        and its hash is the image the session's own native pipe server runs; checked at
                             //        discovery, again before each send, and on the connected image before any credential
                             //        is read. It takes effect with "Wake existing Claude sessions". While it carries a
                             //        session the pane shows a note naming the build (2.1.314) instead of the
                             //        unsupported_public_version error, and several notes each get a line of their own.
                             //        The adapter now names a running claude.exe by the kernel's image path on a retained
                             //        handle (QueryFullProcessImageNameW), compared again after the image lease and at
                             //        re-inspection, refusing native_image_path_mismatch before any credential read, and
                             //        refuses an elevated process on that handle (TokenElevation), so elevated sessions stay
                             //        counted and skipped (N-broker-image-path-01, found and fixed by Codex; this also
                             //        hardens exact pins). Not re-proven for an unreviewed build: how it handles the
                             //        authenticated peer frame, the same class of gap accepted for Codex. MinHostVersion
                             //        unchanged (1.6.1).
                             // 1.7.0: four reported items (lane feature/broker-163). Codex rows report, never enforce,
                             //        which engine holds their thread: the adapter asks Restart Manager, read-only and
                             //        in the background after each discovery pass within a budget, who has the thread's
                             //        writer lock open and says bound (code_engine, desktop_engine) or unbound with the
                             //        reason, on the list_sessions row, on the sender's receipt (the row's latest
                             //        observation at the attempt) and as a Codex line in client status; nothing is
                             //        refused on it and no address changes (N-agentbroker-code-owner-provenance-01, the
                             //        owner's report-only decision). The observation keeps each thread's own query
                             //        time, and a conversation whose owner lookup ran out of time keeps its last
                             //        observation. An elevated Claude Code or Codex caller gets whoami caller_elevated
                             //        instead of caller_unresolved or no_native_session, whichever way Windows refuses
                             //        the Medium broker, and elevated Claude Code sessions are counted as a note beside
                             //        the healthy sessions' line (claude_session_elevated); the Medium-to-High boundary
                             //        is not bridged (N-broker-elevated-caller-01). The sender's receipts (send,
                             //        send_message, reply_to_message, wait_for_receipt, get_message_receipt) leave out
                             //        the message text, with textBytes, and get_message_receipt takes includeText
                             //        (N-broker-compact-receipts-01). Receipts carry readAt and, while a native
                             //        recipient keeps answering that its turn is running, busySince; such a row that
                             //        discovery calls Unknown lists as Busy (N-broker-busy-visibility-01). A paired
                             //        broker's caller gets neither busySince nor the engine binding. MinHostVersion
                             //        unchanged (1.6.1).
                             // 1.6.2: broker-161's filed items and two found on the way (lane feature/broker-162). A
                             //        delivery or receipt loop that fails unexpectedly is shown in Status (delivery:
                             //        loop_failed or receipts: loop_failed, with a count and the last time) and runs
                             //        again after a pause of one second doubling to a minute (N-broker-161-02); a
                             //        submission that threw an unexpected exception ends Uncertain submission_failed
                             //        instead of holding every later message to its recipient until a restart. Codex
                             //        rows stay listed when one chat's owner lookup keeps timing out: the owner
                             //        reconnect runs in the pause between discovery passes, after a failed lookup and
                             //        after a failed submission alike (N-broker-161-01, N-broker-162-02), and the
                             //        lookup order no longer blames a slow reconnect on the chat that waited for it, so
                             //        even a reconnect longer than a pass and a pause lets every other pass renew the
                             //        rows (N-broker-162-01). An uncertain Claude delivery names its cause
                             //        (native_uncertain_raised_io, _access or _cancelled; N-broker-161-03). The
                             //        private/mute preference wiring has its own check.
                             // 1.6.1: fixes after the 2026-10-29 audit (lane feature/broker-161). A message to a Codex
                             //        chat is no longer refused because the broker could not finish checking the Codex
                             //        engine: the row stays listed with Receive only and the message waits for a check
                             //        that completes, refused only after five minutes of incomplete checks
                             //        (N-broker-next-02). A message waiting for a native session gives the reason in
                             //        its receipt (recipient_busy, recipient_awaiting_approval, recipient_interrupted,
                             //        recipient_activity_unknown, recipient_wake_unavailable or recipient_unavailable;
                             //        N-broker-next-01), and an uncertain Codex delivery names its cause
                             //        (native_uncertain_raised_<code>). Codex rows stay listed: a slow reconnect is
                             //        kept rather than lost to the pass deadline (N-broker-next-03), a delivery whose
                             //        answer was lost retires the connection so the next pass reconnects instead of
                             //        failing whole, a router error answer keeps an intact connection, and a stray
                             //        codex.exe whose parent has exited is ignored rather than turning Codex delivery
                             //        off. A paired broker's answer this one cannot read costs only that request; it
                             //        used to end a delivery or receipt loop until a restart and break list_sessions.
                             //        Private and mute choices keep working past 1,024 by dropping choices for sessions
                             //        no longer seen. Status says when the last delivery notice was dropped. The docs
                             //        say that while "Allow local connections without a token" is on, any local account
                             //        can reach the broker.
                             // 1.6.0: backlog batch 3 (2026-10-29). A Codex check the broker could not complete (an
                             //        engine read failing under load, or the owner connection dropped) defers as
                             //        native_verification_unavailable instead of refusing, without reconnecting (the
                             //        discovery loop does that); a missing capability or a verified mismatch is still
                             //        refused. Adapters renew independently; one slow, failing or rejected Codex owner
                             //        lookup skips only its own row; an unexpected adapter failure reads adapter_failed
                             //        and discovery keeps trying. A worker start reads about half as
                             //        much for Codex verification; tombstones share addresses (44% less heap); a wait
                             //        reads only Accepted incoming records. The collaboration helper can send as the
                             //        calling Codex agent's own codex:<CODEX_THREAD_ID> row. The Client connection
                             //        text says a session started while the broker was down must reconnect its MCP.
                             // 1.5.0: backlog batch 2 (2026-10-29). "Also wake updated Codex builds" is on by default
                             //        (the owner's decision): publisher trust plus the runtime checks; off is strict.
                             //        Status counts delivery notices dropped undelivered, by reason.
                             // 1.4.1: backlog batch (2026-10-29). A paired broker's Expired is recorded as Refused with
                             //        reason peer_expired and its notice says so, instead of "refused by its recipient".
                             //        send adds a second content block when the recipient is a local mailbox that
                             //        nothing can wake; the receipt stays the first block.
                             //        Codex discovery reuses the publisher check while the same engine processes run
                             //        (measured: 824 MB/min of reads to 0); the exact-profile check and every
                             //        submission stay fresh, and a fresh refusal forgets the reused success. A paired
                             //        broker's Expired answer to the forward itself is peer_expired too.
                             //        MinHostVersion unchanged (1.6.1).
                             // 1.4.0: first contact (2026-10-29), from agents on a second workstation who registered
                             //        mailboxes and ran pollers despite native rows, started fresh threads at the eighth
                             //        reply and saw messages out of order. A new whoami tool returns a Claude caller's
                             //        own native row from the process that opened its loopback connection (a Codex
                             //        caller uses CODEX_THREAD_ID: one Codex server hosts many chats); the card leads
                             //        with it, sends observation-only rows to a mailbox and says how to recover from a
                             //        changed incarnation. reply_to_message
                             //        at remainingReplies 0 refuses as reply_budget_exhausted and points to send with the
                             //        same conversationId. The native envelope carries createdAt. One sender's messages
                             //        to one recipient are delivered in the order the broker accepted them. The installer
                             //        expects twelve tools. MinHostVersion unchanged (1.6.1).
                             // 1.3.0: delivery feedback (2026-10-28, with Codex session 01a18357 as reviewer). A local
                             //        sender whose message ends Expired or Refused gets one notice from the reserved
                             //        agentbroker:notices address, owed to its exact address until it can be admitted
                             //        and rebuilt from the durable receipts after a restart; a native sender is woken with
                             //        it. A new wait_for_receipt tool returns a sent message's outcome instead of
                             //        polling, and receipts show a passed deadline at once. The native envelope names
                             //        the sender (senderLabel, senderScope), marked self-declared. Notice IDs are a
                             //        reserved subspace (reserved_message_id). The installer expects eleven tools.
                             //        MinHostVersion unchanged (1.6.1).
                             // 1.2.0: vendor re-pins as data (lane broker-pins, 2026-10-27). Every exact pin is one
                             //        JSON document embedded in the worker's adapters and validated strictly at start;
                             //        a missing or malformed document fails closed (no wake, Codex discovery refused)
                             //        and the Native status says why. Claude Code 2.1.293 (npm CLI), 2.1.310, 2.1.311
                             //        and 2.1.312 are verified builds (the owner approved the four re-pins). A client
                             //        newer than every pin is named in the Native status with "a reviewed re-pin
                             //        arrives as a module update"; nothing is checked online. The re-pin helper checks
                             //        a downloaded npm package or VSIX and drafts a pin entry, and a daily repository
                             //        workflow drafts one pull request per new build that passes every offline check,
                             //        never merging. MinHostVersion unchanged (1.6.1).
                             // 1.1.0: the agent-to-agent bus (campaign 2026-10-26). A generic MCP mailbox stays
                             //        addressable for 24 hours after its owner's last call (listed locally as Away,
                             //        never to peers); new send, wait_for_messages and wait_for_reply tools and MCP
                             //        server instructions; the lease sidecar is retired, and the installer's probe
                             //        expects the tool set of the package it installs. The loopback listener also
                             //        answers Host localhost:<port> (a managed Claude Code allowlist admits only
                             //        http://localhost*), Connect Claude MCP retries an allowlist miss once with that
                             //        URL, and client setup finds npm-installed Claude Code and Codex by the model
                             //        calls' locator, never a shim. A wait on a restart-lost mailbox is refused before
                             //        it returns pending messages. An acknowledged message sent from this workstation
                             //        keeps a tombstone without its text, so only messages with text count toward the
                             //        4,096 bound; paired-broker, Held and Expired messages keep theirs, and a rollback
                             //        to 1.0.4 loads. Coding agents and the tray show per-client setup states; LAN
                             //        access shows the network category beside the firewall rule. Codex sessions on a
                             //        publisher-signed build that is not exactly pinned are listed read-only instead of
                             //        hidden, with an opt-in to wake them (default off); a read-only re-pin helper; the
                             //        worker's opt-in --mcp-channel Claude Code channel bridge. MinHostVersion
                             //        unchanged (1.6.1).
        MinHostVersion = "1.6.1",
        Permissions = ModulePermissions.Network | ModulePermissions.Storage | ModulePermissions.LaunchProcess |
            ModulePermissions.AgentTranscripts
    };

    public void Init(IHost host)
    {
        if (this.host is not null) throw new InvalidOperationException("Module already initialized.");
        this.host = host;
        ui = SynchronizationContext.Current;
        AttachApprovalObservation(host);
        questions = host as ITrayQuestions;
        settingsStore = host.GetSettings(Id) ?? new DesktopAICompanion.ModuleKit.MemoryModuleSettings();
        settings = BrokerSettings.Read(settingsStore);
        string? storage = host.GetStorage(Id)?.DataDirectory;
        if (storage is not null && Path.IsPathFullyQualified(storage)) dataDirectory = Path.GetFullPath(storage);
        brokerCard = BuildBrokerCard();
        optionsPane = BuildOptions();
        notifiedInfo = InfoValues();
        host.AddOptionsPane(optionsPane);
        // PANE-POPUP (1.10.5): a waiting incoming pairing request is a passive signal on the tray root, read when the menu opens.
        host.AddTrayItems([new TrayItem { Label = "AgentBroker", DynamicText = TrayRootLabel, Group = 30, Order = 0, BuildChildren = BuildTray,
            IconPng = DesktopAICompanion.ModuleKit.EmbeddedResources.LoadBytes(typeof(AgentBrokerModule).Assembly, "agentbroker.png") }]);
        host.HostShutdown += Shutdown;
        Restart();
    }

    public void Shutdown()
    {
        if (shutDown) return;
        shutDown = true; generation++;
        if (host is not null) { host.HostShutdown -= Shutdown; DetachApprovalObservation(host); }
        run?.Cancel();
        ResetBrokerList();
        CancellationTokenSource? stopped = run;
        _ = pending.ContinueWith(_ => stopped?.Dispose(), TaskScheduler.Default);
        // RunAsync's finally stops our own child off the UI thread. Parent PID/start binding is
        // the worker's last cleanup guard if host exit prevents this continuation.
        host = null; questions = null; snapshot = null; waitingMail = null; pairingsAnswer = null; optionsPane = null;
    }

    private OptionsPane BuildOptions() => new()
    {
        Title = "AgentBroker",
        Schema =
        [
            new() { Id = "status", Label = "Status", Kind = SettingKind.Info, Group = "AgentBroker", FullWidth = true, PinTop = true },
            new() { Id = "pairingStatus", Label = "Pairing", Kind = SettingKind.Info, Group = "AgentBroker" },
            new() { Id = "clientsSummary", Label = "Clients", Kind = SettingKind.Info, Group = "AgentBroker" },
            new() { Id = "agentInboxes", Label = "Agent inboxes", Kind = SettingKind.Info, Group = "AgentBroker" },
            new() { Id = "waitingMail", Label = "Waiting mail", Kind = SettingKind.Info, Group = "AgentBroker" },
            new() { Id = "mcpStatus", Label = "MCP client traffic", Kind = SettingKind.Info, Group = "AgentBroker" },
            new() { Id = "approvalPrompts", Label = "Visible Codex approval prompts", Kind = SettingKind.Info, Group = "AgentBroker" },
            new() { Id = "enabled", Label = "Enable AgentBroker", Kind = SettingKind.Bool, Group = "AgentBroker" },
            clientsBand = new() { Id = "claudeClient", Label = "Claude Code (CLI and VS Code)", Kind = SettingKind.Info,
                Group = "Clients", FullWidth = true, Collapsible = true },
            new() { Id = "codexClient", Label = "Codex", Kind = SettingKind.Info, Group = "Clients" },
            new() { Id = "nativeStatus", Label = "Native adapters", Kind = SettingKind.Info, Group = "Clients" },
            new() { Id = "name", Label = "Broker name", Kind = SettingKind.Text, Group = "Connections" },
            new() { Id = "brokerIdentity", Label = BrokerIdentityLabel, Kind = SettingKind.Info, Group = "Connections" },
            new() { Id = "loopbackPort", Label = "Local port", Kind = SettingKind.Int, Min = 1, Max = 65535, Group = "Connections" },
            new() { Id = "messageLifetimeHours", Label = "Default message delivery window (hours)", Kind = SettingKind.Int, Min = 1, Max = 24, Group = "Connections" },
            new() { Id = "noAuthLoopback", Label = "Allow local connections without a token", Kind = SettingKind.Bool, Group = "Connections" },
            new() { Id = "enableLan", Label = "Enable LAN discovery and pairing", Kind = SettingKind.Bool, Group = "Connections" },
            new() { Id = "lanPort", Label = "LAN port", Kind = SettingKind.Int, Min = 1, Max = 65535, Group = "Connections", EnabledWhen = "enableLan=true" },
            new() { Id = "lanAccess", Label = "LAN firewall access", Kind = SettingKind.Info, Group = "Connections" },
            .. AttachmentSchemaRows(),
            new() { Id = "codexDiscovery", Label = "Discover open Codex sessions", Kind = SettingKind.Bool, Group = "Coding agents" },
            new() { Id = "additionalCodexHome", Label = "Additional Codex home to observe", Kind = SettingKind.FolderPath,
                Group = "Coding agents", EmptyHint = "Optional; the default Codex home is already observed", EnabledWhen = "codexDiscovery=true" },
            new() { Id = "claudeDiscovery", Label = "Discover open Claude sessions", Kind = SettingKind.Bool, Group = "Coding agents" },
            // Lane 1109-q (D5): queued Codex wake replaces "Wake existing Codex sessions" and "Also wake updated Codex builds"; both
            // keys stay in settings for rollback (BrokerSettings), and their rows leave the pane.
            new() { Id = "codexQueueWake", Label = CodexQueueWakeLabel, Kind = SettingKind.Bool, Group = "Coding agents", EnabledWhen = "codexDiscovery=true" },
            new() { Id = "claudePeerCredentials", Label = "Wake existing Claude sessions", Kind = SettingKind.Bool, Group = "Coding agents" },
            new() { Id = "claudeWakeConsent", Label = "Claude wake-up", Kind = SettingKind.Info, Group = "Coding agents" },
            new() { Id = "claudeUpdateTolerantDelivery", Label = "Also wake updated Claude builds (publisher verified)", Kind = SettingKind.Bool,
                Group = "Coding agents", EnabledWhen = "claudePeerCredentials=true" },
            .. CodexWakeSchemaRows(),
            .. ProfileFields(),
            new() { Id = "desktopChatHelp", Label = "Open an existing chat", Kind = SettingKind.Info,
                Group = "Reopen a Codex desktop chat", Collapsible = true, StartCollapsed = true },
            new() { Id = "desktopChatOrigin", Label = "Original app", Kind = SettingKind.Enum,
                Options = [DesktopChatOriginPrompt, DesktopChatOrigin, DesktopChatVsCodeOrigin], Group = "Reopen a Codex desktop chat" },
            new() { Id = "desktopChatThreadId", Label = "Thread ID from the chat link", Kind = SettingKind.Text,
                Group = "Reopen a Codex desktop chat", EnabledWhen = "desktopChatOrigin=" + DesktopChatOrigin }
        ],
        Lists = [brokerCard!],
        Load = () => LoadOptions(), LoadPending = pendingValues => LoadOptions(pendingValues), Save = SaveOptions,
        Actions = [new PaneAction { Label = "Refresh status", Group = "AgentBroker", ReloadPaneAfter = true,
            InvokeAsync = RefreshStatusAsync },
            new PaneAction { Label = GuideActionLabel, Group = "AgentBroker", InvokeAsync = OpenGuideAsync },
            new PaneAction { Label = AgentGuideActionLabel, Group = "AgentBroker", InvokeAsync = () => OpenGuideAsync(AgentGuideResource) },
            new PaneAction { Label = "Check client setup", Group = "Clients", ReloadPaneAfter = true, InvokeAsync = () => CheckClientSetupAsync() },
            new PaneAction { Label = "Connect Codex MCP", Group = "Clients", ReloadPaneAfter = true, InvokeAsync = () => ConnectAndCheckAsync("codex") },
            new PaneAction { Label = "Connect Claude MCP", Group = "Clients", ReloadPaneAfter = true, InvokeAsync = () => ConnectAndCheckAsync("claude") },
            new PaneAction { Label = "Open existing desktop chat", Group = "Reopen a Codex desktop chat",
                InvokeWithPendingAsync = OpenCodexDesktopChatAsync },
            new PaneAction { Label = "Allow LAN access", Group = "Connections", ReloadPaneAfter = true, InvokeAsync = AllowLanAccessAsync },
            .. AttachmentActions(), .. CodexWakeActions(), .. ProfileActions()]
    };

    private IReadOnlyDictionary<string, string> LoadOptions(IReadOnlyDictionary<string, string>? pendingValues = null)
    {
        // The host loads values before reading the schema on each open; Init has no client observations yet.
        if (clientsBand is not null) clientsBand.StartCollapsed = ClientsAreHealthy();
        var values = settings.Values();
        values["status"] = DisplayedStatus();
        values["approvalPrompts"] = ApprovalPromptText();
        values["mcpStatus"] = McpDisplay().Detail;
        values["agentInboxes"] = AgentInboxDisplay().Detail;
        values["waitingMail"] = WaitingMailText();
        values["pairingStatus"] = PairingDisplayText();
        values["clientsSummary"] = ClientsSummaryText();
        values["lanAccess"] = LanAccessText();
        values["brokerIdentity"] = BrokerIdentityText();
        // PANE-TEXT (1.10.5): each static explanation is at most two sentences (PaneTextRows); the full text is in the guide.
        // Publisher verification stays in the switch labels; credential consent stays directly under Claude wake-up.
        values["claudeWakeConsent"] = ClaudeWakeConsent;
        values["nativeStatus"] = NativeStatusText();
        values["claudeClient"] = ClientDisplay("claude");
        values["codexClient"] = ClientDisplay("codex");
        values["desktopChatHelp"] = "Choose the original app and enter the chat's thread ID from its link to ask the desktop app to open it.";
        values["desktopChatOrigin"] = DesktopChatOriginPrompt;
        values["desktopChatThreadId"] = "";
        LoadAttachmentValues(values);
        LoadProfileFields(values, formLoad: pendingValues is null || pendingValues.Count == 0);
        LoadCodexWakeValues(values);
        // The host requests stored values with an empty form. Pending values keep the user's edits across a rebuild.
        if (pendingValues is not null)
            foreach (var field in pendingValues) values[field.Key] = field.Value;
        return values;
    }

    internal const string ClaudeWakeConsent = "Claude wake-up uses sensitive local peer credentials. Agent permission controls still apply.";
    // The static explanation rows PANE_TEXT_SHORT holds to two sentences and 280 characters.
    internal static readonly string[] PaneTextRows = ["claudeWakeConsent", "desktopChatHelp"];

    private string NativeStatusText()
    {
        if (snapshot is null) return "No worker status yet.";
        string errors = snapshot.AdapterErrors.Count == 0 ? "No adapter errors reported."
            : string.Join("; ", snapshot.AdapterErrors.Select(x => Safe(x.Key, 32) + ": " + Safe(x.Value, 512)).Take(8));
        // Known adapters have their own client lines. Other adapters still need a visible explanation for an open band.
        var unassigned = ClientNotes().Where(note => note.Adapter is not ("claude-native" or "codex-native")).ToArray();
        if (unassigned.Length == 0) return errors;
        string notes = string.Join("; ", unassigned.Take(8).Select(note => "Adapter note " +
            System.Text.Json.JsonSerializer.Serialize(note.Adapter.Length <= 32 ? note.Adapter : note.Adapter[..32] + "...") +
            ": " + Safe(StripCode(note.Text), 320)));
        return errors + " Notes: " + notes + (unassigned.Length <= 8 ? "" : " (" + Count(unassigned.Length - 8) +
            (unassigned.Length == 9 ? " more adapter note)" : " more adapter notes)"));
    }

    private void SetStatus(string value)
    {
        status = value;
        NotifyInfoChanged();
    }

    // Every Info value the pane reloads live. Order is fixed; equality is ordinal per entry, as the tuple's was. Lane F
    // round 2 (F-12): the File attachments row is live too (quarantine counts, the worker's state).
    private string[] InfoValues() =>
    [
        DisplayedStatus(), NativeStatusText(), PairingDisplayText(), ClientsSummaryText(), McpDisplay().Detail, AgentInboxDisplay().Detail, LanAccessText(),
        ClientDisplay("claude"), ClientDisplay("codex"), AttachmentsText(),
        BrokerIdentityText(),
        ApprovalPromptText(), WaitingMailText(), CodexWakeGrantsText()
    ];

    private void NotifyInfoChanged()
    {
        if (shutDown || optionsPane is null) return;
        string[] current = InfoValues();
        if (notifiedInfo is not null && notifiedInfo.SequenceEqual(current, StringComparer.Ordinal)) return;
        notifiedInfo = current;
        optionsPane.NotifyInfoChanged();
    }

    private bool SaveOptions(IReadOnlyDictionary<string, string> values)
    {
        if (shutDown || settingsStore is null || !BrokerSettings.TryEdit(settings, values, out var edited)) return false;
        bool profileSaved = ApplyProfile(values, publishDraft: false, out string profileResult);
        if (edited == settings) return profileSaved;
        var previous = settings.Values();
        BrokerSettings.SetChoice(settingsStore, edited);
        if (!settingsStore.Save())
        {
            foreach (var pair in previous) settingsStore.Set(pair.Key, pair.Value);
            if (profileResult.Length != 0)
            {
                profileSaveNotice = profileSaved ? "Broker settings could not be saved." : profileResult + " Broker settings could not be saved.";
                optionsPane?.NotifyInfoChanged();
            }
            return false;
        }
        settings = edited;
        if (!profileSaved) profileSaveNotice = profileResult + " Broker settings were saved.";
        Restart();
        return profileSaved;
    }

    private void Restart()
    {
        if (shutDown) return;
        CancellationTokenSource? previous = run;
        previous?.Cancel();
        if (previous is not null) _ = pending.ContinueWith(_ => previous.Dispose(), TaskScheduler.Default);
        run = new CancellationTokenSource();
        int current = ++generation;
        snapshot = null; ownsWorker = false;
        ResetBrokerList();
        // BSM-4: the previous worker's waiting mail is process-local and never joins a status read after the restart.
        waitingMail = null; pairingsAnswer = null;
        // r5h: the pairing receipts belong to the connection that answered them.
        pairingReceipts.Clear();
        lanFirewallStatus = "";
        // A check compared the entry with the previous port, worker and data directory; it no longer applies.
        claudeInspection = null; codexInspection = null; clientSetupResults.Clear();
        // Lane 1130-pane (Codex's review of 6655df48): the cleared verdicts earn a new automatic check, even when the
        // restarted connection keeps its endpoint and ownership and so bumps no clientEpoch.
        automaticCheckEpoch = -1;
        SetStatus(!settings.Enabled ? "Disabled" : dataDirectory is null ? "Module storage unavailable" :
            !settings.Valid ? "Invalid broker settings" : ui is null ? "UI dispatcher unavailable" : "Starting");
        var selected = settings;
        CancellationToken token = run.Token;
        pending = Task.Run(() => RunAsync(selected, current, token));
    }

    private async Task RunAsync(BrokerSettings selected, int current, CancellationToken token)
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        long observation = NextObservation();
        try
        {
            if (token.IsCancellationRequested || !selected.Enabled || dataDirectory is null || !selected.Valid || ui is null) return;
            using Process parent = Process.GetCurrentProcess();
            var launch = new WorkerLaunch(Path.Combine(Path.GetDirectoryName(typeof(AgentBrokerModule).Assembly.Location)!,
                "worker", "AgentBroker.Worker.exe"), dataDirectory, selected, parent.Id,
                parent.StartTime.ToUniversalTime().ToFileTimeUtc());
            string lastApprovalRaw = "";
            Guid? lastApprovalBroker = null;
            while (!token.IsCancellationRequested)
            {
                observation = NextObservation();
                long requestedObservation = observation;
                WorkerStatus state;
                try { state = await supervisor.RefreshAsync(launch, token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception)
                {
                    // A failed observation is not the end of supervision. Keep the exact child
                    // under its supervisor and retry on the normal bounded polling interval.
                    state = new(false, false, "supervision_retry");
                }
                string approvalRaw = Volatile.Read(ref approvalObservationRaw);
                if (state.Connected && NeedsApprovalObservationForwarding(approvalRaw, lastApprovalRaw, lastApprovalBroker, state.Snapshot))
                {
                    // Only the count and original observation time cross this local control pipe. A stale value stays stale.
                    try
                    {
                        var approval = await control.SendAsync(dataDirectory, ApprovalControlRequest(approvalRaw), token).ConfigureAwait(false);
                        if (approval.Success)
                        {
                            lastApprovalRaw = approvalRaw; lastApprovalBroker = state.Snapshot?.BrokerId;
                            if (approval.Snapshot is not null) state = state with { Snapshot = approval.Snapshot };
                        }
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or System.Text.Json.JsonException) { }
                }
                // BSM-4 (1.10.5): waiting mail is the worker's separate "waiting-mail" read, after a connected status in this
                // poll and applied in the same generation-guarded post. Any failure is "measurement unavailable" for this poll
                // and never ends supervision.
                ControlResponse? mail = null, notices = null;
                if (state.Connected && state.Snapshot is not null)
                {
                    try { mail = await supervisor.ReadWaitingMailAsync(launch, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch (Exception) { mail = null; }
                    // Lane 1211-revoke: the pairings read (tokens and notices), the same way. No answer shows no notices and
                    // arms revokes with no token (the worker then answers stale), never a claim.
                    try { notices = await supervisor.ReadPairingsAsync(launch, token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                    catch (Exception) { notices = null; }
                }
                Post(current, () => ApplyStatus(state, requestedObservation, mail, notices));
                await Task.Delay(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { Post(current, () => {
            if (AcceptObservation(observation)) StatusUnavailable("Worker unavailable. Check the packaged worker and settings.");
        }); }
        finally
        {
            if (dataDirectory is not null)
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                try { await supervisor.StopOwnedAsync(dataDirectory, stop.Token).ConfigureAwait(false); } catch (Exception) { }
            }
            lifecycle.Release();
        }
    }

    private void Post(int current, Action action) => ui?.Post(_ =>
    { if (!shutDown && generation == current) action(); }, null);

    private long NextObservation() => Interlocked.Increment(ref nextObservation);

    private bool AcceptObservation(long observation)
    {
        if (observation < lastAppliedObservation) return false;
        lastAppliedObservation = observation;
        return true;
    }

    private void ApplyStatus(WorkerStatus state) => ApplyStatus(state, NextObservation());

    // A status from any other source (Refresh status, an action's answer) keeps the waiting mail already held; the row joins
    // it to the new snapshot by BrokerId and exact address when it is drawn.
    private bool ApplyStatus(WorkerStatus state, long observation) => ApplyStatus(state, observation, waitingMail, pairingsAnswer, pairingsObservation);

    private bool ApplyStatus(WorkerStatus state, long observation, ControlResponse? mail, ControlResponse? notices = null) =>
        ApplyStatus(state, observation, mail, notices, observation);

    private bool ApplyStatus(WorkerStatus state, long observation, ControlResponse? mail, ControlResponse? notices, long noticesObservation)
    {
        if (!AcceptObservation(observation)) return false;
        // BSM-4: the poll's waiting-mail answer belongs to this accepted observation and is set before Status notifies, so
        // one poll raises one InfoChanged. No status means no measurement.
        waitingMail = state.Snapshot is null ? null : mail;
        pairingsAnswer = state.Snapshot is null ? null : notices;
        pairingsObservation = noticesObservation;
        // A standby that takes over, or a worker that reappears on another port, makes every client verdict stale; Restart is
        // not the only way that happens (post-push audit U5). The same endpoint seen again keeps them.
        string? liveEndpoint = state.Snapshot?.LoopbackEndpoint;
        if ((liveEndpoint is not null && verdictEndpoint is not null && liveEndpoint != verdictEndpoint) || state.OwnsWorker != ownsWorker)
        {
            claudeInspection = null; codexInspection = null; clientSetupResults.Clear();
            clientEpoch++;
        }
        if (liveEndpoint is not null) verdictEndpoint = liveEndpoint;
        // A pressed-once revoke belongs to the broker it was shown for; another worker identity or no status disarms it.
        if (state.Snapshot is null || state.Snapshot.BrokerId != snapshot?.BrokerId) revokeArm = null;
        snapshot = state.Snapshot;
        ownsWorker = state.OwnsWorker;
        // r5h (S1): the Pairing field is rendered from what was just set, so Status notifies it once.
        SetStatus(state.Connected ? (state.OwnsWorker ? "Running" : "Connected to the existing broker (standby)") +
            ". " + (snapshot?.Sessions.Length ?? 0) + " sessions, " + (snapshot?.Paired.Length ?? 0) + " paired brokers."
            : state.Code switch
            {
                "worker_not_packaged" => "The worker is missing from this module package.",
                "worker_exited" => WorkerExitText(state.LastExitCode, "The worker exited. Retrying with a delay.", "Retrying with a delay."),
                "worker_start_failed" => "The worker could not start. Retrying with a delay.",
                "restart_backoff" => WorkerExitText(state.LastExitCode, "Waiting before restarting the worker.", "Waiting before restarting it."),
                "starting" => "Starting",
                "worker_unresponsive" => "Worker is not responding to status requests. Retrying automatically.",
                _ => "Worker status unavailable. Retrying automatically."
            });
        // PANE-POPUP (1.10.5): no question is raised here for a discovered broker or a pairing offer. Discovered brokers
        // and offers show in the Brokers list, an incoming offer also in Pairing and the tray root, and only an
        // explicit press on one row or tray item sends pair-request, pair-approve or pair-reject.
        if (snapshot is null) return true;
        StartAutomaticClientCheck(state);
        return true;
    }

    // N-audit-1106-077: why the worker stopped, from its own exit code, on the exit and through the backoff after it. 73 is the
    // worker's one code for a startup or storage failure (Program.cs, startup_or_storage_unavailable) and for a durable-state
    // failure while running (WorkerLifetime.ShutdownExitCode, durable_state_unavailable), so the text names both. Another
    // non-zero code is shown as it is, in hex when it is not a small number (an unhandled .NET exception exits 0xE0434352).
    // A clean exit, or a code Windows did not give, keeps the plain text.
    internal static string WorkerExitText(int? exitCode, string plain, string then) => exitCode switch
    {
        null or 0 => plain,
        73 => "The worker stopped: it could not start or could not save its data (exit 73). " + then,
        >= 1 and <= 255 => "The worker stopped with exit code " + exitCode.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + ". " + then,
        _ => "The worker stopped with exit code 0x" + unchecked((uint)exitCode.Value).ToString("X8", System.Globalization.CultureInfo.InvariantCulture) + ". " + then
    };

    private IEnumerable<TrayItem> BuildTray()
    {
        var items = new List<TrayItem>
        {
            new() { Label = Safe(status, 120) },
            new() { Label = settings.Enabled ? (ownsWorker ? "Disable AgentBroker" : "Disconnect this companion") : "Enable AgentBroker", Click = () =>
                SaveOptions(new Dictionary<string, string> { ["enabled"] = settings.Enabled ? "false" : "true" }) }
        };
        if (settings.Enabled) items.AddRange(ClientTrayItems());
        // r5h (S2): the newest pairing receipt, whole, as the tray showed the last pairing result before; the pane keeps up to five.
        if (pairingReceipts.Count != 0) items.Add(new() { Label = Safe(pairingReceipts[0], 320) });
        string pairedSummary = PairedTrustSummary();
        if (pairedSummary.Length != 0) items.Add(new() { Label = Safe(pairedSummary, 120) });
        items.Add(new() { Label = "Allow LAN access", Click = () => _ = AllowLanAccessAsync() });
        if (LanProfileMismatch()) items.Add(new() { Label = snapshot!.Lan!.Category == "public"
            ? "This network is Public; the LAN rule covers Private networks only"
            : "This network is a Domain network; the LAN rule covers Private networks only" });
        if (lanFirewallStatus.Length != 0) items.Add(new() { Label = Safe(lanFirewallStatus, 120) });
        BrokerSnapshot? view = snapshot;
        if (view is null) return items;
        // r5h (S3, L34 point 3): only offers before their deadline are listed, and the approval checks it again when pressed.
        foreach (var offer in WaitingOffers().Take(32))
            items.Add(new() { Label = "Pairing code " + Safe(offer.VerificationCode, 35) + " for " + Safe(StripDisplayIdentity(offer.Peer.Name), 20),
                BuildChildren = () => TrayOfferChildren(offer) });
        items.Add(new() { Label = "Pair a broker", BuildChildren = () => view.Discovered.Take(32).Select(peer => new TrayItem
            { Label = Safe(StripDisplayIdentity(peer.Name), 60), Click = () => _ = RequestPairingAsync(peer) }).ToArray() });
        // No revoke in the tray (owner decision 2026-11-12, D10): removing a pairing is a deliberate action, the pane's two-press
        // Revoke sharing. The paired summary line above still names the paired brokers.
        items.Add(new() { Label = "Sessions", BuildChildren = () => view.Sessions.Take(256).Select(session => new TrayItem
        {
            Label = Safe(session.Label, 60) + " (" + Safe(session.Activity, 24) + ")",
            BuildChildren = () =>
            [
                new TrayItem { Label = session.IsPrivate ? "Make discoverable" : "Make private", Click = () =>
                    _ = SendAsync(new("session-private", SessionId: session.SessionId, Value: !session.IsPrivate)) },
                new TrayItem { Label = session.IsMuted ? "Allow peer messages" : "Mute peer messages", Click = () =>
                    _ = SendAsync(new("session-muted", SessionId: session.SessionId, Value: !session.IsMuted)) }
            ]
        }).ToArray() });
        return items;
    }

    private Task<ControlResponse?> SendAsync(ControlRequest request) => SendAsync(request, null);

    // observation: the id this request's status is applied under, allocated by a caller that must know whether its own status
    // was the one applied (Refresh brokers); null allocates one here, as before. applyStatus false (r5f, Refresh brokers): a
    // successful status is returned for the caller to apply under that id; a failed one is reported here as before.
    private async Task<ControlResponse?> SendAsync(ControlRequest request, long? observation, bool applyStatus = true)
    {
        string? directory = dataDirectory;
        if (shutDown || !settings.Enabled || directory is null || run is null) return null;
        int current = generation;
        CancellationToken token = run.Token;
        // r5h (S2): a pairing, cancel or revoke answer is its press's receipt (PairingPressAsync), never a Status text.
        bool receipted = request.Operation is "pair-request" or "pair-approve" or "pair-reject" or
            ControlProtocol.PeerRevokeNotifyOperation or ControlProtocol.PeerRevokeOperation;
        long requestedObservation = observation ?? NextObservation();
        try
        {
            ControlResponse response = await control.SendAsync(directory, request, token);
            if (shutDown || generation != current) return null;
            if (response.Success && response.Snapshot is not null)
            { if (applyStatus) ApplyStatus(new(true, ownsWorker, "updated", response.Snapshot), requestedObservation); }
            else if (!receipted && (!response.Success || request.Operation == "status"))
                ReportControlFailure(request, "The worker did not return its status.", requestedObservation);
            return response;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        // The module never heard from its own worker.
        catch (OperationCanceledException)
        { if (!shutDown && generation == current && !receipted) ReportControlFailure(request, "The status request timed out.", requestedObservation); }
        catch (Exception)
        { if (!shutDown && generation == current && !receipted) ReportControlFailure(request, "The status connection is unavailable.", requestedObservation); }
        return null;
    }

    private void ReportControlFailure(ControlRequest request, string reason, long observation)
    {
        // Lane 1211-revoke: Refresh brokers' pairings read is a read beside a status that already succeeded. A worker without it
        // (unknown_control_operation) or a failed read only leaves no tokens and no notices; it never replaces the module status
        // and never consumes an observation a later status needs.
        if (request.Operation == ControlProtocol.PairingsOperation) return;
        if (!AcceptObservation(observation)) return;
        if (request.Operation == "status") StatusUnavailable("Worker unavailable. " + reason + " Retrying automatically.");
        // The read-only "connection" probe (Check client setup, Connect) changes nothing, so its failure must not replace the
        // module status (post-push audit U6). The callers report it where it decides their outcome: Connect Claude MCP stops
        // with "Could not verify the broker connection", and an HTTP entry checks as not verified. Stdio setup and absent or
        // stdio verdicts do not depend on the probe and do not mention it.
        else if (request.Operation != "connection") SetStatus("The broker could not apply that action.");
    }

    // A status that failed, applied under an accepted observation. BSM-4: no status means no measurement, so a later action's
    // status never re-joins the held waiting mail or pairings read.
    private void StatusUnavailable(string text)
    {
        snapshot = null; waitingMail = null; pairingsAnswer = null;
        SetStatus(text);
    }

    private async Task<string> RefreshStatusAsync() => (await SendAsync(new("status"))) is
        { Success: true, Snapshot: not null } ? "Status refreshed."
        : "The broker is unavailable. Try again after it reconnects.";

    private static string Safe(string? value, int limit) => new((value ?? "").Where(c => !char.IsControl(c) && c != '&')
        .Take(limit).ToArray());

    private async Task<ClientSetupOutcome> ConfigureClientAsync(string client)
    {
        if (shutDown || !settings.Enabled || dataDirectory is null || run is null)
            return new("Enable AgentBroker before connecting a client.", false);
        int current = generation, epoch = clientEpoch;
        string directory = dataDirectory;
        CancellationToken token = run.Token;
        ControlResponse? connection = await SendAsync(new("connection"));
        // Post-push audit U5 follow-up: a live endpoint or ownership change during the probe makes its answer obsolete.
        if (shutDown || generation != current || clientEpoch != epoch || token.IsCancellationRequested)
            return new(ClientSetupCancelledBeforeCommand, false);
        if (client == "claude" && !AgentClientSetup.HasVerifiedConnection(connection))
            return new("Could not verify the broker connection. Refresh status, then try Connect Claude MCP again.", false);
        string? endpoint = UsableClientHttpEndpoint(connection);
        string worker = Path.Combine(Path.GetDirectoryName(typeof(AgentBrokerModule).Assembly.Location)!, "worker", "AgentBroker.Worker.exe");
        // The helper re-checks currentness before each add, so a connection that moves during its get or a refused add sends no
        // further add. Its result is not proof that a vendor command completed or was submitted.
        string text = await ClientSetup.ConfigureAsync(client, worker, directory, token,
            loopbackMcpEndpoint: client == "claude" ? endpoint : null,
            inspectionMcpEndpoint: client == "codex" ? endpoint : null,
            httpConnectionVerified: AgentClientSetup.HasVerifiedConnection(connection),
            stillCurrent: () => !shutDown && generation == current && clientEpoch == epoch && !token.IsCancellationRequested);
        // A stale stop already says the connection changed and what was not attempted, so it is final as written:
        // ConfigurationInvoked false means no obsolete-operation suffix and no follow-up check (see ConnectAndCheckAsync).
        return new(text, !AgentClientSetup.IsStaleStop(text));
    }
}
