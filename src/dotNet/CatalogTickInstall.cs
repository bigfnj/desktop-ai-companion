using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using DesktopAICompanion.Plugins;

namespace DesktopAICompanion
{
    // CatalogFileState and CatalogFileObservation, what a path holds when it is looked at, live in CatalogFiles.cs with the
    // primitives that produce them.

    /// <summary>One file a catalog entry installed, is installing, or may have written: its member key ("" for a classic
    /// file), its library id and the SHA-256 of the bytes. Every row in a valid record carries a full hash.</summary>
    internal sealed class CatalogPackFile
    {
        public string Key = "";
        public string Id = "";
        public string Sha256 = "";
    }

    /// <summary>
    /// What a catalog entry installed, kept in its main folder as <see cref="CatalogTickInstall.RecordFileName"/>
    /// (N-shipped-shimeji-tick-01): the committed pack id and members, and, while an operation is under way, the open
    /// transaction with every hash the catalog may have written since the last commit. OWNERSHIP IS THIS RECORD.
    /// </summary>
    internal sealed class CatalogPackRecord
    {
        public string Pack = "";
        public readonly List<CatalogPackFile> Members = new List<CatalogPackFile>();
        public CatalogPackPending Pending;
    }

    internal sealed class CatalogPackPending
    {
        /// <summary>install, classic, uninstall or cancel.</summary>
        public string Operation = "";
        public string Pack = "";
        /// <summary>What the entry holds once this operation commits.</summary>
        public readonly List<CatalogPackFile> Members = new List<CatalogPackFile>();
        /// <summary>Folders this operation empties of the catalog's files, each with a hash the catalog wrote there.</summary>
        public readonly List<CatalogPackFile> Remove = new List<CatalogPackFile>();
        /// <summary>Every (id, hash) the catalog may have written since the last commit, carried from one operation to the
        /// next, so switching from an interrupted update to an uninstall still recognises the update's own writes.</summary>
        public readonly List<CatalogPackFile> Written = new List<CatalogPackFile>();
    }

    internal enum CatalogRecordStatus { Absent, Valid, Invalid, Unreadable }

    /// <summary>A record as read: absent, valid, or damaged with the reason. Damaged is never read as "no record".</summary>
    internal sealed class CatalogRecordRead
    {
        public CatalogRecordStatus Status;
        public CatalogPackRecord Record;
        public string Reason = "";
        public bool Damaged { get { return Status == CatalogRecordStatus.Invalid || Status == CatalogRecordStatus.Unreadable; } }
    }

    internal enum TickAction { Create, Replace, Keep, Remove, Migrate }

    /// <summary>One thing a plan would do to one library folder, with what was observed there when the plan was made.</summary>
    internal sealed class TickPlanItem
    {
        public TickAction Action;
        public string Key = "";
        public string Id = "";
        /// <summary>For a write: the SHA-256 of the bytes to write.</summary>
        public string NewSha = "";
        /// <summary>animations.xml as observed when the plan was made (a migration observes every file instead).</summary>
        public CatalogFileObservation Observed;
        /// <summary>Whether the record (or, for the main member, its provenance stamp) proves the catalog wrote the observed
        /// bytes. A replace or removal of bytes it did not write needs the user's yes to this item.</summary>
        public bool Owned;
        /// <summary>A hash the record proves the catalog wrote to this id, kept on a removal row.</summary>
        public string OwnedSha = "";
        /// <summary>For a migration: every file in the other copy's folder, by relative path, as observed.</summary>
        public readonly SortedDictionary<string, CatalogFileObservation> Files =
            new SortedDictionary<string, CatalogFileObservation>(StringComparer.OrdinalIgnoreCase);

        public bool NeedsConsent
        {
            get { return Action == TickAction.Migrate || ((Action == TickAction.Replace || Action == TickAction.Remove) && !Owned); }
        }

        /// <summary>What the user is agreeing to, exactly: the action, the folder and what was observed in it.</summary>
        public string Signature
        {
            get
            {
                var sb = new StringBuilder();
                sb.Append(Action).Append('|').Append(Id.ToLowerInvariant()).Append('|').Append(Observed == null ? "" : Observed.ToString())
                  .Append('|').Append(Observed == null ? "" : Observed.Hash);
                foreach (KeyValuePair<string, CatalogFileObservation> f in Files)
                    sb.Append('|').Append(f.Key.ToLowerInvariant()).Append('=').Append(f.Value.Hash);
                return sb.ToString();
            }
        }
    }

    /// <summary>
    /// Everything an install, update, uninstall or cancel of one catalog entry would do, decided before anything is
    /// written, with what it observed in each folder.
    /// </summary>
    internal sealed class TickInstallPlan
    {
        public string Entry = "";
        /// <summary>"" for the classic file.</summary>
        public string Pack = "";
        public string MainKey = "";
        public string Operation = "install";
        public CatalogRecordRead Record = new CatalogRecordRead { Status = CatalogRecordStatus.Absent };
        public readonly List<TickPlanItem> Items = new List<TickPlanItem>();
        /// <summary>Why the plan cannot run at all: a folder it must look at could not be read.</summary>
        public readonly List<string> Blocked = new List<string>();

        public string RecordProblem { get { return Record.Damaged ? Record.Reason : null; } }

        public List<TickPlanItem> Of(params TickAction[] actions)
        {
            var found = new List<TickPlanItem>();
            foreach (TickPlanItem i in Items) if (Array.IndexOf(actions, i.Action) >= 0) found.Add(i);
            return found;
        }

        public List<TickPlanItem> Writes { get { return Of(TickAction.Create, TickAction.Replace, TickAction.Keep); } }
        public List<TickPlanItem> Removals { get { return Of(TickAction.Remove); } }
        public List<TickPlanItem> Conflicts { get { return Of(TickAction.Migrate); } }

        public List<TickPlanItem> ConsentItems
        {
            get
            {
                var found = new List<TickPlanItem>();
                foreach (TickPlanItem i in Items) if (i.NeedsConsent) found.Add(i);
                return found;
            }
        }

        /// <summary>Member key to planned id.</summary>
        public string IdOf(string key)
        {
            foreach (TickPlanItem w in Writes) if (string.Equals(w.Key, key, StringComparison.Ordinal)) return w.Id;
            return null;
        }

        public CatalogPackRecord ValidRecord { get { return Record.Status == CatalogRecordStatus.Valid ? Record.Record : null; } }
    }

