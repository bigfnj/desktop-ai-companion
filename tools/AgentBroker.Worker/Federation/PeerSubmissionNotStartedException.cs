namespace AgentBroker.Worker.Federation;

// Only the transport creates this proof, for a request that failed before its connect callback handed HTTP a connected
// socket (a refused or unanswered connect, or a request ended while still connecting). A generic HTTP failure,
// a TLS failure after connect, or an interrupted response cannot establish non-submission.
internal sealed class PeerSubmissionNotStartedException(Guid brokerId, Exception inner)
    : IOException("The paired connection failed before an HTTP request could start.", inner)
{
    internal Guid BrokerId { get; } = brokerId;
}
