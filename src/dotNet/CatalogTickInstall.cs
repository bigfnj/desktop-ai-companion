using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using DesktopAICompanion.Plugins;

namespace DesktopAICompanion
{
    /// <summary>One file a catalog entry installed, or is installing or removing: its member key ("" for a classic
    /// file), its library id and the SHA-256 of the bytes written. An empty hash on a removal means the user consented
    /// to removing whatever is there (a named migration, or an edit they agreed to discard).</summary>
    internal sealed class CatalogPackFile
    {
        public string Key = "";
        public string Id = "";
        public string Sha256 = "";
    }

    /// <summary>
    /// What a catalog entry installed, kept in its main folder as <see cref="CatalogTickInstall.RecordFileName"/>
    /// (N-shipped-shimeji-tick-01): the pack id and every member's id and hash, and, while an install, update or removal
    /// is under way, the transaction it is completing. OWNERSHIP IS THIS RECORD: the catalog install only ever overwrites
    /// or deletes a folder the record names and whose bytes are still what it wrote, so a same-pack folder installed by
    /// Companion Studio, copied by hand or edited since is never touched without the user's explicit choice.
    /// </summary>
    internal sealed class CatalogPackRecord
    {
        public string Pack = "";
        public readonly List<CatalogPackFile> Members = new List<CatalogPackFile>();
        /// <summary>Null when no transaction is open. A failure or a restart leaves it here, and the entry then reads as
        /// <see cref="CompanionFreshness.Incomplete"/> until a retry finishes it.</summary>
        public CatalogPackPending Pending;
    }

    internal sealed class CatalogPackPending
    {
        public string Pack = "";
        public readonly List<CatalogPackFile> Members = new List<CatalogPackFile>();
        public readonly List<CatalogPackFile> Remove = new List<CatalogPackFile>();
    }

    /// <summary>
    /// Everything an install, update or uninstall of one catalog entry would do, decided before anything is written: the
    /// files to write (and under which ids), the folders to remove, the folders whose bytes are not what this entry
    /// installed (which only the user's consent lets the install replace or remove), and the library folders OUTSIDE this
    /// entry that hold one of its (pack id, member key) and so would share, or win, the host's pack index lookup.
    /// </summary>
    internal sealed class TickInstallPlan
    {
        public string Entry = "";
        /// <summary>"" for the classic file.</summary>
        public string Pack = "";
        public string MainKey = "";
        public readonly List<CatalogPackFile> Writes = new List<CatalogPackFile>();
        public readonly List<CatalogPackFile> Removals = new List<CatalogPackFile>();
        public readonly List<string> Edited = new List<string>();
        public readonly List<string> Conflicts = new List<string>();
        public CatalogPackRecord Record;

        /// <summary>Member key to planned id.</summary>
        public string IdOf(string key)
        {
            foreach (CatalogPackFile f in Writes) if (string.Equals(f.Key, key, StringComparison.Ordinal)) return f.Id;
            return null;
        }
    }

    /// <summary>What an install, update or removal did: the ids written and removed, whether it finished, and why not.</summary>
    internal sealed class TickInstallOutcome
    {
        public bool Complete;
        public readonly List<string> Written = new List<string>();
        public readonly List<string> Removed = new List<string>();
        /// <summary>Set when nothing was written because the plan needs a choice the caller did not give.</summary>
        public string Refusal;
        public string Error;
    }

