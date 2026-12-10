using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace DesktopAICompanion
{
    internal static partial class WpfOptionsSelfTest
    {
        /// <summary>
        /// The Companions pane's catalog uninstall under the proven-files rule (N-shipped-shimeji-tick-01, design 4.1 items
        /// 1 and 10, amendments A5 and A6; marathon-1201 tick lane, round two): the pane's own UninstallPet and
        /// RemoveUnfinished on a private scratch library this self-test creates under TEMP and removes again
        /// (AppPaths.LibraryOverrideForSelfTest), never the data root's, so the legs run and grade the same whether or not
        /// DESKTOP_AI_COMPANION_DATA_ROOT is set (F-A56: CI does not set it, and the legs used to refuse), with
        /// CompanionsPaneControl.AskSeam answering the question and InformSeam receiving the result dialog's text.
        /// </summary>
        private static bool CatalogUninstallLegs(StringBuilder sb)
        {
            bool ok = true;
            string temp = Path.GetTempPath(), dataRoot = AppPaths.DataRoot;
            // Preflight, before anything is allocated (Codex B's review of 365a3407): TEMP, where the scratch is made, and the
            // data root must be apart, neither inside the other. WITNESS: a TEMP inside the data root is refused.
            bool apart = FoldersApart(temp, dataRoot);
            ok &= Check(sb, "catalog uninstall (pane): TEMP and the data root are apart before any scratch is made (" + temp +
                "; WITNESS a TEMP inside the data root is refused)", apart && !FoldersApart(Path.Combine(dataRoot, "temp"), dataRoot));
            if (!apart) return ok;
            // A neighbour whose mark cannot be written is still removed (Codex B's review of 23af55f9): the probe's mark throws.
            string probePath = null, probeRemoval;
            bool probeThrew = false;
            try
            {
                BesideNeighbour(delegate (string path) { probePath = path; },
                    delegate (string marker) { throw new IOException("injected: the neighbour's mark could not be written"); },
                    delegate { }, out probeRemoval);
            }
            catch (IOException) { probeThrew = true; }
            ok &= Check(sb, "catalog uninstall (pane): a neighbour whose mark cannot be written is still removed (" + (probePath ?? "none") + ")",
                probeThrew && probePath != null && !Directory.Exists(probePath));
            // A scratch directory beside the legs' own, made first: it must survive them, and is removed after them.
            string neighbourPath = null, neighbourRemoval;
            bool neighbourKept = BesideNeighbour(delegate (string path) { neighbourPath = path; },
                delegate (string marker) { File.WriteAllText(marker, "kept"); },
                delegate
            {
                // The legs' own scratch root: an exclusive allocation, a new directory under a name no one else holds. One
                // scope from here covers the library override and the root's removal, which is of that root only.
                string ownedRoot = Directory.CreateTempSubdirectory("dp-wpf-catalog-library-").FullName;
                try
                {
                    string library = Path.Combine(ownedRoot, "companions");
                    AppPaths.LibraryOverrideForSelfTest = library;
                    // The root that is removed is what is graded: apart from the data root, with the library its direct child,
                    // and the library the one the app now uses.
                    bool isolated = FoldersApart(ownedRoot, dataRoot) && !FoldersApart(library, ownedRoot) &&
                        string.Equals(Path.GetDirectoryName(Path.GetFullPath(library)), Path.GetFullPath(ownedRoot).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(AppPaths.LibraryPetsDirectory, library, StringComparison.Ordinal);
                    ok &= Check(sb, "catalog uninstall (pane): the legs run on a private scratch library, not under the data root (" + library + ")", isolated);
                    if (isolated) ok &= CatalogUninstallLegsIn(sb, library);
                }
                finally
                {
                    AppPaths.LibraryOverrideForSelfTest = null;
                    try { Directory.Delete(ownedRoot, true); } catch (Exception) { }
                    ok &= Check(sb, "catalog uninstall (pane): the legs' own scratch root was removed (" + ownedRoot + ")", !Directory.Exists(ownedRoot));
                }
            }, out neighbourRemoval);
            ok &= Check(sb, "catalog uninstall (pane): a scratch directory beside the legs' own survives them (" + neighbourPath + ")", neighbourKept);
            ok &= Check(sb, "catalog uninstall (pane): the neighbouring scratch directory is removed after them (" + (neighbourRemoval ?? "removed") + ")",
                neighbourRemoval == null);
            return ok;
        }

        /// <summary>A neighbouring scratch directory: allocated exclusively and reported to <paramref name="allocated"/>,
        /// then marked INSIDE the scope that removes it, so a mark that cannot be written still removes it (Codex B's review
        /// of 23af55f9); <paramref name="beside"/> runs while it exists. Returns whether the mark was still there after;
        /// <paramref name="removal"/> is why removing it failed (it threw, or the folder remains), null when it went.</summary>
        private static bool BesideNeighbour(Action<string> allocated, Action<string> mark, Action beside, out string removal)
        {
            string path = Directory.CreateTempSubdirectory("dp-wpf-catalog-neighbour-").FullName;
            allocated(path);
            string marker = Path.Combine(path, "neighbour.txt");
            bool kept = false;
            removal = null;
            try
            {
                mark(marker);
                beside();
                kept = File.Exists(marker);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(path)) Directory.Delete(path, true);
                    if (Directory.Exists(path)) removal = "still there";
                }
                catch (Exception ex) { removal = ex.GetType().Name + ": " + ex.Message; }
            }
            return kept;
        }

        /// <summary>F-D11. A reader permits the survey and refuses the delete-capable open. After release, the pane's
        /// next uninstall takes the companion off screen while its main file is still present and held exclusively.</summary>
        private static bool HeldMainUninstall(StringBuilder sb, string library, byte[] bytes, Func<string, string> install,
            List<string> informed, Func<string, string> uninstall)
        {
            bool ok = true;
            var oldAsk = Wpf.CompanionsPaneControl.AskSeam;
            var oldRemove = Wpf.CompanionsPaneControl.RemoveFromScreenSeam;
            try
            {
                foreach (bool withNote in new[] { true, false })
                {
                    string id = withNote ? "dp-wpf-cat-partial" : "dp-wpf-cat-partial-empty";
                    string shape = withNote ? "with a personal file" : "without a personal file";
                    string dir = Path.Combine(library, id), main = Path.Combine(dir, "animations.xml"), note = Path.Combine(dir, "my-notes.txt");
                    string installed = install(id);
                    if (installed != null || !File.Exists(main))
                    {
                        ok &= Check(sb, "catalog uninstall (pane): D11 fixture installed " + id + " (" + (installed ?? "main missing") + ")", false);
                        continue;
                    }
                    byte[] noteBytes = Encoding.UTF8.GetBytes("mine");
                    if (withNote) File.WriteAllBytes(note, noteBytes);
                    int questions = 0, shareError = 0;
                    var calls = new List<string>();
                    Wpf.CompanionsPaneControl.AskSeam = delegate { questions++; return true; };
                    Wpf.CompanionsPaneControl.RemoveFromScreenSeam = delegate (string removed)
                    {
                        string path = Path.Combine(library, removed, "animations.xml");
                        calls.Add(removed + (File.Exists(path) ? ":present" : ":gone"));
                        // Grant every share: ERROR_SHARING_VIOLATION (32) must come from the app's exclusive handle.
                        try { using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { } }
                        catch (IOException ex) { shareError = ex.HResult & 0xffff; }
                    };
                    informed.Clear();
                    bool sameMain;
                    string heldError;
                    using (new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        heldError = uninstall(id);
                        sameMain = File.Exists(main) && CompanionProvenance.HashFile(main) == CompanionProvenance.HashBytes(bytes);
                    }
                    string said = informed.Count == 1 ? informed[0] : "";
                    CatalogInstallRecord pending = CatalogTickInstall.ReadRecord(id, library).Record;
                    bool inUse = said.StartsWith("Couldn't finish uninstalling “Partial”", StringComparison.Ordinal) &&
                        said.Contains(id + "\\animations.xml (in use by another program") && said.Contains("Uninstall again to finish.");
                    if (withNote)
                        ok &= Check(sb, "catalog uninstall (pane): R3 an uninstall that stops part way shows every file it left, the sidecar included (" +
                            (heldError ?? said.Split('\n')[0]) + ")", heldError == null && inUse && said.Contains(id + "\\my-notes.txt (not written by the app)"));
                    ok &= Check(sb, "catalog uninstall (pane): D11 held main " + shape + " stays on screen and on disk with its pending uninstall (" +
                        questions + " asked; screen " + string.Join(", ", calls) + "; " + (heldError ?? said.Split('\n')[0]) + ")",
                        heldError == null && questions == 1 && calls.Count == 0 && sameMain && inUse && pending?.Pending?.Operation == "uninstall" &&
                        CatalogTickInstall.ProvenSha(pending, id + "/animations.xml") == CompanionProvenance.HashBytes(bytes));

                    calls.Clear();
                    shareError = 0;
                    questions = 0;
                    string retryError = uninstall(id);
                    bool correctEnd;
                    if (withNote)
                    {
                        CatalogRecordRead after = CatalogTickInstall.ReadRecord(id, library);
                        correctEnd = File.Exists(note) && CompanionProvenance.HashFile(note) == CompanionProvenance.HashBytes(noteBytes) &&
                            after.Status == CatalogRecordStatus.Valid && !after.Conflict && after.Record.Installed == null &&
                            after.Record.Pending == null && after.Record.Written.Count == 0 && after.Record.Released.Contains(id);
                    }
                    else correctEnd = !Directory.Exists(dir);
                    ok &= Check(sb, "catalog uninstall (pane): D11 retry " + shape + " retires the companion once under the verified handle and finishes (" +
                        questions + " asked; screen " + string.Join(", ", calls) + "; competing read error " + shareError + "; files correct " + correctEnd +
                        (retryError == null ? "" : "; " + retryError) + ")",
                        retryError == null && questions == 1 && calls.Count == 1 && calls[0] == id + ":present" && shareError == 32 && !File.Exists(main) && correctEnd);
                }
            }
            finally
            {
                Wpf.CompanionsPaneControl.AskSeam = oldAsk;
                Wpf.CompanionsPaneControl.RemoveFromScreenSeam = oldRemove;
            }
            return ok;
        }

        private static bool ReadOnlyMainUninstall(StringBuilder sb, Wpf.CompanionsPaneControl pane, string library,
            List<string> created, List<string> informed)
        {
            const string id = "dp-wpf-cat-readonly", display = "D11 read-only companion";
            string dir = Path.Combine(library, id), main = Path.Combine(dir, "animations.xml");
            byte[] bytes = Encoding.UTF8.GetBytes(Properties.Resources.animations.Replace("<petname>eSheep</petname>", "<petname>" + display + "</petname>"));
            string sha = CompanionProvenance.HashBytes(bytes);
            var pet = new CatalogCompanion { Id = id, Name = display, Sha256 = sha };
            TickInstallPlan plan = CatalogTickInstall.PlanInstall(pet, null, library, null, true);
            created.Add(dir);
            var installed = CatalogTickInstall.Execute(plan, new Dictionary<string, byte[]> { { "", bytes } }, CatalogConsent.To(plan), library, null, null);
            if (!installed.Complete || !File.Exists(main))
                return Check(sb, "catalog uninstall (pane): D11 read-only fixture installed its catalog companion", false);

            var type = typeof(Wpf.CompanionsPaneControl);
            type.GetMethod("Reload", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pane, null);
            var grid = (Panel)type.GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pane);
            var status = (TextBlock)type.GetField("_status", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pane);
            Func<bool> press = delegate
            {
                foreach (FrameworkElement card in grid.Children)
                {
                    if (!TextOf(card).Contains(display)) continue;
                    var buttons = new List<Button>();
                    CollectAll(card, buttons);
                    Button button = buttons.Find(b => Equals(b.Content, "Uninstall"));
                    if (button == null || !button.IsEnabled) return false;
                    button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    return true;
                }
                return false;
            };
            var previousAsk = Wpf.CompanionsPaneControl.AskSeam;
            var previousScreen = Wpf.CompanionsPaneControl.RemoveFromScreenSeam;
            var questions = new List<string>();
            var calls = new List<string>();
            var attributes = File.GetAttributes(main);
            try
            {
                Wpf.CompanionsPaneControl.AskSeam = delegate (string title, string question) { questions.Add(question); return true; };
                Wpf.CompanionsPaneControl.RemoveFromScreenSeam = delegate (string removed)
                {
                    calls.Add(removed + (File.Exists(Path.Combine(library, removed, "animations.xml")) ? ":present" : ":absent"));
                };
                File.SetAttributes(main, attributes | FileAttributes.ReadOnly);
                const string reason = "read-only. Clear the read-only attribute and try again";
                bool refused = true;
                string detail = "";
                for (int attempt = 1; attempt <= 2; attempt++)
                {
                    informed.Clear();
                    bool clicked = press();
                    string answer = informed.Count == 1 ? informed[0] : "";
                    CatalogInstallRecord record = CatalogTickInstall.ReadRecord(id, library).Record;
                    refused &= clicked && questions.Count == attempt && questions[attempt - 1].StartsWith("Uninstall “" + display + "”?", StringComparison.Ordinal) &&
                        calls.Count == 0 && File.Exists(main) && (File.GetAttributes(main) & FileAttributes.ReadOnly) != 0 &&
                        CompanionProvenance.HashFile(main) == sha && record?.Pending?.Operation == "uninstall" &&
                        CatalogTickInstall.ProvenSha(record, id + "/animations.xml") == sha &&
                        status.Text == "Couldn't finish uninstalling " + display + ": " + id + "\\animations.xml is " + reason +
                            ". Nothing more was removed; Uninstall again to finish." &&
                        answer.StartsWith("Couldn't finish uninstalling “" + display + "”", StringComparison.Ordinal) &&
                        answer.Contains(id + "\\animations.xml (" + reason + ")") && answer.Contains("Uninstall again to finish.");
                    detail = answer.Split('\n')[0];
                }
                bool ok = Check(sb, "catalog uninstall (pane): D11 read-only main stays on screen and proven through two confirmed uninstalls, each naming the attribute (" +
                    questions.Count + " asked; screen " + string.Join(", ", calls) + "; " + detail + ")", refused);
                if (File.Exists(main)) File.SetAttributes(main, attributes);
                calls.Clear();
                questions.Clear();
                bool retried = press();
                ok &= Check(sb, "catalog uninstall (pane): D11 clearing the read-only attribute retires the companion once and finishes its uninstall (" +
                    questions.Count + " asked; screen " + string.Join(", ", calls) + ")",
                    retried && questions.Count == 1 && questions[0].StartsWith("Uninstall “" + display + "”?", StringComparison.Ordinal) &&
                    calls.Count == 1 && calls[0] == id + ":present" && !Directory.Exists(dir) && status.Text == "Uninstalled " + display + ".");
                return ok;
            }
            finally
            {
                Wpf.CompanionsPaneControl.AskSeam = previousAsk;
                Wpf.CompanionsPaneControl.RemoveFromScreenSeam = previousScreen;
                if (File.Exists(main)) File.SetAttributes(main, attributes);
            }
        }

        /// <summary>Whether two folders are apart: neither is the other or inside it (full paths, case-insensitive).</summary>
        private static bool FoldersApart(string a, string b)
        {
            string fa = Path.GetFullPath(a).TrimEnd('\\') + "\\", fb = Path.GetFullPath(b).TrimEnd('\\') + "\\";
            return !fa.StartsWith(fb, StringComparison.OrdinalIgnoreCase) && !fb.StartsWith(fa, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The legs themselves, on <paramref name="library"/>, which the app's library override names.</summary>
        private static bool CatalogUninstallLegsIn(StringBuilder sb, string library)
        {
            bool ok = true;
            const string recorded = "dp-wpf-cat-recorded", many = "dp-wpf-cat-many", damaged = "dp-wpf-cat-damaged", tomb = "dp-wpf-cat-tomb";
            const string plain = "dp-wpf-cat-plain", setError = "dp-wpf-cat-seterror";
            const string keptOnScreen = "dp-wpf-cat-kept-on-screen", goneFromScreen = "dp-wpf-cat-gone-from-screen", updating = "dp-wpf-cat-updating";
            const string outlived = "dp-wpf-cat-outlived", remade = "dp-wpf-cat-remade", leftovers = "dp-wpf-cat-leftovers";
            const string showReplace = "dp-wpf-cat-show-replace", showNote = "dp-wpf-cat-show-note";
            const string showAside = "dp-wpf-cat-show-aside", showMarker = "dp-wpf-cat-show-marker", showStale = "dp-wpf-cat-show-stale";
            var created = new List<string>();
            var informed = new List<string>();
            Type paneType = typeof(DesktopAICompanion.Wpf.CompanionsPaneControl);
            MethodInfo uninstall = paneType.GetMethod("UninstallPet", BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo removeUnfinished = paneType.GetMethod("RemoveUnfinished", BindingFlags.Instance | BindingFlags.NonPublic);
            byte[] bytes = new UTF8Encoding(false).GetBytes(Properties.Resources.animations);
            byte[] edited = new UTF8Encoding(false).GetBytes(Properties.Resources.animations + "\n<!-- edited -->");
            // Master's uninstall asks through a real message box, which would hang a headless run: the pane is driven only
            // for an id KindOf calls a catalog install, and the leg fails instead of invoking it otherwise.
            Func<string, bool> catalogKind = delegate (string id) { return CatalogTickInstall.KindOf(id, library).Kind != CatalogKind.NotCatalog; };
            Func<string, string> install = delegate (string id)
            {
                var pet = new CatalogCompanion { Id = id, Name = id, Sha256 = CompanionProvenance.HashBytes(bytes) };
                TickInstallPlan plan = CatalogTickInstall.PlanInstall(pet, null, library, null, true);
                TickInstallOutcome done = CatalogTickInstall.Execute(plan, new Dictionary<string, byte[]> { { "", bytes } },
                    CatalogConsent.To(plan), library, null, null);
                created.Add(Path.Combine(library, id));
                return done.Complete ? null : (done.Error ?? done.Refusal ?? "not complete");
            };
            try
            {
                Directory.CreateDirectory(library);
                DesktopAICompanion.Wpf.CompanionsPaneControl.InformSeam = delegate (string title, string text) { informed.Add(text); };
                var pane = new DesktopAICompanion.Wpf.CompanionsPaneControl();
                ok &= Check(sb, "catalog uninstall (pane): UninstallPet and RemoveUnfinished are reachable", uninstall != null && removeUnfinished != null);
                if (uninstall == null || removeUnfinished == null) return ok;

                // Item 1 through the pane: the main file edited while the question is up, a sidecar and a set-aside record.
                string recordedDir = Path.Combine(library, recorded);
                string installedOne = install(recorded);
                File.WriteAllText(Path.Combine(recordedDir, "notes.txt"), "mine");
                File.WriteAllText(Path.Combine(recordedDir, CatalogTickInstall.RecordFileName + ".damaged"), "{ an earlier record");
                // The main file edited before the question (an edit DURING it stops the uninstall under the lease, the
                // engine's leg 1).
                File.WriteAllBytes(Path.Combine(recordedDir, "animations.xml"), edited);
                DesktopAICompanion.Wpf.CompanionsPaneControl.AskSeam = delegate (string title, string question) { return true; };
                informed.Clear();
                if (catalogKind(recorded)) uninstall.Invoke(pane, new object[] { recorded, "WPF pet" });
                string said = informed.Count > 0 ? informed[informed.Count - 1] : "";
                ok &= Check(sb, "catalog uninstall (pane): 1 the pane's uninstall keeps the main file edited during its question, a sidecar and a set-aside record, and says so (" +
                    (installedOne ?? "installed") + "; " + said.Split('\n')[0] + ")",
                    installedOne == null &&
                    CompanionProvenance.HashFile(Path.Combine(recordedDir, "animations.xml")) == CompanionProvenance.HashBytes(edited) &&
                    File.Exists(Path.Combine(recordedDir, "notes.txt")) && File.Exists(Path.Combine(recordedDir, CatalogTickInstall.RecordFileName + ".damaged")) &&
                    said.IndexOf("is still installed", StringComparison.Ordinal) >= 0 &&
                    said.IndexOf(recorded + "\\notes.txt (not written by the app)", StringComparison.Ordinal) >= 0 &&
                    said.IndexOf(recorded + "\\" + CatalogTickInstall.RecordFileName + ".damaged (a record the app set aside)", StringComparison.Ordinal) >= 0);

                // A5: every file is listed (22 here, past bl/c's cap of 20), and the dialog scrolls and copies the whole text.
                string manyDir = Path.Combine(library, many);
                string installedMany = install(many);
                for (int i = 1; i <= 22; i++) File.WriteAllText(Path.Combine(manyDir, "sidecar-" + i.ToString("00") + ".txt"), "mine");
                DesktopAICompanion.Wpf.CompanionsPaneControl.AskSeam = delegate (string title, string question) { return true; };
                informed.Clear();
                if (catalogKind(many)) uninstall.Invoke(pane, new object[] { many, "Many" });
                string listed = informed.Count > 0 ? informed[informed.Count - 1] : "";
                int sidecars = 0;
                for (int i = 1; i <= 22; i++)
                    if (listed.IndexOf(many + "\\sidecar-" + i.ToString("00") + ".txt (not written by the app)", StringComparison.Ordinal) >= 0) sidecars++;
                Window dialog = DesktopAICompanion.Wpf.CompanionsPaneControl.BuildLeftDialog("Uninstall companion", listed);
                List<string> buttons = ButtonsIn(dialog.Content as DependencyObject);
                TextBox box = FirstTextBox(dialog.Content as DependencyObject);
                ok &= Check(sb, "catalog uninstall (pane): A5 the result lists every file left, 22 of 22, in a dialog that scrolls and offers Copy list (" +
                    (installedMany ?? "installed") + "; " + sidecars + " listed; buttons " + string.Join(", ", buttons.ToArray()) + ")",
                    installedMany == null && sidecars == 22 && box != null && box.Text == listed && box.IsReadOnly &&
                    box.VerticalScrollBarVisibility == ScrollBarVisibility.Auto && buttons.Contains("Copy list") && buttons.Contains("OK"));
                dialog.Close();

                ok &= HeldMainUninstall(sb, library, bytes, install, informed, delegate (string id)
                {
                    if (!catalogKind(id)) return "no catalog uninstall";
                    try { uninstall.Invoke(pane, new object[] { id, "Partial" }); return null; }
                    catch (TargetInvocationException ex) { return "threw " + (ex.InnerException ?? ex).GetType().Name; }
                });

                ok &= ReadOnlyMainUninstall(sb, pane, library, created, informed);

                // Round four (Codex B's review of d489e9b7): an answer the status line clips is offered in full; a short one is
                // not.
                MethodInfo reportUnfinished = paneType.GetMethod("ReportUnfinished", BindingFlags.Instance | BindingFlags.NonPublic);
                var status = (TextBlock)paneType.GetField("_status", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pane);
                var clipped = new TickInstallOutcome
                {
                    Refusal = "the unreleased build's record changed while it was being set aside (Changed: catalog.pack.json holds other bytes " +
                        "than the app expected), so the record was not set aside; the copy this set-aside made of it was not confirmed removed: the copy " +
                        "it made is still there as dp-wpf-cat-clip\\catalog.pack.json.damaged " +
                        "(InUse: catalog.pack.json.damaged is in use by another program; try again when it is closed)",
                    SetAsideLeft = "dp-wpf-cat-clip\\catalog.pack.json.damaged",
                };
                string clippedFull = CatalogTickInstall.RefusalText("Clip", clipped);
                informed.Clear();
                reportUnfinished.Invoke(pane, new object[] { clipped, "Clip", false });
                string clipSaid = informed.Count > 0 ? informed[informed.Count - 1] : "";
                string clipStatus = status.Text;
                informed.Clear();
                reportUnfinished.Invoke(pane, new object[] { new TickInstallOutcome { Refusal = "you kept it" }, "Clip", false });
                int shortInformed = informed.Count;
                ok &= Check(sb, "catalog uninstall (pane): R4 a download's answer the status line clips is offered in full (" +
                    clipStatus.Length + " of " + clippedFull.Length + " on the line; " + (clipSaid.Length == 0 ? "not offered" : "offered") + ")",
                    clippedFull.Length > 200 && clipStatus.EndsWith("…", StringComparison.Ordinal) && clipStatus.Length < clippedFull.Length &&
                    clipSaid == clippedFull && shortInformed == 0);

                // Round five (Codex B's review of 087f2d88): a download that set the damaged record aside and was approved, then
                // stopped on an error (the main file held by another program at the replace), says where the record was set
                // aside, through the real ReportUnfinished; an error with no set-aside says nothing of one.
                string setErrorDir = Path.Combine(library, setError);
                string installedSetError = install(setError);
                File.WriteAllText(Path.Combine(setErrorDir, CatalogTickInstall.ConflictFileName), "{ conflict }");
                File.WriteAllBytes(Path.Combine(setErrorDir, "animations.xml"), edited);
                var setErrorPet = new CatalogCompanion { Id = setError, Name = setError, Sha256 = CompanionProvenance.HashBytes(bytes) };
                Func<TickInstallPlan> setErrorReplan = delegate { return CatalogTickInstall.PlanInstall(setErrorPet, null, library, null, true); };
                TickInstallPlan setErrorPlan = setErrorReplan();
                var setErrorAsked = new TickInstallOutcome();
                CatalogConsent setErrorConsent = CatalogTickInstall.Ask(ref setErrorPlan, setErrorReplan, library, "Set aside",
                    delegate (string question) { return true; }, setErrorAsked);
                TickInstallOutcome setErrorRun = null;
                if (setErrorConsent != null)
                    using (new FileStream(Path.Combine(setErrorDir, "animations.xml"), FileMode.Open, FileAccess.Read, FileShare.Read))
                        setErrorRun = CatalogTickInstall.Execute(setErrorPlan, new Dictionary<string, byte[]> { { "", bytes } }, setErrorConsent,
                            library, null, null, setErrorAsked);
                informed.Clear();
                if (setErrorRun != null) reportUnfinished.Invoke(pane, new object[] { setErrorRun, "Set aside", false });
                string setErrorStatus = status.Text;
                string setErrorSaid = informed.Count > 0 ? informed[informed.Count - 1] : "";
                reportUnfinished.Invoke(pane, new object[] { new TickInstallOutcome { Error = "a plain failure" }, "Plain error", false });
                string plainErrorStatus = status.Text;
                ok &= Check(sb, "catalog uninstall (pane): R5 a download stopped by an error after a set-aside says where the record was set aside (" +
                    setErrorStatus + "; " + plainErrorStatus + ")",
                    installedSetError == null && setErrorRun != null && setErrorRun.Refusal == null && setErrorRun.Error != null &&
                    setErrorAsked.SetAsideAs != null && File.Exists(Path.Combine(library, setErrorAsked.SetAsideAs)) &&
                    setErrorStatus.IndexOf("was set aside as " + setErrorAsked.SetAsideAs, StringComparison.Ordinal) >= 0 &&
                    (setErrorSaid.Length == 0 || setErrorSaid.IndexOf("was set aside as " + setErrorAsked.SetAsideAs, StringComparison.Ordinal) >= 0) &&
                    plainErrorStatus.StartsWith("Couldn't finish downloading Plain error", StringComparison.Ordinal));

                // N-audit-1201-F-C43: an uninstall that keeps the main file the user edited keeps the companion, as its question
                // promises, so its companions stay on the screen although its stamp is removed. WITNESS: an unedited one's
                // uninstall takes them off before its file goes.
                string keptDir = Path.Combine(library, keptOnScreen), goneDir = Path.Combine(library, goneFromScreen);
                string installedKept = install(keptOnScreen), installedGone = install(goneFromScreen);
                File.WriteAllBytes(Path.Combine(keptDir, "animations.xml"), edited);
                var offScreen = new List<string>();
                DesktopAICompanion.Wpf.CompanionsPaneControl.RemoveFromScreenSeam = delegate (string id)
                { offScreen.Add(id + (File.Exists(Path.Combine(library, id, "animations.xml")) ? ":present" : ":gone")); };
                DesktopAICompanion.Wpf.CompanionsPaneControl.AskSeam = delegate (string title, string question) { return true; };
                informed.Clear();
                if (catalogKind(keptOnScreen)) uninstall.Invoke(pane, new object[] { keptOnScreen, "Kept" });
                string keptSaid = informed.Count > 0 ? informed[informed.Count - 1] : "";
                if (catalogKind(goneFromScreen)) uninstall.Invoke(pane, new object[] { goneFromScreen, "Gone" });
                DesktopAICompanion.Wpf.CompanionsPaneControl.RemoveFromScreenSeam = null;
                ok &= Check(sb, "catalog uninstall (pane): F-C43 an uninstall that keeps the edited main file leaves its companions on the screen (" +
                    (installedKept ?? "installed") + "; taken off: " + string.Join(", ", offScreen.ToArray()) + ")",
                    installedKept == null && !offScreen.Exists(s => s.StartsWith(keptOnScreen + ":", StringComparison.Ordinal)) &&
                    CompanionProvenance.HashFile(Path.Combine(keptDir, "animations.xml")) == CompanionProvenance.HashBytes(edited) &&
                    !File.Exists(Path.Combine(keptDir, "catalog.sha256")) && keptSaid.IndexOf("is still installed", StringComparison.Ordinal) >= 0);
                ok &= Check(sb, "catalog uninstall (pane): F-C43 WITNESS an uninstall that removes the main file takes its companions off the screen first (" +
                    (installedGone ?? "installed") + "; taken off: " + string.Join(", ", offScreen.ToArray()) + ")",
                    installedGone == null && offScreen.Contains(goneFromScreen + ":present") && !Directory.Exists(goneDir));

                // N-audit-1201-F-C36: the card of an update that did not finish says Update tries it again and offers the
                // uninstall, which asks, never "Remove what it left": a no keeps the installed companion as it was committed.
                string updatingDir = Path.Combine(library, updating);
                string installedUpdating = install(updating);
                string committed = CompanionProvenance.HashFile(Path.Combine(updatingDir, "animations.xml"));
                var updatingPet = new CatalogCompanion { Id = updating, Name = updating, Sha256 = CompanionProvenance.HashBytes(edited) };
                TickInstallPlan updatingPlan = CatalogTickInstall.PlanInstall(updatingPet, null, library, null, true);
                TickInstallOutcome updatingStop = CatalogTickInstall.Execute(updatingPlan, new Dictionary<string, byte[]> { { "", edited } },
                    CatalogConsent.To(updatingPlan), library, null, new CatalogSeams
                    {
                        Fault = delegate (string step) { if (step == "write:" + updating) throw new IOException("injected stop at the main file's write"); },
                    });
                paneType.GetMethod("Reload", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pane, null);
                var updatingGrid = (Panel)paneType.GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pane);
                FrameworkElement updatingCard = null;
                // The unfinished card of the entry, by its id in either wording, so a card that went back to the removal is
                // still found and clicked.
                foreach (UIElement child in updatingGrid.Children)
                    if (TextOf(child).Exists(t => t.IndexOf("update of “" + updating + "”", StringComparison.Ordinal) >= 0))
                        updatingCard = child as FrameworkElement;
                // N-catalog-pending-update-completion-copy-01 (hostfu-1209): the whole sentence, in words chosen here: Update tries
                // again and Uninstall removes the companion, never a promise that Update finishes it.
                bool updatingWorded = updatingCard != null && TextOf(updatingCard).Exists(t =>
                    t == "An update of “" + updating + "” did not finish. Update tries it again; Uninstall removes the companion.");
                List<string> updatingButtons = ButtonsIn(updatingCard);
                Button updatingAction = FirstButton(updatingCard);
                var updatingAsked = new List<string>();
                DesktopAICompanion.Wpf.CompanionsPaneControl.AskSeam = delegate (string title, string question) { updatingAsked.Add(question); return false; };
                if (updatingAction != null)
                    updatingAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                ok &= Check(sb, "catalog uninstall (pane): F-C36 an update that did not finish offers the uninstall, which asks, and a no keeps the companion (" +
                    (installedUpdating ?? "installed") + "; " + (updatingStop.Error ?? "not stopped") + "; buttons " + string.Join(", ", updatingButtons.ToArray()) +
                    "; asked " + updatingAsked.Count + ")",
                    installedUpdating == null && !updatingStop.Complete && updatingCard != null && updatingWorded && updatingButtons.Count == 1 &&
                    updatingButtons[0] == "Uninstall" && updatingAsked.Count == 1 &&
                    updatingAsked[0].IndexOf("Uninstall “" + updating + "”?", StringComparison.Ordinal) == 0 &&
                    CompanionProvenance.HashFile(Path.Combine(updatingDir, "animations.xml")) == committed &&
                    CatalogTickInstall.HasPending(updating, library));

                // N-audit-1201-F-C36, round 2 (Codex C's review of 1654b326): the pane's own card of a first install that did not
                // finish, clicked after another writer changed the entry and before the pane listed it again. (a) The install was
                // finished meanwhile; (b) it was removed and made again, stopped at its commit. Each card removes nothing and
                // says the entry changed since its card was shown; the companion stays.
                Func<string, string, TickInstallOutcome> runTo = delegate (string id, string step)
                {
                    var pet = new CatalogCompanion { Id = id, Name = id, Sha256 = CompanionProvenance.HashBytes(bytes) };
                    TickInstallPlan p = CatalogTickInstall.PlanInstall(pet, null, library, null, true);
                    if (!created.Contains(Path.Combine(library, id))) created.Add(Path.Combine(library, id));
                    return CatalogTickInstall.Execute(p, new Dictionary<string, byte[]> { { "", bytes } }, CatalogConsent.To(p), library, null,
                        step == null ? null : new CatalogSeams { Fault = delegate (string at) { if (at == step) throw new IOException("injected stop at " + step); } });
                };
                MethodInfo reload = paneType.GetMethod("Reload", BindingFlags.Instance | BindingFlags.NonPublic);
                var cardGrid = (Panel)paneType.GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pane);
                Func<string, FrameworkElement> unfinishedCard = delegate (string id)
                {
                    FrameworkElement found = null;
                    foreach (UIElement child in cardGrid.Children)
                        if (child is Border && TextOf(child).Exists(t => t.IndexOf("“" + id + "”", StringComparison.Ordinal) >= 0)) found = child as FrameworkElement;
                    return found;
                };
                Func<string, string> stale = delegate (string id) { return "Nothing was removed: " + CatalogTickInstall.StaleCardText(id); };
                runTo(outlived, "write:" + outlived);
                reload.Invoke(pane, null);
                FrameworkElement outlivedCard = unfinishedCard(outlived);
                List<string> outlivedButtons = ButtonsIn(outlivedCard);
                TickInstallOutcome outlivedFinish = runTo(outlived, null);
                string outlivedMain = File.Exists(Path.Combine(library, outlived, "animations.xml")) ? CompanionProvenance.HashFile(Path.Combine(library, outlived, "animations.xml")) : "missing";
                Button outlivedAction = FirstButton(outlivedCard);
                if (outlivedAction != null) outlivedAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                string outlivedStatus = status.Text;
                bool outlivedKept = outlivedFinish.Complete && File.Exists(Path.Combine(library, outlived, "animations.xml")) &&
                    CompanionProvenance.HashFile(Path.Combine(library, outlived, "animations.xml")) == outlivedMain &&
                    CatalogTickInstall.KindOf(outlived, library).Kind == CatalogKind.Recorded && !CatalogTickInstall.HasPending(outlived, library);
                runTo(remade, "write:" + remade);
                reload.Invoke(pane, null);
                FrameworkElement remadeCard = unfinishedCard(remade);
                TickInstallOutcome remadeRemoved = CatalogTickInstall.Cancel(remade, CatalogTickInstall.CardToken(remade, library), library, null);
                bool remadeGone = remadeRemoved.Complete && !Directory.Exists(Path.Combine(library, remade));
                runTo(remade, "commit");
                Button remadeAction = FirstButton(remadeCard);
                if (remadeAction != null) remadeAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                string remadeStatus = status.Text;
                bool remadeKept = remadeGone && File.Exists(Path.Combine(library, remade, "animations.xml")) && CatalogTickInstall.HasPending(remade, library);
                ok &= Check(sb, "catalog uninstall (pane): F-C36 a card that outlives what it showed removes nothing and says the entry changed (" +
                    (outlivedCard == null ? "no card" : string.Join(", ", outlivedButtons.ToArray())) + "; " + outlivedStatus + " | " + remadeStatus + ")",
                    outlivedCard != null && outlivedButtons.Count == 1 && outlivedButtons[0] == "Remove what it left" && outlivedKept &&
                    outlivedStatus.IndexOf(stale(outlived), StringComparison.Ordinal) == 0 &&
                    remadeCard != null && remadeKept && remadeStatus.IndexOf(stale(remade), StringComparison.Ordinal) == 0);

                // A first install stopped at commit has a pending record and its written main file, so this is the
                // card that actually offers Cancel. A reader of the intent allows recovery to read it but prevents
                // its removal. Each click uses the card the pane most recently rendered, with its current token.
                const string recovering = "dp-wpf-cat-recovering";
                string recoveryDir = Path.Combine(library, recovering);
                string recoveryRecord = Path.Combine(recoveryDir, CatalogTickInstall.RecordFileName);
                string recoveryMain = Path.Combine(recoveryDir, "animations.xml");
                string recoveryIntent = Path.Combine(recoveryDir, CatalogTickInstall.IntentFileName);
                string recoveryBackup = "." + CatalogTickInstall.RecordFileName + "." + Guid.NewGuid().ToString("N") + ".replaced";
                string backupPath = Path.Combine(recoveryDir, recoveryBackup);
                string stopText = "Nothing more was removed: the record's replace intent could not be removed: InUse: " +
                    "catalog.install.json.replacing is in use by another program; try again when it is closed.";
                string completedText = "Removed what the unfinished download of “" + recovering + "” left.";
                string resultHeading = "\n\nRemoval result after recovery\n";
                string backupAction = "Recovery removed " + recovering + "\\" + recoveryBackup + ".";
                string intentAction = "Recovery removed " + recovering + "\\catalog.install.json.replacing.";
                bool stoppedAfterBackup = false, stoppedWithIntentOnly = false, finished = false, fullDialog = false;
                Func<string, bool> clickCancelCard = delegate (string id)
                {
                    informed.Clear();
                    status.Text = "";
                    Button button = FirstButton(unfinishedCard(id));
                    if (button == null || !Equals(button.Content, "Remove what it left")) return false;
                    button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    return true;
                };
                runTo(recovering, "write:" + recovering);
                byte[] prior = File.Exists(recoveryRecord) ? File.ReadAllBytes(recoveryRecord) : null;
                TickInstallOutcome recoveryPending = runTo(recovering, "commit");
                if (prior != null && !recoveryPending.Complete && File.Exists(recoveryMain) && File.Exists(recoveryRecord))
                {
                    string recordSha = CompanionProvenance.HashFile(recoveryRecord);
                    File.WriteAllBytes(backupPath, prior);
                    byte[] intentBytes = CatalogTickInstall.IntentBytes(new CatalogReplaceIntent
                    {
                        Backup = recoveryBackup, NewSha = recordSha,
                        Expected = new CatalogFileObservation { State = CatalogFileState.Hashed, Hash = CompanionProvenance.HashBytes(prior) },
                    });
                    File.WriteAllBytes(recoveryIntent, intentBytes);
                    reload.Invoke(pane, null);
                    using (new FileStream(recoveryIntent, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        stoppedAfterBackup = clickCancelCard(recovering) && !File.Exists(backupPath) && status.Text == stopText &&
                            informed.Count == 1 && informed[0] == backupAction + resultHeading + stopText;
                        // No further action can complete while the intent remains open. The error alone warrants details.
                        stoppedWithIntentOnly = clickCancelCard(recovering) && status.Text == stopText && informed.Count == 1 && informed[0] == stopText;
                    }
                    bool kept = File.Exists(recoveryMain) && CompanionProvenance.HashFile(recoveryMain) == CompanionProvenance.HashBytes(bytes) &&
                        File.Exists(recoveryRecord) && CompanionProvenance.HashFile(recoveryRecord) == recordSha &&
                        File.Exists(recoveryIntent) && CompanionProvenance.HashFile(recoveryIntent) == CompanionProvenance.HashBytes(intentBytes);
                    stoppedWithIntentOnly &= kept;
                    // F-C35: the canonical record is the intent's new hash and the backup has gone.
                    bool removed = !File.Exists(backupPath) && clickCancelCard(recovering) && !Directory.Exists(recoveryDir);
                    finished = removed && status.Text == completedText;
                    fullDialog = removed && informed.Count == 1 && informed[0] == intentAction + resultHeading + completedText;
                }
                ok &= Check(sb, "catalog uninstall (pane): recovery shows the cancel result in the status after settling a replace", finished);
                ok &= Check(sb, "catalog uninstall (pane): recovery shows the completed actions and the cancel result in the dialog", fullDialog);
                ok &= Check(sb, "catalog uninstall (pane): a stopped cancel with no files listed shows the file error in the status and dialog",
                    stoppedAfterBackup && stoppedWithIntentOnly);

                const string lockedCancel = "dp-wpf-cat-stop-list";
                string lockedDir = Path.Combine(library, lockedCancel);
                string lockedMain = Path.Combine(lockedDir, "animations.xml");
                string note = Path.Combine(lockedDir, "my-notes.txt");
                TickInstallOutcome interrupted = runTo(lockedCancel, "commit");
                bool listedStop = false, longStopShown = false;
                if (!interrupted.Complete && File.Exists(lockedMain))
                {
                    // Fail the pending cancel's record write before it creates its temporary. The private entry has no
                    // other files to list yet, so this click isolates the length of the status from the list in the dialog.
                    const string reason = "The storage provider could not create the temporary catalog record because its " +
                        "synchronization service paused the write while it was checking the destination. Keep the companion " +
                        "library open and retry the cancellation after the provider has finished checking the destination";
                    string expectedStatus = "Nothing more was removed: " + reason + ".";
                    reload.Invoke(pane, null);
                    var previousTempPath = CatalogFiles.TempPathSeam;
                    bool injected = false;
                    try
                    {
                        CatalogFiles.TempPathSeam = (folder, name) =>
                        {
                            if (string.Equals(Path.GetFileName(folder), lockedCancel, StringComparison.OrdinalIgnoreCase) &&
                                name.StartsWith("." + CatalogTickInstall.RecordFileName + ".", StringComparison.Ordinal))
                            {
                                injected = true;
                                throw new IOException(reason);
                            }
                            return previousTempPath == null ? Path.Combine(folder, name) : previousTempPath(folder, name);
                        };
                        longStopShown = clickCancelCard(lockedCancel) && injected && expectedStatus.Length > 200 && status.Text == expectedStatus;
                    }
                    finally { CatalogFiles.TempPathSeam = previousTempPath; }

                    File.WriteAllText(note, "owner's note");
                    reload.Invoke(pane, null);
                    string heldReason = "in use by another program; try again when it is closed";
                    string shownPath = lockedCancel + "\\animations.xml";
                    string firstError = "Nothing more was removed: " + shownPath + " " + heldReason + ".";
                    using (new FileStream(lockedMain, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        listedStop = clickCancelCard(lockedCancel) && status.Text == firstError && informed.Count == 1 &&
                            informed[0].StartsWith(firstError + "\n\nLeft in your companion library for you to remove:\n", StringComparison.Ordinal) &&
                            informed[0].Contains("- " + shownPath + " (" + heldReason + ")\n") &&
                            informed[0].Contains("- " + lockedCancel + "\\my-notes.txt (not written by the app)\n");
                    }
                    listedStop &= File.Exists(lockedMain) && CompanionProvenance.HashFile(lockedMain) == CompanionProvenance.HashBytes(bytes) &&
                        File.Exists(note) && File.ReadAllText(note) == "owner's note";
                }
                ok &= Check(sb, "catalog uninstall (pane): a stopped cancel keeps the retained-file list in the dialog and the error in status", listedStop);
                ok &= Check(sb, "catalog uninstall (pane): a stopped cancel shows its complete error line past 200 characters", longStopShown);

                // N-audit-1201-F-C45, round 2: a folder holding nothing but a stopped record write's temporary files, with no
                // record, has a card that says what it is and offers their removal, which takes them and the folder.
                string leftoversDir = Path.Combine(library, leftovers);
                Directory.CreateDirectory(leftoversDir);
                created.Add(leftoversDir);
                File.WriteAllText(Path.Combine(leftoversDir, "." + CatalogTickInstall.RecordFileName + "." + Guid.NewGuid().ToString("N") + ".tmp"), "{ a first record write stopped");
                reload.Invoke(pane, null);
                FrameworkElement leftoversCard = unfinishedCard(leftovers);
                List<string> leftoversButtons = ButtonsIn(leftoversCard);
                bool leftoversWorded = leftoversCard != null && TextOf(leftoversCard).Exists(t =>
                    t.IndexOf("A write of the app's record for “" + leftovers + "” stopped and left temporary files", StringComparison.Ordinal) == 0);
                Button leftoversAction = FirstButton(leftoversCard);
                if (leftoversAction != null) leftoversAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                ok &= Check(sb, "catalog uninstall (pane): F-C45 a folder of nothing but a stopped record write's temporary files has a card that removes them (" +
                    (leftoversCard == null ? "no card" : string.Join(", ", leftoversButtons.ToArray())) + "; " + status.Text + ")",
                    leftoversWorded && leftoversButtons.Count == 1 && leftoversButtons[0] == "Remove them" && !Directory.Exists(leftoversDir) &&
                    unfinishedCard(leftovers) == null);

                // N-audit-1201-F-C36, round 3 (Codex C's review of 5bf825a6): a damaged card's Show what stays, clicked for real,
                // lists what stays and changes nothing anywhere in the library: no file, hash, record or companion on the screen.
                // (a) A first install crashed right after the record replace that recorded its helper: the helper is written and
                // proven, the replace's intent and backup are still there, and the main file was never written, so the card is
                // Damaged. (b) A folder with a record write's temporary file and a note has a Damaged card; the note is then moved
                // out of the library, so the folder holds only the temporary, and the card shown first is clicked. Round 5 (Codex
                // D's review of c0e7552f): that card outlived what it showed (the folder is a Leftovers folder now), so its Show
                // what stays labels nothing with it: it says the entry changed, the pane lists the folder again as it is, and the
                // temporary stays.
                Func<string> libraryFiles = delegate
                {
                    var all = new List<string>();
                    foreach (string path in Directory.GetFiles(library, "*", SearchOption.AllDirectories))
                        all.Add(path.Substring(library.Length + 1) + "=" + CompanionProvenance.HashFile(path));
                    all.Sort(StringComparer.OrdinalIgnoreCase);
                    return string.Join("; ", all.ToArray());
                };
                var showScreened = new List<string>();
                DesktopAICompanion.Wpf.CompanionsPaneControl.RemoveFromScreenSeam = delegate (string id) { showScreened.Add(id); };
                Dictionary<string, byte[]> packBytes;
                CatalogCompanion packPet = CatalogTickVariantSelfTest.SyntheticPet(showReplace, out packBytes);
                string packHelper = null;
                TickInstallOutcome packStop = null;
                if (packPet != null)
                {
                    TickInstallPlan packPlan = CatalogTickInstall.PlanInstall(packPet, packPet.Tick, library, null, true);
                    created.Add(Path.Combine(library, showReplace));
                    foreach (TickWrite w in packPlan.Writes)
                        if (!string.Equals(w.Id, showReplace, StringComparison.OrdinalIgnoreCase)) { packHelper = w.Id; created.Add(Path.Combine(library, w.Id)); }
                    packStop = CatalogTickInstall.Execute(packPlan, packBytes, CatalogConsent.To(packPlan), library, null, new CatalogSeams
                    {
                        Fault = delegate (string step) { if (step == "replace:after:" + CatalogTickInstall.RecordFileName) throw new IOException("injected crash after the record's replace"); },
                    });
                }
                string replaceDir = Path.Combine(library, showReplace);
                bool replaceLeft = packStop != null && !packStop.Complete && packHelper != null && File.Exists(Path.Combine(library, packHelper, "animations.xml")) &&
                    !File.Exists(Path.Combine(replaceDir, "animations.xml")) && File.Exists(Path.Combine(replaceDir, CatalogTickInstall.IntentFileName)) &&
                    Directory.Exists(replaceDir) && Directory.GetFiles(replaceDir, ".*.replaced").Length == 1;
                string replaceBackup = replaceLeft ? Path.GetFileName(Directory.GetFiles(replaceDir, ".*.replaced")[0]) : "no backup";
                reload.Invoke(pane, null);
                FrameworkElement replaceCard = unfinishedCard(showReplace);
                List<string> replaceButtons = ButtonsIn(replaceCard);
                string replaceBefore = libraryFiles();
                informed.Clear();
                Button replaceAction = FirstButton(replaceCard);
                if (replaceAction != null) replaceAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                string replaceShown = informed.Count > 0 ? informed[informed.Count - 1] : "";
                bool replaceSame = libraryFiles() == replaceBefore;
                // Each line in full, reason included (round 4, Codex C's review of da4236e3: the path and a parenthesis passed
                // a proven helper called one the app cannot show it wrote, "because its record is damaged").
                Func<CatalogLeftReason, string, string> because = delegate (CatalogLeftReason reason, string detail)
                { return " (" + CatalogTickInstall.LeftText(reason, detail) + ")"; };
                string replaceKind = CatalogTickInstall.KindOf(showReplace, library).Reason;
                bool replaceListed = packHelper != null &&
                    replaceShown.IndexOf(packHelper + "\\animations.xml" + because(CatalogLeftReason.ProvenInConflict, null), StringComparison.Ordinal) >= 0 &&
                    replaceShown.IndexOf(showReplace + "\\" + CatalogTickInstall.IntentFileName + because(CatalogLeftReason.PartialWrite, null), StringComparison.Ordinal) >= 0 &&
                    replaceShown.IndexOf(showReplace + "\\" + replaceBackup + because(CatalogLeftReason.PartialWrite, null), StringComparison.Ordinal) >= 0 &&
                    replaceShown.IndexOf(showReplace + "\\" + CatalogTickInstall.RecordFileName + because(CatalogLeftReason.RecordInConflict, replaceKind), StringComparison.Ordinal) >= 0 &&
                    replaceShown.IndexOf("an interrupted replace left it in conflict", StringComparison.Ordinal) >= 0;
                // Changed-file control: the helper holding other bytes is the user's, never the app's.
                string changedShown = "";
                bool changedSame = false;
                string packHelperFile = packHelper == null ? null : Path.Combine(library, packHelper, "animations.xml");
                // Only over a helper that is still there: a button that removed it (a mutant's cancel) must fail this leg,
                // not throw from writing into its gone folder and take every other leg's label with it.
                if (packHelperFile != null && replaceAction != null && File.Exists(packHelperFile))
                {
                    File.WriteAllText(packHelperFile, "<!-- changed by the user -->");
                    string changedBefore = libraryFiles();
                    informed.Clear();
                    replaceAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    changedShown = informed.Count > 0 ? informed[informed.Count - 1] : "";
                    changedSame = libraryFiles() == changedBefore;
                }
                bool changedListed = packHelper != null && changedSame &&
                    changedShown.IndexOf(packHelper + "\\animations.xml" + because(CatalogLeftReason.Changed, null), StringComparison.Ordinal) >= 0 &&
                    changedShown.IndexOf(packHelper + "\\animations.xml" + because(CatalogLeftReason.ProvenInConflict, null), StringComparison.Ordinal) < 0;
                string noteDir = Path.Combine(library, showNote), noteAway = Path.Combine(Path.GetDirectoryName(library), showNote + "-notes.txt");
                string noteTemp = "." + CatalogTickInstall.RecordFileName + "." + Guid.NewGuid().ToString("N") + ".tmp";
                Directory.CreateDirectory(noteDir);
                created.Add(noteDir);
                File.WriteAllText(Path.Combine(noteDir, noteTemp), "{ a first record write stopped");
                File.WriteAllText(Path.Combine(noteDir, "notes.txt"), "mine");
                reload.Invoke(pane, null);
                FrameworkElement noteCard = unfinishedCard(showNote);
                List<string> noteButtons = ButtonsIn(noteCard);
                File.Move(Path.Combine(noteDir, "notes.txt"), noteAway);
                string noteBefore = libraryFiles();
                informed.Clear();
                Button noteAction = FirstButton(noteCard);
                if (noteAction != null) noteAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                string noteShown = informed.Count > 0 ? informed[informed.Count - 1] : "";
                bool noteSame = libraryFiles() == noteBefore;
                ok &= Check(sb, "catalog uninstall (pane): F-C36 Show what stays changes nothing and lists what stays: a proven helper beside an unsettled record replace; a temporary whose note was moved away says its card changed (" +
                    (packPet == null ? "no synthetic pack" : replaceLeft ? "replace left" : "no replace left: " + (packStop == null ? "not run" : packStop.Error ?? "complete")) +
                    "; " + string.Join(", ", replaceButtons.ToArray()) + "; " + (replaceSame ? "unchanged" : "CHANGED") + " | " + string.Join(", ", noteButtons.ToArray()) +
                    "; " + (noteSame ? "unchanged" : "CHANGED") + "; taken off the screen: " + string.Join(", ", showScreened.ToArray()) +
                    "; shown: " + replaceShown.Replace("\n", " ") + " | changed: " + changedShown.Replace("\n", " ") + " | note: " + noteShown.Replace("\n", " ") + ")",
                    replaceLeft && replaceCard != null && replaceButtons.Count == 1 && replaceButtons[0] == "Show what stays" && replaceSame && replaceListed &&
                    changedListed && replaceShown.IndexOf("The app removes none of these files.", StringComparison.Ordinal) == 0 &&
                    CatalogTickInstall.UnfinishedInstalls(library).Exists(u => u.Id == showReplace && u.State == CatalogUnfinishedState.Damaged) &&
                    noteCard != null && noteButtons.Count == 1 && noteButtons[0] == "Show what stays" && noteSame &&
                    noteShown == CatalogTickInstall.ShowStaleText(showNote) && !cardGrid.Children.Contains(noteCard) &&
                    CatalogTickInstall.UnfinishedInstalls(library).Exists(u => u.Id == showNote && u.State == CatalogUnfinishedState.Leftovers) &&
                    File.Exists(Path.Combine(noteDir, noteTemp)) && showScreened.Count == 0);

                // Round 4 (Codex C's review of da4236e3): a genuine SetAside card, a set-aside record copy and a note in a folder
                // with no record and no animations.xml, is clicked through its own button: it shows what stays and changes
                // nothing, as the Damaged cards above do. And a conflict marker spelled in mixed case is the conflict on its
                // card and in its dialog, never an unreleased build's record.
                string asideDir = Path.Combine(library, showAside);
                Directory.CreateDirectory(asideDir);
                created.Add(asideDir);
                File.WriteAllText(Path.Combine(asideDir, CatalogTickInstall.RecordFileName + ".damaged"), "{ a damaged record set aside");
                File.WriteAllText(Path.Combine(asideDir, "notes.txt"), "mine");
                reload.Invoke(pane, null);
                FrameworkElement asideCard = unfinishedCard(showAside);
                List<string> asideButtons = ButtonsIn(asideCard);
                // Round 10 (Codex D's review of d937db83): the copy's name shows a record set aside, never that it was damaged.
                // Round 11 (cat10 R11-3): the whole card, with no operation the app did not see (never "unfinished download").
                bool asideWorded = asideCard != null && string.Join(" | ", TextOf(asideCard).ToArray()) ==
                    "The app's record for “" + showAside + "” was set aside as " + showAside + "\\catalog.install.json.damaged. The app cannot tell which files " +
                    "it wrote for “" + showAside + "”, and removes none of them.";
                string asideBefore = libraryFiles();
                informed.Clear();
                Button asideAction = FirstButton(asideCard);
                if (asideAction != null) asideAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                string asideShown = informed.Count > 0 ? informed[informed.Count - 1] : "";
                bool asideSame = libraryFiles() == asideBefore;
                ok &= Check(sb, "catalog uninstall (pane): F-C36 a set-aside card's Show what stays changes nothing and lists what stays (" +
                    (asideCard == null ? "no card" : string.Join(", ", asideButtons.ToArray())) + "; " + (asideSame ? "unchanged" : "CHANGED") + "; shown: " +
                    asideShown.Replace("\n", " ") + "; taken off the screen: " + string.Join(", ", showScreened.ToArray()) + ")",
                    asideButtons.Count == 1 && asideButtons[0] == "Show what stays" && asideSame &&
                    asideShown.IndexOf("The app removes none of these files.", StringComparison.Ordinal) == 0 &&
                    asideShown.IndexOf(showAside + "\\" + CatalogTickInstall.RecordFileName + ".damaged" + because(CatalogLeftReason.SetAside, null), StringComparison.Ordinal) >= 0 &&
                    asideShown.IndexOf(showAside + "\\notes.txt" + because(CatalogLeftReason.CannotShow, CatalogTickInstall.RecordAbsentDetail), StringComparison.Ordinal) >= 0 &&
                    CatalogTickInstall.UnfinishedInstalls(library).Exists(u => u.Id == showAside && u.State == CatalogUnfinishedState.SetAside) &&
                    showScreened.Count == 0);
                // Round 10 (Codex D's review of d937db83): a record-only archive is not known to be damaged (the writer gives a
                // record that read whole in conflict the same copy name). The card's heading and its list, each read as the
                // words the user sees; two checks, as they are rendered apart (cat9 Q1).
                ok &= Check(sb, "catalog uninstall (pane): F-C36 R10 the card of a record's set-aside copy alone says the record was set aside, never that it was damaged (" +
                    (asideCard == null ? "no card" : string.Join(" | ", TextOf(asideCard).ToArray())) + ")",
                    asideWorded);
                // The check above owns that the button shows what stays; these own the list's words, once it does.
                bool asideListShown = asideShown.StartsWith("The app removes none of these files.", StringComparison.Ordinal);
                ok &= Check(sb, "catalog uninstall (pane): F-C36 R10 Show what stays lists a record's set-aside copy as a record the app set aside, never as damaged (" +
                    asideShown.Replace("\n", " ") + ")",
                    !asideListShown ||
                    (asideShown.IndexOf("- " + showAside + "\\catalog.install.json.damaged (a record the app set aside)\n", StringComparison.Ordinal) > 0 &&
                     asideShown.IndexOf("damaged record", StringComparison.Ordinal) < 0 && asideShown.IndexOf("is damaged", StringComparison.Ordinal) < 0));
                // ...and every other file there as one the app cannot show it wrote because it has no record, never because a
                // record is damaged: the folder holds no record, and the copy's name does not show damage.
                ok &= Check(sb, "catalog uninstall (pane): F-C36 R10 Show what stays of a record's set-aside copy alone says the other files have no record, never a damaged one (" +
                    asideShown.Replace("\n", " ") + ")",
                    !asideListShown ||
                    asideShown.IndexOf("- " + showAside + "\\notes.txt (the app cannot show it wrote it, because the app's record of what it installed is not there)\n", StringComparison.Ordinal) > 0);
                string markerDir = Path.Combine(library, showMarker);
                const string mixedMarker = "Catalog.Install.JSON.Conflict";
                Directory.CreateDirectory(markerDir);
                created.Add(markerDir);
                File.WriteAllText(Path.Combine(markerDir, mixedMarker), "{ an intent another program renamed }");
                reload.Invoke(pane, null);
                FrameworkElement markerCard = unfinishedCard(showMarker);
                bool markerWorded = markerCard != null && TextOf(markerCard).Exists(t =>
                    t == "The app found no catalog record for “" + showMarker + "”. Its folder contains a file named " + mixedMarker + ". The app removes none of its files.");
                string markerBefore = libraryFiles();
                informed.Clear();
                Button markerAction = FirstButton(markerCard);
                if (markerAction != null) markerAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                string markerShown = informed.Count > 0 ? informed[informed.Count - 1] : "";
                bool markerSame = libraryFiles() == markerBefore;
                DesktopAICompanion.Wpf.CompanionsPaneControl.RemoveFromScreenSeam = null;
                ok &= Check(sb, "catalog uninstall (pane): F-C45 a mixed-case marker without a record is named on the card and in Show what stays (" +
                    (markerCard == null ? "no card" : string.Join(" ", TextOf(markerCard).ToArray())) + "; " + (markerSame ? "unchanged" : "CHANGED") + "; shown: " +
                    markerShown.Replace("\n", " ") + "; taken off the screen: " + string.Join(", ", showScreened.ToArray()) + ")",
                    markerWorded && markerSame && markerShown.IndexOf("The app removes none of these files.", StringComparison.Ordinal) == 0 &&
                    markerShown.IndexOf(showMarker + "\\" + mixedMarker + " (a file at the conflict marker's name; the app has no record of who wrote it)", StringComparison.Ordinal) >= 0 &&
                    showScreened.Count == 0);

                File.Delete(Path.Combine(markerDir, mixedMarker));
                Directory.CreateDirectory(Path.Combine(markerDir, mixedMarker));
                reload.Invoke(pane, null);
                FrameworkElement directoryCard = unfinishedCard(showMarker);
                ok &= Check(sb, "catalog uninstall (pane): a directory at the marker name is described without claiming the missing record is damaged",
                    directoryCard != null && TextOf(directoryCard).Contains("The app found no catalog record for “" + showMarker + "” " +
                        "(a folder or other item that is not a plain file occupies the name " + mixedMarker +
                        ", which the app keeps for the conflict marker). The app removes none of its files."));
                Directory.Delete(Path.Combine(markerDir, mixedMarker));
                File.WriteAllText(Path.Combine(markerDir, mixedMarker), "A note.");

                // Supply the same installed file to the catalog diff and render its returned entries offscreen.
                File.WriteAllBytes(Path.Combine(markerDir, "animations.xml"), bytes);
                var markerCatalog = new RemoteCatalog();
                markerCatalog.Pets.Add(new CatalogCompanion { Id = showMarker, Name = showMarker, Sha256 = CompanionProvenance.HashBytes(bytes) });
                MethodInfo diffStale = paneType.GetMethod("DiffStale", BindingFlags.Static | BindingFlags.NonPublic);
                MethodInfo renderUpdates = paneType.GetMethod("RenderUpdates", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo updatesGrid = paneType.GetField("_updatesGrid", BindingFlags.Instance | BindingFlags.NonPublic);
                var updateLines = new List<string>();
                if (diffStale != null && renderUpdates != null && updatesGrid != null)
                {
                    object entries = diffStale.Invoke(null, new object[] { markerCatalog });
                    renderUpdates.Invoke(pane, new[] { entries });
                    updateLines = TextOf(updatesGrid.GetValue(pane) as FrameworkElement);
                }
                ok &= Check(sb, "catalog updates (pane): the rendered update card shows the observed missing-record marker description (" +
                    string.Join(" | ", updateLines.ToArray()) + ")",
                    updateLines.Contains("The app found no record of what the catalog installed for this companion; its folder holds " +
                        "a file at the conflict marker's name (" + mixedMarker + "), so nothing is changed until that file is set aside. Updating asks first."));

                // Round 9 (Codex D's review of c9540453): the rendered SetAside card heads what was archived, in CancelText's
                // words: a conflict marker's copy, alone or beside a record's copy, is "these files were set aside", never a
                // damaged record. And the Damaged card of a plain file at a stand-in name that another program holds open, with
                // no record of its own, says the read failure the app observed, never that a record is damaged. Each card is
                // read as the pane renders it, offscreen; nothing is clicked.
                const string r9Marker = "dp-wpf-cat-r9-marker", r9Mixed = "dp-wpf-cat-r9-mixed", r9Held = "dp-wpf-cat-r9-held";
                string r9MarkerDir = Path.Combine(library, r9Marker), r9MixedDir = Path.Combine(library, r9Mixed), r9HeldDir = Path.Combine(library, r9Held);
                Directory.CreateDirectory(r9MarkerDir);
                created.Add(r9MarkerDir);
                Directory.CreateDirectory(r9MixedDir);
                created.Add(r9MixedDir);
                File.WriteAllText(Path.Combine(r9MarkerDir, CatalogTickInstall.ConflictFileName + ".damaged"), "{ an archived conflict marker }");
                File.WriteAllText(Path.Combine(r9MixedDir, CatalogTickInstall.RecordFileName + ".damaged"), "{ a damaged record set aside");
                File.WriteAllText(Path.Combine(r9MixedDir, CatalogTickInstall.ConflictFileName + ".damaged"), "{ an archived conflict marker }");
                reload.Invoke(pane, null);
                FrameworkElement r9MarkerCard = unfinishedCard(r9Marker), r9MixedCard = unfinishedCard(r9Mixed);
                string r9MarkerText = r9MarkerCard == null ? "no card" : string.Join(" ", TextOf(r9MarkerCard).ToArray());
                string r9MixedText = r9MixedCard == null ? "no card" : string.Join(" ", TextOf(r9MixedCard).ToArray());
                string r9MarkerCopy = r9Marker + "\\" + CatalogTickInstall.ConflictFileName + ".damaged";
                string r9MixedRecord = r9Mixed + "\\" + CatalogTickInstall.RecordFileName + ".damaged";
                string r9MixedCopy = r9Mixed + "\\" + CatalogTickInstall.ConflictFileName + ".damaged";
                // Round 11 (cat10 R11-3): the companion named, with no operation the app did not see.
                string r9After = ". The app cannot tell which files it wrote for “";
                ok &= Check(sb, "catalog uninstall (pane): F-C36 R9 a set-aside card heads what was archived: a conflict marker's copy, alone or beside a record's, is never a damaged record set aside (" +
                    r9MarkerText + " | " + r9MixedText + ")",
                    r9MarkerCard != null && r9MixedCard != null &&
                    TextOf(r9MarkerCard).Exists(t => t == "These files were set aside: " + r9MarkerCopy + r9After + r9Marker + "”, and removes none of them.") &&
                    TextOf(r9MixedCard).Exists(t => t.StartsWith("These files were set aside: ", StringComparison.Ordinal) &&
                        t.IndexOf(r9MixedRecord, StringComparison.Ordinal) > 0 && t.IndexOf(r9MixedCopy, StringComparison.Ordinal) > 0 &&
                        t.EndsWith(r9After + r9Mixed + "”, and removes none of them.", StringComparison.Ordinal)) &&
                    r9MarkerText.IndexOf("damaged record", StringComparison.Ordinal) < 0 && r9MixedText.IndexOf("damaged record", StringComparison.Ordinal) < 0 &&
                    CatalogTickInstall.UnfinishedInstalls(library).Exists(u => u.Id == r9Marker && u.State == CatalogUnfinishedState.SetAside) &&
                    CatalogTickInstall.UnfinishedInstalls(library).Exists(u => u.Id == r9Mixed && u.State == CatalogUnfinishedState.SetAside));
                // Round 11 (cat10 R11-3): an update archives a completed install's record by the same name a stopped download's
                // gets. Installed here and archived so, its main file gone, the folder's card is the same whole card as the
                // one above, and Cancel's whole answer for the folder removes nothing and names the companion and the copy.
                const string r11Done = "dp-wpf-cat-r11-done";
                string r11DoneDir = Path.Combine(library, r11Done);
                string r11DoneInstalled = install(r11Done);
                File.Move(Path.Combine(r11DoneDir, CatalogTickInstall.RecordFileName), Path.Combine(r11DoneDir, CatalogTickInstall.RecordFileName + ".damaged"));
                File.Delete(Path.Combine(r11DoneDir, "animations.xml"));
                reload.Invoke(pane, null);
                FrameworkElement r11DoneCard = unfinishedCard(r11Done);
                string r11DoneText = r11DoneCard == null ? "no card" : string.Join(" | ", TextOf(r11DoneCard).ToArray());
                string r11DoneCancel = CatalogTickInstall.CancelText(r11Done,
                    CatalogTickInstall.Cancel(r11Done, CatalogTickInstall.CardToken(r11Done, library), library, null), library);
                ok &= Check(sb, "catalog uninstall (pane): R11 the card and the cancel of a completed install's record set aside alone tell no download the app did not see (" +
                    (r11DoneInstalled ?? "installed") + "; " + r11DoneText + " | cancel: " + r11DoneCancel.Replace("\n", " ") + ")",
                    r11DoneInstalled == null &&
                    r11DoneText == "The app's record for “" + r11Done + "” was set aside as " + r11Done + "\\catalog.install.json.damaged. The app cannot tell which " +
                        "files it wrote for “" + r11Done + "”, and removes none of them." &&
                    r11DoneCancel == "Nothing was removed. The app's record for “" + r11Done + "” was set aside as " + r11Done + "\\catalog.install.json.damaged, so " +
                        "the app cannot tell which files it wrote for it.\n\nEverything stays where it is:\n- " + r11Done + "\\catalog.install.json.damaged (a record " +
                        "the app set aside)\n- " + r11Done + "\\catalog.sha256 (the app cannot show it wrote it, because the app's record of what it " +
                        "installed is not there)\nOther folders the app may have written for it cannot be identified without that record." &&
                    File.Exists(Path.Combine(r11DoneDir, CatalogTickInstall.RecordFileName + ".damaged")) &&
                    File.Exists(Path.Combine(r11DoneDir, "catalog.sha256")));
                Directory.CreateDirectory(r9HeldDir);
                created.Add(r9HeldDir);
                var r9HeldWrong = new List<string>();
                foreach (string name in new[] { CatalogTickInstall.UnreleasedRecordFileName, CatalogTickInstall.ConflictFileName })
                {
                    foreach (string earlier in Directory.GetFiles(r9HeldDir)) File.Delete(earlier);
                    string heldPath = Path.Combine(r9HeldDir, name);
                    File.WriteAllText(heldPath, "{ held open by another program }");
                    FrameworkElement heldCard;
                    using (new FileStream(heldPath, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        reload.Invoke(pane, null);
                        heldCard = unfinishedCard(r9Held);
                    }
                    string heldText = heldCard == null ? "no card" : string.Join(" ", TextOf(heldCard).ToArray());
                    string expected = "The app cannot tell what it installed for “" + r9Held + "” (the app could not read the file at the name " + name + ": " +
                        CatalogFiles.InUseReason + "). The app removes none of its files.";
                    if (heldCard == null || !TextOf(heldCard).Exists(t => t == expected) || heldText.IndexOf("damaged", StringComparison.Ordinal) >= 0)
                        r9HeldWrong.Add(name + ": " + heldText);
                }
                ok &= Check(sb, "catalog uninstall (pane): F-C45 R9 the card of a plain file at a stand-in name that cannot be read says that read failure, never that a record is damaged (" +
                    (r9HeldWrong.Count == 0 ? "both names" : string.Join(" | ", r9HeldWrong.ToArray())) + ")", r9HeldWrong.Count == 0);
                reload.Invoke(pane, null);

                // Round 5 (Codex D's review of c0e7552f): the Damaged card of a record in conflict (its main file gone), clicked
                // after the conflict cleared. Its Show what stays labels nothing with what the card said (the record damaged,
                // its files kept while it is in conflict): it says the entry changed since the card was shown, and the pane
                // lists it again. Nothing changes on disk, and nothing is taken off the screen.
                string staleDir = Path.Combine(library, showStale);
                string staleInstalled = install(showStale);
                File.WriteAllText(Path.Combine(staleDir, CatalogTickInstall.ConflictFileName), "{ conflict }");
                File.Delete(Path.Combine(staleDir, "animations.xml"));
                reload.Invoke(pane, null);
                FrameworkElement staleCard = unfinishedCard(showStale);
                // Round 11 (cat10 R11-4 e): the card owns its words in the check after this one; here, only that it says the
                // conflict.
                string staleText = staleCard == null ? "no card" : string.Join(" | ", TextOf(staleCard).ToArray());
                bool staleWorded = staleCard != null && staleText.IndexOf("“" + showStale + "”", StringComparison.Ordinal) >= 0 &&
                    staleText.IndexOf("an interrupted replace left it in conflict", StringComparison.Ordinal) >= 0;
                ok &= Check(sb, "catalog uninstall (pane): R11 the card of a record that reads whole in conflict, its main file gone, says it reads whole, never that it is damaged (" +
                    staleText + ")",
                    !staleWorded ||
                    staleText == "The record of what the app installed for “" + showStale + "” reads whole, but an interrupted replace left it in conflict. The " +
                        "record still shows which files the app wrote, and the app removes none of them while the record is in conflict.");
                File.Delete(Path.Combine(staleDir, CatalogTickInstall.ConflictFileName));
                string staleBefore = libraryFiles();
                var staleScreened = new List<string>();
                DesktopAICompanion.Wpf.CompanionsPaneControl.RemoveFromScreenSeam = delegate (string id) { staleScreened.Add(id); };
                informed.Clear();
                Button staleAction = FirstButton(staleCard);
                if (staleAction != null) staleAction.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                DesktopAICompanion.Wpf.CompanionsPaneControl.RemoveFromScreenSeam = null;
                string staleShown = informed.Count > 0 ? informed[informed.Count - 1] : "";
                bool staleSame = libraryFiles() == staleBefore;
                ok &= Check(sb, "catalog uninstall (pane): R5 a conflict card clicked after the conflict cleared says the entry changed, and labels nothing with what the card said (" +
                    (staleInstalled ?? "installed") + "; " + (staleCard == null ? "no card" : string.Join(" ", TextOf(staleCard).ToArray())) + "; " + (staleSame ? "unchanged" : "CHANGED") +
                    "; shown: " + staleShown.Replace("\n", " ") + "; taken off the screen: " + string.Join(", ", staleScreened.ToArray()) + ")",
                    staleInstalled == null && staleWorded && staleAction != null && staleShown == CatalogTickInstall.ShowStaleText(showStale) &&
                    staleShown.IndexOf(CatalogTickInstall.LeftText(CatalogLeftReason.RecordDamaged, ""), StringComparison.Ordinal) < 0 &&
                    staleShown.IndexOf(CatalogTickInstall.LeftText(CatalogLeftReason.ProvenInConflict, null), StringComparison.Ordinal) < 0 &&
                    staleSame && staleScreened.Count == 0 && !cardGrid.Children.Contains(staleCard) &&
                    !CatalogTickInstall.UnfinishedInstalls(library).Exists(u => u.Id == showStale));

                // A plain folder's uninstall refused because another instance holds the library's lease leaves the type's
                // companions on the screen; admitted, it takes them off before the folder goes.
                string plainDir = Path.Combine(library, plain);
                Directory.CreateDirectory(plainDir);
                created.Add(plainDir);
                File.WriteAllBytes(Path.Combine(plainDir, "animations.xml"), bytes);
                var screened = new List<string>();
                DesktopAICompanion.Wpf.CompanionsPaneControl.RemoveFromScreenSeam = delegate (string id)
                { screened.Add(id + (Directory.Exists(Path.Combine(library, id)) ? ":present" : ":gone")); };
                DesktopAICompanion.Wpf.CompanionsPaneControl.AskSeam = delegate (string title, string question) { return true; };
                bool plainKind = CatalogTickInstall.KindOf(plain, library).Kind == CatalogKind.NotCatalog;
                using (IDisposable held = CatalogTickInstall.AcquireLease(library))
                    if (plainKind && held != null) uninstall.Invoke(pane, new object[] { plain, "Plain" });
                int screenedWhileBusy = screened.Count;
                string busyStatus = status.Text;
                bool keptWhileBusy = Directory.Exists(plainDir);
                if (plainKind) uninstall.Invoke(pane, new object[] { plain, "Plain" });
                ok &= Check(sb, "catalog uninstall (pane): R4 a plain uninstall refused as busy leaves the companions on the screen; admitted, it takes them off before the folder goes (" +
                    busyStatus + "; " + string.Join(", ", screened.ToArray()) + ")",
                    plainKind && screenedWhileBusy == 0 && keptWhileBusy && busyStatus.IndexOf("Nothing was removed", StringComparison.Ordinal) == 0 &&
                    screened.Count == 1 && screened[0] == plain + ":present" && !Directory.Exists(plainDir));

                // Keep both ordinary folders in this leg's private library. Their main files have the
                // same bytes: confirming a folder cannot be reduced to confirming the companion XML.
                string originalDir = plainDir + "-confirmed";
                created.Add(originalDir);
                Directory.CreateDirectory(plainDir);
                File.WriteAllBytes(Path.Combine(plainDir, "animations.xml"), bytes);
                int confirmations = 0, removalCallbacks = 0;
                var oldAsk = DesktopAICompanion.Wpf.CompanionsPaneControl.AskSeam;
                var oldRemove = DesktopAICompanion.Wpf.CompanionsPaneControl.RemoveFromScreenSeam;
                try
                {
                    DesktopAICompanion.Wpf.CompanionsPaneControl.AskSeam = delegate
                    {
                        confirmations++;
                        Directory.Move(plainDir, originalDir);
                        Directory.CreateDirectory(plainDir);
                        File.WriteAllBytes(Path.Combine(plainDir, "animations.xml"), bytes);
                        return true;
                    };
                    DesktopAICompanion.Wpf.CompanionsPaneControl.RemoveFromScreenSeam = delegate
                    {
                        removalCallbacks++;
                        throw new InvalidOperationException("The replacement reached removal.");
                    };
                    uninstall.Invoke(pane, new object[] { plain, "Plain" });
                    ok &= Check(sb, "catalog uninstall (pane): a plain folder replacement after confirmation stays on disk and on screen (" +
                        status.Text + ")", confirmations == 1 && removalCallbacks == 0 &&
                        File.Exists(Path.Combine(originalDir, "animations.xml")) && File.Exists(Path.Combine(plainDir, "animations.xml")) &&
                        status.Text.Contains("the companion folder changed while you were deciding", StringComparison.Ordinal));
                }
                finally
                {
                    DesktopAICompanion.Wpf.CompanionsPaneControl.AskSeam = oldAsk;
                    DesktopAICompanion.Wpf.CompanionsPaneControl.RemoveFromScreenSeam = oldRemove;
                }

                // Item 10 through the pane: removing an unfinished download whose record is damaged removes nothing and says so.
                string damagedDir = Path.Combine(library, damaged);
                Directory.CreateDirectory(damagedDir);
                created.Add(damagedDir);
                File.WriteAllText(Path.Combine(damagedDir, CatalogTickInstall.RecordFileName), "{ damaged");
                File.WriteAllText(Path.Combine(damagedDir, "left.txt"), "a file it may have written");
                informed.Clear();
                removeUnfinished.Invoke(pane, new object[] { damaged, CatalogTickInstall.CardToken(damaged, library) });
                string tenSaid = informed.Count > 0 ? informed[informed.Count - 1] : "";
                ok &= Check(sb, "catalog uninstall (pane): 10 removing an unfinished download over a damaged record removes nothing, says why, and keeps its card (" +
                    tenSaid.Split('\n')[0] + ")",
                    tenSaid.IndexOf("is damaged", StringComparison.Ordinal) >= 0 && tenSaid.IndexOf("cannot be identified", StringComparison.Ordinal) >= 0 &&
                    File.Exists(Path.Combine(damagedDir, "left.txt")) && File.ReadAllText(Path.Combine(damagedDir, CatalogTickInstall.RecordFileName)) == "{ damaged" &&
                    CatalogTickInstall.UnfinishedInstalls(library).Exists(u => u.Id == damaged && u.State == CatalogUnfinishedState.Damaged));

                // A6: an uninstall that keeps a file leaves a tombstone, and the pane lists it with Clear and Show what was kept.
                string tombDir = Path.Combine(library, tomb);
                string installedTomb = install(tomb);
                File.WriteAllText(Path.Combine(tombDir, "notes.txt"), "mine");
                informed.Clear();
                if (catalogKind(tomb)) uninstall.Invoke(pane, new object[] { tomb, "Tomb" });
                paneType.GetMethod("Reload", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pane, null);
                var grid = (Panel)paneType.GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pane);
                FrameworkElement tombCard = null;
                foreach (UIElement child in grid.Children)
                {
                    List<string> text = TextOf(child);
                    if (text.Exists(t => t.IndexOf("“" + tomb + "” was uninstalled; some of its files were kept", StringComparison.Ordinal) >= 0))
                        tombCard = child as FrameworkElement;
                }
                List<string> tombButtons = ButtonsIn(tombCard);
                ok &= Check(sb, "catalog uninstall (pane): A6 a kept file leaves a tombstone card with Clear and Show what was kept (" +
                    (installedTomb ?? "installed") + "; " + (tombCard == null ? "no card" : string.Join(", ", tombButtons.ToArray())) + ")",
                    installedTomb == null && tombCard != null && tombButtons.Contains("Clear") && tombButtons.Contains("Show what was kept") &&
                    File.Exists(Path.Combine(tombDir, "notes.txt")) && !File.Exists(Path.Combine(tombDir, "animations.xml")));
                ok &= TombstoneCardLegs(sb, pane, uninstall, library, install, catalogKind, informed, edited);
                ok &= AvailableCatalogCardLegs(sb, pane, library, created, runTo);
                ok &= PersonalDirectoryLinkLegs(sb, pane, status, uninstall, library, bytes);
                ok &= RemovalRefusalLegs(sb, pane, status, uninstall, library, bytes);
                ok &= StaleCardRefusalLeg(sb, pane, status, library, bytes);
                ok &= DeniedFolderRefusalLegs(sb, pane, status, library, bytes);
                ok &= Check(sb, "catalog uninstall (pane): a readable catalog record in an unlistable folder still shows its conflict details",
                    KnownRecordWithoutListing(pane, uninstall, library, install, informed));
            }
            catch (Exception ex)
            {
                ok &= Check(sb, "catalog uninstall (pane): the legs threw " + ex.GetType().Name + ": " + (ex.InnerException ?? ex).Message, false);
            }
            finally
            {
                DesktopAICompanion.Wpf.CompanionsPaneControl.AskSeam = null;
                DesktopAICompanion.Wpf.CompanionsPaneControl.InformSeam = null;
                DesktopAICompanion.Wpf.CompanionsPaneControl.RemoveFromScreenSeam = null;
                CatalogTickInstall.ResetForSelfTest();
                foreach (string dir in created) { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch (Exception) { } }
                bool gone = true;
                foreach (string dir in created) if (Directory.Exists(dir)) gone = false;
                ok &= Check(sb, "catalog uninstall (pane): the legs' library folders were removed", gone);
            }
            return ok;
        }

        /// <summary>catfix-1207 legs on real tombstone cards, painted by the pane's own Reload and clicked through their own
        /// buttons. E1 (N-catalog-tombstone-edited-main-01): an uninstall that keeps an edited main leaves the Installed card
        /// and a kept-files card that says the companion is still installed; A6 above stays the removed-main control. K1 and
        /// K2 (N-catalog-kept-card-stale-token-01): Show what was kept lists an unchanged tombstone's files, and gives the
        /// stale answer, lists no other generation's file and repaints for a card whose entry was installed again, or changed
        /// while the list was read.</summary>
        private static bool TombstoneCardLegs(StringBuilder sb, Wpf.CompanionsPaneControl pane, MethodInfo uninstall, string library,
            Func<string, string> install, Func<string, bool> catalogKind, List<string> informed, byte[] edited)
        {
            bool ok = true;
            Type paneType = typeof(Wpf.CompanionsPaneControl);
            MethodInfo reload = paneType.GetMethod("Reload", BindingFlags.Instance | BindingFlags.NonPublic);
            var cardGrid = (Panel)paneType.GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pane);
            Func<string, Border> tombCardOf = delegate (string id)
            {
                Border found = null;
                foreach (UIElement child in cardGrid.Children)
                {
                    var b = child as Border;
                    if (b != null && b.BorderBrush == System.Windows.Media.Brushes.OrangeRed && TextOf(child).Exists(t => t.IndexOf("“" + id + "”", StringComparison.Ordinal) >= 0)) found = b;
                }
                return found;
            };
            Func<Border, string, Button> buttonNamed = delegate (Border card, string name)
            {
                var panel = card == null ? null : card.Child as Panel;
                if (panel == null) return null;
                foreach (UIElement e in panel.Children)
                {
                    var button = e as Button;
                    if (button != null && Equals(button.Content, name)) return button;
                }
                return null;
            };
            Func<Border, string> clickShowKept = delegate (Border card)
            {
                informed.Clear();
                Button show = buttonNamed(card, "Show what was kept");
                if (show == null) return "no button";
                show.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                return informed.Count > 0 ? informed[informed.Count - 1] : "nothing shown";
            };

            // E1: the edited main stays, so the companion stays installed and its Installed card is painted beside the
            // kept-files card, which says so and never that it was uninstalled.
            const string tombEdited = "dp-wpf-cat-tomb-edited";
            string editedDir = Path.Combine(library, tombEdited);
            string installedEdited = install(tombEdited);
            File.WriteAllBytes(Path.Combine(editedDir, "animations.xml"), edited);
            informed.Clear();
            if (catalogKind(tombEdited)) uninstall.Invoke(pane, new object[] { tombEdited, "Tomb edited" });
            string editedSaid = informed.Count > 0 ? informed[informed.Count - 1] : "";
            // Round 2 (Codex G's review of 5a729810): the Installed card is found by the companion it names, never by its
            // place in the grid. A twin with the same display name makes each card name its id.
            string installedTwin = install(tombEdited + "-twin");
            reload.Invoke(pane, null);
            Func<string, Border> installedCardOf = delegate (string id)
            {
                Border named = null;
                foreach (UIElement child in cardGrid.Children)
                {
                    var b = child as Border;
                    if (b != null && b.BorderBrush == System.Windows.Media.Brushes.Gray &&
                        TextOf(child).Exists(t => t.EndsWith(" (" + id + ")", StringComparison.Ordinal))) named = b;
                }
                return named;
            };
            Border installedCard = installedTwin == null ? installedCardOf(tombEdited) : null;
            Border editedTomb = tombCardOf(tombEdited);
            string editedTombText = editedTomb == null ? "no card" : string.Join(" ", TextOf(editedTomb).ToArray());
            ok &= Check(sb, "catalog uninstall (pane): catfix-1207 E1 an uninstall that keeps an edited main leaves its Installed card and a kept-files card that says it is still installed, never that it was uninstalled (" +
                (installedEdited ?? "installed") + "; " + editedSaid.Split('\n')[0] + " | " + editedTombText + ")",
                installedEdited == null && File.Exists(Path.Combine(editedDir, "animations.xml")) &&
                CompanionProvenance.HashFile(Path.Combine(editedDir, "animations.xml")) == CompanionProvenance.HashBytes(edited) &&
                editedSaid.IndexOf("is still installed", StringComparison.Ordinal) >= 0 &&
                installedCard != null && ButtonsIn(installedCard).Contains("Uninstall") &&
                editedTomb != null &&
                editedTombText.IndexOf("“" + tombEdited + "” is still installed: the app removed what it could show it wrote and kept the files it cannot, " +
                    tombEdited + "\\animations.xml among them, in your companion library.", StringComparison.Ordinal) >= 0 &&
                editedTombText.IndexOf("was uninstalled", StringComparison.Ordinal) < 0 &&
                ButtonsIn(editedTomb).Contains("Clear") && ButtonsIn(editedTomb).Contains("Show what was kept"));

            // K1 and K2: a tombstone of a removed main with a personal file kept.
            const string keptStale = "dp-wpf-cat-kept-stale";
            string staleDir = Path.Combine(library, keptStale);
            string installedStale = install(keptStale);
            File.WriteAllText(Path.Combine(staleDir, "notes.txt"), "mine");
            informed.Clear();
            if (catalogKind(keptStale)) uninstall.Invoke(pane, new object[] { keptStale, "Kept stale" });
            reload.Invoke(pane, null);
            Border first = tombCardOf(keptStale);
            string unchangedShown = clickShowKept(first);
            string notesRow = "- " + keptStale + "\\notes.txt (not written by the app)\n";
            ok &= Check(sb, "catalog uninstall (pane): catfix-1207 K1 an unchanged tombstone card's Show what was kept lists the files it kept (" +
                (installedStale ?? "installed") + "; " + unchangedShown.Replace("\n", " ") + ")",
                installedStale == null && first != null && !File.Exists(Path.Combine(staleDir, "animations.xml")) &&
                unchangedShown.StartsWith("Kept in your companion library for you to remove:\n", StringComparison.Ordinal) &&
                unchangedShown.IndexOf(notesRow, StringComparison.Ordinal) >= 0);

            // A change while the list is read: a record-family file appears once the list is built.
            string setAsideCopy = Path.Combine(staleDir, CatalogTickInstall.RecordFileName + ".damaged");
            // A mutant can leave no folder here; the legs then report K2 as failed rather than throw and skip the rest.
            // Round 3 (Codex G's review of c0e703ee): the seam says when it really put the file there, and the file removed
            // afterwards must be the one it put, byte for byte, so a stale answer cannot come from the folder vanishing alone.
            const string duringSentinel = "{ appeared while the list was read";
            bool duringInserted = false;
            CatalogTickInstall.KeptListedSeam = delegate (string id)
            {
                if (!Directory.Exists(staleDir)) return;
                File.WriteAllText(setAsideCopy, duringSentinel);
                duringInserted = true;
            };
            string duringShown;
            try { duringShown = clickShowKept(first); }
            finally { CatalogTickInstall.KeptListedSeam = null; }
            bool duringReplaced = first != null && !cardGrid.Children.Contains(first);
            bool duringWitnessed = duringInserted && File.Exists(setAsideCopy) &&
                Convert.ToBase64String(File.ReadAllBytes(setAsideCopy)) == Convert.ToBase64String(new UTF8Encoding(false).GetBytes(duringSentinel));
            if (File.Exists(setAsideCopy)) File.Delete(setAsideCopy);
            reload.Invoke(pane, null);
            Border second = tombCardOf(keptStale);

            // A card that outlived its tombstone: the entry installed again (through Execute, which writes and records the
            // main file), then a personal file added beside it.
            string reinstalled = install(keptStale);
            File.WriteAllText(Path.Combine(staleDir, "later.txt"), "a personal file added after the reinstall");
            string afterShown = clickShowKept(second);
            bool afterReplaced = second != null && !cardGrid.Children.Contains(second);
            string staleText = CatalogTickInstall.ShowStaleText(keptStale);
            ok &= Check(sb, "catalog uninstall (pane): catfix-1207 K2 a tombstone card whose entry was installed again, or changed while its list was read, gives the stale answer, lists no other generation's file and is repainted (" +
                (reinstalled ?? "reinstalled") + "; " + (duringWitnessed ? "" : "no record-family file was put in while the list was read; ") +
                duringShown.Replace("\n", " ") + " | " + afterShown.Replace("\n", " ") + ")",
                reinstalled == null && second != null &&
                duringWitnessed && duringShown == staleText && duringReplaced &&
                afterShown == staleText && afterReplaced && afterShown.IndexOf("later.txt", StringComparison.Ordinal) < 0 &&
                CatalogTickInstall.KindOf(keptStale, library).Kind == CatalogKind.Recorded);

            // Round 2 (Codex G's review of 5a729810), E2 (N-catalog-tombstone-edited-main-01): a folder at the main file's
            // name after the uninstall is no installed companion; the kept-files card says the app could not check it, as the
            // uninstall's own result does, and no Installed card names it. K3 (N-catalog-kept-card-stale-token-01): a plain
            // animations.xml put back under a removed-main tombstone's card makes that card stale; it lists nothing.
            const string tombDir = "dp-wpf-cat-tomb-dir";
            string dirEntry = Path.Combine(library, tombDir);
            string installedDir = install(tombDir);
            File.WriteAllText(Path.Combine(dirEntry, "notes.txt"), "mine");
            if (catalogKind(tombDir)) uninstall.Invoke(pane, new object[] { tombDir, "Tomb dir" });
            bool dirMainGone = !File.Exists(Path.Combine(dirEntry, "animations.xml"));
            Directory.CreateDirectory(Path.Combine(dirEntry, "animations.xml"));
            reload.Invoke(pane, null);
            Border dirTomb = tombCardOf(tombDir);
            string dirTombText = dirTomb == null ? "no card" : string.Join(" ", TextOf(dirTomb).ToArray());
            ok &= Check(sb, "catalog uninstall (pane): catfix-1207 E2 a folder at the main file's name under a tombstone is said as not checked, never as installed or uninstalled, and has no Installed card (" +
                (installedDir ?? "installed") + "; " + dirTombText + ")",
                installedDir == null && dirMainGone && dirTomb != null &&
                dirTombText.IndexOf("“" + tombDir + "” may still be installed: the app could not check " + tombDir + "\\animations.xml (it or its folder is a link, " +
                    "or it is not a plain file, and this check reads only a plain file in the companion's own folder). The app removed what it could show it " +
                    "wrote and kept the files it cannot in your companion library.", StringComparison.Ordinal) >= 0 &&
                dirTombText.IndexOf("is still installed", StringComparison.Ordinal) < 0 && dirTombText.IndexOf("was uninstalled", StringComparison.Ordinal) < 0 &&
                installedCardOf(tombDir) == null);

            const string keptMain = "dp-wpf-cat-kept-main";
            string keptMainDir = Path.Combine(library, keptMain);
            string installedKeptMain = install(keptMain);
            File.WriteAllText(Path.Combine(keptMainDir, "notes.txt"), "mine");
            if (catalogKind(keptMain)) uninstall.Invoke(pane, new object[] { keptMain, "Kept main" });
            reload.Invoke(pane, null);
            Border mainCard = tombCardOf(keptMain);
            bool mainCardSaid = mainCard != null && TextOf(mainCard).Exists(t => t.IndexOf("“" + keptMain + "” was uninstalled;", StringComparison.Ordinal) >= 0);
            string keptMainFile = Path.Combine(keptMainDir, "animations.xml");
            if (Directory.Exists(keptMainDir)) File.WriteAllBytes(keptMainFile, edited);
            // Round 3 (Codex G's review of c0e703ee): the main file really is back, with the bytes put there, before the click.
            bool mainRestored = File.Exists(keptMainFile) && CompanionProvenance.HashFile(keptMainFile) == CompanionProvenance.HashBytes(edited);
            string mainShown = clickShowKept(mainCard);
            bool mainReplaced = mainCard != null && !cardGrid.Children.Contains(mainCard);
            ok &= Check(sb, "catalog uninstall (pane): catfix-1207 K3 a removed-main tombstone card whose animations.xml was put back gives the stale answer, lists nothing and is repainted (" +
                (installedKeptMain ?? "installed") + "; " + (mainRestored ? "" : "animations.xml was not put back; ") + mainShown.Replace("\n", " ") + ")",
                installedKeptMain == null && mainCardSaid && mainRestored &&
                mainShown == "“" + keptMain + "” changed since its card was shown, so what that card said no longer applies; the list now shows it as it is" &&
                mainReplaced);

            // Round 3 (Codex G's review of c0e703ee), K5 (N-catalog-kept-card-stale-token-01): a removed-main tombstone whose
            // animations.xml is put back and held open by another program has a card saying the app could not check it because
            // it is in use. The hold goes and reading the file is denied instead: still a main file that could not be read, now
            // for another reason, so the card painted for the first reason gives the stale answer and is repainted.
            const string keptReason = "dp-wpf-cat-kept-reason";
            string reasonDir = Path.Combine(library, keptReason);
            string reasonMain = Path.Combine(reasonDir, "animations.xml");
            string installedReason = install(keptReason);
            File.WriteAllText(Path.Combine(reasonDir, "notes.txt"), "mine");
            if (catalogKind(keptReason)) uninstall.Invoke(pane, new object[] { keptReason, "Kept reason" });
            bool reasonRemoved = !File.Exists(reasonMain);
            if (Directory.Exists(reasonDir)) File.WriteAllBytes(reasonMain, edited);
            string reasonCardText = "no card", reasonShown = "nothing shown";
            bool reasonInUse = false, reasonDenied = false, reasonReplaced = false;
            Border reasonCard = null;
            if (File.Exists(reasonMain))
            {
                using (WindowsIdentity reasonIdentity = WindowsIdentity.GetCurrent())
                {
                    var reasonDeny = new FileSystemAccessRule(reasonIdentity.User, FileSystemRights.ReadData, AccessControlType.Deny);
                    var reasonFile = new FileInfo(reasonMain);
                    bool reasonDenySet = false;
                    try
                    {
                        using (new FileStream(reasonMain, FileMode.Open, FileAccess.Read, FileShare.None))
                        {
                            CatalogFileObservation reasonHeld = CatalogFiles.Observe(reasonMain);
                            reasonInUse = reasonHeld.State == CatalogFileState.Unreadable && reasonHeld.InUse;
                            reload.Invoke(pane, null);
                            reasonCard = tombCardOf(keptReason);
                            if (reasonCard != null) reasonCardText = string.Join(" ", TextOf(reasonCard).ToArray());
                        }
                        FileSecurity reasonAcl = reasonFile.GetAccessControl(AccessControlSections.Access);
                        reasonAcl.AddAccessRule(reasonDeny);
                        reasonFile.SetAccessControl(reasonAcl);
                        reasonDenySet = true;
                        CatalogFileObservation reasonRefused = CatalogFiles.Observe(reasonMain);
                        reasonDenied = reasonRefused.State == CatalogFileState.Unreadable && !reasonRefused.InUse;
                        reasonShown = clickShowKept(reasonCard);
                        reasonReplaced = reasonCard != null && !cardGrid.Children.Contains(reasonCard);
                    }
                    finally
                    {
                        if (reasonDenySet)
                        {
                            FileSecurity reasonRestore = reasonFile.GetAccessControl(AccessControlSections.Access);
                            reasonRestore.RemoveAccessRuleSpecific(reasonDeny);
                            reasonFile.SetAccessControl(reasonRestore);
                        }
                    }
                }
            }
            ok &= Check(sb, "catalog uninstall (pane): catfix-1207 K5 a tombstone card painted while its animations.xml was in use gives the stale answer once reading it is denied instead, and is repainted (" +
                (installedReason ?? "installed") + "; " + (reasonInUse ? "in use" : "not seen in use") + ", " + (reasonDenied ? "then denied" : "not seen denied") + "; " +
                reasonCardText + " | " + reasonShown.Replace("\n", " ") + ")",
                installedReason == null && reasonRemoved && reasonInUse && reasonDenied &&
                reasonCardText.IndexOf("“" + keptReason + "” may still be installed: the app could not check " + keptReason + "\\animations.xml (in use by another " +
                    "program; try again when it is closed). The app removed what it could show it wrote and kept the files it cannot in your companion library.",
                    StringComparison.Ordinal) >= 0 &&
                reasonShown == "“" + keptReason + "” changed since its card was shown, so what that card said no longer applies; the list now shows it as it is" &&
                reasonReplaced);
            ok &= IntentFolderLegs(sb, pane, uninstall, library, install, informed, tombCardOf, buttonNamed);
            return ok;
        }

        /// <summary>catfix-1207 legs for N-catalog-intent-folder-conflict-01 on a whole record with a folder at the intent's
        /// name and no marker: the real card (I1), Show what stays' record row through the card's own button (I2) and KindOf
        /// (I3) say what occupies the name, never an interrupted replace; Uninstall with the main file present keeps its
        /// refusal naming the intent's name (control, RECORDS-READ-codexe F-D09); a real conflict marker keeps ConflictProblem
        /// in all three (control).</summary>
        private static bool IntentFolderLegs(StringBuilder sb, Wpf.CompanionsPaneControl pane, MethodInfo uninstall, string library,
            Func<string, string> install, List<string> informed, Func<string, Border> cardOf, Func<Border, string, Button> buttonNamed)
        {
            bool ok = true;
            MethodInfo reload = typeof(Wpf.CompanionsPaneControl).GetMethod("Reload", BindingFlags.Instance | BindingFlags.NonPublic);
            const string id = "dp-wpf-cat-intent-folder";
            string dir = Path.Combine(library, id);
            string installed = install(id);
            string main = Path.Combine(dir, CatalogTickInstall.FileName), intent = Path.Combine(dir, CatalogTickInstall.IntentFileName);
            string marker = Path.Combine(dir, CatalogTickInstall.ConflictFileName);
            byte[] mainBytes = File.Exists(main) ? File.ReadAllBytes(main) : new byte[0];
            byte[] recordBytes = File.ReadAllBytes(Path.Combine(dir, CatalogTickInstall.RecordFileName));
            // Round 3 (Codex G's review of c0e703ee): every leg below states the files it needs as it needs them, against this
            // same whole record, so no answer can pass because a folder or a file went missing.
            string intentRecord = Path.Combine(dir, CatalogTickInstall.RecordFileName);
            Func<bool> recordSame = delegate
            { return File.Exists(intentRecord) && CompanionProvenance.HashFile(intentRecord) == CompanionProvenance.HashBytes(recordBytes); };
            Directory.CreateDirectory(intent);
            bool withMainSetup = File.Exists(main) && Directory.Exists(intent) && recordSame();
            string kindWithMain = CatalogTickInstall.KindOf(id, library).Reason;

            // Control: Uninstall with the main file present stops at its recovery look, which names the occupied intent name.
            informed.Clear();
            uninstall.Invoke(pane, new object[] { id, "Intent folder" });
            string uninstallSaid = informed.Count > 0 ? informed[informed.Count - 1] : "";
            bool uninstallKept = File.Exists(main) && Directory.Exists(intent) &&
                CompanionProvenance.HashFile(main) == CompanionProvenance.HashBytes(mainBytes) &&
                CompanionProvenance.HashFile(Path.Combine(dir, CatalogTickInstall.RecordFileName)) == CompanionProvenance.HashBytes(recordBytes);

            // A mutant can remove this folder; each step below then leaves its leg failed rather than throw and skip the rest.
            if (File.Exists(main)) File.Delete(main);
            bool noMainSetup = !File.Exists(main) && Directory.Exists(intent) && recordSame();
            reload.Invoke(pane, null);
            Border card = cardOf(id);
            string cardText = card == null ? "no card" : string.Join(" ", TextOf(card).ToArray());
            informed.Clear();
            Button show = buttonNamed(card, "Show what stays");
            if (show != null) show.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            string staysShown = informed.Count > 0 ? informed[informed.Count - 1] : "nothing shown";
            string kindNoMain = CatalogTickInstall.KindOf(id, library).Reason;

            // K4 (N-catalog-kept-card-stale-token-01, round 2): the folder at the intent name becomes a file, which the card
            // would call an interrupted replace; the card painted for the folder is stale, and its Show what stays lists
            // nothing.
            reload.Invoke(pane, null);
            Border folderCard = cardOf(id);
            // Round 3: the card was painted for the folder at the intent name, and that folder became a plain file with these
            // bytes, beside the same whole record.
            bool folderBefore = Directory.Exists(intent) && !File.Exists(main) && recordSame();
            if (Directory.Exists(intent)) Directory.Delete(intent);
            if (Directory.Exists(dir)) File.WriteAllText(intent, "{ an intent }");
            bool fileAfter = File.Exists(intent) && recordSame() &&
                Convert.ToBase64String(File.ReadAllBytes(intent)) == Convert.ToBase64String(new UTF8Encoding(false).GetBytes("{ an intent }"));
            informed.Clear();
            Button folderShow = buttonNamed(folderCard, "Show what stays");
            if (folderShow != null) folderShow.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            string switchedShown = informed.Count > 0 ? informed[informed.Count - 1] : "nothing shown";
            ok &= Check(sb, "catalog uninstall (pane): catfix-1207 K4 a conflict card painted for a folder at the intent name, which is now a file, gives the stale answer and lists nothing (" +
                (folderBefore ? "" : "no folder at the intent name under the card; ") + (fileAfter ? "" : "the intent name did not become that file; ") +
                switchedShown.Replace("\n", " ") + ")",
                folderBefore && fileAfter && folderCard != null && folderShow != null &&
                switchedShown == "“" + id + "” changed since its card was shown, so what that card said no longer applies; the list now shows it as it is");

            // Control: a real conflict marker beside the same whole record.
            if (File.Exists(intent)) File.Delete(intent);
            if (Directory.Exists(dir)) File.WriteAllText(marker, "conflict");
            bool markerSetup = File.Exists(marker) && !File.Exists(intent) && !Directory.Exists(intent) && !File.Exists(main) && recordSame();
            reload.Invoke(pane, null);
            Border markerCard = cardOf(id);
            string markerText = markerCard == null ? "no card" : string.Join(" ", TextOf(markerCard).ToArray());
            informed.Clear();
            Button markerShow = buttonNamed(markerCard, "Show what stays");
            if (markerShow != null) markerShow.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            string markerShown = informed.Count > 0 ? informed[informed.Count - 1] : "nothing shown";
            string kindMarker = CatalogTickInstall.KindOf(id, library).Reason;
            if (File.Exists(marker)) File.Delete(marker);

            // Round 2 (Codex G's review of 5a729810): the expected words are written out here, the file name included, never the
            // production constants.
            const string occupied = "a folder or other item that is not a plain file occupies the name catalog.install.json.replacing, where the app keeps the intent of a replace";
            const string inConflict = "an interrupted replace left it in conflict";
            string recordRow = "- " + id + "\\" + CatalogTickInstall.RecordFileName + " (the app's record reads whole, but ";
            ok &= Check(sb, "catalog uninstall (pane): catfix-1207 I1 a whole record with a folder at the intent name and no main file has a card that says what occupies the name, never an interrupted replace; a marker's card keeps the conflict (" +
                (installed ?? "installed") + "; " + SetupSaid(noMainSetup, markerSetup) + cardText + " | " + markerText + ")",
                installed == null && noMainSetup && markerSetup && card != null &&
                cardText.IndexOf("The record of what the app installed for “" + id + "” reads whole, but " + occupied + ".", StringComparison.Ordinal) >= 0 &&
                cardText.IndexOf(inConflict, StringComparison.Ordinal) < 0 &&
                markerCard != null && markerText.IndexOf("reads whole, but " + inConflict + ".", StringComparison.Ordinal) >= 0);
            ok &= Check(sb, "catalog uninstall (pane): catfix-1207 I2 Show what stays on that card lists the record with what occupies the intent name, never an interrupted replace; a marker's record row keeps the conflict (" +
                SetupSaid(noMainSetup, markerSetup) + staysShown.Replace("\n", " ") + " | " + markerShown.Replace("\n", " ") + ")",
                noMainSetup && markerSetup && staysShown.IndexOf(recordRow + occupied + ")\n", StringComparison.Ordinal) >= 0 &&
                staysShown.IndexOf(inConflict, StringComparison.Ordinal) < 0 &&
                markerShown.IndexOf(recordRow + inConflict + ")\n", StringComparison.Ordinal) >= 0);
            ok &= Check(sb, "catalog uninstall (pane): catfix-1207 I3 KindOf gives what occupies the intent name with and without the main file, a marker keeps the conflict, and Uninstall with the main file present names the intent name and removes nothing (" +
                (withMainSetup ? "" : "no main file and intent folder at the first look; ") + SetupSaid(noMainSetup, markerSetup) +
                kindWithMain + " | " + kindNoMain + " | " + kindMarker + " | " + uninstallSaid.Split('\n')[0] + ")",
                withMainSetup && noMainSetup && markerSetup &&
                kindWithMain == occupied && kindNoMain == occupied && kindMarker == inConflict &&
                uninstallSaid.IndexOf(CatalogTickInstall.IntentFileName, StringComparison.Ordinal) >= 0 &&
                uninstallSaid.IndexOf(inConflict, StringComparison.Ordinal) < 0 && uninstallKept);
            return ok;
        }

        /// <summary>For I1 to I3's labels: which of their two required disk states was not reached, or nothing.</summary>
        private static string SetupSaid(bool noMainSetup, bool markerSetup)
        {
            return (noMainSetup ? "" : "no intent folder without the main file beside the record; ") +
                (markerSetup ? "" : "no conflict marker alone beside the record; ");
        }

        private static bool KnownRecordWithoutListing(Wpf.CompanionsPaneControl pane, MethodInfo uninstall, string library,
            Func<string, string> install, List<string> informed)
        {
            const string id = "dp-wpf-cat-readable-record";
            if (install(id) != null) return false;
            var folder = new DirectoryInfo(Path.Combine(library, id));
            File.WriteAllText(Path.Combine(folder.FullName, CatalogTickInstall.ConflictFileName), "private fixture");
            using (var identity = WindowsIdentity.GetCurrent())
            {
                var denyListing = new FileSystemAccessRule(identity.User, FileSystemRights.ListDirectory,
                    InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny);
                var acl = folder.GetAccessControl(AccessControlSections.Access);
                acl.AddAccessRule(denyListing);
                var oldAsk = Wpf.CompanionsPaneControl.AskSeam;
                int asked = 0;
                folder.SetAccessControl(acl);
                try
                {
                    bool listingDenied = false;
                    try { Directory.GetFileSystemEntries(folder.FullName); }
                    catch (UnauthorizedAccessException) { listingDenied = true; }
                    CatalogRecordRead before = CatalogTickInstall.ReadRecord(id, library);
                    Wpf.CompanionsPaneControl.AskSeam = delegate { asked++; return false; };
                    informed.Clear();
                    uninstall.Invoke(pane, new object[] { id, "Restricted pet" });
                    CatalogRecordRead after = CatalogTickInstall.ReadRecord(id, library);
                    return listingDenied && before.Status == CatalogRecordStatus.Valid && before.Conflict && before.Record.Installed != null &&
                        after.Status == CatalogRecordStatus.Valid && after.Conflict && after.Sha == before.Sha && asked == 0 &&
                        informed.Count == 1 && informed[0].StartsWith("“Restricted pet” was not uninstalled. Its record of what the app installed " +
                            "reads whole, but an interrupted replace left it in conflict.", StringComparison.Ordinal);
                }
                finally
                {
                    Wpf.CompanionsPaneControl.AskSeam = oldAsk;
                    var restore = folder.GetAccessControl(AccessControlSections.Access);
                    restore.RemoveAccessRuleSpecific(denyListing);
                    folder.SetAccessControl(restore);
                }
            }
        }

        private static bool PersonalDirectoryLinkLegs(StringBuilder sb, Wpf.CompanionsPaneControl pane, TextBlock status,
            MethodInfo uninstall, string previousLibrary, byte[] bytes)
        {
            const string id = "personal-link", owner = "catalog-owner";
            string scratch = Path.GetDirectoryName(previousLibrary);
            string library = Path.Combine(scratch, "link-library");
            string target = Path.Combine(scratch, "link-target");
            string link = Path.Combine(library, id), moved = Path.Combine(scratch, "original-link");
            string sentinel = Path.Combine(target, "keep.txt");
            Directory.CreateDirectory(library);
            Directory.CreateDirectory(target);
            File.WriteAllText(sentinel, "personal files");
            File.WriteAllBytes(Path.Combine(target, "animations.xml"), bytes);
            // Following this link to classify its contents would see a damaged catalog record and refuse the personal link.
            File.WriteAllText(Path.Combine(target, CatalogTickInstall.RecordFileName), "{ damaged target record");
            var record = new CatalogInstallRecord { Entry = owner };
            record.Released.Add("a-different-companion");
            string ownerDir = Directory.CreateDirectory(Path.Combine(library, owner)).FullName;
            string ownerRecord = Path.Combine(ownerDir, CatalogTickInstall.RecordFileName);
            File.WriteAllBytes(ownerRecord, CatalogTickInstall.Serialize(record));
            var oldAsk = Wpf.CompanionsPaneControl.AskSeam;
            var oldRemove = Wpf.CompanionsPaneControl.RemoveFromScreenSeam;
            bool ok = true;
            try
            {
                AppPaths.LibraryOverrideForSelfTest = library;
                bool made = CatalogTickVariantSelfTest.MakeJunction(link, target);
                ok &= UnknownRemovalTagLeg(sb, pane, status, uninstall, library, id, sentinel, made);
                int asked = 0, removals = 0;
                bool linkQuestion = false;
                Wpf.CompanionsPaneControl.AskSeam = delegate (string title, string question)
                {
                    asked++;
                    linkQuestion = title == "Uninstall companion" && question.Contains("Its target folder and files will be kept.");
                    return linkQuestion;
                };
                Wpf.CompanionsPaneControl.RemoveFromScreenSeam = delegate { removals++; };
                if (made) uninstall.Invoke(pane, new object[] { id, "Personal" });
                ok &= Check(sb, "catalog uninstall (pane): removing a personal junction keeps its target and files",
                    made && asked == 1 && linkQuestion && removals == 1 && !Directory.Exists(link) &&
                    File.Exists(sentinel) && File.ReadAllText(sentinel) == "personal files" && status.Text == "Uninstalled Personal.");

                // Give this leg a fresh link even if the previous leg's production change refused the original.
                if (Directory.Exists(link)) Directory.Delete(link, false);
                made = CatalogTickVariantSelfTest.MakeJunction(link, target);
                asked = 0;
                removals = 0;
                bool replaced = false;
                Wpf.CompanionsPaneControl.AskSeam = delegate
                {
                    asked++;
                    Directory.Move(link, moved);
                    replaced = CatalogTickVariantSelfTest.MakeJunction(link, target);
                    return replaced;
                };
                Wpf.CompanionsPaneControl.RemoveFromScreenSeam = delegate
                {
                    removals++;
                    throw new InvalidOperationException("The replacement link reached removal.");
                };
                if (made) uninstall.Invoke(pane, new object[] { id, "Personal" });
                ok &= Check(sb, "catalog uninstall (pane): a replacement junction to the same target stays on disk and on screen",
                    made && replaced && asked == 1 && removals == 0 && Directory.Exists(link) && Directory.Exists(moved) &&
                    File.Exists(sentinel) && status.Text == "Nothing was removed: the companion link changed while you were deciding. Uninstall it again.");

                if (!Directory.Exists(link)) made = CatalogTickVariantSelfTest.MakeJunction(link, target);
                record.Released.Add(id);
                File.WriteAllBytes(ownerRecord, CatalogTickInstall.Serialize(record));
                asked = 0;
                removals = 0;
                Wpf.CompanionsPaneControl.AskSeam = delegate { asked++; return false; };
                if (made) uninstall.Invoke(pane, new object[] { id, "Personal" });
                ok &= Check(sb, "catalog uninstall (pane): a junction named by another catalog record is kept and names its owner",
                    made && asked == 0 && removals == 0 && Directory.Exists(link) && File.Exists(sentinel) &&
                    status.Text.Contains("this link belongs to the catalog entry " + owner));

                CatalogEntryKind missing = CatalogTickInstall.KindOfRemovalEntry("a-different-companion", library, out string refusal);
                CatalogEntryKind unowned = CatalogTickInstall.KindOfRemovalEntry("unowned-absent", library, out string unownedRefusal);
                ok &= Check(sb, "catalog uninstall (pane): an absent recorded member still refers to its catalog entry",
                    refusal == null && missing?.Kind == CatalogKind.Member && missing.Entry == owner &&
                    unownedRefusal == null && unowned?.Kind == CatalogKind.NotCatalog);
            }
            finally
            {
                AppPaths.LibraryOverrideForSelfTest = previousLibrary;
                Wpf.CompanionsPaneControl.AskSeam = oldAsk;
                Wpf.CompanionsPaneControl.RemoveFromScreenSeam = oldRemove;
                if (Directory.Exists(link)) Directory.Delete(link, false);
                if (Directory.Exists(moved)) Directory.Delete(moved, false);
            }
            return ok;
        }

        private static bool AvailableCatalogCardLegs(StringBuilder sb, Wpf.CompanionsPaneControl pane, string library,
            List<string> created, Func<string, string, TickInstallOutcome> runTo)
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            Type paneType = pane.GetType();
            var catalog = new RemoteCatalog();
            paneType.GetField("_lastCatalog", fields).SetValue(pane, catalog);
            MethodInfo diff = paneType.GetMethod("DiffNew", fields), render = paneType.GetMethod("RenderAvailable", fields);
            var grid = (Panel)paneType.GetField("_availableGrid", fields).GetValue(pane);

            void RenderEntry(string entryId)
            {
                catalog.Pets.Clear();
                catalog.Pets.Add(new CatalogCompanion { Id = entryId, Name = entryId });
                render.Invoke(pane, new object[] { diff.Invoke(pane, null) });
            }

            bool CardSays(string entryId, string state, string expected, bool fixtureReady = true)
            {
                RenderEntry(entryId);
                UIElement card = grid.Children.Count == 1 ? grid.Children[0] : null;
                List<string> lines = TextOf(card);
                lines.Remove(entryId);
                lines.Remove(Wpf.CompanionBlurbs.For(entryId));
                return Check(sb, "available catalog card: " + state + " (" + string.Join(" | ", lines) + ")",
                    fixtureReady && card != null && ButtonsIn(card).Contains("Download") &&
                    (expected == null ? lines.Count == 0 : lines.Count == 1 && lines[0] == expected));
            }

            const string id = "dp-wpf-cat-available-record";
            string directory = Path.Combine(library, id), recordFile = Path.Combine(directory, CatalogTickInstall.RecordFileName);
            created.Add(directory);
            Directory.CreateDirectory(directory);
            bool ok = CardSays(id, "no record", null);
            var record = new CatalogInstallRecord { Entry = id, Pending = new CatalogPending { Operation = "install" } };
            File.WriteAllBytes(recordFile, CatalogTickInstall.Serialize(record));
            ok &= CardSays(id, "unfinished install", "An earlier download did not finish.");
            record.Pending.Operation = "update";
            File.WriteAllBytes(recordFile, CatalogTickInstall.Serialize(record));
            ok &= CardSays(id, "unfinished update", "An earlier update did not finish.");
            // Decision 605, reconciled at the merge: a valid record beside the marker is the conflict; with the record gone the
            // card says it found none and names what occupies the marker's name, which records only occupancy.
            string marker = Path.Combine(directory, CatalogTickInstall.ConflictFileName);
            File.WriteAllText(marker, "conflict");
            ok &= CardSays(id, "conflict", "There is a conflict in the catalog installation.");
            // Round 2 (lead decision 1 on Codex F's cold review of 4e81ed86): the same record still reads whole, with no marker,
            // while the intent's name or the record's own replace rows put it in conflict. Each is said as observed, the
            // distinctions the Updates card makes; only the marker above is "a conflict".
            File.Delete(marker);
            string intent = Path.Combine(directory, CatalogTickInstall.IntentFileName);
            const string whole = "The app's installation record reads whole, and ";
            File.WriteAllText(intent, "{ an intent }");
            ok &= CardSays(id, "a whole record, a file at the intent name",
                whole + "its folder holds a file named " + CatalogTickInstall.IntentFileName + ".");
            using (new FileStream(intent, FileMode.Open, FileAccess.Read, FileShare.None))
                ok &= CardSays(id, "a whole record, a held item at the intent name",
                    whole + "the app could not read what is at " + CatalogTickInstall.IntentFileName + ".");
            File.Delete(intent);
            Directory.CreateDirectory(intent);
            ok &= CardSays(id, "a whole record, a folder at the intent name",
                whole + "its folder holds a folder or other item, not a plain file, named " + CatalogTickInstall.IntentFileName + ".");
            Directory.Delete(intent);
            record.Pending.Replacing.Add(new CatalogReplacingRow
            {
                File = id + "/" + CatalogTickInstall.FileName,
                Backup = "." + CatalogTickInstall.FileName + ".0123456789abcdef0123456789abcdef.replaced",
                OldSha256 = new string('a', 64), NewSha256 = new string('b', 64),
            });
            File.WriteAllBytes(recordFile, CatalogTickInstall.Serialize(record));
            ok &= CardSays(id, "a whole record listing an unfinished replace",
                whole + "it lists a replace of the companion's files that did not finish.");
            record.Pending.Replacing.Clear();
            File.WriteAllBytes(recordFile, CatalogTickInstall.Serialize(record));
            File.WriteAllText(marker, "conflict");
            File.Delete(recordFile);
            ok &= CardSays(id, "no record, an item at the conflict marker name",
                "The app found no installation record; its folder holds an item named " + CatalogTickInstall.ConflictFileName + ".");
            File.Delete(marker);
            // The intent's look reads its state, so each is said as observed: a file, a folder, a name the app could not read
            // (a failed open shows only that, not that an item is there).
            File.WriteAllText(intent, "{ an intent }");
            ok &= CardSays(id, "no record, a file at the intent name",
                "The app found no installation record; its folder holds a file named " + CatalogTickInstall.IntentFileName + ".");
            using (new FileStream(intent, FileMode.Open, FileAccess.Read, FileShare.None))
                ok &= CardSays(id, "no record, a held item at the intent name",
                    "The app found no installation record, and could not read what is at " + CatalogTickInstall.IntentFileName + ".");
            File.Delete(intent);
            Directory.CreateDirectory(intent);
            ok &= CardSays(id, "no record, a folder at the intent name",
                "The app found no installation record; its folder holds a folder or other item, not a plain file, named " + CatalogTickInstall.IntentFileName + ".");
            Directory.Delete(intent);
            Directory.CreateDirectory(recordFile);
            ok &= CardSays(id, "a folder at the record name",
                "A folder or other item occupies " + CatalogTickInstall.RecordFileName + ", where the app expects its installation record.");
            Directory.Delete(recordFile);
            File.WriteAllText(recordFile, "{");
            ok &= CardSays(id, "damaged record", "The app's installation record is damaged.");
            using (new FileStream(recordFile, FileMode.Open, FileAccess.Read, FileShare.None))
                ok &= CardSays(id, "unreadable record", "The app could not read its installation record.");

            // Start with a real main file. Stop the removal at the stamp, after the main file goes:
            // DiffNew must now offer the companion and RenderAvailable must show the pending removal on its card.
            foreach (string operation in new[] { "uninstall", "cancel" })
            {
                bool cancel = operation == "cancel";
                string entry = "dp-wpf-cat-available-" + operation;
                TickInstallOutcome setup = runTo(entry, cancel ? "commit" : null);
                string main = Path.Combine(library, entry, CatalogTickInstall.FileName);
                RenderEntry(entry);
                bool installed = File.Exists(main) && grid.Children.Count == 0 && (cancel ? setup.Error != null : setup.Complete);
                const string stop = "stopped at the stamp after removing the main file";
                var seams = new CatalogSeams
                {
                    BeforeAct = (action, file) =>
                    {
                        if (action == "remove" && file == entry + "/" + CatalogTickInstall.StampFileName)
                            throw new IOException(stop);
                    },
                };
                TickInstallOutcome removal = cancel
                    ? CatalogTickInstall.Cancel(entry, CatalogTickInstall.CardToken(entry, library), library, seams)
                    : CatalogTickInstall.Uninstall(entry, entry, library, question => true, seams);
                ok &= CardSays(entry, "unfinished " + operation, cancel
                    ? "The app did not finish cleaning up after a cancellation." : "An earlier uninstall did not finish.",
                    installed && removal.Error == stop && !File.Exists(main));
            }

            // Reconciliation at the merge: the Available grid is already on screen, offering another entry, when the real
            // "Remove what it left" button of a first install stopped at its commit is clicked. Nothing here redraws Available
            // after the click: the grid read afterwards is the one the click left, and it now offers the entry Cancel removed,
            // with the Cancel's own status line.
            const string cancelled = "dp-wpf-cat-available-cancelled", other = "dp-wpf-cat-available-other";
            TickInstallOutcome stopped = runTo(cancelled, "commit");
            string cancelledDir = Path.Combine(library, cancelled);
            catalog.Pets.Clear();
            catalog.Pets.Add(new CatalogCompanion { Id = other, Name = other });
            catalog.Pets.Add(new CatalogCompanion { Id = cancelled, Name = cancelled });
            render.Invoke(pane, new object[] { diff.Invoke(pane, null) });
            Func<List<string>> offered = delegate
            {
                var names = new List<string>();
                foreach (UIElement card in grid.Children)
                {
                    List<string> text = TextOf(card);
                    if (ButtonsIn(card).Contains("Download") && text.Count > 0) names.Add(text[0]);
                }
                return names;
            };
            List<string> before = offered();
            paneType.GetMethod("Reload", fields).Invoke(pane, null);
            var installedGrid = (Panel)paneType.GetField("_grid", fields).GetValue(pane);
            var status = (TextBlock)paneType.GetField("_status", fields).GetValue(pane);
            Button cancelButton = null;
            foreach (UIElement child in installedGrid.Children)
                if (child is Border && TextOf(child).Exists(t => t.IndexOf("“" + cancelled + "”", StringComparison.Ordinal) >= 0))
                    cancelButton = FirstButton(child);
            bool clicked = cancelButton != null && Equals(cancelButton.Content, "Remove what it left");
            if (clicked) cancelButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            List<string> after = offered();
            string expectedStatus = "Removed what the unfinished download of “" + cancelled + "” left.";
            ok &= Check(sb, "available catalog card: the unfinished card's real Cancel button refreshes the Available grid already on screen (" +
                string.Join(", ", before) + " -> " + string.Join(", ", after) + "; " + status.Text + ")",
                stopped.Error != null && before.Count == 1 && before[0] == other && clicked && !Directory.Exists(cancelledDir) &&
                after.Count == 2 && after.Contains(other) && after.Contains(cancelled) && grid.Visibility == Visibility.Visible &&
                status.Text == expectedStatus);
            return ok;
        }

        /// <summary>The text of every Button under <paramref name="root"/>, by the logical tree (headless: no template).</summary>
        private static List<string> ButtonsIn(DependencyObject root)
        {
            var found = new List<string>();
            if (root == null) return found;
            var button = root as Button;
            if (button != null && button.Content is string) found.Add((string)button.Content);
            foreach (object child in LogicalTreeHelper.GetChildren(root))
            {
                var d = child as DependencyObject;
                if (d != null) found.AddRange(ButtonsIn(d));
            }
            return found;
        }

        /// <summary>The first Button under <paramref name="root"/>, by the logical tree, or null.</summary>
        private static Button FirstButton(DependencyObject root)
        {
            if (root == null) return null;
            var button = root as Button;
            if (button != null) return button;
            foreach (object child in LogicalTreeHelper.GetChildren(root))
            {
                Button found = FirstButton(child as DependencyObject);
                if (found != null) return found;
            }
            return null;
        }

        private static TextBox FirstTextBox(DependencyObject root)
        {
            if (root == null) return null;
            var box = root as TextBox;
            if (box != null) return box;
            foreach (object child in LogicalTreeHelper.GetChildren(root))
            {
                TextBox found = FirstTextBox(child as DependencyObject);
                if (found != null) return found;
            }
            return null;
        }
    }
}
