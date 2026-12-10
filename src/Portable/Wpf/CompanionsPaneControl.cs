using System;
using Screen = System.Windows.Forms.Screen;
using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;   // Thumb.DragStarted/DragCompleted (size-slider write coalescing)
using System.Windows.Documents;   // Run, Hyperlink (inline clickable size)
using System.Windows.Input;       // Cursors
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DesktopAICompanion.Options;   // CompanionsController, CompanionRow, ICompanionRuntime

namespace DesktopAICompanion.Wpf
{
    /// <summary>
    /// Host-built Pets gallery for the WPF settings window (S5b-2c): a card per installed pet (thumbnail +
    /// name + Use/Add/Remove + an Active marker), backed by the base <see cref="CompanionsController"/>. A footer
    /// "Check for new companions" button (S5b-2c4) fetches the online catalog, diffs it against the locally present
    /// pets, and offers any new ones as download cards — the same HTTPS-trusted, SHA-256-verified path the
    /// classic Options window used, reused here through <see cref="RemoteCatalogClient"/>. Use/Add apply
    /// immediately through the runtime, so this pane has no separate Apply button.
    /// </summary>
    internal sealed class CompanionsPaneControl : ContentControl, IBusyPane
    {
        /// <summary>Downloads in flight (FetchPetAsync). Read by the shell through <see cref="IBusyPane"/>, so
        /// a redirect by title is refused while one runs instead of cancelling it with the pane (RA-328).</summary>
        private int _downloadsInFlight;
        public bool IsBusy { get { return _downloadsInFlight > 0; } }

        private readonly CompanionsController _pets;
        private readonly WrapPanel _grid = new WrapPanel { Margin = new Thickness(4) };
        private readonly TextBlock _availableHeader = new TextBlock
        {
            Text = "Available to download",
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(6, 10, 0, 2),
            Visibility = Visibility.Collapsed,
        };
        private readonly WrapPanel _availableGrid = new WrapPanel { Margin = new Thickness(4), Visibility = Visibility.Collapsed };
        // A third list, because "available to download" is diffed by ID and so can never surface a pet whose
        // CONTENT changed. Placed above it: an update to something you already use matters more than a pet you
        // have never seen.
        private readonly TextBlock _updatesHeader = new TextBlock
        {
            Text = "Updates available",
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(6, 10, 0, 2),
            Visibility = Visibility.Collapsed,
        };
        private readonly WrapPanel _updatesGrid = new WrapPanel { Margin = new Thickness(4), Visibility = Visibility.Collapsed };
        private readonly Button _checkButton = new Button
        {
            // Says "and updates" because it finds both. The pane now also refreshes when it opens, so this
            // button is no longer the only way to reach either -- it is the "check again right now" for
            // someone who has just published something and does not want to wait for the weekly pass.
            Content = "Check for companions and updates",
            Padding = new Thickness(10, 3, 10, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(6, 0, 0, 4),
        };
        private readonly Button _importButton = new Button
        {
            Content = "Import Shimeji skin…",
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(8, 0, 0, 4),
        };
        private readonly TextBlock _status = new TextBlock { Margin = new Thickness(6, 4, 0, 6), Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap };

        // The most recent successful catalog fetch, so a download can re-diff locally without re-fetching.
        private RemoteCatalog _lastCatalog;
        private CancellationTokenSource _netCts;
        internal System.Net.Http.HttpMessageHandler AssetTransportForSelfTest { get; set; }

        private readonly Func<Screen[]> _screens;
        internal Func<string, bool, bool> SavePetSound { get; set; } =
            (id, enabled) => Program.Mainthread != null && Program.Mainthread.SetPetSound(id, enabled);
        internal Func<string, int, bool> SavePetSize { get; set; } =
            (id, percent) => Program.Mainthread != null && Program.Mainthread.SetPetScalePercent(id, percent);
        internal Func<LocalData> ReadSettings { get; set; } = () => Program.MyData;

        public CompanionsPaneControl() : this(() => Screen.AllScreens) { }

        internal CompanionsPaneControl(Func<Screen[]> screens)
        {
            _screens = screens;
            _pets = new CompanionsController(Program.Mainthread as ICompanionRuntime);

            var root = new DockPanel { LastChildFill = true };

            var header = new StackPanel { Margin = new Thickness(4) };
            header.Children.Add(new TextBlock { Text = "Companions", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) });
            header.Children.Add(new TextBlock { Text = "Pick a look for your companion. “Use” replaces the current companion; “Add” spawns one alongside.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.Gray });
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var footer = new StackPanel { Margin = new Thickness(0, 0, 0, 2) };
            var footerButtons = new StackPanel { Orientation = Orientation.Horizontal };
            footerButtons.Children.Add(_checkButton);
            footerButtons.Children.Add(_importButton);
            footer.Children.Add(footerButtons);
            footer.Children.Add(_status);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            var scrollContent = new StackPanel();
            scrollContent.Children.Add(_grid);
            scrollContent.Children.Add(_updatesHeader);
            scrollContent.Children.Add(_updatesGrid);
            scrollContent.Children.Add(_availableHeader);
            scrollContent.Children.Add(_availableGrid);
            root.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = scrollContent });
            Content = root;

            _checkButton.Click += CheckButton_Click;
            _importButton.Click += ImportShimeji_Click;
            Unloaded += delegate { try { if (_netCts != null) { _netCts.Cancel(); _netCts.Dispose(); _netCts = null; } } catch { } };
            // N-companions-module-uninstall-update-card-01 (catfu-1208): a companion removed outside this pane (a module's
            // UninstallType, Companion Studio) reaches it only through CompanionCatalog.Forget, so while the pane is loaded
            // every Forget prunes the Updates cards whose writable file is gone. The event is static and this control is
            // rebuilt on every pane selection, so the handler is taken off again on Unloaded.
            Loaded += delegate { CompanionCatalog.Forgotten -= PruneAfterForget; CompanionCatalog.Forgotten += PruneAfterForget; };
            Unloaded += delegate { CompanionCatalog.Forgotten -= PruneAfterForget; };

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
        /// Fetch the catalog when the pane opens, so new pets and updates are already listed.
        ///
        /// This control is rebuilt on every pane selection, so the constructor IS "on open" and _lastCatalog
        /// is always null here -- which is why nothing could appear until the button was pressed. The diff
        /// runs OFF the UI thread: DiffStale hashes every installed catalog pet, which was tolerable behind a
        /// deliberate button press and is not something to pay on every open. Fire-and-forget and
        /// failure-silent: offline should look exactly like it did before, not like an error.
        /// </summary>
        private async void RefreshCatalogOnOpen()
        {
            try
            {
                if (_netCts == null) _netCts = new CancellationTokenSource();
                CancellationToken token = _netCts.Token;
                RemoteCatalog catalog = await RemoteCatalogClient.FetchSharedAsync(token).ConfigureAwait(true);
                if (token.IsCancellationRequested || !IsLoaded) return;
                List<StalePet> stale = await Task
                    .Run(delegate { return DiffStale(catalog); }, token)
                    .ConfigureAwait(true);
                if (token.IsCancellationRequested || !IsLoaded) return;
                _lastCatalog = catalog;
                // Says it landed; see the Modules pane for why an invisible fetch was the problem.
                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.info,
                    "[module] companions pane: catalog in hand on open");
                RenderAvailable(DiffNew());
                RenderUpdates(stale);
                // A refused companion entry is said even here, where a failed fetch stays silent: the catalog
                // WAS read, and without the note its companion is simply missing (feature/catalog-insight).
                string refused = RefusedNote(catalog);
                if (refused.Length > 0) _status.Text = refused;
            }
            catch { }
        }

        /// <summary>The note naming the companion entries <paramref name="catalog"/> refused, or "".</summary>
        private static string RefusedNote(RemoteCatalog catalog)
        {
            if (catalog == null) return "";
            return CatalogText.Refused(catalog.RefusedOf(CatalogRejection.Companion), catalog.ReadAt,
                CheckButtonText, 3);
        }

        private const string CheckButtonText = "Check for companions and updates";

        /// <summary>
        /// Swap any on-screen copies of this pet onto the definition just written, and describe what
        /// happened in a clause the caller appends to its status line.
        ///
        /// The active pet is a restart rather than a swap, for the reason set out on ReloadPetType: it is staged
        /// once, at launch, and swapping it in place would tear the whole desktop down. Offered, never forced --
        /// the user may have a desktop full of pets they would rather keep. Since 1.5.1 the restart really does
        /// show the change (BACKLOG N-stale-pet-xml-01: the launch used to run a copy saved in settings.json and
        /// never read the file this pane had just written), and copies of it added by id are swapped now.
        /// </summary>
        private string ReloadOnScreen(string id, string display)
        {
            try
            {
                if (Program.Mainthread == null) return "";
                int reloaded;
                string reloadError;
                StartUp.CompanionReloadOutcome outcome = Program.Mainthread.ReloadPetType(id, out reloaded, out reloadError);
                switch (outcome)
                {
                    case StartUp.CompanionReloadOutcome.Reloaded:
                        return reloaded == 1
                            ? " The one on screen was reloaded."
                            : " The " + reloaded + " on screen were reloaded.";
                    case StartUp.CompanionReloadOutcome.NeedsRestart:
                        // Copies added by id were swapped already; the default companion itself waits for the
                        // restart. Before 1.5.1 that case answered Reloaded and said "The one on screen was
                        // reloaded." while the default kept the old definition.
                        if (reloaded > 0)
                            return (reloaded == 1
                                       ? " The copy you added was reloaded;"
                                       : " The " + reloaded + " copies you added were reloaded;") +
                                   " restart to see the change on your default companion.";
                        return " Restart to see the change (this is your default companion).";
                    case StartUp.CompanionReloadOutcome.Deferred:
                        return string.IsNullOrEmpty(reloadError)
                            ? " Companions on screen keep the old version until they respawn."
                            : " Companions on screen keep the old version for now: " + PaneText.Short(reloadError);
                    default:
                        return "";
                }
            }
            catch (Exception ex)
            {
                // A failed reload must never turn a SUCCESSFUL download into an error: the file is written,
                // the pet is updated on disk, and the worst case is that it takes effect on the next spawn.
                return " Companions on screen keep the old version for now: " + PaneText.Short(ex.Message);
            }
        }

        // StaleFromIds was removed 2026-09-17. It mapped ids back to catalog entries, which was only
        // needed because the off-thread diff returned ids and threw its classifications away --
        // leaving each card to hash the pet again, on the UI thread. DiffStale now returns both.

        private void Reload()
        {
            _grid.Children.Clear();
            try
            {
                _pets.Load();
                Dictionary<string, int> mix = BuildMixDict();
                foreach (CompanionRow row in _pets.State.Installed)
                    _grid.Children.Add(BuildCard(row, mix));
                // A first download that did not finish has no card of its own (its main file was never written), so it is
                // listed here with an action that works without the catalog (Codex's re-review, 2026-11-27).
                foreach (CatalogUnfinished unfinished in CatalogTickInstall.UnfinishedInstalls(AppPaths.LibraryPetsDirectory))
                    _grid.Children.Add(BuildUnfinishedCard(unfinished));
            }
            catch (Exception ex) { _status.Text = "Couldn't list companions: " + ex.Message; }
        }