    /// <summary>
    /// The host half of a catalog companion's tick variant (N-shipped-shimeji-tick-01): which file set this host installs
    /// for an entry, under which ids, how that install compares with the catalog, and what goes with it when it is
    /// replaced or uninstalled. The Companions pane downloads and calls these; the weekly check and the pane's update list
    /// read freshness through <see cref="CompanionProvenance"/>, which asks <see cref="Choose"/> first. Every method takes
    /// the library root, so --catalog-selftest drives the whole rule on a scratch library.
    ///
    /// Ownership is the entry's record (<see cref="CatalogPackRecord"/>), never a header: Codex's review of the first
    /// version (2026-11-25, message 0b68db70) found that claiming every folder that declares the pack let a catalog
    /// download overwrite a Companion Studio import, delete an edited or duplicate folder, and lose a half-finished
    /// update's leftovers. Ids follow Companion Studio's slug rule (modules/PetStudio/PackImport.cs SafeId and FitId); a
    /// member keeps the id the record gives it. The MAIN member is installed under the catalog id, the id a classic
    /// install already has.
    /// </summary>
    internal static class CatalogTickInstall
    {
        /// <summary>The entry's ownership record, beside the main member's animations.xml. Not a companion file:
        /// CompanionCatalog scans for animations.xml, so an extra file in the folder is inert.</summary>
        internal const string RecordFileName = "catalog.pack.json";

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

        // ---- the record ----------------------------------------------------------------------------------------------

        internal static string RecordPath(string entryId, string libraryRoot)
        {
            return Path.Combine(CompanionProvenance.SafeLibraryDirectory(entryId, libraryRoot), RecordFileName);
        }

        /// <summary>The entry's record, or null when it has none or it cannot be read. An unreadable record proves no
        /// ownership, so nothing it might have named is touched: the safe reading of a damaged file.</summary>
        internal static CatalogPackRecord ReadRecord(string entryId, string libraryRoot)
        {
            try
            {
                string path = RecordPath(entryId, libraryRoot);
                if (!File.Exists(path)) return null;
                JsonObject root = JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject;
                if (root == null || JsonRead.IntOrNull(root["schema"]) != 1) return null;
                var record = new CatalogPackRecord { Pack = JsonRead.Str(root["pack"]) };
                ReadFiles(root["members"], record.Members);
                JsonObject pending = root["pending"] as JsonObject;
                if (pending != null)
                {
                    record.Pending = new CatalogPackPending { Pack = JsonRead.Str(pending["pack"]) };
                    ReadFiles(pending["members"], record.Pending.Members);
                    ReadFiles(pending["remove"], record.Pending.Remove);
                }
                return record;
            }
            catch (Exception) { return null; }
        }

        private static void ReadFiles(JsonNode node, List<CatalogPackFile> into)
        {
            JsonArray list = node as JsonArray;
            if (list == null) return;
            foreach (JsonNode item in list)
            {
                JsonObject o = item as JsonObject;
                if (o == null) continue;
                string id = JsonRead.Str(o["id"]);
                if (!SecureDownload.IsSafeId(id)) continue;
                into.Add(new CatalogPackFile { Key = JsonRead.Str(o["key"]), Id = id, Sha256 = JsonRead.Str(o["sha256"]) });
            }
        }

        private static JsonArray FilesNode(IEnumerable<CatalogPackFile> files)
        {
            var list = new JsonArray();
            foreach (CatalogPackFile f in files)
                list.Add(new JsonObject { ["key"] = f.Key ?? "", ["id"] = f.Id ?? "", ["sha256"] = f.Sha256 ?? "" });
            return list;
        }

        /// <summary>Write the record atomically, or delete it when it holds nothing a classic entry would not.</summary>
        internal static void WriteRecord(string entryId, string libraryRoot, CatalogPackRecord record)
        {
            string path = RecordPath(entryId, libraryRoot);
            bool classicOnly = record.Pending == null && string.IsNullOrEmpty(record.Pack) &&
                (record.Members.Count == 0 || (record.Members.Count == 1 && string.Equals(record.Members[0].Id, entryId, StringComparison.OrdinalIgnoreCase)));
            if (classicOnly)
            {
                if (File.Exists(path)) File.Delete(path);
                return;
            }
            var root = new JsonObject
            {
                ["schema"] = 1,
                ["entry"] = entryId,
                ["pack"] = record.Pack ?? "",
                ["members"] = FilesNode(record.Members),
            };
            if (record.Pending != null)
                root["pending"] = new JsonObject
                {
                    ["pack"] = record.Pending.Pack ?? "",
                    ["members"] = FilesNode(record.Pending.Members),
                    ["remove"] = FilesNode(record.Pending.Remove),
                };
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            SecureDownload.WriteAllBytesAtomic(path, new UTF8Encoding(false).GetBytes(root.ToJsonString()));
        }