    /// <summary>The user's yes to one plan's consent items, by their exact signature (action, folder, observed bytes). It
    /// lives only as long as the answer it records: it is never written to the record, so a retry or a restart asks
    /// again, and a folder that changed since the question no longer matches it.</summary>
    internal sealed class TickConsent
    {
        private readonly HashSet<string> _signatures = new HashSet<string>(StringComparer.Ordinal);

        internal static readonly TickConsent None = new TickConsent();

        internal static TickConsent To(TickInstallPlan plan)
        {
            var consent = new TickConsent();
            foreach (TickPlanItem item in plan.ConsentItems) consent._signatures.Add(item.Signature);
            return consent;
        }

        internal bool Covers(TickPlanItem item) { return _signatures.Contains(item.Signature); }
        internal int Count { get { return _signatures.Count; } }
    }

    /// <summary>What an install, update or removal did: the ids written and removed, whether it finished, and why not.</summary>
    internal sealed class TickInstallOutcome
    {
        public bool Complete;
        public readonly List<string> Written = new List<string>();
        public readonly List<string> Removed = new List<string>();
        /// <summary>Set when nothing was written because the plan needs a choice the caller did not give, or cannot run.</summary>
        public string Refusal;
        public string Error;
    }

    /// <summary>
    /// The host half of a catalog companion's tick variant (N-shipped-shimeji-tick-01): which file set this host installs
    /// for an entry, under which ids, how that install compares with the catalog, and what goes with it when it is
    /// replaced, uninstalled or cancelled. Every method takes the library root, so --catalog-selftest drives the whole rule
    /// on a scratch library; the Companions pane drives the same <see cref="Decide"/>, <see cref="Install"/> and
    /// <see cref="RemovePartners"/>, with a message box as the asker.
    ///
    /// Rules, after two Codex reviews (2026-11-25 message 0b68db70, 2026-11-27 message 49871561):
    /// - Ownership is the entry's record (validated whole before use; damaged is a repair state, never "no record"), or,
    ///   for the main member, its provenance stamp. Matching bytes alone prove nothing.
    /// - Consent is bound to the final plan's items (action, folder, observed bytes), asked after the plan is made,
    ///   never stored, and every folder is observed again right before it is written or emptied: a change stops it.
    /// - Removal deletes only the files the catalog wrote (animations.xml it can prove, its own stamp), then the folder only
    ///   if empty. An unreadable file stops the plan with its reason.
    /// - Every hash the catalog may have written since the last commit is carried across operations.
    /// </summary>
    internal static class CatalogTickInstall
    {
        /// <summary>The entry's ownership record, beside the main member's animations.xml.</summary>
        internal const string RecordFileName = "catalog.pack.json";
        internal const string FileName = "animations.xml";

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

        /// <summary>Whether a host reporting <paramref name="hostVersion"/> is at or above <paramref name="floor"/>.</summary>
        internal static bool MeetsFloor(string hostVersion, string floor)
        {
            Version minimum;
            Version current;
            if (!TryParseFloor(floor, out minimum)) return false;
            if (!ModuleHostRequirement.TryParseVersion(hostVersion, out current)) return false;
            return minimum <= current;
        }

        /// <summary>The variant this host installs for <paramref name="pet"/>, or null for the classic file.</summary>
        internal static CatalogTickVariant Choose(CatalogCompanion pet, string hostVersion)
        {
            if (pet == null || pet.Tick == null) return null;
            return MeetsFloor(hostVersion, pet.Tick.MinHostVersion) ? pet.Tick : null;
        }

        // ---- looking at files ---------------------------------------------------------------------------------------

        /// <summary>What is at <paramref name="path"/> now, by opening it (<see cref="CatalogFiles.Observe"/>): absent only
        /// when the open says so, a folder or a link, unreadable (locked, denied, damaged) with the reason, or hashed.</summary>
        internal static CatalogFileObservation Observe(string path)
        {
            return CatalogFiles.Observe(path);
        }

        /// <summary>The largest record this host reads; a bigger one is damaged.</summary>
        private const int MaximumRecordBytes = 1024 * 1024;

        private static CatalogFileObservation ObserveMember(string libraryRoot, string id)
        {
            return Observe(Path.Combine(libraryRoot, id, FileName));
        }

        // ---- the record -----------------------------------------------------------------------------------------------

        internal static string RecordPath(string entryId, string libraryRoot)
        {
            return Path.Combine(CompanionProvenance.SafeLibraryDirectory(entryId, libraryRoot), RecordFileName);
        }

        private static bool IsSha(string value)
        {
            if (value == null || value.Length != 64) return false;
            foreach (char c in value) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }

        /// <summary>
        /// The entry's record, validated WHOLE: schema, the entry id it names, the pack, every row's key, id and full
        /// SHA-256, one main row, unique ids and keys, and the transaction's shape. Anything else is Invalid with the reason;
        /// a file that cannot be read is Unreadable. Neither is ever treated as "no record": the caller shows a repair state
        /// and changes nothing until the user chooses.
        /// </summary>
        internal static CatalogRecordRead ReadRecord(string entryId, string libraryRoot)
        {
            string path;
            try { path = RecordPath(entryId, libraryRoot); }
            catch (Exception ex) { return new CatalogRecordRead { Status = CatalogRecordStatus.Unreadable, Reason = ex.Message }; }
            // One open: what decides "absent" is the same handle the bytes are read through.
            byte[] raw;
            CatalogFileObservation seen = CatalogFiles.Read(path, MaximumRecordBytes, out raw);
            if (seen.State == CatalogFileState.Absent) return new CatalogRecordRead { Status = CatalogRecordStatus.Absent };
            if (seen.State != CatalogFileState.Hashed) return new CatalogRecordRead { Status = CatalogRecordStatus.Unreadable, Reason = seen.ToString() };
            string text;
            try { text = new UTF8Encoding(false, true).GetString(raw).TrimStart((char)0xFEFF); }
            catch (Exception ex) { return new CatalogRecordRead { Status = CatalogRecordStatus.Unreadable, Reason = ex.Message }; }
            string reason;
            CatalogPackRecord record = Validate(text, entryId, out reason);
            return record != null
                ? new CatalogRecordRead { Status = CatalogRecordStatus.Valid, Record = record }
                : new CatalogRecordRead { Status = CatalogRecordStatus.Invalid, Reason = reason };
        }

