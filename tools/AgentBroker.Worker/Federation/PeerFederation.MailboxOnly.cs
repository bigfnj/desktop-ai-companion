using System.Net;
using AgentBroker.Core;

namespace AgentBroker.Worker.Federation;

public sealed partial class PeerFederation : IMailboxOnlyPeerFederation
{
    // Older brokers have no handlers on this route. Discovery and pairing alone never establish this capability.
    private const string MailboxRoute = "federation/mailbox-only/v1";
    private sealed record MailboxCapability(Guid BrokerId, int MailboxOnlyVersion);

    private void MapMailboxOnlyEndpoints(WebApplication application)
    {
        application.MapGet("/" + MailboxRoute, (Func<HttpContext, Task<IResult>>)((HttpContext context) => Handle(context, () =>
        {
            RequirePeer(context);
            return Task.FromResult<IResult>(Results.Json(new MailboxCapability(store.BrokerId, 1), Json));
        })));
        application.MapPost("/" + MailboxRoute + "/messages", (Func<HttpContext, Task<IResult>>)((HttpContext context) => Handle(context, async () =>
        {
            var caller = RequirePeerAuthorization(context);
            var message = await Read<BrokerMessage>(context, MaximumMessageBodyBytes);
            // Lane attach-pairing R3: the same pairing generation after the body, as on /federation/messages.
            if (RequirePeer(context) != caller.BrokerId) throw new UnauthorizedAccessException();
            Current(caller.Authorization);
            if (message.AmendsMessageId.HasValue) return Results.BadRequest();
            return await AcceptMessageAsync(context, caller, message, SenderPrincipal.PairedMailboxOnly);
        })));

    }

    public async Task<bool> SupportsMailboxOnlyAsync(PeerTrust peer, CancellationToken token)
    {
        var pairing = Current(peer);
        using var client = Client(Advert(peer));
        try
        {
            var capability = await Exchange<MailboxCapability>(client, HttpMethod.Get, MailboxRoute, null, token,
                maximum: 256, authorization: pairing, peerBrokerId: peer.BrokerId);
            Current(pairing);
            return capability.BrokerId == peer.BrokerId && capability.MailboxOnlyVersion == 1;
        }
        catch (HttpRequestException error) when (RouteAbsent(error)) { return false; }
    }

    public async Task<MessageReceipt?> SubmitMailboxOnlyAsync(PeerTrust peer, BrokerMessage message, CancellationToken token)
    {
        var pairing = Current(peer);
        try { return await SubmitToRouteAsync(peer, message, MailboxRoute + "/messages", token); }
        catch (HttpRequestException error) when (RouteAbsent(error))
        {
            // The peer downgraded after its probe. Its ordinary endpoint must never see this submission.
            store.ObserveMailboxPeer(pairing, false);
            return null;
        }
    }

    private static bool RouteAbsent(HttpRequestException error) =>
        error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed;
}
