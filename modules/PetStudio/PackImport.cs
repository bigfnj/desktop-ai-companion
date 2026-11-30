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
    /// or "unused") or the source's own behaviour makes it a helper (<see cref="HelperShapedKeys"/>,
    /// N-studio-helper-role-default-01), and a startup is written only when the author chose one. Those are the dialog's
    /// starting rows; what the author chooses there is what is sent.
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
        /// make it; every other member is a visible form. The overload below also starts a helper-shaped member as a
        /// hidden helper.</summary>
        internal static List<PackMemberChoice> DefaultChoices(IEnumerable<string> keys, string mainKey)
        {
            return DefaultChoices(keys, mainKey, null);
        }

        /// <summary>As above, and a member in <paramref name="helperShaped"/> (<see cref="HelperShapedKeys"/>) starts as a
        /// hidden helper too (N-studio-helper-role-default-01): the source reaches it only as another member's BornMascot or
        /// TransformMascot target, and it removes itself, so as a visible form it appeared in Add a companion as a companion
        /// of its own and vanished on arrival. Only the starting row: the author's role and Hidden choices are sent as made.</summary>
        internal static List<PackMemberChoice> DefaultChoices(IEnumerable<string> keys, string mainKey, ICollection<string> helperShaped)
        {
            var rows = new List<PackMemberChoice>();
            foreach (string key in (keys ?? Enumerable.Empty<string>()).Where(k => !string.IsNullOrEmpty(k))
                .Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
            {
                if (string.Equals(key, mainKey, StringComparison.Ordinal))
                    rows.Add(new PackMemberChoice { Key = key, Role = RoleMain, Hidden = false });
                else if (SourceHidden(key) || (helperShaped != null && helperShaped.Contains(key)))
                    rows.Add(new PackMemberChoice { Key = key, Role = RoleHelper, Hidden = true });
                else
                    rows.Add(new PackMemberChoice { Key = key, Role = RoleForm, Hidden = false });
            }
            return rows;
        }

        private const string ClassSelfDestruct = "com.group_finity.mascot.action.SelfDestruct";

        /// <summary>
        /// The members whose SOURCE says they are a helper (N-studio-helper-role-default-01), read from each member's
        /// configuration as the source loads it (ShimejiParser.ParseSourcePack): another member names it, by a literal value,
        /// as a BornMascot or TransformMascot target; every behaviour it has is Hidden; and every Sequence action it has ends,
        /// through its last step, in a SelfDestruct. The main member is never one. A member whose configuration cannot be
        /// read is not one either: the converter reports it. Never throws. Runs off the UI thread with the key listing.
        /// </summary>
        internal static HashSet<string> HelperShapedKeys(string packRoot, IEnumerable<string> keys, string mainKey)
        {
            var sources = new Dictionary<string, ShimejiSourceConfig>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(packRoot))
                foreach (string key in (keys ?? Enumerable.Empty<string>()).Where(k => !string.IsNullOrEmpty(k)).Distinct(StringComparer.Ordinal))
                {
                    try
                    {
                        if (ShimejiParser.HasSourceConfiguration(packRoot, key)) sources[key] = ShimejiParser.ParseSourcePack(packRoot, key);
                    }
                    catch (Exception) { }
                }
            return HelperShaped(sources, mainKey);
        }

        /// <summary><see cref="HelperShapedKeys"/> over parsed configurations. Pure.</summary>
        internal static HashSet<string> HelperShaped(IReadOnlyDictionary<string, ShimejiSourceConfig> sources, string mainKey)
        {
            var shaped = new HashSet<string>(StringComparer.Ordinal);
            if (sources == null) return shaped;
            var targets = new HashSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, ShimejiSourceConfig> member in sources)
            {
                if (member.Value == null || member.Value.Actions == null || member.Value.Actions.Root == null) continue;
                foreach (ShimejiSourceElement element in member.Value.Actions.Root.DescendantsAndSelf())
                    foreach (string parameter in new[] { "BornMascot", "TransformMascot" })
                    {
                        ShimejiSourceAttribute target = element.Attribute(parameter);
                        if (target != null && target.Cache == ShimejiSourceCache.Literal && !string.Equals(target.RawValue, member.Key, StringComparison.Ordinal))
                            targets.Add(target.RawValue);
                    }
            }
            foreach (KeyValuePair<string, ShimejiSourceConfig> member in sources)
                if (!string.Equals(member.Key, mainKey, StringComparison.Ordinal) && targets.Contains(member.Key)
                    && AllBehavioursHidden(member.Value) && AllSequencesSelfDestruct(member.Value))
                    shaped.Add(member.Key);
            return shaped;
        }

        /// <summary>At least one behaviour, and every one Hidden (the source's Boolean.parseBoolean: "true" ignoring case).</summary>
        private static bool AllBehavioursHidden(ShimejiSourceConfig source)
        {
            if (source == null || source.Behaviors == null || source.Behaviors.Root == null) return false;
            List<ShimejiSourceElement> behaviours = source.Behaviors.Root.DescendantsAndSelf().Where(e => e.Kind == ShimejiSourceKind.Behavior).ToList();
            return behaviours.Count > 0 && behaviours.All(b =>
            {
                ShimejiSourceAttribute hidden = b.Attribute("Hidden");
                return hidden != null && string.Equals(hidden.RawValue, "true", StringComparison.OrdinalIgnoreCase);
            });
        }

        /// <summary>At least one Sequence action, and every one ends in a SelfDestruct: its last step is a SelfDestruct, or
        /// a reference to one, or a Sequence that ends in one. The action type is read in the document's own schema (a
        /// Japanese document's 複合 is Sequence).</summary>
        private static bool AllSequencesSelfDestruct(ShimejiSourceConfig source)
        {
            if (source == null || source.Actions == null || source.Actions.Root == null) return false;
            ShimejiSourceDocument document = source.Actions;
            List<ShimejiSourceElement> actions = document.Root.DescendantsAndSelf().Where(e => e.Kind == ShimejiSourceKind.Action).ToList();
            var byName = new Dictionary<string, ShimejiSourceElement>(StringComparer.Ordinal);
            foreach (ShimejiSourceElement action in document.Root.Children.Where(c => c.Kind == ShimejiSourceKind.ActionList)
                         .SelectMany(list => list.Children).Where(c => c.Kind == ShimejiSourceKind.Action))
            {
                ShimejiSourceAttribute name = action.Attribute("Name");
                if (name != null && !byName.ContainsKey(name.RawValue)) byName.Add(name.RawValue, action);
            }
            List<ShimejiSourceElement> sequences = actions.Where(a => TypeIs(document, a, "Sequence")).ToList();
            return sequences.Count > 0 && sequences.All(s => EndsInSelfDestruct(document, s, byName, 0));
        }

        private static bool EndsInSelfDestruct(ShimejiSourceDocument document, ShimejiSourceElement step,
            Dictionary<string, ShimejiSourceElement> byName, int depth)
        {
            if (step == null || depth > 32) return false;
            if (step.Kind == ShimejiSourceKind.ActionReference)
            {
                ShimejiSourceAttribute name = step.Attribute("Name");
                ShimejiSourceElement referenced;
                return name != null && byName.TryGetValue(name.RawValue, out referenced) && EndsInSelfDestruct(document, referenced, byName, depth + 1);
            }
            if (step.Kind != ShimejiSourceKind.Action) return false;
            if (TypeIs(document, step, "Embedded"))
            {
                ShimejiSourceAttribute cls = step.Attribute("Class");
                return cls != null && string.Equals(cls.RawValue, ClassSelfDestruct, StringComparison.Ordinal);
            }
            if (!TypeIs(document, step, "Sequence")) return false;
            ShimejiSourceElement last = step.Children.LastOrDefault(c => c.Kind == ShimejiSourceKind.Action || c.Kind == ShimejiSourceKind.ActionReference);
            return EndsInSelfDestruct(document, last, byName, depth + 1);
        }

        private static bool TypeIs(ShimejiSourceDocument document, ShimejiSourceElement action, string type)
        {
            ShimejiSourceAttribute raw = action.Attribute("Type");
            return raw != null && string.Equals(raw.RawValue, ShimejiParser.SchemaString(document.Schema, type), StringComparison.Ordinal);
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
        /// pack has no id, nothing carries it, or the host cannot list its types (the install then lists again and
        /// refuses, <see cref="InstallPack(PackConversionResult, string, ICompanionManager, IReadOnlyDictionary{string, string})"/>).
        ///
        /// Only THIS pack's own install, by its pack id (N-audit-1106-309, revised by the owner to option (c) on
        /// 2026-11-28). An updated pack has a new pack id, so nothing here matches it and it installs beside the earlier
        /// copy under fresh ids, which the outcome says (<see cref="EarlierCopyNote"/>). Install pack does not offer another
        /// pack's folders for replace: three reviews found overwrite paths in the earlier-version replace and its resume,
        /// a multi-folder write inside a module the host gives no transaction, and it was withdrawn whole. What it does
        /// write is not conditional on the host's side; see <see cref="InstallPack(PackConversionResult, string, ICompanionManager, IReadOnlyDictionary{string, string})"/>.
        /// </summary>
        internal static Dictionary<string, string> PriorInstall(ICompanionManager pets, string packId)
        {
            return PriorInstall(pets, packId, HostLibrary.Of(pets));
        }

        /// <summary><see cref="PriorInstall(ICompanionManager, string)"/> over the listing <see cref="Listing"/> reads: the
        /// host's whole listing when <paramref name="library"/> offers it.</summary>
        internal static Dictionary<string, string> PriorInstall(ICompanionManager pets, string packId, HostLibrary library)
        {
            var prior = new Dictionary<string, string>(StringComparer.Ordinal);
            if (pets == null || string.IsNullOrEmpty(packId)) return prior;
            IReadOnlyList<CompanionTypeInfo> installed = Listing(pets, library);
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

        /// <summary>
        /// What a complete FRESH install adds about another installed pack whose main member sits under an id this title gives
        /// this pack's main member (<see cref="IsInstallIdOf"/>): most often an earlier copy of the same pack, which a changed
        /// source gives a new pack id. It is named, said to stay installed (this pack went in beside it, under ids the
        /// listing showed free), and how to remove it is said: its visible members have an Uninstall button in Options, Companions; its
        /// hidden members have no card there, so their folders are named for deleting by hand. "" when there is none. The
        /// match is by ids, not content, so the text says "may be". Pure.
        /// </summary>
        internal static string EarlierCopyNote(IReadOnlyList<CompanionTypeInfo> installed, PackConversionResult pack, string packTitle,
            string libraryDirectory)
        {
            return EarlierCopyNote(installed, pack, packTitle, libraryDirectory, true);
        }

        /// <param name="current">Whether <paramref name="installed"/> is the listing as it is now, after the install. Only
        /// then is a card named by its caption (<see cref="CardName"/>); otherwise each earlier visible member is named by
        /// its installed id, since the caption the pane shows now cannot be known from an older listing (Codex's review of
        /// ade70ae9: the fallback named the card 'Alpha' while the pane showed 'Alpha (id)').</param>
        internal static string EarlierCopyNote(IReadOnlyList<CompanionTypeInfo> installed, PackConversionResult pack, string packTitle,
            string libraryDirectory, bool current)
        {
            if (installed == null || pack == null || string.IsNullOrEmpty(pack.MainMember)) return "";
            List<string> others = installed
                .Where(t => t != null && !t.IsBuiltIn && !string.IsNullOrEmpty(t.PackId) && !string.Equals(t.PackId, pack.PackId, StringComparison.Ordinal)
                            && string.Equals(t.PackMember, pack.MainMember, StringComparison.Ordinal) && IsInstallIdOf(t.TypeId, packTitle, t.PackMember))
                .Select(t => t.PackId).Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();
            if (others.Count == 0) return "";
            var text = new List<string>();
            foreach (string other in others)
            {
                List<CompanionTypeInfo> members = installed
                    .Where(t => t != null && !string.IsNullOrEmpty(t.TypeId) && string.Equals(t.PackId, other, StringComparison.Ordinal))
                    .OrderBy(t => t.TypeId, StringComparer.OrdinalIgnoreCase).ToList();
                string listed = string.Join(", ", members.Select(t => "'" + t.PackMember + "' as '" + t.TypeId + "'"));
                // Each visible member by its card, named as Options, Companions names it (N-studio-pack-beside-cards-01): the
                // earlier copy's main card shares its name with this pack's, so both cards show their ids, and so does this.
                // With no current listing, by id instead: the caption is not guessed.
                List<string> visible = members.Where(t => !t.PackHidden)
                    .Select(t => "'" + (current ? CardName(t, installed) : t.TypeId) + "'").ToList();
                List<string> hidden = members.Where(t => t.PackHidden).Select(t => "'" + t.TypeId + "'").ToList();
                string remove = current
                    ? "To remove it, uninstall the card" + (visible.Count == 1 ? " " : "s ") + string.Join(", ", visible) + " in Options, Companions"
                    : "To remove it, uninstall the companion" + (visible.Count == 1 ? " with id " : "s with ids ") + string.Join(", ", visible)
                      + " in Options, Companions";
                if (hidden.Count > 0)
                    remove += ", and delete the folder" + (hidden.Count == 1 ? " " : "s ") + string.Join(", ", hidden) + " of its hidden "
                        + (hidden.Count == 1 ? "member, which has" : "members, which have") + " no card there, from "
                        + (string.IsNullOrEmpty(libraryDirectory) ? "the companion library folder" : libraryDirectory);
                text.Add("An earlier copy of this pack may be installed: pack " + other + ", with " + listed + ". This pack went in "
                    + "beside it, under other ids, so it stays installed as it was. " + remove + ".");
            }
            return " " + string.Join(" ", text);
        }

        /// <summary>
        /// The name Options, Companions gives a type's card, by the host's own rule (CompanionsPaneControl.CardName,
        /// N-studio-pack-beside-cards-01): its display name, with its id in brackets when another card there shows the same
        /// name, ignoring case and surrounding spaces. The cards are the listed types Add a companion offers: a hidden pack
        /// member has none. The built-in default keeps its name. Pure.
        /// </summary>
        internal static string CardName(CompanionTypeInfo type, IEnumerable<CompanionTypeInfo> listed)
        {
            if (type == null) return "";
            string name = type.DisplayName ?? type.TypeId ?? "";
            if (type.IsBuiltIn || string.IsNullOrEmpty(type.TypeId) || listed == null) return name;
            foreach (CompanionTypeInfo other in listed)
            {
                if (other == null || other.PackHidden || ReferenceEquals(other, type)
                    || string.Equals(other.TypeId, type.TypeId, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals((other.DisplayName ?? other.TypeId ?? "").Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))
                    return name + " (" + type.TypeId + ")";
            }
            return name;
        }

        /// <summary>The identity of each id's current occupant (its pack id and member key, "" when the id is not
        /// installed), so a write can tell that an occupant changed since the question showed it (Codex's review of 309,
        /// P1).</summary>
        internal static Dictionary<string, string> Occupants(ICompanionManager pets, IEnumerable<string> ids, HostLibrary library = null)
        {
            // Codex's re-review (P1): a listing that fails or answers null says nothing about any id; it is null here, and
            // every caller refuses rather than writing.
            Dictionary<string, string> installed = InstalledOwners(pets, library);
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
        /// them (it threw, or answered null): fail closed. A listing that was read is still a best-effort picture, not proof
        /// that an id is free (InstallPack).</summary>
        internal static Dictionary<string, string> InstalledOwners(ICompanionManager pets, HostLibrary library = null)
        {
            IReadOnlyList<CompanionTypeInfo> types = Listing(pets, library);
            return types == null ? null : OwnersOf(types);
        }

        /// <summary>The installed types, or null when they cannot be listed: the service threw or answered null, or, on a
        /// host that offers the whole listing (<paramref name="library"/>), a pet root it could not read, which the plain
        /// InstalledTypes leaves out of a shorter list (Codex's third look at 309, P1 3).</summary>
        private static IReadOnlyList<CompanionTypeInfo> Listing(ICompanionManager pets, HostLibrary library)
        {
            if (library != null && library.List != null)
            {
                IReadOnlyList<CompanionTypeInfo> whole;
                string error;
                try { return library.List(out whole, out error) ? whole : null; }
                catch (Exception) { return null; }
            }
            try { return pets == null ? null : pets.InstalledTypes(); }
            catch (Exception) { return null; }
        }

        /// <summary>
        /// The fresh ids for <paramref name="keys"/>, as <see cref="PackInstallIds"/> gives them against the listing, passing
        /// over any the host knows by name though the listing leaves it out: every list stops at 256 types, and a host
        /// before ICompanionInstallNew lists what it could read. Each candidate is asked of the host with TryReadTypeXml,
        /// which resolves an id whose XML the host can read, on every host (Codex's third look at 309, P1 3); a probe that
        /// throws counts as installed. This NARROWS the unlisted-id case and does not close it: TryReadTypeXml also answers
        /// false for an installed id whose XML is unreadable or over the size limit, and an id can appear after the probe. A
        /// host with ICompanionInstallNew refuses what is still taken at the write; on an older host the write replaces it
        /// (N-studio-pack-conditional-write-01). Bounded: after <see cref="MaxUnlistedProbes"/> ids passed over the ids stand.
        /// </summary>
        internal static Dictionary<string, string> FreshIds(ICompanionManager pets, string packTitle, IList<string> keys, IEnumerable<string> listed)
        {
            var taken = new HashSet<string>(listed ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var vacant = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> ids = PackInstallIds(packTitle, keys, taken);
            for (int passed = 0; passed < MaxUnlistedProbes; passed++)
            {
                string known = null;
                foreach (string id in ids.Values)
                {
                    if (vacant.Contains(id)) continue;
                    if (KnownByName(pets, id)) { known = id; break; }
                    vacant.Add(id);
                }
                if (known == null) break;
                taken.Add(known);
                ids = PackInstallIds(packTitle, keys, taken);
            }
            return ids;
        }

        /// <summary>How many ids the listing leaves out <see cref="FreshIds"/> passes over before it lets the write's
        /// checks decide.</summary>
        internal const int MaxUnlistedProbes = 32;

        private static bool KnownByName(ICompanionManager pets, string id)
        {
            string xml, error;
            try { return pets != null && pets.TryReadTypeXml(id, out xml, out error); }
            catch (Exception) { return true; }
        }

        private static Dictionary<string, string> OwnersOf(IReadOnlyList<CompanionTypeInfo> types)
        {
            var installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (CompanionTypeInfo t in types)
                if (t != null && !string.IsNullOrEmpty(t.TypeId) && !installed.ContainsKey(t.TypeId))
                    installed.Add(t.TypeId, OwnerOf(t.PackId, t.PackMember));
            return installed;
        }

        /// <summary>An owner as <see cref="Occupants"/> reads it: the pack id and the member key.</summary>
        private static string OwnerOf(string packId, string member) { return (packId ?? "") + " member " + (member ?? ""); }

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
            return InstallPackAsked(pack, packTitle, pets, confirmReplace, shownAfter, HostLibrary.Of(pets));
        }

        /// <param name="library">The host's create-new install and whole listing (<see cref="HostLibrary.Of"/>), or null on
        /// a host without them; a parameter so the self-check drives both.</param>
        internal static PackInstallOutcome InstallPackAsked(PackConversionResult pack, string packTitle, ICompanionManager pets,
            Func<string, bool> confirmReplace, Func<PackConversionResult> shownAfter, HostLibrary library)
        {
            if (!CanInstall(pack, pets != null))
                return new PackInstallOutcome { Message = "Nothing was installed: the converter did not accept the whole pack." };
            // Only this pack's own earlier install (its pack id) is offered for replace; the ids the question names are
            // the ones the writes expect to find it under (InstallPack).
            Dictionary<string, string> prior = PriorInstall(pets, pack.PackId, library);
            if (prior.Count > 0)
            {
                if (confirmReplace == null || !confirmReplace(ReplaceQuestion(packTitle, prior)))
                    return new PackInstallOutcome { Message = "Install pack cancelled: the pack installed before is unchanged, and nothing was installed." };
                if (shownAfter == null || !ReferenceEquals(shownAfter(), pack))
                    return new PackInstallOutcome { Message = PackChangedUnderQuestion };
            }
            return InstallPack(pack, packTitle, pets, prior.Count > 0 ? prior : null, library);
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
        /// does, or REPLACE an earlier install of THIS pack: with <paramref name="replace"/> (member key to installed id, from
        /// <see cref="PriorInstall"/>) a member already installed is written again under its own id, so nothing gets a
        /// "-2" copy the host's index would ignore, and only a member new to the install gets a fresh id.
        ///
        /// Every id written is checked against the listing before ANY write and again immediately before its own: a replaced
        /// id must still be listed as this pack's own member under that key (what the question named), and a fresh id must
        /// not be listed. A mismatch stops the install before that write and names what went in (Codex's reviews of 309),
        /// and a listing that cannot be read stops it too. These checks narrow the window; they do not make a write
        /// conditional. A replaced id, and every fresh id on a host without ICompanionInstallNew, is written by InstallType,
        /// which replaces whatever the id holds when it runs, and the listing reads the host's display cache, which a file
        /// changed in place with the same length and write time does not refresh. Pre-existing since 1.3.0, filed as
        /// N-studio-pack-conditional-write-01.
        /// </summary>
        internal static PackInstallOutcome InstallPack(PackConversionResult result, string packTitle, ICompanionManager pets,
            IReadOnlyDictionary<string, string> replace)
        {
            return InstallPack(result, packTitle, pets, replace, HostLibrary.Of(pets));
        }

        /// <param name="library">The host's whole listing and create-new install (<see cref="HostLibrary"/>), or null: the
        /// listing is read through it, and a FRESH id is written through its create-new install, which refuses an id
        /// installed in any form, the one a list leaves out included (Codex's third look at 309, P1 3). A host without it
        /// keeps InstalledTypes and InstallType. A replaced id is this pack's own, and InstallType replaces it as asked.
        /// Neither InstallType write is conditional on the host's side (N-studio-pack-conditional-write-01).</param>
        internal static PackInstallOutcome InstallPack(PackConversionResult result, string packTitle, ICompanionManager pets,
            IReadOnlyDictionary<string, string> replace, HostLibrary library)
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
            // cannot be read stops the install; one that can is a best-effort picture (see the summary).
            IReadOnlyList<CompanionTypeInfo> types = Listing(pets, library);
            if (types == null)
            {
                outcome.Message = ListingUnavailable;
                return outcome;
            }
            Dictionary<string, string> listed = OwnersOf(types);
            bool replacing = replace != null && replace.Count > 0;
            // A replaced id must hold what the question named: this pack's own member under that key. Checked for every one
            // before anything is written, so a change while the question was open stops the install whole.
            if (replacing)
                foreach (KeyValuePair<string, string> was in replace.OrderBy(o => o.Value, StringComparer.OrdinalIgnoreCase))
                {
                    string current;
                    listed.TryGetValue(was.Value, out current);
                    string shown = OwnerOf(result.PackId, was.Key);
                    if (string.Equals(current ?? "", shown, StringComparison.Ordinal)) continue;
                    outcome.Message = "Nothing was installed: '" + was.Value + "' changed while the replace question was open (it was "
                        + Described(shown) + ", it is now " + Described(current) + "), so the replace you agreed to no longer "
                        + "names what is installed. Install pack again to be asked about the install as it is now.";
                    return outcome;
                }

            List<PackMemberConversionResult> order = result.Members
                .Where(m => !string.Equals(m.SourceKey, result.MainMember, StringComparison.Ordinal))
                .Concat(result.Members.Where(m => string.Equals(m.SourceKey, result.MainMember, StringComparison.Ordinal)))
                .ToList();
            // A replace keeps every installed member's own id; only a member new to the install is given one, unique against
            // everything installed (the replaced ids included, which are in the installed list already).
            var ids = new Dictionary<string, string>(StringComparer.Ordinal);
            if (replacing)
                foreach (PackMemberConversionResult m in order)
                {
                    string keptId;
                    if (replace.TryGetValue(m.SourceKey, out keptId) && !string.IsNullOrEmpty(keptId)) ids[m.SourceKey] = keptId;
                }
            foreach (KeyValuePair<string, string> fresh in FreshIds(pets, packTitle,
                         order.Select(m => m.SourceKey).Where(k => !ids.ContainsKey(k)).ToList(), listed.Keys))
                ids[fresh.Key] = fresh.Value;
            // The owner each write expects: a replaced id's is this pack's member under its key, a fresh id's is none.
            var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string, string> k in ids)
                expected[k.Value] = replacing && replace.ContainsKey(k.Key) ? OwnerOf(result.PackId, k.Key) : "";

            foreach (PackMemberConversionResult member in order)
            {
                string id = ids[member.SourceKey];
                // Codex's re-review (P1): each write checks ITS OWN target against the listing immediately before it, so a
                // later member's id that the listing shows changed owner (or taken, for a fresh id) after an earlier member
                // was written stops the install. The check does not make the write conditional: InstallType takes no expected
                // owner and replaces what the id holds when it runs, so a change the listing does not show, or one after
                // this check, is written over (N-studio-pack-conditional-write-01). A listing that fails stops the install.
                Dictionary<string, string> before = Occupants(pets, new[] { id }, library);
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
                    // A fresh id goes through the host's create-new install when it offers one; a replaced id is this pack's
                    // own, and InstallType replaces it.
                    try
                    {
                        ok = shown.Length == 0 && library != null && library.InstallNew != null
                            ? library.InstallNew(id, member.EmittedXml, out error)
                            : pets.InstallType(id, member.EmittedXml, out error);
                    }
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
                string directory;
                try { directory = pets.CompanionsDirectory; }
                catch (Exception) { directory = null; }
                // Listed again AFTER the writes, so the note names each card as Options, Companions now shows it, with this
                // pack's main card beside the earlier copy's (N-studio-pack-beside-cards-01). A listing that cannot be read
                // now falls back to the one the ids were allocated from, and then the note names the earlier members by id,
                // not by a caption that listing cannot know; the note is text, and nothing is written from it.
                IReadOnlyList<CompanionTypeInfo> listedNow = Listing(pets, library);
                outcome.Message = "Installed the pack: " + outcome.InstalledKeys.Count + " member(s). Add '" + result.MainMember +
                    "' (installed as '" + mainId + "') from Add a companion; its other members arrive through it."
                    + EarlierCopyNote(listedNow ?? types, result, packTitle, directory, listedNow != null);
                return outcome;
            }
            // A same-pack replace: the pack id is a hash of every member's name and source, so the install it replaces has
            // exactly these members. The "still installed, no longer in this pack" sentence that stood here could not be
            // reached and went with option (c) (N-audit-1106-309).
            outcome.Replaced = true;
            int kept = outcome.InstalledKeys.Count(k => replace.ContainsKey(k));
            string text = "Replaced the installed pack: " + kept + " member(s) written again under the ids they had";
            int added = outcome.InstalledKeys.Count - kept;
            if (added > 0) text += ", " + added + " new member(s) added";
            text += ". '" + result.MainMember + "' is still '" + mainId + "' in Add a companion.";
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