        /// <summary>A card for a catalog entry the pane lists by itself (design 2.4, amendments A5 and A6): an operation that
        /// did not finish, a damaged or set-aside record, or an uninstall that kept some files (a tombstone). Every action
        /// is local and needs no catalog.</summary>
        private FrameworkElement BuildUnfinishedCard(CatalogUnfinished unfinished)
        {
            string entryId = unfinished.Id;
            var sp = new StackPanel();
            string text, action;
            switch (unfinished.State)
            {
                case CatalogUnfinishedState.Tombstone:
                    // N-catalog-tombstone-edited-main-01 (catfix-1207): an uninstall that kept the main file left the companion
                    // installed, with its own Installed card beside this one, so this card says that instead.
                    text = unfinished.MainKept
                        ? "“" + entryId + "” is still installed: the app removed what it could show it wrote and kept the files it cannot, " +
                          entryId + "\\animations.xml among them, in your companion library."
                        : unfinished.MainUnverified != null
                        ? "“" + entryId + "” may still be installed: the app could not check " + entryId + "\\animations.xml (" + unfinished.MainUnverified +
                          "). The app removed what it could show it wrote and kept the files it cannot in your companion library."
                        : "“" + entryId + "” was uninstalled; some of its files were kept in your companion library.";
                    action = "Clear";
                    break;
                case CatalogUnfinishedState.Damaged:
                    // Round 9 (Codex D's review of c9540453): a reason that is what a look at a file found (it could not be
                    // read, or was gone) is said as that, never as damage the app read.
                    // Round 11 (cat10 R11-4 e): a record that reads whole, in conflict, is said as Uninstall and Cancel say it.
                    text = unfinished.InConflict
                        ? "The record of what the app installed for “" + entryId + "” reads whole, but " + unfinished.Reason +
                          ". The record still shows which files the app wrote, and the app removes none of them while the record is in conflict."
                        : unfinished.StandInName != null
                        ? "The app found no catalog record for “" + entryId + "”. Its folder contains a file named " + unfinished.StandInName + ". The app removes none of its files."
                        : unfinished.NotRead
                        ? "The app cannot tell what it installed for “" + entryId + "” (" + unfinished.Reason + "). The app removes none of its files."
                        : unfinished.RecordAbsent
                        ? "The app found no catalog record for “" + entryId + "” (" + unfinished.Reason + "). The app removes none of its files."
                        : "The record of what the app installed for “" + entryId + "” is damaged (" + unfinished.Reason + "). The app removes none of its files.";
                    action = "Show what stays";
                    break;
                case CatalogUnfinishedState.SetAside:
                    // Round 9: by what was set aside, as Cancel says it; the record only when every copy is the record's. Round 10
                    // (Codex D's review of d937db83): never "damaged", which the copy's name does not show (a record that read
                    // whole, in conflict, is copied by the same name); worded as Cancel's opening.
                    // Round 11 (cat10 R11-3): the card is built from the copies alone, with no record and no operation seen (an
                    // update archives a completed install's record by the same name), so it never says "unfinished download".
                    text = CatalogTickInstall.AllRecordCopies(unfinished.Copies)
                        ? "The app's record for “" + entryId + "” was set aside as " + string.Join(", ", unfinished.Copies.ToArray()) +
                          ". The app cannot tell which files it wrote for “" + entryId + "”, and removes none of them."
                        : "These files were set aside: " + string.Join(", ", unfinished.Copies.ToArray()) +
                          ". The app cannot tell which files it wrote for “" + entryId + "”, and removes none of them.";
                    action = "Show what stays";
                    break;
                case CatalogUnfinishedState.Leftovers:
                    // Nothing but the record family's own temporary files, with no record (N-audit-1201-F-C45, round 2).
                    text = "A write of the app's record for “" + entryId + "” stopped and left temporary files in your companion library.";
                    action = "Remove them";
                    break;
                default:
                    text = "An unfinished " + (unfinished.Reason.Length > 0 ? unfinished.Reason : "download") + " of “" + entryId + "” left files in your companion library.";
                    action = "Remove what it left";
                    break;
            }
            // An update that did not finish left the companion installed, with every row of its committed install in the
            // record, so a removal here would uninstall it unasked (N-audit-1201-F-C36). Its card says that Update tries it
            // again (never that it finishes it: N-catalog-pending-update-completion-copy-01) and offers the installed card's own
            // Uninstall, which looks at the folder again and asks first; CatalogTickInstall.Cancel refuses it as well.
            bool updatePending = unfinished.State == CatalogUnfinishedState.Pending && string.Equals(unfinished.Reason, "update", StringComparison.Ordinal);
            if (updatePending)
            {
                text = "An update of “" + entryId + "” did not finish. Update tries it again; Uninstall removes the companion.";
                action = "Uninstall";
            }
            sp.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
            var remove = new Button { Content = action, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
            // The removal is the card's own: it carries what the card was built from, so a card that outlived it (the
            // install finished, or was removed and made again, meanwhile) removes nothing (N-audit-1201-F-C36, round 2).
            string token = unfinished.Token;
            // A damaged or set-aside record's card removes none of its files, as its text says, so its button only shows what
            // stays (N-audit-1201-F-C36, round 3): never the removal, whose recovery settles a replace and removes the proven
            // files of an operation left pending.
            bool showOnly = unfinished.State == CatalogUnfinishedState.Damaged || unfinished.State == CatalogUnfinishedState.SetAside;
            if (updatePending) remove.Click += delegate { UninstallPet(entryId, entryId); };
            else if (showOnly) remove.Click += delegate { ShowStaying(entryId, token); };
            else remove.Click += delegate { RemoveUnfinished(entryId, token); };
            sp.Children.Add(remove);
            if (unfinished.State == CatalogUnfinishedState.Tombstone)
            {
                var show = new Button { Content = "Show what was kept", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
                // The card's own token, as Clear and Show what stays carry it (N-catalog-kept-card-stale-token-01, catfix-1207).
                show.Click += delegate { ShowKept(entryId, token); };
                sp.Children.Add(show);
            }
            return new Border { BorderBrush = Brushes.OrangeRed, BorderThickness = new Thickness(1), Margin = new Thickness(4), Padding = new Thickness(6), Width = 224, Child = sp };
        }

        /// <summary>What stays of a damaged or set-aside entry, every file with its reason (CatalogTickInstall.StayingFor), read
        /// only: nothing is removed, recovered, written or taken off the screen. <paramref name="token"/> is the card's: an
        /// entry that changed since the card was built is not labelled with what the card said (N-audit-1201-F-C36, round 5);
        /// the pane says so and lists it again as it is.</summary>
        private void ShowStaying(string entryId, string token)
        {
            List<CatalogLeft> staying = CatalogTickInstall.StayingFor(entryId, token, AppPaths.LibraryPetsDirectory);
            if (staying == null)
            {
                Inform("What stays", CatalogTickInstall.ShowStaleText(entryId));
                Reload();
                return;
            }
            Inform("What stays", "The app removes none of these files. They stay in your companion library:\n" + CatalogTickInstall.LeftList(staying));
        }

        /// <summary>What a tombstone kept, for the card that showed <paramref name="token"/> (CatalogTickInstall.KeptFor), read
        /// only. An entry that changed since the card was built (installed again meanwhile) is not listed under the card's
        /// heading; the pane says so and lists it again as it is (N-catalog-kept-card-stale-token-01, catfix-1207).</summary>
        private void ShowKept(string entryId, string token)
        {
            List<CatalogLeft> kept = CatalogTickInstall.KeptFor(entryId, token, AppPaths.LibraryPetsDirectory);
            if (kept == null)
            {
                Inform("Kept files", CatalogTickInstall.ShowStaleText(entryId));
                Reload();
                return;
            }
            Inform("Kept files", "Kept in your companion library for you to remove:\n" + CatalogTickInstall.LeftList(kept));
        }

        /// <summary>Cancel an unfinished operation, or Clear a tombstone, locally and with no catalog: the same rule as an
        /// uninstall (CatalogTickInstall.Cancel), so only files the app can show it wrote are removed and the rest are
        /// listed. A damaged or set-aside record removes nothing and says so; its card stays. <paramref name="token"/> is
        /// the card's (CatalogUnfinished.Token): an entry that changed since the card was built removes nothing.</summary>
        private void RemoveUnfinished(string entryId, string token)
        {
            string library = AppPaths.LibraryPetsDirectory;
            TickInstallOutcome outcome = CatalogTickInstall.Cancel(entryId, token, library, new CatalogSeams { BeforeTypeRemoved = RemoveFromScreen });
            foreach (string removedId in outcome.Removed) CompanionCatalog.Forget(removedId);
            string result = CatalogTickInstall.CancelTextAfterSurvey(entryId, outcome, library);
            string firstLine = result.Split('\n')[0];
            _status.Text = outcome.Error != null ? firstLine : PaneText.Short(firstLine);
            if (outcome.Damaged || outcome.Left.Count > 0 || outcome.RecoveryActions.Count > 0 || outcome.Error != null)
            {
                string details = outcome.RecoveryActions.Count == 0 ? result : CatalogTickInstall.CancelText(entryId, outcome, library);
                Inform("Remove unfinished download", details);
            }
            Reload();
            // An entry removed by Cancel can be downloaded again. Refresh Available from the cached catalog.
            RenderAvailable(DiffNew());
        }

        /// <summary>What an operation did and left, in full (amendment A5): every file with its reason, in a dialog that
        /// scrolls and offers the whole text to the clipboard.</summary>
        internal void Inform(string title, string text, Action<Window> showDialog = null)
        {
            Action<string, string> seam = InformSeam;
            if (seam != null) { seam(title, text); return; }
            Window dialog = BuildLeftDialog(title, text);
            Window owner = Window.GetWindow(this);
            // WPF rejects an owner whose native window has not been created or has already closed.
            if (owner != null && new System.Windows.Interop.WindowInteropHelper(owner).Handle != IntPtr.Zero)
                dialog.Owner = owner;
            if (showDialog == null) dialog.ShowDialog();
            else showDialog(dialog);
        }

        /// <summary>The result dialog (amendment A5): the full text in a read-only box that scrolls, no cap on the list,
        /// "Copy list" putting the whole text on the clipboard, and OK. Built apart from showing it, so the self-test can
        /// look at it.</summary>
        internal static Window BuildLeftDialog(string title, string text)
        {
            var box = new TextBox
            {
                Text = text, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, BorderThickness = new Thickness(0),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            var copy = new Button { Content = "Copy list", MinWidth = 90, Margin = new Thickness(0, 0, 8, 0) };
            copy.Click += delegate { try { Clipboard.SetText(text); } catch (Exception) { } };
            var close = new Button { Content = "OK", MinWidth = 90, IsDefault = true, IsCancel = true };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            buttons.Children.Add(copy);
            buttons.Children.Add(close);
            var dock = new DockPanel { Margin = new Thickness(12) };
            DockPanel.SetDock(buttons, Dock.Bottom);
            dock.Children.Add(buttons);
            dock.Children.Add(box);
            var window = new Window
            {
                Title = title, Content = dock, Width = 640, Height = 420, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            };
            close.Click += delegate { window.Close(); };
            return window;
        }

        // Open Companion Studio straight into its Shimeji import flow. Companion Studio owns the converter; the Pets pane
        // only deep-links to it. The module runs in its own load context, so the host cannot cast to
        // PetStudioModule -- find it by id among the loaded modules and invoke its public OpenForImport() by
        // reflection, which keeps the IModule ABI frozen.
        private void ImportShimeji_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                IReadOnlyList<DesktopAICompanion.Modules.IModule> modules =
                    Program.Mainthread != null ? Program.Mainthread.LoadedModules : null;
                DesktopAICompanion.Modules.IModule petStudio = null;
                if (modules != null)
                    foreach (DesktopAICompanion.Modules.IModule m in modules)
                        if (m != null && m.Info != null &&
                            string.Equals(m.Info.Id, "petstudio", StringComparison.OrdinalIgnoreCase))
                        { petStudio = m; break; }

                if (petStudio == null)
                {
                    _status.Text = "Companion Studio isn't installed. Add it from Options, Modules to import a Shimeji skin.";
                    return;
                }

                var method = petStudio.GetType().GetMethod(
                    "OpenForImport",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (method == null)
                {
                    _status.Text = "This Companion Studio version can't import yet; update it from Options, Modules.";
                    return;
                }
                method.Invoke(petStudio, null);
                _status.Text = "Opening Companion Studio to import a Shimeji skin…";
            }
            catch (Exception ex)
            {
                _status.Text = "Couldn't open the importer: " +
                    (ex.InnerException != null ? ex.InnerException.Message : ex.Message);
            }
        }

        // The live on-screen mix (id -> count). The active/default type's pets are keyed "" (see StartUp.OnScreenMix).
        private static Dictionary<string, int> BuildMixDict()
        {
            var d = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var mix = Program.Mainthread != null ? Program.Mainthread.OnScreenMix() : null;
                if (mix != null)
                    foreach (CompanionCountEntry e in mix)
                    {
                        string id = e.Id ?? "";
                        int c; d.TryGetValue(id, out c); d[id] = c + e.Count;
                    }
            }
            catch { }
            return d;
        }

        /// <summary>
        /// The name a card shows: the companion's display name, with its id in brackets when another card in the pane shows
        /// the same name, ignoring case and surrounding spaces (N-studio-pack-beside-cards-01). An updated pack installs
        /// beside its earlier copy under other ids, and both main cards read the same name; the id is what Companion
        /// Studio's earlier-copy note names, and the member blocks under a card are headed the same way
        /// (<see cref="PackMemberHeading"/>). The built-in card has no id and keeps its name. Pure.
        /// </summary>
        internal static string CardName(CompanionRow row, IEnumerable<CompanionRow> shown)
        {
            if (row == null) return "";
            string name = row.DisplayName ?? row.Id ?? "";
            if (row.IsBuiltIn || string.IsNullOrEmpty(row.Id) || shown == null) return name;
            foreach (CompanionRow other in shown)
            {
                if (other == null || ReferenceEquals(other, row) || string.Equals(other.Id, row.Id, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals((other.DisplayName ?? other.Id ?? "").Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))
                    return name + " (" + row.Id + ")";
            }
            return name;
        }

        private FrameworkElement BuildCard(CompanionRow row, Dictionary<string, int> mix)
        {
            string addId = row.IsBuiltIn ? CompanionCatalog.BuiltInPetId : (row.Id ?? "");
            int onScreen = 0, c;
            if (mix.TryGetValue(addId, out c)) onScreen += c;
            int defaultCount = 0;                      // the active type's pets are keyed "" in the mix
            if (row.IsActive && mix.TryGetValue("", out c)) defaultCount = c;
            onScreen += defaultCount;

            var card = new Border { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Margin = new Thickness(4), Padding = new Thickness(6), Width = 224 };
            var sp = new StackPanel();

            var top = new StackPanel { Orientation = Orientation.Horizontal };
            ImageSource img = LoadThumb(addId);
            if (img == null && row.IsBuiltIn) img = LoadAppIconCached();   // the default eSheep isn't in the thumbnail zip
            if (img != null) top.Children.Add(new Image { Source = img, Width = 32, Height = 32, Margin = new Thickness(0, 0, 6, 0) });
            var nameStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            string cardName = CardName(row, _pets.State != null ? _pets.State.Installed : null);
            nameStack.Children.Add(new TextBlock { Text = cardName, ToolTip = cardName, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            if (onScreen > 0)
                nameStack.Children.Add(new TextBlock { Text = (row.IsActive ? "active · " : "") + "on screen: " + onScreen, FontSize = 11, Foreground = Brushes.ForestGreen });
            top.Children.Add(nameStack);
            sp.Children.Add(top);

            var btns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            // The controller's REASON on failure, not a guess (RA-310). UsePet fails on TryReadPetXml's real
            // error (a pet whose XML no longer loads) as well as on the apply, and AddPet on the cap or the
            // load; "Couldn't apply that companion." and "max companions reached?" told the user neither and
            // sent them looking for a cap that was not the problem. OpResult.Message was written on every
            // path and read by nothing until here.
            if (!row.IsActive)
            {
                var use = new Button { Content = "Use", Width = 48, Margin = new Thickness(0, 0, 5, 0) };
                use.Click += delegate
                {
                    LocalData data = Program.MyData;
                    int attemptsBefore = data != null ? data.SaveAttempts : 0;
                    OpResult r = _pets.UsePet(addId);
                    _status.Text = r.Ok ? (row.DisplayName + " is now your companion.")
                        : WithSaveRefusal("Couldn't apply that companion: " + PaneText.Short(r.Message), data, attemptsBefore);
                    Reload();
                };
                btns.Children.Add(use);
            }
            var add = new Button { Content = "Add", Width = 48, Margin = new Thickness(0, 0, 5, 0) };
            add.Click += delegate
            {
                OpResult r = _pets.AddPet(addId);
                _status.Text = r.Ok ? ("Added " + row.DisplayName + ".") : ("Couldn't add " + row.DisplayName + ": " + PaneText.Short(r.Message));
                Reload();
            };
            btns.Children.Add(add);
            if (onScreen > 0)
            {
                string removeId = defaultCount > 0 ? "" : addId;   // remove one of this type (active default = "")
                var remove = new Button { Content = "Remove", Width = 66 };
                remove.Click += delegate
                {
                    // RemoveOnePet answers false only when no on-screen pet of that id remains, so the card's
                    // count is what it was; it does not refuse a busy pet (that guard belongs to ReloadPetType).
                    // "Removed one X." was written whatever it answered (RA-313).
                    bool removed = false;
                    try { if (Program.Mainthread != null) removed = Program.Mainthread.RemoveOnePet(removeId); } catch { }
                    _status.Text = removed ? ("Removed one " + row.DisplayName + ".") : ("No " + row.DisplayName + " was on screen to remove.");
                    Reload();
                };
                btns.Children.Add(remove);
            }
            // Uninstall: delete an INSTALLED library pet (downloaded / converted / authored). Never offered
            // for the built-in eSheep or the active pet; only when the pet actually lives in the writable
            // library folder. "Remove" above just despawns one instance -- this deletes it for good.
            if (!row.IsActive && !row.IsBuiltIn && CompanionProvenance.IsInLibrary(addId))
            {
                var uninstall = new Button { Content = "Uninstall", Width = 78, Margin = new Thickness(5, 0, 0, 0) };
                string display = row.DisplayName ?? row.Id;
                uninstall.Click += delegate { UninstallPet(addId, display); };
                btns.Children.Add(uninstall);
            }
            sp.Children.Add(btns);

            // Description (a unique quip) + animation/sound counts.
            sp.Children.Add(new TextBlock
            {
                Text = CompanionBlurbs.For(addId),
                TextWrapping = TextWrapping.Wrap,
                FontStyle = FontStyles.Italic,
                Foreground = Brushes.Gray,
                FontSize = 11,
                Margin = new Thickness(0, 6, 0, 0),
            });
            sp.Children.Add(BuildStatsLine(addId, row.DisplayName ?? row.Id, GetStats(addId)));
            sp.Children.Add(BuildSizeRow(addId, row.DisplayName ?? row.Id));
            // Null on a single-monitor machine, where the control would offer one choice and change nothing.
            FrameworkElement monitorRow = BuildMonitorRow(addId, row.DisplayName ?? row.Id);
            if (monitorRow != null) sp.Children.Add(monitorRow);
            // Null for a classic companion: only a tick-clock one has switches, and only for what it uses.
            CompanionStats cardStats = GetStats(addId);
            FrameworkElement switches = BuildTickSwitchRows(addId, row.DisplayName ?? row.Id, cardStats.TickRows);
            if (switches != null) sp.Children.Add(switches);
            // A pack's main member lists every other member the library finds for its pack, each its own block headed by its
            // name and id, writing only that id (N-shimeji-host-02, decision (B)): its hidden members have no card of their own.
            FrameworkElement members = BuildPackMemberRows(cardStats.PackMembers);
            if (members != null) sp.Children.Add(members);
            // Null unless this companion is a pack's main member that arrives as an egg.
            FrameworkElement egg = BuildEggArrivalRow(addId, row.DisplayName ?? row.Id, GetStats(addId).OffersEgg);
            if (egg != null) sp.Children.Add(egg);

            card.Child = sp;
            return card;
        }

        /// <summary>
        /// "Arrive as an egg" for a pack's main member whose startup member is an egg (grimoire/06 section 2): on, the
        /// companion arrives as the egg and hatches; off, it arrives as itself. Stored per type id (LocalData
        /// GetArriveAsEgg/SetArriveAsEgg) and read when a companion of the type is spawned, so it applies from the next
        /// arrival. The box follows the STORE, as the card's other controls do. Null when the type does not offer it.
        /// </summary>
        internal FrameworkElement BuildEggArrivalRow(string addId, string displayName, bool offered)
        {
            if (!offered || string.IsNullOrEmpty(addId) || Program.MyData == null) return null;
            const string label = "Arrive as an egg";
            var box = new CheckBox
            {
                Content = new TextBlock { Text = label, FontSize = 10, TextWrapping = TextWrapping.Wrap },
                IsChecked = Program.MyData.GetArriveAsEgg(addId),
                ToolTip = "Starts as its egg and hatches. Off: it arrives as itself. Applies from its next arrival.",
                Margin = new Thickness(0, 4, 0, 0),
                Tag = "arriveAsEgg",
            };
            System.Windows.Automation.AutomationProperties.SetName(box, label + " for " + displayName);
            bool syncing = false;
            RoutedEventHandler changed = delegate
            {
                if (syncing) return;
                bool wanted = box.IsChecked == true;
                _attemptsBefore = SaveAttemptsNow();
                bool saved = false;
                try { saved = Program.MyData.SetArriveAsEgg(addId, wanted); } catch { }
                bool stored = Program.MyData.GetArriveAsEgg(addId);
                if (!saved || stored != wanted)
                {
                    _status.Text = UnconfirmedSetting(label, displayName, stored ? "on" : "off");
                    syncing = true;
                    try { box.IsChecked = stored; }
                    finally { syncing = false; }
                    return;
                }
                _status.Text = displayName + ": " + label + (wanted ? " on." : " off.") + " It applies from its next arrival.";
            };
            box.Checked += changed;
            box.Unchecked += changed;
            return box;
        }

        /// <summary>
        /// A tick-clock companion's own switches (grimoire/06 section 2): one checkbox per thing its type uses
        /// (<see cref="Shimeji.TickSettingRows.For"/>), stored per type id and read by its companions at each decision,
        /// so a change reaches the ones on screen without a restart. Each box follows the STORE, not the click, as the
        /// card's other controls do (F363). Null when there are no rows, so a classic companion's card is unchanged.
        /// </summary>
        internal FrameworkElement BuildTickSwitchRows(string addId, string displayName, IList<Shimeji.TickSettingRow> rows)
        {
            if (rows == null || rows.Count == 0 || string.IsNullOrEmpty(addId)) return null;
            var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            foreach (Shimeji.TickSettingRow row in rows)
            {
                Shimeji.TickSettingRow r = row;
                var box = new CheckBox
                {
                    Content = new TextBlock { Text = r.Label, FontSize = 10, TextWrapping = TextWrapping.Wrap },
                    IsChecked = Shimeji.TickTypeSwitches.IsOn(Shimeji.LocalDataSwitchStore.Instance, addId, r),
                    ToolTip = r.Tooltip,
                    Margin = new Thickness(0, 1, 0, 0),
                    Tag = r.Key,
                };
                System.Windows.Automation.AutomationProperties.SetName(box, r.Label + " for " + displayName);
                // True while a failed write puts the box back on the stored value, so that change is not taken for a
                // new choice and written again.
                bool syncing = false;
                RoutedEventHandler changed = delegate
                {
                    if (syncing) return;
                    bool wanted = box.IsChecked == true;
                    _attemptsBefore = SaveAttemptsNow();
                    bool saved = false;
                    try { saved = Program.MyData != null && Program.MyData.SetCompanionSwitch(addId, r.Key, wanted); } catch { }
                    bool stored = Shimeji.TickTypeSwitches.IsOn(Shimeji.LocalDataSwitchStore.Instance, addId, r);
                    if (!saved || stored != wanted)
                    {
                        _status.Text = UnconfirmedSetting(r.Label, displayName, Program.MyData == null ? null : (stored ? "on" : "off"));
                        syncing = true;
                        try { box.IsChecked = stored; }
                        finally { syncing = false; }
                        return;
                    }
                    _status.Text = displayName + ": " + r.Label + (wanted ? " on." : " off.") +
                                   " Companions on screen follow it from their next move.";
                };
                box.Checked += changed;
                box.Unchecked += changed;
                panel.Children.Add(box);
            }
            return panel;
        }

        /// <summary>One member the library finds for a pack, as its main member's card lists it.</summary>
        internal sealed class PackMemberBlock
        {
            public string Id;
            public string Name;
            public List<Shimeji.TickSettingRow> Rows = new List<Shimeji.TickSettingRow>();
        }

        /// <summary>The heading of a member's block: its name and its id, so two copies of one member read apart.</summary>
        internal static string PackMemberHeading(PackMemberBlock m)
        {
            return (string.IsNullOrEmpty(m.Name) ? m.Id : m.Name) + " (" + m.Id + ")";
        }

        /// <summary>
        /// The other members of a pack under its main member's card (N-shimeji-host-02, decision (B), explicit per-member
        /// rows): one block per installed folder the library finds for the pack, headed by its name and id, with that id's
        /// own switches (<see cref="BuildTickSwitchRows"/>), so every click writes exactly the id its block shows. Nothing is
        /// merged and nothing is inferred about which install a folder belongs to; two copies are two blocks. Null when there
        /// is none.
        /// </summary>
        internal FrameworkElement BuildPackMemberRows(IList<PackMemberBlock> members)
        {
            if (members == null || members.Count == 0) return null;
            var panel = new StackPanel { Margin = new Thickness(0, 6, 0, 0), Tag = "packMembers" };
            panel.Children.Add(new TextBlock { Text = "Its pack's other members:", FontSize = 10, Foreground = Brushes.Gray, TextWrapping = TextWrapping.Wrap });
            foreach (PackMemberBlock m in members)
            {
                string heading = PackMemberHeading(m);
                panel.Children.Add(new TextBlock { Text = heading, FontSize = 10, FontWeight = FontWeights.SemiBold, Margin = new Thickness(8, 4, 0, 0), TextWrapping = TextWrapping.Wrap });
                FrameworkElement rows = BuildTickSwitchRows(m.Id, heading, m.Rows);
                if (rows != null)
                {
                    rows.Margin = new Thickness(8, 0, 0, 0);
                    panel.Children.Add(rows);
                }
                else panel.Children.Add(new TextBlock { Text = "Nothing to set.", FontSize = 10, Foreground = Brushes.Gray, Margin = new Thickness(8, 0, 0, 0) });
            }
            return panel;
        }

        // The stats line ("N animations · M sounds") plus an inline per-pet sound on/off toggle for pets that
        // have sounds. Size is its own slider row (BuildSizeRow), no longer part of this line.
        private FrameworkElement BuildStatsLine(string addId, string displayName, CompanionStats stats)
        {
            var line = new TextBlock
            {
                FontSize = 10,
                Foreground = Brushes.Gray,
                Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            };
            string prefix = stats.Animations + (stats.Animations == 1 ? " animation" : " animations");
            if (stats.Sounds > 0) prefix += "  ·  " + stats.Sounds + (stats.Sounds == 1 ? " sound" : " sounds");
            line.Inlines.Add(new Run(prefix));   // size is its own slider row below (see BuildSizeRow)

            // Per-pet sound toggle (only for pets that have sounds): an inline clickable "sound on/off",
            // same style as the size number. Takes effect on the next sound (the host checks it at play
            // time), no restage. Keyed by the same id, so it works on this pet type wherever it's on screen.
            if (stats.Sounds > 0)
            {
                line.Inlines.Add(new Run("  ·  "));
                bool enabled = true;
                try { if (Program.MyData != null) enabled = Program.MyData.IsPetSoundEnabled(addId); } catch { }
                var soundRun = new Run(enabled ? "sound on" : "sound off");
                var soundLink = new Hyperlink(soundRun)
                {
                    Foreground = Brushes.Gray,
                    TextDecorations = null,
                    Cursor = Cursors.Hand,
                    Focusable = false,
                    ToolTip = "click to mute / unmute this pet's sounds",
                };
                soundLink.Click += delegate
                {
                    bool wanted = !enabled;
                    _attemptsBefore = SaveAttemptsNow();
                    bool saved = false;
                    bool stored = enabled;
                    string observed = null;
                    try
                    {
                        saved = SavePetSound(addId, wanted);
                        LocalData data = ReadSettings();
                        if (data != null)
                        {
                            stored = data.IsPetSoundEnabled(addId);
                            observed = stored ? "on" : "off";
                        }
                    }
                    catch { } // A failed read leaves a completed save intact.
                    if (saved && observed == null)
                    {
                        enabled = wanted;
                        _status.Text = SavedWithoutReadback("the sound setting", displayName);
                    }
                    else
                    {
                        enabled = stored;
                        _status.Text = !saved || stored != wanted
                            ? UnconfirmedSetting("the sound setting", displayName, observed)
                            : displayName + (enabled ? " sounds on." : " sounds muted.");
                    }
                    soundRun.Text = enabled ? "sound on" : "sound off";
                };
                line.Inlines.Add(soundLink);
            }

            return line;
        }

        // The settings' save count when the card control now running began, taken just before its setter (egg, switch,
        // sound, size, screen), so UnconfirmedSetting can tell a refusal that setter met from an older one.
        private int _attemptsBefore;

        private static int SaveAttemptsNow()
        {
            LocalData data = Program.MyData;
            return data != null ? data.SaveAttempts : 0;
        }

        // Each card control calls this right after its setter, on the same thread. When that setter asked the store for a
        // write and settings.json could not be read, the refusal names the file (N-settings-unreadable-refusal-01). A
        // setter that returned false without a write leaves the count where it was, so an older refusal is never borrowed.
        private string UnconfirmedSetting(string setting, string displayName, string current)
        {
            string text = current == null
                ? "Couldn't save " + setting + " for " + displayName + "."
                : "Couldn't confirm the requested change to " + setting + " for " + displayName + ". The current value is " + current + ".";
            LocalData data = Program.MyData;
            return data != null && data.SaveAttempts != _attemptsBefore ? data.DescribeSaveFailure(text) : text;
        }

        /// <summary>
        /// A failed Use's status line, <paramref name="text"/>, with the settings' refusal after it when settings.json could
        /// not be read (N-settings-unreadable-refusal-01). After the shortened message, not inside it, so the 200-character
        /// cut cannot take the file's name. Only a Use that asked the store for a write since
        /// <paramref name="attemptsBefore"/> can carry one: an older refusal is never borrowed.
        /// </summary>
        internal static string WithSaveRefusal(string text, LocalData data, int attemptsBefore)
        {
            return data != null && data.SaveAttempts != attemptsBefore ? data.DescribeSaveFailure(text) : text;
        }

        /// <summary>The pane's status line, for the self-tests that drive a card control without a window.</summary>
        internal string StatusTextForSelfTest { get { return _status.Text; } }

        /// <summary>The card's stats line for a companion with <paramref name="sounds"/> sounds, for the self-tests.</summary>
        internal FrameworkElement BuildStatsLineForSelfTest(string addId, string displayName, int sounds)
        {
            return BuildStatsLine(addId, displayName, new CompanionStats { Animations = 1, Sounds = sounds });
        }

        /// <summary>The card's size row, for the self-tests.</summary>
        internal FrameworkElement BuildSizeRowForSelfTest(string addId, string displayName)
        {
            return BuildSizeRow(addId, displayName);
        }

        /// <summary>The card's screen row, for the self-tests; null with fewer than two screens.</summary>
        internal FrameworkElement BuildMonitorRowForSelfTest(string addId, string displayName)
        {
            return BuildMonitorRow(addId, displayName);
        }

        private static string SavedWithoutReadback(string setting, string displayName)
        {
            return "Saved " + setting + " for " + displayName + ". Couldn't verify its current value.";
        }

        // A per-pet size slider (25%..400%, snapping to 25% steps). Persisted immediately; like the old size
        // control it is baked in when the pet is next staged, so it applies the next time this pet is Added (or
        // on restart) -- pets of this type already on screen keep their size until then. Seeds from the pet's
        // effective size percent (its own override, else the global size).
        private FrameworkElement BuildSizeRow(string addId, string displayName)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            row.Children.Add(new TextBlock
            {
                Text = "size", FontSize = 10, Foreground = Brushes.Gray,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0),
            });

            int startPercent = 100;
            try { if (Program.Mainthread != null) startPercent = Program.Mainthread.GetPetScalePercent(addId); } catch { }
            startPercent = Math.Max(25, Math.Min(400, startPercent));

            var slider = new Slider
            {
                Minimum = 25, Maximum = 400, Value = startPercent,
                TickFrequency = 25, IsSnapToTickEnabled = true,
                SmallChange = 25, LargeChange = 50,
                Width = 130, VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "drag to resize this companion (25% to 400%); applies the next time you Add it",
            };
            var readout = new TextBlock
            {
                Text = startPercent + "%", FontSize = 10, Foreground = Brushes.Gray,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), MinWidth = 34,
            };

            // ONE write per drag, not one per tick.
            //
            // settings.json embeds the active pet's animations.xml as base64, so on this box the real
            // document is 1,167,948 bytes. SetPetScalePercent persists synchronously on the UI thread
            // through AtomicFile (WriteThrough + Flush(true) + File.Replace), measured at a median
            // 129.7 ms for the durable-write half alone. The slider snaps every 25 from 25 to 400, so
            // one drag across the range crossed 15 positions: roughly two seconds of frozen UI and
            // ~35 MB of write-through traffic for a single gesture.
            //
            // Nothing visual depends on the write. The tooltip says it plainly -- the size "applies the
            // next time you Add it" -- so the readout and the status line can track the thumb live
            // while the STORE hears about it once, when the drag ends.
            bool dragging = false;
            int pendingPercent = startPercent;
            // What the last persist read back: true until a write is seen to fail (F364).
            bool storeTookIt = true;
            // True while persistPending moves the thumb back to the stored value, so the ValueChanged that
            // programmatic move raises is not taken for a new request and re-run (F363).
            bool reverting = false;
            Action persistPending = delegate
            {
                _attemptsBefore = SaveAttemptsNow();
                bool saved = false;
                int storedPercent = startPercent;
                string observed = null;
                try
                {
                    saved = SavePetSize(addId, pendingPercent);
                    LocalData data = ReadSettings();
                    if (data != null)
                    {
                        storedPercent = data.GetEffectivePetScalePercent(addId);
                        observed = storedPercent + "%";
                    }
                }
                catch { } // A failed read leaves a completed save intact.
                if (saved && observed == null)
                {
                    storeTookIt = false; // Keep ValueChanged from overwriting the unverified status.
                    _status.Text = SavedWithoutReadback("the size", displayName);
                    return;
                }
                storeTookIt = saved && storedPercent == pendingPercent;
                if (storeTookIt) return;
                _status.Text = UnconfirmedSetting("the size", displayName, observed);
                // ...and the thumb and readout follow the store too (F363): a slider left at the value
                // that was not saved is a control disagreeing with the status line beside it, and the
                // status line is the transient one.
                reverting = true;
                try
                {
                    pendingPercent = storedPercent;
                    slider.Value = storedPercent;
                    readout.Text = storedPercent + "%";
                }
                finally { reverting = false; }
            };

            slider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(delegate { dragging = true; }));
            slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(delegate
            {
                dragging = false;
                persistPending();
            }));
            // A pane rebuilt mid-drag would otherwise drop the value the user was choosing: the pane is
            // reconstructed on every selection and after every button press, and DragCompleted never
            // arrives for a control that has gone away.
            slider.Unloaded += delegate { if (dragging) { dragging = false; persistPending(); } };

