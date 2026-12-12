using AgentBroker.Core;
using AgentBroker.Protocol;
using AgentBroker.Worker.Federation;
using AgentBroker.Worker.Security;
using AgentBroker.Worker.Adapters;
using AgentBroker.CodexDesktopAdapter;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using ModelContextProtocol.AspNetCore;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace AgentBroker.Worker;

public sealed class WorkerApplication : IAsyncDisposable
{
    // Kestrel's request body limit. The --mcp-call client bounds the body it encodes by the same value before it connects.
    internal const int MaximumRequestBodyBytes = 128 * 1024;
    private readonly BrokerIdentity identity;
    private readonly DateTimeOffset certificateRenewalDueAt;
    private readonly CancellationTokenSource lifetime = new();
    private readonly byte[] localToken = RandomNumberGenerator.GetBytes(32);
    private Task? parentWatch;
    private Task? certificateWatch;
    private LocalControlServer? control;
    private readonly McpActivityTracker mcpActivity;
    private readonly CancellationTokenRegistration mcpStarted, mcpStopping, waitStopping;
    private int disposed;
    private int certificateRenewalRequested;
    private int shutdownCleanupFailed;
    private int externalStopRequested;
    public WebApplication Application { get; }
    public BrokerRuntime Runtime { get; }
    public WorkerOptions Options { get; }
    public string LocalAccessToken => Convert.ToHexString(localToken);
    public McpStatusView McpStatus => mcpActivity.Snapshot();
    internal McpActivityTracker McpActivity => mcpActivity;
    internal DateTimeOffset CertificateRenewalDueAt => certificateRenewalDueAt;
    internal bool CertificateRenewalRequested => Volatile.Read(ref certificateRenewalRequested) != 0;
    internal bool ShutdownCleanupFailed => Volatile.Read(ref shutdownCleanupFailed) != 0;
    internal bool ExternalStopRequested => Volatile.Read(ref externalStopRequested) != 0;
    // Read-only LAN observations for status: network category, this worker's rule, inbound evidence.
    public LanProfileMonitor LanProfile { get; } = new(new WindowsLanProfileProbe());

    private WorkerApplication(WebApplication application, BrokerRuntime runtime,
        BrokerIdentity identity, WorkerOptions options, McpActivityTracker mcpActivity)
    {
        Application = application; Runtime = runtime; this.identity = identity; Options = options;
        certificateRenewalDueAt = identity.RenewalDueAt;
        this.mcpActivity = mcpActivity;
        mcpStarted = application.Lifetime.ApplicationStarted.Register(static state => ((McpActivityTracker)state!).SetReady(true), mcpActivity);
        mcpStopping = application.Lifetime.ApplicationStopping.Register(static state => ((McpActivityTracker)state!).SetReady(false), mcpActivity);
        waitStopping = application.Lifetime.ApplicationStopping.Register(static state => ((BrokerRuntime)state!).StopWaits(), runtime);
    }

    public static Task<WorkerApplication> CreateAsync(WorkerOptions options,
        IReadOnlyList<ILocalAgentAdapter>? adapters = null, CancellationToken token = default) =>
        CreateCoreAsync(options, adapters, TimeProvider.System, token);

    internal static Task<WorkerApplication> CreateAsync(WorkerOptions options,
        IReadOnlyList<ILocalAgentAdapter>? adapters, TimeProvider clock, CancellationToken token = default) =>
        CreateCoreAsync(options, adapters, clock, token);

