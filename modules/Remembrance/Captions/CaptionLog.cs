using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

using DesktopAICompanion.RemembranceModule.CaptionReader;

namespace DesktopAICompanion.RemembranceModule
{
    /// <summary>
    /// What a recording's live captions were, built from successive reads of what Teams shows (N-remembrance-captions-01,
    /// lane bl/f). PURE: no clock, no file, no UI Automation. The module feeds it each read with the time since the
    /// recording started, and renders it into the captions file; the self-test drives it with made-up reads.
    ///
    /// ONE LINE STAYS ONE LINE. Teams grows the line being spoken word by word and rewrites words already shown as its
    /// recognition improves, while older lines scroll off the top. A line seen again with different text is a REVISION:
    /// its text is replaced in place, its time stays the time it first appeared, and the superseded wording is not kept.
    /// "The same line" is decided by the UI Automation RuntimeId when the source gives one, and otherwise by aligning the
    /// read against the last non-empty one (<see cref="Align"/>).
    ///
    /// A GAP IS RECORDED, NEVER AN EMPTY FILE. Whenever captions cannot be read (the pane closed, Teams gone or not in a
    /// call, the window no longer readable, Teams not answering), the time span and the reason go into the file. One bad
    /// read is not a gap: <see cref="GapReads"/> in a row are (<see cref="NotReadableReads"/> for "not readable"), and the
    /// gap starts at the first of them.
    /// </summary>
    internal sealed class CaptionLog
    {
        /// <summary>Consecutive reads of one non-reading kind before it counts (a gap opens, back-dated to the first).</summary>
        internal const int GapReads = 2;
        /// <summary>The same for "not readable": a re-render mid-read can fail one parse without anything having changed.</summary>
        internal const int NotReadableReads = 3;
        /// <summary>Word-level similarity (longest common subsequence over the longer line) at which two texts are one line
        /// corrected in place.</summary>
        internal const double SameLineSimilarity = 0.6;

        internal enum EntryKind { Line, Gap, StartMarker, ResumeMarker, MissingMarker, OffMarker, CutMarker }

        internal sealed class Entry
        {
            public EntryKind Kind;
            /// <summary>When it first appeared (a line), began (a gap) or happened (a marker), from the recording's start.</summary>
            public TimeSpan At;
            /// <summary>A line's last revision (text or speaker), from the recording's start: the meeting-end trim drops a
            /// line whose wording changed after the cut, so nothing said after it survives in an earlier line.</summary>
            public TimeSpan LastChanged;
            /// <summary>A gap's end; null while it is still open.</summary>
            public TimeSpan? Until;
            public string Speaker = "";
            public string Text = "";
            public string Key = "";
            /// <summary>How many times the line's text was corrected or grown after it first appeared.</summary>
            public int Revisions;
            /// <summary>A gap's reason.</summary>
            public CaptionState Reason;
            /// <summary>A not-readable gap's cause (metadata: a reason code or an exception type), for its wording.</summary>
            public string Why = "";
        }

        private readonly List<Entry> _entries = new List<Entry>();
        private readonly Dictionary<string, Entry> _byKey = new Dictionary<string, Entry>(StringComparer.Ordinal);
        // The last non-empty read, as lines and as the entries they became, in on-screen order: what the next read aligns to.
        private List<CaptionLine> _visibleLines = new List<CaptionLine>();
        private List<Entry> _visible = new List<Entry>();
        private bool _lastReadNonEmpty;
        private bool _afterGap;
        private bool _needStartMarker = true;
        private bool _resumed;
        private bool _everRegion;
        private CaptionState _state = CaptionState.Starting;
        private TimeSpan _stateSince = TimeSpan.Zero;
        // The non-reading kind being counted towards a gap; Starting means none.
        private CaptionState _pending = CaptionState.Starting;
        private TimeSpan _pendingSince;
        private int _pendingCount;
        // Preserve the causes seen during the three unreadable reads that confirm a gap.
        private readonly List<(TimeSpan At, string Why)> _pendingReasons = new();
        private Entry _openGap;
        private bool _off;
        private TimeSpan? _endedAt;

