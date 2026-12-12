using System.Net;
using System.Security.Authentication;
using System.Text.Json;
using AgentBroker.Core;
using AgentBroker.Protocol;

namespace AgentBroker.Worker.Federation;

// Lane 1211-revoke (the owner's two-PC run, 2026-12-11): Revoke sharing on one broker removed only its own saved trust, and
// the other broker went on listing the pairing, because nothing told it and it read the refusals that followed as ordinary
// failures. Design r2 (J's review, gh363): the revoking broker tells the other one (RevokeRoute) after its own revoke has
// committed, naming the pairing by the id both agreed when it completed (its RequestId, BrokerStore.Pairings). The receiver
// ends its pairing only when that id AND the generation TLS authenticated are both current, under the pairing lock. A broker
// that was not told learns from its pairing check (its own loop, whenever LAN is on), whose authenticated directory read is
// refused: that refusal is shown, never acted on, because a 403 proves only that access was refused.
public sealed partial class PeerFederation
{
    internal const string RevokeRoute = "federation/revoke/v1";
    internal static readonly TimeSpan RevokeNoticeTimeout = TimeSpan.FromSeconds(5);
    private const int MaximumPairingNotices = 32, PairingChecksPerPass = 4;
    private static readonly TimeSpan RevokedNoticeLifetime = TimeSpan.FromHours(24);
    internal TimeSpan PairingCheckInterval { get; init; } = TimeSpan.FromSeconds(60);
    internal TimeSpan PairingCheckPass { get; init; } = TimeSpan.FromSeconds(15);
    private sealed record RevokeBody(Guid BrokerId, Guid PairingId);
    // All guarded by gate, the lock FinalizePair and RevokePeerForNotice hold, so notices are published and cleared in step
    // with every pairing change. A refusal keeps the generation it was observed under and shows only while that generation is
    // current, so a local revoke or a new pairing hides it at once.
    private readonly Dictionary<Guid, PeerPairingNotice> revokedNotices = new();
    private readonly Dictionary<Guid, (PeerPairingNotice Notice, BrokerStore.PeerAuthorization Authorization)> refusedNotices = new();
    // Per broker: when a directory read was last started (TimeProvider timestamps, monotonic), and the newest observation
    // ticket applied, so an older read's late answer never overrides a newer one's.
    private readonly Dictionary<Guid, long> lastPairingCheck = new();
    private readonly Dictionary<Guid, long> appliedPairingTicket = new();
    private long pairingTicket;
    private CancellationTokenSource? pairingCheckStop;
    private Task? pairingChecks;
    internal Task PairingCheckCompletion => pairingChecks ?? Task.CompletedTask;

    private void MapRevocationEndpoints(WebApplication application) =>
        application.MapPost("/" + RevokeRoute, (Func<HttpContext, Task<IResult>>)((HttpContext c) => Handle(c, async () =>
        {
            var caller = RequirePeerAuthorization(c);
            var body = await Read<RevokeBody>(c, 1024);
            if (body.BrokerId != caller.BrokerId || body.PairingId == Guid.Empty) throw new InvalidDataException("Invalid revoke notice.");
            lock (gate)
            {
                PeerTrust? current = store.AuthorizedPeer(caller.Authorization);
                var decision = current is null ? PeerRevokeDecision.Changed : store.RevokePeerIfPairing(caller.Authorization, body.PairingId);
                // Neither refusal touches trust, offers, receipts or notices.
                if (decision == PeerRevokeDecision.Changed) throw new BrokerException("pairing_changed", "That pairing already ended here.");
                if (decision == PeerRevokeDecision.Mismatch) throw new BrokerException("pairing_mismatch", "That is not the pairing saved here.");
                CancelOffers(caller.BrokerId);
                refusedNotices.Remove(current!.BrokerId);
                revokedNotices[current.BrokerId] = new(current.BrokerId, current.Name, current.CertificateSha256,
                    PairingNoticeView.RevokedByPeer, Now);
                TrimPairingNotices();
            }
            return Results.NoContent();
        })));

    // Under gate: offers for that broker are cancelled and remembered, as a local revoke always did.
    private void CancelOffers(Guid brokerId)
    {
        foreach (var item in pending.Values.Where(p => p.Offer.Peer.BrokerId == brokerId).ToArray())
        { Remember(item); pending.Remove(item.Offer.RequestId); }
    }

