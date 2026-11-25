using System;
using System.Collections.Generic;
using System.IO;
using DesktopAICompanion.Plugins;

namespace DesktopAICompanion
{
    /// <summary>What installing a catalog companion's tick variant did: the ids written, the ids of the pack it replaced
    /// that were removed, and the first failure.</summary>
    internal sealed class TickInstallOutcome
    {
        public bool Complete;
        /// <summary>Member key to installed id, every member, decided before anything was written.</summary>
        public readonly Dictionary<string, string> Ids = new Dictionary<string, string>(StringComparer.Ordinal);
        public readonly List<string> Written = new List<string>();
        public readonly List<string> Removed = new List<string>();
        public string Error;
    }

    /// <summary>
    /// The host half of a catalog companion's tick variant (N-shipped-shimeji-tick-01): which file set this host installs
    /// for an entry, under which ids, how that install compares with the catalog, and what goes with it when it is
    /// replaced or uninstalled. The Companions pane downloads and calls these; the weekly check and the pane's update list
    /// read freshness through <see cref="CompanionProvenance"/>, which asks <see cref="Choose"/> first, so a host compares
    /// against what it would install. Every method takes the library root, so --catalog-selftest drives the whole rule on
    /// a scratch library.
    ///
    /// The id and member-key rules are Companion Studio's (modules/PetStudio/PackImport.cs), restated here because the
    /// host cannot reference a module: a member keeps the id of the library type that already carries its (pack id,
    /// member key), as Studio's PriorInstall does; a member new to the library gets Studio's PackInstallIds id, with the
    /// catalog id as the pack title. One difference, on purpose: the MAIN member is installed under the catalog id, which
    /// is the id the user's classic install already has, so upgrading replaces it in place and every card, setting and
    /// freshness check keyed by that id carries on.
    /// </summary>
    internal static class CatalogTickInstall
    {
        /// <summary>The running app's version, as the module floor gate reads it. "" when it cannot be read, which no
        /// floor is met by, so such a host installs the classic file.</summary>
        internal static string RunningHostVersion
        {
            get
            {
                try { return System.Windows.Forms.Application.ProductVersion ?? ""; }
                catch (Exception) { return ""; }
            }
        }

        /// <summary>A variant floor as the catalog must write it: 1 to 4 dot-separated numbers and nothing else. Strict,
        /// where a module's MinHostVersion is permissive, because an unreadable floor here must keep the variant from every
        /// host rather than hand it to all of them.</summary>
        internal static bool TryParseFloor(string text)
        {
            Version ignored;
            return TryParseFloor(text, out ignored);
        }

        private static bool TryParseFloor(string text, out Version floor)
        {
            floor = null;
            if (string.IsNullOrEmpty(text)) return false;
            foreach (char c in text)
                if (c != '.' && (c < '0' || c > '9')) return false;
            return ModuleHostRequirement.TryParseVersion(text, out floor);
        }

        /// <summary>Whether a host reporting <paramref name="hostVersion"/> is at or above <paramref name="floor"/>. The host
        /// version is read as the module gate reads it (a build suffix such as "+abc" is ignored); a host version that does
        /// not read as one meets no floor.</summary>
        internal static bool MeetsFloor(string hostVersion, string floor)
        {
            Version minimum;
            Version current;
            if (!TryParseFloor(floor, out minimum)) return false;
            if (!ModuleHostRequirement.TryParseVersion(hostVersion, out current)) return false;
            return minimum <= current;
        }

        /// <summary>The variant this host installs for <paramref name="pet"/>, or null for the classic file: no variant, or
        /// a floor this host is below.</summary>
        internal static CatalogTickVariant Choose(CatalogCompanion pet, string hostVersion)
        {
            if (pet == null || pet.Tick == null) return null;
            return MeetsFloor(hostVersion, pet.Tick.MinHostVersion) ? pet.Tick : null;
        }

