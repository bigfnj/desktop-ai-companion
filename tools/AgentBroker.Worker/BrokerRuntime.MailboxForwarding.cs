using System.Text.Json;
using AgentBroker.Core;

namespace AgentBroker.Worker;

public sealed partial class BrokerRuntime
{
    private async Task MailboxPeerLoopAsync(CancellationToken stop)
    {
        if (federation is not IMailboxOnlyPeerFederation capable) return;
        while (!stop.IsCancellationRequested)
        {
            await RefreshMailboxPeersAsync(capable, stop);
            await Task.Delay(TimeSpan.FromSeconds(10), stop);
        }
    }

    // One content-free capability probe per paired broker with waiting mail. Probes do not claim a
    // message or hold a delivery loop. An old, offline or unrecognized peer keeps the same receipt.
    internal async Task RefreshMailboxPeersAsync(IMailboxOnlyPeerFederation capable, CancellationToken stop)
    {
        var peers = store.PeersWithWaitingMailboxMail();
        await Parallel.ForEachAsync(peers, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = stop },
            async (peer, cancellation) =>
            {
                if (store.CapturePeerAuthorization(peer) is not { } pairing) return;
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                bool supported = false;
                try { supported = await capable.SupportsMailboxOnlyAsync(peer, deadline.Token).WaitAsync(deadline.Token); }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
                    HttpRequestException or BrokerException or JsonException or OperationCanceledException)
                {
                    cancellation.ThrowIfCancellationRequested();
                }
                store.ObserveMailboxPeer(pairing, supported);
            });
    }
}
