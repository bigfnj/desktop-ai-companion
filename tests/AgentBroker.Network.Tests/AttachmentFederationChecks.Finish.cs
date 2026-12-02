using System.Security.Cryptography;
using System.Text;
using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Attachments;
using AgentBroker.Worker.Federation;
using AgentBroker.Worker.Security;

internal static partial class AttachmentFederationChecks
{
    // Two completed in-memory states and a one-byte ordinary attachment. This fixture never starts a listener or sends a forward.
    internal static async Task FinishOwnershipAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        string root = Path.Combine(scratch, "finish-ownership");
        using var store = new BrokerStore(Path.Combine(root, "store"));
        using var certificate = identity(root, store.BrokerId);
        await using var federation = new PeerFederation(store, certificate, new WorkerOptions(root, "Finish fixture"), enableDiscovery: false);
        var files = new AttachmentStore(root, store, true, limits: new AttachmentLimits(PerPeerAdmittedBytes: 3, PerPeerInFlightBytes: 2));
        var key = (Peer: Guid.NewGuid(), Message: Guid.NewGuid());
        byte[] content = [42];
        var entry = new AttachmentEntry(0, "fixture.txt", content.Length, Convert.ToHexStringLower(SHA256.HashData(content)));
        string envelope = AttachmentEnvelope.Compose("fixture", [entry]);
        string textSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(envelope)));
        using var lifetime = new CancellationTokenSource();
        using var originalSource = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var original = federation.TrackNewPull(key, textSha256, originalSource);
        federation.Drop(key, original, files);
        using var nextSource = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var current = federation.TrackNewPull(key, textSha256, nextSource);
        files.PublishVerified(key.Peer, key.Message, entry, content, envelope);
        check(files.Reserve(key.Peer, key.Message, 2) == ReserveResult.Reserved && IsDisposed(originalSource) &&
            !IsDisposed(nextSource) && federation.AttachmentLinkedSourcesLive == 1,
            "ATTACHMENT_FINISH_FIXTURE: the retired source is closed and the replacement owns one source and its reservation");

        federation.Finish(key, original, files);
        check(federation.AttachmentPullStateCount == 1 && !IsDisposed(nextSource) && federation.AttachmentLinkedSourcesLive == 1,
            "ATTACHMENT_FINISH_CURRENT: completing an earlier state preserves the current state and its linked source");
        check(federation.AttachmentDeferralCount == 1,
            "ATTACHMENT_FINISH_DEFERRAL: the current pull retains its first deferral");
        check(files.Reserve(key.Peer, Guid.NewGuid(), 1) == ReserveResult.Defer,
            "ATTACHMENT_FINISH_RESERVATION: the current pull retains its two-byte reservation");
        check(files.Reserve(key.Peer, Guid.NewGuid(), 3) == ReserveResult.RefuseFull,
            "ATTACHMENT_FINISH_ADMISSION: the received byte already counts as admitted while its replacement is still tracked");

        bool dropped = true;
        try { federation.Drop(key, original, files); }
        catch (InvalidOperationException) { dropped = false; }
        check(dropped && files.Reserve(key.Peer, Guid.NewGuid(), 1) == ReserveResult.Defer && federation.AttachmentPullStateCount == 1,
            "ATTACHMENT_DROP_REPLACEMENT: a late drop preserves the current transfer and reservation");
        federation.RecordPullCompletion(key, original, files);
        check(files.Reserve(key.Peer, Guid.NewGuid(), 1) == ReserveResult.Defer && federation.AttachmentPullStateCount == 1,
            "ATTACHMENT_COMPLETION_REPLACEMENT: a retired task ending cannot release a later transfer's reservation");

        federation.Finish(key, current, files);
        check(federation.AttachmentPullStateCount == 0 && federation.AttachmentDeferralCount == 0 &&
            federation.AttachmentLinkedSourcesLive == 0 && IsDisposed(nextSource),
            "ATTACHMENT_FINISH_OWNER: the current completion retires its transfer, deferral and linked source");
        bool reservedAfterSuccessor = files.Reserve(key.Peer, key.Message, 2) == ReserveResult.Reserved;
        federation.Finish(key, original, files);
        check(reservedAfterSuccessor && files.Reserve(key.Peer, Guid.NewGuid(), 1) == ReserveResult.Defer &&
            federation.AttachmentPullStateCount == 0 && federation.AttachmentLinkedSourcesLive == 0,
            "ATTACHMENT_FINISH_AFTER_SUCCESSOR: a predecessor completing last cannot refund a later reservation");
        files.Release(key.Peer, key.Message);
        Guid fresh = Guid.NewGuid();
        check(files.Reserve(key.Peer, fresh, 2) == ReserveResult.Reserved,
            "ATTACHMENT_FINISH_RELEASE: the current completion frees the reservation for another ordinary transfer");
        using var freshSource = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var freshKey = (key.Peer, fresh);
        var next = federation.TrackNewPull(freshKey, textSha256, freshSource);
        federation.RecordPullCompletion(freshKey, next, files);
        Guid probe = Guid.NewGuid();
        check(federation.AttachmentPullStateCount == 1 && files.Reserve(key.Peer, probe, 2) == ReserveResult.Reserved,
            "ATTACHMENT_COMPLETION_RELEASE: a completed current task frees its reservation while its state awaits admission");
        files.Release(key.Peer, probe);
        federation.Finish(freshKey, next, files);
        federation.Finish(key, current, files);
        check(federation.AttachmentLinkedSourcesLive == 0 && federation.AttachmentDeferralCount == 0,
            "ATTACHMENT_FINISH_REPEAT: a second completion leaves linked-source and deferral counts at zero");

        // Both serial orders of the critical section. Reserve the same key again between calls so
        // a second refund is observable even if removing a missing dictionary key would otherwise be silent.
        foreach (bool dropFirst in new[] { true, false })
        {
            var orderKey = (Peer: key.Peer, Message: Guid.NewGuid());
            using var source = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            var tracked = federation.TrackNewPull(orderKey, textSha256, source);
            bool funded = files.Reserve(orderKey.Peer, orderKey.Message, 2) == ReserveResult.Reserved;
            if (dropFirst) federation.Drop(orderKey, tracked, files); else federation.Finish(orderKey, tracked, files);
            Guid other = Guid.NewGuid();
            bool releasedOnce = files.Reserve(key.Peer, other, 2) == ReserveResult.Reserved;
            files.Release(key.Peer, other);
            bool replaced = files.Reserve(orderKey.Peer, orderKey.Message, 2) == ReserveResult.Reserved;
            if (dropFirst) federation.Finish(orderKey, tracked, files); else federation.Drop(orderKey, tracked, files);
            check(funded && releasedOnce && replaced && files.Reserve(key.Peer, Guid.NewGuid(), 1) == ReserveResult.Defer &&
                IsDisposed(source) && federation.AttachmentLinkedSourcesLive == 0 && federation.AttachmentDeferralCount == 0,
                dropFirst ? "ATTACHMENT_DROP_THEN_FINISH: only the registered retirement releases the reservation" :
                    "ATTACHMENT_FINISH_THEN_DROP: only the registered retirement releases the reservation");
            files.Release(orderKey.Peer, orderKey.Message);
        }

        var raceKey = (Peer: key.Peer, Message: Guid.NewGuid());
        using var racingSource = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var racing = federation.TrackNewPull(raceKey, textSha256, racingSource);
        bool raceFunded = files.Reserve(raceKey.Peer, raceKey.Message, 2) == ReserveResult.Reserved;
        using var start = new ManualResetEventSlim();
        var drop = Task.Run(() => { start.Wait(); federation.Drop(raceKey, racing, files); });
        var finish = Task.Run(() => { start.Wait(); federation.Finish(raceKey, racing, files); });
        start.Set();
        await Task.WhenAll(drop, finish).WaitAsync(TimeSpan.FromSeconds(10));
        Guid following = Guid.NewGuid();
        check(raceFunded && IsDisposed(racingSource) && federation.AttachmentLinkedSourcesLive == 0 &&
            federation.AttachmentPullStateCount == 0 && federation.AttachmentDeferralCount == 0 &&
            files.Reserve(key.Peer, following, 2) == ReserveResult.Reserved,
            "ATTACHMENT_FINISH_AND_DROP: competing retirements leave the one owned source closed and its room available");
        files.Release(key.Peer, following);

        foreach (bool retired in new[] { false, true })
        {
            await using var stopping = new PeerFederation(store, certificate, new WorkerOptions(root, "Pull shutdown fixture"), enableDiscovery: false);
            using var source = new CancellationTokenSource();
            var pendingKey = (key.Peer, Guid.NewGuid());
            var pending = stopping.TrackNewPull(pendingKey, textSha256, source);
            var publication = new TaskCompletionSource<PeerFederation.PullOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending.Task = publication.Task;
            if (retired) stopping.Drop(pendingKey, pending, files);
            var shutdown = stopping.DisposeAsync().AsTask();
            bool waited = !shutdown.IsCompleted;
            publication.SetResult(PeerFederation.PullOutcome.Verified);
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
            check(waited, retired
                ? "ATTACHMENT_SHUTDOWN_RETIRED: federation disposal waits for a retired inbound pull to finish"
                : "ATTACHMENT_SHUTDOWN_CURRENT: federation disposal waits for an active inbound pull to finish");
        }
    }
}
