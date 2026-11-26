using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.MeetingApps;
using DesktopAICompanion.Modules;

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

        internal static void SelfCheckCaptionsInModule(Action<string, bool> check)
        {
            string scratch = Path.Combine(Path.GetTempPath(), "dp-remembrance-captions-module-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            SynchronizationContext previous = SynchronizationContext.Current;
            var ui = new RecorderSelfCheck.QueueSynchronizationContext();
            Func<string, string, string> savedWrite = WriteCaptionsText;
            TimeSpan clock = TimeSpan.Zero;
            var hosts = new List<QuestionsHost>();
            Func<Func<bool>, bool> pumpUntil = delegate(Func<bool> condition)
            {
                return SpinWait.SpinUntil(delegate { ui.Drain(); return condition(); }, TimeSpan.FromSeconds(20));
            };
            Func<bool, FakeCaptionSource, string, RemembranceModule> start = delegate(bool on, FakeCaptionSource fake, string name)
            {
                var host = new QuestionsHost();
                hosts.Add(host);
                DesktopAICompanion.ModuleKit.Testing.FakeModuleSettings s = host.SettingsFor(Id);
                s.Set("storageLocation", Path.Combine(scratch, name));
                s.Set("summaryModelsCache", "alpha:1b");
                s.Set("whisperExe", @"c:\seeded\whisper-cli.exe");
                if (on) s.Set(CaptionsOnKey, "true");
                var store = new FakeConsentStore();
                store.Add(MeetingAppMicrophoneSelfCheck.TeamsPackaged, true, DateTimeOffset.UtcNow.AddMinutes(-5), null);
                var module = new RemembranceModule();
                module.MicForDiagnostics = new MeetingAppMicrophone(store);
                module.CaptionSourceForDiagnostics = fake;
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
                SynchronizationContext.SetSynchronizationContext(ui);
                Directory.CreateDirectory(scratch);
                byte[] silence100ms = new byte[3200];
                using (var devices = new RecorderSelfCheck.FakeDevices())
                {
                    devices.SystemPacket = delegate { return silence100ms; };
                    devices.MicPacket = delegate { return silence100ms; };
                    devices.BurstPackets = 10;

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
                            closed.StartsWith("Teams captions are not showing since ", StringComparison.Ordinal) &&
                            module.StatusLineForSelfTest().Contains("  |  captions: not showing in Teams"));
                        tickAt(module, 6);
                        clock = TimeSpan.FromSeconds(8);
                        bool stopped = stop(module);
                        string file = stopped && File.Exists(paths.Captions) ? File.ReadAllText(paths.Captions) : "";
                        check("captions in the module: the stop writes the captions beside the transcript, lines, gap and end",
                            file.StartsWith("Recording (live captions)", StringComparison.Ordinal) &&
                            file.Contains("] Avery: alpha " + CaptionMarker + " grows") && file.Contains("] Blake: beta line") &&
                            file.Contains("] Casey: gamma line") && file.Contains("[00:00:03 to 00:00:06] Gap: live captions were not showing in Teams.") &&
                            file.Contains("3 lines read, 1 gap. Reading ended when the recording stopped, at 00:00:08.") &&
                            !File.Exists(paths.Captions + PartialSuffix));
                        string after = load(module)[CaptionsRowId];
                        check("captions in the module: after the stop the Captions row says what was saved, and where",
                            after == CaptionsOnLine + " Last recording: 3 lines saved, 1 gap, in \"recording.captions.txt\".");
                        List<string> logged = host.LoggedLines;
                        check("captions in the module: the log says reading started, the outcomes and the counts, and never a caption",
                            logged.Any(l => l.Contains("captions: reading started")) && logged.Any(l => l.Contains("captions: reading (profile fake)")) &&
                            logged.Any(l => l.Contains("captions: not showing in Teams")) && logged.Any(l => l.Contains("captions: saved 3 lines, 1 gap")) &&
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
                            module.StatusLineForSelfTest().Contains("  |  ⚠ captions: cannot be read (Teams has changed)") &&
                            host.LoggedLines.Any(l => l.Contains("captions: not readable (layout)")));
                        stop(module);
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
                SynchronizationContext.SetSynchronizationContext(previous);
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch { }
            }
        }
    }
}
