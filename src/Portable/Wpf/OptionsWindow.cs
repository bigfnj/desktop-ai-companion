using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.Wpf
{
    /// <summary>
    /// Programmatic (no-XAML) WPF settings / module-manager window (S5b). Renders one left-nav section per
    /// <see cref="OptionsPane"/> — the core Preferences pane plus each module's schema-driven pane — with an
    /// Apply that round-trips values through the pane's own Load/Save (so a module persists to its own store).
    /// The pet stays WinForms; this window is shown modally from the WinForms UI thread. No XAML keeps the
    /// build/packaging unchanged (no BAML/resource wiring); the renderer lives in <see cref="PaneView"/>,
    /// which is constructable headlessly (STA) so the schema-render + Load/Save round-trip is self-testable.
    /// </summary>
    internal sealed class OptionsWindow : Window
    {
        private readonly IReadOnlyList<ShellPane> _panes;
        private readonly ContentControl _content = new ContentControl();
        private readonly Button _apply;
        private ShellPane _current;
        private System.Windows.Controls.ListBox _nav;
        /// <summary>Set by <see cref="OnClosed"/>. A pane's reload delegate outlives the window when a
        /// module action is still awaiting, and a rebuild into a closed window ran the module's Load for
        /// nobody (F375).</summary>
        private bool _closed;
        /// <summary>
        /// Advanced by every <see cref="ShowPane(int)"/>. The reload and dirty delegates a build hands its
        /// view capture the generation they were built under and decline once it has moved on, so a view
        /// the window has since torn down cannot act on the one that replaced it.
        ///
        /// The F375 guard keyed on PANE identity (<c>ReferenceEquals(_current, pane)</c>), which is the same
        /// object for every view of that pane: a slow ReloadPaneAfter continuation from a view the user had
        /// left and come back to, or from a view an intervening fast action had already rebuilt, still passed
        /// it and rebuilt over the fresh view, dropping its edits and re-showing the torn-down view's stash
        /// (RA-329, RA-330). A pane switch also advances the generation, so this one test covers the case
        /// the identity test did and the two it did not.
        /// </summary>
        private int _buildGeneration;
        /// <summary>
        /// The generation of the view whose own RequestReload built the view on screen, or 0 when the view on
        /// screen came from anything else (a nav click, a redirect by title, the window opening). That view
        /// handed its unsaved edits to the one that replaced it, and it raises the unsaved-edit signal again
        /// right after the rebuild returns, on the replacement's behalf (PaneView.FieldChanged and its action
        /// rows), because the rebuild itself greys Apply at its end. The NotifyDirty guard below accepts that
        /// one view as well as the view on screen.
        ///
        /// Without it the guard declined the re-raise, since the view raising it is by then the replaced one, so
        /// Apply went grey after every rebuild that carried an edit: a ReloadOnChange cascade (the value just
        /// picked could not be applied without touching another field) and a ReloadPaneAfter action over unsaved
        /// edits (paste a sign-in token, press Validate, and Apply stayed grey: N-cli-token-04). The self-test's
        /// rebuilding hosts recorded the re-raise without the guard, so they passed while the window failed.
        /// </summary>
        private int _rebuiltFrom;

        /// <summary>The size asked for when the work area allows it: the Pets gallery reflows to 3 cards
        /// across and ~4 rows down at this size (the WrapPanel wraps to fewer columns as the window
        /// shrinks).</summary>
        internal static readonly Size PreferredSize = new Size(1050, 820);
        /// <summary>The floor: still fits ~2 gallery columns plus the nav.</summary>
        internal static readonly Size MinimumSize = new Size(700, 520);
        /// <summary>DIPs kept clear of the work area's edges by the initial size, so a fitted window is
        /// centred with a visible margin rather than flush against the taskbar and the screen top.</summary>
        internal const double WorkAreaClearance = 24;

        public OptionsWindow(IReadOnlyList<ShellPane> panes, string initialPaneTitle = null)
        {
            _panes = panes ?? new List<ShellPane>();
            Title = "DesktopAICompanion — Settings";
            MinWidth = MinimumSize.Width;
            MinHeight = MinimumSize.Height;
            // FITTED to the work area, not fixed (F372). WPF's CenterScreen centres the REQUESTED
            // height and never clamps it, and Windows clamps only the SIZE, so the fixed 820 opened on a
            // 1366x768 laptop (a 720 DIP work area) with its caption and first nav row above the screen
            // top: no title bar to drag it back by, and the same on a 1080p panel at 150%. Resizable
            // either way; MaxHeight is deliberately NOT set, so a bigger monitor can still enlarge it.
            //
            // Fitted to the monitor the window will OPEN ON, which is the one under the cursor: an
            // ownerless CenterScreen centres there, not on the primary. F372 fitted to
            // SystemParameters.WorkArea, the primary's, so a tray click on a shorter secondary monitor
            // beside a roomy primary still opened the caption off that monitor's top (RA-326). The work
            // area is read in that monitor's own DIPs, since that is the DPI the window ends up at.
            Size fitted = InitialSize(PreferredSize, MinimumSize, StartupWorkArea());
            Width = fitted.Width;
            Height = fitted.Height;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            WpfTheme.Apply(this);   // light/dark/system per the user's preference; installs implicit styles

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var nav = new ListBox { Margin = new Thickness(6) };
            // The nav's ScrollViewer is the one this window does not construct, so it kept WPF's
            // horizontal Auto. In dark mode every ScrollBar takes WpfTheme's vertical-only template, and a
            // pane title wider than the ~170 DIP column would have surfaced a horizontal bar drawn as a
            // squashed vertical track (PetStudio hit exactly this and removed its copy of the template).
            // Disabled, and each entry trims with the whole title in its tooltip, so a long third-party
            // name is clipped legibly rather than clipped silently (F377).
            ScrollViewer.SetHorizontalScrollBarVisibility(nav, ScrollBarVisibility.Disabled);
            _nav = nav;   // kept so an already-open window can be sent to a named pane
            // Named for UI Automation, like each of its entries (N-settings-accessibility-01).
            System.Windows.Automation.AutomationProperties.SetName(nav, "Settings sections");
            foreach (ShellPane p in _panes) nav.Items.Add(NavItem(p != null ? (p.Title ?? "(untitled)") : "(null)"));
            nav.SelectionChanged += (s, e) => ShowPane(nav.SelectedIndex);
            Grid.SetColumn(nav, 0);
            grid.Children.Add(nav);

            var right = new DockPanel { Margin = new Thickness(6), LastChildFill = true };
            // Bottom bar: the running build version at bottom-left (so "which version am I running?" is
            // answerable at a glance — mirrors the old FormOptions stamp), Apply/Close at bottom-right.
            // Version comes from Application.ProductVersion (ProductVersion.props via the build), never hardcoded;
            // muted grey reads as a hint in both light and dark themes.
            var bottomBar = new DockPanel { LastChildFill = false };
            // When the daily check has seen a newer release, the stamp becomes "1.9.7 → 1.9.8" and opens the
            // releases page; otherwise it stays the muted "v1.9.7" hint. Read from the CACHED result, never a
            // request: opening Preferences must not wait on the network, and must work offline.
            string runningVersion = System.Windows.Forms.Application.ProductVersion;
            string latestKnown = Program.MyData != null ? Program.MyData.GetAppUpdateLatestVersion() : "";
            var version = new TextBlock
            {
                Foreground = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80)),   // a hint until there is something to click
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 0, 0),
            };
            // Painted by the method the interactive refresh uses: the plain version hint, or, while a newer version is on
            // offer, a real Hyperlink inside the stamp (marathon 2026-12-01, F-A40). The link used to be this TextBlock
            // restyled, with a mouse-up handler as its only gesture: not focusable, an automation peer of type Text with no
            // Invoke, so the one place an app update is offered could not be reached by keyboard or invoked by assistive
            // technology. A Hyperlink takes Tab focus, answers Enter and exposes Invoke, and all three raise its ONE Click,
            // attached when MarkAsUpdateLink first makes the link and re-reading the cached answer at click time (F373).
            ApplyRefreshedStamp(version, runningVersion, latestKnown);
            DockPanel.SetDock(version, Dock.Left);
            bottomBar.Children.Add(version);

            // Opening this window is an explicit "tell me": the footer is the ONLY place an update is ever
            // shown, so asking here — rather than only at launch — is what makes a long-running instance able
            // to notice at all. Fire-and-forget on a short floor; the label is rebuilt in place if the answer
            // arrives and it is news. Never blocks the window opening, and a failure changes nothing.
            RefreshUpdateStampAsync(version, runningVersion);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            _apply = new Button { Content = "_Apply", Width = 84, Height = 26, Margin = new Thickness(4) };
            _apply.Click += (s, e) => ApplyCurrent();
            var close = new Button { Content = "_Close", Width = 84, Height = 26, Margin = new Thickness(4) };
            close.Click += (s, e) => Close();
            // Named without the access-key underscore their captions carry.
            System.Windows.Automation.AutomationProperties.SetName(_apply, "Apply");
            System.Windows.Automation.AutomationProperties.SetName(close, "Close");
            buttons.Children.Add(_apply);
            buttons.Children.Add(close);
            DockPanel.SetDock(buttons, Dock.Right);
            bottomBar.Children.Add(buttons);
            DockPanel.SetDock(bottomBar, Dock.Bottom);
            right.Children.Add(bottomBar);
            // Each pane supplies its own ScrollViewer (schema panes via PaneView, Pets via its control),
            // so there is no OUTER ScrollViewer for an inner one to nest inside and swallow the mouse wheel.
            right.Children.Add(_content);
            Grid.SetColumn(right, 1);
            grid.Children.Add(right);

            Content = grid;
            // An unmatched or null title falls back to the first pane. The title is read here and nowhere
            // else, so it stays a constructor argument rather than a field (F374).
            int initialIndex = Math.Max(0, IndexOfPane(initialPaneTitle));
            if (_panes.Count > 0) nav.SelectedIndex = initialIndex;
        }

        /// <summary>
        /// The size the window opens at: <paramref name="preferred"/>, shrunk to fit inside
        /// <paramref name="workArea"/> less <see cref="WorkAreaClearance"/> on each axis, and never below
        /// <paramref name="minimum"/>. Pure, so the self-test can hand it the 1366x768 and 150%-scaled 1080p
        /// work areas this box does not have. A work area smaller than the minimum still yields the
        /// minimum: that window overflows, and it would overflow at any size the floor allows.
        /// </summary>
        internal static Size InitialSize(Size preferred, Size minimum, Rect workArea)
        {
            double width = preferred.Width, height = preferred.Height;
            if (!workArea.IsEmpty && workArea.Width > 0 && workArea.Height > 0)
            {
                width = Math.Min(width, workArea.Width - WorkAreaClearance);
                height = Math.Min(height, workArea.Height - WorkAreaClearance);
            }
            return new Size(Math.Max(minimum.Width, width), Math.Max(minimum.Height, height));
        }

        /// <summary>
        /// The work area of the monitor an ownerless CenterScreen window opens on (the one under the
        /// cursor), in that monitor's DIPs (RA-326). WinForms is already loaded by the host, so its Screen
        /// answers the pixel rectangle; the DPI comes from GetDpiForMonitor, because under PerMonitorV2 a
        /// window centred on a 125% laptop panel is sized in THAT panel's DIPs, not the primary's. Falls
        /// back to the primary work area when anything about the query fails (no cursor, a headless run,
        /// an API refusal), which is exactly what the window did before.
        /// </summary>
        internal static Rect StartupWorkArea()
        {
            try
            {
                System.Drawing.Point cursor = System.Windows.Forms.Cursor.Position;
                System.Drawing.Rectangle pixels = System.Windows.Forms.Screen.FromPoint(cursor).WorkingArea;
                IntPtr monitor = MonitorFromPoint(new NativePoint { X = cursor.X, Y = cursor.Y }, MONITOR_DEFAULTTONEAREST);
                uint dpiX, dpiY;
                if (monitor == IntPtr.Zero || GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out dpiX, out dpiY) != 0 || dpiX == 0)
                    return SystemParameters.WorkArea;
                return WorkAreaInDips(pixels, dpiX);
            }
            catch { return SystemParameters.WorkArea; }
        }

        /// <summary>A pixel work area in the DIPs of a monitor at <paramref name="dpi"/>. Pure, so the
        /// self-test can hand it the 125% panel this box does not have; a DPI at or below zero is treated
        /// as 96 rather than dividing by it.</summary>
        internal static Rect WorkAreaInDips(System.Drawing.Rectangle pixels, double dpi)
        {
            double scale = dpi > 0 ? 96.0 / dpi : 1.0;
            return new Rect(pixels.Left * scale, pixels.Top * scale, pixels.Width * scale, pixels.Height * scale);
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct NativePoint { public int X; public int Y; }
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int MDT_EFFECTIVE_DPI = 0;
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr MonitorFromPoint(NativePoint pt, uint flags);
        [System.Runtime.InteropServices.DllImport("shcore.dll")]
        private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);

        /// <summary>A nav entry: the title, trimmed to the column, with the whole title as its tooltip and
        /// as its automation name so a clipped one is still readable and still findable (F377).</summary>
        internal static TextBlock NavItem(string title)
        {
            var item = new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = title };
            System.Windows.Automation.AutomationProperties.SetName(item, title ?? "");
            return item;
        }

        /// <summary>
        /// The footer stamp as a link to the releases page: ONE Hyperlink per stamp, made here the first time and kept in the
        /// stamp's Tag, so its single Click handler is the only one however often the stamp is repainted (F373), and a
        /// repaint with the same text leaves the link (and any keyboard focus on it) where it is (F-A40). Mouse, Enter and
        /// UI Automation's Invoke all raise that Click.
        /// </summary>
        private static void MarkAsUpdateLink(TextBlock label, string runningVersion, string text)
        {
            var link = label.Tag as System.Windows.Documents.Hyperlink;
            if (link == null)
            {
                link = new System.Windows.Documents.Hyperlink();
                link.Click += delegate { OpenReleasesPage(runningVersion); };
                label.Tag = link;
            }
            bool showing = label.Inlines.Count == 1 && ReferenceEquals(label.Inlines.FirstInline, link) &&
                string.Equals(StampText(link), text, StringComparison.Ordinal);
            if (!showing)
            {
                link.Inlines.Clear();
                link.Inlines.Add(new System.Windows.Documents.Run(text));
                label.Inlines.Clear();
                label.Inlines.Add(link);
            }
            var blue = new SolidColorBrush(Color.FromRgb(0x4D, 0x9B, 0xE8));
            const string tip = "A newer version is available — open the releases page";
            link.Foreground = blue;
            link.ToolTip = tip;
            System.Windows.Automation.AutomationProperties.SetName(link, text + ": a newer version is available, open the releases page");
            label.Foreground = blue;
            label.Cursor = System.Windows.Input.Cursors.Hand;
            label.ToolTip = tip;
        }

        /// <summary>The text the footer stamp shows. TextBlock.Text does not follow inlines added in code (it keeps the last
        /// value it was SET to), so the link's text is read from the content itself.</summary>
        internal static string StampText(TextBlock label)
        {
            return label == null ? null : new System.Windows.Documents.TextRange(label.ContentStart, label.ContentEnd).Text;
        }

        private static string StampText(System.Windows.Documents.Hyperlink link)
        {
            return new System.Windows.Documents.TextRange(link.ContentStart, link.ContentEnd).Text;
        }

        /// <summary>The footer stamp as the plain version hint the constructor builds: muted, no hand, no tooltip.</summary>
        private static void MarkAsVersionHint(TextBlock label)
        {
            label.Foreground = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
            label.Cursor = null;
            label.ToolTip = null;
        }

        /// <summary>
        /// The footer click. Opens the releases page only while a newer version is on offer, read from the
        /// CACHED check at click time rather than captured when the label was built, which is what lets
        /// the one handler serve both the plain stamp and the link (F373). Same shell-execute shape as
        /// the reveal in <see cref="PaneView"/>.
        /// </summary>
        private static void OpenReleasesPage(string runningVersion)
        {
            string latest = Program.MyData != null ? Program.MyData.GetAppUpdateLatestVersion() : "";
            if (!AppUpdateCheck.OffersUpdate(runningVersion, latest)) return;
            try
            {
                // Disposed, not dropped (RA-123): a shell-execute Start returns a Process whose handle otherwise
                // waits for the finalizer, once per click; a null (the shell reused a window) makes the using a
                // no-op.
                using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = AppUpdateCheck.ReleasesUrl,
                    UseShellExecute = true,
                }))
                {
                }
            }
            catch { }
        }

        private int IndexOfPane(string title)
        {
            if (string.IsNullOrEmpty(title)) return -1;
            for (int i = 0; i < _panes.Count; i++)
                if (_panes[i] != null && string.Equals(_panes[i].Title, title, StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }

        internal bool HasPane(string title) { return IndexOfPane(title) >= 0; }

        /// <summary>Whether the pane on screen holds edits Apply has not written. The button's own state is
        /// the record: a field edit enables it, and a successful Apply or a rebuild disables it again.</summary>
        internal bool IsDirty
        {
            get { return _apply != null && _apply.Visibility == Visibility.Visible && _apply.IsEnabled; }
        }

        /// <summary>Whether the pane on screen has work in flight that leaving it would cancel: a custom
        /// pane's download (RA-328). The F368 guard read only the Apply button, and a custom pane has no
        /// Apply, so the module-update balloon could redirect over a Companions download and cancel it
        /// with the pane torn down before its status line could say so.</summary>
        internal bool IsCurrentPaneBusy { get { return _current != null && _current.IsBusy; } }

        internal string CurrentPaneTitle { get { return _current != null ? _current.Title : null; } }

        // Seams for --wpf-options-selftest, which builds this window headlessly and has no other way to
        // read what the content area holds or which nav row is lit.
        internal object CurrentContent { get { return _content.Content; } }
        internal int SelectedNavIndex { get { return _nav != null ? _nav.SelectedIndex : -1; } }
        internal object NavItemAt(int index) { return _nav != null && index >= 0 && index < _nav.Items.Count ? _nav.Items[index] : null; }
        internal ScrollBarVisibility NavHorizontalScrollBarVisibility
        {
            get { return _nav != null ? ScrollViewer.GetHorizontalScrollBarVisibility(_nav) : ScrollBarVisibility.Auto; }
        }

        /// <summary>
        /// Select the pane with this title on a window that is ALREADY open. True when that pane is now
        /// (or already was) the one showing.
        ///
        /// The constructor resolves an initial title to an index and lets the ListBox raise
        /// SelectionChanged; this is the same resolution for the second caller. It exists because
        /// OptionsShell.Open now activates the open window rather than building a rival, and a
        /// module-update balloon asking for "Modules" should still land on Modules.
        ///
        /// REFUSED, returning false, while the pane that is up has unsaved edits and the caller has not
        /// said to discard them (F368). The callers are that balloon and the restart reopen timer,
        /// neither of which the user connects to the window they are editing: clicking the balloon with
        /// six Preferences fields changed used to land on Modules with every edit gone and nothing said.
        /// A nav click still discards, because there the user chose to leave the pane.
        ///
        /// Refused on the same terms while the pane is BUSY (RA-328): a custom pane is never dirty, so a
        /// Companions or Modules download in flight was cancelled by the redirect exactly as silently.
        /// </summary>
        internal bool ShowPane(string title, bool discardEdits = false)
        {
            if (_nav == null) return false;
            int index = IndexOfPane(title);
            if (index < 0) return false;
            if (_nav.SelectedIndex == index) return true;
            if ((IsDirty || IsCurrentPaneBusy) && !discardEdits) return false;
            _nav.SelectedIndex = index;
            return true;
        }

        protected override void OnClosed(EventArgs e)
        {
            _closed = true;
            if (_current != null) _current.ReleaseContent();
            base.OnClosed(e);
        }

        private void ShowPane(int index)
        {
            if (_current != null) _current.ReleaseContent();
            // Every build starts out as one nobody asked for; the reload delegate below names the view that did,
            // after this returns (see _rebuiltFrom).
            _rebuiltFrom = 0;
            if (index < 0 || index >= _panes.Count) { _content.Content = null; _current = null; if (_apply != null) _apply.Visibility = Visibility.Collapsed; return; }
            ShellPane pane = _panes[index];
            _current = pane;
            // Let a pane ask to be rebuilt after an action runs (e.g. "reset to defaults" → show new values)
            // -- but only while the VIEW asking is still the one on screen (F375, RA-329, RA-330). The
            // action row captures this delegate when the pane is built and calls it after an await, and
            // the nav stays live during that await, so the user may have moved to another pane, come back
            // (a fresh view of the same pane), run a faster action that rebuilt it, or closed the window in
            // between. The stale continuation then rebuilt ITS view's pane into the content area under a
            // nav that still lit another one, threw that pane's unsaved edits away, or -- on the same pane
            // -- rebuilt over the fresh view and fed the torn-down view's stash into it. The build
            // generation is the identity of the VIEW, which the pane object cannot be: it is the same
            // object for every view of that pane. Declining tells the caller (the bool) so it can drop
            // what it stashed for the rebuild.
            int gen = ++_buildGeneration;
            pane.RequestReload = delegate
            {
                if (_closed || gen != _buildGeneration) return false;
                ShowPane(index);
                _rebuiltFrom = gen;
                return true;
            };
            // A field edit in the pane enables the Apply button (it starts disabled = nothing to apply).
            // Same guard: a view that has been replaced must not light Apply for the view on screen, unless it
            // is the view whose own rebuild produced it, re-raising the edits it handed over (_rebuiltFrom).
            //
            // The signal asks rather than lights (N-cli-model-effort-06): Apply goes to what the view ON SCREEN says it
            // holds, so an edit put back the way it was greys Apply again, and the re-raise after a rebuild is answered
            // by the rebuilt view, which counts the edits it carried against Load's own answer. Lighting on every edit
            // left Apply lit over a radio flipped away and back. Asking was refused once (feature/pane-rebuild) because
            // a LoadPending pane's rebuilt view could not tell an edit from its stored answer; it can since its stored
            // baseline became a read of its own (N-modules-update-all-02).
            pane.NotifyDirty = delegate { if (gen == _buildGeneration || gen == _rebuiltFrom) SetDirty(pane.HasEditsToApply); };
            FrameworkElement content;
            try { content = _current.BuildContent(); }
            catch (Exception ex) { content = new TextBlock { Text = "This pane failed to load: " + ex.Message, Margin = new Thickness(6), TextWrapping = TextWrapping.Wrap }; }
            _content.Content = content;
            // Schema panes have an Apply; custom panes (Pets/Fortunes) apply through their own controls.
            if (_apply != null) _apply.Visibility = _current.HasApply ? Visibility.Visible : Visibility.Collapsed;
            SetDirty(false);   // freshly built pane: nothing unsaved, so Apply is greyed out until a change
        }

        // Apply is greyed out until a field changes, and greys out again after a successful Apply.
        private void SetDirty(bool dirty)
        {
            // No field behind this. There WAS a _dirty field, assigned here and read nowhere, so the
            // button state has always come from the parameter and the field recorded nothing.
            if (_apply != null) _apply.IsEnabled = dirty;
        }

        /// <summary>
        /// Ask whether a newer version exists and update the footer in place if so. Deliberately not awaited:
        /// the settings window must open at the same speed whether or not GitHub answers.
        /// </summary>
        private static async void RefreshUpdateStampAsync(TextBlock label, string runningVersion)
        {
            try
            {
                var data = Program.MyData;
                if (data == null) return;
                await RefreshUpdateStampCoreAsync(label, runningVersion,
                    () => AppUpdateCheck.MaybeCheckAsync(
                        data, runningVersion, AppUpdateCheck.InteractiveInterval,
                        System.Threading.CancellationToken.None),
                    () => data.GetAppUpdateLatestVersion()).ConfigureAwait(true);
            }
            catch { }
        }

        /// <summary>The refresh with its two dependencies passed in: the check (the network) and the cached answer it
        /// leaves. The self-test's seam, so the footer's repaint is asserted with no request and no window.</summary>
        internal static async System.Threading.Tasks.Task RefreshUpdateStampCoreAsync(TextBlock label, string runningVersion,
            Func<System.Threading.Tasks.Task<bool>> check, Func<string> cachedLatest)
        {
            // The footer follows the CACHED answer whatever the check returned (marathon 2026-12-01, F-B21). It returned
            // on false, which a successful answer that WITHDRAWS an offer also gives (a catalog rolled back, or this build
            // caught up), so the open footer kept the old link while its click, which rereads the cache, did nothing. A
            // failed read leaves the cache, and so the footer, as it was.
            await check().ConfigureAwait(true);
            ApplyRefreshedStamp(label, runningVersion, cachedLatest());
        }

        /// <summary>Paint the footer stamp from the cached answer: the link while a newer version is on offer, the plain
        /// version hint otherwise.</summary>
        internal static void ApplyRefreshedStamp(TextBlock label, string runningVersion, string latest)
        {
            if (label == null) return;
            string text = AppUpdateCheck.FooterText(runningVersion, latest);
            if (AppUpdateCheck.OffersUpdate(runningVersion, latest))
            {
                // Restyle only: the link and its one click handler are made once per stamp, and the click reads the
                // cached answer (F373); a stamp already showing this text is left as it is (F-A40).
                MarkAsUpdateLink(label, runningVersion, text);
                return;
            }
            // The offer was withdrawn (a catalog that rolled back, or the running build caught up): the stamp goes back
            // to the plain version hint, so a link whose click the cached answer now ignores does not stay on screen.
            label.Text = text;
            MarkAsVersionHint(label);
        }

        internal const string ApplyFailedText = "These settings could not be saved.";

        /// <summary>
        /// The dialog text for an Apply that answered false. It names the unreadable settings file when this Apply's own
        /// write to the host settings was refused for that (N-settings-unreadable-refusal-01). A module pane's Apply writes
        /// no host settings, so its attempt count does not move and its text stays generic rather than borrowing an older
        /// refusal.
        /// </summary>
        internal static string ApplyFailureText(DesktopAICompanion.LocalData data, int attemptsBefore)
        {
            if (data == null || data.SaveAttempts == attemptsBefore) return ApplyFailedText;
            return data.DescribeSaveFailure(ApplyFailedText);
        }

        private void ApplyCurrent()
        {
            if (_current == null || !_current.HasApply) return;
            bool ok;
            DesktopAICompanion.LocalData data = Program.MyData;
            int attemptsBefore = data != null ? data.SaveAttempts : 0;
            try { ok = _current.Apply(); }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Save failed: " + ex.Message, "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (!ok)
                MessageBox.Show(this, ApplyFailureText(data, attemptsBefore), "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            else
            {
                SetDirty(false);   // saved: nothing left to apply, grey Apply out again
                // Rebuild when the pane shows derived status (e.g. the fortune pool count), so the number
                // reflects the settings just saved instead of the ones from when the pane opened. The pane's
                // collapsible cards stay as the user left them across it (host 1.4.0), and so does its scroll
                // position (host 1.5.0). Unlike the pane's own rebuilds this one cannot be declined: Apply runs
                // synchronously on the view on screen, so the build generation cannot move under it, and there is
                // nothing to take back.
                if (_current.RefreshAfterApply && _current.RequestReload != null)
                {
                    _current.CarryViewStateIntoRebuild();
                    _current.RequestReload();
                }
            }
        }
    }

    /// <summary>A section in the settings window: either a schema-driven module pane (<see cref="SchemaShellPane"/>)
    /// or a host-built custom control (<see cref="CustomShellPane"/> — the Pets gallery, the Fortunes tree).
    /// Host-only; the plugin ABI stays schema-only + framework-agnostic (no WPF types leak into it).</summary>
    internal abstract class ShellPane
    {
        public abstract string Title { get; }
        public abstract FrameworkElement BuildContent();
        public virtual bool HasApply { get { return false; } }
        public virtual bool Apply() { return true; }
        // True when the pane shows display-only (Info) values derived from the settings being saved — those
        // are stale the moment Apply succeeds, so the window rebuilds the pane to re-run Load(). Panes with
        // no Info field are left alone, so applying doesn't needlessly reset scroll/focus.
        public virtual bool RefreshAfterApply { get { return false; } }
        // True while the pane has work in flight that tearing it down would cancel (a custom pane's
        // download). The window refuses a redirect by title over a busy pane the way it refuses one over
        // unsaved edits (RA-328). Schema panes are never busy: their actions report into the row.
        public virtual bool IsBusy { get { return false; } }
        // Set by the window before BuildContent: invoke to rebuild this pane (refreshes Load() values).
        // Answers whether the rebuild RAN: the window declines once the VIEW that captured this delegate is
        // no longer the one on screen (another pane shown, the same pane rebuilt, or the window closed), so
        // a view calling this after an await can discard what it stashed for the rebuild instead of leaving
        // it for an unrelated later build to consume (F375, RA-329, RA-330).
        public Func<bool> RequestReload { get; set; }
        // Set by the window before BuildContent: invoke after a field edit; the window then lights Apply while
        // HasEditsToApply holds and greys it when it does not.
        public Action NotifyDirty { get; set; }
        // Whether the view on screen holds anything Apply would write. True by default: a pane that raises NotifyDirty
        // and cannot say keeps the old meaning of the signal, which was "light Apply".
        public virtual bool HasEditsToApply { get { return true; } }
        // Called by the window right before a rebuild it starts itself (the refresh after Apply), so view state
        // that is not a setting -- which collapsible cards are open, how far the pane is scrolled -- survives it.
        // Inert for a pane with no such state (host 1.4.0; the scroll position host 1.5.0).
        public virtual void CarryViewStateIntoRebuild() { }
        // Release view-owned notifications before replacement or window close. The pane descriptor
        // lives for the module's lifetime and must not keep a closed options window alive.
        public virtual void ReleaseContent() { }
    }

    /// <summary>Wraps a plugin-ABI OptionsPane, rendered by the schema PaneView.</summary>
    internal sealed class SchemaShellPane : ShellPane
    {
        private readonly OptionsPane _pane;
        private PaneView _view;
        public SchemaShellPane(OptionsPane pane) { _pane = pane; }
        public override string Title { get { return _pane != null ? (_pane.Title ?? "(untitled)") : "(null)"; } }
        public override FrameworkElement BuildContent()
        {
            ReleaseContent();
            _view = PaneView.ForHost(_pane, RequestReload, NotifyDirty);
            try { return _view.Build(); }
            catch { ReleaseContent(); throw; }
        }
        public override void ReleaseContent()
        {
            if (_view != null) _view.Dispose();
            _view = null;
        }
        public override bool HasApply { get { return _pane != null && _pane.Save != null; } }
        public override bool Apply() { return _view != null && _view.Save(); }
        public override bool HasEditsToApply { get { return _view != null && _view.HasEditsToApply(); } }
        public override void CarryViewStateIntoRebuild() { if (_view != null) _view.StashViewState(); }
        public override bool RefreshAfterApply
        {
            get
            {
                if (_pane == null || _pane.Schema == null) return false;
                // Info AND Header. These are the only two kinds whose text the MODULE computes rather
                // than the user editing a value, so they are the only two whose rendered content can go
                // stale the moment Apply changes the settings it was derived from. Header was missing,
                // which meant a Header whose paragraph reads from settings kept showing the old text
                // until the pane was reopened. Nothing was wrong at the time -- the only Headers that
                // ship are AgentFlow's three static explanations -- and the first one carrying live
                // state would have hit it silently, because stale prose looks exactly like correct prose.
                foreach (SettingField f in _pane.Schema)
                    if (f != null && (f.Kind == SettingKind.Info || f.Kind == SettingKind.Header)) return true;
                return false;
            }
        }
    }

    /// <summary>A host-built control that can be mid-download when a redirect arrives. Implemented by the
    /// Companions and Modules panes, read through <see cref="CustomShellPane.IsBusy"/> (RA-328). Host-only,
    /// like the shell panes: nothing about it reaches the plugin ABI.</summary>
    internal interface IBusyPane
    {
        bool IsBusy { get; }
    }

    /// <summary>A host-built pane that supplies its own WPF control (applies through its own buttons).</summary>
    internal sealed class CustomShellPane : ShellPane
    {
        private readonly string _title;
        private readonly Func<FrameworkElement> _build;
        /// <summary>The control the last BuildContent produced, so IsBusy asks the view that is actually on
        /// screen rather than a probe captured at construction.</summary>
        private FrameworkElement _content;
        public CustomShellPane(string title, Func<FrameworkElement> build) { _title = title; _build = build; }
        public override string Title { get { return _title ?? "(untitled)"; } }
        public override FrameworkElement BuildContent() { _content = _build != null ? _build() : new TextBlock(); return _content; }
        public override bool IsBusy
        {
            get
            {
                var busy = _content as IBusyPane;
                return busy != null && busy.IsBusy;
            }
        }
    }

    /// <summary>
    /// A small masonry (column-balancing) panel: children flow into a responsive number of equal-width
    /// columns, and each child is placed in the currently-shortest column. Unlike a WrapPanel — rigid rows
    /// where a short card sitting next to a tall one stretches into a big empty box — this packs cards of
    /// differing heights so the columns stay roughly level (small setting cards naturally stack together).
    /// Column count is derived from the available width, so it reflows as the window resizes.
    /// </summary>
    internal sealed class MasonryPanel : Panel
    {
        /// <summary>A card's fixed width and the margin on each of its sides. NewCard builds cards from these
        /// and the column pitch below is derived from them, so the two cannot drift apart.</summary>
        internal const double CardWidth = 360;
        internal const double CardMargin = 4;

        /// <summary>Column pitch = a card's width + inter-column gap; cards are left-aligned in each slot. A
        /// constant rather than the settable property it was until 2026-09-30: no caller ever set it, and
        /// NewCard's fixed 360 + 4 silently depended on the 368 (F374).</summary>
        private const double ColumnWidth = CardWidth + 2 * CardMargin;

        /// <summary>
        /// Set on a child to make it span every column instead of taking one
        /// (<see cref="SettingField.FullWidth"/>); see <see cref="SpanWidth"/> for why that is not the whole panel.
        /// Attached rather than a property of the card, because the
        /// panel is the only thing that knows how many columns there are: a card cannot size itself to a
        /// column count it never sees, and the previous "just make it wider" answer produced a card that
        /// overhung its neighbour at every window width except the one it was tuned for.
        /// </summary>
        public static readonly DependencyProperty SpanAllColumnsProperty =
            DependencyProperty.RegisterAttached(
                "SpanAllColumns", typeof(bool), typeof(MasonryPanel),
                new FrameworkPropertyMetadata(
                    false,
                    FrameworkPropertyMetadataOptions.AffectsParentMeasure | FrameworkPropertyMetadataOptions.AffectsParentArrange));

        public static void SetSpanAllColumns(UIElement element, bool value)
        {
            if (element != null) element.SetValue(SpanAllColumnsProperty, value);
        }

        public static bool GetSpanAllColumns(UIElement element)
        {
            return element != null && (bool)element.GetValue(SpanAllColumnsProperty);
        }

        private int ColumnCount(double availableWidth)
        {
            if (double.IsInfinity(availableWidth) || double.IsNaN(availableWidth) || availableWidth <= 0) return 1;
            return Math.Max(1, (int)(availableWidth / ColumnWidth));
        }

        private static int ShortestColumn(double[] heights)
        {
            int min = 0;
            for (int i = 1; i < heights.Length; i++) if (heights[i] < heights[min]) min = i;
            return min;
        }

        private static double Tallest(double[] heights)
        {
            double max = 0;
            foreach (double h in heights) if (h > max) max = h;
            return max;
        }

        /// <summary>
        /// The width a spanning child is given: the COLUMNS', not the panel's (host 1.4.0, lane
        /// feature/settings-primitives). The columns fill only <c>cols x 368</c> of the panel and leave the
        /// remainder empty on the right, so a card stretched over the whole panel overhung the column grid by that
        /// remainder: about 60 DIPs in the default 1050 window, and up to a whole column's width less a gutter at
        /// others. Given the columns' width, its border lines up with the first column's left edge and the last
        /// column's right edge, because the card's own margin is the same 4 the column cards carry. Never wider
        /// than the panel, so a panel narrower than one column still gets a card that fits it.
        /// </summary>
        private static double SpanWidth(int cols, double panelWidth)
        {
            return Math.Min(panelWidth, cols * ColumnWidth);
        }

        // A spanning child starts below everything placed so far (Tallest) and leaves every column level
        // with its bottom. Anything else would let a later one-column card slide up beside it and overlap:
        // the columns are tracked as bare running heights, with no notion of a gap to fill.
        protected override Size MeasureOverride(Size availableSize)
        {
            int cols = ColumnCount(availableSize.Width);
            var colHeights = new double[cols];
            // A spanning child is measured against the whole panel, so an infinite width (a measure pass
            // with no constraint) has to resolve to the same nominal width the return value reports, or the
            // card would report a height for a width it is never given.
            double fullWidth = double.IsInfinity(availableSize.Width) || double.IsNaN(availableSize.Width) || availableSize.Width <= 0
                ? cols * ColumnWidth
                : availableSize.Width;
            foreach (UIElement child in InternalChildren)
            {
                if (child == null) continue;
                if (GetSpanAllColumns(child))
                {
                    child.Measure(new Size(SpanWidth(cols, fullWidth), double.PositiveInfinity));
                    double bottom = Tallest(colHeights) + child.DesiredSize.Height;
                    for (int i = 0; i < cols; i++) colHeights[i] = bottom;
                    continue;
                }
                child.Measure(new Size(ColumnWidth, double.PositiveInfinity));
                int c = ShortestColumn(colHeights);
                colHeights[c] += child.DesiredSize.Height;
            }
            return new Size(fullWidth, Tallest(colHeights));
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            int cols = ColumnCount(finalSize.Width);
            var colHeights = new double[cols];
            foreach (UIElement child in InternalChildren)
            {
                if (child == null) continue;
                if (GetSpanAllColumns(child))
                {
                    double top = Tallest(colHeights);
                    child.Arrange(new Rect(0, top, SpanWidth(cols, finalSize.Width), child.DesiredSize.Height));
                    double bottom = top + child.DesiredSize.Height;
                    for (int i = 0; i < cols; i++) colHeights[i] = bottom;
                    continue;
                }
                int c = ShortestColumn(colHeights);
                child.Arrange(new Rect(c * ColumnWidth, colHeights[c], child.DesiredSize.Width, child.DesiredSize.Height));
                colHeights[c] += child.DesiredSize.Height;
            }
            return finalSize;
        }
    }

    /// <summary>
    /// The titled box every settings card is drawn in (a schema group's card, a list card), exposed to UI Automation as
    /// a Group named after the card (N-settings-accessibility-01). A plain Border has no automation peer, so a card's
    /// rows reached UI Automation loose, one long run of labels and editors with nothing saying which card held them.
    /// The peer adds the group and nothing else: its children are the card's own elements, found the way any peer finds
    /// them, through the visual tree.
    /// </summary>
    internal sealed class SettingsCard : Border
    {
        protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer()
        {
            return new SettingsCardAutomationPeer(this);
        }

        private sealed class SettingsCardAutomationPeer : System.Windows.Automation.Peers.FrameworkElementAutomationPeer
        {
            public SettingsCardAutomationPeer(SettingsCard owner) : base(owner) { }
            protected override System.Windows.Automation.Peers.AutomationControlType GetAutomationControlTypeCore()
            {
                return System.Windows.Automation.Peers.AutomationControlType.Group;
            }
            protected override string GetClassNameCore() { return "SettingsCard"; }
        }
    }

    /// <summary>
    /// The Expander of a collapsible card and of a list card's group, whose header TOGGLE carries the Expander's own
    /// automation name and help text (N-settings-accessibility-01). The Expander is named (LabelForAutomation), but the
    /// ToggleButton its template draws the header with is a UI Automation element of its own, a Button with a Toggle
    /// pattern, and it read with an empty name: the installed Remembrance 2.9.0 showed three, one per collapsible card.
    /// Named when the template is applied, because that is when the toggle exists, and again on every re-application
    /// (a theme change can re-template), reading what LabelForAutomation set at construction. Refused alternative: the
    /// Loaded event, which a window laid out by hand and never shown (the in-process UIA check's) never raises.
    /// </summary>
    internal sealed class CardExpander : Expander
    {
        internal CardExpander()
        {
            // The theme's implicit Expander style (WpfTheme: the dark theme's text colour) is looked up by the exact
            // type, so a subclass would lose it and draw its header black on the dark background.
            SetResourceReference(StyleProperty, typeof(Expander));
        }

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();
            System.Windows.Controls.Primitives.ToggleButton toggle = HeaderToggle();
            if (toggle == null) return;
            System.Windows.Automation.AutomationProperties.SetName(toggle, System.Windows.Automation.AutomationProperties.GetName(this));
            string help = System.Windows.Automation.AutomationProperties.GetHelpText(this);
            if (!string.IsNullOrEmpty(help)) System.Windows.Automation.AutomationProperties.SetHelpText(toggle, help);
        }

        /// <summary>The template's header toggle: the part every stock WPF theme names HeaderSite, else the first
        /// ToggleButton this template drew, so a theme that names it otherwise is still covered.</summary>
        internal System.Windows.Controls.Primitives.ToggleButton HeaderToggle()
        {
            var named = GetTemplateChild("HeaderSite") as System.Windows.Controls.Primitives.ToggleButton;
            return named ?? FirstTemplateToggle(this, 0);
        }

        private System.Windows.Controls.Primitives.ToggleButton FirstTemplateToggle(DependencyObject node, int depth)
        {
            if (node == null || depth > 12) return null;
            int n = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < n; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(node, i);
                var toggle = child as System.Windows.Controls.Primitives.ToggleButton;
                if (toggle != null && ReferenceEquals(toggle.TemplatedParent, this)) return toggle;
                var element = child as FrameworkElement;
                // Not into the content: a toggle the CARD holds is the card's, named by its own row.
                if (element != null && !ReferenceEquals(element.TemplatedParent, this)) continue;
                System.Windows.Controls.Primitives.ToggleButton deeper = FirstTemplateToggle(child, depth + 1);
                if (deeper != null) return deeper;
            }
            return null;
        }
    }

    /// <summary>
    /// Renders one <see cref="OptionsPane"/>'s schema into WPF controls and collects/persists edited values
    /// via the pane's Load/Save. Kept separate + headless-constructable (STA) so the render + Load/Save
    /// round-trip is unit-testable without showing a window. Secret fields are write-only: the box starts
    /// empty (a "leave blank to keep the current one" hint when a secret is already set) and only a
    /// non-empty entry is sent back on Save. The one thing ever put back in the box is a secret the user typed
    /// on this screen and has not applied, carried across a rebuild of the pane (host 1.5.0).
    /// </summary>
    internal sealed class PaneView : IDisposable
    {
        private readonly OptionsPane _pane;
        private readonly Plugins.CompanionHost _catalogHost;
        private System.Threading.CancellationTokenSource _actionLifetime;
        /// <summary>Rebuild this pane; answers whether it ran. See <see cref="ShellPane.RequestReload"/>.</summary>
        private Func<bool> _requestReload;
        private readonly Action _notifyDirty;
        private bool _suppressDirty;   // true while Build() sets initial control values (so they don't count as edits)
        private bool _syncingGroup;    // true while a group header checkbox drives its children (stops the feedback loop)
        private readonly PendingCheckSet _pendingChecks = new PendingCheckSet();
        /// <summary>Each deferred list box's re-base onto what it shows, run after a successful Save
        /// (<see cref="RebaseOnSaved"/>): the box's "was checked" baseline is a captured local only its own closure sees.</summary>
        private readonly List<Action> _rebaseDeferredBoxes = new List<Action>();
        private readonly List<KeyValuePair<string, TextBlock>> _infoBlocks = new List<KeyValuePair<string, TextBlock>>();
        private readonly object _infoGate = new object();
        private System.Windows.Threading.Dispatcher _infoDispatcher;
        private System.Windows.Threading.DispatcherOperation _infoOperation;
        private bool _infoQueued;
        private bool _infoSubscribed;
        private bool _disposed;

        /// <summary>
        /// Checkbox edits on <see cref="ListCard.DeferChanges"/> cards, held until Apply. Insertion-ordered,
        /// so a flush replays the clicks in the order they were made. Lives on the PaneView, which is rebuilt
        /// whenever the pane is — that is what makes closing the window (or a ReloadPaneAfter action) discard
        /// unapplied ticks, the same as it already does for unapplied field edits.
        /// </summary>
        private sealed class PendingCheckSet
        {
            private sealed class Entry { public ListCard Card; public string Id; public bool Value; }
            private readonly List<Entry> _entries = new List<Entry>();

            public void Set(ListCard card, string id, bool value)
            {
                Entry e = Find(card, id);
                if (e != null) { e.Value = value; return; }
                _entries.Add(new Entry { Card = card, Id = id, Value = value });
            }

            public void Remove(ListCard card, string id)
            {
                Entry e = Find(card, id);
                if (e != null) _entries.Remove(e);
            }

            /// <summary>How many ticks are staged: anything here is something Apply would write.</summary>
            public int Count { get { return _entries.Count; } }

            /// <summary>Hand every staged edit to its card, then forget them. Cleared even on a callback
            /// throw, so a failed Apply can't replay the same edit twice on the next one.</summary>
            public void Flush()
            {
                foreach (Entry e in _entries)
                {
                    if (e.Card.SetChecked == null) continue;
                    try { e.Card.SetChecked(e.Id, e.Value); } catch { }
                }
                _entries.Clear();
            }

            private Entry Find(ListCard card, string id)
            {
                foreach (Entry e in _entries)
                    if (ReferenceEquals(e.Card, card) && string.Equals(e.Id, id, StringComparison.Ordinal)) return e;
                return null;
            }
        }
        private readonly Dictionary<string, Func<string>> _readers = new Dictionary<string, Func<string>>(StringComparer.Ordinal);
        private readonly HashSet<string> _secretIds = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>
        /// One re-evaluation closure per <see cref="SettingField.EnabledWhen"/> dependent (and, since host 1.8.0, per
        /// <see cref="SettingField.VisibleWhen"/> one, which hides where the other greys). Run once at the
        /// end of Build and again after every edit, rather than wired field-to-field: a dependent is allowed
        /// to name a field declared LATER in the schema, whose reader does not exist yet at the moment the
        /// dependent's row is built, and a module author has no reason to expect declaration order to matter.
        /// </summary>
        private readonly List<Action> _enableUpdaters = new List<Action>();

        /// <summary>Each field's row element by id. EnabledWhen greys the whole row, and this is also the
        /// only handle on a named field the self-test has: the rendered tree carries no field identity, so
        /// "some TextBox somewhere is disabled" would pass for the wrong field.</summary>
        private readonly Dictionary<string, FrameworkElement> _rows = new Dictionary<string, FrameworkElement>(StringComparer.Ordinal);

        /// <summary>The schema's fields by id, the first of each id winning (host 1.4.0): a card greyed by
        /// <see cref="SettingField.CardEnabledWhen"/> names the field it depends on by that field's LABEL.</summary>
        private readonly Dictionary<string, SettingField> _fieldsById = new Dictionary<string, SettingField>(StringComparer.Ordinal);

        /// <summary>Each card's reason line by group name, while greyed by CardEnabledWhen; the self-test's
        /// handle on what a greyed card says, like <see cref="_rows"/> is for a row.</summary>
        private readonly Dictionary<string, TextBlock> _cardReasons = new Dictionary<string, TextBlock>(StringComparer.Ordinal);

        /// <summary>Whether each collapsible card (<see cref="SettingField.Collapsible"/>) is open on THIS view,
        /// by group name, kept current as it opens and closes: what a rebuild of the pane carries across.</summary>
        private readonly Dictionary<string, bool> _cardOpen = new Dictionary<string, bool>(StringComparer.Ordinal);

        /// <summary>Each collapsible card's expander by group name, for the self-test.</summary>
        private readonly Dictionary<string, Expander> _cardExpanders = new Dictionary<string, Expander>(StringComparer.Ordinal);

        /// <summary>The open states the view this one replaced was showing, when this build IS a rebuild of the
        /// same pane; null on a fresh open, where each card's own StartCollapsed decides.</summary>
        private Dictionary<string, bool> _carriedOpen;

        /// <summary>
        /// Where the user was in the view a rebuild replaces, which is not a setting: the open state of the
        /// collapsible cards (host 1.4.0) and the pane's vertical scroll offset (host 1.5.0). The same one-slot
        /// shape as the two stashes above and for the same reason: the rebuild is a FRESH PaneView, so only the
        /// pane is shared. Filled by every rebuild the pane goes through while it stays up (a ReloadOnChange
        /// cascade, a ReloadPaneAfter action, the window's refresh after Apply), emptied by the first Build that
        /// asks, and taken back by a rebuild the window declines.
        ///
        /// Without it a card the module starts closed snapped shut on every rebuild: open "Set up and check
        /// Whisper", press its "Refresh local models", and the card closed over the answer it had just written.
        /// And the pane jumped back to its top (N-rem-cloud-01): press Remembrance's "Refresh cloud models", low in
        /// the pane, and the view landed on the Status card with the model list and the press's own answer a
        /// scroll away. A fresh open does not take it, so a module's StartCollapsed still decides each time the
        /// pane opens, and the pane opens at its top.
        /// </summary>
        internal sealed class ViewState
        {
            /// <summary>Whether each collapsible card was open, by group name.</summary>
            public Dictionary<string, bool> Open;
            /// <summary>The pane's vertical scroll offset, in DIPs.</summary>
            public double VerticalOffset;
        }

        [ThreadStatic] private static OptionsPane _viewStatePane;
        [ThreadStatic] private static ViewState _viewState;

        /// <summary>The pane's own ScrollViewer, the last thing Build makes: what <see cref="StashViewState"/>
        /// reads the user's place from.</summary>
        private ScrollViewer _scroller;

        /// <summary>What Build() started from, so an EnabledWhen can still read a field that has no editor
        /// and therefore no reader (Info, Header, or an id that is not in the schema at all).</summary>
        private IReadOnlyDictionary<string, string> _loaded = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// What Load (or LoadPending) itself answered for this build, BEFORE any unsaved edit was put back over
        /// it: the baseline an edit is measured against, for <see cref="HasUnsavedEdits"/> and for the
        /// <see cref="ActionRebuild.Before"/> a ReloadPaneAfter action hands on. <see cref="_loaded"/> is what
        /// the build SHOWED, and after a rebuild that restored an edit the two differ.
        ///
        /// They were one value, and that lost edits (measured by --wpf-options-selftest): an action restored
        /// an edit, its rebuilt view took the restored value as what Load said, and a second action then found
        /// nothing that differed from it. The edit went, Apply went grey, and nothing was written.
        /// </summary>
        private IReadOnlyDictionary<string, string> _stored = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>What every editor read when this view finished building, before any edit: the baseline for a key
        /// Load did not answer, which <see cref="HasEditsToApply"/> still has to see an edit of.</summary>
        private Dictionary<string, string> _shownAtBuild = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>
        /// On-screen values handed from the view being torn down to the one the host builds in its place,
        /// for a <see cref="SettingField.ReloadOnChange"/> cascade. It cannot travel on the instance: the
        /// host answers RequestReload by constructing a FRESH PaneView, so the only thing the two share is
        /// the pane. One slot, keyed by that pane and emptied by the first Build that asks, because a slot
        /// left full would feed one open's unapplied edits into an unrelated later one.
        ///
        /// Deliberately not filled by the other two rebuild paths. A ReloadPaneAfter action (reset to
        /// defaults) rebuilds precisely to show what it just WROTE, and the post-Apply refresh likewise, so
        /// handing either the pre-rebuild screen state would show the user the values they just replaced.
        /// </summary>
        [ThreadStatic] private static OptionsPane _rebuildPane;
        [ThreadStatic] private static Dictionary<string, string> _rebuildValues;

        /// <summary>
        /// What a <see cref="PaneAction.ReloadPaneAfter"/> rebuild has to carry across, because the
        /// rebuild replaces the whole visual tree and the view instance with it.
        ///
        /// Two things were being thrown away, and both looked to the user like the button did nothing.
        /// The RESULT MESSAGE was written to a TextBlock that the reload then discarded, so "Find an
        /// installed Whisper" reported success into a control already on its way out -- the only
        /// channel that action has. And the user's UNSAVED EDITS went with it: pick a recording
        /// device, click any action button, and the choice is gone and Apply is grey again, with no
        /// error and nothing written.
        /// </summary>
        internal sealed class ActionRebuild
        {
            /// <summary>What Load() said when the torn-down view was built.</summary>
            public IReadOnlyDictionary<string, string> Before;
            /// <summary>What was on screen when the action finished, edits and all.</summary>
            public IReadOnlyDictionary<string, string> OnScreen;
            /// <summary>Action row (<see cref="ActionMessageKey"/>: its card and its label) to the message it
            /// produced, shown again on the rebuilt row.</summary>
            public Dictionary<string, string> Messages;
        }

        [ThreadStatic] private static OptionsPane _actionPane;
        [ThreadStatic] private static ActionRebuild _actionRebuild;

        /// <summary>Messages to redisplay on this build's action rows; null on an ordinary build.</summary>
        private Dictionary<string, string> _actionMessages;

        public PaneView(OptionsPane pane, Action requestReload = null, Action notifyDirty = null,
            Plugins.CompanionHost catalogHost = null)
        {
            _pane = pane; _notifyDirty = notifyDirty;
            _catalogHost = catalogHost ?? (Program.Mainthread != null ? Program.Mainthread.Host : null);
            // A caller that cannot decline: its rebuild always ran. This is every self-test fixture.
            if (requestReload != null) _requestReload = delegate { requestReload(); return true; };
        }

        /// <summary>The window's form of the constructor: a reload that reports whether it RAN (F375). A
        /// factory rather than a second constructor, because a null passed for the reload would make the
        /// two constructors ambiguous, and the self-test passes exactly that.</summary>
        internal static PaneView ForHost(OptionsPane pane, Func<bool> requestReload, Action notifyDirty)
        {
            var view = new PaneView(pane, null, notifyDirty);
            view._requestReload = requestReload;
            return view;
        }

        /// <summary>Whether a <see cref="PaneAction.ReloadPaneAfter"/> hand-off is waiting for a build to
        /// consume it. A self-test seam: the slot is private on purpose, and the property is the one
        /// thing the stale-continuation case can assert about it.</summary>
        internal static bool ActionRebuildIsStashed { get { return _actionRebuild != null; } }

        private static void StashPendingRebuildValues(OptionsPane pane, Dictionary<string, string> values)
        {
            _rebuildPane = pane; _rebuildValues = values;
        }

        private static Dictionary<string, string> TakePendingRebuildValues(OptionsPane pane)
        {
            OptionsPane stashedFor = _rebuildPane;
            Dictionary<string, string> stashed = _rebuildValues;
            _rebuildPane = null; _rebuildValues = null;   // emptied even on a mismatch, so nothing lingers
            return (pane != null && ReferenceEquals(stashedFor, pane)) ? stashed : null;
        }

        /// <summary>Hand this view's collapsible-card states and scroll offset to the next build of its pane. Called
        /// right before every rebuild of the pane while it stays up, and by the window before its refresh after
        /// Apply.</summary>
        internal void StashViewState()
        {
            double offset = _scroller != null ? _scroller.VerticalOffset : 0;
            // Nothing to carry; the next Build empties any stale slot anyway.
            if (_cardOpen.Count == 0 && offset <= 0) return;
            _viewStatePane = _pane;
            _viewState = new ViewState
            {
                Open = new Dictionary<string, bool>(_cardOpen, StringComparer.Ordinal),
                VerticalOffset = offset,
            };
        }

        /// <summary>Take the carried view state for <paramref name="pane"/>; null when there is none or it belongs
        /// to another pane. The slot is emptied either way, like the two above.</summary>
        internal static ViewState TakeViewState(OptionsPane pane)
        {
            OptionsPane stashedFor = _viewStatePane;
            ViewState stashed = _viewState;
            _viewStatePane = null; _viewState = null;
            return (pane != null && ReferenceEquals(stashedFor, pane)) ? stashed : null;
        }

        /// <summary>Whether a carried view state is waiting for a build: a self-test seam, like
        /// <see cref="ActionRebuildIsStashed"/>.</summary>
        internal static bool ViewStateIsStashed { get { return _viewState != null; } }

        /// <summary>A collapsible card's starting state: what the view this one replaced was showing, else the
        /// module's StartCollapsed.</summary>
        private bool IsCardOpen(string key, SettingField lead)
        {
            bool open;
            if (_carriedOpen != null && _carriedOpen.TryGetValue(key, out open)) return open;
            return !lead.StartCollapsed;
        }

        /// <summary>A collapsible card's expander by group name, for the self-test; null when it is not one.</summary>
        internal Expander CardExpanderFor(string group)
        {
            Expander expander;
            return _cardExpanders.TryGetValue(group ?? "", out expander) ? expander : null;
        }

        /// <summary>
        /// The count a collapsible card shows beside its title: "1 setting, 4 buttons", "2 buttons", "3 settings",
        /// or "" for a card holding neither. Info and Header rows are not settings (nothing on them is edited),
        /// which is why a card of a Header and two buttons reads "2 buttons".
        /// </summary>
        internal static string CardCountSummary(List<SettingField> fields, List<PaneAction> actions)
        {
            int settings = 0;
            if (fields != null)
                foreach (SettingField f in fields)
                    if (f != null && f.Kind != SettingKind.Info && f.Kind != SettingKind.Header) settings++;
            int buttons = actions != null ? actions.Count : 0;
            var parts = new List<string>();
            if (settings > 0) parts.Add(settings + (settings == 1 ? " setting" : " settings"));
            if (buttons > 0) parts.Add(buttons + (buttons == 1 ? " button" : " buttons"));
            return string.Join(", ", parts.ToArray());
        }

        private static void StashActionRebuild(OptionsPane pane, ActionRebuild rebuild)
        {
            _actionPane = pane; _actionRebuild = rebuild;
        }

        private static ActionRebuild TakeActionRebuild(OptionsPane pane)
        {
            OptionsPane stashedFor = _actionPane;
            ActionRebuild stashed = _actionRebuild;
            _actionPane = null; _actionRebuild = null;   // one slot, emptied by the first asker
            return (pane != null && ReferenceEquals(stashedFor, pane)) ? stashed : null;
        }

        /// <summary>
        /// What the rebuilt pane should show after a <see cref="PaneAction.ReloadPaneAfter"/> action:
        /// the action's writes, with the user's unsaved edits put back on top of the fields the
        /// action did not touch.
        ///
        /// The precedence is the whole point, and it is decided per FIELD rather than per pane. An
        /// action that reloads does so precisely to show what it just wrote ("reset to defaults",
        /// "Browse for whisper-cli"), so wherever the fresh Load disagrees with what the torn-down
        /// view started from, the action wrote it and the action wins. Everywhere else a difference
        /// can only have come from the user, and dropping it is silent data loss -- which is what
        /// used to happen to every field on the pane, not just the ones the action cared about.
        ///
        /// <paramref name="restored"/> counts the fields handed back to the user, so the caller can
        /// re-raise the unsaved-edit signal the rebuild is about to clear.
        /// </summary>
        internal static Dictionary<string, string> MergeAfterAction(
            IReadOnlyDictionary<string, string> fresh,
            IReadOnlyDictionary<string, string> before,
            IReadOnlyDictionary<string, string> onScreen,
            out int restored)
        {
            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            if (fresh != null)
                foreach (KeyValuePair<string, string> kv in fresh) merged[kv.Key] = kv.Value;
            Dictionary<string, string> carried = EditsToCarry(fresh, before, onScreen);
            foreach (KeyValuePair<string, string> kv in carried) merged[kv.Key] = kv.Value;
            restored = carried.Count;
            return merged;
        }

        /// <summary>
        /// The unsaved edits a <see cref="PaneAction.ReloadPaneAfter"/> rebuild hands back to the user: every field on
        /// screen that differs from what Load said before the action, where the fresh Load still answers what it said
        /// then (the action did not write it). The decision behind <see cref="MergeAfterAction"/>, and on a LoadPending
        /// pane also what the module is asked with, so a field derived from one of these edits is built from it.
        /// </summary>
        internal static Dictionary<string, string> EditsToCarry(
            IReadOnlyDictionary<string, string> fresh,
            IReadOnlyDictionary<string, string> before,
            IReadOnlyDictionary<string, string> onScreen)
        {
            var carried = new Dictionary<string, string>(StringComparer.Ordinal);
            if (fresh == null || before == null || onScreen == null) return carried;

            foreach (KeyValuePair<string, string> kv in onScreen)
            {
                string wasLoaded;
                if (!before.TryGetValue(kv.Key, out wasLoaded)) continue;   // no baseline, no claim
                if (string.Equals(kv.Value ?? "", wasLoaded ?? "", StringComparison.Ordinal))
                    continue;                                                // the user left it alone

                string nowLoaded;
                if (!fresh.TryGetValue(kv.Key, out nowLoaded)) continue;     // gone from the schema
                if (!string.Equals(nowLoaded ?? "", wasLoaded ?? "", StringComparison.Ordinal))
                    continue;                                                // the action wrote it too

                carried[kv.Key] = kv.Value;
            }
            return carried;
        }

        /// <summary>
        /// A Load answer with a baseline for every <see cref="SettingKind.Secret"/> field: "" where the answer leaves the
        /// key out (N-pane-rebuild-01), and the secret typed on screen where <paramref name="typed"/> carries one, over
        /// the presence hint a LoadPending module answers for it (N-pane-rebuild-02). Every other key passes through.
        /// </summary>
        internal static Dictionary<string, string> WithSecretBaselines(
            IReadOnlyDictionary<string, string> answer,
            IReadOnlyList<SettingField> schema,
            IReadOnlyDictionary<string, string> typed)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            if (answer != null)
                foreach (KeyValuePair<string, string> kv in answer) result[kv.Key] = kv.Value;
            if (schema == null) return result;
            foreach (SettingField f in schema)
            {
                if (f == null || f.Kind != SettingKind.Secret || string.IsNullOrEmpty(f.Id)) continue;
                string typedSecret;
                if (typed != null && typed.TryGetValue(f.Id, out typedSecret) && !string.IsNullOrEmpty(typedSecret))
                    result[f.Id] = typedSecret;
                else if (!result.ContainsKey(f.Id))
                    result[f.Id] = "";
            }
            return result;
        }

        /// <summary>Whether anything on screen differs from what Load() supplied for this build: from
        /// <see cref="_stored"/>, so an edit a rebuild put back still counts as unsaved. A key Load did not answer is
        /// skipped, since no rebuild can carry it, unless <paramref name="unansweredToo"/>: then it is measured against
        /// what its editor showed when this view was built (<see cref="_shownAtBuild"/>).</summary>
        private bool HasUnsavedEdits(bool unansweredToo = false)
        {
            if (_stored == null) return false;
            foreach (KeyValuePair<string, string> kv in Collect())
            {
                // A secret's box is write-only, so anything in it was typed on this screen, or carried as a typed edit:
                // an edit whatever presence hint Load answered, even one that happens to read the same.
                if (_secretIds.Contains(kv.Key)) { if (!string.IsNullOrEmpty(kv.Value)) return true; continue; }
                string wasLoaded;
                if (!_stored.TryGetValue(kv.Key, out wasLoaded) && !(unansweredToo && _shownAtBuild.TryGetValue(kv.Key, out wasLoaded))) continue;
                if (!SameValue(kv.Key, kv.Value, wasLoaded)) return true;
            }
            return false;
        }

        /// <summary>
        /// Whether Apply has anything to write (N-cli-model-effort-06): an unsaved edit, a key Load did not answer that
        /// the user changed, or a staged tick on a deferred list card. The window asks this of the view on screen after
        /// every edit and lights Apply only while it holds, so a radio flipped away and back greys Apply again. An edit
        /// a rebuild carried stays counted, because it is measured against Load's own answer (<see cref="_stored"/>),
        /// not against what the rebuilt view showed.
        /// </summary>
        internal bool HasEditsToApply()
        {
            return _pendingChecks.Count > 0 || HasUnsavedEdits(true);
        }

        /// <summary>Whether a value on screen is the value it is compared with. A Bool by meaning: its editor reads
        /// "true"/"false", and a module that answers "True" (bool.ToString) has not been edited.</summary>
        private bool SameValue(string id, string onScreen, string baseline)
        {
            SettingField f;
            if (id != null && _fieldsById.TryGetValue(id, out f) && f.Kind == SettingKind.Bool)
                return ParseBool(onScreen) == ParseBool(baseline);
            return string.Equals(onScreen ?? "", baseline ?? "", StringComparison.Ordinal);
        }

        /// <summary>
        /// The unsaved edit this build put back over Load's own answer for <paramref name="id"/>, or null when the
        /// field shows what Load said. The baseline the file keeps for this: <see cref="_loaded"/> is what the build
        /// shows, <see cref="_stored"/> what Load answered, and they differ exactly where a rebuild restored an edit
        /// (a ReloadOnChange cascade on a Load-only pane, or the ReloadPaneAfter merge). Because the restored value
        /// is measured against <see cref="_stored"/>, it stays an EDIT: Apply lights for it, and the next action
        /// carries it again.
        /// </summary>
        private string CarriedEditOf(string id)
        {
            string shown, said;
            if (id == null || !_loaded.TryGetValue(id, out shown) || string.IsNullOrEmpty(shown)) return null;
            if (_stored.TryGetValue(id, out said) && string.Equals(shown, said ?? "", StringComparison.Ordinal)) return null;
            return shown;
        }

        /// <summary>Which action row a carried message belongs to: the card it renders in and its label. Label
        /// alone collided, so two cards that each have a "Validate" showed each other's message after a rebuild
        /// (Remembrance 2.0.0 carries a "Validate" and a "Refresh local models" in both of two groups).</summary>
        internal static string ActionMessageKey(string scope, string label)
        {
            return (scope ?? "") + " :: " + (label ?? "");
        }

        // A genuine user edit to a field; ignored while Build() is populating initial values.
        private void Dirty() { if (!_suppressDirty && _notifyDirty != null) _notifyDirty(); }

        /// <summary>
        /// One field's editor changed. Everything that has to happen per edit funnels through here so the
        /// order is fixed in one place, which matters for the reload: the host greys Apply out at the END of
        /// a rebuild, so re-raising the unsaved-edit signal has to happen after RequestReload returns or the
        /// user is left looking at their new value with no way to save it.
        /// </summary>
        private void FieldChanged(SettingField f)
        {
            if (_suppressDirty) return;   // Build() populating initial control values is not an edit
            Dirty();
            RefreshEnabledStates();
            if (f == null || !f.ReloadOnChange || _requestReload == null) return;
            StashPendingRebuildValues(_pane, Collect());
            StashViewState();
            // Declined only if this view has already been left behind (F375); then the stash must go
            // with it rather than wait for an unrelated later build of the same pane.
            if (!_requestReload()) { TakePendingRebuildValues(_pane); TakeViewState(_pane); return; }
            Dirty();
        }

        /// <summary>
        /// The value a field's editor is showing right now. Falls back to what Load supplied for ids with no
        /// reader (Info and Header register none, and a module may name a field it did not declare), so an
        /// EnabledWhen against one of those compares against something real instead of silently reading "".
        /// </summary>
        private string CurrentValueOf(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            Func<string> reader;
            if (_readers.TryGetValue(id, out reader) && reader != null)
            {
                try { return reader() ?? ""; } catch { return ""; }
            }
            string loaded;
            if (_loaded != null && _loaded.TryGetValue(id, out loaded)) return loaded ?? "";
            return "";
        }

        /// <summary>Whether a field's EnabledWhen (format "otherFieldId=value") is currently satisfied.
        /// Compared case-insensitively: a Bool reader emits lowercase "true"/"false" and an author writes
        /// "True" about as often, and every other kind stores a literal the module chose itself.</summary>
        private bool IsEnabledNow(SettingField f)
        {
            return f == null || IsSatisfied(f.EnabledWhen);
        }

        /// <summary>Whether a condition in EnabledWhen's syntax is met by what is on screen. ONE parser for both
        /// <see cref="SettingField.EnabledWhen"/> and <see cref="SettingField.CardEnabledWhen"/> (host 1.4.0), so a
        /// card and a row given the same string can never disagree about it.</summary>
        private bool IsSatisfied(string when)
        {
            if (string.IsNullOrEmpty(when)) return true;
            int eq = when.IndexOf('=');
            if (eq <= 0) return true;   // no id, or no separator: unparseable, so it constrains nothing
            string otherId = when.Substring(0, eq).Trim();
            // The value side is TRIMMED too. It was not, while the id side was, so
            // "mode = notify" compared against " notify" and the row stayed greyed for
            // ever -- which reads as a layout bug rather than as a typo, and is exactly
            // the trap an asymmetry like that sets for the next author.
            //
            // A '|' separated SET is accepted, because a dependent field often belongs to
            // more than one state: AgentFlow's notify settings are live in both Notify and
            // Auto-approve mode, and greying them in one of those told the user they were
            // inert when the module was still reading them.
            string wanted = when.Substring(eq + 1);
            string actual = CurrentValueOf(otherId);
            foreach (string option in wanted.Split('|'))
                if (string.Equals(actual, option.Trim(), StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private void RefreshEnabledStates()
        {
            foreach (Action update in _enableUpdaters)
            {
                try { update(); } catch { }
            }
        }

        /// <summary>A field's rendered row, for the self-test. See <see cref="_rows"/>.</summary>
        internal FrameworkElement RowFor(string fieldId)
        {
            FrameworkElement row;
            return (fieldId != null && _rows.TryGetValue(fieldId, out row)) ? row : null;
        }

        private void QueueInfoRefresh()
        {
            lock (_infoGate)
            {
                if (_disposed || !_infoSubscribed || _infoQueued || _infoDispatcher == null ||
                    _infoDispatcher.HasShutdownStarted || _infoDispatcher.HasShutdownFinished) return;
                _infoQueued = true;
                try
                {
                    _infoOperation = _infoDispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind,
                        new Action(delegate
                        {
                            lock (_infoGate)
                            {
                                _infoQueued = false;
                                _infoOperation = null;
                                if (_disposed || !_infoSubscribed) return;
                            }
                            RefreshInfo();
                        }));
                }
                catch (InvalidOperationException) { _infoQueued = false; _infoOperation = null; }
            }
        }

        private void RefreshInfo()
        {
            IReadOnlyDictionary<string, string> values;
            try
            {
                values = _pane.LoadPending != null ? _pane.LoadPending(Collect()) : _pane.Load();
                if (values == null) return;
                // Copy only display fields into the loaded fallback used by EnabledWhen. Never
                // replace the editors' saved baseline or copy newly loaded values into editors.
                var loaded = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> pair in _loaded) loaded[pair.Key] = pair.Value;
                foreach (KeyValuePair<string, TextBlock> pair in _infoBlocks)
                {
                    string value;
                    if (!values.TryGetValue(pair.Key, out value)) value = "";
                    SetInfoText(pair.Value, value);
                    loaded[pair.Key] = value ?? "";
                }
                _loaded = loaded;
                RefreshEnabledStates();
            }
            catch { } // A display refresh cannot tear down the pane or alter pending edits.
        }

        private static void SetInfoText(TextBlock info, string value)
        {
            string text = value ?? "";
            string shown = InfoDisplayText(text);
            if (!string.Equals(info.Text, shown, StringComparison.Ordinal)) info.Text = shown;
            if (text.StartsWith("✓", StringComparison.Ordinal)) info.Foreground = Brushes.LimeGreen;
            else if (text.StartsWith("✗", StringComparison.Ordinal)) info.Foreground = Brushes.Salmon;
            else info.ClearValue(TextBlock.ForegroundProperty);
            // Named for UI Automation from the module's own text, ordinary hyphens and all, and the row's label
            // (N-settings-accessibility-01): what a screen reader reads is what the module wrote, not the display form.
            var label = System.Windows.Automation.AutomationProperties.GetLabeledBy(info) as TextBlock;
            System.Windows.Automation.AutomationProperties.SetName(info, InfoAutomationName(label != null ? label.Text : null, text));
        }

        /// <summary>An Info row's automation name: "label: value", or the label alone while there is no value.</summary>
        internal static string InfoAutomationName(string label, string value)
        {
            if (string.IsNullOrEmpty(value)) return label ?? "";
            return string.IsNullOrEmpty(label) ? value : label + ": " + value;
        }

        /// <summary>U+2011, the non-breaking hyphen.</summary>
        internal const char NonBreakingHyphen = '\u2011';

        /// <summary>
        /// What an Info row DISPLAYS for <paramref name="text"/>: every hyphen with a letter or digit on both sides drawn
        /// as <see cref="NonBreakingHyphen"/>, so a model id is never split at its hyphens ("last answered on gpt-6.1-" /
        /// "sol at low effort", N-cli-model-effort-08), and the row still wraps at its spaces. Display only: the row is a
        /// TextBlock, which offers no selection and no copy, so the substituted character can never reach a clipboard;
        /// the module's text is unchanged everywhere it is read (the EnabledWhen fallback, the automation name).
        /// Refused: the module writing U+2011 itself, which a user copying the id out of the module's own messages would
        /// then paste into a CLI that does not take it; and wrapping Info rows at spaces only, which WPF's TextBlock
        /// cannot be told to do except by changing the characters it wraps at, which is this.
        /// </summary>
        internal static string InfoDisplayText(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf('-') < 0) return text ?? "";
            char[] chars = text.ToCharArray();
            for (int i = 1; i < chars.Length - 1; i++)
                if (chars[i] == '-' && char.IsLetterOrDigit(chars[i - 1]) && char.IsLetterOrDigit(chars[i + 1]))
                    chars[i] = NonBreakingHyphen;
            return new string(chars);
        }

        /// <summary>The label column's width, and the gap kept clear on its right before the editor
        /// (N-cli-model-effort-10).</summary>
        internal const double LabelWidth = 165;
        internal const double LabelGap = 8;

        /// <summary>A Secret editor's hint, as its tooltip and its automation help text, while a value is saved.</summary>
        internal const string SavedSecretHint = "A value is saved. Leave blank to keep it.";

        /// <summary>
        /// Give an editor its row's label as its UI Automation name, the label element as its LabeledBy, and its hint, when
        /// it has one, as its help text (N-settings-accessibility-01). The editors were bare controls beside a TextBlock,
        /// so UI Automation saw "CheckBox", "Edit" and "ComboBox" with no name and nothing tying them to the text beside
        /// them: a screen reader could not say what a control was for, and an automation client could not find one.
        /// </summary>
        internal static void LabelForAutomation(FrameworkElement editor, TextBlock label, string name, string help = null)
        {
            if (editor == null) return;
            System.Windows.Automation.AutomationProperties.SetName(editor, name ?? "");
            if (label != null) System.Windows.Automation.AutomationProperties.SetLabeledBy(editor, label);
            if (!string.IsNullOrEmpty(help)) System.Windows.Automation.AutomationProperties.SetHelpText(editor, help);
        }

        public void Dispose()
        {
            lock (_infoGate)
            {
                if (_disposed) return;
                _disposed = true;
            }
            RetireActions();
            DetachInfoNotifications();
            _infoBlocks.Clear();
        }

        private void RetireActions()
        {
            if (_actionLifetime == null) return;
            _actionLifetime.Cancel();
            _actionLifetime.Dispose();
            _actionLifetime = null;
        }

        private void DetachInfoNotifications()
        {
            System.Windows.Threading.DispatcherOperation pending;
            bool subscribed;
            lock (_infoGate)
            {
                subscribed = _infoSubscribed;
                _infoSubscribed = false;
                _infoDispatcher = null;
                pending = _infoOperation;
                _infoOperation = null;
                _infoQueued = false;
            }
            if (subscribed) _pane.InfoChanged -= QueueInfoRefresh;
            if (pending != null) pending.Abort();
        }

        public FrameworkElement Build()
        {
            if (_disposed) throw new ObjectDisposedException("PaneView");
            RetireActions();
            _actionLifetime = new System.Threading.CancellationTokenSource();
            _infoBlocks.Clear();
            _readers.Clear();
            _secretIds.Clear();
            _enableUpdaters.Clear();
            _rows.Clear();
            _fieldsById.Clear();
            _cardReasons.Clear();
            _cardOpen.Clear();
            _cardExpanders.Clear();
            _pathEditors.Clear();
            // Asked for unconditionally, like the two stashes below: a slot left full would open one view's
            // cards, at one view's place, in an unrelated later build of the pane.
            ViewState carried = TakeViewState(_pane);
            _carriedOpen = carried != null ? carried.Open : null;
            _suppressDirty = true;   // populating initial control values below must not mark the pane dirty

            // Asked for unconditionally, even by a pane that will not use it: see StashPendingRebuildValues.
            Dictionary<string, string> pending = TakePendingRebuildValues(_pane);
            // ...and this one too, taken BEFORE the Load below rather than after it, because a LoadPending pane hands
            // the edits a ReloadPaneAfter action did not write to the module, so its answer (and the schema it builds
            // with it) is the screen the user is going back to.
            ActionRebuild afterAction = TakeActionRebuild(_pane);
            _actionMessages = null;

            // Subscribe before the first Load. A producer may publish a new cached status while
            // Load is reading its old value and then suppress identical later notifications.
            // Queueing it now closes that gap without a second read for every legacy pane.
            if (!_infoSubscribed && _pane != null && (_pane.Load != null || _pane.LoadPending != null))
            {
                lock (_infoGate)
                {
                    _infoDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                    _infoSubscribed = true;
                }
                _pane.InfoChanged += QueueInfoRefresh;
            }

            // Whichever of these runs, it runs BEFORE _pane.Schema is read below, and must keep doing so:
            // the core Preferences pane rebuilds a field's Options from inside Load (OptionsShell's "who
            // speaks" dropdown is filled from the pets actually on screen), so reading the schema first
            // would render the previous open's list.
            IReadOnlyDictionary<string, string> values = null;
            // Load's (or LoadPending's) own answer, before any unsaved edit is put back over it below: _stored.
            IReadOnlyDictionary<string, string> stored = null;
            // The pending values a LoadPending pane's own answer was asked for: its typed secrets go back over the
            // presence hint it answers for them, below.
            IReadOnlyDictionary<string, string> askedPending = null;
            if (_pane != null && _pane.LoadPending != null)
            {
                // LoadPending REPLACES Load for a module that supplies one, rather than running alongside
                // it: two sources for the same value would make "which one wins" a per-field accident. A
                // first build has nothing on screen yet and so passes the empty dictionary, which is the
                // same "nothing pending, answer from what is stored" case the module already handles.
                //
                // That same case is the STORED baseline, asked for separately whenever the build is handed
                // anything (N-modules-update-all-02, N-pane-rebuild-02). The baseline was the answer to the pending
                // values, which already carries the edits, so a cascade's edits measured as unchanged: the next
                // ReloadPaneAfter action found nothing to carry and dropped them, and a typed secret came back as
                // the module's presence hint, both shown and stored, so it was never put back in its box. The
                // stored read runs FIRST: a module may build its schema inside LoadPending (AgentFlow does), and
                // the host reads Schema after the last call, which has to be the one the screen is built from.
                OptionsPane loading = _pane;
                Func<IReadOnlyDictionary<string, string>, IReadOnlyDictionary<string, string>> ask = delegate(IReadOnlyDictionary<string, string> onScreen)
                {
                    try { return loading.LoadPending(onScreen); } catch { return null; }
                };
                if (pending != null && pending.Count > 0)
                {
                    // A ReloadOnChange cascade.
                    stored = ask(new Dictionary<string, string>(StringComparer.Ordinal));
                    values = ask(pending);
                    askedPending = pending;
                }
                else if (afterAction != null)
                {
                    // A ReloadPaneAfter action. What is stored now carries the action's writes; the module is asked
                    // again with the user's edits the action did not write (and ONLY those, so a field it did write,
                    // a reset to defaults, is not handed back the value it replaced), so a field derived from an
                    // edit, the animations of the pet picked by a cascade before the press, is built from that edit.
                    stored = ask(new Dictionary<string, string>(StringComparer.Ordinal));
                    Dictionary<string, string> carry = EditsToCarry(stored, afterAction.Before, afterAction.OnScreen);
                    values = carry.Count > 0 ? ask(carry) : stored;
                    if (values == null) values = stored;
                    askedPending = carry;
                }
                else
                {
                    values = ask(pending ?? new Dictionary<string, string>(StringComparer.Ordinal));
                    stored = values;
                }
                // A stored read that failed leaves the answer itself as the baseline, which is what it always was.
                if (stored == null) stored = values;
            }
            else
            {
                try { if (_pane != null && _pane.Load != null) values = _pane.Load(); } catch { values = null; }
                stored = values;
                // A ReloadOnChange cascade on a pane that supplies only Load: Load answers from the STORE,
                // so the value the user just picked (and every other unsaved edit) is put back over it,
                // the same way LoadPending is handed the screen state above. Without this the stash was
                // taken and dropped, the edit snapped back to the stored value, and Apply lit with nothing
                // new to save (RA-331). Load's own keys win nowhere here on purpose: nothing was saved
                // between the edit and this rebuild, so every difference is the user's.
                if (pending != null && pending.Count > 0)
                {
                    var overlaid = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (values != null)
                        foreach (KeyValuePair<string, string> kv in values) overlaid[kv.Key] = kv.Value;
                    foreach (KeyValuePair<string, string> kv in pending) overlaid[kv.Key] = kv.Value;
                    values = overlaid;
                }
            }
            if (values == null) values = new Dictionary<string, string>();
            if (stored == null) stored = new Dictionary<string, string>(StringComparer.Ordinal);
            IReadOnlyList<SettingField> schema = _pane != null ? _pane.Schema : null;
            // Every Secret field has a baseline, "" where Load leaves its key out, which the ABI allows ("return "" or
            // omit") (N-pane-rebuild-01). The merge below and the unsaved-edit test both skip a key with no baseline,
            // so a secret typed on such a pane was neither counted nor carried, and died on a reloading button. On a
            // LoadPending pane the secret typed on the screen this build replaces goes back over the presence hint the
            // module answers for it (N-pane-rebuild-02), as the Load-only overlay above already puts it back.
            values = WithSecretBaselines(values, schema, askedPending);
            stored = WithSecretBaselines(stored, schema, null);

            // A ReloadPaneAfter action just ran: put the user's unsaved edits back over the fields it
            // did not itself write, and remember what it reported so the rebuilt row can say it again.
            if (afterAction != null)
            {
                int restored;
                values = MergeAfterAction(values, afterAction.Before, afterAction.OnScreen, out restored);
                _actionMessages = afterAction.Messages;
            }
            _loaded = values;
            // NOT values: an edit just put back is still unsaved, and the next action has to see it as one.
            _stored = stored;

            // Bucket fields + actions by Group (first-appearance order; null/"" = an untitled default card).
            var order = new List<string>();
            var groupFields = new Dictionary<string, List<SettingField>>(StringComparer.Ordinal);
            var groupActions = new Dictionary<string, List<PaneAction>>(StringComparer.Ordinal);
            if (schema != null)
                foreach (SettingField f in schema)
                {
                    if (f == null || string.IsNullOrEmpty(f.Id)) continue;
                    if (!_fieldsById.ContainsKey(f.Id)) _fieldsById[f.Id] = f;
                    string g = f.Group ?? "";
                    if (!groupFields.ContainsKey(g)) { groupFields[g] = new List<SettingField>(); groupActions[g] = new List<PaneAction>(); order.Add(g); }
                    groupFields[g].Add(f);
                }
            IReadOnlyList<PaneAction> actions = _pane != null ? _pane.Actions : null;
            if (actions != null)
                foreach (PaneAction a in actions)
                {
                    if (!CanRenderAction(a)) continue;
                    string g = a.Group ?? "";
                    if (!groupFields.ContainsKey(g)) { groupFields[g] = new List<SettingField>(); groupActions[g] = new List<PaneAction>(); order.Add(g); }
                    groupActions[g].Add(a);
                }

            // FullWidth and PinTop are card-level, and read from the group's FIRST field only. A card cannot
            // be half wide, so letting any member vote would make the answer depend on schema order in a way
            // the module author never sees; the first field is the one they can point at. A group built only
            // from actions has no first field and therefore gets neither.
            //
            // Pinned cards move ahead of the rest as a STABLE partition, so a module that pins two cards
            // still controls which of the two comes first, and the unpinned ones keep the order they were
            // declared in. Dynamic list cards are appended after all of these, as before.
            var pinnedFirst = new List<string>();
            var unpinned = new List<string>();
            foreach (string g in order)
            {
                if (FirstFieldOf(groupFields[g]) != null && FirstFieldOf(groupFields[g]).PinTop) pinnedFirst.Add(g);
                else unpinned.Add(g);
            }
            pinnedFirst.AddRange(unpinned);
            order = pinnedFirst;

            // Each group renders as a titled card; cards flow into responsive columns via a masonry panel
            // (each card drops into the shortest column) so a small card next to a tall one doesn't leave a gap.
            var cards = new MasonryPanel { Margin = new Thickness(4) };
            foreach (string g in order)
            {
                var inner = new StackPanel();
                SettingField lead = FirstFieldOf(groupFields[g]);
                // Card-level, read from the first field like FullWidth and PinTop (host 1.4.0). A card that
                // names none of these keeps exactly the tree it always had: title, rows, separator and action
                // rows, all children of one panel. A card that does gets a BODY panel holding the rows and
                // actions, so the whole of it can be greyed as one.
                string cardWhen = lead != null && !string.IsNullOrEmpty(lead.CardEnabledWhen) ? lead.CardEnabledWhen : null;
                bool collapsible = lead != null && lead.Collapsible;
                bool dressed = cardWhen != null || collapsible;
                Panel body = dressed ? new StackPanel() : (Panel)inner;
                if (!dressed && !string.IsNullOrEmpty(g))
                    inner.Children.Add(new TextBlock { Text = g, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) });
                Func<bool> cardLive = cardWhen == null ? null : (Func<bool>)delegate { return IsSatisfied(cardWhen); };
                foreach (SettingField f in groupFields[g])
                {
                    string cur;
                    if (!values.TryGetValue(f.Id, out cur)) cur = "";
                    body.Children.Add(BuildRow(f, cur ?? "", cardLive));
                }
                if (groupActions[g].Count > 0)
                {
                    // Action buttons (S5b): the schema is data-only, so things a module DOES (test a
                    // connection, clear history, ...) render as async buttons with a status line.
                    if (groupFields[g].Count > 0) body.Children.Add(new Separator { Margin = new Thickness(0, 6, 0, 4) });
                    foreach (PaneAction a in groupActions[g]) body.Children.Add(BuildActionRow(a, "group " + g, cardLive));
                }
                if (dressed) DressCard(inner, body, g, cardWhen, collapsible ? lead : null, groupFields[g], groupActions[g]);
                cards.Children.Add(NewCard(inner, g, lead != null && lead.FullWidth));
            }

            // Dynamic list cards (checkable item lists a flat schema can't express, e.g. fortune packs/genres).
            IReadOnlyList<ListCard> lists = _pane != null ? _pane.Lists : null;
            if (lists != null)
                foreach (ListCard lc in lists)
                    if (lc != null) cards.Children.Add(BuildListCard(lc));

            var root = new StackPanel { Margin = new Thickness(4) };
            root.Children.Add(new TextBlock
            {
                Text = _pane != null ? (_pane.Title ?? "") : "",
                FontWeight = FontWeights.Bold,
                FontSize = 14,
                Margin = new Thickness(4, 0, 0, 6),
            });
            root.Children.Add(cards);
            // Now that every reader exists, settle the EnabledWhen states once. Doing it as each row was
            // built would leave a dependent that names a later field reading nothing and starting enabled.
            RefreshEnabledStates();
            _shownAtBuild = Collect();
            _suppressDirty = false;   // initial values are in place; from here real edits mark the pane dirty
            // Own ScrollViewer so the pane scrolls (incl. the mouse wheel) without an outer one to nest in.
            _scroller = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = root,
            };
            // A rebuild of the pane on screen goes back to the place the view it replaces was showing (host 1.5.0,
            // N-rem-cloud-01); a fresh open carries nothing and starts at the top.
            //
            // Asked for here, before the new pane has laid out, and deliberately NOT clamped here. Before its first
            // layout a ScrollViewer knows no extent and every height on it reads 0, so a request clamped by hand now
            // (against ScrollableHeight) asks for 0 and restores to the top: that is the restore before layout that
            // does nothing. Unclamped, the ScrollViewer holds the request until its presenter has laid the content
            // out, then carries it out coerced to that extent, so the clamp to the new scrollable height happens
            // after layout, and a place below the end of a pane that came back shorter lands at its new bottom.
            // Nothing is left listening afterwards. Measured headless on .NET 10 on 2026-10-07 and pinned by
            // --wpf-options-selftest through a real settings window, so a runtime that stopped honouring an early
            // request would fail the gate rather than the user. Considered first and refused: a ScrollChanged
            // handler that waits for a viewport, asks, and unsubscribes. It measured the same, and its wait was a
            // branch no input could make matter (every TextBox's own ScrollViewer bubbles ScrollChanged up through
            // this one before it has a viewport, and a request made then still landed).
            if (carried != null && carried.VerticalOffset > 0) _scroller.ScrollToVerticalOffset(carried.VerticalOffset);
            if (_infoBlocks.Count == 0) DetachInfoNotifications();
            return _scroller;
        }

        /// <summary>The group's first field, or null for a group that is nothing but action buttons. The
        /// card-level flags (<see cref="SettingField.FullWidth"/>, <see cref="SettingField.PinTop"/>) are
        /// read from it and from nowhere else.</summary>
        private static SettingField FirstFieldOf(List<SettingField> fields)
        {
            return (fields != null && fields.Count > 0) ? fields[0] : null;
        }

        /// <summary>Muted secondary text the host 1.4.0 primitives draw (a card's reason line and counts, a path's
        /// folder, a list item's detail): the same grey the EmptyHint and the version stamp already use.</summary>
        private static readonly Brush MutedBrush = FrozenBrush(Color.FromRgb(0x80, 0x80, 0x80));

        /// <summary>A greyed card's reason line: a little lighter than <see cref="MutedBrush"/>, because it is the
        /// one sentence on a greyed card that has to be read, and italic, as the approved mockup drew it.</summary>
        private static readonly Brush ReasonBrush = FrozenBrush(Color.FromRgb(0x8C, 0x8C, 0x8C));

        /// <summary>A greyed card's TITLE dims only this far: the title says which card is greyed and the reason
        /// line under it says why, so both stay readable while everything in the body dims fully.</summary>
        internal const double GreyedTitleOpacity = 0.75;

        private static Brush FrozenBrush(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        /// <summary>
        /// Put the card chrome around a BODY panel that holds a card's rows and actions (host 1.4.0, lane
        /// feature/settings-primitives): the title, the reason line of <see cref="SettingField.CardEnabledWhen"/>,
        /// and the body. Only cards that use one of the card-level primitives come here; every other card keeps
        /// the flat tree it always had.
        /// </summary>
        /// <param name="collapsibleLead">The group's first field when it sets <see cref="SettingField.Collapsible"/>,
        /// else null.</param>
        private void DressCard(StackPanel inner, Panel body, string group, string cardWhen, SettingField collapsibleLead,
            List<SettingField> fields, List<PaneAction> actions)
        {
            string key = group ?? "";
            TextBlock title = null;
            if (!string.IsNullOrEmpty(group))
                title = new TextBlock { Text = group, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) };
            TextBlock reason = null;
            if (cardWhen != null)
            {
                reason = new TextBlock
                {
                    Foreground = ReasonBrush,
                    FontStyle = FontStyles.Italic,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, -3, 0, 6),
                    Visibility = Visibility.Collapsed,
                };
                _cardReasons[key] = reason;
            }

            if (collapsibleLead == null)
            {
                if (title != null) inner.Children.Add(title);
                if (reason != null) inner.Children.Add(reason);
                inner.Children.Add(body);
            }
            else
            {
                // SettingField.Collapsible: the title row becomes the expander's header, with the count beside
                // the title and the reason line (if any) under it, so a CLOSED card still says what it holds and
                // why it is greyed. An Expander rather than a clickable title, so it takes focus and Space like
                // the list cards' group headers already do, and reads the same under the dark theme.
                var titleLine = new StackPanel { Orientation = Orientation.Horizontal };
                if (title != null)
                {
                    title.Margin = new Thickness(0);
                    titleLine.Children.Add(title);
                }
                string count = CardCountSummary(fields, actions);
                if (count.Length > 0)
                    titleLine.Children.Add(new TextBlock
                    {
                        Text = count,
                        Foreground = MutedBrush,
                        Margin = new Thickness(title != null ? 8 : 0, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                    });
                var header = new StackPanel();
                header.Children.Add(titleLine);
                if (reason != null)
                {
                    reason.Margin = new Thickness(0, 2, 0, 0);
                    header.Children.Add(reason);
                }
                body.Margin = new Thickness(0, 6, 0, 0);
                var expander = new CardExpander { Header = header, Content = body, IsExpanded = IsCardOpen(key, collapsibleLead) };
                // Its header is a panel, which UI Automation reads no name from: named after the card, and the count
                // beside the title as its help text.
                LabelForAutomation(expander, title, !string.IsNullOrEmpty(group) ? group : (_pane != null ? (_pane.Title ?? "") : ""), count);
                // What the card is showing, kept for the next rebuild of this pane (StashViewState). Recorded on
                // every change, the user's or code's, and only for THIS expander: Expanded and Collapsed are
                // routed events, and one raised inside the body must not be taken for the card's own.
                _cardOpen[key] = expander.IsExpanded;
                expander.Expanded += delegate(object sender, RoutedEventArgs e) { if (ReferenceEquals(e.OriginalSource, expander)) _cardOpen[key] = true; };
                expander.Collapsed += delegate(object sender, RoutedEventArgs e) { if (ReferenceEquals(e.OriginalSource, expander)) _cardOpen[key] = false; };
                _cardExpanders[key] = expander;
                inner.Children.Add(expander);
            }
            if (cardWhen == null) return;

            // Greyed as ONE element, like a row is, so every row and every button inside dims by the same amount
            // and IsEnabled reaches every one of them through the panel. The rows' own updaters dim only while
            // this card is live (BuildRow), so a row greyed twice is still dimmed once.
            TextBlock titleBlock = title, reasonBlock = reason;
            _enableUpdaters.Add(delegate
            {
                bool live = IsSatisfied(cardWhen);
                body.IsEnabled = live;
                DimGreyed(body, !live);
                reasonBlock.Text = live ? "" : CardGateReason(cardWhen);
                reasonBlock.Visibility = live ? Visibility.Collapsed : Visibility.Visible;
                if (titleBlock != null)
                {
                    if (live) titleBlock.ClearValue(UIElement.OpacityProperty);
                    else titleBlock.Opacity = GreyedTitleOpacity;
                }
            });
        }

        /// <summary>
        /// What a card greyed by <see cref="SettingField.CardEnabledWhen"/> says under its title: the field it
        /// waits on by LABEL, and that field's value on screen, so the sentence names what the user can see and
        /// change. A field that is not in the schema is named by its id, which is the best there is.
        /// </summary>
        private string CardGateReason(string cardWhen)
        {
            int eq = cardWhen.IndexOf('=');
            string otherId = eq > 0 ? cardWhen.Substring(0, eq).Trim() : cardWhen.Trim();
            SettingField other;
            _fieldsById.TryGetValue(otherId, out other);
            string label = other != null && !string.IsNullOrEmpty(other.Label) ? other.Label : otherId;
            string value = CurrentValueOf(otherId);
            // A Bool's value is "true"/"false" on the wire; the user saw a ticked or empty box.
            if (other != null && other.Kind == SettingKind.Bool) value = ParseBool(value) ? "on" : "off";
            return CardGateReasonText(label, value);
        }

        /// <summary>The reason sentence itself, pure so the self-test can pin its wording.</summary>
        internal static string CardGateReasonText(string label, string value)
        {
            return string.IsNullOrEmpty(value)
                ? "Not used while “" + (label ?? "") + "” is not set."
                : "Not used while “" + (label ?? "") + "” is " + value + ".";
        }

        /// <summary>A greyed card's reason line by group name, for the self-test; null when the card has no
        /// CardEnabledWhen.</summary>
        internal TextBlock CardReasonFor(string group)
        {
            TextBlock reason;
            return _cardReasons.TryGetValue(group ?? "", out reason) ? reason : null;
        }

        // The shared titled-card chrome, used by both schema-group cards and dynamic list cards.
        //
        // A full-width card leaves Width UNSET instead of setting a bigger number. The fixed width
        // (MasonryPanel.CardWidth, 360) is half of the story: the other half is the margin on each side
        // (CardMargin, 4), which the masonry panel's 368 column pitch is built around. A card that spans n
        // columns is 368n minus that same gutter, and only the panel knows n, so the card stretches into
        // the slot the panel gives it rather than guessing.
        private Border NewCard(UIElement child, string title, bool fullWidth = false)
        {
            var card = new SettingsCard
            {
                BorderBrush = Brushes.Gray,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(MasonryPanel.CardMargin),
                Padding = new Thickness(8),
                Child = child,
            };
            // Named after its title; the untitled default card is the pane's own, so it takes the pane's title.
            System.Windows.Automation.AutomationProperties.SetName(card,
                !string.IsNullOrEmpty(title) ? title : (_pane != null ? (_pane.Title ?? "") : ""));
            if (fullWidth) card.HorizontalAlignment = HorizontalAlignment.Stretch;
            else card.Width = MasonryPanel.CardWidth;
            MasonryPanel.SetSpanAllColumns(card, fullWidth);
            return card;
        }

        // Render a ListCard: a titled card with a scrollable list of checkboxes (label + optional detail)
        // that toggle live via SetChecked, plus any card-level action buttons. An empty list shows EmptyHint.
        private Border BuildListCard(ListCard lc)
        {
            var inner = new StackPanel();
            if (!string.IsNullOrEmpty(lc.Title))
                inner.Children.Add(new TextBlock { Text = lc.Title, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) });

            IReadOnlyList<ListItem> items = null;
            try { if (lc.LoadItems != null) items = lc.LoadItems(); } catch { items = null; }

            var rows = new List<KeyValuePair<ListItem, CheckBox>>();
            if (items == null || items.Count == 0)
            {
                inner.Children.Add(BuildEmptyHint(string.IsNullOrEmpty(lc.EmptyHint) ? "Nothing here yet." : lc.EmptyHint));
            }
            else
            {
                // One checkbox per item, built once and reused by the filter (rebuilding on every keystroke
                // would drop the live checked state the module tracks between pane reloads).
                // The element the filter shows or hides for each box: the box itself, or the row that holds it
                // beside its detail (host 1.4.0), which must go with it.
                var shownAs = new Dictionary<CheckBox, FrameworkElement>();
                foreach (ListItem it in items)
                {
                    if (it == null || string.IsNullOrEmpty(it.Id)) continue;
                    string text = it.Label ?? it.Id;
                    // P6, host 1.4.0: the Detail ("964 lines") is a muted column on the right instead of being
                    // appended to the label, so a long list reads as names with their figures lined up beside
                    // them. The label trims rather than running under the column. An item with no Detail is
                    // built exactly as before, a box whose content is its label.
                    // Trimmed once (lane H round 2, H-14): a whitespace-only Detail is no detail, so it adds neither a blank
                    // column nor a trailing ", " to the box's accessible name, nor a blank help text.
                    string detailText = (it.Detail ?? "").Trim();
                    bool hasDetail = detailText.Length > 0;
                    // Set IsChecked in the initializer (before wiring events) so building the card doesn't
                    // fire SetChecked for the initial state — only genuine user clicks call back.
                    var cb = new CheckBox
                    {
                        Content = hasDetail ? (object)new TextBlock { Text = text, TextTrimming = TextTrimming.CharacterEllipsis } : text,
                        IsChecked = it.Checked,
                        Margin = new Thickness(0, 2, 0, 2),
                        Tag = it.Id,
                    };
                    // N-broker-row-accessibility-01 (AgentBroker 1.10.5 marathon lane H): the detail is part of what the row
                    // says, so it is part of the box's accessible name and its help text. A UI Automation dump of the
                    // installed Settings showed each Paired broker's detail as a separate, non-focusable Text element BEFORE
                    // its checkbox, whose name carried the label alone and whose help text was empty, so a screen reader
                    // focusing an Awaiting row's box would not hear the comparison code that sits in its detail.
                    LabelForAutomation(cb, null,
                        hasDetail ? text + ", " + detailText : text,
                        hasDetail ? detailText : null);
                    FrameworkElement shown = cb;
                    if (hasDetail)
                    {
                        // A two-column Grid, box first: the old DockPanel docked the detail right by adding it FIRST, which
                        // put the detail ahead of its box in the visual tree and so in the automation tree too. The label
                        // still trims in the star column, and the muted figures still line up on the right.
                        var line = new Grid();
                        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                        var detail = new TextBlock
                        {
                            Text = detailText,
                            Foreground = MutedBrush,
                            Margin = new Thickness(8, 0, 4, 0),
                            VerticalAlignment = VerticalAlignment.Center,
                        };
                        Grid.SetColumn(cb, 0);
                        Grid.SetColumn(detail, 1);
                        line.Children.Add(cb);
                        line.Children.Add(detail);
                        shown = line;
                    }
                    shownAs[cb] = shown;
                    if (lc.SetChecked != null)
                    {
                        bool wasChecked = it.Checked;
                        Action<bool> set;
                        // Deferred only where something will flush the stage: the stage is emptied by
                        // Save(), and a pane without Save has no Apply, so its staged ticks were never
                        // flushed and went with the view, while the box on screen said otherwise
                        // (RA-332). On such a pane a deferred card behaves as a live one.
                        if (lc.DeferChanges && _pane != null && _pane.Save != null)
                        {
                            // Staged: the box moves now, the module hears about it at Apply. Re-ticking back
                            // to the loaded state drops the entry entirely, so applying never re-does work
                            // for an item the user only passed through.
                            set = delegate(bool v)
                            {
                                if (v == wasChecked) _pendingChecks.Remove(lc, (string)cb.Tag);
                                else _pendingChecks.Set(lc, (string)cb.Tag, v);
                                Dirty();
                            };
                            // Apply flushed the stage into the module, so what the box shows is now the stored state.
                            // Without this the baseline stayed the pre-Apply one, and ticking the box back read as "no
                            // change" and was never sent (N-audit-1106-033).
                            _rebaseDeferredBoxes.Add(delegate { wasChecked = cb.IsChecked == true; });
                        }
                        else
                        {
                            set = delegate(bool v) { try { lc.SetChecked((string)cb.Tag, v); } catch { } };
                        }
                        cb.Checked += delegate { set(true); };
                        cb.Unchecked += delegate { set(false); };
                    }
                    rows.Add(new KeyValuePair<ListItem, CheckBox>(it, cb));
                }

                bool grouped = false;
                foreach (KeyValuePair<ListItem, CheckBox> r in rows)
                    if (!string.IsNullOrWhiteSpace(r.Key.Group)) { grouped = true; break; }

                var listPanel = new StackPanel();
                // Expanders by group (preserving first-seen group order) so filtering can re-show them.
                var groupExpanders = new List<KeyValuePair<Expander, List<CheckBox>>>();
                // Everything that reflects the item boxes -- each group header's box and count, the master row
                // (host 1.4.0) -- refreshes together, after any single tick and after any bulk one, so a group
                // header and the "All" row can never disagree about the same items.
                var refreshers = new List<Action>();
                Action refreshAll = delegate { foreach (Action refresh in refreshers) refresh(); };
                if (!grouped)
                {
                    foreach (KeyValuePair<ListItem, CheckBox> r in rows) listPanel.Children.Add(shownAs[r.Value]);
                }
                else
                {
                    var order = new List<string>();
                    var byGroup = new Dictionary<string, List<KeyValuePair<ListItem, CheckBox>>>(StringComparer.OrdinalIgnoreCase);
                    foreach (KeyValuePair<ListItem, CheckBox> r in rows)
                    {
                        string g = string.IsNullOrWhiteSpace(r.Key.Group) ? "Other" : r.Key.Group.Trim();
                        List<KeyValuePair<ListItem, CheckBox>> bucket;
                        if (!byGroup.TryGetValue(g, out bucket))
                        {
                            bucket = new List<KeyValuePair<ListItem, CheckBox>>();
                            byGroup[g] = bucket;
                            order.Add(g);
                        }
                        bucket.Add(r);
                    }
                    order.Sort(StringComparer.OrdinalIgnoreCase);
                    foreach (string g in order)
                    {
                        List<KeyValuePair<ListItem, CheckBox>> bucket = byGroup[g];
                        var groupPanel = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
                        var boxes = new List<CheckBox>();
                        foreach (KeyValuePair<ListItem, CheckBox> r in bucket) { groupPanel.Children.Add(shownAs[r.Value]); boxes.Add(r.Value); }
                        // Header = a whole-group checkbox + the label. Without it, turning off a section
                        // (e.g. 19 NSFW packs) means 19 individual clicks. A plain string header would also
                        // render with Expander's own unthemed foreground, unreadable on the dark card; a
                        // TextBlock picks up the theme's implicit style.
                        var header = new StackPanel { Orientation = Orientation.Horizontal };
                        var groupCheck = new CheckBox
                        {
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(0, 0, 6, 0),
                            ToolTip = "Turn this whole group on or off",
                        };
                        // A box with no content, which UI Automation read as a nameless check box.
                        LabelForAutomation(groupCheck, null, "All in " + g, "Turn this whole group on or off");
                        header.Children.Add(groupCheck);
                        header.Children.Add(new TextBlock
                        {
                            Text = g,
                            FontWeight = FontWeights.SemiBold,
                            VerticalAlignment = VerticalAlignment.Center,
                        });
                        // P6, host 1.4.0: ticked of total ("12 of 18") instead of the bare size "(18)", so a
                        // collapsed list still says what is on in each group. Kept current by the refresh below.
                        var groupCount = new TextBlock
                        {
                            Foreground = MutedBrush,
                            Margin = new Thickness(8, 0, 0, 0),
                            VerticalAlignment = VerticalAlignment.Center,
                        };
                        header.Children.Add(groupCount);

                        // Reflect the children: all on = checked, none = unchecked, mixed = indeterminate.
                        // IsThreeState stays FALSE so a user click is a simple on/off (the null state is
                        // only ever set in code); _syncingGroup stops the two directions fighting.
                        List<CheckBox> groupBoxes = boxes;
                        Action refreshGroupCheck = delegate
                        {
                            int on = 0;
                            foreach (CheckBox cb in groupBoxes) if (cb.IsChecked == true) on++;
                            _syncingGroup = true;
                            groupCheck.IsChecked = on == 0 ? (bool?)false : (on == groupBoxes.Count ? (bool?)true : null);
                            _syncingGroup = false;
                            groupCount.Text = on + " of " + groupBoxes.Count;
                        };
                        refreshers.Add(refreshGroupCheck);
                        groupCheck.Click += delegate(object sender, RoutedEventArgs e)
                        {
                            // Handled: otherwise the click bubbles to the Expander's toggle and also
                            // expands/collapses the section the user was only trying to tick.
                            e.Handled = true;
                            bool target = groupCheck.IsChecked == true;
                            _syncingGroup = true;
                            // Each child's own Checked/Unchecked still fires, so the module's SetChecked
                            // runs per item exactly as if they had been clicked individually.
                            foreach (CheckBox cb in groupBoxes)
                                if ((cb.IsChecked == true) != target) cb.IsChecked = target;
                            _syncingGroup = false;
                            refreshAll();
                        };

                        var expander = new CardExpander
                        {
                            Header = header,
                            IsExpanded = !lc.CollapseGroups,
                            Content = groupPanel,
                            Margin = new Thickness(0, 2, 0, 2),
                        };
                        LabelForAutomation(expander, null, g);
                        listPanel.Children.Add(expander);
                        groupExpanders.Add(new KeyValuePair<Expander, List<CheckBox>>(expander, boxes));
                    }
                }

                if (lc.Filterable)
                {
                    var filterBox = new TextBox { Margin = new Thickness(0, 0, 0, 6), Tag = "Filter" };
                    LabelForAutomation(filterBox, null, string.IsNullOrEmpty(lc.Title) ? "Filter" : "Filter " + lc.Title);
                    filterBox.TextChanged += delegate
                    {
                        string q = (filterBox.Text ?? "").Trim();
                        foreach (KeyValuePair<ListItem, CheckBox> r in rows)
                            shownAs[r.Value].Visibility = MatchesFilter(r.Key, q) ? Visibility.Visible : Visibility.Collapsed;
                        // A group whose every row is filtered out hides too, and a search auto-expands the
                        // groups that still have hits so results aren't buried behind a collapsed header.
                        foreach (KeyValuePair<Expander, List<CheckBox>> ge in groupExpanders)
                        {
                            bool anyVisible = false;
                            foreach (CheckBox cb in ge.Value) if (shownAs[cb].Visibility == Visibility.Visible) { anyVisible = true; break; }
                            ge.Key.Visibility = anyVisible ? Visibility.Visible : Visibility.Collapsed;
                            if (anyVisible && q.Length > 0) ge.Key.IsExpanded = true;
                        }
                    };
                    inner.Children.Add(filterBox);
                }

                // P5, ListCard.MasterToggle (host 1.4.0): the "All" row, between the filter and the list.
                if (!string.IsNullOrEmpty(lc.MasterToggle))
                    inner.Children.Add(BuildMasterToggle(lc.MasterToggle, rows, refreshers, refreshAll));

                // Every tick refreshes the headers and the master row; a bulk one (a group's box, the master
                // row) refreshes them once, at its end, which is what _syncingGroup holds these back for.
                foreach (KeyValuePair<ListItem, CheckBox> r in rows)
                {
                    r.Value.Checked += delegate { if (!_syncingGroup) refreshAll(); };
                    r.Value.Unchecked += delegate { if (!_syncingGroup) refreshAll(); };
                }
                refreshAll();

                // Cap height so a long list scrolls inside the card instead of making one giant column.
                inner.Children.Add(new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    MaxHeight = 260,
                    Content = listPanel,
                });
            }

            if (lc.Actions != null && lc.Actions.Count > 0)
            {
                inner.Children.Add(new Separator { Margin = new Thickness(0, 6, 0, 4) });
                foreach (PaneAction a in lc.Actions)
                    if (CanRenderAction(a))
                        inner.Children.Add(BuildActionRow(a, "list " + (lc.Title ?? ""), null, () =>
                        {
                            var ids = new List<string>();
                            foreach (var pair in rows)
                                if (pair.Value.IsChecked == true) ids.Add((string)pair.Value.Tag);
                            return ids;
                        }));
            }

            return NewCard(inner, lc.Title);
        }

        /// <summary>
        /// A list card's EmptyHint. Grey text, as it always was, unless it starts with ✓ or ✗ (P7, host 1.4.0):
        /// then it is coloured as an action result is (<see cref="ShowActionStatus"/>) and drawn in a box tinted
        /// with the same colour, so a module can put a red error block in the card ("✗ Couldn't reach the
        /// catalog: ...") where a grey hint read like a placeholder. The tints are translucent so one box reads
        /// on the dark card and the light one.
        /// </summary>
        internal static FrameworkElement BuildEmptyHint(string hint)
        {
            var text = new TextBlock
            {
                Text = hint ?? "",
                Foreground = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4),
            };
            bool pass = text.Text.StartsWith("✓"), fail = text.Text.StartsWith("✗");
            if (!pass && !fail) return text;
            text.Foreground = pass ? Brushes.LimeGreen : Brushes.Salmon;
            text.Margin = new Thickness(0);
            Color tint = pass ? Colors.LimeGreen : Colors.Salmon;
            return new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x99, tint.R, tint.G, tint.B)),
                Background = new SolidColorBrush(Color.FromArgb(0x1F, tint.R, tint.G, tint.B)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(7, 5, 7, 5),
                Margin = new Thickness(0, 0, 0, 6),
                Child = text,
            };
        }

        /// <summary>
        /// <see cref="ListCard.MasterToggle"/> (host 1.4.0, lane feature/settings-primitives): one tri-state "All"
        /// row with "N of M" ticked beside it. A click moves every item box that differs, exactly the way a group
        /// header's box moves its group's: each box's own Checked/Unchecked runs, so SetChecked fires per changed
        /// item, or with DeferChanges the tick is staged for Apply, and the pane goes dirty, all as if each had
        /// been clicked. Rejected: calling SetChecked for every item directly, which would bypass the deferred
        /// stage and leave the boxes on screen saying something else. Every item, filtered or not: the row says
        /// "All" and counts all of them, so acting on a filtered subset would contradict its own count.
        /// </summary>
        private FrameworkElement BuildMasterToggle(string label, List<KeyValuePair<ListItem, CheckBox>> rows,
            List<Action> refreshers, Action refreshAll)
        {
            var master = new CheckBox
            {
                Content = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold },
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Turn every item on or off",
            };
            var count = new TextBlock { Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 4, 0) };
            var line = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(count, Dock.Right);
            line.Children.Add(count);
            line.Children.Add(master);
            refreshers.Add(delegate
            {
                int on = 0;
                foreach (KeyValuePair<ListItem, CheckBox> r in rows) if (r.Value.IsChecked == true) on++;
                _syncingGroup = true;
                master.IsChecked = on == 0 ? (bool?)false : (on == rows.Count ? (bool?)true : null);
                _syncingGroup = false;
                count.Text = on + " of " + rows.Count;
            });
            master.Click += delegate
            {
                bool target = master.IsChecked == true;
                _syncingGroup = true;
                foreach (KeyValuePair<ListItem, CheckBox> r in rows)
                    if ((r.Value.IsChecked == true) != target) r.Value.IsChecked = target;
                _syncingGroup = false;
                refreshAll();
            };
            return new Border
            {
                BorderBrush = Brushes.Gray,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 2, 0, 4),
                Margin = new Thickness(0, 0, 0, 3),
                Child = line,
            };
        }

        // Case-insensitive substring match over the item's IDENTITY only: its name, its group, and its id.
        // Detail is deliberately excluded -- it holds generated metadata ("964 lines · spicy"), and the word
        // "lines" appears in every row, so including it made short queries match everything ("lin" hit every
        // pack). Anything genuinely worth filtering on belongs in the label or the group.
        internal static bool MatchesFilter(ListItem item, string query)
        {
            if (string.IsNullOrEmpty(query)) return true;
            return Contains(item.Label, query) || Contains(item.Group, query) || Contains(item.Id, query);
        }

        private static bool Contains(string haystack, string needle)
        {
            return !string.IsNullOrEmpty(haystack) &&
                haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool CanRenderAction(PaneAction action) =>
            action != null && (action.InvokeAsync != null || action.InvokeWithPendingAsync != null ||
                               _catalogHost?.IsBoundCatalogAction(action) == true);

        /// <summary>Colour a ✓/✗ result green/red so pass/fail is obvious without reading it.</summary>
        private static void ShowActionStatus(TextBlock status, string result)
        {
            status.Text = result ?? "";
            if (!string.IsNullOrEmpty(result) && result.StartsWith("✓")) status.Foreground = Brushes.LimeGreen;
            else if (!string.IsNullOrEmpty(result) && result.StartsWith("✗")) status.Foreground = Brushes.Salmon;
            else status.ClearValue(TextBlock.ForegroundProperty);
        }

        /// <param name="scope">The card the row renders in ("group &lt;name&gt;" for a field group's card,
        /// "list &lt;title&gt;" for a list card), which with the label names the row a carried message belongs
        /// to (<see cref="ActionMessageKey"/>).</param>
        /// <param name="cardLive">The row's card's <see cref="SettingField.CardEnabledWhen"/>, when it has one, as for
        /// <see cref="BuildRow"/>: a row greyed inside a card that is itself greyed is already dimmed by the card's body.</param>
        private FrameworkElement BuildActionRow(PaneAction action, string scope, Func<bool> cardLive = null,
            Func<IReadOnlyList<string>> checkedIds = null)
        {
            var lifetime = _actionLifetime.Token;
            bool boundCatalogAction = _catalogHost?.IsBoundCatalogAction(action) == true;
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3), LastChildFill = true };
            // MinWidth, not Width: a fixed 150 clipped every label longer than it, so the Remembrance card
            // offered a button reading "Browse for whisper-cli.." with the rest of the word cut off.
            var btn = new Button { Content = action.Label ?? "Run", MinWidth = 150, Height = 26, HorizontalAlignment = HorizontalAlignment.Left };
            DockPanel.SetDock(btn, Dock.Left);
            var status = new TextBlock { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            // This row may be the replacement for one whose action reported into a tree that has since
            // been discarded; if so, say it again rather than losing it to the rebuild it asked for.
            string carried;
            string messageKey = ActionMessageKey(scope, action.Label);
            if (_actionMessages != null && action.Label != null
                && _actionMessages.TryGetValue(messageKey, out carried))
                ShowActionStatus(status, carried);
            btn.Click += async delegate
            {
                // A disabled button REFUSES, rather than trusting that a disabled one cannot be clicked (host
                // 1.4.0). A button in a card greyed by CardEnabledWhen is disabled through its panel, and a click
                // that arrives anyway -- a raised event, a UI automation Invoke racing the greying -- must not run
                // an action the card says is not used. It also closes a second run while the first is working.
                if (boundCatalogAction && lifetime.IsCancellationRequested) return;
                if (!btn.IsEnabled) return;
                btn.IsEnabled = false;
                status.Text = "working…";
                status.ClearValue(TextBlock.ForegroundProperty);
                string result;
                // InvokeWithPendingAsync wins when a module supplies it, and it is handed what is on
                // screen RIGHT NOW -- Collect() is called here, before the await, so an edit made while
                // the action is running cannot retroactively change what the action was asked about.
                // Same precedence shape as LoadPending over Load in Build().
                try
                {
                    if (boundCatalogAction)
                    {
                        var click = _catalogHost.CatalogClickFor(_pane, action, checkedIds, lifetime);
                        result = click == null ? "" : await click.RunAsync() ?? "";
                    }
                    else
                        result = action.InvokeWithPendingAsync != null
                            ? await action.InvokeWithPendingAsync(Collect()) ?? ""
                            : action.InvokeAsync != null ? await action.InvokeAsync() ?? "" : "";
                }
                catch (Exception ex) { result = "failed: " + ex.Message; }
                if (boundCatalogAction && lifetime.IsCancellationRequested) return;
                // RevealsPath: the return value is a file to show in Explorer, not a message. Empty, or
                // already carrying a ✓/✗ marker, means the action chose to report the ordinary way instead
                // (it had no path to give), so it passes through untouched. Anything else is checked and
                // then either shown or refused, and the refusal lands in this same status line: that is the
                // only channel through which a module can learn it was refused at all.
                if (action.RevealsPath && !string.IsNullOrEmpty(result) && !result.StartsWith("✓") && !result.StartsWith("✗"))
                    result = RevealInExplorer(result);
                ShowActionStatus(status, result);
                btn.IsEnabled = true;
                // An action (e.g. reset-to-defaults) can ask the pane to rebuild so it shows the new values.
                if (action.ReloadPaneAfter && _requestReload != null)
                {
                    // Everything this row is holding dies with the rebuild -- the message just written and
                    // every unsaved edit on the pane -- so hand both to the view that replaces it.
                    bool hadUnsavedEdits = HasUnsavedEdits();
                    var messages = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (_actionMessages != null)
                        foreach (KeyValuePair<string, string> kv in _actionMessages) messages[kv.Key] = kv.Value;
                    if (action.Label != null) messages[messageKey] = result;
                    StashActionRebuild(_pane, new ActionRebuild
                    {
                        // What Load said, not what this view showed: an edit an earlier rebuild put back is
                        // still the user's, and only this baseline lets the next merge see it as one.
                        Before = _stored,
                        OnScreen = Collect(),
                        Messages = messages,
                    });
                    // ...and which collapsible cards were open, so the card this button sits in stays open.
                    StashViewState();

                    // The window declines when this pane is no longer the one on screen, or it has closed,
                    // since the button was clicked (F375). The stash must not outlive that: it is one
                    // slot, and a full one would feed this view's edits into the next build of the pane,
                    // whichever open that happens in. The message is lost with the row -- it belongs to a
                    // pane the user had already left -- and no unsaved-edit signal is raised, because the
                    // Apply it would light belongs to the pane that replaced this one.
                    if (!_requestReload())
                    {
                        TakeActionRebuild(_pane);
                        TakeViewState(_pane);
                        return;
                    }

                    // After, never before: the host greys Apply out at the END of a rebuild, so a signal
                    // raised any earlier is the one thing the rebuild is guaranteed to erase. Same
                    // ordering, and the same reason, as the ReloadOnChange cascade in FieldChanged.
                    if (hadUnsavedEdits) Dirty();
                }
            };
            row.Children.Add(btn);
            row.Children.Add(status);

            // PaneAction.EnabledWhen (host 1.7.0, BACKLOG N-cli-model-effort-05), read exactly the way a field's
            // EnabledWhen is in BuildRow: the same parser (IsSatisfied), the same updater list, so it settles once at the
            // end of Build and again after every edit, and it greys the WHOLE row, the result line with the button. The
            // button refuses through the row: a disabled panel disables what it holds, which is the IsEnabled the click
            // handler above checks before it runs anything, as for a button in a card greyed by CardEnabledWhen.
            if (!string.IsNullOrEmpty(action.EnabledWhen))
            {
                string actionWhen = action.EnabledWhen;
                FrameworkElement actionRow = row;
                _enableUpdaters.Add(delegate
                {
                    bool actionLive = IsSatisfied(actionWhen);
                    actionRow.IsEnabled = actionLive;
                    // Dimmed ONCE, as BuildRow's rows are: a greyed card's body already carries the dim.
                    DimGreyed(actionRow, !actionLive && (cardLive == null || cardLive()));
                });
            }
            return row;
        }

        /// <summary>
        /// Show a <see cref="PaneAction.RevealsPath"/> file in Explorer, or say why not.
        ///
        /// Narrowed to the OWNING MODULE's storage directory where the host knows it, and only falling
        /// back to the whole data root where it does not.
        ///
        /// The data-root-wide rule was arithmetically the same test -- every module's storage is
        /// <c>AppPaths.DataRoot\modules\{id}</c> -- but it let module A reveal a file in module B's folder,
        /// or in the app's own settings folder. The reason recorded here for not narrowing it was that "a
        /// PaneView is handed an OptionsPane and no module identity". That was true of the PANE and false
        /// of the HOST: CompanionHost now records which module contributed which pane during Init, so the
        /// identity was always available one call away.
        ///
        /// A null owner is not a failure. The Preferences pane is built by the host itself and legitimately
        /// has none, and it keeps the data-root rule, which is the rule it has always had.
        /// </summary>
        private string RevealInExplorer(string returned)
        {
            string refusal;
            string full = ResolveRevealTarget(returned, PermittedRevealRoot(), out refusal);
            if (full == null) return refusal;
            System.Diagnostics.ProcessStartInfo explorer = RevealStartInfo(full);
            if (explorer == null) return "✗ could not open Explorer: the Windows folder could not be found.";
            try
            {
                // Disposed, not dropped (RA-123), as the footer link is.
                using (System.Diagnostics.Process.Start(explorer))
                {
                }
            }
            catch (Exception ex) { return "✗ could not open Explorer: " + ex.Message; }
            return "✓ shown in Explorer";
        }

        /// <summary>
        /// The Explorer start behind <see cref="RevealInExplorer"/>, or null when the Windows folder cannot be read.
        /// Same shell-execute shape as the releases link in the window footer. /select highlights the file inside
        /// its folder rather than opening it, so even an allowed path is shown and never run: the verb stays
        /// "reveal" even if the file is an .exe the module just wrote.
        ///
        /// Explorer is named by its FULL PATH in the Windows folder, never by the bare "explorer.exe"
        /// (N-bd-w9-tests-scripts-2-03). Process.Start with UseShellExecute goes through ShellExecuteEx, and with
        /// no WorkingDirectory that searches the CURRENT directory before the Windows folder and System32 for a
        /// bare name. Measured 2026-11-08 on .NET 10 with this exact shape: a windowless stand-in copied into the
        /// current directory ran in place of a program from the Windows folder itself (the folder explorer.exe
        /// lives in; neither name has an App Paths entry) and in place of one from System32, and each real program
        /// ran in a control with nothing planted. The app never sets its own current directory, so it is the
        /// folder the app was started from (its own folder, on a double-click), and a file there named
        /// explorer.exe would have run with the module's path as its argument. A null refuses the reveal rather
        /// than falling back to the bare name. Split out from the start so --wpf-options-selftest can read the
        /// path without an Explorer window opening.
        /// </summary>
        internal static System.Diagnostics.ProcessStartInfo RevealStartInfo(string full)
        {
            string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrEmpty(windows)) return null;
            return new System.Diagnostics.ProcessStartInfo
            {
                FileName = System.IO.Path.Combine(windows, "explorer.exe"),
                Arguments = "/select,\"" + full + "\"",
                UseShellExecute = true,
            };
        }

        /// <summary>The narrowest root this pane's action may reveal inside. Deliberately total: any
        /// failure to resolve an owner yields the data root, so a reveal can never be made MORE permissive
        /// by this lookup, only less.</summary>
        private string PermittedRevealRoot()
        {
            string owner = null;
            try
            {
                DesktopAICompanion.Plugins.CompanionHost host =
                    Program.Mainthread != null ? Program.Mainthread.Host : null;
                owner = host != null ? host.ModuleOwningPane(_pane) : null;
            }
            catch { }
            return RevealRootFor(owner);
        }

        /// <summary>The root an action owned by <paramref name="ownerModuleId"/> may reveal inside; the
        /// app-wide data root when there is no owner. Split out from the lookup above so it is reachable
        /// from a self-test: the lookup needs a live Program.Mainthread and the DECISION does not, and an
        /// untestable decision is how the old data-root-wide rule went unexamined for so long.</summary>
        internal static string RevealRootFor(string ownerModuleId)
        {
            if (string.IsNullOrEmpty(ownerModuleId)) return AppPaths.DataRoot;
            return DesktopAICompanion.Plugins.CompanionHost.ModuleDataDirectoryPath(ownerModuleId);
        }

        /// <summary>
        /// The existence + containment check behind <see cref="PaneAction.RevealsPath"/>, kept apart from
        /// the shell call so a refusal can be asserted without an Explorer window opening. Returns the path
        /// to reveal, or null with the ✗ message to show beside the button.
        ///
        /// Containment is tested BEFORE existence, deliberately. The other order answers "does
        /// C:\Users\someone\taxes.pdf exist?" for any path a module cares to return, one refusal message at
        /// a time, which is a filesystem probe the plugin ABI does not otherwise offer.
        /// </summary>
        internal static string ResolveRevealTarget(string returned, string dataRoot, out string refusal)
        {
            refusal = null;
            // Trimmed of quotes as well as space: a module that built the string for a command line has
            // wrapped it, and refusing that would look like the containment check failing.
            string candidate = (returned ?? "").Trim().Trim('"');
            if (candidate.Length == 0) { refusal = "✗ refused: no path to show."; return null; }

            string full;
            try { full = System.IO.Path.GetFullPath(candidate); }
            catch (Exception ex) { refusal = "✗ refused: that path could not be read (" + ex.Message + ")"; return null; }

            const string outside = "✗ refused: that file is outside this app's data folder.";
            if (!IsUnder(full, dataRoot)) { refusal = outside; return null; }
            if (!System.IO.File.Exists(full)) { refusal = "✗ refused: that is not an existing file."; return null; }

            // A reparse point INSIDE the data root must not become a way to point outside it, and the
            // containment test has to be done on the path the OS will actually open.
            //
            // File.ResolveLinkTarget only resolves a link at the END of the path, which leaves the
            // EASIER escape open: a directory junction part way along one. A symbolic link needs
            // Developer Mode or elevation to create, a junction needs neither, so the cheap attack was
            // the unhandled one. GetFinalPathNameByHandle resolves every reparse point along the path
            // in one call, which is the only answer that is not a partial one.
            //
            // A failure here REFUSES rather than falling through. The previous shape swallowed the
            // exception and returned the unresolved path on the grounds that "nothing was learned" --
            // but not knowing where a path leads is the case this check exists for, and the whole
            // reason the verb is restricted at all is that an unrestricted one is a shell primitive
            // wearing a different name.
            string real;
            try { real = FinalPath(full); }
            catch (Exception ex)
            {
                refusal = "✗ refused: that path could not be resolved (" + ex.Message + ")";
                return null;
            }
            // ...and compared against the root resolved the SAME way (F376). `real` names the target
            // volume and directory after every reparse point on the way, while the root arrived as the
            // logical path AppPaths built, so a data root reached through a junction, a SUBST or mapped
            // drive, or a UNC path never matched it, and every in-root reveal was refused as "outside".
            // A root that cannot be resolved refuses too, on the same fail-closed grounds as the file.
            string realRoot;
            try { realRoot = FinalDirectoryPath(dataRoot); }
            catch (Exception ex)
            {
                refusal = "✗ refused: this app's data folder could not be resolved (" + ex.Message + ")";
                return null;
            }
            if (!IsUnder(real, realRoot)) { refusal = outside; return null; }

            return full;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet =
            System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern int GetFinalPathNameByHandleW(
            Microsoft.Win32.SafeHandles.SafeFileHandle handle, System.Text.StringBuilder path,
            int count, int flags);

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet =
            System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
            string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
            uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        private const uint FileShareAll = 0x1 | 0x2 | 0x4;        // FILE_SHARE_READ | WRITE | DELETE
        private const uint OpenExisting = 3;                        // OPEN_EXISTING
        private const uint FileFlagBackupSemantics = 0x02000000;    // FILE_FLAG_BACKUP_SEMANTICS: needed to open a directory

        /// <summary>
        /// Where a path REALLY leads, with every junction and symlink along it resolved.
        ///
        /// Opened with full sharing so a file another process is writing -- the diagnostic log being the
        /// obvious one, since showing it is what this feature is for -- does not fail to resolve.
        /// </summary>
        private static string FinalPath(string full)
        {
            using (Microsoft.Win32.SafeHandles.SafeFileHandle handle = System.IO.File.OpenHandle(
                       full, System.IO.FileMode.Open, System.IO.FileAccess.Read,
                       System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
            {
                return FinalPathOf(handle);
            }
        }

        /// <summary>
        /// The same resolution for a DIRECTORY (F376). File.OpenHandle refuses a directory, and
        /// Directory.ResolveLinkTarget resolves only a link at the END of the path -- not a junction part
        /// way along it, a SUBST or a mapped drive -- so neither substitutes for a handle opened with
        /// FILE_FLAG_BACKUP_SEMANTICS, which only CreateFileW offers. Zero access requested: the handle
        /// is for asking where the directory is, not for reading it.
        /// </summary>
        private static string FinalDirectoryPath(string directory)
        {
            using (Microsoft.Win32.SafeHandles.SafeFileHandle handle = CreateFileW(
                       System.IO.Path.GetFullPath(directory), 0, FileShareAll, IntPtr.Zero,
                       OpenExisting, FileFlagBackupSemantics, IntPtr.Zero))
            {
                if (handle == null || handle.IsInvalid)
                    throw new System.ComponentModel.Win32Exception(
                        System.Runtime.InteropServices.Marshal.GetLastWin32Error());
                return FinalPathOf(handle);
            }
        }

        private static string FinalPathOf(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
        {
            var buffer = new System.Text.StringBuilder(1024);
            int written = GetFinalPathNameByHandleW(handle, buffer, buffer.Capacity, 0);
            if (written <= 0)
                throw new System.ComponentModel.Win32Exception(
                    System.Runtime.InteropServices.Marshal.GetLastWin32Error());
            string resolved = buffer.ToString(0, Math.Min(written, buffer.Capacity));
            // The call returns the \\?\ form. Strip it so the comparison is against an ordinary
            // path, and leave the UNC form (\\?\UNC\server\share) alone rather than half-converting
            // it -- a mangled UNC would compare unequal to everything and refuse silently. Both sides
            // of the containment test come through here, so a UNC root compares like with like.
            const string Prefix = @"\\?\";
            if (resolved.StartsWith(Prefix, StringComparison.Ordinal)
                && !resolved.StartsWith(Prefix + "UNC", StringComparison.OrdinalIgnoreCase))
                resolved = resolved.Substring(Prefix.Length);
            return resolved;
        }

        /// <summary>Is an already-absolute path inside <paramref name="root"/>? The separator is appended
        /// to the root before comparing, so a sibling directory whose name merely starts the same way
        /// ("…\DesktopAICompanion-old\x" against "…\DesktopAICompanion") is not read as being inside it.</summary>
        private static bool IsUnder(string full, string root)
        {
            if (string.IsNullOrEmpty(full) || string.IsNullOrEmpty(root)) return false;
            string prefix;
            try { prefix = System.IO.Path.GetFullPath(root); } catch { return false; }
            if (prefix.Length == 0) return false;
            if (prefix[prefix.Length - 1] != System.IO.Path.DirectorySeparatorChar)
                prefix += System.IO.Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// What the pane hands back for an Int field: the typed number in the invariant culture, clamped into the field's
        /// declared Min/Max when it has a range.
        ///
        /// Non-Int fields and unparseable text pass through untouched. Unparseable rather than clamped on purpose: "" and
        /// "abc" are for the module's own GetInt fallback to resolve, and turning them into Min would silently invent a
        /// value the user never typed.
        ///
        /// INVARIANT FOR EVERY INT FIELD (F-A18, host 1.14.0). The typed text is read in the user's culture first and then
        /// in the invariant one (<see cref="TryParseTypedInt"/>), and what goes back is the invariant form, bounded or not,
        /// because the host's GetInt and ModuleKit's settings parse with the invariant culture. Before 1.14.0 a field with
        /// no range (Min == Max) went through raw, so sv-SE stored a typed U+2212 minus, its own sign, which the invariant
        /// reader rejects; and the current-culture parse alone rejected the ASCII hyphen a keyboard types in the 57
        /// cultures whose minus sign is neither a bare hyphen nor U+2212 (ar-*, he, fa, ur, ckb, ks, lrc, mzn), so a typed
        /// "-7" went through raw and unclamped, and the invariant reader then read it as -7 below the field's Min.
        ///
        /// Clamped on READ rather than on keystroke, because rejecting characters as they are typed
        /// makes it impossible to replace "300" with "45" -- you would have to pass through "30",
        /// "3" and "" -- and this pane has no per-field error channel to explain a refusal.
        /// </summary>
        internal static string ClampIfBounded(SettingField f, string text)
        {
            if (f == null || f.Kind != SettingKind.Int) return text;
            int value;
            if (!TryParseTypedInt(text, out value)) return text;
            if (f.Min != f.Max)
            {
                int low = Math.Min(f.Min, f.Max);
                int high = Math.Max(f.Min, f.Max);
                if (value < low) value = low;
                if (value > high) value = high;
            }
            return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>Typed text as an integer: the user's culture first (its own minus sign, sv-SE's U+2212 for one), then
        /// the invariant culture (the ASCII hyphen a keyboard types, which the ar-*, he, fa, ur, ckb, ks, lrc and mzn cultures
        /// reject).</summary>
        internal static bool TryParseTypedInt(string text, out int value)
        {
            string typed = (text ?? "").Trim();
            return int.TryParse(typed, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.CurrentCulture, out value)
                || int.TryParse(typed, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        /// <param name="cardLive">The row's card's <see cref="SettingField.CardEnabledWhen"/>, when it has one: a
        /// row greyed inside a card that is itself greyed is already dimmed by the card's body.</param>
        private FrameworkElement BuildRow(SettingField f, string cur, Func<bool> cardLive = null)
        {
            FrameworkElement row = f.Kind == SettingKind.Header ? BuildHeaderRow(f, cur) : BuildEditorRow(f, cur);
            _rows[f.Id] = row;

            // EnabledWhen greys the WHOLE row, label included. Disabling only the editor leaves a
            // full-contrast label beside a dead control, which reads as a rendering fault rather than as
            // "not applicable right now". What it deliberately does NOT touch is the reader: a disabled
            // field is still collected, because a field the user never saw writing "" over a stored setting
            // would destroy data they had no way to know was at risk.
            if (!string.IsNullOrEmpty(f.EnabledWhen))
            {
                SettingField dependent = f;
                FrameworkElement target = row;
                _enableUpdaters.Add(delegate
                {
                    bool live = IsEnabledNow(dependent);
                    target.IsEnabled = live;
                    // ...and it has to LOOK greyed, which IsEnabled alone did not in the dark theme (host 1.4.0).
                    // Dimmed ONCE: inside a card greyed as a whole the body already carries the dim, and a second
                    // one here would multiply to near-invisible.
                    DimGreyed(target, !live && (cardLive == null || cardLive()));
                });
            }

            // VisibleWhen (host 1.8.0, BACKLOG N-coordinator-02) HIDES the row where EnabledWhen greys it, and is read the
            // same way: the same parser (IsSatisfied) and the same updater list, so it settles at the end of the build, after
            // every edit and after a live Info refresh, and may name a later field or a display-only one. It sets the row's
            // Visibility and nothing else, so the reader registered above stays and a hidden field is collected and saved
            // exactly as a shown one is. Collapsed rather than Hidden, so the card closes up over the row. Refused: leaving
            // the row out of the tree while unmet, which drops its reader, and with it the value Save is handed.
            if (!string.IsNullOrEmpty(f.VisibleWhen))
            {
                string visibleWhen = f.VisibleWhen;
                FrameworkElement shown = row;
                _enableUpdaters.Add(delegate
                {
                    shown.Visibility = IsSatisfied(visibleWhen) ? Visibility.Visible : Visibility.Collapsed;
                });
            }
            return row;
        }

        /// <summary>
        /// Dim an element this pane has greyed out, by the theme's <see cref="WpfTheme.DisabledOpacityKey"/>, or
        /// undim it (host 1.4.0, lane feature/settings-primitives).
        ///
        /// Opacity on the ONE element that was disabled, rather than a disabled look per control kind, because a
        /// row mixes kinds: a label TextBlock that the dark theme gave a fixed foreground, an editor whose
        /// template may or may not grey itself, and an Info value carrying its own ✓/✗ colour that no style
        /// trigger could override. Opacity reaches all of them by the same amount. A DynamicResource reference
        /// rather than a number, so the theme decides the amount, and so a pane built before it is put in a
        /// window (every build: the window adds the tree afterwards) picks the value up when it arrives. With no
        /// theme above it the reference resolves to nothing and the row stays at full opacity, which is what a
        /// headless build without a window always showed.
        /// </summary>
        internal static void DimGreyed(FrameworkElement target, bool greyed)
        {
            if (target == null) return;
            if (greyed) target.SetResourceReference(UIElement.OpacityProperty, WpfTheme.DisabledOpacityKey);
            else target.ClearValue(UIElement.OpacityProperty);
        }

        /// <summary>
        /// Header: display-only, and the one field kind that does NOT get the fixed-width label column. The
        /// Label IS the heading, so rendering it as a label beside an empty editor would indent it under the
        /// fields it exists to introduce. No reader is registered, exactly as for Info, so a module never
        /// has to defend against its own heading text arriving back as input on Save.
        /// </summary>
        private static FrameworkElement BuildHeaderRow(SettingField f, string cur)
        {
            var block = new StackPanel { Margin = new Thickness(0, 8, 0, 2) };
            block.Children.Add(new TextBlock
            {
                Text = f.Label ?? f.Id,
                FontWeight = FontWeights.Bold,
                TextWrapping = TextWrapping.Wrap,
            });
            // The value is optional. When Load supplies one it becomes the paragraph under the heading,
            // which is what lets a card carry a sentence of explanation and not just a bold line.
            if (!string.IsNullOrEmpty(cur))
                block.Children.Add(new TextBlock
                {
                    Text = cur,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0),
                });
            return block;
        }

        private FrameworkElement BuildEditorRow(SettingField f, string cur)
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 0, 3), LastChildFill = true };
            string labelText = f.Label ?? f.Id;
            // A gap on the label's right (N-cli-model-effort-10): the column is a fixed width and the label wraps
            // inside it, so a label long enough to fill it ran its last letters into the editor beside it ("Claude
            // sign-in token (optional)", AI Brain's fullscreen stand-down). The gap is outside the 165, so a label
            // wraps exactly where it did before.
            var label = new TextBlock { Text = labelText, Width = LabelWidth, Margin = new Thickness(0, 0, LabelGap, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            DockPanel.SetDock(label, Dock.Left);
            row.Children.Add(label);

            switch (f.Kind)
            {
                case SettingKind.Bool:
                {
                    var cb = new CheckBox { VerticalAlignment = VerticalAlignment.Center, IsChecked = ParseBool(cur) };
                    LabelForAutomation(cb, label, labelText);
                    _readers[f.Id] = () => (cb.IsChecked == true) ? "true" : "false";
                    cb.Checked += delegate { FieldChanged(f); };
                    cb.Unchecked += delegate { FieldChanged(f); };
                    row.Children.Add(cb);
                    break;
                }
                case SettingKind.Enum:
                {
                    var combo = new ComboBox();
                    if (f.Options != null) foreach (string o in f.Options) combo.Items.Add(o);
                    combo.SelectedItem = cur;
                    LabelForAutomation(combo, label, labelText);
                    // The closed box clips an option longer than the row ("Unload after each remark (fre"), so its
                    // tooltip is the chosen option in full, kept current as the choice changes (N-cli-model-effort-10).
                    // No tooltip while nothing is chosen: there is nothing clipped to show.
                    Action showChoice = delegate
                    {
                        string chosen = combo.SelectedItem as string;
                        combo.ToolTip = string.IsNullOrEmpty(chosen) ? null : chosen;
                    };
                    showChoice();
                    _readers[f.Id] = () => combo.SelectedItem as string ?? "";
                    combo.SelectionChanged += delegate { showChoice(); FieldChanged(f); };
                    row.Children.Add(combo);
                    break;
                }
                case SettingKind.Radio:
                {
                    // Stores exactly what Enum stores: the chosen option string, or "" when nothing is
                    // selected because the loaded value is not one of the Options. That equivalence is the
                    // entire point of the kind (a field moves between Enum and Radio with no settings
                    // migration), so this reader mirrors the ComboBox one above rather than being written
                    // for whatever is convenient here.
                    //
                    // No GroupName is set, on purpose. WPF's named groups live in a static registry scoped
                    // by VISUAL ROOT, and Build() hands back an unrooted tree, so two panes carrying the
                    // same field id in one process (the self-test does exactly that, and so does closing
                    // and reopening Settings) would share a group and silently unselect each other's
                    // buttons. Unnamed, a RadioButton groups by its logical parent instead, and this
                    // StackPanel belongs to this field alone.
                    var choices = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                    var buttons = new List<RadioButton>();
                    if (f.Options != null)
                        foreach (string o in f.Options)
                        {
                            // IsChecked in the initializer, before the handler is wired, so restoring the
                            // stored value is not reported as an edit.
                            // A TextBlock, not the bare string. RadioButton.Content given a
                            // string renders it as a single unwrapped line, so an option any
                            // longer than the card is simply cut off -- "Approve prompts for
                            // me (one..." with the rest gone. Nothing clips or ellipsises it,
                            // so the text is not merely hard to read, it is absent.
                            var rb = new RadioButton
                            {
                                Content = new TextBlock { Text = o, TextWrapping = TextWrapping.Wrap },
                                Tag = o,
                                Margin = new Thickness(0, 2, 0, 2),
                                IsChecked = string.Equals(o, cur, StringComparison.Ordinal),
                            };
                            // Each option is named by its own text, and labelled by the row's label, which says what
                            // the options choose between. The name is set rather than left to the content: with a
                            // LabeledBy and no name of its own, every option would be named after the row's label.
                            LabelForAutomation(rb, label, o);
                            buttons.Add(rb);
                            choices.Children.Add(rb);
                        }
                    _readers[f.Id] = delegate
                    {
                        foreach (RadioButton rb in buttons)
                            if (rb.IsChecked == true) return (rb.Tag as string) ?? "";
                        return "";
                    };
                    // Checked only. Moving to another option raises Unchecked on the old button as well, so
                    // handling both would report one change twice, and a ReloadOnChange field would rebuild
                    // the pane from the half-finished state where nothing is selected.
                    foreach (RadioButton rb in buttons) rb.Checked += delegate { FieldChanged(f); };
                    row.Children.Add(choices);
                    break;
                }
                case SettingKind.Info:
                {
                    // Display-only: no editor and NO reader registered, so Collect() never sends it to Save
                    // (a module must not have to defend against its own status text coming back as input).
                    var info = new TextBlock
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        TextWrapping = TextWrapping.Wrap,
                    };
                    // Labelled before its text is set: SetInfoText names the row "<label>: <value>" from it.
                    System.Windows.Automation.AutomationProperties.SetLabeledBy(info, label);
                    SetInfoText(info, cur);
                    _infoBlocks.Add(new KeyValuePair<string, TextBlock>(f.Id, info));
                    row.Children.Add(info);
                    break;
                }
                case SettingKind.Secret:
                {
                    // Same stretch-to-row-height issue as the text editor below; no Secret field currently
                    // has a label long enough to wrap, so this is pinned before one does rather than after.
                    var pw = new PasswordBox { VerticalAlignment = VerticalAlignment.Center };
                    // Whether a value is saved is what LOAD said (_stored), not `cur`: after a rebuild that put a
                    // typed secret back, `cur` is that typed text, and the hint would claim a save that never was.
                    string said;
                    bool alreadySet = _stored.TryGetValue(f.Id, out said) && !string.IsNullOrEmpty(said);
                    if (alreadySet) pw.ToolTip = SavedSecretHint;
                    LabelForAutomation(pw, label, labelText, alreadySet ? SavedSecretHint : null);
                    // A secret TYPED on the view this build replaces, and put back by the rebuild (a ReloadOnChange
                    // cascade's overlay, or the ReloadPaneAfter merge where the action did not write the field),
                    // goes back in the box, masked (host 1.5.0, N-cli-token-04). It was typed on this screen, so
                    // showing it masked again reveals nothing new. The box stayed empty instead, and Collect skips a
                    // blank secret as "keep the stored one", so the value was gone from the screen and from what
                    // Apply would save, with nothing said. Only a carried EDIT comes back, never a value from
                    // storage: Load answers a hint for a secret, and a field showing Load's own answer is not
                    // refilled. An action that wrote the secret itself made the fresh Load differ from the one
                    // before it, so the merge kept the module's answer and the box stays empty under its hint.
                    string typed = CarriedEditOf(f.Id);
                    if (typed != null) pw.Password = typed;
                    _secretIds.Add(f.Id);
                    _readers[f.Id] = () => pw.Password ?? "";
                    pw.PasswordChanged += delegate { FieldChanged(f); };
                    row.Children.Add(pw);
                    break;
                }
                case SettingKind.FilePath:
                case SettingKind.FolderPath:
                {
                    // host 1.4.0. The default case below is what an OLDER host draws for these, which is why a
                    // module using them degrades to a text box of the full path rather than breaking.
                    row.Children.Add(BuildPathEditor(f, cur, label));
                    break;
                }
                default: // Int + Text both edit as text.
                {
                    // For an Int, Min/Max are now HONOURED here rather than left to the module.
                    // They had no reader anywhere until 2026-09-17: an author set bounds, the host
                    // rendered a plain TextBox, and the value went through untouched -- so the two
                    // properties were an ABI member that did nothing, and the only module using them
                    // (AgentFlow) was safe purely because it clamps again in its own Save.
                    //
                    // Clamped on READ, not on keystroke: rejecting characters as they are typed makes
                    // it impossible to replace "300" with "45" (you would have to pass through "30",
                    // "3", ""), and this pane has no per-field error channel to explain a refusal.
                    // A module that wants to reject rather than clamp still can -- Save returning
                    // false is unchanged -- and one that declares no bounds is untouched, because
                    // Min == Max == 0 means "unset" for a flags-free int.
                    // Center, not the DockPanel's default Stretch. The label beside it is a fixed 165px
                    // and wraps, so a long one makes the row two lines tall and LastChildFill grows the
                    // editor to match -- a one-line value like "512" sitting in a double-height box, out
                    // of line with every single-line field above it. The checkbox and status rows already
                    // pin Center for the same reason.
                    var tb = new TextBox { Text = cur, VerticalAlignment = VerticalAlignment.Center };
                    LabelForAutomation(tb, label, labelText);
                    SettingField bounded = f;
                    _readers[f.Id] = () => ClampIfBounded(bounded, tb.Text ?? "");
                    tb.TextChanged += delegate { FieldChanged(f); };
                    row.Children.Add(tb);
                    break;
                }
            }
            return row;
        }

        /// <summary>The parts of one rendered path field, for the self-test's handle on what it shows.</summary>
        internal sealed class PathEditor
        {
            /// <summary>The input-looking box; its tooltip is the whole path.</summary>
            public Border Box;
            /// <summary>The file or folder name inside the box, or the EmptyHint while blank.</summary>
            public TextBlock Name;
            public TextBlock Folder;
            public Button Browse;
            public Button Clear;
        }

        private readonly Dictionary<string, PathEditor> _pathEditors = new Dictionary<string, PathEditor>(StringComparer.Ordinal);

        /// <summary>A path field's parts by id, for the self-test; null when the field is not a path kind.</summary>
        internal PathEditor PathEditorFor(string fieldId)
        {
            PathEditor editor;
            return fieldId != null && _pathEditors.TryGetValue(fieldId, out editor) ? editor : null;
        }

        /// <summary>
        /// The dialog behind a path field's Browse button: handed the field and the path it holds, it answers the
        /// chosen path, or null when the user cancelled. The host's own dialog by default (<see cref="PickPath"/>);
        /// a seam so --wpf-options-selftest can answer it, since a headless run cannot show one.
        /// </summary>
        internal static Func<SettingField, string, Window, string> PathPicker = PickPath;

        /// <summary>
        /// <see cref="SettingKind.FilePath"/> and <see cref="SettingKind.FolderPath"/> (host 1.4.0, lane
        /// feature/settings-primitives): the NAME in a read-only box, the folder it sits in muted and trimmed under
        /// it, the whole path as the tooltip, a Browse button and a clear button. The stored value is the full path
        /// and never the name: the reader returns the value this editor holds, not what the box displays.
        ///
        /// Not typed into, because the box shows a name and typing into it could only edit the name. A typed full
        /// path is what the Text kind is for, and a module moves a field between the two with no migration. A
        /// Border holding a trimming TextBlock rather than a read-only TextBox, because a TextBox cuts a long name
        /// off mid-letter where this ends it in an ellipsis, as the mockup drew it; the theme supplies the box's
        /// colours (<see cref="WpfTheme.FieldBackgroundKey"/>). The clear button is not in the approved mockup and is
        /// here because without it a path, once browsed to, could never be set back to blank, which for a storage
        /// folder means "the default".
        /// </summary>
        private FrameworkElement BuildPathEditor(SettingField f, string cur, TextBlock label)
        {
            bool folder = f.Kind == SettingKind.FolderPath;
            string value = cur ?? "";
            var nameText = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 1, 3, 1) };
            var box = new Border { BorderThickness = new Thickness(1), MinHeight = 22, SnapsToDevicePixels = true, Child = nameText };
            box.SetResourceReference(Border.BackgroundProperty, WpfTheme.FieldBackgroundKey);
            box.SetResourceReference(Border.BorderBrushProperty, WpfTheme.FieldBorderKey);
            var parts = new PathEditor
            {
                Box = box,
                Name = nameText,
                Folder = new TextBlock { FontSize = 11, Foreground = MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                Browse = new Button { Content = "…", Width = 24, Margin = new Thickness(2, 0, 0, 0), ToolTip = folder ? "Choose a folder" : "Choose a file" },
                Clear = new Button { Content = "✕", Width = 24, Margin = new Thickness(2, 0, 0, 0), ToolTip = "Clear" },
            };
            _pathEditors[f.Id] = parts;
            // The buttons are drawn as "…" and "✕", which is all UI Automation read from them: each is named for what it
            // does to this field, the Browse button with its dialog's own title (N-settings-accessibility-01).
            string fieldName = PathFieldName(f);
            LabelForAutomation(parts.Browse, label, PathDialogTitle(f), parts.Browse.ToolTip as string);
            LabelForAutomation(parts.Clear, label, fieldName.Length > 0 ? "Clear " + fieldName : "Clear");
            var line = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(parts.Browse, Dock.Right);
            DockPanel.SetDock(parts.Clear, Dock.Right);
            line.Children.Add(parts.Browse);
            line.Children.Add(parts.Clear);
            line.Children.Add(parts.Box);
            var editor = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            editor.Children.Add(line);
            editor.Children.Add(parts.Folder);

            // The name in the box is read as text; the row's label says which field it is, and its help text is the
            // whole path (or the EmptyHint), what the box's tooltip shows.
            System.Windows.Automation.AutomationProperties.SetLabeledBy(parts.Name, label);
            Action show = delegate
            {
                System.Windows.Automation.AutomationProperties.SetHelpText(parts.Name, value.Length > 0 ? value : (f.EmptyHint ?? ""));
                if (value.Length == 0)
                {
                    parts.Name.Text = f.EmptyHint ?? "";
                    parts.Name.Foreground = MutedBrush;
                    parts.Box.ToolTip = string.IsNullOrEmpty(f.EmptyHint) ? null : f.EmptyHint;
                    parts.Folder.Text = "";
                    parts.Folder.Visibility = Visibility.Collapsed;
                    parts.Clear.Visibility = Visibility.Collapsed;
                    return;
                }
                string name, dir;
                SplitPath(value, out name, out dir);
                parts.Name.Text = name;
                parts.Name.ClearValue(TextBlock.ForegroundProperty);
                parts.Box.ToolTip = value;
                parts.Folder.Text = dir;
                parts.Folder.ToolTip = value;
                parts.Folder.Visibility = dir.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                parts.Clear.Visibility = Visibility.Visible;
            };
            show();
            _readers[f.Id] = () => value;

            // An unsaved edit, exactly like a keystroke in a text box: FieldChanged marks the pane dirty, refreshes
            // what depends on it, and honours ReloadOnChange. A greyed row's buttons refuse, as a greyed card's do.
            parts.Browse.Click += delegate
            {
                if (!parts.Browse.IsEnabled) return;
                string picked = null;
                try { picked = PathPicker(f, value, Window.GetWindow(parts.Browse)); } catch { picked = null; }
                if (string.IsNullOrEmpty(picked) || string.Equals(picked, value, StringComparison.Ordinal)) return;   // cancelled, or no change
                value = picked;
                show();
                FieldChanged(f);
            };
            parts.Clear.Click += delegate
            {
                if (!parts.Clear.IsEnabled || value.Length == 0) return;
                value = "";
                show();
                FieldChanged(f);
            };
            return editor;
        }

        /// <summary>
        /// A path's last segment and the folder it sits in: "whisper-cli.exe" in "C:\Users\owner\whisper-cli". A
        /// folder path with a trailing separator names that folder; a root ("C:\", "\\server\share") names itself
        /// with no folder under it; a bare name has no folder. Total: anything the path APIs refuse is shown whole.
        /// </summary>
        internal static void SplitPath(string path, out string name, out string folder)
        {
            name = path ?? "";
            folder = "";
            if (name.Length == 0) return;
            try
            {
                string trimmed = name.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
                if (trimmed.Length == 0) return;
                // A root has no leaf: GetFileName answers "" for "C:" and for "\\server\share" alike, because it
                // never reads past the path's root. That is the whole root rule. An explicit comparison against
                // GetPathRoot stood here first and mutation testing showed it could not change an outcome.
                string leaf = System.IO.Path.GetFileName(trimmed);
                if (string.IsNullOrEmpty(leaf)) return;
                name = leaf;
                folder = System.IO.Path.GetDirectoryName(trimmed) ?? "";
            }
            catch (Exception)
            {
                name = path;
                folder = "";
            }
        }

        /// <summary>A FilePath field's Open-dialog filter from <see cref="SettingField.FileExtensions"/>, in the
        /// shape IHost.PickFilesToOpen builds (CompanionHost): the extensions first, then "All files".</summary>
        internal static string PathDialogFilter(string[] extensions)
        {
            var patterns = new List<string>();
            if (extensions != null)
                foreach (string ext in extensions)
                {
                    string bare = (ext ?? "").Trim().TrimStart('.', '*');
                    if (bare.Length > 0) patterns.Add("*." + bare);
                }
            return patterns.Count > 0
                ? "Files (" + string.Join(";", patterns.ToArray()) + ")|" + string.Join(";", patterns.ToArray()) + "|All files (*.*)|*.*"
                : "All files (*.*)|*.*";
        }

        /// <summary>
        /// A path field's name for its dialog and its buttons: the label cut at its first " (" and trimmed. A label is
        /// written to sit beside a box, and its parenthetical ("whisper-cli path (filled in for you if one is found)")
        /// reads oddly anywhere else.
        /// </summary>
        internal static string PathFieldName(SettingField f)
        {
            string label = f != null ? (f.Label ?? "") : "";
            int cut = label.IndexOf(" (", StringComparison.Ordinal);
            if (cut >= 0) label = label.Substring(0, cut);
            return label.Trim();
        }

        /// <summary>
        /// The title of a path field's Browse dialog: "Choose " and the field's name (N-layout-remembrance-01), where it
        /// was the whole label, so Remembrance's whisper-cli Browse opened a dialog titled "whisper-cli path (filled in
        /// for you if one is found)". A field with no name left is "Choose a folder" or "Choose a file", as before.
        /// </summary>
        internal static string PathDialogTitle(SettingField f)
        {
            string name = PathFieldName(f);
            if (name.Length > 0) return "Choose " + name;
            return f != null && f.Kind == SettingKind.FolderPath ? "Choose a folder" : "Choose a file";
        }

        /// <summary>
        /// The dialog behind a path field's Browse, configured and not shown: an Open-folder dialog for a FolderPath, an
        /// Open-file one for a FilePath, titled <see cref="PathDialogTitle"/> and opened where the current value points
        /// when it still exists. Split from <see cref="PickPath"/>, which shows it, so the self-test can read the title the
        /// real dialog carries without one ever opening.
        /// </summary>
        internal static Microsoft.Win32.CommonItemDialog PathDialogFor(SettingField f, string current)
        {
            string title = PathDialogTitle(f);
            if (f.Kind == SettingKind.FolderPath)
            {
                var pickFolder = new Microsoft.Win32.OpenFolderDialog { Title = title, Multiselect = false };
                if (!string.IsNullOrEmpty(current) && System.IO.Directory.Exists(current)) pickFolder.InitialDirectory = current;
                return pickFolder;
            }
            var pickFile = new Microsoft.Win32.OpenFileDialog
            {
                Title = title,
                Filter = PathDialogFilter(f.FileExtensions),
                CheckFileExists = true,
                Multiselect = false,
            };
            string dir = null;
            try { dir = string.IsNullOrEmpty(current) ? null : System.IO.Path.GetDirectoryName(current); } catch (Exception) { dir = null; }
            if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir))
            {
                pickFile.InitialDirectory = dir;
                pickFile.FileName = System.IO.Path.GetFileName(current);
            }
            return pickFile;
        }

        /// <summary>The host's own dialog for a path field (<see cref="PathDialogFor"/>), shown. Never throws: a dialog
        /// that fails to open answers as a cancel.</summary>
        private static string PickPath(SettingField f, string current, Window owner)
        {
            try
            {
                Microsoft.Win32.CommonItemDialog dialog = PathDialogFor(f, current);
                bool? chose = owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
                if (chose != true) return null;
                var pickFolder = dialog as Microsoft.Win32.OpenFolderDialog;
                if (pickFolder != null) return pickFolder.FolderName;
                var pickFile = dialog as Microsoft.Win32.OpenFileDialog;
                return pickFile != null ? pickFile.FileName : null;
            }
            catch (Exception) { return null; }
        }

        /// <summary>Collect the edited values and hand them to the pane's Save. A Secret is included only when
        /// the user typed something (blank keeps the stored value). Returns true if there's nothing to save.</summary>
        public bool Save()
        {
            if (_pane == null || _pane.Save == null) return true;
            // Staged checkbox edits go first: the module records the ids here and commits the whole batch
            // inside its own Save, so a hundred ticks cost one write instead of a hundred.
            _pendingChecks.Flush();
            Dictionary<string, string> written = Collect();
            bool saved = _pane.Save(written);
            if (saved) RebaseOnSaved(written);
            return saved;
        }

        /// <summary>
        /// After a successful Save, what was just written becomes this view's baseline (N-audit-1106-033). A pane
        /// with no Info or Header field is not rebuilt after Apply (RefreshAfterApply), so its view kept measuring edits
        /// against the PRE-Apply Load: a field changed, applied, and changed back read as "nothing to apply", Apply
        /// stayed grey, and the original value could never be saved again. Re-based: <see cref="_stored"/> for the keys
        /// Load answered (a key it did not answer stays out, as at build), <see cref="_shownAtBuild"/> for every key,
        /// and each deferred list box's "was checked". A secret is left out of both: its box is write-only and an edit
        /// of it is measured by whether the box holds text, never against a baseline. A rebuilt pane gets a fresh view
        /// from Load anyway, so re-basing the old one costs nothing there.
        /// </summary>
        private void RebaseOnSaved(Dictionary<string, string> written)
        {
            // "rebased", not "stored": the build's own `_stored = stored;` line is a mutation target and must stay unique.
            var rebased = new Dictionary<string, string>(StringComparer.Ordinal);
            if (_stored != null)
                foreach (KeyValuePair<string, string> kv in _stored) rebased[kv.Key] = kv.Value;
            var shown = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in written)
            {
                if (_secretIds.Contains(kv.Key)) continue;
                shown[kv.Key] = kv.Value;
                if (rebased.ContainsKey(kv.Key)) rebased[kv.Key] = kv.Value;
            }
            _stored = rebased;
            _shownAtBuild = shown;
            foreach (Action rebase in _rebaseDeferredBoxes) rebase();
        }

        /// <summary>The values that would be sent to Save (also the self-test hook).</summary>
        internal Dictionary<string, string> Collect()
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, Func<string>> reader in _readers)
            {
                string v;
                try { v = reader.Value() ?? ""; } catch { v = ""; }
                if (_secretIds.Contains(reader.Key) && string.IsNullOrEmpty(v)) continue; // blank secret => keep stored
                values[reader.Key] = v;
            }
            return values;
        }

        private static bool ParseBool(string s) { bool b; return bool.TryParse(s, out b) && b; }
    }
}
