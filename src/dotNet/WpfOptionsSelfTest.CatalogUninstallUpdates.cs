using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using DesktopAICompanion.Wpf;

namespace DesktopAICompanion
{
    internal static partial class WpfOptionsSelfTest
    {
        private enum UpdateRemovalRoute { Catalog, Personal, Open, Check, Download, OpenBundled }

        private static bool CatalogUninstallUpdates(StringBuilder sb)
        {
            if (!FoldersApart(Path.GetTempPath(), AppPaths.DataRoot))
                return Check(sb, "fd1117 updates: a private TEMP library is available for the uninstall cases", false);
            string root = Directory.CreateTempSubdirectory("dp-wpf-uninstall-updates-").FullName;
            string previousLibrary = AppPaths.LibraryOverrideForSelfTest, previousBundle = AppPaths.BundledOverrideForSelfTest;
            var previousTransport = RemoteCatalogClient.SharedTransportForSelfTest;
            var previousClassified = CompanionsPaneControl.StaleClassifiedForSelfTest;
            var previousAsk = CompanionsPaneControl.AskSeam;
            var previousInform = CompanionsPaneControl.InformSeam;
            var previousScreen = CompanionsPaneControl.RemoveFromScreenSeam;
            var previousContext = SynchronizationContext.Current;
            bool ok = true, drained = true;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                CompanionsPaneControl.InformSeam = delegate { };
                CompanionsPaneControl.RemoveFromScreenSeam = delegate { };
                foreach (UpdateRemovalRoute route in Enum.GetValues(typeof(UpdateRemovalRoute)))
                {
                    var probe = new UpdateRemovalProbe(route, Path.Combine(root, route.ToString()));
                    try { ok &= probe.Run(sb); }
                    catch (Exception ex) { ok &= Check(sb, "fd1117 updates: " + route + " fixture completed (" + ex.GetType().Name + ": " + ex.Message + ")", false); }
                    drained = probe.Drained;
                    if (!drained)
                    {
                        ok &= Check(sb, "fd1117 updates: " + route + " catalog work drained before switching test libraries", false);
                        break;
                    }
                }
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                AppPaths.LibraryOverrideForSelfTest = previousLibrary;
                AppPaths.BundledOverrideForSelfTest = previousBundle;
                RemoteCatalogClient.SharedTransportForSelfTest = previousTransport;
                RemoteCatalogClient.InvalidateShared();
                CompanionsPaneControl.StaleClassifiedForSelfTest = previousClassified;
                CompanionsPaneControl.AskSeam = previousAsk;
                CompanionsPaneControl.InformSeam = previousInform;
                CompanionsPaneControl.RemoveFromScreenSeam = previousScreen;
                try { Directory.Delete(root, true); } catch (IOException) { }
                ok &= Check(sb, "fd1117 updates: the loaded panes released their private libraries", !Directory.Exists(root));
            }
            return ok;
        }

        // Each run has its own pane and library. A and B are outdated. The Download case installs C.
        // Only the chosen worker waits, after the real classification of A and B.
        private sealed class UpdateRemovalProbe
        {
            private const string Alpha = "fd1117-alpha", Beta = "fd1117-beta", Gamma = "fd1117-gamma";
            private const string AlphaName = "Gallery Alpha", BetaName = "Gallery Beta", GammaName = "Gallery Gamma";
            private const string AssetBase = "https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/Companions/";
            private const int TimeoutMs = 12000;
            private readonly UpdateRemovalRoute route;
            private readonly string library, bundled;
            private readonly byte[] bundledAlpha = Definition(AlphaName, "bundled");
            private readonly string catalogOwner = "fd1117-" + Guid.NewGuid().ToString("N");
            private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            private readonly TaskCompletionSource<string[]> classified = new TaskCompletionSource<string[]>();
            private readonly TaskCompletionSource<bool> release = new TaskCompletionSource<bool>();
            private readonly List<string> questions = new List<string>();
            private int armed, openFetches, checkFetches;
            private int finishedScans;
            private volatile bool lateWorker;
            internal bool Drained { get; private set; } = true;
            private CompanionsPaneControl pane;
            private Panel installed, available, updates;
            private Button checkButton;
            private TextBlock status;

