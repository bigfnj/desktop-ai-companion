using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

namespace DesktopAICompanion.Plugins
{
    /// <summary>
    /// The update half of <see cref="PendingModuleRemovals"/>, and it exists for the same reason: a module's
    /// DLL is locked for as long as its AssemblyLoadContext is loaded, so the process the user clicked
    /// "Update" in can never overwrite the files it is replacing. The download is verified and unpacked into a
    /// STAGING folder, the id is recorded, the caller restarts, and the next process swaps the staged payload
    /// into place (<see cref="ProcessPending"/>) before <c>ModuleHost.LoadFrom</c> locks anything.
    ///
    /// Two placement rules matter. The staging root sits beside <c>modules/</c> and NOT inside it, because
    /// <c>ModuleHost.LoadFrom</c> loads every subdirectory it finds and would happily load a half-written
    /// "aibrain.new" as a module; it is under <see cref="AppContext.BaseDirectory"/> rather than the data root
    /// so the swap is a same-volume <see cref="Directory.Move"/> (a portable install can sit on a different
    /// drive than <c>%LOCALAPPDATA%</c>). The marker file follows removals and lives in the data root.
    ///
    /// Unlike an uninstall, an update deliberately leaves the module's DATA directory alone: keeping settings,
    /// API keys and history across an update is the entire point of having an update path instead of telling
    /// people to uninstall and reinstall.
    /// </summary>
    internal static class PendingModuleUpdates
    {
        private const string StagedSuffix = ".staged";
        private const string ReplacedSuffix = ".replaced";
        private const string SupersededSuffix = ".superseded";
        private const string PriorSuffix = ".prior";
        private const int AttemptNonceLength = 32;
        /// <summary>The suffix shared by literal-owner and digest-owner attempt directories.</summary>
        internal const string AttemptSuffix = ".attempt";

        // Every accepted update must also fit the backup name needed at restart.
        internal static int MaximumUpdateFolderLength => ModuleUpdateDirectories.MaximumNameLength - ReplacedSuffix.Length;

        internal static string UpdateFolderLengthProblem(string folder)
        {
            if (folder == null || folder.Length <= MaximumUpdateFolderLength) return null;
            return $"This folder name is too long for an update ({folder.Length} characters, limit {MaximumUpdateFolderLength}). " +
                   "Close the app, shorten the folder name, and start it again.";
        }

        private static void RequireUpdateFolder(string folder)
        {
            ModuleUpdateDirectories.RequireName(folder);
            string problem = UpdateFolderLengthProblem(folder);
            if (problem != null) throw new InvalidDataException(problem);
        }

        private static (string Owner, string Separator) AttemptOwner(string folder)
        {
            if (folder.Length + 1 + AttemptNonceLength + AttemptSuffix.Length <= ModuleUpdateDirectories.MaximumNameLength)
                return (folder, ".");
            return (ModuleRemovalTarget.FolderDigest(folder), ".L");
        }

        internal static bool IsAttemptFor(string folder, string attemptLeaf)
        {
            if (!ModuleUpdateDirectories.IsValidName(folder) || folder.Length > MaximumUpdateFolderLength || attemptLeaf == null) return false;
            var (owner, separator) = AttemptOwner(folder);
            int nonceStart = owner.Length + separator.Length;
            return attemptLeaf.Length == nonceStart + AttemptNonceLength + AttemptSuffix.Length &&
                attemptLeaf.StartsWith(owner, StringComparison.OrdinalIgnoreCase) &&
                attemptLeaf.AsSpan(owner.Length, separator.Length).SequenceEqual(separator.AsSpan()) &&
                Guid.TryParseExact(attemptLeaf.AsSpan(nonceStart, AttemptNonceLength), "N", out _) &&
                attemptLeaf.EndsWith(AttemptSuffix, StringComparison.OrdinalIgnoreCase);
        }

        private static void RequireAttemptFor(string folder, string attemptLeaf)
        {
            if (!IsAttemptFor(folder, attemptLeaf)) throw new InvalidDataException("The downloaded copy is not one this attempt staged.");
        }

        private static string FilePath { get { return Path.Combine(AppPaths.DataRoot, "pending-module-updates.txt"); } }

        /// <summary>Staging root: beside the modules folder, never inside it (the loader scans subdirectories).</summary>
        internal static string DefaultStagingRoot
        {
            get { return Path.Combine(AppContext.BaseDirectory, "module-staging"); }
        }

        /// <summary>
        /// An empty directory to unpack a verified module payload into, replacing any earlier abandoned
        /// staging for the same id. Throws if it cannot be created: staging nothing and then marking the id
        /// would turn the next launch into a no-op the user reads as a silent failure.
        ///
        /// The staging root is always the caller's (N-audit-1201-F-C10): a one-argument overload that defaulted to
        /// <see cref="DefaultStagingRoot"/> had no caller, and a new one, a self-test above all, could have picked it and
        /// staged under the real install's staging folder rather than the root it was given.
        ///
        /// NOT THE PANE'S DOOR (N-audit-1201-F-C04): it empties the one shared "&lt;id&gt;.staged", which is how two attempts at
        /// the same folder erased each other's payload. The Modules pane unpacks into <see cref="PrepareAttemptDirectory"/>
        /// and hands the result over with <see cref="PublishStaged(string, string, string)"/>; this stays for the self-tests'
        /// fixtures, which stage a payload by hand.
        /// </summary>
        internal static string PrepareStagingDirectory(string moduleId, string stagingRoot)
        {
            string staged = StagedDirectory(moduleId, stagingRoot);
            using (var directories = new ModuleUpdateDirectories())
            {
                if (directories.Present(staged, createParents: true)) Directory.Delete(staged, true);
                Directory.CreateDirectory(staged);
                if (!directories.Present(staged)) throw new IOException("The staging directory could not be verified.");
            }
            return staged;
        }

        /// <summary>
        /// AN EMPTY FOLDER OF ITS OWN for one install, update or reinstall attempt to unpack into (N-audit-1201-F-C04):
        /// "&lt;folder&gt;.&lt;32 hex&gt;.attempt" under <paramref name="stagingRoot"/>, new for every call. For a folder of 215 to
        /// 246 UTF-16 units, "&lt;folder digest&gt;.L&lt;32 hex&gt;.attempt" keeps the component short. Every attempt used to
        /// unpack into the one "&lt;folder&gt;.staged", emptied first by PrepareStagingDirectory, so a second attempt at the same
        /// folder (a row drawn again mid-download, a stale row in another copy of the app, a marker that could not be read
        /// making the row offer Update again) deleted the payload the first had marked, and either one's failure cleanup
        /// deleted the other's. An attempt owns only this folder, and its cleanup deletes only this folder; the payload
        /// becomes "&lt;folder&gt;.staged" only under the marker's lease (<see cref="PublishStaged(string, string, string)"/>), or the
        /// install folder itself for a new module. The launch sweep takes one left by a process that died, once it is older
        /// than <see cref="AbandonedStagingAge"/>.
        /// </summary>
        internal static string PrepareAttemptDirectory(string folder, string stagingRoot)
        {
            RequireUpdateFolder(folder);
            var (owner, separator) = AttemptOwner(folder);
            string attempt = ModuleUpdateDirectories.Child(stagingRoot, owner, separator + Guid.NewGuid().ToString("N") + AttemptSuffix);
            RequireAttemptFor(folder, Path.GetFileName(attempt));
            using (var directories = new ModuleUpdateDirectories())
            {
                if (directories.Present(attempt, createParents: true)) throw new IOException("A staging folder for this attempt already exists.");
                Directory.CreateDirectory(attempt);
                if (!directories.Present(attempt)) throw new IOException("The staging directory could not be verified.");
            }
            return attempt;
        }

        /// <summary>The shipped publication of an attempt's payload (N-audit-1201-F-C04): the real markers and staging root,
        /// conditional on the uninstall the press reviewed (<paramref name="reviewedRemoval"/>, PendingModuleRemovals.RevisionOf
        /// at the press; round 3): a pending removal of the folder is cancelled (F352) only when it is that one, and an uninstall
        /// confirmed since refuses the publication. See <see cref="PendingModuleRemovals.PublishUnlessRemovedSince"/>.</summary>
        internal static void PublishStaged(string folder, string attempt, string reviewedRemoval)
        {
            Action pause = delegate { Thread.Sleep(MarkerReReadDelayMilliseconds); };
            PublishStaged(folder, attempt, reviewedRemoval, DefaultStagingRoot, FilePath, PendingModuleRemovals.FilePath, pause);
        }