        /// <summary>Whether the entry has a transaction still open (an install, update or removal that did not finish).</summary>
        internal static bool HasPending(string entryId, string libraryRoot)
        {
            CatalogPackRecord record = ReadRecord(entryId, libraryRoot);
            return record != null && record.Pending != null;
        }

        // ---- the plan -------------------------------------------------------------------------------------------------

        /// <summary>Every library type that declares <paramref name="packId"/>, as (type id, its pack facts), in the order the
        /// host's pack index takes a folder (ordinal ignoring case), duplicates included.</summary>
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

        private static string HashOf(string libraryRoot, string id)
        {
            return CompanionProvenance.HashFile(Path.Combine(libraryRoot, id, "animations.xml"));
        }

        private static bool Contains(IEnumerable<CatalogPackFile> files, string id)
        {
            foreach (CatalogPackFile f in files) if (string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>The hashes this entry wrote to <paramref name="id"/>, committed or pending: any of them proves the folder
        /// still holds what this entry put there.</summary>
        private static HashSet<string> OwnedHashes(CatalogPackRecord record, string id)
        {
            var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (record == null) return hashes;
            var lists = new List<List<CatalogPackFile>> { record.Members };
            if (record.Pending != null) { lists.Add(record.Pending.Members); lists.Add(record.Pending.Remove); }
            foreach (List<CatalogPackFile> list in lists)
                foreach (CatalogPackFile f in list)
                    if (string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(f.Sha256)) hashes.Add(f.Sha256);
            return hashes;
        }

        /// <summary>
        /// Plan writing <paramref name="members"/> (member key and the SHA-256 of the bytes to write, main first) for the
        /// catalog entry <paramref name="entryId"/>, as pack <paramref name="packId"/> ("" for the classic file).
        ///
        /// Ids: the main member is the catalog id; another member keeps the id the record gives its key (pending first,
        /// then committed), else Studio's slug of "&lt;entry id&gt; &lt;key&gt;", cut to 64 and made unique against every folder
        /// in the library and every bundled companion and every id already planned or recorded, with "-2", "-3"...
        ///
        /// Removals: every id the record names (committed, pending or pending removal) that the new set does not write,
        /// so an update that drops a member, renames the pack, or goes back to the classic file leaves nothing behind,
        /// even across a failure that replaced the main member's header first.
        ///
        /// Edited: a folder to be written or removed whose bytes are neither absent nor any hash this entry wrote there
        /// (for the main member, its provenance stamp also counts). Only consent lets the install touch it.
        ///
        /// Conflicts: library folders this entry does not own that declare its pack id and one of its member keys. The
        /// host's pack index keeps one holder per (pack id, member key), library first and then by id, so with such a
        /// folder either it or this install would silently not run; the install refuses unless the user chooses to
        /// migrate (the folders are then removed, by name).
        /// </summary>
        internal static TickInstallPlan Plan(string entryId, string packId, IList<KeyValuePair<string, string>> members,
            string libraryRoot, string bundledRoot)
        {
            var plan = new TickInstallPlan { Entry = entryId, Pack = packId ?? "", Record = ReadRecord(entryId, libraryRoot) };
            CatalogPackRecord record = plan.Record;
            plan.MainKey = members.Count > 0 ? members[0].Key : "";

            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in new[] { libraryRoot, bundledRoot })
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                try { foreach (string directory in Directory.EnumerateDirectories(root)) taken.Add(Path.GetFileName(directory)); }
                catch (Exception) { }
            }
            var recordedByKey = new Dictionary<string, string>(StringComparer.Ordinal);
            if (record != null)
            {
                var lists = new List<List<CatalogPackFile>>();
                if (record.Pending != null) lists.Add(record.Pending.Members);
                lists.Add(record.Members);
                foreach (List<CatalogPackFile> list in lists)
                    foreach (CatalogPackFile f in list)
                        if (!recordedByKey.ContainsKey(f.Key) && !string.Equals(f.Id, entryId, StringComparison.OrdinalIgnoreCase))
                            recordedByKey.Add(f.Key, f.Id);
                foreach (string id in recordedByKey.Values) taken.Add(id);
            }

            for (int i = 0; i < members.Count; i++)
            {
                string key = members[i].Key ?? "";
                string id;
                if (i == 0) id = entryId;
                else if (!recordedByKey.TryGetValue(key, out id) || Contains(plan.Writes, id))
                {
                    string slug = SafeId(entryId + " " + key);
                    id = FitId(slug, "");
                    for (int n = 2; taken.Contains(id) || Contains(plan.Writes, id) || !SecureDownload.IsSafeId(id); n++)
                        id = FitId(slug, "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    taken.Add(id);
                }
                plan.Writes.Add(new CatalogPackFile { Key = key, Id = id, Sha256 = members[i].Value ?? "" });
            }

            // What the record names that the new set does not write: every one goes, verified below.
            if (record != null)
            {
                var named = new List<CatalogPackFile>(record.Members);
                if (record.Pending != null) { named.AddRange(record.Pending.Members); named.AddRange(record.Pending.Remove); }
                foreach (CatalogPackFile f in named)
                {
                    if (string.Equals(f.Id, entryId, StringComparison.OrdinalIgnoreCase) || Contains(plan.Writes, f.Id) ||
                        Contains(plan.Removals, f.Id))
                        continue;
                    bool consented = record.Pending != null && record.Pending.Remove.Exists(r =>
                        string.Equals(r.Id, f.Id, StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(r.Sha256));
                    plan.Removals.Add(new CatalogPackFile { Key = f.Key, Id = f.Id, Sha256 = consented ? "" : f.Sha256 });
                }
            }

            // Edited: anything this plan would overwrite or remove whose bytes this entry did not write.
            foreach (CatalogPackFile w in plan.Writes)
            {
                string current = HashOf(libraryRoot, w.Id);
                if (current.Length == 0 || string.Equals(current, w.Sha256, StringComparison.OrdinalIgnoreCase)) continue;
                HashSet<string> owned = OwnedHashes(record, w.Id);
                if (string.Equals(w.Id, entryId, StringComparison.OrdinalIgnoreCase))
                {
                    string stamp = CompanionProvenance.ReadStamp(Path.Combine(libraryRoot, w.Id));
                    if (stamp.Length > 0) owned.Add(stamp);
                }
                if (!owned.Contains(current)) plan.Edited.Add(w.Id);
            }
            foreach (CatalogPackFile r in plan.Removals)
            {
                string current = HashOf(libraryRoot, r.Id);
                if (current.Length == 0 || r.Sha256.Length == 0) continue;
                if (!OwnedHashes(record, r.Id).Contains(current)) plan.Edited.Add(r.Id);
            }

            // Conflicts: another library holder of one of this pack's (pack id, member key).
            if (plan.Pack.Length > 0)
                foreach (PackIndexEntry holder in LibraryMembersOf(plan.Pack, libraryRoot))
                {
                    if (Contains(plan.Writes, holder.TypeId) || Contains(plan.Removals, holder.TypeId)) continue;
                    foreach (CatalogPackFile w in plan.Writes)
                        if (string.Equals(holder.Facts.Member, w.Key, StringComparison.Ordinal) && !plan.Conflicts.Contains(holder.TypeId))
                            plan.Conflicts.Add(holder.TypeId);
                }
            return plan;
        }

        /// <summary>The plan for a variant: its members' keys and hashes, main first.</summary>
        internal static TickInstallPlan PlanVariant(CatalogCompanion pet, CatalogTickVariant variant, string libraryRoot, string bundledRoot)
        {
            var members = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>(variant.MainKey, variant.Main.Sha256) };
            foreach (CatalogTickMember m in variant.Members)
                if (!string.Equals(m.Key, variant.MainKey, StringComparison.Ordinal)) members.Add(new KeyValuePair<string, string>(m.Key, m.Sha256));
            return Plan(pet.Id, variant.PackId, members, libraryRoot, bundledRoot);
        }

        /// <summary>The plan for the classic file: one member, no pack. With no record this is the classic install as it
        /// always was; with one, the tick members it names are removed (a host below a raised floor, a variant withdrawn).</summary>
        internal static TickInstallPlan PlanClassic(CatalogCompanion pet, string libraryRoot, string bundledRoot)
        {
            return Plan(pet.Id, "", new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("", pet.Sha256) },
                libraryRoot, bundledRoot);
        }

