using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

using DesktopAICompanion.RemembranceModule.CaptionReader;

using UIA = System.Windows.Automation;

namespace DesktopAICompanion.RemembranceModule
{
    /// <summary>
    /// The live-captions self-test (N-remembrance-captions-01, lane bl/f). <see cref="RunLog"/> drives the pure
    /// <see cref="CaptionLog"/> with made-up reads: every caption line here is synthetic, and none comes from a meeting.
    /// Labels start "captions:" so one mutation run can select them.
    /// </summary>
    internal static class CaptionSelfCheck
    {
        private static CaptionLine L(string speaker, string text) { return new CaptionLine("", speaker, text); }
        private static CaptionLine K(string key, string speaker, string text) { return new CaptionLine(key, speaker, text); }
        private static CaptionRead Show(params CaptionLine[] lines) { return CaptionRead.Showing(lines, "synthetic"); }
        private static TimeSpan S(int seconds) { return TimeSpan.FromSeconds(seconds); }

        private static List<CaptionLog.Entry> Lines(CaptionLog log)
        {
            return log.Entries.Where(e => e.Kind == CaptionLog.EntryKind.Line).ToList();
        }

        private static string Texts(CaptionLog log)
        {
            return string.Join("|", Lines(log).Select(e => e.Text));
        }

        /// <summary>Every captions check: the pure log, where the files go, and the module end to end.</summary>
        internal static void Run(Action<string, bool> check)
        {
            CaptionReaderDependencySelfCheck.Run(check);
            RunLog(check);
            string scratch = Path.Combine(Path.GetTempPath(), "dp-remembrance-captions-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try { RunStore(check, scratch); CaptionTranscriptSelfCheck.Run(check, scratch); }
            finally
            {
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); } catch { }
            }
            RunWindowTimeout(check);
            check("captions reader: the timed-out window raises Closed exactly once on its owning thread",
                WindowTimeoutStopsWorker(duringShow: true, useRealWindow: true));
            RunReader(check);
            RunUniqueness(check);
            RunTeamsLayout(check);
            RunHeldRegion(check);
            RemembranceModule.SelfCheckCaptionsInModule(check);
        }

        internal static void RunWindowTimeout(Action<string, bool> check)
        {
            bool before = WindowTimeoutStopsWorker(duringShow: false);
            bool during = WindowTimeoutStopsWorker(duringShow: true);
            check("captions reader: a timeout releases the worker and invokes the registered cleanup only after display starts", before && during);
            check("captions reader: the worker records an unexpected abandoned-display cleanup failure", WindowCloseFailureIsRecorded());
        }

        private static bool WindowCloseFailureIsRecorded()
        {
            SyntheticCaptionsWindow partial = null;
            using (var result = SyntheticCaptionsWindow.Open(TimeSpan.FromSeconds(3), null, window =>
            {
                partial = window;
                window.OwnDisplay(() => { throw new FormatException(); });
                throw new InvalidOperationException();
            }, null, out Thread worker, out string failure))
            {
                return worker.Join(TimeSpan.FromSeconds(3)) && result == null && failure == nameof(InvalidOperationException) &&
                    partial?.AbandonedCloseFailure == nameof(FormatException);
            }
        }

