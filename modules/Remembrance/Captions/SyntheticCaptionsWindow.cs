using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;

using DesktopAICompanion.RemembranceModule.CaptionReader;

namespace DesktopAICompanion.RemembranceModule
{
    /// <summary>
    /// SELF-TEST ONLY: a window built the way a caption profile describes, for the real <see cref="TeamsCaptionSource"/> to
    /// read through real UI Automation without Teams (N-remembrance-captions-01, lane bl/f). Its lines are made up. It runs
    /// on a thread of its own with its own dispatcher, as a real app's window does, while the reader runs on a pool thread.
    ///
    /// IT NEVER TAKES FOCUS: shown without activation, off screen, borderless, with no taskbar button, and nothing is ever
    /// sent to it as input; the test changes it through its own dispatcher. A machine in use, a game included, sees nothing.
    /// </summary>
    internal sealed class SyntheticCaptionsWindow : IDisposable
    {
        internal const string ListId = "dp-synthetic-captions";
        internal const string SpeakerId = "dp-synthetic-speaker";
        internal const string TextId = "dp-synthetic-text";
        /// <summary>A chat-shaped region's list: the same items as the captions, under an id no captions profile selects.</summary>
        internal const string ChatId = "dp-synthetic-chat";
        /// <summary>A Teams-shaped region given an AutomationId as well as its Name, so a profile can find it by the id
        /// whatever its Name says (<see cref="AddTeamsRegionWithId"/>).</summary>
        internal const string LiveId = "dp-synthetic-live";

        /// <summary>The profile this window is built to: a List of ListItems, each holding a speaker Text and a text Text,
        /// marked by AutomationId.</summary>
        internal static TeamsCaptionSource.Profile Profile()
        {
            return new TeamsCaptionSource.Profile
            {
                Name = "synthetic",
                ContainerType = ControlType.List,
                ContainerAutomationId = ListId,
                ItemType = ControlType.ListItem,
                ItemDepth = 1,
                SpeakerAutomationId = SpeakerId,
                TextAutomationId = TextId,
            };
        }

        /// <summary>The same window read as a grouped layout, its list found by a ClassName token (WPF names a ListBox's
        /// element "ListBox") rather than an AutomationId: a speaker-only item heads the text-only items after it.</summary>
        internal static TeamsCaptionSource.Profile GroupedProfile()
        {
            return new TeamsCaptionSource.Profile
            {
                Name = "synthetic-grouped",
                ContainerType = ControlType.List,
                ContainerClassToken = "ListBox",
                ItemType = ControlType.ListItem,
                ItemDepth = 1,
                SpeakerAutomationId = SpeakerId,
                TextAutomationId = TextId,
                Grouped = true,
            };
        }

        /// <summary>The same region found another way, by the ClassName token rather than the AutomationId, and read alike.</summary>
        internal static TeamsCaptionSource.Profile ClassProfile()
        {
            TeamsCaptionSource.Profile profile = Profile();
            profile.Name = "synthetic-by-class";
            profile.ContainerAutomationId = null;
            profile.ContainerClassToken = "ListBox";
            return profile;
        }

        /// <summary>The same region read differently: the speaker and the text swapped, so every line parses and none agrees.</summary>
        internal static TeamsCaptionSource.Profile SwappedProfile()
        {
            TeamsCaptionSource.Profile profile = Profile();
            profile.Name = "synthetic-swapped";
            profile.SpeakerAutomationId = TextId;
            profile.TextAutomationId = SpeakerId;
            return profile;
        }

        private Window _window;
        private Action _closeDisplay;
        private ListBox _list;
        /// <summary>The window's content when it was opened for several regions: the captions list first, then each added.</summary>
        private StackPanel _regions;
        private Dispatcher _dispatcher;
        private Thread _thread;

        public IntPtr Handle { get; private set; }
        internal string AbandonedCloseFailure { get; private set; }

        /// <summary>The window, open and laid out; null with <paramref name="failure"/> saying why (by exception type).</summary>
        public static SyntheticCaptionsWindow Open(out string failure) { return Open(false, false, out failure); }

        /// <summary>The same, its captions list inside a panel that <see cref="AddRegion"/> adds further lists to, so the
        /// captions list never moves (a held region stays the element it was).</summary>
        public static SyntheticCaptionsWindow OpenForSeveralRegions(out string failure) { return Open(true, false, out failure); }