    private static async Task<WorkerApplication> CreateCoreAsync(WorkerOptions options,
        IReadOnlyList<ILocalAgentAdapter>? adapters, TimeProvider clock, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(clock);
        token.ThrowIfCancellationRequested(); options.Validate();
        var store = new BrokerStore(Path.Combine(options.DataDirectory, "store"),
            new BrokerLimits(DefaultMessageLifetimeMinutes: options.DefaultMessageLifetimeMinutes), clock);
        BrokerIdentity? identity = null;
        IPeerFederation? federation = null;
        IReadOnlyList<ILocalAgentAdapter>? nativeAdapters = null;
        BrokerRuntime? runtime = null;
        WebApplication? app = null;
        WorkerApplication? worker = null;
        try
        {
            identity = BrokerIdentity.LoadOrCreate(options.DataDirectory, store.BrokerId);
            // Lane F: one attachment store for the federation routes, the tools and the retention sweep.
            var attachments = new AgentBroker.Worker.Attachments.AttachmentStore(options.DataDirectory, store, options.EnableAttachments, clock);
            federation = new PeerFederation(store, identity, options, enableDiscovery: options.EnableBrokerDiscovery) { Attachments = attachments };
            nativeAdapters = adapters ?? CreateNativeAdapters(options, store);
            runtime = new BrokerRuntime(store, federation, nativeAdapters, new SessionPreferences(options.DataDirectory), clock);
            runtime.Attachments = attachments;
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            { Args = [], ContentRootPath = AppContext.BaseDirectory, EnvironmentName = "Production" });
            builder.Logging.ClearProviders(); // Neither message text nor credentials enter request logs.
            builder.Configuration.Sources.Clear();
            builder.WebHost.ConfigureKestrel(server =>
            {
                server.AddServerHeader = false;
                server.Limits.MaxRequestBodySize = MaximumRequestBodyBytes;
                server.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
                server.Limits.MaxConcurrentConnections = 128;
                server.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
                server.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
                server.Listen(IPAddress.Loopback, options.LoopbackPort);
                if (options.EnableLan)
                    server.Listen(options.LanListenAddress, options.LanPort, listener => listener.UseHttps(https =>
                    {
                        https.ServerCertificate = identity.Certificate;
                        https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                        // Unknown certificates can reach only identity/pairing routes. Every data route
                        // checks the current paired identity and exact pin again for each request.
                        https.ClientCertificateValidation = (certificate, _, _) => certificate is not null &&
                            certificate.NotBefore.ToUniversalTime() <= DateTime.UtcNow &&
                            certificate.NotAfter.ToUniversalTime() >= DateTime.UtcNow;
                    }));
            });
            builder.Services.AddSingleton(runtime);
            builder.Services.AddSingleton(options);
            builder.Services.AddHttpContextAccessor();
            var mcpActivity = new McpActivityTracker();
            var mcpFilters = new McpActivityFilters(mcpActivity, store.BrokerId, runtime);
            // The instructions card reaches HTTP clients directly and Codex through the verbatim stdio bridge.
            builder.Services.AddMcpServer(server =>
            {
                server.ServerInstructions = BrokerInstructions.Text;
                server.ServerInfo = new() { Name = "AgentBroker.Worker", Version = AgentBrokerVersion.Current };
                server.Capabilities ??= new();
                server.Capabilities.Experimental ??= new Dictionary<string, object>();
                server.Capabilities.Experimental[BrokerBuildIdentity.Capability] = BrokerBuildIdentity.Describe("worker");
                server.Capabilities.Experimental["agentbroker/guide"] = AgentGuide.Capability();
            }).WithHttpTransport(transport =>
                transport.SessionMode = HttpServerSessionMode.Stateless).WithTools<BrokerTools>(McpToolJson.Create())
                .WithTools<AgentGuide>(McpToolJson.Create()).WithResources<AgentGuide>().WithPrompts<AgentGuide>()
                .WithMessageFilters(filters => filters.AddIncomingFilter(mcpFilters.Incoming()).AddOutgoingFilter(mcpFilters.Outgoing()))
                .WithRequestFilters(filters => filters.AddListToolsFilter(mcpFilters.ListTools()).AddCallToolFilter(mcpFilters.CallTool()));
            app = builder.Build();
            worker = new WorkerApplication(app, runtime, identity, options, mcpActivity);
            runtime.FatalError += app.Lifetime.StopApplication;
            worker.control = new LocalControlServer(worker);
            worker.ConfigureRoutes();
            return worker;
        }
        catch
        {
            if (worker is not null) await CleanupAsync("worker", () => worker.DisposeAsync().AsTask());
            else
            {
                if (app is not null) await CleanupAsync("web-app", () => app.DisposeAsync().AsTask());
                if (runtime is not null) await CleanupAsync("runtime", () => runtime.DisposeAsync().AsTask());
                else if (nativeAdapters is not null)
                    foreach (var adapter in nativeAdapters) await CleanupAsync("adapter:" + adapter.Id, () => adapter.DisposeAsync().AsTask());
                if (federation is not null) await CleanupAsync("federation", () => federation.DisposeAsync().AsTask());
                identity?.Dispose(); store.Dispose();
            }
            throw;
        }