        /// <summary>The shipped publication above with every path the caller's: --module-host-selftest's and the WPF probe's.</summary>
        internal static void PublishStaged(string folder, string attempt, string reviewedRemoval, string stagingRoot, string markerPath,
            string removalMarkerPath, Action beforeReRead)
        {
            RequireUpdateFolder(folder);
            PendingModuleRemovals.PublishUnlessRemovedSince(folder, reviewedRemoval, removalMarkerPath, beforeReRead,
                delegate { PublishStaged(folder, attempt, stagingRoot, markerPath, beforeReRead); });
        }

        internal static void PublishStaged(string folder, string attempt, string stagingRoot, string markerPath, Action beforeReRead)
        {
            PublishStaged(folder, attempt, stagingRoot, markerPath, beforeReRead, null);
        }

        /// <summary>
        /// Hand <paramref name="attempt"/>'s payload to the next launch as the update of <paramref name="folder"/>, as ONE
        /// step under the update marker's lease (N-audit-1201-F-C04), so two attempts at the same folder, in this copy of the
        /// app or another, publish one after the other and never into each other. Under the lease: the marker is read first
        /// (an unreadable one THROWS before anything is touched, as MarkForUpdate's does, so a payload already staged is never
        /// replaced over a list that cannot be read); then the attempt becomes "&lt;folder&gt;.staged", and the folder is added
        /// to the marker when it is not named there yet.
        ///
        /// THE LAST ACCEPTED UPDATE SURVIVES A FAILED PUBLICATION (round 3, the review's sixth point). The payload this one
        /// supersedes was deleted BEFORE the move, so a move that failed, or a process that ended in between, left a marker
        /// naming a folder with nothing staged, and the next start skipped an update the user had accepted; and the marker
        /// was written in place, so a write that failed part-way could leave a shortened list. Now the earlier payload is set
        /// aside at <see cref="SupersededDirectory"/> and deleted only once its replacement and the
        /// marker are both committed; a failed move or marker write puts it back. One that a process ending part-way left is
        /// settled by the folder's next publication, or by the launch's swap while the folder is still marked
        /// (<see cref="RecoverSuperseded"/>: put back when nothing is staged, deleted when a payload is); one whose folder is
        /// no longer marked is swept at launch once a payload is staged in its place or it is an hour old (SweepStrands).
        /// The marker is replaced whole: written new beside it, then swapped
        /// over it (<see cref="ReplaceMarker"/>), so a failed write leaves the earlier list as it was. A failure hands the
        /// attempt's payload back to its own folder, for the caller's cleanup, and throws. <paramref name="faultForSelfTest"/>:
        /// --module-host-selftest's way to fail "publish-move" or "publish-marker"; null in the app.
        /// </summary>
        internal static void PublishStaged(string folder, string attempt, string stagingRoot, string markerPath, Action beforeReRead,
            Func<string, Exception> faultForSelfTest)
        {
            RequireUpdateFolder(folder);
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingRoot));
            string attemptName = Path.GetFileName(attempt ?? "");
            RequireAttemptFor(folder, attemptName);
            ModuleUpdateDirectories.RequireDirectChild(root, Path.GetFullPath(attempt), attemptName);
            using (WriterLease(markerPath))
            {
                List<string> known = ReadIdsReReading(markerPath, beforeReRead);
                if (known == null)
                    throw new IOException("The list of updates waiting for the next start could not be read, so it was left " +
                        "as it was, and so was any update already staged. Try the update again in a moment.");
                string staged = StagedDirectory(folder, stagingRoot);
                string superseded = SupersededDirectory(folder, stagingRoot);
                bool setAside = false;
                using (var directories = new ModuleUpdateDirectories())
                {
                    if (!directories.Present(attempt)) throw new DirectoryNotFoundException("The downloaded copy is no longer there.");
                    // An earlier publication that ended part-way is settled first: its committed payload is the one in place.
                    RecoverSuperseded(directories, folder, staged, superseded, null);
                    if (directories.Present(staged))
                    {
                        directories.Move(staged, superseded);   // the payload this one supersedes, kept until the commit
                        setAside = true;
                    }
                    try
                    {
                        Fault(faultForSelfTest, "publish-move");
                        directories.Move(attempt, staged);
                    }
                    catch
                    {
                        if (setAside) try { directories.Move(superseded, staged); } catch { }
                        throw;
                    }
                }
                if (!known.Exists(id => string.Equals(id, folder, StringComparison.OrdinalIgnoreCase)))
                {
                    known.Add(folder);
                    try { ReplaceMarker(markerPath, known, faultForSelfTest); }
                    catch
                    {
                        try
                        {
                            using (var directories = new ModuleUpdateDirectories())
                            {
                                directories.Move(staged, attempt);
                                if (setAside) directories.Move(superseded, staged);
                            }
                        }
                        catch { }
                        throw;
                    }
                }
                // Committed: the replacement is staged and the marker names it. The earlier payload is housekeeping now; one
                // that will not go is put aside for the next publication or start to settle (RecoverSuperseded).
                if (setAside)
                {
                    try { using (var directories = new ModuleUpdateDirectories()) directories.DeleteIfPresent(superseded); }
                    catch { }
                }
            }
        }

        // Keep the shipped spelling wherever it can exist, including the 244-unit boundary.
        private static string SetAsideSuffix(string folder) =>
            folder.Length + SupersededSuffix.Length <= ModuleUpdateDirectories.MaximumNameLength ? SupersededSuffix : PriorSuffix;

        internal static bool IsSelectedSetAside(string owner, string suffix)
        {
            return ModuleUpdateDirectories.IsValidName(owner) && owner.Length <= MaximumUpdateFolderLength &&
                string.Equals(SetAsideSuffix(owner), suffix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Where a publication keeps its predecessor: &lt;folder&gt;.superseded through 244 UTF-16 units,
        /// &lt;folder&gt;.prior at 245 and 246.</summary>
        internal static string SupersededDirectory(string moduleId, string stagingRoot)
        {
            RequireUpdateFolder(moduleId);
            return ModuleUpdateDirectories.Child(stagingRoot, moduleId, SetAsideSuffix(moduleId));
        }

        /// <summary>
        /// Settle a publication that ended part-way (round 3): with nothing staged, the set-aside payload is the last one
        /// committed, and goes back to "&lt;folder&gt;.staged"; with a payload staged, that one was committed, and the set-aside
        /// copy goes. Under the update marker's lease, from a publication or the launch. True when something was put back.
        /// </summary>
        private static bool RecoverSuperseded(ModuleUpdateDirectories directories, string folder, string staged, string superseded, Action<string> log)
        {
            if (!directories.Present(superseded)) return false;
            if (directories.Present(staged))
            {
                directories.DeleteIfPresent(superseded);
                return false;
            }
            directories.Move(superseded, staged);
            log?.Invoke("put back the update staged for '" + folder + "' that a later download did not finish replacing");
            return true;
        }

        /// <summary>
        /// The update marker REPLACED WHOLE (round 3, the review's sixth point): the list is written to a new file beside the
        /// marker, flushed, then swapped over it (ModuleKit's AtomicFile, the same write-new-then-replace every settings file
        /// takes). A write that fails, part-way included, leaves the marker as it was. <paramref name="fault"/>'s "publish-marker"
        /// fires with the new file opened, and so emptied: the self-test's failure part-way through a write.
        /// </summary>
        private static void ReplaceMarker(string markerPath, List<string> lines, Func<string, Exception> fault)
        {
            ReplaceMarker(markerPath, lines, fault, "publish-marker");
        }

        /// <summary>As above, with the fault step named: "requeue-marker" for the launch's rewrite of the ids it could not
        /// apply (N-modules-update-requeue-inplace-01).</summary>
        private static void ReplaceMarker(string markerPath, List<string> lines, Func<string, Exception> fault, string step)
        {
            string fresh = markerPath + "." + Guid.NewGuid().ToString("N") + ".new";
            try
            {
                WriteMarkerLines(fresh, lines, fault, step);
                if (File.Exists(markerPath))
                    DesktopAICompanion.ModuleKit.AtomicFile.ReplaceExisting(fresh, markerPath, null, CancellationToken.None);
                else File.Move(fresh, markerPath);
            }
            finally
            {
                try { File.Delete(fresh); } catch { }
            }
        }

        private static void WriteMarkerLines(string path, List<string> lines, Func<string, Exception> fault)
        {
            WriteMarkerLines(path, lines, fault, "publish-marker");
        }

        private static void WriteMarkerLines(string path, List<string> lines, Func<string, Exception> fault, string step)
        {
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                Fault(fault, step);
                foreach (string line in lines) writer.WriteLine(line);
                writer.Flush();
                stream.Flush(true);
            }
        }

        /// <summary>ReadIds, read again up to <see cref="MarkerReReads"/> times while it answers null, <paramref name="beforeReRead"/>
        /// before each: MarkForUpdate's read and the publication's (N-audit-1201-F-C04), one loop for both.</summary>
        private static List<string> ReadIdsReReading(string markerPath, Action beforeReRead)
        {
            List<string> known = ReadIds(markerPath);
            for (int reRead = 0; known == null && reRead < MarkerReReads; reRead++)
            {
                if (beforeReRead != null) beforeReRead();
                known = ReadIds(markerPath);
            }
            return known;
        }

        internal static void MarkForUpdate(string moduleId)
        {
            MarkForUpdate(moduleId, FilePath);
            // A pending removal of the same id is forgotten (F352): removals run first on the next launch and
            // would delete the module this update is about to replace, after which the staged copy would be
            // "discarded" as belonging to nothing.
            PendingModuleRemovals.Unmark(moduleId);
        }

        /// <summary>Marker path is explicit for the self-test: <see cref="AppPaths.DataRoot"/> is resolved once
        /// per process at static init, so a test cannot redirect it by setting the override variable late.
        /// THROWS when the marker cannot be written (RA-296): the write sat in an empty catch, so the pane said
        /// "ready to apply" and restarted over a marker that did not exist, and the staged payload was swept
        /// an hour later as abandoned. The pane's catch reports it and discards the staging folder.</summary>
        internal static void MarkForUpdate(string moduleId, string markerPath)
        {
            MarkForUpdate(moduleId, markerPath, delegate { Thread.Sleep(MarkerReReadDelayMilliseconds); });
        }

        /// <summary>How many times <see cref="MarkForUpdate(string, string)"/> reads a marker again after a read
        /// that failed, and how long it waits before each: three re-reads over about 150 ms.</summary>
        internal const int MarkerReReads = 3;
        internal const int MarkerReReadDelayMilliseconds = 50;

        /// <summary>
        /// FAIL CLOSED on a marker that exists and cannot be read (N-modules-update-all-03). ReadIds answers null
        /// for one, and this used to take that as "nothing marked" and overwrite the file with the one new id, so
        /// a transient hold between two of Update all's back-to-back writes (an antivirus or indexer scanning the
        /// file just written) dropped every id marked before it, and their payloads were swept an hour later as
        /// abandoned. The read the write side was missing is RA-297's third state, which ProcessPending already
        /// honours. A hold that short usually ends within a few tens of milliseconds, so the read is tried again
        /// up to <see cref="MarkerReReads"/> times, <paramref name="beforeReRead"/> running before each (a sleep
        /// here; the self-test passes a hook that counts the re-reads or releases its own hold). Still unreadable
        /// after that, it THROWS and leaves the file as it was: the pane's catch says this module could not be
        /// updated and discards its staging folder, and the ids already marked go at the next start. Refused
        /// alternative: write the one id anyway, which is the defect; or wait longer, which holds the UI thread
        /// the pane calls this on.
        /// </summary>
        internal static void MarkForUpdate(string moduleId, string markerPath, Action beforeReRead)
        {
            if (string.IsNullOrWhiteSpace(moduleId)) return;
            using (WriterLease(markerPath)) MarkForUpdateLocked(moduleId, markerPath, beforeReRead);
        }

        /// <summary>
        /// The lease a writer of the update marker holds, a mark or a publication (N-audit-1201-F-C04): the marker's writers and
        /// its launch consumer take turns, across instances (marathon 2026-12-01, F-A33). No lease, no write (F-A57 rework, the
        /// lead's ruling): a lease another copy holds and one that cannot be had at all each refuse with their own message, and
        /// nothing is written without it.
        /// </summary>
        private static IDisposable WriterLease(string markerPath)
        {
            MarkerLeaseCause cause;
            string reason;
            IDisposable held = MarkerLock(markerPath, out cause, out reason);
            if (held == null && cause == MarkerLeaseCause.Contended)
                throw new IOException("Another copy of the app is working on the list of updates waiting for the next " +
                    "start, so this one was not queued. Try the update again in a moment.");
            if (held == null)
                throw new IOException("The list of updates waiting for the next start could not be locked (" + reason +
                    "), so this one was not queued.");
            return held;
        }

        /// <summary>
        /// The update marker's cross-instance lock (marathon 2026-12-01, F-A33): held by every write of the marker and by
        /// the launch consumer from its snapshot to its final rewrite. Without it, a sibling instance that queued an update
        /// while the consumer was swapping (another module, or the same module again once its first swap had landed) saw
        /// its line erased when the consumer rewrote or deleted the marker from its old snapshot: the next launch applied
        /// nothing and the payload was stranded. Codex A's alpha-twice case: an id-only reconciliation cannot tell the second
        /// alpha request from the first, so the writes are serialized instead. Null when it could not be had in time, with
        /// <paramref name="cause"/> and <paramref name="reason"/> saying why (F-A57 rework).
        /// </summary>
        internal static IDisposable MarkerLock(string markerPath, out MarkerLeaseCause cause, out string reason)
        {
            return MarkerLease.TryAcquire("ModuleUpdateMarker", markerPath, MarkerLockTimeoutMilliseconds, out cause, out reason);
        }

        internal const int MarkerLockTimeoutMilliseconds = 10000;

        /// <summary>The consumer's one line for a marker this account cannot read: nothing is swapped or swept.</summary>
        internal const string UnreadableMarkerLine = "the update marker could not be read; nothing is swapped or swept this launch";

        /// <summary>
        /// Whether a pending-module marker can be read, asked before its lease is taken (F-A57 rework, Codex A). The probe opens
        /// it for reading while sharing read, write and delete, and closes it at once, so neither it nor a writer that holds the
        /// lease refuses the other. ReadIds' ReadAllLines shares reading only: called outside the lease it denied a leased
        /// writer's WriteAllLines or Delete, and it called a marker the writer held open unreadable. A missing file or folder is
        /// readable (nothing is pending), as ReadIds treats it. Shared by the update and removal consumers; the queue itself is
        /// read again under the lease.
        /// </summary>
        internal static bool MarkerReadable(string markerPath)
        {
            try
            {
                using (FileStream probe = OpenMarkerProbe(markerPath))
                    if (probe != null) probe.ReadByte();
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>The readability probe's handle, or null when the marker or its folder is missing. Separate so the self-test
        /// can hold it open across a leased writer's write and delete.</summary>
        internal static FileStream OpenMarkerProbe(string markerPath)
        {
            try
            {
                return new FileStream(markerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        /// <summary>
        /// A marker's lines for a query made OUTSIDE the lease (the Modules pane's IsStaged and IsMarked; F-A57, Codex A's
        /// sharing finding): read through the readability probe's open, which shares read, write and delete, so a query never
        /// refuses a leased writer's WriteAllLines or Delete, and a marker a leased writer holds open still reads. An empty
        /// list for no marker (a missing file or folder), NULL for one that exists and cannot be read, as ReadIds answers.
        /// <paramref name="whileOpen"/> runs with the handle still open, after the read: the self-test's seam, null otherwise.
        /// </summary>
        internal static List<string> ReadMarkerShared(string markerPath, Action whileOpen)
        {
            FileStream shared;
            try { shared = OpenMarkerProbe(markerPath); }
            catch (Exception) { return null; }
            using (shared)
            {
                var lines = new List<string>();
                if (shared != null)
                {
                    try
                    {
                        using (var reader = new StreamReader(shared, Encoding.UTF8, true, 1024, true))
                        {
                            string line;
                            while ((line = reader.ReadLine()) != null) lines.Add(line);
                        }
                    }
                    catch (Exception) { return null; }
                }
                if (whileOpen != null) whileOpen();
                return lines;
            }
        }

        private static void MarkForUpdateLocked(string moduleId, string markerPath, Action beforeReRead)
        {
            if (string.IsNullOrWhiteSpace(moduleId)) return;
            ModuleUpdateDirectories.RequireName(moduleId);
            List<string> known = ReadIdsReReading(markerPath, beforeReRead);
            if (known == null)
                throw new IOException("The list of updates waiting for the next start could not be read, so it was left " +
                    "as it was. Try the update again in a moment.");
            if (!known.Exists(id => string.Equals(id, moduleId, StringComparison.OrdinalIgnoreCase))) known.Add(moduleId);
            File.WriteAllLines(markerPath, known, new UTF8Encoding(false));
        }

        /// <summary>Whether an update of <paramref name="moduleId"/> is staged for the next launch: the marker
        /// names it AND its payload is in the staging folder, since a marked id with no payload applies nothing
        /// (ProcessPending skips it). The Modules pane reads this so a staged update is shown as staged instead
        /// of being offered, and downloaded, again. An unreadable marker answers false: the pane then offers
        /// the update again, and that attempt unpacks into a folder of its own and is refused at its publication, which
        /// reads the same marker under the lease before it touches the staged payload (N-audit-1201-F-C04), so the payload
        /// already staged is never replaced or deleted by it.</summary>
        internal static bool IsStaged(string moduleId)
        {
            return IsStaged(moduleId, FilePath, DefaultStagingRoot);
        }

        internal static bool IsStaged(string moduleId, string markerPath, string stagingRoot)
        {
            return IsStaged(moduleId, markerPath, stagingRoot, null);
        }

        /// <summary>IsStaged with the self-test's seam: <paramref name="whileOpen"/> runs while the marker's shared handle
        /// is open. A query outside the lease, so it reads through <see cref="ReadMarkerShared"/>, never ReadIds' read that
        /// shares reading only and refused a leased writer (F-A57, Codex A).</summary>
        internal static bool IsStaged(string moduleId, string markerPath, string stagingRoot, Action whileOpen)
        {
            if (!ModuleUpdateDirectories.IsValidName(moduleId)) return false;
            List<string> ids = ReadMarkerShared(markerPath, whileOpen);
            if (ids == null) return false;
            bool marked = false;
            foreach (string id in ids)
                if (string.Equals(id, moduleId, StringComparison.OrdinalIgnoreCase)) { marked = true; break; }
            if (!marked) return false;
            try
            {
                using (var directories = new ModuleUpdateDirectories())
                {
                    string path = StagedDirectory(moduleId, stagingRoot);
                    return directories.Present(path) && HasAnyFile(path);
                }
            }
            catch { return false; }
        }

        /// <summary>Swap every staged module into its install folder, then clear the marker. Call BEFORE
        /// <c>ModuleHost.LoadFrom</c> on every launch, and AFTER <see cref="PendingModuleRemovals"/> so an
        /// uninstall that raced an update wins instead of resurrecting the module. A no-op when nothing is
        /// pending.</summary>
        internal static void ProcessPending(string modulesRoot, Action<string> log)
        {
            ProcessPending(modulesRoot, DefaultStagingRoot, FilePath, log, null);
        }

        /// <summary>As above, with <paramref name="reportFailure"/> told (folder, message) for every update this start did not
        /// apply (N-audit-1201-F-V02), as removals tell theirs: a swap that failed and stays staged for the next start, and a
        /// payload refused for holding no module DLL (F-C03). The Modules pane shows the message on the row in place of
        /// "applies at the next restart", which it said on every launch while the reason went to the log only.</summary>
        internal static void ProcessPending(string modulesRoot, Action<string> log, Action<string, string> reportFailure)
        {
            ProcessPending(modulesRoot, DefaultStagingRoot, FilePath, log, reportFailure);
        }

        /// <summary>How old an UNMARKED staging folder must be before the sweep takes it: an unpack that
        /// died with its process is hours old by the next launch, while one a sibling process is writing
        /// right now is seconds old. The same rule SelfTestScratch applies to its roots.</summary>
        internal static readonly TimeSpan AbandonedStagingAge = TimeSpan.FromHours(1);

        internal static void ProcessPending(
            string modulesRoot,
            string stagingRoot,
            string markerPath,
            Action<string> log)
        {
            ProcessPending(modulesRoot, stagingRoot, markerPath, log, null);
        }

        internal static void ProcessPending(
            string modulesRoot,
            string stagingRoot,
            string markerPath,
            Action<string> log,
            Action<string, string> reportFailure)
        {
            ProcessPending(modulesRoot, stagingRoot, markerPath, log, reportFailure, null);
        }

        /// <summary>As above, with <paramref name="faultForSelfTest"/>: --module-host-selftest's way to fail one step of a swap
        /// ("recover", "swap-in", "restore", "delete-backup") or observe the locked read and cleanup boundary.
        /// The app supplies no fault.</summary>
        internal static void ProcessPending(
            string modulesRoot,
            string stagingRoot,
            string markerPath,
            Action<string> log,
            Action<string, string> reportFailure,
            Func<string, Exception> faultForSelfTest)
        {
            ProcessPending(modulesRoot, stagingRoot, markerPath, log, reportFailure, faultForSelfTest, null);
        }

        // A fixed alternate operand lets the self-test observe an unreadable directory after successfully
        // preflighting and leasing its populated queue. Its result can never authorize a write or cleanup.
        internal static void ProcessPending(
            string modulesRoot, string stagingRoot, string markerPath, Action<string> log,
            Action<string, string> reportFailure, Func<string, Exception> faultForSelfTest, string readOperandForSelfTest)
        {
            // Under the marker's lock from the snapshot to the final rewrite (F-A33), so a sibling's update queued meanwhile
            // waits and lands after the rewrite, for the next launch, instead of being erased by it.
            // A marker this account cannot read first, through the sharing probe (F-A57 rework): its single "could not be read"
            // line, and nothing else is tried, the lease included. The queue itself is read again under the lease.
            if (!MarkerReadable(markerPath))
            {
                if (log != null) log(UnreadableMarkerLine);
                return;
            }
            // No lease, no swap or sweep (the lead's ruling): the cause comes from the acquisition itself.
            MarkerLeaseCause cause;
            string reason;
            IDisposable held = MarkerLock(markerPath, out cause, out reason);
            if (held == null && cause == MarkerLeaseCause.Contended)
            {
                if (log != null) log("another copy of the app holds the update marker; nothing is swapped or swept this launch");
                return;
            }
            if (held == null)
            {
                if (log != null) log("the update marker's lock could not be taken (" + reason + "); nothing is swapped or swept this launch");
                return;
            }
            if (readOperandForSelfTest != null)
            {
                using (held) ProcessPendingLocked(modulesRoot, stagingRoot, markerPath, log, reportFailure, faultForSelfTest, readOperandForSelfTest);
                return;
            }
            using (held) ProcessPendingLocked(modulesRoot, stagingRoot, markerPath, log, reportFailure, faultForSelfTest);
        }

        private static void ProcessPendingLocked(
            string modulesRoot,
            string stagingRoot,
            string markerPath,
            Action<string> log,
            Action<string, string> reportFailure,
            Func<string, Exception> faultForSelfTest, string readOperandForSelfTest = null)
        {
            Fault(faultForSelfTest, "read-marker");
            List<string> ids = ReadIds(readOperandForSelfTest ?? markerPath);
            if (ids == null)
            {
                // An UNREADABLE marker is not an empty one (RA-297). ReadIds answered an empty list for both,
                // so a launch on which the marker read threw (an antivirus hold, a transient share violation)
                // walked on into SweepStrands with nothing marked and swept a marked payload whose swap had
                // been retrying for over an hour as abandoned. Nothing is swapped or swept on such a launch;
                // the marker and the payload are both still there for the next one.
                if (log != null) log("the update marker could not be read; nothing is swapped or swept this launch");
                return;
            }
            if (readOperandForSelfTest != null && ids.Count != 0)
                throw new InvalidOperationException("An observation operand cannot supply pending updates.");
            // Ids whose swap failed. Their staged payload and their marker line both survive, so the next
            // launch tries again instead of the user losing a verified download to a transient lock.
            var unfinished = new List<string>();
            foreach (string id in ids)
            {
                try
                {
                    // A folder of 247 or 248 units marked before the length limit (5e2122f5) can never form its ".replaced"
                    // backup, so its swap is never tried: it stays marked, both copies kept, and says why and what to do
                    // (N-modules-legacy-oversize-staged-update-01, hostfu-1209). The hold catches its own failures.
                    if (IsLegacyOversizeUpdate(id))
                    {
                        if (HoldLegacyOversizeUpdate(modulesRoot, stagingRoot, id, log, reportFailure, faultForSelfTest)) unfinished.Add(id);
                        continue;
                    }
                    using (var directories = new ModuleUpdateDirectories())
                        ApplyUpdate(directories, modulesRoot, stagingRoot, id, log, reportFailure, faultForSelfTest);
                }
                catch (Exception ex)
                {
                    unfinished.Add(id);
                    if (log != null)
                        log("could not update '" + id + "': " + ex.Message +
                            " -- keeping the staged copy so the next launch can retry");
                    // Said on the row too (N-audit-1201-F-V02), as the state it left: the installed copy still in place, or
                    // the module's folder gone with its previous copy waiting to be put back.
                    Report(reportFailure, id, FailedSwapNotice(modulesRoot, stagingRoot, id, ex));
                }
            }
            if (ids.Count > 0)
            {
                if (unfinished.Count > 0)
                {
                    // Rewrite rather than delete: the ids that DID swap must not be retried. Logged, not
                    // silent, when it fails: this runs at launch with nobody to tell, and the old marker's
                    // swapped ids are retried next launch against payloads that are already gone (skipped).
                    // REPLACED WHOLE (N-modules-update-requeue-inplace-01), as publication's write is: written in place, a write
                    // cut off after its truncating open left an empty or short marker, which the next launch read as the whole
                    // queue, so a failed id lost its retry and its payload was swept once an hour old. Now a failure leaves the
                    // marker as it was, swapped ids included, and those are skipped harmlessly at the next launch.
                    try { ReplaceMarker(markerPath, unfinished, faultForSelfTest, "requeue-marker"); }
                    catch (Exception ex) { if (log != null) log("could not rewrite the update marker: " + ex.Message); }
                }
                else
                {
                    try { File.Delete(markerPath); }
                    catch (Exception ex) { if (log != null) log("could not delete the update marker: " + ex.Message); }
                }
            }
            // A malformed record cannot identify which payload must survive. Other valid updates
            // have already run. Defer abandoned-folder cleanup until the saved name is corrected.
            if (unfinished.Exists(id => !ModuleUpdateDirectories.IsValidName(id))) return;
            Fault(faultForSelfTest, "before-sweep");
            if (readOperandForSelfTest != null) return;
            SweepStrands(modulesRoot, stagingRoot, unfinished, log);
            try
            {
                using (var directories = new ModuleUpdateDirectories())
                {
                    string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingRoot));
                    if (directories.Present(root) && Directory.GetFileSystemEntries(root).Length == 0)
                        Directory.Delete(root, false);
                }
            }
            catch { }
        }

        private static void ApplyUpdate(ModuleUpdateDirectories directories, string modulesRoot, string stagingRoot, string id, Action<string> log,
            Action<string, string> reportFailure, Func<string, Exception> fault)
        {
            string install = ModuleUpdateDirectories.Child(modulesRoot, id, "");
            string staged = StagedDirectory(id, stagingRoot);
            string replaced = ReplacedDirectory(id, stagingRoot);
            // A publication that ended part-way left the accepted payload set aside (round 3): it is put back first.
            string superseded = SupersededDirectory(id, stagingRoot);
            RecoverSuperseded(directories, id, staged, superseded, log);
            bool hasStaged = directories.Present(staged);
            bool hasBackup = directories.Present(replaced);
            bool installed = directories.Present(install);
            if (!hasStaged)
            {
                log?.Invoke("update for '" + id + "' had no staged payload; skipped");
                return;
            }
            if (!installed && hasBackup)
            {
                try
                {
                    Fault(fault, "recover");
                    directories.Move(replaced, install);
                    installed = true;
                    log?.Invoke("recovered module '" + id + "' from an interrupted update");
                }
                catch (Exception ex)
                {
                    throw new IOException("could not recover module '" + id + "' from an interrupted update: " + ex.Message, ex);
                }
            }
            if (!installed)
            {
                directories.DeleteIfPresent(staged);
                log?.Invoke("module '" + id + "' is no longer installed; discarded its update");
                return;
            }
            // AN EMPTY PAYLOAD IS SAID ON THE ROW (N-modules-empty-stage-notice-01), as the sibling with no module DLL below is:
            // the reporter is told every update this start did not apply, and an empty or directory-only download, or a stage
            // a cleaner emptied, used to go with a log line only, so the row offered "Update to vN" again with no reason.
            if (!HasAnyFile(staged))
            {
                directories.DeleteIfPresent(staged);
                log?.Invoke("staged update for '" + id + "' was empty; kept the installed copy");
                Report(reportFailure, id, "The update downloaded for " + id + " held no files when this start went to apply it, so it could not be used: it was discarded and the installed copy kept. Update it again from the catalog.");
                return;
            }
            // THE PAYLOAD MUST HOLD A MODULE THE LOADER WOULD FIND (N-audit-1201-F-C03), asked as the loader will ask it once
            // the folder is named after the id. "Holds a file" was the only test, and the swap deletes the copy it replaces as
            // soon as the new one is in place, so a payload with no module DLL (a hand-made modules-dist commit, a -SkipBuild
            // publish over a partial build folder) left a module that could not load and nothing to roll back to. Such a
            // payload is discarded and the installed copy kept, as an empty one is, and the row says so.
            if (ModuleHost.FindModuleDll(staged, id) == null)
            {
                directories.DeleteIfPresent(staged);   // refused whole, as an empty payload is above
                log?.Invoke("staged update for '" + id + "' holds no module DLL; kept the installed copy");
                Report(reportFailure, id, "The update downloaded for " + id + " holds no module the app could load, so it was " +
                    "discarded and the installed copy kept. Download it again; if the same happens, its published build is broken.");
                return;
            }
            directories.DeleteIfPresent(replaced);
            directories.Move(install, replaced);
            try
            {
                Fault(fault, "swap-in");
                directories.Move(staged, install);
            }
            catch
            {
                // The installed copy goes back. When that fails too, the module's folder is missing this start: the caller's
                // notice reads the folders as they are left (FailedSwapNotice), and the next start puts the copy back first.
                try
                {
                    if (!directories.Present(install))
                    {
                        Fault(fault, "restore");
                        directories.Move(replaced, install);
                    }
                }
                catch (Exception restoreError) { log?.Invoke("could not put the installed copy of '" + id + "' back: " + restoreError.Message); }
                throw;
            }
            // THE UPDATE IS IN PLACE FROM HERE (N-audit-1201-F-V02). The previous copy's delete is housekeeping: it used to
            // throw into the caller's catch, which kept the id marked and said the update "could not be applied" and "stays
            // staged", while the staged folder had already become the install. A copy that will not go now is logged and
            // left to the sweep (it takes a .replaced whose install folder is back, this start and every later one), and
            // nothing is said on the row, which shows the new version.
            try
            {
                Fault(fault, "delete-backup");
                directories.DeleteIfPresent(replaced);
            }
            catch (Exception cleanupError)
            {
                log?.Invoke("updated module '" + id + "'; its previous copy could not be removed (" + cleanupError.Message +
                    ") and is left to the staging sweep");
                return;
            }
            log?.Invoke("updated module '" + id + "'");
        }

        /// <summary>A marked folder too long for an update (over <see cref="MaximumUpdateFolderLength"/>) whose ".staged" sibling
        /// still fits a name: 247 or 248 UTF-16 units. Only an install from before the length limit (5e2122f5) can have staged
        /// one; a new publication of such a folder is refused (<see cref="RequireUpdateFolder"/>).</summary>
        internal static bool IsLegacyOversizeUpdate(string folder) =>
            ModuleUpdateDirectories.IsValidName(folder) && folder.Length > MaximumUpdateFolderLength &&
            folder.Length + StagedSuffix.Length <= ModuleUpdateDirectories.MaximumNameLength;

        /// <summary>
        /// The launch's answer for <see cref="IsLegacyOversizeUpdate"/> (N-modules-legacy-oversize-staged-update-01, hostfu-1209).
        /// The swap needs "&lt;folder&gt;.replaced", which cannot exist at this length, so it used to fail at every start with a
        /// generic notice and the same retry queued again. Now nothing is moved. With both the installed copy and the staged
        /// payload seen, the folder stays marked (true), both are kept as they are, and the row is told why and how to recover
        /// (<see cref="LegacyOversizeNotice"/>); that holds at every start until the folder is renamed. With nothing staged, it
        /// leaves the marker; with the install folder gone (renamed, or removed), the staged payload is discarded and it leaves
        /// the marker, as ApplyUpdate does for a module that is no longer installed. A look that fails, or a discard that fails,
        /// keeps the mark and says what failed (<see cref="LegacyOversizeFailureNotice"/>), never that the installed copy is
        /// unchanged or to rename a folder the app did not see (Codex K's review of 38858375). <paramref name="fault"/>: the
        /// self-test's fault at "legacy-inspect"; the app supplies none.
        /// </summary>
        private static bool HoldLegacyOversizeUpdate(string modulesRoot, string stagingRoot, string id, Action<string> log,
            Action<string, string> reportFailure, Func<string, Exception> fault)
        {
            try
            {
                Fault(fault, "legacy-inspect");
                using (var directories = new ModuleUpdateDirectories())
                {
                    string staged = StagedDirectory(id, stagingRoot);
                    if (!directories.Present(staged))
                    {
                        log?.Invoke("update for '" + id + "' had no staged payload; skipped");
                        return false;
                    }
                    if (!directories.Present(ModuleUpdateDirectories.Child(modulesRoot, id, "")))
                    {
                        try { directories.DeleteIfPresent(staged); }
                        catch (Exception ex)
                        {
                            log?.Invoke("module '" + id + "' is no longer installed and its staged update could not be removed: " + ex.Message +
                                "; it stays marked");
                            Report(reportFailure, id, LegacyOversizeFailureNotice(id, LegacyOrphanNotRemoved, ex.Message));
                            return true;
                        }
                        log?.Invoke("module '" + id + "' is no longer installed; discarded its update");
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                log?.Invoke("could not look at the update staged for '" + id + "': " + ex.Message + "; nothing moved, it stays marked");
                Report(reportFailure, id, LegacyOversizeFailureNotice(id, LegacyNotInspected, ex.Message));
                return true;
            }
            log?.Invoke("the update staged for '" + id + "' cannot be applied (its folder name is too long for an update); " +
                "kept the installed copy and the staged payload");
            Report(reportFailure, id, LegacyOversizeNotice(id));
            return true;
        }

        /// <summary>What the row says of an update <see cref="HoldLegacyOversizeUpdate"/> keeps: why it cannot be applied, that
        /// the installed copy is unchanged, and what the user can do.</summary>
        internal static string LegacyOversizeNotice(string id)
        {
            return "The update staged for " + id + " cannot be applied: its folder name is too long for an update (" + id.Length +
                " characters, limit " + MaximumUpdateFolderLength + "). The installed copy is unchanged. Close the app, shorten the " +
                "folder name, start it again, then update the module from the catalog.";
        }

        private const string LegacyNotInspected = "the app could not look at its folders";
        private const string LegacyOrphanNotRemoved = "the module is no longer installed under that name, and its staged copy could not be removed";

        /// <summary>What the row says when <see cref="HoldLegacyOversizeUpdate"/> could not finish its look or its discard: what
        /// failed and why, that nothing was moved, and that the update stays marked. No claim about the installed copy, and no
        /// rename advice, because the app did not see both copies.</summary>
        internal static string LegacyOversizeFailureNotice(string id, string what, string reason)
        {
            return "The update staged for " + id + " was not applied: " + what + " (" + reason + "). Nothing was moved, and the " +
                "update stays marked for the next start.";
        }

        /// <summary>Throw what <paramref name="fault"/> answers for <paramref name="step"/>: the self-test's fault, never the app's.</summary>
        private static void Fault(Func<string, Exception> fault, string step)
        {
            Exception failure = fault != null ? fault(step) : null;
            if (failure != null) throw failure;
        }

        /// <summary>
        /// What the row says about an update this start could not apply (N-audit-1201-F-V02), from the folders as the failure
        /// left them: with the installed copy in place, what became of the update (staged, set aside, gone, or not to be told;
        /// <see cref="ObservePayload"/>, round 4) and so whether the next start tries again; with the module's folder gone (the
        /// swap failed and so did putting the installed copy back, or an earlier start's copy could not be recovered), that the
        /// module is not installed this start, where its previous copy is, and whether the next start puts it back on its way
        /// to the update. The Modules pane shows it even when the folder, and so the module's row, is missing.
        /// </summary>
        internal static string FailedSwapNotice(string modulesRoot, string stagingRoot, string id, Exception error)
        {
            bool installed, backup;
            string reason = SwapFailureReason(error);
            try
            {
                using (var directories = new ModuleUpdateDirectories())
                {
                    installed = directories.Present(ModuleUpdateDirectories.Child(modulesRoot, id, ""));
                    backup = directories.Present(ReplacedDirectory(id, stagingRoot));
                }
            }
            catch
            {
                // WHAT COULD NOT BE CHECKED IS SAID SO (round 3, the review's seventh point): an inspection that failed assumed
                // the installed copy was in place and promised the update "stays staged", which nothing had confirmed.
                return "The update staged for " + id + " could not be applied at this start: " + reason +
                       " The app could not check whether the installed copy and the staged update are still in place, so it " +
                       "cannot say whether the next start can try again; if the module is missing or still old after a restart, " +
                       "update or reinstall it from the catalog.";
            }
            // WHAT IS SAID OF THE UPDATE IS WHAT WAS SEEN OF IT (round 4, the review's fifth point): "It stays staged" was said
            // whenever the installed copy was in place, though nothing looked at the staged folder. A set-aside copy that
            // could not be put back (RecoverSuperseded) fails here with nothing staged at all.
            StagedPayload payload = ObservePayload(stagingRoot, id);
            if (installed)
                return "The update staged for " + id + " could not be applied at this start: " + reason + " " +
                       InstalledPayloadSentence(payload, id);
            return "The update staged for " + id + " could not be applied at this start, and the module's folder is missing: " +
                   reason + (backup
                       ? " Its previous copy is kept in the staging folder as " + id + ReplacedSuffix + MissingPayloadSentence(payload, id)
                       : " No previous copy was found to put back; reinstall it from the catalog.");
        }

        /// <summary>What a failed swap's notice saw of the update itself (round 4): staged, set aside by a publication that
        /// did not finish, neither, or not to be told.</summary>
        internal enum StagedPayload { Staged, SetAside, None, Unknown }

        /// <summary>The update's own folders, looked at (round 4): "&lt;id&gt;.staged", else its selected set-aside. Unknown when
        /// either could not be inspected (a file or a link where the folder should be, access refused).</summary>
        internal static StagedPayload ObservePayload(string stagingRoot, string id)
        {
            try
            {
                using (var directories = new ModuleUpdateDirectories())
                {
                    if (directories.Present(StagedDirectory(id, stagingRoot))) return StagedPayload.Staged;
                    return directories.Present(SupersededDirectory(id, stagingRoot)) ? StagedPayload.SetAside : StagedPayload.None;
                }
            }
            catch { return StagedPayload.Unknown; }
        }

        /// <summary>The notice's last sentence while the installed copy is in place: what the next start can do with the update,
        /// as seen. The marker keeps the folder (the swap's failure leaves it unfinished), so a staged or set-aside update is
        /// tried again.</summary>
        private static string InstalledPayloadSentence(StagedPayload payload, string id)
        {
            switch (payload)
            {
                case StagedPayload.Staged: return "It stays staged, and the next start tries again.";
                case StagedPayload.SetAside:
                    return "The update is set aside in the staging folder as " + id + SetAsideSuffix(id) + "; the next start puts it back " +
                           "and tries again.";
                case StagedPayload.None:
                    return "No staged copy of the update was found, so the next start has nothing to apply; the installed copy " +
                           "stays. Update it again from the catalog.";
                default:
                    return "The app could not check whether the update is still staged; if the module is still old after a restart, " +
                           "update it again from the catalog.";
            }
        }

        /// <summary>The rest of the notice while the module's folder is missing and its previous copy is kept: the next start
        /// puts the copy back only on its way to applying a staged update (ApplyUpdate skips an id with nothing staged).</summary>
        private static string MissingPayloadSentence(StagedPayload payload, string id)
        {
            switch (payload)
            {
                case StagedPayload.Staged: return ", and the next start puts it back, then tries the update again.";
                case StagedPayload.SetAside:
                    return ", and the update is set aside as " + id + SetAsideSuffix(id) + "; the next start puts both back, then tries " +
                           "the update again.";
                case StagedPayload.None:
                    return ". No staged copy of the update was found, so the next start does not put it back by itself; reinstall " +
                           "the module from the catalog.";
                default:
                    return ". The app could not check whether the update is still staged; if the module is still missing after a " +
                           "restart, reinstall it from the catalog.";
            }
        }

        /// <summary>
        /// Staging entries nothing will ever visit again (F353), run on EVERY launch, marker or no marker:
        /// an <c>&lt;id&gt;.replaced</c> whose install folder is back in place (Swap's post-swap delete of the
        /// old copy is swallowed, and the id had left the marker, so a failure there was permanent), and an
        /// <c>&lt;id&gt;.staged</c> the marker does not name that is older than <see cref="AbandonedStagingAge"/>
        /// -- an unpack whose process died before MarkForUpdate, which the pane's own catches (F366, F367)
        /// cannot reach. Age gates the second so a fresh unmarked folder, which a sibling process could be
        /// writing, is left alone. An unmarked <c>.replaced</c> with NO install folder is left too: it may be
        /// the only copy of that module left, and the marked recovery path above is what puts it back. An attempt's own
        /// <c>.attempt</c> directory (literal or digest owner) older than the same age goes too.
        /// </summary>
        private static void SweepStrands(string modulesRoot, string stagingRoot, List<string> keepStaged, Action<string> log)
        {
            var keep = new HashSet<string>(keepStaged, StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var directories = new ModuleUpdateDirectories())
                {
                    if (!directories.HoldRoot(stagingRoot)) return;
                    foreach (string dir in Directory.GetDirectories(Path.GetFullPath(stagingRoot)))
                    {
                        string name = Path.GetFileName(dir);
                        // An attempt's own folder (N-audit-1201-F-C04) is nobody's once its process is gone: published, it was
                        // renamed away; failed or cancelled, its own cleanup deleted it. One left behind is a process that died
                        // mid-unpack, taken by age alone, as an unmarked .staged is, so one a live attempt is writing stays.
                        if (name.EndsWith(AttemptSuffix, StringComparison.OrdinalIgnoreCase))
                        {
                            try
                            {
                                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) < AbandonedStagingAge) continue;
                                string parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingRoot));
                                ModuleUpdateDirectories.RequireDirectChild(parent, Path.GetFullPath(dir), name);
                                directories.DeleteIfPresent(Path.GetFullPath(dir));
                                log?.Invoke("removed an abandoned download folder, '" + name + "'");
                            }
                            catch (Exception ex) { log?.Invoke("could not tidy '" + name + "' in the staging folder: " + ex.Message); }
                            continue;
                        }
                        // A payload a publication set aside (round 3): a marked one was settled by its swap above; one left for
                        // an unmarked folder goes once its replacement is staged, or by age, as an unmarked .staged does.
                        string asideSuffix = name.EndsWith(PriorSuffix, StringComparison.OrdinalIgnoreCase) ? PriorSuffix :
                            name.EndsWith(SupersededSuffix, StringComparison.OrdinalIgnoreCase) ? SupersededSuffix : null;
                        if (asideSuffix != null)
                        {
                            string owner = name.Substring(0, name.Length - asideSuffix.Length);
                            if (keep.Contains(owner) || !IsSelectedSetAside(owner, asideSuffix)) continue;
                            try
                            {
                                string aside = ModuleUpdateDirectories.Child(stagingRoot, owner, asideSuffix);
                                bool replacedSince = directories.Present(StagedDirectory(owner, stagingRoot));
                                if (!replacedSince && DateTime.UtcNow - Directory.GetLastWriteTimeUtc(aside) < AbandonedStagingAge) continue;
                                directories.DeleteIfPresent(aside);
                                log?.Invoke("removed a set-aside staging folder for '" + owner + "'");
                            }
                            catch (Exception ex) { log?.Invoke("could not tidy '" + name + "' in the staging folder: " + ex.Message); }
                            continue;
                        }
                        bool backup = name.EndsWith(ReplacedSuffix, StringComparison.OrdinalIgnoreCase);
                        if (!backup && !name.EndsWith(StagedSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                        string id = name.Substring(0, name.Length - (backup ? ReplacedSuffix : StagedSuffix).Length);
                        if (keep.Contains(id)) continue;
                        try
                        {
                            string install = ModuleUpdateDirectories.Child(modulesRoot, id, "");
                            string candidate = ModuleUpdateDirectories.Child(stagingRoot, id, name.Substring(id.Length));
                            bool installed = directories.Present(install);
                            bool hasStaged = directories.Present(backup ? StagedDirectory(id, stagingRoot) : candidate);
                            bool hasBackup = directories.Present(backup ? candidate : ReplacedDirectory(id, stagingRoot));
                            if (backup && (!hasBackup || !installed)) continue;
                            if (!backup && (!hasStaged || DateTime.UtcNow - Directory.GetLastWriteTimeUtc(candidate) < AbandonedStagingAge)) continue;
                            directories.DeleteIfPresent(candidate);
                            log?.Invoke(backup ? "removed the previous copy of '" + id + "' that an earlier update left behind"
                                : "removed an abandoned staging folder for '" + id + "'");
                        }
                        catch (Exception ex) { log?.Invoke("could not tidy '" + name + "' in the staging folder: " + ex.Message); }
                    }
                }
            }
            catch (Exception ex) { log?.Invoke("could not inspect the staging folder: " + ex.Message); }
        }

        /// <summary>Why a swap failed, for the row. A folder rename that meets a file held open inside it answers "access denied"
        /// (measured on this repository's self-test, a file held with FileShare.None), which is what a second copy of the app
        /// with the module loaded does, so a denial or a sharing violation names that cause. A missing path (2, 3) and an
        /// exception that is not a Windows error keep the shared words, which name no operation. Any other Windows error is
        /// this update's (N-modules-update-failure-uninstall-wording-01): the removal's generic sentence said Windows could not
        /// finish "the uninstall" on an update's row, for ERROR_NOT_READY (21) or a network error (53, 59, 64) out of the
        /// handle checks ApplyUpdate makes before every move.</summary>
        private static string SwapFailureReason(Exception ex)
        {
            int code = PendingModuleRemovals.ErrorCodeOf(ex);
            if (code == 5 || code == 32 || code == 33)
                return "its folder could not be replaced, because a file in it is in use or access to it was denied (a second copy of " +
                       "the app with this module loaded does that). Close other copies of the app and any program using its files, then restart.";
            if (code == 2 || code == 3 || !(ex is System.ComponentModel.Win32Exception))
                return PendingModuleRemovals.FailureReason(ex);
            return "Windows could not verify or finish replacing the module's folder with the update (error " + code + "). Check that the module folder is accessible and restart to retry.";
        }

        /// <summary>Tell <paramref name="reportFailure"/> about one update, never letting the reporter fail the launch.</summary>
        private static void Report(Action<string, string> reportFailure, string id, string message)
        {
            if (reportFailure == null) return;
            try { reportFailure(id, message); }
            catch { }
        }

        private static bool HasAnyFile(string directory)
        {
            try { return InspectPayload(directory); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.ComponentModel.Win32Exception)
            {
                throw new IOException("The staged module could not be inspected. " + ex.Message, ex);
            }
        }

        private static bool InspectPayload(string directory)
        {
            // Inspect every entry so a partial scan cannot establish an empty payload. Never
            // descend into a linked directory or install a payload containing a linked file.
            bool found = false;
            var pending = new Stack<string>();
            pending.Push(directory);
            while (pending.Count != 0)
            {
                string folder = pending.Pop();
                using (var scan = new ModuleUpdateDirectories())
                {
                    if (!scan.HoldRoot(folder)) throw new DirectoryNotFoundException("The staged module changed during inspection.");
                    string[] entries = Directory.GetFileSystemEntries(folder);
                    foreach (string entry in entries)
                    {
                        FileAttributes attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0)
                            throw new InvalidDataException("The staged module contains a linked file or folder. Download a fresh copy before retrying.");
                        if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                        else found = true;
                    }
                }
            }
            return found;
        }

        /// <summary>Where a module's staged payload sits under <paramref name="stagingRoot"/>, contained to it.
        /// Internal so an uninstall can remove the staging copies of the id it deletes (RA-295).</summary>
        internal static string StagedDirectory(string moduleId, string stagingRoot)
        {
            return ModuleUpdateDirectories.Child(stagingRoot, moduleId, StagedSuffix);
        }

        /// <summary>Where Swap parks a module's previous copy under <paramref name="stagingRoot"/> (RA-295).</summary>
        internal static string ReplacedDirectory(string moduleId, string stagingRoot)
        {
            return ModuleUpdateDirectories.Child(stagingRoot, moduleId, ReplacedSuffix);
        }

        /// <summary>The marked ids, an empty list for no marker, or NULL for a marker that exists but could not
        /// be read (RA-297): the two used to be one answer, and only the caller can decide that an unreadable
        /// marker means "do nothing this launch" rather than "nothing is pending". Absent is only what the open says is
        /// absent, FileNotFound or DirectoryNotFound (N-codex-review-01, lane feature/followups2): File.Exists answered
        /// false for a marker this account cannot probe, and a launch then swept a marked payload as abandoned. The
        /// removal marker's ReadIds says more.</summary>
        private static List<string> ReadIds(string markerPath)
        {
            string[] lines;
            try { lines = File.ReadAllLines(markerPath); }
            catch (FileNotFoundException) { return new List<string>(); }
            catch (DirectoryNotFoundException) { return new List<string>(); }
            catch { return null; }
            // Keep each record exactly as written. A blank or padded record cannot authorize an update.
            return new List<string>(lines);
        }
    }

    /// <summary>Why a pending-module marker's lease could not be had (F-A57 rework).</summary>
    internal enum MarkerLeaseCause
    {
        /// <summary>The lease was taken.</summary>
        None,
        /// <summary>Another process holds it: the Global mutex timed out, or the lease file stayed in use (a sharing
        /// violation) until the timeout.</summary>
        Contended,
        /// <summary>It cannot be had at all: the lease file could not be created or opened for any other reason.</summary>
        Unavailable,
    }

    /// <summary>
    /// The pending-module markers' lease, with the CAUSE of a failure (marathon 2026-12-01, F-A57 rework). The algorithm is
    /// ModuleKit's CrossSessionLock, unchanged: a Global mutex with a current-user ACL when the Global namespace allows one,
    /// then the same-directory lease file, held FileShare.None for the whole operation. CrossSessionLock answers null for a
    /// timed-out mutex and for a lease file it could not open alike, and the probe 1201-pfhost first added to tell them apart
    /// opened the file a second time and held nothing (Codex A). It is HOST-ONLY on purpose: CrossSessionLock.cs compiles
    /// into ModuleKit, which ships in every module's zip, so a change there would stale them all; its other callers keep it.
    /// </summary>
    internal static class MarkerLease
    {
        private const int RetryMilliseconds = 25;
        private const int SharingViolation = 32;   // ERROR_SHARING_VIOLATION; no byte-range lock is taken on a lease file

        internal static IDisposable TryAcquire(string category, string markerPath, int timeoutMilliseconds,
            out MarkerLeaseCause cause, out string reason)
        {
            cause = MarkerLeaseCause.None;
            reason = null;
            string lockPath = markerPath + ".lock";
            Stopwatch stopwatch = Stopwatch.StartNew();
            IDisposable mutexLease = null;
            Mutex mutex = null;
            try
            {
                string name = DesktopAICompanion.ModuleKit.CrossSessionLock.BuildGlobalMutexName(category, markerPath);
                bool created;
                try { mutex = MutexAcl.Create(false, name, out created, CurrentUserMutexSecurity()); }
                catch (UnauthorizedAccessException) { mutex = MutexAcl.OpenExisting(name, MutexRights.Synchronize | MutexRights.Modify); }
                bool acquired;
                try { acquired = mutex.WaitOne(timeoutMilliseconds); }
                catch (AbandonedMutexException) { acquired = true; }
                if (!acquired)
                {
                    mutex.Dispose();
                    cause = MarkerLeaseCause.Contended;
                    reason = "another copy holds its lock";
                    return null;
                }
                mutexLease = new MutexLease(mutex);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // The Global namespace refused a mutex: the lease file alone is the cross-session fail-safe, as in
                // CrossSessionLock.
                if (mutex != null && mutexLease == null) mutex.Dispose();
                mutexLease = null;
            }

            while (true)
            {
                try
                {
                    string directory = Path.GetDirectoryName(Path.GetFullPath(lockPath));
                    if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                    var file = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
                    return new CompositeLease(file, mutexLease);
                }
                catch (IOException ex) when ((ex.HResult & 0xFFFF) == SharingViolation)
                {
                    if (stopwatch.ElapsedMilliseconds >= timeoutMilliseconds)
                    {
                        if (mutexLease != null) mutexLease.Dispose();
                        cause = MarkerLeaseCause.Contended;
                        reason = "another copy holds " + lockPath;
                        return null;
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    if (mutexLease != null) mutexLease.Dispose();
                    cause = MarkerLeaseCause.Unavailable;
                    reason = lockPath + ": " + ex.Message;
                    return null;
                }
                long left = timeoutMilliseconds - stopwatch.ElapsedMilliseconds;
                Thread.Sleep((int)Math.Max(1, Math.Min(RetryMilliseconds, left)));
            }
        }

        private static MutexSecurity CurrentUserMutexSecurity()
        {
            SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
            if (user == null)
                throw new UnauthorizedAccessException("The current Windows user has no security identifier.");
            var security = new MutexSecurity();
            security.AddAccessRule(new MutexAccessRule(user, MutexRights.Synchronize | MutexRights.Modify, AccessControlType.Allow));
            return security;
        }

        private sealed class MutexLease : IDisposable
        {
            private Mutex _mutex;
            public MutexLease(Mutex mutex) { _mutex = mutex; }
            public void Dispose()
            {
                Mutex mutex = Interlocked.Exchange(ref _mutex, null);
                if (mutex == null) return;
                try { mutex.ReleaseMutex(); }
                finally { mutex.Dispose(); }
            }
        }

        private sealed class CompositeLease : IDisposable
        {
            private IDisposable _file;
            private IDisposable _mutex;
            public CompositeLease(IDisposable file, IDisposable mutex) { _file = file; _mutex = mutex; }
            public void Dispose()
            {
                IDisposable file = Interlocked.Exchange(ref _file, null);
                IDisposable mutex = Interlocked.Exchange(ref _mutex, null);
                try { if (file != null) file.Dispose(); }
                finally { if (mutex != null) mutex.Dispose(); }
            }
        }
    }
}