            slider.ValueChanged += delegate
            {
                if (reverting) return;
                int pct = (int)Math.Round(slider.Value);
                pendingPercent = pct;
                readout.Text = pct + "%";
                storeTookIt = true;
                // Keyboard, a click on the track, or a programmatic set: no drag is in progress, so
                // there is nothing to coalesce and the old immediate behaviour is exactly right.
                if (!dragging) persistPending();
                // Only when the store took it (F364). This line is a claim about the STORE, and on the
                // keyboard and track-click path it was written one statement after persistPending's
                // "Couldn't save the size", so the read-back's verdict lived for exactly one statement
                // and a success-shaped sentence replaced it. The drag path was never affected: it
                // persists from DragCompleted, after the last ValueChanged.
                if (!storeTookIt) return;
                _status.Text = displayName + " size " + pct + "%. Add " + displayName + " (or restart) to see it.";
            };

            // The "size" beside it is a separate TextBlock, so UI Automation read a nameless slider (N-settings-accessibility-01).
            System.Windows.Automation.AutomationProperties.SetName(slider, "Size of " + displayName);
            row.Children.Add(slider);
            row.Children.Add(readout);
            return row;
        }

        /// <summary>
        /// Pin this pet type to one monitor, or leave it free to use any.
        ///
        /// Only shown with more than one screen attached: on a single monitor the control would offer a
        /// choice with one option and an outcome identical to the default.
        ///
        /// A pin is stronger than "Allow multiple screens" on purpose. That setting only decides whether an
        /// UNPINNED pet spawns on a random screen; naming a monitor here is an explicit instruction, and a
        /// pinned pet HIDES rather than moving when a fullscreen app takes its screen.
        /// </summary>
        private FrameworkElement BuildMonitorRow(string addId, string displayName)
        {
            Screen[] screens = _screens();
            if (screens.Length < 2) return null;

            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            row.Children.Add(new TextBlock
            {
                Text = "screen", FontSize = 10, Foreground = Brushes.Gray,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0),
            });

