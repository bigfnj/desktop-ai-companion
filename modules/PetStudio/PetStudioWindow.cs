using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DesktopAICompanion.ModuleKit;
using DesktopAICompanion.Modules;
using DesktopAICompanion.Tools.ShimejiConvert;
using DesktopAICompanion.Tools.ShimejiConvert.Emit;
using DesktopAICompanion.Tools.ShimejiConvert.Shimeji;

namespace DesktopAICompanion.PetStudioModule
{
    /// <summary>
    /// The studio window. Built in code rather than XAML to match the host's own WPF panes, and because a
    /// module with a .xaml would need its own build/resource plumbing for one window.
    ///
    /// Layout is one split view: the pet's XML on the left (editable, and the source of truth for preview /
    /// install / save), and on the right a compact report, a colour-coded reachability map of every animation,
    /// and a detail panel that shows the selected animation's sprite frames and where it can go next. Nothing
    /// here decides anything — analysis is PetAnalyzer's job and every pet operation goes through ICompanionManager,
    /// so this file is layout plus wiring.
    /// </summary>
    internal sealed class PetStudioWindow : Window
    {
        private readonly IHost _host;
        private readonly ICompanionManager _pets;
        private readonly IModuleSettings _settings;
        // Built in the constructor, not here: it needs _host, and a field initializer runs BEFORE the
        // constructor body assigns it.
        private readonly PetStudioTheme _theme;

        // Top / bottom bars.
        private readonly TextBlock _path = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };

        // A dropdown of installed pets, so an author can analyze one the user already has without hunting down
        // its animations.xml. Filled from ICompanionManager.InstalledTypes(); the XML comes back via
        // ICompanionManager.TryReadTypeXml (host 1.8.0+), which reaches the bundled + built-in pets a module cannot.
        private readonly ComboBox _installedPicker = new ComboBox { MinWidth = 190, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        private bool _suppressPickerEvent;
        private readonly TextBox _installId = new TextBox { Width = 150, VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        private readonly Button _installButton = new Button { Content = "Install this companion…", Padding = new Thickness(10, 3, 10, 3), IsEnabled = false, Margin = new Thickness(6, 0, 0, 0) };
        private readonly Button _previewButton = new Button { Content = "Preview on my desktop", Padding = new Thickness(10, 3, 10, 3), IsEnabled = false };
        // Play the animation currently selected in the map ON the live preview, so an author can watch a
        // jump or a fall happen on the desktop instead of waiting for the pet's own transitions to choose it.
        // Needs BOTH a live preview and a selection, which is why it is disabled by default and re-evaluated
        // from one place (RefreshPlayOnPreview) rather than at each of the four sites that can change either.
        private readonly Button _playOnPreviewButton = new Button { Content = "Preview highlighted action", Padding = new Thickness(10, 3, 10, 3), IsEnabled = false, Margin = new Thickness(6, 0, 0, 0) };
        private readonly Button _removeButton = new Button { Content = "Remove preview", Padding = new Thickness(10, 3, 10, 3), IsEnabled = false, Margin = new Thickness(6, 0, 0, 0) };
        private readonly TextBlock _status = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

        // Left: the editable XML, plus its actions.
        private readonly TextBox _editor = new TextBox
        {
            AcceptsReturn = true,
            AcceptsTab = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new FontFamily("Consolas"),
            IsInactiveSelectionHighlightEnabled = true,
        };
        private readonly Button _reanalyzeButton = new Button { Content = "Re-analyze", Padding = new Thickness(10, 3, 10, 3) };
        private readonly Button _saveButton = new Button { Content = "Save", Padding = new Thickness(10, 3, 10, 3), IsEnabled = false, Margin = new Thickness(6, 0, 0, 0) };

        // Right: report / map / detail.
        private readonly TextBlock _reportText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        // Shimeji import: a residue/"what didn't convert" readout, shown only after an import.
        private readonly TextBlock _importLossText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        private UIElement _importLossSection;
        internal const string LastSkinDirKey = "lastSkinDir";
        private string _extractedTemp;   // a .zip skin extracted here for the session; deleted on close

        // The pack report (1.3.0), shown only while a whole-pack import's result is loaded. _pack is the converter's
        // whole result, _packOptions the explicit options it was given (the report's role column reads them), and
        // _packTitle the name the installed ids start with. While _pack is set the editor holds ONE member, read-only,
        // and the single "Install this companion…" is withheld: a member installed on its own has no pack to belong
        // to, so the pack installs whole through "Install pack" or not at all. UI thread only, like every field here.
        private PackConversionResult _pack;
        private PackConversionOptions _packOptions;
        private string _packTitle;
        private UIElement _packSection;
        private readonly TextBlock _packSummary = new TextBlock { TextWrapping = TextWrapping.Wrap };
        // The summary as LoadPackReport wrote it, so Install pack can add its outcome below it once rather than once per
        // click (N-audit-1106-317).
        private string _packSummaryBase = "";
        private readonly ListBox _packMembers = new ListBox { MaxHeight = 150, Margin = new Thickness(0, 4, 0, 0) };
        private readonly Button _installPackButton = new Button { Content = "Install pack", Padding = new Thickness(10, 3, 10, 3), IsEnabled = false };
        private readonly Button _previewPackButton = new Button { Content = "Preview pack", Padding = new Thickness(10, 3, 10, 3), IsEnabled = false, Margin = new Thickness(6, 0, 0, 0) };
        // Decision 64: offered only after a strict refusal recovery can lift (PackImport.OffersRecovery); the only path
        // that converts with RecoverMissingNext. _packRoot is the folder the report's pack was converted from.
        private readonly Button _recoverPackButton = new Button { Content = PackImport.RecoveryAction, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0), Visibility = Visibility.Collapsed };
        private string _packRoot;
        private const string PreviewPackTip =
            "Previews the whole pack on your desktop: the main member arrives as the pack starts it (an egg hatches), and " +
            "its transforms and births reach the pack's other members, inside the preview only. Nothing is installed.";
        // Set by PickSkin when the author pressed "Import all as a pack"; read and cleared by the import core around
        // SelectSkin, whose rule (one skin converts unasked unless it is laid out as a pack) is the one the self-test
        // pins. UI thread only.
        private bool _pickedAsPack;
        // The name the author chose for this import: the folder's, or the zip's without ".zip". The pack title when
        // the pack is the import root itself, which on the zip path is this module's extraction tree. Cleared when the
        // import ends, so a later hand-off never inherits it.
        private string _importTitle;
        private readonly WrapPanel _map = new WrapPanel { Orientation = Orientation.Horizontal };
        private readonly TextBlock _detailTitle = new TextBlock { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        private readonly TextBlock _detailStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        // What the selected animation DOES, in prose. The reachability verdict above it says whether it can
        // play; this says what happens when it does.
        private readonly TextBlock _capabilityText = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), FontWeight = FontWeights.SemiBold };
        private readonly TextBlock _framesInfo = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        private readonly Image _frameImage = new Image { Stretch = Stretch.Uniform, Height = 96, HorizontalAlignment = HorizontalAlignment.Left };
        private readonly Button _playButton = new Button { Content = "▶ Play", Padding = new Thickness(8, 2, 8, 2), IsEnabled = false, VerticalAlignment = VerticalAlignment.Center };
        private readonly StackPanel _frameStrip = new StackPanel { Orientation = Orientation.Horizontal };
        private readonly StackPanel _transitions = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
        private Border _framePreviewBox;

