// Linked into the thin module. This protocol contains no host or ASP.NET dependencies.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBroker.Protocol;

public sealed record PeerView(Guid BrokerId, string Name, string Endpoint, string CertificateSha256);
public sealed record PairingView(Guid RequestId, PeerView Peer, string VerificationCode,
    DateTimeOffset ExpiresAt, bool Outbound, bool LocalApproved = false, bool RemoteApproved = false);
// Engine: a native adapter's report-only engine binding for the row (lane broker-163), omitted while there is none.
public sealed record SessionView(string SessionId, Guid Incarnation, string Label, string Adapter,
    string Activity, bool CanReceive, bool CanWake, bool IsPrivate, bool IsMuted,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EngineBindingView? Engine = null);
// Report only (N-agentbroker-code-owner-provenance-01): bound, and the reason code. Nothing is refused on it.
public sealed record EngineBindingView(bool Bound, string Reason);
public enum McpClientFamily { Other = 0, Claude = 1, Codex = 2 }
public sealed record McpClientActivityView(McpClientFamily Family, DateTimeOffset? LastInitializeUtc = null,
    DateTimeOffset? LastSuccessfulRequestUtc = null, DateTimeOffset? LastToolsListUtc = null,
    DateTimeOffset? LastSuccessfulToolUtc = null);
// A generic inbox whose successful register_agent call itself carried a verified Claude or Codex
// client identity. Registrations without one are never attributed, and a label never is.
public sealed record McpInboxAttributionView(string SessionId, Guid Incarnation, McpClientFamily Family);
// Optional trailing members are omitted while null, so a snapshot without them still reads in an older module.
public sealed record McpStatusView(bool EndpointReady, DateTimeOffset? LastSuccessfulRequestUtc,
    DateTimeOffset? LastToolsListUtc, McpClientActivityView[] Clients,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] McpInboxAttributionView[]? Inboxes = null);
// Fixed codes only, never an address, interface name, network name or rule text. Category is the
// Windows network category of the interface that carries the advertised LAN address; Rule is this
// worker's own firewall rule as read without elevation; LastInboundUtc is the last HTTPS request that
// reached the LAN listener from another private address since this worker started.
public sealed record LanProfileView(string Category, string Rule, int RuleProfiles, DateTimeOffset? CheckedUtc,
    DateTimeOffset? LastInboundUtc);
// Delivery notices the store dropped since the worker started, by why they could not be admitted (counts only).
public sealed record NoticeDropView(int SenderUnavailable, int StoreFull, int QueueFull, DateTimeOffset? LastUtc);
// Local clock comparison from an authenticated paired HTTPS response, never a federation or expiry field.
public sealed record PeerClockView(Guid BrokerId, string State, double? OffsetSeconds, double? UncertaintySeconds,
    double? RoundTripSeconds, DateTimeOffset? CheckedUtc, double? AgeSeconds, bool Warning);
