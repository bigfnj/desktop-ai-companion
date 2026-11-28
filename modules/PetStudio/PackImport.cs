using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DesktopAICompanion.Modules;
using DesktopAICompanion.Tools.ShimejiConvert;
using DesktopAICompanion.Tools.ShimejiConvert.Emit;
using DesktopAICompanion.Tools.ShimejiConvert.Shimeji;

namespace DesktopAICompanion.PetStudioModule
{
    /// <summary>One row of the pack dialog: a source image set by its EXACT key (the folder name under img\, which the
    /// converter and the host match case-sensitively), and the role and visibility the author chose for it.</summary>
    internal sealed class PackMemberChoice
    {
        public string Key;
        public string Role;
        public bool Hidden;
    }

    /// <summary>What "Install pack" did: every member, or the members it installed before it stopped and why.</summary>
    internal sealed class PackInstallOutcome
    {
        public bool Complete;
        /// <summary>The install replaced an earlier install of the same pack (same ids), rather than adding one.</summary>
        public bool Replaced;
        public readonly List<string> InstalledKeys = new List<string>();
        public readonly List<string> InstalledIds = new List<string>();
        public string FailedKey;
        public string Message;
    }

    /// <summary>
    /// Companion Studio's half of a whole-pack import (1.3.0): the options the author's choices become, the guarded
    /// call into ShimejiEngine.ConvertPack, the installed ids and the install itself. Everything here is pure or takes
    /// its converter and its ICompanionManager as arguments, so PetStudioModule.SelfTest drives every rule with a
    /// synthetic pack and a recording manager; the window (PetStudioWindow.ImportPackAsync) only wires it to dialogs
    /// and threads.
    ///
    /// Nothing is guessed from folder names (the converter lane's rule, recorded with its decision): the main member is
    /// the skin the author highlighted, every other member is a form unless the SOURCE chooser hides it (a leading dot,
    /// or "unused"), and a startup is written only when the author chose one.
    /// </summary>
    internal static class PackImport
    {
        public const string RoleMain = "main";
        public const string RoleEgg = "egg";
        public const string RoleForm = "form";
        public const string RoleHelper = "helper";

        /// <summary>The roles a non-main member can take, in the order the dialog offers them.</summary>
        internal static readonly string[] OtherRoles = { RoleForm, RoleEgg, RoleHelper };

        /// <summary>The host's id rule (SecureDownload.SafeIdPattern, src/dotNet/SecureDownload.cs): 1 to 64 characters,
        /// starting and ending with a letter or digit. A module cannot call it, so the length is mirrored here and the
        /// self-test checks every generated id against the same pattern.</summary>
        internal const int HostIdMaxLength = 64;

        internal const string NotAPackLayout =
            "This skin is not laid out as a pack (an img folder holding one folder per character), so it can only be converted on its own.";

        /// <summary>The source chooser's own visibility rule, read from the converter rather than copied: a leading dot,
        /// or "unused" ignoring case.</summary>
        internal static bool SourceHidden(string key)
        {
            return TickPackEmitter.HiddenInSourceChooser(key ?? "");
        }

