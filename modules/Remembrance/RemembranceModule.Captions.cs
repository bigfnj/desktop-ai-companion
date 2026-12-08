using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.MeetingApps;
using DesktopAICompanion.Modules;

using DesktopAICompanion.RemembranceModule.CaptionReader;

namespace DesktopAICompanion.RemembranceModule
{
    /// <summary>
    /// Live captions beside a recording (N-remembrance-captions-01, lane bl/f; the design is lanes\f\DESIGN.md of the
    /// 2026-11-25 burn-down). While a recording runs and "Use Teams live captions in meeting transcripts" is on, the module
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
    /// ONE READ IN FLIGHT, AND IT CANNOT BE CANCELLED. The gate bounds how many UI Automation reads run (one per module:
    /// a recording's ticks and "Check Teams captions now" share it), not how long one takes: UI Automation has no
    /// cancellation, so a read Teams never answers holds the gate until UI Automation gives up on it. Nobody waits on it:
    /// the time the read began is kept beside the gate (<see cref="CaptionReadHeldFor"/>), every consumer that finds the
    /// gate held measures from that same moment, a recording calls it "Teams is not answering" once it reaches
    /// <see cref="CaptionStallAfter"/> whoever started it (an idle check, an earlier recording), and the check waits at most
    /// <see cref="CaptionCheckWait"/> for its own read before answering. A read that comes back late is dropped. A read
    /// queued before a stop or a switch-off checks the generation again just before it calls into Teams, and does not.
    ///
    /// WHAT REACHES THE LOG is metadata only: the outcome, counts, a reason code or an exception's type name, the layout
    /// profile's name. Never a caption, a speaker, a window title or the meeting's name (the self-test plants a marker in
    /// the fake captions and requires it absent from every log line).
    /// </summary>
    public sealed partial class RemembranceModule
    {
        internal const string CaptionsOnKey = "captionsOn";
        internal const string CaptionsRowId = "captionsRow";
        internal const string CaptionsOnLabel = "Use Teams live captions in meeting transcripts";
        internal const string CaptionDelayKey = "captionDelaySeconds";
        internal const string CaptionStaleKey = "captionStaleSeconds";
        private int CaptionDelaySeconds() => Math.Clamp(_settings.GetInt(CaptionDelayKey, CaptionTranscript.DefaultDelaySeconds), 0, 10);
        private int CaptionStaleSeconds() => Math.Clamp(_settings.GetInt(CaptionStaleKey, CaptionTranscript.DefaultStaleSeconds), 5, 120);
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
        // When the read holding the gate began, in CaptionNow ticks; 0 while the gate is free.
        private long _captionReadSince;
        private readonly System.Diagnostics.Stopwatch _captionWatch = System.Diagnostics.Stopwatch.StartNew();
        /// <summary>Test seam: how reads are started instead of Task.Run, so the self-test can hold one queued. Null in the
        /// shipped module.</summary>
        internal Func<Action, Task> CaptionRunForDiagnostics;
        /// <summary>How long "Check Teams captions now" waits for its own read before it answers that Teams is not
        /// answering. The self-test shortens it.</summary>
        internal static TimeSpan CaptionCheckWait = TimeSpan.FromSeconds(10);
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
            public bool StallApplied;
            public bool Frozen;
            public bool Off;
            public TimeSpan StoppedAt;
            public int WrittenVersion = -1;
            public bool HasWritten;
            public TimeSpan LastWrite;
            public bool WriteFailureLogged;
            public bool Announced;
            public string LastWriteFailure;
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
                bool written, staleAfterCut;
                TimeSpan cutAt = TimeSpan.Zero;
                string failure;
                lock (s.Lock)
                {
                    bool cut = keepUntil.HasValue && keepUntil.Value < s.StoppedAt;
                    if (cut) { cutAt = keepUntil.Value; s.Log.Cut(cutAt); }
                    s.Log.End(s.StoppedAt);
                    written = WriteCaptionsFile(s, s.StoppedAt);
                    // ONE RETRY AT THE STOP (lane bl/f review): the last write is the one that applies the trim, so a single
                    // failed attempt is not left to stand when a second may get through.
                    if (!written) written = WriteCaptionsFile(s, s.StoppedAt);
                    // A failed periodic write can leave untrimmed text in the staging file even when the last successful
                    // flush preceded the cut. After two failed final writes either file may need the user's attention.
                    staleAfterCut = !written && cut;
                    failure = s.LastWriteFailure;
                    lines = s.Log.LineCount;
                    gaps = s.Log.GapCount;
                }
                Log("captions: " + (written ? "saved " : "could not save ") + Plural(lines, "line") + ", " + Plural(gaps, "gap"));
                if (staleAfterCut)
                {
                    string captionName = Path.GetFileName(s.Paths.Captions);
                    // A date-layout filename may contain a meeting title. Use the start time and filename pattern in the log.
                    string logName = captionName == CaptureStore.FolderPrefix + CaptureStore.CaptionsSuffix
                        ? captionName : "<recording name>" + CaptureStore.CaptionsSuffix;
                    Log("captions: the trimmed captions could not be written after a retry (" + (failure ?? "unknown") +
                        ") for the recording started " +
                        s.Paths.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH-mm", CultureInfo.InvariantCulture) +
                        ". Either \"" + logName + "\" or \"" + logName + PartialSuffix +
                        "\" may still hold words from after the meeting-end cut at " + CaptionLog.Stamp(cutAt) +
                        ". Please delete both files if present.");
                    _lastCaptionsLine = "⚠ Last recording: the trimmed captions could not be written. Either \"" +
                        s.Paths.Captions + "\" or \"" + captionName + PartialSuffix +
                        "\" beside it may still hold words from after the meeting-end cut at " + CaptionLog.Stamp(cutAt) +
                        ". Delete both files if present.";
                    // THE WHOLE FILE, NEVER ITS LATER LINES (lane bl/f, third review): a line first seen before the cut and
                    // corrected after it keeps its earlier time in the file, so "delete the lines after the cut" would keep
                    // words and a speaker from after it.
                }
                else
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
            if (!TryTakeCaptionGate())
            {
                NoteCaptionStall(s);
                return null;
            }
            int generation = Volatile.Read(ref _captionGeneration);
            ICaptionSource source = CaptionSource();
            return RunCaptionRead(delegate
            {
                try
                {
                    // Again just before calling into Teams: a read queued before a stop or a switch-off must not start.
                    if (generation != Volatile.Read(ref _captionGeneration)) return;
                    CaptionRead read;
                    try { read = source.Read() ?? CaptionRead.Unreadable("no answer", ""); }
                    catch (Exception ex) { read = CaptionRead.Unreadable(ex.GetType().Name, ""); }
                    ApplyCaptionRead(s, generation, read, TeamsInCall());
                }
                catch (Exception ex) { Log("captions: a read failed (" + ex.GetType().Name + ")"); }
                finally { ReleaseCaptionGate(); }
            });
        }