            var box = new ComboBox { Width = 168, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            // Named for UI Automation, as the size slider above is (N-settings-accessibility-01).
            System.Windows.Automation.AutomationProperties.SetName(box, "Screen for " + displayName);
            box.Items.Add("Any screen");
            for (int i = 0; i < screens.Length; i++)
                box.Items.Add(string.Format(
                    CultureInfo.InvariantCulture, "{0}{1} — {2}x{3}",
                    i + 1,
                    screens[i].Primary ? " (main)" : "",
                    screens[i].Bounds.Width, screens[i].Bounds.Height));

            int pinned = -1;
            try { if (Program.MyData != null) pinned = Program.MyData.GetPetMonitor(addId, screens.Length); } catch { }
            box.SelectedIndex = pinned >= 0 ? pinned + 1 : 0;   // index 0 is "Any screen"
            box.ToolTip = "pin " + displayName + " to one screen; it will not wander or be moved off it";

            // True while the failure branch below puts the combo back on the stored screen, so the
            // SelectionChanged that raises is not taken for a new choice and written again (F363).
            bool syncingBox = false;
            box.SelectionChanged += delegate
            {
                if (syncingBox) return;
                int choice = box.SelectedIndex - 1;             // -1 == Any
                // The setter confirms persistence even when reapplying the value shown here. The
                // read-back also accounts for a choice normalized against the current display list.
                _attemptsBefore = SaveAttemptsNow();
                bool saved = false;
                int storedChoice = pinned;
                string observed = null;
                try
                {
                    if (Program.MyData != null)
                    {
                        saved = Program.MyData.SetPetMonitor(addId, choice);
                        LocalData data = ReadSettings();
                        if (data != null)
                        {
                            storedChoice = data.GetPetMonitor(addId, _screens().Length);
                            observed = storedChoice < 0 ? "Any screen" : "screen " + (storedChoice + 1);
                        }
                    }
                }
                catch { } // A failed read leaves a completed save intact.
                if (saved && observed == null)
                {
                    _status.Text = SavedWithoutReadback("the screen", displayName);
                    return;
                }
                if (!saved || storedChoice != choice)
                {
                    _status.Text = UnconfirmedSetting("the screen", displayName, observed);
                    // The combo follows the store (F363): it showed the pin that did not take.
                    syncingBox = true;
                    try { box.SelectedIndex = storedChoice >= 0 ? storedChoice + 1 : 0; }
                    finally { syncingBox = false; }
                }
                else
                {
                    _status.Text = choice < 0
                        ? displayName + " can use any screen again. Add " + displayName + " (or restart) to apply."
                        : displayName + " is pinned to screen " + (choice + 1) + ". Add " + displayName +
                          " (or restart) to apply; it will hide rather than move if a fullscreen app takes that screen.";
                }
            };

            row.Children.Add(box);
            return row;
        }
        // ---- Check for new pets (online catalog) --------------------------------

