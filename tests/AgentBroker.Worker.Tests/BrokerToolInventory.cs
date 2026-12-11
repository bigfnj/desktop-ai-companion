using System.Text.Json;

internal static class BrokerToolInventory
{
    private static readonly string[] ExpectedNames =
    [
        "acknowledge_message", "fetch_attachment", "get_agent_guide", "get_message_receipt",
        "inspect_codex_thread", "list_sessions", "read_inbox", "read_inbox_page", "read_native_recovery",
        "register_agent", "reply_to_message", "send", "send_message", "send_with_attachments",
        "set_session_declaration", "set_session_title", "wait_for_messages", "wait_for_receipt", "wait_for_reply", "whoami"
    ];

    internal static bool Matches(IEnumerable<JsonElement> tools) =>
        tools.Select(tool => tool.GetProperty("name").GetString()).Order(StringComparer.Ordinal)
            .SequenceEqual(ExpectedNames, StringComparer.Ordinal);
}
