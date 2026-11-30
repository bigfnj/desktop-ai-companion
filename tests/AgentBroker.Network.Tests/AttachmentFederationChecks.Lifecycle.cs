using AgentBroker.Core;
using AgentBroker.Worker.Attachments;
using AgentBroker.Worker.Federation;
using AgentBroker.Worker.Security;

internal static partial class AttachmentFederationChecks
{
    // The ownership checks drive task completion directly. The active-cancellation check uses two paired loopback nodes
    // and a bounded wait for the file request.
    internal static async Task RunLifecycleAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        using var parent = new CancellationTokenSource();
        using var shared = CancellationTokenSource.CreateLinkedTokenSource(parent.Token);
        var completed = new PeerFederation.PullState(Guid.NewGuid(), "completed", shared);
        int releases = 0;
        void Released() => Interlocked.Increment(ref releases);
        completed.DisposeWhenDone(Released);
        completed.DisposeWhenDone(Released);
        check(releases == 1 && IsDisposed(shared),
            "ATTACHMENT_SHARED_SOURCE_DISPOSED_ONCE: two owners retiring a completed pull release its linked source once");

        bool abandoned = true;
        try { completed.RequestCancellation(); }
        catch (ObjectDisposedException) { abandoned = false; }
        check(abandoned,
            "ATTACHMENT_ABANDON_DISPOSED_SOURCE: cancellation after another owner retired the pull returns normally");

        using var activeSource = CancellationTokenSource.CreateLinkedTokenSource(parent.Token);
        var finished = new TaskCompletionSource<PeerFederation.PullOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = new PeerFederation.PullState(Guid.NewGuid(), "active", activeSource) { Task = finished.Task };
        active.DisposeWhenDone(() => retired.SetResult());
        bool retained = !IsDisposed(activeSource) && !retired.Task.IsCompleted;
        finished.SetResult(PeerFederation.PullOutcome.Transient);
        await retired.Task.WaitAsync(TimeSpan.FromSeconds(10));
        check(retained && IsDisposed(activeSource),
            "ATTACHMENT_SOURCE_LIVES_THROUGH_PULL: the linked source stays usable until its task finishes and is then disposed");
        await AbandonActivePullAsync(scratch, identity, check);
        await FinishOwnershipAsync(scratch, identity, check);
        await RefusalDuringRecountAsync(scratch, identity, check);
    }

    private static async Task AbandonActivePullAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var (sender, recipient) = await PairedAsync(scratch, "cancel-active", new TestClock(), identity);
        await using (sender)
        await using (recipient)
        {
            var message = SendAttached(sender, sender.Register("sender"), recipient.Register("recipient"),
                Source(scratch, "cancel-active", "file.txt", "synthetic"u8.ToArray()));
            var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            recipient.Federation.AttachmentHandler = inner => new PendingFileRequest(inner, started, release.Task);
            var forward = Submit(sender, recipient, message);
            try
            {
                var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
                bool active = !token.IsCancellationRequested;
                recipient.Federation.Abandon((sender.Store.BrokerId, message.Id), recipient.Attachments!);
                check(active && token.IsCancellationRequested,
                    "ATTACHMENT_ABANDON_CANCELS_ACTIVE_PULL: Abandon cancels the outstanding file request for the registered pull");
            }
            finally
            {
                release.TrySetResult();
                await forward;
            }
        }
    }

    private static async Task RefusalDuringRecountAsync(string scratch, Func<string, Guid, BrokerIdentity> identity, Action<bool, string> check)
    {
        var (sender, recipient) = await PairedAsync(scratch, "refusal-recount", new TestClock(), identity);
        await using (sender)
        await using (recipient)
        {
            var message = SendAttached(sender, sender.Register("sender"), recipient.Register("recipient"),
                Source(scratch, "refusal-recount", "first.txt", [1]), Source(scratch, "refusal-recount", "second.txt", [2]));
            File.Delete(Path.Combine(sender.Attachments!.OutboxFolder(message.Id), "1-second.txt"));
            var files = recipient.Attachments!;
            string folder = Folder(recipient, sender, message.Id);
            bool partialReceived = false;
            files.BeforeDeleteFolder = () =>
            {
                partialReceived = File.Exists(Path.Combine(folder, "0-first.txt"));
                files.RecountFault = () => new IOException("Synthetic usage read failure after refusal.");
            };
            string answer = await Submit(sender, recipient, message);
            files.BeforeDeleteFolder = null;
            bool removed = !Directory.Exists(folder);
            bool warned = files.View().QuarantineUnavailable == true;
            Guid probe = Guid.NewGuid();
            bool deferred = files.Reserve(sender.Store.BrokerId, probe, 1) == ReserveResult.Defer;
            files.RecountFault = null;
            files.Sweep();
            bool recovered = files.Reserve(sender.Store.BrokerId, probe, 1) == ReserveResult.Reserved;
            files.Release(sender.Store.BrokerId, probe);
            var view = files.View();
            check(partialReceived && answer == AttachmentCodes.Unavailable && removed && warned && deferred &&
                recovered && view.QuarantineUnavailable != true && view.InboxBytes == 0,
                "ATTACHMENT_REFUSAL_RECOUNT: a missing staged file keeps its refusal while a failed usage scan warns and recovers");
        }
    }

    private sealed class PendingFileRequest(HttpMessageHandler inner, TaskCompletionSource<CancellationToken> started, Task release)
        : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            started.TrySetResult(token);
            await release.WaitAsync(token);
            return new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable);
        }
    }

    private static bool IsDisposed(CancellationTokenSource source)
    {
        try { _ = source.Token; return false; }
        catch (ObjectDisposedException) { return true; }
    }
}