        private async void CheckButton_Click(object sender, RoutedEventArgs e)
        {
            _checkButton.IsEnabled = false;
            _status.Text = "Checking for companions online…";
            try
            {
                if (_netCts != null) { _netCts.Cancel(); _netCts.Dispose(); }
                _netCts = new CancellationTokenSource();
                // Pressing the button is an explicit "check NOW", so the shared copy is dropped and
                // REFILLED (F286): reusing an answer from seconds ago would make the button look like it
                // did nothing, and dropping it without refilling made the next pane fetch again.
                // The host's own Check: the one fetch here that may send the proxy sign-in (N-audit-1106-387).
                _lastCatalog = await RemoteCatalogClient.RefreshSharedAsync(proxySignIn: true, cancellationToken: _netCts.Token);
                if (!IsLoaded) return;
                // Off the UI thread, for the reason RefreshCatalogOnOpen gives: this SHA-256s every
                // installed catalog companion. A deliberate button press made it tolerable, not
                // free, and the window froze for the duration on a large library.
                RemoteCatalog fetched = _lastCatalog;
                List<StalePet> stalePets = await Task
                    .Run(delegate { return DiffStale(fetched); }, _netCts.Token)
                    .ConfigureAwait(true);
                if (!IsLoaded) return;
                // Read when painted: a Cancel or download clicked during the await above changes which ids are local.
                List<CatalogCompanion> newPets = DiffNew();
                RenderAvailable(newPets);
                stalePets = RenderUpdates(stalePets);
                // Both counts, and never the bare "you already have every available companion" while an update is
                // waiting: that exact sentence is what told users everything was current for as long as this
                // pane diffed by ID alone.
                var parts = new List<string>();
                if (stalePets.Count > 0)
                    parts.Add(stalePets.Count + (stalePets.Count == 1 ? " companion has" : " companions have") + " an update");
                if (newPets.Count > 0)
                    parts.Add(newPets.Count + (newPets.Count == 1 ? " new companion" : " new companions") + " available to download");
                // A companion entry the read refused is in neither list, so "you already have all of them" is
                // not the whole answer while one is: the note says which and whose fault (feature/catalog-insight).
                string refused = RefusedNote(fetched);
                _status.Text = (parts.Count > 0
                    ? (string.Join(", ", parts.ToArray()) + ".")
                    : (refused.Length > 0
                        ? "Every companion you have is up to date, and you have every one the catalog could offer."
                        : "Every companion you have is up to date, and you already have all of them.")) +
                    (refused.Length > 0 ? Environment.NewLine + refused : "");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!IsLoaded) return;
                // The two cases in their own words (BUG-014): "Couldn't reach the catalog" was said for a catalog
                // that was reached and refused, and sent every reader to their own connection.
                _status.Text = CatalogText.FetchFailed(ex, DateTime.Now, CheckButtonText);
                StartUp.AddDebugInfo(StartUp.DEBUG_TYPE.warning, "[pets] companions pane: " + CatalogText.ForLog(ex));
            }
            finally { if (IsLoaded) _checkButton.IsEnabled = true; }
        }

        // Catalog pets that are not already present locally (bundled or downloaded).
        private List<CatalogCompanion> DiffNew()
        {
            var result = new List<CatalogCompanion>();
            if (_lastCatalog == null) return result;
            HashSet<string> local = LocalPetIds();
            foreach (CatalogCompanion pet in _lastCatalog.Pets)
                if (!local.Contains(pet.Id)) result.Add(pet);
            return result;
        }

        private void RenderAvailable(List<CatalogCompanion> pets)
        {
            _availableGrid.Children.Clear();
            bool any = pets.Count > 0;
            _availableHeader.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            _availableGrid.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
            foreach (CatalogCompanion pet in pets)
                _availableGrid.Children.Add(BuildDownloadCard(pet));
        }

        private FrameworkElement BuildDownloadCard(CatalogCompanion pet)
        {
            var card = new Border { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1), Margin = new Thickness(4), Padding = new Thickness(6), Width = 224 };
            var sp = new StackPanel();

            var top = new StackPanel { Orientation = Orientation.Horizontal };
            ImageSource img = LoadThumb(pet.Id);
            if (img != null) top.Children.Add(new Image { Source = img, Width = 32, Height = 32, Margin = new Thickness(0, 0, 6, 0) });
            var nameStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            nameStack.Children.Add(new TextBlock { Text = CompanionCatalog.DisplayName(pet.Id, pet.Name), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            if (!string.IsNullOrWhiteSpace(pet.Author))
                nameStack.Children.Add(new TextBlock { Text = "by " + pet.Author, FontSize = 11, Foreground = Brushes.Gray });
            top.Children.Add(nameStack);
            sp.Children.Add(top);

            var dl = new Button { Content = "Download", Width = 90, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
            dl.Click += async delegate { await DownloadPetAsync(pet, dl); };
            sp.Children.Add(dl);

            // Same blurb the installed card shows (BuildPetCard), so the gallery reads identically before and
            // after a download. Keyed by catalog id, which is the same id on both sides, and CompanionBlurbs falls
            // back to a generic line for an id it does not know.
            sp.Children.Add(new TextBlock
            {
                Text = CompanionBlurbs.For(pet.Id),
                TextWrapping = TextWrapping.Wrap,
                FontStyle = FontStyles.Italic,
                Foreground = Brushes.Gray,
                FontSize = 11,
                Margin = new Thickness(0, 6, 0, 0),
            });
            // WHAT IT CONTAINS, before you commit to downloading it. An installed card has carried
            // "N animations  ·  M sounds" since the gallery was built, and an available card showed only a
            // size, so the one number a user actually chooses on was the one missing from the cards they
            // were choosing between. The app cannot count this for itself here: GetStats reads the installed
            // animations.xml, which is the file that has not been downloaded yet, so the counts ride in the
            // catalog and are produced by New-ContentCatalog with the same two patterns GetStats uses.
            //
            // No sound TOGGLE, unlike the installed card: that preference is per installed pet and there is
            // nothing yet to apply it to. Absent counts mean an older catalog, and then this renders the
            // size line by itself exactly as before.
            //
            // The numbers describe what THIS host would download: the tick variant's (its main member's counts, every
            // member's bytes) at or above the variant's floor, the classic file's otherwise (N-shipped-shimeji-tick-01).
            CatalogTickVariant offered = CatalogTickInstall.Choose(pet, CatalogTickInstall.RunningHostVersion);
            int animations = offered != null ? offered.Animations : pet.Animations;
            int sounds = offered != null ? offered.Sounds : pet.Sounds;
            long downloadBytes = offered != null ? offered.TotalBytes : pet.Bytes;
            string contains = "";
            if (animations > 0)
            {
                contains = animations + (animations == 1 ? " animation" : " animations");
                if (sounds > 0)
                    contains += "  ·  " + sounds + (sounds == 1 ? " sound" : " sounds");
            }
            if (contains.Length > 0)
            {
                sp.Children.Add(new TextBlock
                {
                    Text = contains,
                    FontSize = 10,
                    Foreground = Brushes.Gray,
                    Margin = new Thickness(0, 2, 0, 0),
                });
            }
            string recordStatus = AvailableRecordStatus(CatalogTickInstall.ReadRecord(pet.Id, AppPaths.LibraryPetsDirectory));
            if (recordStatus != null)
            {
                sp.Children.Add(new TextBlock
                {
                    Text = recordStatus,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 10,
                    Foreground = Brushes.OrangeRed,
                    Margin = new Thickness(0, 2, 0, 0),
                });
            }
            if (downloadBytes > 0)
            {
                sp.Children.Add(new TextBlock
                {
                    Text = FormatBytes(downloadBytes) + " download",
                    FontSize = 10,
                    Foreground = Brushes.Gray,
                    Margin = new Thickness(0, 2, 0, 0),
                });
            }

            card.Child = sp;
            return card;
        }

        /// <summary>The card's line for what one read of the record observed (decision 605, reconciled at the merge): a folder
        /// or other item at the record's name before the generic unreadable line; with no record, the record's absence and what
        /// was found at the marker's or the intent's name, by what is known of it (the marker's look records only that its name
        /// is occupied, and an intent the app could not read only that the read failed, never that an item is there); with a
        /// record that reads whole, "conflict" only beside the marker, and otherwise what was found at the intent's name or the
        /// unfinished replace the record lists, the distinctions the Updates card makes (round 2 of the reconciliation, lead
        /// decision 1 on Codex F's cold review of 4e81ed86).</summary>
        private static string AvailableRecordStatus(CatalogRecordRead read)
        {
            if (read.RecordNameNotAFile)
                return "A folder or other item occupies " + CatalogTickInstall.RecordFileName + ", where the app expects its installation record.";
            if (read.Status == CatalogRecordStatus.Unreadable) return "The app could not read its installation record.";
            if (read.Status == CatalogRecordStatus.Invalid) return "The app's installation record is damaged.";
            if (read.Status == CatalogRecordStatus.Absent)
            {
                const string absent = "The app found no installation record; its folder holds ";
                if (read.ConflictMarkerPresent) return absent + "an item named " + CatalogTickInstall.ConflictFileName + ".";
                switch (read.IntentState)
                {
                    case CatalogFileState.Hashed: return absent + "a file named " + CatalogTickInstall.IntentFileName + ".";
                    case CatalogFileState.NotAFile: return absent + "a folder or other item, not a plain file, named " + CatalogTickInstall.IntentFileName + ".";
                    case CatalogFileState.Absent: return null;
                    default: return "The app found no installation record, and could not read what is at " + CatalogTickInstall.IntentFileName + ".";
                }
            }
            if (read.Conflict)
            {
                if (read.ConflictMarkerPresent) return "There is a conflict in the catalog installation.";
                const string whole = "The app's installation record reads whole, and ";
                switch (read.IntentState)
                {
                    case CatalogFileState.Hashed: return whole + "its folder holds a file named " + CatalogTickInstall.IntentFileName + ".";
                    case CatalogFileState.NotAFile: return whole + "its folder holds a folder or other item, not a plain file, named " + CatalogTickInstall.IntentFileName + ".";
                    case CatalogFileState.Unreadable: return whole + "the app could not read what is at " + CatalogTickInstall.IntentFileName + ".";
                    default: return whole + "it lists a replace of the companion's files that did not finish.";
                }
            }
            switch (read.Record?.Pending?.Operation)
            {
                case "install": return "An earlier download did not finish.";
                case "update": return "An earlier update did not finish.";
                case "uninstall": return "An earlier uninstall did not finish.";
                case "cancel": return "The app did not finish cleaning up after a cancellation.";
                default: return null;
            }
        }

        // Download size for the catalog cards. Deliberately coarse: this is a "how big is this" hint before
        // committing to a download, not an accounting figure.
        private static string FormatBytes(long bytes)
        {
            if (bytes >= 1024L * 1024L) return (bytes / (1024.0 * 1024.0)).ToString("0.#") + " MB";
            if (bytes >= 1024L) return (bytes / 1024.0).ToString("0") + " KB";
            return bytes + " B";
        }

        private async Task DownloadPetAsync(CatalogCompanion pet, Button dl)
        {
            await FetchPetAsync(pet, dl, false);
        }

        /// <summary>
        /// Download a catalog pet over whatever is (or is not) already there.
        ///
        /// One method for install and update on purpose: an update IS a download to the same path, and the two
        /// differing would be two places that have to validate, contain the path and stamp provenance. The only
        /// difference is the wording and the confirmation.
        /// </summary>
        private async Task FetchPetAsync(CatalogCompanion pet, Button trigger, bool isUpdate)
        {
            if (pet == null) return;
            string display = CompanionCatalog.DisplayName(pet.Id, pet.Name);
            // N-companions-update-target-gone-01 (catfu-1208): an Update card can outlive its companion (a Cancel of an
            // unfinished first install, a module's UninstallType, a removal outside the app). An update of a companion that
            // is not in the writable library would be a first install nobody asked for, said as "Updated", so it stops here,
            // before any download, and the stale card goes.
            if (isUpdate && !CompanionProvenance.IsInLibrary(pet.Id))
            {
                ReportUnfinished(new TickInstallOutcome { Refusal = UpdateTargetGone(display) }, display, true);
                return;
            }

            // No question before the download (Codex's re-review, 2026-11-27): a yes given before the final plan exists
            // cannot name what it agrees to. The questions come after the plan, from CatalogTickInstall.Decide, and name
            // every file with what was observed in it.
            if (trigger != null) trigger.IsEnabled = false;
            _status.Text = (isUpdate ? "Updating " : "Downloading ") + display + "…";
            _downloadsInFlight++;
            try
            {
                if (_netCts == null) _netCts = new CancellationTokenSource();
                string libraryRoot = AppPaths.LibraryPetsDirectory;
                string bundledRoot = AppPaths.BundledPetsDirectory;
                // What this host installs for the entry: its tick variant at or above the variant's floor, else the
                // classic file every app reads (N-shipped-shimeji-tick-01). The freshness the update card showed was
                // decided by the same choice and the same plan (CompanionProvenance.FreshnessOfInstalled).
                CatalogTickVariant variant = CatalogTickInstall.Choose(pet, CatalogTickInstall.RunningHostVersion);
                var memberBytes = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                // ONE download loop for both file sets: the variant's members, or the classic file as the single asset
                // under the key "". One call site, so the pane keeps exactly one Install/Update download.
                List<CatalogTickMember> assets = variant != null
                    ? variant.Members
                    : new List<CatalogTickMember> { new CatalogTickMember { Key = "", Url = pet.Url, Sha256 = pet.Sha256 } };
                foreach (CatalogTickMember asset in assets)
                {
                    // The host's own Install or Update: the proxy sign-in may go with it (N-audit-1106-387).
                    memberBytes[asset.Key] = await RemoteCatalogClient.DownloadVerifiedAsync(
                        asset.Url, asset.Sha256, CompanionXmlValidator.MaximumXmlBytes, proxySignIn: true, cancellationToken: _netCts.Token,
                        transport: AssetTransportForSelfTest);
                    if (!IsLoaded) return;
                }
                if (variant != null)
                {
                    // Every member validated, held to the catalog's pack id, keys and main, and checked as one pack,
                    // before anything lands on disk. Off the UI thread: a pack is several full documents.
                    string refusal = await Task.Run(delegate { return CatalogTickInstall.CheckMembers(variant, memberBytes); })
                        .ConfigureAwait(true);
                    if (!IsLoaded) return;
                    if (refusal != null)
                    {
                        _status.Text = display + " failed validation: " + PaneText.Short(refusal);
                        return;
                    }
                }
                else
                {
                    // A downloaded file is never trusted blindly: validate structure before it lands on disk.
                    string xml = SecureDownload.DecodeUtf8(memberBytes[""]);
                    XmlData.RootNode parsed;
                    string validationError;
                    if (!CompanionXmlValidator.TryParse(xml, out parsed, out validationError))
                    {
                        _status.Text = display + " failed validation: " + PaneText.Short(validationError);
                        return;
                    }
                }

                // The plan, made after the download from the files as they are now (design 2.3). A file the app can show it
                // wrote is replaced without a question; an unproven one only on a yes that names it and what was observed in
                // it; a damaged record only after a yes to setting it aside. The pane writes nothing itself: the classic file
                // and a tick pack go through the one CatalogTickInstall.Execute, which records each write as it is read back.
                Func<TickInstallPlan> replan = delegate { return CatalogTickInstall.PlanInstall(pet, variant, libraryRoot, bundledRoot, true); };
                TickInstallPlan plan = replan();
                var installed = new TickInstallOutcome();
                CatalogConsent consent = CatalogTickInstall.Ask(ref plan, replan, libraryRoot, display,
                    Ask(isUpdate ? "Update companion" : "Download companion"), installed);
                // catfu-1208: the companion can go while its download runs or a question is open. Checked once more after the
                // last question; from here Execute's own look under the lease refuses any change to what this plan saw, so the
                // update never becomes a first install. A set-aside Ask made is still said, by the refusal's answer.
                if (consent != null && isUpdate && !CompanionProvenance.IsInLibrary(pet.Id))
                {
                    installed.Refusal = UpdateTargetGone(display);
                    consent = null;
                }
                // Ask's outcome goes in, so a record it set aside is still reported when Execute stops (Codex B's review of
                // d489e9b7).
                if (consent != null)
                    installed = CatalogTickInstall.Execute(plan, memberBytes, consent, libraryRoot, bundledRoot,
                        new CatalogSeams { BeforeTypeRemoved = RemoveFromScreen }, installed);
                // The file on disk is now a DIFFERENT pet (or none), so every per-id cache keyed off it is wrong.
                // Both are process-lifetime and neither expires, so this is the one place that can know.
                // ONE call each: Forget raises Forgotten, and this pane's static constructor subscribes ForgetStats
                // to it (F249, F336), so the stats and icon caches follow through the same call every other
                // writer makes. The explicit ForgetStats that stood beside it was a second copy of that rule,
                // and the source invariant that pinned the literal made the correct cleanup fail the gate (RA-314).
                foreach (string id in installed.Written) CompanionCatalog.Forget(id);
                foreach (string id in installed.Removed) CompanionCatalog.Forget(id);
                if (!installed.Complete) { ReportUnfinished(installed, display, isUpdate); return; }
                List<string> written = installed.Written, removed = installed.Removed;

                // An update to a pet that is ON SCREEN should take effect now, not "next time you respawn
                // it". Before this the user had to remove and re-add the pet by hand, and even that did not
                // work: the type registry caches the parse, so a manual remove-then-add brought the OLD
                // skin back. See StartUp.ReloadPetType. Then a pack's other members, quietly (every file is written
                // already, so the order does not matter): the line reports the companion the user asked to update.
                string outcome = "";
                if (isUpdate)
                {
                    outcome = ReloadOnScreen(pet.Id, display);
                    foreach (string id in written)
                        if (!string.Equals(id, pet.Id, StringComparison.OrdinalIgnoreCase)) ReloadQuietly(id);
                }
                int others = written.Count - 1;
                string members = others > 0
                    ? " Its pack's " + others + (others == 1 ? " other member was" : " other members were") + " installed with it."
                    : "";
                if (removed.Count > 0)
                    members += " " + removed.Count + (removed.Count == 1 ? " member" : " members") +
                        " of the version it replaced " + (removed.Count == 1 ? "was" : "were") + " removed.";

                _status.Text = isUpdate
                    ? ("Updated " + display + "." + members + outcome)
                    : ("Added " + display + " to your companions." + members);
                // Dropped members, files left and another copy of the pack that runs instead of a member are said in full
                // (design 2.6, amendment A5: every file listed).
                string said = CatalogTickInstall.UpdateText(display, installed);
                if (said.Length > 0) Inform(isUpdate ? "Update companion" : "Download companion", said);
                Reload();                        // the new pet is now a local card
                RenderAvailable(DiffNew());      // re-diff against the cached catalog (no re-fetch)
                RemoteCatalog cached = _lastCatalog;
                List<StalePet> restale = await Task
                    .Run(delegate { return DiffStale(cached); }).ConfigureAwait(true);
                if (!IsLoaded) return;
                RenderUpdates(restale);
            }
            // Said out loud, as the Modules pane's install already does (F366). The Check button cancels
            // this token, so a silent swallow left the status line reading whatever the check wrote, the
            // button re-enabled, and the user never told the download had been stopped.
            catch (OperationCanceledException)
            {
                if (IsLoaded) _status.Text = "Stopped " + (isUpdate ? "updating " : "downloading ") + display + ".";
            }
            catch (Exception ex) { if (IsLoaded) _status.Text = "Couldn't " + (isUpdate ? "update " : "download ") + display + ": " + PaneText.Short(ex.Message); }
            finally
            {
                _downloadsInFlight--;
                if (IsLoaded && trigger != null) trigger.IsEnabled = true;
            }
        }

        /// <summary>How the installed copy of a catalog pet compares to the catalog. Delegates to
        /// CompanionProvenance so this pane and the weekly background check cannot disagree about what "stale"
        /// means -- two implementations of that is how a badge and a notification drift apart.</summary>
        private static CompanionFreshness FreshnessOf(CatalogCompanion pet)
        {
            if (pet == null) return CompanionFreshness.NotInstalled;
            // Against what this host would install for the entry, its tick variant or its classic file.
            return CompanionProvenance.FreshnessOfInstalled(pet);
        }

        /// <summary>What a download or update that did not finish says: the refusal, or the error and what was observed when
        /// it stopped (CatalogTickInstall.UnfinishedText). The lists are drawn again, and an Update card whose companion is
        /// no longer in the writable library goes (catfu-1208).</summary>
        private void ReportUnfinished(TickInstallOutcome installed, string display, bool isUpdate)
        {
            // The text is CatalogTickInstall's, shared with --catalog-selftest so the test reads what is shown here (round 11
            // closing fix, F3).
            string shown;
            string full = CatalogTickInstall.UnfinishedText(display, installed, isUpdate, out shown);
            _status.Text = shown;
            // The status line clips a long answer; the whole of it is offered in the result dialog (Codex B's review of
            // d489e9b7: the copy a set-aside left was named past the clip).
            if (!string.Equals(shown, full, StringComparison.Ordinal)) Inform(isUpdate ? "Update companion" : "Download companion", full);
            Reload();
            RenderAvailable(DiffNew());
            PruneUninstalledUpdates();
        }

        /// <summary>The reason an Update of a companion that is not in the writable library refuses (catfu-1208): what was
        /// observed, nothing about a retry.</summary>
        private static string UpdateTargetGone(string display)
        {
            return "“" + display + "” is no longer in your companion library, so there is nothing to update";
        }

        /// <summary>The message box a plan's questions go through (CatalogTickInstall.Decide); the self-test passes its own.</summary>
        private static Func<string, bool> Ask(string title)
        {
            return delegate (string question)
            {
                Func<string, string, bool> seam = AskSeam;
                if (seam != null) return seam(title, question);
                return MessageBox.Show(question, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
            };
        }

        /// <summary>--wpf-options-selftest only, null in the product: answers the plan's and the uninstall's questions
        /// (title, question) in place of a message box, master's own uninstall question included.</summary>
        internal static Func<string, string, bool> AskSeam;

        /// <summary>--wpf-options-selftest only, null in the product: receives (title, text) in place of the result
        /// dialog.</summary>
        internal static Action<string, string> InformSeam;

        /// <summary>Take every companion of a type off the screen before its folder goes, as an uninstall does.</summary>
        private static void RemoveFromScreen(string id)
        {
            Action<string> seam = RemoveFromScreenSeam;
            if (seam != null) { seam(id); return; }
            try { if (Program.Mainthread != null) Program.Mainthread.RemoveEveryPetOfType(id); } catch { }
        }

        /// <summary>--wpf-options-selftest only, null in the product: receives the id in place of taking the type's
        /// companions off the screen (a self-test has no desktop).</summary>
        internal static Action<string> RemoveFromScreenSeam;

        /// <summary>Swap a pack member's copies on screen onto its new file, saying nothing: a failure here costs only
        /// the next spawn, as for the companion itself.</summary>
        private static void ReloadQuietly(string id)
        {
            try
            {
                if (Program.Mainthread == null) return;
                int reloaded;
                string reloadError;
                Program.Mainthread.ReloadPetType(id, out reloaded, out reloadError);
            }
            catch { }
        }

        /// <summary>A stale companion together with the classification that made it stale, so the
        /// card can describe it without hashing the file a second time.</summary>
        private struct StalePet
        {
            public CatalogCompanion Pet;
            public CompanionFreshness Freshness;
            /// <summary>The card's line, worded from the same plan (CompanionProvenance.StaleInstalledDescribed; round 11
            /// closing fix, F1: by what was observed of the record, not by the freshness alone).</summary>
            public string Text;
        }

        /// <summary>
        /// Catalog pets whose installed copy is no longer the catalog's.
        ///
        /// This is the whole point of the pane's third list. Before it, "Check for new companions" diffed by ID
        /// alone, so a pet you already had was filtered out however much its content had changed -- a
        /// corrected pet reached new downloads only, and an existing user kept the old one for ever with the
        /// pane cheerfully reporting "You already have every available companion".
        ///
        /// Only the writable library is considered. A BUNDLED pet ships inside the app and is replaced by an
        /// app update, not by this.
        ///
        /// Takes the catalog as a PARAMETER rather than reading _lastCatalog, because every caller
        /// now runs this on a thread-pool thread: a field the UI thread can reassign mid-hash would
        /// be a race, and passing the snapshot the caller already has removes it. (The first two
        /// paragraphs sat on the StalePet struct above until RA-319 put them back here.)
        /// </summary>
        private static List<StalePet> DiffStale(RemoteCatalog catalog)
        {
            var result = new List<StalePet>();
            if (catalog == null || catalog.Pets == null) return result;
            Dictionary<string, InstalledFreshness> stale = CompanionProvenance.StaleInstalledDescribed(catalog);
            foreach (CatalogCompanion pet in catalog.Pets)
            {
                InstalledFreshness seen;
                if (pet == null || string.IsNullOrEmpty(pet.Id)) continue;
                if (!stale.TryGetValue(pet.Id, out seen)) continue;
                result.Add(new StalePet { Pet = pet, Freshness = seen.Freshness, Text = seen.Text });
            }
            var classified = StaleClassifiedForSelfTest;
            if (classified != null) classified(catalog, result.Select(entry => entry.Pet.Id).ToArray());
            return result;
        }

        // Lets a loaded-pane test pause the real worker after it classifies the library while the UI handles an uninstall.
        internal static Action<RemoteCatalog, string[]> StaleClassifiedForSelfTest;

        private List<StalePet> RenderUpdates(List<StalePet> pets)
        {
            // An uninstall can finish while the worker is hashing. A bundled fallback still has no writable file to update.
            List<StalePet> current = pets.FindAll(entry => CompanionProvenance.IsInLibrary(entry.Pet.Id));
            _updatesGrid.Children.Clear();
            foreach (StalePet entry in current)
                _updatesGrid.Children.Add(BuildUpdateCard(entry));
            SetUpdatesVisibility();
            return current;
        }

        /// <summary>CompanionCatalog.Forgotten's handler while the pane is loaded: Forget can be raised on any thread (a
        /// module calls UninstallType from its own), so the prune is posted to the pane's dispatcher.</summary>
        private void PruneAfterForget(string id)
        {
            try { Dispatcher.BeginInvoke(new Action(PruneUninstalledUpdates)); } catch (Exception) { }
        }

        private void PruneUninstalledUpdates()
        {
            // Keep surviving buttons, including a disabled one whose update is still downloading.
            for (int i = _updatesGrid.Children.Count - 1; i >= 0; i--)
            {
                var card = (FrameworkElement)_updatesGrid.Children[i];
                if (!CompanionProvenance.IsInLibrary((string)card.Tag)) _updatesGrid.Children.RemoveAt(i);
            }
            SetUpdatesVisibility();
        }

        private void SetUpdatesVisibility()
        {
            Visibility visibility = _updatesGrid.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            _updatesHeader.Visibility = visibility;
            _updatesGrid.Visibility = visibility;
        }

        private FrameworkElement BuildUpdateCard(StalePet entry)
        {
            // The freshness travels with the entry. This used to call FreshnessOf(pet), which
            // re-hashed a pet DiffStale had just classified -- pure duplicated I/O, once per card,
            // on the UI thread.
            CatalogCompanion pet = entry.Pet;
            CompanionFreshness freshness = entry.Freshness;
            var sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = CompanionCatalog.DisplayName(pet.Id, pet.Name),
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            sp.Children.Add(new TextBlock
            {
                Text = entry.Text,
                TextWrapping = TextWrapping.Wrap,
                Foreground = CompanionProvenance.UpdateWouldDiscardChanges(freshness) ? Brushes.OrangeRed : Brushes.Gray,
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0),
            });
            var button = new Button
            {
                Content = "Update",
                Width = 90,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 6, 0, 0),
            };
            button.Click += async delegate { await FetchPetAsync(pet, button, true); };
            sp.Children.Add(button);
            return new Border
            {
                Tag = pet.Id,
                BorderBrush = Brushes.Gray,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(4),
                Padding = new Thickness(6),
                Width = 224,
                Child = sp,
            };
        }

        // EnumerateLocalIds, not EnumerateLocal: this method throws every DisplayName away, and
        // producing them costs a file open and a 32768-char decoded read per installed companion --
        // ~54 opens and ~1.7 MB over the shipped corpus, on the UI thread. Called from pane open, the
        // Check button, after every download and after every uninstall.
        private static HashSet<string> LocalPetIds()
        {
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string id in CompanionCatalog.EnumerateLocalIds()) ids.Add(id);
            return ids;
        }

        // SafeLibraryDir and Short used to sit here. The containment check is CompanionProvenance.SafeLibraryDirectory
        // (one copy for this pane's download and uninstall paths and CompanionHost's install paths; UninstallPet
        // kept the last inline copy until RA-315) and the status-text trim is PaneText.Short, shared with the
        // Modules pane (F337).

        // Animation + sound counts read from the pet's XML, cached per id (the sheep XMLs are large).
        // TickRows: a tick-clock companion's own switches (TickPaneRows), decided from the same XML; empty for a classic one.
        // OffersEgg: a pack's main member whose startup member is an egg, so "Arrive as an egg" applies (StartUp.OffersEggArrival
        // reads the pack index, so it is asked once per companion here rather than once per card build).
        // PackMain/PackMembers: a pack's main member, and every other member the library finds for its pack, each listed under
        // its card (N-shimeji-host-02). A main member's entry is dropped on ANY catalog Forget (ForgetStats): its members'
        // files are other ids.
        private sealed class CompanionStats { public int Animations; public int Sounds; public List<Shimeji.TickSettingRow> TickRows = new List<Shimeji.TickSettingRow>(); public bool OffersEgg; public bool PackMain; public List<PackMemberBlock> PackMembers; }
        private static readonly Dictionary<string, CompanionStats> _statsCache = new Dictionary<string, CompanionStats>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Header icons, cached for the same reason and with the same lifetime as <see cref="_statsCache"/>
        /// beside it.
        ///
        /// CompanionThumbnails.GetPng caches the bundled zip, but its MISS path did not, and every imported
        /// Shimeji skin, converted pet and locally authored pet misses. Each miss cost a File.ReadAllText
        /// plus a full XDocument.Parse of animations.xml -- 406 KB for hornet, 158 KB for esheep64 -- on the
        /// UI thread, once per CARD, and Reload() runs from the constructor and after every
        /// Use/Add/Remove/Download/Uninstall, with the control rebuilt on every pane selection.
        ///
        /// MISSES ARE CACHED TOO (a null value is a real entry). A pet whose XML carries no icon, or whose
        /// folder is gone, would otherwise re-parse its whole animations.xml on every rebuild forever --
        /// the expensive case, cached for nothing.
        /// </summary>
        private static readonly Dictionary<string, ImageSource> _iconCache = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);

        /// <summary>The pane's caches follow the catalog's Forget: any writer that rewrites or deletes a pet
        /// file calls CompanionCatalog.Forget, and this is what makes that one call reach the stats and icon
        /// caches too, without src/dotNet having to know about a WPF class (F336).</summary>
        static CompanionsPaneControl()
        {
            CompanionCatalog.Forgotten += ForgetStats;
        }

        /// <summary>
        /// Forget one pet's cached counts, because its animations.xml has just been rewritten. Paired with
        /// <see cref="CompanionCatalog.Forget"/>: both caches are process-lifetime and keyed by id, so an in-process
        /// update leaves the card showing the OLD pet's name and the OLD animation count without them.
        /// </summary>
        internal static void ForgetStats(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            lock (_statsCache)
            {
                _statsCache.Remove(id);
                // A pack's main card is drawn from its members' files too (Codex's review of N-shimeji-host-02, P1): a helper
                // rewritten, removed or installed is another id's Forget, so every main member's entry goes with it.
                var mains = new List<string>();
                foreach (KeyValuePair<string, CompanionStats> e in _statsCache) if (e.Value.PackMain) mains.Add(e.Key);
                foreach (string main in mains) _statsCache.Remove(main);
            }
            // The icon comes out of the same rewritten animations.xml, so it goes stale at exactly the same
            // moment. Forgetting one without the other would leave the card showing the new name and counts
            // beside the old picture.
            lock (_iconCache) { _iconCache.Remove(id); }
        }
        /// <summary>The blocks a pack's main member <paramref name="mainId"/> lists: every other member the library finds for
        /// its pack (CompanionPackIndex.MembersFound), each with its name and its own rows (<paramref name="rowsOf"/>).</summary>
        internal static List<PackMemberBlock> PackMembersOf(string mainId, IEnumerable<PackIndexEntry> candidates,
            Func<string, IList<Shimeji.TickSettingRow>> rowsOf, Func<string, string> nameOf)
        {
            var blocks = new List<PackMemberBlock>();
            foreach (PackIndexEntry e in CompanionPackIndex.MembersFound(candidates, mainId))
            {
                IList<Shimeji.TickSettingRow> rows = rowsOf == null ? null : rowsOf(e.TypeId);
                string name = nameOf == null ? null : nameOf(e.TypeId);
                blocks.Add(new PackMemberBlock
                {
                    Id = e.TypeId, Name = string.IsNullOrEmpty(name) ? e.Facts.Member : name,
                    Rows = rows == null ? new List<Shimeji.TickSettingRow>() : new List<Shimeji.TickSettingRow>(rows),
                });
            }
            return blocks;
        }

        /// <summary>An installed companion's switch rows, read where the app stages it; empty when it cannot be read.</summary>
        private static IList<Shimeji.TickSettingRow> InstalledRowsOf(string id)
        {
            string xml, err;
            if (!CompanionCatalog.TryReadPetXml(id, out xml, out err) || string.IsNullOrEmpty(xml)) return new List<Shimeji.TickSettingRow>();
            return Shimeji.TickPaneRows.ForPetXml(xml);
        }

        private static CompanionStats GetStats(string id)
        {
            lock (_statsCache) { CompanionStats hit; if (_statsCache.TryGetValue(id, out hit)) return hit; }
            var s = new CompanionStats();
            try
            {
                string xml, err;
                if (CompanionCatalog.TryReadPetXml(id, out xml, out err) && !string.IsNullOrEmpty(xml))
                {
                    s.Animations = System.Text.RegularExpressions.Regex.Matches(xml, "<animation\\s").Count;
                    s.Sounds = System.Text.RegularExpressions.Regex.Matches(xml, "<sound\\b").Count;
                    s.TickRows = Shimeji.TickPaneRows.ForPetXml(xml);
                    // Only a document that declares a pack can be a main member; the library's pack facts are read only then.
                    PackHeaderFacts facts = xml.IndexOf("<pack", StringComparison.Ordinal) >= 0 ? PackHeaderFacts.FromHeaderText(xml) : null;
                    if (facts != null && facts.Role == Shimeji.TickPack.RoleMain && !string.IsNullOrEmpty(facts.PackId))
                    {
                        s.PackMain = true;
                        s.PackMembers = PackMembersOf(id, CompanionCatalog.PackCandidatesLocal(), InstalledRowsOf, CompanionCatalog.DisplayNameForId);
                    }
                    // Only a document with a startup can offer it; the pack index is read only then.
                    if (xml.IndexOf("<startup", StringComparison.Ordinal) >= 0 && Program.Mainthread != null)
                        s.OffersEgg = Program.Mainthread.OffersEggArrival(id);
                }
            }
            catch { }
            lock (_statsCache) { _statsCache[id] = s; }
            return s;
        }

        private static ImageSource LoadThumb(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return null;
            // CACHED HERE, not one level down. The first version of this cache sat on the header-icon
            // read (ReadPetHeaderIcon), which is only the MISS path -- so the common case, a bundled
            // thumbnail out of the zip, still cloned up to 256 KB of PNG bytes and ran a full
            // BitmapImage decode per card, per rebuild, on the UI thread. That is once per installed
            // companion (56 of them ship) every time the pane is selected and after every Use, Add,
            // Remove, Download and Uninstall.
            //
            // Both sources produce a FROZEN ImageSource, so one instance is safe to hand to every
            // card, and ForgetStats already drops this entry when a pet's files are rewritten.
            lock (_iconCache)
            {
                ImageSource hit;
                if (_iconCache.TryGetValue(id, out hit)) return hit;
            }
            ImageSource thumb = ReadThumb(id);
            lock (_iconCache) { _iconCache[id] = thumb; }
            return thumb;
        }

        /// <summary>The uncached read, bundled thumbnail first. Separated so the caching above has
        /// exactly one thing to cache.</summary>
        private static ImageSource ReadThumb(string id)
        {
            try
            {
                byte[] png = CompanionThumbnails.GetPng(id);
                if (png != null) return FromPng(png);
                // No bundled thumbnail: installed / converted / authored pets aren't in the zip. Fall back to
                // the pet's OWN header icon so its gallery card isn't blank (every animations.xml carries one).
                // Called directly: a LoadPetHeaderIcon pass-through sat between the two until 2026-09-30,
                // repeating LoadThumb's null check under a comment explaining that it did nothing (F374).
                return ReadPetHeaderIcon(id);
            }
            catch { return null; }
        }

        /// <summary>Decode the &lt;header&gt;&lt;icon&gt; ICO from an installed or bundled pet's animations.xml.
        /// WPF's decoder handles the PNG-in-ICO the Shimeji importer emits as well as ordinary icons; returns
        /// null when there is no such pet folder or no icon. Uncached: LoadThumb owns the cache and has already
        /// missed on this id before calling down.</summary>
        private static ImageSource ReadPetHeaderIcon(string id)
        {
            string xmlPath = FindPetXml(id);
            if (xmlPath == null) return null;
            try
            {
                // Parse from decoded text, not XDocument.Load(path): a converted pet's prolog may declare an
                // encoding that disagrees with its actual bytes (older imports stamped encoding="utf-16" onto a
                // UTF-8 file), and Load honours that declaration and throws. File.ReadAllText detects the real
                // encoding from any BOM (UTF-8 otherwise) and Parse ignores the prolog -- exactly how the app
                // loads pets everywhere else.
                XElement icon = XDocument.Parse(File.ReadAllText(xmlPath)).Descendants().FirstOrDefault(e => e.Name.LocalName == "icon");
                if (icon == null || string.IsNullOrWhiteSpace(icon.Value)) return null;
                byte[] ico = Convert.FromBase64String(icon.Value.Trim());
                using (var ms = new MemoryStream(ico, false))
                {
                    BitmapDecoder decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                    if (decoder.Frames.Count == 0) return null;
                    BitmapFrame frame = decoder.Frames[0];
                    frame.Freeze();
                    return frame;
                }
            }
            catch { return null; }
        }

        private static string FindPetXml(string id)
        {
            foreach (string dir in new[] { AppPaths.LibraryPetsDirectory, AppPaths.BundledPetsDirectory })
            {
                try
                {
                    string p = Path.Combine(dir, id, "animations.xml");
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            return null;
        }

        // Only a pet that actually lives in the writable library can be uninstalled (deleted). Built-in and
        // bundled pets ship with the app and are not the user's to remove. The test is CompanionProvenance.IsInLibrary.

        private void UninstallPet(string id, string name)
        {
            // A catalog-installed companion goes by the proven-files rule (N-shipped-shimeji-tick-01, design 2.2): the app
            // removes only files it can show it wrote and lists everything else, through ONE call that also routes a pack
            // member to its main entry and refuses to guess for a damaged record. Studio-created and hand-placed companions
            // (KindOf NotCatalog) use their own confirmation. A personal link is classified without opening its target.
            bool linked = false;
            try
            {
                string library = AppPaths.LibraryPetsDirectory;
                try { CompanionProvenance.SafeLibraryDirectory(id, library); }
                catch (InvalidDataException ex)
                {
                    _status.Text = "Refused: " + ex.Message;
                    return;
                }
                CatalogEntryKind initial = CatalogTickInstall.KindOfRemovalEntry(id, library, out string refusal);
                if (refusal != null)
                {
                    _status.Text = "Nothing was removed: " + refusal + ".";
                    // A card whose folder has gone since it was painted is stale: list again so it leaves the grid, the
                    // refusal staying on the status line (N-pane-uninstall-missing-card-refresh-01). A link is still there.
                    if (SelectedFolderGone(library, id)) Reload();
                    return;
                }
                if (initial.Kind != CatalogKind.NotCatalog)
                {
                    UninstallCatalogPet(id, name);
                    return;
                }
                string notDeleted;
                CatalogFolderOpen opened = CatalogFiles.OpenFolder(library, id, CatalogFolderAccess.ConfirmRemoval);
                using (CatalogFolder confirmed = opened.Folder)
                {
                    if (confirmed == null)
                    {
                        _status.Text = "Nothing was removed: " + opened.Reason + ".";
                        if (opened.Result == CatalogActResult.AlreadyAbsent) Reload();
                        return;
                    }
                    linked = confirmed.IsDirectoryLink;
                    string plainQuestion = linked ? "Remove the link to “" + name + "” from your companion library? Its target folder and files will be kept."
                        : "Uninstall “" + name + "”? This deletes it from your companion library.";
                    if (!Ask("Uninstall companion")(plainQuestion)) return;
                    if (CatalogTickInstall.KindOfRemovalEntry(id, library, out refusal)?.Kind != CatalogKind.NotCatalog)
                    {
                        _status.Text = refusal != null
                            ? "Nothing was removed: " + refusal + "."
                            : "“" + name + "” changed while you were deciding, so nothing was removed. Uninstall it again.";
                        if (!linked && refusal == null) Reload();
                        return;
                    }
                    // The bridge checks this folder's identity under the library lease before taking any companion off screen.
                    notDeleted = DesktopAICompanion.Plugins.CompanionManagerBridge.DeletePlainFolder(id, library, RemoveFromScreen, confirmed.Identity);
                }
                if (notDeleted != null)
                {
                    _status.Text = "Nothing was removed: " + notDeleted + ".";
                    if (!linked) Reload();
                    return;
                }
                // The file is gone, so the name, icon and counts cached under this id are for a pet that no
                // longer exists; a later reinstall under the same id would have shown the old ones (F249).
                CompanionCatalog.Forget(id);
                _status.Text = "Uninstalled " + name + ".";
            }
            catch (Exception ex)
            {
                _status.Text = "Couldn't uninstall: " + ex.Message;
                if (linked) return;
            }
            Reload();
            // Mirror the download path: an uninstalled catalog pet (one that isn't also bundled) re-appears
            // under "available for download" immediately, instead of only after the next "Check for new companions".
            RenderAvailable(DiffNew());
            PruneUninstalledUpdates();
        }

        /// <summary>Nothing, not even a link, is at the library name <paramref name="id"/> any more. False when that cannot
        /// be told, so a doubt never relists through a link.
        /// ABSENT IS WHAT THE LOOK SAYS IS ABSENT (N-companions-denied-folder-refresh-01, hostfu-1209): Directory.Exists and
        /// File.Exists both answer false for a folder this account may not look at, so a refusal on an inaccessible folder
        /// listed again, and the listing could clear the grid and put its own error over the refusal. Now only a look that
        /// fails with FileNotFound or DirectoryNotFound is gone; access denied, any other failure, or an answer at all keeps
        /// the refusal and the rows.</summary>
        private static bool SelectedFolderGone(string library, string id)
        {
            try
            {
                string path = Path.Combine(library, id);
                (PathLookSeam ?? LookAtPath)(path);
                return false;
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception) { return false; }
        }

        /// <summary>The look at a library name: its attributes, read without following a link (File.GetAttributes). Throws
        /// FileNotFound or DirectoryNotFound when nothing is there.</summary>
        private static void LookAtPath(string path) { File.GetAttributes(path); }

        /// <summary>The self-test's look (N-companions-denied-folder-refresh-01): a deterministic answer for the denied and the
        /// absent case, by throwing what a real look would. Null in the app.</summary>
        internal static Action<string> PathLookSeam;

        /// <summary>Uninstall a catalog-installed companion: exactly ONE call, CatalogTickInstall.Uninstall, which asks once,
        /// removes only the files the app can show it wrote, and lists the rest. When removing an existing animations.xml,
        /// the engine retires its type after proving its bytes through the handle used for removal.
        /// This renders what it did and touches no file of its own.</summary>
        private void UninstallCatalogPet(string id, string name)
        {
            string library = AppPaths.LibraryPetsDirectory;
            TickInstallOutcome outcome = CatalogTickInstall.Uninstall(id, name, library, Ask("Uninstall companion"),
                new CatalogSeams { BeforeTypeRemoved = RemoveFromScreen });
            foreach (string removed in outcome.Removed) CompanionCatalog.Forget(removed);
            _status.Text = CatalogTickInstall.StatusText(name, outcome);
            // Every result that leaves something behind is shown in full, an uninstall that stopped part way included
            // (Codex B's round-two review: its list was collected and never shown).
            if (outcome.Damaged || outcome.Left.Count > 0 || outcome.StillInstalled || (!outcome.Complete && outcome.Error != null))
                Inform("Uninstall companion", CatalogTickInstall.ResultText(name, outcome, library));
            Reload();
            RenderAvailable(DiffNew());
            PruneUninstalledUpdates();
        }

        /// <summary>
        /// The built-in card's icon, cached under <see cref="CompanionCatalog.BuiltInPetId"/> (F365).
        /// LoadThumb caches its MISS for that id -- the thumbnail zip has no esheep.png -- which is right
        /// for a library pet and meant this card alone re-ran LoadAppIcon on every rebuild: one fresh Icon
        /// (a live HICON, left to the finalizer), one PNG encode and one decode per pane visit and per
        /// Use/Add/Remove press. A hit REPLACES the null entry; FromPng returns a frozen image, so sharing
        /// one instance across cards is safe, and ForgetStats never targets the built-in id.
        /// </summary>
        private static ImageSource LoadAppIconCached()
        {
            lock (_iconCache)
            {
                ImageSource hit;
                if (_iconCache.TryGetValue(CompanionCatalog.BuiltInPetId, out hit) && hit != null) return hit;
            }
            ImageSource icon = LoadAppIcon();
            if (icon != null) lock (_iconCache) { _iconCache[CompanionCatalog.BuiltInPetId] = icon; }
            return icon;
        }

        /// <summary>Fallback thumbnail for the built-in eSheep (not present in the thumbnail zip): the app
        /// icon. The resource accessor materialises a NEW Icon on every read (ResourceManager caches only
        /// primitive-typed resources), so it is disposed here rather than left for the finalizer (F365).</summary>
        private static ImageSource LoadAppIcon()
        {
            try
            {
                using (System.Drawing.Icon icon = DesktopAICompanion.Properties.Resources.icon)
                using (var bmp = icon.ToBitmap())
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    return FromPng(ms.ToArray());
                }
            }
            catch { return null; }
        }

        private static ImageSource FromPng(byte[] png)
        {
            if (png == null || png.Length == 0) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(png, false);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
    }
}