        private static CatalogPackRecord Validate(string text, string entryId, out string reason)
        {
            reason = null;
            JsonObject root;
            try { root = JsonNode.Parse(text) as JsonObject; }
            catch (Exception ex) { reason = "it is not JSON (" + ex.Message + ")"; return null; }
            if (root == null) { reason = "it is not a JSON object"; return null; }
            if (JsonRead.IntOrNull(root["schema"]) != 2) { reason = "its schema is not 2"; return null; }
            if (!string.Equals(Text(root["entry"]), entryId, StringComparison.OrdinalIgnoreCase))
            { reason = "it names entry '" + CatalogText.Echo(Text(root["entry"]), 64) + "', not '" + entryId + "'"; return null; }
            string pack = Text(root["pack"]);
            if (pack == null) { reason = "it has no pack"; return null; }
            var record = new CatalogPackRecord { Pack = pack };
            if (!ReadRows(root["members"], record.Members, "members", true, out reason)) return null;
            if (!MemberSetRule(record.Members, entryId, pack.Length > 0, "members", out reason)) return null;
            JsonNode pendingNode = root["pending"];
            if (pendingNode != null)
            {
                JsonObject pending = pendingNode as JsonObject;
                if (pending == null) { reason = "its pending transaction is not an object"; return null; }
                string operation = Text(pending["operation"]);
                if (operation != "install" && operation != "classic" && operation != "uninstall" && operation != "cancel")
                { reason = "its pending operation '" + CatalogText.Echo(operation, 32) + "' is not install, classic, uninstall or cancel"; return null; }
                string pendingPack = Text(pending["pack"]);
                if (pendingPack == null) { reason = "its pending transaction has no pack"; return null; }
                record.Pending = new CatalogPackPending { Operation = operation, Pack = pendingPack };
                if (!ReadRows(pending["members"], record.Pending.Members, "pending members", true, out reason)) return null;
                bool writes = operation == "install" || operation == "classic";
                if (writes && !MemberSetRule(record.Pending.Members, entryId, true, "pending members", out reason)) return null;
                if (!writes && record.Pending.Members.Count > 0) { reason = "its pending " + operation + " lists members to write"; return null; }
                if (!ReadRows(pending["remove"], record.Pending.Remove, "pending removals", false, out reason)) return null;
                if (!ReadRows(pending["written"], record.Pending.Written, "pending writes", false, out reason)) return null;
                foreach (CatalogPackFile r in record.Pending.Remove)
                    if (string.Equals(r.Id, entryId, StringComparison.OrdinalIgnoreCase))
                    { reason = "its pending removals name the main member's folder"; return null; }
            }
            return record;
        }

        private static string Text(JsonNode node)
        {
            JsonValue value = node as JsonValue;
            string text;
            return value != null && value.TryGetValue(out text) ? text : null;
        }

        private static bool ReadRows(JsonNode node, List<CatalogPackFile> into, string what, bool uniqueKeys, out string reason)
        {
            reason = null;
            JsonArray list = node as JsonArray;
            if (list == null) { reason = "its " + what + " list is missing"; return false; }
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var keys = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < list.Count; i++)
            {
                JsonObject o = list[i] as JsonObject;
                string where = what + " row " + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (o == null) { reason = where + " is not an object"; return false; }
                string key = Text(o["key"]), id = Text(o["id"]), sha = Text(o["sha256"]);
                if (key == null) { reason = where + " has no key"; return false; }
                if (id == null || !SecureDownload.IsSafeId(id)) { reason = where + " has no valid id"; return false; }
                if (!IsSha(sha)) { reason = where + " has no valid sha256"; return false; }
                if (uniqueKeys && (!ids.Add(id) || !keys.Add(key))) { reason = where + " repeats an id or a key"; return false; }
                into.Add(new CatalogPackFile { Key = key, Id = id, Sha256 = sha });
            }
            return true;
        }

        /// <summary>A member set's shape: with a pack, exactly one row in the entry's own folder (the main member); with
        /// none, nothing (a classic install keeps no committed record).</summary>
        private static bool MemberSetRule(List<CatalogPackFile> rows, string entryId, bool hasPackOrWrites, string what, out string reason)
        {
            reason = null;
            int mains = 0;
            foreach (CatalogPackFile r in rows) if (string.Equals(r.Id, entryId, StringComparison.OrdinalIgnoreCase)) mains++;
            if (!hasPackOrWrites)
            {
                if (rows.Count > 0) { reason = "its " + what + " list rows but names no pack"; return false; }
                return true;
            }
            if (mains != 1) { reason = "its " + what + " have " + mains + " rows in the main member's folder, not 1"; return false; }
            return true;
        }

