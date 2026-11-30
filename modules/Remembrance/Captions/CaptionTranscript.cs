using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DesktopAICompanion.RemembranceModule
{
    internal readonly record struct CaptionInterval(TimeSpan Start, TimeSpan End);

    // A plan belongs to one frozen, trimmed recording. Only data actually read from the Teams region can select it.
    internal sealed class CaptionTranscript
    {
        internal const string Source = "Transcript source: Microsoft Teams live captions";
        internal const int DefaultDelaySeconds = 2;
        internal const int DefaultStaleSeconds = 15;
        internal readonly List<CaptionLog.Entry> Lines;
        internal readonly List<CaptionInterval> Gaps;
        private static readonly Regex Words = new Regex(@"[\p{L}\p{N}]+(?:['’][\p{L}\p{N}]+)*", RegexOptions.CultureInvariant);

        private CaptionTranscript(List<CaptionLog.Entry> lines, List<CaptionInterval> gaps)
        {
            Lines = lines;
            Gaps = gaps;
        }

        internal static CaptionTranscript From(CaptionLog log, TimeSpan end, TimeSpan delay, TimeSpan stale)
        {
            if (log == null || !log.Ended || log.LineCount == 0) return null;
            return FromEntries(log.Entries, end, delay, stale);
        }

        internal static CaptionTranscript FromEntries(IReadOnlyList<CaptionLog.Entry> entries, TimeSpan end, TimeSpan delay, TimeSpan stale)
        {
            var lines = entries.Where(e => e.Kind == CaptionLog.EntryKind.Line).OrderBy(e => e.At).ToList();
            if (lines.Count == 0) return null;
            var gaps = new List<CaptionInterval>();
            void Gap(TimeSpan from, TimeSpan to)
            {
                if (from < TimeSpan.Zero) from = TimeSpan.Zero;
                if (to > end) to = end;
                if (from < to) gaps.Add(new CaptionInterval(from, to));
            }

            Gap(TimeSpan.Zero, lines[0].At - delay);
            TimeSpan? off = null;
            foreach (CaptionLog.Entry e in entries)
            {
                if (e.Kind == CaptionLog.EntryKind.Gap) Gap(e.At, (e.Until ?? end) == end ? end : e.Until.Value - delay);
                if (e.Kind == CaptionLog.EntryKind.OffMarker && !off.HasValue) off = e.At;
                if (off.HasValue && (e.Kind == CaptionLog.EntryKind.Line || e.Kind == CaptionLog.EntryKind.ResumeMarker))
                {
                    Gap(off.Value, e.At - delay);
                    off = null;
                }
            }
            if (off.HasValue) Gap(off.Value, end);

            // A region can remain open while its contents stop updating. The audio check decides whether any of this
            // candidate interval actually has enough signal to send to Whisper.
            TimeSpan latest = lines[0].LastChanged;
            foreach (CaptionLog.Entry line in lines.Skip(1))
            {
                Gap(latest + stale, line.At - delay);
                if (line.LastChanged > latest) latest = line.LastChanged;
            }
            Gap(latest + stale, end);

            // Multiple reports of one outage (or silence inside it) describe the same stretch of the recording.
            var merged = new List<CaptionInterval>();
            foreach (CaptionInterval gap in gaps.OrderBy(g => g.Start))
            {
                if (merged.Count == 0 || gap.Start > merged[merged.Count - 1].End) merged.Add(gap);
                else if (gap.End > merged[merged.Count - 1].End)
                    merged[merged.Count - 1] = new CaptionInterval(merged[merged.Count - 1].Start, gap.End);
            }
            return new CaptionTranscript(lines, merged);
        }

        internal string Render(Func<CaptionInterval, string, string, string> recording)
        {
            var body = new StringBuilder();
            body.AppendLine(Source);
            int next = 0;
            foreach (CaptionInterval gap in Gaps)
            {
                while (next < Lines.Count && Lines[next].At <= gap.Start) AppendLine(body, Lines[next++]);
                string before = next > 0 ? Lines[next - 1].Text : "";
                string after = next < Lines.Count ? Lines[next].Text : "";
                body.AppendLine(recording(gap, before, after));
            }
            while (next < Lines.Count) AppendLine(body, Lines[next++]);
            return body.ToString();
        }

        private static void AppendLine(StringBuilder body, CaptionLog.Entry line)
        {
            body.Append(line.Speaker.Length == 0 ? CaptionLog.NoNameShown : line.Speaker).Append(": ").AppendLine(line.Text);
        }

        internal static string TrimOverlap(string text, string before, string after)
        {
            Match[] words = Words.Matches(text).Cast<Match>().ToArray();
            Match[] previous = Words.Matches(before).Cast<Match>().ToArray();
            Match[] following = Words.Matches(after).Cast<Match>().ToArray();
            int prefix = Overlap(previous, words);
            if (prefix == words.Length) return "";
            Match[] remainder = words.Skip(prefix).ToArray();
            int suffix = Overlap(remainder, following);
            if (suffix == remainder.Length) return "";
            int from = prefix == 0 ? 0 : words[prefix].Index;
            int to = suffix == 0 ? text.Length : words[words.Length - suffix].Index;
            return text.Substring(from, to - from).Trim();
        }

        private static int Overlap(Match[] left, Match[] right)
        {
            for (int n = Math.Min(32, Math.Min(left.Length, right.Length)); n > 0; n--)
            {
                // A single repeated word is common in conversation. Remove it only when it is a complete duplicate.
                if (n == 1 && (left.Length != 1 || right.Length != 1)) break;
                bool same = true;
                for (int i = 0; i < n; i++)
                    if (!string.Equals(left[left.Length - n + i].Value, right[i].Value, StringComparison.OrdinalIgnoreCase)) { same = false; break; }
                if (same) return n;
            }
            return 0;
        }
    }
}
