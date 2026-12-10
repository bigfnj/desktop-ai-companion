using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using DesktopAICompanion.Plugins;
using DesktopAICompanion.Wpf;

namespace DesktopAICompanion
{
    internal static partial class WpfOptionsSelfTest
    {
        private static bool RemovalRefusalLegs(StringBuilder sb, CompanionsPaneControl pane, TextBlock status,
            MethodInfo uninstall, string previousLibrary, byte[] bytes)
        {
            const string plain = "identity-check", linkId = "linked-companion", sibling = "catalog-neighbor";
            string library = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(previousLibrary), "refusal-library")).FullName;
            string selected = Directory.CreateDirectory(Path.Combine(library, plain)).FullName;
            string neighbor = Directory.CreateDirectory(Path.Combine(library, sibling)).FullName;
            string target = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(library), "refusal-target")).FullName;
            string main = Path.Combine(selected, "animations.xml"), sentinel = Path.Combine(target, "keep.txt");
            File.WriteAllBytes(main, bytes);
            File.WriteAllText(sentinel, "link target");
            string link = Path.Combine(library, linkId);
            var oldAsk = CompanionsPaneControl.AskSeam;
            var oldRemove = CompanionsPaneControl.RemoveFromScreenSeam;
            var oldIdentity = CompanionManagerBridge.AlternateInspectedIdentityForSelfTest;
            FileStream heldRecord = null;
            bool madeLink = false, ok = true;
            try
            {
                AppPaths.LibraryOverrideForSelfTest = library;
                int questions = 0, removals = 0, identityChecks = 0;
                CompanionsPaneControl.AskSeam = delegate { questions++; return true; };
                var stopBeforeDelete = new InvalidOperationException("Stopped at the private fixture's removal callback.");
                CompanionsPaneControl.RemoveFromScreenSeam = delegate
                {
                    removals++;
                    throw stopBeforeDelete;
                };
                // Both folders stay in place. Supply the other folder's real file identity only to the comparison.
                string first = CatalogFiles.IdentityAt(selected, true), second = CatalogFiles.IdentityAt(neighbor, true);
                string observed = null, inspected = second;
                string BridgeRefusal()
                {
                    if (first == null) return "The private folder supplied no identity.";
                    try { return CompanionManagerBridge.DeletePlainFolder(plain, library, CompanionsPaneControl.RemoveFromScreenSeam, first); }
                    catch (InvalidOperationException ex) when (ReferenceEquals(ex, stopBeforeDelete)) { return null; }
                }
                CompanionManagerBridge.AlternateInspectedIdentityForSelfTest = delegate (string id, string identity)
                {
                    if (id != plain) return null;
                    identityChecks++;
                    observed = identity;
                    return inspected;
                };
                const string changed = "the companion folder changed while its catalog ownership was being checked. Uninstall it again";
                bool directRefused = BridgeRefusal() == changed && identityChecks == 1 && observed == first && questions == 0 && removals == 0;
                uninstall.Invoke(pane, new object[] { plain, "Personal" });
                bool paneRefused = questions == 1 && removals == 0 && identityChecks == 2 && status.Text == "Nothing was removed: " + changed + ".";
                // The paired direct control must reach the throwing callback for matching ids, without deleting the fixture.
                inspected = first;
                bool matched = BridgeRefusal() == null && removals == 1 && identityChecks == 3 && questions == 1;
                ok &= Check(sb, "catalog uninstall (pane): a different inspected folder identity refuses removal before any screen change",
                    first != null && second != null && first != second && directRefused && paneRefused && matched && File.Exists(main));
                CompanionManagerBridge.AlternateInspectedIdentityForSelfTest = oldIdentity;

                // Keep the selected link and its target fixed. Only this private sibling's record becomes unreadable.
                madeLink = CatalogTickVariantSelfTest.MakeJunction(link, target);
                var record = new CatalogInstallRecord { Entry = sibling };
                record.Released.Add("another-companion");
                string recordPath = Path.Combine(neighbor, CatalogTickInstall.RecordFileName);
                File.WriteAllBytes(recordPath, CatalogTickInstall.Serialize(record));
                // N-pane-uninstall-sibling-refusal-context-01: the selected companion, the sibling being checked and why, then
                // the observed reason. Literal, so a change to the wording's one builder cannot move the expectation with it.
                string expected = "Nothing was removed: before removing " + linkId + ", the app checks whether another catalog entry owns it, " +
                    "and it could not check " + sibling + ": the catalog record for " + sibling + " could not be read.";
                questions = 0;
                removals = 0;
                CompanionsPaneControl.AskSeam = delegate { questions++; return false; };
                using (File.Open(recordPath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    status.Text = "";
                    if (madeLink) uninstall.Invoke(pane, new object[] { linkId, "Personal link" });
                }
                bool beforeQuestion = questions == 0 && removals == 0 && status.Text == expected;

                questions = 0;
                CompanionsPaneControl.AskSeam = delegate
                {
                    questions++;
                    heldRecord = File.Open(recordPath, FileMode.Open, FileAccess.Read, FileShare.None);
                    return true;
                };
                status.Text = "";
                if (madeLink) uninstall.Invoke(pane, new object[] { linkId, "Personal link" });
                string afterQuestion = status.Text;
                bool recordHeld = heldRecord != null;
                heldRecord?.Dispose();
                heldRecord = null;
                ok &= Check(sb, "catalog uninstall (pane): an unreadable sibling record explains the refusal before and after confirmation (" +
                    afterQuestion + ")",
                    madeLink && beforeQuestion && questions == 1 && recordHeld && removals == 0 && afterQuestion == expected &&
                    Directory.Exists(link) && File.ReadAllText(sentinel) == "link target");

                // The sibling FOLDER held by another program, unshared, rather than its record: the same names and why, then
                // the hold's own reason, before the question and when it first arises during it.
                const string heldPrefix = "Nothing was removed: before removing " + linkId + ", the app checks whether another catalog entry owns it, " +
                    "and it could not check " + sibling + ": ";
                questions = 0;
                removals = 0;
                CompanionsPaneControl.AskSeam = delegate { questions++; return false; };
                // The reason a held folder gives, observed by opening it here while it is held, once per timing: the shown
                // status must carry exactly that reason, not any nonempty text (review finding 3).
                string ObservedHoldReason()
                {
                    CatalogFolderOpen probe = CatalogFiles.OpenFolder(library, sibling);
                    using (probe.Folder) return probe.Folder == null ? probe.Reason ?? "" : "(the held folder opened)";
                }
                string heldBefore, reasonBefore;
                using (CatalogTickVariantSelfTest.HoldFolderUnshared(neighbor))
                {
                    reasonBefore = ObservedHoldReason();
                    status.Text = "";
                    if (madeLink) uninstall.Invoke(pane, new object[] { linkId, "Personal link" });
                    heldBefore = status.Text;
                }
                bool heldBeforeQuestion = questions == 0 && removals == 0;
                Microsoft.Win32.SafeHandles.SafeFileHandle heldFolder = null;
                string reasonDuring = null;
                CompanionsPaneControl.AskSeam = delegate
                {
                    questions++;
                    heldFolder = CatalogTickVariantSelfTest.HoldFolderUnshared(neighbor);
                    reasonDuring = ObservedHoldReason();
                    return true;
                };
                string heldAfter;
                try
                {
                    status.Text = "";
                    if (madeLink) uninstall.Invoke(pane, new object[] { linkId, "Personal link" });
                    heldAfter = status.Text;
                }
                finally { heldFolder?.Dispose(); }
                bool Named(string said, string reason)
                {
                    return !string.IsNullOrEmpty(reason) && said == heldPrefix + reason + ".";
                }
                ok &= Check(sb, "catalog uninstall (pane): a sibling folder that cannot be held is refused naming the selected companion and the sibling, with the observed reason, before and after confirmation (" +
                    heldBefore + " | " + heldAfter + " | observed: " + reasonBefore + " | " + reasonDuring + ")",
                    madeLink && heldBeforeQuestion && Named(heldBefore, reasonBefore) && questions == 1 && heldFolder != null && removals == 0 &&
                    Named(heldAfter, reasonDuring) && Directory.Exists(link) && File.ReadAllText(sentinel) == "link target");
            }
            finally
            {
                heldRecord?.Dispose();
                CompanionManagerBridge.AlternateInspectedIdentityForSelfTest = oldIdentity;
                CompanionsPaneControl.AskSeam = oldAsk;
                CompanionsPaneControl.RemoveFromScreenSeam = oldRemove;
                AppPaths.LibraryOverrideForSelfTest = previousLibrary;
                if (madeLink) Directory.Delete(link, false);
            }
            return ok;
        }

        internal const string StaleCardLabel =
            "catalog uninstall (pane): a stale card whose folder is gone leaves the grid when its Uninstall is refused on a sibling check";

        /// <summary>
        /// N-pane-uninstall-missing-card-refresh-01. A plain library companion is painted as an Installed card with an Uninstall
        /// button; its folder is then removed behind the pane, and a sibling catalog entry's record is held unshared so the
        /// ownership check cannot conclude. The actual Uninstall button is clicked. The refusal used to return without listing
        /// again, so the card of a companion that no longer exists stayed on screen. Required: the stale card is gone from the
        /// grid, the status says nothing was removed and names the sibling whose record could not be read, nothing was asked
        /// or taken off screen, and the sibling's record keeps its bytes.
        /// </summary>
        private static bool StaleCardRefusalLeg(StringBuilder sb, CompanionsPaneControl pane, TextBlock status, string previousLibrary,
            byte[] bytes)
        {
            const string stale = "stale-companion", sibling = "stale-neighbor";
            string library = Path.Combine(Path.GetDirectoryName(previousLibrary), "stale-library");
            var oldAsk = CompanionsPaneControl.AskSeam;
            var oldRemove = CompanionsPaneControl.RemoveFromScreenSeam;
            Type paneType = typeof(CompanionsPaneControl);
            bool ok;
            try
            {
                string selected = Directory.CreateDirectory(Path.Combine(library, stale)).FullName;
                string neighbor = Directory.CreateDirectory(Path.Combine(library, sibling)).FullName;
                File.WriteAllBytes(Path.Combine(selected, "animations.xml"), bytes);
                var record = new CatalogInstallRecord { Entry = sibling };
                record.Released.Add("another-companion");
                string recordPath = Path.Combine(neighbor, CatalogTickInstall.RecordFileName);
                byte[] recordBytes = CatalogTickInstall.Serialize(record);
                File.WriteAllBytes(recordPath, recordBytes);
                AppPaths.LibraryOverrideForSelfTest = library;
                int questions = 0, removals = 0;
                CompanionsPaneControl.AskSeam = delegate { questions++; return false; };
                CompanionsPaneControl.RemoveFromScreenSeam = delegate { removals++; };
                var grid = (Panel)paneType.GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pane);
                paneType.GetMethod("Reload", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pane, null);
                List<Button> painted = UninstallButtonsIn(grid);
                Directory.Delete(selected, true);
                string said;
                using (File.Open(recordPath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    status.Text = "";
                    if (painted.Count == 1)
                        painted[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    said = status.Text;
                }
                int left = UninstallButtonsIn(grid).Count;
                ok = Check(sb, StaleCardLabel + " (" + painted.Count + " Uninstall card(s) painted, " + left + " after the click; asked " +
                    questions + ", taken off screen " + removals + "; said '" + said + "')",
                    painted.Count == 1 && left == 0 && questions == 0 && removals == 0 &&
                    said.StartsWith("Nothing was removed: ", StringComparison.Ordinal) &&
                    said.Contains(sibling, StringComparison.Ordinal) && said.Contains("could not be read", StringComparison.Ordinal) &&
                    File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(recordBytes));
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXC: " + StaleCardLabel + ": " + (ex.InnerException ?? ex).GetType().Name + ": " + (ex.InnerException ?? ex).Message);
                ok = false;
            }
            finally
            {
                CompanionsPaneControl.AskSeam = oldAsk;
                CompanionsPaneControl.RemoveFromScreenSeam = oldRemove;
                AppPaths.LibraryOverrideForSelfTest = previousLibrary;
                try { if (Directory.Exists(library)) Directory.Delete(library, true); }
                catch (IOException ex) { sb.AppendLine("EXC: " + StaleCardLabel + " cleanup: " + ex.Message); ok = false; }
                catch (UnauthorizedAccessException ex) { sb.AppendLine("EXC: " + StaleCardLabel + " cleanup: " + ex.Message); ok = false; }
            }
            return ok;
        }

        internal const string DeniedFolderLabel =
            "catalog uninstall (pane): hostfu-1209 D1 a refused Uninstall whose folder the look is denied keeps its card and the refusal, and lists nothing again";
        internal const string AbsentFolderLabel =
            "catalog uninstall (pane): hostfu-1209 D2 WITNESS a refused Uninstall whose folder the look finds absent lists again: the card goes, the refusal stays";

        /// <summary>
        /// N-companions-denied-folder-refresh-01 (hostfu-1209). As the stale-card leg above: a plain companion painted with an
        /// Uninstall button, its folder then removed behind the pane, and a sibling record held unshared so the Uninstall is
        /// refused. Whether the folder is gone is answered by the pane's private look (PathLookSeam), deterministically: D1
        /// throws what a look denied by Windows throws (UnauthorizedAccessException), D2 what a look at nothing throws
        /// (FileNotFoundException). Directory.Exists and File.Exists answer false for both, which is why the folder is removed
        /// on disk in both legs: put back, those probes list the denied case again. Required: D1 keeps the same card object
        /// (no relisting) and the refusal on the status line, and the look was asked about the selected folder; D2 lists again,
        /// the card goes, and the refusal stays. In both, nothing is asked or taken off the screen and the sibling's record
        /// keeps its bytes. D2 does not require the look (it is printed), so the two old probes fail D1 alone.
        /// </summary>
        private static bool DeniedFolderRefusalLegs(StringBuilder sb, CompanionsPaneControl pane, TextBlock status, string previousLibrary,
            byte[] bytes)
        {
            bool ok = true;
            foreach (bool denied in new[] { true, false })
            {
                string label = denied ? DeniedFolderLabel : AbsentFolderLabel;
                string stale = denied ? "denied-companion" : "absent-companion", sibling = denied ? "denied-neighbor" : "absent-neighbor";
                string library = Path.Combine(Path.GetDirectoryName(previousLibrary), denied ? "denied-library" : "absent-library");
                var oldAsk = CompanionsPaneControl.AskSeam;
                var oldRemove = CompanionsPaneControl.RemoveFromScreenSeam;
                var oldLook = CompanionsPaneControl.PathLookSeam;
                Type paneType = typeof(CompanionsPaneControl);
                try
                {
                    string selected = Directory.CreateDirectory(Path.Combine(library, stale)).FullName;
                    string neighbor = Directory.CreateDirectory(Path.Combine(library, sibling)).FullName;
                    File.WriteAllBytes(Path.Combine(selected, "animations.xml"), bytes);
                    var record = new CatalogInstallRecord { Entry = sibling };
                    record.Released.Add("another-companion");
                    string recordPath = Path.Combine(neighbor, CatalogTickInstall.RecordFileName);
                    byte[] recordBytes = CatalogTickInstall.Serialize(record);
                    File.WriteAllBytes(recordPath, recordBytes);
                    AppPaths.LibraryOverrideForSelfTest = library;
                    int questions = 0, removals = 0, looks = 0;
                    CompanionsPaneControl.AskSeam = delegate { questions++; return false; };
                    CompanionsPaneControl.RemoveFromScreenSeam = delegate { removals++; };
                    CompanionsPaneControl.PathLookSeam = delegate (string path)
                    {
                        if (!string.Equals(Path.GetFullPath(path), selected, StringComparison.OrdinalIgnoreCase)) { File.GetAttributes(path); return; }
                        looks++;
                        if (denied) throw new UnauthorizedAccessException("Access to the path '" + path + "' is denied.");
                        throw new FileNotFoundException("Could not find file '" + path + "'.", path);
                    };
                    var grid = (Panel)paneType.GetField("_grid", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pane);
                    paneType.GetMethod("Reload", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(pane, null);
                    List<Button> painted = UninstallButtonsIn(grid);
                    Directory.Delete(selected, true);
                    string said;
                    using (File.Open(recordPath, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        status.Text = "";
                        if (painted.Count == 1)
                            painted[0].RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        said = status.Text;
                    }
                    List<Button> after = UninstallButtonsIn(grid);
                    bool sameCard = painted.Count == 1 && after.Count == 1 && ReferenceEquals(painted[0], after[0]);
                    bool refused = said.StartsWith("Nothing was removed: ", StringComparison.Ordinal) && said.Contains(sibling, StringComparison.Ordinal) &&
                        said.Contains("could not be read", StringComparison.Ordinal);
                    bool rows = denied ? sameCard : painted.Count == 1 && after.Count == 0;
                    ok &= Check(sb, label + " (" + painted.Count + " Uninstall card(s) painted, " + after.Count + " after the click, same card " + sameCard +
                        "; looked " + looks + "; asked " + questions + ", taken off screen " + removals + "; said '" + said + "')",
                        rows && refused && (!denied || looks == 1) && questions == 0 && removals == 0 &&
                        File.ReadAllBytes(recordPath).AsSpan().SequenceEqual(recordBytes));
                }
                catch (Exception ex)
                {
                    sb.AppendLine("EXC: " + label + ": " + (ex.InnerException ?? ex).GetType().Name + ": " + (ex.InnerException ?? ex).Message);
                    ok = false;
                }
                finally
                {
                    CompanionsPaneControl.AskSeam = oldAsk;
                    CompanionsPaneControl.RemoveFromScreenSeam = oldRemove;
                    CompanionsPaneControl.PathLookSeam = oldLook;
                    AppPaths.LibraryOverrideForSelfTest = previousLibrary;
                    try { if (Directory.Exists(library)) Directory.Delete(library, true); }
                    catch (IOException ex) { sb.AppendLine("EXC: " + label + " cleanup: " + ex.Message); ok = false; }
                    catch (UnauthorizedAccessException ex) { sb.AppendLine("EXC: " + label + " cleanup: " + ex.Message); ok = false; }
                }
            }
            return ok;
        }

        /// <summary>Every Button reading "Uninstall" under <paramref name="root"/>, by the logical tree.</summary>
        private static List<Button> UninstallButtonsIn(DependencyObject root)
        {
            var found = new List<Button>();
            if (root == null) return found;
            var button = root as Button;
            if (button != null && button.Content as string == "Uninstall") found.Add(button);
            foreach (object child in LogicalTreeHelper.GetChildren(root))
            {
                var d = child as DependencyObject;
                if (d != null) found.AddRange(UninstallButtonsIn(d));
            }
            return found;
        }
    }
}
