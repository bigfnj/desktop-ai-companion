using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.MeetingApps;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.RemembranceModule
{
    /// <summary>
    /// Live captions beside a recording (N-remembrance-captions-01, lane bl/f; the design is lanes\f\DESIGN.md of the
    /// 2026-11-25 burn-down). While a recording runs and "Save Teams live captions beside each recording" is on, the module
    /// reads the captions Teams draws in its own window once a second and keeps them in a captions file beside the
    /// transcript. Off by default; nothing on this path touches the network.
    ///
    /// THE SHAPE IS THE SNAPSHOT'S AND THE WATCH'S. A UI-thread timer ticks every second; each tick takes the Interlocked
    /// single-flight gate and, when it is free, hands one read to Task.Run, because UI Automation must never be called from
    /// the UI thread (Microsoft's threading guidance: a client that might touch its own UI calls it from a thread that owns
    /// no windows, in the MTA, which pool threads are). The read's result is applied under the session's lock only if the
    /// generation it started under is still current: every start, stop and switch change moves the generation on, so a
    /// read that comes back late is dropped. A read still running at <see cref="CaptionStallAfter"/> is the "Teams is not
    /// answering" outcome, recorded by the next tick, which never starts a second read beside it.
    ///
    /// WHAT REACHES THE LOG is metadata only: the outcome, counts, a reason code or an exception's type name, the layout
    /// profile's name. Never a caption, a speaker, a window title or the meeting's name (the self-test plants a marker in
    /// the fake captions and requires it absent from every log line).
    /// </summary>
    public sealed partial class RemembranceModule
    {
        internal const string CaptionsOnKey = "captionsOn";
        internal const string CaptionsRowId = "captionsRow";
        internal const string CaptionsOnLabel = "Save Teams live captions beside each recording";
        internal const string CaptionsRowLabel = "Captions";
        internal const string CheckCaptionsLabel = "Check Teams captions now";
        internal const string CaptionsCantBeReadSpoken = "Teams captions can't be read. The recording goes on.";
        internal const int CaptionReadMs = 1000;
        /// <summary>The longest the captions file waits for a rewrite while lines change; a state change and the stop write
        /// at once. A crash loses at most this much, and a storage folder inside OneDrive uploads at most four versions a
        /// minute.</summary>
        internal static readonly TimeSpan CaptionWriteEvery = TimeSpan.FromSeconds(15);
        /// <summary>A read still running this long is Teams not answering.</summary>
        internal static readonly TimeSpan CaptionStallAfter = TimeSpan.FromSeconds(10);

        /// <summary>Test seam: the caption source used instead of the Teams reader, set before the first read. Null in the
        /// shipped module.</summary>
        internal ICaptionSource CaptionSourceForDiagnostics;
        /// <summary>Test seam: the time since the recording started, instead of a stopwatch. Null in the shipped module.</summary>
        internal Func<TimeSpan> CaptionClockForDiagnostics;

        private ICaptionSource _captionSource;
        // The recording's captions, from the first time reading began in it to its stop; null while nothing records or
        // while captions have never been on during this recording.
        private CaptionSession _captions;
        private int _captionReadInFlight;
        private int _captionGeneration;
        private System.Windows.Forms.Timer _captionTimer;
        private EventHandler _captionHandler;
        // What the last recording's captions came to, for the Captions row once it has stopped.
        private volatile string _lastCaptionsLine;

        private sealed class CaptionSession
        {
            public readonly object Lock = new object();
            public readonly CaptionLog Log = new CaptionLog();
            public CapturePaths Paths;
            public string MeetingName;
            public Func<TimeSpan> Elapsed;
            public TimeSpan? ReadStartedAt;
            public bool StallApplied;
            public bool Frozen;
            public bool Off;
            public TimeSpan StoppedAt;
            public int WrittenVersion = -1;
            public bool HasWritten;
            public TimeSpan LastWrite;
            public bool WriteFailureLogged;
            public bool Announced;
        }

        // ---- start, switch, stop ----

        /// <summary>A recording has started (StartRecording, on the UI thread): reading begins when the switch is on.</summary>
        private void BeginCaptions(CapturePaths paths, string meetingName)
        {
            _lastCaptionsLine = null;
            if (paths == null || paths.Captions == null || !_settings.GetBool(CaptionsOnKey, false)) return;
            StartCaptionSession(paths, meetingName);
            Log("captions: reading started");
        }

        private void StartCaptionSession(CapturePaths paths, string meetingName)
        {
            Func<TimeSpan> elapsed = CaptionClockForDiagnostics;
            if (elapsed == null)
            {
                // From the recording's own start, so a session begun by switching captions on mid-recording stamps its
                // lines in the recording's time, not its own.
                TimeSpan offset = DateTimeOffset.Now - paths.StartedAt;
                if (offset < TimeSpan.Zero) offset = TimeSpan.Zero;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                elapsed = delegate { return offset + watch.Elapsed; };
            }
            Interlocked.Increment(ref _captionGeneration);
            _captions = new CaptionSession { Paths = paths, MeetingName = meetingName ?? "", Elapsed = elapsed };
            StartCaptionTimer();
        }

        /// <summary>
        /// The switch changed on an Apply (Save): it takes effect at once, during a recording too (the owner-delegated
        /// decision Q6 of 2026-11-25). Off stops reading immediately, writes the file with a marker saying so, and drops a
        /// read in flight; on starts reading from this moment, after a marker saying what was said meanwhile is not there.
        /// </summary>
        private void ApplyCaptionsSwitch()
        {
            bool on = _settings.GetBool(CaptionsOnKey, false);
            CapturePaths current = _current;
            if (!_recording || current == null) return;
            CaptionSession s = _captions;
            if (on)
            {
                if (s == null)
                {
                    StartCaptionSession(current, _currentMeetingName);
                    Log("captions: turned on during a recording");
                }
                else if (s.Off)
                {
                    Interlocked.Increment(ref _captionGeneration);
                    lock (s.Lock) { s.Off = false; s.Log.TurnOn(s.Elapsed()); }
                    StartCaptionTimer();
                    Log("captions: turned on again during a recording");
                }
            }
            else if (s != null && !s.Off)
            {
                Interlocked.Increment(ref _captionGeneration);
                StopCaptionTimer();
                lock (s.Lock)
                {
                    s.Off = true;
                    s.Log.TurnOff(s.Elapsed());
                    WriteCaptionsFile(s, s.Elapsed());
                }
                Log("captions: turned off during a recording");
            }
            NotifyInfoChanged();
        }

        /// <summary>The recording is stopping (StopRecording, on the UI thread): no read is started or applied after this.
        /// Null when captions were not read in this recording.</summary>
        private CaptionSession FreezeCaptions()
        {
            CaptionSession s = _captions;
            _captions = null;
            if (s == null) return null;
            Interlocked.Increment(ref _captionGeneration);
            StopCaptionTimer();
            lock (s.Lock)
            {
                s.Frozen = true;
                s.StoppedAt = s.Elapsed();
            }
            return s;
        }

        /// <summary>The last write: the meeting-end trim applied where it cut the audio (<paramref name="keepUntil"/>, from
        /// the recording's start), the end stamped, the file written whatever came before. Never throws.</summary>
        private void FinishCaptions(CaptionSession s, TimeSpan? keepUntil)
        {
            if (s == null) return;
            try
            {
                int lines, gaps;
                bool written;
                lock (s.Lock)
                {
                    if (keepUntil.HasValue && keepUntil.Value < s.StoppedAt) s.Log.Cut(keepUntil.Value);
                    s.Log.End(s.StoppedAt);
                    written = WriteCaptionsFile(s, s.StoppedAt);
                    lines = s.Log.LineCount;
                    gaps = s.Log.GapCount;
                }
                Log("captions: " + (written ? "saved " : "could not save ") + Plural(lines, "line") + ", " + Plural(gaps, "gap"));
                _lastCaptionsLine = written
                    ? "Last recording: " + Plural(lines, "line") + " saved, " + Plural(gaps, "gap") + ", in \"" + Path.GetFileName(s.Paths.Captions) + "\"."
                    : "⚠ Last recording: the captions file could not be written.";
                NotifyInfoChanged();
            }
            catch (Exception ex)
            {
                Log("captions: the last write failed (" + ex.GetType().Name + ")");
            }
        }

        private static string Plural(int n, string noun)
        {
            return n.ToString(CultureInfo.InvariantCulture) + " " + noun + (n == 1 ? "" : "s");
        }

        // ---- the timer and the read ----

        private void StartCaptionTimer()
        {
            if (_captionTimer != null) return;
            _captionTimer = new System.Windows.Forms.Timer { Interval = CaptionReadMs };
            _captionHandler = delegate { CaptionTick(); };
            _captionTimer.Tick += _captionHandler;
            _captionTimer.Start();
        }

        private void StopCaptionTimer()
        {
            System.Windows.Forms.Timer timer = _captionTimer;
            _captionTimer = null;
            if (timer == null) return;
            try { timer.Stop(); if (_captionHandler != null) timer.Tick -= _captionHandler; timer.Dispose(); }
            catch { }
            _captionHandler = null;
        }

        private ICaptionSource CaptionSource()
        {
            ICaptionSource source = _captionSource;
            if (source == null) _captionSource = source = CaptionSourceForDiagnostics ?? new TeamsCaptionSource();
            return source;
        }

        /// <summary>One tick, on the UI thread: start a read when none is running, else note a read that has run past its
        /// bound. The task, for the self-test; null when no read started.</summary>
        private Task CaptionTick()
        {
            CaptionSession s = _captions;
            if (s == null || s.Off) return null;
            if (Interlocked.CompareExchange(ref _captionReadInFlight, 1, 0) != 0)
            {
                NoteCaptionStall(s);
                return null;
            }
            int generation = Volatile.Read(ref _captionGeneration);
            lock (s.Lock)
            {
                s.ReadStartedAt = s.Elapsed();
                s.StallApplied = false;
            }
            ICaptionSource source = CaptionSource();
            return Task.Run(delegate
            {
                try
                {
                    CaptionRead read;
                    try { read = source.Read() ?? CaptionRead.Unreadable("no answer", ""); }
                    catch (Exception ex) { read = CaptionRead.Unreadable(ex.GetType().Name, ""); }
                    ApplyCaptionRead(s, generation, read, TeamsInCall());
                }
                catch (Exception ex) { Log("captions: a read failed (" + ex.GetType().Name + ")"); }
                finally { Interlocked.Exchange(ref _captionReadInFlight, 0); }
            });
        }

        internal Task CaptionTickForSelfTest() { return CaptionTick(); }
        internal bool CaptionTimerRunningForSelfTest { get { return _captionTimer != null; } }

        /// <summary>Whether Teams holds the microphone (the meeting-end watch's record): null when it cannot be read here.</summary>
        private bool? TeamsInCall()
        {
            MeetingAppMicrophone mic = _mic;
            if (mic == null) return null;
            try
            {
                MicUseSnapshot snap = mic.Read();
                if (snap == null || !snap.Available) return null;
                return snap.Teams.InUse;
            }
            catch { return null; }
        }

        private void ApplyCaptionRead(CaptionSession s, int generation, CaptionRead read, bool? teamsInCall)
        {
            CaptionState before, after;
            string why, profile;
            bool announce = false;
            lock (s.Lock)
            {
                s.ReadStartedAt = null;
                if (generation != Volatile.Read(ref _captionGeneration) || s.Frozen || s.Off) return;
                before = s.Log.State;
                TimeSpan now = s.Elapsed();
                s.Log.Apply(read, now, teamsInCall);
                after = s.Log.State;
                WriteCaptionsWhenDue(s, now, after != before);
                if (after == CaptionState.NotReadable && !s.Announced) { s.Announced = true; announce = true; }
                why = s.Log.LastWhy;
                profile = s.Log.LastProfile;
            }
            if (after != before)
            {
                Log("captions: " + CaptionLogPhrase(after, why, profile));
                NotifyInfoChanged();
            }
            if (announce) Announce(CaptionsCantBeReadSpoken);
        }

        private void NoteCaptionStall(CaptionSession s)
        {
            CaptionState before, after;
            lock (s.Lock)
            {
                if (s.Frozen || s.Off || s.StallApplied || !s.ReadStartedAt.HasValue) return;
                TimeSpan now = s.Elapsed();
                if (now - s.ReadStartedAt.Value < CaptionStallAfter) return;
                s.StallApplied = true;
                before = s.Log.State;
                s.Log.Apply(CaptionRead.Unreadable(CaptionRead.StalledWhy, ""), now, null);
                after = s.Log.State;
                WriteCaptionsWhenDue(s, now, after != before);
            }
            if (after != before)
            {
                Log("captions: " + CaptionLogPhrase(after, CaptionRead.StalledWhy, ""));
                NotifyInfoChanged();
            }
        }

        /// <summary>The log's words for a state: metadata only.</summary>
        internal static string CaptionLogPhrase(CaptionState state, string why, string profile)
        {
            switch (state)
            {
                case CaptionState.Reading: return "reading" + (string.IsNullOrEmpty(profile) ? "" : " (profile " + profile + ")");
                case CaptionState.Waiting: return "none showing in Teams yet";
                case CaptionState.NotShowing: return "not showing in Teams";
                case CaptionState.NoTeams: return "Teams is not running";
                case CaptionState.NotInCall: return "Teams is not in a call";
                case CaptionState.NotReadable: return "not readable (" + (string.IsNullOrEmpty(why) ? "unknown" : why) + ")";
                case CaptionState.Stalled: return "Teams is not answering";
                default: return state.ToString().ToLowerInvariant();
            }
        }

        // ---- the file ----

        private void WriteCaptionsWhenDue(CaptionSession s, TimeSpan now, bool stateChanged)
        {
            if (s.Log.Version == s.WrittenVersion) return;
            if (!stateChanged && s.HasWritten && now - s.LastWrite < CaptionWriteEvery) return;
            WriteCaptionsFile(s, now);
        }

        /// <summary>Render and replace the captions file. Called under the session's lock. A failure is logged once per
        /// recording by exception type, and the next write tries again.</summary>
        private bool WriteCaptionsFile(CaptionSession s, TimeSpan now)
        {
            string text = s.Log.Render(s.MeetingName, s.Paths.StartedAt, now);
            string failure = WriteCaptionsText(s.Paths.Captions, text);
            if (failure == null)
            {
                s.WrittenVersion = s.Log.Version;
                s.LastWrite = now;
                s.HasWritten = true;
                return true;
            }
            if (!s.WriteFailureLogged)
            {
                s.WriteFailureLogged = true;
                Log("captions: the captions file could not be written (" + failure + "); it is tried again at the next write");
            }
            return false;
        }

        /// <summary>The partial file beside the captions while one is being replaced.</summary>
        internal const string PartialSuffix = ".partial";

        /// <summary>
        /// Write <paramref name="text"/> to <paramref name="path"/> whole or not at all: into "&lt;path&gt;.partial" first,
        /// then moved over the old file, so a reader (or a crash) never meets half a file. UTF-8 without a BOM, as the
        /// transcript is written. Null when written, else the exception's type name. A seam, so the self-test can make the
        /// write fail.
        /// </summary>
        internal static Func<string, string, string> WriteCaptionsText = delegate(string path, string text)
        {
            try
            {
                string partial = path + PartialSuffix;
                File.WriteAllText(partial, text, new UTF8Encoding(false));
                File.Move(partial, path, true);
                return null;
            }
            catch (Exception ex) { return ex.GetType().Name; }
        };

        // ---- the pane ----

        /// <summary>"Check Teams captions now": one read, nothing saved, the answer in words. It shares the recording's
        /// gate, so it never runs beside a recording's read.</summary>
        private Task<string> CheckCaptionsNowAsync(System.Collections.Generic.IReadOnlyDictionary<string, string> pending)
        {
            if (Interlocked.CompareExchange(ref _captionReadInFlight, 1, 0) != 0)
                return Task.FromResult("Remembrance is reading Teams' captions for the recording right now; the Captions row says what it finds.");
            ICaptionSource source = CaptionSource();
            return Task.Run(delegate
            {
                try
                {
                    CaptionRead read;
                    try { read = source.Read() ?? CaptionRead.Unreadable("no answer", ""); }
                    catch (Exception ex) { read = CaptionRead.Unreadable(ex.GetType().Name, ""); }
                    string answer = DescribeCaptionCheck(read, TeamsInCall());
                    Log("captions: checked now: " + CaptionLogPhrase(CaptionLog.Classify(read, TeamsInCall(), true), read.Why, read.Profile));
                    return answer;
                }
                finally { Interlocked.Exchange(ref _captionReadInFlight, 0); }
            });
        }

        internal static string DescribeCaptionCheck(CaptionRead read, bool? teamsInCall)
        {
            switch (read.Kind)
            {
                case CaptionReadKind.Lines:
                    int lines = 0, named = 0;
                    foreach (CaptionLine line in read.Lines)
                    {
                        if (line == null || string.IsNullOrWhiteSpace(line.Text)) continue;
                        lines++;
                        if (line.Speaker.Length > 0) named++;
                    }
                    return lines == 0
                        ? "Found Teams captions, with no lines on screen yet. Nothing was saved."
                        : "Found Teams captions: " + Plural(lines, "line") + " on screen, " + named.ToString(CultureInfo.InvariantCulture) +
                          " with a speaker's name. Nothing was saved.";
                case CaptionReadKind.NoClient:
                    return "Teams is not running.";
                case CaptionReadKind.NoneShowing:
                    return teamsInCall == false
                        ? "Teams is open but not in a call, so there are no captions to read."
                        : "Teams is running, but no captions are showing. Turn on live captions in a meeting and press this again.";
                default:
                    return NotReadableSentence(read.Why) + " Nothing was saved.";
            }
        }

        /// <summary>The not-readable sentence: no layout profile at all, Teams not answering, or a layout that has changed.</summary>
        internal static string NotReadableSentence(string why)
        {
            if (why == CaptionRead.NoProfileWhy)
                return "⚠ This version of Remembrance cannot read Teams' captions yet: it does not know how Teams lays them out. " +
                       "A Remembrance update will add it.";
            if (why == CaptionRead.StalledWhy)
                return "⚠ Teams is not answering, so its captions cannot be read right now.";
            return "⚠ Teams shows captions, but Remembrance cannot read them: Teams has changed how its window is built. " +
                   "A Remembrance update is needed to read them again.";
        }

        internal const string CaptionsOffLine =
            "Off. When on, Remembrance reads the live captions Teams shows on this computer while a recording runs, and saves " +
            "them beside the recording as captions. Nothing is sent anywhere.";
        internal const string CaptionsOnLine =
            "On. While a recording runs, Remembrance reads Teams' live captions once a second from the Teams window and saves " +
            "them in a \".captions.txt\" file beside the transcript, kept like the transcript (the 72-hour purge takes only " +
            "audio and snapshots). Turn on live captions in the meeting. Teams keeps no captions after the meeting; this keeps " +
            "them on this computer, and Remembrance tells nobody else in the meeting.";

        /// <summary>The Captions row: off, on and waiting for a recording, or what this recording's captions are doing.</summary>
        private string CaptionsRowLine()
        {
            CaptionSession s = _captions;
            if (s == null)
            {
                string last = _lastCaptionsLine;
                string idle = _settings.GetBool(CaptionsOnKey, false) ? CaptionsOnLine : CaptionsOffLine;
                return last == null ? idle : idle + " " + last;
            }
            CaptionState state;
            TimeSpan since;
            int lines;
            string why;
            lock (s.Lock)
            {
                state = s.Off ? CaptionState.Off : s.Log.State;
                since = s.Log.StateSince;
                lines = s.Log.LineCount;
                why = s.Log.LastWhy;
            }
            switch (state)
            {
                case CaptionState.Starting: return "Reading Teams captions: starting.";
                case CaptionState.Reading: return "Reading Teams captions: " + Plural(lines, "line") + " so far.";
                case CaptionState.Waiting:
                    return "No captions showing in Teams yet. Turn on live captions in the meeting. If they are on and this stays, " +
                           "Teams has changed how its window is built and Remembrance needs an update.";
                case CaptionState.NotShowing:
                    return "Teams captions are not showing since " + LocalTimeOf(s.Paths, since) +
                           "; the captions file marks the gap. Turn live captions back on in the meeting to go on.";
                case CaptionState.NoTeams: return "Teams is not running, so there are no captions to read. The recording goes on.";
                case CaptionState.NotInCall: return "Teams is open but not in a call, so there are no captions to read. The recording goes on.";
                case CaptionState.Stalled: return NotReadableSentence(CaptionRead.StalledWhy) + " The recording goes on.";
                case CaptionState.NotReadable:
                    return NotReadableSentence(why) + " The recording goes on without captions, and the captions file says from when.";
                default:
                    return "Turned off during this recording; nothing more is read. The captions file keeps what was read before.";
            }
        }

        private static string LocalTimeOf(CapturePaths paths, TimeSpan since)
        {
            return paths.StartedAt.Add(since).ToLocalTime().ToString("t", CultureInfo.CurrentCulture);
        }

        /// <summary>The Status line's captions part: nothing while the switch is off and nothing was read.</summary>
        private string CaptionsStatusSegment()
        {
            CaptionSession s = _captions;
            if (s == null) return _settings.GetBool(CaptionsOnKey, false) ? "  |  captions: on" : "";
            CaptionState state;
            int lines;
            string why;
            lock (s.Lock)
            {
                state = s.Off ? CaptionState.Off : s.Log.State;
                lines = s.Log.LineCount;
                why = s.Log.LastWhy;
            }
            switch (state)
            {
                case CaptionState.Starting: return "  |  captions: starting";
                case CaptionState.Reading: return "  |  captions: reading Teams (" + Plural(lines, "line") + ")";
                case CaptionState.Waiting:
                case CaptionState.NotShowing: return "  |  captions: not showing in Teams";
                case CaptionState.NoTeams: return "  |  captions: Teams not running";
                case CaptionState.NotInCall: return "  |  captions: Teams not in a call";
                case CaptionState.Stalled: return "  |  ⚠ captions: Teams is not answering";
                case CaptionState.NotReadable:
                    return why == CaptionRead.NoProfileWhy
                        ? "  |  ⚠ captions: cannot be read yet (this version does not know Teams' layout)"
                        : "  |  ⚠ captions: cannot be read (Teams has changed)";
                default: return "  |  captions: turned off for this recording";
            }
        }
    }
}
