using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AgentBroker.Core;
using AgentBroker.Worker.Adapters;

internal static class AgentGuideProtocolChecks
{
    internal static async Task RunAsync(Action<bool, string> check, string guide)
    {
        var served = Table(guide, "| Exit | Meaning and next step |");
        var human = WatcherHtml();
        string[] exits = ["0", "2", "20", "21", "22", "23", "24", "25", "26"];
        check(served.Select(row => row.Key).Order(StringComparer.Ordinal).SequenceEqual(exits) &&
            served.OrderBy(row => row.Key, StringComparer.Ordinal).SequenceEqual(human.OrderBy(row => row.Key, StringComparer.Ordinal)),
            "GUIDE_WATCHER_TABLE_PARITY: the served and human guides give each of the nine watcher exits the same meaning and next step");

        var definitions = Table(guide, "| refusalCategory | Meaning |");
        check(await RefusalsMatchAsync(definitions),
            "GUIDE_REFUSAL_CATEGORIES: each local assessment writes the category defined for it in the served guide");

        string spacing = $"{CodexQueueAdapter.PerThreadSpacing.TotalSeconds} seconds between attempts for a chat";
        string hourly = $"{CodexQueueAdapter.PerThreadHourly} per chat per hour and {CodexQueueAdapter.GlobalHourly} per hour across chats";
        string outstanding = $"{CodexQueueAdapter.OutstandingWindow.TotalMinutes}-minute window";
        string[] paragraphs = guide.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        bool described = paragraphs.Count(paragraph => paragraph.Contains("`codex_wake_rate_limited`", StringComparison.Ordinal) &&
            paragraph.Contains("wake launch attempts during this worker's lifetime", StringComparison.Ordinal) &&
            paragraph.Contains(spacing, StringComparison.Ordinal) && paragraph.Contains(hourly, StringComparison.Ordinal) &&
            paragraph.Contains("`codex_wake_outstanding`", StringComparison.Ordinal) && paragraph.Contains(outstanding, StringComparison.Ordinal)) == 1;
        check(described && await CodexEngineQueueWakeChecks.LaunchAttemptConsumesSlotAsync(),
            "GUIDE_CODEX_LIMITS: the guide reflects launch attempts, same-chat spacing, both hourly ceilings and the outstanding window");
    }

    private static List<(string Key, string Meaning)> Table(string markdown, string header)
    {
        var lines = markdown.ReplaceLineEndings("\n").Split('\n');
        int start = Array.IndexOf(lines, header);
        if (start < 0 || Array.LastIndexOf(lines, header) != start || start + 1 >= lines.Length || lines[start + 1] != "| --- | --- |") return [];
        List<(string, string)> rows = [];
        foreach (string line in lines.Skip(start + 2).TakeWhile(line => line.StartsWith('|')))
        {
            var cells = line.Split('|', StringSplitOptions.TrimEntries);
            if (cells.Length != 4 || cells[0] != "" || cells[3] != "" || cells[1].Length == 0 || cells[2].Length == 0) return [];
            rows.Add((cells[1], cells[2].Replace("`", "", StringComparison.Ordinal)));
        }
        return rows;
    }

    private static List<(string Key, string Meaning)> WatcherHtml()
    {
        using var resource = typeof(AgentGuideProtocolChecks).Assembly.GetManifestResourceStream("AgentBroker.Tests.ModuleGuide.html");
        if (resource is null) return [];
        using var reader = new StreamReader(resource);
        var tables = Regex.Matches(reader.ReadToEnd(), "<table id=\"watcher-exits\">.*?</table>", RegexOptions.Singleline);
        if (tables.Count != 1) return [];
        try
        {
            var rows = XElement.Parse(tables[0].Value).Elements("tr").ToArray();
            if (rows.Length == 0 || !rows[0].Elements("th").Select(cell => cell.Value).SequenceEqual(["Exit", "Meaning and next step"])) return [];
            List<(string, string)> values = [];
            foreach (var row in rows.Skip(1))
            {
                var cells = row.Elements("td").ToArray();
                if (cells.Length != 2) return [];
                values.Add((cells[0].Value, cells[1].Value));
            }
            return values;
        }
        catch (XmlException) { return []; }
    }

    private static async Task<bool> RefusalsMatchAsync(List<(string Key, string Meaning)> definitions)
    {
        await using var fixture = new ToolFixture("guide-refusals");
        var sender = fixture.Register("Synthetic guide sender");
        var recipient = fixture.Register("Synthetic guide recipient");
        var now = fixture.Clock.GetUtcNow();
        var ids = new Dictionary<Guid, LocalSenderRefusal>();
        foreach (var refusal in Enum.GetValues<LocalSenderRefusal>())
        {
            var message = new BrokerMessage(Guid.NewGuid(), Guid.NewGuid(), null, sender.Address, recipient.Address,
                "Synthetic diagnostic example.", now, now.AddMinutes(5));
            fixture.Store.Accept(message, fixture.Store.BrokerId, new LocalSenderAssessment(SenderPrincipal.Unverified, refusal));
            ids.Add(message.Id, refusal);
        }
        var events = File.ReadLines(Path.Combine(fixture.Root, "store", "broker-events.jsonl")).Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Where(e => e.TryGetProperty("event", out var name) && name.GetString() == "sender_mailbox_only").ToArray();
        if (events.Length != ids.Count || definitions.Count != ids.Count) return false;
        foreach (var (id, refusal) in ids)
        {
            string expected = JsonNamingPolicy.SnakeCaseLower.ConvertName(refusal.ToString());
            string meaning = refusal switch
            {
                LocalSenderRefusal.CallerUnresolved => "live owner",
                LocalSenderRefusal.DirectUnverified => "direct client",
                LocalSenderRefusal.BridgeUnverified => "bridge or its calling process",
                LocalSenderRefusal.PublisherUnverified => "publisher check",
                LocalSenderRefusal.Unobserved => "No more specific observation",
                _ => "",
            };
            if (meaning.Length == 0 || definitions.Count(row => row.Key == expected && row.Meaning.Contains(meaning, StringComparison.OrdinalIgnoreCase)) != 1 ||
                events.Count(e => e.TryGetProperty("messageId", out var message) && message.GetGuid() == id &&
                    e.TryGetProperty("refusalCategory", out var category) && category.GetString() == expected) != 1) return false;
        }
        return true;
    }
}
