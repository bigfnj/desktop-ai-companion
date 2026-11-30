using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DesktopAICompanion.RemembranceModule
{
    // The final human-readable sidecar keeps speaker names and words once. Its timing index points into those lines.
    // This retains corrections' actual times and distinguishes names containing ": " for a later WAV transcription.
    internal static class CaptionArchive
    {
        private const string Marker = "Recording timing index v1: ";
        internal const string IndexNotice = " The final timing index allows this recording to be transcribed again.";
        internal record Row(CaptionLog.EntryKind Kind, long At, long Updated, long? Until, int Offset, int NameLength, int TextLength);
        private record Index(long End, DateTimeOffset? Started, string Digest, List<Row> Rows);

        internal static Row Describe(CaptionLog.Entry e, int position) =>
            new Row(e.Kind, e.At.Ticks, e.LastChanged.Ticks, e.Until?.Ticks, position, e.Speaker.Length, e.Text.Length);

        private static string Digest(string document) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(document)));

        internal static string Finish(string document, List<Row> rows, TimeSpan end, DateTimeOffset? started) =>
            document + Marker + JsonSerializer.Serialize(new Index(end.Ticks, started, Digest(document), rows)) + Environment.NewLine;

        internal static CaptionTranscript Read(string path, TimeSpan delay, TimeSpan stale, out DateTimeOffset? started, out string title)
        {
            string file = File.ReadAllText(path);
            const string titleEnd = " (live captions)";
            using var reader = new StringReader(file);
            string firstLine = reader.ReadLine() ?? "";
            title = firstLine.EndsWith(titleEnd, StringComparison.Ordinal) ? firstLine.Substring(0, firstLine.Length - titleEnd.Length) : null;
            int marker = file.LastIndexOf("\n" + Marker, StringComparison.Ordinal);
            if (marker < 0)
            {
                started = null;
                return ReadEarlierFormat(file, delay, stale);
            }
            string document = file.Substring(0, marker + 1);
            var index = JsonSerializer.Deserialize<Index>(file.AsSpan(marker + 1 + Marker.Length));
            if (index?.Rows == null || index.End < 0 || index.Digest != Digest(document))
                throw new InvalidDataException("The captions file or its timing index is incomplete or changed.");
            var entries = new List<CaptionLog.Entry>(index.Rows.Count);
            foreach (Row row in index.Rows)
            {
                if (row == null || !Enum.IsDefined(row.Kind) || row.At < 0 || row.At > index.End ||
                    row.Updated < 0 || row.Updated > index.End || row.Until < row.At || row.Until > index.End ||
                    row.Offset < 0 || row.Offset >= document.Length || row.NameLength < 0 || row.TextLength < 0)
                    throw new InvalidDataException("A caption time or location is outside this recording.");
                var entry = new CaptionLog.Entry { Kind = row.Kind, At = TimeSpan.FromTicks(row.At),
                    LastChanged = TimeSpan.FromTicks(row.Updated), Until = row.Until.HasValue ? TimeSpan.FromTicks(row.Until.Value) : null };
                if (row.Kind == CaptionLog.EntryKind.Line)
                {
                    string prefix = "[" + CaptionLog.Stamp(entry.At) + "] ";
                    int name = checked(row.Offset + prefix.Length);
                    int separator = checked(name + (row.NameLength == 0 ? CaptionLog.NoNameShown.Length : row.NameLength));
                    int text = checked(separator + 2);
                    if (row.Updated < row.At || (long)text + row.TextLength > document.Length ||
                        !document.AsSpan(row.Offset).StartsWith(prefix, StringComparison.Ordinal) ||
                        !document.AsSpan(separator).StartsWith(": ", StringComparison.Ordinal))
                        throw new InvalidDataException("A caption line no longer matches the timing index.");
                    entry.Speaker = document.Substring(name, row.NameLength);
                    entry.Text = document.Substring(text, row.TextLength);
                }
                entries.Add(entry);
            }
            started = index.Started;
            return CaptionTranscript.FromEntries(entries, TimeSpan.FromTicks(index.End), delay, stale);
        }

        // Earlier sidecars contain whole-second first-seen times. Accept only a complete, counted document.
        // A periodic flush, truncated file or unfamiliar entry cannot replace a user's transcript.
        private const string StampPattern = @"[0-9]{2,6}:[0-5][0-9]:[0-5][0-9]";
        private static TimeSpan ReadStamp(string value)
        {
            string[] parts = value.Split(':');
            return new TimeSpan(int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture),
                int.Parse(parts[2], CultureInfo.InvariantCulture));
        }

        private static CaptionTranscript ReadEarlierFormat(string document, TimeSpan delay, TimeSpan stale)
        {
            string[] lines = document.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
            var footer = Regex.Match(lines[^1], @"^(?<lines>[0-9]+) lines? read, (?<gaps>[0-9]+) gaps?\. Reading ended when the recording stopped, at (?<end>" + StampPattern + @")\.$");
            int rule = Array.IndexOf(lines, CaptionLog.Rule);
            if (!footer.Success || rule < 2 || lines[rule - 2] != CaptionLog.SourceLine ||
                lines[rule - 1] != CaptionLog.NotATranscript || rule + 2 >= lines.Length)
                throw new InvalidDataException("The captions file has no complete final record.");
            TimeSpan end = ReadStamp(footer.Groups["end"].Value);
            var entries = new List<CaptionLog.Entry>();
            int lineCount = 0, gapCount = 0;
            string pattern = @"^\[(?<at>" + StampPattern + @")(?: to (?<until>" + StampPattern + @"))?\] (?<body>.+)$";
            for (int i = rule + 2; i < lines.Length - 1 && lines[i].Length != 0; i++)
            {
                var parsed = Regex.Match(lines[i], pattern);
                if (!parsed.Success) throw new InvalidDataException("An earlier caption entry is incomplete.");
                string body = parsed.Groups["body"].Value;
                var at = ReadStamp(parsed.Groups["at"].Value);
                if (at > end) throw new InvalidDataException("A caption entry is past the end of the recording.");
                var entry = new CaptionLog.Entry { At = at, LastChanged = at };
                if (parsed.Groups["until"].Success && body.StartsWith("Gap: ", StringComparison.Ordinal))
                {
                    entry.Kind = CaptionLog.EntryKind.Gap;
                    entry.Until = ReadStamp(parsed.Groups["until"].Value);
                    if (entry.Until < at || entry.Until > end) throw new InvalidDataException("A caption gap has invalid times.");
                    gapCount++;
                }
                else if (body == "Reading captions was turned off here.") entry.Kind = CaptionLog.EntryKind.OffMarker;
                else if (body == "Reading captions was turned on again here; anything said while it was off is not here.") entry.Kind = CaptionLog.EntryKind.ResumeMarker;
                else if (body == "Already on screen when reading began; anything said before this is not here." ||
                    body == "Some lines may be missing here: everything on screen changed between two reads." ||
                    body == "The recording's audio was cut here because the meeting looked over and nobody answered; captions after this point are left out to match.") continue;
                else
                {
                    int separator = body.IndexOf(": ", StringComparison.Ordinal);
                    if (separator <= 0 || parsed.Groups["until"].Success) throw new InvalidDataException("A caption entry is unrecognized.");
                    entry.Kind = CaptionLog.EntryKind.Line;
                    entry.Speaker = body.Substring(0, separator);
                    if (entry.Speaker == CaptionLog.NoNameShown) entry.Speaker = "";
                    entry.Text = body.Substring(separator + 2);
                    lineCount++;
                }
                entries.Add(entry);
            }
            if (lineCount.ToString(CultureInfo.InvariantCulture) != footer.Groups["lines"].Value ||
                gapCount.ToString(CultureInfo.InvariantCulture) != footer.Groups["gaps"].Value)
                throw new InvalidDataException("The caption totals are incomplete.");
            return CaptionTranscript.FromEntries(entries, end, delay, stale);
        }
    }
}
