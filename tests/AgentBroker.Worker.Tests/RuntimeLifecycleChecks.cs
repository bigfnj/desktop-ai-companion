using System.Collections.Concurrent;
using System.Diagnostics;
using AgentBroker.CodexDesktopAdapter;
using AgentBroker.Core;
using AgentBroker.Worker;
using AgentBroker.Worker.Adapters;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

internal static partial class RuntimeLifecycleChecks
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        await AdapterSafetyChecks.RunAsync(check);
        using var scratchOwner = OwnedScratch.Create("runtime");
        string scratch = scratchOwner.Root;
        using (var store = new BrokerStore(Path.Combine(scratch, "directory")))
        {
            for (int i = 0; i < 8; i++)
                store.AuthorizePeer(new(Guid.NewGuid(), "Synthetic peer " + i, "https://127.0.0.1:" + (15000 + i), new string('A', 64), DateTimeOffset.UtcNow));
            var peers = store.Peers();
            await using var federation = new SlowDirectoryFederation(peers[0].BrokerId);
            await using var runtime = new BrokerRuntime(store, federation, []);
            var local = runtime.RegisterPollingAgent(Guid.NewGuid(), Guid.NewGuid(), "Synthetic local", false);
            var elapsed = Stopwatch.StartNew();
            var directory = await Within(runtime.DirectoryAsync(false, default), "RUNTIME_DIRECTORY_BUDGET");
            elapsed.Stop();
            check(elapsed.Elapsed < TimeSpan.FromSeconds(8), "all peer directories share one bounded five-second budget despite transports ignoring cancellation");
            check(directory.Any(s => s.Address == local.Address) && directory.Count == 2 &&
                directory.Any(s => s.Address.BrokerId == peers[0].BrokerId), "directory budget returns local and completed live peer sessions without waiting for unavailable peers");
            check(federation.PeakConcurrent is > 1 and <= 4, "peer directory lookups run concurrently with a fixed limit of four");
            check(federation.Calls < peers.Count, "global directory deadline stops starting additional unavailable peer lookups");
            int beforePeerList = federation.Calls;
            var ownDirectory = await runtime.DirectoryAsync(true, default);
            check(ownDirectory.Count == 1 && federation.Calls == beforePeerList, "peer-facing directory never performs transitive peer discovery");
            using var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            try { await Within(runtime.DirectoryAsync(false, cancelled.Token), "RUNTIME_DIRECTORY_CANCELLATION"); throw new InvalidOperationException("Caller cancellation was swallowed."); }
            catch (OperationCanceledException) { check(true, "directory caller cancellation remains observable instead of returning a success-shaped partial result"); }
            string published = System.Text.Json.JsonSerializer.Serialize(directory);
            // Lane 1108-f (N-audit-1106-333): each abandoned lookup now completes late with a session its own peer could list
            // (it used to complete with an empty directory for Guid.Empty, so a late publication had nothing to add and a
            // mutant appending abandoned lookups' sessions to the returned list stayed green). The witness proves the late
            // answers would pass the listing's own shape policy.
            // Lane 1108-f review (Codex 010): the fake completes abandoned lookups on this thread, so a continuation that runs
            // as a lookup completes, a late writer the runtime attached included, has finished before ReleasePending returns,
            // however long it holds after the completion. heldWriter is such a writer, held 300 ms after its lookup completed.
            var heldWriter = federation.HoldAfterCompletion(TimeSpan.FromMilliseconds(300));
            var released = federation.ReleasePending();
            check(released.Count > 0 && released.All(late => AgentBroker.Worker.Federation.PeerDirectoryPolicy.HasValidShape(late, late.BrokerId,
                    AgentBroker.Worker.Federation.PeerDirectoryPolicy.ListingMaximumSessions) && late.Sessions.Count == 1 &&
                    late.Sessions[0].Address.BrokerId == late.BrokerId && !late.Sessions[0].IsPrivate && late.Sessions[0].LeaseUntil > DateTimeOffset.UtcNow),
                "RUNTIME_DIRECTORY_LATE_WITNESS: every abandoned lookup completes late with a live public session of its own peer");
            check(await federation.DrainAsync(), SlowDirectoryFederation.WaitActive);
            check(heldWriter.IsCompletedSuccessfully && heldWriter.Result,
                "RUNTIME_DIRECTORY_DRAIN_JOINS_HELD_WRITER: a late writer still running 300 ms after its lookup completed has finished before the directory is compared");
            check(System.Text.Json.JsonSerializer.Serialize(directory) == published,
                "RUNTIME_DIRECTORY_LATE_IMMUTABLE: late peer completions do not alter the already published directory");
            federation.UnavailablePeersReturnEmpty = true;
            federation.OnReady = peer => store.RevokePeer(peer.BrokerId);
            var revoked = await runtime.DirectoryAsync(false, default);
            check(revoked.Count == 1 && revoked[0].Address == local.Address,
                "a peer revoked during directory lookup cannot publish a late session listing");
        }
        using (var store = new BrokerStore(Path.Combine(scratch, "shutdown")))
        {
            await using var federation = new SlowDirectoryFederation(Guid.Empty);
            // Since lane broker-next (P3-7) a discovery failure no longer faults the loop (RUNTIME_ADAPTER_FAILURE_RECORDED
            // below), and since lane broker-162 (N-broker-161-02) neither does a delivery's: the adapter lists a session, its
            // submission throws, and the message settles. The shutdown faults injected here are therefore both adapters'.
            var failing = new LifecycleAdapter("faulting", failDispose: true, listSession: true);
            var second = new LifecycleAdapter("second", failDispose: true);
            var runtime = new BrokerRuntime(store, federation, [failing, second]);
            runtime.Start(default);
            var started = Stopwatch.StartNew();
            while (failing.Address is null || !store.Directory().Any(session => session.Address == failing.Address))
            {
                if (started.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("The faulting adapter's session was never listed.");
                await Task.Delay(20);
            }
            var poller = runtime.RegisterPollingAgent(Guid.NewGuid(), Guid.NewGuid(), "Synthetic lifecycle sender", false);
            BrokerMessage Delivery(string text) => new(Guid.NewGuid(), Guid.NewGuid(), null, poller.Address, failing.Address!,
                text, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5));
            var faulted = Delivery("Synthetic lifecycle delivery.");
            var behind = Delivery("Synthetic lifecycle delivery behind it.");
            store.Accept(faulted, store.BrokerId);
            store.Accept(behind, store.BrokerId);
            // The second message to the same recipient is claimed only once the first has settled (per-pair order).
            while (Volatile.Read(ref failing.Submissions) < 2 && started.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(20);
            var settled = store.FindReceipt(faulted.Id);
            check(settled is { Status: MessageStatus.Uncertain, Reason: "submission_failed" } && Volatile.Read(ref failing.Submissions) >= 2,
                "RUNTIME_DELIVERY_FAULT_SETTLES: an unexpected submission failure settles that message Uncertain and the next one to the recipient still goes (" +
                settled?.Status + " " + settled?.Reason + ", " + Volatile.Read(ref failing.Submissions) + " submissions)");
            try { await runtime.DisposeAsync(); throw new InvalidOperationException("Injected lifecycle faults were lost."); }
            catch (AggregateException error)
            {
                check(error.InnerExceptions.Count == 2, "runtime preserves every adapter shutdown failure after attempting cleanup");
            }
            check(failing.DisposeCalls == 1 && second.DisposeCalls == 1, "a first-adapter disposal failure cannot skip remaining native adapter cleanup");
            try { await runtime.DisposeAsync(); }
            catch (AggregateException) { }
            check(failing.DisposeCalls == 1 && second.DisposeCalls == 1, "repeated runtime disposal shares the original cleanup task and never disposes adapters twice");
        }
        await IndependentAdapterLoopsAsync(check, scratch);
        await AdapterFailureRecordedAsync(check, scratch);
        await LoopRestartAsync(check, scratch);
        await LoopShutdownAsync(check, scratch);
        await SlowCodexRowAsync(check);
        await CodexReconnectAsync(check);
        await CodexReconnectBetweenPassesAsync(check);
        await CodexSlowOrderReconnectAsync(check);
        await CodexConnectionReuseAsync(check);
        await CodexSubmitFailureReconnectAsync(check);
        await PeerAnswerInvalidAsync(check, scratch);
        SessionPreferenceLimit(check, scratch);
        await SessionPreferenceWiringAsync(check, scratch);
        await DiscoveryCadenceChecksAsync(check);
    }

    // Trace-free cadence regressions: use ordinary provider/store/runtime seams only.
    private static async Task DiscoveryCadenceChecksAsync(Action<bool, string> check)
    {
        using (var scratch = OwnedScratch.Create("runtime-cadence-consumed"))
        {
            var clock = new CadenceClock();
            var owner = new CadenceOwner();
            var interval = TimeSpan.FromSeconds(10);
            DateTimeOffset firstLease = default;
            int successfulReplies = 0, syntheticCancellationReplies = 0;
            using var store = new BrokerStore(Path.Combine(scratch.Root, "store"), clock: clock);
            var address = new SessionAddress(store.BrokerId, CadenceSessionId, owner.Binding.NativeSessionIncarnation);
            bool firstPublicationObserved = false;
            owner.Query = _ =>
            {
                int query = Volatile.Read(ref owner.Queries);
                if (query <= 2) clock.Advance(interval);
                if (query == 1) firstLease = clock.GetUtcNow().AddSeconds(30);
                if (query == 2)
                {
                    Interlocked.Increment(ref syntheticCancellationReplies);
                    // Deliberately synthetic: this is not proof that a real deadline elapsed.
                    return Task.FromException<DesktopOwnerBinding?>(new OperationCanceledException("Synthetic cadence cancellation."));
                }
                // Expire the first proof so the final predicate must observe the new publication.
                if (query == 3) clock.Advance(TimeSpan.FromSeconds(21));
                Interlocked.Increment(ref successfulReplies);
                return Task.FromResult<DesktopOwnerBinding?>(owner.Binding);
            };
            var provider = CadenceProvider(owner, async token =>
            {
                // This callback begins only after the preceding pass has completed publication.
                if (Volatile.Read(ref owner.Queries) == 1)
                    firstPublicationObserved = store.Directory().Any(item => item.Address == address && item.LeaseUntil == firstLease) &&
                        store.IsAddressable(address) && store.IsVerifiedNativeSession(address);
                // A fourth pass suspends, including under the no-pause control.
                if (Volatile.Read(ref owner.Queries) >= 3) await Task.Delay(Timeout.Infinite, token);
                return [CadenceRow(clock)];
            });
            var adapter = new CodexNativeAdapter(provider, enableDelivery: true, clock: clock);
            await using var runtime = new BrokerRuntime(store, new SlowDirectoryFederation(Guid.Empty), [adapter], clock: clock)
            { DiscoveryInterval = interval };
            runtime.Start(default);
            bool renewed = false;
            using (var bound = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
            {
                try
                {
                    while (!renewed)
                    {
                        var row = store.Directory().SingleOrDefault(item => item.Address == address);
                        renewed = firstPublicationObserved && Volatile.Read(ref owner.Queries) == 3 && Volatile.Read(ref successfulReplies) == 2 &&
                            Volatile.Read(ref syntheticCancellationReplies) == 1 && clock.GetUtcNow() > firstLease &&
                            row is not null && row.LeaseUntil > firstLease &&
                            store.IsAddressable(address) && store.IsVerifiedNativeSession(address);
                        if (!renewed) await Task.Delay(5, bound.Token);
                    }
                }
                catch (OperationCanceledException) when (bound.IsCancellationRequested) { }
            }
            var current = store.Directory().SingleOrDefault(item => item.Address.SessionId == CadenceSessionId);
            check(renewed && firstPublicationObserved && current is not null && current.Address == address &&
                current.LeaseUntil == clock.GetUtcNow().AddSeconds(30) &&
                Volatile.Read(ref successfulReplies) == 2 && Volatile.Read(ref syntheticCancellationReplies) == 1 && owner.Submits == 0,
                "NATIVE_DISCOVERY_CONSUMED_INTERVAL_RENEWS: actual runtime promptly retries consumed success and synthetic cancellation passes, renewing the same exact native tuple and expired proof within a four-second bound");
        }
        await FastDiscoveryCadenceChecksAsync(check);
        await YieldDiscoveryCadenceChecksAsync(check);
        await PostConsumedFastCadenceChecksAsync(check);
        await AdditionalYieldCadenceChecksAsync(check, TimeSpan.FromSeconds(11),
            "NATIVE_DISCOVERY_NEGATIVE_PASS_YIELDS: an overdue synchronous pass yields before another observation");
        await AdditionalYieldCadenceChecksAsync(check, TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1),
            "NATIVE_DISCOVERY_SUBMILLISECOND_PASS_YIELDS: a positive sub-millisecond remainder yields instead of synchronously repeating discovery");
        await ReconnectPreparationCadenceChecksAsync(check);
        await ReconnectPreparationCadenceChecksAsync(check, shutdownWhilePreparing: true);
        await ReconnectPreparationLifetimeChecksAsync(check);
        await ReconnectPreparationOutlastedCapChecksAsync(check);
        await ReconnectAdoptTwiceChecksAsync(check);
    }

    private static async Task PostConsumedFastCadenceChecksAsync(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("runtime-cadence-consumed-fast");
        var clock = new CadenceClock(); var owner = new CadenceOwner();
        using var stop = new CancellationTokenSource();
        var interval = TimeSpan.FromMinutes(1);
        owner.Query = _ =>
        {
            if (Volatile.Read(ref owner.Queries) == 1) clock.Advance(interval + TimeSpan.FromSeconds(1));
            return Task.FromResult<DesktopOwnerBinding?>(owner.Binding);
        };
        int observations = 0;
        var provider = CadenceProvider(owner, _ =>
        {
            if (Interlocked.Increment(ref observations) > 2) stop.Cancel();
            return Task.FromResult<IReadOnlyList<DesktopDirectorySession>>([CadenceRow(clock)]);
        });
        var adapter = new CodexNativeAdapter(provider, enableDelivery: true, clock: clock);
        using var store = new BrokerStore(Path.Combine(scratch.Root, "store"), clock: clock);
        var runtime = new BrokerRuntime(store, new SlowDirectoryFederation(Guid.Empty), [adapter], clock: clock)
        { DiscoveryInterval = interval };
        var context = new CadenceStartContext(); var previous = SynchronizationContext.Current;
        bool paused = false, unrelatedReadyRan = false;
        var address = new SessionAddress(store.BrokerId, CadenceSessionId, owner.Binding.NativeSessionIncarnation);
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            context.Post(_ => unrelatedReadyRan = true, null);
            runtime.Start(stop.Token);
            bool drained = context.DrainReady(64);
            paused = drained && unrelatedReadyRan && observations == 2 && owner.Queries == 2 &&
                !stop.IsCancellationRequested && store.IsAddressable(address) && store.IsVerifiedNativeSession(address);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            stop.Cancel(); context.Release();
            await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        check(paused && owner.Submits == 0,
            "NATIVE_DISCOVERY_POST_CONSUMED_FAST_PASS_PAUSES: after a consumed pass, a later fast pass measures its own interval and pauses before the third-observation escape");
    }

    private static async Task AdditionalYieldCadenceChecksAsync(Action<bool, string> check, TimeSpan consumed, string label)
    {
        using var scratch = OwnedScratch.Create("runtime-cadence-yield-edge");
        var clock = new CadenceClock(); var owner = new CadenceOwner();
        using var stop = new CancellationTokenSource();
        owner.Query = _ => { clock.Advance(consumed); return Task.FromResult<DesktopOwnerBinding?>(owner.Binding); };
        int observations = 0;
        var provider = CadenceProvider(owner, _ =>
        {
            if (Interlocked.Increment(ref observations) > 1) stop.Cancel();
            return Task.FromResult<IReadOnlyList<DesktopDirectorySession>>([CadenceRow(clock)]);
        });
        var adapter = new CodexNativeAdapter(provider, enableDelivery: true, clock: clock);
        using var store = new BrokerStore(Path.Combine(scratch.Root, "store"), clock: clock);
        var runtime = new BrokerRuntime(store, new SlowDirectoryFederation(Guid.Empty), [adapter], clock: clock);
        var address = new SessionAddress(store.BrokerId, CadenceSessionId, owner.Binding.NativeSessionIncarnation);
        var context = new CadenceStartContext(); var previous = SynchronizationContext.Current;
        bool yielded = false;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            runtime.Start(stop.Token);
            yielded = observations == 1 && context.QueuedCount > 0 &&
                store.IsAddressable(address) && store.IsVerifiedNativeSession(address);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            stop.Cancel(); context.Release();
            await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        check(yielded && owner.Queries == 1 && owner.Submits == 0, label);
    }

    // Every member forwards to the actual provider, including interface defaults. This observes the
    // adapter-to-discovery-provider boundary without implementing reconnect waiting or adoption itself.
    private sealed class PreparationDiscoveryProvider(ICodexNativeProvider inner, Func<bool> retired) : ICodexNativeProvider
    {
        internal readonly TaskCompletionSource ReconnectPreparationWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TimeSpan? ReconnectMaximumWait;
        internal long ReconnectPreparationStarted;
        internal int ReconnectPreparations;
        public bool NativeIdleGuard => inner.NativeIdleGuard;
        public bool VerificationPending => inner.VerificationPending;
        public IReadOnlyList<AdapterDiscoveryDiagnostic> DiscoveryDiagnostics => inner.DiscoveryDiagnostics;
        public void CompleteDiscovery(bool updateTolerantDelivery) => inner.CompleteDiscovery(updateTolerantDelivery);
        public bool IsDeliveryAuthorized(DesktopOwnerBinding binding) => inner.IsDeliveryAuthorized(binding);
        public CodexDeliveryAuthority Authorize(DesktopOwnerBinding binding) => inner.Authorize(binding);
        public Task PrepareDiscoveryAsync(TimeSpan maximumWait, CancellationToken stop)
        {
            bool reconnect = retired();
            if (reconnect)
            {
                Interlocked.Increment(ref ReconnectPreparations);
                ReconnectMaximumWait = maximumWait;
                Interlocked.CompareExchange(ref ReconnectPreparationStarted, Stopwatch.GetTimestamp(), 0);
            }
            var preparation = inner.PrepareDiscoveryAsync(maximumWait, stop);
            if (reconnect && !preparation.IsCompleted) ReconnectPreparationWaiting.TrySetResult();
            return preparation;
        }
        public Task<IReadOnlyList<DesktopDirectorySession>> ObserveAsync(CancellationToken token) => inner.ObserveAsync(token);
        public Task PrepareDeliveryAsync(CancellationToken token) => inner.PrepareDeliveryAsync(token);
        public bool VerifiesDeliveryAtSubmission => inner.VerifiesDeliveryAtSubmission;
        public Task<DesktopOwnerBinding?> ResolveOwnerAsync(Guid conversationId, CancellationToken token)
            => inner.ResolveOwnerAsync(conversationId, token);
        public Task<DesktopSubmissionResult> SubmitAsync(DesktopOwnerBinding binding, Guid messageId, string text, CancellationToken token)
            => inner.SubmitAsync(binding, messageId, text, token);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    // Records the real adapter's operation boundary; it never implements preparation or reconnect adoption itself.
    private sealed class PreparationRecordingAdapter(CodexNativeAdapter inner, Func<bool> retired) : ILocalAgentAdapter
    {
        internal readonly TaskCompletionSource PreparationEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource DiscoveryEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource DiscoveryCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TimeSpan? PreparationMaximumWait;
        internal int PreparedDiscoveries, FirstPreparedDiscoveryCancelled;
        internal IReadOnlyList<BrokerSession>? FirstPreparedSessions;
        public string Id => inner.Id;
        public bool DiscoveryCensusComplete => inner.DiscoveryCensusComplete;
        public IReadOnlyList<AdapterDiscoveryDiagnostic> DiscoveryDiagnostics => inner.DiscoveryDiagnostics;
        public Task PrepareDiscoveryAsync(TimeSpan maximumWait, CancellationToken stop)
        {
            if (retired())
            {
                PreparationMaximumWait = maximumWait;
                PreparationEntered.TrySetResult();
            }
            return inner.PrepareDiscoveryAsync(maximumWait, stop);
        }
        public async Task<IReadOnlyList<BrokerSession>> DiscoverAsync(Guid brokerId, CancellationToken token)
        {
            bool firstPrepared = retired() && Interlocked.Increment(ref PreparedDiscoveries) == 1;
            using var cancellation = token.Register(() =>
            {
                if (retired()) DiscoveryCancelled.TrySetResult();
                if (firstPrepared) Interlocked.Exchange(ref FirstPreparedDiscoveryCancelled, 1);
            });
            if (retired()) DiscoveryEntered.TrySetResult();
            var sessions = await inner.DiscoverAsync(brokerId, token);
            if (firstPrepared) Volatile.Write(ref FirstPreparedSessions, sessions);
            return sessions;
        }
        public Task<AdapterResult> SubmitAsync(BrokerMessage message, CancellationToken token) => inner.SubmitAsync(message, token);
        public Task<AdapterResult> SubmitAsync(BrokerMessage message, PeerSenderInfo? sender, CancellationToken token)
            => ((ILocalAgentAdapter)inner).SubmitAsync(message, sender, token);
        public SessionAddress? FindSessionByProcess(int processId, ulong startFileTime)
            => ((ILocalAgentAdapter)inner).FindSessionByProcess(processId, startFileTime);
        public EngineBinding? EngineBindingOf(SessionAddress address) => inner.EngineBindingOf(address);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
    private sealed class PreparationOwner(Guid healthy, Guid slow, Guid owner, Guid incarnation) : ICodexOwnerConnection
    {
        internal int Queries, Disposals, Submits;
        internal bool HangSlow, FailHealthy;
        internal TimeSpan HealthyDelay;
        internal Action? SlowCancelled;
        internal readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool NativeIdleGuard => true;
        internal DesktopOwnerBinding Binding => new(healthy, owner, incarnation, 12345, 134000000000000000, true)
            { RouterTrust = DesktopRouterTrust.ExactPinned };
        public async Task<DesktopOwnerBinding?> DiscoverAsync(Guid conversationId, CancellationToken token)
        {
            Interlocked.Increment(ref Queries);
            if (conversationId == healthy)
            {
                if (FailHealthy) throw new IOException("Synthetic preparation lookup failure.");
                token.ThrowIfCancellationRequested();
                if (HealthyDelay > TimeSpan.Zero) await Task.Delay(HealthyDelay, token);
                return Binding;
            }
            if (conversationId == slow && HangSlow)
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { SlowCancelled?.Invoke(); throw; }
            }
            return null;
        }
        public Task<DesktopSubmissionResult> SubmitAsync(DesktopOwnerBinding binding, Guid messageId, string text, CancellationToken token)
        { Interlocked.Increment(ref Submits); throw new InvalidOperationException("Preparation checks never submit."); }
        public ValueTask DisposeAsync() { Interlocked.Increment(ref Disposals); Disposed.TrySetResult(); return ValueTask.CompletedTask; }
    }

    private static async Task ReconnectPreparationCadenceChecksAsync(Action<bool, string> check, bool shutdownWhilePreparing = false)
    {
        using var scratch = OwnedScratch.Create("runtime-cadence-preparation");
        var clock = new CadenceClock(); var observationClock = new CadenceObservationClock(clock);
        var healthy = Guid.NewGuid(); var slow = Guid.NewGuid(); var ownerId = Guid.NewGuid(); var incarnation = Guid.NewGuid();
        var first = new PreparationOwner(healthy, slow, ownerId, incarnation) { HangSlow = true };
        // Only the reconnect's healthy query takes time. The first pass remains unchanged.
        var next = new PreparationOwner(healthy, slow, ownerId, incarnation) { HealthyDelay = TimeSpan.FromMilliseconds(100) };
        var interval = TimeSpan.FromSeconds(10);
        first.SlowCancelled = () => clock.Advance(interval);
        int connects = 0;
        var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ICodexOwnerConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        using var probeStop = new CancellationTokenSource();
        var provider = new CodexNativeProvider(true, _ =>
        {
            if (Interlocked.Increment(ref connects) == 1) return Task.FromResult<ICodexOwnerConnection>(first);
            connecting.TrySetResult(); return release.Task;
        }, () => { }, _ => Task.FromResult<IReadOnlyList<DesktopDirectorySession>>(
            [new(healthy, DesktopSessionActivity.Idle, clock.GetUtcNow(), clock.GetUtcNow()),
             new(slow, DesktopSessionActivity.Idle, clock.GetUtcNow(), clock.GetUtcNow())]));
        var discoveryProvider = new PreparationDiscoveryProvider(provider, () => Volatile.Read(ref first.Disposals) > 0);
        int deliveryConnections = 0, deliveryObservations = 0, deliveryVerifications = 0;
        var deliveryProvider = new CodexNativeProvider(true,
            _ => { Interlocked.Increment(ref deliveryConnections); throw new InvalidOperationException("Synthetic unpublished delivery must not connect."); },
            () => { Interlocked.Increment(ref deliveryVerifications); throw new InvalidOperationException("Synthetic unpublished delivery must not verify."); },
            _ => { Interlocked.Increment(ref deliveryObservations); throw new InvalidOperationException("Synthetic delivery must not enumerate."); });
        var inner = new CodexNativeAdapter(discoveryProvider, enableDelivery: true, clock: clock, deliveryProvider: deliveryProvider);
        var adapter = new PreparationRecordingAdapter(inner, () => Volatile.Read(ref first.Disposals) > 0);
        using var store = new BrokerStore(Path.Combine(scratch.Root, "store"), clock: clock);
        var address = new SessionAddress(store.BrokerId, "codex:" + healthy.ToString("D"), first.Binding.NativeSessionIncarnation);
        var firstPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DateTimeOffset firstLease = default;
        var phaseGate = new object();
        observationClock.BeforeUtcNow = () =>
        {
            var row = store.Directory().SingleOrDefault(item => item.Address == address);
            if (row is null || !store.IsVerifiedNativeSession(address)) return;
            lock (phaseGate)
            {
                if (firstLease == default) { firstLease = row.LeaseUntil; firstPublished.TrySetResult(); }
                else if (row.LeaseUntil > firstLease) renewed.TrySetResult();
            }
        };
        var discoveryDeadline = TimeSpan.FromMilliseconds(500);
        var runtime = new BrokerRuntime(store, new SlowDirectoryFederation(Guid.Empty), [adapter], clock: observationClock)
        { DiscoveryInterval = interval, DiscoveryPassDeadline = discoveryDeadline };
        bool complete = false, preparationFirst = false, discoveryPreparationObserved = false;
        bool deliveryUnblocked = false, probeSettled = true;
        bool deadlineWindowObserved = shutdownWhilePreparing;
        TimeSpan preparationElapsed = TimeSpan.Zero;
        Task? disposal = null;
        Task<AdapterResult>? submissionProbe = null;
        string phase = "not_started";
        bool timedOut = false;
        try
        {
            runtime.Start(stop.Token);
            phase = "await_first_publication";
            await firstPublished.Task.WaitAsync(TimeSpan.FromSeconds(4));
            phase = "await_reconnect";
            await connecting.Task.WaitAsync(TimeSpan.FromSeconds(4));
            phase = "await_preparation_or_discovery";
            await Task.WhenAny(adapter.PreparationEntered.Task, adapter.DiscoveryEntered.Task).WaitAsync(TimeSpan.FromSeconds(4));
            preparationFirst = adapter.PreparationEntered.Task.IsCompleted && !adapter.DiscoveryEntered.Task.IsCompleted;
            if (!preparationFirst)
            {
                phase = "await_discovery_cancellation";
                await adapter.DiscoveryCancelled.Task.WaitAsync(TimeSpan.FromSeconds(4));
            }
            if (preparationFirst)
            {
                phase = "await_discovery_provider_preparation";
                await discoveryProvider.ReconnectPreparationWaiting.Task.WaitAsync(TimeSpan.FromSeconds(4));
                discoveryPreparationObserved = !release.Task.IsCompleted && !adapter.DiscoveryEntered.Task.IsCompleted &&
                    discoveryProvider.ReconnectMaximumWait == interval;
                // This is an unpublished, entirely synthetic recipient. A free independent delivery gate
                // returns immediately before verification, owner connection or any input method is reached.
                var probe = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null,
                    new(store.BrokerId, "synthetic-sender", Guid.NewGuid()),
                    new(store.BrokerId, "codex:" + Guid.NewGuid().ToString("D"), Guid.NewGuid()),
                    "Synthetic unpublished delivery probe.", clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(1));
                submissionProbe = inner.SubmitAsync(probe, probeStop.Token);
                deliveryUnblocked = submissionProbe.IsCompletedSuccessfully &&
                    submissionProbe.GetAwaiter().GetResult() is { Outcome: AdapterAdmission.DeferredNotSubmitted, Reason: "native_session_unavailable" };
            }
            if (preparationFirst && !shutdownWhilePreparing)
            {
                // Hold across three real deadline windows, then reflect actual elapsed preparation
                // in the store/runtime test clock. Queries must still receive a new full deadline.
                var requestedWindow = discoveryDeadline + discoveryDeadline + discoveryDeadline;
                var held = Stopwatch.StartNew();
                phase = "observe_deadline_window";
                await Task.Delay(requestedWindow, stop.Token);
                held.Stop();
                preparationElapsed = Stopwatch.GetElapsedTime(Volatile.Read(ref discoveryProvider.ReconnectPreparationStarted));
                clock.Advance(preparationElapsed);
                deadlineWindowObserved = held.Elapsed >= discoveryDeadline + discoveryDeadline &&
                    preparationElapsed >= held.Elapsed && !adapter.DiscoveryEntered.Task.IsCompleted && !release.Task.IsCompleted;
                Console.WriteLine("WITNESS: CODEX_RUNTIME_PREPARATION_WINDOW requestedTicks=" + requestedWindow.Ticks +
                    " elapsedTicks=" + held.Elapsed.Ticks + " preparationElapsedTicks=" + preparationElapsed.Ticks +
                    " maximumWaitTicks=" + adapter.PreparationMaximumWait?.Ticks);
            }
            if (shutdownWhilePreparing && preparationFirst)
            {
                disposal = runtime.DisposeAsync().AsTask();
                phase = "await_runtime_shutdown";
                await disposal.WaitAsync(TimeSpan.FromSeconds(4));
                bool stoppedBeforeRelease = !release.Task.IsCompleted && !renewed.Task.IsCompleted;
                release.TrySetResult(next);
                phase = "await_late_disposal";
                await next.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(4));
                complete = stoppedBeforeRelease && connects == 2 && first.Disposals == 1 && next.Disposals == 1;
            }
            else
            {
                release.TrySetResult(next);
                if (preparationFirst)
                {
                    phase = "await_renewal";
                    await renewed.Task.WaitAsync(TimeSpan.FromSeconds(4));
                }
                // An immediate retry must not mask a first prepared pass whose shortened deadline
                // cancelled or skipped the healthy lookup. Observe its actual returned sessions.
                var preparedSessions = Volatile.Read(ref adapter.FirstPreparedSessions);
                complete = preparationFirst && firstLease != default && renewed.Task.IsCompleted &&
                    preparedSessions is not null && preparedSessions.Any(row => row.Address == address && row.LeaseUntil > firstLease) &&
                    Volatile.Read(ref adapter.FirstPreparedDiscoveryCancelled) == 0 &&
                    store.Directory().Any(row => row.Address == address && row.LeaseUntil > firstLease) &&
                    store.IsAddressable(address) && store.IsVerifiedNativeSession(address) && connects == 2 && first.Disposals == 1;
            }
        }
        catch (TimeoutException) { timedOut = true; }
        finally
        {
            probeStop.Cancel(); release.TrySetResult(next); stop.Cancel();
            await (disposal ?? runtime.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(5));
            if (submissionProbe is not null)
            {
                try { await submissionProbe.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception error) when (error is TimeoutException or OperationCanceledException or InvalidOperationException) { probeSettled = false; }
            }
        }
        Console.WriteLine("NOTE CODEX_RUNTIME_PREPARATION_PHASE phase=" + phase + "; timeout=" + timedOut +
            "; firstPublished=" + firstPublished.Task.IsCompletedSuccessfully + "; reconnectStarted=" + connecting.Task.IsCompletedSuccessfully +
            "; preparationEntered=" + adapter.PreparationEntered.Task.IsCompletedSuccessfully +
            "; discoveryProviderWaiting=" + discoveryPreparationObserved + "; deliveryUnblocked=" + deliveryUnblocked +
            "; probeSettled=" + probeSettled + "; preparationElapsedTicks=" + preparationElapsed.Ticks +
            "; discoveryEntered=" + adapter.DiscoveryEntered.Task.IsCompletedSuccessfully +
            "; discoveryCancelled=" + adapter.DiscoveryCancelled.Task.IsCompletedSuccessfully +
            "; firstPreparedCancelled=" + Volatile.Read(ref adapter.FirstPreparedDiscoveryCancelled) +
            "; firstPreparedSessionCount=" + Volatile.Read(ref adapter.FirstPreparedSessions)?.Count +
            "; deadlineWindow=" + deadlineWindowObserved + "; preparationArgumentMatches=" + (adapter.PreparationMaximumWait == interval) +
            "; providerArgumentMatches=" + (discoveryProvider.ReconnectMaximumWait == interval) +
            "; exactTuple=" + (first.Binding.NativeSessionIncarnation == address.Incarnation && next.Binding.NativeSessionIncarnation == address.Incarnation) +
            "; connects=" + Volatile.Read(ref connects) + "; firstQueries=" + Volatile.Read(ref first.Queries) +
            "; nextQueries=" + Volatile.Read(ref next.Queries) + "; firstDisposals=" + Volatile.Read(ref first.Disposals) +
            "; nextDisposals=" + Volatile.Read(ref next.Disposals));
        check(complete && preparationFirst && discoveryPreparationObserved && deliveryUnblocked && probeSettled &&
            deadlineWindowObserved && adapter.PreparationMaximumWait == interval && discoveryProvider.ReconnectMaximumWait == interval &&
            deliveryConnections == 0 && deliveryObservations == 0 && deliveryVerifications == 0 &&
            first.Disposals == 1 && next.Disposals == 1 && first.Submits == 0 && next.Submits == 0,
            shutdownWhilePreparing
                ? "CODEX_RUNTIME_RECONNECT_PREPARATION_SHUTDOWN: actual runtime disposal cancels preparation and releases its gate before the held reconnect is released, then closes the late synthetic connection exactly once"
                : "CODEX_RUNTIME_RECONNECT_PREPARATION_FRESH_PASS: after actual slow-row cancellation and first native publication, runtime awaits the held reconnect before discovery and renews the same healthy tuple without a manual inter-pass pause");
    }
    private static async Task ReconnectPreparationLifetimeChecksAsync(Action<bool, string> check)
    {
        var healthy = Guid.NewGuid(); var slow = Guid.NewGuid(); var ownerId = Guid.NewGuid(); var incarnation = Guid.NewGuid();
        var first = new PreparationOwner(healthy, slow, ownerId, incarnation);
        var late = new PreparationOwner(healthy, slow, ownerId, incarnation);
        int connects = 0;
        CancellationToken reconnectToken = default;
        var connecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ICodexOwnerConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CodexNativeProvider(true, token =>
        {
            if (Interlocked.Increment(ref connects) == 1) return Task.FromResult<ICodexOwnerConnection>(first);
            reconnectToken = token; connecting.TrySetResult(); return release.Task;
        }, () => { }, _ => Task.FromResult<IReadOnlyList<DesktopDirectorySession>>([]));
        bool disposed = false;
        var preparations = new List<Task>();
        try
        {
            await provider.ResolveOwnerAsync(healthy, default);
            first.FailHealthy = true;
            try { await provider.ResolveOwnerAsync(healthy, default); }
            catch (IOException) { }
            await connecting.Task.WaitAsync(TimeSpan.FromSeconds(4));
            bool capReturned = false;
            var capped = provider.PrepareDiscoveryAsync(TimeSpan.FromMilliseconds(50), default);
            preparations.Add(capped);
            try { await capped.WaitAsync(TimeSpan.FromSeconds(4)); capReturned = true; }
            catch (TimeoutException) { }
            check(capReturned && !release.Task.IsCompleted && !reconnectToken.IsCancellationRequested && connects == 2 && first.Disposals == 1 && late.Disposals == 0,
                "CODEX_RUNTIME_RECONNECT_PREPARATION_CAP: preparation completes without awaiting the held reconnect, leaving that reconnect owned by the provider");
            using var stop = new CancellationTokenSource();
            var waiting = provider.PrepareDiscoveryAsync(TimeSpan.FromMinutes(1), stop.Token);
            preparations.Add(waiting);
            bool admitted = !waiting.IsCompleted;
            stop.Cancel();
            bool cancelled = false;
            try { await waiting.WaitAsync(TimeSpan.FromSeconds(4)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { cancelled = true; }
            catch (TimeoutException) { }
            check(admitted && cancelled && !release.Task.IsCompleted && !reconnectToken.IsCancellationRequested && connects == 2,
                "CODEX_RUNTIME_RECONNECT_PREPARATION_STOP: preparation propagates its caller cancellation without cancelling or replacing the independently owned reconnect");
            await provider.DisposeAsync(); disposed = true;
            release.TrySetResult(late);
            bool lateClosed = false;
            try { await late.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(4)); lateClosed = true; }
            catch (TimeoutException) { }
            check(lateClosed && first.Disposals == 1 && late.Disposals == 1 && reconnectToken.IsCancellationRequested && connects == 2 && first.Submits == 0 && late.Submits == 0,
                "CODEX_RUNTIME_RECONNECT_PREPARATION_LATE_DISPOSAL: provider shutdown cancels its pending budget and closes the explicitly released late connection exactly once");
        }
        finally
        {
            if (!disposed) await provider.DisposeAsync();
            release.TrySetResult(late);
            foreach (var preparation in preparations)
            {
                try { await preparation.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) { }
            }
            // A failed late-close control still releases its purely synthetic resource; it cannot make the earlier check pass.
            if (!late.Disposed.Task.IsCompleted) await late.DisposeAsync();
        }
    }

    private static async Task FastDiscoveryCadenceChecksAsync(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("runtime-cadence-fast");
        var clock = new CadenceClock();
        var observationClock = new CadenceObservationClock(clock);
        var owner = new CadenceOwner();
        using var stop = new CancellationTokenSource();
        int observations = 0;
        var provider = CadenceProvider(owner, _ =>
        {
            // A missing positive pause has an independent finite escape.
            if (Interlocked.Increment(ref observations) > 1) stop.Cancel();
            return Task.FromResult<IReadOnlyList<DesktopDirectorySession>>([CadenceRow(clock)]);
        });
        var adapter = new CodexNativeAdapter(provider, enableDelivery: true, clock: clock);
        using var store = new BrokerStore(Path.Combine(scratch.Root, "store"), clock: clock);
        var runtime = new BrokerRuntime(store, new SlowDirectoryFederation(Guid.Empty), [adapter], clock: observationClock)
        { DiscoveryInterval = TimeSpan.FromMinutes(1) };
        var address = new SessionAddress(store.BrokerId, CadenceSessionId, owner.Binding.NativeSessionIncarnation);
        bool publicationObserved = false;
        // DeliveryObservations reads Runtime's clock only after actual native-proof publication.
        // Store uses the plain shared clock, so this proof query cannot recurse into this callback.
        observationClock.BeforeUtcNow = () =>
        {
            if (!publicationObserved && store.IsVerifiedNativeSession(address)) publicationObserved = true;
        };
        var context = new CadenceStartContext();
        var previous = SynchronizationContext.Current;
        bool paused = false;
        bool unrelatedReadyRan = false;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            // Nondegenerate ready work representing an unrelated captured timer callback.
            context.Post(_ => unrelatedReadyRan = true, null);
            runtime.Start(stop.Token);
            // Other runtime loops share this context. Run their ready callbacks too,
            // rather than mistaking an unrelated timer for a discovery continuation.
            bool drained = context.DrainReady(64);
            paused = drained && unrelatedReadyRan && publicationObserved && Volatile.Read(ref observations) == 1 && !stop.IsCancellationRequested &&
                owner.Queries == 1 && store.IsAddressable(address) && store.IsVerifiedNativeSession(address);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            stop.Cancel();
            context.Release();
            await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        check(paused && owner.Queries == 1 && owner.Submits == 0,
            "NATIVE_DISCOVERY_FAST_PASS_PAUSES: after ready runtime callbacks drain, verified fast discovery retains its positive pause and one metadata observation without triggering the second-observation cancellation escape");
    }

    private static async Task YieldDiscoveryCadenceChecksAsync(Action<bool, string> check)
    {
        using var scratch = OwnedScratch.Create("runtime-cadence-yield");
        var clock = new CadenceClock();
        var owner = new CadenceOwner();
        using var stop = new CancellationTokenSource();
        owner.Query = _ => { clock.Advance(TimeSpan.FromSeconds(10)); return Task.FromResult<DesktopOwnerBinding?>(owner.Binding); };
        int observations = 0;
        var provider = CadenceProvider(owner, _ =>
        {
            // Removing the yield reaches this independent finite escape, never an unbounded loop.
            if (Interlocked.Increment(ref observations) > 1) stop.Cancel();
            return Task.FromResult<IReadOnlyList<DesktopDirectorySession>>([CadenceRow(clock)]);
        });
        var adapter = new CodexNativeAdapter(provider, enableDelivery: true, clock: clock);
        using var store = new BrokerStore(Path.Combine(scratch.Root, "store"), clock: clock);
        var runtime = new BrokerRuntime(store, new SlowDirectoryFederation(Guid.Empty), [adapter], clock: clock);
        var context = new CadenceStartContext();
        var previous = SynchronizationContext.Current;
        bool yielded = false;
        var address = new SessionAddress(store.BrokerId, CadenceSessionId, owner.Binding.NativeSessionIncarnation);
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            runtime.Start(stop.Token);
            yielded = Volatile.Read(ref observations) == 1 && context.QueuedCount > 0 &&
                store.IsAddressable(address) && store.IsVerifiedNativeSession(address);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            stop.Cancel();
            context.Release();
            await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        check(yielded && owner.Queries == 1 && owner.Submits == 0,
            "NATIVE_DISCOVERY_CONSUMED_PASS_YIELDS: synchronous consumed discovery publishes its native proof and yields startup before another pass; the missing-yield control cancels at the second observation");
    }

    private static readonly Guid CadenceThread = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static string CadenceSessionId => "codex:" + CadenceThread.ToString("D");
    private static DesktopDirectorySession CadenceRow(CadenceClock clock) =>
        new(CadenceThread, DesktopSessionActivity.Idle, clock.GetUtcNow(), clock.GetUtcNow());
    private static CodexNativeProvider CadenceProvider(CadenceOwner owner,
        Func<CancellationToken, Task<IReadOnlyList<DesktopDirectorySession>>> observe) =>
        new(true, _ => Task.FromResult<ICodexOwnerConnection>(owner), () => { }, observe);

    private sealed class CadenceClock : TimeProvider
    {
        private readonly object gate = new();
        private DateTimeOffset now = new(2026, 11, 10, 0, 0, 0, TimeSpan.Zero);
        private long stamp;
        public override DateTimeOffset GetUtcNow() { lock (gate) return now; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (gate) return stamp; }
        internal void Advance(TimeSpan amount) { lock (gate) { now += amount; stamp += amount.Ticks; } }
    }

    private sealed class CadenceObservationClock(CadenceClock clock) : TimeProvider
    {
        internal Action? BeforeUtcNow;
        public override DateTimeOffset GetUtcNow() { BeforeUtcNow?.Invoke(); return clock.GetUtcNow(); }
        public override long TimestampFrequency => clock.TimestampFrequency;
        public override long GetTimestamp() => clock.GetTimestamp();
    }

    private sealed class CadenceOwner : ICodexOwnerConnection
    {
        private readonly Guid owner = Guid.NewGuid(), server = Guid.NewGuid();
        internal int Queries, Submits;
        internal Func<CancellationToken, Task<DesktopOwnerBinding?>>? Query;
        internal DesktopOwnerBinding Binding => new(CadenceThread, owner, server, 12345, 134000000000000000, true)
            { RouterTrust = DesktopRouterTrust.ExactPinned };
        public bool NativeIdleGuard => true;
        public Task<DesktopOwnerBinding?> DiscoverAsync(Guid conversationId, CancellationToken token)
        {
            Interlocked.Increment(ref Queries);
            return Query?.Invoke(token) ?? Task.FromResult<DesktopOwnerBinding?>(conversationId == CadenceThread ? Binding : null);
        }
        public Task<DesktopSubmissionResult> SubmitAsync(DesktopOwnerBinding binding, Guid messageId, string text, CancellationToken token)
        { Interlocked.Increment(ref Submits); throw new InvalidOperationException("Synthetic cadence checks never submit."); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CadenceStartContext : SynchronizationContext
    {
        private readonly object gate = new();
        private readonly Queue<(SendOrPostCallback Callback, object? State)> pending = new();
        private bool released;
        internal int QueuedCount { get { lock (gate) return pending.Count; } }
        public override void Post(SendOrPostCallback callback, object? state)
        {
            lock (gate)
            {
                if (!released) { pending.Enqueue((callback, state)); return; }
            }
            ThreadPool.QueueUserWorkItem(_ => callback(state));
        }
        internal bool DrainReady(int maximumCallbacks)
        {
            for (int index = 0; index < maximumCallbacks; index++)
            {
                (SendOrPostCallback Callback, object? State) work;
                lock (gate)
                {
                    if (pending.Count == 0) return true;
                    work = pending.Dequeue();
                }
                work.Callback(work.State);
            }
            lock (gate) return pending.Count == 0;
        }
        internal void Release()
        {
            (SendOrPostCallback Callback, object? State)[] ready;
            lock (gate) { released = true; ready = pending.ToArray(); pending.Clear(); }
            foreach (var work in ready) ThreadPool.QueueUserWorkItem(_ => work.Callback(work.State));
        }
    }

    // N-broker-161-04: SetSessionPreference hands SessionPreferences the runtime's own observed set, which decides whose
    // choice may be evicted at the 1,024-entry bound. Only the eviction was tested (PREFERENCE_LIMIT_EVICTS_ENDED), so a
    // predicate wired to the wrong set passed: every session observed (nothing evictable, every new choice refused) or none
    // (a present session's choice evicted). The present session's choice is written first, so "none" evicts it.
    private static async Task SessionPreferenceWiringAsync(Action<bool, string> check, string scratch)
    {
        string directory = Path.Combine(scratch, "preference-wiring");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "session-preferences.json");
        Guid keptClient = Guid.NewGuid(), targetClient = Guid.NewGuid();
        string kept = "mcp:" + keptClient.ToString("D");
        File.WriteAllText(file, "{\"" + kept + "\":{\"isPrivate\":true,\"isMuted\":false}," + string.Join(",", Enumerable.Range(0, 1023).Select(i =>
            "\"claude:ended-wiring-" + i + "\":{\"isPrivate\":true,\"isMuted\":false}")) + "}");
        using var store = new BrokerStore(Path.Combine(directory, "store"));
        await using var federation = new SlowDirectoryFederation(Guid.Empty);
        await using var runtime = new BrokerRuntime(store, federation, [], new SessionPreferences(directory));
        var present = runtime.RegisterPollingAgent(keptClient, Guid.NewGuid(), "Synthetic present session", false);
        var target = runtime.RegisterPollingAgent(targetClient, Guid.NewGuid(), "Synthetic chosen session", false);
        string? refused = null;
        try { runtime.SetSessionPreference(target.Address.SessionId, true, null); } catch (BrokerException error) { refused = error.Code; }
        var reopened = new SessionPreferences(directory);
        bool presentKept = reopened.Apply(present with { IsPrivate = false }).IsPrivate;
        bool targetSet = reopened.Apply(target with { IsPrivate = false }).IsPrivate;
        int ended;
        using (var json = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(file)))
            ended = json.RootElement.EnumerateObject().Count(entry => entry.Name.StartsWith("claude:ended-wiring-", StringComparison.Ordinal));
        check(refused is null && targetSet && presentKept,
            "PREFERENCE_RUNTIME_OBSERVED: through the runtime, a choice at the bound is kept and a present session's choice is never the one evicted (" +
            (refused ?? "set") + ", present kept " + presentKept + ")");
        check(ended == 1022, "PREFERENCE_RUNTIME_OBSERVED WITNESS: the entry evicted was an ended session's (" + ended + " of 1023 remain)");
    }

    // N-broker-161-02: an exception outside GuardAsync's list ended a delivery or receipt loop in silence. The receipt loop
    // is the one faulted here (no outbound message got its receipt again): it is now reported under its name and runs again.
    private static async Task LoopRestartAsync(Action<bool, string> check, string scratch)
    {
        using var store = new BrokerStore(Path.Combine(scratch, "loop-restart"));
        var peerId = Guid.NewGuid();
        store.AuthorizePeer(new(peerId, "Synthetic receipt peer", "https://127.0.0.1:15200", new string('C', 64), DateTimeOffset.UtcNow));
        await using var federation = new FaultingReceiptFederation { Failures = 2 };
        var runtime = new BrokerRuntime(store, federation, [])
        { LoopRestartDelay = TimeSpan.FromMilliseconds(100), LoopRestartLimit = TimeSpan.FromSeconds(1) };
        try
        {
            var local = runtime.RegisterPollingAgent(Guid.NewGuid(), Guid.NewGuid(), "Synthetic receipt sender", false);
            var message = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, local.Address,
                new SessionAddress(peerId, "claude:synthetic-receipt-recipient", Guid.NewGuid()), "Synthetic forward awaiting its receipt.",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5));
            store.Accept(message, store.BrokerId);
            runtime.Start(default);
            var watch = Stopwatch.StartNew();
            while (store.FindReceipt(message.Id)?.Status != MessageStatus.Delivered && watch.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(50);
            var status = store.FindReceipt(message.Id)?.Status;
            runtime.AdapterErrors.TryGetValue("receipts", out var error);
            check(status == MessageStatus.Delivered && error is not null && error.StartsWith("loop_failed: 2 unexpected failures", StringComparison.Ordinal) &&
                Volatile.Read(ref federation.ReceiptCalls) >= 3,
                "RUNTIME_LOOP_RESTARTED: a receipt loop that failed unexpectedly is reported and runs again (" + status + ", " + (error ?? "not reported") + ")");
            check(!runtime.AdapterErrors.ContainsKey("delivery") && !runtime.AdapterErrors.ContainsKey("broker"),
                "RUNTIME_LOOP_RESTARTED WITNESS: only the loop that failed is reported (" + string.Join(", ", runtime.AdapterErrors.Keys) + ")");
        }
        finally { try { await runtime.DisposeAsync(); } catch (Exception) { } }
    }

    // N-broker-161-02, the lifecycle half: a loop waiting to run again must still end at shutdown, and every other loop with
    // it. The receipt loop fails on every call with a 30-second pause, so a pause that ignored shutdown would hold disposal.
    private static async Task LoopShutdownAsync(Action<bool, string> check, string scratch)
    {
        using var store = new BrokerStore(Path.Combine(scratch, "loop-shutdown"));
        var peerId = Guid.NewGuid();
        store.AuthorizePeer(new(peerId, "Synthetic receipt peer", "https://127.0.0.1:15201", new string('D', 64), DateTimeOffset.UtcNow));
        await using var federation = new FaultingReceiptFederation { Failures = int.MaxValue };
        var native = new LifecycleAdapter("shutdown-native");
        var runtime = new BrokerRuntime(store, federation, [native])
        { LoopRestartDelay = TimeSpan.FromSeconds(30), LoopRestartLimit = TimeSpan.FromMinutes(1), DiscoveryInterval = TimeSpan.FromMilliseconds(50) };
        Exception? fault = null;
        var elapsed = TimeSpan.Zero;
        try
        {
            var local = runtime.RegisterPollingAgent(Guid.NewGuid(), Guid.NewGuid(), "Synthetic receipt sender", false);
            store.Accept(new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, local.Address,
                new SessionAddress(peerId, "claude:synthetic-shutdown-recipient", Guid.NewGuid()), "Synthetic forward during shutdown.",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5)), store.BrokerId);
            runtime.Start(default);
            var watch = Stopwatch.StartNew();
            while (!runtime.AdapterErrors.ContainsKey("receipts") && watch.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(50);
        }
        finally
        {
            var disposal = Stopwatch.StartNew();
            try { await runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(60)); } catch (Exception error) { fault = error; }
            elapsed = disposal.Elapsed;
        }
        int calls = Volatile.Read(ref federation.ReceiptCalls), passes = Volatile.Read(ref native.Passes);
        await Task.Delay(300);
        check(runtime.AdapterErrors.ContainsKey("receipts") && elapsed < TimeSpan.FromSeconds(5) && fault is null &&
            Volatile.Read(ref federation.ReceiptCalls) == calls && Volatile.Read(ref native.Passes) == passes,
            "RUNTIME_LOOP_SHUTDOWN: shutdown ends every loop, one waiting to run again included (" + (int)elapsed.TotalMilliseconds + " ms, " +
            (fault?.GetType().Name ?? "no fault") + ")");
        check(passes >= 2, "RUNTIME_LOOP_SHUTDOWN WITNESS: the discovery loop was running until shutdown (" + passes + " passes)");
    }

    // A paired broker that accepts every forward and fails its first receipt answers with an exception type outside every
    // catch list of the receipt path: a defect, not a transport failure.
    private sealed class FaultingReceiptFederation : IPeerFederation
    {
        private readonly ConcurrentDictionary<Guid, BrokerMessage> forwarded = new();
        internal int Failures, ReceiptCalls;
        public IReadOnlyList<BrokerAdvertisement> Discovered => [];
        public IReadOnlyList<PairingOffer> PairingOffers => [];
        public BrokerAdvertisement LocalAdvertisement => new(Guid.NewGuid(), "Synthetic", "https://127.0.0.1:15000", new string('A', 64), DateTimeOffset.UtcNow);
        public Guid? AuthenticatePeer(HttpContext context) => null;
        public void MapEndpoints(WebApplication application) { }
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task RequestPairAsync(BrokerAdvertisement peer, CancellationToken token) => throw new NotSupportedException();
        public Task ApprovePairAsync(Guid requestId, CancellationToken token) => throw new NotSupportedException();
        public void RejectPair(Guid requestId) { }
        public void RevokePeer(Guid brokerId) { }
        public Task<PeerDirectory> GetDirectoryAsync(PeerTrust peer, CancellationToken token) => Task.FromResult(new PeerDirectory(peer.BrokerId, []));
        public Task<MessageReceipt> SubmitAsync(PeerTrust peer, BrokerMessage message, CancellationToken token)
        {
            forwarded[message.Id] = message;
            return Task.FromResult(new MessageReceipt(message, MessageStatus.Submitted, DateTimeOffset.UtcNow));
        }
        public Task<MessageReceipt?> GetReceiptAsync(PeerTrust peer, Guid messageId, CancellationToken token)
        {
            if (Interlocked.Increment(ref ReceiptCalls) <= Volatile.Read(ref Failures))
                return Task.FromException<MessageReceipt?>(new InvalidOperationException("Synthetic receipt loop failure."));
            return Task.FromResult(forwarded.TryGetValue(messageId, out var message)
                ? new MessageReceipt(message, MessageStatus.Delivered, DateTimeOffset.UtcNow) : null);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // A-broker-04: preferences were never pruned, so at 1,024 every new private or mute choice failed preference_limit and
    // the stale entries (sessions that ended) could not be cleared. The file is written directly in its own format.
    private static void SessionPreferenceLimit(Action<bool, string> check, string scratch)
    {
        string directory = Path.Combine(scratch, "preferences");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "session-preferences.json");
        File.WriteAllText(file, "{" + string.Join(",", Enumerable.Range(0, 1024).Select(i =>
            "\"claude:ended-" + i + "\":{\"isPrivate\":true,\"isMuted\":false}")) + "}");
        BrokerSession Session(string id) => new(new(Guid.NewGuid(), id, Guid.NewGuid()), "Synthetic " + id, "claude-native",
            SessionCapabilities.None, SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(1));
        int Entries() { using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(file)); return json.RootElement.EnumerateObject().Count(); }
        var preferences = new SessionPreferences(directory);
        string? refused = null;
        try { preferences.Set("claude:live", true, null, id => id == "claude:live"); } catch (BrokerException error) { refused = error.Code; }
        var reopened = new SessionPreferences(directory);
        check(refused is null && reopened.Apply(Session("claude:live")).IsPrivate && Entries() == 1024,
            "PREFERENCE_LIMIT_EVICTS_ENDED: at the bound a choice for a session no longer observed makes room for a new one (" +
            (refused ?? "set") + ", " + Entries() + " entries)");
        string? limit = null;
        try { reopened.Set("claude:another-live", true, null, _ => true); } catch (BrokerException error) { limit = error.Code; }
        check(limit == "preference_limit",
            "PREFERENCE_LIMIT_EVICTS_ENDED WITNESS: when every entry belongs to an observed session the limit still refuses (" + (limit ?? "accepted") + ")");
    }

    // A-broker-02: the federation's strict JSON options throw JsonException on a paired broker's unknown member, and the
    // runtime's three peer paths did not catch it: list_sessions failed for every local caller, a delivery loop ended with
    // its claim left Submitting (holding every later message to that recipient), and the receipt loop ended. The fake peer
    // parses its answers with the same strict options PeerFederation uses, so the exception is the real one.
    private static async Task PeerAnswerInvalidAsync(Action<bool, string> check, string scratch)
    {
        using var store = new BrokerStore(Path.Combine(scratch, "peer-answer"));
        var peerId = Guid.NewGuid();
        store.AuthorizePeer(new(peerId, "Synthetic newer peer", "https://127.0.0.1:15100", new string('B', 64), DateTimeOffset.UtcNow));
        await using var federation = new UnreadablePeerFederation();
        var runtime = new BrokerRuntime(store, federation, []);
        try
        {
            var local = runtime.RegisterPollingAgent(Guid.NewGuid(), Guid.NewGuid(), "Synthetic peer sender", false);
            IReadOnlyList<BrokerSession>? listed = null;
            try { listed = await runtime.DirectoryAsync(false, default); } catch (System.Text.Json.JsonException) { }
            check(listed is not null && listed.Count == 1 && listed[0].Address == local.Address,
                "PEER_JSON_DIRECTORY: a peer directory answer with an unknown member costs that peer's listing, not list_sessions (" +
                (listed is null ? "threw" : listed.Count + " rows") + ")");
            var recipient = new SessionAddress(peerId, "claude:synthetic-peer-recipient", Guid.NewGuid());
            BrokerMessage Message(string text) => new(Guid.NewGuid(), Guid.NewGuid(), null, local.Address, recipient, text,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5));
            var unreadable = Message("Synthetic forward whose answer is unreadable.");
            var later = Message("Synthetic forward after it.");
            federation.UnreadableSubmit = unreadable.Id;
            federation.UnreadableReceipt = unreadable.Id;
            store.Accept(unreadable, store.BrokerId);
            store.Accept(later, store.BrokerId);
            runtime.Start(default);
            var watch = Stopwatch.StartNew();
            while (store.FindReceipt(later.Id)?.Status is not (MessageStatus.Submitted or MessageStatus.Delivered) && watch.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(50);
            var first = store.FindReceipt(unreadable.Id);
            check(first is { Status: MessageStatus.Uncertain, Reason: "peer_answer_invalid" } &&
                store.FindReceipt(later.Id)?.Status is MessageStatus.Submitted or MessageStatus.Delivered,
                "PEER_JSON_DELIVERY: an unreadable forward answer is that message's Uncertain peer_answer_invalid and the next message to the recipient still goes (" +
                first?.Status + " " + first?.Reason + ", later " + store.FindReceipt(later.Id)?.Status + ")");
            // The receipt pass meets the unreadable receipt answer first (list order), then must still reach the later one.
            while (store.FindReceipt(later.Id)?.Status != MessageStatus.Delivered && watch.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(50);
            check(store.FindReceipt(later.Id)?.Status == MessageStatus.Delivered && federation.UnreadableReceipts >= 1,
                "PEER_JSON_RECEIPT: an unreadable receipt answer costs that message's receipt for the pass, never the receipt loop (later " +
                store.FindReceipt(later.Id)?.Status + ", " + federation.UnreadableReceipts + " unreadable answers)");
        }
        // A loop that died rethrows its fault at disposal, which must not replace a check's own label.
        finally { try { await runtime.DisposeAsync(); } catch (Exception) { } }
    }

    private sealed class UnreadablePeerFederation : IPeerFederation
    {
        // PeerFederation's own options (Federation/PeerFederation.cs): an unknown member is refused.
        private static readonly System.Text.Json.JsonSerializerOptions Strict = new(System.Text.Json.JsonSerializerDefaults.Web)
        {
            MaxDepth = 16, UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
        };
        private const string NewerBody = "{\"brokerId\":\"00000000-0000-0000-0000-000000000001\",\"sessions\":[],\"aMemberFromANewerRelease\":1}";
        private readonly ConcurrentDictionary<Guid, BrokerMessage> forwarded = new();
        internal Guid? UnreadableSubmit, UnreadableReceipt;
        internal int UnreadableReceipts;
        public IReadOnlyList<BrokerAdvertisement> Discovered => [];
        public IReadOnlyList<PairingOffer> PairingOffers => [];
        public BrokerAdvertisement LocalAdvertisement => new(Guid.NewGuid(), "Synthetic", "https://127.0.0.1:15000", new string('A', 64), DateTimeOffset.UtcNow);
        public Guid? AuthenticatePeer(HttpContext context) => null;
        public void MapEndpoints(WebApplication application) { }
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task RequestPairAsync(BrokerAdvertisement peer, CancellationToken token) => throw new NotSupportedException();
        public Task ApprovePairAsync(Guid requestId, CancellationToken token) => throw new NotSupportedException();
        public void RejectPair(Guid requestId) { }
        public void RevokePeer(Guid brokerId) { }
        public Task<PeerDirectory> GetDirectoryAsync(PeerTrust peer, CancellationToken token)
            => Task.FromResult(System.Text.Json.JsonSerializer.Deserialize<PeerDirectory>(NewerBody, Strict)!);
        public Task<MessageReceipt> SubmitAsync(PeerTrust peer, BrokerMessage message, CancellationToken token)
        {
            forwarded[message.Id] = message;
            if (message.Id == UnreadableSubmit) System.Text.Json.JsonSerializer.Deserialize<MessageReceipt>(NewerBody, Strict);
            return Task.FromResult(new MessageReceipt(message, MessageStatus.Submitted, DateTimeOffset.UtcNow));
        }
        public Task<MessageReceipt?> GetReceiptAsync(PeerTrust peer, Guid messageId, CancellationToken token)
        {
            if (messageId == UnreadableReceipt)
            {
                Interlocked.Increment(ref UnreadableReceipts);
                System.Text.Json.JsonSerializer.Deserialize<MessageReceipt>(NewerBody, Strict);
            }
            return Task.FromResult(forwarded.TryGetValue(messageId, out var message)
                ? new MessageReceipt(message, MessageStatus.Delivered, DateTimeOffset.UtcNow) : null);
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // N-broker-next-03: after a failed lookup the provider drops the owner connection and the next lookup reconnects. The
    // reconnect's router verification is synchronous (WindowsDesktopConnection.ConnectAsync) and the initialize request after
    // it honours the token it is given. With the pass token, a reconnect outlasting the pass deadline failed at initialize and
    // was thrown away, so the next pass reconnected again: while a reconnect costs more than a pass, no pass renewed a row.
    // Explicit phases, not timing (this comment used to describe a 400 ms pass and a 700 ms reconnect the code no longer has,
    // N-bd-int-w3-30): the connect blocks until released, the pass waiting on it is cancelled first, and the passes after
    // the release each renew the row. Their 5 s deadline is a bound on a hang, not a pace.
    private static async Task CodexReconnectAsync(Action<bool, string> check)
    {
        var owner = new ReconnectOwner();
        int connects = 0;
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseConnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new CodexNativeProvider(true, async token =>
            {
                Interlocked.Increment(ref connects); connected.TrySetResult();
                await releaseConnect.Task;
                token.ThrowIfCancellationRequested();
                return owner;
            }, () => { },
            _ => Task.FromResult<IReadOnlyList<DesktopDirectorySession>>(
                [new(owner.Thread, DesktopSessionActivity.Idle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]),
            null, false, () => { });
        await using var adapter = new CodexNativeAdapter(provider, enableDelivery: true);
        var brokerId = Guid.NewGuid();
        async Task<int> PassAsync(int milliseconds = 5000)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(milliseconds));
            try { return (await adapter.DiscoverAsync(brokerId, deadline.Token)).Count; }
            catch (OperationCanceledException) { return 0; }
        }
        using var blockedDeadline = new CancellationTokenSource();
        var blockedPass = adapter.DiscoverAsync(brokerId, blockedDeadline.Token);
        await connected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        blockedDeadline.Cancel();
        releaseConnect.TrySetResult();
        int blocked = (await blockedPass.WaitAsync(TimeSpan.FromSeconds(5))).Count;
        int renewed = 0;
        for (int pass = 0; pass < 3; pass++) renewed += await PassAsync();
        check(blocked == 0 && renewed == 3 && Volatile.Read(ref connects) == 1,
            "CODEX_RECONNECT_KEPT: a blocked connection survives the cancelled pass and every explicitly released pass renews its row");
        int before = Volatile.Read(ref connects), closed = Volatile.Read(ref owner.Disposals);
        owner.Failure = new IOException("Synthetic owner lookup failure.");
        await PassAsync();
        owner.Failure = null;
        int after = await PassAsync();
        check(after == 1 && Volatile.Read(ref connects) == before + 1 && Volatile.Read(ref owner.Disposals) == closed + 1,
            "CODEX_RECONNECT_KEPT WITNESS: an actually failed lookup discards its connection and the next lookup reconnects");
    }

    // N-broker-161-01, the rest of N-broker-next-03: one conversation whose owner lookup times out on every pass (the failed
    // lookup discards the connection, as it must) and a reconnect longer than a pass. The reconnect ran inside the next pass,
    // charged to whichever conversation came first, so the other rows were renewed on every other pass at best. Scaled down
    // at the production ratio: pass deadline and pause 1800 ms each, a reconnect of 2100 ms that ignores cancellation (as the
    // router verification does) and then honours its token. This is a bounded timing scenario, not deterministic scheduling; no production timing
    // is claimed. Three times the 600/600/700 it ran at (N-bd-int-w3-30): the reconnect landed 100 ms into a 600 ms pass whose
    // lookups must finish before its deadline, so a 500 ms stall of the box failed the counts below with nothing wrong; it now
    // lands 300 ms into an 1800 ms pass, a 1.5 s margin at the same ratio, for about 14 s more per run.
    private static async Task CodexReconnectBetweenPassesAsync(Action<bool, string> check)
    {
        var owner = new ReconnectOwner { Hanging = Guid.NewGuid() };
        var other = Guid.NewGuid();
        int connects = 0;
        var provider = new CodexNativeProvider(true, async token =>
            {
                Interlocked.Increment(ref connects);
                await Task.Delay(TimeSpan.FromMilliseconds(2100));
                token.ThrowIfCancellationRequested(); // The initialize request the library sends after the verification.
                return owner;
            }, () => { },
            _ => Task.FromResult<IReadOnlyList<DesktopDirectorySession>>(
                [new(owner.Hanging.Value, DesktopSessionActivity.Idle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                 new(owner.Thread, DesktopSessionActivity.Idle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                 new(other, DesktopSessionActivity.Idle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]),
            null, false, () => { });
        await using var adapter = new CodexNativeAdapter(provider, enableDelivery: true);
        var brokerId = Guid.NewGuid();
        int renewedOwner = 0, renewedOther = 0;
        const int passes = 6;
        for (int pass = 0; pass < passes; pass++)
        {
            using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(1800)))
            {
                IReadOnlyList<BrokerSession> rows = [];
                try { rows = await adapter.DiscoverAsync(brokerId, deadline.Token); } catch (OperationCanceledException) { }
                renewedOwner += rows.Count(row => row.Address.SessionId == "codex:" + owner.Thread.ToString("D"));
                renewedOther += rows.Count(row => row.Address.SessionId == "codex:" + other.ToString("D"));
            }
            await Task.Delay(TimeSpan.FromMilliseconds(1800)); // The discovery loop's pause.
        }
        // The first pass connects inside itself (nothing failed before it) and renews nothing. Since N-broker-162-01 the
        // conversation charged with that connect is not marked slow, so the second pass meets the timing-out conversation
        // first and renews nothing either (before, the charge happened to fall on it); every later pass renews both. At least,
        // because the ordering has its own check (CODEX_SLOW_ORDER_RECONNECT); this one is about where the reconnect runs.
        check(renewedOwner >= passes - 2 && renewedOther >= passes - 2,
            "CODEX_RECONNECT_BETWEEN_PASSES: with one lookup timing out every pass and a reconnect longer than a pass, the other rows renew on every pass (renewed " +
            renewedOwner + " and " + renewedOther + " of " + passes + " passes, " + Volatile.Read(ref connects) + " connects, " +
            Volatile.Read(ref owner.Disposals) + " closed)");
        check(Volatile.Read(ref owner.Disposals) == passes - 1,
            "CODEX_RECONNECT_BETWEEN_PASSES WITNESS: every pass's timed-out lookup still discarded its connection (" + Volatile.Read(ref owner.Disposals) + " closed)");
    }

    // N-broker-162-01: reproduce reconnect/not-reached ordering through explicit phases, not timing margins.
    private static async Task CodexSlowOrderReconnectAsync(Action<bool, string> check)
    {
        var provider = new PhaseCodexProvider();
        await using var adapter = new CodexNativeAdapter(provider, enableDelivery: true);
        var brokerId = Guid.NewGuid();
        await adapter.DiscoverAsync(brokerId, default);
        provider.Phase = 1; provider.Lookups.Clear();
        using (var deadline = new CancellationTokenSource())
        {
            provider.Deadline = deadline;
            await adapter.DiscoverAsync(brokerId, deadline.Token);
        }
        check(provider.Lookups.SequenceEqual([provider.Healthy]),
            "CODEX_SLOW_ORDER_PHASE: reconnect consumes the healthy row's pass before the actual slow row is reached");
        provider.Phase = 2; provider.Lookups.Clear(); provider.Deadline = null;
        var resumed = await adapter.DiscoverAsync(brokerId, default);
        check(provider.Lookups.SequenceEqual([provider.Healthy, provider.Slow]) && resumed.Count == 1,
            "CODEX_SLOW_ORDER_RECONNECT: after explicit reconnect completion the healthy row stays first and the unreached slow row keeps its mark");
    }

    private sealed class PhaseCodexProvider : ICodexNativeProvider
    {
        internal readonly Guid Slow = Guid.NewGuid(), Healthy = Guid.NewGuid();
        private readonly Guid owner = Guid.NewGuid(), lease = Guid.NewGuid();
        internal readonly List<Guid> Lookups = [];
        internal int Phase;
        internal CancellationTokenSource? Deadline;
        public bool NativeIdleGuard => true;
        public Task<IReadOnlyList<DesktopDirectorySession>> ObserveAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<DesktopDirectorySession>>([new(Slow, DesktopSessionActivity.Idle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                new(Healthy, DesktopSessionActivity.Idle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]);
        public Task<DesktopOwnerBinding?> ResolveOwnerAsync(Guid conversationId, CancellationToken token)
        {
            Lookups.Add(conversationId);
            if (Phase == 1) { Deadline!.Cancel(); throw new CodexReconnectOutlastedPassException(token); }
            if (conversationId == Slow) throw new IOException("Synthetic failed owner lookup.");
            return Task.FromResult<DesktopOwnerBinding?>(new(conversationId, owner, lease, 12345, 134000000000000000, true)
                { RouterTrust = DesktopRouterTrust.ExactPinned });
        }
        public Task<DesktopSubmissionResult> SubmitAsync(DesktopOwnerBinding binding, Guid messageId, string text, CancellationToken token) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<T> Within<T>(Task<T> operation, string label)
    {
        try { return await operation.WaitAsync(TimeSpan.FromSeconds(8)); }
        catch (TimeoutException error) { throw new InvalidOperationException(label + ": product budget/cancellation exceeded the independent test bound.", error); }
    }

    // A-broker-07 and A-broker-01, the owner connection's reuse. Modelled on the library: a failed start-turn request closes
    // the protocol and answers Uncertain, and every later request on it throws connection_closed; the router's error answer
    // for one conversation (owner_discovery_rejected) arrives as a complete response and leaves the protocol in step.
    private static async Task CodexConnectionReuseAsync(Action<bool, string> check)
    {
        var owner = new ReconnectOwner();
        var other = Guid.NewGuid();
        int connects = 0;
        var provider = new CodexNativeProvider(true, _ =>
            {
                Interlocked.Increment(ref connects);
                owner.Closed = false; // A new connection.
                return Task.FromResult<ICodexOwnerConnection>(owner);
            }, () => { },
            _ => Task.FromResult<IReadOnlyList<DesktopDirectorySession>>(
                [new(owner.Thread, DesktopSessionActivity.Idle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                 new(other, DesktopSessionActivity.Idle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]),
            null, false, () => { });
        await using var adapter = new CodexNativeAdapter(provider, enableDelivery: true);
        var brokerId = Guid.NewGuid();
        var rows = await adapter.DiscoverAsync(brokerId, default);
        var target = rows.Single(row => row.Address.SessionId == "codex:" + owner.Thread.ToString("D"));
        owner.SubmitTimesOut = true;
        var uncertain = await adapter.SubmitAsync(new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null,
            new(brokerId, "synthetic-reuse-sender", Guid.NewGuid()), target.Address, "Synthetic start-turn that times out.",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1)), default);
        IReadOnlyList<BrokerSession>? next = null;
        try { next = await adapter.DiscoverAsync(brokerId, default); } catch (AdapterDiscoveryException) { }
        check(uncertain.Outcome == AdapterAdmission.Uncertain && next?.Count == 2 && connects == 2,
            "CODEX_SUBMIT_FAILURE_RETIRES: after a submission whose request failed, the next pass reconnects and renews every row (" +
            (next is null ? "pass failed" : next.Count + " rows") + ", " + connects + " connects)");
        // The router's error answer for one conversation: that row is skipped, the connection is kept.
        owner.Rejected = other;
        int before = connects;
        var first = await adapter.DiscoverAsync(brokerId, default);
        var second = await adapter.DiscoverAsync(brokerId, default);
        check(first.Count == 1 && second.Count == 1 && connects == before,
            "CODEX_REJECTED_KEEPS_CONNECTION: a router error answer for one conversation skips its row and keeps the intact connection (" +
            (connects - before) + " reconnects over two passes)");
    }

    // N-broker-162-02: a submission whose request failed retires the connection (A-broker-07), and the replacement used to be
    // made inside the next discovery pass. It now starts as the connection is retired, so the next pass adopts it. Pause 600 ms
    // and reconnect 700 ms, so the next pass meets a reconnect still running. The defect is caught by `inside`, the connects
    // counted while a pass runs, which no timing can satisfy; the pass deadline is 5 s, a bound on a hang (N-bd-int-w3-30: it
    // was 600 ms, "deterministic for this fake", while the reconnect landed 100 ms into the pass and a 500 ms stall of the box
    // left the pass with no rows).
    private static async Task CodexSubmitFailureReconnectAsync(Action<bool, string> check)
    {
        var owner = new ReconnectOwner();
        var other = Guid.NewGuid();
        int connects = 0, connectsInPass = 0;
        bool inPass = false;
        var cost = TimeSpan.Zero;
        var provider = new CodexNativeProvider(true, async token =>
            {
                Interlocked.Increment(ref connects);
                if (Volatile.Read(ref inPass)) Interlocked.Increment(ref connectsInPass);
                await Task.Delay(cost);
                token.ThrowIfCancellationRequested();
                owner.Closed = false; // A new connection.
                return owner;
            }, () => { },
            _ => Task.FromResult<IReadOnlyList<DesktopDirectorySession>>(
                [new(owner.Thread, DesktopSessionActivity.Idle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
                 new(other, DesktopSessionActivity.Idle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)]),
            null, false, () => { });
        await using var adapter = new CodexNativeAdapter(provider, enableDelivery: true);
        var brokerId = Guid.NewGuid();
        async Task<IReadOnlyList<BrokerSession>> PassAsync()
        {
            Volatile.Write(ref inPass, true);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { return await adapter.DiscoverAsync(brokerId, deadline.Token); }
                catch (OperationCanceledException) { return []; }
            }
            finally { Volatile.Write(ref inPass, false); }
        }
        var rows = await PassAsync(); // The first connection is made inside the first pass, as always.
        int inPassBefore = Volatile.Read(ref connectsInPass);
        var target = rows.Single(row => row.Address.SessionId == "codex:" + owner.Thread.ToString("D"));
        cost = TimeSpan.FromMilliseconds(700);
        owner.SubmitTimesOut = true;
        var uncertain = await adapter.SubmitAsync(new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null,
            new(brokerId, "synthetic-retire-sender", Guid.NewGuid()), target.Address, "Synthetic start-turn whose answer is lost.",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(1)), default);
        await Task.Delay(TimeSpan.FromMilliseconds(600)); // The discovery loop's pause.
        var next = await PassAsync();
        int inside = Volatile.Read(ref connectsInPass) - inPassBefore;
        check(uncertain.Outcome == AdapterAdmission.Uncertain && next.Count == 2 && inside == 0 && Volatile.Read(ref connects) == 2,
            "CODEX_SUBMIT_FAILURE_RECONNECTS_IN_PAUSE: after a failed submission the replacement connection is made in the pause, so the next pass renews every row (" +
            next.Count + " rows, " + inside + " connects inside the pass, " + Volatile.Read(ref connects) + " connects)");
        check(Volatile.Read(ref owner.Disposals) == 1,
            "CODEX_SUBMIT_FAILURE_RECONNECTS_IN_PAUSE WITNESS: the connection the failed request used was closed, never reused (" +
            Volatile.Read(ref owner.Disposals) + " closed)");
    }

    private sealed class ReconnectOwner : ICodexOwnerConnection
    {
        internal Guid Thread { get; } = Guid.NewGuid();
        internal Exception? Failure;
        internal bool Closed, SubmitTimesOut;
        internal Guid? Rejected;
        // A conversation whose lookup never answers, so it runs out of time on every pass.
        internal Guid? Hanging { get; init; }
        internal int Disposals;
        public bool NativeIdleGuard => true;
        public Task<DesktopOwnerBinding?> DiscoverAsync(Guid conversationId, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (conversationId == Hanging) return HangAsync(token);
            if (Closed) return Task.FromException<DesktopOwnerBinding?>(new DesktopAdapterException("connection_closed"));
            if (Failure is { } failure) return Task.FromException<DesktopOwnerBinding?>(failure);
            if (conversationId == Rejected) return Task.FromException<DesktopOwnerBinding?>(new DesktopAdapterException("owner_discovery_rejected"));
            return Task.FromResult<DesktopOwnerBinding?>(new DesktopOwnerBinding(conversationId, ownerClient, connectionLease, 12345,
                134000000000000000, true) { RouterTrust = DesktopRouterTrust.ExactPinned });
        }
        private readonly Guid ownerClient = Guid.NewGuid(), connectionLease = Guid.NewGuid();
        public Task<DesktopSubmissionResult> SubmitAsync(DesktopOwnerBinding binding, Guid messageId, string text, CancellationToken token)
        {
            if (!SubmitTimesOut) throw new NotSupportedException();
            Closed = true; // DesktopAdapter.RequestAsync's catch: the protocol is closed and the answer is Uncertain.
            return Task.FromResult(new DesktopSubmissionResult(DesktopSubmissionOutcome.Uncertain, ErrorCode: "response_timeout_or_cancelled"));
        }
        private static async Task<DesktopOwnerBinding?> HangAsync(CancellationToken token)
        {
            await Task.Delay(Timeout.Infinite, token);
            return null;
        }
        public ValueTask DisposeAsync() { Interlocked.Increment(ref Disposals); return ValueTask.CompletedTask; }
    }

    // N-agentbroker-native-flicker-01, the runtime half: one adapter's slow pass (a transport that outlives the pass
    // deadline and ignores it) must not let another adapter's leases lapse. Scaled down: pass deadline and pause 300 ms,
    // the other adapter's lease 3 s, the slow pass 5 s. When the adapters ran one after another, the other adapter was
    // renewed only every 5.3 s and its row was missing for about 2.3 s of each cycle; run independently it renews every
    // 0.3 s, which leaves about 2.7 s of margin for a stalled thread pool under load (independent review P3-8: 1.2 s
    // and 2 s left only 0.9 s).
    private static async Task IndependentAdapterLoopsAsync(Action<bool, string> check, string scratch)
    {
        using var store = new BrokerStore(Path.Combine(scratch, "independent-loops"));
        await using var federation = new SlowDirectoryFederation(Guid.Empty);
        var slow = new TimedAdapter("slow-native", store.BrokerId, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(3), ignoreCancellation: true);
        var peer = new TimedAdapter("peer-native", store.BrokerId, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        var runtime = new BrokerRuntime(store, federation, [slow, peer])
        { DiscoveryPassDeadline = TimeSpan.FromMilliseconds(300), DiscoveryInterval = TimeSpan.FromMilliseconds(300) };
        await using (runtime)
        {
            runtime.Start(default);
            var first = Stopwatch.StartNew();
            while (!store.Directory().Any(session => session.Address == peer.Address) && first.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
            int samples = 0, missing = 0;
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(8))
            {
                samples++;
                if (!store.Directory().Any(session => session.Address == peer.Address)) missing++;
                await Task.Delay(50);
            }
            check(samples >= 40 && missing == 0 && peer.Passes >= 10,
                "RUNTIME_ADAPTERS_INDEPENDENT: a slow adapter's pass never lets another adapter's lease lapse (" + missing + " of " + samples + " samples missing)");
            check(slow.Passes >= 1 && slow.Completed >= 1,
                "RUNTIME_ADAPTERS_INDEPENDENT WITNESS: the slow adapter ran its long pass past the deadline");
        }
    }

    // Independent review of 1.6.0, P3-7: with one loop per adapter, an exception outside the loop's catch list ended that
    // adapter's discovery in silence while the other went on. It is now that adapter's error and the loop tries again.
    private static async Task AdapterFailureRecordedAsync(Action<bool, string> check, string scratch)
    {
        using var store = new BrokerStore(Path.Combine(scratch, "adapter-failure"));
        await using var federation = new SlowDirectoryFederation(Guid.Empty);
        var broken = new LifecycleAdapter("broken-native", faultDiscovery: true);
        var peer = new TimedAdapter("peer-native", store.BrokerId, TimeSpan.Zero, TimeSpan.FromSeconds(3));
        var runtime = new BrokerRuntime(store, federation, [broken, peer])
        { DiscoveryPassDeadline = TimeSpan.FromMilliseconds(300), DiscoveryInterval = TimeSpan.FromMilliseconds(100) };
        runtime.Start(default);
        var watch = Stopwatch.StartNew();
        while (Volatile.Read(ref broken.Passes) < 3 && watch.Elapsed < TimeSpan.FromSeconds(5)) await Task.Delay(20);
        int passes = Volatile.Read(ref broken.Passes);
        bool recorded = runtime.AdapterErrors.TryGetValue("broken-native", out var error) && error == "adapter_failed";
        bool peerListed = store.Directory().Any(session => session.Address == peer.Address);
        // Disposed before the checks: a loop that died would rethrow its fault here and hide the check's own label.
        try { await runtime.DisposeAsync(); } catch (Exception) { }
        check(passes >= 3 && recorded,
            "RUNTIME_ADAPTER_FAILURE_RECORDED: an unexpected discovery failure is that adapter's error and its loop keeps trying (" + passes + " passes)");
        check(peerListed, "RUNTIME_ADAPTER_FAILURE_RECORDED WITNESS: the other adapter keeps its row");
    }

    // N-agentbroker-native-flicker-01, the Codex half: a conversation whose owner lookup outlives the pass deadline is
    // skipped and goes last on the next pass, so every other conversation is still renewed; a lookup failing at once is
    // skipped without ending the pass. The diagnostic says so on every pass that skipped one.
    private static async Task SlowCodexRowAsync(Action<bool, string> check)
    {
        var provider = new SlowRowProvider(3);
        await using var adapter = new CodexNativeAdapter(provider);
        var brokerId = Guid.NewGuid();
        async Task<IReadOnlyList<BrokerSession>> PassAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            return await adapter.DiscoverAsync(brokerId, deadline.Token);
        }
        string Ids(IReadOnlyList<BrokerSession> sessions) => string.Join(",", sessions.Select(session =>
            Array.IndexOf(provider.Threads, Guid.Parse(session.Address.SessionId["codex:".Length..]))).Order());
        provider.Slow = provider.Threads[1];
        IReadOnlyList<BrokerSession>? firstPass = null;
        try { firstPass = await PassAsync(); } catch (OperationCanceledException) { }
        check(firstPass is not null && Ids(firstPass) == "0",
            "CODEX_SLOW_ROW_PARTIAL: a lookup that outlives the pass deadline ends the pass with what was resolved, not a failure (" + (firstPass is null ? "failed" : Ids(firstPass)) + ")");
        check(adapter.DiscoveryDiagnostics.Any(item => item.Code == "codex_owner_lookup_skipped" && item.Description.StartsWith("2 Codex conversations", StringComparison.Ordinal)),
            "CODEX_SLOW_ROW_DIAGNOSTIC: the pass that skipped conversations names how many");
        var second = await PassAsync();
        check(Ids(second) == "0,2" && provider.Order[^3..].SequenceEqual(new[] { provider.Threads[2], provider.Threads[0], provider.Threads[1] }),
            "CODEX_SLOW_ROW_LAST: the unreached healthy conversation goes first and the slow conversation last, so every other one is renewed (" + Ids(second) + ")");
        provider.Slow = null; provider.Failing = provider.Threads[0];
        IReadOnlyList<BrokerSession>? third = null;
        try { third = await PassAsync(); } catch (IOException) { }
        check(third is not null && Ids(third) == "1,2",
            "CODEX_SLOW_ROW_FAILING: a lookup that fails at once is skipped and the pass goes on (" + (third is null ? "failed" : Ids(third)) + ")");
        provider.Failing = null;
        // The router's error answer for one conversation (owner_discovery_rejected) skips that row, not the pass
        // (independent review of 1.6.0, P3-5).
        provider.Rejected = provider.Threads[1];
        IReadOnlyList<BrokerSession>? rejectedPass = null;
        try { rejectedPass = await PassAsync(); } catch (AdapterDiscoveryException) { }
        check(rejectedPass is not null && Ids(rejectedPass) == "0,2",
            "CODEX_SLOW_ROW_REJECTED: one conversation's owner_discovery_rejected skips that row and the others are renewed (" +
            (rejectedPass is null ? "failed" : Ids(rejectedPass)) + ")");
        provider.Rejected = null;
        var healthy = await PassAsync();
        check(Ids(healthy) == "0,1,2" && !adapter.DiscoveryDiagnostics.Any(item => item.Code == "codex_owner_lookup_skipped"),
            "CODEX_SLOW_ROW_DIAGNOSTIC WITNESS: a pass that resolves every conversation renews all and reports no skip");
    }

    private sealed class TimedAdapter(string id, Guid brokerId, TimeSpan pass, TimeSpan lease, bool ignoreCancellation = false) : ILocalAgentAdapter
    {
        public string Id => id;
        public SessionAddress Address { get; } = new(brokerId, id + ":" + Guid.NewGuid().ToString("D"), Guid.NewGuid());
        internal int Passes, Completed;
        public async Task<IReadOnlyList<BrokerSession>> DiscoverAsync(Guid broker, CancellationToken token)
        {
            Interlocked.Increment(ref Passes);
            if (pass > TimeSpan.Zero) await Task.Delay(pass, ignoreCancellation ? CancellationToken.None : token);
            Interlocked.Increment(ref Completed);
            return [new BrokerSession(Address, "Synthetic " + id, id, SessionCapabilities.Receive | SessionCapabilities.WakeIdle,
                SessionActivity.Idle, DateTimeOffset.UtcNow + lease)];
        }
        public Task<AdapterResult> SubmitAsync(BrokerMessage message, CancellationToken token) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // A provider with three observed conversations; one may hang until the pass deadline or fail at once.
    private sealed class SlowRowProvider(int count) : ICodexNativeProvider
    {
        internal Guid[] Threads { get; } = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        internal Guid? Slow, Failing, Rejected;
        internal List<Guid> Order { get; } = [];
        public bool NativeIdleGuard => false;
        public Task<IReadOnlyList<DesktopDirectorySession>> ObserveAsync(CancellationToken token)
            => Task.FromResult<IReadOnlyList<DesktopDirectorySession>>(Threads.Select(thread =>
                new DesktopDirectorySession(thread, DesktopSessionActivity.Idle, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)).ToArray());
        public async Task<DesktopOwnerBinding?> ResolveOwnerAsync(Guid conversationId, CancellationToken token)
        {
            Order.Add(conversationId);
            if (conversationId == Slow) await Task.Delay(Timeout.Infinite, token);
            if (conversationId == Failing) throw new IOException("Synthetic owner connection failure.");
            if (conversationId == Rejected) throw new DesktopAdapterException("owner_discovery_rejected");
            return new DesktopOwnerBinding(conversationId, Guid.NewGuid(), Guid.NewGuid(), 12345, 134000000000000000, true)
            { RouterTrust = DesktopRouterTrust.ExactPinned };
        }
        public Task<DesktopSubmissionResult> SubmitAsync(DesktopOwnerBinding binding, Guid messageId, string text, CancellationToken token)
            => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class LifecycleAdapter(string id, bool faultDiscovery = false, bool failDispose = false, bool listSession = false) : ILocalAgentAdapter
    {
        public string Id => id;
        internal int DisposeCalls, Passes, Submissions;
        internal SessionAddress? Address { get; private set; }
        public Task<IReadOnlyList<BrokerSession>> DiscoverAsync(Guid brokerId, CancellationToken token)
        {
            Interlocked.Increment(ref Passes);
            if (faultDiscovery) return Task.FromException<IReadOnlyList<BrokerSession>>(new InvalidOperationException("Synthetic discovery failure."));
            if (!listSession) return Task.FromResult<IReadOnlyList<BrokerSession>>([]);
            Address ??= new(brokerId, id + ":synthetic", Guid.NewGuid());
            return Task.FromResult<IReadOnlyList<BrokerSession>>([new BrokerSession(Address, "Synthetic " + id, id,
                SessionCapabilities.Receive | SessionCapabilities.WakeIdle, SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(1))]);
        }
        // An unexpected delivery failure settles that claim as Uncertain; disposal faults are injected separately.
        public Task<AdapterResult> SubmitAsync(BrokerMessage message, CancellationToken token)
        { Interlocked.Increment(ref Submissions); throw new NotSupportedException("Synthetic delivery failure."); }
        public ValueTask DisposeAsync()
        {
            DisposeCalls++;
            return failDispose ? ValueTask.FromException(new IOException("Synthetic disposal failure.")) : ValueTask.CompletedTask;
        }
    }

    private sealed class SlowDirectoryFederation(Guid readyPeer) : IPeerFederation
    {
        private readonly ConcurrentBag<(Guid Peer, TaskCompletionSource<PeerDirectory> Completion)> pending = [];
        private readonly ConcurrentBag<Task<PeerDirectory>> lookups = [];
        private int active, calls, peak;
        internal int Calls => Volatile.Read(ref calls);
        internal int Active => Volatile.Read(ref active);
        internal int PeakConcurrent => Volatile.Read(ref peak);
        internal Action<PeerTrust>? OnReady;
        internal bool UnavailablePeersReturnEmpty;
        public IReadOnlyList<BrokerAdvertisement> Discovered => [];
        public IReadOnlyList<PairingOffer> PairingOffers => [];
        public BrokerAdvertisement LocalAdvertisement => new(Guid.NewGuid(), "Synthetic", "https://127.0.0.1:15000", new string('A', 64), DateTimeOffset.UtcNow);
        public Guid? AuthenticatePeer(HttpContext context) => null;
        public void MapEndpoints(WebApplication application) { }
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task RequestPairAsync(BrokerAdvertisement peer, CancellationToken token) => throw new NotSupportedException();
        public Task ApprovePairAsync(Guid requestId, CancellationToken token) => throw new NotSupportedException();
        public void RejectPair(Guid requestId) { }
        public void RevokePeer(Guid brokerId) { }
        public Task<PeerDirectory> GetDirectoryAsync(PeerTrust peer, CancellationToken token)
        {
            var lookup = LookupAsync(peer, token);
            lookups.Add(lookup);
            return lookup;
        }
        private async Task<PeerDirectory> LookupAsync(PeerTrust peer, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            int count = Interlocked.Increment(ref active), old;
            do { old = Volatile.Read(ref peak); if (old >= count) break; }
            while (Interlocked.CompareExchange(ref peak, count, old) != old);
            try
            {
                if (peer.BrokerId == readyPeer)
                {
                    await Task.Delay(25, token);
                    var session = new BrokerSession(new(peer.BrokerId, "synthetic-ready", Guid.NewGuid()), "Ready peer", "fake",
                        SessionCapabilities.Receive, SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(1));
                    OnReady?.Invoke(peer);
                    return new(peer.BrokerId, [session, session with { IsPrivate = true }, session with { LeaseUntil = DateTimeOffset.UtcNow.AddSeconds(-1) },
                        session with { Address = session.Address with { BrokerId = Guid.NewGuid() } }]);
                }
                if (UnavailablePeersReturnEmpty) return new(peer.BrokerId, []);
                // Intentionally ignores cancellation to exercise the public directory's hard wait bound. Completed inline by
                // ReleasePending (no RunContinuationsAsynchronously): this lookup then completes on the releasing thread, and
                // every continuation that runs as it completes has finished before ReleasePending returns.
                var completion = new TaskCompletionSource<PeerDirectory>();
                pending.Add((peer.BrokerId, completion));
                return await completion.Task;
            }
            finally { Interlocked.Decrement(ref active); }
        }
        public Task<MessageReceipt> SubmitAsync(PeerTrust peer, BrokerMessage message, CancellationToken token) => throw new NotSupportedException();
        public Task<MessageReceipt?> GetReceiptAsync(PeerTrust peer, Guid messageId, CancellationToken token) => Task.FromResult<MessageReceipt?>(null);
        // Each abandoned lookup completes with what its peer would have answered in time: one live public session of its own.
        internal IReadOnlyList<PeerDirectory> ReleasePending()
        {
            var released = new List<PeerDirectory>();
            foreach (var (peer, completion) in pending)
            {
                var late = new PeerDirectory(peer, [new BrokerSession(new(peer, "synthetic-late", Guid.NewGuid()), "Late peer", "fake",
                    SessionCapabilities.Receive, SessionActivity.Idle, DateTimeOffset.UtcNow.AddMinutes(1))]);
                if (completion.TrySetResult(late)) released.Add(late);
            }
            return released;
        }
        // A late writer of the kind the runtime could attach: a synchronous continuation on one abandoned lookup that holds
        // for `hold` once the lookup has completed. Its result says whether the lookup had completed when it began.
        internal Task<bool> HoldAfterCompletion(TimeSpan hold) => lookups.First(lookup => !lookup.IsCompleted).ContinueWith(done =>
            { bool completed = done.IsCompleted; Thread.Sleep(hold); return completed; },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        // The abandoned lookups and their synchronous continuations already finished inside ReleasePending; this waits for the
        // counter and for every other lookup task (a cancelled ready-peer lookup ends on its own). A continuation the runtime
        // queued to the thread pool is not joined here or anywhere else in this fixture.
        internal const string WaitActive = "RUNTIME_DRAIN_WAIT_ACTIVE: peer directory lookups remained active";
        internal async Task<bool> DrainAsync()
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (!await WorkerTestWait.MetAsync(() => Active == 0, deadline.Token, pollMilliseconds: 10)) return false;
            try
            {
                await Task.WhenAll(lookups.Select(lookup => lookup.ContinueWith(_ => { }, CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default))).WaitAsync(deadline.Token);
                return true;
            }
            catch (OperationCanceledException error) when (deadline.IsCancellationRequested)
            {
                throw new InvalidOperationException("RUNTIME_DRAIN_WAIT_TASKS: released lookup tasks did not finish", error);
            }
        }
        public async ValueTask DisposeAsync()
        {
            ReleasePending();
            if (!await DrainAsync()) throw new InvalidOperationException(WaitActive);
        }
    }
}
