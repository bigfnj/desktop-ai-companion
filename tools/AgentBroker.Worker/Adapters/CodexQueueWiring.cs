namespace AgentBroker.Worker.Adapters;

// Lane 1109-q, completed at the 1.10.9 integration: the one place production picks lane V's implementations of
// CodexQueueContracts.cs. The image gate verifies the live holder engine's signed running image on held handles and launches only
// the fixed notice in a private job (WindowsCodexQueueImageGate); the evidence binds a call's thread to the verified socket owner
// and, for the stdio bridge, to its engine-created input channel (WindowsCodexEnrollmentEvidence). Tests never call these two:
// they inject fakes of the contract interfaces.
internal static class CodexQueueWiring
{
    internal static ICodexQueueImageGate ImageGate(string workingDirectory) => new WindowsCodexQueueImageGate(workingDirectory);
    internal static ICodexEnrollmentEvidence EnrollmentEvidence() => new WindowsCodexEnrollmentEvidence();
}