        /// <summary>The plan for uninstalling the entry: every member its record names, other than the main member, is
        /// removed first (verified as above); the caller deletes the main member's folder, and the record with it, last.
        /// An entry with no record names nothing: uninstalling it removes its own folder only, as it always did.</summary>
        internal static TickInstallPlan PlanUninstall(string entryId, string libraryRoot)
        {
            return Plan(entryId, "", new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("", "") }, libraryRoot, null);
        }

        // ---- carrying it out ------------------------------------------------------------------------------------------

        /// <summary>
        /// Write a checked variant into the library as <paramref name="plan"/> says, as one transaction: the record is
        /// opened (pending: the members and the removals) BEFORE anything is written, then the other members, then the
        /// main member LAST (Studio's order), each with its stamp, then the removals, and only then the record is
        /// committed. A failure anywhere leaves the record open, so the entry reads as Incomplete and a retry, which plans
        /// from the same record, writes the same ids and finishes the same removals. Refuses, writing nothing, while the
        /// plan has conflicts the user has not chosen to migrate or edits they have not agreed to discard.
        /// <paramref name="fault"/> is null in production; the self-test throws from it at a named step.
        /// </summary>
        internal static TickInstallOutcome Install(TickInstallPlan plan, IDictionary<string, byte[]> bytesByKey, bool consentEdited,
            bool migrate, string libraryRoot, Action<string> beforeRemove, Action<string> fault)
        {
            var outcome = new TickInstallOutcome();
            if (!Admit(plan, consentEdited, migrate, outcome)) return outcome;
            try
            {
                Open(plan, consentEdited, migrate, libraryRoot);
                Step(fault, "open");
                var order = new List<CatalogPackFile>();
                foreach (CatalogPackFile w in plan.Writes) if (!string.Equals(w.Id, plan.Entry, StringComparison.OrdinalIgnoreCase)) order.Add(w);
                foreach (CatalogPackFile w in plan.Writes) if (string.Equals(w.Id, plan.Entry, StringComparison.OrdinalIgnoreCase)) order.Add(w);
                foreach (CatalogPackFile w in order)
                {
                    Step(fault, "write:" + w.Id);
                    byte[] bytes = bytesByKey[w.Key];
                    string directory = CompanionProvenance.SafeLibraryDirectory(w.Id, libraryRoot);
                    Directory.CreateDirectory(directory);
                    SecureDownload.WriteAllBytesAtomic(Path.Combine(directory, "animations.xml"), bytes);
                    CompanionProvenance.WriteStamp(directory, CompanionProvenance.HashBytes(bytes));
                    outcome.Written.Add(w.Id);
                }
                Finish(plan, consentEdited, libraryRoot, beforeRemove, fault, outcome);
            }
            catch (Exception ex) { outcome.Error = ex.Message; }
            return outcome;
        }