        public CaptionState State { get { return _state; } }
        public TimeSpan StateSince { get { return _stateSince; } }
        /// <summary>True once a captions region has been read in this recording.</summary>
        public bool EverRead { get { return _everRegion; } }
        /// <summary>The profile the last successful read matched, for the log.</summary>
        public string LastProfile { get; private set; } = "";
        /// <summary>Why the last unreadable read failed (metadata), for the log.</summary>
        public string LastWhy { get; private set; } = "";
        public bool Ended { get { return _endedAt.HasValue; } }
        /// <summary>Moves on whenever the file would read differently (a line, a revision, a gap, a marker, the end), so the
        /// module rewrites the file only when there is something new to write.</summary>
        public int Version { get; private set; }
        internal IReadOnlyList<Entry> Entries { get { return _entries; } }

        public int LineCount { get { return Count(EntryKind.Line); } }
        public int GapCount { get { return Count(EntryKind.Gap); } }

        private int Count(EntryKind kind)
        {
            int n = 0;
            foreach (Entry e in _entries) if (e.Kind == kind) n++;
            return n;
        }

        /// <summary>Is this state one the file records as a gap?</summary>
        internal static bool IsGap(CaptionState state)
        {
            return state == CaptionState.Waiting || state == CaptionState.NotShowing || state == CaptionState.NoTeams ||
                   state == CaptionState.NotInCall || state == CaptionState.NoWindow || state == CaptionState.NotReadable ||
                   state == CaptionState.Stalled;
        }

        /// <summary>
        /// What one read means. <paramref name="teamsInCall"/> is Windows' record of whether Teams holds the microphone
        /// (shared/MeetingApps), the meeting-end watch's signal: false is reported beside a missing region ("Teams is not
        /// using the microphone"), never as "not in a call", which the microphone alone cannot show (lane bl/f review); null
        /// when the record cannot be read here.
        /// </summary>
        internal static CaptionState Classify(CaptionRead read, bool? teamsInCall, bool everRead)
        {
            switch (read.Kind)
            {
                case CaptionReadKind.Lines: return CaptionState.Reading;
                case CaptionReadKind.NoClient: return read.Why == CaptionRead.NoWindowWhy ? CaptionState.NoWindow : CaptionState.NoTeams;
                case CaptionReadKind.Unreadable:
                    return read.Why == CaptionRead.StalledWhy ? CaptionState.Stalled : CaptionState.NotReadable;
                default:
                    if (teamsInCall == false) return CaptionState.NotInCall;
                    return everRead ? CaptionState.NotShowing : CaptionState.Waiting;
            }
        }

        /// <summary>One read, <paramref name="at"/> after the recording started. Ignored once reading is off or ended.</summary>
        public void Apply(CaptionRead read, TimeSpan at, bool? teamsInCall)
        {
            if (read == null || _off || _endedAt.HasValue) return;
            CaptionState observed = Classify(read, teamsInCall, _everRegion);
            if (observed == CaptionState.Reading)
            {
                _pending = CaptionState.Starting;
                _pendingCount = 0;
                if (_state != CaptionState.Reading) Transition(CaptionState.Reading, at);
                _everRegion = true;
                if (read.Profile.Length > 0) LastProfile = read.Profile;
                ApplyLines(read.Lines, at);
                return;
            }
            if (read.Kind == CaptionReadKind.Unreadable) LastWhy = read.Why;
            if (observed == _state)
            {
                _pending = CaptionState.Starting;
                _pendingCount = 0;
                if (observed == CaptionState.NotReadable && _openGap.Why != LastWhy)
                    Transition(observed, at, LastWhy);
                return;
            }
            if (observed != _pending)
            {
                _pendingReasons.Clear();
                _pending = observed;
                _pendingSince = at;
                _pendingCount = 1;
            }
            else _pendingCount++;
            if (observed == CaptionState.NotReadable && (_pendingReasons.Count == 0 || _pendingReasons[^1].Why != LastWhy))
                _pendingReasons.Add((at, LastWhy));
            int needed = observed == CaptionState.NotReadable ? NotReadableReads : (observed == CaptionState.Stalled ? 1 : GapReads);
            if (_pendingCount >= needed)
            {
                if (observed == CaptionState.NotReadable)
                    foreach (var reason in _pendingReasons) Transition(observed, reason.At, reason.Why);
                else
                    Transition(observed, _pendingSince);
                _pending = CaptionState.Starting;
                _pendingCount = 0;
            }
        }

