using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBroker.Core;

// Local admission evidence. It is never taken from a BrokerMessage, a session registration or a peer's receipt.
public enum SenderPrincipal { Legacy, Unverified, SameWindowsUser, StdioOrigin, BrokerToken, PairedBroker, PairedMailboxOnly }

// These observations describe a local check. Only Principal participates in admission.
public enum LocalSenderRefusal { Unobserved, CallerUnresolved, DirectUnverified, BridgeUnverified, PublisherUnverified }
public enum SenderPublisherCache { NotConsulted, Hit, Miss }
public readonly record struct LocalSenderAssessment(SenderPrincipal Principal,
    LocalSenderRefusal Refusal = LocalSenderRefusal.Unobserved, SenderPublisherCache Cache = SenderPublisherCache.NotConsulted);

public static class SenderAdmission
{
    public const string UnverifiedReason = "sender_unverified_mailbox_only";
    public const string PeerSupportRequired = "peer_mailbox_only_required";
    public const string PairedMailboxReason = "peer_mailbox_only";
    public const string UnverifiedRefusal = "recipient_receipt_unverified";
    public const string LegacyReason = "sender_legacy_mailbox_only";
    public const string ConversationReason = "reply_to_mailbox_only";
    public const string IncompleteReason = "sender_publication_incomplete";
    public const string EvidenceReason = "sender_evidence_unavailable";

    public static bool CanActuate(SenderPrincipal principal) => principal is SenderPrincipal.SameWindowsUser
        or SenderPrincipal.StdioOrigin or SenderPrincipal.BrokerToken or SenderPrincipal.PairedBroker;

    internal static string? MailboxReason(SenderPrincipal principal, bool protectedConversation = false) =>
        principal == SenderPrincipal.Legacy ? LegacyReason : principal == SenderPrincipal.PairedMailboxOnly ? PairedMailboxReason :
        !CanActuate(principal) ? UnverifiedReason :
        protectedConversation ? ConversationReason : null;

    // An admission belongs to one broker and the complete original message. Length-delimited JSON fields
    // keep session strings unambiguous. A tombstone supplies the original text hash after acknowledgement.
    internal static string Fingerprint(Guid broker, BrokerMessage message, string? tombstoneTextHash = null)
    {
        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartArray();
            writer.WriteNumberValue(1);
            writer.WriteStringValue(broker);
            writer.WriteStringValue(message.Id);
            writer.WriteStringValue(message.ConversationId);
            if (message.ReplyTo is Guid parent) writer.WriteStringValue(parent); else writer.WriteNullValue();
            WriteAddress(message.Sender);
            WriteAddress(message.Recipient);
            writer.WriteNumberValue(message.CreatedAt.UtcTicks);
            writer.WriteNumberValue(message.ExpiresAt.UtcTicks);
            writer.WriteNumberValue(message.RemainingReplies);
            writer.WriteStringValue(tombstoneTextHash?.ToUpperInvariant() ??
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(message.Text))));
            // Ordinary messages retain their original identity bytes across upgrades.
            if (message.AmendsMessageId is Guid predecessor) writer.WriteStringValue(predecessor);
            writer.WriteEndArray();

            void WriteAddress(SessionAddress address)
            {
                writer.WriteStringValue(address.BrokerId);
                writer.WriteStringValue(address.SessionId);
                writer.WriteStringValue(address.Incarnation);
            }
        }
        return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, checked((int)bytes.Length))));
    }
}
