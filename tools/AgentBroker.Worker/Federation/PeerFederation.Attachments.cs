using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using AgentBroker.Core;
using AgentBroker.Worker.Attachments;

namespace AgentBroker.Worker.Federation;

// File attachments between paired brokers (lane F, 1.10.5; design: marathon-1105 ITEM-DESIGNS "Lane F" as amended by the
// lead's decisions D-1..D-9 and the round-2 request 003-F-round2.md). Pull, not push: a message carries an envelope naming
// each file's size and SHA-256, and the RECIPIENT broker fetches every file from the sender broker over the same pinned
// mutual-TLS channel, verifies it in memory, and publishes it into quarantine with a Mark of the Web before the message is
// admitted. A message is never admitted with partial, unverified or missing content.
public sealed partial class PeerFederation
{
    private readonly AttachmentStore? attachmentStore;

    // Null: no attachment store was wired (a test or embedding), so ordinary text is admitted exactly as before and every
    // envelope is refused by policy.
    public AttachmentStore? Attachments
    {
        get => attachmentStore;
        init => attachmentStore = value;
    }

    // D-1: the message route waits this long for a pull, well inside the sender's 10 s forward, then answers a deferral and
    // lets the pull run on; the sender's next forward admits from the verified files.
    internal static readonly TimeSpan AttachmentInlineWait = TimeSpan.FromSeconds(5);
    // D-3: a sender pair's later messages wait behind a deferred one (BrokerStore.BeginDelivery), so deferral is bounded.
    internal static readonly TimeSpan AttachmentDeferralBound = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan AttachmentFileTimeout = TimeSpan.FromSeconds(30);
    // F-8: a finished pull's state waits this long for the sender's next forward (normally 5 s away), then goes.
    internal static readonly TimeSpan CompletedPullGrace = TimeSpan.FromMinutes(2);
    internal enum PullOutcome { Verified, Mismatch, Unavailable, Transient, Revoked, QuarantineUnavailable }
    internal sealed class PullState(Guid peer, string textSha256, CancellationTokenSource cancel)
    {
        private int disposalScheduled;
        internal Guid Peer { get; } = peer;
        internal string TextSha256 { get; } = textSha256;
        internal Task<PullOutcome> Task { get; set; } = System.Threading.Tasks.Task.FromResult(PullOutcome.Transient);
        internal long? CompletedAt { get; set; }

