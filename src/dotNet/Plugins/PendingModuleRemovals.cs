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
    ///
    /// A write that fails part-way leaves the marker as it was (marathon 1201 round 4): a list that is not empty is
    /// written beside the marker and swapped over it whole (WriteIds), never written over the live file.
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
            // EVERY CONFIRMATION IS AN OPERATION OF ITS OWN (N-audit-1201-F-C07 and F-C04, round 3): "<folder>\t<id>\t<op>", the op
            // new each time, the same uninstall confirmed twice included. The op is what its revocation is recorded under at
            // every attempt (HostCredentialStore.RecordRevocation), and the line as a whole is the confirmation's revision, which
            // an update compares with the one it reviewed before it may cancel the uninstall (PublishUnlessRemovedSince).
            string entry = f + "\t" + (id ?? "") + "\t" + HostCredentialStore.NewOperation();
            // The receipt of a removal already under way stays for the same request (the same folder and identity), whatever
            // its op: it is bound to the request, never the op (ReceiptBindingOf).
            // A placement that stopped after cancelling this folder's uninstall (round 6) holds the cancelled lines in its intent
            // until the next start settles it; the same request confirmed again meanwhile keeps the receipt too, so the removal
            // that was under way still finishes (ReconcilePlacement then leaves the lines to this confirmation).
            // READ AS THE MARKER IS (round 7, the review's second point): an intent this account cannot read now is not "no
            // intent". Taken as none, a confirmation of the very request the intent holds deleted the receipt that request's
            // removal needs, and the folder's cleanup could never finish. So it is read again as the marker is, and one still
            // unreadable refuses the confirmation with the marker, the receipt and the intent left as they were.
            List<string> cancelledByPlacement = ReadIdsReReading(ModuleRemovalTarget.PlacementPath(Path.GetFullPath(markerPath), f), beforeReRead);
            if (cancelledByPlacement == null)
                throw new IOException("The record an interrupted install of this module left could not be read, so the list of " +
                    "uninstalls was left as it was. Try the uninstall again in a moment.");
            bool sameRequest = marked.Concat(cancelledByPlacement).Any(line => string.Equals(FolderOf(line), f, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(ReceiptBindingOf(line), ReceiptBindingOf(entry), StringComparison.Ordinal));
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

        /// <summary>The identity a marker line proves: the admitted id in its second field, or null when the line names none (a
        /// folder-only line from an older app, or an empty id). Pure.</summary>
        internal static string IdentityOf(string line)
        {
            string text = line ?? "";
            int tab = text.IndexOf('\t');
            // A folder-only line is what an older app wrote for EVERY folder, a renamed or unloaded module's included, so it
            // proves no identity (Codex ff5c1ae9, point 3a): the folder may go, its data and grant stay.
            if (tab < 0) return null;
            string rest = text.Substring(tab + 1);
            int second = rest.IndexOf('\t');
            string id = (second < 0 ? rest : rest.Substring(0, second)).Trim();
            return id.Length == 0 ? null : id;
        }

        /// <summary>The operation a marker line carries in its third field (round 3), or null for a line an older app wrote
        /// ("folder" or "folder\tid"). Pure.</summary>
        internal static string OperationOf(string line)
        {
            string text = line ?? "";
            int first = text.IndexOf('\t');
            if (first < 0) return null;
            int second = text.IndexOf('\t', first + 1);
            if (second < 0) return null;
            string op = text.Substring(second + 1).Trim();
            return op.Length == 0 ? null : op;
        }

        /// <summary>The part of a marker line an uninstall's receipt is bound to (ModuleRemovalTarget.Remove): the request, its
        /// folder and identity, never its operation. A line an older app wrote is bound as written, so a removal it began
        /// finishes under this app, and a migrated one ("folder\tid" given its op) keeps the same binding. Pure.</summary>
        internal static string ReceiptBindingOf(string line)
        {
            string text = line ?? "";
            int first = text.IndexOf('\t');
            int second = first < 0 ? -1 : text.IndexOf('\t', first + 1);
            return second < 0 ? text : text.Substring(0, second);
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

        /// <summary>What <see cref="RevisionOf(string, string)"/> answers for a marker that cannot be read: never a line, so it
        /// equals no confirmation, and a publication then refuses over any uninstall it finds (fail closed toward the uninstall).</summary>
        internal const string UnreadableRevision = "\n(the list of uninstalls could not be read)";

        /// <summary>
        /// THE CONFIRMATION'S REVISION (N-audit-1201-F-C04 round 3, the review's fifth point): the marker line of
        /// <paramref name="folder"/>'s uninstall as it stands now, null when none waits, or <see cref="UnreadableRevision"/>.
        /// Every confirmation writes a line with an operation of its own, so two confirmations of the same uninstall, in this
        /// copy of the app or another, are two revisions. An update or reinstall reads it at its press and hands it to its
        /// publication (<see cref="PublishUnlessRemovedSince"/>), which cancels only the uninstall it reviewed. A query outside
        /// the lease, through the shared read IsMarked uses.
        /// </summary>
        internal static string RevisionOf(string folder)
        {
            return RevisionOf(folder, FilePath);
        }

        internal static string RevisionOf(string folder, string markerPath)
        {
            if (string.IsNullOrWhiteSpace(folder)) return null;
            List<string> marked = PendingModuleUpdates.ReadMarkerShared(markerPath, null);
            if (marked == null) return UnreadableRevision;
            string wanted = folder.Trim();
            foreach (string line in marked)
                if (string.Equals(FolderOf(line), wanted, StringComparison.OrdinalIgnoreCase)) return line;
            return null;
        }

        /// <summary>A pending uninstall of the folder that the update, reinstall or install could not match to what its press
        /// checked (round 3): nothing was handed over, and the uninstall runs at the next start. Worded by round 5 (the review's
        /// third point) to say only what the comparison establishes, never when that uninstall was confirmed: the press may have
        /// found the list unreadable, a start may have given an older line its operation since, or it may be a later
        /// confirmation. The name is round 3's.</summary>
        internal sealed class RemovalConfirmedSinceException : IOException
        {
            internal RemovalConfirmedSinceException(string folder)
                : base("an uninstall of " + folder + " waiting for the next start does not match what was checked when this began, " +
                       "so nothing was handed over; the uninstall still runs at the next start.") { }
        }

        /// <summary>A reinstall with nothing to replace (round 5, the review's first point): no uninstall its press checked still
        /// waits for the folder, so an uninstall may have been confirmed and finished meanwhile. Nothing was placed. Worded by
        /// round 6 (the review's second point) to say only what the check under the lease establishes: the folder's state is
        /// not looked at here, and another copy of the app may have put a module in it since the caller found it empty.</summary>
        internal sealed class NothingToReinstallException : IOException
        {
            internal NothingToReinstallException(string folder)
                : base("no uninstall of " + folder + " that was checked when this reinstall began is waiting any more, so nothing " +
                       "was put in place.") { }
        }

        /// <summary>A placement whose uninstall could not be cancelled (round 5, the review's second point). The cancel is
        /// written BEFORE the module is placed, so nothing was placed, and the uninstall runs at the next start with its
        /// receipt, as it would have.</summary>
        internal sealed class UninstallNotCancelledException : IOException
        {
            internal UninstallNotCancelledException(Exception cause) : base(Words(cause.Message), cause) { }

            /// <summary>The words, with <paramref name="cause"/> as the caller can show it (see UninstallStillWaitsException).</summary>
            internal static string Words(string cause)
            {
                return "the uninstall waiting for the next start could not be cancelled (" + cause + "), so nothing was put in place, " +
                       "and that uninstall still runs at the next start.";
            }
        }

        /// <summary>A placement that failed after its uninstall was cancelled, where putting the uninstall back failed too
        /// (round 5). Since round 6 the placement's intent, written before the cancel, stays: the next start puts the lines back
        /// and the uninstall runs then (ReconcilePlacements), so the words say that, not that the uninstall is lost.</summary>
        internal sealed class UninstallNotRestoredException : IOException
        {
            internal readonly string Placing, Restoring;

            internal UninstallNotRestoredException(Exception placing, Exception restoring)
                : base(Words(placing.Message, restoring.Message), placing)
            {
                Placing = placing.Message;
                Restoring = restoring.Message;
            }

            /// <summary>The words, each cause as the caller can show it.</summary>
            internal static string Words(string placing, string restoring)
            {
                return placing + " The uninstall that was waiting for it had been cancelled first and could not be put back now (" +
                       restoring + "); the next start puts it back, and it runs then.";
            }
        }

        /// <summary>The update or reinstall WAS handed over, and the uninstall it reviewed could not be cancelled (round 3): the
        /// partial progress the caller reports, never "couldn't update".</summary>
        internal sealed class UninstallStillWaitsException : IOException
        {
            internal UninstallStillWaitsException(Exception cause) : base(Words(cause.Message), cause) { }

            /// <summary>The words, with <paramref name="cause"/> as the caller can show it: the pane shortens the cause alone, so
            /// the consequence after it is never the part cut off.</summary>
            internal static string Words(string cause)
            {
                return "the uninstall waiting for the next start could not be cancelled (" + cause + "), so the next start " +
                       "uninstalls it first and the staged copy is then discarded.";
            }
        }

        /// <summary>
        /// A PUBLICATION THAT CANCELS ONLY WHAT IT REVIEWED (N-audit-1201-F-C04 round 3, the review's fifth point). An update or
        /// reinstall of <paramref name="folder"/> cancels a pending uninstall of it (F352), and did so unconditionally, after
        /// the update's own lease was released: an uninstall confirmed in another copy of the app while the download ran, or
        /// the same uninstall confirmed again, was cancelled with it. Now, under the removal marker's lease for the whole step:
        /// the folder's line is read; a line other than <paramref name="reviewed"/> (the revision the press read, null when no
        /// uninstall waited then) is a confirmation made since, and the publication is refused
        /// (<see cref="RemovalConfirmedSinceException"/>) before anything is handed over; otherwise <paramref name="publish"/>
        /// runs, and the reviewed line, if any, is removed. A removal write that fails after the publication is partial
        /// progress (<see cref="UninstallStillWaitsException"/>). A marker that cannot be read refuses before anything is
        /// handed over. Lock order: the removal marker's lease, then the update marker's (inside <paramref name="publish"/>);
        /// nothing takes them the other way round.
        /// </summary>
        internal static void PublishUnlessRemovedSince(string folder, string reviewed, string markerPath, Action beforeReRead, Action publish)
        {
            HandOverUnlessRemovedSince(folder, reviewed, markerPath, beforeReRead, publish, "this update was not queued");
        }

        /// <summary>
        /// A NEW MODULE'S PLACEMENT, CONDITIONAL ON THE UNINSTALL ITS PRESS REVIEWED (marathon 1201 round 4, the review's third
        /// point): the Modules pane's install flow when the install folder is absent after the download, a reinstall's
        /// included (an uninstall whose folder went and whose cleanup still waits leaves exactly that). It moved the module
        /// into place and then Unmark forgot every line of the folder, an uninstall confirmed after the press with it. Now
        /// <paramref name="place"/> (the move) and the cancel are one step under the removal lease: a line other than
        /// <paramref name="reviewed"/> refuses before anything is placed (RemovalConfirmedSinceException).
        ///
        /// A REINSTALL NEEDS SOMETHING TO REPLACE (round 5, the review's first point). <paramref name="replacing"/> is a failed
        /// row's Reinstall, whose press saw the install folder. With that folder gone, it may place the module only while the
        /// uninstall its press reviewed still waits for it. With no line for the folder at all, an uninstall may have been
        /// confirmed AND finished meanwhile (another copy of the app and its start): the folder and the line went together,
        /// a comparison of lines saw no conflict, and the move put the module back. That refuses now
        /// (NothingToReinstallException). An Install is not refused: its press saw no installed copy to keep.
        ///
        /// THE CANCEL IS DURABLE BEFORE THE MODULE IS PLACED (round 5, the review's second point). The move ran first, so a
        /// cancel that failed after it left the old line with its receipt, which is bound to the removed folder's identity
        /// (ModuleRemovalTarget): the next start refused the new folder as a different installation, the loader skipped it as
        /// still being removed, and the module the user had just installed never loaded. Now the folder's lines are written
        /// out first. A write that fails places nothing (UninstallNotCancelledException), and the uninstall runs at the next
        /// start as it would have. A move that fails after the cancel writes the lines back, so the uninstall and its receipt
        /// still agree; a write-back that fails too is said (UninstallNotRestoredException). The receipt goes once the module
        /// is in place.
        ///
        /// A STOP BETWEEN THE STEPS IS RECOVERED (round 6, the review's first point). The catches above run only while the
        /// process does: one that ended after the cancel and before the move left the uninstall cancelled with nothing placed,
        /// and the next start, which reads only the marker, could not find it again. The placement now records its intent (the
        /// lines it cancels) before the cancel, and the start settles every intent left (ReconcilePlacements): the uninstall
        /// goes back when no module was placed, and the module stays when one was. An intent that cannot be written places
        /// nothing (UninstallNotCancelledException), as a cancel that cannot be written does.
        /// </summary>
        internal static void InstallUnlessRemovedSince(string folder, string reviewed, bool replacing, Action place)
        {
            InstallUnlessRemovedSince(folder, reviewed, replacing, FilePath, place);
        }

        internal static void InstallUnlessRemovedSince(string folder, string reviewed, bool replacing, string markerPath, Action place)
        {
            PlaceUnlessRemovedSince(folder, reviewed, replacing, markerPath, PauseBeforeReRead, place);
        }

        private static void PlaceUnlessRemovedSince(string folder, string reviewed, bool replacing, string markerPath, Action beforeReRead,
            Action place)
        {
            if (string.IsNullOrWhiteSpace(folder)) throw new InvalidDataException("No module folder was named.");
            const string refused = "this module was not installed";
            using (Locked(markerPath, refused))
            {
                List<string> mine;
                List<string> marked = ReviewedLines(folder, reviewed, markerPath, beforeReRead, refused, out mine);
                string wanted = folder.Trim();
                if (replacing && mine.Count == 0) throw new NothingToReinstallException(wanted);
                if (mine.Count == 0)
                {
                    place();
                    return;
                }
                List<string> others = marked.FindAll(line => !string.Equals(FolderOf(line), wanted, StringComparison.OrdinalIgnoreCase));
                // THE INTENT BEFORE THE CANCEL (round 6, the review's first point): the lines this placement cancels, kept beside
                // the marker until the module is in place or the lines are back. A process that stops after the cancel and
                // before the move leaves it, and the next start puts the uninstall back (ReconcilePlacements); one that stops
                // after the move leaves it too, and the next start keeps the module and clears the receipt. An intent that
                // cannot be written places nothing, and the marker is not touched.
                string intent = ModuleRemovalTarget.PlacementPath(Path.GetFullPath(markerPath), wanted);
                if (!DesktopAICompanion.ModuleKit.AtomicFile.TryWriteAllText(intent, string.Join("\n", mine) + "\n", null))
                    throw new UninstallNotCancelledException(new IOException("the record of this placement could not be saved"));
                try { WriteIds(markerPath, others); }
                catch (Exception ex) { DropPlacement(intent); throw new UninstallNotCancelledException(ex); }
                PlacementStepForSelfTest?.Invoke("cancelled");
                try { place(); }
                catch (Exception placing)
                {
                    // The intent stays when the lines cannot be put back now: the next start puts them back.
                    try { WriteIds(markerPath, marked); }
                    catch (Exception restoring) { throw new UninstallNotRestoredException(placing, restoring); }
                    DropPlacement(intent);
                    throw;
                }
                PlacementStepForSelfTest?.Invoke("placed");
                // The module is in place: the cancelled uninstall's receipt goes, then the intent. A receipt that cannot be
                // deleted now keeps the intent, and the next start deletes both.
                try { File.Delete(ModuleRemovalTarget.ReceiptPath(markerPath, wanted)); }
                catch (Exception) { return; }
                DropPlacement(intent);
            }
        }

        /// <summary>--module-host-selftest's seam: runs between a placement's durable steps, handed "cancelled" (the cancel is
        /// written, the module not moved) or "placed" (the module is moved in, the receipt not deleted), where the self-test
        /// ends the "process" with a throw that no catch of the placement sees (round 6). Null in the app.</summary>
        internal static Action<string> PlacementStepForSelfTest;

        /// <summary>Delete a placement's intent; one left behind is settled by the next start, harmlessly.</summary>
        private static void DropPlacement(string intent)
        {
            try { File.Delete(intent); } catch { }
        }

        /// <summary>
        /// THE PLACEMENTS AN EARLIER PROCESS LEFT (marathon 1201 round 6, the review's first point), settled at the start under
        /// the removal lease before the marker is read. A placement writes its intent, then the cancel, then moves the module
        /// in, then deletes the receipt and the intent; a process that stopped in between left an intent, and no catch ran.
        /// For each: the module folder there means the module was placed (by that placement, or by an install since), so the
        /// cancelled uninstall stays cancelled and its receipt, bound to the folder it removed, goes; an uninstall confirmed
        /// since stays marked and removes the folder there now. No folder means the move never happened: the cancelled lines go
        /// back behind every line there now, unless a later uninstall of the folder is marked (it supersedes them, and keeps
        /// the receipt when it is the same request, MarkForRemovalLocked), and the uninstall runs at this start. An intent that
        /// cannot be read, settled or deleted stays for the next start, and says so, and its folder's lines wait for that start
        /// too (PlacementsLeft, round 7). "No folder" is an open's "not found" under a modules folder that opened; a folder
        /// that cannot be looked at is neither, so its intent stays too (ModuleRemovalTarget.FolderThere, round 8).
        /// </summary>
        private static void ReconcilePlacements(string modulesRoot, string markerPath, Action<string> log)
        {
            string marker = Path.GetFullPath(markerPath);
            string directory = Path.GetDirectoryName(marker);
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
            string[] intents;
            try { intents = Directory.GetFiles(directory, Path.GetFileName(marker) + ".*.placing"); }
            catch (Exception ex)
            {
                log?.Invoke("could not look for module placements an earlier start left unfinished (" + ex.Message + "); they are looked for again at the next start");
                return;
            }
            foreach (string intent in intents)
            {
                try { ReconcilePlacement(modulesRoot, marker, intent, log); }
                catch (Exception ex)
                {
                    log?.Invoke("could not settle the module placement recorded in '" + Path.GetFileName(intent) + "' (" + ex.Message +
                        "); it is settled at the next start");
                }
            }
        }

        /// <summary>The placement intents still beside the marker once ReconcilePlacements has run (round 7), as full paths:
        /// whatever kept one there (it could not be read, settled or deleted), its folder's lines wait for the next start.
        /// Null when they cannot be looked for: then every line waits.</summary>
        private static HashSet<string> PlacementsLeft(string markerPath, Action<string> log)
        {
            string marker = Path.GetFullPath(markerPath);
            var left = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string directory = Path.GetDirectoryName(marker);
            try
            {
                foreach (string intent in Directory.GetFiles(directory, Path.GetFileName(marker) + ".*.placing"))
                    left.Add(Path.GetFullPath(intent));
            }
            catch (Exception ex)
            {
                log?.Invoke("could not look for module placements left unsettled (" + ex.Message + "); every uninstall waits for the next start");
                return null;
            }
            return left;
        }

        private static void ReconcilePlacement(string modulesRoot, string marker, string intent, Action<string> log)
        {
            List<string> cancelled = ReadIds(intent);
            if (cancelled == null) throw new IOException("it could not be read");
            string folder = cancelled.Count == 0 ? "" : FolderOf(cancelled[0]);
            ModuleRemovalTarget.RequireFolderName(folder);
            if (!cancelled.TrueForAll(line => string.Equals(FolderOf(line), folder, StringComparison.OrdinalIgnoreCase)) ||
                !string.Equals(ModuleRemovalTarget.PlacementPath(marker, folder), intent, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("it does not name the one module folder its name was made from");
            List<string> marked = ReadIds(marker);
            if (marked == null) throw new IOException("the list of uninstalls waiting for the next start could not be read");
            bool later = marked.Exists(line => string.Equals(FolderOf(line), folder, StringComparison.OrdinalIgnoreCase));
            // THERE, NOT THERE, OR UNKNOWN (round 8, the review's point): only an open that answers "not found" under a modules
            // folder that opened means the move never happened. Directory.Exists answered false when the folder could not be
            // looked at (access denied, an I/O error, a network data root that dropped for a moment), and a replacement the
            // user had installed was taken for one never moved in: its cancelled uninstall went back and the intent was
            // deleted, so a later start, finding no receipt, recorded the replacement afresh and removed it with its data.
            // Now anything but those two answers throws (FolderThere): ReconcilePlacements logs it, the intent stays, and the
            // folder's lines wait for the next start (PlacementsLeft).
            if (ModuleRemovalTarget.FolderThere(modulesRoot, folder))
            {
                // The receipt names the folder the cancelled uninstall removed, never this one: it goes even under a later
                // uninstall, whose removal records the folder there now afresh (ModuleRemovalTarget.Remove).
                File.Delete(ModuleRemovalTarget.ReceiptPath(marker, folder));
                log?.Invoke("module '" + folder + "' was placed before the app stopped; the uninstall that placement cancelled stays cancelled");
            }
            else if (!later)
            {
                var restored = new List<string>(marked);
                restored.AddRange(cancelled);
                WriteIds(marker, restored);
                // Said as what is now true (round 8, the review's first low point): the delete of the intent below can still
                // fail, and then the lines wait for the next start instead of running at this one.
                log?.Invoke("the placement of module '" + folder + "' stopped before the module was moved in; the uninstall it had " +
                    "cancelled is back on the list of uninstalls");
            }
            File.Delete(intent);
        }

        private static void HandOverUnlessRemovedSince(string folder, string reviewed, string markerPath, Action beforeReRead, Action publish,
            string refused)
        {
            if (string.IsNullOrWhiteSpace(folder)) throw new InvalidDataException("No module folder was named.");
            using (Locked(markerPath, refused))
            {
                List<string> mine;
                List<string> marked = ReviewedLines(folder, reviewed, markerPath, beforeReRead, refused, out mine);
                string wanted = folder.Trim();
                publish();
                if (mine.Count == 0) return;
                try
                {
                    marked.RemoveAll(line => string.Equals(FolderOf(line), wanted, StringComparison.OrdinalIgnoreCase));
                    WriteIds(markerPath, marked);
                }
                catch (Exception ex) { throw new UninstallStillWaitsException(ex); }
                // The cancelled uninstall's receipt: one left over is deleted by the next confirmation, which is a new request.
                try { File.Delete(ModuleRemovalTarget.ReceiptPath(markerPath, wanted)); } catch { }
            }
        }

        /// <summary>The check every hand-over makes first, under the removal lease its caller holds (round 3; shared by the
        /// publication and the placement since round 5): the marker's lines, an unreadable marker refused, and a line for
        /// <paramref name="folder"/> other than <paramref name="reviewed"/> refused (RemovalConfirmedSinceException).
        /// <paramref name="mine"/>: the folder's lines, each of them the reviewed one.</summary>
        private static List<string> ReviewedLines(string folder, string reviewed, string markerPath, Action beforeReRead, string refused,
            out List<string> mine)
        {
            List<string> marked = ReadIdsReReading(markerPath, beforeReRead);
            if (marked == null)
            {
                throw new IOException("The list of uninstalls waiting for the next start could not be read, so " + refused +
                    ": an uninstall of it may be waiting. Try again in a moment.");
            }
            string wanted = folder.Trim();
            mine = marked.FindAll(line => string.Equals(FolderOf(line), wanted, StringComparison.OrdinalIgnoreCase));
            if (mine.Exists(line => !string.Equals(line, reviewed, StringComparison.Ordinal)))
                throw new RemovalConfirmedSinceException(wanted);
            return marked;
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
        private static void CompleteRevocations(string grantsDirectory, Action<string> log, HostCredentialStore.UninstallsSeen seen)
        {
            HostCredentialStore.CompleteRevocations(grantsDirectory, log, seen);
        }

        /// <summary>Whether "&lt;folder&gt;&lt;suffix&gt;" fits in one path component (255 characters), and so can be on disk
        /// at all (N-modules-long-folder-suffix-01, part b).</summary>
        private static bool SiblingCanExist(string folder, string suffix)
        {
            return folder.Length + suffix.Length <= ModuleUpdateDirectories.MaximumNameLength;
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
            // WHAT THIS START SAW OF ITS UNINSTALLS (N-modules-revocation-log-early-01, rounds 1 and 2), for the forget's log line
            // below: null unless the marker was read under its lease, and then the identities of the lines kept for the next
            // start and of the folders removed now. A start that never read it (unreadable, its lease another copy's or not to be
            // had, unreadable under the lease) does not know which uninstalls wait, so its forget claims none either way.
            HostCredentialStore.UninstallsSeen seen;
            IReadOnlyList<string> unfinished = RemovePending(modulesRoot, markerPath, moduleDataRoot, stagingRoot, log, removed,
                reportFailure, grantsDirectory, out seen);
            if (afterRemovalsForSelfTest != null) afterRemovalsForSelfTest();
            // On every start, whatever the marker said or whether its lease was had: a revocation an earlier start recorded and
            // could not finish stands until this does, and it has its own lock (the grants').
            if (grantsDirectory != null) CompleteRevocations(grantsDirectory, log, seen);
            return unfinished;
        }

        /// <summary>--module-host-selftest's seam: runs under the launch's removal lease, after the readability probe and before
        /// the locked read, where the self-test makes the marker unreadable so the locked read's own refusal is what answers
        /// (round 3; the probe answers every hold made before the launch). Null in the app.</summary>
        internal static Action<string> UnderLaunchLeaseForSelfTest;

        private static IReadOnlyList<string> RemovePending(string modulesRoot, string markerPath,
            string moduleDataRoot, string stagingRoot, Action<string> log, List<string> removed, Action<string, string> reportFailure,
            string grantsDirectory, out HostCredentialStore.UninstallsSeen seen)
        {
            seen = null;   // until the marker is read under its lease (ProcessPendingLocked); every early return below keeps it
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
                Action<string> underLease = UnderLaunchLeaseForSelfTest;
                if (underLease != null) underLease(markerPath);
                IReadOnlyList<string> unfinished = ProcessPendingLocked(modulesRoot, markerPath, moduleDataRoot, stagingRoot, log, removedNow, reportFailure,
                    grantsDirectory, out seen);
                if (seen != null) seen.RemovedNow.UnionWith(removedNow);   // each identity whose folder went this start
                if (removed != null) removed.AddRange(removedNow);
                return unfinished;
            }
        }

        private static IReadOnlyList<string> ProcessPendingLocked(string modulesRoot, string markerPath,
            string moduleDataRoot, string stagingRoot, Action<string> log, List<string> removed, Action<string, string> reportFailure,
            string grantsDirectory, out HostCredentialStore.UninstallsSeen seen)
        {
            seen = null;
            // A placement an earlier process left between its durable steps first (round 6): its cancelled uninstall may go back
            // into the marker read next, and run at this start.
            ReconcilePlacements(modulesRoot, markerPath, log);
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
            seen = new HostCredentialStore.UninstallsSeen();   // read under the lease: from here what it names is known
            if (ids.Count == 0) return unfinished;
            // A FOLDER WHOSE PLACEMENT INTENT IS STILL THERE WAITS (round 7, the review's first point). Settling an intent and
            // running its folder's lines are one step that must be retried together: an intent whose delete failed outlived
            // the lines it had put back, which then finished and took their receipt with them, and the next start put the
            // same lines back once more over no folder and no receipt, an uninstall stuck for good. The same happened after
            // a later uninstall of a placed module, and after a placement's own delete of its intent failed. Now every line
            // of a folder with an intent left after ReconcilePlacements stays marked, with its receipt, and is reported
            // unfinished this start; the next start settles the intent and runs the lines. Other folders go on.
            HashSet<string> placing = PlacementsLeft(markerPath, log);
            // A LINE AN OLDER APP WROTE GETS ITS OPERATION FIRST, durably (round 3, the review's third point): "folder\tid" with
            // no op would record a fresh revocation at every attempt, and a replay after its finish would forget an answer
            // given since. So each such line is given one and the marker rewritten BEFORE any revocation is recorded; when that
            // write fails, those lines are left for the next start (the uninstall stays marked), and the rest go on. The
            // receipt binding is unchanged by it (ReceiptBindingOf), so a removal an older app began still finishes.
            var migrated = new List<string>();
            var notMigrated = new HashSet<string>(StringComparer.Ordinal);
            bool needsMigration = false;
            foreach (string line in ids)
            {
                if (IdentityOf(line) != null && OperationOf(line) == null)
                {
                    migrated.Add(ReceiptBindingOf(line) + "\t" + HostCredentialStore.NewOperation());
                    needsMigration = true;
                }
                else migrated.Add(line);
            }
            if (needsMigration && grantsDirectory != null)
            {
                try
                {
                    WriteIds(markerPath, migrated);
                    ids = migrated;
                }
                catch (Exception ex)
                {
                    log?.Invoke("could not give the older uninstall lines an operation of their own (" + ex.Message + "); they wait for the next start");
                    foreach (string line in ids) if (IdentityOf(line) != null && OperationOf(line) == null) notMigrated.Add(line);
                }
            }
            foreach (string line in ids)
            {
                // The folder the module was installed in, and the identity its removal proved (N-audit-1106-241, revised
                // 2026-11-28): data and the sign-in grant go ONLY under that identity, never under a folder name another
                // module may declare; an unknown identity leaves both alone.
                string id = FolderOf(line);
                string identity = IdentityOf(line);
                bool installRemoved = false;
                if (placing == null || placing.Contains(ModuleRemovalTarget.PlacementPath(Path.GetFullPath(markerPath), id)))
                {
                    unfinished.Add(id);
                    unfinishedLines.Add(line);
                    // The reason as far as it is known (round 8, the review's second low point): with no list of the records,
                    // nothing says this folder left one.
                    string waits = id + " was not removed: " + (placing == null
                        ? "the records interrupted installs leave could not be looked for at this start."
                        : "a record an interrupted install of it left could not be cleared at this start.");
                    log?.Invoke(waits + " The uninstall stays marked for the next start.");
                    reportFailure?.Invoke(id, waits);
                    continue;
                }
                if (notMigrated.Contains(line))
                {
                    unfinished.Add(id);
                    unfinishedLines.Add(line);
                    string waits = id + " was not removed: the list of uninstalls waiting for the next start could not be updated.";
                    log?.Invoke(waits + " The uninstall stays marked for the next start.");
                    reportFailure?.Invoke(id, waits);
                    continue;
                }
                // THE REVOCATION FIRST (N-audit-1201-F-C07): the identity's answer is recorded as to be forgotten before any
                // of the line's folders is touched, under the line's own operation (round 3), the same at every attempt. When
                // that cannot be had, nothing of the line is removed this start: it stays marked, its module is not loaded (the
                // loader skips what is still being removed), and the next start tries again. No line's proof is ever retired
                // without its revocation standing.
                if (identity != null && grantsDirectory != null &&
                    !HostCredentialStore.RecordRevocation(grantsDirectory, identity, OperationOf(line), log))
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
                    ModuleRemovalTarget.Remove(modulesRoot, id, markerPath, ReceiptBindingOf(line));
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
                        // A SIBLING NAME OVER 255 CHARACTERS CANNOT EXIST (N-modules-long-folder-suffix-01, part b), so it is
                        // absent, not an error. Child refuses to build one, and that refusal, after the folder and the data
                        // folder were already gone, kept the line and its receipt: every later start then deleted the module's
                        // data folder again, a reinstall's included. Each sibling is asked about only when its name can exist.
                        string replaced = SiblingCanExist(id, ".replaced") ? PendingModuleUpdates.ReplacedDirectory(id, stagingRoot) : null;
                        if (replaced != null && Directory.Exists(replaced)) Directory.Delete(replaced, true);
                        string staged = SiblingCanExist(id, ".staged") ? PendingModuleUpdates.StagedDirectory(id, stagingRoot) : null;
                        if (staged != null && Directory.Exists(staged)) Directory.Delete(staged, true);
                        // ...and a payload a publication had set aside (round 3, PendingModuleUpdates.SupersededDirectory).
                        string superseded = id.Length <= PendingModuleUpdates.MaximumUpdateFolderLength ? PendingModuleUpdates.SupersededDirectory(id, stagingRoot) : null;
                        if (superseded != null && Directory.Exists(superseded)) Directory.Delete(superseded, true);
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
            // EVERY LINE KEPT FOR THE NEXT START IS AN UNINSTALL STILL PENDING (N-modules-revocation-log-early-01): a removal that
            // failed, a folder an interrupted install still holds, a line that could not get its operation, a revocation that
            // could not be recorded. A revocation an earlier start recorded for any of them is finished by this start's forget,
            // which then says the uninstall is still pending, never that it was done.
            foreach (string kept in unfinishedLines)
            {
                string keptIdentity = IdentityOf(kept);
                if (keptIdentity != null) seen.Pending.Add(keptIdentity);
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
        /// folder is "already gone", and every other failure throws to the callers above.
        ///
        /// A LIST THAT IS NOT EMPTY REPLACES THE MARKER WHOLE (marathon 1201 round 4, the review's first point). It was
        /// written straight over the live file, so a write that failed after the open (a full disk, a process ending, an
        /// I/O error part-way) left it empty or shortened: every uninstall the cut-off lines named was lost, unrelated ones
        /// included. Round 3 leaned on this write twice, to give older lines their operation before a revocation and to
        /// cancel the uninstall an update reviewed, and both promise the uninstall still waits when it throws. Now the list is
        /// written to a new file beside the marker, flushed, then swapped over it (<see cref="ReplaceWhole"/>), so until the
        /// swap the earlier list stands as it was.</summary>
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
            ReplaceWhole(markerPath, kept);
        }

        /// <summary>--module-host-selftest's seam: runs while a removal-marker write has its new file open with the first line
        /// written and flushed, where the self-test fails the write part-way (round 4). Handed the path being written. Null in
        /// the app.</summary>
        internal static Action<string> PartWayThroughWriteForSelfTest;

        /// <summary>
        /// The removal marker REPLACED WHOLE (round 4): the lines go to a new file in the marker's own folder, flushed through
        /// to disk, which ModuleKit's AtomicFile then swaps over the marker, as the update marker's publication and the
        /// revocation ledger are written. A failure before the swap leaves the earlier marker as it was, and the new file is
        /// deleted. A marker that is not there yet is created by the same swap, so no probe of it is needed (a probe this
        /// account is refused answers "not there", N-codex-review-01). Throws an IOException on failure, as the in-place write
        /// did, the Win32 error of the swap's fallback included.
        /// </summary>
        private static void ReplaceWhole(string markerPath, List<string> lines)
        {
            string fresh = markerPath + "." + Guid.NewGuid().ToString("N") + ".new";
            try
            {
                WriteLinesFlushed(fresh, lines);
                try { DesktopAICompanion.ModuleKit.AtomicFile.ReplaceExisting(fresh, markerPath, null, CancellationToken.None); }
                catch (Win32Exception ex) { throw new IOException(ex.Message, ex); }
            }
            finally
            {
                try { File.Delete(fresh); } catch { }
            }
        }

        /// <summary>Write <paramref name="lines"/> to <paramref name="path"/> and flush them through to disk. Shares reading, as
        /// File.WriteAllLines did.</summary>
        private static void WriteLinesFlushed(string path, List<string> lines)
        {
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                for (int i = 0; i < lines.Count; i++)
                {
                    writer.WriteLine(lines[i]);
                    Action<string> partWay = i == 0 ? PartWayThroughWriteForSelfTest : null;
                    if (partWay != null)
                    {
                        writer.Flush();
                        stream.Flush(true);
                        partWay(path);
                    }
                }
                writer.Flush();
                stream.Flush(true);
            }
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
