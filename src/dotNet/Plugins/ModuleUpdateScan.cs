using System;
using System.Collections.Generic;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.Plugins
{
    /// <summary>One installed module the catalog offers a newer build of.</summary>
    internal sealed class ModuleUpdateOffer
    {
        public CatalogModule Offered;
        public string InstalledVersion;

        public string Name { get { return Offered != null ? (Offered.Name ?? Offered.Id) : ""; } }
        public string OfferedVersion { get { return Offered != null ? Offered.Version : ""; } }
        /// <summary>The catalog id. Name is for prose and can be null or duplicated; this is the key.</summary>
        public string Id { get { return Offered != null ? (Offered.Id ?? "") : ""; } }
    }

    /// <summary>
    /// Decides whether the catalog is offering something newer than what is installed. One implementation so
    /// the Modules pane's Update button and the weekly background check can never disagree about what counts
    /// as an update — a version rule that differs between "the badge" and "the check" is how a user ends up
    /// being told about an update they cannot see, or vice versa.
    /// </summary>
    internal static class ModuleUpdateScan
    {
        /// <summary>
        /// The catalog entry for <paramref name="moduleId"/> when it is strictly newer than
        /// <paramref name="installedVersion"/>, else null. BOTH versions must parse: an unparseable version on
        /// either side offers nothing rather than guessing, because the failure mode of guessing is an update
        /// offer that never goes away no matter how often the user accepts it.
        /// </summary>
        internal static CatalogModule FindUpdate(RemoteCatalog catalog, string moduleId, string installedVersion)
        {
            if (catalog == null || catalog.Modules == null || string.IsNullOrWhiteSpace(moduleId)) return null;
            Version installed;
            if (!Version.TryParse((installedVersion ?? "").Trim(), out installed)) return null;
            foreach (CatalogModule m in catalog.Modules)
            {
                if (m == null || !string.Equals(m.Id, moduleId, StringComparison.OrdinalIgnoreCase)) continue;
                Version offered;
                if (!Version.TryParse((m.Version ?? "").Trim(), out offered)) return null;
                return Padded(offered) > Padded(installed) ? m : null;
            }
            return null;
        }

        /// <summary>
        /// The version with an absent build or revision read as 0, as the app's own comparer reads it
        /// (AppUpdateCheck.ParseVersion). System.Version reads an absent component as -1, so 1.2.0.0 compared newer than
        /// 1.2.0 and 1.2.0 newer than 1.2, and a catalog entry spelt with one more part than the module reports was offered
        /// for ever: accepting it installs a module reporting the same version (marathon 2026-12-01, F-A43).
        /// </summary>
        private static Version Padded(Version v)
        {
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build), Math.Max(0, v.Revision));
        }

        /// <summary>
        /// Every loaded module the catalog can upgrade TO A BUILD THIS HOST CAN RUN. Loaded, not on-disk: the
        /// comparison needs the version a module actually REPORTS, and a folder sitting there pending a restart
        /// has no reportable version yet.
        ///
        /// The host question is asked here, through <see cref="ModuleHostRequirement.IsSatisfied"/> with the
        /// caller's <paramref name="hostVersion"/>, the way the loader asks it (N-modules-update-all-01). The
        /// weekly balloon used to announce an update whose MinHostVersion this host cannot satisfy, while the
        /// Modules pane (UpdateOfferFor) asked the loader's question and said "needs a newer app" instead, so the
        /// notification and the pane disagreed about the same module, and the click it asked for led to a row
        /// with nothing to press. The pane keeps its own call to IsSatisfied on <see cref="FindUpdate"/>'s answer
        /// because it SHOWS the refused update with its reason; this list is what may be announced. An update left
        /// out goes to <paramref name="needsNewerApp"/> (when given) as "Name version: reason", for the log.
        /// </summary>
        internal static List<ModuleUpdateOffer> FindUpdates(
            RemoteCatalog catalog, IEnumerable<IModule> loadedModules, string hostVersion, List<string> needsNewerApp)
        {
            int unreadable;
            return FindUpdates(catalog, loadedModules, hostVersion, needsNewerApp, out unreadable);
        }

        /// <summary>As above, counting in <paramref name="unreadable"/> the loaded modules whose metadata getter threw (F-A38
        /// rework). Such a scan is INCOMPLETE, as one with a refused catalog entry is: the weekly caller announces what it
        /// found but does not stamp the week, so the next tick asks again once the module can say what it is.</summary>
        internal static List<ModuleUpdateOffer> FindUpdates(
            RemoteCatalog catalog, IEnumerable<IModule> loadedModules, string hostVersion, List<string> needsNewerApp,
            out int unreadable)
        {
            return FindUpdates(catalog, loadedModules, hostVersion, needsNewerApp, out unreadable, null, null);
        }

        /// <summary>
        /// As above, leaving out a module whose update is ALREADY STAGED (N-audit-1201-F-C08): <paramref name="isStaged"/> is
        /// asked about the folder <paramref name="folderOf"/> says the module loaded from (its declared id when that is null),
        /// because the pane marks and asks IsStaged by the folder, and a module may load from a folder not named after its id.
        /// The weekly check passes PendingModuleUpdates.IsStaged and the pane's LoadedFolderOf: it announced an update the pane
        /// showed as "staged and applies at the next restart" with nothing to press, after a declined restart and, every week,
        /// after a swap that failed at launch (N-audit-1201-F-V02). Null <paramref name="isStaged"/> leaves nothing out.
        /// </summary>
        internal static List<ModuleUpdateOffer> FindUpdates(
            RemoteCatalog catalog, IEnumerable<IModule> loadedModules, string hostVersion, List<string> needsNewerApp,
            out int unreadable, Func<string, bool> isStaged, Func<IModule, string> folderOf)
        {
            unreadable = 0;
            var offers = new List<ModuleUpdateOffer>();
            if (catalog == null || loadedModules == null) return offers;
            foreach (IModule module in loadedModules)
            {
                // Read once, inside this module's own try (marathon 2026-12-01, F-A38): Info is a third-party getter, and one
                // that threw after admission aborted the whole weekly scan, so every other module lost its offer too.
                ModuleInfo info;
                try { info = module == null ? null : module.Info; }
                catch { unreadable++; continue; }
                if (info == null) continue;
                if (isStaged != null && StagedFolder(module, info, isStaged, folderOf)) continue;
                CatalogModule newer = FindUpdate(catalog, info.Id, info.Version);
                if (newer == null) continue;
                var offer = new ModuleUpdateOffer { Offered = newer, InstalledVersion = info.Version };
                string requirement;
                if (!ModuleHostRequirement.IsSatisfied(hostVersion, newer.MinHostVersion, out requirement))
                {
                    if (needsNewerApp != null) needsNewerApp.Add(offer.Name + " " + offer.OfferedVersion + ": " + requirement);
                    continue;
                }
                offers.Add(offer);
            }
            return offers;
        }

        /// <summary>Whether the update of the folder <paramref name="module"/> loaded from is staged. A lookup or a query that
        /// throws counts as not staged: the offer is then announced, as before this filter.</summary>
        private static bool StagedFolder(IModule module, ModuleInfo info, Func<string, bool> isStaged, Func<IModule, string> folderOf)
        {
            try
            {
                string folder = folderOf != null ? folderOf(module) : null;
                if (string.IsNullOrWhiteSpace(folder)) folder = (info.Id ?? "").Trim();
                return folder.Length > 0 && isStaged(folder);
            }
            catch { return false; }
        }

        // Encode and Decode were REMOVED 2026-09-17, together with the settings key they existed to
        // write. Their own doc comment gave the purpose: "for caching the last answer so a pane can
        // render it without a network round trip" -- and no pane ever read it. Both the key
        // (moduleUpdateOffers) and the getter had zero readers, so the format, its round-trip and its
        // six assertions were all serving a value nothing consumed.
        //
        // "Render the last known offers with no network" is a real FEATURE and it is filed as one in
        // docs/IDEAS.md. If it gets built, these two are in git history at this commit rather than
        // gone -- which is cheaper than keeping a serialisation format alive against the possibility.


        /// <summary>"AI Brain 1.1.1" / "AI Brain 1.1.1 and Fortunes 1.2.0" — for a notification line.</summary>
        internal static string Describe(IList<ModuleUpdateOffer> offers)
        {
            if (offers == null || offers.Count == 0) return "";
            var parts = new List<string>(offers.Count);
            foreach (ModuleUpdateOffer o in offers) parts.Add(o.Name + " " + o.OfferedVersion);
            if (parts.Count == 1) return parts[0];
            if (parts.Count == 2) return parts[0] + " and " + parts[1];
            return string.Join(", ", parts.ToArray(), 0, parts.Count - 1) + " and " + parts[parts.Count - 1];
        }
    }
}