        static async Task CleanupAsync(string component, Func<Task> action)
        {
            try { await action(); }
            catch (Exception error) { Console.Error.WriteLine(StartupCleanupFailure(component, error)); }
        }
    }

    // The component and the exception's type, never its message (which can carry a path). The bare line read the same for
    // the startup-cleanup test's deliberate adapter failure and for a real dispose defect (N-bd-w4-coordinator-01).
    internal static string StartupCleanupFailure(string component, Exception error) =>
        "agentbroker: startup_cleanup_failed component=" + component + " type=" + error.GetType().Name;

    internal static IReadOnlyList<ILocalAgentAdapter> CreateNativeAdapters(WorkerOptions options, BrokerStore? store = null)
    {
        var adapters = new List<ILocalAgentAdapter>();
        // Lane 1109-q (D1): production no longer constructs the codex-ipc router adapter (CodexNativeAdapter). The Codex builds
        // observed in the marathon-1107 research did not serve its pipe; its code and checks stay in the tree, and tests still
        // construct it (docs/DESIGN-REGISTER.md, lane/1109-q). Codex
        // chats are addressed by their writer locks and woken only through the engine's queue command, behind the
        // default-off queue-wake switch (D5); the old switches opt nothing in.
        if (options.EnableCodexNativeDiscovery) adapters.Add(new CodexQueueAdapter(
            new WindowsCodexLockSource(options.AdditionalCodexHomes),
            CodexQueueWiring.ImageGate(Path.Combine(options.DataDirectory, "codex-queue")),
            new CodexWakeGrantStore(options.DataDirectory),
            store is null ? null : new CodexQueueStoreView(store),
            options.EnableCodexQueueWake,
            CodexQueueWiring.EnrollmentEvidence()));
        if (options.EnableClaudeNativeDiscovery) adapters.Add(new ClaudeNativeAdapter(options.EnableClaudePeerCredentials,
            options.EnableClaudeUpdateTolerantDelivery));
        return adapters;
    }

    private void ConfigureRoutes()
    {
        Application.Use(async (context, next) =>
        {
            // Before any refusal: a request that arrived over the LAN listener proves reachability even when
            // it is then refused, which is what separates "observed reachable" from "rule configured".
            if (context.Request.IsHttps) LanProfile.ObserveInbound(context.Connection.RemoteIpAddress, context.Connection.LocalIpAddress);
            // Agent connections are native clients. Browsers and DNS aliases are not implicit local authority.
            if (context.Request.Headers.ContainsKey("Origin"))
            { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
            if (!context.Request.IsHttps)
            {
                if (context.Connection.RemoteIpAddress is null || !IPAddress.IsLoopback(context.Connection.RemoteIpAddress) ||
                    !IsLoopbackAuthority(context.Request.Host, context.Connection.LocalPort))
                { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
                if (!Options.AllowUnauthenticatedLoopback && !ValidLocalToken(context.Request.Headers.Authorization.ToString()))
                { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
                if (!Options.AllowUnauthenticatedLoopback) context.Items[AdmissionKey] = SenderPrincipal.BrokerToken;
                context.Response.Headers[ChannelAdmissionHeader] = "1";
                context.Items["agentbroker.identity"] = Runtime.Store.BrokerId;
            }
            else if (context.Request.Path.StartsWithSegments("/mcp"))
            {
                var peer = Runtime.Federation.AuthenticatePeer(context);
                if (peer is null) { context.Response.StatusCode = StatusCodes.Status403Forbidden; return; }
                context.Items[AdmissionKey] = SenderPrincipal.PairedBroker;
                context.Items["agentbroker.identity"] = peer.Value;
            }
            try { await next(); }
            catch (BrokerException e)
            {
                if (context.Response.HasStarted) { context.Abort(); return; }
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                await context.Response.WriteAsJsonAsync(new { error = e.Code }, context.RequestAborted);
            }
        });
        Runtime.Federation.MapEndpoints(Application);
        Application.MapMcp("/mcp");
    }

    // The loopback listener answers exactly two authorities, both naming its own port: the literal address, and
    // localhost, which a managed Claude Code allowlist can admit (serverUrl http://localhost*) where it refuses
    // 127.0.0.1 (owner decision 2026-10-27, N-bus-04). Every other name stays refused: a name the requester controls
    // can be rebound to 127.0.0.1 (DNS rebinding) and must not inherit loopback authority. Another port's authority
    // is refused too, because it is not this listener. Names compare case-insensitively (RFC 9110); a Host without
    // a port means http's port 80. Refused alternative: ASP.NET Core's HostFiltering, whose AllowedHosts excludes ports.
    private static bool IsLoopbackAuthority(HostString host, int listenerPort)
    {
        bool knownName = host.Host == "127.0.0.1" || string.Equals(host.Host, "localhost", StringComparison.OrdinalIgnoreCase);
        return knownName && (host.Port ?? 80) == listenerPort;
    }

    internal static readonly object AdmissionKey = new();
    internal const string ChannelAdmissionHeader = "X-AgentBroker-Verified-Wait";

    private bool ValidLocalToken(string authorization)
    {
        if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal) || authorization.Length != 7 + localToken.Length * 2) return false;
        try
        {
            var supplied = Convert.FromHexString(authorization[7..]);
            try { return CryptographicOperations.FixedTimeEquals(supplied, localToken); }
            finally { CryptographicOperations.ZeroMemory(supplied); }
        }
        catch (FormatException) { return false; }
    }

    public async Task StartAsync(CancellationToken token = default)
    {
        await Application.StartAsync(token);
        await Runtime.Federation.StartAsync(lifetime.Token);
        control!.Start();
        Runtime.Start(lifetime.Token);
        if (Options.ParentPid > 0) parentWatch = WatchParentAsync(lifetime.Token);
        certificateWatch = WatchCertificateAsync(lifetime.Token);
    }

    private async Task WatchCertificateAsync(CancellationToken token)
    {
        try
        {
            // Startup has already renewed a due certificate. Never replace a certificate held by live listeners.
            while (true)
            {
                await Task.Delay(TimeSpan.FromHours(1), token);
                if (RequestCertificateRenewal(DateTimeOffset.UtcNow)) return;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal bool RequestCertificateRenewal(DateTimeOffset now)
    {
        if (!WorkerLifetime.RenewalIsDue(now, CertificateRenewalDueAt) ||
            Application.Lifetime.ApplicationStopping.IsCancellationRequested ||
            Interlocked.CompareExchange(ref certificateRenewalRequested, 1, 0) != 0) return false;
        Application.Lifetime.StopApplication();
        return true;
    }

    internal void RequestExternalStop()
    {
        Interlocked.Exchange(ref externalStopRequested, 1);
        Application.Lifetime.StopApplication();
    }

    private async Task WatchParentAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                if (!WorkerLifetime.ParentIsAlive(Options)) { RequestExternalStop(); return; }
                await Task.Delay(TimeSpan.FromSeconds(1), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        mcpActivity.SetReady(false);
        lifetime.Cancel();
        try
        {
            if (control is not null) await CleanAsync(() => control.DisposeAsync().AsTask());
            await CleanAsync(() => Runtime.DisposeAsync().AsTask());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await CleanAsync(() => Application.StopAsync(deadline.Token));
            if (parentWatch is not null) await CleanAsync(() => parentWatch);
            if (certificateWatch is not null) await CleanAsync(() => certificateWatch);
            await CleanAsync(() => Runtime.Federation.DisposeAsync().AsTask());
            await CleanAsync(() => Application.DisposeAsync().AsTask());
        }
        finally
        {
            Runtime.Store.Dispose(); identity.Dispose();
            mcpStarted.Dispose(); mcpStopping.Dispose(); waitStopping.Dispose();
            CryptographicOperations.ZeroMemory(localToken); lifetime.Dispose();
        }
        async Task CleanAsync(Func<Task> action)
        {
            try { await action(); }
            catch (Exception)
            {
                Interlocked.Exchange(ref shutdownCleanupFailed, 1);
                Console.Error.WriteLine("agentbroker: shutdown_cleanup_failed");
            }
        }
    }
}
