using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace DesktopAICompanion.Plugins
{
    /// <summary>
    /// A module's DLL is locked by the OS for as long as its AssemblyLoadContext is loaded in the current
    /// process, so an Uninstall action can never delete it immediately -- <see cref="MarkForRemoval"/> records
    /// the id instead, the caller restarts, and the NEXT process deletes it (<see cref="ProcessPending"/>)
    /// before it ever calls <c>ModuleHost.LoadFrom</c>, so the process doing the removing never re-locks the
    /// files it is trying to delete. The marker lives under <c>AppPaths.DataRoot</c>, never inside the
    /// <c>modules/</c> install folder itself, so it is never mistaken for a module id by the loader's
    /// directory scan.
    ///
    /// A removal that does not finish STAYS MARKED (F352). The marker used to be deleted whatever happened,
    /// so an uninstall whose folder was still locked -- a sibling instance holding the DLL, an indexer or
    /// antivirus mid-scan -- was simply lost: the half-deleted folder stayed, the loader loaded and locked
    /// what was left of it, the pane listed it as installed, and the user's one action had vanished
    /// without a word. Now the ids whose delete threw are written back, the launch that hit the lock skips
    /// loading them (<c>ModuleHost.LoadFrom</c> takes the list), and the next launch tries again. The
    /// counterpart is <see cref="Unmark"/>: a reinstall or update of the same id forgets the pending
    /// removal, because removals run before updates on every launch and would otherwise delete the module
    /// the user had just re-staged.
    ///
    /// A marker write that fails THROWS (RA-296, RA-318). MarkForRemoval, Unmark and MarkForUpdate all
    /// swallowed it, so pending-module-removals.txt held open by a sync client, or a data root on a
    /// read-only share, let the Modules pane announce the uninstall, prompt for the restart, and lose the
    /// user's one action behind a success message; the pane's "Couldn't uninstall/update" handlers existed
    /// and could never fire. The launch-time rewrite in ProcessPending is the one place that still catches,
    /// because it runs where nobody is watching and logs instead.
    /// </summary>
    internal static class PendingModuleRemovals
    {
        internal static string FilePath { get { return Path.Combine(AppPaths.DataRoot, "pending-module-removals.txt"); } }

        /// <summary>Where every module's DATA directory lives: <c>&lt;data root&gt;\modules</c>.</summary>
        private static string DefaultModuleDataRoot { get { return Path.Combine(AppPaths.DataRoot, "modules"); } }

        /// <summary>Record an uninstall for the next launch. Throws when the marker cannot be written, so the
        /// pane reports the refusal instead of a success (RA-296).</summary>
        internal static void MarkForRemoval(string moduleId)
        {
            MarkForRemoval(moduleId, FilePath);
        }

        /// <summary>Marker path is explicit for the self-test, as it is on PendingModuleUpdates: AppPaths.DataRoot
        /// is resolved once per process, so a test cannot redirect it by setting the override late.</summary>
        internal static void MarkForRemoval(string moduleId, string markerPath)
        {
            MarkForRemoval(moduleId, markerPath, PauseBeforeReRead);
        }

        /// <summary>
        /// FAIL CLOSED on a marker that exists and cannot be read (N-host-runtime-01), the way
        /// <see cref="PendingModuleUpdates.MarkForUpdate(string, string, Action)"/> does since N-modules-update-all-03.
        /// ReadIds answered an empty list for such a marker, and this took it for "nothing pending" and rewrote
        /// the file with the one new id, so a scanner or sync client holding the file for one read dropped every
        /// uninstall marked before it: those modules then loaded again at the next start as if never removed.
        /// The read is tried again up to <see cref="PendingModuleUpdates.MarkerReReads"/> times (the same bound,
        /// so the two markers cannot drift apart), <paramref name="beforeReRead"/> running before each; still
        /// unreadable, it THROWS and leaves the file as it was, and the pane's "Couldn't uninstall" catch says
        /// so. Refused alternative: write the one id anyway, which is the defect.
        /// </summary>
        internal static void MarkForRemoval(string moduleId, string markerPath, Action beforeReRead)
        {
            // The caller states the folder IS the id: written as an explicit identity, since a folder-only line is what older
            // apps wrote for every folder and proves nothing (Codex ff5c1ae9, point 3a).
            MarkForRemoval(moduleId, moduleId, markerPath, beforeReRead);
        }

        /// <summary>
        /// The uninstall of the module in folder <paramref name="folder"/> AND the identity the loader admitted it under, in
        /// ONE write of the marker (N-audit-1106-241, revised 2026-11-28): "&lt;folder&gt;\t&lt;id&gt;". The removal deletes data
        /// and forgets the sign-in grant only under that id, the one ownership the app has proved; never under the folder's
        /// name, which another module may legitimately declare from a folder of its own. <paramref name="admittedId"/> null:
        /// the caller states the folder IS the id (a marker line of the folder alone, as every older app wrote one). An empty
        /// string: the identity is unknown (the module is not loaded), and the removal leaves its data and grant alone.
        /// </summary>
        internal static void MarkForRemoval(string folder, string admittedId, string markerPath)
        {
            MarkForRemoval(folder, admittedId, markerPath, PauseBeforeReRead);
        }

        /// <summary>The pane's form: the folder and the id its loaded module declared ("" when it is not loaded).</summary>
        internal static void MarkForRemovalWithIdentity(string folder, string admittedId)
        {
            MarkForRemoval(folder, admittedId ?? "", FilePath, PauseBeforeReRead);
        }

        private static void MarkForRemoval(string folder, string admittedId, string markerPath, Action beforeReRead)
        {
            if (string.IsNullOrWhiteSpace(folder)) return;
            using (Locked(markerPath, "this uninstall was not queued")) MarkForRemovalLocked(folder, admittedId, markerPath, beforeReRead);
        }

        /// <summary>
        /// The removal marker's cross-instance lock (marathon 2026-12-01, F-A33): held by every write of the marker (a mark,
        /// an Unmark) and by the launch consumer from its snapshot to its final rewrite. Without it a sibling's uninstall
        /// queued while the consumer ran (another folder, or a new request for the same folder) was erased by the rewrite
        /// from the old snapshot, and an Unmark made meanwhile (a successful update cancels a pending uninstall) was undone
        /// when the consumer rewrote its old unfinished line, so the next launch removed a module the user had kept.
        /// </summary>
        private static IDisposable Locked(string markerPath, string consequence)
        {
            // No lease, no write (F-A57 rework, the lead's ruling): a lease another copy holds and one that cannot be had at
            // all each refuse with their own message.
            MarkerLeaseCause cause;
            string reason;
            IDisposable held = MarkerLock(markerPath, out cause, out reason);
            if (held == null && cause == MarkerLeaseCause.Contended)
                throw new IOException("Another copy of the app is working on the list of uninstalls waiting for the next start, so " +
                    consequence + ". Try again in a moment.");
            if (held == null)
                throw new IOException("The list of uninstalls waiting for the next start could not be locked (" + reason + "), so " +
                    consequence + ".");
            return held;
        }

        /// <summary>The consumer's one line for a marker this account cannot read: nothing is removed.</summary>
        private const string UnreadableMarkerLine =
            "the removal marker could not be read; nothing is removed this launch, and it is tried again at the next";

        private static IDisposable MarkerLock(string markerPath, out MarkerLeaseCause cause, out string reason)
        {
            return MarkerLease.TryAcquire("ModuleRemovalMarker", markerPath, PendingModuleUpdates.MarkerLockTimeoutMilliseconds,
                out cause, out reason);
        }

        private static void MarkForRemovalLocked(string folder, string admittedId, string markerPath, Action beforeReRead)
        {
            if (string.IsNullOrWhiteSpace(folder)) return;
            ModuleRemovalTarget.RequireFolderName(folder);
            string f = folder;
            string id = admittedId == null ? null : admittedId.Trim();
            if (f.IndexOf('\t') >= 0 || (id != null && id.IndexOf('\t') >= 0))
                throw new IOException("A module folder or id with a tab in it cannot be marked for removal.");
            List<string> marked = ReadIdsReReading(markerPath, beforeReRead);
            if (marked == null)
                throw new IOException("The list of uninstalls waiting for the next start could not be read, so it was " +
                    "left as it was. Try the uninstall again in a moment.");
            string entry = id == null ? f : f + "\t" + id;
            bool sameRequest = marked.Contains(entry);
            marked.RemoveAll(line => string.Equals(FolderOf(line), f, StringComparison.OrdinalIgnoreCase));
            marked.Add(entry);
            if (!sameRequest) File.Delete(ModuleRemovalTarget.ReceiptPath(markerPath, f));
            WriteIds(markerPath, marked);
        }

        /// <summary>The install folder a marker line names. Pure.</summary>
        internal static string FolderOf(string line)
        {
            string text = line ?? "";
            int tab = text.IndexOf('\t');
            return tab < 0 ? text : text.Substring(0, tab);
        }

        /// <summary>The identity a marker line proves: the admitted id after the tab, or null when the line names none (a
        /// folder-only line from an older app, or an empty id). Pure.</summary>
        internal static string IdentityOf(string line)
        {
            string text = line ?? "";
            int tab = text.IndexOf('\t');
            // A folder-only line is what an older app wrote for EVERY folder, a renamed or unloaded module's included, so it
            // proves no identity (Codex ff5c1ae9, point 3a): the folder may go, its data and grant stay.
            if (tab < 0) return null;
            string id = text.Substring(tab + 1).Trim();
            return id.Length == 0 ? null : id;
        }

        /// <summary>Whether an uninstall of <paramref name="moduleId"/> waits for the next launch. The Modules
        /// pane's Update all leaves such a module out and names it: its MarkForUpdate would Unmark the removal
        /// (F352) and silently undo an uninstall the user asked for. A marker that cannot be read answers
        /// false, which is safe: Update all then goes on to MarkForUpdate, whose Unmark cannot read the marker
        /// either and THROWS (N-host-runtime-01), so that module is reported as not updated, the marker is left
        /// alone, and removals run first at the next launch, so the uninstall still wins over the update.</summary>
        internal static bool IsMarked(string moduleId)
        {
            return IsMarked(moduleId, FilePath);
        }

        internal static bool IsMarked(string moduleId, string markerPath)
        {
            return IsMarked(moduleId, markerPath, null);
        }

        /// <summary>IsMarked with the self-test's seam: <paramref name="whileOpen"/> runs while the marker's shared handle
        /// is open. A query outside the lease, so it reads through PendingModuleUpdates.ReadMarkerShared, never ReadIds' read
        /// that shares reading only and refused a leased writer (F-A57, Codex A); missing and unreadable stay distinct there,
        /// and both answer false here as before.</summary>
        internal static bool IsMarked(string moduleId, string markerPath, Action whileOpen)
        {
            if (string.IsNullOrWhiteSpace(moduleId)) return false;
            List<string> marked = PendingModuleUpdates.ReadMarkerShared(markerPath, whileOpen);
            if (marked == null) return false;
            string wanted = moduleId.Trim();
            foreach (string line in marked)
                if (string.Equals(FolderOf(line), wanted, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// Forget a pending removal of <paramref name="moduleId"/>, because the user has since staged an
        /// update or a reinstall of the same id, or installed it anew (F352). Without this a retained marker
        /// outlived the re-install: removals run first on the next launch and would have deleted the module
        /// the user just put back, after which the staged update was "discarded" as belonging to nothing.
        /// Throws when the marker cannot be rewritten (RA-296): a stale removal marker is exactly the
        /// failure the caller has to know about, since the next launch would act on it.
        /// </summary>
        internal static void Unmark(string moduleId)
        {
            Unmark(moduleId, FilePath);
        }

        internal static void Unmark(string moduleId, string markerPath)
        {
            Unmark(moduleId, markerPath, PauseBeforeReRead);
        }

        /// <summary>
        /// A marker that exists and cannot be read THROWS here too, after the same bounded re-reads
        /// (N-host-runtime-01), for the reason the write above throws: whether it names this id cannot be known,
        /// and if it does, the next launch deletes the module the user just reinstalled or updated. It used to
        /// read as an empty marker and return quietly, which is that outcome behind a success message. The
        /// install path's catch already words this ("if the module is missing after the restart, install it
        /// again"), and an update's catch reports the update as not done and discards its staged copy, so the
        /// earlier uninstall wins exactly as it would have. Refused alternative: the silent no-op it was.
        /// </summary>
        internal static void Unmark(string moduleId, string markerPath, Action beforeReRead)
        {
            if (string.IsNullOrWhiteSpace(moduleId)) return;
            using (Locked(markerPath, "an uninstall of this module may still run at the next start")) UnmarkLocked(moduleId, markerPath, beforeReRead);
        }

        private static void UnmarkLocked(string moduleId, string markerPath, Action beforeReRead)
        {
            List<string> ids = ReadIdsReReading(markerPath, beforeReRead);
            if (ids == null)
                throw new IOException("The list of uninstalls waiting for the next start could not be read, so an " +
                    "uninstall of this module may still run at the next start.");
            string wanted = moduleId.Trim();
            int before = ids.Count;
            ids.RemoveAll(line => string.Equals(FolderOf(line), wanted, StringComparison.OrdinalIgnoreCase));
            if (ids.Count == before) return;
            WriteIds(markerPath, ids);
            File.Delete(ModuleRemovalTarget.ReceiptPath(markerPath, wanted));
        }

        /// <summary>
        /// Delete every pending module's install folder, data folder and staging copies, then rewrite the
        /// marker with the ids that could NOT be removed (or delete it when every one went). Call BEFORE
        /// <c>ModuleHost.LoadFrom</c> on every launch so a pending removal is never (re-)loaded by the very
        /// process trying to remove it, and hand the returned ids to LoadFrom so a folder whose delete threw
        /// is not loaded and locked again by this launch either. A no-op when nothing is pending.
        /// </summary>
        internal static IReadOnlyList<string> ProcessPending(string modulesRoot, Action<string> log) =>
            ProcessPending(modulesRoot, log, null);

        internal static IReadOnlyList<string> ProcessPending(string modulesRoot, Action<string> log, Action<string, string> reportFailure)
        {
            return ProcessPending(modulesRoot, FilePath, DefaultModuleDataRoot, PendingModuleUpdates.DefaultStagingRoot, log, null,
                reportFailure, HostCredentialStore.DefaultDirectory);
        }

        /// <summary>
        /// A removed module's grant of the shared Claude Code sign-in goes with it (host 1.8.0), and so does a no the user
        /// recorded for it, so a module installed later under the same id is asked afresh; the saved token itself stays for
        /// the other modules allowed it, since uninstalling one module is not a Remove token. Only for the ids removed.
        ///
        /// THE MARKER IS READ ONCE, by ProcessPendingLocked (the 2026-10-29 audit, A-host-01). This used to read it a second
        /// time, written against the ReadIds that never answered null: an unreadable marker then threw a NullReferenceException
        /// out of the loop, StartUp's catch logged "module host init failed" and the launch loaded no module and applied no
        /// staged update; and a read that succeeded where the removal's failed forgot the grants of modules whose uninstall
        /// never ran.
        ///
        /// THE REVOCATION IS RECORDED BEFORE ANYTHING IS REMOVED (N-audit-1201-F-C07, the review's first point). The forget ran
        /// after the marker line and its receipt were retired, so a process that ended in between, a grants record that could
        /// not be read or written, or a lost write of the first version's retry list left an old Allow with nothing to say it
        /// should go, and a module installed later under the same id inherited it. Now ProcessPendingLocked records, under the
        /// grants' lock and in a file of its own (HostCredentialStore.RecordRevocations), a revocation of every identity it is
        /// about to remove, and removes nothing of a line whose revocation could not be recorded (it stays marked, as a locked
        /// folder does). While a revocation stands the store counts that id's answer for nothing, unless the user answered
        /// after it was recorded; every start finishes the outstanding ones (HostCredentialStore.CompleteRevocations), and
        /// keeps an answer given after the revocation, which carries the revocation's generation.
        /// </summary>
        private static void CompleteRevocations(string grantsDirectory, Action<string> log)
        {
            HostCredentialStore.CompleteRevocations(grantsDirectory, log);
        }

        internal static IReadOnlyList<string> ProcessPending(
            string modulesRoot,
            string markerPath,
            string moduleDataRoot,
            string stagingRoot,
            Action<string> log)
        {
            return ProcessPending(modulesRoot, markerPath, moduleDataRoot, stagingRoot, log, null);
        }

        /// <summary>The removals, as above; <paramref name="removed"/>, when given, receives each id whose install folder,
        /// data folder and staging copies all went this launch, and nothing for an unreadable marker.</summary>
        internal static IReadOnlyList<string> ProcessPending(
            string modulesRoot,
            string markerPath,
            string moduleDataRoot,
            string stagingRoot,
            Action<string> log,
            List<string> removed) => ProcessPending(modulesRoot, markerPath, moduleDataRoot, stagingRoot, log, removed, null);

        internal static IReadOnlyList<string> ProcessPending(string modulesRoot, string markerPath,
            string moduleDataRoot, string stagingRoot, Action<string> log, List<string> removed, Action<string, string> reportFailure) =>
            ProcessPending(modulesRoot, markerPath, moduleDataRoot, stagingRoot, log, removed, reportFailure, null);

        /// <summary>The removals, as above, and, with a <paramref name="grantsDirectory"/>, the sign-in answers of every module
        /// removed now or left from an earlier start forgotten in it (<see cref="CompleteRevocations"/>): a revocation of each
        /// identity recorded there before its folder is touched, and every outstanding one finished after the removals.</summary>
        internal static IReadOnlyList<string> ProcessPending(string modulesRoot, string markerPath,
            string moduleDataRoot, string stagingRoot, Action<string> log, List<string> removed, Action<string, string> reportFailure,
            string grantsDirectory) =>
            ProcessPending(modulesRoot, markerPath, moduleDataRoot, stagingRoot, log, removed, reportFailure, grantsDirectory, null);

        /// <summary>As above; <paramref name="afterRemovalsForSelfTest"/> runs between the removals and the revocations' finish,
        /// where --module-host-selftest ends the "process" with a throw. Null in the app.</summary>
        internal static IReadOnlyList<string> ProcessPending(string modulesRoot, string markerPath,
            string moduleDataRoot, string stagingRoot, Action<string> log, List<string> removed, Action<string, string> reportFailure,
            string grantsDirectory, Action afterRemovalsForSelfTest)
        {
            IReadOnlyList<string> unfinished = RemovePending(modulesRoot, markerPath, moduleDataRoot, stagingRoot, log, removed,
                reportFailure, grantsDirectory);
            if (afterRemovalsForSelfTest != null) afterRemovalsForSelfTest();
            // On every start, whatever the marker said or whether its lease was had: a revocation an earlier start recorded and
            // could not finish stands until this does, and it has its own lock (the grants').
            if (grantsDirectory != null) CompleteRevocations(grantsDirectory, log);
            return unfinished;
        }

        private static IReadOnlyList<string> RemovePending(string modulesRoot, string markerPath,
            string moduleDataRoot, string stagingRoot, Action<string> log, List<string> removed, Action<string, string> reportFailure,
            string grantsDirectory)
        {
            // Under the marker's lock from the snapshot to the final rewrite (F-A33): a mark or an Unmark made meanwhile by a
            // sibling waits and lands after the rewrite, so it is neither erased nor undone by it.
            // A marker this account cannot read first, through the sharing probe (F-A57 rework): its single "could not be read"
            // line, and nothing else is tried, the lease included. The queue itself is read again under the lease.
            if (!PendingModuleUpdates.MarkerReadable(markerPath))
            {
                if (log != null) log(UnreadableMarkerLine);
                return new List<string>();
            }
            // No lease, no removal (the lead's ruling): the cause comes from the acquisition itself, and either way nothing is
            // removed this launch.
            MarkerLeaseCause cause;
            string reason;
            IDisposable held = MarkerLock(markerPath, out cause, out reason);
            if (held == null && cause == MarkerLeaseCause.Contended)
            {
                if (log != null) log("another copy of the app holds the removal marker; nothing is removed this launch, and it is tried again at the next");
                return new List<string>();
            }
            if (held == null)
            {
                if (log != null) log("the removal marker's lock could not be taken (" + reason + "); nothing is removed this launch, and it is tried again at the next");
                return new List<string>();
            }
            using (held)
            {
                var removedNow = new List<string>();
                IReadOnlyList<string> unfinished = ProcessPendingLocked(modulesRoot, markerPath, moduleDataRoot, stagingRoot, log, removedNow, reportFailure,
                    grantsDirectory);
                if (removed != null) removed.AddRange(removedNow);
                return unfinished;
            }
        }

        private static IReadOnlyList<string> ProcessPendingLocked(string modulesRoot, string markerPath,
            string moduleDataRoot, string stagingRoot, Action<string> log, List<string> removed, Action<string, string> reportFailure,
            string grantsDirectory)
        {
            List<string> ids = ReadIds(markerPath);
            var unfinished = new List<string>();
            var unfinishedLines = new List<string>();
            var finishedProofs = new List<string>();
            if (ids == null)
            {
                // An UNREADABLE marker is not an empty one, and not a reason to fail the launch either
                // (N-host-runtime-01): nothing is removed and nothing is rewritten, so every pending uninstall is
                // still marked for the next launch. The modules it names load this once, as they did before the
                // marker existed; a NullReferenceException here would instead cost the launch every module.
                if (log != null) log("the removal marker could not be read; nothing is removed this launch, and it is tried again at the next");
                return unfinished;
            }
            if (ids.Count == 0) return unfinished;
            foreach (string line in ids)
            {
                // The folder the module was installed in, and the identity its removal proved (N-audit-1106-241, revised
                // 2026-11-28): data and the sign-in grant go ONLY under that identity, never under a folder name another
                // module may declare; an unknown identity leaves both alone.
                string id = FolderOf(line);
                string identity = IdentityOf(line);
                bool installRemoved = false;
                // THE REVOCATION FIRST (N-audit-1201-F-C07): the identity's answer is recorded as to be forgotten before any
                // of the line's folders is touched. When that cannot be had, nothing of the line is removed this start: it
                // stays marked, its module is not loaded (the loader skips what is still being removed), and the next start
                // tries again. No line's proof is ever retired without its revocation standing.
                if (identity != null && grantsDirectory != null &&
                    !HostCredentialStore.RecordRevocations(grantsDirectory, new[] { identity }, log))
                {
                    unfinished.Add(id);
                    unfinishedLines.Add(line);
                    string message = id + " was not removed: the app could not record that its sign-in answer is to be forgotten " +
                        "(the credentials record in the app's data folder could not be read or written).";
                    log?.Invoke(message + " The uninstall stays marked for the next start.");
                    reportFailure?.Invoke(id, message);
                    continue;
                }
                try
                {
                    // Install folder first, data folder second, in ONE try: a locked install folder must not
                    // cost the user their settings while the module itself survives.
                    ModuleRemovalTarget.Remove(modulesRoot, id, markerPath, line);
                    installRemoved = true;
                    // The data directory's PATH, never the mkdir helper CompanionHost.ModuleDataDir, which creates
                    // the folder it names: a removal must not bring into existence the thing it is about to delete.
                    if (identity != null)
                    {
                        string dataDir = Path.Combine(moduleDataRoot, CompanionHost.SafeId(identity));
                        if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true);
                    }
                    // The staging folder's copies of the module go with it (RA-295). Swap's post-swap delete of
                    // the old copy is swallowed, so an <id>.replaced it stranded outlived the uninstall on every
                    // later launch: SweepStrands keeps a .replaced whose install folder is gone, by design, since
                    // for a module that is still installed it may be the only copy left. An uninstalled id is
                    // nobody's copy, and a leftover .staged for it would only be discarded by the update path.
                    if (!string.IsNullOrEmpty(stagingRoot))
                    {
                        string replaced = PendingModuleUpdates.ReplacedDirectory(id, stagingRoot);
                        if (Directory.Exists(replaced)) Directory.Delete(replaced, true);
                        string staged = PendingModuleUpdates.StagedDirectory(id, stagingRoot);
                        if (Directory.Exists(staged)) Directory.Delete(staged, true);
                    }
                    if (log != null) log("removed pending-uninstalled module '" + id + "'" +
                        (identity == null ? "; its data and sign-in grant were kept, since no loaded module proved which id it was"
                         : !string.Equals(identity, id, StringComparison.OrdinalIgnoreCase) ? " (its data and grant under the id it declared, '" + identity + "')" : ""));
                    if (removed != null && identity != null) removed.Add(identity);   // the grant is forgotten under that id alone
                    finishedProofs.Add(ModuleRemovalTarget.ReceiptPath(markerPath, id));
                }
                catch (Exception ex)
                {
                    unfinished.Add(id);
                    unfinishedLines.Add(line);
                    string reason = FailureReason(ex);
                    string message = installRemoved ? id + " was removed, but its cleanup could not finish: " + reason
                        : id + " was not removed: " + reason;
                    log?.Invoke(message + " The uninstall stays marked for the next start.");
                    reportFailure?.Invoke(id, message);
                }
            }
            // Rewrite rather than delete: the ids that DID go must not be retried, and the ones that did not
            // must not be forgotten. Caught and logged HERE, unlike the pane-facing marks above: this runs at
            // launch with nobody to tell, and a rewrite that fails leaves the old marker, whose finished ids
            // are retried next launch against folders that are already gone (a no-op).
            try
            {
                WriteIds(markerPath, unfinishedLines);
                foreach (string proof in finishedProofs)
                {
                    try { File.Delete(proof); }
                    catch (Exception ex) { log?.Invoke("Could not clear the completed uninstall receipt '" + Path.GetFileName(proof) + "': " + ex.Message); }
                }
            }
            catch (Exception ex)
            {
                if (log != null)
                    log("could not rewrite the removal marker: " + ex.Message +
                        " -- the finished ids are retried next launch against folders that are already gone");
            }
            return unfinished;
        }

        /// <summary>The Windows error behind <paramref name="error"/>: a Win32Exception's own code, or an HRESULT's low word when
        /// it is a Win32 one; 0 otherwise.</summary>
        internal static int ErrorCodeOf(Exception error)
        {
            return error is Win32Exception native ? native.NativeErrorCode :
                (uint)error.HResult >> 16 == 0x8007 ? error.HResult & 0xffff : 0;
        }

        /// <summary>The words for a module folder operation that failed, by its Windows error: shared with the update swap's
        /// report (N-audit-1201-F-V02), whose causes are the same locks and denials.</summary>
        internal static string FailureReason(Exception error)
        {
            int code = ErrorCodeOf(error);
            switch (code)
            {
                case 2:
                case 3: return "a required folder or file is missing. Restore the original path and restart to retry.";
                case 5: return "access to the module files was denied. Check the folder permissions and restart to retry.";
                case 32:
                case 33: return "a module file or folder is in use. Close other copies of the app and any program using the files, then restart to retry.";
                default: return error is Win32Exception
                    ? "Windows could not verify or finish the uninstall (error " + code + "). Check that the module folder is accessible and restart to retry."
                    : error.Message;
            }
        }

        /// <summary>Write the id list, or delete the marker when it is empty. THROWS on a failed write or
        /// delete (RA-296): the callers that face the user report it, the launch path catches and logs.
        ///
        /// The delete is NOT guarded by File.Exists (N-followups2-01, the write half of N-codex-review-01): a probe this
        /// account is refused answers false, so an emptied marker it could not probe stayed, naming uninstalls already
        /// finished, and nothing said so. File.Delete of a file that is not there is already a no-op; only a missing
        /// folder is "already gone", and every other failure throws to the callers above.</summary>
        internal static void WriteIds(string markerPath, IEnumerable<string> ids)
        {
            var kept = new List<string>();
            // Preserve refused records exactly. Trimming could turn an ambiguous name into a different installed module.
            foreach (string id in ids) if (!string.IsNullOrWhiteSpace(id)) kept.Add(id);
            if (kept.Count == 0)
            {
                try { File.Delete(markerPath); }
                catch (DirectoryNotFoundException) { }
                return;
            }
            File.WriteAllLines(markerPath, kept, new UTF8Encoding(false));
        }

        /// <summary>The marked ids, an empty list for no marker, or NULL for a marker that exists but could not
        /// be read (N-host-runtime-01, the shape PendingModuleUpdates took for RA-297): the two used to be one
        /// answer, so a held marker was overwritten as if nothing had been pending.
        ///
        /// ABSENT IS ONLY WHAT THE OPEN SAYS IS ABSENT (N-codex-review-01, lane feature/followups2). This began with
        /// File.Exists, which answers false for a marker it cannot probe as well as for one that is not there: a data
        /// folder whose ACL refuses this account the marker's attributes made the marker read as "nothing pending", so
        /// Unmark returned quietly over an uninstall it could not see and a launch said nothing. Now the file is opened
        /// and only FileNotFound and DirectoryNotFound mean no marker; anything else (an UnauthorizedAccessException, a
        /// sharing violation, a directory at the path) is unreadable, which every caller already fails closed on. The
        /// update marker's ReadIds is the same code, for the same reason.</summary>
        private static List<string> ReadIds(string markerPath)
        {
            string[] lines;
            try { lines = File.ReadAllLines(markerPath); }
            catch (FileNotFoundException) { return new List<string>(); }
            catch (DirectoryNotFoundException) { return new List<string>(); }
            catch { return null; }
            var result = new List<string>();
            foreach (string line in lines)
                if (!string.IsNullOrWhiteSpace(line)) result.Add(line);
            return result;
        }

        /// <summary>ReadIds, read again up to <see cref="PendingModuleUpdates.MarkerReReads"/> times while it answers
        /// null: a scanner's hold on a file just written usually ends within a few tens of milliseconds. Still
        /// null after that means unreadable, and the caller refuses to write.</summary>
        private static List<string> ReadIdsReReading(string markerPath, Action beforeReRead)
        {
            List<string> ids = ReadIds(markerPath);
            for (int reRead = 0; ids == null && reRead < PendingModuleUpdates.MarkerReReads; reRead++)
            {
                if (beforeReRead != null) beforeReRead();
                ids = ReadIds(markerPath);
            }
            return ids;
        }

        /// <summary>The shipped pause before each re-read: the update marker's, on the UI thread the pane calls from.</summary>
        private static void PauseBeforeReRead()
        {
            Thread.Sleep(PendingModuleUpdates.MarkerReReadDelayMilliseconds);
        }
    }
}