public sealed record ApprovalPromptView(string State, int? VisiblePromptCount, DateTimeOffset? ObservedAtUtc);
// Lane 1211-revoke: what this broker learned about a pairing from the other side. Kind "revoked_by_peer": that broker's
// authenticated revoke notice removed the pairing here. Kind "refused_by_peer": that broker refuses this broker's current
// pairing; the pairing stays until it is revoked here. Local control pipe only.
// Lane 1211-revoke (design r3): only the separate pairings operation returns these (ControlResponse.Pairings), so no status
// or action answer changes shape and every strict reader of the snapshot is untouched whatever notices exist.
// CertificateSha256 is the pinned identity of the trust the notice is about, and Token (a refusal only; empty for a revoke)
// the pairing it was observed under: the pane marks a Paired row only when broker ID, certificate AND token match, and a
// Discovered row only by broker ID and certificate.
public sealed record PairingNoticeView(Guid BrokerId, string Name, string CertificateSha256, string Kind, DateTimeOffset AtUtc,
    Guid Token = default)
{
    // RevokedByPeer: that broker's authenticated revoke notice removed the pairing here. RefusedByPeer: that broker refused
    // this broker's current pairing on an authenticated directory read; shown only, the pairing stays until revoked here.
    public const string RevokedByPeer = "revoked_by_peer", RefusedByPeer = "refused_by_peer";
}
// One saved trust's pairing token (BrokerStore.PairingToken, its process-local generation, so it changes when the worker
// restarts) with the trust exactly as the status lists it (design r4, J's finding 1 on r3). The pane gives a Paired row a
// token only when the row shows that same record, so a row rendered from a status read before a re-pairing or an endpoint
// change never carries the token of a trust it does not show. The row keeps it and peer-revoke-notify sends it back, so the
// worker revokes only the exact pairing the owner armed.
// r5e (Codex L's review of 449c64c2): PairingId, the pairing's agreed pair id (the RequestId of the offer both brokers saved it
// under), absent when none is provable (paired before 2.1.0, or the pairing file unreadable). The token never names a request:
// it is a generation stamp that changes at every pairing and at every worker restart. Only this operation carries either.
public sealed record PairingTokenView(PeerView Peer, Guid Token,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid PairingId = default);
// BrokerId is the answering worker's, so the pane discards an answer from another broker identity, as with waiting mail.
public sealed record PairingsView(Guid BrokerId, PairingTokenView[] Pairings, PairingNoticeView[] Notices);
// Lane 1211-revoke: a peer-revoke-notify answer is PeerRevokedPrefix plus one of these, what the other broker answered after
// the local revoke committed. Only Notified (its exact 204) confirms the removal there. Stale: the armed pairing (broker,
// certificate and token) is no longer the saved one, and nothing was changed.
public static class PeerRevokeNotice
{
    public const string PeerRevokedPrefix = "peer_revoked_";
    public const string Stale = "peer_revoke_stale";
    // 204 / 404 / 403 / 409 pairing_changed or pairing_mismatch.
    public const string Notified = "notified", NotSupported = "not_supported", Refused = "refused", Mismatch = "mismatch";
    // No pair id here (paired before 2.1.0): nothing was sent.
    public const string Legacy = "legacy";
    // Connected, then no complete answer in time; it may have committed. No socket connected. The TLS handshake failed.
    public const string NoAnswer = "no_answer", Unreachable = "unreachable", TlsFailed = "tls_failed";
    // Anything else: another status, another 2xx, an unrecognised 409.
    public const string Failed = "failed";
}
// Lane 1211-revoke r5b (design H2): the pair-approve answer's Code. Success answers: Paired only when this call's own exchange
// received the other broker's same-request positive answer and this call then saved that request here; PairedLocal for every
// other completion saved here under this request (nothing proves the other PC saved it); ApprovedWaiting while this exact
// offer is still pending here with this PC's approval. A worker before 2.1.0 answers "ok". Failure answers (Success false)
// keep their concrete class; NoAnswer means no response, which proves nothing about the other side.
public static class PairApproveOutcome
{
    public const string Paired = "paired", PairedLocal = "paired_local", ApprovedWaiting = "approved_waiting";
    public const string Refused = "approval_refused", IdentityChanged = "pairing_identity_changed", TlsFailed = "approval_tls_failed",
        Cancelled = "approval_cancelled", OfferExpired = "offer_expired", NoAnswer = "approval_no_answer";
    // r5d (Codex L's review of c66f783f): OfferEnded, the offer is no longer pending here for a cause this broker did not observe
    // as expiry (cancelled, replaced, revoked, or no longer remembered). SaveFailed, both approvals reached this broker but its
    // own save failed; PeerSaveFailed, the other broker reported the same about its own save. Both can be retried.
    public const string OfferEnded = "offer_ended", SaveFailed = "approval_save_failed", PeerSaveFailed = "approval_peer_save_failed";
    // r5e (Codex L's review of 449c64c2): LocalStateUnknown, this broker's own state could not even be read after the approvals
    // (an interrupted save that needs a reopen), so whether the pairing was saved here is not known; PeerStateUnknown, the other
    // broker said the same about its own state. WitnessExhausted (the store's own code), this broker's pairing record cannot
    // issue another pairing, so nothing was saved here; PeerWitnessExhausted, the other broker refused for that reason. A retry
    // or a new invitation cannot change either.
    public const string LocalStateUnknown = "approval_local_state_unknown", PeerStateUnknown = "approval_peer_state_unknown",
        WitnessExhausted = "pairing_witness_exhausted", PeerWitnessExhausted = "approval_peer_witness_exhausted";
}
// File attachments (lane F, 1.10.5): the master switch, the paired brokers that may send files, what the quarantine holds
// (counts only), and the README the pane reveals. Local control pipe only; never sent to a peer.
// Lane attach-pairing (the owner's decision of 2026-12-04): pairing grants file permission and the per-broker allow list is
// gone, but the shape is unchanged in both directions, because both readers disallow unmapped members. A module that
// predates the lane reads this worker's view: AllowedBrokers is every paired broker while Enabled (none while off), which
// is what pairing grants, PolicyUnreadable is false and PolicyUnsaved is absent. This module reads an older worker's view
// without error; it never shows the list on a Paired row, but when the view differs from that (another set of brokers, an
// unreadable list or an unsaved change) the File attachments row says the running broker is older and keeps its own list
// until it restarts. Such a worker can only refuse more than pairing grants, never admit more.
public sealed record AttachmentsView(bool Enabled, Guid[] AllowedBrokers, int InboxFiles, long InboxBytes, string? ReadmePath,
    bool PolicyUnreadable,
    // Round 2 (F-6): the quarantine could not hold a received file (its folder is not a plain local NTFS folder).
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? QuarantineUnavailable = null,
    // Round 2b: an older worker's allow-list change in force but not yet saved. Never set since lane attach-pairing.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PolicyUnsaved = null);
// Lane 1109-q (AgentBroker 1.10.9): queued Codex wake for the pane. Rows are the discovered codex: chats (host "vscode" or
// "desktop", the index of the Codex home their lock is in: 0 the default home, 1 the configured additional one). Grants were
// "owner" (with the expiry) or "automatic" in 1.10.9; since lane 1129-wake they are the owner's stops, "stopped", or a stop whose
// save failed, "revocation_not_saved" (the record is unchanged). The three flags are the actionable causes the pane names;
// Elevation is lane V's worker_elevated or worker_elevation_unknown. Local control pipe only; absent while the switch is off
// and nothing is stopped or flagged, so that snapshot is exactly the one before 1.10.9.
public sealed record CodexWakeRowView(Guid ThreadId, string Host, int HomeIndex, bool Eligible);
// GrantId (R5): a stable reference to the saved grant (its thread and canonical home as saved), so a grant whose home is no
// longer configured (HomeIndex -1) can still be named by its id (CodexWakeControl.StopRetry, CodexWakeControl.Allow).
public sealed record CodexWakeGrantView(Guid ThreadId, int HomeIndex, string Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ExpiresAt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] Guid GrantId = default);
public sealed record CodexWakeView(bool Enabled, int Homes, CodexWakeRowView[] Rows, CodexWakeGrantView[] Grants,
    bool BridgeUnmatched, bool EngineUnmatched, bool GrantsUnavailable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Elevation = null,
    // A15: lane V could not verify the worker's own program file, so automatic enrolment is off until the worker restarts.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool WorkerImageUnverified = false,
    // Lane 1129-wake (Codex code review, finding 1): true from a worker whose Grants are the owner's stops and whose stop and allow
    // are durable (1.10.10 and later). Absent from a 1.10.9 worker, so a newer pane offers it no stop or allow controls. Like
    // CodexWake itself in 1.10.9, a module that predates this member cannot read a view that carries it (Disallow).
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Stops = false);
public sealed record BrokerSnapshot(Guid BrokerId, string Name, string LoopbackEndpoint, string? LanEndpoint,
    PeerView[] Discovered, PeerView[] Paired, PairingView[] PairingOffers, SessionView[] Sessions,
    IReadOnlyDictionary<string, string> AdapterErrors, string? CertificateSha256 = null, McpStatusView? Mcp = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LanProfileView? Lan = null,
    // Absent while nothing was dropped, so that snapshot is exactly the one before this field existed.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NoticeDropView? DroppedNotices = null,
    // Per-adapter notes and the reserved peer-discovery note, absent while there are none.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? AdapterNotes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PeerClockView[]? PeerClocks = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ApprovalPromptView? ApprovalPrompts = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AttachmentsView? Attachments = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CodexWakeView? CodexWake = null);
// HomeIndex (lane 1109-q): the stop operation names the chat by Id (its thread) and its Codex home by index. Lane 1129-wake:
// the operations are CodexWakeControl's; codex-wake-allow names one stop by its own id and takes no HomeIndex.
// Lane 1129-wake (Codex's second code review): Stop and its retry have names a 1.10.9 worker does not know, so it answers
// unknown_control_operation instead of "ok" for a stop it would not record, and a 1.10.10 worker confirms each change with its
// own code, so a pane reads success only from that code, never from "ok" or from the shape of the view.
public static class CodexWakeControl
{
    public const string Stop = "codex-wake-stop";
    public const string StopRetry = "codex-wake-stop-retry";
    public const string Allow = "codex-wake-allow";
    public const string Stopped = "codex_wake_stopped";
    public const string Allowed = "codex_wake_allowed";
}
public sealed record ControlRequest(string Operation, Guid Id = default, PeerView? Peer = null,
    string? SessionId = null, bool Value = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ApprovalPromptCount = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ApprovalObservedAtUtc = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? HomeIndex = null);
public sealed record LocalConnection(string McpEndpoint, string? BearerToken);
public sealed record PeerDiagnosticView(Guid BrokerId, string Endpoint, string CertificateSha256,
    bool Success, string Code, int? ReturnedSessionCount, string AuthenticationStatus, DateTimeOffset? CheckedAtUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PeerClockView? Clock = null);
public sealed record ControlResponse(bool Success, string Code, BrokerSnapshot? Snapshot = null,
    LocalConnection? Connection = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PeerDiagnosticView[]? PeerDiagnostics = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WaitingMailView? WaitingMail = null,
    // Lane 1211-revoke: set only by the pairings operation, which no older client sends.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PairingsView? Pairings = null);
// Only the separate waiting-mail operation returns these members. Legacy status/session JSON stays unchanged.
public sealed record WaitingMailView(Guid BrokerId, DateTimeOffset ObservedAtUtc, int NoticeAfterSeconds,
    WaitingMailSessionView[] Sessions);
public sealed record WaitingMailSessionView(string SessionId, Guid Incarnation, int PendingCount, int QueuedCount,
    int BlockedCount, int BusyCount, int UnobservedBlockedCount, DateTimeOffset? OldestBusyObservedAtUtc,
    long? OldestBusyObservedAgeMilliseconds);

public static class ControlProtocol
{
    public const int MaximumFrameBytes = 512 * 1024;
    // Between an adapter's notes in BrokerSnapshot.AdapterNotes, one per line. A note's status text never holds a control
    // character (AdapterDiscoveryDiagnostic.ToStatusText), so a module splits on it without ambiguity, and the snapshot keeps
    // its shape: an older module, which strips control characters, still reads one string.
    public const char NoteSeparator = '\n';
    // A known key in AdapterNotes keeps peer-discovery diagnostics readable by older status clients.
    public const string PeerDiscoveryNoteKey = "peer-discovery";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
      MaxDepth = 16 };
    public static string PipeName(string dataDirectory) => "desktop-ai-companion.agentbroker." +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory)).ToUpperInvariant())))[..24];
    public static bool IsPairingOperation(string? operation) => operation is "pair-request" or "pair-approve";
    // Lane 1211-revoke (design r3): peer-revoke keeps exactly its old behaviour and 3 s budget (local revoke by broker ID,
    // "ok"). peer-revoke-notify names the armed pairing (Id: its token; Peer: the selected broker and certificate), revokes it
    // locally only if it is still the saved one, then tells the other broker within an independent 5 s deadline, so it has
    // its own budget. It uses only existing request members, so a worker without it parses it and answers
    // unknown_control_operation having done nothing, the only answer the pane falls back on. pairings is a read.
    public const string PeerRevokeOperation = "peer-revoke";
    public const string PeerRevokeNotifyOperation = "peer-revoke-notify";
    public const string PairingsOperation = "pairings";
    // Requesting pairing performs two ten-second HTTPS exchanges. The worker must finish
    // and report a classified result before its caller's outer deadline expires.
    public static TimeSpan ClientTimeout(string? operation) => TimeSpan.FromSeconds(IsPairingOperation(operation) ? 30 :
        operation == "peer-diagnostics" ? 8 : operation == PeerRevokeNotifyOperation ? 15 : 3);
    public static TimeSpan ServerTimeout(string? operation) => TimeSpan.FromSeconds(IsPairingOperation(operation) ? 25 :
        operation == "peer-diagnostics" ? 7 : operation == PeerRevokeNotifyOperation ? 12 : 20);
    public static string FailureCode(string? operation, Exception error)
    {
        if (!IsPairingOperation(operation)) return "control_request_failed";
        if (error is OperationCanceledException) return "pairing_network_timeout";
        if (error is UnauthorizedAccessException) return "pairing_identity_refused";
        if (error is HttpRequestException http)
        {
            if (http.HttpRequestError == HttpRequestError.SecureConnectionError || http.InnerException is AuthenticationException)
                return "pairing_tls_failed";
            if (http.StatusCode == HttpStatusCode.Forbidden) return "pairing_peer_refused";
            if (http.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict) return "pairing_offer_invalid";
            if (http.StatusCode is not null) return "pairing_http_failed";
            if (http.InnerException is SocketException socket && socket.SocketErrorCode == SocketError.ConnectionRefused)
                return "pairing_connection_refused";
            return "pairing_connection_failed";
        }
        if (error is InvalidDataException or JsonException or ArgumentException) return "pairing_offer_invalid";
        return "pairing_transport_failed";
    }
}
