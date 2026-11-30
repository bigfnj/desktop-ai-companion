using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace DesktopAICompanion.RemembranceModule
{
    internal readonly record struct CaptionInterval(TimeSpan Start, TimeSpan End);
    // Audio can start before the last caption arrived. Position the text after captions seen up to the actual loss.
    internal readonly record struct CaptionGap(CaptionInterval Range, bool ObservedLoss, TimeSpan CaptionCutoff);

    // A plan belongs to one frozen, trimmed recording. Only data actually read from the Teams region can select it.
    internal sealed class CaptionTranscript
    {
        internal const string Source = "Transcript source: Microsoft Teams live captions";
        internal const int DefaultDelaySeconds = 2;
        internal const int DefaultStaleSeconds = 15;
        internal readonly List<CaptionLog.Entry> Lines;
        internal readonly List<CaptionGap> Gaps;
        private static readonly Regex Words = new Regex(@"[\p{L}\p{N}]+(?:['’][\p{L}\p{N}]+)*", RegexOptions.CultureInvariant);

        private CaptionTranscript(List<CaptionLog.Entry> lines, List<CaptionGap> gaps)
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
            var gaps = new List<CaptionGap>();
            void Gap(TimeSpan from, TimeSpan to, bool observedLoss = true, TimeSpan? captionCutoff = null)
            {
                if (from < TimeSpan.Zero) from = TimeSpan.Zero;
                if (to > end) to = end;
                if (from < to) gaps.Add(new CaptionGap(new CaptionInterval(from, to), observedLoss, captionCutoff ?? from));
            }

            Gap(TimeSpan.Zero, lines[0].At - delay);
            TimeSpan? off = null;
            foreach (CaptionLog.Entry e in entries)
            {
                if (e.Kind == CaptionLog.EntryKind.Gap) Gap(e.At - delay, (e.Until ?? end) == end ? end : e.Until.Value - delay, captionCutoff: e.At);
                if (e.Kind == CaptionLog.EntryKind.OffMarker && !off.HasValue) off = e.At;
                if (off.HasValue && (e.Kind == CaptionLog.EntryKind.Line || e.Kind == CaptionLog.EntryKind.ResumeMarker))
                {
                    Gap(off.Value - delay, e.At - delay, captionCutoff: off.Value);
                    off = null;
                }
            }
            if (off.HasValue) Gap(off.Value - delay, end, captionCutoff: off.Value);

            // A region can remain open while its contents stop updating. The audio check decides whether any of this
            // candidate interval actually has enough signal to send to Whisper.
            TimeSpan latest = lines[0].LastChanged;
            foreach (CaptionLog.Entry line in lines.Skip(1))
            {
                Gap(latest + stale, line.At - delay, observedLoss: false);
                if (line.LastChanged > latest) latest = line.LastChanged;
            }
            Gap(latest + stale, end, observedLoss: false);

            // Multiple reports of one outage (or silence inside it) describe the same stretch of the recording.
            var merged = new List<CaptionGap>();
            foreach (CaptionGap gap in gaps.OrderBy(g => g.Range.Start))
            {
                if (merged.Count == 0 || gap.Range.Start > merged[^1].Range.End) { merged.Add(gap); continue; }
                var previous = merged[^1];
                TimeSpan until = gap.Range.End > previous.Range.End ? gap.Range.End : previous.Range.End;
                TimeSpan cutoff = previous.CaptionCutoff < gap.CaptionCutoff ? previous.CaptionCutoff : gap.CaptionCutoff;
                merged[^1] = new CaptionGap(new CaptionInterval(previous.Range.Start, until), previous.ObservedLoss || gap.ObservedLoss, cutoff);
            }
            return new CaptionTranscript(lines, merged);
        }

        internal string Render(Func<CaptionGap, string, string, string> recording)
        {
            var body = new StringBuilder();
            body.AppendLine(Source);
            int next = 0;
            foreach (CaptionGap gap in Gaps)
            {
                while (next < Lines.Count && Lines[next].At <= gap.CaptionCutoff) AppendLine(body, Lines[next++]);
                string before = next > 0 ? Lines[next - 1].Text : "";
                string after = next < Lines.Count ? Lines[next].Text : "";
                string fill = recording(gap, before, after);
                if (!string.IsNullOrEmpty(fill)) body.AppendLine(fill);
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
