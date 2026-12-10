using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using DesktopAICompanion.Plugins;

namespace DesktopAICompanion
{
    // CatalogFileState, CatalogFileObservation and the primitives that act on files live in CatalogFiles.cs.

    /// <summary>One member of a catalog entry's install: its pack key ("" for a classic file), library id and the SHA-256
    /// of the bytes the catalog ships for it.</summary>
    internal sealed class CatalogPackFile
    {
        public string Key = "";
        public string Id = "";
        public string Sha256 = "";

        public CatalogPackFile Clone() { return new CatalogPackFile { Key = Key, Id = Id, Sha256 = Sha256 }; }
    }

    /// <summary>One file the app can show it wrote (design 1.1): "&lt;id&gt;/&lt;name&gt;" with the SHA-256 it read back
    /// after the write, and how that was proved ("write", or "stamp" for a migrated pre-record install). A row is
    /// appended only after a write returned and its file read back with the intended hash. OWNERSHIP IS THESE ROWS.</summary>
    internal sealed class CatalogWrittenRow
    {
        public string File = "";
        public string Sha256 = "";
        public string Proof = "write";

        public string Id { get { int cut = File.IndexOf('/'); return cut > 0 ? File.Substring(0, cut) : ""; } }
        public string Name { get { int cut = File.IndexOf('/'); return cut > 0 ? File.Substring(cut + 1) : File; } }
        public CatalogWrittenRow Clone() { return new CatalogWrittenRow { File = File, Sha256 = Sha256, Proof = Proof }; }
    }

    /// <summary>A replace persisted before it happens (amendment A2): the file, the backup name its old bytes take, the
    /// old and new hashes, and whether the old bytes were a written row ("row") or a file the user agreed to have
    /// replaced ("approved", amendment A7: never removed).</summary>
    internal sealed class CatalogReplacingRow
    {
        public string File = "";
        public string Backup = "";
        public string OldSha256 = "";
        public string NewSha256 = "";
        public string OldProof = "approved";

        public CatalogReplacingRow Clone()
        {
            return new CatalogReplacingRow { File = File, Backup = Backup, OldSha256 = OldSha256, NewSha256 = NewSha256, OldProof = OldProof };
        }
    }

    internal sealed class CatalogInstalled
    {
        /// <summary>"tick" or "classic".</summary>
        public string Variant = "classic";
        public string Pack = "";
        public readonly List<CatalogPackFile> Members = new List<CatalogPackFile>();
    }

    internal sealed class CatalogPending
    {
        /// <summary>install, update, uninstall or cancel.</summary>
        public string Operation = "";
        /// <summary>Ids an operation planned to write: kept so a retry reuses them; they never prove anything.</summary>
        public readonly List<CatalogPackFile> Planned = new List<CatalogPackFile>();
        public readonly List<CatalogReplacingRow> Replacing = new List<CatalogReplacingRow>();
    }

    /// <summary>
    /// What a catalog entry installed (design 1.1, schema 3), kept in its main folder as
    /// <see cref="CatalogTickInstall.RecordFileName"/>: the committed install, the rows of every file the app can show it
    /// wrote, the folders it once wrote and gave up (released, amendment A1), and the operation under way. A record with
    /// nothing installed, nothing under way, no rows and released folders is a TOMBSTONE (amendment A6): the durable
    /// evidence that the folders it names belonged to this entry.
    /// </summary>
    internal sealed class CatalogInstallRecord
    {
        public string Entry = "";
        public CatalogInstalled Installed;
        public readonly List<CatalogWrittenRow> Written = new List<CatalogWrittenRow>();
        public readonly List<string> Released = new List<string>();
        public CatalogPending Pending;

        public bool IsTombstone { get { return Installed == null && Pending == null && Written.Count == 0 && Released.Count > 0; } }

        /// <summary>Every id the record names: installed, planned, written and released, the entry's own folder included.</summary>
        public List<string> NamedIds()
        {
            var ids = new List<string>();
            Action<string> add = delegate (string id)
            {
                if (string.IsNullOrEmpty(id)) return;
                foreach (string seen in ids) if (string.Equals(seen, id, StringComparison.OrdinalIgnoreCase)) return;
                ids.Add(id);
            };
            add(Entry);
            if (Installed != null) foreach (CatalogPackFile m in Installed.Members) add(m.Id);
            if (Pending != null) foreach (CatalogPackFile p in Pending.Planned) add(p.Id);
            foreach (CatalogWrittenRow w in Written) add(w.Id);
            foreach (string r in Released) add(r);
            return ids;
        }

        public CatalogInstallRecord Clone()
        {
            var copy = new CatalogInstallRecord { Entry = Entry };
            if (Installed != null)
            {
                copy.Installed = new CatalogInstalled { Variant = Installed.Variant, Pack = Installed.Pack };
                foreach (CatalogPackFile m in Installed.Members) copy.Installed.Members.Add(m.Clone());
            }
            foreach (CatalogWrittenRow w in Written) copy.Written.Add(w.Clone());
            copy.Released.AddRange(Released);
            if (Pending != null)
            {
                copy.Pending = new CatalogPending { Operation = Pending.Operation };
                foreach (CatalogPackFile p in Pending.Planned) copy.Pending.Planned.Add(p.Clone());
                foreach (CatalogReplacingRow r in Pending.Replacing) copy.Pending.Replacing.Add(r.Clone());
            }
            return copy;
        }
    }

    internal enum CatalogRecordStatus { Absent, Valid, Invalid, Unreadable }

    /// <summary>A record as read: absent, valid, or damaged with the reason (never read as "no record"), with the SHA-256
    /// of its raw bytes, and whether an unresolved replace (the intent file) or the durable conflict marker sits beside
    /// it (amendments A2, A7).</summary>
    internal sealed class CatalogRecordRead
    {
        public CatalogRecordStatus Status;
        public CatalogInstallRecord Record;
        public string Reason = "";
        public string Sha = "";
        public bool ConflictMarkerPresent;
        public CatalogFileState IntentState;
        public bool ListedReplace;
        public bool RecordNameNotAFile;
        public bool Conflict { get { return ConflictMarkerPresent || IntentState != CatalogFileState.Absent || ListedReplace; } }
        public bool Damaged { get { return Status == CatalogRecordStatus.Invalid || Status == CatalogRecordStatus.Unreadable; } }

        public CatalogFileObservation Observation
        {
            get
            {
                return Status == CatalogRecordStatus.Absent
                    ? new CatalogFileObservation { State = CatalogFileState.Absent }
                    : new CatalogFileObservation { State = CatalogFileState.Hashed, Hash = Sha };
            }
        }
    }

    /// <summary>What a library folder is to the catalog (design 2.1, amendment A1).</summary>
    internal enum CatalogKind { NotCatalog, Recorded, Legacy, Damaged, Member }

    internal sealed class CatalogEntryKind
    {
        public CatalogKind Kind;
        /// <summary>The catalog entry the folder belongs to: itself, or for a Member the main entry whose record names it.</summary>
        public string Entry = "";
        public string Reason = "";
        public string ReadableStandIn;

        public override string ToString() { return Kind + (Entry.Length > 0 ? " " + Entry : "") + (Reason.Length > 0 ? " (" + Reason + ")" : ""); }
    }

    /// <summary>Why a file stays in the library (design 2.6): the closed set <see cref="CatalogTickInstall.LeftText"/>
    /// words.</summary>
    internal enum CatalogLeftReason
    {
        NotWritten, Changed, Interrupted, SetAside, YourCopy, PartialWrite, Unreadable, InUse, Link, RecordDamaged, CannotShow,
        /// <summary>The app's own file, still holding what it wrote when the stop was reported, that a stopped uninstall or
        /// cancel never reached: the next attempt removes it if it is still unchanged (Codex B's reviews of d489e9b7 and
        /// e7e08e36).</summary>
        NotYetRemoved,
        /// <summary>A record-family name no writer of the app makes (a near miss of a temporary, a set-aside copy or a kept
        /// copy): nothing says where it came from, so it is not attributed to an interrupted write or a set-aside
        /// (N-audit-1201-F-C45, round 3).</summary>
        Unrecognised,
        /// <summary>A file the record's row proves the app wrote, still holding the row's bytes when it is shown, beside a
        /// record in conflict: what stays of a damaged card (Show what stays) says so, never that the app cannot show it
        /// wrote it (N-audit-1201-F-C36, round 4).</summary>
        ProvenInConflict,
        RecordInConflict,
        StandInWithoutRecord,
        ReadOnly,
    }

    /// <summary>One file or folder left in the library, by its path relative to the library ("fox\notes.txt").</summary>
    internal sealed class CatalogLeft
    {
        public string Path = "";
        public CatalogLeftReason Reason;
        public string Detail = "";

        public override string ToString() { return Path + " (" + CatalogTickInstall.LeftText(Reason, Detail) + ")"; }
    }

    internal enum TickStep { Create, Replace, Keep }

    /// <summary>One file an install or update writes, with what was observed there when the plan was made.</summary>
    internal sealed class TickWrite
    {
        public string Key = "";
        public string Id = "";
        public string Name = CatalogTickInstall.FileName;
        public string NewSha = "";
        public CatalogFileObservation Observed;
        /// <summary>The observed bytes equal a written row (or the legacy stamp pair): the app can show it wrote them.</summary>
        public bool Proven;
        public TickStep Step;
        /// <summary>Replacing an unproven file: asked about, naming the observation (design 2.3 step 3).</summary>
        public bool Ask;

        public string File { get { return Id + "/" + Name; } }
        public string Shown { get { return Id + "\\" + Name; } }
        /// <summary>What a yes to this write is bound to: the file and exactly the bytes observed in it.</summary>
        public string Signature { get { return File.ToLowerInvariant() + "|" + (Observed == null ? "" : Observed.State + "|" + Observed.Hash); } }
    }

    /// <summary>One written row a removal deletes, if its file still holds the row's hash.</summary>
    internal sealed class TickRemoval
    {
        public string Id = "";
        public string Name = "";
        public string Sha256 = "";
        public string File { get { return Id + "/" + Name; } }
    }

    /// <summary>
    /// Everything an install or update of one catalog entry would do, decided before anything is written, with what it
    /// observed in each folder (design 2.3).
    /// </summary>
    internal sealed class TickInstallPlan
    {
        public string Entry = "";
        public string Pack = "";
        public string Variant = "classic";
        public string MainKey = "";
        public string MainSha = "";
        public string Operation = "install";
        public CatalogRecordRead Record = new CatalogRecordRead { Status = CatalogRecordStatus.Absent };
        /// <summary>The migrated stamp pair of an install made before records (design 1.2), when there is no record.</summary>
        public readonly List<CatalogWrittenRow> LegacyRows = new List<CatalogWrittenRow>();
        public readonly List<TickWrite> Writes = new List<TickWrite>();
        /// <summary>Folders the entry's record names that this plan no longer writes (dropped members).</summary>
        public readonly List<string> DropIds = new List<string>();
        public readonly List<TickRemoval> Removals = new List<TickRemoval>();
        public readonly List<CatalogLeft> Left = new List<CatalogLeft>();
        /// <summary>What recovery (reconciliation) kept while this plan was made: history, reported with the outcome, never
        /// part of what the plan is compared on.</summary>
        public readonly List<CatalogLeft> Recovered = new List<CatalogLeft>();
        public readonly List<string> RecoveryActions = new List<string>();
        /// <summary>Other library copies of this pack's members ("key: id"), reported and never touched.</summary>
        public readonly List<string> Shadowed = new List<string>();
        public readonly List<string> Blocked = new List<string>();
        /// <summary>Ids a set-aside record named (adopted condition 2): carried into released[], zero delete authority.</summary>
        public readonly List<string> Reservation = new List<string>();
        /// <summary>Why the entry's record cannot be used; then only a set-aside (when offered) lets the plan go on.</summary>
        public string RecordProblem;
        public bool StandInNotAFile;
        /// <summary>The record-family file a set-aside renames, or null when none may be offered (unreadable, A5).</summary>
        public string SetAsideFile;
        public string SetAsideSha = "";
        /// <summary>The members the plan was made for (key, sha256; main first), so it can be made again.</summary>
        public readonly List<CatalogPackFile> Members = new List<CatalogPackFile>();
        /// <summary>Another instance held the library's lease, so nothing was recovered and nothing may run.</summary>
        public bool Busy;

        /// <summary>What an approval of this plan is bound to: the record (status, bytes, unresolved replace or marker)
        /// and every write, drop and removal with what was observed for it. A plan made again under the lease that does
        /// not match is a changed plan, which needs a new decision.</summary>
        public string Signature
        {
            get
            {
                var sb = new StringBuilder();
                sb.Append(Record.Status).Append('|').Append(Record.Sha).Append('|').Append(Record.Conflict).Append('|').Append(RecordProblem ?? "")
                  .Append('|').Append(SetAsideFile ?? "").Append('|').Append(SetAsideSha);
                foreach (TickWrite w in Writes)
                    sb.Append("\nW ").Append(w.Signature).Append('|').Append(w.Step).Append('|').Append(w.Proven).Append('|').Append(w.Ask).Append('|').Append(w.NewSha);
                foreach (string d in DropIds) sb.Append("\nD ").Append(d.ToLowerInvariant());
                foreach (TickRemoval r in Removals) sb.Append("\nR ").Append(r.File.ToLowerInvariant()).Append('|').Append(r.Sha256);
                foreach (string b in Blocked) sb.Append("\nB ").Append(b);
                // The files the operation would leave, with their reasons (Codex B's review of 80ca4d63: a note that
                // appeared in a dropped helper's folder while the question was open passed the comparison).
                foreach (CatalogLeft l in Left) sb.Append("\nL ").Append(l.Path.ToLowerInvariant()).Append('|').Append(l.Reason).Append('|').Append(l.Detail);
                return sb.ToString();
            }
        }

        public CatalogInstallRecord ValidRecord { get { return Record.Status == CatalogRecordStatus.Valid ? Record.Record : null; } }

        public List<TickWrite> Questions
        {
            get
            {
                var found = new List<TickWrite>();
                foreach (TickWrite w in Writes) if (w.Ask) found.Add(w);
                return found;
            }
        }

        /// <summary>The id the plan writes <paramref name="key"/>'s companion file under, or null. Serves the variant
        /// self-test (CatalogTickVariantSelfTest's id checks), not the product: kept so those checks read the plan rather
        /// than rebuild its id rule (N-audit-1201-F-C54).</summary>
        public string IdOf(string key)
        {
            foreach (TickWrite w in Writes)
                if (w.Name == CatalogTickInstall.FileName && string.Equals(w.Key, key, StringComparison.Ordinal)) return w.Id;
            return null;
        }

