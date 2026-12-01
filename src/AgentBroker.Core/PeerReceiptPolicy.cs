namespace AgentBroker.Core;

/// <summary>Normalizes refusal reasons received from the authenticated peer. An unverified recipient refusal
/// limits automatic delivery of its sender notice.</summary>
public static class PeerReceiptPolicy
{
    public const string SenderClockAhead = "sender_clock_ahead";

    public static string? KnownRefusalReason(string? reason) => reason is "recipient_replaced" or
        "recipient_unavailable" or "recipient_cannot_receive" or "private_session" or "recipient_queue_full" or "message_limit" or SenderAdmission.UnverifiedRefusal
        ? reason : null;

    /// <summary>Preserves the peer's explicit recipient acknowledgement and recognized refusal codes.
    /// An unknown reason belongs to the paired broker and is recorded as <c>peer_receipt</c>.</summary>
    public static string ReconciledRefusalReason(string? reason) => reason is "recipient_receipt" or SenderAdmission.UnverifiedRefusal
        ? reason : KnownRefusalReason(reason) ?? "peer_receipt";
}