        internal void RequestCancellation()
        {
            // Another forward may have finished the same pull after Abandon released attachmentGate.
            // This is safe only after the pull is done. DisposeWhenDone keeps an active source alive and cancellable.
            try { cancel.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        internal void DisposeWhenDone(Action released)
        {
            if (Interlocked.Exchange(ref disposalScheduled, 1) != 0) return;
            Task.ContinueWith(_ =>
            {
                cancel.Dispose();
                released();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
    private readonly object attachmentGate = new();
    private readonly Dictionary<(Guid Peer, Guid Message), PullState> pulls = new();
    // A retired pull can still be finishing publication after it leaves the retry table.
    private readonly HashSet<PullState> pullLifetimes = [];
    private bool attachmentsStopping;
    // F-7/F-21: when the first ACTUAL pull for a message started, on the monotonic clock; capacity waits start nothing.
    private readonly Dictionary<(Guid Peer, Guid Message), long> firstPull = new();
    private readonly Dictionary<Guid, int> serving = new();
    private readonly CancellationTokenSource attachmentStop = new();
    // Test evidence only: body bytes this broker has read from paired brokers' attachment responses, and pull starts.
    internal long AttachmentBodyBytesRead;
    internal int AttachmentPullsStarted;
    internal int AttachmentPullStateCount { get { lock (attachmentGate) return pulls.Count; } }
    internal int AttachmentDeferralCount { get { lock (attachmentGate) return firstPull.Count; } }
    // F-8 evidence: linked cancellation sources created for pulls and not yet disposed.
    internal int AttachmentLinkedSourcesLive;
    // Test seam (round 2b), null in production: runs inside the admission gate after the F-1 recheck and before the pairing
    // check and store.Accept, so a check can put a sweep, a revoke or a new pairing exactly there.
    internal Action? BeforeAdmission { get; set; }
    // Test seam (lane attach-pairing R5), null in production: runs inside the admission gate right after the in-gate completed
    // decision (AcceptIfCompleted), with its answer, so a check can change the receipt's state between that decision and
    // anything after it (ATTACHMENT_KNOWN_ANSWER_ONE_DECISION).
    internal Action<MessageReceipt?>? AfterCompletedDecision { get; set; }
    // Test seam (lane attach-pairing), null in production: runs once right before the attachment gate looks the caller's
    // pairing up, after the route authenticated the forward, so a check can revoke the pairing in that window
    // (ATTACHMENT_UNPAIRED_AT_GATE_REFUSED).
    internal Action? BeforeAttachmentGate { get; set; }
    // Test seam (lane attach-pairing R3), null in production: runs once on the serving side after the staged file is open and
    // before the serve-start recheck, so a check can change the pairing or the outbound receipt in that window.
    internal Action? BeforeServe { get; set; }
    // Test seam (lane attach-pairing R4), null in production: runs inside the serve-start decision, under the store lock that
    // decides it (BrokerStore.DecideForAuthorizedPeer), so a check can try to change the pairing from another thread while the
    // decision is being made (ATTACHMENT_SERVE_DECISION_ONE_STORE_OPERATION).
    internal Action? AtServeDecision { get; set; }
    // Test seam (lane attach-pairing R4), null in production: runs once right before ordinary text goes to the store, after
    // the route's post-body recheck, so a check can change the pairing in that window
    // (ATTACHMENT_PLAIN_ADMITTED_UNDER_AUTHENTICATED_PAIRING).
    internal Action? BeforeOrdinaryAdmission { get; set; }
    // Test seam (round 6, DECISIONS 119), null in production: runs once right before GetOrStartPull, after RequireOneText, so a
    // check can hold one forward there while a forward of the same message ID with another text passes RequireOneText too
    // (S-019, item 17). Nothing else can pause a forward in that window.
    internal Action? BeforePullLookup { get; set; }
    // Test seam (T-11), null in production: wraps the handler of the client that fetches files, so a check can count body
    // bytes independently of this class's own counter.
    internal Func<HttpMessageHandler, HttpMessageHandler>? AttachmentHandler { get; set; }

    private void MapAttachmentEndpoints(WebApplication application) =>
        application.MapGet("/federation/attachments/{id:guid}/{index:int}", (HttpContext c, Guid id, int index) => Handle(c, async () =>
        {
            var authenticated = RequirePeerAuthorization(c);
            Guid caller = authenticated.BrokerId;
            var attachments = Attachments;
            var receipt = store.FindReceiptWithText(id);
            // Only this broker's own outstanding message, only to the broker it is addressed to, only while attachments are on.
            if (attachments is not { Enabled: true } || !Servable(receipt, caller) ||
                AttachmentEnvelope.TryParse(receipt!.Message.Text, out var envelope) != AttachmentParse.Valid ||
                index < 0 || index >= envelope!.Attachments.Count) return Results.NotFound();
            if (!TryEnterServing(caller, attachments.Limits.MaximumServesPerPeer)) return Results.StatusCode(429);
            try
            {
                var entry = envelope.Attachments[index];
                switch (attachments.OpenOutgoing(id, receipt.Message.Text, entry, out var handle))
                {
                    // F-16: a staged file that exists but cannot be opened now is a transient condition, never "unavailable".
                    case OutgoingState.Busy: return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    case OutgoingState.Missing: return Results.NotFound();
                }
                using (handle)
                {
                    BeforeServe?.Invoke();
                    // Recheck after the open, as the message route does after its body read: a revocation in between serves nothing.
                    // Lane attach-pairing R3 (cross-family review finding 3): at serve start, the same pairing generation that
                    // authenticated this request and the outbound receipt's current eligibility, together. Streaming an
                    // already authorized response keeps its own checkpoint (ATTACHMENT_SERVE_START_RECHECKED). R4 (Codex D's review
                    // of R3, finding 3): both in ONE store operation, so no pairing change or receipt change lands between them;
                    // the store lock is released before the first byte is sent (ATTACHMENT_SERVE_DECISION_ONE_STORE_OPERATION).
                    if (RequirePeer(c) != caller) throw new UnauthorizedAccessException();
                    switch (store.DecideForAuthorizedPeer(authenticated.Authorization, id, ServeDecision(caller)))
                    {
                        case null: throw new UnauthorizedAccessException("Peer is not currently authorized.");
                        case false: return Results.NotFound();
                    }
                    c.Response.StatusCode = StatusCodes.Status200OK;
                    c.Response.ContentType = "application/octet-stream";
                    c.Response.ContentLength = entry.Bytes;
                    await using var file = new FileStream(handle!, FileAccess.Read, 81920, false);
                    await file.CopyToAsync(c.Response.Body, c.RequestAborted);
                    return Results.Empty;
                }
            }
            finally { ExitServing(caller); }
        }));

    // The outbound receipt may be served to its recipient's broker: this broker's own message, addressed to that broker,
    // still Accepted or Submitting, unexpired, and allowed by the mailbox-only rules.
    private bool Servable(MessageReceipt? receipt, Guid caller) =>
        receipt is not null && receipt.Message.Sender.BrokerId == store.BrokerId && receipt.Message.Recipient.BrokerId == caller &&
        store.MayServePeerAttachment(receipt, AttachmentCodes.FetchPending) &&
        receipt.Status is MessageStatus.Accepted or MessageStatus.Submitting && receipt.Message.ExpiresAt > Now;

    // R4 (finding 3): the serve-start eligibility, evaluated by the store under the lock that also checks the generation.
    private Func<MessageReceipt?, bool> ServeDecision(Guid caller) => receipt =>
    {
        AtServeDecision?.Invoke();
        return Servable(receipt, caller);
    };

    private bool TryEnterServing(Guid caller, int maximum)
    {
        lock (attachmentGate)
        {
            int count = serving.GetValueOrDefault(caller);
            if (count >= maximum) return false;
            serving[caller] = count + 1;
            return true;
        }
    }

    private void ExitServing(Guid caller)
    {
        lock (attachmentGate)
        {
            int count = serving.GetValueOrDefault(caller) - 1;
            if (count <= 0) serving.Remove(caller); else serving[caller] = count;
        }
    }

    // The /federation/messages admission, after the body read and the paired-identity recheck. Ordinary text goes straight
    // to the store; an envelope is admitted only once every file is verified in quarantine AND still there.
    private async Task<IResult> AcceptMessageAsync(HttpContext c, AuthenticatedPeer authenticated, BrokerMessage message,
        SenderPrincipal principal = SenderPrincipal.PairedBroker)
    {
        Guid caller = authenticated.BrokerId;
        // R0: a retry of an admitted message never pulls again; the store's idempotent path answers it. Lane attach-pairing R3
        // (cross-family review finding 2): only a completed admission. A record whose publication is incomplete goes on to the
        // attachment prerequisites below, and the store may promote it only under the admission gate
        // (ATTACHMENT_INCOMPLETE_PUBLICATION_RECHECKED). R4 (Codex D's review of R3, finding 1): the completion state, the
        // sender and the text are decided with the store's answer in one store operation (BrokerStore.AcceptIfCompleted).
        if (store.AcceptIfCompleted(message, caller, principal) is { } completed) return Results.Json(completed, Json);
        var parse = AttachmentEnvelope.TryParse(message.Text, out var envelope);
        var attachments = Attachments;
        string textSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(message.Text)));
        var key = (caller, message.Id);
        // F-15 and round 2b (M2, M3): one message ID, one text. While a pull for this ID runs, or a received folder holds files
        // for it, any other text under the ID from the same broker, another envelope or plain text, is refused.
        if (attachments is not null) RequireOneText(key, textSha256, attachments);
        if (parse == AttachmentParse.NotEnvelope) return AcceptOrdinary(authenticated, message, principal);
        BeforeAttachmentGate?.Invoke();
        // Lane attach-pairing R3 (finding 1): the trust record of the pairing that authenticated this request, not whatever
        // pairing holds the broker ID now; null once that pairing was revoked or replaced (ATTACHMENT_REPAIRED_AFTER_AUTHENTICATION).
        var peer = AuthenticatedPairing(authenticated);
        // R3, before anything else. Lane attach-pairing (the owner's decision of 2026-12-04): pairing itself grants file
        // permission, so a paired broker may send files whenever attachments are on in this running broker. Off here, or a
        // broker no longer paired, learns only that.
        if (attachments is not { Enabled: true } || peer is null)
            throw new BrokerException(AttachmentCodes.RefusedByPolicy, "This broker does not accept attachments from that broker.");
        if (parse == AttachmentParse.Invalid)
            throw new BrokerException(AttachmentCodes.EnvelopeInvalid, "The attachment envelope is invalid.");
        // F-19: what the store will check anyway, before a single byte is pulled; the same codes the store would answer. Round 2b:
        // only before the FIRST pull for this message. Once one ran, the final store.Accept decides, so a lease flicker during
        // the deferral's re-forwards cannot refuse a message whose recipient is back by the time its files are ready.
        if (!PullStarted(key)) RequireAdmissible(caller, message);
        BeforePullLookup?.Invoke();
        var state = GetOrStartPull(peer!, authenticated.Authorization, message, envelope!, textSha256, attachments);
        if (state is null) return Defer(key, message, caller, principal);
        try { await state.Task.WaitAsync(AttachmentInlineWait, TimeProvider.System, c.RequestAborted); }
        catch (TimeoutException) { return Defer(key, message, caller, principal); }
        switch (state.Task.Result)
        {
            case PullOutcome.Verified:
                // F-1: a finished pull is a claim about files on disk; check them again now. A sweep (or a hand) may have
                // removed them since, and a message must never be admitted with files missing. The next forward pulls afresh.
                // Round 2b: the recheck, the pairing check and the admission run under the store's admission gate, which the
                // sweep takes for each received folder too, so nothing can delete the files between the recheck and the
                // admission; and a pairing revoked during the pull refuses the message here.
                MessageReceipt? admitted = null;
                bool present, otherText, unpaired = false;
                lock (attachments.AdmissionGate)
                {
                    present = envelope!.Attachments.All(entry => attachments.HasVerified(caller, message.Id, entry));
                    BeforeAdmission?.Invoke();
                    // Round 6 (S-018, item 10): another forward of this message may have admitted it while this one waited for
                    // the gate. The R0 test again: a known message goes to the store's idempotent path whatever the pairing
                    // says (its receipt while paired, unpaired_peer after a revoke), and the admitted folder stays
                    // (ATTACHMENT_PAIRING_RACE_KEEPS_ADMITTED). R3 (finding 2): known means a completed admission only. R4
                    // (finding 1): decided and answered in one store operation, as R0 is. R5 (Codex D's review of R4): a known
                    // message's answer is that one decision; no second store call follows it, so a disposition recorded after
                    // the decision is not answered instead (ATTACHMENT_KNOWN_ANSWER_ONE_DECISION).
                    try { admitted = store.AcceptIfCompleted(message, caller, principal); }
                    catch (BrokerException)
                    {
                        Abandon(key, attachments);
                        throw;
                    }
                    AfterCompletedDecision?.Invoke(admitted);
                    bool known = admitted is not null;
                    // Round 7 (S-019 residue, DECISIONS 127): the admitted text is the envelope the folder's manifest records. A
                    // text that passed RequireOneText before the first text's pull or manifest existed, and got here after that
                    // pull's state was dropped or cleaned up, meets the first text's manifest now and is refused.
                    otherText = !known && attachments.ReceivedEnvelopeSha256(caller, message.Id) is { } recorded && recorded != textSha256;
                    if (!known && present && !otherText)
                    {
                        // R3 (finding 1): anything but a completed admission is admitted under the pairing generation that
                        // authenticated this request, which the store checks under its own lock at the commit. A revoke or a
                        // new pairing since refuses it; a location-only refresh does not (ATTACHMENT_REFRESH_KEEPS_PAIRING).
                        try { admitted = store.Accept(message, authenticated.Authorization, principal); }
                        catch (BrokerException error) when (error.Code == BrokerStore.PeerAuthorizationChanged) { unpaired = true; }
                        catch (BrokerException)
                        {
                            Abandon(key, attachments);
                            throw;
                        }
                    }
                }
                if (admitted is not null)
                {
                    Finish(key, state, attachments);
                    return Results.Json(admitted, Json);
                }
                if (unpaired)
                {
                    Abandon(key, attachments);
                    throw new BrokerException(AttachmentCodes.RefusedByPolicy, "This broker no longer accepts attachments from that broker.");
                }
                Drop(key, state, attachments);
                // Round 7: the folder and its files belong to the first text, so nothing is deleted; this forward's state goes.
                if (otherText)
                    throw new BrokerException(AttachmentCodes.EnvelopeInvalid, "A different text was sent under a message ID whose attachments are held.");
                return Defer(key, message, caller, principal);
            case PullOutcome.Mismatch:
                Abandon(key, attachments);
                throw new BrokerException(AttachmentCodes.Mismatch, "An attachment did not match its declared size or SHA-256.");
            case PullOutcome.Unavailable:
                Abandon(key, attachments);
                throw new BrokerException(AttachmentCodes.Unavailable, "The sender has no such attachment.");
            case PullOutcome.Revoked:
                // F-22 and round 2b: the pairing ended during the pull; nothing was published after that and nothing was
                // admitted, so the sender ends Refused by policy.
                Abandon(key, attachments);
                throw new BrokerException(AttachmentCodes.RefusedByPolicy, "This broker no longer accepts attachments from that broker.");
            case PullOutcome.QuarantineUnavailable:
                // F-6: the quarantine cannot hold files at all; a definite answer, shown on this broker's status too.
                Abandon(key, attachments);
                attachments.MarkQuarantineUnavailable();
                throw new BrokerException(AttachmentCodes.QuarantineUnavailable, "This broker cannot store received attachments.");
            default:
                // Transient: the next forward starts a fresh pull (verified files are kept), within the deferral bound.
                Drop(key, state, attachments);
                return Defer(key, message, caller, principal);
        }
    }

    // Lane attach-pairing R3 (cross-family review finding 1): the current trust record only while it is still the pairing that
    // authenticated the request. The store's generation rotates on a new pairing (a later PairedAt or another certificate) and
    // is removed on a revoke, and a location-only refresh keeps it, so the refreshed record is returned. R4 (finding 4): read
    // in one store operation.
    private PeerTrust? AuthenticatedPairing(AuthenticatedPeer authenticated) => store.AuthorizedPeer(authenticated.Authorization);

    // Lane attach-pairing R4 (Codex D's review of R3, finding 2): fresh ordinary text, from the messages, mailbox-only and
    // amendment routes alike, is committed under the pairing generation that authenticated the request, which the store
    // checks under its own lock at the commit. A revoke or a new pairing since the route's post-body recheck refuses it with
    // the same 403 that recheck gives (ATTACHMENT_PLAIN_ADMITTED_UNDER_AUTHENTICATED_PAIRING). The replay of an identical
    // completed receipt is not this path: R0 (AcceptIfCompleted) answers it first.
    private IResult AcceptOrdinary(AuthenticatedPeer authenticated, BrokerMessage message, SenderPrincipal principal)
    {
        BeforeOrdinaryAdmission?.Invoke();
        try { return Results.Json(store.Accept(message, authenticated.Authorization, principal), Json); }
        catch (BrokerException error) when (error.Code == BrokerStore.PeerAuthorizationChanged)
        { throw new UnauthorizedAccessException("The pairing that authenticated this request has ended."); }
    }

    // F-15 / round 2b: the text this broker already holds for a message ID (a running pull's, or the received folder's manifest).
    private void RequireOneText((Guid Peer, Guid Message) key, string textSha256, AttachmentStore attachments)
    {
        string? held;
        lock (attachmentGate) held = pulls.TryGetValue(key, out var state) ? state.TextSha256 : null;
        held ??= attachments.ReceivedEnvelopeSha256(key.Peer, key.Message);
        if (held is not null && held != textSha256)
            throw new BrokerException(AttachmentCodes.EnvelopeInvalid, "A different text was sent under a message ID whose attachments are pending.");
    }

    private bool PullStarted((Guid Peer, Guid Message) key)
    {
        lock (attachmentGate) return pulls.ContainsKey(key) || firstPull.ContainsKey(key);
    }

    // F-19: the store's own admission checks that a pull would otherwise precede.
    private void RequireAdmissible(Guid caller, BrokerMessage message)
    {
        if (message.Sender.BrokerId != caller) throw new BrokerException("sender_mismatch", "The sender must belong to the authenticated broker.");
        if (message.Recipient.BrokerId != store.BrokerId) throw new BrokerException("transit_refused", "Only direct federation is accepted.");
        if (message.ExpiresAt <= Now) throw new BrokerException("invalid_message", "The message has expired.");
        if (!store.IsAddressable(message.Recipient)) throw new BrokerException("recipient_unavailable", "The recipient is not available.");
        if (store.Directory().SingleOrDefault(row => row.Address == message.Recipient) is { } row)
        {
            if (row.IsPrivate) throw new BrokerException("private_session", "The recipient is private.");
            if (!row.Capabilities.HasFlag(SessionCapabilities.Receive)) throw new BrokerException("recipient_cannot_receive", "The recipient cannot receive.");
        }
    }

    // A deferral; or once the bound has passed since this message's first ACTUAL pull, the final refusal (D-3, F-21). Round 6
    // (S-017, item 5): unless another forward of this message admitted it while this one waited for the admission gate in
    // Abandon; then its folder stays and the store's idempotent path answers this forward too (the R0 test; after a revoke
    // the store answers unpaired_peer instead, and the folder still stays). R4 (Codex D's review of R3, finding 1): that
    // answer comes only from a COMPLETED admission (AcceptIfCompleted, after Abandon has waited for the admission gate). Abandon
    // also keeps the folder of a record whose publication is incomplete, which is retention, not admission: such a record is
    // refused attachment_fetch_failed here and stays private (ATTACHMENT_INCOMPLETE_KEPT_PRIVATE_AT_BOUND).
    private IResult Defer((Guid Peer, Guid Message) key, BrokerMessage message, Guid caller, SenderPrincipal principal)
    {
        long? first;
        lock (attachmentGate) first = firstPull.TryGetValue(key, out long started) ? started : null;
        if (first is null || clock.GetElapsedTime(first.Value) < AttachmentDeferralBound)
            throw new BrokerException(AttachmentCodes.FetchPending, "The attachments are still being fetched; retry later.");
        if (Attachments is { } attachments) Abandon(key, attachments);
        if (store.AcceptIfCompleted(message, caller, principal) is { } admitted) return Results.Json(admitted, Json);
        throw new BrokerException(AttachmentCodes.FetchFailed, "The attachments could not be fetched in time.");
    }

    private PullState? GetOrStartPull(PeerTrust peer, BrokerStore.PeerAuthorization authorization, BrokerMessage message,
        AttachmentEnvelopeData envelope, string textSha256, AttachmentStore attachments)
    {
        var key = (peer.BrokerId, message.Id);
        var limits = attachments.Limits;
        lock (attachmentGate)
        {
            if (attachmentsStopping) return null;
            // F-8 / F-1: stale states go BEFORE any lookup, so a cached outcome can never outlive what it described.
            CleanupPulls(attachments);
            if (pulls.TryGetValue(key, out var existing))
            {
                // Round 6 (S-019, item 17): the text is bound to the pull under this gate. A forward with another text that
                // passed RequireOneText before this pull was registered is refused here while the pull's state is held.
                if (existing.TextSha256 != textSha256)
                    throw new BrokerException(AttachmentCodes.EnvelopeInvalid, "A different text was sent under a message ID whose attachments are pending.");
                return existing;
            }
            int running = pulls.Values.Count(pull => !pull.Task.IsCompleted);
            int runningForPeer = pulls.Values.Count(pull => pull.Peer == peer.BrokerId && !pull.Task.IsCompleted);
            if (pulls.Count >= limits.MaximumPullStates || running >= limits.MaximumPulls || runningForPeer >= limits.MaximumPullsPerPeer)
                return null;
            // Round 2b (M4): a broker's share of the pull-state table, finished states included, so one broker cannot fill it.
            if (pulls.Values.Count(pull => pull.Peer == peer.BrokerId) >= limits.MaximumPullStatesPerPeer) return null;
            // F-7: the deferral table never evicts an entry younger than the bound; when it is full no new pull starts, and the
            // sender's own stored bound ends the wait.
            if (!firstPull.ContainsKey(key) && firstPull.Count >= limits.MaximumDeferrals) return null;
            // Round 2b (M4): and a broker's share of the deferral table.
            if (!firstPull.ContainsKey(key) && firstPull.Keys.Count(entry => entry.Peer == peer.BrokerId) >= limits.MaximumDeferralsPerPeer) return null;
            switch (attachments.Reserve(peer.BrokerId, message.Id, envelope.TotalBytes))
            {
                // F-5 (DECISIONS 39): refused only when ADMITTED files leave no room (in the pool or this broker's share).
                case ReserveResult.RefuseFull:
                    throw new BrokerException(AttachmentCodes.QuarantineFull, "The attachment quarantine is full.");
                case ReserveResult.Defer:
                    return null;
            }
            var cancel = CancellationTokenSource.CreateLinkedTokenSource(attachmentStop.Token);
            var state = TrackNewPull(key, textSha256, cancel);
            state.Task = Task.Run(async () =>
            {
                var outcome = await PullAsync(peer, authorization, message.Id, envelope, message.Text, attachments, cancel.Token);
                RecordPullCompletion(key, state, attachments);
                return outcome;
            });
            return state;
        }
    }

    internal PullState TrackNewPull((Guid Peer, Guid Message) key, string textSha256, CancellationTokenSource cancel)
    {
        lock (attachmentGate)
        {
            var state = new PullState(key.Peer, textSha256, cancel);
            pulls.Add(key, state);
            pullLifetimes.RemoveWhere(pull => pull.Task.IsCompleted);
            pullLifetimes.Add(state);
            firstPull.TryAdd(key, clock.GetTimestamp());
            Interlocked.Increment(ref AttachmentLinkedSourcesLive);
            Interlocked.Increment(ref AttachmentPullsStarted);
            return state;
        }
    }

    internal void RecordPullCompletion((Guid Peer, Guid Message) key, PullState state, AttachmentStore attachments)
    {
        lock (attachmentGate)
        {
            state.CompletedAt = clock.GetTimestamp();
            // The finished files now count on disk. A replacement still owns its current reservation.
            if (OwnsPull(key, state)) attachments.Release(key.Peer, key.Message);
        }
    }

    // Under attachmentGate. Finished states past their grace go (with their reservation); deferral entries go once well past
    // the bound, never earlier.
    private void CleanupPulls(AttachmentStore attachments)
    {
        foreach (var (key, state) in pulls.Where(pair => pair.Value.CompletedAt is { } done && clock.GetElapsedTime(done) > CompletedPullGrace).ToArray())
        {
            pulls.Remove(key);
            attachments.Release(key.Peer, key.Message);
            DisposeWhenDone(state);
        }
        foreach (var key in firstPull.Where(pair => clock.GetElapsedTime(pair.Value) > AttachmentDeferralBound + TimeSpan.FromHours(1))
            .Select(pair => pair.Key).ToArray()) firstPull.Remove(key);
    }

    // Called with attachmentGate held. An absent key has already returned its reservation.
    private bool OwnsPull((Guid Peer, Guid Message) key, PullState state) =>
        pulls.TryGetValue(key, out var current) && ReferenceEquals(current, state);

    // A transient outcome or a stale Verified: the state goes, its reservation ends, verified files stay for the next pull.
    // Round 2b: a newer pull that already replaced this state keeps its own reservation.
    internal void Drop((Guid Peer, Guid Message) key, PullState state, AttachmentStore attachments)
    {
        lock (attachmentGate)
        {
            if (OwnsPull(key, state))
            {
                pulls.Remove(key);
                attachments.Release(key.Peer, key.Message);
            }
            DisposeWhenDone(state);
        }
    }

    // Durable admission and the currently registered pull can belong to different attempts.
    internal void Finish((Guid Peer, Guid Message) key, PullState state, AttachmentStore attachments)
    {
        lock (attachmentGate)
        {
            bool own = OwnsPull(key, state);
            if (own) pulls.Remove(key);
            // A committed message with no remaining pull no longer needs a retry deadline.
            // A registered successor keeps its clock and its own reservation.
            if (!pulls.ContainsKey(key)) firstPull.Remove(key);
            attachments.Admitted(key.Peer, key.Message, releaseReservation: own);
            DisposeWhenDone(state);
        }
    }

    // A definite refusal retires the current reservation, cancels the pull and requests deletion. The folder is kept instead
    // when the store holds a record of the message from that broker (AttachmentStore.DeleteInbox). R4 (finding 1): that is
    // retention only. The record may be an incomplete publication, so nothing reads it as an admission; a completed one is
    // asked of the store (AcceptIfCompleted). R5: no caller read the kept answer, so Abandon returns nothing.
    internal void Abandon((Guid Peer, Guid Message) key, AttachmentStore attachments)
    {
        PullState? state;
        lock (attachmentGate)
        {
            if (pulls.Remove(key, out state)) attachments.Release(key.Peer, key.Message);
            firstPull.Remove(key);
        }
        if (state is not null) { state.RequestCancellation(); DisposeWhenDone(state); }
        attachments.DeleteInbox(key.Peer, key.Message);
    }

    // Each shared pull owns one linked source, even when several forwards retire it.
    private void DisposeWhenDone(PullState state) =>
        state.DisposeWhenDone(() => Interlocked.Decrement(ref AttachmentLinkedSourcesLive));

    // Lane attach-pairing R4 (Codex D's review of R3, finding 4): the pull is held to the pairing generation that authenticated
    // the forward which started it, not to the trust record the gate read: a location-only refresh since then keeps that
    // generation, so it neither refuses the pull nor leaves it on the old endpoint (ATTACHMENT_PULL_FOLLOWS_REFRESHED_ENDPOINT);
    // a revoke or a new pairing ends it (Revoked).
    private async Task<PullOutcome> PullAsync(PeerTrust peer, BrokerStore.PeerAuthorization authorization, Guid messageId,
        AttachmentEnvelopeData envelope, string envelopeText, AttachmentStore attachments, CancellationToken stop)
    {
        try
        {
            foreach (var entry in envelope.Attachments)
            {
                if (attachments.HasVerified(peer.BrokerId, messageId, entry)) continue;
                var outcome = await PullFileAsync(peer, authorization, messageId, entry, envelopeText, attachments, stop);
                if (outcome != PullOutcome.Verified) return outcome;
            }
            return PullOutcome.Verified;
        }
        catch (UnauthorizedAccessException) { return PullOutcome.Revoked; }
        // A pull's own defect is that pull's transient failure, bounded by the deferral clock; it never escapes into the route.
        catch (Exception) { return PullOutcome.Transient; }
    }

    private async Task<PullOutcome> PullFileAsync(PeerTrust peer, BrokerStore.PeerAuthorization authorization, Guid messageId,
        AttachmentEntry entry, string envelopeText, AttachmentStore attachments, CancellationToken stop)
    {
        // R4 (finding 4): the current endpoint of that generation's pairing, resolved in one store operation for each file.
        var current = store.AuthorizedPeer(authorization) ?? throw new UnauthorizedAccessException("Peer is not currently authorized.");
        using var client = Client(Advert(current), wrap: AttachmentHandler);
        client.Timeout = AttachmentFileTimeout;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(AttachmentFileTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, "federation/attachments/" + messageId.ToString("D") + "/" +
            entry.Index.ToString(CultureInfo.InvariantCulture));
        HttpResponseMessage answer;
        try { answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token); }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) { return PullOutcome.Transient; }
        using var response = answer;
        Current(authorization);
        if (response.StatusCode == HttpStatusCode.NotFound) return PullOutcome.Unavailable;
        if (response.StatusCode != HttpStatusCode.OK) return PullOutcome.Transient;
        // P4: the declared size, before any body byte is read. A missing length (chunked) is a mismatch too.
        if (response.Content.Headers.ContentLength != entry.Bytes) return PullOutcome.Mismatch;
        byte[] buffer = new byte[entry.Bytes];
        try
        {
            await using var body = await response.Content.ReadAsStreamAsync(timeout.Token);
            int read = 0;
            while (read < buffer.Length)
            {
                int count = await body.ReadAsync(buffer.AsMemory(read), timeout.Token);
                if (count == 0) return PullOutcome.Transient;
                read += count;
                Interlocked.Add(ref AttachmentBodyBytesRead, count);
            }
            // Belt and braces only (F-24): once the Content-Length check passed, HTTP framing ends the body at that length,
            // so this read cannot see an extra byte. Not counted as a guard.
            if (await body.ReadAsync(new byte[1], timeout.Token) != 0) return PullOutcome.Mismatch;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) { return PullOutcome.Transient; }
        // P6: verified in memory; unverified bytes never reach the disk.
        if (Convert.ToHexStringLower(SHA256.HashData(buffer)) != entry.Sha256) return PullOutcome.Mismatch;
        // Round 2b and lane attach-pairing: the pairing, checked once more before the file is published, is the whole permission;
        // a revoke during the body publishes nothing (PullAsync turns the refusal into Revoked).
        Current(authorization);
        try { attachments.PublishVerified(peer.BrokerId, messageId, entry, buffer, envelopeText); }
        // F-6: a quarantine that is not a plain local NTFS folder (or denies access) will not heal on a retry.
        catch (Exception error) when (error is InvalidDataException or UnauthorizedAccessException) { return PullOutcome.QuarantineUnavailable; }
        catch (Exception error) when (error is IOException or ArgumentException or NotSupportedException) { return PullOutcome.Transient; }
        return PullOutcome.Verified;
    }

    private async Task StopAttachmentsAsync()
    {
        Task[] pending;
        lock (attachmentGate)
        {
            attachmentsStopping = true;
            pending = pullLifetimes.Select(pull => pull.Task).ToArray();
            foreach (var state in pulls.Values) DisposeWhenDone(state);
        }
        try { attachmentStop.Cancel(); }
        finally { await Task.WhenAll(pending); }
    }
}
