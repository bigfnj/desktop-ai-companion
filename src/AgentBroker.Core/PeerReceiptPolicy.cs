namespace AgentBroker.Core;

/// <summary>Known peer refusal metadata only; never a routing or admission decision.</summary>
public static class PeerReceiptPolicy
{
    public static string? KnownRefusalReason(string? reason) => reason is "recipient_replaced" or
        "recipient_unavailable" or "recipient_cannot_receive" or "private_session" or "recipient_queue_full" or "message_limit"
        ? reason : null;

    /// <summary>The reason a paired broker's reconciled Refused receipt is recorded under. Only <c>recipient_receipt</c>, which
    /// every release records for a recipient's own Refused acknowledgement, names the recipient; a known refusal passes
    /// through; anything else (that broker's own pre-delivery refusal such as <c>adapter_unavailable</c> or
    /// <c>native_admission_refused</c>, a newer code, malformed or absent text) is the paired broker's, recorded as
    /// <c>peer_receipt</c> as an unknown refusal in its forward answer already is (N-audit-1106-060).</summary>
    public static string ReconciledRefusalReason(string? reason) => reason is "recipient_receipt"
        ? "recipient_receipt" : KnownRefusalReason(reason) ?? "peer_receipt";
}