        /// <summary>An empty window that <see cref="AddTeamsRegion"/> adds regions built to Teams' own shape to, with no
        /// captions list of its own.</summary>
        public static SyntheticCaptionsWindow OpenForTeamsShape(out string failure) { return Open(true, true, out failure); }

        private static SyntheticCaptionsWindow Open(bool several, bool teamsShape, out string failure)
        {
            return Open(TimeSpan.FromSeconds(20), null, window => window.Show(several, teamsShape),
                null, out _, out failure);
        }

        // Show registers the display's Close on this STA before publishing ownership to the caller.
        internal static SyntheticCaptionsWindow Open(TimeSpan timeout, Action beforeOpen, Action<SyntheticCaptionsWindow> show,
            Action beforeWait, out Thread worker, out string failure)
        {
            var made = new SyntheticCaptionsWindow();
            var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            worker = made._thread = new Thread(delegate()
            {
                try
                {
                    beforeOpen?.Invoke();
                    if (ready.Task.IsCanceled) return;
                    show(made);
                    made._dispatcher = Dispatcher.CurrentDispatcher;
                    // Publish ownership before pumping. If timeout won during Show, this STA owns cleanup.
                    if (ready.TrySetResult(null)) { Dispatcher.Run(); return; }
                }
                catch (Exception ex) { ready.TrySetResult(ex.GetType().Name); }
                try { made._closeDisplay?.Invoke(); }
                catch (Exception ex)
                {
                    made.AbandonedCloseFailure = ex.GetType().Name;
                    // The opener may already have returned its timeout; report a later failure on the owning STA.
                    try { Trace.TraceWarning("Remembrance captions self-test: abandoned display close failed ({0}).", made.AbandonedCloseFailure); }
                    catch (Exception) { } // A failing trace listener must not throw out of the background thread.
                }
            });
            worker.SetApartmentState(ApartmentState.STA);
            worker.IsBackground = true;
            worker.Start();
            beforeWait?.Invoke();
            if (!ready.Task.Wait(timeout) && ready.TrySetCanceled())
            {
                failure = "the window did not open within " + timeout.TotalSeconds + " s";
                return null;
            }
            failure = ready.Task.Result;
            if (failure != null) return null;
            if (made.Handle == IntPtr.Zero)
            {
                failure = "the window has no handle";
                made.Dispose();
                return null;
            }
            made.Settle();
            return made;
        }

        // The nonvisual trial registers its own display. The worker follows the same cleanup path for either display.
        internal void OwnDisplay(Action close) { _closeDisplay = close; }

        // Observe the real close while its STA is still running, before teardown could raise Closed independently.
        internal void ShowForTimeoutCheck(EventHandler closed, Action afterRegisteredClose)
        {
            Show(false, false);
            _window.Closed += closed;
            Action registeredClose = _closeDisplay;
            OwnDisplay(() =>
            {
                registeredClose();
                afterRegisteredClose();
            });
        }

        private void Show(bool several, bool teamsShape)
        {
            _list = new ListBox();
            AutomationProperties.SetAutomationId(_list, ListId);
            VirtualizingPanel.SetIsVirtualizing(_list, false);
            UIElement content = _list;
            if (several)
            {
                _regions = new StackPanel();
                if (!teamsShape) _regions.Children.Add(_list);
                content = _regions;
            }
            _window = new Window
            {
                Title = "Remembrance captions self-test",
                Width = 360,
                Height = 240,
                Left = -4000,
                Top = -4000,
                WindowStartupLocation = WindowStartupLocation.Manual,
                WindowStyle = WindowStyle.None,
                ShowActivated = false,
                ShowInTaskbar = false,
                Focusable = false,
                Content = content,
            };
            OwnDisplay(_window.Close);
            _window.Show();
            Handle = new WindowInteropHelper(_window).Handle;
        }

        /// <summary>The window as UI Automation sees it.</summary>
        public AutomationElement Element() { return AutomationElement.FromHandle(Handle); }