        /// <summary>Whether the plan may run as asked; the refusal, naming what needs the user's choice, otherwise.</summary>
        internal static bool Admit(TickInstallPlan plan, bool consentEdited, bool migrate, TickInstallOutcome outcome)
        {
            if (plan.Conflicts.Count > 0 && !migrate)
            {
                outcome.Refusal = "this pack is already installed outside the catalog as " + string.Join(", ", plan.Conflicts.ToArray()) +
                    ", and the app runs one copy of each pack member";
                return false;
            }
            if (plan.Edited.Count > 0 && !consentEdited)
            {
                outcome.Refusal = string.Join(", ", plan.Edited.ToArray()) + " changed since the catalog installed " +
                    (plan.Edited.Count == 1 ? "it" : "them");
                return false;
            }
            return true;
        }

        /// <summary>Open the transaction: the record, with the writes and every removal (a migrated conflict or a consented
        /// edit recorded with no hash, which is the consent), written before any member is.</summary>
        internal static void Open(TickInstallPlan plan, bool consentEdited, bool migrate, string libraryRoot)
        {
            CatalogPackRecord record = plan.Record ?? new CatalogPackRecord();
            var pending = new CatalogPackPending { Pack = plan.Pack };
            pending.Members.AddRange(plan.Writes);
            foreach (CatalogPackFile r in plan.Removals)
                pending.Remove.Add(new CatalogPackFile { Key = r.Key, Id = r.Id,
                    Sha256 = consentEdited && plan.Edited.Contains(r.Id) ? "" : r.Sha256 });
            if (migrate)
                foreach (string id in plan.Conflicts)
                    if (!Contains(pending.Remove, id)) pending.Remove.Add(new CatalogPackFile { Id = id, Sha256 = "" });
            record.Pending = pending;
            plan.Record = record;
            WriteRecord(plan.Entry, libraryRoot, record);
        }