        private Task RunCaptionRead(Action read)
        {
            Func<Action, Task> run = CaptionRunForDiagnostics;
            return run != null ? run(read) : Task.Run(read);
        }

        /// <summary>The module's clock for the gate: the self-test's when it stands one in, else a stopwatch.</summary>
        private TimeSpan CaptionNow()
        {
            Func<TimeSpan> clock = CaptionClockForDiagnostics;
            return clock != null ? clock() : _captionWatch.Elapsed;
        }

        /// <summary>Take the one read slot, and note when the read began, before anyone else can find it held.</summary>
        private bool TryTakeCaptionGate()
        {
            if (Interlocked.CompareExchange(ref _captionReadInFlight, 1, 0) != 0) return false;
            Interlocked.Exchange(ref _captionReadSince, Math.Max(1L, CaptionNow().Ticks));
            return true;
        }

        private void ReleaseCaptionGate()
        {
            Interlocked.Exchange(ref _captionReadSince, 0);
            Interlocked.Exchange(ref _captionReadInFlight, 0);
        }

        /// <summary>How long the read holding the gate has run, measured from when it began (the shared stall clock); null
        /// while the gate is free.</summary>
        private TimeSpan? CaptionReadHeldFor()
        {
            long since = Interlocked.Read(ref _captionReadSince);
            if (Volatile.Read(ref _captionReadInFlight) == 0 || since == 0) return null;
            TimeSpan held = CaptionNow() - new TimeSpan(since);
            return held < TimeSpan.Zero ? TimeSpan.Zero : held;
        }