            internal UpdateRemovalProbe(UpdateRemovalRoute route, string root)
            {
                this.route = route;
                library = Path.Combine(root, "library");
                bundled = Path.Combine(root, "bundled");
            }

            private static byte[] Definition(string name, string revision)
            {
                string xml = Properties.Resources.animations.Replace("<petname>eSheep</petname>", "<petname>" + name + "</petname>");
                return Encoding.UTF8.GetBytes(xml + "\n<!-- " + revision + " -->");
            }

            private static string DefinitionPath(string root, string id) { return Path.Combine(root, id, "animations.xml"); }

            private static void Place(string root, string id, byte[] bytes)
            {
                Directory.CreateDirectory(Path.Combine(root, id));
                File.WriteAllBytes(DefinitionPath(root, id), bytes);
            }

            private void Install(string id, string name)
            {
                byte[] old = Definition(name, "installed");
                var entry = new CatalogCompanion { Id = id, Name = name, Sha256 = CompanionProvenance.HashBytes(old) };
                TickInstallPlan plan = CatalogTickInstall.PlanInstall(entry, null, library, bundled, true);
                var outcome = CatalogTickInstall.Execute(plan, new Dictionary<string, byte[]> { { "", old } }, CatalogConsent.To(plan), library, bundled, null);
                if (!outcome.Complete) throw new InvalidOperationException(outcome.Refusal ?? outcome.Error ?? "Fixture installation stopped for " + id);
            }

            private T Field<T>(string name) where T : class
            {
                return (T)typeof(CompanionsPaneControl).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pane);
            }

            private static Border Card(Panel grid, string name)
            {
                return grid.Children.OfType<Border>().FirstOrDefault(card => TextOf(card).Contains(name));
            }

            private static Button ActionButton(Border card, string caption)
            {
                var buttons = new List<Button>();
                CollectAll(card, buttons);
                return buttons.FirstOrDefault(button => Equals(button.Content, caption));
            }

            private static bool Press(Button button)
            {
                if (button == null || !button.IsEnabled) return false;
                button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                return true;
            }

            private bool Cards(Panel grid, params string[] names)
            {
                string action = ReferenceEquals(grid, updates) ? "Update" : "Download";
                return grid.Children.Count == names.Length && names.All(name => ActionButton(Card(grid, name), action) != null) &&
                    grid.Visibility == (names.Length == 0 ? Visibility.Collapsed : Visibility.Visible);
            }

            private void AfterClassification(RemoteCatalog catalog, string[] ids)
            {
                if (catalog.Pets.Count == 0 || catalog.Pets[0].Author != catalogOwner) return;
                try
                {
                    if (Interlocked.Exchange(ref armed, 0) == 0) return;
                    // A synchronous mutant must be able to return to the dispatcher. It fails the worker witness.
                    bool offUi = !dispatcher.CheckAccess();
                    classified.TrySetResult(offUi && catalog.Pets.Any(pet => pet.Id == Gamma) ? ids : Array.Empty<string>());
                    if (offUi && !release.Task.Wait(TimeoutMs * 2)) lateWorker = true;
                }
                finally { Interlocked.Increment(ref finishedScans); }
            }

