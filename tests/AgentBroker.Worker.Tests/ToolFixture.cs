using AgentBroker.Core;
using AgentBroker.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol;

// Shared by the mailbox, wait and send checks: the real store, runtime and tool class over a manual
// clock. The clock fakes only GetUtcNow; timers and waits stay real, so lease and retention move by
// Advance while a blocking wait still ends on real elapsed time.
internal sealed class ToolFixture : IAsyncDisposable
{
    private readonly OwnedScratch scratch;
    internal ManualClock Clock { get; } = new();
    internal string Root { get; }
    internal BrokerStore Store { get; }
    internal BrokerRuntime Runtime { get; }
    internal DefaultHttpContext Context { get; } = new();
    internal BrokerTools Tools { get; }
    // A real clock (TimeProvider.System) instead of the manual one, for checks that a wait wakes at a real deadline.
    // Adapters and a caller resolver are for the whoami checks; every other check runs with neither.
    // Lane F: attachments null wires no attachment store (every pre-1.10.5 check); true or false wires one under Root\data,
    // enabled or not, so caller files can live elsewhere under Root.
    internal AgentBroker.Worker.Attachments.AttachmentStore? Attachments { get; }
    internal ToolFixture(string name, BrokerLimits? limits = null, TimeProvider? clock = null,
        IReadOnlyList<ILocalAgentAdapter>? adapters = null, ICallerProcessResolver? callers = null,
        IPeerFederation? federation = null, bool? attachments = null, AgentBroker.Worker.Attachments.AttachmentLimits? attachmentLimits = null)
    {
        scratch = OwnedScratch.Create(name);
        Root = scratch.Root;
        try
        {
            Store = new BrokerStore(Path.Combine(Root, "store"), limits, clock ?? Clock);
            Attachments = attachments is { } enabled
                ? new AgentBroker.Worker.Attachments.AttachmentStore(Path.Combine(Root, "data"), Store, enabled, clock ?? Clock, attachmentLimits) : null;
            Runtime = new BrokerRuntime(Store, federation ?? new NoPeers(), adapters ?? [], new SessionPreferences(Root), clock ?? Clock, callers)
                { Attachments = Attachments };
            Context.Items["agentbroker.identity"] = Store.BrokerId;
            Context.Items[WorkerApplication.AdmissionKey] = SenderPrincipal.SameWindowsUser;
            Tools = new BrokerTools(Runtime, new FixedHttpContextAccessor { HttpContext = Context });
        }
        catch
        {
            // N-bd-int-w3-31 (2): a throw while the store, attachments or runtime were built left the scratch root created
            // above behind. What was built is released and the root removed before the throw goes on.
            try { if (Runtime is not null) Runtime.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            finally { try { Store?.Dispose(); } finally { scratch.Dispose(); } }
            throw;
        }
    }
    // Each concurrent request owns its transport metadata. HttpContextAccessor uses a static
    // AsyncLocal holder, so separate instances still interfere when tests share one execution flow.
    internal (DefaultHttpContext Context, BrokerTools Tools) NewRequest()
    {
        var context = new DefaultHttpContext();
        if (Context.Items.TryGetValue("agentbroker.identity", out var identity))
            context.Items["agentbroker.identity"] = identity;
        if (Context.Items.TryGetValue(WorkerApplication.AdmissionKey, out var admission))
            context.Items[WorkerApplication.AdmissionKey] = admission;
        return (context, new BrokerTools(Runtime, new FixedHttpContextAccessor { HttpContext = context }));
    }
    private sealed class FixedHttpContextAccessor : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; }
    }
    internal BrokerSession Register(string label) => Runtime.RegisterPollingAgent(Guid.NewGuid(), Guid.NewGuid(), label, false);
    internal BrokerSession? Current(SessionAddress address) => Store.Directory().SingleOrDefault(session => session.Address == address);
    internal BrokerSession Native(string id) => new(new(Store.BrokerId, id, Guid.NewGuid()), "Synthetic native " + id, "codex",
        SessionCapabilities.Receive | SessionCapabilities.WakeIdle | SessionCapabilities.Reply, SessionActivity.Idle, Clock.GetUtcNow().AddMinutes(1));
    public async ValueTask DisposeAsync()
    {
        try { await Runtime.DisposeAsync(); }
        finally { try { Store.Dispose(); } finally { scratch.Dispose(); } }
    }

    internal static bool Refused(Action action, string code)
    {
        try { action(); return false; }
        catch (McpException error) { return error.Message == code; }
    }

    internal static async Task<bool> RefusedAsync(Func<Task> action, string code)
    {
        try { await action(); return false; }
        catch (McpException error) { return error.Message == code; }
    }

    internal sealed class ManualClock : TimeProvider
    {
        private long ticks = new DateTimeOffset(2026, 10, 26, 12, 0, 0, TimeSpan.Zero).Ticks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref ticks), TimeSpan.Zero);
        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref ticks, elapsed.Ticks);
    }

    private sealed class NoPeers : IPeerFederation
    {
        public IReadOnlyList<BrokerAdvertisement> Discovered => [];
        public IReadOnlyList<PairingOffer> PairingOffers => [];
        public BrokerAdvertisement LocalAdvertisement => throw new NotSupportedException();
        public Guid? AuthenticatePeer(HttpContext context) => null;
        public void MapEndpoints(WebApplication application) { }
        public Task StartAsync(CancellationToken token) => Task.CompletedTask;
        public Task RequestPairAsync(BrokerAdvertisement peer, CancellationToken token) => throw new NotSupportedException();
        public Task ApprovePairAsync(Guid requestId, CancellationToken token) => throw new NotSupportedException();
        public void RejectPair(Guid requestId) { }
        public void RevokePeer(Guid brokerId) { }
        public Task<PeerDirectory> GetDirectoryAsync(PeerTrust peer, CancellationToken token) => throw new NotSupportedException();
        public Task<MessageReceipt> SubmitAsync(PeerTrust peer, BrokerMessage message, CancellationToken token) => throw new NotSupportedException();
        public Task<MessageReceipt?> GetReceiptAsync(PeerTrust peer, Guid messageId, CancellationToken token) => Task.FromResult<MessageReceipt?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