        // A one-line tally of what the pet's animations DO, under the reachability legend.
        private readonly TextBlock _census = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), FontSize = 11 };

        // The last graph the validator ACCEPTED, by id: the map's chips, the detail pane and the timeline all
        // read it. A rejected text has no graph, so RenderMap leaves this and _capabilities standing while the
        // report pane says why (the timeline built against it keeps its colours and drops nothing), and rebuilds
        // both on the next valid analysis (RA-145).
        private readonly Dictionary<int, AnimNode> _nodesById = new Dictionary<int, AnimNode>();
        // Capability per animation id, recomputed whole on each valid analyze. Not derivable per node: see
        // CapabilityOf.
        private Dictionary<int, AnimCapability> _capabilities = new Dictionary<int, AnimCapability>();
        private readonly Dictionary<int, Border> _chipsById = new Dictionary<int, Border>();
        private Border _selectedChip;

        // Clickable legend filters: each colour category can be shown or hidden in the map.
        private FrameworkElement _swatchRoot, _swatchReachable, _swatchDead;
        private bool _showRoot = true, _showReachable = true, _showDead = true;

        private readonly DispatcherTimer _reanalyzeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        private bool _suppressReanalyze;

        // BUG-012 (F155): the analysis runs on a pool thread. Same shape as AiBrainModule.BeginVramProbe and
        // FortunesModule.RebuildEngineAsync: an Interlocked single-flight gate, Task.Run, and a generation
        // the continuation compares so a result a newer request overtook is dropped unrendered. One addition
        // those two do not need: a request that arrives while one is in flight is REMEMBERED and run when
        // the flight lands, because the text it describes is newer than the one being analyzed and nothing
        // else would analyze it (the probes re-run on their own schedule; this runs when the author stops
        // typing). Both rerun fields are touched on the UI thread only.
        private int _analyzeGeneration;
        private int _analyzeInFlight;
        private bool _analyzeRerun;
        private string _analyzeRerunPrefix;
        // Set first in the Closed handler. A close is the one overtaking event the generation did not count:
        // the analysis in flight resumed on the dispatcher and rebuilt the map of a window that was gone, once
        // plus one queued rerun, and a conversion that landed after Close analyzed a pet nobody would see. The
        // three continuations that can land here (BeginAnalyze, LoadConvertedIntoEditor, RunDebugPet) test it
        // before touching the window (RA-140). UI thread only, like the rerun fields.
        private bool _closed;

        private readonly DispatcherTimer _playTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        private readonly List<BitmapSource> _playFrames = new List<BitmapSource>();
        private int _playIndex;

        private string _openedPath;
        private PetSprite _sprite;
        private string _spriteKey;
        // F-A25: the primary sheet's whole base64 the current sprite was decoded from, compared exactly (SameSprite).
        private string _spritePrimary;
        // The further pages' base64 text the current sprite was decoded from, compared exactly at the next analysis
        // (SamePages): a key of their lengths missed an edit that kept a page's encoded length.
        private readonly List<string> _spritePages = new List<string>();
        // Whether the graph on the map (the last accepted one) is a tick-clock companion's, for the detail pane's words
        // and the "Preview highlighted action" button.
        private bool _tickClock;
        private const string TickClockPlayRefusal =
            "A companion on the Shimeji runtime picks its own behaviours, so the preview cannot be asked to play one by name.";
        private ICompanionPreview _preview;
        // The map node the author last clicked, kept so "Preview highlighted action" knows WHAT to play.
        // The detail pane already renders this node, but it rendered it straight into TextBlocks and kept
        // no reference, so the selection was visible and not readable.
        private AnimNode _selectedNode;
        // The behaviour debugger. Built in the constructor because it needs the theme and callbacks into this
        // window, and read by MakeChip (which makes every map chip a drag source for it).
        private TimelinePane _timeline;

        internal PetStudioWindow(IHost host)
        {
            _host = host;
            // The static orphan sweep's log target, which it cannot reach through an instance (see _sweepHost).
            if (host != null) Volatile.Write(ref _sweepHost, host);
            _pets = host != null ? host.GetCompanionManager("petstudio") : null;
            _settings = host != null ? host.GetSettings("petstudio") : null;
            // Ask the host which theme it is presenting; it owns the light/dark/system preference.
            _theme = PetStudioTheme.Current(host);

            // Muted text (path / status / detail status) tracks the theme so it stays readable on dark chrome.
            _path.Foreground = _theme.Muted;
            _status.Foreground = _theme.Muted;
            _detailStatus.Foreground = _theme.Muted;
            _framesInfo.Foreground = _theme.Muted;

            Title = "Companion Studio";
            Width = 1240;
            Height = 720;
            MinWidth = 900;
            MinHeight = 480;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            _skinPicker = PickSkin;
            _reanalyzeButton.Click += delegate { Analyze(); };
            _saveButton.Click += delegate { Save(); };
            _editor.TextChanged += delegate { OnEditorChanged(); };
            _reanalyzeTimer.Tick += delegate { _reanalyzeTimer.Stop(); Analyze(); };
            _playTimer.Tick += delegate { StepPlay(); };
            _playButton.Click += delegate { TogglePlay(); };

            _timeline = new TimelinePane(
                _theme,
                delegate { return _nodesById; },
                delegate { return _editor.Text ?? ""; },
                SetStatus,
                RunDebugPet,
                RemovePreview);

            var root = new DockPanel { LastChildFill = true, Margin = new Thickness(10) };
            UIElement topBar = BuildTopBar();
            UIElement bottomBar = BuildBottomBar();
            DockPanel.SetDock(topBar, Dock.Top);
            DockPanel.SetDock(bottomBar, Dock.Bottom);
            root.Children.Add(topBar);
            root.Children.Add(bottomBar);
            // The timeline is docked BELOW the split and above the status bar, which is where a timeline
            // belongs and also what keeps it out of the three resizable columns: it is per-pet, not per-column.
            DockPanel.SetDock(_timeline.Root, Dock.Bottom);
            root.Children.Add(_timeline.Root);
            root.Children.Add(BuildSplit());
            Content = root;
            _theme.Apply(this);   // paint to match the host; a theme change takes effect on the next open

            ResetDetail();
            if (_pets == null)
                SetStatus("No companion service available — Companion Studio needs the Companions permission.");
            else
                SetStatus("Open a pet's animations.xml to begin.");

            // The tree an earlier window deferred (see ForgetExtractedWithoutDeleting) is collected by
            // nothing else, so the sweep runs when a window opens and again on every load path (F160).
            BeginOrphanSweep();

            // The delete is CONDITIONAL here, and that is the same hazard the second-Import guard in
            // ImportShimejiZip exists for: it is a recursive Directory.Delete of the tree a background
            // extraction or conversion may still be writing or reading. Since 1.1.9 the window stays
            // responsive during a conversion, and a responsive window is one you can close as well as
            // click again -- and PetStudioModule.Shutdown closes it too, so app exit during an import
            // arrives here as well. Since 1.1.18 the zip path holds _importing through its extraction
            // too (F158), so a close mid-extraction takes the Forget branch as a close mid-conversion did.
            //
            // Deliberately LEAVES the directory rather than deleting it under the converter. That is
            // the safe side of an uncertainty I did not reproduce: the cost of not deleting is a temp
            // directory the next window's sweep picks up, while the cost of deleting is an opaque IO
            // failure in the conversion the user is waiting on. The delete itself runs on a pool
            // thread (F159); at app exit it may not finish, which lands on the same safe side.
            Closed += delegate
            {
                // FIRST, before anything else here (RA-140): the flag every continuation tests, then the
                // generation bump that makes the analysis in flight a result a newer request overtook, so it
                // renders nothing, and the queued rerun cleared with it, or it would open a fresh flight with a
                // fresh generation and render THAT into the dead window.
                _closed = true;
                Interlocked.Increment(ref _analyzeGeneration);
                _analyzeRerun = false;
                _analyzeRerunPrefix = null;
                _playTimer.Stop();
                _reanalyzeTimer.Stop();
                RemovePreview();
                if (_importing) ForgetExtractedWithoutDeleting();
                else BeginDeleteExtracted();
            };
        }

        // ---- layout ----

        // Each bar is built once, by the constructor. The `if (_topBar != null) return _topBar;` memoisation
        // that stood on both builders, with the two fields behind it, guarded a second call nothing made (F156).
        private UIElement BuildTopBar()
        {
            var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 8), LastChildFill = true };

            var right = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            right.Children.Add(new TextBlock { Text = "install as:", VerticalAlignment = VerticalAlignment.Center, Foreground = _theme.Muted });
            right.Children.Add(_installId);
            _installButton.Click += delegate { Install(); };
            right.Children.Add(_installButton);
            DockPanel.SetDock(right, Dock.Right);
            bar.Children.Add(right);

            var left = new StackPanel { Orientation = Orientation.Horizontal };
            var openButton = new Button { Content = "Open animations.xml…", Padding = new Thickness(10, 3, 10, 3) };
            openButton.Click += delegate { OpenFile(); };
            left.Children.Add(openButton);
            var importButton = new Button { Content = "Import skin folder…", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0) };
            importButton.Click += delegate { ImportShimeji(); };
            left.Children.Add(importButton);
            var importZipButton = new Button { Content = "Import .zip…", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0) };
            importZipButton.Click += delegate { ImportShimejiZip(); };
            left.Children.Add(importZipButton);
            _installedPicker.DropDownOpened += delegate { PopulateInstalledPicker(); };
            _installedPicker.SelectionChanged += delegate { OnInstalledPicked(); };
            left.Children.Add(_installedPicker);
            PopulateInstalledPicker();
            left.Children.Add(new TextBlock { Text = "  ", Width = 8 });
            left.Children.Add(_path);
            bar.Children.Add(left);
            return bar;
        }

        private UIElement BuildBottomBar()
        {
            var bar = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = true };

            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            _previewButton.Click += delegate { Preview(); };
            _playOnPreviewButton.Click += delegate { PlaySelectedOnPreview(); };
            _removeButton.Click += delegate { RemovePreview(); };
            buttons.Children.Add(_previewButton);
            buttons.Children.Add(_playOnPreviewButton);
            buttons.Children.Add(_removeButton);
            DockPanel.SetDock(buttons, Dock.Left);
            bar.Children.Add(buttons);

            _status.Margin = new Thickness(16, 0, 0, 0);
            bar.Children.Add(_status);
            return bar;
        }

        private UIElement BuildSplit()
        {
            // Three resizable columns: the XML, the report + reachability map, and the selected animation.
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4, GridUnitType.Star), MinWidth = 220 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5, GridUnitType.Star), MinWidth = 240 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4, GridUnitType.Star), MinWidth = 220 });

            AddColumn(grid, 0, Section("Companion XML", BuildEditorPane()), 0);
            ColumnSplitter(grid, 1);
            AddColumn(grid, 2, BuildReportMapColumn(), 10);
            ColumnSplitter(grid, 3);
            AddColumn(grid, 4, Section("Selected animation", BuildDetail()), 10);

            return grid;
        }

        private static void AddColumn(Grid grid, int column, UIElement pane, double leftMargin)
        {
            var fe = pane as FrameworkElement;
            if (fe != null) fe.Margin = new Thickness(leftMargin, fe.Margin.Top, fe.Margin.Right, fe.Margin.Bottom);
            Grid.SetColumn(pane, column);
            grid.Children.Add(pane);
        }

        /// <summary>A splitter in <paramref name="column"/>, added to the grid. The column used to be passed
        /// here and ignored while both callers set it themselves on the returned splitter (F156).</summary>
        private static void ColumnSplitter(Grid grid, int column)
        {
            var splitter = new GridSplitter { Width = 6, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Stretch, Background = Brushes.Transparent };
            Grid.SetColumn(splitter, column);
            grid.Children.Add(splitter);
        }

        private UIElement BuildReportMapColumn()
        {
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                     // report
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                     // pack (pack import only)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });                     // import loss (import only)
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // map

            _reportText.Text = "No companion loaded yet.";
            var report = Section("Report", _reportText);
            Grid.SetRow(report, 0);
            grid.Children.Add(report);

            // The pack report: the verdict, one row per member (clicking one opens it in the editor, read-only), and the
            // two pack actions. Collapsed until a pack import lands (LoadPackReport) and again when anything else loads.
            var packActions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            _installPackButton.Click += delegate { InstallPackClicked(); };
            _previewPackButton.Click += delegate { PreviewPack(); };
            _previewPackButton.ToolTip = PreviewPackTip;
            ToolTipService.SetShowOnDisabled(_previewPackButton, true);
            _installPackButton.ToolTip = "Installs every member of the pack. Offered only when the converter accepted the whole pack.";
            ToolTipService.SetShowOnDisabled(_installPackButton, true);
            _recoverPackButton.Click += delegate { RecoverPackClicked(); };
            _recoverPackButton.ToolTip = "Converts the pack again, dropping each next entry that names a behaviour the pack does not define. "
                + "Every dropped entry is listed in this report before you install.";
            packActions.Children.Add(_installPackButton);
            packActions.Children.Add(_previewPackButton);
            packActions.Children.Add(_recoverPackButton);
            _packMembers.SelectionChanged += delegate { OnPackMemberPicked(); };
            var packPanel = new StackPanel();
            packPanel.Children.Add(_packSummary);
            packPanel.Children.Add(_packMembers);
            packPanel.Children.Add(packActions);
            _packSection = Section("Pack", packPanel);
            _packSection.Visibility = Visibility.Collapsed;
            Grid.SetRow(_packSection, 1);
            grid.Children.Add(_packSection);

            var importLossScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 200, Content = _importLossText };
            _importLossSection = Section("Import loss (what didn't convert)", importLossScroll);
            _importLossSection.Visibility = Visibility.Collapsed;
            Grid.SetRow(_importLossSection, 2);
            grid.Children.Add(_importLossSection);

            var mapArea = new DockPanel { LastChildFill = true };
            var legend = BuildLegend();
            DockPanel.SetDock(legend, Dock.Bottom);
            mapArea.Children.Add(legend);
            var mapScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _map };
            mapArea.Children.Add(mapScroll);
            var mapSection = Section("Reachability map", mapArea);
            Grid.SetRow(mapSection, 3);
            grid.Children.Add(mapSection);

            return grid;
        }

        private UIElement BuildEditorPane()
        {
            var dock = new DockPanel { LastChildFill = true };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            actions.Children.Add(_reanalyzeButton);
            actions.Children.Add(_saveButton);
            DockPanel.SetDock(actions, Dock.Bottom);
            dock.Children.Add(actions);
            dock.Children.Add(_editor);
            return dock;
        }

        private UIElement BuildDetail()
        {
            var panel = new StackPanel();
            panel.Children.Add(_detailTitle);
            panel.Children.Add(_detailStatus);
            panel.Children.Add(_capabilityText);
            panel.Children.Add(_framesInfo);

            RenderOptions.SetBitmapScalingMode(_frameImage, BitmapScalingMode.NearestNeighbor);
            _framePreviewBox = new Border
            {
                Background = _theme.PreviewBg,
                BorderBrush = _theme.Border,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6),
                Margin = new Thickness(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Visibility = Visibility.Collapsed,
                Child = _frameImage,
            };
            var previewRow = new StackPanel { Orientation = Orientation.Horizontal };
            previewRow.Children.Add(_framePreviewBox);
            _playButton.Margin = new Thickness(8, 6, 0, 0);
            _playButton.VerticalAlignment = VerticalAlignment.Bottom;
            previewRow.Children.Add(_playButton);
            panel.Children.Add(previewRow);

            var stripScroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Margin = new Thickness(0, 6, 0, 0),
                Content = _frameStrip,
            };
            panel.Children.Add(stripScroll);
            panel.Children.Add(_transitions);

            return new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel };
        }

        private UIElement BuildLegend()
        {
            var legend = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            _swatchRoot = Swatch(_theme.RootFill, _theme.RootStroke, "root",
                "Entry animations the engine can start in directly (drag / fall / kill / sync, or a spawn). Click to show/hide.",
                () => ToggleFilter("root"));
            _swatchReachable = Swatch(_theme.LiveFill, _theme.LiveStroke, "reachable",
                "Reached by a transition from a root. Click to show/hide.", () => ToggleFilter("reachable"));
            _swatchDead = Swatch(_theme.DeadFill, _theme.DeadStroke, "never plays",
                "Unreachable — nothing leads here. Click to show/hide.", () => ToggleFilter("dead"));
            legend.Children.Add(_swatchRoot);
            legend.Children.Add(_swatchReachable);
            legend.Children.Add(_swatchDead);
            legend.Children.Add(new TextBlock { Text = "(click to filter)", Foreground = _theme.Muted, FontStyle = FontStyles.Italic, VerticalAlignment = VerticalAlignment.Center });

            // The census sits under the colour legend rather than beside it: the colours say whether an
            // animation CAN play, the badges say what it does, and conflating the two rows would suggest they
            // are the same axis.
            var stack = new StackPanel();
            stack.Children.Add(legend);
            stack.Children.Add(_census);
            return stack;
        }

        /// <summary>
        /// What one animation does, from the classification computed for the WHOLE pet.
        ///
        /// Per-pet rather than per-node because the answer is not local: a jump and a wall climb are
        /// indistinguishable by velocity, and only the graph knows which border edge put the pet there.
        /// Recomputed on each analyze and cached, so a chip and the detail panel cannot disagree.
        /// </summary>
        private AnimCapability CapabilityOf(AnimNode node)
        {
            AnimCapability capability;
            if (node != null && _capabilities.TryGetValue(node.Id, out capability)) return capability;
            return AnimCapability.Idle;
        }

        /// <summary>Fill the badge census under the map, so "which of these 31 is the jump" is answerable at a
        /// glance instead of by reading every chip.</summary>
        private void RenderCensus(PetReport report)
        {
            _census.Inlines.Clear();
            if (report == null || report.Nodes.Count == 0) return;
            _census.Inlines.Add(new System.Windows.Documents.Run("what they do:  ") { Foreground = _theme.Muted });
            bool first = true;
            // _capabilities was computed by RenderMap immediately before this call, so the census reuses
            // it rather than classifying the whole pet a second time on every 750 ms debounce.
            foreach (KeyValuePair<AnimCapability, int> kv in AnimCapabilities.Census(report.Nodes, _capabilities))
            {
                string badge = AnimCapabilities.Badge(kv.Key);
                string text = (badge.Length > 0 ? badge : "in place") + " " + kv.Value;
                _census.Inlines.Add(new System.Windows.Documents.Run((first ? "" : "  ·  ") + text)
                {
                    Foreground = badge.Length > 0 ? _theme.Text : _theme.Muted,
                    FontWeight = badge.Length > 0 ? FontWeights.SemiBold : FontWeights.Normal,
                });
                first = false;
            }
        }

        private FrameworkElement Swatch(Brush fill, Brush stroke, string label, string tooltip, Action onClick)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 14, 0),
                Background = Brushes.Transparent,   // makes the whole row hit-testable, not just its children
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = tooltip,
            };
            row.Children.Add(new Border { Width = 12, Height = 12, Background = fill, BorderBrush = stroke, BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock { Text = " " + label, Foreground = _theme.Muted, VerticalAlignment = VerticalAlignment.Center });
            row.MouseLeftButtonUp += delegate { onClick(); };
            return row;
        }

        /// <summary>Toggle a colour category's visibility in the map, dimming its legend swatch when hidden.</summary>
        private void ToggleFilter(string category)
        {
            if (category == "root") _showRoot = !_showRoot;
            else if (category == "reachable") _showReachable = !_showReachable;
            else _showDead = !_showDead;

            if (_swatchRoot != null) _swatchRoot.Opacity = _showRoot ? 1.0 : 0.35;
            if (_swatchReachable != null) _swatchReachable.Opacity = _showReachable ? 1.0 : 0.35;
            if (_swatchDead != null) _swatchDead.Opacity = _showDead ? 1.0 : 0.35;

            ApplyMapFilter();
        }

        /// <summary>Show or hide each chip per the current category filters. Chips keep their identity, so a
        /// selection and its detail survive a filter change.</summary>
        private void ApplyMapFilter()
        {
            foreach (KeyValuePair<int, Border> kv in _chipsById)
            {
                AnimNode node;
                if (!_nodesById.TryGetValue(kv.Key, out node)) continue;
                bool show = !node.IsReachable ? _showDead : (node.IsRoot ? _showRoot : _showReachable);
                kv.Value.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        /// <summary>A titled block: a bold caption over its content, filling the rest.</summary>
        private static UIElement Section(string title, UIElement content)
        {
            var dock = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 0, 6) };
            var caption = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
            DockPanel.SetDock(caption, Dock.Top);
            dock.Children.Add(caption);
            dock.Children.Add(content);
            return dock;
        }

        // ---- open / edit / save ----

        private void OpenFile()
        {
            // Refused like a second Import (F163): the conversion in flight lands in the editor when it
            // finishes, and whatever was opened meanwhile would be replaced without a word.
            if (_importing) { SetStatus(StillConverting); return; }
            BeginOrphanSweep();
            try
            {
                // Own the dialog here rather than call host.PickFilesToOpen: Companion Studio is the one module
                // that already carries a UI framework, and only a self-owned dialog lets it set the starting
                // directory to the author's pet library (or wherever they last worked).
                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Open a pet's animations.xml",
                    Filter = "Pet XML (*.xml)|*.xml|All files (*.*)|*.*",
                    CheckFileExists = true,
                    InitialDirectory = InitialOpenDir(),
                };
                if (dialog.ShowDialog(this) != true) return;

                string path = dialog.FileName;
                // READ FIRST, then adopt. These four assignments used to run before File.ReadAllText, so a
                // file that could not be opened (another process holding it with FileShare.None) left the
                // editor showing the PREVIOUS file's content while _openedPath pointed at the new one. The
                // next Save then wrote the old content over the file it had just failed to read, and said it
                // had saved. The catch below only writes a status line, which is what made it survivable
                // enough to ship.
                string text = File.ReadAllText(path);
                ClosePackReport();              // an opened file is not a pack member: editable, and installable alone
                _openedPath = path;
                _path.Text = path;
                _installId.Text = SuggestId(path);
                _saveButton.IsEnabled = true;
                HideImportLoss();               // the loss readout belongs to an import, not an opened file
                RememberOpenDir(path);
                SetEditorText(text);
                Analyze();
            }
            catch (Exception ex)
            {
                _reportText.Text = "";
                SetStatus("Couldn't read that file: " + ex.Message);
            }
        }

        /// <summary>Set the editor text without kicking off the debounced re-analyze (the caller analyzes).</summary>
        private void SetEditorText(string text)
        {
            _suppressReanalyze = true;
            try { _editor.Text = text ?? ""; }
            finally { _suppressReanalyze = false; }
        }

        // Fill the installed-pet dropdown from the host. A leading placeholder keeps "nothing chosen" distinct
        // from a real pet; the picker is disabled when the Companions permission (hence the pet service) is absent or
        // nothing is installed. Called at build time and again whenever the list drops open, so a pet installed
        // while the window is up shows up without a reopen.
        private void PopulateInstalledPicker()
        {
            _suppressPickerEvent = true;
            try
            {
                _installedPicker.Items.Clear();
                _installedPicker.Items.Add(new ComboBoxItem { Content = "Analyze installed companion…", Tag = null });
                _installedPicker.SelectedIndex = 0;
                IReadOnlyList<CompanionTypeInfo> types = null;
                if (_pets != null) { try { types = _pets.InstalledTypes(); } catch { types = null; } }
                if (types != null)
                    foreach (CompanionTypeInfo t in types)
                    {
                        if (t == null || string.IsNullOrEmpty(t.TypeId)) continue;
                        string label = string.IsNullOrWhiteSpace(t.DisplayName) ? t.TypeId : t.DisplayName;
                        if (t.IsBuiltIn) label += " (built-in)";
                        _installedPicker.Items.Add(new ComboBoxItem { Content = label, Tag = t.TypeId });
                    }
                _installedPicker.IsEnabled = _installedPicker.Items.Count > 1;
            }
            finally { _suppressPickerEvent = false; }
        }

        // Load the chosen installed pet's animations.xml into the editor and analyze it. Reading goes through the
        // host (TryReadTypeXml), so a bundled or built-in pet the module cannot open on disk still works.
        private void OnInstalledPicked()
        {
            if (_suppressPickerEvent) return;
            ComboBoxItem item = _installedPicker.SelectedItem as ComboBoxItem;
            string id = item != null ? item.Tag as string : null;
            if (string.IsNullOrEmpty(id) || _pets == null) return;
            if (_importing)
            {
                // Refused like a second Import (F163), and the dropdown is put back so it does not show
                // a pet the editor does not hold.
                SetStatus(StillConverting);
                _suppressPickerEvent = true;
                try { _installedPicker.SelectedIndex = 0; }
                finally { _suppressPickerEvent = false; }
                return;
            }
            BeginOrphanSweep();
            string xml, error, installId;
            if (!StudioInstall.ReadPicked(_pets, id, out installId, out xml, out error))
            {
                SetStatus("Couldn't read '" + id + "': " +
                    (string.IsNullOrWhiteSpace(error) ? "not found." : error));
                return;
            }
            HideImportLoss();               // an installed pet carries no import-loss report
            ClosePackReport();
            // The editor no longer holds the file that was open, so neither may Save. Without this the path
            // survived the swap and Save wrote the INSTALLED pet's XML over the author's own file, atomically,
            // reporting the victim's path back as a success -- with no partial file left to recover from.
            // LoadConvertedIntoEditor already does exactly this for the import path, and says why.
            _openedPath = null;
            _installId.Text = installId;
            _path.Text = "Installed: " + id;
            // Save is offered, as the two sibling loaders offer it: with _openedPath null it prompts for a
            // path, so an author who picks an installed pet and edits it can keep the edit. Until 1.1.18 this
            // button kept whatever state history had left it -- disabled in a fresh window, enabled if any
            // file had been opened earlier -- so the same action saved or did not depending on what came
            // before it (F157).
            _saveButton.IsEnabled = true;
            SetEditorText(xml);
            Analyze();
        }

        private void OnEditorChanged()
        {
            if (_suppressReanalyze) return;
            _reanalyzeTimer.Stop();
            _reanalyzeTimer.Start();   // re-analyze once the typing settles
        }

        private void Save()
        {
            string path = _openedPath;
            if (string.IsNullOrEmpty(path))
            {
                var dialog = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "Save animations.xml",
                    Filter = "Pet XML (*.xml)|*.xml|All files (*.*)|*.*",
                    FileName = "animations.xml",
                    InitialDirectory = InitialOpenDir(),
                };
                if (dialog.ShowDialog(this) != true) return;
                path = dialog.FileName;
            }
            try
            {
                // ModuleKit's durable write: temp file in the same directory, flushed through, then swapped
                // over the destination, so a crash mid-save can never truncate the author's pet.
                if (!AtomicFile.TryWriteAllText(path, _editor.Text ?? "", null))
                    throw new IOException("The file could not be written.");
                _openedPath = path;
                _path.Text = path;
                _saveButton.IsEnabled = true;
                RememberOpenDir(path);
                SetStatus("Saved to " + path);
            }
            catch (Exception ex)
            {
                SetStatus("Couldn't save: " + ex.Message);
            }
        }

        /// <summary>Where the Open dialog should start: the folder last browsed to, else the pet library,
        /// else Documents. The policy itself lives in PetStudioPaths so the self-test can pin it.</summary>
        private string InitialOpenDir()
        {
            string saved = _settings != null ? _settings.Get(PetStudioPaths.LastOpenDirKey, "") : "";
            string pets = _pets != null ? _pets.CompanionsDirectory : "";
            string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return PetStudioPaths.ResolveInitialDir(saved, pets, docs, Directory.Exists);
        }

        /// <summary>Remember the folder this file came from, so the next Open defaults back to it.</summary>
        private void RememberOpenDir(string path)
        {
            RememberFolder(_settings, _host, PetStudioPaths.LastOpenDirKey, Path.GetDirectoryName(path), ref _folderNotRememberedSaid);
        }

        /// <summary>
        /// Remember a folder under <paramref name="key"/>, and SAY SO WHEN IT FAILS, once per window. Both
        /// remembered-folder writes used to discard Save()'s false inside a catch the shipped host can never
        /// trigger (CompanionHost's ModuleSettings.Save catches everything and returns false, Set is a
        /// dictionary write, and Path.GetDirectoryName no longer throws on .NET Core), so an unwritable settings
        /// file kept both dialogs starting in the default folder with no line anywhere saying why (RA-141; the
        /// shape is AiBrainModule.ToggleEnabled's "SAYS SO WHEN IT FAILS"). Once, because a file that stays
        /// unwritable would otherwise log on every dialog. Static and injectable so the module self-test can
        /// drive it with a settings fake whose Save() fails.
        /// </summary>
        internal static void RememberFolder(IModuleSettings settings, IHost host, string key, string dir, ref bool alreadyReported)
        {
            if (settings == null || string.IsNullOrWhiteSpace(dir)) return;
            settings.Set(key, dir);
            if (settings.Save() || alreadyReported) return;
            alreadyReported = true;
            if (host == null) return;
            try
            {
                host.Log("petstudio", "last folder not remembered (" + key +
                    "): the settings file could not be written, so the next dialog starts in the default folder");
            }
            catch { }
        }

        // Set by this window's first failed remember, so a settings file that stays unwritable is said once.
        private bool _folderNotRememberedSaid;

        // ---- import a Shimeji skin ----

        /// <summary>Public entry so the host (e.g. the Pets pane, or a catalog hand-off) can open Companion Studio
        /// straight into the Shimeji import flow.</summary>
        internal void BeginImport() { ImportShimeji(); }

        /// <summary>
        /// True while an import is extracting or converting. The heavy work runs off the UI thread now,
        /// which means the window stays responsive -- and a responsive window is one the user can click
        /// Import on again, or Open, or the installed picker. Two conversions writing the editor and the
        /// import-loss panel at once is not a state this window has any answer for, so the second click
        /// is refused rather than queued, and so are Open and the picker (F163).
        ///
        /// OWNED BY THE ENTRY POINT, for the whole import. Until 1.1.18 it was first set inside
        /// ImportSkinFromRootAsync, i.e. AFTER the zip path's extraction await, so for the seconds a
        /// multi-MB skin took to extract the guards tested a flag nothing had set yet (F158).
        /// </summary>
        private bool _importing;
        private const string StillConverting = "Still converting the last skin…";

        /// <summary>A WPF window as the owner of a WinForms common dialog, which takes an IWin32Window. The dialog disables
        /// its owner while it is open, as a WPF dialog shown with ShowDialog(this) does.</summary>
        private sealed class DialogOwner : System.Windows.Forms.IWin32Window
        {
            private readonly IntPtr _handle;
            internal DialogOwner(Window window) { _handle = new System.Windows.Interop.WindowInteropHelper(window).Handle; }
            public IntPtr Handle { get { return _handle; } }
        }

        private async void ImportShimeji()
        {
            // BEFORE the dialog. Refusing after it would open a file picker only to throw the
            // answer away, which reads as the app ignoring the click.
            if (_importing) { SetStatus(StillConverting); return; }
            string root;
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog())
            {
                dlg.Description = "Choose a Shimeji skin folder (or a folder that contains skins)";
                string start = InitialSkinDir();
                if (!string.IsNullOrEmpty(start) && Directory.Exists(start)) dlg.SelectedPath = start;
                // Owned by this window (N-studio-picker-owner-01): with no owner, Studio stayed enabled behind the picker,
                // and a second press opened a second one. The zip picker and Open pass `this` for the same reason.
                if (dlg.ShowDialog(new DialogOwner(this)) != System.Windows.Forms.DialogResult.OK) return;
                root = dlg.SelectedPath;
            }
            // The pack title, when this folder is itself a pack (1.3.0). Not while another import holds the window: the
            // dialog pumps messages, a zip import may have started under it, and that import's title is its own.
            if (!_importing) _importTitle = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            // The folder the AUTHOR chose, remembered here where it is known (F162); the core it is handed
            // to remembers nothing, because the root it sees may be a temp tree.
            RememberSkinDir(root);
            BeginOrphanSweep();
            await ImportSkinFromRootAsync(root);
        }

        private async void ImportShimejiZip()
        {
            // BEFORE the dialog, as the folder import and Open (F163) refuse: refusing only after it opened a
            // picker to throw the answer away, and this was the one dialog of the three that did (RA-142).
            if (_importing) { SetStatus(StillConverting); return; }
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Choose a Shimeji skin .zip",
                Filter = "Shimeji skin zip (*.zip)|*.zip|All files (*.*)|*.*",
                CheckFileExists = true,
                InitialDirectory = InitialSkinDir(),
            };
            if (dlg.ShowDialog(this) != true) return;
            // And AFTER it too: the modal dialog pumps messages, so a conversion can start while it is open.
            if (_importing) { SetStatus(StillConverting); return; }
            // OWNED FROM HERE, through the extraction, to the end of the conversion (F158). The 1.1.11
            // guard above ran "BEFORE CleanupExtracted, and that ordering is the whole point" -- and it
            // did, and it tested a flag that ImportSkinFromRootAsync set only after the extraction
            // await, so for the seconds a multi-MB skin took to extract a second click passed it,
            // deleted the tree the first extraction was writing into, and then had its own conversion
            // refused with "Still converting the last skin"; the Closed handler took its deleting branch
            // under the extractor the same way. Setting the flag here, before any filesystem work, and
            // clearing it in the finally is what makes both guards mean what they say.
            _importing = true;
            try
            {
                RememberSkinDir(Path.GetDirectoryName(dlg.FileName));   // the zip's own folder (F162), never the extraction tree
                BeginOrphanSweep();
                string previous = _extractedTemp;   // captured BEFORE the field moves on, so the pool thread deletes the right tree
                // The pack report on screen may have been converted from that tree. It stays (its members are in memory, so
                // Install pack and Preview pack still work), but "Import with recovery" converts its folder again, and this
                // import deletes that folder whether it then succeeds, fails or is cancelled. Until 1.4.1 the button stayed,
                // re-converted a folder that was gone and reported the converter's reason for that (N-audit-1106-312).
                if (PackImport.LivesUnder(_packRoot, previous)) WithdrawPackRecovery();
                string zipPath = dlg.FileName;
                _importTitle = Path.GetFileNameWithoutExtension(zipPath);   // a pack at the archive's top takes the zip's name
                string destination = Path.Combine(Path.GetTempPath(), "petstudio-shimeji-" + Guid.NewGuid().ToString("N"));
                _extractedTemp = destination;
                // OFF THE UI THREAD, all of it: the previous skin's recursive delete (hundreds of PNGs; it
                // ran on the dispatcher in this handler until 1.1.18, F159) and the new directory, then the
                // extraction (tens of MB; inline, it froze the window before conversion had even started).
                // Two hops rather than one on purpose: the source invariant that guards the extraction's
                // wrapping names the extraction statement's exact shape, and it keeps guarding it this way.
                await Task.Run(delegate
                {
                    DeleteTree(previous);
                    Directory.CreateDirectory(destination);
                });
                // SkinZip, not ZipFile.ExtractToDirectory: that call refuses every Dropbox folder download,
                // because each one carries an entry named "/" (2026-11-04). SkinZip keeps its other rules.
                await Task.Run(delegate { SkinZip.ExtractToDirectory(zipPath, destination); });
                await ImportSkinFromRootCoreAsync(destination);
            }
            catch (Exception ex)
            {
                SetStatus("Could not read that .zip: " + ex.Message);
            }
            finally
            {
                _importing = false;
                _importTitle = null;
            }
        }

        /// <summary>
        /// Drop this window's extraction tree, on a pool thread (F159: the recursive delete of a skin's
        /// hundreds of PNGs ran on the dispatcher, in the zip click handler and in Closed). The field is
        /// cleared first so nothing finds the path again. Best effort: a delete that does not finish -- at
        /// app exit PetStudioModule.Shutdown closes this window and the process may not wait for the pool
        /// -- leaves a petstudio-shimeji-* tree that the next window's sweep collects, the same trade
        /// ForgetExtractedWithoutDeleting makes on purpose.
        /// </summary>
        private void BeginDeleteExtracted()
        {
            string path = _extractedTemp;
            _extractedTemp = null;
            if (string.IsNullOrEmpty(path)) return;
            Task.Run(delegate { DeleteTree(path); });
        }

        /// <summary>One recursive delete of an extraction tree this window made, and its one log line: the two
        /// callers hand it to a pool thread (F159), and it logs through this window's host.</summary>
        private void DeleteTree(string path)
        {
            DeleteExtractionTree(path, _host);
        }

        /// <summary>
        /// Delete one extraction tree and say what happened, in one line (N-remembrance-delete-logging-01). The tree
        /// is %TEMP%\petstudio-shimeji-&lt;guid&gt;, the unpacked copy of a Shimeji zip the user imported. That is temp,
        /// which the owner's rule of 2026-10-07 exempts as written, and the 2026-10-26 campaign took it in scope
        /// anyway because the tree is a copy of the user's own skin: the rule's question is "what happened to my
        /// files", and an extraction the log never mentions cannot answer it. So the delete logs "deleted this
        /// window's extracted skin folder", and a failure logs its exception's TYPE, never its message (which names
        /// the path, under the user's profile) and leaves the tree for the orphan sweep, as before: a tree another
        /// process still holds open must not fail the import or the close in front of it. A path with no folder
        /// behind it is no delete, and logs nothing. Internal and static so the module self-test drives it on a
        /// fixture tree with a recording host.
        /// </summary>
        internal static void DeleteExtractionTree(string path, IHost host)
        {
            if (string.IsNullOrEmpty(path)) return;
            string line;
            try
            {
                if (!Directory.Exists(path)) return;
                Directory.Delete(path, true);
                line = ExtractionDeletedLine;
            }
            catch (Exception ex)
            {
                line = ExtractionNotDeletedLine(ex);
            }
            LogQuietly(host, line);
        }

        internal const string ExtractionDeletedLine = "deleted this window's extracted skin folder";

        internal static string ExtractionNotDeletedLine(Exception ex)
        {
            return "could not delete this window's extracted skin folder (" + (ex == null ? "Exception" : ex.GetType().Name) +
                   "); the orphan sweep removes it once it is " + SweepAgeHours.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                   " h old";
        }

        /// <summary>One line under the module's id; never throws, which is IHost.Log's own contract.</summary>
        private static void LogQuietly(IHost host, string line)
        {
            if (host == null || string.IsNullOrEmpty(line)) return;
            try { host.Log("petstudio", line); } catch { }
        }

        /// <summary>Trees older than this are collected by <see cref="SweepOrphanedExtractions"/>; a conversion
        /// takes seconds, so six hours is not a race.</summary>
        private const int SweepAgeHours = 6;

        // At most one sweep in flight, ever: the Interlocked gate of AiBrainModule.BeginVramProbe. Static
        // because the sweep is, and because it guards %TEMP%, which every window of this module shares.
        private static int _sweepInFlight;

        // Where the sweep's line goes (N-remembrance-delete-logging-02): the host of the newest window, set in its
        // constructor. Static because the sweep is, for the reason above, and a window's host is the module's one
        // host, so whichever window set it last names the same log. Rejected: a host argument on the sweep's entry
        // point, which every load path would then pass for the same value, and whose shape the F159/F160 source
        // invariants pin as it is.
        private static IHost _sweepHost;

        /// <summary>
        /// Run <see cref="SweepOrphanedExtractions"/> on a pool thread, at most once at a time. The shape
        /// is AiBrainModule.BeginVramProbe's minus the result, since there is nothing to marshal back.
        /// Called at construction and from every load path -- Open, the installed picker, both imports --
        /// because the tree ForgetExtractedWithoutDeleting defers is collected by NOTHING else, and until
        /// 1.1.18 the only caller was the zip import, so an author who closed mid-conversion and then
        /// only imported folders kept the tree until Windows cleaned %TEMP% (F160). The enumerate and
        /// the deletes leave the UI thread with it (F159).
        /// </summary>
        private static void BeginOrphanSweep()
        {
            if (Interlocked.CompareExchange(ref _sweepInFlight, 1, 0) != 0) return;
            Task.Run(delegate
            {
                try { SweepOrphanedExtractions(); }
                finally { Interlocked.Exchange(ref _sweepInFlight, 0); }
            });
        }

        /// <summary>
        /// Delete extraction trees this module left behind, which happens when the window is closed
        /// while an extraction or conversion is still using one (see ForgetExtractedWithoutDeleting).
        ///
        /// Three narrowings, because this deletes directories:
        ///   * ONLY %TEMP% plus this module's own "petstudio-shimeji-" prefix, and the name after it
        ///     must parse as the GUID this module generates -- so a folder somebody else happened to
        ///     name that way is not ours to remove;
        ///   * only trees older than SweepAgeHours, so a SECOND instance mid-conversion never has its
        ///     live tree taken away. A conversion takes seconds; six hours is not a race -- and it is
        ///     what makes running the sweep on every load path (BeginOrphanSweep) safe for a live tree;
        ///   * best-effort per directory, because one another process still holds open must not
        ///     abort the import this is running in front of.
        ///
        /// (This block sat on the SweepAgeHours const, stacked under ForgetExtractedWithoutDeleting's, from
        /// the day the sweep was written until 1.1.18: F161, finished by RA-147.)
        /// </summary>
        private static void SweepOrphanedExtractions()
        {
            SweepOrphanedExtractions(Path.GetTempPath(), DateTime.UtcNow.AddHours(-SweepAgeHours),
                Volatile.Read(ref _sweepHost));
        }

        /// <summary>
        /// The sweep over <paramref name="temp"/>, and its one line (N-remembrance-delete-logging-02): how many
        /// trees it removed, how many it could not and their exception TYPES, and whether the folder could not be
        /// listed, written only when one of those is not zero. Each delete was inside its own empty catch and the
        /// walk inside another, so the log could say neither what went nor what would not. A sweep with nothing
        /// due writes NOTHING, as Remembrance's purge does: it runs at every window open and every load, and a
        /// line each time would bury the one that matters. Internal so the module self-test drives it over a
        /// fixture folder with a past cutoff and a recording host.
        /// </summary>
        internal static void SweepOrphanedExtractions(string temp, DateTime cutoff, IHost host)
        {
            int removed = 0, failed = 0;
            var failureTypes = new List<string>();
            string listFailure = null;
            try
            {
                foreach (string dir in Directory.EnumerateDirectories(temp, "petstudio-shimeji-*"))
                {
                    try
                    {
                        string suffix = Path.GetFileName(dir);
                        if (suffix == null || suffix.Length != "petstudio-shimeji-".Length + 32) continue;
                        Guid ignored;
                        if (!Guid.TryParseExact(suffix.Substring("petstudio-shimeji-".Length), "N", out ignored)) continue;
                        if (Directory.GetLastWriteTimeUtc(dir) > cutoff) continue;
                        Directory.Delete(dir, true);
                        removed++;
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        if (!failureTypes.Contains(ex.GetType().Name)) failureTypes.Add(ex.GetType().Name);
                    }
                }
            }
            catch (Exception ex)
            {
                listFailure = ex.GetType().Name;
            }
            LogQuietly(host, SweepLine(removed, failed, string.Join(", ", failureTypes), listFailure));
        }

        /// <summary>"orphan sweep: removed 2 extracted skin folder(s) older than 6 h; could not remove 1
        /// (IOException); the next sweep tries again", each part only when it has something to say, or null when
        /// none has. Counts and type names only: a tree's name is a GUID, but an exception's message names its path.</summary>
        internal static string SweepLine(int removed, int failed, string failureTypes, string listFailure)
        {
            var parts = new List<string>();
            if (removed > 0)
                parts.Add("removed " + removed.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                          " extracted skin folder(s) older than " +
                          SweepAgeHours.ToString(System.Globalization.CultureInfo.InvariantCulture) + " h");
            if (failed > 0)
                parts.Add("could not remove " + failed.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                          " (" + failureTypes + "); the next sweep tries again");
            if (listFailure != null)
                parts.Add("could not list the temp folder (" + listFailure + ")");
            return parts.Count == 0 ? null : "orphan sweep: " + string.Join("; ", parts);
        }

        /// <summary>
        /// Drop the reference WITHOUT deleting, for the one case where deleting is the bug: the window
        /// is closing while an extraction or a conversion is still using that tree on a pool thread.
        ///
        /// The directory is left in %TEMP% under the petstudio-shimeji-* prefix, which is what
        /// SweepOrphanedExtractions looks for from the next window's construction and every load path,
        /// so this DEFERS the cleanup rather than abandoning it. Nulling the field matters as much as not
        /// deleting: it stops a later delete on the same instance from finding the path again.
        /// </summary>
        private void ForgetExtractedWithoutDeleting()
        {
            _extractedTemp = null;
        }

        /// <summary>Convert the first skin under <paramref name="root"/> into the editor, owning the import
        /// guard for the duration. The folder dialog's path, and the entry for a future catalog hand-off
        /// that downloads a raw skin to a temp folder; the zip path holds the guard itself, through its
        /// extraction, and calls the core directly (F158).</summary>
        internal async Task ImportSkinFromRootAsync(string root)
        {
            if (_importing) { SetStatus(StillConverting); return; }
            _importing = true;
            try { await ImportSkinFromRootCoreAsync(root); }
            finally
            {
                // In a finally, so a conversion that throws does not leave the window refusing every
                // later import with "Still converting the last skin".
                _importing = false;
                _importTitle = null;
            }
        }

        /// <summary>The conversion itself; the caller owns <c>_importing</c>. It remembers no folder: the
        /// root it sees may be this module's own extraction tree, and a catalog hand-off's download folder
        /// has the same shape, so the folder the AUTHOR chose is remembered by the entry point that knows
        /// it (F162: until 1.1.18 the zip path's remembered folder was overwritten here with %TEMP%).</summary>
        private async Task ImportSkinFromRootCoreAsync(string root)
        {
            try
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) { SetStatus("No such folder."); return; }

                // Android JSON+WebP bundle (manifest.json + animation.json + sprites/*.webp)? Convert that path.
                // The bundle can sit one level down inside a zip, so search for it before the classic layout.
                // OFF THE UI THREAD, like its three siblings. FindBundleRoot is a recursive
                // EnumerateDirectories over the whole extracted tree with two File.Exists per hit, and
                // it sat BEFORE the first await in this method -- so it ran synchronously on the click
                // while the zip extraction, SkinLayout.Detect and both converters had all been moved
                // off in 1.1.9, each with a comment saying why. This one was missed.
                //
                // ReadBundleName rides along: same class of work, and it sits between this call and
                // the next await, so leaving it behind would only move the stall a line down. Both are
                // private static and touch no UI, so this is a straight lift. No ConfigureAwait(false)
                // anywhere in this method: everything after the awaits is UI-affine and depends on
                // resuming on the captured context.
                string bundleRoot = await Task.Run(() => FindBundleRoot(root));
                // A window closed while the skin was being found converts nothing for it: after EACH await that precedes a
                // conversion, as ImportPackAsync tests after its own. Until 1.4.1 only LoadConvertedIntoEditor tested
                // _closed, AFTER the sprite sheet build, the ffmpeg per clip or the dwebp per sprite had run for a window
                // that was gone, and a multi-skin archive put its picker up over it (N-audit-1106-314).
                if (_closed) return;
                if (bundleRoot != null)
                {
                    string bundleName = await Task.Run(() => ReadBundleName(bundleRoot));
                    if (_closed) return;
                    // Task.Run, with the `out` captured into a local: BundleConverter walks every sprite,
                    // composites a sheet and base64-encodes it, which is seconds of work, not milliseconds.
                    SetStatus("Converting…");
                    string bundleError = null;
                    ConversionResult bundleResult = await Task.Run(delegate
                    {
                        string e;
                        ConversionResult r = BundleConverter.ConvertBundle(bundleRoot, bundleName, out e);
                        bundleError = e;
                        return r;
                    });
                    bundleError = ConversionResult.MissingDocumentReason(bundleResult, bundleError);
                    if (bundleError != null) { SetStatus("Bundle conversion failed: " + bundleError); return; }
                    LoadConvertedIntoEditor(bundleResult, string.IsNullOrWhiteSpace(bundleName) ? "Shimeji" : bundleName.Trim(), "");
                    return;
                }

                // Detection walks the skin tree, so it goes with the rest of the file work.
                string note = null;
                var skins = await Task.Run(delegate
                {
                    string n;
                    var found = SkinLayout.Detect(root, out n);
                    note = n;
                    return found;
                });
                if (_closed) return;
                if (skins == null || skins.Count == 0)
                {
                    HideImportLoss();
                    SetStatus("No convertible Shimeji skin found here." + (string.IsNullOrEmpty(note) ? "" : " " + note));
                    return;
                }

                // The pick is the author's when the archive holds several skins. Until 1.1.18 the first was
                // converted with a note naming it, which left a pack's other characters unreachable from this
                // dialog (N-burn-tools-01). The rule (one skin converts unasked, several are put to the picker,
                // a cancel converts nothing) is SelectSkin's so the self-test can pin it; the picker itself is
                // the modal list in PickSkin, on the dispatcher, where this continuation already is.
                _pickedAsPack = false;
                DetectedSkin skin = SelectSkin(skins, _skinPicker, s => PackImport.PackRootOf(s) != null);
                bool asPack = _pickedAsPack;
                _pickedAsPack = false;
                if (skin == null)
                {
                    HideImportLoss();
                    SetStatus(skins.Count == 1
                        ? "Import cancelled: nothing was converted."
                        : "Import cancelled: " + skins.Count + " skins were found and none was chosen.");
                    return;
                }
                if (asPack)
                {
                    // 1.3.0: every image set of the highlighted skin's pack, for the Shimeji runtime.
                    await ImportPackAsync(root, skin);
                    return;
                }
                string extra = skins.Count > 1 ? " (chosen from " + skins.Count + " skins)" : "";

                // The big one. SpriteSheetBuilder.Build can run up to 8 full composite + PNG-encode +
                // base64 passes over a sheet as large as 4096x4096 before giving up on the 12 MiB budget,
                // and with ffmpeg on PATH SoundBaker spawns one ffmpeg per unique clip (30s cap each, up to
                // 64) plus a recursive EnumerateFiles of the skin root per distinct clip name. All of that
                // ran inline from a click handler.
                SetStatus("Converting…");
                string error = null;
                DetectedSkin converting = skin;
                ConversionResult result = await Task.Run(delegate
                {
                    string e;
                    ConversionResult r = ShimejiEngine.ConvertSkin(
                        converting.ConfDir, converting.ImgDir, converting.Name, out e);
                    error = e;
                    return r;
                });
                error = ConversionResult.MissingDocumentReason(result, error);
                if (error != null)
                {
                    SetStatus("Conversion failed: " + error);
                    return;
                }
                LoadConvertedIntoEditor(result, skin.Name, extra);
            }
            catch (Exception ex)
            {
                SetStatus("Import failed: " + ex.Message);
            }
        }

        /// <summary>
        /// Which skin of an archive to convert: one skin converts without asking; several are put to
        /// <paramref name="picker"/>, whose null answer is a cancel and converts nothing. Pure, with the picker
        /// injected, so the module self-test can drive the rule without a dialog; the window's picker is
        /// <see cref="PickSkin"/>. Until 1.1.18 the first skin was converted with a note naming it, so a pack's
        /// other characters were unreachable from the import dialog (N-burn-tools-01).
        /// </summary>
        /// <param name="packable">Whether a skin is laid out as a pack (PackImport.PackRootOf finds its root). One skin that
        /// is goes to the picker too (N-audit-1106-313, owner-delegated decision (a)): the pack button lived only in the
        /// picker, so a folder or zip holding exactly one character could never be imported for the Shimeji runtime. The
        /// picker's default button is Convert, so Enter keeps the one-skin result it always had. Null: never.</param>
        internal static DetectedSkin SelectSkin(IReadOnlyList<DetectedSkin> skins,
            Func<IReadOnlyList<DetectedSkin>, DetectedSkin> picker, Func<DetectedSkin, bool> packable = null)
        {
            if (skins == null || skins.Count == 0) return null;
            if (skins.Count == 1 && (picker == null || packable == null || !packable(skins[0]))) return skins[0];
            return picker == null ? null : picker(skins);
        }

        // The window's picker, held as a delegate so the import core reads one rule and a test could hand it
        // another; assigned in the constructor because PickSkin needs this window as the dialog's owner.
        private readonly Func<IReadOnlyList<DetectedSkin>, DetectedSkin> _skinPicker;

        /// <summary>The modal list of the skins an archive holds, by name: Convert takes the highlighted one,
        /// Cancel (or closing the dialog) takes nothing. Built in code like the rest of the window. A skin that
        /// ships no conf says so, since it converts with the bundled behaviour set.</summary>
        private DetectedSkin PickSkin(IReadOnlyList<DetectedSkin> skins)
        {
            var list = new ListBox { MinWidth = 320, MaxHeight = 320, Margin = new Thickness(0, 6, 0, 6) };
            foreach (DetectedSkin s in skins)
                list.Items.Add(new ListBoxItem
                {
                    Content = (string.IsNullOrWhiteSpace(s.Name) ? "(unnamed)" : s.Name) + (s.UsesBundledConf ? "   (bundled behaviour set)" : ""),
                    Tag = s,
                });
            list.SelectedIndex = 0;

            DetectedSkin chosen = null;
            bool single = skins.Count == 1;
            var dialog = new Window
            {
                Title = single ? "Convert or import as a pack?" : "Which skin?",
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
            };
            Action accept = delegate
            {
                var item = list.SelectedItem as ListBoxItem;
                chosen = item != null ? item.Tag as DetectedSkin : null;
                dialog.DialogResult = chosen != null;
            };
            var convert = new Button { Content = "Convert", Padding = new Thickness(10, 3, 10, 3), MinWidth = 80, IsDefault = true };
            var cancel = new Button { Content = "Cancel", Padding = new Thickness(10, 3, 10, 3), MinWidth = 80, IsCancel = true, Margin = new Thickness(6, 0, 0, 0) };
            // 1.3.0: the whole pack, with the highlighted skin as its main member. Offered only for a skin laid out as
            // root\img\<member>, which is what the converter's pack API reads; the tooltip says why when it is not.
            var asPack = new Button { Content = "Import all as a pack (Shimeji runtime)", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0) };
            ToolTipService.SetShowOnDisabled(asPack, true);
            Action refreshPack = delegate
            {
                var item = list.SelectedItem as ListBoxItem;
                bool packable = PackImport.PackRootOf(item != null ? item.Tag as DetectedSkin : null) != null;
                asPack.IsEnabled = packable;
                asPack.ToolTip = packable
                    ? "Convert every image set in this pack for the Shimeji runtime, with the highlighted skin as the main member. You choose each member's role next."
                    : PackImport.NotAPackLayout;
            };
            list.SelectionChanged += delegate { refreshPack(); };
            refreshPack();
            convert.Click += delegate { accept(); };
            asPack.Click += delegate { _pickedAsPack = true; accept(); };
            list.MouseDoubleClick += delegate { accept(); };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            buttons.Children.Add(convert);
            buttons.Children.Add(asPack);
            buttons.Children.Add(cancel);
            var panel = new StackPanel { Margin = new Thickness(12) };
            panel.Children.Add(new TextBlock
            {
                // A single skin reaches this list only when it is laid out as a pack (SelectSkin, N-audit-1106-313).
                Text = single
                    ? "This skin is laid out as a pack. Convert it on its own, or import every image set as one pack with it as the main member:"
                    : "This archive holds " + skins.Count + " skins. Convert the highlighted one on its own, or import every image set as one pack with it as the main member:",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 520,
            });
            panel.Children.Add(list);
            panel.Children.Add(buttons);
            dialog.Content = panel;
            _theme.Apply(dialog);
            return dialog.ShowDialog() == true ? chosen : null;
        }

        // ---- import a whole pack (1.3.0) ----

        /// <summary>
        /// The pack branch of the import core, which holds <c>_importing</c> for it: list the pack's members, put the
        /// roles to the author, convert the whole pack with ShimejiEngine.ConvertPack, and show the pack report. The
        /// member listing and the conversion (every member's sprites decoded and composited, seconds of work) run on a
        /// pool thread; the dialog and the report on this one. A refusal at any step converts or installs nothing and
        /// says why in the status bar.
        /// </summary>
        private async Task ImportPackAsync(string root, DetectedSkin main)
        {
            string packRoot = PackImport.PackRootOf(main);
            string mainKey = PackImport.MemberKeyOf(main);
            if (packRoot == null || string.IsNullOrEmpty(mainKey))
            {
                HideImportLoss();
                SetStatus(PackImport.NotAPackLayout);
                return;
            }
            // The members the source makes helpers are read with the keys, off the UI thread (N-studio-helper-role-default-01).
            HashSet<string> helperShaped = null;
            List<string> keys = await Task.Run(delegate
            {
                List<string> listed = PackImport.ListMemberKeys(packRoot);
                helperShaped = PackImport.HelperShapedKeys(packRoot, listed, mainKey);
                return listed;
            });
            if (_closed) return;
            if (!keys.Contains(mainKey))
            {
                HideImportLoss();
                SetStatus("Couldn't list this pack's image sets, so nothing was converted.");
                return;
            }
            PackConversionOptions options = PickPackOptions(keys, mainKey, helperShaped);
            if (options == null)
            {
                SetStatus("Pack import cancelled: nothing was converted.");
                return;
            }

            SetStatus("Converting the pack (" + keys.Count + " image sets)…");
            string refusal = null;
            PackConversionResult result = await Task.Run(delegate
            {
                string r;
                PackConversionResult converted = PackImport.ConvertGuarded(packRoot, options, PackImport.ConvertWithEngine, out r);
                refusal = r;
                return converted;
            });
            if (_closed) return;
            if (result == null)
            {
                HideImportLoss();
                SetStatus("The pack was not converted: " + refusal);
                return;
            }
            _packRoot = packRoot;
            LoadPackReport(result, options, PackImport.PackTitle(packRoot, root, _importTitle));
        }

        /// <summary>
        /// "Import with recovery" (decision 64): the author's explicit choice after a strict refusal, and the only path
        /// that sets RecoverMissingNext. Converts the same folder again with a copy of the strict options, and shows the
        /// result in the same report, where each dropped entry is listed before Install. Holds <c>_importing</c>, as an
        /// import does, so the extracted folder is not deleted under it.
        /// </summary>
        private async void RecoverPackClicked()
        {
            if (_importing) { SetStatus(StillConverting); return; }
            if (_pack == null || _packRoot == null || !PackImport.OffersRecovery(_pack, _packOptions)) return;
            // The folder can also go by a route this window does not own (the user, a temp cleaner): say so, rather than
            // hand the converter a missing folder and report its reason (N-audit-1106-312).
            if (!Directory.Exists(_packRoot))
            {
                WithdrawPackRecovery();
                SetStatus(PackFolderGone);
                return;
            }
            PackConversionOptions recovering = PackImport.WithRecovery(_packOptions);
            string packRoot = _packRoot, title = _packTitle;
            _importing = true;
            try
            {
                SetStatus("Converting the pack again, with recovery\u2026");
                string refusal = null;
                PackConversionResult result = await Task.Run(delegate
                {
                    string r;
                    PackConversionResult converted = PackImport.ConvertGuarded(packRoot, recovering, PackImport.ConvertWithEngine, out r);
                    refusal = r;
                    return converted;
                });
                if (_closed) return;
                if (result == null)
                {
                    SetStatus("The pack was not converted: " + refusal);
                    return;
                }
                _packRoot = packRoot;
                // The status is LoadPackReport's. Every pack-mode status, the main member's analysis verdict included,
                // starts with PackStatusPrefix, which says the pack was converted with recovery and how many next entries
                // that dropped; a status written here was overwritten by that verdict about two seconds later (Round 8).
                LoadPackReport(result, recovering, title);
            }
            finally { _importing = false; }
        }

        private const string PackFolderGone =
            "The folder this pack was converted from is gone, so it cannot be converted again with recovery. Import the pack again to use it.";

        /// <summary>Take "Import with recovery" away from the pack report, whose source folder is going or gone; the rest
        /// of the report stays, since its members are in memory (N-audit-1106-312).</summary>
        private void WithdrawPackRecovery()
        {
            _packRoot = null;
            _recoverPackButton.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// The pack dialog: one row per member with its role and whether it is hidden, then the optional starting member
        /// and behaviour. Starts from <see cref="PackImport.DefaultChoices"/>; changing a role resets that row's Hidden to
        /// the converter's default for it. Convert pack builds the options through
        /// <see cref="PackImport.SelectPackOptions"/>, and a refusal is shown here, with the author's choices intact,
        /// rather than closing the dialog. Null on Cancel.
        /// </summary>
        private PackConversionOptions PickPackOptions(IReadOnlyList<string> keys, string mainKey, ICollection<string> helperShaped)
        {
            List<PackMemberChoice> rows = PackImport.DefaultChoices(keys, mainKey, helperShaped);
            var grid = new Grid { Margin = new Thickness(0, 6, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Action<UIElement, int, int> place = delegate (UIElement e, int row, int column)
            {
                Grid.SetRow(e, row);
                Grid.SetColumn(e, column);
                grid.Children.Add(e);
            };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            place(new TextBlock { Text = "Image set", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 16, 4) }, 0, 0);
            place(new TextBlock { Text = "Role", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 16, 4) }, 0, 1);
            place(new TextBlock { Text = "Hidden", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) }, 0, 2);
            for (int i = 0; i < rows.Count; i++)
            {
                PackMemberChoice row = rows[i];
                bool isMain = row.Role == PackImport.RoleMain;
                int r = i + 1;
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                place(new TextBlock
                {
                    Text = row.Key + (isMain ? "   (the skin you highlighted)" : ""),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 2, 16, 2),
                    MaxWidth = 360,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = row.Key,
                }, r, 0);
                var hidden = new CheckBox { IsChecked = row.Hidden, IsEnabled = !isMain, VerticalAlignment = VerticalAlignment.Center };
                if (isMain)
                {
                    place(new TextBlock { Text = PackImport.RoleMain, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 16, 2) }, r, 1);
                    hidden.ToolTip = "The main member is always visible: it is the one you add from Add a companion.";
                    ToolTipService.SetShowOnDisabled(hidden, true);
                }
                else
                {
                    var role = new ComboBox { MinWidth = 90, Margin = new Thickness(0, 2, 16, 2) };
                    foreach (string option in PackImport.OtherRoles) role.Items.Add(option);
                    role.SelectedItem = row.Role;
                    role.SelectionChanged += delegate
                    {
                        row.Role = role.SelectedItem as string;
                        hidden.IsChecked = PackImport.DefaultHidden(row.Key, row.Role);
                    };
                    place(role, r, 1);
                }
                hidden.Checked += delegate { row.Hidden = true; };
                hidden.Unchecked += delegate { row.Hidden = false; };
                place(hidden, r, 2);
            }

            const string NoStart = "(no starting member)";
            var startMember = new ComboBox { MinWidth = 160, Margin = new Thickness(6, 0, 0, 0) };
            startMember.Items.Add(NoStart);
            foreach (PackMemberChoice row in rows) startMember.Items.Add(row.Key);
            startMember.SelectedIndex = 0;
            var startBehaviour = new TextBox { Width = 160, Margin = new Thickness(6, 0, 0, 0), IsEnabled = false, VerticalContentAlignment = VerticalAlignment.Center };
            startMember.SelectionChanged += delegate { startBehaviour.IsEnabled = startMember.SelectedIndex > 0; };
            var startRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            startRow.Children.Add(new TextBlock { Text = "Starts as", VerticalAlignment = VerticalAlignment.Center });
            startRow.Children.Add(startMember);
            startRow.Children.Add(new TextBlock { Text = "with behaviour", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
            startRow.Children.Add(startBehaviour);

            var refusalText = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 560, Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed };
            PackConversionOptions chosen = null;
            var dialog = new Window
            {
                Title = "Import a pack",
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
            };
            var convert = new Button { Content = "Convert pack", Padding = new Thickness(10, 3, 10, 3), MinWidth = 80, IsDefault = true };
            var cancel = new Button { Content = "Cancel", Padding = new Thickness(10, 3, 10, 3), MinWidth = 80, IsCancel = true, Margin = new Thickness(6, 0, 0, 0) };
            convert.Click += delegate
            {
                string member = startMember.SelectedIndex > 0 ? startMember.SelectedItem as string : null;
                string refusal;
                PackConversionOptions options = PackImport.SelectPackOptions(rows, mainKey, member, startBehaviour.Text, out refusal);
                if (options == null)
                {
                    refusalText.Text = "✗ " + refusal;
                    refusalText.Visibility = Visibility.Visible;
                    return;
                }
                chosen = options;
                dialog.DialogResult = true;
            };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            buttons.Children.Add(convert);
            buttons.Children.Add(cancel);

            var panel = new StackPanel { Margin = new Thickness(12) };
            panel.Children.Add(new TextBlock
            {
                Text = "Each image set in this pack becomes one member. '" + mainKey + "' is the main member, the one you add from " +
                       "Add a companion. A hidden member never appears there: it arrives through the pack, as an egg that hatches " +
                       "or a helper that is born.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 560,
            });
            panel.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 340, Content = grid });
            panel.Children.Add(startRow);
            panel.Children.Add(new TextBlock
            {
                Text = "Optional. A starting member other than the main one is what the companion arrives as; choosing an egg " +
                       "member is what offers “Arrive as an egg” for it. Name the behaviour as the skin's behaviors file does.",
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 560,
                Foreground = _theme.Muted,
                Margin = new Thickness(0, 4, 0, 0),
            });
            panel.Children.Add(refusalText);
            panel.Children.Add(buttons);
            dialog.Content = panel;
            _theme.Apply(dialog);
            return dialog.ShowDialog() == true ? chosen : null;
        }

        /// <summary>Show a converted pack: the summary, one row per member, and the two pack actions, which are enabled
        /// only when the converter accepted the whole pack. Selects the main member, which opens it read-only.</summary>
        private void LoadPackReport(PackConversionResult result, PackConversionOptions options, string title)
        {
            if (_closed) return;
            _pack = null;                               // so the row clear below opens nothing
            _packMembers.Items.Clear();
            _pack = result;
            _packOptions = options;
            _packTitle = title;
            _openedPath = null;                         // Save prompts for a path, as after a single import
            _path.Text = "Imported pack: " + title;
            string recoveryNote = PackImport.RecoveryNote(result, options);
            _packSummaryBase = PackImport.Summary(result, title) + (recoveryNote == null ? "" : "\n" + recoveryNote);
            _packSummary.Text = _packSummaryBase;
            _recoverPackButton.Visibility = PackImport.OffersRecovery(result, options) ? Visibility.Visible : Visibility.Collapsed;
            // The document that was open is not this pack's. Until this, a pack whose main member was refused, or that
            // had no members at all, left it in the editor under "Imported pack: X", Save still offered (review item 4).
            // Selecting the main member below fills the editor again when it was prepared.
            ClearPackDocument();
            int select = -1;
            foreach (PackMemberConversionResult member in result.Members)
            {
                if (select < 0 && string.Equals(member.SourceKey, result.MainMember, StringComparison.Ordinal)) select = _packMembers.Items.Count;
                _packMembers.Items.Add(new ListBoxItem { Content = PackImport.MemberRow(member, options), Tag = member });
            }
            bool offered = PackImport.CanInstall(result, _pets != null);
            _installPackButton.IsEnabled = offered;
            _previewPackButton.IsEnabled = offered;
            _installButton.IsEnabled = false;
            _installButton.ToolTip = "This is one member of a pack: use Install pack, which installs every member together.";
            // The button is disabled here, and WPF shows a disabled control's tooltip only when told to (review item 5).
            ToolTipService.SetShowOnDisabled(_installButton, true);
            _packSection.Visibility = Visibility.Visible;
            if (_packMembers.Items.Count == 0)
            {
                HideImportLoss();
                // PackStatusPrefix already carries the converter's error for a pack it did not accept, which a pack with
                // no members never is; appending result.Error again printed it twice (review item 4).
                SetStatus(PackStatusPrefix() + "It has no members to open.");
                return;
            }
            _packMembers.SelectedIndex = select >= 0 ? select : 0;
        }

        /// <summary>"Pack 'X' accepted. " or "Pack 'X' not accepted: first error. ", plus the recovery it was converted
        /// with, ahead of whatever a member pick or its analysis says (<see cref="PackImport.StatusPrefix"/>).</summary>
        private string PackStatusPrefix()
        {
            return PackImport.StatusPrefix(_pack, _packOptions, _packTitle);
        }

        /// <summary>A member row was clicked: a prepared member opens in the editor, read-only, and is analyzed as any
        /// companion is; a refused one has no document, so its notes go to the import-loss panel and its error to the
        /// status bar.</summary>
        private void OnPackMemberPicked()
        {
            if (_pack == null || _closed) return;
            var item = _packMembers.SelectedItem as ListBoxItem;
            var member = item != null ? item.Tag as PackMemberConversionResult : null;
            if (member == null) return;
            ShowImportLoss(member.Residue, member.SourceKey);
            if (member.Disposition != PackMemberDisposition.Prepared || string.IsNullOrEmpty(member.EmittedXml))
            {
                // No document: the previous member's must not stay in the editor, savable, under this row.
                ClearPackDocument();
                SetStatus(PackImport.RefusedMemberStatus(_pack, _packOptions, _packTitle, member));
                return;
            }
            _editor.IsReadOnly = true;
            // Another member is another document: Save must prompt again rather than write it over the file the previous
            // member was saved to and report that path as a success (review item 1; the F157 guard OnInstalledPicked keeps).
            _openedPath = null;
            _path.Text = "Imported pack: " + _packTitle;
            _saveButton.IsEnabled = true;
            SetEditorText(member.EmittedXml);
            BeginAnalyze(PackStatusPrefix() + "Showing '" + member.SourceKey + "' read-only. ");
        }

        /// <summary>In pack mode with no member open (none prepared, or a refused one picked): an empty read-only editor,
        /// nothing to save, no file it came from, and no analysis of a document that is not there.</summary>
        private void ClearPackDocument()
        {
            // FIRST, as the Closed handler does: the analysis of the member shown before is a result this clear overtook,
            // and its queued rerun would analyze the empty editor. Until 1.4.1 neither was dropped, so a refused member
            // picked while another member's analysis was in flight got that member's map, report, Preview button and
            // verdict rendered over its cleared view (N-audit-1106-316).
            Interlocked.Increment(ref _analyzeGeneration);
            _analyzeRerun = false;
            _analyzeRerunPrefix = null;
            _reanalyzeTimer.Stop();
            _editor.IsReadOnly = true;
            SetEditorText("");
            _openedPath = null;
            _saveButton.IsEnabled = false;
            _previewButton.IsEnabled = false;
            _reportText.Text = "";
            _map.Children.Clear();
            _chipsById.Clear();
            ResetDetail();
        }

        /// <summary>Leave pack mode: called by every other load path before it fills the editor.</summary>
        private void ClosePackReport()
        {
            _pack = null;                               // first, so the row clear opens nothing
            _packOptions = null;
            _packTitle = null;
            _packMembers.Items.Clear();
            _packSummary.Text = "";
            _packSummaryBase = "";
            if (_packSection != null) _packSection.Visibility = Visibility.Collapsed;
            _installPackButton.IsEnabled = false;
            _previewPackButton.IsEnabled = false;
            _recoverPackButton.Visibility = Visibility.Collapsed;
            _packRoot = null;
            _installButton.ToolTip = null;
            _editor.IsReadOnly = false;
        }

        /// <summary>Install pack: every member, main last, through the one rule in <see cref="PackImport.InstallPack"/>.
        /// When the host already lists types carrying this pack's id (an earlier install), the author is asked to REPLACE
        /// that install under the same ids, or install nothing: a second copy is never offered, because the host's pack
        /// index uses one installed copy of each member and a copy's members would never run. Withdrawn after a complete
        /// install, so a second click cannot install a second copy of the same pack.</summary>
        private void InstallPackClicked()
        {
            // Not while an import or Import with recovery holds the window: what it lands replaces the pack this click
            // would install (N-audit-1106-047). Refused here, before the replace question, as Open and the imports refuse.
            if (_importing) { SetStatus(StillConverting); return; }
            // The pack and title AT THE CLICK, installed with the replace map read for that pack; PackImport.InstallPackAsked
            // installs nothing when the question was answered over a different pack (the question pumps messages).
            PackConversionResult pack = _pack;
            string title = _packTitle;
            PackInstallOutcome outcome = PackImport.InstallPackAsked(pack, title, _pets,
                delegate (string question)
                {
                    return MessageBox.Show(this, question, "Install pack", MessageBoxButton.OKCancel, MessageBoxImage.Question,
                        MessageBoxResult.Cancel) == MessageBoxResult.OK;
                },
                delegate { return _pack; });
            SetStatus(outcome.Message);
            // And in the pack report, when anything was written: the status bar is the next analysis verdict's, and a
            // member analysis still in flight overwrote a partial install's list of what went in and under which ids
            // (N-audit-1106-317). The report keeps it until another pack or document replaces the report.
            if ((outcome.Complete || outcome.FailedKey != null) && ReferenceEquals(_pack, pack))
                _packSummary.Text = _packSummaryBase + "\n" + (outcome.Complete ? "✓ " : "✗ ") + outcome.Message;
            if (outcome.Complete) _installPackButton.IsEnabled = false;
        }

        /// <summary>
        /// Preview pack: the WHOLE pack, through the host's pack preview (PackImport.PreviewPack, host 1.10.0). Every
        /// prepared member goes to the host as one preview namespace, so the main member arrives as its startup says and
        /// its Transforms and Breeds reach the preview's other members, never an installed copy of the pack. Remove preview
        /// takes away every companion the preview produced.
        /// </summary>
        private void PreviewPack()
        {
            // As Install pack refuses (N-audit-1106-047): an import in flight is about to replace the pack shown.
            if (_importing) { SetStatus(StillConverting); return; }
            if (_pack == null || _pets == null || !_pack.Accepted) return;
            RemovePreview();
            string error;
            _preview = PackImport.PreviewPack(_pack, _pets, out error);
            if (_preview == null)
            {
                SetStatus("Preview refused: " + error);
                return;
            }
            _removeButton.IsEnabled = true;
            RefreshPlayOnPreview();
            SetStatus("Previewing the pack '" + _packTitle + "' on your desktop: '" + _pack.MainMember + "' arrives as the pack " +
                "starts it, and its hatches, transforms and births reach the pack's other " + (_pack.Members.Count - 1) +
                " member(s), inside the preview only. Remove preview takes every one of them away.");
        }

        /// <summary>Put a freshly converted skin (desktop or Android bundle) into the editor, analysis, and
        /// import-loss panel, and report acceptance. Shared by both import paths.</summary>
        private void LoadConvertedIntoEditor(ConversionResult result, string name, string extra)
        {
            // A conversion that lands after Close has no editor to land in and no author to analyze it for:
            // the tree it read is left to the sweep and _importing to the caller's finally (RA-140).
            if (_closed) return;
            _openedPath = null;                     // imported, not opened from a file: Save will prompt for a path
            ClosePackReport();                      // one skin, converted on its own: no pack report, an editable editor
            _path.Text = "Imported: " + name;
            _installId.Text = SafeId(name);
            _saveButton.IsEnabled = true;
            SetEditorText(result.EmittedXml);
            ShowImportLoss(result, name);
            // The verdict is the analysis's to state, and it lands when the analysis does (BUG-012 moved the
            // analysis off the UI thread). This used to say "but the host would reject it" whenever the
            // CONVERTER's acceptance bar failed, which is stricter than the host's: a valid pet with one
            // unreachable animation was announced as rejected by a host that had accepted it (F429).
            BeginAnalyze(ImportedStatusPrefix(name, result.Valid, result.RoundTrips, extra, result.Error));
        }

        /// <summary>
        /// What an import says ahead of the analysis verdict. It names the one converter fact the analysis
        /// cannot see (an emitted pet that does not round-trip through the host's own serializer) and leaves
        /// the rest to the verdict, whose "would reject" means the validator refused the XML and whose
        /// "will never play" is the unreachable count the converter's Accepted also folded in. Pure so the
        /// module self-test can pin the wording.
        ///
        /// <paramref name="roundTripDiagnostic"/> is the converter's own account of that fact, F427's
        /// first-difference offset and window in <c>ConversionResult.Error</c>; the CLI prints it as
        /// <c>roundtrip:</c> (RA-372) and this status never did, so the diagnostic reached no PetStudio user
        /// until 1.1.18 (N-burn-tools-02). Shown only with the clause it explains: a pet that round-trips
        /// shows nothing of Error here, since the validator's refusal reaches the report pane by its own path.
        /// </summary>
        internal static string ImportedStatusPrefix(string name, bool valid, bool roundTrips, string extra, string roundTripDiagnostic)
        {
            string prefix = "Imported '" + name + "'" + (extra ?? "");
            if (valid && !roundTrips)
            {
                prefix += ", though its XML does not round-trip through the host's serializer";
                if (!string.IsNullOrWhiteSpace(roundTripDiagnostic)) prefix += " (" + roundTripDiagnostic.Trim() + ")";
            }
            return prefix + ". ";
        }

        /// <summary>Find the Android Shimeji bundle (manifest.json + animation.json) at or under
        /// <paramref name="root"/>, so a zip that wraps the bundle one level down still resolves. Null if none.</summary>
        private static string FindBundleRoot(string root)
        {
            return FindBundleRoot(root, ListSubdirectories, BundleConverter.IsBundle);
        }

        /// <summary>
        /// The walk, with its two probes injected so the module self-test can hand it a folder that cannot be
        /// listed without an ACL. Breadth-first, one directory at a time, and a directory that throws on
        /// listing is SKIPPED rather than ending the walk (F164). The SearchOption.AllDirectories enumerator
        /// this replaces maps to IgnoreInaccessible = false, so the first subfolder the process could not
        /// list threw out of the whole enumeration, the bare catch read that as "no bundle", and a bundle
        /// listed after it -- a direct child of the chosen folder included -- was never checked; the import
        /// then fell through to SkinLayout.Detect, whose own walker already tolerates a denied folder, and
        /// ended in "No convertible Shimeji skin found here." The two walkers agree now. A visited set guards
        /// against a junction cycle, and the production lister skips reparse points besides.
        ///
        /// In production the DENIED case never reaches the catch: ListSubdirectories enumerates with
        /// IgnoreInaccessible = true, which swallows ACCESS_DENIED on the folder's own handle and reports no
        /// entries (measured on .NET 10.0.11, RA-143). The catch covers the other faults -- a folder removed
        /// mid-walk, a path too long -- and the injected lister, which is how the self-test denies a folder;
        /// both guards give the same answer, so flipping the option would change nothing but the route.
        /// </summary>
        internal static string FindBundleRoot(string root, Func<string, IEnumerable<string>> listSubdirectories,
            Func<string, bool> isBundle)
        {
            if (string.IsNullOrEmpty(root)) return null;
            if (isBundle(root)) return root;
            var pending = new Queue<string>();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            pending.Enqueue(root);
            visited.Add(root);
            while (pending.Count > 0)
            {
                string dir = pending.Dequeue();
                List<string> subdirectories;
                // Materialised INSIDE the try: the enumerator is lazy, and a throw on the first MoveNext
                // outside it would be the old shape again.
                try { subdirectories = new List<string>(listSubdirectories(dir)); }
                catch (Exception) { continue; }   // one folder we cannot list, not the whole walk (F164)
                foreach (string sub in subdirectories)
                {
                    if (sub == null || !visited.Add(sub)) continue;
                    if (isBundle(sub)) return sub;
                    pending.Enqueue(sub);
                }
            }
            return null;
        }

        /// <summary>The production lister: one level, with reparse points skipped so a junction cannot loop the
        /// walk. Hidden and system folders are listed, as the AllDirectories walk listed them.</summary>
        private static IEnumerable<string> ListSubdirectories(string dir)
        {
            return Directory.EnumerateDirectories(dir, "*", new EnumerationOptions
            {
                RecurseSubdirectories = false,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            });
        }

        /// <summary>Read the display name from an Android bundle's manifest.json, or null.</summary>
        private static string ReadBundleName(string bundleRoot)
        {
            try
            {
                BundleInfo info;
                BundleParser.Parse(bundleRoot, out info);
                return info != null ? info.Name : null;
            }
            catch { return null; }
        }

        private void ShowImportLoss(ConversionResult result, string skinName)
        {
            if (result == null || result.Residue == null) { HideImportLoss(); return; }
            _importLossText.Text = result.Residue.ToText(skinName);
            if (_importLossSection != null) _importLossSection.Visibility = Visibility.Visible;
        }

        /// <summary>One pack member's residue (a refused member's carries its refusal), in the same panel.</summary>
        private void ShowImportLoss(ResidueReport residue, string memberKey)
        {
            if (residue == null) { HideImportLoss(); return; }
            _importLossText.Text = residue.ToText(memberKey);
            if (_importLossSection != null) _importLossSection.Visibility = Visibility.Visible;
        }

        private void HideImportLoss()
        {
            _importLossText.Text = "";
            if (_importLossSection != null) _importLossSection.Visibility = Visibility.Collapsed;
        }

        private string InitialSkinDir()
        {
            string saved = _settings != null ? _settings.Get(LastSkinDirKey, "") : "";
            if (!string.IsNullOrEmpty(saved) && Directory.Exists(saved)) return saved;
            return InitialOpenDir();
        }

        private void RememberSkinDir(string dir)
        {
            if (_settings == null || string.IsNullOrWhiteSpace(dir)) return;
            try { _settings.Set(LastSkinDirKey, dir); _settings.Save(); }
            catch { }
        }

        /// <summary>The suggested install id for one companion; the rule lives in PackImport, which applies it to every
        /// member of a pack too (1.3.0), so the two paths cannot drift apart.</summary>
        private static string SafeId(string name)
        {
            return PackImport.SafeId(name);
        }

        // ---- analysis + rendering ----

        // Re-analyze and the edit timer. In pack mode the verdict follows the pack prefix like every other pack-mode
        // status (PackStatusPrefix is "" outside one); until 1.4.1 Re-analyze passed "" and erased "Converted with
        // recovery: N dropped" from the status bar (N-audit-1106-315).
        private void Analyze() { BeginAnalyze(PackStatusPrefix()); }

        /// <summary>
        /// Analyze the editor's text on a pool thread and render the result on this one.
        ///
        /// <paramref name="statusPrefix"/> is what the loader that asked for this analysis wants said ahead
        /// of the verdict ("Imported 'X'. "), because the verdict IS the status. Until 1.1.18 the import path
        /// wrote its own status after a synchronous Analyze had written the verdict, and the timeline's
        /// "Dropped N step(s)" note was written by Resync and overwritten by the verdict a few statements
        /// later in the same call, so it never rendered (F165). Everything that writes the status for an
        /// analysis now goes through the one continuation in this method.
        /// </summary>
        private async void BeginAnalyze(string statusPrefix)
        {
            if (_closed) return;   // a closed window analyzes nothing (RA-140)
            _reanalyzeTimer.Stop();
            int generation = Interlocked.Increment(ref _analyzeGeneration);
            if (Interlocked.CompareExchange(ref _analyzeInFlight, 1, 0) != 0)
            {
                // Remembered, not dropped: see the field comment.
                _analyzeRerun = true;
                _analyzeRerunPrefix = statusPrefix;
                return;
            }
            string xml = _editor.Text ?? "";
            SetStatus(statusPrefix + "Analyzing…");
            try
            {
                // PetAnalyzer.Analyze is UI-free by its own header -- the host's parse, validation and graph
                // walk, no WPF -- so it is the whole of the pool-thread work. The WPF sheet decode in
                // RenderAnalysis stays on this thread because the SpriteKey cache already runs it once per
                // SHEET rather than once per analyze (Open, an installed pick, an import, an edit that changes
                // the <image>; never a keystroke), so it costs one stall per sheet change. Not because of
                // thread affinity, which this comment cited until 1.1.18: TryDecode freezes both of its
                // results, and the only later WPF construction (CroppedBitmap in PetSprite.Frame) runs here
                // against that frozen sheet, so the decode COULD move to a second Task.Run behind this one if
                // that one stall ever mattered (RA-144). No ConfigureAwait(false): everything after the await
                // is UI-affine.
                PetReport report = await Task.Run(delegate { return PetAnalyzer.Analyze(xml); });
                if (Volatile.Read(ref _analyzeGeneration) == generation && report != null)
                    RenderAnalysis(report, statusPrefix);
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _analyzeGeneration) == generation)
                    SetStatus(statusPrefix + "Analysis failed: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _analyzeInFlight, 0);
            }
            if (_analyzeRerun)
            {
                // The text changed while this ran; analyze what is there now.
                _analyzeRerun = false;
                string prefix = _analyzeRerunPrefix ?? "";
                _analyzeRerunPrefix = null;
                BeginAnalyze(prefix);
            }
        }

        /// <summary>The UI half of an analysis: the sheet (once per sheet), the report, the map, the two
        /// gated buttons and the status. Runs on the dispatcher, for a report the generation check accepted.</summary>
        private void RenderAnalysis(PetReport report, string statusPrefix)
        {
            // Decode the sprite sheet only when the <image> actually changed. Editing re-analyzes every ~750ms,
            // and the sheet decode is by far the window's largest allocation, so re-decoding it on every
            // keystroke-settle would spike memory continuously for an image the edit never touched.
            string key = SpriteKey(report);
            if (!SameSprite(_spriteKey, _spritePrimary, _spritePages, report))
            {
                _sprite = PetSprite.TryDecode(report.SpritePngBase64, report.TilesX, report.TilesY, report.TransparencyColor, report.SpritePages);
                _spriteKey = key;
                _spritePrimary = report.SpritePngBase64 ?? "";
                _spritePages.Clear();
                foreach (PetReport.SpritePage p in report.SpritePages) _spritePages.Add(p.PngBase64 ?? "");
            }

            RenderReport(report);
            int droppedSteps = RenderMap(report);
            ResetDetail();

            // Preview and install are gated on the host ACCEPTING the pet, not on it being warning-free: an
            // unreachable animation is worth telling the author about, but it does not stop the pet running.
            _previewButton.IsEnabled = report.IsValid && _pets != null;
            // A pack member alone is not installable here: the pack installs whole, through Install pack (1.3.0).
            _installButton.IsEnabled = report.IsValid && _pets != null && _pack == null;

            SetStatus(statusPrefix + AnalysisStatus(report.IsValid, report.UnreachableAnimations.Count, droppedSteps));
        }

        /// <summary>
        /// The verdict sentence, plus the timeline's dropped-step note when there is one. A pure function so
        /// the module self-test can pin it (F165: the note used to be written and then overwritten inside one
        /// Analyze, so no author ever read it). Worded for the edit that deletes an animation and for the
        /// open that swaps the whole pet alike.
        /// </summary>
        internal static string AnalysisStatus(bool isValid, int unreachable, int droppedSteps)
        {
            string verdict = isValid
                ? (unreachable == 0
                    ? "This companion is good to go."
                    : "This companion runs, but " + unreachable + " animation(s) will never play.")
                : "The host would reject this companion.";
            if (droppedSteps > 0)
                verdict += " Dropped " + droppedSteps + " timeline step(s) this companion does not have.";
            return verdict;
        }

        /// <summary>A cheap fingerprint of the sprite inputs — tiles, transparency, and the base64 length plus
        /// its head/tail — so a re-analyze can tell whether the sheet changed without comparing megabytes.</summary>
        internal static string SpriteKey(PetReport r)
        {
            string b = r.SpritePngBase64 ?? "";
            string ends = b.Length > 64 ? b.Substring(0, 32) + b.Substring(b.Length - 32) : b;
            // A paged sheet's further pages count too (N-shimeji-pages-thumbnails-01): their grids here, their content in
            // SamePages.
            var pages = new System.Text.StringBuilder();
            foreach (PetReport.SpritePage p in r.SpritePages)
                pages.Append('|').Append(p.TilesX).Append('x').Append(p.TilesY);
            return r.TilesX + "x" + r.TilesY + "|" + r.TransparencyColor + "|" + b.Length + "|" + ends + pages;
        }

        /// <summary>F-A25 (phase F audit): whether a report's sheet is the one the current sprite was decoded from. The key
        /// (tiles, transparency, length and both ends) and an ORDINAL comparison of the whole primary base64, as SamePages
        /// compares the pages: a palette recolour or a tRNS edit of an indexed sheet keeps its encoded length and both ends,
        /// so the key alone kept the previous sheet on screen. Comparing two strings costs no more than hashing one.</summary>
        internal static bool SameSprite(string decodedKey, string decodedPrimary, IList<string> decodedPages, PetReport report)
        {
            return decodedKey != null && string.Equals(SpriteKey(report), decodedKey, StringComparison.Ordinal)
                && string.Equals(report.SpritePngBase64 ?? "", decodedPrimary ?? "", StringComparison.Ordinal)
                && SamePages(decodedPages, report.SpritePages);
        }

        /// <summary>Whether the further pages hold exactly the text the current sprite was decoded from: an ordinal
        /// comparison of each page's base64, which a page edit that keeps the encoded length still changes (Codex's review
        /// of the paged thumbnails, P2). Pages are compared, not fingerprinted, because a fingerprint of their head and
        /// tail misses an edit in between, and an ordinal comparison of two strings costs no more than hashing one.</summary>
        internal static bool SamePages(IList<string> decoded, IList<PetReport.SpritePage> pages)
        {
            int count = pages == null ? 0 : pages.Count;
            if (decoded == null || decoded.Count != count) return false;
            for (int i = 0; i < count; i++)
                if (!string.Equals(decoded[i], pages[i].PngBase64 ?? "", StringComparison.Ordinal)) return false;
            return true;
        }

        private void RenderReport(PetReport report)
        {
            if (!report.IsValid)
            {
                _reportText.Text = "REJECTED — this pet would not load:\n" + report.Error;
                return;
            }
            string who = "Valid companion" +
                (report.PetName.Length > 0 ? " — " + report.PetName : "") +
                (report.Author.Length > 0 ? " by " + report.Author : "");
            _reportText.Text = who + "\n" +
                report.AnimationCount + " animations · " + report.SpawnCount + " spawns · " +
                report.ChildCount + " children · " + report.UnreachableAnimations.Count + " never play";
        }

        /// <summary>Rebuild the map for a report. Returns the number of timeline steps the resync dropped, so
        /// the status the analysis writes can say so (F165).</summary>
        private int RenderMap(PetReport report)
        {
            _map.Children.Clear();
            _chipsById.Clear();
            _selectedChip = null;
            // A rejected text has no graph: report.Nodes is empty, the report pane says why, and the map is
            // cleared. The node dictionary and the capabilities are NOT: they are the last accepted graph, and
            // the timeline was built against it. Until 1.1.18 both were cleared here and Resync then ran
            // against the empty dictionary, which dropped every step the author had placed -- on a 750 ms
            // typing pause with an unclosed tag, on Open of a refused file, on a refused import -- with no
            // undo, while the status said the companion did not have them (RA-145). Two guards, each enough on
            // its own and both asserted: the graph stands, and Resync is told whether there is one at all.
            if (report.IsValid)
            {
                _tickClock = report.IsTickClock;
                _nodesById.Clear();
                // Whole-pet, and BEFORE the chips are built: each chip's badge reads from it.
                _capabilities = AnimCapabilities.ClassifyAll(report.Nodes);
                foreach (AnimNode node in report.Nodes)
                {
                    _nodesById[node.Id] = node;
                    Border chip = MakeChip(node);
                    _chipsById[node.Id] = chip;
                    _map.Children.Add(chip);
                }
            }
            ApplyMapFilter();   // honour any active legend filters for the newly built chips
            RenderCensus(report);
            // The timeline holds animation IDs, and an edit can delete one. Resync recolours every join
            // against the new graph and drops steps the pet no longer has, and hands back how many.
            return _timeline != null ? _timeline.Resync(report.IsValid) : 0;
        }

        private Border MakeChip(AnimNode node)
        {
            Brush fill, stroke;
            if (!node.IsReachable) { fill = _theme.DeadFill; stroke = _theme.DeadStroke; }
            else if (node.IsRoot) { fill = _theme.RootFill; stroke = _theme.RootStroke; }
            else { fill = _theme.LiveFill; stroke = _theme.LiveStroke; }

            string label = "#" + node.Id;
            if (!string.IsNullOrEmpty(node.Name))
                label += " " + (node.Name.Length > 14 ? node.Name.Substring(0, 13) + "…" : node.Name);

            // WHAT it does, next to what it is called. Without this, finding a converted pet's jump meant
            // knowing that a Hollow Knight skin calls it "Grapple4" -- the names are the source skin's, and
            // across the corpus a jump is variously jump_up_left, jumping, PullUpShimeji2, Launching,
            // Lay an Egg2 and 引っこ抜く2. Idle carries no badge on purpose, so the map stays quiet and the
            // handful of interesting animations are the ones that stand out.
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock { Text = label, Foreground = _theme.ChipText, VerticalAlignment = VerticalAlignment.Center });
            string badge = AnimCapabilities.Badge(CapabilityOf(node));
            if (badge.Length > 0)
                content.Children.Add(new Border
                {
                    Background = _theme.HintFill,
                    BorderBrush = _theme.HintStroke,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(2),
                    Padding = new Thickness(3, 0, 3, 0),
                    Margin = new Thickness(5, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = badge,
                        Foreground = _theme.ChipText,
                        FontSize = 9,
                        FontWeight = FontWeights.SemiBold,
                    },
                });

            var chip = new Border
            {
                Background = fill,
                BorderBrush = stroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Margin = new Thickness(0, 0, 5, 5),
                Padding = new Thickness(6, 2, 6, 2),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = stroke,   // remembered so the selection highlight can be undone
                ToolTip = "#" + node.Id + (string.IsNullOrEmpty(node.Name) ? "" : " " + node.Name) +
                          "\n" + AnimCapabilities.Describe(node, CapabilityOf(node)),
                Child = content,
            };
            chip.MouseLeftButtonUp += delegate { SelectNode(node.Id); };
            // Also a drag source for the behaviour timeline, so the map stays the ONE list of animations.
            // A second list in the timeline pane could disagree with this one after an edit.
            if (_timeline != null) _timeline.MakeDragSource(chip, node.Id);
            return chip;
        }

        // ---- selection detail ----

        private void SelectNode(int id)
        {
            AnimNode node;
            if (!_nodesById.TryGetValue(id, out node)) return;

            _selectedNode = node;
            RefreshPlayOnPreview();
            HighlightChip(id);

            _detailTitle.Text = "#" + node.Id + (string.IsNullOrEmpty(node.Name) ? "" : "  \"" + node.Name + "\"");

            string status;
            if (!node.IsReachable)
            {
                // Explain WHY it never plays — the common case is an animation that is fully built (has frames
                // and its own exits) but that nothing transitions INTO, i.e. it was authored but never wired up.
                status = _tickClock
                    ? "Never runs: nothing reachable selects it, runs it, contains it or enters it, and it is not the route, Fall, Dragged or Thrown."
                    : "Never played — no transition, spawn, or entry point (drag/fall/kill/sync) leads into it.";
                if (node.Frames.Length > 0 || node.Edges.Count > 0)
                    status += " It has " + node.Frames.Length + " frame(s) and " + node.Edges.Count +
                        " exit(s), so it looks complete but was never hooked up.";
            }
            else
            {
                status = (node.IsRoot ? "Entry animation (the engine can start here). " : "") + "Reachable.";
            }
            if (!string.IsNullOrEmpty(node.Action) && node.Action != "none") status += "  Action: " + node.Action + ".";
            _detailStatus.Text = status;
            // The physics in prose, which is the thing the map's name and colour cannot say.
            _capabilityText.Text = AnimCapabilities.Describe(node, CapabilityOf(node));

            RenderFrames(node);
            RenderTransitions(node);
        }

        private void HighlightChip(int id)
        {
            if (_selectedChip != null)
            {
                _selectedChip.BorderBrush = (Brush)_selectedChip.Tag;
                _selectedChip.BorderThickness = new Thickness(1);
            }
            Border chip;
            if (_chipsById.TryGetValue(id, out chip))
            {
                chip.BorderBrush = _theme.Text;
                chip.BorderThickness = new Thickness(2);
                chip.BringIntoView();
                _selectedChip = chip;
            }
        }

        private void RenderFrames(AnimNode node)
        {
            StopPlay();
            _playFrames.Clear();
            _frameStrip.Children.Clear();
            _playIndex = 0;

            bool anyDecoded = false, allBlank = true;
            if (_sprite != null && node.Frames != null)
                foreach (int frameIndex in node.Frames)
                {
                    BitmapSource bmp = _sprite.Frame(frameIndex);
                    if (bmp == null) continue;
                    anyDecoded = true;
                    if (!_sprite.IsBlank(frameIndex)) allBlank = false;
                    _playFrames.Add(bmp);
                    _frameStrip.Children.Add(MakeStripThumb(bmp, _playFrames.Count - 1));
                }

            // Say which tiles play, and — the answer to "why does this show nothing?" — flag a frame that is a
            // fully transparent tile, which the sheet uses to make the pet invisible during a state.
            if (node.Frames == null || node.Frames.Length == 0)
                _framesInfo.Text = "No sprite frames — this animation draws nothing on screen.";
            else
            {
                string list = string.Join(", ", System.Linq.Enumerable.Take(node.Frames, 24));
                if (node.Frames.Length > 24) list += ", …";
                _framesInfo.Text = "Frames: " + list +
                    (anyDecoded && allBlank ? "  — a blank (transparent) tile: the companion is invisible here, so nothing shows." : "");
            }

            if (_playFrames.Count > 0)
            {
                _frameImage.Source = _playFrames[0];
                _framePreviewBox.Visibility = Visibility.Visible;
                _playButton.IsEnabled = _playFrames.Count > 1;
            }
            else
            {
                _frameImage.Source = null;
                _framePreviewBox.Visibility = Visibility.Collapsed;
                _playButton.IsEnabled = false;
            }
        }

        private UIElement MakeStripThumb(BitmapSource bmp, int frameSlot)
        {
            var img = new Image { Source = bmp, Stretch = Stretch.Uniform, Height = 44 };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
            var border = new Border
            {
                Background = _theme.PreviewBg,
                BorderBrush = _theme.Border,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 4, 0),
                Padding = new Thickness(2),
                Cursor = System.Windows.Input.Cursors.Hand,
                Child = img,
            };
            border.MouseLeftButtonUp += delegate { StopPlay(); _playIndex = frameSlot; _frameImage.Source = bmp; };
            return border;
        }

        private void RenderTransitions(AnimNode node)
        {
            _transitions.Children.Clear();
            if (node.Edges.Count == 0)
            {
                _transitions.Children.Add(new TextBlock { Text = "No outgoing transitions.", Foreground = _theme.Muted });
                return;
            }
            _transitions.Children.Add(new TextBlock { Text = "Goes to:", Foreground = _theme.Muted, Margin = new Thickness(0, 0, 0, 2) });
            foreach (AnimEdge edge in node.Edges)
                _transitions.Children.Add(MakeTransitionRow(edge));
        }

        private UIElement MakeTransitionRow(AnimEdge edge)
        {
            AnimNode target;
            bool known = _nodesById.TryGetValue(edge.To, out target);
            string name = known && !string.IsNullOrEmpty(target.Name) ? " " + target.Name : "";
            string kind = edge.Kind == "sequence" ? "" : "  [" + edge.Kind + "]";
            string prob = edge.Probability <= 0 ? "  never" : "  " + edge.Probability + "%";
            string text = "→ #" + edge.To + name + prob + kind;

            var row = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                Foreground = edge.Probability <= 0 ? _theme.Muted : _theme.Text,
                Margin = new Thickness(8, 1, 0, 1),
            };
            if (known)
            {
                row.Cursor = System.Windows.Input.Cursors.Hand;
                int to = edge.To;
                row.MouseLeftButtonUp += delegate { SelectNode(to); };
            }
            return row;
        }

        private void ResetDetail()
        {
            StopPlay();
            _selectedChip = null;
            _selectedNode = null;
            RefreshPlayOnPreview();
            _detailTitle.Text = "Nothing selected";
            _detailStatus.Text = "Click a node in the map to inspect it.";
            _capabilityText.Text = "";
            _framesInfo.Text = "";
            _frameStrip.Children.Clear();
            _transitions.Children.Clear();
            _frameImage.Source = null;
            _framePreviewBox.Visibility = Visibility.Collapsed;
            _playButton.IsEnabled = false;
        }

        // ---- frame playback ----

        private void TogglePlay()
        {
            if (_playTimer.IsEnabled) StopPlay();
            else if (_playFrames.Count > 1) { _playTimer.Start(); _playButton.Content = "⏸ Stop"; }
        }

        private void StepPlay()
        {
            if (_playFrames.Count == 0) { StopPlay(); return; }
            _playIndex = (_playIndex + 1) % _playFrames.Count;
            _frameImage.Source = _playFrames[_playIndex];
        }

        private void StopPlay()
        {
            _playTimer.Stop();
            _playButton.Content = "▶ Play";
        }

        // ---- preview / install ----

        private void Preview()
        {
            RemovePreview();
            string error;
            _preview = _pets.SpawnPreview(_editor.Text ?? "", out error);
            if (_preview == null)
            {
                SetStatus("Preview refused: " + error);
                return;
            }
            _removeButton.IsEnabled = true;
            RefreshPlayOnPreview();
            SetStatus("Previewing on your desktop. It is temporary: not saved, not in your companion mix, and gone " +
                "when you close this window. Click an animation in the map and use “Preview highlighted " +
                "action” to make it play that one now.");
        }

        private void RemovePreview()
        {
            ICompanionPreview preview = _preview;
            _preview = null;
            _removeButton.IsEnabled = false;
            RefreshPlayOnPreview();
            if (_timeline != null) _timeline.RunFinished();
            if (preview == null) return;
            try { preview.Remove(); } catch { }
        }

        /// <summary>
        /// The enablement RULE on its own, so it can be asserted without a window. Static and parameterised
        /// rather than inlined into RefreshPlayOnPreview, because that method reads four pieces of live WPF
        /// state and a headless self-test cannot reach any of them; the rule is the part worth testing and
        /// the part that would silently invert.
        /// </summary>
        internal static bool CanPlayOnPreview(bool hostPresent, bool previewAlive, string selectedName)
        {
            return hostPresent && previewAlive && !string.IsNullOrWhiteSpace(selectedName);
        }

        /// <summary>
        /// Enable "Preview highlighted action" only when it can actually do something: a preview alive on the
        /// desktop, a node selected, and that node NAMED.
        ///
        /// The name is the load-bearing condition and it is easy to miss. IHost.TryPlayAnimation resolves by
        /// name against the running pet's own XML, so an animation the author never named cannot be asked for
        /// at all however clearly the map shows it. Disabling with a reason beats a button that silently does
        /// nothing on one node out of thirteen. (This block was stacked on CanPlayOnPreview's until 1.1.18,
        /// where IntelliSense showed it in place of the rule: RA-147.)
        /// </summary>
        private void RefreshPlayOnPreview()
        {
            bool live = _preview != null && _preview.IsAlive && _preview.Pet != null;
            bool named = _selectedNode != null && !string.IsNullOrWhiteSpace(_selectedNode.Name);
            // A tick-clock companion has no classic animation for IHost.TryPlayAnimation to find: its behaviour layer
            // chooses what runs (the host keeps its classic set empty), so the button is withheld with that reason.
            _playOnPreviewButton.IsEnabled = !_tickClock && CanPlayOnPreview(_host != null, live, named ? _selectedNode.Name : null);
            _playOnPreviewButton.ToolTip =
                _tickClock ? TickClockPlayRefusal :
                _host == null ? "No host service available." :
                !live ? "Put a preview on your desktop first." :
                _selectedNode == null ? "Click an animation in the map to choose one." :
                !named ? "This animation has no name, so the engine cannot be asked for it by name." :
                "Play “" + _selectedNode.Name + "” on the preview companion now.";
        }

        /// <summary>
        /// Ask the LIVE preview to play the selected animation now, rather than waiting for the pet's own
        /// transition weights to choose it. This pet reaches `jump` on 4 of 43 hub picks, so watching one
        /// happen by chance takes a while, and a fall or a climb needs the pet to be in the right place first.
        ///
        /// The engine takes over again immediately afterwards: this sets the CURRENT animation, and what
        /// follows is whatever that animation's own transitions say. That is the honest behaviour to describe,
        /// because an author who expects the pet to freeze on the pose will otherwise read the handover as a bug.
        /// </summary>
        private void PlaySelectedOnPreview()
        {
            if (_host == null || _selectedNode == null) return;
            if (_preview == null || !_preview.IsAlive || _preview.Pet == null)
            {
                // Reachable by the preview dying between the click and here (the host removes every preview at
                // shutdown), so it refuses rather than dereferencing a stale handle.
                RefreshPlayOnPreview();
                SetStatus("The preview is gone. Put one on your desktop first.");
                return;
            }
            string name = (_selectedNode.Name ?? "").Trim();
            if (name.Length == 0) { SetStatus("That animation has no name, so it cannot be requested by name."); return; }
            if (_tickClock) { SetStatus(TickClockPlayRefusal); return; }

            bool played;
            try { played = _host.TryPlayAnimation(_preview.Pet, name); }
            catch { played = false; }

            if (!played)
            {
                SetStatus("The preview would not play “" + name + "”. The running companion is built from the " +
                    "XML as it was when you pressed Preview, so re-preview if you have edited it since.");
                return;
            }
            SetStatus("Playing “" + name + "” on the preview. The engine takes over again when it ends, so what " +
                "happens next is whatever that animation's own transitions say.");
        }

        /// <summary>
        /// Run a behaviour chain: spawn the compiled debug pet as the preview.
        ///
        /// It goes through the SAME single preview slot as "Preview on my desktop" on purpose. Two preview
        /// owners would be two things that can each leave a pet behind, and the window's Closed handler can
        /// only clean up one of them.
        /// </summary>
        private bool RunDebugPet(string debugXml)
        {
            // The chain builds on a pool thread (RA-133), so this can be reached after Close, and a preview
            // spawned then would have no window left to remove it (RA-140).
            if (_closed) return false;
            if (_pets == null)
            {
                SetStatus("No companion service available — running a chain needs the Companions permission.");
                return false;
            }
            RemovePreview();
            string error;
            _preview = _pets.SpawnPreview(debugXml, out error);
            if (_preview == null)
            {
                SetStatus("The chain would not spawn: " + error);
                return false;
            }
            _removeButton.IsEnabled = true;
            // The chain pet is a DIFFERENT XML (clones wired nose-to-tail), so the map's node names do not
            // exist on it. Refresh anyway rather than leaving the button enabled from a previous preview:
            // the handle it would have used is already gone.
            RefreshPlayOnPreview();
            SetStatus("Running the chain on a temporary companion. Its animations are clones wired nose-to-tail, so " +
                "the engine runs the chain with its own timing and physics — nothing here is simulated.");
            return true;
        }

        private void Install()
        {
            string id = (_installId.Text ?? "").Trim();
            string xml = _editor.Text ?? "";
            SetStatus(StudioInstall.Install(_pets, id, xml,
                question => MessageBox.Show(this, question, "Replace installed companion", MessageBoxButton.YesNo,
                    MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes,
                () => string.Equals(id, (_installId.Text ?? "").Trim(), StringComparison.Ordinal)
                    && string.Equals(xml, _editor.Text ?? "", StringComparison.Ordinal)));
        }

        private void SetStatus(string text)
        {
            _status.Text = text ?? "";
        }

        /// <summary>A sensible default install id: the pet folder's name, which is how pets are laid out on
        /// disk (…\pets\&lt;id&gt;\animations.xml).</summary>
        private static string SuggestId(string path)
        {
            try
            {
                string folder = Path.GetFileName(Path.GetDirectoryName(path));
                return string.IsNullOrWhiteSpace(folder) ? "" : folder;
            }
            catch { return ""; }
        }
    }
}
