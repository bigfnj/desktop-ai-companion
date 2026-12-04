using System.Text;

namespace AgentBroker.Worker;

internal static class McpResponseFrames
{
    internal static IEnumerable<byte[]> Read(byte[] body, string? mediaType)
    {
        if (!string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            yield return body;
            yield break;
        }

        foreach (string data in ReadEventData(body)) yield return Encoding.UTF8.GetBytes(data);
    }

    internal static IEnumerable<string> ReadEventData(byte[] body, int maximumEvents = int.MaxValue)
    {
        using var reader = new StringReader(new UTF8Encoding(false, true).GetString(body));
        if (reader.Peek() == '\uFEFF') reader.Read();
        var data = new StringBuilder();
        int events = 0;
        bool hasFields = false;
        while (true)
        {
            string? line = reader.ReadLine(); // Recognizes CR, LF and CRLF.
            if (string.IsNullOrEmpty(line))
            {
                // Retain the bridges' handling of a final event at EOF. Each data field contributed one trailing LF.
                // Even a comment-only block consumes one of the CLI's event slots.
                if (hasFields && ++events > maximumEvents) throw new InvalidDataException("response_unavailable");
                hasFields = false;
                if (data.Length > 1) yield return data.ToString(0, data.Length - 1);
                data.Clear();
                if (line is null) yield break;
            }
            else
            {
                hasFields = true;
                if (line == "data") data.Append('\n');
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    int start = line.StartsWith("data: ", StringComparison.Ordinal) ? 6 : 5;
                    data.Append(line, start, line.Length - start).Append('\n');
                }
            }
        }
    }
}