        /// <summary>
        /// The removals, then the commit. A folder is removed only when it still holds what this entry wrote there, or the
        /// removal carries the user's consent (no hash); anything else stays, the record stays open, and the outcome says
        /// so. Each folder's companions are taken off the screen first (<paramref name="beforeRemove"/>).
        /// </summary>
        internal static void Finish(TickInstallPlan plan, bool consentEdited, string libraryRoot, Action<string> beforeRemove,
            Action<string> fault, TickInstallOutcome outcome)
        {
            CatalogPackRecord record = plan.Record;
            foreach (CatalogPackFile r in new List<CatalogPackFile>(record.Pending.Remove))
            {
                string directory = CompanionProvenance.SafeLibraryDirectory(r.Id, libraryRoot);
                if (Directory.Exists(directory))
                {
                    string current = HashOf(libraryRoot, r.Id);
                    bool mayRemove = r.Sha256.Length == 0 || current.Length == 0 || OwnedHashes(record, r.Id).Contains(current);
                    if (!mayRemove)
                    {
                        outcome.Error = r.Id + " changed since the catalog installed it, so it was kept";
                        return;
                    }
                    Step(fault, "remove:" + r.Id);
                    if (beforeRemove != null) { try { beforeRemove(r.Id); } catch (Exception) { } }
                    Directory.Delete(directory, true);
                    outcome.Removed.Add(r.Id);
                }
            }
            Step(fault, "commit");
            record.Pack = record.Pending.Pack;
            record.Members.Clear();
            record.Members.AddRange(record.Pending.Members);
            record.Pending = null;
            WriteRecord(plan.Entry, libraryRoot, record);
            outcome.Complete = true;
        }

        /// <summary>
        /// Uninstall's first half: every member the record names other than the main member is removed (each off the
        /// screen first), before the caller deletes the main member's folder and the record with it. Run under the same
        /// transaction as an install, so a failure part way leaves the main member, its card and its record in place, and
        /// Uninstall again finishes the rest. The user's yes to the uninstall question, which names the members and the
        /// edited ones, is the consent to remove edited members.
        /// </summary>
        internal static TickInstallOutcome RemovePartners(TickInstallPlan plan, string libraryRoot, Action<string> beforeRemove,
            Action<string> fault)
        {
            var outcome = new TickInstallOutcome();
            if (plan.Record == null) { outcome.Complete = true; return outcome; }
            try
            {
                Open(plan, true, false, libraryRoot);
                Finish(plan, true, libraryRoot, beforeRemove, fault, outcome);
            }
            catch (Exception ex) { outcome.Error = ex.Message; }
            return outcome;
        }

