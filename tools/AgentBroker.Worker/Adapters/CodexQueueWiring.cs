using Microsoft.AspNetCore.Http;

namespace AgentBroker.Worker.Adapters;

// Lane 1109-q: the one place production picks lane V's implementations of CodexQueueContracts.cs. Lane V builds
// WindowsCodexQueueImageGate and WindowsCodexEnrollmentEvidence in parallel; until the integration merge brings them, this lane
// wires fail-closed stand-ins: every preflight is refused (image_identity_unavailable, so nothing is ever launched) and every
// enrollment is refused (caller_unresolved, so nothing is granted and whoami keeps no_native_session). INTEGRATION: replace
// the two bodies below with `new WindowsCodexQueueImageGate(workingDirectory)` and `new WindowsCodexEnrollmentEvidence()`.
// These are not copies of any contract type; they implement its interfaces and refuse.
internal static class CodexQueueWiring
{
    internal static ICodexQueueImageGate ImageGate(string workingDirectory) => new RefusingImageGate();
    internal static ICodexEnrollmentEvidence EnrollmentEvidence() => new RefusingEnrollmentEvidence();

    private sealed class RefusingImageGate : ICodexQueueImageGate
    {
        public ValueTask<CodexImageCheck> AcquireAsync(CodexQueueTarget target, CancellationToken stop) =>
            ValueTask.FromResult(new CodexImageCheck(null, "image_identity_unavailable"));
    }

    private sealed class RefusingEnrollmentEvidence : ICodexEnrollmentEvidence
    {
        public CodexEnrollmentCheck Check(HttpContext request, Guid localBrokerId, Guid metadataThreadId, CodexQueueTarget target,
            CancellationToken stop) => new(CodexEnrollmentRoute.None, "caller_unresolved");
    }
}
