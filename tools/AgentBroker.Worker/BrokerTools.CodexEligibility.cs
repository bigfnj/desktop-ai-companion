using System.ComponentModel;
using System.Net;
using AgentBroker.Core;
using AgentBroker.Worker.Adapters;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AgentBroker.Worker;

public sealed record CodexThreadEligibility(Guid ThreadId, string Discovery, string? AdapterFailure, string CallerCheck,
    bool Listed, bool? Receive, bool? WakeIdle, string WakeStatus, string? WakeReason);

public sealed partial class BrokerTools
{
    internal const string InspectCodexThreadTool = "inspect_codex_thread";
    internal const string ReportThreadKey = "agentbroker.report-metadata-thread";

    [McpServerTool(Name = InspectCodexThreadTool, ReadOnly = true, Idempotent = true, OpenWorld = false),
     Description("Inspect discovery, inbox and idle-wake eligibility for one exact Codex thread on this workstation. CallerCheck verifies a call only when its own _meta.threadId matches the requested thread. A missing observation is reported as unknown. Returns no messages and grants no access or wake permission.")]
    public async Task<CodexThreadEligibility> InspectCodexThread(Guid threadId, CancellationToken cancellationToken)
    {
        var context = http.HttpContext;
        if (context is null || Caller != runtime.Store.BrokerId || context.Request.IsHttps ||
            context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address))
            throw new McpException("inspect_codex_thread is a local operation.");
        if (threadId == Guid.Empty) throw new McpException("A nonempty Codex thread ID is required.");
        if (runtime.CodexQueue is not { } queue)
            return new(threadId, "disabled", null, "not_checked", false, null, null, "disabled", "discovery_disabled");

        string callerCheck = "no_thread_metadata";
        if (context.Items[ReportThreadKey] is Guid declared)
            callerCheck = declared == threadId
                ? queue.VerifyCall(context, runtime.Store.BrokerId, threadId, cancellationToken, reportOnly: true).Result
                : "different_thread_metadata";
        string sessionId = CodexQueueAdapter.SessionIdOf(threadId);
        var listed = runtime.Store.Directory().SingleOrDefault(row => row.Address.BrokerId == runtime.Store.BrokerId &&
            row.Address.SessionId == sessionId && row.Adapter == queue.Id);
        var failure = runtime.NativeDiscoveryFailure(new(runtime.Store.BrokerId, sessionId, Guid.Empty));
        return await queue.DescribeThreadAsync(threadId, listed, failure, callerCheck, cancellationToken);
    }
}