        private void Transition(CaptionState next, TimeSpan since, string why = "")
        {
            if (_openGap != null)
            {
                _openGap.Until = since;
                _openGap = null;
                _afterGap = true;
            }
            if (IsGap(next))
            {
                _openGap = new Entry { Kind = EntryKind.Gap, At = since, Reason = next, Why = why };
                _entries.Add(_openGap);
            }
            if (_state != next) _stateSince = since;
            _state = next;
            Version++;
        }

        private void ApplyLines(IReadOnlyList<CaptionLine> lines, TimeSpan at)
        {
            var shown = new List<CaptionLine>();
            if (lines != null)
                foreach (CaptionLine line in lines)
                {
                    if (line == null) continue;
                    string text = Collapse(line.Text);
                    if (text.Length == 0) continue;   // an empty caption item says nothing
                    shown.Add(new CaptionLine(line.Key, Collapse(line.Speaker), text));
                }
            if (shown.Count == 0)
            {
                // Captions on and nobody talking (or Teams cleared its lines): whatever appears next is new.
                _needStartMarker = false;
                _lastReadNonEmpty = false;
                return;
            }

            var mapped = new Entry[shown.Count];
            bool anyKey = false;
            for (int i = 0; i < shown.Count; i++)
            {
                Entry known;
                if (shown[i].Key.Length > 0 && _byKey.TryGetValue(shown[i].Key, out known))
                {
                    mapped[i] = known;
                    anyKey = true;
                }
            }
            // KEYS FIRST, ALIGNMENT ONLY WITHOUT THEM. A RuntimeId seen before is the same element, whatever its text now
            // says; when not one key is known (no keys, or the region was re-rendered and every element is new), the read
            // is aligned against the last non-empty one instead.
            if (!anyKey && _visibleLines.Count > 0)
            {
                int start, run;
                Align(_visibleLines, shown, out start, out run);
                for (int j = 0; j < run; j++) mapped[j] = _visible[start + j];
            }
            bool noneMatched = true;
            foreach (Entry e in mapped) if (e != null) { noneMatched = false; break; }

            int entriesBefore = _entries.Count;
            bool revised = false;
            if (_needStartMarker)
            {
                _entries.Add(new Entry { Kind = _resumed ? EntryKind.ResumeMarker : EntryKind.StartMarker, At = at });
                _needStartMarker = false;
            }
            else if (noneMatched && _lastReadNonEmpty && !_afterGap && _visibleLines.Count > 0)
                _entries.Add(new Entry { Kind = EntryKind.MissingMarker, At = at });
            _afterGap = false;

            var visible = new List<Entry>(shown.Count);
            for (int i = 0; i < shown.Count; i++)
            {
                CaptionLine line = shown[i];
                Entry e = mapped[i];
                if (e == null)
                {
                    e = new Entry { Kind = EntryKind.Line, At = at, LastChanged = at, Speaker = line.Speaker, Text = line.Text, Key = line.Key };
                    _entries.Add(e);
                }
                else
                {
                    if (!string.Equals(e.Text, line.Text, StringComparison.Ordinal))
                    {
                        e.Text = line.Text;
                        e.Revisions++;
                        e.LastChanged = at;
                        revised = true;
                    }
                    // A name Teams attaches after the text (or changes) is taken; a name it drops is kept.
                    if (line.Speaker.Length > 0 && !string.Equals(e.Speaker, line.Speaker, StringComparison.Ordinal))
                    {
                        e.Speaker = line.Speaker;
                        e.LastChanged = at;
                        revised = true;
                    }
                }
                if (line.Key.Length > 0)
                {
                    e.Key = line.Key;
                    _byKey[line.Key] = e;
                }
                visible.Add(e);
            }
            _visible = visible;
            _visibleLines = shown;
            _lastReadNonEmpty = true;
            if (revised || _entries.Count != entriesBefore) Version++;
        }

