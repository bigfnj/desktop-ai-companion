using System;
using System.IO;
using System.Reflection;
using System.Text;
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
                string expected = "Nothing was removed: the catalog record for " + sibling + " could not be read.";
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
                ok &= Check(sb, "catalog uninstall (pane): an unreadable sibling record explains the refusal before and after confirmation",
                    madeLink && beforeQuestion && questions == 1 && heldRecord != null && removals == 0 && status.Text == expected &&
                    Directory.Exists(link) && File.ReadAllText(sentinel) == "link target");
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
    }
}