        public bool WritesId(string id)
        {
            foreach (TickWrite w in Writes) if (string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
    }

    /// <summary>The user's yes to a plan's replace questions, by each file's exact observation. Never written to the
    /// record: a retry or a restart asks again, and a file that changed since the question no longer matches it.</summary>
    internal sealed class CatalogConsent
    {
        private readonly HashSet<string> _signatures = new HashSet<string>(StringComparer.Ordinal);

        internal static readonly CatalogConsent None = new CatalogConsent();

        internal static CatalogConsent To(TickInstallPlan plan)
        {
            var consent = new CatalogConsent();
            foreach (TickWrite w in plan.Questions) consent._signatures.Add(w.Signature);
            return consent;
        }

        internal bool Covers(TickWrite write) { return _signatures.Contains(write.Signature); }
        internal int Count { get { return _signatures.Count; } }
    }

    /// <summary>What an install, update, uninstall or cancel did, and what it left.</summary>
    internal sealed class TickInstallOutcome
    {
        public bool Complete;
        public string Entry = "";
        /// <summary>A member card's uninstall routed to its main entry: the member's id.</summary>
        public string RoutedFrom;
        public bool NotCatalog;
        public bool Damaged;
        public string DamagedReason = "";
        /// <summary>A Damaged outcome whose record reads whole, damaged only by an unresolved replace (N-audit-1201-F-C36,
        /// round 4): its list says what the record proves, and its text never says the app cannot tell which files it
        /// wrote.</summary>
        public bool RecordInConflict;
        public bool Tombstone;
        public bool StillInstalled;
        /// <summary>After a removal, why the app could not check whether the companion's main file is still there (it or
        /// its folder a link, in use, or unreadable: round 6, Codex D's finding B); null when that was confirmed either
        /// way. A result with it never says "Uninstalled".</summary>
        public string InstallUnverified;
        public bool MainLeft;
        public readonly List<string> Written = new List<string>();
        public readonly List<string> Removed = new List<string>();
        public readonly List<string> RecoveryActions = new List<string>();
        public readonly List<CatalogLeft> Left = new List<CatalogLeft>();
        public readonly List<string> Shadowed = new List<string>();
        public readonly List<string> DroppedKeys = new List<string>();
        public string Refusal;
        public string Error;
        /// <summary>The record changed at the first Execute check, before it wrote any companion files.</summary>
        public bool RecordChangedBeforeWriting;
        /// <summary>A file Execute created whose row was not saved when it stopped, as "id\\name" (the row's save failed, or
        /// a fault came first): the answer says the app wrote it and could not record that, never that what was done is
        /// recorded (N-catalog-unrecorded-write-promise-01, catfix-1207). Round 5 (lead's ruling on Codex G's review of
        /// b313f8a8): it states only that fact and that the next attempt checks the library again; what that attempt asks
        /// or keeps also depends on the file's bytes and the record's sidecars, which can change before it.</summary>
        public string UnrecordedWrite;
        /// <summary>Round 2 (Codex G's review of 5a729810): the same created file when its row's save failed only after the
        /// record was certainly written with the row (a replace that kept displaced bytes, or verified after a conflict), so
        /// the row is recorded; and when whether it was written cannot be told. Each has its own sentence.</summary>
        public string RecordedWrite;
        public string UnconfirmedWrite;
        /// <summary>Round 5 (Codex G's review of b313f8a8): the same created file when the record, looked at as the operation
        /// stopped, is not the one this operation last saved, or could not be read (another program changed it). What
        /// UnrecordedWrite or ProvenWrite would have said of the record is then not known to hold; this has its own sentence,
        /// apart from UnconfirmedWrite's replace that cannot be told.</summary>
        public string ChangedRecordWrite;
        /// <summary>Round 3 (Codex G's review of c0e703ee): the same created file when a row of the saved record already
        /// proves the very bytes it wrote (a repair of a removed file) and its new row's save wrote nothing: that row stays.
        /// Round 5: the answer states that fact only, never what the next attempt keeps.</summary>
        public string ProvenWrite;
        /// <summary>A damaged record was set aside during this operation: where its copy was kept ("id\\name").</summary>
        public string SetAsideAs;
        /// <summary>A set-aside that did not happen but left the copy it made (not confirmed removed): "id\\name" as it was
        /// created. A refusal with one never says nothing was changed (Codex B's review of d489e9b7).</summary>
        public string SetAsideLeft;
        /// <summary>A set-aside that copied the record and wrote the fresh record, then could not open the entry's folder
        /// again (round 7, Codex D's review of 9c5d28bb, F1). <see cref="SetAsideAs"/> names the copy as it was created and
        /// <see cref="Refusal"/> what the app could no longer check; the answer says the fresh record was written, never
        /// that the record was not set aside.</summary>
        public bool SetAsideStopped;
        /// <summary>The record a set-aside was agreed to for read whole and was in conflict, so every answer that names the
        /// set-aside (stopped, done, not done, and Execute's error after it) says that, not "damaged" (round 8, Codex D's
        /// review of 0d823e9e; round 9, review of c9540453: only the stopped answer had it). Set on the yes, from what the
        /// question was about, and carried by Execute with <see cref="SetAsideAs"/>.</summary>
        public bool SetAsideInConflict;
        /// <summary>The third thing a set-aside can be agreed to for (N-catalog-setaside-result-subject-01, catfix-1207): with
        /// no install record, the readable stand-in the question named, as "id\\name" (catalog.pack.json, or a conflict marker
        /// alone). Set on the yes with <see cref="SetAsideInConflict"/> and carried by Execute the same way; every answer
        /// that names the set-aside then names this file, never "the damaged record".</summary>
        public string SetAsideStandIn;
        /// <summary>A marker the set-aside could not move, as "id\\name (why)".</summary>
        public string MarkerLeft;
        /// <summary>The marker was observed during the set-aside. The replan did not observe it, or Execute has run since.</summary>
        public bool MarkerLeftEarlier;
        /// <summary>A Damaged outcome whose record could not be read (in use, or another read failure), as opposed to one the
        /// app read and found damaged (round 10, Codex D's review of d937db83): its answer says the record was not read.</summary>
        public bool RecordNotRead;
        /// <summary>A Damaged outcome with no record at all (its folder could not be listed, holds a stand-in or only the
        /// record family, or another folder of its pack is the damaged one): said as what was observed, never as this entry's
        /// damaged record (round 11, cat10 R11-4).</summary>
        public bool RecordAbsent;
    }

    /// <summary>The seams of an operation. Product callers set BeforeTypeRemoved and leave the rest null; the self-test
    /// injects crashes (Fault, by step name), edits before an act (BeforeAct, with the action and "id/name"), and races
    /// after the record's or a member's last check (RecordRace, WriteRace).</summary>
    internal sealed class CatalogSeams
    {
        public Action<string> Fault;
        public Action<string, string> BeforeAct;
        public Action<string> BeforeTypeRemoved;
        public Action<string> RecordRace;
        public Action<string> WriteRace;
    }

    /// <summary>A pending unfinished entry for the pane's local card (design 2.4, amendments A5 and A6). Leftovers: a folder
    /// with no record that holds only the record family's own temporary files (N-audit-1201-F-C45, round 2).</summary>
    internal enum CatalogUnfinishedState { Pending, Damaged, SetAside, Tombstone, Leftovers }

    internal sealed class CatalogUnfinished
    {
        public string Id = "";
        public CatalogUnfinishedState State;
        public string Reason = "";
        /// <summary>What the card was built from (<see cref="CatalogTickInstall.CardToken"/>): its cancel removes nothing
        /// once the entry is no longer that (N-audit-1201-F-C36, round 2).</summary>
        public string Token = "";
        /// <summary>A SetAside card: the set-aside copies its folder holds, "id\\name", so the card says what was set aside
        /// (round 9, Codex D's review of c9540453: a conflict marker's copy alone was called a damaged record).</summary>
        public readonly List<string> Copies = new List<string>();
        /// <summary>A Damaged card whose reason is what a look at a stand-in found (it could not be read, or was gone), not
        /// damage the app read in it (round 9).</summary>
        public bool NotRead;
        /// <summary>A Damaged card whose record reads whole but is in conflict: worded as Uninstall and Cancel word it, never as
        /// damaged (round 11, cat10 R11-4 e).</summary>
        public bool InConflict;
        /// <summary>The readable stand-in observed in a folder without a canonical record.</summary>
        public string StandInName;
        public bool RecordAbsent;
        /// <summary>A Tombstone card whose entry still has its animations.xml (an uninstall kept an edited main file): the
        /// companion is still installed and has its own card, so this one must not say it was uninstalled
        /// (N-catalog-tombstone-edited-main-01, catfix-1207).</summary>
        public bool MainKept;
        /// <summary>A Tombstone card whose animations.xml could not be checked (a folder or link at its name, or a file that
        /// could not be read): why, worded as the uninstall's own result words it; null when it is absent or a plain file
        /// (round 2, Codex G's review of 5a729810: the main file's observation has three outcomes).</summary>
        public string MainUnverified;
    }

    /// <summary>
    /// The entry's record, guarded (design 1.4, amendment A3): every act is preceded, after every callback, by
    /// <see cref="Check"/>, which requires the record's bytes to be exactly what this operation last saw or wrote.
    /// </summary>
    internal sealed class RecordGuard
    {
        internal readonly string Entry;
        internal readonly string Root;
        internal CatalogFileObservation Expected;
        /// <summary>The last <see cref="Write"/> replaced the record and displaced bytes it could not account for: the write
        /// happened, and the entry is in conflict (round 11, cat10 R11-2). False when it wrote nothing, or when a replace
        /// that threw cannot show whether it wrote.</summary>
        internal bool Displaced;
        /// <summary>What the last <see cref="Write"/> left as the record, for a caller whose row rode on it
        /// (N-catalog-unrecorded-write-promise-01, catfix-1207 round 2): Unwritten when it certainly wrote nothing (the record
        /// is the one before), Committed when the record now certainly holds the bytes it wrote (saved, or replaced with
        /// the displaced bytes kept, or verified after a conflict), neither when that cannot be told.</summary>
        internal bool Unwritten;
        internal bool Committed;
        /// <summary>Round 4 (Codex G's review of b781bbcd, F-D07): the record as this operation last saved it, or as it was
        /// handed in. <see cref="Expected"/> takes what a write found there instead when the record had changed; this does
        /// not, so what an answer says of the record before a save can be checked against the record on disk after
        /// it.</summary>
        internal CatalogFileObservation Saved;

        internal RecordGuard(string entry, string root, CatalogFileObservation expected)
        {
            Entry = entry;
            Root = root;
            Expected = expected;
            Saved = expected;
        }

        internal string Path { get { return CatalogTickInstall.RecordPath(Entry, Root); } }

        /// <summary>Null when the record holds exactly the bytes this operation last saw or wrote; otherwise why not.</summary>
        internal string Check()
        {
            CatalogFileObservation now = CatalogFiles.Observe(Path);
            if (now.SameAs(Expected)) return null;
            return "the record of what the app installed changed while this was under way (" + Expected + ", now " + now + ")";
        }

        /// <summary>
        /// Write <paramref name="record"/> over the record this operation expects: created new when it expects none,
        /// otherwise replaced with the intent file written first (amendment A2). A replace that displaced other bytes
        /// than this operation's own record, or that cannot be accounted for, keeps them (record family .kept-n) and
        /// turns the intent into the durable conflict marker (A7). Null, or why the operation must stop.
        /// </summary>
        internal string Write(CatalogInstallRecord record, CatalogSeams seams, List<CatalogLeft> kept)
        {
            byte[] bytes = CatalogTickInstall.Serialize(record);
            Displaced = false;
            Unwritten = true;
            Committed = false;
            CatalogFolderOpen open = CatalogFiles.OpenFolder(Root, Entry);
            if (open.Folder == null) return Entry + " " + open.Reason;
            using (CatalogFolder folder = open.Folder)
            {
                var hooks = new CatalogWriteHooks();
                if (seams != null && seams.RecordRace != null) hooks.Race = seams.RecordRace;
                if (Expected.State == CatalogFileState.Absent)
                {
                    CatalogAct created = folder.WriteIfUnchanged(CatalogTickInstall.RecordFileName, bytes, Expected, false, hooks);
                    if (created.Result != CatalogActResult.Done)
                    {
                        Unwritten = created.Result != CatalogActResult.Conflict;
                        return "the record could not be written: " + created;
                    }
                    Unwritten = false;
                    Committed = true;
                    Expected = created.Now;
                    Saved = created.Now;
                    return null;
                }
                string intentSha = null;
                hooks.BeforeReplace = delegate (CatalogReplaceIntent intent)
                {
                    byte[] intentBytes = CatalogTickInstall.IntentBytes(intent);
                    CatalogAct wrote = folder.WriteIfUnchanged(CatalogTickInstall.IntentFileName, intentBytes,
                        new CatalogFileObservation { State = CatalogFileState.Absent }, false, null);
                    if (wrote.Result != CatalogActResult.Done) throw new IOException("the record's replace intent could not be written: " + wrote);
                    intentSha = wrote.Now.Hash;
                };
                hooks.AfterReplace = delegate (string target)
                {
                    // Round 3 (Codex G's review of c0e703ee): the replace has happened, so a throw from here on leaves a record
                    // that may hold the new bytes; a caller whose row rode on it must not hear that nothing was written.
                    Unwritten = false;
                    CatalogTickInstall.Step(seams, "replace:after:" + CatalogTickInstall.RecordFileName);
                };
                CatalogAct act = folder.WriteIfUnchanged(CatalogTickInstall.RecordFileName, bytes, Expected, true, hooks);
                if (act.Result == CatalogActResult.Done && act.Kept == null)
                {
                    Unwritten = false;
                    Committed = true;
                    Expected = act.Now;
                    Saved = act.Now;
                    if (intentSha != null) folder.RemoveIfUnchanged(CatalogTickInstall.IntentFileName, intentSha);
                    return null;
                }
                bool displaced = act.Kept != null || act.Result == CatalogActResult.Done || act.Result == CatalogActResult.Conflict;
                // The replace itself finished (Done with a kept backup, or Conflict after it): the write happened. A replace
                // that threw with a backup left is displaced too, but whether the record was written is not known.
                Displaced = act.Result == CatalogActResult.Done || act.Result == CatalogActResult.Conflict;
                if (act.Kept != null && kept != null)
                    kept.Add(new CatalogLeft { Path = Entry + "\\" + act.Kept, Reason = CatalogLeftReason.PartialWrite });
                if (intentSha != null)
                {
                    if (displaced) CatalogTickInstall.MarkConflict(folder, intentSha);
                    else folder.RemoveIfUnchanged(CatalogTickInstall.IntentFileName, intentSha);
                }
                if (act.Now != null && act.Now.State == CatalogFileState.Hashed) Expected = act.Now;
                if (!displaced) return "the record could not be written: " + act;
                Unwritten = false;
                if (!Displaced) return "the app could not confirm whether the record was replaced (" + act + "); the entry is in conflict";
                if (act.Result == CatalogActResult.Conflict && act.Now != null && act.Now.State == CatalogFileState.Hashed &&
                    string.Equals(act.Now.Hash, CompanionProvenance.HashBytes(bytes), StringComparison.OrdinalIgnoreCase))
                {
                    Committed = true;
                    return "the app verified the new record, but could not account for the earlier version (" + act + "); the entry is in conflict";
                }
                if (act.Result == CatalogActResult.Conflict)
                    return "the record was replaced, but the app could not verify the result (" + act + "); the entry is in conflict";
                Committed = true;
                return "the record was replaced and its backup was kept (" + act + "); the entry is in conflict";
            }
        }

        /// <summary>Remove the record through the handle that proved it holds this operation's own last write.</summary>
        internal string RemoveIfMine()
        {
            CatalogFolderOpen open = CatalogFiles.OpenFolder(Root, Entry);
            if (open.Folder == null) return Entry + " " + open.Reason;
            using (CatalogFolder folder = open.Folder)
            {
                CatalogAct gone = folder.RemoveIfUnchanged(CatalogTickInstall.RecordFileName, Expected.Hash);
                if (!gone.Succeeded) return "the record was not removed: " + gone;
                Expected = new CatalogFileObservation { State = CatalogFileState.Absent };
                return null;
            }
        }
    }

    /// <summary>
    /// The host half of a catalog companion (N-shipped-shimeji-tick-01, design "Proven-files removal rule for every
    /// catalog-installed companion", with amendments A1-A7): which file set this host installs for an entry, under which
    /// ids, how that install compares with the catalog, and how it is installed, updated, uninstalled or cancelled.
    ///
    /// The rule: ownership is the record's written rows, appended only after a write read back with its hash; a removal
    /// deletes only a file that still holds its row's hash, through the handle that proved it, and lists everything else
    /// with its reason. Removals never take consent. Questions remain for replacing an unproven file in place and for
    /// setting a damaged record aside, each bound to what was observed. Every method takes the library root, so
    /// --catalog-selftest drives the whole rule on a scratch library.
    /// </summary>
    internal static class CatalogTickInstall
    {
        /// <summary>The entry's record (schema 3), beside the main member's animations.xml.</summary>
        internal const string RecordFileName = "catalog.install.json";
        /// <summary>A record replace's intent, written and flushed before the replace (amendment A2).</summary>
        internal const string IntentFileName = "catalog.install.json.replacing";
        /// <summary>The durable conflict marker (amendment A7): never cleared automatically.</summary>
        internal const string ConflictFileName = "catalog.install.json.conflict";
        /// <summary>bl/c's unreleased schema-2 record: read as damaged, never as absent.</summary>
        internal const string UnreleasedRecordFileName = "catalog.pack.json";
        /// <summary>Why a folder whose record family holds the conflict marker, or bl/c's record, is damaged: one wording for
        /// the card, KindOf, the plan's set-aside question and the list of what stays (N-audit-1201-F-C45, round 4).</summary>
        internal const string ConflictProblem = "an interrupted replace left it in conflict";
        /// <summary>Why a whole record is in conflict when the one sign of it is a folder or other non-file at the intent's
        /// name: what was observed, never a replace the app did not see (N-catalog-intent-folder-conflict-01, catfix-1207). The
        /// app's writers make only files at that name.</summary>
        internal const string IntentOccupiedProblem = "a folder or other item that is not a plain file occupies the name " + IntentFileName +
            ", where the app keeps the intent of a replace";
        internal const string UnreleasedProblem = "it was written by an unreleased build";
        /// <summary>The detail of a marker stand-in listed beside a folder or other item that is not a plain file at the record's
        /// name (round 2 of the merge reconciliation, lead decision 2 on Codex F's cold review of 4e81ed86): no record stands
        /// there for it to be beside.</summary>
        internal const string MarkerBesideNotAFile = "the conflict marker's name, beside a non-file at the record's name";
        internal const string FileName = "animations.xml";
        internal const string StampFileName = CompanionProvenance.StampFileName;

        private const int MaximumRecordBytes = 1024 * 1024;

        // ---- choosing the file set ----------------------------------------------------------------------------------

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

        // ---- the record -----------------------------------------------------------------------------------------------

        internal static string RecordPath(string entryId, string libraryRoot)
        {
            return Path.Combine(CompanionProvenance.SafeLibraryDirectory(entryId, libraryRoot), RecordFileName);
        }

        private static string MemberPath(string libraryRoot, string id, string name)
        {
            return Path.Combine(CompanionProvenance.SafeLibraryDirectory(id, libraryRoot), name);
        }

        internal static bool IsSha(string value)
        {
            if (value == null || value.Length != 64) return false;
            foreach (char c in value) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }

        /// <summary>Whether <paramref name="name"/> may be a replace's backup as a record row or an intent names it: the
        /// ".&lt;file&gt;.&lt;guid&gt;.replaced" shape WriteIfUnchanged makes, judged by the very rule a held folder applies
        /// before it opens a name (CatalogFiles.IsSingleName). Checking only for '\', '/' and ':' let a damaged or
        /// hand-edited ".x&lt;y.replaced" through, and the folder then threw on it inside Reconcile, so the entry could be
        /// neither planned, uninstalled nor cancelled and its set-aside was never offered (N-audit-1201-F-C44).</summary>
        internal static bool IsBackupName(string name)
        {
            return name != null && name.StartsWith(".", StringComparison.Ordinal) && name.EndsWith(".replaced", StringComparison.Ordinal) &&
                CatalogFiles.IsSingleName(name);
        }

        /// <summary>Whether <paramref name="name"/> belongs to the record family (design 1.2): the record, its intent,
        /// conflict marker, set-aside and kept copies, its temporary and backup files, and bl/c's unreleased family.</summary>
        internal static bool IsRecordFamily(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (string family in new[] { RecordFileName, UnreleasedRecordFileName })
                if (string.Equals(name, family, StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(family + ".", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("." + family + ".", StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>
        /// The entry's record, validated WHOLE (design 1.1): schema 3 (schema 2 is damaged, "written by an unreleased
        /// build"), the entry it names, the installed set, every written row's file, folder, hash and proof, the released
        /// ids, and the operation under way with its planned ids and replace intents. Anything else is Invalid with the
        /// reason; a file that cannot be read (a folder, a link, locked) is Unreadable. Neither is ever "no record".
        /// </summary>
        internal static CatalogRecordRead ReadRecord(string entryId, string libraryRoot)
        {
            string path;
            try { path = RecordPath(entryId, libraryRoot); }
            catch (Exception ex) { return new CatalogRecordRead { Status = CatalogRecordStatus.Unreadable, Reason = ex.Message }; }
            byte[] raw;
            CatalogFileObservation seen = CatalogFiles.Read(path, MaximumRecordBytes, out raw);
            var read = new CatalogRecordRead();
            string folder = Path.GetDirectoryName(path);
            // N-catalog-oversized-standin-loop-01 (catfix-1207): its presence under the record's bound, so a marker past 1 MiB
            // is not read through to be hashed.
            byte[] markerBytes;
            read.ConflictMarkerPresent = CatalogFiles.Read(Path.Combine(folder, ConflictFileName), MaximumRecordBytes, out markerBytes).State != CatalogFileState.Absent;
            if (!read.ConflictMarkerPresent) read.IntentState = CatalogFiles.Observe(Path.Combine(folder, IntentFileName)).State;
            read.RecordNameNotAFile = seen.State == CatalogFileState.NotAFile;
            if (seen.State == CatalogFileState.Absent) { read.Status = CatalogRecordStatus.Absent; return read; }
            if (seen.State != CatalogFileState.Hashed)
            {
                read.Status = CatalogRecordStatus.Unreadable;
                read.Reason = seen.InUse ? CatalogFiles.InUseReason : seen.ToString();
                return read;
            }
            read.Sha = seen.Hash;
            string text;
            try { text = new UTF8Encoding(false, true).GetString(raw).TrimStart((char)0xFEFF); }
            catch (Exception ex) { read.Status = CatalogRecordStatus.Invalid; read.Reason = "it is not UTF-8 (" + ex.Message + ")"; return read; }
            string reason;
            CatalogInstallRecord record = Validate(text, entryId, out reason);
            if (record == null) { read.Status = CatalogRecordStatus.Invalid; read.Reason = reason; return read; }
            read.ListedReplace = record.Pending != null && record.Pending.Replacing.Count > 0;
            read.Status = CatalogRecordStatus.Valid;
            read.Record = record;
            return read;
        }

        internal static CatalogInstallRecord Validate(string text, string entryId, out string reason)
        {
            reason = null;
            JsonObject root;
            try { root = JsonNode.Parse(text) as JsonObject; }
            catch (Exception ex) { reason = "it is not JSON (" + ex.Message + ")"; return null; }
            if (root == null) { reason = "it is not a JSON object"; return null; }
            int? schema = JsonRead.IntOrNull(root["schema"]);
            if (schema == 2) { reason = "it was written by an unreleased build (schema 2)"; return null; }
            if (schema != 3) { reason = "its schema is not 3"; return null; }
            if (!string.Equals(Text(root["entry"]), entryId, StringComparison.OrdinalIgnoreCase))
            { reason = "it names entry '" + CatalogText.Echo(Text(root["entry"]), 64) + "', not '" + entryId + "'"; return null; }
            var record = new CatalogInstallRecord { Entry = entryId };

            JsonNode installedNode = root["installed"];
            if (installedNode != null)
            {
                JsonObject installed = installedNode as JsonObject;
                if (installed == null) { reason = "its installed set is not an object"; return null; }
                string variant = Text(installed["variant"]);
                if (variant != "tick" && variant != "classic") { reason = "its installed variant '" + CatalogText.Echo(variant, 16) + "' is not tick or classic"; return null; }
                string pack = Text(installed["pack"]);
                if (pack == null) { reason = "its installed set has no pack"; return null; }
                if (variant == "classic" && pack.Length > 0) { reason = "its classic install names a pack"; return null; }
                if (variant == "tick" && pack.Length == 0) { reason = "its tick install names no pack"; return null; }
                record.Installed = new CatalogInstalled { Variant = variant, Pack = pack };
                if (!ReadMembers(installed["members"], record.Installed.Members, "installed members", out reason)) return null;
                int mains = 0;
                foreach (CatalogPackFile m in record.Installed.Members) if (string.Equals(m.Id, entryId, StringComparison.OrdinalIgnoreCase)) mains++;
                if (mains != 1) { reason = "its installed members have " + mains + " rows in the main folder, not 1"; return null; }
                if (variant == "classic" && (record.Installed.Members.Count != 1 || record.Installed.Members[0].Key.Length != 0))
                { reason = "its classic install is not one member with key \"\""; return null; }
            }

            JsonNode pendingNode = root["pending"];
            if (pendingNode != null)
            {
                JsonObject pending = pendingNode as JsonObject;
                if (pending == null) { reason = "its pending operation is not an object"; return null; }
                string operation = Text(pending["operation"]);
                if (operation != "install" && operation != "update" && operation != "uninstall" && operation != "cancel")
                { reason = "its pending operation '" + CatalogText.Echo(operation, 32) + "' is not install, update, uninstall or cancel"; return null; }
                record.Pending = new CatalogPending { Operation = operation };
                if (!ReadMembers(pending["planned"], record.Pending.Planned, "planned members", out reason)) return null;
                JsonArray replacing = pending["replacing"] as JsonArray;
                if (replacing == null) { reason = "its pending replace list is missing"; return null; }
                for (int i = 0; i < replacing.Count; i++)
                {
                    JsonObject o = replacing[i] as JsonObject;
                    string where = "replace row " + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (o == null) { reason = where + " is not an object"; return null; }
                    var row = new CatalogReplacingRow
                    {
                        File = Text(o["file"]), Backup = Text(o["backup"]), OldSha256 = Text(o["oldSha256"]),
                        NewSha256 = Text(o["newSha256"]), OldProof = Text(o["oldProof"]),
                    };
                    if (!FileRule(row.File, entryId, out reason)) { reason = where + " " + reason; return null; }
                    if (!IsBackupName(row.Backup))
                    { reason = where + " has no valid backup name"; return null; }
                    if (!IsSha(row.OldSha256) || !IsSha(row.NewSha256)) { reason = where + " has no valid sha256"; return null; }
                    if (row.OldProof != "row" && row.OldProof != "approved") { reason = where + " has no valid oldProof"; return null; }
                    record.Pending.Replacing.Add(row);
                }
            }

            var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entryId };
            if (record.Installed != null) foreach (CatalogPackFile m in record.Installed.Members) allowed.Add(m.Id);
            if (record.Pending != null) foreach (CatalogPackFile p in record.Pending.Planned) allowed.Add(p.Id);

            JsonArray written = root["written"] as JsonArray;
            if (written == null) { reason = "its written list is missing"; return null; }
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < written.Count; i++)
            {
                JsonObject o = written[i] as JsonObject;
                string where = "written row " + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (o == null) { reason = where + " is not an object"; return null; }
                var row = new CatalogWrittenRow { File = Text(o["file"]), Sha256 = Text(o["sha256"]), Proof = Text(o["proof"]) };
                if (!FileRule(row.File, entryId, out reason)) { reason = where + " " + reason; return null; }
                if (!allowed.Contains(row.Id)) { reason = where + " is in a folder the record does not name"; return null; }
                if (!files.Add(row.File)) { reason = where + " repeats a file"; return null; }
                if (!IsSha(row.Sha256)) { reason = where + " has no valid sha256"; return null; }
                if (row.Proof != "write" && row.Proof != "stamp") { reason = where + " has no valid proof"; return null; }
                if (row.Proof == "stamp" && !string.Equals(row.Id, entryId, StringComparison.OrdinalIgnoreCase))
                { reason = where + " is a stamp proof outside the main folder"; return null; }
                record.Written.Add(row);
            }

            JsonArray released = root["released"] as JsonArray;
            if (released == null) { reason = "its released list is missing"; return null; }
            for (int i = 0; i < released.Count; i++)
            {
                string id = Text(released[i]);
                if (id == null || !SecureDownload.IsSafeId(id)) { reason = "released row " + (i + 1) + " is not a library id"; return null; }
                foreach (string seen in record.Released)
                    if (string.Equals(seen, id, StringComparison.OrdinalIgnoreCase)) { reason = "released row " + (i + 1) + " repeats an id"; return null; }
                record.Released.Add(id);
            }

            if (record.Installed == null && record.Pending == null)
            {
                if (record.Written.Count > 0) { reason = "it lists written files with nothing installed and nothing under way"; return null; }
                if (record.Released.Count == 0) { reason = "it records nothing"; return null; }
            }
            return record;
        }

        /// <summary>A file a row may name: "&lt;safe id&gt;/animations.xml", or "&lt;entry&gt;/catalog.sha256".</summary>
        private static bool FileRule(string file, string entryId, out string reason)
        {
            reason = null;
            int cut = file == null ? -1 : file.IndexOf('/');
            if (cut <= 0 || file.IndexOf('/', cut + 1) >= 0) { reason = "names no '<id>/<file>'"; return false; }
            string id = file.Substring(0, cut), name = file.Substring(cut + 1);
            if (!SecureDownload.IsSafeId(id)) { reason = "names an unsafe folder"; return false; }
            if (name == FileName) return true;
            if (name == StampFileName && string.Equals(id, entryId, StringComparison.OrdinalIgnoreCase)) return true;
            reason = "names '" + CatalogText.Echo(name, 32) + "', which is not a file the app writes there";
            return false;
        }

        private static string Text(JsonNode node)
        {
            JsonValue value = node as JsonValue;
            string text;
            return value != null && value.TryGetValue(out text) ? text : null;
        }

        private static bool ReadMembers(JsonNode node, List<CatalogPackFile> into, string what, out string reason)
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
                if (!ids.Add(id) || !keys.Add(key)) { reason = where + " repeats an id or a key"; return false; }
                into.Add(new CatalogPackFile { Key = key, Id = id, Sha256 = sha });
            }
            return true;
        }

        private static JsonArray MembersNode(IEnumerable<CatalogPackFile> files)
        {
            var list = new JsonArray();
            foreach (CatalogPackFile f in files)
                list.Add(new JsonObject { ["key"] = f.Key ?? "", ["id"] = f.Id ?? "", ["sha256"] = f.Sha256 ?? "" });
            return list;
        }

        /// <summary>The record's bytes: one canonical form, released ids sorted, so an unchanged record serializes to the
        /// same bytes and a tombstone that does not change is never rewritten.</summary>
        internal static byte[] Serialize(CatalogInstallRecord record)
        {
            var root = new JsonObject { ["schema"] = 3, ["entry"] = record.Entry };
            if (record.Installed == null) root["installed"] = null;
            else
                root["installed"] = new JsonObject
                {
                    ["variant"] = record.Installed.Variant,
                    ["pack"] = record.Installed.Pack ?? "",
                    ["members"] = MembersNode(record.Installed.Members),
                };
            var written = new JsonArray();
            foreach (CatalogWrittenRow w in record.Written)
                written.Add(new JsonObject { ["file"] = w.File, ["sha256"] = w.Sha256, ["proof"] = w.Proof });
            root["written"] = written;
            var released = new List<string>(record.Released);
            released.Sort(StringComparer.OrdinalIgnoreCase);
            var releasedNode = new JsonArray();
            foreach (string id in released) releasedNode.Add(id);
            root["released"] = releasedNode;
            if (record.Pending == null) root["pending"] = null;
            else
            {
                var replacing = new JsonArray();
                foreach (CatalogReplacingRow r in record.Pending.Replacing)
                    replacing.Add(new JsonObject
                    {
                        ["file"] = r.File, ["backup"] = r.Backup, ["oldSha256"] = r.OldSha256, ["newSha256"] = r.NewSha256, ["oldProof"] = r.OldProof,
                    });
                root["pending"] = new JsonObject
                {
                    ["operation"] = record.Pending.Operation,
                    ["planned"] = MembersNode(record.Pending.Planned),
                    ["replacing"] = replacing,
                };
            }
            return new UTF8Encoding(false).GetBytes(root.ToJsonString());
        }

        internal static byte[] IntentBytes(CatalogReplaceIntent intent)
        {
            var o = new JsonObject
            {
                ["backup"] = intent.Backup,
                ["oldSha256"] = intent.Expected == null ? "" : intent.Expected.Hash,
                ["newSha256"] = intent.NewSha,
            };
            return new UTF8Encoding(false).GetBytes(o.ToJsonString());
        }

        /// <summary>Turn the record's intent file into the durable conflict marker, through the handle that proved it. Returns the new name only after the rename succeeds.</summary>
        internal static string MarkConflict(CatalogFolder folder, string intentSha)
        {
            for (int n = 1; n <= CatalogFiles.MaximumKept; n++)
            {
                string target = n == 1 ? ConflictFileName : ConflictFileName + "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
                CatalogAct renamed = folder.RenameIfUnchanged(IntentFileName, intentSha, target);
                if (renamed.Result == CatalogActResult.Done) return target;
                if (renamed.Result != CatalogActResult.Exists) break;
            }
            return null;
        }

        // ---- what proves what (design 1.2) ------------------------------------------------------------------------------

        /// <summary>The hash a written row proves the app wrote to <paramref name="file"/> ("id/name"), or null. Only the
        /// written rows: a planned id proves nothing (hardening H5).</summary>
        internal static string ProvenSha(CatalogInstallRecord record, string file)
        {
            if (record == null) return null;
            foreach (CatalogWrittenRow row in record.Written)
                if (string.Equals(row.File, file, StringComparison.OrdinalIgnoreCase)) return row.Sha256;
            return null;
        }

        /// <summary>A record holding only <paramref name="rows"/>, so the legacy stamp pair is looked up by the same
        /// <see cref="ProvenSha(CatalogInstallRecord, string)"/> as a record's rows.</summary>
        private static CatalogInstallRecord ProofOf(string entryId, List<CatalogWrittenRow> rows)
        {
            var proof = new CatalogInstallRecord { Entry = entryId };
            foreach (CatalogWrittenRow r in rows) proof.Written.Add(r);
            return proof;
        }

        /// <summary>
        /// The pre-record proof of a catalog install (design 1.2, amendment A4): the pair {animations.xml, catalog.sha256}
        /// of the entry's folder, when the stamp is exactly 64 lowercase hex characters equal to the current
        /// animations.xml's hash and the folder holds no record-family file. This proves the pair's CONTENT equals what a
        /// catalog install wrote, not that the app wrote it (a hand copy of a catalog folder carries its stamp): the
        /// accepted evidence. Empty otherwise.
        /// </summary>
        internal static List<CatalogWrittenRow> LegacyRecord(string entryId, string libraryRoot)
        {
            var rows = new List<CatalogWrittenRow>();
            List<string> family = FamilyNames(libraryRoot, entryId);
            if (family == null || family.Count > 0) return rows;
            byte[] stamp;
            CatalogFileObservation stampSeen = CatalogFiles.Read(MemberPath(libraryRoot, entryId, StampFileName), 4096, out stamp);
            if (stampSeen.State != CatalogFileState.Hashed || stamp == null || stamp.Length != 64) return rows;
            string text = Encoding.ASCII.GetString(stamp);
            if (!IsSha(text)) return rows;
            CatalogFileObservation main = CatalogFiles.Observe(MemberPath(libraryRoot, entryId, FileName));
            if (main.State != CatalogFileState.Hashed || !string.Equals(main.Hash, text, StringComparison.Ordinal)) return rows;
            rows.Add(new CatalogWrittenRow { File = entryId + "/" + FileName, Sha256 = main.Hash, Proof = "stamp" });
            rows.Add(new CatalogWrittenRow { File = entryId + "/" + StampFileName, Sha256 = stampSeen.Hash, Proof = "stamp" });
            return rows;
        }

        /// <summary>The record-family names directly in the folder <paramref name="id"/>; empty when the folder is not
        /// there; null when it cannot be listed.</summary>
        internal static List<string> FamilyNames(string libraryRoot, string id)
        {
            return FamilyNames(libraryRoot, id, null);
        }

        /// <summary><see cref="FamilyNames(string, string)"/>, with <paramref name="files"/> (when given) receiving the
        /// names among them that are plain files: not a folder, not a link, nothing the listing could not read. Only a
        /// plain file is a record the app set aside (N-audit-1201-F-C45, round 5: an empty folder of that name made the
        /// card say the app set a record aside).</summary>
        internal static List<string> FamilyNames(string libraryRoot, string id, HashSet<string> files)
        {
            string unlisted;
            return FamilyNames(libraryRoot, id, files, out unlisted);
        }

        /// <summary><see cref="FamilyNames(string, string, HashSet{string})"/>, with <paramref name="unlisted"/> the listing's
        /// reason when the folder could not be listed (null returned), null otherwise (round 11 closing fix, F2: a failed
        /// listing is said as that, never as record files that were found).</summary>
        internal static List<string> FamilyNames(string libraryRoot, string id, HashSet<string> files, out string unlisted)
        {
            unlisted = null;
            var names = new List<string>();
            foreach (CatalogListed listed in CatalogFiles.ListFolder(libraryRoot, id))
            {
                if (listed.Reason.Length > 0 && string.Equals(listed.Path, id, StringComparison.OrdinalIgnoreCase)) { unlisted = listed.Reason; return null; }
                string rest = listed.Path.Length > id.Length + 1 ? listed.Path.Substring(id.Length + 1) : "";
                // A folder that holds something is listed by what is in it (CatalogFiles.ListFolder), so its own name is the
                // first part of those paths. That name occupies the family's name as an empty folder's does, and counts the
                // same, once (Codex D's review of 5f9d620a, Q3: only an empty folder of a stand-in's name blocked).
                int cut = rest.IndexOf('\\');
                if (cut >= 0)
                {
                    string top = rest.Substring(0, cut);
                    if (IsRecordFamily(top) && !names.Exists(n => string.Equals(n, top, StringComparison.OrdinalIgnoreCase))) names.Add(top);
                    continue;
                }
                if (!IsRecordFamily(rest)) continue;
                names.Add(rest);
                if (files != null && !listed.Folder && listed.Reason.Length == 0) files.Add(rest);
            }
            return names;
        }

        // ---- what a folder is (design 2.1, amendment A1) --------------------------------------------------------------

        private static List<string> LibraryIds(string libraryRoot)
        {
            var ids = new List<string>();
            if (string.IsNullOrEmpty(libraryRoot)) return ids;
            try
            {
                foreach (string directory in Directory.EnumerateDirectories(libraryRoot))
                {
                    string id = Path.GetFileName(directory);
                    if (SecureDownload.IsSafeId(id)) ids.Add(id);
                }
            }
            catch (Exception) { }
            ids.Sort(StringComparer.OrdinalIgnoreCase);
            return ids;
        }

        /// <summary>
        /// What the library folder <paramref name="id"/> is (design 2.1 with amendment A1). Its own record: Valid is
        /// Recorded (a tombstone too), unless an unresolved replace or the conflict marker sits beside it (Damaged);
        /// Invalid or Unreadable is Damaged; record-family leftovers without a record (bl/c's schema-2 file included) are
        /// Damaged. Then the whole library: a folder another entry's valid record names (installed, planned, written or
        /// released) is a Member of that entry; a folder of a pack whose other folders hold a damaged record family is
        /// Damaged (an orphan). Then the stamp: present is Legacy, unreadable is Damaged. Only what none of that touches is
        /// NotCatalog: Studio's and hand-placed pets, which keep master's Uninstall.
        /// </summary>
        internal static CatalogEntryKind KindOf(string id, string libraryRoot)
        {
            if (!SecureDownload.IsSafeId(id) || string.IsNullOrEmpty(libraryRoot))
                return new CatalogEntryKind { Kind = CatalogKind.NotCatalog, Entry = id ?? "" };
            return KindOfRead(id, libraryRoot, ReadRecord(id, libraryRoot));
        }

        /// <summary>Classify an uninstall selection without opening children through a link. The initial probe also
        /// admits ordinary catalog folders that support shared reads but cannot supply a persistent file id.</summary>
        internal static CatalogEntryKind KindOfRemovalEntry(string id, string libraryRoot, out string refusal)
        {
            return KindOfRemovalEntry(id, libraryRoot, CatalogFolderAccess.ProbeRemoval, out refusal, out _);
        }

        internal static CatalogEntryKind KindOfRemovalEntry(string id, string libraryRoot, CatalogFolderAccess access,
            out string refusal, out string classifiedIdentity)
        {
            refusal = null;
            classifiedIdentity = null;
            CatalogFolderOpen opened = CatalogFiles.OpenFolder(libraryRoot, id, access);
            using (CatalogFolder entry = opened.Folder)
            {
                if (entry == null && (opened.Result != CatalogActResult.AlreadyAbsent || access != CatalogFolderAccess.ProbeRemoval))
                {
                    refusal = opened.Reason;
                    return null;
                }
                string root = libraryRoot;
                if (entry != null)
                {
                    classifiedIdentity = entry.Identity;
                    root = Path.GetDirectoryName(entry.FinalPath);
                    if (!entry.IsDirectoryLink) return KindOf(id, root);
                }
                // An absent member can still be named in its pack's record. A link can only be claimed by
                // another entry; looking for a record or pack header inside the link would inspect its target.
                string owner;
                try { owner = OtherRemovalRecord(id, root, out refusal); }
                catch (DirectoryNotFoundException) when (entry == null) { owner = null; }
                if (owner != null)
                {
                    if (entry == null) return new CatalogEntryKind { Kind = CatalogKind.Member, Entry = owner };
                    refusal = "this link belongs to the catalog entry " + owner + ". Review that entry in Companions";
                    return null;
                }
                if (refusal != null) return null;
                return new CatalogEntryKind { Kind = CatalogKind.NotCatalog, Entry = id };
            }
        }

        private static string OtherRemovalRecord(string id, string root, out string refusal)
        {
            refusal = null;
            foreach (string sibling in Directory.EnumerateDirectories(root))
            {
                string other = Path.GetFileName(sibling);
                if (!SecureDownload.IsSafeId(other) || string.Equals(other, id, StringComparison.OrdinalIgnoreCase)) continue;
                CatalogFolderOpen held = CatalogFiles.OpenFolder(root, other);
                using (held.Folder)
                {
                    if (held.Folder == null)
                    {
                        if (refusal == null && held.Result != CatalogActResult.NotAFile && held.Result != CatalogActResult.AlreadyAbsent)
                            refusal = SiblingCheckRefusal(id, other, held.Reason);
                        continue;
                    }
                    CatalogRecordRead read = ReadRecord(other, root);
                    if (RecordNamesFolder(read, id))
                    {
                        refusal = null;
                        return other;
                    }
                    if (refusal == null && read.Status == CatalogRecordStatus.Unreadable)
                        refusal = SiblingCheckRefusal(id, other, "the catalog record for " + other + " could not be read");
                }
            }
            return null;
        }

        /// <summary>
        /// A removal refused because another library entry could not be checked (N-pane-uninstall-sibling-refusal-context-01).
        /// The bare reason named only the other entry's read or sharing error, so a refusal for "catalog-neighbor is in use"
        /// read as if the user had picked catalog-neighbor. This names the companion being removed, the entry whose
        /// ownership of it was being checked and why the app checks, then gives the observed reason.
        /// </summary>
        internal static string SiblingCheckRefusal(string id, string sibling, string reason)
        {
            return "before removing " + id + ", the app checks whether another catalog entry owns it, and it could not check " +
                sibling + ": " + reason;
        }

        private static bool RecordNamesFolder(CatalogRecordRead read, string id)
        {
            return read.Status == CatalogRecordStatus.Valid &&
                read.Record.NamedIds().Exists(named => string.Equals(named, id, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary><see cref="KindOf"/> from a read of the folder's own record the caller already made, so what it
        /// decides and what the caller says of that record come from ONE read (N-audit-1201-F-C36, round 5: the removal
        /// survey and Show what stays each read the record again, and a record that changed in between gave a heading and
        /// a list from two different records). The id is a safe id under a library root.</summary>
        internal static CatalogEntryKind KindOfRead(string id, string libraryRoot, CatalogRecordRead own)
        {
            if (own.Status == CatalogRecordStatus.Valid)
            {
                // One wording for the conflict, the card's (N-audit-1201-F-C45, round 4: KindOf said "an interrupted replace
                // of its files is unresolved" of the state its card called "an interrupted replace left it in conflict").
                if (own.Conflict)
                    return new CatalogEntryKind { Kind = CatalogKind.Damaged, Entry = id, Reason = ConflictReason(own) };
                return new CatalogEntryKind { Kind = CatalogKind.Recorded, Entry = id };
            }
            if (own.Damaged) return new CatalogEntryKind { Kind = CatalogKind.Damaged, Entry = id, Reason = own.Reason };
            var familyFiles = new HashSet<string>(StringComparer.Ordinal);
            List<string> family = FamilyNames(libraryRoot, id, familyFiles);
            if (family == null)
                return new CatalogEntryKind { Kind = CatalogKind.Damaged, Entry = id, Reason = "its folder could not be listed" };
            // bl/c's record or the conflict marker, by the names the app reads them by; any other name of the family is
            // no writer's evidence of either (N-audit-1201-F-C45, round 4), and the folder is damaged by what it holds.
            // Round 7: worded by what holds the name, a plain file or not. Round 8: and a plain file that cannot be read now
            // by that read failure.
            foreach (string name in family)
                if (IsRecordStandIn(name))
                {
                    CatalogFileObservation seen = StandInSeen(libraryRoot, id, name, familyFiles);
                    return new CatalogEntryKind { Kind = CatalogKind.Damaged, Entry = id,
                        Reason = StandInProblem(name, familyFiles.Contains(name), seen),
                        ReadableStandIn = seen != null && seen.State == CatalogFileState.Hashed ? name : null };
                }
            if (family.Count > 0)
                return new CatalogEntryKind { Kind = CatalogKind.Damaged, Entry = id, Reason = "its folder holds " + string.Join(", ", family.ToArray()) + " and no record" };

            List<string> library = LibraryIds(libraryRoot);
            foreach (string other in library)
            {
                if (string.Equals(other, id, StringComparison.OrdinalIgnoreCase)) continue;
                CatalogRecordRead read = ReadRecord(other, libraryRoot);
                if (RecordNamesFolder(read, id))
                    return new CatalogEntryKind { Kind = CatalogKind.Member, Entry = other };
            }

            PackHeaderFacts facts = CompanionCatalog.ReadPackFacts(MemberPath(libraryRoot, id, FileName));
            if (facts != null && !string.IsNullOrEmpty(facts.PackId))
                foreach (string other in library)
                {
                    if (string.Equals(other, id, StringComparison.OrdinalIgnoreCase)) continue;
                    string otherUnlisted;
                    var otherFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    List<string> otherFamily = FamilyNames(libraryRoot, other, otherFiles, out otherUnlisted);
                    if (otherFamily != null && otherFamily.Count == 0) continue;
                    CatalogRecordRead otherRead = ReadRecord(other, libraryRoot);
                    if (otherRead.Status == CatalogRecordStatus.Valid) continue;
                    PackHeaderFacts otherFacts = CompanionCatalog.ReadPackFacts(MemberPath(libraryRoot, other, FileName));
                    if (otherFacts == null || !string.Equals(otherFacts.PackId, facts.PackId, StringComparison.Ordinal)) continue;
                    // Round 11 (cat10 R11-4 a): that folder's record as it was read: damaged only when it was read and found so.
                    // Closing fix (lead row 507, F2): a folder whose listing failed is said as that, with the listing's reason;
                    // record files are said only when the listing found them.
                    return new CatalogEntryKind { Kind = CatalogKind.Damaged, Entry = id, Reason = "another folder of its pack, " + other + ", " +
                        (otherRead.Status == CatalogRecordStatus.Invalid ? "holds a damaged record"
                        : otherRead.Status == CatalogRecordStatus.Unreadable ? "holds a record the app could not read (" + otherRead.Reason + ")"
                        : otherFamily == null ? "could not be listed (" + otherUnlisted + ")"
                        : otherFiles.Count == 0 ? "has entries at the app's record names but no record file"
                              : "holds the app's record files but no record") };
                }

            CatalogFileObservation stamp = CatalogFiles.Observe(MemberPath(libraryRoot, id, StampFileName));
            if (stamp.State == CatalogFileState.Absent) return new CatalogEntryKind { Kind = CatalogKind.NotCatalog, Entry = id };
            if (stamp.State == CatalogFileState.Hashed) return new CatalogEntryKind { Kind = CatalogKind.Legacy, Entry = id };
            return new CatalogEntryKind { Kind = CatalogKind.Damaged, Entry = id, Reason = "its catalog stamp " + stamp };
        }

        // ---- the library lease (design 1.4; Codex B's round-two review) ---------------------------------------------------

        /// <summary>How long an operation waits for the lease before it says another instance is busy.</summary>
        internal const int LeaseMilliseconds = 250;

        /// <summary>What an operation says when another instance of the app holds the library's lease: the reason only. Round
        /// 10 (Codex D's review of d937db83, R9-1): never "so nothing was changed", which a download after a set-aside and
        /// planning's own recovery writes in the same action make false; each answer's opening says the boundary that holds.</summary>
        internal const string BusyText = "another instance of the app is changing your companion library; try again in a moment";

        /// <summary>
        /// The ONE cross-process lease of a companion library (CrossSessionLock: a current-user Global mutex and a file
        /// lease at "&lt;library&gt;.locks\library.lock", outside the library). Every operation that changes a catalog
        /// install holds it from its first look at the files to its last change: recovery and planning
        /// (<see cref="PlanInstall"/> with reconcile), a set-aside, <see cref="Execute"/>, each phase of an uninstall or a
        /// cancel, and the plain-folder delete. It is LIBRARY-wide, not per entry, because what a folder is (KindOf) is
        /// decided across the library: a helper's owner is not known until the records are read. It is never held across
        /// a modal question; whatever was decided outside it is checked again under it before anything changes. Not
        /// reentrant: the file lease refuses a second hold in the same process, so a nested acquisition reads as busy.
        /// Null when another process or thread holds it past <paramref name="timeoutMilliseconds"/>.
        /// </summary>
        internal static IDisposable AcquireLease(string libraryRoot, int timeoutMilliseconds)
        {
            if (string.IsNullOrEmpty(libraryRoot)) return null;
            string root;
            try { root = Path.GetFullPath(libraryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch (Exception) { return null; }
            string lockData = root + ".locks" + Path.DirectorySeparatorChar + "library";
            return DesktopAICompanion.ModuleKit.CrossSessionLock.TryAcquire(
                DesktopAICompanion.ModuleKit.CrossSessionLock.BuildGlobalMutexName("catalog-library", root), lockData, timeoutMilliseconds);
        }

        internal static IDisposable AcquireLease(string libraryRoot)
        {
            return AcquireLease(libraryRoot, LeaseMilliseconds);
        }

        /// <summary>Self-test only, null in the product: called between a set-aside's checks under the lease and SetAside's
        /// own read of the bytes, so a leg can change the record there (another program's write; the app's own instances
        /// wait for the lease) and show that SetAside's handle-bound check alone refuses it.</summary>
        internal static Action<string> SetAsideRaceSeam;

        /// <summary>Self-test only, null in the product: called inside SetAside while the damage evidence (intent, conflict
        /// marker) is held still and has been read once more, immediately before the record is replaced.</summary>
        internal static Action<string> SetAsideHeldSeam;

        /// <summary>Self-test only, null in the product: called after the record is replaced and the evidence let go,
        /// immediately before a selected unreleased-build record is removed.</summary>
        internal static Action<string> SetAsideRetireSeam;

        /// <summary>Self-test only, null in the product: called inside SetAside once the damaged bytes are copied aside,
        /// before the damage is held still and read once more.</summary>
        internal static Action<string> SetAsideCopiedSeam;

        /// <summary>Self-test only, null in the product: called inside SetAside once the fresh record is written and the
        /// evidence let go, before the entry's folder is opened again (round 7, F1).</summary>
        internal static Action<string> SetAsideWrittenSeam;

        /// <summary>Self-test only, null in the product: the seams Ask's set-aside writes its fresh record with (its RecordRace
        /// runs at the replace itself; round 11, cat10 R11-2).</summary>
        internal static CatalogSeams SetAsideSeams;

        /// <summary>Self-test only: a FRESH engine, as after a restart (amendments A2, A6, A7). The engine keeps no state
        /// in memory between operations (the lease replaced round two's in-process busy set), so there is nothing to drop;
        /// the call marks the legs that mean a restart.</summary>
        internal static void ResetForSelfTest()
        {
            KeptListedSeam = null;
            UnfinishedLookSeam = null;
            CatalogFiles.PayloadReadSeam = null;
            CatalogFiles.OpenSeam = null;
        }

        internal static void Step(CatalogSeams seams, string step)
        {
            if (seams != null && seams.Fault != null) seams.Fault(step);
        }

        private static void BeforeAct(CatalogSeams seams, string action, string file)
        {
            if (seams != null && seams.BeforeAct != null) seams.BeforeAct(action, file);
        }

        private static void BeforeTypeRemoved(CatalogSeams seams, string id)
        {
            if (seams != null && seams.BeforeTypeRemoved != null) { try { seams.BeforeTypeRemoved(id); } catch (Exception) { } }
        }

        // ---- reconciliation (amendments A2, A7) -----------------------------------------------------------------------

        /// <summary>
        /// Settle what a crash in a replace left, before anything destructive runs for the entry. The record's own intent:
        /// the clean case (the record is the intended new bytes AND the backup the expected old ones, the record this
        /// operation read) removes the backup and the intent; the settled case (the record is the intended new bytes, the
        /// backup already gone and no kept copy of a record in the folder: a finished write stopped before its intent went,
        /// N-audit-1201-F-C35) removes only the intent; ANY other combination keeps the displaced bytes
        /// (catalog.install.json.kept-n) and turns the intent into the durable conflict marker. A member's replacing row:
        /// only a "row" backup equal to the expected old bytes, with the canonical the intended new bytes, is removed; an
        /// "approved" backup is the user's and is kept; on a mismatch the backup is kept and the written row for that file
        /// is DROPPED in the same record write. Returns null, or why it could not finish.
        /// </summary>
        internal static string Reconcile(string entryId, string libraryRoot, CatalogSeams seams, List<CatalogLeft> kept,
            List<string> recoveryActions = null)
        {
            CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, entryId);
            if (open.Result == CatalogActResult.AlreadyAbsent) return null;
            if (open.Folder == null) return entryId + " " + open.Reason;
            using (CatalogFolder folder = open.Folder)
            {
                byte[] intentBytes;
                CatalogFileObservation intentSeen = folder.Read(IntentFileName, 64 * 1024, out intentBytes);
                if (intentSeen.State == CatalogFileState.Hashed)
                {
                    string backup = null, oldSha = null, newSha = null;
                    try
                    {
                        JsonObject o = JsonNode.Parse(new UTF8Encoding(false).GetString(intentBytes)) as JsonObject;
                        if (o != null) { backup = Text(o["backup"]); oldSha = Text(o["oldSha256"]); newSha = Text(o["newSha256"]); }
                    }
                    catch (Exception) { }
                    bool named = IsBackupName(backup);
                    CatalogFileObservation canonical = folder.Observe(RecordFileName);
                    CatalogFileObservation backupSeen = named ? folder.Observe(backup) : new CatalogFileObservation { State = CatalogFileState.Absent };
                    bool written = named && canonical.State == CatalogFileState.Hashed && canonical.Hash == newSha;
                    bool clean = written && backupSeen.State == CatalogFileState.Hashed && backupSeen.Hash == oldSha;
                    // A replace that FINISHED and was stopped before its intent went (N-audit-1201-F-C35): the record holds
                    // the intent's new bytes and the backup is gone, because settling a verified replace of the app's own
                    // record removes its backup first (CatalogFolder.SettleBackup) and only then is the intent removed
                    // (RecordGuard.Write, and the clean case just below). Nothing is left to settle but the intent. A kept
                    // copy of a record in the folder rules this reading out: a replace that displaced another writer's
                    // record renames it to catalog.install.json.kept-n BEFORE its intent becomes the conflict marker, and a
                    // stop between the two looks the same apart from that copy, so then the conflict stands, as before.
                    bool settled = written && backupSeen.State == CatalogFileState.Absent && !HoldsKeptRecord(libraryRoot, entryId);
                    // Before File.Replace the old bytes remain, the new bytes differ, and there is no backup or active conflict marker.
                    // Kept files and numbered markers from earlier writes can survive an accepted set-aside.
                    bool notReplaced = named && IsWriterRecordFile(backup) && IsSha(newSha) && canonical.State == CatalogFileState.Hashed &&
                        canonical.Hash == oldSha && oldSha != newSha && backupSeen.State == CatalogFileState.Absent &&
                        folder.Observe(ConflictFileName).State == CatalogFileState.Absent;
                    if (clean || settled || notReplaced)
                    {
                        if (clean)
                        {
                            CatalogAct gone = folder.RemoveIfUnchanged(backup, oldSha);
                            if (!gone.Succeeded) return "the record's earlier copy could not be removed: " + gone;
                            if (gone.Result == CatalogActResult.Done) RecordRecoveryRemoval(recoveryActions, entryId, backup);
                        }
                        // Said, never ignored: an intent left behind reads as an unresolved replace (KindOf Damaged), and a
                        // plan would then offer a set-aside of a record that is fine. Stopped here, the next attempt
                        // settles it.
                        CatalogAct intentGone = folder.RemoveIfUnchanged(IntentFileName, intentSeen.Hash);
                        if (!intentGone.Succeeded) return "the record's replace intent could not be removed: " + intentGone;
                        if (intentGone.Result == CatalogActResult.Done) RecordRecoveryRemoval(recoveryActions, entryId, IntentFileName);
                    }
                    else
                    {
                        if (backupSeen.State == CatalogFileState.Hashed)
                        {
                            CatalogDisplaced d = folder.KeepAs(backup, RecordFileName, backupSeen.Hash);
                            if (d.Name != null && d.Name != backup && !d.Unresolved)
                                RecordRecoveryRename(recoveryActions, entryId, backup, d.Name);
                            if (d.Name != null && kept != null)
                                kept.Add(new CatalogLeft { Path = entryId + "\\" + d.Name, Reason = CatalogLeftReason.PartialWrite });
                        }
                        string marker = MarkConflict(folder, intentSeen.Hash);
                        if (marker != null) RecordRecoveryRename(recoveryActions, entryId, IntentFileName, marker);
                        return null;
                    }
                }
                else if (intentSeen.State != CatalogFileState.Absent)
                    return IntentFileName + " " + intentSeen;
            }

            CatalogRecordRead read = ReadRecord(entryId, libraryRoot);
            if (read.Status != CatalogRecordStatus.Valid || read.Record.Pending == null || read.Record.Pending.Replacing.Count == 0) return null;
            CatalogInstallRecord record = read.Record.Clone();
            var guard = new RecordGuard(entryId, libraryRoot, read.Observation);
            foreach (CatalogReplacingRow row in new List<CatalogReplacingRow>(record.Pending.Replacing))
            {
                string id = row.File.Substring(0, row.File.IndexOf('/')), name = row.File.Substring(row.File.IndexOf('/') + 1);
                CatalogFolderOpen member = CatalogFiles.OpenFolder(libraryRoot, id);
                if (member.Folder == null)
                {
                    if (member.Result != CatalogActResult.AlreadyAbsent) return id + " " + member.Reason;
                    record.Written.RemoveAll(w => string.Equals(w.File, row.File, StringComparison.OrdinalIgnoreCase));
                    record.Pending.Replacing.Remove(row);
                    continue;
                }
                using (CatalogFolder folder = member.Folder)
                {
                    CatalogFileObservation canonical = folder.Observe(name);
                    CatalogFileObservation backupSeen = folder.Observe(row.Backup);
                    bool match = canonical.State == CatalogFileState.Hashed && canonical.Hash == row.NewSha256 &&
                        backupSeen.State == CatalogFileState.Hashed && backupSeen.Hash == row.OldSha256;
                    if (match && row.OldProof == "row")
                    {
                        CatalogAct gone = folder.RemoveIfUnchanged(row.Backup, row.OldSha256);
                        if (!gone.Succeeded) return id + "\\" + row.Backup + ": " + gone;
                        if (gone.Result == CatalogActResult.Done) RecordRecoveryRemoval(recoveryActions, id, row.Backup);
                    }
                    else
                    {
                        if (backupSeen.State == CatalogFileState.Hashed)
                        {
                            CatalogDisplaced d = folder.KeepAs(row.Backup, name, backupSeen.Hash);
                            if (d.Unresolved || d.Missing) return id + "\\" + row.Backup + ": " + d.Describe();
                            if (d.Name != null && d.Name != row.Backup) RecordRecoveryRename(recoveryActions, id, row.Backup, d.Name);
                            if (kept != null) kept.Add(new CatalogLeft { Path = id + "\\" + d.Name, Reason = CatalogLeftReason.YourCopy });
                        }
                        else if (backupSeen.State != CatalogFileState.Absent) return id + "\\" + row.Backup + " " + backupSeen;
                        if (!match) record.Written.RemoveAll(w => string.Equals(w.File, row.File, StringComparison.OrdinalIgnoreCase));
                    }
                }
                record.Pending.Replacing.Remove(row);
            }
            return guard.Write(record, seams, kept);
        }

        // Completed filesystem actions, in order. A missing backup or an unsuccessful rename is not a change.
        // This history belongs to the operation that recovered the files, not to the record or the approval signature.
        private static void RecordRecoveryRemoval(List<string> actions, string id, string file)
        {
            if (actions != null) actions.Add("Recovery removed " + id + "\\" + file + ".");
        }

        private static void RecordRecoveryRename(List<string> actions, string id, string from, string to)
        {
            if (actions != null) actions.Add("Recovery renamed " + id + "\\" + from + " to " + id + "\\" + to + ".");
        }

        /// <summary>Whether the entry's folder holds a kept copy of a record (catalog.install.json.kept-n), the trace a
        /// displacing record replace leaves before its conflict marker, or cannot be listed (then the answer is yes, so
        /// nothing is settled on a folder that could not be seen whole).</summary>
        private static bool HoldsKeptRecord(string libraryRoot, string entryId)
        {
            List<string> family = FamilyNames(libraryRoot, entryId);
            if (family == null) return true;
            foreach (string name in family)
                if (IsKeptCopyOf(name, RecordFileName)) return true;
            return false;
        }

        /// <summary>Whether <paramref name="name"/> is exactly <paramref name="stem"/> followed by a number from
        /// <paramref name="first"/> to <see cref="CatalogFiles.MaximumKept"/> in the decimal spelling the writers use
        /// (invariant, no sign, no leading zero): the bounded ordinals of the record family's writers (N-audit-1201-F-C45,
        /// round 4: "-02", "-0", "-1000" and anything after the number are no writer's).</summary>
        private static bool IsNumbered(string name, string stem, int first)
        {
            if (name == null || name.Length <= stem.Length || !name.StartsWith(stem, StringComparison.Ordinal)) return false;
            string digits = name.Substring(stem.Length);
            int n;
            return int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out n) &&
                n >= first && n <= CatalogFiles.MaximumKept &&
                string.Equals(digits, n.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        /// <summary>Whether <paramref name="name"/> is a copy CatalogFolder.KeepAs keeps of <paramref name="kept"/>:
        /// "&lt;kept&gt;.kept-1" to "-999", spelled as KeepAs writes it (N-audit-1201-F-C45, round 4: a name with another
        /// number or more after it, "catalog.install.json.kept-xyz.kept-0", is no kept copy).</summary>
        private static bool IsKeptCopyOf(string name, string kept)
        {
            return IsNumbered(name, kept + ".kept-", 1);
        }

        /// <summary>Whether <paramref name="name"/> is a conflict marker MarkConflict made: the marker itself, which the app
        /// reads by its path, so in any spelling the file system answers to, or a numbered one ("-2" to "-999") as
        /// MarkConflict writes it when the first is taken (N-audit-1201-F-C45, round 4).</summary>
        internal static bool IsConflictMarker(string name)
        {
            return string.Equals(name, ConflictFileName, StringComparison.OrdinalIgnoreCase) || IsNumbered(name, ConflictFileName + "-", 2);
        }

        /// <summary>Whether <paramref name="name"/> is a file a folder with no record of its own is damaged by, the app
        /// reading it by its path (so in any spelling): bl/c's record or the conflict marker. Nothing else of either name is
        /// (N-audit-1201-F-C45, round 4: "catalog.pack.json.notes" was put down to an unreleased build).</summary>
        private static bool IsRecordStandIn(string name)
        {
            return string.Equals(name, UnreleasedRecordFileName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, ConflictFileName, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The damage a stand-in for the record (<see cref="IsRecordStandIn"/>) means, matched as it is read.</summary>
        private static string StandInProblem(string name)
        {
            return string.Equals(name, ConflictFileName, StringComparison.OrdinalIgnoreCase) ? ConflictProblem : UnreleasedProblem;
        }

        /// <summary><see cref="StandInProblem(string)"/> of a plain file; of anything else at that name (a folder, empty or
        /// not, a link, or an item the listing could not read) that it occupies the name, never the provenance of the file
        /// the app reads by it (round 7, Codex D's review of 9c5d28bb: a folder at catalog.pack.json "was written by an
        /// unreleased build").</summary>
        private static string StandInProblem(string name, bool plainFile)
        {
            if (plainFile) return StandInProblem(name);
            return "a folder or other item that is not a plain file occupies the name " + name + ", which the app keeps for " +
                (string.Equals(name, ConflictFileName, StringComparison.OrdinalIgnoreCase) ? "the conflict marker" : "an unreleased build's record");
        }

        /// <summary>As <see cref="StandInProblem(string, bool)"/>, and of a plain file whose contents could not be read
        /// (<paramref name="seen"/> Unreadable, for example held open by another program) that read failure as it was
        /// observed, never the history of a file the app could not read (round 8, Codex D's review of 0d823e9e: a held
        /// catalog.pack.json "was written by an unreleased build" on the card, the list and the refusal).</summary>
        internal static string StandInProblem(string name, bool plainFile, CatalogFileObservation seen)
        {
            // Round 10 (Codex D's review of d937db83): a name the listing found as no plain file, looked at again, is said by
            // that newer look too: gone, as gone; a file now, as the file the name means; unreadable, as that read failure.
            if (!plainFile && seen != null && seen.State == CatalogFileState.Absent)
                return "the folder or other item at the name " + name + " was gone when the app looked at it again";
            if (!plainFile && seen != null && seen.State == CatalogFileState.Hashed) return StandInProblem(name);
            if (!plainFile && seen != null && seen.State == CatalogFileState.Unreadable)
                return "the app could not read what is at the name " + name + ": " + seen.Reason;
            // N-catalog-oversized-standin-loop-01 (catfix-1207): a stand-in past the most the app reads of a record is said as
            // that, with the limit; it was not read, and no set-aside is offered for it.
            if (seen != null && seen.TooLarge)
                return "the file at the name " + name + " is larger than 1 MiB (" + MaximumRecordBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    " bytes), the most the app reads of a record, so the app did not read it";
            if (plainFile && seen != null && seen.State == CatalogFileState.Unreadable)
                return "the app could not read the file at the name " + name + ": " + seen.Reason;
            // Round 9 (Codex D's review of c9540453): by what the look found, not by what the listing said before it. Gone
            // since the listing: said as gone; no longer a plain file: what occupies the name, never a file's history.
            if (plainFile && seen != null && seen.State == CatalogFileState.Absent)
                return "the file at the name " + name + " was gone when the app looked at it again";
            if (plainFile && seen != null && seen.State == CatalogFileState.NotAFile) return StandInProblem(name, false);
            return StandInProblem(name, plainFile);
        }

        /// <summary>The stand-in <paramref name="name"/> in <paramref name="id"/>'s folder as it reads now, when it is listed
        /// as a plain file (<paramref name="files"/>); null otherwise, as nothing of a non-file is read.</summary>
        private static CatalogFileObservation StandInSeen(string libraryRoot, string id, string name, HashSet<string> files)
        {
            return files.Contains(name) ? ObserveStandIn(MemberPath(libraryRoot, id, name)) : null;
        }

        /// <summary>Self-test only: what a look at a listed stand-in finds, in place of the look (round 9: the states a look
        /// can find after a listing, given deterministically). Null in the app.</summary>
        internal static Func<string, CatalogFileObservation> StandInObserveSeam;

        /// <summary>A look at a stand-in a listing found: <see cref="CatalogFiles.Observe(string)"/>, or the self-test's.</summary>
        private static CatalogFileObservation ObserveStandIn(string path)
        {
            Func<string, CatalogFileObservation> seam = StandInObserveSeam;
            if (seam != null) return seam(path);
            // N-catalog-oversized-standin-loop-01 (catfix-1207): under the bound SetAside reads it with, so a stand-in past
            // 1 MiB is refused unread here, and never offered for a set-aside that would then refuse it on every retry.
            byte[] ignored;
            return CatalogFiles.Read(path, MaximumRecordBytes, out ignored);
        }

        /// <summary>Why a folder with no record of its own is damaged by its record family, in the order the plan would
        /// set a stand-in aside: the first stand-in's damage, otherwise the names it holds. One wording for the card and
        /// KindOf (N-audit-1201-F-C45, round 4). <paramref name="files"/>: the names among them that are plain files.
        /// <paramref name="notRead"/>: the reason is what a look at a listed file found (it could not be read, or was gone),
        /// not damage, so the card says it so (round 9).</summary>
        private static string FamilyProblem(string libraryRoot, string id, List<string> family, HashSet<string> files, out bool notRead, out string standInName)
        {
            notRead = false;
            standInName = null;
            foreach (string name in family)
                if (IsRecordStandIn(name))
                {
                    CatalogFileObservation seen = StandInSeen(libraryRoot, id, name, files);
                    notRead = seen != null && (seen.State == CatalogFileState.Unreadable || seen.State == CatalogFileState.Absent);
                    if (seen != null && seen.State == CatalogFileState.Hashed) standInName = name;
                    return StandInProblem(name, files.Contains(name), seen);
                }
            return "its folder holds " + string.Join(", ", family.ToArray()) + " and no record";
        }

        /// <summary>Whether every set-aside copy a card lists is the app's own record's (<see cref="IsRecordCopy"/>): only then
        /// does the card say the record was set aside (round 10: never that it was damaged); a conflict marker's copy, bl/c's
        /// record's, or a mix is said by name, as CancelText says it (round 9, Codex D's review of c9540453).</summary>
        internal static bool AllRecordCopies(List<string> copies)
        {
            if (copies.Count == 0) return false;
            foreach (string copy in copies) if (!IsRecordCopy(Path.GetFileName(copy))) return false;
            return true;
        }

        /// <summary>Whether <paramref name="name"/> is the temporary file WriteIfUnchanged makes for a record-family file:
        /// "." + the name a record-family writer passes it (<see cref="IsRecordWriteTarget"/>) + "." + a 32-character
        /// lowercase hexadecimal GUID + ".tmp" (CatalogFolder.WriteIfUnchanged). Nothing else is: a name of that family in
        /// any other shape, or for a target no writer uses (".catalog.install.json.notes.&lt;guid&gt;.tmp"), is not the
        /// app's own temporary file, and stays (N-audit-1201-F-C45, round 2).</summary>
        internal static bool IsRecordTemporary(string name)
        {
            if (name == null || name.Length < 1 + 1 + 1 + 32 + 4 || !name.StartsWith(".", StringComparison.Ordinal) ||
                !name.EndsWith(".tmp", StringComparison.Ordinal))
                return false;
            string inner = name.Substring(1, name.Length - 1 - 4);
            int cut = inner.LastIndexOf('.');
            if (cut <= 0 || inner.Length - cut - 1 != 32) return false;
            for (int i = cut + 1; i < inner.Length; i++)
            {
                char c = inner[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return IsRecordWriteTarget(inner.Substring(0, cut));
        }

        /// <summary>The files a set-aside copies a damaged record from (<see cref="SetAside"/>'s file: the record, bl/c's
        /// record, or the conflict marker; PlanCore offers no other).</summary>
        private static readonly string[] SetAsideSources = { RecordFileName, UnreleasedRecordFileName, ConflictFileName };

        /// <summary>The name a set-aside keeps the damaged bytes of <paramref name="file"/> under, the <paramref name="n"/>th
        /// free one: "&lt;file&gt;.damaged", then "&lt;file&gt;.damaged-2" up to "-999".</summary>
        internal static string SetAsideName(string file, int n)
        {
            return file + (n == 1 ? ".damaged" : ".damaged-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        /// <summary>Whether the set-aside copy <paramref name="name"/> (<see cref="IsSetAsideCopy"/>) is the conflict
        /// marker's, which the writer archives on its own and which is no record (round 8, Codex D's review of 0d823e9e, F4:
        /// Cancel and the list called "catalog.install.json.conflict.damaged" a damaged record).</summary>
        private static bool IsMarkerCopy(string name)
        {
            return IsSetAsideCopy(name) && name.StartsWith(ConflictFileName + ".", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Whether the set-aside copy <paramref name="name"/> is the app's own record's, by the constant's spelling
        /// as SetAside writes it: the only copy a heading may call the record of what a download wrote.</summary>
        private static bool IsRecordCopy(string name)
        {
            return IsSetAsideCopy(name) && name.StartsWith(RecordFileName + ".damaged", StringComparison.Ordinal);
        }

        /// <summary>
        /// Whether <paramref name="target"/> is a name a record-family writer passes CatalogFolder.WriteIfUnchanged, exactly
        /// (N-audit-1201-F-C45, round 2). The calls are three: <see cref="RecordGuard.Write"/> writes the record
        /// (<see cref="RecordFileName"/>) and, before a replace, its intent (<see cref="IntentFileName"/>), and
        /// <see cref="SetAside"/> copies a damaged record, bl/c's record or the conflict marker to <see cref="SetAsideName"/>.
        /// The fourth caller, Execute's WriteOne, writes members (animations.xml, catalog.sha256), never this family. A name
        /// that merely starts like the family (IsRecordFamily) is no writer's target: the app never made its temporary.
        /// </summary>
        internal static bool IsRecordWriteTarget(string target)
        {
            if (string.IsNullOrEmpty(target)) return false;
            if (string.Equals(target, RecordFileName, StringComparison.Ordinal) || string.Equals(target, IntentFileName, StringComparison.Ordinal)) return true;
            return IsSetAsideCopy(target);
        }

        /// <summary>
        /// Whether <paramref name="name"/> is a name <see cref="SetAside"/> keeps a damaged record under:
        /// <see cref="SetAsideName"/> of one of <see cref="SetAsideSources"/>, ".damaged" or ".damaged-2" to "-999", the
        /// suffix and the number exactly as SetAsideName writes them. The record is set aside under its constant's spelling
        /// (PlanCore names it); bl/c's record and the conflict marker under the spelling their directory entry has, which
        /// PlanCore copies from the listing, matched ignoring case (N-audit-1201-F-C45, round 3: a mixed-case legacy record's
        /// copy left a writer's temporary no card cleared). The conflict marker's own rename to ".damaged" uses the constant.
        /// </summary>
        internal static bool IsSetAsideCopy(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (string source in SetAsideSources)
            {
                StringComparison spelling = string.Equals(source, RecordFileName, StringComparison.Ordinal) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                if (name.Length <= source.Length || !string.Equals(name.Substring(0, source.Length), source, spelling)) continue;
                string spelled = name.Substring(0, source.Length);
                string first = SetAsideName(spelled, 1);
                if (string.Equals(name, first, StringComparison.Ordinal)) return true;
                if (!name.StartsWith(first + "-", StringComparison.Ordinal)) continue;
                int n;
                if (int.TryParse(name.Substring(first.Length + 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out n) &&
                    n >= 2 && n <= CatalogFiles.MaximumKept && string.Equals(name, SetAsideName(spelled, n), StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>Whether <paramref name="name"/> is a record-family file the app's writers make besides the record and a
        /// set-aside copy: the intent and the conflict marker, a kept copy of a displaced record (KeepAs), a record write's
        /// temporary file (<see cref="IsRecordTemporary"/>) or its backup ("." + the record + "." + a 32-character lowercase
        /// hexadecimal GUID + ".replaced"). What a stop leaves of a write (N-audit-1201-F-C45, round 3). Round 4: every
        /// conflict marker MarkConflict numbers, and a kept copy only as KeepAs numbers it.</summary>
        private static bool IsWriterRecordFile(string name)
        {
            if (string.Equals(name, IntentFileName, StringComparison.OrdinalIgnoreCase) || IsConflictMarker(name)) return true;
            if (IsKeptCopyOf(name, RecordFileName)) return true;
            if (IsRecordTemporary(name)) return true;
            string prefix = "." + RecordFileName + ".";
            if (!IsBackupName(name) || !name.StartsWith(prefix, StringComparison.Ordinal) || name.Length != prefix.Length + 32 + ".replaced".Length) return false;
            for (int i = prefix.Length; i < prefix.Length + 32; i++)
            {
                char c = name[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        /// <summary>The detail of a <see cref="CatalogLeftReason.PartialWrite"/> outside the record family: a name in the
        /// writers' shape, which a personal file can also take (N-catalog-uninstall-tmp-origin-01).</summary>
        internal const string PossiblePartialWrite = "writer-shaped";

        /// <summary>Whether <paramref name="name"/> has the shape the app's writers give a temporary or a backup file: "." +
        /// a target name + "." + a 32-character lowercase hexadecimal GUID + ".tmp" or ".replaced" (CatalogFolder's
        /// WriteIfUnchanged, AtomicFile, SecureDownload). A leading dot and the suffix alone (".notes.tmp") is not that shape
        /// (N-catalog-uninstall-tmp-origin-01, catfix-1207).</summary>
        internal static bool IsWriterShapedLeftover(string name)
        {
            if (name == null || !name.StartsWith(".", StringComparison.Ordinal)) return false;
            string suffix = name.EndsWith(".tmp", StringComparison.Ordinal) ? ".tmp"
                : name.EndsWith(".replaced", StringComparison.Ordinal) ? ".replaced" : null;
            if (suffix == null || name.Length < 1 + 1 + 1 + 32 + suffix.Length) return false;
            string inner = name.Substring(1, name.Length - 1 - suffix.Length);
            int cut = inner.LastIndexOf('.');
            if (cut < 1 || inner.Length - cut - 1 != 32) return false;
            for (int i = cut + 1; i < inner.Length; i++)
            {
                char c = inner[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        /// <summary>
        /// The disposable temporaries of a folder with no record that holds nothing else (N-audit-1201-F-C45, round 2): a
        /// first record write killed before its rename leaves one, and an uninstall before the fix removed the record and
        /// left one behind, after which the folder read as damaged and no card could clear it. Each with the hash it holds
        /// now; null unless the record is absent, every entry in the folder is such a file, and each could be hashed.
        /// </summary>
        private static List<TickRemoval> LeftoverTemporaries(string libraryRoot, string entry)
        {
            if (ReadRecord(entry, libraryRoot).Status != CatalogRecordStatus.Absent) return null;
            var found = new List<TickRemoval>();
            foreach (CatalogListed listed in CatalogFiles.ListFolder(libraryRoot, entry))
            {
                string name = listed.Path.Length > entry.Length + 1 ? listed.Path.Substring(entry.Length + 1) : "";
                if (name.Length == 0 || listed.Folder || listed.Reason.Length > 0 || name.IndexOf('\\') >= 0 || !IsRecordTemporary(name)) return null;
                CatalogFileObservation seen = ObserveHeld(libraryRoot, entry, name);
                if (seen.State != CatalogFileState.Hashed) return null;
                found.Add(new TickRemoval { Id = entry, Name = name, Sha256 = seen.Hash });
            }
            return found.Count > 0 ? found : null;
        }

        /// <summary>Self-test only, null in the product: called by <see cref="ObserveHeld"/> with the entry id while the
        /// entry's folder is held and before the file is read, so a leg can try to move the folder there.</summary>
        internal static Action<string> TemporaryHeldSeam;

        /// <summary>What <paramref name="name"/> in the library folder <paramref name="id"/> holds, read through that folder
        /// opened, checked and HELD (CatalogFiles.OpenFolder: under the held library root, not a link, unable to be renamed or
        /// removed while held) with the file required to sit in it (CatalogFolder.Observe). The temporaries' surveys read
        /// through it (N-audit-1201-F-C45, round 3): a path-only look after the listing let go of the folder could read a
        /// file outside the entry. A folder that cannot be held is observed as such: absent, a link, in use or unreadable.</summary>
        private static CatalogFileObservation ObserveHeld(string libraryRoot, string id, string name)
        {
            return ObserveHeldIn(libraryRoot, id, name, TemporaryHeldSeam);
        }

        /// <summary>Self-test only, null in the product: called by Show what stays with a folder's id after the listing
        /// let go of that folder and before a file its record proves is read again (N-audit-1201-F-C36, round 5), so a leg
        /// can swap the folder there. Its own seam: <see cref="TemporaryHeldSeam"/> stays its callers'.</summary>
        internal static Action<string> ProofReadSeam;

        /// <summary><see cref="ObserveHeld"/>'s read, with the seam a caller names (or none) called while the folder is
        /// held and before the file is read. Show what stays' proof reads go through it with none (round 5: they read by
        /// path after the listing let go of the folder, and a folder swapped meanwhile was read outside the library).</summary>
        private static CatalogFileObservation ObserveHeldIn(string libraryRoot, string id, string name, Action<string> seam)
        {
            CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, id);
            if (open.Folder == null)
            {
                if (open.Result == CatalogActResult.AlreadyAbsent) return new CatalogFileObservation { State = CatalogFileState.Absent };
                if (open.Result == CatalogActResult.NotAFile) return new CatalogFileObservation { State = CatalogFileState.NotAFile, Reason = CatalogFiles.LinkReason };
                return new CatalogFileObservation { State = CatalogFileState.Unreadable, Reason = open.Reason, InUse = open.Result == CatalogActResult.InUse };
            }
            using (CatalogFolder folder = open.Folder)
            {
                if (seam != null) seam(id);
                return folder.Observe(name);
            }
        }

        /// <summary>
        /// Remove the record family's disposable temporaries the survey found (N-audit-1201-F-C45; round 2: decided once,
        /// in the survey, so the question, the removals and the result agree), each through the handle that proves it
        /// still holds the bytes the survey saw. A record write stopped after it made its temporary file leaves one; left
        /// there, the folder could not go with the record. Run under the lease, first: none can be a live write, since
        /// every record write holds the lease. Null, or why one stays, listed with its reason (and any not reached as it
        /// is now); then nothing else is removed and the record is kept, so the next attempt tries again.
        /// </summary>
        private static string RemoveTemporaries(RemovalSurvey survey, string libraryRoot, TickInstallOutcome outcome)
        {
            if (survey.Temporaries.Count == 0) return null;
            CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, survey.Entry);
            if (open.Result == CatalogActResult.AlreadyAbsent) return null;
            if (open.Folder == null)
            {
                foreach (TickRemoval t in survey.Temporaries)
                {
                    CatalogLeft now = Unreached(libraryRoot, t);
                    if (now != null) outcome.Left.Add(now);
                }
                return survey.Entry + " " + open.Reason;
            }
            string stop = null;
            using (CatalogFolder folder = open.Folder)
                foreach (TickRemoval t in survey.Temporaries)
                {
                    string path = t.Id + "\\" + t.Name;
                    if (stop != null)
                    {
                        CatalogLeft now = Observed(path, t, folder.Observe(t.Name));
                        if (now != null) outcome.Left.Add(now);
                        continue;
                    }
                    CatalogAct gone = folder.RemoveIfUnchanged(t.Name, t.Sha256);
                    if (gone.Succeeded) continue;
                    outcome.Left.Add(gone.Result == CatalogActResult.InUse
                        ? new CatalogLeft { Path = path, Reason = CatalogLeftReason.InUse }
                        : gone.Result == CatalogActResult.Changed
                            ? new CatalogLeft { Path = path, Reason = CatalogLeftReason.Changed }
                            : gone.Result == CatalogActResult.NotAFile
                                ? new CatalogLeft { Path = path, Reason = CatalogLeftReason.Link }
                                : new CatalogLeft { Path = path, Reason = CatalogLeftReason.Unreadable, Detail = gone.Reason });
                    stop = path + ": " + gone + "; nothing more was removed";
                }
            return stop;
        }

        // ---- wording (design 2.6) -------------------------------------------------------------------------------------

        /// <summary>The ONE wording of why a file stays, over the closed reason set (design 2.6; the self-test asserts
        /// each).</summary>
        internal static string LeftText(CatalogLeftReason reason, string detail)
        {
            switch (reason)
            {
                case CatalogLeftReason.NotWritten: return "not written by the app";
                case CatalogLeftReason.Changed: return "changed since the app wrote it";
                case CatalogLeftReason.Interrupted: return "the app may have written it before an interruption, but has no record that it did";
                // Round 10 (Codex D's review of d937db83): the copy's name says a record was set aside, not that it was damaged;
                // a record that read whole, in conflict, is copied by the same name.
                case CatalogLeftReason.SetAside: return detail == ConflictFileName ? "a conflict marker the app set aside" : "a record the app set aside";
                case CatalogLeftReason.YourCopy: return "your copy, kept when an update replaced the file";
                // N-catalog-uninstall-tmp-origin-01 (catfix-1207): a name outside the record family in the writers' shape is
                // said as that shape, with no claim about who wrote it.
                case CatalogLeftReason.PartialWrite:
                    return detail == PossiblePartialWrite
                        ? "named like a file an interrupted write leaves, but the app has no record that it wrote it"
                        : "left by an interrupted write";
                case CatalogLeftReason.Unreadable: return "could not be read: " + (detail ?? "");
                case CatalogLeftReason.InUse: return "in use by another program; try again when it is closed";
                case CatalogLeftReason.ReadOnly: return CatalogFiles.ReadOnlyRemovalReason;
                case CatalogLeftReason.Link: return "a folder or a link, not a file the app wrote";
                case CatalogLeftReason.RecordInConflict: return "the app's record reads whole, but " + detail;
                case CatalogLeftReason.StandInWithoutRecord:
                    // Round 2 of the reconciliation: the marker beside a folder or other non-file at the record's name says what
                    // stands there, never "the app's record".
                    if (detail == MarkerBesideNotAFile)
                        return "a file at the conflict marker's name, beside a folder or other item at " + RecordFileName +
                            ", where the app expects its record; the app has no record of who wrote it";
                    return (string.Equals(detail, ConflictFileName, StringComparison.OrdinalIgnoreCase) ?
                        "a file at the conflict marker's name" : "a file at an earlier catalog record name") + "; the app has no record of who wrote it";
                // O1 (catalog-followups DELTA2 review), reconciled at the merge: the conflict marker beside a record is named as the
                // marker, with the record's reason. Only StayingItem's stand-in gives this reason ConflictProblem as its detail (the
                // marker's StandInProblem), as SetAside gives the marker's name above.
                case CatalogLeftReason.RecordDamaged:
                    return detail == ConflictProblem ? "the conflict marker beside the app's record: " + ConflictProblem
                        : "the app's record of what it installed, which is damaged: " + (detail ?? "");
                case CatalogLeftReason.NotYetRemoved: return "written by the app and still as it wrote it, not removed yet because the removal stopped first; running it again removes it if it is still unchanged";
                case CatalogLeftReason.Unrecognised: return "named like one of the app's record files, but the app has no record of where it came from";
                case CatalogLeftReason.ProvenInConflict: return "written by the app and still as it wrote it; the app keeps it while its record is in conflict";
                // Round 10 (Codex D's review of d937db83): with a record that could not be read, said as that, never as damage.
                // With no record at all (a folder holding only a set-aside copy, for one), said as that.
                default: return detail == RecordNotReadDetail ? "the app cannot show it wrote it, because its record could not be read"
                    : detail == RecordAbsentDetail ? "the app cannot show it wrote it, because the app's record of what it installed is not there"
                    : "the app cannot show it wrote it, because its record is damaged";
            }
        }

        private static string RemovalAfterRecovery(TickInstallOutcome outcome, string answer)
        {
            if (outcome.RecoveryActions.Count == 0) return answer;
            return string.Join(" ", outcome.RecoveryActions) + "\n\nRemoval result after recovery\n" + answer;
        }

        /// <summary>What an uninstall says when it is over (design 2.6): the damaged card, or the result and the list of
        /// what stays. Every file is listed (amendment A5).</summary>
        internal static string ResultText(string display, TickInstallOutcome outcome, string libraryRoot)
        {
            return RemovalAfterRecovery(outcome, ResultTextAfterSurvey(display, outcome, libraryRoot));
        }

        private static string ResultTextAfterSurvey(string display, TickInstallOutcome outcome, string libraryRoot)
        {
            var sb = new StringBuilder();
            if (outcome.Damaged && outcome.RecordInConflict)
            {
                // A record in conflict still proves what it proves (N-audit-1201-F-C36, round 4).
                sb.Append("“").Append(display).Append("” was not uninstalled. Its record of what the app installed reads whole, but ")
                  .Append(outcome.DamagedReason).Append(". The record still shows which files the app wrote, in every folder installed with it, ")
                  .Append("and the app removes none of them while the record is in conflict.\n\n")
                  .Append("Everything stays where it is:\n").Append(LeftList(outcome.Left));
                return sb.ToString();
            }
            if (outcome.Damaged && outcome.RecordAbsent)
            {
                // Round 11 (cat10 R11-4 a): no record at all is said as what was observed (a folder that could not be listed, a
                // stand-in, only the record family, another folder of the pack), never as this entry's damaged record.
                sb.Append("“").Append(display).Append("” was not uninstalled. The app found no record of what it installed for it (")
                  .Append(outcome.DamagedReason).Append("), so the app cannot tell which of its files it wrote, and removes none of them.\n\n")
                  .Append("Everything stays where it is:\n").Append(LeftList(outcome.Left))
                  .Append("Other folders installed with it cannot be identified without a record.");
                return sb.ToString();
            }
            if (outcome.Damaged)
            {
                // Round 10 (Codex D's review of d937db83): a record that could not be read is said as that, never as damage.
                sb.Append("“").Append(display).Append("” was not uninstalled. The record of what the app installed for it ")
                  .Append(outcome.RecordNotRead ? "could not be read (" : "is damaged (")
                  .Append(outcome.DamagedReason).Append("), so the app cannot tell which of its files it wrote, and removes none of them.\n\n")
                  .Append("Everything stays where it is:\n").Append(LeftList(outcome.Left))
                  .Append("Other folders installed with it cannot be identified without that record.");
                return sb.ToString();
            }
            if (outcome.RecoveryActions.Count > 0 && outcome.Refusal != null)
            {
                sb.Append(StatusTextAfterSurvey(display, outcome));
                AppendLeft(sb, outcome.Left, libraryRoot);
                return sb.ToString();
            }
            if (!outcome.Complete)
                sb.Append("Couldn't finish uninstalling “").Append(display).Append("”: ").Append(outcome.Error ?? outcome.Refusal ?? "it stopped")
                  .Append(". Nothing more was removed; Uninstall again to finish.");
            // Round 7 (F3): what the look found, presence; why the file stayed is in the list below.
            else if (outcome.StillInstalled)
                sb.Append("“").Append(display).Append("” is still installed: ").Append(outcome.Entry).Append("\\").Append(FileName)
                  .Append(" is still there, and the app removes only what it can show it wrote.");
            // "Uninstalled" only of a main file confirmed gone (round 6, Codex D's finding B).
            else if (outcome.InstallUnverified != null) sb.Append(UnverifiedText(display, outcome)).Append('.');
            else sb.Append("Uninstalled “").Append(display).Append("”.");
            AppendLeft(sb, outcome.Left, libraryRoot);
            if (outcome.Tombstone)
                sb.Append("\n\nThe app keeps its record of this companion until those are gone; if you delete that record or its folder by hand " +
                    "while a kept folder survives, the app can no longer tell that folder was installed with it.");
            return sb.ToString();
        }

        /// <summary>The status line after an uninstall (design 2.6).</summary>
        internal static string StatusText(string display, TickInstallOutcome outcome)
        {
            return RemovalAfterRecovery(outcome, StatusTextAfterSurvey(display, outcome));
        }

        private static string StatusTextAfterSurvey(string display, TickInstallOutcome outcome)
        {
            if (outcome.Damaged && outcome.RecordInConflict)
                return "“" + display + "” was not uninstalled: its record reads whole, but " + outcome.DamagedReason + ". Nothing was removed.";
            if (outcome.Damaged && outcome.RecordAbsent)
                return "“" + display + "” was not uninstalled: the app found no record of what it installed for it (" + outcome.DamagedReason + "). Nothing was removed.";
            if (outcome.Damaged)
                return "“" + display + "” was not uninstalled: its record " + (outcome.RecordNotRead ? "could not be read (" : "is damaged (") +
                    outcome.DamagedReason + "). Nothing was removed.";
            if (outcome.Refusal != null) return "Nothing was removed: " + outcome.Refusal + ".";
            if (!outcome.Complete)
                return "Couldn't finish uninstalling " + display + ": " + (outcome.Error ?? "it stopped") + ". Nothing more was removed; Uninstall again to finish.";
            string left = outcome.Left.Count == 0 ? "" : " " + outcome.Left.Count + " file(s) were left for you to remove.";
            if (outcome.InstallUnverified != null && !outcome.StillInstalled) return UnverifiedText(display, outcome) + "." + left;
            return (outcome.StillInstalled ? "“" + display + "” is still installed." : "Uninstalled " + display + ".") + left;
        }

        /// <summary>What a local cancel (or Clear) says (design 2.6).</summary>
        internal static string CancelText(string id, TickInstallOutcome outcome, string libraryRoot)
        {
            return RemovalAfterRecovery(outcome, CancelTextAfterSurvey(id, outcome, libraryRoot));
        }

        internal static string CancelTextAfterSurvey(string id, TickInstallOutcome outcome, string libraryRoot)
        {
            if (outcome.Damaged && outcome.RecordInConflict)
                return "Nothing was removed. The record of what the app installed for “" + id + "” reads whole, but " + outcome.DamagedReason +
                    ". The record still shows which files the app wrote, in every folder it names, and the app removes none of them while the " +
                    "record is in conflict.\n\nEverything stays where it is:\n" + LeftList(outcome.Left);
            if (outcome.Damaged)
            {
                // The copies by the names the listing found (round 7, Codex D's review of 9c5d28bb, F4: this printed
                // "<record>.damaged" whatever name SetAsideName chose, and whichever file was set aside).
                var copies = new List<string>();
                foreach (CatalogLeft l in outcome.Left) if (l.Reason == CatalogLeftReason.SetAside) copies.Add(l.Path);
                // Round 8 (Codex D's review of 0d823e9e, F4): the record wording only when every copy is the record's; a
                // conflict marker's copy, bl/c's record's, or a mix is said neutrally.
                bool records = true;
                foreach (string copy in copies) if (!IsRecordCopy(Path.GetFileName(copy))) records = false;
                // Round 11 (cat10 R11-3): with copies and no record that reads, no operation was observed, so no "unfinished
                // download": the companion and each copy by its name, and what the app cannot tell. An update archives a
                // completed install's record by the same name.
                if (copies.Count > 0 && !records)
                    return "Nothing was removed. These files were set aside: " + string.Join(", ", copies.ToArray()) +
                        ", and the app cannot tell which files it wrote for “" + id + "”.\n\nEverything stays where it is:\n" +
                        LeftList(outcome.Left) + "Other folders the app may have written for it cannot be identified without its record.";
                if (copies.Count > 0)
                    return "Nothing was removed. The app's record for “" + id + "” was set aside as " + string.Join(", ", copies.ToArray()) +
                        ", so the app cannot tell which files it wrote for it.\n\nEverything stays where it is:\n" + LeftList(outcome.Left) +
                        "Other folders the app may have written for it cannot be identified without that record.";
                // Round 11 (cat10 R11-4 b): a record that could not be read, or none at all, is said as that; "damaged" only
                // of a record the app read and found damaged.
                if (outcome.RecordNotRead)
                    return "Nothing was removed. The record of what the app installed for “" + id + "” could not be read (" + outcome.DamagedReason +
                        "), so the app cannot tell which files it wrote.\n\nEverything stays where it is:\n" + LeftList(outcome.Left) +
                        "Other folders the app may have written for it cannot be identified without that record.";
                if (outcome.RecordAbsent)
                    return "Nothing was removed. The app found no record of what it installed for “" + id + "” (" + outcome.DamagedReason +
                        "), so the app cannot tell which files it wrote.\n\nEverything stays where it is:\n" + LeftList(outcome.Left) +
                        "Other folders the app may have written for it cannot be identified without a record.";
                return "Nothing was removed. The record of what the app installed for “" + id + "” is damaged (" + outcome.DamagedReason +
                    "), so the app cannot tell which files it wrote.\n\nEverything stays where it is:\n" + LeftList(outcome.Left) +
                    "Other folders the app may have written for it cannot be identified without that record.";
            }
            if (!outcome.Complete)
            {
                // A refusal comes before any removal: nothing was removed at all, where an error may stop part way.
                var stopped = new StringBuilder(outcome.Refusal != null ? "Nothing was removed: " + outcome.Refusal + "." : "Nothing more was removed: " + outcome.Error + ".");
                AppendLeft(stopped, outcome.Left, libraryRoot);
                return stopped.ToString();
            }
            var sb = new StringBuilder(outcome.Tombstone
                ? "Some files of “" + id + "” are still in your companion library, so the app keeps its record of them."
                : "Removed what the unfinished download of “" + id + "” left.");
            if (outcome.Left.Count > 0)
                sb.Append("\n\nLeft in your companion library for you to remove:\n").Append(LeftList(outcome.Left))
                  .Append("They are in ").Append(libraryRoot).Append('.');
            return sb.ToString();
        }

        /// <summary>What an install or update adds to its result (design 2.6): the dropped members, the files left, and any
        /// other copy of the pack that runs instead of a member.</summary>
        internal static string UpdateText(string display, TickInstallOutcome outcome)
        {
            var sb = new StringBuilder();
            foreach (string key in outcome.DroppedKeys)
                sb.Append("Updated “").Append(display).Append("”. Its pack no longer has ").Append(key.Length == 0 ? "its classic file" : key)
                  .Append("; the app removed the files it installed for it that were unchanged.\n");
            if (outcome.Left.Count > 0) sb.Append("Left in your companion library for you to remove:\n").Append(LeftList(outcome.Left));
            foreach (string shadow in outcome.Shadowed)
            {
                int cut = shadow.IndexOf(": ", StringComparison.Ordinal);
                sb.Append("Another copy of this pack in your library runs instead of this install's ").Append(shadow.Substring(0, cut))
                  .Append(": ").Append(shadow.Substring(cut + 2)).Append(". The app did not install it and leaves it; remove it yourself to use this install's.\n");
            }
            return sb.ToString().TrimEnd('\n');
        }

        /// <summary>What a download or update that did not run says: the refusal, and the set-aside when one happened
        /// first (Codex B's round-two review: "Nothing was changed" after the record was set aside was false), or the copy
        /// a set-aside that did not happen left (review of d489e9b7: never "Nothing was changed" then either).</summary>
        internal static string RefusalText(string display, TickInstallOutcome outcome)
        {
            // Stopped after the fresh record was written (round 7, F1): said as done, with the copy's name as it was
            // created and what the app could no longer check, nothing about where either is now.
            // Round 8 (Codex D's review of 0d823e9e): the boundary that holds, not "nothing else was changed" (the replace's
            // intent removal is not checked, and planning in the same action can settle an intent or mark a conflict); and
            // a record that read whole, in conflict, is said as that.
            if (outcome.SetAsideStopped && outcome.SetAsideAs != null)
                return SetAsideSubject(display, outcome) +
                    " was copied as " + outcome.SetAsideAs + " and a fresh record was written; " + outcome.Refusal +
                    ". The app stopped there, before installing or updating any of the companion's files.";
            // Round 9 (Codex D's review of c9540453, Q1): every answer after a yes to a set-aside says what the question was
            // about (a record that read whole in conflict, or a damaged one) and the boundary that holds, never "nothing else
            // was changed": planning in the same action can settle an intent or mark a conflict. The reason stays as it was.
            if (outcome.SetAsideAs != null)
                return SetAsideSubject(display, outcome) + " was set aside as " + outcome.SetAsideAs + MarkerClause(outcome) +
                    ". " + StoppedBefore + ": " + outcome.Refusal + ".";
            if (outcome.SetAsideLeft != null)
                return SetAsideSubject(display, outcome) + " was copied, but " + outcome.Refusal + ". " + StoppedBefore + ".";
            return NotInstalledText + outcome.Refusal + ".";
        }

        /// <summary>The boundary a refusal after a set-aside holds to (round 9): the app went no further than the record.</summary>
        internal const string StoppedBefore = "The app stopped before installing or updating any of the companion's files";

        /// <summary>The start of a refusal with nothing set aside (round 9, Codex D's review of c9540453: "Nothing was
        /// changed" claimed more than the app checks; planning in the same action can settle an intent or mark a conflict).</summary>
        internal const string NotInstalledText = "The app did not install or update any of the companion's files: ";

        /// <summary>What a set-aside's answer calls the record it was about: one that read whole but was in conflict, or a
        /// damaged one, as the question said (round 8 for the stopped answer; round 9 for every answer).</summary>
        private static string SetAsideSubject(string display, TickInstallOutcome outcome)
        {
            // N-catalog-setaside-result-subject-01 (catfix-1207): three states, as the question was asked: no record and the
            // named stand-in, a record in conflict, or a damaged record.
            if (outcome.SetAsideStandIn != null)
                return "The file " + outcome.SetAsideStandIn + ", found where the app has no install record for “" + display + "”,";
            return outcome.SetAsideInConflict
                ? "The record of what the app installed for “" + display + "”, which read whole but was in conflict,"
                : "The damaged record of “" + display + "”";
        }

        /// <summary>What stays, in two groups (Codex B's review of e7e08e36): the files left for the user to remove, and
        /// apart from them the app's own files a stopped removal had not reached, which the next attempt removes while they
        /// still hold what it wrote. Every file, one line each (amendment A5).</summary>
        private static void AppendLeft(StringBuilder sb, List<CatalogLeft> left, string libraryRoot)
        {
            List<CatalogLeft> yours = left.FindAll(l => l.Reason != CatalogLeftReason.NotYetRemoved);
            List<CatalogLeft> pending = left.FindAll(l => l.Reason == CatalogLeftReason.NotYetRemoved);
            if (yours.Count > 0)
                sb.Append("\n\nLeft in your companion library for you to remove:\n").Append(LeftList(yours))
                  .Append("They are in ").Append(libraryRoot).Append('.');
            if (pending.Count > 0)
                sb.Append("\n\nNot removed yet, the app's own files; the next attempt removes those still unchanged:\n")
                  .Append(LeftList(pending).TrimEnd('\n'));
        }

        /// <summary>The sentence that opens a stopped download's or update's answer after Ask set a damaged record aside (its
        /// error as well as its refusal: Codex B's review of 087f2d88), with a space after it; empty when nothing was set
        /// aside.</summary>
        internal static string SetAsideSentence(string display, TickInstallOutcome outcome)
        {
            if (outcome.SetAsideAs == null) return "";
            // Round 9: the subject the set-aside observed, carried through Execute (Codex D's review of c9540453, Q1).
            return SetAsideSubject(display, outcome) + " was set aside as " + outcome.SetAsideAs + MarkerClause(outcome) + ". ";
        }

        /// <summary>
        /// What the Companions pane says of a download or update that did not finish (its ReportUnfinished): the whole answer,
        /// which the pane offers in its result dialog when the status line clips it, and in <paramref name="shown"/> the status
        /// line. A refusal is RefusalText; an error is the set-aside sentence, "Couldn't finish", the error, and what was observed
        /// at the stop, never what a retry will do (DECISIONS 718; catfu-1208). One formatter for the pane and --catalog-selftest, so the test reads what the pane shows
        /// (round 11 closing fix, lead row 507, F3: the test built its own copy of this text).
        /// </summary>
        internal static string UnfinishedText(string display, TickInstallOutcome installed, bool isUpdate, out string shown)
        {
            if (installed.Refusal != null)
            {
                string refused = RefusalText(display, installed);
                shown = Wpf.PaneText.Short(refused);
                return refused;
            }
            // What a set-aside did is said on an error too, first, as on a refusal (Codex B's review of 087f2d88: a replace
            // that failed after a set-aside said nothing of the copy).
            string head = SetAsideSentence(display, installed) + "Couldn't finish " + (isUpdate ? "updating " : "downloading ") + display + ": ";
            // N-catalog-retry-recheck-copy-01 (hostfu-1209): a Download retry fetches and validates its files before it looks at
            // the library, and can stop at either, so its sentence says when the library is checked. An Update checks that its
            // companion is in the library before it downloads anything.
            string recheck = isUpdate ? " The next attempt checks the companion library again."
                : " Download again to retry: the app checks the companion library again after the files download and pass validation.";
            string tail = installed.RecordChangedBeforeWriting ? "." + recheck
                : installed.UnrecordedWrite != null
                ? ". The app wrote " + installed.UnrecordedWrite + " but could not record that it did." + recheck
                : installed.ChangedRecordWrite != null
                ? ". The app wrote " + installed.ChangedRecordWrite + ", but found its record changed or unreadable when it stopped, so it cannot say what " +
                    "the record shows for that file." + recheck
                : installed.UnconfirmedWrite != null
                ? ". The app wrote " + installed.UnconfirmedWrite + ", and could not confirm whether its record shows that."
                : installed.RecordedWrite != null
                ? ". The app wrote " + installed.RecordedWrite + ", and its record shows that."
                : installed.ProvenWrite != null
                ? ". The app wrote " + installed.ProvenWrite + " again, with the same bytes its record already shows for it." + recheck
                // catfu-1208 (Codex H's review of cf4f0274; DECISIONS 718): any other stop is said by its error alone, never
                // with a promise that a retry finishes it (a member held by another program printed "Download again finishes
                // it").
                : "." + recheck;
            shown = head + Wpf.PaneText.Short(installed.Error) + tail;
            return head + installed.Error + tail;
        }

        /// <summary>What a set-aside's answer adds when the conflict marker stayed (round 6, Codex D's finding D): the
        /// marker, why, and that the companion is still in conflict; empty when it went aside or there was none.</summary>
        internal static string MarkerClause(TickInstallOutcome outcome)
        {
            if (outcome.MarkerLeft == null) return "";
            // Round 10 (Codex D's review of d937db83, Q2): after Execute, what could not be moved when the record was set
            // aside, in the past tense; whether it is still there now was not looked at again.
            if (outcome.MarkerLeftEarlier) return ", but its conflict marker could not be set aside at the same time: " + outcome.MarkerLeft;
            return ", but its conflict marker was not set aside, so it is still in conflict: " + outcome.MarkerLeft;
        }

        /// <summary>The list of what stays, one line per file, every file (amendment A5: no cap).</summary>
        internal static string LeftList(IEnumerable<CatalogLeft> left)
        {
            var sb = new StringBuilder();
            foreach (CatalogLeft l in left) sb.Append("- ").Append(l.ToString()).Append('\n');
            return sb.ToString();
        }

        /// <summary>Why a listed entry stays, from its name and what the listing said (design 2.6).</summary>
        private static CatalogLeft LeftFor(string path, string name, CatalogListed listed, bool plannedNoRow, bool released)
        {
            var left = new CatalogLeft { Path = path };
            if (listed.Reason == CatalogFiles.LinkReason) left.Reason = CatalogLeftReason.Link;
            else if (listed.Reason.Length > 0) { left.Reason = CatalogLeftReason.Unreadable; left.Detail = listed.Reason; }
            else if (IsRecordFamily(name))
            {
                // Said only of a name a writer of the app makes (N-audit-1201-F-C45, round 3): a near miss of one is
                // evidence of neither a set-aside nor an interrupted write, and is said to have no known origin. Round 5:
                // and only of a file; the writers make no folder of the family, so a folder of such a name is a folder.
                if (listed.Folder) left.Reason = CatalogLeftReason.Link;
                else if (IsSetAsideCopy(name))
                {
                    left.Reason = CatalogLeftReason.SetAside;
                    // Round 8 (F4): the conflict marker's copy is said as that, never as a record.
                    if (IsMarkerCopy(name)) left.Detail = ConflictFileName;
                }
                else if (string.Equals(name, UnreleasedRecordFileName, StringComparison.OrdinalIgnoreCase))
                { left.Reason = CatalogLeftReason.RecordDamaged; left.Detail = UnreleasedProblem; }
                else if (IsWriterRecordFile(name)) left.Reason = CatalogLeftReason.PartialWrite;
                else left.Reason = CatalogLeftReason.Unrecognised;
            }
            // A member's copy as KeepAs keeps it (round 4: the number bounded, nothing after it). Round 6 (Codex D's review
            // of 5f9d620a, Q1.4): and only as a file; KeepAs makes no folder, so a folder of that name is a folder.
            else if (IsKeptCopyOf(name, FileName) || IsKeptCopyOf(name, StampFileName))
                left.Reason = listed.Folder ? CatalogLeftReason.Link : CatalogLeftReason.YourCopy;
            // N-catalog-uninstall-tmp-origin-01 (catfix-1207): only the shape the app's writers make is said to be an
            // interrupted write's, and then only as possible, since a personal file can take any name. Any other leading-dot
            // name ending ".tmp" or ".replaced" (".notes.tmp") is a file the app did not write, and falls through to that.
            else if (IsWriterShapedLeftover(name))
            {
                left.Reason = CatalogLeftReason.PartialWrite;
                left.Detail = PossiblePartialWrite;
            }
            // Round 9 (Codex D's review of c9540453): only a plain file at the main name may be one an interrupted write left;
            // the writer makes a file there, so a folder at that name is a folder the app did not write.
            else if (plannedNoRow && string.Equals(name, FileName, StringComparison.OrdinalIgnoreCase))
                left.Reason = listed.Folder ? CatalogLeftReason.Link : CatalogLeftReason.Interrupted;
            else if (released && (string.Equals(name, FileName, StringComparison.OrdinalIgnoreCase) || string.Equals(name, StampFileName, StringComparison.OrdinalIgnoreCase)))
                left.Reason = CatalogLeftReason.Changed;
            else left.Reason = CatalogLeftReason.NotWritten;
            return left;
        }

        /// <summary>
        /// Classify one folder: each written row whose file still holds the row's hash is a removal (a row whose file is
        /// already gone too, so the row goes); everything else is left with its reason. The entry's record itself is not
        /// listed: the operation decides about it at the end. In the entry's own folder a disposable temporary of the
        /// record family (<see cref="IsRecordTemporary"/>) goes to <paramref name="temporaries"/> with the hash it holds,
        /// never to <paramref name="left"/>: the operation removes it, so nothing may say it stays (N-audit-1201-F-C45,
        /// round 2).
        /// </summary>
        private static void Classify(string libraryRoot, string id, CatalogInstallRecord proof, bool isEntry, bool plannedNoRow, bool released,
            List<TickRemoval> removals, List<TickRemoval> temporaries, List<CatalogLeft> left, out bool blocked)
        {
            blocked = false;
            var rowsIn = new List<CatalogWrittenRow>();
            foreach (CatalogWrittenRow r in proof.Written) if (string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) rowsIn.Add(r);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (CatalogListed listed in CatalogFiles.ListFolder(libraryRoot, id))
            {
                if (string.Equals(listed.Path, id, StringComparison.OrdinalIgnoreCase))
                {
                    left.Add(LeftFor(listed.Path, "", listed, false, false));
                    if (listed.Reason != CatalogFiles.LinkReason) blocked = true;
                    continue;
                }
                string name = listed.Path.Substring(id.Length + 1);
                int separator = name.IndexOf('\\');
                bool topFile = separator < 0 && !listed.Folder && listed.Reason.Length == 0;
                // A top-level entry that is not a plain file, including a link, occupies its name. A listed child
                // also proves its top-level name is present. Neither belongs in the missing-row fallback.
                if (!topFile)
                {
                    string top = separator < 0 ? name : name.Substring(0, separator);
                    seen.Add(id + "/" + top);
                }
                if (isEntry && topFile && string.Equals(name, RecordFileName, StringComparison.OrdinalIgnoreCase)) continue;
                if (isEntry && topFile && temporaries != null && IsRecordTemporary(name))
                {
                    CatalogFileObservation temporary = ObserveHeld(libraryRoot, id, name);
                    if (temporary.State == CatalogFileState.Hashed) { temporaries.Add(new TickRemoval { Id = id, Name = name, Sha256 = temporary.Hash }); continue; }
                    // One that could not be read stays with what was observed (round 3), never as a finished write's leftover.
                    if (temporary.State != CatalogFileState.Absent)
                    {
                        left.Add(temporary.State == CatalogFileState.NotAFile
                            ? new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.Link }
                            : temporary.InUse
                                ? new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.InUse }
                                : new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.Unreadable, Detail = temporary.Reason });
                    }
                    // One the held look proved gone since the listing stays nowhere, so nothing lists it (N-audit-1201-F-C45,
                    // round 4: it fell through and was listed as an interrupted write's leftover).
                    continue;
                }
                string file = id + "/" + name;
                string provenSha = topFile ? ProvenSha(proof, file) : null;
                if (provenSha == null)
                {
                    if (isEntry && topFile && string.Equals(name, UnreleasedRecordFileName, StringComparison.OrdinalIgnoreCase))
                    {
                        CatalogFileObservation legacy = ObserveHeld(libraryRoot, id, name);
                        if (legacy.State == CatalogFileState.Absent) continue;
                        if (legacy.State == CatalogFileState.Unreadable || legacy.State == CatalogFileState.NotAFile)
                        {
                            left.Add(new CatalogLeft { Path = listed.Path, Reason = legacy.State == CatalogFileState.NotAFile ? CatalogLeftReason.Link :
                                legacy.InUse ? CatalogLeftReason.InUse : CatalogLeftReason.Unreadable, Detail = legacy.Reason });
                            continue;
                        }
                    }
                    left.Add(LeftFor(listed.Path, name, listed, plannedNoRow, released));
                    continue;
                }
                seen.Add(file);
                CatalogFileObservation now = CatalogFiles.Observe(MemberPath(libraryRoot, id, name));
                bool provenNow = now.State == CatalogFileState.Hashed && string.Equals(now.Hash, provenSha, StringComparison.OrdinalIgnoreCase);
                // The removal carries the hash the proof check saw, which a proven file has only when it equals the row's.
                if (now.State == CatalogFileState.Absent || provenNow)
                    removals.Add(new TickRemoval { Id = id, Name = name, Sha256 = now.State == CatalogFileState.Hashed ? now.Hash : provenSha });
                else if (now.State == CatalogFileState.Hashed) left.Add(new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.Changed });
                else if (now.State == CatalogFileState.NotAFile) left.Add(new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.Link });
                else
                {
                    blocked = true;
                    left.Add(now.InUse
                        ? new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.InUse }
                        : new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.Unreadable, Detail = now.Reason });
                }
            }
            foreach (CatalogWrittenRow r in rowsIn)
                if (!seen.Contains(r.File)) removals.Add(new TickRemoval { Id = id, Name = r.Name, Sha256 = r.Sha256 });
        }

        // ---- install and update (design 2.3) --------------------------------------------------------------------------

        /// <summary>The plan for a variant (its members main first).</summary>
        internal static TickInstallPlan PlanVariant(CatalogCompanion pet, CatalogTickVariant variant, string libraryRoot, string bundledRoot)
        {
            return PlanInstall(pet, variant, libraryRoot, bundledRoot, false);
        }

        /// <summary>The plan for the classic file: one member, no pack.</summary>
        internal static TickInstallPlan PlanClassic(CatalogCompanion pet, string libraryRoot, string bundledRoot)
        {
            return PlanInstall(pet, null, libraryRoot, bundledRoot, false);
        }

        /// <summary>The self-test's plan canary (hostfu-1209, Codex K's review of 38858375): told the entry id and whether the
        /// plan reconciles at every <see cref="PlanInstall"/>, so a retry that stops at validation can show it made no plan.
        /// Null in the app.</summary>
        internal static Action<string, bool> PlanSeamForSelfTest;

        /// <summary>
        /// Plan writing <paramref name="variant"/>'s members (or, with none, <paramref name="pet"/>'s classic file) for the
        /// catalog entry (design 2.3 step 3). With <paramref name="reconcile"/> (an install about to run, never freshness)
        /// an unresolved replace is settled first. A damaged record stops here with the reason (a set-aside is offered
        /// unless the record could not be read at all). Ids keep bl/c's rule. Each write: absent = Create; proven with the
        /// new hash = Keep; proven with another = Replace, no question; unproven = Replace with a question naming the
        /// observation; unreadable blocks the plan. Each member id the record names and the plan no longer writes is
        /// dropped: its proven files removed, everything else left. Other copies of the pack are reported, never planned.
        /// </summary>
        internal static TickInstallPlan PlanInstall(CatalogCompanion pet, CatalogTickVariant variant, string libraryRoot, string bundledRoot, bool reconcile)
        {
            PlanSeamForSelfTest?.Invoke(pet?.Id, reconcile);
            var members = new List<CatalogPackFile>();
            if (variant != null)
            {
                members.Add(new CatalogPackFile { Key = variant.MainKey, Sha256 = variant.Main.Sha256 });
                foreach (CatalogTickMember m in variant.Members)
                    if (!string.Equals(m.Key, variant.MainKey, StringComparison.Ordinal)) members.Add(new CatalogPackFile { Key = m.Key, Sha256 = m.Sha256 });
            }
            else members.Add(new CatalogPackFile { Key = "", Sha256 = pet.Sha256 ?? "" });
            string variantName = variant != null ? "tick" : "classic", pack = variant != null ? variant.PackId : "";
            if (!reconcile) return PlanCore(pet.Id, variantName, pack, members, libraryRoot, bundledRoot, false);
            // Recovery changes files, so it runs under the library's lease, and so does the plan it leaves; a second
            // planner while another instance works leaves that writer's live intent alone and says it is busy.
            IDisposable lease = AcquireLease(libraryRoot);
            if (lease == null)
            {
                TickInstallPlan busy = PlanCore(pet.Id, variantName, pack, members, libraryRoot, bundledRoot, false);
                busy.Blocked.Add(BusyText);
                busy.Busy = true;
                return busy;
            }
            using (lease) return PlanCore(pet.Id, variantName, pack, members, libraryRoot, bundledRoot, true);
        }

        /// <summary>The plan itself, for members (key, sha256; main first) of <paramref name="entryId"/>. With
        /// <paramref name="reconcile"/> the caller holds the lease.</summary>
        private static TickInstallPlan PlanCore(string entryId, string variantName, string pack, List<CatalogPackFile> members,
            string libraryRoot, string bundledRoot, bool reconcile)
        {
            var plan = new TickInstallPlan
            {
                Entry = entryId, Pack = pack ?? "", Variant = variantName,
                MainKey = members[0].Key, MainSha = members[0].Sha256,
            };
            foreach (CatalogPackFile m in members) plan.Members.Add(m.Clone());
            if (reconcile)
            {
                string unsettled = Reconcile(plan.Entry, libraryRoot, null, plan.Recovered, plan.RecoveryActions);
                if (unsettled != null) plan.Blocked.Add(unsettled);
            }
            plan.Record = ReadRecord(plan.Entry, libraryRoot);
            var familyFiles = new HashSet<string>(StringComparer.Ordinal);
            List<string> family = FamilyNames(libraryRoot, plan.Entry, familyFiles) ?? new List<string>();
            if (plan.Record.Status == CatalogRecordStatus.Valid && plan.Record.Conflict)
            {
                plan.RecordProblem = ConflictProblem;
                plan.SetAsideFile = RecordFileName;
                plan.SetAsideSha = plan.Record.Sha;
            }
            else if (plan.Record.Status == CatalogRecordStatus.Invalid)
            {
                plan.RecordProblem = plan.Record.Reason;
                plan.SetAsideFile = RecordFileName;
                plan.SetAsideSha = plan.Record.Sha;
            }
            else if (plan.Record.Status == CatalogRecordStatus.Unreadable)
            {
                // Amendment A5: a record whose bytes could not be observed is never offered for set-aside.
                plan.RecordProblem = plan.Record.Reason;
                plan.Blocked.Add(RecordFileName + " could not be read (" + plan.Record.Reason + ")");
            }
            else if (plan.Record.Status == CatalogRecordStatus.Absent)
            {
                foreach (string name in family)
                    if (IsRecordStandIn(name))
                    {
                        // Round 10 (Codex D's review of d937db83): the look the self-test can give (ObserveStandIn), and its
                        // explanation is by that look, whatever the listing said; an absent look offers no set-aside.
                        CatalogFileObservation seen = ObserveStandIn(MemberPath(libraryRoot, plan.Entry, name));
                        // Worded by the same rule it was matched by (N-audit-1201-F-C45, round 4: a marker spelled in mixed
                        // case was called an unreleased build's record in the question).
                        plan.StandInNotAFile = seen.State == CatalogFileState.NotAFile;
                        plan.RecordProblem = StandInProblem(name, familyFiles.Contains(name), seen);
                        if (seen.State == CatalogFileState.Hashed) { plan.SetAsideFile = name; plan.SetAsideSha = seen.Hash; }
                        else plan.Blocked.Add(name + " could not be read (" + seen + ")");
                        break;
                    }
            }
            // The operation is decided before a damaged record stops the plan, so a set-aside records an update of an
            // installed companion as an update (Codex B's review of 80ca4d63: the fresh record said install, and the
            // unfinished card reads it), and a first install interrupted at its commit as an install (review of 536c5d35).
            plan.Operation = OperationOf(plan.Record, libraryRoot, plan.Entry);
            if (plan.RecordProblem != null) return plan;

            CatalogInstallRecord record = plan.ValidRecord;
            if (record == null && family.Count == 0) plan.LegacyRows.AddRange(LegacyRecord(plan.Entry, libraryRoot));
            CatalogInstallRecord proof = record ?? ProofOf(plan.Entry, plan.LegacyRows);
            List<CatalogWrittenRow> rows = proof.Written;
            bool hadInstall = (record != null && record.Installed != null) || plan.LegacyRows.Count > 0 ||
                CatalogFiles.Observe(MemberPath(libraryRoot, plan.Entry, FileName)).State != CatalogFileState.Absent;
            // A valid record's own pending operation first here too: a first install retried after an interruption at
            // its commit (its main file written, nothing installed) is still an install.
            plan.Operation = HasPendingOperation(plan.Record) ? plan.Record.Record.Pending.Operation : hadInstall ? "update" : "install";

            // Ids: the main member is the catalog id; another member keeps the id the record gives its key, else Studio's
            // slug, unique against every library folder, every bundled companion and every id the record names.
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string id in LibraryIds(libraryRoot)) taken.Add(id);
            foreach (string id in LibraryIds(bundledRoot)) taken.Add(id);
            var byKey = new Dictionary<string, string>(StringComparer.Ordinal);
            if (record != null)
            {
                foreach (string id in record.NamedIds()) taken.Add(id);
                var lists = new List<List<CatalogPackFile>>();
                if (record.Pending != null) lists.Add(record.Pending.Planned);
                if (record.Installed != null) lists.Add(record.Installed.Members);
                foreach (List<CatalogPackFile> list in lists)
                    foreach (CatalogPackFile f in list)
                        if (f.Key.Length > 0 && !string.Equals(f.Id, plan.Entry, StringComparison.OrdinalIgnoreCase) && !byKey.ContainsKey(f.Key))
                            byKey.Add(f.Key, f.Id);
            }
            for (int i = 0; i < members.Count; i++)
            {
                string key = members[i].Key ?? "", id;
                if (i == 0) id = plan.Entry;
                else if (!byKey.TryGetValue(key, out id) || plan.WritesId(id))
                {
                    string slug = SafeId(plan.Entry + " " + key);
                    id = FitId(slug, "");
                    for (int n = 2; taken.Contains(id) || plan.WritesId(id) || !SecureDownload.IsSafeId(id); n++)
                        id = FitId(slug, "-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    taken.Add(id);
                }
                plan.Writes.Add(PlanWrite(libraryRoot, proof, key, id, FileName, members[i].Sha256, plan));
            }
            plan.Writes.Add(PlanWrite(libraryRoot, proof, "", plan.Entry, StampFileName,
                CompanionProvenance.HashBytes(StampBytes(plan.MainSha)), plan));

            // Drops: every member id the record names (installed or planned) that this plan no longer writes.
            if (record != null)
            {
                var plannedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (record.Pending != null) foreach (CatalogPackFile p in record.Pending.Planned) plannedIds.Add(p.Id);
                var candidates = new List<string>();
                if (record.Installed != null) foreach (CatalogPackFile m in record.Installed.Members) candidates.Add(m.Id);
                foreach (string p in plannedIds) candidates.Add(p);
                foreach (string id in candidates)
                {
                    if (string.Equals(id, plan.Entry, StringComparison.OrdinalIgnoreCase) || plan.WritesId(id) || plan.DropIds.Contains(id)) continue;
                    bool hasRow = false;
                    foreach (CatalogWrittenRow r in rows) if (string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) hasRow = true;
                    plan.DropIds.Add(id);
                    bool blocked;
                    Classify(libraryRoot, id, proof, false, plannedIds.Contains(id) && !hasRow, record.Released.Contains(id), plan.Removals, null, plan.Left, out blocked);
                    if (blocked) plan.Blocked.Add(id + " could not be read, so the member this update drops cannot be removed");
                }
            }

            // Other copies of this pack in the library: reported, never planned (design 2.3 step 3).
            if (plan.Pack.Length > 0)
                foreach (PackIndexEntry holder in LibraryMembersOf(plan.Pack, libraryRoot))
                {
                    if (plan.WritesId(holder.TypeId) || plan.DropIds.Contains(holder.TypeId)) continue;
                    foreach (TickWrite w in plan.Writes)
                        if (w.Name == FileName && string.Equals(holder.Facts.Member, w.Key, StringComparison.Ordinal))
                        { plan.Shadowed.Add(w.Key + ": " + holder.TypeId); break; }
                }
            return plan;
        }

        /// <summary>The operation a damaged plan is for. A valid record's own pending install or update comes first (Codex
        /// B's review of 536c5d35: a first install interrupted at its commit has its main file and is still an install);
        /// then an installed set, or a main file present, is an update; otherwise an install.</summary>
        private static string OperationOf(CatalogRecordRead read, string libraryRoot, string entryId)
        {
            if (HasPendingOperation(read)) return read.Record.Pending.Operation;
            return (read.Status == CatalogRecordStatus.Valid && read.Record.Installed != null) ||
                CatalogFiles.Observe(MemberPath(libraryRoot, entryId, FileName)).State != CatalogFileState.Absent ? "update" : "install";
        }

        private static bool HasPendingOperation(CatalogRecordRead read)
        {
            return read.Status == CatalogRecordStatus.Valid && read.Record.Pending != null &&
                (read.Record.Pending.Operation == "install" || read.Record.Pending.Operation == "update");
        }

        private static TickWrite PlanWrite(string libraryRoot, CatalogInstallRecord proof, string key, string id, string name, string newSha, TickInstallPlan plan)
        {
            var w = new TickWrite { Key = key, Id = id, Name = name, NewSha = newSha ?? "" };
            w.Observed = CatalogFiles.Observe(MemberPath(libraryRoot, id, name));
            switch (w.Observed.State)
            {
                case CatalogFileState.Absent: w.Step = TickStep.Create; break;
                case CatalogFileState.Hashed:
                    string proven = ProvenSha(proof, w.File);
                    w.Proven = proven != null && string.Equals(proven, w.Observed.Hash, StringComparison.OrdinalIgnoreCase);
                    if (w.Proven && string.Equals(w.Observed.Hash, w.NewSha, StringComparison.OrdinalIgnoreCase)) w.Step = TickStep.Keep;
                    else { w.Step = TickStep.Replace; w.Ask = !w.Proven; }
                    break;
                default:
                    w.Step = TickStep.Replace;
                    plan.Blocked.Add(w.Shown + " could not be read (" + w.Observed.Reason + ")");
                    break;
            }
            return w;
        }

        internal static byte[] StampBytes(string mainSha)
        {
            return new UTF8Encoding(false).GetBytes(mainSha ?? "");
        }

        /// <summary>Every library type that declares <paramref name="packId"/>, as (type id, its pack facts), in the order the
        /// host's pack index takes a folder, duplicates included.</summary>
        internal static List<PackIndexEntry> LibraryMembersOf(string packId, string libraryRoot)
        {
            var found = new List<PackIndexEntry>();
            if (string.IsNullOrEmpty(packId)) return found;
            foreach (string id in LibraryIds(libraryRoot))
            {
                PackHeaderFacts facts = CompanionCatalog.ReadPackFacts(Path.Combine(libraryRoot, id, FileName));
                if (facts != null && string.Equals(facts.PackId, packId, StringComparison.Ordinal))
                    found.Add(new PackIndexEntry { TypeId = id, FromLibrary = true, Facts = facts });
            }
            return found;
        }

        /// <summary>
        /// The questions only the user can answer, asked AFTER the plan exists (design 2.3 step 4): a set-aside first
        /// (damaged records only), bound to the record's status and the SHA-256 of its bytes, then the plan made again;
        /// then one question naming every unproven file a write would replace with what was observed in it. Returns the
        /// consent, or null with the refusal in <paramref name="outcome"/>.
        /// </summary>
        internal static CatalogConsent Ask(ref TickInstallPlan plan, Func<TickInstallPlan> replan, string libraryRoot, string display,
            Func<string, bool> ask, TickInstallOutcome outcome)
        {
            if (plan.Busy) { outcome.Refusal = BusyText; return null; }
            if (plan.RecordProblem != null)
            {
                if (plan.SetAsideFile == null)
                {
                    // Round 10 (R9-1): the reason only; the answer's opening says what the app did not do.
                    string readFailure = plan.Record.Status == CatalogRecordStatus.Absent
                        ? "the app found no install record, and " + plan.RecordProblem
                        : "the record of what the app installed for " + display + " could not be read (" + plan.RecordProblem + ")";
                    outcome.Refusal = plan.Record.RecordNameNotAFile || plan.StandInNotAFile
                        ? RecordProblemWithoutFile(plan)
                        : readFailure;
                    return null;
                }
                // The question is asked outside the lease; the yes is bound to the damage as it was seen (the record's
                // status and bytes, the unresolved replace, the conflict marker) and is checked again under the lease.
                string damageSeen = DamageSignature(plan.Entry, libraryRoot);
                if (!ask(SetAsideQuestion(plan, display)))
                {
                    if (plan.Record != null && plan.Record.Status == CatalogRecordStatus.Absent)
                    {
                        outcome.Refusal = "the app found no install record for “" + display + "”, and you kept the file at " + plan.SetAsideFile;
                        return null;
                    }
                    // A record in conflict reads whole, as the question says (round 7, Codex D's review of 9c5d28bb: the
                    // answer to a no called it damaged).
                    outcome.Refusal = plan.Record != null && plan.Record.Status == CatalogRecordStatus.Valid && plan.Record.Conflict
                        ? "the record of what the app installed for " + display + " reads whole, but " + plan.RecordProblem + ", and you kept it"
                        : "the record of what the app installed for " + display + " is damaged (" + plan.RecordProblem + "), and you kept it";
                    return null;
                }
                // What the yes was to, kept for every answer that names the set-aside, through the replan and Execute (round 9,
                // Codex D's review of c9540453, Q1: only the stopped answer had it).
                outcome.SetAsideInConflict = plan.Record != null && plan.Record.Status == CatalogRecordStatus.Valid && plan.Record.Conflict;
                // N-catalog-setaside-result-subject-01 (catfix-1207): with no record, the yes was to the stand-in the question
                // named ("The app found no install record ... a readable file at <name>"), and the answers name it.
                outcome.SetAsideStandIn = plan.Record != null && plan.Record.Status == CatalogRecordStatus.Absent
                    ? plan.Entry + "\\" + plan.SetAsideFile : null;
                string kept;
                string refused;
                string markerLeft;
                bool freshWritten;
                IDisposable lease = AcquireLease(libraryRoot);
                if (lease == null) { outcome.Refusal = BusyText; return null; }
                using (lease)
                {
                    TickInstallPlan now = PlanCore(plan.Entry, plan.Variant, plan.Pack, plan.Members, libraryRoot, null, false);
                    if (now.RecordProblem == null)
                    {
                        // Round 11 (cat10 R11-1): what did not happen to the record the question was about, never "nothing was
                        // set aside": planning in this action may already have kept a displaced backup and marked a conflict.
                        outcome.Refusal = "the record of what the app installed for " + display + " was repaired while you were deciding, so it was not set aside; try again";
                        return null;
                    }
                    // The damage as asked about is compared, held still, by SetAside itself, right before the change.
                    Action<string> race = SetAsideRaceSeam;
                    if (race != null) race(plan.Entry);
                    refused = SetAside(plan.Entry, libraryRoot, plan.SetAsideFile, plan.SetAsideSha, plan.Operation, damageSeen, SetAsideSeams, out kept, out markerLeft, out freshWritten);
                }
                if (refused != null)
                {
                    outcome.Refusal = refused;
                    // Stopped after the fresh record was written (round 7, Codex D's review of 9c5d28bb, F1): the record WAS
                    // set aside, and the answer says so, with the copy's name and what could not be checked.
                    if (freshWritten && kept != null)
                    {
                        outcome.SetAsideAs = plan.Entry + "\\" + kept;
                        outcome.SetAsideStopped = true;
                        return null;
                    }
                    // A copy SetAside made and could not confirm gone is the app's doing, and is said (Codex B's review of
                    // d489e9b7: the pane said nothing was changed).
                    if (kept != null) outcome.SetAsideLeft = plan.Entry + "\\" + kept;
                    return null;
                }
                outcome.SetAsideAs = plan.Entry + "\\" + kept;
                // A conflict marker the set-aside could not move is said, with why (round 6, Codex D's finding D).
                if (markerLeft != null) outcome.MarkerLeft = plan.Entry + "\\" + ConflictFileName + " (" + markerLeft + ")";
                plan = replan();
                // Only a replan that observed the marker can still describe it as present.
                if (outcome.MarkerLeft != null) outcome.MarkerLeftEarlier = !plan.Record.ConflictMarkerPresent;
                if (plan.Busy) { outcome.Refusal = BusyText; return null; }
                if (plan.RecordProblem != null) { outcome.Refusal = plan.RecordProblem; return null; }
            }
            if (plan.Blocked.Count > 0)
            {
                outcome.Refusal = string.Join("; ", plan.Blocked.ToArray());
                return null;
            }
            List<TickWrite> questions = plan.Questions;
            if (questions.Count == 0) return CatalogConsent.None;
            if (!ask(ReplaceQuestion(plan, display)))
            {
                var ids = new List<string>();
                foreach (TickWrite w in questions) ids.Add(w.Shown);
                outcome.Refusal = string.Join(", ", ids.ToArray()) + (ids.Count == 1 ? " was" : " were") + " kept";
                return null;
            }
            return CatalogConsent.To(plan);
        }

        private static string RecordProblemWithoutFile(TickInstallPlan plan)
        {
            if (plan.Record.RecordNameNotAFile)
                return "a folder or other item that is not a plain file occupies the name " + RecordFileName;
            return plan.RecordProblem;
        }

        /// <summary>What makes the entry's record damaged, as it is now: the record's status and bytes, and what is at the
        /// intent and conflict-marker names and bl/c's record name. A set-aside's yes is bound to it.</summary>
        internal static string DamageSignature(string entryId, string libraryRoot)
        {
            CatalogRecordRead read = ReadRecord(entryId, libraryRoot);
            var sb = new StringBuilder();
            sb.Append(read.Status).Append('|').Append(read.Sha).Append('|').Append(read.Conflict).Append('|').Append(read.Reason);
            foreach (string name in new[] { IntentFileName, ConflictFileName, UnreleasedRecordFileName })
            {
                CatalogFileObservation seen;
                try { seen = CatalogFiles.Observe(MemberPath(libraryRoot, entryId, name)); }
                catch (Exception ex) { seen = new CatalogFileObservation { State = CatalogFileState.Unreadable, Reason = ex.Message }; }
                sb.Append('|').Append(name).Append('=').Append(seen.State).Append(':').Append(seen.Hash);
            }
            return sb.ToString();
        }

        internal static string SetAsideQuestion(TickInstallPlan plan, string display)
        {
            bool whole = plan.Record != null && plan.Record.Status == CatalogRecordStatus.Valid && plan.Record.Conflict;
            bool absent = plan.Record != null && plan.Record.Status == CatalogRecordStatus.Absent;
            string recovery = plan.RecoveryActions.Count == 0 ? "" : "\n\n" + string.Join(" ", plan.RecoveryActions);
            string opening;
            if (whole)
                opening = "The record of what the app installed for “" + display + "” reads whole, but " + plan.RecordProblem +
                    ". It still shows which files the app wrote." + recovery;
            else if (absent)
                opening = "The app found no install record for “" + display + "”. It found a readable file at " + plan.SetAsideFile + " instead." + recovery;
            else
                opening = "The record of what the app installed for “" + display + "” is damaged: " + plan.RecordProblem +
                    ". The app cannot tell which files it wrote." + recovery;

            string selected = absent ? plan.SetAsideFile : "the record";
            string question = "\n\nSet " + selected + " aside (it is kept beside the files as " + plan.SetAsideFile +
                ".damaged, or under a numbered name when that one is taken) and go on? ";
            string fresh = whole ? "The app then starts a fresh record that shows none of the files the old one did."
                : "The app then starts a fresh install record.";
            if (absent)
                fresh += " After copying " + plan.SetAsideFile + ", the app removes the original if its bytes still match the copy.";
            fresh += " If a conflict marker is present when the app checks after writing the fresh record, the app sets it aside when it can rename the file. If the marker stays, the app reports it.";
            return opening + question + fresh +
                " Setting the record aside leaves the companion files in place. The app asks before replacing a companion file it cannot show it wrote.";
        }

        internal static string ReplaceQuestion(TickInstallPlan plan, string display)
        {
            var sb = new StringBuilder();
            sb.Append("Updating “").Append(display).Append("” replaces your changes to these files, which the app cannot show it wrote:\n\n");
            foreach (TickWrite w in plan.Questions) sb.Append("- ").Append(w.Shown).Append(" (").Append(w.Observed).Append(")\n");
            sb.Append("\nYour copy of each is kept beside it as a .kept file. Go ahead? If one of them changes before the app gets to it, the update " +
                "stops there and that file is left as it is; a change made at the very moment it is replaced is kept beside it as a .kept file too. " +
                "Another instance of this app waits its turn; another program can still write to these files.");
            return sb.ToString();
        }

        /// <summary>The ids a parseable record names, for the reservation a set-aside carries into the next record
        /// (adopted condition 2). Empty when the record does not parse.</summary>
        private static List<string> ReservationOf(string entryId, string libraryRoot)
        {
            var ids = new List<string>();
            byte[] raw;
            CatalogFileObservation seen;
            try { seen = CatalogFiles.Read(RecordPath(entryId, libraryRoot), MaximumRecordBytes, out raw); }
            catch (Exception) { return ids; }
            if (seen.State != CatalogFileState.Hashed) return ids;
            string reason;
            CatalogInstallRecord record = Validate(new UTF8Encoding(false).GetString(raw).TrimStart((char)0xFEFF), entryId, out reason);
            if (record == null) return ids;
            foreach (string id in record.NamedIds())
                if (!string.Equals(id, entryId, StringComparison.OrdinalIgnoreCase)) ids.Add(id);
            return ids;
        }

        /// <summary>
        /// Set a damaged record aside on the user's yes; the caller holds the lease and has checked the damage again.
        /// Durable before anything is retired (Codex B's round-two review): the damaged bytes are first copied, through
        /// the handle that proves they are the ones asked about, to "&lt;file&gt;.damaged" (-2, -3...); then the entry's
        /// record becomes a FRESH record in one replace (amendment A2's intent first, so a crash is reconciled) that already
        /// carries the reservation (adopted condition 2: every id the old record named whose folder exists, in released[]),
        /// so a helper the old record reserved stays a member whatever the user answers next and after a restart; only then
        /// does bl/c's file or the conflict marker go aside. The fresh record has nothing installed, no rows, and the
        /// operation the plan was for under way. Null, or why the record was not set aside. <paramref name="markerLeft"/>: why a
        /// conflict marker still beside the record after a set-aside stays there (round 6), or null.
        /// <paramref name="freshWritten"/>: the fresh record was written and the copy made, and what is returned is what
        /// the app could no longer check after that (round 7, Codex D's review of 9c5d28bb, F1).
        /// </summary>
        internal static string SetAside(string entryId, string libraryRoot, string file, string consentSha, string operation, string damageSeen,
            CatalogSeams seams, out string kept, out string markerLeft, out bool freshWritten)
        {
            kept = null;
            markerLeft = null;
            freshWritten = false;
            var reservation = new List<string>();
            foreach (string id in ReservationOf(entryId, libraryRoot))
                if (FolderExists(libraryRoot, id)) reservation.Add(id);
            CatalogRecordRead before = ReadRecord(entryId, libraryRoot);
            CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, entryId);
            if (open.Folder == null) return entryId + " " + open.Reason;
            using (CatalogFolder folder = open.Folder)
            {
                byte[] bytes;
                CatalogFileObservation seen = folder.Read(file, MaximumRecordBytes, out bytes);
                if (seen.State != CatalogFileState.Hashed || !string.Equals(seen.Hash, consentSha, StringComparison.OrdinalIgnoreCase))
                    return "the record changed while you were deciding, so it was not set aside";
                for (int n = 1; n <= CatalogFiles.MaximumKept && kept == null; n++)
                {
                    string target = SetAsideName(file, n);
                    CatalogAct copied = folder.WriteIfUnchanged(target, bytes, new CatalogFileObservation { State = CatalogFileState.Absent }, false, null);
                    if (copied.Result == CatalogActResult.Done) kept = target;
                    else if (copied.Result != CatalogActResult.Changed) return "the record could not be kept aside (" + copied + ")";
                }
                if (kept == null) return "no free name to keep the record aside under";
            }
            Action<string> afterCopy = SetAsideCopiedSeam;
            if (afterCopy != null) afterCopy(entryId);
            var fresh = new CatalogInstallRecord { Entry = entryId, Pending = new CatalogPending { Operation = operation == "update" ? "update" : "install" } };
            fresh.Released.AddRange(reservation);
            // Bound through the change (Codex B's review of 80ca4d63): the damage that authorized this set-aside is held
            // still while the record is retired. The intent and the conflict marker, where they exist, are held open against
            // writes and deletes; the whole damage is read once more; only then is the record replaced, itself bound to the
            // bytes the question was about. A repaired or different damage keeps the record as it is, and the copy goes.
            var held = new List<FileStream>();
            string stop;
            RecordGuard guard = null;
            try
            {
                foreach (string name in HeldEvidence(file))
                {
                    try { held.Add(new FileStream(MemberPath(libraryRoot, entryId, name), FileMode.Open, FileAccess.Read, FileShare.Read)); }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                    catch (Exception ex)
                    {
                        if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
                        return Undo(entryId, libraryRoot, ref kept, consentSha, "the record's conflict state could not be held still (" + ex.Message + ")");
                    }
                }
                if (!string.Equals(DamageSignature(entryId, libraryRoot), damageSeen, StringComparison.Ordinal))
                {
                    return Undo(entryId, libraryRoot, ref kept, consentSha, "the record was repaired or changed while you were deciding");
                }
                Action<string> whileHeld = SetAsideHeldSeam;
                if (whileHeld != null) whileHeld(entryId);
                guard = new RecordGuard(entryId, libraryRoot, string.Equals(file, RecordFileName, StringComparison.OrdinalIgnoreCase)
                    ? new CatalogFileObservation { State = CatalogFileState.Hashed, Hash = consentSha } : before.Observation);
                stop = guard.Write(fresh, seams, null);
            }
            finally { foreach (FileStream h in held) h.Dispose(); }
            // Round 11 (cat10 R11-2): a replace that happened and displaced other bytes is said as one: the fresh record was
            // written over the record (RefusalText's stopped answer, with the copy's name), then the guard's reason, which
            // distinguishes a completed replace from one whose outcome it could not confirm.
            if (stop != null && guard.Displaced) { freshWritten = true; return stop; }
            if (stop != null) return stop + "; its copy is kept as " + kept;
            Action<string> afterWrite = SetAsideWrittenSeam;
            if (afterWrite != null) afterWrite(entryId);
            open = CatalogFiles.OpenFolder(libraryRoot, entryId);
            if (open.Folder == null)
            {
                // The copy and the fresh record are done (round 7, Codex D's review of 9c5d28bb, F1: this said only "entry
                // reason", and the answer then said the record was not set aside). Said in words that hold wherever the
                // folder is now: what was done, and what the app could not check or do after it.
                freshWritten = true;
                return "then the app could not open " + entryId + " again (" + open.Reason + "), so it could not check whether a conflict marker " +
                    "is still beside the record" + (string.Equals(file, RecordFileName, StringComparison.OrdinalIgnoreCase) ? ""
                    : ", and it did not remove " + file + ", which it had copied");
            }
            using (CatalogFolder folder = open.Folder)
            {
                if (!string.Equals(file, RecordFileName, StringComparison.OrdinalIgnoreCase))
                {
                    Action<string> retire = SetAsideRetireSeam;
                    if (retire != null) retire(entryId);
                    CatalogAct retired = folder.RemoveIfUnchanged(file, consentSha);
                    if (!retired.Succeeded)
                    {
                        // The selected record changed after it was let go (Codex B's review of 536c5d35): the set-aside is
                        // undone, the fresh record and then the copy each through the handle that proves it is this call's,
                        // and nothing is reported as done. A fresh record another writer changed in the meantime stays, and
                        // so does the copy, and the answer says so.
                        string why = "the unreleased build's record changed while it was being set aside (" + retired + ")";
                        string undone = guard.RemoveIfMine();
                        // Round 11 (cat10 R11-2): a fresh record that stays is a set-aside that happened, said as the stopped
                        // answer says one (the copy by name, the fresh record written), never "was not set aside".
                        freshWritten = undone != null;
                        if (undone != null)
                            return why + ", and the fresh record could not be taken back (" + undone + "); its copy is kept as " + kept;
                        return Undo(entryId, libraryRoot, ref kept, consentSha, why);
                    }
                }
                // The conflict marker goes aside when it can: a plain file, renamed through the handle that proves its bytes,
                // to the first free name. Anything else leaves it, and why is returned in markerLeft (Codex D's review of
                // 5f9d620a, finding D: a marker that was no plain file, a rename that failed, or no free name was passed over
                // in silence while the question promised it went).
                CatalogFileObservation marker = folder.Observe(ConflictFileName);
                if (marker.State != CatalogFileState.Absent)
                {
                    markerLeft = marker.State == CatalogFileState.Hashed ? "no free name to set it aside under" : marker.ToString();
                    if (marker.State == CatalogFileState.Hashed)
                        for (int n = 1; n <= CatalogFiles.MaximumKept; n++)
                        {
                            string target = ConflictFileName + (n == 1 ? ".damaged" : ".damaged-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
                            CatalogAct renamed = folder.RenameIfUnchanged(ConflictFileName, marker.Hash, target);
                            if (renamed.Result == CatalogActResult.Exists) continue;
                            markerLeft = renamed.Succeeded ? null : renamed.Reason.Length > 0 ? renamed.Reason : renamed.Result.ToString();
                            break;
                        }
                }
            }
            return null;
        }

        /// <summary>What a set-aside holds still through the record's replacement: the intent, the conflict marker, and the
        /// selected file itself when it is not the record (bl/c's catalog.pack.json; Codex B's review of 536c5d35).</summary>
        private static List<string> HeldEvidence(string file)
        {
            var names = new List<string> { IntentFileName, ConflictFileName };
            if (!string.Equals(file, RecordFileName, StringComparison.OrdinalIgnoreCase) && !names.Contains(file)) names.Add(file);
            return names;
        }

        /// <summary>The answer of a set-aside undone before its change, <paramref name="why"/> first. It forgets the name of
        /// the copy this call made only when that copy is confirmed gone (removed, or found absent); otherwise it names the
        /// copy left (Codex B's review of ee875b4f). Round 10 (Codex D's review of d937db83,
        /// R9-1): never "nothing was written", which planning's recovery writes in the same action can make false. Round 11
        /// (cat10 R11-1): never "nothing was set aside" either (planning may have kept a displaced backup aside already):
        /// what did not happen to the selected record, and the copy this set-aside made, named, when it is not confirmed gone.</summary>
        private static string Undo(string entryId, string libraryRoot, ref string kept, string sha, string why)
        {
            string left = DropCopy(entryId, libraryRoot, kept, sha);
            if (left != null) return why + ", so the record was not set aside; the copy this set-aside made of it was not confirmed removed: " + left;
            kept = null;
            return why + ", so the record was not set aside";
        }

        /// <summary>Remove the set-aside copy this call made, through the handle that proves it holds the copied bytes. Null
        /// when it is gone (removed, or found absent); otherwise what is left, by name: a copy that changed since it was made
        /// is unverified, one that could not be removed (in use) is still there, and one whose folder could not be opened
        /// (moved, renamed, or refused) is neither verified nor removed, and nothing is said of where it is now (Codex B's
        /// review of feddb663).</summary>
        private static string DropCopy(string entryId, string libraryRoot, string copy, string sha)
        {
            string shown = entryId + "\\" + copy;
            string reason;
            CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, entryId);
            if (open.Folder == null) return "the app could not verify or remove the copy created as " + shown + " (" + open.Reason + ")";
            else
            {
                CatalogAct gone;
                using (CatalogFolder folder = open.Folder) gone = folder.RemoveIfUnchanged(copy, sha);
                if (gone.Succeeded) return null;
                if (gone.Result == CatalogActResult.Changed) return "the copy it made, " + shown + ", was changed since it was made, so it was left there, unverified";
                reason = gone.ToString();
            }
            return "the copy it made is still there as " + shown + " (" + reason + ")";
        }

        /// <summary>Execute after Ask, with what Ask did: a record Ask set aside is reported with Execute's outcome whatever
        /// Execute does, its refusal of a plan that changed included (Codex B's review of d489e9b7: the pane put Execute's
        /// fresh outcome over Ask's and said nothing was changed beside the copy).</summary>
        internal static TickInstallOutcome Execute(TickInstallPlan plan, IDictionary<string, byte[]> bytesByKey, CatalogConsent consent,
            string libraryRoot, string bundledRoot, CatalogSeams seams, TickInstallOutcome asked)
        {
            TickInstallOutcome done = Execute(plan, bytesByKey, consent, libraryRoot, bundledRoot, seams);
            if (asked != null && done.SetAsideAs == null) done.SetAsideAs = asked.SetAsideAs;
            // Round 9 (Codex D's review of c9540453, Q1): and what the set-aside was of, for the error's opening sentence.
            if (asked != null && asked.SetAsideAs != null && done.SetAsideAs == asked.SetAsideAs)
            {
                done.SetAsideInConflict = asked.SetAsideInConflict;
                done.SetAsideStandIn = asked.SetAsideStandIn;
            }
            // Round 10 (Codex D's review of d937db83, Q2): a conflict marker the set-aside could not move, said as what happened
            // then; the marker may be gone by now, so nothing is said of whether the companion is still in conflict.
            if (asked != null && asked.SetAsideAs != null && done.SetAsideAs == asked.SetAsideAs && asked.MarkerLeft != null)
            {
                done.MarkerLeft = asked.MarkerLeft;
                done.MarkerLeftEarlier = true;
            }
            return done;
        }

        /// <summary>Whether the plan may run with <paramref name="consent"/>: no damaged record, nothing unreadable, and
        /// every replace question covered by it, exactly.</summary>
        internal static bool Admit(TickInstallPlan plan, CatalogConsent consent, TickInstallOutcome outcome)
        {
            if (plan.RecordProblem != null)
            {
                if (plan.Record.RecordNameNotAFile || plan.StandInNotAFile)
                    outcome.Refusal = RecordProblemWithoutFile(plan);
                else if (plan.Record.Status == CatalogRecordStatus.Unreadable)
                    outcome.Refusal = "the record of what the app installed could not be read (" + plan.RecordProblem + ")";
                else if (plan.Record.Status == CatalogRecordStatus.Absent)
                    outcome.Refusal = "the app found no install record, and " + (plan.SetAsideFile == null ?
                        plan.RecordProblem : "its folder holds a file at the name " + plan.SetAsideFile);
                else outcome.Refusal = "the record of what the app installed is damaged (" + plan.RecordProblem + ")";
                return false;
            }
            if (plan.Blocked.Count > 0) { outcome.Refusal = string.Join("; ", plan.Blocked.ToArray()); return false; }
            var missing = new List<string>();
            foreach (TickWrite w in plan.Questions) if (consent == null || !consent.Covers(w)) missing.Add(w.Shown);
            if (missing.Count > 0) { outcome.Refusal = string.Join(", ", missing.ToArray()) + " not agreed to"; return false; }
            return true;
        }

        /// <summary>
        /// Carry out an install or update as <paramref name="plan"/> says (design 2.3 step 5): the record checked, then
        /// opened with the operation and its planned ids (earlier rows untouched; a legacy stamp pair migrated in as stamp
        /// rows); each write, helpers first, main last, the stamp after the main, preceded by its callback and then a
        /// check of the record, written by WriteIfUnchanged (the replace intent persisted first) or, for a new helper
        /// folder, CompanionManagerBridge.CreateTypeFile, read back, its row appended and the record written; then the drops as
        /// an uninstall removes; then the commit. A change or failure stops with the operation open; the next attempt
        /// finishes it. Finally the pack index names every member whose winner is another copy (Shadowed).
        /// </summary>
        internal static TickInstallOutcome Execute(TickInstallPlan plan, IDictionary<string, byte[]> bytesByKey, CatalogConsent consent,
            string libraryRoot, string bundledRoot, CatalogSeams seams)
        {
            var outcome = new TickInstallOutcome { Entry = plan.Entry };
            if (!Admit(plan, consent, outcome)) return outcome;
            // Round 4: outside the try, so its finally can check the record against the one this operation last saved.
            RecordGuard guard = null;
            IDisposable lease = AcquireLease(libraryRoot);
            if (lease == null) { outcome.Refusal = BusyText; return outcome; }
            try
            {
                // Under the lease the plan is made again from the files as they are now. Any difference from the plan the
                // user approved (the record, a write's observation, a drop, a folder that appeared) needs a new decision.
                TickInstallPlan now = PlanCore(plan.Entry, plan.Variant, plan.Pack, plan.Members, libraryRoot, bundledRoot, false);
                if (!string.Equals(now.Signature, plan.Signature, StringComparison.Ordinal))
                {
                    // Round 10 (Codex D's review of d937db83, R9-1): the reason only, never "so nothing was written": a
                    // set-aside before it in the same action wrote a copy and a fresh record. The answer's opening says the
                    // boundary that holds.
                    outcome.Refusal = "your companion library changed since the plan was made; try again";
                    return outcome;
                }
                outcome.Left.AddRange(plan.Recovered);
                outcome.Left.AddRange(plan.Left);
                guard = new RecordGuard(plan.Entry, libraryRoot, plan.Record.Observation);
                Step(seams, "execute:check:" + plan.Entry);
                string stop = guard.Check();
                // Round 10 (R9-1): only the operation that stopped, never "nothing was written".
                outcome.RecordChangedBeforeWriting = stop != null;
                if (stop != null) { outcome.Error = stop + ", so the app stopped before writing any of the companion's files"; return outcome; }
                Directory.CreateDirectory(CompanionProvenance.SafeLibraryDirectory(plan.Entry, libraryRoot));
                CatalogInstallRecord record = plan.ValidRecord != null ? plan.ValidRecord.Clone() : new CatalogInstallRecord { Entry = plan.Entry };
                if (plan.ValidRecord == null) foreach (CatalogWrittenRow r in plan.LegacyRows) record.Written.Add(r.Clone());
                var pending = new CatalogPending { Operation = plan.Operation };
                foreach (TickWrite w in plan.Writes)
                    if (w.Name == FileName) pending.Planned.Add(new CatalogPackFile { Key = w.Key, Id = w.Id, Sha256 = w.NewSha });
                if (record.Pending != null)
                    foreach (CatalogPackFile p in record.Pending.Planned)
                    {
                        bool again = false;
                        foreach (CatalogPackFile q in pending.Planned) if (string.Equals(q.Id, p.Id, StringComparison.OrdinalIgnoreCase)) again = true;
                        if (!again) pending.Planned.Add(p.Clone());
                    }
                record.Pending = pending;
                Step(seams, "open");
                stop = guard.Write(record, seams, outcome.Left);
                if (stop != null) { outcome.Error = stop; return outcome; }

                var order = new List<TickWrite>();
                foreach (TickWrite w in plan.Writes) if (!string.Equals(w.Id, plan.Entry, StringComparison.OrdinalIgnoreCase)) order.Add(w);
                foreach (TickWrite w in plan.Writes) if (string.Equals(w.Id, plan.Entry, StringComparison.OrdinalIgnoreCase) && w.Name == FileName) order.Add(w);
                foreach (TickWrite w in plan.Writes) if (w.Name == StampFileName) order.Add(w);
                foreach (TickWrite w in order)
                {
                    if (w.Step == TickStep.Keep) continue;
                    BeforeAct(seams, "write", w.File);
                    stop = guard.Check();
                    if (stop != null) { outcome.Error = stop + "; " + w.Shown + " was not written"; return outcome; }
                    Step(seams, "write:" + (w.Name == FileName ? w.Id : w.File));
                    // The stamp is the hash of the downloaded main member's bytes (what the download verified), as master's.
                    byte[] bytes = w.Name == FileName ? bytesByKey[w.Key] : StampBytes(CompanionProvenance.HashBytes(bytesByKey[plan.MainKey]));
                    stop = WriteOne(plan, w, bytes, record, guard, libraryRoot, bundledRoot, seams, outcome);
                    if (stop != null) { outcome.Error = stop; return outcome; }
                }

                var givenUp = new List<string>();
                foreach (string id in plan.DropIds)
                {
                    stop = RemoveRows(id, plan.Removals, record, guard, seams, outcome, givenUp, null);
                    if (stop != null) { outcome.Error = stop; return outcome; }
                    // A dropped folder's remaining rows are of files that changed since the app wrote them: given up with the
                    // folder, which stays a member of the entry (released) while it exists.
                    if (record.Written.RemoveAll(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) > 0)
                    {
                        if (!givenUp.Contains(id)) givenUp.Add(id);
                        stop = guard.Write(record, seams, outcome.Left);
                        if (stop != null) { outcome.Error = stop; return outcome; }
                    }
                    CatalogAct emptied = CatalogFiles.RemoveFolderIfEmpty(libraryRoot, id);
                    if (emptied.Result != CatalogActResult.Done && emptied.Result != CatalogActResult.AlreadyAbsent) givenUp.Add(id);
                    string droppedKey = id;
                    if (plan.ValidRecord != null && plan.ValidRecord.Installed != null)
                        foreach (CatalogPackFile m in plan.ValidRecord.Installed.Members)
                            if (string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)) droppedKey = m.Key;
                    outcome.DroppedKeys.Add(droppedKey);
                }

                BeforeAct(seams, "commit", plan.Entry + "/" + RecordFileName);
                stop = guard.Check();
                if (stop != null) { outcome.Error = stop + "; the update was not committed"; return outcome; }
                Step(seams, "commit");
                record.Installed = new CatalogInstalled { Variant = plan.Variant, Pack = plan.Pack };
                foreach (TickWrite w in plan.Writes)
                    if (w.Name == FileName) record.Installed.Members.Add(new CatalogPackFile { Key = w.Key, Id = w.Id, Sha256 = w.NewSha });
                var released = new List<string>(record.Released);
                released.AddRange(plan.Reservation);
                released.AddRange(givenUp);
                foreach (CatalogPackFile p in record.Pending.Planned)
                    if (!plan.WritesId(p.Id)) released.Add(p.Id);
                record.Released.Clear();
                foreach (string id in released)
                {
                    if (plan.WritesId(id) || record.Released.Contains(id)) continue;
                    bool dup = false;
                    foreach (string r in record.Released) if (string.Equals(r, id, StringComparison.OrdinalIgnoreCase)) dup = true;
                    if (!dup && FolderExists(libraryRoot, id)) record.Released.Add(id);
                }
                record.Pending = null;
                stop = guard.Write(record, seams, outcome.Left);
                if (stop != null) { outcome.Error = stop; return outcome; }
                outcome.Complete = true;

                if (plan.Pack.Length > 0)
                {
                    CompanionPackIndex index = CompanionCatalog.PackIndexFrom(libraryRoot, bundledRoot);
                    foreach (TickWrite w in plan.Writes)
                    {
                        if (w.Name != FileName) continue;
                        PackIndexEntry winner = index.Find(plan.Pack, w.Key);
                        if (winner != null && !string.Equals(winner.TypeId, w.Id, StringComparison.OrdinalIgnoreCase))
                            outcome.Shadowed.Add(w.Key + ": " + winner.TypeId);
                    }
                }
            }
            catch (Exception ex) { outcome.Error = ex.Message; }
            finally
            {
                // Round 4 (Codex G's review of b781bbcd, F-D07): checked under the lease, on every way out of the operation.
                SettlePromise(outcome, guard);
                lease.Dispose();
            }
            return outcome;
        }

        /// <summary>Round 4 (Codex G's review of b781bbcd, F-D07), reworded in round 5: <see cref="TickInstallOutcome.ProvenWrite"/>
        /// says the record already shows the bytes written, and <see cref="TickInstallOutcome.UnrecordedWrite"/> that the record
        /// does not show the write. Both describe the record as this operation last saved it (<see cref="RecordGuard.Saved"/>),
        /// never what a save found there instead, so each stands only while the record on disk, looked at as the operation stops,
        /// is still that one. Otherwise (another program changed it, it is past the record's 1 MiB bound, or it could not be
        /// read) the file is said as <see cref="TickInstallOutcome.ChangedRecordWrite"/>. The look is the record's own bounded
        /// read (<see cref="MaximumRecordBytes"/>, as ReadRecord), so a substituted oversized record is refused unread. Never
        /// throws: what cannot be observed is not confirmed.</summary>
        private static void SettlePromise(TickInstallOutcome outcome, RecordGuard guard)
        {
            if (outcome.ProvenWrite == null && outcome.UnrecordedWrite == null) return;
            bool confirmed;
            byte[] seenBytes;
            try { confirmed = guard != null && CatalogFiles.Read(guard.Path, MaximumRecordBytes, out seenBytes).SameAs(guard.Saved); }
            catch (Exception) { confirmed = false; }
            if (confirmed) return;
            // A repair's "already shows": the row it named may be gone.
            if (outcome.ProvenWrite != null) { outcome.ChangedRecordWrite = outcome.ProvenWrite; outcome.ProvenWrite = null; }
            // A first write's "could not record": the record may now show the very bytes written.
            if (outcome.UnrecordedWrite != null) { outcome.ChangedRecordWrite = outcome.UnrecordedWrite; outcome.UnrecordedWrite = null; }
        }

        private static bool FolderExists(string libraryRoot, string id)
        {
            CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, id);
            if (open.Folder != null) { open.Folder.Dispose(); return true; }
            return open.Result != CatalogActResult.AlreadyAbsent;
        }

        /// <summary>One write of <see cref="Execute"/>. Null, or why the operation stops (its row and record state
        /// settled first).</summary>
        private static string WriteOne(TickInstallPlan plan, TickWrite w, byte[] bytes, CatalogInstallRecord record, RecordGuard guard,
            string libraryRoot, string bundledRoot, CatalogSeams seams, TickInstallOutcome outcome)
        {
            string sha = CompanionProvenance.HashBytes(bytes);
            CatalogAct act;
            bool intent = false;
            if (w.Step == TickStep.Create && w.Name == FileName && !string.Equals(w.Id, plan.Entry, StringComparison.OrdinalIgnoreCase) &&
                !FolderExists(libraryRoot, w.Id))
            {
                // A new helper folder: published by one directory move, which refuses a folder that appeared meanwhile.
                string error;
                if (!CompanionManagerBridge.CreateTypeFile(bundledRoot, libraryRoot, w.Id, bytes, out error))
                    return w.Shown + " was not written: " + error;
                CatalogFileObservation back = CatalogFiles.Observe(MemberPath(libraryRoot, w.Id, FileName));
                act = back.State == CatalogFileState.Hashed && back.Hash == sha
                    ? CatalogFiles.Act(CatalogActResult.Done, back, "")
                    : CatalogFiles.Act(CatalogActResult.Changed, back, w.Shown + " does not read back as the bytes written (now " + back + ")");
            }
            else
            {
                if (w.Step == TickStep.Create && !FolderExists(libraryRoot, w.Id))
                    Directory.CreateDirectory(CompanionProvenance.SafeLibraryDirectory(w.Id, libraryRoot));
                CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, w.Id);
                if (open.Folder == null) return w.Id + " " + open.Reason;
                using (CatalogFolder folder = open.Folder)
                {
                    var hooks = new CatalogWriteHooks
                    {
                        BeforeReplace = delegate (CatalogReplaceIntent i)
                        {
                            record.Pending.Replacing.Add(new CatalogReplacingRow
                            {
                                File = w.File, Backup = i.Backup, OldSha256 = i.Expected.Hash, NewSha256 = i.NewSha, OldProof = w.Proven ? "row" : "approved",
                            });
                            intent = true;
                            string persisted = guard.Write(record, seams, outcome.Left);
                            if (persisted != null) throw new IOException(persisted);
                        },
                        AfterReplace = delegate (string target) { Step(seams, "replace:after:" + w.File); },
                    };
                    if (seams != null && seams.WriteRace != null) hooks.Race = seams.WriteRace;
                    act = folder.WriteIfUnchanged(w.Name, bytes, w.Observed, w.Proven, hooks);
                }
            }
            if (act.Kept != null)
                outcome.Left.Add(new CatalogLeft
                {
                    Path = w.Id + "\\" + act.Kept,
                    Reason = act.KeptUnverified ? CatalogLeftReason.Unreadable : CatalogLeftReason.YourCopy,
                    Detail = act.KeptUnverified ? "the app could not verify it" : "",
                });
            if (act.Result == CatalogActResult.Done)
            {
                // Round 3 (Codex G's review of c0e703ee): a repair that created again the very bytes a row of the saved record
                // already proves (PlanWrite plans Create for a removed file whatever its row says) leaves that row in force
                // while this save writes nothing, and the answer says the record already shows those bytes (round 5: that fact
                // only, never what the next attempt keeps).
                bool provenBefore = !intent && string.Equals(ProvenSha(record, w.File), sha, StringComparison.OrdinalIgnoreCase);
                record.Pending.Replacing.RemoveAll(r => string.Equals(r.File, w.File, StringComparison.OrdinalIgnoreCase));
                record.Written.RemoveAll(r => string.Equals(r.File, w.File, StringComparison.OrdinalIgnoreCase));
                record.Written.Add(new CatalogWrittenRow { File = w.File, Sha256 = sha, Proof = "write" });
                // N-catalog-unrecorded-write-promise-01 (catfix-1207): a file this write created, with no replace intent kept, is
                // unproven until its row is saved; a stop before that (a fault, or a save that failed) must not be answered
                // with "What was done is recorded", because the record does not show the write.
                if (!intent) { if (provenBefore) outcome.ProvenWrite = w.Shown; else outcome.UnrecordedWrite = w.Shown; }
                Step(seams, "record:after-write:" + (w.Name == FileName ? w.Id : w.File));
                string persisted;
                try { persisted = guard.Write(record, seams, outcome.Left); }
                catch
                {
                    // Round 3: a save that threw once the record was replaced (at its after-replace step) may have left the
                    // record holding the row, so the row is neither said to be left out nor said to be recorded. Round 5: the
                    // replace was this operation's own, so it is said as one that cannot be told, not as the changed record
                    // SettlePromise would find (Saved is not moved by a replace that threw).
                    if (!intent && !guard.Unwritten) { outcome.UnrecordedWrite = null; outcome.ProvenWrite = null; outcome.UnconfirmedWrite = w.Shown; }
                    throw;
                }
                if (persisted != null)
                {
                    // Round 2: only a save that certainly wrote nothing leaves the row out of the record. A record written
                    // with the row (its displaced bytes kept) records it; one that cannot be told is said as that.
                    if (!intent && !guard.Unwritten)
                    {
                        outcome.UnrecordedWrite = null;
                        outcome.ProvenWrite = null;
                        if (guard.Committed) outcome.RecordedWrite = w.Shown;
                        else outcome.UnconfirmedWrite = w.Shown;
                    }
                    return persisted;
                }
                outcome.UnrecordedWrite = null;
                outcome.ProvenWrite = null;
                if (!outcome.Written.Contains(w.Id) && w.Name == FileName) outcome.Written.Add(w.Id);
                return null;
            }
            // Not written, or not accounted for: the replace intent goes, and on a conflict the row for that file goes too
            // (amendment A7: no stale row may prove the canonical bytes or a later restore of the old ones).
            int cleared = record.Pending.Replacing.RemoveAll(r => string.Equals(r.File, w.File, StringComparison.OrdinalIgnoreCase));
            int dropped = act.Result == CatalogActResult.Conflict
                ? record.Written.RemoveAll(r => string.Equals(r.File, w.File, StringComparison.OrdinalIgnoreCase)) : 0;
            if (intent || cleared > 0 || dropped > 0) guard.Write(record, seams, outcome.Left);
            return w.Shown + ": " + act;
        }

        /// <summary>The removals in one folder (design 2.2 step 5): each row's file removed through the handle that proves
        /// its hash. A scheduled main that is removable or already gone notifies the screen, then rechecks the record. Done or
        /// already gone drops the row; Changed gives it up (the folder is released, the file listed); in use or unreadable
        /// keeps the row, lists the file and stops.</summary>
        private static string RemoveRows(string id, List<TickRemoval> removals, CatalogInstallRecord record, RecordGuard guard, CatalogSeams seams,
            TickInstallOutcome outcome, List<string> givenUp, HashSet<string> attempted)
        {
            var mine = new List<TickRemoval>();
            foreach (TickRemoval r in removals) if (string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase)) mine.Add(r);
            if (mine.Count == 0) return null;
            mine.Sort(delegate (TickRemoval a, TickRemoval b) { return (a.Name == FileName ? 0 : 1).CompareTo(b.Name == FileName ? 0 : 1); });
            bool changed = false;
            string stop = null;
            CatalogFolderOpen open = CatalogFiles.OpenFolder(guard.Root, id);
            if (open.Result == CatalogActResult.AlreadyAbsent)
            {
                if (seams?.BeforeTypeRemoved != null && mine.Exists(r => string.Equals(r.Name, FileName, StringComparison.OrdinalIgnoreCase)))
                {
                    stop = RetireAbsentMain(id, guard, seams, () => !FolderExists(guard.Root, id));
                    if (stop != null) return stop + "; nothing more was removed";
                }
                foreach (TickRemoval r in mine) record.Written.RemoveAll(w => string.Equals(w.File, r.File, StringComparison.OrdinalIgnoreCase));
                string gone = guard.Write(record, seams, outcome.Left);
                return gone;
            }
            if (open.Folder == null) return id + " " + open.Reason;
            using (CatalogFolder folder = open.Folder)
                foreach (TickRemoval r in mine)
                {
                    BeforeAct(seams, "remove", r.File);
                    stop = guard.Check();
                    if (stop != null) { stop += "; nothing more was removed"; break; }
                    Step(seams, "remove:" + id);
                    if (attempted != null) attempted.Add(r.File);
                    // An edited or held companion stays on screen even when its stamp can be removed. Notify only
                    // after the main's exclusive delete-capable handle proves its bytes; recheck the record before
                    // deleting through that same handle in case the callback changed it.
                    Func<string> beforeDelete = null;
                    if (string.Equals(r.Name, FileName, StringComparison.OrdinalIgnoreCase) && seams?.BeforeTypeRemoved != null)
                        beforeDelete = delegate { BeforeTypeRemoved(seams, id); return stop = guard.Check(); };
                    CatalogAct act = folder.RemoveIfUnchanged(r.Name, r.Sha256, beforeDelete);
                    if (beforeDelete != null && act.Result == CatalogActResult.AlreadyAbsent)
                        stop = RetireAbsentMain(id, guard, seams, () => folder.Read(r.Name, 0, out _).State == CatalogFileState.Absent);
                    if (stop != null)
                    {
                        if (attempted != null) attempted.Remove(r.File);
                        stop += "; nothing more was removed";
                        break;
                    }
                    if (act.Succeeded)
                    {
                        record.Written.RemoveAll(w => string.Equals(w.File, r.File, StringComparison.OrdinalIgnoreCase));
                        changed = true;
                        if (act.Result == CatalogActResult.Done && !outcome.Removed.Contains(id)) outcome.Removed.Add(id);
                    }
                    else if (act.Result == CatalogActResult.Changed)
                    {
                        record.Written.RemoveAll(w => string.Equals(w.File, r.File, StringComparison.OrdinalIgnoreCase));
                        changed = true;
                        if (!givenUp.Contains(id)) givenUp.Add(id);
                        outcome.Left.Add(new CatalogLeft { Path = id + "\\" + r.Name, Reason = CatalogLeftReason.Changed });
                    }
                    else if (act.Result == CatalogActResult.ReadOnly)
                    {
                        outcome.Left.Add(new CatalogLeft { Path = id + "\\" + r.Name, Reason = CatalogLeftReason.ReadOnly });
                        stop = id + "\\" + r.Name + " is " + CatalogFiles.ReadOnlyRemovalReason;
                        break;
                    }
                    else
                    {
                        outcome.Left.Add(act.Result == CatalogActResult.InUse
                            ? new CatalogLeft { Path = id + "\\" + r.Name, Reason = CatalogLeftReason.InUse }
                            : act.Result == CatalogActResult.NotAFile
                                ? new CatalogLeft { Path = id + "\\" + r.Name, Reason = CatalogLeftReason.Link }
                                : new CatalogLeft { Path = id + "\\" + r.Name, Reason = CatalogLeftReason.Unreadable, Detail = act.Reason });
                        stop = id + "\\" + r.Name + " " + LeftText(act.Result == CatalogActResult.InUse ? CatalogLeftReason.InUse : CatalogLeftReason.Unreadable, act.Reason);
                        break;
                    }
                }
            if (changed)
            {
                string persisted = guard.Write(record, seams, outcome.Left);
                if (persisted != null) return persisted;
            }
            return stop;
        }

        // An absent name has no handle to hold. Recheck it at the callback and before giving up its row, so a
        // replacement that arrives during retirement is left alone with the record still available for a retry.
        private static string RetireAbsentMain(string id, RecordGuard guard, CatalogSeams seams, Func<bool> stillAbsent)
        {
            string stop = guard.Check();
            if (stop != null) return stop;
            string changed = id + "\\" + FileName + " could no longer be confirmed absent";
            if (!stillAbsent()) return changed;
            BeforeTypeRemoved(seams, id);
            stop = guard.Check();
            return stop ?? (stillAbsent() ? null : changed);
        }

        // ---- uninstall and cancel (design 2.2, 2.4, amendment A6) -----------------------------------------------------

        /// <summary>Uninstall a catalog-installed companion under the rule. A member card routes to its main entry. Damaged:
        /// no question, nothing removed, everything listed. Otherwise one question (via <paramref name="ask"/>), then the
        /// proven files removed (helpers first, the main file, then its stamp), every other file listed, empty folders
        /// removed, and the record removed only when every folder it names is gone (else it stays as a tombstone).
        /// Returns NotCatalog for a folder the rule does not cover: the caller runs master's Uninstall.</summary>
        internal static TickInstallOutcome Uninstall(string id, string display, string libraryRoot, Func<string, bool> ask, CatalogSeams seams)
        {
            return Remove(id, display, libraryRoot, ask, seams, "uninstall", null);
        }

        /// <summary>Cancel an unfinished install, or Clear a tombstone (design 2.4, A6): the same pipeline as uninstall,
        /// with no question and no catalog. Damaged or set aside: nothing removed, the card stays. Bound to the card it
        /// came from (N-audit-1201-F-C36, round 2): <paramref name="token"/> is that card's
        /// <see cref="CatalogUnfinished.Token"/>, and an entry that is no longer what the card showed is refused with
        /// <see cref="StaleCardText"/>. Only an operation still unfinished is finished: an update left pending is refused
        /// with <see cref="UpdatePendingText"/>, and a record with nothing pending (a completed install) with
        /// <see cref="InstalledText"/>; the companion is installed, and only an Uninstall, which asks, may remove it.</summary>
        internal static TickInstallOutcome Cancel(string id, string token, string libraryRoot, CatalogSeams seams)
        {
            return Remove(id, id, libraryRoot, null, seams, "cancel", token);
        }

        /// <summary>
        /// What a card of <see cref="UnfinishedInstalls"/> was built from, as it is now (N-audit-1201-F-C36, round 2): the
        /// entry's record as read (its status and the SHA-256 of its bytes, so the operation it has under way with every
        /// planned id, replace and written row) and the record-family names in its folder. A cancel compares it under the
        /// lease before anything else, so a card that outlived what it showed (its install finished or was removed and
        /// made again by another writer meanwhile, or the folder changed) removes nothing. A state byte for byte the same
        /// as the one shown is what the card showed, so its cancel goes on. Round 3: the token is the card's as
        /// <see cref="UnfinishedInstalls"/> builds it now, so it binds the state the card displays and the action that
        /// goes with it; an entry that now shows another card (an unfinished install whose main file went, so its card is
        /// Damaged; a folder of temporaries that gained a note) or none refuses the card it was. NoCard when none is listed.
        /// </summary>
        internal static string CardToken(string entryId, string libraryRoot)
        {
            // N-catalog-card-token-library-scan-01 (catfix-1207): the selected card alone, built as StayingFor builds it, never
            // the whole library's list, which read every record and hashed every other companion's main file on the UI thread
            // (under the lease, for Cancel). The same card for the same entry; NoCard for an id that is not a safe one, for no
            // library, and for a folder removed since the card was built (its listing is empty, so no card is made).
            if (!SecureDownload.IsSafeId(entryId) || string.IsNullOrEmpty(libraryRoot)) return NoCard;
            List<CatalogUnfinished> shown = UnfinishedInstalls(libraryRoot, entryId, ReadRecord(entryId, libraryRoot));
            return shown.Count == 0 ? NoCard : shown[0].Token;
        }

        /// <summary>Self-test only: called with each id <see cref="UnfinishedInstalls(string)"/> looks at, before its record is
        /// read and its main file observed, so a case can count what a token check opens. Null in the product.</summary>
        internal static Action<string> UnfinishedLookSeam;

        /// <summary>The token of an entry no card lists (a completed install, a plain folder).</summary>
        internal const string NoCard = "no card";

        private static string TokenOf(CatalogRecordRead read, List<string> family)
        {
            var sb = new StringBuilder();
            sb.Append(read.Status).Append('|').Append(read.Sha ?? "");
            if (family == null) sb.Append("|unlisted");
            else
            {
                List<string> names = family.ConvertAll(n => n.ToLowerInvariant());
                names.Sort(StringComparer.Ordinal);
                foreach (string name in names) sb.Append('|').Append(name);
            }
            return sb.ToString();
        }

        /// <summary>Why a cancel removes nothing for an update that did not finish (N-audit-1201-F-C36).</summary>
        internal static string UpdatePendingText(string entry)
        {
            // N-catalog-pending-update-completion-copy-01 (hostfu-1209): what each action does, with no promise that the next
            // Update finishes (it can stop again).
            return "an update of “" + entry + "” did not finish and a cancel never uninstalls a companion; Update tries the update again, and Uninstall removes the companion";
        }

        /// <summary>Why a cancel removes nothing for an entry with nothing unfinished (N-audit-1201-F-C36, round 2).</summary>
        internal static string InstalledText(string entry)
        {
            return "“" + entry + "” is installed and nothing of it is unfinished, so there is nothing to cancel; Uninstall removes it, and asks first";
        }

        /// <summary>Why a cancel removes nothing for a card that outlived what it showed (N-audit-1201-F-C36, round 2).</summary>
        internal static string StaleCardText(string entry)
        {
            return "“" + entry + "” changed since its card was shown, so that card's removal no longer applies; the list now shows it as it is";
        }

        private static TickInstallOutcome Remove(string id, string display, string libraryRoot, Func<string, bool> ask, CatalogSeams seams, string operation,
            string token)
        {
            var outcome = new TickInstallOutcome { Entry = id };
            IDisposable lease = AcquireLease(libraryRoot);
            if (lease == null) { outcome.Refusal = BusyText; return outcome; }
            try
            {
                bool cancel = string.Equals(operation, "cancel", StringComparison.Ordinal);
                // A cancel acts for the card it came from (N-audit-1201-F-C36, round 2), so the entry must still be what
                // that card showed: looked at under the lease, before recovery changes anything.
                if (cancel && !string.Equals(CardToken(id, libraryRoot), token, StringComparison.Ordinal))
                {
                    outcome.Refusal = StaleCardText(id);
                    return outcome;
                }
                RemovalSurvey survey = SurveyRemoval(id, libraryRoot, seams, outcome, true);
                if (survey == null) return outcome;
                // A cancel finishes what an interrupted install or removal started; it never uninstalls a companion an
                // update left pending (N-audit-1201-F-C36). That record still holds every row of the committed install,
                // the main file's included, so a cancel would remove the installed companion with no question. Decided
                // here, under the lease and after recovery, from the record as it is now.
                if (cancel && survey.Record.Pending != null &&
                    string.Equals(survey.Record.Pending.Operation, "update", StringComparison.Ordinal))
                {
                    outcome.Refusal = UpdatePendingText(survey.Entry);
                    return outcome;
                }
                // Nor does it remove a companion whose install finished (round 2): only an operation still unfinished, a
                // tombstone's Clear, or a folder of nothing but the record family's own temporary files.
                if (cancel && survey.Record.Pending == null && !survey.Record.IsTombstone && !survey.Leftovers)
                {
                    outcome.Refusal = InstalledText(survey.Entry);
                    return outcome;
                }
                if (ask != null)
                {
                    // The question is asked outside the lease (a modal dialog need not hold it); under the lease again,
                    // everything the question showed is looked at again, and any difference removes nothing.
                    lease.Dispose();
                    lease = null;
                    if (!ask(UninstallQuestion(display, survey.Entry, outcome.RoutedFrom, survey.MainLeft, survey.Before, libraryRoot)))
                    {
                        outcome.Refusal = "you kept it";
                        return outcome;
                    }
                    lease = AcquireLease(libraryRoot);
                    if (lease == null) { outcome.Error = BusyText; return outcome; }
                    RemovalSurvey again = SurveyRemoval(id, libraryRoot, seams, new TickInstallOutcome { Entry = id }, false);
                    if (again == null || !string.Equals(again.Signature, survey.Signature, StringComparison.Ordinal))
                    {
                        outcome.Error = "your companion library changed while you were deciding, so nothing was removed";
                        return outcome;
                    }
                }
                ActRemoval(survey, libraryRoot, seams, operation, outcome);
            }
            catch (Exception ex) { outcome.Error = ex.Message; }
            finally { if (lease != null) lease.Dispose(); }
            return outcome;
        }

        /// <summary>What an uninstall or cancel would do, as looked at under the lease: the entry (a member card routed to
        /// its main entry), its record, the proven files to remove and everything left with its reason. Null when there is
        /// nothing to act on, with <paramref name="outcome"/> saying why (NotCatalog, Damaged with its listing, or an
        /// error). With <paramref name="reconcile"/> an unresolved replace is settled first.</summary>
        private static RemovalSurvey SurveyRemoval(string id, string libraryRoot, CatalogSeams seams, TickInstallOutcome outcome, bool reconcile)
        {
            CatalogEntryKind kind = KindOf(id, libraryRoot);
            if (kind.Kind == CatalogKind.NotCatalog) { outcome.NotCatalog = true; return null; }
            string entry = kind.Kind == CatalogKind.Member ? kind.Entry : id;
            if (kind.Kind == CatalogKind.Member) { outcome.RoutedFrom = id; outcome.Entry = entry; }
            // An unresolved replace is settled first (amendments A2, A7); the durable conflict marker is never settled
            // here. What is damaged after that removes nothing.
            if (reconcile && !HasConflictMarker(entry, libraryRoot))
            {
                string unsettled = Reconcile(entry, libraryRoot, seams, outcome.Left, outcome.RecoveryActions);
                if (unsettled != null) { outcome.Error = unsettled; return null; }
            }
            // ONE read of the record decides what the entry is, and a damaged outcome's flag, reason and list
            // (N-audit-1201-F-C36, round 5: the flag and the list each read it again, and a record that changed in between
            // gave a heading and a list from two different records).
            CatalogRecordRead entryRead = ReadRecord(entry, libraryRoot);
            kind = KindOfRead(entry, libraryRoot, entryRead);
            if (kind.Kind == CatalogKind.Damaged)
            {
                // A folder with no record and nothing but the record family's own temporary files is not damaged: it is
                // what a killed first record write, or an uninstall before N-audit-1201-F-C45, left (round 2). Those go,
                // and the folder with them; anything else beside them keeps it damaged.
                List<TickRemoval> leftovers = LeftoverTemporaries(libraryRoot, entry);
                if (leftovers != null)
                {
                    Step(seams, "leftovers:surveyed:" + entry);
                    // The record as LeftoverTemporaries proved it: absent (round 3). Read again here, a record another program
                    // restored meanwhile became what the RecordGuard expects, and the removal took it as its own.
                    var proven = new CatalogRecordRead { Status = CatalogRecordStatus.Absent };
                    var only = new RemovalSurvey { Entry = entry, Read = proven, Leftovers = true };
                    only.Record = new CatalogInstallRecord { Entry = entry };
                    only.Named.Add(entry);
                    only.Temporaries.AddRange(leftovers);
                    var leftSig = new StringBuilder(entry.ToLowerInvariant() + "|leftovers|" + only.Read.Status);
                    foreach (TickRemoval t in leftovers) leftSig.Append("\nT ").Append(t.Name.ToLowerInvariant()).Append('|').Append(t.Sha256);
                    only.Signature = leftSig.ToString();
                    return only;
                }
                Step(seams, "survey:damaged:" + entry);
                outcome.Damaged = true;
                outcome.DamagedReason = kind.ReadableStandIn == null ? kind.Reason : "its folder holds a file at the name " + kind.ReadableStandIn;
                // A record that reads whole is damaged only by an unresolved replace (KindOf), and still proves which files
                // the app wrote in every folder it names (N-audit-1201-F-C36, round 4: every other file was called one the
                // app cannot show it wrote, and other folders unidentifiable). The list is Show what stays' list for every
                // damaged record (round 5: one rule per item), from the read the flag and the reason came from.
                outcome.RecordInConflict = entryRead.Status == CatalogRecordStatus.Valid;
                // Round 10 (Codex D's review of d937db83): read failure, not damage, is said as that.
                outcome.RecordNotRead = entryRead.Status == CatalogRecordStatus.Unreadable;
                // Round 11 (cat10 R11-4 a): and no record at all is said as what was observed.
                outcome.RecordAbsent = entryRead.Status == CatalogRecordStatus.Absent;
                List<CatalogLeft> stays = StayingOf(entry, libraryRoot, entryRead, kind);
                // What recovery kept above is in that list as it is now: listed once (round 5: twice, its line from the
                // recovery and again from the list).
                outcome.Left.RemoveAll(l => stays.Exists(s => string.Equals(s.Path, l.Path, StringComparison.OrdinalIgnoreCase)));
                outcome.Left.AddRange(stays);
                MainStillThere(libraryRoot, entry, outcome);
                return null;
            }

            // The survey is built from the read that classified the entry, never from a second one (Codex D's review of
            // 5f9d620a, finding A: a second read could disagree with the decision, a conflict included, and the removal then
            // acted on a snapshot the classification would have refused). A record that changed since is the guard's to
            // refuse, and a conflict that appeared since is looked at again, both in ActRemoval before anything is removed.
            Step(seams, "survey:classified:" + entry);
            var survey = new RemovalSurvey { Entry = entry, Read = entryRead };
            survey.Record = survey.Read.Status == CatalogRecordStatus.Valid ? survey.Read.Record.Clone() : null;
            List<CatalogWrittenRow> rows = survey.Record != null ? survey.Record.Written : LegacyRecord(entry, libraryRoot);
            if (survey.Record == null)
            {
                survey.Record = new CatalogInstallRecord { Entry = entry, Installed = new CatalogInstalled { Variant = "classic" } };
                CatalogFileObservation main = CatalogFiles.Observe(MemberPath(libraryRoot, entry, FileName));
                survey.Record.Installed.Members.Add(new CatalogPackFile { Key = "", Id = entry, Sha256 = main.State == CatalogFileState.Hashed ? main.Hash : new string('0', 64) });
                foreach (CatalogWrittenRow r in rows) survey.Record.Written.Add(r.Clone());
            }
            CatalogInstallRecord record = survey.Record;
            survey.Named = record.NamedIds();
            if (record.Pending != null)
                foreach (CatalogPackFile p in record.Pending.Planned)
                {
                    bool hasRow = false;
                    foreach (CatalogWrittenRow r in rows) if (string.Equals(r.Id, p.Id, StringComparison.OrdinalIgnoreCase)) hasRow = true;
                    if (!hasRow) survey.PlannedNoRow.Add(p.Id);
                }
            foreach (string n in survey.Named) if (!string.Equals(n, entry, StringComparison.OrdinalIgnoreCase)) survey.Helpers.Add(n);
            survey.Helpers.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string h in survey.Helpers)
            {
                bool b;
                Classify(libraryRoot, h, record, false, survey.PlannedNoRow.Contains(h), record.Released.Contains(h), survey.Removals, survey.Temporaries, survey.Before, out b);
            }
            bool mainBlocked;
            Classify(libraryRoot, entry, record, true, survey.PlannedNoRow.Contains(entry), record.Released.Contains(entry), survey.Removals, survey.Temporaries, survey.Before, out mainBlocked);
            bool mainRemoved = false;
            foreach (TickRemoval r in survey.Removals) if (string.Equals(r.Id, entry, StringComparison.OrdinalIgnoreCase) && r.Name == FileName) mainRemoved = true;
            survey.MainLeft = !mainRemoved && CatalogFiles.Observe(MemberPath(libraryRoot, entry, FileName)).State != CatalogFileState.Absent;
            outcome.MainLeft = survey.MainLeft;
            var sig = new StringBuilder();
            sig.Append(entry.ToLowerInvariant()).Append('|').Append(outcome.RoutedFrom ?? "").Append('|').Append(survey.Read.Status).Append('|')
               .Append(survey.Read.Sha).Append('|').Append(survey.Read.Conflict).Append('|').Append(survey.MainLeft);
            foreach (TickRemoval r in survey.Removals) sig.Append("\nR ").Append(r.File.ToLowerInvariant()).Append('|').Append(r.Sha256);
            foreach (TickRemoval t in survey.Temporaries) sig.Append("\nT ").Append(t.File.ToLowerInvariant()).Append('|').Append(t.Sha256);
            foreach (CatalogLeft l in survey.Before) sig.Append("\nL ").Append(l.Path.ToLowerInvariant()).Append('|').Append(l.Reason).Append('|').Append(l.Detail);
            survey.Signature = sig.ToString();
            return survey;
        }

        private sealed class RemovalSurvey
        {
            public string Entry = "";
            public CatalogRecordRead Read;
            public CatalogInstallRecord Record;
            public List<string> Named = new List<string>();
            public readonly List<string> Helpers = new List<string>();
            public readonly HashSet<string> PlannedNoRow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly List<TickRemoval> Removals = new List<TickRemoval>();
            /// <summary>The record family's disposable temporaries in the entry's folder, with the hash each held when
            /// surveyed: removed first, never listed as staying (N-audit-1201-F-C45, round 2).</summary>
            public readonly List<TickRemoval> Temporaries = new List<TickRemoval>();
            public readonly List<CatalogLeft> Before = new List<CatalogLeft>();
            public bool MainLeft;
            /// <summary>A folder with no record holding only <see cref="Temporaries"/> (round 2): no record to keep or retire.</summary>
            public bool Leftovers;
            public string Signature = "";
        }

        /// <summary>The uninstall's or cancel's changes, under the lease the caller holds (design 2.2 steps 3-8, A6).</summary>
        private static void ActRemoval(RemovalSurvey survey, string libraryRoot, CatalogSeams seams, string operation, TickInstallOutcome outcome)
        {
            string entry = survey.Entry;
            CatalogInstallRecord record = survey.Record;
            CatalogRecordRead read = survey.Read;
            List<TickRemoval> removals = survey.Removals;
            // What recovery kept before the survey (a helper's copy as KeepAs made it) is in the survey's list as it was
            // surveyed: listed once, as the damaged branch lists it (N-audit-1201-F-C45, round 5: an uninstall that went on
            // listed it twice, the recovery's line and the survey's).
            outcome.Left.RemoveAll(l => survey.Before.Exists(b => string.Equals(b.Path, l.Path, StringComparison.OrdinalIgnoreCase)));
            outcome.Left.AddRange(survey.Before);
            // Each planned removal reached is noted, so a stop lists the ones it never reached (Codex B's review of d489e9b7).
            var attempted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var guard = new RecordGuard(entry, libraryRoot, read.Observation);
            // The guard compares the record's bytes only, and a conflict marker or an unfinished replace's intent can appear
            // beside bytes that did not change (Codex D's review of 5f9d620a, finding A). The survey was actionable only with
            // neither there, so one there now removes nothing, whether or not a question was asked.
            string stop = guard.Check() != null ? "the record changed while you were deciding; nothing was removed"
                : ConflictBeside(libraryRoot, entry) ? ConflictAppearedText(entry) : null;
            if (stop != null)
            {
                Stopped(outcome, stop, removals, attempted, libraryRoot);
                // The record family's temporaries are not among the removals (the survey keeps them apart), so a stop this
                // early lists them itself, each as it is now (N-audit-1201-F-C45, round 3).
                foreach (TickRemoval t in survey.Temporaries)
                {
                    CatalogLeft unreached = Unreached(libraryRoot, t);
                    if (unreached != null) outcome.Left.Add(unreached);
                }
                return;
            }
            // The record family's own leftovers from a stopped write go first, as the survey found them (N-audit-1201-F-C45,
            // round 2): the question never listed them as staying, so the result does not either.
            stop = RemoveTemporaries(survey, libraryRoot, outcome);
            if (stop != null) { Stopped(outcome, stop, removals, attempted, libraryRoot); return; }
            Step(seams, "temporaries:removed:" + entry);

            var givenUp = new List<string>();
            if (removals.Count > 0)
            {
                record.Pending = record.Pending ?? new CatalogPending();
                record.Pending.Operation = operation;
                stop = guard.Write(record, seams, outcome.Left);
                if (stop != null) { Stopped(outcome, stop, removals, attempted, libraryRoot); return; }
                try
                {
                    foreach (string h in survey.Helpers)
                    {
                        stop = RemoveRows(h, removals, record, guard, seams, outcome, givenUp, attempted);
                        if (stop != null) break;
                    }
                    if (stop == null) stop = RemoveRows(entry, removals, record, guard, seams, outcome, givenUp, attempted);
                }
                catch (Exception ex) { stop = ex.Message; }
                if (stop != null) { Stopped(outcome, stop, removals, attempted, libraryRoot); return; }
            }
            foreach (string h in survey.Helpers) CatalogFiles.RemoveFolderIfEmpty(libraryRoot, h);

            // Amendment A6: the record outlives every folder it names. A tombstone when anything it names survives
            // (or the entry folder holds anything but the record itself); removed only when all of them are gone.
            var survivors = new List<string>();
            foreach (string n in survey.Named)
                if (!string.Equals(n, entry, StringComparison.OrdinalIgnoreCase) && FolderExists(libraryRoot, n)) survivors.Add(n);
            bool entryHoldsMore = false;
            foreach (CatalogListed listed in CatalogFiles.ListFolder(libraryRoot, entry))
            {
                string name = listed.Path.Length > entry.Length + 1 ? listed.Path.Substring(entry.Length + 1) : "";
                // A record-family file kept beside the record (a set-aside copy, a kept copy, a name no writer makes) keeps
                // the folder, so it keeps the record too, as a tombstone with its own card (N-audit-1201-F-C45, round 2):
                // removed with it, the folder read as damaged, a card no button cleared.
                if (name.Length == 0 || name.IndexOf('\\') >= 0 || !string.Equals(name, RecordFileName, StringComparison.OrdinalIgnoreCase)) { entryHoldsMore = true; break; }
            }
            if (survivors.Count > 0 || entryHoldsMore)
            {
                var tomb = new CatalogInstallRecord { Entry = entry };
                tomb.Released.AddRange(survivors);
                if (entryHoldsMore) tomb.Released.Add(entry);
                bool same = read.Status == CatalogRecordStatus.Valid && removals.Count == 0 &&
                    CompanionProvenance.HashBytes(Serialize(tomb)) == read.Sha;
                if (!same)
                {
                    stop = guard.Write(tomb, seams, outcome.Left);
                    if (stop != null) { outcome.Error = stop; return; }
                }
                outcome.Tombstone = true;
            }
            else
            {
                if (guard.Expected.State == CatalogFileState.Hashed)
                {
                    stop = guard.RemoveIfMine();
                    if (stop != null) { outcome.Error = stop; return; }
                }
                Step(seams, "removal:emptying:" + entry);
                CatalogAct folderGone = CatalogFiles.RemoveFolderIfEmpty(libraryRoot, entry);
                Step(seams, "removal:last-look:" + entry);
                // The last look decides the result (N-audit-1201-F-C45, round 4): a record that appeared after the survey
                // found none is not the app's to remove, and the listing above passed over it by its name, so the folder
                // stayed while the result said it was done. It is reported as it is now, and the operation is not complete.
                // Round 5: looked at through the entry's folder held, the record required to sit in it; a folder that
                // cannot be held (a link, in use, unreadable) is reported as the folder, and nothing in it is read.
                CatalogFolderOpen refused;
                bool folderThere;
                CatalogFileObservation last = LastLook(libraryRoot, entry, out refused, out folderThere);
                if (refused != null)
                {
                    outcome.Left.Add(refused.Result == CatalogActResult.NotAFile
                        ? new CatalogLeft { Path = entry, Reason = CatalogLeftReason.Link }
                        : refused.Result == CatalogActResult.InUse
                            ? new CatalogLeft { Path = entry, Reason = CatalogLeftReason.InUse }
                            : new CatalogLeft { Path = entry, Reason = CatalogLeftReason.Unreadable, Detail = refused.Reason });
                    outcome.Error = FolderStaysText(entry, refused.Result == CatalogActResult.NotAFile ? LinkNowText : refused.Reason);
                    return;
                }
                bool appeared = false;
                if (last.State != CatalogFileState.Absent)
                {
                    appeared = true;
                    string recordPath = entry + "\\" + RecordFileName;
                    outcome.Left.Add(last.State == CatalogFileState.Hashed
                        ? new CatalogLeft { Path = recordPath, Reason = CatalogLeftReason.Unrecognised }
                        : last.State == CatalogFileState.NotAFile
                            ? new CatalogLeft { Path = recordPath, Reason = CatalogLeftReason.Link }
                            : last.InUse
                                ? new CatalogLeft { Path = recordPath, Reason = CatalogLeftReason.InUse }
                                : new CatalogLeft { Path = recordPath, Reason = CatalogLeftReason.Unreadable, Detail = last.Reason });
                    outcome.Error = RecordAppearedText(entry);
                }
                // Round 5: the folder's removal decides the result too (its answer was dropped, and a clear reported done
                // with the folder still there). A folder still there with no record (a file arrived after the listing, or its
                // removal was refused) is reported with what is in it and why, and the operation is not complete. Round 6
                // (Codex D's review of 5f9d620a, finding C): beside a record that appeared as well, so what arrived with it is
                // listed, the record once, as the held look saw it.
                if (folderThere)
                {
                    bool removed = folderGone.Result == CatalogActResult.Done || folderGone.Result == CatalogActResult.AlreadyAbsent;
                    string why = removed ? "it was made again after the app removed it" : folderGone.Reason;
                    int before = outcome.Left.Count;
                    foreach (CatalogListed listed in CatalogFiles.ListFolder(libraryRoot, entry))
                    {
                        string name = listed.Path.Length > entry.Length + 1 ? listed.Path.Substring(entry.Length + 1) : "";
                        if (appeared && string.Equals(name, RecordFileName, StringComparison.OrdinalIgnoreCase)) continue;
                        outcome.Left.Add(LeftFor(listed.Path, name, listed, false, false));
                    }
                    // An empty folder: as the held look opened it. Made again after the app removed it, it is a folder the app
                    // did not make (round 6: it was called one that could not be read); one whose removal was refused, why.
                    if (outcome.Left.Count == before && !appeared)
                        outcome.Left.Add(folderGone.Result == CatalogActResult.InUse
                            ? new CatalogLeft { Path = entry, Reason = CatalogLeftReason.InUse }
                            : removed
                                ? new CatalogLeft { Path = entry, Reason = CatalogLeftReason.NotWritten }
                                : new CatalogLeft { Path = entry, Reason = CatalogLeftReason.Unreadable, Detail = why });
                    if (!appeared) outcome.Error = FolderStaysText(entry, why);
                    return;
                }
                // LastLook sees a record only through the folder held, so this is never reached with one; it stays so a record
                // seen is never followed by a complete result.
                if (appeared) return;
            }
            // Looked at after everything else (round 6: a step the self-test can change the folder at first).
            Step(seams, "removal:main-check:" + entry);
            MainStillThere(libraryRoot, entry, outcome);
            outcome.Complete = true;
        }

        /// <summary>
        /// Whether the companion <paramref name="entry"/> is still installed after a removal, looked at through the entry's
        /// own folder held, as every catalog operation reads it (N-audit-1201-F-C45, round 5). Three outcomes (round 6, Codex
        /// D's finding B): still there (<see cref="TickInstallOutcome.StillInstalled"/>) when the main file is a plain file
        /// in that folder; gone when the folder or the file is confirmed absent; otherwise not verified
        /// (<see cref="TickInstallOutcome.InstallUnverified"/>, with the reason: a link, in use, unreadable).
        /// The gallery's Use action also reads through held handles (CompanionCatalog.TryReadPetXml calls
        /// CatalogFiles.ReadGalleryPetXml) and refuses links within the library. When the held check cannot
        /// determine whether the main file is present, the install remains unverified.
        /// </summary>
        private static void MainStillThere(string libraryRoot, string entry, TickInstallOutcome outcome)
        {
            CatalogFileObservation main = ObserveHeldIn(libraryRoot, entry, FileName, null);
            outcome.StillInstalled = main.State == CatalogFileState.Hashed;
            outcome.InstallUnverified = MainUnverifiedReason(main);
        }

        /// <summary>Why a main file seen as <paramref name="main"/> could not be checked, or null when it is absent or a plain
        /// file: one wording for the uninstall's result and the tombstone card (catfix-1207 round 2).</summary>
        internal static string MainUnverifiedReason(CatalogFileObservation main)
        {
            return main.State == CatalogFileState.Hashed || main.State == CatalogFileState.Absent ? null
                : main.State == CatalogFileState.NotAFile ? MainNotPlainText
                : main.InUse ? CatalogFiles.InUseReason : main.Reason;
        }

        /// <summary>Why the main file could not be checked when it or its folder is no plain file (round 6). Round 7 (Codex
        /// D's review of 9c5d28bb): it describes this uninstall check, which reads only a plain file in the companion's own
        /// folder; other readers of the app may follow a link.</summary>
        internal const string MainNotPlainText = "it or its folder is a link, or it is not a plain file, and this check reads only a plain file in the companion's own folder";

        /// <summary>What an uninstall says of a companion whose main file could not be checked afterwards (round 6, Codex
        /// D's finding B): never "Uninstalled", and the reason named.</summary>
        internal static string UnverifiedText(string display, TickInstallOutcome outcome)
        {
            return "“" + display + "” may still be installed: the app could not check " + outcome.Entry + "\\" + FileName + " (" + outcome.InstallUnverified + ")";
        }

        /// <summary>Why a removal is not complete when a record appeared in its entry's folder after its survey
        /// (N-audit-1201-F-C45, round 4).</summary>
        internal static string RecordAppearedText(string entry)
        {
            return "a record of what the app installed appeared in " + entry + " while this was under way, and the app leaves it";
        }

        /// <summary>Why a removal is not complete when its entry's folder is still there at the last look, with
        /// <paramref name="why"/> (N-audit-1201-F-C45, round 5).</summary>
        internal static string FolderStaysText(string entry, string why)
        {
            return "the folder " + entry + " is still there (" + why + "), and the app leaves it as it is";
        }

        /// <summary>Why an entry's folder that became a link stays (round 5): the app never follows one.</summary>
        internal const string LinkNowText = "it is a link now, and the app does not follow it";

        /// <summary>
        /// The last look of a removal at its entry (N-audit-1201-F-C45, rounds 4 and 5): the record as it is now, read
        /// through the entry's folder opened and HELD with the record required to sit in it, as
        /// <see cref="ObserveHeld"/> reads the temporaries (a path-only look followed a folder swapped for a link and read
        /// a record outside the library). A folder gone is Absent. A folder that cannot be held (a link, in use,
        /// unreadable) is returned in <paramref name="refused"/>, and none of its files is read.
        /// <paramref name="folderThere"/> says the folder was there, held.
        /// </summary>
        private static CatalogFileObservation LastLook(string libraryRoot, string entry, out CatalogFolderOpen refused, out bool folderThere)
        {
            refused = null;
            folderThere = false;
            CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, entry);
            if (open.Folder == null)
            {
                if (open.Result != CatalogActResult.AlreadyAbsent) refused = open;
                return new CatalogFileObservation { State = CatalogFileState.Absent };
            }
            folderThere = true;
            using (CatalogFolder folder = open.Folder) return folder.Observe(RecordFileName);
        }

        /// <summary>A stopped uninstall or cancel: why, and every planned removal it never reached, as it is on disk NOW
        /// (Codex B's reviews of d489e9b7, where they were left out, and of e7e08e36, where they were listed from the plan):
        /// see <see cref="Unreached"/>.</summary>
        private static void Stopped(TickInstallOutcome outcome, string why, List<TickRemoval> removals, HashSet<string> attempted, string libraryRoot)
        {
            outcome.Error = why;
            foreach (TickRemoval r in removals)
                if (!attempted.Contains(r.File))
                {
                    CatalogLeft now = Unreached(libraryRoot, r);
                    if (now != null) outcome.Left.Add(now);
                }
        }

        /// <summary>A planned removal a stop never reached, observed now, through its member folder opened and held as the
        /// library's own (Codex B's review of b12744db: a path-only look followed a member folder that had become a link):
        /// nothing when the folder or the file is gone; a folder that became a link, or one that cannot be opened, claims none
        /// of its files (a link; could not be read), and nothing outside it is read; otherwise see <see cref="Observed"/>.</summary>
        private static CatalogLeft Unreached(string libraryRoot, TickRemoval r)
        {
            string path = r.Id + "\\" + r.Name;
            CatalogFolderOpen open = CatalogFiles.OpenFolder(libraryRoot, r.Id);
            if (open.Folder == null)
            {
                if (open.Result == CatalogActResult.AlreadyAbsent) return null;
                if (open.Result == CatalogActResult.NotAFile) return new CatalogLeft { Path = path, Reason = CatalogLeftReason.Link };
                // A folder another program holds is in use, as ObserveHeld and Observed say of it (N-audit-1201-F-C45, round 4:
                // here it read "could not be read").
                if (open.Result == CatalogActResult.InUse) return new CatalogLeft { Path = path, Reason = CatalogLeftReason.InUse };
                return new CatalogLeft { Path = path, Reason = CatalogLeftReason.Unreadable, Detail = open.Reason };
            }
            CatalogFileObservation now;
            using (CatalogFolder folder = open.Folder) now = folder.Observe(r.Name);
            return Observed(path, r, now);
        }

        /// <summary>An unreached row's file as observed in its held folder: nothing when it is gone; the app's own file left
        /// for the next attempt only while it holds exactly what the app wrote; a file that holds other bytes is the user's
        /// (changed since the app wrote it); otherwise why it cannot be looked at.</summary>
        private static CatalogLeft Observed(string path, TickRemoval r, CatalogFileObservation now)
        {
            if (now.State == CatalogFileState.Absent) return null;
            if (now.State == CatalogFileState.Hashed)
                return new CatalogLeft
                {
                    Path = path,
                    Reason = string.Equals(now.Hash, r.Sha256, StringComparison.OrdinalIgnoreCase) ? CatalogLeftReason.NotYetRemoved : CatalogLeftReason.Changed,
                };
            if (now.State == CatalogFileState.NotAFile) return new CatalogLeft { Path = path, Reason = CatalogLeftReason.Link };
            return now.InUse
                ? new CatalogLeft { Path = path, Reason = CatalogLeftReason.InUse }
                : new CatalogLeft { Path = path, Reason = CatalogLeftReason.Unreadable, Detail = now.Reason };
        }

        private static bool HasConflictMarker(string entryId, string libraryRoot)
        {
            try { return CatalogFiles.Observe(Path.Combine(CompanionProvenance.SafeLibraryDirectory(entryId, libraryRoot), ConflictFileName)).State != CatalogFileState.Absent; }
            catch (Exception) { return true; }
        }

        /// <summary>Whether the entry is in conflict by what sits beside its record, as <see cref="ReadRecord"/> reads it:
        /// the conflict marker or an unfinished replace's intent, anything at either name (round 6, Codex D's finding A).
        /// True when the folder cannot be named, so a doubt removes nothing.</summary>
        private static bool ConflictBeside(string libraryRoot, string entryId)
        {
            try
            {
                string folder = CompanionProvenance.SafeLibraryDirectory(entryId, libraryRoot);
                return CatalogFiles.Observe(Path.Combine(folder, ConflictFileName)).State != CatalogFileState.Absent ||
                       CatalogFiles.Observe(Path.Combine(folder, IntentFileName)).State != CatalogFileState.Absent;
            }
            catch (Exception) { return true; }
        }

        /// <summary>Why a removal removed nothing when a conflict marker or a replace's intent appeared beside the record
        /// after the survey read it (round 6, Codex D's finding A).</summary>
        internal static string ConflictAppearedText(string entry)
        {
            return "a conflict marker or an unfinished replace appeared beside the record of " + entry + " while this was under way, so nothing was removed";
        }

        internal static string UninstallQuestion(string display, string entry, string routedFrom, bool mainLeft, List<CatalogLeft> left, string libraryRoot)
        {
            var sb = new StringBuilder();
            if (routedFrom != null)
            {
                // A member card: the question names the member by its card and the pack by its entry (amendment A1).
                sb.Append("“").Append(display).Append("” was installed with “").Append(entry).Append("”; uninstalling it uninstalls the pack.\n\n");
                display = entry;
            }
            // Round 7 (Codex D's review of 9c5d28bb, F3): a main file that stays is one the app cannot show it wrote as it is
            // now, whatever the reason (changed, in use, no row, not a plain file); the list below says which. It said
            // "changed" of every one. Round 8 (Codex D's review of 0d823e9e): it says the path is left alone, and no longer
            // that the companion "stays in your companions": a folder at that path counts as left, and the Gallery lists no
            // entry whose animations.xml is not a file (CompanionCatalog.AddFrom).
            if (mainLeft)
                sb.Append("Uninstall “").Append(display).Append("”? The app cannot show it wrote its file as it is now, so it leaves ")
                  .Append(entry).Append('\\').Append(FileName).Append(" where it is and removes only what it can show it wrote.");
            else
                sb.Append("Uninstall “").Append(display).Append("”? This deletes it from your companion library.");
            if (left.Count > 0)
            {
                sb.Append("\n\nThese stay in your companion library for you to remove, because the app cannot show it wrote them as they are now:\n");
                sb.Append(LeftList(left));
                sb.Append("They are in ").Append(libraryRoot).Append('.');
            }
            return sb.ToString();
        }

        /// <summary>
        /// Entries the pane lists with a local card (design 2.4, A5, A6): an operation under way (any pending
        /// install, update, uninstall or cancel, even while the main file exists, so the retry stays reachable); a
        /// tombstone; and, with no animations.xml, a damaged record or record-family leftovers (set aside or not), or a
        /// folder of nothing but the record family's own temporary files (Leftovers, round 2). Each card carries the
        /// <see cref="CardToken"/> of what it was built from, which its cancel must still find (N-audit-1201-F-C36).
        /// </summary>
        internal static List<CatalogUnfinished> UnfinishedInstalls(string libraryRoot)
        {
            return UnfinishedInstalls(libraryRoot, null, null);
        }

        /// <summary><see cref="UnfinishedInstalls(string)"/>, or with <paramref name="onlyId"/> the card of that one safe id
        /// alone, built from <paramref name="onlyRead"/>, a read of its record the caller already made (round 6, Codex D's
        /// finding E: Show what stays binds the card's token to the read its list comes from).</summary>
        private static List<CatalogUnfinished> UnfinishedInstalls(string libraryRoot, string onlyId, CatalogRecordRead onlyRead)
        {
            var found = new List<CatalogUnfinished>();
            foreach (string id in onlyId != null ? new List<string> { onlyId } : LibraryIds(libraryRoot))
            {
                Action<string> look = UnfinishedLookSeam;
                if (look != null) look(id);
                CatalogRecordRead read = onlyRead ?? ReadRecord(id, libraryRoot);
                CatalogFileObservation mainSeen = CatalogFiles.Observe(MemberPath(libraryRoot, id, FileName));
                bool mainAbsent = mainSeen.State == CatalogFileState.Absent;
                CatalogUnfinished card = null;
                List<string> family = null;
                if (read.Status == CatalogRecordStatus.Valid)
                {
                    if (read.Conflict && mainAbsent) card = new CatalogUnfinished { Id = id, State = CatalogUnfinishedState.Damaged, Reason = ConflictReason(read), InConflict = true };
                    else if (read.Record.IsTombstone) card = new CatalogUnfinished { Id = id, State = CatalogUnfinishedState.Tombstone,
                        MainKept = mainSeen.State == CatalogFileState.Hashed, MainUnverified = MainUnverifiedReason(mainSeen) };
                    else if (read.Record.Pending != null) card = new CatalogUnfinished { Id = id, State = CatalogUnfinishedState.Pending, Reason = read.Record.Pending.Operation };
                    if (card == null) continue;
                    family = FamilyNames(libraryRoot, id);
                }
                else
                {
                    if (!mainAbsent) continue;
                    var familyFiles = new HashSet<string>(StringComparer.Ordinal);
                    family = FamilyNames(libraryRoot, id, familyFiles);
                    // Round 10 (Codex D's review of d937db83): a record that could not be read, and a folder that could not be
                    // listed, are said as not read, never as damage; a record the app read and found damaged (Invalid) is.
                    if (read.Damaged)
                        card = new CatalogUnfinished { Id = id, State = CatalogUnfinishedState.Damaged, Reason = read.Reason, NotRead = read.Status == CatalogRecordStatus.Unreadable };
                    else if (family == null) card = new CatalogUnfinished { Id = id, State = CatalogUnfinishedState.Damaged, Reason = "its folder could not be listed", NotRead = true };
                    else if (family.Count == 0) continue;
                    else if (LeftoverTemporaries(libraryRoot, id) != null)
                        card = new CatalogUnfinished { Id = id, State = CatalogUnfinishedState.Leftovers, Reason = string.Join(", ", family.ToArray()) };
                    else
                    {
                        // Set aside only when a copy is named as SetAside names one (N-audit-1201-F-C45, round 4: any name
                        // holding ".damaged" made the card say the app set a record aside), and worded as KindOf words it.
                        // Round 5: and only as a plain file; a folder of that name is no record the app set aside.
                        bool setAside = false;
                        foreach (string name in family) if (IsSetAsideCopy(name) && familyFiles.Contains(name)) setAside = true;
                        bool notRead;
                        string standInName;
                        card = new CatalogUnfinished
                        {
                            Id = id, State = setAside ? CatalogUnfinishedState.SetAside : CatalogUnfinishedState.Damaged,
                            Reason = FamilyProblem(libraryRoot, id, family, familyFiles, out notRead, out standInName),
                        };
                        card.NotRead = notRead;
                        card.StandInName = standInName;
                        card.RecordAbsent = read.Status == CatalogRecordStatus.Absent;
                        // Round 9: the copies, by the names the listing found, for the card's heading.
                        foreach (string name in family) if (IsSetAsideCopy(name) && familyFiles.Contains(name)) card.Copies.Add(id + "\\" + name);
                    }
                }
                // Round 2 (Codex G's review of 5a729810): what the card says also rests on the main file's observation (a
                // tombstone's installed or not, a conflict card at all) and on the kind of item at the intent's name (the conflict
                // reason), so a change to either is a different card. Round 3 (Codex G's review of c0e703ee): a tombstone's main
                // file that could not be checked is shown with its reason (in use, access denied), and a different reason is a
                // different card.
                card.Token = card.State + "|" + TokenOf(read, family)
                    + "|reason " + card.MainUnverified
                    + "|main " + mainSeen.State
                    + "|intent " + read.IntentState;
                found.Add(card);
            }
            return found;
        }

        /// <summary>What a tombstone (or any record) keeps, read only: every file in every folder the record names, with its
        /// reason; with no valid record, every file in the entry's folder as one the app cannot show it wrote.</summary>
        internal static List<CatalogLeft> Kept(string entryId, string libraryRoot)
        {
            return KeptOf(entryId, libraryRoot, ReadRecord(entryId, libraryRoot));
        }

        /// <summary>Show what was kept for the tombstone card that showed <paramref name="token"/>
        /// (N-catalog-kept-card-stale-token-01, catfix-1207), as <see cref="StayingFor"/> does for Show what stays: null when
        /// the entry is no longer what that card showed, checked first from the very read the list is built from and again
        /// once the list is built, so neither a card that outlived its tombstone (the entry installed again meanwhile) nor a
        /// change while the list was read lists another generation's files under the card's "kept" heading. Read only.</summary>
        internal static List<CatalogLeft> KeptFor(string entryId, string token, string libraryRoot)
        {
            if (!SecureDownload.IsSafeId(entryId) || string.IsNullOrEmpty(libraryRoot)) return null;
            CatalogRecordRead read = ReadRecord(entryId, libraryRoot);
            List<CatalogUnfinished> shown = UnfinishedInstalls(libraryRoot, entryId, read);
            if (shown.Count == 0 || shown[0].State != CatalogUnfinishedState.Tombstone ||
                !string.Equals(shown[0].Token, token, StringComparison.Ordinal))
                return null;
            List<CatalogLeft> left = KeptOf(entryId, libraryRoot, read);
            Action<string> seam = KeptListedSeam;
            if (seam != null) seam(entryId);
            if (!StillShows(entryId, token, libraryRoot)) return null;
            return left;
        }

        /// <summary>Self-test only: runs once <see cref="KeptFor"/> has built its list and before it looks again, so a
        /// change while the list is read can be made at that moment. Null in the product.</summary>
        internal static Action<string> KeptListedSeam;

        private static List<CatalogLeft> KeptOf(string entryId, string libraryRoot, CatalogRecordRead read)
        {
            var left = new List<CatalogLeft>();
            if (read.Status != CatalogRecordStatus.Valid)
            {
                // Round 11 (cat10 R11-4 c): with a record that could not be read, or none, the reason says that; "its record
                // is damaged" only of a record the app read and found damaged.
                string detail = read.Status == CatalogRecordStatus.Unreadable ? RecordNotReadDetail
                    : read.Status == CatalogRecordStatus.Absent ? RecordAbsentDetail : null;
                foreach (CatalogListed listed in CatalogFiles.ListFolder(libraryRoot, entryId))
                    left.Add(new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.CannotShow, Detail = detail });
                return left;
            }
            var removals = new List<TickRemoval>();
            // A disposable temporary is not kept: the Clear removes it (N-audit-1201-F-C45, round 2).
            var temporaries = new List<TickRemoval>();
            foreach (string id in read.Record.NamedIds())
            {
                bool blocked;
                Classify(libraryRoot, id, read.Record, string.Equals(id, entryId, StringComparison.OrdinalIgnoreCase), false,
                    read.Record.Released.Contains(id), removals, temporaries, left, out blocked);
            }
            return left;
        }

        /// <summary>
        /// What stays of a damaged or set-aside entry, for its card's "Show what stays" (N-audit-1201-F-C36, round 3): every
        /// file in the entry's folder and, when its record can be read, in every folder that record names, the proven files
        /// of an operation left unresolved included, each with its reason. READ ONLY: no lease, no recovery (Reconcile), no
        /// removal, no record written, no type taken off the screen. The card's text promises the app removes none of these;
        /// the button that shows them must not be the one that removes them (the round-2 card called Cancel, whose recovery
        /// settled the replace and removed a proven helper).
        /// </summary>
        internal static List<CatalogLeft> Staying(string entryId, string libraryRoot)
        {
            if (!SecureDownload.IsSafeId(entryId) || string.IsNullOrEmpty(libraryRoot)) return new List<CatalogLeft>();
            // One read of the record decides what the entry is and what each line says of it (round 5).
            CatalogRecordRead read = ReadRecord(entryId, libraryRoot);
            return StayingOf(entryId, libraryRoot, read, KindOfRead(entryId, libraryRoot, read));
        }

        /// <summary>Show what stays for the card that showed <paramref name="token"/> (N-audit-1201-F-C36, round 5): null
        /// when the entry is no longer what that card showed, looked at once the list is built, so neither a card that
        /// outlived its state nor a change while the list was read labels the entry with what the card said (a conflict
        /// cleared since: the record was called damaged with no reason, and its files kept while it is in conflict). Round 6
        /// (Codex D's review of 5f9d620a, finding E): and first, from the very read the list is built from, so a card stale
        /// when clicked whose state came back while the list was read is not given a list of the state in between. Read
        /// only, like the list.</summary>
        internal static List<CatalogLeft> StayingFor(string entryId, string token, string libraryRoot)
        {
            if (!SecureDownload.IsSafeId(entryId) || string.IsNullOrEmpty(libraryRoot))
                return StillShows(entryId, token, libraryRoot) ? new List<CatalogLeft>() : null;
            CatalogRecordRead read = ReadRecord(entryId, libraryRoot);
            List<CatalogUnfinished> shown = UnfinishedInstalls(libraryRoot, entryId, read);
            if (!string.Equals(shown.Count == 0 ? NoCard : shown[0].Token, token, StringComparison.Ordinal)) return null;
            List<CatalogLeft> left = StayingOf(entryId, libraryRoot, read, KindOfRead(entryId, libraryRoot, read));
            return StillShows(entryId, token, libraryRoot) ? left : null;
        }

        /// <summary>Whether the entry's card is still the one that showed <paramref name="token"/>.</summary>
        private static bool StillShows(string entryId, string token, string libraryRoot)
        {
            return string.Equals(CardToken(entryId, libraryRoot), token, StringComparison.Ordinal);
        }

        /// <summary>What Show what stays says for a card that outlived what it showed (round 5).</summary>
        internal static string ShowStaleText(string entry)
        {
            return "“" + entry + "” changed since its card was shown, so what that card said no longer applies; the list now shows it as it is";
        }

        /// <summary>
        /// What stays of the entry <paramref name="entryId"/>, from ONE read of its record and the kind that read gives
        /// (N-audit-1201-F-C36, round 5): Show what stays' list and a damaged uninstall's list, every item by one rule
        /// (<see cref="StayingItem"/>). Empty unless that kind is Damaged: a list of what stays of a damaged entry says
        /// nothing true of one that is not.
        /// </summary>
        private static List<CatalogLeft> StayingOf(string entryId, string libraryRoot, CatalogRecordRead read, CatalogEntryKind kind)
        {
            var left = new List<CatalogLeft>();
            if (kind.Kind != CatalogKind.Damaged) return left;
            bool valid = read.Status == CatalogRecordStatus.Valid;
            var ids = new List<string> { entryId };
            var plannedNoRow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (valid)
            {
                foreach (string id in read.Record.NamedIds())
                    if (!ids.Exists(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase))) ids.Add(id);
                if (read.Record.Pending != null)
                    foreach (CatalogPackFile p in read.Record.Pending.Planned)
                        if (!read.Record.Written.Exists(r => string.Equals(r.Id, p.Id, StringComparison.OrdinalIgnoreCase))) plannedNoRow.Add(p.Id);
            }
            foreach (string id in ids)
            {
                bool isEntry = string.Equals(id, entryId, StringComparison.OrdinalIgnoreCase);
                foreach (CatalogListed listed in CatalogFiles.ListFolder(libraryRoot, id))
                {
                    string name = listed.Path.Length > id.Length + 1 ? listed.Path.Substring(id.Length + 1) : "";
                    CatalogLeft item = StayingItem(listed, name, isEntry, read, libraryRoot, entryId);
                    if (ReferenceEquals(item, GoneItem)) continue;
                    if (item != null) { left.Add(item); continue; }
                    // A record that reads whole proves what it proves while its operation is unresolved (N-audit-1201-F-C36,
                    // round 4: every file it names was called one the app cannot show it wrote, "because its record is
                    // damaged"). A file its row proves is said to be the app's only while it still holds the row's bytes;
                    // any other is said to be what the uninstall would call it.
                    string provenSha = name.IndexOf('\\') < 0 && !listed.Folder ? ProvenSha(read.Record, id + "/" + name) : null;
                    if (provenSha == null) left.Add(LeftFor(listed.Path, name, listed, plannedNoRow.Contains(id), read.Record.Released.Contains(id)));
                    else
                    {
                        // Read again through the folder held, the file required to sit in it (round 5): the listing let go of
                        // the folder, and a path read followed a folder swapped for a link and hashed a file outside the
                        // library as this one.
                        Action<string> beforeProof = ProofReadSeam;
                        if (beforeProof != null) beforeProof(id);
                        CatalogLeft now = ProvenStaying(listed.Path, provenSha, ObserveHeldIn(libraryRoot, id, name, null));
                        if (now != null) left.Add(now);
                    }
                }
            }
            return left;
        }

        /// <summary>What <see cref="StayingItem"/> returns for a listed item a look found gone since the listing: it does not
        /// stay, and nothing else may list it (round 9).</summary>
        private static readonly CatalogLeft GoneItem = new CatalogLeft();

        /// <summary>
        /// Why one listed item of a damaged entry stays when its name, its type or the listing decides it; null when only
        /// a record that reads whole can (N-audit-1201-F-C45, round 5: one rule for Show what stays and a damaged
        /// uninstall, which gave a link or an unreadable item "cannot show" and every record-family file the folder's one
        /// reason). In the entry's own folder: the record itself, a plain file, damaged as <paramref name="read"/> says
        /// (<see cref="RecordProblemOf"/>); a stand-in for it (bl/c's record, the conflict marker), a plain file, damaged as
        /// its own name says; then anything the listing could not read, and every other record-family name, as LeftFor
        /// says (a folder of such a name is a folder). With no record that reads whole, any other file is one the app
        /// cannot show it wrote.
        /// </summary>
        private static CatalogLeft StayingItem(CatalogListed listed, string name, bool isEntry, CatalogRecordRead read, string libraryRoot, string entryId)
        {
            bool plain = !listed.Folder && listed.Reason.Length == 0;
            if (isEntry && plain && string.Equals(name, RecordFileName, StringComparison.OrdinalIgnoreCase))
            {
                // Round 10 (Codex D's review of d937db83): a record that could not be read is listed with that read failure,
                // as a stand-in that could not be read is (round 8), never as damage.
                if (read.Status == CatalogRecordStatus.Unreadable)
                    return new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.Unreadable, Detail = read.Reason };
                string problem = RecordProblemOf(read);
                if (problem != null) return new CatalogLeft { Path = listed.Path,
                    Reason = read.Status == CatalogRecordStatus.Valid ? CatalogLeftReason.RecordInConflict : CatalogLeftReason.RecordDamaged, Detail = problem };
            }
            if (isEntry && plain && IsRecordStandIn(name))
            {
                // Round 8 (Codex D's review of 0d823e9e): a listed file whose contents cannot be read now is listed with
                // that read failure, not with the history its name would mean if it could be read.
                CatalogFileObservation seen = ObserveStandIn(MemberPath(libraryRoot, entryId, name));
                if (seen.State == CatalogFileState.Unreadable)
                    return new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.Unreadable, Detail = seen.Reason };
                // Round 9 (Codex D's review of c9540453): gone since the listing, it does not stay; no longer a plain file, it
                // is listed as what it is now, never with a file's history.
                if (seen.State == CatalogFileState.Absent) return GoneItem;
                if (seen.State == CatalogFileState.NotAFile) return new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.Link };
                if (read.Status == CatalogRecordStatus.Absent)
                    return new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.StandInWithoutRecord, Detail = name };
                // Round 2 of the merge reconciliation (lead decision 2 on Codex F's cold review of 4e81ed86): with a folder or
                // other item that is not a plain file at the record's name, the marker stands beside that, not beside a record.
                if (read.RecordNameNotAFile && string.Equals(name, ConflictFileName, StringComparison.OrdinalIgnoreCase))
                    return new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.StandInWithoutRecord, Detail = MarkerBesideNotAFile };
                return new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.RecordDamaged, Detail = StandInProblem(name) };
            }
            if (listed.Reason.Length > 0 || (isEntry && IsRecordFamily(name))) return LeftFor(listed.Path, name, listed, false, false);
            // Round 10 (Codex D's review of d937db83): with a record that could not be read, that read failure, never damage.
            // With no record (only a set-aside copy's name, which a record that read whole in conflict also gets), its absence.
            if (read.Status == CatalogRecordStatus.Unreadable)
                return new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.CannotShow, Detail = RecordNotReadDetail };
            if (read.Status == CatalogRecordStatus.Absent)
                return new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.CannotShow, Detail = RecordAbsentDetail };
            if (read.Status != CatalogRecordStatus.Valid) return new CatalogLeft { Path = listed.Path, Reason = CatalogLeftReason.CannotShow };
            return null;
        }

        /// <summary>The detail of a CannotShow item whose record could not be read (round 10): its reason says that, not damage.</summary>
        internal const string RecordNotReadDetail = "record not read";

        /// <summary>The detail of a CannotShow item of an entry with no record (round 10): its reason says that, not damage.</summary>
        internal const string RecordAbsentDetail = "record absent";

        /// <summary>What is wrong with the record as <paramref name="read"/> found it: its own damage, or the conflict of one
        /// that reads whole; null when that read found nothing wrong with it (absent, or whole with no conflict), and a
        /// record file listed then has no known origin.</summary>
        private static string RecordProblemOf(CatalogRecordRead read)
        {
            if (read.Damaged) return read.Reason;
            if (read.Status == CatalogRecordStatus.Valid && read.Conflict) return ConflictReason(read);
            return null;
        }

        /// <summary>Why a record that reads whole is in conflict, as <paramref name="read"/> observed it: a folder or other
        /// non-file at the intent's name, with no marker and no replace rows, is said as that (<see cref="IntentOccupiedProblem"/>);
        /// every other conflict keeps <see cref="ConflictProblem"/>. One rule for the card, KindOf (so Uninstall) and Show what
        /// stays' record row (N-catalog-intent-folder-conflict-01, catfix-1207).</summary>
        internal static string ConflictReason(CatalogRecordRead read)
        {
            bool onlyOccupied = !read.ConflictMarkerPresent && !read.ListedReplace && read.IntentState == CatalogFileState.NotAFile;
            return onlyOccupied ? IntentOccupiedProblem : ConflictProblem;
        }

        /// <summary>A file a valid record's row proves the app wrote, as Show what stays finds it now (N-audit-1201-F-C36,
        /// round 4): nothing once it is gone; the app's, kept while the record is in conflict, only while it holds the row's
        /// bytes; changed since the app wrote it when it holds others; otherwise why it cannot be looked at.</summary>
        private static CatalogLeft ProvenStaying(string path, string provenSha, CatalogFileObservation seen)
        {
            if (seen.State == CatalogFileState.Absent) return null;
            if (seen.State == CatalogFileState.Hashed)
                return new CatalogLeft { Path = path, Reason = string.Equals(seen.Hash, provenSha, StringComparison.OrdinalIgnoreCase) ? CatalogLeftReason.ProvenInConflict : CatalogLeftReason.Changed };
            if (seen.State == CatalogFileState.NotAFile) return new CatalogLeft { Path = path, Reason = CatalogLeftReason.Link };
            return seen.InUse
                ? new CatalogLeft { Path = path, Reason = CatalogLeftReason.InUse }
                : new CatalogLeft { Path = path, Reason = CatalogLeftReason.Unreadable, Detail = seen.Reason };
        }

        /// <summary>Whether the entry needs the user: an operation under way, a conflict, or a damaged record.</summary>
        internal static bool HasPending(string entryId, string libraryRoot)
        {
            CatalogRecordRead read = ReadRecord(entryId, libraryRoot);
            return read.Damaged || read.Conflict || (read.Status == CatalogRecordStatus.Valid && read.Record.Pending != null);
        }

        // ---- freshness ------------------------------------------------------------------------------------------------

        /// <summary>
        /// How the entry's installed files compare with <paramref name="plan"/>, worst first: a damaged record, an
        /// unreadable file, a file the user changed, no proof of the main file, another copy of the pack, an unfinished
        /// operation, then an update. Proven means a written row (or the legacy stamp pair), never bytes alone.
        /// </summary>
        internal static CompanionFreshness Freshness(TickInstallPlan plan, string libraryRoot)
        {
            if (plan.RecordProblem != null)
            {
                CatalogRecordRead read = plan.Record;
                if (read.Status == CatalogRecordStatus.Valid) return CompanionFreshness.RecordInConflict;
                if (read.Status == CatalogRecordStatus.Invalid) return CompanionFreshness.RecordDamaged;
                if (read.RecordNameNotAFile || plan.StandInNotAFile) return CompanionFreshness.RecordNameOccupied;
                if (read.Status == CatalogRecordStatus.Absent) return CompanionFreshness.RecordMissing;
                return CompanionFreshness.Unreadable;
            }
            CatalogInstallRecord record = plan.ValidRecord;
            var writes = new List<TickWrite>();
            foreach (TickWrite w in plan.Writes) if (w.Name == FileName) writes.Add(w);
            if (writes.Count == 0) return CompanionFreshness.NotInstalled;
            TickWrite main = writes[0];
            if (main.Observed.State == CatalogFileState.Absent && (record == null || record.IsTombstone)) return CompanionFreshness.NotInstalled;
            CompanionFreshness worst = CompanionFreshness.UpToDate;
            if (plan.Blocked.Count > 0) worst = Worse(worst, CompanionFreshness.Unreadable);
            if (main.Observed.State == CatalogFileState.Absent) worst = Worse(worst, CompanionFreshness.UpdateAvailable);
            else if (main.Observed.State == CatalogFileState.Hashed)
            {
                if (string.Equals(main.Observed.Hash, main.NewSha, StringComparison.OrdinalIgnoreCase)) { }
                else if (main.Proven) worst = Worse(worst, CompanionFreshness.UpdateAvailable);
                else if (record != null || CatalogFiles.Observe(MemberPath(libraryRoot, main.Id, StampFileName)).State == CatalogFileState.Hashed)
                    worst = Worse(worst, CompanionFreshness.LocallyModified);
                else worst = Worse(worst, CompanionFreshness.UnknownProvenance);
            }
            for (int i = 1; i < writes.Count; i++)
            {
                TickWrite w = writes[i];
                CompanionFreshness state;
                if (w.Step == TickStep.Keep) state = CompanionFreshness.UpToDate;
                else if (w.Step == TickStep.Create) state = CompanionFreshness.UpdateAvailable;
                else state = w.Proven ? CompanionFreshness.UpdateAvailable : CompanionFreshness.LocallyModified;
                worst = Worse(worst, state);
            }
            if (plan.Removals.Count > 0) worst = Worse(worst, CompanionFreshness.UpdateAvailable);
            foreach (CatalogLeft l in plan.Left)
                if (l.Reason == CatalogLeftReason.Changed) worst = Worse(worst, CompanionFreshness.LocallyModified);
            if (record != null && record.Installed != null &&
                (!string.Equals(record.Installed.Pack, plan.Pack, StringComparison.Ordinal) || !string.Equals(record.Installed.Variant, plan.Variant, StringComparison.Ordinal)))
                worst = Worse(worst, CompanionFreshness.UpdateAvailable);
            if (record != null && record.Pending != null) worst = Worse(worst, CompanionFreshness.Incomplete);
            if (plan.Shadowed.Count > 0) worst = Worse(worst, CompanionFreshness.Shadowed);
            return worst;
        }

        /// <summary>
        /// The line the Updates card shows for <paramref name="freshness"/> (<see cref="Freshness"/> of the same
        /// <paramref name="plan"/>). A record problem is said by what the plan observed of the record: read and found damaged,
        /// read whole but in conflict, not read and why, or no record with what stands at the record's name; "Updating asks
        /// first" only where Ask asks (a set-aside is offered). Round 11 closing fix (lead row 507, F1): the card said a
        /// record in conflict was damaged, and a folder at the record's name that one of the companion's files could not be read.
        /// Lead row 521: a conflict without its marker is promised a question only if the Update click's own recovery leaves it
        /// in conflict, and a file at bl/c's record name is said by its name, never by who wrote it.
        /// </summary>
        internal static string FreshnessText(TickInstallPlan plan, CompanionFreshness freshness, string libraryRoot)
        {
            if (plan == null || plan.RecordProblem == null) return CompanionProvenance.Describe(freshness);
            const string record = "The record of what the catalog installed for this companion";
            CatalogRecordRead read = plan.Record;
            if (read != null && read.Status == CatalogRecordStatus.Valid && read.Conflict)
            {
                // Row 521 (1): only the conflict marker stands until the record is set aside. Without it the conflict is a
                // replace's intent left beside the record, or replace rows the record lists, and the Update click plans with its
                // recovery first (PlanInstall reconciling), which settles a replace that finished and then asks nothing.
                if (read.ConflictMarkerPresent)
                    return record + " reads whole, but " + plan.RecordProblem + ", so nothing is changed until it is set aside. Updating asks first.";
                string cause;
                switch (read.IntentState)
                {
                    case CatalogFileState.Hashed: cause = "a replace of it left its intent file behind"; break;
                    case CatalogFileState.NotAFile: cause = "a folder or other item that is not a plain file occupies the name " + IntentFileName; break;
                    case CatalogFileState.Unreadable: cause = "the app could not read what is at the name " + IntentFileName; break;
                    default: cause = "it lists a replace of the companion's files that did not finish"; break;
                }
                return record + " reads whole, and " + cause +
                    ". Updating checks it again first, and asks before setting it aside only if it is still in conflict.";
            }
            if (read != null && read.Status == CatalogRecordStatus.Invalid)
                return record + " is damaged, so nothing is changed until it is set aside. Updating asks first.";
            if (read != null && read.RecordNameNotAFile)
                return "A folder or other item occupies " + RecordFileName + ", where the catalog expects a record file. " +
                    "Updating checks that name again and leaves the companion's files in place while it is occupied.";
            if (read != null && read.Status == CatalogRecordStatus.Unreadable)
                return record + " could not be read (" + plan.RecordProblem + "), so whether it is current is unknown. Updating reads it " +
                    "again, and installs or updates nothing while it cannot.";
            if (plan.SetAsideFile != null)
            {
                // Row 521 (2): a file at bl/c's record name is said as a file at that name, standing where the record should
                // be; the planner's reason ("written by an unreleased build") is the name's, not an observation.
                string held = string.Equals(plan.SetAsideFile, UnreleasedRecordFileName, StringComparison.OrdinalIgnoreCase)
                    ? "a file at the name " + plan.SetAsideFile + " (the name an unreleased build used for its record), where the record should be"
                    : "a file at the conflict marker's name (" + plan.SetAsideFile + ")";
                return "The app found no record of what the catalog installed for this companion; its folder holds " + held +
                    ", so nothing is changed until that file is set aside. Updating asks first.";
            }
            return "The app found no record of what the catalog installed for this companion, and " + plan.RecordProblem +
                ". Updating looks again, and installs or updates nothing while that is so.";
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
