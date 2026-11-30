using System;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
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

        private Window _window;
        private ListBox _list;
        private Dispatcher _dispatcher;
        private Thread _thread;

        public IntPtr Handle { get; private set; }

        /// <summary>The window, open and laid out; null with <paramref name="failure"/> saying why (by exception type).</summary>
        public static SyntheticCaptionsWindow Open(out string failure)
        {
            failure = null;
            var made = new SyntheticCaptionsWindow();
            var ready = new ManualResetEventSlim(false);
            Exception error = null;
            made._thread = new Thread(delegate()
            {
                try
                {
                    made._list = new ListBox();
                    AutomationProperties.SetAutomationId(made._list, ListId);
                    VirtualizingPanel.SetIsVirtualizing(made._list, false);
                    made._window = new Window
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
                        Content = made._list,
                    };
                    made._window.Show();
                    made.Handle = new WindowInteropHelper(made._window).Handle;
                    made._dispatcher = Dispatcher.CurrentDispatcher;
                }
                catch (Exception ex) { error = ex; }
                finally { ready.Set(); }
                if (error == null) Dispatcher.Run();
            });
            made._thread.SetApartmentState(ApartmentState.STA);
            made._thread.IsBackground = true;
            made._thread.Start();
            if (!ready.Wait(TimeSpan.FromSeconds(20))) { failure = "the window did not open within 20 s"; return null; }
            if (error != null || made.Handle == IntPtr.Zero)
            {
                failure = error != null ? error.GetType().Name : "the window has no handle";
                made.Dispose();
                return null;
            }
            made.Settle();
            return made;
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
