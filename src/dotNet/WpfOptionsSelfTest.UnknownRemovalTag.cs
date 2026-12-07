using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows.Controls;

namespace DesktopAICompanion
{
    internal static partial class WpfOptionsSelfTest
    {
        private static bool UnknownRemovalTagLeg(StringBuilder sb, Wpf.CompanionsPaneControl pane, TextBlock status,
            MethodInfo uninstall, string library, string id, string sentinel, bool madeJunction)
        {
            const string witness = "catalog uninstall (pane): an unsupported reparse tag is unsafe and leaves the link and target untouched without asking";
            if (!madeJunction) return Check(sb, witness, false);
            string originalIdentity;
            using (CatalogFolder original = CatalogFiles.OpenFolder(library, id, CatalogFolderAccess.ConfirmRemoval).Folder)
                originalIdentity = original?.IsDirectoryLink == true ? original.Identity : null;

            var previousAsk = Wpf.CompanionsPaneControl.AskSeam;
            var previousRemove = Wpf.CompanionsPaneControl.RemoveFromScreenSeam;
            string previousPath = CatalogFiles.UnsupportedRemovalTagPathForSelfTest;
            int questions = 0, removals = 0;
            bool classifiedUnsafe;
            try
            {
                // The fixture owns an ordinary junction. Only the observed tag changes, after the kernel query succeeds.
                CatalogFiles.UnsupportedRemovalTagPathForSelfTest = Path.Combine(library, id);
                CatalogFolderOpen probe = CatalogFiles.OpenFolder(library, id, CatalogFolderAccess.ProbeRemoval);
                using (probe.Folder)
                    classifiedUnsafe = probe.Result == CatalogActResult.Unsafe && probe.Folder == null;

                Wpf.CompanionsPaneControl.AskSeam = delegate { questions++; return false; };
                Wpf.CompanionsPaneControl.RemoveFromScreenSeam = delegate { removals++; };
                status.Text = string.Empty;
                uninstall.Invoke(pane, new object[] { id, "Personal" });
            }
            finally
            {
                CatalogFiles.UnsupportedRemovalTagPathForSelfTest = previousPath;
                Wpf.CompanionsPaneControl.AskSeam = previousAsk;
                Wpf.CompanionsPaneControl.RemoveFromScreenSeam = previousRemove;
            }

            using (CatalogFolder remaining = CatalogFiles.OpenFolder(library, id, CatalogFolderAccess.ConfirmRemoval).Folder)
                return Check(sb, witness,
                    classifiedUnsafe && questions == 0 && removals == 0 &&
                    status.Text == "Nothing was removed: the companion folder has an unsupported reparse tag." &&
                    originalIdentity != null && remaining?.IsDirectoryLink == true && remaining.Identity == originalIdentity &&
                    File.Exists(sentinel) && File.ReadAllText(sentinel) == "personal files");
        }
    }
}