        private static bool WindowTimeoutStopsWorker(bool duringShow, bool useRealWindow = false)
        {
            var parked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var showRequested = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
            var bound = TimeSpan.FromSeconds(useRealWindow ? 20 : 3);
            bool parkedBeforeWait = false, resumed = false;
            bool openedWithHandle = false, closedBeforeWorkerExit = false;
            int closes = 0;
            Thread closedOn = null;
            Thread worker = null;
            void Closed() { closedOn = Thread.CurrentThread; closes++; }
            void HoldWorker()
            {
                parked.SetResult(true);
                if (!release.Task.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                resumed = true;
            }
            Action beforeOpen = duringShow ? null : (Action)HoldWorker;
            try
            {
                using (var result = SyntheticCaptionsWindow.Open(TimeSpan.FromMilliseconds(25), beforeOpen, window =>
                {
                    showRequested.SetResult(Dispatcher.CurrentDispatcher);
                    if (useRealWindow)
                    {
                        window.ShowForTimeoutCheck((sender, args) => Closed(),
                            () => { closedBeforeWorkerExit = closes == 1 && closedOn == Thread.CurrentThread; });
                        openedWithHandle = window.Handle != IntPtr.Zero;
                    }
                    else window.OwnDisplay(Closed);
                    if (duringShow) HoldWorker();
                }, () => { parkedBeforeWait = parked.Task.Wait(bound); }, out worker, out string failure))
                {
                    // Only a returned Open releases the parked worker. Join observes its own cleanup before ours can run.
                    release.SetResult(true);
                    bool exited = worker.Join(bound);
                    return result == null && failure != null && failure.StartsWith("the window did not open within ", StringComparison.Ordinal) &&
                        parkedBeforeWait && exited && resumed && showRequested.Task.IsCompleted == duringShow &&
                        (!useRealWindow || (openedWithHandle && closedBeforeWorkerExit)) &&
                        (duringShow ? closes == 1 && closedOn == worker : closes == 0);
                }
            }
            finally
            {
                release.TrySetResult(true);
                if (worker != null && worker.IsAlive)
                {
                    // The broken path can still be pumping. Stop it even if Show is only reached after our bound.
                    _ = showRequested.Task.ContinueWith(task => task.Result.BeginInvokeShutdown(DispatcherPriority.Send), TaskScheduler.Default);
                    worker.Join(bound);
                }
            }
        }

        /// <summary>One read by <paramref name="source"/> on a pool thread, as the module makes it, bounded.</summary>
        private static CaptionRead ReadOnPool(ICaptionSource source)
        {
            System.Threading.Tasks.Task<CaptionRead> read = System.Threading.Tasks.Task.Run(delegate { return source.Read(); });
            return read.Wait(TimeSpan.FromSeconds(20)) ? read.Result : null;
        }

        private static string Describe(CaptionRead read)
        {
            if (read == null) return "no answer within 20 s";
            return read.Kind + (read.Why.Length > 0 ? " (" + read.Why + ")" : "") + ", " + read.Lines.Count + " line(s)";
        }

        /// <summary>
        /// The real reader, through real UI Automation, on <see cref="SyntheticCaptionsWindow"/>: what it proves is the
        /// plumbing (the read off the window's thread, the cache request, a region that goes and comes back, a layout that
        /// no longer parses) on a real UI Automation tree. It cannot prove that a profile matches Teams; only a real meeting
        /// can (the owner's checks in lanes\f\DESIGN.md 6.5).
        /// </summary>
        internal static void RunReader(Action<string, bool> check)
        {
            check("captions reader: with no Teams window and no Teams process, a read is \"Teams not running\"",
                ReadOnPool(new TeamsCaptionSource(delegate { return new System.Windows.Automation.AutomationElement[0]; },
                    new[] { SyntheticCaptionsWindow.Profile() }, TimeSpan.Zero, delegate { return false; })) is CaptionRead none &&
                none.Kind == CaptionReadKind.NoClient && none.Why == "");
            CaptionRead noWindow = ReadOnPool(new TeamsCaptionSource(delegate { return new System.Windows.Automation.AutomationElement[0]; },
                new[] { SyntheticCaptionsWindow.Profile() }, TimeSpan.Zero, delegate { return true; }));
            check("captions reader: a Teams process with no window to read is said as that, never as \"Teams not running\": " + Describe(noWindow),
                noWindow != null && noWindow.Kind == CaptionReadKind.NoClient && noWindow.Why == CaptionRead.NoWindowWhy);

            string failure;
            using (SyntheticCaptionsWindow window = SyntheticCaptionsWindow.Open(out failure))
            {
                check("captions reader: the synthetic window opened (never activated, off screen)" + (failure == null ? "" : ": " + failure),
                    window != null);
                if (window == null) return;
                Func<IReadOnlyList<System.Windows.Automation.AutomationElement>> windows =
                    delegate { return new[] { window.Element() }; };

                CaptionRead shipped = ReadOnPool(new TeamsCaptionSource(windows, TeamsCaptionSource.Profiles, TimeSpan.Zero));
                // EXACT, NOT MERELY "NOT LINES" (marathon-1201): with a profile shipped, a window holding nothing it names is
                // "none showing"; a shipped profile loose enough to take this window's list reads it as something else.
                check("captions reader: the shipped profiles never read a window that is not Teams' captions as captions (" +
                      TeamsCaptionSource.Profiles.Length + " shipped): " + Describe(shipped),
                    shipped != null && (TeamsCaptionSource.Profiles.Length > 0
                        ? shipped.Kind == CaptionReadKind.NoneShowing
                        : shipped.Kind == CaptionReadKind.Unreadable && shipped.Why == CaptionRead.NoProfileWhy));

                var source = new TeamsCaptionSource(windows, new[] { SyntheticCaptionsWindow.Profile() }, TimeSpan.Zero);
                CaptionRead empty = ReadOnPool(source);
                check("captions reader: an empty captions region reads as captions with no lines yet: " + Describe(empty),
                    empty != null && empty.Kind == CaptionReadKind.Lines && empty.Lines.Count == 0 && empty.Profile == "synthetic");

                window.AddLine("Avery", "Thanks for joining");
                window.AddLine("Blake", "The draft is ready");
                CaptionRead two = ReadOnPool(source);
                check("captions reader: each item's speaker and text come back in screen order, keyed by RuntimeId: " + Describe(two),
                    two != null && two.Kind == CaptionReadKind.Lines && two.Lines.Count == 2 &&
                    two.Lines[0].Speaker == "Avery" && two.Lines[0].Text == "Thanks for joining" &&
                    two.Lines[1].Speaker == "Blake" && two.Lines[1].Text == "The draft is ready" &&
                    two.Lines[0].Key.Length > 0 && two.Lines[0].Key != two.Lines[1].Key);

                window.SetText(1, "The draft was ready on Friday");
                window.AddLine("Avery", "Let's review it");
                CaptionRead three = ReadOnPool(source);
                check("captions reader: a line rewritten in place keeps its key and shows its new text; a new line is added: " + Describe(three),
                    three != null && two != null && three.Kind == CaptionReadKind.Lines && three.Lines.Count == 3 &&
                    three.Lines[1].Key == two.Lines[1].Key && three.Lines[1].Text == "The draft was ready on Friday" &&
                    three.Lines[0].Key == two.Lines[0].Key && three.Lines[2].Text == "Let's review it");

                var log = new CaptionLog();
                log.Apply(empty, TimeSpan.FromSeconds(1), true);
                log.Apply(two, TimeSpan.FromSeconds(2), true);
                log.Apply(three, TimeSpan.FromSeconds(3), true);
                check("captions reader: the real reads through the log make three lines, the corrected one in place",
                    Texts(log) == "Thanks for joining|The draft was ready on Friday|Let's review it");

                window.RemoveRegion();
                CaptionRead gone = ReadOnPool(source);
                check("captions reader: with the captions region taken out of the window, a read is \"none showing\": " + Describe(gone),
                    gone != null && gone.Kind == CaptionReadKind.NoneShowing);

                window.RestoreRegion();
                CaptionRead back = ReadOnPool(source);
                check("captions reader: the region put back is found again and read: " + Describe(back),
                    back != null && back.Kind == CaptionReadKind.Lines && back.Lines.Count == 3);

                window.AddHeader("Casey");
                window.AddContinuation("first point on the agenda");
                window.AddContinuation("second point on the agenda");
                CaptionRead grouped = ReadOnPool(new TeamsCaptionSource(windows, new[] { SyntheticCaptionsWindow.GroupedProfile() }, TimeSpan.Zero));
                check("captions reader: a grouped layout found by a ClassName token gives each text item its header's speaker: " + Describe(grouped),
                    grouped != null && grouped.Kind == CaptionReadKind.Lines && grouped.Lines.Count == 5 && grouped.Profile == "synthetic-grouped" &&
                    grouped.Lines[3].Speaker == "Casey" && grouped.Lines[3].Text == "first point on the agenda" &&
                    grouped.Lines[4].Speaker == "Casey" && grouped.Lines[2].Speaker == "Avery");

                CaptionRead uncached;
                TeamsCaptionSource.ElementOnlyCacheForDiagnostics = true;
                try { uncached = ReadOnPool(new TeamsCaptionSource(windows, new[] { SyntheticCaptionsWindow.Profile() }, TimeSpan.Zero)); }
                finally { TeamsCaptionSource.ElementOnlyCacheForDiagnostics = false; }
                check("captions reader: a cache that cannot hand over the region's children is \"not readable\", never an empty read: " + Describe(uncached),
                    uncached != null && uncached.Kind == CaptionReadKind.Unreadable && uncached.Why == "InvalidOperationException");

                window.Restructure();
                CaptionRead changed = ReadOnPool(source);
                check("captions reader: a region whose items no longer match the profile is \"not readable (layout)\", never empty lines: " +
                      Describe(changed),
                    changed != null && changed.Kind == CaptionReadKind.Unreadable && changed.Why == CaptionRead.LayoutWhy);
            }

            CaptionRead thrown = ReadOnPool(new TeamsCaptionSource(delegate { throw new InvalidOperationException("synthetic"); },
                new[] { SyntheticCaptionsWindow.Profile() }, TimeSpan.Zero));
            check("captions reader: a read that fails never throws; it is \"not readable\" with the exception's type: " + Describe(thrown),
                thrown != null && thrown.Kind == CaptionReadKind.Unreadable && thrown.Why == "InvalidOperationException");
        }

        private static bool IsAmbiguous(CaptionRead read)
        {
            return read != null && read.Kind == CaptionReadKind.Unreadable && read.Why == CaptionRead.AmbiguousWhy && read.Lines.Count == 0;
        }

        private static Func<IReadOnlyList<System.Windows.Automation.AutomationElement>> WindowsOf(params SyntheticCaptionsWindow[] windows)
        {
            return delegate { return windows.Select(w => w.Element()).ToArray(); };
        }

        /// <summary>
        /// The uniqueness rule, through real UI Automation on synthetic windows (marathon-1201, captions-matcher): caption
        /// text only when exactly one physical region matches across every window and every profile. Labels start
        /// "captions reader: uniqueness:" so one mutation run can select them. Every line here is made up.
        /// </summary>
        internal static void RunUniqueness(Action<string, bool> check)
        {
            string failure;
            using (SyntheticCaptionsWindow several = SyntheticCaptionsWindow.OpenForSeveralRegions(out failure))
            using (SyntheticCaptionsWindow first = several == null ? null : SyntheticCaptionsWindow.Open(out failure))
            using (SyntheticCaptionsWindow second = first == null ? null : SyntheticCaptionsWindow.Open(out failure))
            {
                check("captions reader: uniqueness: three synthetic windows opened (never activated, off screen)" + (failure == null ? "" : ": " + failure),
                    several != null && first != null && second != null);
                if (several == null || first == null || second == null) return;
                TeamsCaptionSource.Profile[] one = { SyntheticCaptionsWindow.Profile() };

                // (f) the negative control: a chat-shaped region beside the captions, which the profile does not select.
                several.AddLine("Avery", "the caption line");
                several.AddRegion(SyntheticCaptionsWindow.ChatId, "Casey", "a chat message");
                CaptionRead control = ReadOnPool(new TeamsCaptionSource(WindowsOf(several), one, TimeSpan.Zero));
                TeamsCaptionSource.Profile chatProfile = SyntheticCaptionsWindow.Profile();
                chatProfile.Name = "synthetic-chat";
                chatProfile.ContainerAutomationId = SyntheticCaptionsWindow.ChatId;
                CaptionRead chat = ReadOnPool(new TeamsCaptionSource(WindowsOf(several), new[] { chatProfile }, TimeSpan.Zero));
                check("captions reader: uniqueness: negative control, a chat-shaped region the profile does not select is ignored and the one captions region reads: " +
                      Describe(control) + "; the chat region selected on purpose: " + Describe(chat),
                    control != null && control.Kind == CaptionReadKind.Lines && control.Lines.Count == 1 &&
                    control.Lines[0].Speaker == "Avery" && control.Lines[0].Text == "the caption line" &&
                    chat != null && chat.Kind == CaptionReadKind.Lines && chat.Lines.Count == 1 && chat.Lines[0].Text == "a chat message");

                // (e) a held region, then a second captions region beside it: found by the next search, one interval on.
                TimeSpan now = TimeSpan.Zero;
                var held = new TeamsCaptionSource(WindowsOf(several), one, TeamsCaptionSource.LocateEvery, delegate { return false; },
                    delegate { return now; });
                CaptionRead holding = ReadOnPool(held);
                several.AddRegion(SyntheticCaptionsWindow.ListId, "Blake", "a second captions region");
                now = TimeSpan.FromSeconds(1);
                CaptionRead inside = ReadOnPool(held);
                now = TeamsCaptionSource.LocateEvery;
                CaptionRead found = ReadOnPool(held);
                now = TeamsCaptionSource.LocateEvery + TimeSpan.FromSeconds(1);
                CaptionRead after = ReadOnPool(held);
                check("captions reader: uniqueness: a second region appearing beside a held one makes the read ambiguous within one locate interval, " +
                      "the held region alone read before it: " + Describe(holding) + "; at 1 s " + Describe(inside) + "; at the interval " +
                      Describe(found) + "; after it " + Describe(after),
                    holding != null && holding.Kind == CaptionReadKind.Lines && holding.Lines.Count == 1 &&
                    inside != null && inside.Kind == CaptionReadKind.Lines && inside.Lines.Count == 1 && inside.Lines[0].Text == "the caption line" &&
                    IsAmbiguous(found) && IsAmbiguous(after));

                // (a) the same window, read afresh: two captions regions in it.
                CaptionRead twoHere = ReadOnPool(new TeamsCaptionSource(WindowsOf(several), one, TimeSpan.Zero));
                check("captions reader: uniqueness: two captions regions in one window are not readable (ambiguous), with no lines: " + Describe(twoHere),
                    IsAmbiguous(twoHere));

                // (b) one captions region in each of two windows; either alone reads.
                first.AddLine("Avery", "in the first window");
                second.AddLine("Blake", "in the second window");
                CaptionRead alone = ReadOnPool(new TeamsCaptionSource(WindowsOf(second), one, TimeSpan.Zero));
                CaptionRead across = ReadOnPool(new TeamsCaptionSource(WindowsOf(first, second), one, TimeSpan.Zero));
                check("captions reader: uniqueness: one captions region in each of two windows is not readable (ambiguous), with no lines: " +
                      Describe(across) + "; the second window alone: " + Describe(alone),
                    IsAmbiguous(across) && alone != null && alone.Kind == CaptionReadKind.Lines && alone.Lines.Count == 1 &&
                    alone.Lines[0].Text == "in the second window");

                // (c) and (d) two profiles on the one region of the first window.
                first.AddLine("Casey", "a second line");
                CaptionRead alike = ReadOnPool(new TeamsCaptionSource(WindowsOf(first),
                    new[] { SyntheticCaptionsWindow.Profile(), SyntheticCaptionsWindow.ClassProfile() }, TimeSpan.Zero));
                check("captions reader: uniqueness: two profiles that find the same region and parse it alike count it once and read its lines: " + Describe(alike),
                    alike != null && alike.Kind == CaptionReadKind.Lines && alike.Lines.Count == 2 && alike.Profile == "synthetic" &&
                    alike.Lines[0].Speaker == "Avery" && alike.Lines[0].Text == "in the first window" &&
                    alike.Lines[1].Speaker == "Casey" && alike.Lines[1].Text == "a second line");
                CaptionRead swappedAlone = ReadOnPool(new TeamsCaptionSource(WindowsOf(first),
                    new[] { SyntheticCaptionsWindow.SwappedProfile() }, TimeSpan.Zero));
                CaptionRead differ = ReadOnPool(new TeamsCaptionSource(WindowsOf(first),
                    new[] { SyntheticCaptionsWindow.Profile(), SyntheticCaptionsWindow.SwappedProfile() }, TimeSpan.Zero));
                check("captions reader: uniqueness: two profiles that find the same region and parse it differently are not readable (ambiguous): " +
                      Describe(differ) + "; the second profile alone: " + Describe(swappedAlone),
                    IsAmbiguous(differ) && swappedAlone != null && swappedAlone.Kind == CaptionReadKind.Lines && swappedAlone.Lines.Count == 2 &&
                    swappedAlone.Lines[0].Speaker == "in the first window");
            }
        }

        /// <summary>A found region's shape as UI Automation's control view gives it: each element's control type, with its
        /// children in brackets. Names are not part of it.</summary>
        private static string RegionShape(UIA.AutomationElement window, string name)
        {
            UIA.AutomationElement region = window.FindFirst(UIA.TreeScope.Descendants, new UIA.AndCondition(
                new UIA.PropertyCondition(UIA.AutomationElement.ControlTypeProperty, UIA.ControlType.Group),
                new UIA.PropertyCondition(UIA.AutomationElement.NameProperty, name)));
            if (region == null) return "no region named so";
            var request = new UIA.CacheRequest { TreeScope = UIA.TreeScope.Element | UIA.TreeScope.Descendants };
            request.Add(UIA.AutomationElement.ControlTypeProperty);
            return Shape(region.GetUpdatedCache(request));
        }

        private static string Shape(UIA.AutomationElement element)
        {
            var type = element.GetCachedPropertyValue(UIA.AutomationElement.ControlTypeProperty) as UIA.ControlType;
            string own = type == null ? "?" : type.ProgrammaticName.Replace("ControlType.", "");
            UIA.AutomationElementCollection children = element.CachedChildren;
            if (children == null || children.Count == 0) return own;
            return own + "(" + string.Join(" ", children.Cast<UIA.AutomationElement>().Select(Shape)) + ")";
        }

        /// <summary>
        /// The first shipped profile (marathon-1201: Teams 26304, captions at the bottom), on synthetic windows built to the
        /// shape the owner's selector check saw. Only that shape and Teams' label "Live Captions" come from Teams; every name
        /// and word here is made up. Labels start "captions reader: Teams bottom layout:".
        /// </summary>
        internal static void RunTeamsLayout(Action<string, bool> check)
        {
            string failure;
            using (SyntheticCaptionsWindow captions = SyntheticCaptionsWindow.OpenForTeamsShape(out failure))
            using (SyntheticCaptionsWindow chat = captions == null ? null : SyntheticCaptionsWindow.OpenForTeamsShape(out failure))
            {
                check("captions reader: Teams bottom layout: two synthetic windows opened (never activated, off screen)" + (failure == null ? "" : ": " + failure),
                    captions != null && chat != null);
                if (captions == null || chat == null) return;

                captions.AddTeamsRegion("Live Captions",
                    "Avery Stone", "the first invented caption line",
                    "Blake Rivers", "a second line, also made up",
                    "Avery Stone", "and a third to close");
                string shape = RegionShape(captions.Element(), "Live Captions");
                check("captions reader: Teams bottom layout: WITNESS the synthetic region has the observed shape: " + shape,
                    shape == "Group(Slider Group(Group Group(Text Text) Group Group(Text Text) Group Group(Text Text)) " +
                             "Button Button Button Button Button)");

                CaptionRead bottom = ReadOnPool(new TeamsCaptionSource(WindowsOf(captions), TeamsCaptionSource.Profiles, TimeSpan.Zero));
                check("captions reader: Teams bottom layout: the shipped profile reads the synthetic bottom layout, speaker and words in order, " +
                      "the empty Groups adding nothing: " + Describe(bottom),
                    bottom != null && bottom.Kind == CaptionReadKind.Lines && bottom.Lines.Count == 3 &&
                    bottom.Profile == "Teams 26304, captions at the bottom" &&
                    bottom.Lines[0].Speaker == "Avery Stone" && bottom.Lines[0].Text == "the first invented caption line" &&
                    bottom.Lines[1].Speaker == "Blake Rivers" && bottom.Lines[1].Text == "a second line, also made up" &&
                    bottom.Lines[2].Speaker == "Avery Stone" && bottom.Lines[2].Text == "and a third to close" &&
                    bottom.Lines.All(l => l.Key.Length > 0) && bottom.Lines.Select(l => l.Key).Distinct().Count() == 3);

                chat.AddTeamsRegion("Chat",
                    "Casey North", "an invented chat message",
                    "Avery Stone", "another made-up reply");
                CaptionRead notCaptions = ReadOnPool(new TeamsCaptionSource(WindowsOf(chat), TeamsCaptionSource.Profiles, TimeSpan.Zero));
                var chatOnPurpose = new TeamsCaptionSource.Profile
                {
                    Name = "synthetic-chat-shaped",
                    ContainerType = UIA.ControlType.Group,
                    ContainerName = "Chat",
                    ItemType = UIA.ControlType.Group,
                    ItemDepth = 2,
                    SpeakerIndex = 0,
                    TextIndex = 1,
                };
                CaptionRead selected = ReadOnPool(new TeamsCaptionSource(WindowsOf(chat), new[] { chatOnPurpose }, TimeSpan.Zero));
                check("captions reader: Teams bottom layout: negative control, the same inner shape under a Group not named \"Live Captions\" " +
                      "is not read: " + Describe(notCaptions) + "; selected on purpose by its own name: " + Describe(selected),
                    notCaptions != null && notCaptions.Kind == CaptionReadKind.NoneShowing &&
                    selected != null && selected.Kind == CaptionReadKind.Lines && selected.Lines.Count == 2);

                captions.AddTeamsRegion("Live Captions", "Blake Rivers", "a line in a second captions area");
                CaptionRead two = ReadOnPool(new TeamsCaptionSource(WindowsOf(captions), TeamsCaptionSource.Profiles, TimeSpan.Zero));
                check("captions reader: Teams bottom layout: two \"Live Captions\" groups are ambiguous through the shipped profile: " + Describe(two),
                    IsAmbiguous(two));
            }
        }

        /// <summary>A profile for a Teams-shaped region found by <see cref="SyntheticCaptionsWindow.LiveId"/> (and by
        /// <paramref name="containerName"/> too when it is not null): items the Groups <paramref name="itemDepth"/> levels
        /// down, the speaker and the words by position.</summary>
        private static TeamsCaptionSource.Profile LiveProfile(string name, int itemDepth, string containerName)
        {
            return new TeamsCaptionSource.Profile
            {
                Name = name,
                ContainerType = UIA.ControlType.Group,
                ContainerAutomationId = SyntheticCaptionsWindow.LiveId,
                ContainerName = containerName,
                ItemType = UIA.ControlType.Group,
                ItemDepth = itemDepth,
                SpeakerIndex = 0,
                TextIndex = 1,
            };
        }

        /// <summary>The RuntimeId of the first element under <paramref name="window"/> with this AutomationId, "" when none.</summary>
        private static string RuntimeKeyOf(UIA.AutomationElement window, string automationId)
        {
            UIA.AutomationElement found = window.FindFirst(UIA.TreeScope.Descendants,
                new UIA.PropertyCondition(UIA.AutomationElement.AutomationIdProperty, automationId));
            int[] id = found == null ? null : found.GetRuntimeId();
            return id == null ? "" : string.Join(".", id);
        }

        private static bool OneLine(CaptionRead read, string text)
        {
            return read != null && read.Kind == CaptionReadKind.Lines && read.Lines.Count == 1 && read.Lines[0].Text == text;
        }

        private static bool FailedWith(CaptionRead read, string why)
        {
            return read != null && read.Kind == CaptionReadKind.Unreadable && read.Why == why && read.Lines.Count == 0;
        }

        /// <summary>A profile for a Teams-shaped region found by its control type, its AutomationId and, when it is not null, a
        /// class token, never its Name: items the Groups two levels down, the speaker and the words by position.</summary>
        private static TeamsCaptionSource.Profile ShapedProfile(string name, UIA.ControlType type, string automationId, string classToken)
        {
            return new TeamsCaptionSource.Profile
            {
                Name = name,
                ContainerType = type,
                ContainerAutomationId = automationId,
                ContainerClassToken = classToken,
                ItemType = UIA.ControlType.Group,
                ItemDepth = 2,
                SpeakerIndex = 0,
                TextIndex = 1,
            };
        }

        /// <summary>
        /// The Teams-shaped region at index 0 of <paramref name="teams"/> set back to a Group marked by
        /// <see cref="SyntheticCaptionsWindow.LiveId"/> holding <paramref name="live"/>, held by a source with
        /// <paramref name="held"/>, then changed by <paramref name="reshape"/> on the same element (sentinel rows in it) and
        /// read again at 1 s on the source's fake clock. True when the held read was the live line, the element kept its
        /// RuntimeId (found after by <paramref name="idAfter"/>), the new rows parse under <paramref name="witness"/>, and the
        /// read at 1 s is "none showing" with no sentinel text.
        /// </summary>
        private static bool HeldThenReshaped(SyntheticCaptionsWindow teams, TeamsCaptionSource.Profile held, Action reshape,
            TeamsCaptionSource.Profile witness, string idAfter, string live, string sentinel, out string said)
        {
            teams.ReshapeTeamsRegion(0, System.Windows.Automation.Peers.AutomationControlType.Group, SyntheticCaptionsWindow.LiveId,
                "Live Captions", "SyntheticShaped dp-synthetic-live-class", "Casey", live);
            TimeSpan now = TimeSpan.Zero;
            var source = new TeamsCaptionSource(WindowsOf(teams), new[] { held }, TeamsCaptionSource.LocateEvery,
                delegate { return false; }, delegate { return now; });
            CaptionRead before = ReadOnPool(source);
            string idBefore = RuntimeKeyOf(teams.Element(), SyntheticCaptionsWindow.LiveId);
            reshape();
            string sameId = RuntimeKeyOf(teams.Element(), idAfter);
            CaptionRead refilled = ReadOnPool(new TeamsCaptionSource(WindowsOf(teams), new[] { witness }, TimeSpan.Zero));
            now = TimeSpan.FromSeconds(1);
            CaptionRead after = ReadOnPool(source);
            bool sameElement = idBefore.Length > 0 && idBefore == sameId;
            said = "at 1 s " + Describe(after) + "; before " + Describe(before) + "; WITNESS the same element " + sameElement +
                   ", its new rows parse under a profile naming the new value: " + Describe(refilled);
            return OneLine(before, live) && sameElement && OneLine(refilled, sentinel) &&
                   after != null && after.Kind == CaptionReadKind.NoneShowing && !after.Lines.Any(l => l.Text == sentinel);
        }

        /// <summary>
        /// A source holding <paramref name="window"/>'s region, then reading with every window's RuntimeId read through
        /// <paramref name="runtimeId"/> (<see cref="TeamsCaptionSource.WindowRuntimeIdForDiagnostics"/>): at 1 s, and at 2 s
        /// after the region is taken out of the window. THE 1 S READ IS SETUP: it makes the unknown set the one the last
        /// search recorded, and it cannot tell a search from a held read (both return the line). THE 2 S READ IS THE PROOF:
        /// the second unknown set in a row must still search, so it is "none showing", where a held read would get the
        /// element WPF keeps answering for, with no children. True when the setup read the line and the proof read none.
        /// </summary>
        private static bool UnknownWindowSearches(SyntheticCaptionsWindow window, TeamsCaptionSource.Profile[] profiles,
            Func<UIA.AutomationElement, int[]> runtimeId, string held, out string said)
        {
            TimeSpan now = TimeSpan.Zero;
            var source = new TeamsCaptionSource(WindowsOf(window), profiles, TeamsCaptionSource.LocateEvery,
                delegate { return false; }, delegate { return now; });
            CaptionRead known = ReadOnPool(source);
            CaptionRead first, gone;
            TeamsCaptionSource.WindowRuntimeIdForDiagnostics = runtimeId;
            try
            {
                now = TimeSpan.FromSeconds(1);
                first = ReadOnPool(source);
                window.RemoveRegion();
                now = TimeSpan.FromSeconds(2);
                gone = ReadOnPool(source);
            }
            finally
            {
                TeamsCaptionSource.WindowRuntimeIdForDiagnostics = null;
                window.RestoreRegion();
            }
            said = "the second unknown read in a row, at 2 s, the region taken out: " + Describe(gone) + "; setup: the first unknown read, at 1 s, " +
                   Describe(first) + ", held before " + Describe(known);
            return OneLine(known, held) && OneLine(first, held) && gone != null && gone.Kind == CaptionReadKind.NoneShowing;
        }

        /// <summary>One read with <see cref="TeamsCaptionSource.ElementOnlyCacheForDiagnostics"/> on, so the read of a region
        /// throws (a cache that cannot hand over the region's children).</summary>
        private static CaptionRead ReadWithChildrenWithheld(ICaptionSource source)
        {
            TeamsCaptionSource.ElementOnlyCacheForDiagnostics = true;
            try { return ReadOnPool(source); }
            finally { TeamsCaptionSource.ElementOnlyCacheForDiagnostics = false; }
        }

        /// <summary>
        /// What a held region may return between searches (marathon-1201, captions-r3), through real UI Automation on
        /// synthetic windows and the source's fake clock: only while Teams' windows are the ones the search looked in (and
        /// never while their identity cannot be told), only while the held element is still its profiles' container (each of
        /// its control type, AutomationId, Name and class token changed alone), and a failure said again until the next
        /// search; and two profiles that agree on the words of one region but not on its items are ambiguous. Labels start
        /// "captions reader: held region:" (the last "captions reader: uniqueness:"). Every name and line here is made up.
        /// </summary>
        internal static void RunHeldRegion(Action<string, bool> check)
        {
            const string Live = "the live caption line";
            const string Sentinel = "SENTINEL row of another panel, never a caption";
            const string Held = "a line in the held window";
            const string Other = "a line in another window";
            string failure;
            using (SyntheticCaptionsWindow teams = SyntheticCaptionsWindow.OpenForTeamsShape(out failure))
            using (SyntheticCaptionsWindow heldWindow = teams == null ? null : SyntheticCaptionsWindow.Open(out failure))
            using (SyntheticCaptionsWindow otherWindow = heldWindow == null ? null : SyntheticCaptionsWindow.Open(out failure))
            {
                check("captions reader: held region: three synthetic windows opened (never activated, off screen)" + (failure == null ? "" : ": " + failure),
                    teams != null && heldWindow != null && otherWindow != null);
                if (teams == null || heldWindow == null || otherWindow == null) return;
                TeamsCaptionSource.Profile[] one = { SyntheticCaptionsWindow.Profile() };
                heldWindow.AddLine("Avery", Held);
                otherWindow.AddLine("Blake", Other);
                teams.AddTeamsRegionWithId(SyntheticCaptionsWindow.LiveId, "Live Captions", "Casey", Live);

                // (e) one region, two profiles taking its items at different levels (the rows, and the list wrapping them):
                // the same speaker and words, under different keys.
                TeamsCaptionSource.Profile rows = LiveProfile("synthetic-rows", 2, null);
                TeamsCaptionSource.Profile wrapper = LiveProfile("synthetic-wrapper", 1, null);
                CaptionRead rowsAlone = ReadOnPool(new TeamsCaptionSource(WindowsOf(teams), new[] { rows }, TimeSpan.Zero));
                CaptionRead wrapperAlone = ReadOnPool(new TeamsCaptionSource(WindowsOf(teams), new[] { wrapper }, TimeSpan.Zero));
                CaptionRead keyed = ReadOnPool(new TeamsCaptionSource(WindowsOf(teams), new[] { rows, wrapper }, TimeSpan.Zero));
                bool sameWords = OneLine(rowsAlone, Live) && OneLine(wrapperAlone, Live) &&
                                 rowsAlone.Lines[0].Speaker == "Casey" && wrapperAlone.Lines[0].Speaker == "Casey";
                bool otherKeys = sameWords && rowsAlone.Lines[0].Key.Length > 0 && wrapperAlone.Lines[0].Key.Length > 0 &&
                                 rowsAlone.Lines[0].Key != wrapperAlone.Lines[0].Key;
                check("captions reader: uniqueness: two profiles that read one region to the same speaker and text under different item keys " +
                      "are not readable (ambiguous): " + Describe(keyed) + "; WITNESS each alone: " + Describe(rowsAlone) + " and " +
                      Describe(wrapperAlone) + ", the same words " + sameWords + ", other keys " + otherKeys,
                    IsAmbiguous(keyed) && sameWords && otherKeys);

                // (a) the held element renamed away from its profile and refilled, the same element: never returned as captions.
                // The profile names the AutomationId as well as the Name, so the search still finds the region when a mutant
                // stops Locate testing the Name; it is the re-check of the Name that this check is about.
                TimeSpan aNow = TimeSpan.Zero;
                var renamedSource = new TeamsCaptionSource(WindowsOf(teams), new[] { LiveProfile("synthetic-live", 2, "Live Captions") },
                    TeamsCaptionSource.LocateEvery, delegate { return false; }, delegate { return aNow; });
                CaptionRead before = ReadOnPool(renamedSource);
                string idBefore = RuntimeKeyOf(teams.Element(), SyntheticCaptionsWindow.LiveId);
                teams.RefillTeamsRegion(0, "Transcript", "Sentinel Speaker", Sentinel);
                string idAfter = RuntimeKeyOf(teams.Element(), SyntheticCaptionsWindow.LiveId);
                CaptionRead refilled = ReadOnPool(new TeamsCaptionSource(WindowsOf(teams),
                    new[] { LiveProfile("synthetic-transcript", 2, "Transcript") }, TimeSpan.Zero));
                aNow = TimeSpan.FromSeconds(1);
                CaptionRead renamed = ReadOnPool(renamedSource);
                bool sameElement = idBefore.Length > 0 && idBefore == idAfter;
                check("captions reader: held region: the held element renamed away from its profile and refilled is never returned as captions " +
                      "inside the interval: at 1 s " + Describe(renamed) + "; before " + Describe(before) + "; WITNESS the same element " +
                      sameElement + ", its new rows parse under their own name: " + Describe(refilled),
                    OneLine(before, Live) && sameElement && OneLine(refilled, Sentinel) &&
                    renamed != null && renamed.Kind == CaptionReadKind.NoneShowing && !renamed.Lines.Any(l => l.Text == Sentinel));

                // (a2, a3, a4) each other container test, changed alone on the same held element: its control type, its
                // AutomationId, its class token. Each held profile names that property and the AutomationId, never the Name.
                const string OtherId = "dp-synthetic-other";
                const string Token = "dp-synthetic-live-class";
                string said;
                bool asPane = HeldThenReshaped(teams, ShapedProfile("synthetic-held-type", UIA.ControlType.Group, SyntheticCaptionsWindow.LiveId, null),
                    delegate { teams.ReshapeTeamsRegion(0, System.Windows.Automation.Peers.AutomationControlType.Pane, SyntheticCaptionsWindow.LiveId,
                        "Live Captions", "SyntheticShaped " + Token, "Sentinel Speaker", Sentinel); },
                    ShapedProfile("synthetic-as-pane", UIA.ControlType.Pane, SyntheticCaptionsWindow.LiveId, null), SyntheticCaptionsWindow.LiveId,
                    Live, Sentinel, out said);
                check("captions reader: held region: the held element turned into another control type and refilled is never returned as " +
                      "captions inside the interval: " + said, asPane);
                bool asOtherId = HeldThenReshaped(teams, ShapedProfile("synthetic-held-id", UIA.ControlType.Group, SyntheticCaptionsWindow.LiveId, null),
                    delegate { teams.ReshapeTeamsRegion(0, System.Windows.Automation.Peers.AutomationControlType.Group, OtherId,
                        "Live Captions", "SyntheticShaped " + Token, "Sentinel Speaker", Sentinel); },
                    ShapedProfile("synthetic-as-other-id", UIA.ControlType.Group, OtherId, null), OtherId, Live, Sentinel, out said);
                check("captions reader: held region: the held element given another AutomationId and refilled is never returned as captions " +
                      "inside the interval: " + said, asOtherId);
                bool asNoToken = HeldThenReshaped(teams, ShapedProfile("synthetic-held-class", UIA.ControlType.Group, SyntheticCaptionsWindow.LiveId, Token),
                    delegate { teams.ReshapeTeamsRegion(0, System.Windows.Automation.Peers.AutomationControlType.Group, SyntheticCaptionsWindow.LiveId,
                        "Live Captions", "SyntheticShaped", "Sentinel Speaker", Sentinel); },
                    ShapedProfile("synthetic-without-token", UIA.ControlType.Group, SyntheticCaptionsWindow.LiveId, "SyntheticShaped"),
                    SyntheticCaptionsWindow.LiveId, Live, Sentinel, out said);
                check("captions reader: held region: the held element stripped of its class token and refilled is never returned as captions " +
                      "inside the interval: " + said, asNoToken);

                // (f1) the held region's window drops out of Teams' windows while its element still answers.
                TimeSpan fNow = TimeSpan.Zero;
                SyntheticCaptionsWindow[] fShown = { heldWindow };
                var dropped = new TeamsCaptionSource(delegate { return fShown.Select(w => w.Element()).ToArray(); }, one,
                    TeamsCaptionSource.LocateEvery, delegate { return false; }, delegate { return fNow; });
                CaptionRead fHeld = ReadOnPool(dropped);
                fShown = new[] { otherWindow };
                CaptionRead alive = ReadOnPool(new TeamsCaptionSource(WindowsOf(heldWindow), one, TimeSpan.Zero));
                fNow = TimeSpan.FromSeconds(1);
                CaptionRead moved = ReadOnPool(dropped);
                check("captions reader: held region: a held region whose window is no longer among Teams' windows is not read, and the same read " +
                      "is a fresh search's: at 1 s " + Describe(moved) + "; held before " + Describe(fHeld) + "; WITNESS its element still reads: " +
                      Describe(alive),
                    OneLine(fHeld, Held) && OneLine(alive, Held) && OneLine(moved, Other));

                // (f1b) the zero-match successor of f1: the held region's window is replaced by one with no captions region
                // (the Teams-shaped window, which holds no list), while the former window is still alive and holding text.
                // The search at the change finds nothing; the read after it, the windows now unchanged, must find nothing
                // too, never the former region's line. Here no new region overwrites the hold, so only the search's own
                // clear of the held region keeps the old one from coming back.
                TimeSpan zNow = TimeSpan.Zero;
                SyntheticCaptionsWindow[] zShown = { heldWindow };
                var replaced = new TeamsCaptionSource(delegate { return zShown.Select(w => w.Element()).ToArray(); }, one,
                    TeamsCaptionSource.LocateEvery, delegate { return false; }, delegate { return zNow; });
                CaptionRead zHeld = ReadOnPool(replaced);
                zShown = new[] { teams };
                zNow = TimeSpan.FromSeconds(1);
                CaptionRead zAtChange = ReadOnPool(replaced);
                CaptionRead stillThere = ReadOnPool(new TeamsCaptionSource(WindowsOf(heldWindow), one, TimeSpan.Zero));
                zNow = TimeSpan.FromSeconds(2);
                CaptionRead zAfter = ReadOnPool(replaced);
                check("captions reader: held region: a held region whose window is replaced by one with no captions region is none showing at " +
                      "the change and at the read after it: at 1 s " + Describe(zAtChange) + "; at 2 s " + Describe(zAfter) + "; held before " +
                      Describe(zHeld) + "; WITNESS the former window's element still reads between the two: " + Describe(stillThere),
                    OneLine(zHeld, Held) && OneLine(stillThere, Held) &&
                    zAtChange != null && zAtChange.Kind == CaptionReadKind.NoneShowing &&
                    zAfter != null && zAfter.Kind == CaptionReadKind.NoneShowing);

                // (f2) a window holding a second captions region joins Teams' windows while one is held.
                TimeSpan gNow = TimeSpan.Zero;
                SyntheticCaptionsWindow[] gShown = { heldWindow };
                var joined = new TeamsCaptionSource(delegate { return gShown.Select(w => w.Element()).ToArray(); }, one,
                    TeamsCaptionSource.LocateEvery, delegate { return false; }, delegate { return gNow; });
                CaptionRead gHeld = ReadOnPool(joined);
                gShown = new[] { heldWindow, otherWindow };
                gNow = TimeSpan.FromSeconds(1);
                CaptionRead added = ReadOnPool(joined);
                // ...and the read after it, the windows now unchanged, inside the interval: the search at the change dropped the
                // held region, so this is that search's outcome again, never the old region's lines.
                gNow = TimeSpan.FromSeconds(2);
                CaptionRead stillTwo = ReadOnPool(joined);
                check("captions reader: held region: a window holding a second captions region, added while one is held, makes that same read " +
                      "ambiguous with no lines, and the read after it inside the interval too: at 1 s " + Describe(added) + "; at 2 s " +
                      Describe(stillTwo) + "; held before " + Describe(gHeld),
                    OneLine(gHeld, Held) && IsAmbiguous(added) && IsAmbiguous(stillTwo));

                // (c1) a search that throws (here the read of the one region it found): said again inside the interval, then
                // the next search reads the region.
                TimeSpan cNow = TimeSpan.Zero;
                var failing = new TeamsCaptionSource(WindowsOf(heldWindow), one, TeamsCaptionSource.LocateEvery,
                    delegate { return false; }, delegate { return cNow; });
                CaptionRead cThrown = ReadWithChildrenWithheld(failing);
                cNow = TimeSpan.FromSeconds(1);
                CaptionRead cAgain = ReadOnPool(failing);
                cNow = TeamsCaptionSource.LocateEvery;
                CaptionRead cRead = ReadOnPool(failing);
                check("captions reader: held region: a search that throws is not readable, and so is the read after it inside the interval, " +
                      "with the same reason, until the next search reads the region: " + Describe(cThrown) + "; at 1 s " + Describe(cAgain) +
                      "; at the interval " + Describe(cRead),
                    FailedWith(cThrown, "InvalidOperationException") && FailedWith(cAgain, "InvalidOperationException") &&
                    cAgain.Profile == cThrown.Profile && OneLine(cRead, Held));

                // (d) a held read that throws: said again inside the interval, never "none showing".
                TimeSpan dNow = TimeSpan.Zero;
                var heldFailing = new TeamsCaptionSource(WindowsOf(heldWindow), one, TeamsCaptionSource.LocateEvery,
                    delegate { return false; }, delegate { return dNow; });
                CaptionRead dHeld = ReadOnPool(heldFailing);
                dNow = TimeSpan.FromSeconds(1);
                CaptionRead dThrown = ReadWithChildrenWithheld(heldFailing);
                dNow = TimeSpan.FromSeconds(2);
                CaptionRead dAgain = ReadOnPool(heldFailing);
                check("captions reader: held region: a held read that throws is not readable, and so is the read after it inside the interval, " +
                      "never none showing: at 2 s " + Describe(dAgain) + "; held before " + Describe(dHeld) + "; at 1 s " + Describe(dThrown),
                    OneLine(dHeld, Held) && FailedWith(dThrown, "InvalidOperationException") && FailedWith(dAgain, "InvalidOperationException") &&
                    dAgain.Profile == dThrown.Profile && dThrown.Profile == "synthetic");

                // (c2) the next search drops the remembered failure: finding no region it is "none showing", and so is the
                // read after it inside the interval.
                TimeSpan eNow = TimeSpan.Zero;
                var cleared = new TeamsCaptionSource(WindowsOf(heldWindow), one, TeamsCaptionSource.LocateEvery,
                    delegate { return false; }, delegate { return eNow; });
                CaptionRead eThrown = ReadWithChildrenWithheld(cleared);
                CaptionRead eNone, eAfter;
                heldWindow.RemoveRegion();
                try
                {
                    eNow = TeamsCaptionSource.LocateEvery;
                    eNone = ReadOnPool(cleared);
                    eNow = TeamsCaptionSource.LocateEvery + TimeSpan.FromSeconds(1);
                    eAfter = ReadOnPool(cleared);
                }
                finally { heldWindow.RestoreRegion(); }
                check("captions reader: held region: a search after a failed one clears it: finding no region it says so, and so does the read " +
                      "after it inside the interval: " + Describe(eAfter) + "; the failed search " + Describe(eThrown) + "; the next " + Describe(eNone),
                    FailedWith(eThrown, "InvalidOperationException") && eNone != null && eNone.Kind == CaptionReadKind.NoneShowing &&
                    eAfter != null && eAfter.Kind == CaptionReadKind.NoneShowing);

                // (g1, g2) a window identity that cannot be told: the second unknown read in a row still searches, so a region
                // taken out between the two is "none showing", never the held element read again (WPF keeps answering for
                // it, with no children). The first unknown read is setup only: a search and a held read both return its line.
                bool unreadable = UnknownWindowSearches(heldWindow, one, delegate { throw new UIA.ElementNotAvailableException(); }, Held, out said);
                check("captions reader: held region: a window whose RuntimeId cannot be read, the second such read in a row, still searches " +
                      "rather than reading the held region alone (the first is setup): " + said, unreadable);
                bool empty = UnknownWindowSearches(heldWindow, one, delegate { return new int[0]; }, Held, out said);
                check("captions reader: held region: a window whose RuntimeId comes back empty, the second such read in a row, still searches " +
                      "rather than reading the held region alone (the first is setup): " + said, empty);

                // (b) the residual case: a second region appearing inside the same set of Teams windows is found at the next
                // search, within one locate interval, and the held region's lines are returned until then.
                TimeSpan bNow = TimeSpan.Zero;
                var residual = new TeamsCaptionSource(WindowsOf(heldWindow, teams), one, TeamsCaptionSource.LocateEvery,
                    delegate { return false; }, delegate { return bNow; });
                CaptionRead bHeld = ReadOnPool(residual);
                teams.AddRegion(SyntheticCaptionsWindow.ListId, "Blake", "a second captions region");
                bNow = TimeSpan.FromSeconds(1);
                CaptionRead bInside = ReadOnPool(residual);
                bNow = TeamsCaptionSource.LocateEvery - TimeSpan.FromMilliseconds(1);
                CaptionRead bLast = ReadOnPool(residual);
                bNow = TeamsCaptionSource.LocateEvery;
                CaptionRead bDue = ReadOnPool(residual);
                check("captions reader: held region: a second region appearing inside the same set of Teams windows is found at the next search, " +
                      "the held region's lines returned until then: at 1 s " + Describe(bInside) + "; just before the interval " + Describe(bLast) +
                      "; at the interval " + Describe(bDue) + "; held before " + Describe(bHeld),
                    OneLine(bHeld, Held) && OneLine(bInside, Held) && OneLine(bLast, Held) && IsAmbiguous(bDue));
            }
        }

        /// <summary>Where the captions file goes and what the purge does with it.</summary>
        internal static void RunStore(Action<string, bool> check, string scratch)
        {
            check("captions: the purge never takes a captions file, either layout's name",
                !CaptureStore.IsEphemeral(@"c:\x\recording.captions.txt") && !CaptureStore.IsEphemeral(@"c:\x\2026-11-25 14-08 Sync.captions.txt") &&
                !CaptureStore.NamesThisModuleWrites("recording.captions.txt", true));

            DateTimeOffset at = new DateTimeOffset(2026, 11, 25, 14, 8, 0, TimeSpan.Zero);
            var perCapture = new CaptureStore(Path.Combine(scratch, "per"), FolderLayout.PerCapture);
            CapturePaths one = perCapture.NewCapture("Sync", at);
            var byDate = new CaptureStore(Path.Combine(scratch, "date"), FolderLayout.ByDate);
            CapturePaths first = byDate.NewCapture("Sync", at);
            check("captions: the file sits beside the transcript, recording.captions.txt per capture and <name>.captions.txt by date",
                one.Captions == Path.Combine(one.Directory, "recording.captions.txt") &&
                first.Captions == Path.Combine(first.Directory, first.BaseName + ".captions.txt") &&
                Path.GetDirectoryName(first.Captions) == Path.GetDirectoryName(first.Transcript));

            CapturePaths free = byDate.NewCapture("Sync", at);
            File.WriteAllText(first.Captions, "synthetic");
            CapturePaths second = byDate.NewCapture("Sync", at);
            check("captions: by date, a captions file alone keeps its name from the next capture in the same minute",
                free.BaseName == first.BaseName && second.BaseName == first.BaseName + " (2)");

            // The purge, on a capture four days old: the audio goes, the captions and the transcript stay.
            var aged = new CaptureStore(Path.Combine(scratch, "aged"), FolderLayout.PerCapture);
            CapturePaths old = aged.NewCapture("Sync", DateTimeOffset.Now.AddDays(-4));
            DateTime fourDaysAgo = DateTime.UtcNow.AddDays(-4);
            foreach (string file in new[] { old.Audio, old.Captions, old.Transcript })
            {
                File.WriteAllText(file, "synthetic");
                File.SetLastWriteTimeUtc(file, fourDaysAgo);
            }
            Directory.SetLastWriteTimeUtc(old.Directory, fourDaysAgo);
            Directory.SetCreationTimeUtc(old.Directory, fourDaysAgo);
            DeletionReport report = aged.Purge();
            check("captions: the 72-hour purge takes a capture's audio and keeps its captions, as it keeps the transcript",
                report.AudioFiles == 1 && !File.Exists(old.Audio) && File.Exists(old.Captions) && File.Exists(old.Transcript));

            var byDatePartial = new CaptureStore(Path.Combine(scratch, "date-partial"), FolderLayout.ByDate);
            CapturePaths staged = byDatePartial.NewCapture("Sync", at);
            File.WriteAllText(staged.Captions + ".partial", "synthetic");
            CapturePaths afterStaged = byDatePartial.NewCapture("Sync", at);
            check("captions: by date, a captions staging copy left behind also keeps its name from the next capture",
                afterStaged.BaseName == staged.BaseName + " (2)" && CaptureStore.CaptionsPartialSuffix == ".captions.txt.partial");

            string blocked = Path.Combine(scratch, "blocked.captions.txt");
            Directory.CreateDirectory(blocked);   // a folder where the file should go: the move over it fails
            string failure = RemembranceModule.WriteCaptionsText(blocked, "synthetic");
            check("captions: a captions write that fails removes its staging copy and says why by type: " + (failure ?? "(written)"),
                failure != null && !File.Exists(blocked + ".partial"));

            check("captions: the summary, follow-up and prompt boundary knows a captions file and its staging copy, in any case, and nothing else",
                CaptureStore.IsCaptionsPath(@"c:\x\recording.captions.txt") && CaptureStore.IsCaptionsPath(@"c:\x\2026-11-25 14-08 Sync.CAPTIONS.TXT") &&
                CaptureStore.IsCaptionsPath(@"c:\x\recording.captions.txt.partial") && !CaptureStore.IsCaptionsPath(@"c:\x\notes.txt") &&
                !CaptureStore.IsCaptionsPath(@"c:\x\recording.transcript.txt") && !CaptureStore.IsCaptionsPath(@"c:\x\captions notes.txt"));
            string captionsFile = Path.Combine(scratch, "prompt.captions.txt");
            string notesFile = Path.Combine(scratch, "notes.txt");
            File.WriteAllText(captionsFile, "synthetic caption text");
            File.WriteAllText(notesFile, "synthetic prompt text");
            string problem, notesProblem;
            string asPrompt = SummaryPrompt.ReadPromptFile(captionsFile, out problem);
            string notesPrompt = SummaryPrompt.ReadPromptFile(notesFile, out notesProblem);
            check("captions: a captions file chosen as a prompt is refused, so the summary goes out on the built-in prompt; WITNESS an ordinary .txt is read: " + problem,
                asPrompt == null && problem != null && problem.Contains("live captions file") && SummaryPrompt.ProblemWord(problem) == "captions" &&
                notesPrompt == "synthetic prompt text" && notesProblem == null);
        }

        internal static void RunLog(Action<string, bool> check)
        {
            // ---- one line stays one line ----
            var log = new CaptionLog();
            log.Apply(Show(L("Avery", "Thanks")), S(1), true);
            log.Apply(Show(L("Avery", "Thanks for join")), S(2), true);
            log.Apply(Show(L("Avery", "Thanks for joining everyone.")), S(3), true);
            List<CaptionLog.Entry> lines = Lines(log);
            check("captions: a line that grows word by word is one line, at the time it first appeared, with its final text",
                lines.Count == 1 && lines[0].Text == "Thanks for joining everyone." && lines[0].At == S(1) && lines[0].Revisions == 2);

            log = new CaptionLog();
            log.Apply(Show(K("k1", "Blake", "the schedule moves to next week")), S(5), true);
            log.Apply(Show(K("k1", "Blake", "the schedule moved to next week")), S(6), true);
            check("captions: a word corrected in place replaces the old word, and the superseded wording is not kept",
                Texts(log) == "the schedule moved to next week" &&
                !log.Render("Synthetic", null, S(7)).Contains("moves to next week"));

            log = new CaptionLog();
            log.Apply(Show(L("Blake", "the schedule moves to next week")), S(5), true);
            log.Apply(Show(L("Blake", "the schedule moved to next week")), S(6), true);
            check("captions: without RuntimeIds, a correction in the middle of a line is still that line",
                Texts(log) == "the schedule moved to next week");

            log = new CaptionLog();
            log.Apply(Show(K("k1", "Avery", "hello there")), S(1), true);
            log.Apply(Show(K("k1", "Avery", "good morning everyone")), S(2), true);
            check("captions: a line whose whole text Teams rewrites stays one line when its RuntimeId is the same",
                Texts(log) == "good morning everyone" &&
                !log.Entries.Any(e => e.Kind == CaptionLog.EntryKind.MissingMarker));

            // ---- lines scroll ----
            log = new CaptionLog();
            log.Apply(Show(L("Avery", "first line here"), L("Blake", "second line here"), L("Avery", "third line here")), S(1), true);
            log.Apply(Show(L("Blake", "second line here"), L("Avery", "third line here now"), L("Blake", "fourth line here")), S(2), true);
            check("captions: lines that scroll off the top are kept, and only the new line at the bottom is added",
                Texts(log) == "first line here|second line here|third line here now|fourth line here");

            log = new CaptionLog();
            log.Apply(Show(K("k1", "Avery", "first line here"), K("k2", "Blake", "second line here")), S(1), true);
            log.Apply(Show(K("k9", "Avery", "first line here"), K("k8", "Blake", "second line here"), K("k7", "Avery", "third")), S(2), true);
            check("captions: a re-rendered region whose RuntimeIds are all new is aligned by text, with no line twice",
                Texts(log) == "first line here|second line here|third");

            log = new CaptionLog();
            log.Apply(Show(L("Avery", "Yes.")), S(1), true);
            log.Apply(Show(L("Avery", "Yes."), L("Avery", "Yes.")), S(2), true);
            check("captions: the same short reply said twice is two lines", Lines(log).Count == 2);

            log = new CaptionLog();
            log.Apply(Show(L("Avery", "one thing"), L("", "said without a name")), S(1), true);
            string named = log.Render("Synthetic", null, S(2));
            check("captions: each line keeps its own speaker, and a line Teams showed with no name says so",
                named.Contains("] Avery: one thing") && named.Contains("] " + CaptionLog.NoNameShown + ": said without a name"));

            log = new CaptionLog();
            log.Apply(Show(L("Avery", "  spread \r\n over   two\tlines  ")), S(1), true);
            check("captions: a line's whitespace and line breaks fold to single spaces", Texts(log) == "spread over two lines");

            // ---- markers ----
            log = new CaptionLog();
            log.Apply(Show(L("Avery", "already here")), S(1), true);
            check("captions: lines already on screen at the first read come after a marker saying anything before is not here",
                log.Entries.Count == 2 && log.Entries[0].Kind == CaptionLog.EntryKind.StartMarker);

            log = new CaptionLog();
            log.Apply(Show(), S(1), true);
            log.Apply(Show(L("Avery", "spoken after reading began")), S(2), true);
            check("captions: when the region is empty at the first read, the lines that follow need no marker",
                log.Entries.Count == 1 && log.Entries[0].Kind == CaptionLog.EntryKind.Line && log.State == CaptionState.Reading);

            log = new CaptionLog();
            log.Apply(Show(L("Avery", "alpha beta gamma"), L("Blake", "delta epsilon")), S(1), true);
            log.Apply(Show(L("Avery", "nothing alike"), L("Blake", "entirely different words")), S(2), true);
            check("captions: when everything on screen changed between two reads, a marker says lines may be missing",
                log.Entries.Count(e => e.Kind == CaptionLog.EntryKind.MissingMarker) == 1 && Lines(log).Count == 4);

            // ---- gaps ----
            log = new CaptionLog();
            log.Apply(Show(L("Avery", "before")), S(1), true);
            log.Apply(CaptionRead.NoneShowing(), S(2), true);
            log.Apply(Show(L("Avery", "before")), S(3), true);
            check("captions: one read with no captions is not a gap", log.GapCount == 0 && log.State == CaptionState.Reading);

            log.Apply(CaptionRead.NoneShowing(), S(4), true);
            check("captions: WITNESS the first read of a closed pane changes nothing yet", log.GapCount == 0 && log.State == CaptionState.Reading);
            log.Apply(CaptionRead.NoneShowing(), S(5), true);
            log.Apply(CaptionRead.NoneShowing(), S(6), true);
            CaptionState during = log.State;
            log.Apply(Show(L("Avery", "before"), L("Blake", "after the pane came back")), S(8), true);
            string gapped = log.Render("Synthetic", null, S(9));
            check("captions: a closed captions pane is a gap from its first read to the read that saw captions again",
                during == CaptionState.NotShowing && log.GapCount == 1 &&
                gapped.Contains("[00:00:04 to 00:00:08] Gap: no captions could be found in Teams."));
            check("captions: lines Teams shows again when the pane comes back are not added twice",
                Texts(log) == "before|after the pane came back" && !log.Entries.Any(e => e.Kind == CaptionLog.EntryKind.MissingMarker));

            log = new CaptionLog();
            log.Apply(Show(L("Avery", "readable")), S(1), true);
            log.Apply(CaptionRead.Unreadable(CaptionRead.LayoutWhy, "synthetic"), S(2), true);
            log.Apply(CaptionRead.Unreadable(CaptionRead.LayoutWhy, "synthetic"), S(3), true);
            bool notYet = log.GapCount == 0;
            log.Apply(CaptionRead.Unreadable(CaptionRead.LayoutWhy, "synthetic"), S(4), true);
            check("captions: a region that will not parse is \"not readable\" after three reads, from the first of them",
                notYet && log.State == CaptionState.NotReadable && log.LastWhy == CaptionRead.LayoutWhy &&
                log.Render("Synthetic", null, S(5)).Contains("[00:00:02 to 00:00:05, still going] Gap: Teams' captions were not in a layout Remembrance knows (Teams may have changed how its window is built)."));

            log = new CaptionLog();
            for (int i = 1; i <= 3; i++) log.Apply(CaptionRead.Unreadable("COMException", ""), S(i), true);
            string failedRead = log.Render("x", null, S(4));
            log = new CaptionLog();
            log.Apply(CaptionRead.NoClient(CaptionRead.NoWindowWhy), S(1), true);
            log.Apply(CaptionRead.NoClient(CaptionRead.NoWindowWhy), S(2), true);
            string noWindowGap = log.Render("x", null, S(3));
            check("captions: each gap says only what the read established: a failed read is a failed read, and no window is not \"not running\"",
                failedRead.Contains("Gap: Remembrance could not read Teams' captions (the read failed: COMException).") &&
                !failedRead.Contains("changed") && log.State == CaptionState.NoWindow &&
                noWindowGap.Contains("Gap: Teams was running, but Remembrance found no Teams window to read.") && !noWindowGap.Contains("not running"));

            log = new CaptionLog();
            for (int i = 1; i <= 3; i++) log.Apply(CaptionRead.Unreadable(CaptionRead.NoProfileWhy, ""), S(i), true);
            check("captions: with no layout profile, the gap says this version cannot read Teams' captions yet",
                log.State == CaptionState.NotReadable &&
                log.Render("x", null, S(4)).Contains("Gap: Remembrance could not read Teams' captions (this version does not know how Teams lays them out yet)."));

            log = new CaptionLog();
            log.Apply(Show(L("Avery", "one")), S(1), true);
            int v1 = log.Version;
            log.Apply(Show(L("Avery", "one")), S(2), true);
            int v2 = log.Version;
            log.Apply(Show(L("Avery", "one more")), S(3), true);
            check("captions: the file's version moves on a revision and stays put on a read that changes nothing",
                v1 > 0 && v2 == v1 && log.Version > v2);

            log = new CaptionLog();
            log.Apply(CaptionRead.Unreadable(CaptionRead.StalledWhy, ""), S(10), true);
            check("captions: a read Teams does not answer is a gap at once, worded as Teams not answering",
                log.State == CaptionState.Stalled && log.Render("x", null, S(11)).Contains("(Teams did not answer)"));

            log = new CaptionLog();
            log.Apply(CaptionRead.NoClient(), S(1), null);
            log.Apply(CaptionRead.NoClient(), S(2), null);
            check("captions: no Teams window is a gap that says Teams was not running",
                log.State == CaptionState.NoTeams && log.Render("x", null, S(3)).Contains("Gap: Teams was not running."));

            log = new CaptionLog();
            log.Apply(CaptionRead.NoneShowing(), S(1), false);
            log.Apply(CaptionRead.NoneShowing(), S(2), false);
            var waiting = new CaptionLog();
            waiting.Apply(CaptionRead.NoneShowing(), S(1), null);
            waiting.Apply(CaptionRead.NoneShowing(), S(2), null);
            string micIdle = log.Render("x", null, S(3));
            string[] saidForMissingRegion =
            {
                micIdle, RemembranceModule.CaptionsWaitingLine, RemembranceModule.CaptionsMicIdleLine,
                RemembranceModule.DescribeCaptionCheck(CaptionRead.NoneShowing(), false),
                RemembranceModule.DescribeCaptionCheck(CaptionRead.NoneShowing(), true),
                RemembranceModule.CaptionLogPhrase(CaptionState.NotInCall, "", ""),
            };
            check("captions: a missing region with Teams off the microphone is said as both findings, never as \"not in a call\" or \"Teams has changed\"; with that record unreadable it is waiting",
                log.State == CaptionState.NotInCall &&
                micIdle.Contains("Gap: no captions could be found in Teams, and Teams was not using the microphone.") &&
                RemembranceModule.DescribeCaptionCheck(CaptionRead.NoneShowing(), false).Contains("Teams is not using the microphone") &&
                saidForMissingRegion.All(t => !t.Contains("not in a call") && !t.Contains("has changed") && !t.Contains("may have changed")) &&
                waiting.State == CaptionState.Waiting);

            log = new CaptionLog();
            log.Apply(CaptionRead.NoneShowing(), S(1), true);
            log.Apply(CaptionRead.NoneShowing(), S(2), true);
            log.End(S(60));
            string empty = log.Render("Synthetic", null, S(60));
            check("captions: a recording with no caption ever read still says why, and is never an empty file",
                empty.Contains("[00:00:01 to 00:01:00] Gap: no captions could be found in Teams.") &&
                empty.Contains("No caption lines were read during this recording; the lines above say why.") &&
                empty.Contains("0 lines read, 1 gap. Reading ended when the recording stopped, at 00:01:00."));

            // ---- off and on, the trim, the end ----
            log = new CaptionLog();
            log.Apply(Show(L("Avery", "while on")), S(1), true);
            log.TurnOff(S(10));
            log.Apply(Show(L("Avery", "while on"), L("Blake", "said while off")), S(11), true);
            bool offIgnored = Texts(log) == "while on" && log.State == CaptionState.Off;
            log.TurnOn(S(20));
            log.Apply(Show(L("Blake", "said while off"), L("Avery", "back on")), S(21), true);
            string offOn = log.Render("Synthetic", null, S(22));
            check("captions: turned off, nothing is read; turned on again, a marker says what was said meanwhile is not here",
                offIgnored && offOn.Contains("[00:00:10] Reading captions was turned off here.") &&
                offOn.Contains("[00:00:21] Reading captions was turned on again here;") && Lines(log).Count == 3);

            log = new CaptionLog();
            log.Apply(Show(L("Avery", "inside the meeting")), S(10), true);
            log.Apply(CaptionRead.NoneShowing(), S(20), true);
            log.Apply(CaptionRead.NoneShowing(), S(21), true);
            log.Apply(Show(L("Blake", "after the meeting looked over")), S(50), true);
            log.Cut(S(30));
            log.End(S(55));
            string cut = log.Render("Synthetic", null, S(55));
            check("captions: the meeting-end trim cuts the captions where it cuts the audio, and says so",
                Texts(log) == "inside the meeting" && cut.Contains("[00:00:20 to 00:00:30] Gap:") &&
                cut.Contains("[00:00:30] The recording's audio was cut here") && cut.Contains("stopped, at 00:00:30."));

            log = new CaptionLog();
            log.Apply(Show(K("k1", "Avery", "kept before the cut")), S(1), true);
            log.Apply(Show(K("k1", "Avery", "kept before the cut"), K("k2", "Blake", "first words")), S(2), true);
            log.Apply(Show(K("k1", "Avery", "kept before the cut"), K("k2", "Casey Later", "first words corrected after the cut")), S(5), true);
            log.Cut(S(3));
            string revisedCut = log.Render("Synthetic", null, S(6));
            check("captions: a line corrected after the meeting-end cut is dropped whole, its later words and speaker with it",
                Texts(log) == "kept before the cut" && !revisedCut.Contains("Casey Later") && !revisedCut.Contains("corrected after the cut") &&
                !revisedCut.Contains("first words") && revisedCut.Contains("] Avery: kept before the cut"));

            // ---- the file's own words ----
            log = new CaptionLog();
            log.Apply(Show(L("Avery", "a line")), S(3725), true);
            string file = log.Render("Design review", new DateTimeOffset(2026, 11, 25, 14, 8, 0, TimeSpan.Zero), S(3726));
            string[] head = file.Split(new[] { "\r\n" }, StringSplitOptions.None);
            check("captions: the file is headed as captions, not a transcript, and never calls itself one",
                head[0] == "Design review (live captions)" && head[1].StartsWith("Recorded: ", StringComparison.Ordinal) &&
                head[2] == CaptionLog.SourceLine && head[3] == CaptionLog.NotATranscript &&
                !file.Contains("Transcribed:") && !file.Contains("Transcript"));
            check("captions: times are hours, minutes and seconds from the recording's start; a file written mid-recording says so",
                file.Contains("[01:02:05] Avery: a line") && file.Contains("Still reading at 01:02:06, when this was written."));
        }
    }
}
