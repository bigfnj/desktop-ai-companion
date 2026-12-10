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
using DesktopAICompanion.Plugins;
using DesktopAICompanion.Wpf;

namespace DesktopAICompanion
{
    internal static partial class WpfOptionsSelfTest
    {
        private enum UpdateTargetRoute { ModuleUninstall, AlreadyAbsent, CancelledFirstInstall, RemovedInFlight, RemovedDuringConfirmation, InvalidRetry }

        // catfu-1208: an Update card outlives its companion. N-companions-module-uninstall-update-card-01: a module's granted
        // UninstallType removes a companion the pane shows an Update card for, and only the catalog's Forget reaches the pane.
        // N-companions-update-target-gone-01: an Update whose companion is no longer in the writable library would be a first
        // install reported as "Updated"; the card is pressed after the companion went outside the app, after the pane's own
        // Cancel of an unfinished first install, and while the download is paused. Each route has its own loaded pane and
        // private library; Beta's card is the survivor, and Gamma's Download the ordinary install of an absent companion.
        private static bool CatalogUpdateTargets(StringBuilder sb)
        {
            if (!FoldersApart(Path.GetTempPath(), AppPaths.DataRoot))
                return Check(sb, "catfu-1208 updates: a private TEMP library is available for the update-target cases", false);
            string root = Directory.CreateTempSubdirectory("dp-wpf-update-target-").FullName;
            string previousLibrary = AppPaths.LibraryOverrideForSelfTest, previousBundle = AppPaths.BundledOverrideForSelfTest;
            var previousTransport = RemoteCatalogClient.SharedTransportForSelfTest;
            var previousAsk = CompanionsPaneControl.AskSeam;
            var previousInform = CompanionsPaneControl.InformSeam;
            var previousScreen = CompanionsPaneControl.RemoveFromScreenSeam;
            var previousContext = SynchronizationContext.Current;
            bool ok = true;
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                CompanionsPaneControl.RemoveFromScreenSeam = delegate { };
                foreach (UpdateTargetRoute route in Enum.GetValues(typeof(UpdateTargetRoute)))
                {
                    var probe = new UpdateTargetProbe(route, Path.Combine(root, route.ToString()));
                    try { ok &= probe.Run(sb); }
                    catch (Exception ex) { ok &= Check(sb, "catfu-1208 updates: " + route + " fixture completed (" + ex.GetType().Name + ": " + ex.Message + ")", false); }
                    if (!probe.Drained)
                    {
                        ok &= Check(sb, "catfu-1208 updates: " + route + " catalog work drained before switching test libraries", false);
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
                CompanionsPaneControl.AskSeam = previousAsk;
                CompanionsPaneControl.InformSeam = previousInform;
                CompanionsPaneControl.RemoveFromScreenSeam = previousScreen;
                try { Directory.Delete(root, true); } catch (IOException) { }
                ok &= Check(sb, "catfu-1208 updates: the loaded panes released their private libraries", !Directory.Exists(root));
            }
            return ok;
        }

        private sealed class UpdateTargetProbe
        {
            private const string Alpha = "catfu-alpha", Beta = "catfu-beta", Gamma = "catfu-gamma";
            private const string AlphaName = "Target Alpha", BetaName = "Target Beta", GammaName = "Target Gamma";
            private const string AssetBase = "https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/Companions/";
            private const int TimeoutMs = 12000;
            // The answer an Update of a companion that is not there gives, in words chosen here.
            private const string GoneReason = "“" + AlphaName + "” is no longer in your companion library, so there is nothing to update.";
            private const string Gone = "The app did not install or update any of the companion's files: " + GoneReason;
            private readonly UpdateTargetRoute route;
            private readonly string library, bundled;
            private readonly string catalogOwner = "catfu-" + Guid.NewGuid().ToString("N");
            internal bool Drained { get; private set; } = true;
            private CompanionsPaneControl pane;
            private Panel installed, available, updates;
            private TextBlock status;

            internal UpdateTargetProbe(UpdateTargetRoute route, string root)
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

            private static string AssetUrl(string id) { return AssetBase + id + "/animations.xml"; }

            private string InLibrary(string id, string name) { return Path.Combine(library, id, name); }

            private string Main(string id) { return InLibrary(id, "animations.xml"); }

            private TickInstallOutcome Install(string id, string name, CatalogSeams seams)
            {
                byte[] old = Definition(name, "installed");
                var entry = new CatalogCompanion { Id = id, Name = name, Sha256 = CompanionProvenance.HashBytes(old) };
                TickInstallPlan plan = CatalogTickInstall.PlanInstall(entry, null, library, bundled, true);
                return CatalogTickInstall.Execute(plan, new Dictionary<string, byte[]> { { "", old } }, CatalogConsent.To(plan), library, bundled, seams);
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

            // The pane's action settled: no download in flight, and whatever it posted has run.
            private bool Settled()
            {
                bool idle = PumpUntil(() => !pane.IsBusy, TimeoutMs);
                PumpDispatcher();
                return idle;
            }

            private bool AlphaAbsent()
            {
                return !File.Exists(Main(Alpha)) && !File.Exists(InLibrary(Alpha, CompanionProvenance.StampFileName)) &&
                    !File.Exists(InLibrary(Alpha, CatalogTickInstall.RecordFileName));
            }

            internal bool Run(StringBuilder sb)
            {
                AppPaths.LibraryOverrideForSelfTest = Directory.CreateDirectory(library).FullName;
                AppPaths.BundledOverrideForSelfTest = Directory.CreateDirectory(bundled).FullName;
                var names = new Dictionary<string, string> { { Alpha, AlphaName }, { Beta, BetaName }, { Gamma, GammaName } };
                var assets = names.ToDictionary(item => item.Key, item => Definition(item.Value, "catalog"));
                // N-catalog-retry-recheck-copy-01 (hostfu-1209): the catalog serves Gamma as a file that verifies against its
                // listed SHA-256 but is not a companion definition, so a Download of it stops at validation.
                if (route == UpdateTargetRoute.InvalidRetry) assets[Gamma] = Encoding.UTF8.GetBytes("this is not a companion definition");
                // Alpha as the route needs it: a plain companion a module may uninstall (no stamp, no record, other bytes than
                // the catalog's), or a catalog install, or a first install stopped at its commit with its main file written.
                string setup = null;
                if (route == UpdateTargetRoute.ModuleUninstall)
                {
                    Directory.CreateDirectory(Path.Combine(library, Alpha));
                    File.WriteAllBytes(Main(Alpha), Definition(AlphaName, "personal"));
                    if (CatalogTickInstall.KindOf(Alpha, library).Kind != CatalogKind.NotCatalog) setup = "the plain Alpha is not a plain folder";
                }
                else if (route == UpdateTargetRoute.CancelledFirstInstall)
                {
                    TickInstallOutcome stopped = Install(Alpha, AlphaName, new CatalogSeams
                    {
                        Fault = delegate (string step) { if (step == "commit") throw new IOException("injected stop at commit"); },
                    });
                    if (stopped.Complete || !File.Exists(Main(Alpha)) || !CatalogTickInstall.HasPending(Alpha, library))
                        setup = "the first install did not stop at its commit with its main file written (" + (stopped.Error ?? stopped.Refusal ?? "finished") + ")";
                }
                else if (!Install(Alpha, AlphaName, null).Complete) setup = "Alpha's install stopped";
                if (!Install(Beta, BetaName, null).Complete) setup = "Beta's install stopped";
                byte[] catalogBytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    version = 1,
                    companions = names.Select(item => new { id = item.Key, name = item.Value, author = catalogOwner, url = AssetUrl(item.Key),
                        sha256 = CompanionProvenance.HashBytes(assets[item.Key]), bytes = assets[item.Key].Length }).ToArray(),
                    packs = Array.Empty<object>(), modules = Array.Empty<object>()
                });
                CompanionsPaneControl.AskSeam = delegate (string title, string question) { return true; };
                CompanionsPaneControl.InformSeam = delegate { };
                RemoteCatalogClient.InvalidateShared();
                RemoteCatalogClient.SharedTransportForSelfTest = delegate (bool proxySignIn, CancellationToken token)
                {
                    token.ThrowIfCancellationRequested();
                    return Task.FromResult(catalogBytes);
                };
                var byUrl = assets.ToDictionary(item => AssetUrl(item.Key), item => item.Value);
                using (var transport = new TargetAssets(byUrl, route == UpdateTargetRoute.RemovedInFlight ? AssetUrl(Alpha) : null))
                using (var source = new HwndSource(new HwndSourceParameters("Companion update targets")
                    { ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 800, Height = 600 }))
                {
                    pane = new CompanionsPaneControl { AssetTransportForSelfTest = transport };
                    installed = Field<Panel>("_grid"); available = Field<Panel>("_availableGrid"); updates = Field<Panel>("_updatesGrid");
                    status = Field<TextBlock>("_status");
                    try
                    {
                        source.RootVisual = pane;
                        bool painted = PumpUntil(() => pane.IsLoaded && Cards(updates, AlphaName, BetaName), TimeoutMs);
                        if (!painted || setup != null)
                            return Check(sb, "catfu-1208 updates: " + route + " fixture painted both update cards (" + (setup ?? status.Text) + ")", false);
                        switch (route)
                        {
                            case UpdateTargetRoute.ModuleUninstall: return ModuleUninstall(sb, transport, assets[Beta]);
                            case UpdateTargetRoute.AlreadyAbsent: return AlreadyAbsent(sb, transport, assets[Gamma]);
                            case UpdateTargetRoute.CancelledFirstInstall: return CancelledFirstInstall(sb, transport);
                            case UpdateTargetRoute.RemovedDuringConfirmation: return RemovedDuringConfirmation(sb, transport);
                            case UpdateTargetRoute.InvalidRetry: return InvalidRetry(sb, transport);
                            default: return RemovedInFlight(sb, transport);
                        }
                    }
                    finally
                    {
                        transport.Resume.TrySetResult(true);
                        Drained = PumpUntil(() => !pane.IsBusy, TimeoutMs);
                        source.RootVisual = null;
                        PumpDispatcher();
                    }
                }
            }

            // N-companions-module-uninstall-update-card-01: the granted manager a module with Companions permission is given
            // (CompanionHost.GetCompanionManager) uninstalls the plain Alpha from a worker thread, as a module may. Nothing
            // calls the pane; once its dispatcher runs, only Beta's card is left, the same card and button, and it updates.
            private bool ModuleUninstall(StringBuilder sb, TargetAssets transport, byte[] betaAsset)
            {
                Border other = Card(updates, BetaName);
                Button otherButton = ActionButton(other, "Update");
                var manager = new CompanionManagerBridge(null, new CompanionHost(null));
                string error = null;
                bool uninstalled = false;
                Task call = Task.Run(delegate { uninstalled = manager.UninstallType(Alpha, out error); });
                bool returned = PumpUntil(() => call.IsCompleted, TimeoutMs);
                bool gone = !Directory.Exists(Path.Combine(library, Alpha));
                bool pruned = returned && PumpUntil(() => Cards(updates, BetaName), 3000);
                bool same = ReferenceEquals(other, Card(updates, BetaName)) && otherButton != null && ReferenceEquals(otherButton, ActionButton(other, "Update"));
                string offered = updates.Children.Count + " update card(s)";
                bool pressed = same && Press(otherButton);
                bool settled = pressed && Settled();
                bool updated = settled && status.Text == "Updated " + BetaName + "." && File.Exists(Main(Beta)) &&
                    File.ReadAllBytes(Main(Beta)).SequenceEqual(betaAsset);
                return Check(sb, "catfu-1208 updates: M1 a module's uninstall of a companion with an Update card takes that card away once the pane's dispatcher runs, and the other card still updates (" +
                    (uninstalled ? "uninstalled" : "not uninstalled: " + error) + "; " + offered + "; " + status.Text + ")",
                    returned && uninstalled && error == null && gone && pruned && same && updated &&
                    transport.RequestsFor(AssetUrl(Alpha)) == 0 && !Directory.Exists(Path.Combine(library, Alpha)));
            }

            // N-companions-update-target-gone-01: the card shown for Alpha is pressed after Alpha's folder went outside the
            // app, which tells the pane nothing. WITNESS: Gamma's Download, an ordinary install of an absent companion.
            private bool AlreadyAbsent(StringBuilder sb, TargetAssets transport, byte[] gammaAsset)
            {
                Button alphaButton = ActionButton(Card(updates, AlphaName), "Update");
                Directory.Delete(Path.Combine(library, Alpha), true);
                bool pressed = Press(alphaButton);
                bool settled = pressed && Settled();
                string said = status.Text;
                bool refused = settled && said == Gone && transport.RequestsFor(AssetUrl(Alpha)) == 0 && AlphaAbsent() &&
                    Card(updates, AlphaName) == null && Cards(updates, BetaName);
                bool downloaded = Press(ActionButton(Card(available, GammaName), "Download")) && Settled() &&
                    status.Text == "Added " + GammaName + " to your companions." && File.Exists(Main(Gamma)) &&
                    File.ReadAllBytes(Main(Gamma)).SequenceEqual(gammaAsset);
                return Check(sb, "catfu-1208 updates: U1 an Update card whose companion is already gone requests nothing, writes nothing, says so and goes away, and a Download of an absent companion still installs (" +
                    said + "; " + transport.RequestsFor(AssetUrl(Alpha)) + " request(s); " + updates.Children.Count + " update card(s); " + status.Text + ")",
                    refused && downloaded);
            }

            // The pane-only route (Claude's delta read of fd1117): a first install stopped after its main file was written is
            // pending, so it is listed with an Update card beside its unfinished card. Cancel removes what it wrote; the Update
            // card, pressed at once, must not install the companion the user just cancelled.
            private bool CancelledFirstInstall(StringBuilder sb, TargetAssets transport)
            {
                Button alphaUpdate = ActionButton(Card(updates, AlphaName), "Update");
                Border unfinishedCard = installed.Children.OfType<Border>().FirstOrDefault(card =>
                    TextOf(card).Any(text => text.Contains("“" + Alpha + "”")) && ActionButton(card, "Remove what it left") != null);
                bool cancelled = Press(ActionButton(unfinishedCard, "Remove what it left")) && AlphaAbsent();
                string cancelSaid = status.Text;
                bool pressed = Press(alphaUpdate);
                bool settled = pressed && Settled();
                return Check(sb, "catfu-1208 updates: U2 an Update pressed after Cancel removed an unfinished first install requests nothing, installs nothing and says the companion is not there (" +
                    cancelSaid + " | " + status.Text + "; " + transport.RequestsFor(AssetUrl(Alpha)) + " request(s); " + updates.Children.Count + " update card(s))",
                    cancelled && settled && status.Text == Gone && transport.RequestsFor(AssetUrl(Alpha)) == 0 && AlphaAbsent() &&
                    !CatalogTickInstall.HasPending(Alpha, library) && Card(updates, AlphaName) == null && Cards(updates, BetaName));
            }

            // The update starts with Alpha installed; its verified download is held, Alpha is removed outside the app, and the
            // download is let go. Nothing is written for Alpha and the pane never says it was updated.
            private bool RemovedInFlight(StringBuilder sb, TargetAssets transport)
            {
                bool pressed = Press(ActionButton(Card(updates, AlphaName), "Update"));
                bool held = pressed && PumpUntil(() => transport.Requested.Task.IsCompleted, TimeoutMs) && pane.IsBusy;
                if (held) Directory.Delete(Path.Combine(library, Alpha), true);
                transport.Resume.TrySetResult(true);
                bool settled = held && Settled();
                return Check(sb, "catfu-1208 updates: U3 an Update whose companion is removed while its download is paused writes nothing and never says Updated (" +
                    status.Text + "; " + transport.RequestsFor(AssetUrl(Alpha)) + " request(s); " + updates.Children.Count + " update card(s))",
                    settled && status.Text == Gone && transport.RequestsFor(AssetUrl(Alpha)) == 1 && AlphaAbsent() &&
                    !Directory.Exists(Path.Combine(library, Alpha)) && Card(updates, AlphaName) == null && Cards(updates, BetaName));
            }

            // Keep the first backup name occupied so the answer must identify the copy made by this Update.
            private bool RemovedDuringConfirmation(StringBuilder sb, TargetAssets transport)
            {
                string record = InLibrary(Alpha, CatalogTickInstall.RecordFileName);
                string stamp = InLibrary(Alpha, CompanionProvenance.StampFileName);
                byte[] originalStamp = File.ReadAllBytes(stamp);
                byte[] damagedRecord = Encoding.UTF8.GetBytes("{ damaged Alpha install record");
                byte[] earlierBackup = Encoding.UTF8.GetBytes("Alpha's earlier backup");
                File.WriteAllBytes(record, damagedRecord);
                File.WriteAllBytes(record + ".damaged", earlierBackup);
                string backupName = CatalogTickInstall.RecordFileName + ".damaged-2";
                string backup = InLibrary(Alpha, backupName);

                int questions = 0;
                bool removed = false;
                CompanionsPaneControl.AskSeam = delegate (string title, string question)
                {
                    questions++;
                    if (title != "Update companion") return false;
                    if (questions == 1)
                        return question.Contains("Set the record aside") && question.Contains(CatalogTickInstall.RecordFileName + ".damaged");
                    if (questions != 2 || !question.Contains("Updating “" + AlphaName + "” replaces your changes") ||
                        !question.Contains(Alpha + "\\animations.xml") || !File.Exists(Main(Alpha))) return false;
                    File.Delete(Main(Alpha));
                    removed = true;
                    return true;
                };
                string dialog = null;
                CompanionsPaneControl.InformSeam = delegate (string title, string text) { if (title == "Update companion") dialog = text; };

                bool settled = Press(ActionButton(Card(updates, AlphaName), "Update")) && Settled();
                string answer = dialog ?? status.Text;
                bool ok = Check(sb, "catfu-1208 updates: U4a losing only the main file during confirmation preserves the approved record backup, refuses the update and removes the stale card (" + answer + ")",
                    settled && questions == 2 && removed && transport.RequestsFor(AssetUrl(Alpha)) == 1 &&
                    File.Exists(backup) && File.ReadAllBytes(backup).SequenceEqual(damagedRecord) &&
                    File.Exists(record + ".damaged") && File.ReadAllBytes(record + ".damaged").SequenceEqual(earlierBackup) &&
                    !File.Exists(Main(Alpha)) && File.Exists(stamp) && File.ReadAllBytes(stamp).SequenceEqual(originalStamp) &&
                    answer.EndsWith(GoneReason, StringComparison.Ordinal) && Cards(updates, BetaName));
                string savedAs = "The damaged record of “" + AlphaName + "” was set aside as " + Alpha + "\\" + backupName + ".";
                ok &= Check(sb, "catfu-1208 updates: U4b the missing-target refusal names the numbered backup the Update actually saved (" + answer + ")",
                    status.Text.StartsWith(savedAs, StringComparison.Ordinal) &&
                    answer == savedAs + " The app stopped before installing or updating any of the companion's files: " + GoneReason);
                return ok;
            }

            // N-catalog-retry-recheck-copy-01 (hostfu-1209). A first Download of Gamma stops at its main file's write, through
            // the real Execute with a fault, and the pane's own ReportUnfinished says it: the full answer (its result dialog)
            // and the status line. Then the user downloads again, and the asset the catalog serves verifies but is not a
            // companion definition, so the retry stops at validation, before any plan reads the library. R1: both earlier
            // texts say that a new download checks the library only after its files download and pass validation, in words
            // chosen here. R2: the retry stopped before planning, seen by the plan canary (CatalogTickInstall.PlanSeamForSelfTest,
            // which is told every PlanInstall, reconciling or read-only): one plan for Gamma around the first attempt's own
            // PlanInstall (the canary's positive control), and at the retry no plan of either mode for Gamma while the status line
            // does not yet hold the validation answer. The window opens at the retry click and closes when a change handler on
            // the status line sees that answer; the canary reads only that flag, on whatever thread the plan runs. A plan after
            // the answer is a rendering or freshness read: printed, not counted (round 3, Codex K's delta review of 86b0aab7).
            // And nothing asked, the stopped install's files as they were, one request.
            private bool InvalidRetry(StringBuilder sb, TargetAssets transport)
            {
                byte[] valid = Definition(GammaName, "first attempt");
                var entry = new CatalogCompanion { Id = Gamma, Name = GammaName, Sha256 = CompanionProvenance.HashBytes(valid) };
                string injected = "injected stop at the main file's write (" + new string('w', 220) + ")";
                int plansFirst = 0, plansRetry = 0;
                var previousPlanSeam = CatalogTickInstall.PlanSeamForSelfTest;
                CatalogTickInstall.PlanSeamForSelfTest = delegate (string planned, bool reconciles) { if (planned == Gamma) plansFirst++; };
                TickInstallPlan plan;
                try { plan = CatalogTickInstall.PlanInstall(entry, null, library, bundled, true); }
                finally { CatalogTickInstall.PlanSeamForSelfTest = previousPlanSeam; }
                TickInstallOutcome stopped = CatalogTickInstall.Execute(plan, new Dictionary<string, byte[]> { { "", valid } },
                    CatalogConsent.To(plan), library, bundled, new CatalogSeams
                    {
                        Fault = delegate (string step) { if (step == "write:" + Gamma) throw new IOException(injected); },
                    });
                var informed = new List<string>();
                var previousInform = CompanionsPaneControl.InformSeam;
                CompanionsPaneControl.InformSeam = delegate (string title, string text) { informed.Add(title + ": " + text); };
                string firstStatus;
                try
                {
                    typeof(CompanionsPaneControl).GetMethod("ReportUnfinished", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(pane, new object[] { stopped, GammaName, false });
                    firstStatus = status.Text;
                }
                finally { CompanionsPaneControl.InformSeam = previousInform; }
                const string recheck = ". Download again to retry: the app checks the companion library again after the files download and pass validation.";
                string head = "Couldn't finish downloading " + GammaName + ": ";
                string full = informed.Count == 1 ? informed[0] : informed.Count + " result dialog(s)";
                bool worded = !stopped.Complete && stopped.Error == injected &&
                    full == "Download companion: " + head + injected + recheck && firstStatus == head + PaneText.Short(injected) + recheck;
                bool ok = Check(sb, "hostfu-1209 retry: R1 a Download stopped at its write says, in its full answer and on the status line, that a new download checks the companion library again only after its files download and pass validation (" +
                    full + " | " + firstStatus + ")", worded);

                string record = InLibrary(Gamma, CatalogTickInstall.RecordFileName);
                string recordBefore = File.Exists(record) ? CompanionProvenance.HashFile(record) : "absent";
                int asked = 0;
                var previousAsk = CompanionsPaneControl.AskSeam;
                CompanionsPaneControl.AskSeam = delegate (string title, string question) { asked++; return true; };
                string answered = GammaName + " failed validation: ";
                var retryPlans = new List<string>();
                bool answerShown = false;
                EventHandler onStatus = delegate
                {
                    if (status.Text.StartsWith(answered, StringComparison.Ordinal)) lock (retryPlans) answerShown = true;
                };
                var statusText = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock));
                CatalogTickInstall.PlanSeamForSelfTest = delegate (string planned, bool reconciles)
                {
                    if (planned != Gamma) return;
                    lock (retryPlans)
                    {
                        if (!answerShown) plansRetry++;
                        retryPlans.Add((reconciles ? "reconciling" : "read-only") + (answerShown ? " after" : " before") + " the validation answer");
                    }
                };
                statusText.AddValueChanged(status, onStatus);
                bool pressed, settled;
                try
                {
                    pressed = Press(ActionButton(Card(available, GammaName), "Download"));
                    settled = pressed && Settled();
                }
                finally
                {
                    statusText.RemoveValueChanged(status, onStatus);
                    CompanionsPaneControl.AskSeam = previousAsk;
                    CatalogTickInstall.PlanSeamForSelfTest = previousPlanSeam;
                }
                string retried = status.Text;
                bool beforePlanning = settled && retried.StartsWith(answered, StringComparison.Ordinal) && asked == 0 &&
                    recordBefore != "absent" && CompanionProvenance.HashFile(record) == recordBefore && !File.Exists(Main(Gamma)) &&
                    transport.RequestsFor(AssetUrl(Gamma)) == 1 && CatalogTickInstall.HasPending(Gamma, library) && plansFirst == 1 &&
                    answerShown && plansRetry == 0;
                return ok & Check(sb, "hostfu-1209 retry: R2 the Download retried with an asset that is not a companion definition stops at validation and makes no plan: nothing asked or written (" +
                    retried + "; asked " + asked + "; record " + (recordBefore == "absent" ? "absent" : "kept " + (CompanionProvenance.HashFile(record) == recordBefore)) +
                    "; " + transport.RequestsFor(AssetUrl(Gamma)) + " request(s); plans " + plansFirst + " at the first attempt, " + plansRetry +
                    " before the validation answer at the retry (answer seen " + answerShown + "); retry plans: " +
                    (retryPlans.Count == 0 ? "none" : string.Join(", ", retryPlans)) + ")", beforePlanning);
            }
        }

        // The assets the pane downloads, counted per URL; one URL may be held until Resume, after Requested is set.
        private sealed class TargetAssets : HttpMessageHandler
        {
            private readonly Dictionary<string, byte[]> byUrl;
            private readonly string pausedUrl;
            private readonly Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.Ordinal);
            internal readonly TaskCompletionSource<bool> Requested = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            internal readonly TaskCompletionSource<bool> Resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal TargetAssets(Dictionary<string, byte[]> byUrl, string pausedUrl) { this.byUrl = byUrl; this.pausedUrl = pausedUrl; }

            internal int RequestsFor(string url)
            {
                lock (counts) { int n; return counts.TryGetValue(url, out n) ? n : 0; }
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                string url = request.RequestUri.AbsoluteUri;
                byte[] bytes;
                if (!byUrl.TryGetValue(url, out bytes)) throw new InvalidOperationException("Unexpected fixture asset " + url);
                lock (counts) { int n; counts.TryGetValue(url, out n); counts[url] = n + 1; }
                if (string.Equals(url, pausedUrl, StringComparison.Ordinal))
                {
                    Requested.TrySetResult(true);
                    await Resume.Task.ConfigureAwait(false);
                }
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes), RequestMessage = request };
            }
        }
    }
}