        /// <summary>
        /// Where <paramref name="now"/> continues <paramref name="before"/>: the offset into the earlier read and the length
        /// of the run of lines that are the same from there (zero when nothing lines up). Lines leave at the top and arrive
        /// at the bottom, so the run starts at the new read's first line. The longest run wins; a tie goes to the run that
        /// reaches the end of the earlier read (a scroll), then to the later offset, which is what keeps two genuine "Yes."
        /// lines from one speaker apart.
        /// </summary>
        internal static void Align(IReadOnlyList<CaptionLine> before, IReadOnlyList<CaptionLine> now, out int start, out int run)
        {
            start = 0;
            run = 0;
            bool bestReachesEnd = false;
            for (int s = 0; s < before.Count; s++)
            {
                int r = 0;
                while (s + r < before.Count && r < now.Count && SameLine(before[s + r], now[r])) r++;
                if (r == 0) continue;
                bool reachesEnd = s + r == before.Count;
                if (r > run || (r == run && reachesEnd && !bestReachesEnd) || (r == run && reachesEnd == bestReachesEnd && s > start))
                {
                    run = r;
                    start = s;
                    bestReachesEnd = reachesEnd;
                }
            }
        }

        /// <summary>
        /// Are these one caption line, perhaps grown or corrected? The speakers must agree when both are named. The texts
        /// must be equal, or one must be the other grown by words (the last word may be a part word: "join" then
        /// "joining"), or share a word prefix of at least three words (or half the shorter, two words at least), or reach
        /// <see cref="SameLineSimilarity"/> of the longer line's words in order (a correction in the middle). Compared
        /// without case and punctuation.
        /// </summary>
        internal static bool SameLine(CaptionLine a, CaptionLine b)
        {
            if (a.Speaker.Length > 0 && b.Speaker.Length > 0 && !string.Equals(a.Speaker, b.Speaker, StringComparison.Ordinal))
                return false;
            string[] x = Words(a.Text), y = Words(b.Text);
            if (x.Length == 0 || y.Length == 0) return false;
            string[] shorter = x.Length <= y.Length ? x : y, longer = x.Length <= y.Length ? y : x;
            int prefix = 0;
            while (prefix < shorter.Length && shorter[prefix] == longer[prefix]) prefix++;
            if (prefix == shorter.Length) return true;   // equal, or grown by whole words
            if (prefix == shorter.Length - 1 && longer[prefix].StartsWith(shorter[prefix], StringComparison.Ordinal)) return true;
            if (prefix >= 3 || (prefix >= 2 && prefix * 2 >= shorter.Length)) return true;
            return Lcs(x, y) >= SameLineSimilarity * longer.Length;
        }

        private static string[] Words(string text)
        {
            var words = new List<string>();
            var sb = new StringBuilder();
            foreach (char c in text ?? "")
            {
                if (char.IsWhiteSpace(c))
                {
                    if (sb.Length > 0) { words.Add(sb.ToString()); sb.Clear(); }
                }
                else if (!char.IsPunctuation(c)) sb.Append(char.ToLowerInvariant(c));
            }
            if (sb.Length > 0) words.Add(sb.ToString());
            return words.ToArray();
        }

        private static int Lcs(string[] x, string[] y)
        {
            var row = new int[y.Length + 1];
            for (int i = 1; i <= x.Length; i++)
            {
                int diagonal = 0;
                for (int j = 1; j <= y.Length; j++)
                {
                    int above = row[j];
                    row[j] = x[i - 1] == y[j - 1] ? diagonal + 1 : Math.Max(row[j], row[j - 1]);
                    diagonal = above;
                }
            }
            return row[y.Length];
        }