        public void AddLine(string speaker, string text)
        {
            Change(delegate
            {
                var speakerBlock = new TextBlock { Text = speaker };
                AutomationProperties.SetAutomationId(speakerBlock, SpeakerId);
                var textBlock = new TextBlock { Text = text };
                AutomationProperties.SetAutomationId(textBlock, TextId);
                var panel = new StackPanel();
                panel.Children.Add(speakerBlock);
                panel.Children.Add(textBlock);
                _list.Items.Add(new ListBoxItem { Content = panel });
            });
        }

        /// <summary>Another list beside the captions list, in a window opened for several regions, built the same way and
        /// holding one line: under <see cref="ListId"/> a second captions region, under <see cref="ChatId"/> a chat-shaped one.</summary>
        public void AddRegion(string automationId, string speaker, string text)
        {
            Change(delegate
            {
                if (_regions == null) throw new InvalidOperationException("the window was not opened for several regions");
                var list = new ListBox();
                AutomationProperties.SetAutomationId(list, automationId);
                VirtualizingPanel.SetIsVirtualizing(list, false);
                var speakerBlock = new TextBlock { Text = speaker };
                AutomationProperties.SetAutomationId(speakerBlock, SpeakerId);
                var textBlock = new TextBlock { Text = text };
                AutomationProperties.SetAutomationId(textBlock, TextId);
                var panel = new StackPanel();
                panel.Children.Add(speakerBlock);
                panel.Children.Add(textBlock);
                list.Items.Add(new ListBoxItem { Content = panel });
                _regions.Children.Add(list);
            });
        }

        /// <summary>
        /// A region built to the shape the owner's selector check saw in Teams 26304 with captions at the bottom (marathon-1201):
        /// a Group named <paramref name="name"/> holding, in order, a Slider with no children, a list Group, and five Buttons
        /// with no children; the list holds an empty Group before each item Group, and each item Group exactly two Text
        /// elements, the speaker then the words. Only the shape and Teams' own label come from Teams; every name and word is
        /// the caller's, and made up.
        /// </summary>
        public void AddTeamsRegion(string name, params string[] speakerThenWords) { AddTeamsRegionWithId(null, name, speakerThenWords); }

        /// <summary>The same region, also marked by <paramref name="automationId"/> when it is not null.</summary>
        public void AddTeamsRegionWithId(string automationId, string name, params string[] speakerThenWords)
        {
            Change(delegate
            {
                if (_regions == null) throw new InvalidOperationException("the window was not opened for several regions");
                var region = new Shaped(AutomationControlType.Group);
                if (automationId != null) AutomationProperties.SetAutomationId(region, automationId);
                AutomationProperties.SetName(region, name);
                FillTeamsShape(region, speakerThenWords);
                _regions.Children.Add(region);
            });
        }

        /// <summary>The region at <paramref name="index"/> among those added, KEPT AS THE SAME ELEMENT (so the same RuntimeId),
        /// renamed to <paramref name="name"/> and its children replaced by the same shape holding other lines: what a panel
        /// that stops being the captions and starts showing something else looks like to a reader holding it.</summary>
        public void RefillTeamsRegion(int index, string name, params string[] speakerThenWords)
        {
            Change(delegate
            {
                var region = (Shaped)_regions.Children[index];
                AutomationProperties.SetName(region, name);
                region.Children.Clear();
                FillTeamsShape(region, speakerThenWords);
            });
        }

        /// <summary>The region at <paramref name="index"/> among those added, KEPT AS THE SAME ELEMENT, given this control type,
        /// AutomationId, Name and ClassName, and its children replaced by the observed shape holding these lines: each of the
        /// container's properties a profile can test, changed on the element a reader holds.</summary>
        public void ReshapeTeamsRegion(int index, AutomationControlType type, string automationId, string name, string className,
            params string[] speakerThenWords)
        {
            Change(delegate
            {
                var region = (Shaped)_regions.Children[index];
                region.Type = type;
                region.ClassName = className;
                AutomationProperties.SetAutomationId(region, automationId);
                AutomationProperties.SetName(region, name);
                region.Children.Clear();
                FillTeamsShape(region, speakerThenWords);
            });
        }

