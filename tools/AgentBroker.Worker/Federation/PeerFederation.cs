using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBroker.Core;
using AgentBroker.Protocol;
using AgentBroker.Worker.Discovery;
using AgentBroker.Worker.Security;

namespace AgentBroker.Worker.Federation;

public sealed partial class PeerFederation : IPeerFederation
{
    internal const int MaximumMessageBodyBytes = 128 * 1024;
    internal const int MaximumDirectoryBodyBytes = 1024 * 1024;
    // Set by the connect callback just before it hands HTTP a connected socket, the only way this request's handler gets one.
    private sealed class ConnectionAttempt
    {
        internal volatile bool Connected;
    }
    private sealed record Request(Guid RequestId, string Nonce, BrokerAdvertisement Peer, DateTimeOffset ExpiresAt);
    private sealed record Approval(Guid RequestId, string Nonce, BrokerAdvertisement Peer, string VerificationCode);
    private sealed record ApprovalAnswer(Guid RequestId, string Nonce, BrokerAdvertisement Peer, string VerificationCode, bool LocalApproved);
    private sealed record PairingConflict(string Error);
    private sealed class Pending(PairingOffer offer, string nonce, BrokerAdvertisement local)
    {
        public PairingOffer Offer = offer;
        public string Nonce { get; } = nonce;
        public BrokerAdvertisement Local { get; } = local;
    }
    // Expired: this record was made when the offer passed its own deadline here (Trim), the only observed expiry.
    private sealed record Finished(BrokerAdvertisement Peer, BrokerAdvertisement Local, string Nonce,
        string VerificationCode, DateTimeOffset Until, bool Authorized, bool Expired = false);
    // Lane 1211-revoke r5b (design H2): the offer an approval names is no longer pending here. An InvalidDataException as
    // before, so callers that classify those still do; the outcome answer carries the code in its Data (InvalidDataException is
    // sealed). r5d (Codex L, finding 3): offer_expired only when this broker saw the offer pass its deadline; a cancelled,
    // replaced or revoked offer, or one no longer remembered, is offer_ended, which names no cause.
    private const string OfferEndedKey = "agentbroker.offer_ended";
    private InvalidDataException OfferEnded(Guid requestId, string message)
    {
        var error = new InvalidDataException(message);
        error.Data[OfferEndedKey] = consumed.TryGetValue(requestId, out var ended) && ended.Expired
            ? PairApproveOutcome.OfferExpired : PairApproveOutcome.OfferEnded;
        return error;
    }
    // r5d (Codex L, finding 1): this broker's own save of a pairing both approvals reached (the pairing file or the state) failed.
    // Its own class at the commit boundary, never a missing answer, an identity change or a refusal by the other broker.
    internal const string PairingSaveFailedError = "pairing_save_failed";
    // r5e (Codex L's review of 449c64c2, finding 1): when the store cannot even be read after that failure (an interrupted
    // publication, which needs a reopen), nothing says whether the pairing was saved here, so it is never called a failed save.
    internal const string PairingStateUnknownError = "pairing_state_unknown";
    private void FinalizeOrSaveFailed(Pending item)
    {
        try { FinalizePair(item); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (SavedUnderOrUnknown(item.Offer.RequestId) is null)
                throw new BrokerException(PairingStateUnknownError, "This broker cannot read its own pairing state.");
            throw new BrokerException(PairingSaveFailedError, "This broker could not save the pairing.");
        }
    }
    // Design H5 (owner decision): each broker's own offer lasts five minutes on its own clock, the requester's and the receiver's.
    internal static readonly TimeSpan OfferWindow = TimeSpan.FromMinutes(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) {
        MaxDepth = 16, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true };
    private readonly object gate = new();
    private readonly BrokerStore store;
    private readonly BrokerIdentity identity;
    private readonly WorkerOptions options;
    private readonly TimeProvider clock;
    private readonly PeerClockObservations peerClocks;
    private readonly bool enableDiscovery;
    private readonly Dictionary<Guid, Pending> pending = new();
    private readonly Dictionary<Guid, Finished> consumed = new();
    private WebApplication? app;
    private MdnsDiscovery? discovery;
    private int port;
    public PeerFederation(BrokerStore store, BrokerIdentity identity, WorkerOptions options, bool enableDiscovery = true, TimeProvider? clock = null)
    { this.store = store; this.identity = identity; this.options = options; this.enableDiscovery = enableDiscovery; this.clock = clock ?? TimeProvider.System;
        peerClocks = new(this.clock, store.IsPeerAuthorized); port = options.LanPort; }
    private DateTimeOffset Now => clock.GetUtcNow();
    // Test seam (lane 1108-f, N-audit-1106-003), null in production: replaces the socket connect inside the connect callback,
    // so a check can hold a connect that is never answered, as a peer that drops connection attempts does (asleep, or behind
    // a filtering firewall). No loopback listener can withhold its answer to a connect.
    internal Func<Socket, IPEndPoint, CancellationToken, ValueTask>? SocketConnect { get; set; }
    internal Func<IReadOnlyList<IPAddress>> ReadPrivateAddresses { get; set; } = PrivateAddresses;
    public BrokerAdvertisement LocalAdvertisement
    {
        get
        {
            try { return Local(ReadPrivateAddresses().FirstOrDefault() ?? IPAddress.Loopback); }
            catch (System.Net.NetworkInformation.NetworkInformationException) { return Local(IPAddress.Loopback); }
        }
    }
    public string? DiscoveryStatus => options.EnableLan ? discovery?.Status ?? "manual_pairing_available" : null;
    public IReadOnlyList<BrokerAdvertisement> Discovered => DiscoverySource?.Invoke() ?? discovery?.Entries ?? [];
    public IReadOnlyList<PeerClockView> ClockObservations => store.Peers().Take(32)
        .Select(peer => peerClocks.Read(peer.BrokerId)).ToArray();
    public IReadOnlyList<PairingOffer> PairingOffers { get { lock (gate) { Trim(); return pending.Values.Select(p => p.Offer).ToArray(); } } }
    private BrokerAdvertisement Local(IPAddress address, int? localPort = null) => new(store.BrokerId, options.Name,
        $"https://{NetworkPolicy.Normalize(address)}:{localPort ?? port}/", identity.Fingerprint, Now);
    public static IReadOnlyList<IPAddress> PrivateAddresses() => System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
        .Where(a => NetworkPolicy.PrivateV4(a, false)).Distinct().Take(4).ToArray();
    public Guid? AuthenticatePeer(HttpContext context)
    {
        if (!context.Request.IsHttps || context.Connection.RemoteIpAddress is not { } remote || !NetworkPolicy.PrivateV4(remote) ||
            context.Connection.ClientCertificate is not { } cert) return null;
        foreach (var peer in store.Peers())
            if (CertificateContinuity.MatchesPinnedCertificate(cert, peer.BrokerId, peer.CertificateSha256, Now))
                return peer.BrokerId;
        return null;
    }
    // Lane attach-pairing R3 (cross-family review finding 1): the pairing generation that TLS authenticated, not only its broker
    // ID. The store's stamp rotates on a new pairing, is removed on a revoke and survives a location-only refresh. At most two
    // reads: a refresh, revoke or new pairing between the read and the capture replaces the record, and the second read
    // authenticates against whichever pairing then pins this certificate, or none.
    internal readonly record struct AuthenticatedPeer(Guid BrokerId, BrokerStore.PeerAuthorization Authorization);
    internal AuthenticatedPeer? AuthenticatePeerAuthorization(HttpContext context)
    {
        if (!context.Request.IsHttps || context.Connection.RemoteIpAddress is not { } remote || !NetworkPolicy.PrivateV4(remote) ||
            context.Connection.ClientCertificate is not { } cert) return null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var match = store.Peers().FirstOrDefault(peer => CertificateContinuity.MatchesPinnedCertificate(cert, peer.BrokerId, peer.CertificateSha256, Now));
            if (match is null) return null;
            if (store.CapturePeerAuthorization(match) is { } authorization) return new(match.BrokerId, authorization);
        }
        return null;
    }
    private AuthenticatedPeer RequirePeerAuthorization(HttpContext c) =>
        AuthenticatePeerAuthorization(c) ?? throw new UnauthorizedAccessException("An explicitly paired TLS identity is required.");
    private void PairCertificate(HttpContext context, BrokerAdvertisement peer)
    {
        if (!context.Request.IsHttps || context.Connection.RemoteIpAddress is not { } remote || context.Connection.ClientCertificate is not { } cert ||
            !CertificateContinuity.MatchesPinnedCertificate(cert, peer.BrokerId, peer.CertificateSha256, Now))
            throw new UnauthorizedAccessException("Pairing identity does not match its TLS caller.");
        NetworkPolicy.Advertisement(peer, remote);
        if (peer.BrokerId == store.BrokerId) throw new InvalidDataException("Cannot pair the broker with itself.");
        if (store.Peers().Any(p => p.BrokerId == peer.BrokerId && !p.CertificateSha256.Equals(peer.CertificateSha256, StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException("Paired identity changed.");
    }
    public void MapEndpoints(WebApplication application)
    {
        app = application;
        application.MapGet("/broker/info", (HttpContext c) => Results.Json(Local(c.Connection.LocalIpAddress ?? IPAddress.Loopback,
            c.Request.IsHttps ? c.Connection.LocalPort : port), Json));
        application.MapPost("/pair/request", (Func<HttpContext, Task<IResult>>)((HttpContext c) => Handle(c, async () => {
            var request = await Read<Request>(c);
            PairCertificate(c, request.Peer);
            if (request.RequestId == Guid.Empty || request.Nonce.Length != 64 || !request.Nonce.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid pairing request.");
            lock (gate)
            {
                Trim();
                if (consumed.ContainsKey(request.RequestId) || pending.ContainsKey(request.RequestId))
                    throw new InvalidDataException("Pairing request was replayed or the offer limit was reached.");
                var local = Local(c.Connection.LocalIpAddress!, c.Connection.LocalPort);
                var collisions = pending.Values.Where(p => p.Offer.Outbound && SameIdentity(p.Offer.Peer, request.Peer)).ToArray();
                if (collisions.Length != 0)
                {
                    // Concurrent discovery clicks must produce one code. Only a genuine
                    // outbound collision uses this tie-break; unrelated inbound requests
                    // retain their normal replay and bounded-offer handling.
                    if (StringComparer.Ordinal.Compare(store.BrokerId.ToString("N"), request.Peer.BrokerId.ToString("N")) < 0)
                    {
                        var rejected = new PairingOffer(request.RequestId, request.Peer,
                            Verification(local, request.Peer, request.RequestId, request.Nonce), Now + OfferWindow, false);
                        Remember(new(rejected, request.Nonce, local));
                        throw new BrokerException("pairing_in_progress", "Compare the current pairing offer.");
                    }
                    foreach (var old in collisions) { Remember(old); pending.Remove(old.Offer.RequestId); }
                }
                if (pending.Count >= 32) throw new InvalidDataException("Pairing offer limit reached.");
                string code = Verification(local, request.Peer, request.RequestId, request.Nonce);
                // Each broker owns its five-minute deadline (design H5). Remote wall clocks are not authorization evidence.
                var offer = new PairingOffer(request.RequestId, request.Peer, code, Now + OfferWindow, false);
                pending.Add(request.RequestId, new(offer, request.Nonce, local));
                return Results.Json(offer, Json);
            }
        })));
        application.MapPost("/pair/approve", (Func<HttpContext, Task<IResult>>)((HttpContext c) => Handle(c, async () => {
            var approval = await Read<Approval>(c); PairCertificate(c, approval.Peer);
            lock (gate)
            {
                Trim();
                if (Completed(approval, out var done))
                    return Results.Json(new ApprovalAnswer(approval.RequestId, done.Nonce, done.Local, done.VerificationCode, true), Json);
                if (!pending.TryGetValue(approval.RequestId, out var item) || !Matches(item, approval))
                    throw new UnauthorizedAccessException("No matching current pairing offer.");
                // The pinned TLS caller attests its own explicit final approval. This never
                // replaces this workstation's separate comparison-code confirmation.
                item.Offer = item.Offer with { RemoteApproved = true };
                var answer = new ApprovalAnswer(approval.RequestId, item.Nonce, item.Local,
                    item.Offer.VerificationCode, item.Offer.LocalApproved);
                if (item.Offer.LocalApproved) FinalizeOrSaveFailed(item);
                return Results.Json(answer, Json);
            }
        })));
        application.MapGet("/federation/directory", (Func<HttpContext, Task<IResult>>)((HttpContext c) => Handle(c, () => {
            RequirePeer(c); return Task.FromResult<IResult>(Results.Json(new PeerDirectory(store.BrokerId, store.PresentedDirectory(true)), Json));
        })));
        application.MapPost("/federation/messages", (Func<HttpContext, Task<IResult>>)((HttpContext c) => Handle(c, async () => {
            var caller = RequirePeerAuthorization(c); var message = await Read<BrokerMessage>(c, MaximumMessageBodyBytes);
            // Recheck after body read so revocation during a slow upload cannot authorize admission. Lane attach-pairing R3: the
            // same pairing generation, so a new pairing during the upload cannot either; a location-only refresh keeps it.
            if (RequirePeer(c) != caller.BrokerId) throw new UnauthorizedAccessException();
            Current(caller.Authorization);
            if (message.AmendsMessageId.HasValue) return Results.BadRequest();
            return await AcceptMessageAsync(c, caller, message);
        })));
        // A tombstoned (acknowledged) ID answers 404 like an unknown one, never a receipt with an empty Text: a 1.0.4
        // peer compares the whole message before recording an outcome, so the record shape on this route is unchanged.
        application.MapGet("/federation/receipts/{id:guid}", (HttpContext c, Guid id) => Handle(c, () => {
            Guid caller = RequirePeer(c); var receipt = store.PeerReceiptWithText(id, caller);
            return Task.FromResult<IResult>(receipt is not null
                ? Results.Json(receipt, Json) : Results.NotFound());
        }));
        MapMailboxOnlyEndpoints(application);
        MapAmendmentEndpoints(application);
        MapAttachmentEndpoints(application);
        MapRevocationEndpoints(application);
    }
    private Guid RequirePeer(HttpContext c) => AuthenticatePeer(c) ?? throw new UnauthorizedAccessException("An explicitly paired TLS identity is required.");
    private static async Task<IResult> Handle(HttpContext c, Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (UnauthorizedAccessException) { return Results.StatusCode(403); }
        catch (BrokerException ex) { return Results.Json(new { error = ex.Code }, statusCode: 409); }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException) { return Results.BadRequest(new { error = "invalid_request" }); }
        catch (OperationCanceledException) when (!c.RequestAborted.IsCancellationRequested) { return Results.StatusCode(408); }
    }
    public async Task StartAsync(CancellationToken token)
    {
        if (!options.EnableLan) return;
        if (port == 0 && app is not null) port = app.Urls.Select(u => new Uri(u)).First(u => u.Scheme == "https").Port;
        if (port == 0) throw new InvalidOperationException("Start HTTPS before starting peer federation.");
        if (enableDiscovery) { discovery = new MdnsDiscovery(LocalAdvertisement, clock, ReadPrivateAddresses); await discovery.StartAsync(token); }
        if (enableDiscovery || DiscoverySource is not null) StartReconnect(token);
        StartPairingChecks(token);
    }
    public async Task RequestPairAsync(BrokerAdvertisement peer, CancellationToken token)
    {
        NetworkPolicy.Advertisement(peer); if (peer.BrokerId == store.BrokerId) throw new InvalidDataException("Self pairing is forbidden.");
        if (store.Peers().Any(p => p.BrokerId == peer.BrokerId && !p.CertificateSha256.Equals(peer.CertificateSha256, StringComparison.OrdinalIgnoreCase)))
            throw new UnauthorizedAccessException("Paired certificate changed; revoke explicitly before pairing again.");
        lock (gate) { Trim(); if (pending.Values.Any(p => SameIdentity(p.Offer.Peer, peer))) return; }
        IPAddress? source = null;
        using var client = Client(peer, ip => source = ip);
        var info = await Exchange<BrokerAdvertisement>(client, HttpMethod.Get, "broker/info", null, token);
        if (!SameIdentity(info, peer)) throw new UnauthorizedAccessException("Displayed identity changed.");
        var local = Local(source ?? throw new IOException("No direct peer connection."));
        Guid id = Guid.NewGuid(); string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var offer = new PairingOffer(id, peer, Verification(local, peer, id, nonce), Now + OfferWindow, true);
        lock (gate)
        {
            Trim();
            // An incoming request or another local click can win while public info is
            // being checked. Keep that exact offer and its approval/code boundaries.
            if (pending.Values.Any(p => SameIdentity(p.Offer.Peer, peer))) return;
            if (pending.Count >= 32) throw new InvalidDataException("Pairing offer limit reached.");
            pending.Add(id, new(offer, nonce, local));
        }
        try
        {
            var answer = await Exchange<PairingOffer>(client, HttpMethod.Post, "pair/request", new Request(id, nonce, local, offer.ExpiresAt), token,
                pairingRequest: true);
            if (answer.RequestId != id || answer.VerificationCode != offer.VerificationCode || answer.Outbound ||
                answer.LocalApproved || answer.RemoteApproved || !SameIdentity(answer.Peer, local))
                throw new UnauthorizedAccessException("Pairing acknowledgement differs.");
        }
        catch { RejectPair(id); throw; }
    }
    public async Task ApprovePairAsync(Guid requestId, CancellationToken token) => await ApprovePairCoreAsync(requestId, token);

    // Lane 1211-revoke r5b (design H2): the local pair-approve answer. Every failure, wherever it happened, is followed by a recheck
    // of this exact request under the gate: the other broker's approval can arrive and be saved here while this call's own answer
    // is lost, and then the honest answer is paired_local. Otherwise the failure keeps its concrete class.
    public async Task<string> ApprovePairOutcomeAsync(Guid requestId, CancellationToken token)
    {
        try { return await ApprovePairCoreAsync(requestId, token); }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or IOException or
            InvalidDataException or UnauthorizedAccessException or JsonException or BrokerException)
        {
            // r5e (Codex L's review of 449c64c2, finding 1): the recheck needs the store to answer. When it cannot (it must reopen
            // after an interrupted save), neither outcome is established here, and the other broker may already have saved.
            bool? saved = SavedUnderOrUnknown(requestId);
            if (saved is null) throw new BrokerException(PairApproveOutcome.LocalStateUnknown, "This broker cannot read its own pairing state.");
            if (saved.Value) return PairApproveOutcome.PairedLocal;
            throw new BrokerException(ApprovalFailureCode(error, token), "The pairing approval did not complete.");
        }
    }

    // A saved trust here whose agreed pair id is this request id: FinalizePair saved exactly this request, and no later pairing
    // replaced it. A stale trust of the same identity (another pair id) is not this request.
    private bool SavedUnder(Guid requestId) => store.Peers().Any(peer => store.PairingId(peer.BrokerId) == requestId);

    // SavedUnder under the gate, or null when the store cannot be read.
    private bool? SavedUnderOrUnknown(Guid requestId)
    {
        try { lock (gate) return SavedUnder(requestId); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string ApprovalFailureCode(Exception error, CancellationToken token) => error switch
    {
        InvalidDataException ended when ended.Data[OfferEndedKey] is string code => code,
        BrokerException { Code: PairingSaveFailedError } => PairApproveOutcome.SaveFailed,
        OperationCanceledException when token.IsCancellationRequested => PairApproveOutcome.Cancelled,
        OperationCanceledException => PairApproveOutcome.NoAnswer,
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => PairApproveOutcome.Refused,
        HttpRequestException http when http.HttpRequestError == HttpRequestError.SecureConnectionError ||
            http.InnerException is System.Security.Authentication.AuthenticationException => PairApproveOutcome.TlsFailed,
        // No status: refused, reset, or ended before a response. A connected socket proves nothing about the other side.
        HttpRequestException { StatusCode: null } or IOException => PairApproveOutcome.NoAnswer,
        UnauthorizedAccessException or BrokerException { Code: "peer_identity_changed" } => PairApproveOutcome.IdentityChanged,
        BrokerException broker => broker.Code,
        _ => ControlProtocol.FailureCode("pair-approve", error)
    };

    private async Task<string> ApprovePairCoreAsync(Guid requestId, CancellationToken token)
    {
        Pending item;
        lock (gate)
        {
            Trim();
            // r5b (H2): a consumed record proves only that this request is saved here, never that the other PC saved it, so a
            // second press never adds certainty; and only a trust saved under this request counts, never a stale one.
            if (consumed.TryGetValue(requestId, out var done) && IsAuthorized(done) && SavedUnder(requestId)) return PairApproveOutcome.PairedLocal;
            item = pending.GetValueOrDefault(requestId) ?? throw OfferEnded(requestId, "No current pairing offer.");
            item.Offer = item.Offer with { LocalApproved = true };
        }
        // Never perform a callback while holding our inbound state lock: both users can
        // approve together, and each broker must remain able to receive the other's proof.
        using var client = Client(item.Offer.Peer);
        var answer = await Exchange<ApprovalAnswer>(client, HttpMethod.Post, "pair/approve",
            new Approval(requestId, item.Nonce, item.Local, item.Offer.VerificationCode), token, approval: true);
        if (answer.RequestId != requestId || answer.Nonce != item.Nonce ||
            answer.VerificationCode != item.Offer.VerificationCode || !SameIdentity(answer.Peer, item.Offer.Peer))
            throw new UnauthorizedAccessException("Pairing approval acknowledgement differs.");
        lock (gate)
        {
            Trim();
            // The inbound handler completed this request while this call waited: saved here, but not by this call.
            if (consumed.TryGetValue(requestId, out var done) && IsAuthorized(done) && SavedUnder(requestId)) return PairApproveOutcome.PairedLocal;
            if (!pending.TryGetValue(requestId, out var current) || !ReferenceEquals(current, item))
                throw OfferEnded(requestId, "Pairing offer expired or was rejected.");
            item.Offer = item.Offer with { RemoteApproved = item.Offer.RemoteApproved || answer.LocalApproved };
            if (!item.Offer.LocalApproved || !item.Offer.RemoteApproved) return PairApproveOutcome.ApprovedWaiting;
            FinalizeOrSaveFailed(item);
            // Bilateral only with this call's own same-request positive answer (the other broker sends LocalApproved after its
            // own commit) and this call's own commit of this request.
            return answer.LocalApproved && SavedUnder(requestId) ? PairApproveOutcome.Paired : PairApproveOutcome.PairedLocal;
        }
    }
    public void RejectPair(Guid requestId) { lock (gate) { if (pending.Remove(requestId, out var item)) Remember(item); } }
    // Lane 1211-revoke: the same local revoke as RevokePeerForNotice (PeerFederation.Revocation.cs), which also returns what it removed.
    public void RevokePeer(Guid brokerId) => RevokePeerForNotice(brokerId);
    public async Task<PeerDirectory> GetDirectoryAsync(PeerTrust peer, CancellationToken token)
    {
        var authorization = Current(peer); using var client = Client(Advert(peer));
        PeerDirectory directory;
        // Lane 1211-revoke: the pinned broker's 403 here means it refused this pairing's access; only a valid directory for
        // the pinned broker means it accepts it. Recorded for the pane only (ObservePairingAnswer), in ticket order; the
        // pairing itself is not changed.
        long ticket = BeginPairingObservation(peer.BrokerId);
        try { directory = await Exchange<PeerDirectory>(client, HttpMethod.Get, "federation/directory", null, token, maximum: MaximumDirectoryBodyBytes,
            authorization: authorization, peerBrokerId: peer.BrokerId); }
        catch (HttpRequestException refused) when (refused.StatusCode == HttpStatusCode.Forbidden)
        { ObservePairingAnswer(peer, authorization, ticket, refused: true); throw; }
        Current(authorization);
        if (!PeerDirectoryPolicy.IsValid(directory, peer.BrokerId, PeerDirectoryPolicy.WireMaximumSessions))
            throw new InvalidDataException("Peer directory contains invalid or transitive identities.");
        ObservePairingAnswer(peer, authorization, ticket, refused: false);
        return directory;
    }
    public Task<MessageReceipt> SubmitAsync(PeerTrust peer, BrokerMessage message, CancellationToken token) =>
        SubmitToRouteAsync(peer, message, "federation/messages", token);

    private async Task<MessageReceipt> SubmitToRouteAsync(PeerTrust peer, BrokerMessage message, string route, CancellationToken token)
    {
        if (message.AmendsMessageId.HasValue != route.StartsWith(AmendmentRoute + "/", StringComparison.Ordinal))
            throw new InvalidDataException("The submission route does not match the message's amendment link.");
        var authorization = Current(peer); if (message.Sender.BrokerId != store.BrokerId || message.Recipient.BrokerId != peer.BrokerId) throw new InvalidDataException("Only direct local-to-peer submission is allowed.");
        var attempt = new ConnectionAttempt();
        using var client = Client(Advert(peer), attempt: attempt);
        MessageReceipt receipt;
        try { receipt = await Exchange<MessageReceipt>(client, HttpMethod.Post, route, message, token,
            maximum: MaximumMessageBodyBytes, authorization: authorization, peerBrokerId: peer.BrokerId, submission: true,
            maximumRequest: MaximumMessageBodyBytes, attempt: attempt); }
        catch (PeerAdmissionRefusedException) { Current(authorization); throw; }
        Current(authorization);
        if (receipt.Message != message) throw new InvalidDataException("Peer receipt differs from submitted message."); return receipt;
    }
    public Task<MessageReceipt?> GetReceiptAsync(PeerTrust peer, Guid messageId, CancellationToken token) =>
        ReadPeerReceiptAsync(peer, messageId, "federation/receipts/", token);

    private async Task<MessageReceipt?> ReadPeerReceiptAsync(PeerTrust peer, Guid messageId, string route, CancellationToken token)
    {
        var authorization = Current(peer); using var client = Client(Advert(peer));
        try { var receipt = await Exchange<MessageReceipt>(client, HttpMethod.Get, route + messageId, null, token,
            maximum: MaximumMessageBodyBytes, authorization: authorization, peerBrokerId: peer.BrokerId); Current(authorization); if (receipt.Message.Id != messageId) throw new InvalidDataException("Wrong receipt identity."); return receipt; }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }
    private BrokerStore.PeerAuthorization Current(PeerTrust peer) => store.CapturePeerAuthorization(peer)
        ?? throw new UnauthorizedAccessException("Peer is not currently authorized.");
    private void Current(BrokerStore.PeerAuthorization authorization)
    { if (!store.IsPeerAuthorized(authorization)) throw new UnauthorizedAccessException("Peer is not currently authorized."); }
    private BrokerAdvertisement Advert(PeerTrust p) => new(p.BrokerId, p.Name, p.Endpoint, p.CertificateSha256, Now);
    private PeerTrust Trust(BrokerAdvertisement p) => new(p.BrokerId, p.Name, p.Endpoint, p.CertificateSha256, Now);
    private static bool SameIdentity(BrokerAdvertisement a, BrokerAdvertisement b) => a.BrokerId == b.BrokerId && NetworkPolicy.Endpoint(a.Endpoint) == NetworkPolicy.Endpoint(b.Endpoint) && a.CertificateSha256.Equals(b.CertificateSha256, StringComparison.OrdinalIgnoreCase);
    private static string Verification(BrokerAdvertisement a, BrokerAdvertisement b, Guid id, string nonce)
    {
        string[] identities = [a.BrokerId.ToString("N") + a.CertificateSha256.ToUpperInvariant(), b.BrokerId.ToString("N") + b.CertificateSha256.ToUpperInvariant()]; Array.Sort(identities, StringComparer.Ordinal);
        string hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("|", identities) + "|" + id.ToString("N") + "|" + nonce)))[..32];
        return string.Join(" ", Enumerable.Range(0, 4).Select(i => hex.Substring(i * 8, 8)));
    }
    private static bool Matches(Pending item, Approval proof) => item.Nonce == proof.Nonce &&
        item.Offer.VerificationCode == proof.VerificationCode && SameIdentity(item.Offer.Peer, proof.Peer);
    private bool IsAuthorized(Finished done) => done.Authorized && store.Peers().Any(p =>
        p.BrokerId == done.Peer.BrokerId && p.CertificateSha256.Equals(done.Peer.CertificateSha256, StringComparison.OrdinalIgnoreCase));
    // A retried approval of a request this broker already completed. r5b (H2): only while the saved trust's agreed pair id is
    // this request id, so a later pairing with the same certificate never attests an old offer.
    private bool Completed(Approval proof, out Finished done)
    {
        if (consumed.TryGetValue(proof.RequestId, out var found) && found.Nonce == proof.Nonce &&
            found.VerificationCode == proof.VerificationCode && SameIdentity(found.Peer, proof.Peer) && IsAuthorized(found) &&
            store.PairingId(found.Peer.BrokerId) == proof.RequestId)
        { done = found; return true; }
        done = null!; return false;
    }
    private void FinalizePair(Pending item)
    {
        // Lane 1211-revoke: the RequestId both brokers finalize under is the pairing's agreed id (BrokerStore.Pairings).
        store.AuthorizePeer(Trust(item.Offer.Peer), item.Offer.RequestId);
        ForgetPairingNotices(item.Offer.Peer.BrokerId);
        Remember(item, authorized: true); pending.Remove(item.Offer.RequestId);
    }
    private void Remember(Pending p, bool authorized = false, bool expired = false)
    {
        consumed[p.Offer.RequestId] = new(p.Offer.Peer, p.Local, p.Nonce, p.Offer.VerificationCode, Now.AddMinutes(10), authorized, expired);
        if (consumed.Count > 256) consumed.Remove(consumed.MinBy(p => p.Value.Until).Key);
    }
    private void Trim() { foreach (var p in pending.Where(p => p.Value.Offer.ExpiresAt <= Now).ToArray()) { Remember(p.Value, expired: true); pending.Remove(p.Key); } foreach (var p in consumed.Where(p => p.Value.Until <= Now).ToArray()) consumed.Remove(p.Key); }
    private HttpClient Client(BrokerAdvertisement peer, Action<IPAddress>? local = null, ConnectionAttempt? attempt = null,
        Func<HttpMessageHandler, HttpMessageHandler>? wrap = null)
    {
        Uri endpoint = NetworkPolicy.Endpoint(peer.Endpoint);
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.Zero };
        handler.SslOptions = new SslClientAuthenticationOptions { ClientCertificates = new X509CertificateCollection { identity.Certificate },
            RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is X509Certificate2 cert &&
                CertificateContinuity.MatchesPinnedCertificate(cert, peer.BrokerId, peer.CertificateSha256, Now) };
        handler.ConnectCallback = async (_, cancellation) => {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                var target = new IPEndPoint(IPAddress.Parse(endpoint.Host), endpoint.Port);
                await (SocketConnect is { } connect ? connect(socket, target, cancellation) : socket.ConnectAsync(target, cancellation));
                if (attempt is not null) attempt.Connected = true;
                local?.Invoke(((IPEndPoint)socket.LocalEndPoint!).Address);
                return new NetworkStream(socket, true);
            }
            catch
            {
                socket.Dispose(); throw;
            }
        };
        return new HttpClient(wrap is null ? handler : wrap(handler)) { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(10) };
    }
    private async Task<T> Exchange<T>(HttpClient client, HttpMethod method, string path, object? payload, CancellationToken token,
        int maximum = 32768, bool pairingRequest = false, BrokerStore.PeerAuthorization? authorization = null, bool approval = false,
        Guid peerBrokerId = default, bool submission = false, int maximumRequest = 32768, ConnectionAttempt? attempt = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (payload is not null) { byte[] body = JsonSerializer.SerializeToUtf8Bytes(payload, Json); if (body.Length > maximumRequest) throw new InvalidDataException("Request body is oversized."); request.Content = new ByteArrayContent(body); request.Content.Headers.ContentType = new("application/json"); }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token); timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var started = peerClocks.Begin();
        HttpResponseMessage answer;
        try { answer = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token); }
        catch (Exception error)
        {
            if (authorization is not null && store.IsPeerAuthorized(authorization)) peerClocks.Unavailable(peerBrokerId, authorization);
            // Nothing of this request was sent unless the connect callback handed HTTP a connected socket, and a request that
            // has failed is never sent later. The proof used to be a mark the callback set when its own connect failed, but
            // SocketsHttpHandler does not end a pending connect when the request that started it ends: a connect nobody
            // answers outlived the request's 10 s timeout, the request failed first, and the forward settled Uncertain
            // although nothing was sent whenever the request's timeout was observed first (N-audit-1106-003).
            if (submission && authorization is not null && attempt is { Connected: false })
            {
                Current(authorization);
                throw new PeerSubmissionNotStartedException(peerBrokerId, error);
            }
            throw;
        }
        using var response = answer;
        if (authorization is not null)
        {
            Current(authorization);
            peerClocks.Record(peerBrokerId, authorization, response.Headers.TryGetValues("Date", out var dates) ? dates : null,
                started, peerClocks.Begin());
        }
        if (submission && authorization is not null && response.StatusCode == HttpStatusCode.Conflict &&
            response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            byte[] refused = await Bounded(await response.Content.ReadAsStreamAsync(timeout.Token), 1024, timeout.Token);
            if (PeerAdmissionRefusal.TryRead(refused, peerBrokerId, out var refusal)) throw refusal!;
        }
        if ((pairingRequest || approval) && response.StatusCode == HttpStatusCode.Conflict)
        {
            // Only the pinned peer's exact, bounded collision response has this meaning.
            // A generic conflict still follows the normal unsuccessful-HTTP path.
            byte[] conflict = await Bounded(await response.Content.ReadAsStreamAsync(timeout.Token), 1024, timeout.Token);
            try
            {
                string? error = JsonSerializer.Deserialize<PairingConflict>(conflict, Json)?.Error;
                if (pairingRequest && error == "pairing_in_progress")
                    throw new BrokerException("pairing_in_progress", "Compare the current pairing offer.");
                // r5d: the other broker received both approvals but could not save the pairing; nothing was refused.
                if (approval && error == PairingSaveFailedError)
                    throw new BrokerException(PairApproveOutcome.PeerSaveFailed, "The other broker could not save the pairing.");
                // r5e (Codex L's review of 449c64c2): it cannot read its own state after a failed save, or its pairing record
                // cannot issue another pairing (finding 8). Neither is a rejected or expired offer.
                if (approval && error == PairingStateUnknownError)
                    throw new BrokerException(PairApproveOutcome.PeerStateUnknown, "The other broker cannot read its own pairing state.");
                if (approval && error == PairApproveOutcome.WitnessExhausted)
                    throw new BrokerException(PairApproveOutcome.PeerWitnessExhausted, "The other broker's pairing record cannot issue another pairing.");
            }
            catch (JsonException) { }
        }
        response.EnsureSuccessStatusCode();
        byte[] bytes = await Bounded(await response.Content.ReadAsStreamAsync(timeout.Token), maximum, timeout.Token);
        return JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidDataException("Empty response.");
    }
    private static async Task<T> Read<T>(HttpContext c, int maximum = 32768)
    {
        if (c.Request.ContentLength > maximum || !c.Request.HasJsonContentType()) throw new InvalidDataException("Invalid body.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted); timeout.CancelAfter(TimeSpan.FromSeconds(10));
        return JsonSerializer.Deserialize<T>(await Bounded(c.Request.Body, maximum, timeout.Token), Json) ?? throw new InvalidDataException("Empty body.");
    }
    private static async Task<byte[]> Bounded(Stream stream, int maximum, CancellationToken token)
    {
        using var memory = new MemoryStream(); byte[] buffer = new byte[4096]; int count;
        while ((count = await stream.ReadAsync(buffer, token)) > 0) { if (memory.Length + count > maximum) throw new InvalidDataException("Body exceeds its limit."); memory.Write(buffer, 0, count); }
        return memory.ToArray();
    }
    public async ValueTask DisposeAsync()
    {
        var pullsStopped = StopAttachmentsAsync();
        try
        {
            await StopReconnectAsync();
            await StopPairingChecksAsync();
            if (discovery is not null) await discovery.DisposeAsync();
        }
        finally { await pullsStopped; }
    }
}