        private static void Step(Action<string> fault, string step)
        {
            if (fault != null) fault(step);
        }

        // ---- freshness ------------------------------------------------------------------------------------------------

        /// <summary>
        /// How the entry's installed files compare with <paramref name="plan"/> (what this host would install now). The
        /// worst wins, in the order the pane warns: a file the user changed, no record of the main file, another copy of
        /// the pack the app would run instead, an install that did not finish, then an update. Each recorded member is
        /// classified against its recorded hash; a member the plan writes that the record does not hold is missing; a
        /// member the record holds that the plan does not write is left over; a different pack id is an update.
        /// </summary>
        internal static CompanionFreshness Freshness(TickInstallPlan plan, string libraryRoot)
        {
            CatalogPackRecord record = plan.Record;
            CatalogPackFile main = plan.Writes.Count > 0 ? plan.Writes[0] : null;
            if (main == null) return CompanionFreshness.NotInstalled;
            string mainHash = HashOf(libraryRoot, main.Id);
            string mainStamp = CompanionProvenance.ReadStamp(Path.Combine(libraryRoot, main.Id));
            if (mainHash.Length == 0 && record == null) return CompanionFreshness.NotInstalled;
            CompanionFreshness worst = CompanionFreshness.UpToDate;
            if (mainHash.Length == 0) worst = CompanionFreshness.UpdateAvailable;
            else
            {
                HashSet<string> owned = OwnedHashes(record, main.Id);
                string recorded = owned.Contains(mainHash) ? mainHash : mainStamp;
                worst = CompanionProvenance.Classify(mainHash, main.Sha256, recorded);
            }
            for (int i = 1; i < plan.Writes.Count; i++)
            {
                CatalogPackFile w = plan.Writes[i];
                string current = HashOf(libraryRoot, w.Id);
                CompanionFreshness state;
                HashSet<string> owned = OwnedHashes(record, w.Id);
                if (owned.Count == 0 || current.Length == 0) state = CompanionFreshness.UpdateAvailable;
                else if (string.Equals(current, w.Sha256, StringComparison.OrdinalIgnoreCase)) state = CompanionFreshness.UpToDate;
                else state = owned.Contains(current) ? CompanionFreshness.UpdateAvailable : CompanionFreshness.LocallyModified;
                worst = Worse(worst, state);
            }
            foreach (CatalogPackFile r in plan.Removals)
                if (HashOf(libraryRoot, r.Id).Length > 0)
                    worst = Worse(worst, plan.Edited.Contains(r.Id) ? CompanionFreshness.LocallyModified : CompanionFreshness.UpdateAvailable);
            if (record != null && !string.Equals(record.Pack, plan.Pack, StringComparison.Ordinal))
                worst = Worse(worst, CompanionFreshness.UpdateAvailable);
            if (record != null && record.Pending != null) worst = Worse(worst, CompanionFreshness.Incomplete);
            if (plan.Conflicts.Count > 0) worst = Worse(worst, CompanionFreshness.Shadowed);
            return worst;
        }

        private static CompanionFreshness Worse(CompanionFreshness a, CompanionFreshness b)
        {
            return Rank(b) > Rank(a) ? b : a;
        }

        private static int Rank(CompanionFreshness state)
        {
            switch (state)
            {
                case CompanionFreshness.LocallyModified: return 5;
                case CompanionFreshness.UnknownProvenance: return 4;
                case CompanionFreshness.Shadowed: return 3;
                case CompanionFreshness.Incomplete: return 2;
                case CompanionFreshness.UpdateAvailable: return 1;
                default: return 0;
            }
        }

        // ---- ids and checks -------------------------------------------------------------------------------------------

        /// <summary>Studio's install-id slug (PackImport.SafeId): lower case, letters and digits kept, a space, '-' or '_'
        /// becomes '-', everything else dropped, no leading or trailing '-'.</summary>
        internal static string SafeId(string name)
        {
            var sb = new StringBuilder();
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
    }
}
