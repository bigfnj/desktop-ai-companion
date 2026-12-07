using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace DesktopAICompanion
{
    /// <summary>How an installed pet compares to the catalog's current copy of it.</summary>
    internal enum CompanionFreshness
    {
        /// <summary>Not in the writable library at all: a download, not an update.</summary>
        NotInstalled,
        /// <summary>Byte-identical to the catalog. Nothing to do.</summary>
        UpToDate,
        /// <summary>The catalog moved on and the local copy is untouched since it was installed, so replacing
        /// it loses nothing.</summary>
        UpdateAvailable,
        /// <summary>Differs from the catalog AND from what was installed, so the user (or an authoring tool)
        /// changed it. Still offered, but replacing it discards their work and has to say so.</summary>
        LocallyModified,
        /// <summary>Differs from the catalog, and there is no record of what was installed -- a pet placed by
        /// hand, installed by a build older than the provenance stamp, or authored in Companion Studio. Cannot be
        /// told apart from LocallyModified, so it is treated the same way rather than assumed safe.</summary>
        UnknownProvenance,
        /// <summary>An install, update or removal of this catalog entry's tick pack did not finish: its record
        /// (CatalogTickInstall.RecordFileName) is still open. Nothing was lost, and updating finishes it
        /// (N-shipped-shimeji-tick-01).</summary>
        Incomplete,
        /// <summary>A library copy of this entry's pack that the catalog did not install (Companion Studio's, or a hand
        /// copy) holds one of its members, so the app may run that copy instead. Updating asks before replacing it.</summary>
        Shadowed,
        /// <summary>The catalog read the record and found invalid content.</summary>
        RecordDamaged,
        /// <summary>One of the entry's files could not be read (locked, denied), so whether it is current is unknown.</summary>
        Unreadable,
        /// <summary>The installed record reads whole but a replacement is unresolved.</summary>
        RecordInConflict,
        /// <summary>The catalog found no canonical record and another item of its record family blocks this update.</summary>
        RecordMissing,
        /// <summary>A directory, link or other non-file occupies a name reserved for catalog metadata.</summary>
        RecordNameOccupied,
    }

    /// <summary>An installed companion's freshness and the line the Updates card shows for it, both from one plan
    /// (CatalogTickInstall.Freshness and FreshnessText), so the pane and the self-test read the same words (round 11
    /// closing fix, lead row 507, F1).</summary>
    internal struct InstalledFreshness
    {
        public CompanionFreshness Freshness;
        public string Text;
    }

    /// <summary>
    /// Whether an installed pet is the catalog's current version.
    ///
    /// **Why a hash and not a version number.** A pet catalog entry has no version field, and adding one would
    /// not help: the number would have to be maintained by hand for 53 pets and would silently be wrong the
    /// first time someone forgot. The catalog already records the SHA-256 of the exact bytes it serves, and
    /// the installer writes those bytes verbatim (RemoteCatalogClient.DownloadVerifiedAsync verifies the hash,
    /// then SecureDownload.WriteAllBytesAtomic writes the same array), so hashing the installed file answers
    /// the question with data that already exists and cannot drift.
    ///
    /// Verified against the live catalog before this was written: the bytes raw.githubusercontent serves for a
    /// pet hash to exactly the catalog's sha256, because New-ContentCatalog.ps1 hashes the committed git blob
    /// and that is what raw serves. **Do NOT hash the working-tree file to check this** -- a repo checkout has
    /// CRLF endings and git stores LF, so the two disagree and it looks like a bug in here.
    ///
    /// **Why a provenance stamp.** Without one, every stale pet has to be reported as "this may overwrite your
    /// changes", which is either a lie or a nag depending on the pet. A file recording the hash AS INSTALLED
    /// separates "the catalog changed" from "you changed it", and the second is the only case that needs a
    /// warning. Absent stamp is deliberately NOT treated as safe.
    /// </summary>
    internal static class CompanionProvenance
    {
        /// <summary>Sits beside the pet's animations.xml. Not a pet file: CompanionCatalog scans for
        /// animations.xml, so an extra file in the folder is inert.</summary>
        internal const string StampFileName = "catalog.sha256";

        internal static string HashBytes(byte[] bytes)
        {
            if (bytes == null) return "";
            using (SHA256 sha = SHA256.Create())
                return ToHex(sha.ComputeHash(bytes));
        }

        internal static string HashFile(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return "";
                using (SHA256 sha = SHA256.Create())
                using (FileStream stream = File.OpenRead(path))
                    return ToHex(sha.ComputeHash(stream));
            }
            catch { return ""; }
        }

        private static string ToHex(byte[] hash)
        {
            var sb = new System.Text.StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>
        /// Classify one pet. Pure: every input is a value, so the whole table can be asserted without a disk
        /// or a network.
        /// </summary>
        /// <param name="installedHash">Hash of the pet's animations.xml on disk, "" when it is not installed.</param>
        /// <param name="catalogHash">The catalog's sha256 for that id, "" when the catalog does not list it.</param>
        /// <param name="stampHash">Hash recorded when it was installed, "" when there is no stamp.</param>
        internal static CompanionFreshness Classify(string installedHash, string catalogHash, string stampHash)
        {
            installedHash = Normalize(installedHash);
            catalogHash = Normalize(catalogHash);
            stampHash = Normalize(stampHash);

            if (installedHash.Length == 0) return CompanionFreshness.NotInstalled;
            // A pet the catalog does not list cannot be compared to it. Reported as up to date rather than
            // stale: an imported or hand-authored pet is not out of date, it is simply not ours, and offering
            // to "update" it would offer to replace it with nothing.
            if (catalogHash.Length == 0) return CompanionFreshness.UpToDate;
            if (installedHash == catalogHash) return CompanionFreshness.UpToDate;

            if (stampHash.Length == 0) return CompanionFreshness.UnknownProvenance;
            // The local copy still matches what was installed, so the difference is entirely the catalog's.
            if (installedHash == stampHash) return CompanionFreshness.UpdateAvailable;
            return CompanionFreshness.LocallyModified;
        }

        /// <summary>True when the user should be warned that updating discards something. Kept next to
        /// Classify so the UI cannot invent its own opinion about which states are safe.</summary>
        internal static bool UpdateWouldDiscardChanges(CompanionFreshness freshness)
        {
            return freshness == CompanionFreshness.LocallyModified || freshness == CompanionFreshness.UnknownProvenance;
        }

        /// <summary>True when this pet should appear in the "updates available" list at all.</summary>
        internal static bool IsStale(CompanionFreshness freshness)
        {
            return freshness == CompanionFreshness.UpdateAvailable ||
                   freshness == CompanionFreshness.LocallyModified ||
                   freshness == CompanionFreshness.UnknownProvenance ||
                   freshness == CompanionFreshness.Incomplete ||
                   freshness == CompanionFreshness.Shadowed ||
                   freshness == CompanionFreshness.RecordDamaged ||
                   freshness == CompanionFreshness.RecordInConflict ||
                   freshness == CompanionFreshness.RecordMissing ||
                   freshness == CompanionFreshness.RecordNameOccupied ||
                   freshness == CompanionFreshness.Unreadable;
        }

        /// <summary>One line explaining the state, so the pane and the tests read the same wording.</summary>
        internal static string Describe(CompanionFreshness freshness)
        {
            switch (freshness)
            {
                case CompanionFreshness.UpToDate: return "Up to date.";
                case CompanionFreshness.NotInstalled: return "Not installed.";
                case CompanionFreshness.UpdateAvailable: return "A newer version is available.";
                case CompanionFreshness.Incomplete:
                    return "An earlier install or update of this companion did not finish. Updating finishes it, and asks before replacing anything you changed.";
                case CompanionFreshness.Shadowed:
                    return "Another copy of this companion's pack, installed outside the catalog, may run instead of this one. Updating asks before replacing it.";
                case CompanionFreshness.RecordInConflict:
                    return "The catalog record reads whole, but a replacement is unresolved. Updating checks the record again.";
                case CompanionFreshness.RecordMissing:
                    return "The catalog record is missing. Updating checks what remains in its folder.";
                case CompanionFreshness.RecordNameOccupied:
                    return "An item occupies a name reserved for a catalog file. Updating checks that name again.";
                case CompanionFreshness.RecordDamaged:
                    return "The record of what the catalog installed for this companion is damaged, so nothing is changed until it is set aside. Updating asks first.";
                case CompanionFreshness.Unreadable:
                    return "The app could not check whether this companion is current. Updating checks again and explains what the app finds.";
                case CompanionFreshness.LocallyModified:
                    return "A newer version is available, but this pet has been edited since you installed it — updating replaces your changes.";
                default:
                    // Deliberately does not claim it came from outside the catalog. The commonest way to reach
                    // this state is a pet installed by a build older than the provenance stamp, which DID come
                    // from the catalog -- saying otherwise would be wrong for most of the pets that hit it,
                    // and every pet installed before this feature shipped hits it exactly once.
                    return "A newer version is available. There is no record of what was installed here, so updating replaces this copy entirely.";
            }
        }

        /// <summary>
        /// How the INSTALLED copy of a catalog pet compares to the catalog. "" hashes mean "absent", which
        /// <see cref="Classify"/> already handles, so a missing pet or a missing stamp needs no special case.
        ///
        /// Only the writable library is considered. A BUNDLED pet ships inside the app and is replaced by an
        /// app update, not by a catalog download.
        /// </summary>
        internal static CompanionFreshness FreshnessOfInstalled(string id, string catalogSha256)
        {
            if (string.IsNullOrEmpty(id)) return CompanionFreshness.NotInstalled;
            string directory = Path.Combine(AppPaths.LibraryPetsDirectory, id);
            return Classify(
                HashFile(Path.Combine(directory, "animations.xml")),
                catalogSha256,
                ReadStamp(directory));
        }

        /// <summary>
        /// How the installed copy of a catalog entry compares with what THIS host would install for it now: the tick
        /// variant when the host is at or above its floor (every member, CatalogTickInstall.Freshness), the classic file
        /// otherwise (N-shipped-shimeji-tick-01). So a classic install on a host that reads the variant is an update,
        /// which is how the upgrade reaches someone who already has the companion, and a host below the floor goes on
        /// comparing the classic file exactly as before.
        /// </summary>
        internal static CompanionFreshness FreshnessOfInstalled(CatalogCompanion pet, string hostVersion, string libraryRoot)
        {
            return DescribedOfInstalled(pet, hostVersion, libraryRoot).Freshness;
        }

        /// <summary><see cref="FreshnessOfInstalled(CatalogCompanion, string, string)"/> with the Updates card's line for it,
        /// worded from the same plan (CatalogTickInstall.FreshnessText).</summary>
        internal static InstalledFreshness DescribedOfInstalled(CatalogCompanion pet, string hostVersion, string libraryRoot)
        {
            if (pet == null || string.IsNullOrEmpty(pet.Id))
                return new InstalledFreshness { Freshness = CompanionFreshness.NotInstalled, Text = Describe(CompanionFreshness.NotInstalled) };
            // Through the install's own plan, so freshness and the install read ownership one way: the entry's record
            // (CatalogTickInstall.RecordFileName). With no record and the classic file this is the classification it
            // always was: the main file's hash against the catalog's and its stamp.
            CatalogTickVariant variant = CatalogTickInstall.Choose(pet, hostVersion);
            TickInstallPlan plan = variant != null
                ? CatalogTickInstall.PlanVariant(pet, variant, libraryRoot, null)
                : CatalogTickInstall.PlanClassic(pet, libraryRoot, null);
            CompanionFreshness freshness = CatalogTickInstall.Freshness(plan, libraryRoot);
            return new InstalledFreshness { Freshness = freshness, Text = CatalogTickInstall.FreshnessText(plan, freshness, libraryRoot) };
        }

        /// <summary>As above, for this app against its own library.</summary>
        internal static CompanionFreshness FreshnessOfInstalled(CatalogCompanion pet)
        {
            return FreshnessOfInstalled(pet, CatalogTickInstall.RunningHostVersion, AppPaths.LibraryPetsDirectory);
        }

        /// <summary>
        /// The one containment check for a write into the pet library: the id must be safe and the resulting
        /// directory must stay under <see cref="AppPaths.LibraryPetsDirectory"/>. CompanionHost (module installs)
        /// and the Companions pane (downloads) each carried a copy, already apart in their message text (F337),
        /// and a hardening applied to one copy and not the other is how a containment check drifts.
        /// </summary>
        internal static string SafeLibraryDirectory(string id)
        {
            return SafeLibraryDirectory(id, AppPaths.LibraryPetsDirectory);
        }

        /// <summary>The same containment under a given library root: the catalog tick install takes its root as an
        /// argument so --catalog-selftest drives it on a scratch library, and it must not carry its own copy.</summary>
        internal static string SafeLibraryDirectory(string id, string libraryRoot)
        {
            if (!SecureDownload.IsSafeId(id)) throw new InvalidDataException("Unsafe companion id.");
            if (string.IsNullOrEmpty(libraryRoot)) throw new InvalidDataException("No companion library.");
            string root = Path.GetFullPath(libraryRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
            string directory = Path.GetFullPath(Path.Combine(root, id));
            if (!directory.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Companion path escapes the library.");
            return directory;
        }

        /// <summary>True when this id has a pet in the WRITABLE library (as opposed to bundled, or absent). Also
        /// the Companions pane's "may this be uninstalled" test, which used to be a private copy (F337).</summary>
        internal static bool IsInLibrary(string id)
        {
            try
            {
                return !string.IsNullOrEmpty(id) &&
                    File.Exists(
                        Path.Combine(AppPaths.LibraryPetsDirectory, id, "animations.xml"));
            }
            catch { return false; }
        }

        /// <summary>
        /// Every catalog pet whose installed copy is no longer the catalog's.
        ///
        /// Shared between the Pets pane and the background check on purpose. Two implementations of "is this
        /// pet out of date" is how a pane and a notification end up disagreeing, which is the same class of
        /// mistake ModuleUpdateScan's own comment warns about for modules.
        ///
        /// Hashing is real file I/O over every installed catalog pet, so a caller on a UI thread should not
        /// invoke this directly.
        /// </summary>
        internal static List<string> StaleInstalledIds(RemoteCatalog catalog)
        {
            var ids = new List<string>();
            if (catalog == null || catalog.Pets == null) return ids;
            Dictionary<string, CompanionFreshness> stale = StaleInstalled(catalog);
            // Catalog order, because a caller renders this as a list and it must not reshuffle
            // between a cached render and a live one.
            foreach (CatalogCompanion pet in catalog.Pets)
                if (pet != null && !string.IsNullOrEmpty(pet.Id) && stale.ContainsKey(pet.Id))
                    ids.Add(pet.Id);
            return ids;
        }

        /// <summary>
        /// The same set, WITH the classification that made each one stale.
        ///
        /// Which matters because the classification is what a caller displays -- "the catalog moved
        /// on" versus "this would discard your changes" -- and recovering it from an id costs
        /// another SHA-256 of the pet's animations.xml. The Pets pane did exactly that: it hashed
        /// every installed catalog pet to build the list, then hashed each stale one AGAIN while
        /// building its card, and the second pass ran on the UI thread after the first had been
        /// deliberately moved off it.
        /// </summary>
        internal static Dictionary<string, CompanionFreshness> StaleInstalled(RemoteCatalog catalog)
        {
            return StaleInstalled(catalog, CatalogTickInstall.RunningHostVersion, AppPaths.LibraryPetsDirectory);
        }

        /// <summary>As above for a given host version and library, so --catalog-selftest can ask what a host below and
        /// at a variant's floor each see. Each entry is compared with what that host would install (FreshnessOfInstalled).</summary>
        internal static Dictionary<string, CompanionFreshness> StaleInstalled(RemoteCatalog catalog, string hostVersion, string libraryRoot)
        {
            var stale = new Dictionary<string, CompanionFreshness>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, InstalledFreshness> entry in StaleInstalledDescribed(catalog, hostVersion, libraryRoot))
                stale[entry.Key] = entry.Value.Freshness;
            return stale;
        }

        /// <summary>The same set with the Updates card's line for each: what the Companions pane shows (round 11 closing
        /// fix, F1: the card's words follow what the plan observed of the record).</summary>
        internal static Dictionary<string, InstalledFreshness> StaleInstalledDescribed(RemoteCatalog catalog)
        {
            return StaleInstalledDescribed(catalog, CatalogTickInstall.RunningHostVersion, AppPaths.LibraryPetsDirectory);
        }

        /// <summary>As above for a given host version and library, so --catalog-selftest reads what the pane gets.</summary>
        internal static Dictionary<string, InstalledFreshness> StaleInstalledDescribed(RemoteCatalog catalog, string hostVersion, string libraryRoot)
        {
            var stale = new Dictionary<string, InstalledFreshness>(StringComparer.OrdinalIgnoreCase);
            if (catalog == null || catalog.Pets == null) return stale;
            foreach (CatalogCompanion pet in catalog.Pets)
            {
                if (pet == null || string.IsNullOrEmpty(pet.Id)) continue;
                if (!File.Exists(Path.Combine(libraryRoot ?? "", pet.Id, "animations.xml"))) continue;
                InstalledFreshness seen = DescribedOfInstalled(pet, hostVersion, libraryRoot);
                if (IsStale(seen.Freshness)) stale[pet.Id] = seen;
            }
            return stale;
        }

        internal static string StampPath(string petDirectory)
        {
            return string.IsNullOrEmpty(petDirectory) ? null : Path.Combine(petDirectory, StampFileName);
        }

        /// <summary>Record the hash a pet was installed with. Best-effort by design: a pet whose stamp could
        /// not be written still works, and the only cost is that a later update warns about overwriting when
        /// it did not need to. Failing the install over a provenance note would be the wrong trade.</summary>
        internal static void WriteStamp(string petDirectory, string hash)
        {
            try
            {
                string path = StampPath(petDirectory);
                if (path == null || string.IsNullOrEmpty(hash)) return;
                File.WriteAllText(path, hash, new System.Text.UTF8Encoding(false));
            }
            catch { }
        }

        internal static string ReadStamp(string petDirectory)
        {
            try
            {
                string path = StampPath(petDirectory);
                if (path == null || !File.Exists(path)) return "";
                return Normalize(File.ReadAllText(path));
            }
            catch { return ""; }
        }

        private static string Normalize(string hash)
        {
            return (hash ?? "").Trim().ToLowerInvariant();
        }
    }
}
