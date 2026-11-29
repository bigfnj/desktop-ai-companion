namespace AgentBroker.Core;

// Store-level fixtures supply authenticated synthetic principals. Production callers must supply transport evidence.
internal static class SyntheticSenderAdmission
{
    private static SenderPrincipal Principal(BrokerStore store, Guid broker) =>
        broker == store.BrokerId ? SenderPrincipal.SameWindowsUser : SenderPrincipal.PairedBroker;

    internal static MessageReceipt Accept(this BrokerStore store, BrokerMessage message, Guid authenticatedBroker) =>
        store.Accept(message, authenticatedBroker, Principal(store, authenticatedBroker));

    internal static MessageReceipt RecordRecipientReceipt(this BrokerStore store, Guid messageId, SessionAddress recipient,
        Guid authenticatedBroker, MessageStatus outcome) =>
        store.RecordRecipientReceipt(messageId, recipient, authenticatedBroker, outcome, Principal(store, authenticatedBroker));

    internal static MessageReceipt AcceptReply(this BrokerStore store, Guid originalMessageId, Guid messageId, string text, Guid authenticatedBroker) =>
        store.AcceptReply(originalMessageId, messageId, text, authenticatedBroker, Principal(store, authenticatedBroker));

    internal static MessageReceipt Send(this BrokerStore store, SessionAddress sender, SessionAddress recipient, Guid messageId, string text,
        Guid? conversationId, int lifetimeMinutes, Guid authenticatedBroker) =>
        store.Send(sender, recipient, messageId, text, conversationId, lifetimeMinutes, authenticatedBroker, Principal(store, authenticatedBroker));
}
