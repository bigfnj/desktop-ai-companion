using AgentBroker.CodexDesktopAdapter;
using Microsoft.AspNetCore.Http;

namespace AgentBroker.Worker.Adapters;

// Constructed from one observed writer-lock holder and the home where its lock was found.
internal sealed record CodexQueueTarget(Guid ThreadId, string CodexHome, CodexEngine Engine, string ImagePath);

internal enum CodexEnrollmentRoute { None, DirectHttp, StdioBridge }
internal sealed record CodexEnrollmentCheck(CodexEnrollmentRoute Route, string Reason);

internal interface ICodexEnrollmentEvidence
{
    CodexEnrollmentCheck Check(HttpContext request, Guid localBrokerId,
        Guid metadataThreadId, CodexQueueTarget target, CancellationToken stop);
}

internal interface ICodexQueueImageGate
{
    ValueTask<CodexImageCheck> AcquireAsync(CodexQueueTarget target, CancellationToken stop);
}

internal sealed record CodexImageCheck(IHeldCodexQueueImage? Image, string Reason);

internal interface IHeldCodexQueueImage : IDisposable
{
    // Single use. Returning the task completes the synchronous decision to run the fixed notice.
    // A caller may then release its admission lock and await completion outside that lock.
    Task<CodexQueueRun> RunNoticeAsync(TimeSpan timeout, CancellationToken stop);
}

internal enum CodexQueueRunState { NotStarted, Exited, TimedOut, Indeterminate }
internal sealed record CodexQueueRun(CodexQueueRunState State, int? ExitCode,
    string StandardOutput, bool OutputTruncated, string Reason);
