using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace DesktopAICompanion
{
    /// <summary>What is at a path when it is looked at by OPENING it: nothing (only when the open said the file or its
    /// folder is not there), a folder or a link where a file was expected, something that could not be read (with the
    /// reason; a sharing violation is "in use"), or a successful read. Ordinary observations include SHA-256.
    /// A gallery read takes the bytes alone and provides no digest for comparing files.</summary>
    internal enum CatalogFileState { Absent, Unreadable, Hashed, NotAFile, Read }

    internal sealed class CatalogFileObservation
    {
        public CatalogFileState State;
        public string Hash = "";
        public string Reason = "";
        /// <summary>Unreadable because another program holds the file open (a sharing violation).</summary>
        public bool InUse;
        public bool TooLarge;

        public bool ReadSucceeded { get { return State == CatalogFileState.Hashed || State == CatalogFileState.Read; } }

        public bool SameAs(CatalogFileObservation other)
        {
            return other != null && State != CatalogFileState.Read && State == other.State &&
                string.Equals(Hash, other.Hash, StringComparison.OrdinalIgnoreCase);
        }

        public override string ToString()
        {
            switch (State)
            {
                case CatalogFileState.Absent: return "absent";
                case CatalogFileState.Unreadable: return "unreadable (" + Reason + ")";
                case CatalogFileState.NotAFile: return "not a file (" + Reason + ")";
                case CatalogFileState.Read: return "read";
                default: return "sha256 " + (Hash.Length > 12 ? Hash.Substring(0, 12) : Hash) + "...";
            }
        }
    }

    /// <summary>What a remove, rename, write or folder removal did. Done and AlreadyAbsent leave nothing behind; every
    /// other result changed nothing at the path it names, except where <see cref="CatalogAct.Kept"/> says where the
    /// bytes a replace displaced were kept.</summary>
    /// <remarks>Conflict: a replace happened but cannot be accounted for: the replaced file does not read back as the
    /// bytes written, or the bytes it displaced could not be found. Never a success (Codex B's round-one review).</remarks>
    internal enum CatalogActResult { Done, AlreadyAbsent, Changed, InUse, Unreadable, NotAFile, Unsafe, Exists, NotEmpty, Conflict, ReadOnly }

    internal sealed class CatalogAct
    {
        public CatalogActResult Result;
        /// <summary>What was found when the act did not happen as asked (Changed: the bytes there now).</summary>
        public CatalogFileObservation Now;
        public string Reason = "";
        /// <summary>A write that replaced a file: the name, in the same folder, under which the replaced bytes were kept for
        /// the user (<c>&lt;name&gt;.kept-&lt;n&gt;</c>, or the backup name when even that rename could not be made); null
        /// when nothing was kept.</summary>
        public string Kept;
        /// <summary>The file named by <see cref="Kept"/> was there but could not be read, so what it holds is not
        /// verified.</summary>
        public bool KeptUnverified;
        /// <summary>A write only: the target was read back holding exactly the bytes written. Set on every result after
        /// that read-back, Done and a Conflict over the displaced bytes alike, and never before it, so a caller whose
        /// write failed afterwards still knows the target holds the new bytes (Codex F's review of 93a95ee9).</summary>
        public bool TargetWritten;

        public bool Succeeded { get { return Result == CatalogActResult.Done || Result == CatalogActResult.AlreadyAbsent; } }

        public override string ToString()
        {
            string text = Result.ToString();
            if (Reason.Length > 0) text += ": " + Reason;
            if (Kept != null)
            {
                if (KeptUnverified) text += " (the app could not verify a backup at " + Kept + ")";
                else if (Result == CatalogActResult.Unreadable) text += " (a backup was found as " + Kept + ")";
                else text += " (the replaced bytes were kept as " + Kept + ")";
            }
            return text;
        }
    }

    /// <summary>What became of the bytes a replace displaced: removed (the app's own, verified), kept under
    /// <see cref="Name"/> (observed there; <see cref="Unverified"/> when it could not be read), or MISSING, which no
    /// caller may report as success.</summary>
    internal sealed class CatalogDisplaced
    {
        public bool Removed;
        public bool Missing;
        public string Name;
        public bool Unverified;
        /// <summary>The displaced bytes could not be accounted for: a rename or removal found other bytes (Changed), a
        /// path outside the held folder (Unsafe), or a file it could not read. <see cref="Name"/> is then where they were
        /// last seen, unverified. Like Missing, never a success (Codex B's review of 6b9dfbf8).</summary>
        public bool Unresolved;
        public string Reason = "";
        /// <summary><see cref="CatalogFolder.KeepInOldestName"/> only: every numbered copy was in use, changed or unreadable,
        /// so none gave up its name and the verified bytes stay under the backup name in <see cref="Name"/>, one past the
        /// kept-copy limit.</summary>
        public bool OverLimit;
        /// <summary><see cref="CatalogFolder.KeepInOldestName"/> only: the numbered copy it removed to make room, set
        /// whenever one was removed, so a caller can say which copy is gone when the rename that followed failed.</summary>
        public string Evicted;

        public string Describe()
        {
            if (Removed) return "the app's earlier copy was removed";
            if (Missing) return "the bytes it replaced could not be found";
            if (Unresolved) return "the bytes it replaced could not be accounted for (last seen as " + Name + ", unverified: " + Reason + ")";
            return "the bytes it replaced were kept as " + Name + (Unverified ? " (unverified)" : "");
        }
    }

    /// <summary>A replace about to happen, handed to <see cref="CatalogWriteHooks.BeforeReplace"/> so the caller can
    /// persist it (design amendment A2) before the user's bytes move: the file, the name its current bytes take until they
    /// are verified, what the caller expected them to be, the new bytes' SHA-256, and whether the old bytes are the app's
    /// own (a written row, A7 "row") or a file the user agreed to have replaced (A7 "approved").</summary>
    internal sealed class CatalogReplaceIntent
    {
        /// <summary>The folder as the caller named it, for the user.</summary>
        public string Folder = "";
        /// <summary>The held folder's final path, where the operation went. What consumes the intent must hold that
        /// folder again by its own handle before acting on it (Codex B's review of 6b9dfbf8).</summary>
        public string OperationFolder = "";
        public string File = "";
        public string Backup = "";
        public CatalogFileObservation Expected;
        public string NewSha = "";
        public bool OldProven;
    }

    /// <summary>The seams of <see cref="CatalogFolder.WriteIfUnchanged"/>. Product callers set BeforeReplace (to persist the
    /// intent) and leave the rest null; the self-test drives a race after the last check (Race) and a crash between the
    /// replace and its verification (AfterReplace).</summary>
    internal sealed class CatalogWriteHooks
    {
        public Action<string> Race;
        public Action<CatalogReplaceIntent> BeforeReplace;
        public Action<string> AfterReplace;
        /// <summary><see cref="CatalogFolder.KeepInOldestName"/>'s seams, for the self-test only: a candidate's full path
        /// after it was chosen by age and before it is observed, the same path after its bytes were observed and before its
        /// write time is re-read, the same path after that re-read and before its removal, and the removed copy's full path
        /// after its removal and before the displaced bytes are renamed into its name.</summary>
        public Action<string> BeforeRotationObserve;
        public Action<string> BeforeRotationRetime;
        public Action<string> BeforeRotationRemove;
        public Action<string> AfterRotationRemoved;
        /// <summary>The held folder's final path, before the rotation's scan of the numbered names.</summary>
        public Action<string> BeforeRotationScan;
    }

    /// <summary>A folder opened for an operation (design amendment A3), or why it could not be.</summary>
    internal sealed class CatalogFolderOpen
    {
        public CatalogFolder Folder;
        public CatalogActResult Result;
        public string Reason = "";
    }

    /// <summary>One entry a folder listing found, by its path relative to the library root ("fox\\notes.txt"), with the
    /// reason it was not looked into when there is one.</summary>
    internal sealed class CatalogListed
    {
        public string Path = "";
        public bool Folder;
        public string Reason = "";
    }

    internal enum CatalogFolderAccess { Hold, ProbeRemoval, InspectRemoval, ConfirmRemoval, Remove }

    /// <summary>
    /// A library folder HELD for the length of an operation (design amendment A3): normally opened by handle with
    /// FILE_FLAG_BACKUP_SEMANTICS and FILE_FLAG_OPEN_REPARSE_POINT, sharing read and write but not delete, so it cannot be
    /// renamed, swapped or removed underneath the operation; refused when it is a link; required, by
    /// GetFinalPathNameByHandle, to sit directly under its parent's final path (the library root's, also held). Every file
    /// the methods below open, temporary and backup files included, is required by its own handle's final path to sit
    /// directly in this folder. Names are single path segments.
    /// </summary>
    internal sealed class CatalogFolder : IDisposable
    {
        private SafeFileHandle _handle;
        private SafeFileHandle _parent;
        private readonly string _identity;

        internal CatalogFolder(string path, string finalPath, SafeFileHandle handle, SafeFileHandle ownedParent, string identity, bool directoryLink)
        {
            IsDirectoryLink = directoryLink;
            Path = path;
            FinalPath = finalPath;
            _handle = handle;
            _parent = ownedParent;
            _identity = identity;
        }

        /// <summary>The folder as the caller named it: for what the user reads, never for an operation.</summary>
        internal string Path { get; private set; }

        /// <summary>The held handle's final path: where every operation goes (Join) and the parent every file it touches
        /// must have. Never the caller's spelling, which can pass through a link that changes underneath (Codex B's
        /// round-one review: OpenRoot accepts a linked library root).</summary>
        internal string FinalPath { get; private set; }

        private const string LinkIdentityPrefix = "link:";
        internal bool IsDirectoryLink { get; }
        internal string Identity { get { return IsDirectoryLink ? LinkIdentityPrefix + _identity : _identity; } }
        internal static bool IsLinkIdentity(string identity) => identity.StartsWith(LinkIdentityPrefix, StringComparison.Ordinal);

        // The handle names either an empty directory or the link object itself.
        internal void RemoveIfEmpty()
        {
            int error = CatalogFiles.MarkForDeletion(_handle);
            if (error != 0) throw new IOException("The companion folder could not be removed: " + CatalogFiles.Win32Message(error));
        }

        public void Dispose()
        {
            if (_handle != null) { _handle.Dispose(); _handle = null; }
            if (_parent != null) { _parent.Dispose(); _parent = null; }
        }

        private string Join(string name)
        {
            CatalogFiles.CheckName(name);
            if (_handle == null) throw new ObjectDisposedException("CatalogFolder");
            return System.IO.Path.Combine(FinalPath, name);
        }

        /// <summary>Null when the folder a by-name operation reaches at <see cref="FinalPath"/> is, right now, the very
        /// folder this object holds (same volume and file id); otherwise why not. Called immediately before an operation
        /// that resolves names again (File.Replace, a rename), after every callback.</summary>
        internal string Bind()
        {
            if (_handle == null) throw new ObjectDisposedException("CatalogFolder");
            string there = CatalogFiles.IdentityAt(FinalPath, true);
            Func<string, string, string> seam = CatalogFiles.BindSeam;
            if (seam != null) there = seam(FinalPath, there);
            if (there == null || !string.Equals(there, _identity, StringComparison.Ordinal))
                return "the folder at " + FinalPath + " is no longer the one the operation holds";
            return null;
        }

        /// <summary>What <paramref name="name"/> holds now, read through a handle whose final path is in this folder.</summary>
        internal CatalogFileObservation Observe(string name)
        {
            byte[] ignored;
            return CatalogFiles.ObserveAt(Join(name), FinalPath, -1, out ignored);
        }

        /// <summary>As <see cref="Observe"/>, and the bytes, refused (Unreadable) past <paramref name="maximumBytes"/>.</summary>
        internal CatalogFileObservation Read(string name, int maximumBytes, out byte[] bytes)
        {
            return CatalogFiles.ObserveAt(Join(name), FinalPath, maximumBytes, out bytes);
        }

        /// <summary>
        /// Remove <paramref name="name"/> only if it still holds <paramref name="expectedSha"/>: opened exclusively
        /// (GENERIC_READ | DELETE, no sharing, the link itself and never its target), refused when it is a folder or a
        /// link, hashed through that handle, and on a match marked for deletion through the SAME handle, so no other
        /// writer can come between the bytes proved and the bytes removed. The optional callback runs with that handle
        /// still open, before disposition. Windows can grant DELETE on a read-only file and still refuse its disposition,
        /// so a read-only file stays in place without calling back.
        /// </summary>
        internal CatalogAct RemoveIfUnchanged(string name, string expectedSha, Func<string> beforeDelete = null)
        {
            string path = Join(name);
            CatalogAct refused;
            SafeFileHandle handle = CatalogFiles.OpenProven(path, FinalPath, out refused, out FileAttributes attributes);
            if (handle == null) return refused;
            using (handle)
            {
                CatalogFileObservation now = CatalogFiles.HashHandle(handle, -1, null);
                if (now.State != CatalogFileState.Hashed) return CatalogFiles.Act(CatalogActResult.Unreadable, now, name + " " + now);
                if (!string.Equals(now.Hash, expectedSha, StringComparison.OrdinalIgnoreCase))
                    return CatalogFiles.Act(CatalogActResult.Changed, now, name + " holds other bytes than the app expected (" + now + ")");
                if (beforeDelete != null && (attributes & FileAttributes.ReadOnly) != 0)
                    return CatalogFiles.Act(CatalogActResult.ReadOnly, now, name + " is " + CatalogFiles.ReadOnlyRemovalReason);
                string refusal = beforeDelete?.Invoke();
                if (refusal != null) return CatalogFiles.Act(CatalogActResult.Unsafe, now, refusal);
                int error = CatalogFiles.MarkForDeletion(handle);
                if (error != 0) return CatalogFiles.Act(CatalogActResult.Unreadable, now, name + " could not be removed: " + CatalogFiles.Win32Message(error));
            }
            return CatalogFiles.Act(CatalogActResult.Done, null, "");
        }

        /// <summary>Rename <paramref name="name"/> to <paramref name="newName"/> in this folder only if it still holds
        /// <paramref name="expectedSha"/>, through the handle that proved it, never replacing a file already called
        /// <paramref name="newName"/> (Exists).</summary>
        internal CatalogAct RenameIfUnchanged(string name, string expectedSha, string newName)
        {
            CatalogFiles.CheckName(newName);
            return RenameToFirstAvailable(name, expectedSha, new[] { newName }, out _);
        }

        private CatalogAct RenameToFirstAvailable(string name, string expectedSha, IEnumerable<string> destinations, out string destination)
        {
            destination = null;
            CatalogAct refused;
            SafeFileHandle handle = CatalogFiles.OpenProven(Join(name), FinalPath, out refused, out _);
            if (handle == null) return refused;
            using (handle)
            {
                CatalogFileObservation now = CatalogFiles.HashHandle(handle, -1, null);
                if (now.State != CatalogFileState.Hashed) return CatalogFiles.Act(CatalogActResult.Unreadable, now, name + " " + now);
                if (!string.Equals(now.Hash, expectedSha, StringComparison.OrdinalIgnoreCase))
                    return CatalogFiles.Act(CatalogActResult.Changed, now, name + " holds other bytes than the app expected (" + now + ")");
                // The exclusive handle keeps the proof valid if another writer takes a destination first.
                foreach (string candidate in destinations)
                {
                    destination = candidate;
                    string unbound = Bind();
                    if (unbound != null) return CatalogFiles.Act(CatalogActResult.Unsafe, now, name + " was not renamed: " + unbound);
                    string landed;
                    int error = CatalogFiles.RenameHandle(handle, FinalPath, candidate, out landed);
                    if (CatalogFiles.IsExists(error)) continue;
                    if (error == CatalogFiles.RenamedElsewhere)
                        return CatalogFiles.Act(CatalogActResult.Unsafe, now, CatalogFiles.RenamedElsewhereReason(name, landed, Join(candidate)));
                    if (error != 0) return CatalogFiles.Act(CatalogActResult.Unreadable, now, name + " could not be renamed: " + CatalogFiles.Win32Message(error));
                    return CatalogFiles.Act(CatalogActResult.Done, null, "");
                }
                return CatalogFiles.Act(CatalogActResult.Exists, now, destination + " already exists");
            }
        }

        /// <summary>
        /// Write <paramref name="bytes"/> as <paramref name="name"/> only if it still is <paramref name="expected"/>
        /// (Absent or Hashed). The bytes go to a temporary file in this folder first, flushed to disk; then the target is
        /// checked against <paramref name="expected"/> once more. Expected absent: the temporary file is renamed to the
        /// name through its own handle, never over an existing file. Expected bytes: the intent goes to
        /// <see cref="CatalogWriteHooks.BeforeReplace"/>; then, immediately before File.Replace (which resolves every name
        /// again), the folder at the operation path must still be the held one (<see cref="Bind"/>), the temporary file
        /// still this call's own, and the target still <paramref name="expected"/>. After the replace the target is read
        /// back FIRST, while the displaced bytes are still there: when it does not hash to the bytes written, or cannot be
        /// read, the displaced bytes are kept (<c>&lt;name&gt;.kept-&lt;n&gt;</c>) and the result is Conflict. Only a
        /// verified target lets the backup be settled: when <paramref name="oldProven"/> (the old bytes are the app's own
        /// written row) and the backup still equals <paramref name="expected"/> it is removed through
        /// <see cref="RemoveIfUnchanged"/>; in every other case it is the user's and is kept (design amendment A7: never
        /// decided from a hash match alone). A backup that cannot be found is Conflict, never Done (Codex B's round-one
        /// review).
        /// </summary>
        internal CatalogAct WriteIfUnchanged(string name, byte[] bytes, CatalogFileObservation expected, bool oldProven, CatalogWriteHooks hooks)
        {
            string path = Join(name);
            if (bytes == null) throw new ArgumentNullException("bytes");
            if (expected == null || (expected.State != CatalogFileState.Absent && expected.State != CatalogFileState.Hashed))
                return CatalogFiles.Act(CatalogActResult.Unreadable, expected, name + " can be written only over a file whose bytes are known, or none");
            if (hooks == null) hooks = new CatalogWriteHooks();
            string newSha = CompanionProvenance.HashBytes(bytes);

            // The last check before anything is created: the target must still be what the caller decided on.
            CatalogFileObservation before = Observe(name);
            if (!before.SameAs(expected))
                return CatalogFiles.Act(CatalogActResult.Changed, before, name + " changed since it was looked at (" + expected + ", now " + before + ")");

            string tempName = "." + name + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Func<string, string, string> seam = CatalogFiles.TempPathSeam;
            string tempPath = seam != null ? seam(FinalPath, tempName) : Join(tempName);
            SafeFileHandle temp = CatalogFiles.CreateTemp(tempPath);
            if (temp.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                temp.Dispose();
                return CatalogFiles.Act(CatalogActResult.Unreadable, null, "a temporary file for " + name + " could not be created: " + CatalogFiles.Win32Message(error));
            }
            bool tempHeld = true;
            try
            {
                string outside = CatalogFiles.ContainmentProblem(temp, FinalPath);
                if (outside != null)
                    return CatalogFiles.Act(CatalogActResult.Unsafe, null, "the temporary file for " + name + " " + outside);
                CatalogFiles.WriteAll(temp, bytes);

                if (expected.State == CatalogFileState.Absent)
                {
                    if (hooks.Race != null) hooks.Race(path);
                    string unbound = Bind();
                    if (unbound != null) return CatalogFiles.Act(CatalogActResult.Unsafe, null, name + " was not written: " + unbound);
                    string landed;
                    int error = CatalogFiles.RenameHandle(temp, FinalPath, name, out landed);
                    if (error != 0)
                    {
                        // The temporary file is this call's own, wherever the rename left it: it goes through its handle, and
                        // whether that removal took is that call's answer, never assumed.
                        int unremoved = CatalogFiles.MarkForDeletion(temp);
                        temp.Dispose();
                        tempHeld = false;
                        CatalogFileObservation there = Observe(name);
                        if (CatalogFiles.IsExists(error))
                            return CatalogFiles.Act(CatalogActResult.Changed, there, name + " appeared before it was written (now " + there + ")");
                        if (error == CatalogFiles.RenamedElsewhere)
                            return CatalogFiles.Act(CatalogActResult.Unsafe, there, CatalogFiles.CreatedElsewhereReason(name, landed, Join(name), unremoved));
                        return CatalogFiles.Act(CatalogActResult.Unreadable, there, name + " could not be written: " + CatalogFiles.Win32Message(error));
                    }
                    temp.Dispose();
                    tempHeld = false;
                    CatalogFileObservation created = Observe(name);
                    if (created.State != CatalogFileState.Hashed || !string.Equals(created.Hash, newSha, StringComparison.OrdinalIgnoreCase))
                        return CatalogFiles.Act(CatalogActResult.Changed, created, name + " does not read back as the bytes written (now " + created + ")");
                    CatalogAct createdDone = CatalogFiles.Act(CatalogActResult.Done, created, "");
                    createdDone.TargetWritten = true;
                    return createdDone;
                }

                // File.Replace needs the temporary file closed. Its identity is kept, so the name it is replaced from can
                // be bound to this very file at the replace itself.
                string tempIdentity = CatalogFiles.IdentityOf(temp);
                temp.Dispose();
                tempHeld = false;
                string backupName = "." + name + "." + Guid.NewGuid().ToString("N") + ".replaced";
                try
                {
                    if (hooks.BeforeReplace != null)
                        hooks.BeforeReplace(new CatalogReplaceIntent
                        {
                            Folder = Path, OperationFolder = FinalPath, File = name, Backup = backupName, Expected = expected,
                            NewSha = newSha, OldProven = oldProven,
                        });
                    // Checked at the replace itself, after the intent callback: File.Replace resolves the temporary file, the
                    // target and the backup by name again, so the folder those names reach must still be the held one, the
                    // temporary file still this call's, and the target still what the caller decided on. STATED LIMIT: this is
                    // a PREFLIGHT identity check before a by-name replace, not an atomic binding of the leaf names (the probe
                    // handles close before File.Replace opens the names again); a late change is caught by the read-back and
                    // the backup handling below, and by the intent's recovery after a crash.
                    string unbound = Bind();
                    if (unbound == null) unbound = CatalogFiles.SameFileAt(tempPath, tempIdentity, FinalPath);
                    if (unbound != null)
                    {
                        RemoveIfUnchanged(tempName, newSha);
                        return CatalogFiles.Act(CatalogActResult.Unsafe, null, name + " was not replaced: " + unbound);
                    }
                    CatalogFileObservation last = Observe(name);
                    if (!last.SameAs(expected))
                    {
                        RemoveIfUnchanged(tempName, newSha);
                        return CatalogFiles.Act(CatalogActResult.Changed, last, name + " changed since it was looked at (" + expected + ", now " + last + ")");
                    }
                    if (hooks.Race != null) hooks.Race(path);
                    File.Replace(tempPath, path, Join(backupName), true);
                }
                catch (Exception ex)
                {
                    // Nothing was replaced, or the replace stopped part way: the temporary file goes only if it still
                    // holds these bytes, and a backup the replace made is the user's and stays, under its name.
                    RemoveIfUnchanged(tempName, newSha);
                    CatalogFileObservation backupSeen = Observe(backupName);
                    CatalogFileObservation there = Observe(name);
                    if (ex is FileNotFoundException && backupSeen.State == CatalogFileState.Absent)
                        return CatalogFiles.Act(CatalogActResult.Changed, there, name + " was removed before it was replaced (now " + there + ")");
                    CatalogAct failed = CatalogFiles.Act(CatalogActResult.Unreadable, there, name + (backupSeen.State == CatalogFileState.Absent ? " could not be replaced: " : " replacement was interrupted: ") + ex.Message);
                    if (backupSeen.State != CatalogFileState.Absent)
                    {
                        failed.Kept = backupName;
                        failed.KeptUnverified = backupSeen.State != CatalogFileState.Hashed;
                    }
                    if (!(ex is IOException) && !(ex is UnauthorizedAccessException)) throw;
                    return failed;
                }
                if (hooks.AfterReplace != null) hooks.AfterReplace(path);

                // The target is verified FIRST, while the bytes it displaced are still under the backup name. A target
                // that does not read back as the bytes written keeps them, whoever they belonged to, and says Conflict.
                CatalogFileObservation after = Observe(name);
                if (after.State != CatalogFileState.Hashed || !string.Equals(after.Hash, newSha, StringComparison.OrdinalIgnoreCase))
                {
                    CatalogDisplaced held = KeepDisplaced(backupName, name);
                    CatalogAct conflict = CatalogFiles.Act(CatalogActResult.Conflict, after,
                        name + " does not read back as the bytes written (now " + after + "); " + held.Describe());
                    conflict.Kept = held.Name;
                    conflict.KeptUnverified = held.Unverified;
                    return conflict;
                }
                // From here on the target holds the bytes written, whatever becomes of the displaced ones: every result says
                // so (TargetWritten), a Conflict included (Codex F's review of 93a95ee9).
                CatalogDisplaced settled = SettleBackup(backupName, name, expected, oldProven);
                if (settled.Missing)
                {
                    CatalogAct missing = CatalogFiles.Act(CatalogActResult.Conflict, after,
                        name + " was replaced, and " + settled.Describe() + " under " + backupName + ", so the earlier version is not accounted for");
                    missing.TargetWritten = true;
                    return missing;
                }
                if (settled.Unresolved)
                {
                    CatalogAct unresolved = CatalogFiles.Act(CatalogActResult.Conflict, after, name + " was replaced, and " + settled.Describe());
                    unresolved.Kept = settled.Name;
                    unresolved.KeptUnverified = true;
                    unresolved.TargetWritten = true;
                    return unresolved;
                }
                CatalogAct done = CatalogFiles.Act(CatalogActResult.Done, after, "");
                done.Kept = settled.Name;
                done.KeptUnverified = settled.Unverified;
                done.TargetWritten = true;
                return done;
            }
            finally
            {
                if (tempHeld)
                {
                    // A return or throw while the temporary file is still open under its own name: this call created it
                    // (CREATE_NEW, shared for reading only), so it goes through the handle that wrote it.
                    CatalogFiles.MarkForDeletion(temp);
                    temp.Dispose();
                }
            }
        }

        /// <summary>The bytes a VERIFIED replace displaced: removed only when they are the app's own
        /// (<paramref name="oldProven"/>) and still equal <paramref name="expected"/>; otherwise kept for the user as
        /// <c>&lt;name&gt;.kept-&lt;n&gt;</c>. A backup that is not there is Missing for both kinds, never settled.</summary>
        private CatalogDisplaced SettleBackup(string backupName, string name, CatalogFileObservation expected, bool oldProven)
        {
            if (oldProven)
            {
                CatalogAct removed = RemoveIfUnchanged(backupName, expected.Hash);
                if (removed.Result == CatalogActResult.Done) return new CatalogDisplaced { Removed = true };
                if (removed.Result == CatalogActResult.AlreadyAbsent) return new CatalogDisplaced { Missing = true };
                if (removed.Result != CatalogActResult.Changed)
                    return new CatalogDisplaced { Name = backupName, Unverified = true, Unresolved = true, Reason = removed.ToString() };
                return KeepAs(backupName, name, removed.Now.Hash);
            }
            return KeepDisplaced(backupName, name);
        }

        /// <summary>The displaced bytes kept for the user as <c>&lt;name&gt;.kept-&lt;n&gt;</c> (under the backup name
        /// when no rename can be made), Missing when they are not there, Unverified when they cannot be read.</summary>
        private CatalogDisplaced KeepDisplaced(string backupName, string name)
        {
            CatalogFileObservation seen = Observe(backupName);
            if (seen.State == CatalogFileState.Absent) return new CatalogDisplaced { Missing = true };
            if (seen.State != CatalogFileState.Hashed)
                return new CatalogDisplaced { Name = backupName, Unverified = true, Unresolved = true, Reason = seen.ToString() };
            return KeepAs(backupName, name, seen.Hash);
        }

        /// <summary>Rename the displaced bytes <paramref name="backupName"/>, which were seen to hash to
        /// <paramref name="keepSha"/>, to the first free <c>&lt;name&gt;.kept-&lt;n&gt;</c>, through the handle that proves
        /// them. A kept name is returned only when that handle proved the bytes there: Done names the new name; Exists for
        /// every n leaves them, proved, under the backup name. Gone by the time of the rename is Missing; any other answer
        /// (Changed, Unsafe, unreadable) is Unresolved, never a verified copy (Codex B's review of 6b9dfbf8: AlreadyAbsent
        /// was answered with the backup name, unverified false).</summary>
        internal CatalogDisplaced KeepAs(string backupName, string name, string keepSha)
        {
            string keptName;
            CatalogAct renamed = RenameToFirstAvailable(backupName, keepSha, KeptNames(name), out keptName);
            if (renamed.Result != CatalogActResult.Done && renamed.Result != CatalogActResult.Exists)
            {
                if (renamed.Result == CatalogActResult.AlreadyAbsent) return new CatalogDisplaced { Missing = true };
                return new CatalogDisplaced { Name = backupName, Unverified = true, Unresolved = true, Reason = renamed.ToString() };
            }
            return new CatalogDisplaced { Name = renamed.Result == CatalogActResult.Done ? keptName : backupName };
        }

        private static IEnumerable<string> KeptNames(string name)
        {
            for (int n = 1; n <= CatalogFiles.MaximumKept; n++) yield return KeptName(name, n);
        }

        /// <summary>
        /// N-studio-replacement-copies-01: for a caller that bounds its kept copies, the displaced bytes
        /// <paramref name="backupName"/> (seen to hash to <paramref name="keepSha"/>) that <see cref="KeepAs"/> left under
        /// the backup name because every numbered name of <paramref name="name"/> was taken. A caller that replaces the
        /// same file again and again (Studio's Install) would otherwise add one GUID-named backup per replacement with no
        /// bound. The numbered copy written EARLIEST (its last-write time, which a replace gives the bytes it installs and
        /// a rename keeps; ties go to the lower number) is removed through the handle that proves its bytes, and the
        /// displaced bytes are renamed to its name through theirs, so the folder keeps <see cref="CatalogFiles.MaximumKept"/>
        /// numbered copies and no backup.
        ///
        /// A candidate that cannot be proved or removed (in use, changed, unreadable) is skipped for the next oldest, so one
        /// copy held open cannot push the folder past the bound. A candidate is removed only if, after its bytes were hashed,
        /// its write time is still the one that chose it: a copy replaced between the choice and the hash is newer than it
        /// was chosen for and stays. A numbered name confirmed absent by the scan is taken first, with nothing removed, and
        /// so is a candidate found absent at its observation, its write-time re-read or its removal (no next copy pays for
        /// it). Only
        /// when no candidate can be removed do the bytes keep the backup name (<see cref="CatalogDisplaced.OverLimit"/>), and
        /// only after they are proved again there (else Missing or Unresolved, with nothing removed). Once a copy has been
        /// removed (<see cref="CatalogDisplaced.Evicted"/>), the rename's outcome is returned as it is: Done, the backup gone
        /// (Missing), other bytes or an unreadable file there (Unresolved), or another file in the freed name (Exists: the
        /// backup still holds the verified bytes).
        /// </summary>
        internal CatalogDisplaced KeepInOldestName(string backupName, string name, string keepSha, CatalogWriteHooks hooks = null)
        {
            if (hooks != null && hooks.BeforeRotationScan != null) hooks.BeforeRotationScan(FinalPath);
            var candidates = new List<KeyValuePair<long, int>>();
            var vacant = new List<int>();
            for (int n = 1; n <= CatalogFiles.MaximumKept; n++)
            {
                long written;
                bool absent;
                if (CatalogFiles.TryWrittenAt(Join(KeptName(name, n)), FinalPath, out written, out absent))
                    candidates.Add(new KeyValuePair<long, int>(written, n));
                else if (absent) vacant.Add(n);
            }
            // A numbered name confirmed absent since KeepAs found them all taken (not merely unreadable): the bytes take it,
            // through the same hash-bound rename that never overwrites, and nothing is removed (Codex F's review of 4bbf4a66).
            foreach (int n in vacant)
            {
                CatalogDisplaced taken;
                if (TryTakeVacant(backupName, keepSha, KeptName(name, n), out taken)) return taken;
            }
            candidates.Sort((a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Value.CompareTo(b.Value));
            foreach (KeyValuePair<long, int> candidate in candidates)
            {
                string keptName = KeptName(name, candidate.Value);
                if (hooks != null && hooks.BeforeRotationObserve != null) hooks.BeforeRotationObserve(Join(keptName));
                CatalogFileObservation seen = Observe(keptName);
                // A candidate found absent here, or gone at its re-time read or its removal below, is a vacancy the host has
                // observed: the bytes take that name as the vacant pass's would, and no other copy is evicted for them (Codex
                // F's review of 93a95ee9). Another file in the name first (Exists) goes on to the next candidate.
                CatalogDisplaced vacated;
                if (seen.State == CatalogFileState.Absent && TryTakeVacant(backupName, keepSha, keptName, out vacated)) return vacated;
                if (seen.State != CatalogFileState.Hashed) continue;
                if (hooks != null && hooks.BeforeRotationRetime != null) hooks.BeforeRotationRetime(Join(keptName));
                long retimed;
                bool goneAtRetime;
                bool retimeRead = CatalogFiles.TryWrittenAt(Join(keptName), FinalPath, out retimed, out goneAtRetime);
                // Absent at the re-time read is the same observed vacancy (the lead's ruling on round 4's residuals); a
                // changed write time or an unreadable name still passes the candidate over.
                if (goneAtRetime && TryTakeVacant(backupName, keepSha, keptName, out vacated)) return vacated;
                if (!retimeRead || retimed != candidate.Key) continue;
                if (hooks != null && hooks.BeforeRotationRemove != null) hooks.BeforeRotationRemove(Join(keptName));
                CatalogAct removal = RemoveIfUnchanged(keptName, seen.Hash);
                if (removal.Result == CatalogActResult.AlreadyAbsent && TryTakeVacant(backupName, keepSha, keptName, out vacated)) return vacated;
                if (removal.Result != CatalogActResult.Done) continue;
                if (hooks != null && hooks.AfterRotationRemoved != null) hooks.AfterRotationRemoved(Join(keptName));
                CatalogAct renamed = RenameIfUnchanged(backupName, keepSha, keptName);
                if (renamed.Result == CatalogActResult.Done) return new CatalogDisplaced { Name = keptName, Evicted = keptName };
                if (renamed.Result == CatalogActResult.AlreadyAbsent)
                    return new CatalogDisplaced { Missing = true, Evicted = keptName, Reason = renamed.ToString() };
                if (renamed.Result == CatalogActResult.Exists) return new CatalogDisplaced { Name = backupName, Evicted = keptName };
                return new CatalogDisplaced { Name = backupName, Unverified = true, Unresolved = true, Evicted = keptName, Reason = renamed.ToString() };
            }
            // Exhausted, and no copy was removed. The backup was last proved before the scan, so prove it again before its
            // name is reported as holding the previous definition (Codex F's review of 4bbf4a66).
            CatalogFileObservation still = Observe(backupName);
            if (still.State == CatalogFileState.Absent) return new CatalogDisplaced { Missing = true, Reason = backupName + " is " + still };
            if (still.State != CatalogFileState.Hashed || !string.Equals(still.Hash, keepSha, StringComparison.OrdinalIgnoreCase))
                return new CatalogDisplaced { Name = backupName, Unverified = true, Unresolved = true, Reason = backupName + " is " + still };
            return new CatalogDisplaced { Name = backupName, OverLimit = true };
        }

        /// <summary><see cref="KeepInOldestName"/>'s move into a numbered name seen free, with nothing removed for it: the
        /// hash-bound rename that never overwrites. False only when another file holds the name first (Exists), so the
        /// caller goes on; otherwise true with the outcome: <paramref name="keptName"/> (Done), Missing (the backup is
        /// gone) or Unresolved (any other answer, the backup name last seen).</summary>
        private bool TryTakeVacant(string backupName, string keepSha, string keptName, out CatalogDisplaced outcome)
        {
            CatalogAct moved = RenameIfUnchanged(backupName, keepSha, keptName);
            outcome = null;
            if (moved.Result == CatalogActResult.Exists) return false;
            if (moved.Result == CatalogActResult.Done) outcome = new CatalogDisplaced { Name = keptName };
            else if (moved.Result == CatalogActResult.AlreadyAbsent) outcome = new CatalogDisplaced { Missing = true, Reason = moved.ToString() };
            else outcome = new CatalogDisplaced { Name = backupName, Unverified = true, Unresolved = true, Reason = moved.ToString() };
            return true;
        }

        private static string KeptName(string name, int n)
        {
            return name + ".kept-" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>A subfolder of this folder, held the same way and required to sit directly in it. The caller keeps this
        /// folder open while the child is in use.</summary>
        internal CatalogFolderOpen OpenChild(string name)
        {
            return CatalogFiles.OpenHeld(Join(name), FinalPath, null);
        }

        /// <summary>Remove the subfolder <paramref name="name"/> only when it is empty, never a link, through a handle
        /// whose final path is in this folder.</summary>
        internal CatalogAct RemoveChildIfEmpty(string name)
        {
            return CatalogFiles.RemoveDirectoryIfEmpty(Join(name), FinalPath);
        }
    }

    /// <summary>
    /// The catalog install's file primitives (N-shipped-shimeji-tick-01, design 1.3 and amendment A3): a file is looked at
    /// only by opening it, and removed or renamed only through the handle that proved its bytes, with no gap between the
    /// proof and the act. No File.Exists, File.Delete or recursive Directory.Delete here or in CatalogTickInstall
    /// (runtime-hardening-selftest.ps1, lane bl/c r4 H4). The P/Invoke follows CompanionXmlValidator's local-file open.
    /// </summary>
    internal static class CatalogFiles
    {
        private const uint GenericRead = 0x80000000;
        private const uint GenericWrite = 0x40000000;
        private const uint Delete = 0x00010000;
        private const uint FileReadAttributes = 0x00000080;
        // FILE_TRAVERSE participates in share checking without granting directory enumeration.
        private const uint FileTraverse = 0x00000020;
        /// <summary>FILE_LIST_DIRECTORY. A held folder is opened with it because a handle that may only read attributes
        /// takes no part in share checks: such a handle did NOT keep the folder from being renamed once no file in it
        /// was open (found by round two's move of the race point to the replace itself).</summary>
        private const uint FileListDirectory = 0x00000001;
        private const uint ShareRead = 0x00000001;
        private const uint ShareWrite = 0x00000002;
        private const uint ShareDelete = 0x00000004;
        private const uint CreateNew = 1;
        private const uint OpenExisting = 3;
        private const uint FileAttributeNormal = 0x00000080;
        private const uint FileFlagOpenReparsePoint = 0x00200000;
        private const uint FileFlagBackupSemantics = 0x02000000;
        private const uint FileFlagSequentialScan = 0x08000000;
        private const int FileRenameInfoClass = 3;
        private const int FileDispositionInfoClass = 4;
        private const int FileAttributeTagInfoClass = 9;
        private const uint MountPointTag = 0xA0000003;
        private const uint SymbolicLinkTag = 0xA000000C;

        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;
        private const int ErrorSharingViolation = 32;
        private const int ErrorLockViolation = 33;
        private const int ErrorFileExists = 80;
        private const int ErrorDirNotEmpty = 145;
        private const int ErrorAlreadyExists = 183;

        /// <summary>The exclusive open behind a removal or rename is retried this many times, this far apart, while
        /// another program holds the file (a background reader such as a thumbnail), then reported as in use.</summary>
        internal const int ExclusiveAttempts = 5;
        internal const int ExclusiveRetryMilliseconds = 40;
        internal const int MaximumKept = 999;
        private const int MaximumListDepth = 32;

        internal const string InUseReason = "in use by another program; try again when it is closed";
        internal const string ReadOnlyRemovalReason = "read-only. Clear the read-only attribute and try again";
        internal const string LinkReason = "a folder or a link, not a file the app wrote";

        /// <summary>Self-test only, null in the product: where WriteIfUnchanged puts its temporary file, given the held
        /// folder and the temporary name. The containment control points it outside the folder.</summary>
        internal static Func<string, string, string> TempPathSeam;

        /// <summary>Self-test only, null in the product: given a held folder's final path and the identity a by-name open
        /// of it found, the identity <see cref="CatalogFolder.Bind"/> compares. The binding control answers another
        /// folder's identity, as a link swapped above the held folder would, with no real redirection.</summary>
        internal static Func<string, string, string> BindSeam;

        /// <summary>Self-test only. At this exact path, classify a real directory link as having an unsupported tag.</summary>
        [ThreadStatic] internal static string UnsupportedRemovalTagPathForSelfTest;

        /// <summary>Self-test observer called after a real digest has been computed, with its handle and byte count.</summary>
        [ThreadStatic] internal static Action<SafeFileHandle, long> DigestComputedForSelfTest;

        /// <summary>A file or folder's identity: its volume serial number and file id.</summary>
        private static string IdentityOf(ByHandleFileInformation information)
        {
            return information.VolumeSerialNumber.ToString("x8", System.Globalization.CultureInfo.InvariantCulture) + ":" +
                information.FileIndexHigh.ToString("x8", System.Globalization.CultureInfo.InvariantCulture) +
                information.FileIndexLow.ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
        }

        /// <summary>The identity of the file behind <paramref name="handle"/>, or null when it cannot be read.</summary>
        internal static string IdentityOf(SafeFileHandle handle)
        {
            ByHandleFileInformation information;
            return GetFileInformationByHandle(handle, out information) ? IdentityOf(information) : null;
        }

        /// <summary>The identity of what <paramref name="path"/> names now, opened by name for attributes only and
        /// sharing everything (a folder when <paramref name="folder"/>), the link itself and never its target; null when it
        /// cannot be opened.</summary>
        internal static string IdentityAt(string path, bool folder)
        {
            using (SafeFileHandle probe = CreateFile(path, FileReadAttributes, ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting,
                       FileFlagOpenReparsePoint | (folder ? FileFlagBackupSemantics : 0), IntPtr.Zero))
            {
                if (probe.IsInvalid) return null;
                return IdentityOf(probe);
            }
        }

        /// <summary>Null when <paramref name="path"/> names, now, the file whose identity is <paramref name="identity"/>,
        /// directly in <paramref name="folderFinal"/>; otherwise why not.</summary>
        internal static string SameFileAt(string path, string identity, string folderFinal)
        {
            using (SafeFileHandle probe = CreateFile(path, FileReadAttributes, ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting,
                       FileFlagOpenReparsePoint, IntPtr.Zero))
            {
                if (probe.IsInvalid) return Path.GetFileName(path) + " could not be opened: " + Win32Message(Marshal.GetLastWin32Error());
                string outside = ContainmentProblem(probe, folderFinal);
                if (outside != null) return Path.GetFileName(path) + " " + outside;
                string now = IdentityOf(probe);
                if (identity == null || now == null || !string.Equals(now, identity, StringComparison.Ordinal))
                    return Path.GetFileName(path) + " is no longer the file this operation wrote";
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            internal uint FileAttributes;
            internal System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            internal System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            internal System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            internal uint VolumeSerialNumber;
            internal uint FileSizeHigh;
            internal uint FileSizeLow;
            internal uint NumberOfLinks;
            internal uint FileIndexHigh;
            internal uint FileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileAttributeTagInfo
        {
            internal FileAttributes Attributes;
            internal uint Tag;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileDispositionInfo
        {
            [MarshalAs(UnmanagedType.U1)]
            internal bool DeleteFile;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            IntPtr securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation information);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileAttributeTagInfo info, uint size);

        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, uint length, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, ref FileDispositionInfo information, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass, IntPtr information, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool ReadFile(SafeFileHandle file, [Out] byte[] buffer, int toRead, out int read, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool WriteFile(SafeFileHandle file, byte[] buffer, int toWrite, out int written, IntPtr overlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FlushFileBuffers(SafeFileHandle file);

        // ---- looking ----------------------------------------------------------------------------------------------

        /// <summary>
        /// What is at <paramref name="path"/> now, by a real open (GENERIC_READ, sharing read, the link itself and never
        /// its target): Absent only when the open says the file or its folder is not there; NotAFile for a folder or a
        /// link; Unreadable with the reason for everything else (a sharing violation is "in use"); Hashed otherwise.
        /// </summary>
        internal static CatalogFileObservation Observe(string path)
        {
            byte[] ignored;
            return ObserveAt(path, null, -1, out ignored);
        }

        /// <summary>As <see cref="Observe"/>, with the bytes read through the same handle, refused past
        /// <paramref name="maximumBytes"/>.</summary>
        internal static CatalogFileObservation Read(string path, int maximumBytes, out byte[] bytes)
        {
            return ObserveAt(path, null, maximumBytes, out bytes);
        }

        internal static CatalogFileObservation ObserveAt(string path, string folderFinal, int maximumBytes, out byte[] bytes,
            Action<SafeFileHandle> afterAdmission = null, bool computeDigest = true)
        {
            bytes = null;
            Action<string> opening = OpenSeam;
            if (opening != null) opening(path);
            SafeFileHandle handle;
            try
            {
                handle = CreateFile(path, GenericRead, ShareRead, IntPtr.Zero, OpenExisting,
                    FileFlagOpenReparsePoint | FileFlagBackupSemantics | FileFlagSequentialScan, IntPtr.Zero);
            }
            catch (Exception ex)
            {
                return new CatalogFileObservation { State = CatalogFileState.Unreadable, Reason = ex.Message };
            }
            using (handle)
            {
                if (handle.IsInvalid)
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == ErrorFileNotFound || error == ErrorPathNotFound)
                        return new CatalogFileObservation { State = CatalogFileState.Absent };
                    if (error == ErrorSharingViolation || error == ErrorLockViolation)
                    {
                        // Held by another program. A folder held that way is still a folder, so its kind is asked of a
                        // handle that reads attributes only and shares everything.
                        if (IsFolderOrLink(path)) return new CatalogFileObservation { State = CatalogFileState.NotAFile, Reason = LinkReason };
                        return new CatalogFileObservation { State = CatalogFileState.Unreadable, Reason = InUseReason, InUse = true };
                    }
                    return new CatalogFileObservation { State = CatalogFileState.Unreadable, Reason = Win32Message(error) };
                }
                ByHandleFileInformation information;
                if (!GetFileInformationByHandle(handle, out information))
                    return new CatalogFileObservation { State = CatalogFileState.Unreadable, Reason = Win32Message(Marshal.GetLastWin32Error()) };
                if (((FileAttributes)information.FileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    return new CatalogFileObservation { State = CatalogFileState.NotAFile, Reason = LinkReason };
                if (folderFinal != null)
                {
                    string outside = ContainmentProblem(handle, folderFinal);
                    if (outside != null) return new CatalogFileObservation { State = CatalogFileState.Unreadable, Reason = outside };
                }
                // Refuse a known oversized file before reading. The streaming check below still
                // bounds the bytes if the size changes after this observation.
                ulong length = ((ulong)information.FileSizeHigh << 32) | information.FileSizeLow;
                if (maximumBytes >= 0 && length > (ulong)maximumBytes) return OversizedFile(maximumBytes);
                if (afterAdmission != null) afterAdmission(handle);
                Action<string> payload = PayloadReadSeam;
                if (payload != null) payload(path);
                using (var collected = maximumBytes >= 0 ? new MemoryStream() : null)
                {
                    CatalogFileObservation seen = ReadHandle(handle, maximumBytes, collected, computeDigest);
                    if (seen.ReadSucceeded && collected != null) bytes = collected.ToArray();
                    return seen;
                }
            }
        }

        /// <summary>Self-test only: called with the path of each file <see cref="ObserveAt"/> goes on to read, after every
        /// check that refuses it unread, so a case can show a file was never read (N-catalog-oversized-standin-loop-01,
        /// catfix-1207). The read is hashed unless the caller passed computeDigest false, as the gallery read
        /// (<see cref="ReadGalleryPetXml"/>) does: it reads the bytes with no digest (catfu-1208). Null in the product.</summary>
        internal static Action<string> PayloadReadSeam;

        /// <summary>Self-test only: called with the path of each file <see cref="ObserveAt"/> opens and each folder
        /// <see cref="OpenFolder"/> opens, before the open, so a case can count the opens a check makes
        /// (N-catalog-card-token-library-scan-01, catfix-1207 round 2). Null in the product.</summary>
        internal static Action<string> OpenSeam;

        private static CatalogFileObservation OversizedFile(int maximumBytes)
        {
            return new CatalogFileObservation { State = CatalogFileState.Unreadable, TooLarge = true, Reason = "larger than " + maximumBytes + " bytes" };
        }

        /// <summary>The last-write time (UTC file time) of the plain file at <paramref name="path"/>, read through a handle
        /// that asks for attributes only and shares everything, so nothing is read or held; false when it is absent, a folder
        /// or a link, or not directly in <paramref name="folderFinal"/> (N-studio-replacement-copies-01).
        /// <paramref name="absent"/> is true only when the open failed because no file has that name (ERROR_FILE_NOT_FOUND),
        /// never for a link, a folder, an unreadable name or one outside the folder.</summary>
        internal static bool TryWrittenAt(string path, string folderFinal, out long writtenUtc, out bool absent)
        {
            writtenUtc = 0;
            absent = false;
            using (SafeFileHandle probe = CreateFile(path, FileReadAttributes, ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting,
                       FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero))
            {
                if (probe.IsInvalid)
                {
                    absent = Marshal.GetLastWin32Error() == ErrorFileNotFound;
                    return false;
                }
                ByHandleFileInformation information;
                if (!GetFileInformationByHandle(probe, out information)) return false;
                if (((FileAttributes)information.FileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
                if (ContainmentProblem(probe, folderFinal) != null) return false;
                writtenUtc = ((long)(uint)information.LastWriteTime.dwHighDateTime << 32) | (uint)information.LastWriteTime.dwLowDateTime;
                return true;
            }
        }

        private static bool IsFolderOrLink(string path)
        {
            using (SafeFileHandle probe = CreateFile(path, FileReadAttributes, ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting,
                       FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero))
            {
                if (probe.IsInvalid) return false;
                ByHandleFileInformation information;
                return GetFileInformationByHandle(probe, out information) &&
                    ((FileAttributes)information.FileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0;
            }
        }

        /// <summary>The SHA-256 of what <paramref name="handle"/> reads from its current position (a fresh handle reads from
        /// the start), optionally copying the bytes into <paramref name="collect"/> up to <paramref name="maximumBytes"/>.</summary>
        internal static CatalogFileObservation HashHandle(SafeFileHandle handle, int maximumBytes, MemoryStream collect)
        {
            return ReadHandle(handle, maximumBytes, collect, computeDigest: true);
        }

        private static CatalogFileObservation ReadHandle(SafeFileHandle handle, int maximumBytes, MemoryStream collect, bool computeDigest)
        {
            using (IncrementalHash sha = computeDigest ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null)
            {
                var buffer = new byte[81920];
                long total = 0;
                while (true)
                {
                    int read;
                    int wanted = collect == null ? buffer.Length : (int)Math.Min(buffer.Length, maximumBytes - total + 1);
                    if (!ReadFile(handle, buffer, wanted, out read, IntPtr.Zero))
                    {
                        int error = Marshal.GetLastWin32Error();
                        bool locked = error == ErrorLockViolation;
                        return new CatalogFileObservation { State = CatalogFileState.Unreadable, Reason = locked ? InUseReason : Win32Message(error), InUse = locked };
                    }
                    if (read == 0) break;
                    total += read;
                    if (collect != null)
                    {
                        if (total > maximumBytes)
                            return OversizedFile(maximumBytes);
                        collect.Write(buffer, 0, read);
                    }
                    sha?.AppendData(buffer, 0, read);
                }
                if (sha == null) return new CatalogFileObservation { State = CatalogFileState.Read };
                byte[] digest = sha.GetHashAndReset();
                DigestComputedForSelfTest?.Invoke(handle, total);
                var hex = new StringBuilder(64);
                foreach (byte b in digest) hex.Append(b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
                return new CatalogFileObservation { State = CatalogFileState.Hashed, Hash = hex.ToString() };
            }
        }

        /// <summary>Read the named installed pet from one configured root. Only a genuine absence
        /// permits the caller to try its next root. The configured root is followed and held, including on a network share.</summary>
        internal static CatalogActResult ReadGalleryPetXml(string libraryRoot, string id, int maximumBytes,
            out byte[] bytes, out string error, Action<SafeFileHandle> afterAdmission = null)
        {
            bytes = null;
            error = null;
            try
            {
                if (!SecureDownload.IsSafeId(id) || string.IsNullOrEmpty(libraryRoot) || !Path.IsPathFullyQualified(libraryRoot) || maximumBytes < 0)
                {
                    error = "The installed pet needs a valid ID and an absolute library path.";
                    return CatalogActResult.Unsafe;
                }
                string path = Path.GetFullPath(libraryRoot);
                SafeFileHandle root;
                string rootFinal;
                CatalogFolderOpen refused = OpenRoot(path, id, out root, out rootFinal, FileTraverse | FileReadAttributes);
                if (refused != null)
                {
                    if (refused.Result == CatalogActResult.AlreadyAbsent && !GalleryRootWasMissing(path))
                    {
                        error = "The configured pet library or one of its parents could not be resolved.";
                        return CatalogActResult.Unsafe;
                    }
                    error = refused.Reason;
                    return refused.Result;
                }
                using (root)
                {
                    string rootId = IdentityOf(root);
                    string rootPath = rootFinal.EndsWith(":", StringComparison.Ordinal) ? rootFinal + "\\" : rootFinal;
                    string entryPath = rootFinal + "\\" + id;
                    SafeFileHandle entry = CreateFile(entryPath, FileTraverse | FileReadAttributes, ShareRead | ShareWrite, IntPtr.Zero,
                        OpenExisting, FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero);
                    CatalogFolderOpen opened = CheckHeld(entryPath, rootFinal, null, entry);
                    using (opened.Folder)
                    {
                        if (rootId == null || rootId != IdentityAt(rootPath, true))
                        {
                            error = "The configured pet library changed while opening the entry.";
                            return CatalogActResult.Unsafe;
                        }
                        if (opened.Folder == null)
                        {
                            error = opened.Reason;
                            return opened.Result;
                        }
                        if (!GalleryParentIs(entry, rootId))
                        {
                            error = "The opened pet entry does not belong to the held library.";
                            return CatalogActResult.Unsafe;
                        }
                        string entryId = IdentityOf(entry);
                        string folder = opened.Folder.FinalPath;
                        CatalogFileObservation seen = ObserveAt(Path.Combine(folder, "animations.xml"), folder,
                            maximumBytes, out bytes, file =>
                            {
                                if (!GalleryParentIs(file, entryId))
                                    throw new IOException("The opened pet XML does not belong to the held entry.");
                                if (afterAdmission != null) afterAdmission(file);
                            }, computeDigest: false);
                        if (seen.ReadSucceeded) return CatalogActResult.Done;
                        if (seen.State == CatalogFileState.Absent && entryId != null && entryId == IdentityAt(folder, true))
                        {
                            error = "The installed pet XML is missing.";
                            return CatalogActResult.AlreadyAbsent;
                        }
                        error = seen.TooLarge ? "Pet file too large." : seen.State == CatalogFileState.Absent
                            ? "The pet entry changed while opening its XML." : seen.Reason;
                        return seen.State == CatalogFileState.NotAFile ? CatalogActResult.NotAFile : CatalogActResult.Unreadable;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                ex is ArgumentException || ex is NotSupportedException || ex is System.Security.SecurityException)
            {
                bytes = null;
                error = ex.Message;
                return CatalogActResult.Unreadable;
            }
        }

        private static bool GalleryParentIs(SafeFileHandle child, string heldParentId)
        {
            string final = FinalPathOf(child);
            string parent = final == null ? null : Path.GetDirectoryName(final);
            return heldParentId != null && parent != null && heldParentId == IdentityAt(parent, true);
        }

        // A failed following open can also mean a dangling configured link. Locate the nearest
        // existing component without following its last segment. A missing child of a resolved
        // directory is absent; an existing but unreachable component is a refusal.
        private static bool GalleryRootWasMissing(string root)
        {
            for (string path = root; path != null; path = Path.GetDirectoryName(path))
            {
                using (SafeFileHandle entry = CreateFile(path, FileReadAttributes, ShareRead | ShareWrite | ShareDelete,
                    IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero))
                {
                    if (entry.IsInvalid)
                    {
                        int code = Marshal.GetLastWin32Error();
                        if (code == ErrorFileNotFound || code == ErrorPathNotFound) continue;
                        return false;
                    }
                    if (path == root) return false;
                    using (SafeFileHandle parent = CreateFile(path, FileReadAttributes, ShareRead | ShareWrite, IntPtr.Zero,
                        OpenExisting, FileFlagBackupSemantics, IntPtr.Zero))
                    {
                        ByHandleFileInformation info;
                        return !parent.IsInvalid && GetFileInformationByHandle(parent, out info) &&
                            ((FileAttributes)info.FileAttributes & FileAttributes.Directory) != 0 &&
                            FinalPathOf(parent) != null;
                    }
                }
            }
            return false;
        }

        // ---- folders ----------------------------------------------------------------------------------------------

        /// <summary>
        /// Hold the library folder <paramref name="id"/> for an operation (design amendment A3): the library root opened by
        /// handle and held, then the folder opened by handle (the link itself, never its target). Only the confirmation
        /// handle shares delete. Hold refuses links. Removal admits directory junctions and symbolic links by handle.
        /// Every admitted entry's final path must sit
        /// directly under the root's final path (Unsafe otherwise). AlreadyAbsent when the root or the folder is not there.
        /// </summary>
        internal static CatalogFolderOpen OpenFolder(string libraryRoot, string id, CatalogFolderAccess access = CatalogFolderAccess.Hold)
        {
            Action<string> opening = OpenSeam;
            if (opening != null) opening(Path.Combine(libraryRoot ?? "", id ?? ""));
            SafeFileHandle root;
            string rootFinal;
            CatalogFolderOpen refused = OpenRoot(libraryRoot, id, out root, out rootFinal);
            if (refused != null) return refused;
            CatalogFolderOpen opened = OpenHeld(Path.Combine(libraryRoot, id), rootFinal, root, access);
            if (opened.Folder == null) root.Dispose();
            return opened;
        }

        /// <summary>The library root, opened by handle (following a link to it: the root is wherever the user's library
        /// is) and held, sharing read and write but not delete, with its final path. Null on success, else why not.</summary>
        private static CatalogFolderOpen OpenRoot(string libraryRoot, string id, out SafeFileHandle root, out string rootFinal,
            uint access = FileListDirectory | FileReadAttributes)
        {
            root = null;
            rootFinal = null;
            if (string.IsNullOrEmpty(libraryRoot) || !SecureDownload.IsSafeId(id))
                return new CatalogFolderOpen { Result = CatalogActResult.Unsafe, Reason = "\"" + (id ?? "") + "\" is not a library folder name" };
            SafeFileHandle handle = CreateFile(libraryRoot, access, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting,
                FileFlagBackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                return FolderRefused(error, "the companion library");
            }
            ByHandleFileInformation information;
            if (!GetFileInformationByHandle(handle, out information) ||
                ((FileAttributes)information.FileAttributes & FileAttributes.Directory) == 0)
            {
                handle.Dispose();
                return new CatalogFolderOpen { Result = CatalogActResult.NotAFile, Reason = "the companion library is not a folder" };
            }
            string final = FinalPathOf(handle);
            if (final == null)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                return new CatalogFolderOpen { Result = CatalogActResult.Unreadable, Reason = "the companion library's path could not be read: " + Win32Message(error) };
            }
            root = handle;
            rootFinal = final;
            return null;
        }

        internal static CatalogFolderOpen OpenHeld(string path, string parentFinal, SafeFileHandle ownedParent,
            CatalogFolderAccess access = CatalogFolderAccess.Hold)
        {
            // Confirmation keeps the original object's identity alive while allowing its name to change.
            // Removal holds the newly verified object against rename and can delete it by that handle.
            // An attributes-only open is exempt from share accounting. Inspection must hold the name against replacement.
            uint rights = FileListDirectory | FileReadAttributes;
            if (access == CatalogFolderAccess.ConfirmRemoval || access == CatalogFolderAccess.Remove) rights = FileReadAttributes;
            uint sharing = ShareRead | ShareWrite;
            if (access == CatalogFolderAccess.ConfirmRemoval) sharing |= ShareDelete;
            if (access == CatalogFolderAccess.Remove) rights |= Delete;
            if (access == CatalogFolderAccess.Remove || access == CatalogFolderAccess.InspectRemoval) sharing = ShareRead;
            SafeFileHandle handle = CreateFile(path, rights, sharing, IntPtr.Zero, OpenExisting,
                FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero);
            if (access == CatalogFolderAccess.ProbeRemoval && handle.IsInvalid && Marshal.GetLastWin32Error() == ErrorAccessDenied)
            {
                // A readable record at a known name can identify the companion even when its folder cannot be listed.
                handle.Dispose();
                handle = CreateFile(path, FileTraverse | FileReadAttributes, sharing, IntPtr.Zero, OpenExisting,
                    FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero);
            }
            return CheckHeld(path, parentFinal, ownedParent, handle, access);
        }

        private static CatalogFolderOpen CheckHeld(string path, string parentFinal, SafeFileHandle ownedParent, SafeFileHandle handle,
            CatalogFolderAccess access = CatalogFolderAccess.Hold)
        {
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                return FolderRefused(error, Path.GetFileName(path));
            }
            ByHandleFileInformation information;
            if (!GetFileInformationByHandle(handle, out information))
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                return new CatalogFolderOpen { Result = CatalogActResult.Unreadable, Reason = Win32Message(error) };
            }
            FileAttributes attributes = (FileAttributes)information.FileAttributes;
            bool directoryLink = (attributes & FileAttributes.ReparsePoint) != 0;
            if ((attributes & FileAttributes.Directory) == 0 || (directoryLink && access == CatalogFolderAccess.Hold))
            {
                handle.Dispose();
                return new CatalogFolderOpen { Result = CatalogActResult.NotAFile, Reason = LinkReason };
            }
            if (directoryLink)
            {
                if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfoClass, out FileAttributeTagInfo tag,
                    (uint)Marshal.SizeOf<FileAttributeTagInfo>()))
                {
                    int error = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    return new CatalogFolderOpen { Result = CatalogActResult.Unreadable, Reason = Win32Message(error) };
                }
                if (string.Equals(path, UnsupportedRemovalTagPathForSelfTest, StringComparison.Ordinal))
                    tag.Tag = 0x8000FFFFu; // Synthetic tag for this handle observation only.
                if (tag.Tag != MountPointTag && tag.Tag != SymbolicLinkTag)
                {
                    handle.Dispose();
                    return new CatalogFolderOpen { Result = CatalogActResult.Unsafe, Reason = "the companion folder has an unsupported reparse tag" };
                }
            }
            if (access != CatalogFolderAccess.Hold && access != CatalogFolderAccess.ProbeRemoval &&
                information.FileIndexHigh == 0 && information.FileIndexLow == 0)
            {
                handle.Dispose();
                return new CatalogFolderOpen { Result = CatalogActResult.Unreadable, Reason = "the file system did not identify the companion folder" };
            }
            string final;
            string outside = ContainmentProblem(handle, parentFinal, out final);
            if (outside != null)
            {
                handle.Dispose();
                return new CatalogFolderOpen { Result = CatalogActResult.Unsafe, Reason = Path.GetFileName(path) + " " + outside };
            }
            return new CatalogFolderOpen
            {
                Result = CatalogActResult.Done,
                Folder = new CatalogFolder(path, final, handle, ownedParent, IdentityOf(information), directoryLink),
            };
        }

        private static CatalogFolderOpen FolderRefused(int error, string what)
        {
            if (error == ErrorFileNotFound || error == ErrorPathNotFound)
                return new CatalogFolderOpen { Result = CatalogActResult.AlreadyAbsent, Reason = what + " is not there" };
            if (error == ErrorSharingViolation || error == ErrorLockViolation)
                return new CatalogFolderOpen { Result = CatalogActResult.InUse, Reason = what + " is " + InUseReason };
            return new CatalogFolderOpen { Result = CatalogActResult.Unreadable, Reason = what + " could not be opened: " + Win32Message(error) };
        }

        /// <summary>Remove the library folder <paramref name="id"/> only when it is empty: opened for delete (the link
        /// itself), refused when it is a link (never removed), required to sit directly under the held library root, and
        /// marked for deletion through that handle, which the file system refuses for a folder that is not empty.</summary>
        internal static CatalogAct RemoveFolderIfEmpty(string libraryRoot, string id)
        {
            SafeFileHandle root;
            string rootFinal;
            CatalogFolderOpen refused = OpenRoot(libraryRoot, id, out root, out rootFinal);
            if (refused != null) return Act(refused.Result, null, refused.Reason);
            using (root)
                return RemoveDirectoryIfEmpty(Path.Combine(libraryRoot, id), rootFinal);
        }

        internal static CatalogAct RemoveDirectoryIfEmpty(string path, string parentFinal)
        {
            SafeFileHandle handle = CreateFile(path, Delete | FileReadAttributes, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting,
                FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero);
            using (handle)
            {
                if (handle.IsInvalid)
                {
                    CatalogFolderOpen refused = FolderRefused(Marshal.GetLastWin32Error(), Path.GetFileName(path));
                    return Act(refused.Result, null, refused.Reason);
                }
                ByHandleFileInformation information;
                if (!GetFileInformationByHandle(handle, out information))
                    return Act(CatalogActResult.Unreadable, null, Win32Message(Marshal.GetLastWin32Error()));
                FileAttributes attributes = (FileAttributes)information.FileAttributes;
                if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                    return Act(CatalogActResult.NotAFile, null, Path.GetFileName(path) + " is " + LinkReason);
                string outside = ContainmentProblem(handle, parentFinal);
                if (outside != null) return Act(CatalogActResult.Unsafe, null, outside);
                int error = MarkForDeletion(handle);
                if (error == ErrorDirNotEmpty) return Act(CatalogActResult.NotEmpty, null, Path.GetFileName(path) + " is not empty");
                if (error != 0) return Act(CatalogActResult.Unreadable, null, Path.GetFileName(path) + " could not be removed: " + Win32Message(error));
            }
            return Act(CatalogActResult.Done, null, "");
        }

        /// <summary>Every entry in the library folder <paramref name="id"/>, by its path relative to the library root,
        /// folders descended through their own held handles and links listed without being followed. A folder that cannot
        /// be held or listed is one entry with the reason. Nothing when the folder is not there.</summary>
        internal static List<CatalogListed> ListFolder(string libraryRoot, string id)
        {
            var listed = new List<CatalogListed>();
            CatalogFolderOpen open = OpenFolder(libraryRoot, id);
            if (open.Result == CatalogActResult.AlreadyAbsent) return listed;
            if (open.Folder == null)
            {
                listed.Add(new CatalogListed { Path = id ?? "", Folder = true, Reason = open.Reason });
                return listed;
            }
            using (open.Folder) ListInto(open.Folder, id, listed, 0);
            return listed;
        }

        private static void ListInto(CatalogFolder folder, string relative, List<CatalogListed> listed, int depth)
        {
            List<FileSystemInfo> entries;
            // Listed at the held folder's final path, never the caller's spelling (Codex B's round-one review).
            try { entries = new List<FileSystemInfo>(new DirectoryInfo(folder.FinalPath).EnumerateFileSystemInfos()); }
            catch (Exception ex)
            {
                listed.Add(new CatalogListed { Path = relative, Folder = true, Reason = "could not be listed: " + ex.Message });
                return;
            }
            entries.Sort(delegate (FileSystemInfo a, FileSystemInfo b) { return StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name); });
            foreach (FileSystemInfo entry in entries)
            {
                string path = relative + "\\" + entry.Name;
                bool isFolder = (entry.Attributes & FileAttributes.Directory) != 0;
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    listed.Add(new CatalogListed { Path = path, Folder = isFolder, Reason = LinkReason });
                    continue;
                }
                if (!isFolder)
                {
                    listed.Add(new CatalogListed { Path = path });
                    continue;
                }
                if (depth >= MaximumListDepth)
                {
                    listed.Add(new CatalogListed { Path = path, Folder = true, Reason = "nested too deeply to be listed" });
                    continue;
                }
                CatalogFolderOpen child = folder.OpenChild(entry.Name);
                if (child.Folder == null)
                {
                    if (child.Result != CatalogActResult.AlreadyAbsent)
                        listed.Add(new CatalogListed { Path = path, Folder = true, Reason = child.Reason });
                    continue;
                }
                using (child.Folder)
                {
                    int before = listed.Count;
                    ListInto(child.Folder, path, listed, depth + 1);
                    if (listed.Count == before) listed.Add(new CatalogListed { Path = path, Folder = true });
                }
            }
        }

        // ---- shared ------------------------------------------------------------------------------------------------

        internal static CatalogAct Act(CatalogActResult result, CatalogFileObservation now, string reason)
        {
            return new CatalogAct { Result = result, Now = now, Reason = reason ?? "" };
        }

        internal static void CheckName(string name)
        {
            if (!IsSingleName(name))
                throw new ArgumentException("\"" + (name ?? "") + "\" is not a single file name.", "name");
        }

        /// <summary>Whether <paramref name="name"/> is a name <see cref="CheckName"/> accepts: one path segment, not "." or
        /// "..", with no separator, no colon and no character Windows forbids in a file name. A name read from a record or
        /// an intent is judged by this before any folder is asked for it, so a damaged one is refused, never thrown on
        /// (N-audit-1201-F-C44).</summary>
        internal static bool IsSingleName(string name)
        {
            return !string.IsNullOrEmpty(name) && name != "." && name != ".." &&
                name.IndexOfAny(new[] { '\\', '/', ':' }) < 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
        }

        /// <summary>The exclusive open a removal or rename proves through: GENERIC_READ | DELETE, no sharing, the link itself.
        /// Null with the reason when the path is absent, held by another program after the retries, a folder or a link,
        /// unreadable, or not directly in <paramref name="folderFinal"/>.</summary>
        internal static SafeFileHandle OpenProven(string path, string folderFinal, out CatalogAct refused, out FileAttributes attributes)
        {
            refused = null;
            attributes = 0;
            for (int attempt = 1; ; attempt++)
            {
                SafeFileHandle handle = CreateFile(path, GenericRead | Delete, 0, IntPtr.Zero, OpenExisting,
                    FileFlagOpenReparsePoint | FileFlagBackupSemantics | FileFlagSequentialScan, IntPtr.Zero);
                if (!handle.IsInvalid)
                {
                    ByHandleFileInformation information;
                    if (!GetFileInformationByHandle(handle, out information))
                    {
                        int error = Marshal.GetLastWin32Error();
                        handle.Dispose();
                        refused = Act(CatalogActResult.Unreadable, null, Path.GetFileName(path) + " " + Win32Message(error));
                        return null;
                    }
                    if (((FileAttributes)information.FileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    {
                        handle.Dispose();
                        refused = Act(CatalogActResult.NotAFile,
                            new CatalogFileObservation { State = CatalogFileState.NotAFile, Reason = LinkReason }, Path.GetFileName(path) + " is " + LinkReason);
                        return null;
                    }
                    string outside = ContainmentProblem(handle, folderFinal);
                    if (outside != null)
                    {
                        handle.Dispose();
                        refused = Act(CatalogActResult.Unsafe, null, Path.GetFileName(path) + " " + outside);
                        return null;
                    }
                    attributes = (FileAttributes)information.FileAttributes;
                    return handle;
                }
                int failure = Marshal.GetLastWin32Error();
                handle.Dispose();
                if (failure == ErrorFileNotFound || failure == ErrorPathNotFound)
                {
                    refused = Act(CatalogActResult.AlreadyAbsent, new CatalogFileObservation { State = CatalogFileState.Absent }, "");
                    return null;
                }
                if (failure == ErrorSharingViolation || failure == ErrorLockViolation)
                {
                    if (attempt < ExclusiveAttempts) { Thread.Sleep(ExclusiveRetryMilliseconds); continue; }
                    refused = Act(CatalogActResult.InUse,
                        new CatalogFileObservation { State = CatalogFileState.Unreadable, Reason = InUseReason, InUse = true }, Path.GetFileName(path) + " is " + InUseReason);
                    return null;
                }
                refused = Act(CatalogActResult.Unreadable, null, Path.GetFileName(path) + " could not be opened: " + Win32Message(failure));
                return null;
            }
        }

        internal static SafeFileHandle CreateTemp(string path)
        {
            return CreateFile(path, GenericRead | GenericWrite | Delete, ShareRead, IntPtr.Zero, CreateNew,
                FileAttributeNormal | FileFlagOpenReparsePoint, IntPtr.Zero);
        }

        internal static void WriteAll(SafeFileHandle handle, byte[] bytes)
        {
            var chunk = new byte[81920];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int count = Math.Min(chunk.Length, bytes.Length - offset);
                Buffer.BlockCopy(bytes, offset, chunk, 0, count);
                int written;
                if (!WriteFile(handle, chunk, count, out written, IntPtr.Zero) || written <= 0)
                    throw new IOException("The temporary file could not be written: " + Win32Message(Marshal.GetLastWin32Error()));
                offset += written;
            }
            if (!FlushFileBuffers(handle))
                throw new IOException("The temporary file could not be flushed: " + Win32Message(Marshal.GetLastWin32Error()));
        }

        /// <summary>Mark the file or empty folder behind <paramref name="handle"/> for deletion through that handle; 0 or
        /// the Win32 error.</summary>
        internal static int MarkForDeletion(SafeFileHandle handle)
        {
            var disposition = new FileDispositionInfo { DeleteFile = true };
            return SetFileInformationByHandle(handle, FileDispositionInfoClass, ref disposition, (uint)Marshal.SizeOf(typeof(FileDispositionInfo)))
                ? 0 : Marshal.GetLastWin32Error();
        }

        /// <summary>The error <see cref="RenameHandle"/> answers when the renamed file's final path is not
        /// <c>&lt;folder&gt;\&lt;newName&gt;</c>; no Win32 error has this value.</summary>
        internal const int RenamedElsewhere = -1;

        /// <summary>
        /// Rename the file behind <paramref name="handle"/> to <paramref name="newName"/> in the held folder whose final
        /// path is <paramref name="folderFinal"/>, never over an existing file: FILE_RENAME_INFO with ReplaceIfExists 0,
        /// no root directory, and the FULL target path built from the held folder's final path. Never a bare name:
        /// SetFileInformationByHandle resolves a bare name against the process's CURRENT DIRECTORY, and the first run of
        /// this primitive moved its test files into the directory the self-test was started from (a root-directory handle
        /// instead was refused with "the parameter is incorrect"). The held folder cannot be renamed while the operation
        /// holds it, and the renamed file's final path is then required to be the folder's final path and the new name.
        /// 0, the Win32 error, or <see cref="RenamedElsewhere"/>.
        /// </summary>
        internal static int RenameHandle(SafeFileHandle handle, string folderFinal, string newName)
        {
            string ignored;
            return RenameHandle(handle, folderFinal, newName, out ignored);
        }

        /// <summary>As above; <paramref name="landed"/> is the renamed file's final path as read back after the rename, null
        /// when the rename failed or that path could not be read.</summary>
        internal static int RenameHandle(SafeFileHandle handle, string folderFinal, string newName, out string landed)
        {
            landed = null;
            CheckName(newName);
            string target = folderFinal + "\\" + newName;
            int nameOffset = IntPtr.Size == 8 ? 20 : 12;
            int structSize = IntPtr.Size == 8 ? 24 : 16;
            int nameBytes = target.Length * 2;
            int size = Math.Max(structSize, nameOffset + nameBytes + 2);
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                for (int i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
                // ReplaceIfExists stays 0; RootDirectory (at the pointer-aligned offset) stays null.
                Marshal.WriteInt32(buffer, nameOffset - 4, nameBytes);
                Marshal.Copy(target.ToCharArray(), 0, IntPtr.Add(buffer, nameOffset), target.Length);
                if (!SetFileInformationByHandle(handle, FileRenameInfoClass, buffer, (uint)size)) return Marshal.GetLastWin32Error();
            }
            finally { Marshal.FreeHGlobal(buffer); }
            landed = FinalPathOf(handle);
            return landed != null && string.Equals(landed, target, StringComparison.OrdinalIgnoreCase) ? 0 : RenamedElsewhere;
        }

        /// <summary>The reason given for <see cref="RenamedElsewhere"/>, saying only what is known (Codex F's review of
        /// 1bd6e115): the rename completed, and the final path read back afterwards either could not be read
        /// (<paramref name="landed"/> null) or is not <paramref name="requested"/>.</summary>
        internal static string RenamedElsewhereReason(string name, string landed, string requested)
        {
            if (landed == null) return name + " was renamed, but its final location could not be read";
            return name + " was renamed, but its final path reads " + landed + ", not " + requested;
        }

        /// <summary>The reason <see cref="CatalogFolder.WriteIfUnchanged"/> gives when the temporary file it wrote for
        /// <paramref name="name"/> answered <see cref="RenamedElsewhere"/>: the rename as <see cref="RenamedElsewhereReason"/>
        /// says it, never "written outside" a folder nobody read, then the removal through the file's own handle by
        /// <paramref name="removal"/>, <see cref="MarkForDeletion"/>'s answer: removed only when it was 0, otherwise that it
        /// was not and why (reconciled at the merge after Codex F's review of the Studio head, which found the answer
        /// ignored and "and removed" said regardless).</summary>
        internal static string CreatedElsewhereReason(string name, string landed, string requested, int removal)
        {
            string renamed = RenamedElsewhereReason("the temporary file for " + name, landed, requested);
            return removal == 0 ? renamed + ", and it was removed" : renamed + "; it could not be removed: " + Win32Message(removal);
        }

        internal static bool IsExists(int error)
        {
            return error == ErrorAlreadyExists || error == ErrorFileExists;
        }

        /// <summary>Null when the final path of <paramref name="handle"/> sits directly in <paramref name="folderFinal"/>;
        /// otherwise why not.</summary>
        internal static string ContainmentProblem(SafeFileHandle handle, string folderFinal)
        {
            string ignored;
            return ContainmentProblem(handle, folderFinal, out ignored);
        }

        private static string ContainmentProblem(SafeFileHandle handle, string folderFinal, out string final)
        {
            final = FinalPathOf(handle);
            if (final == null) return "could not be placed: " + Win32Message(Marshal.GetLastWin32Error());
            int cut = final.LastIndexOf('\\');
            string parent = cut > 0 ? final.Substring(0, cut) : "";
            if (!string.Equals(parent, folderFinal, StringComparison.OrdinalIgnoreCase))
                return "is at " + final + ", not in " + folderFinal;
            return null;
        }

        internal static string FinalPathOf(SafeFileHandle handle)
        {
            var buffer = new char[1024];
            for (int attempt = 0; attempt < 3; attempt++)
            {
                uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
                if (length == 0) return null;
                if (length < buffer.Length) return new string(buffer, 0, (int)length).TrimEnd('\\');
                buffer = new char[length + 1];
            }
            return null;
        }

        // A missing lease folder or leaf is created by CrossSessionLock. Inspect an existing entry without
        // following it, so a dangling link and a denied metadata read cannot be mistaken for a missing file.
        internal static bool PeerLeaseConfined(string locks, string expectedFolder)
        {
            bool missing;
            if (!PeerLeasePart(locks, expectedFolder, true, out missing)) return false;
            return missing || PeerLeasePart(Path.Combine(locks, "library.lock"),
                Path.Combine(expectedFolder, "library.lock"), false, out missing);
        }

        private static bool PeerLeasePart(string path, string expected, bool directory, out bool missing)
        {
            missing = false;
            using (SafeFileHandle probe = CreateFile(path, FileReadAttributes, ShareRead | ShareWrite | ShareDelete,
                       IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint | FileFlagBackupSemantics, IntPtr.Zero))
            {
                if (probe.IsInvalid)
                {
                    missing = Marshal.GetLastWin32Error() == ErrorFileNotFound;
                    return missing;
                }
                ByHandleFileInformation info;
                if (!GetFileInformationByHandle(probe, out info)) return false;
                return PeerLeaseEntryMatches((FileAttributes)info.FileAttributes, info.NumberOfLinks, directory,
                    RealPathOf(probe), expected);
            }
        }

        internal static bool PeerLeaseEntryMatches(FileAttributes attributes, uint links, bool directory, string resolved, string expected)
        {
            return (attributes & FileAttributes.ReparsePoint) == 0 &&
                ((attributes & FileAttributes.Directory) != 0) == directory && (directory || links == 1) &&
                string.Equals(resolved, expected, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The real path of what <paramref name="path"/> names, read through a handle that FOLLOWS links, without
        /// the "\\?\" prefix; null when it cannot be opened. Two paths name the same place only when their real paths do.</summary>
        internal static string RealPath(string path)
        {
            using (SafeFileHandle probe = CreateFile(path, FileReadAttributes, ShareRead | ShareWrite | ShareDelete, IntPtr.Zero, OpenExisting,
                       FileFlagBackupSemantics, IntPtr.Zero))
            {
                return probe.IsInvalid ? null : RealPathOf(probe);
            }
        }

        private static string RealPathOf(SafeFileHandle handle)
        {
            string final = FinalPathOf(handle);
            if (final == null) return null;
            if (final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + final.Substring(8);
            if (final.StartsWith(@"\\?\", StringComparison.Ordinal)) return final.Substring(4);
            return final;
        }

        internal static string Win32Message(int error)
        {
            if (error == ErrorSharingViolation || error == ErrorLockViolation) return InUseReason;
            return new Win32Exception(error).Message;
        }
    }
}
