namespace AgentBroker.Worker.Adapters;

// Lane 1109-q, completed at the 1.10.9 integration: the one place production picks lane V's implementations of
// CodexQueueContracts.cs. The image gate verifies the live holder engine's signed running image on held handles and launches only
// the fixed notice in a private job (WindowsCodexQueueImageGate); the evidence binds a call's thread to the verified socket owner
// and, for the stdio bridge, to its engine-created input channel (WindowsCodexEnrollmentEvidence). Tests inject fakes of the
// contract interfaces; the one exception is a fresh child process that only constructs the evidence, to check the worker image
// reference is taken at construction (ElevatedCodexWakeChecks, WORKER_IMAGE_ACQUIRED_AT_CONSTRUCTION).
internal static class CodexQueueWiring
{
    internal static ICodexQueueImageGate ImageGate(string workingDirectory) => new WindowsCodexQueueImageGate(workingDirectory);
    internal static ICodexEnrollmentEvidence EnrollmentEvidence() => new WindowsCodexEnrollmentEvidence();
}
