using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.CodingAgent;   // the coding-agent CLI runner (shared/CodingAgentCli, lane feature/cli-backend)
using DesktopAICompanion.ModuleKit;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.RemembranceModule
{
    /// <summary>
    /// Records a meeting (a selectable microphone + the system output over WASAPI loopback), transcribes it
    /// offline with a local Whisper, names it from the calendar (the Reminder module's "meeting.current"
    /// shared-context publish, else a timestamp), snapshots the screen on a hotkey, and purges the audio +
    /// snapshots after 72 hours while keeping the transcript. Start/stop and snapshot are on the tray and a
    /// global hotkey each. A visible "recording" indicator (tray text + a spoken cue) shows while capturing.
    /// Since 2.4.0 a recording is watched: questions by the clock when the meeting looks over, when the calendar end
    /// passes, when the next meeting starts and at "Longest recording" (RemembranceModule.Watch.cs, RecordingWatch.cs).
    /// </summary>
    public sealed partial class RemembranceModule : IModule
    {
        internal const string Id = "remembrance";
        private const int PurgeIntervalMs = 60 * 60 * 1000;   // hourly
        private const int FirstPurgeDelayMs = 60 * 1000;      // the first tick only; see Init

        private const string DefaultRecordHotkey = "Ctrl+Alt+R";
        private const string DefaultSnapshotHotkey = "Ctrl+Alt+S";

        private IHost _host;
        private IModuleStorage _storage;
        private IModuleSettings _settings;
        private SynchronizationContext _ui;
        private System.Windows.Forms.Timer _purgeTimer;
        private EventHandler _purgeHandler;
        // Held in a field for the same reason _purgeHandler is: you cannot unsubscribe a delegate you did not
        // keep, and an event this module stays subscribed to outlives Shutdown. See Shutdown for what that
        // costs.
        private Action _hostShutdownHandler;
        // The pane this module gave the host, held so that a summary or a Validate finishing while it is open can say its
        // Info rows changed (N-cli-model-effort-07, OptionsPane.NotifyInfoChanged: see NotifyInfoChanged).
        private OptionsPane _pane;
        private readonly List<IDisposable> _hotkeys = new List<IDisposable>();

        private AudioRecorder _recorder;
        private CapturePaths _current;
        private string _currentMeetingName = "";
        private IReadOnlyList<string> _currentAttendees;
        private volatile bool _recording;
        private string _currentBase = "";
        private string _lastStatus = "Idle.";
        // Why the last Apply was refused, said on the Status line until the next Apply gets past the refusal; null when
        // it was not (N-followups-02, lane feature/followups2: a storage location that is not a full path). See Save.
        private string _applyRefusal;
        // Interlocked single-flight gate for the snapshot's background capture; see TakeSnapshot.
        private int _snapshotInFlight;
        // Interlocked single-flight gate for the Ollama model pull; see StartRecommendedPull (RA-159).
        private int _pullInFlight;
        // Interlocked single-flight gates for the two cards' Validate buttons, the pull's shape (RA-159).
        private int _summaryCheckInFlight;
        private int _whisperCheckInFlight;
        // The running pull's latest progress line, for the answer "Download that model" gives when the pull is
        // still going at its bound (BUG-013). Its own field rather than _lastStatus, which a transcription
        // finishing in the same seconds would overwrite.
        private volatile string _lastPullProgress = "";
        private int _purgesStarted;
        // Cancels a Whisper install still running when the module shuts down (F184).
        private CancellationTokenSource _installCts;
        // The coding-agent CLI runner (2.1.0, lane feature/cli-backend): one per module instance over this module's own
        // folder, shared by the summaries and the CLI card's Validate and Update CLI, so one CLI call at a time holds.
        private CodingAgentCli _cli;
        /// <summary>Test seam: the runner Init uses instead of building one, set before Init (one over a fake CLI).
        /// Null in the shipped module.</summary>
        internal CodingAgentCli CliForDiagnostics;

        // The cloud provider's API key (2.2.0, CloudSummary.cs), sealed in this module's cloud folder; built in Init.
        private CloudKeyStore _cloudKeys;
        /// <summary>Test seam: the transport every cloud call is built on instead of the real one (a fake provider).
        /// Null in the shipped module.</summary>
        internal System.Net.Http.HttpMessageHandler CloudHandlerForDiagnostics;
        // The cloud card's Status row: the last Validate this session, like the CLI card's.
        private volatile string _lastCloudValidation;

        public ModuleInfo Info { get; } = new ModuleInfo
        {
            Id = Id,
            Name = "Remembrance",
            Version = "2.13.2",  // 2.13.2: Remembrance works as before. This version changes only its self-test. The
                                 //        self-test checks that verification removes its temporary folder after
                                 //        stopping a stalled transcription tool. The two-second timeout in that check
                                 //        now starts after the stand-in transcription process confirms it has the
                                 //        sample audio file open. Previously the timer could start before the file was
                                 //        open. If the stand-in exits before confirming, the self-test reports its
                                 //        exit code and includes the end of its error output when available (the
                                 //        backlog marathon of 2026-12-01).
                                 // 2.13.1: Remembrance confirms an unreadable-captions gap after three consecutive
                                 //        reads in Teams report that problem. If the reason changes during those reads
                                 //        or later in the same gap, each stretch now starts at the first read that
                                 //        reported its reason. Previously the whole gap carried one reason. A change
                                 //        of reason also refreshes the open Remembrance pane. For example, when an
                                 //        unfamiliar layout gives way to multiple possible captions areas, both the
                                 //        Captions row and Status line show the new reason. Other gaps, such as Teams
                                 //        not running or no captions found, are recorded as before. The search
                                 //        interval is unchanged. With the same Teams windows, a periodic search
                                 //        becomes due five seconds after the previous search began and runs on the
                                 //        first available read at or after that point. A late read can therefore delay
                                 //        discovery of another matching area beyond the five seconds stated
                                 //        previously. If the self-test times out while its hidden captions window is
                                 //        opening, the window's own thread now tries to close it. Previously the
                                 //        window could stay open. This change is confined to the self-test (the
                                 //        backlog marathon of 2026-12-01).
                                 // 2.13.0: Remembrance can now read Teams' live captions in one layout: new Teams
                                 //        version 26304 with the captions at the bottom of the meeting window. Reading
                                 //        them is still off until you turn it on under Sources. The layout's only
                                 //        marker is its English label "Live Captions", so Teams in another display
                                 //        language reads as no captions found, and other Teams versions and placements
                                 //        (top, the side panel, popped out) were not observed: they may read as no
                                 //        captions found or as a layout Remembrance does not know, and the recording
                                 //        then follows your usual transcription settings. Each caption is read as the
                                 //        speaker's name, then the words; that order is a hypothesis from one sample
                                 //        until it is checked in a real meeting, so the two may appear swapped.
                                 //        Remembrance reads captions only when a search of Teams' windows finds
                                 //        exactly one place that matches. When more than one place
                                 //        looks like captions, or the layouts that found one place read it differently,
                                 //        it reads none of them and says so in words on the Captions row, the Status
                                 //        line and in the captions file. Between searches it re-reads only the place
                                 //        the last search found, and only while Teams' windows are the ones that search
                                 //        looked in and that place still matches the layout's description of the
                                 //        captions area. A read that finds changed windows or loses that place
                                 //        searches again immediately. With the same windows, the next periodic
                                 //        search is due five seconds after the previous search began. It runs on
                                 //        the first available read at or after that point, so a delayed read can
                                 //        postpone detection of a second matching place. The script that
                                 //        describes Teams' caption layout reads and reports the same properties as
                                 //        before; only its comments and the wording of its warning about sharing its
                                 //        output changed, and it is not part of the module download (the backlog
                                 //        marathon of 2026-12-01).
                                 // 2.12.2: Nothing changes in what Remembrance does. Its self-test now waits until the
                                 //        summary of the transcript it picked has finished, whether it succeeded or
                                 //        failed, before it deletes that transcript, and if the wait runs out it leaves
                                 //        the file in place instead of deleting it. Before, it could take the previous
                                 //        transcript's finished status for its own and delete the file while the
                                 //        summary was still reading it, which made the self-test fail now and then with
                                 //        a file-in-use error (the backlog marathon of 2026-12-01).
                                 // 2.12.1: The next-meeting and recording-offer questions shorten long meeting names
                                 //        without splitting a UTF-16 surrogate pair (F-A2). Building a WAV from samples
                                 //        refuses a buffer that ends partway through a frame (F-A16, in the shared
                                 //        ModuleKit) (the backlog marathon of 2026-12-01).
                                 // 2.12.0: Reading Teams captions is off by default. This version has no Teams layout
                                 //        profile, so turning it on cannot read captions from a live meeting. Before recording,
                                 //        the Captions row explains this with the switch on or off. Recordings use the existing
                                 //        transcription settings. Once a Teams layout is supported, the transcript will use
                                 //        Teams captions and the speaker names Teams supplies. Local Whisper can fill gaps
                                 //        from recorded speech. Summarizing that transcript sends the speaker names to the
                                 //        selected summary route, local or cloud.
                                 // 2.11.0: the cloud provider's API key and its proof are one sealed record. Only
                                 //        Validate proves a key, against the provider origin on screen (scheme, host
                                 //        and port, IPv6 included); Refresh never sends an unproved key; a key saved
                                 //        by an earlier version goes to no summary until Validate succeeds once
                                 //        (N-audit-1106-278). A summary is sent only if, just before the transcript
                                 //        leaves, it is still on and still bound for the same destination, the Ollama
                                 //        fallback of an oversized transcript included, and the follow-up re-reads
                                 //        its switch, scope and CLI at dispatch (N-audit-1106-389). Whisper setup
                                 //        checks the downloaded model and zip against the SHA-256 the publisher
                                 //        states before they get their names, says plainly what was and was not
                                 //        verified, and rechecks a model already on disk against the record of its
                                 //        verified download (N-audit-1106-390). The pull-shutdown self-check no
                                 //        longer fails under load (N-remembrance-pull-shutdown-flake-01).
                                 // 2.10.1: from the 2026-11-06 audit. "Transcribe a WAV file..." that fails on a
                                 //        capture's own recording no longer overwrites the transcript beside it with a
                                 //        stub, and the Status line gives the reason and says the earlier one is kept
                                 //        (N-audit-1106-040). whisper-cli runs in a job that ends it with the app, and a
                                 //        stub is on disk while it runs (N-audit-1106-041). A recording saved as the app
                                 //        closes gets that stub too, saying it was never transcribed (N-audit-1106-038).
                                 //        "Rename older recordings" moves an old capture's follow-up with the rest of it
                                 //        (N-audit-1106-276). A capture that ends mid-meeting (a headset unplugged, a
                                 //        Bluetooth drop) is on the Status line and in the log while the recording goes
                                 //        on, one warning per track; it was logged only at the stop, and a second such
                                 //        end overwrote the first (N-audit-1106-036). Each start, and each purge pass,
                                 //        counts the recordings with audio and no transcript, and the Status line says
                                 //        how many and when the purge reaches the oldest (N-audit-1106-038). The self-test
                                 //        of a rename whose target appeared after the plan now requires the move's own
                                 //        refusal, ERROR_ALREADY_EXISTS (N-shimeji-1106-06). A transcript whose title
                                 //        opens with "[Transcription pending]" is no longer taken for a stub, so a failed
                                 //        re-run leaves it as it was (N-cxr-w1-01). A whisper-cli whose job Windows
                                 //        refuses is stopped and the stub says why, where it ran on outside the job and
                                 //        could outlive the app (N-cxr-w1-02). "Run the follow-up on the latest
                                 //        summary" picks only from the summaries Remembrance wrote, by the purge's own
                                 //        shapes, where the newest summary in any folder under the storage location could
                                 //        be sent to the CLI (N-audit-1106-039). A follow-up that reads the transcript
                                 //        too sends the file "Summarize a transcript..." was given, whatever its name,
                                 //        and a transcript that is not there is said so, not called unreadable
                                 //        (N-audit-1106-279). A snapshot refused before its capture starts says why,
                                 //        aloud and on the Status line; it was only logged (N-audit-1106-281).
                                 //        "Transcribe a WAV file..." uses the host's file picker, so the self-test can
                                 //        press it (N-audit-1106-282). Self-test: the Network Protection read's key order
                                 //        is pinned on chosen values, the failed-save check claims only the settings
                                 //        file, and the log-leak check reads every line (N-audit-1106-283, -284, -285).
                                 //        A capture that ends mid-meeting refreshes an Options pane already open, so
                                 //        its Status line shows the warning (N-cxr-w2-01). The count of recordings with
                                 //        no transcript walks the earlier storage folders the purge also deletes from,
                                 //        and says when one is there (N-cxr-w2-02); the purge waits for the count in
                                 //        flight, so its warning is up before anything is deleted (N-cxr-w2-03).
                                 //        Self-test: the recorder checks give each stop a short wait of their own, so
                                 //        the BUG-009 case finishes inside the harness's bound (N-shimeji-1106-18).
                                 //        The follow-up pairs a summary with the transcript it was made from once that
                                 //        summary is written: a second file of the same name whose summary failed, or
                                 //        was still running, sent the first file's summary with the second file's text
                                 //        (N-cxr-w34-02). A Join & record request that comes while a recording runs is
                                 //        dropped when it stops, with a log line, where it started another recording on
                                 //        the first idle tick after a stop within the minute (N-audit-1106-287). The
                                 //        code now says that request is trusted by convention, not checked: any loaded
                                 //        module can publish it (N-audit-1106-288). A transcript that cannot be written
                                 //        is a failed run that says so, and whisper-cli's own "<name>.whisper.txt" stays
                                 //        beside the audio until the transcript is on disk; the write's failure was
                                 //        swallowed, the words deleted first, and "Transcript ready." said
                                 //        (N-audit-1106-289). A recording whose transcription fails while Whisper is set
                                 //        up says "Saved, but transcription failed" with the reason, on the Status line
                                 //        and aloud; it said Whisper was not set up whatever went wrong
                                 //        (N-bd-w6-remembrance-1-01). The Whisper check behind Validate and "Set up
                                 //        Whisper for me" runs whisper-cli in the kill-on-close job transcription uses, and
                                 //        fails with the same reason when Windows refuses it; closing the app during a
                                 //        check left whisper-cli running for up to five minutes (N-bd-remembrance-1-01). A
                                 //        check that overran waits for whisper-cli to end before it deletes its scratch
                                 //        folder, which was left in %TEMP% for good (N-audit-1106-290). The Older
                                 //        recordings line reads the storage folder in the background and says so until it
                                 //        has; every open and refresh of the Options pane walked it on the UI thread, so a
                                 //        folder on a slow or offline share stalled the window (N-audit-1106-286).
                                 //        Self-test: "Summarize a transcript..." and "Transcribe a WAV file..." check the
                                 //        file kind and extension they ask the host's picker for, now that the test host
                                 //        records the request (N-bd-w3-remembrance-1-02). The module folder ships the
                                 //        licence texts of NAudio and System.Numerics.Tensors, with Tensors'
                                 //        third-party notices, beside their DLLs (N-audit-1106-017).
                                 // 2.10.0: one Claude Code sign-in, shared with AI Brain (host 1.8.0's
                                 //        IHostCredentials, BACKLOG N-cli-token-02, the owner's decision of
                                 //        2026-10-29), behind the ClaudeCodeSignIn grant, so MinHostVersion rises to
                                 //        1.8.0; a valid token saved before moves into it on the first start. A blank
                                 //        storage location on a machine with no Documents folder records nowhere and
                                 //        says why on the Status line, where it used to record into a path relative to
                                 //        wherever the app was started (N-modules-fixes-02). A typed storage location
                                 //        that is not a full path ("Recordings", "\Recordings", "C:Recordings") is
                                 //        refused at Apply, nothing saved and the Status line saying why; one saved
                                 //        before is never resolved, so a recording does not start and says why, and the
                                 //        purge, Older recordings and the follow-up leave it alone (N-followups-02).
                                 //        The self-test records into a scratch folder, never the real
                                 //        Documents\Remembrance
                                 //        (N-remembrance-test-documents-01). From the 2026-10-29 audit: when Apply refuses
                                 //        a sign-in token, the Status line says why and never shows the token; Remove
                                 //        token no longer closes a shared sign-in that holds nothing; the old token moves
                                 //        in the background, never while Settings opens or applies; and an earlier storage
                                 //        folder 2.9.0 remembered without a full path is dropped from the hourly purge
                                 //        instead of being looked up in the app's working folder and logged as unreadable
                                 //        (N-audit-20261029-01, -02, -05, -07). An API key Apply refuses says why on the
                                 //        Status line, as a refused sign-in token does, never the key (N-audit-runner-01).
                                 // 2.9.0: the summary is saved as Markdown, "<name>.summary.md" (the owner's request of
                                 //        2026-10-29: its text is Markdown). Summaries saved before keep ".summary.txt";
                                 //        the purge, the follow-up, the free-name check and "Rename older recordings"
                                 //        treat both endings alike.
                                 // 2.8.0: the summary's prompt is the built-in one, now asking for an overview, a part
                                 //        per topic, decisions with their reasoning, a table of action items and open
                                 //        questions, or the user's own .txt file ("Summary prompt"), read again for
                                 //        every summary; an unusable file falls back to the built-in prompt and the
                                 //        Status line says why; "Save the built-in prompt to a file..." writes it out.
                                 //        The CLI's system prompt no longer asks for plain text, and a cloud summary
                                 //        cut at the provider's output limit says so. The After the summary card (off
                                 //        by default) passes each written summary, with the text of a follow-up prompt
                                 //        file, to a second CLI (Codex by default) and saves the answer beside it as
                                 //        "<name> - follow-up.md"; "Run the follow-up on the latest summary" runs it by
                                 //        hand. MinHostVersion stays 1.7.0 (owner requests, 2026-10-27).
                                 // 2.7.0: an open options pane shows a summary or a Validate that finished while it was
                                 //        open (OptionsPane.NotifyInfoChanged), and Load keeps a background write's
                                 //        record across that refresh; an Apply stores a field only when it changed. The
                                 //        Coding-agent CLI card has one row per CLI, each live only while its CLI is
                                 //        chosen on screen and filled in when its details read lands, and gains the
                                 //        "Keep my Claude Code settings out of companion calls" switch, off by default;
                                 //        Remove token greys with the token row while Codex CLI is chosen (host 1.7.0's
                                 //        PaneAction.EnabledWhen, so MinHostVersion rises from 1.6.0 to 1.7.0). The
                                 //        72-hour purge also covers up to 8 storage folders the user moved away from. A
                                 //        fresh install whose Documents is inside OneDrive records to Remembrance in
                                 //        the app's data folder, and the Status line says so; existing installs keep
                                 //        their folder. The shared CLI runner's fixes apply to summaries:
                                 //        --permission-mode default on every Claude Code call, Codex analytics off, an
                                 //        ignored -c key fails closed, a stopped call logs no-exit, Codex's real effort
                                 //        refusal and a model at capacity are read as such, Remove token retries a held
                                 //        file.
                                 // 2.6.1: a failed audio save logs its stop failure before completing the save task,
                                 //        so shutdown's flush cannot finish before that diagnostic is written.
                                 // 2.6.0: captures are named date and time first, to the minute, then the meeting
                                 //        ("2026-10-20 14-08 Design Review.summary.txt"), so a folder lists the
                                 //        meetings in the order they happened (the owner's request of 2026-10-20). Two in one
                                 //        minute take " (2)". The purge reads the new names in a day folder (with that
                                 //        day's date) and as capture folders, and still reads every old one. The Storage
                                 //        card's "Rename older recordings to the new names" moves the old names, a capture's
                                 //        files together, a move a held file refuses tried 5 times, the capture put back
                                 //        if one still fails, never overwriting; it waits out a recording or a stop in flight,
                                 //        and leaves the pre-2.0.0 files loose in the root as they are. MINOR.
                                 // 2.5.0: Join & record (the owner's request of 2026-10-16). Reminder's join card gains
                                 //        a third button; pressing it publishes a request on the shared context
                                 //        (shared/MeetingApps/RecordingHandshake.cs, no host change), and the idle watch
                                 //        tick starts a recording named for that meeting within 5 s. Remembrance says
                                 //        whether it can take one ("remembrance.recorder": accepts, recording) at Init,
                                 //        every start and stop and every Apply, "" at Shutdown, so the button shows only
                                 //        when it would work. New Meetings setting "Let Reminder's Join & record start a
                                 //        recording", on. A request older than 60 s, seen before, present at Init, or
                                 //        arriving with the setting off is not acted on; the log says which, naming no
                                 //        meeting. MINOR: something new the user can do.
                                 // 2.4.1: a normal stop writes "stopped: audio saved as ..." and the trim's line
                                 //        BEFORE it signals the save, not after. The exit's flush waits for that signal
                                 //        and no further, so the lines could die with the process; and the self-test
                                 //        that waited for the save and then read the log raced the worker and failed
                                 //        on CI on 2026-10-16. No other change.
                                 // 2.4.0: a recording is watched (lane feature/meeting-end, the owner's decisions of
                                 //        2026-10-15). Until now nothing looked at a recording once it started, so a
                                 //        forgotten one kept capturing the room, kept the machine awake, and stopped
                                 //        saving after about three hours without a word. Four questions by the clock, on
                                 //        the host 1.6.0 tray card, never the speech bubble: "Your meeting looks over.
                                 //        Keep recording?" when Teams or Zoom lets go of the microphone (read from the
                                 //        start and stop times Windows keeps of their microphone use) or nobody has
                                 //        talked for 5 minutes, 15 while a meeting app still holds the microphone, and
                                 //        never in a silent lobby; "The meeting was due to end at ..." once the calendar
                                 //        end passes; "... has started." when the next calendar meeting begins (a new
                                 //        recording for it, keep as one, or stop); and at "Longest recording" (1 to 8
                                 //        hours, 3 by default), which asks in every mode. A new Meetings card: "When the
                                 //        meeting ends" (Off, Remind only, or Warn, then stop, the default), "Longest
                                 //        recording", and "Offer to record meetings", off by default, which asks to
                                 //        record when Teams or Zoom takes the microphone during a calendar meeting with
                                 //        nothing recording. Unanswered, "looks over" stops and saves the recording,
                                 //        kept to the detected end plus 30 seconds; the cut audio is deleted. That is the
                                 //        only trim: a Stop now the user presses keeps everything. Every stop withdraws
                                 //        the question showing and an answer for an earlier recording is ignored. The
                                 //        tracks are converted to 16 kHz mono 16-bit AS THEY ARRIVE (TrackConverter): each
                                 //        was written in the device's format, about 1.3 GB an hour here, and NAudio's 4 GB
                                 //        WAV limit cut it off after about 3.1 hours inside a catch that swallowed it; the
                                 //        scratch writers are RF64 as a backstop, a track that stops saving is logged once
                                 //        and shown with a warning on the Status line, and a track over 2 % short of the
                                 //        wall clock is logged. The Status line also warns when the storage folder is
                                 //        inside OneDrive. MinHostVersion 1.6.0, for ITrayQuestions.
                                 // 2.3.6: what Codex itself adds to a summary, apart from the user's own
                                 //        ~/.codex/AGENTS.md, names no profile path, on Codex 0.160.1, and a Codex that
                                 //        refuses one of its settings says so in one sentence, AI
                                 //        Brain 1.5.6's change in the shared runner (lane feature/codex-config-refusal;
                                 //        AI Brain's entry says how). Every Codex summary and Validate sent a skills
                                 //        section whose skill-roots table named folders under the user's profile; -c
                                 //        skills.include_instructions=false now turns it off on every model call, a
                                 //        privacy control by the owner's decision (measured offline on Codex 0.160.1:
                                 //        no profile path left in what Codex adds to the request; the transcript goes
                                 //        as it is, and a Codex that renamed the key would send the section again,
                                 //        BACKLOG N-codex-config-refusal-04). A summary's failure and Validate name a
                                 //        refused setting as Codex wrote it, say that this Remembrance needs an update
                                 //        from the Modules pane and that another engine under Summary runs on works
                                 //        meanwhile (from a Codex older than 0.160.1: Update CLI), with the line or
                                 //        lines of Codex's words the refusal was read from in brackets, where both said
                                 //        "Codex failed" until now. No retry and no
                                 //        setting dropped. Remembrance sends no screenshot, so AI Brain's screenshot
                                 //        change does not reach it.
                                 // 2.3.5: each Codex feature switch is sent in the form its purpose needs, AI Brain
                                 //        1.5.5's change in the shared runner (lane feature/codex-feature-switches, an
                                 //        owner decision; AI Brain's entry says why): twelve switches stay --disable
                                 //        and fail closed, since Codex 0.160.1 refuses an unknown --disable name with
                                 //        exit 1: ten safety or privacy switches, view_image, the image-file tool,
                                 //        among them again, and image_generation and worktrees as before. The five that
                                 //        only cut tokens go as -c features.<name>=false, which Codex 0.160.1 ignores
                                 //        when it does not know the name (measured offline), so on that version's
                                 //        behaviour a rename costs tokens instead of failing every summary and
                                 //        Validate, though a later Codex could tighten this. The summary's request
                                 //        loses only the image-file tool, 174 tokens fewer offline on the seven
                                 //        code-mode models (the summary itself measured on gpt-6.1-sol) and 108 on
                                 //        gpt-5.5 (a summary of corpus m00 measured 12,473 input tokens in the app
                                 //        against 12,619, as predicted).
                                 // 2.3.4: a Codex summary is back to 2.3.2's command line, AI Brain 1.5.4's change in the
                                 //        shared runner (lane feature/codex-revert-levers, an owner decision; AI Brain's
                                 //        entry says why): none of 2.3.3's seven agent-scaffolding levers, four of them
                                 //        settings a later Codex could refuse and so fail every summary and Validate, at the
                                 //        cost of about 5,150 more input tokens a call. Web search is Codex's default (cached)
                                 //        again, as in 2.3.2.
                                 // 2.3.3: a Codex summary carries none of Codex's agent scaffolding, AI Brain 1.5.3's fix in
                                 //        the shared runner (lane feature/codex-levers; AI Brain's entry says how):
                                 //        sub-agents, the skills list, the ask-the-user tool, collaboration mode, the image
                                 //        and sleep tools and web search went with every summary and Validate until now,
                                 //        about 5,100 input tokens a call on the automatic pick, gpt-6.1-sol, the one model
                                 //        measured (10,529 to 5,375 on the coordinator's live Validate of 2026-10-12). The
                                 //        probes carry none of the seven levers.
                                 // 2.3.2: a Codex summary reads no project AGENTS.md, AI Brain 1.5.2's fix in the shared
                                 //        runner (lane feature/codex-project-docs; AI Brain's entry says how): wherever a
                                 //        .git sat above the module's folder, every AGENTS.md from there down went with
                                 //        every summary and Validate until now, the user's home one on a profile kept in
                                 //        Git. Codex's own ~/.codex/AGENTS.md still goes. A managed_config.toml outranks
                                 //        the flag on macOS and Linux only; on Windows Codex ignores that file and
                                 //        requirements.toml has no field for this key, so nothing an organisation deploys
                                 //        here outranks it (AI Brain's entry says how that was read).
                                 // 2.3.1: a Claude Code summary leaves the user's own setup out, AI Brain 1.5.1's fix in
                                 //        the shared runner (lane feature/cli-home-files; AI Brain's entry says how): no
                                 //        CLAUDE.md, CLAUDE.local.md or AGENTS.md from around the module's folder, the
                                 //        user's home ones included, which went with every summary until now; none of the
                                 //        user's hooks, which would be handed the transcript; no claude.ai connector
                                 //        fetch. An organisation's managed settings, instructions and hooks still apply.
                                 //        Goes through Claude Code says so in one added sentence.
                                 // 2.3.0: a model and an effort for each coding-agent CLI, AI Brain 1.5.0's (the owner,
                                 //        2026-10-09). The shared runner gives Claude Code --model with an alias and
                                 //        --effort on every call and Codex the chosen slug and effort, refuses any other
                                 //        value before anything starts, and reads the model that answered from the
                                 //        stream; AI Brain's entry says how. The module half: the Coding-agent CLI card
                                 //        gains "Claude Code model" and "Claude Code effort", live only on Claude Code,
                                 //        and "Codex model" and "Codex effort", live only on Codex, in AI Brain's words
                                 //        (Haiku, Sonnet, Opus or Claude Code's default; Low, Medium or High; Automatic or
                                 //        the models Codex's own catalog lists, by name, read from the runner's cache so a
                                 //        pane open starts no Codex). The summary has defaults of its own, one named
                                 //        constant each in SummaryRoute, and an existing install moves to them; a value
                                 //        this version does not offer is kept, shown, and refused by the runner rather
                                 //        than replaced. A recording's summary runs on the saved choice, read at the stop;
                                 //        Summarize a transcript and Validate on the choice on screen, and Validate names
                                 //        the model that answered. The summary file's header names the model that answered
                                 //        and the effort (it said "its default model"); the CLI row and the Status line's
                                 //        summary part name the model and effort chosen and the model that last answered.
                                 //        The review of the same day (AI Brain 1.5.0's entry has the runner's half): a
                                 //        saved model or effort is read through the runner's reader, AI Brain's too, so
                                 //        control and bidi characters are dropped and a value over 96 characters is
                                 //        refused rather than cut into an allowed word; the Status line says what the CLI
                                 //        row says of what last answered, Claude Code's fallback included, and what that
                                 //        call asked for when it was not the choice saved; a refusal of the module's own
                                 //        default, by Validate or a summary, says it is the default. The first on-screen
                                 //        walk (round 2, AI Brain 1.5.0's entry has the runner's half): the Claude Code
                                 //        labels are the plain names, Haiku, Sonnet and Opus, a value handed back under the
                                 //        first build's still mapping; what last answered is a summary's, never a
                                 //        Validate's; the card's Status row is the most recent Validate of either CLI and
                                 //        names it; and "signed in as" and "Goes through" are one row per CLI, the pair for
                                 //        the CLI on screen live, so the privacy row never names the saved CLI's vendor
                                 //        under a radio that shows the other. Round 3 (the review of round 2 and the second
                                 //        on-screen walk; AI Brain 1.5.0's entry has the runner's half): on a CLI the Status
                                 //        line's summary part has no parentheses round it, so a note's own pair is closed
                                 //        once (it ended "...effort))"); the automatic pick is said one way in every row; a
                                 //        signed-in row nothing has read says which CLI to choose before Validate, and one a
                                 //        Validate found not installed says so; an Apply that saves another model or effort
                                 //        for a CLI forgets that CLI's Validate tick; and the CLI row says "No CLI in use",
                                 //        without "yet".
                                 // 2.2.0: the summary can run on a cloud provider (the owner, 2026-10-07: "we forgot the
                                 //        'runs on' Local Model, cloud provider, claude cli, codex cli box"). "Summary runs
                                 //        on" offers AI Brain's four engines in its words, "Local model" for what said
                                 //        "Local Ollama" (the stored id is unchanged). A Cloud provider card, greyed unless
                                 //        it is chosen: openai, openrouter or custom (any OpenAI-compatible base URL, a
                                 //        server on this computer included), the base URL, an API key sealed with DPAPI in
                                 //        this module's folder, the model from the provider's own list, and Validate,
                                 //        Refresh cloud models and Remove key; a typed key that a Validate or a Refresh
                                 //        proves is saved there and then (the host's rebuild after them empties a secret's
                                 //        box). The transcript goes in ONE call, as on a CLI, through AI Brain's endpoint
                                 //        policy, linked (https only to another computer, no redirect followed); over the
                                 //        one-call limit the local model summarizes it, as before.
                                 // 2.1.3: Validate keeps a typed sign-in token that answers, AI Brain 1.3.3's fix (the
                                 //        host's rebuild after Validate empties the token box, so Apply had nothing to save).
                                 // 2.1.2: the shared CLI runner's token fixes, AI Brain 1.3.2's: Update CLI and the version
                                 //        check no longer carry the sign-in token (a refused one stopped the update),
                                 //        the token box refuses a web address and any character no token holds, a value
                                 //        an older version saved that is not a token is said as that and never used,
                                 //        and Validate's tick on a typed token says to press Apply to keep it.
                                 // 2.1.1: the CLI card finds Claude Code and Codex where 2.1.0 said "not installed" (a
                                 //        WinGet install, the PATH saved since the app started, the Claude Code inside
                                 //        VS Code's extension) and gains AI Brain 1.3.1's optional Claude sign-in token
                                 //        and Remove token; both live in shared/CodingAgentCli (AI Brain's entry says how).
                                 // 2.1.0: the summary can run through a coding-agent CLI (owner decision, 2026-10-06),
                                 //        which reverses the shipped "local-only, no cloud summary path, ever": the owner
                                 //        ruled that the choice belongs to the user. "Summary runs on" chooses "Local
                                 //        Ollama", "Claude Code CLI" or "Codex CLI"; an install that never chose stays on
                                 //        Ollama, and the choice is this module's own, so it works with AI Brain absent. On
                                 //        a CLI the transcript goes to Anthropic or OpenAI in ONE call, the single-shot
                                 //        prompt on stdin, the summary file's header says where it went, and
                                 //        remembrance.busy is not raised for it, since nothing runs on this machine's GPU;
                                 //        a transcript over 360 KB takes the local map-reduce, as before. Transcription
                                 //        stays local Whisper (neither CLI accepts audio). The pane follows the owner's
                                 //        approved mockup (R2) as far as the host renders it: the Status card first at full
                                 //        width, its summary part naming the engine ("summary: on (Claude Code CLI)");
                                 //        Sources, Hotkeys, Storage, Transcription; Summary (the switch and the radio);
                                 //        Local Ollama (the old "Summary (local AI)", its settings greyed on a CLI and its
                                 //        four buttons refusing in words); the Coding-agent CLI card (the CLI, its version
                                 //        and model, the account, the last Validate, what goes through it; Validate and
                                 //        Update CLI, through the runner AI Brain 1.3.0 uses, shared/CodingAgentCli); and
                                 //        "Try it on a file" (Transcribe a WAV file and Summarize a transcript, which
                                 //        follows the radio). Lane feature/cli-backend.
                                 //        Lane feature/layout-remembrance, same version: the rest of R2, on the host 1.4.0
                                 //        primitives, so MinHostVersion is 1.4.0. The storage folder, the whisper-cli path
                                 //        and the Whisper model file are path fields (the name in the box, its folder under
                                 //        it, the whole path on hover, the host's own Browse inside the field, filtered on
                                 //        .exe and .bin, as an edit Apply saves), so "Browse for a storage folder…",
                                 //        "Browse for whisper-cli…" and "Browse for a model…" are gone and every answer
                                 //        that named them names the field's "…" instead; a blank storage folder reads
                                 //        "Documents\Remembrance (the default)". The setup and one-off buttons moved into
                                 //        three collapsible cards after the settings: "Set up and check Whisper" (the model
                                 //        to download, Set up Whisper for me, Refresh local models, Validate, Open the
                                 //        download pages), "Set up and check Ollama" (the model to download, Get Ollama,
                                 //        Download that model, Refresh local models, Validate) and "Try it on a file".
                                 //        Each starts closed, except that the Whisper card opens while the saved pair is
                                 //        not on disk and the Ollama card while a local summary has no model. A CLI choice
                                 //        greys Local Ollama and its setup card WHOLE, buttons included, with the host's
                                 //        reason under the title, and the Coding-agent CLI card greys whole off a CLI; the
                                 //        buttons' own refusals stay behind the greying. A settings file needs nothing:
                                 //        every key stores exactly what it stored.
                                 //        Lane feature/remembrance-delete-logging, same version: the owner's rule of
                                 //        2026-10-07, that every deletion of the user's data writes one metadata-only log
                                 //        line and no failure is swallowed in silence. The purge logs one line when it
                                 //        removed or failed to remove anything ("purge: removed 3 recording audio file(s)
                                 //        and 2 snapshot(s) older than 72 h", "purge: could not delete 1 file(s)
                                 //        (IOException); it is tried again at the next purge") and none when nothing was
                                 //        due, and a purge that throws logs "purge failed: <type>" where its catch was
                                 //        empty. A scratch track the recorder cannot delete, after the mix or as a
                                 //        header-only file, is logged with its count and type, and so is an empty folder a
                                 //        failed start cannot remove; a scratch stays in the capture's folder, where the
                                 //        purge removes it after 72 hours. Counts and exception type names only, never a
                                 //        file or folder name, since those carry meeting titles.
                                 // 2.0.0: MAJOR, because a setting changes meaning (docs/VERSIONING.md, "dropping a
                                 //        setting or changing its meaning"): "Create a folder per capture" was a
                                 //        checkbox whose OFF state filed every capture flat in the storage root,
                                 //        and it is now a choice between a folder per capture and a folder by
                                 //        date. No new capture is written flat into the root any more.
                                 //        BUG-013: "Download that model" fetched the SAVED choice, not the one on
                                 //        screen, and said only "Downloading ... in the background". Every action
                                 //        that reads a setting the pane edits now reads what is on screen
                                 //        (InvokeWithPendingAsync, so MinHostVersion is 1.2.5); the download waits up
                                 //        to 15 s and answers ✓ selected, ✗ with the reason, or ⚠ with its progress;
                                 //        an Apply that did not touch a field keeps what the module wrote there in
                                 //        the background meanwhile (the pull's selection); and the pull's start and
                                 //        success are logged with the model and the address.
                                 //        Summary card: "Find local summary models" is "Refresh local models", AI
                                 //        Brain's name for the same job, and "Validate" replaces "Test the
                                 //        summarizer": Ollama answers at the address on screen, the model on screen
                                 //        is installed there (an untagged name matches its ":latest"), and it answers
                                 //        one short request, each failure named, the success timed; off the UI
                                 //        thread, one at a time.
                                 //        Transcription card: "Find an installed Whisper" is "Refresh local models"
                                 //        and keeps the pair on screen when both files exist (naming any other model
                                 //        it finds), detecting and adopting only when one is missing; "Validate",
                                 //        right after it, checks that whisper-cli and a real-sized model are there and
                                 //        runs them on a 2-second clip through the install check, off the UI thread,
                                 //        one at a time.
                                 //        Storage: "Folders for new captures" chooses "Create a folder per capture"
                                 //        or "Create a folder by date" (stored as folderLayout = capture / date; an
                                 //        install that never chose reads its old checkbox, OFF meaning by date, and
                                 //        that key is left as it was). By date files each capture in the folder for
                                 //        its local start day under the old flat names. A snapshot taken with nothing
                                 //        recording goes into that day's folder, or into "Snapshots" per capture,
                                 //        never the root. The purge walks both kinds of folder by their own strict
                                 //        names and shapes and removes one only when that same pass emptied it.
                                 //        remembrance.busy: published while a local model runs here (whisper-cli on
                                 //        the stop path, in "Transcribe a WAV file…" and the Transcription Validate;
                                 //        the summary on the stop path, in "Summarize a transcript…" and the Summary
                                 //        Validate), {"phase":...,"at":...} with "at" refreshed at every phase change
                                 //        and before every summary request, overlapping spans counted, cleared in a
                                 //        finally on every path and synchronously by Shutdown and the host's shutdown.
                                 // 1.0.17: stopping a recording at exit no longer waits out 10 s per source.
                                 //         NAudio delivered RecordingStopped through the WinForms
                                 //         SynchronizationContext it captured when the capture was built on
                                 //         the UI thread -- the very thread then blocked waiting for it with
                                 //         no message loop -- so every wait ran to its timeout, and an OS or
                                 //         Restart Manager exit killed the process before the scratch WAVs
                                 //         were finalised (BUG-009). Captures are built with no context
                                 //         current now. Also from the 2026-09-29 audit: the scratch WAVs are
                                 //         purge shapes, a save still in flight is waited for at exit, the
                                 //         loopback track is kept fed with silence so it stays aligned with
                                 //         the microphone, a partial map-reduce says which parts it covers,
                                 //         whisper's time limit follows the recording length, the download
                                 //         button opens the release LIST, the release lookup is bounded,
                                 //         snapshots encode off the UI thread, Init neither enumerates
                                 //         devices nor purges, and LaunchProcess is declared. The self-test
                                 //         resets the fake host's recorded links through ClearOpenedLinks
                                 //         (the ModuleKit fake hands out snapshots now, N-remembrance-01).
                                 //         A download the CALLER cancels (Shutdown mid-install) deletes its
                                 //         .part instead of leaving a stale partial model (N-remembrance-02).
                                 //         Lane fix/deadcode, same version: AudioDevice carries the name the
                                 //         dropdown stores and no unread id; the release-LIST parser is what the
                                 //         self-test's digest check reads; four garbled changelog lines and the
                                 //         purge summary are repaired (F167, F174, F185, F170).
                                 //         Lane burn/remembrance, same version (Phase 8): the purge descends only
                                 //         into capture-named folders and removes one it has emptied; the Ollama
                                 //         pull is bounded on silence, single-flight and cancelled at Shutdown; a
                                 //         Whisper install that fails its run check is marked and not adopted, and
                                 //         "Set up Whisper for me" follows the model dropdown; every normal stop's
                                 //         save is tracked and its outcome said, a timed-out flush is single-shot,
                                 //         a stop that captured nothing says so; two snapshots inside one second
                                 //         keep both files; the transcript header dates the capture's start; the
                                 //         whisper kill message tells the truth about an unreadable length; a
                                 //         failed settings write is answered honestly; a keep-alive or capture
                                 //         that dies mid-recording is logged (RA-150 to RA-168 except RA-162,
                                 //         R-036 to R-042, N-deadcode-01).
                                 // 1.0.16: the 72-hour purge may only delete the file SHAPES this module
                                 //         writes. Three of the four branches were looser than that: any
                                 //         snap*.png inside a capture folder, ANY .wav in the root, and
                                 //         Contains(" - snap") which also matched "holiday - snapshot.png".
                                 //         The .wav one is the widest: storageLocation is free text with a
                                 //         folder picker, so a user who pointed it at a folder holding their
                                 //         own audio lost all of it past the window, with File.Delete and no
                                 //         prompt. Three old fixtures asserted TRUE for names nothing
                                 //         produces, which is what made the loose branches look tested.
                                 // 1.0.15: the options pane no longer freezes ~3s on first open. The model
                                 //         probe was Task.Run + Wait(3s), which moved the HTTP call off the
                                 //         UI thread and then blocked it anyway; a REFUSED localhost
                                 //         connection burns the full deadline. Also: the stub transcript
                                 //         named a "Re-transcribe" button that never existed.
                                 // 1.0.14: snapshots taken with no recording in flight are finally covered by
                                 //         the 72-hour purge. They are written to the storage ROOT as
                                 //         "snap <stamp>.png" and the root filter wanted " - snap", so full
                                 //         screen captures accumulated forever against a promise the module
                                 //         header makes to the user.
                                 // 1.0.13: one WASAPI enumeration per options-pane open instead of four, and
                                 //         the device COUNT in the status line now comes from the same snapshot
                                 //         as the dropdowns, so the two can no longer disagree.
                                 // 1.0.12: the Remote Desktop warning no longer tells the user to restart.
                                 //         The device lists have refreshed on every pane open since
                                 //         RefreshDynamicOptions moved into Load; reopening is enough.
                                 // 1.0.11: closing the app while recording no longer loses the recording. Every
                                 //         part of Stop ran inside a Task.Run nothing waited for, so the process
                                 //         exited mid-AudioRecorder.Stop(): no mixed WAV, no transcript, and two
                                 //         scratch files left with unfinalised RIFF headers, which no purge shape
                                 //         recognised until 1.0.17 (F171). The save is synchronous on shutdown
                                 //         now; transcription is skipped and both the status line and the log
                                 //         say so.
                                 // 1.0.10: a transcription failure says WHICH failure; whisper's pipes drain
                                 //         concurrently so its timeout can fire; and the model-pull
                                 //         continuation no longer writes settings off the UI thread.
                                 // 1.0.9: the hourly purge may now only delete files THIS MODULE wrote.
                                 //        It used to enumerate AllDirectories under the user-chosen
                                 //        storage folder and File.Delete -- not the recycle bin -- every
                                 //        .wav, .mp3 and .png older than 72 hours, whoever wrote it. That
                                 //        folder is free text labelled "Where recordings are stored", so
                                 //        pointing it at Pictures destroyed the photo library on the next
                                 //        Init. Now: this module's own file shapes only, one level deep,
                                 //        and .mp3 is gone entirely because it never wrote one.
                                 // 1.0.8: a button that opens both downloads in the browser,
                                 //        which is the path endpoint protection trusts. The model
                                 //        link follows the dropdown, so what you download is what
                                 //        "Set up Whisper for me" would have fetched rather than
                                 //        one of eleven files in that repository.
                                 // 1.0.7: a blocked download says what to do instead.
                                 //        Diagnosed across two machines: the fetch is terminated
                                 //        by Microsoft Defender Network Protection, which scores
                                 //        the CALLING program and does not recognise an unsigned
                                 //        app asking to download an executable. The machine where
                                 //        it works reads EnableNetworkProtection 0; the one where
                                 //        it fails reads 1, and a signed PowerShell gets HTTP 200
                                 //        on the same URL there. Nothing in the module is wrong,
                                 //        so the fix is to stop being a dead end: recognise the
                                 //        local abort, report whether that policy is on, and
                                 //        point at the two Browse buttons that already work.
                                 // 1.0.6: failures now report the whole exception chain.
                                 //        .NET renders a TLS fault as "The SSL connection could
                                 //        not be established, see inner exception" -- a message
                                 //        that names the information you need and withholds it --
                                 //        and three catch blocks passed only ex.Message through
                                 //        to the pane, so the cause was unknowable from the UI.
                                 // 1.0.5: the summary dropdown fills ITSELF on first open, and
                                 //        preselects. It was only ever filled by the "Find local
                                 //        summary models" button, so until you guessed that a button
                                 //        was a prerequisite rather than a refresh, the control was an
                                 //        empty box. /api/tags answers in 5 ms and carries the
                                 //        capability data, so there was nothing to make anyone click
                                 //        for. Nothing found now reads as a label rather than a blank
                                 //        row, and that label can never be stored as a model tag.
                                 // 1.0.4: the summary model can be fetched from the pane. A curated
                                 //        list of four tags (all checked against the registry, sizes
                                 //        summed from the manifests), a pull over Ollama's /api/pull
                                 //        with progress, and a link to ollama.com for the case where
                                 //        the runtime itself is missing. A pull is a download, not
                                 //        inference: it costs disk, never VRAM.
                                 // 1.0.3: the three discovered dropdowns (both recording devices and the
                                 //        summary model) re-read their contents on every pane open. They
                                 //        were built once in Init, so a closed dropdown could only ever
                                 //        offer what existed at startup: "Find local summary models"
                                 //        saved a model the list could not show, so it rendered blank
                                 //        and the next Apply wrote the blank back over it. Also fills
                                 //        the Whisper paths in from an existing install, once, and names
                                 //        the button that does the download.
                                 // 1.0.1: republished so the bundled ModuleKit.dll no longer carries the
                                 //        maintainer's absolute build path (Contracts + ModuleKit moved to
                                 //        DebugType=embedded). NO functional change here; the bump exists
                                 //        because the catalog offers an update by VERSION, so without it the
                                 //        cleaned payload would only ever reach new installs.
                                 // 1.0.0: rebased with the host for the Desktop AI Companion rename. Not a
                                 //        rollback -- the previous line below is the higher number, and
                                 //        every module restarts its numbering here alongside the app.
                                 // 1.1.2: payload refresh only, no behaviour change -- the bundled ModuleKit
                                 //        gained RecordingHost.RaiseFullscreenChanged (host 1.9.9).
                                 // 1.1.1: each tray entry gets its own icon (recording / snapshot), per the
                                 //        project convention that no tray row is icon-less.
                                 // 1.1.0: one-click Whisper setup (detect, else fetch from upstream) so a
                                 //        tester no longer has to install a C++ binary and a 141 MB model by
                                 //        hand, plus an optional local-Ollama summary written beside the
                                 //        transcript. Both need Network; nothing else changed.
            // Publishing/reading shared context + the capture permission flags are host 1.9.0.
            // Raised to 1.2.5 on 2026-10-02 (BUG-013): every pane action that reads a setting the pane can edit
            // now sets PaneAction.InvokeWithPendingAsync, which host 1.2.5 introduced, so that it acts on what is
            // ON SCREEN rather than on the last Apply. Contracts is the host's single shared copy, so on an older
            // host the first setter of that property is a MissingMethodException inside Init, and the load gate
            // is what turns it into a refusal with a reason. The shipping host is 1.2.7, so the sequencing rule
            // in docs/VERSIONING.md is already met. The self-test pins the floor against the delegate. The storage
            // choice's SettingKind.Radio arrived in an earlier host, under this floor.
            // Raised to 1.4.0 on 2026-10-07 (lane feature/layout-remembrance): the pane is the owner's approved mockup R2,
            // built with members host 1.4.0 introduced: SettingField.CardEnabledWhen (Local Ollama, Set up and check
            // Ollama and the Coding-agent CLI card grey whole), SettingField.Collapsible and StartCollapsed (the three
            // setup and tool cards), SettingKind.FilePath and FolderPath with SettingField.FileExtensions and EmptyHint
            // (the storage folder and the two Whisper paths). The setters are the same MissingMethodException on an older
            // host as InvokeWithPendingAsync's, and an older host would render the path kinds as bare text boxes beside no
            // Browse button at all, now that the module's own are gone. The self-test pins this floor too.
            // Raised to 1.6.0 on 2026-10-15 (lane feature/meeting-end): the meeting-end questions go through ITrayQuestions,
            // and it, TrayQuestion, TrayChoice, TrayAnswer and TrayQuestionOutcome live in Contracts, the host's single
            // shared copy. Code that names them fails to load against an older Contracts.dll whether or not `host as
            // ITrayQuestions` would have come back null (TypeLoadException at JIT), so there is no soft fallback, and the
            // load gate is what turns an older host into a refusal with a reason. Not shipped before host 1.6.0 is
            // released (docs/VERSIONING.md's sequencing rule). The self-test pins this floor beside the other two.
            MinHostVersion = "1.8.0",
            // Network is for three kinds of call. "Set up Whisper for me" fetches whisper.cpp from its GitHub release
            // and the model from Hugging Face (WhisperInstaller). A local summary, and the model list and pull of "Set
            // up and check Ollama", go to the address in "Local Ollama address": loopback by default
            // (OllamaSummarizer.DefaultEndpoint), but a free-text field that takes any URL, so it is local only while
            // the user leaves it so (whether to hold it to loopback is BACKLOG N-audit-1106-037). And since 2.2.0 the
            // module itself sends the transcript's TEXT to a cloud provider when the user picks "Cloud provider" under
            // "Summary runs on": OpenAI, OpenRouter or any OpenAI-compatible base URL (CloudSummary), over https, or
            // plain http only to this computer (AiEndpointPolicy.TryNormalize), with that card's "Validate" and "Refresh
            // cloud models" calling the same host. This comment said "two user-initiated local/upstream calls" and a
            // LOOPBACK Ollama until the 2026-11-06 audit (N-audit-1106-280). There is deliberately no cloud
            // transcription path, because a recording can be privileged or consent-regulated audio. Since 2.1.0 the
            // SUMMARY can go through a coding-agent CLI, which sends the transcript's text to its maker, when the user
            // picks one under "Summary runs on" (off by default; the owner reversed "no cloud summary path, ever" on
            // 2026-10-06, docs/DESIGN-REGISTER.md feature/cli-backend). The CLI makes that call, so the flag that
            // discloses it is LaunchProcess below, already declared.
            // Speech was MISSING until 2026-09-17, found by an ABI audit. Announce() is how this
            // module reports everything it does -- "Recording started", "Transcript ready", "Summary
            // ready", "Snapshot saved" -- and it goes through IHost.SayAll from eight call sites. The
            // consent line is an affirmative claim about what a module does, and speech was absent
            // from it while being this module's only user-visible channel.
            // LaunchProcess: this module starts whisper-cli.exe for every transcription (Transcriber.RunWhisper), and
            // since 2.1.0 claude.exe or codex.exe for a summary the user routed through a coding-agent CLI
            // and runs the binary "Set up Whisper for me" downloaded as its verify probe
            // (WhisperInstaller.TryVerify). The flag shipped in host 1.2.5 naming this module as a holder in
            // its own comment, and no module declared it until 2026-09-29 (F226): the pane's "wants:" line
            // reads as an affirmative list of everything the module does, and it omitted the executable the
            // module spawns. A disclosure, not a gate, like every flag here; an older host drops a name it
            // does not know, so MinHostVersion stays.
            // MicrophoneUsage (host 1.6.0, 2.4.0): the meeting-end watch reads WHEN Teams and Zoom last started and stopped
            // using the microphone, from the record Windows keeps for its own microphone indicator, every two seconds while
            // recording (unless "When the meeting ends" is Off) and, with "Offer to record meetings" on, every five while a
            // calendar meeting is current. No audio: the record holds times. Declared because the consent line is an
            // affirmative list and Microphone alone says the module records it, not that it watches other applications.
            Permissions = ModulePermissions.Speech
                | ModulePermissions.Microphone | ModulePermissions.SystemAudio
                | ModulePermissions.ScreenContext | ModulePermissions.Hotkey | ModulePermissions.Storage
                | ModulePermissions.Network | ModulePermissions.LaunchProcess | ModulePermissions.MicrophoneUsage
                // ClaudeCodeSignIn (host 1.8.0, lane feature/host-abi-180, BACKLOG N-cli-token-02): the Claude Code sign-in
                // token is the one the host keeps for every module the user allows (IHostCredentials), AI Brain's too.
                // Enforced, unlike the rest: the host's store answers this module only while the user allows it, on its row
                // in the Modules pane or by saying yes to the update that adds the flag.
                | ModulePermissions.ClaudeCodeSignIn,
        };

        public void Init(IHost host)
        {
            _host = host;
            _storage = host.GetStorage(Id);
            // A host may legitimately decline to hand out a settings store -- the ABI's own convention is that
            // a refused service degrades (GetCompanionManager returns a refusing instance, RegisterHotkey a no-op
            // handle) rather than throwing into a module, and the app's --module-selftest host returns null
            // for both storage and settings. The options SCHEMA is built here, during Init, and it needs the
            // saved model name for its dropdown, so an unguarded null store took the whole module down with a
            // NullReferenceException at load time. Fall back to an in-memory store: every setting then reads
            // as its default and nothing persists, which is the correct degraded behaviour.
            _settings = host.GetSettings(Id) ?? new ModuleKit.MemoryModuleSettings();
            _ui = SynchronizationContext.Current;
            _uiThreadId = Environment.CurrentManagedThreadId;   // remembrance.busy publishes synchronously from here

            _pane = BuildOptionsPane();
            host.AddOptionsPane(_pane);
            host.AddTrayItems(new[] { BuildRecordTrayItem(), BuildSnapshotTrayItem() });
            RegisterHotkeys();

            // NO PURGE FROM INIT. The first purge runs a minute after start, on the timer's first tick, and
            // every later one an hour apart (OnPurgeTick). Init used to purge directly, and Init runs in every
            // headless self-test that loads this module -- the convention loader's own instance, the link
            // block in SelfTest, --module-host-selftest three times, both Fortunes flags -- with a settings
            // store that answers the DEFAULT storage root: the user's real Documents\Remembrance. So every
            // gate run fired a File.Delete pass over the user's own folder from a test process (F180). A
            // process with no message loop never reaches the first tick; the app, which has one, purges 60 s
            // after launch instead of during the StartUp constructor, which against a 72-hour retention is
            // no change at all.
            _purgeTimer = new System.Windows.Forms.Timer { Interval = FirstPurgeDelayMs };
            _purgeHandler = delegate { OnPurgeTick(); };
            _purgeTimer.Tick += _purgeHandler;
            _purgeTimer.Start();

            // The meeting-end watch (2.4.0): its timer, the host's questions and the microphone-use reader. Created here
            // and released in Shutdown like the purge timer; it reads nothing until a recording starts or the offer is on.
            InitWatch(host);

            _installCts = new CancellationTokenSource();
            // The coding-agent CLI runner over this module's own folder; with no storage it answers every call "no data
            // folder" rather than running anything from elsewhere. Its log lines carry outcome words, exit codes,
            // durations and model ids, never a prompt, a summary or an account (feature/cli-backend).
            string cliData = DataDirectory();
            // The Claude Code sign-in token's store (host 1.8.0, BACKLOG N-cli-token-02): the host's shared one when it answers
            // IHostCredentials, which every host this module loads on does (MinHostVersion), else the runner's own file, which
            // a test double that answers none gets. Constructing the runner reads nothing: the first use moves this module's
            // old token into the shared store, after the host has published the module.
            IHostCredentials sharedSignIn = host as IHostCredentials;
            _cli = CliForDiagnostics ?? new CodingAgentCli(
                string.IsNullOrWhiteSpace(cliData) ? null : System.IO.Path.Combine(cliData, "cli"), delegate(string line) { Log(line); },
                sharedSignIn, Id);
            // Another module changed the shared sign-in: AI Brain's wiring (OnSharedSignInChanged). Unsubscribed in Shutdown.
            if (sharedSignIn != null)
            {
                _sharedSignIn = sharedSignIn;
                _sharedSignInChanged = OnSharedSignInChanged;
                try { sharedSignIn.CredentialChanged += _sharedSignInChanged; } catch { _sharedSignInChanged = null; }
            }
            // A details read the CLI rows started behind the cache tells an open pane when it lands (lane
            // feature/cli-followups, BACKLOG N-remembrance-backlog-01), AI Brain's wiring: until then the saved CLI's row said
            // "checking… reopen this pane in a moment" while the pane stayed open. CodingAgentCli.DetailsRead says why the
            // reload this causes starts no read of its own.
            _cli.DetailsRead = delegate { NotifyInfoChanged(); };
            // The cloud provider's key beside it, in a folder of its own (2.2.0); with no storage nothing can be saved.
            _cloudKeys = new CloudKeyStore(string.IsNullOrWhiteSpace(cliData) ? null : System.IO.Path.Combine(cliData, "cloud"));

            _hostShutdownHandler = OnHostShutdown;
            try { host.HostShutdown += _hostShutdownHandler; } catch { }

            // Recordings left with audio and no transcript (a save as the app closed, a whisper-cli run cut short) are
            // counted now, in the background, and named on the Status line before the purge's first pass a minute from
            // now can reach any of them (N-audit-1106-038). A read: unlike the purge, nothing here deletes.
            BeginUntranscribedScan();
        }

        public void Shutdown()
        {
            // FIRST, synchronously, before _host is nulled at the end: an unloaded or updated module never leaves
            // remembrance.busy set, whatever span is still running (2.0.0).
            CloseBusy();
            try { if (_recording) StopRecording(shuttingDown: true); } catch { }
            FlushPendingSave();
            CancellationTokenSource install = _installCts;
            _installCts = null;
            if (install != null) { try { install.Cancel(); install.Dispose(); } catch { } }
            DisposeHotkeys();
            if (_purgeTimer != null)
            {
                try { _purgeTimer.Stop(); if (_purgeHandler != null) _purgeTimer.Tick -= _purgeHandler; _purgeTimer.Dispose(); }
                catch { }
                _purgeTimer = null;
                _purgeHandler = null;
            }
            // Every question this module has open is withdrawn, and the watch's timer goes with the purge's (2.4.0).
            ShutdownWatch();
            // Unsubscribe. Two things go wrong if this module stays wired to a host event past Shutdown, and
            // the first is the one that bites: the handler keeps being CALLED, on an instance whose Init state
            // is already gone. ReminderModule's Shutdown says the same thing about CompanionSpawned.
            // The second is that the host's event field lives in the DEFAULT load context, so the
            // subscription roots this instance and with it the module's collectible AssemblyLoadContext that
            // ModuleHost.ShutdownAll unloads immediately after this returns. Removing this root does not by
            // itself make that unload collect -- CompanionHost.TrayItems and .OptionsPanes hold delegates over
            // this instance and are never cleared -- but it is the only one the module can remove.
            // Guarded because the host may refuse the event as readily as it offered it (the += is in a try too).
            if (_host != null && _hostShutdownHandler != null)
            {
                try { _host.HostShutdown -= _hostShutdownHandler; } catch { }
            }
            _hostShutdownHandler = null;
            // The shared sign-in's event too, for the same two reasons. Unsubscribing is not Remove token: the token stays
            // for the other modules allowed it.
            IHostCredentials sharedSignIn = _sharedSignIn;
            if (sharedSignIn != null && _sharedSignInChanged != null)
            {
                try { sharedSignIn.CredentialChanged -= _sharedSignInChanged; } catch { }
            }
            _sharedSignInChanged = null;
            _sharedSignIn = null;
            _pane = null;
            _host = null;
        }

        // The shared Claude Code sign-in (host 1.8.0): the host's store and this module's handler on it.
        private IHostCredentials _sharedSignIn;
        private Action<HostCredentialId, long> _sharedSignInChanged;

        /// <summary>The host's CredentialChanged: the runner drops its Claude Code readings when the revision is new to it,
        /// and only then does the open pane read afresh (NotifyInfoChanged, which marshals). Inert once shut down.</summary>
        private void OnSharedSignInChanged(HostCredentialId credential, long revision)
        {
            if (credential != HostCredentialId.ClaudeCodeSignIn) return;
            CodingAgentCli cli = _cli;
            if (_host == null || cli == null) return;
            if (cli.NoteSharedSignInChanged(revision)) NotifyInfoChanged();
        }

        /// <summary>Whether Init's handler is on the host's CredentialChanged: the self-check's view.</summary>
        internal bool SubscribedToSharedSignInForDiagnostics { get { return _sharedSignInChanged != null; } }

        // The host raises this BEFORE it disposes the module host, so this is the last moment at which
        // a recording can still be saved. It asks for the synchronous path for that reason.
        private void OnHostShutdown()
        {
            CloseBusy();   // synchronous and never posted: there is no message loop left (see CloseBusy)
            CancelOffer();   // an idle offer is withdrawn; the stop below withdraws the recording's question (2.4.0)
            try { if (_recording) StopRecording(shuttingDown: true); } catch { }
            FlushPendingSave();
        }

        /// <summary>
        /// How long shutdown waits for the saves that NORMAL stops left running. Two minutes: the mix of a
        /// 45-minute two-source capture is tens of seconds, and past this the process is leaving anyway. Not
        /// readonly, so the self-test can shorten it and prove a timed-out wait is single-shot (RA-155).
        /// </summary>
        internal static TimeSpan SaveFlushBound = TimeSpan.FromMinutes(2);

        // EVERY save a normal stop handed to a pool task, not only the latest. This was one Task field
        // overwritten by each stop, so a stop-restart-stop inside the first mix window left the first save
        // untracked: an exit then waited for the second alone and the first mix died with the process,
        // leaving a truncated recording.wav beside its finalised scratch WAVs (R-038). Pruned of completed
        // tasks on every touch; read and written under its own lock, since stops and shutdown hooks meet here.
        private readonly List<Task> _pendingSaves = new List<Task>();
        // Set once a flush has waited out SaveFlushBound, so the OTHER shutdown hook does not wait a second
        // time (RA-155). Both hooks run on one exit -- HostShutdown first, then Shutdown -- and each used to
        // wait the full bound: four minutes in all, with "may be incomplete" logged before the second wait
        // went on to complete the very save the first had given up on.
        private bool _flushGaveUp;

        private void TrackPendingSave(Task save)
        {
            if (save == null) return;
            lock (_pendingSaves)
            {
                _pendingSaves.RemoveAll(t => t.IsCompleted);
                _pendingSaves.Add(save);
            }
        }

        /// <summary>
        /// Wait for the saves normal stops handed to pool tasks, whichever are still running.
        ///
        /// The 1.0.11 fix made the save synchronous only while a recording was still IN FLIGHT at shutdown.
        /// Once the user had pressed stop, the same save -- stop the captures, then read, downmix and resample
        /// both scratch WAVs into recording.wav -- ran on an untracked pool task that nothing at shutdown knew
        /// about, and both shutdown hooks gate on _recording, which the stop had already cleared. Stop a
        /// 45-minute meeting, hear "Saving and transcribing", close the app from the tray a few seconds later:
        /// the process exited mid-mix, recording.wav was truncated with an unfinalised header, no transcript,
        /// and the two scratch WAVs sat beside it, finalised but surfaced by nothing (F176). So the stop path
        /// keeps its task in _pendingSaves, and this waits on them, bounded, saying so in the log either way.
        /// Transcription is deliberately NOT waited for: whisper on a long recording takes minutes, and the
        /// audio is the irreplaceable part; it is saved and can be transcribed later.
        ///
        /// THE LINE SAYS WHAT HAPPENED. The save task carries its outcome (true saved, false nothing captured,
        /// the exception when the stop failed), so a faulted save is logged as failed rather than as finished,
        /// which is what the old catch-all `finished = true` produced (R-038).
        /// </summary>
        private void FlushPendingSave()
        {
            Task[] pending;
            bool gaveUpBefore;
            lock (_pendingSaves)
            {
                _pendingSaves.RemoveAll(t => t.IsCompleted);
                pending = _pendingSaves.ToArray();
                gaveUpBefore = _flushGaveUp;
            }
            if (pending.Length == 0) return;
            if (gaveUpBefore)
            {
                Log("a save is still running and was already waited for once this exit; not waiting again");
                return;
            }
            var stopwatch = Stopwatch.StartNew();
            Log((pending.Length == 1
                    ? "a recording is"
                    : pending.Length.ToString(CultureInfo.InvariantCulture) + " recordings are")
                + " still being saved; waiting up to " +
                ((int)SaveFlushBound.TotalSeconds).ToString(CultureInfo.InvariantCulture) + " s before the app closes");
            bool finished;
            string failure = null;
            try { finished = Task.WaitAll(pending, SaveFlushBound); }
            catch (AggregateException ex)
            {
                // Every save completed and at least one faulted. Its own catch logged the detail; this line
                // must not read "finished" over it.
                finished = true;
                failure = ex.InnerExceptions.Count > 0 ? ex.InnerExceptions[0].Message : ex.Message;
            }
            string elapsed = stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture);
            if (!finished)
            {
                lock (_pendingSaves) { _flushGaveUp = true; }
                Log("gave up waiting for the save after " + elapsed +
                    " ms: recording.wav may be incomplete; the finalised scratch WAVs are beside it. Not waited for again this exit");
            }
            else if (failure != null)
            {
                Log("the save failed after " + elapsed + " ms: " + failure);
            }
            else
            {
                Log((pending.Length == 1 ? "the save finished after " : "the saves finished after ") + elapsed + " ms");
            }
        }

        /// <summary>The two mid-capture failures the recorder reports at Stop (RA-150), to the log; the
        /// recording itself is kept either way, so the log is the only place they can be seen. Then the scratch
        /// tracks the stop could not delete (lane feature/remembrance-delete-logging).</summary>
        private void LogCaptureTroubles(AudioRecorder recorder)
        {
            if (recorder.KeepAliveEndedEarly != null)
                Log("the silent keep-alive stream beside the system output stopped before the recording did (" +
                    recorder.KeepAliveEndedEarly + "); from that point the system track may run short of the " +
                    "microphone, the way every version before 1.0.17 recorded");
            foreach (string captureFailure in recorder.CaptureFailures)
                Log(captureFailure + "; its scratch track holds what arrived before that");
            // 2.4.0: a track that stopped saving and was not yet logged by the watch's tick, and a track that came out
            // more than 2 % short of the wall clock (packets lost somewhere; what follows the loss is early in the mix).
            NoteTrackFailures(recorder);
            foreach (string shortTrack in recorder.ShortTracks)
                Log(shortTrack + "; audio after the gap sits early against the other track");
            LogScratchCleanup("stop", recorder);
        }

        /// <summary>The unattended trim's one line (2.4.0): what was kept and what went, by length only. Nothing when the
        /// stop kept everything, which is every stop but the one nobody answered.</summary>
        private void LogTrim(AudioRecorder recorder)
        {
            if (recorder == null || recorder.LastTrimmed <= TimeSpan.Zero) return;
            Log("kept the first " + AudioRecorder.Duration(recorder.LastKept) + "; trimmed " +
                AudioRecorder.Duration(recorder.LastTrimmed) + " after the meeting ended (no answer)");
        }

        /// <summary>The recorder's scratch deletes that failed, as ONE line, or nothing when none did. Called where a
        /// stop ends (LogCaptureTroubles, and the stop paths' catches, since a mix that throws can follow a header-only
        /// delete that failed) and where a failed start cleans up.</summary>
        private void LogScratchCleanup(string when, AudioRecorder recorder)
        {
            string scratchLine = ScratchCleanupLine(when, recorder == null ? null : recorder.ScratchCleanup);
            if (scratchLine != null) Log(scratchLine);
        }

        /// <summary>
        /// "stop: could not delete 1 scratch track(s) (IOException); it stays in the capture's folder until the 72-hour
        /// purge removes it", or null when every scratch delete worked. METADATA ONLY (DeletionReport): a count and the
        /// exception types, never the path, whose folder carries the meeting's title. It says where the file stays and
        /// what removes it because a scratch holds the raw microphone or system audio: AudioRecorder writes it beside
        /// recording.wav under the storage root, never in %TEMP%, and its names are purge shapes (F171). A delete that
        /// works writes nothing; see AudioRecorder.ScratchCleanup.
        /// </summary>
        internal static string ScratchCleanupLine(string when, DeletionReport cleanup)
        {
            if (cleanup == null || cleanup.FilesFailed == 0) return null;
            return when + ": could not delete " + cleanup.FilesFailed.ToString(CultureInfo.InvariantCulture) +
                   " scratch track(s) (" + cleanup.FailureTypes + "); " + (cleanup.FilesFailed == 1 ? "it stays" : "each stays") +
                   " in the capture's folder until the " + RetentionHours() + "-hour purge removes it";
        }

        /// <summary>The purge's window in whole hours, from the value the purge runs on.</summary>
        private static string RetentionHours()
        {
            return ((int)CaptureStore.Retention.TotalHours).ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>The host log, tolerating a host that has already gone: the transcription continuation of
        /// a normal stop can outlive Shutdown, and the log is where it reports.</summary>
        private void Log(string message)
        {
            IHost host = _host;
            if (host == null) return;
            try { host.Log(Id, message); } catch { }
        }

        // --- hotkeys ---------------------------------------------------------------------------------

        private void RegisterHotkeys()
        {
            DisposeHotkeys();
            Add(_settings.Get("recordHotkey", DefaultRecordHotkey), ToggleRecording);
            Add(_settings.Get("snapshotHotkey", DefaultSnapshotHotkey), TakeSnapshot);
        }

        private void Add(string combo, Action onPressed)
        {
            if (string.IsNullOrWhiteSpace(combo)) return;
            // _host is nulled at Shutdown, and a hotkey re-registration is reachable from the options pane's
            // Save, so this cannot assume a host is still there.
            IHost host = _host;
            if (host == null) return;
            try { IDisposable h = host.RegisterHotkey(combo.Trim(), onPressed); if (h != null) _hotkeys.Add(h); }
            catch { }
        }

        private void DisposeHotkeys()
        {
            foreach (IDisposable h in _hotkeys) { try { h.Dispose(); } catch { } }
            _hotkeys.Clear();
        }

        // --- record / stop / snapshot ----------------------------------------------------------------

        private void ToggleRecording()
        {
            if (_recording) StopRecording();
            else StartRecording();
        }

        private void StartRecording() { StartRecording(null); }

        /// <summary>Start a recording named for <paramref name="preset"/>, or for the meeting current now when null. A
        /// preset comes from the meeting-end watch (2.4.0): the meeting a split's new recording is for (R4), or the one an
        /// accepted offer named (R5), so the name is the one the question showed even if Reminder has moved on since.</summary>
        private void StartRecording(MeetingContext preset)
        {
            if (_recording) return;
            CaptureStore store = null;
            try
            {
                MeetingContext mc = preset ?? MeetingContext.Parse(_host.ReadContext(MeetingContext.Key));
                _currentMeetingName = mc.Name;
                _currentAttendees = mc.Attendees;

                store = new CaptureStore(StorageRootForCapture(), CurrentFolderLayout());
                _current = store.NewCapture(mc.Name, DateTimeOffset.Now);
                _currentBase = _current.BaseName;
                LastCaptureForSelfTest = _current;

                _recorder = new AudioRecorder();
                _recorder.Start(_current.Audio,
                    _settings.GetBool("sysEnabled", true), _settings.Get("sysDevice", ""),
                    _settings.GetBool("micEnabled", true), _settings.Get("micDevice", ""));
                if (_recorder.KeepAliveFailure != null)
                    Log("the system output is recorded without a silent keep-alive stream (" + _recorder.KeepAliveFailure +
                        "); a gap before the meeting's audio starts will shift the system track early");
                _recording = true;
                _lastStatus = "Recording: " + _currentBase;
                Announce("Recording started: " + _currentBase);
                // The meeting-end watch over this recording (2.4.0), anchored on the meeting it started in. In its own
                // try: a fault there must not reach the catch below, which would mark a running recorder as not started.
                try { BeginWatch(mc); }
                catch (Exception watchFault) { Log("meeting watch: could not start (" + watchFault.GetType().Name + ")"); }
                // Live captions beside the recording when the switch is on (lane bl/f), in its own try for the watch's reason.
                try { BeginCaptions(_current, mc.Name); }
                catch (Exception captionFault) { Log("captions: could not start (" + captionFault.GetType().Name + ")"); }
            }
            catch (Exception ex)
            {
                _recording = false;
                _lastStatus = "Could not start: " + ex.Message;
                try { _host.Log(Id, "start failed: " + ex.Message); } catch { }
                Announce("Could not start recording. " + ex.Message);
                // The header-only scratch AudioRecorder.Start could not delete on its way out, if any.
                LogScratchCleanup("start", _recorder);
                try { if (_recorder != null) { _recorder.Dispose(); _recorder = null; } } catch { }
                // NewCapture made the capture folder before any device was opened; with nothing recorded into
                // it there is nothing to keep, and one empty folder per failed attempt is what a Remote
                // Desktop session with no microphone used to leave behind (F171). Only when it IS empty --
                // AudioRecorder has already deleted its own header-only scratch by now -- and only a folder this
                // start CREATED: a day folder that already held other captures, or a user's own empty folder of
                // that name, is not this start's to remove (2.0.0). No layout writes into the root any more.
                // A removal that FAILS is logged by type, never swallowed (feature/remembrance-delete-logging).
                Exception folderFailure;
                if (store != null && _current != null && _current.CreatedDirectory
                    && !CaptureStore.TryRemoveEmptyCaptureFolder(_current.Directory, out folderFailure) && folderFailure != null)
                    Log("start: could not remove the empty folder this start made (" + folderFailure.GetType().Name + "); it holds nothing");
                _current = null;
            }
        }

        /// <summary>The paths of the most recent capture, for the self-test's stop-path checks.</summary>
        internal CapturePaths LastCaptureForSelfTest { get; private set; }

        // ---- where a recording's summary goes, read again before it leaves (N-audit-1106-389) ----

        internal const string SummaryTurnedOff = "the summary was turned off after the recording stopped";
        internal const string SummaryMoved = "where the summary runs changed after the recording stopped";
        internal const string SummaryUnreadable = "the summary settings could not be read again";
        internal const string FollowUpTurnedOff = "it was turned off after the recording stopped";
        internal const string FollowUpMoved = "the follow-up's CLI changed after the recording stopped";
        internal const string FollowUpUnreadable = "the follow-up settings could not be read again";

        /// <summary>Why a follow-up read as <paramref name="atStop"/> must not go now that its settings read as
        /// <paramref name="now"/> (null: could not be read), or null when it may (R4). A narrower scope is not a reason to
        /// hold: the caller sends the narrower one.</summary>
        private static string FollowUpHeldBack(FollowUpCall atStop, FollowUpCall now)
        {
            if (now == null) return FollowUpUnreadable;
            if (!now.On) return FollowUpTurnedOff;
            return now.Agent == atStop.Agent ? null : FollowUpMoved;
        }

        /// <summary>Where a summary goes, as one comparable string: "off", the CLI, the cloud provider and its endpoint, or the
        /// local Ollama's endpoint. Two reads that differ here send the transcript to different places. Pure.</summary>
        /// <param name="fitsOneCall">Whether this transcript fits one call: when it does not, a CLI or cloud route falls back
        /// to the local map-reduce, so the local address is where it goes (R3).</param>
        /// <remarks>Each endpoint is compared as <see cref="CloudProviders.EndpointIdentity"/> (Codex review of lane bl/d round
        /// 2, point 2): scheme, host and effective port, and the base path with its case, since another port is another
        /// service and a server may route paths that differ only in case to different back ends.</remarks>
        private static string SummaryVendorOf(bool on, CodingAgentKind cli, CloudCall cloud, string endpoint, bool fitsOneCall)
        {
            if (!on) return "off";
            if (fitsOneCall && cloud != null) return "cloud " + (cloud.Provider ?? "") + " at " + CloudProviders.EndpointIdentity(cloud.Url);
            if (fitsOneCall && cli != CodingAgentKind.None) return "cli " + cli;
            return "local at " + CloudProviders.EndpointIdentity(OllamaSummarizer.NormalizeEndpoint(endpoint));
        }

        /// <summary>--module-selftest: <see cref="SummaryVendorOf"/> for a cloud route at <paramref name="cloudUrl"/> (or none) and
        /// the local address <paramref name="endpoint"/>.</summary>
        internal static string SummaryVendorForSelfTest(string cloudUrl, string endpoint, bool fitsOneCall)
        {
            return SummaryVendorOf(true, CodingAgentKind.None, cloudUrl == null ? null : new CloudCall { Provider = "custom", Url = cloudUrl },
                endpoint, fitsOneCall);
        }

        /// <summary>Why a summary read as <paramref name="atStop"/> must not go now that the settings read as
        /// <paramref name="now"/> (null: could not be read), or null when it may. Pure.</summary>
        internal static string SummaryHeldBack(string atStop, string now)
        {
            if (now == null) return SummaryUnreadable;
            if (now == "off") return SummaryTurnedOff;
            return string.Equals(atStop, now, StringComparison.Ordinal) ? null : SummaryMoved;
        }

        /// <summary>The summary's destination as the SAVED settings say now, read on the UI thread (the settings are one
        /// unsynchronised dictionary the pane's Apply writes there; see PersistOnUi); null when they cannot be read.</summary>
        private string CurrentSummaryVendor(bool fitsOneCall)
        {
            return ReadOnUi(delegate
            {
                string route = _settings.Get(SummaryRoute.SettingKey, SummaryRoute.LocalId);
                return SummaryVendorOf(_settings.GetBool("summaryOn", false), SummaryRoute.AgentOf(route),
                    SummaryRoute.IsCloud(route) ? CloudCallFrom(_settings) : null,
                    _settings.Get("ollamaEndpoint", OllamaSummarizer.DefaultEndpoint), fitsOneCall);
            }, null);
        }

        /// <summary><paramref name="read"/> on the UI thread, waited for, or <paramref name="failed"/> when it throws or the
        /// UI cannot be reached. Reads only; writes go through PersistOnUi.</summary>
        private T ReadOnUi<T>(Func<T> read, T failed)
        {
            try
            {
                SynchronizationContext ui = _ui;
                if (ui == null || SynchronizationContext.Current == ui) return read();
                T value = failed;
                ui.Send(delegate { try { value = read(); } catch { value = failed; } }, null);
                return value;
            }
            catch { return failed; }
        }

        private void StopRecording() { StopRecording(false, null, null); }

        private void StopRecording(bool shuttingDown) { StopRecording(shuttingDown, null, null); }

        /// <summary>
        /// Stop, save, and (unless the app is closing) transcribe.
        ///
        /// THE SAVE IS SYNCHRONOUS ON SHUTDOWN, and that is the whole point of the flag. Everything here
        /// used to run inside a Task.Run that nothing waited for, so closing the app mid-recording lost
        /// the recording outright: OnHostShutdown returned in microseconds, StartUp disposed the module
        /// host, Alc.Unload() ran, and the process exited while the background task was still inside
        /// AudioRecorder.Stop(). No mixed WAV, no transcript, and the two scratch files left with
        /// unfinalised RIFF headers -- because the WaveFileWriter.Dispose() that patches the data-chunk
        /// length runs only in the RecordingStopped handler and in DisposeSource. Those scratch files matched
        /// no purge shape until 1.0.17 (F171), so they sat on disk with broken headers for ever; either way a
        /// 45-minute meeting became nothing usable.
        ///
        /// What is NOT waited for on shutdown is transcription: Whisper on a long recording takes
        /// minutes, and the audio is the irreplaceable part. It is saved and can be transcribed later;
        /// the status line and the log both say so rather than implying a transcript exists.
        ///
        /// THE COST IS THE MIX, AND IT IS LOGGED. Stopping the captures is milliseconds now -- it was the
        /// full 10 s bound per source on this path, deterministically, until 2026-09-29, because NAudio
        /// posted RecordingStopped to the UI thread that was doing the waiting (BUG-009; the account is on
        /// AudioRecorder.OpenCapture). MixToWhisperWav then reads both scratch WAVs, downmixes to mono,
        /// resamples to 16 kHz and writes the result -- for a 45-minute capture that is hundreds of millions
        /// of samples, tens of seconds on the UI thread. That is the deliberate trade: the alternative
        /// shipped for months and simply lost the meeting. Both figures go to the log, so the trade can be
        /// seen rather than assumed. It costs nothing on any shutdown where nothing is recording.
        ///
        /// NOTHING IS ANNOUNCED ON THE SHUTDOWN PATH. Application.Run has returned, so there is no loop to
        /// speak through; the Post only ever succeeded because WinForms never disposes its marshalling
        /// control, and it sat BEFORE the save as the one call here whose failure would have skipped the
        /// save (F175). The log line is the record on that path.
        ///
        /// The normal path hands the save to a pool task and keeps that task in _pendingSave, so that an
        /// exit inside the mix window waits for it (FlushPendingSave, F176).
        ///
        /// EVERY STOP ENDS THE WATCH (2.4.0): the question showing about this recording is withdrawn whichever way it
        /// stops -- a hotkey, the tray, a question's answer, the app closing -- and an answer still on its way is ignored
        /// (the generation moves on). <paramref name="keepUntil"/> is the meeting-end watch's trim, set ONLY when nobody
        /// answered "Your meeting looks over" in "Warn, then stop": the recording keeps up to the detected end plus 30
        /// seconds and the rest is never written. <paramref name="reason"/> is the watch's, for the log; null for a stop
        /// the user made directly.
        /// </summary>
        private void StopRecording(bool shuttingDown, TimeSpan? keepUntil, string reason)
        {
            if (!_recording || _recorder == null) return;
            AudioRecorder recorder = _recorder;
            CapturePaths paths = _current;
            string meetingName = _currentMeetingName;
            IReadOnlyList<string> attendees = _currentAttendees;
            string whisperExe = _settings.Get("whisperExe", "");
            string model = _settings.Get("whisperModel", "");
            bool summaryOn = _settings.GetBool("summaryOn", false);
            string summaryEndpoint = _settings.Get("ollamaEndpoint", OllamaSummarizer.DefaultEndpoint);
            string summaryModel = _settings.Get("summaryModel", "");
            CodingAgentKind summaryCli = SummaryRoute.AgentOf(_settings.Get(SummaryRoute.SettingKey, SummaryRoute.LocalId));
            // The model and effort that CLI summarizes on (2.3.0), read now with it.
            string summaryCliModel = SummaryRoute.ModelFor(_settings, summaryCli);
            string summaryCliEffort = SummaryRoute.EffortFor(_settings, summaryCli);
            // ...and whether its Claude Code call leaves the user's own settings files out (2.7.0), read now with them.
            bool summaryCliSettingsOut = SummaryRoute.LeavesOutOwnClaudeSettings(_settings);
            // A cloud provider (2.2.0): its settings read now, at the stop, like everything else this capture uses.
            CloudCall summaryCloud = SummaryRoute.IsCloud(_settings.Get(SummaryRoute.SettingKey, SummaryRoute.LocalId))
                ? CloudCallFrom(_settings) : null;
            // The summary's prompt (2.8.0): the built-in one or the user's file, chosen now like everything else this capture
            // uses, the file itself read only when the summary is sent; and the follow-up after the summary.
            bool summaryUsesFile = SummaryPrompt.UsesFile(_settings);
            string summaryPromptFile = SummaryPrompt.FileOf(_settings);
            FollowUpCall followUp = FollowUpCallFrom(_settings);

            _recording = false;   // flips the tray indicator immediately
            _recorder = null;
            _current = null;
            try { EndWatch(); } catch { }
            CaptionSession captions = FreezeCaptions();   // no caption read starts or lands after this (lane bl/f)
            int delaySeconds = CaptionDelaySeconds(), staleSeconds = CaptionStaleSeconds();
            CaptionTranscript CaptionPlan()
            {
                if (captions == null) return null;
                var plan = CaptionTranscript.From(captions.Log, keepUntil.HasValue && keepUntil.Value < captions.StoppedAt
                    ? keepUntil.Value : captions.StoppedAt, TimeSpan.FromSeconds(delaySeconds), TimeSpan.FromSeconds(staleSeconds));
                if (plan != null) Log("captions transcript: using a " + delaySeconds + " s caption delay and " + staleSeconds + " s stale interval");
                return plan;
            }
            if (reason != null) Log("stopping: " + reason);

            if (shuttingDown)
            {
                _lastStatus = "Saving (app closing): " + paths.BaseName;
                // The captions first: a few milliseconds of text, while the mix below can take tens of seconds that an exit
                // may not grant (lane bl/f).
                FinishCaptions(captions, keepUntil);
                var stopwatch = Stopwatch.StartNew();
                try
                {
                    CaptionTranscript exitPlan = CaptionPlan();
                    bool savedTranscript = false;
                    if (exitPlan != null)
                        Transcriber.TranscribeCaptions(exitPlan, null, paths.Transcript, whisperExe, model,
                            meetingName, attendees, paths.StartedAt, true, out savedTranscript);
                    string wav = recorder.Stop(keepUntil);
                    recorder.Dispose();
                    LogCaptureTroubles(recorder);
                    if (exitPlan != null)
                    {
                        _lastStatus = (savedTranscript ? "Caption transcript saved (app closed): " : "Caption transcript save failed (app closed): ") + paths.BaseName;
                        Log(savedTranscript ? "captions: transcript saved on shutdown" : "captions: could not save the transcript on shutdown");
                        return;
                    }
                    if (wav == null)
                    {
                        _lastStatus = "Nothing was captured (app closed): " + paths.BaseName;
                        Log("stopped on shutdown: nothing was captured for " + paths.BaseName +
                            " (both scratch tracks were empty), no recording.wav written; transcription skipped");
                        return;
                    }
                    // THE STUB GOES DOWN BESIDE IT (N-audit-1106-038). This branch saved the audio and said so only on a
                    // Status line that dies with the app, so the capture folder held a recording.wav and nothing else:
                    // no word that it was never transcribed or how to do it, until the 72-hour purge took the only copy.
                    // The stub is the one every failed transcription leaves, with no whisper run (the exit cannot wait
                    // hours for one), so the folder itself says what the audio is waiting for.
                    Transcriber.WriteStub(paths.Transcript, meetingName, attendees, paths.StartedAt, Transcriber.AppClosedReason);
                    _lastStatus = "Saved, not transcribed (app closed): " + paths.BaseName;
                    Log("stopped on shutdown: audio saved as " + paths.BaseName + " in " +
                        stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms (capture stop " +
                        ((long)recorder.LastCaptureStopTime.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) +
                        " ms, mix " + ((long)recorder.LastMixTime.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) +
                        " ms), transcription skipped");
                }
                catch (Exception ex)
                {
                    _lastStatus = "Stop failed: " + ex.Message;
                    Log("stop on shutdown failed: " + ex.Message);
                    LogScratchCleanup("stop", recorder);
                }
                return;
            }

            _lastStatus = "Saving: " + paths.BaseName;
            Announce("Recording stopped. Saving and transcribing…");

            // Completed the moment the audio is on disk as recording.wav (or the stop has failed), BEFORE
            // whisper starts: that is the part shutdown waits for. It CARRIES THE OUTCOME -- true for a saved
            // recording, false for a stop that captured nothing, the exception for a stop that failed -- so the
            // flush at exit can say which it saw (R-038); the old source was set true in a finally, and a
            // faulted stop then read as "the save finished".
            var saved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            TrackPendingSave(saved.Task);
            // remembrance.busy (2.0.0): up NOW, synchronously on this UI thread, when whisper will run on this
            // capture, moved to summarizing for the summary, and cleared by the finally below on every way out.
            BusySpan busy = WhisperConfigured(whisperExe, model) ? Busy(BusyTranscribing) : null;
            // The whole stop, save to summary, is in flight from here until the finally below (2.6.0): the rename of older
            // recordings waits it out, because this task holds the capture's paths and writes to them.
            Interlocked.Increment(ref _stopsInFlight);
            Task.Run(async () =>
            {
                try
                {
                    FinishCaptions(captions, keepUntil);   // before the audio save the exit flush waits for (lane bl/f)
                    CaptionTranscript captionPlan = CaptionPlan();
                    // Preserve the speaker lines even if the recording mix fails or the app exits during it.
                    string captionBaseline = captionPlan == null ? null : Transcriber.SaveCaptionBaseline(
                        captionPlan, paths.Transcript, meetingName, attendees, paths.StartedAt);
                    string wav;
                    var stopwatch = Stopwatch.StartNew();
                    try
                    {
                        wav = recorder.Stop(keepUntil);
                        recorder.Dispose();
                    }
                    catch (Exception)
                    {
                        LogScratchCleanup("stop", recorder);
                        throw;
                    }
                    // The lines that describe the save are written BEFORE the save is signalled (2.4.1). The exit's
                    // flush waits for this signal and no further, so a line logged after it could die with the
                    // process -- the trim's among them, the only record of how much audio was cut. And a self-test
                    // that waited for the save and then read the log raced the worker: it failed on CI on 2026-10-16
                    // ("the log says why it stopped and what the trim kept and cut").
                    try
                    {
                        LogCaptureTroubles(recorder);
                        if (wav == null)
                        {
                            // Both scratch tracks were header-only: a stop inside the first buffer period, or a
                            // system source that delivered nothing beside a microphone the driver muted. Nothing to
                            // mix and nothing to transcribe, and until 2026-09-30 this branch could not be reached:
                            // a 46-byte header-only scratch passed the mix's size filter, the mix wrote an empty
                            // recording.wav, and the log said "audio saved as" over it (R-038).
                            _lastStatus = (captionPlan == null ? "Nothing was captured: " : "No audio captured, preparing caption transcript: ") + paths.BaseName;
                            Log((captionPlan == null ? "stopped: nothing was captured for " : "stopped: captions captured without audio for ") + paths.BaseName +
                                " (both scratch tracks were empty; capture stop " +
                                ((long)recorder.LastCaptureStopTime.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) +
                                " ms), no recording.wav written");
                        }
                        else
                        {
                            Log("stopped: audio saved as " + paths.BaseName + " (capture stop " +
                                ((long)recorder.LastCaptureStopTime.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) +
                                " ms, mix " + ((long)recorder.LastMixTime.TotalMilliseconds).ToString(CultureInfo.InvariantCulture) + " ms)");
                            LogTrim(recorder);
                        }
                    }
                    finally
                    {
                        saved.TrySetResult(wav != null);
                    }
                    if (wav == null && captionPlan == null)
                    {
                        Announce("Recording stopped, but nothing was captured.");
                        return;
                    }

                    string audio = wav;
                    stopwatch.Restart();
                    bool did;
                    string transcript = captionPlan == null
                        ? TranscribeWav(audio, paths.Transcript, whisperExe, model, meetingName, attendees, paths.StartedAt, out did)
                        : Transcriber.TranscribeCaptions(captionPlan, audio, paths.Transcript, whisperExe, model,
                            meetingName, attendees, paths.StartedAt, false, out did, captionBaseline);
                    if (did && captionPlan == null)
                    {
                        // Audio length beside wall time, so the factor in Transcriber.WhisperTimeoutFor can be
                        // read off real runs rather than guessed.
                        Log("transcribed " + paths.BaseName + ": " +
                            ((long)Transcriber.TryReadDuration(audio).TotalSeconds).ToString(CultureInfo.InvariantCulture) +
                            " s of audio in " + ((long)stopwatch.Elapsed.TotalSeconds).ToString(CultureInfo.InvariantCulture) + " s");
                    }
                    // A FAILED RUN IS NOT A MISSING SETUP (N-bd-w6-remembrance-1-01). Every run that did not transcribe said
                    // "Saved (Whisper not set up)" and "Set up Whisper to transcribe it.", so a whisper-cli that ran out of
                    // time, a job Windows refused, a bad model or a transcript that could not be written sent a user whose
                    // Whisper IS set up off to set it up again, and the stub's reason was on no screen. Setup is named only
                    // when the two paths name no files, the test the busy flag above made and the one RunWhisper refuses
                    // on; any other failure gives the stub's own reason, as "Transcribe a WAV file..." does.
                    string notTranscribed = did ? null : Transcriber.PendingReason(transcript);
                    if (did)
                    {
                        _lastStatus = "Transcribed: " + paths.BaseName;
                        Announce("Transcript ready.");
                    }
                    else if (captionPlan == null && !WhisperConfigured(whisperExe, model))
                    {
                        _lastStatus = "Saved (Whisper not set up): " + paths.BaseName;
                        Announce("Recording saved. Set up Whisper to transcribe it.");
                    }
                    else
                    {
                        _lastStatus = "Saved, but transcription failed" +
                                      (string.IsNullOrEmpty(notTranscribed) ? "" : " (" + notTranscribed + ")") + ": " + paths.BaseName;
                        Announce("Recording saved, but transcription failed.");
                    }
                    NotifyInfoChanged();   // the Status line says it is transcribed while the summary runs (N-cli-model-effort-07)

                    // Only send a saved transcript containing caption or recording text. A setup stub has no meeting content.
                    //
                    // On a coding-agent CLI (2.1.0, the user's opt-in) the transcript goes out in ONE call when it fits, and
                    // remembrance.busy is cleared before it: the flag exists so AI Brain does not evict Remembrance's LOCAL
                    // model, and none runs on this path, so keeping AI Brain stood down for the call would protect nothing
                    // (feature/cli-backend, the register). A transcript over the one-call limit takes the local map-reduce
                    // below, flag and all, and with no local model it is said rather than dropped.
                    // RE-READ JUST BEFORE THE TRANSCRIPT LEAVES (N-audit-1106-389, owner decision (b)). The route above was
                    // read when Stop was pressed, and transcription can take hours; a user who turned the summary off, or
                    // chose another engine, in that window still had this recording's transcript sent where the stop said.
                    // It goes now only if the summary is still on and to the same place; otherwise no summary is written and
                    // the Status line says why. A call already under way is not cancelled (option (c), not chosen).
                    // Compared as the destination THIS transcript would go to (Codex review of lane bl/d, R3): over the one-call
                    // limit a CLI or cloud route falls back to the local map-reduce at the Ollama address, so that address is
                    // the destination there, and a change to it alone must hold the summary too.
                    bool fitsOneCall = SummaryRoute.FitsOneCall(SummaryRoute.Utf8Bytes(transcript));
                    string heldBack = did && summaryOn
                        ? SummaryHeldBack(SummaryVendorOf(true, summaryCli, summaryCloud, summaryEndpoint, fitsOneCall), CurrentSummaryVendor(fitsOneCall))
                        : null;
                    if (heldBack != null)
                    {
                        summaryOn = false;
                        Log("summary not sent: " + heldBack);
                    }
                    bool viaCli = did && summaryOn && summaryCli != CodingAgentKind.None && fitsOneCall;
                    // On a cloud provider (2.2.0) the same ONE call when it fits. remembrance.busy is cleared for a remote
                    // provider, as for a CLI, and kept (moved to summarizing) for one on THIS computer, which runs a local
                    // model that AI Brain must not evict.
                    bool viaCloud = did && summaryOn && summaryCloud != null && fitsOneCall;
                    bool summaryWritten = false;
                    // The prompt file read NOW, as this summary is about to go (2.8.0), so an edit to it reaches this summary
                    // with no Apply; unusable, the built-in prompt goes instead and the Status line says why (promptNote).
                    SummaryPrompt.Resolved summaryPrompt = did && summaryOn
                        ? ResolveSummaryPrompt(summaryUsesFile, summaryPromptFile) : new SummaryPrompt.Resolved();
                    string summaryInstructions = summaryPrompt.Text;
                    string promptNote = SummaryPrompt.StatusNote(summaryPrompt);
                    if (viaCloud)
                    {
                        if (RunsOnThisComputer(summaryCloud))
                        {
                            if (busy == null) busy = Busy(BusySummarizing);
                            else busy.Enter(BusySummarizing);
                        }
                        else if (busy != null) busy.Dispose();
                        string cloudFailure = await WriteCloudSummaryAsync(summaryCloud,
                            string.IsNullOrWhiteSpace(meetingName) ? paths.BaseName : meetingName, transcript, paths.Summary,
                            summaryInstructions)
                            .ConfigureAwait(false);
                        _lastStatus = (cloudFailure == null ? "Transcript + summary: " : "Transcript (summary failed: " + cloudFailure + "): ") +
                                      paths.BaseName;
                        if (cloudFailure == null) Announce("Summary ready.");
                        summaryWritten = cloudFailure == null;
                    }
                    else if (viaCli)
                    {
                        if (busy != null) busy.Dispose();
                        string cliFailure = await WriteCliSummaryAsync(summaryCli, summaryCliModel, summaryCliEffort, summaryCliSettingsOut,
                            string.IsNullOrWhiteSpace(meetingName) ? paths.BaseName : meetingName, transcript, paths.Summary,
                            summaryInstructions)
                            .ConfigureAwait(false);
                        _lastStatus = (cliFailure == null ? "Transcript + summary: " : "Transcript (summary failed: " + cliFailure + "): ") +
                                      paths.BaseName;
                        if (cliFailure == null) Announce("Summary ready.");
                        summaryWritten = cliFailure == null;
                    }
                    else if (did && summaryOn && !string.IsNullOrWhiteSpace(summaryModel))
                    {
                        if (busy == null) busy = Busy(BusySummarizing);
                        else busy.Enter(BusySummarizing);
                        bool wrote = await WriteSummaryAsync(summaryEndpoint, summaryModel,
                            string.IsNullOrWhiteSpace(meetingName) ? paths.BaseName : meetingName,
                            transcript, paths.Summary, busy, summaryInstructions).ConfigureAwait(false);
                        _lastStatus = (wrote ? "Transcript + summary: " : "Transcript (summary failed): ") + paths.BaseName;
                        if (wrote) Announce("Summary ready.");
                        summaryWritten = wrote;
                    }
                    else if (did && summaryOn && (summaryCli != CodingAgentKind.None || summaryCloud != null))
                    {
                        _lastStatus = "Transcript (too long for one " +
                                      (summaryCloud != null ? SummaryRoute.CloudDisplay : CodingAgents.ChoiceLabel(summaryCli)) +
                                      " call, and no local summary model is set): " + paths.BaseName;
                        Log("summary skipped: the transcript is over the one-call limit and no local summary model is set");
                    }
                    if (heldBack != null) _lastStatus = "Transcript (summary not sent: " + heldBack + "): " + paths.BaseName;
                    if (summaryWritten) _lastStatus += promptNote;
                    // The follow-up's switch is re-read too, as the summary's is above (N-audit-1106-389): it sends the summary,
                    // and with it perhaps the transcript, to a CLI.
                    // Its scope and destination too, not only its switch (Codex review of lane bl/d, R4): a narrower scope set
                    // since the stop is honoured (the transcript left out), and another CLI holds the follow-up with the reason.
                    string followUpHeld = null;
                    if (summaryWritten && followUp.On)
                    {
                        FollowUpCall nowFollowUp = ReadOnUi<FollowUpCall>(delegate { return FollowUpCallFrom(_settings); }, null);
                        followUpHeld = FollowUpHeldBack(followUp, nowFollowUp);
                        if (followUpHeld == null && !nowFollowUp.ReadsTranscript) followUp.ReadsTranscript = false;
                    }
                    if (followUpHeld != null)
                    {
                        Log("follow-up not sent: " + followUpHeld);
                        _lastStatus = "Transcript + summary (follow-up not sent: " + followUpHeld + "): " + paths.BaseName + promptNote;
                    }
                    // The follow-up (2.8.0): after a summary that was WRITTEN, whichever engine wrote it, when the step is on.
                    // remembrance.busy goes first: a follow-up runs on a CLI, and nothing of it runs on this machine's GPU.
                    else if (summaryWritten && followUp.On)
                    {
                        if (busy != null) { busy.Dispose(); busy = null; }
                        string followUpFailure = await WriteFollowUpAsync(followUp,
                            string.IsNullOrWhiteSpace(meetingName) ? paths.BaseName : meetingName, paths.Summary).ConfigureAwait(false);
                        _lastStatus = (followUpFailure == null
                                          ? "Transcript + summary + follow-up: "
                                          : "Transcript + summary (" + FollowUp.Failed(followUpFailure) + "): ") + paths.BaseName + promptNote;
                        if (followUpFailure == null) Announce("Follow-up ready.");
                    }
                }
                catch (Exception ex)
                {
                    _lastStatus = "Stop failed: " + ex.Message;
                    Log("stop/transcribe failed: " + ex.Message);
                    // Shutdown waits for this signal only. Publish a failed save after its own
                    // failure has reached the log, just as the successful save is logged first.
                    // A later transcription failure cannot change an already completed save.
                    saved.TrySetException(ex);
                }
                finally
                {
                    if (busy != null) busy.Dispose();
                    Interlocked.Decrement(ref _stopsInFlight);
                    // The summary's outcome and what answered it, in the Status line and the CLI row (N-cli-model-effort-07).
                    NotifyInfoChanged();
                }
            });
        }

        private void TakeSnapshot()
        {
            try
            {
                string dir, prefix;
                DateTimeOffset taken = SnapshotClock();
                if (_current != null) { dir = _current.Directory; prefix = _current.SnapshotPrefix; }
                else
                {
                    // NOTHING RECORDING: not the storage root any more (2.0.0, the owner's decision), but that day's
                    // folder by date or the "Snapshots" folder per capture, named as before. Both are purge shapes.
                    var store = new CaptureStore(StorageRootForCapture(), CurrentFolderLayout());
                    dir = store.SnapshotDirectory(taken);
                    System.IO.Directory.CreateDirectory(dir);
                    prefix = "snap";
                }
                string stamp = taken.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture);
                // A second press inside the same wall-clock second lands BESIDE the first, never over it: the
                // stamp is to the second, the encode takes ~0.3 s, and two consecutive slides half a second
                // apart used to leave one file and two "Snapshot saved." announcements (RA-156). The suffix
                // is a purge shape of its own; see CaptureStore.UniqueSnapshotPath.
                string png = CaptureStore.UniqueSnapshotPath(System.IO.Path.Combine(dir, prefix + " " + stamp + ".png"));
                // OFF THE UI THREAD, ONE AT A TIME. The path is decided here, on the caller's thread, because
                // it reads _current and _settings; the capture and the PNG encode of the whole virtual screen
                // -- a 32bpp bitmap of every monitor, 0.27 s measured at 2560x1440 and scaling with the pixel
                // count -- ran here too, on the UI thread the hotkey and the tray deliver on, so every pet
                // froze and the tray queued for the duration (F177, F181). Neither GDI's BitBlt nor the GDI+
                // PNG encoder needs a message loop, and Announce already marshals the result back. Same
                // shape as AiBrainModule.BeginVramProbe: an Interlocked single-flight gate, Task.Run, the
                // gate released in a finally. A second press while one is encoding is told so rather than
                // queued behind it; the next press starts a fresh one.
                if (Interlocked.CompareExchange(ref _snapshotInFlight, 1, 0) != 0)
                {
                    Announce("Still saving the last snapshot.");
                    return;
                }
                Task.Run(delegate
                {
                    bool ok = false;
                    try { ok = SnapshotCapture(png); }
                    catch (Exception) { ok = false; }
                    finally { Interlocked.Exchange(ref _snapshotInFlight, 0); }
                    Announce(ok ? "Snapshot saved." : "Snapshot failed.");
                });
            }
            catch (Exception ex)
            {
                try { _host.Log(Id, "snapshot failed: " + ex.Message); } catch { }
                // A snapshot refused before its capture starts (no usable storage folder, one that cannot be created) is
                // said, in the words a refused recording start uses: it was only logged, so the user who pressed the
                // hotkey heard and saw nothing (N-audit-1106-281). The Status line carries it only while nothing records:
                // during a recording that line says what is being recorded, and the announcement is enough.
                if (!_recording)
                {
                    _lastStatus = "Snapshot failed: " + ex.Message;
                    NotifyInfoChanged();
                }
                Announce("Snapshot failed. " + ex.Message);
            }
        }

        /// <summary>The capture behind TakeSnapshot. A seam: the self-test swaps it for a probe that records
        /// the thread it ran on and holds the capture open, to prove the hotkey path returns first.</summary>
        internal static Func<string, bool> SnapshotCapture = ScreenSnapshot.Capture;

        /// <summary>The clock the snapshot name is stamped from. A seam: the self-test pins it to one instant,
        /// so two presses provably fall inside the same second (RA-156).</summary>
        internal static Func<DateTimeOffset> SnapshotClock = () => DateTimeOffset.Now;

        /// <summary>Transcriber.Transcribe's shape, for the seam below.</summary>
        internal delegate string TranscribeFile(string wavPath, string transcriptPath, string whisperExe, string modelPath,
            string meetingName, IReadOnlyList<string> attendees, DateTimeOffset? recordedAt, out bool didTranscribe);

        /// <summary>The transcription behind a delegate: the stop path and "Transcribe a WAV file…" both run whisper-cli
        /// through it, so the self-test can hold one open and watch remembrance.busy without spawning a child. Defaults
        /// to the real Transcriber.</summary>
        internal static TranscribeFile TranscribeWav = Transcriber.Transcribe;

        /// <summary>The Ollama pull behind a delegate, so the self-test can hold one open and watch the
        /// single-flight gate and the token it was handed (RA-159, RA-160). Defaults to the real pull.</summary>
        internal static Func<string, string, Action<string>, CancellationToken, Task<OllamaSummarizer.PullResult>>
            PullModel = OllamaSummarizer.PullModelAsync;

        /// <summary>The /api/tags read behind a delegate, so the suite's pane blocks reach no loopback port at
        /// all rather than one that happens to refuse (RA-164). Defaults to the real read.</summary>
        internal static Func<string, CancellationToken, Task<IReadOnlyList<string>>>
            ListModels = OllamaSummarizer.ListModelsAsync;

        /// <summary>The "is anything answering" probe behind a delegate, so the self-test can press "Download that
        /// model" through the pane's own delegate and still open no socket (BUG-013). Defaults to the real probe.</summary>
        internal static Func<string, CancellationToken, Task<bool>> IsReachable = OllamaSummarizer.IsReachableAsync;

        /// <summary>The summary request behind a delegate: the stop path's summary, "Summarize a transcript…" and the
        /// Ollama Validate all reach Ollama through it, so the self-test can hold one open and answer it with
        /// no server. Defaults to the real map-reduce. Since 2.8.0 it takes the user's summary instructions after the
        /// transcript, null or blank for the built-in ones (the Validate's test sends none).</summary>
        internal static Func<string, string, string, string, string, Action<string>, CancellationToken, Task<OllamaSummarizer.SummaryResult>>
            Summarize = OllamaSummarizer.SummarizeAsync;

        /// <summary>The two-line meeting the Ollama Validate asks a summary of: the old "Test the summarizer"
        /// button's, so a model that answered that answers this.</summary>
        private const string ValidationTranscript =
            "Alice: we agreed to ship on Friday. Bob: I will write the release notes.";

        /// <summary>The roots the Whisper "Refresh local models" detects under, behind a delegate so the
        /// self-test hands it a scratch root and never walks this machine's own Whisper install. Defaults to the real
        /// roots (the module's own install, then DevToolbox).</summary>
        internal static Func<string, IReadOnlyList<string>> WhisperProbeRoots = WhisperInstaller.ProbeRoots;

        /// <summary>The Whisper Validate's clip: two seconds at 16 kHz, the length its answer names.</summary>
        internal const int WhisperCheckClipSamples = 2 * 16000;

        /// <summary>
        /// whisper-cli run on a generated clip of the given length (samples at 16 kHz), through
        /// WhisperInstaller.TryVerify, which already proves a pair runs and judges by exit code 0 alone (silence may
        /// legitimately transcribe to nothing), in a scratch folder of its own that it deletes, under its five-minute
        /// cap. Null when the run passed, otherwise what it said. A seam because a self-test never spawns a child (the
        /// pipe-drain invariant's comment in tests/runtime-hardening-selftest.ps1 says why). Defaults to the real check.
        /// </summary>
        internal static Func<string, string, int, string> CheckWhisperRun = delegate(string exe, string model, int clipSamples)
        {
            string detail;
            return WhisperInstaller.TryVerify(exe, model, out detail, clipSamples) ? null : detail;
        };

        /// <summary>
        /// How long "Download that model" waits for the pull's outcome before it answers that the download carries
        /// on in the background (BUG-013). A PaneAction reports once, when it returns, and the pane never redraws the
        /// Status line on its own, so an outcome that arrives after the answer is invisible until the pane is
        /// reopened: the one the owner saw was a pull of an already-installed model that "succeeded" in seconds and
        /// changed nothing on screen. Fifteen seconds covers that case and every refusal (a bad tag, a registry
        /// error), and is short enough that a real multi-gigabyte download is not holding the button. Not
        /// readonly, so the self-test can shorten it.
        /// </summary>
        internal static TimeSpan PullAnswerBound = TimeSpan.FromSeconds(15);

        // Marshal a host call to the UI thread (transcription completes on a background task). The Post
        // itself is inside the try: Control.BeginInvoke throws on a disposed marshalling control, and the
        // one call here that sat outside a try was on the shutdown path, directly before the save (F175).
        private void Announce(string text)
        {
            IHost host = _host;
            if (host == null) return;
            try
            {
                if (_ui != null) _ui.Post(delegate { try { host.SayAll(text); } catch { } }, null);
                else host.SayAll(text);
            }
            catch { }
        }

        /// <summary>Settings writes from a background task go through here, for the same reason host calls
        /// go through <see cref="Announce"/>. _settings is ONE shared instance cached at Init, and
        /// CompanionHost.ModuleSettings's Get and Set touch its Dictionary with no lock (its Load and Save hold one), and
        /// Save serialises that Dictionary -- which the pane's Apply does on the UI thread. An unmarshalled Set from a continuation races that
        /// Serialize, throws "Collection was modified" inside Save, which swallows it and returns false, and
        /// the user is told their edits did not save.</summary>
        private void PersistOnUi(Action write)
        {
            if (write == null) return;
            try
            {
                if (_ui != null) _ui.Post(delegate { try { write(); } catch { } }, null);
                else write();
            }
            catch { }
        }

        // ---- remembrance.busy: this module is running a local model ---------------------------------------

        /// <summary>
        /// The shared-context key this module publishes while it runs a local model, so a module that would load one
        /// of its own (AI Brain, the aibrain-standdown lane) can stand down rather than contend for the GPU. The
        /// contract, identical in that lane's brief (addendum 1):
        ///   while busy: {"phase":"transcribing"|"summarizing"|"validating","at":"&lt;UTC, ISO-8601 round-trip&gt;"}
        ///   cleared by publishing "" (ReadContext's "nothing published" answer).
        /// "at" is when the flag was last republished, not when the work began: it is republished at every phase
        /// change and before every Ollama summary request, so a live value is never older than one whisper run (at
        /// most six hours, Transcriber.MaximumWhisperTimeout) or one summary request, and a reader treats one older
        /// than eight hours as stale. Busy covers whisper-cli on the stop path, in "Transcribe a WAV file…" and in
        /// the Transcription Validate, and the Ollama summary on the stop path, in "Summarize a transcript…" and in
        /// the Summary Validate. Not recording, and not a pull: a download loads nothing.
        /// </summary>
        internal const string BusyContextKey = "remembrance.busy";
        internal const string BusyTranscribing = "transcribing";
        internal const string BusySummarizing = "summarizing";
        internal const string BusyValidating = "validating";

        private readonly object _busySync = new object();
        // Every span still open, oldest first; the newest names the phase. A list, not a bool: overlapping spans (a
        // Validate pressed while a recording transcribes) keep the flag up until the last one ends.
        private readonly List<BusySpan> _busySpans = new List<BusySpan>();
        // When the flag was last asked to republish: the "at" it carries, set at the transition itself, so a
        // publish posted to the UI thread says when the change happened rather than when the post ran.
        private DateTime _busyAt;
        // What was last handed to the host, so a clear goes out only over something that was set.
        private string _busyPublished = "";
        // Set by Shutdown and by the host's shutdown, which clear the flag themselves: nothing publishes after it.
        private bool _busyClosed;
        // The thread Init ran on, the UI thread. A transition there publishes synchronously, so ContextChanged is
        // raised on the thread the contract documents (CompanionHost raises it on the publisher's own thread).
        private int _uiThreadId;

        /// <summary>One span of local-model work. Dispose ends it, once; Enter moves it to another phase and Refresh
        /// republishes it with a fresh "at". A using block, or a finally, gives the clear on every path the contract
        /// asks for: success, failure and cancellation alike.</summary>
        private sealed class BusySpan : IDisposable
        {
            private readonly RemembranceModule _owner;
            private int _ended;
            internal string Phase;
            internal BusySpan(RemembranceModule owner, string phase) { _owner = owner; Phase = phase; }
            internal void Enter(string phase) { _owner.ChangeBusy(this, phase); }
            internal void Refresh() { _owner.ChangeBusy(this, null); }
            public void Dispose() { if (Interlocked.Exchange(ref _ended, 1) == 0) _owner.EndBusy(this); }
        }

        private BusySpan Busy(string phase)
        {
            var span = new BusySpan(this, phase);
            lock (_busySync)
            {
                _busySpans.Add(span);
                _busyAt = DateTime.UtcNow;
            }
            PublishBusy();
            return span;
        }

        private void ChangeBusy(BusySpan span, string phase)
        {
            lock (_busySync)
            {
                if (phase != null) span.Phase = phase;
                _busyAt = DateTime.UtcNow;
            }
            PublishBusy();
        }

        private void EndBusy(BusySpan span)
        {
            lock (_busySync)
            {
                _busySpans.Remove(span);
                _busyAt = DateTime.UtcNow;
            }
            PublishBusy();
        }

        /// <summary>
        /// Publish the flag as it stands. On the UI thread (the stop, a pane action's press) synchronously; anywhere
        /// else posted the Announce/PersistOnUi way, and the posted delegate reads the state when it RUNS, so a late
        /// post can never put back a phase that has already ended. Once the flag is closed nothing is published:
        /// PublishBusyNow checks, and the shutdown path itself never posts (CloseBusy).
        /// </summary>
        private void PublishBusy()
        {
            SynchronizationContext ui = _ui;
            if (ui == null || Environment.CurrentManagedThreadId == _uiThreadId) { PublishBusyNow(); return; }
            try { ui.Post(delegate { PublishBusyNow(); }, null); } catch { }
        }

        private void PublishBusyNow()
        {
            IHost host = _host;
            if (host == null) return;
            lock (_busySync)
            {
                if (_busyClosed) return;
                string value = _busySpans.Count == 0 ? "" : BusyValue(_busySpans[_busySpans.Count - 1].Phase, _busyAt);
                if (string.Equals(value, _busyPublished, StringComparison.Ordinal)) return;
                _busyPublished = value;
                try { host.PublishContext(Id, BusyContextKey, value); } catch { }
            }
        }

        /// <summary>The flag's value: {"phase":"...","at":"..."} with "at" in UTC, ISO-8601 round-trip ("o"), which ends
        /// in "Z" and so carries nothing JSON would escape.</summary>
        internal static string BusyValue(string phase, DateTime at)
        {
            return "{\"phase\":\"" + phase + "\",\"at\":\"" +
                   at.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) + "\"}";
        }

        /// <summary>Shutdown and the host's shutdown: clear the flag NOW, on this thread and never by a post (the F175
        /// check counts every post made while the host shuts down), before _host goes, and close it so nothing
        /// publishes after, whatever span is still open.</summary>
        private void CloseBusy()
        {
            IHost host = _host;
            lock (_busySync)
            {
                if (_busyClosed) return;
                _busyClosed = true;
                if (host == null || _busyPublished.Length == 0) return;
                _busyPublished = "";
                try { host.PublishContext(Id, BusyContextKey, ""); } catch { }
            }
        }

        /// <summary>Will whisper-cli run for these two paths? The same test StatusLine shows as "configured"; a
        /// transcription that only writes the setup stub runs no model and raises no flag.</summary>
        private static bool WhisperConfigured(string exe, string model)
        {
            return !string.IsNullOrWhiteSpace(exe) && System.IO.File.Exists(exe)
                && !string.IsNullOrWhiteSpace(model) && System.IO.File.Exists(model);
        }

        /// <summary>
        /// The one Save() this module's actions call, and the one place a false from it becomes words.
        ///
        /// Save() reports a failed write -- a locked or read-only settings.json, a full disk, the Apply race
        /// PersistOnUi describes -- by returning false, never by throwing: the host's store swallows the I/O
        /// exception, and so does every other IModuleSettings in the repo. Seven Save() calls in six user-
        /// triggered actions discarded that bool and answered with a tick, so a user who had waited out a
        /// multi-hundred-megabyte Whisper download read "✓ Whisper is ready" over paths that were gone at the next
        /// launch, and only the pane's own Apply reported a failed write (RA-157; the same class F110 fixed in
        /// BlinkingLed). The values are still SET on the shared handle, so the action works for this session --
        /// which is what the sentence says, rather than claiming the value was lost or that it was saved.
        /// </summary>
        private bool TrySaveSettings(string what, out string notPersisted)
        {
            notPersisted = null;
            bool ok;
            try { ok = _settings.Save(); }
            catch { ok = false; }   // a third-party host that throws; every shipped store returns false
            if (ok) return true;
            Log(what + " could not be written to the settings file; it applies to this session only");
            notPersisted = "⚠ " + what + " applies to this session only: the settings file could not be written." +
                           " Check that it is not read-only or locked, then press again.";
            return false;
        }

        /// <summary>The purge timer's tick: the first one a minute after Init, every later one an hour apart.
        /// Setting Interval on a running WinForms timer restarts it, so the switch happens on the first tick
        /// and costs nothing after.</summary>
        private void OnPurgeTick()
        {
            System.Windows.Forms.Timer timer = _purgeTimer;
            if (timer != null && timer.Interval != PurgeIntervalMs) timer.Interval = PurgeIntervalMs;
            RunPurge();
        }

        /// <summary>
        /// One purge pass on a pool thread, and ONE log line about it when anything happened (lane
        /// feature/remembrance-delete-logging, the owner's rule of 2026-10-07: every deletion of the user's data writes
        /// one metadata-only line, and a failure is never silently swallowed). This was
        /// <c>Task.Run(() => { try { new CaptureStore(root, layout).Purge(); } catch { } })</c>: the purge counted what
        /// it deleted and told nobody, and a purge that threw left no trace. On 2026-10-07 whether a test instance
        /// pointed at a real Documents\Remembrance had deleted anything could be told only by looking in the folder.
        ///
        /// A pass with nothing due writes NOTHING: it runs a minute after start and then hourly, and a line every hour
        /// saying nothing happened is noise that buries the line that matters. Returns the pass, for the self-test.
        /// </summary>
        private Task RunPurge()
        {
            Interlocked.Increment(ref _purgesStarted);
            string root = StorageRoot();
            // A storage location that is not a full path names no folder to purge, as none does (N-followups-02): the
            // store would refuse it, and the pass would end at that throw every hour before the earlier roots below.
            if (root != null && !CaptureStore.IsFullFolder(root)) root = null;
            string layout = CurrentFolderLayout();   // the purge walks every folder shape whatever the layout is now
            // The folders the storage location pointed to before, read here on the caller's thread with the root
            // (N-remembrance-delete-logging-06); each is purged by the same shapes, after the current root.
            List<string> earlier = EarlierRoots(root);
            // THE COUNT IN FLIGHT FINISHES FIRST (N-cxr-w2-03). The pass took its count generation here, on the UI thread,
            // and deleted at once: a startup count still walking a large or slow folder at the first tick (60 s) was then
            // a generation behind, so its warning was thrown away, and the recount after the pass found the audio already
            // gone. The recordings the warning exists for were deleted without it ever showing. Now the pass runs as a
            // continuation of whatever count is in flight (Init's, or a manual transcription's), on the pool, so the UI
            // thread never waits, and its own generation is taken only once that count has published. Rejected: waiting
            // on the UI thread, which a folder on a slow share would freeze; and skipping the pass while a count runs,
            // which lets one stuck walk postpone every purge for good.
            Task countFirst = _untranscribedScan ?? Task.CompletedTask;
            return countFirst.ContinueWith(delegate
            {
                // A module shut down while the count ran begins no deletion pass: the next start purges, after its own count.
                if (_host == null) return;
                int untranscribedGeneration = NextUntranscribedGeneration();
                try
                {
                    // No storage folder (a blank location and no Documents, N-modules-fixes-02) holds nothing to purge;
                    // the earlier roots are folders of their own and are purged all the same.
                    string purgeLine = root == null ? null : PurgeLine(StorePurge(root, layout));
                    if (purgeLine != null) Log(purgeLine);
                    PurgeEarlierRoots(earlier, layout);
                }
                // By the exception's TYPE, never its Message, which can name the path it failed on (DeletionReport).
                catch (Exception ex) { Log("purge failed: " + ex.GetType().Name); }
                // What is left untranscribed after the pass, so the Status line's count and its hours stay current
                // (N-audit-1106-038), over the same folders the pass walked (N-cxr-w2-02). After the purge, never instead
                // of it: the count reads, it does not decide.
                ScanUntranscribed(root, earlier, untranscribedGeneration);
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }

        /// <summary>The purge behind a delegate, so the self-test can make one throw and see the failure logged rather
        /// than swallowed. Defaults to the real purge of the storage root under the given layout.</summary>
        internal static Func<string, string, DeletionReport> StorePurge =
            delegate(string root, string layout) { return new CaptureStore(root, layout).Purge(); };

        /// <summary>
        /// The purge's one line: "purge: removed 3 recording audio file(s) and 2 snapshot(s) older than 72 h, and 2 empty
        /// folder(s)", then what failed, "could not delete 1 file(s) (IOException); it is tried again at the next purge".
        /// Null when the pass removed nothing and nothing failed, which is what keeps the hourly timer quiet. Counts and
        /// exception type names only: a capture's names carry the meeting title from the calendar, and the storage
        /// location is already on screen.
        /// </summary>
        internal static string PurgeLine(DeletionReport report)
        {
            if (report == null || (!report.Removed && report.FailureCount == 0)) return null;
            var parts = new List<string>();
            if (report.Removed)
            {
                var files = new List<string>();
                if (report.AudioFiles > 0) files.Add(Counted(report.AudioFiles) + " recording audio file(s)");
                if (report.Snapshots > 0) files.Add(Counted(report.Snapshots) + " snapshot(s)");
                string removed = files.Count > 0 ? "removed " + string.Join(" and ", files) + " older than " + RetentionHours() + " h" : "";
                if (report.Folders > 0)
                    removed += (removed.Length > 0 ? ", and " : "removed ") + Counted(report.Folders) + " empty folder(s)";
                parts.Add(removed);
            }
            if (report.FailureCount > 0)
            {
                var failed = new List<string>();
                if (report.FilesFailed > 0) failed.Add("could not delete " + Counted(report.FilesFailed) + " file(s)");
                if (report.FoldersFailed > 0) failed.Add("could not remove " + Counted(report.FoldersFailed) + " empty folder(s)");
                if (report.FoldersUnread > 0) failed.Add("could not read " + Counted(report.FoldersUnread) + " folder(s)");
                parts.Add(string.Join(" and ", failed) + " (" + report.FailureTypes + "); " +
                          (report.FailureCount == 1 ? "it is" : "each is") + " tried again at the next purge");
            }
            return "purge: " + string.Join("; ", parts);
        }

        private static string Counted(int n) { return n.ToString(CultureInfo.InvariantCulture); }

        /// <summary>The storage layout new captures use: the stored choice, or what the old "Create a folder per
        /// capture" checkbox meant when there is none (FolderLayout.Migrate, read at use; 2.0.0).</summary>
        private string CurrentFolderLayout()
        {
            return FolderLayout.Migrate(_settings.Get(FolderLayout.SettingKey, ""),
                _settings.GetBool(FolderLayout.LegacySettingKey, true));
        }

        // ---- seams for the self-test ------------------------------------------------------------------
        // Private entry points reached by name, so the module's own start, stop, snapshot and purge paths can
        // be driven headless. Each is a one-line forwarder or a read and adds no behaviour.
        internal int PurgesStartedForSelfTest { get { return _purgesStarted; } }
        internal int PurgeIntervalForSelfTest { get { return _purgeTimer != null ? _purgeTimer.Interval : 0; } }
        internal void PurgeTickForSelfTest() { OnPurgeTick(); }
        internal Task PurgeForSelfTest() { return RunPurge(); }
        internal void StartRecordingForSelfTest() { StartRecording(); }
        internal void StopRecordingForSelfTest() { StopRecording(false); }
        internal void TakeSnapshotForSelfTest() { TakeSnapshot(); }
        internal bool IsRecordingForSelfTest { get { return _recording; } }
        internal Task[] PendingSavesForSelfTest { get { lock (_pendingSaves) return _pendingSaves.ToArray(); } }
        internal string StartRecommendedPullForSelfTest(string endpoint, string id) { return StartRecommendedPull(endpoint, id); }
        internal string AdoptWhisperPathsForSelfTest(string exe, string model, string success) { return AdoptWhisperPaths(exe, model, success); }
        internal bool PullInFlightForSelfTest { get { return Interlocked.CompareExchange(ref _pullInFlight, 0, 0) != 0; } }

        // --- options ---------------------------------------------------------------------------------

        // The three dropdowns whose CONTENTS are discovered rather than declared. Held because the
        // schema is built once, in Init, and a closed dropdown can only offer what its Options array
        // held at that moment -- see RefreshDynamicOptions for what that cost.
        private SettingField _sysDeviceField;
        private SettingField _micDeviceField;
        private SettingField _summaryModelField;
        private SettingField _cloudModelField;

        // The CLI card's model and effort rows (2.3.0, lane feature/cli-model-effort), held for the same reason: Load rebuilds
        // their Options in place (RefreshCliChoiceOptions), Codex's from the runner's cached catalog and all four with the
        // saved value unioned in, since a closed dropdown shows a missing value as nothing and an Apply then blanks it.
        private SettingField _cliClaudeModelField;
        private SettingField _cliClaudeEffortField;
        private SettingField _cliCodexModelField;
        private SettingField _cliCodexEffortField;
        // The Codex model dropdown's labels back to their slugs, rebuilt with its Options at each Load and read by
        // StoredFormOf. Locked: Load, Save and the presses run on the UI thread, and the lock costs nothing if one ever
        // does not.
        private readonly object _codexLabelsLock = new object();
        private readonly Dictionary<string, string> _codexModelByLabel = new Dictionary<string, string>(StringComparer.Ordinal);

        // The first fields of the two collapsible setup cards, held for the same reason: whether each card starts
        // closed is decided on every pane build, in Load, from what is set up (OpenSetupCardsThatAreNeeded; lane
        // feature/layout-remembrance).
        private SettingField _whisperSetupField;
        private SettingField _ollamaSetupField;

        // The titles of the three cards the owner's approved mockup R2 adds (2026-10-06): the schema, the actions and the
        // self-test all name them, and a title is also the key the host files a card's actions under (lane
        // feature/layout-remembrance).
        internal const string WhisperSetupCard = "Set up and check Whisper";
        internal const string OllamaSetupCard = "Set up and check Ollama";
        internal const string TryItCard = "Try it on a file";

        /// <summary>What the storage folder's box says while it is blank, which is what "blank" has always meant here
        /// (CaptureStore.DefaultRoot). It replaced the label's "(blank = Documents\Remembrance)", as R2 drew it.</summary>
        internal const string StorageEmptyHint = "Documents\\Remembrance (the default)";

        /// <summary>What the two Whisper path boxes say while blank: the one button that fills both in.</summary>
        internal const string WhisperPathEmptyHint = "Not set: \"Set up Whisper for me…\" fills it in";

        // Whether this session has already gone looking for an existing Whisper. One probe per run:
        // finding nothing costs two Directory.Exists calls (neither probe root exists on a box with
        // no Whisper), but finding something walks the install tree, and a pane open must stay cheap.
        private bool _whisperProbed;

        /// <summary>
        /// Fill in the two Whisper paths from an install that is already here, once, the first time
        /// the pane is opened with nothing configured.
        ///
        /// Reported as "shouldn't the whisper-cli path browse or auto-populate": two empty text boxes
        /// asking for the absolute path of a C++ binary is the least discoverable thing in this
        /// module, and a box provisioned by scripts-utilities already HAS the binary. The same probe
        /// the buttons run is free when there is nothing to find, so there is no reason to make
        /// someone click for it.
        ///
        /// It writes, which a Load normally must not. Bounded deliberately: only when the setting is
        /// empty, only with paths that exist, and only once per run -- so it can fill a blank in, and
        /// can never overwrite a path the user chose.
        /// </summary>
        private void AutoDetectWhisperOnce()
        {
            if (_whisperProbed) return;
            _whisperProbed = true;
            if (!string.IsNullOrWhiteSpace(_settings.Get("whisperExe", ""))) return;
            try
            {
                string exe, model;
                if (!WhisperInstaller.TryDetect(DataDirectory(), out exe, out model)) return;
                _settings.Set("whisperExe", exe ?? "");
                _settings.Set("whisperModel", model ?? "");
                string notPersisted;
                _lastStatus = TrySaveSettings("the detected Whisper install", out notPersisted) ? "Whisper found." : notPersisted;
            }
            catch (Exception) { }
        }

        /// <summary>Shown when discovery has found nothing. A closed dropdown must offer SOMETHING,
        /// and an empty row reads as a broken control rather than as "no models here".</summary>
        internal const string NoModelsPlaceholder = "(none found - is Ollama running?)";

        /// <summary>The cloud model dropdown before Refresh cloud models has listed anything (2.2.0). Stored as "", like the
        /// local placeholder, so it can never be sent to a provider as a model.</summary>
        internal const string NoCloudModelsPlaceholder = "(press Refresh cloud models)";

        /// <summary>The cloud model dropdown once Refresh cloud models HAS listed models and none is picked yet (2.2.0).
        /// Stored as "", like the placeholder above. That one stayed up after a Refresh that worked, and the real-app check
        /// of 2026-10-07 read it as a Refresh that had failed: "press Refresh" sitting over the list just answered.</summary>
        internal const string PickCloudModelPlaceholder = "(pick a model)";

        /// <summary>
        /// What the cloud model dropdown offers: the provider's list from the last Refresh, with the SAVED model kept in
        /// it (a closed dropdown whose value is missing from its options reads back blank, and the next Apply writes that
        /// blank over the choice: RefreshDynamicOptions' lesson), and the placeholder FIRST whenever nothing is saved, so
        /// a long catalogue (OpenRouter lists hundreds) is never preselected at its alphabetical first entry and sent.
        /// </summary>
        private string[] CloudModelOptions()
        {
            var options = new List<string>();
            string saved = _settings != null ? _settings.Get("cloudModel", "").Trim() : "";
            if (saved.Length == 0) options.Add(UnpickedCloudModel());
            else options.Add(saved);
            string cached = _settings != null ? _settings.Get("cloudModelsCache", "") : "";
            foreach (string raw in cached.Split('|'))
            {
                string m = raw.Trim();
                if (m.Length > 0 && !options.Contains(m)) options.Add(m);
            }
            return options.ToArray();
        }

        /// <summary>What the cloud model dropdown shows: the saved model, else the placeholder.</summary>
        private string CloudModelValue()
        {
            string saved = _settings.Get("cloudModel", "").Trim();
            return saved.Length > 0 ? saved : UnpickedCloudModel();
        }

        /// <summary>The placeholder for an unpicked cloud model: ask for a Refresh until one has listed models, then ask
        /// for a pick.</summary>
        private string UnpickedCloudModel()
        {
            string cached = _settings != null ? _settings.Get("cloudModelsCache", "") : "";
            return cached.Replace("|", "").Trim().Length > 0 ? PickCloudModelPlaceholder : NoCloudModelsPlaceholder;
        }

        private bool _modelsProbed;

        /// <summary>
        /// Ask the local Ollama what it has, once, the first time the pane is opened with nothing
        /// cached.
        ///
        /// Reported as "summary model still shows nothing in the dropdown", and the report was fair:
        /// the list was only ever filled by the "Find local summary models" button (now "Refresh local
        /// models"), so until someone
        /// guessed that a button was a PREREQUISITE rather than a refresh, the control was an empty
        /// box next to a ticked-looking feature. The same argument as the Whisper paths: the probe is
        /// free, so there is no reason to make anyone click for it.
        ///
        /// OFF THE UI THREAD, AND NOT WAITED ON. This used to say "Bounded and off the UI thread",
        /// which was half true and the dangerous half: Task.Run moved the HTTP call, and then
        /// `probe.Wait(3s)` blocked the UI thread anyway, inside Load, during a pane build.
        ///
        /// The old justification was "a loopback answer is milliseconds and a refused connection is
        /// immediate, so the cap only ever bites on something genuinely wrong." Measured 2026-09-27
        /// with the same mechanism (HttpClient, literal 127.0.0.1, so no DNS): server running 5-56 ms,
        /// server REFUSED 2005-2008 ms, host unreachable 2010 ms. A refused localhost connection does
        /// NOT fail fast -- it burns the whole deadline. So the 3 seconds were not the rare
        /// hung-server case; they were what every user without Ollama paid on first opening this pane.
        /// And the gate below is on the models cache only, not on summaryOn, so users who never turned
        /// the summary feature on paid it too.
        ///
        /// Fire and forget now, same shape as AiBrainModule.BeginVramProbe: the answer lands in
        /// settings and the NEXT pane build shows it, which is exactly what happened before whenever
        /// the 3s cap expired -- minus the freeze.
        /// </summary>
        private void AutoDiscoverModelsOnce()
        {
            if (_modelsProbed) return;
            _modelsProbed = true;
            if (!string.IsNullOrWhiteSpace(_settings.Get("summaryModelsCache", ""))) return;
            string endpoint = _settings.Get("ollamaEndpoint", OllamaSummarizer.DefaultEndpoint);
            try
            {
                Task.Run(async delegate
                {
                    try
                    {
                        IReadOnlyList<string> models =
                            await ListModels(endpoint, CancellationToken.None).ConfigureAwait(false);
                        if (models == null || models.Count == 0) return;
                        // PersistOnUi, not a bare Set: _settings is touched from the UI thread by the
                        // pane, and this continuation is on a pool thread. The module already routes
                        // background settings writes this way for the "Collection was modified"
                        // reason recorded on that helper.
                        string joined = string.Join("|", models);
                        PersistOnUi(delegate
                        {
                            SetInBackground("summaryModelsCache", joined);   // lands after Load: see BUG-013
                            string notPersisted;
                            TrySaveSettings("the discovered model list", out notPersisted);
                        });
                    }
                    catch (Exception) { }
                });
            }
            catch (Exception) { }
        }

        /// <summary>
        /// What the summary dropdown should be SHOWING: the saved model when it is still installed,
        /// otherwise the recommended one if it is here, otherwise the first that is.
        ///
        /// Preselecting matters because the alternative is a populated dropdown sitting on no
        /// selection, which looks exactly as broken as the empty one did and saves "" on the next
        /// Apply.
        /// </summary>
        private string SummaryModelValue()
        {
            string[] options = _summaryModelField != null ? _summaryModelField.Options : null;
            if (options == null || options.Length == 0) return "";

            string saved = _settings.Get("summaryModel", "").Trim();
            foreach (string o in options)
                if (string.Equals(o, saved, StringComparison.Ordinal) && saved.Length > 0) return o;

            string recommended = OllamaSummarizer.RecommendedIdFromDisplay(
                _settings.Get("recommendedModel", OllamaSummarizer.DefaultRecommendedId));
            foreach (string o in options)
                if (string.Equals(o, recommended, StringComparison.OrdinalIgnoreCase)) return o;
            foreach (string o in options)
                if (o.Length > 0 && o != NoModelsPlaceholder) return o;
            return options[0];
        }

        /// <summary>
        /// Re-discover what the three dynamic dropdowns should offer. Called from Load, which the host
        /// re-runs on every pane build and always BEFORE it reads Schema -- the documented seam for
        /// exactly this, and the one the core Preferences pane already uses to fill its "who speaks"
        /// list from the pets on screen.
        ///
        /// Without it the Options array is whatever Init saw and can never change again, which broke
        /// both dropdowns in the same way. The refresh button ("Find local summary models" then, "Refresh
        /// local models" since 2.0.0) would discover the models, save
        /// one, ask for a reload -- and the rebuilt dropdown still offered only the empty string it was
        /// born with, so it rendered BLANK, and because a closed dropdown with no match reads back as
        /// "", the next Apply wrote that blank over the model that had just been found. A recording
        /// device plugged in after startup was invisible for the life of the process for the same
        /// reason.
        /// </summary>
        private void RefreshDynamicOptions()
        {
            // DROP THE DEVICE SNAPSHOT FIRST. AudioDevices caches for 1500 ms so that the four reads
            // in one pane build share a single WASAPI enumeration; this makes each pane OPEN start
            // from a fresh one, which is what a user who just plugged a headset in expects.
            //
            // It also gives ForgetCachedDevices a caller. It had none, while the backlog entry that
            // closed the device-caching work cited it as the escape hatch -- "the window is short on
            // purpose and ForgetCachedDevices() drops it explicitly" -- so a safety property the
            // record claimed was not true of the shipped code. Wiring it here costs nothing: the
            // collapse from four enumerations to one happens within the build, after this line.
            AudioDevices.ForgetCachedDevices();

            if (_sysDeviceField != null)
                _sysDeviceField.Options = DeviceOptions(AudioDevices.RenderDevices(), _settings.Get("sysDevice", ""));
            if (_micDeviceField != null)
                _micDeviceField.Options = DeviceOptions(AudioDevices.CaptureDevices(), _settings.Get("micDevice", ""));
            if (_summaryModelField != null)
                _summaryModelField.Options = SummaryModelOptions();
            if (_cloudModelField != null)
                _cloudModelField.Options = CloudModelOptions();
            RefreshCliChoiceOptions();
        }

        /// <summary>
        /// The device names to offer, with a SAVED name that is not currently present kept in the list.
        ///
        /// That union is the same rule SummaryModelOptions relies on and it is load-bearing for the
        /// same reason: the host renders a closed dropdown, so a saved device missing from the options
        /// renders blank and is then written back as blank by the next Apply. Unplugging a headset
        /// would quietly reset the choice rather than waiting for it to come back.
        /// </summary>
        internal static string[] DeviceOptions(IEnumerable<AudioDevice> devices, string saved)
        {
            var names = new List<string>();
            if (devices != null)
                foreach (AudioDevice d in devices)
                    if (d != null && !string.IsNullOrEmpty(d.Name) && !names.Contains(d.Name))
                        names.Add(d.Name);
            string kept = (saved ?? "").Trim();
            if (kept.Length > 0 && !names.Any(n => string.Equals(n, kept, StringComparison.Ordinal)))
                names.Add(kept);
            if (names.Count == 0) names.Add("");   // an empty closed dropdown cannot be rendered
            return names.ToArray();
        }

        /// <summary>The saved device name, or the first option when nothing is saved. Never "": that
        /// matches no option, so the box would open blank on a fresh install.</summary>
        private static string DeviceValue(string saved, string[] options)
        {
            string value = (saved ?? "").Trim();
            if (value.Length > 0 && options != null &&
                options.Any(o => string.Equals(o, value, StringComparison.Ordinal)))
                return value;
            return (options != null && options.Length > 0) ? options[0] : "";
        }

        // ---- what the pane shows, and what Save stores (BUG-013) -------------------------------------------

        /// <summary>
        /// The pane's writable fields. Save and every action's on-screen read map a value through
        /// <see cref="StoredFormOf"/> for these ids, inside <see cref="ApplyPaneValues"/>, so the two cannot read one
        /// label two ways.
        /// </summary>
        private static readonly string[] PaneFieldIds =
        {
            "sysEnabled", "sysDevice", "micEnabled", "micDevice", "recordHotkey", "snapshotHotkey",
            "storageLocation", FolderLayout.SettingKey, "whisperExe", "whisperModel", "whisperModelChoice",
            "summaryOn", "ollamaEndpoint", "summaryModel", "recommendedModel",
            SummaryRoute.SettingKey,
            // The cloud provider (2.2.0). Not its API key: that is sealed in its own file, never in settings.json.
            "cloudProvider", "cloudEndpoint", "cloudModel",
            // The CLI card's model and effort for each CLI (2.3.0, lane feature/cli-model-effort).
            SummaryRoute.ClaudeModelKey, SummaryRoute.ClaudeEffortKey, SummaryRoute.CodexModelKey, SummaryRoute.CodexEffortKey,
            // "Keep my Claude Code settings out of companion calls" (2.7.0, lane feature/cli-followups).
            SummaryRoute.ClaudeSettingsOutKey,
            // The Meetings card (2.4.0, lane feature/meeting-end).
            MeetingEndMode.SettingKey, LongestRecordingKey, OfferToRecordKey,
            // Join & record (2.5.0).
            AcceptJoinRecordKey,
            // The summary's prompt and the follow-up after the summary (2.8.0, lane feature/remembrance-next): each prompt a
            // file the user keeps, named here by its path.
            SummaryPrompt.ChoiceKey, SummaryPrompt.FileKey,
            FollowUp.OnKey, FollowUp.CliKey, FollowUp.InputKey, FollowUp.PromptFileKey,
            // Live captions beside each recording (lane bl/f, RemembranceModule.Captions.cs).
            CaptionsOnKey, CaptionDelayKey, CaptionStaleKey,
        };

        /// <summary>
        /// What Save stores for <paramref name="id"/> when the pane shows <paramref name="shown"/>, or null when it
        /// stores nothing for that value (a checkbox value that does not parse). The dropdowns that show a label map
        /// it to the id behind it here and only here: the Whisper model's "base.en (~142 MB, recommended)" to its
        /// file id, the recommended model's "gemma4:12b (7.0 GB) -- recommended" to its tag, and the no-models
        /// placeholder to "", since storing that sentence would send it to /api/generate as a tag. An instance method since
        /// 2.3.0, because the Codex model's labels are the catalog this instance's runner cached (CodexModelForLabel).
        /// </summary>
        private string StoredFormOf(string id, string shown)
        {
            string value = (shown ?? "").Trim();
            switch (id)
            {
                case "sysEnabled":
                case "micEnabled":
                case "summaryOn":
                case OfferToRecordKey:
                case AcceptJoinRecordKey:
                case SummaryRoute.ClaudeSettingsOutKey:
                case FollowUp.OnKey:
                case CaptionsOnKey:
                    bool flag;
                    return bool.TryParse(value, out flag) ? (flag ? "true" : "false") : null;
                // The Meetings card (2.4.0): the radio's text to its id, text that is no option storing nothing; and the
                // hours held to 1-8 here as well as by the host's Min/Max, text that is no number storing nothing.
                case MeetingEndMode.SettingKey:
                    return MeetingEndMode.FromDisplay(value);
                case LongestRecordingKey:
                    int hours;
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out hours)) return null;
                    return Math.Max(WatchTuning.LimitHoursMin, Math.Min(WatchTuning.LimitHoursMax, hours)).ToString(CultureInfo.InvariantCulture);
                case CaptionDelayKey:
                case CaptionStaleKey:
                    if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int seconds)) return null;
                    return (id == CaptionDelayKey ? Math.Clamp(seconds, 0, 10) : Math.Clamp(seconds, 5, 120))
                        .ToString(CultureInfo.InvariantCulture);
                // The Radio row hands back the option's TEXT; the stable id is what is stored, and text that is no
                // option (the "" an unmatched row collects) stores nothing (2.0.0).
                case FolderLayout.SettingKey:
                    return FolderLayout.FromDisplay(value);
                case "whisperModelChoice":
                    return ModelIdFromDisplay(value);
                case "summaryModel":
                    return value == NoModelsPlaceholder ? "" : value;
                case "recommendedModel":
                    return OllamaSummarizer.RecommendedIdFromDisplay(value);
                // The radio's TEXT to its stable id; text that is no option stores nothing (feature/cli-backend).
                case SummaryRoute.SettingKey:
                    return SummaryRoute.FromDisplay(value);
                // The provider's id, and text that is no provider stores nothing (2.2.0).
                case "cloudProvider":
                    return CloudProviders.IsKnown(value) ? value : null;
                // Neither placeholder is a model: storing one would send it to the provider as one.
                case "cloudModel":
                    return value == NoCloudModelsPlaceholder || value == PickCloudModelPlaceholder ? "" : value;
                // The CLI card's rows (2.3.0): a label to the alias, slug or effort the runner takes, and text that is no
                // option to null, which stores nothing, so the "" a closed dropdown hands back for a value it could not
                // show never becomes Claude Code's default (SummaryRoute's choice block says why that matters).
                case SummaryRoute.ClaudeModelKey:
                    return SummaryRoute.ClaudeModelForLabel(value);
                case SummaryRoute.ClaudeEffortKey:
                case SummaryRoute.CodexEffortKey:
                    return SummaryRoute.EffortForLabel(value);
                case SummaryRoute.CodexModelKey:
                    return CodexModelForLabel(value);
                // The prompt's radio and the follow-up's two (2.8.0): the option's text to its id, text that is no option
                // storing nothing. The two prompt files are paths, stored as the host's path rows hand them back.
                case SummaryPrompt.ChoiceKey:
                    return SummaryPrompt.FromDisplay(value);
                case FollowUp.CliKey:
                    return FollowUp.CliFromDisplay(value);
                case FollowUp.InputKey:
                    return FollowUp.InputFromDisplay(value);
                default:
                    return value;
            }
        }

        /// <summary>
        /// The one place pane values become stored values, in AI Brain's ApplyPaneValues shape: Save applies them to
        /// the live settings, and every action that reads a setting the pane edits applies them to a detached copy
        /// (<see cref="OnScreenSettings"/>). Each field the pane handed over is set in its stored form, except a field
        /// named in <paramref name="keep"/>, and, given <paramref name="shownAtLoad"/> (Save's call), a field whose value is
        /// still what Load showed (N-cli-model-effort-11). An Apply wrote every field it was handed, so a pane nobody touched
        /// stored "cloudProvider": "openai" and "recommendedModel": "gemma4:12b", defaults nobody chose (the third on-screen
        /// walk's settings.json), and a later change of either default would never reach that install. Compared in stored
        /// form, so a label and the id behind it are one value; <see cref="StoredEvenWhenUntouched"/> is the exception. The
        /// detached copy takes every field, because an action reads the screen whole, a derived pick included.
        /// </summary>
        private void ApplyPaneValues(IModuleSettings target, IReadOnlyDictionary<string, string> values,
            ICollection<string> keep, IReadOnlyDictionary<string, string> shownAtLoad)
        {
            if (target == null || values == null) return;
            foreach (string id in PaneFieldIds)
            {
                string shown;
                if (!values.TryGetValue(id, out shown)) continue;
                if (keep != null && keep.Contains(id)) continue;
                string stored = StoredFormOf(id, shown);
                if (stored == null) continue;
                if (shownAtLoad != null && UnchangedSinceLoad(id, stored, shownAtLoad)) continue;
                target.Set(id, stored);
            }
        }

        /// <summary>
        /// The pane fields an untouched Apply still stores (N-cli-model-effort-11): summaryModel alone. Its Load value is a
        /// PICK the pane makes when none is saved (SummaryModelValue, 1.0.5), the stop path reads only the saved one, and a
        /// pane naming a model no summary uses is BUG-013's saved-not-shown defect: the reason the register's
        /// feature/remembrance-2 entry refused this diff for every field, and what its WITNESS keeps out. Every other field's
        /// Load value is what its readers already use when nothing is saved, so leaving it unstored changes nothing but the
        /// file.
        /// </summary>
        private static readonly string[] StoredEvenWhenUntouched = { "summaryModel" };

        /// <summary>Whether Save leaves <paramref name="id"/> as it is: the stored form on screen is the stored form of what
        /// Load showed, and the field is not one of <see cref="StoredEvenWhenUntouched"/>.</summary>
        private bool UnchangedSinceLoad(string id, string stored, IReadOnlyDictionary<string, string> shownAtLoad)
        {
            if (Array.IndexOf(StoredEvenWhenUntouched, id) >= 0) return false;
            string loaded;
            return shownAtLoad.TryGetValue(id, out loaded) && string.Equals(StoredFormOf(id, loaded), stored, StringComparison.Ordinal);
        }

        /// <summary>
        /// The settings as the pane SHOWS them: a detached copy of the saved values, with what is on screen applied by
        /// the same function Save uses (AI Brain's PendingSettings shape). Every action that reads a setting the pane
        /// edits reads it from here, with the default that read always had.
        ///
        /// BUG-013. Those actions used to read the SAVED settings, because a plain InvokeAsync is handed nothing and
        /// the host applies no pending edit before an action runs. So "Download that model" fetched whatever was last
        /// applied -- gemma4:12b by default -- while the dropdown beside it named another model; that model is often
        /// installed already, so the "download" succeeded in seconds and nothing visible changed. Each of them is now
        /// registered with InvokeWithPendingAsync and reads through this copy. The copy is never saved: an action
        /// writes its own result (a selection, an adopted path) to the live settings itself, and an edit the user has
        /// not applied stays unapplied until Apply.
        /// </summary>
        private IModuleSettings OnScreenSettings(IReadOnlyDictionary<string, string> pending)
        {
            var copy = new ModuleKit.MemoryModuleSettings();
            foreach (string id in PaneFieldIds)
            {
                string saved = _settings.Get(id, null);
                if (saved != null) copy.Set(id, saved);
            }
            ApplyPaneValues(copy, pending, null, null);
            return copy;
        }

        // Settings this module wrote OUTSIDE the pane since the pane last loaded, key to value: the pull's selection and
        // model list, the first-open model discovery (BUG-013). Save keeps each against an Apply that left it alone, and
        // Load clears it. Written from PersistOnUi delegates, so on the UI thread, and locked for the case with no UI
        // context, where PersistOnUi writes inline on a pool thread.
        private readonly Dictionary<string, string> _writtenSinceLoad = new Dictionary<string, string>(StringComparer.Ordinal);
        // What the pane's last Load showed, by field id: how Save tells a field the user left alone from one they edited.
        private IReadOnlyDictionary<string, string> _loadedValues;

        /// <summary>A settings write this module makes OUTSIDE the pane: set, and recorded, so the pane's next Apply
        /// keeps it when the user did not touch that field (BUG-013). PersistOnUi delegates call it, nothing else.</summary>
        private void SetInBackground(string key, string value)
        {
            _settings.Set(key, value);
            lock (_writtenSinceLoad) _writtenSinceLoad[key] = value ?? "";
        }

        /// <summary>
        /// The fields Save leaves alone: each one this module wrote in the background since the pane loaded whose value
        /// on screen is still what Load showed, after the same mapping. That is BUG-013's third part: the pull's
        /// selection lands on summaryModel while the pane still shows the old model, and an Apply of the untouched old
        /// value used to put it back over the download. A field the user did change is written as always, so their edit
        /// wins.
        /// </summary>
        private HashSet<string> BackgroundWritesToKeep(IReadOnlyDictionary<string, string> values)
        {
            var keep = new HashSet<string>(StringComparer.Ordinal);
            IReadOnlyDictionary<string, string> loaded = _loadedValues;
            if (values == null || loaded == null) return keep;
            lock (_writtenSinceLoad)
            {
                foreach (string id in _writtenSinceLoad.Keys)
                {
                    string onScreen, shown;
                    if (!values.TryGetValue(id, out onScreen) || !loaded.TryGetValue(id, out shown)) continue;
                    if (string.Equals(StoredFormOf(id, onScreen), StoredFormOf(id, shown), StringComparison.Ordinal))
                        keep.Add(id);
                }
            }
            return keep;
        }

        /// <summary>
        /// Load's bookkeeping for Save, after a Load: what it showed becomes the baseline Save compares the screen with
        /// (BUG-013, N-cli-model-effort-11), and the record of background writes starts again, EXCEPT a field written in the
        /// background that this Load shows otherwise than the baseline before it. That field keeps its record and its old
        /// baseline.
        ///
        /// THE GUARD (N-cli-model-effort-07). Load runs on every build, and since host 1.6.1 also on the host's live refresh
        /// (OptionsPane.NotifyInfoChanged), which reloads the Info rows alone and leaves every editor as it was. Until now
        /// Load cleared the record outright: then a model the pull selected while the pane was open, followed by a summary
        /// finishing and refreshing the Status line, lost its record, the refresh's baseline already named the new model,
        /// and an Apply of the untouched screen wrote the old model the editor still showed back over the download, the
        /// defect BUG-013 fixed. Load cannot tell that refresh from a rebuild, whose editor does show the new value; there
        /// the record kept here costs nothing, since writing back the value on screen is writing what is saved. The one
        /// thing it changes is a user who, after such a rebuild and before any Apply, deliberately picks the old value
        /// again: that Apply keeps the background write, and the pane the Apply rebuilds shows it. A successful Apply
        /// settles every record (AppliedAsShown).
        /// </summary>
        private void RecordWhatLoadShowed(Dictionary<string, string> shown)
        {
            lock (_writtenSinceLoad)
            {
                IReadOnlyDictionary<string, string> before = _loadedValues;
                var baseline = new Dictionary<string, string>(shown, StringComparer.Ordinal);
                var stillPending = new Dictionary<string, string>(StringComparer.Ordinal);
                if (before != null)
                    foreach (KeyValuePair<string, string> write in _writtenSinceLoad)
                    {
                        string was, now;
                        if (!before.TryGetValue(write.Key, out was) || !shown.TryGetValue(write.Key, out now)) continue;
                        if (string.Equals(StoredFormOf(write.Key, was), StoredFormOf(write.Key, now), StringComparison.Ordinal)) continue;
                        baseline[write.Key] = was;
                        stillPending[write.Key] = write.Value;
                    }
                _writtenSinceLoad.Clear();
                foreach (KeyValuePair<string, string> kept in stillPending) _writtenSinceLoad[kept.Key] = kept.Value;
                _loadedValues = baseline;
            }
        }

        /// <summary>
        /// After an Apply that saved: the screen is what is saved now, so it becomes the baseline the next Apply compares
        /// with, and every background write is settled, kept or written over by the user's edit. The host rebuilds the pane
        /// after a successful Apply (RefreshAfterApply: this pane has Info rows), and that Load sets both again; doing it
        /// here too means a background write landing before that rebuild is measured against the screen. Only the fields
        /// Save stores: never a typed key or token.
        /// </summary>
        private void AppliedAsShown(IReadOnlyDictionary<string, string> values)
        {
            lock (_writtenSinceLoad)
            {
                var baseline = new Dictionary<string, string>(StringComparer.Ordinal);
                IReadOnlyDictionary<string, string> before = _loadedValues;
                if (before != null) foreach (KeyValuePair<string, string> kv in before) baseline[kv.Key] = kv.Value;
                string onScreen;
                if (values != null)
                    foreach (string id in PaneFieldIds)
                        if (values.TryGetValue(id, out onScreen)) baseline[id] = onScreen ?? "";
                _writtenSinceLoad.Clear();
                _loadedValues = baseline;
            }
        }

        /// <summary>The end of a "Try it on a file" press's background work (Transcribe a WAV file, Summarize a transcript):
        /// the Status line's words, the spoken cue, and the open pane told its Info rows changed, in one place for the four
        /// ways those presses end (N-cli-model-effort-07).</summary>
        private void FinishTryIt(string status, string spoken)
        {
            _lastStatus = status;
            Announce(spoken);
            NotifyInfoChanged();
        }

        /// <summary>
        /// Tell the host the pane's Info rows changed, so the Status line and the CLI card show a summary or a Validate that
        /// finished while the pane is open (N-cli-model-effort-07: on the second on-screen walk the Status line and the CLI
        /// row kept "summary: on (Claude Code CLI, sonnet at medium effort)" after a summary until a rebuild showed what had
        /// answered). The host coalesces notifications onto its UI thread and calls Load again for the Info rows alone,
        /// leaving the editors as they are: the reason Load's bookkeeping survives such a Load (RecordWhatLoadShowed).
        /// Inert while the pane is closed; callable from any thread. OptionsPane.NotifyInfoChanged is host 1.6.1's, so this
        /// module's floor is 1.6.1 from here: on an older Contracts the member is missing and the method that calls it fails
        /// to compile at run time.
        /// </summary>
        private void NotifyInfoChanged()
        {
            OptionsPane pane = _pane;
            if (pane == null || _host == null) return;
            try { pane.NotifyInfoChanged(); }
            catch (Exception ex) { Log("options pane refresh failed: " + ex.GetType().Name); }
        }

        private SettingField[] BuildOptionsPane_Schema()
        {
            // NO WASAPI ENUMERATION HERE. This ran two MMDeviceEnumerator walks -- FriendlyName off every
            // endpoint's property store -- on the UI thread inside Init, during the StartUp constructor,
            // before the first pet appeared, and their result was never shown: the host calls Load before it
            // reads Schema on every pane build, and Load's RefreshDynamicOptions drops the device cache and
            // enumerates afresh (F178). The saved name is placeholder enough for a field whose Options are
            // always rebuilt before anyone sees them; the self-test pins both halves.
            string[] renderNames = DeviceOptions(null, _settings.Get("sysDevice", ""));
            string[] micNames = DeviceOptions(null, _settings.Get("micDevice", ""));
            _sysDeviceField = new SettingField { Id = "sysDevice", Label = "System output device", Kind = SettingKind.Enum, Options = renderNames, Group = "Sources" };
            _micDeviceField = new SettingField { Id = "micDevice", Label = "Microphone device", Kind = SettingKind.Enum, Options = micNames, Group = "Sources" };
            _summaryModelField = new SettingField { Id = "summaryModel", Label = "Summary model", Kind = SettingKind.Enum,
                Options = SummaryModelOptions(), Group = "Local Ollama" };
            // The cloud card's model, filled from the provider's own list by Refresh cloud models (2.2.0).
            _cloudModelField = new SettingField { Id = "cloudModel", Label = "Model", Kind = SettingKind.Enum,
                Options = CloudModelOptions(), Group = SummaryRoute.CloudCardGroup };
            // "Model to download, used by "Set up Whisper for me" below" heads its setup card, so it carries the card's flags.
            _whisperSetupField = new SettingField { Id = "whisperModelChoice", Label = "Model to download, used by \"Set up Whisper for me\" below",
                Kind = SettingKind.Enum, Options = WhisperInstaller.Models.Select(m => m.Display).ToArray(), Group = WhisperSetupCard,
                Collapsible = true, StartCollapsed = true };
            _ollamaSetupField = new SettingField { Id = "recommendedModel", Label = "Model to download if you have none",
                Kind = SettingKind.Enum, Options = OllamaSummarizer.RecommendedDisplays(), Group = OllamaSetupCard,
                Collapsible = true, StartCollapsed = true, CardEnabledWhen = SummaryRoute.OnLocalOnly };
            // The model and effort each CLI summarizes on (2.3.0, lane feature/cli-model-effort, the owner's decision of
            // 2026-10-09), AI Brain 1.5.0's four rows in the same words. Each pair carries an EnabledWhen of its own, strictly
            // narrower than the card's condition on the same radio (the sign-in token row's rule): the Claude Code pair is
            // read only on Claude Code, the Codex pair only on Codex, and a row is never live while nothing reads it. Fixed
            // option lists and no LoadPending or ReloadOnChange: on these panes that path meets two open host bugs
            // (N-modules-update-all-02, N-pane-rebuild-02), and nothing here depends on another row. Codex's list is the
            // runner's cached catalog, rebuilt at each Load (RefreshCliChoiceOptions); here, before the runner exists, it
            // offers Automatic and the saved slug, and the Load the host runs before any build shows it fills the rest.
            _cliClaudeModelField = new SettingField { Id = SummaryRoute.ClaudeModelKey, Label = "Claude Code model", Kind = SettingKind.Enum,
                Group = SummaryRoute.CardGroup, EnabledWhen = SummaryRoute.OnClaudeCliOnly };
            _cliClaudeEffortField = new SettingField { Id = SummaryRoute.ClaudeEffortKey, Label = "Claude Code effort", Kind = SettingKind.Enum,
                Group = SummaryRoute.CardGroup, EnabledWhen = SummaryRoute.OnClaudeCliOnly };
            _cliCodexModelField = new SettingField { Id = SummaryRoute.CodexModelKey, Label = "Codex model", Kind = SettingKind.Enum,
                Group = SummaryRoute.CardGroup, EnabledWhen = SummaryRoute.OnCodexCliOnly };
            _cliCodexEffortField = new SettingField { Id = SummaryRoute.CodexEffortKey, Label = "Codex effort", Kind = SettingKind.Enum,
                Group = SummaryRoute.CardGroup, EnabledWhen = SummaryRoute.OnCodexCliOnly };
            RefreshCliChoiceOptions();
            // THE OWNER'S APPROVED MOCKUP R2 (2026-10-06), built with the host 1.4.0 primitives (lane feature/layout-remembrance;
            // the cli-backend lane drew the same order with what host 1.2.5 could render). The cards in order: Status, pinned
            // first at full width; Sources; Hotkeys; Storage and Transcription, whose three paths are path fields (the name in
            // the box, its folder muted under it, the whole path on hover, the host's own Browse inside the field), so each card
            // stays one column wide and the three "Browse for…" buttons are gone; Summary (the switch and "Summary runs on");
            // Local Ollama and the Coding-agent CLI card, each greyed WHOLE by CardEnabledWhen while the radio names the other
            // engine, with the host's reason under the title ("Not used while “Summary runs on” is Claude Code CLI."); then the
            // three collapsible cards that hold the setup and one-off tools, closed unless something in one needs attention:
            // "Set up and check Whisper", "Set up and check Ollama" (greyed whole on a CLI as well, its buttons included) and
            // "Try it on a file".
            //
            // ONE CONDITION PER CARD, NOT ONE PER ROW. The Local Ollama rows and the CLI card's rows each carried their own
            // EnabledWhen under host 1.2.5; the card's condition now greys every row and every button in it, and a copy on
            // each row would be a second statement of the same rule that could drift from the first. The buttons' own
            // refusals (CliRefusal, SummaryRoute.PickACliFirst) stay as the second line of defence the brief asks for: the
            // host refuses a click in a greyed card, and the module refuses anyway if one reaches it.
            return new[]
            {
                // The one Info line that is true when read: what is recording, the devices, the storage, Whisper, and the
                // summary with the engine it runs on (StatusLine). Its own card, first and full width (owner, 2026-10-06).
                new SettingField { Id = "status", Label = "Status", Kind = SettingKind.Info, Group = "Status", FullWidth = true, PinTop = true },

                new SettingField { Id = "sysEnabled", Label = "Record system audio (what you hear)", Kind = SettingKind.Bool, Group = "Sources" },
                _sysDeviceField,
                new SettingField { Id = "micEnabled", Label = "Record microphone", Kind = SettingKind.Bool, Group = "Sources" },
                _micDeviceField,
                // Live captions (lane bl/f): a source beside the microphone, off by default, and what it is doing.
                new SettingField { Id = CaptionsOnKey, Label = CaptionsOnLabel, Kind = SettingKind.Bool, Group = "Sources" },
                new SettingField { Id = CaptionsRowId, Label = CaptionsRowLabel, Kind = SettingKind.Info, Group = "Sources" },
                new SettingField { Id = CaptionDelayKey, Label = "Teams caption delay (seconds)", Kind = SettingKind.Int,
                    Min = 0, Max = 10, EnabledWhen = CaptionsOnKey + "=true", Group = "Sources" },
                new SettingField { Id = CaptionStaleKey, Label = "Check recording audio after captions stop changing (seconds)", Kind = SettingKind.Int,
                    Min = 5, Max = 120, EnabledWhen = CaptionsOnKey + "=true", Group = "Sources" },

                new SettingField { Id = "recordHotkey", Label = "Start/stop hotkey (e.g. Ctrl+Alt+R)", Kind = SettingKind.Text, Group = "Hotkeys" },
                new SettingField { Id = "snapshotHotkey", Label = "Snapshot hotkey (e.g. Ctrl+Alt+S)", Kind = SettingKind.Text, Group = "Hotkeys" },

                // The Meetings card (2.4.0, lane feature/meeting-end; the owner's decisions of 2026-10-15). What happens when
                // the meeting a recording is in looks over: nothing, a reminder by the clock, or a warning that stops and
                // saves the recording if nobody answers (the default). "Longest recording" asks at that length whatever the
                // first row says, Off included. The offer to record is opt-in. The last row says whether Windows' record
                // of Teams' and Zoom's microphone use can be read here, which the meeting-over question leans on.
                new SettingField { Id = MeetingEndMode.SettingKey, Label = "When the meeting ends", Kind = SettingKind.Radio,
                    Options = MeetingEndMode.Displays(), Group = MeetingsCard },
                new SettingField { Id = LongestRecordingKey, Label = "Longest recording (hours)", Kind = SettingKind.Int,
                    Min = WatchTuning.LimitHoursMin, Max = WatchTuning.LimitHoursMax, Group = MeetingsCard },
                new SettingField { Id = OfferToRecordKey, Label = "Offer to record meetings", Kind = SettingKind.Bool, Group = MeetingsCard },
                // Join & record (2.5.0): whether Reminder's third button may start a recording. On by default, because
                // Reminder sends the request only when the user presses that button; any loaded module could publish it,
                // which is trusted by convention (AcceptJoinRecordKey says why, N-audit-1106-288).
                new SettingField { Id = AcceptJoinRecordKey, Label = AcceptJoinRecordLabel, Kind = SettingKind.Bool, Group = MeetingsCard },
                new SettingField { Id = "meetingApps", Label = "Meeting apps", Kind = SettingKind.Info, Group = MeetingsCard },

                // A folder path (host 1.4.0): blank still means Documents\Remembrance, and the empty box says so, which is why
                // the label lost its "(blank = Documents\Remembrance)". Stored exactly as the Text field stored it.
                // Held since lane feature/remembrance-backlog: Load sets its hint, which names the local folder on a fresh
                // install whose default it is (RefreshStorageHint, N-meeting-end-02).
                (_storageField = new SettingField { Id = "storageLocation", Label = "Where recordings are stored", Kind = SettingKind.FolderPath, Group = "Storage",
                    EmptyHint = StorageEmptyHint }),
                // Two options in the owner's words, stored as "capture" / "date" under folderLayout (2.0.0). It was a
                // "Create a folder per capture" checkbox whose OFF state filed captures flat in the root; that key is
                // still read (FolderLayout.Migrate) and never written, so an install that has not chosen keeps its
                // layout's nearest equivalent and settings.json keeps what was there.
                new SettingField { Id = FolderLayout.SettingKey, Label = "Folders for new captures", Kind = SettingKind.Radio,
                    Options = FolderLayout.Displays(), Group = "Storage" },
                // 2.6.0: how many recordings still have the names from before (time last), with the button below to move them.
                new SettingField { Id = OlderRecordingsKey, Label = "Older recordings", Kind = SettingKind.Info, Group = "Storage" },

                // File paths (host 1.4.0), each Browse filtered on the extension the old "Browse for whisper-cli…" and "Browse for
                // a model…" offered. Stored exactly as the Text fields stored them, so a settings file needs no migration. The
                // model's "(e.g. ggml-base.en.bin)" went with R2: the box shows the file's name.
                new SettingField { Id = "whisperExe", Label = "whisper-cli path (filled in for you if one is found)", Kind = SettingKind.FilePath,
                    FileExtensions = new[] { "exe" }, EmptyHint = WhisperPathEmptyHint, Group = "Transcription" },
                new SettingField { Id = "whisperModel", Label = "Whisper model file", Kind = SettingKind.FilePath,
                    FileExtensions = new[] { "bin" }, EmptyHint = WhisperPathEmptyHint, Group = "Transcription" },

                // Off by default: it is an extra dependency (a local Ollama, or a CLI) and an extra pass over the
                // recording, so it should be a choice rather than a surprise.
                new SettingField { Id = "summaryOn", Label = "Also write an AI summary next to the transcript", Kind = SettingKind.Bool, Group = "Summary" },
                // Where the summary runs (2.1.0): the local Ollama it always used, or ONE call through a coding-agent CLI;
                // since 2.2.0 also ONE call to a cloud provider, AI Brain's four engines in its words. An install that never
                // chose reads Local model. The radio never greys.
                new SettingField { Id = SummaryRoute.SettingKey, Label = "Summary runs on", Kind = SettingKind.Radio,
                    Options = SummaryRoute.Displays(), Group = "Summary" },
                // What a summary is asked for (2.8.0, lane feature/remembrance-next; the owner's design): the built-in prompt,
                // or the user's own .txt file, its path row live only while that is chosen, and a row saying which prompt the
                // next summary gets, the file's size and never its text. "Save the built-in prompt to a file…" below writes the
                // built-in one out to start from (SummaryPrompt).
                new SettingField { Id = SummaryPrompt.ChoiceKey, Label = SummaryPrompt.ChoiceLabel, Kind = SettingKind.Radio,
                    Options = SummaryPrompt.Displays(), Group = "Summary" },
                new SettingField { Id = SummaryPrompt.FileKey, Label = SummaryPrompt.FileLabel, Kind = SettingKind.FilePath,
                    FileExtensions = new[] { "txt" }, EmptyHint = SummaryPrompt.FileEmptyHint, EnabledWhen = SummaryPrompt.OnFileOnly, Group = "Summary" },
                new SettingField { Id = SummaryPromptRowId, Label = SummaryPrompt.RowLabel, Kind = SettingKind.Info, Group = "Summary" },
                // The local engine's own card: the address and the model, greyed whole unless the local model is chosen.
                new SettingField { Id = "ollamaEndpoint", Label = "Local Ollama address", Kind = SettingKind.Text, Group = "Local Ollama",
                    CardEnabledWhen = SummaryRoute.OnLocalOnly },
                _summaryModelField,
                new SettingField { Id = "ollamaSends", Label = "Goes through Ollama", Kind = SettingKind.Info, Group = "Local Ollama" },

                // The cloud provider's card (2.2.0), greyed whole unless Cloud provider is chosen on screen, its buttons with
                // it. The provider, the base URL (blank is the provider's own; "custom" needs one), the key (a Secret: Load
                // answers only "set", blank keeps the saved one, Remove key deletes it), the model from the provider's
                // list, the last Validate, and what goes where.
                new SettingField { Id = "cloudProvider", Label = "Cloud provider", Kind = SettingKind.Enum, Options = CloudProviders.Ids(),
                    Group = SummaryRoute.CloudCardGroup, CardEnabledWhen = SummaryRoute.OnCloudOnly },
                new SettingField { Id = "cloudEndpoint", Label = "Base URL (blank = the provider's own)", Kind = SettingKind.Text,
                    Group = SummaryRoute.CloudCardGroup },
                new SettingField { Id = "cloudApiKey", Label = "API key", Kind = SettingKind.Secret, Group = SummaryRoute.CloudCardGroup },
                _cloudModelField,
                new SettingField { Id = "cloudStatus", Label = "Status", Kind = SettingKind.Info, Group = SummaryRoute.CloudCardGroup },
                new SettingField { Id = "cloudSends", Label = "Goes through it", Kind = SettingKind.Info, Group = SummaryRoute.CloudCardGroup },

                // The coding-agent CLI card, the rows in the mockup's order, then Validate and Update CLI. Always on screen, and
                // greyed whole while the summary runs locally, so nothing moves when the radio changes (R2).
                // One CLI row per CLI (N-cli-model-effort-15), gated as the signed-in rows below are: the single "CLI" row
                // described the SAVED CLI under a radio that could show the other (the third on-screen walk, screenshot 39:
                // Claude Code's version and model with Codex on screen), and nothing on it said so. Each row names its CLI and
                // carries that CLI's EnabledWhen, so the row for the CLI on screen is live and the other greyed. The first
                // also carries the card's condition, which the host reads from a card's first field alone. Refused: a "Saved
                // CLI" label on the one row, which would have said the truth and still shown the wrong CLI's model beside the
                // radio.
                new SettingField { Id = "cliNameClaude", Label = "Claude Code CLI", Kind = SettingKind.Info, Group = SummaryRoute.CardGroup,
                    CardEnabledWhen = SummaryRoute.OnCliOnly, EnabledWhen = SummaryRoute.OnClaudeCliOnly },
                new SettingField { Id = "cliNameCodex", Label = "Codex CLI", Kind = SettingKind.Info, Group = SummaryRoute.CardGroup,
                    EnabledWhen = SummaryRoute.OnCodexCliOnly },
                // One "signed in as" row per CLI, and below one "Goes through" row per CLI (2.3.0's round 2, AI Brain
                // 1.5.0's rows): Load describes the SAVED choice and cannot know the radio, so with Codex chosen and not
                // applied the card said "The transcript's text goes to Anthropic". Each row names its CLI and carries that
                // CLI's EnabledWhen, so the row for the CLI on screen is live and the other greyed, with no LoadPending or
                // ReloadOnChange cascade. The saved CLI's account is read as before; the other's is what was last read of it,
                // never a read a pane open starts, and a Validate on it reads it (CodingAgentCli.ValidateAsync).
                new SettingField { Id = "cliAccountClaude", Label = "Claude Code signed in as", Kind = SettingKind.Info, Group = SummaryRoute.CardGroup,
                    EnabledWhen = SummaryRoute.OnClaudeCliOnly },
                new SettingField { Id = "cliAccountCodex", Label = "Codex signed in as", Kind = SettingKind.Info, Group = SummaryRoute.CardGroup,
                    EnabledWhen = SummaryRoute.OnCodexCliOnly },
                // The optional sign-in token (owner request, 2026-10-07; remembrance 2.1.1), AI Brain's row: a `claude
                // setup-token` token the summaries' Claude Code calls run on instead of Claude Code's own sign-in, sealed in
                // the CLI runner's folder, never in this module's settings; Load hands back only "set", blank keeps the saved
                // one, and Remove token deletes it. Live only on Claude Code, which alone reads it.
                new SettingField { Id = "cliToken", Label = "Claude sign-in token (optional)", Kind = SettingKind.Secret, Group = SummaryRoute.CardGroup,
                    EnabledWhen = SummaryRoute.OnClaudeCliOnly },
                // The model and effort each CLI summarizes on (2.3.0), above Status because Validate tests what they show.
                _cliClaudeModelField,
                _cliClaudeEffortField,
                // The opt-in that keeps the user's own Claude Code settings files out of the summary's calls (2.7.0, lane
                // feature/cli-followups; lane feature/cli-runner-aibrain's hand-off, AI Brain's row in the same words):
                // Claude Code's alone, so live only while Claude Code is the CLI on screen, like the token row.
                new SettingField { Id = SummaryRoute.ClaudeSettingsOutKey, Label = CodingAgentCliText.LeaveOutOwnClaudeSettingsLabel, Kind = SettingKind.Bool,
                    Group = SummaryRoute.CardGroup, EnabledWhen = SummaryRoute.OnClaudeCliOnly },
                _cliCodexModelField,
                _cliCodexEffortField,
                // The most recent Validate of either CLI, naming it (round 2).
                new SettingField { Id = "cliStatus", Label = "Status", Kind = SettingKind.Info, Group = SummaryRoute.CardGroup },
                new SettingField { Id = "cliSendsClaude", Label = "Goes through Claude Code", Kind = SettingKind.Info, Group = SummaryRoute.CardGroup,
                    EnabledWhen = SummaryRoute.OnClaudeCliOnly },
                new SettingField { Id = "cliSendsCodex", Label = "Goes through Codex", Kind = SettingKind.Info, Group = SummaryRoute.CardGroup,
                    EnabledWhen = SummaryRoute.OnCodexCliOnly },

                // After the summary (2.8.0, lane feature/remembrance-next; the owner: "yes, build the ability to chain please"):
                // the follow-up that passes each summary to a second CLI (FollowUp.cs). A card of its own after the CLI card,
                // never greyed: it runs after a summary from any engine, and its button works with the switch off. Its two
                // "Goes through" rows are gated on its own radio, the CLI card's rule for a privacy row.
                new SettingField { Id = FollowUp.OnKey, Label = "Run a follow-up after each summary", Kind = SettingKind.Bool, Group = FollowUp.CardGroup },
                new SettingField { Id = FollowUp.CliKey, Label = "Follow-up runs on", Kind = SettingKind.Radio, Options = FollowUp.CliDisplays(),
                    Group = FollowUp.CardGroup },
                new SettingField { Id = FollowUp.InputKey, Label = "The follow-up reads", Kind = SettingKind.Radio,
                    Options = new[] { FollowUp.InputSummaryDisplay, FollowUp.InputBothDisplay }, Group = FollowUp.CardGroup },
                new SettingField { Id = FollowUp.PromptFileKey, Label = FollowUp.PromptFileLabel, Kind = SettingKind.FilePath,
                    FileExtensions = new[] { "txt" }, EmptyHint = SummaryPrompt.FileEmptyHint, Group = FollowUp.CardGroup },
                new SettingField { Id = FollowUpPromptRowId, Label = "Follow-up prompt", Kind = SettingKind.Info, Group = FollowUp.CardGroup },
                new SettingField { Id = "followUpSendsClaude", Label = "Goes through Claude Code", Kind = SettingKind.Info, Group = FollowUp.CardGroup,
                    EnabledWhen = FollowUp.CliKey + "=" + CodingAgents.ChoiceLabel(CodingAgentKind.Claude) },
                new SettingField { Id = "followUpSendsCodex", Label = "Goes through Codex", Kind = SettingKind.Info, Group = FollowUp.CardGroup,
                    EnabledWhen = FollowUp.CliKey + "=" + CodingAgents.ChoiceLabel(CodingAgentKind.Codex) },
                new SettingField { Id = "followUpLast", Label = "Last follow-up", Kind = SettingKind.Info, Group = FollowUp.CardGroup },

                // The three collapsible cards, last, as R2 orders them. The two setup cards start closed unless what they set up
                // is missing (OpenSetupCardsThatAreNeeded, run by Load); "Try it on a file" always does.
                _whisperSetupField,
                _ollamaSetupField,
                // A card of buttons needs a field to exist and to carry the card's flags, so its explanation is a Header (no
                // reader, nothing saved), the rule the host documents for an action-only collapsible card.
                new SettingField { Id = "tryItOnAFile", Label = "Runs on a file you already have", Kind = SettingKind.Header, Group = TryItCard,
                    Collapsible = true, StartCollapsed = true },
            };
        }

        private OptionsPane BuildOptionsPane()
        {
            return new OptionsPane
            {
                Title = "Remembrance",
                Schema = BuildOptionsPane_Schema(),
                Actions = new[]
                {
                    // NO "Browse for…" BUTTONS (R2, lane feature/layout-remembrance). "Browse for a storage folder…", "Browse for
                    // whisper-cli…" and "Browse for a model…" opened this module's own dialogs and saved the choice at once; the
                    // three fields are host 1.4.0 path fields now, whose Browse opens the host's dialog filtered the same way and
                    // puts the choice in the field as an unsaved edit that Apply saves, like any other edit. The Whisper answers
                    // that sent a stuck user to those buttons name the fields' own "…" instead (WhisperInstaller.ChooseFilesByHand).
                    //
                    // InvokeWithPendingAsync, ALONE, on every action that reads a setting this pane edits (BUG-013):
                    // the host hands it the values on screen, unapplied edits included, and OnScreen maps them as Save
                    // would. No InvokeAsync beside it: MinHostVersion is 1.4.0, so no host that loads this module
                    // would call the saved-values delegate, and a second entry point is a second thing to keep right.
                    //
                    // "Set up and check Whisper", in the mockup's order: the automatic route first, then the check, then the
                    // download pages for a stuck user (it failed, here are the files, now point the two paths at them).
                    new PaneAction { Label = "Set up Whisper for me…", Group = WhisperSetupCard, ReloadPaneAfter = true,
                        InvokeWithPendingAsync = SetUpWhisperAsync },
                    // "Refresh local models" keeps the pair on screen when both files exist and detects only to fill in
                    // a missing one; Validate, right after it, proves the pair on screen runs (2.0.0).
                    new PaneAction { Label = "Refresh local models", Group = WhisperSetupCard, ReloadPaneAfter = true,
                        InvokeWithPendingAsync = pending => Task.FromResult(RefreshWhisper(pending)) },
                    new PaneAction { Label = "Validate", Group = WhisperSetupCard, ReloadPaneAfter = false,
                        InvokeWithPendingAsync = ValidateWhisperAsync },
                    new PaneAction { Label = "Open the download pages…", Group = WhisperSetupCard, ReloadPaneAfter = false,
                        InvokeWithPendingAsync = pending => Task.FromResult(OpenWhisperDownloads(pending)) },

                    // "Set up and check Ollama", in the mockup's order: get the runtime, download a model, refresh the list, check.
                    // "Refresh local models" is AI Brain's name for the same job, and the Whisper card has a Refresh and a Validate
                    // of the same names, so a reader learns the pair once (2.0.0).
                    //
                    // The four serve the local path only. The card is greyed whole while a CLI is chosen on screen, its buttons
                    // included, and the host refuses a click there; each still refuses in words on a CLI (CliRefusal), the second
                    // line of defence, for any caller that reaches the delegate past the host.
                    new PaneAction { Label = "Get Ollama (opens the site)", Group = OllamaSetupCard, ReloadPaneAfter = false,
                        InvokeWithPendingAsync = pending => Task.FromResult(CliRefusal(pending) ?? OpenOllamaSite()) },
                    // ReloadPaneAfter, so a download that finished inside PullAnswerBound shows its selection in the
                    // Summary model dropdown at once rather than on the next open (BUG-013).
                    new PaneAction { Label = "Download that model", Group = OllamaSetupCard, ReloadPaneAfter = true,
                        InvokeWithPendingAsync = DownloadRecommendedModelAsync },
                    new PaneAction { Label = "Refresh local models", Group = OllamaSetupCard, ReloadPaneAfter = true,
                        InvokeWithPendingAsync = RefreshSummaryModelsAsync },
                    new PaneAction { Label = "Validate", Group = OllamaSetupCard, ReloadPaneAfter = false,
                        InvokeWithPendingAsync = ValidateSummaryAsync },

                    // The CLI card's two buttons act on the CLI chosen ON SCREEN, and rebuild the pane so its rows show what
                    // the press learnt (feature/cli-backend). Greyed with their card while the summary runs locally; each still
                    // answers SummaryRoute.PickACliFirst if pressed past the host.
                    new PaneAction { Label = "Validate", Group = SummaryRoute.CardGroup, ReloadPaneAfter = true,
                        InvokeWithPendingAsync = ValidateCliAsync },
                    new PaneAction { Label = "Update CLI", Group = SummaryRoute.CardGroup, ReloadPaneAfter = true,
                        InvokeWithPendingAsync = UpdateCliAsync },
                    // Deletes the saved sign-in token at once; the pane rebuilds so Signed in as says so. Live only while
                    // Claude Code is the CLI on screen, like the token row it clears (PaneAction.EnabledWhen, host 1.7.0;
                    // BACKLOG N-cli-model-effort-05, AI Brain's button the same): with Codex chosen it stayed pressable
                    // under a greyed token row. A press that reaches it anyway still deletes only the Claude Code token.
                    new PaneAction { Label = "Remove token", Group = SummaryRoute.CardGroup, ReloadPaneAfter = true,
                        EnabledWhen = SummaryRoute.OnClaudeCliOnly, InvokeWithPendingAsync = RemoveCliTokenAsync },

                    // The cloud card's three (2.2.0), all on the provider, base URL, key and model ON SCREEN, greyed with their
                    // card off the cloud and refusing in words if a press reaches them anyway. Each rebuilds the pane, which
                    // empties the key's box (the host's Secret editor; BACKLOG N-cli-token-04), so a typed key the provider
                    // accepts is saved there and then, and one it refuses is not. Only Validate PROVES a key (Codex review of
                    // lane bl/d round 2, point 1): a key Refresh used is saved unproved, and Refresh never sends a saved key no
                    // Validate has proved.
                    new PaneAction { Label = "Refresh cloud models", Group = SummaryRoute.CloudCardGroup, ReloadPaneAfter = true,
                        InvokeWithPendingAsync = RefreshCloudModelsAsync },
                    new PaneAction { Label = "Validate", Group = SummaryRoute.CloudCardGroup, ReloadPaneAfter = true,
                        InvokeWithPendingAsync = ValidateCloudAsync },
                    new PaneAction { Label = "Remove key", Group = SummaryRoute.CloudCardGroup, ReloadPaneAfter = true,
                        InvokeWithPendingAsync = RemoveCloudKeyAsync },

                    // 2.8.0 (lane feature/remembrance-next): the built-in prompt written out to start a file of one's own from,
                    // in the Summary card; and the follow-up by hand, in its card. Neither changes a setting.
                    new PaneAction { Label = SummaryPrompt.SaveLabel, Group = "Summary", ReloadPaneAfter = false,
                        InvokeWithPendingAsync = SaveBuiltInPromptAsync },
                    new PaneAction { Label = FollowUp.RunLabel, Group = FollowUp.CardGroup, ReloadPaneAfter = false,
                        InvokeWithPendingAsync = RunFollowUpOnLatestAsync },

                    // R2's "Try it on a file": Transcribe runs Whisper above, Summarize whichever engine Summary runs on.
                    new PaneAction { Label = "Transcribe a WAV file…", Group = TryItCard, ReloadPaneAfter = false,
                        InvokeWithPendingAsync = pending => Task.FromResult(TranscribeExisting(pending)) },
                    new PaneAction { Label = "Summarize a transcript…", Group = TryItCard, ReloadPaneAfter = false,
                        InvokeWithPendingAsync = pending => Task.FromResult(SummarizeExisting(pending)) },

                    // 2.6.0: put the time first in the names of recordings made before. Rebuilds the pane, so the Older
                    // recordings line above it says what is left.
                    new PaneAction { Label = RenameOlderLabel, Group = "Storage", ReloadPaneAfter = true,
                        InvokeWithPendingAsync = RenameOlderAsync },
                    // Live captions (lane bl/f): one read now, nothing saved, the answer in words.
                    new PaneAction { Label = CheckCaptionsLabel, Group = "Sources", ReloadPaneAfter = false,
                        InvokeWithPendingAsync = CheckCaptionsNowAsync },
                },
                // RefreshDynamicOptions runs HERE, not in the initialiser below, because Load is the
                // only thing the host promises to call before it reads Schema on every build.
                Load = () =>
                {
                    AutoDetectWhisperOnce();
                    AutoDiscoverModelsOnce();
                    RefreshDynamicOptions();
                    OpenSetupCardsThatAreNeeded();   // after RefreshDynamicOptions: it reads the summary model's options
                    RefreshStorageHint();
                    var shown = new Dictionary<string, string>
                {
                    ["sysEnabled"] = _settings.GetBool("sysEnabled", true) ? "true" : "false",
                    ["sysDevice"] = DeviceValue(_settings.Get("sysDevice", ""), _sysDeviceField.Options),
                    ["micEnabled"] = _settings.GetBool("micEnabled", true) ? "true" : "false",
                    ["micDevice"] = DeviceValue(_settings.Get("micDevice", ""), _micDeviceField.Options),
                    [CaptionsOnKey] = _settings.GetBool(CaptionsOnKey, false) ? "true" : "false",
                    [CaptionDelayKey] = CaptionDelaySeconds().ToString(CultureInfo.InvariantCulture),
                    [CaptionStaleKey] = CaptionStaleSeconds().ToString(CultureInfo.InvariantCulture),
                    [CaptionsRowId] = CaptionsRowLine(),
                    ["recordHotkey"] = _settings.Get("recordHotkey", DefaultRecordHotkey),
                    ["snapshotHotkey"] = _settings.Get("snapshotHotkey", DefaultSnapshotHotkey),
                    // The Meetings card (2.4.0).
                    [MeetingEndMode.SettingKey] = MeetingEndMode.ToDisplay(CurrentMeetingEndMode()),
                    [LongestRecordingKey] = LongestRecordingHours().ToString(CultureInfo.InvariantCulture),
                    [OfferToRecordKey] = _settings.GetBool(OfferToRecordKey, false) ? "true" : "false",
                    [AcceptJoinRecordKey] = _settings.GetBool(AcceptJoinRecordKey, true) ? "true" : "false",
                    ["meetingApps"] = MeetingAppsLine(),
                    ["storageLocation"] = _settings.Get("storageLocation", ""),
                    [OlderRecordingsKey] = OlderRecordingsLine(),
                    [FolderLayout.SettingKey] = FolderLayout.ToDisplay(CurrentFolderLayout()),
                    ["whisperExe"] = _settings.Get("whisperExe", ""),
                    ["whisperModel"] = _settings.Get("whisperModel", ""),
                    ["whisperModelChoice"] = ModelChoiceDisplay(),
                    ["summaryOn"] = _settings.GetBool("summaryOn", false) ? "true" : "false",
                    ["ollamaEndpoint"] = _settings.Get("ollamaEndpoint", OllamaSummarizer.DefaultEndpoint),
                    ["summaryModel"] = SummaryModelValue(),
                    ["recommendedModel"] = OllamaSummarizer.RecommendedDisplayFor(
                        _settings.Get("recommendedModel", OllamaSummarizer.DefaultRecommendedId)),
                    ["status"] = StatusLine(),
                    [SummaryRoute.SettingKey] = SummaryRoute.ToDisplay(_settings.Get(SummaryRoute.SettingKey, SummaryRoute.LocalId)),
                    ["cliNameClaude"] = CliNameLine(CodingAgentKind.Claude, SavedSummaryCli()),
                    ["cliNameCodex"] = CliNameLine(CodingAgentKind.Codex, SavedSummaryCli()),
                    ["cliAccountClaude"] = CliAccountLine(CodingAgentKind.Claude, SavedSummaryCli()),
                    ["cliAccountCodex"] = CliAccountLine(CodingAgentKind.Codex, SavedSummaryCli()),
                    ["cliToken"] = SavedTokenHint(),
                    // The four model and effort rows (2.3.0) by their labels, each one RefreshDynamicOptions just made an
                    // option (Codex's registered by that rebuild).
                    [SummaryRoute.ClaudeModelKey] = SummaryRoute.ClaudeModelLabel(SummaryRoute.ModelFor(_settings, CodingAgentKind.Claude)),
                    [SummaryRoute.ClaudeEffortKey] = SummaryRoute.EffortLabel(SummaryRoute.EffortFor(_settings, CodingAgentKind.Claude)),
                    [SummaryRoute.CodexModelKey] = CodexModelLabel(SummaryRoute.ModelFor(_settings, CodingAgentKind.Codex)),
                    [SummaryRoute.CodexEffortKey] = SummaryRoute.EffortLabel(SummaryRoute.EffortFor(_settings, CodingAgentKind.Codex)),
                    ["cliStatus"] = CliStatusLine(),
                    // The opt-in (2.7.0, lane feature/cli-followups), and the Claude Code row's sentence for it while it is
                    // saved on.
                    [SummaryRoute.ClaudeSettingsOutKey] = SummaryRoute.LeavesOutOwnClaudeSettings(_settings) ? "true" : "false",
                    ["cliSendsClaude"] = SummaryRoute.SendsLine(CodingAgentKind.Claude, SummaryRoute.LeavesOutOwnClaudeSettings(_settings)),
                    ["ollamaSends"] = "The configured Ollama server receives the transcript text. " + SummaryRoute.SpeakerDisclosure,
                    ["cliSendsCodex"] = SummaryRoute.SendsLine(CodingAgentKind.Codex, false),
                    // The cloud card (2.2.0): the key's presence, never the key.
                    ["cloudProvider"] = SavedCloudProvider(),
                    ["cloudEndpoint"] = _settings.Get("cloudEndpoint", ""),
                    ["cloudApiKey"] = SavedCloudKeyHint(),
                    ["cloudModel"] = CloudModelValue(),
                    ["cloudStatus"] = _lastCloudValidation ?? (SavedKeyUnchecked() ? KeyUncheckedStatus : "Not validated yet. Press Validate."),
                    ["cloudSends"] = SummaryRoute.CloudSendsLine(CloudProviders.HostOf(
                        CloudProviders.EffectiveUrl(SavedCloudProvider(), _settings.Get("cloudEndpoint", "")))),
                    ["tryItOnAFile"] = "Transcribe uses Whisper above; Summarize uses whichever engine Summary runs on.",
                    // 2.8.0: what a summary is asked for, and the follow-up card.
                    [SummaryPrompt.ChoiceKey] = SummaryPrompt.UsesFile(_settings) ? SummaryPrompt.FileDisplay : SummaryPrompt.BuiltInDisplay,
                    [SummaryPrompt.FileKey] = SummaryPrompt.FileOf(_settings),
                    [SummaryPromptRowId] = SummaryPrompt.InfoLine(_settings),
                    [FollowUp.OnKey] = FollowUp.IsOn(_settings) ? "true" : "false",
                    [FollowUp.CliKey] = CodingAgents.ChoiceLabel(FollowUp.AgentOf(_settings)),
                    [FollowUp.InputKey] = FollowUp.ReadsTranscript(_settings) ? FollowUp.InputBothDisplay : FollowUp.InputSummaryDisplay,
                    [FollowUp.PromptFileKey] = FollowUp.PromptFileOf(_settings),
                    [FollowUpPromptRowId] = FollowUp.PromptLine(FollowUp.PromptFileOf(_settings)),
                    ["followUpSendsClaude"] = FollowUp.SendsLine(CodingAgentKind.Claude, FollowUpChoicePhrase(CodingAgentKind.Claude)),
                    ["followUpSendsCodex"] = FollowUp.SendsLine(CodingAgentKind.Codex, FollowUpChoicePhrase(CodingAgentKind.Codex)),
                    ["followUpLast"] = _lastFollowUp ?? "None yet this session.",
                    };
                    // The baseline Save compares with, and the record of background writes, kept across the host's live
                    // refresh (RecordWhatLoadShowed; N-cli-model-effort-07).
                    RecordWhatLoadShowed(shown);
                    return shown;
                },
                Save = values =>
                {
                    // A field is written, through the one mapping the actions share, only when its value on screen
                    // differs from what Load showed (N-cli-model-effort-11: an untouched Apply wrote "cloudProvider":
                    // "openai" and "recommendedModel": "gemma4:12b", defaults nobody chose), and never a field this
                    // module wrote in the background since the pane loaded that the user left alone (BUG-013;
                    // BackgroundWritesToKeep says which and why). The summary model is the exception
                    // (StoredEvenWhenUntouched): the dropdown preselects a model when none is saved (1.0.5) and the stop
                    // path reads only the saved one, so an untouched Apply stores it, as it always has. The register's
                    // feature/remembrance-2 entry refused the diff for every field for that reason; the
                    // feature/remembrance-backlog entry records this narrower form.
                    //
                    // A STORAGE LOCATION THAT IS NOT A FULL PATH refuses the whole Apply, before anything is written or
                    // sealed (N-followups-02, lane feature/followups2): "Recordings" or "C:Recordings" was saved as typed and
                    // resolved against the process's current directory at every capture and purge. Refused, never
                    // resolved: the Status line at the top of this pane says why (the host's dialog says only that the
                    // settings could not be saved), and the box keeps what was typed, so it can be corrected and applied.
                    // The log line names no folder, the delete-logging rule's. Blank is still the default folder.
                    _applyRefusal = null;
                    string typedRoot;
                    if (values != null && values.TryGetValue("storageLocation", out typedRoot) &&
                        !string.IsNullOrWhiteSpace(typedRoot) && !CaptureStore.IsFullFolder(typedRoot))
                    {
                        _applyRefusal = CaptureStore.RelativeRootReason;
                        Log("storage location not applied: it is not a full path");
                        NotifyInfoChanged();
                        return false;
                    }
                    // The Claude sign-in token FIRST, before any setting is written (2.1.1): one that is not a token, or
                    // cannot be sealed, refuses the whole Apply, the reason in the log, which never carries the token. It is
                    // not one of PaneFieldIds, so it never reaches the settings file; the runner seals it in its own folder.
                    string typedToken;
                    if (values != null && values.TryGetValue("cliToken", out typedToken) && !string.IsNullOrEmpty(typedToken))
                    {
                        CodingAgentCli cli = _cli;
                        string tokenError = "the module has no CLI runner";
                        if (cli == null || !cli.TrySetClaudeToken(typedToken, out tokenError))
                        {
                            Log("sign-in token not stored: " + tokenError);
                            // And on the Status line, as the storage refusal above is (BACKLOG N-audit-20261029-05): the host's
                            // dialog says only that the settings could not be saved, and the reason ("That is an Anthropic API
                            // key...", "not allowed the shared Claude Code sign-in...") was in the log alone. The runner's
                            // reasons never carry the token.
                            _applyRefusal = tokenError;
                            NotifyInfoChanged();
                            return false;
                        }
                    }
                    // The cloud API key on the same terms (2.2.0): sealed in its own file before any setting is written, and
                    // one that cannot be a key, or cannot be sealed, refuses the whole Apply with the reason in the log,
                    // which never carries the key.
                    string typedKey;
                    if (values != null && values.TryGetValue("cloudApiKey", out typedKey) && IsTypedCloudKey(typedKey) && !IsSavedKey(typedKey))
                    {
                        // A NEW key is sealed unproved, which clears the old key's proof with it (N-audit-1106-278, R2): it goes
                        // to no summary until a press proves it. The same key typed again changes nothing, its proof included.
                        string keyError = "the module has no key store";
                        if (_cloudKeys == null || !_cloudKeys.TrySet(typedKey, out keyError))
                        {
                            Log("cloud api key not stored: " + keyError);
                            // And on the Status line, as a refused sign-in token is (BACKLOG N-audit-runner-01): the host's
                            // dialog says only that the settings could not be saved. CloudKeyStore's reasons never carry the key.
                            _applyRefusal = keyError;
                            NotifyInfoChanged();
                            return false;
                        }
                        Log("cloud: api key saved");
                    }
                    string rootBefore = StorageRoot();
                    ApplyPaneValues(_settings, values, BackgroundWritesToKeep(values), _loadedValues);
                    NoteStorageMove(rootBefore);   // N-remembrance-delete-logging-06: the purge keeps covering the folder left
                    ForgetValidationsOfReplacedChoices();
                    bool ok = _settings.Save();
                    if (ok) AppliedAsShown(values);
                    RegisterHotkeys();   // a changed combo takes effect without a restart
                    PublishRecorderReady(_recording);   // the Join & record switch reaches Reminder now (2.5.0)
                    ApplyCaptionsSwitch();   // during a recording too: off stops reading at once (lane bl/f)
                    return ok;
                },
            };
        }

        private const string SummaryPromptRowId = "summaryPromptShown";
        private const string FollowUpPromptRowId = "followUpPromptShown";

        /// <summary>"Codex CLI, its automatic pick at low effort": the model and effort the CLI card saves for
        /// <paramref name="agent"/>, which a follow-up on it runs on.</summary>
        private string FollowUpChoicePhrase(CodingAgentKind agent)
        {
            return CodingAgents.ChoiceLabel(agent) + ", " + CliChoicePhrase(agent, _cli == null ? null : _cli.KeptDetails(agent));
        }

        private string StatusLine()
        {
            string root = StorageRoot();
            bool whisper = WhisperConfigured();
            int outs = Math.Max(0, AudioDevices.RenderDevices().Count - 1);   // minus the "System default" entry
            int mics = Math.Max(0, AudioDevices.CaptureDevices().Count - 1);
            string summary;
            CodingAgentKind statusCli = SavedSummaryCli();
            if (!_settings.GetBool("summaryOn", false)) summary = "off";
            // The engine in use, the CLI by name (feature/cli-backend): "on (Claude Code CLI)" beside the local "on (qwen3:8b)",
            // and the cloud with its model (2.2.0): "on (Cloud provider: gpt-5-mini)". On a CLI since 2.3.0 also the model
            // and effort chosen, and the model that last answered once one has (lane feature/cli-model-effort): "on Claude
            // Code CLI, sonnet at medium effort, last answered on claude-sonnet-5-5". With no parentheses round it since round
            // 3: what last answered carries its notes in a pair of its own ("(that call asked for haiku at low effort)"), and
            // the pair round the whole ended the line in a doubled "))" on the second on-screen walk; the automatic pick's
            // slug would have nested a third. The local and cloud shapes keep theirs, which hold one value.
            else if (SummaryRoute.IsCloud(_settings.Get(SummaryRoute.SettingKey, SummaryRoute.LocalId)))
            {
                string cloudModel = _settings.Get("cloudModel", "").Trim();
                summary = "on (" + SummaryRoute.CloudDisplay + ": " + (cloudModel.Length > 0 ? cloudModel : "no model picked") + ")";
            }
            else if (statusCli != CodingAgentKind.None)
                summary = "on " + CodingAgents.ChoiceLabel(statusCli) + ", " + CliChoicePhrase(statusCli, _cli == null ? null : _cli.KeptDetails(statusCli)) +
                          LastAnsweredPhrase(statusCli, true);
            else if (string.IsNullOrWhiteSpace(_settings.Get("summaryModel", ""))) summary = "on but no model picked";
            else summary = "on (" + _settings.Get("summaryModel", "") + ")";

            string s = _lastStatus + (_applyRefusal == null ? "" : "  |  ✗ Not applied: " + _applyRefusal)
                + "  |  devices: " + outs + " output, " + mics + " mic"
                + "  |  storage: " + (root == null ? "✗ none. " + CaptureStore.NoDefaultRootReason : root + StorageNote(root))
                + "  |  Whisper: " + (whisper ? "configured" : "not set up — use \"Set up Whisper for me…\"")
                + "  |  summary: " + summary;
            // 2.4.0: the storage folder inside OneDrive (recordings upload; deleted audio waits in its recycle bin), and a
            // track of this recording, or the last, that stopped saving.
            s += CaptionsStatusSegment();   // only while the captions switch is on (lane bl/f)
            s += MeetingStatusWarnings(root);
            // Recordings with audio and no transcript, and when the purge reaches the oldest (N-audit-1106-038).
            string untranscribed = _untranscribedWarning;
            if (untranscribed != null) s += "  |  ⚠ " + untranscribed;
            if (System.Windows.Forms.SystemInformation.TerminalServerSession)
                s += "  |  ⚠ Remote Desktop session: the machine's real mic and speakers are not presented here, so recording won't work. Run on the machine's own console. (The device lists refresh every time this pane opens, so reopening it on the console is enough; no restart needed.)";
            else if (mics == 0)
                s += "  |  ⚠ no microphone detected.";
            return s;
        }

        /// <summary>Whether the SAVED Whisper pair is on disk: what the Status line calls "configured", and what keeps
        /// "Set up and check Whisper" closed when the pane opens.</summary>
        private bool WhisperConfigured()
        {
            return System.IO.File.Exists(_settings.Get("whisperExe", "")) && System.IO.File.Exists(_settings.Get("whisperModel", ""));
        }

        /// <summary>
        /// Whether a summary is meant to run on the local Ollama and has no model to run on: the summary is on, it runs on
        /// Local Ollama, and the dropdown has nothing to offer but the no-models placeholder (nothing saved and nothing
        /// discovered). That is "no Ollama model" in the approved mockup's note, read from what is already known, so a pane
        /// open asks Ollama nothing new. A summary that is off, or on a CLI, needs no local model, so it opens nothing.
        /// </summary>
        private bool NeedsLocalModel()
        {
            if (!_settings.GetBool("summaryOn", false) ||
                !SummaryRoute.IsLocal(_settings.Get(SummaryRoute.SettingKey, SummaryRoute.LocalId))) return false;
            string shown = SummaryModelValue();
            return shown.Length == 0 || shown == NoModelsPlaceholder;
        }

        /// <summary>
        /// R2's two setup cards start CLOSED, and each opens itself when the pane opens with what it sets up missing, so a
        /// first run still meets "Set up Whisper for me…" without hunting (the mockup's note, lane feature/layout-remembrance):
        /// "Set up and check Whisper" while the saved pair is not on disk, "Set up and check Ollama" while a local summary
        /// has no model. Run by Load on every build, because the host reads StartCollapsed from the schema each time; while
        /// the pane stays up the host keeps whatever the card is showing across its rebuilds, so a card the user opened, or
        /// one an action just filled in, does not snap shut.
        /// </summary>
        private void OpenSetupCardsThatAreNeeded()
        {
            if (_whisperSetupField != null) _whisperSetupField.StartCollapsed = WhisperConfigured();
            if (_ollamaSetupField != null) _ollamaSetupField.StartCollapsed = !NeedsLocalModel();
        }

        // Transcribe an existing WAV the user picks (e.g. a kept recording, or one made before Whisper was set
        // up). Writes <name>.transcript.txt beside it. Runs Whisper on a background task so the pane stays live.
        // The paths ON SCREEN (BUG-013): a path typed or browsed but not applied is the one the user means.
        private string TranscribeExisting(IReadOnlyDictionary<string, string> pending)
        {
            IModuleSettings shown = OnScreenSettings(pending);
            string whisperExe = shown.Get("whisperExe", "");
            string model = shown.Get("whisperModel", "");
            if (!System.IO.File.Exists(whisperExe) || !System.IO.File.Exists(model))
                return "✗ Set the whisper-cli path and a model first.";
            try
            {
                // The host's picker, as "Summarize a transcript…" uses (N-audit-1106-282): this opened a WinForms
                // OpenFileDialog of its own, which no self-test can press, so the busy span, the output path and the
                // stub rules of this press were never run by one. The host's dialog offers "All files" beside the
                // filter, as the old one did, and checks the file exists.
                {
                    IReadOnlyList<string> picked = _host.PickFilesToOpen("Choose a WAV recording to transcribe", "WAV audio", new[] { "wav" });
                    if (picked == null || picked.Count == 0) return "Unchanged.";
                    string wav = picked[0];
                    string transcript = System.IO.Path.Combine(
                        System.IO.Path.GetDirectoryName(wav),
                        System.IO.Path.GetFileNameWithoutExtension(wav) + ".transcript.txt");
                    string name = System.IO.Path.GetFileNameWithoutExtension(wav);
                    TimeSpan captionDelay = TimeSpan.FromSeconds(CaptionDelaySeconds());
                    TimeSpan staleCaptions = TimeSpan.FromSeconds(CaptionStaleSeconds());
                    // remembrance.busy (2.0.0): up synchronously on this UI thread, cleared in the finally.
                    BusySpan busy = Busy(BusyTranscribing);
                    string scanRoot = UntranscribedRoot();   // read here, with the settings, on this UI thread
                    List<string> scanEarlier = UntranscribedEarlierRoots(scanRoot);   // and the purge's other folders (N-cxr-w2-02)
                    Task.Run(() =>
                    {
                        try
                        {
                            bool did;
                            // No start time: this is a file the user picked, and its own start is not in it
                            // (RA-166); the header says so rather than printing the clock.
                            string text = Transcriber.RebuildCaptionTranscript(wav, transcript, whisperExe, model, name, captionDelay, staleCaptions, out did)
                                ?? TranscribeWav(wav, transcript, whisperExe, model, name, null, null, out did);
                            // A failure names its reason here (N-audit-1106-040): when the WAV already had a transcript
                            // beside it, Transcribe leaves that file alone rather than trade it for a stub, so the
                            // reason is in no file at all, and the Status line says the earlier transcript is kept. What
                            // is on disk afterwards decides that, not a guess made before the run.
                            string reason = did ? null : Transcriber.PendingReason(text);
                            bool kept = !did && Transcriber.HoldsTranscript(transcript);
                            FinishTryIt(did ? "Transcribed: " + name
                                    : "Transcription failed" + (kept ? ", the earlier transcript is kept" : "") +
                                      (string.IsNullOrEmpty(reason) ? "" : " (" + reason + ")") + ": " + name,
                                did ? "Transcript ready." : "Transcription failed.");
                            // The recording may have been one the Status line counted as untranscribed (N-audit-1106-038).
                            ScanUntranscribed(scanRoot, scanEarlier, NextUntranscribedGeneration());
                        }
                        catch (Exception ex) { try { _host.Log(Id, "manual transcribe failed: " + ex.Message); } catch { } }
                        finally { busy.Dispose(); }
                    });
                    return "Transcribing " + name + "…";
                }
            }
            catch (Exception ex) { return "✗ " + ex.Message; }
        }

        // --- whisper setup ---------------------------------------------------------------------------

        private string ModelChoiceDisplay()
        {
            string id = WhisperInstaller.ResolveModelId(_settings.Get("whisperModelChoice", WhisperInstaller.DefaultModelId));
            WhisperInstaller.ModelChoice choice = WhisperInstaller.Models
                .FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
            return choice != null ? choice.Display : WhisperInstaller.Models[1].Display;
        }

        private static string ModelIdFromDisplay(string display)
        {
            string value = (display ?? "").Trim();
            WhisperInstaller.ModelChoice choice = WhisperInstaller.Models
                .FirstOrDefault(m => string.Equals(m.Display, value, StringComparison.OrdinalIgnoreCase));
            return choice != null ? choice.Id : WhisperInstaller.ResolveModelId(value);
        }

        /// <summary>
        /// "Refresh local models" in "Set up and check Whisper" (2.0.0, once "Find an installed Whisper"). The pair ON
        /// SCREEN decides, through <see cref="WhisperInstaller.PlanRefresh"/>: when its two files exist they are kept,
        /// nothing is written (Apply does that), and the answer names any other model detection found, so the user
        /// can Browse to it. Only when either file is missing does it detect, and then it adopts the whole detected
        /// pair through AdoptWhisperPaths, which answers honestly on a failed save. Nothing to adopt names the file
        /// that is missing. Detection is cheap and offline, the roots WhisperProbeRoots gives.
        /// </summary>
        private string RefreshWhisper(IReadOnlyDictionary<string, string> pending)
        {
            try
            {
                IModuleSettings shown = OnScreenSettings(pending);
                string exe = shown.Get("whisperExe", "").Trim();
                string model = shown.Get("whisperModel", "").Trim();
                bool exeExists = exe.Length > 0 && System.IO.File.Exists(exe);
                bool modelExists = model.Length > 0 && System.IO.File.Exists(model);
                IReadOnlyList<string> roots = WhisperProbeRoots(DataDirectory());
                string foundExe = null, foundModel = null;
                bool detected = !(exeExists && modelExists) && WhisperInstaller.TryDetectIn(roots, out foundExe, out foundModel);
                switch (WhisperInstaller.PlanRefresh(exeExists, modelExists, detected))
                {
                    case WhisperInstaller.RefreshStep.KeepOnScreen:
                        return "✓ using " + System.IO.Path.GetFileName(exe) + " + " + System.IO.Path.GetFileName(model)
                             + AlsoFound(roots, model);
                    case WhisperInstaller.RefreshStep.AdoptDetected:
                        return AdoptWhisperPaths(foundExe, foundModel,
                            "✓ found " + System.IO.Path.GetFileName(foundExe) + " + " + System.IO.Path.GetFileName(foundModel));
                    default:
                        return "✗ " + WhatIsMissing(exe, exeExists, model, modelExists) +
                               ", and no other Whisper was found. Use \"Set up Whisper for me…\" to fetch it.";
                }
            }
            catch (Exception ex) { return "✗ " + ex.Message; }
        }

        /// <summary>"; also found: ..." naming the models detection finds other than <paramref name="model"/>, full
        /// paths so the user can Browse to one, at most four; "" when there are none.</summary>
        private static string AlsoFound(IEnumerable<string> roots, string model)
        {
            string chosen = "";
            try { chosen = System.IO.Path.GetFullPath(model); } catch { }
            List<string> others = WhisperInstaller.FindModels(roots)
                .Where(m => !string.Equals(m, chosen, StringComparison.OrdinalIgnoreCase)).Take(4).ToList();
            return others.Count > 0 ? "; also found: " + string.Join(", ", others) : "";
        }

        /// <summary>Which of the two files on screen is missing, said the way the Validate says it.</summary>
        private static string WhatIsMissing(string exe, bool exeExists, string model, bool modelExists)
        {
            var missing = new List<string>();
            if (!exeExists) missing.Add(exe.Length == 0 ? "the whisper-cli path is empty" : "whisper-cli is not at " + exe);
            if (!modelExists) missing.Add(model.Length == 0 ? "the model path is empty" : "the model file is not at " + model);
            string said = string.Join(" and ", missing);
            return said.StartsWith("the ", StringComparison.Ordinal) ? "T" + said.Substring(1) : said;
        }

        /// <summary>
        /// "Validate" in "Set up and check Whisper" (2.0.0): does the pair ON SCREEN run? In order: (1) whisper-cli
        /// exists; (2) the model file exists and passes detection's size rule for a real ggml model
        /// (WhisperInstaller.MinimumGgmlBytes); (3) a 2-second test transcription through WhisperInstaller.TryVerify
        /// (the CheckWhisperRun seam), which judges by exit code 0 alone and keeps its five-minute cap. One answer
        /// that names the step that failed, or "✓ whisper-cli ran &lt;model&gt; on a 2-second test clip in N.N s". It
        /// neither writes nor clears the install's check-failed.txt: that marker records the install check's verdict,
        /// and this button checks whatever pair is on screen. Off the UI thread and one at a time, the pull's shape.
        /// </summary>
        private Task<string> ValidateWhisperAsync(IReadOnlyDictionary<string, string> pending)
        {
            IModuleSettings shown = OnScreenSettings(pending);
            string exe = shown.Get("whisperExe", "").Trim();
            string model = shown.Get("whisperModel", "").Trim();
            if (Interlocked.CompareExchange(ref _whisperCheckInFlight, 1, 0) != 0)
                return Task.FromResult("⚠ Whisper is already being checked; wait for that answer.");
            return Task.Run(() => CheckWhisperOnce(exe, model));
        }

        private string CheckWhisperOnce(string exe, string model)
        {
            try { return CheckWhisperSetUp(exe, model); }
            catch (Exception ex) { return "✗ " + ex.Message; }
            finally { Interlocked.Exchange(ref _whisperCheckInFlight, 0); }
        }

        private string CheckWhisperSetUp(string exe, string model)
        {
            // Each answer names a way out the pane still has: "Refresh local models" beside this button, or the "…" inside the
            // path field itself, which replaced the "Browse for whisper-cli…" and "Browse for a model…" buttons (R2, lane
            // feature/layout-remembrance).
            if (exe.Length == 0)
                return "✗ The whisper-cli path is empty. Use \"Refresh local models\", or the \"…\" button on the whisper-cli path.";
            if (!System.IO.File.Exists(exe))
                return "✗ whisper-cli is not at " + exe + ". Use \"Refresh local models\", or the \"…\" button on the whisper-cli path.";
            if (model.Length == 0)
                return "✗ The model path is empty. Use \"Refresh local models\", or the \"…\" button on the Whisper model file.";
            if (!System.IO.File.Exists(model))
                return "✗ The model file is not at " + model + ". Use \"Refresh local models\", or the \"…\" button on the Whisper model file.";
            long bytes = new System.IO.FileInfo(model).Length;
            if (bytes <= WhisperInstaller.MinimumGgmlBytes)
                return "✗ " + System.IO.Path.GetFileName(model) + " is " +
                       (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) +
                       " MB, too small to be a Whisper model (a real ggml model is over 10 MB). It may be a partial" +
                       " download: use \"Set up Whisper for me…\", or the \"…\" button on the Whisper model file.";
            var stopwatch = Stopwatch.StartNew();
            string failure;
            // remembrance.busy for the run alone (2.0.0): steps 1 and 2 load nothing, so a refusal there never
            // raises the flag. This is a pool thread, so the publish is posted the PersistOnUi way.
            using (Busy(BusyValidating))
                failure = CheckWhisperRun(exe, model, WhisperCheckClipSamples);
            stopwatch.Stop();
            if (failure != null) return "✗ whisper-cli did not run the 2-second test clip: " + failure;
            return "✓ whisper-cli ran " + System.IO.Path.GetFileName(model) + " on a 2-second test clip in " +
                   stopwatch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s";
        }

        /// <summary>Set the two Whisper paths and save them, answering <paramref name="success"/> only when the
        /// write landed; a failed write answers with what TrySaveSettings says instead of a tick (RA-157). The
        /// one path RefreshWhisper and SetUpWhisperAsync both adopt through, and the one the self-test drives.</summary>
        private string AdoptWhisperPaths(string exe, string model, string success)
        {
            _settings.Set("whisperExe", exe ?? "");
            _settings.Set("whisperModel", model ?? "");
            string notPersisted;
            if (!TrySaveSettings("the Whisper paths", out notPersisted))
            {
                _lastStatus = notPersisted;
                return notPersisted;
            }
            _lastStatus = "Whisper found.";
            return success;
        }

        /// <summary>
        /// One-click setup: adopt an existing install if there is one, else fetch the CLI and the chosen model
        /// from upstream into this module's own storage and prove the pair actually runs.
        /// </summary>
        private async Task<string> SetUpWhisperAsync(IReadOnlyDictionary<string, string> pending)
        {
            try
            {
                // The model ON SCREEN (BUG-013): its dropdown is labelled as the one this button uses.
                string modelId = WhisperInstaller.ResolveModelId(
                    OnScreenSettings(pending).Get("whisperModelChoice", WhisperInstaller.DefaultModelId));
                string exe, model;
                bool detected = WhisperInstaller.TryDetect(DataDirectory(), out exe, out model);
                // The dropdown is "used by Set up Whisper for me", so a detected pair whose model is not the
                // one chosen fetches the chosen model beside the module's install and keeps the detected exe;
                // only a detected pair that already carries the choice is "already installed" (RA-158).
                WhisperInstaller.SetupStep step = WhisperInstaller.PlanSetup(detected, model, modelId);
                if (step == WhisperInstaller.SetupStep.AdoptDetected)
                {
                    return AdoptWhisperPaths(exe, model,
                        "✓ already installed: " + System.IO.Path.GetFileName(exe) + " + " + System.IO.Path.GetFileName(model));
                }

                string root = WhisperInstaller.InstallRoot(DataDirectory());
                _lastStatus = "Setting up Whisper…";

                // Progress lands on the module status line rather than the pane: a PaneAction reports once,
                // when it returns, so a multi-hundred-megabyte download would otherwise look hung.
                // The module's own token, cancelled at Shutdown, rather than None: with None an install still
                // running when the app closed had nothing to stop it (F184).
                CancellationTokenSource installCts = _installCts;
                CancellationToken token = installCts != null ? installCts.Token : CancellationToken.None;
                WhisperInstaller.InstallResult result = await WhisperInstaller
                    .InstallAsync(root, modelId, p => { _lastStatus = "Whisper setup: " + p; }, token,
                        step == WhisperInstaller.SetupStep.FetchChosenModel ? exe : null)
                    .ConfigureAwait(true);

                if (!result.Ok)
                {
                    _lastStatus = "Whisper setup failed.";
                    try { _host.Log(Id, "whisper setup failed: " + result.Message); } catch { }
                    return "✗ " + result.Message;
                }

                string adopted = AdoptWhisperPaths(result.ExePath, result.ModelPath,
                    "✓ " + result.Message + " Model: " + System.IO.Path.GetFileName(result.ModelPath)
                    + (step == WhisperInstaller.SetupStep.FetchChosenModel
                        ? " (replacing " + System.IO.Path.GetFileName(model) + " in the settings; that file is untouched)"
                        : ""));
                if (adopted.StartsWith("✓", StringComparison.Ordinal)) _lastStatus = "Whisper is ready.";
                return adopted;
            }
            catch (Exception ex)
            {
                _lastStatus = "Whisper setup failed.";
                return "✗ " + ex.Message;
            }
        }

        private string DataDirectory()
        {
            try { return _storage != null ? _storage.DataDirectory : null; }
            catch { return null; }
        }

        // --- summary ---------------------------------------------------------------------------------

        /// <summary>
        /// Options for the summary-model dropdown: whatever the last "Refresh local models" discovered,
        /// UNIONED with the currently-saved model. That union is load-bearing, not cosmetic: the host renders
        /// a closed dropdown, so a saved model missing from the list would be silently blanked the next time
        /// the pane was applied (the same invariant AiBrain's model pickers rely on).
        /// </summary>
        private string[] SummaryModelOptions()
        {
            var options = new List<string>();
            string cached = _settings.Get("summaryModelsCache", "");
            foreach (string name in cached.Split('|'))
                if (!string.IsNullOrWhiteSpace(name)) options.Add(name.Trim());

            string saved = _settings.Get("summaryModel", "");
            if (!string.IsNullOrWhiteSpace(saved) && !options.Any(o => string.Equals(o, saved, StringComparison.OrdinalIgnoreCase)))
                options.Insert(0, saved.Trim());

            if (options.Count == 0) options.Add(NoModelsPlaceholder);
            return options.ToArray();
        }

        private async Task<string> RefreshSummaryModelsAsync(IReadOnlyDictionary<string, string> pending)
        {
            string refusal = CliRefusal(pending);   // a local-only button: its card greys on a CLI, and this refuses past the host
            if (refusal != null) return refusal;
            // The address ON SCREEN (BUG-013), through the ListModels seam like every other read of /api/tags.
            IModuleSettings shown = OnScreenSettings(pending);
            string endpoint = shown.Get("ollamaEndpoint", OllamaSummarizer.DefaultEndpoint);
            try
            {
                IReadOnlyList<string> models = await ListModels(endpoint, CancellationToken.None).ConfigureAwait(true);
                if (models == null || models.Count == 0)
                {
                    return "✗ No generation-capable model answered at " + OllamaSummarizer.NormalizeEndpoint(endpoint) +
                           ". Is Ollama running, and has it a non-embedding model pulled?";
                }
                _settings.Set("summaryModelsCache", string.Join("|", models));
                // A first model is chosen only when NOTHING is picked on screen; a pick the user has not applied
                // yet is theirs, and the rebuild puts it back over the dropdown.
                if (string.IsNullOrWhiteSpace(shown.Get("summaryModel", ""))) _settings.Set("summaryModel", models[0]);
                string notPersisted;
                if (!TrySaveSettings("the discovered model list", out notPersisted)) return notPersisted;
                return "✓ found " + models.Count + ": " + string.Join(", ", models.Take(6));
            }
            catch (Exception ex) { return "✗ " + ex.Message; }
        }

        /// <summary>
        /// Pull the chosen model into the local Ollama.
        ///
        /// A DOWNLOAD, not inference: /api/pull moves bytes to disk and loads nothing onto the GPU,
        /// so this costs no VRAM and cannot evict whatever the user is running. It does cost
        /// gigabytes, which is why the size is on the dropdown label the user picked from rather
        /// than buried in a confirmation nobody reads.
        ///
        /// Reachability is checked FIRST and separately, because "no Ollama installed" and "Ollama
        /// running, no model" need opposite advice and the pull would report them identically.
        ///
        /// THE MODEL AND THE ADDRESS ON SCREEN, AND AN ANSWER IN THE PANE (BUG-013). This read the saved
        /// recommendedModel and endpoint, so a model picked in the dropdown but not applied was never the one
        /// fetched; and it returned "Downloading ... in the background" at once, with the outcome going to a
        /// Status line an open pane never redraws. Now it waits up to <see cref="PullAnswerBound"/>: a pull that
        /// ends inside it is answered here, ✓ selected or ✗ with the reason, and one still running is answered
        /// with its latest progress and carries on. The wait lives here, not in StartRecommendedPull, which still
        /// returns at once and is what the single-flight checks drive.
        /// </summary>
        private async Task<string> DownloadRecommendedModelAsync(IReadOnlyDictionary<string, string> pending)
        {
            string refusal = CliRefusal(pending);   // a local-only button: its card greys on a CLI, and this refuses past the host
            if (refusal != null) return refusal;
            IModuleSettings shown = OnScreenSettings(pending);
            string endpoint = shown.Get("ollamaEndpoint", OllamaSummarizer.DefaultEndpoint);
            string id = OllamaSummarizer.RecommendedIdFromDisplay(
                shown.Get("recommendedModel", OllamaSummarizer.DefaultRecommendedId));

            bool reachable = await IsReachable(endpoint, CancellationToken.None).ConfigureAwait(true);
            if (!reachable)
                return "✗ Nothing is answering at " + OllamaSummarizer.NormalizeEndpoint(endpoint) +
                       ". Install Ollama first (\"Get Ollama (opens the site)\", in this card), then try again.";
            Task<string> answer;
            string started = StartRecommendedPull(endpoint, id, out answer);
            if (answer == null) return started;   // the single-flight gate refused: one is already running
            using (var stopWaiting = new CancellationTokenSource())
            {
                Task bound = Task.Delay(PullAnswerBound, stopWaiting.Token);
                Task first = await Task.WhenAny(answer, bound).ConfigureAwait(true);
                stopWaiting.Cancel();
                if (first == answer) return await answer.ConfigureAwait(true);
            }
            return "⚠ " + id + ": " + PullProgressFor(id, _lastPullProgress) +
                   ". The download carries on in the background; reopen this pane to see the Status line.";
        }

        /// <summary>A progress line as the "still running" answer quotes it: without the leading "&lt;model&gt;: "
        /// ProgressLine puts on it, since the answer names the model already.</summary>
        private static string PullProgressFor(string id, string progress)
        {
            string line = (progress ?? "").Trim();
            string prefix = (id ?? "") + ": ";
            if (line.StartsWith(prefix, StringComparison.Ordinal)) line = line.Substring(prefix.Length);
            return line.Length > 0 ? line : "no progress reported yet";
        }

        /// <summary>
        /// The pull itself: started rather than awaited, matching how this module already handles
        /// transcription and summarising, because a PaneAction reports once, when it returns, so awaiting
        /// gigabytes here would leave the button dead and the pane looking hung for an hour. Split from the
        /// reachability probe so the self-test can drive it with no server at all.
        ///
        /// ONE AT A TIME. The host re-enables the button as soon as the probe above returns, while the pull
        /// runs on for minutes, and a second press opened a second /api/pull stream for the same tag: two
        /// pulls' progress lines interleaved on one status line, two announcements, and Ollama serving the
        /// same layers twice (RA-159). The same Interlocked single-flight gate TakeSnapshot uses (the
        /// BeginVramProbe shape), released in a finally. UNDER THE MODULE'S TOKEN: Shutdown cancels
        /// _installCts, which F184 introduced for the Whisper install; the pull ran on CancellationToken.None
        /// outside it (RA-160), so a module unloaded mid-pull kept the HTTP stream and the pool thread alive.
        /// </summary>
        private string StartRecommendedPull(string endpoint, string id)
        {
            Task<string> answer;
            return StartRecommendedPull(endpoint, id, out answer);
        }

        /// <summary>The pull, handing back <paramref name="answer"/>: what the pane should say once the pull has an
        /// outcome (✓ selected, or ✗ with the reason), completed only after the selection's settings write has
        /// landed. Null when the single-flight gate refused the press.</summary>
        private string StartRecommendedPull(string endpoint, string id, out Task<string> answer)
        {
            answer = null;
            if (Interlocked.CompareExchange(ref _pullInFlight, 1, 0) != 0)
                return "⚠ a model download is already running; reopen this pane to watch the Status line.";
            CancellationTokenSource installCts = _installCts;
            CancellationToken token = installCts != null ? installCts.Token : CancellationToken.None;
            var outcome = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            answer = outcome.Task;
            _lastStatus = "Downloading " + id + "...";
            _lastPullProgress = "";
            // The start and the success are logged with the model and the address, beside the failure line that
            // was already there, so the next report of a "download that did nothing" can be settled from
            // diagnostics.log: which model was pulled, from where, and whether it finished (BUG-013).
            Log("model pull started: " + id + " from " + OllamaSummarizer.NormalizeEndpoint(endpoint));
            // Discarded on purpose: this is fire-and-report, and awaiting it is the one thing
            // the summary above says not to do.
            _ = Task.Run(async () =>
            {
                try
                {
                    OllamaSummarizer.PullResult pull = await PullModel(
                        endpoint, id, p => { _lastStatus = p; _lastPullProgress = p; }, token).ConfigureAwait(false);
                    if (!pull.Ok)
                    {
                        _lastStatus = "Download failed: " + pull.Message;
                        Log("model pull did not complete: " + pull.Message);
                        Announce("The model download failed.");
                        outcome.TrySetResult("✗ " + pull.Message);
                        return;
                    }
                    Log("model pull finished: " + id + " is installed at " + OllamaSummarizer.NormalizeEndpoint(endpoint));
                    // Select what was just fetched, and put it in the dropdown that offers it, or the
                    // user downloads 7 GB and still has nothing chosen. Marshalled, for the reason spelled
                    // out on PersistOnUi: this is a thread-pool continuation and Apply serialises the same
                    // dictionary on the UI thread. _lastStatus and the answer move inside the write, so neither
                    // can claim "installed and selected" before the write has landed.
                    IReadOnlyList<string> models = await ListModels(endpoint, token).ConfigureAwait(false);
                    // SetInBackground, not a bare Set: the pane may be open on the old model, and its next Apply must
                    // keep this selection unless the user picked another (BUG-013).
                    PersistOnUi(delegate
                    {
                        SetInBackground("summaryModel", id);
                        if (models != null && models.Count > 0) SetInBackground("summaryModelsCache", string.Join("|", models));
                        string notPersisted;
                        bool persisted = TrySaveSettings("the downloaded model's selection", out notPersisted);
                        _lastStatus = persisted ? id + " is installed and selected." : id + " is installed; " + notPersisted;
                        outcome.TrySetResult(persisted
                            ? "✓ " + id + " is installed and selected."
                            : "⚠ " + id + " is installed, but the settings file could not be written, so it is selected" +
                              " for this session only. Check that the file is not read-only or locked, then press again.");
                    });
                    Announce("The summary model is ready.");
                }
                catch (Exception ex)
                {
                    try { _host.Log(Id, "model pull failed: " + ex.Message); } catch { }
                    outcome.TrySetResult("✗ " + ex.Message);
                }
                finally { Interlocked.Exchange(ref _pullInFlight, 0); }
            });
            return "Downloading " + id + " in the background. Reopen this pane to watch the Status line.";
        }

        /// <summary>The self-test's entry to <see cref="OpenWhisperDownloads"/> with nothing on screen, so it reads the
        /// saved choice; the pane's own delegate is pressed with what is on screen.</summary>
        internal string OpenWhisperDownloadsForSelfTest() { return OpenWhisperDownloads(null); }

        /// <summary>
        /// Open both downloads in the browser: the whisper.cpp release page, and the exact model
        /// file the dropdown above is set to.
        ///
        /// THE BROWSER IS THE TRUSTED PATH, and that is the entire point. Diagnosed 2026-09-22:
        /// Defender Network Protection terminates this app's own fetch because it scores the
        /// calling program and this one is unsigned with no prevalence, while the same URL
        /// answers a browser or a signed PowerShell with HTTP 200. Rather than fight that, hand
        /// the two URLs over and let the Browse buttons take it from there.
        ///
        /// The MODEL url follows the dropdown rather than being a fixed link to the directory, so
        /// what downloads is what "Set up Whisper for me" would have fetched. Nothing else on
        /// this pane would tell the user which of the eleven files in that repository they need.
        ///
        /// Both are reported by name even on success, because a browser opening behind the
        /// options window is easy to miss and a silent tick would read as nothing happening.
        /// (This summary and OpenOllamaSite's sat stacked on the seam above until 2026-09-30, RA-161.)
        /// </summary>
        private string OpenWhisperDownloads(IReadOnlyDictionary<string, string> pending)
        {
            // The model ON SCREEN (BUG-013): the dropdown says it is what this button opens.
            string modelId = WhisperInstaller.ResolveModelId(
                OnScreenSettings(pending).Get("whisperModelChoice", WhisperInstaller.DefaultModelId));
            string modelUrl = WhisperInstaller.ModelUrl(modelId);

            var opened = new List<string>();
            var refused = new List<string>();
            foreach (string url in new[] { WhisperInstaller.ReleasesPageUrl, modelUrl })
            {
                bool ok;
                try { ok = _host.OpenLink(Id, url); }
                catch (Exception) { ok = false; }
                (ok ? opened : refused).Add(url);
            }

            if (refused.Count == 0)
                return "✓ opened " + string.Join("  and  ", opened.ToArray())
                     + "  On the releases page take whisper-bin-x64.zip from the newest bXXXX build that lists"
                     + " one (the vX.Y.Z entry GitHub marks Latest carries no Windows zip), save the model file,"
                     + " then " + WhisperInstaller.ChooseFilesByHand + ".";
            if (opened.Count == 0)
                return "✗ the host would not open " + string.Join(" or ", refused.ToArray());
            return "⚠ opened " + string.Join(", ", opened.ToArray())
                 + " but not " + string.Join(", ", refused.ToArray());
        }

        /// <summary>Open the Ollama download page, for the case where the runtime is missing entirely.</summary>
        private string OpenOllamaSite()
        {
            try
            {
                return _host.OpenLink(Id, OllamaSummarizer.OllamaDownloadUrl)
                    ? "✓ opened " + OllamaSummarizer.OllamaDownloadUrl
                    : "✗ the host would not open " + OllamaSummarizer.OllamaDownloadUrl;
            }
            catch (Exception ex) { return "✗ " + ex.Message; }
        }

        /// <summary>
        /// "Validate" in "Set up and check Ollama" (2.0.0, replacing "Test the summarizer"): will a summary WORK with the address
        /// and the model ON SCREEN? Three questions, in the order a user can fix them, and one answer that names the
        /// first that failed:
        ///   1. does Ollama answer at that address (the probe "Download that model" uses);
        ///   2. is the model installed there (in /api/tags, allowing for an untagged name's implicit ":latest");
        ///   3. does it answer: one short request, the old Test button's two-line meeting.
        /// Step 3 loads the model, which is the point: "installed" is not "working", and a model too big for the
        /// machine or damaged on disk shows itself only there. That is a model run, at the old Test button's cost.
        /// Off the UI thread and one at a time, the pull's shape: a pane rebuild hands the user a fresh, enabled button
        /// while the first check is still loading the model.
        /// </summary>
        private Task<string> ValidateSummaryAsync(IReadOnlyDictionary<string, string> pending)
        {
            string refusal = CliRefusal(pending);   // the Ollama Validate; the CLI card has its own (feature/cli-backend)
            if (refusal != null) return Task.FromResult(refusal);
            IModuleSettings shown = OnScreenSettings(pending);
            string address = shown.Get("ollamaEndpoint", OllamaSummarizer.DefaultEndpoint);
            string model = shown.Get("summaryModel", "").Trim();
            if (Interlocked.CompareExchange(ref _summaryCheckInFlight, 1, 0) != 0)
                return Task.FromResult("⚠ the summary set-up is already being checked; wait for that answer.");
            return Task.Run(() => CheckSummaryOnceAsync(address, model));
        }

        private async Task<string> CheckSummaryOnceAsync(string endpoint, string model)
        {
            try { return await CheckSummarySetUpAsync(endpoint, model).ConfigureAwait(false); }
            catch (Exception ex) { return "✗ " + ex.Message; }
            finally { Interlocked.Exchange(ref _summaryCheckInFlight, 0); }
        }

        private async Task<string> CheckSummarySetUpAsync(string endpoint, string model)
        {
            bool answering = await IsReachable(endpoint, CancellationToken.None).ConfigureAwait(false);
            if (!answering)
                return "✗ Nothing is answering at " + OllamaSummarizer.NormalizeEndpoint(endpoint) +
                       ". Is Ollama running? If it is not installed, use \"Get Ollama (opens the site)\".";
            if (model.Length == 0) return "✗ Pick a summary model first (\"Refresh local models\").";
            IReadOnlyList<string> installed = await ListModels(endpoint, CancellationToken.None).ConfigureAwait(false);
            if (!IsInstalled(installed, model))
                return "✗ " + model + " is not installed in Ollama. Use \"Download that model\" or \"Refresh local models\".";
            var stopwatch = Stopwatch.StartNew();
            OllamaSummarizer.SummaryResult answer;
            // remembrance.busy for step 3 alone, republished before each request it sends (2.0.0).
            using (BusySpan busy = Busy(BusyValidating))
                answer = await Summarize(endpoint, model, "Connection test",
                    ValidationTranscript, null, delegate { busy.Refresh(); }, CancellationToken.None).ConfigureAwait(false);
            stopwatch.Stop();
            if (answer == null || !answer.Ok)
                return "✗ Ollama answers and " + model + " is installed, but it did not answer the test: " +
                       (answer != null ? answer.Message : "no result came back.");
            string preview = (answer.Text ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
            if (preview.Length > 120) preview = preview.Substring(0, 120) + "…";
            return "✓ Ollama answers, " + model + " is installed, and it answered in " +
                   stopwatch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s: " + preview;
        }

        /// <summary>Is <paramref name="model"/> among Ollama's installed names? Ollama lists every model with its tag
        /// and tags an untagged pull ":latest", so a name with no ":" also matches name + ":latest"; a tagged name
        /// matches only itself. Case-insensitive, as the dropdown's own union is. Pure, so the self-test pins it.</summary>
        internal static bool IsInstalled(IEnumerable<string> installed, string model)
        {
            string wanted = (model ?? "").Trim();
            if (wanted.Length == 0 || installed == null) return false;
            string tagged = wanted.IndexOf(':') < 0 ? wanted + ":latest" : null;
            foreach (string name in installed)
            {
                string listed = (name ?? "").Trim();
                if (string.Equals(listed, wanted, StringComparison.OrdinalIgnoreCase)) return true;
                if (tagged != null && string.Equals(listed, tagged, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        /// <summary>Summarize a transcript the user picks, writing &lt;name&gt;.summary.txt beside it, with the model
        /// and the address ON SCREEN (BUG-013).</summary>
        private string SummarizeExisting(IReadOnlyDictionary<string, string> pending)
        {
            IModuleSettings shown = OnScreenSettings(pending);
            string model = shown.Get("summaryModel", "");
            // The engine on screen (feature/cli-backend): a CLI needs no local model, unless the file is over its one-call limit.
            CodingAgentKind manualCli = SummaryRoute.AgentOf(shown.Get(SummaryRoute.SettingKey, SummaryRoute.LocalId));
            // ...on the model and effort on screen for it (2.3.0), as Validate tests them.
            string manualCliModel = SummaryRoute.ModelFor(shown, manualCli);
            string manualCliEffort = SummaryRoute.EffortFor(shown, manualCli);
            // ...with the settings opt-in on screen (2.7.0), as Validate tests it.
            bool manualCliSettingsOut = SummaryRoute.LeavesOutOwnClaudeSettings(shown);
            // Or a cloud provider (2.2.0), whose settings on screen the call runs on.
            CloudCall manualCloud = SummaryRoute.IsCloud(shown.Get(SummaryRoute.SettingKey, SummaryRoute.LocalId)) ? CloudCallFrom(shown) : null;
            // The follow-up as the card shows it, applied or not, as every row a press reads (2.8.0).
            FollowUpCall manualFollowUp = FollowUpCallFrom(shown);
            if (manualCli == CodingAgentKind.None && manualCloud == null && string.IsNullOrWhiteSpace(model))
                return "✗ Pick a summary model first (\"Refresh local models\").";
            try
            {
                IReadOnlyList<string> picked = _host.PickFilesToOpen("Choose a transcript to summarize", "Transcript", new[] { "txt" });
                if (picked == null || picked.Count == 0) return "Unchanged.";
                string transcriptPath = picked[0];
                // Never a live captions file, whatever engine is chosen (lane bl/f; PRIVACY.md): refused before anything is read.
                if (CaptureStore.IsCaptionsPath(transcriptPath)) return "✗ " + CaptureStore.CaptionsNeverSent;
                string name = System.IO.Path.GetFileNameWithoutExtension(transcriptPath);
                if (name.EndsWith(".transcript", StringComparison.OrdinalIgnoreCase))
                    name = name.Substring(0, name.Length - ".transcript".Length);
                string summaryPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(transcriptPath), name + CaptureStore.SummarySuffix);
                // The follow-up that reads the transcript too sends THIS file with the summary, whatever its name
                // (N-audit-1106-279): "notes.txt" summarizes to "notes.summary.md", and no "notes.transcript.txt" exists.
                // The pair is bound where each engine below has WRITTEN the summary, never here at the pick (N-cxr-w34-02):
                // "notes.transcript.txt" and "notes.txt" both summarize to "notes.summary.md", so a pick bound at once let a
                // failed (or still running) second summary pair the first file's summary with the second file's text, and
                // the follow-up sent that mismatch. A failure leaves the old summary in place, and the old pair with it.
                // The prompt as the card shows it (2.8.0), the file read now, for this summary.
                SummaryPrompt.Resolved manualPrompt = ResolveSummaryPrompt(SummaryPrompt.UsesFile(shown), SummaryPrompt.FileOf(shown));
                string manualInstructions = manualPrompt.Text;
                string manualNote = SummaryPrompt.StatusNote(manualPrompt);
                if (manualCloud != null)
                {
                    long cloudBytes = new System.IO.FileInfo(transcriptPath).Length;
                    if (SummaryRoute.FitsOneCall(cloudBytes))
                    {
                        // remembrance.busy only for a provider on this computer, which runs a local model (the stop path's rule).
                        BusySpan cloudBusy = RunsOnThisComputer(manualCloud) ? Busy(BusySummarizing) : null;
                        Task.Run(async () =>
                        {
                            try
                            {
                                string text = System.IO.File.ReadAllText(transcriptPath);
                                string failure = await WriteCloudSummaryAsync(manualCloud, name, text, summaryPath, manualInstructions).ConfigureAwait(false);
                                if (failure == null) NotePickedTranscript(summaryPath, transcriptPath);
                                if (failure == null && await FollowUpAfterTryItAsync(manualFollowUp, name, summaryPath, manualNote).ConfigureAwait(false)) return;
                                FinishTryIt(failure == null ? ("Summarized: " + name + manualNote) : ("Summary failed (" + failure + "): " + name),
                                    failure == null ? "Summary ready." : "Could not summarize that transcript.");
                            }
                            catch (Exception ex) { Log("manual summarize failed: " + ex.GetType().Name); }
                            finally { if (cloudBusy != null) cloudBusy.Dispose(); }
                        });
                        return "Summarizing " + name + " through " + SummaryRoute.CloudDisplay + " (" +
                               CloudProviders.HostOf(manualCloud.Url) + ")… it will be saved beside the transcript.";
                    }
                    if (string.IsNullOrWhiteSpace(model))
                        return "✗ " + name + " is too long for one " + SummaryRoute.CloudDisplay + " call (" +
                               (cloudBytes / 1000).ToString(CultureInfo.InvariantCulture) + " KB; the limit is " +
                               (SummaryRoute.MaximumTranscriptBytes / 1000).ToString(CultureInfo.InvariantCulture) +
                               " KB), and no local summary model is set to summarize it in parts.";
                    // Over the limit with a local model set: the local map-reduce below takes it.
                }
                else if (manualCli != CodingAgentKind.None)
                {
                    // Measured on the file, in UTF-8 bytes as whisper writes it, the unit the one-call limit is in.
                    long bytes = new System.IO.FileInfo(transcriptPath).Length;
                    if (SummaryRoute.FitsOneCall(bytes))
                    {
                        // No remembrance.busy: nothing runs on this machine's GPU for a CLI summary.
                        Task.Run(async () =>
                        {
                            try
                            {
                                string text = System.IO.File.ReadAllText(transcriptPath);
                                string failure = await WriteCliSummaryAsync(manualCli, manualCliModel, manualCliEffort, manualCliSettingsOut,
                                    name, text, summaryPath, manualInstructions)
                                    .ConfigureAwait(false);
                                if (failure == null) NotePickedTranscript(summaryPath, transcriptPath);
                                if (failure == null && await FollowUpAfterTryItAsync(manualFollowUp, name, summaryPath, manualNote).ConfigureAwait(false)) return;
                                // The CLI row's "last answered" changes with it.
                                FinishTryIt(failure == null ? ("Summarized: " + name + manualNote) : ("Summary failed (" + failure + "): " + name),
                                    failure == null ? "Summary ready." : "Could not summarize that transcript.");
                            }
                            catch (Exception ex) { Log("manual summarize failed: " + ex.GetType().Name); }
                        });
                        return "Summarizing " + name + " through " + CodingAgents.ChoiceLabel(manualCli) +
                               "… it will be saved beside the transcript.";
                    }
                    if (string.IsNullOrWhiteSpace(model))
                        return "✗ " + name + " is too long for one " + CodingAgents.ChoiceLabel(manualCli) + " call (" +
                               (bytes / 1000).ToString(CultureInfo.InvariantCulture) + " KB; the limit is " +
                               (SummaryRoute.MaximumTranscriptBytes / 1000).ToString(CultureInfo.InvariantCulture) +
                               " KB), and no local summary model is set to summarize it in parts.";
                    // Over the limit with a local model set: the local map-reduce below takes it, as it always has.
                }

                string endpoint = shown.Get("ollamaEndpoint", OllamaSummarizer.DefaultEndpoint);
                // remembrance.busy (2.0.0): up synchronously on this UI thread, cleared in the finally.
                BusySpan busy = Busy(BusySummarizing);
                Task.Run(async () =>
                {
                    try
                    {
                        string transcript = System.IO.File.ReadAllText(transcriptPath);
                        bool wrote = await WriteSummaryAsync(endpoint, model, name, transcript, summaryPath, busy, manualInstructions).ConfigureAwait(false);
                        if (wrote) NotePickedTranscript(summaryPath, transcriptPath);
                        if (wrote && manualFollowUp.On)
                        {
                            busy.Dispose();
                            if (await FollowUpAfterTryItAsync(manualFollowUp, name, summaryPath, manualNote).ConfigureAwait(false)) return;
                        }
                        FinishTryIt(wrote ? ("Summarized: " + name + manualNote) : ("Summary failed: " + name),
                            wrote ? "Summary ready." : "Could not summarize that transcript.");
                    }
                    catch (Exception ex) { try { _host.Log(Id, "manual summarize failed: " + ex.Message); } catch { } }
                    finally { busy.Dispose(); }
                });
                return "Summarizing " + name + "… it will be saved beside the transcript.";
            }
            catch (Exception ex) { return "✗ " + ex.Message; }
        }

        /// <summary>Runs the summarizer and writes the file. Returns false without throwing on any failure:
        /// a summary is an extra, and losing it must never cost the transcript or the audio. <paramref name="busy"/>
        /// is the caller's remembrance.busy span, republished with a fresh "at" each time the map-reduce reports, which
        /// it does before every request it sends.</summary>
        private async Task<bool> WriteSummaryAsync(string endpoint, string model, string meetingName,
            string transcript, string summaryPath, BusySpan busy, string instructions)
        {
            try
            {
                OllamaSummarizer.SummaryResult result = await Summarize(
                    endpoint, model, meetingName, transcript, instructions,
                    p => { _lastStatus = "Summary: " + p; if (busy != null) busy.Refresh(); },
                    CancellationToken.None).ConfigureAwait(false);
                if (!result.Ok || string.IsNullOrWhiteSpace(result.Text))
                {
                    try { _host.Log(Id, "summary failed: " + result.Message); } catch { }
                    return false;
                }
                System.IO.File.WriteAllText(summaryPath,
                    OllamaSummarizer.FileHeader(meetingName, model, endpoint) + result.Text,
                    new System.Text.UTF8Encoding(false));
                NoteSummaryWritten(summaryPath);
                // A successful result can still carry a message: the coverage note of a map-reduce that
                // stopped folding before the last part (F173). The file has it appended; the log gets it too.
                if (!string.IsNullOrWhiteSpace(result.Message))
                    Log("summary written with a coverage note: " + result.Message);
                return true;
            }
            catch (Exception ex)
            {
                try { _host.Log(Id, "summary write failed: " + ex.Message); } catch { }
                return false;
            }
        }

        // --- the summary through a coding-agent CLI (2.1.0, lane feature/cli-backend) ----------------------------------

        /// <summary>The engine the SAVED settings route the summary to; None is the local Ollama path.</summary>
        private CodingAgentKind SavedSummaryCli()
        {
            return SummaryRoute.AgentOf(_settings.Get(SummaryRoute.SettingKey, SummaryRoute.LocalId));
        }

        /// <summary>The engine the pane SHOWS (BUG-013's lesson: an action answers about the screen).</summary>
        private CodingAgentKind CliOnScreen(IReadOnlyDictionary<string, string> pending)
        {
            return SummaryRoute.AgentOf(OnScreenSettings(pending).Get(SummaryRoute.SettingKey, SummaryRoute.LocalId));
        }

        // --- the summary on a cloud provider (2.2.0, CloudSummary.cs) -----------------------------------------------------

        /// <summary>The cloud settings one call runs on, read once: at a recording's stop from what is saved, for a press
        /// from what is on screen.</summary>
        private sealed class CloudCall
        {
            internal string Provider = CloudProviders.Default;
            internal string Url = "";
            internal string Model = "";
        }

        private static CloudCall CloudCallFrom(IModuleSettings settings)
        {
            string provider = settings.Get("cloudProvider", CloudProviders.Default);
            if (!CloudProviders.IsKnown(provider)) provider = CloudProviders.Default;
            return new CloudCall
            {
                Provider = provider,
                Url = CloudProviders.EffectiveUrl(provider, settings.Get("cloudEndpoint", "")),
                Model = settings.Get("cloudModel", "").Trim(),
            };
        }

        private string SavedCloudProvider()
        {
            string provider = _settings.Get("cloudProvider", CloudProviders.Default);
            return CloudProviders.IsKnown(provider) ? provider : CloudProviders.Default;
        }

        /// <summary>The key row's Load value: "set" while a key is saved, never the key.</summary>
        private string SavedCloudKeyHint()
        {
            string ignored;
            CloudKeyStore keys = _cloudKeys;
            return keys != null && keys.Read(out ignored) != CloudKeyStore.State.None ? "set" : "";
        }

        /// <summary>Whether Cloud provider is the engine ON SCREEN.</summary>
        private bool CloudOnScreen(IReadOnlyDictionary<string, string> pending)
        {
            return SummaryRoute.IsCloud(OnScreenSettings(pending).Get(SummaryRoute.SettingKey, SummaryRoute.LocalId));
        }

        /// <summary>A cloud provider on THIS computer (custom at a loopback address: llama.cpp, LM Studio, Ollama's /v1)
        /// runs a local model, so remembrance.busy stays up for it as for the local path; a remote one runs nothing here.</summary>
        private static bool RunsOnThisComputer(CloudCall call)
        {
            return call != null && DesktopAICompanion.Ai.AiEndpointPolicy.IsLoopbackEndpoint(call.Url);
        }

        /// <summary>
        /// Whether the key row's value is something TYPED. Blank is "keep the saved one" (the host's Secret rule), and so
        /// is "set", the hint Load answers while a key is saved: the host never hands that back, but a caller that echoes
        /// Load's values would otherwise seal the word "set" over the real key. The self-test did exactly that while 2.2.0
        /// was being written, and every call after it was refused.
        /// </summary>
        private static bool IsTypedCloudKey(string onScreen)
        {
            return !string.IsNullOrEmpty(onScreen) && onScreen != "set";
        }

        /// <summary>The key a press uses: one typed on screen (checked, never saved here), else the saved one. Null words
        /// when there is a key or none is needed yet; otherwise why the press cannot go on.</summary>
        /// <param name="mayProve">True for Validate, the one press that proves a key: a SAVED key no press has proved goes only
        /// with it (Codex review of lane bl/d round 2, point 1); for Refresh it is withheld, and the answer says so.</param>
        /// <param name="provingSaved">True when the press sends a SAVED key no press has proved yet: the press is the check
        /// that proves it, and an answer records the host (Codex review of lane bl/d, R1).</param>
        /// <param name="generation">The key store's generation when the press began, captured BEFORE the store is read: what
        /// the press commits, it commits only while the store is unchanged (point 1).</param>
        private string KeyForPress(IReadOnlyDictionary<string, string> pending, string host, bool mayProve, out string key, out bool typed,
            out string withheld, out bool provingSaved, out long generation)
        {
            key = null;
            typed = false;
            withheld = "";
            provingSaved = false;
            CloudKeyStore store = _cloudKeys;
            generation = store != null ? store.Generation : 0;
            string onScreen;
            if (pending != null && pending.TryGetValue("cloudApiKey", out onScreen) && IsTypedCloudKey(onScreen))
            {
                string refusal = CloudKeyStore.Check(onScreen, out key);
                if (refusal != null) return refusal;
                typed = true;
                return null;
            }
            CloudKeyStore keys = _cloudKeys;
            CloudKeyStore.Credential saved = null;
            if (keys != null && keys.Read(out saved) == CloudKeyStore.State.Unreadable)
                return "The saved API key cannot be read by this Windows account (it was saved by another user, or on another machine). Enter it again, or press Remove key.";
            if (saved == null) return null;
            if (!saved.Proved && !mayProve)
                withheld = KeyUncheckedNote;
            else if (!saved.Proved)
            {
                // Validate is how a saved key gets checked: it goes to the host on screen, and an answer proves it there.
                key = saved.Key;
                provingSaved = true;
            }
            else if (KeyGoesTo(saved.ProvedHost, host)) key = saved.Key;
            else withheld = KeyWithheldNote(saved.ProvedHost, host);
            return null;
        }

        /// <summary>What a press adds once a saved key no press had proved has answered: the proof recorded with it, atomically,
        /// unless the key changed meanwhile.</summary>
        private string ProveSavedKey(string key, string host, long generation)
        {
            CloudKeyStore keys = _cloudKeys;
            string error = "the module has no key store";
            if (keys != null && keys.TryProve(key, host, generation, out error))
            {
                Log("cloud: saved api key proved");
                return " The saved API key answered, so summaries now send it to " + host + ".";
            }
            return " The saved API key answered, but that could not be recorded (" + error + "), so summaries still do not send it.";
        }

        // ---- the saved key goes only to the host that proved it (N-audit-1106-278, owner decision (b)) ----

        /// <summary>
        /// One key was sent as a Bearer token to whichever provider or custom base URL was on screen, so a typo in a custom
        /// URL, or a switch of provider, sent it to a host that never proved it. The key now goes only to the host a press
        /// proved it on, recorded WITH the key in its one sealed record (CloudKeyStore.Credential); a key no press has proved,
        /// including one saved before the proof existed, goes to no summary until a press checks it.
        /// </summary>
        internal const string KeyUncheckedNote =
            " The saved API key was not sent: it has not been checked yet. Press Validate in the Cloud provider card once to use it.";

        /// <summary>Whether the saved key may be sent to <paramref name="host"/>. Pure.</summary>
        internal static bool KeyGoesTo(string boundHost, string host)
        {
            // By the origin's fields (Codex ff5c1ae9, point 2), never by the text, in which an IPv6 host and a port run together.
            return !string.IsNullOrEmpty(boundHost) && CloudProviders.SameOrigin(boundHost, host);
        }

        /// <summary>Whether <paramref name="typed"/> is the key already saved (so an Apply of it keeps its proof).</summary>
        private bool IsSavedKey(string typed)
        {
            string key;
            CloudKeyStore.Credential saved;
            return _cloudKeys != null && CloudKeyStore.Check(typed, out key) == null &&
                   _cloudKeys.Read(out saved) == CloudKeyStore.State.Saved && saved != null && string.Equals(saved.Key, key, StringComparison.Ordinal);
        }

        /// <summary>The cloud card's Status row while the saved key has not been checked by a press (R1).</summary>
        internal const string KeyUncheckedStatus =
            "⚠ The saved API key has not been checked yet. Press Validate once; until then no summary sends it.";

        /// <summary>Whether a key is saved that no press has proved.</summary>
        private bool SavedKeyUnchecked()
        {
            CloudKeyStore keys = _cloudKeys;
            CloudKeyStore.Credential saved;
            return keys != null && keys.Read(out saved) == CloudKeyStore.State.Saved && saved != null && !saved.Proved;
        }

        /// <summary>What a press or a summary adds when the saved key was not sent. Pure.</summary>
        internal static string KeyWithheldNote(string boundHost, string host)
        {
            return " The saved API key was not sent: it was proved on " + (string.IsNullOrEmpty(boundHost) ? "no host" : boundHost) +
                   ", not " + host + ". Type the key for " + host + " in this card and press again to use it there.";
        }

        /// <summary>Save a typed key a press has just PROVED (the provider answered with it): the press rebuilds the pane,
        /// which empties the key's box, so an Apply afterwards would have nothing to save (2.2.0; the CLI token's 1.3.3 rule).
        /// The sentence to append to the press's answer.</summary>
        private string KeepProvenKey(string key, string host, long generation)
        {
            CloudKeyStore keys = _cloudKeys;
            string error = "the module has no key store";
            // The key and the host it was proved on, in ONE atomic write (N-audit-1106-278, R2): both saved, or neither. And only
            // while the store is as the press found it (round-2 rework, point 1): a Remove or another key meanwhile wins.
            if (keys != null && keys.TrySetIfUnchanged(generation, key, host, out error))
            {
                Log("cloud: api key saved");
                return " The API key typed in this card answered, and it is now saved: no Apply needed.";
            }
            return " The API key typed in this card answered but could not be saved: " + error + ".";
        }

        /// <summary>Refresh's counterpart of <see cref="KeepProvenKey"/>: the typed key is saved so the rebuilt pane does not lose
        /// it, but UNPROVED, since only Validate proves a key (round-2 rework, point 1); and only while the store is unchanged.</summary>
        private string KeepUnprovedKey(string key, long generation)
        {
            CloudKeyStore keys = _cloudKeys;
            string error = "the module has no key store";
            if (keys != null && keys.TrySetIfUnchanged(generation, key, null, out error))
            {
                Log("cloud: api key saved unproved");
                return " The API key typed in this card answered, and it is now saved; press Validate once so summaries send it.";
            }
            return " The API key typed in this card answered but could not be saved: " + error + ".";
        }

        /// <summary>
        /// One summary on the cloud provider: the single-shot prompt the CLI path sends, with the summarizer's one-line
        /// system prompt, written beside the transcript under a header naming the provider, the model and the host. Null
        /// when it was written, else the failure in plain words for the Status line; the log carries only the category.
        /// </summary>
        private async Task<string> WriteCloudSummaryAsync(CloudCall call, string meetingName, string transcript, string summaryPath,
            string instructions)
        {
            string key = null;
            CloudKeyStore keys = _cloudKeys;
            CloudKeyStore.Credential saved = null;
            if (keys != null && keys.Read(out saved) == CloudKeyStore.State.Unreadable)
            {
                Log("summary failed: cloud-key-unreadable");
                return "the saved API key cannot be read by this Windows account";
            }
            if (saved != null) key = saved.Key;
            // Only to the host the key was proved on (N-audit-1106-278), read with the key from its one record above: a key no
            // press has proved goes nowhere, and elsewhere the call goes with no key, as to a local server that needs none;
            // a failure says why.
            // The ORIGIN, scheme, host and effective port (point 2): the host alone let another service on the host reach it.
            string summaryHost = CloudProviders.OriginOf(call.Url);
            string withheld = "";
            if (!string.IsNullOrEmpty(key) && !(saved != null && saved.Proved && KeyGoesTo(saved.ProvedHost, summaryHost)))
            {
                withheld = (saved != null && saved.Proved ? KeyWithheldNote(saved.ProvedHost, summaryHost) : KeyUncheckedNote).TrimEnd('.');
                key = null;
                Log("cloud: the saved api key was not sent: " + (saved != null && saved.Proved ? "the host differs from the one it was proved on" : "no press has checked it"));
            }
            CancellationToken token;
            try
            {
                CancellationTokenSource lifetime = _installCts;
                token = lifetime != null ? lifetime.Token : CancellationToken.None;
            }
            catch (ObjectDisposedException) { return "Remembrance is shutting down"; }
            string error;
            using (CloudSummarizer cloud = CloudSummarizer.TryCreate(call.Url, key, CloudHandlerForDiagnostics, out error))
            {
                if (cloud == null)
                {
                    Log("summary failed: cloud-endpoint-refused");
                    return error.TrimEnd('.');
                }
                try
                {
                    _lastStatus = "Summary: sending the transcript to " + cloud.Host + "…";
                    CloudResult result = await cloud.ChatAsync(call.Model, SummaryRoute.SystemPrompt,
                        OllamaSummarizer.BuildSingleShotPrompt(meetingName, transcript, instructions), SummaryRoute.CallTimeout, token).ConfigureAwait(false);
                    Log("cloud: summary " + (result.Ok ? "ok" : result.Category) + " ms=" +
                        result.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " provider=" + call.Provider +
                        (result.Ok && result.StoppedAtLimit ? " cut-at-output-limit" : ""));
                    if (!result.Ok) return result.Failure.TrimEnd('.') + (withheld.Length > 0 ? "." + withheld : "");
                    System.IO.File.WriteAllText(summaryPath,
                        SummaryRoute.CloudFileHeader(meetingName, call.Provider, call.Model, cloud.Host) + CloudSummarizer.TextAsSaved(result),
                        new System.Text.UTF8Encoding(false));
                    NoteSummaryWritten(summaryPath);
                    return null;
                }
                catch (Exception ex)
                {
                    Log("summary write failed: " + ex.GetType().Name);
                    return "the summary could not be written";
                }
            }
        }

        /// <summary>Refresh cloud models: the provider's own list for the provider, base URL and key ON SCREEN, kept for the
        /// Model dropdown. Nothing is picked for the user: a catalogue can run to hundreds.</summary>
        private async Task<string> RefreshCloudModelsAsync(IReadOnlyDictionary<string, string> pending)
        {
            if (!CloudOnScreen(pending)) return SummaryRoute.PickCloudFirst;
            CloudCall call = CloudCallFrom(OnScreenSettings(pending));
            string key;
            bool typed;
            string withheld;
            bool provingSaved;
            long generation;
            string refusal = KeyForPress(pending, CloudProviders.OriginOf(call.Url), false, out key, out typed, out withheld, out provingSaved,
                out generation);
            if (refusal != null) return "✗ " + refusal;
            string error;
            using (CloudSummarizer cloud = CloudSummarizer.TryCreate(call.Url, key, CloudHandlerForDiagnostics, out error))
            {
                if (cloud == null) return "✗ " + error;
                CloudResult listed = await cloud.ListModelsAsync(CancellationToken.None).ConfigureAwait(true);
                Log("cloud: list " + (listed.Ok ? "ok count=" + listed.Models.Count.ToString(CultureInfo.InvariantCulture) : listed.Category) +
                    " provider=" + call.Provider);
                if (!listed.Ok) return "✗ " + listed.Failure + "." + withheld;
                string kept = (typed ? KeepUnprovedKey(key, generation) : "") + withheld;
                if (listed.Models.Count == 0) return "⚠ " + cloud.Host + " answered but listed no models." + kept;
                _settings.Set("cloudModelsCache", string.Join("|", listed.Models));
                string notPersisted;
                if (!TrySaveSettings("the provider's model list", out notPersisted)) return notPersisted + kept;
                return "✓ " + cloud.Host + " lists " + listed.Models.Count.ToString(CultureInfo.InvariantCulture) +
                       " model" + (listed.Models.Count == 1 ? "" : "s") + ". Pick one under Model, then Apply." + kept;
            }
        }

        /// <summary>Validate: one tiny call to the provider, base URL, key and model ON SCREEN, answered in plain words. Its
        /// line is kept for the card's Status row.</summary>
        private async Task<string> ValidateCloudAsync(IReadOnlyDictionary<string, string> pending)
        {
            if (!CloudOnScreen(pending)) return SummaryRoute.PickCloudFirst;
            CloudCall call = CloudCallFrom(OnScreenSettings(pending));
            string key;
            bool typed;
            string withheld;
            bool provingSaved;
            long generation;
            string refusal = KeyForPress(pending, CloudProviders.OriginOf(call.Url), true, out key, out typed, out withheld, out provingSaved,
                out generation);
            if (refusal != null) return "✗ " + refusal;
            string modelRefusal = CloudSummarizer.CheckModel(call.Model);
            if (modelRefusal != null) return "✗ " + modelRefusal;
            string error;
            using (CloudSummarizer cloud = CloudSummarizer.TryCreate(call.Url, key, CloudHandlerForDiagnostics, out error))
            {
                if (cloud == null) return "✗ " + error;
                CloudResult answered = await cloud.ChatAsync(call.Model,
                    "You check that a connection works. Reply with the single word OK and nothing else.", "Reply with OK.",
                    CloudSummarizer.ValidateTimeout, CancellationToken.None).ConfigureAwait(true);
                Log("cloud: validate " + (answered.Ok ? "ok" : answered.Category) + " ms=" +
                    answered.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " provider=" + call.Provider);
                string seconds = (answered.ElapsedMilliseconds / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
                _lastCloudValidation = (answered.Ok ? "✓ answered" : "✗ " + answered.Category.Replace('-', ' ')) + " at " +
                                       DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + ", in " + seconds + " s";
                NotifyInfoChanged();   // the cloud card's Status row (N-cli-model-effort-07)
                if (!answered.Ok) return "✗ " + answered.Failure + "." + withheld;
                return "✓ " + cloud.Host + " answered in " + seconds + " s on " + call.Model + "." +
                       (typed ? KeepProvenKey(key, CloudProviders.OriginOf(call.Url), generation)
                              : provingSaved ? ProveSavedKey(key, CloudProviders.OriginOf(call.Url), generation) : "") + withheld;
            }
        }

        /// <summary>Remove key: delete the saved API key now, logged either way (the delete-logging rule).</summary>
        private Task<string> RemoveCloudKeyAsync(IReadOnlyDictionary<string, string> pending)
        {
            CloudKeyStore keys = _cloudKeys;
            if (keys == null) return Task.FromResult("✗ This module has no key store (the host gave it no storage).");
            string words, logLine;
            keys.Remove(out words, out logLine);
            if (logLine != null) Log(logLine);
            return Task.FromResult(words);
        }

        /// <summary>The plain refusal an Ollama-only button gives while a CLI or, since 2.2.0, a cloud provider is chosen on
        /// screen, or null when the local model is.</summary>
        internal string CliRefusal(IReadOnlyDictionary<string, string> pending)
        {
            if (CloudOnScreen(pending)) return SummaryRoute.NotUsedOnCloud;
            CodingAgentKind agent = CliOnScreen(pending);
            return agent == CodingAgentKind.None ? null : SummaryRoute.NotUsedOnCli(agent);
        }

        /// <summary>
        /// One summary through the CLI: the transcript in the single-shot prompt the local path uses for a short meeting
        /// (OllamaSummarizer.BuildSingleShotPrompt), on stdin, with the runner's short system prompt, written beside the
        /// transcript under a header that says where it went. Null when it was written, else the failure in plain words,
        /// which the Status line shows; the log carries only the outcome's class. Cancelled by Shutdown, like the pull.
        /// Since 2.3.0 on <paramref name="model"/> and <paramref name="effort"/>, the CLI card's choice as the runner takes
        /// it (SummaryRoute.ModelFor / EffortFor; checked by the runner, never here), and the header names the model that
        /// answered and the effort. Since 2.7.0 with <paramref name="leaveOutOwnClaudeSettings"/>, the card's "Keep my
        /// Claude Code settings out of companion calls" read where the model and effort are (SummaryRoute.LeavesOutOwnClaudeSettings).
        /// </summary>
        private async Task<string> WriteCliSummaryAsync(CodingAgentKind agent, string model, string effort, bool leaveOutOwnClaudeSettings,
            string meetingName, string transcript, string summaryPath, string instructions)
        {
            CodingAgentCli cli = _cli;
            if (cli == null) return "the CLI runner is not available";
            CancellationToken token;
            try
            {
                CancellationTokenSource lifetime = _installCts;
                token = lifetime != null ? lifetime.Token : CancellationToken.None;
            }
            catch (ObjectDisposedException) { return "Remembrance is shutting down"; }
            try
            {
                _lastStatus = "Summary: sending the transcript through " + CodingAgents.ChoiceLabel(agent) + "…";
                CliAnswer answer = await cli.AskAsync(new CliRequest
                {
                    Agent = agent,
                    SystemPrompt = SummaryRoute.SystemPrompt,
                    Prompt = OllamaSummarizer.BuildSingleShotPrompt(meetingName, transcript, instructions),
                    Timeout = SummaryRoute.CallTimeout,
                    Purpose = "summary",
                    Model = model,
                    Effort = effort,
                    LeaveOutOwnClaudeSettings = leaveOutOwnClaudeSettings,
                }, token).ConfigureAwait(false);
                if (!answer.Ok || string.IsNullOrWhiteSpace(answer.Text))
                {
                    Log("summary failed: cli-" + CodingAgentCli.OutcomeWord(answer.Outcome));
                    // A refusal of this module's own default says so (review finding F14).
                    return CodingAgentCliText.Describe(agent, answer, SummaryRoute.CallTimeout, SummaryRoute.DefaultModelFor(agent))
                        .TrimStart('✗', '⚠', ' ').TrimEnd('.');
                }
                System.IO.File.WriteAllText(summaryPath, SummaryRoute.FileHeader(meetingName, agent, answer) + answer.Text,
                    new System.Text.UTF8Encoding(false));
                NoteSummaryWritten(summaryPath);
                return null;
            }
            catch (Exception ex)
            {
                Log("summary write failed: " + ex.GetType().Name);
                return "the summary could not be written";
            }
        }

        /// <summary>The CLI card's Validate: one tiny call through the CLI on screen, on the model and effort on screen
        /// (2.3.0), off the UI thread, answered in plain words: the model that answered and the effort when it did;
        /// otherwise not installed, not signed in, sign-in expired, model refused, a model or effort the runner does not
        /// pass on, timed out.</summary>
        private Task<string> ValidateCliAsync(IReadOnlyDictionary<string, string> pending)
        {
            CodingAgentKind agent = CliOnScreen(pending);
            if (agent == CodingAgentKind.None) return Task.FromResult(SummaryRoute.PickACliFirst);
            // The model and effort on screen for that CLI, applied or not, through the mapping Save uses (lane
            // feature/cli-model-effort): a row handed over as no option's text leaves the saved value. Read here, on the UI
            // thread, before the Task.Run; Validate saves neither, they wait for Apply like every other row.
            IModuleSettings shown = OnScreenSettings(pending);
            string model = SummaryRoute.ModelFor(shown, agent);
            string effort = SummaryRoute.EffortFor(shown, agent);
            // And "Keep my Claude Code settings out of companion calls" as the card shows it (2.7.0, lane
            // feature/cli-followups): Validate tests the call a summary would make with what is on screen.
            bool leaveOut = SummaryRoute.LeavesOutOwnClaudeSettings(shown);
            CodingAgentCli cli = _cli;
            if (cli == null) return Task.FromResult("✗ This module has no CLI runner (it was not initialised).");
            CancellationToken token;
            try
            {
                CancellationTokenSource lifetime = _installCts;
                token = lifetime != null ? lifetime.Token : CancellationToken.None;
            }
            catch (ObjectDisposedException) { return Task.FromResult("✗ Remembrance is shutting down."); }
            // A sign-in token typed and not applied yet is the one tested, like the CLI on screen (AI Brain's rule).
            string typedToken = null;
            string onScreen;
            if (agent == CodingAgentKind.Claude && pending != null && pending.TryGetValue("cliToken", out onScreen) &&
                !string.IsNullOrEmpty(onScreen))
            {
                string refusal = CodingAgentCli.CheckClaudeToken(onScreen, out typedToken);
                if (refusal != null) return Task.FromResult("✗ " + refusal);
            }
            return Task.Run(async delegate
            {
                CliAnswer answer = await cli.ValidateAsync(agent, token, typedToken, model, effort, leaveOut).ConfigureAwait(false);
                NotifyInfoChanged();   // the card's Status row and the CLI rows (N-cli-model-effort-07)
                // A refusal of this module's own default says so (review finding F14).
                return CodingAgentCliText.Describe(agent, answer, CodingAgentCli.ValidateTimeout, SummaryRoute.DefaultModelFor(agent));
            });
        }

        /// <summary>The CLI card's Remove token: delete the saved Claude sign-in token now. Reads nothing on screen.</summary>
        private Task<string> RemoveCliTokenAsync(IReadOnlyDictionary<string, string> pending)
        {
            CodingAgentCli cli = _cli;
            if (cli == null) return Task.FromResult("✗ This module has no CLI runner (it was not initialised).");
            return Task.Run(delegate { return cli.RemoveClaudeToken(); });
        }

        /// <summary>The token row's Load value: "set" while a token is saved, never the token.</summary>
        private string SavedTokenHint()
        {
            CodingAgentCli cli = _cli;
            // Read only: an old copy's move into the shared store runs on a pool thread (N-audit-20261029-02).
            return cli != null && cli.ClaudeTokenShowsAsSaved() ? "set" : "";
        }

        /// <summary>The CLI card's Update CLI: the CLI's own update, refused while a call of this module's runs. Not
        /// cancelled by Shutdown on purpose: stopping an npm install halfway is worse than letting it end.</summary>
        private Task<string> UpdateCliAsync(IReadOnlyDictionary<string, string> pending)
        {
            CodingAgentKind agent = CliOnScreen(pending);
            if (agent == CodingAgentKind.None) return Task.FromResult(SummaryRoute.PickACliFirst);
            CodingAgentCli cli = _cli;
            if (cli == null) return Task.FromResult("✗ This module has no CLI runner (it was not initialised).");
            return Task.Run(delegate { return cli.UpdateAsync(agent, CancellationToken.None); });
        }

        /// <summary>
        /// The card's CLI row for <paramref name="agent"/>: its version and where it was found, the model and effort a summary
        /// on it runs on, and what last answered. One row per CLI since N-cli-model-effort-15, each live only while its CLI is
        /// chosen on screen, as the signed-in rows are (CliAccountLine, whose reads this follows): the SAVED CLI's details
        /// come from the runner's cache, refreshed behind as before; the other's are what was last read of it, and no read is
        /// started for it, so a pane open, a local user's included, starts no CLI the user did not choose. The one row this
        /// replaced described the saved CLI whatever the radio showed, and with no CLI saved it said "No CLI in use"; the
        /// greyed card's own reason line says that now.
        /// </summary>
        private string CliNameLine(CodingAgentKind agent, CodingAgentKind saved)
        {
            if (agent == CodingAgentKind.None) return "";
            string product = CodingAgents.ProductName(agent);
            CodingAgentCli cli = _cli;
            bool isSaved = agent == saved;
            CodingAgentCli.CliDetails details = cli == null ? null : isSaved ? cli.CachedDetails(agent) : cli.KeptDetails(agent);
            // "checking…" alone since lane feature/cli-followups: the read it waits for tells the open pane when it lands
            // (CodingAgentCli.DetailsRead), where the row asked the user to reopen the pane.
            if (details == null) return isSaved ? product + ": checking…" : CliAccountNotReadYet(agent);
            if (!details.Installed) return CodingAgentCliText.NotInstalledRow(agent);
            string named = product + (details.Version.Length > 0 ? " " + details.Version : "") +
                           (details.Where.Length > 0 ? " (" + details.Where + ")" : "");
            // The model and effort chosen in this card, and the model that last ANSWERED (2.3.0, lane feature/cli-model-effort):
            // until then Claude Code's row said "its default model", which was whatever the user's own setup resolved.
            return named + ", " + CliChoicePhrase(agent, details) + LastAnsweredPhrase(agent, false);
        }

        // ---- the CLI card's model and effort rows (2.3.0, lane feature/cli-model-effort) -------------------------------------
        //
        // The labels, the stored values and why text that is no option stores nothing are SummaryRoute's (CliSummary.cs);
        // what needs this instance is Codex's list, which is the catalog THIS module's runner has cached.

        /// <summary>Rebuild the four rows' Options in place from the saved choice (and Codex's cached catalog). Run by the
        /// schema's build in Init, before the runner exists, and by every Load, on the UI thread, before the host reads the
        /// schema.</summary>
        private void RefreshCliChoiceOptions()
        {
            if (_cliClaudeModelField == null) return;
            _cliClaudeModelField.Options = SummaryRoute.ClaudeModelOptions(SummaryRoute.ModelFor(_settings, CodingAgentKind.Claude));
            _cliClaudeEffortField.Options = SummaryRoute.EffortOptions(SummaryRoute.EffortFor(_settings, CodingAgentKind.Claude));
            _cliCodexModelField.Options = CodexModelOptions(SummaryRoute.ModelFor(_settings, CodingAgentKind.Codex));
            _cliCodexEffortField.Options = SummaryRoute.EffortOptions(SummaryRoute.EffortFor(_settings, CodingAgentKind.Codex));
        }

        /// <summary>
        /// The Codex model dropdown: Automatic, then the models Codex's own catalog lists, by display name (lowest priority
        /// first, as the runner keeps them), and the saved slug as itself when the list does not hold it (before the catalog
        /// is cached, or a slug it does not list, which is sent as chosen: not knowing is not a no, F102). Registers each
        /// label's slug for <see cref="CodexModelForLabel"/>. The list is the runner's CACHED one (CachedCodexModels), never
        /// fetched here: Load runs on every pane open, a Claude Code or local user's included, and a fetch would start Codex
        /// for a pane that did not ask about it; the catalog fills when a Codex summary, a Validate on Codex or the card's
        /// details on a saved Codex run the pick, and Validate and an Apply rebuild the pane. Unlike AI Brain's, no label says
        /// a model takes no images: a summary sends none, so the fact would only look like a reason not to choose it.
        /// </summary>
        internal string[] CodexModelOptions(string saved)
        {
            CodingAgentCli cli = _cli;
            List<CodingAgentCli.CodexModelEntry> listed = cli == null ? null : cli.CachedCodexModels();
            var options = new List<string> { SummaryRoute.CodexAutomaticLabel };
            lock (_codexLabelsLock)
            {
                _codexModelByLabel.Clear();
                _codexModelByLabel[SummaryRoute.CodexAutomaticLabel] = "";
                bool savedListed = string.IsNullOrEmpty(saved);
                if (listed != null)
                    foreach (CodingAgentCli.CodexModelEntry entry in listed)
                    {
                        if (entry == null || string.IsNullOrEmpty(entry.Slug)) continue;
                        string label = string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.Slug : entry.DisplayName.Trim();
                        // Two models a catalog names alike (or one named "Automatic") are told apart by their slugs.
                        if (_codexModelByLabel.ContainsKey(label)) label = label + " · " + entry.Slug;
                        if (_codexModelByLabel.ContainsKey(label)) continue;
                        _codexModelByLabel[label] = entry.Slug;
                        options.Add(label);
                        if (string.Equals(entry.Slug, saved, StringComparison.Ordinal)) savedListed = true;
                    }
                if (!savedListed)
                {
                    // Told apart from a listed model whose name happens to read the same.
                    string savedLabel = _codexModelByLabel.ContainsKey(saved) ? saved + " (chosen)" : saved;
                    _codexModelByLabel[savedLabel] = saved;
                    options.Insert(1, savedLabel);
                }
            }
            return options.ToArray();
        }

        /// <summary>The label <see cref="CodexModelOptions"/> gave this slug at the last rebuild, or the slug itself.</summary>
        internal string CodexModelLabel(string slug)
        {
            string value = slug ?? "";
            lock (_codexLabelsLock)
                foreach (KeyValuePair<string, string> kv in _codexModelByLabel)
                    if (string.Equals(kv.Value, value, StringComparison.Ordinal)) return kv.Key;
            return value.Length == 0 ? SummaryRoute.CodexAutomaticLabel : value;
        }

        /// <summary>The slug for a Codex dropdown label ("" for Automatic), or null for text that is no option.</summary>
        internal string CodexModelForLabel(string label)
        {
            string text = (label ?? "").Trim();
            if (text.Length == 0) return null;
            string slug;
            lock (_codexLabelsLock)
                if (_codexModelByLabel.TryGetValue(text, out slug)) return slug;
            return null;
        }

        /// <summary>The SAVED choice for <paramref name="agent"/> as the card and the Status line say it: "sonnet at medium
        /// effort", "Claude Code's default model at medium effort", "vision-second at low effort", or Codex's automatic pick,
        /// "automatic pick (gpt-6.1-sol) at low effort" where <paramref name="details"/> name the pick and "automatic pick at
        /// low effort" where they do not. One phrasing in every row since round 3 (AI Brain's CodexPickPhrase; the second
        /// on-screen walk read "gpt-6.1-sol, the first model this Codex lists, at low effort" in the CLI row and "its
        /// automatic pick at low effort" in the Status line). A summary sends no image, so only the text pick is named.</summary>
        private string CliChoicePhrase(CodingAgentKind agent, CodingAgentCli.CliDetails details)
        {
            if (agent == CodingAgentKind.None) return "";
            string model = SummaryRoute.ModelFor(_settings, agent);
            string at = " at " + SummaryRoute.EffortFor(_settings, agent) + " effort";
            if (agent == CodingAgentKind.Claude) return (model.Length > 0 ? model : "Claude Code's default model") + at;
            if (model.Length > 0) return model + at;
            return (details != null && details.TextModel != null ? "automatic pick (" + details.TextModel + ")" : "automatic pick") + at;
        }

        /// <summary>What answered last on this CLI, the last real call of this module's runner (a summary; never a Validate,
        /// round 2, whose answer is the card's Status row's), for the card's CLI row ("; last answered on X at medium
        /// effort") or the Status line (", last answered on X"), or "" before anything has answered this session. Worded by
        /// the runner (CodingAgentCliText.LastAnsweredOn), AI Brain's rows too, so a fallback or an asked-for note is said
        /// the same way in every row (review finding F10: the Status line had dropped the fallback), and an answer to a call
        /// that asked for another model or effort than the one saved says what that call asked for (F13: Summarize a
        /// transcript runs on the choice on screen, so the Status line could pair a saved choice with another request's
        /// answer and read as a model swap).</summary>
        private string LastAnsweredPhrase(CodingAgentKind agent, bool shortForm)
        {
            CodingAgentCli cli = _cli;
            CliAnswer last = cli == null || agent == CodingAgentKind.None ? null : cli.LastAnswered(agent);
            string on = CodingAgentCliText.LastAnsweredOn(agent, last, SummaryRoute.ModelFor(_settings, agent),
                SummaryRoute.EffortFor(_settings, agent), !shortForm);
            return on.Length == 0 ? "" : (shortForm ? ", last answered " : "; last answered ") + on;
        }

        /// <summary>What the "signed in as" row of <paramref name="agent"/>, when it is not the saved CLI, says before anything
        /// has read it: the step that reads it, true whichever CLI the radio shows (round 3, the second on-screen walk: "Not
        /// checked yet. Press Validate." stood in Codex's greyed row while Claude Code was chosen, and pressing Validate then
        /// checked Claude Code). AI Brain's words, with this pane's radio.</summary>
        internal static string CliAccountNotReadYet(CodingAgentKind agent)
        {
            return "Not checked yet. Choose " + CodingAgents.ChoiceLabel(agent) + " under \"Summary runs on\", then press Validate.";
        }

        /// <summary>The card's "signed in as" row for <paramref name="agent"/>, one row per CLI since 2.3.0's round 2 (AI
        /// Brain's CliAccountLine): the SAVED CLI's from the runner's cache, refreshed behind as before; another CLI's is
        /// what was last read of it, and no read is started for it, so a pane open, a local user's included, starts no CLI
        /// the user did not choose. A Validate on it reads it.</summary>
        private string CliAccountLine(CodingAgentKind agent, CodingAgentKind saved)
        {
            CodingAgentCli cli = _cli;
            if (agent == CodingAgentKind.None || cli == null) return "";
            bool isSaved = agent == saved;
            CodingAgentCli.CliDetails details = isSaved ? cli.CachedDetails(agent) : cli.KeptDetails(agent);
            if (details == null) return isSaved ? "Checking…" : CliAccountNotReadYet(agent);
            // The CLI row says a saved CLI is not installed; nothing else says it of the other one.
            return details.Installed ? details.SignedIn : isSaved ? "" : CodingAgentCliText.NotInstalledRow(agent);
        }

        /// <summary>After an Apply: each CLI's last Validate goes when the model or effort now saved for that CLI is not the
        /// one it tested (round 3, AI Brain's ForgetValidationsOfReplacedChoices, and why), so the card's Status row never
        /// shows a tick for a choice no longer in use; a choice validated on screen and then applied as it was keeps it.</summary>
        private void ForgetValidationsOfReplacedChoices()
        {
            CodingAgentCli cli = _cli;
            if (cli == null) return;
            foreach (CodingAgentKind agent in new[] { CodingAgentKind.Claude, CodingAgentKind.Codex })
                cli.ForgetValidationUnlessTested(agent, SummaryRoute.ModelFor(_settings, agent), SummaryRoute.EffortFor(_settings, agent));
        }

        /// <summary>The card's "Status" row: the most recent Validate of EITHER CLI this session, naming the CLI it tested
        /// (round 2), so a pending Codex Validate never sits under an older Claude Code tick.</summary>
        private string CliStatusLine()
        {
            string last = _cli == null ? null : _cli.LatestValidation();
            return last ?? "Not validated yet. Press Validate.";
        }

        /// <summary>The runner, for the self-test.</summary>
        internal CodingAgentCli CliRunnerForSelfTest { get { return _cli; } }

        // --- tray ------------------------------------------------------------------------------------

        // Tray-item icons (TrayItem.IconPng): raw PNG bytes from this module's own embedded resources, so the
        // base renders them without the ABI depending on System.Drawing. Null on any failure, which degrades
        // to an icon-less entry rather than breaking the tray.
        private static byte[] LoadIconResource(string fileName)
        {
            return EmbeddedResources.LoadBytes(typeof(RemembranceModule).Assembly, fileName);
        }

        private TrayItem BuildRecordTrayItem()
        {
            return new TrayItem
            {
                Group = 45,
                Order = 10,
                IconPng = LoadIconResource("recording.png"),
                DynamicText = () => _recording ? ("● Recording: " + _currentBase + " (click to stop)") : "Start recording a meeting",
                Click = ToggleRecording,
            };
        }

        private TrayItem BuildSnapshotTrayItem()
        {
            return new TrayItem
            {
                Group = 45,
                Order = 20,
                IconPng = LoadIconResource("snapshot.png"),
                DynamicText = () => "Snapshot the screen",
                Click = TakeSnapshot,
            };
        }

        // --- self-test -------------------------------------------------------------------------------

        /// <summary>
        /// Run by the app's convention flag: <c>DesktopAICompanion.exe --module-selftest=remembrance</c>, which loads
        /// this module through the REAL loader and calls this by reflection.
        ///
        /// What it covers, in order: capture naming and the purge's shape classification and its walk; the
        /// shared-context parse; whisper asset, model and path selection and the release-list parser; the
        /// summarizer's chunking, parsing and map-reduce coverage; the options pane's round trip; the recorder's
        /// construction, stop, failed-start and nothing-captured paths through fake devices that reproduce
        /// NAudio's threading (RecorderSelfCheck); the module's own stop paths, the shutdown flush, the snapshot
        /// hotkey off the UI thread, whisper's time limit, and the installer's lookup, download and pull bounds
        /// against scripted HTTP handlers; then the pane's actions pressed through their own delegates with what is
        /// on screen, and Apply keeping a write that landed while the pane was open (BUG-013). NO real device and NO
        /// network: device capture cannot run on a CI
        /// runner or under RDP, and a test that reached the network would fail for reasons that are not this
        /// module's fault, so devices and servers are stood in for through the seams the production code
        /// exposes. (This summary promised "the pure decision logic only ... Deliberately NO audio" until
        /// R-039, some 330 lines after that stopped being true.) The live capture and download paths are
        /// verified by hand; this is the regression net around everything that can be checked deterministically.
        ///
        /// THE WHOLE RUN RECORDS INTO SCRATCH (N-remembrance-test-documents-01, 2026-10-29). Documents\Remembrance, what a
        /// blank storage location means, is the Documents known folder, which neither DESKTOP_AI_COMPANION_DATA_ROOT nor
        /// TEMP redirects and which is often inside OneDrive, so any check, or any mutant of one, whose capture fell back
        /// to it wrote into the owner's real folder: 46 synthetic files were found there. Both seams that resolve it,
        /// <see cref="DocumentsRoot"/> and CaptureStore.DefaultRootSource, point at a per-run folder under TEMP from the
        /// first check to the last and are put back in a finally, here rather than in each check, so a check added later,
        /// or a mutant that sends recordings to the default, cannot reach the real folder either. The production default
        /// is unchanged, and a WITNESS says so. The runners watch the real folder from outside as well
        /// (tests\Test-ModuleSelfTests.ps1, tests\mutate-selftest-guards.py), because a seam is only as good as the code
        /// that goes through it.
        /// </summary>
        public static bool SelfTest(out string detail)
        {
            string documentsScratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-documents-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string documents = System.IO.Path.Combine(documentsScratch, "Remembrance");
            Func<string> savedDocuments = DocumentsRoot;
            Func<string> savedDefault = CaptureStore.DefaultRootSource;
            DocumentsRoot = delegate { return documents; };
            CaptureStore.DefaultRootSource = delegate { return documents; };
            try
            {
                var sb = new System.Text.StringBuilder();
                bool ok = true;
                Action<string, bool> check = (name, condition) =>
                {
                    sb.AppendLine((condition ? "PASS: " : "FAIL: ") + name);
                    if (!condition) ok = false;
                };
                SelfCheckScratchDocuments(check, documents, savedDocuments, savedDefault);
                string rest;
                bool restOk = SelfTestInScratchDocuments(out rest);
                sb.Append(rest);
                detail = sb.ToString();
                return ok && restOk;
            }
            finally
            {
                DocumentsRoot = savedDocuments;
                CaptureStore.DefaultRootSource = savedDefault;
                try { if (System.IO.Directory.Exists(documentsScratch)) System.IO.Directory.Delete(documentsScratch, true); }
                catch { }
            }
        }

        /// <summary>
        /// N-remembrance-test-documents-01: for this run, both seams resolve to the per-run folder, and a blank CaptureStore
        /// root with them; outside it, both are still Documents\Remembrance. The known folder is read for the witness and
        /// nothing under it is touched.
        /// </summary>
        private static void SelfCheckScratchDocuments(Action<string, bool> check, string documents, Func<string> savedDocuments,
            Func<string> savedDefault)
        {
            check("scratch Documents: the blank storage location's folder (DocumentsRoot) is this run's scratch folder: " +
                  DocumentsRoot(),
                string.Equals(DocumentsRoot(), documents, StringComparison.Ordinal));
            check("scratch Documents: CaptureStore's default root, which a blank root resolves to, is this run's scratch folder: " +
                  new CaptureStore("  ", FolderLayout.PerCapture).Root,
                string.Equals(CaptureStore.DefaultRoot(), documents, StringComparison.Ordinal) &&
                string.Equals(new CaptureStore("", FolderLayout.PerCapture).Root, documents, StringComparison.Ordinal) &&
                string.Equals(new CaptureStore("  ", FolderLayout.ByDate).Root, documents, StringComparison.Ordinal));
            // The known folder read here, never through CaptureStore.RemembranceUnder, so the witness does not share the code
            // it witnesses; a missing Documents is null on both sides (N-modules-fixes-02).
            string known = null;
            try
            {
                string knownDocuments = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (!string.IsNullOrEmpty(knownDocuments)) known = System.IO.Path.Combine(knownDocuments, "Remembrance");
            }
            catch (Exception) { known = null; }
            check("WITNESS scratch Documents: outside the self-test both defaults are still Documents\\Remembrance, the known folder",
                savedDocuments != null && savedDefault != null &&
                string.Equals(savedDocuments(), known, StringComparison.Ordinal) &&
                string.Equals(savedDefault(), known, StringComparison.Ordinal) &&
                !string.Equals(known, documents, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Every check but the scratch-Documents ones, run inside <see cref="SelfTest"/>'s swap.</summary>
        private static bool SelfTestInScratchDocuments(out string detail)
        {
            var sb = new System.Text.StringBuilder();
            bool ok = true;

            Action<string, bool> check = (name, condition) =>
            {
                sb.AppendLine((condition ? "PASS: " : "FAIL: ") + name);
                if (!condition) ok = false;
            };

            // ---- CaptureStore: names and what the purge may delete ----
            check("Sanitize strips path separators", CaptureStore.Sanitize("a/b\\c:d") == "a_b_c_d");
            check("Sanitize trims and survives an empty name", CaptureStore.Sanitize("   ") == "");
            check("Sanitize caps very long names", CaptureStore.Sanitize(new string('x', 400)).Length <= 120);
            check("audio is ephemeral", CaptureStore.IsEphemeral(@"c:\x\recording.wav"));
            check("snapshots are ephemeral", CaptureStore.IsEphemeral(@"c:\x\snap 1.png"));
            check("transcripts are NEVER purged", !CaptureStore.IsEphemeral(@"c:\x\recording.transcript.txt"));
            check("summaries are NEVER purged", !CaptureStore.IsEphemeral(@"c:\x\recording.summary.txt"));
            // 2.9.0 (2026-10-29): summaries are written as Markdown; a pre-2.9.0 .summary.txt is still a summary everywhere.
            check("summary: new summaries are .summary.md, and the purge keeps them",
                CaptureStore.SummarySuffix == ".summary.md" && !CaptureStore.IsEphemeral(@"c:\x\recording.summary.md"));
            check("summary: both endings are summaries, in any case; a plain .md note is not",
                CaptureStore.IsSummaryPath(@"c:\x\old.summary.txt") && CaptureStore.IsSummaryPath(@"c:\x\new.Summary.MD") &&
                !CaptureStore.IsSummaryPath(@"c:\x\notes.md"));
            check("summary: a .summary.md and a pre-2.9.0 .summary.txt both name their follow-up and their transcript",
                FollowUp.PathFor(@"c:\x\a.summary.md") == @"c:\x\a - follow-up.md" && FollowUp.PathFor(@"c:\x\b.summary.txt") == @"c:\x\b - follow-up.md" &&
                FollowUp.TranscriptPathFor(@"c:\x\a.summary.md") == @"c:\x\a.transcript.txt" && FollowUp.PathFor(@"c:\x\notes.md") == null);
            check("an unknown file is left alone", !CaptureStore.IsEphemeral(@"c:\x\notes.docx"));

            // BOTH GATES, not just IsEphemeral. PurgeOneDirectory requires IsEphemeral AND
            // NamesThisModuleWrites, and until 2026-09-27 the second had no assertion anywhere in the
            // repo. That is exactly how the standalone snapshot went unpurged for so long: IsEphemeral
            // says yes to it -- the fixture above even uses "snap 1.png" -- while the root gate said no,
            // so the promise of a 72-hour retention quietly did not cover the ordinary way to use the
            // snapshot hotkey.
            // EVERY POSITIVE HERE IS A NAME THE MODULE ACTUALLY WRITES. Three of these used to be names
            // nothing produces -- "snap 1.png", "sprint review - snap 1.png" and "sprint review.wav" --
            // because "1" is not a timestamp and a flat recording is always "<meeting> - <stamp>.wav".
            // Asserting that the gate says yes to a shape nothing produces is what made three loose
            // branches look tested while they matched any snap*.png, any .wav, and "holiday - snapshot.png".
            check("a root snapshot from the hotkey IS ours to purge",
                CaptureStore.NamesThisModuleWrites("snap 2026-09-27 12-00-00.png", false));
            check("a snapshot inside a capture folder IS ours to purge",
                CaptureStore.NamesThisModuleWrites("snap 2026-09-27 12-00-00.png", true));
            check("a recording inside a capture folder IS ours to purge",
                CaptureStore.NamesThisModuleWrites("recording.wav", true));
            check("a flat-mode snapshot IS ours to purge",
                CaptureStore.NamesThisModuleWrites(
                    "sprint review - 2026-09-27 12-00-00 - snap 2026-09-27 12-05-00.png", false));
            check("a flat-mode recording IS ours to purge",
                CaptureStore.NamesThisModuleWrites("sprint review - 2026-09-27 12-00-00.wav", false));
            check("a flat-mode recording with no meeting name IS ours to purge",
                CaptureStore.NamesThisModuleWrites("2026-09-27 12-00-00.wav", false));
            // The SCRATCH tracks AudioRecorder writes beside a recording in flight. The normal stop deletes
            // them after the mix; every abnormal end -- a crash, a Restart Manager kill, an exit inside the
            // mix window, a start that failed half-way -- left them for ever, because until 2026-09-29 this
            // gate knew neither name in either mode (F171).
            check("a system scratch track inside a capture folder IS ours to purge",
                CaptureStore.NamesThisModuleWrites("recording.system.wav", true));
            check("a microphone scratch track inside a capture folder IS ours to purge",
                CaptureStore.NamesThisModuleWrites("recording.mic.wav", true));
            check("a flat-mode system scratch track IS ours to purge",
                CaptureStore.NamesThisModuleWrites("sprint review - 2026-09-27 12-00-00.system.wav", false));
            check("a flat-mode microphone scratch track with no meeting name IS ours to purge",
                CaptureStore.NamesThisModuleWrites("2026-09-27 12-00-00.mic.wav", false));
            // THE OTHER DIRECTION, and it is the one that matters most: storageLocation is free text
            // with a folder picker, so this list decides what gets deleted out of a folder the user
            // chose. A near-miss must NOT qualify. Deletion is File.Delete, not the recycle bin, and it
            // runs a minute after Init and then hourly (F180; this said "on Init" until R-039).
            check("a user's own png that merely starts with 'snap' is NOT ours",
                !CaptureStore.NamesThisModuleWrites("snapshot of my cat.png", false));
            check("'snap ' followed by something that is not a timestamp is NOT ours",
                !CaptureStore.NamesThisModuleWrites("snap holiday photo.png", false));
            // ...and the same two INSIDE a capture folder, which had no negative coverage at all. That
            // branch was `StartsWith("snap") && EndsWith(".png")`, so both of these were deleted from
            // every immediate subdirectory of the root.
            check("a user's own 'snapshot...' png in a subfolder is NOT ours",
                !CaptureStore.NamesThisModuleWrites("snapshot of my cat.png", true));
            check("an unstamped 'snap ...' png in a subfolder is NOT ours",
                !CaptureStore.NamesThisModuleWrites("snap holiday photo.png", true));
            // The widest thing the purge ever matched: a bare .wav test in the root. A user who pointed
            // storageLocation at a folder holding their own audio lost all of it past the window.
            check("a user's own wav is NOT ours, extension alone is not a shape",
                !CaptureStore.NamesThisModuleWrites("interview notes.wav", false));
            check("a wav whose trailing digits are not a timestamp is NOT ours",
                !CaptureStore.NamesThisModuleWrites("track 2026-13-45 99-99-99.wav", false));
            check("'<name> - snapshot.png' is NOT ours; the separator is part of the shape",
                !CaptureStore.NamesThisModuleWrites("my holiday - snapshot.png", false));
            check("a bare recording.wav in the ROOT is not a shape this module writes there",
                !CaptureStore.NamesThisModuleWrites("recording.wav", false));
            check("a bare recording.system.wav in the ROOT is not ours either",
                !CaptureStore.NamesThisModuleWrites("recording.system.wav", false));
            check("a user's own '<name>.system.wav' is NOT ours; the suffix alone is not a shape",
                !CaptureStore.NamesThisModuleWrites("my.system.wav", false));
            check("a user's own '<name>.mic.wav' is NOT ours",
                !CaptureStore.NamesThisModuleWrites("holiday.mic.wav", false));
            check("an unstamped '<name>.mic.wav' inside a capture folder is NOT ours",
                !CaptureStore.NamesThisModuleWrites("interview.mic.wav", true));
            check("a transcript is never ours to purge",
                !CaptureStore.NamesThisModuleWrites("sprint review.transcript.txt", false));
            // THE FOLDER IS A SHAPE TOO (RA-151). Inside a capture folder the shapes are the bare "recording.wav"
            // and its scratch siblings, so the purge descends only into a folder NewCapture would have named;
            // Documents\Zoom\recording.wav is somebody else's however old it is.
            check("a folder named '<meeting> - <stamp>' IS one the purge may descend into",
                CaptureStore.IsCaptureFolderName("Sprint Review - 2026-09-27 12-00-00"));
            check("a folder named '<stamp>' alone IS one too",
                CaptureStore.IsCaptureFolderName("2026-09-27 12-00-00"));
            check("a folder named 'Zoom' is NOT descended into, whatever it holds",
                !CaptureStore.IsCaptureFolderName("Zoom"));
            check("a folder whose trailing digits are not a timestamp is NOT descended into",
                !CaptureStore.IsCaptureFolderName("backup 2026-13-45 99-99-99"));
            // A second snapshot inside one second carries " (2)": a parsed shape, so it is ours to purge and a
            // near-miss is not (RA-156).
            check("a collision-suffixed root snapshot IS ours to purge",
                CaptureStore.NamesThisModuleWrites("snap 2026-09-27 12-00-00 (2).png", false));
            check("a collision-suffixed snapshot inside a capture folder IS ours to purge",
                CaptureStore.NamesThisModuleWrites("snap 2026-09-27 12-00-00 (3).png", true));
            check("a collision-suffixed flat-mode snapshot IS ours to purge",
                CaptureStore.NamesThisModuleWrites(
                    "sprint review - 2026-09-27 12-00-00 - snap 2026-09-27 12-05-00 (2).png", false));
            check("a suffix that is not ' (2)'..' (99)' is NOT ours",
                !CaptureStore.NamesThisModuleWrites("snap 2026-09-27 12-00-00 (x).png", false)
                && !CaptureStore.NamesThisModuleWrites("snap 2026-09-27 12-00-00 (2)(3).png", false)
                && !CaptureStore.NamesThisModuleWrites("snap 2026-09-27 12-00-00 (1).png", false)
                && !CaptureStore.NamesThisModuleWrites("snap 2026-09-27 12-00-00 (100).png", false));

            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-selftest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                // A LOCAL instant, so NewCapture's ToLocalTime is the identity and the expected stamp holds in
                // every zone. As a UTC instant, 09:30Z is 23:30 the previous day at UTC-10 and further west,
                // and both date checks here failed there and only there (F179). The whole stamp is asserted
                // now, not just the date.
                var fixture = new DateTimeOffset(new DateTime(2026, 8, 27, 9, 30, 0, DateTimeKind.Local));
                var withName = new CaptureStore(scratch, FolderLayout.PerCapture);
                CapturePaths named = withName.NewCapture("Sprint Review", fixture);
                check("a named capture uses '<date> <time> <meeting>', to the minute (2.6.0)", named.BaseName == "2026-08-27 09-30 Sprint Review");
                check("folder-per-capture nests the files", named.Audio.Replace('/', '\\').Contains(named.BaseName));
                check("transcript sits beside the audio", named.Transcript.EndsWith(".transcript.txt"));
                check("summary sits beside the transcript", named.Summary.EndsWith(".summary.md"));

                // The by-date layout replaced the flat one (2.0.0); its files keep the flat names.
                var byDay = new CaptureStore(scratch, FolderLayout.ByDate);
                CapturePaths unnamed = byDay.NewCapture("", fixture);
                check("no meeting name falls back to a timestamp", unnamed.BaseName == "2026-08-27 09-30");
                check("by date names its files with the base name, as the flat layout did, not recording.wav",
                    !unnamed.Audio.EndsWith("recording.wav"));

                // The folder a failed start leaves behind (F171): removed only when empty, never otherwise,
                // because it sits in a location the user chose.
                string neverStarted = System.IO.Path.Combine(scratch, "never started - 2026-08-27 09-31-00");
                System.IO.Directory.CreateDirectory(neverStarted);
                check("WITNESS an empty capture folder from a failed start is removed",
                    CaptureStore.TryRemoveEmptyCaptureFolder(neverStarted, out _) && !System.IO.Directory.Exists(neverStarted));
                System.IO.File.WriteAllText(named.Transcript, "kept");
                check("a capture folder with anything in it is kept",
                    !CaptureStore.TryRemoveEmptyCaptureFolder(named.Directory, out _) && System.IO.Directory.Exists(named.Directory));
                check("the capture remembers the instant it started, for the transcript header (RA-166)",
                    named.StartedAt == fixture);

                // ---- two snapshots inside one second get two files (RA-156) ----
                string snapDir = System.IO.Path.Combine(scratch, "snaps");
                System.IO.Directory.CreateDirectory(snapDir);
                string firstSnap = System.IO.Path.Combine(snapDir, "snap 2026-08-27 09-30-00.png");
                check("WITNESS a snapshot path nothing occupies is used as it is",
                    CaptureStore.UniqueSnapshotPath(firstSnap) == firstSnap);
                System.IO.File.WriteAllBytes(firstSnap, new byte[1]);
                string secondSnap = CaptureStore.UniqueSnapshotPath(firstSnap);
                check("a second snapshot in the same second lands beside the first as ' (2)', never over it",
                    secondSnap == System.IO.Path.Combine(snapDir, "snap 2026-08-27 09-30-00 (2).png"));
                System.IO.File.WriteAllBytes(secondSnap, new byte[1]);
                check("...and a third as ' (3)'",
                    CaptureStore.UniqueSnapshotPath(firstSnap) == System.IO.Path.Combine(snapDir, "snap 2026-08-27 09-30-00 (3).png"));
                check("...each of which the purge recognises as this module's, in the root and in a capture folder",
                    CaptureStore.NamesThisModuleWrites(System.IO.Path.GetFileName(secondSnap), false)
                    && CaptureStore.NamesThisModuleWrites(System.IO.Path.GetFileName(secondSnap), true));

                // ---- the purge's walk, end to end (RA-151, R-037) ----
                // A foreign subfolder holding a "recording.wav" older than the window, a capture-named folder
                // holding the same, a capture-named folder holding a scratch and a transcript, one Purge pass.
                // File and folder times are set four days back, the folders' AFTER their files went in, since
                // writing into a folder bumps its own write time.
                string walkRoot = System.IO.Path.Combine(scratch, "walk");
                DateTime fourDaysAgo = DateTime.UtcNow.AddDays(-4);
                string zoom = System.IO.Path.Combine(walkRoot, "Zoom");
                string emptied = System.IO.Path.Combine(walkRoot, "Sprint Review - 2026-08-20 09-30-00");
                string keptFolder = System.IO.Path.Combine(walkRoot, "Sprint Review - 2026-08-21 09-30-00");
                foreach (string d in new[] { zoom, emptied, keptFolder }) System.IO.Directory.CreateDirectory(d);
                string zoomWav = System.IO.Path.Combine(zoom, "recording.wav");
                string emptiedWav = System.IO.Path.Combine(emptied, "recording.wav");
                string keptScratch = System.IO.Path.Combine(keptFolder, "recording.system.wav");
                string keptTranscript = System.IO.Path.Combine(keptFolder, "recording.transcript.txt");
                foreach (string f in new[] { zoomWav, emptiedWav, keptScratch })
                {
                    System.IO.File.WriteAllBytes(f, new byte[64]);
                    System.IO.File.SetLastWriteTimeUtc(f, fourDaysAgo);
                }
                System.IO.File.WriteAllText(keptTranscript, "kept");
                System.IO.File.SetLastWriteTimeUtc(keptTranscript, fourDaysAgo);
                foreach (string d in new[] { zoom, emptied, keptFolder })
                {
                    System.IO.Directory.SetCreationTimeUtc(d, fourDaysAgo);
                    System.IO.Directory.SetLastWriteTimeUtc(d, fourDaysAgo);
                }
                new CaptureStore(walkRoot, FolderLayout.PerCapture).Purge();
                check("a foreign subfolder's recording.wav survives the purge, however old",
                    System.IO.File.Exists(zoomWav));
                check("WITNESS a capture folder's old recording.wav is purged",
                    !System.IO.File.Exists(emptiedWav));
                check("a capture folder the purge has emptied is removed with its last file",
                    !System.IO.Directory.Exists(emptied));
                check("WITNESS a capture folder still holding a transcript stays: scratch purged, transcript kept",
                    System.IO.Directory.Exists(keptFolder) && System.IO.File.Exists(keptTranscript)
                    && !System.IO.File.Exists(keptScratch));
                string young = System.IO.Path.Combine(walkRoot, "Sprint Review - 2026-08-22 09-30-00");
                System.IO.Directory.CreateDirectory(young);
                new CaptureStore(walkRoot, FolderLayout.PerCapture).Purge();
                check("an empty capture folder younger than the window is left alone",
                    System.IO.Directory.Exists(young));
            }
            catch (Exception ex) { check("CaptureStore paths: " + ex.Message, false); }
            finally
            {
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }

            // ---- MeetingContext: the Reminder module's shared-context publish ----
            MeetingContext empty = MeetingContext.Parse(null);
            check("no published context yields an empty meeting", empty.Name == "" && empty.Attendees.Count == 0);
            check("malformed JSON does not throw", MeetingContext.Parse("{ not json").Name == "");
            MeetingContext parsed = MeetingContext.Parse(
                "{\"name\":\"Standup\",\"location\":\"Teams\",\"attendees\":[{\"name\":\"Ada\",\"status\":\"accepted\"},{\"name\":\"Bo\"}]}");
            check("meeting name is read", parsed.Name == "Standup");
            check("location is read", parsed.Location == "Teams");
            check("an attendee status is appended", parsed.Attendees.Contains("Ada (accepted)"));
            check("an attendee without a status is bare", parsed.Attendees.Contains("Bo"));

            // ---- WhisperInstaller: selection logic ----
            check("the default model is supported", WhisperInstaller.IsSupportedModel(WhisperInstaller.DefaultModelId));

            // ---- a transcription failure must say WHICH failure ----
            // Six distinct paths used to return the same empty string, so all six printed "Whisper is not
            // configured" -- including the ones where it demonstrably IS configured. A truncated
            // ggml-base.en.bin adopted through "Browse for a model" passes every File.Exists on the way
            // in; whisper-cli is the only thing that knows it is bad, and it says so on stderr, which was
            // read and dropped on the floor.
            check("WITNESS a non-zero exit reports whisper's own reason",
                Transcriber.DescribeExit(1, "whisper_init: loading model\nerror: failed to load model")
                    .IndexOf("failed to load model", StringComparison.Ordinal) >= 0);
            check("...and names the exit code, so a silent tool is still identifiable",
                Transcriber.DescribeExit(3, "").IndexOf("3", StringComparison.Ordinal) >= 0);
            check("a run that failed for its own reasons does not borrow the setup message",
                Transcriber.DescribeExit(1, "  ").IndexOf("not configured", StringComparison.Ordinal) < 0);
            check("CRLF stderr is handled, so a Windows tool's last line is not blank",
                Transcriber.DescribeExit(2, "first\r\nerror: bad model\r\n")
                    .IndexOf("error: bad model", StringComparison.Ordinal) >= 0);
            check("an unknown model falls back to the default",
                WhisperInstaller.ResolveModelId("ggml-nonsense.bin") == WhisperInstaller.DefaultModelId);
            check("the model URL is the whisper.cpp HF repo",
                WhisperInstaller.ModelUrl("ggml-tiny.en.bin") ==
                "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-tiny.en.bin");
            check("the exact x64 asset wins",
                WhisperInstaller.PickAssetName(new[] { "whisper-bin-Win32.zip", "whisper-bin-x64.zip", "source.zip" })
                == "whisper-bin-x64.zip");
            check("a renamed bin-x64 zip is still found",
                WhisperInstaller.PickAssetName(new[] { "whisper-v1.2-bin-x64.zip", "source.zip" })
                == "whisper-v1.2-bin-x64.zip");
            check("no x64 asset returns null",
                WhisperInstaller.PickAssetName(new[] { "whisper-bin-Win32.zip", "source.tar.gz" }) == null);
            check("a sha256 digest is parsed",
                WhisperInstaller.ParseSha256("sha256:" + new string('a', 64)) == new string('a', 64));
            check("a non-sha256 digest is ignored", WhisperInstaller.ParseSha256("md5:abc") == null);
            check("a truncated digest is ignored", WhisperInstaller.ParseSha256("sha256:abc") == null);
            check("an absent digest is ignored, not an error", WhisperInstaller.ParseSha256(null) == null);
            // Through the LIST parser, the production path (F185). ParseReleaseJson was the releases/latest era's
            // entry point and these checks were its only readers, so the suite's one digest assertion witnessed a
            // path InstallAsync no longer took; its no-assets and garbage cases are the list parser's below.
            WhisperInstaller.ReleaseAsset release = WhisperInstaller.ParseReleaseListJson(
                "[{\"assets\":[{\"name\":\"whisper-bin-x64.zip\",\"browser_download_url\":\"https://example.invalid/w.zip\"," +
                "\"digest\":\"sha256:" + new string('b', 64) + "\"}]}]");
            check("release JSON yields the asset url", release != null && release.Url == "https://example.invalid/w.zip");
            check("release JSON yields the digest", release != null && release.Digest != null && release.Digest.StartsWith("sha256:"));
            // ---- the release LIST, which is what upstream actually publishes to ----
            // Broke in the field on 2026-09-20. whisper.cpp tags asset-less semantic releases
            // (v1.9.4) alongside the bXXXX builds that carry the Windows zips, and GitHub calls the
            // former "latest" -- so releases/latest answered 200 with an empty assets array and the
            // module told the user it had been rate-limited. Both halves are asserted: that an
            // asset-less release is stepped over rather than ending the search, and that the failure
            // message stops claiming a throttle it has no evidence for.
            WhisperInstaller.ReleaseAsset fromList = WhisperInstaller.ParseReleaseListJson(
                "[{\"tag_name\":\"v1.9.4\",\"assets\":[]},{\"tag_name\":\"b5130\",\"assets\":[{\"name\":\"whisper-bin-Win32.zip\",\"browser_download_url\":\"https://example.invalid/32.zip\"},{\"name\":\"whisper-bin-x64.zip\",\"browser_download_url\":\"https://example.invalid/64.zip\"}]}]");
            check("WITNESS an asset-less release is skipped, not treated as the answer",
                fromList != null && fromList.Url == "https://example.invalid/64.zip");
            check("a list where nothing carries a Windows build yields null",
                WhisperInstaller.ParseReleaseListJson(
                    "[{\"tag_name\":\"v1\",\"assets\":[]},{\"tag_name\":\"v2\",\"assets\":[]}]") == null);
            check("a single release object is not mistaken for a list",
                WhisperInstaller.ParseReleaseListJson("{\"assets\":[]}") == null);
            check("garbage yields null rather than throwing",
                WhisperInstaller.ParseReleaseListJson("nope") == null);

            check("WITNESS a throttle is only claimed when the quota is actually spent",
                WhisperInstaller.DescribeHttpFailure(403, "0").Contains("rate-limiting"));
            check("WITNESS a 403 with quota left does NOT blame rate limiting",
                !WhisperInstaller.DescribeHttpFailure(403, "57").Contains("rate-limiting"));
            check("an unexpected status reports the status it saw",
                WhisperInstaller.DescribeHttpFailure(500, null).Contains("500"));
            check("a missing rate-limit header is not read as a spent quota",
                !WhisperInstaller.DescribeHttpFailure(403, null).Contains("rate-limiting"));
            // ---- the download button opens the right two pages -----------------------
            // The model link has to FOLLOW the dropdown. A fixed link would quietly send someone
            // to a different model than "Set up Whisper for me" would have fetched, and nothing
            // on the pane would contradict it -- the file would simply be the wrong size and the
            // transcription slower or worse than they chose.
            {
                var linkHost = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                using (var linkStore =
                           new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage("remembrance-links"))
                {
                    linkHost.UseStorage("remembrance", linkStore);
                    // Seeded like the other module instances in this method: Init no longer purges (F180),
                    // and this block still must not sit one purge-timer tick from the user's real folder.
                    linkHost.SettingsFor(Id).Set("storageLocation", linkStore.DataDirectory);
                    var linkModule = new RemembranceModule();
                    linkModule.Init(linkHost);

                    linkModule._settings.Set("whisperModelChoice", "ggml-small.en.bin");
                    linkModule._settings.Save();
                    // ClearOpenedLinks, not OpenedLinks.Clear(): the fake hands out snapshots since
                    // 2026-09-30 (N-remembrance-01), so a Clear() on the property cleared a copy.
                    linkHost.ClearOpenedLinks();
                    string said = linkModule.OpenWhisperDownloadsForSelfTest();

                    check("WITNESS the button opens exactly two pages, not one and not a guess",
                        linkHost.OpenedLinks.Count == 2);
                    check("WITNESS one of them is the human releases page, not the JSON API",
                        linkHost.OpenedLinks.Contains(WhisperInstaller.ReleasesPageUrl)
                        && WhisperInstaller.ReleasesPageUrl.IndexOf("api.github.com",
                               StringComparison.OrdinalIgnoreCase) < 0);
                    // The LIST, not /latest. GitHub's "latest" is the newest non-prerelease tag and upstream
                    // marks the builds that carry the Windows zips as pre-releases, so /latest is asset-less
                    // for good; the line above only asked for "not the API", which /latest satisfied (F183).
                    check("the human releases link is the LIST, not /latest, which upstream leaves asset-less",
                        WhisperInstaller.ReleasesPageUrl.EndsWith("/releases", StringComparison.Ordinal)
                        && !WhisperInstaller.ReleasesPageUrl.EndsWith("/latest", StringComparison.Ordinal)
                        && WhisperInstaller.ReleasesPageUrl.IndexOf("/tag/", StringComparison.Ordinal) < 0);
                    check("...and the success text names the file to take from that list",
                        said.IndexOf("whisper-bin-x64.zip", StringComparison.Ordinal) >= 0);
                    check("WITNESS the model link FOLLOWS the dropdown rather than being fixed",
                        linkHost.OpenedLinks.Contains(
                            WhisperInstaller.ModelUrl("ggml-small.en.bin")));

                    // And it changes when the choice changes, which is the half that would still
                    // pass against a hardcoded link if only the line above were asserted.
                    linkModule._settings.Set("whisperModelChoice", "ggml-tiny.en.bin");
                    linkModule._settings.Save();
                    linkHost.ClearOpenedLinks();
                    linkModule.OpenWhisperDownloadsForSelfTest();
                    check("WITNESS ...and it tracks a CHANGED choice",
                        linkHost.OpenedLinks.Contains(WhisperInstaller.ModelUrl("ggml-tiny.en.bin"))
                        && !linkHost.OpenedLinks.Contains(
                               WhisperInstaller.ModelUrl("ggml-small.en.bin")));

                    check("the result names both pages, since a browser opening behind the "
                          + "options window is easy to miss",
                        said.IndexOf("huggingface", StringComparison.OrdinalIgnoreCase) >= 0
                        && said.IndexOf("github", StringComparison.OrdinalIgnoreCase) >= 0);
                    linkModule.Shutdown();
                }
            }

            // ---- a blocked download must become an instruction ----------------------
            // Diagnosed across two machines 2026-09-22: Defender Network Protection terminates
            // the connection, the module reported a TLS chain, and the pane became a dead end
            // even though the two Browse buttons on it make the feature work anyway. Those buttons are the Browse inside
            // the two Whisper path fields since R2 (lane feature/layout-remembrance), and the advice names them so.
            var aborted = new System.Net.Http.HttpRequestException(
                "The SSL connection could not be established, see inner exception.",
                new System.Security.Authentication.AuthenticationException(
                    "Unable to read data from the transport connection.",
                    new System.Net.Sockets.SocketException(10053)));
            check("WITNESS a locally aborted connection is recognised as one",
                WhisperInstaller.IsConnectionAborted(aborted));

            string abortedText = WhisperInstaller.DescribeFetchFailure("Could not reach GitHub: ", aborted);
            check("WITNESS ...and the message names the way out rather than stopping at the error",
                abortedText.Contains(WhisperInstaller.ChooseFilesByHand));
            check("WITNESS ...and still carries the underlying cause, not just the advice",
                abortedText.Contains("transport connection"));

            // The converse, because advice on every failure is noise rather than help. A 404 is
            // not endpoint protection and must not be dressed up as it.
            var notAborted = new System.Net.Http.HttpRequestException("404 (Not Found)");
            check("WITNESS an ordinary failure is NOT blamed on endpoint protection",
                !WhisperInstaller.IsConnectionAborted(notAborted)
                && !WhisperInstaller.DescribeFetchFailure("", notAborted).Contains(WhisperInstaller.ChooseFilesByHand));

            // The registry read is machine-dependent, so what is pinned is the MEANING of a value (RA-163). The
            // line this replaces, "answers without throwing", could fail only on a value outside 0..2 already
            // sitting in this machine's registry, and no change to the method reached FAIL. The order of the two keys is
            // pinned below on chosen values, never on this machine's own.
            check("a DWORD 1 reads as Network Protection ON", WhisperInstaller.InterpretNetworkProtectionValue(1) == 1);
            check("the decimal string '2' reads as audit mode", WhisperInstaller.InterpretNetworkProtectionValue("2") == 2);
            check("WITNESS 0 reads as off", WhisperInstaller.InterpretNetworkProtectionValue(0) == 0);
            check("a value outside 0..2 reads as unknown, not as a policy state",
                WhisperInstaller.InterpretNetworkProtectionValue(7) == null
                && WhisperInstaller.InterpretNetworkProtectionValue(-1) == null);
            check("bytes, words and null read as unknown",
                WhisperInstaller.InterpretNetworkProtectionValue(new byte[] { 1 }) == null
                && WhisperInstaller.InterpretNetworkProtectionValue("on") == null
                && WhisperInstaller.InterpretNetworkProtectionValue(null) == null);
            // The ORDER of the read, on values chosen here (N-audit-1106-283). This replaced a WITNESS that read this
            // machine's registry and asserted the answer was 0..2 or null, which is all the method can return.
            Func<object, object, Func<string, object>> keysHolding = delegate(object policy, object effective)
            {
                return key => string.Equals(key, WhisperInstaller.NetworkProtectionKeys[0], StringComparison.Ordinal) ? policy : effective;
            };
            check("Network Protection: the policy key is read first",
                WhisperInstaller.NetworkProtectionKeys.Length == 2
                && WhisperInstaller.NetworkProtectionKeys[0].StartsWith(@"SOFTWARE\Policies\", StringComparison.Ordinal));
            check("Network Protection: a managed machine's policy value wins over the effective one",
                WhisperInstaller.NetworkProtectionStateFrom(keysHolding(1, 0)) == 1);
            check("Network Protection: with no policy value, or one it does not understand, the effective value is read",
                WhisperInstaller.NetworkProtectionStateFrom(keysHolding(null, 2)) == 2
                && WhisperInstaller.NetworkProtectionStateFrom(keysHolding("on", 1)) == 1);
            check("Network Protection: a key that cannot be read is passed over",
                WhisperInstaller.NetworkProtectionStateFrom(delegate(string key)
                {
                    if (key == WhisperInstaller.NetworkProtectionKeys[0]) throw new System.Security.SecurityException("denied");
                    return 1;
                }) == 1);
            check("WITNESS Network Protection: neither key holding a value reads as unknown",
                WhisperInstaller.NetworkProtectionStateFrom(keysHolding(null, null)) == null);

            check("the install root is under the module's own storage",
                WhisperInstaller.InstallRoot(@"c:\data\remembrance").Replace('/', '\\') == @"c:\data\remembrance\whisper");
            check("probing includes the DevToolbox location",
                WhisperInstaller.ProbeRoots(@"c:\data\remembrance").Any(p => p.IndexOf("DevToolbox", StringComparison.OrdinalIgnoreCase) >= 0));

            // ---- an install that failed its run check is not adopted (RA-167) ----
            // Over an explicit root list, so nothing here walks the machine's own DevToolbox install.
            string detectScratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-detect-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                string installRoot = WhisperInstaller.InstallRoot(detectScratch);
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(installRoot, "bin"));
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(installRoot, "models"));
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(installRoot, "bin", "whisper-cli.exe"), new byte[16]);
                // FindModel wants more than 10 MB behind a .bin; SetLength is milliseconds.
                using (System.IO.FileStream model = System.IO.File.Create(
                           System.IO.Path.Combine(installRoot, "models", "ggml-base.en.bin")))
                    model.SetLength(11L * 1024 * 1024);
                string foundExe, foundModel;
                check("WITNESS a root holding whisper-cli.exe and a model is detected",
                    WhisperInstaller.TryDetectIn(new[] { installRoot }, out foundExe, out foundModel)
                    && foundExe != null && foundModel != null && foundModel.EndsWith("ggml-base.en.bin", StringComparison.Ordinal));
                WhisperInstaller.MarkUnverified(installRoot, "whisper-cli exited 3 -- simulated");
                check("WITNESS the marker names the failure and what to do about it",
                    System.IO.File.ReadAllText(System.IO.Path.Combine(installRoot, WhisperInstaller.UnverifiedMarkerName))
                        .Contains("exited 3"));
                check("an install that failed its run check is passed over by detection, exe and model both",
                    !WhisperInstaller.TryDetectIn(new[] { installRoot }, out foundExe, out foundModel)
                    && foundExe == null && foundModel == null);
                WhisperInstaller.ClearUnverified(installRoot);
                check("WITNESS ...and is adopted again once a later check has passed and cleared the marker",
                    WhisperInstaller.TryDetectIn(new[] { installRoot }, out foundExe, out foundModel));
            }
            catch (Exception ex) { check("unverified install: " + ex.Message, false); }
            finally
            {
                try { if (System.IO.Directory.Exists(detectScratch)) System.IO.Directory.Delete(detectScratch, true); } catch { }
            }

            // ---- "Set up Whisper for me" follows the dropdown once something is detected (RA-158) ----
            check("nothing detected: the whole install",
                WhisperInstaller.PlanSetup(false, null, "ggml-base.en.bin") == WhisperInstaller.SetupStep.InstallEverything);
            check("WITNESS a detected pair carrying the chosen model is adopted as already installed",
                WhisperInstaller.PlanSetup(true, @"c:\w\models\ggml-base.en.bin", "ggml-base.en.bin")
                == WhisperInstaller.SetupStep.AdoptDetected);
            check("a detected pair whose model is not the one chosen fetches the chosen model, keeping the exe",
                WhisperInstaller.PlanSetup(true, @"c:\w\models\ggml-base.en.bin", "ggml-small.en.bin")
                == WhisperInstaller.SetupStep.FetchChosenModel);
            check("the model comparison is by file name, case-insensitively",
                WhisperInstaller.PlanSetup(true, @"C:\W\MODELS\GGML-SMALL.EN.BIN", "ggml-small.en.bin")
                == WhisperInstaller.SetupStep.AdoptDetected);

            // ---- OllamaSummarizer: model filtering, chunking, parsing ----
            check("a completion model is offered", OllamaSummarizer.LooksGenerative("dolphin3:latest", new[] { "completion", "tools" }));
            check("an embedding model is refused", !OllamaSummarizer.LooksGenerative("bge-m3:latest", new[] { "embedding" }));
            check("embedding names are refused with no capability data",
                !OllamaSummarizer.LooksGenerative("qwen3-embedding:0.6b", null));
            check("a normal name is offered with no capability data",
                OllamaSummarizer.LooksGenerative("mistral:7b", null));
            check("capabilities outrank the name heuristic",
                OllamaSummarizer.LooksGenerative("embeddinggemma-chat", new[] { "completion" }));
            check("a blank name is refused", !OllamaSummarizer.LooksGenerative("", null));

            IReadOnlyList<string> parsedModels = OllamaSummarizer.ParseModels(
                "{\"models\":[{\"name\":\"a:1\",\"capabilities\":[\"completion\"]}," +
                "{\"name\":\"b:1\",\"capabilities\":[\"embedding\"]}]}");
            check("the tags list keeps only generative models",
                parsedModels.Count == 1 && parsedModels[0] == "a:1");

            check("a short transcript is one chunk", OllamaSummarizer.Chunk("hello there", 6000).Count == 1);
            check("an empty transcript is no chunks", OllamaSummarizer.Chunk("   ", 6000).Count == 0);
            IReadOnlyList<string> many = OllamaSummarizer.Chunk(
                string.Join("\n", Enumerable.Repeat("a line of meeting talk", 600)), 2000);
            check("a long transcript splits into several chunks", many.Count > 1);
            check("no chunk exceeds the limit", many.All(c => c.Length <= 2000));
            check("chunking loses no content",
                many.Sum(c => c.Replace("\n", "").Length) ==
                string.Join("\n", Enumerable.Repeat("a line of meeting talk", 600)).Replace("\n", "").Length);
            // whisper -otxt can emit one enormous line; it must be split, not dropped.
            IReadOnlyList<string> unbroken = OllamaSummarizer.Chunk(new string('x', 5000), 1000);
            check("a single oversized line is hard-split", unbroken.Count >= 5);
            check("the oversized line keeps every character", unbroken.Sum(c => c.Length) == 5000);

            check("the endpoint default is loopback", OllamaSummarizer.NormalizeEndpoint("") == OllamaSummarizer.DefaultEndpoint);
            check("a trailing slash is trimmed", OllamaSummarizer.NormalizeEndpoint("http://host:1/") == "http://host:1");
            check("a generate reply is read", OllamaSummarizer.ExtractResponse("{\"response\":\"done\"}") == "done");
            check("a malformed reply reads as empty", OllamaSummarizer.ExtractResponse("{oops") == "");
            // ---- pulling a model: the recommended list and the progress stream ----
            check("every recommended tag carries a size in its label",
                OllamaSummarizer.RecommendedDisplays().All(d => d.Contains("GB")));
            check("the default recommendation is one of the offered rows",
                OllamaSummarizer.RecommendedDisplays().Any(
                    d => d.StartsWith(OllamaSummarizer.DefaultRecommendedId, StringComparison.Ordinal)));
            check("WITNESS a label round-trips to the tag that gets pulled",
                OllamaSummarizer.RecommendedIdFromDisplay(
                    OllamaSummarizer.RecommendedDisplayFor("gemma3:4b")) == "gemma3:4b");
            check("WITNESS unrecognised text falls back rather than being sent as a model name",
                OllamaSummarizer.RecommendedIdFromDisplay("something the user typed")
                    == OllamaSummarizer.DefaultRecommendedId);
            // Both fallbacks name the SAME model, by lookup: the display side indexed row 2 of a table ordered
            // smallest-first, so a row inserted ahead of the default would have split them (RA-152).
            check("the display fallback is the default recommendation, looked up rather than a row number",
                OllamaSummarizer.RecommendedDisplayFor("nonsense:1b")
                    == OllamaSummarizer.RecommendedDisplayFor(OllamaSummarizer.DefaultRecommendedId)
                && OllamaSummarizer.RecommendedIdFromDisplay(OllamaSummarizer.RecommendedDisplayFor("nonsense:1b"))
                    == OllamaSummarizer.DefaultRecommendedId);
            check("the Ollama link is https", OllamaSummarizer.OllamaDownloadUrl.StartsWith("https://"));

            // Percent is the half that misleads when it is wrong, so it is pinned at both ends.
            check("WITNESS no total means no percentage, not 100%",
                OllamaSummarizer.ProgressLine("m", "pulling manifest", 0, 0) == "m: pulling manifest");
            check("a partial download reports its share",
                OllamaSummarizer.ProgressLine("m", "downloading", 3758096384L, 7516192768L)
                    .Contains("50%"));
            check("the size is shown in GB alongside the percentage",
                OllamaSummarizer.ProgressLine("m", "downloading", 3758096384L, 7516192768L)
                    .Contains("3.5 of 7.0 GB"));
            check("a server overshoot is clamped rather than printing 103%",
                OllamaSummarizer.ProgressLine("m", "downloading", 900L, 800L).Contains("100%"));

            OllamaSummarizer.PullProgress step = OllamaSummarizer.ParsePullLine(
                "{\"status\":\"downloading\",\"completed\":50,\"total\":100}");
            check("a progress line is read",
                step != null && step.Completed == 50 && step.Total == 100);
            check("WITNESS an error line is surfaced, not read as progress",
                OllamaSummarizer.ParsePullLine("{\"error\":\"model not found\"}").Error == "model not found");
            check("a blank line is skipped rather than failing the pull",
                OllamaSummarizer.ParsePullLine("") == null && OllamaSummarizer.ParsePullLine("  ") == null);
            check("a torn line is skipped rather than throwing",
                OllamaSummarizer.ParsePullLine("{\"status\":\"down") == null);
            check("the summary file header names the model",
                OllamaSummarizer.FileHeader("Standup", "dolphin3", OllamaSummarizer.DefaultEndpoint).Contains("dolphin3"));
            // ---- lane bl/d ----
            // N-audit-1106-037: the local summary held the address to no rule and stamped every file "nothing left this
            // machine". The rule is AI Brain's (plain http to this computer only); the header names any other host.
            string remoteHttpError, remoteHttpsError, loopbackError;
            bool remoteHttp = OllamaSummarizer.EndpointAllowed("http://192.0.2.10:11434", out remoteHttpError);
            bool remoteHttps = OllamaSummarizer.EndpointAllowed("https://ollama.example.test", out remoteHttpsError);
            bool loopback = OllamaSummarizer.EndpointAllowed(OllamaSummarizer.DefaultEndpoint, out loopbackError);
            // The summarizer itself asks the rule before it sends. A cancelled token, so a summarizer that skipped the rule
            // ends in a cancellation rather than reaching for the network.
            OllamaSummarizer.SummaryResult refusedSend;
            using (var cancelled = new CancellationTokenSource())
            {
                cancelled.Cancel();
                refusedSend = OllamaSummarizer.SummarizeAsync("http://192.0.2.10:11434", "dolphin3", "Standup",
                    "A transcript.", null, null, cancelled.Token).GetAwaiter().GetResult();
            }
            check("remembrance local summary: plain http to another computer is refused before the transcript leaves, by the rule and by " +
                  "the summarizer, and https there and http to this computer are not (remote http " + remoteHttp + " [" + remoteHttpError +
                  "], summarizer " + (refusedSend.Ok ? "sent" : refusedSend.Message) + ", remote https " + remoteHttps + ", loopback " + loopback + ")",
                !remoteHttp && remoteHttpError != null && remoteHttpError.StartsWith("The summary was not sent: Plaintext HTTP", StringComparison.Ordinal) &&
                !refusedSend.Ok && (refusedSend.Message ?? "").StartsWith("The summary was not sent: Plaintext HTTP", StringComparison.Ordinal) &&
                remoteHttps && loopback);
            string loopbackHeader = OllamaSummarizer.FileHeader("Standup", "dolphin3", "http://localhost:11434");
            string remoteHeader = OllamaSummarizer.FileHeader("Standup", "dolphin3", "https://ollama.example.test");
            check("remembrance local summary: only an Ollama on this computer is stamped 'nothing left this machine'; another host is named",
                loopbackHeader.Contains("Model: dolphin3 (local Ollama; nothing left this machine)") &&
                remoteHeader.Contains("Model: dolphin3 (Ollama at ollama.example.test; the transcript was sent there to be summarized)") &&
                !remoteHeader.Contains("nothing left this machine"));

            // ---- options pane: a value the user picks must survive Apply ----
            // Reported from a real install: choose a recording device, hit Apply, reopen the pane, and
            // the dropdown is blank again. Nothing here drove Load -> Save -> Load, so a pane that lost
            // a field on the way through looked exactly like a working one. Every id in the schema is
            // round-tripped rather than the two that were reported, because the next one to go is not
            // going to be one of those two.
            Func<IReadOnlyDictionary<string, string>, string, string> valueOf = (d, k) =>
            {
                string got;
                return (d != null && d.TryGetValue(k, out got)) ? (got ?? "") : "";
            };

            string paneScratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-pane-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                var paneHost = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                // Seeded BEFORE Init on purpose. Init itself no longer purges (F180), but the purge timer's
                // first tick is 60 s out and its root is whatever the settings answer -- the user's real
                // Documents\Remembrance by default -- so a test process that lived long enough to pump
                // messages must still not be one tick from deleting there. (This comment said "Init runs a
                // purge" until R-039, which had stopped being true the day F180 landed.)
                paneHost.SettingsFor(Id).Set("storageLocation", paneScratch);
                // A non-empty cache short-circuits the discovery probe in Load. Without this the
                // suite would reach 127.0.0.1:11434 and score differently on a machine with Ollama
                // running than on one without -- and this module's tests are deliberately offline.
                paneHost.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b|beta:7b");
                // A non-empty whisperExe short-circuits AutoDetectWhisperOnce in Load the same way: without it
                // the pane build walked this machine's real whisper roots (CODEX_TOOLBOX / DevToolbox, every
                // file under them) and the round trip's values then carried that machine's paths (RA-164).
                paneHost.SettingsFor(Id).Set("whisperExe", @"c:\seeded\whisper-cli.exe");
                var paneModule = new RemembranceModule();
                // The device cache is dropped first, so an Init that asks for the devices has to WALK them:
                // with the 1500 ms cache still warm from the link block above, a re-introduced enumeration
                // answered from the cache and the walk count below could not move (the mutation survived).
                AudioDevices.ForgetCachedDevices();
                int walksBeforeInit = AudioDevices.EnumerationCount;
                paneModule.Init(paneHost);
                check("the module registers exactly one options pane", paneHost.OptionsPanes.Count == 1);
                // Init used to walk the WASAPI endpoints twice, on the UI thread, for Options arrays that Load
                // rebuilds before anyone sees them (F178); and it used to purge, from every headless test that
                // loaded it, over whatever root the settings answered -- the user's real folder by default
                // (F180). Both are asserted ABSENT here and PRESENT where they belong, just below.
                check("Init enumerates no WASAPI endpoints", AudioDevices.EnumerationCount == walksBeforeInit);
                check("Init starts no purge", paneModule.PurgesStartedForSelfTest == 0);
                check("WITNESS the purge timer's first tick is a minute out, not an hour",
                    paneModule.PurgeIntervalForSelfTest == 60 * 1000);
                paneModule.PurgeTickForSelfTest();
                check("WITNESS the first tick purges and re-arms the timer hourly",
                    paneModule.PurgesStartedForSelfTest == 1 && paneModule.PurgeIntervalForSelfTest == PurgeIntervalMs);
                // LaunchProcess gates nothing at runtime -- the module starts whisper-cli itself -- so this
                // line is the only thing that notices the disclosure gone (F226).
                check("declares the permissions it uses, including the LaunchProcess disclosure for whisper-cli",
                    paneModule.Info.Permissions.HasFlag(ModulePermissions.LaunchProcess)
                    && paneModule.Info.Permissions.HasFlag(ModulePermissions.Microphone)
                    && paneModule.Info.Permissions.HasFlag(ModulePermissions.SystemAudio));

                OptionsPane pane = paneHost.OptionsPanes.Count > 0 ? paneHost.OptionsPanes[0] : null;
                check("the pane persists (it has both a Load and a Save)",
                    pane != null && pane.Load != null && pane.Save != null);

                if (pane != null && pane.Load != null && pane.Save != null)
                {
                    // An edit to every writable field at once, each with a value nothing else could
                    // produce, so a field that comes back holding someone else's value is visible too.
                    var edited = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (KeyValuePair<string, string> kv in pane.Load()) edited[kv.Key] = kv.Value;
                    check("WITNESS a pane build (Load) is what enumerates the endpoints",
                        AudioDevices.EnumerationCount > walksBeforeInit);
                    edited["sysDevice"] = "Test Speakers";
                    edited["micDevice"] = "Test Microphone";
                    edited["recordHotkey"] = "Ctrl+Alt+9";
                    edited["snapshotHotkey"] = "Ctrl+Alt+8";
                    edited["summaryOn"] = "true";
                    edited["summaryModel"] = "test-model:1b";
                    edited["ollamaEndpoint"] = "http://127.0.0.1:99999";
                    edited[FolderLayout.SettingKey] = "Create a folder by date";
                    // The seven the round trip did not reach before 2.0.0 (it asserted eight of fifteen keys).
                    string editedStorage = System.IO.Path.Combine(paneScratch, "edited-root");
                    string tinyDisplay = WhisperInstaller.Models.First(m => m.Id == "ggml-tiny.en.bin").Display;
                    string qwenDisplay = OllamaSummarizer.RecommendedDisplayFor("qwen3:8b");
                    edited["sysEnabled"] = "false";
                    edited["micEnabled"] = "false";
                    edited["storageLocation"] = editedStorage;
                    edited["whisperExe"] = @"c:\edited\whisper-cli.exe";
                    edited["whisperModel"] = @"c:\edited\ggml-tiny.en.bin";
                    edited["whisperModelChoice"] = tinyDisplay;
                    edited["recommendedModel"] = qwenDisplay;
                    check("Apply reports success", pane.Save(edited));

                    IReadOnlyDictionary<string, string> reopened = pane.Load();
                    check("WITNESS a chosen output device survives Apply",
                        valueOf(reopened, "sysDevice") == "Test Speakers");
                    check("WITNESS a chosen microphone survives Apply",
                        valueOf(reopened, "micDevice") == "Test Microphone");
                    check("a typed start/stop hotkey survives Apply",
                        valueOf(reopened, "recordHotkey") == "Ctrl+Alt+9");
                    check("a typed snapshot hotkey survives Apply",
                        valueOf(reopened, "snapshotHotkey") == "Ctrl+Alt+8");
                    check("the summary toggle survives Apply", valueOf(reopened, "summaryOn") == "true");
                    check("WITNESS a chosen summary model survives Apply",
                        valueOf(reopened, "summaryModel") == "test-model:1b");
                    check("a typed Ollama address survives Apply",
                        valueOf(reopened, "ollamaEndpoint") == "http://127.0.0.1:99999");
                    check("choosing Create a folder by date survives Apply, stored under folderLayout as the id \"date\"",
                        valueOf(reopened, FolderLayout.SettingKey) == "Create a folder by date"
                        && paneHost.SettingsFor(Id).Get(FolderLayout.SettingKey, "") == FolderLayout.ByDate);
                    var lost = new List<string>();
                    if (valueOf(reopened, "sysEnabled") != "false") lost.Add("sysEnabled");
                    if (valueOf(reopened, "micEnabled") != "false") lost.Add("micEnabled");
                    if (valueOf(reopened, "storageLocation") != editedStorage) lost.Add("storageLocation");
                    if (valueOf(reopened, "whisperExe") != @"c:\edited\whisper-cli.exe") lost.Add("whisperExe");
                    if (valueOf(reopened, "whisperModel") != @"c:\edited\ggml-tiny.en.bin") lost.Add("whisperModel");
                    if (valueOf(reopened, "whisperModelChoice") != tinyDisplay
                        || paneHost.SettingsFor(Id).Get("whisperModelChoice", "") != "ggml-tiny.en.bin") lost.Add("whisperModelChoice");
                    if (valueOf(reopened, "recommendedModel") != qwenDisplay
                        || paneHost.SettingsFor(Id).Get("recommendedModel", "") != "qwen3:8b") lost.Add("recommendedModel");
                    check("every other writable field survives Apply, each label stored as its id; lost: "
                          + (lost.Count == 0 ? "none" : string.Join(", ", lost)), lost.Count == 0);

                    // A saved model the discovery pass has never seen must still be OFFERED, or the
                    // closed dropdown renders blank and the next Apply writes that blank back.
                    IReadOnlyList<SettingField> schema = pane.Schema;
                    SettingField modelField = null;
                    if (schema != null)
                        foreach (SettingField f in schema)
                            if (f != null && f.Id == "summaryModel") modelField = f;
                    check("WITNESS the saved summary model is one of the offered options",
                        modelField != null && modelField.Options != null &&
                        modelField.Options.Contains("test-model:1b"));
                }

                paneModule.Shutdown();
            }
            catch (Exception ex) { check("options pane round-trip: " + ex.Message, false); }
            finally
            {
                try { if (System.IO.Directory.Exists(paneScratch)) System.IO.Directory.Delete(paneScratch, true); }
                catch { }
            }

            // ---- nothing discovered: a label, never a blank box, and never a stored model ----
            // Reported as "summary model still shows nothing in the dropdown". An empty closed
            // dropdown reads as a broken control; the placeholder says which of the two it is.
            // The discovery probe Load fires on an empty cache goes through the ListModels seam here and
            // answers "nothing", so this stays an offline test. It used to point the endpoint at loopback
            // port 1 instead, on the comment that a refused port answers "instantly": the module's own
            // measurement (AutoDiscoverModelsOnce) is ~2 s for a refused localhost connect, and the probe
            // ran on past Shutdown on a pool thread (RA-164).
            string emptyScratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-empty-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Func<string, CancellationToken, Task<IReadOnlyList<string>>> savedLister = ListModels;
            try
            {
                ListModels = delegate { return Task.FromResult((IReadOnlyList<string>)new List<string>()); };
                var emptyHost = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                emptyHost.SettingsFor(Id).Set("storageLocation", emptyScratch);
                emptyHost.SettingsFor(Id).Set("whisperExe", @"c:\seeded\whisper-cli.exe");   // see the pane block above (RA-164)
                var emptyModule = new RemembranceModule();
                emptyModule.Init(emptyHost);
                OptionsPane emptyPane = emptyHost.OptionsPanes[0];

                IReadOnlyDictionary<string, string> shown = emptyPane.Load();
                SettingField modelField = null;
                foreach (SettingField f in emptyPane.Schema)
                    if (f != null && f.Id == "summaryModel") modelField = f;

                check("WITNESS an undiscovered dropdown offers a label, not an empty row",
                    modelField != null && modelField.Options != null &&
                    modelField.Options.Length == 1 && modelField.Options[0] == NoModelsPlaceholder);
                check("...and the pane shows that label rather than nothing",
                    valueOf(shown, "summaryModel") == NoModelsPlaceholder);

                // The trap the placeholder introduces: it is a sentence, and /api/generate would
                // take it for a model tag.
                var applied = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> kv in shown) applied[kv.Key] = kv.Value;
                emptyPane.Save(applied);
                check("WITNESS applying the placeholder stores no model, not the label",
                    emptyHost.SettingsFor(Id).Get("summaryModel", "MISSING") == "");

                emptyModule.Shutdown();
            }
            catch (Exception ex) { check("empty-discovery pane: " + ex.Message, false); }
            finally
            {
                ListModels = savedLister;
                try { if (System.IO.Directory.Exists(emptyScratch)) System.IO.Directory.Delete(emptyScratch, true); }
                catch { }
            }

            // ---- the recorder's stop path, with a fake capture that reproduces NAudio's threading (BUG-009) ----
            string recorderScratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-recorder-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            // ---- 2.6.0: the time-first names, the purge under them, and the rename of the older ones ----
            string renameScratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-rename-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try { RenameSelfCheck.Run(check, renameScratch); }
            catch (Exception ex) { check("names and rename: " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                try { if (System.IO.Directory.Exists(renameScratch)) System.IO.Directory.Delete(renameScratch, true); }
                catch { }
            }

            try { RecorderSelfCheck.Run(check, recorderScratch); }
            catch (Exception ex) { check("recorder stop path: " + ex.Message, false); }
            finally
            {
                try { if (System.IO.Directory.Exists(recorderScratch)) System.IO.Directory.Delete(recorderScratch, true); }
                catch { }
            }

            SelfCheckStopPaths(check);
            SelfCheckStopOutcomes(check);
            SelfCheckFlushSingleShot(check);
            SelfCheckSnapshotOffThread(check);
            SelfCheckSnapshotRefused(check);
            SelfCheckSummaryCoverage(check);
            SelfCheckWhisperLimit(check);
            SelfCheckLookupBound(check);
            SelfCheckDownloadCleanup(check);
            SelfCheckDownloadBounds(check);
            SelfCheckWhisperDigests(check);
            SelfCheckCloudKeyRecord(check);
            SelfCheckPullBounds(check);
            SelfCheckPullGate(check);
            SelfCheckSaveReporting(check);
            SelfCheckPendingActions(check);
            SelfCheckApplyKeepsBackgroundWrites(check);
            SelfCheckSummaryButtons(check);
            SelfCheckWhisperButtons(check);
            SelfCheckFolderLayout(check);
            SelfCheckFolderLayoutInModule(check);
            SelfCheckBusyFlag(check);
            // Lane feature/cli-backend (2.1.0): the coding-agent CLI runner this payload ships, through its fake CLI (no
            // process is started), then the summary's route through it.
            DesktopAICompanion.CodingAgent.CodingAgentCliSelfCheck.Run(check);
            // Lane feature/meeting-end (2.4.0): the shared Teams/Zoom microphone detector this payload ships, through its fake
            // record (one real read, asserted only not to throw), beside the runner's for the same reason.
            DesktopAICompanion.MeetingApps.MeetingAppMicrophoneSelfCheck.Run(check);
            // Join & record (2.5.0): the handshake with Reminder, the copy this payload ships.
            DesktopAICompanion.MeetingApps.RecordingHandshake.SelfCheck(check);
            SelfCheckCliSummary(check);
            // Lane feature/cli-model-effort (2.3.0): the model and effort each CLI summarizes on, chosen in the CLI card.
            SelfCheckCliChoice(check);
            SelfCheckCliRoundThree(check);
            SelfCheckCloudSummary(check);
            // Lane feature/layout-remembrance (2.1.0): the owner's approved mockup R2 on the host 1.4.0 primitives.
            SelfCheckLayout(check);
            // Lane feature/remembrance-delete-logging (2.1.0): every deletion of the user's data says so in one line.
            SelfCheckDeleteLogging(check);
            // Lane feature/meeting-end (2.4.0): the tracks converted as they arrive, the meeting-end watch's rules, and the
            // watch inside the module against a questions double (MeetingEndSelfCheck.cs).
            SelfCheckTrackConverter(check);
            SelfCheckMeetingTimes(check);
            SelfCheckRecordingWatch(check);
            SelfCheckOneDrive(check);
            SelfCheckMeetingEndInModule(check);
            // Lane feature/remembrance-backlog: the earlier storage roots the purge keeps covering, and a fresh install's
            // storage folder when Documents is inside OneDrive (RemembranceModule.Storage.cs).
            SelfCheckEarlierRoots(check);
            SelfCheckFreshInstallRoot(check);
            // Lane feature/followups (N-modules-fixes-02): a blank location with no Documents folder records nowhere.
            SelfCheckNoDocumentsFolder(check);
            // Lane feature/followups2 (N-followups-02): a storage location that is not a full path is refused at Apply and
            // never resolved.
            SelfCheckRelativeStorage(check);
            // Burn-down wave 4 (N-cxr-w2-02, -03): the count of recordings with no transcript walks the purge's folders, and
            // the first purge waits for it.
            SelfCheckUntranscribedFolders(check);
            // Lane feature/cli-followups (2.7.0): the settings switch in the CLI card and the details read's landing
            // (RemembranceModule.CliFollowups.cs).
            SelfCheckCliFollowups(check);
            // Lane feature/remembrance-next (2.8.0): the summary's prompt, built in or the user's file, and the follow-up after
            // the summary (RemembranceModule.FollowUpSelfCheck.cs).
            SelfCheckRemembranceNext(check);
            // Burn-down (N-audit-1106-039): the latest summary is one this module wrote.
            SelfCheckLatestSummaryShapes(check);
            // Lane feature/host-abi-180: the shared Claude Code sign-in (RemembranceModule.SharedSignIn.cs).
            SelfCheckSharedSignIn(check);
            // Lane bl/f (N-remembrance-captions-01): the live captions read from Teams' window (Captions\CaptionSelfCheck.cs).
            CaptionSelfCheck.Run(check);

            detail = sb.ToString();
            return ok;
        }

        /// <summary>
        /// The module's own stop paths, driven through fake devices: the shutdown save (its timing line, F168;
        /// nothing announced, F175) and the flush of a save that a normal stop left in flight (F176). The test
        /// thread stands in for the UI thread with a queueing context, so every Announce the module posts runs
        /// here, on this thread, when the check drains it.
        /// </summary>
        private static void SelfCheckStopPaths(Action<string, bool> check)
        {
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-stop-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            CapturePaths flushed = null;
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);

                // ---- exit WHILE recording: the save is synchronous, timed, logged, and not announced ----
                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    host.SettingsFor(Id).Set("storageLocation", scratch);
                    host.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                    var module = new RemembranceModule();
                    module.Init(host);
                    module.StartRecordingForSelfTest();
                    ui.Drain();
                    check("WITNESS a recording starts against the fake devices and is announced",
                        module.IsRecordingForSelfTest
                        && host.SaidLines.Any(l => l.StartsWith("Recording started", StringComparison.Ordinal)));
                    check("rename 2.6.0: while a recording runs, the rename of older recordings waits",
                        (module.RenameRefusalForSelfTest() ?? "").StartsWith("Remembrance is recording", StringComparison.Ordinal));
                    CapturePaths paths = module.LastCaptureForSelfTest;
                    Thread.Sleep(120);   // a few buffers on each track, so the mix has something to write
                    // The keep-alive dies and the microphone's capture thread dies mid-recording (RA-150): both
                    // are stood in for on the fakes, and both must reach the log at the stop.
                    devices.KeepAlives[devices.KeepAlives.Count - 1].Failure = "simulated: AUDCLNT_E_DEVICE_INVALIDATED";
                    devices.Captures.Last(f => !f.Loopback).StopException =
                        new InvalidOperationException("simulated: the capture thread died");
                    int saidBefore = host.SaidLines.Count;
                    host.RaiseHostShutdown();
                    int postedDuringShutdown = ui.Pending;
                    ui.Drain();
                    check("the shutdown save is synchronous: the recording is on disk when the shutdown event returns",
                        !module.IsRecordingForSelfTest && paths != null && System.IO.File.Exists(paths.Audio));
                    string exitStub = paths != null && System.IO.File.Exists(paths.Transcript)
                        ? System.IO.File.ReadAllText(paths.Transcript) : "";
                    check("a recording saved at app exit gets a stub transcript saying it was never transcribed (N-audit-1106-038)",
                        Transcriber.IsPendingStub(exitStub) && exitStub.Contains(Transcriber.AppClosedReason)
                        && exitStub.Contains("Transcribe a WAV file..."));
                    check("nothing is announced on the shutdown path, where no message loop is left to speak through",
                        postedDuringShutdown == 0 && host.SaidLines.Count == saidBefore);
                    check("the shutdown save logs how long the capture stop and the mix took",
                        host.LoggedLines.Any(l => l.Contains("stopped on shutdown") && l.Contains("capture stop ")
                                                  && l.Contains(" ms")));
                    check("a keep-alive stream that stopped mid-recording is logged at the stop, with the reason",
                        host.LoggedLines.Any(l => l.Contains("keep-alive stream") && l.Contains("stopped before the recording did")
                                                  && l.Contains("DEVICE_INVALIDATED")));
                    check("a capture whose thread died mid-recording is logged at the stop, naming the source",
                        host.LoggedLines.Any(l => l.Contains("microphone capture stopped with an error")
                                                  && l.Contains("capture thread died")));
                    module.Shutdown();

                    // ---- the NEXT start finds that recording, and says so before the purge can reach it ----
                    // (N-audit-1106-038, the Init half) Beside the exit capture: a by-date capture saved 60 hours ago with
                    // no transcript at all (12 hours from the purge, so the oldest), its scratch track (not a recording),
                    // a capture with a real transcript, and a user's own folder holding a recording.wav (not ours).
                    string dayDir = System.IO.Path.Combine(scratch, "2026-08-28");
                    System.IO.Directory.CreateDirectory(dayDir);
                    string oldWav = System.IO.Path.Combine(dayDir, "2026-08-28 15-00 Review.wav");
                    System.IO.File.WriteAllText(oldWav, "audio");
                    System.IO.File.SetLastWriteTimeUtc(oldWav, DateTime.UtcNow - TimeSpan.FromHours(60));
                    System.IO.File.WriteAllText(System.IO.Path.Combine(dayDir, "2026-08-28 15-00 Review" + AudioRecorder.MicScratchSuffix), "scratch");
                    string doneDir = System.IO.Path.Combine(scratch, "2026-08-27 09-30 Board");
                    System.IO.Directory.CreateDirectory(doneDir);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(doneDir, "recording.wav"), "audio");
                    System.IO.File.WriteAllText(System.IO.Path.Combine(doneDir, "recording.transcript.txt"), "Board\nwords\n");
                    string userDir = System.IO.Path.Combine(scratch, "Zoom");
                    System.IO.Directory.CreateDirectory(userDir);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(userDir, "recording.wav"), "not ours");
                    var nextHost = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    nextHost.SettingsFor(Id).Set("storageLocation", scratch);
                    nextHost.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                    var next = new RemembranceModule();
                    next.Init(nextHost);
                    try
                    {
                        bool counted = next.UntranscribedScanForSelfTest.Wait(TimeSpan.FromSeconds(20));
                        string nextStatus = next.StatusLineForSelfTest();
                        check("the next start says on the Status line which recordings have audio and no transcript, and when the " +
                              "purge reaches the oldest (N-audit-1106-038): " + (next.UntranscribedWarningForSelfTest ?? "none"),
                            counted && nextStatus.Contains("⚠ 2 recordings have audio and no transcript, and the 72-hour purge deletes " +
                                                           "the oldest one's audio in 12 h. Use \"Transcribe a WAV file...\" on each"));
                        check("...and logs the count once, naming no meeting",
                            nextHost.LoggedLines.Count(l => l.Contains("found 2 recording(s) with audio and no transcript")) == 1
                            && !nextHost.LoggedLines.Any(l => l.Contains("Review") || l.Contains("Board")));
                        string stubDir = System.IO.Path.Combine(scratch, "2026-08-27 10-00 Sync");
                        System.IO.Directory.CreateDirectory(stubDir);
                        System.IO.File.WriteAllText(System.IO.Path.Combine(stubDir, "recording.wav"), "audio");
                        Transcriber.WriteStub(System.IO.Path.Combine(stubDir, "recording.transcript.txt"), "Sync", null, null, "simulated");
                        check("WITNESS a capture folder whose transcript is a stub is counted, one more than before",
                            CaptureStore.UntranscribedAudio(scratch).Count == 3);
                        check("WITNESS with nothing to count there is no warning", UntranscribedWarning(new List<DateTime>(), DateTime.UtcNow) == null);
                    }
                    finally { next.Shutdown(); }
                }

                // ---- exit inside the save window after NORMAL stops: shutdown waits for EVERY save ----
                // Two stops inside one mix window, the shape R-038 found untracked: stop, start again, stop.
                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    devices.StopGate.Reset();   // every fake holds its RecordingStopped until the gate opens
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    host.SettingsFor(Id).Set("storageLocation", scratch);
                    host.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                    var module = new RemembranceModule();
                    module.Init(host);
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(60);
                    module.StopRecordingForSelfTest();
                    ui.Drain();
                    CapturePaths firstStop = module.LastCaptureForSelfTest;
                    check("WITNESS the normal stop announces; the shutdown path's silence is the exception",
                        host.SaidLines.Any(l => l.StartsWith("Recording stopped", StringComparison.Ordinal)));
                    Task[] afterOne = module.PendingSavesForSelfTest;
                    check("a normal stop hands the save to a task the module keeps hold of",
                        afterOne.Length == 1 && !afterOne[0].IsCompleted);
                    check("rename 2.6.0: while a stopped recording is still being saved, the rename waits",
                        (module.RenameRefusalForSelfTest() ?? "").StartsWith("A recording is still being saved", StringComparison.Ordinal));
                    // A distinct second, which is what gave the second capture its own folder until 2.6.0. The name is to
                    // the minute since, and the second capture's folder takes " (2)" instead (CaptureStore.FreeBaseName).
                    Thread.Sleep(1100);
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(60);
                    module.StopRecordingForSelfTest();
                    ui.Drain();
                    flushed = module.LastCaptureForSelfTest;
                    Task[] pending = module.PendingSavesForSelfTest;
                    check("a second stop inside the first save's window is tracked BESIDE the first, not instead of it",
                        pending.Length == 2 && pending.All(t => !t.IsCompleted)
                        && firstStop != null && flushed != null && firstStop.Audio != flushed.Audio);
                    // The captures are released a little after shutdown starts waiting, from another thread.
                    var releaser = new Thread(() => { Thread.Sleep(300); devices.StopGate.Set(); }) { IsBackground = true };
                    releaser.Start();
                    var stopwatch = Stopwatch.StartNew();
                    host.RaiseHostShutdown();
                    stopwatch.Stop();
                    releaser.Join();
                    check("shutdown waits for a save still in flight rather than leaving it to die with the process "
                          + "(waited " + stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms)",
                        pending.All(t => t.IsCompleted) && System.IO.File.Exists(flushed.Audio) && System.IO.File.Exists(firstStop.Audio));
                    check("...and says so in the log, both when it starts waiting and when the saves land",
                        host.LoggedLines.Any(l => l.Contains("2 recordings are still being saved"))
                        && host.LoggedLines.Any(l => l.Contains("the saves finished after")));
                    check("rename 2.6.0: once both stops have finished, the rename may run again",
                        SpinWait.SpinUntil(() => module.RenameRefusalForSelfTest() == null, TimeSpan.FromSeconds(10)));
                    module.Shutdown();
                }
            }
            catch (Exception ex) { check("stop paths: " + ex.Message, false); }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
                // The pool task goes on to write the stub transcript after the mix; let it land before the
                // folder goes, so the cleanup does not race it.
                if (flushed != null)
                    SpinWait.SpinUntil(delegate { return System.IO.File.Exists(flushed.Transcript); }, TimeSpan.FromSeconds(5));
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        private sealed class StopOutcomeLogHost : DesktopAICompanion.ModuleKit.Testing.RecordingHost, IHost, IDisposable
        {
            internal readonly ManualResetEventSlim FailureLogEntered = new ManualResetEventSlim(false);
            internal readonly ManualResetEventSlim FailureLogRelease = new ManualResetEventSlim(false);
            internal readonly ManualResetEventSlim FailureLogReturned = new ManualResetEventSlim(false);

            void IHost.Log(string moduleId, string message)
            {
                if (message != null && message.StartsWith("stop/transcribe failed:", StringComparison.Ordinal))
                {
                    FailureLogEntered.Set();
                    if (!FailureLogRelease.Wait(TimeSpan.FromSeconds(10)))
                        throw new TimeoutException("The synthetic stop-failure log was not released.");
                    base.Log(moduleId, message);
                    FailureLogReturned.Set();
                }
                else base.Log(moduleId, message);
            }

            public void Dispose()
            {
                FailureLogRelease.Set();
                FailureLogEntered.Dispose();
                FailureLogRelease.Dispose();
                FailureLogReturned.Dispose();
            }
        }

        /// <summary>
        /// The two stop outcomes a save can have besides "saved", each said in the log for what it is (R-038):
        /// a stop before any packet arrived captured NOTHING and writes no recording.wav, and a stop whose mix
        /// failed is a FAILED save, not a finished one, when shutdown reports the flush.
        /// </summary>
        private static void SelfCheckStopOutcomes(Action<string, bool> check)
        {
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-outcome-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);

                // ---- nothing captured ----
                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    devices.FirstPacketGate.Reset();   // no fake delivers a packet: both scratch tracks stay header-only
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    host.SettingsFor(Id).Set("storageLocation", scratch);
                    host.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                    var module = new RemembranceModule();
                    module.Init(host);
                    module.StartRecordingForSelfTest();
                    module.StopRecordingForSelfTest();
                    Task[] pending = module.PendingSavesForSelfTest;
                    bool landed = pending.Length == 1 && pending[0].Wait(TimeSpan.FromSeconds(10));
                    ui.WaitForPost(TimeSpan.FromSeconds(3));
                    ui.Drain();
                    CapturePaths paths = module.LastCaptureForSelfTest;
                    check("WITNESS the empty stop's save task completes, with 'nothing captured' as its outcome",
                        landed && pending[0].Status == TaskStatus.RanToCompletion && !((Task<bool>)pending[0]).Result);
                    check("a stop that captured nothing says so in the log and writes no recording.wav",
                        host.LoggedLines.Any(l => l.Contains("nothing was captured"))
                        && !host.LoggedLines.Any(l => l.Contains("audio saved as"))
                        && paths != null && !System.IO.File.Exists(paths.Audio));
                    check("...and announces that, not 'Transcript ready'",
                        host.SaidLines.Contains("Recording stopped, but nothing was captured.")
                        && !host.SaidLines.Any(l => l.StartsWith("Transcript", StringComparison.Ordinal))
                        && !host.SaidLines.Any(l => l.StartsWith("Recording saved", StringComparison.Ordinal)));
                    module.Shutdown();
                }

                // ---- the mix fails WHILE shutdown is waiting for it ----
                // The shape R-038 named: recorder.Stop() throws inside the pool task at exit, and the flush
                // used to log "the save finished". The gate holds the save until the flush is waiting; a
                // DIRECTORY sits where recording.wav must be written, so once the captures stop the mix's
                // WaveFileWriter cannot create the file, Stop throws, and the save faults under the flush.
                using (var devices = new RecorderSelfCheck.FakeDevices())
                using (var host = new StopOutcomeLogHost())
                {
                    devices.StopGate.Reset();
                    host.SettingsFor(Id).Set("storageLocation", scratch);
                    host.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                    var module = new RemembranceModule();
                    module.Init(host);
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(60);
                    CapturePaths paths = module.LastCaptureForSelfTest;
                    System.IO.Directory.CreateDirectory(paths.Audio);
                    module.StopRecordingForSelfTest();
                    ui.Drain();
                    Task[] pending = module.PendingSavesForSelfTest;
                    bool pendingDuringFailureLog = false;
                    var releaser = new Thread(() =>
                    {
                        Thread.Sleep(300);
                        devices.StopGate.Set();
                        if (host.FailureLogEntered.Wait(TimeSpan.FromSeconds(10)))
                            pendingDuringFailureLog = pending.Length == 1 && !pending[0].IsCompleted;
                        host.FailureLogRelease.Set();
                    }) { IsBackground = true };
                    releaser.Start();
                    host.RaiseHostShutdown();
                    releaser.Join();
                    bool failureLogReturned = host.FailureLogReturned.Wait(TimeSpan.FromSeconds(10));
                    ui.Drain();
                    check("WITNESS the save whose mix failed is a faulted task, and the stop logged its own failure",
                        pendingDuringFailureLog && failureLogReturned && pending.Length == 1 && pending[0].IsFaulted
                        && host.LoggedLines.Any(l => l.Contains("stop/transcribe failed")));
                    check("a save that faults while shutdown waits for it is reported as failed, never as finished",
                        host.LoggedLines.Any(l => l.Contains("the save failed after"))
                        && !host.LoggedLines.Any(l => l.Contains("the save finished after")));
                    module.Shutdown();
                }
            }
            catch (Exception ex) { check("stop outcomes: " + ex.Message, false); }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previous);
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>A flush that waited out SaveFlushBound is single-shot: the other shutdown hook on the same
        /// exit returns at once instead of waiting the whole bound again (RA-155). The bound is shortened
        /// for the check and put back.</summary>
        private static void SelfCheckFlushSingleShot(Action<string, bool> check)
        {
            TimeSpan savedBound = SaveFlushBound;
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-flush-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            Task[] pending = new Task[0];
            CapturePaths paths = null;
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                SaveFlushBound = TimeSpan.FromMilliseconds(300);
                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    devices.StopGate.Reset();   // the save cannot complete until the gate opens
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    host.SettingsFor(Id).Set("storageLocation", scratch);
                    host.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                    var module = new RemembranceModule();
                    module.Init(host);
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(60);
                    module.StopRecordingForSelfTest();
                    ui.Drain();
                    paths = module.LastCaptureForSelfTest;
                    pending = module.PendingSavesForSelfTest;
                    var first = Stopwatch.StartNew();
                    host.RaiseHostShutdown();
                    first.Stop();
                    check("WITNESS the first shutdown hook waits out the bound and gives up ("
                          + first.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms of a 300 ms bound)",
                        first.ElapsedMilliseconds >= 250
                        && host.LoggedLines.Count(l => l.Contains("gave up waiting for the save")) == 1);
                    var second = Stopwatch.StartNew();
                    module.Shutdown();
                    second.Stop();
                    check("the second hook on the same exit does not wait the bound a second time ("
                          + second.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms)",
                        second.ElapsedMilliseconds < 150
                        && host.LoggedLines.Count(l => l.Contains("gave up waiting for the save")) == 1
                        && host.LoggedLines.Any(l => l.Contains("not waiting again")));
                    devices.StopGate.Set();
                }
            }
            catch (Exception ex) { check("flush single-shot: " + ex.Message, false); }
            finally
            {
                SaveFlushBound = savedBound;
                SynchronizationContext.SetSynchronizationContext(previous);
                // Let the released save and its stub transcript land before the folder goes.
                try { Task.WaitAll(pending, TimeSpan.FromSeconds(15)); } catch { }
                if (paths != null)
                    SpinWait.SpinUntil(delegate { return System.IO.File.Exists(paths.Transcript); }, TimeSpan.FromSeconds(5));
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>The snapshot hotkey's work leaves the calling thread, one capture at a time (F177, F181).
        /// Same probe shape as Reminder's calendar-read check: the capture is held open on a gate, so the
        /// hotkey must return while it is still running and on a different thread.</summary>
        private static void SelfCheckSnapshotOffThread(Action<string, bool> check)
        {
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-snap-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Func<string, bool> savedCapture = SnapshotCapture;
            Func<DateTimeOffset> savedClock = SnapshotClock;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            var started = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            int captureThread = 0;
            int calls = 0;
            string capturedPath = null;
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                SnapshotCapture = delegate(string png)
                {
                    Interlocked.Increment(ref calls);
                    captureThread = Environment.CurrentManagedThreadId;
                    capturedPath = png;
                    started.Set();
                    // THE TIMEOUT IS LOAD-BEARING. Under the F177 mutation (Task.Run inlined) this probe runs on
                    // the hotkey's thread and nothing else ever Sets release; the 5 s is what turns that into a
                    // FAIL below rather than a hang the harness scores BROKEN. Do not tidy it into Wait() (R-040).
                    release.Wait(TimeSpan.FromSeconds(5));
                    return true;
                };
                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                host.SettingsFor(Id).Set("storageLocation", scratch);
                host.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                var module = new RemembranceModule();
                module.Init(host);
                int caller = Environment.CurrentManagedThreadId;

                module.TakeSnapshotForSelfTest();
                // `ui.Pending == 0` is the observable: no Announce has reached the caller's queue when the hotkey
                // returns. The `!release.IsSet` conjunct that stood beside it was a tautology -- nothing Sets
                // release before this line -- and carried no information (R-040).
                check("the snapshot hotkey returns before the capture completes (the encode is not on the caller's thread)",
                    ui.Pending == 0);
                bool began = started.Wait(TimeSpan.FromSeconds(3));
                check("WITNESS the background capture did start", began);
                check("the capture ran on a different thread from the hotkey",
                    began && captureThread != 0 && captureThread != caller);
                // The label says what the condition tests and no more: the root and the suffix. Its old wording
                // claimed the path was decided on the hotkey's thread, which nothing here observes (RA-165).
                check("the path handed to the capture lands under the storage root as a .png",
                    capturedPath != null && capturedPath.StartsWith(scratch, StringComparison.OrdinalIgnoreCase)
                    && capturedPath.EndsWith(".png", StringComparison.Ordinal));

                module.TakeSnapshotForSelfTest();
                ui.Drain();
                check("a second press while one is still encoding starts no second capture",
                    Interlocked.CompareExchange(ref calls, 0, 0) == 1);
                check("...and is told so", host.SaidLines.Contains("Still saving the last snapshot."));

                release.Set();
                bool announced = ui.WaitForPost(TimeSpan.FromSeconds(3));
                ui.Drain();
                check("the result is announced once the capture lands",
                    announced && host.SaidLines.Contains("Snapshot saved."));

                module.TakeSnapshotForSelfTest();
                bool again = SpinWait.SpinUntil(
                    delegate { return Interlocked.CompareExchange(ref calls, 0, 0) == 2; }, TimeSpan.FromSeconds(3));
                check("WITNESS once the first has landed, the next press captures again", again);
                ui.WaitForPost(TimeSpan.FromSeconds(3));
                ui.Drain();

                // ---- two presses inside ONE second keep both snapshots (RA-156) ----
                // The clock is pinned so the two stamps provably collide, and the probe writes a file the way
                // Bitmap.Save would, so the second path decision sees the first file on disk.
                var pinned = new DateTimeOffset(new DateTime(2026, 8, 27, 9, 30, 0, DateTimeKind.Local));
                SnapshotClock = delegate { return pinned; };
                var written = new System.Collections.Concurrent.ConcurrentQueue<string>();
                SnapshotCapture = delegate(string png)
                {
                    System.IO.File.WriteAllBytes(png, new byte[1]);
                    written.Enqueue(png);
                    return true;
                };
                for (int press = 0; press < 2; press++)
                {
                    int before = written.Count;
                    module.TakeSnapshotForSelfTest();
                    SpinWait.SpinUntil(delegate { return written.Count > before; }, TimeSpan.FromSeconds(3));
                    ui.WaitForPost(TimeSpan.FromSeconds(3));
                    ui.Drain();
                }
                string[] both = written.ToArray();
                check("two presses inside the same second write two files, the second suffixed ' (2)'",
                    both.Length == 2
                    && both[0].EndsWith("snap 2026-08-27 09-30-00.png", StringComparison.Ordinal)
                    && both[1].EndsWith("snap 2026-08-27 09-30-00 (2).png", StringComparison.Ordinal)
                    && System.IO.File.Exists(both[0]) && System.IO.File.Exists(both[1]));
                module.Shutdown();
            }
            catch (Exception ex) { check("snapshot off-thread: " + ex.Message, false); }
            finally
            {
                SnapshotCapture = savedCapture;
                SnapshotClock = savedClock;
                release.Set();
                SynchronizationContext.SetSynchronizationContext(previous);
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>A snapshot refused before its capture starts is said, not only logged (N-audit-1106-281): the storage
        /// location saved as "Recordings", not a full path, which the capture store refuses (N-followups-02), so the press
        /// never reaches the capture. The announcement and the Status line both carry the reason.</summary>
        private static void SelfCheckSnapshotRefused(Action<string, bool> check)
        {
            Func<string, bool> savedCapture = SnapshotCapture;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            int calls = 0;
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                SnapshotCapture = delegate(string png) { Interlocked.Increment(ref calls); return true; };
                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                host.SettingsFor(Id).Set("storageLocation", "Recordings");
                host.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                var module = new RemembranceModule();
                module.Init(host);
                try
                {
                    module.TakeSnapshotForSelfTest();
                    ui.Drain();
                    check("WITNESS a snapshot with no usable storage folder never reaches the capture",
                        Interlocked.CompareExchange(ref calls, 0, 0) == 0);
                    string said = null;
                    foreach (string line in host.SaidLines)
                        if (line.StartsWith("Snapshot failed. ", StringComparison.Ordinal)) said = line;
                    check("a snapshot refused before its capture starts says so, with the reason (N-audit-1106-281)",
                        said != null && said.Contains(CaptureStore.RelativeRootReason));
                    check("a snapshot refused before its capture starts is on the Status line (N-audit-1106-281)",
                        module.StatusLineForSelfTest().StartsWith("Snapshot failed: " + CaptureStore.RelativeRootReason, StringComparison.Ordinal));
                }
                finally { try { module.Shutdown(); } catch { } }
            }
            catch (Exception ex) { check("snapshot refused: " + ex.Message, false); }
            finally
            {
                SnapshotCapture = savedCapture;
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        /// <summary>A map-reduce that stops folding before the last part says so, in the text and in the
        /// message the caller logs; a model that runs out of time is not reported as the user cancelling
        /// (F173). The model is a delegate here, so no server is involved.</summary>
        private static void SelfCheckSummaryCoverage(Action<string, bool> check)
        {
            try
            {
                string longTranscript = string.Join("\n", Enumerable.Repeat("a line of meeting talk", 8000));
                int total = OllamaSummarizer.Chunk(longTranscript, OllamaSummarizer.MaxChunkCharacters).Count;
                int mapCalls = 0, reduceCalls = 0;
                Func<string, Task<string>> verboseModel = delegate(string prompt)
                {
                    if (prompt.StartsWith("Below are notes", StringComparison.Ordinal))
                    {
                        reduceCalls++;
                        return Task.FromResult("merged summary");
                    }
                    mapCalls++;
                    // 900-character notes fill the 8000-character merge input after nine parts.
                    return Task.FromResult(new string('n', 900));
                };
                OllamaSummarizer.SummaryResult partial = OllamaSummarizer.SummarizeWithAsync(
                    verboseModel, "Standup", longTranscript, null, CancellationToken.None).GetAwaiter().GetResult();
                check("WITNESS the fold stopped before the last part (" + mapCalls.ToString(CultureInfo.InvariantCulture)
                      + " of " + total.ToString(CultureInfo.InvariantCulture) + " parts folded, one merge)",
                    partial.Ok && total > 1 && mapCalls < total && reduceCalls == 1);
                string expected = "Covers parts 1-" + mapCalls.ToString(CultureInfo.InvariantCulture) + " of "
                                  + total.ToString(CultureInfo.InvariantCulture);
                check("a partial fold says which parts it covers, in the summary text",
                    partial.Text != null && partial.Text.Contains(expected));
                check("...and in the message the caller logs",
                    partial.Message != null && partial.Message.Contains(expected));

                int terseMaps = 0;
                Func<string, Task<string>> terseModel = delegate(string prompt)
                {
                    if (!prompt.StartsWith("Below are notes", StringComparison.Ordinal)) terseMaps++;
                    return Task.FromResult("note");
                };
                OllamaSummarizer.SummaryResult whole = OllamaSummarizer.SummarizeWithAsync(
                    terseModel, "Standup", longTranscript, null, CancellationToken.None).GetAwaiter().GetResult();
                check("WITNESS a fold that reached every part carries no coverage note",
                    whole.Ok && terseMaps == total && whole.Text != null && !whole.Text.Contains("Covers parts")
                    && string.IsNullOrEmpty(whole.Message));

                Func<string, Task<string>> stalledModel = delegate(string prompt)
                {
                    return Task.FromException<string>(new TaskCanceledException("simulated: the client's timeout fired"));
                };
                OllamaSummarizer.SummaryResult timedOut = OllamaSummarizer.SummarizeWithAsync(
                    stalledModel, "Standup", "a short transcript", null, CancellationToken.None).GetAwaiter().GetResult();
                check("a model that ran out of time is reported as a timeout, not as the user cancelling",
                    !timedOut.Ok && timedOut.Message != null && timedOut.Message.Contains("did not answer")
                    && !timedOut.Message.Contains("cancelled"));
                using (var cts = new CancellationTokenSource())
                {
                    cts.Cancel();
                    OllamaSummarizer.SummaryResult cancelled = OllamaSummarizer.SummarizeWithAsync(
                        stalledModel, "Standup", "a short transcript", null, cts.Token).GetAwaiter().GetResult();
                    check("WITNESS a cancelled token is reported as cancelled",
                        !cancelled.Ok && cancelled.Message != null && cancelled.Message.Contains("cancelled"));
                }
            }
            catch (Exception ex) { check("summary coverage: " + ex.Message, false); }
        }

        /// <summary>whisper-cli's time limit follows the recording (F182).</summary>
        private static void SelfCheckWhisperLimit(Action<string, bool> check)
        {
            check("a short recording keeps the old 30-minute floor",
                Transcriber.WhisperTimeoutFor(TimeSpan.FromMinutes(5)) == Transcriber.MinimumWhisperTimeout);
            check("an unreadable length is treated as unknown, not as short",
                Transcriber.WhisperTimeoutFor(TimeSpan.Zero) == Transcriber.MinimumWhisperTimeout);
            check("WITNESS an hour of audio gets four hours, not thirty minutes",
                Transcriber.WhisperTimeoutFor(TimeSpan.FromHours(1)) == TimeSpan.FromHours(4));
            check("a two-hour recording is capped at the six-hour ceiling, so a wedged whisper-cli still dies",
                Transcriber.WhisperTimeoutFor(TimeSpan.FromHours(2)) == Transcriber.MaximumWhisperTimeout);

            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-wav-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                System.IO.Directory.CreateDirectory(scratch);
                string wav = System.IO.Path.Combine(scratch, "two-seconds.wav");
                System.IO.File.WriteAllBytes(wav, ModuleKit.WavAudio.FromPcm(new short[32000], 16000, 1));
                TimeSpan read = Transcriber.TryReadDuration(wav);
                check("the audio length is read off the WAV header ("
                      + read.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture) + " s)",
                    Math.Abs(read.TotalSeconds - 2.0) < 0.01);
                check("a file that is not there reads as an unknown length",
                    Transcriber.TryReadDuration(System.IO.Path.Combine(scratch, "missing.wav")) == TimeSpan.Zero);

                // ---- the transcript header says when the recording STARTED (RA-166) ----
                // Whisper is not configured here, so Transcribe writes its stub; the header is the same either way.
                var startedAt = new DateTimeOffset(new DateTime(2026, 8, 27, 9, 30, 0, DateTimeKind.Local));
                bool ran;
                string stub = Transcriber.Transcribe(wav, System.IO.Path.Combine(scratch, "two-seconds.transcript.txt"),
                    "", "", "Standup", null, startedAt, out ran);
                check("the transcript header's 'Recorded:' is the capture's start, not the clock at transcription",
                    !ran && stub.Contains("Recorded: " + startedAt.ToString("f")) && stub.Contains("Transcribed: "));
                check("WITNESS a file with no known start says so instead of printing the clock",
                    Transcriber.RecordedLine(null).Contains("unknown")
                    && !Transcriber.RecordedLine(null).Contains(DateTime.Now.Year.ToString(CultureInfo.InvariantCulture)));

                SelfCheckTranscriptKeeping(check, scratch, wav, startedAt);
                SelfCheckJobRefused(check, wav);
                SelfCheckUnsavedTranscript(check, scratch, wav, startedAt);
                SelfCheckVerifyChild(check, wav);
                SelfCheckStopFailureStatus(check, scratch);
            }
            catch (Exception ex) { check("wav length: " + ex.Message, false); }
            finally
            {
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }

            // ---- the kill message tells the truth about what it knows (R-041) ----
            string unknownKill = Transcriber.DescribeKill(Transcriber.MinimumWhisperTimeout, TimeSpan.Zero);
            check("an unreadable WAV length is reported as unreadable, with the floor that applied, never as '0 minutes long'",
                unknownKill.Contains("could not be read") && unknownKill.Contains("30-minute limit")
                && !unknownKill.Contains("0 minutes long"));
            string floorKill = Transcriber.DescribeKill(Transcriber.MinimumWhisperTimeout, TimeSpan.FromMinutes(5));
            check("WITNESS a short recording's message names its length and says the floor applied",
                floorKill.Contains("5 minutes long") && floorKill.Contains("floor applied"));
            check("a recording under a minute is said in seconds, not rounded to 0 minutes",
                Transcriber.DescribeKill(Transcriber.MinimumWhisperTimeout, TimeSpan.FromSeconds(20)).Contains("20 seconds long"));
            check("WITNESS an hour-long recording's message says 4x applied",
                Transcriber.DescribeKill(TimeSpan.FromHours(4), TimeSpan.FromHours(1)).Contains("4x that."));
            check("a two-hour recording's message says the ceiling applied",
                Transcriber.DescribeKill(Transcriber.MaximumWhisperTimeout, TimeSpan.FromHours(2)).Contains("ceiling applied"));
        }

        /// <summary>
        /// What a whisper run leaves on disk, through Transcriber.Whisper so no child is spawned: a stub is there WHILE the
        /// run goes (N-audit-1106-041), a run that fails never overwrites a real transcript (N-audit-1106-040), and a stub
        /// of ours is not mistaken for one.
        /// </summary>
        private static void SelfCheckTranscriptKeeping(Action<string, bool> check, string scratch, string wav, DateTimeOffset startedAt)
        {
            Transcriber.WhisperRun savedRun = Transcriber.Whisper;
            try
            {
                // ---- a failed re-run on a capture's own WAV keeps the transcript beside it (N-audit-1106-040) ----
                string kept = System.IO.Path.Combine(scratch, "kept.transcript.txt");
                System.IO.File.WriteAllText(kept, "Standup\nRecorded: earlier\n" + new string('-', 48) + "\n\nAlice: we ship on Friday.\n");
                string before = System.IO.File.ReadAllText(kept);
                string duringKept = null;
                Transcriber.Whisper = delegate(string w, string exe, string model, out bool ok, out string why)
                {
                    duringKept = System.IO.File.ReadAllText(kept);
                    ok = false;
                    why = "simulated: whisper-cli exited 3";
                    return "";
                };
                bool keptRan;
                string keptText = Transcriber.Transcribe(wav, kept, "", "", "Standup", null, startedAt, out keptRan);
                check("a failed re-transcription leaves the transcript already beside the WAV untouched (N-audit-1106-040)",
                    !keptRan && System.IO.File.ReadAllText(kept) == before);
                check("a re-transcription puts no stub over a real transcript while it runs, either",
                    duringKept == before);
                check("WITNESS the kept transcript's failure still hands its reason back, for the Status line",
                    Transcriber.PendingReason(keptText) == "simulated: whisper-cli exited 3");

                // ---- a stub of ours is not a transcript: a newer failure replaces it ----
                string stale = System.IO.Path.Combine(scratch, "stale.transcript.txt");
                Transcriber.WriteStub(stale, "Standup", null, startedAt, "simulated: the first reason");
                Transcriber.Whisper = delegate(string w, string exe, string model, out bool ok, out string why)
                {
                    ok = false;
                    why = "simulated: the second reason";
                    return "";
                };
                bool staleRan;
                Transcriber.Transcribe(wav, stale, "", "", "Standup", null, startedAt, out staleRan);
                check("WITNESS a stub from an earlier failure is replaced by the newer failure's, so 'kept' is not 'any file'",
                    System.IO.File.ReadAllText(stale).Contains("simulated: the second reason"));

                // ---- the stub is down BEFORE whisper-cli starts (N-audit-1106-041) ----
                string fresh = System.IO.Path.Combine(scratch, "fresh.transcript.txt");
                string duringFresh = null;
                Transcriber.Whisper = delegate(string w, string exe, string model, out bool ok, out string why)
                {
                    duringFresh = System.IO.File.Exists(fresh) ? System.IO.File.ReadAllText(fresh) : "";
                    ok = true;
                    why = "";
                    return "Alice: hello.\n";
                };
                bool freshRan;
                Transcriber.Transcribe(wav, fresh, "", "", "Standup", null, startedAt, out freshRan);
                check("a stub is on disk WHILE whisper-cli runs, so a run the app's exit cuts short still leaves a transcript (N-audit-1106-041)",
                    duringFresh != null && Transcriber.IsPendingStub(duringFresh) && duringFresh.Contains(Transcriber.InterruptedReason));
                string freshAfter = System.IO.File.ReadAllText(fresh);
                check("WITNESS a run that succeeds replaces that stub with the words",
                    freshRan && freshAfter.Contains("Alice: hello.") && !Transcriber.IsPendingStub(freshAfter));

                // ---- a title that opens with the marker is a title, not a stub (N-cxr-w1-01) ----
                // The meeting's name is the header's first line, and "Transcribe a WAV file..." names it after the file.
                string titled = System.IO.Path.Combine(scratch, "titled.transcript.txt");
                System.IO.File.WriteAllText(titled, Transcriber.PendingMarker + "Standup\r\nRecorded: earlier\r\n" +
                                                    new string('-', 48) + "\r\n\r\nAlice: we ship on Friday.\r\n");
                string titledBefore = System.IO.File.ReadAllText(titled);
                string duringTitled = null;
                Transcriber.Whisper = delegate(string w, string exe, string model, out bool ok, out string why)
                {
                    duringTitled = System.IO.File.ReadAllText(titled);
                    ok = false;
                    why = "simulated: whisper-cli exited 3";
                    return "";
                };
                bool titledRan;
                Transcriber.Transcribe(wav, titled, "", "", Transcriber.PendingMarker + "Standup", null, startedAt, out titledRan);
                check("a transcript whose title opens with the pending marker is kept through a failed re-run, never read as a stub (N-cxr-w1-01)",
                    !titledRan && duringTitled == titledBefore && System.IO.File.ReadAllText(titled) == titledBefore);
                check("text with the marker and no header of ours is kept as the user's, not replaced as a stub",
                    !Transcriber.IsPendingStub(Transcriber.PendingMarker + "my own notes\n"));
                string titledStub = System.IO.Path.Combine(scratch, "titled-stub.transcript.txt");
                Transcriber.WriteStub(titledStub, Transcriber.PendingMarker + "Standup", null, startedAt, "simulated: titled reason");
                string titledStubText = System.IO.File.ReadAllText(titledStub);
                check("WITNESS a stub under that same title is still a stub, its reason read from the body",
                    Transcriber.IsPendingStub(titledStubText) && Transcriber.PendingReason(titledStubText) == "simulated: titled reason");
            }
            catch (Exception ex) { check("transcript keeping: " + ex.Message, false); }
            finally { Transcriber.Whisper = savedRun; }
        }

        /// <summary>
        /// A whisper-cli whose kill-on-close job Windows refuses is ended and the run says why (N-cxr-w1-02). The job is
        /// refused through Transcriber.AttachJob, and Windows PowerShell sleeping for 15 seconds stands in for whisper-cli
        /// through Transcriber.StartChild, so the real run is exercised with a child that does nothing and ends by itself
        /// even if this check's subject regresses.
        /// </summary>
        private static void SelfCheckJobRefused(Action<string, bool> check, string wav)
        {
            Func<ProcessStartInfo, Process> savedStart = Transcriber.StartChild;
            Func<Process, IDisposable> savedAttach = Transcriber.AttachJob;
            Process stand = null;
            bool aliveWhenRefused = false;
            try
            {
                string sleeper = System.IO.Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                if (!System.IO.File.Exists(sleeper))
                {
                    check("job refusal: Windows PowerShell, the stand-in child, is not on this machine", false);
                    return;
                }
                Transcriber.StartChild = delegate(ProcessStartInfo psi)
                {
                    psi.ArgumentList.Clear();
                    foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 15" })
                        psi.ArgumentList.Add(arg);
                    return Process.Start(psi);
                };
                Transcriber.AttachJob = delegate(Process child)
                {
                    try
                    {
                        stand = Process.GetProcessById(child.Id);
                        aliveWhenRefused = !stand.HasExited;
                    }
                    catch { }
                    return null;
                };
                bool ok;
                string why;
                Transcriber.Whisper(wav, sleeper, wav, out ok, out why);
                check("WITNESS the stand-in whisper-cli was running when its job was refused", aliveWhenRefused);
                check("a whisper-cli whose job Windows refuses is not run on: the run fails and says why (N-cxr-w1-02)",
                    !ok && why == Transcriber.JobRefusedReason);
                check("a whisper-cli whose job Windows refuses has ended by the time the run returns (N-cxr-w1-02)",
                    stand != null && stand.HasExited);
            }
            catch (Exception ex) { check("job refusal: " + ex.Message, false); }
            finally
            {
                Transcriber.StartChild = savedStart;
                Transcriber.AttachJob = savedAttach;
                if (stand != null)
                {
                    try { if (!stand.HasExited) stand.Kill(true); } catch { }
                    stand.Dispose();
                }
            }
        }

        /// <summary>
        /// A transcript that cannot be written is a failed run that says where the words are, and whisper-cli's own
        /// "&lt;name&gt;.whisper.txt" stays until the transcript is on disk (N-audit-1106-289). The real RunWhisper runs,
        /// with Windows PowerShell standing in for whisper-cli through Transcriber.StartChild and writing that file the way
        /// -otxt does, so the order of the read, the write and the delete is the shipped one. The transcript's path is a
        /// folder, which no file write can open. The job is stood in by a handle that holds nothing: this check is about
        /// the files, and N-cxr-w1-02's is about the job.
        /// </summary>
        private static void SelfCheckUnsavedTranscript(Action<string, bool> check, string scratch, string wav, DateTimeOffset startedAt)
        {
            const string Heard = "Alice: SENTINEL-HEARD-6e0d the words whisper heard.";
            Func<ProcessStartInfo, Process> savedStart = Transcriber.StartChild;
            Func<Process, IDisposable> savedAttach = Transcriber.AttachJob;
            string whisperText = Transcriber.WhisperOutputPath(wav);
            try
            {
                string powershell = System.IO.Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                if (!System.IO.File.Exists(powershell))
                {
                    check("unsaved transcript: Windows PowerShell, the stand-in child, is not on this machine", false);
                    return;
                }
                Transcriber.StartChild = delegate(ProcessStartInfo psi)
                {
                    int of = psi.ArgumentList.IndexOf("-of");
                    string target = (of >= 0 && of + 1 < psi.ArgumentList.Count ? psi.ArgumentList[of + 1] : "") + ".txt";
                    psi.ArgumentList.Clear();
                    foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                        "Set-Content -LiteralPath '" + target.Replace("'", "''") + "' -Value '" + Heard + "' -Encoding UTF8" })
                        psi.ArgumentList.Add(arg);
                    return Process.Start(psi);
                };
                Transcriber.AttachJob = delegate { return new CancellationTokenSource(); };

                string folder = System.IO.Path.Combine(scratch, "unwritable.transcript.txt");
                System.IO.Directory.CreateDirectory(folder);
                bool unsavedRan;
                string unsavedText = Transcriber.Transcribe(wav, folder, powershell, wav, "Standup", null, startedAt, out unsavedRan);
                string reason = Transcriber.PendingReason(unsavedText) ?? "(no reason)";
                check("a transcript that cannot be written is a failed run, never reported as transcribed (N-audit-1106-289): " + reason,
                    !unsavedRan && reason.StartsWith("whisper-cli transcribed it, but writing the transcript failed with ", StringComparison.Ordinal) &&
                    reason.EndsWith(", so its words are kept beside the audio in two-seconds.whisper.txt.", StringComparison.Ordinal));
                string kept = System.IO.File.Exists(whisperText) ? System.IO.File.ReadAllText(whisperText) : null;
                check("whisper-cli's own text stays beside the audio when the transcript cannot be written (N-audit-1106-289)",
                    kept != null && kept.Contains("SENTINEL-HEARD-6e0d"));

                string written = System.IO.Path.Combine(scratch, "written.transcript.txt");
                bool writtenRan;
                Transcriber.Transcribe(wav, written, powershell, wav, "Standup", null, startedAt, out writtenRan);
                string writtenText = System.IO.File.Exists(written) ? System.IO.File.ReadAllText(written) : "";
                check("WITNESS a transcript that is written holds the stand-in's words, and whisper-cli's own file is then removed",
                    writtenRan && writtenText.Contains("SENTINEL-HEARD-6e0d") && !System.IO.File.Exists(whisperText));
            }
            catch (Exception ex) { check("unsaved transcript: " + ex.Message, false); }
            finally
            {
                Transcriber.StartChild = savedStart;
                Transcriber.AttachJob = savedAttach;
                try { System.IO.File.Delete(whisperText); } catch { }
            }
        }

        /// <summary>
        /// The whisper verify probe behind Validate and "Set up Whisper for me" runs its child the way a transcription does.
        /// Windows PowerShell stands in for whisper-cli through Transcriber.StartChild, as in SelfCheckJobRefused, and the
        /// real WhisperInstaller.TryVerify runs. First the kill-on-close job is refused: the check must fail with the run's
        /// own reason and leave no child behind (N-bd-remembrance-1-01). Then the job holds nothing, the stand-in holds
        /// check.wav open past a bound shortened through WhisperInstaller.VerifyBound, and the kill is made to land late
        /// through Transcriber.KillChild, as a real one may: the check must wait the child out, so its scratch folder is
        /// gone when it returns (N-audit-1106-290). The overrun's two-second timer starts after the stand-in acknowledges
        /// opening the clip. Opening and waiting for that acknowledgement are bounded, and the child holds it for at most 15 seconds.
        /// The optional observer gives the windowless evidence host both actual stand-in PIDs so it can verify their exit.
        /// </summary>
        private static void SelfCheckVerifyChild(Action<string, bool> check, string wav, Action<int> observeChildPid = null)
        {
            Func<ProcessStartInfo, Process> savedStart = Transcriber.StartChild;
            Func<Process, IDisposable> savedAttach = Transcriber.AttachJob;
            Action<Process> savedKill = Transcriber.KillChild;
            TimeSpan savedBound = WhisperInstaller.VerifyBound;
            Process refused = null, overran = null;
            Task delayedKill = null;
            string folder = null;
            static void Reap(Process child)
            {
                if (child == null) return;
                try { if (!child.HasExited) child.Kill(true); child.WaitForExit(5000); } catch { }
                child.Dispose();
            }
            try
            {
                string powershell = System.IO.Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                if (!System.IO.File.Exists(powershell))
                {
                    check("verify probe: Windows PowerShell, the stand-in child, is not on this machine", false);
                    return;
                }
                // A short bound for both legs, so a probe that stopped attaching the job returns in a moment, not in five minutes.
                WhisperInstaller.VerifyBound = TimeSpan.FromSeconds(2);

                // ---- the job refused: no tick, and no child left running (N-bd-remembrance-1-01) ----
                bool aliveWhenRefused = false;
                Transcriber.StartChild = delegate(ProcessStartInfo psi)
                {
                    psi.ArgumentList.Clear();
                    foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 15" })
                        psi.ArgumentList.Add(arg);
                    Process child = Process.Start(psi);
                    if (child == null) return null;
                    try { observeChildPid?.Invoke(child.Id); }
                    catch { Reap(child); throw; }
                    return child;
                };
                Transcriber.AttachJob = delegate(Process child)
                {
                    try
                    {
                        refused = Process.GetProcessById(child.Id);
                        aliveWhenRefused = !refused.HasExited;
                    }
                    catch { }
                    return null;
                };
                string refusedDetail;
                bool refusedPassed = WhisperInstaller.TryVerify(powershell, wav, out refusedDetail, 16000);
                check("WITNESS verify probe: the stand-in whisper-cli was running when its job was refused", aliveWhenRefused);
                check("verify probe: a whisper-cli whose job Windows refuses fails the check with the run's own reason (N-bd-remembrance-1-01): " +
                      (refusedDetail ?? "(none)"),
                    !refusedPassed && refusedDetail == Transcriber.JobRefusedReason);
                check("verify probe: a whisper-cli whose job Windows refuses has ended by the time the check returns (N-bd-remembrance-1-01)",
                    refused != null && refused.HasExited);

                // ---- the overrun: the child is waited out before the scratch folder goes (N-audit-1106-290) ----
                bool acknowledged = false, heldAtKill = false;
                string readyName = @"Local\RemembranceVerify-" + Guid.NewGuid().ToString("N");
                using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, readyName, out bool created);
                if (!created) throw new InvalidOperationException("the private verify readiness event already exists");
                Transcriber.AttachJob = delegate { return new CancellationTokenSource(); };
                Transcriber.StartChild = delegate(ProcessStartInfo psi)
                {
                    int at = psi.ArgumentList.IndexOf("-f");
                    string clip = at >= 0 && at + 1 < psi.ArgumentList.Count ? psi.ArgumentList[at + 1] : "";
                    folder = System.IO.Path.GetDirectoryName(clip);
                    psi.Environment["REMEMBRANCE_VERIFY_WAV"] = clip;
                    psi.Environment["REMEMBRANCE_VERIFY_READY"] = readyName;
                    psi.ArgumentList.Clear();
                    // A short-lived reader can block the exclusive open. Retry that sharing violation only,
                    // and acknowledge while the resulting stream is still held.
                    foreach (string arg in new[] { "-NoProfile", "-NonInteractive", "-Command",
                        "$ErrorActionPreference = 'Stop'; $clock = [Diagnostics.Stopwatch]::StartNew(); " +
                        "while ($true) { try { $held = [IO.File]::Open($env:REMEMBRANCE_VERIFY_WAV, 'Open', 'Read', 'None'); break } " +
                        "catch [IO.IOException] { $cause = $_.Exception.GetBaseException(); if ($cause.HResult -ne -2147024864) { throw }; " +
                        "if ($clock.Elapsed.TotalSeconds -ge 10) { [Console]::Error.WriteLine($cause.Message + ' -- check.wav exclusive open timed out after 10 seconds'); exit 1 }; " +
                        "Start-Sleep -Milliseconds 50 } }; " +
                        "$signal = [Threading.EventWaitHandle]::OpenExisting($env:REMEMBRANCE_VERIFY_READY); " +
                        "try { [void]$signal.Set(); Start-Sleep -Seconds 15 } finally { $signal.Dispose(); $held.Dispose() }" })
                        psi.ArgumentList.Add(arg);
                    Process child = Process.Start(psi);
                    if (child == null) return null;
                    try
                    {
                        // TryVerify owns child. Keep a separate, open process handle for the delayed kill and final cleanup.
                        overran = Process.GetProcessById(child.Id);
                        _ = overran.SafeHandle;
                        observeChildPid?.Invoke(child.Id);
                        WaitForReady(child, ready);
                        acknowledged = true;
                        return child;
                    }
                    catch { Reap(child); throw; }
                };
                Transcriber.KillChild = delegate(Process child)
                {
                    string clip = System.IO.Path.Combine(folder ?? "", "check.wav");
                    heldAtKill = !child.HasExited && HeldOpen(clip);
                    // The kill lands late, as TerminateProcess may: it only starts the end, and the call returns at once.
                    delayedKill = Task.Run(delegate
                    {
                        Thread.Sleep(1500);
                        try { if (!overran.HasExited) overran.Kill(true); } catch { }
                    });
                };
                string overrunDetail;
                bool overrunPassed = WhisperInstaller.TryVerify(powershell, wav, out overrunDetail, 16000);
                if (!acknowledged) throw new InvalidOperationException(overrunDetail ?? "the stand-in did not acknowledge opening check.wav");
                bool folderGone = folder != null && !System.IO.Directory.Exists(folder);
                check("WITNESS verify probe: the stand-in held check.wav open when the overrun's kill was asked for", heldAtKill);
                check("verify probe: a whisper-cli that overran is waited out, so its scratch folder is gone when the check returns (N-audit-1106-290): " +
                      (overrunDetail ?? "(none)"),
                    !overrunPassed && overrunDetail == "it did not finish within five minutes." && folderGone);
            }
            catch (Exception ex) { check("verify probe: " + ex.Message, false); }
            finally
            {
                Transcriber.StartChild = savedStart;
                Transcriber.AttachJob = savedAttach;
                Transcriber.KillChild = savedKill;
                WhisperInstaller.VerifyBound = savedBound;
                if (delayedKill != null) delayedKill.Wait(5000);
                Reap(refused);
                Reap(overran);
                try { if (folder != null && System.IO.Directory.Exists(folder)) System.IO.Directory.Delete(folder, true); } catch { }
            }
        }

        private static void WaitForReady(Process child, EventWaitHandle ready)
        {
            var clock = Stopwatch.StartNew();
            while (!child.HasExited)
            {
                long remaining = 20000 - clock.ElapsedMilliseconds;
                if (remaining <= 0) break;
                if (ready.WaitOne((int)Math.Min(100L, remaining))) return;
            }
            if (ready.WaitOne(0)) return;

            long elapsed = clock.ElapsedMilliseconds;
            bool exited = child.HasExited;
            string state = exited ? "exited with code " + child.ExitCode.ToString(CultureInfo.InvariantCulture) : "still running";
            // The success path leaves both redirected streams for TryVerify. On failure, record the state
            // before stopping the child so an actual exit is distinguishable from the readiness deadline.
            if (!exited) { try { child.Kill(true); } catch { } }
            string tail;
            try
            {
                // A descendant could keep the write end open. Bound our wait for EOF as well as the read.
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                var read = ReadError(child.StandardError, limit.Token);
                tail = read.WaitAsync(limit.Token).GetAwaiter().GetResult().Trim();
            }
            catch (OperationCanceledException) { tail = "(stderr did not close within 1 second)"; }
            catch (Exception ex) { tail = "(stderr unavailable: " + ex.Message + ")"; }
            tail = tail.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');
            if (tail.Length > 256) tail = "..." + tail.Substring(tail.Length - 253);
            if (tail.Length == 0) tail = "(empty)";
            throw new InvalidOperationException("the stand-in did not acknowledge opening check.wav after " +
                elapsed.ToString(CultureInfo.InvariantCulture) + " ms (" + state + "). stderr: " + tail);

            static async Task<string> ReadError(System.IO.StreamReader reader, CancellationToken token)
            {
                using (reader) return await reader.ReadToEndAsync(token).ConfigureAwait(false);
            }
        }

        /// <summary>True while another process holds <paramref name="path"/> open with no sharing: the open below, which
        /// shares everything, is then refused.</summary>
        private static bool HeldOpen(string path)
        {
            if (!System.IO.File.Exists(path)) return false;
            try
            {
                using (new System.IO.FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read,
                           System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete)) { }
                return false;
            }
            catch (System.IO.IOException ex) { return ex.HResult == unchecked((int)0x80070020); } // ERROR_SHARING_VIOLATION
        }

        /// <summary>
        /// A recording whose transcription fails while Whisper is set up says it failed, and why, on the Status line and
        /// aloud; only one whose two Whisper paths name no files sends the user to set Whisper up (N-bd-w6-remembrance-1-01).
        /// The stop is the module's own, on fake devices, and the run is the real Transcribe with whisper-cli stood in by
        /// Transcriber.Whisper, so the reason read back is the one the stub on disk carries.
        /// </summary>
        private static void SelfCheckStopFailureStatus(Action<string, bool> check, string scratch)
        {
            Transcriber.WhisperRun savedRun = Transcriber.Whisper;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                string store = System.IO.Path.Combine(scratch, "stop-failure");
                System.IO.Directory.CreateDirectory(store);
                string exe = System.IO.Path.Combine(scratch, "stop-failure-whisper-cli.exe");
                string model = System.IO.Path.Combine(scratch, "stop-failure-ggml-base.en.bin");
                System.IO.File.WriteAllBytes(exe, new byte[16]);
                System.IO.File.WriteAllBytes(model, new byte[16]);
                Transcriber.Whisper = delegate(string w, string e, string m, out bool ok, out string why)
                {
                    ok = false;
                    why = "simulated: whisper-cli exited 3";
                    return "";
                };
                using (new RecorderSelfCheck.FakeDevices())
                {
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings s = host.SettingsFor(Id);
                    s.Set("storageLocation", store);
                    s.Set("summaryModelsCache", "alpha:1b");
                    s.Set("whisperExe", exe);
                    s.Set("whisperModel", model);
                    var module = new RemembranceModule();
                    module.Init(host);
                    try
                    {
                        Func<string> stopAndRead = delegate
                        {
                            module.StartRecordingForSelfTest();
                            Thread.Sleep(80);
                            module.StopRecordingForSelfTest();
                            bool finished = SpinWait.SpinUntil(delegate { ui.Drain(); return module.RenameRefusalForSelfTest() == null; },
                                TimeSpan.FromSeconds(15));
                            ui.Drain();
                            return finished ? module.StatusLine().Split('|')[0].Trim() : "(the stop did not finish)";
                        };
                        string failed = stopAndRead();
                        check("stop failure: with Whisper set up, a failed transcription says so and why, never that Whisper is not set up (N-bd-w6-remembrance-1-01): " +
                              failed,
                            failed.StartsWith("Saved, but transcription failed (simulated: whisper-cli exited 3): ", StringComparison.Ordinal)
                            && host.SaidLines.Contains("Recording saved, but transcription failed.")
                            && !host.SaidLines.Contains("Recording saved. Set up Whisper to transcribe it."));
                        s.Set("whisperExe", "");
                        string unset = stopAndRead();
                        check("WITNESS stop failure: with no whisper-cli set, the stop still says Whisper is not set up: " + unset,
                            unset.StartsWith("Saved (Whisper not set up): ", StringComparison.Ordinal)
                            && host.SaidLines.Contains("Recording saved. Set up Whisper to transcribe it."));
                    }
                    finally { module.Shutdown(); }
                }
            }
            catch (Exception ex) { check("stop failure: " + ex.Message, false); }
            finally
            {
                Transcriber.Whisper = savedRun;
                SynchronizationContext.SetSynchronizationContext(previous);
            }
        }

        /// <summary>A release lookup that gets no answer gives up at its own bound (F184).</summary>
        private static void SelfCheckLookupBound(Action<string, bool> check)
        {
            TimeSpan savedBound = WhisperInstaller.LookupBound;
            try
            {
                WhisperInstaller.LookupBound = TimeSpan.FromMilliseconds(250);
                using (var http = new System.Net.Http.HttpClient(new StalledHandler()))
                {
                    var stopwatch = Stopwatch.StartNew();
                    Task<WhisperInstaller.AssetLookup> lookup = WhisperInstaller.ResolveAssetAsync(http, CancellationToken.None);
                    bool finished = lookup.Wait(TimeSpan.FromSeconds(10));
                    stopwatch.Stop();
                    check("a release lookup that gets no answer gives up at its own bound, not the hour-long client "
                          + "timeout (" + stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms)",
                        finished && lookup.Result.Asset == null && lookup.Result.Failure != null
                        && lookup.Result.Failure.Contains("did not answer"));
                }
                // The converse: the caller's own cancellation is not dressed up as the bound firing.
                WhisperInstaller.LookupBound = TimeSpan.FromSeconds(30);
                using (var http = new System.Net.Http.HttpClient(new StalledHandler()))
                using (var cts = new CancellationTokenSource())
                {
                    Task<WhisperInstaller.AssetLookup> lookup = WhisperInstaller.ResolveAssetAsync(http, cts.Token);
                    cts.Cancel();
                    // The caller's cancellation SURFACES as one, so InstallAsync's own catch says "Setup was
                    // cancelled." The old witness accepted any text that was not the bound's, and the text was
                    // "Could not reach GitHub: A task was canceled." (RA-168).
                    bool ended = false, cancelled = false;
                    try { ended = lookup.Wait(TimeSpan.FromSeconds(10)); }
                    catch (AggregateException ex) { ended = true; cancelled = ex.InnerException is OperationCanceledException; }
                    check("WITNESS the caller's own cancellation surfaces as a cancellation, not as the bound and not as a GitHub failure",
                        ended && cancelled);
                }
            }
            catch (Exception ex) { check("lookup bound: " + ex.Message, false); }
            finally { WhisperInstaller.LookupBound = savedBound; }
        }

        /// <summary>
        /// A download the CALLER cancels leaves no .part behind, and a completed one keeps its file
        /// (N-remembrance-02). Shutdown cancels _installCts mid-install (F184), and until 2026-09-30 only the
        /// download's own idle bound deleted the partial, so a model download the user closed the app on
        /// stayed on disk until the next attempt. Driven against a scripted response body: the first chunk
        /// arrives, the second read blocks until the caller's token fires, so the .part is provably on disk
        /// when the cancel lands.
        /// </summary>
        private static void SelfCheckDownloadCleanup(Action<string, bool> check)
        {
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-dl-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                System.IO.Directory.CreateDirectory(scratch);
                string destination = System.IO.Path.Combine(scratch, "ggml-probe.bin");
                const string url = "https://example.invalid/ggml-probe.bin";
                var payload = new byte[3 * 65536 + 17];
                for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 31);

                // 1. The caller cancels after the first chunk has landed in the .part.
                var stalling = new StallingBody(payload, 65536);
                using (var http = new System.Net.Http.HttpClient(new ScriptedHandler(stalling, payload.Length)))
                using (var cts = new CancellationTokenSource())
                {
                    Task download = WhisperInstaller.DownloadAsync(http, url, destination, delegate { }, cts.Token);
                    bool stalled = stalling.Stalled.Wait(TimeSpan.FromSeconds(10));
                    bool partialOnDisk = System.IO.File.Exists(destination + ".part");
                    cts.Cancel();
                    bool cancelled = false;
                    bool ended;
                    try { ended = download.Wait(TimeSpan.FromSeconds(10)); }
                    catch (AggregateException ex) { ended = true; cancelled = ex.InnerException is OperationCanceledException; }
                    check("WITNESS the partial download was on disk while the download was in flight", stalled && partialOnDisk);
                    check("a download the CALLER cancels surfaces the cancellation, not a stall", ended && cancelled);
                    check("a download the CALLER cancels leaves no .part behind",
                        !System.IO.File.Exists(destination + ".part") && !System.IO.File.Exists(destination));
                }

                // 2. WITNESS: a download that completes keeps its file, byte for byte, and no .part.
                using (var http = new System.Net.Http.HttpClient(new ScriptedHandler(new StallingBody(payload, payload.Length), payload.Length)))
                {
                    var reported = new List<string>();
                    WhisperInstaller.DownloadAsync(http, url, destination, reported.Add, CancellationToken.None)
                        .Wait(TimeSpan.FromSeconds(10));
                    byte[] got = System.IO.File.Exists(destination) ? System.IO.File.ReadAllBytes(destination) : new byte[0];
                    check("WITNESS a completed download keeps its file, byte for byte", got.SequenceEqual(payload));
                    check("WITNESS ...leaves no .part", !System.IO.File.Exists(destination + ".part"));
                    // Progress is reported in 5-point steps, so a report at 95..99 leaves 100 unreported: the
                    // last report is at least 95%, never necessarily 100%.
                    int lastPercent = -1;
                    if (reported.Count > 0)
                    {
                        string last = reported[reported.Count - 1];
                        int colon = last.LastIndexOf(": ", StringComparison.Ordinal);
                        int.TryParse(last.Substring(colon + 2).TrimEnd('%'), NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out lastPercent);
                    }
                    check("WITNESS ...and reported its progress against the declared length (last report "
                          + lastPercent.ToString(CultureInfo.InvariantCulture) + "%)",
                        lastPercent >= 95);
                }
            }
            catch (Exception ex) { check("download cleanup: " + ex.Message, false); }
            finally
            {
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>
        /// DownloadAsync's two bounds fire on SILENCE (F184): no headers within LookupBound, then no bytes within
        /// ReadIdleBound, re-armed per read. Neither had an assertion or a mutation case; only the release
        /// lookup's bound did, so a regression in either was invisible to the suite (R-042). Both shortened for
        /// the check and put back.
        /// </summary>
        private static void SelfCheckDownloadBounds(Action<string, bool> check)
        {
            TimeSpan savedLookup = WhisperInstaller.LookupBound;
            TimeSpan savedIdle = WhisperInstaller.ReadIdleBound;
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-dlbound-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                System.IO.Directory.CreateDirectory(scratch);
                string destination = System.IO.Path.Combine(scratch, "stalled.bin");
                const string url = "https://example.invalid/stalled.bin";

                // 1. No headers, ever: the header phase is bounded by LookupBound.
                WhisperInstaller.LookupBound = TimeSpan.FromMilliseconds(250);
                WhisperInstaller.ReadIdleBound = TimeSpan.FromSeconds(30);
                using (var http = new System.Net.Http.HttpClient(new StalledHandler()))
                {
                    var stopwatch = Stopwatch.StartNew();
                    Task download = WhisperInstaller.DownloadAsync(http, url, destination, delegate { }, CancellationToken.None);
                    string failure = FailureOf(download, TimeSpan.FromSeconds(10));
                    stopwatch.Stop();
                    check("a download whose headers never arrive gives up at the header bound, in the bound's own words ("
                          + stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms)",
                        failure != null && failure.Contains("stalled") && failure.Contains("no answer")
                        && !System.IO.File.Exists(destination + ".part"));
                }

                // 2. Headers and one chunk, then silence: the body phase is bounded by ReadIdleBound.
                WhisperInstaller.LookupBound = TimeSpan.FromSeconds(30);
                WhisperInstaller.ReadIdleBound = TimeSpan.FromMilliseconds(250);
                var payload = new byte[2 * 65536];
                var stalling = new StallingBody(payload, 65536);
                using (var http = new System.Net.Http.HttpClient(new ScriptedHandler(stalling, payload.Length)))
                {
                    var stopwatch = Stopwatch.StartNew();
                    Task download = WhisperInstaller.DownloadAsync(http, url, destination, delegate { }, CancellationToken.None);
                    string failure = FailureOf(download, TimeSpan.FromSeconds(10));
                    stopwatch.Stop();
                    check("a download that falls silent after its first chunk gives up at the idle bound, not the hour-long client timeout ("
                          + stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms)",
                        failure != null && failure.Contains("stalled") && failure.Contains("no data") && stalling.Stalled.IsSet);
                    check("...and leaves no .part and no destination behind",
                        !System.IO.File.Exists(destination + ".part") && !System.IO.File.Exists(destination));
                }
            }
            catch (Exception ex) { check("download bounds: " + ex.Message, false); }
            finally
            {
                WhisperInstaller.LookupBound = savedLookup;
                WhisperInstaller.ReadIdleBound = savedIdle;
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>The message of the exception a task faulted with inside <paramref name="wait"/>; null when
        /// it completed cleanly or is still running.</summary>
        private static string FailureOf(Task task, TimeSpan wait)
        {
            try { task.Wait(wait); return null; }
            catch (AggregateException ex) { return ex.InnerException != null ? ex.InnerException.Message : ex.Message; }
        }

        /// <summary>
        /// The Ollama pull gives up on SILENCE at its own bounds -- no headers within PullHeaderBound, no
        /// progress line within PullIdleBound -- in words that name the bound, and reports the caller's
        /// cancellation as the caller's (RA-153, RA-160). Against scripted handlers; no server is involved.
        /// </summary>
        private static void SelfCheckPullBounds(Action<string, bool> check)
        {
            TimeSpan savedHeader = OllamaSummarizer.PullHeaderBound;
            TimeSpan savedIdle = OllamaSummarizer.PullIdleBound;
            const string endpoint = "http://127.0.0.1:1";
            try
            {
                // 1. Ollama never answers the POST.
                OllamaSummarizer.PullHeaderBound = TimeSpan.FromMilliseconds(250);
                OllamaSummarizer.PullIdleBound = TimeSpan.FromSeconds(30);
                using (var http = new System.Net.Http.HttpClient(new StalledHandler()))
                {
                    var stopwatch = Stopwatch.StartNew();
                    Task<OllamaSummarizer.PullResult> pull =
                        OllamaSummarizer.PullModelAsync(http, endpoint, "probe:1b", null, CancellationToken.None);
                    bool ended = pull.Wait(TimeSpan.FromSeconds(10));
                    stopwatch.Stop();
                    check("a pull Ollama never answers gives up at the header bound, in the bound's own words ("
                          + stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms)",
                        ended && !pull.Result.Ok && pull.Result.Message.Contains("stalled")
                        && pull.Result.Message.Contains("no answer"));
                }

                // 2. Two progress lines, then silence.
                OllamaSummarizer.PullHeaderBound = TimeSpan.FromSeconds(30);
                OllamaSummarizer.PullIdleBound = TimeSpan.FromMilliseconds(250);
                byte[] lines = System.Text.Encoding.UTF8.GetBytes(
                    "{\"status\":\"pulling manifest\"}\n{\"status\":\"downloading\",\"completed\":1,\"total\":100}\n");
                var payload = new byte[lines.Length + 64];   // more promised than delivered, so the stream stalls
                Array.Copy(lines, payload, lines.Length);
                var reported = new System.Collections.Concurrent.ConcurrentQueue<string>();
                var stalling = new StallingBody(payload, lines.Length);
                using (var http = new System.Net.Http.HttpClient(new ScriptedHandler(stalling, payload.Length)))
                {
                    var stopwatch = Stopwatch.StartNew();
                    Task<OllamaSummarizer.PullResult> pull =
                        OllamaSummarizer.PullModelAsync(http, endpoint, "probe:1b", reported.Enqueue, CancellationToken.None);
                    bool ended = pull.Wait(TimeSpan.FromSeconds(10));
                    stopwatch.Stop();
                    check("WITNESS the progress lines that did arrive were reported before the stall",
                        reported.Any(l => l.Contains("downloading")) && stalling.Stalled.IsSet);
                    check("a pull that falls silent mid-download gives up at the idle bound, not the six-hour client timeout ("
                          + stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms)",
                        ended && !pull.Result.Ok && pull.Result.Message.Contains("stalled")
                        && pull.Result.Message.Contains("no progress"));
                }

                // 3. The caller cancels mid-stream: the caller's doing, said as such.
                OllamaSummarizer.PullIdleBound = TimeSpan.FromSeconds(30);
                var held = new StallingBody(payload, lines.Length);
                using (var http = new System.Net.Http.HttpClient(new ScriptedHandler(held, payload.Length)))
                using (var cts = new CancellationTokenSource())
                {
                    Task<OllamaSummarizer.PullResult> pull =
                        OllamaSummarizer.PullModelAsync(http, endpoint, "probe:1b", null, cts.Token);
                    bool stalled = held.Stalled.Wait(TimeSpan.FromSeconds(10));
                    cts.Cancel();
                    bool ended = pull.Wait(TimeSpan.FromSeconds(10));
                    check("WITNESS the caller's own cancellation is reported as cancelled, not as a stall",
                        stalled && ended && !pull.Result.Ok && pull.Result.Message.Contains("cancelled")
                        && !pull.Result.Message.Contains("stalled"));
                }
            }
            catch (Exception ex) { check("pull bounds: " + ex.Message, false); }
            finally
            {
                OllamaSummarizer.PullHeaderBound = savedHeader;
                OllamaSummarizer.PullIdleBound = savedIdle;
            }
        }

        /// <summary>
        /// "Download that model" runs ONE pull at a time and under the module's Shutdown-cancelled token (RA-159,
        /// RA-160). The pull is a probe here that reports a line, holds until released or cancelled, and records
        /// the token it was handed; the reachability probe is bypassed through the StartRecommendedPull seam.
        /// </summary>
        private static void SelfCheckPullGate(Action<string, bool> check)
        {
            Func<string, string, Action<string>, CancellationToken, Task<OllamaSummarizer.PullResult>> savedPull = PullModel;
            Func<string, CancellationToken, Task<IReadOnlyList<string>>> savedLister = ListModels;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            var hold = new ManualResetEventSlim(false);
            var started = new ManualResetEventSlim(false);
            int calls = 0;
            int cancelledPulls = 0;
            CancellationToken seen = CancellationToken.None;
            // The shutdown check's TRACE (N-remembrance-pull-shutdown-flake-01): how many pull bodies ran, how the last
            // one ended and when, against the moment Shutdown returned. That check failed twice on hosted runners and
            // passed on every rerun, and neither run kept anything to say which part lost the race.
            int bodies = 0;
            int endedBodies = 0;
            string lastEnd = "no body ended";
            long lastEndTicks = 0;
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-pull-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                PullModel = delegate(string endpoint, string id, Action<string> report, CancellationToken token)
                {
                    Interlocked.Increment(ref calls);
                    seen = token;
                    // The token is watched through a REGISTRATION made here, while the source is certainly alive, and
                    // never through token.WaitHandle inside the body (N-remembrance-pull-shutdown-flake-01). Shutdown
                    // cancels _installCts and then disposes it, and a disposed source's WaitHandle throws
                    // ObjectDisposedException: a body that lost the CPU between started.Set() and building its wait
                    // array met a disposed source, faulted, and never counted the cancellation, so the check below
                    // failed with nothing wrong in Shutdown. A registration fires on Cancel whatever the body is doing,
                    // which is also how an HTTP pull sees the token; the body waits only on events this check owns.
                    var cancelledSignal = new ManualResetEventSlim(false);
                    CancellationTokenRegistration registration = token.Register(delegate { cancelledSignal.Set(); });
                    return Task.Run(delegate
                    {
                        Interlocked.Increment(ref bodies);
                        try
                        {
                            report(id + ": pulling manifest");
                            started.Set();
                            // Held until the check releases it OR the token fires, which is how the real pull ends
                            // under a cancelled token.
                            int woke = WaitHandle.WaitAny(new[] { hold.WaitHandle, cancelledSignal.WaitHandle }, TimeSpan.FromSeconds(10));
                            lastEnd = woke == 0 ? "released" : woke == 1 ? "woken by the token" : "timed out after 10 s";
                            // Stamped and counted as ended BEFORE the cancellation is counted: the check wakes on that count
                            // and reads the stamp, so counting first could print the previous body's end (Codex's review).
                            Interlocked.Exchange(ref lastEndTicks, Stopwatch.GetTimestamp());
                            Interlocked.Increment(ref endedBodies);
                            if (token.IsCancellationRequested) Interlocked.Increment(ref cancelledPulls);
                            return new OllamaSummarizer.PullResult
                            {
                                Ok = !token.IsCancellationRequested,
                                Message = token.IsCancellationRequested ? "The download of " + id + " was cancelled." : id + " is installed.",
                            };
                        }
                        catch (Exception ex)
                        {
                            lastEnd = "threw " + ex.GetType().Name;
                            Interlocked.Exchange(ref lastEndTicks, Stopwatch.GetTimestamp());
                            Interlocked.Increment(ref endedBodies);
                            throw;
                        }
                        finally
                        {
                            registration.Dispose();
                            cancelledSignal.Dispose();
                        }
                    });
                };
                ListModels = delegate { return Task.FromResult((IReadOnlyList<string>)new List<string> { "probe:1b" }); };

                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                host.SettingsFor(Id).Set("storageLocation", scratch);
                host.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                var module = new RemembranceModule();
                module.Init(host);

                string first = module.StartRecommendedPullForSelfTest("http://127.0.0.1:1", "probe:1b");
                bool began = started.Wait(TimeSpan.FromSeconds(5));
                check("WITNESS the first press starts the pull and says so",
                    first.StartsWith("Downloading", StringComparison.Ordinal) && began
                    && Interlocked.CompareExchange(ref calls, 0, 0) == 1);
                string second = module.StartRecommendedPullForSelfTest("http://127.0.0.1:1", "probe:1b");
                // WAITED FOR, not read once. The pull is reached inside the action's Task.Run, so a second
                // press that DID start one increments `calls` a few milliseconds later: reading it straight
                // after the press passed under the mutation that removes the gate, by timing alone, which the
                // RA-159 case caught as WRONG rather than FIRED on 2026-09-30. Two seconds is ample for a
                // queued pool item, so a second pull cannot hide behind the scheduler.
                bool secondStarted = SpinWait.SpinUntil(
                    delegate { return Interlocked.CompareExchange(ref calls, 0, 0) > 1; }, TimeSpan.FromSeconds(2));
                check("a second press while a pull is running starts no second pull",
                    !secondStarted && Interlocked.CompareExchange(ref calls, 0, 0) == 1);
                check("...and is told so", second.Contains("already running"));
                check("the pull runs under the module's own token, not CancellationToken.None", seen.CanBeCanceled);

                hold.Set();
                bool rearmed = SpinWait.SpinUntil(delegate { return !module.PullInFlightForSelfTest; }, TimeSpan.FromSeconds(5));
                ui.Drain();
                check("WITNESS the gate re-arms once the pull lands, and the selection is persisted",
                    rearmed && host.SettingsFor(Id).Get("summaryModel", "") == "probe:1b");
                hold.Reset();
                started.Reset();
                string third = module.StartRecommendedPullForSelfTest("http://127.0.0.1:1", "probe:1b");
                check("WITNESS ...so the next press pulls again",
                    third.StartsWith("Downloading", StringComparison.Ordinal) && started.Wait(TimeSpan.FromSeconds(5))
                    && Interlocked.CompareExchange(ref calls, 0, 0) == 2);

                module.Shutdown();
                long shutdownReturned = Stopwatch.GetTimestamp();
                bool cancelled = SpinWait.SpinUntil(
                    delegate { return Interlocked.CompareExchange(ref cancelledPulls, 0, 0) == 1; }, TimeSpan.FromSeconds(5));
                // The trace rides on the label, at its end, on every run: a failure on a hosted runner prints it in the
                // runner's PROBLEM line, and the marker CI keeps on a red run holds it too.
                long endedAt = Interlocked.Read(ref lastEndTicks);
                string endedWhen = endedAt == 0 ? "never" :
                    ((endedAt - shutdownReturned) * 1000 / Stopwatch.Frequency).ToString(CultureInfo.InvariantCulture) + " ms after Shutdown returned";
                check("Shutdown cancels a pull still in flight; trace: cancelled pulls "
                      + Interlocked.CompareExchange(ref cancelledPulls, 0, 0).ToString(CultureInfo.InvariantCulture)
                      + ", the token says cancelled " + (seen.IsCancellationRequested ? "yes" : "no")
                      + ", pull bodies run " + Interlocked.CompareExchange(ref bodies, 0, 0).ToString(CultureInfo.InvariantCulture)
                      + " and ended " + Interlocked.CompareExchange(ref endedBodies, 0, 0).ToString(CultureInfo.InvariantCulture)
                      + ", the last to end " + lastEnd + " " + endedWhen,
                    cancelled && seen.IsCancellationRequested);
            }
            catch (Exception ex) { check("pull gate: " + ex.Message, false); }
            finally
            {
                hold.Set();
                PullModel = savedPull;
                ListModels = savedLister;
                SynchronizationContext.SetSynchronizationContext(previous);
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>
        /// A pane action whose settings write fails says so instead of answering with a tick (RA-157), through
        /// AdoptWhisperPaths, the path RefreshWhisper and SetUpWhisperAsync both adopt through. The fake settings'
        /// FailSaves reproduces the false every shipped store returns, and puts the values back the way the
        /// host's fresh-from-disk instance shows them (N-blinkingled-02).
        /// </summary>
        private static void SelfCheckSaveReporting(Action<string, bool> check)
        {
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-save-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings settings = host.SettingsFor(Id);
                settings.Set("storageLocation", scratch);
                settings.Set("summaryModelsCache", "alpha:1b");
                settings.Set("whisperExe", @"c:\before\whisper-cli.exe");
                settings.Set("whisperModel", @"c:\before\ggml-base.en.bin");
                settings.Save();   // the "disk": what a failed write puts the values back to
                var module = new RemembranceModule();
                module.Init(host);

                settings.FailSaves = true;
                int loggedBefore = host.LoggedLines.Count;
                string answer = module.AdoptWhisperPathsForSelfTest(@"c:\found\whisper-cli.exe", @"c:\found\ggml-small.en.bin",
                    "✓ found whisper-cli.exe + ggml-small.en.bin");
                check("a Whisper adoption whose settings write fails is not answered with a tick",
                    !answer.StartsWith("✓", StringComparison.Ordinal) && answer.Contains("could not be written"));
                List<string> logged = host.LoggedLines;
                check("...and the log says which write did not land",
                    logged.Count == loggedBefore + 1 && logged[loggedBefore].Contains("Whisper paths")
                    && logged[loggedBefore].Contains("could not be written"));
                // WHAT THIS READS IS THE FILE, NOT THE SESSION (N-audit-1106-284). The fake puts its values back to the last
                // save that landed, which is what the settings FILE holds and the next launch reads; the shipped host's
                // one handle, which this module keeps from Init, still carries the new paths for the rest of the session,
                // as the answer says ("applies to this session only"). The label used to claim the module reads the old
                // paths again, which only the fake does.
                check("...and the settings file still holds the paths from before the click, what the next launch reads",
                    settings.Get("whisperExe", "") == @"c:\before\whisper-cli.exe"
                    && settings.Get("whisperModel", "") == @"c:\before\ggml-base.en.bin");

                settings.FailSaves = false;
                string landed = module.AdoptWhisperPathsForSelfTest(@"c:\found\whisper-cli.exe", @"c:\found\ggml-small.en.bin",
                    "✓ found whisper-cli.exe + ggml-small.en.bin");
                check("WITNESS a write that lands is answered with the tick and is what the module reads back",
                    landed.StartsWith("✓", StringComparison.Ordinal)
                    && settings.Get("whisperExe", "") == @"c:\found\whisper-cli.exe"
                    && host.LoggedLines.Count == loggedBefore + 1);
                module.Shutdown();
            }
            catch (Exception ex) { check("save reporting: " + ex.Message, false); }
            finally
            {
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        // ---- BUG-013: the pane's actions read what is on screen, and Apply keeps a background write ----------

        /// <summary>The action labelled <paramref name="label"/> in <paramref name="group"/>, or null. The group is
        /// part of the key because two cards can carry an action of the same name.</summary>
        private static PaneAction PaneActionFor(OptionsPane pane, string group, string label)
        {
            if (pane == null || pane.Actions == null) return null;
            foreach (PaneAction a in pane.Actions)
                if (a != null && string.Equals(a.Label, label, StringComparison.Ordinal)
                    && string.Equals(a.Group, group, StringComparison.Ordinal)) return a;
            return null;
        }

        /// <summary>
        /// Press <paramref name="action"/> the way the host does (OptionsWindow.BuildActionRow): the pending-aware
        /// delegate when it is set, handed <paramref name="onScreen"/>, else the saved-values one. The calling thread
        /// stands in for the UI thread, so <paramref name="ui"/> is drained while the action runs: its awaits resume
        /// through it, and so do the settings writes PersistOnUi posts. Null when it has not answered in time.
        /// </summary>
        private static string Press(PaneAction action, IReadOnlyDictionary<string, string> onScreen,
            RecorderSelfCheck.QueueSynchronizationContext ui, TimeSpan timeout)
        {
            if (action == null) return null;
            Task<string> pressed;
            try
            {
                pressed = action.InvokeWithPendingAsync != null
                    ? action.InvokeWithPendingAsync(onScreen)
                    : action.InvokeAsync != null ? action.InvokeAsync() : Task.FromResult("");
            }
            catch (Exception ex) { return "threw: " + ex.Message; }
            var stopwatch = Stopwatch.StartNew();
            while (!pressed.IsCompleted && stopwatch.Elapsed < timeout)
            {
                if (ui != null) ui.Drain();
                Thread.Sleep(5);
            }
            if (ui != null) ui.Drain();
            if (!pressed.IsCompleted) return null;
            if (pressed.IsFaulted)
                return "faulted: " + (pressed.Exception != null ? pressed.Exception.GetBaseException().Message : "");
            return pressed.IsCanceled ? "cancelled" : (pressed.Result ?? "");
        }

        /// <summary>The Status line's summary part, whole: from after "summary: " to the next "  |  " or the end, or
        /// "(no summary part)". Round 3 of lane feature/cli-model-effort pins it exactly in every shape, where Contains let
        /// a doubled "))" through (the second on-screen walk).</summary>
        private static string SummaryPartOf(string statusLine)
        {
            const string marker = "  |  summary: ";
            string line = statusLine ?? "";
            int at = line.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0) return "(no summary part)";
            string rest = line.Substring(at + marker.Length);
            int end = rest.IndexOf("  |  ", StringComparison.Ordinal);
            return end < 0 ? rest : rest.Substring(0, end);
        }

        private static Dictionary<string, string> CopyOf(IReadOnlyDictionary<string, string> values)
        {
            var copy = new Dictionary<string, string>(StringComparer.Ordinal);
            if (values != null) foreach (KeyValuePair<string, string> kv in values) copy[kv.Key] = kv.Value;
            return copy;
        }

        /// <summary>
        /// BUG-013 through the pane's own delegates, every server stood in for: "Download that model" pulls the model
        /// and asks the address the pane SHOWS, uses the saved value only for an id the pane did not hand over, saves
        /// no unrelated edit, answers a fast outcome in the pane and a slow one with its latest progress inside the
        /// (shortened) bound, and logs its start and its success; "Open the download pages…" opens the model on
        /// screen. The host floor is pinned against the delegate that needs it.
        /// </summary>
        private static void SelfCheckPendingActions(Action<string, bool> check)
        {
            Func<string, string, Action<string>, CancellationToken, Task<OllamaSummarizer.PullResult>> savedPull = PullModel;
            Func<string, CancellationToken, Task<IReadOnlyList<string>>> savedLister = ListModels;
            Func<string, CancellationToken, Task<bool>> savedReachable = IsReachable;
            TimeSpan savedBound = PullAnswerBound;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            var hold = new ManualResetEventSlim(true);   // open: a pull ends at once; Reset() holds the next one
            var pulls = new System.Collections.Concurrent.ConcurrentQueue<string>();
            string refusal = null;                        // non-null: the next pull is refused with these words
            bool reachable = true;
            string probed = null;
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-pending-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                IsReachable = delegate(string endpoint, CancellationToken token)
                {
                    probed = endpoint;
                    return Task.FromResult(reachable);
                };
                PullModel = delegate(string endpoint, string id, Action<string> report, CancellationToken token)
                {
                    pulls.Enqueue(id + " from " + endpoint);
                    string refuse = refusal;
                    return Task.Run(delegate
                    {
                        report(OllamaSummarizer.ProgressLine(id, "downloading", 1073741824L, 4294967296L));
                        WaitHandle.WaitAny(new[] { hold.WaitHandle, token.WaitHandle }, TimeSpan.FromSeconds(10));
                        if (refuse != null) return new OllamaSummarizer.PullResult { Ok = false, Message = refuse };
                        return new OllamaSummarizer.PullResult
                        {
                            Ok = !token.IsCancellationRequested,
                            Message = token.IsCancellationRequested ? "The download of " + id + " was cancelled." : id + " is installed.",
                        };
                    });
                };
                ListModels = delegate { return Task.FromResult((IReadOnlyList<string>)new List<string> { "qwen3:8b", "gemma3:4b" }); };

                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings settings = host.SettingsFor(Id);
                settings.Set("storageLocation", scratch);
                settings.Set("summaryModelsCache", "alpha:1b");
                settings.Set("whisperExe", @"c:\seeded\whisper-cli.exe");   // no machine walk in Load (RA-164)
                settings.Set("recommendedModel", "gemma3:4b");               // what was last applied
                settings.Set("ollamaEndpoint", "http://127.0.0.1:9");
                settings.Set("whisperModelChoice", "ggml-tiny.en.bin");
                settings.Save();
                var module = new RemembranceModule();
                module.Init(host);
                OptionsPane pane = host.OptionsPanes.Count > 0 ? host.OptionsPanes[0] : null;
                PaneAction download = PaneActionFor(pane, OllamaSetupCard, "Download that model");
                PaneAction openPages = PaneActionFor(pane, WhisperSetupCard, "Open the download pages…");

                // InvokeWithPendingAsync is host 1.2.5, and on an older host the property's setter does not exist.
                Version floor;
                check("WITNESS Download that model is handed what is on screen (InvokeWithPendingAsync is set)",
                    download != null && download.InvokeWithPendingAsync != null);
                check("the module asks for host 1.2.5 or newer, where InvokeWithPendingAsync arrived; it declares "
                      + module.Info.MinHostVersion,
                    Version.TryParse(module.Info.MinHostVersion, out floor) && floor >= new Version(1, 2, 5));

                Dictionary<string, string> onScreen = CopyOf(pane.Load());
                onScreen["recommendedModel"] = OllamaSummarizer.RecommendedDisplayFor("qwen3:8b");   // picked, not applied
                onScreen["ollamaEndpoint"] = "http://127.0.0.1:7";
                int loggedBefore = host.LoggedLines.Count;

                // ---- the model on screen is the one pulled, and a fast outcome is answered in the pane ----
                string answer = Press(download, onScreen, ui, TimeSpan.FromSeconds(10));
                string pulled;
                pulls.TryDequeue(out pulled);
                check("Download that model pulls the model ON SCREEN, not the saved one (BUG-013); it pulled " + (pulled ?? "nothing"),
                    pulled == "qwen3:8b from http://127.0.0.1:7");
                check("...and asks the address ON SCREEN whether Ollama is there; it asked " + (probed ?? "nothing"),
                    probed == "http://127.0.0.1:7");
                check("a pull that ends inside the bound is answered in the pane, not on a Status line nobody redraws: "
                      + (answer ?? "(no answer)"), answer == "✓ qwen3:8b is installed and selected.");
                check("...and the selection it answers about is what the module reads back",
                    settings.Get("summaryModel", "") == "qwen3:8b");
                check("the press saves no unrelated edit on screen: the saved address and choice are still the saved ones",
                    settings.Get("ollamaEndpoint", "") == "http://127.0.0.1:9" && settings.Get("recommendedModel", "") == "gemma3:4b");
                List<string> logged = host.LoggedLines.Skip(loggedBefore).ToList();
                check("the pull's start and its success are logged, naming the model and the address",
                    logged.Any(l => l.Contains("model pull started: qwen3:8b from http://127.0.0.1:7"))
                    && logged.Any(l => l.Contains("model pull finished: qwen3:8b is installed at http://127.0.0.1:7")));

                // ---- WITNESS: an id the pane did not hand over falls back to the saved value ----
                Dictionary<string, string> without = CopyOf(onScreen);
                without.Remove("recommendedModel");
                without.Remove("ollamaEndpoint");
                Press(download, without, ui, TimeSpan.FromSeconds(10));
                string fallback;
                pulls.TryDequeue(out fallback);
                check("WITNESS with the model and the address absent from what the pane handed over, the saved ones are used; it pulled "
                      + (fallback ?? "nothing"), fallback == "gemma3:4b from http://127.0.0.1:9");

                // ---- a pull still running at the bound: its latest progress, and it carries on ----
                PullAnswerBound = TimeSpan.FromMilliseconds(400);
                hold.Reset();
                var stopwatch = Stopwatch.StartNew();
                string held = Press(download, onScreen, ui, TimeSpan.FromSeconds(10));
                stopwatch.Stop();
                check("a pull still running at the bound is answered with its latest progress and carries on ("
                      + stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) + " ms of a 400 ms bound): "
                      + (held ?? "(no answer)"),
                    held == "⚠ qwen3:8b: downloading 25% (1.0 of 4.0 GB). The download carries on in the background;"
                            + " reopen this pane to see the Status line."
                    && stopwatch.ElapsedMilliseconds < 5000);
                check("...and that pull is still running when the answer comes", module.PullInFlightForSelfTest);
                hold.Set();
                SpinWait.SpinUntil(delegate { ui.Drain(); return !module.PullInFlightForSelfTest; }, TimeSpan.FromSeconds(5));
                ui.Drain();
                pulls.TryDequeue(out pulled);
                PullAnswerBound = savedBound;

                // ---- a refused pull is answered with its reason ----
                refusal = "pull model manifest: file does not exist";
                string refused = Press(download, onScreen, ui, TimeSpan.FromSeconds(10));
                refusal = null;
                pulls.TryDequeue(out pulled);
                check("a pull Ollama refuses is answered with its reason: " + (refused ?? "(no answer)"),
                    refused == "✗ pull model manifest: file does not exist");

                // ---- nothing answering: said before any pull starts ----
                reachable = false;
                int pullsBefore = pulls.Count;
                string unreachable = Press(download, onScreen, ui, TimeSpan.FromSeconds(10));
                reachable = true;
                // ...naming Get Ollama where it sits: in the same card, ABOVE this button since R2 put "Get Ollama" first
                // (lane feature/layout-remembrance), where the answer used to say "below".
                check("nothing answering at the address on screen is answered before any pull starts: " + (unreachable ?? "(no answer)"),
                    unreachable != null
                    && unreachable.StartsWith("✗ Nothing is answering at http://127.0.0.1:7", StringComparison.Ordinal)
                    && unreachable.Contains("\"Get Ollama (opens the site)\", in this card")
                    && pulls.Count == pullsBefore);

                // ---- the download pages follow the model on screen ----
                Dictionary<string, string> smallOnScreen = CopyOf(onScreen);
                smallOnScreen["whisperModelChoice"] = WhisperInstaller.Models.First(m => m.Id == "ggml-small.en.bin").Display;
                host.ClearOpenedLinks();
                Press(openPages, smallOnScreen, ui, TimeSpan.FromSeconds(5));
                check("Open the download pages opens the model ON SCREEN, not the saved one",
                    host.OpenedLinks.Contains(WhisperInstaller.ModelUrl("ggml-small.en.bin"))
                    && !host.OpenedLinks.Contains(WhisperInstaller.ModelUrl("ggml-tiny.en.bin")));

                module.Shutdown();
            }
            catch (Exception ex) { check("pending actions: " + ex.Message, false); }
            finally
            {
                hold.Set();
                PullModel = savedPull;
                ListModels = savedLister;
                IsReachable = savedReachable;
                PullAnswerBound = savedBound;
                SynchronizationContext.SetSynchronizationContext(previous);
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>
        /// BUG-013's Apply half, through the module's own background path: the pull lands while the pane is open on
        /// the old model and writes its selection the way it does in the app (PersistOnUi, on this thread, which
        /// stands in for the UI thread). That selection survives an Apply from a pane still showing the old value; a
        /// model the user picked on screen still wins over it; and an untouched Apply still persists what the pane
        /// derives, the preselected summary model, which the stop path reads from the store.
        /// </summary>
        private static void SelfCheckApplyKeepsBackgroundWrites(Action<string, bool> check)
        {
            Func<string, string, Action<string>, CancellationToken, Task<OllamaSummarizer.PullResult>> savedPull = PullModel;
            Func<string, CancellationToken, Task<IReadOnlyList<string>>> savedLister = ListModels;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-apply-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                PullModel = delegate(string endpoint, string id, Action<string> report, CancellationToken token)
                {
                    return Task.FromResult(new OllamaSummarizer.PullResult { Ok = true, Message = id + " is installed." });
                };
                ListModels = delegate { return Task.FromResult((IReadOnlyList<string>)new List<string> { "alpha:1b", "beta:7b" }); };

                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings settings = host.SettingsFor(Id);
                settings.Set("storageLocation", scratch);
                settings.Set("summaryModelsCache", "alpha:1b|beta:7b");
                settings.Set("whisperExe", @"c:\seeded\whisper-cli.exe");
                settings.Set("summaryModel", "alpha:1b");
                settings.Set("ollamaEndpoint", "http://127.0.0.1:9");
                settings.Save();
                var module = new RemembranceModule();
                module.Init(host);
                OptionsPane pane = host.OptionsPanes[0];
                // A pull pressed elsewhere lands: its selection is written on the UI thread once the queue drains.
                Func<string, bool> pullLands = delegate(string model)
                {
                    module.StartRecommendedPullForSelfTest("http://127.0.0.1:9", model);
                    return SpinWait.SpinUntil(delegate
                    {
                        ui.Drain();
                        return !module.PullInFlightForSelfTest && settings.Get("summaryModel", "") == model;
                    }, TimeSpan.FromSeconds(5));
                };

                // 1. The pull's selection lands after the pane loaded; Apply from the unchanged screen.
                IReadOnlyDictionary<string, string> loaded = pane.Load();
                bool landed = pullLands("beta:7b");
                bool applied = pane.Save(CopyOf(loaded));
                check("a model the pull selected while the pane was open survives an Apply from a pane still showing the"
                      + " old one (BUG-013); stored " + settings.Get("summaryModel", ""),
                    landed && applied && settings.Get("summaryModel", "") == "beta:7b");

                // 1b. The guard (N-cli-model-effort-07, lane feature/remembrance-backlog): the host's live refresh
                // (OptionsPane.NotifyInfoChanged) calls Load again between the pull's write and the Apply, and leaves the
                // editors showing the model from before the pull.
                loaded = pane.Load();
                bool refreshLanded = pullLands("delta:2b");
                pane.Load();
                bool refreshApplied = pane.Save(CopyOf(loaded));
                check("a model the pull selected survives an Apply after the pane's live refresh reloaded it, the editors still"
                      + " showing the old one (N-cli-model-effort-07); stored " + settings.Get("summaryModel", ""),
                    refreshLanded && refreshApplied && settings.Get("summaryModel", "") == "delta:2b");

                // 2. WITNESS: the user's own pick wins over the pull's background selection.
                loaded = pane.Load();
                pullLands("alpha:1b");
                Dictionary<string, string> edited = CopyOf(loaded);
                edited["summaryModel"] = "gamma:3b";
                pane.Save(edited);
                check("WITNESS a model the user picked on screen wins over the pull's background selection; stored "
                      + settings.Get("summaryModel", ""), settings.Get("summaryModel", "") == "gamma:3b");

                // 3. WITNESS: nothing stored, a preselection shown, nothing written in the background: an untouched
                // Apply stores what the pane shows, as it always has.
                settings.Set("summaryModel", "");
                settings.Save();
                loaded = pane.Load();
                string preselected;
                loaded.TryGetValue("summaryModel", out preselected);
                pane.Save(CopyOf(loaded));
                check("WITNESS an untouched Apply still persists the derived preselection, the model the stop path will"
                      + " summarize with; it showed " + (preselected ?? "nothing"),
                    !string.IsNullOrEmpty(preselected) && preselected != NoModelsPlaceholder
                    && settings.Get("summaryModel", "") == preselected);
                module.Shutdown();

                // 4. N-cli-model-effort-11 (lane feature/remembrance-backlog): an untouched Apply on a fresh install stores
                // no default nobody chose. The third on-screen walk's settings.json held "cloudProvider": "openai" and
                // "recommendedModel": "gemma4:12b" after an Apply, from a seed that set neither. Seeded with a whisper-cli
                // path, so the pane's one-time detection of an installed Whisper adds nothing of this machine's.
                var freshHost = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings fresh = freshHost.SettingsFor(Id);
                fresh.Set("storageLocation", scratch);
                fresh.Set("summaryModelsCache", "alpha:1b|beta:7b");
                fresh.Set("whisperExe", @"c:\seeded\whisper-cli.exe");
                var seeded = new HashSet<string>(fresh.Values.Keys, StringComparer.Ordinal);
                var freshModule = new RemembranceModule();
                freshModule.Init(freshHost);
                try
                {
                    OptionsPane freshPane = freshHost.OptionsPanes[0];
                    bool freshApplied = freshPane.Save(CopyOf(freshPane.Load()));
                    List<string> added = fresh.Values.Keys.Where(k => !seeded.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
                    check("an untouched Apply on a fresh install stores no default nobody chose, only the summary model the pane picked; added: " +
                          (added.Count == 0 ? "nothing" : string.Join(", ", added)),
                        freshApplied && added.Count == 1 && added[0] == "summaryModel" &&
                        fresh.Get("cloudProvider", null) == null && fresh.Get("recommendedModel", null) == null);
                    // WITNESS: a field the user changes is stored, its default included once something else was saved.
                    Dictionary<string, string> chosen = CopyOf(freshPane.Load());
                    chosen["cloudProvider"] = "openrouter";
                    freshPane.Save(chosen);
                    string afterChoice = fresh.Get("cloudProvider", "(unset)");
                    Dictionary<string, string> back = CopyOf(freshPane.Load());
                    back["cloudProvider"] = CloudProviders.Default;
                    freshPane.Save(back);
                    check("WITNESS a field the user changes is stored, the default too once another value was saved: " + afterChoice +
                          " then " + fresh.Get("cloudProvider", "(unset)"),
                        afterChoice == "openrouter" && fresh.Get("cloudProvider", null) == CloudProviders.Default);
                }
                finally { freshModule.Shutdown(); }
            }
            catch (Exception ex) { check("apply keeps background writes: " + ex.Message, false); }
            finally
            {
                PullModel = savedPull;
                ListModels = savedLister;
                SynchronizationContext.SetSynchronizationContext(previous);
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>
        /// The Ollama Refresh and Validate (2.0.0), pressed through the pane's own delegates with the address
        /// and the model ON SCREEN and every server stood in for. Refresh lists the models at the address shown and
        /// picks a first one only when nothing is picked on screen. Validate names the step that failed (nothing
        /// answering, no model picked, the model not installed, no answer to the test) or answers ✓ with the time the
        /// answer took, off the calling thread and one at a time. Its ":latest" rule is pinned directly.
        /// </summary>
        private static void SelfCheckSummaryButtons(Action<string, bool> check)
        {
            check("a model named without a tag is installed when Ollama lists it as name:latest",
                IsInstalled(new[] { "mistral:latest" }, "mistral") && IsInstalled(new[] { "Mistral:Latest" }, "mistral"));
            check("WITNESS a tagged name matches only itself: mistral:7b is not mistral:latest, nor mistral its :7b",
                IsInstalled(new[] { "mistral:7b" }, "mistral:7b") && !IsInstalled(new[] { "mistral:latest" }, "mistral:7b")
                && !IsInstalled(new[] { "mistral:7b" }, "mistral") && !IsInstalled(new string[0], "mistral"));

            Func<string, CancellationToken, Task<bool>> savedReachable = IsReachable;
            Func<string, CancellationToken, Task<IReadOnlyList<string>>> savedLister = ListModels;
            Func<string, string, string, string, string, Action<string>, CancellationToken, Task<OllamaSummarizer.SummaryResult>>
                savedSummarize = Summarize;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            var answers = new ManualResetEventSlim(true);   // open: the stand-in model answers at once
            bool reachable = true;
            string reachedAt = null, listedAt = null, askedModel = null;
            int answeredOn = 0;
            int requests = 0;
            var answer = new OllamaSummarizer.SummaryResult { Ok = true, Text = "Decisions: ship on Friday.\nBob writes the release notes." };
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-summarybox-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                IsReachable = delegate(string endpoint, CancellationToken token)
                {
                    reachedAt = endpoint;
                    return Task.FromResult(reachable);
                };
                ListModels = delegate(string endpoint, CancellationToken token)
                {
                    listedAt = endpoint;
                    return Task.FromResult((IReadOnlyList<string>)new List<string> { "alpha:1b", "beta:latest" });
                };
                Summarize = delegate(string endpoint, string model, string meetingName, string transcript,
                    string instructions, Action<string> report, CancellationToken token)
                {
                    Interlocked.Increment(ref requests);
                    askedModel = model;
                    answeredOn = Environment.CurrentManagedThreadId;
                    OllamaSummarizer.SummaryResult result = answer;
                    return Task.Run(delegate
                    {
                        answers.Wait(TimeSpan.FromSeconds(10));
                        return result;
                    });
                };

                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings settings = host.SettingsFor(Id);
                settings.Set("storageLocation", scratch);
                settings.Set("summaryModelsCache", "alpha:1b|beta:latest");
                settings.Set("whisperExe", @"c:\seeded\whisper-cli.exe");
                settings.Set("summaryModel", "alpha:1b");
                settings.Set("ollamaEndpoint", "http://127.0.0.1:9");
                settings.Save();
                var module = new RemembranceModule();
                module.Init(host);
                OptionsPane pane = host.OptionsPanes[0];
                // In "Set up and check Ollama" since R2 (lane feature/layout-remembrance); the Summary card's before that.
                PaneAction refresh = PaneActionFor(pane, OllamaSetupCard, "Refresh local models");
                PaneAction validate = PaneActionFor(pane, OllamaSetupCard, "Validate");
                check("WITNESS Set up and check Ollama offers Refresh local models and Validate", refresh != null && validate != null);
                check("...and neither of the buttons they replace: Find local summary models, Test the summarizer",
                    PaneActionFor(pane, OllamaSetupCard, "Find local summary models") == null
                    && PaneActionFor(pane, OllamaSetupCard, "Test the summarizer") == null);

                Dictionary<string, string> onScreen = CopyOf(pane.Load());
                onScreen["ollamaEndpoint"] = "http://127.0.0.1:7";
                onScreen["summaryModel"] = "beta";                    // untagged on screen; Ollama lists beta:latest
                int caller = Environment.CurrentManagedThreadId;

                // ---- every step passes ----
                string passed = Press(validate, onScreen, ui, TimeSpan.FromSeconds(10));
                check("Validate asks the address and the model ON SCREEN; it asked " + (reachedAt ?? "nothing") + ", listed "
                      + (listedAt ?? "nothing") + " and tested " + (askedModel ?? "nothing"),
                    reachedAt == "http://127.0.0.1:7" && listedAt == "http://127.0.0.1:7" && askedModel == "beta");
                check("a summary set-up that works is answered with all three steps and the time the answer took: "
                      + (passed ?? "(no answer)"),
                    passed != null
                    && passed.StartsWith("✓ Ollama answers, beta is installed, and it answered in ", StringComparison.Ordinal)
                    && passed.EndsWith(" s: Decisions: ship on Friday. Bob writes the release notes.", StringComparison.Ordinal));
                check("the test answer is asked for off the calling thread, so the pane stays live while the model loads",
                    answeredOn != 0 && answeredOn != caller);

                // ---- step 1: nothing answering ----
                reachable = false;
                int before = requests;
                string step1 = Press(validate, onScreen, ui, TimeSpan.FromSeconds(10));
                reachable = true;
                check("nothing answering is named as the step that failed, at the address on screen, and nothing further"
                      + " is tried: " + (step1 ?? "(no answer)"),
                    step1 != null
                    && step1.StartsWith("✗ Nothing is answering at http://127.0.0.1:7. Is Ollama running?", StringComparison.Ordinal)
                    && requests == before);

                // ---- step 2: no model, then a model Ollama does not have ----
                Dictionary<string, string> none = CopyOf(onScreen);
                none["summaryModel"] = NoModelsPlaceholder;
                string unpicked = Press(validate, none, ui, TimeSpan.FromSeconds(10));
                check("no model picked is named before anything is asked of a model: " + (unpicked ?? "(no answer)"),
                    unpicked == "✗ Pick a summary model first (\"Refresh local models\")." && requests == before);
                Dictionary<string, string> missing = CopyOf(onScreen);
                missing["summaryModel"] = "gamma:3b";
                string notInstalled = Press(validate, missing, ui, TimeSpan.FromSeconds(10));
                check("a model Ollama does not have is named as not installed, with the two buttons that fix it: "
                      + (notInstalled ?? "(no answer)"),
                    notInstalled == "✗ gamma:3b is not installed in Ollama. Use \"Download that model\" or \"Refresh local models\"."
                    && requests == before);

                // ---- step 3: the model does not answer ----
                answer = new OllamaSummarizer.SummaryResult { Ok = false, Message = "The model returned nothing." };
                string mute = Press(validate, onScreen, ui, TimeSpan.FromSeconds(10));
                answer = new OllamaSummarizer.SummaryResult { Ok = true, Text = "ok" };
                check("a model that does not answer the test is named as the step that failed: " + (mute ?? "(no answer)"),
                    mute == "✗ Ollama answers and beta is installed, but it did not answer the test: The model returned nothing.");

                // ---- one at a time ----
                answers.Reset();
                before = requests;
                Task<string> first = validate.InvokeWithPendingAsync(onScreen);
                SpinWait.SpinUntil(delegate { return requests == before + 1; }, TimeSpan.FromSeconds(5));
                string second = Press(validate, onScreen, ui, TimeSpan.FromSeconds(5));
                check("a second Validate while one is running starts no second check, and says so: " + (second ?? "(no answer)"),
                    second != null && second.StartsWith("⚠", StringComparison.Ordinal) && requests == before + 1);
                answers.Set();
                SpinWait.SpinUntil(delegate { ui.Drain(); return first.IsCompleted; }, TimeSpan.FromSeconds(5));

                // ---- Refresh: the address on screen, and a first pick only when nothing is picked ----
                settings.Set("summaryModel", "");
                settings.Save();
                listedAt = null;
                Dictionary<string, string> picked = CopyOf(onScreen);
                picked["summaryModel"] = "beta:latest";               // picked on screen, not applied
                string refreshed = Press(refresh, picked, ui, TimeSpan.FromSeconds(10));
                check("Refresh local models lists the models at the address ON SCREEN; it listed " + (listedAt ?? "nothing")
                      + ": " + (refreshed ?? "(no answer)"),
                    listedAt == "http://127.0.0.1:7" && refreshed != null && refreshed.StartsWith("✓ found 2", StringComparison.Ordinal));
                check("...and leaves a model picked on screen to Apply, choosing a first one only when nothing is picked",
                    settings.Get("summaryModel", "MISSING") == "");
                Press(refresh, none, ui, TimeSpan.FromSeconds(10));
                check("WITNESS with nothing picked on screen, Refresh chooses the first model it found",
                    settings.Get("summaryModel", "") == "alpha:1b");

                // ---- Summarize a transcript… names the button that exists ----
                string noModel = Press(PaneActionFor(pane, TryItCard, "Summarize a transcript…"), none, ui,
                    TimeSpan.FromSeconds(5));
                check("Summarize a transcript names the button that exists when no model is picked: " + (noModel ?? "(no answer)"),
                    noModel == "✗ Pick a summary model first (\"Refresh local models\").");
                module.Shutdown();
            }
            catch (Exception ex) { check("summary buttons: " + ex.Message, false); }
            finally
            {
                answers.Set();
                IsReachable = savedReachable;
                ListModels = savedLister;
                Summarize = savedSummarize;
                SynchronizationContext.SetSynchronizationContext(previous);
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>
        /// The Whisper Refresh and Validate, through the pane's own delegates with the paths ON SCREEN,
        /// over a scratch probe root (WhisperProbeRoots) and with the whisper-cli run stood in for (CheckWhisperRun): a
        /// self-test never spawns a child. Refresh's decision is pinned as a pure function first, then through the
        /// button: an existing pair on screen is kept and nothing is written, a missing one is replaced by the
        /// detected pair, and nothing found names the missing file. Validate names the step that failed (no exe, no
        /// model, a model too small to be one, a run that failed) or answers ✓ with the time the run took; it runs a
        /// 2-second clip, off the calling thread, one at a time, and leaves the install's check marker alone. The real
        /// install check is then run once on a file that is not a program, which creates no process, to prove its
        /// scratch folder goes even when whisper-cli cannot start.
        /// </summary>
        private static void SelfCheckWhisperButtons(Action<string, bool> check)
        {
            check("Refresh keeps an on-screen pair whose two files exist, whatever detection found",
                WhisperInstaller.PlanRefresh(true, true, true) == WhisperInstaller.RefreshStep.KeepOnScreen
                && WhisperInstaller.PlanRefresh(true, true, false) == WhisperInstaller.RefreshStep.KeepOnScreen);
            check("WITNESS Refresh adopts the detected pair when either file on screen is missing",
                WhisperInstaller.PlanRefresh(true, false, true) == WhisperInstaller.RefreshStep.AdoptDetected
                && WhisperInstaller.PlanRefresh(false, true, true) == WhisperInstaller.RefreshStep.AdoptDetected
                && WhisperInstaller.PlanRefresh(false, false, true) == WhisperInstaller.RefreshStep.AdoptDetected);
            check("Refresh says what is missing when either file on screen is missing and nothing was detected",
                WhisperInstaller.PlanRefresh(true, false, false) == WhisperInstaller.RefreshStep.NothingFound
                && WhisperInstaller.PlanRefresh(false, false, false) == WhisperInstaller.RefreshStep.NothingFound);

            Func<string, IReadOnlyList<string>> savedRoots = WhisperProbeRoots;
            Func<string, string, int, string> savedRun = CheckWhisperRun;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            var runs = new ManualResetEventSlim(true);   // open: the stand-in run answers at once
            string runFailure = null;
            string ranExe = null, ranModel = null;
            int ranSamples = 0, ranOn = 0, runCalls = 0;
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-whisperbox-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            var storage = new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage("remembrance-whisperbox");
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                // The pair on screen: a stand-in exe and an 11 MB "model" (FindModel's rule wants over 10 MB).
                string onScreenDir = System.IO.Path.Combine(scratch, "onscreen");
                System.IO.Directory.CreateDirectory(onScreenDir);
                string screenExe = System.IO.Path.Combine(onScreenDir, "whisper-cli.exe");
                string screenModel = System.IO.Path.Combine(onScreenDir, "ggml-base.en.bin");
                System.IO.File.WriteAllBytes(screenExe, new byte[16]);
                using (System.IO.FileStream f = System.IO.File.Create(screenModel)) f.SetLength(11L * 1024 * 1024);
                string tinyModel = System.IO.Path.Combine(onScreenDir, "ggml-partial.bin");
                System.IO.File.WriteAllBytes(tinyModel, new byte[1024]);
                // The probe root detection walks: a whole install with a different model in it.
                string probeRoot = System.IO.Path.Combine(scratch, "probe");
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(probeRoot, "bin"));
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(probeRoot, "models"));
                string probeExe = System.IO.Path.Combine(probeRoot, "bin", "whisper-cli.exe");
                string probeModel = System.IO.Path.Combine(probeRoot, "models", "ggml-small.en.bin");
                System.IO.File.WriteAllBytes(probeExe, new byte[16]);
                using (System.IO.FileStream f = System.IO.File.Create(probeModel)) f.SetLength(12L * 1024 * 1024);
                string[] roots = { probeRoot };
                WhisperProbeRoots = delegate { return roots; };
                CheckWhisperRun = delegate(string exe, string model, int clipSamples)
                {
                    Interlocked.Increment(ref runCalls);
                    ranExe = exe;
                    ranModel = model;
                    ranSamples = clipSamples;
                    ranOn = Environment.CurrentManagedThreadId;
                    runs.Wait(TimeSpan.FromSeconds(10));
                    return runFailure;
                };

                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                host.UseStorage(Id, storage);
                DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings settings = host.SettingsFor(Id);
                settings.Set("storageLocation", scratch);
                settings.Set("summaryModelsCache", "alpha:1b");
                settings.Set("whisperExe", @"c:\saved\whisper-cli.exe");
                settings.Set("whisperModel", @"c:\saved\ggml-base.en.bin");
                settings.Save();
                var module = new RemembranceModule();
                module.Init(host);
                OptionsPane pane = host.OptionsPanes[0];
                // In "Set up and check Whisper" since R2 (lane feature/layout-remembrance); the Transcription card's before that.
                PaneAction refresh = PaneActionFor(pane, WhisperSetupCard, "Refresh local models");
                PaneAction validate = PaneActionFor(pane, WhisperSetupCard, "Validate");
                check("WITNESS Set up and check Whisper offers Refresh local models, then Validate right after it",
                    refresh != null && validate != null
                    && Array.IndexOf(pane.Actions.ToArray(), validate) == Array.IndexOf(pane.Actions.ToArray(), refresh) + 1);
                check("...and no longer offers Find an installed Whisper",
                    PaneActionFor(pane, WhisperSetupCard, "Find an installed Whisper") == null);

                Dictionary<string, string> onScreen = CopyOf(pane.Load());
                onScreen["whisperExe"] = screenExe;
                onScreen["whisperModel"] = screenModel;
                int savesBefore = settings.SaveCount;

                // ---- Refresh: the pair on screen exists, so it is kept and nothing is written ----
                string kept = Press(refresh, onScreen, ui, TimeSpan.FromSeconds(5));
                check("Refresh keeps the pair ON SCREEN when both files exist and writes nothing: " + (kept ?? "(no answer)"),
                    kept != null && kept.StartsWith("✓ using whisper-cli.exe + ggml-base.en.bin", StringComparison.Ordinal)
                    && settings.SaveCount == savesBefore && settings.Get("whisperExe", "") == @"c:\saved\whisper-cli.exe");
                check("...and names the other model detection found, so the user can Browse to it",
                    kept != null && kept.Contains("also found: " + probeModel));

                // ---- Refresh: the pair on screen is missing, so the detected pair is adopted ----
                Dictionary<string, string> gone = CopyOf(onScreen);
                gone["whisperModel"] = System.IO.Path.Combine(onScreenDir, "ggml-deleted.bin");
                string adopted = Press(refresh, gone, ui, TimeSpan.FromSeconds(5));
                check("Refresh adopts the detected pair when a file on screen is missing: " + (adopted ?? "(no answer)"),
                    adopted == "✓ found whisper-cli.exe + ggml-small.en.bin"
                    && settings.Get("whisperExe", "") == probeExe && settings.Get("whisperModel", "") == probeModel);

                // ---- Refresh: nothing to adopt, so the missing file is named ----
                roots = new string[0];
                string nothing = Press(refresh, gone, ui, TimeSpan.FromSeconds(5));
                roots = new[] { probeRoot };
                check("with nothing detected, Refresh names the file on screen that is missing: " + (nothing ?? "(no answer)"),
                    nothing != null && nothing.StartsWith("✗ The model file is not at " + gone["whisperModel"], StringComparison.Ordinal));

                // ---- Validate: every step passes ----
                int caller = Environment.CurrentManagedThreadId;
                string passed = Press(validate, onScreen, ui, TimeSpan.FromSeconds(10));
                check("Validate runs the pair ON SCREEN on a 2-second clip at 16 kHz; it ran " + (ranModel ?? "nothing")
                      + " with " + ranSamples.ToString(CultureInfo.InvariantCulture) + " samples",
                    ranExe == screenExe && ranModel == screenModel && ranSamples == 2 * 16000);
                check("a pair that runs is answered with the model and the time the run took: " + (passed ?? "(no answer)"),
                    passed != null
                    && passed.StartsWith("✓ whisper-cli ran ggml-base.en.bin on a 2-second test clip in ", StringComparison.Ordinal)
                    && passed.EndsWith(" s", StringComparison.Ordinal));
                check("the test run happens off the calling thread, so the pane stays live while the model loads",
                    ranOn != 0 && ranOn != caller);

                // ---- Validate: each failing step by name ----
                int before = runCalls;
                Dictionary<string, string> noExe = CopyOf(onScreen);
                noExe["whisperExe"] = System.IO.Path.Combine(onScreenDir, "no-such-cli.exe");
                string step1 = Press(validate, noExe, ui, TimeSpan.FromSeconds(5));
                check("a whisper-cli that is not there is named as step 1, and nothing is run: " + (step1 ?? "(no answer)"),
                    step1 != null && step1.StartsWith("✗ whisper-cli is not at " + noExe["whisperExe"], StringComparison.Ordinal)
                    && runCalls == before);
                Dictionary<string, string> noModel = CopyOf(onScreen);
                noModel["whisperModel"] = "";
                string step2 = Press(validate, noModel, ui, TimeSpan.FromSeconds(5));
                check("an empty model path is named as step 2: " + (step2 ?? "(no answer)"),
                    step2 != null && step2.StartsWith("✗ The model path is empty.", StringComparison.Ordinal) && runCalls == before);
                Dictionary<string, string> partial = CopyOf(onScreen);
                partial["whisperModel"] = tinyModel;
                string small = Press(validate, partial, ui, TimeSpan.FromSeconds(5));
                check("a model file under detection's 10 MB rule is named as too small to be a model, and not run: "
                      + (small ?? "(no answer)"),
                    small != null && small.StartsWith("✗ ggml-partial.bin is 0.0 MB, too small to be a Whisper model", StringComparison.Ordinal)
                    && runCalls == before);

                // ---- every way out an answer names is one the pane still has (lane feature/layout-remembrance) ----
                // R2 replaced "Browse for whisper-cli…" and "Browse for a model…" with the Browse ("…") inside the two path
                // fields, so an answer still naming either would send a stuck user to a button that is not there: the dead end
                // the 1.0.7 advice was written to remove. Each answer is pinned to the field it names, not just to "no Browse".
                Dictionary<string, string> blankExe = CopyOf(onScreen);
                blankExe["whisperExe"] = "";
                string step0 = Press(validate, blankExe, ui, TimeSpan.FromSeconds(5));
                string pages = Press(PaneActionFor(pane, WhisperSetupCard, "Open the download pages…"), onScreen, ui, TimeSpan.FromSeconds(5));
                string throttled = WhisperInstaller.DescribeHttpFailure(429, "0");
                var namesAGoneButton = new List<string>();
                foreach (string said in new[] { step0, step1, step2, small, pages, throttled })
                    if (said == null || said.Contains("Browse for") || said.Contains("Browse actions")) namesAGoneButton.Add(said ?? "(no answer)");
                const string onExe = "or the \"…\" button on the whisper-cli path.";
                const string onModel = "or the \"…\" button on the Whisper model file.";
                bool namesTheField = step0 != null && step0.EndsWith(onExe, StringComparison.Ordinal)
                    && step1 != null && step1.EndsWith(onExe, StringComparison.Ordinal)
                    && step2 != null && step2.EndsWith(onModel, StringComparison.Ordinal)
                    && small != null && small.EndsWith(onModel, StringComparison.Ordinal)
                    && pages != null && pages.Contains(WhisperInstaller.ChooseFilesByHand)
                    && throttled.Contains(WhisperInstaller.ChooseFilesByHand);
                check("remembrance layout: each Whisper answer names the \"…\" of the path field to fix, never a removed Browse button"
                      + (namesAGoneButton.Count > 0 ? ": " + string.Join(" | ", namesAGoneButton) : ""),
                    namesAGoneButton.Count == 0 && namesTheField);
                runFailure = "whisper-cli exited 3 -- error: failed to load model";
                string failed = Press(validate, onScreen, ui, TimeSpan.FromSeconds(10));
                runFailure = null;
                check("a run that fails is named as step 3, with what the install check said: " + (failed ?? "(no answer)"),
                    failed == "✗ whisper-cli did not run the 2-second test clip: whisper-cli exited 3 -- error: failed to load model");

                // ---- Validate: one at a time ----
                runs.Reset();
                before = runCalls;
                Task<string> first = validate.InvokeWithPendingAsync(onScreen);
                SpinWait.SpinUntil(delegate { return runCalls == before + 1; }, TimeSpan.FromSeconds(5));
                string second = Press(validate, onScreen, ui, TimeSpan.FromSeconds(5));
                check("a second Validate while one is running starts no second run, and says so: " + (second ?? "(no answer)"),
                    second != null && second.StartsWith("⚠", StringComparison.Ordinal) && runCalls == before + 1);
                runs.Set();
                SpinWait.SpinUntil(delegate { ui.Drain(); return first.IsCompleted; }, TimeSpan.FromSeconds(5));

                // ---- Validate leaves the install's check marker alone, both ways ----
                string installRoot = WhisperInstaller.InstallRoot(storage.DataDirectory);
                WhisperInstaller.MarkUnverified(installRoot, "simulated: an earlier check failed");
                Press(validate, onScreen, ui, TimeSpan.FromSeconds(10));
                bool keptMarker = WhisperInstaller.IsMarkedUnverified(installRoot);
                WhisperInstaller.ClearUnverified(installRoot);
                runFailure = "whisper-cli exited 3";
                Press(validate, onScreen, ui, TimeSpan.FromSeconds(10));
                runFailure = null;
                check("Validate neither clears check-failed.txt when its run passes nor writes it when its run fails",
                    keptMarker && !WhisperInstaller.IsMarkedUnverified(installRoot));
                module.Shutdown();

                // ---- the real install check, on a file that is not a program: no process is created ----
                string before2 = string.Join("|", System.IO.Directory.GetDirectories(System.IO.Path.GetTempPath(), "dp-whisper-check-*"));
                string detail;
                bool verified = WhisperInstaller.TryVerify(screenExe, screenModel, out detail, 2 * 16000);
                string after2 = string.Join("|", System.IO.Directory.GetDirectories(System.IO.Path.GetTempPath(), "dp-whisper-check-*"));
                check("the install check deletes its scratch folder even when whisper-cli cannot start (" + (detail ?? "") + ")",
                    !verified && !string.IsNullOrEmpty(detail) && after2 == before2);
            }
            catch (Exception ex) { check("whisper buttons: " + ex.Message, false); }
            finally
            {
                runs.Set();
                WhisperProbeRoots = savedRoots;
                CheckWhisperRun = savedRun;
                SynchronizationContext.SetSynchronizationContext(previous);
                storage.Dispose();
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>
        /// The storage choice (2.0.0), pure and on disk: the two options and their ids; the migration from the old
        /// checkbox both ways; the strict day-folder and Snapshots-folder names with their near-misses; NewCapture's
        /// by-date paths (the flat names, in the folder for the capture's local start date); where a snapshot taken
        /// with nothing recording goes in each layout; and the purge over scratch roots with four-day-old files: old
        /// scratch and snapshots go, a transcript stays, a day or Snapshots folder this pass emptied goes, and neither a
        /// user's own empty folder of such a name, a near-miss folder, nor a foreign file in one is touched.
        /// </summary>
        private static void SelfCheckFolderLayout(Action<string, bool> check)
        {
            check("the storage choice offers exactly the owner's two options, in order",
                FolderLayout.Displays().SequenceEqual(new[] { "Create a folder per capture", "Create a folder by date" }));
            check("WITNESS each option maps to its own stable id and back",
                FolderLayout.FromDisplay(FolderLayout.ToDisplay(FolderLayout.PerCapture)) == FolderLayout.PerCapture
                && FolderLayout.FromDisplay(FolderLayout.ToDisplay(FolderLayout.ByDate)) == FolderLayout.ByDate
                && FolderLayout.PerCapture == "capture" && FolderLayout.ByDate == "date");
            check("text that is not one of the options stores nothing rather than a guess",
                FolderLayout.FromDisplay("") == null && FolderLayout.FromDisplay("Create a folder") == null);
            check("migration: the old checkbox OFF, which filed captures flat in the root, becomes a folder by date",
                FolderLayout.Migrate("", false) == FolderLayout.ByDate && FolderLayout.Migrate(null, false) == FolderLayout.ByDate);
            check("WITNESS migration: the old checkbox ON, or never set, stays a folder per capture",
                FolderLayout.Migrate("", true) == FolderLayout.PerCapture);
            check("a stored choice wins over the old checkbox, both ways, and an unknown one falls back to it",
                FolderLayout.Migrate(FolderLayout.PerCapture, false) == FolderLayout.PerCapture
                && FolderLayout.Migrate(FolderLayout.ByDate, true) == FolderLayout.ByDate
                && FolderLayout.Migrate("flat", false) == FolderLayout.ByDate);

            check("a folder named yyyy-MM-dd IS a day folder", CaptureStore.IsDayFolderName("2026-10-02"));
            check("a folder named for a date that does not exist is NOT a day folder (2026-13-45)",
                !CaptureStore.IsDayFolderName("2026-13-45"));
            check("near-misses are not day folders: a one-digit day, trailing text, a capture stamp, a word, nothing",
                !CaptureStore.IsDayFolderName("2026-10-2") && !CaptureStore.IsDayFolderName("2026-10-02 notes")
                && !CaptureStore.IsDayFolderName("2026-10-02 09-30-00") && !CaptureStore.IsDayFolderName("Zoom")
                && !CaptureStore.IsDayFolderName(""));
            check("WITNESS the folder named exactly Snapshots IS the snapshot folder", CaptureStore.IsSnapshotFolderName("Snapshots"));
            check("near-misses are not the snapshot folder: snapshots, Snapshots 2, My Snapshots",
                !CaptureStore.IsSnapshotFolderName("snapshots") && !CaptureStore.IsSnapshotFolderName("Snapshots 2")
                && !CaptureStore.IsSnapshotFolderName("My Snapshots"));

            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-layout-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                var fixture = new DateTimeOffset(new DateTime(2026, 8, 27, 9, 30, 0, DateTimeKind.Local));
                var byDateStore = new CaptureStore(scratch, FolderLayout.ByDate);
                CapturePaths byDate = byDateStore.NewCapture("Sprint Review", fixture);
                check("by date files a capture in the folder for its local start date",
                    byDate.Directory == System.IO.Path.Combine(scratch, "2026-08-27"));
                check("...under the capture's own name, so a file moved out of the folder still says what it is",
                    System.IO.Path.GetFileName(byDate.Audio) == "2026-08-27 09-30 Sprint Review.wav"
                    && System.IO.Path.GetFileName(byDate.Transcript) == "2026-08-27 09-30 Sprint Review.transcript.txt"
                    && System.IO.Path.GetFileName(byDate.Summary) == "2026-08-27 09-30 Sprint Review.summary.md"
                    && byDate.SnapshotPrefix == "2026-08-27 09-30 Sprint Review - snap");
                string stem = System.IO.Path.GetFileNameWithoutExtension(byDate.Audio);
                check("...each of which the purge reads in its day's folder: audio, both scratch tracks, a snapshot; never the transcript",
                    CaptureStore.NamesThisModuleWrites(System.IO.Path.GetFileName(byDate.Audio), false, "2026-08-27")
                    && CaptureStore.NamesThisModuleWrites(stem + AudioRecorder.SystemScratchSuffix, false, "2026-08-27")
                    && CaptureStore.NamesThisModuleWrites(stem + AudioRecorder.MicScratchSuffix, false, "2026-08-27")
                    && CaptureStore.NamesThisModuleWrites(byDate.SnapshotPrefix + " 2026-08-27 09-31-00.png", false, "2026-08-27")
                    && !CaptureStore.IsEphemeral(byDate.Transcript));
                var perCaptureStore = new CaptureStore(scratch, FolderLayout.PerCapture);
                CapturePaths perCapture = perCaptureStore.NewCapture("Sprint Review", fixture);
                check("WITNESS per capture still files a capture in its own folder under the bare names",
                    perCapture.Directory == System.IO.Path.Combine(scratch, "2026-08-27 09-30 Sprint Review")
                    && System.IO.Path.GetFileName(perCapture.Audio) == "recording.wav" && perCapture.SnapshotPrefix == "snap");
                check("a snapshot with nothing recording goes into that day's folder by date, and into Snapshots per capture",
                    byDateStore.SnapshotDirectory(fixture) == System.IO.Path.Combine(scratch, "2026-08-27")
                    && perCaptureStore.SnapshotDirectory(fixture) == System.IO.Path.Combine(scratch, "Snapshots"));

                // ---- the purge's walk over day folders and the Snapshots folder ----
                DateTime fourDaysAgo = DateTime.UtcNow.AddDays(-4);
                Action<string> age = delegate(string path)
                {
                    if (System.IO.File.Exists(path)) System.IO.File.SetLastWriteTimeUtc(path, fourDaysAgo);
                    else
                    {
                        System.IO.Directory.SetCreationTimeUtc(path, fourDaysAgo);
                        System.IO.Directory.SetLastWriteTimeUtc(path, fourDaysAgo);
                    }
                };
                Func<string, string> oldFile = delegate(string path)
                {
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                    System.IO.File.WriteAllBytes(path, new byte[64]);
                    age(path);
                    return path;
                };
                string walk = System.IO.Path.Combine(scratch, "walk");
                const string Base = "Standup - 2026-08-20 09-00-00";
                string keptDay = System.IO.Path.Combine(walk, "2026-08-20");      // old scratch + snapshot + transcript
                string emptiedDay = System.IO.Path.Combine(walk, "2026-08-21");   // old audio only
                string youngDay = System.IO.Path.Combine(walk, "2026-08-22");     // a young scratch
                string usersDay = System.IO.Path.Combine(walk, "2026-08-23");     // the user's own, empty
                string foreignDay = System.IO.Path.Combine(walk, "2026-08-24");   // the user's own files
                string notADay = System.IO.Path.Combine(walk, "2026-13-45");      // a module-shaped wav, wrong folder
                string snaps = System.IO.Path.Combine(walk, "Snapshots");          // old snaps and a foreign png
                string notSnaps = System.IO.Path.Combine(walk, "Snapshots 2");     // an old snap, wrong folder
                string oldScratch = oldFile(System.IO.Path.Combine(keptDay, Base + AudioRecorder.SystemScratchSuffix));
                string oldDaySnap = oldFile(System.IO.Path.Combine(keptDay, Base + " - snap 2026-08-20 09-05-00.png"));
                string oldIdleSnap = oldFile(System.IO.Path.Combine(keptDay, "snap 2026-08-20 18-00-00.png"));
                string transcript = System.IO.Path.Combine(keptDay, Base + ".transcript.txt");
                System.IO.File.WriteAllText(transcript, "kept");
                age(transcript);
                string oldAudio = oldFile(System.IO.Path.Combine(emptiedDay, "2026-08-21 10-00-00.wav"));
                System.IO.Directory.CreateDirectory(youngDay);
                string youngScratch = System.IO.Path.Combine(youngDay, Base + AudioRecorder.MicScratchSuffix);
                System.IO.File.WriteAllBytes(youngScratch, new byte[64]);
                System.IO.Directory.CreateDirectory(usersDay);
                string foreignWav = oldFile(System.IO.Path.Combine(foreignDay, "notes.wav"));
                string foreignPng = oldFile(System.IO.Path.Combine(foreignDay, "holiday.png"));
                string strayWav = oldFile(System.IO.Path.Combine(notADay, "2026-08-25 10-00-00.wav"));
                string oldSnap = oldFile(System.IO.Path.Combine(snaps, "snap 2026-08-20 09-00-00.png"));
                string oldSnap2 = oldFile(System.IO.Path.Combine(snaps, "snap 2026-08-20 09-00-00 (2).png"));
                string foreignInSnaps = oldFile(System.IO.Path.Combine(snaps, "holiday.png"));
                string snapInNearMiss = oldFile(System.IO.Path.Combine(notSnaps, "snap 2026-08-20 09-00-00.png"));
                string legacyRootSnap = oldFile(System.IO.Path.Combine(walk, "snap 2026-08-19 08-00-00.png"));
                foreach (string d in new[] { keptDay, emptiedDay, usersDay, foreignDay, notADay, snaps, notSnaps }) age(d);
                new CaptureStore(walk, FolderLayout.ByDate).Purge();
                check("WITNESS an old scratch track and old snapshots in a day folder are purged, by the flat rules",
                    !System.IO.File.Exists(oldScratch) && !System.IO.File.Exists(oldDaySnap) && !System.IO.File.Exists(oldIdleSnap));
                check("a transcript in a day folder is never purged, and the day folder holding it stays",
                    System.IO.File.Exists(transcript) && System.IO.Directory.Exists(keptDay));
                check("a day folder this pass emptied of this module's files is removed with its last one",
                    !System.IO.File.Exists(oldAudio) && !System.IO.Directory.Exists(emptiedDay));
                check("a young scratch in a day folder stays, and so does its folder",
                    System.IO.File.Exists(youngScratch) && System.IO.Directory.Exists(youngDay));
                check("a user's own empty date-named folder survives the purge, however old: this pass deleted nothing from it",
                    System.IO.Directory.Exists(usersDay));
                check("a foreign file in a day folder is never touched, wav or png, however old",
                    System.IO.File.Exists(foreignWav) && System.IO.File.Exists(foreignPng));
                check("a folder whose name is not a real date is not descended into, whatever it holds (2026-13-45)",
                    System.IO.File.Exists(strayWav));
                check("WITNESS old snapshots in the Snapshots folder are purged, collision suffix included",
                    !System.IO.File.Exists(oldSnap) && !System.IO.File.Exists(oldSnap2));
                check("a foreign png inside Snapshots is never touched, and the folder holding it stays",
                    System.IO.File.Exists(foreignInSnaps) && System.IO.Directory.Exists(snaps));
                check("a folder that only resembles Snapshots is not descended into (Snapshots 2)",
                    System.IO.File.Exists(snapInNearMiss));
                check("a legacy snapshot in the storage root is still purged as before",
                    !System.IO.File.Exists(legacyRootSnap));

                // Roots of their own, because a case-insensitive file system holds one of "Snapshots"/"snapshots".
                string lowerRoot = System.IO.Path.Combine(scratch, "lower");
                string lowerSnap = oldFile(System.IO.Path.Combine(lowerRoot, "snapshots", "snap 2026-08-20 09-00-00.png"));
                age(System.IO.Path.Combine(lowerRoot, "snapshots"));
                string emptiedRoot = System.IO.Path.Combine(scratch, "emptied");
                oldFile(System.IO.Path.Combine(emptiedRoot, "Snapshots", "snap 2026-08-20 09-00-00.png"));
                age(System.IO.Path.Combine(emptiedRoot, "Snapshots"));
                string emptyRoot = System.IO.Path.Combine(scratch, "empty");
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(emptyRoot, "Snapshots"));
                age(System.IO.Path.Combine(emptyRoot, "Snapshots"));
                foreach (string root in new[] { lowerRoot, emptiedRoot, emptyRoot })
                    new CaptureStore(root, FolderLayout.PerCapture).Purge();
                check("a user's own lower-case snapshots folder is not descended into, whatever it holds",
                    System.IO.File.Exists(lowerSnap));
                check("a Snapshots folder this pass emptied is removed with its last snapshot",
                    !System.IO.Directory.Exists(System.IO.Path.Combine(emptiedRoot, "Snapshots")));
                check("a Snapshots folder that was already empty survives: this pass deleted nothing from it",
                    System.IO.Directory.Exists(System.IO.Path.Combine(emptyRoot, "Snapshots")));
            }
            catch (Exception ex) { check("folder layout: " + ex.Message, false); }
            finally
            {
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>
        /// The storage choice through the module itself, with fake devices and the snapshot capture stood in for: an
        /// install whose old checkbox was OFF and that has no new key yet shows "Create a folder by date", records into
        /// a day folder under the flat names, files a snapshot taken with nothing recording into that day's folder, and
        /// an untouched Apply stores the new key while the old one stays as it was; per capture, such a snapshot goes
        /// into Snapshots. A start that fails removes the day folder it created, never one that was already there.
        /// </summary>
        private static void SelfCheckFolderLayoutInModule(Action<string, bool> check)
        {
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-bydate-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Func<string, bool> savedCapture = SnapshotCapture;
            Func<DateTimeOffset> savedClock = SnapshotClock;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            var shots = new System.Collections.Concurrent.ConcurrentQueue<string>();
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                var pinned = new DateTimeOffset(new DateTime(2026, 8, 27, 9, 30, 0, DateTimeKind.Local));
                SnapshotClock = delegate { return pinned; };
                SnapshotCapture = delegate(string png) { shots.Enqueue(png); return true; };
                Func<RemembranceModule, string> idleSnapshot = delegate(RemembranceModule m)
                {
                    string shot;
                    while (shots.TryDequeue(out shot)) { }
                    m.TakeSnapshotForSelfTest();
                    SpinWait.SpinUntil(delegate { return !shots.IsEmpty; }, TimeSpan.FromSeconds(3));
                    ui.WaitForPost(TimeSpan.FromSeconds(3));
                    ui.Drain();
                    return shots.TryDequeue(out shot) ? shot : null;
                };

                string byDateRoot = System.IO.Path.Combine(scratch, "bydate");
                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings settings = host.SettingsFor(Id);
                    settings.Set("storageLocation", byDateRoot);
                    settings.Set("summaryModelsCache", "alpha:1b");
                    settings.Set("whisperExe", @"c:\seeded\whisper-cli.exe");
                    settings.Set(FolderLayout.LegacySettingKey, "false");   // a 1.0.x install that filed captures flat
                    settings.Save();
                    var module = new RemembranceModule();
                    module.Init(host);
                    OptionsPane pane = host.OptionsPanes[0];
                    IReadOnlyDictionary<string, string> loaded = pane.Load();
                    string shown;
                    loaded.TryGetValue(FolderLayout.SettingKey, out shown);
                    check("an install whose old checkbox was OFF shows Create a folder by date until it chooses; it shows "
                          + (shown ?? "nothing"), shown == "Create a folder by date");

                    string idle = idleSnapshot(module);
                    check("by date, a snapshot taken with nothing recording goes into that day's folder, named as before: "
                          + (idle ?? "none"),
                        idle == System.IO.Path.Combine(byDateRoot, "2026-08-27", "snap 2026-08-27 09-30-00.png"));

                    module.StartRecordingForSelfTest();
                    ui.Drain();
                    CapturePaths paths = module.LastCaptureForSelfTest;
                    Thread.Sleep(80);   // a few buffers, so the save writes a recording
                    host.RaiseHostShutdown();   // the synchronous save
                    ui.Drain();
                    check("...and records into the folder for the day it started, under the flat names",
                        paths != null && CaptureStore.IsDayFolderName(System.IO.Path.GetFileName(paths.Directory))
                        && System.IO.File.Exists(paths.Audio)
                        && System.IO.Path.GetFileName(paths.Audio) == paths.BaseName + ".wav");

                    // Since N-cli-model-effort-11 an untouched Apply stores nothing it was not given to change: the layout
                    // shown is the old checkbox's meaning, read at use (FolderLayout.Migrate), so leaving folderLayout unset
                    // changes nothing, and settings.json keeps what was there, as 2.0.0 meant it to.
                    bool untouchedApplied = pane.Save(CopyOf(pane.Load()));
                    string stillShown;
                    pane.Load().TryGetValue(FolderLayout.SettingKey, out stillShown);
                    check("an untouched Apply leaves the old checkbox's key as it was, and the layout it means still shows: " + (stillShown ?? "nothing"),
                        untouchedApplied && settings.Get(FolderLayout.SettingKey, null) == null
                        && settings.Get(FolderLayout.LegacySettingKey, "MISSING") == "false" && stillShown == "Create a folder by date");
                    module.Shutdown();
                }

                string perCaptureRoot = System.IO.Path.Combine(scratch, "percapture");
                {
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    host.SettingsFor(Id).Set("storageLocation", perCaptureRoot);
                    host.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                    var module = new RemembranceModule();
                    module.Init(host);
                    string idle = idleSnapshot(module);
                    check("per capture, a snapshot taken with nothing recording goes into Snapshots, not the root: "
                          + (idle ?? "none"),
                        idle == System.IO.Path.Combine(perCaptureRoot, "Snapshots", "snap 2026-08-27 09-30-00.png"));
                    module.Shutdown();
                }

                // ---- a failed start: the day folder it made goes, one that was already there stays ----
                string freshRoot = System.IO.Path.Combine(scratch, "fresh");
                string keptRoot = System.IO.Path.Combine(scratch, "kept");
                string today = DateTimeOffset.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(keptRoot, today));   // the user's own, empty
                foreach (string root in new[] { freshRoot, keptRoot })
                {
                    using (var devices = new RecorderSelfCheck.FakeDevices())
                    {
                        devices.MicrophoneRefuses = true;
                        var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                        DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings settings = host.SettingsFor(Id);
                        settings.Set("storageLocation", root);
                        settings.Set("summaryModelsCache", "alpha:1b");
                        settings.Set("whisperExe", @"c:\seeded\whisper-cli.exe");
                        settings.Set(FolderLayout.SettingKey, FolderLayout.ByDate);
                        var module = new RemembranceModule();
                        module.Init(host);
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        module.Shutdown();
                    }
                }
                check("WITNESS a start that fails removes the empty day folder it created itself",
                    !System.IO.Directory.Exists(System.IO.Path.Combine(freshRoot, today)));
                check("a start that fails leaves an empty day folder that was already there",
                    System.IO.Directory.Exists(System.IO.Path.Combine(keptRoot, today)));
            }
            catch (Exception ex) { check("folder layout in the module: " + ex.Message, false); }
            finally
            {
                SnapshotCapture = savedCapture;
                SnapshotClock = savedClock;
                SynchronizationContext.SetSynchronizationContext(previous);
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>The flag's value as the host holds it now, "" when nothing was published.</summary>
        // ---- lane feature/cli-backend (2.1.0): the summary through a coding-agent CLI -----------------------------------
        //
        // Every CLI call goes to the shared runner's fake (DesktopAICompanion.CodingAgent.FakeCliProcess) through a runner
        // handed to the module before Init (CliForDiagnostics); no process is started. Whisper and the Ollama summary are
        // the module's own seams, as in SelfCheckBusyFlag.

        private static SettingField FieldFor(OptionsPane pane, string id)
        {
            if (pane == null || pane.Schema == null) return null;
            foreach (SettingField f in pane.Schema) if (f != null && f.Id == id) return f;
            return null;
        }

        /// <summary>The first schema field of <paramref name="group"/>: the one field the host reads every card-level flag
        /// from (FullWidth, PinTop, and since host 1.4.0 CardEnabledWhen, Collapsible and StartCollapsed), or null for a group
        /// with no field (lane feature/layout-remembrance).</summary>
        private static SettingField GroupLead(OptionsPane pane, string group)
        {
            if (pane == null || pane.Schema == null) return null;
            foreach (SettingField f in pane.Schema) if (f != null && string.Equals(f.Group, group, StringComparison.Ordinal)) return f;
            return null;
        }

        /// <summary>The labels of <paramref name="group"/>'s actions, in the order the host renders them, joined by "|".</summary>
        private static string ActionLabelsOf(OptionsPane pane, string group)
        {
            var labels = new List<string>();
            if (pane != null && pane.Actions != null)
                foreach (PaneAction a in pane.Actions)
                    if (a != null && string.Equals(a.Group, group, StringComparison.Ordinal)) labels.Add(a.Label);
            return string.Join("|", labels);
        }

        /// <summary>A summary file's text once it can be read whole, else null. The file exists from the moment the
        /// writer creates it, before its text is in, and the writer holds it open until then, so a bare File.Exists
        /// followed by a read races the write (a self-test run met that IOException on 2026-10-06).</summary>
        private static string ReadWhenWritten(string path)
        {
            try { return System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null; }
            catch (System.IO.IOException) { return null; }
        }

        private static void SelfCheckCliSummary(Action<string, bool> check)
        {
            // ---- the route's own policy ----
            check("remembrance cli: an install that never chose stays on Local Ollama, and so does an id this version does not know",
                SummaryRoute.ToDisplay("") == SummaryRoute.LocalDisplay && SummaryRoute.ToDisplay("gemini") == SummaryRoute.LocalDisplay &&
                SummaryRoute.AgentOf("local") == CodingAgentKind.None && SummaryRoute.AgentOf("") == CodingAgentKind.None);
            check("remembrance cli: each option is stored as its id, and text that is no option stores nothing",
                SummaryRoute.FromDisplay("Claude Code CLI") == "claude" && SummaryRoute.FromDisplay("Codex CLI") == "codex" &&
                SummaryRoute.FromDisplay("Local model") == "local" && SummaryRoute.FromDisplay("Local Ollama") == null && SummaryRoute.FromDisplay("Local model (default)") == null &&
                SummaryRoute.FromDisplay("") == null);
            check("remembrance cli: the one-call limit is 360 KB of UTF-8, counted in bytes rather than characters",
                SummaryRoute.FitsOneCall(360000) && !SummaryRoute.FitsOneCall(360001) && SummaryRoute.Utf8Bytes("é") == 2);
            // Since 2.3.0 the header names the model that ANSWERED and the effort (lane feature/cli-model-effort): a stream that
            // named no model says "its default model", as every Claude Code header did before; Codex's model is the slug sent.
            string header = SummaryRoute.FileHeader("Standup", CodingAgentKind.Claude, new CliAnswer { Effort = "medium" });
            string codexHeader = SummaryRoute.FileHeader("Standup", CodingAgentKind.Codex, new CliAnswer { Model = "text-only-low", Effort = "low" });
            check("remembrance cli: a CLI summary's header says where the transcript went and that the recording stayed",
                header.Contains("Model: Claude Code CLI, its default model at medium effort (the transcript was sent to Anthropic to be summarized; " +
                                "the recording and its transcription stayed on this machine)") &&
                codexHeader.Contains("Model: Codex CLI, text-only-low at low effort (the transcript was sent to OpenAI") &&
                !header.Contains("nothing left this machine"));
            string otherHeader = SummaryRoute.FileHeader("Standup", CodingAgentKind.Claude,
                new CliAnswer { Model = "claude-opus-selftest-1", RequestedModel = "haiku", Effort = "high" });
            check("remembrance cli model: a CLI summary's header names the model that answered, says when it is not the one asked for, and names the effort",
                otherHeader.Contains("Model: Claude Code CLI, claude-opus-selftest-1 (asked for haiku) at high effort (the transcript was sent to Anthropic"));

            Func<string, string, string, string, string, Action<string>, CancellationToken, Task<OllamaSummarizer.SummaryResult>>
                savedSummarize = Summarize;
            TranscribeFile savedTranscribe = TranscribeWav;
            Func<string, CancellationToken, Task<bool>> savedReachable = IsReachable;
            Func<string, CancellationToken, Task<IReadOnlyList<string>>> savedLister = ListModels;
            Func<string, string, Action<string>, CancellationToken, Task<OllamaSummarizer.PullResult>> savedPull = PullModel;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-cli-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            int localSummaries = 0, ollamaTouched = 0;
            string transcriptToGive = "Alice: we agreed to ship on Friday.\nBob: I will write the release notes.";
            Func<Func<bool>, bool> pumpUntil = delegate(Func<bool> condition)
            {
                return SpinWait.SpinUntil(delegate { ui.Drain(); return condition(); }, TimeSpan.FromSeconds(15));
            };
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                System.IO.Directory.CreateDirectory(scratch);
                string exe = System.IO.Path.Combine(scratch, "whisper-cli.exe");
                string model = System.IO.Path.Combine(scratch, "ggml-base.en.bin");
                System.IO.File.WriteAllBytes(exe, new byte[16]);
                System.IO.File.WriteAllBytes(model, new byte[16]);
                TranscribeWav = delegate(string wav, string transcriptPath, string whisperExe, string modelPath,
                    string meetingName, IReadOnlyList<string> attendees, DateTimeOffset? recordedAt, out bool did)
                {
                    did = true;
                    return transcriptToGive;
                };
                Summarize = delegate(string endpoint, string summaryModel, string meetingName, string transcript,
                    string instructions, Action<string> report, CancellationToken token)
                {
                    Interlocked.Increment(ref localSummaries);
                    return Task.FromResult(new OllamaSummarizer.SummaryResult { Ok = true, Text = "LOCAL SUMMARY" });
                };
                IsReachable = delegate { Interlocked.Increment(ref ollamaTouched); return Task.FromResult(true); };
                ListModels = delegate { Interlocked.Increment(ref ollamaTouched); return Task.FromResult((IReadOnlyList<string>)new List<string> { "alpha:1b" }); };
                PullModel = delegate(string endpoint, string id, Action<string> report, CancellationToken token)
                {
                    Interlocked.Increment(ref ollamaTouched);
                    return Task.FromResult(new OllamaSummarizer.PullResult { Ok = true, Message = "pulled" });
                };

                using (var cliScratch = new FakeCliScratch())
                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    var hold = new TaskCompletionSource<CliProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    bool holding = false;
                    var fake = new FakeCliProcess();
                    fake.Respond = delegate(FakeCliCall call, CancellationToken token)
                    {
                        if (call.IsModelCall && holding) return hold.Task;
                        return FakeCliProcess.Answering("CLI SUMMARY: ship on Friday; Bob writes the notes.")(call, token);
                    };
                    var runnerLog = new List<string>();
                    CodingAgentCli runner = cliScratch.NewRunner(fake, runnerLog);

                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings s = host.SettingsFor(Id);
                    s.Set("storageLocation", System.IO.Path.Combine(scratch, "store"));
                    s.Set("summaryOn", "true");
                    s.Set("ollamaEndpoint", "http://127.0.0.1:9");
                    s.Set("whisperExe", exe);
                    s.Set("whisperModel", model);
                    s.Set(SummaryRoute.SettingKey, "claude");    // no summaryModel at all: a CLI needs none
                    // A model list already discovered, so the pane's one free loopback discovery (AutoDiscoverModelsOnce,
                    // which runs on either route) stays out of the count the refusals below are judged by.
                    s.Set("summaryModelsCache", "alpha:1b");
                    var module = new RemembranceModule();
                    module.CliForDiagnostics = runner;
                    module.Init(host);
                    OptionsPane pane = host.OptionsPanes[0];

                    // ---- the pane: R2's cards, the radio, the greying ----
                    // The whole of R2 since lane feature/layout-remembrance: the three collapsible cards last, and each engine
                    // card greyed as a unit by CardEnabledWhen on its first field. The titles are the literal strings, so a
                    // renamed card fails here even though the code names it through a constant.
                    var groups = new List<string>();
                    foreach (SettingField f in pane.Schema) if (f != null && !groups.Contains(f.Group)) groups.Add(f.Group);
                    // Meetings after Hotkeys since 2.4.0, where the owner's approved plan of 2026-10-15 puts it (lane feature/meeting-end).
                    check("remembrance cli: the cards come in the approved mockup's order, the Status card first: " + string.Join(", ", groups),
                        string.Join("|", groups) == "Status|Sources|Hotkeys|Meetings|Storage|Transcription|Summary|Local Ollama|Cloud provider|" +
                            "Coding-agent CLI|After the summary|Set up and check Whisper|Set up and check Ollama|Try it on a file");
                    SettingField status = FieldFor(pane, "status");
                    check("remembrance cli: the Status card is one Info line, full width and pinned first",
                        status != null && status.Kind == SettingKind.Info && status.FullWidth && status.PinTop);
                    SettingField radio = FieldFor(pane, SummaryRoute.SettingKey);
                    check("remembrance cli: \"Summary runs on\" is a radio of its four options in the Summary card, beside the switch",
                        radio != null && radio.Kind == SettingKind.Radio && radio.Group == "Summary" &&
                        string.Join("|", radio.Options) == "Local model|Cloud provider|Claude Code CLI|Codex CLI" &&
                        FieldFor(pane, "summaryOn") != null && FieldFor(pane, "summaryOn").Group == "Summary");
                    // The local engine's two cards: the condition on each FIRST field (the only one the host reads), the exact
                    // string, and no copy of it on any row inside (one condition per card, BuildOptionsPane_Schema says why).
                    var wrong = new List<string>();
                    foreach (string card in new[] { "Local Ollama", OllamaSetupCard })
                    {
                        SettingField lead = GroupLead(pane, card);
                        if (lead == null || lead.CardEnabledWhen != "summaryRunsOn=Local model") wrong.Add(card);
                    }
                    if (GroupLead(pane, "Local Ollama") == null || GroupLead(pane, "Local Ollama").Id != "ollamaEndpoint") wrong.Add("ollamaEndpoint first");
                    if (FieldFor(pane, "summaryModel") == null || FieldFor(pane, "summaryModel").Group != "Local Ollama") wrong.Add("summaryModel");
                    if (FieldFor(pane, "recommendedModel") == null || FieldFor(pane, "recommendedModel").Group != OllamaSetupCard) wrong.Add("recommendedModel");
                    foreach (string id in new[] { "ollamaEndpoint", "summaryModel", "recommendedModel" })
                        if (FieldFor(pane, id) != null && !string.IsNullOrEmpty(FieldFor(pane, id).EnabledWhen)) wrong.Add(id + " has its own EnabledWhen");
                    check("remembrance cli: Local Ollama and Set up and check Ollama grey whole while a CLI is chosen (CardEnabledWhen)" +
                        (wrong.Count > 0 ? ": " + string.Join(", ", wrong) : ""), wrong.Count == 0);
                    wrong.Clear();
                    SettingField cliLead = GroupLead(pane, SummaryRoute.CardGroup);
                    if (cliLead == null || cliLead.Id != "cliNameClaude" || cliLead.CardEnabledWhen != "summaryRunsOn=Claude Code CLI|Codex CLI")
                        wrong.Add("the card's condition");
                    foreach (string id in new[] { "cliStatus" })
                    {
                        SettingField f = FieldFor(pane, id);
                        if (f == null || f.Kind != SettingKind.Info || f.Group != SummaryRoute.CardGroup || !string.IsNullOrEmpty(f.EnabledWhen)) wrong.Add(id);
                    }
                    check("remembrance cli: the CLI card greys whole while the summary runs locally (CardEnabledWhen)" +
                        (wrong.Count > 0 ? ": " + string.Join(", ", wrong) : ""), wrong.Count == 0);
                    wrong.Clear();
                    // N-cli-model-effort-15 (lane feature/remembrance-backlog): one CLI row per CLI, first in the card, each
                    // labelled as the radio names its CLI and live only while that CLI is chosen on screen.
                    foreach (string id in new[] { "cliNameClaude", "cliNameCodex" })
                    {
                        SettingField f = FieldFor(pane, id);
                        bool claude = id.EndsWith("Claude", StringComparison.Ordinal);
                        if (f == null || f.Kind != SettingKind.Info || f.Group != SummaryRoute.CardGroup ||
                            f.EnabledWhen != (claude ? SummaryRoute.OnClaudeCliOnly : SummaryRoute.OnCodexCliOnly) ||
                            f.Label != (claude ? "Claude Code CLI" : "Codex CLI")) wrong.Add(id);
                    }
                    if (FieldFor(pane, "cliName") != null) wrong.Add("the single CLI row is back");
                    if (IndexOfField(pane, "cliNameClaude") != IndexOfField(pane, "cliNameCodex") - 1 ||
                        IndexOfField(pane, "cliNameCodex") > IndexOfField(pane, "cliAccountClaude")) wrong.Add("the order");
                    check("remembrance cli: the CLI rows are one per CLI, first in the card, each live only while its CLI is chosen on screen" +
                        (wrong.Count > 0 ? ": " + string.Join(", ", wrong) : ""), wrong.Count == 0);
                    wrong.Clear();
                    // 2.3.0's round 2: one "signed in as" and one "Goes through" row per CLI, each live only while its CLI is
                    // chosen on screen, inside the card's own condition, and each label naming its CLI.
                    foreach (string id in new[] { "cliAccountClaude", "cliSendsClaude", "cliAccountCodex", "cliSendsCodex" })
                    {
                        SettingField f = FieldFor(pane, id);
                        bool claude = id.EndsWith("Claude", StringComparison.Ordinal);
                        if (f == null || f.Kind != SettingKind.Info || f.Group != SummaryRoute.CardGroup ||
                            f.EnabledWhen != (claude ? SummaryRoute.OnClaudeCliOnly : SummaryRoute.OnCodexCliOnly) ||
                            !f.Label.Contains(claude ? "Claude Code" : "Codex")) wrong.Add(id);
                    }
                    if (IndexOfField(pane, "cliNameCodex") > IndexOfField(pane, "cliAccountClaude") ||
                        IndexOfField(pane, "cliAccountClaude") > IndexOfField(pane, "cliAccountCodex") ||
                        IndexOfField(pane, "cliStatus") > IndexOfField(pane, "cliSendsClaude") ||
                        IndexOfField(pane, "cliSendsClaude") > IndexOfField(pane, "cliSendsCodex")) wrong.Add("the order");
                    check("remembrance cli: the signed-in and Goes through rows are one per CLI, each live only while its CLI is chosen on screen" +
                        (wrong.Count > 0 ? ": " + string.Join(", ", wrong) : ""), wrong.Count == 0);
                    wrong.Clear();
                    foreach (string id in new[] { "status", "summaryOn", SummaryRoute.SettingKey, "whisperExe", "whisperModel", "whisperModelChoice" })
                    {
                        SettingField f = FieldFor(pane, id);
                        SettingField lead = f != null ? GroupLead(pane, f.Group) : null;
                        if (f == null || !string.IsNullOrEmpty(f.EnabledWhen) || lead == null || !string.IsNullOrEmpty(lead.CardEnabledWhen)) wrong.Add(id);
                    }
                    check("WITNESS remembrance cli: the status, the switch, the radio and Whisper never grey, nor do their cards" +
                        (wrong.Count > 0 ? ": " + string.Join(", ", wrong) : ""), wrong.Count == 0);
                    check("remembrance cli: Try it on a file holds Transcribe and Summarize, and Set up and check Ollama the four Ollama buttons",
                        PaneActionFor(pane, TryItCard, "Transcribe a WAV file…") != null &&
                        PaneActionFor(pane, TryItCard, "Summarize a transcript…") != null &&
                        PaneActionFor(pane, OllamaSetupCard, "Refresh local models") != null &&
                        PaneActionFor(pane, OllamaSetupCard, "Download that model") != null &&
                        PaneActionFor(pane, OllamaSetupCard, "Get Ollama (opens the site)") != null &&
                        PaneActionFor(pane, OllamaSetupCard, "Validate") != null &&
                        PaneActionFor(pane, SummaryRoute.CardGroup, "Validate") != null &&
                        PaneActionFor(pane, SummaryRoute.CardGroup, "Update CLI") != null);

                    // ---- the optional Claude sign-in token (2.1.1, owner request 2026-10-07) ----
                    // Through the pane: the runner's own token checks are in its self-check, which this self-test runs too.
                    SettingField tokenRow = FieldFor(pane, "cliToken");
                    PaneAction removeToken = PaneActionFor(pane, SummaryRoute.CardGroup, "Remove token");
                    check("remembrance token: the CLI card has a Secret token row, live only while Claude Code is the CLI on screen, and a Remove token button that rebuilds the pane",
                        tokenRow != null && tokenRow.Kind == SettingKind.Secret && tokenRow.Group == SummaryRoute.CardGroup &&
                        tokenRow.EnabledWhen == "summaryRunsOn=Claude Code CLI" && removeToken != null && removeToken.ReloadPaneAfter);
                    // Lane feature/abi-pane-actions (BACKLOG N-cli-model-effort-05, PaneAction.EnabledWhen, host 1.7.0): the button
                    // greys with the token row it clears, on the very same condition; Validate and Update CLI serve either CLI
                    // and carry none. The grey-out and the refusal themselves are --wpf-options-selftest's.
                    PaneAction cliValidate = PaneActionFor(pane, SummaryRoute.CardGroup, "Validate");
                    PaneAction cliUpdate = PaneActionFor(pane, SummaryRoute.CardGroup, "Update CLI");
                    check("remembrance token: Remove token is live only while Claude Code is the CLI on screen, on the token row's own condition (" +
                          (removeToken != null ? removeToken.EnabledWhen ?? "(none)" : "(no button)") + ")",
                        removeToken != null && tokenRow != null && removeToken.EnabledWhen == tokenRow.EnabledWhen &&
                        removeToken.EnabledWhen == "summaryRunsOn=Claude Code CLI");
                    check("WITNESS remembrance token: Validate and Update CLI serve either CLI and carry no EnabledWhen of their own",
                        cliValidate != null && cliUpdate != null && string.IsNullOrEmpty(cliValidate.EnabledWhen) &&
                        string.IsNullOrEmpty(cliUpdate.EnabledWhen));
                    {
                        const string Token = "sk-ant-oat01-REMEMBRANCE-SELFTEST-not-a-real-token-0123";
                        string read;
                        Dictionary<string, string> withKey = CopyOf(pane.Load());
                        withKey["cliToken"] = "sk-ant-api03-not-a-sign-in-token";
                        withKey["summaryOn"] = "false";   // an edit the refused Apply must not save
                        bool refusedApply = !pane.Save(withKey);
                        check("remembrance token: an API key in the token row refuses the whole Apply and saves nothing",
                            refusedApply && runner.ReadClaudeToken(out read) == CodingAgentCli.ClaudeTokenState.None &&
                            s.GetBool("summaryOn", false) &&
                            host.LoggedLines.Exists(delegate(string l) { return l.Contains("sign-in token not stored: That is an Anthropic API key"); }));

                        Dictionary<string, string> typed = CopyOf(pane.Load());
                        typed["cliToken"] = "sk-ant-api03-typed";
                        string typedKey = Press(PaneActionFor(pane, SummaryRoute.CardGroup, "Validate"), typed, ui, TimeSpan.FromSeconds(10));
                        typed["cliToken"] = Token;
                        string typedToken = Press(PaneActionFor(pane, SummaryRoute.CardGroup, "Validate"), typed, ui, TimeSpan.FromSeconds(10));
                        FakeCliCall typedCall = fake.Calls.FindLast(delegate(FakeCliCall c) { return c.IsModelCall; });
                        string carried;
                        // 2.1.3: Validate keeps a typed token that answered (the host's rebuild after Validate empties the
                        // token box, so an Apply had nothing left to save).
                        check("remembrance token: Validate refuses an API key typed in the token row, and keeps a typed token that answers",
                            typedKey != null && typedKey.StartsWith("✗ That is an Anthropic API key", StringComparison.Ordinal) &&
                            typedToken != null && typedToken.StartsWith("✓ Claude Code", StringComparison.Ordinal) &&
                            typedToken.Contains("it is now saved: no Apply needed") && typedCall != null &&
                            typedCall.Environment.TryGetValue("CLAUDE_CODE_OAUTH_TOKEN", out carried) && carried == Token &&
                            runner.ReadClaudeToken(out read) == CodingAgentCli.ClaudeTokenState.Saved && read == Token);
                        // Cleared, so Apply's own sealing below is proved on its own.
                        runner.RemoveClaudeToken();

                        Dictionary<string, string> withToken = CopyOf(pane.Load());
                        withToken["cliToken"] = Token + "\n";
                        bool applied = pane.Save(withToken);
                        bool settingsHold = false;
                        foreach (KeyValuePair<string, string> kv in s.Values) settingsHold |= (kv.Value ?? "").Contains(Token);
                        bool scratchHolds = false;
                        foreach (string file in System.IO.Directory.GetFiles(cliScratch.Root, "*", System.IO.SearchOption.AllDirectories))
                        {
                            try { scratchHolds |= System.IO.File.ReadAllText(file).Contains(Token); } catch { }
                        }
                        check("remembrance token: Apply seals the token in the runner's folder, never in the settings, and Load shows only that one is saved",
                            applied && runner.ReadClaudeToken(out read) == CodingAgentCli.ClaudeTokenState.Saved && read == Token &&
                            !settingsHold && !scratchHolds && pane.Load()["cliToken"] == "set");

                        string removed = Press(removeToken, CopyOf(pane.Load()), ui, TimeSpan.FromSeconds(10));
                        check("remembrance token: Remove token deletes the saved token, and the row then loads empty",
                            removed != null && removed.StartsWith("✓ Removed.", StringComparison.Ordinal) &&
                            runner.ReadClaudeToken(out read) == CodingAgentCli.ClaudeTokenState.None && pane.Load()["cliToken"] == "");
                        check("remembrance token: no host or runner log line carries the token",
                            !host.LoggedLines.Exists(delegate(string l) { return l.Contains(Token); }) &&
                            !runnerLog.Exists(delegate(string l) { return l.Contains(Token); }));
                        fake.Clear();
                    }

                    IReadOnlyDictionary<string, string> shown = pane.Load();
                    // The module's default choice (2.3.0), from the constants, so a default the coordinator's eval changes
                    // moves the expectation with it; nothing has answered on the sign-in now in use (Remove token dropped it).
                    string defaultChoice = (SummaryRoute.DefaultClaudeModel.Length > 0 ? SummaryRoute.DefaultClaudeModel : "Claude Code's default model") +
                                           " at " + SummaryRoute.DefaultClaudeEffort + " effort";
                    check("remembrance cli: the saved choice shows on the radio, and the Status line names the CLI the summary runs on, with its model and effort: " +
                          SummaryPartOf(shown["status"]),
                        shown[SummaryRoute.SettingKey] == "Claude Code CLI" && SummaryPartOf(shown["status"]) == "on Claude Code CLI, " + defaultChoice);

                    // ---- the Ollama-only buttons refuse on a CLI, touching nothing ----
                    // Behind the host's greying of their card since lane feature/layout-remembrance: the second line of defence,
                    // pressed here past the host, which is the only way one can still be reached.
                    Dictionary<string, string> onCli = CopyOf(shown);
                    string notUsed = "✗ Not used while Summary runs on Claude Code CLI.";
                    int linksBefore = host.OpenedLinks.Count;
                    check("remembrance cli: Refresh local models, Download that model, Get Ollama and the Ollama Validate refuse on a CLI",
                        Press(PaneActionFor(pane, OllamaSetupCard, "Refresh local models"), onCli, ui, TimeSpan.FromSeconds(10)) == notUsed &&
                        Press(PaneActionFor(pane, OllamaSetupCard, "Download that model"), onCli, ui, TimeSpan.FromSeconds(10)) == notUsed &&
                        Press(PaneActionFor(pane, OllamaSetupCard, "Get Ollama (opens the site)"), onCli, ui, TimeSpan.FromSeconds(10)) == notUsed &&
                        Press(PaneActionFor(pane, OllamaSetupCard, "Validate"), onCli, ui, TimeSpan.FromSeconds(10)) == notUsed);
                    check("remembrance cli: ...and touch neither Ollama nor the browser", ollamaTouched == 0 && host.OpenedLinks.Count == linksBefore);
                    Dictionary<string, string> onLocal = CopyOf(shown);
                    onLocal[SummaryRoute.SettingKey] = "Local model";
                    check("WITNESS remembrance cli: with Local Ollama on screen those buttons are not refused",
                        module.CliRefusal(onLocal) == null);

                    // ---- the CLI card ----
                    runner.RefreshDetailsAsync(CodingAgentKind.Claude, CancellationToken.None).GetAwaiter().GetResult();
                    Func<int> codexStarts = delegate { return fake.Calls.FindAll(delegate(FakeCliCall c) { return c.IsCodex; }).Count; };
                    int codexStartsBeforeLoad = codexStarts();
                    shown = pane.Load();
                    // The pane's read of a CLI runs on the pool, so "starts no read" is a wait for one (round 3, the review of
                    // round 2: the text alone matched a read started by this Load, whose details had not come back yet).
                    bool codexReadByLoad = SpinWait.SpinUntil(delegate { return codexStarts() > codexStartsBeforeLoad; }, TimeSpan.FromSeconds(1.5));
                    check("remembrance cli: the card's CLI and Signed in as rows name Claude Code, its version, the model and effort chosen and the account: " +
                          shown["cliNameClaude"],
                        shown["cliNameClaude"] == "Claude Code 2.1.292, " + defaultChoice && shown["cliAccountClaude"] == "someone@example.invalid (max)" &&
                        shown["cliStatus"] == "Not validated yet. Press Validate.");
                    // N-cli-model-effort-15: the Codex row, the one the radio shows when Codex is chosen on screen, describes
                    // Codex and never the saved Claude Code, and reading it starts no Codex (the wait above).
                    check("remembrance cli: with Claude Code saved, the Codex CLI row describes Codex and starts no read: " + shown["cliNameCodex"],
                        shown["cliNameCodex"] == CliAccountNotReadYet(CodingAgentKind.Codex) && !codexReadByLoad);
                    check("remembrance cli: Goes through it says the transcript goes once per recording and the audio stays on local Whisper",
                        shown["cliSendsClaude"].Contains("transcript's text goes to Anthropic once per recording") &&
                        shown["cliSendsClaude"].Contains("transcription stays on local Whisper"));
                    // remembrance 2.3.1 (lane feature/cli-home-files): the Claude Code row ends by saying what a call leaves out
                    // of the user's own setup and that managed settings still apply; the Codex row never says it.
                    check("remembrance cli: Goes through Claude Code ends by saying the user's own hooks, CLAUDE.md and connectors are left out",
                        shown["cliSendsClaude"].EndsWith(" summarized by the local model instead. " + CodingAgentCliText.ClaudeOwnSetupLeftOut,
                            StringComparison.Ordinal));
                    check("remembrance cli: Goes through Codex never says what a Claude Code call leaves out",
                        shown["cliSendsCodex"].IndexOf(CodingAgentCliText.ClaudeOwnSetupLeftOut, StringComparison.Ordinal) < 0 &&
                        shown["cliSendsCodex"].EndsWith(" summarized by the local model instead.", StringComparison.Ordinal));
                    // 2.3.0's round 2: with Claude Code saved, the rows the radio shows when Codex is chosen on screen name
                    // OpenAI and read no Codex account (the first on-screen walk: "The transcript's text goes to Anthropic"
                    // with Codex chosen and not applied).
                    string codexAccountBefore = shown["cliAccountCodex"];
                    check("remembrance cli: with Claude Code saved, the Goes through row for Codex names OpenAI and its signed-in row starts no read: " +
                          codexAccountBefore,
                        shown["cliSendsCodex"].StartsWith("The transcript's text goes to OpenAI once per recording", StringComparison.Ordinal) &&
                        !shown["cliSendsCodex"].Contains("Anthropic") && codexAccountBefore == CliAccountNotReadYet(CodingAgentKind.Codex) &&
                        !codexReadByLoad);
                    // Round 3 (the second on-screen walk): the words say which CLI to choose, so they are true whichever the
                    // radio shows; "Press Validate." under Claude Code on screen sent the press to Claude Code.
                    check("remembrance cli: a signed-in row nothing has read says which CLI to choose before Validate: " +
                          CliAccountNotReadYet(CodingAgentKind.Codex),
                        CliAccountNotReadYet(CodingAgentKind.Codex) == "Not checked yet. Choose Codex CLI under \"Summary runs on\", then press Validate." &&
                        CliAccountNotReadYet(CodingAgentKind.Claude) == "Not checked yet. Choose Claude Code CLI under \"Summary runs on\", then press Validate.");
                    Dictionary<string, string> onCodex = CopyOf(shown);
                    onCodex[SummaryRoute.SettingKey] = "Codex CLI";
                    // N-cli-model-effort-07: each notification records the card's Status row as the host's refresh would read it.
                    var validateNotes = new List<string>();
                    Action noteValidate = delegate { string last = runner.LatestValidation() ?? ""; lock (validateNotes) validateNotes.Add(last); };
                    pane.InfoChanged += noteValidate;
                    string validated = Press(PaneActionFor(pane, SummaryRoute.CardGroup, "Validate"), onCodex, ui, TimeSpan.FromSeconds(15));
                    pane.InfoChanged -= noteValidate;
                    List<string> validateSeen;
                    lock (validateNotes) validateSeen = new List<string>(validateNotes);
                    check("remembrance live info: a CLI Validate tells the open pane once its answer is kept for the card's Status row: " +
                          string.Join(" | ", validateSeen),
                        validateSeen.Exists(n => n.StartsWith("\u2713 Codex: answered at ", StringComparison.Ordinal)));
                    // On the module's Codex defaults (2.3.0): the automatic pick, text-only-low, unless a default slug is chosen.
                    string codexRanOn = " on " + (SummaryRoute.DefaultCodexModel.Length > 0 ? SummaryRoute.DefaultCodexModel : "text-only-low") +
                                        " at " + SummaryRoute.DefaultCodexEffort + " effort.";
                    check("remembrance cli: Validate makes one tiny call through the CLI on screen and names its version and pick: " + validated,
                        validated != null && validated.StartsWith("✓ Codex 0.160.1 answered in", StringComparison.Ordinal) &&
                        validated.EndsWith(codexRanOn, StringComparison.Ordinal));
                    shown = pane.Load();
                    check("remembrance cli: after a Validate on Codex chosen on screen, its signed-in row is read and the Status row names Codex: " +
                          shown["cliStatus"],
                        shown["cliAccountCodex"] == "a ChatGPT account (Codex does not say which)" &&
                        shown["cliStatus"].StartsWith("✓ Codex: answered at ", StringComparison.Ordinal) &&
                        shown["cliStatus"].EndsWith(codexRanOn.TrimEnd('.'), StringComparison.Ordinal) &&
                        shown["cliNameClaude"].StartsWith("Claude Code 2.1.292, ", StringComparison.Ordinal));
                    // N-cli-model-effort-15, the third on-screen walk's screenshot 39 (Remembrance's row described Claude Code
                    // with Codex on screen): the row live under Codex names Codex, its version and its choice, while the saved
                    // CLI's row keeps describing Claude Code.
                    string codexChoice = (SummaryRoute.DefaultCodexModel.Length > 0 ? SummaryRoute.DefaultCodexModel : "automatic pick (text-only-low)") +
                                         " at " + SummaryRoute.DefaultCodexEffort + " effort";
                    check("remembrance cli: with Codex on screen and Claude Code saved, the live Codex CLI row describes Codex, not the saved CLI: " +
                          shown["cliNameCodex"],
                        shown["cliNameCodex"] == "Codex 0.160.1, " + codexChoice && !shown["cliNameCodex"].Contains("Claude"));
                    check("remembrance cli: Validate with Local Ollama on screen asks for a CLI first",
                        Press(PaneActionFor(pane, SummaryRoute.CardGroup, "Validate"), onLocal, ui, TimeSpan.FromSeconds(10)) == SummaryRoute.PickACliFirst);

                    // ---- the stop path: one CLI call, the single-shot prompt on stdin, no busy flag, the header ----
                    // On a SAVED model and effort away from the module's defaults, whatever the eval sets them to, so the call
                    // is seen running on what is saved rather than on a default it happens to equal (2.3.0). The pane still
                    // shows the defaults: the stop reads the saved settings, never the screen.
                    string savedModel = SummaryRoute.DefaultClaudeModel == "opus" ? "haiku" : "opus";
                    string savedEffort = SummaryRoute.DefaultClaudeEffort == "high" ? "low" : "high";
                    s.Set(SummaryRoute.ClaudeModelKey, savedModel);
                    s.Set(SummaryRoute.ClaudeEffortKey, savedEffort);
                    // And the settings opt-in SAVED on (2.7.0, lane feature/cli-followups) while the pane still shows it off,
                    // so the stop is seen reading the saved value and "Summarize a transcript…" below the one on screen.
                    s.Set(SummaryRoute.ClaudeSettingsOutKey, "true");
                    string savedAnswered = FakeCliProcess.AnsweredModelFor(savedModel);
                    fake.Clear();
                    holding = true;
                    // N-cli-model-effort-07 (lane feature/remembrance-backlog): the stop tells the open pane its Info rows
                    // changed, after the transcription and again once the summary is done. Each notification records the
                    // Status line at that moment, which is what the host's refresh reads through Load.
                    var infoNotes = new List<string>();
                    Action noteInfo = delegate { string line = module.StatusLine(); lock (infoNotes) infoNotes.Add(line); };
                    pane.InfoChanged += noteInfo;
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(80);
                    module.StopRecordingForSelfTest();
                    bool asked = pumpUntil(delegate { return fake.Calls.Exists(delegate(FakeCliCall c) { return c.IsModelCall; }); });
                    ui.Drain();
                    string busyDuringCall = BusyNow(host);
                    FakeCliCall summaryCall = fake.Calls.Find(delegate(FakeCliCall c) { return c.IsModelCall; });
                    holding = false;
                    // Answered on the family of the alias the call asked for, the init line echoing the request, as Claude Code does.
                    string askedAlias = summaryCall != null ? summaryCall.After("--model") : null;
                    hold.SetResult(FakeCliProcess.Result(0, FakeCliProcess.ClaudeStream("CLI SUMMARY: ship on Friday; Bob writes the notes.", false,
                        FakeCliProcess.AnsweredModelFor(askedAlias), askedAlias ?? "fake-default"), ""));
                    check("remembrance cli: a recording's summary goes through the CLI chosen, with no local model set",
                        asked && summaryCall != null && !summaryCall.IsCodex);
                    check("remembrance cli model: a recording's summary runs on the model and effort saved for the CLI, read at the stop: " +
                          (summaryCall == null ? "(no call)" : (summaryCall.After("--model") ?? "(no --model)") + " at " + (summaryCall.After("--effort") ?? "(no --effort)")),
                        summaryCall != null && summaryCall.After("--model") == savedModel && summaryCall.After("--effort") == savedEffort);
                    check("remembrance cli-followups: a recording's summary leaves the user's own Claude Code settings files out when the opt-in is saved on, read at the stop",
                        summaryCall != null && summaryCall.LeavesOutOwnClaudeSettings && onCli[SummaryRoute.ClaudeSettingsOutKey] == "false");
                    check("remembrance cli: remembrance.busy is clear while the CLI summarizes: nothing runs on this machine's GPU",
                        asked && busyDuringCall == "");
                    string stdinText = "";
                    try
                    {
                        System.Text.Json.Nodes.JsonObject message = System.Text.Json.Nodes.JsonNode.Parse(summaryCall.Input.Trim()) as System.Text.Json.Nodes.JsonObject;
                        System.Text.Json.Nodes.JsonArray content = message["message"]["content"] as System.Text.Json.Nodes.JsonArray;
                        stdinText = (string)content[content.Count - 1]["text"];
                    }
                    catch (Exception) { stdinText = ""; }
                    check("remembrance cli: the transcript goes on stdin in the single-shot prompt, never on the command line",
                        summaryCall != null && stdinText.Contains(transcriptToGive) && stdinText.StartsWith("Summarize this meeting transcript.", StringComparison.Ordinal) &&
                        !summaryCall.Arguments.Exists(delegate(string a) { return a.Contains("ship on Friday"); }));
                    check("remembrance cli: the CLI's system prompt is the summarizer's one line, not a coding agent's",
                        summaryCall != null && summaryCall.After("--system-prompt") == SummaryRoute.SystemPrompt);
                    string written = null;
                    pumpUntil(delegate
                    {
                        foreach (string f in System.IO.Directory.GetFiles(System.IO.Path.Combine(scratch, "store"), "*.summary.md", System.IO.SearchOption.AllDirectories))
                            written = ReadWhenWritten(f);
                        return written != null;
                    });
                    check("remembrance cli: the summary file carries the CLI's answer under the header that says where it went",
                        written != null && written.Contains("CLI SUMMARY: ship on Friday") && written.Contains("sent to Anthropic"));
                    check("remembrance cli model: the summary file's header names the model that answered and the effort it ran at",
                        written != null && written.Contains("Model: Claude Code CLI, " + savedAnswered + " at " + savedEffort +
                                                            " effort (the transcript was sent to Anthropic"));
                    string afterSummary = module.StatusLine();
                    check("remembrance cli model: the Status line names the model and effort saved and the model that answered the summary: " +
                          SummaryPartOf(afterSummary),
                        SummaryPartOf(afterSummary) == "on Claude Code CLI, " + savedModel + " at " + savedEffort + " effort, last answered on " + savedAnswered);
                    bool notifiedDone = pumpUntil(delegate
                    {
                        lock (infoNotes) return infoNotes.Exists(n => n.StartsWith("Transcript + summary: ", StringComparison.Ordinal));
                    });
                    pane.InfoChanged -= noteInfo;
                    List<string> notes;
                    lock (infoNotes) notes = new List<string>(infoNotes);
                    string noteHeads = string.Join(" | ", notes.Select(n => n.Split('|')[0].Trim()));
                    check("remembrance live info: a recording's transcription tells the open pane its Status line changed, while the summary runs: " + noteHeads,
                        notes.Exists(n => n.StartsWith("Transcribed: ", StringComparison.Ordinal)));
                    check("remembrance live info: a recording's summary tells the open pane once it is done, the Status line then naming what answered: " + noteHeads,
                        notifiedDone && notes.Exists(n => n.StartsWith("Transcript + summary: ", StringComparison.Ordinal) &&
                                                         n.Contains("last answered on " + savedAnswered)));
                    check("remembrance cli: ...and the local summarizer was never asked", localSummaries == 0);

                    // ---- over the one-call limit: the local map-reduce, as before ----
                    fake.Clear();
                    s.Set("summaryModel", "alpha:1b");
                    transcriptToGive = new string('w', SummaryRoute.MaximumTranscriptBytes + 1);
                    Thread.Sleep(1100);   // a distinct second, so the capture gets its own folder
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(80);
                    module.StopRecordingForSelfTest();
                    bool localRan = pumpUntil(delegate { return localSummaries > 0; });
                    check("remembrance cli: a transcript over the one-call limit is summarized by the local map-reduce instead",
                        localRan && !fake.Calls.Exists(delegate(FakeCliCall c) { return c.IsModelCall; }));
                    pumpUntil(delegate { return BusyNow(host) == ""; });

                    // ...and with no local model set, it is said in the Status line rather than dropped.
                    s.Set("summaryModel", "");
                    int localAfterFallback = localSummaries;
                    Thread.Sleep(1100);
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(80);
                    module.StopRecordingForSelfTest();
                    bool said = pumpUntil(delegate { return module.StatusLine().Contains("too long for one Claude Code CLI call"); });
                    check("remembrance cli: a recording too long for one call, with no local model set, is said, not dropped",
                        said && localSummaries == localAfterFallback && !fake.Calls.Exists(delegate(FakeCliCall c) { return c.IsModelCall; }));
                    string huge = System.IO.Path.Combine(scratch, "Huge.transcript.txt");
                    System.IO.File.WriteAllText(huge, new string('w', SummaryRoute.MaximumTranscriptBytes + 1));
                    host.PickedFiles = new List<string> { huge };
                    // The press answers about the SCREEN, so the screen shows no summary model (the discovered list would
                    // otherwise put its first entry in the dropdown).
                    Dictionary<string, string> onCliNoModel = CopyOf(onCli);
                    onCliNoModel["summaryModel"] = "";
                    string refusedHuge = Press(PaneActionFor(pane, "Try it on a file", "Summarize a transcript…"), onCliNoModel, ui, TimeSpan.FromSeconds(10));
                    check("remembrance cli: Summarize a transcript refuses a file too long for one call when no local model is set: " + refusedHuge,
                        refusedHuge != null && refusedHuge.StartsWith("✗ Huge is too long for one Claude Code CLI call", StringComparison.Ordinal) &&
                        localSummaries == localAfterFallback);

                    // ---- Summarize a transcript… follows the route on screen ----
                    fake.Clear();
                    int localBefore = localSummaries;
                    string manual = System.IO.Path.Combine(scratch, "Planning.transcript.txt");
                    System.IO.File.WriteAllText(manual, "Carol: the launch moves to May.");
                    host.PickedFiles = new List<string> { manual };
                    holding = true;
                    hold = new TaskCompletionSource<CliProcessResult>(TaskCreationOptions.RunContinuationsAsynchronously);
                    // On screen, a model and an effort that are none of the saved ones, the module's defaults and the runner's
                    // floor, computed (review finding F9: the screen held sonnet at medium, the defaults, so a press that read
                    // the defaults passed), and a family that answers which is none of them either: the press follows the
                    // screen (2.3.0), and Claude Code answering on another model is said. Three efforts cannot avoid four
                    // values, so the saved effort moves to the runner's floor first.
                    s.Set(SummaryRoute.ClaudeEffortKey, CodingAgentCli.DefaultEffort);
                    string screenModel = ClaudeModelOtherThan(SummaryRoute.DefaultClaudeModel, savedModel);
                    string screenEffort = EffortOtherThan(SummaryRoute.DefaultClaudeEffort, CodingAgentCli.DefaultEffort);
                    Dictionary<string, string> onCliChoice = CopyOf(onCli);
                    onCliChoice[SummaryRoute.ClaudeModelKey] = SummaryRoute.ClaudeModelLabel(screenModel);
                    onCliChoice[SummaryRoute.ClaudeEffortKey] = SummaryRoute.EffortLabel(screenEffort);
                    // N-cli-model-effort-07: each notification records the Status line, as the host's refresh would read it.
                    var manualNotes = new List<string>();
                    Action noteManual = delegate { string line = module.StatusLine(); lock (manualNotes) manualNotes.Add(line); };
                    pane.InfoChanged += noteManual;
                    string started = Press(PaneActionFor(pane, "Try it on a file", "Summarize a transcript…"), onCliChoice, ui, TimeSpan.FromSeconds(10));
                    bool manualAsked = pumpUntil(delegate { return fake.Calls.Exists(delegate(FakeCliCall c) { return c.IsModelCall; }); });
                    ui.Drain();
                    string busyManual = BusyNow(host);
                    FakeCliCall manualCall = fake.Calls.Find(delegate(FakeCliCall c) { return c.IsModelCall; });
                    holding = false;
                    string otherAnswered = FakeCliProcess.AnsweredModelFor(ClaudeModelOtherThan(screenModel));
                    hold.SetResult(FakeCliProcess.Result(0, FakeCliProcess.ClaudeStream("MANUAL CLI SUMMARY", false, otherAnswered, screenModel), ""));
                    string manualSummary = System.IO.Path.Combine(scratch, "Planning.summary.md");
                    string manualText = null;
                    bool manualWritten = pumpUntil(delegate { manualText = ReadWhenWritten(manualSummary); return manualText != null; });
                    bool manualNotified = pumpUntil(delegate
                    {
                        lock (manualNotes) return manualNotes.Exists(n => n.StartsWith("Summarized: Planning", StringComparison.Ordinal));
                    });
                    pane.InfoChanged -= noteManual;
                    check("remembrance live info: Summarize a transcript tells the open pane once the summary is written, the Status line naming it",
                        manualNotified);
                    check("remembrance cli: Summarize a transcript goes through the CLI on screen, raises no busy flag, and writes beside the file: " + started,
                        started != null && started.Contains("through Claude Code CLI") && manualAsked && busyManual == "" && manualWritten &&
                        manualText.Contains("MANUAL CLI SUMMARY") && localSummaries == localBefore);
                    check("remembrance cli model: Summarize a transcript runs on the model and effort on screen, not the saved ones nor the defaults: " +
                          screenModel + " at " + screenEffort,
                        manualCall != null && manualCall.After("--model") == screenModel && manualCall.After("--effort") == screenEffort &&
                        s.Get(SummaryRoute.ClaudeModelKey, null) == savedModel);
                    check("remembrance cli-followups: Summarize a transcript follows the settings opt-in on screen, off, not the saved one, on",
                        manualCall != null && !manualCall.NamesSettingSources && onCliChoice[SummaryRoute.ClaudeSettingsOutKey] == "false" &&
                        s.Get(SummaryRoute.ClaudeSettingsOutKey, null) == "true");
                    string afterManual = module.StatusLine();
                    // The Status line beside the SAVED choice, which this call did not ask for, says what it asked for (F13).
                    // Pinned whole since round 3: this shape ended in a doubled "))" on the second on-screen walk (screenshot 71).
                    check("remembrance cli model: a summary Claude Code answered on another family than asked for says so, in its header and the Status line: " +
                          SummaryPartOf(afterManual),
                        manualText != null &&
                        manualText.Contains("Model: Claude Code CLI, " + otherAnswered + " (asked for " + screenModel + ") at " + screenEffort + " effort (") &&
                        SummaryPartOf(afterManual) == "on Claude Code CLI, " + savedModel + " at " + CodingAgentCli.DefaultEffort + " effort, last answered on " +
                                                     otherAnswered + " (that call asked for " + screenModel + " at " + screenEffort + " effort)");

                    // ---- a refusal of the module's own default (review finding F14) ----
                    // An install that never chose summarizes on the default, so the Status line says that the model refused
                    // is the default and what else the card offers. Claude Code's own words for a model it will not serve, as
                    // 2.1.293 wrote them (measured 2026-10-09).
                    Func<FakeCliCall, CancellationToken, Task<CliProcessResult>> answering = fake.Respond;
                    fake.Respond = delegate(FakeCliCall call, CancellationToken token)
                    {
                        if (!call.IsModelCall || call.IsCodex) return answering(call, token);
                        string refusedAlias = call.After("--model") ?? "";
                        return Task.FromResult(FakeCliProcess.Result(1, FakeCliProcess.ClaudeStream(
                            "There's an issue with the selected model (" + refusedAlias + "). It may not exist or you may not have access to it.",
                            true, "<synthetic>", refusedAlias), ""));
                    };
                    Dictionary<string, string> onDefault = CopyOf(onCli);
                    onDefault[SummaryRoute.ClaudeModelKey] = SummaryRoute.ClaudeModelLabel(SummaryRoute.DefaultClaudeModel);
                    onDefault[SummaryRoute.ClaudeEffortKey] = SummaryRoute.EffortLabel(SummaryRoute.DefaultClaudeEffort);
                    Press(PaneActionFor(pane, "Try it on a file", "Summarize a transcript…"), onDefault, ui, TimeSpan.FromSeconds(10));
                    string refusedLine = null;
                    pumpUntil(delegate { refusedLine = module.StatusLine(); return refusedLine.Contains("Summary failed ("); });
                    fake.Respond = answering;
                    string refusedPart = refusedLine == null ? "(no Status line)" : refusedLine.Substring(0, Math.Min(refusedLine.Length,
                        Math.Max(0, refusedLine.IndexOf("  |  ", StringComparison.Ordinal))));
                    // With Claude Code's own default as the module's, there is no model of the module's to name.
                    check("remembrance cli model: a summary refused on the module's default model says it is the default and what else the card offers: " + refusedPart,
                        refusedPart.StartsWith("Summary failed (Claude Code refused ", StringComparison.Ordinal) &&
                        (SummaryRoute.DefaultClaudeModel.Length == 0
                            ? !refusedPart.Contains("this module's default")
                            : refusedPart.EndsWith(" The model " + SummaryRoute.DefaultClaudeModel + " is this module's default, and an organisation or a plan " +
                                                   "can withhold a model: choose another one, or Claude Code's default, in the CLI card): Planning",
                                StringComparison.Ordinal)));
                    check("remembrance cli: no log line carries the account, the transcript or the summary",
                        !host.LoggedLines.Exists(delegate(string l)
                        {
                            return l.Contains("someone@example.invalid") || l.Contains("ship on Friday") || l.Contains("CLI SUMMARY");
                        }));

                    // ---- an existing settings file: no route key, Local Ollama, and Save stores what the radio says ----
                    var oldHost = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings old = oldHost.SettingsFor(Id);
                    old.Set("summaryOn", "true");
                    old.Set("summaryModel", "alpha:1b");
                    old.Set("summaryModelsCache", "alpha:1b");
                    var oldModule = new RemembranceModule();
                    oldModule.CliForDiagnostics = runner;
                    oldModule.Init(oldHost);
                    OptionsPane oldPane = oldHost.OptionsPanes[0];
                    IReadOnlyDictionary<string, string> oldShown = oldPane.Load();
                    check("remembrance cli: a 2.0.0 settings file shows Local Ollama and its model, and keeps the local path",
                        oldShown[SummaryRoute.SettingKey] == "Local model" && oldShown["status"].Contains("summary: on (alpha:1b)") &&
                        old.Get(SummaryRoute.SettingKey, null) == null);
                    Dictionary<string, string> apply = CopyOf(oldShown);
                    apply[SummaryRoute.SettingKey] = "Codex CLI";
                    oldPane.Save(apply);
                    check("remembrance cli: choosing Codex CLI is stored as its id", old.Get(SummaryRoute.SettingKey, null) == "codex");
                    apply[SummaryRoute.SettingKey] = "";
                    oldPane.Save(apply);
                    check("WITNESS remembrance cli: text that is no option leaves the stored choice", old.Get(SummaryRoute.SettingKey, null) == "codex");
                    try { oldModule.Shutdown(); } catch { }
                    try { module.Shutdown(); } catch { }
                }
            }
            catch (Exception ex) { check("remembrance cli: the CLI summary checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                Summarize = savedSummarize;
                TranscribeWav = savedTranscribe;
                IsReachable = savedReachable;
                ListModels = savedLister;
                PullModel = savedPull;
                SynchronizationContext.SetSynchronizationContext(previous);
                try { System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        // ---- lane feature/cli-model-effort (2.3.0): the model and effort each CLI summarizes on -----------------------------
        //
        // The runner's half (the flags, the checks, the model that answered) is in its own self-check, which this self-test
        // runs above; the summary's two paths on the choice (a recording's on the saved one, Summarize a transcript on the
        // screen's) and the header are in SelfCheckCliSummary. This is the rest of the module's half: the four settings as
        // they are read and their defaults, the four rows and what they store, the Codex list read from the runner's cache,
        // Validate on the choice on screen, and the CLI row and the Status line naming it. Every CLI call goes to the fake
        // through the runner's process seam: no process is started and no model is called.

        /// <summary>The index of the schema field <paramref name="id"/>, or -1.</summary>
        private static int IndexOfField(OptionsPane pane, string id)
        {
            if (pane == null || pane.Schema == null) return -1;
            for (int i = 0; i < pane.Schema.Count; i++)
                if (pane.Schema[i] != null && pane.Schema[i].Id == id) return i;
            return -1;
        }

        // A check that puts a model or an effort on screen to tell apart from the saved one or a default takes it from these
        // two, never as a literal (AI Brain's rule, AiEngineProbe.CliChoice.cs): with the defaults at sonnet and medium,
        // "Summarize a transcript runs on the choice on screen" put sonnet at medium on screen, so a press that read the
        // defaults passed it (review finding F9). An effort also avoids the runner's floor (CodingAgentCli.DefaultEffort),
        // which is what a call that dropped the effort would run at.

        /// <summary>The first of the runner's Claude Code aliases that is none of <paramref name="avoid"/>.</summary>
        private static string ClaudeModelOtherThan(params string[] avoid)
        {
            foreach (string alias in CodingAgentCli.ClaudeModelAliases)
                if (Array.IndexOf(avoid, alias) < 0) return alias;
            throw new InvalidOperationException("every Claude Code alias was excluded");
        }

        /// <summary>The first of the runner's efforts that is none of <paramref name="avoid"/>.</summary>
        private static string EffortOtherThan(params string[] avoid)
        {
            foreach (string effort in CodingAgentCli.Efforts)
                if (Array.IndexOf(avoid, effort) < 0) return effort;
            throw new InvalidOperationException("every effort was excluded");
        }

        /// <summary>A settings store holding <paramref name="pairs"/> (key, value, key, value...), and nothing else.</summary>
        private static IModuleSettings SettingsWith(params string[] pairs)
        {
            var settings = new ModuleKit.MemoryModuleSettings();
            for (int i = 0; i + 1 < pairs.Length; i += 2) settings.Set(pairs[i], pairs[i + 1]);
            return settings;
        }

        /// <summary>The Codex model dropdown's options for these listed labels, as a fresh install shows them: the module's
        /// default slug, when it is one, sits second as itself unless the list holds it.</summary>
        private static string ExpectedCodexOptions(params string[] listed)
        {
            var options = new List<string> { SummaryRoute.CodexAutomaticLabel };
            options.AddRange(listed);
            string slug = SummaryRoute.DefaultCodexModel;
            bool isListed = slug == "text-only-low" || slug == "vision-second" || slug == "vision-later";
            if (slug.Length > 0 && !(isListed && listed.Length > 0)) options.Insert(1, slug);
            return string.Join("|", options);
        }

        private static void SelfCheckCliChoice(Action<string, bool> check)
        {
            // ---- the settings, as the stop path, the presses and the card read them ----
            IModuleSettings none = SettingsWith();
            check("remembrance cli model: a settings file written before 2.3.0 has no model or effort and summarizes on the module's defaults",
                SummaryRoute.ModelFor(none, CodingAgentKind.Claude) == SummaryRoute.DefaultClaudeModel &&
                SummaryRoute.EffortFor(none, CodingAgentKind.Claude) == SummaryRoute.DefaultClaudeEffort &&
                SummaryRoute.ModelFor(none, CodingAgentKind.Codex) == SummaryRoute.DefaultCodexModel &&
                SummaryRoute.EffortFor(none, CodingAgentKind.Codex) == SummaryRoute.DefaultCodexEffort &&
                SummaryRoute.ModelFor(none, CodingAgentKind.None) == "" && SummaryRoute.EffortFor(none, CodingAgentKind.None) == "");
            IModuleSettings blank = SettingsWith(SummaryRoute.ClaudeModelKey, "", SummaryRoute.ClaudeEffortKey, "",
                SummaryRoute.CodexModelKey, "", SummaryRoute.CodexEffortKey, " ");
            check("remembrance cli model: a blank model is kept (Claude Code's default, Codex's automatic pick) and a blank effort is the default",
                SummaryRoute.ModelFor(blank, CodingAgentKind.Claude) == "" && SummaryRoute.ModelFor(blank, CodingAgentKind.Codex) == "" &&
                SummaryRoute.EffortFor(blank, CodingAgentKind.Claude) == SummaryRoute.DefaultClaudeEffort &&
                SummaryRoute.EffortFor(blank, CodingAgentKind.Codex) == SummaryRoute.DefaultCodexEffort);
            IModuleSettings spaced = SettingsWith(SummaryRoute.ClaudeModelKey, " Sonnet ", SummaryRoute.ClaudeEffortKey, "HIGH",
                SummaryRoute.CodexModelKey, "GPT-Selftest-1", SummaryRoute.CodexEffortKey, " Medium");
            check("remembrance cli model: a stored model and effort are read whatever their case and spacing",
                SummaryRoute.ModelFor(spaced, CodingAgentKind.Claude) == "sonnet" && SummaryRoute.EffortFor(spaced, CodingAgentKind.Claude) == "high" &&
                SummaryRoute.ModelFor(spaced, CodingAgentKind.Codex) == "gpt-selftest-1" && SummaryRoute.EffortFor(spaced, CodingAgentKind.Codex) == "medium");
            IModuleSettings unoffered = SettingsWith(SummaryRoute.ClaudeModelKey, "claude-opus-5-5", SummaryRoute.ClaudeEffortKey, "xhigh");
            check("remembrance cli model: a model or effort this version does not offer is kept, for the runner to refuse and the pane to show",
                SummaryRoute.ModelFor(unoffered, CodingAgentKind.Claude) == "claude-opus-5-5" &&
                SummaryRoute.EffortFor(unoffered, CodingAgentKind.Claude) == "xhigh");
            // Over 96 characters, cut and ended in "…" (review finding F4): refused by the runner as it stands, and a value
            // padded past the cut with spaces is never passed on as the word its padding began with.
            IModuleSettings longSlug = SettingsWith(SummaryRoute.CodexModelKey, new string('a', 200),
                SummaryRoute.ClaudeModelKey, "opus" + new string(' ', 100) + "junk");
            string cutModel = SummaryRoute.ModelFor(longSlug, CodingAgentKind.Codex), passedModel, passedEffort;
            check("remembrance cli model: a stored value over 96 characters is cut and ended in an ellipsis, which the runner refuses",
                cutModel == new string('a', 95) + "…" &&
                CodingAgentCli.CheckChoice(CodingAgentKind.Codex, cutModel, "low", out passedModel, out passedEffort) != null);
            string paddedModel = SummaryRoute.ModelFor(longSlug, CodingAgentKind.Claude);
            check("remembrance cli model: a model padded past 96 characters is refused as it stands, never passed on as the word its padding began with",
                paddedModel.StartsWith("opus ", StringComparison.Ordinal) && paddedModel.EndsWith("…", StringComparison.Ordinal) &&
                CodingAgentCli.CheckChoice(CodingAgentKind.Claude, paddedModel, "low", out passedModel, out passedEffort) != null);
            check("WITNESS remembrance cli model: a value of 96 characters is kept whole",
                SummaryRoute.ModelFor(SettingsWith(SummaryRoute.CodexModelKey, new string('b', 96)), CodingAgentKind.Codex) == new string('b', 96));
            // Control and bidirectional characters, as AI Brain's reader drops them (review finding F3): a hand edit cannot
            // reorder or break the dropdown, the Status line or a refusal, and what they show is what is checked.
            IModuleSettings hostile = SettingsWith(
                SummaryRoute.ClaudeModelKey, "son" + (char)0x09 + "net" + (char)0x0A,
                SummaryRoute.ClaudeEffortKey, "hi" + (char)0x202E + "gh",
                SummaryRoute.CodexModelKey, "vision" + (char)0x2028 + "later");
            check("remembrance cli model: a stored value is read with its control and bidi characters dropped and a line separator as a space",
                SummaryRoute.ModelFor(hostile, CodingAgentKind.Claude) == "sonnet" && SummaryRoute.EffortFor(hostile, CodingAgentKind.Claude) == "high" &&
                SummaryRoute.ModelFor(hostile, CodingAgentKind.Codex) == "vision later");
            var aliases = new List<string>(CodingAgentCli.ClaudeModelAliases);
            aliases.Add("");
            check("remembrance cli model: the rows offer exactly the runner's aliases and Claude Code's default, and its efforts",
                string.Join("|", SummaryRoute.ClaudeModelValuesForDiagnostics()) == string.Join("|", aliases) &&
                string.Join("|", SummaryRoute.EffortValuesForDiagnostics()) == string.Join("|", CodingAgentCli.Efforts));

            // ---- the module: a fresh install on Claude Code, over the fake ----
            Func<string, CancellationToken, Task<IReadOnlyList<string>>> savedLister = ListModels;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-climodel-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                // An empty list from the seam, never a server; the model list below is already "discovered" anyway.
                ListModels = delegate { return Task.FromResult((IReadOnlyList<string>)new List<string>()); };
                System.IO.Directory.CreateDirectory(scratch);
                using (var cliScratch = new FakeCliScratch())
                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    var fake = new FakeCliProcess { Respond = FakeCliProcess.Answering("OK") };
                    CodingAgentCli runner = cliScratch.NewRunner(fake, new List<string>());
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings s = host.SettingsFor(Id);
                    s.Set("storageLocation", System.IO.Path.Combine(scratch, "store"));
                    // Not on disk, so Whisper is not set up; a non-empty path keeps Load off this machine's own Whisper roots
                    // (RA-164), and a discovered list keeps it off Ollama.
                    s.Set("whisperExe", @"c:\seeded\whisper-cli.exe");
                    s.Set("summaryModelsCache", "alpha:1b");
                    s.Set("summaryOn", "true");
                    s.Set(SummaryRoute.SettingKey, CodingAgents.ClaudeId);
                    var module = new RemembranceModule();
                    module.CliForDiagnostics = runner;
                    module.Init(host);
                    try
                    {
                        OptionsPane pane = host.OptionsPanes[0];
                        PaneAction validate = PaneActionFor(pane, SummaryRoute.CardGroup, "Validate");
                        Func<FakeCliCall> lastModelCall = delegate { return fake.Calls.FindLast(delegate(FakeCliCall c) { return c.IsModelCall; }); };
                        Func<string[], bool> apply = delegate(string[] pairs)
                        {
                            Dictionary<string, string> values = CopyOf(pane.Load());
                            for (int i = 0; i + 1 < pairs.Length; i += 2) values[pairs[i]] = pairs[i + 1];
                            return pane.Save(values);
                        };

                        // ---- the rows ----
                        SettingField claudeModel = FieldFor(pane, SummaryRoute.ClaudeModelKey);
                        SettingField claudeEffort = FieldFor(pane, SummaryRoute.ClaudeEffortKey);
                        SettingField codexModel = FieldFor(pane, SummaryRoute.CodexModelKey);
                        SettingField codexEffort = FieldFor(pane, SummaryRoute.CodexEffortKey);
                        check("remembrance cli model: the CLI card has Claude Code model and effort dropdowns, live only while Claude Code is the CLI on screen",
                            claudeModel != null && claudeModel.Kind == SettingKind.Enum && claudeModel.Label == "Claude Code model" &&
                            claudeModel.Group == SummaryRoute.CardGroup && claudeModel.EnabledWhen == "summaryRunsOn=Claude Code CLI" &&
                            claudeEffort != null && claudeEffort.Kind == SettingKind.Enum && claudeEffort.Label == "Claude Code effort" &&
                            claudeEffort.Group == SummaryRoute.CardGroup && claudeEffort.EnabledWhen == claudeModel.EnabledWhen);
                        check("remembrance cli model: ...and Codex model and effort dropdowns, live only while Codex is",
                            codexModel != null && codexModel.Kind == SettingKind.Enum && codexModel.Label == "Codex model" &&
                            codexModel.Group == SummaryRoute.CardGroup && codexModel.EnabledWhen == "summaryRunsOn=Codex CLI" &&
                            codexEffort != null && codexEffort.Kind == SettingKind.Enum && codexEffort.Label == "Codex effort" &&
                            codexEffort.Group == SummaryRoute.CardGroup && codexEffort.EnabledWhen == codexModel.EnabledWhen);
                        check("remembrance cli model: the four rows sit after the sign-in token and before Status",
                            IndexOfField(pane, "cliToken") >= 0 &&
                            IndexOfField(pane, "cliToken") < IndexOfField(pane, SummaryRoute.ClaudeModelKey) &&
                            IndexOfField(pane, SummaryRoute.ClaudeModelKey) < IndexOfField(pane, SummaryRoute.ClaudeEffortKey) &&
                            IndexOfField(pane, SummaryRoute.ClaudeEffortKey) < IndexOfField(pane, SummaryRoute.CodexModelKey) &&
                            IndexOfField(pane, SummaryRoute.CodexModelKey) < IndexOfField(pane, SummaryRoute.CodexEffortKey) &&
                            IndexOfField(pane, SummaryRoute.CodexEffortKey) < IndexOfField(pane, "cliStatus"));

                        fake.Clear();
                        IReadOnlyDictionary<string, string> shown = pane.Load();
                        bool startedCodex = SpinWait.SpinUntil(delegate { return fake.Calls.Exists(delegate(FakeCliCall c) { return c.IsCodex; }); },
                            TimeSpan.FromSeconds(1.5));
                        check("remembrance cli model: the Claude Code model offers Haiku, Sonnet, Opus and Claude Code's default, and each effort Low, Medium and High: " +
                              string.Join(" / ", claudeModel == null ? new string[0] : claudeModel.Options),
                            claudeModel != null && string.Join("|", claudeModel.Options) == "Haiku|Sonnet|Opus|Claude Code's default" &&
                            string.Join("|", claudeEffort.Options) == "Low|Medium|High" && string.Join("|", codexEffort.Options) == "Low|Medium|High");
                        check("remembrance cli model: Load shows the saved choice by its label, the module's defaults on a new install, and writes nothing",
                            shown[SummaryRoute.ClaudeModelKey] == SummaryRoute.ClaudeModelLabel(SummaryRoute.DefaultClaudeModel) &&
                            shown[SummaryRoute.ClaudeEffortKey] == SummaryRoute.EffortLabel(SummaryRoute.DefaultClaudeEffort) &&
                            shown[SummaryRoute.CodexModelKey] == (SummaryRoute.DefaultCodexModel.Length == 0 ? SummaryRoute.CodexAutomaticLabel : SummaryRoute.DefaultCodexModel) &&
                            shown[SummaryRoute.CodexEffortKey] == SummaryRoute.EffortLabel(SummaryRoute.DefaultCodexEffort) &&
                            Array.IndexOf(claudeModel.Options, shown[SummaryRoute.ClaudeModelKey]) >= 0 &&
                            Array.IndexOf(codexModel.Options, shown[SummaryRoute.CodexModelKey]) >= 0 &&
                            s.Get(SummaryRoute.ClaudeModelKey, null) == null && s.Get(SummaryRoute.CodexEffortKey, null) == null);

                        // ---- review finding F14: Validate on the module's default, refused, says it is the default ----
                        // Claude Code's own words for a model it will not serve, as 2.1.293 wrote them (measured 2026-10-09).
                        Func<FakeCliCall, CancellationToken, Task<CliProcessResult>> answeringOk = fake.Respond;
                        fake.Respond = delegate(FakeCliCall c, CancellationToken token)
                        {
                            if (!c.IsModelCall || c.IsCodex) return answeringOk(c, token);
                            string refusedAlias = c.After("--model") ?? "";
                            return Task.FromResult(FakeCliProcess.Result(1, FakeCliProcess.ClaudeStream(
                                "There's an issue with the selected model (" + refusedAlias + "). It may not exist or you may not have access to it.",
                                true, "<synthetic>", refusedAlias), ""));
                        };
                        string onDefault = Press(validate, CopyOf(shown), ui, TimeSpan.FromSeconds(10)) ?? "(no answer)";
                        string notDefault = ClaudeModelOtherThan(SummaryRoute.DefaultClaudeModel);
                        Dictionary<string, string> onOther = CopyOf(shown);
                        onOther[SummaryRoute.ClaudeModelKey] = SummaryRoute.ClaudeModelLabel(notDefault);
                        string refusedOther = Press(validate, onOther, ui, TimeSpan.FromSeconds(10)) ?? "(no answer)";
                        fake.Respond = answeringOk;
                        // With Claude Code's own default as the module's, there is no model of the module's to name.
                        check("remembrance cli model: Validate on the module's default model, refused, ends by saying it is the default and what else the card offers: " + onDefault,
                            onDefault.StartsWith("✗ Claude Code refused ", StringComparison.Ordinal) &&
                            (SummaryRoute.DefaultClaudeModel.Length == 0
                                ? !onDefault.Contains("this module's default")
                                : onDefault.EndsWith(" The model " + SummaryRoute.DefaultClaudeModel + " is this module's default, and an organisation or a plan " +
                                                     "can withhold a model: choose another one, or Claude Code's default, in the CLI card.", StringComparison.Ordinal)));
                        check("WITNESS remembrance cli model: a refused model that is not the module's default says nothing of one: " + refusedOther,
                            refusedOther.StartsWith("✗ Claude Code refused the model " + notDefault + ":", StringComparison.Ordinal) &&
                            !refusedOther.Contains("this module's default"));
                        fake.Clear();

                        // ---- the Codex list: the runner's cache, never a fetch ----
                        check("remembrance cli model: before Codex's catalog is cached the Codex model dropdown offers Automatic alone, and a pane open starts no Codex: " +
                              string.Join(" / ", codexModel.Options),
                            string.Join("|", codexModel.Options) == ExpectedCodexOptions() && !startedCodex);
                        runner.RefreshDetailsAsync(CodingAgentKind.Codex, CancellationToken.None).GetAwaiter().GetResult();
                        pane.Load();
                        check("remembrance cli model: once the catalog is cached it offers Automatic and the listed models by name: " +
                              string.Join(" / ", codexModel.Options),
                            string.Join("|", codexModel.Options) == ExpectedCodexOptions("Text Only", "Vision Second", "Vision Later"));
                        bool chose = apply(new[] { SummaryRoute.CodexModelKey, "Vision Second" });
                        check("remembrance cli model: choosing a Codex model by name stores its slug",
                            chose && s.Get(SummaryRoute.CodexModelKey, null) == "vision-second" && pane.Load()[SummaryRoute.CodexModelKey] == "Vision Second");
                        apply(new[] { SummaryRoute.CodexModelKey, SummaryRoute.CodexAutomaticLabel });
                        check("WITNESS remembrance cli model: ...and Automatic stores none, the runner's automatic pick",
                            s.Get(SummaryRoute.CodexModelKey, null) == "" && pane.Load()[SummaryRoute.CodexModelKey] == SummaryRoute.CodexAutomaticLabel);

                        // ---- Apply ----
                        bool applied = apply(new[]
                        {
                            SummaryRoute.ClaudeModelKey, "Opus", SummaryRoute.ClaudeEffortKey, "High",
                            SummaryRoute.CodexEffortKey, "Medium",
                        });
                        check("remembrance cli model: Apply stores the alias and the effort for the labels chosen",
                            applied && s.Get(SummaryRoute.ClaudeModelKey, null) == "opus" && s.Get(SummaryRoute.ClaudeEffortKey, null) == "high" &&
                            s.Get(SummaryRoute.CodexEffortKey, null) == "medium" &&
                            pane.Load()[SummaryRoute.ClaudeModelKey] == "Opus");
                        // Round 2: a value handed back under a label the first 2.3.0 build showed still stores its alias.
                        apply(new[] { SummaryRoute.ClaudeModelKey, "Haiku (fastest, lightest on usage)" });
                        bool formerHaiku = s.Get(SummaryRoute.ClaudeModelKey, null) == "haiku" && pane.Load()[SummaryRoute.ClaudeModelKey] == "Haiku";
                        apply(new[] { SummaryRoute.ClaudeModelKey, "Opus (most capable, heaviest on usage)" });
                        check("remembrance cli model: a value handed back under the first build's longer label still stores its alias",
                            formerHaiku && s.Get(SummaryRoute.ClaudeModelKey, null) == "opus" && pane.Load()[SummaryRoute.ClaudeModelKey] == "Opus");
                        apply(new[]
                        {
                            SummaryRoute.ClaudeModelKey, "", SummaryRoute.ClaudeEffortKey, "", SummaryRoute.CodexModelKey, "",
                            SummaryRoute.CodexEffortKey, "not an option",
                        });
                        check("remembrance cli model: a row handed back as no option's text stores nothing, and never becomes Claude Code's default",
                            s.Get(SummaryRoute.ClaudeModelKey, null) == "opus" && s.Get(SummaryRoute.ClaudeEffortKey, null) == "high" &&
                            s.Get(SummaryRoute.CodexModelKey, null) == "" && s.Get(SummaryRoute.CodexEffortKey, null) == "medium");
                        apply(new[] { SummaryRoute.ClaudeModelKey, "Claude Code's default" });
                        check("WITNESS remembrance cli model: choosing Claude Code's default stores no model",
                            s.Get(SummaryRoute.ClaudeModelKey, null) == "" && pane.Load()[SummaryRoute.ClaudeModelKey] == "Claude Code's default");

                        // ---- a saved value this version does not offer: shown as itself, kept by an Apply, refused by the runner ----
                        s.Set(SummaryRoute.ClaudeModelKey, "claude-opus-5-5");
                        s.Set(SummaryRoute.ClaudeEffortKey, "xhigh");
                        s.Set(SummaryRoute.CodexModelKey, "not-listed-selftest-1");
                        shown = pane.Load();
                        check("remembrance cli model: a saved value the dropdown does not offer is one of its options and loads as itself",
                            shown[SummaryRoute.ClaudeModelKey] == "claude-opus-5-5" && Array.IndexOf(claudeModel.Options, "claude-opus-5-5") >= 0 &&
                            shown[SummaryRoute.ClaudeEffortKey] == "xhigh" && Array.IndexOf(claudeEffort.Options, "xhigh") >= 0);
                        check("remembrance cli model: ...a Codex slug the cached list does not hold too",
                            shown[SummaryRoute.CodexModelKey] == "not-listed-selftest-1" && Array.IndexOf(codexModel.Options, "not-listed-selftest-1") >= 0);
                        bool kept = pane.Save(CopyOf(shown));
                        check("remembrance cli model: ...so an Apply that hands it back keeps it",
                            kept && s.Get(SummaryRoute.ClaudeModelKey, null) == "claude-opus-5-5" && s.Get(SummaryRoute.ClaudeEffortKey, null) == "xhigh" &&
                            s.Get(SummaryRoute.CodexModelKey, null) == "not-listed-selftest-1");
                        fake.Clear();
                        string refused = Press(validate, CopyOf(shown), ui, TimeSpan.FromSeconds(10));
                        check("remembrance cli model: Validate on a value this version does not offer refuses it before anything starts, naming it: " + (refused ?? "(no answer)"),
                            refused != null && refused.StartsWith("✗ Claude Code was not started: \"xhigh\" is not an effort", StringComparison.Ordinal) &&
                            !fake.Calls.Exists(delegate(FakeCliCall c) { return c.IsModelCall; }));

                        // ---- the CLI row and the Status line ----
                        runner.RefreshDetailsAsync(CodingAgentKind.Claude, CancellationToken.None).GetAwaiter().GetResult();
                        apply(new[] { SummaryRoute.ClaudeModelKey, "Sonnet", SummaryRoute.ClaudeEffortKey, "High" });
                        shown = pane.Load();
                        check("remembrance cli model: the CLI row names the Claude Code model and effort chosen: " + shown["cliNameClaude"],
                            shown["cliNameClaude"] == "Claude Code 2.1.292, sonnet at high effort");
                        check("remembrance cli model: the Status line names the CLI and the model and effort it summarizes on: " + SummaryPartOf(shown["status"]),
                            SummaryPartOf(shown["status"]) == "on Claude Code CLI, sonnet at high effort");
                        // A real call on the saved choice (round 2: a Validate is never what last answered, so these checks,
                        // which pressed Validate until then, write a summary of a two-line transcript through the card's CLI).
                        Func<string> summarizeSaved = delegate
                        {
                            Task<string> written = module.WriteCliSummaryAsync(CodingAgentKind.Claude,
                                SummaryRoute.ModelFor(s, CodingAgentKind.Claude), SummaryRoute.EffortFor(s, CodingAgentKind.Claude), false, "Standup",
                                "Alice: we ship on Friday.\nBob: I will write the notes.", System.IO.Path.Combine(scratch, "standup.summary.txt"), null);
                            var waited = Stopwatch.StartNew();
                            while (!written.IsCompleted && waited.Elapsed < TimeSpan.FromSeconds(10)) { ui.Drain(); Thread.Sleep(5); }
                            return written.IsCompleted ? (written.Result ?? "written") : "(no answer)";
                        };
                        string summarized = summarizeSaved();
                        shown = pane.Load();
                        string answered = FakeCliProcess.AnsweredModelFor("sonnet");
                        check("remembrance cli model: once a call has answered, the CLI row names the model that answered: " + shown["cliNameClaude"],
                            summarized == "written" &&
                            shown["cliNameClaude"] == "Claude Code 2.1.292, sonnet at high effort; last answered on " + answered + " at high effort");
                        check("remembrance cli model: once a call has answered, the Status line names the model that answered too: " + SummaryPartOf(shown["status"]),
                            SummaryPartOf(shown["status"]) == "on Claude Code CLI, sonnet at high effort, last answered on " + answered);
                        // Round 2: a Validate of another choice on screen is said in the card's Status row and nowhere else.
                        Dictionary<string, string> otherOnScreen = CopyOf(shown);
                        otherOnScreen[SummaryRoute.ClaudeModelKey] = SummaryRoute.ClaudeModelLabel("haiku");
                        string testedOther = Press(validate, otherOnScreen, ui, TimeSpan.FromSeconds(10)) ?? "(no answer)";
                        shown = pane.Load();
                        check("remembrance cli model: a Validate of a choice on screen is never said as what last answered, in the CLI row or the Status line: " +
                              shown["cliNameClaude"],
                            testedOther.StartsWith("✓ Claude Code ", StringComparison.Ordinal) &&
                            shown["cliNameClaude"] == "Claude Code 2.1.292, sonnet at high effort; last answered on " + answered + " at high effort" &&
                            SummaryPartOf(shown["status"]) == "on Claude Code CLI, sonnet at high effort, last answered on " + answered &&
                            shown["cliStatus"].StartsWith("✓ Claude Code: answered at ", StringComparison.Ordinal) &&
                            shown["cliStatus"].EndsWith(" s, on " + FakeCliProcess.AnsweredModelFor("haiku") + " at high effort", StringComparison.Ordinal));
                        apply(new[] { SummaryRoute.ClaudeModelKey, "Claude Code's default", SummaryRoute.ClaudeEffortKey, "Medium" });
                        check("remembrance cli model: on Claude Code's default the CLI row says so, at the effort chosen: " + pane.Load()["cliNameClaude"],
                            pane.Load()["cliNameClaude"].StartsWith("Claude Code 2.1.292, Claude Code's default model at medium effort; last answered on ",
                                StringComparison.Ordinal));
                        // Review finding F13: the answer kept is the summary's, on sonnet at high, and the choice saved since is
                        // another, so both rows say what that call asked for; the two exact checks above, where the call asked
                        // for the saved choice, are the witness that the note is said only then.
                        shown = pane.Load();
                        string askedNote = " (that call asked for sonnet at high effort)";
                        check("remembrance cli model: after the choice changed, the CLI row says what the call that last answered asked for: " + shown["cliNameClaude"],
                            shown["cliNameClaude"] == "Claude Code 2.1.292, Claude Code's default model at medium effort; last answered on " + answered + askedNote);
                        check("remembrance cli model: ...and so does the Status line: " + SummaryPartOf(shown["status"]),
                            SummaryPartOf(shown["status"]) == "on Claude Code CLI, Claude Code's default model at medium effort, last answered on " + answered + askedNote);

                        // Review finding F10: the Status line's short form is the CLI row's, without the effort, so Claude
                        // Code's own fallback is said in both; the Status line had dropped it.
                        Func<FakeCliCall, CancellationToken, Task<CliProcessResult>> answering = fake.Respond;
                        fake.Respond = delegate(FakeCliCall c, CancellationToken token)
                        {
                            if (!c.IsModelCall || c.IsCodex) return answering(c, token);
                            return Task.FromResult(FakeCliProcess.Result(0,
                                "{\"type\":\"system\",\"subtype\":\"model_fallback\",\"original_model\":\"claude-opus-selftest-9\",\"fallback_model\":\"claude-sonnet-selftest-9\"}\n" +
                                FakeCliProcess.ClaudeStream("OK", false, "claude-sonnet-selftest-9", "fake-default"), ""));
                        };
                        summarizeSaved();
                        fake.Respond = answering;
                        shown = pane.Load();
                        string fellBack = "on claude-sonnet-selftest-9 (Claude Code fell back to it from claude-opus-selftest-9)";
                        check("remembrance cli model: Claude Code's fallback is said in the CLI row and the Status line alike: " + SummaryPartOf(shown["status"]),
                            shown["cliNameClaude"] == "Claude Code 2.1.292, Claude Code's default model at medium effort; last answered " + fellBack + " at medium effort" &&
                            SummaryPartOf(shown["status"]) == "on Claude Code CLI, Claude Code's default model at medium effort, last answered " + fellBack);

                        CodingAgentCli.CliDetails codex = runner.RefreshDetailsAsync(CodingAgentKind.Codex, CancellationToken.None).GetAwaiter().GetResult();
                        string named = "Codex " + codex.Version;
                        apply(new[] { SummaryRoute.SettingKey, "Codex CLI", SummaryRoute.CodexModelKey, "Vision Second", SummaryRoute.CodexEffortKey, "Low" });
                        shown = pane.Load();
                        check("remembrance cli model: the CLI row names a chosen Codex model and its effort: " + shown["cliNameCodex"],
                            s.Get(SummaryRoute.CodexModelKey, null) == "vision-second" && shown["cliNameCodex"] == named + ", vision-second at low effort");
                        check("remembrance cli model: the Status line names a chosen Codex model and its effort: " + SummaryPartOf(shown["status"]),
                            SummaryPartOf(shown["status"]) == "on Codex CLI, vision-second at low effort");
                        apply(new[] { SummaryRoute.CodexModelKey, SummaryRoute.CodexAutomaticLabel });
                        shown = pane.Load();
                        check("remembrance cli model: on Automatic the CLI row names Codex's pick and the effort: " + shown["cliNameCodex"],
                            shown["cliNameCodex"] == named + ", automatic pick (text-only-low) at low effort");
                        check("remembrance cli model: on Automatic the Status line says it summarizes on the automatic pick, in the CLI row's words: " +
                              SummaryPartOf(shown["status"]),
                            SummaryPartOf(shown["status"]) == "on Codex CLI, automatic pick (text-only-low) at low effort");

                        // ---- Validate tests the choice on screen ----
                        fake.Clear();
                        Dictionary<string, string> onScreen = CopyOf(pane.Load());
                        onScreen[SummaryRoute.SettingKey] = "Claude Code CLI";
                        onScreen[SummaryRoute.ClaudeModelKey] = SummaryRoute.ClaudeModelLabel("opus");
                        onScreen[SummaryRoute.ClaudeEffortKey] = SummaryRoute.EffortLabel("low");
                        string said = Press(validate, onScreen, ui, TimeSpan.FromSeconds(10));
                        FakeCliCall call = lastModelCall();
                        check("remembrance cli model: Validate tests the model and effort on screen, applied or not, and names the model that answered: " + (said ?? "(no answer)"),
                            said != null && said.EndsWith(" on " + FakeCliProcess.AnsweredModelFor("opus") + " at low effort.", StringComparison.Ordinal) &&
                            call != null && call.After("--model") == "opus" && call.After("--effort") == "low");
                        check("remembrance cli model: ...and saves neither",
                            s.Get(SummaryRoute.ClaudeModelKey, null) == "" && s.Get(SummaryRoute.ClaudeEffortKey, null) == "medium");
                        fake.Clear();
                        Press(validate, new Dictionary<string, string> { { SummaryRoute.SettingKey, "Claude Code CLI" } }, ui, TimeSpan.FromSeconds(10));
                        call = lastModelCall();
                        check("WITNESS remembrance cli model: with no model row on screen Validate tests the saved choice",
                            call != null && !call.Arguments.Contains("--model") && call.After("--effort") == "medium");
                        fake.Clear();
                        onScreen = CopyOf(pane.Load());
                        onScreen[SummaryRoute.CodexModelKey] = "Vision Later";
                        onScreen[SummaryRoute.CodexEffortKey] = "Medium";
                        string codexSaid = Press(validate, onScreen, ui, TimeSpan.FromSeconds(10));
                        call = lastModelCall();
                        check("remembrance cli model: Validate on Codex tests the model chosen on screen by its name: " + (codexSaid ?? "(no answer)"),
                            codexSaid != null && codexSaid.EndsWith(" on vision-later at medium effort.", StringComparison.Ordinal) &&
                            call != null && call.IsCodex && call.After("-m") == "vision-later" && call.Arguments.Contains("model_reasoning_effort=medium"));

                        // ---- a setting Codex refused (lane feature/codex-config-refusal, 2.3.6) ----
                        // Codex 0.160.1's refusal of an unknown --disable name, in its measured words around view_image, one of
                        // the names the call passes (CodexRefusalShapes), on a summary and on Validate: each says the one
                        // sentence, naming this module and its Summary runs on row in words typed here, so the summary's wiring
                        // and this module's CodingAgentModuleWords are both seen in this payload. The summary's failure is said
                        // inside "Transcript (summary failed: ...)", without the mark.
                        fake.Respond = delegate(FakeCliCall c, CancellationToken token)
                        {
                            return c.IsModelCall && c.IsCodex
                                ? Task.FromResult(FakeCliProcess.Result(1, "", CodexRefusalShapes.DroppedFeatureStderr))
                                : answering(c, token);
                        };
                        const string refusedSentence = "Codex 0.160.1 refused view_image, one of the settings Remembrance starts it with: " +
                            "check the Modules pane for an update to Remembrance, or choose another engine under Summary runs on meanwhile. " +
                            "(Codex said: Error: Unknown feature flag: view_image)";
                        Task<string> refusedWrite = module.WriteCliSummaryAsync(CodingAgentKind.Codex, "", "low", false, "Standup",
                            "Alice: we ship on Friday.", System.IO.Path.Combine(scratch, "refused.summary.txt"), null);
                        var refusedWait = Stopwatch.StartNew();
                        while (!refusedWrite.IsCompleted && refusedWait.Elapsed < TimeSpan.FromSeconds(10)) { ui.Drain(); Thread.Sleep(5); }
                        string refusedSummary = refusedWrite.IsCompleted ? (refusedWrite.Result ?? "written") : "(no answer)";
                        check("remembrance cli: a Codex summary refused on one of its settings says so in one sentence naming the setting, " +
                              "Remembrance and its Summary runs on row: " + refusedSummary,
                            refusedSummary == refusedSentence && !System.IO.File.Exists(System.IO.Path.Combine(scratch, "refused.summary.txt")));
                        string refusedValidate = Press(validate, CopyOf(pane.Load()), ui, TimeSpan.FromSeconds(10));
                        check("remembrance cli: ...and Validate says the same sentence with its mark: " + (refusedValidate ?? "(no answer)"),
                            refusedValidate == "✗ " + refusedSentence);
                        fake.Respond = answering;
                    }
                    finally { try { module.Shutdown(); } catch { } }
                }
            }
            catch (Exception ex) { check("remembrance cli model: the model and effort checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                ListModels = savedLister;
                SynchronizationContext.SetSynchronizationContext(previous);
                try { System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>Round 3 of lane feature/cli-model-effort (the review of round 2 and the second on-screen walk,
        /// 2026-10-10): the CLI card's rows after a Validate on a CLI chosen on screen that turns out not to be installed. A
        /// fresh install on Claude Code over the fake, as SelfCheckCliChoice builds it.</summary>
        private static void SelfCheckCliRoundThree(Action<string, bool> check)
        {
            Func<string, CancellationToken, Task<IReadOnlyList<string>>> savedLister = ListModels;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-cliround3-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                ListModels = delegate { return Task.FromResult((IReadOnlyList<string>)new List<string>()); };
                System.IO.Directory.CreateDirectory(scratch);
                using (var cliScratch = new FakeCliScratch())
                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    var fake = new FakeCliProcess { Respond = FakeCliProcess.Answering("OK") };
                    CodingAgentCli runner = cliScratch.NewRunner(fake, new List<string>());
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings s = host.SettingsFor(Id);
                    s.Set("storageLocation", System.IO.Path.Combine(scratch, "store"));
                    s.Set("whisperExe", @"c:\seeded\whisper-cli.exe");
                    s.Set("summaryModelsCache", "alpha:1b");
                    s.Set("summaryOn", "true");
                    s.Set(SummaryRoute.SettingKey, CodingAgents.ClaudeId);
                    var module = new RemembranceModule();
                    module.CliForDiagnostics = runner;
                    module.Init(host);
                    try
                    {
                        OptionsPane pane = host.OptionsPanes[0];
                        PaneAction validate = PaneActionFor(pane, SummaryRoute.CardGroup, "Validate");

                        // ---- an Apply forgets a Validate of the choice it replaced (the second on-screen walk) ----
                        // After GPT-6-Astra at medium was applied, the card's Status row still showed the green tick for
                        // gpt-6.1-sol at low. The same choice applied keeps its tick; another effort saved forgets it.
                        Dictionary<string, string> onScreen = CopyOf(pane.Load());
                        onScreen[SummaryRoute.SettingKey] = "Claude Code CLI";
                        onScreen[SummaryRoute.ClaudeModelKey] = SummaryRoute.ClaudeModelLabel("haiku");
                        onScreen[SummaryRoute.ClaudeEffortKey] = SummaryRoute.EffortLabel("low");
                        string tested = Press(validate, onScreen, ui, TimeSpan.FromSeconds(10)) ?? "(no answer)";
                        bool appliedSame = pane.Save(onScreen);
                        string keptTick = pane.Load()["cliStatus"];
                        check("WITNESS remembrance cli: a choice validated on screen and then applied as it was keeps its tick: " + keptTick,
                            tested.StartsWith("✓ Claude Code ", StringComparison.Ordinal) && appliedSame &&
                            keptTick.StartsWith("✓ Claude Code: answered at ", StringComparison.Ordinal) &&
                            keptTick.EndsWith(" s, on " + FakeCliProcess.AnsweredModelFor("haiku") + " at low effort", StringComparison.Ordinal));
                        Dictionary<string, string> otherEffort = CopyOf(pane.Load());
                        otherEffort[SummaryRoute.ClaudeEffortKey] = SummaryRoute.EffortLabel("high");
                        bool appliedOther = pane.Save(otherEffort);
                        string afterApply = pane.Load()["cliStatus"];
                        check("remembrance cli: an Apply that saves another effort for a CLI forgets that CLI's Validate, the row then asking for one: " + afterApply,
                            appliedOther && s.Get(SummaryRoute.ClaudeEffortKey, null) == "high" && afterApply == "Not validated yet. Press Validate.");

                        // ---- a Validate on a CLI chosen on screen that is not installed (the review of round 2) ----
                        // Codex is not on this "machine": no shim on PATH, no binary in its package.
                        System.IO.File.Delete(cliScratch.CodexExe);
                        System.IO.File.Delete(System.IO.Path.Combine(cliScratch.Npm, "codex.cmd"));
                        Dictionary<string, string> onCodex = CopyOf(pane.Load());
                        string codexBefore = onCodex["cliAccountCodex"];
                        onCodex[SummaryRoute.SettingKey] = "Codex CLI";
                        string missing = Press(validate, onCodex, ui, TimeSpan.FromSeconds(10)) ?? "(no answer)";
                        string codexAfter = pane.Load()["cliAccountCodex"];
                        check("remembrance cli: a Validate on a CLI chosen on screen that is not installed makes its signed-in row say so: " + codexAfter,
                            codexBefore == CliAccountNotReadYet(CodingAgentKind.Codex) && missing.StartsWith("✗ Codex is not installed", StringComparison.Ordinal) &&
                            codexAfter == CodingAgentCliText.NotInstalledRow(CodingAgentKind.Codex));

                        // ---- the automatic pick where nothing names it (G8): Codex saved and its pick never read ----
                        Dictionary<string, string> onCodexSaved = CopyOf(pane.Load());
                        onCodexSaved[SummaryRoute.SettingKey] = "Codex CLI";
                        onCodexSaved[SummaryRoute.CodexModelKey] = SummaryRoute.CodexAutomaticLabel;
                        bool appliedCodex = pane.Save(onCodexSaved);
                        string pickUnknown = SummaryPartOf(pane.Load()["status"]);
                        check("remembrance cli model: with Codex's pick not known the Status line says the automatic pick and no slug: " + pickUnknown,
                            // Unset or "", the automatic pick either way: Automatic was what Load showed for a Codex model
                            // never saved, so since N-cli-model-effort-11 the Apply leaves the key unset.
                            appliedCodex && string.IsNullOrEmpty(s.Get(SummaryRoute.CodexModelKey, null)) &&
                            pickUnknown == "on Codex CLI, automatic pick at " + SummaryRoute.EffortFor(s, CodingAgentKind.Codex) + " effort");

                        // ---- with no CLI saved, after one was in use (the second on-screen walk: "No CLI in use yet") ----
                        // Since N-cli-model-effort-15 each CLI row describes its own CLI, from what was last read of it, and
                        // the greyed card's reason line says the summary runs on neither: Claude Code as its Validate read
                        // it, Codex as the Validate above found it, not installed.
                        Dictionary<string, string> onLocal = CopyOf(pane.Load());
                        onLocal[SummaryRoute.SettingKey] = SummaryRoute.LocalDisplay;
                        bool appliedLocal = pane.Save(onLocal);
                        IReadOnlyDictionary<string, string> noCli = pane.Load();
                        check("remembrance cli: with no CLI saved each CLI row still describes its own CLI, from what was last read of it: " +
                              noCli["cliNameClaude"] + " | " + noCli["cliNameCodex"],
                            appliedLocal && noCli["cliNameClaude"].StartsWith("Claude Code ", StringComparison.Ordinal) &&
                            !noCli["cliNameClaude"].Contains("checking") &&
                            noCli["cliNameCodex"] == CodingAgentCliText.NotInstalledRow(CodingAgentKind.Codex));
                    }
                    finally { try { module.Shutdown(); } catch { } }
                }
            }
            catch (Exception ex) { check("remembrance cli round 3: the checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                ListModels = savedLister;
                SynchronizationContext.SetSynchronizationContext(previous);
                try { System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        // ---- 2.2.0: the summary on a cloud provider (CloudSummary.cs) -------------------------------------------------------

        /// <summary>A fake OpenAI-compatible provider behind the cloud summarizer's transport seam: it answers /models and
        /// /chat/completions, records each request (method, path, Authorization header, body), refuses any key but
        /// <see cref="AcceptKey"/> with a 401 carrying a provider message, and can hold a chat answer until released.</summary>
        private sealed class FakeCloudProvider : System.Net.Http.HttpMessageHandler
        {
            internal readonly List<string[]> Requests = new List<string[]>();
            internal string AcceptKey;
            internal int RefuseWith;
            internal string Reply = "CLOUD SUMMARY: ship on Friday; Bob writes the notes.";
            internal string[] Models = { "gpt-test-small", "a-model-first" };
            internal volatile TaskCompletionSource<bool> Hold;
            /// <summary>The chat answer's finish_reason, or null for none (2.8.0: "length" is a provider's output limit).</summary>
            internal string FinishReason;

            internal int ChatCount
            {
                get { lock (Requests) return Requests.FindAll(delegate(string[] r) { return r[1].EndsWith("/chat/completions", StringComparison.Ordinal); }).Count; }
            }

            internal string[] LastChat()
            {
                lock (Requests) return Requests.FindLast(delegate(string[] r) { return r[1].EndsWith("/chat/completions", StringComparison.Ordinal); });
            }

            protected override async Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync().ConfigureAwait(false);
                string auth = request.Headers.Authorization == null ? "" : request.Headers.Authorization.Scheme + " " + request.Headers.Authorization.Parameter;
                string path = request.RequestUri.AbsolutePath;
                lock (Requests) Requests.Add(new[] { request.Method.Method, path, auth, body });
                int refuse = RefuseWith;
                if (refuse == 0 && AcceptKey != null && auth != "Bearer " + AcceptKey) refuse = 401;
                if (refuse != 0)
                    return new System.Net.Http.HttpResponseMessage((System.Net.HttpStatusCode)refuse)
                    {
                        Content = new System.Net.Http.StringContent("{\"error\":{\"message\":\"Incorrect API key provided\"}}", System.Text.Encoding.UTF8, "application/json"),
                    };
                string json;
                if (path.EndsWith("/models", StringComparison.Ordinal))
                {
                    var data = new System.Text.Json.Nodes.JsonArray();
                    foreach (string m in Models) data.Add(new System.Text.Json.Nodes.JsonObject { ["id"] = m });
                    json = new System.Text.Json.Nodes.JsonObject { ["data"] = data }.ToJsonString();
                }
                else
                {
                    TaskCompletionSource<bool> hold = Hold;
                    if (hold != null) await hold.Task.ConfigureAwait(false);
                    var message = new System.Text.Json.Nodes.JsonObject { ["role"] = "assistant", ["content"] = Reply };
                    var choice = new System.Text.Json.Nodes.JsonObject { ["index"] = 0, ["message"] = message };
                    if (FinishReason != null) choice["finish_reason"] = FinishReason;
                    json = new System.Text.Json.Nodes.JsonObject { ["choices"] = new System.Text.Json.Nodes.JsonArray { choice } }.ToJsonString();
                }
                return new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                };
            }
        }

        // ---- lane bl/d round-1 rework (Codex be87a372, R1 and R2): the key and its proof are one record ----
        private static void SelfCheckCloudKeyRecord(Action<string, bool> check)
        {
            const string KeyA = "sk-test-record-a-0123456789", KeyB = "sk-test-record-b-9876543210";
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            var storage = new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage(Id);
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dp-remembrance-keyrecord-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            var provider = new FakeCloudProvider();   // answers any key, records what each request carried
            RemembranceModule module = null;
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                System.IO.Directory.CreateDirectory(scratch);
                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                host.UseStorage(Id, storage);
                DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings s = host.SettingsFor(Id);
                s.Set("storageLocation", System.IO.Path.Combine(scratch, "store"));
                s.Set(SummaryRoute.SettingKey, "cloud");
                s.Set("cloudProvider", "custom");
                s.Set("cloudEndpoint", "https://a.example.invalid/v1");
                s.Set("cloudModel", "gpt-test-small");
                Func<RemembranceModule> start = delegate
                {
                    if (module != null) { try { module.Shutdown(); } catch { } }
                    var started = new RemembranceModule();
                    started.CloudHandlerForDiagnostics = provider;
                    started.Init(host);
                    return started;
                };
                Func<string> summaryCarried = delegate
                {
                    int before = provider.ChatCount;
                    module.WriteCloudSummaryAsync(CloudCallFrom(s), "Standup", "A transcript.",
                        System.IO.Path.Combine(scratch, "Standup.summary.txt"), null).GetAwaiter().GetResult();
                    string[] last = provider.LastChat();
                    return provider.ChatCount > before && last != null ? (last[2] == "" ? "no key" : last[2].Replace("Bearer ", "")) : "no call";
                };
                Func<Dictionary<string, string>> shown = delegate { return CopyOf(host.OptionsPanes[host.OptionsPanes.Count - 1].Load()); };
                Func<Dictionary<string, string>, string> validate = delegate(Dictionary<string, string> values)
                {
                    return Press(PaneActionFor(host.OptionsPanes[host.OptionsPanes.Count - 1], SummaryRoute.CloudCardGroup, "Validate"), values, ui,
                        TimeSpan.FromSeconds(10)) ?? "(no answer)";
                };

                // R1: a key saved by a version before the proof; the user Applies another provider without typing a key, and
                // the app restarts. The summary must not carry the old key to the new route, and the card says to check it.
                module = start();
                bool legacySaved = module._cloudKeys.TrySetLegacyForSelfTest(KeyA);
                Dictionary<string, string> toB = shown();
                toB["cloudEndpoint"] = "https://b.example.invalid/v1";
                bool applied = host.OptionsPanes[host.OptionsPanes.Count - 1].Save(toB);
                module = start();
                string afterUpgrade = summaryCarried();
                string status = shown()["cloudStatus"];
                check("remembrance cloud key record: a key saved before the proof goes to no summary after the route changes and the app " +
                      "restarts, and the card says to check it (no key, unchecked expected; got " + afterUpgrade + ", " +
                      (status == KeyUncheckedStatus ? "unchecked" : status) + ")",
                    legacySaved && applied && afterUpgrade == "no key" && status == KeyUncheckedStatus);

                // R2: two keys and two hosts. A proved on a, a new key B Applied: B is unproved, so neither key goes to a; a
                // Validate on a with B saved sends B, which proves it there, and only then does a summary carry B.
                s.Set("cloudEndpoint", "https://a.example.invalid/v1");
                string proveA;
                bool provedA = module._cloudKeys.TrySet(KeyA, "https://a.example.invalid", out proveA);
                string withA = summaryCarried();
                Dictionary<string, string> typedB = shown();
                typedB["cloudApiKey"] = KeyB;
                bool appliedB = host.OptionsPanes[host.OptionsPanes.Count - 1].Save(typedB);
                string afterApplyB = summaryCarried();
                string pressed = validate(shown());
                string afterValidate = summaryCarried();
                string twoKeys = "A " + withA + ", after Apply B " + afterApplyB + ", after Validate " + afterValidate + " proved on " + ProvedHostOf(module);
                check("remembrance cloud key record: a new key Applied over a proved one is unproved until a press proves it, and neither key " +
                      "reaches the old host meanwhile (A " + KeyA + ", after Apply B no key, after Validate " + KeyB + " proved on https://a.example.invalid " +
                      "expected; got " + twoKeys + "; " + pressed + ")",
                    provedA && appliedB && twoKeys == "A " + KeyA + ", after Apply B no key, after Validate " + KeyB + " proved on https://a.example.invalid" &&
                    pressed.Contains("The saved API key answered, so summaries now send it to https://a.example.invalid."));

                // ---- lane bl/d round-2 rework (Codex bdd89f78, point 2) ---- the key is bound to an ORIGIN: B, proved on
                // https://a.example.invalid, goes to the same origin written with an explicit default port and another case, and
                // not to another port of the same host.
                s.Set("cloudEndpoint", "https://A.Example.Invalid:443/v1");
                string sameOrigin = summaryCarried();
                s.Set("cloudEndpoint", "https://a.example.invalid:8443/v1");
                string otherPort = summaryCarried();
                s.Set("cloudEndpoint", "https://a.example.invalid/v1");
                check("remembrance cloud key: the saved key is bound to an origin, scheme, host and effective port, so another port of the " +
                      "same host gets no key (B, then no key expected; got " + (sameOrigin == KeyB ? "B" : sameOrigin) + ", " + otherPort + ")",
                    sameOrigin == KeyB && otherPort == "no key");
                // ...and a queued summary compares the endpoint it was stopped with by origin AND base path, the path's case kept:
                // for the one-call cloud route, and for the local address an oversized transcript falls back to.
                string cloudAt = SummaryVendorForSelfTest("https://a.example.invalid/v1", OllamaSummarizer.DefaultEndpoint, true);
                string[] cloudSame = { SummaryVendorForSelfTest("HTTPS://A.EXAMPLE.invalid:443/v1/", OllamaSummarizer.DefaultEndpoint, true) };
                string[] cloudOther = { SummaryVendorForSelfTest("https://a.example.invalid:8443/v1", OllamaSummarizer.DefaultEndpoint, true),
                                        SummaryVendorForSelfTest("https://a.example.invalid/V1", OllamaSummarizer.DefaultEndpoint, true) };
                string localAt = SummaryVendorForSelfTest(null, "http://127.0.0.1:11434/api", false);
                string[] localSame = { SummaryVendorForSelfTest(null, "HTTP://127.0.0.1:11434/api/", false) };
                string[] localOther = { SummaryVendorForSelfTest(null, "http://127.0.0.1:11435/api", false),
                                        SummaryVendorForSelfTest(null, "http://127.0.0.1:11434/API", false) };
                check("remembrance summary route: a queued summary's endpoint is compared by scheme, host, effective port and base path with " +
                      "its case, for the cloud route and the oversized fallback (" + cloudAt + " | " + string.Join(" | ", cloudOther) + " | " +
                      localAt + " | " + string.Join(" | ", localOther) + ")",
                    cloudSame[0] == cloudAt && localSame[0] == localAt &&
                    Array.TrueForAll(cloudOther, v => v != cloudAt) && Array.TrueForAll(localOther, v => v != localAt));

                // ---- round 3 (Codex ff5c1ae9, point 2) ---- an IPv6 origin with a non-default port: host and port are kept
                // apart, so it reads back whole and never meets another host whose text runs on into the port's digits.
                string v6 = CloudProviders.OriginOf("https://[2001:db8::1]:8443/v1");
                Uri v6Back;
                bool v6RoundTrip = Uri.TryCreate(v6, UriKind.Absolute, out v6Back) && v6Back.Port == 8443 &&
                                   v6Back.HostNameType == UriHostNameType.IPv6 &&
                                   string.Equals(v6Back.IdnHost, "2001:db8::1", StringComparison.OrdinalIgnoreCase);
                check("remembrance cloud key: an IPv6 origin with a non-default port reads back as the same scheme, host and port, and the " +
                      "key goes by those fields (" + v6 + ")",
                    v6RoundTrip && KeyGoesTo(v6, CloudProviders.OriginOf("https://[2001:DB8:0::1]:8443/other")) &&
                    !KeyGoesTo(v6, CloudProviders.OriginOf("https://[2001:db8::1:8443]/v1")) &&
                    !KeyGoesTo(v6, CloudProviders.OriginOf("https://[2001:db8::1]/v1")));
                string v6Endpoint = CloudProviders.EndpointIdentity("https://[2001:db8::1]:8443/v1");
                check("remembrance summary route: an IPv6 endpoint's identity keeps its host and port apart",
                    v6Endpoint == CloudProviders.EndpointIdentity("HTTPS://[2001:DB8:0:0::1]:8443/v1/") &&
                    v6Endpoint != CloudProviders.EndpointIdentity("https://[2001:db8::1:8443]/v1") &&
                    v6Endpoint != CloudProviders.EndpointIdentity("https://[2001:db8::1]:8444/v1"));

                // R2: a typed key that answers but whose record cannot be written is reported, never "saved", and after a restart
                // nothing claims it. The record's path is made a folder, which no atomic replace can write over.
                string recordPath = module._cloudKeys.PathForDiagnostics;
                string removedWords, removedLog;
                module._cloudKeys.Remove(out removedWords, out removedLog);
                System.IO.Directory.CreateDirectory(recordPath);
                Dictionary<string, string> typedA = shown();
                typedA["cloudApiKey"] = KeyA;
                string unsaved = validate(typedA);
                System.IO.Directory.Delete(recordPath, true);
                module = start();
                string afterRestart;
                CloudKeyStore.State restartState = module._cloudKeys.Read(out afterRestart);
                check("remembrance cloud key record: a key that answered but could not be recorded says so, and after a restart nothing is saved (" +
                      unsaved + "; after restart " + restartState + ")",
                    unsaved.Contains("The API key typed in this card answered but could not be saved:") && !unsaved.Contains("it is now saved") &&
                    restartState == CloudKeyStore.State.None);

                // R2: a proof for a key that is no longer the saved one is not recorded: B is saved unproved, and a press that ran
                // with A (replaced while it ran) reports A's answer; the record keeps B, unproved.
                string bError;
                long beforeB = module._cloudKeys.Generation;
                module._cloudKeys.TrySet(KeyB, out bError);
                string proveError;
                bool provedStale = module._cloudKeys.TryProve(KeyA, "https://a.example.invalid", beforeB, out proveError);
                string kept;
                module._cloudKeys.Read(out kept);
                check("remembrance cloud key record: a proof for a key replaced while the press ran is not recorded, and the new key stays " +
                      "unproved (" + provedStale + ", " + proveError + ", " + (kept == KeyB ? "B kept" : "B lost") + ", proved on '" + ProvedHostOf(module) + "')",
                    !provedStale && kept == KeyB && ProvedHostOf(module) == "");

                // ---- lane bl/d round-2 rework (Codex bdd89f78, point 1) ---- a press commits what it proved only while the key
                // store is as the press found it: a Remove (even of nothing) or another key saved while the provider is answering
                // wins over the late answer. The provider holds its chat answer until the interference is done.
                Func<Dictionary<string, string>, Action, string> heldValidate = delegate(Dictionary<string, string> values, Action during)
                {
                    int chatsBefore = provider.ChatCount;
                    provider.Hold = new TaskCompletionSource<bool>();
                    PaneAction action = PaneActionFor(host.OptionsPanes[host.OptionsPanes.Count - 1], SummaryRoute.CloudCardGroup, "Validate");
                    Task<string> pressed = action.InvokeWithPendingAsync(values);
                    Stopwatch waited = Stopwatch.StartNew();
                    while (provider.ChatCount == chatsBefore && !pressed.IsCompleted && waited.Elapsed < TimeSpan.FromSeconds(10))
                    {
                        ui.Drain();
                        Thread.Sleep(5);
                    }
                    if (during != null) during();
                    provider.Hold.TrySetResult(true);
                    while (!pressed.IsCompleted && waited.Elapsed < TimeSpan.FromSeconds(20))
                    {
                        ui.Drain();
                        Thread.Sleep(5);
                    }
                    ui.Drain();
                    provider.Hold = null;
                    return pressed.IsCompleted && !pressed.IsFaulted ? pressed.Result ?? "" : "(no answer)";
                };
                const string KeyC = "sk-test-record-c-5555555555";
                Func<string> recordNow = delegate
                {
                    CloudKeyStore.Credential c;
                    CloudKeyStore.State st = module._cloudKeys.Read(out c);
                    return st != CloudKeyStore.State.Saved || c == null ? st.ToString()
                        : (c.Key == KeyA ? "A" : c.Key == KeyB ? "B" : c.Key == KeyC ? "C" : "other") + (c.Proved ? " proved" : " unproved");
                };
                string ignoredWords, ignoredLog;
                // A typed key whose answer arrives after a Remove of NOTHING: the store was empty, and stays empty.
                module._cloudKeys.Remove(out ignoredWords, out ignoredLog);
                Dictionary<string, string> typedC = shown();
                typedC["cloudApiKey"] = KeyC;
                string lateAfterRemove = heldValidate(typedC, delegate { module.RemoveCloudKeyAsync(null).GetAwaiter().GetResult(); });
                string afterRemove = recordNow();
                check("remembrance cloud key press: a typed key that answers after a Remove (of nothing) is not saved (None expected; got " +
                      afterRemove + "; " + lateAfterRemove + ")",
                    afterRemove == "None" && lateAfterRemove.Contains("could not be saved: " + CloudKeyStore.ChangedDuringPress));
                // ...and after another key was saved meanwhile: that key stays, unproved.
                typedC = shown();
                typedC["cloudApiKey"] = KeyC;
                string lateAfterReplace = heldValidate(typedC, delegate { string e; module._cloudKeys.TrySet(KeyB, out e); });
                string afterReplace = recordNow();
                check("remembrance cloud key press: a typed key that answers after another key was saved does not overwrite it (B unproved " +
                      "expected; got " + afterReplace + "; " + lateAfterReplace + ")",
                    afterReplace == "B unproved" && lateAfterReplace.Contains("could not be saved: " + CloudKeyStore.ChangedDuringPress));
                // A saved key's proof, when the key was removed and saved again (the same text) while the press ran: not recorded.
                module._cloudKeys.Remove(out ignoredWords, out ignoredLog);
                string aError;
                module._cloudKeys.TrySet(KeyA, out aError);
                string lateReAdded = heldValidate(shown(), delegate
                {
                    module.RemoveCloudKeyAsync(null).GetAwaiter().GetResult();
                    string e;
                    module._cloudKeys.TrySet(KeyA, out e);
                });
                string afterReAdd = recordNow();
                check("remembrance cloud key press: a saved key removed and saved again while Validate ran is not proved by that press (A " +
                      "unproved expected; got " + afterReAdd + "; " + lateReAdded + ")",
                    afterReAdd == "A unproved" && lateReAdded.Contains("could not be recorded (" + CloudKeyStore.ChangedDuringPress + ")"));
                // WITNESS: an undisturbed Validate of a typed key saves it, proved.
                module._cloudKeys.Remove(out ignoredWords, out ignoredLog);
                typedC = shown();
                typedC["cloudApiKey"] = KeyC;
                string undisturbed = heldValidate(typedC, null);
                check("remembrance cloud key press: WITNESS an undisturbed Validate saves the typed key, proved (C proved expected; got " +
                      recordNow() + "; " + undisturbed + ")",
                    recordNow() == "C proved" && undisturbed.Contains("it is now saved: no Apply needed"));
                // Only Validate proves: Refresh with a saved key no press has proved sends no key and proves nothing.
                module._cloudKeys.Remove(out ignoredWords, out ignoredLog);
                module._cloudKeys.TrySet(KeyA, out aError);
                int requestsBefore;
                lock (provider.Requests) requestsBefore = provider.Requests.Count;
                string refreshed = Press(PaneActionFor(host.OptionsPanes[host.OptionsPanes.Count - 1], SummaryRoute.CloudCardGroup,
                    "Refresh cloud models"), shown(), ui, TimeSpan.FromSeconds(10)) ?? "(no answer)";
                string listedWith;
                lock (provider.Requests)
                {
                    string[] listing = provider.Requests.Count > requestsBefore ? provider.Requests[provider.Requests.Count - 1] : null;
                    listedWith = listing == null ? "no call" : listing[2] == "" ? "no key" : listing[2].Replace("Bearer ", "");
                }
                check("remembrance cloud key press: Refresh never sends a saved key no Validate has proved, and proves nothing (no key, A " +
                      "unproved expected; got " + listedWith + ", " + recordNow() + "; " + refreshed + ")",
                    listedWith == "no key" && recordNow() == "A unproved" && refreshed.Contains(KeyUncheckedNote.Trim()));
            }
            catch (Exception ex)
            {
                check("remembrance cloud key record: the checks ran without throwing (" + ex.GetType().Name + ": " + ex.Message + ")", false);
            }
            finally
            {
                if (module != null) { try { module.Shutdown(); } catch { } }
                SynchronizationContext.SetSynchronizationContext(previous);
                try { storage.Dispose(); } catch { }
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>The host the module's saved key record says it was proved on, "" for none.</summary>
        private static string ProvedHostOf(RemembranceModule module)
        {
            CloudKeyStore.Credential saved;
            return module._cloudKeys != null && module._cloudKeys.Read(out saved) == CloudKeyStore.State.Saved && saved != null
                ? saved.ProvedHost ?? "" : "";
        }

        private static void SelfCheckCloudSummary(Action<string, bool> check)
        {
            const string Key = "sk-test-cloud-0123456789abcdef";

            // ---- the route's own policy ----
            check("remembrance cloud: Summary runs on offers AI Brain's four engines in its words and order",
                string.Join("|", SummaryRoute.Displays()) == "Local model|Cloud provider|Claude Code CLI|Codex CLI");
            check("remembrance cloud: Cloud provider is stored as \"cloud\" and read back as itself; the local id keeps its stored form",
                SummaryRoute.FromDisplay("Cloud provider") == "cloud" && SummaryRoute.ToDisplay("cloud") == "Cloud provider" &&
                SummaryRoute.FromDisplay("Local model") == "local" && SummaryRoute.IsCloud("cloud") && !SummaryRoute.IsLocal("cloud") &&
                SummaryRoute.IsLocal("") && SummaryRoute.IsLocal("local") && !SummaryRoute.IsLocal("claude"));
            check("remembrance cloud: a blank base URL is the provider's own, and custom has none of its own",
                CloudProviders.EffectiveUrl("openai", " ") == "https://api.openai.com/v1" &&
                CloudProviders.EffectiveUrl("openrouter", "") == "https://openrouter.ai/api/v1" &&
                CloudProviders.EffectiveUrl("custom", "") == "" && CloudProviders.EffectiveUrl("openai", "https://proxy.example/v1") == "https://proxy.example/v1" &&
                string.Join("|", CloudProviders.Ids()) == "openai|openrouter|custom");
            string error;
            CloudSummarizer refusedHttp = CloudSummarizer.TryCreate("http://cloud.example.invalid/v1", Key, null, out error);
            check("remembrance cloud: plain http to another computer is refused before anything is sent: " + error,
                refusedHttp == null && (error ?? "").Contains("Plaintext HTTP is allowed only for localhost"));
            using (CloudSummarizer loopback = CloudSummarizer.TryCreate("http://127.0.0.1:1234/v1", "", null, out error))
                check("WITNESS remembrance cloud: plain http to this computer (a local OpenAI-compatible server) is allowed",
                    loopback != null && error == null);
            check("remembrance cloud: custom with no base URL asks for one",
                CloudSummarizer.TryCreate("", Key, null, out error) == null && (error ?? "").StartsWith("Enter the provider's base URL", StringComparison.Ordinal));
            string key;
            check("remembrance cloud: a key with a space inside, or a web address, is refused as a key",
                CloudKeyStore.Check("sk-abc def", out key) != null && (CloudKeyStore.Check("https://api.openai.com/v1", out key) ?? "").StartsWith("That is a web address", StringComparison.Ordinal) &&
                CloudKeyStore.Check(" " + Key + "\n", out key) == null && key == Key);

            var fake = new FakeCloudProvider { AcceptKey = Key };
            using (CloudSummarizer cloud = CloudSummarizer.TryCreate("https://cloud.example.invalid/v1/", Key, fake, out error))
            {
                CloudResult chat = cloud.ChatAsync("gpt-test-small", "SYS", "PROMPT", TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
                string[] sent = fake.LastChat();
                System.Text.Json.Nodes.JsonObject body = sent == null ? null : System.Text.Json.Nodes.JsonNode.Parse(sent[3]) as System.Text.Json.Nodes.JsonObject;
                System.Text.Json.Nodes.JsonArray messages = body == null ? null : body["messages"] as System.Text.Json.Nodes.JsonArray;
                check("remembrance cloud: one POST to /v1/chat/completions with the key as a Bearer, the model, the system prompt and the prompt, no stream",
                    chat.Ok && chat.Text == fake.Reply && sent != null && sent[0] == "POST" && sent[1] == "/v1/chat/completions" &&
                    sent[2] == "Bearer " + Key && (string)body["model"] == "gpt-test-small" && body["stream"].GetValue<bool>() == false &&
                    messages != null && messages.Count == 2 && (string)messages[0]["role"] == "system" && (string)messages[0]["content"] == "SYS" &&
                    (string)messages[1]["role"] == "user" && (string)messages[1]["content"] == "PROMPT");
                CloudResult listed = cloud.ListModelsAsync(CancellationToken.None).GetAwaiter().GetResult();
                check("remembrance cloud: the provider's model list is read from /models and sorted",
                    listed.Ok && string.Join("|", listed.Models) == "a-model-first|gpt-test-small");
                check("remembrance cloud: no model is no call", !cloud.ChatAsync(" ", "S", "P", TimeSpan.FromSeconds(5), CancellationToken.None)
                    .GetAwaiter().GetResult().Ok && fake.ChatCount == 1);
            }
            using (CloudSummarizer wrong = CloudSummarizer.TryCreate("https://cloud.example.invalid/v1", "sk-wrong-key", fake, out error))
            {
                CloudResult refused = wrong.ChatAsync("gpt-test-small", "S", "P", TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
                check("remembrance cloud: a refused key is said as that, with the provider's own words, and categorised for the log: " + refused.Failure,
                    !refused.Ok && refused.Category == "key-refused" &&
                    refused.Failure.StartsWith("cloud.example.invalid refused the API key (HTTP 401: Incorrect API key provided)", StringComparison.Ordinal));
            }
            fake.RefuseWith = 404;
            using (CloudSummarizer notFound = CloudSummarizer.TryCreate("https://cloud.example.invalid/v1", Key, fake, out error))
            {
                CloudResult missing = notFound.ChatAsync("no-such-model", "S", "P", TimeSpan.FromSeconds(10), CancellationToken.None).GetAwaiter().GetResult();
                check("remembrance cloud: a 404 says the model or the base URL is wrong: " + missing.Failure,
                    !missing.Ok && missing.Category == "not-found" &&
                    missing.Failure.StartsWith("cloud.example.invalid has no such model, or the base URL is wrong (HTTP 404", StringComparison.Ordinal));
            }
            fake.RefuseWith = 0;
            using (CloudSummarizer keyless = CloudSummarizer.TryCreate("http://127.0.0.1:1234/v1", "", fake, out error))
            {
                keyless.ListModelsAsync(CancellationToken.None).GetAwaiter().GetResult();
                string[] last;
                lock (fake.Requests) last = fake.Requests[fake.Requests.Count - 1];
                check("WITNESS remembrance cloud: with no key no Authorization header is sent (a local server needs none)", last[2] == "");
            }
            string words, category;
            CloudSummarizer.Classify(new TimeoutException(), "cloud.example.invalid", TimeSpan.FromMinutes(10), out words, out category);
            check("remembrance cloud: a call past its bound is said with the bound", category == "timed-out" && words == "cloud.example.invalid did not answer within 600 s");

            // ---- the module: the card, the key, both paths ----
            Func<string, string, string, string, string, Action<string>, CancellationToken, Task<OllamaSummarizer.SummaryResult>>
                savedSummarize = Summarize;
            TranscribeFile savedTranscribe = TranscribeWav;
            Func<string, CancellationToken, Task<IReadOnlyList<string>>> savedLister = ListModels;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dp-remembrance-cloud-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            int localSummaries = 0;
            string transcriptToGive = "Alice: we agreed to ship on Friday.\nBob: I will write the release notes.";
            Func<Func<bool>, bool> pumpUntil = delegate(Func<bool> condition)
            {
                return SpinWait.SpinUntil(delegate { ui.Drain(); return condition(); }, TimeSpan.FromSeconds(15));
            };
            var storage = new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage(Id);
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                System.IO.Directory.CreateDirectory(scratch);
                string exe = System.IO.Path.Combine(scratch, "whisper-cli.exe");
                string model = System.IO.Path.Combine(scratch, "ggml-base.en.bin");
                System.IO.File.WriteAllBytes(exe, new byte[16]);
                System.IO.File.WriteAllBytes(model, new byte[16]);
                TranscribeWav = delegate(string wav, string transcriptPath, string whisperExe, string modelPath,
                    string meetingName, IReadOnlyList<string> attendees, DateTimeOffset? recordedAt, out bool did)
                {
                    did = true;
                    return transcriptToGive;
                };
                Summarize = delegate(string endpoint, string summaryModel, string meetingName, string transcript,
                    string instructions, Action<string> report, CancellationToken token)
                {
                    Interlocked.Increment(ref localSummaries);
                    return Task.FromResult(new OllamaSummarizer.SummaryResult { Ok = true, Text = "LOCAL SUMMARY" });
                };
                ListModels = delegate { return Task.FromResult((IReadOnlyList<string>)new List<string> { "alpha:1b" }); };

                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    var provider = new FakeCloudProvider { AcceptKey = Key };
                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    host.UseStorage(Id, storage);
                    DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings s = host.SettingsFor(Id);
                    s.Set("storageLocation", System.IO.Path.Combine(scratch, "store"));
                    s.Set("summaryOn", "true");
                    s.Set("whisperExe", exe);
                    s.Set("whisperModel", model);
                    s.Set("summaryModelsCache", "alpha:1b");
                    s.Set(SummaryRoute.SettingKey, "cloud");
                    s.Set("cloudProvider", "custom");
                    s.Set("cloudEndpoint", "https://cloud.example.invalid/v1");
                    var module = new RemembranceModule();
                    module.CloudHandlerForDiagnostics = provider;
                    module.Init(host);
                    OptionsPane pane = host.OptionsPanes[0];

                    var groups = new List<string>();
                    foreach (SettingField f in pane.Schema) if (f != null && !groups.Contains(f.Group)) groups.Add(f.Group);
                    SettingField lead = GroupLead(pane, SummaryRoute.CloudCardGroup);
                    SettingField keyRow = FieldFor(pane, "cloudApiKey");
                    check("remembrance cloud: a Cloud provider card sits after Local Ollama, greyed whole unless Cloud provider is chosen, its key a Secret: " +
                          string.Join(", ", groups),
                        groups.IndexOf("Cloud provider") == groups.IndexOf("Local Ollama") + 1 && lead != null && lead.Id == "cloudProvider" &&
                        lead.CardEnabledWhen == "summaryRunsOn=Cloud provider" && keyRow != null && keyRow.Kind == SettingKind.Secret &&
                        ActionLabelsOf(pane, SummaryRoute.CloudCardGroup) == "Refresh cloud models|Validate|Remove key");
                    IReadOnlyDictionary<string, string> shown = pane.Load();
                    check("remembrance cloud: the pane shows Cloud provider, no key, the placeholder model, and the host the transcript would go to",
                        shown[SummaryRoute.SettingKey] == "Cloud provider" && shown["cloudApiKey"] == "" &&
                        shown["cloudModel"] == NoCloudModelsPlaceholder && shown["cloudSends"].Contains("goes to cloud.example.invalid once per recording") &&
                        shown["status"].Contains("summary: on (Cloud provider: no model picked)"));
                    Dictionary<string, string> onCloud = CopyOf(shown);
                    check("remembrance cloud: the Ollama-only buttons refuse on a cloud provider, and the CLI card's ask for a CLI",
                        module.CliRefusal(onCloud) == SummaryRoute.NotUsedOnCloud &&
                        Press(PaneActionFor(pane, SummaryRoute.CardGroup, "Validate"), onCloud, ui, TimeSpan.FromSeconds(10)) == SummaryRoute.PickACliFirst);

                    // A typed key: refused by the provider -> not saved; answered -> saved by the press itself.
                    Dictionary<string, string> wrongKey = CopyOf(onCloud);
                    wrongKey["cloudApiKey"] = "sk-wrong-key";
                    string refusedRefresh = Press(PaneActionFor(pane, SummaryRoute.CloudCardGroup, "Refresh cloud models"), wrongKey, ui, TimeSpan.FromSeconds(10));
                    string readKey;
                    check("remembrance cloud: Refresh with a typed key the provider refuses says so and saves nothing: " + refusedRefresh,
                        refusedRefresh != null && refusedRefresh.StartsWith("✗ cloud.example.invalid refused the API key", StringComparison.Ordinal) &&
                        module._cloudKeys.Read(out readKey) == CloudKeyStore.State.None);
                    Dictionary<string, string> typedKey = CopyOf(onCloud);
                    typedKey["cloudApiKey"] = Key;
                    string refreshed = Press(PaneActionFor(pane, SummaryRoute.CloudCardGroup, "Refresh cloud models"), typedKey, ui, TimeSpan.FromSeconds(10));
                    // Kept, but unproved: only Validate proves a key (Codex review of lane bl/d round 2, point 1).
                    check("remembrance cloud: Refresh lists the provider's models and keeps the typed key, unproved until Validate: " + refreshed,
                        refreshed != null && refreshed.StartsWith("✓ cloud.example.invalid lists 2 models.", StringComparison.Ordinal) &&
                        refreshed.Contains("it is now saved; press Validate once so summaries send it") &&
                        module._cloudKeys.Read(out readKey) == CloudKeyStore.State.Saved && readKey == Key &&
                        ProvedHostOf(module) == "" &&
                        s.Get("cloudModelsCache", "") == "a-model-first|gpt-test-small");
                    shown = pane.Load();
                    check("remembrance cloud: after Refresh the dropdown asks for a pick over the provider's list, and nothing is picked for the user",
                        string.Join("|", module._cloudModelField.Options) == PickCloudModelPlaceholder + "|a-model-first|gpt-test-small" &&
                        shown["cloudModel"] == PickCloudModelPlaceholder && shown["cloudApiKey"] == "set");
                    Dictionary<string, string> noModel = CopyOf(shown);
                    check("remembrance cloud: Validate with no model picked asks for one and calls nothing",
                        (Press(PaneActionFor(pane, SummaryRoute.CloudCardGroup, "Validate"), noModel, ui, TimeSpan.FromSeconds(10)) ?? "")
                            .StartsWith("✗ Pick a model first", StringComparison.Ordinal) && provider.ChatCount == 0);
                    Dictionary<string, string> picked = CopyOf(shown);
                    picked["cloudModel"] = "gpt-test-small";
                    // N-cli-model-effort-07: the cloud card's Status row, recorded at each notification.
                    var cloudNotes = new List<string>();
                    Action noteCloud = delegate { lock (cloudNotes) cloudNotes.Add(module._lastCloudValidation ?? ""); };
                    pane.InfoChanged += noteCloud;
                    string validated = Press(PaneActionFor(pane, SummaryRoute.CloudCardGroup, "Validate"), picked, ui, TimeSpan.FromSeconds(10));
                    pane.InfoChanged -= noteCloud;
                    List<string> cloudSeen;
                    lock (cloudNotes) cloudSeen = new List<string>(cloudNotes);
                    check("remembrance live info: a cloud Validate tells the open pane once its answer is kept for the card's Status row: " +
                          string.Join(" | ", cloudSeen),
                        cloudSeen.Exists(n => n.StartsWith("\u2713 answered at ", StringComparison.Ordinal)));
                    check("remembrance cloud: Validate makes one tiny call on the model on screen with the saved key, which proves it: " + validated,
                        validated != null && validated.StartsWith("✓ cloud.example.invalid answered in", StringComparison.Ordinal) &&
                        validated.EndsWith("on gpt-test-small. The saved API key answered, so summaries now send it to https://cloud.example.invalid.",
                            StringComparison.Ordinal) && provider.ChatCount == 1 &&
                        pane.Load()["cloudStatus"].StartsWith("✓ answered at ", StringComparison.Ordinal));
                    // ---- lane bl/d ----
                    // N-audit-1106-278 (owner decision (b)): the saved key goes only to the host it was proved on. The same
                    // Validate with another base URL on screen sends no key and says so; the bound host still gets it.
                    string[] boundCall = provider.LastChat();
                    Dictionary<string, string> elsewhere = CopyOf(picked);
                    elsewhere["cloudEndpoint"] = "https://other.example.invalid/v1";
                    string otherHost = Press(PaneActionFor(pane, SummaryRoute.CloudCardGroup, "Validate"), elsewhere, ui, TimeSpan.FromSeconds(10)) ?? "";
                    string[] otherCall = provider.LastChat();
                    string sentTo = "bound " + (boundCall == null ? "none" : boundCall[2] == "Bearer " + Key ? "the key" : "'" + boundCall[2] + "'") +
                                    ", other " + (otherCall == null || ReferenceEquals(otherCall, boundCall) ? "no call" : otherCall[2] == "" ? "no key" : "'" + otherCall[2] + "'");
                    check("remembrance cloud key: the saved key goes only to the host a press proved it on; another host on screen gets no key and " +
                          "the answer says so (bound the key, other no key expected; got " + sentTo + "; " + otherHost + ")",
                        sentTo == "bound the key, other no key" && otherHost.StartsWith("✗ other.example.invalid refused the API key", StringComparison.Ordinal) &&
                        otherHost.Contains("The saved API key was not sent: it was proved on https://cloud.example.invalid, not https://other.example.invalid.") &&
                        ProvedHostOf(module) == "https://cloud.example.invalid");
                    // Applied WITH the key typed in its row, the case that could leak it: a mutant that sends the key row to
                    // settings.json stored only Load's "set" while this Apply carried none (17/18, 2026-10-07).
                    Dictionary<string, string> applyWithKey = CopyOf(picked);
                    applyWithKey["cloudApiKey"] = Key;
                    bool applied = pane.Save(applyWithKey);
                    bool settingsHoldKey = false;
                    foreach (KeyValuePair<string, string> kv in s.Values) settingsHoldKey |= (kv.Value ?? "").Contains(Key);
                    string keyFile = module._cloudKeys.PathForDiagnostics;
                    check("remembrance cloud: Apply stores the provider, the base URL and the model, and the key is sealed in its own file, never in settings",
                        applied && s.Get("cloudModel", "") == "gpt-test-small" && s.Get("cloudProvider", "") == "custom" && !settingsHoldKey &&
                        keyFile != null && System.IO.File.Exists(keyFile) && !System.IO.File.ReadAllText(keyFile).Contains(Key));
                    // BACKLOG N-audit-runner-01: an Apply refused over the key says why on the Status line, as one refused over
                    // the sign-in token does, where it was in the log alone; never the key, and the saved key is kept.
                    Dictionary<string, string> applyBadKey = CopyOf(pane.Load());
                    applyBadKey["cloudApiKey"] = "sk-REMEMBRANCE-KEY-REFUSED has-a-space";
                    bool keyRefused = !pane.Save(applyBadKey);
                    string keyStatus = pane.Load()["status"];
                    check("remembrance cloud: an Apply refused over the API key says why on the Status line, never the key: " + keyStatus,
                        keyRefused && keyStatus.Contains("✗ Not applied: An API key is one unbroken line") &&
                        !keyStatus.Contains("REMEMBRANCE-KEY-REFUSED") &&
                        module._cloudKeys.Read(out readKey) == CloudKeyStore.State.Saved && readKey == Key);
                    bool keyReapplied = pane.Save(CopyOf(pane.Load()));
                    check("remembrance cloud: WITNESS the next Apply takes the API key's refusal off the Status line",
                        keyReapplied && !pane.Load()["status"].Contains("✗ Not applied"));

                    // ---- the stop path: one cloud call, the single-shot prompt, no busy flag for a remote provider ----
                    provider.Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    int chatsBefore = provider.ChatCount;
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(80);
                    module.StopRecordingForSelfTest();
                    bool asked = pumpUntil(delegate { return provider.ChatCount > chatsBefore; });
                    ui.Drain();
                    string busyDuringCall = BusyNow(host);
                    string[] summaryCall = provider.LastChat();
                    provider.Hold.SetResult(true);
                    provider.Hold = null;
                    string userText = "";
                    try
                    {
                        var parsed = System.Text.Json.Nodes.JsonNode.Parse(summaryCall[3]);
                        userText = (string)parsed["messages"][1]["content"];
                    }
                    catch (Exception) { userText = ""; }
                    check("remembrance cloud: a recording's summary goes to the cloud provider in one call, the transcript in the single-shot prompt, with the saved key",
                        asked && summaryCall != null && summaryCall[2] == "Bearer " + Key && userText.Contains(transcriptToGive) &&
                        userText.StartsWith("Summarize this meeting transcript.", StringComparison.Ordinal));
                    check("remembrance cloud: remembrance.busy is clear while a REMOTE provider summarizes", asked && busyDuringCall == "");
                    string written = null;
                    pumpUntil(delegate
                    {
                        foreach (string f in System.IO.Directory.GetFiles(System.IO.Path.Combine(scratch, "store"), "*.summary.md", System.IO.SearchOption.AllDirectories))
                            written = ReadWhenWritten(f);
                        return written != null;
                    });
                    check("remembrance cloud: the summary file carries the answer under a header naming the provider, the model and the host",
                        written != null && written.Contains("CLOUD SUMMARY: ship on Friday") &&
                        written.Contains("Model: Cloud provider (custom), gpt-test-small (the transcript was sent to cloud.example.invalid"));
                    check("remembrance cloud: ...and the local summarizer was never asked", localSummaries == 0);

                    // ---- over the one-call limit: the local map-reduce ----
                    s.Set("summaryModel", "alpha:1b");
                    transcriptToGive = new string('w', SummaryRoute.MaximumTranscriptBytes + 1);
                    chatsBefore = provider.ChatCount;
                    Thread.Sleep(1100);
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(80);
                    module.StopRecordingForSelfTest();
                    bool localRan = pumpUntil(delegate { return localSummaries > 0; });
                    check("remembrance cloud: a transcript over the one-call limit is summarized by the local map-reduce instead",
                        localRan && provider.ChatCount == chatsBefore);
                    pumpUntil(delegate { return BusyNow(host) == ""; });
                    // ---- lane bl/d round-1 rework (R3) ---- over the limit the Ollama address IS the destination: changing it
                    // alone while the recording transcribes holds the summary, the cloud choice unchanged; WITNESS the same
                    // address rewritten sends it.
                    TranscribeFile overLimitTranscribe = TranscribeWav;
                    Func<string, string> overLimitWith = delegate(string endpointDuring)
                    {
                        s.Set("ollamaEndpoint", "https://ollama.example.invalid");
                        TranscribeWav = delegate(string wav, string transcriptPath, string whisperExe, string modelPath,
                            string meeting, IReadOnlyList<string> attendees, DateTimeOffset? recordedAt, out bool didIt)
                        {
                            s.Set("ollamaEndpoint", endpointDuring);
                            return overLimitTranscribe(wav, transcriptPath, whisperExe, modelPath, meeting, attendees, recordedAt, out didIt);
                        };
                        int localBefore = localSummaries;
                        Thread.Sleep(1100);
                        module.StartRecordingForSelfTest();
                        Thread.Sleep(80);
                        module.StopRecordingForSelfTest();
                        pumpUntil(delegate { return module.StatusLine().StartsWith("Transcript", StringComparison.Ordinal); });
                        pumpUntil(delegate { return BusyNow(host) == ""; });
                        TranscribeWav = overLimitTranscribe;
                        string line = module.StatusLine().Split(new[] { "  |  " }, StringSplitOptions.None)[0];
                        int named = line.LastIndexOf(": ", StringComparison.Ordinal);
                        return (named >= 0 ? line.Substring(0, named) : line) + ": local " + (localSummaries - localBefore);
                    };
                    string fallbackMoved = overLimitWith("http://127.0.0.1:11434");
                    string fallbackSame = overLimitWith("https://ollama.example.invalid");
                    s.Set("ollamaEndpoint", OllamaSummarizer.DefaultEndpoint);
                    check("remembrance summary route: over the one-call limit, a changed Ollama address holds the summary though the cloud " +
                          "choice is the same, and the same address sends it (held, then sent expected; got " + fallbackMoved + " / " + fallbackSame + ")",
                        fallbackMoved == "Transcript (summary not sent: where the summary runs changed after the recording stopped): local 0" &&
                        fallbackSame == "Transcript + summary: local 1");
                    transcriptToGive = "Alice: we agreed to ship on Friday.\nBob: I will write the release notes.";

                    // ---- a provider on THIS computer keeps remembrance.busy up: it runs a local model ----
                    // It asks for no key: since N-audit-1106-278 the saved key, proved on cloud.example.invalid, is not sent here.
                    s.Set("cloudEndpoint", "http://127.0.0.1:9/v1");
                    provider.AcceptKey = null;
                    provider.Hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    chatsBefore = provider.ChatCount;
                    Thread.Sleep(1100);
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(80);
                    module.StopRecordingForSelfTest();
                    bool localAsked = pumpUntil(delegate { return provider.ChatCount > chatsBefore; });
                    string[] localServerChat = provider.LastChat();
                    ui.Drain();
                    string busyLocalServer = BusyNow(host);
                    provider.Hold.SetResult(true);
                    provider.Hold = null;
                    check("remembrance cloud: a provider on this computer (custom at 127.0.0.1) keeps remembrance.busy up, summarizing: " + busyLocalServer,
                        localAsked && BusyPhaseOf(busyLocalServer) == BusySummarizing);
                    // ---- lane bl/d ---- N-audit-1106-278: a recording's summary to a host the key was not proved on carries none.
                    check("remembrance cloud key: a recording's summary to a host the saved key was not proved on (a server on this computer) " +
                          "carries no key (" + (localServerChat == null ? "no call" : localServerChat[2] == "" ? "no key" : "'" + localServerChat[2] + "'") + ")",
                        localAsked && localServerChat != null && localServerChat[2] == "");
                    pumpUntil(delegate { return BusyNow(host) == ""; });
                    s.Set("cloudEndpoint", "https://cloud.example.invalid/v1");
                    provider.AcceptKey = Key;

                    // ---- Summarize a transcript… follows the route on screen ----
                    string manual = System.IO.Path.Combine(scratch, "Planning.transcript.txt");
                    System.IO.File.WriteAllText(manual, "Carol: the launch moves to May.");
                    host.PickedFiles = new List<string> { manual };
                    provider.Reply = "MANUAL CLOUD SUMMARY";
                    string started = Press(PaneActionFor(pane, TryItCard, "Summarize a transcript…"), CopyOf(pane.Load()), ui, TimeSpan.FromSeconds(10));
                    string manualText = null;
                    bool manualWritten = pumpUntil(delegate { manualText = ReadWhenWritten(System.IO.Path.Combine(scratch, "Planning.summary.md")); return manualText != null; });
                    check("remembrance cloud: Summarize a transcript goes to the cloud provider on screen and writes beside the file: " + started,
                        started != null && started.Contains("through Cloud provider (cloud.example.invalid)") && manualWritten &&
                        manualText.Contains("MANUAL CLOUD SUMMARY"));

                    // ---- Remove key, and what the log never carries ----
                    string removed = Press(PaneActionFor(pane, SummaryRoute.CloudCardGroup, "Remove key"), CopyOf(pane.Load()), ui, TimeSpan.FromSeconds(10));
                    check("remembrance cloud: Remove key deletes the sealed key, says so, and logs the delete",
                        removed != null && removed.StartsWith("✓ Removed.", StringComparison.Ordinal) && !System.IO.File.Exists(keyFile) &&
                        host.LoggedLines.Exists(delegate(string l) { return l.Contains("cloud: api key removed"); }) && pane.Load()["cloudApiKey"] == "");
                    check("remembrance cloud: no log line carries the key, the transcript, the summary or the provider's own words",
                        !host.LoggedLines.Exists(delegate(string l)
                        {
                            return l.Contains(Key) || l.Contains("ship on Friday") || l.Contains("CLOUD SUMMARY") || l.Contains("Incorrect API key");
                        }) && host.LoggedLines.Exists(delegate(string l) { return l.Contains("cloud: summary ok"); }));
                    try { module.Shutdown(); } catch { }
                }
            }
            catch (Exception ex) { check("remembrance cloud: the cloud summary checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                Summarize = savedSummarize;
                TranscribeWav = savedTranscribe;
                ListModels = savedLister;
                SynchronizationContext.SetSynchronizationContext(previous);
                try { storage.Dispose(); } catch { }
                try { System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        // ---- lane feature/layout-remembrance (2.1.0): the owner's approved mockup R2 on the host 1.4.0 primitives --------------
        //
        // The module declares and the host renders, so what is pinned here is every declaration the host reads, by its exact
        // string: which field heads each card and the card-level flags on it, the path kinds with their filters and blank
        // hints, the actions each card holds and their order, when each setup card starts closed, the host floor, and that a
        // settings file an existing user already has comes back through an untouched Apply exactly as it was. How the host
        // draws each primitive is its own self-test's (--wpf-options-selftest). Every CLI probe a Load starts goes to the
        // shared runner's fake and every model list to the ListModels seam, so nothing here starts a process or opens a socket.

        private static void SelfCheckLayout(Action<string, bool> check)
        {
            Func<string, CancellationToken, Task<IReadOnlyList<string>>> savedLister = ListModels;
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-layout-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                // An empty list from the seam, never a server: the cases below empty the model cache, and Load's one
                // discovery probe would otherwise ask a real Ollama.
                ListModels = delegate { return Task.FromResult((IReadOnlyList<string>)new List<string>()); };
                System.IO.Directory.CreateDirectory(scratch);
                string exe = System.IO.Path.Combine(scratch, "whisper-cli.exe");
                string model = System.IO.Path.Combine(scratch, "ggml-base.en.bin");
                System.IO.File.WriteAllBytes(exe, new byte[16]);
                System.IO.File.WriteAllBytes(model, new byte[16]);

                using (var cliScratch = new FakeCliScratch())
                {
                    var fake = new FakeCliProcess { Respond = FakeCliProcess.Answering("ok") };
                    CodingAgentCli runner = cliScratch.NewRunner(fake, new List<string>());

                    var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings s = host.SettingsFor(Id);
                    s.Set("storageLocation", System.IO.Path.Combine(scratch, "store"));
                    // Not on disk, so Whisper is not set up; a non-empty path also keeps Load off this machine's own Whisper
                    // roots (RA-164).
                    s.Set("whisperExe", @"c:\seeded\whisper-cli.exe");
                    s.Set("summaryModelsCache", "alpha:1b");
                    var module = new RemembranceModule();
                    module.CliForDiagnostics = runner;
                    module.Init(host);
                    OptionsPane pane = host.OptionsPanes[0];
                    pane.Load();

                    Version floor;
                    check("remembrance layout: the module asks for host 1.4.0 or newer, where CardEnabledWhen, Collapsible, StartCollapsed, " +
                          "the path kinds, FileExtensions and EmptyHint arrived; it declares " + module.Info.MinHostVersion,
                        Version.TryParse(module.Info.MinHostVersion, out floor) && floor >= new Version(1, 4, 0));

                    // ---- the three paths, and the Browse buttons they replace ----
                    SettingField storage = FieldFor(pane, "storageLocation");
                    SettingField whisperExe = FieldFor(pane, "whisperExe");
                    SettingField whisperModel = FieldFor(pane, "whisperModel");
                    check("remembrance layout: Where recordings are stored is a folder path in Storage whose blank box says Documents\\Remembrance (the default)",
                        storage != null && storage.Kind == SettingKind.FolderPath && storage.Group == "Storage" &&
                        storage.Label == "Where recordings are stored" && storage.EmptyHint == "Documents\\Remembrance (the default)");
                    check("remembrance layout: the whisper-cli path and the Whisper model file are file paths in Transcription, their Browse filtered on .exe and .bin",
                        whisperExe != null && whisperExe.Kind == SettingKind.FilePath && whisperExe.Group == "Transcription" &&
                        whisperExe.Label == "whisper-cli path (filled in for you if one is found)" &&
                        whisperExe.FileExtensions != null && string.Join("|", whisperExe.FileExtensions) == "exe" &&
                        whisperModel != null && whisperModel.Kind == SettingKind.FilePath && whisperModel.Group == "Transcription" &&
                        whisperModel.Label == "Whisper model file" &&
                        whisperModel.FileExtensions != null && string.Join("|", whisperModel.FileExtensions) == "bin" &&
                        whisperExe.EmptyHint == "Not set: \"Set up Whisper for me…\" fills it in" && whisperModel.EmptyHint == whisperExe.EmptyHint);
                    // What the three removed buttons did, choosing each path, is the path fields' own Browse now (the two checks
                    // above); what it chooses is saved by Apply, which the options round trip asserts for all three.
                    var browse = new List<string>();
                    foreach (PaneAction a in pane.Actions)
                        if (a != null && (a.Label ?? "").StartsWith("Browse", StringComparison.Ordinal)) browse.Add(a.Label);
                    // Storage holds ONE button since 2.6.0, the rename of older recordings, which chooses no path and so is
                    // not one of the three this check keeps out.
                    check("remembrance layout: no Browse button is left, Transcription holds no button, and Storage only the rename" +
                          (browse.Count > 0 ? ": " + string.Join(", ", browse) : ""),
                        browse.Count == 0 && ActionLabelsOf(pane, "Storage") == RenameOlderLabel && ActionLabelsOf(pane, "Transcription") == "");

                    // ---- the collapsible cards and what each holds ----
                    SettingField whisperLead = GroupLead(pane, WhisperSetupCard);
                    SettingField ollamaLead = GroupLead(pane, OllamaSetupCard);
                    SettingField tryLead = GroupLead(pane, TryItCard);
                    check("remembrance layout: Set up and check Whisper is collapsible, headed by the Whisper download choice, its buttons in order: " +
                          ActionLabelsOf(pane, WhisperSetupCard),
                        whisperLead != null && whisperLead.Id == "whisperModelChoice" && whisperLead.Collapsible &&
                        string.IsNullOrEmpty(whisperLead.CardEnabledWhen) &&
                        ActionLabelsOf(pane, WhisperSetupCard) == "Set up Whisper for me…|Refresh local models|Validate|Open the download pages…");
                    check("remembrance layout: Set up and check Ollama is collapsible, headed by the Ollama download choice, its buttons in order: " +
                          ActionLabelsOf(pane, OllamaSetupCard),
                        ollamaLead != null && ollamaLead.Id == "recommendedModel" && ollamaLead.Collapsible &&
                        ActionLabelsOf(pane, OllamaSetupCard) == "Get Ollama (opens the site)|Download that model|Refresh local models|Validate");
                    check("remembrance layout: Try it on a file is collapsible and always starts closed, a Header carrying its flags: " +
                          ActionLabelsOf(pane, TryItCard),
                        tryLead != null && tryLead.Id == "tryItOnAFile" && tryLead.Kind == SettingKind.Header && tryLead.Collapsible &&
                        tryLead.StartCollapsed && ActionLabelsOf(pane, TryItCard) == "Transcribe a WAV file…|Summarize a transcript…");
                    check("remembrance layout: Local Ollama holds no button, and the Coding-agent CLI card its three: " +
                          ActionLabelsOf(pane, SummaryRoute.CardGroup),
                        ActionLabelsOf(pane, "Local Ollama") == "" &&
                        ActionLabelsOf(pane, SummaryRoute.CardGroup) == "Validate|Update CLI|Remove token");
                    var folded = new List<string>();
                    foreach (string card in new[] { "Status", "Sources", "Hotkeys", MeetingsCard, "Storage", "Transcription", "Summary", "Local Ollama", SummaryRoute.CardGroup })
                    {
                        SettingField lead = GroupLead(pane, card);
                        if (lead == null || lead.Collapsible || lead.StartCollapsed) folded.Add(card);
                    }
                    check("WITNESS remembrance layout: the settings cards do not fold, only the three tool cards do" +
                          (folded.Count > 0 ? ": " + string.Join(", ", folded) : ""), folded.Count == 0);
                    // The host's reason line quotes the LABEL of the field a card condition names and the option on screen
                    // ("Not used while “Summary runs on” is Claude Code CLI."), and reads the condition from a card's first
                    // field only. So each condition must sit on its card's first field and name the radio and only its options.
                    SettingField radio = FieldFor(pane, SummaryRoute.SettingKey);
                    var badGate = new List<string>();
                    foreach (SettingField f in pane.Schema)
                    {
                        if (f == null || string.IsNullOrEmpty(f.CardEnabledWhen)) continue;
                        int eq = f.CardEnabledWhen.IndexOf('=');
                        bool namesRadio = eq > 0 && f.CardEnabledWhen.Substring(0, eq) == SummaryRoute.SettingKey;
                        bool knownOptions = eq > 0 && radio != null && radio.Options != null &&
                            f.CardEnabledWhen.Substring(eq + 1).Split('|').All(o => radio.Options.Contains(o));
                        if (!namesRadio || !knownOptions || !ReferenceEquals(GroupLead(pane, f.Group), f)) badGate.Add(f.Id);
                    }
                    check("remembrance layout: each card condition sits on its card's first field and names the Summary runs on radio and only its options" +
                          (badGate.Count > 0 ? ": " + string.Join(", ", badGate) : ""),
                        badGate.Count == 0 && radio != null && radio.Label == "Summary runs on");
                    // Lane feature/codex-config-refusal (2.3.6): the shared runner's sentences name the module and the row where
                    // its engine is picked from CodingAgentModuleWords, which this module defines at the end of this file; they
                    // must be the name the module goes by and this radio's own label.
                    check("remembrance layout: the shared runner's sentences name this module and its engine row as the pane does: " +
                          CodingAgentModuleWords.Module + ", " + CodingAgentModuleWords.EngineRow,
                        CodingAgentModuleWords.Module == module.Info.Name && radio != null && CodingAgentModuleWords.EngineRow == radio.Label);

                    // ---- when each setup card starts closed (decided by Load, from what is saved) ----
                    check("remembrance layout: with Whisper not set up, Set up and check Whisper starts open, so a first run meets Set up Whisper for me",
                        whisperLead != null && !whisperLead.StartCollapsed);
                    s.Set("whisperExe", exe);
                    s.Set("whisperModel", model);
                    pane.Load();
                    check("WITNESS remembrance layout: with the saved Whisper pair on disk, Set up and check Whisper starts closed",
                        whisperLead != null && whisperLead.StartCollapsed);
                    // No model saved and none discovered. With the summary off that needs no Ollama, so the card stays
                    // closed: the summary switch alone has to decide it, since there is no model either way (a first
                    // cut of this check had a model discovered, and a mutant without the switch's test survived it).
                    s.Set("summaryModelsCache", "");
                    s.Set("summaryModel", "");
                    pane.Load();
                    check("WITNESS remembrance layout: with the summary off, Set up and check Ollama starts closed, model or none",
                        ollamaLead != null && ollamaLead.StartCollapsed);
                    // ...and a local summary with nothing to run on opens it.
                    s.Set("summaryOn", "true");
                    pane.Load();
                    check("remembrance layout: a local summary with no model opens Set up and check Ollama",
                        ollamaLead != null && !ollamaLead.StartCollapsed);
                    s.Set(SummaryRoute.SettingKey, CodingAgents.CodexId);
                    pane.Load();
                    bool closedOnCli = ollamaLead != null && ollamaLead.StartCollapsed;
                    s.Set(SummaryRoute.SettingKey, SummaryRoute.LocalId);
                    s.Set("summaryModelsCache", "alpha:1b");
                    s.Set("summaryModel", "alpha:1b");
                    pane.Load();
                    check("WITNESS remembrance layout: Set up and check Ollama stays closed on a CLI, and with a model to run on",
                        closedOnCli && ollamaLead != null && ollamaLead.StartCollapsed);
                    try { module.Shutdown(); } catch { }

                    // ---- an existing user's settings file, through an untouched Apply ----
                    // A 2.1.0 file with every key the pane edits set to something other than its default, and the storage folder
                    // BLANK, which is what most installs hold and what the folder field's hint now describes: blank has to stay
                    // blank, not become the default path it stands for. What Save is handed is what the host collects from an
                    // untouched pane: one value per field with an editor, as Load showed it ("" for an id Load does not answer,
                    // which is what the host renders and collects for it). The storage root this instance answers is the real
                    // default one; Init does not purge (F180) and nothing here pumps the timer's first tick, a minute out, before
                    // the Shutdown in the finally stops it.
                    var oldHost = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings old = oldHost.SettingsFor(Id);
                    var file = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["sysEnabled"] = "false",
                        ["sysDevice"] = "Seeded Speakers",
                        ["micEnabled"] = "true",
                        ["micDevice"] = "Seeded Microphone",
                        ["recordHotkey"] = "Ctrl+Alt+F7",
                        ["snapshotHotkey"] = "Ctrl+Alt+F8",
                        ["storageLocation"] = "",
                        [FolderLayout.SettingKey] = FolderLayout.ByDate,
                        [FolderLayout.LegacySettingKey] = "false",
                        ["whisperExe"] = exe,
                        ["whisperModel"] = model,
                        ["whisperModelChoice"] = "ggml-small.en.bin",
                        ["summaryOn"] = "true",
                        ["ollamaEndpoint"] = "http://127.0.0.1:11500",
                        ["summaryModel"] = "beta:7b",
                        ["recommendedModel"] = "qwen3:8b",
                        [SummaryRoute.SettingKey] = CodingAgents.CodexId,
                        ["summaryModelsCache"] = "alpha:1b|beta:7b",
                        // 2.2.0's cloud provider, as a file written since then holds it.
                        ["cloudProvider"] = "openrouter",
                        ["cloudEndpoint"] = "",
                        ["cloudModel"] = "",
                        // 2.3.0's model and effort rows, as a file written since then holds them, each away from the
                        // module's default whatever the eval sets it to, so a row that loads or stores the default
                        // instead of the file's value changes the file; and a Codex slug no cached catalog lists, which
                        // the dropdown shows as itself and must hand back as itself.
                        [SummaryRoute.ClaudeModelKey] = SummaryRoute.DefaultClaudeModel == "haiku" ? "opus" : "haiku",
                        [SummaryRoute.ClaudeEffortKey] = SummaryRoute.DefaultClaudeEffort == "high" ? "low" : "high",
                        [SummaryRoute.CodexModelKey] = "not-listed-selftest-1",
                        [SummaryRoute.CodexEffortKey] = SummaryRoute.DefaultCodexEffort == "medium" ? "high" : "medium",
                        // 2.4.0's Meetings card, as a file written since then holds it, each away from its default.
                        [MeetingEndMode.SettingKey] = MeetingEndMode.Remind,
                        [LongestRecordingKey] = "5",
                        [OfferToRecordKey] = "true",
                        // 2.5.0's Join & record switch, away from its default (on).
                        [AcceptJoinRecordKey] = "false",
                    };
                    foreach (KeyValuePair<string, string> kv in file) old.Set(kv.Key, kv.Value);
                    old.Save();
                    var oldModule = new RemembranceModule();
                    oldModule.CliForDiagnostics = runner;
                    try
                    {
                        oldModule.Init(oldHost);
                        OptionsPane oldPane = oldHost.OptionsPanes[0];
                        IReadOnlyDictionary<string, string> shown = oldPane.Load();
                        var untouched = new Dictionary<string, string>(StringComparer.Ordinal);
                        var unanswered = new List<string>();
                        foreach (SettingField f in oldPane.Schema)
                        {
                            if (f == null || f.Kind == SettingKind.Info || f.Kind == SettingKind.Header) continue;
                            string value;
                            if (!shown.TryGetValue(f.Id, out value)) { unanswered.Add(f.Id); value = ""; }
                            // The sign-in token is the one field whose value is not the settings file's (2.1.1): the CLI
                            // runner seals it in its own folder, so Save storing it in settings would be the defect.
                            // ...and since 2.2.0 the cloud API key, which this module seals in its own cloud folder.
                            else if (Array.IndexOf(PaneFieldIds, f.Id) < 0 && f.Id != "cliToken" && f.Id != "cloudApiKey")
                                unanswered.Add(f.Id + " (Save drops it)");
                            untouched[f.Id] = value ?? "";
                        }
                        check("remembrance layout: every field on the pane shows a value Load answers and Save stores" +
                              (unanswered.Count > 0 ? ": " + string.Join(", ", unanswered) : ""), unanswered.Count == 0);
                        bool applied = oldPane.Save(untouched);
                        var changed = new List<string>();
                        foreach (KeyValuePair<string, string> kv in file)
                        {
                            string now = old.Get(kv.Key, null);
                            if (!string.Equals(now, kv.Value, StringComparison.Ordinal)) changed.Add(kv.Key + " = " + (now ?? "(gone)"));
                        }
                        foreach (string key in old.Values.Keys) if (!file.ContainsKey(key)) changed.Add(key + " (added)");
                        check("remembrance layout: an untouched Apply over an existing settings file stores exactly what it held; changed: " +
                              (changed.Count == 0 ? "none" : string.Join(", ", changed)), applied && changed.Count == 0);
                    }
                    finally { try { oldModule.Shutdown(); } catch { } }
                }
            }
            catch (Exception ex) { check("remembrance layout: the layout checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                ListModels = savedLister;
                try { System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>
        /// Lane feature/remembrance-delete-logging, the owner's rule of 2026-10-07: every deletion of the user's data
        /// writes one metadata-only log line, and no failure is swallowed in silence. The purge runs through the module's
        /// own RunPurge over a scratch storage tree; the recorder's scratch through the synchronous shutdown stop and two
        /// failed starts, on the fake devices. Every name planted below carries one meeting title, as a calendar would
        /// give it, and every line this lane's code writes is checked against them at the end.
        /// </summary>
        private static void SelfCheckDeleteLogging(Action<string, bool> check)
        {
            const string Title = "Merger Talks Zebra";
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-deletelog-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Func<string, string, DeletionReport> savedPurge = StorePurge;
            System.IO.FileStream held = null;
            // Every line this lane's code wrote, for the name check at the end.
            var lines = new List<string>();
            try
            {
                // ---- the purge: ONE line with the counts by kind, or none at all ----
                string root = System.IO.Path.Combine(scratch, "store");
                DateTime fourDaysAgo = DateTime.UtcNow.AddDays(-4);
                string capture = System.IO.Path.Combine(root, Title + " - 2026-08-20 09-30-00");
                string day = System.IO.Path.Combine(root, "2026-08-19");
                string[] due =
                {
                    System.IO.Path.Combine(capture, CaptureStore.FolderPrefix + ".wav"),
                    System.IO.Path.Combine(capture, CaptureStore.FolderPrefix + AudioRecorder.MicScratchSuffix),
                    System.IO.Path.Combine(capture, "snap 2026-08-20 09-35-00.png"),
                    System.IO.Path.Combine(day, Title + " - 2026-08-19 10-00-00.wav"),
                    System.IO.Path.Combine(day, Title + " - 2026-08-19 10-00-00 - snap 2026-08-19 10-05-00.png"),
                };
                PlantAged(due, fourDaysAgo);

                var host = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                host.SettingsFor(Id).Set("storageLocation", root);
                host.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                var module = new RemembranceModule();
                module.Init(host);
                try
                {
                    Func<List<string>> purgeLines = delegate
                    {
                        return host.LoggedLines.Where(l => l.StartsWith(Id + ": purge", StringComparison.Ordinal)).ToList();
                    };
                    bool ran = module.PurgeForSelfTest().Wait(TimeSpan.FromSeconds(10));
                    List<string> first = purgeLines();
                    lines.AddRange(first);
                    check("old files purged write exactly ONE line, with the count of each kind; it read: " + string.Join(" | ", first),
                        ran && first.Count == 1 && first[0] == Id +
                        ": purge: removed 3 recording audio file(s) and 2 snapshot(s) older than 72 h, and 2 empty folder(s)");
                    check("WITNESS that pass did delete them: every planted file and both folders are gone",
                        due.All(f => !System.IO.File.Exists(f)) && !System.IO.Directory.Exists(capture) && !System.IO.Directory.Exists(day));

                    // Nothing due: a recording made today, in reach of the walk and inside the window.
                    string young = System.IO.Path.Combine(root, Title + " - 2026-10-07 09-00-00", CaptureStore.FolderPrefix + ".wav");
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(young));
                    System.IO.File.WriteAllBytes(young, new byte[64]);
                    int before = purgeLines().Count;
                    ran = module.PurgeForSelfTest().Wait(TimeSpan.FromSeconds(10));
                    check("a purge with nothing due writes no line at all", ran && purgeLines().Count == before);
                    check("WITNESS the recording that was not due is still there", System.IO.File.Exists(young));

                    // A file another program holds: opened with no delete sharing, as a player or a sync client does, so
                    // File.Delete fails with a sharing violation. The other old capture must still go in the same pass.
                    string heldWav = System.IO.Path.Combine(root, Title + " - 2026-08-21 09-30-00", CaptureStore.FolderPrefix + ".wav");
                    string freeWav = System.IO.Path.Combine(root, Title + " - 2026-08-22 09-30-00", CaptureStore.FolderPrefix + ".wav");
                    PlantAged(new[] { heldWav, freeWav }, fourDaysAgo);
                    held = new System.IO.FileStream(heldWav, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.Read);
                    before = purgeLines().Count;
                    ran = module.PurgeForSelfTest().Wait(TimeSpan.FromSeconds(10));
                    List<string> heldLines = purgeLines().Skip(before).ToList();
                    lines.AddRange(heldLines);
                    check("a file the purge cannot delete is counted by its error type in that same one line; it read: " +
                          string.Join(" | ", heldLines),
                        ran && heldLines.Count == 1 && heldLines[0] == Id + ": purge: removed 1 recording audio file(s) older than 72 h, " +
                        "and 1 empty folder(s); could not delete 1 file(s) (IOException); it is tried again at the next purge");
                    check("WITNESS the purge carried on past it: the other old recording and its folder went, the held one stayed",
                        !System.IO.File.Exists(freeWav) && !System.IO.Directory.Exists(System.IO.Path.GetDirectoryName(freeWav))
                        && System.IO.File.Exists(heldWav));
                    held.Dispose();
                    held = null;

                    // The outer catch: a purge that throws, here through the seam, with the path in its message.
                    StorePurge = delegate(string r, string layout) { throw new InvalidOperationException("planted: " + capture); };
                    before = purgeLines().Count;
                    ran = module.PurgeForSelfTest().Wait(TimeSpan.FromSeconds(10));
                    StorePurge = savedPurge;
                    List<string> outer = purgeLines().Skip(before).ToList();
                    lines.AddRange(outer);
                    check("a purge that throws is logged as failed, by the exception's type alone; it read: " + string.Join(" | ", outer),
                        ran && outer.Count == 1 && outer[0] == Id + ": purge failed: InvalidOperationException");
                }
                finally { module.Shutdown(); }

                // ---- the recorder: a scratch track the stop cannot delete after the mix ----
                using (new RecorderSelfCheck.FakeDevices())
                {
                    var recHost = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    recHost.SettingsFor(Id).Set("storageLocation", System.IO.Path.Combine(scratch, "rec"));
                    recHost.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                    recHost.PublishContext("reminder", MeetingContext.Key, "{\"name\":\"" + Title + "\"}");
                    var rec = new RemembranceModule();
                    rec.Init(recHost);
                    try
                    {
                        rec.StartRecordingForSelfTest();
                        CapturePaths paths = rec.LastCaptureForSelfTest;
                        Thread.Sleep(120);   // a few buffers on each track, so both hold audio and the mix deletes both
                        string sysScratch = System.IO.Path.Combine(paths.Directory, CaptureStore.FolderPrefix + AudioRecorder.SystemScratchSuffix);
                        string micScratch = System.IO.Path.Combine(paths.Directory, CaptureStore.FolderPrefix + AudioRecorder.MicScratchSuffix);
                        // Read-only: the writer's open handle keeps writing and the mix reads it, and File.Delete then fails.
                        System.IO.File.SetAttributes(micScratch, System.IO.FileAttributes.ReadOnly);
                        recHost.RaiseHostShutdown();   // the synchronous stop: the mix, the scratch deletes, the log
                        List<string> stopLines = recHost.LoggedLines.Where(l => l.Contains("scratch track")).ToList();
                        lines.AddRange(stopLines);
                        check("a scratch track the stop cannot delete after the mix is logged once, with its count and error type; it read: " +
                              string.Join(" | ", stopLines),
                            stopLines.Count == 1 && stopLines[0] == Id + ": stop: could not delete 1 scratch track(s) " +
                            "(UnauthorizedAccessException); it stays in the capture's folder until the 72-hour purge removes it");
                        check("WITNESS the mix happened and the other track went: recording.wav is there, the system track gone, the microphone track kept",
                            System.IO.File.Exists(paths.Audio) && !System.IO.File.Exists(sysScratch) && System.IO.File.Exists(micScratch));
                    }
                    finally { rec.Shutdown(); }
                }

                // ---- a failed start: its header-only scratch, then its empty folder ----
                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    string startRoot = System.IO.Path.Combine(scratch, "start");
                    var startHost = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    startHost.SettingsFor(Id).Set("storageLocation", startRoot);
                    startHost.SettingsFor(Id).Set("summaryModelsCache", "alpha:1b");
                    startHost.PublishContext("reminder", MeetingContext.Key, "{\"name\":\"" + Title + "\"}");
                    var starter = new RemembranceModule();
                    starter.Init(startHost);
                    try
                    {
                        // The microphone refuses at construction, after the system scratch exists. Its resolve comes in
                        // between, so that is where this makes the scratch, or the empty folder, undeletable; the
                        // FakeDevices block puts the real resolver back when it ends.
                        devices.MicrophoneRefuses = true;
                        bool lockFolder = false;
                        Func<NAudio.CoreAudioApi.DataFlow, string, NAudio.CoreAudioApi.MMDevice> fakeResolve = AudioRecorder.DeviceResolver;
                        AudioRecorder.DeviceResolver = delegate(NAudio.CoreAudioApi.DataFlow flow, string name)
                        {
                            if (flow == NAudio.CoreAudioApi.DataFlow.Capture)
                                foreach (string dir in System.IO.Directory.GetDirectories(startRoot))
                                {
                                    if (lockFolder && System.IO.Directory.GetFileSystemEntries(dir).Length == 0)
                                        System.IO.File.SetAttributes(dir, System.IO.FileAttributes.Directory | System.IO.FileAttributes.ReadOnly);
                                    foreach (string file in System.IO.Directory.GetFiles(dir, "*" + AudioRecorder.SystemScratchSuffix))
                                        System.IO.File.SetAttributes(file, System.IO.FileAttributes.ReadOnly);
                                }
                            return fakeResolve(flow, name);
                        };
                        starter.StartRecordingForSelfTest();
                        Func<List<string>> startLines = delegate
                        {
                            return startHost.LoggedLines.Where(l => l.StartsWith(Id + ": start:", StringComparison.Ordinal)).ToList();
                        };
                        List<string> scratchLines = startLines();
                        lines.AddRange(scratchLines);
                        check("a failed start's header-only scratch that cannot be deleted is logged once, with its count and error type; it read: " +
                              string.Join(" | ", scratchLines),
                            !starter.IsRecordingForSelfTest && scratchLines.Count == 1 && scratchLines[0] == Id +
                            ": start: could not delete 1 scratch track(s) (UnauthorizedAccessException); it stays in the capture's folder until the 72-hour purge removes it");

                        // The microphone alone, so no scratch is made and the folder is empty, and a second later, so the
                        // start makes a folder of its own rather than finding the first.
                        startHost.SettingsFor(Id).Set("sysEnabled", "false");
                        lockFolder = true;
                        Thread.Sleep(1100);
                        starter.StartRecordingForSelfTest();
                        List<string> folderLines = startLines().Skip(scratchLines.Count).ToList();
                        lines.AddRange(folderLines);
                        check("an empty folder a failed start cannot remove is logged once, with its error type; it read: " +
                              string.Join(" | ", folderLines),
                            folderLines.Count == 1
                            && folderLines[0].StartsWith(Id + ": start: could not remove the empty folder this start made (", StringComparison.Ordinal)
                            && folderLines[0].EndsWith("Exception); it holds nothing", StringComparison.Ordinal));
                    }
                    finally { starter.Shutdown(); }
                }

                // ---- no line this lane writes names a file or a folder ----
                string[] planted =
                {
                    Title, CaptureStore.FolderPrefix + ".wav", CaptureStore.FolderPrefix + AudioRecorder.MicScratchSuffix,
                    "snap 2026-", "2026-08-19", "2026-08-20 09-30-00", scratch,
                };
                string leaked = planted.FirstOrDefault(p => lines.Any(l => l.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0));
                check("WITNESS the name check reads every line this lane's code wrote above (" +
                      lines.Count.ToString(CultureInfo.InvariantCulture) + ")", lines.Count == 6);
                check("no purge, scratch or start-cleanup line names a file or a folder, checked against the planted names; leaked: " +
                      (leaked ?? "none"), lines.Count > 0 && leaked == null);
            }
            catch (Exception ex) { check("delete logging: the checks threw " + ex.GetType().Name + ": " + ex.Message, false); }
            finally
            {
                StorePurge = savedPurge;
                if (held != null) { try { held.Dispose(); } catch { } }
                ClearReadOnly(scratch);
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        /// <summary>Write each file, date it <paramref name="when"/>, then date the folders holding them the same, AFTER
        /// the files went in, since writing into a folder bumps its own write time.</summary>
        private static void PlantAged(IEnumerable<string> files, DateTime when)
        {
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
            {
                string dir = System.IO.Path.GetDirectoryName(file);
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.WriteAllBytes(file, new byte[64]);
                System.IO.File.SetLastWriteTimeUtc(file, when);
                folders.Add(dir);
            }
            foreach (string dir in folders)
            {
                System.IO.Directory.SetCreationTimeUtc(dir, when);
                System.IO.Directory.SetLastWriteTimeUtc(dir, when);
            }
        }

        /// <summary>Take the read-only attribute off everything under a self-test scratch tree, so its cleanup can delete
        /// what a check made undeletable on purpose.</summary>
        private static void ClearReadOnly(string root)
        {
            try
            {
                if (!System.IO.Directory.Exists(root)) return;
                foreach (string entry in System.IO.Directory.EnumerateFileSystemEntries(root, "*", System.IO.SearchOption.AllDirectories))
                {
                    try
                    {
                        System.IO.FileAttributes attributes = System.IO.File.GetAttributes(entry);
                        if ((attributes & System.IO.FileAttributes.ReadOnly) != 0)
                            System.IO.File.SetAttributes(entry, attributes & ~System.IO.FileAttributes.ReadOnly);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static string BusyNow(DesktopAICompanion.ModuleKit.Testing.RecordingHost host)
        {
            string value;
            return host.PublishedContext.TryGetValue(BusyContextKey, out value) ? (value ?? "") : "";
        }

        /// <summary>The phase in a published value, or "" for a clear or anything that is not the contract's shape.</summary>
        private static string BusyPhaseOf(string value)
        {
            System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(value ?? "",
                "^\\{\"phase\":\"(transcribing|summarizing|validating)\",\"at\":\"[0-9T:.\\-]+Z\"\\}$");
            return m.Success ? m.Groups[1].Value : "";
        }

        /// <summary>The "at" in a published value, as a UTC instant, or DateTime.MinValue.</summary>
        private static DateTime BusyAtOf(string value)
        {
            System.Text.RegularExpressions.Match m =
                System.Text.RegularExpressions.Regex.Match(value ?? "", "\"at\":\"([^\"]+)\"");
            DateTime at;
            if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "o", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out at) && at.Kind == DateTimeKind.Utc) return at;
            return DateTime.MinValue;
        }

        /// <summary>
        /// remembrance.busy, the flag the aibrain-standdown lane reads (addendum 1's contract), with every model stood in
        /// for so nothing runs. Its exact shape; that recording and a model pull do not raise it; that a stop which will
        /// transcribe raises it synchronously before its background work, moves it to summarizing with a fresh "at",
        /// republishes it before the summary request and clears it when done; that a failed transcription and a failed
        /// summary still clear it; that overlapping spans keep it up until the last ends and name the newest; and that
        /// Shutdown and the host's shutdown clear it synchronously, posting nothing, with a span still open, after which
        /// the span's own end publishes nothing.
        /// </summary>
        private static void SelfCheckBusyFlag(Action<string, bool> check)
        {
            var fixedAt = new DateTime(2026, 10, 2, 16, 18, 44, 593, DateTimeKind.Utc);
            check("the flag's value is {\"phase\":...,\"at\":...} with at in UTC, ISO-8601 round-trip",
                BusyValue(BusyTranscribing, fixedAt) == "{\"phase\":\"transcribing\",\"at\":\"2026-10-02T16:18:44.5930000Z\"}");

            TranscribeFile savedTranscribe = TranscribeWav;
            Func<string, string, string, string, string, Action<string>, CancellationToken, Task<OllamaSummarizer.SummaryResult>>
                savedSummarize = Summarize;
            Func<string, string, int, string> savedRun = CheckWhisperRun;
            Func<string, CancellationToken, Task<bool>> savedReachable = IsReachable;
            Func<string, CancellationToken, Task<IReadOnlyList<string>>> savedLister = ListModels;
            Func<string, string, Action<string>, CancellationToken, Task<OllamaSummarizer.PullResult>> savedPull = PullModel;
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            var transcribing = new ManualResetEventSlim(false);   // set by the stand-in once it is running
            var transcribeGate = new ManualResetEventSlim(true);  // reset to hold the next transcription
            var summarizing = new ManualResetEventSlim(false);
            var summaryGate = new ManualResetEventSlim(true);
            var validating = new ManualResetEventSlim(false);
            var validateGate = new ManualResetEventSlim(true);
            var running = new ManualResetEventSlim(false);
            var runGate = new ManualResetEventSlim(true);
            var pulling = new ManualResetEventSlim(false);
            var pullGate = new ManualResetEventSlim(true);
            bool transcriptionThrows = false;
            DateTime reportedAt = DateTime.MinValue;
            bool summaryFails = false;
            string scratch = System.IO.Path.Combine(System.IO.Path.GetTempPath(),
                "dp-remembrance-busy-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Func<Func<bool>, bool> pumpUntil = delegate(Func<bool> condition)
            {
                return SpinWait.SpinUntil(delegate { ui.Drain(); return condition(); }, TimeSpan.FromSeconds(10));
            };
            try
            {
                SynchronizationContext.SetSynchronizationContext(ui);
                System.IO.Directory.CreateDirectory(scratch);
                string exe = System.IO.Path.Combine(scratch, "whisper-cli.exe");
                string model = System.IO.Path.Combine(scratch, "ggml-base.en.bin");
                System.IO.File.WriteAllBytes(exe, new byte[16]);
                using (System.IO.FileStream f = System.IO.File.Create(model)) f.SetLength(11L * 1024 * 1024);

                string lastTranscriptPath = null;
                TranscribeWav = delegate(string wav, string transcriptPath, string whisperExe, string modelPath,
                    string meetingName, IReadOnlyList<string> attendees, DateTimeOffset? recordedAt, out bool did)
                {
                    lastTranscriptPath = transcriptPath;
                    transcribing.Set();
                    transcribeGate.Wait(TimeSpan.FromSeconds(10));
                    if (transcriptionThrows) throw new InvalidOperationException("simulated: whisper-cli died");
                    did = true;
                    return "Alice: we ship on Friday.";
                };
                Summarize = delegate(string endpoint, string summaryModel, string meetingName, string transcript,
                    string instructions, Action<string> report, CancellationToken token)
                {
                    bool validation = meetingName == "Connection test";
                    return Task.Run(delegate
                    {
                        // Before the request, as SummarizeWithAsync reports before each one it sends, and a
                        // moment after the phase change, so a flag republished only there carries an earlier "at".
                        Thread.Sleep(30);
                        if (!validation) reportedAt = DateTime.UtcNow;
                        if (report != null) report("summarizing...");
                        (validation ? validating : summarizing).Set();
                        (validation ? validateGate : summaryGate).Wait(TimeSpan.FromSeconds(10));
                        return summaryFails && !validation
                            ? new OllamaSummarizer.SummaryResult { Ok = false, Message = "simulated: the model returned nothing." }
                            : new OllamaSummarizer.SummaryResult { Ok = true, Text = "Decisions: ship on Friday." };
                    });
                };
                CheckWhisperRun = delegate(string runExe, string runModel, int clipSamples)
                {
                    running.Set();
                    runGate.Wait(TimeSpan.FromSeconds(10));
                    return null;
                };
                IsReachable = delegate { return Task.FromResult(true); };
                ListModels = delegate { return Task.FromResult((IReadOnlyList<string>)new List<string> { "alpha:1b" }); };
                PullModel = delegate(string endpoint, string id, Action<string> report, CancellationToken token)
                {
                    return Task.Run(delegate
                    {
                        pulling.Set();
                        WaitHandle.WaitAny(new[] { pullGate.WaitHandle, token.WaitHandle }, TimeSpan.FromSeconds(10));
                        return new OllamaSummarizer.PullResult { Ok = true, Message = id + " is installed." };
                    });
                };

                Func<DesktopAICompanion.ModuleKit.Testing.RecordingHost> newHost = delegate
                {
                    var made = new DesktopAICompanion.ModuleKit.Testing.RecordingHost();
                    DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings s = made.SettingsFor(Id);
                    s.Set("storageLocation", System.IO.Path.Combine(scratch, "store"));
                    s.Set("summaryModelsCache", "alpha:1b");
                    s.Set("summaryModel", "alpha:1b");
                    s.Set("summaryOn", "true");
                    s.Set("ollamaEndpoint", "http://127.0.0.1:9");
                    s.Set("whisperExe", exe);
                    s.Set("whisperModel", model);
                    return made;
                };

                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    var host = newHost();
                    var module = new RemembranceModule();
                    module.Init(host);

                    // ---- recording and a pull raise nothing ----
                    module.StartRecordingForSelfTest();
                    ui.Drain();
                    check("WITNESS recording alone does not raise the flag: it runs no model", BusyNow(host) == "");
                    pullGate.Reset();
                    module.StartRecommendedPullForSelfTest("http://127.0.0.1:9", "alpha:1b");
                    bool pullStarted = pulling.Wait(TimeSpan.FromSeconds(5));
                    ui.Drain();
                    check("a model pull does not raise the flag: a download loads nothing",
                        pullStarted && BusyNow(host) == "");
                    pullGate.Set();
                    pumpUntil(delegate { return !module.PullInFlightForSelfTest; });

                    // ---- a stop that transcribes and summarizes ----
                    Thread.Sleep(80);   // a few buffers, so the save writes a recording
                    transcribeGate.Reset();
                    summaryGate.Reset();
                    module.StopRecordingForSelfTest();
                    string atStop = BusyNow(host);   // read before anything is drained: published synchronously
                    check("a stop that will transcribe raises the flag synchronously, before its background work: " + atStop,
                        BusyPhaseOf(atStop) == BusyTranscribing);
                    bool whisperRan = transcribing.Wait(TimeSpan.FromSeconds(10));
                    ui.Drain();
                    check("...and holds it as transcribing while whisper-cli runs", whisperRan && BusyPhaseOf(BusyNow(host)) == BusyTranscribing);
                    Thread.Sleep(20);   // so a republish carries a later instant
                    transcribeGate.Set();
                    bool summaryAsked = summarizing.Wait(TimeSpan.FromSeconds(10));
                    ui.Drain();
                    string summaryValue = BusyNow(host);
                    check("...moves to summarizing with a fresh at: " + summaryValue,
                        summaryAsked && BusyPhaseOf(summaryValue) == BusySummarizing && BusyAtOf(summaryValue) > BusyAtOf(atStop));
                    check("...republished before the summary request itself, so at is no older than the request",
                        BusyAtOf(summaryValue) >= reportedAt && reportedAt != DateTime.MinValue);
                    summaryGate.Set();
                    bool cleared = pumpUntil(delegate { return BusyNow(host) == ""; });
                    check("...and is cleared once the summary is written", cleared);

                    // ---- a transcription that fails still clears it ----
                    transcribing.Reset();
                    transcriptionThrows = true;
                    Thread.Sleep(1100);   // a distinct second, so the next capture gets its own folder
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(80);
                    module.StopRecordingForSelfTest();
                    transcribing.Wait(TimeSpan.FromSeconds(10));
                    bool clearedAfterThrow = pumpUntil(delegate { return BusyNow(host) == ""; });
                    transcriptionThrows = false;
                    check("a transcription that throws still clears the flag", clearedAfterThrow);

                    // ---- a summary that fails still clears it ----
                    summarizing.Reset();
                    summaryFails = true;
                    Thread.Sleep(1100);
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(80);
                    module.StopRecordingForSelfTest();
                    summarizing.Wait(TimeSpan.FromSeconds(10));
                    bool clearedAfterFail = pumpUntil(delegate { return BusyNow(host) == ""; });
                    summaryFails = false;
                    check("a summary that fails still clears the flag", clearedAfterFail);

                    // ---- overlapping spans: the stop's transcription and the Ollama Validate ----
                    host.SettingsFor(Id).Set("summaryOn", "false");
                    transcribing.Reset();
                    transcribeGate.Reset();
                    validating.Reset();
                    validateGate.Reset();
                    Thread.Sleep(1100);
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(80);
                    module.StopRecordingForSelfTest();
                    transcribing.Wait(TimeSpan.FromSeconds(10));
                    OptionsPane pane = host.OptionsPanes[0];
                    Task<string> validate = PaneActionFor(pane, OllamaSetupCard, "Validate")
                        .InvokeWithPendingAsync(CopyOf(pane.Load()));
                    validating.Wait(TimeSpan.FromSeconds(10));
                    ui.Drain();
                    check("two spans at once: the flag names the newest, the Summary Validate",
                        BusyPhaseOf(BusyNow(host)) == BusyValidating);
                    validateGate.Set();
                    pumpUntil(delegate { return validate.IsCompleted; });
                    ui.Drain();
                    check("...and stays up when the newer one ends, naming the one still open, a counter not a bool",
                        BusyPhaseOf(BusyNow(host)) == BusyTranscribing);
                    transcribeGate.Set();
                    check("...and clears when the last one ends", pumpUntil(delegate { return BusyNow(host) == ""; }));

                    // ---- "Summarize a transcript..." raises it on the UI thread, before its background work ----
                    string transcriptFile = System.IO.Path.Combine(scratch, "old.transcript.txt");
                    System.IO.File.WriteAllText(transcriptFile, "Alice: we ship on Friday.");
                    host.PickedFiles = new List<string> { transcriptFile };
                    host.ClearPickFileRequests();
                    summarizing.Reset();
                    summaryGate.Reset();
                    Press(PaneActionFor(pane, "Try it on a file", "Summarize a transcript…"), CopyOf(pane.Load()), null,
                        TimeSpan.FromSeconds(5));
                    string manual = BusyNow(host);   // before anything is drained
                    check("Summarize a transcript raises the flag as summarizing before its background work: " + manual,
                        BusyPhaseOf(manual) == BusySummarizing);
                    summarizing.Wait(TimeSpan.FromSeconds(10));
                    summaryGate.Set();
                    check("...and clears it when the summary is written", pumpUntil(delegate { return BusyNow(host) == ""; }));
                    // What the press asked the host's picker for (N-bd-w3-remembrance-1-02): the test host dropped the
                    // request, so a press that asked the user's dialog for the wrong kind of file passed here.
                    var summarizeAsked = host.PickFileRequests;
                    check("Summarize a transcript asks the host's picker for one Transcript file, extension txt (N-bd-w3-remembrance-1-02): " +
                          string.Join("; ", summarizeAsked),
                        summarizeAsked.Count == 1 && summarizeAsked[0].FileKindLabel == "Transcript" &&
                        summarizeAsked[0].Extensions != null && summarizeAsked[0].Extensions.Count == 1 &&
                        summarizeAsked[0].Extensions[0] == "txt");

                    // ---- "Transcribe a WAV file..." through the host's picker raises it as transcribing (N-audit-1106-282) ----
                    string pickedWav = System.IO.Path.Combine(scratch, "Standup notes.wav");
                    System.IO.File.WriteAllBytes(pickedWav, new byte[44]);
                    host.PickedFiles = new List<string> { pickedWav };
                    host.ClearPickFileRequests();
                    transcribing.Reset();
                    transcribeGate.Reset();
                    lastTranscriptPath = null;
                    string wavAnswer = Press(PaneActionFor(pane, "Try it on a file", "Transcribe a WAV file…"), CopyOf(pane.Load()), null,
                        TimeSpan.FromSeconds(5)) ?? "(no answer)";
                    string wavBusy = BusyNow(host);   // before anything is drained
                    bool wavRan = transcribing.Wait(TimeSpan.FromSeconds(10));
                    check("Transcribe a WAV file takes the file the host's picker gives and raises the flag as transcribing (N-audit-1106-282): " +
                          wavAnswer + " " + wavBusy,
                        wavRan && wavAnswer == "Transcribing Standup notes…" && BusyPhaseOf(wavBusy) == BusyTranscribing);
                    transcribeGate.Set();
                    check("...and writes the transcript beside the WAV as \"<name>.transcript.txt\", clearing the flag after (N-audit-1106-282)",
                        pumpUntil(delegate { return BusyNow(host) == ""; })
                        && lastTranscriptPath == System.IO.Path.Combine(scratch, "Standup notes.transcript.txt"));
                    var wavAsked = host.PickFileRequests;
                    check("Transcribe a WAV file asks the host's picker for one WAV audio file, extension wav (N-bd-w3-remembrance-1-02): " +
                          string.Join("; ", wavAsked),
                        wavAsked.Count == 1 && wavAsked[0].FileKindLabel == "WAV audio" &&
                        wavAsked[0].Extensions != null && wavAsked[0].Extensions.Count == 1 &&
                        wavAsked[0].Extensions[0] == "wav");

                    // ---- the host's shutdown with two spans open ----
                    transcribing.Reset();
                    transcribeGate.Reset();
                    validating.Reset();
                    validateGate.Reset();
                    Thread.Sleep(1100);
                    module.StartRecordingForSelfTest();
                    Thread.Sleep(80);
                    module.StopRecordingForSelfTest();
                    transcribing.Wait(TimeSpan.FromSeconds(10));
                    Task<string> heldValidate = PaneActionFor(pane, OllamaSetupCard, "Validate")
                        .InvokeWithPendingAsync(CopyOf(pane.Load()));
                    validating.Wait(TimeSpan.FromSeconds(10));
                    ui.Drain();
                    bool upBefore = BusyPhaseOf(BusyNow(host)) == BusyValidating;
                    int postsBefore = ui.Pending;
                    host.RaiseHostShutdown();
                    int postedDuringShutdown = ui.Pending - postsBefore;
                    check("the host's shutdown clears the flag synchronously with spans open, posting nothing",
                        upBefore && BusyNow(host) == "" && postedDuringShutdown == 0);
                    validateGate.Set();
                    pumpUntil(delegate { return heldValidate.IsCompleted; });
                    Thread.Sleep(100);
                    ui.Drain();
                    check("...and a span ending after it publishes nothing, though another is still open",
                        BusyNow(host) == "");
                    transcribeGate.Set();
                    Thread.Sleep(300);
                    ui.Drain();
                    module.Shutdown();
                }

                // ---- Shutdown with a span open: the Whisper Validate, held ----
                {
                    var host = newHost();
                    var module = new RemembranceModule();
                    module.Init(host);
                    OptionsPane pane = host.OptionsPanes[0];
                    runGate.Reset();
                    running.Reset();
                    Task<string> heldCheck = PaneActionFor(pane, WhisperSetupCard, "Validate").InvokeWithPendingAsync(CopyOf(pane.Load()));
                    running.Wait(TimeSpan.FromSeconds(10));
                    ui.Drain();
                    bool upBefore = BusyPhaseOf(BusyNow(host)) == BusyValidating;
                    int postsBefore = ui.Pending;
                    module.Shutdown();
                    check("Shutdown clears the flag before it returns, synchronously, with a span still open",
                        upBefore && BusyNow(host) == "" && ui.Pending == postsBefore);
                    // Not asserted: that the span ending after Shutdown publishes nothing. Two things hold it (the
                    // closed flag and the nulled host), so no single change could make such a check fail; the
                    // host-shutdown case above, which keeps the host, is the one that can.
                    runGate.Set();
                    pumpUntil(delegate { return heldCheck.IsCompleted; });
                    ui.Drain();
                }
            }
            catch (Exception ex) { check("busy flag: " + ex.Message, false); }
            finally
            {
                transcribeGate.Set();
                summaryGate.Set();
                validateGate.Set();
                runGate.Set();
                pullGate.Set();
                TranscribeWav = savedTranscribe;
                Summarize = savedSummarize;
                CheckWhisperRun = savedRun;
                IsReachable = savedReachable;
                ListModels = savedLister;
                PullModel = savedPull;
                SynchronizationContext.SetSynchronizationContext(previous);
                try { if (System.IO.Directory.Exists(scratch)) System.IO.Directory.Delete(scratch, true); } catch { }
            }
        }

        // ---- lane bl/d round 2: what Whisper setup verified (N-audit-1106-390, owner decision (b) and (d)) ----

        /// <summary>A stand-in for GitHub's release list, the release zip, Hugging Face's resolve URL (a 302 carrying, or not,
        /// the published SHA-256) and the CDN the 302 points at, which serves <see cref="ModelLength"/> zero bytes.</summary>
        private sealed class WhisperHub : System.Net.Http.HttpMessageHandler
        {
            internal string ZipDigest;          // the release asset's "digest", or null for none
            internal string ModelHeader;        // X-Linked-Etag's raw value, or null to send none
            internal string ModelETag;          // ETag's raw value on the same response, or null to send none
            internal long ModelLength;
            internal byte[] Zip;
            internal readonly List<string> Asked = new List<string>();

            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                string url = request.RequestUri.AbsoluteUri;
                lock (Asked) Asked.Add(url);
                var response = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK);
                if (url.StartsWith("https://api.github.com/", StringComparison.Ordinal))
                {
                    string digest = ZipDigest == null ? "" : ",\"digest\":\"" + ZipDigest + "\"";
                    response.Content = new System.Net.Http.StringContent("[{\"draft\":false,\"prerelease\":false,\"assets\":[{\"name\":\"whisper-bin-x64.zip\"," +
                        "\"browser_download_url\":\"https://github.example.invalid/whisper-bin-x64.zip\"" + digest + "}]}]");
                }
                else if (url.EndsWith(".zip", StringComparison.Ordinal))
                {
                    response.Content = new System.Net.Http.ByteArrayContent(Zip);
                    response.Content.Headers.ContentLength = Zip.Length;
                }
                else if (url.StartsWith("https://huggingface.co/", StringComparison.Ordinal))
                {
                    response.StatusCode = System.Net.HttpStatusCode.Found;
                    response.Headers.Location = new Uri("https://cdn.example.invalid/" + System.IO.Path.GetFileName(request.RequestUri.AbsolutePath));
                    if (ModelHeader != null) response.Headers.TryAddWithoutValidation("X-Linked-Etag", ModelHeader);
                    if (ModelETag != null) response.Headers.TryAddWithoutValidation("ETag", ModelETag);
                    response.Content = new System.Net.Http.ByteArrayContent(new byte[0]);
                }
                else
                {
                    response.Content = new System.Net.Http.StreamContent(new ZeroStream(ModelLength));
                    response.Content.Headers.ContentLength = ModelLength;
                }
                return Task.FromResult(response);
            }
        }

        /// <summary>A readable stream of <c>length</c> zero bytes, so a model-sized download costs no memory.</summary>
        private sealed class ZeroStream : System.IO.Stream
        {
            private readonly long _length;
            private long _position;
            internal ZeroStream(long length) { _length = length; }
            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = (int)Math.Min(count, _length - _position);
                if (n <= 0) return 0;
                Array.Clear(buffer, offset, n);
                _position += n;
                return n;
            }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { return _length; } }
            public override long Position { get { return _position; } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, System.IO.SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }

        private static void SelfCheckWhisperDigests(Action<string, bool> check)
        {
            const string Model = "ggml-tiny.en.bin";
            long length = WhisperInstaller.MinimumModelBytes(Model) + 17;
            string zerosSha;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var zeros = new ZeroStream(length))
                zerosSha = BitConverter.ToString(sha.ComputeHash(zeros)).Replace("-", "").ToLowerInvariant();
            string otherSha = new string('a', 64);

            check("whisper digest: Hugging Face's ETag shape reads as a SHA-256 only when it is 64 hex characters (quoted " +
                  "and weak forms too); a git SHA-1 or anything else is none",
                WhisperInstaller.NormalizeSha256("\"" + zerosSha + "\"") == zerosSha &&
                WhisperInstaller.NormalizeSha256("W/\"" + zerosSha.ToUpperInvariant() + "\"") == zerosSha &&
                WhisperInstaller.NormalizeSha256("\"" + new string('b', 40) + "\"") == null &&
                WhisperInstaller.NormalizeSha256("sha256:" + zerosSha) == null && WhisperInstaller.NormalizeSha256("") == null);

            // presentModel: a model already in place ("<name>" with no record, "<name>+record" with a verified download's
            // record beside it). The answer adds what is left in the models folder after the install (point 5).
            Func<WhisperHub, bool, string, string> install = delegate(WhisperHub hub, bool withExe, string presentModel)
            {
                string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dp-remembrance-digest-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                Func<System.Net.Http.HttpMessageHandler> saved = WhisperInstaller.HandlerForSelfTest;
                Func<string, string, string> savedVerify = WhisperInstaller.VerifyForSelfTest;
                bool withRecord = presentModel != null && presentModel.EndsWith("+record", StringComparison.Ordinal);
                if (withRecord) presentModel = presentModel.Substring(0, presentModel.Length - "+record".Length);
                // "+stale": a record whose SHA-256 is not the model's bytes, of the same length (round 3, point 5).
                bool staleRecord = presentModel != null && presentModel.EndsWith("+stale", StringComparison.Ordinal);
                if (staleRecord) presentModel = presentModel.Substring(0, presentModel.Length - "+stale".Length);
                try
                {
                    System.IO.Directory.CreateDirectory(root);
                    string knownExe = null;
                    if (withExe)
                    {
                        knownExe = System.IO.Path.Combine(root, "stand-in", "whisper-cli.exe");
                        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(knownExe));
                        System.IO.File.WriteAllText(knownExe, "not a program");
                    }
                    if (presentModel != null)
                    {
                        System.IO.Directory.CreateDirectory(System.IO.Path.Combine(root, "models"));
                        using (var f = new System.IO.FileStream(System.IO.Path.Combine(root, "models", presentModel), System.IO.FileMode.Create))
                            f.SetLength(length);
                        if (withRecord || staleRecord)
                            System.IO.File.WriteAllText(WhisperInstaller.VerificationRecordPath(System.IO.Path.Combine(root, "models", presentModel)),
                                (staleRecord ? otherSha : zerosSha) + "\n" + length.ToString(CultureInfo.InvariantCulture) + "\n");
                    }
                    WhisperInstaller.HandlerForSelfTest = delegate { return hub; };
                    WhisperInstaller.VerifyForSelfTest = delegate { return "the stand-in was not run"; };
                    var progress = new List<string>();
                    // On a pool thread, with a bound: no caller's synchronization context can hold a continuation, and a
                    // setup that never ends fails this leg instead of the whole self-test.
                    Task<WhisperInstaller.InstallResult> running = Task.Run(() => WhisperInstaller.InstallAsync(root, Model,
                        delegate(string line) { lock (progress) progress.Add(line); }, CancellationToken.None, knownExe));
                    if (!running.Wait(TimeSpan.FromSeconds(90))) return "setup did not finish within 90 s";
                    WhisperInstaller.InstallResult result = running.Result;
                    bool modelKept = System.IO.File.Exists(System.IO.Path.Combine(root, "models", Model));
                    var left = new List<string>();
                    foreach (string file in System.IO.Directory.GetFiles(System.IO.Path.Combine(root, "models")))
                        left.Add(System.IO.Path.GetFileName(file));
                    left.Sort(StringComparer.Ordinal);
                    lock (progress)
                        return "progress [" + string.Join(" | ", progress.FindAll(l => l.StartsWith("verifying", StringComparison.Ordinal) ||
                                   l.StartsWith("not verified", StringComparison.Ordinal))) + "] model " + (modelKept ? "kept" : "gone") +
                               " result <" + (result.Message ?? "") + "> files {" + string.Join(",", left) + "}";
                }
                finally
                {
                    WhisperInstaller.HandlerForSelfTest = saved;
                    WhisperInstaller.VerifyForSelfTest = savedVerify;
                    try { System.IO.Directory.Delete(root, true); } catch { }
                }
            };

            string matched = install(new WhisperHub { ModelHeader = "\"" + zerosSha + "\"", ModelLength = length }, true, null);
            check("whisper digest: a model matching the SHA-256 Hugging Face published in its response is verified and kept (" + matched + ")",
                matched.StartsWith("progress [verifying " + Model + " against the SHA-256 Hugging Face published...] model kept", StringComparison.Ordinal) &&
                !matched.Contains("Not verified"));
            string differs = install(new WhisperHub { ModelHeader = "\"" + otherSha + "\"", ModelLength = length }, true, null);
            check("whisper digest: a model that does not match the published SHA-256 is deleted and the setup says why (" + differs + ")",
                differs.Contains("model gone result <The " + Model + " download does not match the SHA-256 Hugging Face published for it; it was deleted.>"));
            // ---- lane bl/d round-2 rework (Codex bdd89f78, point 5) ----
            check("whisper digest: the download is hashed BEFORE it gets the model's name, so a mismatch leaves no model and no part file, and a " +
                  "verified one leaves its record (" + matched + " / " + differs + ")",
                differs.EndsWith("files {}", StringComparison.Ordinal) &&
                matched.EndsWith("files {" + Model + "," + Model + ".verified}", StringComparison.Ordinal));
            Func<string, bool> savedDelete = WhisperInstaller.DeleteForSelfTest;
            string undeleted;
            try
            {
                WhisperInstaller.DeleteForSelfTest = delegate { return false; };
                undeleted = install(new WhisperHub { ModelHeader = "\"" + otherSha + "\"", ModelLength = length }, true, null);
            }
            finally { WhisperInstaller.DeleteForSelfTest = savedDelete; }
            check("whisper digest: a mismatched download that could not be deleted is never said to be deleted, and keeps a name nothing uses (" +
                  undeleted + ")",
                undeleted.Contains("download does not match the SHA-256 Hugging Face published for it; it could not be deleted and stays at ") &&
                undeleted.Contains(Model + ".part, under a name nothing uses.>") && !undeleted.Contains("it was deleted"));
            string unpublished = install(new WhisperHub { ModelLength = length }, true, null);
            check("whisper digest: a model with no published SHA-256 is kept and said to be not verified, in the progress and the result (" +
                  unpublished + ")",
                unpublished.StartsWith("progress [not verified: no digest published for " + Model + "] model kept", StringComparison.Ordinal) &&
                unpublished.Contains(" Not verified: no digest published for " + Model + ".>"));
            string invalid = install(new WhisperHub { ModelHeader = "\"" + new string('b', 40) + "\"", ModelLength = length }, true, null);
            check("whisper digest: a published digest that is not a SHA-256 is told apart from none (" + invalid + ")",
                invalid.StartsWith("progress [not verified: the digest published for " + Model + " is not a SHA-256] model kept", StringComparison.Ordinal) &&
                invalid.Contains(" Not verified: the digest published for " + Model + " is not a SHA-256.>"));
            string fellThrough = install(new WhisperHub { ModelHeader = "\"" + new string('b', 40) + "\"", ModelETag = "\"" + zerosSha + "\"",
                ModelLength = length }, true, null);
            check("whisper digest: an X-Linked-Etag that is not a SHA-256 falls through to the ETag, which verifies the model (" + fellThrough + ")",
                fellThrough.StartsWith("progress [verifying " + Model + " against the SHA-256 Hugging Face published...] model kept", StringComparison.Ordinal) &&
                !fellThrough.Contains("Not verified"));
            string cached = install(new WhisperHub { ModelLength = length }, true, Model);
            string cachedVerified = install(new WhisperHub { ModelLength = length }, true, Model + "+record");
            check("whisper digest: a model already here with no record of a verified download is said to be not verified; one with a record " +
                  "is not (" + cached + " / " + cachedVerified + ")",
                cached.StartsWith("progress [not verified: " + Model + " was already here, with no record of a verified download] model kept",
                    StringComparison.Ordinal) &&
                cached.Contains(" Not verified: " + Model + " was already here, with no record of a verified download.>") &&
                cachedVerified.StartsWith("progress [] model kept", StringComparison.Ordinal) && !cachedVerified.Contains("Not verified"));
            // ---- round 3 (Codex ff5c1ae9, point 5) ---- the record is checked against the bytes, not only their length.
            string cachedStale = install(new WhisperHub { ModelLength = length }, true, Model + "+stale");
            check("whisper digest: a model already here whose record names other bytes of the same length is said to be not verified (" +
                  cachedStale + ")",
                cachedStale.StartsWith("progress [not verified: " + Model + " was already here, with no record of a verified download] model kept",
                    StringComparison.Ordinal));

            byte[] zip;
            using (var buffer = new System.IO.MemoryStream())
            {
                using (var archive = new System.IO.Compression.ZipArchive(buffer, System.IO.Compression.ZipArchiveMode.Create, true))
                using (var entry = new System.IO.StreamWriter(archive.CreateEntry("whisper-cli.exe").Open()))
                    entry.Write("not a program");
                zip = buffer.ToArray();
            }
            string zipInvalid = install(new WhisperHub { Zip = zip, ZipDigest = "sha256:" + new string('c', 40), ModelLength = length }, false,
                Model + "+record");
            check("whisper digest: a release zip whose published digest is not a SHA-256 says so, not that none was published (" + zipInvalid + ")",
                zipInvalid.StartsWith("progress [not verified: the digest published for whisper-bin-x64.zip is not a SHA-256]", StringComparison.Ordinal) &&
                zipInvalid.Contains(" Not verified: the digest published for whisper-bin-x64.zip is not a SHA-256.>"));
            string zipNoDigest = install(new WhisperHub { Zip = zip, ZipDigest = null, ModelLength = length }, false, Model + "+record");
            check("whisper digest: a release zip with no published digest is said to be not verified, in the progress and the result (" +
                  zipNoDigest + ")",
                zipNoDigest.StartsWith("progress [not verified: no digest published for whisper-bin-x64.zip]", StringComparison.Ordinal) &&
                zipNoDigest.Contains(" Not verified: no digest published for whisper-bin-x64.zip.>"));
        }

        /// <summary>An HttpMessageHandler that answers 200 with <paramref name="body"/> as the content and
        /// the given length in the headers, so the download's progress arithmetic runs.</summary>
        private sealed class ScriptedHandler : System.Net.Http.HttpMessageHandler
        {
            private readonly System.IO.Stream _body;
            private readonly long _length;
            internal ScriptedHandler(System.IO.Stream body, long length) { _body = body; _length = length; }
            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
                System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var response = new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new System.Net.Http.StreamContent(_body),
                };
                response.Content.Headers.ContentLength = _length;
                return Task.FromResult(response);
            }
        }

        /// <summary>
        /// A response body that delivers its first <c>firstChunk</c> bytes and then blocks every read until
        /// the read's token is cancelled; with firstChunk equal to the payload length it delivers everything
        /// and ends. Stalled is set when the blocking read begins, which is after the caller has written the
        /// first chunk to its .part.
        /// </summary>
        private sealed class StallingBody : System.IO.Stream
        {
            private readonly byte[] _payload;
            private readonly int _firstChunk;
            private int _position;
            internal readonly ManualResetEventSlim Stalled = new ManualResetEventSlim(false);

            internal StallingBody(byte[] payload, int firstChunk) { _payload = payload; _firstChunk = firstChunk; }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                if (_position < _firstChunk)
                {
                    int n = Math.Min(count, _firstChunk - _position);
                    Array.Copy(_payload, _position, buffer, offset, n);
                    _position += n;
                    return n;
                }
                if (_position >= _payload.Length) return 0;
                Stalled.Set();
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                return 0;
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                // The download reads asynchronously; a synchronous read of the stalled half would hang the
                // suite, so it fails loudly instead.
                if (_position >= _firstChunk && _position < _payload.Length)
                    throw new NotSupportedException("the stalling half is only readable asynchronously");
                return ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();
            }

            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { return _position; } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long offset, System.IO.SeekOrigin origin) { throw new NotSupportedException(); }
            public override void SetLength(long value) { throw new NotSupportedException(); }
            public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }
        }

        /// <summary>An HttpMessageHandler that accepts the request and never answers: a black-holed proxy.</summary>
        private sealed class StalledHandler : System.Net.Http.HttpMessageHandler
        {
            protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(
                System.Net.Http.HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var stalled = new TaskCompletionSource<System.Net.Http.HttpResponseMessage>();
                cancellationToken.Register(delegate { stalled.TrySetCanceled(cancellationToken); });
                return stalled.Task;
            }
        }
    }
}

namespace DesktopAICompanion.CodingAgent
{
    /// <summary>What the shared coding-agent runner's sentences call this module and the row where its user picks the
    /// summary's engine (lane feature/codex-config-refusal, remembrance 2.3.6; the declaration in shared/CodingAgentCli
    /// says why it is a partial class): Info.Name above, and the label of the "Summary runs on" radio.
    /// SelfCheckLayout holds both to those, beside its card-condition check, so a renamed module or radio is seen.</summary>
    internal static partial class CodingAgentModuleWords
    {
        internal const string Module = "Remembrance";
        internal const string EngineRow = "Summary runs on";
    }
}
