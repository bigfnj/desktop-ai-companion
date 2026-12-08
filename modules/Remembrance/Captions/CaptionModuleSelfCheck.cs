using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.CodingAgent;
using DesktopAICompanion.MeetingApps;
using DesktopAICompanion.Modules;

using DesktopAICompanion.RemembranceModule.CaptionReader;

namespace DesktopAICompanion.RemembranceModule
{
    /// <summary>
    /// Live captions through the module itself (N-remembrance-captions-01, lane bl/f): its start, tick, switch and stop
    /// paths, on fake audio devices, a fake microphone record that says Teams is in a call, a stood-in clock and a scripted
    /// caption source. Every caption here is synthetic, and one carries a marker that must never reach the log.
    /// </summary>
    public sealed partial class RemembranceModule
    {
        /// <summary>A scripted caption source: each read takes the next answer (the last one repeats), counts itself, and
        /// can be held open to stand for a read Teams does not answer.</summary>
        internal sealed class FakeCaptionSource : ICaptionSource
        {
            private readonly object _lock = new object();
            private readonly Queue<CaptionRead> _script = new Queue<CaptionRead>();
            private CaptionRead _last = CaptionRead.NoClient();
            private int _reads;
            public volatile ManualResetEventSlim Hold;
            public readonly ManualResetEventSlim Entered = new ManualResetEventSlim(false);

            public int Reads { get { return Volatile.Read(ref _reads); } }

            public FakeCaptionSource Then(params CaptionRead[] reads)
            {
                lock (_lock) foreach (CaptionRead r in reads) _script.Enqueue(r);
                return this;
            }

            public CaptionRead Read()
            {
                Interlocked.Increment(ref _reads);
                Entered.Set();
                ManualResetEventSlim hold = Hold;
                if (hold != null) hold.Wait(TimeSpan.FromSeconds(30));
                lock (_lock)
                {
                    if (_script.Count > 0) _last = _script.Dequeue();
                    return _last;
                }
            }
        }

        private const string CaptionMarker = "zq7-synthetic-caption-marker";

        private static CaptionRead Lines(params string[] speakerThenText)
        {
            var lines = new List<CaptionLine>();
            for (int i = 0; i + 1 < speakerThenText.Length; i += 2) lines.Add(new CaptionLine("", speakerThenText[i], speakerThenText[i + 1]));
            return CaptionRead.Showing(lines, "fake");
        }

        // Drive the real tick and recording-stop caption paths without initializing a recorder or starting a UI timer.
        internal static void SelfCheckCaptionGapReasons(Action<string, bool> check)
        {
            string scratch = Directory.CreateTempSubdirectory("remembrance-gap-").FullName;
            try
            {
                var layout = CaptionRead.Unreadable(CaptionRead.LayoutWhy, "");
                var ambiguous = CaptionRead.Unreadable(CaptionRead.AmbiguousWhy, "");
                var source = new FakeCaptionSource().Then(layout, layout, layout, ambiguous, ambiguous, ambiguous);
                TimeSpan clock = TimeSpan.Zero;
                var paths = new CapturePaths { Captions = Path.Combine(scratch, "recording.captions.txt"), StartedAt = DateTimeOffset.UnixEpoch };
                var session = new CaptionSession { Paths = paths, Elapsed = () => clock };
                var module = new RemembranceModule
                {
                    _host = new QuestionsHost(), _pane = new OptionsPane(), _captions = session,
                    CaptionSourceForDiagnostics = source, CaptionClockForDiagnostics = session.Elapsed,
                    CaptionRunForDiagnostics = read => { read(); return Task.CompletedTask; }
                };
                void Tick(int second)
                {
                    clock = TimeSpan.FromSeconds(second);
                    module.CaptionTick().GetAwaiter().GetResult();
                }

                Tick(1);
                Tick(2);
                Tick(3);
                int refreshes = 0;
                void OnRefresh() => refreshes++;
                module._pane.InfoChanged += OnRefresh;
                Tick(4);
                int changeRefreshes = refreshes;
                TimeSpan sinceAfterReasonChange = session.Log.StateSince;
                int gaps = session.Log.GapCount, version = session.Log.Version;
                Tick(5);
                Tick(6);
                module._pane.InfoChanged -= OnRefresh;
                bool repeatsUnchanged = gaps > 0 && session.Log.GapCount == gaps && session.Log.Version == version;
                clock = TimeSpan.FromSeconds(7);
                module.FinishCaptions(module.FreezeCaptions(), null);
                string[] saved = File.ReadAllLines(paths.Captions);

                // Check reason coverage separately from coalescing. Adjacent fragments with the right cause still
                // cover the right times; the identical-reads assertion below detects the extra boundaries.
                bool Covers(string why, int first, int last)
                {
                    string suffix = "] Gap: " + why + ".";
                    string cursor = CaptionLog.Stamp(TimeSpan.FromSeconds(first));
                    foreach (string line in saved.Where(line => line.EndsWith(suffix, StringComparison.Ordinal)))
                    {
                        string prefix = "[" + cursor + " to ";
                        if (!line.StartsWith(prefix, StringComparison.Ordinal)) return false;
                        cursor = line.Substring(prefix.Length, line.Length - prefix.Length - suffix.Length);
                    }
                    return cursor == CaptionLog.Stamp(TimeSpan.FromSeconds(last));
                }

                string layoutReason = CaptionLog.GapReason(CaptionState.NotReadable, CaptionRead.LayoutWhy);
                string ambiguousReason = CaptionLog.GapReason(CaptionState.NotReadable, CaptionRead.AmbiguousWhy);
                check("captions: CAPTION_GAP_REASON_SPANS", source.Reads == 6 && Covers(layoutReason, 1, 4) && Covers(ambiguousReason, 4, 7) &&
                    saved.Any(line => line.EndsWith("Reading ended when the recording stopped, at 00:00:07.", StringComparison.Ordinal)));
                check("captions: CAPTION_GAP_REASON_REFRESH", changeRefreshes == 1 && refreshes == 1);
                check("captions: CAPTION_GAP_IDENTICAL_READS", repeatsUnchanged);

                // The third observation confirms the gap. Its history starts with the first observed cause,
                // including a cause that already ended while the confirmation was pending.
                var pending = new CaptionLog();
                pending.Apply(layout, TimeSpan.FromSeconds(1), true);
                pending.Apply(ambiguous, TimeSpan.FromSeconds(2), true);
                pending.Apply(ambiguous, TimeSpan.FromSeconds(3), true);
                var history = pending.Entries;
                check("captions: CAPTION_GAP_PENDING_REASONS", history.Count == 2 &&
                    history[0].Kind == CaptionLog.EntryKind.Gap && history[1].Kind == CaptionLog.EntryKind.Gap &&
                    history[0].At == TimeSpan.FromSeconds(1) && history[0].Until == TimeSpan.FromSeconds(2) && history[0].Why == CaptionRead.LayoutWhy &&
                    history[1].At == TimeSpan.FromSeconds(2) && history[1].Until == null && history[1].Why == CaptionRead.AmbiguousWhy);

                // Both cause changes keep the start of the unreadable state. A readable answer begins a new state.
                TimeSpan sinceAfterConfirmation = pending.StateSince;
                pending.Apply(Lines(), TimeSpan.FromSeconds(5), true);
                check("captions: CAPTION_GAP_STATE_SINCE", sinceAfterReasonChange == TimeSpan.FromSeconds(1) &&
                    sinceAfterConfirmation == TimeSpan.FromSeconds(1) && pending.State == CaptionState.Reading &&
                    pending.StateSince == TimeSpan.FromSeconds(5));
            }
            finally { Directory.Delete(scratch, true); }
        }