        private static void FillTeamsShape(Shaped region, string[] speakerThenWords)
        {
            region.Children.Add(new Shaped(AutomationControlType.Slider));
            var list = new Shaped(AutomationControlType.Group);
            for (int i = 0; i + 1 < speakerThenWords.Length; i += 2)
            {
                list.Children.Add(new Shaped(AutomationControlType.Group));
                var item = new Shaped(AutomationControlType.Group);
                item.Children.Add(new TextBlock { Text = speakerThenWords[i] });
                item.Children.Add(new TextBlock { Text = speakerThenWords[i + 1] });
                list.Children.Add(item);
            }
            region.Children.Add(list);
            for (int b = 0; b < 5; b++) region.Children.Add(new Shaped(AutomationControlType.Button));
        }

        /// <summary>A panel UI Automation sees as one element of a chosen control type, named by AutomationProperties.Name,
        /// with its children's elements under it. Teams' own Groups, Slider and Buttons are not WPF controls, and a WPF
        /// control of the same type would bring children of its own template.</summary>
        private sealed class Shaped : StackPanel
        {
            /// <summary>The control type and ClassName UI Automation reports, read at each ask, so <see
            /// cref="ReshapeTeamsRegion"/> can change them on the same element. Set on the window's thread only.</summary>
            public AutomationControlType Type { get; set; }
            public string ClassName { get; set; } = "SyntheticShaped";

            public Shaped(AutomationControlType type) { Type = type; }

            protected override AutomationPeer OnCreateAutomationPeer() { return new ShapedPeer(this); }
        }

        private sealed class ShapedPeer : FrameworkElementAutomationPeer
        {
            private readonly Shaped _owner;

            public ShapedPeer(Shaped owner) : base(owner) { _owner = owner; }

            protected override AutomationControlType GetAutomationControlTypeCore() { return _owner.Type; }

            protected override string GetClassNameCore() { return _owner.ClassName; }
        }

        /// <summary>An item holding only a speaker, which heads the items after it in a grouped layout.</summary>
        public void AddHeader(string speaker) { AddItem(speaker, SpeakerId); }

        /// <summary>An item holding only a text, under the last header in a grouped layout.</summary>
        public void AddContinuation(string text) { AddItem(text, TextId); }

        private void AddItem(string words, string automationId)
        {
            Change(delegate
            {
                var block = new TextBlock { Text = words };
                AutomationProperties.SetAutomationId(block, automationId);
                var panel = new StackPanel();
                panel.Children.Add(block);
                _list.Items.Add(new ListBoxItem { Content = panel });
            });
        }

        /// <summary>The text of line <paramref name="index"/> rewritten in place, as Teams corrects a line.</summary>
        public void SetText(int index, string text)
        {
            Change(delegate { TextOf(index).Text = text; });
        }

        /// <summary>Every text's AutomationId changed: the region is still there and no longer matches the profile, which is
        /// what a changed layout looks like.</summary>
        public void Restructure()
        {
            Change(delegate
            {
                foreach (object item in _list.Items)
                    foreach (UIElement child in ((StackPanel)((ListBoxItem)item).Content).Children)
                        if (AutomationProperties.GetAutomationId(child) == TextId)
                            AutomationProperties.SetAutomationId(child, "dp-synthetic-renamed");
            });
        }

        /// <summary>The captions region taken out of the window, as closing Teams' captions pane does; and put back.</summary>
        public void RemoveRegion() { Change(delegate { _window.Content = new TextBlock { Text = "no captions here" }; }); }
        public void RestoreRegion() { Change(delegate { _window.Content = _list; }); }

        private TextBlock TextOf(int index)
        {
            var panel = (StackPanel)((ListBoxItem)_list.Items[index]).Content;
            return (TextBlock)panel.Children[1];
        }

        private void Change(Action change)
        {
            _dispatcher.Invoke(change);
            Settle();
        }

        /// <summary>Wait until the window's dispatcher has laid out the change, so the next read sees it.</summary>
        private void Settle()
        {
            _dispatcher.Invoke(delegate { }, DispatcherPriority.ContextIdle);
        }

        public void Dispose()
        {
            Dispatcher dispatcher = _dispatcher;
            if (dispatcher == null) return;
            _dispatcher = null;
            try
            {
                dispatcher.Invoke(delegate { if (_window != null) _window.Close(); });
                dispatcher.InvokeShutdown();
            }
            catch { }
            try { if (_thread != null) _thread.Join(TimeSpan.FromSeconds(10)); } catch { }
        }
    }
}
