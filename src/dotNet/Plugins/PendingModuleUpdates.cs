using System;
using System.Collections.Generic;
using System.IO;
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
        /// </summary>
        internal static string PrepareStagingDirectory(string moduleId)
        {
            return PrepareStagingDirectory(moduleId, DefaultStagingRoot);
        }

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
            // The marker's writers and its launch consumer take turns, across instances (marathon 2026-12-01, F-A33).
            IDisposable held = MarkerLock(markerPath);
            if (held == null && LockHeldElsewhere(markerPath))
                throw new IOException("Another copy of the app is working on the list of updates waiting for the next " +
                    "start, so this one was not queued. Try the update again in a moment.");
            // Not held by anyone, just not to be had here (F-A57): written as before F-A33, and a marker this account cannot
            // read still refuses inside, with its own message.
            using (held) MarkForUpdateLocked(moduleId, markerPath, beforeReRead);
        }

        /// <summary>
        /// The update marker's cross-instance lock (marathon 2026-12-01, F-A33): held by every write of the marker and by
        /// the launch consumer from its snapshot to its final rewrite. Without it, a sibling instance that queued an update
        /// while the consumer was swapping (another module, or the same module again once its first swap had landed) saw
        /// its line erased when the consumer rewrote or deleted the marker from its old snapshot: the next launch applied
        /// nothing and the payload was stranded. Codex A's alpha-twice case: an id-only reconciliation cannot tell the second
        /// alpha request from the first, so the writes are serialized instead. Null when it could not be had in time.
        /// </summary>
        internal static IDisposable MarkerLock(string markerPath)
        {
            return DesktopAICompanion.ModuleKit.CrossSessionLock.TryAcquire(
                DesktopAICompanion.ModuleKit.CrossSessionLock.BuildGlobalMutexName("ModuleUpdateMarker", markerPath),
                markerPath, MarkerLockTimeoutMilliseconds);
        }

        internal const int MarkerLockTimeoutMilliseconds = 10000;

        /// <summary>
        /// Whether ANOTHER process holds a marker's lock right now (marathon 2026-12-01, F-A57): its lease file refuses to be
        /// opened with a sharing violation. A lock that could not be taken for any other reason (the folder refuses this
        /// account, as for a marker that cannot be probed) is not contention, and saying "another copy holds it" there
        /// replaced the consumer's "could not be read" with a wrong cause. Shared by the update and removal markers.
        /// </summary>
        internal static bool LockHeldElsewhere(string markerPath)
        {
            try
            {
                using (new FileStream(markerPath + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                return false;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            catch (IOException ex)
            {
                int code = ex.HResult & 0xFFFF;
                return code == 32 || code == 33;   // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
            }
            catch (UnauthorizedAccessException) { return false; }
        }

        private static void MarkForUpdateLocked(string moduleId, string markerPath, Action beforeReRead)
        {
            if (string.IsNullOrWhiteSpace(moduleId)) return;
            ModuleUpdateDirectories.RequireName(moduleId);
            List<string> known = ReadIds(markerPath);
            for (int reRead = 0; known == null && reRead < MarkerReReads; reRead++)
            {
                if (beforeReRead != null) beforeReRead();
                known = ReadIds(markerPath);
            }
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
        /// the update again, and staging the same id twice only replaces the first payload.</summary>
        internal static bool IsStaged(string moduleId)
        {
            return IsStaged(moduleId, FilePath, DefaultStagingRoot);
        }

        internal static bool IsStaged(string moduleId, string markerPath, string stagingRoot)
        {
            if (!ModuleUpdateDirectories.IsValidName(moduleId)) return false;
            List<string> ids = ReadIds(markerPath);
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
            ProcessPending(modulesRoot, DefaultStagingRoot, FilePath, log);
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
            // Under the marker's lock from the snapshot to the final rewrite (F-A33), so a sibling's update queued meanwhile
            // waits and lands after the rewrite, for the next launch, instead of being erased by it.
            IDisposable held = MarkerLock(markerPath);
            if (held == null && LockHeldElsewhere(markerPath))
            {
                if (log != null) log("another copy of the app holds the update marker; nothing is swapped or swept this launch");
                return;
            }
            if (held == null)
            {
                // The lock could not be had although no other copy holds it (F-A57): this launch goes on without it, as before
                // F-A33, and says so. A marker this account cannot read keeps its own outcome, the single "could not be read"
                // line from the consumer, with nothing swapped or swept.
                if (ReadIds(markerPath) != null && log != null)
                    log("the update marker's lock could not be taken, though no other copy holds it; this launch goes on without it");
                ProcessPendingLocked(modulesRoot, stagingRoot, markerPath, log);
                return;
            }
            using (held) ProcessPendingLocked(modulesRoot, stagingRoot, markerPath, log);
        }

        private static void ProcessPendingLocked(
            string modulesRoot,
            string stagingRoot,
            string markerPath,
            Action<string> log)
        {
            List<string> ids = ReadIds(markerPath);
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
            // Ids whose swap failed. Their staged payload and their marker line both survive, so the next
            // launch tries again instead of the user losing a verified download to a transient lock.
            var unfinished = new List<string>();
            foreach (string id in ids)
            {
                try
                {
                    using (var directories = new ModuleUpdateDirectories())
                        ApplyUpdate(directories, modulesRoot, stagingRoot, id, log);
                }
                catch (Exception ex)
                {
                    unfinished.Add(id);
                    if (log != null)
                        log("could not update '" + id + "': " + ex.Message +
                            " -- keeping the staged copy so the next launch can retry");
                }
            }
            if (ids.Count > 0)
            {
                if (unfinished.Count > 0)
                {
                    // Rewrite rather than delete: the ids that DID swap must not be retried. Logged, not
                    // silent, when it fails: this runs at launch with nobody to tell, and the old marker's
                    // swapped ids are retried next launch against payloads that are already gone (skipped).
                    try { File.WriteAllLines(markerPath, unfinished, new UTF8Encoding(false)); }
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

        private static void ApplyUpdate(ModuleUpdateDirectories directories, string modulesRoot, string stagingRoot, string id, Action<string> log)
        {
            string install = ModuleUpdateDirectories.Child(modulesRoot, id, "");
            string staged = StagedDirectory(id, stagingRoot);
            string replaced = ReplacedDirectory(id, stagingRoot);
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
                    directories.Move(replaced, install);
                    installed = true;
                    log?.Invoke("recovered module '" + id + "' from an interrupted update");
                }
                catch (Exception ex)
                {
                    throw new IOException("could not recover module '" + id + "' from an interrupted update: " + ex.Message, ex);
                }
            }
            if (!installed || !HasAnyFile(staged))
            {
                directories.DeleteIfPresent(staged);
                log?.Invoke(!installed ? "module '" + id + "' is no longer installed; discarded its update"
                    : "staged update for '" + id + "' was empty; kept the installed copy");
                return;
            }
            directories.DeleteIfPresent(replaced);
            directories.Move(install, replaced);
            try { directories.Move(staged, install); }
            catch
            {
                try { if (!directories.Present(install)) directories.Move(replaced, install); } catch { }
                throw;
            }
            directories.DeleteIfPresent(replaced);
            log?.Invoke("updated module '" + id + "'");
        }

        /// <summary>
        /// Staging entries nothing will ever visit again (F353), run on EVERY launch, marker or no marker:
        /// an <c>&lt;id&gt;.replaced</c> whose install folder is back in place (Swap's post-swap delete of the
        /// old copy is swallowed, and the id had left the marker, so a failure there was permanent), and an
        /// <c>&lt;id&gt;.staged</c> the marker does not name that is older than <see cref="AbandonedStagingAge"/>
        /// -- an unpack whose process died before MarkForUpdate, which the pane's own catches (F366, F367)
        /// cannot reach. Age gates the second so a fresh unmarked folder, which a sibling process could be
        /// writing, is left alone. An unmarked <c>.replaced</c> with NO install folder is left too: it may be
        /// the only copy of that module left, and the marked recovery path above is what puts it back.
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
}