        /// <summary>Every library type that declares <paramref name="packId"/>, as (type id, its pack facts), in the order the
        /// host's pack index takes a folder (ordinal ignoring case). Duplicates included: this is what is ON DISK for the
        /// pack, which is what an uninstall or a replace must clear.</summary>
        internal static List<PackIndexEntry> LibraryMembersOf(string packId, string libraryRoot)
        {
            var found = new List<PackIndexEntry>();
            if (string.IsNullOrEmpty(packId) || string.IsNullOrEmpty(libraryRoot) || !Directory.Exists(libraryRoot)) return found;
            List<string> directories;
            try { directories = new List<string>(Directory.EnumerateDirectories(libraryRoot)); }
            catch (Exception) { return found; }
            directories.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string directory in directories)
            {
                string id = Path.GetFileName(directory);
                if (!SecureDownload.IsSafeId(id)) continue;
                PackHeaderFacts facts = CompanionCatalog.ReadPackFacts(Path.Combine(directory, "animations.xml"));
                if (facts != null && string.Equals(facts.PackId, packId, StringComparison.Ordinal))
                    found.Add(new PackIndexEntry { TypeId = id, FromLibrary = true, Facts = facts });
            }
            return found;
        }

        /// <summary>
        /// The other library members of the pack whose MAIN member is installed as <paramref name="id"/>: what goes with it
        /// when it is uninstalled or replaced. Empty when <paramref name="id"/> is not a pack's main member in the library
        /// (a classic companion, a form or helper, a bundled one), so removing a single form never takes its pack with it.
        /// </summary>
        internal static List<string> PackPartners(string id, string libraryRoot)
        {
            var partners = new List<string>();
            if (string.IsNullOrEmpty(id) || !SecureDownload.IsSafeId(id) || string.IsNullOrEmpty(libraryRoot)) return partners;
            PackHeaderFacts main = CompanionCatalog.ReadPackFacts(Path.Combine(libraryRoot, id, "animations.xml"));
            if (main == null || !string.Equals(main.Role, "main", StringComparison.Ordinal)) return partners;
            foreach (PackIndexEntry member in LibraryMembersOf(main.PackId, libraryRoot))
                if (!string.Equals(member.TypeId, id, StringComparison.OrdinalIgnoreCase)) partners.Add(member.TypeId);
            return partners;
        }

