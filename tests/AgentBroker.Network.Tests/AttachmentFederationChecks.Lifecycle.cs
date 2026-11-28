using AgentBroker.Worker.Federation;

internal static partial class AttachmentFederationChecks
{
    // Exercise the shared state directly so the ordering comes from task completion, independent of network deadlines.
    internal static async Task RunLifecycleAsync(Action<bool, string> check)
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
        var token = activeSource.Token;
        active.DisposeWhenDone(() => retired.SetResult());
        bool retained = !IsDisposed(activeSource) && !retired.Task.IsCompleted;
        active.RequestCancellation();
        bool cancelled = token.IsCancellationRequested;
        finished.SetResult(PeerFederation.PullOutcome.Transient);
        await retired.Task.WaitAsync(TimeSpan.FromSeconds(10));
        check(retained && IsDisposed(activeSource),
            "ATTACHMENT_SOURCE_LIVES_THROUGH_PULL: the linked source stays usable until its task finishes and is then disposed");
        check(cancelled && !parent.IsCancellationRequested,
            "ATTACHMENT_ABANDON_CANCELS_ACTIVE_PULL: an active pull is cancelled without cancelling its parent");
    }

    private static bool IsDisposed(CancellationTokenSource source)
    {
        try { _ = source.Token; return false; }
        catch (ObjectDisposedException) { return true; }
    }
}