            internal bool Run(StringBuilder sb)
            {
                AppPaths.LibraryOverrideForSelfTest = Directory.CreateDirectory(library).FullName;
                AppPaths.BundledOverrideForSelfTest = Directory.CreateDirectory(bundled).FullName;
                bool open = route == UpdateRemovalRoute.Open || route == UpdateRemovalRoute.OpenBundled;
                bool personal = route == UpdateRemovalRoute.Personal || route == UpdateRemovalRoute.OpenBundled;
                byte[] personalBytes = Definition(AlphaName, "personal");
                if (personal) { Place(bundled, Alpha, bundledAlpha); Place(library, Alpha, personalBytes); }
                else Install(Alpha, AlphaName);
                Install(Beta, BetaName);
                var names = new Dictionary<string, string> { { Alpha, AlphaName }, { Beta, BetaName }, { Gamma, GammaName } };
                var assets = names.ToDictionary(item => item.Key, item => Definition(item.Value, "catalog"));
                byte[] catalogBytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    version = 1,
                    companions = names.Select(item => new { id = item.Key, name = item.Value, author = catalogOwner, url = AssetBase + item.Key + "/animations.xml",
                        sha256 = CompanionProvenance.HashBytes(assets[item.Key]), bytes = assets[item.Key].Length }).ToArray(),
                    packs = Array.Empty<object>(), modules = Array.Empty<object>()
                });
                var parsed = RemoteCatalogClient.ParseBytes(catalogBytes);
                var alpha = parsed.Pets.Single(pet => pet.Id == Alpha);
                bool correctOrigin = CatalogTickInstall.KindOf(Alpha, library).Kind == (personal ? CatalogKind.NotCatalog : CatalogKind.Recorded) &&
                    CompanionProvenance.FreshnessOfInstalled(alpha) == (personal ? CompanionFreshness.UnknownProvenance : CompanionFreshness.UpdateAvailable) &&
                    (!personal || (!File.Exists(Path.Combine(library, Alpha, CompanionProvenance.StampFileName)) &&
                        File.ReadAllBytes(DefinitionPath(library, Alpha)).SequenceEqual(personalBytes)));
                CompanionsPaneControl.AskSeam = delegate (string title, string question) { questions.Add(question); return true; };
                RemoteCatalogClient.InvalidateShared();
                RemoteCatalogClient.SharedTransportForSelfTest = delegate (bool proxySignIn, CancellationToken token)
                {
                    token.ThrowIfCancellationRequested();
                    if (proxySignIn) Interlocked.Increment(ref checkFetches); else Interlocked.Increment(ref openFetches);
                    return Task.FromResult(catalogBytes);
                };
                CompanionsPaneControl.StaleClassifiedForSelfTest = AfterClassification;
                using (var transport = new UpdateAssetResponse(AssetBase + Gamma + "/animations.xml", assets[Gamma]))
                using (var source = new HwndSource(new HwndSourceParameters("Companion uninstall Updates")
                    { ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 800, Height = 600 }))
                {
                    pane = new CompanionsPaneControl { AssetTransportForSelfTest = transport };
                    installed = Field<Panel>("_grid"); available = Field<Panel>("_availableGrid"); updates = Field<Panel>("_updatesGrid");
                    status = Field<TextBlock>("_status"); checkButton = Field<Button>("_checkButton");
                    if (open) Interlocked.Exchange(ref armed, 1);
                    try
                    {
                        source.RootVisual = pane;
                        if (open)
                            return Race(sb, correctOrigin, transport, assets[Gamma]);
                        bool painted = PumpUntil(() => pane.IsLoaded && Cards(updates, AlphaName, BetaName), TimeoutMs);
                        if (!painted) throw new InvalidOperationException("The first catalog did not paint both update cards. " + status.Text);
                        if (route == UpdateRemovalRoute.Check || route == UpdateRemovalRoute.Download)
                            return Race(sb, correctOrigin, transport, assets[Gamma]);
                        return Idle(sb, correctOrigin);
                    }
                    finally
                    {
                        release.TrySetResult(true);
                        // Open publishes its catalog in the dispatcher continuation after the classified worker.
                        // Check re-enables its button in finally; Download clears IsBusy there. Wait while still
                        // attached so both continuations can report completion, then unload to cancel pending work.
                        Drained = PumpUntil(() => Volatile.Read(ref finishedScans) > 0 && Field<RemoteCatalog>("_lastCatalog") != null &&
                            checkButton.IsEnabled && !pane.IsBusy, TimeoutMs);
                        source.RootVisual = null;
                        PumpDispatcher();
                    }
                }
            }

            private bool Uninstall()
            {
                questions.Clear();
                return Press(ActionButton(Card(installed, AlphaName), "Uninstall")) && questions.Count == 1 &&
                    !Directory.Exists(Path.Combine(library, Alpha)) && File.Exists(DefinitionPath(library, Beta)) &&
                    status.Text == "Uninstalled " + AlphaName + ".";
            }

            private bool OrdinaryUninstallKeptBundle()
            {
                string path = DefinitionPath(bundled, Alpha);
                return File.Exists(path) && File.ReadAllBytes(path).SequenceEqual(bundledAlpha) &&
                    questions.SequenceEqual(new[] { "Uninstall “" + AlphaName + "”? This deletes it from your companion library." });
            }

            private bool Idle(StringBuilder sb, bool correctOrigin)
            {
                bool personal = route == UpdateRemovalRoute.Personal;
                Border other = Card(updates, BetaName);
                Button otherButton = ActionButton(other, "Update");
                // Rebuilding the unrelated card would silently re-enable its button.
                if (otherButton != null) otherButton.IsEnabled = false;
                bool removed = Uninstall();
                bool fallbackKept = !personal || OrdinaryUninstallKeptBundle();
                return Check(sb, "fd1117 updates: " + (personal ? "ordinary uninstall with a bundled fallback" : "catalog uninstall") +
                    " removes only its update card and keeps the other button and the uninstall status (" + status.Text + ", Updates " +
                    updates.Children.Count + ", Available " + available.Children.Count + ")",
                    correctOrigin && removed && openFetches == 1 && checkFetches == 0 && fallbackKept && Cards(updates, BetaName) &&
                    ReferenceEquals(other, Card(updates, BetaName)) && otherButton != null && !otherButton.IsEnabled &&
                    ReferenceEquals(otherButton, ActionButton(other, "Update")) &&
                    (personal ? Cards(available, GammaName) : Cards(available, AlphaName, GammaName)));
            }

            private bool Race(StringBuilder sb, bool correctOrigin, UpdateAssetResponse transport, byte[] expectedAsset)
            {
                bool isCheck = route == UpdateRemovalRoute.Check, download = route == UpdateRemovalRoute.Download;
                bool pressed = true;
                if (isCheck || download)
                {
                    Interlocked.Exchange(ref armed, 1);
                    pressed = Press(isCheck ? checkButton : ActionButton(Card(available, GammaName), "Download"));
                }
                bool waiting = pressed && PumpUntil(() => classified.Task.IsCompleted, TimeoutMs);
                string[] seen = waiting ? classified.Task.Result : Array.Empty<string>();
                bool reached = waiting && pane.IsLoaded && seen.SequenceEqual(new[] { Alpha, Beta }) &&
                    openFetches == 1 && checkFetches == (isCheck ? 1 : 0);
                bool downloaded = !download || (transport.Requests == 1 && pane.IsBusy &&
                    File.Exists(DefinitionPath(library, Gamma)) && File.ReadAllBytes(DefinitionPath(library, Gamma)).SequenceEqual(expectedAsset) &&
                    CatalogTickInstall.KindOf(Gamma, library).Kind == CatalogKind.Recorded);
                bool removed = false;
                try { if (waiting) removed = Uninstall(); }
                finally { release.TrySetResult(true); }
                bool continued = PumpUntil(() => isCheck ? checkButton.IsEnabled : download ? !pane.IsBusy : Card(updates, BetaName) != null, TimeoutMs);
                bool bundledOpen = route == UpdateRemovalRoute.OpenBundled;
                bool availableCorrect = bundledOpen ? OrdinaryUninstallKeptBundle() && Cards(available, GammaName)
                    : download ? Cards(available, AlphaName) : Cards(available, AlphaName, GammaName);
                string label = bundledOpen ? "Open omits the bundled-only companion from Updates and Available"
                    : route + " paints only the surviving update after uninstall during its classified result";
                bool ok = Check(sb, "fd1117 updates: " + label + " (" +
                    string.Join(", ", seen) + "; Updates " + updates.Children.Count + ", Available " + available.Children.Count + "; " + status.Text + ")",
                    correctOrigin && reached && downloaded && removed && continued && !lateWorker && Cards(updates, BetaName) && availableCorrect &&
                    (isCheck || status.Text == "Uninstalled " + AlphaName + "."));
                if (isCheck)
                    ok &= Check(sb, "fd1117 updates: Check counts the single painted update and both available companions (" + status.Text + ")",
                        reached && removed && continued && status.Text == "1 companion has an update, 2 new companions available to download.");
                return ok;
            }
        }

        private sealed class UpdateAssetResponse : HttpMessageHandler
        {
            private readonly string url;
            private readonly byte[] bytes;
            internal int Requests;
            internal UpdateAssetResponse(string url, byte[] bytes) { this.url = url; this.bytes = bytes; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                if (request.RequestUri.AbsoluteUri != url) throw new InvalidOperationException("Unexpected fixture asset " + request.RequestUri);
                Interlocked.Increment(ref Requests);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes), RequestMessage = request });
            }
        }
    }
}