        private static string Collapse(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(text.Length);
            bool space = false;
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = sb.Length > 0; continue; }
                if (space) { sb.Append(' '); space = false; }
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>Reading turned off during the recording: any gap ends here, a marker says so, and nothing more is read
        /// until <see cref="TurnOn"/>.</summary>
        public void TurnOff(TimeSpan at)
        {
            if (_off || _endedAt.HasValue) return;
            if (_openGap != null) { _openGap.Until = at; _openGap = null; }
            _entries.Add(new Entry { Kind = EntryKind.OffMarker, At = at });
            Version++;
            _off = true;
            _state = CaptionState.Off;
            _stateSince = at;
            _pending = CaptionState.Starting;
            _pendingCount = 0;
        }

        /// <summary>Reading turned on again during the same recording: the next lines on screen come after a marker saying
        /// that what was said while it was off is not here.</summary>
        public void TurnOn(TimeSpan at)
        {
            if (!_off || _endedAt.HasValue) return;
            _off = false;
            _state = CaptionState.Starting;
            _stateSince = at;
            _needStartMarker = true;
            _resumed = true;
            _afterGap = true;
        }

        /// <summary>
        /// The meeting-end trim (RemembranceModule.StopRecording's keepUntil): the recording's audio is cut at
        /// <paramref name="keepUntil"/>, so the captions are too. Lines and markers from after it go, and so does a line that
        /// first appeared before it and was corrected after it (CONSERVATIVE: its earlier wording is not kept, so neither the
        /// later words nor a later speaker survive); a gap running past it ends there, and a marker says why the file stops.
        /// </summary>
        public void Cut(TimeSpan keepUntil)
        {
            _entries.RemoveAll(e => e.At > keepUntil || (e.Kind == EntryKind.Line && e.LastChanged > keepUntil));
            foreach (Entry e in _entries)
                if (e.Kind == EntryKind.Gap && (!e.Until.HasValue || e.Until.Value > keepUntil)) e.Until = keepUntil;
            _openGap = null;
            _entries.Add(new Entry { Kind = EntryKind.CutMarker, At = keepUntil });
            _endedAt = keepUntil;
            Version++;
        }

        /// <summary>The recording stopped <paramref name="at"/>: an open gap ends there, and nothing more is read.</summary>
        public void End(TimeSpan at)
        {
            if (_endedAt.HasValue) return;
            if (_openGap != null) { _openGap.Until = at; _openGap = null; }
            _endedAt = at;
            Version++;
        }

        // ---- the file ----

        internal const string Rule = "------------------------------------------------";
        internal const string NotATranscript =
            "These are captions, not a transcript. They hold what Teams showed while this recording ran, from the first read " +
            "on, each line as Teams last corrected it, at the time it first appeared, measured from the start of the " +
            "recording. Teams names the speakers; a line with no name is one Teams showed without one. If Teams was " +
            "translating captions, these are the translation.";
        internal const string SourceLine = "Captions: Microsoft Teams live captions, read from the Teams window on this computer";
        internal const string NoNameShown = "(no name shown)";

        /// <summary>
        /// The whole captions file. <paramref name="meetingName"/> and <paramref name="startedAt"/> head it as they head the
        /// transcript; <paramref name="writtenAt"/> is used only while reading goes on, for the footer that says the file
        /// was written mid-recording (a crash then leaves a file that says how far it got).
        /// </summary>
        public string Render(string meetingName, DateTimeOffset? startedAt, TimeSpan writtenAt)
        {
            var sb = new StringBuilder();
            sb.Append(string.IsNullOrWhiteSpace(meetingName) ? "Recording" : meetingName.Trim()).Append(" (live captions)").AppendLine();
            sb.AppendLine(Transcriber.RecordedLine(startedAt));
            sb.AppendLine(SourceLine);
            sb.AppendLine(_endedAt.HasValue ? NotATranscript + CaptionArchive.IndexNotice : NotATranscript);
            sb.AppendLine(Rule).AppendLine();
            var index = _endedAt.HasValue ? new List<CaptionArchive.Row>(_entries.Count) : null;
            foreach (Entry e in _entries)
            {
                index?.Add(CaptionArchive.Describe(e, sb.Length));
                sb.AppendLine(RenderEntry(e, writtenAt));
            }
            sb.AppendLine();
            int lines = LineCount, gaps = GapCount;
            if (lines == 0)
                sb.AppendLine(_entries.Count == 0
                    ? "No caption lines were read: the recording ended before the first read."
                    : "No caption lines were read during this recording; the lines above say why.");
            sb.Append(Counted(lines, "line")).Append(" read, ").Append(Counted(gaps, "gap")).Append(". ");
            if (_endedAt.HasValue) sb.Append("Reading ended when the recording stopped, at ").Append(Stamp(_endedAt.Value)).AppendLine(".");
            else sb.Append("Still reading at ").Append(Stamp(writtenAt)).AppendLine(", when this was written.");
            string document = sb.ToString();
            return index == null ? document : CaptionArchive.Finish(document, index, _endedAt.Value, startedAt);
        }