        internal static void SelfCheckCaptionsInModule(Action<string, bool> check)
        {
            string scratch = Path.Combine(Path.GetTempPath(), "dp-remembrance-captions-module-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            Func<string, string, string> savedWrite = WriteCaptionsText;
            var originalSummary = Summarize;
            var originalTranscribe = TranscribeWav;
            var originalModels = ListModels;
            CodingAgentCli routeRunner = null;
            FakeCloudProvider routeProvider = null;
            using var routeStorage = new DesktopAICompanion.ModuleKit.Testing.TempModuleStorage(Id);
            TimeSpan clock = TimeSpan.Zero;
            var hosts = new List<QuestionsHost>();
            Func<Func<bool>, bool> pumpUntil = delegate(Func<bool> condition)
            {
                return SpinWait.SpinUntil(delegate { ui.Drain(); return condition(); }, TimeSpan.FromSeconds(20));
            };
            Func<bool, ICaptionSource, string, RemembranceModule> start = delegate(bool on, ICaptionSource source, string name)
            {
                var host = new QuestionsHost();
                if (routeProvider != null) host.UseStorage(Id, routeStorage);
                hosts.Add(host);
                DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings s = host.SettingsFor(Id);
                s.Set("storageLocation", Path.Combine(scratch, name));
                s.Set("summaryModelsCache", "alpha:1b");
                s.Set("whisperExe", @"c:\seeded\whisper-cli.exe");
                if (on) s.Set(CaptionsOnKey, "true");
                var store = new FakeConsentStore();
                store.Add(MeetingAppMicrophoneSelfCheck.TeamsPackaged, true, DateTimeOffset.UtcNow.AddMinutes(-5), null);
                var module = new RemembranceModule();
                module.CliForDiagnostics = routeRunner;
                module.CloudHandlerForDiagnostics = routeProvider;
                module.MicForDiagnostics = new MeetingAppMicrophone(store);
                module.CaptionSourceForDiagnostics = source;
                module.CaptionClockForDiagnostics = delegate { return clock; };
                module.Init(host);
                return module;
            };
            Action<RemembranceModule, int> tickAt = delegate(RemembranceModule module, int seconds)
            {
                clock = TimeSpan.FromSeconds(seconds);
                Task read = module.CaptionTickForSelfTest();
                if (read != null) read.Wait(TimeSpan.FromSeconds(20));
                ui.Drain();
            };
            Func<RemembranceModule, bool> stop = delegate(RemembranceModule module)
            {
                module.StopRecordingForSelfTest();
                return pumpUntil(delegate { return !module.IsRecordingForSelfTest && module.PendingSavesForSelfTest.All(t => t.IsCompleted); });
            };
            Func<RemembranceModule, IReadOnlyDictionary<string, string>> load = delegate(RemembranceModule module)
            {
                return module._pane != null ? module._pane.Load() : null;
            };
            Func<RemembranceModule, bool, bool> setSwitch = delegate(RemembranceModule module, bool on)
            {
                var values = new Dictionary<string, string>(load(module), StringComparer.Ordinal);
                values[CaptionsOnKey] = on ? "true" : "false";
                return module._pane.Save(values);
            };
            try
            {
                SelfCheckCaptionGapReasons(check);
                SynchronizationContext.SetSynchronizationContext(ui);
                Directory.CreateDirectory(scratch);
                byte[] silence100ms = new byte[3200];
                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    devices.SystemPacket = delegate { return silence100ms; };
                    devices.MicPacket = delegate { return silence100ms; };
                    devices.BurstPackets = 10;

                    // Capture and stop through the normal module entry points. Inspect the actual request at each transport.
                    using (var cliScratch = new FakeCliScratch())
                    {
                        string localInput = null;
                        Summarize = (endpoint, model, name, input, prompt, report, token) =>
                        {
                            localInput = input;
                            return Task.FromResult(new OllamaSummarizer.SummaryResult { Ok = true, Text = "Fixture summary" });
                        };
                        ListModels = (endpoint, token) => Task.FromResult((IReadOnlyList<string>)new[] { "alpha:1b" });
                        foreach (string route in new[] { "local", "claude", "codex", "cloud" })
                        {
                            var process = new FakeCliProcess { Respond = FakeCliProcess.Answering("Fixture summary") };
                            routeRunner = cliScratch.NewRunner(process, new List<string>());
                            routeProvider = new FakeCloudProvider();
                            clock = TimeSpan.Zero;
                            string words = "speaker fixture " + route;
                            var module = start(true, new FakeCaptionSource().Then(Lines("Avery", words)), "route-" + route);
                            try
                            {
                                var settings = hosts.Last().SettingsFor(Id);
                                settings.Set("summaryOn", "true");
                                settings.Set(SummaryRoute.SettingKey, route);
                                settings.Set("summaryModel", "alpha:1b");
                                if (route == "cloud")
                                {
                                    settings.Set("cloudProvider", "custom");
                                    settings.Set("cloudEndpoint", "https://captions.example.invalid/v1");
                                    settings.Set("cloudModel", "gpt-test-small");
                                    if (!module._cloudKeys.TrySet("synthetic-caption-key", "https://captions.example.invalid", out string error))
                                        throw new InvalidOperationException(error);
                                }
                                module.StartRecordingForSelfTest();
                                CapturePaths paths = module.LastCaptureForSelfTest;
                                tickAt(module, 1);
                                stop(module);
                                bool finished = pumpUntil(() => module._stopsInFlight == 0);
                                string savedText = File.Exists(paths.Transcript) ? File.ReadAllText(paths.Transcript) : "";
                                string input = localInput;
                                string expected = savedText;
                                if (route != "local")
                                {
                                    expected = OllamaSummarizer.BuildSingleShotPrompt(paths.BaseName, savedText);
                                    if (route == "cloud")
                                    {
                                        string[] request = routeProvider.LastChat();
                                        input = request == null ? "" : (string)System.Text.Json.Nodes.JsonNode.Parse(request[3])["messages"][1]["content"];
                                    }
                                    else input = PromptOf(process.Calls.FindLast(call => call.IsModelCall && call.IsCodex == (route == "codex")));
                                }
                                string sends = route == "local" ? "ollamaSends" : route == "cloud" ? "cloudSends"
                                    : route == "claude" ? "cliSendsClaude" : "cliSendsCodex";
                                check("captions transcript: " + route + " receives the saved speaker transcript and discloses names",
                                    finished && File.Exists(paths.Summary) && savedText.Contains("Avery: " + words) &&
                                    (route == "local" ? input == expected : (input ?? "").TrimEnd() == expected.TrimEnd()) &&
                                    load(module)[sends].Contains(SummaryRoute.SpeakerDisclosure));
                            }
                            finally { module.Shutdown(); }
                        }
                        routeRunner = null;
                        routeProvider = null;
                    }
                    Summarize = originalSummary;
                    ListModels = originalModels;

                    foreach (var reading in new[] { CaptionRead.NoneShowing(), CaptionRead.NoClient() })
                    {
                        string originalWav = null;
                        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(" recorder-only \r\n  fixture\r\n");
                        TranscribeWav = (string wav, string path, string exe, string model, string title,
                            IReadOnlyList<string> people, DateTimeOffset? date, out bool did) =>
                        {
                            originalWav = wav;
                            File.WriteAllBytes(path, bytes);
                            did = true;
                            return System.Text.Encoding.UTF8.GetString(bytes);
                        };
                        clock = TimeSpan.Zero;
                        var module = start(true, new FakeCaptionSource().Then(reading), "recorder-" + reading.Kind);
                        try
                        {
                            module.StartRecordingForSelfTest();
                            var paths = module.LastCaptureForSelfTest;
                            tickAt(module, 1);
                            stop(module);
                            bool finished = pumpUntil(() => module._stopsInFlight == 0);
                            check("captions transcript: " + reading.Kind + " passes the original WAV through and preserves every recorder-only byte",
                                finished && originalWav == paths.Audio && File.Exists(paths.Transcript) && File.ReadAllBytes(paths.Transcript).SequenceEqual(bytes));
                        }
                        finally { module.Shutdown(); }
                    }
                    TranscribeWav = originalTranscribe;

                    // Use the shipped reader for its actual layout state and a real reader with a fixture profile list
                    // for the other. Both paths go through the pane's Load and Save before any recording.
                    foreach (bool hasLayout in new[] { false, true })
                    {
                        ICaptionSource source = null;
                        if (hasLayout != (TeamsCaptionSource.Profiles.Length > 0))
                        {
                            var profiles = hasLayout ? new[] { SyntheticCaptionsWindow.Profile() } : Array.Empty<TeamsCaptionSource.Profile>();
                            source = new TeamsCaptionSource(() => throw new InvalidOperationException("An idle pane read a window."), profiles, TimeSpan.Zero);
                        }
                        RemembranceModule module = start(false, source, hasLayout ? "layout-ready" : "layout-missing");
                        try
                        {
                            string off = load(module)[CaptionsRowId];
                            bool switched = setSwitch(module, true);
                            string on = load(module)[CaptionsRowId];
                            string unavailable = "This version cannot read live Teams captions yet. Recordings use your usual transcription settings.";
                            if (hasLayout)
                                check("captions in the module: a supported layout keeps the ready wording in both idle switch states",
                                    switched && off == CaptionsOffLine && on == CaptionsOnLine && on.Contains("speaker names"));
                            else
                                check("captions in the module: a missing layout is explained in both idle switch states",
                                    switched && off == "Off. " + unavailable && on == "On. " + unavailable +
                                    " When Teams captions are used, the transcript sent for summary includes speaker names.");
                        }
                        finally { module.Shutdown(); }
                    }

                    // ---- off by default: nothing is read and no file is written ----
                    {
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "never read " + CaptionMarker));
                        RemembranceModule module = start(false, fake, "off");
                        IReadOnlyDictionary<string, string> shown = load(module);
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths paths = module.LastCaptureForSelfTest;
                        Task tick = module.CaptionTickForSelfTest();
                        string status = module.StatusLineForSelfTest();
                        bool stopped = stop(module);
                        var wrong = new List<string>();
                        if (shown == null || shown[CaptionsOnKey] != "false") wrong.Add("the switch shows on");
                        if (shown == null || shown[CaptionsRowId] != CaptionsOffLine) wrong.Add("the row is not the off line");
                        if (tick != null || fake.Reads != 0 || module.CaptionTimerRunningForSelfTest) wrong.Add(fake.Reads + " read(s)");
                        if (status.Contains("captions:")) wrong.Add("the Status line names captions");
                        if (!stopped || paths == null || File.Exists(paths.Captions)) wrong.Add("a captions file was written");
                        check("captions in the module: off by default, a recording makes no read and writes no captions file" +
                              (wrong.Count > 0 ? ": " + string.Join(", ", wrong) : ""), wrong.Count == 0);
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- on: read once a second, a gap, the stop writes the file ----
                    {
                        var fake = new FakeCaptionSource().Then(
                            Lines("Avery", "alpha " + CaptionMarker),
                            Lines("Avery", "alpha " + CaptionMarker + " grows", "Blake", "beta line"),
                            CaptionRead.NoneShowing(), CaptionRead.NoneShowing(),
                            Lines("Avery", "alpha " + CaptionMarker + " grows", "Blake", "beta line", "Casey", "gamma line"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "on");
                        QuestionsHost host = hosts[hosts.Count - 1];
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths paths = module.LastCaptureForSelfTest;
                        bool timer = module.CaptionTimerRunningForSelfTest;
                        tickAt(module, 1);
                        bool firstWrite = paths != null && File.Exists(paths.Captions);
                        tickAt(module, 2);
                        string status = module.StatusLineForSelfTest();
                        string row = load(module)[CaptionsRowId];
                        check("captions in the module: on, a recording reads once a second and says so on the Status line and the Captions row: " + row,
                            timer && fake.Reads == 2 && firstWrite && status.Contains("  |  captions: reading Teams (2 lines)") &&
                            row == "Reading Teams captions: 2 lines so far.");
                        tickAt(module, 3);
                        tickAt(module, 4);
                        string closed = load(module)[CaptionsRowId];
                        check("captions in the module: a closed captions pane shows as not showing, with the time it closed",
                            closed.StartsWith("Remembrance has found no captions in Teams since ", StringComparison.Ordinal) &&
                            module.StatusLineForSelfTest().Contains("  |  captions: none found in Teams"));
                        tickAt(module, 6);
                        clock = TimeSpan.FromSeconds(8);
                        bool stopped = stop(module);
                        string file = stopped && File.Exists(paths.Captions) ? File.ReadAllText(paths.Captions) : "";
                        check("captions in the module: the stop writes the captions beside the transcript, lines, gap and end",
                            file.StartsWith("Recording (live captions)", StringComparison.Ordinal) &&
                            file.Contains("] Avery: alpha " + CaptionMarker + " grows") && file.Contains("] Blake: beta line") &&
                            file.Contains("] Casey: gamma line") && file.Contains("[00:00:03 to 00:00:06] Gap: no captions could be found in Teams.") &&
                            file.Contains("3 lines read, 1 gap. Reading ended when the recording stopped, at 00:00:08.") &&
                            !File.Exists(paths.Captions + PartialSuffix));
                        string after = load(module)[CaptionsRowId];
                        // stop() waits for the WAV save. The worker still replaces the baseline transcript with its
                        // final gap text after that save, so wait for it before opening or clearing the file.
                        if (!pumpUntil(() => Volatile.Read(ref module._stopsInFlight) == 0))
                            throw new TimeoutException("The recording stop did not finish publishing its transcript.");
                        string transcript = File.Exists(paths.Transcript) ? File.ReadAllText(paths.Transcript) : "";
                        check("captions transcript: the recording's saved transcript contains corrected Teams lines and speaker names without Whisper",
                            transcript.Contains("Avery: alpha " + CaptionMarker + " grows") &&
                            transcript.Contains("Blake: beta line") && transcript.Contains("Casey: gamma line") &&
                            !Transcriber.IsPendingStub(transcript) && !transcript.Contains("Awaiting recording text."));
                        host.PickedFiles = new List<string> { paths.Audio };
                        var manualSettings = new Dictionary<string, string>(load(module));
                        // These two files only satisfy the setup check. This fixture's mixed WAV is silent.
                        manualSettings["whisperExe"] = paths.Audio;
                        manualSettings["whisperModel"] = paths.Audio;
                        File.WriteAllText(paths.Transcript, "");
                        string queued = module.TranscribeExisting(manualSettings);
                        bool rebuilt = pumpUntil(() => BusyNow(host) == "" && File.ReadAllText(paths.Transcript).Contains("Casey: gamma line"));
                        check("captions transcript: Transcribe a WAV rebuilds the speaker transcript from saved captions",
                            queued.StartsWith("Transcribing ", StringComparison.Ordinal) && rebuilt && File.Exists(paths.Captions));
                        check("captions in the module: after the stop the Captions row says what was saved, and where",
                            after == CaptionsOnLine + " Last recording: 3 lines saved, 1 gap, in \"recording.captions.txt\".");
                        List<string> logged = host.LoggedLines;
                        check("captions in the module: the log says reading started, the outcomes and the counts, and never a caption",
                            logged.Any(l => l.Contains("captions: reading started")) && logged.Any(l => l.Contains("captions: reading (profile fake)")) &&
                            logged.Any(l => l.Contains("captions: none found in Teams")) && logged.Any(l => l.Contains("captions: saved 3 lines, 1 gap")) &&
                            !logged.Any(l => l.Contains(CaptionMarker) || l.Contains("beta line")));
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- turned off during a recording, then on again ----
                    {
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "before the switch"), Lines("Avery", "before the switch", "Blake", "after it"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "switch");
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths paths = module.LastCaptureForSelfTest;
                        tickAt(module, 1);
                        clock = TimeSpan.FromSeconds(5);
                        bool savedOff = setSwitch(module, false);
                        int readsAtOff = fake.Reads;
                        Task none = module.CaptionTickForSelfTest();
                        string offFile = File.Exists(paths.Captions) ? File.ReadAllText(paths.Captions) : "";
                        check("captions in the module: switched off during a recording, reading stops at once and the file says so",
                            savedOff && none == null && fake.Reads == readsAtOff && !module.CaptionTimerRunningForSelfTest &&
                            offFile.Contains("[00:00:05] Reading captions was turned off here.") &&
                            load(module)[CaptionsRowId].StartsWith("Turned off during this recording", StringComparison.Ordinal));
                        clock = TimeSpan.FromSeconds(9);
                        bool savedOn = setSwitch(module, true);
                        tickAt(module, 10);
                        clock = TimeSpan.FromSeconds(12);
                        stop(module);
                        string onFile = File.Exists(paths.Captions) ? File.ReadAllText(paths.Captions) : "";
                        check("captions in the module: switched on again, reading goes on in the same file after a marker",
                            savedOn && fake.Reads == readsAtOff + 1 && onFile.Contains("[00:00:10] Reading captions was turned on again here;") &&
                            onFile.Contains("] Blake: after it"));
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- a read that started before the switch went off, landing after it came back on, is dropped ----
                    {
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "first"),
                            Lines("Avery", "first", "Blake", "held across the switch"),
                            Lines("Avery", "first", "Casey", "after the switch"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "across");
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths paths = module.LastCaptureForSelfTest;
                        tickAt(module, 1);
                        var hold = new ManualResetEventSlim(false);
                        fake.Hold = hold;
                        fake.Entered.Reset();
                        clock = TimeSpan.FromSeconds(2);
                        Task held = module.CaptionTickForSelfTest();
                        bool entered = fake.Entered.Wait(TimeSpan.FromSeconds(20));
                        clock = TimeSpan.FromSeconds(3);
                        setSwitch(module, false);
                        clock = TimeSpan.FromSeconds(4);
                        setSwitch(module, true);
                        fake.Hold = null;
                        hold.Set();
                        if (held != null) held.Wait(TimeSpan.FromSeconds(20));
                        ui.Drain();
                        tickAt(module, 5);
                        clock = TimeSpan.FromSeconds(6);
                        stop(module);
                        string file = File.Exists(paths.Captions) ? File.ReadAllText(paths.Captions) : "";
                        check("captions in the module: a read started before the switch went off and landing after it came back on is dropped",
                            entered && !file.Contains("held across the switch") && file.Contains("] Casey: after the switch"));
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- turned on during a recording that started without captions ----
                    {
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "already talking"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(false, fake, "late");
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths paths = module.LastCaptureForSelfTest;
                        clock = TimeSpan.FromSeconds(30);
                        bool saved = setSwitch(module, true);
                        tickAt(module, 31);
                        clock = TimeSpan.FromSeconds(33);
                        stop(module);
                        string file = File.Exists(paths.Captions) ? File.ReadAllText(paths.Captions) : "";
                        check("captions in the module: switched on mid-recording, reading starts then, at the recording's time",
                            saved && fake.Reads == 1 && file.Contains("[00:00:31] Already on screen when reading began") &&
                            file.Contains("[00:00:31] Avery: already talking"));
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- a read still running at the stop is dropped; one running past its bound is "not answering" ----
                    {
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "on time"), Lines("Avery", "on time", "Blake", "late line"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "stall");
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths paths = module.LastCaptureForSelfTest;
                        tickAt(module, 1);
                        var hold = new ManualResetEventSlim(false);
                        fake.Hold = hold;
                        fake.Entered.Reset();
                        clock = TimeSpan.FromSeconds(2);
                        Task held = module.CaptionTickForSelfTest();
                        bool entered = fake.Entered.Wait(TimeSpan.FromSeconds(20));
                        clock = TimeSpan.FromSeconds(5);
                        Task second = module.CaptionTickForSelfTest();
                        bool notYet = load(module)[CaptionsRowId] == "Reading Teams captions: 1 line so far.";
                        clock = TimeSpan.FromSeconds(13);
                        module.CaptionTickForSelfTest();
                        ui.Drain();
                        string stalled = load(module)[CaptionsRowId];
                        check("captions in the module: a read still running after 10 s is Teams not answering, and no second read starts beside it: " + stalled,
                            entered && second == null && notYet && fake.Reads == 2 &&
                            stalled == NotReadableSentence(CaptionRead.StalledWhy) + " The recording goes on.");
                        clock = TimeSpan.FromSeconds(15);
                        stop(module);
                        hold.Set();
                        if (held != null) held.Wait(TimeSpan.FromSeconds(20));
                        fake.Hold = null;
                        string file = File.Exists(paths.Captions) ? File.ReadAllText(paths.Captions) : "";
                        check("captions in the module: a read that comes back after the stop is dropped, never written",
                            file.Contains("] Avery: on time") && !file.Contains("late line") &&
                            file.Contains("Gap: Remembrance could not read Teams' captions (Teams did not answer)."));
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- not readable: said once, aloud; the log names the cause, not the captions ----
                    {
                        var fake = new FakeCaptionSource().Then(CaptionRead.Unreadable(CaptionRead.LayoutWhy, "fake"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "unreadable");
                        QuestionsHost host = hosts[hosts.Count - 1];
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        for (int i = 1; i <= 5; i++) tickAt(module, i);
                        int spoken = host.BroadcastLines.Count(l => l == CaptionsCantBeReadSpoken);
                        check("captions in the module: captions that cannot be read are said once, on the row, the Status line and aloud: " + spoken + " spoken",
                            spoken == 1 && load(module)[CaptionsRowId].StartsWith(NotReadableSentence(CaptionRead.LayoutWhy), StringComparison.Ordinal) &&
                            module.StatusLineForSelfTest().Contains("  |  ⚠ captions: not in a layout Remembrance knows") &&
                            host.LoggedLines.Any(l => l.Contains("captions: not readable (layout)")));
                        stop(module);
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- ambiguous (marathon-1201): more than one place looked like captions, none read; said as that ----
                    {
                        var fake = new FakeCaptionSource().Then(CaptionRead.Unreadable(CaptionRead.AmbiguousWhy, ""));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "ambiguous");
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths paths = module.LastCaptureForSelfTest;
                        for (int i = 1; i <= 5; i++) tickAt(module, i);
                        string row = load(module)[CaptionsRowId];
                        string status = module.StatusLineForSelfTest();
                        clock = TimeSpan.FromSeconds(6);
                        stop(module);
                        string file = paths != null && File.Exists(paths.Captions) ? File.ReadAllText(paths.Captions) : "";
                        check("captions in the module: ambiguous captions are said on the row as more than one place, none read: " + row,
                            row == "⚠ Remembrance found more than one place in Teams that looks like captions, or more than one way to " +
                                   "read them, so it read none of them rather than risk reading the wrong one. The recording goes on " +
                                   "without captions, and the captions file says from when.");
                        check("captions in the module: ambiguous captions on the Status line say none was read: " + status,
                            status.Contains("  |  ⚠ captions: more than one captions area or reading found, none read"));
                        check("captions in the module: ambiguous captions in the file are a gap that says none was read",
                            file.Contains("] Gap: Remembrance found more than one place in Teams that looked like " +
                                          "captions, or more than one way to read them, and read none of them."));
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- a captions file that cannot be written: logged once, by type, and said after the stop ----
                    {
                        WriteCaptionsText = delegate { return "IOException"; };
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "one"), CaptionRead.NoneShowing());
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "unwritable");
                        QuestionsHost host = hosts[hosts.Count - 1];
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        for (int i = 1; i <= 4; i++) tickAt(module, i);
                        stop(module);
                        WriteCaptionsText = savedWrite;
                        check("captions in the module: a captions file that cannot be written is logged once by its error type, and the row says so",
                            host.LoggedLines.Count(l => l.Contains("captions: the captions file could not be written (IOException)")) == 1 &&
                            load(module)[CaptionsRowId].EndsWith("⚠ Last recording: the captions file could not be written.", StringComparison.Ordinal));
                        try { module.Shutdown(); } catch { }
                    }

                    // A flush before the cut can succeed even though a later write left post-cut words in its staging file.
                    {
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "before the cut"),
                            Lines("Avery", "before the cut", "Blake", "private staging words"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "stagedtrim");
                        QuestionsHost host = hosts[hosts.Count - 1];
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths paths = module.LastCaptureForSelfTest;
                        tickAt(module, 1);
                        string partial = paths.Captions + PartialSuffix;
                        int attempts = 0;
                        WriteCaptionsText = delegate(string path, string text)
                        {
                            if (++attempts == 1) File.WriteAllText(partial, text);
                            return "IOException";
                        };
                        tickAt(module, 20);
                        clock = TimeSpan.FromSeconds(25);
                        module.StopRecording(false, TimeSpan.FromSeconds(10), "synthetic trim");
                        pumpUntil(delegate { return !module.IsRecordingForSelfTest && module.PendingSavesForSelfTest.All(t => t.IsCompleted); });
                        WriteCaptionsText = savedWrite;
                        string row = load(module)[CaptionsRowId];
                        string earlier = Path.GetFileName(paths.Captions), staged = Path.GetFileName(partial);
                        bool BothFiles(string value) => value.Contains(earlier + "\"") && value.Contains(staged + "\"");
                        check("captions in the module: a pre-cut flush and stale staging file get the two-file deletion warning",
                            attempts == 3 && File.Exists(paths.Captions) && File.ReadAllText(paths.Captions).Contains("before the cut") &&
                            !File.ReadAllText(paths.Captions).Contains("private staging words") && File.Exists(partial) &&
                            File.ReadAllText(partial).Contains("private staging words") && BothFiles(row) &&
                            row.Contains("Delete") && host.LoggedLines.Any(line => BothFiles(line) &&
                                line.Contains("delete") && !line.Contains("private staging words")));
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- the meeting-end trim when its write fails: one retry, then the user is told which file holds what ----
                    {
                        // ONE LINE FIRST SEEN BEFORE THE CUT AND CORRECTED AFTER IT (third review): the earlier flush shows its
                        // later words and speaker under its first-seen time, before the cut, which is why only deleting the
                        // whole file is safe advice.
                        var fake = new FakeCaptionSource().Then(
                            CaptionRead.Showing(new[] { new CaptionLine("k1", "Avery", "said before the cut") }, "fake"),
                            CaptionRead.Showing(new[] { new CaptionLine("k1", "Later Speaker", "said after the cut " + CaptionMarker) }, "fake"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "trimfail");
                        QuestionsHost host = hosts[hosts.Count - 1];
                        host.SettingsFor(Id).Set(FolderLayout.SettingKey, FolderLayout.ByDate);
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths paths = module.LastCaptureForSelfTest;
                        tickAt(module, 1);
                        tickAt(module, 20);   // 19 s after the first write: the periodic write puts the later line on disk
                        bool flushed = File.Exists(paths.Captions) &&
                                       File.ReadAllText(paths.Captions).Contains("[00:00:01] Later Speaker: said after the cut");
                        int attempts = 0;
                        WriteCaptionsText = delegate { Interlocked.Increment(ref attempts); return "IOException"; };
                        clock = TimeSpan.FromSeconds(25);
                        module.StopRecording(false, TimeSpan.FromSeconds(10), "synthetic trim");
                        pumpUntil(delegate { return !module.IsRecordingForSelfTest && module.PendingSavesForSelfTest.All(t => t.IsCompleted); });
                        WriteCaptionsText = savedWrite;
                        string row = load(module)[CaptionsRowId];
                        List<string> logged = host.LoggedLines;
                        var trimWrong = new List<string>();
                        if (!flushed) trimWrong.Add("the earlier flush did not show the corrected line under its first time");
                        if (attempts != 2) trimWrong.Add(attempts + " attempts");
                        if (!row.EndsWith(" ⚠ Last recording: the trimmed captions could not be written. Either \"" + paths.Captions +
                                   "\" or \"" + Path.GetFileName(paths.Captions) + ".partial\" beside it may still hold words from after the meeting-end cut at 00:00:10. Delete both files if present.",
                                   StringComparison.Ordinal) ||
                            row.Contains("lines after")) trimWrong.Add("row: " + row);
                        if (!logged.Any(l => l.Contains("captions: the trimmed captions could not be written after a retry (IOException)") &&
                                             !l.Contains(Path.GetFileName(paths.Captions)) &&
                                             l.Contains("Either \"<recording name>.captions.txt\" or \"<recording name>.captions.txt.partial\" may still hold words from after the meeting-end cut at 00:00:10. Please delete both files if present.")))
                            trimWrong.Add("no log line advising the whole file");
                        if (logged.Any(l => l.Contains("said after the cut") || l.Contains("Later Speaker") || l.Contains(CaptionMarker))) trimWrong.Add("the log holds caption words");
                        check("captions in the module: a trimmed save that fails twice says which earlier file may still hold words from after the cut, to delete whole, and the log names no words" +
                              (trimWrong.Count > 0 ? ": " + string.Join("; ", trimWrong) : ""), trimWrong.Count == 0);
                        try { module.Shutdown(); } catch { }
                    }
                    {
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "said before the cut"),
                            Lines("Avery", "said before the cut", "Blake", "said after the cut"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "trimretry");
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths paths = module.LastCaptureForSelfTest;
                        tickAt(module, 1);
                        tickAt(module, 20);
                        int attempts = 0;
                        WriteCaptionsText = delegate(string path, string text)
                        {
                            return Interlocked.Increment(ref attempts) == 1 ? "IOException" : savedWrite(path, text);
                        };
                        clock = TimeSpan.FromSeconds(25);
                        module.StopRecording(false, TimeSpan.FromSeconds(10), "synthetic trim");
                        pumpUntil(delegate { return !module.IsRecordingForSelfTest && module.PendingSavesForSelfTest.All(t => t.IsCompleted); });
                        WriteCaptionsText = savedWrite;
                        string file = File.Exists(paths.Captions) ? File.ReadAllText(paths.Captions) : "";
                        check("captions in the module: a trimmed save that fails once is retried, and the file then holds nothing from after the cut",
                            attempts == 2 && file.Contains("] Avery: said before the cut") && !file.Contains("said after the cut") &&
                            file.Contains("The recording's audio was cut here") &&
                            load(module)[CaptionsRowId].EndsWith("Last recording: 1 line saved, 0 gaps, in \"recording.captions.txt\".", StringComparison.Ordinal));
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- the app closing mid-recording writes the captions before it returns ----
                    {
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "said before the exit"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "exit");
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths paths = module.LastCaptureForSelfTest;
                        tickAt(module, 1);
                        clock = TimeSpan.FromSeconds(3);
                        try { module.Shutdown(); } catch { }
                        string file = File.Exists(paths.Captions) ? File.ReadAllText(paths.Captions) : "";
                        check("captions in the module: the app closing mid-recording writes the captions, ended, before Shutdown returns",
                            file.Contains("] Avery: said before the exit") && file.Contains("Reading ended when the recording stopped, at 00:00:03."));
                    }

                    // ---- an idle check Teams never answers: bounded, and the next recording calls it not answering ----
                    {
                        TimeSpan savedWait = CaptionCheckWait;
                        CaptionCheckWait = TimeSpan.FromMilliseconds(200);
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "after the hold"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "heldcheck");
                        OptionsPane pane = module._pane;
                        PaneAction checkNow = PaneActionFor(pane, "Sources", CheckCaptionsLabel);
                        var hold = new ManualResetEventSlim(false);
                        fake.Hold = hold;
                        Task<string> answer = checkNow.InvokeWithPendingAsync(pane.Load());
                        bool bounded = answer.Wait(TimeSpan.FromSeconds(5));
                        string second = checkNow.InvokeWithPendingAsync(pane.Load()).Result;
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths paths = module.LastCaptureForSelfTest;
                        tickAt(module, 1);
                        string early = load(module)[CaptionsRowId];
                        tickAt(module, 11);
                        string late = load(module)[CaptionsRowId];
                        check("captions in the module: a check Teams never answers is answered within its bound, and a recording started after it calls Teams not answering once the shared clock passes 10 s",
                            bounded && answer.Result == NotReadableSentence(CaptionRead.StalledWhy) + " Nothing was saved." &&
                            second == CaptionCheckBusy && early == "Reading Teams captions: starting." &&
                            late == NotReadableSentence(CaptionRead.StalledWhy) + " The recording goes on.");
                        fake.Hold = null;
                        hold.Set();
                        SpinWait.SpinUntil(delegate { return !module.CaptionGateHeldForSelfTest; }, TimeSpan.FromSeconds(20));
                        tickAt(module, 12);
                        clock = TimeSpan.FromSeconds(13);
                        stop(module);
                        string file = File.Exists(paths.Captions) ? File.ReadAllText(paths.Captions) : "";
                        check("captions in the module: ...and once the held read returns, the recording reads again, the wait a gap in its file",
                            file.Contains("[00:00:11 to 00:00:12] Gap: Remembrance could not read Teams' captions (Teams did not answer).") &&
                            file.Contains("] Avery: after the hold"));
                        CaptionCheckWait = savedWait;
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- a read held across a stop and the next recording: the new one is told, the old answer dropped ----
                    {
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "first recording"), Lines("Avery", "from the old read"),
                            Lines("Blake", "second recording"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "twosessions");
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths firstPaths = module.LastCaptureForSelfTest;
                        tickAt(module, 1);
                        var hold = new ManualResetEventSlim(false);
                        fake.Hold = hold;
                        fake.Entered.Reset();
                        clock = TimeSpan.FromSeconds(2);
                        Task held = module.CaptionTickForSelfTest();
                        bool entered = fake.Entered.Wait(TimeSpan.FromSeconds(20));
                        clock = TimeSpan.FromSeconds(3);
                        stop(module);
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        CapturePaths secondPaths = module.LastCaptureForSelfTest;
                        tickAt(module, 4);
                        string early = load(module)[CaptionsRowId];
                        tickAt(module, 13);
                        string late = load(module)[CaptionsRowId];
                        fake.Hold = null;
                        hold.Set();
                        if (held != null) held.Wait(TimeSpan.FromSeconds(20));
                        tickAt(module, 14);
                        clock = TimeSpan.FromSeconds(15);
                        stop(module);
                        string first = File.Exists(firstPaths.Captions) ? File.ReadAllText(firstPaths.Captions) : "";
                        string next = File.Exists(secondPaths.Captions) ? File.ReadAllText(secondPaths.Captions) : "";
                        check("captions in the module: a read the last recording left waiting makes the next one say Teams is not answering, and its late answer reaches neither file",
                            entered && firstPaths.Captions != secondPaths.Captions && early == "Reading Teams captions: starting." &&
                            late == NotReadableSentence(CaptionRead.StalledWhy) + " The recording goes on." &&
                            first.Contains("] Avery: first recording") && !first.Contains("from the old read") &&
                            next.Contains("(Teams did not answer)") && next.Contains("] Blake: second recording") && !next.Contains("from the old read"));
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- a read queued before the switch went off never calls into Teams ----
                    {
                        var queued = new List<Action>();
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "never read"));
                        clock = TimeSpan.Zero;
                        RemembranceModule module = start(true, fake, "queued");
                        module.CaptionRunForDiagnostics = delegate(Action read) { lock (queued) queued.Add(read); return Task.CompletedTask; };
                        module.StartRecordingForSelfTest();
                        ui.Drain();
                        clock = TimeSpan.FromSeconds(1);
                        module.CaptionTickForSelfTest();
                        bool gateTaken = module.CaptionGateHeldForSelfTest;
                        setSwitch(module, false);
                        Action pending;
                        lock (queued) pending = queued.Count == 1 ? queued[0] : null;
                        if (pending != null) pending();
                        check("captions in the module: a read queued before the switch went off never calls into Teams, and frees the gate",
                            gateTaken && pending != null && fake.Reads == 0 && !module.CaptionGateHeldForSelfTest);
                        module.CaptionRunForDiagnostics = null;
                        stop(module);
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- a captions file never reaches a summary, a follow-up or a prompt ----
                    {
                        RemembranceModule module = start(false, new FakeCaptionSource(), "boundary");
                        QuestionsHost host = hosts[hosts.Count - 1];
                        host.SettingsFor(Id).Set("summaryModel", "alpha:1b");
                        // NOTHING MAY REACH A MODEL even if the refusal is mutated away: the local route points at a port
                        // nothing answers, and the captions file is over the one-call limit, so a follow-up that read it would
                        // stop at "too long" before any CLI is asked.
                        host.SettingsFor(Id).Set("ollamaEndpoint", "http://127.0.0.1:7");
                        string dir = Path.Combine(scratch, "boundary-files");
                        Directory.CreateDirectory(dir);
                        string captionsFile = Path.Combine(dir, "recording.captions.txt");
                        File.WriteAllText(captionsFile, "Avery: synthetic caption " + CaptionMarker + "\r\n" +
                            new string('x', (int)(SummaryRoute.MaximumTranscriptBytes + 1024)));
                        host.PickedFiles = new List<string> { captionsFile };
                        OptionsPane pane = module._pane;
                        PaneAction summarize = PaneActionFor(pane, TryItCard, "Summarize a transcript…");
                        string refused = summarize != null ? summarize.InvokeWithPendingAsync(pane.Load()).Result : "";
                        check("captions in the module: \"Summarize a transcript…\" refuses a captions file before anything is read or sent: " + refused,
                            refused == "✗ " + CaptureStore.CaptionsNeverSent &&
                            !File.Exists(Path.Combine(dir, "recording.captions" + CaptureStore.SummarySuffix)) &&
                            Directory.GetFiles(dir).Length == 1);
                        string summaryFile = Path.Combine(dir, "recording.summary.md");
                        string promptFile = Path.Combine(dir, "follow-up prompt.txt");
                        File.WriteAllText(summaryFile, "synthetic summary body");
                        File.WriteAllText(promptFile, "Synthetic follow-up prompt.");
                        module.NotePickedTranscript(summaryFile, captionsFile);
                        string followUp = module.RunFollowUpCoreAsync(new FollowUpCall { On = true, ReadsTranscript = true, PromptFile = promptFile },
                            "Synthetic", summaryFile, FollowUp.PathFor(summaryFile)).Result;
                        check("captions in the module: a follow-up that would send a captions file as the transcript refuses it: " + followUp,
                            followUp == "the file beside the summary is a live captions file, which is never sent" &&
                            !File.Exists(FollowUp.PathFor(summaryFile)));
                        try { module.Shutdown(); } catch { }
                    }

                    // ---- the pane: the switch and the row in Sources, the check button's answers ----
                    {
                        var fake = new FakeCaptionSource().Then(Lines("Avery", "one", "", "two"), CaptionRead.NoClient(),
                            CaptionRead.Unreadable(CaptionRead.NoProfileWhy, ""));
                        RemembranceModule module = start(false, fake, "pane");
                        OptionsPane pane = module._pane;
                        int mic = IndexOfField(pane, "micDevice"), on = IndexOfField(pane, CaptionsOnKey), row = IndexOfField(pane, CaptionsRowId);
                        SettingField onField = FieldFor(pane, CaptionsOnKey), rowField = FieldFor(pane, CaptionsRowId);
                        PaneAction checkNow = PaneActionFor(pane, "Sources", CheckCaptionsLabel);
                        check("captions in the module: the Sources card holds the switch and the Captions row after the microphone, and the check button",
                            mic >= 0 && on == mic + 1 && row == on + 1 && onField.Kind == SettingKind.Bool && onField.Label == CaptionsOnLabel &&
                            rowField.Kind == SettingKind.Info && rowField.Group == "Sources" && checkNow != null);
                        var times = CopyOf(pane.Load());
                        bool defaults = times[CaptionDelayKey] == "2" && times[CaptionStaleKey] == "15";
                        times[CaptionDelayKey] = "11";
                        times[CaptionStaleKey] = "1";
                        bool capped = pane.Save(times) && module.CaptionDelaySeconds() == 10 && module.CaptionStaleSeconds() == 5;
                        times[CaptionDelayKey] = "3";
                        times[CaptionStaleKey] = "22";
                        check("captions transcript: Sources shows the timing defaults, enforces bounds and accepts calibrated values",
                            defaults && capped && pane.Save(times) && pane.Load()[CaptionDelayKey] == "3" && pane.Load()[CaptionStaleKey] == "22");
                        string found = checkNow != null ? checkNow.InvokeWithPendingAsync(pane.Load()).Result : "";
                        string none = checkNow != null ? checkNow.InvokeWithPendingAsync(pane.Load()).Result : "";
                        string noProfile = checkNow != null ? checkNow.InvokeWithPendingAsync(pane.Load()).Result : "";
                        check("captions in the module: \"Check Teams captions now\" reads once and says what it found, saving nothing: " + found,
                            found == "Found Teams captions: 2 lines on screen, 1 with a speaker's name. Nothing was saved." &&
                            none == "Teams is not running." &&
                            noProfile == NotReadableSentence(CaptionRead.NoProfileWhy) + " Nothing was saved." &&
                            (!Directory.Exists(Path.Combine(scratch, "pane")) ||
                             Directory.GetFiles(Path.Combine(scratch, "pane"), "*.captions.txt", SearchOption.AllDirectories).Length == 0));
                        try { module.Shutdown(); } catch { }
                    }
                }
                check("captions in the module: WITNESS no log line from any of these recordings carries a caption",
                    hosts.Count > 0 && hosts.All(h => !h.LoggedLines.Any(l => l.Contains(CaptionMarker))) &&
                    hosts.Any(h => h.LoggedLines.Any(l => l.Contains("captions: saved"))));
            }
            catch (Exception ex)
            {
                check("captions in the module: ran to the end without " + ex.GetType().Name + ": " + ex.Message, false);
            }
            finally
            {
                WriteCaptionsText = savedWrite;
                Summarize = originalSummary;
                TranscribeWav = originalTranscribe;
                ListModels = originalModels;
                SynchronizationContext.SetSynchronizationContext(previous);
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch { }
            }
        }
    }
}