        internal Task CaptionTickForSelfTest() { return CaptionTick(); }
        internal bool CaptionTimerRunningForSelfTest { get { return _captionTimer != null; } }
        internal bool CaptionGateHeldForSelfTest { get { return Volatile.Read(ref _captionReadInFlight) != 0; } }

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
            bool reasonChanged;
            bool announce = false;
            lock (s.Lock)
            {
                if (generation != Volatile.Read(ref _captionGeneration) || s.Frozen || s.Off) return;
                s.StallApplied = false;
                before = s.Log.State;
                string previousWhy = s.Log.LastWhy;
                TimeSpan now = s.Elapsed();
                s.Log.Apply(read, now, teamsInCall);
                after = s.Log.State;
                why = s.Log.LastWhy;
                reasonChanged = after == CaptionState.NotReadable && why != previousWhy;
                WriteCaptionsWhenDue(s, now, after != before);
                if (after == CaptionState.NotReadable && !s.Announced) { s.Announced = true; announce = true; }
                profile = s.Log.LastProfile;
            }
            if (after != before || reasonChanged)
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
                if (s.Frozen || s.Off || s.StallApplied) return;
                // Whoever started the read holding the gate: this recording, an earlier one, or an idle check.
                TimeSpan? held = CaptionReadHeldFor();
                if (!held.HasValue || held.Value < CaptionStallAfter) return;
                TimeSpan now = s.Elapsed();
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
                case CaptionState.Waiting: return "none found in Teams yet";
                case CaptionState.NotShowing: return "none found in Teams";
                case CaptionState.NoTeams: return "Teams is not running";
                case CaptionState.NoWindow: return "Teams has no window to read";
                case CaptionState.NotInCall: return "none found in Teams; Teams not using the microphone";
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
            s.LastWriteFailure = failure;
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
                File.WriteAllText(path + PartialSuffix, text, new UTF8Encoding(false));
                File.Move(path + PartialSuffix, path, true);
                return null;
            }
            catch (Exception ex)
            {
                // A write that fails takes its staging copy with it where it can (lane bl/f review): the captions left
                // beside the recording are the last ones written whole, never a stray copy of newer text.
                try { File.Delete(path + PartialSuffix); } catch { }
                return ex.GetType().Name;
            }
        };

        // ---- the pane ----

        /// <summary>"Check Teams captions now": one read, nothing saved, the answer in words. It shares the recording's
        /// gate, so it never runs beside a recording's read.</summary>
        private Task<string> CheckCaptionsNowAsync(System.Collections.Generic.IReadOnlyDictionary<string, string> pending)
        {
            if (!TryTakeCaptionGate())
            {
                // An earlier read is still out (a recording's, or an earlier press's that Teams never answered): said at once.
                TimeSpan? held = CaptionReadHeldFor();
                return Task.FromResult(held.HasValue && held.Value >= CaptionStallAfter
                    ? NotReadableSentence(CaptionRead.StalledWhy) + " Nothing was saved."
                    : CaptionCheckBusy);
            }
            ICaptionSource source = CaptionSource();
            var answered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            RunCaptionRead(delegate
            {
                try
                {
                    CaptionRead read;
                    try { read = source.Read() ?? CaptionRead.Unreadable("no answer", ""); }
                    catch (Exception ex) { read = CaptionRead.Unreadable(ex.GetType().Name, ""); }
                    bool? inCall = TeamsInCall();
                    Log("captions: checked now: " + CaptionLogPhrase(CaptionLog.Classify(read, inCall, true), read.Why, read.Profile));
                    answered.TrySetResult(DescribeCaptionCheck(read, inCall));
                }
                catch (Exception ex) { answered.TrySetResult(NotReadableSentence(ex.GetType().Name) + " Nothing was saved."); }
                finally { ReleaseCaptionGate(); }
            });
            return BoundedCheckAnswer(answered.Task);
        }

        /// <summary>The press waits at most <see cref="CaptionCheckWait"/>: a read Teams never answers keeps the gate until it
        /// returns (and is then dropped), but the press is answered now.</summary>
        private static async Task<string> BoundedCheckAnswer(Task<string> answer)
        {
            Task first = await Task.WhenAny(answer, Task.Delay(CaptionCheckWait)).ConfigureAwait(false);
            return first == answer ? answer.Result : NotReadableSentence(CaptionRead.StalledWhy) + " Nothing was saved.";
        }

        internal const string CaptionCheckBusy =
            "An earlier read of Teams' captions is still running. Press this again in a moment. Nothing was saved.";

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
                    return read.Why == CaptionRead.NoWindowWhy
                        ? "Teams is running, but Remembrance finds no Teams window to read."
                        : "Teams is not running.";
                case CaptionReadKind.NoneShowing:
                    // A region not found cannot prove captions are off (lane bl/f review): both causes are named.
                    return teamsInCall == false
                        ? CaptionsMicIdleCheck
                        : CaptionsNoneFoundCheck;
                default:
                    return NotReadableSentence(read.Why) + " Nothing was saved.";
            }
        }

        /// <summary>The not-readable sentence: no layout profile at all, Teams not answering, a layout that has changed, or
        /// more than one place (or reading) that looks like captions.</summary>
        internal static string NotReadableSentence(string why)
        {
            if (why == CaptionRead.NoProfileWhy)
                return "⚠ This version of Remembrance cannot read Teams' captions yet: it does not know how Teams lays them out. " +
                       "A Remembrance update will add it.";
            if (why == CaptionRead.StalledWhy)
                return "⚠ Teams is not answering, so its captions cannot be read right now.";
            // ONLY WHAT THE READ ESTABLISHED (lane bl/f review): a region that did not parse may mean Teams changed; a read
            // that failed (an exception's type) says only that it failed.
            if (why == CaptionRead.LayoutWhy)
                return "⚠ Teams' captions are not in a layout Remembrance knows: Teams may have changed how its window is built. " +
                       "A Remembrance update is needed to read them.";
            // ONE REGION OR NONE (marathon-1201): more than one place matched, or the profiles that found one place read it
            // differently, so none was read. Not that Teams changed, and not that the read failed.
            if (why == CaptionRead.AmbiguousWhy)
                return AmbiguousSentence;
            return "⚠ Remembrance could not read Teams' captions: the read failed" + (string.IsNullOrEmpty(why) ? "." : " (" + why + ").");
        }

        internal const string AmbiguousSentence =
            "⚠ Remembrance found more than one place in Teams that looks like captions, or more than one way to read them, " +
            "so it read none of them rather than risk reading the wrong one.";

        // WHAT A MISSING REGION ESTABLISHES (lane bl/f review): Remembrance did not find the captions where it looks. Not that
        // Teams changed, and not, from the microphone record alone, that Teams is out of a call: a listener can be in a meeting
        // without Teams holding the microphone. The microphone is reported beside the finding, as the evidence it is.
        internal const string CaptionsWaitingLine =
            "Remembrance finds no captions in Teams yet. Turn on live captions in the meeting; if they are on and this stays, " +
            "Remembrance cannot find them in this Teams window and may need an update.";
        internal const string CaptionsMicIdleLine =
            "Remembrance finds no captions in Teams, and Teams is not using the microphone. The recording goes on.";
        internal const string CaptionsNoneFoundCheck =
            "Teams is running, but Remembrance finds no captions in it. Turn on live captions in a meeting and press this again; " +
            "if they are on, Remembrance cannot find them in this Teams window and may need an update.";
        internal const string CaptionsMicIdleCheck =
            "Remembrance finds no captions in Teams, and Teams is not using the microphone.";

        internal const string CaptionsOffLine =
            "Off. Turn this on to use Teams captions and speaker names in the meeting transcript. " +
            "If summaries are enabled, the selected summary service receives that transcript.";
        internal const string CaptionsOnLine =
            "On. Turn on live captions in Teams. The transcript uses the captions and speaker names Teams shows. " +
            "Recording text fills gaps when available. The .captions.txt file beside the transcript keeps the original " +
            "caption record. An enabled summary service receives the transcript, including the speaker names.";
        private const string CaptionsNoLayoutLine =
            "This version cannot read live Teams captions yet. Recordings use your usual transcription settings.";

        /// <summary>The Captions row: off, on and waiting for a recording, or what this recording's captions are doing.</summary>
        private string CaptionsRowLine()
        {
            CaptionSession s = _captions;
            if (s == null)
            {
                string last = _lastCaptionsLine;
                bool on = _settings.GetBool(CaptionsOnKey, false);
                string idle = on ? CaptionsOnLine : CaptionsOffLine;
                if (CaptionSource() is TeamsCaptionSource teams && !teams.HasLayoutProfile)
                    idle = on ? "On. " + CaptionsNoLayoutLine + " " + SummaryRoute.SpeakerDisclosure : "Off. " + CaptionsNoLayoutLine;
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
                case CaptionState.Waiting: return CaptionsWaitingLine;
                case CaptionState.NotShowing:
                    return "Remembrance has found no captions in Teams since " + LocalTimeOf(s.Paths, since) +
                           "; the captions file marks the gap. If live captions were turned off, turn them back on in the meeting.";
                case CaptionState.NoWindow:
                    return "Teams is running, but Remembrance finds no Teams window to read. The recording goes on.";
                case CaptionState.NoTeams: return "Teams is not running, so there are no captions to read. The recording goes on.";
                case CaptionState.NotInCall: return CaptionsMicIdleLine;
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
                case CaptionState.NotShowing: return "  |  captions: none found in Teams";
                case CaptionState.NoWindow: return "  |  captions: no Teams window found";
                case CaptionState.NoTeams: return "  |  captions: Teams not running";
                case CaptionState.NotInCall: return "  |  captions: none found in Teams (Teams not using the microphone)";
                case CaptionState.Stalled: return "  |  ⚠ captions: Teams is not answering";
                case CaptionState.NotReadable:
                    return why == CaptionRead.NoProfileWhy
                        ? "  |  ⚠ captions: cannot be read yet (this version does not know Teams' layout)"
                        : why == CaptionRead.LayoutWhy
                            ? "  |  ⚠ captions: not in a layout Remembrance knows"
                            : why == CaptionRead.AmbiguousWhy
                                ? "  |  ⚠ captions: more than one captions area or reading found, none read"
                                : "  |  ⚠ captions: the read failed";
                default: return "  |  captions: turned off for this recording";
            }
        }
    }
}