        private static string RenderEntry(Entry e, TimeSpan writtenAt)
        {
            switch (e.Kind)
            {
                case EntryKind.Line:
                    return "[" + Stamp(e.At) + "] " + (e.Speaker.Length > 0 ? e.Speaker : NoNameShown) + ": " + e.Text;
                case EntryKind.Gap:
                    return "[" + Stamp(e.At) + " to " + (e.Until.HasValue ? Stamp(e.Until.Value) : Stamp(writtenAt) + ", still going") +
                           "] Gap: " + GapReason(e.Reason, e.Why) + ".";
                case EntryKind.StartMarker:
                    return "[" + Stamp(e.At) + "] Already on screen when reading began; anything said before this is not here.";
                case EntryKind.ResumeMarker:
                    return "[" + Stamp(e.At) + "] Reading captions was turned on again here; anything said while it was off is not here.";
                case EntryKind.MissingMarker:
                    return "[" + Stamp(e.At) + "] Some lines may be missing here: everything on screen changed between two reads.";
                case EntryKind.OffMarker:
                    return "[" + Stamp(e.At) + "] Reading captions was turned off here.";
                default:
                    return "[" + Stamp(e.At) + "] The recording's audio was cut here because the meeting looked over and nobody " +
                           "answered; captions after this point are left out to match.";
            }
        }

        /// <summary>A gap's reason, as the file says it.</summary>
        internal static string GapReason(CaptionState state, string why)
        {
            if (state == CaptionState.NotReadable && why == CaptionRead.NoProfileWhy)
                return "Remembrance could not read Teams' captions (this version does not know how Teams lays them out yet)";
            // EACH SAYS ONLY WHAT THE READ ESTABLISHED (lane bl/f review): no region found cannot prove captions were off, a
            // region that does not parse cannot prove Teams changed, and a failed read is a failed read.
            switch (state)
            {
                case CaptionState.NoTeams: return "Teams was not running";
                case CaptionState.NotInCall: return "no captions could be found in Teams, and Teams was not using the microphone";
                case CaptionState.NoWindow: return "Teams was running, but Remembrance found no Teams window to read";
                case CaptionState.NotReadable:
                    if (why == CaptionRead.AmbiguousWhy)
                        return "Remembrance found more than one place in Teams that looked like captions, or more than one way to " +
                               "read them, and read none of them";
                    return why == CaptionRead.LayoutWhy
                        ? "Teams' captions were not in a layout Remembrance knows (Teams may have changed how its window is built)"
                        : "Remembrance could not read Teams' captions (the read failed" + (string.IsNullOrEmpty(why) ? "" : ": " + why) + ")";
                case CaptionState.Stalled: return "Remembrance could not read Teams' captions (Teams did not answer)";
                default: return "no captions could be found in Teams";
            }
        }

        /// <summary>"00:14:02": hours, minutes and seconds from the recording's start.</summary>
        internal static string Stamp(TimeSpan t)
        {
            if (t < TimeSpan.Zero) t = TimeSpan.Zero;
            return ((int)t.TotalHours).ToString("00", CultureInfo.InvariantCulture) + ":" +
                   t.Minutes.ToString("00", CultureInfo.InvariantCulture) + ":" + t.Seconds.ToString("00", CultureInfo.InvariantCulture);
        }

        private static string Counted(int n, string noun)
        {
            return n.ToString(CultureInfo.InvariantCulture) + " " + noun + (n == 1 ? "" : "s");
        }
    }
}