        /// <summary>
        /// Member key to installed id, for every member of <paramref name="variant"/>. The main member is the catalog id.
        /// Another member keeps the id of the library type already carrying (pack id, its key), the first by the index's
        /// order; a member with none gets Studio's id, "&lt;catalog id&gt; &lt;member key&gt;" slugged, cut to 64 and made unique
        /// against every installed id (library and bundled, since a library copy would shadow a bundled one) and the ids
        /// already given, with "-2", "-3"... A Windows device name is never an id. An installed id is a folder holding an
        /// animations.xml, as Studio's InstalledTypes counts one: a folder left with only a stamp is written into, not
        /// stepped around.
        /// </summary>
        internal static Dictionary<string, string> MemberIds(CatalogCompanion pet, CatalogTickVariant variant,
            string libraryRoot, string bundledRoot)
        {
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            if (pet == null || variant == null) return ids;
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in new[] { libraryRoot, bundledRoot })
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                try
                {
                    foreach (string directory in Directory.EnumerateDirectories(root))
                        if (File.Exists(Path.Combine(directory, "animations.xml"))) taken.Add(Path.GetFileName(directory));
                }
                catch (Exception) { }
            }
            ids[variant.MainKey] = pet.Id;
            taken.Add(pet.Id);

            var held = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (PackIndexEntry entry in LibraryMembersOf(variant.PackId, libraryRoot))
                if (!held.ContainsKey(entry.Facts.Member) && !string.Equals(entry.TypeId, pet.Id, StringComparison.OrdinalIgnoreCase))
                    held.Add(entry.Facts.Member, entry.TypeId);

            foreach (CatalogTickMember member in variant.Members)
            {
                if (member == null || ids.ContainsKey(member.Key)) continue;
                string keep;
                if (held.TryGetValue(member.Key, out keep) && !IsGiven(ids, keep)) { ids[member.Key] = keep; continue; }
                string slug = SafeId(pet.Id + " " + member.Key);
                string id = FitId(slug, "");
                for (int n = 2; taken.Contains(id) || !SecureDownload.IsSafeId(id); n++)
                    id = FitId(slug, "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                taken.Add(id);
                ids[member.Key] = id;
            }
            return ids;
        }

        private static bool IsGiven(Dictionary<string, string> ids, string id)
        {
            foreach (string given in ids.Values) if (string.Equals(given, id, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>Studio's install-id slug (PackImport.SafeId): lower case, letters and digits kept, a space, '-' or '_'
        /// becomes '-', everything else dropped, no leading or trailing '-'.</summary>
        internal static string SafeId(string name)
        {
            var sb = new System.Text.StringBuilder();
            foreach (char c in (name ?? "").ToLowerInvariant())
            {
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) sb.Append(c);
                else if (c == ' ' || c == '-' || c == '_') sb.Append('-');
            }
            string id = sb.ToString().Trim('-');
            return string.IsNullOrEmpty(id) ? "shimeji-pet" : id;
        }

        /// <summary>Studio's cut (PackImport.FitId): the slug shortened so the suffix fits in 64 characters.</summary>
        private static string FitId(string slug, string suffix)
        {
            int room = 64 - suffix.Length;
            string head = slug.Length > room ? slug.Substring(0, room) : slug;
            head = head.TrimEnd('-');
            if (head.Length == 0) head = "shimeji-pet";
            return head + suffix;
        }

        /// <summary>
        /// Check every downloaded member before anything is written: each one valid on its own (the validator every
        /// install uses), its header declaring the catalog's pack id and its own key, the main member the pack's main and
        /// no other member claiming that role, and the set valid as one pack (PackValidator). The catalog can only say
        /// what the files should be; this is where the files are held to it. Null when the set may be installed.
        /// </summary>
        internal static string CheckMembers(CatalogTickVariant variant, IDictionary<string, byte[]> bytesByKey)
        {
            if (variant == null || bytesByKey == null) return "nothing was downloaded";
            var parsedMembers = new List<PackValidator.Member>();
            foreach (CatalogTickMember member in variant.Members)
            {
                byte[] bytes;
                if (!bytesByKey.TryGetValue(member.Key, out bytes) || bytes == null)
                    return "member '" + member.Key + "' was not downloaded";
                XmlData.RootNode root;
                string error;
                if (!CompanionXmlValidator.TryParse(SecureDownload.DecodeUtf8(bytes), out root, out error))
                    return "member '" + member.Key + "' failed validation: " + error;
                XmlData.PackNode pack = root != null && root.Header != null ? root.Header.Pack : null;
                if (pack == null) return "member '" + member.Key + "' declares no pack";
                if (!string.Equals(pack.Id, variant.PackId, StringComparison.Ordinal))
                    return "member '" + member.Key + "' is in pack '" + pack.Id + "', and the catalog says '" + variant.PackId + "'";
                if (!string.Equals(pack.Member, member.Key, StringComparison.Ordinal))
                    return "the file listed as member '" + member.Key + "' is member '" + pack.Member + "'";
                bool isMain = string.Equals(member.Key, variant.MainKey, StringComparison.Ordinal);
                if (isMain != string.Equals(pack.Role, "main", StringComparison.Ordinal))
                    return isMain
                        ? "member '" + member.Key + "' is the catalog's main member, and its header says role '" + pack.Role + "'"
                        : "member '" + member.Key + "' says it is the main member, and the catalog's main is '" + variant.MainKey + "'";
                parsedMembers.Add(new PackValidator.Member(member.Key, root));
            }
            PackValidator.Report report = PackValidator.Validate(parsedMembers);
            if (!report.Ok) return "the members are not one pack: " + string.Join(" ", report.Errors.ToArray());
            return null;
        }

        /// <summary>
        /// Write a checked variant into the library: every member under its <see cref="MemberIds"/> id, the other members
        /// first and the main member LAST (Studio's order, so a failure part way never leaves a main member whose pack is
        /// half there), each with its own provenance stamp from the verified bytes. Then the members of the pack this
        /// replaced that the new one did not write are removed (<paramref name="partnersBefore"/>, read from the main
        /// member's folder BEFORE the write: a renamed pack id or a dropped member would otherwise stay behind for good).
        /// <paramref name="beforeRemove"/> runs for each id about to be removed, so the caller can take its companions off
        /// the screen first, as an uninstall does. Stops at the first failure and says which ids it had written.
        /// </summary>
        internal static TickInstallOutcome Install(CatalogCompanion pet, CatalogTickVariant variant,
            IDictionary<string, byte[]> bytesByKey, string libraryRoot, string bundledRoot,
            IList<string> partnersBefore, Action<string> beforeRemove)
        {
            var outcome = new TickInstallOutcome();
            try
            {
                foreach (KeyValuePair<string, string> pair in MemberIds(pet, variant, libraryRoot, bundledRoot))
                    outcome.Ids[pair.Key] = pair.Value;
                var order = new List<CatalogTickMember>();
                foreach (CatalogTickMember m in variant.Members) if (!string.Equals(m.Key, variant.MainKey, StringComparison.Ordinal)) order.Add(m);
                order.Add(variant.Main);
                foreach (CatalogTickMember member in order)
                {
                    string id = outcome.Ids[member.Key];
                    byte[] bytes = bytesByKey[member.Key];
                    string directory = CompanionProvenance.SafeLibraryDirectory(id, libraryRoot);
                    Directory.CreateDirectory(directory);
                    SecureDownload.WriteAllBytesAtomic(Path.Combine(directory, "animations.xml"), bytes);
                    CompanionProvenance.WriteStamp(directory, CompanionProvenance.HashBytes(bytes));
                    outcome.Written.Add(id);
                }
                RemoveLeftovers(partnersBefore, outcome.Written, libraryRoot, beforeRemove, outcome.Removed);
                outcome.Complete = true;
            }
            catch (Exception ex)
            {
                outcome.Error = ex.Message;
            }
            return outcome;
        }

        /// <summary>Remove each of <paramref name="partnersBefore"/> that is not in <paramref name="kept"/>: the members of a
        /// replaced pack that the replacement did not write. Used by the variant install and by the classic one (a tick
        /// install going back to the classic file leaves no orphaned members either).</summary>
        internal static void RemoveLeftovers(IList<string> partnersBefore, IList<string> kept, string libraryRoot,
            Action<string> beforeRemove, List<string> removed)
        {
            if (partnersBefore == null) return;
            foreach (string id in partnersBefore)
            {
                bool keep = false;
                if (kept != null) foreach (string k in kept) if (string.Equals(k, id, StringComparison.OrdinalIgnoreCase)) { keep = true; break; }
                if (keep) continue;
                string directory = CompanionProvenance.SafeLibraryDirectory(id, libraryRoot);
                if (beforeRemove != null) { try { beforeRemove(id); } catch (Exception) { } }
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
                if (removed != null) removed.Add(id);
            }
        }

        /// <summary>
        /// How the installed tick variant of <paramref name="pet"/> compares with <paramref name="variant"/>. The main
        /// member is the catalog id's file, classified as a classic file is (its hash, the catalog's, its stamp). Each other
        /// member is the library type carrying (pack id, its key), classified against its own sha256 and stamp; a member
        /// that is not there makes the install incomplete, which an update repairs with nothing to lose. The worst state
        /// wins, in the order the pane warns: an edit, then no record, then an update, then up to date.
        /// </summary>
        internal static CompanionFreshness Freshness(CatalogCompanion pet, CatalogTickVariant variant, string libraryRoot)
        {
            if (pet == null || variant == null || variant.Main == null) return CompanionFreshness.NotInstalled;
            string mainDirectory = Path.Combine(libraryRoot ?? "", pet.Id ?? "");
            CompanionFreshness worst = CompanionProvenance.Classify(
                CompanionProvenance.HashFile(Path.Combine(mainDirectory, "animations.xml")), variant.Main.Sha256,
                CompanionProvenance.ReadStamp(mainDirectory));
            if (worst == CompanionFreshness.NotInstalled) return worst;
            var held = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (PackIndexEntry entry in LibraryMembersOf(variant.PackId, libraryRoot))
                if (!held.ContainsKey(entry.Facts.Member) && !string.Equals(entry.TypeId, pet.Id, StringComparison.OrdinalIgnoreCase))
                    held.Add(entry.Facts.Member, entry.TypeId);
            foreach (CatalogTickMember member in variant.Members)
            {
                if (member == null || string.Equals(member.Key, variant.MainKey, StringComparison.Ordinal)) continue;
                string id;
                CompanionFreshness state;
                if (!held.TryGetValue(member.Key, out id)) state = CompanionFreshness.UpdateAvailable;
                else
                {
                    string directory = Path.Combine(libraryRoot, id);
                    state = CompanionProvenance.Classify(CompanionProvenance.HashFile(Path.Combine(directory, "animations.xml")),
                        member.Sha256, CompanionProvenance.ReadStamp(directory));
                }
                if (Rank(state) > Rank(worst)) worst = state;
            }
            return worst;
        }

        private static int Rank(CompanionFreshness state)
        {
            switch (state)
            {
                case CompanionFreshness.LocallyModified: return 3;
                case CompanionFreshness.UnknownProvenance: return 2;
                case CompanionFreshness.UpdateAvailable: return 1;
                default: return 0;
            }
        }
    }
}
