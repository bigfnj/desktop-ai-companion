using AgentBroker.Core;

namespace AgentBroker.Worker.Federation;

public sealed partial class PeerFederation
{
    private const string AmendmentRoute = "federation/amendments/v1";

    private void MapAmendmentEndpoints(WebApplication application)
    {
        MapSubmission("/messages", SenderPrincipal.PairedBroker);
        MapSubmission("/mailbox-only/messages", SenderPrincipal.PairedMailboxOnly);
        application.MapGet("/" + AmendmentRoute + "/receipts/{id:guid}", (HttpContext context, Guid id) =>
            Handle(context, () =>
            {
                Guid caller = RequirePeer(context);
                var receipt = store.PeerReceiptWithText(id, caller, amendment: true);
                return Task.FromResult<IResult>(receipt is null ? Results.NotFound() : Results.Json(receipt, Json));
            }));

        void MapSubmission(string path, SenderPrincipal principal)
        {
            application.MapPost("/" + AmendmentRoute + path, (Func<HttpContext, Task<IResult>>)(context => Handle(context, async () =>
            {
                var caller = RequirePeerAuthorization(context);
                var message = await Read<BrokerMessage>(context, MaximumMessageBodyBytes);
                // Lane attach-pairing R3: the same pairing generation after the body, as on /federation/messages.
                if (RequirePeer(context) != caller.BrokerId) throw new UnauthorizedAccessException();
                Current(caller.Authorization);
                if (!message.AmendsMessageId.HasValue) return Results.BadRequest();
                return await AcceptMessageAsync(context, caller, message, principal);
            })));
        }
    }

    public async Task<MessageReceipt?> SubmitAmendmentAsync(PeerTrust peer, BrokerMessage message, bool mailboxOnly, CancellationToken token)
    {
        string route = AmendmentRoute + (mailboxOnly ? "/mailbox-only/messages" : "/messages");
        try { return await SubmitToRouteAsync(peer, message, route, token); }
        catch (HttpRequestException error) when (RouteAbsent(error)) { return null; }
    }

    public async Task<MessageReceipt?> GetAmendmentReceiptAsync(PeerTrust peer, BrokerMessage expected, CancellationToken token)
    {
        if (!expected.AmendsMessageId.HasValue) throw new InvalidDataException("An amendment reference is required.");
        var receipt = await ReadPeerReceiptAsync(peer, expected.Id, AmendmentRoute + "/receipts/", token);
        if (receipt is not null && receipt.Message != expected) throw new InvalidDataException("Peer amendment receipt differs from the linked message.");
        return receipt;
    }
}
