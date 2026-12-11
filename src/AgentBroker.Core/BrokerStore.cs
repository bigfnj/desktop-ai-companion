using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentBroker.Core;

/// <summary>
/// Single-writer durable broker state. The owner lock belongs to this object, not a thread.
/// Each mutation writes a replacement before publishing in-memory state. No message text is logged.
/// An acknowledged message this broker sent keeps a tombstone without its text (see Tombstoned).
/// </summary>
public sealed partial class BrokerStore : IDisposable
{
    public sealed class PeerAuthorization
    {
        internal readonly Guid BrokerId, Stamp;
        internal PeerAuthorization(Guid brokerId, Guid stamp) { BrokerId = brokerId; Stamp = stamp; }
    }
    private sealed record State(int Version, Guid BrokerId, List<PeerTrust> Peers, List<MessageReceipt> Messages);
    // N-broker-a-02, owner decision 2026-10-27 ("Tombstone on ack"). Once a message this broker sent is Delivered or
    // Refused, its record leaves broker-state.json for broker-tombstones.jsonl without its text: a retry compares
    // TextSha256, and receipts, replies and waits need only the rest. broker-state.json keeps exactly the schema-1
    // shape a 1.0.4 worker reads (it disallows unmapped members, and its loader refuses more than 4,096 messages or an
    // empty Text), so tombstones live in a file 1.0.4 never opens.
    private sealed record Tombstone(Guid Id, Guid ConversationId, Guid? ReplyTo, SessionAddress Sender, SessionAddress Recipient,
        string TextSha256, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, int RemainingReplies,
        MessageStatus Status, DateTimeOffset UpdatedAt, string? Reason, int Attempts)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Guid? AmendsMessageId { get; init; }
        internal Guid AdmissionEpoch { get; init; } = Guid.NewGuid();
        internal SenderPrincipal Principal { get; init; }
        internal SenderPrincipal? AmendmentOrigin { get; init; }
        internal bool ProtectedConversation { get; init; }
        internal bool InPrivateMailbox { get; init; }
    }
    // The journal's first line. A journal written under another broker identity (a replaced broker-state.json) is stale.
    private sealed record TombstoneJournal(int Version, Guid BrokerId);
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    // One record per line, so an interrupted append can only leave a torn LAST line.
    private static readonly JsonSerializerOptions JournalJson = new(Json) { WriteIndented = false };
    // A receipt, and a tombstone alike, stays this long after its message expires: the window for a late reply and for
    // retry de-duplication. Tombstones keep it unchanged, because they are small enough not to need a shorter one.
    private static readonly TimeSpan RecordGrace = TimeSpan.FromDays(1);
    private static readonly TimeSpan MaximumPeerClockLead = TimeSpan.FromMinutes(10);
    // The broker's own sender for delivery notices (see WithSenderNotices). No session is ever registered under it, and
    // Register and Accept refuse it, so a message from it can only come from this store and nobody can reply to it.
    public const string NoticeSessionId = "agentbroker:notices";
    private static readonly Guid NoticeIncarnation = new("6a1f0c3e-2b7d-4e95-8c4a-d3f1e07b9a52");
    // Notices owed but not yet admitted, by notice ID, each holding its source receipt without text. A cache, never the
    // authority: RebuildOwed derives it from the durable receipts when the store opens (see WithSenderNotices).
    private Dictionary<Guid, MessageReceipt> owed = new();
    // Owed notices dropped since the store opened (N-agentbroker-notice-loss-signal-01), counted only once the commit that
    // dropped them has written, as owed itself changes. Bounded: three counters and a time.
    private NoticeDrops noticeDrops = new(0, 0, 0, null);
    // Why each owed notice was last refused admission. The drop is counted under this reason, not the one at the moment
    // of the drop: the commit that drops a notice is the one that prunes its source, which can free the very slot that
    // kept it out. Trimmed to the owed set after each written commit, so it is bounded by owed.
    private readonly Dictionary<Guid, string> owedRefusal = new();
    // AgentBroker 1.10.6, N-broker-native-confirmation-01 (B1, DECISIONS 15 and 17): an owed advisory whose source went
    // Uncertain for a native adapter cause (InGrace) is admitted only UncertainAdvisoryGrace after it became owed in this
    // process, measured on the monotonic clock, never by comparing wall-clock instants; settled by then, it is withheld
    // (cancelled, with an advisory_withheld event). Notice ID -> TimeProvider timestamp, process-local: seeded from the
    // published owed set when the store opens, staged by a commit and published with owed only after its write. A missing
    // timer is seeded where it is found and is not due, so it can delay an advisory by one grace but never strand it.
    internal static readonly TimeSpan UncertainAdvisoryGrace = TimeSpan.FromSeconds(120);
    private Dictionary<Guid, long> advisoryEligible = new();
    // The report-only broker-events.jsonl beside broker-state.json, written only after a commit succeeds (BrokerEventLog).
    private readonly BrokerEventLog events;
    // A tombstone line stays far below this: two 160-character session IDs at six escaped bytes a character, plus
    // fixed-size fields. A longer line is corruption, never a record.
    private const int MaximumJournalLineBytes = 4096;
    // Dead journal lines (expired tombstones, a duplicate left by a failed snapshot write) wait for compaction, which
    // runs once they outnumber live lines by this much. Its cost is then spread over at least as many appends.
    private const int JournalCompactionSlack = 4096;
    private readonly object gate = new();
    private readonly string path;
    private readonly string tombstonePath;
    private readonly Dictionary<Guid, Tombstone> tombstones = new();
    private readonly Dictionary<SessionAddress, HashSet<Guid>> tombstonesByParticipant = new();
    private readonly Dictionary<SessionAddress, SessionAddress> sharedParticipants = new();
    private readonly Dictionary<string, string> sharedReasons = new(StringComparer.Ordinal);
    private readonly PriorityQueue<Guid, DateTimeOffset> tombstoneExpiry = new();
    private long journalLength;  // Bytes of complete lines. The next append starts here, dropping any torn tail.
    private long journalEntries; // Tombstone lines in the journal, live or dead; the header is not counted.
    private int ordinaryTombstoneCount; // Retained entries belonging to that journal. Private history has its own file.
    private readonly FileStream ownership;
    private readonly BrokerLimits limits;
    private readonly TimeProvider clock;
    private readonly long maximumStateBytes;
    private readonly long maximumJournalBytes;
    private readonly Dictionary<SessionAddress, BrokerSession> sessions = new();
    // Generic MCP mailboxes only: when the owner last registered or renewed. Process-local like the
    // sessions themselves (never on the wire, never in State), so a worker restart still drops them.
    private readonly Dictionary<SessionAddress, DateTimeOffset> mailboxActivity = new();
    // Generic mailboxes whose owner is inside a wait right now (the worker's BeginWait), counted per address: an incoming
    // wait and a receipt wait of one address can overlap, and the first to end must never clear the other's. In memory
    // only, and read only by PresentedDirectory, so presence, retention and every routing check keep using the stored
    // activity.
    private readonly Dictionary<SessionAddress, int> listening = new();
    private readonly Dictionary<Guid, Guid> peerAuthorizations = new();
    // Completed and replaced by every Commit. A waiter captures it BEFORE checking state, so a commit
    // between its check and its wait has already completed the task it awaits. Never awaited under gate.
    private TaskCompletionSource changeSignal = NewSignal();
    private State state;
    private bool disposed;

    public BrokerStore(string directory, BrokerLimits? limits = null, TimeProvider? clock = null)
    {
        this.limits = limits ?? new();
        this.clock = clock ?? TimeProvider.System;
        if (this.limits.MaximumMessages <= 0 || this.limits.MaximumTextBytes <= 0 ||
            this.limits.MaximumSessions <= 0 || this.limits.MaximumPeers <= 0 ||
            this.limits.MaximumPendingPerSession <= 0 || this.limits.MaximumReplies < 0 || this.limits.MaximumTombstones <= 0 ||
            this.limits.DefaultMessageLifetimeMinutes is < 1 or > 1440)
            throw new ArgumentOutOfRangeException(nameof(limits), "Broker limits must be positive (reply budget may be zero); default message lifetime must be 1..1440 minutes.");
        try
        {
            maximumStateBytes = checked((long)this.limits.MaximumMessages * (this.limits.MaximumTextBytes * 6L + 4096) + 1024 * 1024);
            // Lines, live or dead, stay under twice the cap plus the compaction slack and one commit's batch. The byte
            // bound allows 4,096 bytes a line, about five times a measured line (756 bytes), so a run of failed
            // compactions does not lock the store out.
            maximumJournalBytes = checked((2L * this.limits.MaximumTombstones + JournalCompactionSlack + this.limits.MaximumMessages + 1) * MaximumJournalLineBytes);
        }
        catch (OverflowException) { throw new ArgumentOutOfRangeException(nameof(limits), "Broker state size limit overflows."); }
        System.IO.Directory.CreateDirectory(directory);
        path = Path.Combine(directory, "broker-state.json");
        tombstonePath = Path.Combine(directory, "broker-tombstones.jsonl");
        events = new BrokerEventLog(directory);
        ownership = new FileStream(Path.Combine(directory, "broker-owner.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            bool existed = File.Exists(path);
            state = existed
                ? JsonSerializer.Deserialize<State>(ReadBounded(path), Json)
                    ?? throw new InvalidDataException("Broker state is empty.")
                : new State(1, Guid.NewGuid(), [], []);
            ValidateState();
            evidence = new AdmissionEvidence(directory, state.BrokerId, this.limits.MaximumTombstones, () => Now);
            LoadSenderEvidence();
            LoadTombstones();
            LoadRollbackIds();
            LoadPrivateMailbox();
            RecoverPublication();
            LoadAmendments();
            LoadPairingRows();
            foreach (var peer in state.Peers) peerAuthorizations.Add(peer.BrokerId, Guid.NewGuid());
            // Submission interrupted between adapter admission and receipt is ambiguous. Never
            // blindly re-submit a native client prompt after a crash and claim exactly-once delivery.
            bool RemovedPeer(Guid broker) => broker != state.BrokerId && !peerAuthorizations.ContainsKey(broker);
            var recovered = state.Messages.Select(r => RecoverReceiptOnOpen(r, IsConflicted(r.Message.Id),
                RemovedPeer(r.Message.Sender.BrokerId) || RemovedPeer(r.Message.Recipient.BrokerId), Now)).ToList();
            // A state an older worker wrote (1.0.4, or this one during a rollback) still holds acknowledged messages
            // with their text. The commit below moves them to tombstones before anything else can read them.
            bool upgraded = recovered.Any(Tombstoned);
            // Owed notices are rebuilt from the state as loaded, BEFORE the recovery commit, so that commit settles the
            // whole set once: a recovered source past its retention is dropped once there and published as no longer
            // owed. Rebuilding after the commit re-owed it (its record is still retained until the first Expire prunes
            // it), so the first delivery pass dropped the same advisory a second time (post-push audit of e398eba2, 1.10.1).
            owed = RebuildOwed();
            if (!existed || upgraded || !recovered.SequenceEqual(state.Messages)) Commit(state with { Messages = recovered });
            // B1: every owed native-cause advisory rebuilt from the durable records becomes eligible again now, so a restart
            // grants it at most one more grace. Seeded whether or not the recovery commit above ran: a clean reopen over an
            // already-Uncertain source commits nothing (X1d N-D5, design v5 addendum).
            long opened = this.clock.GetTimestamp();
            foreach (var (id, source) in owed) if (InGrace(source)) advisoryEligible.TryAdd(id, opened);
            // An inbox cursor belongs to this store opening. Retained full records already preserve acceptance order.
            (inboxSequences, inboxHighWater) = PrepareInboxSequences(state.Messages);
        }
        catch (JsonException ex) { ownership.Dispose(); throw new InvalidDataException("Broker state is malformed. It was preserved for recovery.", ex); }
        catch { ownership.Dispose(); throw; }
    }

    public Guid BrokerId { get { lock (gate) { EnsureOpen(); return state.BrokerId; } } }
    private DateTimeOffset Now => clock.GetUtcNow();

    public void Register(BrokerSession session)
    {
        lock (gate)
        {
            EnsureOpen();
            if (session is null || session.Address is null) Fail("invalid_session");
            session!.Address.Validate();
            if (session.Address.SessionId == NoticeSessionId) Fail("reserved_session");
            if (session.Address.BrokerId != state.BrokerId) Fail("foreign_registration");
            if (string.IsNullOrWhiteSpace(session.Adapter) || session.Adapter.Length > 80 || session.Adapter.Any(char.IsControl) ||
                session.Label is null || session.Label.Length > 160 || session.Label.Any(char.IsControl) ||
                // Away is the store's own display state for a retained mailbox, never a claim.
                !Enum.IsDefined(session.Activity) || session.Activity == SessionActivity.Away ||
                (session.Capabilities & ~(SessionCapabilities.Receive | SessionCapabilities.WakeIdle | SessionCapabilities.Reply | SessionCapabilities.NativeIdleGuard)) != 0 ||
                session.Capabilities.HasFlag(SessionCapabilities.NativeIdleGuard) &&
                    !session.Capabilities.HasFlag(SessionCapabilities.Receive | SessionCapabilities.WakeIdle))
                Fail("invalid_session");
            if (session.LeaseUntil <= Now || session.LeaseUntil > Now + BrokerLimits.MaximumSessionLease)
                Fail("invalid_lease");
            TrimSessions();
            var displaced = sessions.Keys.Where(a => a.SessionId == session.Address.SessionId && a != session.Address).ToArray();
            // At capacity a new registration may take a retained mailbox's slot (lapsed presence), never
            // a present session's. With only present sessions left the refusal stays session_limit.
            if (!sessions.ContainsKey(session.Address) && sessions.Count - displaced.Length >= limits.MaximumSessions &&
                EvictRetained(displaced) is null) Fail("session_limit");
            // A new incarnation supersedes only the same exact vendor session ID, never a title/cwd match.
            foreach (var previous in displaced)
                Forget(previous, "registration_replaced");
            sessions[session.Address] = session;
            ClearForgotten(session.Address);
            if (session.Adapter == "mcp") mailboxActivity[session.Address] = Now;
            else mailboxActivity.Remove(session.Address);
        }
    }

    // One EnterListening per admitted wait, one LeaveListening when it ends. The address stays listening until its last wait
    // ends; an unmatched leave changes nothing.
    public void EnterListening(SessionAddress address)
    {
        lock (gate) listening[address] = listening.GetValueOrDefault(address) + 1;
    }

    public void LeaveListening(SessionAddress address)
    {
        lock (gate)
        {
            if (!listening.TryGetValue(address, out int count)) return;
            if (count > 1) listening[address] = count - 1;
            else listening.Remove(address);
        }
    }

    // The directory as agents see it, through list_sessions and a paired broker's /federation/directory alike: a present
    // generic mailbox reads Idle only while its owner is inside a wait, else Unknown, because registering or renewing
    // proves nobody reads it (N-agentbroker-mailbox-activity-01). Native rows and the stored state are unchanged.
    public IReadOnlyList<BrokerSession> PresentedDirectory(bool forPeer = false)
    {
        lock (gate)
        {
            return Directory(forPeer).Select(s => s.Adapter == "mcp" && s.Activity == SessionActivity.Idle && !listening.ContainsKey(s.Address)
                ? s with { Activity = SessionActivity.Unknown } : s).ToArray();
        }
    }

    // What Status says about notices that never reached their sender (see WithSenderNotices).
    public NoticeDrops DroppedNotices() { lock (gate) { EnsureOpen(); return noticeDrops; } }

    public IReadOnlyList<BrokerSession> Directory(bool forPeer = false)
    {
        lock (gate)
        {
            EnsureOpen(); TrimSessions();
            var now = Now;
            // Peers see presence only, exactly as before mailboxes existed: a lapsed lease never leaves
            // this broker, so an older peer never meets Away and no wire record changes.
            if (forPeer) return sessions.Values.Where(s => s.LeaseUntil > now && !s.IsPrivate).ToArray();
            // Locally a retained mailbox is listed as Away with its last presence lease, now in the past.
            return sessions.Values.Where(s => s.LeaseUntil > now || Retained(s))
                .Select(s => s.LeaseUntil > now ? s : s with { Activity = SessionActivity.Away }).ToArray();
        }
    }

    // Only an existing addressable polling inbox can be extended: a present one, or a retained mailbox
    // whose owner is back (that call restores presence). Keep the read and replacement under the store
    // lock so retention ending, disconnection and a new incarnation cannot be undone.
    public BrokerSession? RenewPollingSession(SessionAddress address)
    {
        lock (gate)
        {
            EnsureOpen(); address.Validate();
            var now = Now;
            if (!sessions.TryGetValue(address, out var session) || session.Adapter != "mcp" || !Addressable(address))
                return null;
            mailboxActivity[address] = now;
            var until = now.AddMinutes(1);
            if (until <= session.LeaseUntil) return session;
            var renewed = session with { LeaseUntil = until };
            sessions[address] = renewed;
            return renewed;
        }
    }

    public void Disconnect(SessionAddress address)
    {
        lock (gate) { EnsureOpen(); Forget(address, "disconnected"); }
    }

    /// <summary>A present session, or a retained generic MCP mailbox. Native sessions only while live.</summary>
    public bool IsAddressable(SessionAddress address)
    {
        lock (gate) { EnsureOpen(); return Addressable(address); }
    }

    /// <summary>Time until this exact registration becomes unavailable without another mutation. Does not renew or scan messages.</summary>
    public TimeSpan TimeUntilAddressUnavailable(SessionAddress address)
    {
        lock (gate)
        {
            EnsureOpen(); address.Validate();
            if (!Addressable(address) || !sessions.TryGetValue(address, out var row)) return TimeSpan.Zero;
            DateTimeOffset until = row.LeaseUntil;
            if (row.Adapter == "mcp" && mailboxActivity.TryGetValue(address, out var seen) && seen + BrokerLimits.MailboxRetention > until)
                until = seen + BrokerLimits.MailboxRetention;
            var remaining = until - Now;
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    /// <summary>Frees one registration slot by evicting a retained mailbox; null when none is retained.</summary>
    public SessionAddress? EvictRetainedMailbox()
    {
        lock (gate) { EnsureOpen(); TrimSessions(); return EvictRetained([]); }
    }

    /// <summary>
    /// Applies a local privacy or pause choice to a retained mailbox. Registering would need a live lease,
    /// and the owner's choice is not the agent's activity, so presence and retention stay as they were.
    /// </summary>
    public void ApplyRetainedPreference(BrokerSession overlay)
    {
        lock (gate)
        {
            EnsureOpen();
            if (overlay is null || overlay.Address is null) Fail("invalid_session");
            if (!sessions.TryGetValue(overlay!.Address, out var current) || !Retained(current)) FailAvailability("recipient_unavailable", overlay.Address, "caller_recipient");
            if (!Enum.IsDefined(overlay.Activity) || overlay.Activity is SessionActivity.Away or SessionActivity.Disconnected)
                Fail("invalid_session");
            sessions[overlay.Address] = current! with { IsPrivate = overlay.IsPrivate, Activity = overlay.Activity };
        }
    }

    /// <summary>
    /// The task the next durable commit or registration removal completes. Capture it BEFORE checking state, check,
    /// then await outside every lock; a change in between has already completed it, so no change is missed.
    /// </summary>
    public Task ChangeSignal()
    {
        lock (gate) { EnsureOpen(); return changeSignal.Task; }
    }

    public IReadOnlyList<PeerTrust> Peers()
    {
        lock (gate) { EnsureOpen(); return state.Peers.ToArray(); }
    }

    // A location refresh must not invalidate an in-flight trusted read, but revocation and a
    // later pairing must. These process-local stamps never survive an outstanding operation.
    public PeerAuthorization? CapturePeerAuthorization(PeerTrust peer)
    {
        lock (gate)
        {
            EnsureOpen();
            return state.Peers.Any(p => p == peer) && peerAuthorizations.TryGetValue(peer.BrokerId, out var stamp)
                ? new(peer.BrokerId, stamp) : null;
        }
    }

    public bool IsPeerAuthorized(PeerAuthorization authorization)
    {
        lock (gate)
        {
            EnsureOpen();
            return peerAuthorizations.TryGetValue(authorization.BrokerId, out var stamp) && stamp == authorization.Stamp;
        }
    }

    // Lane attach-pairing R4 (Codex D's review of R3, finding 4): the current trust record of the pairing a generation names,
    // read under one store lock, or null once that pairing was revoked or replaced by a new pairing. A location-only refresh
    // keeps the generation, so the refreshed record, with its current endpoint, is returned.
    public PeerTrust? AuthorizedPeer(PeerAuthorization authorization)
    {
        lock (gate)
        {
            EnsureOpen();
            return IsPeerAuthorized(authorization) ? state.Peers.Find(p => p.BrokerId == authorization.BrokerId) : null;
        }
    }

    // Lane attach-pairing R4 (finding 3): one store decision for a peer's request. Null once the pairing generation that
    // authenticated it has ended (eligible does not run); otherwise what eligible says about the stored record that still
    // carries its text for messageId, read at that same instant. eligible runs under the store lock, so it must be short and
    // must not wait; it may read this store (the lock is re-entrant). The caller acts on the answer after the lock is released.
    public bool? DecideForAuthorizedPeer(PeerAuthorization authorization, Guid messageId, Func<MessageReceipt?, bool> eligible)
    {
        lock (gate)
        {
            EnsureOpen();
            if (!IsPeerAuthorized(authorization)) return null;
            return eligible(state.Messages.Find(r => r.Message.Id == messageId));
        }
    }

    // The transport supplies a pinned, verified address. Discovery itself cannot authorize a peer.
    public bool TryRefreshPeerEndpoint(PeerTrust expected, PeerAuthorization authorization, string endpoint)
    {
        lock (gate)
        {
            EnsureOpen();
            if (authorization.BrokerId != expected.BrokerId || !IsPeerAuthorized(authorization)) return false;
            var current = state.Peers.Find(p => p.BrokerId == expected.BrokerId);
            if (!ReferenceEquals(current, expected)) return false;
            var refreshed = expected with { Endpoint = endpoint };
            if (!ValidPeer(refreshed)) Fail("invalid_peer");
            if (endpoint == expected.Endpoint) return true;
            Commit(state with { Peers = state.Peers.Select(p => ReferenceEquals(p, expected) ? refreshed : p).ToList() });
            return true;
        }
    }

    // The caller is the local control boundary after an explicit user pairing confirmation.
    // Without a pair id (callers before lane 1211-revoke, and tests): the pairing reads as made before 2.1.0, so no revoke
    // notice can end it and its own revoke tells nobody. Its PairedAt is the caller's, so no pairing row names it.
    public void AuthorizePeer(PeerTrust peer)
    {
        lock (gate)
        {
            EnsureOpen();
            CheckAuthorizable(peer);
            AuthorizePeerCore(peer);
        }
    }

    // Under the store lock.
    private void CheckAuthorizable(PeerTrust peer)
    {
        if (!ValidPeer(peer)) Fail("invalid_peer");
        var existing = state.Peers.Find(p => p.BrokerId == peer.BrokerId);
        if (existing is not null && !string.Equals(existing.CertificateSha256, peer.CertificateSha256, StringComparison.OrdinalIgnoreCase))
            Fail("peer_identity_changed");
        if (state.Peers.Count(p => p.BrokerId != peer.BrokerId) >= limits.MaximumPeers) Fail("peer_limit");
    }

    // Under the store lock, after CheckAuthorizable.
    private void AuthorizePeerCore(PeerTrust peer)
    {
        var peers = state.Peers.Where(p => p.BrokerId != peer.BrokerId).ToList();
        peers.Add(peer);
        Commit(state with { Peers = peers });
        peerAuthorizations[peer.BrokerId] = Guid.NewGuid();
    }

    public void RevokePeer(Guid brokerId)
    {
        lock (gate)
        {
            EnsureOpen();
            Commit(state with
            {
                Peers = state.Peers.Where(p => p.BrokerId != brokerId).ToList(),
                Messages = state.Messages.Select(r =>
                    r.Message.Sender.BrokerId == brokerId || r.Message.Recipient.BrokerId == brokerId ? AfterPeerRevocation(r) : r).ToList()
            });
            peerAuthorizations.Remove(brokerId);
            mailboxForwardSupport.Remove(brokerId);
        }
    }

    internal static MessageReceipt RecoverReceiptOnOpen(MessageReceipt receipt, bool conflicted, bool peerRemoved, DateTimeOffset now)
    {
        if ((receipt.InPrivateMailbox || receipt.Message.AmendsMessageId.HasValue) && peerRemoved && !conflicted) return RevokedReceipt(receipt, now);
        // Recording an interrupted submission never dispatches it. Even a read-only conflict must release its recipient.
        return receipt.Status is MessageStatus.Submitting or MessageStatus.Submitted
            ? receipt with { Status = MessageStatus.Uncertain, UpdatedAt = now, Reason = "restart_during_submission" } : receipt;
    }

    private MessageReceipt AfterPeerRevocation(MessageReceipt receipt) =>
        IsConflicted(receipt.Message.Id) ? receipt : RevokedReceipt(receipt, Now);

    private static MessageReceipt RevokedReceipt(MessageReceipt receipt, DateTimeOffset now)
    {
        if (receipt.Status is MessageStatus.Submitting or MessageStatus.Submitted)
            return receipt with { Status = MessageStatus.Uncertain, Reason = "peer_revoked_during_submission", UpdatedAt = now };
        return IsPending(receipt.Status)
            ? receipt with { Status = MessageStatus.Refused, Reason = "peer_revoked", UpdatedAt = now }
            : receipt;
    }

    /// <param name="authenticatedBroker">Identity from the transport, never a field trusted from a payload.</param>
    public MessageReceipt Accept(BrokerMessage message, Guid authenticatedBroker, SenderPrincipal principal) =>
        Accept(message, authenticatedBroker, new LocalSenderAssessment(principal));

    // Lane attach-pairing R3 (cross-family review finding 1): a peer admission under the pairing generation that authenticated
    // the request. Under the store lock, before any other check and at the commit itself, the store refuses it with this code
    // once that pairing was revoked or replaced by a new pairing; a location-only refresh keeps the generation.
    public const string PeerAuthorizationChanged = "peer_authorization_changed";

    public MessageReceipt Accept(BrokerMessage message, PeerAuthorization authorization, SenderPrincipal principal) =>
        AcceptWithSubjects(message, authorization.BrokerId, new LocalSenderAssessment(principal), "caller_sender", "peer_recipient",
            requiredAuthorization: authorization);

    // Lane attach-pairing R3 (finding 2): a stored record whose publication completed, so a retry of it is idempotent. One still
    // marked incomplete (its admission evidence could not be confirmed) is not: an attachment retry meets the attachment
    // prerequisites again before the store may promote it.
    public bool HasCompletedAdmission(Guid messageId)
    {
        lock (gate)
        {
            EnsureOpen();
            return Stored(messageId, null, out _) is { IncompletePublication: false };
        }
    }

    // Lane attach-pairing R4 (Codex D's review of R3, finding 1): a peer's forward of a message ID that already holds a
    // COMPLETED admission, answered under one store lock, so the completion state, the sender and the text are decided
    // together. Null, with nothing changed, when no record holds the ID or its publication is incomplete, including a record
    // reopened from disk as incomplete: that record stays private until the generation-aware Accept promotes it. Otherwise the
    // store's idempotent answer: the receipt for the identical message from that broker at its current deadline state,
    // or its refusal (sender_mismatch, message_id_collision, unpaired_peer after a revoke).
    // R5 (Codex D's review of R4, HIGH): the ID is looked up ONCE, with the caller's text, and that captured record and its text
    // comparison go to AnswerStored, which never looks the ID up again and never admits. A second lookup could miss a compacted
    // record whose retention ended between the two reads and fall through to fresh
    // admission. So this call never admits a new record and never promotes an incomplete one (STORE_COMPLETED_ANSWER_ONE_LOOKUP,
    // STORE_COMPLETED_ANSWER_NEVER_ADMITS).
    public MessageReceipt? AcceptIfCompleted(BrokerMessage message, Guid authenticatedBroker, SenderPrincipal principal)
    {
        lock (gate)
        {
            EnsureOpen();
            if (message is null) return null;
            var now = Now;
            var existing = Stored(message.Id, message.Text, out bool sameText, now);
            if (existing is not { IncompletePublication: false }) return null;
            CheckSubmission(message, authenticatedBroker, principal);
            return AnswerStored(existing, sameText, message, principal, now);
        }
    }

    // The checks every submission meets before its stored record is consulted, shared by Accept and AcceptIfCompleted, so an
    // answer from a stored record keeps the message shape, reserved-ID, sender, principal, pairing and identity-conflict rules.
    private void CheckSubmission(BrokerMessage message, Guid authenticatedBroker, SenderPrincipal principal)
    {
        if (message is null || message.Sender is null || message.Recipient is null) Fail("invalid_message");
        message!.Sender.Validate(); message.Recipient.Validate();
        // Notices never pass through here, so nothing a caller or a peer submits can claim to be one.
        if (message.Sender.SessionId == NoticeSessionId || message.Recipient.SessionId == NoticeSessionId) Fail("reserved_session");
        // A submitted message holding a notice's ID could suppress that notice (see NoticeId).
        if (IsNoticeId(message.Id)) Fail("reserved_message_id");
        if (authenticatedBroker != message.Sender.BrokerId) Fail("sender_mismatch");
        if (!Enum.IsDefined(principal) || principal == SenderPrincipal.Legacy ||
            (principal is SenderPrincipal.PairedBroker or SenderPrincipal.PairedMailboxOnly) != (authenticatedBroker != state.BrokerId)) Fail("invalid_sender_principal");
        if (authenticatedBroker != state.BrokerId && !state.Peers.Any(p => p.BrokerId == authenticatedBroker))
            Fail("unpaired_peer");
        if (IsConflicted(message.Id) || message.ReplyTo is Guid parentKeyConflict && IsConflicted(parentKeyConflict)) Fail(IdentityConflict);
    }

    // The answer for a message ID that already holds a record, from the record and the text comparison the caller's ONE lookup
    // returned (Stored with the caller's text). An authenticated retry can recover its receipt after a recipient
    // disconnect/restart or message expiry; it must not create a new delivery or require a live old incarnation. An
    // acknowledged original is a tombstone: its text is compared by SHA-256, and a match returns the original receipt carrying
    // the caller's (identical) text, so a peer's receipt check still passes. It returns a receipt or refuses; it never looks the
    // ID up again and never reaches fresh admission (R5).
    private MessageReceipt AnswerStored(MessageReceipt existing, bool sameText, BrokerMessage message, SenderPrincipal principal, DateTimeOffset now)
    {
        if (!sameText || existing.Message != message ||
            principal == SenderPrincipal.PairedMailboxOnly && (!existing.InPrivateMailbox || existing.IncompletePublication))
            Fail("message_id_collision");
        var expired = ApplyDeadline(existing, now);
        if (expired != existing)
        {
            Commit(state with { Messages = state.Messages.Select(r => r == existing ? expired : r).ToList() });
            return expired;
        }
        if (existing.IncompletePublication && existing.Principal == principal && existing.Status == MessageStatus.Accepted)
            return RetryPublication(existing);
        return WithAdmissionHealth(existing);
    }

    public MessageReceipt Accept(BrokerMessage message, Guid authenticatedBroker, LocalSenderAssessment assessment) =>
        AcceptWithSubjects(message, authenticatedBroker, assessment, "caller_sender", "peer_recipient");

    // Subject labels change diagnostics only; admission, idempotence and exact-address routing stay shared.
    private MessageReceipt AcceptWithSubjects(BrokerMessage message, Guid authenticatedBroker, LocalSenderAssessment assessment, string senderSubject, string recipientSubject,
        Guid? implicitReplyParent = null, PeerAuthorization? requiredAuthorization = null)
    {
        var principal = assessment.Principal;
        lock (gate)
        {
            EnsureOpen();
            if (requiredAuthorization is not null && !(peerAuthorizations.TryGetValue(requiredAuthorization.BrokerId, out var generation) &&
                generation == requiredAuthorization.Stamp)) Fail(PeerAuthorizationChanged);
            CheckSubmission(message, authenticatedBroker, principal);
            // Send and AcceptReply rebuild a retry from the full record still in the snapshot.
            // Answer that record even when a retention sweep has not yet removed it.
            var existing = Stored(message.Id, message.Text, out bool sameText);
            if (existing is not null) return AnswerStored(existing, sameText, message, principal, Now);
            // A delayed terminal notice can outlive its source. Keep its UUID reserved until that notice's ordinary
            // retention ends, without extending source retention or changing the legacy notice ID. Stable source retries
            // above still return their original receipt. New messages should always choose a fresh UUID.
            var previousNotice = Stored(NoticeId(message.Id), null, out _);
            if (previousNotice is not null && previousNotice.Message.ExpiresAt > Now - RecordGrace) Fail("message_id_collision");
            ValidateMessage(message, fromPeer: authenticatedBroker != state.BrokerId);
            // Only direct federation. This rejects forwarding a third broker's message or a peer
            // asking us to route onward to another peer.
            if (authenticatedBroker != state.BrokerId && message.Recipient.BrokerId != state.BrokerId) Fail("transit_refused");
            if (message.Recipient.BrokerId != state.BrokerId && !state.Peers.Any(p => p.BrokerId == message.Recipient.BrokerId))
                Fail("unpaired_peer");

            // A retained generic mailbox (lapsed presence) still sends and receives; native sessions must be live.
            if (authenticatedBroker == state.BrokerId && !Addressable(message.Sender)) FailAvailability("sender_unavailable", message.Sender, senderSubject);
            if (authenticatedBroker == state.BrokerId && message.ReplyTo is not null &&
                !sessions[message.Sender].Capabilities.HasFlag(SessionCapabilities.Reply)) Fail("sender_cannot_reply");
            if (message.Recipient.BrokerId == state.BrokerId)
            {
                if (!sessions.TryGetValue(message.Recipient, out var target) || !Addressable(message.Recipient)) FailAvailability("recipient_unavailable", message.Recipient, recipientSubject);
                if (authenticatedBroker != state.BrokerId && target!.IsPrivate) Fail("private_session");
                if (!target!.Capabilities.HasFlag(SessionCapabilities.Receive)) Fail("recipient_cannot_receive");
            }
            MessageReceipt? parentReceipt = null;
            bool protectedAmendment = false;
            if (message.AmendsMessageId is Guid predecessorId)
            {
                var predecessor = Stored(predecessorId, null, out _);
                if (AmendmentPredecessorFailure(message, predecessor) is { } failure) Fail(failure);
                protectedAmendment = !predecessor!.CanActuate;
                if (SenderAdmission.CanActuate(principal))
                {
                    evidence.CheckAvailability();
                    if (evidence.Failure is not null) Fail("amendment_evidence_unavailable");
                }
            }
            if (message.ReplyTo is Guid replyId)
            {
                // A tombstoned parent keeps every field a reply is checked against; only its text is gone.
                parentReceipt = Stored(replyId, null, out _);
                var parent = parentReceipt?.Message;
                if (parent is null || parent.ConversationId != message.ConversationId ||
                    parent.Recipient != message.Sender || parent.Sender != message.Recipient ||
                    parent.RemainingReplies <= 0 || message.RemainingReplies != parent.RemainingReplies - 1)
                    Fail("invalid_reply");
            }
            else if (message.RemainingReplies != limits.MaximumReplies) Fail("invalid_reply_budget");
            var retained = Expire(state.Messages);
            var receipt = PendingMessage(message, Now, principal, protectedAmendment || parentReceipt is { InPrivateMailbox: true }, assessment);
            if (IsMailboxOnlyOutbound(receipt))
            {
                // A new batch must not inherit a capability reported for an earlier, completed batch.
                Guid peer = message.Recipient.BrokerId;
                if (!retained.Any(r => r.Status is MessageStatus.Accepted or MessageStatus.Submitting &&
                    r.Message.Recipient.BrokerId == peer && IsMailboxOnlyOutbound(r))) mailboxForwardSupport.Remove(peer);
                if (!MailboxPeerSupported(peer))
                    receipt = receipt with { Reason = SenderAdmission.PeerSupportRequired };
            }
            bool separateStores = parentReceipt is not null && (receipt.InPrivateMailbox != parentReceipt.InPrivateMailbox ||
                receipt.Message.AmendsMessageId.HasValue != parentReceipt.Message.AmendsMessageId.HasValue);
            if (implicitReplyParent is Guid parentId && !separateStores) StageLocalReplyReceipt(retained, parentId);
            // Only messages that still carry their text count here; acknowledged ones are tombstones.
            if (retained.Count(receipt => !Tombstoned(receipt)) + AlternativeTextCount >= limits.MaximumMessages) Fail("message_limit");
            // Every message admitted here may become a tombstone, so the tombstone cap bounds both together and an
            // acknowledgement never has to drop a tombstone (which would lose a retry's de-duplication) to fit.
            PruneTombstones();
            if ((long)retained.Count + tombstones.Count + AlternativeRecordCount >= limits.MaximumTombstones) Fail("message_limit");
            if (retained.Count(r => r.Message.Recipient == message.Recipient && IsOutstanding(r.Status)) +
                AlternativePending(message.Recipient) >= limits.MaximumPendingPerSession)
                Fail("recipient_queue_full");
            retained.Add(receipt); Commit(state with { Messages = retained });
            receipt = Stored(message.Id, null, out _)!;
            if (implicitReplyParent is Guid parentKey && parentReceipt is not null && receipt.InPrivateMailbox != parentReceipt.InPrivateMailbox &&
                NeedsRecipientReceipt(parentReceipt, Now) &&
                parentReceipt!.Message.Sender.BrokerId == state.BrokerId && parentReceipt.Message.Recipient.BrokerId == state.BrokerId &&
                sessions[message.Sender].Capabilities.HasFlag(SessionCapabilities.Receive))
                AppendEvent(new JsonObject { ["event"] = "reply_settle_skipped_restricted", ["messageId"] = message.Id.ToString("D"),
                    ["parentId"] = parentKey.ToString("D") });
            return receipt;
        }
    }

    // Fresh reply admission has already checked the exact reversed participants, caller, addressability and Reply
    // capability under gate. This extra recipient receipt is conditional: Reply-only sessions still admit replies.
    // Stage it before capacity checks, so a local parent's tombstone can fund the reply's text slot, but publish both
    // only with the one successful admission commit. Generic Accept/federation ingress and stable-ID retries never call it.
    private void StageLocalReplyReceipt(List<MessageReceipt> messages, Guid parentId)
    {
        int index = messages.FindIndex(receipt => receipt.Message.Id == parentId);
        if (index < 0) return; // An already acknowledged parent may be a tombstone.
        var parent = messages[index];
        if (parent.Message.Sender.BrokerId != state.BrokerId || parent.Message.Recipient.BrokerId != state.BrokerId) return;
        var now = Now;
        if (!NeedsRecipientReceipt(parent, now)) return;
        if (!sessions[parent.Message.Recipient].Capabilities.HasFlag(SessionCapabilities.Receive)) return;
        messages[index] = parent with { Status = MessageStatus.Delivered, UpdatedAt = now, Reason = "reply_receipt", Attempts = 1 };
    }

    /// <summary>
    /// Creates a reply once under the same state lock as admission. Stable-ID retries reuse the
    /// originally persisted timestamps; they cannot turn into a new payload merely because time passed.
    /// The parent's expiry is its delivery deadline, not a deadline for completing and replying to work. Fresh replies
    /// also settle a still-pending both-local parent when the replying session currently has Receive permission.
    /// </summary>
    public MessageReceipt AcceptReply(Guid originalMessageId, Guid messageId, string text, Guid authenticatedBroker, SenderPrincipal principal) =>
        AcceptReply(originalMessageId, messageId, text, authenticatedBroker, new LocalSenderAssessment(principal));

    public MessageReceipt AcceptReply(Guid originalMessageId, Guid messageId, string text, Guid authenticatedBroker, LocalSenderAssessment assessment)
    {
        lock (gate)
        {
            EnsureOpen();
            var parent = Stored(originalMessageId, null, out _)?.Message;
            if (parent is null) Fail("invalid_reply");
            if (authenticatedBroker != parent.Recipient.BrokerId) Fail("sender_mismatch");
            if (authenticatedBroker != state.BrokerId && !state.Peers.Any(peer => peer.BrokerId == authenticatedBroker))
                Fail("unpaired_peer");
            var existing = Stored(messageId, text, out bool sameText);
            if (existing is not null)
            {
                var reply = existing.Message;
                if (reply.ReplyTo != parent.Id || reply.ConversationId != parent.ConversationId ||
                    reply.Sender != parent.Recipient || reply.Recipient != parent.Sender || !sameText ||
                    parent.RemainingReplies <= 0 || reply.RemainingReplies != parent.RemainingReplies - 1)
                    Fail("message_id_collision");
                // Reentrant admission rechecks transport authority and returns/ages the same receipt.
                // As with Accept retries, a disconnected old incarnation does not create a delivery.
                return AcceptWithSubjects(reply, authenticatedBroker, assessment, "stored_request_recipient", "stored_request_sender");
            }
            if (parent.RemainingReplies <= 0) Fail("invalid_reply");
            var now = Now;
            return AcceptWithSubjects(new(messageId, parent.ConversationId, parent.Id, parent.Recipient, parent.Sender,
                text, now, now.AddMinutes(limits.DefaultMessageLifetimeMinutes), parent.RemainingReplies - 1), authenticatedBroker,
                assessment, "stored_request_recipient", "stored_request_sender", parent.Id);
        }
    }

    /// <summary>
    /// Creates or recovers a new (non-reply) message from caller-supplied fields only. A retry compares
    /// sender, recipient, text, the absence of ReplyTo and, when given, the conversation; never a
    /// timestamp, so a client that regenerates its clock fields on retry recovers its receipt instead of
    /// colliding. Modelled on AcceptReply: one lock, timestamps fixed by the first admission.
    /// </summary>
    public MessageReceipt Send(SessionAddress sender, SessionAddress recipient, Guid messageId, string text,
        Guid? conversationId, int lifetimeMinutes, Guid authenticatedBroker, SenderPrincipal principal) =>
        Send(sender, recipient, messageId, text, conversationId, lifetimeMinutes, authenticatedBroker, new LocalSenderAssessment(principal));

    public MessageReceipt Send(SessionAddress sender, SessionAddress recipient, Guid messageId, string text,
        Guid? conversationId, int lifetimeMinutes, Guid authenticatedBroker, LocalSenderAssessment assessment)
        => Send(sender, recipient, messageId, text, conversationId, lifetimeMinutes, authenticatedBroker, assessment, null);

    public MessageReceipt Send(SessionAddress sender, SessionAddress recipient, Guid messageId, string text,
        Guid? conversationId, int lifetimeMinutes, Guid authenticatedBroker, LocalSenderAssessment assessment, Guid? amendsMessageId)
    {
        lock (gate)
        {
            EnsureOpen();
            if (sender is null || recipient is null || text is null || messageId == Guid.Empty ||
                conversationId == Guid.Empty || lifetimeMinutes < 0) Fail("invalid_message");
            sender!.Validate(); recipient!.Validate();
            var existing = Stored(messageId, text, out bool sameText);
            if (existing is not null)
            {
                var sent = existing.Message;
                if (sent.AmendsMessageId != amendsMessageId) Fail("message_id_collision");
                if (sent.Sender != sender || sent.Recipient != recipient || !sameText || sent.ReplyTo is not null ||
                    conversationId is Guid conversation && sent.ConversationId != conversation)
                    Fail("message_id_collision");
                // The requested lifetime is ignored on a retry. Reentrant admission rechecks transport
                // authority and returns (or ages) the stored receipt, exactly as a reply retry does.
                return Accept(sent, authenticatedBroker, assessment);
            }
            var now = Now;
            var lifetime = TimeSpan.FromMinutes(lifetimeMinutes == 0 ? limits.DefaultMessageLifetimeMinutes : lifetimeMinutes);
            if (lifetime > BrokerLimits.MaximumLifetime) lifetime = BrokerLimits.MaximumLifetime;
            var assignedConversation = conversationId ?? (amendsMessageId is Guid predecessor
                ? Stored(predecessor, null, out _)?.Message.ConversationId : null) ?? messageId;
            return Accept(new BrokerMessage(messageId, assignedConversation, null, sender, recipient, text, now, now + lifetime,
                limits.MaximumReplies) { AmendsMessageId = amendsMessageId }, authenticatedBroker, assessment);
        }
    }

    public IReadOnlyList<MessageReceipt> Messages(SessionAddress participant)
    {
        lock (gate)
        {
            EnsureOpen();
            participant.Validate();
            evidence.CheckAvailability();
            var messages = Expire(state.Messages);
            if (!messages.SequenceEqual(state.Messages)) Commit(state with { Messages = messages });
            var history = state.Messages.Where(r => r.Message.Sender == participant || r.Message.Recipient == participant).ToList();
            // An acknowledged message stays in the history, with its status and routing and an empty Text.
            PruneTombstones();
            if (tombstonesByParticipant.TryGetValue(participant, out var acknowledged))
                history.AddRange(acknowledged.Select(id => Render(tombstones[id], "")));
            return history.Select(WithAdmissionHealth).ToArray();
        }
    }

    // What one wait_for_messages pass needs: this recipient's records still Accepted, oldest first, at most `limit`. A
    // tombstone is only ever Delivered or Refused (Tombstoned), so none can qualify, and this never renders the
    // participant's tombstone history the way Messages does for every read_inbox page (N-broker-e-02: at the 65,536
    // bound each wait pass rebuilt the whole retained history only to discard it). The expire-and-commit step is the
    // one Messages runs, so a record past its deadline reads Expired here as well, and is never returned.
    public IReadOnlyList<MessageReceipt> AcceptedIncoming(SessionAddress recipient, int limit) =>
        SelectAcceptedIncoming(recipient, limit, includeMailboxOnly: true);

    public IReadOnlyList<MessageReceipt> AcceptedForDelivery(SessionAddress recipient, int limit) =>
        SelectAcceptedIncoming(recipient, limit, includeMailboxOnly: false);

    private IReadOnlyList<MessageReceipt> SelectAcceptedIncoming(SessionAddress recipient, int limit, bool includeMailboxOnly)
    {
        lock (gate)
        {
            EnsureOpen();
            recipient.Validate();
            if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
            if (!includeMailboxOnly) evidence.CheckAvailability();
            var messages = Expire(state.Messages);
            if (!messages.SequenceEqual(state.Messages)) Commit(state with { Messages = messages });
            return state.Messages.Where(r => r.Message.Recipient == recipient && r.Status == MessageStatus.Accepted &&
                (includeMailboxOnly || MayDispatch(r)))
                .OrderBy(r => r.Message.CreatedAt).ThenBy(r => r.Message.Id).Take(limit).ToArray();
        }
    }

    public MessageReceipt? BeginDelivery(IReadOnlySet<Guid>? excludedMessageIds = null)
    {
        lock (gate)
        {
            EnsureOpen();
            var messages = Expire(state.Messages);
            ObserveDirectoryWaits();
            if (messages.Any(r => r.Status == MessageStatus.Accepted && r.CanActuate)) evidence.CheckAvailability();
            // Re-evaluate mutable local policy immediately before claiming. Prior acceptance never
            // grants a permanent right to a session that became private or lost its receive capability.
            for (int i = 0; i < messages.Count; i++)
            {
                var r = messages[i];
                if (r.Status != MessageStatus.Accepted || r.Message.Recipient.BrokerId != state.BrokerId || IsConflicted(r.Message.Id)) continue;
                // A discovery-verified successor ends only a never-submitted predecessor's queued delivery.
                // A lease lapse alone is inconclusive; submitted or uncertain native input is never replayed.
                if (NativeReplacement(r.Message.Recipient) is not null)
                {
                    messages[i] = r with { Status = MessageStatus.Refused, Reason = "recipient_replaced", UpdatedAt = Now };
                    continue;
                }
                if (!sessions.TryGetValue(r.Message.Recipient, out var target) || !Live(target.Address)) continue;
                string? refusal = r.Message.Sender.BrokerId != state.BrokerId && target.IsPrivate ? "private_session" :
                    !target.Capabilities.HasFlag(SessionCapabilities.Receive) ? "recipient_cannot_receive" : null;
                if (refusal is not null) messages[i] = r with { Status = MessageStatus.Refused, Reason = refusal, UpdatedAt = Now };
            }
            var inflight = messages.Where(r => r.Status == MessageStatus.Submitting).Select(r => r.Message.Recipient).ToHashSet();
            // One sender's messages to one recipient go in the order this broker accepted them: list order, because Accept
            // appends, while createdAt is the sender's own claim. A newer message waits while an older one for the same pair is
            // still Accepted but cannot go now (backing off after a deferral, or its recipient busy); its expiry ends the wait.
            // Other senders to the same recipient are not held. Agents on another workstation saw replies overtake earlier
            // messages (2026-10-28), because the old pick took the first Accepted message outside the backoff set.
            var waiting = new HashSet<(SessionAddress Sender, SessionAddress Recipient)>();
            var waitingCorrections = new HashSet<(SessionAddress Sender, SessionAddress Recipient)>();
            Dictionary<Guid, MessageReceipt>? predecessors = null;
            int index = -1;
            for (int i = 0; i < messages.Count; i++)
            {
                var r = messages[i];
                if (r.Status != MessageStatus.Accepted) continue;
                var pair = (r.Message.Sender, r.Message.Recipient);
                // Settle an impossible link before it can reserve its pair. A later correction
                // can then start in this same pass.
                if (r.Message.AmendsMessageId is Guid parentId && r.Message.Recipient.BrokerId != state.BrokerId)
                {
                    predecessors ??= messages.ToDictionary(row => row.Message.Id);
                    if (!predecessors.TryGetValue(parentId, out var parent) && tombstones.TryGetValue(parentId, out var history))
                        parent = Render(history, "");
                    // An older policy can leave more replies on disk than today's budget permits.
                    string? failure = r.MissingPredecessorReplies >= MissingPredecessorReplyLimit
                        ? "amendment_predecessor_missing_at_peer" : AmendmentPredecessorFailure(r.Message, parent);
                    if (failure is not null)
                    {
                        messages[i] = predecessors[r.Message.Id] = r with { Status = MessageStatus.Refused, Reason = failure, UpdatedAt = Now };
                        continue;
                    }
                    if (!waitingCorrections.Add(pair)) continue;
                }
                if (!MayStartDelivery(r) || waiting.Contains(pair)) continue;
                if (excludedMessageIds?.Contains(r.Message.Id) != true && !inflight.Contains(r.Message.Recipient) &&
                    (r.Message.Recipient.BrokerId != state.BrokerId || Ready(r.Message.Recipient))) { index = i; break; }
                waiting.Add(pair);
            }
            MessageReceipt? next = null;
            if (index >= 0)
            {
                next = messages[index] with { Status = MessageStatus.Submitting, UpdatedAt = Now, Attempts = messages[index].Attempts + 1,
                    ClaimNonce = Guid.NewGuid() };
                messages[index] = next;
            }
            // Also commit when an owed notice can now be admitted (its sender came back, or its queue has room) or must be
            // dropped (its source's retention ended); a pass with nothing else to write never writes for a notice that still
            // cannot be admitted and is still within retention.
            if (!messages.SequenceEqual(state.Messages) || owed.Count > 0 && OwedReady(messages)) Commit(state with { Messages = messages });
            if (next is null) return null;
            evidence.CheckAvailability();
            if (MayStartDelivery(next)) return next;
            // This claim never left the store. An evidence failure during the commit cannot
            // strand it in Submitting or hold up the next eligible message for this recipient.
            ReleaseUnsubmittedClaim(next, SenderAdmission.EvidenceReason);
            return null;
        }
    }

    public DeliveryClaim? BeginDeliveryClaim(IReadOnlyDictionary<Guid, Guid>? excludedAdmissions = null)
    {
        lock (gate)
        {
            var excluded = excludedAdmissions is null ? null : state.Messages.Where(receipt =>
                excludedAdmissions.TryGetValue(receipt.Message.Id, out Guid epoch) && epoch == receipt.AdmissionEpoch)
                .Select(receipt => receipt.Message.Id).ToHashSet();
            return BeginDelivery(excluded) is { } receipt ? DeliveryClaim.Capture(receipt) : null;
        }
    }

    public static Guid ReceiptAdmissionEpoch(MessageReceipt snapshot) => snapshot.AdmissionEpoch;

    // Lane 1109-q (Codex queue wake, DESIGN 2.2 gate 8, amendment A7): runs action only while the claim is still this attempt's
    // (the message is Submitting with this ClaimNonce and admission epoch, the DeliveryClaim.Matches rule settlement uses), and
    // runs it UNDER the store's gate, the lock every acknowledgement and settlement takes. So the claim check and the
    // irreversible step are one serialization boundary: an acknowledgement either lands before (false, nothing runs) or waits
    // until action returns. action must be short and synchronous and must not call back into this store from another thread;
    // the caller releases nothing it awaits under it. Lock order: CodexQueueAdapter.admission, then this gate, then the adapter's
    // accounting lock.
    public bool RunIfClaimCurrent(DeliveryClaim claim, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (gate)
        {
            EnsureOpen();
            evidence.CheckAvailability();
            if (!MayDispatch(claim.Receipt)) return false;
            if (!claim.Matches(state.Messages.Find(current => current.Message.Id == claim.Message.Id))) return false;
            action();
            return true;
        }
    }

    public bool CanStartSubmission(DeliveryClaim claim)
    {
        lock (gate)
        {
            EnsureOpen();
            evidence.CheckAvailability();
            var current = state.Messages.Find(r => r.Message.Id == claim.Message.Id);
            return current is not null && MayStartDelivery(current) && claim.Matches(current);
        }
    }

    // Lane 1109-q (DESIGN 2.2 gate 3): whether an incoming wait is active on this exact address right now.
    public bool IsListening(SessionAddress address)
    {
        lock (gate) return listening.ContainsKey(address);
    }

    // Lane 1109-q (DESIGN 2.3, the outstanding rule): whether any held receipt satisfies the predicate, read under the store's
    // gate so it sees one consistent state. Settled-and-acknowledged messages are tombstones here and never match.
    public bool AnyReceipt(Func<MessageReceipt, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        lock (gate)
        {
            EnsureOpen();
            return state.Messages.Any(predicate);
        }
    }

    public bool TryCompleteDelivery(DeliveryClaim claim, MessageStatus outcome, string? reason, out MessageReceipt? receipt)
    {
        lock (gate)
        {
            EnsureOpen(); receipt = null;
            if (!claim.Matches(state.Messages.Find(current => current.Message.Id == claim.Message.Id))) return false;
            receipt = CompleteDelivery(claim.Receipt, outcome, reason); return true;
        }
    }

    public MessageReceipt CompleteDelivery(MessageReceipt expected, MessageStatus outcome, string? reason = null)
    {
        lock (gate)
        {
            EnsureOpen();
            Guid messageId = expected.Message.Id;
            if (outcome is not (MessageStatus.Submitted or MessageStatus.Delivered or MessageStatus.Held or MessageStatus.Refused or MessageStatus.Uncertain))
                Fail("invalid_outcome");
            if (reason?.Length > 80 || reason?.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') == true) Fail("invalid_reason");
            var messages = state.Messages.ToList();
            var index = messages.FindIndex(r => r.Message.Id == messageId);
            if (index < 0 || !DeliveryClaim.Capture(expected).Matches(messages[index])) Fail("message_not_submitting");
            var next = messages[index] with { Status = outcome, Reason = reason, UpdatedAt = Now };
            messages[index] = next; Commit(state with { Messages = messages }); return Stored(messageId, null, out _)!;
        }
    }

    /// <summary>
    /// The receipt of a message this broker holds. An acknowledged message this broker sent is a tombstone and is
    /// answered with its status, routing and timestamps and an empty Text: real message text is never empty or
    /// whitespace, so an empty Text always means the broker no longer has it. For local tools only.
    /// </summary>
    public MessageReceipt? FindReceipt(Guid messageId)
    {
        lock (gate)
        {
            EnsureOpen();
            evidence.CheckAvailability();
            // A passed deadline reads as Expired at once rather than after the next delivery pass, and owes its notice.
            ExpireReceipts();
            return WithWaitReason(Stored(messageId, null, out _));
        }
    }

    // Both receipt queries hold the store gate. Only local callers render tombstones and wait reasons.
    private void ExpireReceipts()
    {
        var messages = Expire(state.Messages);
        if (!messages.SequenceEqual(state.Messages)) Commit(state with { Messages = messages });
    }

    // N-broker-next-01: BeginDelivery skips a message whose native recipient is not Ready without a word, so a message to a
    // busy Claude session (or a Codex chat whose directory reports it busy) waited Accepted with no reason, and its sender's
    // receipt could not tell busy from lost. Only a Codex chat of Unknown activity was claimed and came back with
    // native_context_busy. The receipt now names the wait, derived when it is read from the recipient's present state: never
    // written (a delivery pass makes no journal write for it, and it cannot go stale), never a claim, and the pick order is
    // untouched. Only for a message never attempted (a deferral's own reason stays), and never for a present generic
    // mailbox: its Accepted already means unread, which send's advisory says.
    private MessageReceipt? WithWaitReason(MessageReceipt? receipt)
    {
        if (receipt is not null) receipt = WithAdmissionHealth(receipt);
        if (receipt is not { Status: MessageStatus.Accepted, Reason: null } || receipt.Message.Recipient.BrokerId != state.BrokerId) return receipt;
        // A native row that lapsed (the Codex flicker) is what a lost-looking wait mostly is: say so. A mailbox the broker
        // no longer holds (its retention ended, or a restart dropped its registration) reads the same, which is true: its
        // owner registers again with the same clientId and incarnation to reach it.
        bool present = sessions.TryGetValue(receipt.Message.Recipient, out var target);
        if (present && target!.Adapter == "mcp") return receipt;
        if (!present || !Live(target!)) return receipt with { Reason = "recipient_unavailable" };
        // Without Receive the next delivery pass refuses it (recipient_cannot_receive); a Ready recipient is claimed next.
        if (!target!.Capabilities.HasFlag(SessionCapabilities.Receive) || Ready(target.Address)) return receipt;
        return receipt with
        {
            Reason = !target.Capabilities.HasFlag(SessionCapabilities.WakeIdle) ? "recipient_wake_unavailable" : target.Activity switch
            {
                SessionActivity.Busy => "recipient_busy",
                SessionActivity.ApprovalRequired => "recipient_awaiting_approval",
                SessionActivity.Interrupted => "recipient_interrupted",
                _ => "recipient_activity_unknown",
            }
        };
    }

    /// <summary>
    /// Looks up a full record in the current snapshot without applying expiry. A tombstoned or unknown ID returns null.
    /// PeerReceiptWithText applies expiry and checks which full records the requesting peer may see.
    /// </summary>
    public MessageReceipt? FindReceiptWithText(Guid messageId)
    {
        lock (gate) { EnsureOpen(); return state.Messages.Find(r => r.Message.Id == messageId); }
    }

    /// <summary>Persisted outbound receipt reconciliation, independent of volatile sender registrations.</summary>
    public IReadOnlyList<MessageReceipt> OutboundAwaitingReceipt(Guid peerBrokerId, int max = 64, Guid? afterMessageId = null)
    {
        lock (gate)
        {
            EnsureOpen();
            if (peerBrokerId == Guid.Empty || peerBrokerId == state.BrokerId) Fail("invalid_peer");
            if (max is < 1 or > 64) Fail("invalid_limit");
            var messages = Expire(state.Messages);
            if (!messages.SequenceEqual(state.Messages)) Commit(state with { Messages = messages });
            var eligible = state.Messages.Where(r => r.Message.Sender.BrokerId == state.BrokerId && r.Message.Recipient.BrokerId == peerBrokerId &&
                r.Status is MessageStatus.Submitted or MessageStatus.Uncertain or MessageStatus.Held).ToArray();
            int previous = afterMessageId is Guid cursor ? Array.FindIndex(eligible, r => r.Message.Id == cursor) : -1;
            if (previous < 0) return eligible.Take(max).ToArray(); // An expired/settled cursor restarts safely.
            return eligible.Skip(previous + 1).Concat(eligible.Take(previous + 1)).Take(max).ToArray();
        }
    }

    /// <summary>
    /// Releases a claimed message only when the adapter has authoritative proof that no model input
    /// was submitted. Generic errors/timeouts must complete Uncertain instead. Never releases a
    /// Submitted/Uncertain claim, so an ambiguous native input cannot be blindly replayed.
    /// </summary>
    public bool TryReleaseUnsubmittedClaim(DeliveryClaim claim, string? reason, out MessageReceipt? receipt)
    {
        lock (gate)
        {
            EnsureOpen(); receipt = null;
            if (!claim.Matches(state.Messages.Find(current => current.Message.Id == claim.Message.Id))) return false;
            receipt = ReleaseUnsubmittedClaim(claim.Receipt, reason); return true;
        }
    }

    public MessageReceipt ReleaseUnsubmittedClaim(MessageReceipt expected, string? reason = null)
    {
        lock (gate)
        {
            EnsureOpen();
            Guid messageId = expected.Message.Id;
            reason ??= "deferred_not_submitted";
            if (string.IsNullOrEmpty(reason) || reason.Length > 80 || reason.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                Fail("invalid_reason");
            var messages = state.Messages.ToList();
            int index = messages.FindIndex(r => r.Message.Id == messageId);
            if (index < 0 || !DeliveryClaim.Capture(expected).Matches(messages[index])) Fail("message_not_submitting");
            var previous = messages[index];
            var next = previous.Message.ExpiresAt <= Now
                ? previous with { Status = MessageStatus.Expired, UpdatedAt = Now, Reason = "expired" }
                : previous with { Status = MessageStatus.Accepted, UpdatedAt = Now, Reason = reason, Attempts = 0 };
            if (next.Status == MessageStatus.Accepted && reason == "amendment_predecessor_unavailable" &&
                next.Message.AmendsMessageId is Guid parentId && next.Message.Recipient.BrokerId != state.BrokerId)
                next = AfterMissingPredecessor(next, parentId);
            messages[index] = next; Commit(state with { Messages = messages });
            ObserveAdapterWait(next, reason);
            return next;
        }
    }

    /// <summary>Records an explicit recipient receipt. Transport admission alone is Submitted.</summary>
    public MessageReceipt RecordRecipientReceipt(Guid messageId, SessionAddress recipient, Guid authenticatedBroker,
        MessageStatus outcome, SenderPrincipal actingPrincipal) =>
        RecordRecipientReceipt(messageId, recipient, authenticatedBroker, outcome, actingPrincipal, out _);

    public MessageReceipt RecordRecipientReceipt(Guid messageId, SessionAddress recipient, Guid authenticatedBroker,
        MessageStatus outcome, SenderPrincipal actingPrincipal, out bool changed) =>
        RecordReceipt(messageId, recipient, authenticatedBroker, outcome,
            outcome == MessageStatus.Refused && !SenderAdmission.CanActuate(actingPrincipal) ? SenderAdmission.UnverifiedRefusal : "recipient_receipt", out changed);

    // A paired broker's verified receipt for a message this broker sent. Expired keeps its meaning as this broker's own
    // deadline, so the peer's Expired is recorded as Refused with reason peer_expired: before, it was recorded as
    // recipient_receipt and the sender's notice said its recipient refused a message that had expired unread
    // (N-agentbroker-peer-expired-01).
    public MessageReceipt RecordPeerReceipt(MessageReceipt expected, SessionAddress recipient, Guid peerBroker, MessageStatus remoteStatus)
        => RecordPeerReceipt(expected, recipient, peerBroker, remoteStatus, null);

    public MessageReceipt RecordPeerReceipt(MessageReceipt expected, SessionAddress recipient, Guid peerBroker, MessageStatus remoteStatus,
        string? remoteReason)
    {
        lock (gate)
        {
            EnsureOpen();
            if (!HasAdmission(expected)) Fail("message_not_current");
            return remoteStatus == MessageStatus.Expired
            ? RecordReceipt(expected.Message.Id, recipient, peerBroker, MessageStatus.Refused, "peer_expired", out _)
            : RecordReceipt(expected.Message.Id, recipient, peerBroker, remoteStatus,
                remoteStatus == MessageStatus.Refused ? PeerReceiptPolicy.ReconciledRefusalReason(remoteReason) : "recipient_receipt", out _);
        }
    }

    public bool TryRecordPeerReceipt(MessageReceipt expected, SessionAddress recipient, Guid peerBroker, MessageStatus remoteStatus,
        string? remoteReason, out MessageReceipt? receipt)
    {
        lock (gate)
        {
            EnsureOpen(); receipt = null;
            if (!HasAdmission(expected)) return false;
            receipt = RecordPeerReceipt(expected, recipient, peerBroker, remoteStatus, remoteReason); return true;
        }
    }

    private bool HasAdmission(MessageReceipt expected)
    {
        var full = state.Messages.Find(current => current.Message.Id == expected.Message.Id);
        if (full is not null) return full.AdmissionEpoch == expected.AdmissionEpoch;
        return tombstones.TryGetValue(expected.Message.Id, out var acknowledged) && acknowledged.AdmissionEpoch == expected.AdmissionEpoch;
    }

    private MessageReceipt RecordReceipt(Guid messageId, SessionAddress recipient, Guid authenticatedBroker, MessageStatus outcome, string reason, out bool changed)
    {
        lock (gate)
        {
            EnsureOpen(); recipient.Validate();
            if (recipient.BrokerId != authenticatedBroker) Fail("recipient_mismatch");
            if (IsConflicted(messageId)) Fail(IdentityConflict);
            if (authenticatedBroker != state.BrokerId && !state.Peers.Any(p => p.BrokerId == authenticatedBroker)) Fail("unpaired_peer");
            if (authenticatedBroker == state.BrokerId &&
                (!Addressable(recipient) || !sessions[recipient].Capabilities.HasFlag(SessionCapabilities.Receive)))
                FailAvailability("recipient_unavailable", recipient, "caller_recipient");
            if (outcome is not (MessageStatus.Delivered or MessageStatus.Held or MessageStatus.Refused)) Fail("invalid_outcome");
            var messages = state.Messages.ToList();
            int index = messages.FindIndex(r => r.Message.Id == messageId);
            if (index < 0)
            {
                // Already acknowledged, so a tombstone: the same outcome again is idempotent, and its status is final.
                var acknowledged = Stored(messageId, null, out _);
                if (acknowledged is null || acknowledged.Message.Recipient != recipient) Fail("recipient_mismatch");
                if (acknowledged!.Status == outcome)
                {
                    changed = false;
                    return acknowledged;
                }
                Fail("receipt_final");
            }
            if (messages[index].Message.Recipient != recipient) Fail("recipient_mismatch");
            var previous = messages[index];
            var decidedAt = Now;
            if (previous.Message.ExpiresAt <= decidedAt - RecordGrace)
            {
                changed = false;
                Fail("recipient_mismatch");
            }
            if (previous.Status == MessageStatus.Held && previous.Message.ExpiresAt <= decidedAt)
            {
                // Use the same expiry, retention and sender-notice path as a receipt read.
                Commit(state with { Messages = Expire(messages) });
                Fail(Stored(messageId, null, out _) is null ? "recipient_mismatch" : "receipt_final");
            }
            if (previous.Status == outcome)
            {
                changed = false;
                return previous;
            }
            if (previous.Status is MessageStatus.Delivered or MessageStatus.Refused or MessageStatus.Expired) Fail("receipt_final");
            if (previous.Status == MessageStatus.Accepted && previous.Message.ExpiresAt <= decidedAt) Fail("message_expired");
            // A local Held past the deadline (on a Submitted or Uncertain record) would be rewritten to Expired by the next
            // read, after which the recipient's own Delivered fails receipt_final: refuse it as a late Accepted is refused
            // (X1, AgentBroker next campaign 2026-11-08). A late Delivered or Refused still settles the record, and a paired
            // broker's receipt keeps its own path; Held never extends a message's lifetime.
            if (outcome == MessageStatus.Held && authenticatedBroker == state.BrokerId && previous.Message.ExpiresAt <= decidedAt)
                Fail("message_expired");
            var next = previous with { Status = outcome, UpdatedAt = decidedAt, Reason = reason, Attempts = 1 };
            messages[index] = next;
            Commit(state with { Messages = messages });
            changed = true;
            // The acknowledgement was in retention when decided, even if its commit crossed the cutoff.
            return Tombstoned(next) ? Render(ToTombstone(next), "") : next;
        }
    }

    private bool Ready(SessionAddress address) => Live(address) &&
        (sessions[address].Activity == SessionActivity.Idle || sessions[address].Activity == SessionActivity.Unknown &&
            sessions[address].Capabilities.HasFlag(SessionCapabilities.NativeIdleGuard)) &&
        sessions[address].Capabilities.HasFlag(SessionCapabilities.WakeIdle | SessionCapabilities.Receive);
    private bool Live(SessionAddress address) => sessions.TryGetValue(address, out var s) && Live(s);
    private bool Live(BrokerSession s) => s.LeaseUntil > Now && s.Activity != SessionActivity.Disconnected;
    // A generic MCP mailbox whose presence lapsed stays addressable for MailboxRetention after its owner's
    // last call. Native sessions never are: their adapter re-observes a live vendor session, so a lapsed
    // native lease means that session is gone, and waking it must stay impossible.
    private bool Retained(BrokerSession s) => s.Adapter == "mcp" && s.Activity != SessionActivity.Disconnected &&
        s.LeaseUntil <= Now && mailboxActivity.TryGetValue(s.Address, out var seen) && seen + BrokerLimits.MailboxRetention > Now;
    private bool Addressable(SessionAddress address) => sessions.TryGetValue(address, out var s) && (Live(s) || Retained(s));
    private void TrimSessions()
    {
        // A lapsed native lease or an ended retention goes. A disconnected activity with a live lease
        // stays until that lease lapses, exactly as before mailboxes existed.
        foreach (var row in sessions.Values.Where(session => session.LeaseUntil <= Now && !Retained(session)).ToArray())
            Forget(row.Address, EndedSessionCause(row));
        while (sessions.Values.Count(Retained) > BrokerLimits.MaximumRetainedMailboxes && EvictRetained([]) is not null) { }
    }
    // The oldest retained mailbox with nothing outstanding goes first, then the oldest retained one; a
    // present session is never a candidate. Its persisted messages stay: re-registering the same clientId
    // and incarnation addresses them again.
    private SessionAddress? EvictRetained(IReadOnlyCollection<SessionAddress> keep)
    {
        var victim = sessions.Values.Where(s => Retained(s) && !keep.Contains(s.Address))
            .OrderBy(s => state.Messages.Any(r => r.Message.Recipient == s.Address && IsOutstanding(r.Status) && r.Message.ExpiresAt > Now))
            .ThenBy(s => mailboxActivity[s.Address]).FirstOrDefault();
        if (victim is null) return null;
        Forget(victim.Address, "mailbox_capacity_evicted");
        return victim.Address;
    }
    private void Forget(SessionAddress address, string cause)
    {
        bool removed = sessions.Remove(address);
        if (removed) RememberForgotten(address, cause);
        mailboxActivity.Remove(address);
        if (nativeProofs.TryGetValue(address.SessionId, out var proof) && proof.Address == address) nativeProofs.Remove(address.SessionId);
        // Disconnect, replacement, lease/retention trimming and capacity eviction all pass here. A no-op removal
        // does not wake anyone; real address loss wakes blocked tools without polling their retained message history.
        if (removed) SignalChange();
    }
    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void SignalChange() => Interlocked.Exchange(ref changeSignal, NewSignal()).TrySetResult();
    private List<MessageReceipt> Expire(List<MessageReceipt> messages)
    {
        var now = Now;
        return messages.Where(r => WithinRetention(r, now)).Select(r => ApplyDeadline(r, now)).ToList();
    }

    private static bool WithinRetention(MessageReceipt receipt, DateTimeOffset now) => receipt.Message.ExpiresAt > now - RecordGrace;

    private static MessageReceipt ApplyDeadline(MessageReceipt r, DateTimeOffset now) =>
        IsPending(r.Status) && r.Message.ExpiresAt <= now
            ? r with { Status = MessageStatus.Expired, Reason = "expired", UpdatedAt = now }
            : r.Status == MessageStatus.Submitted && r.Message.ExpiresAt <= now
                ? r with { Status = MessageStatus.Uncertain, Reason = "receipt_unconfirmed", UpdatedAt = now } : r;
    private static bool IsPending(MessageStatus status) => status is MessageStatus.Accepted or MessageStatus.Held;
    private static bool IsOutstanding(MessageStatus status) => IsPending(status) || status is MessageStatus.Submitting or MessageStatus.Submitted or MessageStatus.Uncertain;
    private void ValidateMessage(BrokerMessage m, bool fromPeer)
    {
        var now = Now;
        if (!ValidMessageShape(m) || now - m.CreatedAt > BrokerLimits.MaximumLifetime || m.ExpiresAt <= now)
            Fail("invalid_message");
        // A paired sender uses its own clock. Preserve its exact message for idempotent retries.
        var maximumLead = fromPeer ? MaximumPeerClockLead : TimeSpan.FromMinutes(1);
        if (m.CreatedAt - now > maximumLead)
            Fail(fromPeer ? PeerReceiptPolicy.SenderClockAhead : "invalid_message");
    }
    private void ValidateState()
    {
        if (state.Version != 1 || state.BrokerId == Guid.Empty || state.Peers is null || state.Messages is null ||
            state.Peers.Count > limits.MaximumPeers || state.Messages.Count > limits.MaximumMessages ||
            state.Peers.Any(p => p is null || !ValidPeer(p)) ||
            state.Messages.Any(r => r is null || !ValidReceipt(r) || r.Message.AmendsMessageId.HasValue) ||
            state.Peers.Select(p => p.BrokerId).Distinct().Count() != state.Peers.Count ||
            state.Messages.Select(p => p.Message.Id).Distinct().Count() != state.Messages.Count)
            throw new InvalidDataException("Broker state is incompatible or invalid. It was preserved for recovery.");
    }
    private bool ValidPeer(PeerTrust? peer) => peer is not null && peer.BrokerId != Guid.Empty && peer.BrokerId != state.BrokerId &&
        peer.Name is not null && peer.Name.Length <= 160 && !peer.Name.Any(char.IsControl) &&
        Uri.TryCreate(peer.Endpoint, UriKind.Absolute, out var endpoint) && endpoint.Scheme == "https" &&
        string.IsNullOrEmpty(endpoint.UserInfo) && endpoint.AbsolutePath == "/" && string.IsNullOrEmpty(endpoint.Query) &&
        string.IsNullOrEmpty(endpoint.Fragment) && peer.CertificateSha256 is not null && peer.CertificateSha256.Length == 64 &&
        peer.CertificateSha256.All(Uri.IsHexDigit);

    private bool ValidMessageShape(BrokerMessage? m)
    {
        if (m?.AmendsMessageId is Guid predecessor && (predecessor == Guid.Empty || predecessor == m.Id || m.ReplyTo.HasValue)) return false;
        if (m is null || m.Sender is null || m.Recipient is null || m.Id == Guid.Empty || m.ConversationId == Guid.Empty ||
            m.Sender == m.Recipient || string.IsNullOrWhiteSpace(m.Text) || m.Text.Contains('\0') ||
            Encoding.UTF8.GetByteCount(m.Text) > limits.MaximumTextBytes || m.ExpiresAt <= m.CreatedAt ||
            m.ExpiresAt - m.CreatedAt > BrokerLimits.MaximumLifetime || m.RemainingReplies < 0 || m.RemainingReplies > limits.MaximumReplies ||
            m.ReplyTo == Guid.Empty || m.ReplyTo == m.Id) return false;
        try { m.Sender.Validate(); m.Recipient.Validate(); return true; }
        catch (BrokerException) { return false; }
    }

    private bool ValidReceipt(MessageReceipt receipt)
    {
        if (!ValidMessageShape(receipt.Message) ||
            (receipt.Message.Sender.BrokerId != state.BrokerId && receipt.Message.Recipient.BrokerId != state.BrokerId) ||
            !Enum.IsDefined(receipt.Status) || receipt.Attempts is < 0 or > 1 ||
            receipt.Reason?.Length > 80 || receipt.Reason?.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') == true) return false;
        // Schema 1 never requeues a claimed message. Delivery is reconciled, never blindly retried.
        return receipt.Status switch
        {
            MessageStatus.Accepted => receipt.Attempts == 0,
            MessageStatus.Submitting or MessageStatus.Submitted or MessageStatus.Delivered or MessageStatus.Held or MessageStatus.Uncertain => receipt.Attempts == 1,
            _ => true,
        };
    }
    private byte[] ReadBounded(string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > maximumStateBytes)
            throw new InvalidDataException("Broker state exceeds its size limit.");
        using var data = new MemoryStream();
        byte[] buffer = new byte[8192];
        int count;
        while ((count = stream.Read(buffer)) != 0)
        {
            if (data.Length + count > maximumStateBytes) throw new InvalidDataException("Broker state exceeds its size limit.");
            data.Write(buffer, 0, count);
        }
        return data.ToArray();
    }
    // Timed by Commit (BrokerStore.CommitTimings.cs); each stage marker below only names where a slow commit is spending time.
    private void CommitCore(State next)
    {
        BeginCommitStage(NoticesStage);
        if (publicationCleanupPending) CompletePublication();
        PruneRollbackIds();
        (next, var owing, var dropped, var timers, var advisoryEvents) = WithSenderNotices(next);
        var previousIds = state.Messages.Select(r => r.Message.Id).ToHashSet();
        List<Tombstone> added;
        var temporary = path + ".next";
        try
        {
            BeginCommitStage(SnapshotWriteStage);
            bool writePublic = PreparePublicSnapshot(next, temporary);
            if (writePublic)
            {
                BeginCommitStage(SnapshotReplaceStage);
            }
            // The schema-1 scratch file is not published. A failed serialization or a denied scratch
            // file has admitted nothing. Save the complete private record and its evidence before replacing state.
            var proposed = next;
            bool staged = StagePublication(ref next);
            if (!ReferenceEquals(proposed, next)) writePublic = PreparePublicSnapshot(next, temporary);
            added = next.Messages.Where(Tombstoned).Select(ToTombstone).ToList();
            if (added.Count > 0)
            {
                BeginCommitStage(TombstonesStage);
                var publicTombstones = added.Where(t => t.AmendsMessageId is null && !t.InPrivateMailbox).ToList();
                if (publicTombstones.Count != 0) AppendTombstones(publicTombstones);
                next = next with { Messages = next.Messages.Where(r => !Tombstoned(r)).ToList() };
            }
            var inbox = PrepareInboxSequences(next.Messages);
            // Persist ordinary state first so recovery can finish the private half of a mixed change, including peer revocation.
            if (writePublic)
            {
                try { ReplaceFile(temporary, path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (!File.Exists(temporary) || !OriginalSnapshotStillPublished()) reopenRequired = true;
                    else if (staged) WithdrawUnpublished();
                    throw;
                }
            }
            bool wrotePrivate;
            try { wrotePrivate = WritePrivateMailbox(next.Messages, added); }
            catch when (writePublic) { reopenRequired = true; throw; }
            try { WriteAmendments(next.Messages, added); }
            // Commit in BrokerStore.CommitTimings.cs requires reopen when publicationOnDisk && !publicationCleanupPending.
            catch when (writePublic || wrotePrivate) { reopenRequired = true; throw; }
            ConfirmNewAmendments(next.Messages, previousIds);
            if (staged)
            {
                CommitStageProbe?.Invoke("admission-published");
                CompletePublication();
            }
            state = next;
            foreach (var receipt in next.Messages.Where(r => !r.CanActuate && !previousIds.Contains(r.Message.Id)))
                RecordMailboxAdmission(receipt);
            PruneWaitingMail();
            (inboxSequences, inboxHighWater) = inbox;
            if (owing is not null) owed = owing;
            if (timers is not null) advisoryEligible = timers;
            foreach (var id in advisoryEligible.Keys.Where(id => !owed.ContainsKey(id)).ToArray()) advisoryEligible.Remove(id);
            if (dropped is not null) noticeDrops = dropped;
            foreach (var id in owedRefusal.Keys.Where(id => !owed.ContainsKey(id)).ToArray()) owedRefusal.Remove(id);
            foreach (var tombstone in added) AddTombstone(tombstone);
            // The staged events describe only durable admissions and settlements. Append never throws.
            if (advisoryEvents is not null) foreach (var line in advisoryEvents) events.Append(line);
            // Continuations run asynchronously, so completing under gate never runs a waiter here.
            SignalChange();
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { /* Preserve the original write failure; next commit replaces the scratch file. */ }
            catch (UnauthorizedAccessException) { }
        }
        if (added.Count > 0 && journalEntries > 2L * ordinaryTombstoneCount + JournalCompactionSlack)
        {
            BeginCommitStage(CompactionStage);
            CompactTombstones();
        }
    }

    // Same-directory replacement, matching the repository's AtomicFile primary path. Unlike
    // Move(overwrite), this never asks Windows for a copy-and-delete fallback.
    private static void ReplaceFile(string temporary, string destination)
    {
        try
        {
            if (File.Exists(destination) && OperatingSystem.IsWindows())
                DesktopAICompanion.ModuleKit.AtomicFile.ReplaceExisting(temporary, destination, null!, CancellationToken.None);
            else if (File.Exists(destination)) File.Replace(temporary, destination, destinationBackupFileName: null, ignoreMetadataErrors: true);
            else File.Move(temporary, destination);
        }
        catch (System.ComponentModel.Win32Exception error)
        {
            // AtomicFile's native fallback reports Win32 errors. This is still a failed durable store write,
            // so callers must take the same fail-closed path as FileStream/File.Replace IO failures.
            throw new IOException("Broker durable snapshot replacement failed.", error);
        }
    }

    // N-broker-notices-01 (2026-10-28): two messages sent to a mailbox nobody read expired with attempts=0, and their
    // sender was never told. A local sender whose message ends Expired or Refused gets one terminal notice; since 1.10.0,
    // entering Uncertain also creates an independent historical advisory. Both use its original exact sender's queue:
    // a native session is woken with it, and a generic mailbox's wait_for_messages returns it. This runs in Commit, the
    // one write path, so each qualifying transition is covered, including interrupted submissions recovered at startup.
    // A notice is OWED to its sender's exact address while its source receipt is retained and no notice with its ID
    // exists, as a record or a tombstone. The durable receipts are the authority: RebuildOwed derives the owed set when
    // the store opens, and each commit adds what it ends, so neither a restart nor a deferral loses one. A notice is
    // admitted once its sender is addressable and able to receive, with room in its queue and in the store, and gets its
    // timestamps then, never when it became owed. After a restart, expirations commit before discovery re-registers
    // native sessions, so their notices are admitted by the next delivery pass (BeginDelivery). A notice is admitted only
    // while its source is retained (ExpiresAt + RecordGrace, as in Expire); one that cannot be admitted by then is
    // dropped: its sender stayed unavailable, or the store or its queue stayed full, that long. A notice always gets the maximum
    // lifetime, so it outlives its source and an acknowledged one is never recreated. The owed set changes only once the
    // commit's write has succeeded. A notice never begets a notice: its sender can never register.
    // A notice dropped that way is counted, by why the admission check refused it at that moment, in DroppedNotices,
    // which Status shows (N-agentbroker-notice-loss-signal-01); the third value is the new counts, or null when none.
    // It also returns the staged advisory timers and event lines. Both, like the owed
    // set, are published by CommitCore only after the snapshot write succeeds, so a failed commit starts, cancels and records
    // nothing.
    private (State Next, Dictionary<Guid, MessageReceipt>? Owed, NoticeDrops? Dropped, Dictionary<Guid, long>? Timers,
        List<JsonObject>? AdvisoryEvents) WithSenderNotices(State next)
    {
        var open = state.Messages.Where(r => r.Status is not (MessageStatus.Delivered or MessageStatus.Refused or MessageStatus.Expired))
            .ToDictionary(r => r.Message.Id, r => r.Status);
        Dictionary<Guid, MessageReceipt>? owing = null;
        Dictionary<Guid, long>? timers = null;
        long stamp = clock.GetTimestamp();
        foreach (var ended in next.Messages.Where(r => r.Status is (MessageStatus.Expired or MessageStatus.Refused or MessageStatus.Uncertain) &&
            open.TryGetValue(r.Message.Id, out var previous) && (r.Status != MessageStatus.Uncertain || previous != MessageStatus.Uncertain) &&
            r.Message.Sender.BrokerId == state.BrokerId && r.Message.Sender.SessionId != NoticeSessionId))
        {
            var id = SenderNoticeId(ended);
            // A native-cause advisory that first becomes owed here gets this commit's timestamp, staged with the owed set.
            if ((owing ??= new(owed)).TryAdd(id, Source(ended)) && InGrace(ended)) (timers ??= new(advisoryEligible))[id] = stamp;
        }
        if ((owing ?? owed).Count == 0) return (next, owing, null, timers, null);
        owing ??= new(owed);
        // Counts are taken once per pass, so senders that are still away cost one scan and never delay one that is back.
        // Room is what this commit will leave: records keeping their text against MaximumMessages, and every record (those
        // this commit turns into tombstones included) plus the existing tombstones against MaximumTombstones. Counting only
        // the old tombstones let a refusal's own tombstone plus its notice pass the bound and the store fail to reopen.
        // Expired tombstones are pruned lazily (Stored, Accept); without this a delivery pass counted them as room taken, and a
        // notice waited for some unrelated receipt read to prune them (Codex 01a18357, review of e0406c0).
        PruneTombstones();
        var ids = next.Messages.Select(r => r.Message.Id).ToHashSet();
        int withText = next.Messages.Count(r => !Tombstoned(r)), records = next.Messages.Count + tombstones.Count;
        var pending = PendingByRecipient(next.Messages);
        // Cancel an unadmitted advisory after its exact source lifetime resolves. An admitted advisory remains historical.
        var uncertainSources = next.Messages.Where(receipt => receipt.Status == MessageStatus.Uncertain)
            .ToDictionary(receipt => SenderNoticeId(receipt));
        List<MessageReceipt>? messages = null;
        NoticeDrops? dropped = null;
        List<JsonObject>? advisoryEvents = null;
        foreach (var (id, source) in owing.OrderBy(p => p.Value.UpdatedAt).ToArray())
        {
            if (ids.Contains(id) || tombstones.ContainsKey(id) || IsConflicted(source.Message.Id)) { owing.Remove(id); continue; }
            // A correction and its notice live in different files. The following commit (or RebuildOwed
            // after a restart) can publish the notice once the terminal correction has reached its file.
            if (source.Message.AmendsMessageId.HasValue && !owed.ContainsKey(id)) continue;
            var owner = source.Message.Sender;
            // A notice is sent only while its source is retained, so it never arrives after its evidence has gone.
            if (source.Message.ExpiresAt + RecordGrace <= Now)
            {
                owing.Remove(id);
                var d = dropped ?? noticeDrops;
                string reason = owedRefusal.TryGetValue(id, out var last) ? last
                    : Refusal(owner, withText, records, pending) ?? "sender_unavailable";
                dropped = reason switch
                {
                    "store_full" => d with { StoreFull = d.StoreFull + 1, LastUtc = Now },
                    "queue_full" => d with { QueueFull = d.QueueFull + 1, LastUtc = Now },
                    _ => d with { SenderUnavailable = d.SenderUnavailable + 1, LastUtc = Now },
                };
                continue;
            }
            if (source.Status == MessageStatus.Uncertain && !uncertainSources.ContainsKey(id))
            {
                owing.Remove(id);
                (advisoryEvents ??= []).Add(WithheldEvent(source, next.Messages));
                continue;
            }
            // B1: not yet due, a native-cause advisory stays owed with no refusal recorded (it is not refused, only early).
            if (InGrace(source) && !Due(timers ??= new(advisoryEligible), id, source, stamp)) continue;
            if (Refusal(owner, withText, records, pending) is { } refused) { owedRefusal[id] = refused; continue; }
            // Always the maximum lifetime, never the configurable default: a source lives at most that long plus RecordGrace,
            // so the notice's record or tombstone outlives every source it could be rebuilt from, and is never recreated.
            var now = Now;
            var notice = new BrokerMessage(id, id, null, new(state.BrokerId, NoticeSessionId, NoticeIncarnation), owner,
                FitText(NoticeText(source)), now, now + BrokerLimits.MaximumLifetime, 0);
            (messages ??= next.Messages.ToList()).Add(PendingNotice(notice, now, source));
            if (InGrace(source))
                (advisoryEvents ??= []).Add(AdmittedEvent(source, now));
            withText++; records++;
            pending[owner] = pending.GetValueOrDefault(owner) + 1;
            owing.Remove(id);
        }
        return (messages is null ? next : next with { Messages = messages }, owing, dropped, timers, advisoryEvents);
    }

    // B1 scope (DECISIONS 15 condition 1): an Uncertain source whose reason a native adapter gave. Restart, deadline, peer and
    // runtime causes keep their immediate advisory (DESIGN-REGISTER 1.10.0: restart-interrupted submissions stay included).
    // 1.10.14 (lane 1201-wakeadv): a Codex queue wake's Uncertain reasons join the same grace (WakeOnly).
    private static bool InGrace(MessageReceipt source) =>
        source.Status == MessageStatus.Uncertain && source.Reason is { } reason &&
        (reason.StartsWith("native_", StringComparison.Ordinal) || WakeOnly(reason));

    // An Uncertain reason from the Codex queue wake (CodexQueueAdapter: codex_wake_exit_nonzero, _timeout, _indeterminate,
    // _unconfirmed and the _already_attempted guard; Submitted codex_wake_queued is not Uncertain and keeps its five-minute
    // waiting advisory). The queue call carries only the fixed inbox reminder (CodexNoticeProcess.Notice), never the message,
    // so what is in doubt is the reminder alone. The adapter's own outstanding rule matches the same prefix.
    private static bool WakeOnly(string? reason) => reason is not null && reason.StartsWith("codex_wake_", StringComparison.Ordinal);

    // The one due decision, shared by WithSenderNotices and OwedReady (X1d N-D1): elapsed monotonic time since the advisory
    // became owed in this process. A timer found missing is seeded now and is not due in this call.
    private bool Due(Dictionary<Guid, long> timers, Guid id, MessageReceipt source, long stamp)
    {
        if (!timers.TryGetValue(id, out long since)) { timers[id] = stamp; return false; }
        return clock.GetElapsedTime(since, stamp) >= UncertainAdvisoryGrace;
    }

    private static JsonObject AdmittedEvent(MessageReceipt source, DateTimeOffset admittedAt)
    {
        var recipient = source.Message.Recipient;
        return new JsonObject
        {
            ["event"] = "advisory_admitted",
            ["messageId"] = source.Message.Id.ToString("D"),
            ["recipient"] = $"{recipient.BrokerId:D}/{recipient.SessionId}/{recipient.Incarnation:D}",
            ["uncertainAt"] = source.UpdatedAt.ToString("O"),
            ["admittedAt"] = admittedAt.ToString("O"),
            ["eventAt"] = admittedAt.ToString("O"),
        };
    }

    // The report-only record of an advisory cancelled because its source left Uncertain before admission (DECISIONS 15
    // condition 2): routing, statuses, reasons and times, never the text. The receipt itself keeps no history (schema 1).
    private JsonObject WithheldEvent(MessageReceipt source, List<MessageReceipt> current)
    {
        var settled = current.FirstOrDefault(r => r.Message.Id == source.Message.Id && r.Message.CreatedAt == source.Message.CreatedAt);
        var recipient = source.Message.Recipient;
        return new JsonObject
        {
            ["event"] = "advisory_withheld",
            ["messageId"] = source.Message.Id.ToString("D"),
            ["recipient"] = recipient.BrokerId.ToString("D") + "/" + recipient.SessionId + "/" + recipient.Incarnation.ToString("D"),
            ["uncertainAt"] = source.UpdatedAt.ToString("O"),
            ["uncertainReason"] = source.Reason,
            ["settled"] = settled?.Status.ToString(),
            ["settledAt"] = settled?.UpdatedAt.ToString("O"),
            ["settledReason"] = settled?.Reason,
            ["eventAt"] = Now.ToString("O"),
        };
    }

    // The worker's one way into the report-only events file (lane N round 2: discovery_pass, session_forgotten,
    // native_submission_stage). The caller
    // writes "event" first, then its payload, and leaves eventAt unset: it is stamped here, last, from the store clock in
    // WithheldEvent's format. The store takes ownership of the object (the sink may add eventsLost), so a caller never reuses
    // one it passed. Under the store gate, as the sink requires; it reads the clock and calls the sink, neither of which takes
    // the gate again. Never throws for a line: the sink catches and counts every failure, and refuses (counted the same way) a
    // line without a valid event name or over BrokerEventLog.MaximumLineBytes. After Dispose it writes nothing.
    public void AppendEvent(JsonObject line)
    {
        ArgumentNullException.ThrowIfNull(line);
        lock (gate)
        {
            if (disposed) return; // the owner lock is released (Dispose); this store no longer owns its directory
            line["eventAt"] = Now.ToString("O");
            events.Append(line);
        }
    }

    // Every retained Expired or Uncertain record, or Refused tombstone, a local session sent whose notice exists in neither
    // form. On the first start after an upgrade this also backfills uncertainty advisories from retained old receipts.
    private Dictionary<Guid, MessageReceipt> RebuildOwed()
    {
        var ids = state.Messages.Select(r => r.Message.Id).ToHashSet();
        var result = new Dictionary<Guid, MessageReceipt>();
        foreach (var source in state.Messages.Where(r => r.Status is MessageStatus.Expired or MessageStatus.Refused or MessageStatus.Uncertain)
            .Concat(tombstones.Values.Where(t => t.Status == MessageStatus.Refused).Select(t => Render(t, ""))))
        {
            if (source.Message.Sender.BrokerId != state.BrokerId || source.Message.Sender.SessionId == NoticeSessionId) continue;
            var id = SenderNoticeId(source);
            if (!ids.Contains(id) && !tombstones.ContainsKey(id)) result.TryAdd(id, Source(source));
        }
        return result;
    }

    // An owed notice needs its source's routing, status, reason, attempts and times, never its text.
    private static MessageReceipt PendingMessage(BrokerMessage message, DateTimeOffset now, SenderPrincipal principal, bool protectedConversation = false,
        LocalSenderAssessment localAssessment = default) =>
        new(message, MessageStatus.Accepted, now, SenderAdmission.MailboxReason(principal, protectedConversation))
        { Principal = principal, LocalAssessment = localAssessment, ProtectedConversation = protectedConversation,
            InPrivateMailbox = protectedConversation || !SenderAdmission.CanActuate(principal) };

    private static MessageReceipt PendingNotice(BrokerMessage message, DateTimeOffset now, MessageReceipt source)
    {
        var principal = source.Status == MessageStatus.Refused && source.Reason == SenderAdmission.UnverifiedRefusal &&
            SenderAdmission.CanActuate(source.Principal) ? SenderPrincipal.Unverified : source.Principal;
        return PendingMessage(message, now, principal, source.InPrivateMailbox) with { InPrivateMailbox = source.InPrivateMailbox };
    }

    private void RecordMailboxAdmission(MessageReceipt receipt)
    {
        string? reason = receipt.IncompletePublication ? receipt.Reason : SenderAdmission.MailboxReason(receipt.Principal, receipt.ProtectedConversation);
        if (reason is null) return;
        var line = new JsonObject { ["event"] = "sender_mailbox_only", ["messageId"] = receipt.Message.Id.ToString("D"), ["reason"] = reason };
        if (reason == SenderAdmission.UnverifiedReason && receipt.Message.Sender.BrokerId == state.BrokerId)
        {
            line["refusalCategory"] = receipt.LocalAssessment.Refusal switch
            {
                LocalSenderRefusal.CallerUnresolved => "caller_unresolved",
                LocalSenderRefusal.DirectUnverified => "direct_unverified",
                LocalSenderRefusal.BridgeUnverified => "bridge_unverified",
                LocalSenderRefusal.PublisherUnverified => "publisher_unverified",
                _ => "unobserved",
            };
            line["publisherCache"] = receipt.LocalAssessment.Cache switch
            {
                SenderPublisherCache.Hit => "hit",
                SenderPublisherCache.Miss => "miss",
                _ => "not_consulted",
            };
        }
        AppendEvent(line);
    }

    private static MessageReceipt Source(MessageReceipt ended) => ended with { Message = ended.Message with { Text = "" } };

    private Dictionary<SessionAddress, int> PendingByRecipient(List<MessageReceipt> current) => current.Where(r => IsOutstanding(r.Status))
        .GroupBy(r => r.Message.Recipient).ToDictionary(g => g.Key, g => g.Count());

    // The exact sender address must be addressable and able to receive, and the notice must fit every bound an ordinary
    // message must: the store's text and tombstone bounds and the recipient's pending limit.
    private bool Admissible(SessionAddress owner, int withText, int records, Dictionary<SessionAddress, int> pending) =>
        Refusal(owner, withText, records, pending) is null;

    // Why a notice cannot be admitted now, or null when it can; the sender's own state is checked first.
    private string? Refusal(SessionAddress owner, int withText, int records, Dictionary<SessionAddress, int> pending) =>
        !sessions.TryGetValue(owner, out var session) || !Addressable(owner) || !session.Capabilities.HasFlag(SessionCapabilities.Receive)
            ? "sender_unavailable"
            : withText + AlternativeTextCount >= limits.MaximumMessages || (long)records + AlternativeRecordCount >= limits.MaximumTombstones ? "store_full"
            : pending.GetValueOrDefault(owner) + AlternativePending(owner) >= limits.MaximumPendingPerSession ? "queue_full"
            : null;

    // Whether a delivery pass should commit: to admit an owed notice whose sender has come back or found room, or to drop
    // and count one whose source's retention has ended. Without the second, a notice owed from a Refused tombstone on a
    // broker with nothing else to write waited for some unrelated commit before it was counted (Codex 01a1855c, review of
    // bc21fd5). Each such commit removes what it drops, so it writes once per drop, never once per pass.
    private bool OwedReady(List<MessageReceipt> current)
    {
        PruneTombstones();
        int withText = current.Count(r => !Tombstoned(r)), records = current.Count + tombstones.Count;
        var pending = PendingByRecipient(current);
        // B1: the same due decision as WithSenderNotices, so a pass inside the grace writes nothing for that advisory (its
        // timer, if missing, is seeded here: process-local state, never written).
        long stamp = clock.GetTimestamp();
        return owed.Any(pair => pair.Value.Message.ExpiresAt + RecordGrace <= Now ||
            (!InGrace(pair.Value) || Due(advisoryEligible, pair.Key, pair.Value, stamp)) && Admissible(pair.Value.Message.Sender, withText, records, pending));
    }

    // A notice is held to the text bound every message is, or the snapshot would not load again. At the default 16 KiB a
    // notice is never trimmed; a smaller configured bound keeps its start, which names the message.
    private string FitText(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) <= limits.MaximumTextBytes) return text;
        int length = text.Length;
        while (length > 1 && Encoding.UTF8.GetByteCount(text.AsSpan(0, length)) > limits.MaximumTextBytes) length--;
        if (length > 1 && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length];
    }

    // One notice per message, whichever commit sees it end: the ID is derived from the message's own. It is version 8 with a
    // fixed 32-bit marker, and Accept refuses exactly that subspace (IsNoticeId), so no submitted message can take a
    // notice's ID. The marker, not version 8 alone, is reserved: the channel bridge derives its own version-8 reply IDs
    // (McpChannelBridge, "agentbroker-channel-reply"), and one carries the marker only with odds of 1 in 2^32.
    private static readonly byte[] NoticeMarker = [0x41, 0x42, 0x4E, 0x31];
    public static Guid NoticeId(Guid messageId)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("agentbroker-notice-v1:" + messageId.ToString("D")))[..16];
        NoticeMarker.CopyTo(bytes, 0);
        bytes[7] = (byte)(bytes[7] & 0x0F | 0x80); // version 8 (custom), in Guid's little-endian field layout
        bytes[8] = (byte)(bytes[8] & 0x3F | 0x80); // RFC 4122 variant
        return new Guid(bytes);
    }

    // A separate durable event ID preserves the legacy terminal-notice ID and distinguishes reused source UUIDs.
    // Hash immutable routing/lifetime metadata only. Process-local admission stamps and source text never enter it.
    private static Guid SenderNoticeId(MessageReceipt source)
    {
        if (source.Status != MessageStatus.Uncertain) return NoticeId(source.Message.Id);
        var message = source.Message;
        string identity = JsonSerializer.Serialize(new
        {
            message.Id, message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,
            CreatedAt = message.CreatedAt.UtcTicks, ExpiresAt = message.ExpiresAt.UtcTicks, message.RemainingReplies
        });
        if (message.AmendsMessageId is Guid earlier) identity += earlier.ToString("D");
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("agentbroker-uncertainty-notice-v1:" + identity))[..16];
        NoticeMarker.CopyTo(bytes, 0);
        bytes[7] = (byte)(bytes[7] & 0x0F | 0x80);
        bytes[8] = (byte)(bytes[8] & 0x3F | 0x80);
        return new Guid(bytes);
    }

    public static bool IsNoticeId(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        return id.Version == 8 && bytes[..4].SequenceEqual(NoticeMarker);
    }

    private string NoticeText(MessageReceipt ended)
    {
        var m = ended.Message;
        // A wake-only uncertainty states what the receipt guarantees and nothing about the recipient's activity: the reminder
        // was not confirmed, the reminder carries no message, and pending mail stays retrievable until its deadline
        // (NeedsRecipientReceipt). It does not say the message is still pending: the source may settle or expire first.
        if (ended.Status == MessageStatus.Uncertain && WakeOnly(ended.Reason))
            return $"AgentBroker delivery advisory: At {ended.UpdatedAt:u}, AgentBroker could not confirm that Codex queued the wake " +
                $"notice for message {m.Id} (conversation {m.ConversationId}) to {m.Recipient.BrokerId}/{m.Recipient.SessionId}/" +
                $"{m.Recipient.Incarnation} ({ended.Reason}). The wake carries only an inbox reminder. The recipient can retrieve " +
                "pending mail directly before its deadline. Check get_message_receipt for the current status. Do not resend automatically.";
        if (ended.Status == MessageStatus.Uncertain)
            return $"AgentBroker delivery advisory: your message {m.Id} (conversation {m.ConversationId}) to exact address " +
                $"{m.Recipient.BrokerId}/{m.Recipient.SessionId}/{m.Recipient.Incarnation} became Uncertain at {ended.UpdatedAt:u} " +
                $"({ended.Reason ?? "unknown"}). It may have reached the recipient. This is a historical event; its receipt may " +
                "have changed since. Use get_message_receipt with this message ID to inspect the current status and includeText " +
                "to recover retained content. Do not resend automatically: check with the recipient before choosing any new send. " +
                "Delivered means receipt, not work completion.";
        string to = sessions.TryGetValue(m.Recipient, out var recipient) && !string.IsNullOrWhiteSpace(recipient.Label)
            ? $"\"{recipient.Label}\" ({m.Recipient.SessionId})" : m.Recipient.SessionId;
        var lifetime = m.ExpiresAt - m.CreatedAt;
        string span = lifetime.TotalMinutes < 120 ? $"{Math.Round(lifetime.TotalMinutes)}-minute" : $"{Math.Round(lifetime.TotalHours)}-hour";
        // A peer can also report a predecessor mismatch. Its refusal retains the submitted attempt.
        string? correctionAdvice = m.AmendsMessageId.HasValue && ended.Attempts == 0
            ? ended.Reason switch
            {
                "amendment_predecessor_unavailable" or "amendment_predecessor_not_delivered" =>
                    "The earlier message can no longer be corrected. Send a new ordinary message if you still need to share this information.",
                "amendment_predecessor_mismatch" =>
                    "Check the earlier message ID, sender, recipient and conversation before sending a correction.",
                "amendment_predecessor_missing_at_peer" =>
                    "Check that the recipient has the earlier message before sending another correction.",
                _ => null,
            } : null;
        // Expired means no Delivered receipt, not unseen: a generic recipient can read a message it never acknowledges.
        string outcome = ended.Status == MessageStatus.Expired && IsMailboxOnlyOutbound(ended) && ended.Attempts == 0
            ? $"expired at {m.ExpiresAt:u} before the paired broker admitted it for delivery."
            : ended.Status == MessageStatus.Expired
            ? $"reached its {span} delivery deadline at {m.ExpiresAt:u} without a Delivered receipt ({ended.Attempts} delivery attempts). " +
              "The broker cannot tell whether the recipient read it. A native claude: or codex: session is woken only while idle, and a " +
              "generic mcp: mailbox is read only while its owner polls; check with the recipient before sending it again."
            : ended.Reason is "recipient_receipt" or SenderAdmission.UnverifiedRefusal ? "was refused by its recipient."
            : ended.Reason == "recipient_replaced"
                ? "was refused before delivery because native discovery observed a new incarnation of that exact session. " +
                  (NativeReplacement(m.Recipient) is { } replacement
                      ? $"Current discovered address: {replacement.BrokerId}/{replacement.SessionId}/{replacement.Incarnation}. " : "") +
                  "Refresh list_sessions and choose its complete address before an explicit resend with a fresh messageId."
            : ended.Reason == "peer_expired"
                ? $"expired at the recipient's paired broker: it reached its {span} delivery deadline there without a Delivered " +
                  "receipt (peer_expired). The broker cannot tell whether the recipient read it."
            : ended.Reason?.StartsWith("peer_", StringComparison.Ordinal) == true
                ? $"ended at the recipient's paired broker without a Delivered receipt ({ended.Reason})."
            : correctionAdvice is not null
                ? $"was refused by this broker before delivery ({ended.Reason}). {correctionAdvice}"
            // A definite refusal a paired broker reported (its admission answer or a reconciled receipt) is that broker's, not
            // this one's (X2, AgentBroker next campaign 2026-11-08; reasons passed through since 1003063b).
            : m.Recipient.BrokerId != state.BrokerId
                ? $"was refused by the recipient's paired broker {m.Recipient.BrokerId} before delivery ({ended.Reason ?? "refused"})."
                : $"was refused by this broker before delivery ({ended.Reason ?? "refused"}).";
        return $"AgentBroker delivery notice: your message {m.Id} (conversation {m.ConversationId}) to {to}, sent {m.CreatedAt:u}, {outcome}";
    }

    // Which records keep a tombstone instead of their text. Delivered and Refused are final. Held is not: it can still
    // become Delivered, Refused or Expired, a paired sender keeps polling it, and the recipient that held it may read it
    // again, so it keeps its text and counts toward MaximumMessages. Expired was never acknowledged and its recipient
    // can still read it until the record goes, as before. A message FROM a paired broker keeps its text until its
    // record goes too: the sender's broker reconciles by fetching /federation/receipts/{id} and comparing the whole
    // message with its own copy (BrokerRuntime.ReconcilePeersAsync, unchanged since 1.0.4), so a receipt without the
    // text, or a "not found", would leave that sender at Submitted and then Uncertain for good.
    private bool Tombstoned(MessageReceipt receipt) => receipt.Status is MessageStatus.Delivered or MessageStatus.Refused &&
        receipt.Message.Sender.BrokerId == state.BrokerId;

    private static Tombstone ToTombstone(MessageReceipt receipt) => new(receipt.Message.Id, receipt.Message.ConversationId,
        receipt.Message.ReplyTo, receipt.Message.Sender, receipt.Message.Recipient, HashText(receipt.Message.Text),
        receipt.Message.CreatedAt, receipt.Message.ExpiresAt, receipt.Message.RemainingReplies,
        receipt.Status, receipt.UpdatedAt, receipt.Reason, receipt.Attempts)
        { AmendsMessageId = receipt.Message.AmendsMessageId, AdmissionEpoch = receipt.AdmissionEpoch, Principal = receipt.Principal,
            AmendmentOrigin = receipt.AmendmentOrigin,
            ProtectedConversation = receipt.ProtectedConversation || receipt.IncompletePublication,
            InPrivateMailbox = receipt.InPrivateMailbox };

    private static MessageReceipt Render(Tombstone tombstone, string text) => new(new(tombstone.Id, tombstone.ConversationId,
        tombstone.ReplyTo, tombstone.Sender, tombstone.Recipient, text, tombstone.CreatedAt, tombstone.ExpiresAt,
        tombstone.RemainingReplies) { AmendsMessageId = tombstone.AmendsMessageId }, tombstone.Status, tombstone.UpdatedAt, tombstone.Reason, tombstone.Attempts)
        { AdmissionEpoch = tombstone.AdmissionEpoch, Principal = tombstone.Principal, AmendmentOrigin = tombstone.AmendmentOrigin, ProtectedConversation = tombstone.ProtectedConversation,
            InPrivateMailbox = tombstone.InPrivateMailbox };

    private static string HashText(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // The stored record for an ID as a receipt: the full record, or a tombstone. A tombstone is rendered with
    // candidateText when that text hashes to its SHA-256, so a retry carrying the original text recovers the original
    // receipt exactly, and with an empty Text otherwise. sameText says whether candidateText is the stored text.
    // A completed-only query supplies its decision time so full records and tombstones have the same retention cutoff.
    // Ignoring an unretained record here leaves a lookup of an unknown or incomplete ID free of snapshot writes.
    private MessageReceipt? Stored(Guid messageId, string? candidateText, out bool sameText, DateTimeOffset? retainedAt = null)
    {
        var full = state.Messages.Find(receipt => receipt.Message.Id == messageId);
        if (full is not null)
        {
            sameText = full.Message.Text == candidateText;
            return retainedAt is { } at && !WithinRetention(full, at) ? null : full;
        }
        PruneTombstones(retainedAt);
        if (!tombstones.TryGetValue(messageId, out var tombstone)) { sameText = false; return null; }
        sameText = candidateText is not null && HashText(candidateText) == tombstone.TextSha256;
        return Render(tombstone, sameText ? candidateText! : "");
    }

    private void AddTombstone(Tombstone tombstone)
    {
        if (tombstones.Remove(tombstone.Id, out var previous)) Unindex(previous);
        tombstone = Shared(tombstone);
        tombstones.Add(tombstone.Id, tombstone);
        if (tombstone.AmendsMessageId is null && !tombstone.InPrivateMailbox) ordinaryTombstoneCount++;
        foreach (var participant in new[] { tombstone.Sender, tombstone.Recipient })
        {
            if (!tombstonesByParticipant.TryGetValue(participant, out var ids)) tombstonesByParticipant[participant] = ids = new();
            ids.Add(tombstone.Id);
        }
        tombstoneExpiry.Enqueue(tombstone.Id, tombstone.ExpiresAt);
    }

    // N-broker-e-01 (lane broker-next): each tombstone kept its own copies of its two addresses and its reason, as the
    // journal parser or the receipt made them. Equal values now share one instance per participant (dropped with the
    // participant's last tombstone) and per reason; records compare by value, so nothing else changes. In memory only:
    // the journal format is unchanged. The text hash stays a string: it is unique per message, so only a different
    // in-memory type could shrink it, and that would touch the journal path (measured in DESIGN-REGISTER).
    private Tombstone Shared(Tombstone tombstone)
    {
        SessionAddress SharedAddress(SessionAddress address)
        {
            if (sharedParticipants.TryGetValue(address, out var shared)) return shared;
            sharedParticipants.Add(address, address);
            return address;
        }
        string? reason = tombstone.Reason;
        if (reason is not null)
        {
            if (sharedReasons.TryGetValue(reason, out var known)) reason = known;
            else if (sharedReasons.Count < 64) sharedReasons.Add(reason, reason);
        }
        return tombstone with { Sender = SharedAddress(tombstone.Sender), Recipient = SharedAddress(tombstone.Recipient), Reason = reason };
    }

    private void Unindex(Tombstone tombstone)
    {
        if (tombstone.AmendsMessageId is null && !tombstone.InPrivateMailbox) ordinaryTombstoneCount--;
        if (tombstone.AmendsMessageId.HasValue) amendmentHistoryDirty = true;
        foreach (var participant in new[] { tombstone.Sender, tombstone.Recipient })
            if (tombstonesByParticipant.TryGetValue(participant, out var ids) && ids.Remove(tombstone.Id) && ids.Count == 0)
            {
                tombstonesByParticipant.Remove(participant);
                sharedParticipants.Remove(participant);
            }
    }

    // Retention ends RecordGrace after expiry, exactly when a full record's does (Expire). Pruning is memory only, so a
    // read never rewrites the journal; the dead lines leave at the next compaction.
    private void PruneTombstones(DateTimeOffset? at = null)
    {
        var retainedAfter = (at ?? Now) - RecordGrace;
        while (tombstoneExpiry.TryPeek(out var id, out var expires) && expires <= retainedAfter)
        {
            tombstoneExpiry.Dequeue();
            // A queue entry can outlive its tombstone: a duplicate line replaced it at load.
            if (tombstones.TryGetValue(id, out var tombstone) && tombstone.ExpiresAt == expires)
            { tombstones.Remove(id); Unindex(tombstone); }
        }
    }

    private void LoadTombstones()
    {
        if (!File.Exists(tombstonePath)) return;
        using var stream = new FileStream(tombstonePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        if (stream.Length > maximumJournalBytes) throw new InvalidDataException("Broker tombstones exceed their size limit. They were preserved for recovery.");
        var full = state.Messages.Select(receipt => receipt.Message.Id).ToHashSet();
        byte[] buffer = new byte[65536], line = new byte[MaximumJournalLineBytes];
        int used = 0, count;
        long offset = 0, complete = 0, entries = 0;
        bool header = false;
        while ((count = stream.Read(buffer)) != 0)
        {
            for (int index = 0; index < count; index++)
            {
                offset++;
                if (buffer[index] != (byte)'\n')
                {
                    if (used == line.Length) throw MalformedTombstones();
                    line[used++] = buffer[index];
                    continue;
                }
                var record = line.AsSpan(0, used);
                used = 0; complete = offset;
                if (!header)
                {
                    var journal = ParseJournal<TombstoneJournal>(record);
                    if (journal.Version != 1) throw new InvalidDataException("Broker tombstones are incompatible. They were preserved for recovery.");
                    // Another identity's tombstones cannot describe this broker's messages: the next append replaces them.
                    if (journal.BrokerId != state.BrokerId) return;
                    header = true;
                    continue;
                }
                var tombstone = ParseJournal<Tombstone>(record);
                if (!ValidTombstone(tombstone) || tombstone.AmendsMessageId.HasValue) throw MalformedTombstones();
                entries++;
                // The snapshot wins over a tombstone for the same ID: that is a crash between the append and the
                // snapshot write, or a rollback worker that admitted the ID again. Either way the full record is current.
                if (!full.Contains(tombstone.Id)) AddTombstone(tombstone with { Principal =
                    evidence.Lookup(Render(tombstone, "").Message, tombstone.TextSha256) });
            }
        }
        // Bytes after the last newline are an interrupted append (or header). They are ignored here and the next
        // append truncates them; nothing before them is affected.
        if (!header) return;
        journalLength = complete;
        journalEntries = entries;
        PruneTombstones();
        if (tombstones.Count > limits.MaximumTombstones) throw new InvalidDataException("Broker tombstones are incompatible or invalid. They were preserved for recovery.");
    }

    private static T ParseJournal<T>(ReadOnlySpan<byte> record)
    {
        try { return JsonSerializer.Deserialize<T>(record, JournalJson) ?? throw MalformedTombstones(); }
        catch (JsonException error) { throw new InvalidDataException("Broker tombstones are malformed. They were preserved for recovery.", error); }
    }

    private static InvalidDataException MalformedTombstones() =>
        new("Broker tombstones are malformed. They were preserved for recovery.");

    private bool ValidTombstone(Tombstone tombstone)
    {
        if (tombstone.AmendsMessageId is Guid predecessor && (predecessor == Guid.Empty || predecessor == tombstone.Id || tombstone.ReplyTo.HasValue)) return false;
        if (tombstone.Sender is null || tombstone.Recipient is null || tombstone.TextSha256 is null ||
            tombstone.Id == Guid.Empty || tombstone.ConversationId == Guid.Empty || tombstone.Sender == tombstone.Recipient ||
            tombstone.Sender.BrokerId != state.BrokerId || tombstone.TextSha256.Length != 64 || !tombstone.TextSha256.All(Uri.IsHexDigit) ||
            tombstone.ExpiresAt <= tombstone.CreatedAt || tombstone.ExpiresAt - tombstone.CreatedAt > BrokerLimits.MaximumLifetime ||
            tombstone.RemainingReplies < 0 || tombstone.RemainingReplies > limits.MaximumReplies ||
            tombstone.ReplyTo == Guid.Empty || tombstone.ReplyTo == tombstone.Id ||
            tombstone.Status is not (MessageStatus.Delivered or MessageStatus.Refused) || tombstone.Attempts is < 0 or > 1 ||
            tombstone.Status == MessageStatus.Delivered && tombstone.Attempts != 1 ||
            tombstone.Reason?.Length > 80 || tombstone.Reason?.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') == true) return false;
        try { tombstone.Sender.Validate(); tombstone.Recipient.Validate(); return true; }
        catch (BrokerException) { return false; }
    }

    // One flushed append per commit. It starts at the end of the last complete line, so a torn tail left by an
    // interrupted append is cut off first; a failed append changes nothing the next one does not overwrite.
    private void AppendTombstones(IReadOnlyList<Tombstone> added)
    {
        using var lines = new MemoryStream();
        if (journalLength == 0) WriteJournalLine(lines, new TombstoneJournal(1, state.BrokerId));
        foreach (var tombstone in added) WriteJournalLine(lines, tombstone);
        using (var stream = new FileStream(tombstonePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.SetLength(journalLength);
            stream.Position = journalLength;
            lines.Position = 0;
            lines.CopyTo(stream);
            stream.Flush(true);
        }
        if (journalLength == 0) journalEntries = 0;
        journalLength += lines.Length;
        journalEntries += added.Count;
    }

    private static void WriteJournalLine<T>(Stream stream, T value)
    {
        JsonSerializer.Serialize(stream, value, JournalJson);
        stream.WriteByte((byte)'\n');
    }

    // Rewrites the journal with only the live tombstones, through the same replacement as the snapshot. It runs after
    // a successful commit, so a failure here must not look like a failed commit: the old journal is still complete
    // and correct, only longer, and the next commit tries again.
    private void CompactTombstones()
    {
        PruneTombstones();
        var temporary = tombstonePath + ".next";
        try
        {
            long length;
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough))
            {
                WriteJournalLine(stream, new TombstoneJournal(1, state.BrokerId));
                foreach (var tombstone in tombstones.Values.Where(t => t.AmendsMessageId is null && !t.InPrivateMailbox)) WriteJournalLine(stream, tombstone);
                stream.Flush(true);
                length = stream.Length;
            }
            ReplaceFile(temporary, tombstonePath);
            journalLength = length;
            journalEntries = ordinaryTombstoneCount;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
    private void EnsureOpen()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (reopenRequired) throw new IOException("Reopen the broker store to recover an interrupted publication.");
    }
    [DoesNotReturn]
    private static void Fail(string code) => throw new BrokerException(code, "Broker request refused: " + code + ".");
    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            if (publicationCleanupPending) CompletePublication();
            disposed = true; sessions.Clear(); mailboxActivity.Clear(); ownership.Dispose();
            changeSignal.TrySetResult(); // A waiter wakes and meets the disposed store instead of its deadline.
        }
    }
}