    public RevokedPairing? RevokePeerForNotice(Guid brokerId, Func<PeerTrust, bool>? selected = null)
    {
        // Lane attach-pairing: the pairing is the attachment permission, so removing it here ends both at once. The legacy
        // revoke (no selection) cancels offers for that broker whether or not a trust is saved, as it always did; a selected
        // revoke that no longer matches (design r3) changes nothing at all.
        lock (gate)
        {
            var removed = store.RevokePeerForNotice(brokerId, selected);
            if (removed is not null || selected is null) CancelOffers(brokerId);
            return removed;
        }
    }

    // After the local revoke, outside every lock. The pins are the removed pairing's own (this broker's client certificate,
    // the other broker's server certificate), and the body names only this broker and the pair id both already hold.
    public async Task<string> NotifyRevokedAsync(RevokedPairing revoked, CancellationToken token)
    {
        if (revoked.PairingId is not { } pairingId) return PeerRevokeNotice.Legacy;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(RevokeNoticeTimeout);
        var attempt = new ConnectionAttempt();
        try
        {
            using var client = Client(Advert(revoked.Peer), attempt: attempt);
            using var request = new HttpRequestMessage(HttpMethod.Post, RevokeRoute)
            { Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new RevokeBody(store.BrokerId, pairingId), Json)) };
            request.Content.Headers.ContentType = new("application/json");
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            switch (response.StatusCode)
            {
                case HttpStatusCode.NoContent: return PeerRevokeNotice.Notified;
                case HttpStatusCode.NotFound: return PeerRevokeNotice.NotSupported;
                case HttpStatusCode.Forbidden: return PeerRevokeNotice.Refused;
                case HttpStatusCode.Conflict when response.Content.Headers.ContentType?.MediaType == "application/json":
                    byte[] conflict = await Bounded(await response.Content.ReadAsStreamAsync(deadline.Token), 1024, deadline.Token);
                    try
                    {
                        return JsonSerializer.Deserialize<PairingConflict>(conflict, Json)?.Error is "pairing_changed" or "pairing_mismatch"
                            ? PeerRevokeNotice.Mismatch : PeerRevokeNotice.Failed;
                    }
                    catch (JsonException) { return PeerRevokeNotice.Failed; }
                default: return PeerRevokeNotice.Failed;
            }
        }
        catch (HttpRequestException error) when (error.HttpRequestError == HttpRequestError.SecureConnectionError ||
            error.InnerException is AuthenticationException)
        { token.ThrowIfCancellationRequested(); return PeerRevokeNotice.TlsFailed; }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            // Nothing was sent unless a socket connected; once one did, the other broker may have committed before the
            // answer was lost.
            return attempt.Connected ? PeerRevokeNotice.NoAnswer : PeerRevokeNotice.Unreachable;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or UriFormatException)
        { return PeerRevokeNotice.Failed; }
    }

    // A directory read is about to be sent for this pairing: its ticket, and the check timer reset.
    private long BeginPairingObservation(Guid brokerId)
    {
        lock (gate)
        {
            lastPairingCheck[brokerId] = clock.GetTimestamp();
            return ++pairingTicket;
        }
    }

    // An authenticated directory read's answer about the pairing it carried: a 403 from the pinned broker means it refused this
    // pairing's access (not that it revoked anything); a valid directory for the pinned broker means it accepts it. Ignored once
    // that generation has ended here, and when a newer read of the same broker was already applied.
    private void ObservePairingAnswer(PeerTrust peer, BrokerStore.PeerAuthorization authorization, long ticket, bool refused)
    {
        lock (gate)
        {
            if (!store.IsPeerAuthorized(authorization)) return;
            if (appliedPairingTicket.TryGetValue(peer.BrokerId, out long applied) && applied >= ticket) return;
            appliedPairingTicket[peer.BrokerId] = ticket;
            if (!refused) { refusedNotices.Remove(peer.BrokerId); return; }
            if (refusedNotices.TryGetValue(peer.BrokerId, out var known) && known.Authorization == authorization) return;
            refusedNotices[peer.BrokerId] = (new(peer.BrokerId, peer.Name, peer.CertificateSha256, PairingNoticeView.RefusedByPeer, Now,
                BrokerStore.PairingToken(authorization)), authorization);
        }
    }

    public IReadOnlyList<PeerPairingNotice> PairingNotices
    {
        get
        {
            lock (gate)
            {
                TrimPairingNotices();
                return SelectPairingNotices(refusedNotices.Values.Select(r => r.Notice), revokedNotices.Values, MaximumPairingNotices);
            }
        }
    }

    // r5 (Codex L's finding 2): a current refusal is never hidden behind past revokes. Refusals first (at most one per saved
    // pairing), then the newest revokes, at most limit in all, shown oldest first. The control pipe and the pane keep the same
    // order of priority.
    internal static PeerPairingNotice[] SelectPairingNotices(IEnumerable<PeerPairingNotice> refused, IEnumerable<PeerPairingNotice> revoked, int limit)
    {
        var kept = refused.OrderByDescending(n => n.AtUtc).Take(limit).ToList();
        kept.AddRange(revoked.OrderByDescending(n => n.AtUtc).Take(limit - kept.Count));
        return kept.OrderBy(n => n.AtUtc).ThenBy(n => n.BrokerId).ToArray();
    }

    // Under gate. A notice about a broker paired again is dropped by FinalizePair.
    private void TrimPairingNotices()
    {
        DateTimeOffset cutoff = Now - RevokedNoticeLifetime;
        foreach (var old in revokedNotices.Where(n => n.Value.AtUtc < cutoff).Select(n => n.Key).ToArray()) revokedNotices.Remove(old);
        while (revokedNotices.Count > MaximumPairingNotices) revokedNotices.Remove(revokedNotices.MinBy(n => n.Value.AtUtc).Key);
        foreach (var ended in refusedNotices.Where(n => !store.IsPeerAuthorized(n.Value.Authorization)).Select(n => n.Key).ToArray())
            refusedNotices.Remove(ended);
    }

    // Under gate.
    private void ForgetPairingNotices(Guid brokerId) { revokedNotices.Remove(brokerId); refusedNotices.Remove(brokerId); }

    // Its own loop whenever LAN is on, so a manual pairing with discovery off and a broker whose endpoint never changes are
    // checked too (J's finding 4). Best effort: each pass reads at most four saved brokers whose last read started at least
    // PairingCheckInterval ago, the longest-unchecked first, so 32 saved brokers take eight passes. The interval governs only
    // this background loop: a directory read anything else asks for (a refresh, a send) always runs, and because its start
    // resets that broker's timer (BeginPairingObservation), the loop then skips the broker for an interval instead of
    // repeating the read.
    private void StartPairingChecks(CancellationToken token)
    {
        pairingCheckStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        pairingChecks = PairingCheckLoopAsync(pairingCheckStop.Token);
    }

    private async Task PairingCheckLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(PairingCheckPass, token);
                try { await CheckPairingsAsync(token); }
                catch (Exception error) when (error is IOException or InvalidDataException or ObjectDisposedException or BrokerException) { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    // r5d (independent review): idempotent. The source and the loop are taken and cleared before the cancel, so a second stop
    // (a second dispose of the federation) finds nothing to stop, never a disposed source to cancel.
    private async Task StopPairingChecksAsync()
    {
        CancellationTokenSource? stopping = Interlocked.Exchange(ref pairingCheckStop, null);
        Task? running = Interlocked.Exchange(ref pairingChecks, null);
        if (stopping is null) return;
        stopping.Cancel();
        try { if (running is not null) await running; }
        finally { stopping.Dispose(); }
    }

    internal async Task CheckPairingsAsync(CancellationToken token)
    {
        if (!options.EnableLan) return;
        PeerTrust[] due;
        lock (gate)
        {
            long now = clock.GetTimestamp();
            var peers = store.Peers();
            foreach (var gone in lastPairingCheck.Keys.Where(id => peers.All(p => p.BrokerId != id)).ToArray())
            { lastPairingCheck.Remove(gone); appliedPairingTicket.Remove(gone); }
            due = peers.Select(peer => (Peer: peer, At: lastPairingCheck.TryGetValue(peer.BrokerId, out long at) ? at : (long?)null))
                .Where(p => p.At is null || clock.GetElapsedTime(p.At.Value, now) >= PairingCheckInterval)
                .OrderBy(p => p.At ?? long.MinValue).ThenBy(p => p.Peer.BrokerId)
                .Take(PairingChecksPerPass).Select(p => p.Peer).ToArray();
        }
        if (due.Length == 0) return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await Parallel.ForEachAsync(due, new ParallelOptions { MaxDegreeOfParallelism = PairingChecksPerPass, CancellationToken = budget.Token },
                async (peer, stop) =>
                {
                    try
                    {
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        deadline.CancelAfter(TimeSpan.FromSeconds(3));
                        await GetDirectoryAsync(peer, deadline.Token);
                    }
                    catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                        HttpRequestException or JsonException or BrokerException or OperationCanceledException)
                    { stop.ThrowIfCancellationRequested(); }
                });
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested) { }
        token.ThrowIfCancellationRequested();
    }
}