        /// <summary>The dialog's starting rows, in the converter's member order (ordinal): the highlighted skin is the
        /// main member and visible; a member the source chooser hides is a hidden helper, as the converter itself would
        /// make it; every other member is a visible form.</summary>
        internal static List<PackMemberChoice> DefaultChoices(IEnumerable<string> keys, string mainKey)
        {
            var rows = new List<PackMemberChoice>();
            foreach (string key in (keys ?? Enumerable.Empty<string>()).Where(k => !string.IsNullOrEmpty(k))
                .Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
            {
                if (string.Equals(key, mainKey, StringComparison.Ordinal))
                    rows.Add(new PackMemberChoice { Key = key, Role = RoleMain, Hidden = false });
                else if (SourceHidden(key))
                    rows.Add(new PackMemberChoice { Key = key, Role = RoleHelper, Hidden = true });
                else
                    rows.Add(new PackMemberChoice { Key = key, Role = RoleForm, Hidden = false });
            }
            return rows;
        }

        /// <summary>What the Hidden box resets to when the author changes a member's role: the converter's default rule
        /// (PackConverter.Prepare), an egg or a helper hidden and a source-hidden member kept hidden. The main member is
        /// never hidden.</summary>
        internal static bool DefaultHidden(string key, string role)
        {
            if (role == RoleMain) return false;
            return SourceHidden(key) || role == RoleEgg || role == RoleHelper;
        }

        /// <summary>
        /// The ConvertPack options for the author's choices, or null with the reason in <paramref name="refusal"/>.
        /// Every member gets an EXPLICIT role and visibility, so the converter guesses nothing: in particular the main
        /// member is sent as visible even when its folder starts with a dot, which the converter would otherwise hide
        /// (review M2: a hidden main was accepted, and a main that cannot be added is a pack nobody can use). A main the
        /// author marked hidden is refused here, before the API is called. The startup is written only when the author
        /// chose a starting member; a behaviour typed with no member is not a startup.
        /// </summary>
        internal static PackConversionOptions SelectPackOptions(IReadOnlyList<PackMemberChoice> members, string mainKey,
            string startupMember, string startupBehaviour, out string refusal)
        {
            refusal = null;
            if (members == null || members.Count == 0) { refusal = "This pack has no image sets to convert."; return null; }
            if (string.IsNullOrEmpty(mainKey)) { refusal = "Choose the main member first."; return null; }
            PackMemberChoice main = members.FirstOrDefault(m => m != null && string.Equals(m.Key, mainKey, StringComparison.Ordinal));
            if (main == null) { refusal = "The main member '" + mainKey + "' is not one of this pack's image sets."; return null; }
            if (main.Hidden)
            {
                refusal = "The main member cannot be hidden: it is the one you add from Add a companion, and a hidden member never appears there.";
                return null;
            }

            var options = new Dictionary<string, PackMemberOptions>(StringComparer.Ordinal);
            foreach (PackMemberChoice m in members)
            {
                if (m == null || string.IsNullOrEmpty(m.Key)) continue;
                bool isMain = string.Equals(m.Key, mainKey, StringComparison.Ordinal);
                string role = isMain ? RoleMain : m.Role;
                if (!isMain && role == RoleMain)
                {
                    refusal = "Only the main member can have the main role, and '" + m.Key + "' is not the main member.";
                    return null;
                }
                if (!isMain && Array.IndexOf(OtherRoles, role) < 0)
                {
                    refusal = "'" + m.Key + "' has no role Companion Studio knows (" + (role ?? "none") + ").";
                    return null;
                }
                if (options.ContainsKey(m.Key)) continue;
                options.Add(m.Key, new PackMemberOptions { Role = role, Hidden = isMain ? false : m.Hidden });
            }

            PackStartupOptions startup = null;
            if (!string.IsNullOrEmpty(startupMember))
            {
                if (!options.ContainsKey(startupMember))
                {
                    refusal = "The starting member '" + startupMember + "' is not one of this pack's image sets.";
                    return null;
                }
                string behaviour = (startupBehaviour ?? "").Trim();
                if (behaviour.Length == 0)
                {
                    refusal = "Name the behaviour '" + startupMember + "' starts with, or choose no starting member.";
                    return null;
                }
                startup = new PackStartupOptions { Member = startupMember, Behaviour = behaviour };
            }
            return new PackConversionOptions { MainMember = mainKey, Members = options, Startup = startup, IncludeParityMaps = false };
        }

        /// <summary>
        /// Call the converter, and turn every way it can fail to answer into a refusal. Two guards that are the HOST's,
        /// not the converter's, and stay after the converter lane's fixes because they cost nothing:
        /// a main member not sent as explicitly visible is refused before the call (review M2), and an exception is
        /// caught and reported as a refusal rather than reaching the import's generic "Import failed" (review M1:
        /// ConvertPack threw InvalidDataException for a root with no img folder, an empty one, or a junction).
        /// Runs on the pool thread the window hands it to; it touches no UI.
        /// </summary>
        internal static PackConversionResult ConvertGuarded(string packRoot, PackConversionOptions options,
            Func<string, PackConversionOptions, PackConversionResult> convert, out string refusal)
        {
            refusal = null;
            if (options == null || string.IsNullOrEmpty(options.MainMember))
            {
                refusal = "Choose the main member first.";
                return null;
            }
            PackMemberOptions main = null;
            if (options.Members != null) options.Members.TryGetValue(options.MainMember, out main);
            if (main == null || main.Hidden != false)
            {
                refusal = "The main member cannot be hidden: it is the one you add from Add a companion, and a hidden member never appears there.";
                return null;
            }
            PackConversionResult result;
            try { result = convert(packRoot, options); }
            catch (Exception ex)
            {
                refusal = "The converter could not read this pack: " + ex.Message;
                return null;
            }
            if (result == null) refusal = "The converter returned no result for this pack.";
            return result;
        }

        /// <summary>The production converter: the engine's in-memory pack API, which writes no files.</summary>
        internal static PackConversionResult ConvertWithEngine(string packRoot, PackConversionOptions options)
        {
            string ignored;
            return ShimejiEngine.ConvertPack(packRoot, options, out ignored);
        }

        /// <summary>The pack root a detected skin belongs to: the folder holding the img folder its sprites sit in
        /// (root\img\&lt;member&gt;), which is what ConvertPack reads. Null when the skin is not laid out that way (sprites at
        /// the root, or a deeper nesting), in which case only the single-skin conversion applies.</summary>
        internal static string PackRootOf(DetectedSkin skin)
        {
            if (skin == null || string.IsNullOrEmpty(skin.ImgDir)) return null;
            try
            {
                string member = Path.GetFullPath(skin.ImgDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string img = Path.GetDirectoryName(member);
                if (string.IsNullOrEmpty(img) || !string.Equals(Path.GetFileName(img), "img", StringComparison.OrdinalIgnoreCase)) return null;
                return Path.GetDirectoryName(img);
            }
            catch (Exception) { return null; }
        }

        /// <summary>A detected skin's member key: its sprite folder's own name, exactly as the converter reads it.</summary>
        internal static string MemberKeyOf(DetectedSkin skin)
        {
            if (skin == null || string.IsNullOrEmpty(skin.ImgDir)) return null;
            return Path.GetFileName(skin.ImgDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        /// <summary>Every member the converter will read: the folders directly under root\img, by exact name, in its
        /// order. Empty when the folder cannot be listed; the converter's own refusal then says why.</summary>
        internal static List<string> ListMemberKeys(string packRoot)
        {
            var keys = new List<string>();
            try
            {
                foreach (string dir in Directory.GetDirectories(Path.Combine(packRoot, "img")))
                    keys.Add(Path.GetFileName(dir));
            }
            catch (Exception) { keys.Clear(); }
            keys.Sort(StringComparer.Ordinal);
            return keys;
        }

        /// <summary>The name the pack's installed ids start with: the pack folder's own name, unless the pack IS the
        /// folder the import was handed, which for a zip is this module's extraction tree, and then the name the author
        /// chose (the zip's or the folder's).</summary>
        internal static string PackTitle(string packRoot, string importRoot, string importTitle)
        {
            string folder = null;
            try { folder = Path.GetFileName((packRoot ?? "").TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)); }
            catch (Exception) { folder = null; }
            bool isImportRoot = false;
            try
            {
                isImportRoot = !string.IsNullOrEmpty(packRoot) && !string.IsNullOrEmpty(importRoot) && string.Equals(
                    Path.GetFullPath(packRoot).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(importRoot).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { isImportRoot = false; }
            if ((isImportRoot || string.IsNullOrWhiteSpace(folder)) && !string.IsNullOrWhiteSpace(importTitle)) return importTitle.Trim();
            return string.IsNullOrWhiteSpace(folder) ? "Shimeji pack" : folder;
        }

        /// <summary>The studio's install-id rule, the one the single-skin import has always used: lower case, letters and
        /// digits kept, a space, '-' or '_' becomes '-', everything else dropped, no leading or trailing '-'.</summary>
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

        /// <summary>
        /// One installed id per member: <see cref="SafeId"/> of "&lt;pack title&gt; &lt;member key&gt;", cut to the host's
        /// 64 characters, and made unique against the installed companions and the pack's own earlier members (ignoring
        /// case, as the library's folders do) by a "-2", "-3"... suffix. Distinct keys can share a slug ("A+B" and "AB",
        /// or two 255-character keys that differ after the cut), and a Windows device name is never an id. The exact
        /// member key is NOT carried by the id: the document keeps it in its header's pack member, which is what the
        /// host matches.
        /// </summary>
        internal static Dictionary<string, string> PackInstallIds(string packTitle, IEnumerable<string> keys, IEnumerable<string> takenIds)
        {
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (takenIds != null) foreach (string t in takenIds) if (!string.IsNullOrEmpty(t)) taken.Add(t);
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string key in keys ?? Enumerable.Empty<string>())
            {
                if (key == null || ids.ContainsKey(key)) continue;
                string slug = SafeId((packTitle ?? "") + " " + key);
                string id = FitId(slug, "");
                for (int n = 2; taken.Contains(id) || IsDeviceName(id); n++)
                    id = FitId(slug, "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                taken.Add(id);
                ids.Add(key, id);
            }
            return ids;
        }

        private static string FitId(string slug, string suffix)
        {
            int room = HostIdMaxLength - suffix.Length;
            string head = slug.Length > room ? slug.Substring(0, room) : slug;
            head = head.TrimEnd('-');
            if (head.Length == 0) head = "shimeji-pet";
            return head + suffix;
        }

        /// <summary>The names SecureDownload.IsSafeId refuses whatever their pattern: CON, PRN, AUX, NUL, COM1-9, LPT1-9
        /// (the part before the first '.', which a studio id never has).</summary>
        internal static bool IsDeviceName(string id)
        {
            string name = (id ?? "").Split('.')[0].ToUpperInvariant();
            if (name == "CON" || name == "PRN" || name == "AUX" || name == "NUL") return true;
            return name.Length == 4 && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal))
                && name[3] >= '1' && name[3] <= '9';
        }

        /// <summary>Whether "Install pack" may be offered: the converter accepted the WHOLE pack, and there is a host to
        /// install into. A pack with a refused member has no complete identity (its PackId is null), and a subset of it
        /// installed would be a pack missing members nobody asked to drop.</summary>
        internal static bool CanInstall(PackConversionResult result, bool hostPresent)
        {
            return hostPresent && result != null && result.Accepted;
        }

        /// <summary>
        /// Install every member of an accepted pack through ICompanionManager.InstallType, which validates each one
        /// again and owns the path. Nothing is installed unless <see cref="PackConversionResult.Accepted"/>: a refused
        /// pack can still carry Prepared members, as diagnostic previews, and those must never reach the library.
        ///
        /// ORDER: the other members first, the main member LAST. A failure part way then leaves no main member behind, so
        /// the pack's own arrival (its startup egg, its births) is never offered half-installed. Add a companion drops only
        /// HIDDEN members (CompanionCatalog.EnumerateAddableFrom), so a visible member installed before the failure is
        /// addable on its own, and the outcome says which ones are. The first failure STOPS the install and the outcome
        /// names every member already installed, by key and id; Install pack again then replaces them under those ids
        /// (<see cref="PriorInstall"/>). Rejected: uninstalling them again, which deletes from the user's library on a
        /// path the author did not ask for, and whose own failure would leave less said than this does.
        ///
        /// On the UI thread, like the single install: InstallType swaps the copies on screen onto the new definition.
        /// </summary>
        internal static PackInstallOutcome InstallPack(PackConversionResult result, string packTitle, ICompanionManager pets)
        {
            return InstallPack(result, packTitle, pets, null);
        }

        /// <summary>
        /// The installed types that already carry this pack's id, by member key: what "Install pack" offers to replace.
        /// Read from the host's per-type pack facts (CompanionTypeInfo.PackId and PackMember, host 1.10.0), never guessed
        /// from ids. When two installed types claim one key (a second copy installed before 1.3.0 could replace), the first
        /// by id ignoring case is the one replaced, the same order the host's index takes within a folder. Empty when the
        /// pack has no id, nothing carries it, or the host cannot list its types.
        /// </summary>
        internal static Dictionary<string, string> PriorInstall(ICompanionManager pets, string packId)
        {
            var prior = new Dictionary<string, string>(StringComparer.Ordinal);
            if (pets == null || string.IsNullOrEmpty(packId)) return prior;
            IReadOnlyList<CompanionTypeInfo> installed;
            try { installed = pets.InstalledTypes(); }
            catch (Exception) { return prior; }
            if (installed == null) return prior;
            foreach (CompanionTypeInfo t in installed
                .Where(t => t != null && !t.IsBuiltIn && !string.IsNullOrEmpty(t.TypeId) && !string.IsNullOrEmpty(t.PackMember)
                            && string.Equals(t.PackId, packId, StringComparison.Ordinal))
                .OrderBy(t => t.TypeId, StringComparer.OrdinalIgnoreCase))
            {
                if (!prior.ContainsKey(t.PackMember)) prior.Add(t.PackMember, t.TypeId);
            }
            return prior;
        }

        /// <summary>
        /// An installed EARLIER VERSION of this pack, by member key, or empty (N-audit-1106-309, owner-delegated decision
        /// (a)). A pack's id is a hash of every member's name and source bytes, so a re-downloaded or edited copy of an
        /// installed pack has a new id and <see cref="PriorInstall"/> finds nothing: it went in as a second copy under
        /// "-2" ids, and Add a companion listed two main members. An installed pack (one pack id, not this one) is taken
        /// for an earlier version when its member keys include this pack's main key and EVERY one of its ids is one a
        /// first install of this pack title would give that key (<see cref="IsInstallIdOf"/>, the base id or a "-n"
        /// suffix). The replace question names it an earlier version and asks before anything is written, so a wrong
        /// match costs one Cancel. When several installed packs qualify, the one sharing the most member keys with this
        /// pack is offered, then the smallest pack id. Empty when the host cannot list its types.
        /// </summary>
        internal static Dictionary<string, string> EarlierVersion(ICompanionManager pets, PackConversionResult pack, string packTitle)
        {
            string candidate;
            int candidates;
            return EarlierVersion(pets, pack, packTitle, out candidate, out candidates);
        }

        /// <summary><see cref="EarlierVersion(ICompanionManager, PackConversionResult, string)"/>, also naming the installed
        /// pack it chose (<paramref name="candidatePackId"/>, null for none) and how many installed packs qualified, so the
        /// question can tell the author which install it means (Codex's review of 309, P1).</summary>
        internal static Dictionary<string, string> EarlierVersion(ICompanionManager pets, PackConversionResult pack, string packTitle,
            out string candidatePackId, out int candidates)
        {
            return EarlierVersion(pets, pack, packTitle, null, out candidatePackId, out candidates);
        }

        /// <summary>One installed pack that qualifies as a possible earlier version: its pack id and its members by key.</summary>
        internal sealed class EarlierCandidate
        {
            public string PackId;
            public Dictionary<string, string> Members;
            public int Shared;
        }

        /// <summary>Every installed pack that qualifies as a possible earlier version, best first (most members shared with
        /// this pack, then the smallest pack id): what an explicit choice lists (Codex's re-review of 309, P1 2).</summary>
        internal static List<EarlierCandidate> EarlierCandidates(ICompanionManager pets, PackConversionResult pack, string packTitle)
        {
            var all = new List<EarlierCandidate>();
            string ignored;
            int count;
            EarlierVersion(pets, pack, packTitle, all, out ignored, out count);
            return all.OrderByDescending(c => c.Shared).ThenBy(c => c.PackId, StringComparer.Ordinal).ToList();
        }

        private static Dictionary<string, string> EarlierVersion(ICompanionManager pets, PackConversionResult pack, string packTitle,
            List<EarlierCandidate> all, out string candidatePackId, out int candidates)
        {
            candidatePackId = null;
            candidates = 0;
            var none = new Dictionary<string, string>(StringComparer.Ordinal);
            if (pets == null || pack == null || string.IsNullOrEmpty(pack.MainMember)) return none;
            IReadOnlyList<CompanionTypeInfo> installed;
            try { installed = pets.InstalledTypes(); }
            catch (Exception) { return none; }
            if (installed == null) return none;
            var keys = new HashSet<string>(pack.Members.Where(m => m != null).Select(m => m.SourceKey), StringComparer.Ordinal);
            Dictionary<string, string> best = none;
            string bestId = null;
            int bestShared = -1;
            foreach (IGrouping<string, CompanionTypeInfo> group in installed
                .Where(t => t != null && !t.IsBuiltIn && !string.IsNullOrEmpty(t.PackId) && !string.Equals(t.PackId, pack.PackId, StringComparison.Ordinal)
                            && !string.IsNullOrEmpty(t.TypeId) && !string.IsNullOrEmpty(t.PackMember))
                .GroupBy(t => t.PackId, StringComparer.Ordinal))
            {
                var members = new Dictionary<string, string>(StringComparer.Ordinal);
                bool fromTitle = true;
                foreach (CompanionTypeInfo t in group.OrderBy(t => t.TypeId, StringComparer.OrdinalIgnoreCase))
                {
                    if (!IsInstallIdOf(t.TypeId, packTitle, t.PackMember)) { fromTitle = false; break; }
                    if (!members.ContainsKey(t.PackMember)) members.Add(t.PackMember, t.TypeId);
                }
                if (!fromTitle || !members.ContainsKey(pack.MainMember)) continue;
                candidates++;
                int shared = members.Keys.Count(keys.Contains);
                if (all != null) all.Add(new EarlierCandidate { PackId = group.Key, Members = members, Shared = shared });
                if (shared > bestShared || (shared == bestShared && string.CompareOrdinal(group.Key, bestId) < 0))
                {
                    best = members;
                    bestId = group.Key;
                    bestShared = shared;
                }
            }
            candidatePackId = bestId;
            return best;
        }

        /// <summary>Whether <paramref name="id"/> is an id a first install of <paramref name="packTitle"/> gives the member
        /// <paramref name="key"/> (<see cref="PackInstallIds"/>): the base id, or it with a "-n" suffix (n of 2 or more),
        /// ignoring case as the host's ids do. Pure.</summary>
        internal static bool IsInstallIdOf(string id, string packTitle, string key)
        {
            if (string.IsNullOrEmpty(id) || key == null) return false;
            string slug = SafeId((packTitle ?? "") + " " + key);
            if (string.Equals(id, FitId(slug, ""), StringComparison.OrdinalIgnoreCase)) return true;
            int dash = id.LastIndexOf('-');
            int n;
            return dash > 0 && int.TryParse(id.Substring(dash + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out n)
                && n >= 2 && string.Equals(id, FitId(slug, "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture)), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The question "Install pack" asks before replacing a POSSIBLE earlier version of the pack
        /// (<see cref="EarlierVersion"/>). The match is by the ids this title gives and the main member's key, never by
        /// content, so two titles whose ids read the same ("Demo!" and "Demo+" both give "demo-...", or titles that differ
        /// only past the id's length limit) match each other: the question says so and names the installed pack it means by
        /// its pack id and member ids, and how many others matched too (Codex's review of 309, P1). Pure.</summary>
        internal static string EarlierVersionQuestion(string packTitle, IReadOnlyDictionary<string, string> earlier,
            string candidatePackId, int candidates)
        {
            var parts = earlier.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => "'" + p.Key + "' as '" + p.Value + "'");
            string others = candidates > 1
                ? " " + (candidates - 1) + (candidates == 2 ? " other installed pack matches" : " other installed packs match")
                  + " the same way; this is the one sharing the most members with this pack."
                : "";
            return "A possible earlier version of the pack '" + packTitle + "' is installed: pack " + (candidatePackId ?? "(no id)")
                + ", with " + string.Join(", ", parts) + "." + others + "\n\n" +
                "It matches because its ids are the ones this title gives its members and it has this pack's main member, not " +
                "because its content is related: another pack whose title gives the same ids (such as 'Demo!' and 'Demo+') " +
                "matches too. Replace it with this version? Every member it shares with this version is written again under " +
                "the id it already has, so the companions you added keep working; a member new to this version gets a new id, " +
                "and a member this version no longer has stays installed. No: nothing is installed. To keep both, cancel and " +
                "give this pack another title.";
        }

        /// <summary>The question when part of THIS pack is installed and a possible earlier version holds the rest: a
        /// replace that stopped part way (Codex's review of 309, P1). Both are replaced under the ids they have. Pure.</summary>
        internal static string ResumeQuestion(string packTitle, IReadOnlyDictionary<string, string> prior,
            IReadOnlyDictionary<string, string> rest, string candidatePackId)
        {
            Func<IReadOnlyDictionary<string, string>, string> list = d => string.Join(", ",
                d.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => "'" + p.Key + "' as '" + p.Value + "'"));
            return "The pack '" + packTitle + "' is installed in part: " + list(prior) + ". The rest is still a possible " +
                "earlier version of it (pack " + (candidatePackId ?? "(no id)") + "): " + list(rest) + ", as a replace that " +
                "stopped part way leaves it.\n\nFinish the replace? Every member is written again under the id it already " +
                "has, so the companions you added keep working; a member not installed yet gets a new id.";
        }

        /// <summary>The identity of each id's current occupant (its pack id and member key, "" when the id is not
        /// installed), read when the replace question is asked, so the write can tell that an occupant changed while the
        /// question was open (Codex's review of 309, P1).</summary>
        internal static Dictionary<string, string> Occupants(ICompanionManager pets, IEnumerable<string> ids)
        {
            // Codex's re-review (P1): a listing that fails or answers null proves no id vacant; it is null here, and every
            // caller refuses rather than writing.
            Dictionary<string, string> installed = InstalledOwners(pets);
            if (installed == null) return null;
            var occupants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string id in ids)
            {
                if (string.IsNullOrEmpty(id) || occupants.ContainsKey(id)) continue;
                string who;
                occupants.Add(id, installed.TryGetValue(id, out who) ? who : "");
            }
            return occupants;
        }

        /// <summary>Every installed id's owner (its pack id and member key), or null when the companion service cannot list
        /// them (it threw, or answered null): fail closed, since an unread listing proves nothing vacant.</summary>
        internal static Dictionary<string, string> InstalledOwners(ICompanionManager pets)
        {
            IReadOnlyList<CompanionTypeInfo> types;
            try { types = pets == null ? null : pets.InstalledTypes(); }
            catch (Exception) { return null; }
            if (types == null) return null;
            var installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (CompanionTypeInfo t in types)
                if (t != null && !string.IsNullOrEmpty(t.TypeId) && !installed.ContainsKey(t.TypeId))
                    installed.Add(t.TypeId, (t.PackId ?? "") + " member " + (t.PackMember ?? ""));
            return installed;
        }

        /// <summary>
        /// The target map an author approved for a replace of a possible earlier version, kept in Companion Studio's settings
        /// under the NEW pack's id until that install completes (Codex's re-review of 309, P1 2): the candidate pack id and
        /// the id each member key is written under. A retry uses this map and only it, so writing the first members of one
        /// candidate can never make the retry choose another (the ranking counts shared members, which those writes change).
        /// </summary>
        internal sealed class ReplacePlan
        {
            public string Candidate;
            public Dictionary<string, string> Members = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        internal static string PlanKey(string packId) { return "packReplacePlan:" + (packId ?? ""); }

        /// <summary>The approved map for <paramref name="packId"/>, or null (none, cleared, or unreadable).</summary>
        internal static ReplacePlan LoadPlan(IModuleSettings plans, string packId)
        {
            if (plans == null || string.IsNullOrEmpty(packId)) return null;
            string text;
            try { text = plans.Get(PlanKey(packId), ""); }
            catch (Exception) { return null; }
            if (string.IsNullOrEmpty(text)) return null;
            try
            {
                var root = System.Text.Json.Nodes.JsonNode.Parse(text) as System.Text.Json.Nodes.JsonObject;
                var members = root == null ? null : root["members"] as System.Text.Json.Nodes.JsonObject;
                string candidate = root == null ? null : (string)root["candidate"];
                if (members == null || string.IsNullOrEmpty(candidate)) return null;
                var plan = new ReplacePlan { Candidate = candidate };
                foreach (KeyValuePair<string, System.Text.Json.Nodes.JsonNode> m in members)
                {
                    string id = m.Value == null ? null : (string)m.Value;
                    if (!string.IsNullOrEmpty(id)) plan.Members[m.Key] = id;
                }
                return plan.Members.Count > 0 ? plan : null;
            }
            catch (Exception) { return null; }
        }

        /// <summary>Keep (or, with null, clear) the approved map; true when the settings saved it.</summary>
        internal static bool SavePlan(IModuleSettings plans, string packId, ReplacePlan plan)
        {
            if (plans == null || string.IsNullOrEmpty(packId)) return false;
            try
            {
                string text = "";
                if (plan != null)
                {
                    var members = new System.Text.Json.Nodes.JsonObject();
                    foreach (KeyValuePair<string, string> m in plan.Members.OrderBy(p => p.Key, StringComparer.Ordinal)) members[m.Key] = m.Value;
                    text = new System.Text.Json.Nodes.JsonObject { ["candidate"] = plan.Candidate, ["members"] = members }.ToJsonString();
                }
                plans.Set(PlanKey(packId), text);
                return plans.Save();
            }
            catch (Exception) { return false; }
        }

        /// <summary>The explicit choice asked when part of this pack is installed, no approved map is kept, and more than one
        /// installed pack could hold the rest: every candidate is named, none is chosen for the author. Pure.</summary>
        internal static string ChooseEarlierQuestion(string packTitle, IReadOnlyDictionary<string, string> prior)
        {
            return "The pack '" + packTitle + "' is installed in part: " + string.Join(", ",
                prior.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => "'" + p.Key + "' as '" + p.Value + "'")) + ". More than one " +
                "installed pack could be the earlier version a replace was finishing, and Companion Studio kept no record of which " +
                "one you chose. Choose the one to replace, or cancel to install nothing:";
        }

        /// <summary>One line per candidate for the explicit choice: its pack id and every member id. Pure.</summary>
        internal static string CandidateLine(EarlierCandidate c)
        {
            return "pack " + c.PackId + ": " + string.Join(", ",
                c.Members.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => "'" + p.Key + "' as '" + p.Value + "'"));
        }

        /// <summary>What "Install pack" says when the installed companions cannot be listed.</summary>
        internal const string ListingUnavailable =
            "Nothing was installed: the installed companions could not be listed, so Companion Studio cannot tell which ids are free or who holds them.";

        /// <summary>What "Install pack" says when the pack on screen changed while its replace question was open.</summary>
        internal const string PackChangedUnderQuestion =
            "Nothing was installed: another pack was loaded while the replace question was open. Install pack installs the pack shown now.";

        /// <summary>
        /// "Install pack" from the click to the outcome, with the replace question and the pack shown afterwards
        /// injected, so the self-test drives the order without a dialog (SelectSkin's picker is injected the same way).
        /// <paramref name="pack"/> and <paramref name="packTitle"/> are what the window showed at the CLICK, and they
        /// are what is installed, with the replace map read for THAT pack's id. The question is modal and pumps
        /// messages, so a pack import already in flight can land under it and replace the window's pack; until
        /// 1.4.1 the window read its pack field again after the answer and installed the NEW pack's members with
        /// the PREVIOUS pack's replace map, writing them over the previous pack's installed ids (N-audit-1106-047).
        /// So after a yes, <paramref name="shownAfter"/> must still answer the same object, or nothing is
        /// installed and the outcome says why. Rejected: installing the captured pack anyway, which would replace an
        /// install the author can no longer see on screen and report it under the other pack's report.
        /// </summary>
        internal static PackInstallOutcome InstallPackAsked(PackConversionResult pack, string packTitle, ICompanionManager pets,
            Func<string, bool> confirmReplace, Func<PackConversionResult> shownAfter)
        {
            return InstallPackAsked(pack, packTitle, pets, confirmReplace, shownAfter, null, null);
        }

        /// <param name="plans">Where an approved replace map is kept until its install completes (Companion Studio's
        /// settings); null keeps none, so an ambiguous resume always asks <paramref name="chooseCandidate"/>.</param>
        /// <param name="chooseCandidate">The explicit choice (question, one line per candidate) answering the chosen index, or
        /// -1 to cancel; null cancels.</param>
        internal static PackInstallOutcome InstallPackAsked(PackConversionResult pack, string packTitle, ICompanionManager pets,
            Func<string, bool> confirmReplace, Func<PackConversionResult> shownAfter, IModuleSettings plans,
            Func<string, IReadOnlyList<string>, int> chooseCandidate)
        {
            if (!CanInstall(pack, pets != null))
                return new PackInstallOutcome { Message = "Nothing was installed: the converter did not accept the whole pack." };
            Dictionary<string, string> prior = PriorInstall(pets, pack.PackId);
            // N-audit-1106-309, and Codex's review of it (P1): a possible earlier version is looked for whether or not part
            // of this pack is installed already, and its members fill the keys this pack's own install lacks. A replace that
            // stopped part way (the main member is written last, so the earlier version still holds it) then resumes under
            // the ids it was replacing; asked only when this pack had no install, the retry gave the still-old members new
            // "-2" ids and left two main members in Add a companion.
            //
            // Codex's re-review (P1 2): the ranking counts shared members, and the first writes of a replace change it, so
            // a retry re-ranking from the library could pick ANOTHER candidate and call it the rest of the first. A retry
            // uses the map the author approved (ReplacePlan) and only it; with none kept and more than one candidate, the
            // author chooses explicitly from every candidate, named by pack id and member ids.
            string candidate;
            int candidates;
            bool chosen = false;
            Dictionary<string, string> earlier;
            ReplacePlan approved = LoadPlan(plans, pack.PackId);
            if (approved != null)
            {
                earlier = approved.Members;
                candidate = approved.Candidate;
                candidates = 1;
            }
            else
            {
                earlier = EarlierVersion(pets, pack, packTitle, out candidate, out candidates);
                if (prior.Count > 0 && candidates > 1)
                {
                    List<EarlierCandidate> every = EarlierCandidates(pets, pack, packTitle);
                    int pick = chooseCandidate == null ? -1 : chooseCandidate(ChooseEarlierQuestion(packTitle, prior), every.Select(CandidateLine).ToList());
                    if (pick < 0 || pick >= every.Count)
                        return new PackInstallOutcome { Message = "Install pack cancelled: no earlier version was chosen, and nothing was installed." };
                    earlier = every[pick].Members;
                    candidate = every[pick].PackId;
                    candidates = 1;
                    chosen = true;
                }
            }
            var rest = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> e in earlier)
                if (!prior.ContainsKey(e.Key) && !prior.Values.Contains(e.Value, StringComparer.OrdinalIgnoreCase)) rest.Add(e.Key, e.Value);
            var replace = new Dictionary<string, string>(prior, StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> r in rest) replace.Add(r.Key, r.Value);
            Dictionary<string, string> occupants = null;
            if (replace.Count > 0)
            {
                bool fromEarlier = prior.Count == 0;
                string question = fromEarlier ? EarlierVersionQuestion(packTitle, rest, candidate, candidates)
                    : rest.Count > 0 ? ResumeQuestion(packTitle, prior, rest, candidate)
                    : ReplaceQuestion(packTitle, prior);
                // Who holds each id NOW, as the question shows it; the writes compare again (InstallPack). A listing that
                // cannot be read refuses before the question: nothing it shows could be checked.
                occupants = Occupants(pets, replace.Values);
                if (occupants == null) return new PackInstallOutcome { Message = ListingUnavailable };
                // An explicit choice is the author's answer already; a second question would ask it again.
                if (!chosen && (confirmReplace == null || !confirmReplace(question)))
                    return new PackInstallOutcome { Message = fromEarlier
                        ? "Install pack cancelled: the possible earlier version stays installed as it was, and nothing was installed."
                        : "Install pack cancelled: the pack installed before is unchanged, and nothing was installed." };
                if (shownAfter == null || !ReferenceEquals(shownAfter(), pack))
                    return new PackInstallOutcome { Message = PackChangedUnderQuestion };
                // The approved target map, kept until this install completes, when an earlier version is part of it.
                if (candidate != null && rest.Count > 0)
                    SavePlan(plans, pack.PackId, new ReplacePlan { Candidate = candidate, Members = new Dictionary<string, string>(replace, StringComparer.Ordinal) });
            }
            PackInstallOutcome outcome = InstallPack(pack, packTitle, pets, replace.Count > 0 ? replace : null, occupants);
            // Done: the approved map is cleared, so a later Install pack of this pack starts afresh.
            if (outcome.Complete && (approved != null || (candidate != null && rest.Count > 0))) SavePlan(plans, pack.PackId, null);
            return outcome;
        }

        /// <summary>The question "Install pack" asks before replacing an earlier install of the same pack. Pure.</summary>
        internal static string ReplaceQuestion(string packTitle, IReadOnlyDictionary<string, string> prior)
        {
            var parts = prior.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => "'" + p.Key + "' as '" + p.Value + "'");
            return "The pack '" + packTitle + "' is installed already, in whole or in part: " + string.Join(", ", parts) + ".\n\n" +
                "Replace that install? Every member is written again under the id it already has, with the roles and " +
                "visibility chosen now, so the companions you added keep working; a member not installed yet gets a new id. " +
                "A second copy is not offered: the app uses one installed copy of each member of a pack, so a copy would " +
                "never run.";
        }

        /// <summary>
        /// Install every member of an accepted pack, as <see cref="InstallPack(PackConversionResult, string, ICompanionManager)"/>
        /// does, or REPLACE an earlier install of it: with <paramref name="replace"/> (member key to installed id, from
        /// <see cref="PriorInstall"/>) a member already installed is written again under its own id, so nothing gets a
        /// "-2" copy the host's index would ignore, and only a member new to the pack gets a fresh id. A member the earlier
        /// install had and this pack lacks is left installed, and the outcome names it: removing it is the user's call.
        /// </summary>
        internal static PackInstallOutcome InstallPack(PackConversionResult result, string packTitle, ICompanionManager pets,
            IReadOnlyDictionary<string, string> replace)
        {
            return InstallPack(result, packTitle, pets, replace, null);
        }

        /// <param name="occupants">Who held each replaced id when the replace question was asked (<see cref="Occupants"/>), or
        /// null: before anything is written each id must still be held by the same pack and member, or nothing is installed
        /// and the outcome names the id (Codex's review of 309, P1: the consent was to replace THAT install).</param>
        internal static PackInstallOutcome InstallPack(PackConversionResult result, string packTitle, ICompanionManager pets,
            IReadOnlyDictionary<string, string> replace, IReadOnlyDictionary<string, string> occupants)
        {
            var outcome = new PackInstallOutcome();
            if (result == null || !result.Accepted)
            {
                outcome.Message = "Nothing was installed: the converter did not accept the whole pack.";
                return outcome;
            }
            if (pets == null)
            {
                outcome.Message = "Nothing was installed: no companion service is available (Companion Studio needs the Companions permission).";
                return outcome;
            }

            // The listing the fresh ids are allocated from, read now, after any question (Codex's re-review, P1). One that
            // cannot be read stops the install: it proves no id free.
            Dictionary<string, string> listed = InstalledOwners(pets);
            if (listed == null)
            {
                outcome.Message = ListingUnavailable;
                return outcome;
            }
            var taken = new List<string>(listed.Keys);
            if (occupants != null && occupants.Count > 0)
            {
                Dictionary<string, string> now = Occupants(pets, occupants.Keys);
                if (now == null)
                {
                    outcome.Message = ListingUnavailable;
                    return outcome;
                }
                foreach (KeyValuePair<string, string> was in occupants.OrderBy(o => o.Key, StringComparer.OrdinalIgnoreCase))
                {
                    string current;
                    now.TryGetValue(was.Key, out current);
                    if (string.Equals(current ?? "", was.Value, StringComparison.Ordinal)) continue;
                    outcome.Message = "Nothing was installed: '" + was.Key + "' changed while the replace question was open (it was "
                        + Described(was.Value) + ", it is now " + Described(current) + "), so the replace you agreed to no longer "
                        + "names what is installed. Install pack again to be asked about the install as it is now.";
                    return outcome;
                }
            }

            List<PackMemberConversionResult> order = result.Members
                .Where(m => !string.Equals(m.SourceKey, result.MainMember, StringComparison.Ordinal))
                .Concat(result.Members.Where(m => string.Equals(m.SourceKey, result.MainMember, StringComparison.Ordinal)))
                .ToList();
            // A replace keeps every installed member's own id; only a member new to the pack is given one, unique against
            // everything installed (the replaced ids included, which are in the installed list already).
            bool replacing = replace != null && replace.Count > 0;
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            if (replacing)
                foreach (PackMemberConversionResult m in order)
                {
                    string keptId;
                    if (replace.TryGetValue(m.SourceKey, out keptId) && !string.IsNullOrEmpty(keptId)) ids[m.SourceKey] = keptId;
                }
            foreach (KeyValuePair<string, string> fresh in PackInstallIds(packTitle,
                         order.Select(m => m.SourceKey).Where(k => !ids.ContainsKey(k)), taken))
                ids[fresh.Key] = fresh.Value;
            // The owner each write expects: a replaced id's is the one the question showed (occupants), else the one listed
            // now; a fresh id's is none (vacant).
            var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> k in ids)
            {
                string owner = "";
                if (replacing && replace.ContainsKey(k.Key))
                {
                    if (occupants == null || !occupants.TryGetValue(k.Value, out owner)) listed.TryGetValue(k.Value, out owner);
                }
                expected[k.Value] = owner ?? "";
            }

            foreach (PackMemberConversionResult member in order)
            {
                string id = ids[member.SourceKey];
                // Codex's re-review (P1): each write checks ITS OWN target immediately before it, so a later member's id that
                // changed owner (or was taken, for a fresh id) after an earlier member was written is never overwritten.
                // CompanionHost.InstallType replaces a file atomically but takes no expected owner; Companion Studio is the
                // only module that writes pack members, and it writes them one at a time on its UI thread, so the check here
                // is the whole precondition (DESIGN-REGISTER, bl/b). A listing that fails stops the install.
                Dictionary<string, string> before = Occupants(pets, new[] { id });
                string shown = expected[id], found = before == null ? null : before[id];
                if (before == null || !string.Equals(found, shown, StringComparison.Ordinal))
                {
                    outcome.FailedKey = member.SourceKey;
                    outcome.Message = StoppedBeforeWrite(member.SourceKey, id, before == null ? null : Described(shown), before == null ? null : Described(found), outcome);
                    return outcome;
                }
                string error;
                bool ok;
                if (member.Disposition != PackMemberDisposition.Prepared || string.IsNullOrEmpty(member.EmittedXml))
                {
                    // Unreachable while Accepted means what it says; stopping here is the honest answer if it ever does not.
                    ok = false;
                    error = "the converter prepared no document for it";
                }
                else
                {
                    try { ok = pets.InstallType(id, member.EmittedXml, out error); }
                    catch (Exception ex) { ok = false; error = ex.Message; }
                }
                if (!ok)
                {
                    outcome.FailedKey = member.SourceKey;
                    outcome.Message = PartialInstallMessage(member.SourceKey, id, error, outcome, result.MainMember, HiddenKeys(result),
                        replacing ? replace : null);
                    return outcome;
                }
                outcome.InstalledKeys.Add(member.SourceKey);
                outcome.InstalledIds.Add(id);
            }
            outcome.Complete = true;
            string mainId = ids[result.MainMember];
            if (!replacing)
            {
                outcome.Message = "Installed the pack: " + outcome.InstalledKeys.Count + " member(s). Add '" + result.MainMember +
                    "' (installed as '" + mainId + "') from Add a companion; its other members arrive through it.";
                return outcome;
            }
            outcome.Replaced = true;
            int kept = outcome.InstalledKeys.Count(k => replace.ContainsKey(k));
            string text = "Replaced the installed pack: " + kept + " member(s) written again under the ids they had";
            int added = outcome.InstalledKeys.Count - kept;
            if (added > 0) text += ", " + added + " new member(s) added";
            text += ". '" + result.MainMember + "' is still '" + mainId + "' in Add a companion.";
            var left = replace.Where(p => !ids.ContainsKey(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => "'" + p.Key + "' as '" + p.Value + "'").ToList();
            if (left.Count > 0)
                text += " Still installed from before, and no longer in this pack: " + string.Join(", ", left) + ".";
            outcome.Message = text;
            return outcome;
        }

        private static string Described(string occupant)
        {
            return string.IsNullOrEmpty(occupant) ? "not installed" : "pack " + occupant;
        }

        /// <summary>The stop before a write whose target changed (or could not be read), naming exactly the writes that went
        /// in before it and the ones that did not. Pure.</summary>
        internal static string StoppedBeforeWrite(string key, string id, string shown, string found, PackInstallOutcome written)
        {
            string why = shown == null
                ? "the installed companions could not be listed, so its id could not be checked"
                : "'" + id + "' is no longer what Install pack showed (it was " + shown + ", it is now " + found + ")";
            var done = new List<string>();
            for (int i = 0; i < written.InstalledKeys.Count; i++) done.Add("'" + written.InstalledKeys[i] + "' as '" + written.InstalledIds[i] + "'");
            return "Stopped before writing '" + key + "' as '" + id + "': " + why + ". "
                + (done.Count == 0 ? "Nothing was written." : "Written before the stop: " + string.Join(", ", done) + ".")
                + " Not written: '" + key + "' and every member after it. Install pack again to be asked about the install as it is now.";
        }

        /// <summary>Every prepared member's document by its exact key: what "Preview pack" hands the host. Pure.</summary>
        internal static Dictionary<string, string> PreviewMembers(PackConversionResult result)
        {
            var members = new Dictionary<string, string>(StringComparer.Ordinal);
            if (result == null) return members;
            foreach (PackMemberConversionResult m in result.Members)
                if (m != null && m.Disposition == PackMemberDisposition.Prepared && !string.IsNullOrEmpty(m.EmittedXml) && !members.ContainsKey(m.SourceKey))
                    members.Add(m.SourceKey, m.EmittedXml);
            return members;
        }

        /// <summary>
        /// "Preview pack": the WHOLE pack through the host's pack preview (ICompanionPackPreview, host 1.10.0), every
        /// prepared member with its exact key and the main member's key, so the main member arrives as its startup says
        /// (an egg) and hatches, transforms and breeds into the other members inside the preview. Only an accepted pack:
        /// a refused one is missing members its references name. Null with the reason in <paramref name="error"/> when the
        /// host refuses, cannot preview a pack, or throws; the caller owns and removes the returned handle, and removing it
        /// removes every companion the preview produced.
        /// </summary>
        internal static ICompanionPreview PreviewPack(PackConversionResult result, ICompanionManager pets, out string error)
        {
            error = null;
            if (result == null || !result.Accepted) { error = "Only a pack the converter accepted whole can be previewed."; return null; }
            ICompanionPackPreview packs = pets as ICompanionPackPreview;
            if (packs == null) { error = "This app cannot preview a whole pack (it needs version 1.10.0 or later)."; return null; }
            try { return packs.SpawnPackPreview(PreviewMembers(result), result.MainMember, out error); }
            catch (Exception ex) { error = ex.Message; return null; }
        }

        /// <summary>The members whose emitted header marks them hidden: the ones Add a companion leaves out. Pure.</summary>
        internal static HashSet<string> HiddenKeys(PackConversionResult result)
        {
            var hidden = new HashSet<string>(StringComparer.Ordinal);
            if (result == null) return hidden;
            foreach (PackMemberConversionResult m in result.Members)
                if (m != null && m.Root != null && m.Root.Header != null && m.Root.Header.Pack != null && m.Root.Header.Pack.Hidden)
                    hidden.Add(m.SourceKey);
            return hidden;
        }

        /// <summary>"Stopped installing the pack at 'B' (as 'p-b'): reason. Already installed: 'A' as 'p-a'. ..." and what
        /// Add a companion lists now: only the visible members already installed, each on its own, since it drops only
        /// hidden members (review item 3: this said the pack "cannot be added yet", which a visible member contradicts).
        /// Pure.
        ///
        /// A REPLACE that stops (<paramref name="replace"/>, the earlier install by member key) is worded on its own
        /// (N-audit-1106-310): until 1.4.1 it said the main member was not installed and that the members written so
        /// far were listed "without the rest of the pack", while the earlier install's main member and the rest of the
        /// pack were still installed. The host writes each document atomically (CompanionHost.InstallType), so a
        /// member not yet written again, the one that failed included, is still the earlier install's.</summary>
        internal static string PartialInstallMessage(string failedKey, string failedId, string error, PackInstallOutcome outcome, string mainKey,
            ICollection<string> hiddenKeys, IReadOnlyDictionary<string, string> replace)
        {
            string reason = string.IsNullOrWhiteSpace(error) ? "the host refused it." : error.Trim();
            if (replace != null && replace.Count > 0)
            {
                string replacing = "Stopped replacing the installed pack at '" + failedKey + "' (as '" + failedId + "'): " + reason;
                var written = new List<string>();
                for (int i = 0; i < outcome.InstalledKeys.Count; i++)
                    written.Add("'" + outcome.InstalledKeys[i] + "' as '" + outcome.InstalledIds[i] + "'");
                replacing += written.Count == 0 ? " Nothing was written yet." : " Written now: " + string.Join(", ", written) + ".";
                List<string> before = replace.Where(p => !outcome.InstalledKeys.Contains(p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => "'" + p.Key + "' as '" + p.Value + "'").ToList();
                if (before.Count > 0) replacing += " Still as the earlier install left them: " + string.Join(", ", before) + ".";
                if (!replace.ContainsKey(mainKey)) replacing += " The main member is not installed yet.";
                return replacing + " Install pack again to finish: it replaces these under the same ids.";
            }
            string text = "Stopped installing the pack at '" + failedKey + "' (as '" + failedId + "'): " + reason;
            if (outcome.InstalledKeys.Count == 0) return text + " Nothing was installed.";
            var parts = new List<string>();
            var addable = new List<string>();
            for (int i = 0; i < outcome.InstalledKeys.Count; i++)
            {
                string part = "'" + outcome.InstalledKeys[i] + "' as '" + outcome.InstalledIds[i] + "'";
                parts.Add(part);
                if (hiddenKeys == null || !hiddenKeys.Contains(outcome.InstalledKeys[i])) addable.Add(part);
            }
            text += " Already installed: " + string.Join(", ", parts) + ".";
            if (!outcome.InstalledKeys.Contains(mainKey))
            {
                text += addable.Count == 0
                    ? " The main member was not installed, and every member above is hidden, so Add a companion lists none of them yet."
                    : " The main member was not installed. Add a companion already lists " + string.Join(", ", addable) +
                      (addable.Count == 1 ? " on its own, without the rest of the pack, because it is not hidden."
                                          : ", each on its own, without the rest of the pack, because they are not hidden.");
                text += " Install pack again to finish: it replaces these under the same ids.";
            }
            return text;
        }

        /// <summary>One line per member for the pack report: key, role, verdict, residue count and the first error. Pure.</summary>
        internal static string MemberRow(PackMemberConversionResult member, PackConversionOptions options)
        {
            if (member == null) return "";
            PackMemberOptions chosen = null;
            if (options != null && options.Members != null) options.Members.TryGetValue(member.SourceKey, out chosen);
            string role = chosen != null && chosen.Role != null ? chosen.Role : "form";
            if (chosen != null && chosen.Hidden == true) role += ", hidden";
            int residue = member.Residue == null ? 0 : member.Residue.Total;
            string row = member.SourceKey + "   (" + role + ")   " +
                (member.Disposition == PackMemberDisposition.Prepared ? "✓ prepared" : "✗ refused") +
                "   " + residue + " not converted";
            if (!string.IsNullOrWhiteSpace(member.Error)) row += "   " + member.Error.Trim();
            return row;
        }

        /// <summary>The action the pack report offers after a strict refusal that recovery can lift (decision 64).</summary>
        internal const string RecoveryAction = "Import with recovery";

        /// <summary>
        /// Decision 64: whether the report offers <see cref="RecoveryAction"/>. Studio converts every pack strictly first
        /// (<see cref="SelectPackOptions"/> never selects recovery); only a refusal that names a next entry with no root
        /// behaviour (TICK_NEXT_MISSING) can be lifted, and only the author's click on the action asks for it. A refusal
        /// for a scripted one (TICK_NEXT_MISSING_SCRIPTED) is not lifted by recovery, so on its own it offers nothing. Pure.
        /// </summary>
        internal static bool OffersRecovery(PackConversionResult result, PackConversionOptions options)
        {
            if (result == null || result.Accepted || options == null || options.RecoverMissingNext) return false;
            return HasRefusal(result, "TICK_NEXT_MISSING:") || SoundRefusals.Any(code => HasRefusal(result, code));
        }

        /// <summary>pf/sound-limits: the refusals for a played clip the host cannot carry, which recovery lifts by dropping
        /// the clip (policy:sound-clip-dropped): past 60 s decoded, past the per-clip limit, or past the document total.</summary>
        internal static readonly string[] SoundRefusals = { "TICK_SOUND_DECODE_LIMIT:", "TICK_SOUND_CLIP_LIMIT:", "TICK_SOUND_DOCUMENT_LIMIT:" };

        private static bool HasRefusal(PackConversionResult result, string code)
        {
            return result != null && result.Errors.Any(e => e.IndexOf(code, StringComparison.Ordinal) >= 0);
        }

        /// <summary>The options of <paramref name="options"/> with recovery selected, as a copy: the strict options the
        /// author chose stay as they were. Called only from the author's click on <see cref="RecoveryAction"/>.</summary>
        internal static PackConversionOptions WithRecovery(PackConversionOptions options)
        {
            return new PackConversionOptions
            {
                MainMember = options.MainMember,
                Members = options.Members == null ? null : new Dictionary<string, PackMemberOptions>(options.Members, StringComparer.Ordinal),
                Startup = options.Startup,
                IncludeParityMaps = options.IncludeParityMaps,
                RecoverMissingNext = true,
            };
        }

        /// <summary>The line the pack report adds about recovery: what the action does, when it is offered; that the
        /// dropped entries are listed above, when the author chose it; otherwise nothing. Pure.</summary>
        internal static string RecoveryNote(PackConversionResult result, PackConversionOptions options)
        {
            if (OffersRecovery(result, options))
            {
                var notes = new List<string>();
                if (HasRefusal(result, "TICK_NEXT_MISSING:"))
                    notes.Add("This pack's next lists name behaviours it does not define; the original program stops every companion "
                        + "when one of those entries ends. \u201C" + RecoveryAction + "\u201D converts it again without those entries, "
                        + "and lists each one here before you install.");
                if (SoundRefusals.Any(code => HasRefusal(result, code)))
                    notes.Add("This pack has sound clips the original program plays and this app cannot carry (longer than 60 s, "
                        + "larger than one clip may be, or more audio than one companion may hold). \u201C" + RecoveryAction + "\u201D "
                        + "converts it again without those clips: the poses that name them keep their timing and play no sound, and "
                        + "each clip is listed here before you install.");
                return string.Join(" ", notes);
            }
            if (result != null && options != null && options.RecoverMissingNext)
            {
                // Review of 52fe1fab: a retry with recovery can itself be refused (a refusal recovery does not lift, beside
                // one it does). It says so, and gives no install advice: nothing can be installed (CanInstall).
                if (!result.Accepted)
                    return RecoveryRefusedNote;
                if (DroppedClipsByRecovery(result) > 0)
                    return "Converted with recovery: every dropped next entry and sound clip is listed above (policy:next-missing-dropped, "
                        + SoundRecoveryPolicy + ", differences from the original program, which plays those clips). Install pack "
                        + "installs the pack without them.";
                return "Converted with recovery: every dropped next entry is listed above (policy:next-missing-dropped, a "
                    + "difference from the original program). Install pack installs the pack without them.";
            }
            return null;
        }

        /// <summary>The note after a retry with recovery that was itself refused: the refusal listed above is not one
        /// recovery lifts, and nothing can be installed.</summary>
        internal const string RecoveryRefusedNote = "Converted again with recovery, and still not accepted: the refusal listed above "
            + "is not one recovery lifts, so nothing can be installed from this pack.";

        /// <summary>The policy tag the converter puts on each next entry recovery dropped (PD-1: one Dropped residue item
        /// per entry, in its member's residue).</summary>
        internal const string RecoveryPolicy = "policy:next-missing-dropped";

        /// <summary>How many next entries recovery dropped across the pack: the members' Dropped residue items that carry
        /// <see cref="RecoveryPolicy"/>. Pure.</summary>
        internal static int DroppedByRecovery(PackConversionResult result)
        {
            if (result == null) return 0;
            return result.Members.Sum(m => m.Residue == null ? 0
                : m.Residue.Dropped.Count(i => i.Detail != null && i.Detail.IndexOf(RecoveryPolicy, StringComparison.Ordinal) >= 0));
        }

        /// <summary>The policy tag the converter puts on each played clip recovery dropped (pf/sound-limits: one Dropped
        /// residue item per clip, in its member's residue).</summary>
        internal const string SoundRecoveryPolicy = "policy:sound-clip-dropped";

        /// <summary>How many played clips recovery dropped across the pack: the members' Dropped residue items that carry
        /// <see cref="SoundRecoveryPolicy"/>. Pure.</summary>
        internal static int DroppedClipsByRecovery(PackConversionResult result)
        {
            int clips = 0;
            if (result != null)
                foreach (PackMemberConversionResult member in result.Members)
                    if (member.Residue != null)
                        clips += member.Residue.Dropped.Count(i => i.Detail != null && i.Detail.IndexOf(SoundRecoveryPolicy, StringComparison.Ordinal) >= 0);
            return clips;
        }

        /// <summary>
        /// The start of every status line while a pack is shown: "Pack 'X' accepted. " or "Pack 'X' not accepted: first
        /// error. ", then, when the author chose recovery, that it was converted with recovery and how many next entries
        /// that dropped. The main member's analysis writes its verdict after this prefix, so the recovery stays said
        /// (Round 8: a status written once by the recovery click was overwritten by that verdict two seconds later). Pure.
        /// </summary>
        internal static string StatusPrefix(PackConversionResult result, PackConversionOptions options, string title)
        {
            if (result == null) return "";
            string verdict = result.Accepted
                ? "Pack '" + title + "' accepted. "
                : "Pack '" + title + "' not accepted" + (string.IsNullOrWhiteSpace(result.Error) ? "" : ": " + result.Error.Trim().TrimEnd('.')) + ". ";
            if (options == null || !options.RecoverMissingNext) return verdict;
            // Review of 52fe1fab: a refused retry reports no recovery counts, which read as a recovered pack.
            if (!result.Accepted) return verdict + "Recovery did not lift this refusal. ";
            int clips = DroppedClipsByRecovery(result);
            return verdict + "Converted with recovery: " + DroppedByRecovery(result) + " dropped next entry(s)"
                + (clips > 0 ? " and " + clips + " dropped sound clip(s)" : "") + ", each listed in the pack report. ";
        }

        /// <summary>
        /// The status for a refused member's row: the pack prefix, then that the member was refused and has no document.
        /// The member's own error is said ONCE (N-shimeji-1106-14): the converter files a refused member's error among
        /// the pack's errors as "Image set 'X': error", so when it is the pack's first error the prefix already carries
        /// it, and until 1.4.1 the row appended it again in brackets. Another member's error stays in brackets. Pure.
        /// </summary>
        internal static string RefusedMemberStatus(PackConversionResult result, PackConversionOptions options, string title,
            PackMemberConversionResult member)
        {
            string prefix = StatusPrefix(result, options, title);
            string key = member == null ? "" : member.SourceKey;
            string error = (member == null || member.Error == null ? "no document was prepared" : member.Error).Trim().TrimEnd('.');
            bool said = error.Length > 0 && prefix.IndexOf(error, StringComparison.Ordinal) >= 0;
            return prefix + "'" + key + "' was refused" + (said ? "" : " (" + error + ")") +
                ". It has no document to open; its notes are under Import loss.";
        }

        /// <summary>Whether <paramref name="path"/> is <paramref name="root"/> or a folder under it, comparing full paths and
        /// ignoring case as Windows does. False for a null or malformed path. Pure.</summary>
        internal static bool LivesUnder(string path, string root)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root)) return false;
            try
            {
                string p = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return string.Equals(p, r, StringComparison.OrdinalIgnoreCase)
                    || p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception) { return false; }
        }

        /// <summary>The pack report's summary: the verdict, the pack id when there is one, then the converter's errors and
        /// warnings, each on its own line. Only a pack with a prepared member says one can be opened. Pure.</summary>
        internal static string Summary(PackConversionResult result, string title)
        {
            if (result == null) return "";
            var lines = new List<string>();
            int prepared = result.Members.Count(m => m.Disposition == PackMemberDisposition.Prepared);
            lines.Add(result.Accepted
                ? "✓ Pack '" + title + "': accepted, " + result.Members.Count + " member(s). Install pack installs every one."
                : "✗ Pack '" + title + "': not accepted (" + prepared + " of " + result.Members.Count +
                  " member(s) prepared), so it cannot be installed." + (prepared > 0 ? " A prepared member can still be opened below." : ""));
            if (!string.IsNullOrEmpty(result.PackId)) lines.Add("Pack id: " + result.PackId);
            foreach (string e in result.Errors) lines.Add("✗ " + e);
            foreach (string w in result.Warnings) lines.Add("⚠ " + w);
            return string.Join("\n", lines);
        }
    }
}
