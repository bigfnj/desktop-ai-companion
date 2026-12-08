using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.Wpf
{
    /// <summary>
    /// Host-built Modules manager for the WPF settings window (S6): a row per installed module (name/version
    /// from its live <see cref="ModuleInfo"/> when loaded, or "pending restart" when just installed) with an
    /// Uninstall action, plus a "Check for modules online" footer that fetches the same HTTPS-trusted,
    /// SHA-256-verified catalog Pets/Fortunes already use (<see cref="RemoteCatalogClient"/>), diffs it
    /// against what's on disk, and offers the rest as install cards. Exists even with zero modules installed
    /// — it is how a lean host ever gets any. Installing or removing a module restarts the app (modules only
    /// load at startup today); the restart plumbing (<see cref="Program.RequestRestart"/>) reopens Settings
    /// back on this pane afterward.
    ///
    /// A fetched catalog also drives UPDATES: an installed row whose live version is older than the catalog's
    /// grows an "Update to vX.Y.Z" button. Without it a module bugfix could never reach anyone who already had
    /// the module — the install list is diffed by id, so an installed module simply disappears from it, and the
    /// only route left was Uninstall (which deletes the module's settings) followed by a fresh install.
    ///
    /// No row offers a build whose MinHostVersion this host cannot satisfy (it says what the build needs
    /// instead), and a row whose update is already staged says so rather than offering it again. With two or
    /// more offers left, one "Update all (N)" button beside "Check for modules online" takes every one of them
    /// through the row's own path (consent, verified download, staging, the pending-update marker) and asks to
    /// restart ONCE at the end (asked for by the owner 2026-10-02; the rows' buttons stay).
    /// </summary>
    internal sealed class ModulesPaneControl : ContentControl, IBusyPane
    {
        /// <summary>The flags the app enforces: on its own verbs (Audio, Network, Voice, Companions) or by a grant the user
        /// gives (ClaudeCodeSignIn, host 1.8.0). Every other flag only states what a module does.</summary>
        internal const ModulePermissions EnforcedPermissions = ModulePermissions.Audio | ModulePermissions.Network |
            ModulePermissions.Voice | ModulePermissions.Companions | ModulePermissions.ClaudeCodeSignIn;

        /// <summary>The declarative flags, named for the available-row tooltip. Derived from the enum, so a flag added
        /// later is never left out: the hand-written list had already missed Microphone, SystemAudio, InputSynthesis and
        /// InputMonitoring (2026-10-29, lane abi180's finding).</summary>
        internal static string DeclarativePermissionNames()
        {
            var names = new List<string>();
            foreach (ModulePermissions flag in Enum.GetValues(typeof(ModulePermissions)))
            {
                long bits = Convert.ToInt64(flag);
                if (bits == 0 || (bits & (bits - 1)) != 0 || (EnforcedPermissions & flag) != 0) continue;
                names.Add(flag.ToString());
            }
            return string.Join(", ", names);
        }

        /// <summary>The tooltip's sentence about the enforced half. Written by hand, because each enforced flag gets its own
        /// wording (ClaudeCodeSignIn holds only while the user allows it), and held to <see cref="EnforcedPermissions"/> in
        /// BOTH directions by --module-host-selftest (N-bd-w9-docs-1-01): every enforced flag is named here, and no flag
        /// outside the set is. Until then a flag added to the set left the declarative list and was named nowhere, while
        /// the declarative-list check still passed, because it compares that list with the enum and never read this text.
        /// Generating the sentence from the set was the alternative, and was refused: a new enforced flag would have been
        /// described as enforced "on its own verbs" whatever it actually is, where the check makes someone write its words.
        /// </summary>
        internal const string EnforcedPermissionsSentence =
            "The app enforces Audio, Network, Voice and Companions on its own verbs, and ClaudeCodeSignIn on the shared " +
            "Claude Code sign-in only while you allow it (Allow sign-in, on its row once installed)";

        /// <summary>The available row's permissions tooltip: the enforced sentence, then the declarative flags. Built here
        /// rather than at the row so the self-test reads the text the row shows.</summary>
        internal static string AvailablePermissionsToolTip()
        {
            return "What the module declares it does. " + EnforcedPermissionsSentence + "; the other flags (" +
                DeclarativePermissionNames() + ") are statements the module makes, not restrictions the app applies.";
        }

        /// <summary>Installs and updates in flight. Read by the shell through <see cref="IBusyPane"/>, so a
        /// redirect by title is refused while one runs instead of cancelling it with the pane (RA-328). An
        /// Update all run counts from the press to its last prompt.</summary>
        private int _downloadsInFlight;
        public bool IsBusy { get { return _downloadsInFlight > 0 || _updatingAll; } }

        /// <summary>True from an Update all press until its run has finished. Every row's Update, Reinstall
        /// and Uninstall, every Install and the Check button render disabled meanwhile: an uninstall of a
        /// module mid-update, a second press, an install asking for its own restart halfway through the run,
        /// or a Check cancelling the run's download through the shared token would each break the one run.</summary>
        private bool _updatingAll;

        /// <summary>A Check press in flight. Update all will not start under one: the check re-renders every
        /// row when it lands, and a run must not have its rows rebuilt and re-enabled beneath it.</summary>
        private bool _checkInFlight;

        /// <summary>
        /// THE FOLDERS AN INSTALL, UPDATE OR REINSTALL OF THIS PANE OWNS until it has published or given up (N-audit-1201-F-C04,
        /// the review's fourth point). A row drawn meanwhile holds that folder's Update, Reinstall or Install, with no handler,
        /// and a press on a button drawn before it is refused: the rows are drawn again by an Uninstall, a sign-in change or a
        /// check while a download runs, and that redraw offered an enabled second Update of a folder still downloading. When
        /// an attempt ends after such a redraw, the rows are drawn once more so its buttons come back.
        /// </summary>
        private readonly HashSet<string> _publishing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>How many times the rows (installed or available) have been drawn: an attempt that sees it change while it
        /// ran draws them again at its end, so the buttons held for it come back (N-audit-1201-F-C04).</summary>
        private int _draws;

        /// <summary>The held button's tooltip while its folder downloads (N-audit-1201-F-C04).</summary>
        internal const string DownloadingNote = "This module is downloading; wait for it to finish.";

        /// <summary>The pane's reach beyond its window; <see cref="ModulesPaneSeams.Live"/> unless a self-test
        /// built this pane over fakes.</summary>
        private readonly ModulesPaneSeams _seams;

        private readonly StackPanel _installedList = new StackPanel { Margin = new Thickness(4) };
        private readonly TextBlock _availableHeader = new TextBlock
        {
            Text = "Available to install",
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(6, 10, 0, 2),
            Visibility = Visibility.Collapsed,
        };
        private readonly StackPanel _availableList = new StackPanel { Margin = new Thickness(4), Visibility = Visibility.Collapsed };
        private readonly Button _checkButton = new Button
        {
            Content = "Check for modules online",
            Padding = new Thickness(10, 3, 10, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(6, 0, 0, 4),
        };
        // "Update all (N)", shown by Reload only while two or more rows offer an update it would take. It sits
        // in the footer beside the Check button, the pane-wide actions' row (the Companions pane's footer is the
        // precedent), rather than on any one module's row; the status line under both says what each did.
        private readonly Button _updateAllButton = new Button
        {
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(8, 0, 0, 4),
            Visibility = Visibility.Collapsed,
        };
        private readonly TextBlock _status = new TextBlock { Margin = new Thickness(6, 4, 0, 6), Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };

        // THE PROBLEM PANEL (the owner's pick, mockup M2, 2026-10-06; feature/catalog-insight). Above the module list
        // and present only while something about the catalog is wrong: red when nothing could be read, amber when
        // entries were skipped and the rest works. It names the case, the entry and the rule, when, and whose fault
        // it is ("Published wrong, not your install"), with Try again and Copy details. Built by ShowProblem from a
        // CatalogProblem, whose words CatalogText owns, so --catalog-selftest tests them without a window.
        private readonly Border _problemPanel = new Border
        {
            BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(8, 6, 8, 4),
            Visibility = Visibility.Collapsed,
        };
        private CatalogProblem _shownProblem;

        // How the When row ends: the occasion of the fetch it describes. The on-open fetch is the default; the Check
        // button and Try again say which was pressed.
        private string _occasion = OpenedOccasion;
        private const string OpenedOccasion = "when this pane opened";

        // The most recent successful catalog fetch, so an install can re-diff locally without re-fetching.
        private RemoteCatalog _lastCatalog;
        private CancellationTokenSource _netCts;

        public ModulesPaneControl() : this(ModulesPaneSeams.Live()) { }

        /// <summary>The pane over <paramref name="seams"/>. Only --wpf-options-selftest passes anything but
        /// <see cref="ModulesPaneSeams.Live"/>; the shell builds the pane with the parameterless constructor.</summary>
        internal ModulesPaneControl(ModulesPaneSeams seams)
        {
            _seams = seams ?? ModulesPaneSeams.Live();
            var root = new DockPanel { LastChildFill = true };

            var header = new StackPanel { Margin = new Thickness(4) };
            header.Children.Add(new TextBlock { Text = "Modules", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) });
            header.Children.Add(new TextBlock
            {
                Text = "Optional features, installed on demand. New modules and updates for what you already " +
                       "have are listed when this pane opens; the button below checks again now. Installing, " +
                       "updating or removing one restarts the app.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.Gray,
            });
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var footer = new StackPanel { Margin = new Thickness(0, 0, 0, 2) };
            var footerButtons = new StackPanel { Orientation = Orientation.Horizontal };
            footerButtons.Children.Add(_checkButton);
            footerButtons.Children.Add(_updateAllButton);
            footer.Children.Add(footerButtons);
            footer.Children.Add(_status);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            var scrollContent = new StackPanel();
            scrollContent.Children.Add(_problemPanel);
            scrollContent.Children.Add(_installedList);
            scrollContent.Children.Add(_availableHeader);
            scrollContent.Children.Add(_availableList);
            root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = scrollContent });
            Content = root;

            _checkButton.Click += CheckButton_Click;
            _updateAllButton.Click += async delegate { await UpdateAllAsync(); };
            Unloaded += delegate { try { if (_netCts != null) { _netCts.Cancel(); _netCts.Dispose(); _netCts = null; } } catch { } };

            Reload();
            // DEFERRED TO Loaded, NOT CALLED FROM THE CONSTRUCTOR.
            //
            // RemoteCatalogClient.FetchSharedAsync returns the cached catalog from inside a lock with
            // no await executed, so on a WARM cache the task it hands back is already complete and
            // `await ... ConfigureAwait(true)` resumes SYNCHRONOUSLY on this very stack -- still
            // inside the constructor. The first line after the await guards on IsLoaded, which a
            // constructor guarantees is false, so the catalog was dropped and no update offer ever
            // rendered. Only the FIRST open in any 90-second window did a real round trip, whose
            // continuation was posted to the dispatcher and landed after Loaded: the method worked
            // exactly once and then went quiet, which is the hardest shape of bug to notice.
            //
            // Guarded, because Loaded fires again if the control is re-parented, and re-fetching on
            // every re-parent is what the shared 90-second cache exists to avoid.
            bool catalogRefreshRequested = false;
            Loaded += delegate
            {
                if (catalogRefreshRequested) return;
                catalogRefreshRequested = true;
                RefreshCatalogOnOpen();
            };
        }

        /// <summary>
        /// Fetch the catalog when the pane opens, so an available update is already showing.
        ///
        /// This control is rebuilt on every pane selection, so the constructor IS "on open" and _lastCatalog
        /// is always null here -- which is why, before this, no update could ever appear until the button was
        /// pressed. Fire-and-forget.
        ///
        /// A FAILURE IS SHOWN, in the problem panel above the list (feature/catalog-insight). This used to be
        /// failure-silent, on the reasoning that a pane which cannot reach the network should look as it did
        /// before. On 2026-10-06 that meant a pane showing nothing at all while every installed app refused the
        /// published catalog (BUG-014): no update, no install list, no word of why, and the owner's report was
        /// exactly that "the Modules interface shows nothing". The panel says which case it was, when, and whose
        /// fault, and goes again once a fetch succeeds.
        /// </summary>
        private async void RefreshCatalogOnOpen()
        {
            CancellationToken token = CancellationToken.None;
            try
            {
                if (_netCts == null) _netCts = new CancellationTokenSource();
                token = _netCts.Token;
                RemoteCatalog catalog = await RemoteCatalogClient.FetchSharedAsync(token).ConfigureAwait(true);
                if (token.IsCancellationRequested || !IsLoaded) return;
                _lastCatalog = catalog;
                // SAYS IT LANDED. Whether this fetch reached the pane was invisible from outside:
                // with every modules already current there is no "Update to v..." button either way, so
                // the pane looked identical when the result was being silently discarded -- which it
                // was, on every open but the first in each 90-second cache window, for as long as
                // this ran from the constructor. One line per open, in a category that is off by
                // default for most users, is a cheap price for a fetch that can be seen to happen.
                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.info,
                    "[module] modules pane: catalog in hand on open");
                ShowCatalog(catalog);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                // A Check press landing meanwhile owns the status line; only this fetch's own failure is said.
                if (!token.IsCancellationRequested && IsLoaded && !_checkInFlight) ShowFetchFailure(ex);
            }
        }

        /// <summary>
        /// Render the pane against a catalog in hand: the installed rows with their update offers (Update all
        /// among them) and the install list. What the on-open fetch does once it lands, and the one door
        /// --wpf-options-selftest hands its fake catalog through, so the test renders exactly what a fetch
        /// would.
        /// </summary>
        internal void ShowCatalog(RemoteCatalog catalog)
        {
            _lastCatalog = catalog;
            Reload();
            // The install list too, as the Companions pane renders new pets on open (RA-317). This
            // rendered only the update buttons, so a lean host's first visit read "No modules installed
            // yet." with nothing to install until the button was found and pressed, while the same
            // catalog was already in hand.
            RenderAvailable(DiffNew());
            // ...and the module entries the read REFUSED, in the problem panel, by name and rule and whose fault.
            // A refused entry is in none of the lists above, so without the panel its module simply is not there:
            // no install card, no update, nothing to say an entry was published wrong (BUG-014). A clean read
            // takes the panel away, which is how Try again clears it. Only module entries: a refused pack or
            // companion is not this pane's business.
            ShowProblem(catalog == null ? null : CatalogText.ProblemForRefusals(
                catalog.RefusedOf(CatalogRejection.Module), catalog.ReadAt, _occasion, InstalledVersion));
            // "Checked today at 14:02." in front of the counts, as the mockup has it, on open as well as on Check:
            // the line answers "did it even check?" without a panel.
            int updates = CountAvailableUpdates();
            _status.Text = "Checked today at " + (catalog != null ? catalog.ReadAt : DateTime.Now).ToString(
                               "t", System.Globalization.CultureInfo.CurrentCulture) + ". " +
                           Describe(DiffNew().Count, "available to install") +
                           (updates > 0 ? "  " + Describe(updates, "with an update") : "");
        }

        /// <summary>The running version for a refused catalog id, using the same folder-to-id binding as the install cards.</summary>
        private string InstalledVersion(string catalogId)
        {
            foreach (string folder in EnumerateInstalledIds())
            {
                ModuleInfo info = LoadedInfo(folder);
                if (info != null && string.Equals(CatalogIdOf(folder, info), catalogId, StringComparison.OrdinalIgnoreCase))
                    return info.Version;
            }
            return null;
        }

        /// <summary>The catalog's refused entry for module <paramref name="id"/>, or null.</summary>
        private CatalogRejection RefusedEntry(string id)
        {
            if (_lastCatalog == null || string.IsNullOrEmpty(id)) return null;
            foreach (CatalogRejection refused in _lastCatalog.RefusedOf(CatalogRejection.Module))
                if (string.Equals(refused.Id, id, StringComparison.OrdinalIgnoreCase)) return refused;
            return null;
        }

        /// <summary>
        /// Say that a fetch failed, in the problem panel and the log: the case it was, why, when and whose fault.
        /// A catalog that was reached and REFUSED is not "couldn't reach" (BUG-014). The on-open fetch, the Check
        /// button and Try again all come here, and --wpf-options-selftest hands its failures in through this door.
        /// </summary>
        internal void ShowFetchFailure(Exception failure)
        {
            DateTime now = DateTime.Now;
            ShowProblem(CatalogText.ProblemForFailure(failure, now, _occasion));
            _status.Text = "Checked today at " + now.ToString("t", System.Globalization.CultureInfo.CurrentCulture) +
                           ". See the panel above.";
        }

        /// <summary>
        /// Show <paramref name="problem"/> in the panel, or take the panel away for null. Logged as shown, in the
        /// words Copy details copies, so the log and a pasted report say the same thing.
        /// </summary>
        private void ShowProblem(CatalogProblem problem)
        {
            _shownProblem = problem;
            if (problem == null)
            {
                _problemPanel.Child = null;
                _problemPanel.Visibility = Visibility.Collapsed;
                return;
            }
            var body = new StackPanel();
            body.Children.Add(new TextBlock
            {
                Text = problem.Title,
                FontWeight = FontWeights.Bold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 5),
            });
            var rows = new Grid();
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            for (int i = 0; i < problem.Rows.Count; i++)
            {
                rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var label = new TextBlock { Text = problem.Rows[i].Key, Foreground = Brushes.Gray, Margin = new Thickness(0, 1, 10, 1) };
                var value = new TextBlock { Text = problem.Rows[i].Value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 1, 0, 1) };
                Grid.SetRow(label, i);
                Grid.SetRow(value, i);
                Grid.SetColumn(value, 1);
                rows.Children.Add(label);
                rows.Children.Add(value);
            }
            body.Children.Add(rows);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            // Try again is the Check button's own press, and held with it: never beside a check or an Update all.
            var retry = new Button
            {
                Content = "Try again",
                Padding = new Thickness(12, 2, 12, 2),
                Margin = new Thickness(0, 0, 6, 0),
                IsEnabled = !_updatingAll && !_checkInFlight,
            };
            retry.Click += delegate (object sender, RoutedEventArgs e)
            {
                if (_updatingAll || _checkInFlight) return;
                CheckButton_Click(sender, e);
            };
            var copy = new Button { Content = "Copy details", Padding = new Thickness(12, 2, 12, 2) };
            copy.Click += delegate { CopyDetails(); };
            buttons.Children.Add(retry);
            buttons.Children.Add(copy);
            body.Children.Add(buttons);
            // The coloured bar down the left edge, inside the grey frame: red, or amber while the rest works.
            _problemPanel.Child = new Border
            {
                BorderBrush = problem.Warning ? Brushes.Goldenrod : Brushes.Salmon,
                BorderThickness = new Thickness(4, 0, 0, 0),
                Padding = new Thickness(10, 8, 10, 8),
                Child = body,
            };
            _problemPanel.Visibility = Visibility.Visible;
            StartUp.AddDebugInfo(problem.Warning ? StartUp.DEBUG_TYPE.info : StartUp.DEBUG_TYPE.warning,
                "[module] modules pane: " + problem.ForLog());
        }

        /// <summary>Copy details: the panel's words, through the seam (the clipboard, shipped).</summary>
        private void CopyDetails()
        {
            if (_shownProblem == null) return;
            try
            {
                _seams.CopyText(_shownProblem.ForCopy());
                _status.Text = "Copied the details.";
            }
            catch (Exception ex) { _status.Text = "Couldn't copy the details: " + PaneText.Short(ex.Message); }
        }

        /// <summary>The panel as shown, for --wpf-options-selftest; null while it is hidden.</summary>
        internal Border ProblemPanel { get { return _problemPanel.Visibility == Visibility.Visible ? _problemPanel : null; } }

        /// <summary>The problem the panel shows, for --wpf-options-selftest; null while it is hidden.</summary>
        internal CatalogProblem ShownProblem { get { return _shownProblem; } }

        private const string CheckButtonText = "Check for modules online";

        /// <summary>The status line's text, for --wpf-options-selftest: the only channel the pane reports a
        /// press through.</summary>
        internal string StatusText { get { return _status.Text; } }

        /// <summary>Whether the pane is still up to be written to after an await. A pane built headless by
        /// --wpf-options-selftest is never Loaded, so its seams say to treat it as up; the shipped seams never
        /// do, which leaves this exactly IsLoaded.</summary>
        private bool IsUp { get { return IsLoaded || _seams.CountsAsLoaded; } }

        private void Reload()
        {
            _draws++;
            _installedList.Children.Clear();
            try
            {
                bool any = false;
                var notices = _seams.RemovalNotices?.Invoke();
                var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string id in EnumerateInstalledIds())
                {
                    string notice = null;
                    notices?.TryGetValue(id, out notice);
                    _installedList.Children.Add(BuildInstalledRow(id, notice));
                    shown.Add(id);
                    any = true;
                }
                // A failed data cleanup may be the last thing left of the module. Give that
                // refusal a line of its own when there is no installed row to carry it.
                if (notices != null)
                    foreach (var notice in notices)
                        if (!shown.Contains(notice.Key) && _seams.IsBeingRemoved(notice.Key))
                            _installedList.Children.Add(RemovalNotice(notice.Value));
                // An update this start could not apply may have left NO install folder, and so no row (N-audit-1201-F-V02):
                // the swap failed and putting the installed copy back failed too. Its notice gets a line of its own, as a
                // removal's does, since it is the one place that says where the module went and what the next start does.
                IReadOnlyDictionary<string, string> updateNotices = _seams.UpdateNotices != null ? _seams.UpdateNotices() : null;
                if (updateNotices != null)
                    foreach (var notice in updateNotices)
                        if (!shown.Contains(notice.Key) && !string.IsNullOrWhiteSpace(notice.Value))
                            _installedList.Children.Add(RemovalNotice(notice.Value));
                if (!any)
                    _installedList.Children.Add(new TextBlock
                    {
                        Text = "No modules installed yet.",
                        Foreground = Brushes.Gray,
                        Margin = new Thickness(6, 4, 0, 4),
                    });
            }
            catch (Exception ex) { _status.Text = "Couldn't list modules: " + ex.Message; }
            // HERE, with the rows: Reload runs after the on-open fetch, after Check and after an install, so
            // the button's count is worked out from the very offers the rows just rendered.
            RefreshUpdateAllButton();
        }

        // <baseDir>\modules for the shipped pane (ModulesPaneSeams.Live); a throwaway folder under a self-test.
        private string ModulesRoot() { return _seams.ModulesRoot; }

        private IEnumerable<string> EnumerateInstalledIds()
        {
            string modulesDir = ModulesRoot();
            if (!Directory.Exists(modulesDir)) yield break;
            foreach (string dir in Directory.GetDirectories(modulesDir))
            {
                string id = Path.GetFileName(dir);
                if (!string.IsNullOrEmpty(id)) yield return id;
            }
        }

        private ModuleInfo LoadedInfo(string id) { return _seams.LoadedInfo(id); }

        /// <summary>The shipped grant record's log line, by module id (HostCredentialStore.SetGrant): what changed, never a value.</summary>
        internal static void LogGrant(string moduleId, string line)
        {
            try { DiagnosticLog.Write(LogCategory.Modules, "info", moduleId, "[" + (moduleId ?? "module") + "] " + line); } catch { }
        }

        /// <summary>The shipped SignInGranted: the grants record's three answers (HostCredentialStore.IsGranted with its
        /// readable flag, as the store's gate reads it): true allowed, false not allowed, null the record is there and could
        /// not be read now, or is damaged. The two-answer IsGranted read that as false (the 2026-10-29 audit, A-host-06).</summary>
        internal static bool? SignInGrantAnswer(string directory, string id)
        {
            bool readable;
            bool granted = DesktopAICompanion.Plugins.HostCredentialStore.IsGranted(directory, id, out readable);
            if (!readable) return null;
            return granted;
        }

        internal const string SignInAllowCaption = "Allow sign-in";
        internal const string SignInRevokeCaption = "Revoke sign-in";

        /// <summary>What a sign-in row says for <paramref name="granted"/> (SignInGrantAnswer's three values), and the
        /// caption of the one button it offers: Allow sign-in, Revoke sign-in, or none (null) while the record cannot be
        /// read, since an Allow or a Revoke recorded then is refused and the record kept as it is.</summary>
        internal static string SignInRowText(bool? granted, out string button)
        {
            if (!granted.HasValue)
            {
                button = null;
                return "The record of which modules may use the shared Claude Code sign-in can't be read just now " +
                       "(another program may hold it, or it is damaged), so it can't be changed here." + SignInRecordWayOut();
            }
            button = granted == true ? SignInRevokeCaption : SignInAllowCaption;
            return granted == true ? "Allowed the shared Claude Code sign-in." : "Not allowed the shared Claude Code sign-in.";
        }

        /// <summary>
        /// The way out of a record that stays unreadable (BACKLOG N-audit-host-01), named on the row because nothing in the
        /// app could clear it: the store keeps such a record byte for byte and refuses every Allow, Revoke and uninstall
        /// forget (P3-15), and the start question asks nothing while it stands, so every module declaring the flag reads
        /// Unavailable until the file goes. The real path, so the user can find it; what deleting it forgets (every module's
        /// Allow and Don't ask again), and that the saved token is a different file. Refused for now: a "Reset the record"
        /// button, which would have to tell a record held for a moment from one damaged for good (docs/DESIGN-REGISTER.md,
        /// fix/final-host-1029).
        /// </summary>
        internal static string SignInRecordWayOut()
        {
            // Both files of the record since N-audit-1201-F-C07: the revocations an uninstall leaves while it forgets an answer
            // are read with the grants, and deleting the grants alone could leave a damaged revocations file standing. Deleting
            // both forgets every answer and every revocation together, which can give no module an Allow.
            string path, revocations;
            try
            {
                path = System.IO.Path.Combine(DesktopAICompanion.Plugins.HostCredentialStore.DefaultDirectory,
                    DesktopAICompanion.Plugins.HostCredentialStore.GrantsFileName);
                revocations = System.IO.Path.Combine(DesktopAICompanion.Plugins.HostCredentialStore.DefaultDirectory,
                    DesktopAICompanion.Plugins.HostCredentialStore.RevocationsFileName);
            }
            catch
            {
                path = "grants.json";
                revocations = "sign-in-revocations.json in the credentials folder of the app's data folder";
            }
            return " If it stays that way, delete " + path + " and " + revocations + " (every module's Allow and Don't ask again go " +
                   "with them; the saved token stays), or reinstall with \"Clear all settings and modules\" ticked, which resets the whole app.";
        }

        /// <summary>The shipped seam for AdmittedIdOf: the loader's admission snapshot (round 3, point 3b).</summary>
        internal static string LiveAdmittedId(string folder)
        {
            try
            {
                if (Program.Mainthread == null) return null;
                return Program.Mainthread.AdmittedModuleIdOf(folder);
            }
            catch { }
            return null;
        }

        /// <summary>The shipped seam for AdmittedPermissionsOf: the loader's admission snapshot (N-audit-1201-F-C01).</summary>
        internal static ModulePermissions? LiveAdmittedPermissions(string folder)
        {
            try
            {
                if (Program.Mainthread == null) return null;
                return Program.Mainthread.AdmittedModulePermissionsOf(folder);
            }
            catch { }
            return null;
        }

        // The live ModuleInfo for the module loaded from the folder <id>, or null when it's on disk but not (yet)
        // loaded -- e.g. just installed, still waiting on the restart prompt. The shipped seam for LoadedInfo.
        internal static ModuleInfo LiveLoadedInfo(string id)
        {
            try
            {
                if (Program.Mainthread == null) return null;
                return LoadedInfoIn(Program.Mainthread.LoadedModules, id);
            }
            catch { }
            return null;
        }

        /// <summary>
        /// The ModuleInfo of the module in <paramref name="loaded"/> that came from the folder named <paramref name="folder"/>.
        /// KEYED BY THE FOLDER (N-audit-1106-257): every row is a folder (EnumerateInstalledIds), and so are the loader's
        /// failures and the removal marker, but this matched the folder name against Info.Id, so a module that loaded fine
        /// from a folder not named after its id read "installed — restart to activate" forever, with no version, no update
        /// offer and no sign-in row (ModuleHost records no failure for a load that worked). The folder is the one the
        /// module's own assembly was loaded from: ModuleHost loads every module by path (LoadFromAssemblyPath), so the
        /// location is always there, and the pane needs nothing new from the loader. A module whose assembly has no
        /// location, which no loader path makes, is matched by Info.Id as before. Flagging or refusing a module whose id
        /// differs from its folder, or duplicates a loaded id, is the loader's business, not this lookup's.
        /// </summary>
        internal static ModuleInfo LoadedInfoIn(IEnumerable<IModule> loaded, string folder)
        {
            return LoadedInfoIn(loaded, folder, LoadedFolderOf);
        }

        /// <summary>As above, with the folder lookup passed in: the self-test's seam for a module whose assembly has no
        /// location, which no loader path makes (F-A38 rework).</summary>
        internal static ModuleInfo LoadedInfoIn(IEnumerable<IModule> loaded, string folder, Func<IModule, string> folderOf)
        {
            if (loaded == null) return null;
            foreach (IModule m in loaded)
            {
                // ONE snapshot of the third-party getter per module, and only it is used: for the null check, the id the
                // locationless fallback matches, and the value returned (marathon 2026-12-01, F-A38 and Codex A's rework).
                // A getter that threw used to end the walk, and LiveLoadedInfo's catch then gave a healthy row no info; and
                // reading it again after the guard showed no row for a module whose getter answered once and then threw.
                ModuleInfo info = m == null ? null : SafeInfo(m);
                if (info == null) continue;
                string from = folderOf(m);
                if (string.Equals(from ?? info.Id, folder, StringComparison.OrdinalIgnoreCase))
                    return info;
            }
            return null;
        }

        /// <summary>The row's note for a module loaded from a folder not named after its id (N-audit-1106-257, owner decision
        /// (b)): it loads, and the row says so, as the log does. Null when the two agree. Pure.</summary>
        internal static string FolderMismatchNote(string folder, string moduleId)
        {
            string id = (moduleId ?? "").Trim();
            if (id.Length == 0 || string.Equals(id, folder, StringComparison.OrdinalIgnoreCase)) return null;
            return "Its folder is “" + folder + "”, not its id “" + id + "”; its settings are kept under the id.";
        }

        /// <summary>A loaded module's Info, or null when its getter throws (F-A38).</summary>
        private static ModuleInfo SafeInfo(IModule module)
        {
            try { return module.Info; }
            catch { return null; }
        }

        /// <summary>The name of the folder <paramref name="module"/>'s assembly was loaded from, or null when it has no location.</summary>
        internal static string LoadedFolderOf(IModule module)
        {
            string location = module.GetType().Assembly.Location;
            if (string.IsNullOrEmpty(location)) return null;
            string directory = Path.GetDirectoryName(location);
            return string.IsNullOrEmpty(directory) ? null : Path.GetFileName(directory);
        }

        // Why a module on disk is not running, or null when it loaded fine (or the host isn't up). Without
        // this a broken module reads as "installed — restart to activate" forever, and the only way out is
        // Uninstall, which deletes settings and keys the user never meant to lose. A probe that sets no
        // LoadFailure seam has no failed module, as a headless pane with no host had before the seam.
        private DesktopAICompanion.Plugins.ModuleLoadFailure LoadFailure(string id)
        {
            return _seams.LoadFailure != null ? _seams.LoadFailure(id) : null;
        }

        /// <summary>The shipped LoadFailure seam: the running host's record of why a module on disk did not load.</summary>
        internal static DesktopAICompanion.Plugins.ModuleLoadFailure LiveLoadFailure(string id)
        {
            try
            {
                if (Program.Mainthread == null) return null;
                foreach (DesktopAICompanion.Plugins.ModuleLoadFailure f in Program.Mainthread.ModuleFailures)
                    if (f != null && string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase))
                        return f;
            }
            catch { }
            return null;
        }

        /// <summary>The failed row's line while a reinstall is staged (N-audit-1201-F-V01).</summary>
        internal const string ReinstallStagedNote = "A reinstall is staged and applies at the next restart.";

        /// <summary>Why the update or reinstall staged for <paramref name="folder"/> was not applied at this start
        /// (N-audit-1201-F-V02), or null: the running host's record, through the seam.</summary>
        private string UpdateNotice(string folder)
        {
            IReadOnlyDictionary<string, string> notices = _seams.UpdateNotices != null ? _seams.UpdateNotices() : null;
            string notice = null;
            if (notices != null) notices.TryGetValue(folder, out notice);
            return string.IsNullOrWhiteSpace(notice) ? null : notice;
        }

        private static TextBlock RemovalNotice(string message) => new TextBlock
        {
            Text = message, FontSize = 11, Foreground = Brushes.Goldenrod, TextWrapping = TextWrapping.Wrap,
        };

        private FrameworkElement BuildInstalledRow(string id, string removalNotice)
        {
            ModuleInfo info = LoadedInfo(id);
            DesktopAICompanion.Plugins.ModuleLoadFailure failure = info == null ? LoadFailure(id) : null;
            var row = new Border { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Margin = new Thickness(4), Padding = new Thickness(6) };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };

            var nameStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Width = 260 };
            nameStack.Children.Add(new TextBlock { Text = info != null ? info.Name : id, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });

            string versionText;
            Brush versionBrush = Brushes.Gray;
            if (info != null) versionText = "v" + info.Version;
            else if (failure == null) versionText = "installed — restart to activate";
            else if (failure.NeedsNewerHost)
            {
                // The module is fine and this app is behind it. Say so: reinstalling would achieve nothing.
                versionText = "needs a newer app — " + failure.Reason;
                versionBrush = Brushes.Goldenrod;
            }
            else
            {
                versionText = "failed to load — " + failure.Reason;
                versionBrush = Brushes.Salmon;
            }
            nameStack.Children.Add(new TextBlock
            {
                Text = versionText,
                FontSize = 11,
                Foreground = versionBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = failure != null ? failure.Reason : null,
            });
            string mismatch = info != null ? FolderMismatchNote(id, info.Id) : null;
            if (mismatch != null)
                nameStack.Children.Add(new TextBlock { Text = mismatch, FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap });
            sp.Children.Add(nameStack);

            // UNINSTALL STANDS IN ONE COLUMN (the owner, 2026-11-02): straight after the name on every row, whatever else
            // the row offers. Reinstall and Update follow it, and the sign-in button is docked at the row's right edge;
            // each of them used to sit where other rows have Uninstall and push it along, so a hand that knew the column
            // pressed the wrong button.
            // Not while Update all runs: the run's own MarkForUpdate of the same module forgets a pending removal
            // (F352), so an uninstall pressed mid-run would be silently undone, after asking for a restart of
            // its own halfway through the run.
            var uninstall = new Button { Content = "Uninstall", Width = 80, VerticalAlignment = VerticalAlignment.Center, IsEnabled = !_updatingAll };
            uninstall.Click += delegate { UninstallModule(id, info != null ? info.Name : id); };
            sp.Children.Add(uninstall);

            // Why the update or reinstall staged for this folder was not applied at this start (N-audit-1201-F-V02), or null.
            string updateNotice = UpdateNotice(id);
            bool updateNoticeShown = false;

            // A broken install has one non-destructive way out: replace the install folder from the catalog.
            // The existing install flow already does exactly that and leaves the module's data alone, so a
            // "Reinstall" is the same call as a first install -- it just needs the catalog fetched first.
            bool offersReinstall = false;
            if (failure != null && !failure.NeedsNewerHost)
            {
                CatalogModule offered = CatalogEntry(id);
                // A REINSTALL ALREADY STAGED IS NOT OFFERED AGAIN (N-audit-1201-F-V01), as an update already staged is not:
                // the row says so, its Reinstall is held with no handler, and a swap that failed at this start says why
                // (F-V02). A second press downloaded the same build and deleted the payload the first had marked.
                bool reinstallStaged = _seams.IsStaged(id);
                // ...nor while this pane is still downloading one for the folder (N-audit-1201-F-C04): a redraw mid-download
                // drew this button enabled again, and its press started a second attempt at the same folder.
                bool reinstallDownloading = _publishing.Contains(id);
                // THE LOADER'S QUESTION, ASKED HERE TOO (N-audit-1106-259), as the install row and UpdateOfferFor ask it.
                // Reinstall offered the catalog's build whatever it needed, so a build whose MinHostVersion this host
                // cannot satisfy was downloaded, staged over the broken copy and refused by the loader at the next start:
                // the restart bought nothing, and the row came back saying the same thing. The button stays, so the
                // row keeps its column, but held and with no handler, and the row names the build and what it needs.
                string reinstallNeeds = null;
                if (offered != null)
                {
                    string requirement;
                    if (!Plugins.ModuleHostRequirement.IsSatisfied(
                            System.Windows.Forms.Application.ProductVersion, offered.MinHostVersion, out requirement))
                        reinstallNeeds = string.IsNullOrWhiteSpace(requirement) ? "this module needs a newer version of the app" : requirement;
                }
                offersReinstall = offered != null && reinstallNeeds == null && !reinstallStaged && !reinstallDownloading;
                var repair = new Button
                {
                    Content = offered != null ? "Reinstall v" + offered.Version : "Reinstall",
                    MinWidth = 120,
                    Padding = new Thickness(8, 1, 8, 1),
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsEnabled = offersReinstall && !_updatingAll,
                    ToolTip = offersReinstall
                        ? "Download this module again and replace the installed copy. Your settings are kept."
                        : reinstallDownloading
                            ? DownloadingNote
                            : reinstallStaged
                                ? ReinstallStagedNote
                                : offered != null
                                    ? "This build needs a newer version of the app, so reinstalling it would not help."
                                    : "Use “Check for modules online” first, so there is a copy to reinstall from.",
                };
                if (offersReinstall)
                    repair.Click += async delegate { await ReinstallModuleAsync(offered, repair); };
                sp.Children.Add(repair);
                if (reinstallStaged)
                {
                    nameStack.Children.Add(new TextBlock
                    {
                        Text = updateNotice ?? ReinstallStagedNote,
                        FontSize = 11,
                        Foreground = updateNotice != null ? Brushes.Goldenrod : Brushes.Gray,
                        TextWrapping = TextWrapping.Wrap,
                    });
                    updateNoticeShown = true;
                }
                if (reinstallNeeds != null)
                {
                    nameStack.Children.Add(new TextBlock
                    {
                        Text = "v" + offered.Version + " needs a newer app: " + reinstallNeeds,
                        FontSize = 11,
                        Foreground = Brushes.Goldenrod,
                        TextWrapping = TextWrapping.Wrap,
                    });
                }
            }

            // An update offer needs the module's LIVE version, so it only appears for a loaded module (a
            // just-installed one pending restart reports no version yet) and only once the catalog is in
            // hand. The pane now fetches that itself when it opens, so this no longer waits on a button.
            // UpdateOfferFor decides it, for this row and for Update all alike.
            UpdateOffer offer = UpdateOfferFor(id, info);
            bool offersUpdate = false;
            if (offer != null && offer.Staged)
            {
                // Staged by Update all, or by this row with the restart declined: the next start applies it, so
                // it is neither offered nor downloaded again. The row used to keep the old version beside a
                // live Update button, which invited the same download twice.
                // A swap that failed at this start says WHY instead (N-audit-1201-F-V02): the line promised the next
                // restart on every launch while a second copy of the app, say, kept the folder from being replaced.
                nameStack.Children.Add(new TextBlock
                {
                    Text = updateNotice ?? "An update is staged and applies at the next restart.",
                    FontSize = 11,
                    Foreground = updateNotice != null ? Brushes.Goldenrod : Brushes.Gray,
                    TextWrapping = TextWrapping.Wrap,
                });
                updateNoticeShown = true;
            }
            else if (offer != null && offer.NeedsNewerApp != null)
            {
                // NOT OFFERED: the row asks the loader's question too. No update path asked it, so a build whose
                // MinHostVersion this host cannot satisfy was downloaded, swapped in over a working copy, and
                // refused by the loader at the next start, leaving the module unloadable with nothing to roll
                // back to. The row names the build and what it needs instead.
                nameStack.Children.Add(new TextBlock
                {
                    Text = "v" + offer.Module.Version + " needs a newer app: " + offer.NeedsNewerApp,
                    FontSize = 11,
                    Foreground = Brushes.Goldenrod,
                    TextWrapping = TextWrapping.Wrap,
                });
            }
            else if (offer != null)
            {
                CatalogModule newer = offer.Module;
                // Held, with no handler, while this pane still downloads an update of this folder (N-audit-1201-F-C04).
                bool updateDownloading = _publishing.Contains(id);
                var update = new Button
                {
                    Content = "Update to v" + newer.Version,
                    MinWidth = 120,
                    Padding = new Thickness(8, 1, 8, 1),
                    Margin = new Thickness(6, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    IsEnabled = !_updatingAll && !updateDownloading,   // Update all is staging this module, or another, right now
                    ToolTip = updateDownloading ? DownloadingNote : null,
                };
                string rowFolder = id;   // where the update lands: the folder this row is, not the catalog id (F-A35)
                if (!updateDownloading) update.Click += async delegate { await UpdateModuleAsync(newer, rowFolder, update); };
                sp.Children.Add(update);
                offersUpdate = !updateDownloading;
            }

            // An update this start refused and discarded (its payload held no module DLL, N-audit-1201-F-C03) is staged no
            // longer, so no line above carries its reason: it gets one of its own.
            if (updateNotice != null && !updateNoticeShown)
            {
                nameStack.Children.Add(new TextBlock
                {
                    Text = updateNotice,
                    FontSize = 11,
                    Foreground = Brushes.Goldenrod,
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            // THE ROW SAYS ITS UNINSTALL WAITS (N-audit-1106-258). An uninstall whose restart was declined is only marked
            // for the next start, and its row looked like any other: the live version, an enabled Update, nothing about
            // the removal, so a later press of that Update cancelled the uninstall without a word (its MarkForUpdate
            // forgets the removal, F352). The row's Update and Reinstall stay offered: pressing one is choosing the
            // module, and the update winning is the documented outcome (UpdateAllAsync leaves such a module out for
            // that reason), so the line says what the press does instead. Right under the version, which it qualifies.
            if (_seams.IsBeingRemoved(id))
            {
                string message = removalNotice ?? "Set to be uninstalled at the next start.";
                nameStack.Children.Insert(2, RemovalNotice(message + (offersUpdate
                    ? " Updating it cancels the uninstall."
                    : offersReinstall ? " Reinstalling it cancels the uninstall." : "")));
            }

            // THE ROW SAYS WHY ITS UPDATE IS MISSING (mockup M2): the catalog's entry for this module was refused, so
            // no offer can exist, and without this line the row reads as up to date. Said only for a refused version
            // newer than the running one, or one the entry did not give; an older or equal one offers nothing anyway.
            // Looked up under the module's catalog id (the admitted one, CatalogIdOf; round 3), never the folder's name, which
            // missed the refused entry of a module loaded from a folder named otherwise.
            CatalogRejection refusedEntry = offer == null && info != null ? RefusedEntry(CatalogIdOf(id, info)) : null;
            if (refusedEntry != null &&
                (refusedEntry.Version.Length == 0 || AppUpdateCheck.IsNewer(refusedEntry.Version, info.Version)))
            {
                nameStack.Children.Add(new TextBlock
                {
                    Text = refusedEntry.Version.Length > 0
                        ? "v" + refusedEntry.Version + " is in the catalog but its entry is invalid, so it is not offered (see above)."
                        : "Its catalog entry is invalid, so no update can be offered (see above).",
                    FontSize = 11,
                    Foreground = Brushes.Goldenrod,
                    TextWrapping = TextWrapping.Wrap,
                });
            }

            // THE SHARED CLAUDE CODE SIGN-IN (host 1.8.0, BACKLOG N-cli-token-02): for a loaded module that declares
            // ModulePermissions.ClaudeCodeSignIn, whether the user allows it, and the button that changes that. The host's
            // credential store answers such a module only while this says allowed (SetSignInAllowed says how it is asked).
            // A record that cannot be read, or is damaged, is said as such and offers no button (the 2026-10-29 audit,
            // A-host-06): read as "not allowed" it claimed the user's grant was gone while the store's gate answered
            // Unavailable, and its Allow then failed in HostCredentialStore.Record, which keeps such a record as it is.
            // The button is docked at the row's right edge, apart from the rest (the owner, 2026-11-02): it sat where every
            // other row has Uninstall and pushed that one along, so a hand used to the column pressed Revoke.
            // The grant is asked and recorded under the module's OWN id, the one the store's gate checks (HostCredentialStore
            // .Refusal, CompanionHost's attribution), never the row's folder: since rows find a module by its folder
            // (LoadedInfoIn, N-audit-1106-257), a module loaded from a folder named otherwise has a row here, and an Allow
            // filed under the folder name would read as recorded while the gate went on answering not allowed.
            //
            // BOUND TO THE LOADER'S ADMISSION OF THIS FOLDER (marathon 1201 round 3, the review's second point): whether
            // the row is offered, the id its answer is read and written under, and the name its question puts to the user all
            // come from what the loader admitted from this physical folder (AdmittedSignIn), never from the module's live Info,
            // which is the module's to change. A live Info answering another module's id made Allow and Revoke change THAT
            // module's standing consent; one that dropped the flag hid Revoke while the admitted grant stayed effective; and an
            // Info read that failed hid the row. The live Info names the module only while it still answers the admitted id.
            Button signIn = null;
            string grantId;
            if (_seams.SignInGranted != null && AdmittedSignIn(id, out grantId))
            {
                bool? granted = _seams.SignInGranted(grantId);
                string signInCaption;
                nameStack.Children.Add(new TextBlock
                {
                    Text = SignInRowText(granted, out signInCaption),
                    FontSize = 11,
                    Foreground = granted.HasValue ? Brushes.Gray : Brushes.Goldenrod,
                    TextWrapping = TextWrapping.Wrap,
                });
                if (signInCaption != null)
                {
                    bool allowed = granted == true;
                    signIn = new Button
                    {
                        Content = signInCaption,
                        MinWidth = 100,
                        Padding = new Thickness(8, 1, 8, 1),
                        Margin = new Thickness(12, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        IsEnabled = !_updatingAll,
                        ToolTip = allowed
                            ? "Stop this module using the Claude Code sign-in token the app keeps for the modules you allow."
                            : "Let this module read, replace and remove the Claude Code sign-in token the app keeps for the modules you allow.",
                    };
                    string signInName = AdmittedName(grantId, info);
                    signIn.Click += delegate { SetSignInAllowed(grantId, signInName, !allowed); };
                }
            }

            // The sign-in button is docked before the rest fills, so on a narrow pane it keeps its width and the
            // left-hand content is what gets cut.
            var line = new DockPanel { LastChildFill = true };
            if (signIn != null)
            {
                DockPanel.SetDock(signIn, Dock.Right);
                line.Children.Add(signIn);
            }
            line.Children.Add(sp);
            row.Child = line;
            return row;
        }

        /// <summary>
        /// The catalog entry for <paramref name="id"/> when it is strictly newer than what is installed, else
        /// null. The version rule itself lives in <see cref="DesktopAICompanion.Plugins.ModuleUpdateScan"/> so this
        /// button and the weekly background check cannot drift apart on what counts as an update.
        /// </summary>
        private CatalogModule FindCatalogUpdate(string id, ModuleInfo info)
        {
            if (info == null) return null;
            // By the module's OWN id (marathon 2026-12-01, F-A35), as the weekly scan asks: a module loaded from a folder
            // not named after its id was looked up by the folder, so alpha in folder "beta" was offered BETA's update (and
            // staging unpacked beta into beta.staged), while alpha's own update went unoffered. The folder stays the
            // destination: UpdateModuleAsync and Update all stage into it and mark it.
            return DesktopAICompanion.Plugins.ModuleUpdateScan.FindUpdate(_lastCatalog, CatalogIdOf(id, info), info.Version);
        }

        /// <summary>
        /// The catalog id of the module a row (a folder) holds: the id the loader ADMITTED it under (N-audit-1201-F-C01, the
        /// review's second point), else, with no admission to read (a probe that sets none), its declared id, else the folder
        /// name (F-A35). The live Info is a third party's to change after admission: a module that later answered another
        /// module's id was offered THAT module's build, whose permissions the question then compared with its own.
        /// </summary>
        private string CatalogIdOf(string folder, ModuleInfo info)
        {
            string admitted = null;
            if (_seams.AdmittedIdOf != null)
            {
                try { admitted = _seams.AdmittedIdOf(folder); } catch { admitted = null; }
            }
            if (admitted != null) return admitted.Trim().Length > 0 ? admitted.Trim() : folder;
            return info == null || string.IsNullOrWhiteSpace(info.Id) ? folder : info.Id.Trim();
        }

        /// <summary>
        /// Whether the row for <paramref name="folder"/> offers the shared sign-in, and the id its answer belongs to, both from
        /// the loader's ADMISSION of that folder (round 3, the review's second point): the folder was admitted with
        /// ModulePermissions.ClaudeCodeSignIn, under a non-empty id. Nothing of the module's live Info is read, so a later Info
        /// that answers another id, drops the flag or cannot be read changes neither.
        /// </summary>
        private bool AdmittedSignIn(string folder, out string grantId)
        {
            grantId = null;
            ModulePermissions? admitted = null;
            if (_seams.AdmittedPermissionsOf != null)
            {
                try { admitted = _seams.AdmittedPermissionsOf(folder); } catch { admitted = null; }
            }
            if (!admitted.HasValue || (admitted.Value & ModulePermissions.ClaudeCodeSignIn) != ModulePermissions.ClaudeCodeSignIn) return false;
            string id = null;
            if (_seams.AdmittedIdOf != null)
            {
                try { id = _seams.AdmittedIdOf(folder); } catch { id = null; }
            }
            if (string.IsNullOrWhiteSpace(id)) return false;
            grantId = id.Trim();
            return true;
        }

        /// <summary>The name the sign-in question and status line use for the admitted <paramref name="grantId"/> (round 3): the
        /// live Info's name only while that Info still answers the admitted id, else the id itself, so the user is never asked
        /// about one module while the answer is filed under another.</summary>
        private static string AdmittedName(string grantId, ModuleInfo info)
        {
            if (info != null && !string.IsNullOrWhiteSpace(info.Name) && !string.IsNullOrWhiteSpace(info.Id) &&
                string.Equals(info.Id.Trim(), grantId, StringComparison.OrdinalIgnoreCase))
                return info.Name;
            return grantId;
        }

        /// <summary>
        /// The permissions the loader ADMITTED the module in <paramref name="folder"/> with: the set the host enforces, and
        /// the baseline every update question compares an offered build with (N-audit-1201-F-C01, the review's second
        /// point). It was the module's live Info, read through SafeInfo, so a module whose reported set grew after admission
        /// made an offered build's widening look old, the question was skipped, and the next start admitted the wider build
        /// unasked. None when no admission can be read, so the question then names every flag the build declares.
        /// </summary>
        private ModulePermissions AdmittedPermissions(string folder)
        {
            ModulePermissions? admitted = null;
            if (_seams.AdmittedPermissionsOf != null)
            {
                try { admitted = _seams.AdmittedPermissionsOf(folder); } catch { admitted = null; }
            }
            return admitted ?? ModulePermissions.None;
        }

        /// <summary>The catalog's entry for an id whatever its version, for repairing a broken install. This
        /// deliberately does NOT compare versions like <see cref="FindCatalogUpdate"/> does: a module that
        /// failed to load reports no live version to compare against, and reinstalling the same version is
        /// exactly the point.</summary>
        private CatalogModule CatalogEntry(string id)
        {
            if (_lastCatalog == null || _lastCatalog.Modules == null) return null;
            foreach (CatalogModule m in _lastCatalog.Modules)
                if (m != null && string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase))
                    return m;
            return null;
        }

        /// <summary>
        /// Update in place, keeping the module's data. The payload cannot be written over the install folder
        /// from here (this process has the module's DLL loaded and locked), so it is verified, unpacked into a
        /// staging folder, and swapped in by the next launch -- see <see cref="PendingModuleUpdates"/>. The
        /// module's data directory is deliberately untouched, unlike an uninstall: settings, keys and history
        /// surviving an update is the whole point.
        ///
        /// The consent and the download-and-stage are <see cref="ConfirmUpdatePermissions"/> and
        /// <see cref="StageUpdateAsync"/>, which Update all takes for every module it fetches, so the row's
        /// button and the run cannot drift on what a module is asked or how its payload reaches the next launch.
        /// </summary>
        private async Task UpdateModuleAsync(CatalogModule module, string folder, Button update)
        {
            if (module == null) return;
            // A button drawn before this folder's attempt began, pressed after (N-audit-1201-F-C04): one attempt per folder.
            if (_publishing.Contains(folder))
            {
                _status.Text = (module.Name ?? module.Id) + " is already downloading.";
                return;
            }
            string folderRefusal = UpdateFolderRefusal(module, folder);
            if (folderRefusal != null)
            {
                _status.Text = folderRefusal;
                return;
            }

            // The user's removal choice at the press (N-audit-1201-F-C04): an uninstall that already waited is the update's to
            // cancel (F352, the row says so); one confirmed or marked after the press is the user's later choice, and wins.
            // Read as the confirmation's durable revision (round 3), which the publication compares under the removal lease.
            // READ BEFORE ANY QUESTION (round 4, the review's second point): read after the permission question, an uninstall
            // confirmed in another copy of the app while the question was open became the revision this update may cancel,
            // and the question reviews no uninstall at all.
            string reviewedRemoval = RemovalRevisionNow(folder);

            // Consent BEFORE the download, and before anything is staged (ConfirmUpdatePermissions says why).
            ModulePermissions added;
            if (!ConfirmUpdatePermissions(module, folder, out added))
            {
                _status.Text = "Left " + (module.Name ?? module.Id) + " as it is. It was asking for: "
                               + AskedFor(module, added) + ".";
                return;
            }

            update.IsEnabled = false;
            _status.Text = "Downloading " + module.Name + " v" + module.Version + "…";
            // The attempt's own staging folder until PublishStaged hands it to the next launch; the catches delete it (F366),
            // and nothing but it (N-audit-1201-F-C04), because nothing else ever would have.
            string stagedHere = null;
            int drawsAtPress = _draws;
            bool redraw = false;
            _publishing.Add(folder);
            _downloadsInFlight++;
            try
            {
                if (_netCts == null) _netCts = new CancellationTokenSource();
                stagedHere = await StageUpdateAsync(module, folder, _netCts.Token);
                if (stagedHere == null) return;   // the pane went away during the download; nothing is staged
                // The restart goes through the tested save-then-restart gate (RA-248, RA-249): the publication is the
                // save. A failed one THROWS past the gate (RA-296) into the catch below, which discards this attempt's
                // copy and says so, and no restart that would apply nothing is asked for. A publication whose uninstall could not
                // be cancelled is partial progress (round 3): said so, with no restart asked for, since the uninstall runs first.
                Program.TryRequestRestartAfterSave(
                    delegate
                    {
                        string partial = Publish(folder, stagedHere, reviewedRemoval);
                        stagedHere = null;   // published: the next launch owns it now
                        if (partial == null) return true;
                        _status.Text = module.Name + " v" + module.Version + " is staged, but " + partial;
                        return false;
                    },
                    delegate
                    {
                        _status.Text = module.Name + " v" + module.Version + " is ready to apply. Your settings are kept.";
                        RestartToApply();
                    });
                // Restart declined: the row now says the update is staged, rather than offering it again.
                redraw = true;
            }
            // Said out loud, as the install below has been since its own silent swallow was found (F366):
            // the Check button cancels this token, so the status line read the check's result over an
            // update the user never learned had stopped. The staged folder goes whether or not the pane is
            // still loaded, because the Unloaded cancel strands it exactly the same way.
            catch (OperationCanceledException)
            {
                DiscardStaged(stagedHere);
                if (IsLoaded) _status.Text = "Stopped updating " + module.Name + ".";
            }
            // AN UNINSTALL CONFIRMED DURING THE DOWNLOAD WINS (N-audit-1201-F-C04). A row's Uninstall stays pressable while that
            // row's own Update or Reinstall downloads (it stands in its column, the owner's 2026-11-02 layout), and the
            // download's publication, landing after it, cancelled the removal (F352) and said the update was ready. Now the
            // publication itself refuses over any confirmation other than the one the press reviewed, in this copy of the app or
            // another, under the removal marker's lease (round 3, PendingModuleRemovals.PublishUnlessRemovedSince): the staged
            // copy is discarded, the folder stays marked, and the status says why. A pane-side check before the publication
            // (round 1's UninstalledMeanwhile) went with round 3: the same question asked again outside the lease.
            catch (DesktopAICompanion.Plugins.PendingModuleRemovals.RemovalConfirmedSinceException)
            {
                DiscardStaged(stagedHere);
                redraw = true;
                if (IsUp) _status.Text = UninstallWinsText(module);
            }
            catch (Exception ex)
            {
                DiscardStaged(stagedHere);
                if (IsLoaded) _status.Text = "Couldn't update " + module.Name + ": " + (RuntimeReplacedReason(ex) ?? PaneText.Short(ex.Message));
            }
            finally
            {
                _downloadsInFlight--;
                // The folder is free before the rows are drawn again, so the redraw offers what the folder now holds.
                _publishing.Remove(folder);
                if (IsUp && (redraw || _draws != drawsAtPress)) Reload();
                else if (IsLoaded) update.IsEnabled = true;
            }
        }

        /// <summary>Hand an attempt's payload to the next launch, conditional on the uninstall the press reviewed (round 3), and
        /// let go of what this start said about the folder's last one (N-audit-1201-F-C04, F-V02). Null when it is all done;
        /// the words for partial progress when the payload was handed over and the uninstall it reviewed could not be cancelled
        /// (the notice is let go of then too: the publication succeeded). Throws as PublishStaged does otherwise, an uninstall
        /// confirmed since included (PendingModuleRemovals.RemovalConfirmedSinceException), with nothing handed over.</summary>
        private string Publish(string folder, string attempt, string reviewedRemoval)
        {
            string partial = null;
            try { _seams.PublishStaged(folder, attempt, reviewedRemoval); }
            catch (DesktopAICompanion.Plugins.PendingModuleRemovals.UninstallStillWaitsException ex)
            {
                // The cause shortened on its own, so the consequence (the uninstall runs first) is never what is cut.
                partial = DesktopAICompanion.Plugins.PendingModuleRemovals.UninstallStillWaitsException.Words(
                    PaneText.Short(ex.InnerException != null ? ex.InnerException.Message : ex.Message));
            }
            if (_seams.SupersedeUpdateNotice != null) _seams.SupersedeUpdateNotice(folder);
            return partial;
        }

        /// <summary>The user's removal choice for a folder now (N-audit-1201-F-C04, round 3): the revision of the uninstall
        /// waiting for it (PendingModuleRemovals.RevisionOf, a line every confirmation writes anew), null when none waits. A
        /// probe that sets no RemovalRevisionOf reads whether one waits.</summary>
        private string RemovalRevisionNow(string folder)
        {
            if (_seams.RemovalRevisionOf != null) return _seams.RemovalRevisionOf(folder);
            return _seams.IsBeingRemoved(folder) ? DesktopAICompanion.Plugins.PendingModuleRemovals.UnreadableRevision : null;
        }

        /// <summary>What the status line says when a pending uninstall keeps the folder marked because it does not match what
        /// the press checked. Only what the comparison establishes (round 5, the review's third point): round 4 said it "was
        /// confirmed after you pressed the button", which is not known when the press found the list unreadable, when a start
        /// gave an older line its operation since, or for any confirmation the comparison cannot date.</summary>
        private static string UninstallWinsText(CatalogModule module)
        {
            return "Didn't apply " + (module.Name ?? module.Id) + " v" + module.Version +
                   ": an uninstall of it is waiting for the next start that does not match what the app checked when you pressed " +
                   "the button, so the app left it in place, and the uninstall still runs at the next start.";
        }

        /// <summary>What the status line says when a failed row's Reinstall found nothing to replace (round 5, the review's first
        /// point): no uninstall its press checked still waiting. When or why the folder went is not known, so it is not said.
        /// The folder is told as the app found it once the placement refused (round 6, the review's second point): this branch
        /// is chosen when no install folder is there as the download finishes, and another copy of the app may put a module
        /// there before the placement, so "no longer there" could be false. <paramref name="folderThere"/>: the install folder
        /// exists at that look, so something was put there after the download finished.</summary>
        private static string NothingToReinstallText(CatalogModule module, bool folderThere)
        {
            string name = module.Name ?? module.Id;
            if (folderThere)
                return "Didn't reinstall " + name + ": something was put in its install folder after the download finished, " +
                       "so the app left that as it is and put nothing over it.";
            return "Didn't reinstall " + name + ": its install folder was not there when the app looked, and no uninstall the " +
                   "app checked when you pressed the button is waiting for it, so the app did not put it back. Install it again if you want it.";
        }

        /// <summary>
        /// The consent an update needs before a byte of it is fetched, put the same way whichever button
        /// asked: the row's Update and Update all both come through here. True to go ahead; false when the
        /// user said No, with <paramref name="added"/> naming what the update was asking for.
        /// </summary>
        private bool ConfirmUpdatePermissions(CatalogModule module, string folder, out ModulePermissions added)
        {
            // ModulePermissions' own doc block promises that "a module that later widens its set re-prompts
            // rather than widening silently", which is the justification for the whole disclosure model --
            // and until 2026-09-17 it had no implementation anywhere: the "wants: ..." line was rendered only
            // on the pre-install row, and neither the update path nor the background scan compared the sets.
            // An update could go from "wants: Speech, Storage" to adding AgentTranscripts, the most sensitive
            // read in the application, with no more ceremony than a version bump.
            //
            // Silent when nothing widened, which is almost every update: a prompt on each one trains the user
            // to click through it, and then the prompt that matters is clicked through too.
            // Widened against what the loader ADMITTED from this folder, the set the host enforces (N-audit-1201-F-C01).
            added = DesktopAICompanion.Plugins.ModulePermissionConsent.NewlyRequested(AdmittedPermissions(folder), module.Permissions);
            // Names this app cannot name count too (N-audit-1201-F-C09): the catalog dropped them from module.Permissions, and
            // every one of them is disclosed, since none can be matched with the installed copy's unnamed bits.
            int unknownAdded = DesktopAICompanion.Plugins.ModulePermissionConsent.UnknownToDisclose(module.UnknownPermissions);
            if (added == ModulePermissions.None && unknownAdded == 0) return true;
            // The one flag the app enforces with a grant of its own (host 1.8.0): a yes to this question IS the grant.
            if ((added & ModulePermissions.ClaudeCodeSignIn) == ModulePermissions.ClaudeCodeSignIn)
                return ConfirmAndAllowSignIn(module, added, unknownAdded);
            return _seams.AskYesNo(
                DesktopAICompanion.Plugins.ModulePermissionConsent.PromptText(module.Name, module.Version, added, unknownAdded),
                "Update " + (module.Name ?? module.Id) + "?",
                MessageBoxImage.Warning);
        }

        /// <summary>What an update declined at its question was asking for, for the status line: the flags by name and the
        /// count of names this app cannot name (N-audit-1201-F-C09).</summary>
        private static string AskedFor(CatalogModule module, ModulePermissions added)
        {
            return DesktopAICompanion.Plugins.ModulePermissionConsent.Listed(added,
                DesktopAICompanion.Plugins.ModulePermissionConsent.UnknownToDisclose(module.UnknownPermissions));
        }

        /// <summary>
        /// THE REINSTALL ASKS TOO (N-audit-1201-F-C02). Reinstall on a module that failed to load downloaded the catalog's
        /// current build, staged it and asked only about the restart, so a build that added AgentTranscripts or InputSynthesis
        /// went in without a word: the one route around ModulePermissions' promise that a module widening its set asks again
        /// (PluginApi.cs, ModulePermissionConsent). A module that failed to load reports no permissions, so there is nothing
        /// of its own to compare with, and the installed copy may be several versions behind: the baseline is NONE, and the
        /// question names every flag the build declares, before a byte of it is fetched. A build declaring nothing is asked
        /// nothing, as before. A yes records no sign-in grant (ModulePermissionConsent.ReinstallPromptText says why).
        /// </summary>
        private bool ConfirmReinstallPermissions(CatalogModule module)
        {
            if (module.Permissions == ModulePermissions.None && module.UnknownPermissions <= 0) return true;
            return _seams.AskYesNo(
                DesktopAICompanion.Plugins.ModulePermissionConsent.ReinstallPromptText(module.Name, module.Version, module.Permissions,
                    module.UnknownPermissions),
                "Reinstall " + (module.Name ?? module.Id) + "?",
                MessageBoxImage.Warning);
        }

        /// <summary>The failed row's Reinstall: its question first (<see cref="ConfirmReinstallPermissions"/>), then the
        /// install flow, whose reinstall branch stages the build for the next start. The removal revision is read at the press,
        /// before the question, and handed through to the publication (round 4, the review's second point): read after it, by
        /// the install flow, an uninstall confirmed while the question was open became the one this reinstall may cancel.</summary>
        private async Task ReinstallModuleAsync(CatalogModule module, Button repair)
        {
            if (module == null) return;
            string reviewedRemoval = RemovalRevisionNow(module.Id);
            if (!ConfirmReinstallPermissions(module))
            {
                _status.Text = "Left " + (module.Name ?? module.Id) + " as it is. v" + module.Version + " declares: " +
                               DesktopAICompanion.Plugins.ModulePermissionConsent.Listed(module.Permissions, module.UnknownPermissions) + ".";
                return;
            }
            await InstallModuleAsync(module, repair, reviewedRemoval, true);
        }

        /// <summary>
        /// The update question when the update adds ModulePermissions.ClaudeCodeSignIn (host 1.8.0, BACKLOG N-cli-token-02):
        /// the same question, whose text then says what the grant allows (ModulePermissionConsent.SignInGrantSentence), and
        /// a yes records the user's grant for the module, which the host's credential store requires beside the declaration
        /// (the design review of 2026-10-29: a declared bit alone is no grant). A grant that cannot be written leaves the
        /// update going ahead and the module's row offering Allow sign-in, as for a module never allowed.
        /// </summary>
        private bool ConfirmAndAllowSignIn(CatalogModule module, ModulePermissions added, int unknownAdded)
        {
            bool yes = _seams.AskYesNo(
                DesktopAICompanion.Plugins.ModulePermissionConsent.PromptText(module.Name, module.Version, added, unknownAdded),
                "Update " + (module.Name ?? module.Id) + "?",
                MessageBoxImage.Warning);
            if (yes && _seams.SetSignInGrant != null) _seams.SetSignInGrant(module.Id, true);
            return yes;
        }

        /// <summary>
        /// The installed row's Allow sign-in / Revoke sign-in (host 1.8.0): the visible place a grant of the shared Claude
        /// Code sign-in is given or taken back, for a module installed from the catalog, one built locally, or one whose
        /// update the user said yes to. Allow asks first, in the words the update question uses; Revoke does not, since it
        /// only narrows. Neither touches the saved token: revoking one module leaves it for the others.
        /// </summary>
        private void SetSignInAllowed(string id, string name, bool allow)
        {
            if (_seams.SetSignInGrant == null) return;
            string display = string.IsNullOrEmpty(name) ? id : name;
            if (allow && !_seams.AskYesNo(
                    DesktopAICompanion.Plugins.ModulePermissionConsent.GrantPromptText(display),
                    "Allow the shared Claude Code sign-in?",
                    MessageBoxImage.Question))
            {
                _status.Text = display + " is still not allowed the shared Claude Code sign-in.";
                return;
            }
            if (!_seams.SetSignInGrant(id, allow))
            {
                // HostCredentialStore.Record answers false for a record it cannot read (kept as it is) as well as for one it
                // cannot write, so the line names both (A-host-06: it said only "could not be written").
                _status.Text = "Couldn't record that for " + display + ": the app's record of who is allowed could not be read or written just now.";
                return;
            }
            _status.Text = allow
                ? display + " may now use the shared Claude Code sign-in."
                : display + " no longer gets the shared Claude Code sign-in. A token saved there stays for the other modules you allow.";
            if (IsUp) Reload();
        }

        /// <summary>What a module update says when .NET was replaced under the running app (N-host-module-update-runtime-01).</summary>
        internal const string RuntimeReplacedText =
            ".NET was updated while the app was running, so no module can be updated until the app restarts. Restart it, then update again.";

        /// <summary>
        /// Whether <paramref name="ex"/> (or an inner exception) is a framework assembly that could not be loaded: a
        /// FileNotFoundException or FileLoadException naming a System.* or Microsoft.* assembly. Seen 2026-11-23: a .NET
        /// servicing update installed a new runtime and removed the folder of the one the app was running on, and
        /// ZipFile, loaded lazily on the first module update, could no longer be found, so each module's line read the raw
        /// loader text and nothing named the cause. Pure.
        /// </summary>
        internal static bool IsFrameworkLoadFailure(Exception ex)
        {
            for (Exception e = ex; e != null; e = e.InnerException)
            {
                var missing = e as FileNotFoundException;
                var refused = e as FileLoadException;
                string name = missing != null ? missing.FileName : refused != null ? refused.FileName : null;
                if (string.IsNullOrEmpty(name)) continue;
                if (name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.", StringComparison.Ordinal)) return true;
            }
            return false;
        }

        /// <summary>The words for an update that failed because the process's own runtime folder is gone, else null.</summary>
        private string RuntimeReplacedReason(Exception ex)
        {
            if (!IsFrameworkLoadFailure(ex) || _seams.RuntimeFolderGone == null) return null;
            bool gone;
            try { gone = _seams.RuntimeFolderGone(); } catch { gone = false; }
            return gone ? RuntimeReplacedText : null;
        }

        /// <summary>
        /// One update's verified download and its unpack into staging, taken by the row's Update and by every
        /// module Update all fetches. Returns the attempt's own staging folder, which the caller owns until its
        /// publication hands it to the next launch; null when the pane went away during the download, with nothing staged.
        /// A failure part-way deletes what this call staged (F366) and rethrows, so the caller's catch has
        /// nothing of this call's left to clean up.
        ///
        /// Downloads, verifies and unpacks <paramref name="module"/>'s payload into the staging folder of
        /// <paramref name="folder"/>, the folder the installed module was loaded from: the catalog id and the destination
        /// are two facts, which are equal for every module the pane installed itself (F-A35). (This summary sat above
        /// RuntimeReplacedText as a second one, N-audit-1201-F-C11's sibling in this file.)
        /// </summary>
        private async Task<string> StageUpdateAsync(CatalogModule module, string folder, CancellationToken token)
        {
            // The PHYSICAL folder, validated as one (a direct child of the modules root, any name the loader accepts, spaces
            // included), not through SafeModuleDir's catalog-id rule, which refused a module loaded from "My Module" with
            // "Unsafe module id" (F-A35 rework, Codex A). Catalog ids keep their strict check where they name a download.
            string installDir = DesktopAICompanion.Plugins.ModuleUpdateDirectories.Child(ModulesRoot(), folder, string.Empty);
            if (!Directory.Exists(installDir))
                throw new InvalidDataException(module.Name + " is not installed.");
            string folderRefusal = UpdateFolderRefusal(module, folder);
            if (folderRefusal != null) throw new InvalidDataException(folderRefusal);

            // The catalog's SHA-256 is checked inside the download (RemoteCatalogClient.DownloadVerifiedAsync,
            // behind the shipped seam), so a payload that does not match never reaches the staging folder.
            byte[] bytes = await _seams.DownloadVerified(module, token);
            if (!IsUp) return null;

            // A folder of this attempt's own (N-audit-1201-F-C04), never the shared "<folder>.staged" another attempt may own.
            string staged = DesktopAICompanion.Plugins.PendingModuleUpdates.PrepareAttemptDirectory(folder, _seams.StagingRoot);
            try
            {
                // Awaited, not synchronous: fortunes.zip is ~31 MB and unpacking it on the UI thread froze the
                // settings window mid-update. Same extraction implementation, so .NET still rejects any entry
                // that would escape the target directory.
                using (var zipStream = new MemoryStream(bytes))
                    await ZipFile.ExtractToDirectoryAsync(zipStream, staged, true, token);
            }
            catch
            {
                DiscardStaged(staged);
                throw;
            }
            return staged;
        }

        private static string UpdateFolderRefusal(CatalogModule module, string folder)
        {
            string problem = DesktopAICompanion.Plugins.PendingModuleUpdates.UpdateFolderLengthProblem(folder);
            return problem == null ? null : "Couldn't update " + (module.Name ?? module.Id) + ": " + problem;
        }

        // Keep both attempts before either publication in the module-host lifecycle fixture.
        internal Task<string> StageUpdateForSelfTest(CatalogModule module, string folder, CancellationToken token)
        {
            return StageUpdateAsync(module, folder, token);
        }

        // ---- Update all ---------------------------------------------------------------------

        /// <summary>One installed module's update as the pane sees it. <see cref="Staged"/>: the next start
        /// applies an update already, and <see cref="Module"/> is null. Otherwise the catalog entry, the live
        /// info it would replace, the loader's reason when this host cannot run the offered build (null when it
        /// can), and whether an uninstall of the module waits for the next start.</summary>
        private sealed class UpdateOffer
        {
            public CatalogModule Module;
            public ModuleInfo Installed;
            /// <summary>The folder the installed module was loaded from, where its update lands (F-A35).</summary>
            public string Folder;
            public bool Staged;
            public string NeedsNewerApp;
            public bool BeingRemoved;

            /// <summary>What the row's own Update button is offered for: not staged, and runnable here.</summary>
            public bool Offerable { get { return !Staged && Module != null && NeedsNewerApp == null; } }
        }

        /// <summary>
        /// What the pane does with one installed module's update, decided in ONE place for the row's button and
        /// for Update all so the two cannot disagree about a module: null when nothing is staged and the catalog
        /// offers nothing newer; otherwise staged, needing a newer app, or offered (being uninstalled or not).
        /// The host question is the install row's, with its host version (ModuleHostRequirement, as the loader
        /// asks it), and a staged update outranks any newer offer: one update waits for the start already.
        /// </summary>
        private UpdateOffer UpdateOfferFor(string id, ModuleInfo info)
        {
            if (info == null) return null;   // only a loaded module reports a version to update from
            if (_seams.IsStaged(id)) return new UpdateOffer { Installed = info, Folder = id, Staged = true };
            CatalogModule newer = FindCatalogUpdate(id, info);
            if (newer == null) return null;
            string requirement;
            bool runnable = Plugins.ModuleHostRequirement.IsSatisfied(
                System.Windows.Forms.Application.ProductVersion, newer.MinHostVersion, out requirement);
            return new UpdateOffer
            {
                Module = newer,
                Installed = info,
                Folder = id,
                NeedsNewerApp = runnable ? null
                    : (string.IsNullOrWhiteSpace(requirement) ? "this module needs a newer version of the app" : requirement),
                BeingRemoved = _seams.IsBeingRemoved(id),
            };
        }

        /// <summary>Every installed module's update that is not already staged, in row order: what Update all
        /// counts, takes, or names as left out.</summary>
        private List<UpdateOffer> CollectUpdateOffers()
        {
            var offers = new List<UpdateOffer>();
            foreach (string id in EnumerateInstalledIds())
            {
                UpdateOffer offer = UpdateOfferFor(id, LoadedInfo(id));
                if (offer != null && !offer.Staged) offers.Add(offer);
            }
            return offers;
        }

        /// <summary>
        /// Show "Update all (N)" while two or more updates are ones a press would take: offered on their row
        /// (not staged, runnable here) and not waiting behind an uninstall. N counts exactly those, so a list
        /// whose second offer needs a newer app shows no Update all at all: the one update left already has its
        /// own button. Held disabled while a run goes, like every other action in the pane.
        /// </summary>
        private void RefreshUpdateAllButton()
        {
            var taken = new List<DesktopAICompanion.Plugins.ModuleUpdateOffer>();
            var leftOut = new List<string>();
            try
            {
                foreach (UpdateOffer offer in CollectUpdateOffers())
                {
                    if (offer.Offerable && !offer.BeingRemoved)
                        taken.Add(new DesktopAICompanion.Plugins.ModuleUpdateOffer { Offered = offer.Module, InstalledVersion = offer.Installed.Version });
                    else
                        leftOut.Add(offer.Module.Name ?? offer.Module.Id);
                }
            }
            catch { taken.Clear(); }   // a listing that failed shows no Update all; Reload has said why
            _updateAllButton.IsEnabled = !_updatingAll;
            if (taken.Count < 2)
            {
                _updateAllButton.Visibility = Visibility.Collapsed;
                return;
            }
            _updateAllButton.Content = "Update all (" + taken.Count + ")";
            _updateAllButton.ToolTip = "Updates " + DesktopAICompanion.Plugins.ModuleUpdateScan.Describe(taken) +
                ", then asks once to restart. Any that asks for new permissions asks you first. Your settings are kept." +
                (leftOut.Count == 0 ? "" : " Left out: " + string.Join(", ", leftOut.ToArray()) + ".");
            _updateAllButton.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// Update every module the pane offers an Update for and this host can run, each through the row's own
        /// path (<see cref="ConfirmUpdatePermissions"/>, <see cref="StageUpdateAsync"/>, the pending-update
        /// marker), then ask to restart ONCE for all of them. A module left out (its update needs a newer app,
        /// an uninstall of it waits for the next start, or the user declined what it asks for) and one whose
        /// download or check fails are each named in the result and stop nothing else; the restart is asked for
        /// only when at least one update was staged. An update already staged is not offered, so not taken.
        ///
        /// Every consent comes first, before the first byte of any module is fetched: the user answers every
        /// question at the press and the run then needs nobody, and no payload is on disk before its own
        /// consent, the order the row's button keeps. The marker is written per module, right after its
        /// staging, so a failure later in the run cannot take an earlier staged module with it; the marker
        /// already holds any number of ids, and the next start swaps each one in (PendingModuleUpdates).
        /// </summary>
        private async Task UpdateAllAsync()
        {
            if (_updatingAll) return;   // a second press while the run is going
            // Never beside a row's own download, an install or a check. A run that included a module whose
            // own Update is mid-download would stage it twice into its one staging folder, the second
            // PrepareStagingDirectory deleting the first's half-unpacked payload under it; an install would
            // ask for a restart of its own halfway through the run; a check landing rebuilds the rows under it.
            if (_downloadsInFlight > 0 || _checkInFlight)
            {
                _status.Text = "Update all waits for the download or check already running. Press it again when that finishes.";
                return;
            }

            _updatingAll = true;
            _checkButton.IsEnabled = false;
            var staged = new List<string>();
            var report = new List<string>();
            int offered = 0;
            try
            {
                Reload();   // every row's buttons, and Update all itself, render disabled from here on
                RenderAvailable(DiffNew());
                List<UpdateOffer> offers = CollectUpdateOffers();
                offered = offers.Count;
                var lines = new string[offers.Count];
                var toFetch = new List<int>();
                for (int i = 0; i < offers.Count; i++)
                {
                    UpdateOffer offer = offers[i];
                    string name = offer.Module.Name ?? offer.Module.Id;
                    if (offer.NeedsNewerApp != null)
                    {
                        lines[i] = "✗ Left " + name + " as it is. Needs a newer app: " + offer.NeedsNewerApp + ".";
                        continue;
                    }
                    // Its MarkForUpdate would Unmark the removal (F352), and the run would quietly undo an
                    // uninstall the user asked for. The row's own button may still update it: there the
                    // user chose that module, and the update winning is the documented outcome.
                    if (offer.BeingRemoved)
                    {
                        lines[i] = "✗ Left " + name + " as it is. It is set to be uninstalled at the next start.";
                        continue;
                    }
                    string folderRefusal = UpdateFolderRefusal(offer.Module, offer.Folder);
                    if (folderRefusal != null)
                    {
                        lines[i] = "✗ " + folderRefusal;
                        continue;
                    }
                    ModulePermissions added;
                    if (!ConfirmUpdatePermissions(offer.Module, offer.Folder, out added))
                    {
                        lines[i] = "✗ Left " + name + " as it is. It was asking for: "
                                   + AskedFor(offer.Module, added) + ".";
                        continue;
                    }
                    toFetch.Add(i);
                }

                if (toFetch.Count > 0)
                {
                    if (_netCts == null) _netCts = new CancellationTokenSource();
                    CancellationToken token = _netCts.Token;
                    _downloadsInFlight++;
                    try
                    {
                        for (int n = 0; n < toFetch.Count; n++)
                        {
                            CatalogModule module = offers[toFetch[n]].Module;
                            _status.Text = "Downloading " + module.Name + " v" + module.Version +
                                           " (" + (n + 1) + " of " + toFetch.Count + ")…";
                            string stagedHere = null;
                            try
                            {
                                string folder = offers[toFetch[n]].Folder;   // where it lands, not the catalog id (F-A35)
                                stagedHere = await StageUpdateAsync(module, folder, token);
                                if (stagedHere == null) return;   // the pane went away during the download
                                // CHECKED AGAIN AFTER THE DOWNLOAD (round 3, the review's fifth point): the run took only modules
                                // with no uninstall waiting, so it reviewed none, and its publication refuses over any uninstall
                                // confirmed since, in another copy of the app too, rather than cancelling it. Reviewing none, it
                                // never gets Publish's partial result (N-modules-updateall-partial-dead-01): with no reviewed
                                // revision any uninstall line refuses the publication above, before the only place that builds
                                // UninstallStillWaitsException, so the "is staged, but" branch here could not be reached.
                                Publish(folder, stagedHere, null);
                                stagedHere = null;   // published: the next launch owns it now
                                staged.Add(folder);
                                lines[toFetch[n]] = "✓ " + module.Name + " v" + module.Version + " is ready to apply.";
                            }
                            catch (DesktopAICompanion.Plugins.PendingModuleRemovals.RemovalConfirmedSinceException)
                            {
                                DiscardStaged(stagedHere);
                                // What the comparison establishes, never when (round 5, the review's third point): the run checks
                                // every module before the first download, so a confirmation may come before this one's transfer.
                                lines[toFetch[n]] = "✗ Left " + (module.Name ?? module.Id) + " as it is. An uninstall of it is waiting for " +
                                                    "the next start that does not match what the app checked when you pressed Update all, " +
                                                    "so the app left it in place, and the uninstall still runs at the next start.";
                            }
                            catch (OperationCanceledException)
                            {
                                // The pane is being torn down (Unloaded cancels the token, and the Check button,
                                // the other canceller, is held for the run). What is already marked stays marked.
                                DiscardStaged(stagedHere);
                                lines[toFetch[n]] = "✗ Stopped updating " + module.Name + ".";
                                for (int rest = n + 1; rest < toFetch.Count; rest++)
                                    lines[toFetch[rest]] = "✗ Stopped before updating " + offers[toFetch[rest]].Module.Name + ".";
                                break;
                            }
                            catch (Exception ex)
                            {
                                // This module's line, and the run goes on to the next one -- unless .NET itself was replaced
                                // under the app (N-host-module-update-runtime-01): then every module after it fails the same
                                // way, so the run stops here and says what finishes it.
                                DiscardStaged(stagedHere);
                                string replaced = RuntimeReplacedReason(ex);
                                lines[toFetch[n]] = "✗ Couldn't update " + module.Name + ": " + (replaced ?? PaneText.Short(ex.Message));
                                if (replaced != null)
                                {
                                    for (int rest = n + 1; rest < toFetch.Count; rest++)
                                        lines[toFetch[rest]] = "✗ Stopped before updating " + offers[toFetch[rest]].Module.Name + ".";
                                    break;
                                }
                            }
                        }
                    }
                    finally { _downloadsInFlight--; }
                }
                foreach (string line in lines)
                    if (!string.IsNullOrEmpty(line)) report.Add(line);
            }
            catch (Exception ex)
            {
                // Listing the offers or asking a question failed: nothing past what is already marked was staged.
                report.Add("✗ Couldn't update all: " + PaneText.Short(ex.Message));
            }
            finally
            {
                _updatingAll = false;
                if (IsUp)
                {
                    _checkButton.IsEnabled = true;
                    // The buttons come back, worked out afresh. Caught here, because nothing above an async
                    // click handler would catch it: an escaping exception ends the process.
                    try
                    {
                        Reload();
                        RenderAvailable(DiffNew());
                    }
                    catch (Exception ex) { report.Add("✗ Couldn't list the modules again: " + PaneText.Short(ex.Message)); }
                }
            }
            if (!IsUp) return;

            report.Add(staged.Count == 0
                ? "Nothing was updated."
                : staged.Count + " of " + offered + " updates " + (staged.Count == 1 ? "is" : "are") +
                  " ready to apply. Your settings are kept.");
            _status.Text = string.Join(Environment.NewLine, report.ToArray());
            try
            {
                // ONE restart for every module staged, through the row's tested save-then-restart gate (RA-248,
                // RA-249). The save here is "at least one marker write succeeded", so a run that staged nothing
                // asks for no restart that would apply nothing.
                Program.TryRequestRestartAfterSave(
                    delegate { return staged.Count > 0; },
                    delegate { RestartToApply(staged.Count); });
            }
            catch (Exception ex)
            {
                // The row's restart sits inside its own catch for the same reason; what is marked stays marked
                // and applies at the next start whichever way the app is restarted.
                _status.Text += Environment.NewLine + "✗ Couldn't restart: " + PaneText.Short(ex.Message);
            }
        }

        /// <summary>
        /// Remove a staging folder an interrupted install or update left behind (F366, F367). A cancel
        /// from the Check button or from the pane being torn down, or an extraction error, lands between
        /// PrepareStagingDirectory and the hand-off that would have made the folder somebody's business;
        /// PendingModuleUpdates.ProcessPending visits only marked ids, so an unmarked payload -- up to
        /// ~31 MB -- sat there until the same module was updated again. Null means nothing is owned.
        /// </summary>
        private static void DiscardStaged(string staged)
        {
            if (string.IsNullOrEmpty(staged)) return;
            try { if (Directory.Exists(staged)) Directory.Delete(staged, true); } catch { }
        }

        private void UninstallModule(string id, string displayName)
        {
            // Through the seams (N-audit-1201-F-C04): the question is AskYesNo, whose shipped wiring is the same MessageBox
            // with the same buttons, and the marker is MarkForRemoval, whose shipped wiring is the call this made directly.
            if (!_seams.AskYesNo(
                    "Uninstall " + displayName + " and its settings? DesktopAICompanion needs to restart to finish.",
                    "Uninstall module",
                    MessageBoxImage.Warning))
                return;
            try
            {
                // Can't delete the install folder here directly -- its DLL is locked while loaded in THIS
                // process. Mark it; the next launch (which never loads it) deletes it before ModuleHost ever
                // gets a chance to re-lock it (see PendingModuleRemovals).
                // Through the save-then-restart gate (RA-248, RA-249): a marker write that throws (RA-296) never
                // reaches the restart, and the catch below names the failure.
                Program.TryRequestRestartAfterSave(
                    delegate
                    {
                        // The folder AND the id the loader ADMITTED its module under, in one write (N-audit-1106-241; Codex
                        // ff5c1ae9, point 3b: never a fresh read of Info, which a module can change): data and the sign-in
                        // grant go only under that id; a module that was not loaded proves none, and keeps both.
                        string admitted = _seams.AdmittedIdOf != null ? _seams.AdmittedIdOf(id) : null;
                        // A line with an operation of its own (round 3): the confirmation's durable revision, which an update or
                        // reinstall of this folder in flight compares with the one it reviewed, so this later choice wins over it.
                        _seams.MarkForRemoval(id, admitted ?? "");
                        return true;
                    },
                    RestartToApply);
                // THE ROW SAYS THE UNINSTALL WAITS (N-audit-1201-F-C04). With the restart declined the rows were never
                // rebuilt, so this row kept its live Update without the line N-audit-1106-258 added for exactly this order
                // ("Updating it cancels the uninstall."), and a press of that Update undid the uninstall without a word.
                if (IsUp) Reload();
            }
            catch (Exception ex) { _status.Text = "Couldn't uninstall " + displayName + ": " + PaneText.Short(ex.Message); }
        }

        // ---- Check for modules online (catalog) ----------------------------------

        private async void CheckButton_Click(object sender, RoutedEventArgs e)
        {
            _checkButton.IsEnabled = false;
            _checkInFlight = true;   // Update all will not start under it (see UpdateAllAsync)
            // The problem panel's Try again comes here too; its When row says which was pressed.
            _occasion = ReferenceEquals(sender, _checkButton)
                ? "when you pressed “" + CheckButtonText + "”"
                : "when you pressed Try again";
            _status.Text = "Checking for modules online…";
            try
            {
                if (_netCts != null) { _netCts.Cancel(); _netCts.Dispose(); }
                _netCts = new CancellationTokenSource();
                // Pressing the button is an explicit "check NOW", so the shared copy is dropped and
                // REFILLED (F286): see the Companions pane's Check for why both halves matter. Through the
                // seam, whose shipped wiring is RemoteCatalogClient.RefreshSharedAsync, so the panel's Try
                // again can be pressed by --wpf-options-selftest with no network.
                _lastCatalog = await _seams.RefreshCatalog(_netCts.Token);
                if (!IsUp) return;
                // The rows, the install list, the panel (gone for a clean read) and the "Checked" line: the
                // catalog's whole rendering, the one the on-open fetch does.
                ShowCatalog(_lastCatalog);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { if (IsUp) ShowFetchFailure(ex); }
            finally
            {
                _checkInFlight = false;
                if (IsUp) _checkButton.IsEnabled = true;
            }
        }

        // The rows showing an Update button, by the rule they are rendered with: an update already staged or
        // one this host cannot run is no longer "with an update" in the Check result, since nothing offers it.
        private int CountAvailableUpdates()
        {
            int count = 0;
            try
            {
                foreach (string id in EnumerateInstalledIds())
                {
                    UpdateOffer offer = UpdateOfferFor(id, LoadedInfo(id));
                    if (offer != null && offer.Offerable) count++;
                }
            }
            catch { }
            return count;
        }

        private static string Describe(int count, string tail)
        {
            if (count == 0) return tail == "available to install" ? "No new modules right now." : "";
            return count + (count == 1 ? " module " : " modules ") + tail + ".";
        }

        // Catalog modules not already present on disk.
        private List<CatalogModule> DiffNew()
        {
            var result = new List<CatalogModule>();
            if (_lastCatalog == null) return result;
            var local = new HashSet<string>(EnumerateInstalledIds(), StringComparer.OrdinalIgnoreCase);
            // A loaded module's OWN id is installed too, whatever its folder is called (F-A35): alpha loaded from "beta" was
            // listed as alpha to install, and installing it would put a second copy beside it.
            // By the id the loader ADMITTED it under (round 3, from the review's second point): the live Info answering another
            // module's id hid that module's install card, and left its own offered beside it.
            foreach (string folder in new List<string>(local))
                local.Add(CatalogIdOf(folder, LoadedInfo(folder)));
            foreach (CatalogModule m in _lastCatalog.Modules)
                if (!local.Contains(m.Id)) result.Add(m);
            return result;
        }

        private void RenderAvailable(List<CatalogModule> modules)
        {
            _draws++;
            _availableList.Children.Clear();
            bool any = modules.Count > 0;
            _availableHeader.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            _availableList.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            foreach (CatalogModule m in modules)
                _availableList.Children.Add(BuildAvailableRow(m));
        }

        private FrameworkElement BuildAvailableRow(CatalogModule module)
        {
            var row = new Border { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Margin = new Thickness(4), Padding = new Thickness(6) };
            var sp = new StackPanel();

            var nameStack = new StackPanel();
            nameStack.Children.Add(new TextBlock { Text = module.Name + "  v" + module.Version, FontWeight = FontWeights.SemiBold });
            if (!string.IsNullOrWhiteSpace(module.Description))
                nameStack.Children.Add(new TextBlock { Text = module.Description, FontSize = 11, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap });
            // Shown BEFORE install, per its own declared permissions -- a consent signal, not a hard gate.
            // The tooltip says which half of the set the app enforces, because the line reads as a control
            // (the register records ModulePermissions.Animation as declarative for exactly this reason). The
            // enforced half is EnforcedPermissions at the top of this class, the flags CompanionHost checks with
            // ModuleDeclares before it acts; every other flag is the module's statement of what it does, and
            // DeclarativePermissionNames derives those from the enum. This comment names neither list on
            // purpose: a hand copy of the enforced flags here went stale when ClaudeCodeSignIn joined the set.
            // The tooltip's enforced sentence is EnforcedPermissionsSentence, still written by hand and checked
            // against EnforcedPermissions both ways, so a flag added to the set fails the self-test until it has words.
            // The names this app cannot name are counted on the line (N-audit-1201-F-C09): dropped, they left "no special
            // permissions" or a shorter list on the row of a module that declares a flag newer than this app.
            string permsText = module.Permissions == ModulePermissions.None && module.UnknownPermissions <= 0
                ? "no special permissions"
                : "wants: " + DesktopAICompanion.Plugins.ModulePermissionConsent.Listed(module.Permissions, module.UnknownPermissions);
            nameStack.Children.Add(new TextBlock
            {
                Text = permsText,
                FontSize = 10,
                FontStyle = FontStyles.Italic,
                Foreground = Brushes.Gray,
                ToolTip = AvailablePermissionsToolTip(),
            });
            sp.Children.Add(nameStack);

            // ASK THE SAME QUESTION THE LOADER WILL. ModuleHost refuses a module whose MinHostVersion
            // this host cannot satisfy, and until 2026-09-27 the catalog dropped that field entirely, so
            // the pane could not know: it offered agentflow (needs 1.2.0) to every user still on 1.1.x,
            // downloaded ~1 MB of payload, installed it, and the loader then refused it with nothing here
            // to say why. Using ModuleHostRequirement rather than comparing versions locally means the
            // pane and the loader cannot drift into disagreeing about the same module.
            string requirement;
            bool runnable = Plugins.ModuleHostRequirement.IsSatisfied(
                System.Windows.Forms.Application.ProductVersion, module.MinHostVersion, out requirement);

            var install = new Button { Content = "Install", Width = 90, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
            // Held while Update all runs as well: an install asks for a restart of its own, halfway through the run. And while
            // this pane still downloads the same module (N-audit-1201-F-C04): a redraw drew it enabled for a second attempt.
            install.IsEnabled = runnable && !_updatingAll && !_publishing.Contains(module.Id);
            if (_publishing.Contains(module.Id)) install.ToolTip = DownloadingNote;
            // The Install button asks no question, so its press is the click: the removal revision is read there (round 4).
            install.Click += async delegate { await InstallModuleAsync(module, install, RemovalRevisionNow(module.Id), false); };
            sp.Children.Add(install);
            if (!runnable)
            {
                // The reason, not just a greyed button: "needs host 1.2.0 or newer (this host is 1.1.4)"
                // tells the user the action to take. A disabled control with no explanation reads as a bug.
                sp.Children.Add(new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(requirement)
                        ? "This module needs a newer version of the app."
                        : "Needs a newer app: " + requirement,
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = Brushes.Gray,
                    Margin = new Thickness(0, 4, 0, 0)
                });
            }

            row.Child = sp;
            return row;
        }

        /// <summary>The install flow, with <paramref name="reviewedRemoval"/> the removal revision read at the press, before any
        /// question (see UpdateModuleAsync, N-audit-1201-F-C04 rounds 3 and 4): a reinstall's publication, and a new module's
        /// placement, cancel a pending uninstall only when it is that one. <paramref name="replacing"/>: a failed row's
        /// Reinstall, whose press saw the install folder; its placement needs something to replace (round 5).</summary>
        private async Task InstallModuleAsync(CatalogModule module, Button install, string reviewedRemoval, bool replacing)
        {
            if (module == null) return;
            // See UpdateModuleAsync (N-audit-1201-F-C04): one attempt per folder, a stale button's press refused.
            if (_publishing.Contains(module.Id))
            {
                _status.Text = (module.Name ?? module.Id) + " is already downloading.";
                return;
            }
            install.IsEnabled = false;
            _status.Text = "Downloading " + module.Name + "…";
            // See UpdateModuleAsync: the attempt's own staging folder, deleted by the catches.
            string stagedHere = null;
            int drawsAtPress = _draws;
            bool redraw = false;
            _publishing.Add(module.Id);
            _downloadsInFlight++;
            try
            {
                if (_netCts == null) _netCts = new CancellationTokenSource();
                // Through the seams the update path takes (N-audit-1106-031): the verified download, the staging root,
                // the update marker and the removal marker. Live() is the very calls this method made directly, so
                // nothing changes for a user; --wpf-options-selftest can now press Install and Reinstall against fakes,
                // where before only an order regex covered this flow. IsUp, not IsLoaded, here and in the catches, for
                // the same reason: a pane built headless is never Loaded, and IsUp is IsLoaded when shipped.
                byte[] bytes = await _seams.DownloadVerified(module, _netCts.Token);
                if (!IsUp) return;

                string installDir = SafeModuleDir(module.Id);

                // A REINSTALL NEVER DELETES IN PLACE. This used to open with
                // Directory.Delete(installDir, true), and the Reinstall button is offered only for a
                // module that is already on disk and FAILED to load -- which is exactly when this
                // process may still hold its assembly. ModuleHost.LoadFrom calls
                // alc.LoadFromAssemblyPath BEFORE it records the failure, and AssemblyLoadContext.Unload
                // is a request rather than a synchronous unload: a module whose Init left a timer, a
                // thread or a host subscription behind keeps its DLL memory-mapped for the process
                // lifetime. The recursive delete would then remove deps.json, assets and the contracts
                // DLL, hit the locked file, throw, and leave a half-deleted folder with no rollback.
                //
                // The neighbouring paths already know this. UpdateModuleAsync stages and swaps on the
                // next launch (its own doc says the payload "cannot be written over the install folder
                // from here"), and UninstallModule defers deletion for the same reason. So does this
                // now, through the same machinery, which also gives it PendingModuleUpdates' move-aside
                // rollback for free.
                if (Directory.Exists(installDir))
                {
                    stagedHere = DesktopAICompanion.Plugins.PendingModuleUpdates.PrepareAttemptDirectory(module.Id, _seams.StagingRoot);
                    using (var zipStream = new MemoryStream(bytes))
                        await ZipFile.ExtractToDirectoryAsync(zipStream, stagedHere, true, _netCts.Token);
                    Program.TryRequestRestartAfterSave(
                        delegate
                        {
                            // The next launch swaps the staged copy in; partial progress as the update's (round 3).
                            string partial = Publish(module.Id, stagedHere, reviewedRemoval);
                            stagedHere = null;   // published: the next launch owns it now
                            if (partial == null) return true;
                            _status.Text = module.Name + " is staged to reinstall, but " + partial;
                            return false;
                        },
                        delegate
                        {
                            _status.Text = module.Name + " is ready to reinstall. Your settings are kept.";
                            RestartToApply();
                        });
                    // Restart declined: the row is drawn again (in the finally, once this folder is free), and says the
                    // reinstall is staged with its Reinstall held (N-audit-1201-F-V01), the update row's protection: a second
                    // press downloaded again and replaced the payload this one had published.
                    redraw = true;
                    return;
                }

                // A genuinely NEW module: nothing is loaded, nothing is locked -- and it is still NOT
                // unpacked in place (F367). ExtractToDirectoryAsync honours the token between entries, so a
                // cancel mid-unpack (the Check button, or leaving the pane or closing Settings, which
                // cancels through Unloaded) left whatever entries had landed under modules/<id>. The pane
                // then listed the module as "installed — restart to activate", DiffNew dropped the id from
                // the install list so Install could not simply be pressed again, and the next launch's
                // loader reported a folder with no DLL as "failed to load". So it unpacks into the same
                // staging folder an update uses and is MOVED into place once whole: both roots sit under
                // AppContext.BaseDirectory, so the move is one same-volume rename and modules/<id> is
                // there whole or not at all. A process killed mid-unpack strands only a staging folder,
                // beside modules/ where the loader never looks, and PrepareStagingDirectory replaces it
                // on the next attempt.
                stagedHere = DesktopAICompanion.Plugins.PendingModuleUpdates.PrepareAttemptDirectory(module.Id, _seams.StagingRoot);
                // Awaited: see the update path. A synchronous unpack of a 31 MB module froze the window.
                using (var zipStream = new MemoryStream(bytes))
                    await ZipFile.ExtractToDirectoryAsync(zipStream, stagedHere, true, _netCts.Token);
                Directory.CreateDirectory(ModulesRoot());
                // A removal of this id that never finished (its data folder was locked, say) would otherwise
                // delete the module just installed on the next launch (F352), so placing it cancels that removal.
                //
                // ONLY THE REMOVAL THE PRESS REVIEWED (round 4, the review's third point). This branch is a reinstall's too
                // when the install folder went during the download, which is what an uninstall does whose cleanup still waits,
                // and it moved the module into place and then forgot EVERY line of the folder, whatever its operation: an
                // uninstall confirmed after the press was cancelled unseen. Now the move and the cancel are one step under the
                // removal marker's lease, as a publication's are (PendingModuleRemovals.PublishUnlessRemovedSince): a line other
                // than the reviewed one refuses before anything is placed (RemovalConfirmedSinceException, the catch below
                // discards this attempt's copy), and a marker that cannot be read refuses too.
                //
                // Round 5: a reinstall with no folder and no reviewed uninstall left waiting places nothing (a later uninstall
                // may have finished: NothingToReinstallException), and the cancel is written BEFORE the move, so one that
                // fails places nothing either (UninstallNotCancelledException). The module is never left in place under an
                // uninstall whose receipt would refuse it at the next start.
                _seams.InstallUnlessRemovedSince(module.Id, reviewedRemoval, replacing, delegate
                {
                    Directory.Move(stagedHere, installDir);
                    stagedHere = null;   // it is the install folder now
                });
                if (_seams.SupersedeUpdateNotice != null) _seams.SupersedeUpdateNotice(module.Id);   // N-audit-1201-F-V02

                _status.Text = module.Name + " installed.";
                Reload();
                RenderAvailable(DiffNew());
                // The restart is asked for only when the folder just written holds a module DLL the loader will
                // find (RA-248, RA-249): a payload that unpacked to nothing loadable gets no restart that would
                // apply nothing, and the status says what was missing.
                bool installLoadable = Program.TryRequestRestartAfterSave(
                    delegate { return DesktopAICompanion.Plugins.ModuleHost.FindModuleDll(installDir) != null; },
                    RestartToApply);
                if (!installLoadable)
                    _status.Text = module.Name + " was unpacked, but the payload holds no module DLL the loader would find, so it will not be activated at the next start.";
            }
            // Said out loud. A silent swallow here meant that pressing "Check for modules online"
            // mid-extract (which cancels this token) left the status line reading "Checking for modules
            // online" over a folder that had been emptied. The staged folder is removed whether or not the
            // pane is still loaded, since the Unloaded cancel is one of the two ways here (F366, F367).
            catch (OperationCanceledException)
            {
                DiscardStaged(stagedHere);
                if (IsUp) _status.Text = "Stopped installing " + module.Name + "; nothing was left behind.";
            }
            // A reinstall's publication, or a new module's placement (round 4), refused over an uninstall confirmed since its
            // press (round 3), as an update's is.
            catch (DesktopAICompanion.Plugins.PendingModuleRemovals.RemovalConfirmedSinceException)
            {
                DiscardStaged(stagedHere);
                redraw = true;
                if (IsUp) _status.Text = UninstallWinsText(module);
            }
            // Round 5, the review's first point: a reinstall that found nothing to replace.
            catch (DesktopAICompanion.Plugins.PendingModuleRemovals.NothingToReinstallException)
            {
                DiscardStaged(stagedHere);
                redraw = true;
                // Looked at now, not taken from the check before the unpack (round 6).
                if (IsUp) _status.Text = NothingToReinstallText(module, Directory.Exists(SafeModuleDir(module.Id)));
            }
            // Round 5, the review's second point: the cancel comes first, so a cancel that failed placed nothing.
            catch (DesktopAICompanion.Plugins.PendingModuleRemovals.UninstallNotCancelledException ex)
            {
                DiscardStaged(stagedHere);
                redraw = true;
                if (IsUp)
                    _status.Text = "Didn't install " + (module.Name ?? module.Id) + ": " +
                        DesktopAICompanion.Plugins.PendingModuleRemovals.UninstallNotCancelledException.Words(
                            PaneText.Short(ex.InnerException != null ? ex.InnerException.Message : ex.Message)) +
                        " Install it again after the restart if you want it.";
            }
            catch (DesktopAICompanion.Plugins.PendingModuleRemovals.UninstallNotRestoredException ex)
            {
                DiscardStaged(stagedHere);
                redraw = true;
                if (IsUp)
                    _status.Text = "Couldn't install " + (module.Name ?? module.Id) + ": " +
                        DesktopAICompanion.Plugins.PendingModuleRemovals.UninstallNotRestoredException.Words(
                            PaneText.Short(ex.Placing), PaneText.Short(ex.Restoring));
            }
            catch (Exception ex)
            {
                DiscardStaged(stagedHere);
                if (IsUp) _status.Text = "Couldn't install " + module.Name + ": " + PaneText.Short(ex.Message);
            }
            finally
            {
                _downloadsInFlight--;
                // Free before the rows are drawn again (N-audit-1201-F-C04): drawn while this ran, they held its buttons.
                _publishing.Remove(module.Id);
                if (IsUp && (redraw || _draws != drawsAtPress))
                {
                    // CAUGHT HERE, as Update all's redraw is (N-modules-install-redraw-unguarded-01): nothing above an async
                    // click handler catches, so a modules folder that passed Directory.Exists and then refused its listing ended
                    // the app through LastChance, after the install was placed or the reinstall published. Reload catches its own
                    // listing; DiffNew's did not. Exception, not IOException: a denied listing throws UnauthorizedAccessException.
                    try
                    {
                        Reload();
                        _seams.BeforeInstallRedrawListing?.Invoke();
                        RenderAvailable(DiffNew());
                    }
                    catch (Exception ex)
                    {
                        _status.Text = (_status.Text ?? "") + (string.IsNullOrEmpty(_status.Text) ? "" : " ") + "Couldn't list the modules again: " + PaneText.Short(ex.Message);
                    }
                }
                else if (IsUp) install.IsEnabled = true;
            }
        }

        private string SafeModuleDir(string id)
        {
            if (!SecureDownload.IsSafeId(id)) throw new InvalidDataException("Unsafe module id.");
            string root = Path.GetFullPath(ModulesRoot())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
            string directory = Path.GetFullPath(Path.Combine(root, id));
            if (!directory.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Module path escapes the modules folder.");
            return directory;
        }

        // Modules only load at startup (S6 phase 1 -- no hot-load), so any install/uninstall needs a real
        // restart to take effect. Reuses the dormant Program.RequestRestart/CompleteInstanceLifecycle chain
        // (release the instance lease -> relaunch DesktopAICompanion.exe) and asks the relaunch to reopen Settings
        // back on this pane via --reopen-options=Modules.
        private void RestartToApply()
        {
            RestartToApply(1);
        }

        /// <summary>The restart question for <paramref name="changes"/> staged changes. Update all asks it ONCE
        /// for every module it staged, in the plural when there are several; every other site asks for one.</summary>
        private void RestartToApply(int changes)
        {
            bool several = changes > 1;
            if (!_seams.AskYesNo(
                    several
                        ? "DesktopAICompanion needs to restart to apply these updates. Restart now?"
                        : "DesktopAICompanion needs to restart to apply this change. Restart now?",
                    "Restart required",
                    MessageBoxImage.Question))
            {
                _status.Text += several ? " Restart when you're ready to apply them." : " Restart when you're ready to apply it.";
                return;
            }
            Program.RequestRestart("Modules");
            Window ownerWindow = Window.GetWindow(this);
            if (ownerWindow != null) ownerWindow.Close();
            System.Windows.Forms.Application.Exit();
        }
    }

    /// <summary>
    /// What the Modules pane reaches beyond its own window for on the update path, gathered so
    /// --wpf-options-selftest can press its Update and Update all buttons against fakes: the folder it lists
    /// modules from, the staging root and the pending-update marker an update writes, whether an update is
    /// staged or an uninstall pending, the live module infos, the catalog's verified download, the yes/no
    /// questions it puts to the user, and whether a pane built headless (never Loaded) still counts as up.
    /// <see cref="Live"/> is the shipped wiring, the very calls the pane made directly before 2026-10-02, and
    /// nothing but that self-test builds another. Install and Reinstall joined on 2026-11-07 (N-audit-1106-031:
    /// before, only an order regex covered them). Uninstall joined on 2026-12-04 (N-audit-1201-F-C04): its question goes
    /// through AskYesNo and its marker through MarkForRemoval, so a self-test can press it and decline the restart. The
    /// check-now fetch and the clipboard joined on 2026-10-06
    /// (feature/catalog-insight), so the problem panel's Try again and Copy details can be pressed there too.
    /// </summary>
    internal sealed class ModulesPaneSeams
    {
        internal string ModulesRoot;
        internal string StagingRoot;
        /// <summary>Hand an attempt's unpacked payload (its own staging folder, PendingModuleUpdates.PrepareAttemptDirectory) to
        /// the next launch as the update of a folder, under the update marker's lease (N-audit-1201-F-C04). It replaced the
        /// MarkForUpdate seam, which marked a payload every attempt had unpacked into one shared folder. Shipped:
        /// PendingModuleUpdates.PublishStaged, which also forgets a pending removal of the folder (F352).</summary>
        /// <remarks>Round 3: the third argument is the uninstall revision the press reviewed (<see cref="RemovalRevisionOf"/>), and
        /// the publication cancels a pending uninstall only when it is that one (PendingModuleRemovals.PublishUnlessRemovedSince).</remarks>
        internal Action<string, string, string> PublishStaged;
        /// <summary>The revision of the uninstall waiting for a folder, null when none waits (round 3): the marker line, which
        /// every confirmation writes with an operation of its own. Shipped: PendingModuleRemovals.RevisionOf.</summary>
        internal Func<string, string> RemovalRevisionOf;
        /// <summary>Let go of what this start said about a folder's last update, once a new one is handed over
        /// (N-audit-1201-F-V02). Shipped: the running host's record. Null in a probe that sets none.</summary>
        internal Action<string> SupersedeUpdateNotice;
        /// <summary>The permissions the loader admitted the module in a folder with, or null when none was loaded from it
        /// (N-audit-1201-F-C01): every update question's baseline. Shipped: the loader's admission snapshot.</summary>
        internal Func<string, ModulePermissions?> AdmittedPermissionsOf;
        /// <summary>An uninstall for the next start: the folder and the id the loader admitted its module under ("" when none
        /// was loaded), in one write of the removal marker (N-audit-1106-241). Shipped: PendingModuleRemovals'.</summary>
        internal Action<string, string> MarkForRemoval;
        /// <summary>Why an update or reinstall staged for a folder was not applied at this start (N-audit-1201-F-V02), by
        /// folder: the running host's record, shipped. Null in a probe that sets none: no swap failed.</summary>
        internal Func<IReadOnlyDictionary<string, string>> UpdateNotices;
        internal Func<string, bool> IsStaged;
        internal Func<string, bool> IsBeingRemoved;
        internal Func<string, ModuleInfo> LoadedInfo;
        /// <summary>The id the loader admitted the module in a folder under (round 3, point 3b); null when none loaded.</summary>
        internal Func<string, string> AdmittedIdOf;
        internal Func<CatalogModule, CancellationToken, Task<byte[]>> DownloadVerified;
        /// <summary>A new module's placement, cancelling the pending uninstall the press reviewed (F352), as one step under the
        /// removal marker's lease (round 4): the folder, the revision the press read (<see cref="RemovalRevisionOf"/>), whether
        /// it is a failed row's Reinstall (round 5: it needs something to replace), and the move that places the module.
        /// Refuses before the move over any other line, and cancels before the move (round 5). It replaced the UnmarkRemoval
        /// seam (Install's own call since N-audit-1106-031), which forgot every line of the folder after the move. Shipped:
        /// PendingModuleRemovals.InstallUnlessRemovedSince over the data folder's marker.</summary>
        internal Action<string, string, bool, Action> InstallUnlessRemovedSince;
        internal Func<string, string, MessageBoxImage, bool> AskYesNo;
        internal bool CountsAsLoaded;
        /// <summary>The Check button's (and the problem panel's Try again) check-now fetch (feature/catalog-insight).</summary>
        internal Func<CancellationToken, Task<RemoteCatalog>> RefreshCatalog;
        /// <summary>Where the problem panel's Copy details puts its text: the clipboard, shipped.</summary>
        internal Action<string> CopyText;
        /// <summary>Whether the user allows a module the shared Claude Code sign-in, and recording an Allow or a Revoke
        /// (host 1.8.0): the host's grants file, shipped. Null in a probe that sets neither, which then shows no sign-in row.
        /// The answer has three values, the record's own (ModulesPaneControl.SignInGrantAnswer): true allowed, false not
        /// allowed, null the record could not be read just now or is damaged, which is no answer either way.</summary>
        internal Func<string, bool?> SignInGranted;
        internal Func<string, bool, bool> SetSignInGrant;
        /// <summary>Why a module on disk did not load, or null (2026-11-02, so a Reinstall row can be laid out under
        /// --wpf-options-selftest): the running host's failures, shipped. Null in a probe that sets none: no module failed.</summary>
        internal Func<string, DesktopAICompanion.Plugins.ModuleLoadFailure> LoadFailure;
        internal Func<IReadOnlyDictionary<string, string>> RemovalNotices;
        /// <summary>--wpf-options-selftest's seam (N-modules-install-redraw-unguarded-01, round 2): runs after an Install's or a
        /// Reinstall's last Reload, whose own listings (the list and Update all's offers) have then succeeded, and before the
        /// last listing, DiffNew's, where the self-test refuses the listing so that one alone fails. Null in the app.</summary>
        internal Action BeforeInstallRedrawListing;
        /// <summary>Whether the .NET runtime folder this process loaded from is gone (N-host-module-update-runtime-01): the
        /// folder of the core library, shipped. Null in a probe that sets none: the runtime is where it was.</summary>
        internal Func<bool> RuntimeFolderGone;

        internal static ModulesPaneSeams Live()
        {
            return new ModulesPaneSeams
            {
                RuntimeFolderGone = delegate
                {
                    string folder = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
                    return !string.IsNullOrEmpty(folder) && !Directory.Exists(folder);
                },
                ModulesRoot = Path.Combine(AppContext.BaseDirectory, "modules"),
                StagingRoot = DesktopAICompanion.Plugins.PendingModuleUpdates.DefaultStagingRoot,
                PublishStaged = DesktopAICompanion.Plugins.PendingModuleUpdates.PublishStaged,
                RemovalRevisionOf = DesktopAICompanion.Plugins.PendingModuleRemovals.RevisionOf,
                MarkForRemoval = DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemovalWithIdentity,
                UpdateNotices = () => Program.Mainthread?.ModuleUpdateNotices,
                SupersedeUpdateNotice = folder => Program.Mainthread?.SupersedeModuleUpdateNotice(folder),
                AdmittedPermissionsOf = ModulesPaneControl.LiveAdmittedPermissions,
                IsStaged = DesktopAICompanion.Plugins.PendingModuleUpdates.IsStaged,
                IsBeingRemoved = DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked,
                InstallUnlessRemovedSince = DesktopAICompanion.Plugins.PendingModuleRemovals.InstallUnlessRemovedSince,
                LoadedInfo = ModulesPaneControl.LiveLoadedInfo,
                AdmittedIdOf = ModulesPaneControl.LiveAdmittedId,
                DownloadVerified = delegate (CatalogModule m, CancellationToken t)
                {
                    // The host's own Install or Update: the proxy sign-in may go with it (N-audit-1106-387).
                    return RemoteCatalogClient.DownloadVerifiedAsync(m.Url, m.Sha256, RemoteCatalogClient.MaximumModuleBytes,
                        proxySignIn: true, cancellationToken: t);
                },
                AskYesNo = delegate (string text, string caption, MessageBoxImage icon)
                {
                    return MessageBox.Show(text, caption, MessageBoxButton.YesNo, icon) == MessageBoxResult.Yes;
                },
                CountsAsLoaded = false,
                // Pressing Check is an explicit "check NOW": the shared copy is dropped and REFILLED (F286).
                RefreshCatalog = delegate (CancellationToken token)
                {
                    return RemoteCatalogClient.RefreshSharedAsync(proxySignIn: true, cancellationToken: token);
                },
                CopyText = Clipboard.SetText,
                SignInGranted = delegate (string id)
                {
                    return ModulesPaneControl.SignInGrantAnswer(DesktopAICompanion.Plugins.HostCredentialStore.DefaultDirectory, id);
                },
                SetSignInGrant = delegate (string id, bool allowed)
                {
                    return DesktopAICompanion.Plugins.HostCredentialStore.SetGrant(DesktopAICompanion.Plugins.HostCredentialStore.DefaultDirectory,
                        id, allowed, ModulesPaneControl.LogGrant);
                },
                LoadFailure = ModulesPaneControl.LiveLoadFailure,
                RemovalNotices = () => Program.Mainthread?.ModuleRemovalNotices,
            };
        }
    }
}