        private static JsonArray RowsNode(IEnumerable<CatalogPackFile> files)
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
            bool classicOnly = record.Pending == null && string.IsNullOrEmpty(record.Pack);
            if (classicOnly)
            {
                RemoveRecordFile(entryId, libraryRoot);
                return;
            }
            var root = new JsonObject
            {
                ["schema"] = 2,
                ["entry"] = entryId,
                ["pack"] = record.Pack ?? "",
                ["members"] = RowsNode(string.IsNullOrEmpty(record.Pack) ? new List<CatalogPackFile>() : record.Members),
            };
            if (record.Pending != null)
                root["pending"] = new JsonObject
                {
                    ["operation"] = record.Pending.Operation,
                    ["pack"] = record.Pending.Pack ?? "",
                    ["members"] = RowsNode(record.Pending.Members),
                    ["remove"] = RowsNode(record.Pending.Remove),
                    ["written"] = RowsNode(record.Pending.Written),
                };
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            SecureDownload.WriteAllBytesAtomic(path, new UTF8Encoding(false).GetBytes(root.ToJsonString()));
        }

        /// <summary>Set a damaged record aside, keeping it beside the folder as catalog.pack.json.damaged (or -2, -3...), on
        /// the user's explicit choice. Every file stays where it is.</summary>
        internal static bool SetRecordAside(string entryId, string libraryRoot, out string kept, out string error)
        {
            kept = null;
            error = null;
            try
            {
                CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, entryId);
                if (open.Folder == null) { error = open.Reason; return false; }
                using (CatalogFolder folder = open.Folder)
                {
                    CatalogFileObservation seen = folder.Observe(RecordFileName);
                    if (seen.State != CatalogFileState.Hashed) { error = RecordFileName + " is " + seen; return false; }
                    for (int n = 1; n <= CatalogFiles.MaximumKept; n++)
                    {
                        string target = RecordFileName + (n == 1 ? ".damaged" : ".damaged-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        CatalogAct renamed = folder.RenameIfUnchanged(RecordFileName, seen.Hash, target);
                        if (renamed.Result == CatalogActResult.Done) { kept = target; return true; }
                        if (renamed.Result != CatalogActResult.Exists) { error = renamed.ToString(); return false; }
                    }
                    error = "no free name to set it aside under";
                    return false;
                }
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        /// <summary>Remove the entry's record through the handle that proved the bytes observed just before; a record
        /// that changed in between, or that cannot be removed, stops the caller.</summary>
        private static void RemoveRecordFile(string entryId, string libraryRoot)
        {
            CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, entryId);
            if (open.Result == CatalogActResult.AlreadyAbsent) return;
            if (open.Folder == null) throw new IOException(entryId + ": " + open.Reason);
            using (CatalogFolder folder = open.Folder)
            {
                CatalogFileObservation seen = folder.Observe(RecordFileName);
                if (seen.State == CatalogFileState.Absent) return;
                if (seen.State != CatalogFileState.Hashed) throw new IOException(RecordFileName + " is " + seen);
                CatalogAct gone = folder.RemoveIfUnchanged(RecordFileName, seen.Hash);
                if (!gone.Succeeded) throw new IOException(RecordFileName + ": " + gone);
            }
        }

        /// <summary>Whether the entry's record needs the user: an operation that did not finish, or a damaged record.</summary>
        internal static bool HasPending(string entryId, string libraryRoot)
        {
            CatalogRecordRead read = ReadRecord(entryId, libraryRoot);
            return read.Damaged || (read.Status == CatalogRecordStatus.Valid && read.Record.Pending != null);
        }

        /// <summary>Entries whose first install did not finish: a folder holding a record and no animations.xml. What the
        /// pane lists with a local "remove what it left" action, which needs no catalog.</summary>
        internal static List<string> UnfinishedInstalls(string libraryRoot)
        {
            var found = new List<string>();
            if (string.IsNullOrEmpty(libraryRoot) || !Directory.Exists(libraryRoot)) return found;
            List<string> directories;
            try { directories = new List<string>(Directory.EnumerateDirectories(libraryRoot)); }
            catch (Exception) { return found; }
            directories.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string directory in directories)
            {
                string id = Path.GetFileName(directory);
                if (SecureDownload.IsSafeId(id) && Observe(Path.Combine(directory, RecordFileName)).State != CatalogFileState.Absent &&
                    Observe(Path.Combine(directory, FileName)).State == CatalogFileState.Absent)
                    found.Add(id);
            }
            return found;
        }

        // ---- the plan -------------------------------------------------------------------------------------------------

        /// <summary>Every library type that declares <paramref name="packId"/>, as (type id, its pack facts), in the order the
        /// host's pack index takes a folder, duplicates included.</summary>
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
                PackHeaderFacts facts = CompanionCatalog.ReadPackFacts(Path.Combine(directory, FileName));
                if (facts != null && string.Equals(facts.PackId, packId, StringComparison.Ordinal))
                    found.Add(new PackIndexEntry { TypeId = id, FromLibrary = true, Facts = facts });
            }
            return found;
        }

        /// <summary>Every hash the record proves the catalog may have written to <paramref name="id"/>: the committed row,
        /// the open transaction's writes and removals, and what earlier interrupted operations wrote.</summary>
        internal static HashSet<string> OwnedHashes(CatalogPackRecord record, string id)
        {
            var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (record == null) return hashes;
            var lists = new List<List<CatalogPackFile>> { record.Members };
            if (record.Pending != null) { lists.Add(record.Pending.Members); lists.Add(record.Pending.Remove); lists.Add(record.Pending.Written); }
            foreach (List<CatalogPackFile> list in lists)
                foreach (CatalogPackFile f in list)
                    if (string.Equals(f.Id, id, StringComparison.OrdinalIgnoreCase)) hashes.Add(f.Sha256);
            return hashes;
        }

        /// <summary>
        /// Plan writing <paramref name="members"/> (member key and the SHA-256 of the bytes to write, main first) for the
        /// catalog entry <paramref name="entryId"/> as pack <paramref name="packId"/> ("" for the classic file), or, with
        /// <paramref name="operation"/> uninstall or cancel and no members, emptying the record's other folders.
        ///
        /// A damaged record stops here: the plan carries the reason and no item, and nothing runs until the user sets it
        /// aside. Ids: the main member is the catalog id; another member keeps the id the record gives its key, else
        /// Studio's slug, unique against every library folder and bundled companion. Each item records what it observed.
        /// </summary>
        internal static TickInstallPlan Plan(string entryId, string packId, IList<KeyValuePair<string, string>> members,
            string libraryRoot, string bundledRoot, string operation)
        {
            var plan = new TickInstallPlan { Entry = entryId, Pack = packId ?? "", Operation = operation, Record = ReadRecord(entryId, libraryRoot) };
            if (plan.Record.Damaged) return plan;
            CatalogPackRecord record = plan.ValidRecord;
            plan.MainKey = members.Count > 0 ? members[0].Key : "";

            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in new[] { libraryRoot, bundledRoot })
            {
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                try { foreach (string directory in Directory.EnumerateDirectories(root)) taken.Add(Path.GetFileName(directory)); }
                catch (Exception) { }
            }
            var recordedByKey = new Dictionary<string, string>(StringComparer.Ordinal);
            var recordedIds = new List<CatalogPackFile>();
            if (record != null)
            {
                var lists = new List<List<CatalogPackFile>>();
                if (record.Pending != null) lists.Add(record.Pending.Members);
                lists.Add(record.Members);
                if (record.Pending != null) { lists.Add(record.Pending.Written); lists.Add(record.Pending.Remove); }
                foreach (List<CatalogPackFile> list in lists)
                    foreach (CatalogPackFile f in list)
                    {
                        if (string.Equals(f.Id, entryId, StringComparison.OrdinalIgnoreCase)) continue;
                        if (!recordedByKey.ContainsKey(f.Key) && f.Key.Length > 0) recordedByKey.Add(f.Key, f.Id);
                        bool seen = false;
                        foreach (CatalogPackFile r in recordedIds) if (string.Equals(r.Id, f.Id, StringComparison.OrdinalIgnoreCase)) { seen = true; break; }
                        if (!seen) recordedIds.Add(f);
                        taken.Add(f.Id);
                    }
            }

            // Writes.
            for (int i = 0; i < members.Count; i++)
            {
                string key = members[i].Key ?? "";
                string id;
                if (i == 0) id = entryId;
                else if (!recordedByKey.TryGetValue(key, out id) || plan.IdOf(key) != null || WritesId(plan, id))
                {
                    string slug = SafeId(entryId + " " + key);
                    id = FitId(slug, "");
                    for (int n = 2; taken.Contains(id) || WritesId(plan, id) || !SecureDownload.IsSafeId(id); n++)
                        id = FitId(slug, "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    taken.Add(id);
                }
                var item = new TickPlanItem { Key = key, Id = id, NewSha = members[i].Value ?? "", Observed = ObserveMember(libraryRoot, id) };
                HashSet<string> owned = OwnedHashes(record, id);
                if (i == 0)
                {
                    string stamp = CompanionProvenance.ReadStamp(Path.Combine(libraryRoot, id));
                    if (stamp.Length > 0) owned.Add(stamp);
                }
                switch (item.Observed.State)
                {
                    case CatalogFileState.Absent: item.Action = TickAction.Create; item.Owned = true; break;
                    case CatalogFileState.Unreadable:
                    case CatalogFileState.NotAFile:
                        plan.Blocked.Add(id + "\\" + FileName + " could not be read (" + item.Observed.Reason + ")");
                        item.Action = TickAction.Replace;
                        break;
                    default:
                        item.Owned = owned.Contains(item.Observed.Hash);
                        item.Action = item.Owned && string.Equals(item.Observed.Hash, item.NewSha, StringComparison.OrdinalIgnoreCase)
                            ? TickAction.Keep : TickAction.Replace;
                        break;
                }
                plan.Items.Add(item);
            }

            // Removals: every id the record names that this plan does not write, the main member's folder excepted.
            foreach (CatalogPackFile f in recordedIds)
            {
                if (WritesId(plan, f.Id)) continue;
                HashSet<string> owned = OwnedHashes(record, f.Id);
                var item = new TickPlanItem { Action = TickAction.Remove, Key = f.Key, Id = f.Id, Observed = ObserveMember(libraryRoot, f.Id), OwnedSha = f.Sha256 };
                switch (item.Observed.State)
                {
                    case CatalogFileState.Absent: item.Owned = true; break;
                    case CatalogFileState.Unreadable:
                    case CatalogFileState.NotAFile:
                        plan.Blocked.Add(f.Id + "\\" + FileName + " could not be read (" + item.Observed.Reason + ")");
                        break;
                    default: item.Owned = owned.Contains(item.Observed.Hash); break;
                }
                plan.Items.Add(item);
            }

            // Conflicts: another library holder of one of this pack's (pack id, member key).
            if (plan.Pack.Length > 0)
                foreach (PackIndexEntry holder in LibraryMembersOf(plan.Pack, libraryRoot))
                {
                    if (WritesId(plan, holder.TypeId) || RemovesId(plan, holder.TypeId)) continue;
                    bool clash = false;
                    foreach (TickPlanItem w in plan.Writes) if (string.Equals(holder.Facts.Member, w.Key, StringComparison.Ordinal)) clash = true;
                    if (!clash) continue;
                    var item = new TickPlanItem { Action = TickAction.Migrate, Key = holder.Facts.Member, Id = holder.TypeId,
                        Observed = ObserveMember(libraryRoot, holder.TypeId) };
                    string folder = Path.Combine(libraryRoot, holder.TypeId);
                    try
                    {
                        foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                        {
                            CatalogFileObservation seen = Observe(file);
                            if (seen.State == CatalogFileState.Unreadable || seen.State == CatalogFileState.NotAFile)
                                plan.Blocked.Add(holder.TypeId + "\\" + file.Substring(folder.Length + 1) + " could not be read (" + seen.Reason + ")");
                            item.Files[file.Substring(folder.Length + 1)] = seen;
                        }
                    }
                    catch (Exception ex) { plan.Blocked.Add(holder.TypeId + " could not be listed (" + ex.Message + ")"); }
                    plan.Items.Add(item);
                }
            return plan;
        }

        private static bool WritesId(TickInstallPlan plan, string id)
        {
            foreach (TickPlanItem w in plan.Writes) if (string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static bool RemovesId(TickInstallPlan plan, string id)
        {
            foreach (TickPlanItem r in plan.Removals) if (string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>The plan for a variant: its members' keys and hashes, main first.</summary>
        internal static TickInstallPlan PlanVariant(CatalogCompanion pet, CatalogTickVariant variant, string libraryRoot, string bundledRoot)
        {
            var members = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>(variant.MainKey, variant.Main.Sha256) };
            foreach (CatalogTickMember m in variant.Members)
                if (!string.Equals(m.Key, variant.MainKey, StringComparison.Ordinal)) members.Add(new KeyValuePair<string, string>(m.Key, m.Sha256));
            return Plan(pet.Id, variant.PackId, members, libraryRoot, bundledRoot, "install");
        }

        /// <summary>The plan for the classic file: one member, no pack. With no record this is the classic install as it
        /// always was, plus the observation that binds any question to the bytes on disk.</summary>
        internal static TickInstallPlan PlanClassic(CatalogCompanion pet, string libraryRoot, string bundledRoot)
        {
            return Plan(pet.Id, "", new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("", pet.Sha256) },
                libraryRoot, bundledRoot, "classic");
        }

        /// <summary>The plan for uninstalling the entry (or cancelling an unfinished first install): every folder the record
        /// names other than the main member's is emptied of the catalog's files first; the caller removes the main member
        /// last. An entry with no record names nothing.</summary>
        internal static TickInstallPlan PlanUninstall(string entryId, string libraryRoot, bool cancel)
        {
            return Plan(entryId, "", new List<KeyValuePair<string, string>>(), libraryRoot, null, cancel ? "cancel" : "uninstall");
        }

        // ---- deciding -------------------------------------------------------------------------------------------------

        /// <summary>
        /// The questions only the user can answer, asked AFTER the final plan is made and naming exactly its items: a
        /// damaged record (set it aside?), then every folder the plan would replace, empty or migrate that the catalog
        /// cannot prove it wrote. Returns the consent to those items (with <paramref name="plan"/> replaced by the plan
        /// made again after a record was set aside), or null with the refusal in <paramref name="outcome"/>. The pane's
        /// download, update and uninstall call this with a message box as <paramref name="ask"/>; the self-test calls it
        /// with a scripted one. <paramref name="replan"/> makes the plan again from the same inputs.
        /// </summary>
        internal static TickConsent Decide(ref TickInstallPlan plan, Func<TickInstallPlan> replan, string libraryRoot, string display,
            Func<string, bool> ask, TickInstallOutcome outcome)
        {
            if (plan.RecordProblem != null)
            {
                if (!ask(DamagedQuestion(plan, display)))
                {
                    outcome.Refusal = "the record of what the catalog installed for " + display + " is damaged (" + plan.RecordProblem + ")";
                    return null;
                }
                string kept, error;
                if (!SetRecordAside(plan.Entry, libraryRoot, out kept, out error))
                {
                    outcome.Error = "the damaged record could not be set aside (" + error + ")";
                    return null;
                }
                plan = replan();
                if (plan.RecordProblem != null) { outcome.Refusal = plan.RecordProblem; return null; }
            }
            if (plan.Blocked.Count > 0)
            {
                outcome.Refusal = string.Join("; ", plan.Blocked.ToArray());
                return null;
            }
            List<TickPlanItem> items = plan.ConsentItems;
            if (items.Count == 0) return TickConsent.None;
            if (!ask(ConsentQuestion(plan, display)))
            {
                outcome.Refusal = Describe(items) + " kept";
                return null;
            }
            return TickConsent.To(plan);
        }

        internal static string DamagedQuestion(TickInstallPlan plan, string display)
        {
            return "The record of what the catalog installed for “" + display + "” is damaged: " + plan.RecordProblem + ". The app " +
                "cannot tell which of its files the catalog wrote, so it changes nothing while that record is in use.\n\n" +
                "Set the record aside (it is kept beside the files as " + RecordFileName + ".damaged) and go on? Every file stays " +
                "where it is; any the catalog can no longer prove it wrote is named before it is touched.";
        }

        internal static string ConsentQuestion(TickInstallPlan plan, string display)
        {
            var sb = new StringBuilder();
            sb.Append("This would change files of “").Append(display).Append("” that the catalog cannot prove it wrote, or that changed since it wrote them:\n\n");
            foreach (TickPlanItem item in plan.ConsentItems) sb.Append("- ").Append(Line(item)).Append('\n');
            sb.Append("\nGo ahead? Only these files are touched, and if any of them changes before it is touched, nothing more is changed.");
            return sb.ToString();
        }

        private static string Line(TickPlanItem item)
        {
            switch (item.Action)
            {
                case TickAction.Replace: return item.Id + "\\" + FileName + ": replace (" + item.Observed + ")";
                case TickAction.Remove: return item.Id + "\\" + FileName + ": remove (" + item.Observed + ")";
                default:
                    var files = new List<string>();
                    foreach (KeyValuePair<string, CatalogFileObservation> f in item.Files) files.Add(f.Key + " (" + f.Value + ")");
                    return item.Id + ": remove another copy of this pack, " + item.Files.Count + " file(s): " + string.Join(", ", files.ToArray());
            }
        }

        private static string Describe(List<TickPlanItem> items)
        {
            var ids = new List<string>();
            foreach (TickPlanItem i in items) ids.Add(i.Id);
            return string.Join(", ", ids.ToArray()) + (items.Count == 1 ? " was" : " were");
        }

        // ---- carrying it out ------------------------------------------------------------------------------------------

        /// <summary>Whether the plan may run with <paramref name="consent"/>: no damaged record, nothing unreadable, and every
        /// item that needs the user's yes covered by it, exactly.</summary>
        internal static bool Admit(TickInstallPlan plan, TickConsent consent, TickInstallOutcome outcome)
        {
            if (plan.RecordProblem != null) { outcome.Refusal = "the record of what the catalog installed is damaged (" + plan.RecordProblem + ")"; return false; }
            if (plan.Blocked.Count > 0) { outcome.Refusal = string.Join("; ", plan.Blocked.ToArray()); return false; }
            var missing = new List<TickPlanItem>();
            foreach (TickPlanItem item in plan.ConsentItems) if (consent == null || !consent.Covers(item)) missing.Add(item);
            if (missing.Count > 0)
            {
                outcome.Refusal = Describe(missing) + " not agreed to";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Open the transaction BEFORE anything is written: the record with what this operation writes and empties, and
        /// every hash an earlier interrupted operation may have written (its writes, removals and carried writes), so
        /// nothing the catalog wrote is forgotten when the user switches from one operation to another. Consent is not
        /// written: a retry asks again.
        /// </summary>
        internal static void Open(TickInstallPlan plan, string libraryRoot)
        {
            CatalogPackRecord record = plan.ValidRecord ?? new CatalogPackRecord();
            var pending = new CatalogPackPending { Operation = plan.Operation, Pack = plan.Pack };
            if (record.Pending != null)
            {
                Carry(pending.Written, record.Pending.Written);
                Carry(pending.Written, record.Pending.Members);
                Carry(pending.Written, record.Pending.Remove);
            }
            foreach (TickPlanItem w in plan.Writes) pending.Members.Add(new CatalogPackFile { Key = w.Key, Id = w.Id, Sha256 = w.NewSha });
            foreach (TickPlanItem r in plan.Removals)
                pending.Remove.Add(new CatalogPackFile { Key = r.Key, Id = r.Id, Sha256 = r.OwnedSha });
            record.Pending = pending;
            plan.Record = new CatalogRecordRead { Status = CatalogRecordStatus.Valid, Record = record };
            WriteRecord(plan.Entry, libraryRoot, record);
        }

        private static void Carry(List<CatalogPackFile> into, List<CatalogPackFile> from)
        {
            foreach (CatalogPackFile f in from)
            {
                bool seen = false;
                foreach (CatalogPackFile g in into)
                    if (string.Equals(g.Id, f.Id, StringComparison.OrdinalIgnoreCase) && string.Equals(g.Sha256, f.Sha256, StringComparison.OrdinalIgnoreCase)) { seen = true; break; }
                if (!seen) into.Add(new CatalogPackFile { Key = f.Key, Id = f.Id, Sha256 = f.Sha256 });
            }
        }

        /// <summary>Whether the folder an item names still holds exactly what the plan observed there; the reason otherwise.</summary>
        internal static string Unchanged(TickPlanItem item, string libraryRoot)
        {
            CatalogFileObservation now = ObserveMember(libraryRoot, item.Id);
            if (!now.SameAs(item.Observed))
                return item.Id + "\\" + FileName + " changed since the plan was made (" + item.Observed + ", now " + now + "), so nothing more was changed";
            return null;
        }

        /// <summary>
        /// Write a checked variant as <paramref name="plan"/> says, as one transaction: the record opened first, then the
        /// other members, the main member LAST, each target observed again right before it is written, then the removals,
        /// then the commit. A failure or a change leaves the record open, so the entry reads as Incomplete and the next
        /// attempt (asking again) finishes it. <paramref name="fault"/> is null in production; the self-test throws from it.
        /// </summary>
        internal static TickInstallOutcome Install(TickInstallPlan plan, IDictionary<string, byte[]> bytesByKey, TickConsent consent,
            string libraryRoot, Action<string> beforeRemove, Action<string> fault)
        {
            var outcome = new TickInstallOutcome();
            if (!Admit(plan, consent, outcome)) return outcome;
            try
            {
                Open(plan, libraryRoot);
                Step(fault, "open");
                var order = new List<TickPlanItem>();
                foreach (TickPlanItem w in plan.Writes) if (!string.Equals(w.Id, plan.Entry, StringComparison.OrdinalIgnoreCase)) order.Add(w);
                foreach (TickPlanItem w in plan.Writes) if (string.Equals(w.Id, plan.Entry, StringComparison.OrdinalIgnoreCase)) order.Add(w);
                foreach (TickPlanItem w in order)
                {
                    if (w.Action == TickAction.Keep) continue;
                    Step(fault, "write:" + w.Id);
                    string changed = Unchanged(w, libraryRoot);
                    if (changed != null) { outcome.Error = changed; return outcome; }
                    byte[] bytes = bytesByKey[w.Key];
                    string directory = CompanionProvenance.SafeLibraryDirectory(w.Id, libraryRoot);
                    Directory.CreateDirectory(directory);
                    SecureDownload.WriteAllBytesAtomic(Path.Combine(directory, "animations.xml"), bytes);
                    CompanionProvenance.WriteStamp(directory, CompanionProvenance.HashBytes(bytes));
                    outcome.Written.Add(w.Id);
                }
                Finish(plan, consent, libraryRoot, beforeRemove, fault, outcome);
            }
            catch (Exception ex) { outcome.Error = ex.Message; }
            return outcome;
        }

        /// <summary>
        /// The removals and migrations, then the commit. A folder is emptied only of animations.xml (when it still holds
        /// what was observed, and that is either the catalog's or agreed to) and of the catalog's own stamp, and removed
        /// only if nothing else is left in it; a migrated copy loses exactly the files the user was shown. A change since
        /// the plan stops here with the record open.
        /// </summary>
        internal static void Finish(TickInstallPlan plan, TickConsent consent, string libraryRoot, Action<string> beforeRemove,
            Action<string> fault, TickInstallOutcome outcome)
        {
            CatalogPackRecord record = plan.ValidRecord;
            foreach (TickPlanItem r in plan.Removals)
            {
                string directory = CompanionProvenance.SafeLibraryDirectory(r.Id, libraryRoot);
                if (!Directory.Exists(directory)) continue;
                string changed = Unchanged(r, libraryRoot);
                if (changed != null) { outcome.Error = changed; return; }
                if (r.NeedsConsent && (consent == null || !consent.Covers(r))) { outcome.Error = r.Id + " was not agreed to, so it was kept"; return; }
                Step(fault, "remove:" + r.Id);
                if (beforeRemove != null) { try { beforeRemove(r.Id); } catch (Exception) { } }
                string problem = RemoveMemberFiles(libraryRoot, r, record);
                if (problem != null) { outcome.Error = problem; return; }
                CatalogFiles.RemoveFolderIfEmpty(libraryRoot, r.Id);
                outcome.Removed.Add(r.Id);
            }
            foreach (TickPlanItem m in plan.Conflicts)
            {
                if (consent == null || !consent.Covers(m)) { outcome.Error = m.Id + " was not agreed to, so it was kept"; return; }
                string directory = CompanionProvenance.SafeLibraryDirectory(m.Id, libraryRoot);
                var now = new SortedDictionary<string, CatalogFileObservation>(StringComparer.OrdinalIgnoreCase);
                if (Directory.Exists(directory))
                    foreach (string file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
                        now[file.Substring(directory.Length + 1)] = Observe(file);
                bool same = now.Count == m.Files.Count;
                foreach (KeyValuePair<string, CatalogFileObservation> f in m.Files)
                {
                    CatalogFileObservation seen;
                    if (!now.TryGetValue(f.Key, out seen) || !seen.SameAs(f.Value)) same = false;
                }
                if (!same) { outcome.Error = m.Id + " changed since you were asked, so it was kept and nothing more was changed"; return; }
                Step(fault, "migrate:" + m.Id);
                if (beforeRemove != null) { try { beforeRemove(m.Id); } catch (Exception) { } }
                foreach (KeyValuePair<string, CatalogFileObservation> f in m.Files)
                {
                    string problem = RemoveShownFile(libraryRoot, m.Id, f.Key, f.Value);
                    if (problem != null) { outcome.Error = problem; return; }
                }
                foreach (string sub in SubdirectoriesDeepestFirst(directory)) RemoveSubfolderIfEmpty(libraryRoot, m.Id, sub.Substring(directory.Length + 1));
                CatalogFiles.RemoveFolderIfEmpty(libraryRoot, m.Id);
                outcome.Removed.Add(m.Id);
            }
            Step(fault, "commit");
            record.Pack = record.Pending.Pack;
            record.Members.Clear();
            record.Members.AddRange(record.Pending.Members);
            record.Pending = null;
            WriteRecord(plan.Entry, libraryRoot, record);
            outcome.Complete = true;
        }

        private static List<string> SubdirectoriesDeepestFirst(string directory)
        {
            var subs = new List<string>(Directory.Exists(directory) ? Directory.GetDirectories(directory, "*", SearchOption.AllDirectories) : new string[0]);
            subs.Sort(delegate (string a, string b) { return b.Length.CompareTo(a.Length); });
            return subs;
        }

        /// <summary>A removed member's animations.xml (when it held bytes, those observed) and the catalog's own stamp beside
        /// it (when the record proves it), each through the handle that proved its bytes, in the held folder. Null, or why
        /// it stopped.</summary>
        private static string RemoveMemberFiles(string libraryRoot, TickPlanItem r, CatalogPackRecord record)
        {
            CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, r.Id);
            if (open.Result == CatalogActResult.AlreadyAbsent) return null;
            if (open.Folder == null) return r.Id + " " + open.Reason;
            using (CatalogFolder folder = open.Folder)
            {
                if (r.Observed.State == CatalogFileState.Hashed)
                {
                    CatalogAct gone = folder.RemoveIfUnchanged(FileName, r.Observed.Hash);
                    if (!gone.Succeeded) return r.Id + "\\" + FileName + ": " + gone;
                }
                byte[] stampBytes;
                CatalogFileObservation stampSeen = folder.Read(CompanionProvenance.StampFileName, 4096, out stampBytes);
                if (stampSeen.State == CatalogFileState.Hashed)
                {
                    string stamped = new UTF8Encoding(false).GetString(stampBytes).Trim().ToLowerInvariant();
                    if (OwnedHashes(record, r.Id).Contains(stamped) || string.Equals(stamped, r.Observed.Hash, StringComparison.OrdinalIgnoreCase))
                    {
                        CatalogAct gone = folder.RemoveIfUnchanged(CompanionProvenance.StampFileName, stampSeen.Hash);
                        if (!gone.Succeeded) return r.Id + "\\" + CompanionProvenance.StampFileName + ": " + gone;
                    }
                }
            }
            return null;
        }

        /// <summary>One file a migration showed the user, by its path relative to the copy's folder: removed only if it
        /// still holds the bytes shown, through held folders all the way down. Null, or why it stopped.</summary>
        private static string RemoveShownFile(string libraryRoot, string id, string relative, CatalogFileObservation shown)
        {
            if (shown == null || shown.State != CatalogFileState.Hashed) return null;
            string[] parts = relative.Split('\\');
            CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, id);
            if (open.Result == CatalogActResult.AlreadyAbsent) return null;
            if (open.Folder == null) return id + " " + open.Reason;
            var held = new List<CatalogFolder> { open.Folder };
            try
            {
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    CatalogFolderOpen child = held[held.Count - 1].OpenChild(parts[i]);
                    if (child.Result == CatalogActResult.AlreadyAbsent) return null;
                    if (child.Folder == null) return id + "\\" + relative + " " + child.Reason;
                    held.Add(child.Folder);
                }
                CatalogAct gone = held[held.Count - 1].RemoveIfUnchanged(parts[parts.Length - 1], shown.Hash);
                return gone.Succeeded ? null : id + "\\" + relative + ": " + gone;
            }
            finally
            {
                for (int i = held.Count - 1; i >= 0; i--) held[i].Dispose();
            }
        }

        /// <summary>An emptied subfolder of a migrated copy, removed only when empty and never a link.</summary>
        private static void RemoveSubfolderIfEmpty(string libraryRoot, string id, string relative)
        {
            string[] parts = relative.Split('\\');
            CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, id);
            if (open.Folder == null) return;
            var held = new List<CatalogFolder> { open.Folder };
            try
            {
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    CatalogFolderOpen child = held[held.Count - 1].OpenChild(parts[i]);
                    if (child.Folder == null) return;
                    held.Add(child.Folder);
                }
                held[held.Count - 1].RemoveChildIfEmpty(parts[parts.Length - 1]);
            }
            finally
            {
                for (int i = held.Count - 1; i >= 0; i--) held[i].Dispose();
            }
        }

        /// <summary>
        /// Uninstall's first half, and the whole of cancelling an unfinished first install: every folder the record names
        /// other than the main member's is emptied of the catalog's files under the same transaction, before the caller
        /// removes the main member. A failure part way leaves the main member and its record to try again from. For a
        /// cancel, the record goes at the commit and the main folder too when nothing else is left in it.
        /// </summary>
        internal static TickInstallOutcome RemovePartners(TickInstallPlan plan, TickConsent consent, string libraryRoot,
            Action<string> beforeRemove, Action<string> fault)
        {
            var outcome = new TickInstallOutcome();
            if (plan.ValidRecord == null && plan.RecordProblem == null) { outcome.Complete = true; return outcome; }
            if (!Admit(plan, consent, outcome)) return outcome;
            try
            {
                Open(plan, libraryRoot);
                Finish(plan, consent, libraryRoot, beforeRemove, fault, outcome);
                if (outcome.Complete && plan.Operation == "cancel")
                    CatalogFiles.RemoveFolderIfEmpty(libraryRoot, plan.Entry);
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
        /// How the entry's installed files compare with <paramref name="plan"/>, worst first: a damaged record, an
        /// unreadable file, a file the user changed, no record of the main file, another copy of the pack, an unfinished
        /// operation, then an update. Owned means proven by the record (or the main member's stamp), never by bytes alone.
        /// </summary>
        internal static CompanionFreshness Freshness(TickInstallPlan plan, string libraryRoot)
        {
            if (plan.RecordProblem != null) return CompanionFreshness.RecordDamaged;
            CatalogPackRecord record = plan.ValidRecord;
            List<TickPlanItem> writes = plan.Writes;
            if (writes.Count == 0) return CompanionFreshness.NotInstalled;
            TickPlanItem main = writes[0];
            if (main.Observed.State == CatalogFileState.Absent && record == null) return CompanionFreshness.NotInstalled;
            CompanionFreshness worst = CompanionFreshness.UpToDate;
            if (plan.Blocked.Count > 0) worst = Worse(worst, CompanionFreshness.Unreadable);
            if (main.Observed.State == CatalogFileState.Absent) worst = Worse(worst, CompanionFreshness.UpdateAvailable);
            else if (main.Observed.State == CatalogFileState.Hashed)
            {
                if (string.Equals(main.Observed.Hash, main.NewSha, StringComparison.OrdinalIgnoreCase)) { }
                else if (main.Owned) worst = Worse(worst, CompanionFreshness.UpdateAvailable);
                else if (record != null || CompanionProvenance.ReadStamp(Path.Combine(libraryRoot, main.Id)).Length > 0)
                    worst = Worse(worst, CompanionFreshness.LocallyModified);
                else worst = Worse(worst, CompanionFreshness.UnknownProvenance);
            }
            for (int i = 1; i < writes.Count; i++)
            {
                TickPlanItem w = writes[i];
                CompanionFreshness state;
                if (w.Action == TickAction.Keep) state = CompanionFreshness.UpToDate;
                else if (w.Action == TickAction.Create) state = CompanionFreshness.UpdateAvailable;
                else state = w.Owned ? CompanionFreshness.UpdateAvailable : CompanionFreshness.LocallyModified;
                worst = Worse(worst, state);
            }
            foreach (TickPlanItem r in plan.Removals)
                if (r.Observed.State == CatalogFileState.Hashed)
                    worst = Worse(worst, r.Owned ? CompanionFreshness.UpdateAvailable : CompanionFreshness.LocallyModified);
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
                case CompanionFreshness.RecordDamaged: return 8;
                case CompanionFreshness.Unreadable: return 7;
                case CompanionFreshness.LocallyModified: return 6;
                case CompanionFreshness.UnknownProvenance: return 5;
                case CompanionFreshness.Shadowed: return 4;
                case CompanionFreshness.Incomplete: return 3;
                case CompanionFreshness.UpdateAvailable: return 2;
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
        /// no other member claiming that role, and the set valid as one pack (PackValidator). Null when the set may be
        /// installed.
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
