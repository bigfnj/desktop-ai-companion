using AgentBroker.Core;
using System.Text;
using System.Text.Json.Serialization;

namespace AgentBroker.Worker;

/// <summary>
/// What the sender's tools return (send, send_message, reply_to_message, wait_for_receipt, get_message_receipt) instead of
/// the stored MessageReceipt (N-broker-compact-receipts-01). Every poll of a receipt used to hand the message text, up to
/// 16 KiB, back to the agent that wrote it. The shape is the receipt's own, nested the same way, so a client that reads
/// message.id, message.sender, message.recipient or status reads them unchanged; only message.text is left out, unless
/// get_message_receipt is asked for it (includeText). Readers keep the full MessageReceipt: wait_for_messages, read_inbox
/// and wait_for_reply. Refused: a flat new shape, which would have broken the channel bridge and the collaboration helper,
/// both of which read message.recipient or message.sender from get_message_receipt.
/// The extra members describe the receipt and are never stored. TextBytes is the text's length in UTF-8 bytes (the unit of
/// the 16 KiB limit), null once the broker no longer holds it (an acknowledged Delivered or Refused message this
/// workstation sent: its tombstone keeps only a hash). ReadAt is this broker's clock when the receipt was read, so the
/// receipt tells its own age (N-broker-busy-visibility-01): ReadAt minus UpdatedAt is how long a Submitted or Held receipt
/// has held its status, or how long ago an Accepted one was last attempted. BusySince describes the current native
/// recipient's observed busy run: either a typed busy deferral or current native discovery. A Submitted message may
/// carry the latter observation too; it is neither progress nor a task-completion signal. EngineBinding
/// is what the native adapter observed about the recipient's engine at the message's latest attempt (report only,
/// N-agentbroker-code-owner-provenance-01: nothing was refused or routed on it); like BusySince, process-local.
/// </summary>
public sealed record SenderReceipt(SenderReceiptMessage Message, MessageStatus Status, DateTimeOffset UpdatedAt,
    string? Reason, int Attempts, int? TextBytes, DateTimeOffset ReadAt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? BusySince = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EngineBinding? EngineBinding = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WaitReasonObservation[]? Waits = null)
{
    internal static SenderReceipt From(MessageReceipt receipt, DateTimeOffset readAt, bool includeText = false,
        DateTimeOffset? busySince = null, EngineBinding? engine = null, WaitReasonObservation[]? waits = null)
    {
        var message = receipt.Message;
        // An empty text is always a tombstone: real message text is never empty or whitespace (BrokerStore.FindReceipt).
        bool held = !string.IsNullOrEmpty(message.Text);
        return new(new(message.Id, message.ConversationId, message.ReplyTo, message.Sender, message.Recipient,
                message.CreatedAt, message.ExpiresAt, message.RemainingReplies, includeText ? message.Text : null)
                { AmendsMessageId = message.AmendsMessageId },
            receipt.Status, receipt.UpdatedAt, receipt.Reason, receipt.Attempts,
            held ? Encoding.UTF8.GetByteCount(message.Text) : null, readAt, busySince, engine, waits);
    }
}

/// <summary>The receipt's message without its text (see <see cref="SenderReceipt"/>); Text only when asked for.</summary>
public sealed record SenderReceiptMessage(Guid Id, Guid ConversationId, Guid? ReplyTo, SessionAddress Sender, SessionAddress Recipient,
    DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, int RemainingReplies,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? AmendsMessageId { get; init; }
}
