using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion.Plugins
{
    /// <summary>
    /// --module-host-selftest: proves the plugin pipeline end-to-end without WinForms. Loads the real
    /// bundled test-module DLL (from &lt;baseDir&gt;\modules) through the AssemblyLoadContext loader against a
    /// recording host, then asserts the module's Init ran (contributed a tray item + an options pane) and
    /// that a raised CompanionPoked event reached the module (it calls host.SayAll). Skips-pass if the test
    /// module folder is absent (e.g. a payload without dev modules).
    /// </summary>
    internal static class ModuleHostSelfTest
    {
        internal const string ClassicInputFlag = "--module-host-selftest=classic-input";

        internal static bool RunClassicInput()
        {
            var report = new StringBuilder();
            return Finish(report, CheckClassicInput(report));
        }

        private static bool CheckClassicInput(StringBuilder report)
        {
            using (var xml = new Xml())
            using (var animations = new Animations(xml))
            using (var root = new FormCompanion(animations, xml) { Name = "root" })
            using (var effect = new FormCompanion(animations, xml) { Name = "child1" })
            {
                bool debugActive = false;
                int menus = 0;
                var pokes = new List<FormCompanion>();
                foreach (var pet in new[] { root, effect })
                {
                    pet.DebugActiveForSelfTest = () => debugActive;
                    pet.DebugMenuShownForSelfTest = menu => menus++;
                    pet.ReportPoke = pokes.Add;
                }
                effect.RightPressForSelfTest();
                bool ok = Check(report, "C28 normal child press raises neither a poke nor a debug menu",
                    pokes.Count == 0 && menus == 0);
                pokes.Clear();
                root.RightPressForSelfTest();
                ok = Check(report, "C28 normal root press reports the clicked pet exactly once",
                    pokes.Count == 1 && ReferenceEquals(pokes[0], root) && menus == 0) && ok;

                pokes.Clear();
                debugActive = true;
                root.RightPressForSelfTest();
                bool rootOpenedMenu = menus == 1 && pokes.Count == 0;
                effect.RightPressForSelfTest();
                return Check(report, "C28 a debug-active classic child press opens no menu and raises no poke",
                    rootOpenedMenu && menus == 1 && pokes.Count == 0) && ok;
            }
        }

        public static bool Run()
        {
            var sb = new StringBuilder();
            bool ok = true;
            string scratch = null;
            string dataRootScratch = null;
            string previousDataRoot = null;
            bool dataRootRedirected = false;
            try
            {
                string modulesRoot = Path.Combine(AppContext.BaseDirectory, "modules");
                if (!Directory.Exists(Path.Combine(modulesRoot, "testmodule")))
                {
                    sb.AppendLine("SKIP: no bundled test module at " + Path.Combine(modulesRoot, "testmodule"));
                    return Finish(sb, true);
                }

                // ISOLATE THE DATA ROOT FIRST (F345). PaneAttribution loads every bundled module through a
                // REAL CompanionHost, whose GetStorage provisions <data root>\modules\<id> and whose Inits
                // write there: six modules' Inits ran against the gate exe's own data\ (or the user's live
                // root, when the flag is run against an installed exe). AppPaths resolves once, on first
                // touch, and nothing in Program.cs touches it before dispatching here, so the override set
                // now is the one that binds -- and the assertion is what makes that checkable rather than
                // assumed: a future early touch would leave DataRoot elsewhere and this line red.
                dataRootScratch = SelfTestScratch.Create("module-host-data");
                previousDataRoot = Environment.GetEnvironmentVariable(AppPaths.DataRootOverrideEnvironmentVariable);
                Environment.SetEnvironmentVariable(AppPaths.DataRootOverrideEnvironmentVariable, dataRootScratch);
                dataRootRedirected = true;
                ok &= Check(sb, "data root isolated for this run (every module Init below writes under scratch)",
                    AppPaths.IsDataRootOverridden && SamePath(AppPaths.DataRoot, dataRootScratch));

                // One scratch root for every module these loads Init. The fake used to hand them
                // Path.GetTempPath() itself -- the user's TEMP root, not a scratch directory -- so Fortunes
                // created %TEMP%\fortunes and %TEMP%\vectors (+ cache.bin.lock) on every run and AiBrain once
                // copied the user's legacy ai-settings.json into %TEMP% (F351). None of those names start
                // with dp-, so the SelfTestScratch sweep never collected them. Released in the finally; the
                // release is expected to fail while the collectible ALCs still map the module DLLs, and the
                // next run's sweep collects it, exactly as the sibling self-tests already do.
                ok &= CheckClassicInput(sb);
                scratch = SelfTestScratch.Create("module-host");
                var host = new RecordingHost { StorageRoot = scratch };
                using (var loader = new ModuleHost())
                {
                    int loaded = loader.LoadFrom(modulesRoot, host, s => sb.AppendLine("  " + s));
                    ok &= Check(sb, "at least one module loaded", loaded >= 1);
                    // Asked of the loader that just loaded every bundled module. This line used to read
                    // Failures on a fresh `new ModuleHost()` that had never called LoadFrom (F347), so it
                    // could only fail if the constructor pre-populated the list, and a LoadFrom that
                    // started recording a spurious failure per loaded module would have stayed green.
                    ok &= Check(sb, "failures: a healthy load reports none",
                        loaded >= 1 && loader.Failures.Count == 0);
                    // Fortunes' Init points its paths at the storage root and builds the pool synchronously,
                    // creating <root>\fortunes on the way. Under the old fake that landed at the TEMP root;
                    // this is the line that fails if the fake ever hands out the TEMP root again. Two lines
                    // (RA-292): the first names the module whose Init the second rides on, so a payload pruned
                    // of fortunes fails on the cause instead of on a storage claim it never tested.
                    ok &= Check(sb, "WITNESS the bundled payload carries fortunes, the module whose Init writes storage",
                        HasModule(loader, "fortunes"));
                    ok &= Check(sb, "modules' storage writes land under the scratch root, not the TEMP root",
                        !HasModule(loader, "fortunes") || Directory.Exists(Path.Combine(scratch, "fortunes")));
                    // The settings seed keeps the three Fortunes loads in this flag from each warming the whole
                    // corpus on every core (RA-284; the mechanism is R-026's). Asserted on the module's STATE
                    // through the status seam its pane reads, which Init sets synchronously, not on the "smart
                    // picker constructed, warming" log line: that line is written from the picker's pool thread
                    // after construction, so its absence caught the seed's removal in one harness run and missed
                    // it in the next. WITNESS first: the seam exists, so an off reading is the module's answer.
                    string smartStatus = SmartStatusOf(FindModule(loader, "fortunes"));
                    sb.AppendLine("  fortunes smart status after Init: " + (smartStatus ?? "<seam not found>"));
                    ok &= Check(sb, "WITNESS the fortunes module exposes SmartStatusTextForDiagnostics, the status line its pane reads",
                        smartStatus != null);
                    ok &= Check(sb, "the loaded fortunes module reports smart picks off after Init (smartFortunes is seeded off)",
                        smartStatus != null && smartStatus.StartsWith("Smart picks are off", StringComparison.Ordinal));
                    ok &= Check(sb, "test module reports its id", HasModule(loader, "testmodule"));
                    // N-audit-1201-F-C01: what the permission gate answers from is what the loader admitted, read at admission.
                    ModuleAdmission testAdmission = null;
                    foreach (ModuleAdmission a in loader.Admissions) if (a != null && a.Id == "testmodule") testAdmission = a;
                    IModule testModule = FindModule(loader, "testmodule");
                    ModulePermissions declaredByTest = testModule != null ? testModule.Info.Permissions : ModulePermissions.None;
                    ok &= Check(sb, "gate-admitted: the loader keeps the permissions a module declared at admission (testmodule " +
                        (testAdmission != null ? testAdmission.Permissions.ToString() : "not admitted") + ", declares " + declaredByTest + ")",
                        testAdmission != null && declaredByTest != ModulePermissions.None && testAdmission.Permissions == declaredByTest &&
                        ReferenceEquals(testAdmission.Module, testModule));
                    // N-audit-1201-F-C01, round 2: the per-folder lookup the Modules pane's update question takes its baseline from
                    // (ModulesPaneControl.LiveAdmittedPermissions, through StartUp) answers the admission, and nothing for a folder
                    // no module loaded from.
                    ModulePermissions? lookedUp = loader.AdmittedPermissionsOf("testmodule");
                    ok &= Check(sb, "gate-admitted: the per-folder admission the update question reads is the loader's (F-C01; " +
                        (lookedUp.HasValue ? lookedUp.Value.ToString() : "none") + ")",
                        testAdmission != null && lookedUp == testAdmission.Permissions && loader.AdmittedPermissionsOf("no-module-here") == null);
                    ok &= Check(sb, "module contributed a tray item", host.TrayItems.Count >= 1);
                    ok &= Check(sb, "module contributed an options pane", host.OptionsPanes.Count >= 1);

                    host.RaiseCompanionPoked(new PokeInfo { Pet = new FakeCompanion(), PokeCount = 1 });
                    ok &= Check(sb, "CompanionPoked event reached the module (a line was spoken)", host.LastSayAll == "poked!");
                    // The routing the Say/SayAll split was added to make assertable, and then never asserted
                    // (F350): a poke is the poked pet's reaction, so the line goes to THAT pet, not to all of them.
                    ok &= Check(sb, "the poke was routed to the poked pet, not broadcast",
                        host.LastSayPet != null && host.LastSay == "poked!");

                    loader.ShutdownAll(s => sb.AppendLine("  " + s));
                    // After shutdown the module unsubscribes: a second poke must NOT re-trigger.
                    host.LastSayAll = null;
                    host.RaiseCompanionPoked(new PokeInfo { Pet = new FakeCompanion(), PokeCount = 2 });
                    ok &= Check(sb, "module unsubscribed on Shutdown", host.LastSayAll == null);
                }

                ok &= PaneCatalogFixture.CheckHost(sb);
                ok &= PaneAttribution(sb, modulesRoot);
                ok &= MinHostVersionGate(sb, modulesRoot, scratch);
                ok &= FailuresAreReported(sb);
                ok &= PetManagerPermissionGate(sb);
                ok &= PendingUpdateSwap(sb);
                ok &= WeeklyCheckSchedule(sb);
                ok &= UpdateScanVersionRule(sb);
                ok &= ScratchSweep(sb);
                ok &= SharedContextChannel(sb);
                ok &= ContextRaisedOnUiThread(sb);
                ok &= RemovalBoundaries(sb, scratch);
                ok &= RemovalDirectoryHandles(sb, scratch);
                ok &= ResumeVerifiedRemoval(sb, scratch);
                ok &= PendingRemovalRetry(sb);
                // ---- lane feature/followups2 ----
                ok &= UnprobeableMarkers(sb);
                ok &= EmptiedUnprobeableMarker(sb);
                ok &= InitRollback(sb, modulesRoot);
                ok &= RefusalKeyedByFolder(sb, modulesRoot, scratch);
                ok &= OneModulePerId(sb, modulesRoot, scratch);
                ok &= RemovalOfADeclaredId(sb);
                ok &= DataFolderPerId(sb);
                ok &= TooNewPartialLoad(sb, scratch);
                ok &= SelfTestFinder(sb);
                ok &= ResponderChainDeclines(sb);
                ok &= ModuleDllDiscovery(sb);
                // ---- lane feature/host-abi-180 ----
                ok &= SharedSignInStore(sb, dataRootScratch);
                ok &= StoreReviewFixes(sb);
                ok &= DeclarativeFlagList(sb);
                ok &= SignInStartQuestion(sb);
                // ---- burndown/w9-host-1 ----
                ok &= ModuleSettingsDamage(sb);
                // ---- burndown/w10-options-ui-1 ----
                ok &= EnforcedFlagSentence(sb);
                // ---- AgentBroker 1.10.5 marathon, lane H (host) ----
                ok &= ModuleSettingsSafety(sb);
                // ---- marathon-1201 lane w2-hostmods ----
                ok &= GateAnswersFromAdmission(sb);
                ok &= ConsentNamesWhoEnforces(sb);
                ok &= UpdateNeedsAModuleDll(sb);
                ok &= UpdateSwapFailureIsReported(sb);
                ok &= UpdateAttemptsOwnTheirFolders(sb);
                ok &= UninstallForgetsGrantLater(sb);
                ok &= SignInAnswerIsOneSnapshot(sb);
                ok &= RevocationOperationSurvivesReplay(sb);
                ok &= PublicationKeepsWhatWasAccepted(sb);
                ok &= RemovalMarkerWriteIsWhole(sb);
                ok &= CheckPlacementDispatch(sb, scratch);
                ok &= CredentialsFolderPresenceIsTold(sb);
                ok &= RetryNoticeSaysWhatItSaw(sb);
                ok &= WeeklyScanLeavesStagedOut(sb);
                ok &= RestartWaitsForReplacedProcess(sb);
                ok &= ReplacementClaimsSlotAfterPredecessor(sb);
                // ---- marathon-1201 lane longpath ----
                ok &= LongStagingPathsOpen(sb, scratch);
                ok &= LongRemovalPathsOpen(sb, scratch);
                ok &= ShortFolderSpellings(sb);
                // ---- marathon-1201 lane modfix-1207 ----
                ok &= ConsentPromisesNoUpdate(sb);
                ok &= UpdateFailureNamesTheUpdate(sb);
                ok &= EmptyStageIsTold(sb);
                ok &= RevocationLogWaitsForTheTruth(sb);
                ok &= RevocationLogWithoutTheMarker(sb);
                ok &= RequeueReplacesTheMarker(sb);
                ok &= LongFolderUninstallRefusesAForeignRoot(sb, dataRootScratch);
                ok &= LongFolderUninstallCleanup(sb, dataRootScratch);
                ok &= LongFolderUpdates(sb, scratch, Path.Combine(modulesRoot, "testmodule"), dataRootScratch);
            }
            catch (Exception ex) { ok = false; sb.AppendLine("EXC: " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                if (dataRootRedirected)
                {
                    try { Environment.SetEnvironmentVariable(AppPaths.DataRootOverrideEnvironmentVariable, previousDataRoot); } catch { }
                }
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(scratch, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
                if (!SelfTestScratch.TryRelease(dataRootScratch, out releaseDetail))
                    sb.AppendLine("NOTE: data-root scratch left for the next sweep (" + releaseDetail + ")");
            }
            return Finish(sb, ok);
        }

        /// <summary>Case- and separator-insensitive path equality; shared with the two Fortunes self-tests, which
        /// isolate their data root the same way (RA-283, RA-285).</summary>
        internal static bool SamePath(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            try
            {
                return string.Equals(
                    Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        /// <summary>
        /// A module's settings.json (N-audit-1106-234, AgentBroker 1.10.5 marathon lane H), driven on the shipped
        /// <see cref="CompanionHost.ModuleSettings"/> over throwaway folders. A damaged file is kept as .corrupt-&lt;utc&gt;
        /// before the next save; a save replaces the file instead of rewriting it in place; two handles loaded from one
        /// damaged file (GetSettings hands out a new handle per call) set it aside once, and the second refuses rather than
        /// overwrite the good file the first save wrote; a failed load never saves over a file that reads as healthy again;
        /// and a healthy file round-trips with nothing beside it.
        /// </summary>
        private static bool ModuleSettingsSafety(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-settings");
            bool ok = true;
            FileStream held = null;
            try
            {
                const string truncated = @"{""volume"":""7"",""vo";
                string damagedDir = Path.Combine(root, "damaged");
                Directory.CreateDirectory(damagedDir);
                string damaged = Path.Combine(damagedDir, "settings.json");
                File.WriteAllText(damaged, truncated);
                var repaired = new CompanionHost.ModuleSettings(damaged);
                repaired.Set("volume", "3");
                bool repairedSaved = repaired.Save();
                string[] kept = Directory.GetFiles(damagedDir, "settings.json.corrupt-*");
                ok &= Check(sb, "host-a11y: settings: an unreadable settings.json is kept as settings.json.corrupt-<utc> before the next save (saved " +
                    repairedSaved + ", kept " + kept.Length + ")",
                    repairedSaved && kept.Length == 1 && File.ReadAllText(kept[0]) == truncated &&
                    new CompanionHost.ModuleSettings(damaged).Get("volume", "") == "3");

                const string before = @"{""volume"":""7""}";
                string liveDir = Path.Combine(root, "live");
                Directory.CreateDirectory(liveDir);
                string live = Path.Combine(liveDir, "settings.json");
                File.WriteAllText(live, before);
                var edited = new CompanionHost.ModuleSettings(live);
                edited.Set("volume", "9");
                // A reader that opened the file before the save, sharing everything. A rewrite in place changes the bytes
                // under it; a replace swaps a new file in under the name and leaves this handle on the old one.
                held = new FileStream(live, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                bool replaced = edited.Save();
                held.Position = 0;
                string throughHeld;
                using (var reader = new StreamReader(held, new UTF8Encoding(false), false, 1024, true)) throughHeld = reader.ReadToEnd();
                held.Dispose();
                held = null;
                ok &= Check(sb, "host-a11y: settings: a save replaces the file rather than rewriting it (a handle opened before the save still reads the old bytes: " +
                    throughHeld + ", saved " + replaced + ")",
                    replaced && throughHeld == before && new CompanionHost.ModuleSettings(live).Get("volume", "") == "9");

                const string twinDamage = @"{""a"":";
                string twinDir = Path.Combine(root, "twin");
                Directory.CreateDirectory(twinDir);
                string twin = Path.Combine(twinDir, "settings.json");
                File.WriteAllText(twin, twinDamage);
                var first = new CompanionHost.ModuleSettings(twin);
                var second = new CompanionHost.ModuleSettings(twin);
                first.Set("a", "1");
                bool firstSaved = first.Save();
                second.Set("b", "2");
                bool secondSaved = second.Save();
                string[] twinKept = Directory.GetFiles(twinDir, "settings.json.corrupt-*");
                var twinNow = new CompanionHost.ModuleSettings(twin);
                // The second handle finds the first one's good file at save time: it merges its own key over it (H-10) and never
                // moves it aside.
                ok &= Check(sb, "host-a11y: settings: a second handle on the same unreadable file does not set the first handle's good save aside (saved " +
                    firstSaved + "/" + secondSaved + ", kept " + twinKept.Length + ")",
                    firstSaved && secondSaved && twinKept.Length == 1 && File.ReadAllText(twinKept[0]) == twinDamage &&
                    twinNow.Get("a", "") == "1" && twinNow.Get("b", "") == "2");

                // H-10 (supersedes the round-1 refusal): a load that failed, then a file that reads healthy again before the save,
                // as a transient sharing violation at load or another writer leaves it. The save keeps what is on disk and applies
                // only the keys this handle Set.
                string againDir = Path.Combine(root, "again");
                Directory.CreateDirectory(againDir);
                string again = Path.Combine(againDir, "settings.json");
                File.WriteAllText(again, twinDamage);
                var stale = new CompanionHost.ModuleSettings(again);
                File.WriteAllText(again, @"{""theme"":""dark"",""volume"":""5""}");
                stale.Set("volume", "1");
                bool staleSaved = stale.Save();
                var againNow = new CompanionHost.ModuleSettings(again);
                // R2-4: the SAME repaired handle now holds the merged values, so its next save keeps the key it never Set.
                string themeThroughHandle = stale.Get("theme", "<gone>");
                stale.Set("size", "2");
                bool staleSavedAgain = stale.Save();
                var againLater = new CompanionHost.ModuleSettings(again);
                ok &= Check(sb, "host-a11y: settings: a failed-load handle merges its own keys over a file that reads healthy again (saved " + staleSaved +
                    ", theme " + againNow.Get("theme", "<gone>") + ", volume " + againNow.Get("volume", "<gone>") + ", " + Directory.GetFiles(againDir).Length +
                    " file(s); the same handle then reads theme " + themeThroughHandle + " and saves again " + staleSavedAgain + ", keeping theme " +
                    againLater.Get("theme", "<gone>") + ")",
                    staleSaved && againNow.Get("theme", "") == "dark" && againNow.Get("volume", "") == "1" && Directory.GetFiles(againDir).Length == 1 &&
                    themeThroughHandle == "dark" && staleSavedAgain && againLater.Get("theme", "") == "dark" &&
                    againLater.Get("volume", "") == "1" && againLater.Get("size", "") == "2");

                // ---- round 2 (X1's audit H-r1, the lead's 003-H-round2.md) ----
                // H-1: the damaged file was set aside and the replacement write failed; a healthy file restored before the
                // retry must not be replaced by this handle's dictionary. With the guard kept the retry merges over it (H-10);
                // with the guard lifted by the failed write it would overwrite it.
                string retryDir = Path.Combine(root, "retry");
                Directory.CreateDirectory(retryDir);
                string retry = Path.Combine(retryDir, "settings.json");
                File.WriteAllText(retry, twinDamage);
                var retrying = new CompanionHost.ModuleSettings(retry);
                retrying.Set("volume", "1");
                bool failedWrite;
                CompanionHost.ModuleSettings.WriteForSelfTest = delegate { return false; };
                try { failedWrite = retrying.Save(); }
                finally { CompanionHost.ModuleSettings.WriteForSelfTest = null; }
                File.WriteAllText(retry, @"{""theme"":""light"",""volume"":""8""}");
                bool retried = retrying.Save();
                var retryNow = new CompanionHost.ModuleSettings(retry);
                ok &= Check(sb, "host-a11y: settings: a failed replacement write keeps the failed-load guard (first save " + failedWrite +
                    ", retry " + retried + ", theme " + retryNow.Get("theme", "<gone>") + ")",
                    !failedWrite && retried && retryNow.Get("theme", "") == "light" && retryNow.Get("volume", "") == "1" &&
                    Directory.GetFiles(retryDir, "settings.json.corrupt-*").Length == 1);

                // H-2: two handles that loaded the same damaged file. Inside the first handle's save, between its check and its
                // move, the second handle's save starts on a thread of its own: it must ask for the path's lock and block on it
                // while the first holds it. N-bd-int-w3-14: no time window decides this (it used to be "not finished within
                // 1.5 s", which a slow box could pass with the lock removed). The second thread says when it is about to ask
                // for the lock (BeforeLockForSelfTest) and when it holds it (InsideLockForSelfTest); nothing between the two
                // but the lock can wait, and neither seam waits. Once it has asked, the first handle's seam polls until the
                // second is blocked (ThreadState WaitSleepJoin, read BEFORE the "holds it" flag, so a wait after the lock
                // cannot pass for one at it), holds the lock, or has ended. Only "blocked and not holding" passes; a slow box
                // only makes the poll longer. The 10 s bounds stop a hung run; a correct build is blocked however long it takes.
                string raceDir = Path.Combine(root, "race");
                Directory.CreateDirectory(raceDir);
                string race = Path.Combine(raceDir, "settings.json");
                File.WriteAllText(race, twinDamage);
                var firstHandle = new CompanionHost.ModuleSettings(race);
                var secondHandle = new CompanionHost.ModuleSettings(race);
                firstHandle.Set("first", "1");
                secondHandle.Set("second", "2");
                System.Threading.Thread secondThread = null;
                bool secondResult = false, secondBlocked = false, secondHeldInside = false;
                int secondAsked = 0, secondHolds = 0, seamCalls = 0;
                string secondState = "not started";
                CompanionHost.ModuleSettings.BeforeLockForSelfTest = delegate
                {
                    if (System.Threading.Thread.CurrentThread == secondThread) System.Threading.Volatile.Write(ref secondAsked, 1);
                };
                CompanionHost.ModuleSettings.InsideLockForSelfTest = delegate
                {
                    if (System.Threading.Thread.CurrentThread == secondThread) System.Threading.Volatile.Write(ref secondHolds, 1);
                };
                CompanionHost.ModuleSettings.BetweenCheckAndWriteForSelfTest = delegate
                {
                    if (System.Threading.Interlocked.Increment(ref seamCalls) != 1) return;   // the first handle's own pass only
                    secondThread = new System.Threading.Thread(() => { secondResult = secondHandle.Save(); })
                    {
                        IsBackground = true,
                        Name = "module settings race: second save",
                    };
                    secondThread.Start();
                    var poll = System.Diagnostics.Stopwatch.StartNew();
                    while (System.Threading.Volatile.Read(ref secondAsked) == 0 && poll.ElapsedMilliseconds < 10000)
                        System.Threading.Thread.Sleep(1);
                    if (System.Threading.Volatile.Read(ref secondAsked) == 0) { secondState = "never asked for the lock"; return; }
                    poll.Restart();
                    while (true)
                    {
                        System.Threading.ThreadState state = secondThread.ThreadState;
                        bool holds = System.Threading.Volatile.Read(ref secondHolds) != 0;
                        secondState = state.ToString();
                        if (holds || (state & System.Threading.ThreadState.Stopped) != 0)
                        {
                            secondHeldInside = holds;
                            return;
                        }
                        if ((state & System.Threading.ThreadState.WaitSleepJoin) != 0)
                        {
                            secondBlocked = true;
                            return;
                        }
                        if (poll.ElapsedMilliseconds >= 10000) { secondState = "still " + state + " after 10 s"; return; }
                        System.Threading.Thread.Sleep(1);
                    }
                };
                bool firstSavedRace;
                try { firstSavedRace = firstHandle.Save(); }
                finally
                {
                    CompanionHost.ModuleSettings.BetweenCheckAndWriteForSelfTest = null;
                    CompanionHost.ModuleSettings.BeforeLockForSelfTest = null;
                    CompanionHost.ModuleSettings.InsideLockForSelfTest = null;
                }
                bool secondJoined = secondThread != null && secondThread.Join(10000);
                int raceKept = Directory.GetFiles(raceDir, "settings.json.corrupt-*").Length;
                var raceNow = new CompanionHost.ModuleSettings(race);
                ok &= Check(sb, "host-a11y: settings: two handles saving the same damaged file are serialized (the second asks for the path's lock and " +
                    "blocks on it while the first holds it, then merges over the first's file; second asked " + (secondAsked != 0) + ", state " +
                    secondState + ", blocked " + secondBlocked + ", held the lock inside the first's save " + secondHeldInside + ", second saved " +
                    (secondJoined && secondResult) + ", kept " + raceKept + ")",
                    firstSavedRace && secondThread != null && secondAsked != 0 && secondBlocked && !secondHeldInside && secondJoined && secondResult &&
                    raceNow.Get("first", "") == "1" && raceNow.Get("second", "") == "2" && raceKept == 1);

                // H-3: a settings.json this account may not read is a failed load, not an empty one. Denied on the FOLDER,
                // inherited, as the marker fixtures above do: with only the file's own read rights denied, File.Exists still
                // answers true (the first mutation run of this check SURVIVED on exactly that), so the defect needs the folder.
                // Once access is back, the file reads healthy and the save merges over it instead of overwriting it.
                string deniedDir = Path.Combine(root, "denied");
                Directory.CreateDirectory(deniedDir);
                string deniedFile = Path.Combine(deniedDir, "settings.json");
                File.WriteAllText(deniedFile, @"{""theme"":""dark"",""volume"":""4""}");
                var deniedSettingsInfo = new DirectoryInfo(deniedDir);
                var readDeny = new System.Security.AccessControl.FileSystemAccessRule(
                    System.Security.Principal.WindowsIdentity.GetCurrent().User,
                    System.Security.AccessControl.FileSystemRights.ReadData | System.Security.AccessControl.FileSystemRights.ReadAttributes,
                    System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Deny);
                bool denyApplied = false;
                bool existsWhileDenied = true;
                CompanionHost.ModuleSettings blind = null;
                try
                {
                    System.Security.AccessControl.DirectorySecurity fileAcl = FileSystemAclExtensions.GetAccessControl(deniedSettingsInfo);
                    fileAcl.AddAccessRule(readDeny);
                    FileSystemAclExtensions.SetAccessControl(deniedSettingsInfo, fileAcl);
                    denyApplied = true;
                    existsWhileDenied = File.Exists(deniedFile);
                    blind = new CompanionHost.ModuleSettings(deniedFile);
                }
                catch (Exception aclException)
                {
                    if (denyApplied) throw;
                    sb.AppendLine("NOTE: DEGRADED: this account could not be denied a scratch settings.json's read access (" +
                        aclException.GetType().Name + "), so an inaccessible settings.json was NOT exercised");
                }
                finally
                {
                    if (denyApplied)
                    {
                        System.Security.AccessControl.DirectorySecurity fileAcl = FileSystemAclExtensions.GetAccessControl(deniedSettingsInfo);
                        fileAcl.RemoveAccessRule(readDeny);
                        FileSystemAclExtensions.SetAccessControl(deniedSettingsInfo, fileAcl);
                    }
                }
                if (denyApplied)
                {
                    blind.Set("volume", "0");
                    bool blindSaved = blind.Save();
                    var deniedNow = new CompanionHost.ModuleSettings(deniedFile);
                    ok &= Check(sb, "host-a11y: settings: an inaccessible settings.json counts as a failed load (File.Exists while denied " + existsWhileDenied +
                        ", saved " + blindSaved + ", theme " + deniedNow.Get("theme", "<gone>") + ")",
                        !existsWhileDenied && blindSaved && deniedNow.Get("theme", "") == "dark" && deniedNow.Get("volume", "") == "0");
                }

                // H-6: a healthy file held open by someone sharing Delete but not Read cannot be read at save time, which says
                // nothing about its content: it is left exactly where it is, never moved aside as damaged.
                string heldDir = Path.Combine(root, "held");
                Directory.CreateDirectory(heldDir);
                string heldFile = Path.Combine(heldDir, "settings.json");
                File.WriteAllText(heldFile, twinDamage);
                var heldHandle = new CompanionHost.ModuleSettings(heldFile);
                const string heldHealthy = @"{""volume"":""6""}";
                File.WriteAllText(heldFile, heldHealthy);
                heldHandle.Set("volume", "2");
                bool heldSaved;
                using (new FileStream(heldFile, FileMode.Open, FileAccess.Read, FileShare.Delete)) heldSaved = heldHandle.Save();
                ok &= Check(sb, "host-a11y: settings: a healthy file that cannot be opened at save time is left in place (saved " + heldSaved + ", " +
                    Directory.GetFiles(heldDir).Length + " file(s))",
                    !heldSaved && Directory.GetFiles(heldDir).Length == 1 && File.ReadAllText(heldFile) == heldHealthy);

                // H-9: a repaired handle (its damaged file set aside and a new one written) is an ordinary handle again: its
                // guard is off and its next Save writes as any other does.
                string repairDir = Path.Combine(root, "repair");
                Directory.CreateDirectory(repairDir);
                string repair = Path.Combine(repairDir, "settings.json");
                File.WriteAllText(repair, twinDamage);
                var repaired2 = new CompanionHost.ModuleSettings(repair);
                repaired2.Set("one", "1");
                bool repairSaved = repaired2.Save();
                bool guardAfterRepair = repaired2.LoadFailedForSelfTest;
                repaired2.Set("two", "2");
                bool laterSaved = repaired2.Save();
                var repairNow = new CompanionHost.ModuleSettings(repair);
                ok &= Check(sb, "host-a11y: settings: a repaired handle saves again (saved " + repairSaved + "/" + laterSaved + ", guard after the repair " +
                    guardAfterRepair + ", kept " + Directory.GetFiles(repairDir, "settings.json.corrupt-*").Length + ")",
                    repairSaved && laterSaved && !guardAfterRepair && repairNow.Get("one", "") == "1" && repairNow.Get("two", "") == "2" &&
                    Directory.GetFiles(repairDir, "settings.json.corrupt-*").Length == 1);

                // H-11: a failed-load handle whose file is gone by save time writes a new one; nothing is set aside.
                string goneDir = Path.Combine(root, "gone");
                Directory.CreateDirectory(goneDir);
                string gone = Path.Combine(goneDir, "settings.json");
                File.WriteAllText(gone, twinDamage);
                var orphan = new CompanionHost.ModuleSettings(gone);
                File.Delete(gone);
                orphan.Set("volume", "3");
                bool goneSaved = orphan.Save();
                ok &= Check(sb, "host-a11y: settings: a failed-load handle whose file is gone writes a new one (saved " + goneSaved + ")",
                    goneSaved && File.Exists(gone) && new CompanionHost.ModuleSettings(gone).Get("volume", "") == "3" &&
                    Directory.GetFiles(goneDir, "settings.json.corrupt-*").Length == 0);

                // H-12: a damaged file that cannot be moved aside (held by someone sharing Read but not Delete) is not written over.
                // The write seam releases the holder and then writes for real, so a save that went on to write after a failed move
                // WOULD succeed and lose the damaged bytes; the correct code never reaches the write. Then, released, the next
                // save sets it aside and writes.
                string stuckDir = Path.Combine(root, "stuck");
                Directory.CreateDirectory(stuckDir);
                string stuck = Path.Combine(stuckDir, "settings.json");
                File.WriteAllText(stuck, twinDamage);
                var stuckHandle = new CompanionHost.ModuleSettings(stuck);
                stuckHandle.Set("volume", "9");
                FileStream stuckHolder = new FileStream(stuck, FileMode.Open, FileAccess.Read, FileShare.Read);
                bool stuckSaved, wroteDespiteFailedMove = false;
                CompanionHost.ModuleSettings.WriteForSelfTest = delegate(string p, string json)
                {
                    wroteDespiteFailedMove = true;
                    if (stuckHolder != null) { stuckHolder.Dispose(); stuckHolder = null; }
                    return DesktopAICompanion.ModuleKit.AtomicFile.TryWriteAllText(p, json, null);
                };
                try { stuckSaved = stuckHandle.Save(); }
                finally
                {
                    CompanionHost.ModuleSettings.WriteForSelfTest = null;
                    if (stuckHolder != null) { stuckHolder.Dispose(); stuckHolder = null; }
                }
                bool inPlace = File.ReadAllText(stuck) == twinDamage && Directory.GetFiles(stuckDir, "settings.json.corrupt-*").Length == 0;
                bool releasedSaved = stuckHandle.Save();
                string[] stuckKept = Directory.GetFiles(stuckDir, "settings.json.corrupt-*");
                ok &= Check(sb, "host-a11y: settings: a failed move writes nothing (held: saved " + stuckSaved + ", wrote " + wroteDespiteFailedMove +
                    ", in place " + inPlace + "; released: saved " + releasedSaved + ", kept " + stuckKept.Length + ")",
                    !stuckSaved && !wroteDespiteFailedMove && inPlace && releasedSaved && stuckKept.Length == 1 &&
                    File.ReadAllText(stuckKept[0]) == twinDamage && new CompanionHost.ModuleSettings(stuck).Get("volume", "") == "9");

                string healthyDir = Path.Combine(root, "healthy");
                Directory.CreateDirectory(healthyDir);
                string healthy = Path.Combine(healthyDir, "settings.json");
                File.WriteAllText(healthy, @"{""mode"":""dark""}");
                var kept2 = new CompanionHost.ModuleSettings(healthy);
                kept2.Set("size", "2");
                bool healthySaved = kept2.Save();
                var back = new CompanionHost.ModuleSettings(healthy);
                string[] beside = Directory.GetFiles(healthyDir);
                ok &= Check(sb, "host-a11y: settings: WITNESS a healthy settings.json round-trips and nothing appears beside it (" + beside.Length + " file(s))",
                    healthySaved && back.Get("mode", "") == "dark" && back.Get("size", "") == "2" && beside.Length == 1);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (module settings safety): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (held != null) { try { held.Dispose(); } catch { } }
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// A removal whose folder is LOCKED stays marked, is reported back for the loader to skip, and goes on
        /// a later launch once the lock is gone (F352). The marker used to be deleted whatever happened, so the
        /// uninstall was lost and the half-deleted folder loaded again. Driven on throwaway roots with a held
        /// file handle standing in for the sibling instance or indexer that holds the DLL.
        /// </summary>
        private static bool PendingRemovalRetry(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-removal");
            bool ok = true;
            FileStream held = null;
            try
            {
                string modulesRoot = Path.Combine(root, "modules");
                string dataRoot = Path.Combine(root, "data", "modules");
                string marker = Path.Combine(root, "pending-module-removals.txt");
                string locked = Path.Combine(modulesRoot, "lockedmod");
                string free = Path.Combine(modulesRoot, "freemod");
                Directory.CreateDirectory(locked);
                Directory.CreateDirectory(free);
                File.WriteAllText(Path.Combine(locked, "Locked.dll"), "not an assembly");
                File.WriteAllText(Path.Combine(free, "Free.dll"), "not an assembly");
                Directory.CreateDirectory(Path.Combine(dataRoot, "lockedmod"));
                File.WriteAllText(Path.Combine(dataRoot, "lockedmod", "settings.json"), "kept until the module goes");
                Directory.CreateDirectory(Path.Combine(dataRoot, "freemod"));
                PendingModuleRemovals.MarkForRemoval("lockedmod", marker);
                PendingModuleRemovals.MarkForRemoval("freemod", marker);
                held = new FileStream(Path.Combine(locked, "Locked.dll"), FileMode.Open, FileAccess.Read, FileShare.None);

                // The staging folder's copies of an uninstalled module go with it (RA-295). A .replaced that
                // Swap's swallowed post-swap delete stranded outlived the uninstall on every launch, because
                // SweepStrands keeps a .replaced whose install folder is gone. An unrelated id's copy stays.
                string stagingRoot = Path.Combine(root, "module-staging");
                string freeReplaced = PendingModuleUpdates.ReplacedDirectory("freemod", stagingRoot);
                string freeStaged = PendingModuleUpdates.StagedDirectory("freemod", stagingRoot);
                string otherReplaced = PendingModuleUpdates.ReplacedDirectory("othermod", stagingRoot);
                Directory.CreateDirectory(freeReplaced);
                File.WriteAllText(Path.Combine(freeReplaced, "Free.dll"), "previous copy");
                Directory.CreateDirectory(freeStaged);
                File.WriteAllText(Path.Combine(freeStaged, "Free.dll"), "half-unpacked");
                Directory.CreateDirectory(otherReplaced);
                File.WriteAllText(Path.Combine(otherReplaced, "Other.dll"), "somebody else's previous copy");

                IReadOnlyList<string> unfinished = PendingModuleRemovals.ProcessPending(
                    modulesRoot, marker, dataRoot, stagingRoot, s => sb.AppendLine("  " + s));
                ok &= Check(sb, "removal: the unlocked module is removed, install folder and data folder both",
                    !Directory.Exists(free) && !Directory.Exists(Path.Combine(dataRoot, "freemod")));
                ok &= Check(sb, "removal: the uninstalled module's .replaced and .staged copies leave the staging folder with it",
                    !Directory.Exists(freeReplaced) && !Directory.Exists(freeStaged));
                ok &= Check(sb, "removal: WITNESS an unrelated module's previous copy in the staging folder is left alone",
                    Directory.Exists(otherReplaced));
                ok &= Check(sb, "removal: the locked module is reported back as unfinished",
                    unfinished.Count == 1 && string.Equals(unfinished[0], "lockedmod", StringComparison.OrdinalIgnoreCase));
                ok &= Check(sb, "removal: the locked module stays marked, and only it",
                    File.Exists(marker) && MarkerIdsForSelfTest(marker) == "lockedmod");
                ok &= Check(sb, "removal: a locked install folder keeps the module's data folder, so its settings survive the retry",
                    File.Exists(Path.Combine(dataRoot, "lockedmod", "settings.json")));

                // The loader is told, and skips the folder with a reason instead of loading and locking what
                // is left of it. WITNESS: not told, the same folder is tried and fails for its own reason.
                using (var loader = new ModuleHost())
                {
                    int loaded = loader.LoadFrom(modulesRoot, new RecordingHost(), delegate { }, unfinished);
                    ModuleLoadFailure skipped = null;
                    foreach (ModuleLoadFailure f in loader.Failures)
                        if (string.Equals(f.Id, "lockedmod", StringComparison.OrdinalIgnoreCase)) skipped = f;
                    ok &= Check(sb, "removal: the loader does not load a folder whose removal is pending, and records why",
                        loaded == 0 && skipped != null && skipped.Reason.Contains("still being removed") && !skipped.NeedsNewerHost);
                }
                using (var loader = new ModuleHost())
                {
                    loader.LoadFrom(modulesRoot, new RecordingHost(), delegate { });
                    ModuleLoadFailure tried = loader.Failures.Count == 1 ? loader.Failures[0] : null;
                    ok &= Check(sb, "removal: WITNESS a loader NOT told about the removal tries the folder and fails for its own reason",
                        tried != null && !tried.Reason.Contains("still being removed"));
                }

                held.Dispose();
                held = null;
                unfinished = PendingModuleRemovals.ProcessPending(modulesRoot, marker, dataRoot, stagingRoot, s => sb.AppendLine("  " + s));
                ok &= Check(sb, "removal: once the lock is gone the retry removes it, data folder too, and clears the marker",
                    unfinished.Count == 0 && !Directory.Exists(locked) &&
                    !Directory.Exists(Path.Combine(dataRoot, "lockedmod")) && !File.Exists(marker));

                // A marker write that fails THROWS (RA-296): MarkForRemoval, Unmark and MarkForUpdate swallowed
                // it, so the Modules pane announced the uninstall or update, prompted for the restart, and the
                // user's one action vanished. A marker FILE marked read-only reads and cannot be written, on any
                // box; the pane's existing "Couldn't uninstall/update" handlers are what catch it. (This was a
                // directory at the marker's path until N-codex-review-01: a directory is an unreadable marker now,
                // which throws at the READ, before the write these lines are about is reached.)
                string unwritable = Path.Combine(root, "marker-that-is-read-only.txt");
                File.WriteAllLines(unwritable, new[] { "kept" });
                File.SetAttributes(unwritable, FileAttributes.ReadOnly);
                bool removalThrew = false, updateThrew = false, unmarkThrew = false;
                try
                {
                    try { PendingModuleRemovals.MarkForRemoval("doomed", unwritable); } catch (Exception) { removalThrew = true; }
                    try { PendingModuleUpdates.MarkForUpdate("doomed", unwritable); } catch (Exception) { updateThrew = true; }
                    // Unmark rewrites only when the id was present. This marker names "kept", so "stale" is absent and
                    // Unmark returns before any write: the throwing write is Unmark's WriteIds too, asserted through
                    // MarkForRemoval above, and this early return is the WITNESS that an id nobody marked costs nothing.
                    try { PendingModuleRemovals.Unmark("stale", unwritable); }
                    catch (Exception) { unmarkThrew = true; }
                }
                finally { File.SetAttributes(unwritable, FileAttributes.Normal); }
                ok &= Check(sb, "removal: a removal marker that cannot be written throws instead of reporting success",
                    removalThrew);
                ok &= Check(sb, "update: an update marker that cannot be written throws instead of reporting success",
                    updateThrew);
                ok &= Check(sb, "removal: WITNESS Unmark of an id no readable marker names is a quiet no-op", !unmarkThrew);
                ok &= Check(sb, "removal: WITNESS a writable marker path still records the id",
                    MarkThenRead("witness", Path.Combine(root, "writable-marker.txt")));

                // A reinstall or update of the same id forgets the pending removal, or removals -- which run
                // first on the next launch -- would delete what the user just put back.
                PendingModuleRemovals.MarkForRemoval("again", marker);
                PendingModuleRemovals.MarkForRemoval("other", marker);
                PendingModuleRemovals.Unmark("again", marker);
                ok &= Check(sb, "removal: Unmark forgets one id and keeps the rest",
                    File.Exists(marker) && MarkerIdsForSelfTest(marker) == "other");
                PendingModuleRemovals.Unmark("other", marker);
                ok &= Check(sb, "removal: Unmark of the last id removes the marker file", !File.Exists(marker));

                // AN UNREADABLE REMOVAL MARKER (N-host-runtime-01), the update marker's held-file shape in
                // PendingUpdateSwap, whose WITNESS proves on this box that such a hold refuses a read and lets a
                // write through. MarkForRemoval took a held marker for an empty one and rewrote it with the one new
                // id, dropping every uninstall marked before it. Each step below starts from the same two earlier
                // uninstalls, so one broken rule fails its own line and not the steps after it: a launch removes
                // nothing, rewrites nothing and does not throw, and IsMarked answers false; the mark throws after
                // its re-reads and the earlier ids survive; Unmark throws rather than guess whether the marker
                // names its id; a hold released at the first re-read loses nothing; readable, nothing is re-read.
                string removalHeld = Path.Combine(root, "pending-module-removals-write-held.txt");
                string[] earlierRemovals = { "first", "second" };
                string heldModule = Path.Combine(modulesRoot, "first");
                Directory.CreateDirectory(heldModule);
                File.WriteAllText(Path.Combine(heldModule, "First.dll"), "not an assembly");

                File.WriteAllLines(removalHeld, earlierRemovals);
                bool heldIsMarked = true, heldLaunchThrew = false;
                IReadOnlyList<string> heldLaunch = null;
                using (new FileStream(removalHeld, FileMode.Open, FileAccess.Read, FileShare.Write))
                {
                    heldIsMarked = PendingModuleRemovals.IsMarked("first", removalHeld);
                    try { heldLaunch = PendingModuleRemovals.ProcessPending(modulesRoot, removalHeld, dataRoot, stagingRoot, s => sb.AppendLine("  " + s)); }
                    catch (Exception) { heldLaunchThrew = true; }
                }
                ok &= Check(sb, "removal: a launch that cannot read the removal marker removes nothing, rewrites nothing and does not throw",
                    !heldLaunchThrew && heldLaunch != null && heldLaunch.Count == 0 && Directory.Exists(heldModule) &&
                    MarkerIdsForSelfTest(removalHeld) == "first,second");
                ok &= Check(sb, "removal: an unreadable removal marker answers not marked", !heldIsMarked);
                ok &= Check(sb, "removal: WITNESS the same removal marker readable answers marked for an id it names",
                    PendingModuleRemovals.IsMarked("first", removalHeld));

                // The locked read's own refusal (round 3). The launch's readability probe, before its lease, answers every
                // hold made before the launch (the check above), so the null check after the locked read was reachable only
                // by a hold that starts in between: here it starts under the lease, through the seam, after the probe found
                // the marker readable. The launch must still remove nothing, rewrite nothing and not throw.
                FileStream lateHold = null;
                bool lateLaunchThrew = false;
                IReadOnlyList<string> lateLaunch = null;
                PendingModuleRemovals.UnderLaunchLeaseForSelfTest = path =>
                    lateHold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Write);
                try { lateLaunch = PendingModuleRemovals.ProcessPending(modulesRoot, removalHeld, dataRoot, stagingRoot, s => sb.AppendLine("  " + s)); }
                catch (Exception) { lateLaunchThrew = true; }
                finally
                {
                    PendingModuleRemovals.UnderLaunchLeaseForSelfTest = null;
                    if (lateHold != null) lateHold.Dispose();
                }
                ok &= Check(sb, "removal: a marker that turns unreadable under the launch's lease, after its probe, removes nothing, rewrites nothing and does not throw (round 3; held " +
                    (lateHold != null) + ", threw " + lateLaunchThrew + ", unfinished " + (lateLaunch == null ? "null" : lateLaunch.Count.ToString()) + ")",
                    lateHold != null && !lateLaunchThrew && lateLaunch != null && lateLaunch.Count == 0 && Directory.Exists(heldModule) &&
                    MarkerIdsForSelfTest(removalHeld) == "first,second");

                File.WriteAllLines(removalHeld, earlierRemovals);
                bool removalHeldThrew = false;
                int removalReReads = 0;
                // ...and writes nothing. Since marathon 1201 round 4 a write is a replace, which this hold refuses as well, so a
                // mark that read the held marker as empty and wrote over it would also throw and leave it as it was (round 5
                // measured the guard surviving that way). The round-4 seam records any write that starts; it never throws here.
                bool removalHeldWrote = false;
                PendingModuleRemovals.PartWayThroughWriteForSelfTest = delegate { removalHeldWrote = true; };
                try
                {
                    using (new FileStream(removalHeld, FileMode.Open, FileAccess.Read, FileShare.Write))
                    {
                        try { PendingModuleRemovals.MarkForRemoval("third", removalHeld, delegate { removalReReads++; }); }
                        catch (IOException) { removalHeldThrew = true; }
                    }
                }
                finally { PendingModuleRemovals.PartWayThroughWriteForSelfTest = null; }
                ok &= Check(sb, "removal: marking onto a removal marker that cannot be read throws and keeps the uninstalls marked before it, marker=" + MarkerIdsForSelfTest(removalHeld) +
                    ", wrote " + removalHeldWrote,
                    removalHeldThrew && !removalHeldWrote && MarkerIdsForSelfTest(removalHeld) == "first,second");
                ok &= Check(sb, "removal: an unreadable removal marker is read again before the mark gives up, re-reads=" + removalReReads,
                    removalReReads == PendingModuleUpdates.MarkerReReads);

                File.WriteAllLines(removalHeld, earlierRemovals);
                bool unmarkHeldThrew = false;
                using (new FileStream(removalHeld, FileMode.Open, FileAccess.Read, FileShare.Write))
                {
                    try { PendingModuleRemovals.Unmark("first", removalHeld, delegate { }); }
                    catch (IOException) { unmarkHeldThrew = true; }
                }
                ok &= Check(sb, "removal: Unmark of a removal marker that cannot be read throws instead of leaving its uninstall in place unseen, marker=" + MarkerIdsForSelfTest(removalHeld),
                    unmarkHeldThrew && MarkerIdsForSelfTest(removalHeld) == "first,second");

                File.WriteAllLines(removalHeld, earlierRemovals);
                FileStream removalTransient = new FileStream(removalHeld, FileMode.Open, FileAccess.Read, FileShare.Write);
                int removalTransientReReads = 0;
                try
                {
                    PendingModuleRemovals.MarkForRemoval("third", removalHeld, delegate
                    {
                        removalTransientReReads++;
                        if (removalTransient != null) { removalTransient.Dispose(); removalTransient = null; }
                    });
                }
                catch (IOException) { }
                finally { if (removalTransient != null) removalTransient.Dispose(); }
                ok &= Check(sb, "removal: a hold on the removal marker that ends before a re-read loses nothing, marker=" + MarkerIdsForSelfTest(removalHeld),
                    removalTransientReReads == 1 && MarkerIdsForSelfTest(removalHeld) == "first,second,third");

                File.WriteAllLines(removalHeld, earlierRemovals);
                int removalReadableReReads = 0;
                PendingModuleRemovals.MarkForRemoval("fourth", removalHeld, delegate { removalReadableReReads++; });
                ok &= Check(sb, "removal: WITNESS a readable removal marker is marked on the first read, with no re-read",
                    removalReadableReReads == 0 && MarkerIdsForSelfTest(removalHeld) == "first,fourth,second");
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (pending removal retry): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (held != null) { try { held.Dispose(); } catch { } }
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// A MARKER THIS ACCOUNT CANNOT PROBE IS UNREADABLE, NOT ABSENT (N-codex-review-01, lane feature/followups2). Both
        /// markers' ReadIds began with File.Exists, which answers false for a file whose attributes are refused as well as
        /// for one that is not there, so such a marker read as "nothing pending". The shape is a real deny ACL on this
        /// process's own account, on a scratch folder it created and owns, inherited by the two markers in it and removed in
        /// finally: read-data and read-attributes refused, which defeats the probe (GetFileAttributesEx and the
        /// FindFirstFile it falls back on). Every open of such a file is refused, a write's included (CreateFile asks for
        /// the attributes too), so the defect shows where the code reads and does not write: Unmark returned quietly over
        /// an uninstall it could not see, a launch said nothing about the removal marker, and a launch swept a marked update
        /// payload past the age limit as abandoned. The WITNESS proves the deny defeats File.Exists on this box before any
        /// line relies on it; a deny that cannot be set is said as DEGRADED, and the axis is then not exercised.
        /// </summary>
        private static bool UnprobeableMarkers(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-marker-unprobeable");
            bool ok = true;
            DirectoryInfo deniedInfo = null;
            System.Security.AccessControl.FileSystemAccessRule denyRule = null;
            try
            {
                string denied = Path.Combine(root, "denied");
                string modulesRoot = Path.Combine(root, "modules");
                string dataRoot = Path.Combine(root, "data", "modules");
                string stagingRoot = Path.Combine(root, "module-staging");
                Directory.CreateDirectory(denied);
                string removalMarker = Path.Combine(denied, "pending-module-removals.txt");
                string updateMarker = Path.Combine(denied, "pending-module-updates.txt");
                File.WriteAllLines(removalMarker, new[] { "first", "second" });
                File.WriteAllLines(updateMarker, new[] { "marked" });
                // Each marker's lock lease file is there too, as after any earlier launch (CrossSessionLock leaves it): under
                // the deny it cannot be opened, so each lock is unusable without being held by anyone (F-A57). Without them
                // a lock taken here would CREATE its lease file, which the deny does not stop, and the case would not arise.
                File.WriteAllText(removalMarker + ".lock", "");
                File.WriteAllText(updateMarker + ".lock", "");
                // A module the removal marker names, and an installed module whose verified update the update marker names,
                // staged longer ago than the age limit: what an "empty" update marker lets the strand sweep delete.
                string firstModule = Path.Combine(modulesRoot, "first");
                Directory.CreateDirectory(firstModule);
                File.WriteAllText(Path.Combine(firstModule, "First.dll"), "not an assembly");
                string markedModule = Path.Combine(modulesRoot, "marked");
                Directory.CreateDirectory(markedModule);
                File.WriteAllText(Path.Combine(markedModule, "Marked.dll"), "old");
                string markedPayload = PendingModuleUpdates.PrepareStagingDirectory("marked", stagingRoot);
                File.WriteAllText(Path.Combine(markedPayload, "Marked.dll"), "retrying");
                Directory.SetLastWriteTimeUtc(markedPayload, DateTime.UtcNow - PendingModuleUpdates.AbandonedStagingAge - TimeSpan.FromMinutes(5));

                bool aclApplied = false;
                try
                {
                    deniedInfo = new DirectoryInfo(denied);
                    System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(deniedInfo);
                    denyRule = new System.Security.AccessControl.FileSystemAccessRule(
                        System.Security.Principal.WindowsIdentity.GetCurrent().User,
                        System.Security.AccessControl.FileSystemRights.ReadData | System.Security.AccessControl.FileSystemRights.ReadAttributes,
                        System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                        System.Security.AccessControl.PropagationFlags.None,
                        System.Security.AccessControl.AccessControlType.Deny);
                    acl.AddAccessRule(denyRule);
                    FileSystemAclExtensions.SetAccessControl(deniedInfo, acl);
                    aclApplied = true;
                }
                catch (Exception aclException)
                {
                    denyRule = null;
                    sb.AppendLine("NOTE: DEGRADED: this account could not be denied a scratch folder's read access (" +
                        aclException.GetType().Name + "), so a marker that cannot be probed was NOT exercised");
                }
                if (aclApplied)
                {
                    bool readRefused = false;
                    try { File.ReadAllLines(removalMarker); } catch (UnauthorizedAccessException) { readRefused = true; }
                    bool probeDefeated = !File.Exists(removalMarker) && !File.Exists(updateMarker) && readRefused;
                    bool unmarkThrew = false;
                    try { PendingModuleRemovals.Unmark("first", removalMarker, delegate { }); }
                    catch (IOException) { unmarkThrew = true; }
                    var removalLaunch = new List<string>();
                    IReadOnlyList<string> unfinished = PendingModuleRemovals.ProcessPending(
                        modulesRoot, removalMarker, dataRoot, stagingRoot, delegate (string line) { removalLaunch.Add(line); });
                    var updateLaunch = new List<string>();
                    PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, updateMarker, delegate (string line) { updateLaunch.Add(line); });
                    bool payloadSurvived = Directory.Exists(markedPayload);

                    // The deny goes BEFORE the lines are judged, so the WITNESSes below read the markers as they are.
                    System.Security.AccessControl.DirectorySecurity lifted = FileSystemAclExtensions.GetAccessControl(deniedInfo);
                    lifted.RemoveAccessRule(denyRule);
                    FileSystemAclExtensions.SetAccessControl(deniedInfo, lifted);
                    denyRule = null;

                    ok &= Check(sb, "marker: WITNESS a marker in a folder that refuses this account its attributes is there, yet File.Exists answers false and a read is refused",
                        probeDefeated && File.Exists(removalMarker) && File.Exists(updateMarker));
                    ok &= Check(sb, "removal: Unmark of a removal marker this account cannot probe throws instead of answering that nothing is pending",
                        unmarkThrew);
                    ok &= Check(sb, "removal: a launch whose removal marker cannot be probed says it could not be read and removes nothing, said=" +
                        string.Join(" | ", removalLaunch),
                        unfinished.Count == 0 && Directory.Exists(firstModule) && removalLaunch.Count == 1 &&
                        removalLaunch[0].StartsWith("the removal marker could not be read", StringComparison.Ordinal));
                    ok &= Check(sb, "update: a launch whose update marker cannot be probed sweeps nothing, so a marked payload past the age limit survives, said=" +
                        string.Join(" | ", updateLaunch),
                        payloadSurvived && updateLaunch.Count == 1 &&
                        updateLaunch[0].StartsWith("the update marker could not be read", StringComparison.Ordinal));
                    ok &= Check(sb, "removal: WITNESS the removal marker still names both uninstalls once it can be read, marker=" + MarkerIdsForSelfTest(removalMarker),
                        MarkerIdsForSelfTest(removalMarker) == "first,second");
                    PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, updateMarker, delegate { });
                    ok &= Check(sb, "update: WITNESS once the update marker can be read the same payload is applied, not swept",
                        File.ReadAllText(Path.Combine(markedModule, "Marked.dll")) == "retrying" && !File.Exists(updateMarker));
                }
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (unprobeable markers): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (denyRule != null && deniedInfo != null)
                {
                    try
                    {
                        System.Security.AccessControl.DirectorySecurity restore = FileSystemAclExtensions.GetAccessControl(deniedInfo);
                        restore.RemoveAccessRule(denyRule);
                        FileSystemAclExtensions.SetAccessControl(deniedInfo, restore);
                    }
                    catch (Exception restoreFailure) { sb.AppendLine("NOTE: the scratch folder's deny could not be lifted (" + restoreFailure.GetType().Name + ")"); }
                }
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// AN EMPTIED MARKER THIS ACCOUNT CANNOT PROBE IS DELETED OR REFUSED, NEVER LEFT IN SILENCE (N-followups2-01, the
        /// write half of N-codex-review-01). WriteIds deleted an emptied removal marker only after File.Exists, which answers
        /// false for a file whose attributes are refused, so the marker stayed, still naming the uninstalls just finished,
        /// and the call returned as if it had deleted it. The same deny as UnprobeableMarkers (read-data and read-attributes
        /// on a scratch folder this process owns, lifted in finally); the WITNESS proves the probe is defeated first. The
        /// delete itself may succeed or be refused on this box; either is an answer, and only the quiet return is wrong.
        /// </summary>
        private static bool EmptiedUnprobeableMarker(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-marker-emptied");
            bool ok = true;
            DirectoryInfo deniedInfo = null;
            System.Security.AccessControl.FileSystemAccessRule denyRule = null;
            try
            {
                string denied = Path.Combine(root, "denied");
                Directory.CreateDirectory(denied);
                string removalMarker = Path.Combine(denied, "pending-module-removals.txt");
                File.WriteAllLines(removalMarker, new[] { "finished" });
                bool existedBefore = File.Exists(removalMarker);
                bool aclApplied = false;
                try
                {
                    deniedInfo = new DirectoryInfo(denied);
                    System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(deniedInfo);
                    denyRule = new System.Security.AccessControl.FileSystemAccessRule(
                        System.Security.Principal.WindowsIdentity.GetCurrent().User,
                        System.Security.AccessControl.FileSystemRights.ReadData | System.Security.AccessControl.FileSystemRights.ReadAttributes,
                        System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                        System.Security.AccessControl.PropagationFlags.None,
                        System.Security.AccessControl.AccessControlType.Deny);
                    acl.AddAccessRule(denyRule);
                    FileSystemAclExtensions.SetAccessControl(deniedInfo, acl);
                    aclApplied = true;
                }
                catch (Exception aclException)
                {
                    denyRule = null;
                    sb.AppendLine("NOTE: DEGRADED: this account could not be denied a scratch folder's read access (" +
                        aclException.GetType().Name + "), so an emptied marker that cannot be probed was NOT exercised");
                }
                if (aclApplied)
                {
                    bool probeDefeated = !File.Exists(removalMarker);
                    string outcome;
                    try { PendingModuleRemovals.WriteIds(removalMarker, new string[0]); outcome = "returned"; }
                    catch (UnauthorizedAccessException) { outcome = "refused"; }
                    catch (IOException) { outcome = "refused"; }

                    System.Security.AccessControl.DirectorySecurity lifted = FileSystemAclExtensions.GetAccessControl(deniedInfo);
                    lifted.RemoveAccessRule(denyRule);
                    FileSystemAclExtensions.SetAccessControl(deniedInfo, lifted);
                    denyRule = null;
                    bool stillThere = File.Exists(removalMarker);

                    ok &= Check(sb, "marker: WITNESS an emptied removal marker in a folder that refuses this account its attributes is there, yet File.Exists answers false",
                        existedBefore && probeDefeated);
                    ok &= Check(sb, "removal: emptying a removal marker this account cannot probe deletes it or throws, never returns with it in place (" +
                        outcome + ", " + (stillThere ? "marker kept" : "marker gone") + ")",
                        (outcome == "returned" && !stillThere) || (outcome == "refused" && stillThere));
                }
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (emptied unprobeable marker): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (denyRule != null && deniedInfo != null)
                {
                    try
                    {
                        System.Security.AccessControl.DirectorySecurity restore = FileSystemAclExtensions.GetAccessControl(deniedInfo);
                        restore.RemoveAccessRule(denyRule);
                        FileSystemAclExtensions.SetAccessControl(deniedInfo, restore);
                    }
                    catch (Exception restoreFailure) { sb.AppendLine("NOTE: the scratch folder's deny could not be lifted (" + restoreFailure.GetType().Name + ")"); }
                }
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// A module whose Init throws AFTER contributing holds nothing in the host afterwards (F344): its tray
        /// items, pane and event subscriptions are rolled back, not left live behind a "failed to load" row.
        /// Against the REAL CompanionHost, because the ledger lives there; the bundled test module throws on
        /// a switch this probe sets for one load. The healthy load first is the witness that the zeros mean
        /// "rolled back" and not "never registered".
        /// </summary>
        private static bool InitRollback(StringBuilder sb, string modulesRoot)
        {
            string bundled = Path.Combine(modulesRoot, "testmodule");
            if (!Directory.Exists(bundled))
            {
                sb.AppendLine("SKIP: no bundled test module for the Init rollback");
                return true;
            }
            const string Switch = "DESKTOP_AI_COMPANION_TESTMODULE_THROW_IN_INIT";   // TestModule.ThrowInInitSwitch
            string root = SelfTestScratch.Create("module-rollback");
            string previous = Environment.GetEnvironmentVariable(Switch);
            bool ok = true;
            try
            {
                SelfTestScratch.CopyTree(bundled, Path.Combine(root, "testmodule"));

                var healthy = new CompanionHost(null);
                using (var loader = new ModuleHost())
                {
                    int loaded = loader.LoadFrom(root, healthy, delegate { });
                    ok &= Check(sb, "rollback: WITNESS a healthy Init contributes tray items, a pane and a subscription",
                        loaded == 1 && healthy.TrayItems.Count >= 1 && healthy.OptionsPanes.Count == 1 &&
                        healthy.LifecycleSubscriberCount >= 1);
                    // The test module subscribes to CompanionPoked and to CredentialChanged (the 2026-10-29 audit,
                    // A-host-04), so both are in the count the rollback check below reads as zero.
                    ok &= Check(sb, "audit-host: rollback: WITNESS a healthy Init's CredentialChanged subscription is counted (" +
                        healthy.LifecycleSubscriberCount + " subscribers)", healthy.LifecycleSubscriberCount >= 2);
                    ok &= Check(sb, "w4-host-1: rollback: WITNESS a healthy Init's CredentialChanged handler has its module recorded (" +
                        healthy.CredentialHandlerOwnerCount + " owners)", healthy.CredentialHandlerOwnerCount >= 1);
                    loader.ShutdownAll(delegate { });
                }

                const string infoSwitch = "DESKTOP_AI_COMPANION_TESTMODULE_INFO_AFTER_INIT_THROWS";
                string previousInfo = Environment.GetEnvironmentVariable(infoSwitch);
                try
                {
                    Environment.SetEnvironmentVariable(infoSwitch, "1");
                    var owner = new CompanionHost(null);
                    var lines = new List<string>();
                    using (var loader = new ModuleHost { DataRootForSelfTest = Path.Combine(root, "module-data") })
                    {
                        int loaded = loader.LoadFrom(root, owner, lines.Add);
                        bool getterStopped = false;
                        if (loader.Modules.Count == 1)
                        {
                            try { _ = loader.Modules[0].Info; }
                            catch (InvalidOperationException ex) { getterStopped = ex.Message == "self-test: module Info stopped after Init"; }
                        }
                        ok &= Check(sb, "F-B2 MODULE_INFO_ADMISSION_SNAPSHOT", loaded == 1 && getterStopped && loader.Failures.Count == 0 &&
                            owner.OptionsPanes.Count == 1 && owner.ModuleOwningPane(owner.OptionsPanes[0]) == "testmodule" &&
                            lines.Exists(line => line.StartsWith("module loaded: testmodule 1.0.0", StringComparison.Ordinal)));
                    }
                }
                finally { Environment.SetEnvironmentVariable(infoSwitch, previousInfo); }

                Environment.SetEnvironmentVariable(Switch, "1");
                var failed = new CompanionHost(null);
                using (var loader = new ModuleHost())
                {
                    int loaded = loader.LoadFrom(root, failed, delegate { });
                    ModuleLoadFailure failure = loader.Failures.Count == 1 ? loader.Failures[0] : null;
                    ok &= Check(sb, "rollback: an Init that throws after contributing is reported as a failure, not loaded",
                        loaded == 0 && failure != null && failure.Id == "testmodule" &&
                        failure.Reason.Contains("InvalidOperationException"));
                    ok &= Check(sb, "rollback: ...and the failed module holds no tray item, no pane and no event subscription in the host",
                        failed.TrayItems.Count == 0 && failed.OptionsPanes.Count == 0 && failed.LifecycleSubscriberCount == 0);
                    // The owner map too (N-audit-1106-232): the rollback took the handler off the event but left its owner
                    // recorded, so the map held the failed module's delegate and its load context.
                    ok &= Check(sb, "w4-host-1: rollback: ...and the failed module's CredentialChanged handler is forgotten, not only unsubscribed (" +
                        failed.CredentialHandlerOwnerCount + " owners left)", failed.CredentialHandlerOwnerCount == 0);
                    // The Init window closed properly after the rollback: a pane registered now has no owner.
                    var late = new OptionsPane { Title = "after the failed Init" };
                    failed.AddOptionsPane(late);
                    ok &= Check(sb, "rollback: ...and the Init window is closed, so a later pane is unowned",
                        failed.ModuleOwningPane(late) == null);
                }

                // The ledger also undoes RESPONDERS (RA-281). The checks above read tray items, panes and
                // subscriptions, so deleting the Registrations loop in RollBackModuleInit survived them: the
                // bundled test module registers no responder. Driven through the Init window directly, on the
                // real host, since that is where the ledger lives and what a module's Init would do.
                var probe = new CompanionHost(null);
                probe.BeginModuleInit("rollbackprobe");
                probe.RegisterCompanionPokeResponder("rollbackprobe", 0, delegate { return false; });
                probe.RegisterSpeechResponder("rollbackprobe", 0, delegate { return false; });
                ok &= Check(sb, "rollback: WITNESS a poke responder and a speech responder registered inside the Init window are live",
                    HasResponderModule(probe, "rollbackprobe") && probe.SpeechResponderCountForDiagnostics == 1);
                probe.RollBackModuleInit();
                ok &= Check(sb, "rollback: an Init that throws after registering responders holds none of them afterwards",
                    !HasResponderModule(probe, "rollbackprobe") && probe.SpeechResponderCountForDiagnostics == 0);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (init rollback): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                try { Environment.SetEnvironmentVariable(Switch, previous); } catch { }
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// ---- lane bl/d ---- N-audit-1106-257 (owner decision (b)): the test module twice, in "renamed-testmodule" and in
        /// "testmodule", both declaring "testmodule". The loader walks folders in order, so the renamed copy loads first,
        /// with a log line saying its folder is not named after its id, and the second is refused before Init, keyed by its
        /// own folder and naming the folder that holds the id.
        /// </summary>
        private static bool OneModulePerId(StringBuilder sb, string modulesRoot, string scratch)
        {
            string bundled = Path.Combine(modulesRoot, "testmodule");
            if (!Directory.Exists(bundled))
            {
                sb.AppendLine("SKIP: no bundled test module for the one-id check");
                return true;
            }
            string root = SelfTestScratch.Create("module-one-id");
            bool ok = true;
            try
            {
                SelfTestScratch.CopyTree(bundled, Path.Combine(root, "renamed-testmodule"));
                SelfTestScratch.CopyTree(bundled, Path.Combine(root, "testmodule"));
                var oneIdHost = new RecordingHost { StorageRoot = scratch };
                var lines = new List<string>();
                using (var loader = new ModuleHost())
                {
                    int loaded = loader.LoadFrom(root, oneIdHost, s => lines.Add(s));
                    // The refusal is looked up by its folder, not as the only failure: whether the loader records anything else is
                    // "failures: a healthy load reports none"'s question.
                    ModuleLoadFailure f = null;
                    foreach (ModuleLoadFailure x in loader.Failures) if (x != null && x.Id == "testmodule") f = x;
                    string got = "loaded " + loaded + ", refused " + (f == null ? "(none for the folder testmodule)" : f.Id + ": " + f.Reason);
                    ok &= Check(sb, "one id: a second module declaring an id already loaded is refused, keyed by its folder and naming the " +
                                    "folder that holds the id (" + got + ")",
                        loaded == 1 && f != null && f.Id == "testmodule" &&
                        f.Reason.StartsWith("another module already loaded declares the id 'testmodule': the folder 'renamed-testmodule' loaded first and keeps it", StringComparison.Ordinal));
                    int flagged = 0;
                    foreach (string l in lines) if (l.Contains("module 'testmodule' loads from the folder 'renamed-testmodule', which is not named after its id")) flagged++;
                    ok &= Check(sb, "one id: a module whose folder is not named after its id still loads, and the log says so once (" + flagged + " lines)",
                        loaded >= 1 && flagged == 1);
                }
                // ---- lane bl/d rework (R6) ---- the id kept from admission still refuses a copy after the first module's Info
                // stops answering: a loaded module whose getter now throws holds 'testmodule'. A root of its own, with the one
                // copy: the folders above stay locked by their load contexts until the collector runs.
                string admittedRoot = SelfTestScratch.Create("module-one-id-admitted");
                try
                {
                    SelfTestScratch.CopyTree(bundled, Path.Combine(admittedRoot, "testmodule"));
                    using (var loader = new ModuleHost())
                    {
                        loader.AdmitForSelfTest(new SilencedInfoModule(), "first-copy", "testmodule");
                        int loaded = loader.LoadFrom(admittedRoot, oneIdHost, delegate { });
                        ModuleLoadFailure f = null;
                        foreach (ModuleLoadFailure x in loader.Failures) if (x != null && x.Id == "testmodule") f = x;
                        string got = "loaded " + loaded + ", " + (f == null ? "no refusal" : "refused: " + f.Reason);
                        ok &= Check(sb, "one id: the id a module declared at admission still refuses a copy after its Info getter fails (" + got + ")",
                            loaded == 0 && f != null &&
                            f.Reason.StartsWith("another module already loaded declares the id 'testmodule': the folder 'first-copy' loaded first", StringComparison.Ordinal));
                    }
                }
                finally
                {
                    string admittedDetail;
                    if (!SelfTestScratch.TryRelease(admittedRoot, out admittedDetail))
                        sb.AppendLine("NOTE: scratch left for the next sweep (" + admittedDetail + ")");
                }
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (one id): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// ---- lane bl/d round 2 ---- N-audit-1106-241: a module in the folder "renamed" that declares "declared-mod" keeps its
        /// data under "declared-mod". Its uninstall records the declared id; the next launch's removal deletes that data folder
        /// and hands the id to the grant forgetting, and leaves another module's data alone. WITNESS: with no record (a
        /// marker from before it) only the folder's own data goes, as it did.
        /// </summary>
        private static bool RemovalOfADeclaredId(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-declared-removal");
            bool ok = true;
            try
            {
                string modulesRoot = Path.Combine(root, "modules");
                string dataRoot = Path.Combine(root, "data", "modules");
                string marker = Path.Combine(root, "pending-module-removals.txt");
                foreach (string dir in new[] { Path.Combine(modulesRoot, "renamed"), Path.Combine(modulesRoot, "plain"), Path.Combine(modulesRoot, "unloaded"),
                                               Path.Combine(dataRoot, "renamed"), Path.Combine(dataRoot, "declared-mod"),
                                               Path.Combine(dataRoot, "plain-declared"), Path.Combine(dataRoot, "other-mod"), Path.Combine(dataRoot, "unloaded") })
                    Directory.CreateDirectory(dir);
                foreach (string folder in new[] { "renamed", "plain", "unloaded" })
                    InstallRemovalFixture(modulesRoot, folder);
                // The folder "renamed" declared "declared-mod"; ANOTHER module may declare "renamed" from a folder of its own, so
                // the data under "renamed" is not this removal's to take (revised 2026-11-28).
                PendingModuleRemovals.MarkForRemoval("renamed", "declared-mod", marker);
                bool oneWrite = File.ReadAllText(marker).Contains("renamed\tdeclared-mod") && !File.Exists(marker + ".ids");
                PendingModuleRemovals.MarkForRemoval("plain", marker);   // the folder is the id, as every older app wrote it
                PendingModuleRemovals.MarkForRemoval("unloaded", "", marker);   // not loaded: no identity proved
                var removed = new List<string>();
                PendingModuleRemovals.ProcessPending(modulesRoot, marker, dataRoot, Path.Combine(root, "staging"), delegate { }, removed);
                Func<string, string> dataOf = delegate (string name) { return Directory.Exists(Path.Combine(dataRoot, name)) ? "kept" : "gone"; };
                string got = "declared " + dataOf("declared-mod") + ", folder-named " + dataOf("renamed") + ", unloaded " + dataOf("unloaded") +
                             " (install " + (Directory.Exists(Path.Combine(modulesRoot, "unloaded")) ? "kept" : "gone") + ")" +
                             ", removed [" + string.Join(",", removed.ToArray()) + "], other " + dataOf("other-mod") + ", one write " + oneWrite;
                ok &= Check(sb, "removal: an uninstalled module's data and grant go only under the identity its removal proved, recorded in " +
                                "the same write (declared gone, folder-named kept, unloaded kept (install gone), removed [declared-mod,plain], " +
                                "other kept, one write True expected; got " + got + ")",
                    got == "declared gone, folder-named kept, unloaded kept (install gone), removed [declared-mod,plain], other kept, one write True");
                ok &= Check(sb, "removal: WITNESS a module marked by its folder alone (the folder is its id) removes that folder's data, as before (plain " +
                                dataOf("plain") + ", plain-declared " + dataOf("plain-declared") + ")",
                    !Directory.Exists(Path.Combine(dataRoot, "plain")) && Directory.Exists(Path.Combine(dataRoot, "plain-declared")));

                // ---- round 3 (Codex ff5c1ae9, point 3a) ---- a folder-only line as an older app wrote it for EVERY folder, a
                // renamed one included: it proves no identity. Another module declares the folder's name ("legacy-renamed") and
                // keeps its data and grant; the uninstalled folder itself still goes.
                string legacyMarker = Path.Combine(root, "pending-legacy.txt");
                InstallRemovalFixture(modulesRoot, "legacy-renamed");
                Directory.CreateDirectory(Path.Combine(dataRoot, "legacy-renamed"));
                File.WriteAllText(legacyMarker, "legacy-renamed" + Environment.NewLine);
                var legacyRemoved = new List<string>();
                PendingModuleRemovals.ProcessPending(modulesRoot, legacyMarker, dataRoot, Path.Combine(root, "staging"), delegate { }, legacyRemoved);
                string legacyGot = "install " + (Directory.Exists(Path.Combine(modulesRoot, "legacy-renamed")) ? "kept" : "gone") +
                                   ", survivor's data " + dataOf("legacy-renamed") + ", removed [" + string.Join(",", legacyRemoved.ToArray()) + "]";
                ok &= Check(sb, "removal: a folder-only line from an older app proves no identity, so the folder goes and a survivor declaring its " +
                                "name keeps data and grant (install gone, survivor's data kept, removed [] expected; got " + legacyGot + ")",
                    legacyGot == "install gone, survivor's data kept, removed []");

                // ---- round 3 (point 3b) ---- the identity is the one the loader ADMITTED the module under, never a fresh read
                // of Info: a module admitted from "mover" as "mover-id" whose Info now says "survivor-id" (a survivor's id).
                using (var admitting = new ModuleHost())
                {
                    var mover = new ChangingIdModule { CurrentId = "mover-id" };
                    admitting.AdmitForSelfTest(mover, "mover", "mover-id");
                    mover.CurrentId = "survivor-id";
                    string admitted = admitting.AdmittedIdOf("MOVER");
                    string moverMarker = Path.Combine(root, "pending-mover.txt");
                    InstallRemovalFixture(modulesRoot, "mover");
                    Directory.CreateDirectory(Path.Combine(dataRoot, "mover-id"));
                    Directory.CreateDirectory(Path.Combine(dataRoot, "survivor-id"));
                    PendingModuleRemovals.MarkForRemoval("mover", admitted ?? "", moverMarker);
                    var moverRemoved = new List<string>();
                    PendingModuleRemovals.ProcessPending(modulesRoot, moverMarker, dataRoot, Path.Combine(root, "staging"), delegate { }, moverRemoved);
                    string moverGot = "admitted " + (admitted ?? "none") + ", mover's data " + dataOf("mover-id") + ", survivor's data " +
                                      dataOf("survivor-id") + ", removed [" + string.Join(",", moverRemoved.ToArray()) + "]";
                    ok &= Check(sb, "removal: the identity an uninstall records is the one the loader admitted, not a fresh read of Info (admitted " +
                                    "mover-id, mover's data gone, survivor's data kept, removed [mover-id] expected; got " + moverGot + ")",
                        moverGot == "admitted mover-id, mover's data gone, survivor's data kept, removed [mover-id]");
                }
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (declared removal): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// ---- lane bl/d round 2 ---- N-audit-1106-233 (owner decision (a), revised 2026-11-28): an id outside [A-Za-z0-9_-]
        /// gets a folder of its own, whose name no plain id can have; a plain id keeps its folder; and the old shared folder is
        /// never moved, only named in the log.
        /// </summary>
        private static bool DataFolderPerId(StringBuilder sb)
        {
            bool ok = true;
            string dotted = CompanionHost.SafeId("com.example.x"), underscored = CompanionHost.SafeId("com_example.x");
            ok &= Check(sb, "data folder: a plain id keeps its folder, and two ids the old mapping merged get folders of their own (" +
                            CompanionHost.SafeId("aibrain") + ", " + dotted + ", " + underscored + ")",
                CompanionHost.SafeId("aibrain") == "aibrain" && CompanionHost.SafeId("my-mod_2") == "my-mod_2" &&
                dotted.StartsWith("com_example_x.", StringComparison.Ordinal) && dotted.Length == "com_example_x.".Length + 8 &&
                underscored.StartsWith("com_example_x.", StringComparison.Ordinal) && dotted != underscored &&
                CompanionHost.LegacySafeId("com.example.x") == "com_example_x" &&
                string.Equals(CompanionHost.SafeId("COM.example.x"), dotted, StringComparison.OrdinalIgnoreCase));
            // A hashed name is never a plain id's folder: the plain id that spells the old '-' form is its own folder, and the
            // new name holds a '.', which LegacySafeId maps away, so no id can claim it as its plain folder.
            string lookalike = "com_example_x-" + (dotted.Length > "com_example_x.".Length ? dotted.Substring("com_example_x.".Length) : "");
            ok &= Check(sb, "data folder: a hashed folder name holds a separator no plain id has, so it is never another module's own folder (" +
                            dotted + " vs " + CompanionHost.SafeId(lookalike) + ")",
                CompanionHost.SafeId(lookalike) == lookalike && CompanionHost.LegacySafeId(dotted) != dotted &&
                !string.Equals(CompanionHost.SafeId(lookalike), dotted, StringComparison.OrdinalIgnoreCase));
            string root = SelfTestScratch.Create("module-data-per-id");
            try
            {
                string legacyDir = Path.Combine(root, "com_example_x");
                Directory.CreateDirectory(legacyDir);
                File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "kept");
                var lines = new List<string>();
                // Even with exactly one admitted id mapping to it (the case the dropped move took), the folder stays: a module
                // skipped this launch may own it.
                ModuleHost.NoteLegacyDataFolders(new[] { "com.example.x", "aibrain" }, root, delegate (string l) { lines.Add(l); });
                string got = "legacy " + (File.Exists(Path.Combine(legacyDir, "settings.json")) ? "kept" : "gone") +
                             ", own " + (Directory.Exists(Path.Combine(root, dotted)) ? "made" : "not made") + ", " + lines.Count + " line(s)";
                ok &= Check(sb, "data folder: the old shared folder is never moved, and the log names it for the id that starts fresh " +
                                "(legacy kept, own not made, 1 line(s) expected; got " + got + "; " + string.Join(" | ", lines.ToArray()) + ")",
                    got == "legacy kept, own not made, 1 line(s)" && lines[0].Contains("'com_example_x'") && lines[0].Contains("'" + dotted + "'"));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (data per id): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// A MinHostVersion refusal is keyed by the FOLDER name, as every other failure is (F343). The Modules
        /// pane matches failures to the folders it enumerates, so a refusal filed under Info.Id vanished the
        /// moment the two differed and the row fell back to "restart to activate". The folder is renamed away
        /// from the module's declared id to make the two differ.
        /// </summary>
        private static bool RefusalKeyedByFolder(StringBuilder sb, string modulesRoot, string scratch)
        {
            string bundled = Path.Combine(modulesRoot, "testmodule");
            if (!Directory.Exists(bundled))
            {
                sb.AppendLine("SKIP: no bundled test module for the refusal key");
                return true;
            }
            string root = SelfTestScratch.Create("module-refusal");
            bool ok = true;
            try
            {
                SelfTestScratch.CopyTree(bundled, Path.Combine(root, "renamed-testmodule"));
                var tooOld = new RecordingHost { HostVersionValue = "0.0.1", StorageRoot = scratch };
                using (var loader = new ModuleHost())
                {
                    int loaded = loader.LoadFrom(root, tooOld, delegate { });
                    ModuleLoadFailure f = loader.Failures.Count == 1 ? loader.Failures[0] : null;
                    ok &= Check(sb, "refusal: a MinHostVersion refusal is keyed by the folder name the pane enumerates, not by Info.Id",
                        loaded == 0 && f != null && f.Id == "renamed-testmodule" && f.NeedsNewerHost);
                    ok &= Check(sb, "refusal: ...and the declared id still travels in the reason",
                        f != null && f.Reason.Contains("testmodule"));
                }
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (refusal key): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// A too-new module whose assembly holds a type implementing a contract interface THIS host lacks (N-audit-1106-025).
        /// GetTypes throws ReflectionTypeLoadException for such an assembly, and it ran before the MinHostVersion gate, so
        /// the module was refused as a load error with NeedsNewerHost false. Now it is refused as needing a newer host.
        /// WITNESS: the same fixture declaring a floor the host satisfies is still refused whole, as the load error,
        /// before Init (F342's fail-closed rule).
        ///
        /// The fixture is emitted here rather than built, because no csproj can compile a reference to an interface the
        /// contracts do not have: a stand-in "DesktopAICompanion.Contracts" (same name and version as the real one)
        /// declares the missing interface, the fixture's double implements it, and at load the reference binds to the
        /// REAL contracts, which lack it, exactly as a module built against a newer host's contracts does.
        /// </summary>
        private static bool TooNewPartialLoad(StringBuilder sb, string scratch)
        {
            string root = SelfTestScratch.Create("module-partial-load");
            bool ok = true;
            try
            {
                WritePartialLoadFixture(Path.Combine(root, "futuremodule"), "futuremodule", "9999.0.0");
                WritePartialLoadFixture(Path.Combine(root, "brokenmodule"), "brokenmodule", "1.0.0");
                var host = new RecordingHost { HostVersionValue = "1.5.0", StorageRoot = scratch };
                using (var loader = new ModuleHost())
                {
                    int loaded = loader.LoadFrom(root, host, s => sb.AppendLine("  " + s));
                    ModuleLoadFailure future = null, broken = null;
                    foreach (ModuleLoadFailure f in loader.Failures)
                    {
                        if (f.Id == "futuremodule") future = f;
                        if (f.Id == "brokenmodule") broken = f;
                    }
                    ok &= Check(sb, "partial load: a too-new module with a type implementing a contract this host lacks is refused as needing a newer host ("
                                    + (future == null ? "no failure" : future.Reason) + ")",
                        future != null && future.NeedsNewerHost && future.Reason.Contains("9999.0.0"));
                    ok &= Check(sb, "WITNESS partial load: the same assembly with a satisfied floor is refused whole as the load error, before Init ("
                                    + (broken == null ? "no failure" : broken.Reason) + ")",
                        loaded == 0 && broken != null && !broken.NeedsNewerHost && broken.Reason.Contains("ReflectionTypeLoadException")
                        && host.TrayItems.Count == 0 && host.OptionsPanes.Count == 0);
                }
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (partial load): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>Emit <c>&lt;folder&gt;\&lt;id&gt;.dll</c>: an IModule declaring <paramref name="minHostVersion"/>, and a
        /// double implementing an interface the real contracts lack (see <see cref="TooNewPartialLoad"/>).</summary>
        private static void WritePartialLoadFixture(string folder, string id, string minHostVersion)
        {
            Directory.CreateDirectory(folder);
            AssemblyName contracts = typeof(IModule).Assembly.GetName();
            var standIn = new System.Reflection.Emit.PersistedAssemblyBuilder(
                new AssemblyName(contracts.Name) { Version = contracts.Version }, typeof(object).Assembly);
            System.Reflection.Emit.TypeBuilder lacking = standIn.DefineDynamicModule(contracts.Name).DefineType(
                "DesktopAICompanion.Modules.IContractThisHostLacks",
                TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract);
            Type lackingType = lacking.CreateType();

            var fixture = new System.Reflection.Emit.PersistedAssemblyBuilder(new AssemblyName(id), typeof(object).Assembly);
            System.Reflection.Emit.ModuleBuilder module = fixture.DefineDynamicModule(id);

            System.Reflection.Emit.TypeBuilder dbl = module.DefineType(id + ".DoubleOfALaterContract",
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed, typeof(object));
            dbl.AddInterfaceImplementation(lackingType);
            dbl.DefineDefaultConstructor(MethodAttributes.Public);
            dbl.CreateType();

            System.Reflection.Emit.TypeBuilder mod = module.DefineType(id + ".FixtureModule",
                TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed, typeof(object));
            mod.AddInterfaceImplementation(typeof(IModule));
            mod.DefineDefaultConstructor(MethodAttributes.Public);
            const MethodAttributes implementation = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final
                                                    | MethodAttributes.HideBySig | MethodAttributes.NewSlot;
            System.Reflection.Emit.MethodBuilder getInfo = mod.DefineMethod("get_Info", implementation | MethodAttributes.SpecialName,
                typeof(ModuleInfo), Type.EmptyTypes);
            System.Reflection.Emit.ILGenerator il = getInfo.GetILGenerator();
            il.Emit(System.Reflection.Emit.OpCodes.Newobj, typeof(ModuleInfo).GetConstructor(Type.EmptyTypes));
            foreach (KeyValuePair<string, string> p in new[]
                     {
                         new KeyValuePair<string, string>("Id", id), new KeyValuePair<string, string>("Name", id),
                         new KeyValuePair<string, string>("Version", "1.0.0"), new KeyValuePair<string, string>("MinHostVersion", minHostVersion),
                     })
            {
                il.Emit(System.Reflection.Emit.OpCodes.Dup);
                il.Emit(System.Reflection.Emit.OpCodes.Ldstr, p.Value);
                il.Emit(System.Reflection.Emit.OpCodes.Callvirt, typeof(ModuleInfo).GetProperty(p.Key).GetSetMethod());
            }
            il.Emit(System.Reflection.Emit.OpCodes.Ret);
            mod.DefineMethodOverride(getInfo, typeof(IModule).GetProperty("Info").GetGetMethod());
            mod.DefineProperty("Info", PropertyAttributes.None, typeof(ModuleInfo), null).SetGetMethod(getInfo);
            System.Reflection.Emit.MethodBuilder init = mod.DefineMethod("Init", implementation, typeof(void), new[] { typeof(IHost) });
            init.GetILGenerator().Emit(System.Reflection.Emit.OpCodes.Ret);
            mod.DefineMethodOverride(init, typeof(IModule).GetMethod("Init"));
            System.Reflection.Emit.MethodBuilder shutdown = mod.DefineMethod("Shutdown", implementation, typeof(void), Type.EmptyTypes);
            shutdown.GetILGenerator().Emit(System.Reflection.Emit.OpCodes.Ret);
            mod.DefineMethodOverride(shutdown, typeof(IModule).GetMethod("Shutdown"));
            mod.CreateType();

            fixture.Save(Path.Combine(folder, id + ".dll"));
        }

        /// <summary>
        /// The self-test entry-point finder is as deterministic as its doc promises (F339). Two edges: a type
        /// carrying a second SelfTest overload used to hide the conventional one (GetMethod threw, the throw
        /// was swallowed into "none"), and a module type without one, in an assembly where two other module
        /// types have one, used to be handed whichever the runtime listed first.
        /// </summary>
        private static bool SelfTestFinder(StringBuilder sb)
        {
            bool ok = true;
            MethodInfo entry;
            string ambiguity;
            bool found = ModuleConventionSelfTest.TryFindSelfTest(typeof(OverloadedSelfTestModule), out entry, out ambiguity);
            ok &= Check(sb, "finder: an overload beside the conventional SelfTest(out string) no longer hides it",
                found && entry != null && entry.DeclaringType == typeof(OverloadedSelfTestModule) &&
                entry.GetParameters().Length == 1 && ambiguity == null);
            found = ModuleConventionSelfTest.TryFindSelfTest(typeof(BareModule), out entry, out ambiguity);
            ok &= Check(sb, "finder: two other module types with a SelfTest is reported as ambiguous, naming both, rather than handing over the first",
                !found && entry == null && ambiguity != null &&
                ambiguity.Contains("OverloadedSelfTestModule") && ambiguity.Contains("SiblingSelfTestModule"));
            return ok;
        }

        /// <summary>
        /// A responder that throws is treated as DECLINED, and the chain still reaches the next one (F328).
        /// The record of the throw goes to the diagnostic log, which a headless run cannot read back; what
        /// this pins is the semantics the record was added beside, against the real CompanionHost, in
        /// priority order (the drop chain does not shuffle).
        /// </summary>
        private static bool ResponderChainDeclines(StringBuilder sb)
        {
            var host = new CompanionHost(null);
            int throwerCalls = 0, survivorCalls = 0;
            bool handled = false;
            string escaped = null;
            using (host.RegisterCompanionDropResponder(10, delegate { throwerCalls++; throw new InvalidOperationException("self-test: responder threw"); }))
            using (host.RegisterCompanionDropResponder(5, delegate { survivorCalls++; return true; }))
            {
                // Caught here so a chain that lets the throw out reads as this assertion failing, not as the
                // whole self-test aborting with an EXC line that names nothing.
                try { handled = host.RaiseDropTick(null); }
                catch (Exception ex) { escaped = ex.GetType().Name; }
            }
            return Check(sb, "chain: a responder that throws is treated as declined, and the next in priority order is still offered the turn"
                             + (escaped != null ? " -- the throw escaped the chain as " + escaped : ""),
                escaped == null && handled && throwerCalls == 1 && survivorCalls == 1);
        }

        // F339 fixtures. Both SelfTest carriers implement IModule so the finder's stage two (other IModule
        // types in the assembly) sees exactly these two; nothing else in the host assembly implements IModule
        // with a public static SelfTest, so the ambiguity below names exactly this pair.
        private sealed class OverloadedSelfTestModule : IModule
        {
            public ModuleInfo Info { get { return new ModuleInfo { Id = "overloaded", Name = "Overloaded", Version = "1.0.0" }; } }
            public void Init(IHost host) { }
            public void Shutdown() { }
            public static bool SelfTest(out string detail) { detail = "exact"; return true; }
            public static bool SelfTest(out string detail, bool verbose) { detail = "overload"; return verbose; }
        }
        private sealed class SiblingSelfTestModule : IModule
        {
            public ModuleInfo Info { get { return new ModuleInfo { Id = "sibling", Name = "Sibling", Version = "1.0.0" }; } }
            public void Init(IHost host) { }
            public void Shutdown() { }
            public static bool SelfTest(out string detail) { detail = "sibling"; return true; }
        }
        /// <summary>A module whose Info getter throws, as a loaded module's may after admission (lane bl/d rework, R6).</summary>
        private sealed class SilencedInfoModule : IModule
        {
            public ModuleInfo Info { get { throw new InvalidOperationException("Info no longer answers"); } }
            public void Init(IHost host) { }
            public void Shutdown() { }
        }

        /// <summary>A module whose Info.Id can change after admission (round 3, point 3b).</summary>
        private sealed class ChangingIdModule : IModule
        {
            internal string CurrentId;
            public ModuleInfo Info { get { return new ModuleInfo { Id = CurrentId, Name = "Changing", Version = "1.0.0" }; } }
            public void Init(IHost host) { }
            public void Shutdown() { }
        }

        private sealed class BareModule : IModule
        {
            public ModuleInfo Info { get { return new ModuleInfo { Id = "bare", Name = "Bare", Version = "1.0.0" }; } }
            public void Init(IHost host) { }
            public void Shutdown() { }
        }

        /// <summary>A loaded module reporting an id and version, for ModuleUpdateScan.FindUpdates. No SelfTest
        /// method, like BareModule, so the finder's ambiguity check above still sees exactly its pair.</summary>
        private sealed class UpdateScanModule : IModule
        {
            private readonly ModuleInfo _info;
            public UpdateScanModule(string id, string version) { _info = new ModuleInfo { Id = id, Name = id, Version = version }; }
            public ModuleInfo Info { get { return _info; } }
            public void Init(IHost host) { }
            public void Shutdown() { }
        }

        /// <summary>
        /// Which module contributed which options pane, through the REAL loader and a REAL CompanionHost.
        ///
        /// The RecordingHost used by every other wiring test above is not a CompanionHost, so it cannot
        /// exercise this at all: attribution happens inside CompanionHost.AddOptionsPane, and ModuleHost
        /// reaches it through an `as CompanionHost` cast that yields null for any other IHost. A test built
        /// on the stub would pass against a ModuleHost that never calls BeginModuleInit, which is the whole
        /// thing worth proving here.
        ///
        /// This is what lets PaneView narrow a RevealsPath containment test from the app-wide data root to
        /// the calling module's own storage directory.
        /// </summary>
        private static bool PaneAttribution(StringBuilder sb, string modulesRoot)
        {
            bool ok = true;
            if (!Directory.Exists(Path.Combine(modulesRoot, "testmodule")))
            {
                sb.AppendLine("SKIP: no bundled test module for pane attribution");
                return ok;
            }

            var liveRemembranceHotkeys = new List<string>();
            Func<string, string, Action> recordHotkey = (moduleId, combo) =>
            {
                if (!string.Equals(moduleId, "remembrance", StringComparison.OrdinalIgnoreCase)) return delegate { };
                liveRemembranceHotkeys.Add(combo);
                return () => liveRemembranceHotkeys.Remove(combo);
            };
            var real = CompanionHost.ForPaneAttribution(recordHotkey);
            if (!Check(sb, "PANE_HOTKEY_RECORDER_ATTACHED before loading any module",
                ReferenceEquals(real.RecordHotkeyForSelfTest, recordHotkey))) return false;

            bool bundledRemembrance = Directory.Exists(Path.Combine(modulesRoot, "remembrance"));
            using (var loader = new ModuleHost())
            {
                loader.LoadFrom(modulesRoot, real, delegate { });
                if (bundledRemembrance)
                    ok &= Check(sb, "Remembrance requested Ctrl+Alt+R and Ctrl+Alt+S through the pane fixture registrar",
                        HasModule(loader, "remembrance") && liveRemembranceHotkeys.Contains("Ctrl+Alt+R") &&
                        liveRemembranceHotkeys.Contains("Ctrl+Alt+S"));
                else
                    sb.AppendLine("SKIP: no bundled Remembrance module for the pane fixture hotkey checks");
                ok &= Check(sb, "a real host received at least one module pane", real.OptionsPanes.Count >= 1);
                var owners = new List<string>();
                foreach (OptionsPane p in real.OptionsPanes) owners.Add(real.ModuleOwningPane(p));
                ok &= Check(sb, "every pane registered during Init is attributed to some module",
                    real.OptionsPanes.Count >= 1 && !owners.Contains(null) && !owners.Contains(""));
                // The RIGHT module, not merely SOME module. A marker left set from a previous Init would
                // still be non-empty and would credit every later pane to whoever loaded first, so the
                // distinct-owner count is the assertion that catches it. Panes are NOT indexed by load
                // order here on purpose: the loader walks directories alphabetically, so testmodule is
                // not OptionsPanes[0] and asserting that it was is how the first draft of this failed.
                ok &= Check(sb, "...and each module owns its own pane rather than all of them sharing one",
                    new List<string>(new HashSet<string>(owners)).Count == owners.Count);
                ok &= Check(sb, "...including the bundled test module, whose pane is attributed to it",
                    owners.Contains("testmodule"));

                // WITNESS: outside an Init window there is no owner, and the host must say so rather than
                // guess. The Preferences pane the host builds itself is exactly this case, and it has to
                // keep the data-root-wide rule.
                var orphan = new OptionsPane { Title = "Host built" };
                real.AddOptionsPane(orphan);
                ok &= Check(sb, "WITNESS a pane registered outside any Init has no owner",
                    real.ModuleOwningPane(orphan) == null);
                ok &= Check(sb, "WITNESS an unknown pane object has no owner",
                    real.ModuleOwningPane(new OptionsPane { Title = "Never registered" }) == null);

                // A throwing subscriber costs only itself.
                //
                // The raise sites used to wrap the whole multicast invocation in one catch, so the first
                // handler that threw aborted the invocation list and every later subscriber was skipped,
                // silently, for that event and every later one on the same path. Four shipped modules
                // subscribe to CompanionSpawned; Fortunes.OnPetSpawned calls host.SayAll with no internal
                // guard, so a throw out of a bubble draw permanently cost Reminder its spawn handler.
                //
                // Asserted on HostShutdown because it is the one raise site that takes no arguments and
                // needs no live pet, so the check tests the ISOLATION and nothing else. Subscription order
                // is the point: the thrower is first, so a per-event catch cannot reach the second.
                bool secondRan = false;
                Action thrower = delegate { throw new InvalidOperationException("self-test: a bad module"); };
                Action survivor = delegate { secondRan = true; };
                real.HostShutdown += thrower;
                real.HostShutdown += survivor;
                real.RaiseShutdown();
                real.HostShutdown -= thrower;
                real.HostShutdown -= survivor;
                ok &= Check(sb, "a handler that throws does not starve the subscribers after it", secondRan);

                loader.ShutdownAll(delegate { });
                if (bundledRemembrance)
                    ok &= Check(sb, "Remembrance released its recorded hotkeys at shutdown",
                        liveRemembranceHotkeys.Count == 0);
            }
            return ok;
        }

        private static bool NonMissingMarkerReadFails(string path)
        {
            try { File.ReadAllLines(path); return false; }
            catch (UnauthorizedAccessException) { return true; }
            catch (IOException ex) when (!(ex is FileNotFoundException) && !(ex is DirectoryNotFoundException))
            { return true; }
        }

        private static bool LockedRemovalMarkerRead(StringBuilder sb, string scratch)
        {
            string parent = Directory.CreateDirectory(Path.Combine(scratch, "removal-reader")).FullName;
            string marker = Directory.CreateDirectory(Path.Combine(parent, "marker")).FullName;
            bool unreadable = NonMissingMarkerReadFails(marker);

            int retries = 0;
            string refusal = null;
            try { PendingModuleRemovals.Unmark("demo", marker, delegate { retries++; }); }
            catch (IOException ex) { refusal = ex.Message; }
            bool ok = Check(sb, "removal: the locked reader retries a directory at the marker name and Unmark reports that the uninstall may still run",
                !File.Exists(marker) && Directory.Exists(marker) && unreadable && File.Exists(marker + ".lock") &&
                retries == PendingModuleUpdates.MarkerReReads &&
                refusal == "The list of uninstalls waiting for the next start could not be read, so an uninstall of this module may still run at the next start.");

            string absent = Path.Combine(parent, "missing");
            int missingRetries = 0;
            PendingModuleRemovals.Unmark("demo", absent, delegate { missingRetries++; });
            return Check(sb, "removal: Unmark of a missing marker completes without a retry",
                missingRetries == 0 && !File.Exists(absent) && File.Exists(absent + ".lock")) && ok;
        }

        private static bool LockedUpdateMarkerRead(StringBuilder sb, string scratch, bool useFileOperand)
        {
            string root = Path.Combine(scratch, useFileOperand ? "file-reader" : "directory-reader");
            string modules = Path.Combine(root, "modules");
            string staging = Path.Combine(root, "stage");
            string marker = Path.Combine(root, "marker");
            string installed = Directory.CreateDirectory(Path.Combine(modules, "demo")).FullName;
            string staged = Directory.CreateDirectory(PendingModuleUpdates.StagedDirectory("demo", staging)).FullName;
            string installedFile = Path.Combine(installed, "demo.dll");
            string stagedFile = Path.Combine(staged, "demo.dll");
            File.WriteAllText(installedFile, "installed");
            File.WriteAllText(stagedFile, "staged");
            Directory.SetLastWriteTimeUtc(staged, DateTime.UtcNow - PendingModuleUpdates.AbandonedStagingAge - TimeSpan.FromMinutes(5));
            byte[] queued = Encoding.UTF8.GetBytes("demo\n");
            File.WriteAllBytes(marker, queued);
            string operand = useFileOperand ? marker : Directory.CreateDirectory(Path.Combine(root, "directory")).FullName;

            bool exists = File.Exists(operand);
            bool probedQueue, readRefused;
            var log = new List<string>();
            int reads = 0, swaps = 0, sweeps = 0;
            bool stopBeforeCleanup = true;
            // Both the queue and the optional directory operand exist before the launch and stay at fixed paths.
            // If an unreadable operand were classified as empty, stop before cleanup touches the sentinel.
            var stopSweep = new IOException("observed the start of cleanup");
            Func<string, Exception> observe = delegate (string step)
            {
                if (step == "read-marker") reads++;
                if (step == "swap-in") swaps++;
                if (step == "before-sweep")
                {
                    sweeps++;
                    if (stopBeforeCleanup) return stopSweep;
                }
                return null;
            };
            void Launch(string queue, string alternateOperand)
            {
                try { PendingModuleUpdates.ProcessPending(modules, staging, queue, log.Add, null, observe, alternateOperand); }
                catch (IOException ex) when (ReferenceEquals(ex, stopSweep)) { }
            }
            // A passive write handle shares every access and performs no write. The actual preflight shares
            // writes; the later ordinary text read does not. The directory arm needs no hold or permissions change.
            using (var writer = useFileOperand ? new FileStream(marker, FileMode.Open, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete) : null)
            {
                using (var probe = PendingModuleUpdates.OpenMarkerProbe(marker))
                    probedQueue = probe != null && probe.ReadByte() == queued[0];
                readRefused = NonMissingMarkerReadFails(operand);
                Launch(marker, useFileOperand ? null : operand);
            }
            bool sameMarker = File.Exists(marker) && File.ReadAllBytes(marker).AsSpan().SequenceEqual(queued);
            bool ok = Check(sb, useFileOperand
                ? "update: a locked read failure on a present marker preserves the queue and never requests cleanup"
                : "update: a locked read failure with a false existence result defers cleanup",
                exists == useFileOperand && probedQueue && readRefused && File.Exists(marker + ".lock") && reads == 1 &&
                swaps == 0 && sweeps == 0 && log.Count == 1 && log[0] == PendingModuleUpdates.UnreadableMarkerLine &&
                sameMarker && ReadOr(stagedFile) == "staged" && ReadOr(installedFile) == "installed");

            // The same staged input is eligible: apply the real queue or run cleanup with a genuinely
            // missing queue. The unaffected control has its own effect counts.
            stopBeforeCleanup = false;
            reads = swaps = sweeps = 0;
            log.Clear();
            string healthyQueue = useFileOperand ? marker : Path.Combine(root, "missing");
            Launch(healthyQueue, null);
            if (useFileOperand)
                return Check(sb, "update: a readable queued marker applies its staged bytes before cleanup",
                    sweeps == 1 && swaps == 1 && !File.Exists(marker) && ReadOr(installedFile) == "staged") && ok;
            return Check(sb, "update: a genuinely missing marker lets cleanup remove the same aged stage",
                sweeps == 1 && swaps == 0 && !File.Exists(healthyQueue) && !Directory.Exists(staged) &&
                log.Contains("removed an abandoned staging folder for 'demo'") && ReadOr(installedFile) == "installed") && ok;
        }

        private static bool UnreadableUpdateRetry(StringBuilder sb, string scratch)
        {
            const string id = "demo";
            string root = Directory.CreateDirectory(Path.Combine(scratch, "unreadable-update")).FullName;
            string modules = Path.Combine(root, "modules"), staging = Path.Combine(root, "staging");
            string marker = Path.Combine(root, "updates.txt");
            string installed = Directory.CreateDirectory(Path.Combine(modules, id)).FullName;
            File.WriteAllText(Path.Combine(installed, "version"), "old");
            string staged = PendingModuleUpdates.PrepareStagingDirectory(id, staging);
            DirectoryInfo nested = Directory.CreateDirectory(Path.Combine(staged, "resources"));
            File.WriteAllText(Path.Combine(nested.FullName, "version"), "new");
            File.WriteAllText(Path.Combine(staged, id + ".dll"), "new");   // a payload the swap accepts (F-C03): it holds a module DLL
            PendingModuleUpdates.MarkForUpdate(id, marker);
            Directory.SetLastWriteTimeUtc(staged, DateTime.UtcNow - PendingModuleUpdates.AbandonedStagingAge - TimeSpan.FromHours(1));

            var restricted = FileSystemAclExtensions.GetAccessControl(nested);
            System.Security.AccessControl.FileSystemAccessRule deny;
            using (var user = System.Security.Principal.WindowsIdentity.GetCurrent())
                deny = new System.Security.AccessControl.FileSystemAccessRule(user.User,
                    System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.AccessControlType.Deny);
            restricted.AddAccessRule(deny);
            bool refused = false;
            var lines = new List<string>();
            FileSystemAclExtensions.SetAccessControl(nested, restricted);
            try
            {
                try { Directory.GetFiles(nested.FullName); }
                catch (UnauthorizedAccessException) { refused = true; }
                PendingModuleUpdates.ProcessPending(modules, staging, marker, lines.Add);
            }
            finally
            {
                try
                {
                    var restore = FileSystemAclExtensions.GetAccessControl(nested);
                    restore.RemoveAccessRuleSpecific(deny);
                    FileSystemAclExtensions.SetAccessControl(nested, restore);
                }
                catch (DirectoryNotFoundException) { }
            }
            bool kept = File.Exists(marker) && File.ReadAllText(marker).Trim() == id &&
                File.ReadAllText(Path.Combine(installed, "version")) == "old" &&
                File.Exists(Path.Combine(nested.FullName, "version")) &&
                lines.Exists(line => line.Contains("could not be inspected") && line.Contains("next launch can retry"));
            PendingModuleUpdates.ProcessPending(modules, staging, marker, lines.Add);
            string applied = Path.Combine(installed, "resources", "version");
            bool passed = refused && kept && File.Exists(applied) && File.ReadAllText(applied) == "new" && !File.Exists(marker);
            if (!passed) sb.AppendLine("  unreadable update: enumeration refused=" + refused + ", retained=" + kept +
                ", applied=" + File.Exists(applied) + ", marker=" + File.Exists(marker) + ", log=" + string.Join(" | ", lines));
            return Check(sb, "F-B4 UNREADABLE_STAGED_UPDATE_RETRIES", passed);
        }

        private static bool InaccessibleStagedFolderRetries(StringBuilder sb, string scratch)
        {
            const string id = "demo";
            string root = Directory.CreateDirectory(Path.Combine(scratch, "unreadable-stage-root")).FullName;
            string modules = Path.Combine(root, "modules");
            var staging = new DirectoryInfo(Path.Combine(root, "staging"));
            string marker = Path.Combine(root, "updates.txt");
            string installed = Directory.CreateDirectory(Path.Combine(modules, id)).FullName;
            string version = Path.Combine(installed, "version");
            File.WriteAllText(version, "old");
            var staged = new DirectoryInfo(PendingModuleUpdates.PrepareStagingDirectory(id, staging.FullName));
            string payload = Path.Combine(staged.FullName, "version");
            File.WriteAllText(payload, "new");
            File.WriteAllText(Path.Combine(staged.FullName, id + ".dll"), "new");   // a payload the swap accepts (F-C03)
            PendingModuleUpdates.MarkForUpdate(id, marker);

            var lines = new List<string>();
            bool existsReportedMissing;
            using (var user = System.Security.Principal.WindowsIdentity.GetCurrent())
            {
                var denyList = System.Security.AccessControl.FileSystemRights.ListDirectory;
                var denyAttributes = System.Security.AccessControl.FileSystemRights.ReadAttributes;
                var deny = System.Security.AccessControl.AccessControlType.Deny;
                var blockedParent = staging.GetAccessControl();
                var blockedChild = staged.GetAccessControl();
                var parentRule = new System.Security.AccessControl.FileSystemAccessRule(user.User, denyList, deny);
                var childRule = new System.Security.AccessControl.FileSystemAccessRule(user.User, denyList | denyAttributes, deny);
                blockedParent.AddAccessRule(parentRule);
                blockedChild.AddAccessRule(childRule);
                staged.SetAccessControl(blockedChild);
                try
                {
                    staging.SetAccessControl(blockedParent);
                    try
                    {
                        existsReportedMissing = !Directory.Exists(staged.FullName);
                        PendingModuleUpdates.ProcessPending(modules, staging.FullName, marker, lines.Add);
                    }
                    finally
                    {
                        blockedParent.RemoveAccessRuleSpecific(parentRule);
                        staging.SetAccessControl(blockedParent);
                    }
                }
                finally
                {
                    blockedChild.RemoveAccessRuleSpecific(childRule);
                    staged.SetAccessControl(blockedChild);
                }
            }

            bool kept = File.Exists(marker) && File.ReadAllText(marker).Trim() == id &&
                File.ReadAllText(version) == "old" && File.Exists(payload) && File.ReadAllText(payload) == "new" &&
                lines.Exists(line => line.Contains("next launch can retry"));
            PendingModuleUpdates.ProcessPending(modules, staging.FullName, marker, lines.Add);
            bool applied = File.ReadAllText(version) == "new" && !File.Exists(marker);
            if (!existsReportedMissing || !kept || !applied)
                sb.AppendLine("  staged folder: Exists reported missing=" + existsReportedMissing + ", retained=" +
                    kept + ", applied=" + applied + ", log=" + string.Join(" | ", lines));
            return Check(sb, "F-B4 INACCESSIBLE_STAGED_FOLDER_RETRIES", existsReportedMissing && kept && applied);
        }

        // These two checks use only the path decision and directory reader. They also run in the
        // stand-alone negative controls, which have no update, move or deletion implementation.
        private static bool UpdateBoundaryDecisions(StringBuilder sb, string root, string junction, string sentinel)
        {
            bool refused(Action read)
            {
                try { read(); return false; }
                catch (InvalidDataException) { return true; }
            }
            string leaf = "child";
            string nested = Path.Combine(root, "group", leaf);
            bool ok = Check(sb, "F-B13 EXACT_UPDATE_PARENT", Directory.Exists(nested) &&
                refused(() => ModuleUpdateDirectories.RequireDirectChild(root, nested, leaf)) &&
                !refused(() => ModuleUpdateDirectories.RequireDirectChild(Path.GetDirectoryName(nested), nested, leaf)));
            using (var directories = new ModuleUpdateDirectories())
            {
                ok &= Check(sb, "F-B13 REFUSE_UPDATE_JUNCTION",
                    refused(() => directories.Present(junction)) && refused(() => directories.Present(Path.Combine(junction, "nested"))) &&
                    directories.Present(nested) && File.ReadAllText(sentinel) == "keep");
            }
            return ok;
        }

        private static bool CreateFixtureJunction(StringBuilder sb, string link, string target)
        {
            // cmd needs a short working directory. Keep the absolute paths out of its command text.
            var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                "/d /v:off /c mklink /J \"%DP_FIXTURE_LINK%\" \"%DP_FIXTURE_TARGET%\"")
            {
                WorkingDirectory = Environment.SystemDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.Environment["DP_FIXTURE_LINK"] = DesktopAICompanion.Shimeji.ParityTracePaths.LongPathForm(link);
            start.Environment["DP_FIXTURE_TARGET"] = DesktopAICompanion.Shimeji.ParityTracePaths.LongPathForm(target);

            System.Diagnostics.Process process;
            try { process = System.Diagnostics.Process.Start(start); }
            catch (System.ComponentModel.Win32Exception ex)
            {
                sb.AppendLine("  Could not start cmd.exe for the test junction (Win32 " + ex.NativeErrorCode + "): " + ex.Message);
                return false;
            }
            using (process)
            {
                if (!process.WaitForExit(5000))
                {
                    process.Kill();
                    process.WaitForExit();
                    throw new IOException("Timed out creating the test junction.");
                }
                if (process.ExitCode == 0) return true;
                sb.AppendLine("  mklink exited with code " + process.ExitCode + " for " + link);
                return false;
            }
        }

        private static bool UpdatePathBoundaries(StringBuilder sb, string scratch)
        {
            string test = Directory.CreateDirectory(Path.Combine(scratch, "update-boundaries")).FullName;
            string modules = Directory.CreateDirectory(Path.Combine(test, "modules")).FullName;
            string stage = Directory.CreateDirectory(Path.Combine(test, "stage")).FullName;
            string outside = Path.Combine(test, "outside");
            Directory.CreateDirectory(Path.Combine(outside, "nested"));
            string keep = Path.Combine(outside, "keep.txt");
            File.WriteAllText(keep, "keep");
            Directory.CreateDirectory(Path.Combine(modules, "group", "child"));
            string marker = Path.Combine(test, "updates.txt");
            string[] aliases = { @"modules\linked", @"stage\unpacked.staged", @"stage\saved.replaced" };
            var links = new List<string>();
            try
            {
                foreach (string alias in aliases)
                {
                    string link = Path.Combine(test, alias);
                    if (!CreateFixtureJunction(sb, link, outside)) break;
                    links.Add(link);
                }
                if (!Check(sb, "UPDATE_JUNCTION_FIXTURE_CREATED", links.Count == aliases.Length)) return false;

                if (!UpdateBoundaryDecisions(sb, modules, links[0], keep)) return false;
                bool badNamesRefused = true;
                foreach (string name in new[] { ".", "..", @"group\child", "group/child", "CON.txt", "LPT²", " padded", "padded ", "name.", "name:stream" })
                    badNamesRefused &= !ModuleUpdateDirectories.IsValidName(name);
                bool ok = Check(sb, "F-B13 LEGAL_UPDATE_NAME", badNamesRefused &&
                    ModuleUpdateDirectories.IsValidName("Demo 2.0") && ModuleUpdateDirectories.IsValidName("my-module"));

                string[] markedLinks = { "linked", "unpacked", "saved" };
                File.WriteAllLines(marker, markedLinks);
                PendingModuleUpdates.ProcessPending(modules, stage, marker, null);
                ok &= Check(sb, "F-B13 ALL_UPDATE_TARGETS_CHECKED", File.Exists(marker) &&
                    string.Join("|", File.ReadAllLines(marker)) == string.Join("|", markedLinks) && File.ReadAllText(keep) == "keep");

                string stale = Directory.CreateDirectory(Path.Combine(stage, "saved.staged")).FullName;
                File.WriteAllText(Path.Combine(stale, "version"), "keep staged");
                Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow - PendingModuleUpdates.AbandonedStagingAge - TimeSpan.FromMinutes(5));
                File.WriteAllLines(marker, Array.Empty<string>());
                PendingModuleUpdates.ProcessPending(modules, stage, marker, null);
                PendingModuleUpdates.ProcessPending(modules, Path.Combine(links[0], "nested"), marker, null);
                ok &= Check(sb, "F-B13 SWEEP_REQUIRES_PLAIN_TARGETS", File.Exists(Path.Combine(stale, "version")) &&
                    Directory.Exists(Path.Combine(outside, "nested")) && File.ReadAllText(keep) == "keep");

                string[] invalid = { @"group\child", " padded ", "" };
                File.WriteAllLines(marker, invalid);
                string install = Directory.CreateDirectory(Path.Combine(modules, "valid")).FullName;
                string payload = PendingModuleUpdates.PrepareStagingDirectory("valid", stage);
                File.WriteAllText(Path.Combine(payload, "version"), "new");
                File.WriteAllText(Path.Combine(payload, "valid.dll"), "new");   // a payload the swap accepts (F-C03)
                PendingModuleUpdates.MarkForUpdate("valid", marker);
                PendingModuleUpdates.ProcessPending(modules, stage, marker, null);
                return Check(sb, "F-B13 MARKER_RETAINS_ORIGINAL_NAMES", File.Exists(marker) &&
                    string.Join("|", File.ReadAllLines(marker)) == string.Join("|", invalid) &&
                    File.ReadAllText(Path.Combine(install, "version")) == "new" &&
                    Directory.Exists(Path.Combine(modules, "group", "child")) && File.ReadAllText(keep) == "keep") && ok;
            }
            finally { foreach (string link in links) Directory.Delete(link, false); }
        }

        private static bool InterruptedUpdateRetry(StringBuilder sb, string scratch)
        {
            const string id = "demo";
            string root = Directory.CreateDirectory(Path.Combine(scratch, "restore-retry")).FullName;
            string modules = Directory.CreateDirectory(Path.Combine(root, "modules")).FullName;
            string stagingRoot = Path.Combine(root, "staging"), marker = Path.Combine(root, "updates.txt");
            string installed = Path.Combine(modules, id);
            string staged = PendingModuleUpdates.PrepareStagingDirectory(id, stagingRoot);
            string previous = Directory.CreateDirectory(PendingModuleUpdates.ReplacedDirectory(id, stagingRoot)).FullName;
            File.WriteAllText(Path.Combine(previous, "version"), "old");
            File.WriteAllText(Path.Combine(staged, "version"), "new");
            File.WriteAllText(Path.Combine(staged, id + ".dll"), "new");   // a payload the swap accepts (F-C03)
            Directory.SetLastWriteTimeUtc(staged, DateTime.UtcNow - PendingModuleUpdates.AbandonedStagingAge - TimeSpan.FromHours(1));
            PendingModuleUpdates.MarkForUpdate(id, marker);

            // The backup is a verified directory but still in use. Its restore must fail on this launch.
            var messages = new List<string>();
            using (var held = new FileStream(Path.Combine(previous, "version"), FileMode.Open, FileAccess.Read, FileShare.None))
                PendingModuleUpdates.ProcessPending(modules, stagingRoot, marker, messages.Add);
            bool retained = File.Exists(marker) && File.ReadAllText(marker).Trim() == id &&
                File.Exists(Path.Combine(previous, "version")) && File.Exists(Path.Combine(staged, "version")) &&
                messages.Exists(line => line.Contains("recover") && line.Contains(id));
            PendingModuleUpdates.ProcessPending(modules, stagingRoot, marker, messages.Add);
            string result = Path.Combine(installed, "version");
            return Check(sb, "F-B3 INTERRUPTED_UPDATE_RETRIES_RESTORE", retained && File.Exists(result) &&
                File.ReadAllText(result) == "new" && !File.Exists(marker) && !Directory.Exists(staged) && !Directory.Exists(previous));
        }

        /// <summary>
        /// The deferred module-update swap (<see cref="PendingModuleUpdates"/>), on throwaway directories. It
        /// is the only place an update can go wrong destructively, so all four outcomes are asserted: a staged
        /// payload replaces the installed one, the module's DATA survives (the reason updates exist at all),
        /// an id whose install folder is gone is discarded rather than resurrected, and an empty staging folder
        /// leaves the installed copy alone. Then the strand sweep, the unreadable marker, and a marker naming
        /// several ids at once (what Update all writes) with one of their swaps failing. Everything (install
        /// root, staging root, marker file) is a throwaway temp path, so the test never reads or writes the real
        /// install or data directories.
        /// </summary>
        private static bool PendingUpdateSwap(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-update");
            bool ok = true;
            try
            {
                ok &= UpdatePathBoundaries(sb, root);
                ok &= InterruptedUpdateRetry(sb, root);
                ok &= UnreadableUpdateRetry(sb, root);
                ok &= LockedRemovalMarkerRead(sb, root);
                ok &= LockedUpdateMarkerRead(sb, root, true);
                ok &= LockedUpdateMarkerRead(sb, root, false);
                ok &= InaccessibleStagedFolderRetries(sb, root);
                string modulesRoot = Path.Combine(root, "modules");
                string stagingRoot = Path.Combine(root, "module-staging");
                string marker = Path.Combine(root, "pending-module-updates.txt");
                Directory.CreateDirectory(root);

                string installed = Path.Combine(modulesRoot, "demo");
                Directory.CreateDirectory(installed);
                File.WriteAllText(Path.Combine(installed, "Demo.dll"), "old");
                // Mirrors CompanionHost.ModuleDataDirectoryPath's layout (<data root>\modules\<id>): a module's data
                // lives OUTSIDE its install folder, and an update -- unlike an uninstall -- must leave it alone.
                string moduleData = Path.Combine(root, "data", "modules", "demo");
                Directory.CreateDirectory(moduleData);
                File.WriteAllText(Path.Combine(moduleData, "settings.json"), "keep me");

                string staged = PendingModuleUpdates.PrepareStagingDirectory("demo", stagingRoot);
                File.WriteAllText(Path.Combine(staged, "Demo.dll"), "new");
                PendingModuleUpdates.MarkForUpdate("demo", marker);
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, s => sb.AppendLine("  " + s));

                ok &= Check(sb, "update: staged payload replaced the installed module",
                    File.ReadAllText(Path.Combine(installed, "Demo.dll")) == "new");
                ok &= Check(sb, "update: the module's data directory survived",
                    File.Exists(Path.Combine(moduleData, "settings.json")));
                ok &= Check(sb, "update: marker cleared so the swap runs once", !File.Exists(marker));

                // An update for something no longer installed must be discarded, not resurrected -- and its
                // payload must GO (F353): it used to stay, bounded to one per id and collected by nothing.
                string gone = PendingModuleUpdates.PrepareStagingDirectory("removed", stagingRoot);
                File.WriteAllText(Path.Combine(gone, "Removed.dll"), "new");
                PendingModuleUpdates.MarkForUpdate("removed", marker);
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, s => sb.AppendLine("  " + s));
                ok &= Check(sb, "update: an uninstalled module is not resurrected",
                    !Directory.Exists(Path.Combine(modulesRoot, "removed")));
                ok &= Check(sb, "update: a discarded payload's staging folder is removed with it", !Directory.Exists(gone));

                // An empty staging folder must leave the installed copy intact, and go.
                string empty = PendingModuleUpdates.PrepareStagingDirectory("demo", stagingRoot);
                PendingModuleUpdates.MarkForUpdate("demo", marker);
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, s => sb.AppendLine("  " + s));
                ok &= Check(sb, "update: an empty staged payload keeps the installed module",
                    File.Exists(Path.Combine(installed, "Demo.dll")) &&
                    File.ReadAllText(Path.Combine(installed, "Demo.dll")) == "new");
                ok &= Check(sb, "update: an empty payload's staging folder is removed too", !Directory.Exists(empty));

                // Strands nothing marked will ever visit again (F353): a previous copy beside a module that
                // is installed (Swap's post-swap delete is swallowed), and an unpack that died with its
                // process before MarkForUpdate. Both are swept on a launch with NO marker at all. A fresh
                // unmarked folder survives (a sibling process could be writing it), and a previous copy
                // whose module is NOT installed survives (it may be the only copy left).
                string oldCopy = Path.Combine(stagingRoot, "demo.replaced");
                Directory.CreateDirectory(oldCopy);
                File.WriteAllText(Path.Combine(oldCopy, "Demo.dll"), "older");
                string stale = Path.Combine(stagingRoot, "stale.staged");
                Directory.CreateDirectory(stale);
                File.WriteAllText(Path.Combine(stale, "Stale.dll"), "half");
                Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow - PendingModuleUpdates.AbandonedStagingAge - TimeSpan.FromMinutes(5));
                string fresh = Path.Combine(stagingRoot, "fresh.staged");
                Directory.CreateDirectory(fresh);
                File.WriteAllText(Path.Combine(fresh, "Fresh.dll"), "half");
                string orphanCopy = Path.Combine(stagingRoot, "orphan.replaced");
                Directory.CreateDirectory(orphanCopy);
                File.WriteAllText(Path.Combine(orphanCopy, "Orphan.dll"), "only copy");
                ok &= Check(sb, "update: WITNESS no marker is pending before the sweep runs", !File.Exists(marker));
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, s => sb.AppendLine("  " + s));
                ok &= Check(sb, "update: a previous copy left beside an installed module is removed on the next launch",
                    !Directory.Exists(oldCopy));
                ok &= Check(sb, "update: an abandoned, unmarked staging folder older than the age limit is swept",
                    !Directory.Exists(stale));
                ok &= Check(sb, "update: WITNESS a fresh unmarked staging folder survives the sweep", Directory.Exists(fresh));
                ok &= Check(sb, "update: WITNESS a previous copy whose module is not installed is left alone", Directory.Exists(orphanCopy));
                ok &= Check(sb, "update: WITNESS the installed module is untouched by the sweep",
                    File.ReadAllText(Path.Combine(installed, "Demo.dll")) == "new");

                // An UNREADABLE marker is not an empty one (RA-297). With both answered as "nothing marked", a
                // launch on which the marker read threw swept a marked payload older than the age limit as
                // abandoned, losing a verified download whose swap had merely been retrying. The shape is a
                // marker FILE another process holds open (an antivirus scan, a sync client): held here with
                // FileShare.None, so File.ReadAllLines throws a sharing violation on every box. (A directory
                // at the marker's path is NOT this case: File.Exists answers false for a directory, so it reads
                // as no marker at all, which the first draft of this check learned the hard way.) Once the
                // hold is released the same marker reads, names an id with no payload, and the sweep runs:
                // the WITNESS that the stale folder IS swept on a launch whose marker is readable.
                string heldMarker = Path.Combine(root, "pending-module-updates-held.txt");
                File.WriteAllText(heldMarker, "somethingelse\n", new UTF8Encoding(false));
                string marked = Path.Combine(stagingRoot, "marked.staged");
                Directory.CreateDirectory(marked);
                File.WriteAllText(Path.Combine(marked, "Marked.dll"), "retrying");
                Directory.SetLastWriteTimeUtc(marked, DateTime.UtcNow - PendingModuleUpdates.AbandonedStagingAge - TimeSpan.FromMinutes(5));
                using (new FileStream(heldMarker, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, heldMarker, s => sb.AppendLine("  " + s));
                }
                ok &= Check(sb, "update: a marker that cannot be read sweeps nothing, so a marked payload past the age limit survives the launch",
                    Directory.Exists(marked) && File.Exists(heldMarker));
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, heldMarker, s => sb.AppendLine("  " + s));
                ok &= Check(sb, "update: WITNESS the same stale folder is swept once the marker is readable",
                    !Directory.Exists(marked));

                // SEVERAL IDS AT ONCE, which the Modules pane's Update all writes (feature/modules-update-all):
                // every id the marker names is swapped at the next start, not only the first, and one whose swap
                // fails (its folder held, here by an open file, the way an indexer or a sibling instance holds a
                // DLL) stays marked alone with its payload and goes on the start after. The marker has always been
                // a set and the loop has always walked it, but every case above marks one id per launch. Marked
                // locked-first, so an applier that stops after one id keeps the locked one marked anyway and
                // fails only the line that says the others were applied.
                string[] several = { "beta", "alpha", "gamma" };
                string severalMarker = Path.Combine(root, "pending-module-updates-several.txt");
                foreach (string id in several)
                {
                    string folder = Path.Combine(modulesRoot, id);
                    Directory.CreateDirectory(folder);
                    File.WriteAllText(Path.Combine(folder, id + ".dll"), "old " + id);
                    string payload = PendingModuleUpdates.PrepareStagingDirectory(id, stagingRoot);
                    File.WriteAllText(Path.Combine(payload, id + ".dll"), "new " + id);
                    PendingModuleUpdates.MarkForUpdate(id, severalMarker);
                }
                // WHICH HALF, if the two lines below ever fail again (N-tray-questions-02: on 2026-10-15 both failed once
                // and passed on a re-run). A marker that lost the earlier ids to a transient read (N-modules-update-all-03,
                // on which MarkForUpdate now fails closed, asserted below) and a swap a scanner held fail those two lines
                // alike; this line fails only for the first, and the report's "could not update" lines name the second.
                string severalMarked = MarkerIdsForSelfTest(severalMarker);
                ok &= Check(sb, "update: WITNESS three ids marked back to back are all in the marker before the start, marker=" + severalMarked,
                    severalMarked == "alpha,beta,gamma");
                using (new FileStream(Path.Combine(modulesRoot, "beta", "beta.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, severalMarker, s => sb.AppendLine("  " + s));
                }
                ok &= Check(sb, "update: several ids marked at once (Update all) are all applied at the next start, not only the first",
                    File.ReadAllText(Path.Combine(modulesRoot, "alpha", "alpha.dll")) == "new alpha" &&
                    File.ReadAllText(Path.Combine(modulesRoot, "gamma", "gamma.dll")) == "new gamma");
                bool lockedStayedMarked = File.Exists(severalMarker) &&
                    File.ReadAllText(severalMarker).Trim().Equals("beta", StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(Path.Combine(PendingModuleUpdates.StagedDirectory("beta", stagingRoot), "beta.dll")) &&
                    File.ReadAllText(Path.Combine(modulesRoot, "beta", "beta.dll")) == "old beta";
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, severalMarker, s => sb.AppendLine("  " + s));
                ok &= Check(sb, "update: of several, the one whose swap fails stays marked alone with its payload, and the next start applies it and clears the marker",
                    lockedStayedMarked &&
                    File.ReadAllText(Path.Combine(modulesRoot, "beta", "beta.dll")) == "new beta" && !File.Exists(severalMarker));

                // THE WRITE SIDE OF AN UNREADABLE MARKER (N-modules-update-all-03). MarkForUpdate took a marker it
                // could not read for an empty one and overwrote it with the one new id, so a hold between two of
                // Update all's back-to-back writes dropped the ids marked before it. The shape is a marker another
                // process has open for READING while sharing only WRITE (a scanner reading the file just written):
                // a read is refused and a write is let through, which is exactly what made the overwrite possible.
                // The WITNESS proves that shape on this box first, without writing a byte. Then: held throughout,
                // the call throws after its three re-reads and the file still names the earlier ids; released at
                // the first re-read, nothing is lost; readable, nothing is read twice.
                string writeHeld = Path.Combine(root, "pending-module-updates-write-held.txt");
                PendingModuleUpdates.MarkForUpdate("first", writeHeld);
                PendingModuleUpdates.MarkForUpdate("second", writeHeld);
                bool heldRefusesRead = false, heldAllowsWrite = false, heldThrew = false;
                int heldReReads = 0;
                using (new FileStream(writeHeld, FileMode.Open, FileAccess.Read, FileShare.Write))
                {
                    try { File.ReadAllLines(writeHeld); } catch (IOException) { heldRefusesRead = true; }
                    try { using (new FileStream(writeHeld, FileMode.Open, FileAccess.Write, FileShare.Read)) heldAllowsWrite = true; }
                    catch (IOException) { }
                    try { PendingModuleUpdates.MarkForUpdate("third", writeHeld, delegate { heldReReads++; }); }
                    catch (IOException) { heldThrew = true; }
                }
                ok &= Check(sb, "update: WITNESS a marker held for reading with write shared refuses a read and lets a write through",
                    heldRefusesRead && heldAllowsWrite);
                ok &= Check(sb, "update: marking onto a marker that cannot be read throws and keeps the ids marked before it",
                    heldThrew && MarkerIdsForSelfTest(writeHeld) == "first,second");
                ok &= Check(sb, "update: an unreadable marker is read again before the mark gives up, re-reads=" + heldReReads,
                    heldReReads == PendingModuleUpdates.MarkerReReads);
                FileStream transientHold = new FileStream(writeHeld, FileMode.Open, FileAccess.Read, FileShare.Write);
                int transientReReads = 0;
                try
                {
                    PendingModuleUpdates.MarkForUpdate("third", writeHeld, delegate
                    {
                        transientReReads++;
                        if (transientHold != null) { transientHold.Dispose(); transientHold = null; }
                    });
                }
                catch (IOException) { }
                finally { if (transientHold != null) transientHold.Dispose(); }
                ok &= Check(sb, "update: a hold that ends before a re-read loses nothing, the earlier ids and the new one all marked",
                    transientReReads == 1 && MarkerIdsForSelfTest(writeHeld) == "first,second,third");
                string readableMarker = Path.Combine(root, "pending-module-updates-readable.txt");
                File.WriteAllText(readableMarker, "first\nsecond\nthird\n", new UTF8Encoding(false));
                int readableReReads = 0;
                PendingModuleUpdates.MarkForUpdate("fourth", readableMarker, delegate { readableReReads++; });
                ok &= Check(sb, "update: WITNESS a readable marker is marked on the first read, with no re-read",
                    readableReReads == 0 && MarkerIdsForSelfTest(readableMarker) == "first,fourth,second,third");

                // IsStaged, which the Modules pane reads so a staged update shows as staged instead of being
                // offered again (feature/modules-update-all): it needs the marker AND the payload, because a
                // marked id with no payload applies nothing, and a payload nothing marks is swept as abandoned.
                string stagedMarker = Path.Combine(root, "pending-module-updates-staged.txt");
                string bothPayload = PendingModuleUpdates.PrepareStagingDirectory("both", stagingRoot);
                File.WriteAllText(Path.Combine(bothPayload, "Both.dll"), "staged");
                PendingModuleUpdates.MarkForUpdate("both", stagedMarker);
                PendingModuleUpdates.MarkForUpdate("markedonly", stagedMarker);
                string unmarkedPayload = PendingModuleUpdates.PrepareStagingDirectory("payloadonly", stagingRoot);
                File.WriteAllText(Path.Combine(unmarkedPayload, "PayloadOnly.dll"), "unmarked");
                ok &= Check(sb, "update: WITNESS IsStaged answers true for a marked id whose payload is in the staging folder",
                    PendingModuleUpdates.IsStaged("both", stagedMarker, stagingRoot));
                ok &= Check(sb, "update: IsStaged answers false for a marked id with no payload, and for a payload nothing marks",
                    !PendingModuleUpdates.IsStaged("markedonly", stagedMarker, stagingRoot) &&
                    !PendingModuleUpdates.IsStaged("payloadonly", stagedMarker, stagingRoot));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (pending update swap): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>The ids a marker names, lower-cased and sorted, comma-joined; "" for no marker and "?" for one
        /// that cannot be read, so a comparison names what is there whatever order a HashSet wrote it in.</summary>
        private static string MarkerIdsForSelfTest(string markerPath)
        {
            try
            {
                if (!File.Exists(markerPath)) return "";
                var ids = new List<string>();
                // The folder of each line (round 3: a line carries "<folder>\t<identity>").
                foreach (string line in File.ReadAllLines(markerPath))
                    if (!string.IsNullOrWhiteSpace(line)) ids.Add(PendingModuleRemovals.FolderOf(line).ToLowerInvariant());
                ids.Sort(StringComparer.Ordinal);
                return string.Join(",", ids);
            }
            catch (IOException) { return "?"; }
        }

        /// <summary>
        /// A module folder that cannot run must be REPORTED, not silently skipped. Before this the Modules pane
        /// had no way to tell a broken module from one waiting on a restart, so it offered "installed — restart
        /// to activate" forever and Uninstall — which deletes the module's settings and keys — was the only exit.
        ///
        /// Driven with real folders through the real loader rather than a stub, because the value is precisely
        /// that every early-return path in LoadFrom records something.
        /// </summary>
        private static bool FailuresAreReported(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("modulefail");
            bool ok = true;
            try
            {
                // A folder with nothing in it: the "no module DLL" path.
                Directory.CreateDirectory(Path.Combine(root, "emptymodule"));
                // A folder holding a DLL that implements nothing: the "no IModule type" path. The contract
                // assembly itself is a real, loadable DLL that contains no IModule implementation.
                string junk = Path.Combine(root, "junkmodule");
                Directory.CreateDirectory(junk);
                File.Copy(
                    Path.Combine(AppContext.BaseDirectory, "DesktopAICompanion.Contracts.dll"),
                    Path.Combine(junk, "junkmodule.dll"), true);
                // A folder whose DLL is not a managed assembly at all: the exception path.
                string corrupt = Path.Combine(root, "corruptmodule");
                Directory.CreateDirectory(corrupt);
                File.WriteAllText(Path.Combine(corrupt, "corruptmodule.dll"), "this is not an assembly");

                var host = new RecordingHost();
                using (var loader = new ModuleHost())
                {
                    int loaded = loader.LoadFrom(root, host, delegate { });
                    ok &= Check(sb, "failures: none of the three broken folders loaded", loaded == 0);

                    IReadOnlyList<ModuleLoadFailure> failures = loader.Failures;
                    ok &= Check(sb, "failures: all three are reported, not silently skipped", failures.Count == 3);

                    foreach (string expected in new[] { "emptymodule", "junkmodule", "corruptmodule" })
                    {
                        ModuleLoadFailure found = null;
                        foreach (ModuleLoadFailure f in failures)
                            if (string.Equals(f.Id, expected, StringComparison.OrdinalIgnoreCase)) found = f;
                        ok &= Check(sb, "failures: '" + expected + "' is reported with a reason",
                            found != null && !string.IsNullOrWhiteSpace(found.Reason));
                        // The reason reaches the user, so it must not be blamed on the wrong thing.
                        ok &= Check(sb, "failures: '" + expected + "' is not mislabelled as needing a newer app",
                            found != null && !found.NeedsNewerHost);
                    }

                    // The positive half, "a healthy load reports none", lives in Run() against the loader
                    // that actually loaded the bundled modules. It sat here on a fresh `new ModuleHost()`
                    // that never called LoadFrom, which no mutation of LoadFrom could fail (F347).
                }
            }
            catch (Exception ex) { ok = false; sb.AppendLine("EXC: " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// The shared-context channel, both halves, against the REAL CompanionHost.
        ///
        /// Written 2026-09-17 because the PUSH half had never executed. `ContextChanged` is raised by
        /// exactly one publisher (Reminder) and subscribed by nothing in the repo -- the one plausible
        /// consumer, Remembrance, reads `ReadContext` at the moment it uses the value instead. That is
        /// the right design and it is now recorded as a decision in docs/DESIGN-REGISTER.md, but it
        /// left an ABI event that had never been delivered to anyone.
        ///
        /// The last two assertions are the ones that make that decision CHECKABLE rather than a
        /// paragraph: the host retains every value, so a reader arriving late still gets it, while a
        /// SUBSCRIBER arriving late gets nothing at all. If those two ever stop being true, the reason
        /// Remembrance reads at use is gone and the register entry is wrong.
        /// </summary>
        private static bool SharedContextChannel(StringBuilder sb)
        {
            var host = new CompanionHost(null);
            var delivered = new System.Collections.Generic.List<string>();
            Action<string> subscriber = key => delivered.Add(key);
            host.ContextChanged += subscriber;

            host.PublishContext("a-module", "meeting", "{\"title\":\"standup\"}");
            bool ok = Check(sb, "context: publishing RAISES ContextChanged with the key",
                delivered.Count == 1 && delivered[0] == "meeting");
            ok &= Check(sb, "context: ...and the value reads back",
                host.ReadContext("meeting") == "{\"title\":\"standup\"}");

            // The raise is documented as best-effort: "a throwing subscriber must not take down the
            // publisher's tick". A module that throws in a handler would otherwise break Reminder.
            Action<string> thrower = key => { throw new InvalidOperationException("subscriber blew up"); };
            host.ContextChanged += thrower;
            bool publishSurvived = true;
            try { host.PublishContext("a-module", "meeting", "{}"); }
            catch { publishSurvived = false; }
            ok &= Check(sb, "context: a THROWING subscriber does not take down the publisher",
                publishSurvived);
            // ...and does not STARVE the subscribers after it (RA-280). One try/catch around the multicast
            // invoke satisfied the line above while the first thrower aborted every later handler in the
            // invocation list; the thrower here is already registered, so a subscriber added now sits after it.
            var afterThrower = new System.Collections.Generic.List<string>();
            Action<string> after = key => afterThrower.Add(key);
            host.ContextChanged += after;
            try { host.PublishContext("a-module", "meeting", "{}"); } catch { }
            ok &= Check(sb, "context: a subscriber registered after a throwing one is still delivered",
                afterThrower.Count == 1 && afterThrower[0] == "meeting");
            host.ContextChanged -= after;
            host.ContextChanged -= thrower;
            host.ContextChanged -= subscriber;

            ok &= Check(sb, "context: an empty key publishes nothing and reads back empty",
                host.ReadContext("") == "" && host.ReadContext(null) == "");

            // The retain guarantee, and its mirror. These two together are why reading at use beats
            // subscribing for a consumer that only needs the CURRENT value.
            int deliveredBefore = delivered.Count;
            host.PublishContext("a-module", "late", "42");
            var lateSubscriber = new System.Collections.Generic.List<string>();
            Action<string> late = key => lateSubscriber.Add(key);
            host.ContextChanged += late;
            ok &= Check(sb, "context: WITNESS a reader arriving after the publish still gets the value",
                host.ReadContext("late") == "42");
            ok &= Check(sb, "context: WITNESS a SUBSCRIBER arriving after the publish gets nothing",
                lateSubscriber.Count == 0 && delivered.Count == deliveredBefore);
            host.ContextChanged -= late;
            return ok;
        }

        /// <summary>
        /// ContextChanged fires on the UI thread whoever publishes (N-aibrain-standdown-01), as the ABI promises.
        /// The REAL CompanionHost is built under a pumped context installed on this thread, so it captures this
        /// thread as its UI thread and <see cref="PumpedContext"/> as the context to post to; a publish from a pool
        /// thread must then raise nothing on the pool thread, and the handler runs here when the queue is pumped.
        /// The WITNESS is the other half of the rule: a publish ON the UI thread is raised inline, before
        /// PublishContext returns, with nothing posted, so a module tick's publish still reaches its subscribers
        /// within that tick.
        /// </summary>
        private static bool ContextRaisedOnUiThread(StringBuilder sb)
        {
            System.Threading.SynchronizationContext previous = System.Threading.SynchronizationContext.Current;
            var ui = new PumpedContext();
            System.Threading.SynchronizationContext.SetSynchronizationContext(ui);
            bool ok = true;
            try
            {
                var host = new CompanionHost(null);
                int uiThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
                var raisedOn = new List<int>();
                Action<string> subscriber = key => { lock (raisedOn) raisedOn.Add(System.Threading.Thread.CurrentThread.ManagedThreadId); };
                host.ContextChanged += subscriber;

                host.PublishContext("a-module", "on-ui", "1");
                int raisedInline;
                lock (raisedOn) raisedInline = raisedOn.Count;
                ok &= Check(sb, "context: WITNESS a publish on the UI thread is raised inline, with nothing posted",
                    raisedInline == 1 && raisedOn[0] == uiThread && ui.Pending == 0);

                int poolThread = -1;
                bool onPool = false;
                using (var published = new System.Threading.ManualResetEventSlim(false))
                {
                    System.Threading.ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            poolThread = System.Threading.Thread.CurrentThread.ManagedThreadId;
                            onPool = System.Threading.Thread.CurrentThread.IsThreadPoolThread;
                            host.PublishContext("a-module", "from-pool", "2");
                        }
                        finally { published.Set(); }
                    });
                    bool returned = published.Wait(TimeSpan.FromSeconds(10));
                    int raisedBeforePump;
                    lock (raisedOn) raisedBeforePump = raisedOn.Count;
                    bool readsAtOnce = host.ReadContext("from-pool") == "2";
                    int pumped = ui.Pump();
                    bool onUiAfterPump;
                    lock (raisedOn) onUiAfterPump = raisedOn.Count == 2 && raisedOn[1] == uiThread;
                    ok &= Check(sb, "context: a publish from a pool thread raises ContextChanged on the UI thread, not the publisher's, raised-before-pump=" +
                            raisedBeforePump + " pumped=" + pumped,
                        returned && onPool && poolThread != uiThread && raisedBeforePump == 1 && pumped == 1 && onUiAfterPump);
                    ok &= Check(sb, "context: the value a pool thread published reads back before its posted raise lands", readsAtOnce);
                }
                host.ContextChanged -= subscriber;
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (context on the UI thread): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally { System.Threading.SynchronizationContext.SetSynchronizationContext(previous); }
            return ok;
        }

        /// <summary>A SynchronizationContext whose posts wait until the thread that owns it pumps them: the stand-in
        /// for the WinForms UI context, so "posted to the UI thread" is observable with no message loop. Send is not
        /// supported, because nothing under test may block on the UI thread.</summary>
        private sealed class PumpedContext : System.Threading.SynchronizationContext
        {
            private readonly Queue<KeyValuePair<System.Threading.SendOrPostCallback, object>> _posted =
                new Queue<KeyValuePair<System.Threading.SendOrPostCallback, object>>();

            public override void Post(System.Threading.SendOrPostCallback d, object state)
            {
                lock (_posted) _posted.Enqueue(new KeyValuePair<System.Threading.SendOrPostCallback, object>(d, state));
            }

            public override void Send(System.Threading.SendOrPostCallback d, object state)
            {
                throw new NotSupportedException("the self-test's UI context takes posts only");
            }

            public int Pending { get { lock (_posted) return _posted.Count; } }

            /// <summary>Run every queued post on the calling thread; the count run.</summary>
            public int Pump()
            {
                int ran = 0;
                while (true)
                {
                    KeyValuePair<System.Threading.SendOrPostCallback, object> next;
                    lock (_posted)
                    {
                        if (_posted.Count == 0) return ran;
                        next = _posted.Dequeue();
                    }
                    next.Key(next.Value);
                    ran++;
                }
            }
        }

        /// <summary>
        /// The pet-manager permission gate. A module that did not declare ModulePermissions.Companions must get a
        /// service that refuses everything rather than an exception or a null, so a module written against a
        /// permission it forgot to declare fails legibly instead of crashing. Asserted against the REAL
        /// CompanionHost (with no StartUp, which is also the "host not running" degradation path), not a fake.
        /// </summary>
        private static bool PetManagerPermissionGate(StringBuilder sb)
        {
            var host = new CompanionHost(null);
            ICompanionManager denied = host.GetCompanionManager("a-module-that-declared-nothing");
            bool ok = Check(sb, "pets: an undeclared module still gets a service, never null", denied != null);
            if (denied == null) return false;

            string error;
            ok &= Check(sb, "pets: refuses to validate, with a reason",
                !denied.ValidateXml("<xml/>", out error) && !string.IsNullOrEmpty(error));
            ok &= Check(sb, "pets: refuses to preview, with a reason",
                denied.SpawnPreview("<xml/>", out error) == null && !string.IsNullOrEmpty(error));
            // The whole-pack preview (1.10.0) is a separate interface the refusing manager implements too, so a module
            // without the permission reads the reason rather than a null cast that looks like an older host.
            ICompanionPackPreview deniedPacks = denied as ICompanionPackPreview;
            ok &= Check(sb, "pets: refuses a whole-pack preview, with a reason (1.10.0 interface)",
                deniedPacks != null
                && deniedPacks.SpawnPackPreview(new Dictionary<string, string> { { "Alpha", "<xml/>" } }, "Alpha", out error) == null
                && !string.IsNullOrEmpty(error) && error.Contains("Companions permission"));
            // The same refusing instance answers a DECLARING module that asks during its own Init (the gate reads the
            // loaded list, which gains a module only after Init returns), so the reason must name that cause as well
            // as the missing flag. Until N-audit-1106-133 it named only the flag.
            string initReason;
            ok &= Check(sb, "pets: the refusal reason also names a call made during the module's own Init (N-audit-1106-133)",
                !denied.ValidateXml("<xml/>", out initReason) && initReason != null
                && initReason.Contains("Companions permission") && initReason.Contains("during its own Init"));
            ICompanionPackPreview noRuntime = new CompanionManagerBridge(null, host);
            string noRuntimeError;
            ok &= Check(sb, "WITNESS a granted manager with no pet runtime behind it answers a pack preview with a reason, not a throw",
                noRuntime.SpawnPackPreview(new Dictionary<string, string> { { "Alpha", "<xml/>" } }, "Alpha", out noRuntimeError) == null
                && noRuntimeError == "No pet runtime.");
            ok &= Check(sb, "pets: refuses to install and to uninstall",
                !denied.InstallType("x", "<xml/>", out error) && !denied.UninstallType("x", out error));
            // ---- lane bl/b ----
            // The create-new install and the whole listing (ICompanionInstallNew, added after 1.12.0): refused with the
            // reason too, so a module without the permission does not read a null cast as an older host.
            ICompanionInstallNew deniedNew = denied as ICompanionInstallNew;
            IReadOnlyList<CompanionTypeInfo> deniedTypes;
            string listError;
            ok &= Check(sb, "pets: refuses a create-new install and a whole listing, with a reason (bl/b, ICompanionInstallNew)",
                deniedNew != null && !deniedNew.InstallNewType("x", "<xml/>", out error) && error != null && error.Contains("Companions permission")
                && !deniedNew.TryInstalledTypes(out deniedTypes, out listError) && deniedTypes == null && listError != null && listError.Contains("Companions permission"));
            ok &= Check(sb, "pets: refuses to spawn or remove", !denied.SpawnOne("eSheep") && !denied.RemoveOne("eSheep"));
            ok &= Check(sb, "pets: enumerations come back empty rather than throwing",
                denied.InstalledTypes().Count == 0 && denied.OnScreenMix().Count == 0);
            string readXml;
            ok &= Check(sb, "pets: refuses to read a type's xml, with a reason (1.8.0 member)",
                !denied.TryReadTypeXml("eSheep", out readXml, out error) &&
                readXml == null && !string.IsNullOrEmpty(error));
            ok &= Check(sb, "pets: still reports the real cap so a module can size its UI",
                denied.MaxCompanions == StartUp.MAX_SHEEPS);
            ok &= Check(sb, "pets: reports no library path when the permission is missing",
                denied.CompanionsDirectory == "");

            // The two members added in 1.4.7, asserted against the REAL CompanionHost with no StartUp behind it --
            // which is also the "host not running" degradation path. Both must answer rather than throw,
            // because a module owning a window queries the theme while building UI, and a module logging a
            // diagnostic must never be punished for the log being unavailable.
            bool themeAnswered = true;
            try { bool unused = host.IsDarkTheme; }
            catch { themeAnswered = false; }
            ok &= Check(sb, "theme: IsDarkTheme answers even with no settings behind it", themeAnswered);

            bool logSurvived = true;
            try
            {
                host.Log("a-module", "self-test line");
                host.Log(null, "no id");
                host.Log("a-module", null);
            }
            catch { logSurvived = false; }
            ok &= Check(sb, "log: accepts a line, and tolerates a null id or message", logSurvived);
            return ok;
        }

        /// <summary>
        /// The MinHostVersion load gate. Two halves: the rule table (pure, so it runs even on a payload with
        /// no dev modules), then the real wiring through ModuleHost.LoadFrom. The wiring half lies about the
        /// HOST's version rather than shipping a purpose-built too-new module, and asserts the refusal happens
        /// BEFORE Init -- a module the host cannot satisfy must not get to contribute anything, subscribe to
        /// anything, or touch the host at all.
        /// </summary>
        private static bool MinHostVersionGate(StringBuilder sb, string modulesRoot, string scratch)
        {
            string reason;
            bool ok = Check(sb, "gate: an older requirement loads",
                ModuleHostRequirement.IsSatisfied("1.5.0", "1.0.0", out reason) && reason.Length == 0);
            ok &= Check(sb, "gate: an exactly-equal requirement loads",
                ModuleHostRequirement.IsSatisfied("1.5.0", "1.5.0", out reason));
            ok &= Check(sb, "gate: a shorter requirement (1.5) loads on 1.5.0",
                ModuleHostRequirement.IsSatisfied("1.5.0", "1.5", out reason));
            ok &= Check(sb, "gate: a NEWER requirement is refused, with a reason",
                !ModuleHostRequirement.IsSatisfied("1.5.0", "1.6.0", out reason) && reason.Length > 0);
            ok &= Check(sb, "gate: a newer requirement one patch up is refused",
                !ModuleHostRequirement.IsSatisfied("1.5.0", "1.5.1", out reason));
            ok &= Check(sb, "gate: a semver-tagged requirement still compares (1.6.0-beta > 1.5.0)",
                !ModuleHostRequirement.IsSatisfied("1.5.0", "1.6.0-beta", out reason));
            ok &= Check(sb, "gate: no requirement loads (every module shipped so far predates the gate)",
                ModuleHostRequirement.IsSatisfied("1.5.0", null, out reason) &&
                ModuleHostRequirement.IsSatisfied("1.5.0", "", out reason) &&
                ModuleHostRequirement.IsSatisfied("1.5.0", "   ", out reason));
            ok &= Check(sb, "gate: an unparseable requirement loads with a note, not a refusal",
                ModuleHostRequirement.IsSatisfied("1.5.0", "dev", out reason) && reason.Length > 0);
            ok &= Check(sb, "gate: an unparseable HOST version never refuses anything",
                ModuleHostRequirement.IsSatisfied("selftest", "9.9.9", out reason) && reason.Length > 0);
            // Parts left out are 0 (N-audit-1106-238): System.Version ordered 1.11.0.0 above 1.11.0 and refused "2".
            ok &= Check(sb, "gate: a four-part requirement equal to the host (1.11.0.0 on 1.11.0) loads",
                ModuleHostRequirement.IsSatisfied("1.11.0", "1.11.0.0", out reason) && reason.Length == 0);
            string onePart;
            bool onePartLoads = ModuleHostRequirement.IsSatisfied("1.11.0", "2", out onePart);
            ok &= Check(sb, "gate: a one-part requirement (2) is enforced, not read as a typo (" + onePart + ")",
                !onePartLoads && onePart == "needs host 2.0.0 or newer (this host is 1.11.0)");
            ok &= Check(sb, "gate: WITNESS a four-part requirement one revision up (1.11.0.1) is refused",
                !ModuleHostRequirement.IsSatisfied("1.11.0", "1.11.0.1", out reason) && reason.Contains("1.11.0.1"));

            // Wiring: the real loader, the real testmodule (which declares MinHostVersion 1.0.0).
            if (!Directory.Exists(Path.Combine(modulesRoot, "testmodule")))
            {
                sb.AppendLine("SKIP: no bundled test module for the MinHostVersion wiring half");
                return ok;
            }

            var tooOld = new RecordingHost { HostVersionValue = "0.0.1", StorageRoot = scratch };
            using (var loader = new ModuleHost())
            {
                int loaded = loader.LoadFrom(modulesRoot, tooOld, s => sb.AppendLine("  " + s));
                // The unstated rule this line rests on, stated (RA-293): EVERY bundled module declares a
                // MinHostVersion floor. One that declared none would load into the 0.0.1 host and fail here,
                // which is the right outcome, since the gate itself is pinned by RefusalKeyedByFolder on an
                // isolated testmodule copy and this line is about the payload, not the gate.
                ok &= Check(sb, "wiring: a host below every module's MinHostVersion loads nothing (every bundled module declares a floor)", loaded == 0);
                ok &= Check(sb, "wiring: a refused module contributes no tray item and no pane (refused before Init)",
                    tooOld.TrayItems.Count == 0 && tooOld.OptionsPanes.Count == 0);
                tooOld.RaiseCompanionPoked(new PokeInfo { Pet = new FakeCompanion(), PokeCount = 1 });
                ok &= Check(sb, "wiring: a refused module never subscribed to anything", tooOld.LastSayAll == null);
            }

            var satisfied = new RecordingHost { HostVersionValue = "1.5.0", StorageRoot = scratch };
            using (var loader = new ModuleHost())
            {
                int loaded = loader.LoadFrom(modulesRoot, satisfied, s => sb.AppendLine("  " + s));
                ok &= Check(sb, "wiring: a satisfying host version loads the modules normally", loaded >= 1);
                ok &= Check(sb, "wiring: and they contribute as usual", satisfied.TrayItems.Count >= 1);
                loader.ShutdownAll(s => sb.AppendLine("  " + s));
            }
            return ok;
        }

        /// <summary>
        /// The weekly cadence for module and pet update checks.
        ///
        /// Replaces a month-granularity "yyyy-MM" stamp. That shape could only ever answer "has the calendar
        /// month changed", and it came with a fresh-install seed that stamped WITHOUT checking, so a new
        /// install could not learn about a module update until the following month. Both are gone; the rule
        /// is now the same clock-injectable AppUpdateCheck.ShouldCheck the app's own version check uses, at a
        /// different interval.
        ///
        /// The cases that matter are the boundary and the two ways a stamp can be useless.
        /// </summary>
        private static bool WeeklyCheckSchedule(StringBuilder sb)
        {
            DateTimeOffset now = new DateTimeOffset(2026, 3, 14, 12, 0, 0, TimeSpan.Zero);
            TimeSpan week = AppUpdateCheck.ContentInterval;

            bool ok = Check(sb, "weekly: the interval is seven days", week == TimeSpan.FromDays(7));
            ok &= Check(sb, "weekly: a check from six days and 23 hours ago is not due yet",
                !AppUpdateCheck.ShouldCheck(true, now - TimeSpan.FromDays(7) + TimeSpan.FromHours(1), now, week));
            ok &= Check(sb, "weekly: a check from exactly a week ago is due",
                AppUpdateCheck.ShouldCheck(true, now - week, now, week));
            // The bug the old seed-without-checking branch caused: a fresh install went blind for a whole
            // month. MinValue means "never checked", which must read as DUE, not as recently checked.
            ok &= Check(sb, "weekly: never having checked is due, so a fresh install is not blind",
                AppUpdateCheck.ShouldCheck(true, DateTimeOffset.MinValue, now, week));
            // A stamp in the future can only come from a clock change. Treating it as "recent" would go
            // quiet until the clock caught up, which could be years.
            ok &= Check(sb, "weekly: a stamp in the future is due (the clock moved backwards)",
                AppUpdateCheck.ShouldCheck(true, now + TimeSpan.FromDays(30), now, week));
            ok &= Check(sb, "weekly: switching the check off stops it regardless of the stamp",
                !AppUpdateCheck.ShouldCheck(false, DateTimeOffset.MinValue, now, week));

            // The six encode/decode assertions here went with Encode and Decode themselves on
            // 2026-09-17. They asserted that a cache round-tripped, and nothing read the cache: the
            // settings key was write-only, so the format was correct and pointless. An assertion
            // whose subject has no consumer is not coverage, it is ballast that makes a suite look
            // thorough -- and it would have kept the dead code alive by appearing to justify it.

            return ok;
        }

        /// <summary>
        /// The one version rule shared by the Update button and the weekly check. Newer offers, equal and older
        /// do not, and an unparseable version on either side offers NOTHING — a guess there becomes an update
        /// prompt that survives being accepted.
        /// </summary>
        private static bool UpdateScanVersionRule(StringBuilder sb)
        {
            var catalog = new RemoteCatalog();
            catalog.Modules.Add(new CatalogModule { Id = "demo", Name = "Demo", Version = "1.1.1" });
            catalog.Modules.Add(new CatalogModule { Id = "weird", Name = "Weird", Version = "not-a-version" });

            bool ok = Check(sb, "scan: a newer catalog version is offered",
                ModuleUpdateScan.FindUpdate(catalog, "demo", "1.1.0") != null);
            ok &= Check(sb, "scan: an equal version is not offered",
                ModuleUpdateScan.FindUpdate(catalog, "demo", "1.1.1") == null);
            ok &= Check(sb, "scan: an older catalog version is not offered",
                ModuleUpdateScan.FindUpdate(catalog, "demo", "1.2.0") == null);
            ok &= Check(sb, "scan: an unknown id is not offered",
                ModuleUpdateScan.FindUpdate(catalog, "absent", "1.0.0") == null);
            ok &= Check(sb, "scan: an unparseable installed version offers nothing",
                ModuleUpdateScan.FindUpdate(catalog, "demo", "dev") == null);
            ok &= Check(sb, "scan: an unparseable catalog version offers nothing",
                ModuleUpdateScan.FindUpdate(catalog, "weird", "1.0.0") == null);
            ok &= Check(sb, "scan: no catalog (never fetched) offers nothing",
                ModuleUpdateScan.FindUpdate(null, "demo", "1.1.0") == null);

            // What the weekly balloon may announce is what this host can RUN (N-modules-update-all-01): the loader's
            // question, ModuleHostRequirement, asked inside the scan with the host version, so the balloon cannot
            // name an update the Modules pane shows as "needs a newer app". Three updates on offer: one with no
            // floor, one whose floor this host meets exactly, one whose floor it does not. The WITNESS is the same
            // catalog on a host new enough, which offers all three: the filter is the floor, not the module.
            var floors = new RemoteCatalog();
            floors.Modules.Add(new CatalogModule { Id = "nofloor", Name = "No Floor", Version = "1.1.0" });
            floors.Modules.Add(new CatalogModule { Id = "metfloor", Name = "Met Floor", Version = "1.1.0", MinHostVersion = "1.6.1" });
            floors.Modules.Add(new CatalogModule { Id = "highfloor", Name = "High Floor", Version = "2.0.0", MinHostVersion = "9.0.0" });
            var loadedForFloors = new List<IModule>
            {
                new UpdateScanModule("nofloor", "1.0.0"), new UpdateScanModule("metfloor", "1.0.0"), new UpdateScanModule("highfloor", "1.0.0"),
            };
            var heldBack = new List<string>();
            List<ModuleUpdateOffer> runnable = ModuleUpdateScan.FindUpdates(floors, loadedForFloors, "1.6.1", heldBack);
            ok &= Check(sb, "scan: the weekly check leaves out an update whose MinHostVersion this host cannot satisfy, offered=" +
                    ModuleUpdateScan.Describe(runnable),
                runnable.Count == 2 && runnable[0].Id == "nofloor" && runnable[1].Id == "metfloor" &&
                heldBack.Count == 1 && heldBack[0].StartsWith("High Floor 2.0.0: needs host 9.0.0", StringComparison.Ordinal));
            ok &= Check(sb, "scan: WITNESS on a host new enough the same catalog offers all three",
                ModuleUpdateScan.FindUpdates(floors, loadedForFloors, "9.0.0", null).Count == 3);

            var offers = new List<ModuleUpdateOffer>
            {
                new ModuleUpdateOffer { Offered = catalog.Modules[0], InstalledVersion = "1.1.0" },
            };
            ok &= Check(sb, "scan: one offer describes as 'Demo 1.1.1'", ModuleUpdateScan.Describe(offers) == "Demo 1.1.1");
            offers.Add(new ModuleUpdateOffer { Offered = new CatalogModule { Id = "b", Name = "Bee", Version = "2.0" }, InstalledVersion = "1.0" });
            ok &= Check(sb, "scan: two offers read as a sentence", ModuleUpdateScan.Describe(offers) == "Demo 1.1.1 and Bee 2.0");
            ok &= Check(sb, "scan: no offers describe as empty", ModuleUpdateScan.Describe(new List<ModuleUpdateOffer>()) == "");
            return ok;
        }

        /// <summary>
        /// The scratch-root sweep (<see cref="SelfTestScratch"/>). Four self-tests load a module through a
        /// collectible AssemblyLoadContext and so physically cannot delete their own temp directory on the way
        /// out; cleanup is deferred to the NEXT run's sweep. That makes the sweep the only thing standing
        /// between this suite and an unbounded pile of directories in %TEMP%, which is exactly what it had
        /// already produced, so it gets asserted directly rather than assumed.
        ///
        /// The fresh-root case is the control that matters: a sweep which deleted everything would still pass
        /// the aged assertion, and would then delete a concurrently running instance's scratch out from under
        /// it.
        /// </summary>
        private static bool ScratchSweep(StringBuilder sb)
        {
            bool ok = true;
            string aged = Path.Combine(Path.GetTempPath(), SelfTestScratch.NameFor("sweepprobe-aged"));
            string fresh = Path.Combine(Path.GetTempPath(), SelfTestScratch.NameFor("sweepprobe-fresh"));
            // Deliberately hand-built rather than via NameFor: it stands in for a harness that has since
            // been renamed, which is how the real orphans were created.
            string legacy = Path.Combine(Path.GetTempPath(), "dp-legacyprobe-" + Guid.NewGuid().ToString("N"));
            string live = null;
            try
            {
                // Aged, and NOT empty: a sweep that only removes empty directories would leak every real one.
                Directory.CreateDirectory(aged);
                File.WriteAllText(Path.Combine(aged, "payload.txt"), "x");
                Directory.SetLastWriteTimeUtc(aged, DateTime.UtcNow - SelfTestScratch.Age - TimeSpan.FromMinutes(5));

                Directory.CreateDirectory(fresh);

                Directory.CreateDirectory(legacy);
                File.WriteAllText(Path.Combine(legacy, "payload.txt"), "x");
                Directory.SetLastWriteTimeUtc(legacy, DateTime.UtcNow - SelfTestScratch.Age - TimeSpan.FromMinutes(5));

                live = SelfTestScratch.Create("sweepprobe-live");   // Create() sweeps before it creates
                ok &= Check(sb, "scratch: Create returns a directory that exists", Directory.Exists(live));
                ok &= Check(sb, "scratch: an aged root is swept, contents and all", !Directory.Exists(aged));
                ok &= Check(sb, "scratch: a fresh root survives the sweep", Directory.Exists(fresh));
                // The case that actually leaked: a root whose name does NOT follow the current convention.
                // The sweep used to require a "-selftest-" marker, so when a harness was renamed its orphans
                // became uncollectable -- 61 of them, the oldest a month old, from dp-petmgr-<guid> code that
                // no longer exists in the tree. Every assertion above uses NameFor(), so all of them passed
                // while this leaked. Age is the only safe question to ask about a dp- scratch directory.
                ok &= Check(sb, "scratch: an aged root NOT matching the current naming is still swept",
                    !Directory.Exists(legacy));

                string detail;
                ok &= Check(sb, "scratch: TryRelease removes a root it can delete",
                    SelfTestScratch.TryRelease(live, out detail) && !Directory.Exists(live));
                ok &= Check(sb, "scratch: releasing an absent path is not an error",
                    SelfTestScratch.TryRelease(live, out detail));
                ok &= Check(sb, "scratch: releasing a null path is not an error",
                    SelfTestScratch.TryRelease(null, out detail));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (scratch sweep): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(aged)) Directory.Delete(aged, true); } catch { }
                try { if (Directory.Exists(fresh)) Directory.Delete(fresh, true); } catch { }
                try { if (Directory.Exists(legacy)) Directory.Delete(legacy, true); } catch { }
                try { if (live != null && Directory.Exists(live)) Directory.Delete(live, true); } catch { }
            }
            return ok;
        }

        /// <summary>Whether a poke responder registered under <paramref name="moduleId"/> is in the host's chain.</summary>
        private static bool HasResponderModule(CompanionHost host, string moduleId)
        {
            foreach (string id in host.PokeResponderModuleIds)
                if (string.Equals(id, moduleId, StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>Mark an id and read the marker back: the positive control for the throwing-write checks.</summary>
        private static bool MarkThenRead(string id, string markerPath)
        {
            PendingModuleRemovals.MarkForRemoval(id, markerPath);
            return File.Exists(markerPath) && MarkerIdsForSelfTest(markerPath) == id;
        }

        /// <summary>
        /// FindModuleDll picks the module's OWN assembly from a folder not named after it (RA-291). The fallback
        /// excluded only Contracts.dll, and every module folder also ships ModuleKit.dll, so a sideloaded
        /// weather-pet/ holding WeatherPet.dll had DesktopAICompanion.ModuleKit.dll chosen (it sorts first)
        /// and was refused as "no type implementing IModule". The deps.json names the assembly, as
        /// Invoke-SelfTests.ps1 already relies on; without one the host's own DLLs are skipped.
        /// </summary>
        private static bool ModuleDllDiscovery(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-dll");
            bool ok = true;
            try
            {
                string sideloaded = Path.Combine(root, "weather-pet");
                Directory.CreateDirectory(sideloaded);
                File.WriteAllText(Path.Combine(sideloaded, "DesktopAICompanion.Contracts.dll"), "shared contract");
                File.WriteAllText(Path.Combine(sideloaded, "DesktopAICompanion.ModuleKit.dll"), "the helper library");
                File.WriteAllText(Path.Combine(sideloaded, "WeatherPet.dll"), "the module");
                File.WriteAllText(Path.Combine(sideloaded, "WeatherPet.deps.json"), "{}");
                string picked = ModuleHost.FindModuleDll(sideloaded);
                ok &= Check(sb, "dll: a folder not named after its assembly yields the assembly its deps.json names",
                    picked != null && Path.GetFileName(picked) == "WeatherPet.dll");

                File.Delete(Path.Combine(sideloaded, "WeatherPet.deps.json"));
                picked = ModuleHost.FindModuleDll(sideloaded);
                ok &= Check(sb, "dll: without a deps.json the host's own DLLs are skipped, never chosen as the module",
                    picked != null && Path.GetFileName(picked) == "WeatherPet.dll");

                string named = Path.Combine(root, "named");
                Directory.CreateDirectory(named);
                File.WriteAllText(Path.Combine(named, "DesktopAICompanion.ModuleKit.dll"), "the helper library");
                File.WriteAllText(Path.Combine(named, "named.dll"), "the module");
                ok &= Check(sb, "dll: WITNESS a folder named after its assembly still yields <folder>.dll first",
                    Path.GetFileName(ModuleHost.FindModuleDll(named) ?? "") == "named.dll");

                string onlyHost = Path.Combine(root, "onlyhost");
                Directory.CreateDirectory(onlyHost);
                File.WriteAllText(Path.Combine(onlyHost, "DesktopAICompanion.ModuleKit.dll"), "the helper library");
                ok &= Check(sb, "dll: a folder holding only the host's DLLs yields nothing, so the loader says 'no module DLL'",
                    ModuleHost.FindModuleDll(onlyHost) == null);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (module dll discovery): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        // ================= lane feature/host-abi-180: the shared Claude Code sign-in store (host 1.8.0) =================

        private const string SyntheticToken = "sk-ant-oat01-SYNTHETIC-abi180-first";
        private const string SyntheticOther = "sk-ant-oat01-SYNTHETIC-abi180-other";

        /// <summary>
        /// BACKLOG N-cli-token-02 and the binding design review of 2026-10-29: the host's IHostCredentials, cast from a real
        /// CompanionHost, over a scratch store. The gate (a declaration AND a recorded grant, on every verb; an unknown id),
        /// the DPAPI round trip and the value never in the file or the log, the four content states, the store's life
        /// (never used, saved, removed: an import only while never used or holding nothing usable, never after a save or a
        /// removal, and the compare-and-set under the lock, with two threads racing an import), Remove's outcomes, a lock
        /// held elsewhere, and the change event: once per commit, with the revision, after the commit, and a throwing
        /// handler skipped while the others still run.
        /// </summary>
        private static bool SharedSignInStore(StringBuilder sb, string isolatedDataRoot)
        {
            bool ok = true;
            string dir = SelfTestScratch.Create("credentials");
            try
            {
                // The shipped host with no app behind it: no module is loaded, so every caller is refused before any disk.
                IHostCredentials bare = new CompanionHost(null) as IHostCredentials;
                ok &= Check(sb, "abi180: store: the host's IHost is an IHostCredentials, as the ABI promises", bare != null);
                if (bare == null) return ok;
                HostCredentialReading bareRead = bare.ReadCredential("aibrain", HostCredentialId.ClaudeCodeSignIn);
                HostCredentialCommit bareSave = bare.TrySaveCredential("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken);
                ok &= Check(sb, "abi180: store: with no loaded module behind it the shipped host refuses every caller, Denied, and writes nothing (" +
                    bareRead.State + ", " + bareSave.Outcome + ")",
                    bareRead.State == HostCredentialState.Denied && bareRead.Value == null && bareSave.Outcome == HostCredentialOutcome.Denied &&
                    !File.Exists(Path.Combine(HostCredentialStore.DefaultDirectory, HostCredentialStore.ClaudeCodeSignInFileName)));

                // ONE log for every store this section builds (N-audit-1106-240), so "no log line carries a value" below reads
                // the lines of the NotAToken, Unreadable, compare-and-set, race and lock-timeout paths too, not only this
                // store's. Locked: the race store logs from two threads.
                var log = new List<string>();
                Action<string, string> logSink = delegate (string id, string line) { lock (log) log.Add((id ?? "") + ": " + line); };
                var store = new HostCredentialStore(dir,
                    delegate (string id) { return id == "aibrain" || id == "remembrance" || id == "ungranted"; },
                    logSink);
                var host = new CompanionHost(null, store);
                IHostCredentials creds = host;
                var events = new List<long>();
                int throwingCalls = 0;
                // Each handler added inside its module's Init, as a module adds it: the host hands CredentialChanged only to a
                // module allowed the sign-in, and knows a handler's module from the Init that added it (BACKLOG
                // N-audit-runner-02). Beside AI Brain's two, one of a module declaring the flag with no grant, one of a module
                // not declaring it, and one added outside any Init, each counting what it hears.
                int ungrantedHeard = 0, undeclaredHeard = 0, unattributedHeard = 0;
                host.BeginModuleInit("aibrain");
                creds.CredentialChanged += delegate (HostCredentialId id, long revision) { throwingCalls++; throw new InvalidOperationException("a module's handler threw"); };
                creds.CredentialChanged += delegate (HostCredentialId id, long revision) { lock (events) events.Add(id == HostCredentialId.ClaudeCodeSignIn ? revision : -999); };
                host.EndModuleInit();
                host.BeginModuleInit("ungranted");
                creds.CredentialChanged += delegate { ungrantedHeard++; };
                host.EndModuleInit();
                host.BeginModuleInit("fortunes");
                creds.CredentialChanged += delegate { undeclaredHeard++; };
                host.EndModuleInit();
                creds.CredentialChanged += delegate { unattributedHeard++; };
                string envelope = Path.Combine(dir, HostCredentialStore.ClaudeCodeSignInFileName);

                // THE GATE. Not declared: Denied. Declared and not allowed: ConsentRequired. Neither writes, imports or moves.
                var undeclared = new List<string>();
                undeclared.Add(creds.ReadCredential("fortunes", HostCredentialId.ClaudeCodeSignIn).State.ToString());
                undeclared.Add(creds.TrySaveCredential("fortunes", HostCredentialId.ClaudeCodeSignIn, SyntheticToken).Outcome.ToString());
                undeclared.Add(creds.ImportCredentialIfUnset("fortunes", HostCredentialId.ClaudeCodeSignIn, SyntheticToken).Outcome.ToString());
                undeclared.Add(creds.RemoveCredential("fortunes", HostCredentialId.ClaudeCodeSignIn).Outcome.ToString());
                ok &= Check(sb, "abi180: store: a module that does not declare ClaudeCodeSignIn is refused Denied on every verb, and nothing is written (" +
                    string.Join(", ", undeclared.ToArray()) + ")",
                    string.Join(",", undeclared.ToArray()) == "Denied,Denied,Denied,Denied" && !File.Exists(envelope));
                var ungranted = new List<string>();
                ungranted.Add(creds.ReadCredential("ungranted", HostCredentialId.ClaudeCodeSignIn).State.ToString());
                ungranted.Add(creds.TrySaveCredential("ungranted", HostCredentialId.ClaudeCodeSignIn, SyntheticToken).Outcome.ToString());
                ungranted.Add(creds.ImportCredentialIfUnset("ungranted", HostCredentialId.ClaudeCodeSignIn, SyntheticToken).Outcome.ToString());
                ungranted.Add(creds.RemoveCredential("ungranted", HostCredentialId.ClaudeCodeSignIn).Outcome.ToString());
                ok &= Check(sb, "abi180: store: a module that declares it without the user's grant is refused ConsentRequired on every verb, and nothing is written (" +
                    string.Join(", ", ungranted.ToArray()) + ")",
                    string.Join(",", ungranted.ToArray()) == "ConsentRequired,ConsentRequired,ConsentRequired,ConsentRequired" && !File.Exists(envelope));
                bool loggedRefusals = false;
                lock (log) foreach (string line in log) if (line.StartsWith("ungranted: credentials: read refused: not-allowed", StringComparison.Ordinal)) loggedRefusals = true;
                ok &= Check(sb, "abi180: store: a refusal is logged by module id and reason", loggedRefusals);
                ok &= Check(sb, "abi180: store: an id this host does not know is Denied",
                    creds.ReadCredential("aibrain", (HostCredentialId)99).State == HostCredentialState.Denied);

                bool granted = HostCredentialStore.SetGrant(dir, "aibrain", true, null) && HostCredentialStore.SetGrant(dir, "Remembrance", true, null);
                ok &= Check(sb, "abi180: store: WITNESS a recorded grant lets a declaring module in, ids compared as the loader compares them",
                    granted && HostCredentialStore.IsGranted(dir, "AIBRAIN") && HostCredentialStore.IsGranted(dir, "remembrance") &&
                    !HostCredentialStore.IsGranted(dir, "ungranted"));
                // A RECORDED ALLOW IS ANNOUNCED (N-final-host-02): a grant commits no envelope, and a module refused until now
                // heard no other module's commit either, so its pane kept its refused readings. AI Brain's two handlers hear
                // its Allow once, at the store's current revision (0, never used); nobody else hears it. Counted afresh below.
                ok &= Check(sb, "final-host: store: a recorded Allow raises CredentialChanged to that module at the store's current revision (" +
                    string.Join(",", events.ConvertAll<string>(delegate (long r) { return r.ToString(); }).ToArray()) + "; thrower " + throwingCalls +
                    "; others " + ungrantedHeard + "," + undeclaredHeard + "," + unattributedHeard + ")",
                    events.Count == 1 && events[0] == 0 && throwingCalls == 1 && ungrantedHeard == 0 && undeclaredHeard == 0 && unattributedHeard == 0);
                lock (events) events.Clear();
                throwingCalls = 0;

                // NEVER USED, then SAVED: DPAPI round trip, shared by every allowed module, one event with the revision.
                HostCredentialReading virgin = creds.ReadCredential("aibrain", HostCredentialId.ClaudeCodeSignIn);
                ok &= Check(sb, "abi180: store: a store never used reads None at revision 0",
                    virgin.State == HostCredentialState.None && virgin.Revision == 0 && virgin.Value == null);
                HostCredentialCommit saved = creds.TrySaveCredential("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken);
                HostCredentialReading other = creds.ReadCredential("remembrance", HostCredentialId.ClaudeCodeSignIn);
                ok &= Check(sb, "abi180: store: a save is read back by every allowed module, the same token at the revision it committed (" +
                    saved.Outcome + " " + saved.Revision + ", " + other.State + " " + other.Revision + ")",
                    saved.Outcome == HostCredentialOutcome.Saved && saved.Revision == 1 && other.State == HostCredentialState.Saved &&
                    other.Value == SyntheticToken && other.Revision == 1);
                string onDisk = File.Exists(envelope) ? File.ReadAllText(envelope) : "";
                bool unseals = false;
                try
                {
                    var o = System.Text.Json.Nodes.JsonNode.Parse(onDisk) as System.Text.Json.Nodes.JsonObject;
                    byte[] clear = System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(o["sealed"].GetValue<string>()),
                        HostCredentialStore.Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
                    unseals = Encoding.UTF8.GetString(clear) == SyntheticToken;
                }
                catch { unseals = false; }
                ok &= Check(sb, "abi180: store: the file holds the token DPAPI-sealed for this user with the host's entropy, never in the clear",
                    onDisk.Length > 0 && onDisk.IndexOf(SyntheticToken, StringComparison.Ordinal) < 0 && unseals &&
                    dir.Length > 0 && Path.GetDirectoryName(envelope) == dir);
                ok &= Check(sb, "abi180: store: a commit raises CredentialChanged once, with its revision, and a handler that throws is skipped while the next still runs (" +
                    string.Join(",", events.ConvertAll<string>(delegate (long r) { return r.ToString(); }).ToArray()) + "; thrower " + throwingCalls + ")",
                    events.Count == 1 && events[0] == 1 && throwingCalls == 1);
                ok &= Check(sb, "final-host: store: CredentialChanged reaches only a module allowed the sign-in; one declaring it without the grant, one not declaring it and a handler added outside any Init hear nothing (" +
                    ungrantedHeard + ", " + undeclaredHeard + ", " + unattributedHeard + ")",
                    events.Count == 1 && ungrantedHeard == 0 && undeclaredHeard == 0 && unattributedHeard == 0);

                // NO RESURRECTION. An import over a saved store is refused; Remove closes the store; an import after it too.
                HostCredentialCommit overSaved = creds.ImportCredentialIfUnset("remembrance", HostCredentialId.ClaudeCodeSignIn, SyntheticOther);
                ok &= Check(sb, "abi180: store: an import over a saved token is NotImported, the saved one kept and nothing announced (" + overSaved.Outcome + ")",
                    overSaved.Outcome == HostCredentialOutcome.NotImported && overSaved.Revision == 1 &&
                    creds.ReadCredential("aibrain", HostCredentialId.ClaudeCodeSignIn).Value == SyntheticToken && events.Count == 1);
                HostCredentialCommit removed = creds.RemoveCredential("remembrance", HostCredentialId.ClaudeCodeSignIn);
                HostCredentialReading afterRemove = creds.ReadCredential("aibrain", HostCredentialId.ClaudeCodeSignIn);
                ok &= Check(sb, "abi180: store: Remove through one module removes it for every module, at a new revision, announced once (" +
                    removed.Outcome + " " + removed.Revision + ", " + afterRemove.State + ")",
                    removed.Outcome == HostCredentialOutcome.Removed && removed.Revision == 2 && afterRemove.State == HostCredentialState.None &&
                    afterRemove.Revision == 2 && events.Count == 2 && events[1] == 2);
                HostCredentialCommit lateImport = creds.ImportCredentialIfUnset("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticOther);
                ok &= Check(sb, "abi180: store: an import after a Remove is NotImported, so another module's old copy never brings the removed sign-in back (" +
                    lateImport.Outcome + ")",
                    lateImport.Outcome == HostCredentialOutcome.NotImported &&
                    creds.ReadCredential("aibrain", HostCredentialId.ClaudeCodeSignIn).State == HostCredentialState.None && events.Count == 2);
                HostCredentialCommit again = creds.RemoveCredential("aibrain", HostCredentialId.ClaudeCodeSignIn);
                ok &= Check(sb, "abi180: store: a second Remove is NothingToRemove at the same revision, and announces nothing (" + again.Outcome + " " + again.Revision + ")",
                    again.Outcome == HostCredentialOutcome.NothingToRemove && again.Revision == 2 && events.Count == 2);
                // The grant is asked when the event is raised, not when the handler was added: allowed now, it hears the next.
                int ungrantedPreGrant = ungrantedHeard, aibrainPreGrant = events.Count;
                HostCredentialStore.SetGrant(dir, "ungranted", true, null);
                int ungrantedBefore = ungrantedHeard;
                ok &= Check(sb, "final-host: store: an Allow recorded for one module is heard by that module alone; an allowed module beside it hears nothing (" +
                    (ungrantedBefore - ungrantedPreGrant) + ", " + (events.Count - aibrainPreGrant) + ")",
                    ungrantedBefore == ungrantedPreGrant + 1 && events.Count == aibrainPreGrant);
                HostCredentialCommit pasted = creds.TrySaveCredential("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticOther);
                int ungrantedAfter = ungrantedHeard;
                HostCredentialStore.SetGrant(dir, "ungranted", false, null);
                ok &= Check(sb, "abi180: store: WITNESS a save after a Remove is taken, the user's explicit paste (" + pasted.Outcome + " " + pasted.Revision + ")",
                    pasted.Outcome == HostCredentialOutcome.Saved && pasted.Revision == 3 &&
                    creds.ReadCredential("remembrance", HostCredentialId.ClaudeCodeSignIn).Value == SyntheticOther && events.Count == 3);
                ok &= Check(sb, "final-host: store: WITNESS a module allowed after it subscribed hears the next commit, the grant read when the event is raised (" +
                    ungrantedBefore + " -> " + ungrantedAfter + ")", ungrantedAfter == ungrantedBefore + 1);

                HostCredentialCommit refused = creds.TrySaveCredential("aibrain", HostCredentialId.ClaudeCodeSignIn, "has a space");
                ok &= Check(sb, "abi180: store: a value no token can be is Refused with the reason, the saved one kept and nothing announced (" + refused.Problem + ")",
                    refused.Outcome == HostCredentialOutcome.Refused && refused.Problem.Length > 0 &&
                    creds.ReadCredential("aibrain", HostCredentialId.ClaudeCodeSignIn).Value == SyntheticOther && events.Count == 3);

                // A STORE NEVER USED, and a Remove: nothing to remove, nothing written, nothing announced, and the store left
                // open, so another module's old token can still move in (BACKLOG N-audit-runner-02; this check said the
                // opposite, "still closes it", until the host took the shared runner's rule, N-audit-20261029-01).
                string closedDir = SelfTestScratch.Create("credentials-closed");
                var closed = new CompanionHost(null, new HostCredentialStore(closedDir, delegate (string id) { return id == "aibrain"; }, null));
                HostCredentialStore.SetGrant(closedDir, "aibrain", true, null);
                int closedHeard = 0;
                closed.BeginModuleInit("aibrain");
                ((IHostCredentials)closed).CredentialChanged += delegate { closedHeard++; };
                closed.EndModuleInit();
                HostCredentialCommit closeFirst = closed.RemoveCredential("aibrain", HostCredentialId.ClaudeCodeSignIn);
                bool closeWrote = File.Exists(Path.Combine(closedDir, HostCredentialStore.ClaudeCodeSignInFileName));
                int heardAfterClose = closedHeard;
                HostCredentialCommit afterClose = closed.ImportCredentialIfUnset("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken);
                ok &= Check(sb, "final-host: store: Remove on a store never used is NothingToRemove at revision 0, writes nothing and announces nothing, so a later import is taken (" +
                    closeFirst.Outcome + " " + closeFirst.Revision + ", " + (closeWrote ? "file written" : "no file") + ", " + heardAfterClose + " heard, " + afterClose.Outcome + ")",
                    closeFirst.Outcome == HostCredentialOutcome.NothingToRemove && closeFirst.Revision == 0 && !closeWrote && heardAfterClose == 0 &&
                    afterClose.Outcome == HostCredentialOutcome.Imported);
                ok &= Check(sb, "final-host: store: WITNESS the import into the store a Remove left open is announced to the allowed module (" + closedHeard + ")",
                    closedHeard == 1);
                SelfTestScratch.TryRelease(closedDir, out string ignoredRelease);

                // THE CONTENT STATES, and an import taken over each unusable one (the review's P2: shared Unreadable or
                // NotAToken never counts as present).
                string statesDir = SelfTestScratch.Create("credentials-states");
                var states = new HostCredentialStore(statesDir, delegate (string id) { return id == "aibrain"; }, logSink);
                HostCredentialStore.SetGrant(statesDir, "aibrain", true, null);
                string statesEnvelope = Path.Combine(statesDir, HostCredentialStore.ClaudeCodeSignInFileName);
                string notATokenSealed = Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes("https://not a token"),
                    HostCredentialStore.Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser));
                var seen = new List<string>();
                File.WriteAllText(statesEnvelope, "{\"schema\":1,\"revision\":4,\"state\":\"saved\",\"sealed\":\"" + notATokenSealed + "\"}");
                seen.Add(states.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).State + "/" + states.ImportIfUnset("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken).Outcome);
                File.WriteAllText(statesEnvelope, "{\"schema\":1,\"revision\":6,\"state\":\"saved\",\"sealed\":\"AAAA\"}");
                seen.Add(states.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).State + "/" + states.ImportIfUnset("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken).Outcome);
                File.WriteAllText(statesEnvelope, "{ this is not an envelope");
                seen.Add(states.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).State + "/" + states.ImportIfUnset("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken).Outcome);
                HostCredentialReading recovered = states.Read("aibrain", HostCredentialId.ClaudeCodeSignIn);
                ok &= Check(sb, "abi180: store: a sealed value that is no token reads NotAToken, one this account cannot unseal or a damaged file Unreadable, and an import is taken over each (" +
                    string.Join(", ", seen.ToArray()) + ")",
                    string.Join(",", seen.ToArray()) == "NotAToken/Imported,Unreadable/Imported,Unreadable/Imported" &&
                    recovered.State == HostCredentialState.Saved && recovered.Value == SyntheticToken && recovered.Revision > 0);

                // THE COMPARE-AND-SET. A reads an empty store, B saves, A's import of its old copy is refused; and two
                // threads racing an import into a store never used: exactly one is taken.
                string casDir = SelfTestScratch.Create("credentials-cas");
                var cas = new HostCredentialStore(casDir, delegate (string id) { return id == "aibrain" || id == "remembrance"; }, logSink);
                HostCredentialStore.SetGrant(casDir, "aibrain", true, null);
                HostCredentialStore.SetGrant(casDir, "remembrance", true, null);
                HostCredentialReading aSawEmpty = cas.Read("aibrain", HostCredentialId.ClaudeCodeSignIn);
                cas.TrySave("remembrance", HostCredentialId.ClaudeCodeSignIn, SyntheticOther);
                HostCredentialCommit aImports = cas.ImportIfUnset("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken);
                ok &= Check(sb, "abi180: store: an import decided on an empty read that lost the race to another module's save is NotImported, the save kept (" +
                    aSawEmpty.State + " then " + aImports.Outcome + ")",
                    aSawEmpty.State == HostCredentialState.None && aImports.Outcome == HostCredentialOutcome.NotImported &&
                    cas.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).Value == SyntheticOther);
                string raceDir = SelfTestScratch.Create("credentials-race");
                var race = new HostCredentialStore(raceDir, delegate (string id) { return true; }, logSink);
                HostCredentialStore.SetGrant(raceDir, "aibrain", true, null);
                HostCredentialStore.SetGrant(raceDir, "remembrance", true, null);
                var gate = new System.Threading.ManualResetEventSlim(false);
                var outcomes = new HostCredentialOutcome[2];
                var racers = new System.Threading.Thread[2];
                for (int i = 0; i < 2; i++)
                {
                    int slot = i;
                    racers[i] = new System.Threading.Thread(delegate ()
                    {
                        gate.Wait();
                        outcomes[slot] = race.ImportIfUnset(slot == 0 ? "aibrain" : "remembrance", HostCredentialId.ClaudeCodeSignIn,
                            slot == 0 ? SyntheticToken : SyntheticOther).Outcome;
                    });
                    racers[i].Start();
                }
                gate.Set();
                bool joined = racers[0].Join(20000) & racers[1].Join(20000);
                int taken = (outcomes[0] == HostCredentialOutcome.Imported ? 1 : 0) + (outcomes[1] == HostCredentialOutcome.Imported ? 1 : 0);
                int left = (outcomes[0] == HostCredentialOutcome.NotImported ? 1 : 0) + (outcomes[1] == HostCredentialOutcome.NotImported ? 1 : 0);
                ok &= Check(sb, "abi180: store: two imports racing into a store never used: exactly one is taken and the other is NotImported (" +
                    outcomes[0] + ", " + outcomes[1] + ")", joined && taken == 1 && left == 1);

                // A STORE HELD ELSEWHERE (a second window of the app mid-commit): Unavailable, nothing committed.
                race.LockTimeout = 200;
                string racePath = Path.Combine(raceDir, HostCredentialStore.ClaudeCodeSignInFileName);
                HostCredentialOutcome whileHeld = HostCredentialOutcome.Saved;
                long heldRevision = race.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).Revision;
                using (IDisposable held = DesktopAICompanion.ModuleKit.CrossSessionLock.TryAcquire(DesktopAICompanion.ModuleKit.CrossSessionLock.BuildGlobalMutexName("credentials", racePath), racePath, 2000))
                {
                    var holder = new System.Threading.Thread(delegate ()
                    {
                        whileHeld = race.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken + "x").Outcome;
                    });
                    holder.Start();
                    holder.Join(20000);
                    ok &= Check(sb, "abi180: store: a change while another window holds the store's lock answers Unavailable and commits nothing (" + whileHeld + ")",
                        held != null && whileHeld == HostCredentialOutcome.Unavailable);
                }
                ok &= Check(sb, "abi180: store: WITNESS once the lock is free the same save commits",
                    race.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken + "x").Revision == heldRevision + 1);

                // REVOKED: the next call is refused at once; the grant is read on every call, never cached.
                HostCredentialStore.SetGrant(dir, "remembrance", false, null);
                ok &= Check(sb, "abi180: store: a revoked grant refuses the module's next call ConsentRequired, and leaves the token for the others",
                    creds.ReadCredential("remembrance", HostCredentialId.ClaudeCodeSignIn).State == HostCredentialState.ConsentRequired &&
                    creds.ReadCredential("aibrain", HostCredentialId.ClaudeCodeSignIn).Value == SyntheticOther);

                // AN UNINSTALL drops the removed module's grant when the removal is applied, and only its own; the saved
                // token stays (uninstalling is not Remove token). The shipped ProcessPending, against this run's data root,
                // and ONLY there (the independent review's P3-11): it writes a token and grants and processes the pending
                // removals, so against a data root that is not this run's own scratch it would replace a user's real token
                // and delete a real module's data. Not run, and a FAIL, unless the isolation is proved here.
                bool isolated = AppPaths.IsDataRootOverridden && !string.IsNullOrEmpty(isolatedDataRoot) &&
                                SamePath(AppPaths.DataRoot, isolatedDataRoot);
                if (!isolated)
                    ok &= Check(sb, "abi180: store: the uninstall check runs only against this run's own data root; not run, nothing written (" +
                        AppPaths.DataRoot + ")", false);
                else
                {
                    string shipped = HostCredentialStore.DefaultDirectory;
                    var shippedStore = new HostCredentialStore(shipped, delegate (string id) { return true; }, null);
                    HostCredentialStore.SetGrant(shipped, "abi180-gone", true, null);
                    HostCredentialStore.SetGrant(shipped, "abi180-kept", true, null);
                    shippedStore.TrySave("abi180-kept", HostCredentialId.ClaudeCodeSignIn, SyntheticToken);
                    PendingModuleRemovals.MarkForRemoval("abi180-gone");
                    string removalRoot = SelfTestScratch.Create("credentials-uninstall");
                    InstallRemovalFixture(removalRoot, "abi180-gone");
                    InstallRemovalFixture(removalRoot, "abi180-held");
                    PendingModuleRemovals.ProcessPending(removalRoot, null);
                    ok &= Check(sb, "abi180: store: an applied uninstall drops that module's grant alone, and the saved token stays for the others",
                        !HostCredentialStore.IsGranted(shipped, "abi180-gone") && HostCredentialStore.IsGranted(shipped, "abi180-kept") &&
                        shippedStore.Read("abi180-kept", HostCredentialId.ClaudeCodeSignIn).Value == SyntheticToken);

                    // THE LAUNCH PATH WITH A MARKER IT CANNOT READ (the 2026-10-29 audit, A-host-01): the same shipped
                    // ProcessPending, its removal marker held open with no sharing (a scanner's hold at start). It must answer,
                    // remove nothing and leave the grant; it threw a NullReferenceException, which cost the launch every module.
                    PendingModuleRemovals.MarkForRemoval("abi180-held");
                    HostCredentialStore.SetGrant(shipped, "abi180-held", true, null);
                    string heldOutcome;
                    IReadOnlyList<string> heldUnfinished = null;
                    var heldLog = new List<string>();
                    using (new FileStream(PendingModuleRemovals.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        try
                        {
                            heldUnfinished = PendingModuleRemovals.ProcessPending(removalRoot, delegate (string line) { heldLog.Add(line); });
                            heldOutcome = "answered";
                        }
                        catch (Exception heldEx) { heldOutcome = heldEx.GetType().Name; }
                    }
                    ok &= Check(sb, "abi180: store: a launch whose removal marker cannot be read answers, removes nothing and keeps the module's grant (" +
                        heldOutcome + "; " + string.Join(" | ", heldLog) + ")",
                        heldOutcome == "answered" && heldUnfinished != null && heldUnfinished.Count == 0 &&
                        HostCredentialStore.IsGranted(shipped, "abi180-held") && PendingModuleRemovals.IsMarked("abi180-held"));
                    PendingModuleRemovals.ProcessPending(removalRoot, null);
                    ok &= Check(sb, "abi180: store: WITNESS once the marker can be read the same launch path removes it and drops its grant",
                        !HostCredentialStore.IsGranted(shipped, "abi180-held") && !PendingModuleRemovals.IsMarked("abi180-held"));
                    SelfTestScratch.TryRelease(removalRoot, out ignoredRelease);
                }

                // Every value this section hands a store: the two tokens, the refused one, and the states store's sealed
                // non-token. WITNESS beside it: a line of the lock-timeout path, which only the race store takes, is among
                // the lines read, so the check reaches the stores built after the first (N-audit-1106-240).
                var leaked = new List<string>();
                bool readLockTimeout = false;
                lock (log)
                    foreach (string line in log)
                    {
                        if (line.IndexOf("SYNTHETIC", StringComparison.Ordinal) >= 0 || line.IndexOf("has a space", StringComparison.Ordinal) >= 0 ||
                            line.IndexOf("not a token", StringComparison.Ordinal) >= 0) leaked.Add(line);
                        if (line.IndexOf("save failed: lock-timeout", StringComparison.Ordinal) >= 0) readLockTimeout = true;
                    }
                ok &= Check(sb, "abi180: store: no log line carries a value (" + log.Count + " lines" + (leaked.Count > 0 ? "; leaked: " + leaked[0] : "") + ")",
                    log.Count >= 8 && leaked.Count == 0);
                ok &= Check(sb, "abi180: store: WITNESS the value check reads the lines of every store the section built, the race store's lock-timeout among them",
                    readLockTimeout);
                SelfTestScratch.TryRelease(statesDir, out ignoredRelease);
                SelfTestScratch.TryRelease(casDir, out ignoredRelease);
                SelfTestScratch.TryRelease(raceDir, out ignoredRelease);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (shared sign-in store): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                SelfTestScratch.TryRelease(dir, out releaseDetail);
            }
            return ok;
        }

        // The Modules pane's available-row tooltip names the declarative flags from the enum (2026-10-29): every single-bit
        // flag is either enforced or named there, never both and never neither.
        private static bool DeclarativeFlagList(StringBuilder sb)
        {
            var named = new HashSet<string>(DesktopAICompanion.Wpf.ModulesPaneControl.DeclarativePermissionNames()
                .Split(new[] { ", " }, StringSplitOptions.RemoveEmptyEntries));
            bool ok = true;
            var missed = new List<string>();
            var both = new List<string>();
            foreach (ModulePermissions flag in Enum.GetValues(typeof(ModulePermissions)))
            {
                long bits = Convert.ToInt64(flag);
                if (bits == 0 || (bits & (bits - 1)) != 0) continue;
                bool enforced = (DesktopAICompanion.Wpf.ModulesPaneControl.EnforcedPermissions & flag) != 0;
                if (enforced && named.Contains(flag.ToString())) both.Add(flag.ToString());
                if (!enforced && !named.Contains(flag.ToString())) missed.Add(flag.ToString());
            }
            ok &= Check(sb, "modules pane: the tooltip names every declarative flag (" + string.Join(",", missed) + " missed)",
                missed.Count == 0 && named.Contains("Microphone") && named.Contains("SystemAudio") && named.Contains("InputSynthesis"));
            ok &= Check(sb, "WITNESS modules pane: no enforced flag is named as a statement (" + string.Join(",", both) + ")",
                both.Count == 0 && !named.Contains("Network") && !named.Contains("ClaudeCodeSignIn"));
            return ok;
        }

        // The tooltip's enforced sentence is held to EnforcedPermissions in both directions (N-bd-w9-docs-1-01). DeclarativeFlagList
        // compares the declarative list with the enum and never reads this sentence, so a flag added to the enforced set left
        // that list, passed that check, and was named nowhere in the tooltip. The other direction matters as much: a flag taken
        // out of the set while the sentence still names it tells the user the app enforces something it no longer checks.
        // A flag counts as named when its exact name stands as a whole word, case-sensitive, so "Audio" is not found inside
        // "SystemAudio" nor "Microphone" inside "MicrophoneUsage"; the WITNESS proves the match finds a real name and refuses
        // the embedded one, so an empty "outside" list cannot come from a match that sees nothing.
        private static bool EnforcedFlagSentence(StringBuilder sb)
        {
            string sentence = DesktopAICompanion.Wpf.ModulesPaneControl.EnforcedPermissionsSentence;
            ModulePermissions enforcedSet = DesktopAICompanion.Wpf.ModulesPaneControl.EnforcedPermissions;
            var unnamed = new List<string>();
            var outside = new List<string>();
            int enforcedCount = 0;
            foreach (ModulePermissions flag in Enum.GetValues(typeof(ModulePermissions)))
            {
                long bits = Convert.ToInt64(flag);
                if (bits == 0 || (bits & (bits - 1)) != 0) continue;
                bool enforced = (enforcedSet & flag) != 0;
                bool named = NamesWholeWord(sentence, flag.ToString());
                if (enforced) enforcedCount++;
                if (enforced && !named) unnamed.Add(flag.ToString());
                if (!enforced && named) outside.Add(flag.ToString());
            }
            bool ok = true;
            ok &= Check(sb, "modules pane: the tooltip's enforced sentence names every enforced flag (" + string.Join(",", unnamed) + " unnamed)",
                enforcedCount > 0 && unnamed.Count == 0);
            ok &= Check(sb, "modules pane: the tooltip's enforced sentence names no flag outside the set (" + string.Join(",", outside) + ")",
                outside.Count == 0);
            string tip = DesktopAICompanion.Wpf.ModulesPaneControl.AvailablePermissionsToolTip();
            ok &= Check(sb, "WITNESS modules pane: the row's tooltip carries the enforced sentence and the declarative list, and the match finds Audio but not inside SystemAudio",
                tip.Contains(sentence) && tip.Contains("(" + DesktopAICompanion.Wpf.ModulesPaneControl.DeclarativePermissionNames() + ")") &&
                NamesWholeWord(sentence, "Audio") && NamesWholeWord(sentence, "ClaudeCodeSignIn") && !NamesWholeWord("SystemAudio", "Audio"));
            return ok;
        }

        private static bool NamesWholeWord(string text, string name)
        {
            return System.Text.RegularExpressions.Regex.IsMatch(text, @"\b" + System.Text.RegularExpressions.Regex.Escape(name) + @"\b");
        }

        /// <summary>
        /// The independent review of 2026-10-29: an I/O error is never content (a held envelope fails an import over a removed
        /// store as Unavailable, the file untouched; a held or damaged grants.json is Unavailable, never "not allowed", and is
        /// never rewritten), the gate is re-checked under the lock, a refused read is logged once, the same sealed value is
        /// unsealed once, the host's token rule is the runner's, and Remove's answer for an unusable value matches the doc.
        /// Pixel-free: held files are FileStreams opened with FileShare.None in this process.
        /// </summary>
        private static bool StoreReviewFixes(StringBuilder sb)
        {
            bool ok = true;
            string dir = SelfTestScratch.Create("credentials-review");
            try
            {
                var log = new List<string>();
                var store = new HostCredentialStore(dir, delegate (string id) { return true; },
                    delegate (string id, string line) { lock (log) log.Add((id ?? "") + ": " + line); });
                HostCredentialStore.SetGrant(dir, "aibrain", true, null);
                string envelope = Path.Combine(dir, HostCredentialStore.ClaudeCodeSignInFileName);
                string grants = Path.Combine(dir, HostCredentialStore.GrantsFileName);
                store.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken);
                store.Remove("aibrain", HostCredentialId.ClaudeCodeSignIn);
                byte[] removedBytes = File.ReadAllBytes(envelope);

                // P2-1: an envelope another program holds without read sharing. Nothing is decided over it.
                var held = new List<string>();
                using (new FileStream(envelope, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    held.Add(store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).State.ToString());
                    held.Add(store.ImportIfUnset("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticOther).Outcome.ToString());
                    held.Add(store.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticOther).Outcome.ToString());
                    held.Add(store.Remove("aibrain", HostCredentialId.ClaudeCodeSignIn).Outcome.ToString());
                }
                ok &= Check(sb, "abi180: review: an envelope another program holds is Unavailable to every verb, and an import never lands over the removal in it (" +
                    string.Join(", ", held.ToArray()) + ")",
                    string.Join(",", held.ToArray()) == "Unavailable,Unavailable,Unavailable,Unavailable" &&
                    Convert.ToBase64String(File.ReadAllBytes(envelope)) == Convert.ToBase64String(removedBytes));
                ok &= Check(sb, "abi180: review: WITNESS once the file is free the same import is refused for the removal, not taken",
                    store.ImportIfUnset("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticOther).Outcome == HostCredentialOutcome.NotImported);

                // P2-1 and P3-15: a grants record that cannot be read, or is damaged, is no answer: Unavailable, never "not
                // allowed", and never rewritten from what could be read.
                HostCredentialReading whileGrantsHeld;
                bool recordedWhileHeld;
                using (new FileStream(grants, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    whileGrantsHeld = store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn);
                    recordedWhileHeld = HostCredentialStore.SetGrant(dir, "remembrance", true, null);
                }
                ok &= Check(sb, "abi180: review: a grants record another program holds reads Unavailable, never not allowed, and records nothing (" +
                    whileGrantsHeld.State + ")",
                    whileGrantsHeld.State == HostCredentialState.Unavailable && !recordedWhileHeld && !HostCredentialStore.IsGranted(dir, "remembrance"));
                byte[] goodGrants = File.ReadAllBytes(grants);
                File.WriteAllText(grants, "{ damaged");
                byte[] damagedGrants = File.ReadAllBytes(grants);
                HostCredentialReading whileDamaged = store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn);
                bool recordedOverDamage = HostCredentialStore.SetGrant(dir, "remembrance", true, null);
                List<string> asked = SignInGrantQuestion.ModulesToAsk(new List<ModuleInfo> { SignInModule("remembrance", true) }, dir);
                ok &= Check(sb, "abi180: review: a damaged grants record reads Unavailable, is kept byte for byte rather than rewritten, and no start question is asked (" +
                    whileDamaged.State + ", " + asked.Count + " asked)",
                    whileDamaged.State == HostCredentialState.Unavailable && !recordedOverDamage && asked.Count == 0 &&
                    Convert.ToBase64String(File.ReadAllBytes(grants)) == Convert.ToBase64String(damagedGrants));
                File.WriteAllBytes(grants, goodGrants);

                // P3-13: a Revoke while a change waits for the lock refuses that change.
                store.LockTimeout = 5000;
                HostCredentialOutcome waited = HostCredentialOutcome.Saved;
                using (IDisposable lease = DesktopAICompanion.ModuleKit.CrossSessionLock.TryAcquire(
                    DesktopAICompanion.ModuleKit.CrossSessionLock.BuildGlobalMutexName("credentials", envelope), envelope, 2000))
                {
                    var saver = new System.Threading.Thread(delegate ()
                    {
                        waited = store.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken).Outcome;
                    });
                    saver.Start();
                    System.Threading.Thread.Sleep(400);
                    HostCredentialStore.SetGrant(dir, "aibrain", false, null);
                    lease.Dispose();
                    saver.Join(20000);
                }
                ok &= Check(sb, "abi180: review: a Revoke made while a save waits for the lock refuses that save, and nothing is written (" + waited + ")",
                    waited == HostCredentialOutcome.ConsentRequired &&
                    Convert.ToBase64String(File.ReadAllBytes(envelope)) == Convert.ToBase64String(removedBytes));
                HostCredentialStore.SetGrant(dir, "aibrain", true, null);

                // P3-8: a refused read is logged once per module and reason; the same sealed value is unsealed once.
                var refusing = new HostCredentialStore(dir, delegate (string id) { return true; },
                    delegate (string id, string line) { lock (log) log.Add((id ?? "") + ": " + line); });
                for (int i = 0; i < 5; i++) refusing.Read("ungranted", HostCredentialId.ClaudeCodeSignIn);
                int refusedLines = 0;
                lock (log) foreach (string line in log) if (line == "ungranted: credentials: read refused: not-allowed") refusedLines++;
                store.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken);
                int unsealsBefore = store.UnsealsForDiagnostics;
                for (int i = 0; i < 5; i++) store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn);
                int unseals = store.UnsealsForDiagnostics - unsealsBefore;
                ok &= Check(sb, "abi180: review: five refused reads log one line, and five reads of one saved value unseal it once (" +
                    refusedLines + " lines, " + unseals + " unseals)",
                    refusedLines == 1 && unseals == 1 && store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).Value == SyntheticToken);

                // P3-9: the host's rule is the runner's: an API key, a web address and a character outside a bearer token are refused.
                var refusedValues = new List<string>();
                foreach (string bad in new[] { "sk-ant-api03-SYNTHETIC-key", "https://example.invalid/x", "www.example.invalid", "token!with?marks" })
                    refusedValues.Add(store.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, bad).Outcome.ToString());
                ok &= Check(sb, "abi180: review: the host refuses an API key, a web address and a non-token character, as the runner does (" +
                    string.Join(", ", refusedValues.ToArray()) + ")",
                    string.Join(",", refusedValues.ToArray()) == "Refused,Refused,Refused,Refused" &&
                    store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).Value == SyntheticToken);

                // P3-14: Remove of an unusable value is Removed, as the contract now says ("nothing was saved" is NothingToRemove).
                string unusable = Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(Encoding.UTF8.GetBytes("https://not a token"),
                    HostCredentialStore.Entropy, System.Security.Cryptography.DataProtectionScope.CurrentUser));
                File.WriteAllText(envelope, "{\"schema\":1,\"revision\":40,\"state\":\"saved\",\"sealed\":\"" + unusable + "\"}");
                HostCredentialCommit removedUnusable = store.Remove("aibrain", HostCredentialId.ClaudeCodeSignIn);
                ok &= Check(sb, "abi180: review: Remove of a saved value that is no token answers Removed, as the contract says (" + removedUnusable.Outcome + ")",
                    removedUnusable.Outcome == HostCredentialOutcome.Removed && removedUnusable.Revision == 41);

                // THE UNSEAL CACHE LETS GO (the 2026-10-29 audit, A-host-05, BACKLOG N-audit-20261029-12). Read straight
                // after each commit, before any read could replace what the cache holds: a save lets go of the token it
                // replaced, and a Remove of the one it removed; a Remove made through another store on the same folder (a
                // second window of the app) is let go by this store's own Remove, or by its next read.
                store.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken);
                bool cacheFilled = store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).Value == SyntheticToken && store.HoldsUnsealedForDiagnostics;
                store.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticOther);
                bool saveLetGo = !store.HoldsUnsealedForDiagnostics;
                bool cacheRefilled = store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).Value == SyntheticOther && store.HoldsUnsealedForDiagnostics;
                HostCredentialCommit cacheRemove = store.Remove("aibrain", HostCredentialId.ClaudeCodeSignIn);
                bool removeLetGo = !store.HoldsUnsealedForDiagnostics;
                var otherWindow = new HostCredentialStore(dir, delegate (string id) { return true; }, null);
                store.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken);
                store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn);
                HostCredentialCommit otherRemove = otherWindow.Remove("aibrain", HostCredentialId.ClaudeCodeSignIn);
                bool heldAfterOtherRemove = store.HoldsUnsealedForDiagnostics;
                HostCredentialCommit ownRemove = store.Remove("aibrain", HostCredentialId.ClaudeCodeSignIn);
                bool ownRemoveLetGo = !store.HoldsUnsealedForDiagnostics;
                store.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticOther);
                store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn);
                otherWindow.Remove("aibrain", HostCredentialId.ClaudeCodeSignIn);
                bool heldBeforeRead = store.HoldsUnsealedForDiagnostics;
                HostCredentialReading readAfterOther = store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn);
                bool readLetGo = !store.HoldsUnsealedForDiagnostics;
                ok &= Check(sb, "audit-host: unseal cache: WITNESS a read fills the cache, so the checks beside it are not vacuous",
                    cacheFilled && cacheRefilled && heldAfterOtherRemove && heldBeforeRead);
                ok &= Check(sb, "audit-host: unseal cache: a save lets go of the token it replaced before the new one is read (" +
                    (saveLetGo ? "nothing held" : "the old token held") + ")", saveLetGo);
                ok &= Check(sb, "audit-host: unseal cache: a Remove leaves no plaintext of the removed token in the store (" +
                    cacheRemove.Outcome + ", " + (removeLetGo ? "nothing held" : "the token held") + ")",
                    cacheRemove.Outcome == HostCredentialOutcome.Removed && removeLetGo);
                ok &= Check(sb, "audit-host: unseal cache: a Remove after another window's lets go of what this store held (" +
                    otherRemove.Outcome + ", " + ownRemove.Outcome + ", " + (ownRemoveLetGo ? "nothing held" : "the token held") + ")",
                    otherRemove.Outcome == HostCredentialOutcome.Removed && ownRemove.Outcome == HostCredentialOutcome.NothingToRemove && ownRemoveLetGo);
                ok &= Check(sb, "audit-host: unseal cache: a read after another window's Remove lets go of what this store held (" +
                    readAfterOther.State + ", " + (readLetGo ? "nothing held" : "the token held") + ")",
                    readAfterOther.State == HostCredentialState.None && readLetGo);

                // A READ RACING A COMMIT (N-audit-1106-236). Reads take no lock, so a read can see the envelope a commit is
                // about to replace and finish its unseal after the commit let go of the cache. The commit runs at the seam
                // where such a race lands (after the read's unseal, before it caches): a Remove, then a save. The read still
                // answers what it read (the WITNESS that the race happened), and the cache holds no plaintext of the token
                // the commit removed or replaced.
                store.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken);
                HostCredentialCommit racedRemove = null;
                store.BeforeCacheForDiagnostics = delegate
                {
                    store.BeforeCacheForDiagnostics = null;
                    racedRemove = store.Remove("aibrain", HostCredentialId.ClaudeCodeSignIn);
                };
                HostCredentialReading racedRemoveRead = store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn);
                bool racedRemoveLetGo = !store.HoldsUnsealedForDiagnostics;
                store.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticToken);
                HostCredentialCommit racedSave = null;
                store.BeforeCacheForDiagnostics = delegate
                {
                    store.BeforeCacheForDiagnostics = null;
                    racedSave = store.TrySave("aibrain", HostCredentialId.ClaudeCodeSignIn, SyntheticOther);
                };
                HostCredentialReading racedSaveRead = store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn);
                bool racedSaveLetGo = !store.HoldsUnsealedForDiagnostics;
                store.BeforeCacheForDiagnostics = null;
                bool afterRaceReads = store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).Value == SyntheticOther && store.HoldsUnsealedForDiagnostics;
                ok &= Check(sb, "audit-host: unseal race: WITNESS each read raced its commit and answered the token it read, and a later read caches again (" +
                    (racedRemove == null ? "no remove" : racedRemove.Outcome.ToString()) + ", " + (racedSave == null ? "no save" : racedSave.Outcome.ToString()) + ")",
                    racedRemove != null && racedRemove.Outcome == HostCredentialOutcome.Removed && racedRemoveRead.Value == SyntheticToken &&
                    racedSave != null && racedSave.Outcome == HostCredentialOutcome.Saved && racedSaveRead.Value == SyntheticToken && afterRaceReads);
                ok &= Check(sb, "audit-host: unseal race: a read that loses the race to a Remove or a save does not cache the token the commit let go of (" +
                    (racedRemoveLetGo ? "nothing held" : "the removed token held") + ", " + (racedSaveLetGo ? "nothing held" : "the replaced token held") + ")",
                    racedRemoveLetGo && racedSaveLetGo);

                // THE MODULES ROW'S READ OF THE GRANT (the 2026-10-29 audit, A-host-06, BACKLOG N-audit-20261029-13): the
                // shipped seam and the row's words, pixel-free. A grants record held or damaged is no answer (null), as the
                // store's gate reads it, and the row then says it cannot be read and offers no button; it said "Not allowed"
                // and offered an Allow that failed.
                bool? rowAllowed = DesktopAICompanion.Wpf.ModulesPaneControl.SignInGrantAnswer(dir, "aibrain");
                bool? rowNotAllowed = DesktopAICompanion.Wpf.ModulesPaneControl.SignInGrantAnswer(dir, "ungranted");
                bool? rowWhileHeld;
                using (new FileStream(grants, FileMode.Open, FileAccess.Read, FileShare.None))
                    rowWhileHeld = DesktopAICompanion.Wpf.ModulesPaneControl.SignInGrantAnswer(dir, "aibrain");
                byte[] rowGoodGrants = File.ReadAllBytes(grants);
                File.WriteAllText(grants, "{ damaged");
                bool? rowWhileDamaged = DesktopAICompanion.Wpf.ModulesPaneControl.SignInGrantAnswer(dir, "aibrain");
                File.WriteAllBytes(grants, rowGoodGrants);
                string allowCaption, revokeCaption, heldCaption;
                string notAllowedLine = DesktopAICompanion.Wpf.ModulesPaneControl.SignInRowText(rowNotAllowed, out allowCaption);
                DesktopAICompanion.Wpf.ModulesPaneControl.SignInRowText(rowAllowed, out revokeCaption);
                string heldLine = DesktopAICompanion.Wpf.ModulesPaneControl.SignInRowText(rowWhileHeld, out heldCaption);
                ok &= Check(sb, "audit-host: modules row: WITNESS a grants record that can be read answers allowed and not allowed, offering Revoke and Allow (" +
                    revokeCaption + ", " + allowCaption + ")",
                    rowAllowed == true && rowNotAllowed == false && revokeCaption == "Revoke sign-in" && allowCaption == "Allow sign-in" &&
                    notAllowedLine == "Not allowed the shared Claude Code sign-in.");
                ok &= Check(sb, "audit-host: modules row: a grants record held or damaged is no answer, said as unreadable, with no button (" +
                    (rowWhileHeld.HasValue ? rowWhileHeld.ToString() : "no answer") + ", " + (rowWhileDamaged.HasValue ? rowWhileDamaged.ToString() : "no answer") +
                    ", " + (heldCaption ?? "no button") + ")",
                    !rowWhileHeld.HasValue && !rowWhileDamaged.HasValue && heldCaption == null && heldLine.Contains("can't be read just now"));
                // BACKLOG N-audit-host-01: nothing in the app clears such a record, so the line names its real file and the two
                // ways out, and says the saved token is not part of it.
                // Both files of the record since N-audit-1201-F-C07: the revocations an uninstall leaves are read with the grants.
                string recordFile = Path.Combine(HostCredentialStore.DefaultDirectory, HostCredentialStore.GrantsFileName);
                string revocationsFile = Path.Combine(HostCredentialStore.DefaultDirectory, HostCredentialStore.RevocationsFileName);
                ok &= Check(sb, "final-host: modules row: an unreadable grants record names its file and the ways out: " + heldLine,
                    heldLine.Contains("delete " + recordFile + " and " + revocationsFile + " (") && heldLine.Contains("Allow and Don't ask again go with them") &&
                    heldLine.Contains("the saved token stays") && heldLine.Contains("\"Clear all settings and modules\""));

                // P3-5: the start question for a long name still fits, and names the module's id beside it.
                string longName = new string('N', 120);
                TrayQuestion longQuestion = SignInGrantQuestion.For(longName, "longmodule");
                QuestionEntry entry;
                string reason;
                bool longAccepted = TrayQuestionRules.TryAccept(longQuestion, DateTimeOffset.UtcNow, out entry, out reason);
                TrayQuestion plain = SignInGrantQuestion.For("AI Brain", "aibrain");
                ok &= Check(sb, "abi180: review: a module name of 120 characters still gives a question the queue takes, shortened, with the id beside it (" +
                    (longAccepted ? longQuestion.Text.Length + " characters" : "refused: " + reason) + ")",
                    longAccepted && longQuestion.Text.Contains("… (longmodule)") && plain.Text.StartsWith("Allow AI Brain (aibrain) to use", StringComparison.Ordinal));

                // The Allow that could not be recorded: a second card says so and offers one try again.
                string retryDir = SelfTestScratch.Create("credentials-retry");
                var retryStore = new HostCredentialStore(retryDir, delegate (string id) { return true; }, null);
                var retryAsked = new List<string>();
                string retryGrants = Path.Combine(retryDir, HostCredentialStore.GrantsFileName);
                var retryHost = new CompanionHost(null, retryStore)
                {
                    SignInAskForDiagnostics = delegate (string id, TrayQuestion q)
                    {
                        lock (retryAsked) retryAsked.Add(q.Key + "|" + q.Text);
                        // The record goes bad while the first card is on screen, so the Allow cannot be written.
                        if (q.Key == SignInGrantQuestion.Key) File.WriteAllText(retryGrants, "{ damaged");
                        return System.Threading.Tasks.Task.FromResult(new TrayAnswer
                        {
                            Outcome = TrayQuestionOutcome.Chosen,
                            ChoiceId = q.Key == SignInGrantQuestion.Key ? SignInGrantQuestion.AllowChoice : SignInGrantQuestion.RetryChoice,
                        });
                    },
                };
                retryHost.AskForSignInGrantsAsync(new List<ModuleInfo> { SignInModule("aibrain", true) }).Wait(20000);
                ok &= Check(sb, "abi180: review: an Allow that could not be recorded is said on a second card with one Try again, and nothing is granted (" +
                    retryAsked.Count + " cards)",
                    retryAsked.Count == 2 && retryAsked[1] == SignInGrantQuestion.RetryKey + "|" +
                        ModulePermissionConsent.RetryQuestionText("AI Brain (aibrain)") && !HostCredentialStore.IsGranted(retryDir, "aibrain"));
                File.Delete(retryGrants);
                var retryOk = new List<string>();
                var retryHost2 = new CompanionHost(null, retryStore)
                {
                    SignInAskForDiagnostics = delegate (string id, TrayQuestion q)
                    {
                        lock (retryOk) retryOk.Add(q.Key);
                        return System.Threading.Tasks.Task.FromResult(new TrayAnswer { Outcome = TrayQuestionOutcome.Chosen, ChoiceId = SignInGrantQuestion.AllowChoice });
                    },
                };
                retryHost2.AskForSignInGrantsAsync(new List<ModuleInfo> { SignInModule("aibrain", true) }).Wait(20000);
                ok &= Check(sb, "abi180: review: WITNESS an Allow that is recorded asks no second card",
                    retryOk.Count == 1 && HostCredentialStore.IsGranted(retryDir, "aibrain"));
                string ignoredRetry;
                SelfTestScratch.TryRelease(retryDir, out ignoredRetry);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (store review fixes): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                SelfTestScratch.TryRelease(dir, out releaseDetail);
            }
            return ok;
        }

        private static ModuleInfo SignInModule(string id, bool declares)
        {
            return new ModuleInfo
            {
                Id = id,
                Name = id == "aibrain" ? "AI Brain" : id,
                Version = "1.0.0",
                Permissions = ModulePermissions.Speech | (declares ? ModulePermissions.ClaudeCodeSignIn : ModulePermissions.None),
            };
        }

        /// <summary>
        /// A module's settings.json that exists and could not be loaded is reported, once per file per session, through the
        /// module's own log (N-audit-1106-234): Load used to answer an empty dictionary with no line, so every setting was
        /// silently back at its default. Since the master merge the class is master's lane H ModuleSettings, which sets a
        /// damaged file aside only at the module's next save (ModuleSettingsSafety checks that side, the write included);
        /// this group checks only the load-time report ported onto it. Driven through the host's own ModuleSettings on
        /// scratch folders. Each mutant of the report fails exactly one check here: "a line at all" for both files is one
        /// check, because one condition in the constructor decides both.
        /// </summary>
        private static bool ModuleSettingsDamage(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-settings");
            bool ok = true;
            try
            {
                const string damaged = @"{""greeting"":""hello"",""volume"":""7";
                string damagedDir = Path.Combine(root, "damaged");
                Directory.CreateDirectory(damagedDir);
                string path = Path.Combine(damagedDir, "settings.json");
                File.WriteAllText(path, damaged);
                var lines = new List<string>();
                var first = new CompanionHost.ModuleSettings(path, lines.Add);
                // Taken now, before the second read below can add to it.
                int linesAtLoad = lines.Count;
                string lineAtLoad = lines.Count > 0 ? lines[0] : "no line";
                ok &= Check(sb, "settings damage: a damaged settings.json starts the module from its defaults",
                    first.Get("greeting", "fallback") == "fallback");
                // The burn-down copied the file at load; master's class moves it aside at the next save, so loading touches nothing.
                string[] besideDamaged = Directory.GetFiles(damagedDir);
                ok &= Check(sb, "settings damage: loading moves nothing: the damaged bytes are still settings.json and nothing is beside it (" +
                        besideDamaged.Length + " file(s))",
                    besideDamaged.Length == 1 && File.Exists(path) && File.ReadAllText(path) == damaged);
                new CompanionHost.ModuleSettings(path, lines.Add);
                ok &= Check(sb, "settings damage: a second read of the same damaged file in one session adds no line (" +
                        linesAtLoad + " then " + lines.Count + " line(s))",
                    lines.Count == linesAtLoad);

                // Unreadable is not damaged: a file held without read sharing says nothing about its content.
                string lockedDir = Path.Combine(root, "locked");
                Directory.CreateDirectory(lockedDir);
                string lockedPath = Path.Combine(lockedDir, "settings.json");
                File.WriteAllText(lockedPath, @"{""greeting"":""kept""}");
                var lockedLines = new List<string>();
                using (new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    new CompanionHost.ModuleSettings(lockedPath, lockedLines.Add);
                ok &= Check(sb, "settings damage: a damaged settings.json is reported in the module's log, naming where it will be kept, " +
                        "and so is an unreadable one (" + linesAtLoad + " and " + lockedLines.Count + " line(s): " + lineAtLoad + ")",
                    linesAtLoad == 1 && lineAtLoad.Contains("damaged") && lineAtLoad.Contains("settings.json.corrupt-") &&
                    lockedLines.Count == 1);
                string[] besideLocked = Directory.GetFiles(lockedDir);
                ok &= Check(sb, "settings damage: an unreadable settings.json is reported as unreadable, not called damaged (" +
                        (lockedLines.Count > 0 ? lockedLines[0] : "no line") + "; " + besideLocked.Length + " file(s))",
                    lockedLines.Count <= 1 && lockedLines.TrueForAll(line => line.Contains("could not be read") && !line.Contains("damaged")) &&
                    besideLocked.Length == 1);

                // The reporter answers a failed load, not every load.
                string healthyDir = Path.Combine(root, "healthy");
                Directory.CreateDirectory(healthyDir);
                string healthyPath = Path.Combine(healthyDir, "settings.json");
                File.WriteAllText(healthyPath, @"{""greeting"":""kept""}");
                var healthyLines = new List<string>();
                var healthy = new CompanionHost.ModuleSettings(healthyPath, healthyLines.Add);
                ok &= Check(sb, "settings damage: WITNESS a healthy settings.json loads with no line (" + healthyLines.Count + " line(s))",
                    healthyLines.Count == 0 && healthy.Get("greeting", "") == "kept");
            }
            catch (Exception ex) { ok = false; sb.AppendLine("EXC: settings damage: " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: settings scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// The coordinator's finding of 2026-10-29: a module the MSI installs, or one placed by hand, never passes the Modules
        /// pane's update question, so it reached the shared sign-in with no grant and its Claude Code calls stopped. The start
        /// question asks for each such module, through the host's question queue; checked here through CompanionHost's own
        /// asking code, with a stand-in for the card answering as the user would, so no pixel is involved.
        /// </summary>
        private static bool SignInStartQuestion(StringBuilder sb)
        {
            bool ok = true;
            string dir = SelfTestScratch.Create("credentials-start");
            try
            {
                var store = new HostCredentialStore(dir, delegate (string id) { return true; }, null);
                HostCredentialStore.SetGrant(dir, "already", true, null);
                HostCredentialStore.SetNotAsked(dir, "declined", null);
                var loaded = new List<ModuleInfo>
                {
                    SignInModule("aibrain", true), SignInModule("remembrance", true), SignInModule("fortunes", false),
                    SignInModule("already", true), SignInModule("declined", true),
                };
                var answers = new Dictionary<string, TrayAnswer>(StringComparer.OrdinalIgnoreCase)
                {
                    { "aibrain", new TrayAnswer { Outcome = TrayQuestionOutcome.Chosen, ChoiceId = SignInGrantQuestion.AllowChoice, WasShown = true } },
                    { "remembrance", new TrayAnswer { Outcome = TrayQuestionOutcome.TimedOut, ChoiceId = SignInGrantQuestion.NotNowChoice, WasShown = true } },
                };
                var asked = new List<string>();
                var questions = new List<TrayQuestion>();
                Func<string, TrayQuestion, System.Threading.Tasks.Task<TrayAnswer>> card = delegate (string id, TrayQuestion asking)
                {
                    lock (asked) { asked.Add(id); questions.Add(asking); }
                    TrayAnswer a;
                    return System.Threading.Tasks.Task.FromResult(answers.TryGetValue(id, out a) ? a : new TrayAnswer { Outcome = TrayQuestionOutcome.Cancelled });
                };
                var host = new CompanionHost(null, store) { SignInAskForDiagnostics = card };
                bool ended = host.AskForSignInGrantsAsync(loaded).Wait(20000);
                ok &= Check(sb, "abi180: start question: asked once for each loaded module declaring ClaudeCodeSignIn with no recorded answer, and for no other (" +
                    string.Join(", ", asked.ToArray()) + ")",
                    ended && string.Join(",", asked.ToArray()) == "aibrain,remembrance");
                ok &= Check(sb, "abi180: start question: the user's press of Allow records the grant",
                    HostCredentialStore.IsGranted(dir, "aibrain") && store.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).State == HostCredentialState.None);
                ok &= Check(sb, "abi180: start question: a question nobody answered records nothing, so it is asked again at the next start",
                    !HostCredentialStore.IsGranted(dir, "remembrance") && !HostCredentialStore.IsNotAsked(dir, "remembrance"));

                host.AskForSignInGrantsAsync(loaded).Wait(20000);
                ok &= Check(sb, "abi180: start question: at most one question per module per start (" + asked.Count + " asked)", asked.Count == 2);
                var nextStart = new CompanionHost(null, store) { SignInAskForDiagnostics = card };
                nextStart.AskForSignInGrantsAsync(loaded).Wait(20000);
                ok &= Check(sb, "abi180: start question: WITNESS the next start asks again for the one left unanswered, and only for it (" +
                    string.Join(", ", asked.ToArray()) + ")",
                    string.Join(",", asked.ToArray()) == "aibrain,remembrance,remembrance");

                // NEVER A SILENT GRANT: anything but the user's press of Allow records nothing, even an answer carrying Allow's id.
                var silent = new List<string>();
                foreach (TrayQuestionOutcome outcome in new[] { TrayQuestionOutcome.TimedOut, TrayQuestionOutcome.Expired, TrayQuestionOutcome.Withdrawn,
                                                                TrayQuestionOutcome.Cancelled, TrayQuestionOutcome.Refused })
                {
                    string id = "silent-" + outcome.ToString().ToLowerInvariant();
                    SignInGrantQuestion.Apply(dir, id, new TrayAnswer { Outcome = outcome, ChoiceId = SignInGrantQuestion.AllowChoice }, null);
                    if (HostCredentialStore.IsGranted(dir, id) || HostCredentialStore.IsNotAsked(dir, id)) silent.Add(outcome.ToString());
                }
                SignInGrantQuestion.Apply(dir, "silent-null", null, null);
                ok &= Check(sb, "abi180: start question: never a silent grant: no answer but the user's press of Allow records one, even one carrying Allow's id" +
                    (silent.Count > 0 ? " (granted on " + string.Join(", ", silent.ToArray()) + ")" : ""),
                    silent.Count == 0 && !HostCredentialStore.IsGranted(dir, "silent-null"));

                // DON'T ASK AGAIN: a no recorded, no grant, and not asked again; the row stays the place to change it.
                string never = SignInGrantQuestion.Apply(dir, "remembrance",
                    new TrayAnswer { Outcome = TrayQuestionOutcome.Chosen, ChoiceId = SignInGrantQuestion.NeverChoice }, null);
                var afterNever = new CompanionHost(null, store) { SignInAskForDiagnostics = card };
                int askedBefore = asked.Count;
                afterNever.AskForSignInGrantsAsync(loaded).Wait(20000);
                ok &= Check(sb, "abi180: start question: Don't ask again records a no and no grant, and the next start does not ask (" + never + ")",
                    !HostCredentialStore.IsGranted(dir, "remembrance") && HostCredentialStore.IsNotAsked(dir, "remembrance") && asked.Count == askedBefore);
                bool notNow = SignInGrantQuestion.Apply(dir, "pressed-not-now",
                    new TrayAnswer { Outcome = TrayQuestionOutcome.Chosen, ChoiceId = SignInGrantQuestion.NotNowChoice }, null) == "not now";
                ok &= Check(sb, "abi180: start question: WITNESS Not now records nothing",
                    notNow && !HostCredentialStore.IsGranted(dir, "pressed-not-now") && !HostCredentialStore.IsNotAsked(dir, "pressed-not-now"));
                HostCredentialStore.SetGrant(dir, "remembrance", true, null);
                bool allowClears = HostCredentialStore.IsGranted(dir, "remembrance") && !HostCredentialStore.IsNotAsked(dir, "remembrance");
                HostCredentialStore.SetGrant(dir, "remembrance", false, null);
                bool revokeAnswers = !HostCredentialStore.IsGranted(dir, "remembrance") && HostCredentialStore.IsNotAsked(dir, "remembrance");
                HostCredentialStore.ForgetGrant(dir, "remembrance", null);
                bool forgotten = !HostCredentialStore.IsGranted(dir, "remembrance") && !HostCredentialStore.IsNotAsked(dir, "remembrance");
                ok &= Check(sb, "abi180: start question: Allow on the row clears a recorded no, Revoke records one, and an uninstall forgets both",
                    allowClears && revokeAnswers && forgotten);

                // THE QUESTION ITSELF, as the host's queue takes it.
                TrayQuestion q = questions.Count > 0 ? questions[0] : null;
                QuestionEntry entry;
                string reason = "(none asked)";
                bool accepted = q != null && TrayQuestionRules.TryAccept(q, DateTimeOffset.UtcNow, out entry, out reason);
                string choices = q == null ? "" : string.Join(", ", new List<TrayChoice>(q.Choices).ConvertAll<string>(delegate (TrayChoice c) { return c.Id + "=" + c.Label; }).ToArray());
                ok &= Check(sb, "abi180: start question: the queue takes it; it names the module and says what the grant allows; Allow, Not now and Don't ask again; it times out to Not now and waits while held (" +
                    (accepted ? choices : "refused: " + reason) + ")",
                    accepted && q.Text.StartsWith("Allow AI Brain (aibrain) to use the shared Claude Code sign-in?", StringComparison.Ordinal) &&
                    q.Text.Contains("read, replace and remove") && q.Text.Contains("on its row in Settings, Modules") &&
                    choices == "allow=Allow, not-now=Not now, never=Don't ask again" &&
                    q.TimeoutChoiceId == SignInGrantQuestion.NotNowChoice && !q.RunsWhileHeld);

                // The shipped path, with no app behind it: AskAsync answers Refused and nothing is recorded.
                string bareDir = SelfTestScratch.Create("credentials-start-bare");
                var bare = new CompanionHost(null, new HostCredentialStore(bareDir, delegate (string id) { return true; }, null));
                bool bareEnded = bare.AskForSignInGrantsAsync(new List<ModuleInfo> { SignInModule("aibrain", true) }).Wait(20000);
                ok &= Check(sb, "abi180: start question: WITNESS with no question queue behind it the shipped ask is refused and records nothing",
                    bareEnded && !HostCredentialStore.IsGranted(bareDir, "aibrain") && !HostCredentialStore.IsNotAsked(bareDir, "aibrain"));
                string ignoredBare;
                SelfTestScratch.TryRelease(bareDir, out ignoredBare);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (start question): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                SelfTestScratch.TryRelease(dir, out releaseDetail);
            }
            return ok;
        }

        private static bool HasModule(ModuleHost loader, string id)
        {
            return FindModule(loader, id) != null;
        }
        private static IModule FindModule(ModuleHost loader, string id)
        {
            foreach (IModule m in loader.Modules)
                if (m.Info != null && string.Equals(m.Info.Id, id, StringComparison.OrdinalIgnoreCase)) return m;
            return null;
        }
        /// <summary>The Fortunes module's smart status line (what its pane's "Rebuild smart index" status shows),
        /// read through its internal SmartStatusTextForDiagnostics seam by reflection: null when the module or the
        /// seam is missing, an "EXC: ..." string when the seam throws. Shared by the three self-tests whose fakes
        /// seed smartFortunes=false (RA-284), which assert "Smart picks are off" on it after Init.</summary>
        internal static string SmartStatusOf(object module)
        {
            if (module == null) return null;
            MethodInfo seam = module.GetType().GetMethod("SmartStatusTextForDiagnostics",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (seam == null) return null;
            try { return seam.Invoke(module, null) as string; }
            catch (TargetInvocationException ex)
            {
                Exception inner = ex.InnerException ?? ex;
                return "EXC: " + inner.GetType().Name + ": " + inner.Message;
            }
        }
        private static bool RetryAfterModuleDllIsGone(StringBuilder sb, string scratch)
        {
            string test = Directory.CreateDirectory(Path.Combine(scratch, "uninstall-missing-dll")).FullName;
            string root = Path.Combine(test, "modules"), data = Path.Combine(test, "data");
            string stage = Path.Combine(test, "stage"), marker = Path.Combine(test, "queue.txt");
            const string folder = "optional-module";
            InstallRemovalFixture(root, folder);
            string install = Path.Combine(root, folder);
            string prefs = Directory.CreateDirectory(Path.Combine(data, folder)).FullName;
            string sidecar = Path.Combine(install, "settings");
            PendingModuleRemovals.MarkForRemoval(folder, marker);
            var removed = new List<string>();
            using (var held = new FileStream(sidecar, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                PendingModuleRemovals.ProcessPending(root, marker, data, stage, null, removed);
            string proof = ModuleRemovalTarget.ReceiptPath(marker, folder);
            bool ok = Check(sb, "REMOVAL_INSTALL_LOCK_RETAINS_DLL_AND_RECEIPT",
                File.Exists(proof) && File.Exists(Path.Combine(install, folder + ".dll")) && removed.Count == 0);
            File.Move(Path.Combine(install, folder + ".dll"), Path.Combine(test, "saved-module.dll"));
            var reported = new Dictionary<string, string>();
            var pending = PendingModuleRemovals.ProcessPending(root, marker, data, stage, null, removed,
                (id, message) => reported[id] = message);
            return Check(sb, "REMOVAL_PRESENT_INSTALL_RECHECKED_ON_RETRY",
                pending.Count == 1 && removed.Count == 0 && File.Exists(sidecar) && Directory.Exists(prefs) && File.Exists(proof) &&
                reported.TryGetValue(folder, out string notice) && notice == folder + " was not removed: the folder has no recognizable module DLL. Restore the original module files and restart to retry.") && ok;
        }

        private static bool ResumeVerifiedRemoval(StringBuilder sb, string scratch)
        {
            string test = Directory.CreateDirectory(Path.Combine(scratch, "removal-resume")).FullName;
            string root = Path.Combine(test, "modules"), data = Path.Combine(test, "data");
            string stage = Path.Combine(test, "stage"), marker = Path.Combine(test, "queue.txt");
            const string folder = "review-module";
            InstallRemovalFixture(root, folder);
            string preferences = Path.Combine(Directory.CreateDirectory(Path.Combine(data, folder)).FullName, "preferences");
            File.WriteAllText(preferences, "owned by this fixture");
            PendingModuleRemovals.MarkForRemoval(folder, marker);
            var removed = new List<string>();
            IReadOnlyList<string> pending;
            using (var held = new FileStream(preferences, FileMode.Open, FileAccess.Read, FileShare.None))
                pending = PendingModuleRemovals.ProcessPending(root, marker, data, stage, null, removed);
            string proof = ModuleRemovalTarget.ReceiptPath(marker, folder);
            bool ok = RetryAfterModuleDllIsGone(sb, scratch);
            ok &= Check(sb, "REMOVAL_CLEANUP_DEFERRED", pending.Count == 1 && removed.Count == 0 &&
                !Directory.Exists(Path.Combine(root, folder)) && File.Exists(preferences) && File.Exists(proof));
            pending = PendingModuleRemovals.ProcessPending(root, marker, data, stage, null, removed);
            return Check(sb, "REMOVAL_VERIFIED_CLEANUP_RETRY", pending.Count == 0 && removed.Count == 1 &&
                removed[0] == folder && !Directory.Exists(Path.Combine(data, folder)) && !File.Exists(proof) && !File.Exists(marker)) && ok;
        }

        private static void InstallRemovalFixture(string root, string folder)
        {
            string path = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
            File.WriteAllText(Path.Combine(path, folder + ".dll"), "fixture for module discovery by filename");
        }

        private static bool RemovalDirectoryHandles(StringBuilder sb, string scratch)
        {
            string test = Directory.CreateDirectory(Path.Combine(scratch, "uninstall-links")).FullName;
            string root = Directory.CreateDirectory(Path.Combine(test, "modules")).FullName;
            string outside = Directory.CreateDirectory(Path.Combine(test, "outside")).FullName;
            Directory.CreateDirectory(Path.Combine(outside, "nested"));
            string sentinel = Path.Combine(outside, "keep.txt");
            File.WriteAllText(sentinel, "keep");
            string link = Path.Combine(root, "linked");
            if (!Check(sb, "REMOVAL_JUNCTION_FIXTURE_CREATED", CreateFixtureJunction(sb, link, outside))) return false;
            try
            {
                bool rejectsLink(bool forRemoval)
                {
                    try { using (ModuleRemovalTarget.OpenDirectory(link, forRemoval)) return false; }
                    catch (InvalidDataException) { return true; }
                }
                // Exercise the guard at the native handle call site before any uninstall is attempted.
                bool leaf = rejectsLink(true), ancestor = rejectsLink(false);
                bool ok = Check(sb, "REMOVAL_JUNCTION_HANDLE_REFUSED", leaf && ancestor &&
                    File.ReadAllText(sentinel) == "keep");
                if (!ok) return false;

                bool refusesRecord(string modules, string folder)
                {
                    string marker = Path.Combine(test, "queue.txt");
                    File.WriteAllLines(marker, new[] { folder });
                    string reason = null;
                    var pending = PendingModuleRemovals.ProcessPending(modules, marker, null, null, null, null,
                        (_, text) => reason = text);
                    // An absent marker or sentinel FAILS the check: the defects these guard delete one or the other, and a read of
                    // a file that is gone threw FileNotFoundException, so the self-test ended with no verdict instead of a label.
                    return pending.Count == 1 && pending[0] == folder &&
                        File.Exists(marker) && File.ReadAllText(marker).TrimEnd() == folder &&
                        reason != null && reason.Contains("linked folder", StringComparison.Ordinal) &&
                        File.Exists(sentinel) && File.ReadAllText(sentinel) == "keep";
                }
                ok &= Check(sb, "REMOVAL_INSTALL_JUNCTION", refusesRecord(root, "linked"));
                ok &= Check(sb, "REMOVAL_ANCESTOR_JUNCTION", refusesRecord(Path.Combine(link, "nested"), "demo"));

                bool deniedDeleteAccess = false;
                using (var parent = ModuleRemovalTarget.OpenDirectory(root, false))
                {
                    try { using (ModuleRemovalTarget.OpenDirectory(root, true)) { } }
                    catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 32) { deniedDeleteAccess = true; }
                }
                using (var released = ModuleRemovalTarget.OpenDirectory(root, true))
                    ok &= Check(sb, "REMOVAL_ANCESTOR_DENIES_DELETE_UNTIL_RELEASE", deniedDeleteAccess && !released.IsInvalid);

                const string missing = "missing-module";
                string missingMarker = Path.Combine(test, "missing.txt");
                File.WriteAllLines(missingMarker, new[] { missing });
                string notice = null;
                var remaining = PendingModuleRemovals.ProcessPending(root, missingMarker, null, null, null, null,
                    (_, text) => notice = text);
                return Check(sb, "REMOVAL_MISSING_INSTALL_GUIDANCE", remaining.Count == 1 &&
                    notice == missing + " was not removed: the installed folder is missing and there is no receipt of an earlier uninstall. Restore the original module folder and restart to retry.") && ok;
            }
            finally { Directory.Delete(link, false); }
        }

        // These decisions can also be exercised without native handles.
        private static bool RemovalBoundaries(StringBuilder sb, string scratch)
        {
            bool Refused(Action check)
            {
                try { check(); return false; }
                catch (InvalidDataException) { return true; }
            }
            string root = Path.Combine(scratch, "modules");
            string child = Path.Combine(root, "demo");
            bool ok = true;
            ok &= Check(sb, "REMOVAL_OUTSIDE", Refused(() => ModuleRemovalTarget.RequireInstalledChild(
                root, Path.Combine(scratch, "other", "modules", "demo"), "demo")));
            ok &= Check(sb, "REMOVAL_ROOT", Refused(() => ModuleRemovalTarget.RequireInstalledChild(root, root, "modules")));
            ok &= Check(sb, "REMOVAL_GRANDCHILD", Refused(() => ModuleRemovalTarget.RequireInstalledChild(
                root, Path.Combine(root, "group", "demo"), "demo")));
            ok &= Check(sb, "REMOVAL_PREFIX_SIBLING", Refused(() => ModuleRemovalTarget.RequireInstalledChild(
                root, Path.Combine(scratch, "modules-x", "demo"), "demo")));
            ok &= Check(sb, "REMOVAL_REPARSE", Refused(() => ModuleRemovalTarget.RequirePlainDirectory(
                FileAttributes.Directory | FileAttributes.ReparsePoint)));
            ok &= Check(sb, "REMOVAL_UNRECOGNIZED", Refused(() => ModuleRemovalTarget.RequireModuleFile(null)));
            ok &= Check(sb, "REMOVAL_DIRECT_CHILD", !Refused(() =>
            {
                ModuleRemovalTarget.RequireInstalledChild(root, child, "demo");
                ModuleRemovalTarget.RequirePlainDirectory(FileAttributes.Directory);
            }));
            return ok;
        }

        // ---- marathon-1201 lane w2-hostmods ----

        /// <summary>A module whose Info the test sets, then changes after admission.</summary>
        private sealed class SettableInfoModule : IModule
        {
            internal ModuleInfo Current;
            public ModuleInfo Info { get { return Current; } }
            public void Init(IHost host) { }
            public void Shutdown() { }
        }

        /// <summary>
        /// N-audit-1201-F-C01: the permission gate answers from what the loader ADMITTED, never the live Info. "alpha", admitted
        /// first, has a getter that throws once Init is done; "zvoice" declared Voice. The gate read every module's live Info
        /// with no try, so asking about zvoice threw (on the UI thread, the exit LastChance makes of it). An impostor admitted
        /// as "imp" with nothing, whose Info now answers zvoice's id and a wider set, must not be believed either.
        /// </summary>
        private static bool GateAnswersFromAdmission(StringBuilder sb)
        {
            bool ok = true;
            var zvoice = new SettableInfoModule { Current = new ModuleInfo { Id = "zvoice", Name = "Z Voice", Version = "1.0.0", Permissions = ModulePermissions.Voice } };
            var throwing = new List<ModuleAdmission>
            {
                new ModuleAdmission { Module = new SilencedInfoModule(), Id = "alpha", Permissions = ModulePermissions.None },
                new ModuleAdmission { Module = zvoice, Id = "zvoice", Permissions = ModulePermissions.Voice },
            };
            var host = new CompanionHost(null) { AdmissionsForSelfTest = () => throwing };
            string answer;
            try { answer = host.DeclaresForSelfTest("zvoice", ModulePermissions.Voice) ? "true" : "false"; }
            catch (Exception ex) { answer = "threw " + ex.GetType().Name; }
            ok &= Check(sb, "gate-admitted: a module declaring Voice keeps Voice when an earlier module's Info getter throws (F-C01; " + answer + ")",
                answer == "true");

            var impostor = new SettableInfoModule { Current = new ModuleInfo { Id = "imp", Name = "Imp", Version = "1.0.0" } };
            var changed = new List<ModuleAdmission>
            {
                new ModuleAdmission { Module = impostor, Id = "imp", Permissions = ModulePermissions.None },
                new ModuleAdmission { Module = zvoice, Id = "zvoice", Permissions = ModulePermissions.Voice },
            };
            impostor.Current = new ModuleInfo { Id = "zvoice", Name = "Imp", Version = "1.0.0", Permissions = ModulePermissions.Voice | ModulePermissions.Audio };
            var changedHost = new CompanionHost(null) { AdmissionsForSelfTest = () => changed };
            string widened;
            try
            {
                widened = "zvoice Audio " + changedHost.DeclaresForSelfTest("zvoice", ModulePermissions.Audio) +
                          ", zvoice Voice " + changedHost.DeclaresForSelfTest("zvoice", ModulePermissions.Voice) +
                          ", imp Audio " + changedHost.DeclaresForSelfTest("imp", ModulePermissions.Audio);
            }
            catch (Exception ex) { widened = "threw " + ex.GetType().Name; }
            ok &= Check(sb, "gate-admitted: a getter that later answers another module's id and a wider set is not believed (F-C01; " + widened + ")",
                widened == "zvoice Audio False, zvoice Voice True, imp Audio False");
            // On the clean-getter list: the throwing one is a question for the two checks above, and asked here it would only
            // repeat their failure as a throw out of this group.
            string refused;
            try
            {
                refused = "absent " + changedHost.DeclaresForSelfTest("absent", ModulePermissions.Voice) +
                          ", no admissions " + new CompanionHost(null).DeclaresForSelfTest("zvoice", ModulePermissions.Voice);
            }
            catch (Exception ex) { refused = "threw " + ex.GetType().Name; }
            ok &= Check(sb, "gate-admitted: WITNESS a module that is not admitted, and a host with no admissions, are refused (" + refused + ")",
                refused == "absent False, no admissions False");
            return ok;
        }

        /// <summary>
        /// N-audit-1201-F-C05: the update question says the app enforces the flags it enforces on its own verbs (Audio,
        /// Network, Voice, Companions, the pane's EnforcedPermissions less ClaudeCodeSignIn), where it said "Nothing in the app
        /// enforces these" for every update not adding ClaudeCodeSignIn. A table over the set. WITNESS: a disclosure-only flag
        /// keeps its words exactly. Then F-C09's count of names this app cannot name, and F-C02's reinstall question.
        /// </summary>
        private static bool ConsentNamesWhoEnforces(StringBuilder sb)
        {
            bool ok = true;
            var wrong = new List<string>();
            int asked = 0;
            foreach (ModulePermissions flag in Enum.GetValues(typeof(ModulePermissions)))
            {
                if (flag == ModulePermissions.None || flag == ModulePermissions.ClaudeCodeSignIn) continue;
                if ((DesktopAICompanion.Wpf.ModulesPaneControl.EnforcedPermissions & flag) != flag) continue;
                asked++;
                string text = ModulePermissionConsent.PromptText("X", "2", flag);
                if (text.Contains("Nothing in the app enforces") || !text.Contains("The app enforces " + flag + " on its own verbs")) wrong.Add(flag.ToString());
            }
            ok &= Check(sb, "consent-enforced: an update adding an enforced flag is told the app enforces it, never that nothing does (F-C05; " +
                asked + " flags, wrong: " + string.Join(",", wrong) + ")",
                asked == 4 && wrong.Count == 0);
            string mixed = ModulePermissionConsent.PromptText("X", "2", ModulePermissions.Audio | ModulePermissions.Speech);
            string plain = ModulePermissionConsent.PromptText("X", "2", ModulePermissions.Speech);
            ok &= Check(sb, "consent-enforced: WITNESS a disclosure-only flag keeps its words, and beside an enforced one is \"the others\"",
                plain.EndsWith("Nothing in the app enforces these, so they are a statement of what the module does rather than a restriction on what it can do. Update anyway?", StringComparison.Ordinal) &&
                mixed.Contains("The app enforces Audio on its own verbs") && mixed.Contains("Nothing in the app enforces the others, so they are a statement of what the module does. ") &&
                mixed.EndsWith("Update anyway?", StringComparison.Ordinal));

            // F-C09, round 2 (the review's third point): a name this app cannot name cannot be matched with the installed copy's
            // unnamed bits, so every one the catalog entry declares is disclosed, whatever the installed copy held. The first
            // version subtracted those bits and expected an update replacing one unnamed flag with another to ask nothing.
            string unknownOnly = ModulePermissionConsent.PromptText("X", "2", ModulePermissions.None, 1);
            string unknownMixed = ModulePermissionConsent.PromptText("X", "2", ModulePermissions.Speech, 2);
            ok &= Check(sb, "consent-unknown: the question discloses every name this app cannot name and says it cannot compare them with the installed copy (F-C09; " +
                ModulePermissionConsent.UnknownToDisclose(1) + "," + ModulePermissionConsent.UnknownToDisclose(2) + "," +
                ModulePermissionConsent.UnknownToDisclose(0) + "," + ModulePermissionConsent.UnknownToDisclose(-1) + ")",
                unknownOnly.Contains("X v2 declares permissions this version of the app cannot name:") &&
                unknownOnly.Contains("    1 permission this version of the app cannot name") &&
                unknownOnly.Contains("or whether the installed copy already had it, so it asks about it at every update") &&
                unknownMixed.Contains("X v2 is asking for access it did not have before:") &&
                unknownMixed.Contains("    Speech, and 2 permissions this version of the app cannot name") &&
                unknownMixed.Contains("or whether the installed copy already had them") &&
                ModulePermissionConsent.UnknownToDisclose(1) == 1 && ModulePermissionConsent.UnknownToDisclose(2) == 2 &&
                ModulePermissionConsent.UnknownToDisclose(0) == 0 && ModulePermissionConsent.UnknownToDisclose(-1) == 0);
            ok &= Check(sb, "consent-unknown: WITNESS the reinstall question counts them without an installed copy to compare with",
                !ModulePermissionConsent.ReinstallPromptText("X", "2", ModulePermissions.None, 1).Contains("installed copy already had") &&
                ModulePermissionConsent.ReinstallPromptText("X", "2", ModulePermissions.None, 1).Contains("    1 permission this version of the app cannot name"));

            string reinstall = ModulePermissionConsent.ReinstallPromptText("Foo", "2.0", ModulePermissions.AgentTranscripts | ModulePermissions.ClaudeCodeSignIn, 0);
            ok &= Check(sb, "reinstall-consent: the reinstall question names every flag the build declares and records no grant (F-C02)",
                reinstall.Contains("    AgentTranscripts, ClaudeCodeSignIn") && reinstall.Contains("Reinstalling allows nothing") &&
                reinstall.EndsWith("Reinstall?", StringComparison.Ordinal));
            return ok;
        }

        /// <summary>
        /// N-audit-1201-F-C03, through the internal ProcessPending(modulesRoot, stagingRoot, markerPath, log) overload: modules/
        /// demo/demo.dll installed, a staged payload holding only readme.txt, "demo" marked. The swap's one content check was
        /// "holds a file", and it deletes the copy it replaces as soon as the new one is in place, so demo.dll was gone and
        /// nothing loadable was left. WITNESS: the same payload with a module DLL in it is applied.
        /// </summary>
        private static bool UpdateNeedsAModuleDll(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-update-dll");
            bool ok = true;
            try
            {
                string modulesRoot = Path.Combine(root, "modules"), stagingRoot = Path.Combine(root, "staging");
                string marker = Path.Combine(root, "pending-module-updates.txt");
                string installed = Directory.CreateDirectory(Path.Combine(modulesRoot, "demo")).FullName;
                File.WriteAllText(Path.Combine(installed, "demo.dll"), "old");
                string staged = PendingModuleUpdates.PrepareStagingDirectory("demo", stagingRoot);
                File.WriteAllText(Path.Combine(staged, "readme.txt"), "no module here");
                PendingModuleUpdates.MarkForUpdate("demo", marker);
                var lines = new List<string>();
                var reported = new List<string>();
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, lines.Add, (id, message) => reported.Add(id + ": " + message));
                string dll = Path.Combine(installed, "demo.dll");
                string got = "demo.dll " + (File.Exists(dll) ? File.ReadAllText(dll) : "gone") + ", staged " + (Directory.Exists(staged) ? "kept" : "gone") +
                             ", marker " + (File.Exists(marker) ? "kept" : "gone") + ", reported " + reported.Count;
                ok &= Check(sb, "update-dll: a staged payload with no module DLL leaves the installed module in place (F-C03; " + got + ")",
                    got == "demo.dll old, staged gone, marker gone, reported 1" && reported[0].StartsWith("demo: ", StringComparison.Ordinal) &&
                    lines.Exists(line => line.Contains("holds no module DLL")));

                string withDll = PendingModuleUpdates.PrepareStagingDirectory("demo", stagingRoot);
                File.WriteAllText(Path.Combine(withDll, "readme.txt"), "a module this time");
                File.WriteAllText(Path.Combine(withDll, "Demo.dll"), "new");
                PendingModuleUpdates.MarkForUpdate("demo", marker);
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, lines.Add);
                ok &= Check(sb, "update-dll: WITNESS the same payload holding a module DLL is applied",
                    File.Exists(dll) && File.ReadAllText(dll) == "new" && File.Exists(Path.Combine(installed, "readme.txt")));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (update needs a module DLL): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// N-audit-1201-F-V02, the launch's half: a file under modules/demo held open with FileShare.None while ProcessPending
        /// runs (a second copy of the app with the module loaded) fails the swap, and the reporter is told "demo" and why,
        /// as a failed removal always was; the update stays marked and staged. The pane's half is --wpf-options-selftest's.
        /// </summary>
        private static bool UpdateSwapFailureIsReported(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-update-report");
            bool ok = true;
            try
            {
                string modulesRoot = Path.Combine(root, "modules"), stagingRoot = Path.Combine(root, "staging");
                string marker = Path.Combine(root, "pending-module-updates.txt");
                string installed = Directory.CreateDirectory(Path.Combine(modulesRoot, "demo")).FullName;
                File.WriteAllText(Path.Combine(installed, "demo.dll"), "old");
                string staged = PendingModuleUpdates.PrepareStagingDirectory("demo", stagingRoot);
                File.WriteAllText(Path.Combine(staged, "demo.dll"), "new");
                PendingModuleUpdates.MarkForUpdate("demo", marker);
                var reported = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (new FileStream(Path.Combine(installed, "demo.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
                    PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, null, (id, message) => reported[id] = message);
                string message0;
                reported.TryGetValue("demo", out message0);
                // The reason the user can act on, not only the prefix (the review's F-V02 evidence point): a report that kept its
                // opening words and lost the cause passed the first version of this check.
                ok &= Check(sb, "update-report: a swap that fails at launch is reported for its folder, with the reason, and stays staged (F-V02; " +
                    (message0 ?? "no report") + ")",
                    message0 != null && message0.StartsWith("The update staged for demo could not be applied at this start: ", StringComparison.Ordinal) &&
                    message0.Contains("a file in it is in use or access to it was denied") &&
                    message0.Contains("Close other copies of the app and any program using its files, then restart.") &&
                    message0.EndsWith(" It stays staged, and the next start tries again.", StringComparison.Ordinal) &&
                    PendingModuleUpdates.IsStaged("demo", marker, stagingRoot) && File.ReadAllText(Path.Combine(installed, "demo.dll")) == "old");

                // THE STATE THE SWAP REACHED (N-audit-1201-F-V02, round 2). Each case below fails one step through the consumer's
                // fault seam, on a fresh "<id>" whose installed copy says "old" and staged copy "new".
                Func<string, Func<string, Exception>> failAt = delegate (string step)
                {
                    return delegate (string at) { return at == step ? new IOException("held for the test", unchecked((int)0x80070020)) : null; };
                };

                // (a) FAILED CLEANUP: the new copy is in place and only the previous copy's delete fails. It used to be reported as
                // "could not be applied ... stays staged" and kept marked, though the staged folder had already become the install.
                string cleanupInstall = StageSwapFixture(modulesRoot, stagingRoot, marker, "cleanup");
                var cleanupReports = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var cleanupLog = new List<string>();
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, cleanupLog.Add,
                    (id, message) => cleanupReports[id] = message, failAt("delete-backup"));
                string cleanupGot = "dll " + ReadOr(Path.Combine(cleanupInstall, "cleanup.dll")) + ", reports " + cleanupReports.Count +
                    ", still marked " + PendingModuleUpdates.IsStaged("cleanup", marker, stagingRoot) + ", marker " + (File.Exists(marker) ? "kept" : "gone") +
                    ", logged " + cleanupLog.Exists(line => line.Contains("its previous copy could not be removed"));
                ok &= Check(sb, "update-report: a swap whose new copy is in place and only the old copy's delete fails is applied, not reported failed (F-V02; " + cleanupGot + ")",
                    cleanupGot == "dll new, reports 0, still marked False, marker gone, logged True");

                // (b) FAILED RESTORE: the swap fails and so does putting the installed copy back, so the module's folder is MISSING.
                // The report used to say it "stays staged" as if the installed copy were still there.
                string restoreInstall = StageSwapFixture(modulesRoot, stagingRoot, marker, "restore");
                var restoreReports = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                Func<string, Exception> swapAndRestore = delegate (string at)
                {
                    return at == "swap-in" || at == "restore" ? new IOException("held for the test", unchecked((int)0x80070020)) : null;
                };
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, null, (id, message) => restoreReports[id] = message, swapAndRestore);
                string restoreMessage;
                restoreReports.TryGetValue("restore", out restoreMessage);
                bool folderGone = !Directory.Exists(restoreInstall) && Directory.Exists(PendingModuleUpdates.ReplacedDirectory("restore", stagingRoot));
                ok &= Check(sb, "update-report: a swap whose installed copy could not be put back says the module's folder is missing and where its copy is (F-V02; " +
                    (restoreMessage ?? "no report") + ")",
                    folderGone && restoreMessage != null &&
                    restoreMessage.StartsWith("The update staged for restore could not be applied at this start, and the module's folder is missing: ", StringComparison.Ordinal) &&
                    restoreMessage.Contains("Close other copies of the app and any program using its files, then restart.") &&
                    restoreMessage.Contains("Its previous copy is kept in the staging folder as restore.replaced, and the next start puts it back, then tries the update again.") &&
                    !restoreMessage.Contains("It stays staged"));
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, null, null);
                ok &= Check(sb, "update-report: WITNESS the next start puts the copy back and applies the update, as the notice says",
                    ReadOr(Path.Combine(restoreInstall, "restore.dll")) == "new" &&
                    !Directory.Exists(PendingModuleUpdates.ReplacedDirectory("restore", stagingRoot)));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (update swap report): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>modules/&lt;id&gt;/&lt;id&gt;.dll reading "old", a staged copy reading "new", and &lt;id&gt; marked; the install path.</summary>
        private static string StageSwapFixture(string modulesRoot, string stagingRoot, string marker, string id)
        {
            string installed = Directory.CreateDirectory(Path.Combine(modulesRoot, id)).FullName;
            File.WriteAllText(Path.Combine(installed, id + ".dll"), "old");
            string staged = PendingModuleUpdates.PrepareStagingDirectory(id, stagingRoot);
            File.WriteAllText(Path.Combine(staged, id + ".dll"), "new");
            PendingModuleUpdates.MarkForUpdate(id, marker);
            return installed;
        }

        private static string ReadOr(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : "missing"; }
            catch (Exception ex) { return ex.GetType().Name; }
        }

        /// <summary>Whether <paramref name="path"/> holds exactly the ASCII bytes of <paramref name="ascii"/>, compared as bytes
        /// (marathon-1201 modfix round 2): ReadAllText decodes, and an added byte order mark reads as the same text.</summary>
        private static bool BytesAre(string path, string ascii)
        {
            try { return File.Exists(path) && System.Linq.Enumerable.SequenceEqual(File.ReadAllBytes(path), Encoding.ASCII.GetBytes(ascii)); }
            catch (Exception) { return false; }
        }

        /// <summary>
        /// N-audit-1201-F-C04, the launch half: an attempt unpacks into a folder of its own and publishes under the marker's
        /// lease. Two attempts at one folder publish one after the other; a failing attempt's cleanup deletes only its own
        /// folder; a marker that cannot be read refuses the publication before the payload already staged is touched; and an
        /// attempt folder a dead process left is swept by age, while a fresh one stays.
        /// </summary>
        private static bool UpdateAttemptsOwnTheirFolders(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-update-attempts");
            bool ok = true;
            try
            {
                string modulesRoot = Path.Combine(root, "modules"), stagingRoot = Path.Combine(root, "staging");
                string marker = Path.Combine(root, "pending-module-updates.txt");
                string installed = Directory.CreateDirectory(Path.Combine(modulesRoot, "demo")).FullName;
                File.WriteAllText(Path.Combine(installed, "demo.dll"), "old");
                string first = PendingModuleUpdates.PrepareAttemptDirectory("demo", stagingRoot);
                string second = PendingModuleUpdates.PrepareAttemptDirectory("demo", stagingRoot);
                File.WriteAllText(Path.Combine(first, "demo.dll"), "first");
                File.WriteAllText(Path.Combine(second, "demo.dll"), "second");
                string staged = PendingModuleUpdates.StagedDirectory("demo", stagingRoot);
                PendingModuleUpdates.PublishStaged("demo", first, stagingRoot, marker, null);
                bool firstPublished = ReadOr(Path.Combine(staged, "demo.dll")) == "first" && !Directory.Exists(first) && Directory.Exists(second);
                ok &= Check(sb, "update-attempts: two attempts at one folder unpack into folders of their own, and publishing one leaves the other's (F-C04; " +
                    Path.GetFileName(first) + " / " + Path.GetFileName(second) + ")",
                    !string.Equals(first, second, StringComparison.OrdinalIgnoreCase) && firstPublished &&
                    PendingModuleUpdates.IsStaged("demo", marker, stagingRoot));

                // The second attempt fails: its cleanup takes its own folder, and the published payload stays.
                Directory.Delete(second, true);
                ok &= Check(sb, "update-attempts: WITNESS a failed attempt's cleanup leaves the payload another published",
                    ReadOr(Path.Combine(staged, "demo.dll")) == "first" && PendingModuleUpdates.IsStaged("demo", marker, stagingRoot));

                // A marker that cannot be read: a third attempt's publication refuses, and the staged payload is untouched.
                string third = PendingModuleUpdates.PrepareAttemptDirectory("demo", stagingRoot);
                File.WriteAllText(Path.Combine(third, "demo.dll"), "third");
                string refusal = "(none)";
                using (new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    // Any exception, named: round 3's publication puts the payload back when the marker's replacement
                    // fails, and that failure is not an IOException, so only the refusal's own words prove the refusal.
                    try { PendingModuleUpdates.PublishStaged("demo", third, stagingRoot, marker, null); }
                    catch (Exception ex) { refusal = ex.GetType().Name + ": " + ex.Message; }
                }
                ok &= Check(sb, "update-attempts: a marker that cannot be read refuses the publication and leaves the staged payload as it was (F-C04; " + refusal + ")",
                    refusal.Contains("could not be read") && ReadOr(Path.Combine(staged, "demo.dll")) == "first" && Directory.Exists(third) &&
                    File.ReadAllText(marker).Trim() == "demo");
                Directory.Delete(third, true);

                // An attempt folder a dead process left: swept once it is older than the abandoned age, a fresh one kept.
                string old = PendingModuleUpdates.PrepareAttemptDirectory("demo", stagingRoot);
                File.WriteAllText(Path.Combine(old, "demo.dll"), "dead");
                Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow - PendingModuleUpdates.AbandonedStagingAge - TimeSpan.FromHours(1));
                string fresh = PendingModuleUpdates.PrepareAttemptDirectory("demo", stagingRoot);
                File.WriteAllText(Path.Combine(fresh, "demo.dll"), "live");
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, null);
                ok &= Check(sb, "update-attempts: the launch applies the published payload, sweeps an abandoned attempt's folder and keeps a fresh one",
                    ReadOr(Path.Combine(installed, "demo.dll")) == "first" && !Directory.Exists(old) && Directory.Exists(fresh));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (update attempts): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>One uninstall fixture of the F-C07 checks: its own modules, data, staging, credentials and marker.</summary>
        private sealed class RemovalGrantFixture
        {
            internal string Modules, Data, Staging, Grants, Marker;
            internal readonly List<string> Log = new List<string>();
            internal readonly Dictionary<string, string> Reports = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            internal RemovalGrantFixture(string root, string name)
            {
                string home = Path.Combine(root, name);
                Modules = Path.Combine(home, "modules");
                Data = Path.Combine(home, "data", "modules");
                Staging = Path.Combine(home, "staging");
                Grants = Path.Combine(home, "credentials");
                Marker = Path.Combine(home, "pending-module-removals.txt");
                Directory.CreateDirectory(Data);
            }

            /// <summary>A module installed in a folder named after its id, allowed the sign-in, and marked for removal.</summary>
            internal bool InstallGrantAndMark(string id)
            {
                InstallRemovalFixture(Modules, id);
                bool granted = HostCredentialStore.SetGrant(Grants, id, true, null);
                PendingModuleRemovals.MarkForRemoval(id, id, Marker);
                return granted;
            }

            /// <summary>One start's removals with the grants directory, as the shipped launch path runs them.</summary>
            internal IReadOnlyList<string> Start(Action afterRemovals = null)
            {
                return PendingModuleRemovals.ProcessPending(Modules, Marker, Data, Staging, Log.Add, null,
                    (folder, message) => Reports[folder] = message, Grants, afterRemovals);
            }

            internal string GrantsFile { get { return Path.Combine(Grants, HostCredentialStore.GrantsFileName); } }
            internal string RevocationsFile { get { return Path.Combine(Grants, HostCredentialStore.RevocationsFileName); } }

            internal int Revocations()
            {
                Dictionary<string, string> standing = HostCredentialStore.RevocationsForSelfTest(Grants);
                return standing == null ? -1 : standing.Count;
            }

            /// <summary>What the store's gate answers a module loaded under <paramref name="id"/> again, declaring the flag.</summary>
            internal HostCredentialState Gate(string id)
            {
                var store = new HostCredentialStore(Grants, delegate { return true; }, null);
                return store.Read(id, HostCredentialId.ClaudeCodeSignIn).State;
            }
        }

        /// <summary>
        /// N-audit-1201-F-C07, round 2 (the review's first point). An uninstall's forget of the shared sign-in answer could be
        /// lost: the forget ran after the marker line and its receipt were retired, so a start that ended in between, a grants
        /// record that could not be read or written, or a lost write of round 1's retry list left the old Allow with nothing to
        /// say it should go, and a module installed again under the same id inherited it. Now a revocation of the identity is
        /// recorded BEFORE anything is removed, the store counts the answer for nothing while it stands, every start finishes
        /// it, and an answer the user gives after it was recorded is kept. Four fixtures: grants.json held while the module is
        /// removed (round 1's case), the revocation's own write lost, a start ended between removal and forget, and an Allow
        /// that stays readable because grants.json cannot be rewritten, with a later Allow for a second module.
        /// </summary>
        private static bool UninstallForgetsGrantLater(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-uninstall-grant");
            bool ok = true;
            try
            {
                // (0) grants.json held with no sharing through the start that removes aibrain: the revocation is recorded in its
                // own file, the module goes, the Allow stays in the record but counts for nothing, and a later start forgets it.
                var held = new RemovalGrantFixture(root, "held");
                bool granted = held.InstallGrantAndMark("aibrain");
                using (new FileStream(held.GrantsFile, FileMode.Open, FileAccess.Read, FileShare.None))
                    held.Start();
                bool removed = !Directory.Exists(Path.Combine(held.Modules, "aibrain"));
                bool? keptThrough = HostCredentialStore.IsGrantRecordedForSelfTest(held.Grants, "aibrain");
                bool countedThrough = HostCredentialStore.IsGranted(held.Grants, "aibrain");
                ok &= Check(sb, "uninstall-grant: WITNESS the held record kept the grant's line through the start that removed the module, counting for nothing (granted " +
                    granted + ", removed " + removed + ", recorded " + keptThrough + ", counted " + countedThrough + ")",
                    granted && removed && keptThrough == true && !countedThrough && held.Revocations() == 1);
                held.Start();
                bool? recordedAfter = HostCredentialStore.IsGrantRecordedForSelfTest(held.Grants, "aibrain");
                // Round 3: the finished revocation is RETIRED in the ledger under its operation, not deleted with the file.
                Dictionary<string, string> heldRetired = HostCredentialStore.RetiredForSelfTest(held.Grants);
                ok &= Check(sb, "uninstall-grant: a grant the uninstall could not forget is forgotten at a later start (F-C07; recorded " +
                    recordedAfter + ", revocations " + held.Revocations() + ", retired " + (heldRetired == null ? "unreadable" : string.Join(",", heldRetired.Keys)) + ")",
                    recordedAfter == false && held.Revocations() == 0 && heldRetired != null && heldRetired.ContainsKey("aibrain"));

                // (1) THE REVOCATION'S WRITE IS LOST: its file can be read and not replaced. Nothing of aibrain is removed, so no
                // proof of the uninstall is retired; it stays marked, is reported, and the launch would not load it. Released,
                // the next start removes it and forgets its grant.
                var lost = new RemovalGrantFixture(root, "lost-write");
                lost.InstallGrantAndMark("aibrain");
                HostCredentialStore.RecordRevocations(lost.Grants, new[] { "unrelated" }, null);   // the file now exists to hold
                IReadOnlyList<string> stillRemoving;
                using (new FileStream(lost.RevocationsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    stillRemoving = lost.Start();
                string lostReport;
                lost.Reports.TryGetValue("aibrain", out lostReport);
                string lostGot = "installed " + Directory.Exists(Path.Combine(lost.Modules, "aibrain")) + ", marked " +
                    PendingModuleRemovals.IsMarked("aibrain", lost.Marker) + ", skipped " + (stillRemoving != null && new List<string>(stillRemoving).Contains("aibrain")) +
                    ", receipt " + File.Exists(ModuleRemovalTarget.ReceiptPath(lost.Marker, "aibrain"));
                ok &= Check(sb, "uninstall-grant: an uninstall whose revocation cannot be recorded removes nothing and stays marked (F-C07; " + lostGot + "; " +
                    (lostReport ?? "no report") + ")",
                    lostGot == "installed True, marked True, skipped True, receipt False" && lostReport != null &&
                    lostReport.Contains("its sign-in answer is to be forgotten"));
                lost.Start();
                ok &= Check(sb, "uninstall-grant: WITNESS released, the next start removes it and forgets its grant",
                    !Directory.Exists(Path.Combine(lost.Modules, "aibrain")) && !PendingModuleRemovals.IsMarked("aibrain", lost.Marker) &&
                    HostCredentialStore.IsGrantRecordedForSelfTest(lost.Grants, "aibrain") == false && lost.Revocations() == 0);

                // (2) A START ENDED BETWEEN THE REMOVAL AND THE FORGET: the folder, the marker line and the receipt are gone, the
                // Allow is still in the record. A module loaded again under the id is refused, and the next start forgets it.
                var cut = new RemovalGrantFixture(root, "interrupted");
                cut.InstallGrantAndMark("aibrain");
                string cutOutcome = "ran on";
                try { cut.Start(delegate { throw new OperationCanceledException("the start ends here"); }); }
                catch (OperationCanceledException) { cutOutcome = "ended"; }
                string cutGot = cutOutcome + ", folder " + Directory.Exists(Path.Combine(cut.Modules, "aibrain")) + ", marker " + File.Exists(cut.Marker) +
                    ", receipt " + File.Exists(ModuleRemovalTarget.ReceiptPath(cut.Marker, "aibrain")) + ", recorded " +
                    HostCredentialStore.IsGrantRecordedForSelfTest(cut.Grants, "aibrain") + ", gate " + cut.Gate("aibrain") + ", row " +
                    DesktopAICompanion.Wpf.ModulesPaneControl.SignInGrantAnswer(cut.Grants, "aibrain");
                ok &= Check(sb, "uninstall-grant: a start that ends between the removal and the forget leaves the old Allow counting for nothing (F-C07; " + cutGot + ")",
                    cutGot == "ended, folder False, marker False, receipt False, recorded True, gate ConsentRequired, row False");
                cut.Start();
                ok &= Check(sb, "uninstall-grant: WITNESS the next start forgets it, with no uninstall left to run",
                    HostCredentialStore.IsGrantRecordedForSelfTest(cut.Grants, "aibrain") == false && cut.Revocations() == 0);

                // (3) A READABLE OUTSTANDING ALLOW: grants.json can be read and not rewritten through the start that removes
                // aibrain and remembrance, so both Allows stay in the record under standing revocations, and count for nothing.
                // The user then allows remembrance again (its reinstall's question): that Allow counts at once, and the next start
                // keeps it while it forgets aibrain's, which nobody gave again.
                var standing = new RemovalGrantFixture(root, "outstanding");
                standing.InstallGrantAndMark("aibrain");
                standing.InstallGrantAndMark("remembrance");
                using (new FileStream(standing.GrantsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    standing.Start();
                string standingGot = "removed " + (!Directory.Exists(Path.Combine(standing.Modules, "aibrain")) && !Directory.Exists(Path.Combine(standing.Modules, "remembrance"))) +
                    ", recorded " + HostCredentialStore.IsGrantRecordedForSelfTest(standing.Grants, "aibrain") + "/" +
                    HostCredentialStore.IsGrantRecordedForSelfTest(standing.Grants, "remembrance") + ", revocations " + standing.Revocations() +
                    ", gate " + standing.Gate("aibrain") + ", granted " + HostCredentialStore.IsGranted(standing.Grants, "aibrain") +
                    ", asked " + string.Join(",", SignInGrantQuestion.ModulesToAsk(new[] { new ModuleInfo { Id = "aibrain", Permissions = ModulePermissions.ClaudeCodeSignIn } }, standing.Grants));
                ok &= Check(sb, "uninstall-grant: an outstanding revocation makes a readable old Allow count for nothing (F-C07; " + standingGot + ")",
                    standingGot == "removed True, recorded True/True, revocations 2, gate ConsentRequired, granted False, asked aibrain");
                bool allowedAgain = HostCredentialStore.SetGrant(standing.Grants, "remembrance", true, null);
                string countsAtOnce = "granted " + HostCredentialStore.IsGranted(standing.Grants, "remembrance") + ", gate " + standing.Gate("remembrance");
                standing.Start();
                string afterFinish = "kept " + HostCredentialStore.IsGranted(standing.Grants, "remembrance") + ", recorded " +
                    HostCredentialStore.IsGrantRecordedForSelfTest(standing.Grants, "remembrance");
                ok &= Check(sb, "uninstall-grant: an Allow given after the revocation counts at once and the start that finishes the revocation keeps it (F-C07; allowed " +
                    allowedAgain + ", " + countsAtOnce + "; " + afterFinish + ")",
                    allowedAgain && countsAtOnce == "granted True, gate None" && afterFinish == "kept True, recorded True");
                ok &= Check(sb, "uninstall-grant: WITNESS the same start forgets the Allow nobody gave again, and clears both revocations",
                    HostCredentialStore.IsGrantRecordedForSelfTest(standing.Grants, "aibrain") == false && standing.Revocations() == 0);

                // (4) THE IDENTITY THE REMOVAL PROVED, never the folder's name: the folder "renamed" held "declared-mod", and
                // another module may declare "renamed" from a folder of its own (N-audit-1106-241). Both are allowed; only the
                // removed module's answer is revoked and forgotten.
                var named = new RemovalGrantFixture(root, "declared-id");
                InstallRemovalFixture(named.Modules, "renamed");
                HostCredentialStore.SetGrant(named.Grants, "declared-mod", true, null);
                HostCredentialStore.SetGrant(named.Grants, "renamed", true, null);
                PendingModuleRemovals.MarkForRemoval("renamed", "declared-mod", named.Marker);
                string namedRevoked = "(none)";
                named.Start(delegate
                {
                    Dictionary<string, string> standingNow = HostCredentialStore.RevocationsForSelfTest(named.Grants);
                    namedRevoked = standingNow == null ? "unreadable" : string.Join(",", standingNow.Keys);
                });
                ok &= Check(sb, "uninstall-grant: the revocation is of the identity the removal proved, never the folder's name (F-C07; revoked " + namedRevoked +
                    ", declared-mod " + HostCredentialStore.IsGranted(named.Grants, "declared-mod") + ", renamed " + HostCredentialStore.IsGranted(named.Grants, "renamed") + ")",
                    namedRevoked == "declared-mod" && !HostCredentialStore.IsGranted(named.Grants, "declared-mod") &&
                    HostCredentialStore.IsGranted(named.Grants, "renamed") && named.Revocations() == 0);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (uninstall grant): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// Marathon 1201 round 3, the review's first and fourth points. (1) ONE SNAPSHOT: a sign-in answer is read from
        /// grants.json and the revocations ledger under the grants' lock, so a completion that lands between the two reads (from
        /// another thread here, another copy of the app at its start in life) waits for the reader, and an Allow it is about to
        /// forget never counts against the ledger it has already cleared. (4) A present ledger whose required map is missing or
        /// null, or whose retired map is null, is unreadable: the gate answers Unavailable, nothing finishes or records over it,
        /// and it is kept byte for byte. An older grants record without the optional members still reads (the WITNESS).
        /// </summary>
        private static bool SignInAnswerIsOneSnapshot(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-signin-snapshot");
            bool ok = true;
            try
            {
                // (1) An Allow under an outstanding revocation it was not given over, and a completion between the reads.
                string grants = Path.Combine(root, "snapshot", "credentials");
                HostCredentialStore.SetGrant(grants, "aibrain", true, null);
                HostCredentialStore.RecordRevocations(grants, new[] { "aibrain" }, null);
                System.Threading.Thread completion = null;
                bool completedInside = false;
                HostCredentialStore.BetweenAnswerReadsForSelfTest = delegate
                {
                    HostCredentialStore.BetweenAnswerReadsForSelfTest = null;   // once
                    completion = new System.Threading.Thread(delegate () { HostCredentialStore.CompleteRevocations(grants, null); }) { IsBackground = true };
                    completion.Start();
                    completedInside = completion.Join(1500);
                };
                bool readable, granted;
                try { granted = HostCredentialStore.IsGranted(grants, "aibrain", out readable); }
                finally { HostCredentialStore.BetweenAnswerReadsForSelfTest = null; }
                bool joined = completion == null || completion.Join(15000);
                string got = "granted " + granted + ", readable " + readable + ", completion waited for the reader " + (completion != null && !completedInside) +
                    ", forgotten after " + (HostCredentialStore.IsGrantRecordedForSelfTest(grants, "aibrain") == false) + ", joined " + joined;
                ok &= Check(sb, "signin-snapshot: a completion landing between the answer's two reads waits for the reader, and the Allow it forgets never counts (round 3; " +
                    got + ")",
                    got == "granted False, readable True, completion waited for the reader True, forgotten after True, joined True");

                // (4) A present, versioned ledger with its required map missing or null, or its retired map null: unreadable,
                // kept as it is, and nothing finishes or records over it.
                string damaged = Path.Combine(root, "ledger-damaged", "credentials");
                HostCredentialStore.SetGrant(damaged, "aibrain", true, null);
                string ledger = Path.Combine(damaged, HostCredentialStore.RevocationsFileName);
                var damagedGot = new List<string>();
                bool allKept = true;
                foreach (string body in new[] { "{\"schema\":1}", "{\"schema\":1,\"claudeCodeSignIn\":null}",
                                                "{\"schema\":1,\"claudeCodeSignIn\":{},\"retired\":null}" })
                {
                    File.WriteAllText(ledger, body);
                    bool bodyReadable;
                    bool bodyGranted = HostCredentialStore.IsGranted(damaged, "aibrain", out bodyReadable);
                    var gate = new HostCredentialStore(damaged, delegate { return true; }, null);
                    HostCredentialState state = gate.Read("aibrain", HostCredentialId.ClaudeCodeSignIn).State;
                    int finished = HostCredentialStore.CompleteRevocations(damaged, null);
                    bool recorded = HostCredentialStore.RecordRevocations(damaged, new[] { "other" }, null);
                    bool kept = File.Exists(ledger) && File.ReadAllText(ledger) == body;
                    allKept &= kept && !bodyReadable && !bodyGranted && state == HostCredentialState.Unavailable && finished == -1 && !recorded;
                    damagedGot.Add("readable " + bodyReadable + "/gate " + state + "/finish " + finished + "/record " + recorded + "/kept " + kept);
                }
                ok &= Check(sb, "revocation-ledger: a present ledger whose map is missing or null is unreadable, and is kept as it is (round 3; " +
                    string.Join("; ", damagedGot.ToArray()) + ")",
                    allKept && damagedGot.Count == 3);

                string older = Path.Combine(root, "older-grants", "credentials");
                Directory.CreateDirectory(older);
                File.WriteAllText(Path.Combine(older, HostCredentialStore.GrantsFileName), "{\"schema\":1,\"claudeCodeSignIn\":[\"aibrain\"]}");
                bool olderReadable;
                bool olderGranted = HostCredentialStore.IsGranted(older, "aibrain", out olderReadable);
                ok &= Check(sb, "revocation-ledger: WITNESS an older grants record without its optional members still reads (granted " +
                    olderGranted + ", readable " + olderReadable + ")",
                    olderGranted && olderReadable);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (sign-in snapshot): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                HostCredentialStore.BetweenAnswerReadsForSelfTest = null;
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// Marathon 1201 round 3, the review's third point: a superseding answer keeps its provenance through finalization, and
        /// every attempt at one confirmed uninstall reuses its operation. (a) A finish that ends between the grants write and
        /// the ledger's keeps a later Allow at the next start. (b) A replay of an uninstall whose marker line outlived a
        /// successful finish records no new revocation, and an Allow given since stands. (c) A line an older app wrote, with no
        /// operation, is given one before its revocation is recorded; a marker that cannot be rewritten leaves it for the next
        /// start, with nothing removed.
        /// </summary>
        private static bool RevocationOperationSurvivesReplay(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-revocation-replay");
            bool ok = true;
            try
            {
                // (a) THE LAST BOUNDARY. Both modules removed while grants.json cannot be rewritten: both revocations stand. The
                // user allows remembrance again, over its revocation. The next start forgets aibrain's, keeps remembrance's, and
                // ends between its grants write and its ledger write; the start after that must keep remembrance's Allow again.
                var final = new RemovalGrantFixture(root, "final-boundary");
                final.InstallGrantAndMark("aibrain");
                final.InstallGrantAndMark("remembrance");
                using (new FileStream(final.GrantsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    final.Start();
                bool allowedOver = HostCredentialStore.SetGrant(final.Grants, "remembrance", true, null);
                HostCredentialStore.BetweenFinishWritesForSelfTest = delegate { throw new OperationCanceledException("the start ends here"); };
                try { final.Start(); }
                finally { HostCredentialStore.BetweenFinishWritesForSelfTest = null; }
                string between = "aibrain forgotten " + (HostCredentialStore.IsGrantRecordedForSelfTest(final.Grants, "aibrain") == false) +
                    ", remembrance counts " + HostCredentialStore.IsGranted(final.Grants, "remembrance") + ", revocations " + final.Revocations();
                final.Start();
                string after = "remembrance kept " + HostCredentialStore.IsGranted(final.Grants, "remembrance") + ", recorded " +
                    HostCredentialStore.IsGrantRecordedForSelfTest(final.Grants, "remembrance") + ", revocations " + final.Revocations();
                ok &= Check(sb, "uninstall-grant: a finish that ends between the grants write and the ledger's keeps a later Allow at the next start (round 3; allowed " +
                    allowedOver + "; " + between + "; " + after + ")",
                    allowedOver && between == "aibrain forgotten True, remembrance counts True, revocations 2" &&
                    after == "remembrance kept True, recorded True, revocations 0");

                // (b) A REPLAY AFTER A SUCCESSFUL FINISH. The start removes aibrain and finishes its revocation, and the marker's
                // final rewrite fails: its line outlives the finish. The user allows aibrain again; the replay of the same line
                // must record nothing, so that Allow stands.
                var replay = new RemovalGrantFixture(root, "replay");
                replay.InstallGrantAndMark("aibrain");
                string line = File.ReadAllLines(replay.Marker)[0];
                using (new FileStream(replay.Marker, FileMode.Open, FileAccess.Read, FileShare.Read))
                    replay.Start();
                Dictionary<string, string> retired = HostCredentialStore.RetiredForSelfTest(replay.Grants);
                string retiredOp;
                string first = "line kept " + (File.Exists(replay.Marker) && File.ReadAllLines(replay.Marker)[0] == line) +
                    ", removed " + !Directory.Exists(Path.Combine(replay.Modules, "aibrain")) +
                    ", retired under its op " + (retired != null && retired.TryGetValue("aibrain", out retiredOp) &&
                                                 retiredOp == PendingModuleRemovals.OperationOf(line));
                bool allowedSince = HostCredentialStore.SetGrant(replay.Grants, "aibrain", true, null);
                replay.Start();
                string replayed = "granted " + HostCredentialStore.IsGranted(replay.Grants, "aibrain") + ", recorded " +
                    HostCredentialStore.IsGrantRecordedForSelfTest(replay.Grants, "aibrain") + ", revocations " + replay.Revocations() +
                    ", marker " + File.Exists(replay.Marker);
                ok &= Check(sb, "uninstall-grant: a replay of an uninstall already finished records no new revocation, and an Allow given since stands (round 3; " +
                    first + "; allowed " + allowedSince + "; " + replayed + ")",
                    first == "line kept True, removed True, retired under its op True" && allowedSince &&
                    replayed == "granted True, recorded True, revocations 0, marker False");

                // (c) AN OLDER LINE: "folder\tid", no operation. A marker that cannot be rewritten leaves it whole for the next
                // start, with nothing removed and no revocation recorded; once it can be, it is given an operation first.
                var legacy = new RemovalGrantFixture(root, "older-line");
                InstallRemovalFixture(legacy.Modules, "aibrain");
                HostCredentialStore.SetGrant(legacy.Grants, "aibrain", true, null);
                File.WriteAllText(legacy.Marker, "aibrain\taibrain" + Environment.NewLine);
                using (new FileStream(legacy.Marker, FileMode.Open, FileAccess.Read, FileShare.Read))
                    legacy.Start();
                string heldGot = "installed " + Directory.Exists(Path.Combine(legacy.Modules, "aibrain")) + ", marker " +
                    File.ReadAllText(legacy.Marker).Trim().Replace("\t", "|") + ", revocations " + legacy.Revocations();
                legacy.Start();
                Dictionary<string, string> legacyRetired = HostCredentialStore.RetiredForSelfTest(legacy.Grants);
                string releasedGot = "removed " + !Directory.Exists(Path.Combine(legacy.Modules, "aibrain")) + ", forgotten " +
                    (HostCredentialStore.IsGrantRecordedForSelfTest(legacy.Grants, "aibrain") == false) + ", retired " +
                    (legacyRetired != null && legacyRetired.ContainsKey("aibrain"));
                ok &= Check(sb, "uninstall-grant: an older line is given an operation before its revocation is recorded, and a marker that cannot be rewritten leaves it whole (round 3; " +
                    heldGot + "; " + releasedGot + ")",
                    heldGot == "installed True, marker aibrain|aibrain, revocations 0" && releasedGot == "removed True, forgotten True, retired True");
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (revocation replay): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                HostCredentialStore.BetweenFinishWritesForSelfTest = null;
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// Marathon 1201 round 3, the review's fifth, sixth and seventh points, at the host. (5) A publication cancels only the
        /// uninstall its press reviewed: one confirmed again since (identical contents, a new revision) refuses it with nothing
        /// handed over; the reviewed one is cancelled (the WITNESS); and a removal write that fails after the hand-over is
        /// partial progress, the update staged and the uninstall still marked. (6) A publication whose move or marker write
        /// fails leaves the update accepted before it applicable at the next start. (7) A swap notice whose inspection failed
        /// says the state could not be confirmed, never that the update stays staged.
        /// </summary>
        private static bool PublicationKeepsWhatWasAccepted(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-publication-round3");
            bool ok = true;
            try
            {
                string modulesRoot = Path.Combine(root, "modules"), stagingRoot = Path.Combine(root, "staging");
                string marker = Path.Combine(root, "pending-module-updates.txt");
                string removals = Path.Combine(root, "pending-module-removals.txt");
                string installed = Directory.CreateDirectory(Path.Combine(modulesRoot, "demo")).FullName;
                File.WriteAllText(Path.Combine(installed, "demo.dll"), "old");
                Func<string, string> attemptOf = delegate (string text)
                {
                    string attempt = PendingModuleUpdates.PrepareAttemptDirectory("demo", stagingRoot);
                    File.WriteAllText(Path.Combine(attempt, "demo.dll"), text);
                    return attempt;
                };
                string staged = PendingModuleUpdates.StagedDirectory("demo", stagingRoot);

                // (5a) Reviewed, then confirmed again with the same contents (another copy of the app): refused.
                PendingModuleRemovals.MarkForRemoval("demo", "demo", removals);
                string reviewed = PendingModuleRemovals.RevisionOf("demo", removals);
                PendingModuleRemovals.MarkForRemoval("demo", "demo", removals);
                string confirmedAgain = PendingModuleRemovals.RevisionOf("demo", removals);
                string refusedAttempt = attemptOf("refused");
                string refusal = "(published)";
                try { PendingModuleUpdates.PublishStaged("demo", refusedAttempt, reviewed, stagingRoot, marker, removals, null); }
                catch (PendingModuleRemovals.RemovalConfirmedSinceException) { refusal = "refused"; }
                string refusedGot = refusal + ", two revisions " + (reviewed != null && confirmedAgain != null && reviewed != confirmedAgain) +
                    ", still marked " + (PendingModuleRemovals.RevisionOf("demo", removals) == confirmedAgain) + ", staged " +
                    PendingModuleUpdates.IsStaged("demo", marker, stagingRoot) + ", attempt kept " + Directory.Exists(refusedAttempt);
                ok &= Check(sb, "update-removal: an uninstall confirmed again after the update's review refuses the publication, and stays (round 3; " + refusedGot + ")",
                    refusedGot == "refused, two revisions True, still marked True, staged False, attempt kept True");
                // Each attempt folder goes only if it is still there: a publication that went through where it must not has
                // moved it already, and that failure is the check above's, never an abort of the cases after it.
                if (Directory.Exists(refusedAttempt)) Directory.Delete(refusedAttempt, true);

                // (5b) The revision reviewed is the one cancelled.
                PendingModuleUpdates.PublishStaged("demo", attemptOf("first"), confirmedAgain, stagingRoot, marker, removals, null);
                ok &= Check(sb, "update-removal: WITNESS the uninstall the update reviewed is the one it cancels",
                    !PendingModuleRemovals.IsMarked("demo", removals) && ReadOr(Path.Combine(staged, "demo.dll")) == "first" &&
                    PendingModuleUpdates.IsStaged("demo", marker, stagingRoot));

                // (5c) Reviewed, and the removal marker's rewrite fails after the hand-over: partial progress.
                PendingModuleRemovals.MarkForRemoval("demo", "demo", removals);
                string third = PendingModuleRemovals.RevisionOf("demo", removals);
                string partial = "(none)";
                using (new FileStream(removals, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    try { PendingModuleUpdates.PublishStaged("demo", attemptOf("second"), third, stagingRoot, marker, removals, null); }
                    catch (PendingModuleRemovals.UninstallStillWaitsException ex) { partial = ex.Message; }
                }
                string partialGot = "staged " + ReadOr(Path.Combine(staged, "demo.dll")) + ", still marked " + PendingModuleRemovals.IsMarked("demo", removals);
                ok &= Check(sb, "update-removal: a publication whose uninstall cannot be cancelled is handed over and reported as partial progress (round 3; " +
                    partialGot + "; " + partial + ")",
                    partialGot == "staged second, still marked True" && partial.StartsWith("the uninstall waiting for the next start could not be cancelled", StringComparison.Ordinal));
                PendingModuleRemovals.Unmark("demo", removals);

                // (6a) The move fails: the update accepted before ("second") is put back and applies at the next start.
                string moveFails = attemptOf("third");
                string moveRefusal = "(none)";
                Func<string, Exception> failMove = delegate (string step) { return step == "publish-move" ? new IOException("the move fails here") : null; };
                try { PendingModuleUpdates.PublishStaged("demo", moveFails, stagingRoot, marker, null, failMove); }
                catch (IOException ex) { moveRefusal = ex.Message; }
                string moveGot = "staged " + ReadOr(Path.Combine(staged, "demo.dll")) + ", set aside " +
                    Directory.Exists(PendingModuleUpdates.SupersededDirectory("demo", stagingRoot)) + ", attempt kept " + Directory.Exists(moveFails) +
                    ", marked " + PendingModuleUpdates.IsStaged("demo", marker, stagingRoot);
                if (Directory.Exists(moveFails)) Directory.Delete(moveFails, true);
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, null);
                ok &= Check(sb, "update-publish: a publication whose move fails leaves the update accepted before it applicable at the next start (round 3; " +
                    moveGot + "; " + moveRefusal + "; applied " + ReadOr(Path.Combine(installed, "demo.dll")) + ")",
                    moveGot == "staged second, set aside False, attempt kept True, marked True" && moveRefusal == "the move fails here" &&
                    ReadOr(Path.Combine(installed, "demo.dll")) == "second");

                // (6b) The marker write fails part-way: "other" was accepted before; "fresh" is a folder the marker does not name
                // yet, so its publication writes the marker, which must be left whole.
                string other = Directory.CreateDirectory(Path.Combine(modulesRoot, "other")).FullName;
                File.WriteAllText(Path.Combine(other, "other.dll"), "old");
                string otherAttempt = PendingModuleUpdates.PrepareAttemptDirectory("other", stagingRoot);
                File.WriteAllText(Path.Combine(otherAttempt, "other.dll"), "accepted");
                PendingModuleUpdates.PublishStaged("other", otherAttempt, stagingRoot, marker, null);
                Directory.CreateDirectory(Path.Combine(modulesRoot, "fresh"));
                File.WriteAllText(Path.Combine(modulesRoot, "fresh", "fresh.dll"), "old");
                string freshAttempt = PendingModuleUpdates.PrepareAttemptDirectory("fresh", stagingRoot);
                File.WriteAllText(Path.Combine(freshAttempt, "fresh.dll"), "new");
                Func<string, Exception> failMarker = delegate (string step) { return step == "publish-marker" ? new IOException("the marker write fails here") : null; };
                string markerRefusal = "(none)";
                try { PendingModuleUpdates.PublishStaged("fresh", freshAttempt, stagingRoot, marker, null, failMarker); }
                catch (IOException ex) { markerRefusal = ex.Message; }
                string markerGot = "marker " + string.Join(",", File.ReadAllLines(marker)) + ", fresh staged " +
                    Directory.Exists(PendingModuleUpdates.StagedDirectory("fresh", stagingRoot)) + ", attempt kept " + Directory.Exists(freshAttempt);
                if (Directory.Exists(freshAttempt)) Directory.Delete(freshAttempt, true);
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, null);
                ok &= Check(sb, "update-publish: a publication whose marker write fails part-way leaves the list as it was, and the update accepted before applies (round 3; " +
                    markerGot + "; " + markerRefusal + "; other " + ReadOr(Path.Combine(other, "other.dll")) + ")",
                    markerGot == "marker other, fresh staged False, attempt kept True" && markerRefusal == "the marker write fails here" &&
                    ReadOr(Path.Combine(other, "other.dll")) == "accepted");

                // (7) A swap that failed for a record whose folders cannot be inspected (a malformed name): no definite outcome.
                string uncertain = PendingModuleUpdates.FailedSwapNotice(modulesRoot, stagingRoot, "bad.", new IOException("the swap failed"));
                ok &= Check(sb, "update-report: a swap notice whose inspection failed says the state could not be confirmed (round 3; " + uncertain + ")",
                    uncertain.Contains("could not check whether the installed copy and the staged update are still in place") &&
                    !uncertain.Contains("It stays staged") && !uncertain.Contains("folder is missing"));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (publication round 3): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// Marathon 1201 round 4, the review's first point: a removal-marker write that fails part-way, AFTER its file is open
        /// and a line is written, leaves the marker as it was. The seam PendingModuleRemovals.PartWayThroughWriteForSelfTest
        /// fails each write with its first line written and flushed, and records which file that was: a new one beside the
        /// marker, never the marker. Three uninstalls each time, so a cut-off list would lose some and keep others, through
        /// the three callers that promise the uninstall still waits: (a) an Unmark, (b) the cancel after an update's
        /// publication, (c) a start's older-line migration and its final rewrite (two writes failing, the start's two
        /// held modules unfinished). The WITNESSes: a write under the readability probe's open handle still replaces the
        /// marker, and the start goes through once the writes do.
        /// </summary>
        private static bool RemovalMarkerWriteIsWhole(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-removal-write");
            bool ok = true;
            var failedOn = new List<string>();
            try
            {
                Func<string, Action<string>> failWritesOf = delegate (string marker)
                {
                    return delegate (string path)
                    {
                        bool beside = string.Equals(Path.GetDirectoryName(path), Path.GetDirectoryName(marker), StringComparison.OrdinalIgnoreCase) &&
                            Path.GetFileName(path).StartsWith(Path.GetFileName(marker) + ".", StringComparison.OrdinalIgnoreCase);
                        failedOn.Add(string.Equals(path, marker, StringComparison.OrdinalIgnoreCase) ? "the marker" : beside ? "beside" : path);
                        throw new IOException("the write fails part-way here");
                    };
                };

                // (a) An Unmark of one of three uninstalls.
                string unmarkMarker = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "unmark")).FullName, "pending-module-removals.txt");
                foreach (string id in new[] { "alpha", "bravo", "charlie" }) PendingModuleRemovals.MarkForRemoval(id, id, unmarkMarker);
                byte[] unmarkBefore = File.ReadAllBytes(unmarkMarker);
                string unmarkRefusal = "(none)";
                failedOn.Clear();
                PendingModuleRemovals.PartWayThroughWriteForSelfTest = failWritesOf(unmarkMarker);
                try { PendingModuleRemovals.Unmark("alpha", unmarkMarker, delegate { }); }
                catch (IOException ex) { unmarkRefusal = ex.Message; }
                finally { PendingModuleRemovals.PartWayThroughWriteForSelfTest = null; }
                string unmarkGot = "refused " + unmarkRefusal + ", failed on " + string.Join(",", failedOn.ToArray()) + ", intact " +
                    SameBytes(unmarkBefore, unmarkMarker) + ", left beside " + LeftBeside(unmarkMarker);
                ok &= Check(sb, "removal-write: an Unmark whose write fails part-way leaves the marker's three uninstalls byte for byte, and nothing beside it (round 4; " +
                    unmarkGot + ")",
                    unmarkGot == "refused the write fails part-way here, failed on beside, intact True, left beside 0");

                // The same Unmark under the readability probe's open handle, as the pane's shared read holds it: replaced whole.
                using (FileStream probe = PendingModuleUpdates.OpenMarkerProbe(unmarkMarker))
                    PendingModuleRemovals.Unmark("alpha", unmarkMarker, delegate { });
                ok &= Check(sb, "removal-write: WITNESS a write while the readability probe's handle is open replaces the marker whole (round 4; marker " +
                    MarkerIdsForSelfTest(unmarkMarker) + ", left beside " + LeftBeside(unmarkMarker) + ")",
                    MarkerIdsForSelfTest(unmarkMarker) == "bravo,charlie" && LeftBeside(unmarkMarker) == 0);

                // (b) The cancel after an update's publication: handed over, the reviewed uninstall still waits, and so do the others.
                string pubRoot = Directory.CreateDirectory(Path.Combine(root, "publication")).FullName;
                string modulesRoot = Path.Combine(pubRoot, "modules"), stagingRoot = Path.Combine(pubRoot, "staging");
                string updates = Path.Combine(pubRoot, "pending-module-updates.txt");
                string removals = Path.Combine(pubRoot, "pending-module-removals.txt");
                string installed = Directory.CreateDirectory(Path.Combine(modulesRoot, "demo")).FullName;
                File.WriteAllText(Path.Combine(installed, "demo.dll"), "old");
                foreach (string id in new[] { "demo", "bravo", "charlie" }) PendingModuleRemovals.MarkForRemoval(id, id, removals);
                string reviewed = PendingModuleRemovals.RevisionOf("demo", removals);
                byte[] removalsBefore = File.ReadAllBytes(removals);
                string attempt = PendingModuleUpdates.PrepareAttemptDirectory("demo", stagingRoot);
                File.WriteAllText(Path.Combine(attempt, "demo.dll"), "new");
                string partial = "(none)";
                failedOn.Clear();
                PendingModuleRemovals.PartWayThroughWriteForSelfTest = failWritesOf(removals);
                try { PendingModuleUpdates.PublishStaged("demo", attempt, reviewed, stagingRoot, updates, removals, null); }
                catch (PendingModuleRemovals.UninstallStillWaitsException ex) { partial = ex.Message; }
                finally { PendingModuleRemovals.PartWayThroughWriteForSelfTest = null; }
                string publicationGot = "staged " + ReadOr(Path.Combine(PendingModuleUpdates.StagedDirectory("demo", stagingRoot), "demo.dll")) +
                    ", failed on " + string.Join(",", failedOn.ToArray()) + ", intact " + SameBytes(removalsBefore, removals) +
                    ", left beside " + LeftBeside(removals);
                ok &= Check(sb, "removal-write: a publication whose cancel fails part-way is partial progress, and the marker keeps its three uninstalls byte for byte (round 4; " +
                    publicationGot + "; " + partial + ")",
                    publicationGot == "staged new, failed on beside, intact True, left beside 0" &&
                    partial.StartsWith("the uninstall waiting for the next start could not be cancelled (the write fails part-way here)", StringComparison.Ordinal));

                // (c) A start whose older line's migration fails part-way, and so does its final rewrite; bravo and charlie are
                // held by another copy of the app, so they stay unfinished and must stay marked.
                var legacy = new RemovalGrantFixture(root, "migration");
                foreach (string id in new[] { "aibrain", "bravo", "charlie" }) InstallRemovalFixture(legacy.Modules, id);
                HostCredentialStore.SetGrant(legacy.Grants, "aibrain", true, null);
                File.WriteAllText(legacy.Marker, "aibrain\taibrain" + Environment.NewLine);
                PendingModuleRemovals.MarkForRemoval("bravo", "bravo", legacy.Marker);
                PendingModuleRemovals.MarkForRemoval("charlie", "charlie", legacy.Marker);
                byte[] legacyBefore = File.ReadAllBytes(legacy.Marker);
                failedOn.Clear();
                using (new FileStream(Path.Combine(legacy.Modules, "bravo", "bravo.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
                using (new FileStream(Path.Combine(legacy.Modules, "charlie", "charlie.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    PendingModuleRemovals.PartWayThroughWriteForSelfTest = failWritesOf(legacy.Marker);
                    try { legacy.Start(); }
                    finally { PendingModuleRemovals.PartWayThroughWriteForSelfTest = null; }
                }
                string legacyGot = "installed " + Directory.Exists(Path.Combine(legacy.Modules, "aibrain")) + "/" +
                    Directory.Exists(Path.Combine(legacy.Modules, "bravo")) + "/" + Directory.Exists(Path.Combine(legacy.Modules, "charlie")) +
                    ", aibrain allowed " + HostCredentialStore.IsGranted(legacy.Grants, "aibrain") + ", failed on " +
                    string.Join(",", failedOn.ToArray()) + ", intact " + SameBytes(legacyBefore, legacy.Marker) + ", left beside " + LeftBeside(legacy.Marker);
                ok &= Check(sb, "removal-write: a start whose older-line migration and final rewrite fail part-way leaves all three uninstalls marked, byte for byte (round 4; " +
                    legacyGot + ")",
                    legacyGot == "installed True/True/True, aibrain allowed True, failed on beside,beside, intact True, left beside 0");
                legacy.Start();
                ok &= Check(sb, "removal-write: WITNESS once the writes go through, the next start gives the older line its operation and removes all three (round 4; installed " +
                    Directory.Exists(Path.Combine(legacy.Modules, "aibrain")) + "/" + Directory.Exists(Path.Combine(legacy.Modules, "bravo")) + "/" +
                    Directory.Exists(Path.Combine(legacy.Modules, "charlie")) + ", marker " + File.Exists(legacy.Marker) + ")",
                    !Directory.Exists(Path.Combine(legacy.Modules, "aibrain")) && !Directory.Exists(Path.Combine(legacy.Modules, "bravo")) &&
                    !Directory.Exists(Path.Combine(legacy.Modules, "charlie")) && !File.Exists(legacy.Marker) &&
                    HostCredentialStore.IsGrantRecordedForSelfTest(legacy.Grants, "aibrain") == false);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (removal write round 4): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                PendingModuleRemovals.PartWayThroughWriteForSelfTest = null;
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>A process that ends between a placement's durable steps, as PlacementKeepsWhatItFinds simulates one (round 6):
        /// thrown from PendingModuleRemovals.PlacementStepForSelfTest, a type no catch of the placement names.</summary>
        private sealed class PlacementStopped : Exception
        {
            internal PlacementStopped(string step) : base("the process stops at " + step) { }
        }

        private sealed class PrivateDaclSnapshot
        {
            internal readonly byte[] Raw;
            internal readonly string Sddl;
            internal readonly ControlFlags Flags;
            internal readonly ControlFlags ComparedFlags;
            internal readonly string OrderedAces;
            internal readonly int AceCount;

            internal PrivateDaclSnapshot(string path)
                : this(FileSystemAclExtensions.GetAccessControl(new DirectoryInfo(path), AccessControlSections.Access)
                    .GetSecurityDescriptorBinaryForm()) { }

            internal PrivateDaclSnapshot(byte[] raw)
            {
                Raw = raw;
                var descriptor = new RawSecurityDescriptor(Raw, 0);
                Sddl = descriptor.GetSddlForm(AccessControlSections.Access);
                Flags = descriptor.ControlFlags;
                ComparedFlags = Flags & ~ControlFlags.DiscretionaryAclAutoInherited;
                RawAcl acl = descriptor.DiscretionaryAcl;
                if (acl == null) return; // A null DACL differs from an empty list of ACEs.
                AceCount = acl.Count;
                // Keep the ACL header (including its revision) and each ACE in the order present in these input bytes.
                var binary = new byte[acl.BinaryLength];
                acl.GetBinaryForm(binary, 0);
                OrderedAces = Convert.ToBase64String(binary);
            }

            internal bool IsRestored(PrivateDaclSnapshot other)
            {
                return ComparedFlags == other.ComparedFlags && OrderedAces == other.OrderedAces;
            }
        }

        private static bool ReadBackPrivateDacls(StringBuilder report, List<string> paths, List<PrivateDaclSnapshot> before)
        {
            bool restored = true;
            for (int i = 0; i < paths.Count; i++)
            {
                var after = new PrivateDaclSnapshot(paths[i]);
                bool same = before[i].IsRestored(after);
                if (!System.Linq.Enumerable.SequenceEqual(before[i].Raw, after.Raw))
                    report.AppendLine("NOTE: private-dacl-readback folder " + i + " (" + Path.GetFileName(paths[i]) +
                        "), restored " + same + ", before flags " + before[i].Flags + ", SDDL " + before[i].Sddl +
                        "; after flags " + after.Flags + ", SDDL " + after.Sddl);
                restored &= same;
            }
            return restored;
        }

        /// <summary>
        /// Marathon 1201 round 8: runs <paramref name="body"/> while this account is denied <paramref name="rights"/> on a folder
        /// the self-test made under its own scratch, inherited by what is in it when <paramref name="inherited"/>, then puts the
        /// folder's DACL back from its saved Access-section SDDL. If the deny cannot be set, the body is skipped and the answer
        /// is "applied False (...)". On normal return and when the body throws, restoration precedes byte comparison of the
        /// folder and <paramref name="alsoCompared"/>: the Access-section DACL as DirectorySecurity reads it, its ACL bytes and
        /// control flags. That managed read can canonicalize ACE order or merge compatible entries. Only SE_DACL_AUTO_INHERITED
        /// is masked because Windows can set it on put-back. A raw change records both SDDLs. A mismatch after a body error is
        /// named in the exception, which retains that error. If restoration or readback itself throws after a body error, the
        /// diagnostic names the stage and retains both exceptions. Only for the self-test's scratch folders.
        /// </summary>
        private static string UnderPrivateDeny(StringBuilder report, string folder, System.Security.AccessControl.FileSystemRights rights, bool inherited,
            Action body, params string[] alsoCompared)
        {
            const System.Security.AccessControl.AccessControlSections access = System.Security.AccessControl.AccessControlSections.Access;
            var info = new DirectoryInfo(folder);
            var compared = new List<string> { folder };
            compared.AddRange(alsoCompared);
            List<PrivateDaclSnapshot> before = compared.ConvertAll(path => new PrivateDaclSnapshot(path));
            try
            {
                System.Security.AccessControl.DirectorySecurity denied = FileSystemAclExtensions.GetAccessControl(info, access);
                using (var user = System.Security.Principal.WindowsIdentity.GetCurrent())
                    denied.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(user.User, rights,
                        inherited ? System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit
                            : System.Security.AccessControl.InheritanceFlags.None,
                        System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Deny));
                FileSystemAclExtensions.SetAccessControl(info, denied);
            }
            catch (Exception ex) { return "applied False (" + ex.GetType().Name + ")"; }
            Action putBack = delegate
            {
                System.Security.AccessControl.DirectorySecurity restore = FileSystemAclExtensions.GetAccessControl(info, access);
                restore.SetSecurityDescriptorSddlForm(before[0].Sddl, access);
                FileSystemAclExtensions.SetAccessControl(info, restore);
            };
            return RunPrivateDenyBody(body, putBack, () => ReadBackPrivateDacls(report, compared, before));
        }

        private static string RunPrivateDenyBody(Action body, Action putBack, Func<bool> readBack)
        {
            try { body(); }
            catch (Exception ex)
            {
                try { putBack(); }
                catch (Exception cleanup) { throw PrivateDenyFailure("restore", ex, cleanup); }
                bool restored;
                try { restored = readBack(); }
                catch (Exception cleanup) { throw PrivateDenyFailure("readback", ex, cleanup); }
                if (!restored)
                    throw new InvalidOperationException("a scratch folder's DACL did not read back as before once the body threw (" +
                        ex.GetType().Name + ": " + ex.Message + ")", ex);
                throw;
            }
            putBack();
            return "applied True, restored " + readBack();
        }

        private static bool CheckPrivateDaclFlags(StringBuilder sb)
        {
            // Feed raw descriptors directly: a DirectorySecurity constructed from SDDL can normalize away an input difference.
            PrivateDaclSnapshot Snapshot(string daclFlags)
            {
                var descriptor = new RawSecurityDescriptor("D:" + daclFlags + "(A;;FA;;;SY)");
                var raw = new byte[descriptor.BinaryLength];
                descriptor.GetBinaryForm(raw, 0);
                return new PrivateDaclSnapshot(raw);
            }

            var plain = Snapshot("");
            var autoInherited = Snapshot("AI");
            var protectedAcl = Snapshot("P");
            var inheritRequired = Snapshot("AR");
            bool inputs = plain.AceCount == 1 && plain.OrderedAces == autoInherited.OrderedAces &&
                plain.OrderedAces == protectedAcl.OrderedAces && plain.OrderedAces == inheritRequired.OrderedAces &&
                (plain.Flags ^ autoInherited.Flags) == ControlFlags.DiscretionaryAclAutoInherited &&
                (plain.Flags ^ protectedAcl.Flags) == ControlFlags.DiscretionaryAclProtected &&
                (plain.Flags ^ inheritRequired.Flags) == ControlFlags.DiscretionaryAclAutoInheritRequired;
            bool aiEqual = plain.IsRestored(autoInherited) && autoInherited.IsRestored(plain);
            bool protectedDifferent = !plain.IsRestored(protectedAcl) && !protectedAcl.IsRestored(plain);
            bool requiredDifferent = !plain.IsRestored(inheritRequired) && !inheritRequired.IsRestored(plain);
            sb.AppendLine("NOTE: private-dacl-readback synthetic descriptors (base64): plain " + Convert.ToBase64String(plain.Raw) +
                ", AI " + Convert.ToBase64String(autoInherited.Raw) + ", P " + Convert.ToBase64String(protectedAcl.Raw) +
                ", AR " + Convert.ToBase64String(inheritRequired.Raw) + "; expected ACE and flag differences " + inputs +
                ", AI equal " + aiEqual + ", P different " + protectedDifferent + ", AR different " + requiredDifferent);
            return Check(sb, "private-dacl-readback: only the auto-inherited flag is ignored in otherwise identical descriptors",
                inputs && aiEqual && protectedDifferent && requiredDifferent);
        }

        private static bool CheckPrivateDaclReadback(StringBuilder sb, string root)
        {
            const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
            var witnessParent = new DirectoryInfo(Path.Combine(root, "dacl-witness-parent"));
            if (witnessParent.Exists) throw new IOException("The private DACL witness parent already exists.");
            var parentAccess = new DirectorySecurity();
            using (var account = WindowsIdentity.GetCurrent())
            {
                parentAccess.SetAccessRuleProtection(true, false);
                parentAccess.AddAccessRule(new FileSystemAccessRule(account.User, FileSystemRights.FullControl, inherit,
                    PropagationFlags.None, AccessControlType.Allow));
                FileSystemAclExtensions.Create(witnessParent, parentAccess);
                DirectorySecurity actual = FileSystemAclExtensions.GetAccessControl(witnessParent, AccessControlSections.Access);
                var explicitRules = actual.GetAccessRules(true, false, typeof(SecurityIdentifier));
                var rule = explicitRules.Count == 1 ? explicitRules[0] as FileSystemAccessRule : null;
                bool setup = actual.AreAccessRulesProtected && rule != null && !rule.IsInherited &&
                    rule.IdentityReference.Equals(account.User) && rule.AccessControlType == AccessControlType.Allow &&
                    rule.FileSystemRights == FileSystemRights.FullControl && rule.InheritanceFlags == inherit &&
                    rule.PropagationFlags == PropagationFlags.None;
                bool ok = Check(sb, "private-dacl-readback: the witness parent has its protected explicit access rule", setup);
                string marker = witnessParent.CreateSubdirectory("witness-marker").FullName;
                var before = new PrivateDaclSnapshot(marker);
                string outcome = UnderPrivateDeny(sb, marker, FileSystemRights.ListDirectory, false, delegate { });
                var after = new PrivateDaclSnapshot(marker);
                bool rawChanged = !System.Linq.Enumerable.SequenceEqual(before.Raw, after.Raw);
                if (!setup || !rawChanged || outcome.StartsWith("applied False", StringComparison.Ordinal))
                    sb.AppendLine("NOTE: DEGRADED: private-dacl-readback witness: witness-marker, protected parent " + setup +
                        ", raw bytes changed " + rawChanged + ", " + outcome);
                else
                    ok &= Check(sb, "private-dacl-readback: WITNESS a changed raw DACL with the same access entries is restored",
                        outcome == "applied True, restored True" && before.OrderedAces == after.OrderedAces &&
                        (before.Flags & ControlFlags.DiscretionaryAclAutoInherited) == 0 &&
                        (before.Flags ^ after.Flags) == ControlFlags.DiscretionaryAclAutoInherited);

                // Leave one harmless extra ACE on a separately compared private folder. Null SID is never a logon identity.
                var extra = witnessParent.CreateSubdirectory("extra-ace");
                var extraBefore = new PrivateDaclSnapshot(extra.FullName);
                int noteStart = sb.Length;
                bool extraWriteAttempted = false;
                try
                {
                    string negative = UnderPrivateDeny(sb, marker, FileSystemRights.ListDirectory, false, delegate
                    {
                        DirectorySecurity change = FileSystemAclExtensions.GetAccessControl(extra, AccessControlSections.Access);
                        change.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.NullSid, null),
                            FileSystemRights.ReadExtendedAttributes, AccessControlType.Deny));
                        extraWriteAttempted = true;
                        FileSystemAclExtensions.SetAccessControl(extra, change);
                    }, extra.FullName);
                    if (negative.StartsWith("applied False", StringComparison.Ordinal))
                    {
                        sb.AppendLine("NOTE: DEGRADED: private-dacl-readback extra-ace: " + negative +
                            "; the extra-entry control was not exercised");
                        return ok;
                    }
                    var extraAfter = new PrivateDaclSnapshot(extra.FullName);
                    string notes = sb.ToString(noteStart, sb.Length - noteStart);
                    const string leafNote = "NOTE: private-dacl-readback folder 1 (extra-ace), restored ";
                    string[] leafLines = Array.FindAll(notes.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries),
                        line => line.StartsWith(leafNote, StringComparison.Ordinal));
                    string detail = ", before flags " + extraBefore.Flags + ", SDDL " + extraBefore.Sddl +
                        "; after flags " + extraAfter.Flags + ", SDDL " + extraAfter.Sddl;
                    bool rendered = leafLines.Length == 1 && leafLines[0].EndsWith(detail, StringComparison.Ordinal);
                    bool leafRefused = rendered && leafLines[0] == leafNote + "False" + detail;
                    sb.AppendLine("NOTE: private-dacl-readback extra-ace control: before " + extraBefore.AceCount +
                        " entries, after " + extraAfter.AceCount + ", both SDDLs rendered " + rendered +
                        ", extra-ace reported unrestored " + leafRefused);
                    ok &= Check(sb, "private-dacl-readback: an extra access entry on a compared folder is not restored",
                        extraAfter.AceCount == extraBefore.AceCount + 1 && leafRefused && negative == "applied True, restored False");
                }
                finally
                {
                    if (extraWriteAttempted)
                    {
                        DirectorySecurity restore = FileSystemAclExtensions.GetAccessControl(extra, AccessControlSections.Access);
                        restore.SetSecurityDescriptorSddlForm(extraBefore.Sddl, AccessControlSections.Access);
                        FileSystemAclExtensions.SetAccessControl(extra, restore);
                    }
                }
                return ok;
            }
        }

        private static AggregateException PrivateDenyFailure(string stage, Exception body, Exception cleanup)
        {
            return new AggregateException("private deny callback threw " + body.GetType().Name + ": " + body.Message +
                "; " + stage + " threw " + cleanup.GetType().Name + ": " + cleanup.Message, body, cleanup);
        }

        private static string PlacementException(Exception ex)
        {
            return "EXC (placement round 5): " + ex.GetType().Name + ": " + ex.Message;
        }

        // Both dispatches go through the same directory creation and placement fixture.
        private static bool RunPlacementChecks(StringBuilder report, string root)
        {
            bool ok;
            try
            {
                Directory.CreateDirectory(root);
                ok = PlacementKeepsWhatItFinds(report, root);
            }
            catch (Exception ex)
            {
                ok = false;
                report.AppendLine(PlacementException(ex));
            }
            ok &= CheckPrivateDenyDiagnostics(report);
            return ok;
        }

        private static bool CheckPlacementDispatch(StringBuilder sb, string scratch)
        {
            int start = sb.Length;
            bool ok = RunPlacementChecks(sb, Path.Combine(scratch, "placement"));
            string[] Lines(string report) => report.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
            string[] normal = Lines(sb.ToString(start, sb.Length - start));

            // A file occupies the directory the second placement asks to create. Keep its expected failure
            // in a private report, so it cannot turn the normal run red or duplicate its diagnostic lines.
            string occupied = Path.Combine(scratch, "occupied-placement-root");
            File.WriteAllText(occupied, "occupied");
            var blocked = new StringBuilder();
            string originalError = null;
            try { Directory.CreateDirectory(occupied); }
            catch (IOException ex) { originalError = ex.GetType().Name + ": " + ex.Message; }
            bool blockedOk = RunPlacementChecks(blocked, occupied);
            string[] failed = Lines(blocked.ToString());
            bool originalRetained = originalError != null &&
                Array.IndexOf(failed, "EXC (placement round 5): " + originalError) >= 0;

            // The diagnostic checks own their PASS or FAIL. This assertion owns dispatch and counts each label.
            var wrongCounts = new List<string>();
            foreach (string name in new[]
            {
                "callback and restore errors are retained", "callback and readback errors are retained",
                "a successful callback restores and checks the bytes",
                "a callback error retains its cause with equal readback bytes",
                "a callback error retains its cause with changed readback bytes"
            })
            {
                string label = "private-deny-diagnostic: " + name;
                bool IsResult(string line) => line == "PASS: " + label || line == "FAIL: " + label;
                int normalCount = Array.FindAll(normal, IsResult).Length;
                int failedCount = Array.FindAll(failed, IsResult).Length;
                if (normalCount != 1 || failedCount != 1) wrongCounts.Add(name + " " + normalCount + "/" + failedCount);
            }
            ok &= Check(sb, "placement-dispatch: healthy and failed placement setup each run the five private diagnostics once" +
                " (setup returned " + blockedOk + ", original failure retained " + originalRetained +
                ", incorrect normal/failed counts: " + string.Join(", ", wrongCounts) + ")",
                !blockedOk && originalRetained && wrongCounts.Count == 0);
            return ok;
        }

        private static bool CheckPrivateDenyDiagnostics(StringBuilder sb)
        {
            bool ok = true;
            foreach (string stage in new[] { "restore", "readback" })
            {
                var bodyError = new FormatException("synthetic callback");
                var cleanupError = new IOException("synthetic " + stage);
                int restores = 0, reads = 0;
                Exception caught = null;
                try
                {
                    RunPrivateDenyBody(() => { throw bodyError; },
                        () => { restores++; if (stage == "restore") throw cleanupError; },
                        () => { reads++; throw cleanupError; });
                }
                catch (Exception ex) { caught = ex; }
                var aggregate = caught as AggregateException;
                string diagnostic = caught == null ? "no exception" : PlacementException(caught);
                sb.AppendLine("NOTE: synthetic " + stage + " diagnostic: " + diagnostic);
                ok &= Check(sb, "private-deny-diagnostic: callback and " + stage + " errors are retained",
                    restores == 1 && reads == (stage == "restore" ? 0 : 1) &&
                    aggregate != null && aggregate.InnerExceptions.Count == 2 &&
                    ReferenceEquals(aggregate.InnerExceptions[0], bodyError) && ReferenceEquals(aggregate.InnerExceptions[1], cleanupError) &&
                    diagnostic.StartsWith("EXC (placement round 5): AggregateException: ", StringComparison.Ordinal) &&
                    diagnostic.Contains("callback threw FormatException: synthetic callback") &&
                    diagnostic.Contains(stage + " threw IOException: synthetic " + stage));
            }
            var calls = new List<string>();
            string normal = RunPrivateDenyBody(() => calls.Add("body"), () => calls.Add("restore"),
                () => { calls.Add("read"); return true; });
            ok &= Check(sb, "private-deny-diagnostic: a successful callback restores and checks the bytes",
                normal == "applied True, restored True" && string.Join(",", calls) == "body,restore,read");
            foreach (bool same in new[] { true, false })
            {
                var original = new FormatException("synthetic callback");
                string originalStack = null;
                calls.Clear();
                Exception caught = null;
                try
                {
                    RunPrivateDenyBody(delegate
                    {
                        calls.Add("body");
                        try { throw original; }
                        catch (FormatException ex) { originalStack = ex.StackTrace; throw; }
                    }, () => calls.Add("restore"), () => { calls.Add("read"); return same; });
                }
                catch (Exception ex) { caught = ex; }
                bool expected = same
                    ? ReferenceEquals(caught, original) && !string.IsNullOrEmpty(originalStack) && original.StackTrace.Contains(originalStack)
                    : caught is InvalidOperationException && ReferenceEquals(caught.InnerException, original) &&
                        PlacementException(caught).Contains("DACL did not read back as before once the body threw");
                ok &= Check(sb, "private-deny-diagnostic: a callback error retains its cause with " +
                    (same ? "equal" : "changed") + " readback bytes", expected && string.Join(",", calls) == "body,restore,read");
            }
            return ok;
        }

        // What each placement-unlisted case reads when its deny applied and everything went as designed (round 8's strings).
        private const string UnlistedNoneExpected = "applied True, restored True; start N left alpha,beta, said True, alpha True marked True, beta True marked True, " +
            "demo installed False, marked False, receipt False, data False, intent False, demo.dll missing; start N+1 left , alpha False marked False, " +
            "beta False marked False, demo installed False, marked False, receipt False, data False, intent False, demo.dll missing";
        private const string UnlistedOneExpected = "applied True, restored True; start N left alpha,beta, said True, alpha True marked True, beta True marked True, " +
            "demo installed True, marked False, receipt True, data True, intent True, demo.dll new; start N+1 left , alpha False marked False, " +
            "beta False marked False, demo installed True, marked False, receipt False, data True, intent False, demo.dll new";

        /// <summary>
        /// Marathon 1201 round 9, Codex C's LOW on a39e2fcd: grades the two placement-unlisted cases (a marker folder a start
        /// cannot list, with no placement record and with one) each on its own. A case whose private deny could not be applied
        /// ("applied False ...") gets its own DEGRADED note naming it; a case whose deny applied is checked against its expected
        /// string, whatever the other did. Round 8 noted both as degraded when either deny failed, so the other's result went
        /// unchecked even when it showed a DACL not read back or a wrong state.
        /// </summary>
        private static bool GradeUnlisted(StringBuilder sb, string noneGot, string unlistedStop, string oneGot)
        {
            bool noneOut = noneGot.StartsWith("applied False", StringComparison.Ordinal);
            bool oneOut = oneGot.StartsWith("applied False", StringComparison.Ordinal);
            bool ok = true;
            if (noneOut)
                sb.AppendLine("NOTE: DEGRADED: placement-unlisted, no record: this account could not be denied a scratch marker folder's listing (" +
                    noneGot + "), so that case was NOT exercised; the case with one record is graded on its own");
            else
                ok &= Check(sb, "placement-unlisted: with no placement record, a start that cannot list the marker's folder keeps both uninstalls marked and says the records could not be looked for, and the next start finishes them (round 8, graded alone since round 9; " +
                    noneGot + ")", noneGot == UnlistedNoneExpected);
            if (oneOut)
                sb.AppendLine("NOTE: DEGRADED: placement-unlisted, one record: this account could not be denied a scratch marker folder's listing (" +
                    oneGot + "), so that case was NOT exercised; the case with no record is graded on its own");
            else
                ok &= Check(sb, "placement-unlisted: a start that cannot list the marker's folder keeps every uninstall marked and says the records could not be looked for, and the next start finishes them and settles the record a finished replacement left (round 8, graded alone since round 9; " +
                    unlistedStop + ", " + oneGot + ")", unlistedStop == "the process stops at placed" && oneGot == UnlistedOneExpected);
            return ok;
        }

        /// <summary>
        /// Marathon 1201 round 5, the review's first and second points, at the host: a new module's placement
        /// (PendingModuleRemovals.InstallUnlessRemovedSince), with a move standing for the pane's. (1) A reinstall whose install
        /// folder a later uninstall removed AND finished, so its line went with it, puts nothing back; an Install over the same
        /// state places the module (the WITNESS: only a reinstall needs something to replace). (2) A real uninstall whose
        /// folder went while its data cleanup waits, its receipt bound to the removed folder's identity: a placement whose
        /// cancel fails places nothing, and the next start finishes that uninstall; a move that fails after the cancel puts the
        /// line back, and the next start finishes it too, and one that cannot put it back says both causes (and, since round 6,
        /// that the next start puts it back, which it does); a reinstall that goes through leaves no line and no receipt, and
        /// the next start leaves the new folder alone (the WITNESS). (3) Round 6, the review's first point: a placement whose
        /// process stops after the cancel and before the move, or after the move and before the receipt goes, through
        /// PendingModuleRemovals.PlacementStepForSelfTest; a real ProcessPending as the next start puts the uninstall back and
        /// finishes it in the first case, and keeps the module and clears the receipt in the second, with an unrelated line,
        /// another copy's install and a later confirmation of the same uninstall each kept to. (4) Round 7, the review's first
        /// point: an intent a start cannot delete (held open for reading through start N, released before N+1), with the folder
        /// absent and its lines put back, and with the module placed and a later uninstall of it; the folder's lines wait at N
        /// while an unrelated uninstall finishes, and run at N+1. (5) Its second point: the same uninstall confirmed again while
        /// the intent cannot be read is refused with every file as it was; the readable control keeps the receipt and finishes.
        /// (6) Round 8, the review's point: a placed module's folder a start cannot look at (a private deny on a scratch modules
        /// folder) is not taken for one never moved in. (7) The coverage it asked for: a marker folder a start cannot list, with
        /// no placement record and with one, keeps every uninstall marked with the right reason. Both deny cases restore the
        /// scratch folder's DACL and compare it as DirectorySecurity reads it, masking only the auto-inherited control flag.
        /// </summary>
        private static bool PlacementKeepsWhatItFinds(StringBuilder sb, string root)
        {
            bool ok = true;
            try
            {
                ok &= CheckPrivateDaclFlags(sb);
                ok &= CheckPrivateDaclReadback(sb, root);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (private DACL readback controls): " + ex.GetType().Name + ": " + ex.Message);
            }
            try
            {
                // A start's removals, without a grants record.
                Func<RemovalGrantFixture, IReadOnlyList<string>> start = delegate (RemovalGrantFixture f)
                {
                    return PendingModuleRemovals.ProcessPending(f.Modules, f.Marker, f.Data, f.Staging, null);
                };
                // A downloaded copy of demo, unpacked into an attempt folder of its own as the pane's is.
                Func<RemovalGrantFixture, string> download = delegate (RemovalGrantFixture f)
                {
                    string attempt = PendingModuleUpdates.PrepareAttemptDirectory("demo", f.Staging);
                    File.WriteAllText(Path.Combine(attempt, "demo.dll"), "new");
                    return attempt;
                };

                // (1) The reinstall's press saw demo installed and no uninstall waiting. Another copy of the app confirms one, and
                // a start removes demo and finishes: the folder, the line and the receipt go together.
                var finished = new RemovalGrantFixture(root, "finished");
                InstallRemovalFixture(finished.Modules, "demo");
                string pressed = PendingModuleRemovals.RevisionOf("demo", finished.Marker);
                PendingModuleRemovals.MarkForRemoval("demo", "demo", finished.Marker);
                IReadOnlyList<string> finishedLeft = start(finished);
                string finishedAttempt = download(finished);
                string finishedDemo = Path.Combine(finished.Modules, "demo");
                bool moved = false;
                string finishedOutcome = "placed";
                try
                {
                    PendingModuleRemovals.InstallUnlessRemovedSince("demo", pressed, true, finished.Marker,
                        delegate { Directory.Move(finishedAttempt, finishedDemo); moved = true; });
                }
                catch (PendingModuleRemovals.NothingToReinstallException) { finishedOutcome = "refused"; }
                string finishedGot = finishedOutcome + ", reviewed " + (pressed ?? "none") + ", finished " +
                    (finishedLeft.Count == 0 && !File.Exists(finished.Marker) && !File.Exists(ModuleRemovalTarget.ReceiptPath(finished.Marker, "demo"))) +
                    ", moved " + moved + ", installed " + Directory.Exists(finishedDemo);
                ok &= Check(sb, "placement-finished: a reinstall whose folder a later uninstall removed and finished puts nothing back (round 5; " +
                    finishedGot + ")",
                    finishedGot == "refused, reviewed none, finished True, moved False, installed False");
                // An Install's press saw no installed copy, so the same state places the module.
                if (!moved)
                    PendingModuleRemovals.InstallUnlessRemovedSince("demo", pressed, false, finished.Marker,
                        delegate { Directory.Move(finishedAttempt, finishedDemo); moved = true; });
                ok &= Check(sb, "placement-finished: WITNESS an Install over the same state places the module (round 5; moved " + moved + ")",
                    moved && ReadOr(Path.Combine(finishedDemo, "demo.dll")) == "new" && !File.Exists(finished.Marker));

                // (2) A real uninstall whose folder went while its data cleanup waits: the data folder's file is held through the
                // start, so the line stays, and so does its receipt, bound to the removed folder's identity (ModuleRemovalTarget).
                Func<string, RemovalGrantFixture> receipted = delegate (string name)
                {
                    var f = new RemovalGrantFixture(root, name);
                    InstallRemovalFixture(f.Modules, "demo");
                    string settings = Path.Combine(Directory.CreateDirectory(Path.Combine(f.Data, "demo")).FullName, "settings");
                    File.WriteAllText(settings, "the module's settings");
                    PendingModuleRemovals.MarkForRemoval("demo", "demo", f.Marker);
                    using (new FileStream(settings, FileMode.Open, FileAccess.Read, FileShare.None)) start(f);
                    return f;
                };
                Func<RemovalGrantFixture, string> state = delegate (RemovalGrantFixture f)
                {
                    return "installed " + Directory.Exists(Path.Combine(f.Modules, "demo")) + ", marked " +
                        PendingModuleRemovals.IsMarked("demo", f.Marker) + ", receipt " +
                        File.Exists(ModuleRemovalTarget.ReceiptPath(f.Marker, "demo")) + ", data " + Directory.Exists(Path.Combine(f.Data, "demo"));
                };
                // Whether a placement's intent (round 6) is left beside the marker.
                Func<RemovalGrantFixture, bool> intended = delegate (RemovalGrantFixture f)
                {
                    return File.Exists(ModuleRemovalTarget.PlacementPath(Path.GetFullPath(f.Marker), "demo"));
                };

                // Every scenario below starts from that state, in a fixture of its own. A start that leaves anything else (a
                // mutant that loses the line, the receipt or the identity) fails this one check, and the scenarios, which read
                // the marker they expect to find, are not run.
                const string receiptedState = "installed False, marked True, receipt True, data True";
                var cancelFails = receipted("cancel-fails");
                var moveFails = receipted("move-fails");
                var lost = receipted("move-and-restore-fail");
                var placed = receipted("placed");
                // Round 6's stops (the review's first point), each from the same state in a fixture of its own.
                var stoppedBeforeMove = receipted("stopped-before-move");
                var stoppedConfirmedAgain = receipted("stopped-confirmed-again");
                var stoppedAfterMove = receipted("stopped-after-move");
                var stoppedThenInstalled = receipted("stopped-then-installed");
                var stoppedThenUninstalled = receipted("stopped-then-uninstalled");
                // Round 7's (the review's two points): an intent a start cannot clear, and one a confirmation cannot read.
                var heldBeforeMove = receipted("held-before-move");
                var heldAfterMove = receipted("held-after-move");
                var heldUnreadable = receipted("held-unreadable");
                var readableAgain = receipted("readable-again");
                // Round 8's: a placed module's folder a start cannot look at, and a marker folder a start cannot list.
                var probeDenied = receipted("probe-denied");
                var unlistedOne = receipted("unlisted-one");
                var fixtures = new[] { cancelFails, moveFails, lost, placed, stoppedBeforeMove, stoppedConfirmedAgain, stoppedAfterMove,
                    stoppedThenInstalled, stoppedThenUninstalled, heldBeforeMove, heldAfterMove, heldUnreadable, readableAgain,
                    probeDenied, unlistedOne };
                string setUp = string.Join("; ", Array.ConvertAll(fixtures, f => state(f)));
                bool receiptedAll = Array.TrueForAll(fixtures, f => state(f) == receiptedState);
                ok &= Check(sb, "placement-receipt: SETUP a real uninstall whose data cleanup waits leaves its line and its receipt (round 5; " +
                    setUp + ")", receiptedAll);
                if (!receiptedAll) return ok;

                // (2a) The cancel cannot be written: the marker is held for reading only, so the placement reads it and its
                // cancel (the folder's line is the only one, so a delete) fails.
                string beforeCancel = state(cancelFails);
                string cancelReviewed = PendingModuleRemovals.RevisionOf("demo", cancelFails.Marker);
                byte[] cancelBefore = File.ReadAllBytes(cancelFails.Marker);
                string cancelAttempt = download(cancelFails);
                bool cancelMoved = false;
                string cancelOutcome = "placed";
                using (new FileStream(cancelFails.Marker, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    try
                    {
                        PendingModuleRemovals.InstallUnlessRemovedSince("demo", cancelReviewed, false, cancelFails.Marker,
                            delegate { Directory.Move(cancelAttempt, Path.Combine(cancelFails.Modules, "demo")); cancelMoved = true; });
                    }
                    catch (PendingModuleRemovals.UninstallNotCancelledException ex) { cancelOutcome = "refused: " + ex.Message; }
                }
                string cancelGot = "moved " + cancelMoved + ", " + state(cancelFails) + ", intact " + SameBytes(cancelBefore, cancelFails.Marker);
                IReadOnlyList<string> cancelLeft = start(cancelFails);
                string cancelNext = "left " + cancelLeft.Count + ", " + state(cancelFails);
                ok &= Check(sb, "placement-receipt: a placement whose cancel fails places nothing, and the next start finishes the uninstall it found (round 5; before " +
                    beforeCancel + "; " + cancelGot + "; " + cancelOutcome + "; next start " + cancelNext + ")",
                    beforeCancel == "installed False, marked True, receipt True, data True" &&
                    cancelGot == "moved False, installed False, marked True, receipt True, data True, intact True" &&
                    cancelOutcome.StartsWith("refused: the uninstall waiting for the next start could not be cancelled (", StringComparison.Ordinal) &&
                    cancelNext == "left 0, installed False, marked False, receipt False, data False");

                // (2b) The move fails after the cancel: the line goes back, byte for byte, and the next start finishes the uninstall.
                string moveReviewed = PendingModuleRemovals.RevisionOf("demo", moveFails.Marker);
                byte[] moveBefore = File.ReadAllBytes(moveFails.Marker);
                string moveOutcome = "placed";
                try
                {
                    PendingModuleRemovals.InstallUnlessRemovedSince("demo", moveReviewed, false, moveFails.Marker,
                        delegate { throw new IOException("the move fails here"); });
                }
                catch (IOException ex) { moveOutcome = ex.GetType().Name + ": " + ex.Message; }
                string moveGot = state(moveFails) + ", intact " + SameBytes(moveBefore, moveFails.Marker);
                IReadOnlyList<string> moveLeft = start(moveFails);
                string moveNext = "left " + moveLeft.Count + ", " + state(moveFails);
                // ...and one whose write-back fails part-way too (round 4's seam): the cancel stands, and both causes are said.
                string lostReviewed = PendingModuleRemovals.RevisionOf("demo", lost.Marker);
                string lostOutcome = "placed";
                PendingModuleRemovals.PartWayThroughWriteForSelfTest = delegate { throw new IOException("the write fails part-way here"); };
                try
                {
                    PendingModuleRemovals.InstallUnlessRemovedSince("demo", lostReviewed, false, lost.Marker,
                        delegate { throw new IOException("the move fails here"); });
                }
                catch (PendingModuleRemovals.UninstallNotRestoredException ex) { lostOutcome = ex.Message; }
                catch (IOException ex) { lostOutcome = ex.GetType().Name + ": " + ex.Message; }
                finally { PendingModuleRemovals.PartWayThroughWriteForSelfTest = null; }
                // Round 6: the placement's intent stays when its write-back fails, and the next start puts the uninstall back
                // and finishes it, as the words now say.
                string lostGot = state(lost) + ", intent " + intended(lost);
                IReadOnlyList<string> lostLeft = start(lost);
                string lostNext = "left " + lostLeft.Count + ", " + state(lost) + ", intent " + intended(lost);
                ok &= Check(sb, "placement-receipt: a move that fails after the cancel puts the uninstall back, and the next start finishes it; one that cannot be put back says so (round 5; " +
                    moveGot + "; " + moveOutcome + "; next start " + moveNext + "; " + lostGot + "; " + lostOutcome + "; round 6, next start " + lostNext + ")",
                    moveOutcome == "IOException: the move fails here" &&
                    moveGot == "installed False, marked True, receipt True, data True, intact True" &&
                    moveNext == "left 0, installed False, marked False, receipt False, data False" &&
                    lostGot == "installed False, marked False, receipt True, data True, intent True" &&
                    lostOutcome == "the move fails here The uninstall that was waiting for it had been cancelled first and could not be put back " +
                        "now (the write fails part-way here); the next start puts it back, and it runs then." &&
                    lostNext == "left 0, installed False, marked False, receipt False, data False, intent False");

                // (2c) A reinstall whose reviewed uninstall still waits goes through: no line, no receipt, and the next start
                // neither refuses the new folder as a different installation nor skips it.
                string placedReviewed = PendingModuleRemovals.RevisionOf("demo", placed.Marker);
                string placedAttempt = download(placed);
                PendingModuleRemovals.InstallUnlessRemovedSince("demo", placedReviewed, true, placed.Marker,
                    delegate { Directory.Move(placedAttempt, Path.Combine(placed.Modules, "demo")); });
                string placedGot = state(placed);
                IReadOnlyList<string> placedLeft = start(placed);
                string placedFile = ReadOr(Path.Combine(placed.Modules, "demo", "demo.dll"));
                ok &= Check(sb, "placement-receipt: WITNESS a reinstall that goes through leaves no line and no receipt, and the next start leaves the new folder alone (round 5; " +
                    placedGot + "; next start left " + placedLeft.Count + ", demo.dll " + placedFile + ")",
                    placedGot == "installed True, marked False, receipt False, data True" && placedLeft.Count == 0 && placedFile == "new");

                // (3) ROUND 6, THE REVIEW'S FIRST POINT: a placement whose process stops between its durable steps. The stop is a
                // throw from PlacementStepForSelfTest that no catch of the placement sees, as none runs when a process ends, and
                // the next start is a real ProcessPending. What the user is left with must be the uninstall still to run or the
                // new module in place, never neither.
                Func<RemovalGrantFixture, string, string> stopAt = delegate (RemovalGrantFixture f, string step)
                {
                    string reviewed = PendingModuleRemovals.RevisionOf("demo", f.Marker);
                    string attempt = download(f);
                    PendingModuleRemovals.PlacementStepForSelfTest = delegate (string reached)
                    {
                        if (reached == step) throw new PlacementStopped(reached);
                    };
                    try
                    {
                        PendingModuleRemovals.InstallUnlessRemovedSince("demo", reviewed, true, f.Marker,
                            delegate { Directory.Move(attempt, Path.Combine(f.Modules, "demo")); });
                        return "not stopped";
                    }
                    catch (PlacementStopped ex) { return ex.Message; }
                    finally { PendingModuleRemovals.PlacementStepForSelfTest = null; }
                };
                Func<RemovalGrantFixture, string> left = delegate (RemovalGrantFixture f)
                {
                    return state(f) + ", intent " + intended(f);
                };
                Func<RemovalGrantFixture, string> settled = delegate (RemovalGrantFixture f)
                {
                    IReadOnlyList<string> unfinished = start(f);
                    return "left " + unfinished.Count + ", " + left(f);
                };

                // (3a) Stopped after the cancel, before the move: the next start puts the uninstall back and finishes it, and an
                // unrelated uninstall marked beside it runs too. The same uninstall confirmed again before that start (another
                // copy of the app) stands in for the cancelled lines, keeps the receipt, and finishes as well.
                InstallRemovalFixture(stoppedBeforeMove.Modules, "other");
                PendingModuleRemovals.MarkForRemoval("other", "other", stoppedBeforeMove.Marker);
                string beforeMoveStop = stopAt(stoppedBeforeMove, "cancelled");
                string beforeMoveLeft = left(stoppedBeforeMove);
                string beforeMoveNext = settled(stoppedBeforeMove) + ", other " + Directory.Exists(Path.Combine(stoppedBeforeMove.Modules, "other"));
                string againStop = stopAt(stoppedConfirmedAgain, "cancelled");
                PendingModuleRemovals.MarkForRemoval("demo", "demo", stoppedConfirmedAgain.Marker);
                string againLeft = left(stoppedConfirmedAgain);
                string againNext = settled(stoppedConfirmedAgain);
                ok &= Check(sb, "placement-stop: a start after a placement that stopped between its cancel and its move puts the uninstall back and finishes it (round 6; " +
                    beforeMoveStop + ": " + beforeMoveLeft + "; next start " + beforeMoveNext + "; confirmed again, " + againStop + ": " +
                    againLeft + "; next start " + againNext + ")",
                    beforeMoveStop == "the process stops at cancelled" &&
                    beforeMoveLeft == "installed False, marked False, receipt True, data True, intent True" &&
                    beforeMoveNext == "left 0, installed False, marked False, receipt False, data False, intent False, other False" &&
                    againStop == "the process stops at cancelled" &&
                    againLeft == "installed False, marked True, receipt True, data True, intent True" &&
                    againNext == "left 0, installed False, marked False, receipt False, data False, intent False");

                // (3b) Stopped once the module was in place, before the receipt went: the next start keeps the module and clears
                // the receipt, which names the folder the uninstall removed. A module another copy of the app installs after a
                // stop at the cancel is kept the same way, and an uninstall of the new module confirmed after a stop removes it
                // at that start instead of being refused as a different installation.
                string afterMoveStop = stopAt(stoppedAfterMove, "placed");
                string afterMoveLeft = left(stoppedAfterMove);
                string afterMoveNext = settled(stoppedAfterMove) + ", demo.dll " + ReadOr(Path.Combine(stoppedAfterMove.Modules, "demo", "demo.dll"));
                string installedStop = stopAt(stoppedThenInstalled, "cancelled");
                string siblingAttempt = download(stoppedThenInstalled);
                File.WriteAllText(Path.Combine(siblingAttempt, "demo.dll"), "sibling");
                PendingModuleRemovals.InstallUnlessRemovedSince("demo", PendingModuleRemovals.RevisionOf("demo", stoppedThenInstalled.Marker), false,
                    stoppedThenInstalled.Marker, delegate { Directory.Move(siblingAttempt, Path.Combine(stoppedThenInstalled.Modules, "demo")); });
                string installedLeft = left(stoppedThenInstalled);
                string installedNext = settled(stoppedThenInstalled) + ", demo.dll " + ReadOr(Path.Combine(stoppedThenInstalled.Modules, "demo", "demo.dll"));
                string uninstalledStop = stopAt(stoppedThenUninstalled, "placed");
                PendingModuleRemovals.MarkForRemoval("demo", "demo", stoppedThenUninstalled.Marker);
                string uninstalledLeft = left(stoppedThenUninstalled);
                string uninstalledNext = settled(stoppedThenUninstalled);
                ok &= Check(sb, "placement-stop: a start after a placement that stopped once the module was in place keeps the module and clears the old receipt (round 6; " +
                    afterMoveStop + ": " + afterMoveLeft + "; next start " + afterMoveNext + "; installed by another copy, " + installedStop + ": " +
                    installedLeft + "; next start " + installedNext + "; uninstalled since, " + uninstalledStop + ": " + uninstalledLeft +
                    "; next start " + uninstalledNext + ")",
                    afterMoveStop == "the process stops at placed" &&
                    afterMoveLeft == "installed True, marked False, receipt True, data True, intent True" &&
                    afterMoveNext == "left 0, installed True, marked False, receipt False, data True, intent False, demo.dll new" &&
                    installedStop == "the process stops at cancelled" &&
                    installedLeft == "installed True, marked False, receipt True, data True, intent True" &&
                    installedNext == "left 0, installed True, marked False, receipt False, data True, intent False, demo.dll sibling" &&
                    uninstalledStop == "the process stops at placed" &&
                    uninstalledLeft == "installed True, marked True, receipt True, data True, intent True" &&
                    uninstalledNext == "left 0, installed False, marked False, receipt False, data False, intent False");

                // (4) ROUND 7, THE REVIEW'S FIRST POINT: an intent a start cannot clear. It is held open for reading only through
                // start N, so that start reads and settles it but cannot delete it, and released before start N+1. Its folder's
                // lines must wait at N (still marked, the receipt kept, the folder reported unfinished) while an unrelated
                // uninstall finishes, and run at N+1; never finish at N and come back at N+1 over no folder and no receipt.
                Func<RemovalGrantFixture, FileShare, FileStream> holdIntent = delegate (RemovalGrantFixture f, FileShare share)
                {
                    string path = ModuleRemovalTarget.PlacementPath(Path.GetFullPath(f.Marker), "demo");
                    try { return new FileStream(path, FileMode.Open, FileAccess.Read, share); }
                    catch (FileNotFoundException) { return null; }   // no intent to hold: the state recorded says so
                };
                Func<RemovalGrantFixture, string> startHeld = delegate (RemovalGrantFixture f)
                {
                    using (FileStream hold = holdIntent(f, FileShare.Read))
                    {
                        IReadOnlyList<string> unfinished = start(f);
                        return "held " + (hold != null) + ", left " + string.Join(",", unfinished) + ", " + left(f) + ", other " +
                            Directory.Exists(Path.Combine(f.Modules, "other"));
                    }
                };
                // (4a) The folder is absent, so the start puts the cancelled lines back, then cannot delete the intent.
                InstallRemovalFixture(heldBeforeMove.Modules, "other");
                PendingModuleRemovals.MarkForRemoval("other", "other", heldBeforeMove.Marker);
                string heldAbsentStop = stopAt(heldBeforeMove, "cancelled");
                string heldAbsentN = startHeld(heldBeforeMove);
                string heldAbsentNext = settled(heldBeforeMove);
                ok &= Check(sb, "placement-stop: an intent a start cannot clear keeps the uninstall it put back marked for the next start, which finishes it (round 7; " +
                    heldAbsentStop + "; start N " + heldAbsentN + "; start N+1 " + heldAbsentNext + ")",
                    heldAbsentStop == "the process stops at cancelled" &&
                    heldAbsentN == "held True, left demo, installed False, marked True, receipt True, data True, intent True, other False" &&
                    heldAbsentNext == "left 0, installed False, marked False, receipt False, data False, intent False");
                // (4b) The module was placed and an uninstall of it confirmed since, so the start clears the old receipt, then
                // cannot delete the intent: the later uninstall waits, and N+1 removes the module. The later line is the one
                // that waits, as the only line for the folder, and the older one the intent holds never comes back (the shape
                // the reviewer's native run showed: without the wait, N finished the later uninstall and N+1 restored the
                // older operation over no folder and no receipt).
                string heldPresentStop = stopAt(heldAfterMove, "placed");
                PendingModuleRemovals.MarkForRemoval("demo", "demo", heldAfterMove.Marker);
                InstallRemovalFixture(heldAfterMove.Modules, "other");
                PendingModuleRemovals.MarkForRemoval("other", "other", heldAfterMove.Marker);
                string laterLine = PendingModuleRemovals.RevisionOf("demo", heldAfterMove.Marker);
                string olderLine = PendingModuleRemovals.RevisionOf("demo", ModuleRemovalTarget.PlacementPath(Path.GetFullPath(heldAfterMove.Marker), "demo"));
                Func<string> demoLines = delegate
                {
                    List<string> lines = PendingModuleUpdates.ReadMarkerShared(heldAfterMove.Marker, null);
                    if (lines == null) return "unreadable";
                    int later = lines.FindAll(line => line == laterLine).Count, older = lines.FindAll(line => line == olderLine).Count;
                    return "demo lines " + lines.FindAll(line => line.StartsWith("demo", StringComparison.OrdinalIgnoreCase)).Count +
                        ", later " + later + ", older " + older;
                };
                string heldPresentBefore = "installed " + Directory.Exists(Path.Combine(heldAfterMove.Modules, "demo")) + ", marked " +
                    PendingModuleRemovals.IsMarked("demo", heldAfterMove.Marker) + ", intent " + intended(heldAfterMove) +
                    ", operations differ " + (laterLine != null && olderLine != null && laterLine != olderLine) + ", " + demoLines();
                string heldPresentN = startHeld(heldAfterMove) + ", demo.dll " + ReadOr(Path.Combine(heldAfterMove.Modules, "demo", "demo.dll")) +
                    ", " + demoLines();
                string heldPresentNext = settled(heldAfterMove) + ", " + demoLines();
                ok &= Check(sb, "placement-stop: an intent a start cannot clear keeps a later uninstall of the placed module marked for the next start, which removes it (round 7; " +
                    heldPresentStop + ": " + heldPresentBefore + "; start N " + heldPresentN + "; start N+1 " + heldPresentNext + ")",
                    heldPresentStop == "the process stops at placed" &&
                    heldPresentBefore == "installed True, marked True, intent True, operations differ True, demo lines 1, later 1, older 0" &&
                    heldPresentN == "held True, left demo, installed True, marked True, receipt False, data True, intent True, other False, demo.dll new, " +
                        "demo lines 1, later 1, older 0" &&
                    heldPresentNext == "left 0, installed False, marked False, receipt False, data False, intent False, demo lines 0, later 0, older 0");

                // (5) ROUND 7, THE REVIEW'S SECOND POINT: the same uninstall confirmed again while the intent cannot be read (held
                // with no sharing): refused, with the marker, the receipt and the intent as they were, and the next start still
                // puts the uninstall back and finishes it. The readable control keeps the receipt and finishes.
                string unreadStop = stopAt(heldUnreadable, "cancelled");
                string unreadReceipt = ModuleRemovalTarget.ReceiptPath(heldUnreadable.Marker, "demo");
                string unreadIntent = ModuleRemovalTarget.PlacementPath(Path.GetFullPath(heldUnreadable.Marker), "demo");
                byte[] unreadReceiptBefore = File.Exists(unreadReceipt) ? File.ReadAllBytes(unreadReceipt) : new byte[0];
                byte[] unreadIntentBefore = File.Exists(unreadIntent) ? File.ReadAllBytes(unreadIntent) : new byte[0];
                string unreadOutcome = "confirmed";
                using (FileStream hold = holdIntent(heldUnreadable, FileShare.None))
                {
                    if (hold == null) unreadOutcome = "no intent to hold";
                    else
                    {
                        try { PendingModuleRemovals.MarkForRemoval("demo", "demo", heldUnreadable.Marker); }
                        catch (IOException ex) { unreadOutcome = "refused: " + ex.Message; }
                    }
                }
                string unreadGot = "marker " + File.Exists(heldUnreadable.Marker) + ", receipt intact " + SameBytes(unreadReceiptBefore, unreadReceipt) +
                    ", intent intact " + SameBytes(unreadIntentBefore, unreadIntent);
                string unreadNext = settled(heldUnreadable);
                string readableStop = stopAt(readableAgain, "cancelled");
                PendingModuleRemovals.MarkForRemoval("demo", "demo", readableAgain.Marker);
                string readableLeft = left(readableAgain);
                string readableNext = settled(readableAgain);
                ok &= Check(sb, "placement-stop: a confirmation while the placement's intent cannot be read is refused and changes nothing; a readable one keeps the receipt and finishes (round 7; " +
                    unreadStop + "; " + unreadOutcome + "; " + unreadGot + "; next start " + unreadNext + "; readable, " + readableStop + ": " +
                    readableLeft + "; next start " + readableNext + ")",
                    unreadStop == "the process stops at cancelled" &&
                    unreadOutcome == "refused: The record an interrupted install of this module left could not be read, so the list of " +
                        "uninstalls was left as it was. Try the uninstall again in a moment." &&
                    unreadGot == "marker False, receipt intact True, intent intact True" &&
                    unreadNext == "left 0, installed False, marked False, receipt False, data False, intent False" &&
                    readableStop == "the process stops at cancelled" &&
                    readableLeft == "installed False, marked True, receipt True, data True, intent True" &&
                    readableNext == "left 0, installed False, marked False, receipt False, data False, intent False");

                // (6) ROUND 8, THE REVIEW'S POINT: a folder a start cannot look at is not a folder that is not there. A finished
                // replacement whose receipt went and whose intent stayed (its delete failed), then a start while this account is
                // denied the modules folder's listing and its children's attributes, so Directory.Exists answers false for the
                // module that is there. Start N restores nothing and keeps the intent, the replacement and its data as they were;
                // start N+1, with the DACL restored, settles it as placed and keeps the module.
                string deniedStop = stopAt(probeDenied, "placed");
                File.Delete(ModuleRemovalTarget.ReceiptPath(probeDenied.Marker, "demo"));
                string deniedBefore = left(probeDenied);
                string deniedDemo = Path.Combine(probeDenied.Modules, "demo");
                var deniedLog = new List<string>();
                bool existsUnderDeny = true;
                IReadOnlyList<string> deniedLeft = null;
                string deniedAcl = UnderPrivateDeny(sb, probeDenied.Modules,
                    System.Security.AccessControl.FileSystemRights.ReadData | System.Security.AccessControl.FileSystemRights.ReadAttributes, true,
                    delegate
                    {
                        existsUnderDeny = Directory.Exists(deniedDemo);
                        deniedLeft = PendingModuleRemovals.ProcessPending(probeDenied.Modules, probeDenied.Marker, probeDenied.Data,
                            probeDenied.Staging, deniedLog.Add);
                    }, deniedDemo);
                if (deniedAcl.StartsWith("applied False", StringComparison.Ordinal))
                    sb.AppendLine("NOTE: DEGRADED: this account could not be denied a scratch modules folder (" + deniedAcl +
                        "), so a placed module's folder a start cannot look at was NOT exercised");
                else
                {
                    string deniedN = "exists " + existsUnderDeny + ", left " + (deniedLeft == null ? "none" : deniedLeft.Count.ToString()) + ", " +
                        left(probeDenied) + ", demo.dll " + ReadOr(Path.Combine(deniedDemo, "demo.dll")) + ", logged " +
                        deniedLog.Exists(line => line.StartsWith("could not settle the module placement recorded in", StringComparison.Ordinal));
                    string deniedNext = settled(probeDenied) + ", demo.dll " + ReadOr(Path.Combine(deniedDemo, "demo.dll"));
                    ok &= Check(sb, "placement-unknown: a start that cannot look at a placed module's folder puts back nothing and keeps the intent, and the next start keeps the module (round 8; " +
                        deniedStop + ": " + deniedBefore + "; " + deniedAcl + "; start N " + deniedN + "; start N+1 " + deniedNext + ")",
                        deniedStop == "the process stops at placed" &&
                        deniedBefore == "installed True, marked False, receipt False, data True, intent True" &&
                        deniedAcl == "applied True, restored True" &&
                        deniedN == "exists False, left 0, installed True, marked False, receipt False, data True, intent True, demo.dll new, logged True" &&
                        deniedNext == "left 0, installed True, marked False, receipt False, data True, intent False, demo.dll new");
                }

                // (7) ROUND 8, THE COVERAGE THE REVIEW ASKED FOR: a start that cannot list the folder the marker is in (this account
                // denied that folder's listing only, so the marker still reads and writes by name), with no placement record and
                // with one a finished replacement left. Both uninstalls wait, keep their modules, and say the records could not
                // be looked for; with the DACL restored, the next start finishes both and settles the record.
                var unlistedNone = new RemovalGrantFixture(root, "unlisted-none");
                string unlistedStop = stopAt(unlistedOne, "placed");
                Func<RemovalGrantFixture, string> unlisted = delegate (RemovalGrantFixture f)
                {
                    foreach (string id in new[] { "alpha", "beta" })
                    {
                        InstallRemovalFixture(f.Modules, id);
                        PendingModuleRemovals.MarkForRemoval(id, id, f.Marker);
                    }
                    Func<string> modules = delegate
                    {
                        return "alpha " + Directory.Exists(Path.Combine(f.Modules, "alpha")) + " marked " + PendingModuleRemovals.IsMarked("alpha", f.Marker) +
                            ", beta " + Directory.Exists(Path.Combine(f.Modules, "beta")) + " marked " + PendingModuleRemovals.IsMarked("beta", f.Marker) +
                            ", demo " + left(f) + ", demo.dll " + ReadOr(Path.Combine(f.Modules, "demo", "demo.dll"));
                    };
                    IReadOnlyList<string> waiting = null;
                    string acl = UnderPrivateDeny(sb, Path.GetDirectoryName(Path.GetFullPath(f.Marker)),
                        System.Security.AccessControl.FileSystemRights.ListDirectory, false, delegate { waiting = f.Start(); });
                    if (acl.StartsWith("applied False", StringComparison.Ordinal)) return acl;
                    string reason;
                    bool said = Array.TrueForAll(new[] { "alpha", "beta" }, id => f.Reports.TryGetValue(id, out reason) &&
                        reason == id + " was not removed: the records interrupted installs leave could not be looked for at this start.");
                    string atN = acl + "; start N left " + (waiting == null ? "none" : string.Join(",", waiting)) + ", said " + said + ", " + modules();
                    IReadOnlyList<string> next = f.Start();
                    return atN + "; start N+1 left " + string.Join(",", next) + ", " + modules();
                };
                // Round 9 (Codex C's LOW on a39e2fcd): each case is graded on its own (GradeUnlisted). Round 8 noted both as
                // degraded when either deny could not be applied, so the other case's result went unchecked.
                const string unavailable = "applied False (round 9 seam)";
                string noneWrong = UnlistedNoneExpected.Replace("applied True, restored True", "applied True, restored False");
                string oneWrong = UnlistedOneExpected.Replace("applied True, restored True", "applied True, restored False");
                bool callerMatches = true;
                foreach (var sample in new[] { (None: (string)null, One: (string)null), (None: unavailable, One: oneWrong),
                    (None: noneWrong, One: unavailable), (None: unavailable, One: UnlistedOneExpected),
                    (None: UnlistedNoneExpected, One: unavailable) })
                {
                    bool live = sample.None == null;
                    string noneGot = live ? unlisted(unlistedNone) : sample.None;
                    string oneGot = live ? unlisted(unlistedOne) : sample.One;
                    string stop = live ? unlistedStop : "the process stops at placed";
                    var report = live ? sb : new StringBuilder();
                    bool graded = true;
                    graded &= GradeUnlisted(report, noneGot, stop, oneGot);
                    if (live) ok &= graded;
                    else
                    {
                        // The direct-grader check below pins each named outcome. Compare the complete report
                        // and verdict here so a caller skipping the dispatch cannot pass.
                        var expectedReport = new StringBuilder();
                        bool expected = GradeUnlisted(expectedReport, noneGot, stop, oneGot);
                        string actual = report.ToString();
                        string[] lines = actual.Split(new[] { Environment.NewLine }, StringSplitOptions.RemoveEmptyEntries);
                        string scenario = (noneGot == unavailable ? "no record unavailable" : "one record unavailable") +
                            (noneGot == noneWrong || oneGot == oneWrong ? ", sibling wrong" : ", sibling right");
                        sb.AppendLine("NOTE: placement-unlisted-caller [" + scenario + "] verdict " + graded + ", lines " +
                            lines.Length + ": " + string.Join(" | ", Array.ConvertAll(lines, line => line.Substring(0, Math.Min(72, line.Length)))));
                        callerMatches &= graded == expected && actual == expectedReport.ToString() && lines.Length == 2;
                    }
                }
                ok &= Check(sb, "placement-unlisted-caller: one unavailable case still grades its exercised sibling", callerMatches);

                // Round 9 proof, the seam: GradeUnlisted fed, into a scratch report, one case whose deny reports "applied False"
                // and the other in a wrong state (its DACL not read back), in both orders, and then with the other case right.
                // The unavailable case is noted DEGRADED by its own name every time; the other is still graded, so the wrong
                // state fails and the right one passes. A real run cannot show this here: both denies apply on this account.
                Func<string, string, string> gradedAlone = delegate (string noneIn, string oneIn)
                {
                    var scratch = new StringBuilder();
                    bool scratchOk = GradeUnlisted(scratch, noneIn, "the process stops at placed", oneIn);
                    string text = scratch.ToString();
                    return "ok " + scratchOk +
                        ", degraded none " + text.Contains("NOTE: DEGRADED: placement-unlisted, no record:") +
                        " one " + text.Contains("NOTE: DEGRADED: placement-unlisted, one record:") +
                        ", passed none " + text.Contains("PASS: placement-unlisted: with no placement record,") +
                        " one " + text.Contains("PASS: placement-unlisted: a start that cannot list") +
                        ", failed none " + text.Contains("FAIL: placement-unlisted: with no placement record,") +
                        " one " + text.Contains("FAIL: placement-unlisted: a start that cannot list");
                };
                string seamNoneOut = gradedAlone(unavailable, oneWrong);
                string seamOneOut = gradedAlone(noneWrong, unavailable);
                string seamNoneOutRight = gradedAlone(unavailable, UnlistedOneExpected);
                string seamOneOutRight = gradedAlone(UnlistedNoneExpected, unavailable);
                ok &= Check(sb, "placement-unlisted-grading: a case whose deny could not be applied is noted DEGRADED by name and the other case is still graded, so a wrong state in it fails, in either order (round 9; none out, one wrong: " +
                    seamNoneOut + "; one out, none wrong: " + seamOneOut + "; none out, one right: " + seamNoneOutRight + "; one out, none right: " + seamOneOutRight + ")",
                    noneWrong != UnlistedNoneExpected && oneWrong != UnlistedOneExpected &&
                    seamNoneOut == "ok False, degraded none True one False, passed none False one False, failed none False one True" &&
                    seamOneOut == "ok False, degraded none False one True, passed none False one False, failed none True one False" &&
                    seamNoneOutRight == "ok True, degraded none True one False, passed none False one True, failed none False one False" &&
                    seamOneOutRight == "ok True, degraded none False one True, passed none True one False, failed none False one False");
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine(PlacementException(ex));
            }
            finally
            {
                PendingModuleRemovals.PlacementStepForSelfTest = null;
                PendingModuleRemovals.PartWayThroughWriteForSelfTest = null;
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        private static bool SameBytes(byte[] before, string path)
        {
            try
            {
                byte[] now = File.ReadAllBytes(path);
                if (now.Length != before.Length) return false;
                for (int i = 0; i < now.Length; i++) if (now[i] != before[i]) return false;
                return true;
            }
            catch { return false; }
        }

        /// <summary>How many of a marker's new files (round 4, "&lt;marker&gt;.&lt;hex&gt;.new") are left beside it.</summary>
        private static int LeftBeside(string marker)
        {
            try { return Directory.GetFiles(Path.GetDirectoryName(marker), Path.GetFileName(marker) + ".*.new").Length; }
            catch { return -1; }
        }

        /// <summary>
        /// Marathon 1201 round 4, the review's fourth point: a credentials folder whose presence cannot be told is no empty
        /// record. Directory.Exists answers false for a folder this account cannot inspect, and the sign-in snapshot took that
        /// for "no record": the gate said ConsentRequired, the Modules row offered Allow and the start question asked, over a
        /// record that holds an Allow. The folder is put inside one that denies this account read-data and read-attributes
        /// (the deny UnprobeableMarkers uses, lifted in finally); the WITNESS proves the deny defeats Directory.Exists here.
        /// A folder that is not there still reads as an empty record (the other WITNESS), and so does the record once it can
        /// be inspected again. A deny that cannot be set is said as DEGRADED, and the case is then not exercised.
        /// </summary>
        private static bool CredentialsFolderPresenceIsTold(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-signin-folder");
            bool ok = true;
            DirectoryInfo deniedInfo = null;
            System.Security.AccessControl.FileSystemAccessRule denyRule = null;
            try
            {
                var loaded = new List<ModuleInfo>
                {
                    new ModuleInfo { Id = "aibrain", Permissions = ModulePermissions.ClaudeCodeSignIn },
                    new ModuleInfo { Id = "remembrance", Permissions = ModulePermissions.ClaudeCodeSignIn },
                };
                Func<string, string> answers = delegate (string credentials)
                {
                    bool readable;
                    bool granted = HostCredentialStore.IsGranted(credentials, "aibrain", out readable);
                    HostCredentialState gate = new HostCredentialStore(credentials, delegate { return true; }, null)
                        .Read("aibrain", HostCredentialId.ClaudeCodeSignIn).State;
                    bool? row = DesktopAICompanion.Wpf.ModulesPaneControl.SignInGrantAnswer(credentials, "aibrain");
                    string button;
                    DesktopAICompanion.Wpf.ModulesPaneControl.SignInRowText(row, out button);
                    return "gate " + gate + ", readable " + readable + ", granted " + granted + ", row " +
                        (row.HasValue ? row.Value.ToString() : "no answer") + ", button " + (button ?? "none") + ", asked " +
                        string.Join(",", SignInGrantQuestion.ModulesToAsk(loaded, credentials).ToArray());
                };

                string absent = Path.Combine(root, "absent", "credentials");
                string absentGot = answers(absent);
                ok &= Check(sb, "signin-folder: WITNESS a credentials folder that is not there is an empty record: no answer recorded, Allow offered, both asked (round 4; " +
                    absentGot + ")",
                    absentGot == "gate ConsentRequired, readable True, granted False, row False, button Allow sign-in, asked aibrain,remembrance");

                string denied = Path.Combine(root, "denied");
                string credentialsDir = Path.Combine(denied, "credentials");
                HostCredentialStore.SetGrant(credentialsDir, "aibrain", true, null);
                bool aclApplied = false;
                try
                {
                    deniedInfo = new DirectoryInfo(denied);
                    System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(deniedInfo);
                    denyRule = new System.Security.AccessControl.FileSystemAccessRule(
                        System.Security.Principal.WindowsIdentity.GetCurrent().User,
                        System.Security.AccessControl.FileSystemRights.ReadData | System.Security.AccessControl.FileSystemRights.ReadAttributes,
                        System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit,
                        System.Security.AccessControl.PropagationFlags.None,
                        System.Security.AccessControl.AccessControlType.Deny);
                    acl.AddAccessRule(denyRule);
                    FileSystemAclExtensions.SetAccessControl(deniedInfo, acl);
                    aclApplied = true;
                }
                catch (Exception aclException)
                {
                    denyRule = null;
                    sb.AppendLine("NOTE: DEGRADED: this account could not be denied a scratch folder's read access (" +
                        aclException.GetType().Name + "), so a credentials folder whose presence cannot be told was NOT exercised");
                }
                if (aclApplied)
                {
                    bool existsDefeated = !Directory.Exists(credentialsDir);
                    string deniedGot = answers(credentialsDir);
                    bool readableAnswer = HostCredentialStore.AnswersReadable(credentialsDir);

                    // The deny goes BEFORE the lines are judged, so the WITNESS below reads the folder as it is.
                    System.Security.AccessControl.DirectorySecurity lifted = FileSystemAclExtensions.GetAccessControl(deniedInfo);
                    lifted.RemoveAccessRule(denyRule);
                    FileSystemAclExtensions.SetAccessControl(deniedInfo, lifted);
                    denyRule = null;

                    ok &= Check(sb, "signin-folder: WITNESS a credentials folder in a folder that refuses this account its attributes is there, yet Directory.Exists answers false",
                        existsDefeated && Directory.Exists(credentialsDir));
                    ok &= Check(sb, "signin-folder: a credentials folder whose presence cannot be told is unavailable to the gate, the Modules row and the start question, never an empty record (round 4; " +
                        deniedGot + ", answers readable " + readableAnswer + ")",
                        deniedGot == "gate Unavailable, readable False, granted False, row no answer, button none, asked " && !readableAnswer);
                    string liftedGot = answers(credentialsDir);
                    ok &= Check(sb, "signin-folder: WITNESS once the folder can be inspected the same record answers its Allow (round 4; " + liftedGot + ")",
                        liftedGot == "gate None, readable True, granted True, row True, button Revoke sign-in, asked remembrance");
                }
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (credentials folder round 4): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (denyRule != null && deniedInfo != null)
                {
                    try
                    {
                        System.Security.AccessControl.DirectorySecurity restore = FileSystemAclExtensions.GetAccessControl(deniedInfo);
                        restore.RemoveAccessRule(denyRule);
                        FileSystemAclExtensions.SetAccessControl(deniedInfo, restore);
                    }
                    catch (Exception restoreFailure) { sb.AppendLine("NOTE: the scratch folder's deny could not be lifted (" + restoreFailure.GetType().Name + ")"); }
                }
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// Marathon 1201 round 4, the review's fifth point: a failed swap's notice says what it saw of the update itself. (a)
        /// The review's case: a publication that ended part-way left the accepted update set aside, and the start's move putting
        /// it back fails (a file in it held), so nothing is staged; the notice used to say "It stays staged". The WITNESS: the
        /// next start puts it back and applies it, as the notice now says. (b) With the installed copy in place, nothing
        /// staged or set aside, and a staged path that cannot be inspected (a file where the folder should be); and with the
        /// module's folder missing and nothing staged, where the next start does not put the previous copy back by itself.
        /// </summary>
        private static bool RetryNoticeSaysWhatItSaw(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("module-retry-notice");
            bool ok = true;
            try
            {
                string modulesRoot = Path.Combine(root, "modules"), stagingRoot = Path.Combine(root, "staging");
                string marker = Path.Combine(root, "pending-module-updates.txt");

                // (a) Set aside, and the put-back fails.
                string installed = Directory.CreateDirectory(Path.Combine(modulesRoot, "demo")).FullName;
                File.WriteAllText(Path.Combine(installed, "demo.dll"), "old");
                string setAside = Directory.CreateDirectory(PendingModuleUpdates.SupersededDirectory("demo", stagingRoot)).FullName;
                File.WriteAllText(Path.Combine(setAside, "demo.dll"), "accepted");
                File.WriteAllLines(marker, new[] { "demo" });
                var reported = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (new FileStream(Path.Combine(setAside, "demo.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
                    PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, null, (id, message) => reported[id] = message);
                string setAsideNotice;
                reported.TryGetValue("demo", out setAsideNotice);
                bool nothingStaged = !Directory.Exists(PendingModuleUpdates.StagedDirectory("demo", stagingRoot));
                ok &= Check(sb, "update-report: a swap whose set-aside update could not be put back says it is set aside, not that it stays staged (round 4; staged " +
                    !nothingStaged + "; " + (setAsideNotice ?? "no report") + ")",
                    nothingStaged && setAsideNotice != null && !setAsideNotice.Contains("It stays staged") &&
                    setAsideNotice.Contains("The update is set aside in the staging folder as demo.superseded; the next start puts it back and tries again."));
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, null, null);
                ok &= Check(sb, "update-report: WITNESS the next start puts the set-aside update back and applies it, as the notice says (round 4; installed " +
                    ReadOr(Path.Combine(installed, "demo.dll")) + ")",
                    ReadOr(Path.Combine(installed, "demo.dll")) == "accepted" &&
                    !Directory.Exists(PendingModuleUpdates.SupersededDirectory("demo", stagingRoot)));

                // (b) Nothing staged; a staged path that cannot be inspected; the folder missing with nothing staged.
                string other = Directory.CreateDirectory(Path.Combine(modulesRoot, "other")).FullName;
                File.WriteAllText(Path.Combine(other, "other.dll"), "old");
                IOException swapFailed = new IOException("held for the test", unchecked((int)0x80070020));
                string none = PendingModuleUpdates.FailedSwapNotice(modulesRoot, stagingRoot, "other", swapFailed);
                Directory.CreateDirectory(stagingRoot);   // the start in (a) applied everything and may have left no staging root
                File.WriteAllText(PendingModuleUpdates.StagedDirectory("other", stagingRoot), "a file where the staged folder should be");
                string unknown = PendingModuleUpdates.FailedSwapNotice(modulesRoot, stagingRoot, "other", swapFailed);
                File.Delete(PendingModuleUpdates.StagedDirectory("other", stagingRoot));
                Directory.CreateDirectory(PendingModuleUpdates.ReplacedDirectory("gone", stagingRoot));
                string missing = PendingModuleUpdates.FailedSwapNotice(modulesRoot, stagingRoot, "gone", swapFailed);
                ok &= Check(sb, "update-report: a swap notice with nothing staged, or a staged folder it cannot inspect, says so, never that the update stays staged (round 4; " +
                    none + " || " + unknown + " || " + missing + ")",
                    none.EndsWith(" No staged copy of the update was found, so the next start has nothing to apply; the installed copy stays. Update it again from the catalog.", StringComparison.Ordinal) &&
                    unknown.EndsWith(" The app could not check whether the update is still staged; if the module is still old after a restart, update it again from the catalog.", StringComparison.Ordinal) &&
                    missing.Contains("Its previous copy is kept in the staging folder as gone.replaced. No staged copy of the update was found, so the next start does not put it back by itself") &&
                    !none.Contains("It stays staged") && !unknown.Contains("It stays staged") && !missing.Contains("then tries the update again"));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (retry notice round 4): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// N-audit-1201-F-C08: the weekly check leaves out a module whose update is staged, asked by the FOLDER it loaded from,
        /// as the pane marks and asks. "demo" loaded from the folder "demo-folder" with its update staged gets no offer; the
        /// same module with "demo" (its id, not its folder) staged still does, and with nothing staged it is offered.
        /// </summary>
        private static bool WeeklyScanLeavesStagedOut(StringBuilder sb)
        {
            var catalog = new RemoteCatalog();
            catalog.Modules.Add(new CatalogModule { Id = "demo", Name = "Demo", Version = "1.1.0" });
            var loaded = new List<IModule> { new UpdateScanModule("demo", "1.0.0") };
            Func<IModule, string> folderOf = delegate { return "demo-folder"; };
            int unreadable;
            int stagedFolder = ModuleUpdateScan.FindUpdates(catalog, loaded, "99.0.0", null, out unreadable,
                delegate (string folder) { return folder == "demo-folder"; }, folderOf).Count;
            int stagedId = ModuleUpdateScan.FindUpdates(catalog, loaded, "99.0.0", null, out unreadable,
                delegate (string folder) { return folder == "demo"; }, folderOf).Count;
            int none = ModuleUpdateScan.FindUpdates(catalog, loaded, "99.0.0", null, out unreadable,
                delegate { return false; }, folderOf).Count;
            bool ok = Check(sb, "scan-staged: the weekly check leaves out a module whose folder has an update staged, asked by the folder (F-C08; " +
                stagedFolder + " offer(s))",
                stagedFolder == 0 && stagedId == 1);
            ok &= Check(sb, "scan-staged: WITNESS with nothing staged the update is offered", none == 1);
            return ok;
        }

        /// <summary>
        /// N-audit-1201-F-C29: Restart to apply started the replacement without waiting for the old process, whose loaded
        /// module DLLs could still block the launch-time swap. The launch steps' ORDER (the wait before any removal or swap),
        /// the replacement's start (this process's id and start time, a switch the replacement accepts), the shipped steps,
        /// and the wait itself: bounded on a live process, none for one that is gone or whose id was reused.
        /// </summary>
        private static bool RestartWaitsForReplacedProcess(StringBuilder sb)
        {
            bool ok = true;
            var order = new List<string>();
            var steps = new StartUp.PendingModuleSteps
            {
                WaitForReplacedProcess = delegate { order.Add("wait"); },
                ProcessRemovals = delegate { order.Add("removals"); return new List<string> { "held" }; },
                ProcessUpdates = delegate { order.Add("updates"); },
            };
            IReadOnlyList<string> stillRemoving = StartUp.ApplyPendingModuleChanges("modules", null, null, null, steps);
            ok &= Check(sb, "restart-wait: the launch waits for the process it replaces before any removal or update swap (F-C29; " +
                string.Join(",", order) + ")",
                string.Join(",", order) == "wait,removals,updates" && stillRemoving.Count == 1);

            var start = Program.ReplacementStartInfo("app.exe", "Modules", 1234, 5678);
            var arguments = new List<string>(start.ArgumentList);
            ok &= Check(sb, "restart-wait: Restart to apply hands the replacement this process's id and start time, and the replacement accepts the switch (" +
                string.Join(" ", arguments) + ")",
                arguments.Count == 2 && arguments[0] == "--reopen-options=Modules" && arguments[1] == "--replaces-process=1234:5678" &&
                Program.FindUnknownSwitch(arguments.ToArray()) == null);

            StartUp.PendingModuleSteps live = StartUp.PendingModuleSteps.Live();
            ok &= Check(sb, "restart-wait: the shipped launch steps are the real wait, removals and swaps",
                live.WaitForReplacedProcess.Method.DeclaringType == typeof(Program) && live.WaitForReplacedProcess.Method.Name == "WaitForReplacedProcess" &&
                live.ProcessRemovals.Method.DeclaringType == typeof(PendingModuleRemovals) && live.ProcessRemovals.Method.Name == "ProcessPending" &&
                live.ProcessUpdates.Method.DeclaringType == typeof(PendingModuleUpdates) && live.ProcessUpdates.Method.Name == "ProcessPending");

            string selfArgument, bounded, reused, zeroTime, gone = "(not run)";
            long boundedMs, zeroMs;
            int selfId;
            using (System.Diagnostics.Process self = System.Diagnostics.Process.GetCurrentProcess())
            {
                selfId = self.Id;
                long ticks = Program.StartTicksOf(self);
                selfArgument = self.Id + ":" + ticks;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                bounded = Program.WaitForProcessExit(selfArgument, 300);
                boundedMs = clock.ElapsedMilliseconds;
                reused = Program.WaitForProcessExit(self.Id + ":" + (ticks + 1), 5000);
                // F-C29, round 2 (the review's sixth point): a start time of 0, the sender's "could not read it", is no identity.
                // Asked about this very process, which is alive, so a wait would last the whole bound.
                var zeroClock = System.Diagnostics.Stopwatch.StartNew();
                zeroTime = Program.WaitForProcessExit(self.Id + ":0", 5000);
                zeroMs = zeroClock.ElapsedMilliseconds;
            }
            ok &= Check(sb, "restart-wait: a replaced process named with no start time is not waited for, even while a process has that id (F-C29; " +
                zeroTime + " in " + zeroMs + " ms)",
                zeroTime.Contains("came with no start time") && zeroTime.Contains("nothing was waited for") && zeroMs < 2500);
            // A start time that cannot be READ is no identity either: the System process (id 4), whose start time an ordinary
            // account is refused. An elevated run can read it and finds another time instead; neither is waited for.
            var unverifiedClock = System.Diagnostics.Stopwatch.StartNew();
            string unverified = Program.WaitForProcessExit("4:" + DateTime.UtcNow.Ticks, 5000);
            long unverifiedMs = unverifiedClock.ElapsedMilliseconds;
            bool unverifiedSkipped = unverified.Contains("had already exited") ||
                (unverified.Contains("nothing was waited for") &&
                 (unverified.Contains("has a start time that cannot be read") || unverified.Contains("is not the one replaced")));
            ok &= Check(sb, "restart-wait: a process whose start time cannot be verified is not waited for (F-C29; " + unverified + " in " + unverifiedMs + " ms)",
                unverifiedSkipped && unverifiedMs < 2500);

            // The value Main parses reaches the one-shot consumer, once (the review's evidence point: the assignment in Main fed
            // nothing any check read). Main stores ReplacesProcessFrom(args); runtime-hardening-selftest.ps1 pins that line and
            // its place before the StartUp that runs the wait. Named with no start time, so the consumer answers at once.
            string parsed = Program.ReplacesProcessFrom(new[] { "--reopen-options=Modules", Program.ReplacesProcessPrefix + selfId + ":0" });
            string previousArgument = Program.ReplacesProcessArgument;
            var consumed = new List<string>();
            try
            {
                Program.ReplacesProcessArgument = parsed;
                Program.WaitForReplacedProcess(consumed.Add);
                Program.WaitForReplacedProcess(consumed.Add);
            }
            finally { Program.ReplacesProcessArgument = previousArgument; }
            ok &= Check(sb, "restart-wait: the --replaces-process value Main parses reaches the one-shot consumer, once (" + (parsed ?? "null") + "; " +
                string.Join(" | ", consumed) + ")",
                parsed == selfId + ":0" && consumed.Count == 1 && consumed[0].StartsWith("restart: the replaced process " + selfId + " ", StringComparison.Ordinal) &&
                Program.ReplacesProcessFrom(new[] { "--reopen-options=Modules" }) == null && Program.ReplacesProcessFrom(null) == null);
            try
            {
                var exitAtOnce = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /c exit 0")
                { UseShellExecute = false, CreateNoWindow = true };
                using (System.Diagnostics.Process child = System.Diagnostics.Process.Start(exitAtOnce))
                {
                    long childTicks = Program.StartTicksOf(child);
                    child.WaitForExit(5000);
                    gone = Program.WaitForProcessExit(child.Id + ":" + childTicks, 5000);
                }
            }
            catch (Exception ex) { gone = "threw " + ex.GetType().Name; }
            ok &= Check(sb, "restart-wait: the wait is bounded on a live process, and a process that is gone or has another start time is not waited for (" +
                bounded + " in " + boundedMs + " ms; " + reused + "; " + gone + ")",
                bounded.Contains("was still running after 300 ms") && boundedMs >= 250 && boundedMs < 4000 &&
                reused.Contains("is not the one replaced") &&
                (gone.Contains("had already exited") || gone.Contains("is not the one replaced") || gone.Contains(" exited after ")));
            return ok;
        }

        /// <summary>
        /// N-startup-fatal-slot-order-01: a fatal exit starts its replacement while it still holds its own startup slot, and the
        /// fatal thread cannot release that lease, so a replacement that claimed its slot first took slot 2 beside a dying slot 1,
        /// or was refused beside a second instance. Main now hands the slot opening the replacement's bounded wait, which runs
        /// before the claim. Driven on real slots under a private root, through the slot opening Main uses. The stand-in
        /// predecessor is a cmd.exe blocked on its redirected input; a helper thread takes slot 1 for it, holds it about 400 ms,
        /// releases it, and only then closes that input so the stand-in exits.
        /// What the two trials observe, and no more: a launch that does not wait, claiming once the helper holds slot 1, took
        /// slot 2; a launch whose wait reported the stand-in's exit and took slot 1. Slot 1 is freed by the helper's release just
        /// before the stand-in exits, not by the exit, and the wait is bounded (ten seconds in the app), so neither trial shows
        /// that an exit frees a slot, nor that a slow or unverifiable predecessor cannot still hold slot 1 when the wait returns.
        /// Scheduling caveat: a no-wait claim that starts more than about 400 ms late finds slot 1 free and fails the WITNESS, and
        /// a reversed order (claim, then wait) that happened to claim between the helper's release and the stand-in's exit would
        /// also find slot 1 free. This is an integration observation of one schedule, not a deterministic proof of the order.
        /// </summary>
        private static bool ReplacementClaimsSlotAfterPredecessor(StringBuilder sb)
        {
            string root = Path.Combine(Path.GetTempPath(), "so-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(root);
            string previousArgument = Program.ReplacesProcessArgument;
            bool ok = true;
            try
            {
                string witnessLine, waitLine;
                int witnessSlot = ClaimBesidePredecessor(root, false, out witnessLine);
                int slot = ClaimBesidePredecessor(root, true, out waitLine);
                ok &= Check(sb, "slot-order: WITNESS a launch that does not wait, claiming once a helper holds the stand-in's slot 1, takes slot 2 (slot " +
                    witnessSlot + "; " + witnessLine + ")", witnessSlot == 2);
                ok &= Check(sb, "slot-order: a replacement whose wait reported its stand-in predecessor's exit and took slot 1 (N-startup-fatal-slot-order-01; slot " +
                    slot + "; " + waitLine + ")",
                    slot == 1 && waitLine.StartsWith("restart: the replaced process ", StringComparison.Ordinal) && waitLine.Contains(" exited after "));
            }
            finally
            {
                Program.ReplacesProcessArgument = previousArgument;
                try { Directory.Delete(root, true); } catch { }
            }
            return ok;
        }

        /// <summary>One launch's slot claim beside a stand-in predecessor (cmd.exe blocked on its redirected input, no window).
        /// Returns the slot the launch got, 0 for none and -1 when the stand-in could not take slot 1; <paramref name="waitLine"/>
        /// is what the wait reported.</summary>
        private static int ClaimBesidePredecessor(string root, bool waitForPredecessor, out string waitLine)
        {
            waitLine = "(no wait)";
            var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d /q /c set /p held=")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true };
            using (System.Diagnostics.Process predecessor = System.Diagnostics.Process.Start(info))
            using (var held = new System.Threading.ManualResetEventSlim())
            {
                bool holderGotSlot = false;
                var holder = new System.Threading.Thread(delegate ()
                {
                    try
                    {
                        // The mutex half of a slot belongs to the thread that took it, so this thread both takes and releases it.
                        using (IDisposable predecessorSlot = Program.TryAcquireInstanceSlot(root, 1, 0))
                        {
                            holderGotSlot = predecessorSlot != null;
                            held.Set();
                            System.Threading.Thread.Sleep(400);
                        }
                    }
                    finally
                    {
                        held.Set();
                        try { predecessor.StandardInput.Close(); } catch { }
                    }
                });
                holder.IsBackground = true;
                holder.Start();
                held.Wait(5000);
                var lines = new List<string>();
                if (waitForPredecessor) Program.ReplacesProcessArgument = predecessor.Id + ":" + Program.StartTicksOf(predecessor);
                int slot;
                IDisposable lease = Program.OpenStartupSlot(() => root, Program.AcquireStartupSlot,
                    delegate (string probed, out string fault) { fault = null; return true; }, delegate { },
                    waitForPredecessor ? (Action)(() => Program.WaitForReplacedProcess(lines.Add)) : delegate { });
                try { slot = holderGotSlot ? Program.InstanceSlotOf(lease) : -1; }
                finally { if (lease != null) lease.Dispose(); }
                Program.ReplacesProcessArgument = null;
                holder.Join(5000);
                if (!predecessor.WaitForExit(5000)) { try { predecessor.Kill(); } catch { } }
                if (lines.Count > 0) waitLine = string.Join(" | ", lines);
                return slot;
            }
        }

        // ---- marathon-1201 lane longpath (N-host-module-staging-long-path-01) ----

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
            uint creation, uint flags, IntPtr template);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

        /// <summary>A path under <paramref name="under"/> about <paramref name="length"/> characters long, padded with segments of at
        /// most 100 characters, or <paramref name="under"/> itself when it is already that long. Not created. The cases measure
        /// what they got and WITNESS it, so a different TEMP cannot make them vacuous.</summary>
        private static string PaddedPath(string under, int length)
        {
            string path = under;
            while (path.Length < length - 1)
                path = Path.Combine(path, new string('p', Math.Min(100, length - path.Length - 1)));
            return path;
        }

        /// <summary>What GetFinalPathNameByHandleW answers with flags 0, as ModuleUpdateDirectories.FinalPath and
        /// ModuleRemovalTarget.FinalPath call it, for a folder opened by exactly <paramref name="spelling"/> (attributes only, every
        /// sharing mode, the product's reparse-point and backup-semantics flags); null, with <paramref name="error"/> saying why,
        /// when the open or the name failed. The buffer grows as theirs does, so a name the product accepts is not refused here.</summary>
        private static string FinalSpelling(string spelling, out string error)
        {
            error = null;
            using (var handle = CreateFileW(spelling, 0x80, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, 3, 0x00200000 | 0x02000000, IntPtr.Zero))
            {
                if (handle.IsInvalid) { error = "open failed, error " + System.Runtime.InteropServices.Marshal.GetLastWin32Error(); return null; }
                var buffer = new StringBuilder(512);
                uint count = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                if (count >= buffer.Capacity)
                {
                    buffer.EnsureCapacity(checked((int)count + 1));
                    count = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                }
                if (count == 0) { error = "no final name, error " + System.Runtime.InteropServices.Marshal.GetLastWin32Error(); return null; }
                if (count >= buffer.Capacity) { error = "the final name did not fit in " + buffer.Capacity + " characters"; return null; }
                return Path.TrimEndingDirectorySeparator(buffer.ToString());
            }
        }

        /// <summary>
        /// What the fix leaves alone: RequireDirectChild and RequireInstalledChild compare FinalPath answers, and the uninstall
        /// receipt binds the modules folder's FinalPath, so a receipt an earlier build wrote after a plain open must still match
        /// once the folder is opened by its long form. Compared on a short ordinary folder that does not depend on TEMP (the
        /// cold review's first finding: under a deep TEMP a scratch folder is not short): the system directory. It is safe to
        /// use because the open asks for its attributes only, with every sharing mode, so nothing in it is changed or held.
        /// The plain input must be ordinary (fully qualified, no \\ prefix, under 260 characters, a folder that is not a link),
        /// the other must be the extended spelling and differ from it, and both opens must succeed before the two final names
        /// are compared exactly. When no such folder can be had, the comparison says DEGRADED and why, and does not fail.
        /// </summary>
        private static bool ShortFolderSpellings(StringBuilder sb)
        {
            string longPrefix = @"\\?\";
            string plain = Path.TrimEndingDirectorySeparator(Environment.SystemDirectory ?? "");
            string unusable = null;
            if (plain.Length == 0) unusable = "the system directory is not known";
            else if (!Path.IsPathFullyQualified(plain) || plain.StartsWith(@"\\", StringComparison.Ordinal))
                unusable = "the system directory is not an ordinary drive path";
            else if (plain.Length >= 260) unusable = "the system directory is " + plain.Length + " characters";
            else
            {
                try
                {
                    FileAttributes attributes = File.GetAttributes(plain);
                    if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                        unusable = "the system directory is not an ordinary folder (" + attributes + ")";
                }
                catch (Exception ex) { unusable = "the system directory's attributes could not be read (" + ex.GetType().Name + ")"; }
            }
            if (unusable != null)
            {
                sb.AppendLine("NOTE: DEGRADED: longpath-spelling: a plain and a long-form open were not compared, because " + unusable);
                return true;
            }
            string extended = DesktopAICompanion.Shimeji.ParityTracePaths.LongPathForm(plain);
            string plainError, extendedError;
            string plainFinal = FinalSpelling(plain, out plainError);
            string extendedFinal = FinalSpelling(extended, out extendedError);
            return Check(sb, "longpath-spelling: a plain open and a long-form open of one short ordinary folder give the same final name (inputs " +
                plain.Length + " and " + extended.Length + " characters; final names " + (plainFinal != null ? plainFinal.Length.ToString() : plainError) +
                " and " + (extendedFinal != null ? extendedFinal.Length.ToString() : extendedError) + ", same " +
                string.Equals(plainFinal, extendedFinal, StringComparison.Ordinal) + ")",
                !plain.StartsWith(@"\\", StringComparison.Ordinal) && plain.Length < 260 &&
                extended.StartsWith(longPrefix, StringComparison.Ordinal) && !string.Equals(plain, extended, StringComparison.Ordinal) &&
                plainFinal != null && extendedFinal != null && plainFinal.StartsWith(longPrefix, StringComparison.Ordinal) &&
                string.Equals(plainFinal, extendedFinal, StringComparison.Ordinal));
        }

        /// <summary>"true" or "false", or the exception the check threw, so one site's failure stays its own label's.</summary>
        private static string Outcome(Func<bool> check)
        {
            try { return check() ? "true" : "false"; }
            catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
        }

        /// <summary>
        /// N-host-module-staging-long-path-01: a staging path of 260 characters or more read as absent. ModuleUpdateDirectories
        /// handed CreateFileW the plain path and the apphost declares no longPathAware, so the open answered ERROR_PATH_NOT_FOUND
        /// and PrepareAttemptDirectory threw "The staging directory could not be verified." for the folder it had just made (the
        /// placement case's round 5 at a TEMP of 121 characters). Two shapes: a staging root at 250 characters with its folders
        /// past 260 (the shape seen), and a staging root itself past 260. The lengths are measured, printed and WITNESSed, the
        /// short root's too, so the two shapes stay distinct; a TEMP too deep for a short root says DEGRADED instead.
        /// </summary>
        private static bool LongStagingPathsOpen(StringBuilder sb, string scratch)
        {
            const string folder = "longpath-module";
            string test = Directory.CreateDirectory(Path.Combine(scratch, "lp-stage")).FullName;
            string shortBase = Path.Combine(test, "a");
            string root = Directory.CreateDirectory(PaddedPath(shortBase, 250)).FullName;
            int stagedLength = Path.Combine(root, folder + ".staged").Length;
            int attemptLength = Path.Combine(root, folder + "." + Guid.Empty.ToString("N") + PendingModuleUpdates.AttemptSuffix).Length;
            sb.AppendLine("  longpath-staging: TEMP " + Path.GetTempPath().Length + " characters, staging root " + root.Length +
                ", staged folder " + stagedLength + ", attempt folder " + attemptLength);
            bool ok = Check(sb, "longpath-staging: WITNESS the staged and attempt folders measured past 260 characters (" + stagedLength + ", " +
                attemptLength + ")", stagedLength > 260 && attemptLength > 260);
            // Impossible only when the root's own folder is already 260 or more before any padding: then TEMP decided it.
            if (shortBase.Length >= 260)
                sb.AppendLine("NOTE: DEGRADED: longpath-staging: the staging root cannot be under 260 characters at this TEMP (" + shortBase.Length +
                    " before padding), so the long folders under a short root were not exercised apart from the long root's case");
            else
                ok &= Check(sb, "longpath-staging: WITNESS the staging root under those folders measured under 260 characters (" + root.Length + ")",
                    root.Length < 260);
            string stagedOutcome = Outcome(delegate
            {
                string staged = PendingModuleUpdates.PrepareStagingDirectory(folder, root);
                using (var directories = new ModuleUpdateDirectories()) return directories.Present(staged) && staged.Length == stagedLength;
            });
            ok &= Check(sb, "longpath-staging: PrepareStagingDirectory stages a folder past 260 characters and Present answers true (" +
                stagedOutcome + ")", stagedOutcome == "true");
            string attemptOutcome = Outcome(delegate
            {
                string attempt = PendingModuleUpdates.PrepareAttemptDirectory(folder, root);
                using (var directories = new ModuleUpdateDirectories()) return directories.Present(attempt) && attempt.Length == attemptLength;
            });
            ok &= Check(sb, "longpath-staging: PrepareAttemptDirectory makes an attempt folder past 260 characters and Present answers true (" +
                attemptOutcome + ")", attemptOutcome == "true");

            string deepRoot = Directory.CreateDirectory(PaddedPath(Path.Combine(test, "b"), 300)).FullName;
            ok &= Check(sb, "longpath-staging: WITNESS a staging root measured past 260 characters (" + deepRoot.Length + ")", deepRoot.Length > 260);
            string deepOutcome = Outcome(delegate
            {
                string deepStaged = PendingModuleUpdates.PrepareStagingDirectory(folder, deepRoot);
                string deepAttempt = PendingModuleUpdates.PrepareAttemptDirectory(folder, deepRoot);
                using (var directories = new ModuleUpdateDirectories()) return directories.Present(deepStaged) && directories.Present(deepAttempt);
            });
            ok &= Check(sb, "longpath-staging: under a staging root itself past 260 characters both folders are made and Present answers true (" +
                deepOutcome + ")", deepOutcome == "true");

            // RequireDirectChild compares FinalPath(parent) with GetDirectoryName(FinalPath(leaf)): a leaf past 260 characters, opened
            // by its long form as Present now opens it, answers directly under its parent's answer. (The plain-versus-long spelling
            // comparison is ShortFolderSpellings, on a folder whose length does not depend on TEMP.)
            string leaf = Directory.CreateDirectory(Path.Combine(root, folder + ".staged")).FullName;
            string leafError, parentError;
            string leafFinal = FinalSpelling(DesktopAICompanion.Shimeji.ParityTracePaths.LongPathForm(leaf), out leafError);
            string parentFinal = FinalSpelling(DesktopAICompanion.Shimeji.ParityTracePaths.LongPathForm(root), out parentError);
            string longPrefix = @"\\?\";
            ok &= Check(sb, "longpath-spelling: a leaf past 260 characters answers directly under its parent's final name, both opened by their long form (leaf " +
                (leafFinal != null ? leafFinal.Length.ToString() : leafError) + ", parent " +
                (parentFinal != null ? parentFinal.Length.ToString() : parentError) + ")",
                leafFinal != null && parentFinal != null && leafFinal.Length > 260 &&
                leafFinal.StartsWith(longPrefix, StringComparison.Ordinal) && parentFinal.StartsWith(longPrefix, StringComparison.Ordinal) &&
                string.Equals(Path.GetDirectoryName(leafFinal), parentFinal, StringComparison.Ordinal));
            return ok;
        }

        /// <summary>
        /// N-host-module-staging-long-path-01, the uninstall side: ModuleRemovalTarget.OpenDirectory and FolderThere's child open
        /// handed CreateFileW the plain path too, so a module folder path of 260 characters or more could not be opened for its
        /// removal, and FolderThere's "not found" came back as 3 and threw. The modules folder sits at 250 characters with the
        /// module folders past 260, so each site's cases fail alone; a last removal runs under a modules folder itself past 260.
        /// The short modules folder is WITNESSed under 260, or DEGRADED when TEMP is too deep for one, so the shapes stay distinct.
        /// </summary>
        private static bool LongRemovalPathsOpen(StringBuilder sb, string scratch)
        {
            const string present = "longpath-removal-module", absent = "longpath-absent-module";
            string test = Directory.CreateDirectory(Path.Combine(scratch, "lp-remove")).FullName;
            string shortBase = Path.Combine(test, "a");
            string root = Directory.CreateDirectory(PaddedPath(shortBase, 250)).FullName;
            InstallRemovalFixture(root, present);
            string install = Path.Combine(root, present);
            int absentLength = Path.Combine(root, absent).Length;
            sb.AppendLine("  longpath-removal: TEMP " + Path.GetTempPath().Length + " characters, modules folder " + root.Length +
                ", module folder " + install.Length + ", absent folder " + absentLength);
            bool ok = Check(sb, "longpath-removal: WITNESS the module folders measured past 260 characters (" + install.Length + ", " +
                absentLength + ")", install.Length > 260 && absentLength > 260);
            // Impossible only when the modules folder's own folder is already 260 or more before any padding: then TEMP decided it.
            if (shortBase.Length >= 260)
                sb.AppendLine("NOTE: DEGRADED: longpath-removal: the modules folder cannot be under 260 characters at this TEMP (" + shortBase.Length +
                    " before padding), so the long module folders under a short modules folder were not exercised apart from the long one's case");
            else
                ok &= Check(sb, "longpath-removal: WITNESS the modules folder above them measured under 260 characters (" + root.Length + ")",
                    root.Length < 260);
            string there = Outcome(() => ModuleRemovalTarget.FolderThere(root, present));
            string notThere = Outcome(() => ModuleRemovalTarget.FolderThere(root, absent));
            ok &= Check(sb, "longpath-removal: FolderThere answers true for a module folder present past 260 characters and false for one absent (" +
                there + "; " + notThere + ")", there == "true" && notThere == "false");

            // The same answers through the launch (ReconcilePlacement): a placement intent beside its own marker for each folder.
            // The folder there keeps its placement; for the one absent, the uninstall the placement cancelled goes back on the list.
            string data = Path.Combine(test, "data"), stage = Path.Combine(test, "stage");
            string placedMarker = Path.Combine(test, "placed.txt"), lostMarker = Path.Combine(test, "lost.txt");
            string placedIntent = ModuleRemovalTarget.PlacementPath(Path.GetFullPath(placedMarker), present);
            string lostIntent = ModuleRemovalTarget.PlacementPath(Path.GetFullPath(lostMarker), absent);
            File.WriteAllLines(placedIntent, new[] { present });
            File.WriteAllLines(lostIntent, new[] { absent });
            var placedLog = new List<string>();
            var lostLog = new List<string>();
            string placed = Outcome(delegate
            {
                PendingModuleRemovals.ProcessPending(root, placedMarker, data, stage, placedLog.Add);
                PendingModuleRemovals.ProcessPending(root, lostMarker, data, stage, lostLog.Add);
                return !File.Exists(placedIntent) && Directory.Exists(install) && !File.Exists(lostIntent) &&
                    File.Exists(lostMarker) && string.Join(",", File.ReadAllLines(lostMarker)) == absent &&
                    placedLog.Exists(line => line.Contains("was placed before the app stopped", StringComparison.Ordinal)) &&
                    lostLog.Exists(line => line.Contains("is back on the list of uninstalls", StringComparison.Ordinal));
            });
            ok &= Check(sb, "longpath-removal: the launch settles a placement past 260 characters by what is there (" + placed + "; " +
                string.Join(" / ", placedLog) + " / " + string.Join(" / ", lostLog) + ")", placed == "true");

            string opened = Outcome(delegate
            {
                using (var handle = ModuleRemovalTarget.OpenDirectory(install, false)) return !handle.IsInvalid;
            });
            ok &= Check(sb, "longpath-removal: OpenDirectory opens a module folder past 260 characters (" + opened + ")", opened == "true");

            string marker = Path.Combine(test, "queue.txt");
            PendingModuleRemovals.MarkForRemoval(present, marker);
            var removed = new List<string>();
            var reported = new List<string>();
            string removal = Outcome(delegate
            {
                IReadOnlyList<string> pending = PendingModuleRemovals.ProcessPending(root, marker, data, stage, null, removed,
                    (id, message) => reported.Add(message));
                return pending.Count == 0 && removed.Count == 1 && removed[0] == present && !Directory.Exists(install) && reported.Count == 0;
            });
            ok &= Check(sb, "longpath-removal: the uninstall removes a module folder past 260 characters (" + removal +
                (reported.Count != 0 ? "; " + string.Join(" / ", reported) : "") + ")", removal == "true");

            string deepRoot = Directory.CreateDirectory(PaddedPath(Path.Combine(test, "b"), 300)).FullName;
            ok &= Check(sb, "longpath-removal: WITNESS a modules folder measured past 260 characters (" + deepRoot.Length + ")", deepRoot.Length > 260);
            InstallRemovalFixture(deepRoot, present);
            string deepMarker = Path.Combine(test, "deep.txt");
            PendingModuleRemovals.MarkForRemoval(present, deepMarker);
            var deepRemoved = new List<string>();
            var deepReported = new List<string>();
            string deepRemoval = Outcome(delegate
            {
                IReadOnlyList<string> pending = PendingModuleRemovals.ProcessPending(deepRoot, deepMarker, data, stage, null, deepRemoved,
                    (id, message) => deepReported.Add(message));
                return pending.Count == 0 && deepRemoved.Count == 1 && !Directory.Exists(Path.Combine(deepRoot, present)) &&
                    deepReported.Count == 0;
            });
            ok &= Check(sb, "longpath-removal: the uninstall removes a module under a modules folder itself past 260 characters (" + deepRemoval +
                (deepReported.Count != 0 ? "; " + string.Join(" / ", deepReported) : "") + ")", deepRemoval == "true");
            return ok;
        }

        // ==== marathon-1201 lane modfix-1207 (N-modules-* entries filed by audit-1207) ====

        /// <summary>
        /// N-modules-consent-update-assurance-01: both consent questions ended the sentence about names this app cannot name
        /// with "updating the app names it" (or "them"), though the builders know only a count, and the catalog can name a flag
        /// before any released host defines it. REAL ENTRIES (round 2): a catalog parsed by RemoteCatalogClient.Parse with one entry
        /// declaring one permission name no host defines and another declaring two different ones, no known flag in either;
        /// each entry goes through the pane's own arguments into the update question (NewlyRequested against nothing admitted,
        /// UnknownToDisclose) and the reinstall question. One label per question and count, and each question must be EXACTLY
        /// its count, what this version cannot say, and the question: a sentence added anywhere, a promise that a newer release
        /// identifies the permissions included, fails it, where round 1's list of forbidden words did not.
        /// </summary>
        private static bool ConsentPromisesNoUpdate(StringBuilder sb)
        {
            bool ok = true;
            try
            {
                Func<string, string, string, string> entry = (id, name, permissions) =>
                    "{ \"id\": \"" + id + "\", \"name\": \"" + name + "\", \"version\": \"1.0\", \"url\": " +
                    "\"https://raw.githubusercontent.com/bigfnj/desktop-ai-companion/master/modules-dist/" + id + ".zip\", \"sha256\": \"" +
                    new string('a', 64) + "\", \"bytes\": 10, \"permissions\": \"" + permissions + "\" }";
                RemoteCatalog catalog = RemoteCatalogClient.Parse("{ \"version\": 1, \"companions\": [], \"packs\": [], \"modules\": [ " +
                    entry("onename", "OneName", "FromAFutureHost") + ", " + entry("twonames", "TwoNames", "FromAFutureHost, AlsoNew") + " ] }");
                string nl = Environment.NewLine;
                foreach (int n in new[] { 1, 2 })
                {
                    CatalogModule module = catalog.Modules.Find(m => m.Id == (n == 1 ? "onename" : "twonames"));
                    bool parsed = module != null && catalog.Rejected.Count == 0 && module.Permissions == ModulePermissions.None && module.UnknownPermissions == n;
                    string build = (n == 1 ? "OneName" : "TwoNames") + " v1.0";
                    string count = n == 1 ? "1 permission this version of the app cannot name" : "2 permissions this version of the app cannot name";
                    string cannotSay = n == 1 ? "This version of the app cannot say what the one it cannot name allows"
                                              : "This version of the app cannot say what the ones it cannot name allow";
                    string pronoun = n == 1 ? "it" : "them";
                    string update = module == null ? "(no entry)" : ModulePermissionConsent.PromptText(module.Name, module.Version,
                        ModulePermissionConsent.NewlyRequested(ModulePermissions.None, module.Permissions),
                        ModulePermissionConsent.UnknownToDisclose(module.UnknownPermissions));
                    string expectedUpdate = build + " declares permissions this version of the app cannot name:" + nl + nl + "    " + count + nl + nl +
                        cannotSay + ", or whether the installed copy already had " + pronoun + ", so it asks about " + pronoun + " at every update. Update anyway?";
                    ok &= Check(sb, "modfix-consent: the update question for a catalog entry declaring " + (n == 1 ? "one unknown permission" : "two unknown permissions") +
                        " is exactly its count, what this version cannot say and the question (parsed " + parsed + "; " + update.Replace(nl, " | ") + ")",
                        parsed && update == expectedUpdate);
                    string reinstall = module == null ? "(no entry)" : ModulePermissionConsent.ReinstallPromptText(module.Name, module.Version,
                        module.Permissions, module.UnknownPermissions);
                    string expectedReinstall = "Reinstall puts the catalog's " + build + " in place of the copy that failed to load. It declares:" + nl + nl +
                        "    " + count + nl + nl + cannotSay + ". Reinstall?";
                    ok &= Check(sb, "modfix-consent: the reinstall question for a catalog entry declaring " + (n == 1 ? "one unknown permission" : "two unknown permissions") +
                        " is exactly its count, what this version cannot say and the question (parsed " + parsed + "; " + reinstall.Replace(nl, " | ") + ")",
                        parsed && reinstall == expectedReinstall);
                }
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (modfix consent): " + ex.GetType().Name + ": " + ex.Message);
            }
            return ok;
        }

        /// <summary>
        /// N-modules-update-failure-uninstall-wording-01: a swap failing with a Windows error other than 2, 3, 5, 32 or 33 was
        /// told on the update's row in the removal formatter's words, "Windows could not verify or finish the uninstall". The
        /// consumer's "swap-in" fault seam throws Win32Exception(21) (ERROR_NOT_READY) and, on a second module, 53 (a network
        /// path): each row notice names the update and its error and never "uninstall". CONTROL: the removal formatter, the
        /// words a failed uninstall's row gets, still names the uninstall for the same 21.
        /// </summary>
        private static bool UpdateFailureNamesTheUpdate(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("modfix-swapword");
            bool ok = true;
            try
            {
                string modulesRoot = Path.Combine(root, "modules"), stagingRoot = Path.Combine(root, "staging");
                // ONE LABEL PER CODE, graded on its own predicates (round 2): the two used to fold into one label that read only
                // whether each summary ended in " ok", which a wrong notice ending in " ok" also did.
                foreach (int code in new[] { 21, 53 })
                {
                    string id = "native" + code;
                    string marker = Path.Combine(root, "marker" + code + ".txt");
                    string install = StageSwapFixture(modulesRoot, stagingRoot, marker, id);
                    var reports = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    int thrown = 0;
                    PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, null, (folder, text) => reports[folder] = text,
                        delegate (string at)
                        {
                            if (at != "swap-in") return null;
                            thrown++;
                            return new System.ComponentModel.Win32Exception(code);
                        });
                    string message;
                    reports.TryGetValue(id, out message);
                    bool one = reports.Count == 1 && message != null;
                    bool namesUpdate = one &&
                        message.StartsWith("The update staged for " + id + " could not be applied at this start: ", StringComparison.Ordinal) &&
                        message.Contains("replacing the module's folder with the update (error " + code + ")") &&
                        message.EndsWith(" It stays staged, and the next start tries again.", StringComparison.Ordinal);
                    bool noUninstall = one && message.IndexOf("uninstall", StringComparison.OrdinalIgnoreCase) < 0;
                    bool kept = BytesAre(Path.Combine(install, id + ".dll"), "old");
                    ok &= Check(sb, "modfix-swapword: a swap failing with Windows error " + code + " is told on the row as the update's failure, with its error, never as an uninstall (fault hit " +
                        thrown + ", reports " + reports.Count + ", names the update " + namesUpdate + ", no uninstall " + noUninstall + ", kept " + kept + ": " +
                        (message ?? "no report") + ")",
                        thrown == 1 && one && namesUpdate && noUninstall && kept);
                }
                string removal = PendingModuleRemovals.FailureReason(new System.ComponentModel.Win32Exception(21));
                ok &= Check(sb, "modfix-swapword: CONTROL a removal failing with Windows error 21 still names the uninstall (" + removal + ")",
                    removal.Contains("finish the uninstall (error 21)"));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (modfix swap wording): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// N-modules-empty-stage-notice-01: a marked staged update for an installed module whose folder holds no file was
        /// deleted with a log line only, while the sibling with files but no module DLL tells the row. ProcessPending with a
        /// reporter: the installed copy is kept, the folder and the marker go, and exactly one notice, under the module's own
        /// folder key, says the download could not be used and was discarded. CONTROL: an update for a module no longer
        /// installed is still discarded with no notice.
        /// </summary>
        private static bool EmptyStageIsTold(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("modfix-emptystage");
            bool ok = true;
            try
            {
                string modulesRoot = Path.Combine(root, "modules"), stagingRoot = Path.Combine(root, "staging");
                string marker = Path.Combine(root, "pending-module-updates.txt");
                string installed = Directory.CreateDirectory(Path.Combine(modulesRoot, "hollow")).FullName;
                File.WriteAllText(Path.Combine(installed, "hollow.dll"), "old");
                string staged = PendingModuleUpdates.PrepareStagingDirectory("hollow", stagingRoot);
                Directory.CreateDirectory(Path.Combine(staged, "only-a-folder"));
                PendingModuleUpdates.MarkForUpdate("hollow", marker);
                var reported = new List<KeyValuePair<string, string>>();
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, null,
                    (folder, message) => reported.Add(new KeyValuePair<string, string>(folder, message)));
                // The installed copy as BYTES (round 2): ReadAllText decodes, so a byte order mark added in front read as "old".
                bool keptBytes = BytesAre(Path.Combine(installed, "hollow.dll"), "old");
                string got = "dll bytes kept " + keptBytes + ", staged " + (Directory.Exists(staged) ? "kept" : "gone") +
                             ", marker " + (File.Exists(marker) ? "kept" : "gone") + ", reported " + reported.Count +
                             (reported.Count > 0 ? " [" + reported[0].Key + ": " + reported[0].Value + "]" : "");
                ok &= Check(sb, "modfix-emptystage: an empty staged update for an installed module is discarded with exactly one notice on its row (" + got + ")",
                    reported.Count == 1 && reported[0].Key == "hollow" &&
                    reported[0].Value.StartsWith("The update downloaded for hollow held no files", StringComparison.Ordinal) &&
                    reported[0].Value.Contains("it was discarded and the installed copy kept") &&
                    keptBytes && !Directory.Exists(staged) && !File.Exists(marker));
                string bommed = Path.Combine(root, "bom-old.dll");
                File.WriteAllText(bommed, "old", new UTF8Encoding(true));
                ok &= Check(sb, "modfix-emptystage: WITNESS the byte check refuses \"old\" behind a UTF-8 byte order mark that a text read accepts (bytes " +
                    new FileInfo(bommed).Length + ", text \"" + ReadOr(bommed) + "\")",
                    !BytesAre(bommed, "old") && ReadOr(bommed) == "old" && new FileInfo(bommed).Length == 6);

                string orphan = PendingModuleUpdates.PrepareStagingDirectory("departed", stagingRoot);
                File.WriteAllText(Path.Combine(orphan, "departed.dll"), "new");
                PendingModuleUpdates.MarkForUpdate("departed", marker);
                var orphanReports = new List<string>();
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, null, (folder, text) => orphanReports.Add(folder));
                ok &= Check(sb, "modfix-emptystage: CONTROL an update for a module no longer installed is discarded with no notice (reported " +
                    orphanReports.Count + ")",
                    // The discarded payload's own deletion is F353's label ("a discarded payload's staging folder is removed"),
                    // so it is not asserted again here: one mutant, one owner (measured, lanes/modfix-claude/runs/m4).
                    orphanReports.Count == 0 && !Directory.Exists(Path.Combine(modulesRoot, "departed")) && !File.Exists(marker));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (modfix empty stage): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// N-modules-revocation-log-early-01: at start CompleteRevocations logged "claude-code-signin answer forgotten ('X' was
        /// uninstalled)" before the grants write was known to have succeeded, and also when X's removal failed that start and
        /// its folder is still there. Each fixture seeds an Allow for the id, so the forget has an answer to take. (1) The
        /// module's DLL held so its removal fails after the revocation is recorded: the start's log says the uninstall is still
        /// pending and never that it was uninstalled. (2) grants.json readable but not replaceable: the read succeeds (the
        /// grant is still recorded and no "could not be read" line), the log has no forget line for the id and has the
        /// existing "could not be forgotten now (the grants record could not be written)" line. CONTROL: a healthy removal and
        /// write log the forget once, as uninstalled.
        /// </summary>
        private static bool RevocationLogWaitsForTheTruth(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("modfix-revlog");
            bool ok = true;
            try
            {
                Func<List<string>, string, int> forgets = delegate (List<string> log, string id)
                {
                    return log.FindAll(line => line.StartsWith("credentials: claude-code-signin answer forgotten", StringComparison.Ordinal) &&
                        line.Contains("'" + id + "'")).Count;
                };

                // (1) THE REMOVAL FAILS after the revocation is recorded: the module's DLL is held with no sharing.
                var pending = new RemovalGrantFixture(root, "removal-fails");
                bool grantedPending = pending.InstallGrantAndMark("aibrain");
                using (new FileStream(Path.Combine(pending.Modules, "aibrain", "aibrain.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
                    pending.Start();
                bool stillThere = Directory.Exists(Path.Combine(pending.Modules, "aibrain")) && PendingModuleRemovals.IsMarked("aibrain", pending.Marker);
                bool saidPending = pending.Log.Exists(line => line.StartsWith("aibrain was not removed: ", StringComparison.Ordinal) &&
                                                             line.EndsWith("The uninstall stays marked for the next start.", StringComparison.Ordinal)) &&
                                   pending.Log.Exists(line => line.StartsWith("credentials: claude-code-signin answer forgotten for 'aibrain'", StringComparison.Ordinal) &&
                                                             line.Contains("its uninstall is still pending"));
                bool saidUninstalled = pending.Log.Exists(line => line.Contains("'aibrain' was uninstalled"));
                ok &= Check(sb, "modfix-revlog: a start whose removal failed after the revocation was recorded logs the uninstall as still pending, never as uninstalled (granted " +
                    grantedPending + ", still there " + stillThere + ", said pending " + saidPending + ", said uninstalled " + saidUninstalled + "; " +
                    string.Join(" / ", pending.Log) + ")",
                    grantedPending && stillThere && saidPending && !saidUninstalled && forgets(pending.Log, "aibrain") == 1);

                // (2) THE GRANTS WRITE FAILS: grants.json can be read and not replaced through the start.
                var unwritten = new RemovalGrantFixture(root, "write-fails");
                bool grantedUnwritten = unwritten.InstallGrantAndMark("aibrain");
                using (new FileStream(unwritten.GrantsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    unwritten.Start();
                bool readOk = HostCredentialStore.IsGrantRecordedForSelfTest(unwritten.Grants, "aibrain") == true &&
                              !unwritten.Log.Exists(line => line.Contains("could not be forgotten now (the grants record could not be read)"));
                bool saidWriteFailed = unwritten.Log.Exists(line => line.Contains("aibrain") &&
                    line.Contains("could not be forgotten now (the grants record could not be written)"));
                ok &= Check(sb, "modfix-revlog: a forget whose grants write failed logs no forget line, only that it could not be forgotten now (granted " +
                    grantedUnwritten + ", read " + readOk + ", said write failed " + saidWriteFailed + ", forget lines " + forgets(unwritten.Log, "aibrain") + "; " +
                    string.Join(" / ", unwritten.Log) + ")",
                    grantedUnwritten && readOk && saidWriteFailed && forgets(unwritten.Log, "aibrain") == 0 &&
                    !Directory.Exists(Path.Combine(unwritten.Modules, "aibrain")));

                // CONTROL: a healthy removal and write.
                var healthy = new RemovalGrantFixture(root, "healthy");
                bool grantedHealthy = healthy.InstallGrantAndMark("aibrain");
                healthy.Start();
                ok &= Check(sb, "modfix-revlog: CONTROL a healthy removal and write log the forget once, as uninstalled (granted " + grantedHealthy +
                    ", forget lines " + forgets(healthy.Log, "aibrain") + ")",
                    grantedHealthy && forgets(healthy.Log, "aibrain") == 1 &&
                    healthy.Log.Exists(line => line == "credentials: claude-code-signin answer forgotten ('aibrain' was uninstalled)") &&
                    HostCredentialStore.IsGrantRecordedForSelfTest(healthy.Grants, "aibrain") == false);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (modfix revocation log): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// N-modules-revocation-log-early-01, round 2: every start finishes the revocations an earlier start recorded, also when
        /// it never read the removal marker under its lease, and that start's forget said "'X' was uninstalled" while X's
        /// folder and its mark were still there. Each fixture: X installed, allowed and marked, and a revocation of X an earlier
        /// start recorded and removed nothing after. Then a start that never reads the marker: (a) unreadable at the probe,
        /// (b) its lease file held by another holder (contended, a 10-second wait), (c) its lease not to be had (the lease
        /// path a folder), (d) unreadable under the lease. Each forgets the answer, logs exactly the line that says it cannot
        /// tell whether the uninstall finished, and claims neither an uninstall done nor one pending. CONTROL: a start that
        /// read the marker with no line left for X (an earlier start removed it, its forget could not be written) says only
        /// that this start saw no pending uninstall naming X, never that this start uninstalled it (round 3 wording).
        /// </summary>
        private static bool RevocationLogWithoutTheMarker(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("modfix-revlog2");
            bool ok = true;
            try
            {
                const string unknown = "credentials: claude-code-signin answer forgotten for 'aibrain'; this start could not read the list of uninstalls, so it does not say whether that uninstall finished";
                Func<string, string, Action<RemovalGrantFixture>, string> run = delegate (string name, string causeLine, Action<RemovalGrantFixture> start)
                {
                    var f = new RemovalGrantFixture(root, name);
                    bool granted = f.InstallGrantAndMark("aibrain");
                    bool recorded = HostCredentialStore.RecordRevocations(f.Grants, new[] { "aibrain" }, null) && f.Revocations() == 1;
                    start(f);
                    bool cause = f.Log.Exists(line => line.StartsWith(causeLine, StringComparison.Ordinal));
                    bool stillThere = Directory.Exists(Path.Combine(f.Modules, "aibrain")) && PendingModuleRemovals.IsMarked("aibrain", f.Marker);
                    bool forgot = HostCredentialStore.IsGrantRecordedForSelfTest(f.Grants, "aibrain") == false;
                    int unknownLines = f.Log.FindAll(line => line == unknown).Count;
                    bool claimed = f.Log.Exists(line => line.StartsWith("credentials: claude-code-signin answer forgotten", StringComparison.Ordinal) && line != unknown);
                    return "granted " + granted + ", recorded " + recorded + ", cause " + cause + ", still there " + stillThere + ", forgot " +
                        forgot + ", unknown lines " + unknownLines + ", claimed " + claimed + (claimed || unknownLines != 1 ? "; " + string.Join(" / ", f.Log) : "");
                };
                const string truthful = "granted True, recorded True, cause True, still there True, forgot True, unknown lines 1, claimed False";

                string unreadable = run("unreadable", "the removal marker could not be read", delegate (RemovalGrantFixture f)
                {
                    using (new FileStream(f.Marker, FileMode.Open, FileAccess.Read, FileShare.Write)) f.Start();
                });
                ok &= Check(sb, "modfix-revlog: (a) a start that cannot read the removal marker forgets an earlier revocation's answer without claiming the uninstall (" +
                    unreadable + ")", unreadable == truthful);

                string contended = run("contended", "another copy of the app holds the removal marker", delegate (RemovalGrantFixture f)
                {
                    using (new FileStream(f.Marker + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) f.Start();
                });
                ok &= Check(sb, "modfix-revlog: (b) a start whose removal marker lease another holder has forgets an earlier revocation's answer without claiming the uninstall (" +
                    contended + ")", contended == truthful);

                string unavailable = run("unavailable", "the removal marker's lock could not be taken", delegate (RemovalGrantFixture f)
                {
                    string lockPath = f.Marker + ".lock";
                    File.Delete(lockPath);   // the lease file the mark left behind; a folder takes its place
                    Directory.CreateDirectory(lockPath);
                    try { f.Start(); }
                    finally { Directory.Delete(lockPath); }
                });
                ok &= Check(sb, "modfix-revlog: (c) a start whose removal marker lease cannot be had forgets an earlier revocation's answer without claiming the uninstall (" +
                    unavailable + ")", unavailable == truthful);

                FileStream lateHold = null;
                string underLease = run("under-lease", "the removal marker could not be read", delegate (RemovalGrantFixture f)
                {
                    PendingModuleRemovals.UnderLaunchLeaseForSelfTest = path =>
                        lateHold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Write);
                    try { f.Start(); }
                    finally
                    {
                        PendingModuleRemovals.UnderLaunchLeaseForSelfTest = null;
                        if (lateHold != null) lateHold.Dispose();
                    }
                });
                ok &= Check(sb, "modfix-revlog: (d) a start whose removal marker turns unreadable under its lease forgets an earlier revocation's answer without claiming the uninstall (held " +
                    (lateHold != null) + "; " + underLease + ")", lateHold != null && underLease == truthful);

                // CONTROL: the marker read, no line left for the id, its folder gone at an earlier start.
                var earlier = new RemovalGrantFixture(root, "removed-earlier");
                bool grantedEarlier = earlier.InstallGrantAndMark("aibrain");
                using (new FileStream(earlier.GrantsFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    earlier.Start();
                bool removedEarlier = !Directory.Exists(Path.Combine(earlier.Modules, "aibrain")) && !PendingModuleRemovals.IsMarked("aibrain", earlier.Marker);
                earlier.Log.Clear();
                earlier.Start();
                const string noLonger = "credentials: claude-code-signin answer forgotten for 'aibrain'; this start saw no pending uninstall naming this id";
                ok &= Check(sb, "modfix-revlog: CONTROL a start that read the marker with no line left for an id removed earlier says only that it saw no pending uninstall naming the id (granted " +
                    grantedEarlier + ", removed earlier " + removedEarlier + "; " + string.Join(" / ", earlier.Log) + ")",
                    grantedEarlier && removedEarlier && earlier.Log.FindAll(line => line == noLonger).Count == 1 &&
                    !earlier.Log.Exists(line => line.StartsWith("credentials: claude-code-signin answer forgotten", StringComparison.Ordinal) && line != noLonger) &&
                    HostCredentialStore.IsGrantRecordedForSelfTest(earlier.Grants, "aibrain") == false);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (modfix revocation log without the marker): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                PendingModuleRemovals.UnderLaunchLeaseForSelfTest = null;
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// N-modules-update-requeue-inplace-01: when some swaps failed at a launch, the update marker was rewritten IN PLACE with
        /// only the unfinished ids, so a write cut off after the truncating open left an empty or short marker that the next
        /// launch read as the whole queue: a lost id got no retry and no notice, and its payload was swept once over an hour
        /// old. Three marked ids, one that swaps and two that fail on held files, with the requeue write failed once its new
        /// file is open ("requeue-marker"): (1) the fault fired inside the requeue write; (2) the marker is byte for byte the
        /// one before the launch, and the next launch, with the holds released and both staged folders aged past
        /// AbandonedStagingAge, applies both and sweeps neither payload; (3) the already-swapped id left in that marker is
        /// skipped harmlessly. CONTROL: one of two swaps failing, with no fault, leaves a marker naming exactly that one.
        /// </summary>
        private static bool RequeueReplacesTheMarker(StringBuilder sb)
        {
            string root = SelfTestScratch.Create("modfix-requeue");
            bool ok = true;
            try
            {
                string modulesRoot = Path.Combine(root, "modules"), stagingRoot = Path.Combine(root, "staging");
                string marker = Path.Combine(root, "pending-module-updates.txt");
                string done = StageSwapFixture(modulesRoot, stagingRoot, marker, "swaps");
                string held1 = StageSwapFixture(modulesRoot, stagingRoot, marker, "heldone");
                string held2 = StageSwapFixture(modulesRoot, stagingRoot, marker, "heldtwo");
                byte[] before = File.ReadAllBytes(marker);
                int hits = 0;
                var firstLog = new List<string>();
                using (new FileStream(Path.Combine(held1, "heldone.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
                using (new FileStream(Path.Combine(held2, "heldtwo.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
                    PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, firstLog.Add, null, delegate (string at)
                    {
                        if (at != "requeue-marker") return null;
                        hits++;
                        return new IOException("the requeue write is cut off for the test");
                    });
                ok &= Check(sb, "modfix-requeue: WITNESS the fault fired inside the launch's requeue write (hits " + hits + "; swapped " +
                    ReadOr(Path.Combine(done, "swaps.dll")) + "; " + string.Join(" / ", firstLog) + ")",
                    hits == 1 && ReadOr(Path.Combine(done, "swaps.dll")) == "new" &&
                    firstLog.Exists(line => line.StartsWith("could not rewrite the update marker: ", StringComparison.Ordinal)));
                byte[] after = File.Exists(marker) ? File.ReadAllBytes(marker) : new byte[0];
                bool whole = after.Length == before.Length && after.Length > 0;
                for (int i = 0; whole && i < after.Length; i++) whole = after[i] == before[i];
                DateTime old = DateTime.UtcNow - PendingModuleUpdates.AbandonedStagingAge - TimeSpan.FromHours(1);
                foreach (string id in new[] { "heldone", "heldtwo" })
                {
                    string staged = PendingModuleUpdates.StagedDirectory(id, stagingRoot);
                    if (Directory.Exists(staged)) Directory.SetLastWriteTimeUtc(staged, old);
                }
                var nextLog = new List<string>();
                PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, marker, nextLog.Add, null);
                string next = "marker kept whole " + whole + ", heldone " + ReadOr(Path.Combine(held1, "heldone.dll")) + ", heldtwo " +
                    ReadOr(Path.Combine(held2, "heldtwo.dll")) + ", swept " + nextLog.Exists(line => line.StartsWith("removed an abandoned staging folder", StringComparison.Ordinal)) +
                    ", marker " + (File.Exists(marker) ? "kept" : "gone");
                // (2) and (3) in one label: the swapped id's harmless skip is read from the very marker (2) keeps, so a mutant
                // that empties the marker fails both together, and one label owns it.
                bool skipped = ReadOr(Path.Combine(done, "swaps.dll")) == "new" &&
                    nextLog.Exists(line => line == "update for 'swaps' had no staged payload; skipped");
                ok &= Check(sb, "modfix-requeue: a requeue write cut off leaves the marker whole, and the next launch applies both failed updates, sweeps neither and skips the one already swapped (" +
                    next + ", swapped id skipped " + skipped + "; " + string.Join(" / ", nextLog) + ")",
                    next == "marker kept whole True, heldone new, heldtwo new, swept False, marker gone" && skipped);

                // CONTROL: one of two swaps fails and nothing is faulted: the marker names exactly that one.
                string controlMarker = Path.Combine(root, "control.txt");
                StageSwapFixture(modulesRoot, stagingRoot, controlMarker, "fine");
                string stuck = StageSwapFixture(modulesRoot, stagingRoot, controlMarker, "stuck");
                using (new FileStream(Path.Combine(stuck, "stuck.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
                    PendingModuleUpdates.ProcessPending(modulesRoot, stagingRoot, controlMarker, null, null);
                string remaining = File.Exists(controlMarker) ? string.Join(",", File.ReadAllLines(controlMarker)) : "gone";
                ok &= Check(sb, "modfix-requeue: CONTROL one of two swaps failing leaves a marker naming exactly that one (" + remaining + ")",
                    remaining == "stuck");
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (modfix requeue): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// N-modules-long-folder-suffix-01, part (b), the uninstall: cleanup after a removal built "&lt;folder&gt;.replaced",
        /// ".staged" and ".superseded" through ModuleUpdateDirectories.Child, which refuses a name over 255 characters, so a
        /// module folder of 245 to 255 characters was removed and then its line and receipt kept with "its cleanup could not
        /// finish", and every later start removed the module's data folder again, a reinstall's included.
        /// A REAL MODULE AND ITS REAL SETTINGS (round 2): the bundled TestModule's files copied into a 245-character and a
        /// 255-character folder under a shallow private root, the identity the loader admits it under from that folder, a
        /// setting saved through CompanionHost.GetSettings for that identity (its settings file under the data root this
        /// self-test isolated at its start), and the removal run with that data root, the production default. The first
        /// start clears the folder, the settings, the marker line and the receipt, and the second reports nothing; then the
        /// same module installed again under its short folder, admitted again, with a setting saved the same way, keeps it
        /// through a further start. CONTROL: a 244-character folder's ".superseded" sibling (255 characters) is still deleted.
        /// </summary>
        private static bool LongFolderUninstallCleanup(StringBuilder sb, string expectedDataRoot)
        {
            // THE DATA ROOT FIRST (round 3, Codex G): the removals below delete settings under AppPaths.DataRoot, which a
            // process that touched AppPaths before this self-test bound elsewhere. Checked against the root this run made
            // before anything is created or deleted; a mismatch fails here by name and the case does nothing else.
            bool own = AppPaths.IsDataRootOverridden && SamePath(AppPaths.DataRoot, expectedDataRoot);
            if (!Check(sb, "modfix-longname: the data root this case deletes under is the scratch root this run made, checked before anything is created or deleted (expected " +
                    (expectedDataRoot ?? "none") + ", data root " + AppPaths.DataRoot + ")", own))
                return false;
            string root = SelfTestScratch.Create("modfix-longname");
            bool ok = true;
            try
            {
                string bundled = Path.Combine(AppContext.BaseDirectory, "modules", "testmodule");
                string dataRoot = Path.Combine(AppPaths.DataRoot, "modules");
                bool ready = Directory.Exists(bundled) && AppPaths.IsDataRootOverridden;
                ok &= Check(sb, "modfix-longname: WITNESS the bundled test module is here to install and this run's data root is its own (module " +
                    Directory.Exists(bundled) + ", data root isolated " + AppPaths.IsDataRootOverridden + ")", ready);
                if (!ready) return false;
                var outcomes = new Dictionary<int, string>();
                var keptData = new List<string>();
                string admittedLong = null;
                foreach (int length in new[] { 245, 255 })
                {
                    string home = Directory.CreateDirectory(Path.Combine(root, "u" + length)).FullName;
                    string modules = Path.Combine(home, "m"), stage = Directory.CreateDirectory(Path.Combine(home, "s")).FullName;
                    string marker = Path.Combine(home, "removals.txt");
                    string alias = new string('l', length);
                    string install = Path.Combine(modules, alias);
                    SelfTestScratch.CopyTree(bundled, install);
                    bool released;
                    string admitted = AdmitAndRelease(modules, alias, out released);
                    admittedLong = admitted ?? admittedLong;
                    string settingsFile = admitted == null ? null : SaveSentinel(admitted, "installed " + length);
                    bool saved = settingsFile != null && File.Exists(settingsFile) && ReadSentinel(admitted) == "installed " + length;
                    PendingModuleRemovals.MarkForRemoval(alias, admitted ?? "", marker);
                    var firstReports = new List<string>();
                    PendingModuleRemovals.ProcessPending(modules, marker, dataRoot, stage, null, null, (folder, message) => firstReports.Add(message));
                    string cleared = "admitted " + (admitted ?? "none") + ", released " + released + ", saved " + saved + ", folder " + Directory.Exists(install) +
                        ", settings " + (settingsFile != null && File.Exists(settingsFile)) + ", marked " + PendingModuleRemovals.IsMarked(alias, marker) +
                        ", receipt " + File.Exists(ModuleRemovalTarget.ReceiptPath(marker, alias)) + ", reports " + firstReports.Count;
                    var secondReports = new List<string>();
                    PendingModuleRemovals.ProcessPending(modules, marker, dataRoot, stage, null, null, (folder, message) => secondReports.Add(message));
                    outcomes[length] = cleared + "; second start reports " + secondReports.Count +
                        (firstReports.Count + secondReports.Count > 0 ? " [" + string.Join(" / ", firstReports) + " / " + string.Join(" / ", secondReports) + "]" : "");

                    // (3) The same module installed again under its short folder, admitted again, a setting saved through the
                    // host: a further start keeps it. The stuck line deleted that settings folder at every start.
                    SelfTestScratch.CopyTree(bundled, Path.Combine(modules, "testmodule"));
                    bool releasedAgain;
                    string again = AdmitAndRelease(modules, "testmodule", out releasedAgain);
                    if (again != null) SaveSentinel(again, "reinstalled " + length);
                    PendingModuleRemovals.ProcessPending(modules, marker, dataRoot, stage, null, null, null);
                    keptData.Add(length + " " + (again ?? "none") + " " + (again == null ? "missing" : ReadSentinel(again)));
                }
                const string clean = "admitted testmodule, released True, saved True, folder False, settings False, marked False, receipt False, reports 0; second start reports 0";
                ok &= Check(sb, "modfix-longname: a 245-character module folder's uninstall clears its folder, marker line and receipt at the first start, and the next start reports nothing (" +
                    outcomes[245] + ")", outcomes[245] == clean);
                ok &= Check(sb, "modfix-longname: a 255-character module folder's uninstall clears its folder, marker line and receipt at the first start, and the next start reports nothing (" +
                    outcomes[255] + ")", outcomes[255] == clean);
                ok &= Check(sb, "modfix-longname: the same identity installed again under a short folder keeps its data file through a further start (" +
                    string.Join("; ", keptData) + ")",
                    keptData.Count == 2 && keptData[0] == "245 testmodule reinstalled 245" && keptData[1] == "255 testmodule reinstalled 255");

                // CONTROL: a 244-character folder's ".superseded" sibling is 255 characters, can exist, and still goes.
                string controlHome = Directory.CreateDirectory(Path.Combine(root, "u244")).FullName;
                string controlModules = Path.Combine(controlHome, "m"), controlStage = Path.Combine(controlHome, "s");
                string controlMarker = Path.Combine(controlHome, "removals.txt");
                string shorter = new string('l', 244);
                string controlInstall = Path.Combine(controlModules, shorter);
                SelfTestScratch.CopyTree(bundled, controlInstall);
                string aside = Directory.CreateDirectory(Path.Combine(controlStage, shorter + ".superseded")).FullName;
                SelfTestScratch.CopyTree(bundled, aside);
                PendingModuleRemovals.MarkForRemoval(shorter, admittedLong ?? "", controlMarker);
                var controlReports = new List<string>();
                PendingModuleRemovals.ProcessPending(controlModules, controlMarker, dataRoot, controlStage, null, null, (folder, message) => controlReports.Add(message));
                ok &= Check(sb, "modfix-longname: CONTROL a 244-character folder's .superseded sibling (" + Path.GetFileName(aside).Length +
                    " characters) is still deleted with its uninstall (sibling " + (Directory.Exists(aside) ? "kept" : "gone") + ", reports " + controlReports.Count + ")",
                    Path.GetFileName(aside).Length == 255 && !Directory.Exists(aside) && !Directory.Exists(controlInstall) && controlReports.Count == 0 &&
                    !PendingModuleRemovals.IsMarked(shorter, controlMarker));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("EXC (modfix long folder uninstall): " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                string releaseDetail;
                if (!SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>WITNESS for the data-root check above (round 3): the same case handed a root this run did not make fails
        /// that check by name and stops there, so it makes, admits, saves and removes nothing. Its lines go to a buffer of
        /// its own, read here, so the refusal it is meant to produce is not a FAIL of this run.</summary>
        private static bool LongFolderUninstallRefusesAForeignRoot(StringBuilder sb, string expectedDataRoot)
        {
            var inner = new StringBuilder();
            bool ran;
            try { ran = LongFolderUninstallCleanup(inner, (expectedDataRoot ?? "") + "-not-this-run"); }
            catch (Exception ex) { ran = true; inner.AppendLine("EXC: " + ex.GetType().Name + ": " + ex.Message); }
            string[] lines = inner.ToString().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return Check(sb, "modfix-longname: WITNESS a root this run did not make fails the data-root check by name and the case does nothing else (returned " +
                // The inner verdict words are spelled out, so no "FAIL: " sits inside this run's own report as text.
                ran + ", lines " + lines.Length + ": " + string.Join(" / ", lines).Replace("FAIL: ", "failed: ").Replace("PASS: ", "passed: ") + ")",
                !ran && lines.Length == 1 && lines[0].StartsWith("FAIL: modfix-longname: the data root this case deletes under is the scratch root this run made", StringComparison.Ordinal));
        }

        private static bool LongFolderUpdates(StringBuilder sb, string scratch, string bundled, string privateData)
        {
            if (!AppPaths.IsDataRootOverridden || !SamePath(privateData, AppPaths.DataRoot))
                return Check(sb, "long alias fixtures require the module-host data override", false);
            string root = Directory.CreateDirectory(Path.Combine(scratch, "ml")).FullName;
            string dll = Path.Combine(bundled, "TestModule.dll");
            bool ok = WpfOptionsSelfTest.LongFolderUpdates(sb, root, dll);
            void Run(string label, Action exercise)
            {
                try { exercise(); }
                catch (Exception ex)
                {
                    sb.AppendLine("  " + label + " " + ex.GetType().Name + ": " + ex.Message);
                    ok &= Check(sb, label, false);
                    return;
                }
                ok &= Check(sb, label, true);
            }
            Run("UPDATE_ALIAS_246_RESTART", () => LongAliasRestart(root, dll, 246, ".prior"));
            Run("UPDATE_ALIAS_244_SUPERSEDED", () => LongAliasRestart(root, dll, 244, ".superseded"));
            Run("UPDATE_ALIAS_245_PUBLICATION", () => LongAliasRollback(root, dll));
            Run("UPDATE_ALIAS_214_LEGACY_ATTEMPT", () =>
            {
                string alias = new string('a', 214);
                string attempt = PendingModuleUpdates.PrepareAttemptDirectory(alias, Path.Combine(root, "legacy"));
                string leaf = Path.GetFileName(attempt);
                RequireAliasResult(Directory.Exists(attempt) && leaf.Length == 255 &&
                    leaf.StartsWith(alias + ".", StringComparison.Ordinal) && leaf.EndsWith(".attempt", StringComparison.Ordinal) &&
                    Guid.TryParseExact(leaf.Substring(215, 32), "N", out _), "expected the original folder, separator and 32-hex nonce");
            });
            // These ownership and nonce checks pass only strings to the publication predicate.
            const string policyNonce = "0123456789abcdef0123456789abcdef";
            string owner = new string('x', 214) + "a";
            Run("UPDATE_ALIAS_COMPACT_OWNER", () =>
            {
                string other = new string('x', 214) + "b";
                string leaf = SyntheticCompactAttempt(owner);
                RequireAliasResult(PendingModuleUpdates.IsAttemptFor(owner.ToUpperInvariant(), leaf), "case-variant owner refused");
                RequireAliasResult(!PendingModuleUpdates.IsAttemptFor(other, leaf), "different owner accepted");
            });
            Run("UPDATE_ALIAS_COMPACT_NONCE_LENGTH", () =>
            {
                RequireAliasResult(PendingModuleUpdates.IsAttemptFor(owner, SyntheticCompactAttempt(owner, policyNonce)),
                    "compact attempt with a 32-digit nonce refused");
                string leaf = SyntheticCompactAttempt(owner, policyNonce + "0");
                RequireAliasResult(!PendingModuleUpdates.IsAttemptFor(owner, leaf), "compact attempt with a 33-digit nonce accepted");
            });
            Run("UPDATE_ALIAS_LEGACY_OWNER", () =>
            {
                string suffix = "." + policyNonce + ".attempt";
                RequireAliasResult(PendingModuleUpdates.IsAttemptFor("demo", "demo" + suffix), "legacy attempt for demo refused");
                RequireAliasResult(!PendingModuleUpdates.IsAttemptFor("demo", "demx" + suffix), "legacy attempt for demx accepted for demo");
            });
            Run("UPDATE_ALIAS_WRONG_OWNER_PUBLICATION", () => LongAliasWrongOwnerPublication(scratch, root));
            Run("UPDATE_ALIAS_DISTINCT_ATTEMPTS", () =>
            {
                string alias = "distinct-attempt-" + new string('q', 198);
                string stage = Path.Combine(root, "later");
                string first = PendingModuleUpdates.PrepareAttemptDirectory(alias, stage);
                string leaf = Path.GetFileName(first);
                RequireAliasResult(leaf.Length == 106 && Guid.TryParseExact(leaf.Substring(66, 32), "N", out _) &&
                    SyntheticCompactAttempt(alias, leaf.Substring(66, 32)) == leaf, "prepared compact attempt has the wrong spelling");
                File.WriteAllText(Path.Combine(first, "payload"), "first");
                string second = PendingModuleUpdates.PrepareAttemptDirectory(alias, stage);
                File.WriteAllText(Path.Combine(second, "payload"), "second");
                RequireAliasResult(!SamePath(first, second) && ReadOr(Path.Combine(first, "payload")) == "first",
                    "preparing the second attempt changed the first");
                string marker = Path.Combine(root, "later.txt");
                PendingModuleUpdates.PublishStaged(alias, first, stage, marker, null);
                RequireAliasResult(!Directory.Exists(first) && ReadOr(Path.Combine(stage, alias + ".staged", "payload")) == "first" &&
                    ReadOr(Path.Combine(second, "payload")) == "second" && HasOnlyAlias(marker, alias), "publication affected the later attempt");
            });
            Run("UPDATE_ALIAS_246_UNINSTALL", () => LongAliasUninstall(root, dll));
            Run("UPDATE_ALIAS_PRIOR_SWEEP", () => LongAliasSweep(scratch, root, new string('p', 246), true));
            Run("UPDATE_ALIAS_UNRELATED_PRIOR", () => LongAliasSweep(scratch, root, new string('n', 244), false));
            Run("UPDATE_ALIAS_PREPARE_LIMIT", () => LongAliasLimit(root, false));
            Run("UPDATE_ALIAS_PUBLISH_LIMIT", () => LongAliasLimit(root, true));
            Run("UPDATE_ALIAS_PUBLISH_BEFORE_REMOVAL_LEASE", () => LongAliasLimitBeforeRemovalLease(scratch, root));
            ok &= LegacyOversizeStarts(sb, root, dll);
            ok &= LegacyOversizeFailures(sb, root, dll);
            return ok;
        }

        /// <summary>
        /// N-modules-legacy-oversize-staged-update-01 (hostfu-1209). A private module home holds two installs from before the
        /// length limit, 247 and 248 units, each with "&lt;folder&gt;.staged" and its marker line, and a normal sibling marked
        /// between them. Two starts: each legacy install keeps its installed and staged bytes and its marker line, is never
        /// swapped, and each start reports the recovery notice once, in words chosen here; the sibling is updated at the first
        /// start and left as updated at the second. Then the user does what the notice says (the folder renamed shorter) and a
        /// third start discards the orphaned payload and each legacy id's marker line (asserted per id: Codex K's review of
        /// 38858375), says nothing, and leaves the renamed install alone.
        /// </summary>
        private static bool LegacyOversizeStarts(StringBuilder sb, string root, string dll)
        {
            string home = Path.Combine(root, "legacy-oversize");
            string modules = Path.Combine(home, "m"), stage = Path.Combine(home, "s"), marker = Path.Combine(home, "q");
            const string sibling = "legacy-sibling";
            string a247 = new string('o', 247), a248 = new string('o', 248);
            var outcome = new Dictionary<int, string>();
            var held = new Dictionary<int, bool>();
            string siblingSaid = "not run";
            bool siblingOk = false;
            try
            {
                foreach (string alias in new[] { a247, a248 })
                {
                    WriteAliasPayload(Path.Combine(modules, alias), dll, "installed " + alias.Length);
                    WriteAliasPayload(Path.Combine(stage, alias + ".staged"), dll, "staged " + alias.Length);
                }
                WriteAliasPayload(Path.Combine(modules, sibling), dll, "old");
                WriteAliasPayload(Path.Combine(stage, sibling + ".staged"), dll, "new");
                File.WriteAllLines(marker, new[] { a247, sibling, a248 });
                string Notice(string alias) => "The update staged for " + alias + " cannot be applied: its folder name is too long for an update (" +
                    alias.Length + " characters, limit 246). The installed copy is unchanged. Close the app, shorten the folder name, start it again, " +
                    "then update the module from the catalog.";
                string Marked() => File.Exists(marker) ? string.Join("|", Array.ConvertAll(File.ReadAllLines(marker), l => l.Length.ToString())) : "no marker";
                bool Kept(string alias) => ReadOr(Path.Combine(modules, alias, "version.txt")) == "installed " + alias.Length &&
                    File.ReadAllBytes(Path.Combine(modules, alias, "TestModule.dll")).AsSpan().SequenceEqual(File.ReadAllBytes(dll)) &&
                    ReadOr(Path.Combine(stage, alias + ".staged", "version.txt")) == "staged " + alias.Length &&
                    File.ReadAllBytes(Path.Combine(stage, alias + ".staged", "TestModule.dll")).AsSpan().SequenceEqual(File.ReadAllBytes(dll));
                bool SiblingUpdated() => ReadOr(Path.Combine(modules, sibling, "version.txt")) == "new" &&
                    !Directory.Exists(Path.Combine(stage, sibling + ".staged")) && !Directory.Exists(Path.Combine(stage, sibling + ".replaced"));
                var starts = new List<List<(string Id, string Message)>>();
                var siblingAfter = new List<bool>();
                var markedAfter = new List<string>();
                var keptAfter = new Dictionary<int, List<bool>> { { 247, new List<bool>() }, { 248, new List<bool>() } };
                for (int start = 0; start < 2; start++)
                {
                    var reports = new List<(string, string)>();
                    PendingModuleUpdates.ProcessPending(modules, stage, marker, null, (id, message) => reports.Add((id, message)));
                    starts.Add(reports);
                    siblingAfter.Add(SiblingUpdated());
                    markedAfter.Add(Marked());
                    keptAfter[247].Add(Kept(a247));
                    keptAfter[248].Add(Kept(a248));
                }
                // The user's recovery: each legacy folder renamed shorter, then a third start.
                foreach (string alias in new[] { a247, a248 })
                    Directory.Move(Path.Combine(modules, alias), Path.Combine(modules, "renamed-" + alias.Length));
                var third = new List<(string Id, string Message)>();
                PendingModuleUpdates.ProcessPending(modules, stage, marker, null, (id, message) => third.Add((id, message)));
                var markedAfterRename = new List<string>(File.Exists(marker) ? File.ReadAllLines(marker) : new string[0]);
                foreach (string alias in new[] { a247, a248 })
                {
                    int w = alias.Length;
                    var said = new List<string>();
                    bool noticed = true;
                    for (int start = 0; start < 2; start++)
                    {
                        List<(string Id, string Message)> mine = starts[start].FindAll(r => r.Id == alias);
                        said.Add(mine.Count == 1 ? mine[0].Message : mine.Count + " report(s)");
                        noticed &= mine.Count == 1 && mine[0].Message == Notice(alias);
                    }
                    bool stillMarked = markedAfter[0] == "247|248" && markedAfter[1] == "247|248";
                    bool recovered = !Directory.Exists(Path.Combine(stage, alias + ".staged")) && !third.Exists(r => r.Id == alias) &&
                        !markedAfterRename.Contains(alias) && ReadOr(Path.Combine(modules, "renamed-" + w, "version.txt")) == "installed " + w;
                    held[w] = noticed && stillMarked && keptAfter[w][0] && keptAfter[w][1] && recovered;
                    outcome[w] = "kept " + keptAfter[w][0] + "/" + keptAfter[w][1] + "; marked (lengths) " + markedAfter[0] + " then " + markedAfter[1] +
                        "; after the rename: staged " + (Directory.Exists(Path.Combine(stage, alias + ".staged")) ? "kept" : "gone") + ", reports " +
                        third.FindAll(r => r.Id == alias).Count + ", still marked " + markedAfterRename.Contains(alias) + ", marker " + Marked() +
                        "; said: " + string.Join(" || ", said);
                }
                siblingOk = siblingAfter[0] && siblingAfter[1] && !starts[0].Exists(r => r.Id == sibling) && !starts[1].Exists(r => r.Id == sibling);
                siblingSaid = "updated " + siblingAfter[0] + "/" + siblingAfter[1] + ", reports " +
                    (starts[0].FindAll(r => r.Id == sibling).Count + starts[1].FindAll(r => r.Id == sibling).Count);
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXC (hostfu-1209 legacy): " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
            bool ok = Check(sb, "hostfu-1209 legacy: L247 a 247-unit folder's update staged before the length limit keeps its installed and staged copies, " +
                "stays marked and is never swapped, each start says why and what to do, and renaming the folder settles it (" + outcome[247] + ")", held[247]);
            ok &= Check(sb, "hostfu-1209 legacy: L248 a 248-unit folder's update staged before the length limit keeps its installed and staged copies, " +
                "stays marked and is never swapped, each start says why and what to do, and renaming the folder settles it (" + outcome[248] + ")", held[248]);
            ok &= Check(sb, "hostfu-1209 legacy: N1 the normal sibling marked between them is updated at the first start and left as updated at the second (" +
                siblingSaid + ")", siblingOk);
            return ok;
        }

        /// <summary>
        /// Codex K's review of 38858375 (N-modules-legacy-oversize-staged-update-01, hostfu-1209): a legacy update whose look
        /// or whose orphan discard fails says what failed, never that the installed copy is unchanged or to rename a folder.
        /// F1: a 248-unit install with its staged payload, the look failed by the applier's own fault seam ("legacy-inspect"):
        /// one notice in words chosen here, the mark kept, both copies' bytes kept. F2: a 247-unit folder already renamed away
        /// (no install under the old name) whose staged payload holds a file open, so its discard fails for real: one notice
        /// naming that failure, the mark and the payload kept; the file let go, the next start discards the payload and the
        /// mark and says nothing.
        /// </summary>
        private static bool LegacyOversizeFailures(StringBuilder sb, string root, string dll)
        {
            const string tail = "). Nothing was moved, and the update stays marked for the next start.";
            string f1 = new string('i', 248), f2 = new string('d', 247);
            string f1Said = "not run", f2Said = "not run";
            bool f1Ok = false, f2Ok = false;
            try
            {
                string home = Path.Combine(root, "legacy-fault-inspect");
                string modules = Path.Combine(home, "m"), stage = Path.Combine(home, "s"), marker = Path.Combine(home, "q");
                WriteAliasPayload(Path.Combine(modules, f1), dll, "installed 248");
                WriteAliasPayload(Path.Combine(stage, f1 + ".staged"), dll, "staged 248");
                File.WriteAllLines(marker, new[] { f1 });
                var reports = new List<(string Id, string Message)>();
                PendingModuleUpdates.ProcessPending(modules, stage, marker, null, (id, message) => reports.Add((id, message)),
                    step => step == "legacy-inspect" ? new IOException("injected inspection fault") : null);
                string expected = "The update staged for " + f1 + " was not applied: the app could not look at its folders (injected inspection fault" + tail;
                bool marked = File.Exists(marker) && string.Join("|", File.ReadAllLines(marker)) == f1;
                bool kept = ReadOr(Path.Combine(modules, f1, "version.txt")) == "installed 248" &&
                    ReadOr(Path.Combine(stage, f1 + ".staged", "version.txt")) == "staged 248" &&
                    File.ReadAllBytes(Path.Combine(stage, f1 + ".staged", "TestModule.dll")).AsSpan().SequenceEqual(File.ReadAllBytes(dll));
                f1Ok = reports.Count == 1 && reports[0].Id == f1 && reports[0].Message == expected && marked && kept;
                f1Said = "marked " + marked + ", kept " + kept + "; " + reports.Count + " report(s): " +
                    string.Join(" || ", reports.ConvertAll(r => r.Message));

                home = Path.Combine(root, "legacy-fault-discard");
                modules = Path.Combine(home, "m"); stage = Path.Combine(home, "s"); marker = Path.Combine(home, "q");
                WriteAliasPayload(Path.Combine(modules, "renamed-d"), dll, "installed 247");
                WriteAliasPayload(Path.Combine(stage, f2 + ".staged"), dll, "staged 247");
                File.WriteAllLines(marker, new[] { f2 });
                var first = new List<(string Id, string Message)>();
                bool heldMarked, heldStaged;
                using (new FileStream(Path.Combine(stage, f2 + ".staged", "TestModule.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    PendingModuleUpdates.ProcessPending(modules, stage, marker, null, (id, message) => first.Add((id, message)));
                    heldMarked = File.Exists(marker) && string.Join("|", File.ReadAllLines(marker)) == f2;
                    heldStaged = Directory.Exists(Path.Combine(stage, f2 + ".staged"));
                }
                var second = new List<(string Id, string Message)>();
                PendingModuleUpdates.ProcessPending(modules, stage, marker, null, (id, message) => second.Add((id, message)));
                var markedAfter = new List<string>(File.Exists(marker) ? File.ReadAllLines(marker) : new string[0]);
                string head = "The update staged for " + f2 + " was not applied: the module is no longer installed under that name, and its staged copy could not be removed (";
                bool noticed = first.Count == 1 && first[0].Id == f2 && first[0].Message.StartsWith(head, StringComparison.Ordinal) &&
                    first[0].Message.EndsWith(tail, StringComparison.Ordinal) && first[0].Message.Length > head.Length + tail.Length;
                bool settled = second.Count == 0 && !markedAfter.Contains(f2) && !Directory.Exists(Path.Combine(stage, f2 + ".staged")) &&
                    ReadOr(Path.Combine(modules, "renamed-d", "version.txt")) == "installed 247";
                f2Ok = noticed && heldMarked && heldStaged && settled;
                f2Said = "held: marked " + heldMarked + ", staged kept " + heldStaged + "; let go: " + second.Count + " report(s), still marked " +
                    markedAfter.Contains(f2) + ", staged " + (Directory.Exists(Path.Combine(stage, f2 + ".staged")) ? "kept" : "gone") + "; said: " +
                    string.Join(" || ", first.ConvertAll(r => r.Message));
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXC (hostfu-1209 legacy faults): " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
            bool ok = Check(sb, "hostfu-1209 legacy: F1 a legacy update whose look fails stays marked with both copies kept, and says what failed, " +
                "never that the installed copy is unchanged or to rename the folder (" + f1Said + ")", f1Ok);
            ok &= Check(sb, "hostfu-1209 legacy: F2 a renamed legacy folder whose staged copy cannot be removed stays marked and says so, never to rename it, " +
                "and once the copy can be removed the next start removes it and the mark (" + f2Said + ")", f2Ok);
            return ok;
        }

        private static void RequireAliasResult(bool condition, string detail)
        {
            if (!condition) throw new InvalidOperationException(detail);
        }

        private static string SyntheticCompactAttempt(string owner, string nonce = "00112233445566778899aabbccddeeff")
        {
            byte[] folded = Encoding.UTF8.GetBytes(owner.ToUpperInvariant());
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(folded)) + ".L" + nonce + ".attempt";
        }

        private static bool HasOnlyAlias(string marker, string alias)
        {
            string[] lines = File.ReadAllLines(marker);
            return lines.Length == 1 && lines[0] == alias;
        }

        private static void WriteAliasPayload(string path, string fixtureDll, string version)
        {
            Directory.CreateDirectory(path);
            File.Copy(fixtureDll, Path.Combine(path, "TestModule.dll"));
            File.WriteAllText(Path.Combine(path, "version.txt"), version);
        }

        private static void LongAliasRestart(string root, string dll, int length, string suffix)
        {
            string home = Path.Combine(root, "start" + length), alias = new string('r', length);
            string modules = Path.Combine(home, "m"), stage = Path.Combine(home, "s"), marker = Path.Combine(home, "q");
            string install = Path.Combine(modules, alias), setAside = Path.Combine(stage, alias + suffix);
            WriteAliasPayload(install, dll, "old");
            ModuleInfo info = AdmitLongAliasAndRelease(modules, alias, out bool released);
            RequireAliasResult(info?.Id == "testmodule" && released, "could not admit and release the installed alias");
            // Never ask the production selector what to seed. This is the layout an interrupted publication left.
            WriteAliasPayload(setAside, dll, "accepted");
            File.WriteAllLines(marker, new[] { alias });
            var log = new List<string>();
            var failures = new List<string>();
            PendingModuleUpdates.ProcessPending(modules, stage, marker, log.Add, (id, error) => failures.Add(error));
            RequireAliasResult(failures.Count == 0 && ReadOr(Path.Combine(install, "version.txt")) == "accepted" &&
                File.ReadAllBytes(Path.Combine(install, "TestModule.dll")).AsSpan().SequenceEqual(File.ReadAllBytes(dll)) &&
                !Directory.Exists(Path.Combine(modules, "testmodule")) && !Directory.Exists(setAside) &&
                !Directory.Exists(Path.Combine(stage, alias + ".staged")) && !Directory.Exists(Path.Combine(stage, alias + ".replaced")) &&
                !File.Exists(marker), "first start: " + string.Join(" / ", log));
            log.Clear();
            PendingModuleUpdates.ProcessPending(modules, stage, marker, log.Add, (id, error) => failures.Add(error));
            RequireAliasResult(log.Count == 0 && failures.Count == 0 && !File.Exists(marker) &&
                ReadOr(Path.Combine(install, "version.txt")) == "accepted", "second start: " + string.Join(" / ", log));
        }

        private static void LongAliasRollback(string root, string dll)
        {
            string home = Path.Combine(root, "pub"), alias = new string('p', 245);
            string modules = Path.Combine(home, "m"), stage = Path.Combine(home, "s"), marker = Path.Combine(home, "q");
            string install = Path.Combine(modules, alias), staged = Path.Combine(stage, alias + ".staged");
            string prior = Path.Combine(stage, alias + ".prior");
            WriteAliasPayload(install, dll, "installed");
            string accepted = PendingModuleUpdates.PrepareAttemptDirectory(alias, stage);
            WriteAliasPayload(accepted, dll, "first");
            PendingModuleUpdates.PublishStaged(alias, accepted, stage, marker, null);
            RequireAliasResult(HasOnlyAlias(marker, alias) && ReadOr(Path.Combine(staged, "version.txt")) == "first",
                "the first publication did not commit its bytes and the full marker");
            string later = PendingModuleUpdates.PrepareAttemptDirectory(alias, stage);
            WriteAliasPayload(later, dll, "second");
            var injected = new IOException("private 245 publication move fault");
            bool sawPrior = false, sawFault = false;
            try
            {
                PendingModuleUpdates.PublishStaged(alias, later, stage, marker, null, step =>
                {
                    if (step != "publish-move") return null;
                    sawPrior = ReadOr(Path.Combine(prior, "version.txt")) == "first";
                    return injected;
                });
            }
            catch (IOException ex) when (ReferenceEquals(ex, injected)) { sawFault = true; }
            RequireAliasResult(sawPrior && sawFault && !Directory.Exists(prior) && HasOnlyAlias(marker, alias) &&
                ReadOr(Path.Combine(staged, "version.txt")) == "first" && ReadOr(Path.Combine(later, "version.txt")) == "second",
                "the failed move did not restore its previous publication");
            var log = new List<string>();
            var failures = new List<string>();
            PendingModuleUpdates.ProcessPending(modules, stage, marker, log.Add, (id, error) => failures.Add(error));
            RequireAliasResult(failures.Count == 0 && ReadOr(Path.Combine(install, "version.txt")) == "first" && !File.Exists(marker) &&
                !Directory.Exists(staged) && !Directory.Exists(prior) && !Directory.Exists(Path.Combine(stage, alias + ".replaced")),
                "restart after rollback: " + string.Join(" / ", log));
        }

        private static void LongAliasUninstall(string root, string dll)
        {
            string home = Path.Combine(root, "remove"), alias = new string('u', 246);
            string modules = Path.Combine(home, "m"), stage = Path.Combine(home, "s"), data = Path.Combine(home, "d");
            string install = Path.Combine(modules, alias), prior = Path.Combine(stage, alias + ".prior"), marker = Path.Combine(home, "removals");
            WriteAliasPayload(install, dll, "installed");
            ModuleInfo info = AdmitLongAliasAndRelease(modules, alias, out bool released);
            RequireAliasResult(info?.Id == "testmodule" && released, "could not admit and release the installed alias");
            WriteAliasPayload(prior, dll, "earlier update");
            string prefs = Directory.CreateDirectory(Path.Combine(data, info.Id)).FullName;
            File.WriteAllText(Path.Combine(prefs, "settings.json"), "{}");
            PendingModuleRemovals.MarkForRemoval(alias, info.Id, marker);
            string receipt = ModuleRemovalTarget.ReceiptPath(marker, alias);
            var removed = new List<string>();
            var failures = new List<string>();
            bool sawReceipt = false;
            PendingModuleRemovals.ProcessPending(modules, marker, data, stage, line => sawReceipt |= File.Exists(receipt),
                removed, (id, error) => failures.Add(error));
            RequireAliasResult(removed.Count == 1 && removed[0] == info.Id && failures.Count == 0 && sawReceipt &&
                !File.Exists(receipt) && !PendingModuleRemovals.IsMarked(alias, marker) && !Directory.Exists(install) &&
                !Directory.Exists(prefs) && !Directory.Exists(prior), "the uninstall left its private state: " + string.Join(" / ", failures));
            removed.Clear();
            PendingModuleRemovals.ProcessPending(modules, marker, data, stage, null, removed, (id, error) => failures.Add(error));
            RequireAliasResult(removed.Count == 0 && failures.Count == 0, "second start repeated the uninstall");
        }

        // Compare every proposed path with the scratch passed to LongFolderUpdates before opening any of them.
        // Keep the ordinary, previously absent case directory in place until its trial finishes.
        private static void CreateAliasFixtureHome(ModuleUpdateDirectories directories, string scratch, string root,
            string home, string caseName, params (string Proposed, string Relative)[] paths)
        {
            string expectedRoot = Path.Combine(scratch, "ml"), expectedHome = Path.Combine(expectedRoot, caseName);
            RequireAliasResult(SamePath(root, expectedRoot) && SamePath(home, expectedHome) &&
                Array.TrueForAll(paths, p => SamePath(p.Proposed, Path.Combine(expectedHome, p.Relative))),
                caseName + ": proposed paths do not match this run's private scratch");
            RequireAliasResult(directories.HoldRoot(root) && !directories.Present(home), caseName + ": fixture root is not fresh");
            Directory.CreateDirectory(home);
            RequireAliasResult(directories.Present(home) && directories.HoldRoot(home) && Directory.GetFileSystemEntries(home).Length == 0,
                caseName + ": could not hold the empty private fixture root");
        }

        private static void LongAliasWrongOwnerPublication(string scratch, string root)
        {
            const string caseName = "wrong-owner-publication", queued = "another-update\r\n";
            string target = new string('x', 214) + "a", other = new string('x', 214) + "b";
            string home = Path.Combine(root, caseName), stage = Path.Combine(home, "stage"), marker = Path.Combine(home, "updates");
            string leaf = SyntheticCompactAttempt(other), attempt = Path.Combine(stage, leaf);
            using (var directories = new ModuleUpdateDirectories())
            {
                CreateAliasFixtureHome(directories, scratch, root, home, caseName, (stage, "stage"), (marker, "updates"),
                    (attempt, Path.Combine("stage", leaf)));
                Directory.CreateDirectory(stage);
                RequireAliasResult(directories.Present(stage) && directories.HoldRoot(stage), "could not hold the private staging folder");
                File.WriteAllText(marker, queued);
                // The stage stays empty. The call receives a leaf spelling only; neither owner has a payload to publish.
                bool StageAndMarkerIntact() => Directory.GetFileSystemEntries(stage).Length == 0 && BytesAre(marker, queued);
                RequireAliasResult(StageAndMarkerIntact() && !File.Exists(marker + ".lock") &&
                    Directory.GetFileSystemEntries(home).Length == 2, "wrong-owner fixture setup differs");
                string message = null;
                try { PendingModuleUpdates.PublishStaged(target, attempt, stage, marker, null); }
                catch (InvalidDataException ex) { message = ex.Message; }
                RequireAliasResult(message == "The downloaded copy is not one this attempt staged.", message ?? "no ownership refusal");
                RequireAliasResult(StageAndMarkerIntact(), "wrong-owner refusal changed staging or the queued marker bytes");
                RequireAliasResult(!File.Exists(marker + ".lock"), "wrong-owner refusal left the update marker's .lock file");
                RequireAliasResult(Directory.GetFileSystemEntries(home).Length == 2, "wrong-owner refusal changed the private directory entries");
            }
        }

        private static void LongAliasSweep(string scratch, string root, string owner, bool shouldRemove)
        {
            string caseName = shouldRemove ? "sweep" : "keep";
            string home = Path.Combine(root, caseName), modules = Path.Combine(home, "m");
            string stage = Path.Combine(home, "s"), marker = Path.Combine(home, "q");
            RequireAliasResult(ModuleUpdateDirectories.IsValidName(owner), "invalid private sweep owner");
            string prior = Path.Combine(stage, owner + ".prior");
            using (var directories = new ModuleUpdateDirectories())
            {
                CreateAliasFixtureHome(directories, scratch, root, home, caseName, (modules, "m"), (stage, "s"), (marker, "q"),
                    (prior, Path.Combine("s", owner + ".prior")));
                Directory.CreateDirectory(modules);
                Directory.CreateDirectory(stage);
                RequireAliasResult(directories.HoldRoot(modules) && directories.HoldRoot(stage), "could not hold the private sweep roots");
                // An empty, private directory in both cases. Only the owner's length decides whether .prior belongs to the updater.
                Directory.CreateDirectory(prior);
                Directory.SetLastWriteTimeUtc(prior, DateTime.UtcNow - PendingModuleUpdates.AbandonedStagingAge - TimeSpan.FromMinutes(5));
                PendingModuleUpdates.ProcessPending(modules, stage, marker, null);
                RequireAliasResult(Directory.Exists(prior) == !shouldRemove, shouldRemove ? "eligible .prior survived" : "unrelated .prior disappeared");
                if (!shouldRemove)
                    RequireAliasResult(!PendingModuleUpdates.IsSelectedSetAside(owner, ".prior"), "the naming rule selected .prior for a legacy owner");
            }
        }

        private static void LongAliasLimit(string root, bool publish)
        {
            foreach (int length in new[] { 247, 248 })
            {
                string home = Path.Combine(root, (publish ? "publish" : "prepare") + length), alias = new string('g', length);
                string stage = Directory.CreateDirectory(Path.Combine(home, "s")).FullName;
                string marker = Path.Combine(home, "q"), previous = Path.Combine(stage, "keep");
                File.WriteAllText(previous, "already here");
                File.WriteAllText(marker, "another-module\r\n");
                string message = null;
                try
                {
                    if (publish)
                        PendingModuleUpdates.PublishStaged(alias, Path.Combine(stage, SyntheticCompactAttempt(alias)), stage, marker, null);
                    else
                        PendingModuleUpdates.PrepareAttemptDirectory(alias, stage);
                }
                catch (InvalidDataException ex) { message = ex.Message; }
                RequireAliasResult(message == ExpectedAliasLimitMessage(length) && ReadOr(marker) == "another-module\r\n" &&
                    Directory.GetFileSystemEntries(stage).Length == 1 && ReadOr(previous) == "already here",
                    $"length {length}: " + (message ?? "no refusal"));
            }
        }

        private static string ExpectedAliasLimitMessage(int length) =>
            $"This folder name is too long for an update ({length} characters, limit 246). " +
            "Close the app, shorten the folder name, and start it again.";

        private static void LongAliasLimitBeforeRemovalLease(string scratch, string root)
        {
            foreach (int length in new[] { 247, 248 })
            {
                string alias = new string('g', length);
                string caseName = "before-removal-lease-" + length;
                string home = Path.Combine(root, caseName), stage = Path.Combine(home, "stage");
                string updates = Path.Combine(home, "updates"), removals = Path.Combine(home, "removals");
                string leaf = SyntheticCompactAttempt(alias), attempt = Path.Combine(stage, leaf);
                string sentinel = Path.Combine(stage, "keep");
                using (var directories = new ModuleUpdateDirectories())
                {
                    CreateAliasFixtureHome(directories, scratch, root, home, caseName, (stage, "stage"), (updates, "updates"),
                        (removals, "removals"), (attempt, Path.Combine("stage", leaf)), (sentinel, Path.Combine("stage", "keep")));
                    Directory.CreateDirectory(stage);
                    RequireAliasResult(directories.Present(stage) && directories.HoldRoot(stage), "could not hold the private staging folder");
                    const string updateLine = "another-update\r\n", removalLine = "another-removal\r\n", payload = "already staged";
                    File.WriteAllText(updates, updateLine);
                    File.WriteAllText(removals, removalLine);
                    File.WriteAllText(sentinel, payload);
                    bool LocksAbsent() => !Array.Exists(Directory.GetFileSystemEntries(home), path =>
                        SamePath(path, updates + ".lock") || SamePath(path, removals + ".lock"));
                    RequireAliasResult(LocksAbsent(), $"length {length}: a marker lease file already exists");

                    string message = null;
                    try { PendingModuleUpdates.PublishStaged(alias, attempt, null, stage, updates, removals, null); }
                    catch (InvalidDataException ex) { message = ex.Message; }
                    RequireAliasResult(message == ExpectedAliasLimitMessage(length), $"length {length}: " + (message ?? "no refusal"));
                    RequireAliasResult(LocksAbsent(), $"length {length}: refusal created a marker lease file");
                    RequireAliasResult(BytesAre(updates, updateLine) && BytesAre(removals, removalLine) && BytesAre(sentinel, payload) &&
                        Directory.GetFileSystemEntries(stage).Length == 1 && Directory.GetFileSystemEntries(home).Length == 3,
                        $"length {length}: refusal changed the queued markers or staging contents");
                }
            }
        }

        /// <summary>The id the REAL loader admits the module in <paramref name="folder"/> under, through a CompanionHost of its
        /// own, then every module shut down and the loader disposed. NoInlining, so nothing of the load stays reachable from the
        /// caller's frame and its collectible load context can go.</summary>
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static string AdmitOnce(string modulesRoot, string folder, bool readInfo, out ModuleInfo info)
        {
            info = null;
            var host = new CompanionHost(null);
            using (var loader = new ModuleHost())
            {
                loader.LoadFrom(modulesRoot, host, delegate { });
                string id = loader.AdmittedIdOf(folder);
                if (readInfo && id != null)
                {
                    IModule module = FindModule(loader, id);
                    if (module != null && string.Equals(Wpf.ModulesPaneControl.LoadedFolderOf(module), folder, StringComparison.OrdinalIgnoreCase))
                        info = module.Info;
                }
                loader.ShutdownAll(delegate { });
                return id;
            }
        }

        /// <summary>As AdmitOnce, then collected until the module's DLL can be opened with no sharing (a removal must be able
        /// to delete it): <paramref name="released"/> says whether it could, within about a second.</summary>
        private static string AdmitAndRelease(string modulesRoot, string folder, out bool released)
        {
            string id = AdmitOnce(modulesRoot, folder, false, out _);
            released = WaitForModuleDllRelease(modulesRoot, folder);
            return id;
        }

        internal static ModuleInfo AdmitLongAliasAndRelease(string modulesRoot, string folder, out bool released)
        {
            string admitted = AdmitOnce(modulesRoot, folder, true, out ModuleInfo info);
            released = WaitForModuleDllRelease(modulesRoot, folder);
            return string.Equals(admitted, info?.Id, StringComparison.OrdinalIgnoreCase) ? info : null;
        }

        private static bool WaitForModuleDllRelease(string modulesRoot, string folder)
        {
            string dll = ModuleHost.FindModuleDll(Path.Combine(modulesRoot, folder));
            bool released = false;
            for (int attempt = 0; attempt < 20 && !released && dll != null; attempt++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                try { using (new FileStream(dll, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) released = true; }
                catch (IOException) { System.Threading.Thread.Sleep(50); }
                catch (UnauthorizedAccessException) { System.Threading.Thread.Sleep(50); }
            }
            return released;
        }

        /// <summary>A setting saved for <paramref name="id"/> the way its module saves one, CompanionHost.GetSettings, and the
        /// settings file that wrote.</summary>
        private static string SaveSentinel(string id, string value)
        {
            IModuleSettings settings = new CompanionHost(null).GetSettings(id);
            settings.Set("modfix-sentinel", value);
            settings.Save();
            return Path.Combine(CompanionHost.ModuleDataDirectoryPath(id), "settings.json");
        }

        private static string ReadSentinel(string id)
        {
            return new CompanionHost(null).GetSettings(id).Get("modfix-sentinel", "missing");
        }

        private static bool Check(StringBuilder sb, string name, bool cond) { sb.AppendLine((cond ? "PASS: " : "FAIL: ") + name); return cond; }
        private static bool Finish(StringBuilder sb, bool ok)
        {
            sb.AppendLine(ok ? "RESULT=PASS" : "RESULT=FAIL");
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "dp-module-host-selftest.txt"), sb.ToString()); } catch { }
            // To stdout as well, like its six siblings: the gate's red-run diagnostics come from the redirected
            // stdout log, which for this flag was empty, so a failure printed no FAIL line at all (F348).
            Console.Out.Write(sb.ToString());
            return ok;
        }

        private sealed class FakeCompanion : ICompanion { public int Id { get { return 1; } } public bool IsBusy { get { return false; } } public string TypeId { get { return ""; } } }

        /// <summary>A headless IHost that records what modules do, for the self-test.</summary>
        private sealed class RecordingHost : IHost
        {
            // Settable so the MinHostVersion gate can be exercised by lying about the HOST's version, which
            // avoids needing a purpose-built too-new module DLL on disk. Defaults to "9999.0.0", which parses
            // and satisfies every module's MinHostVersion; the unparseable-host path is driven by the explicit
            // "selftest" value in MinHostVersionGate (F346).
            public string HostVersionValue = "9999.0.0";
            public string HostVersion { get { return HostVersionValue; } }
            public bool SpeechEnabled { get { return true; } }
            public double Volume { get { return 0.5; } }
            public string OwnerName { get { return ""; } }
            public void SetOwnerName(string name) { }
            public string LastSayAll;
            public readonly List<TrayItem> TrayItems = new List<TrayItem>();
            public readonly List<OptionsPane> OptionsPanes = new List<OptionsPane>();

            public event Action<ICompanion> CompanionSpawned;
            public event Action<PokeInfo> CompanionPoked;
            public event Action<ICompanion> CompanionLanded;
            public event Action HostShutdown;
            public void RaiseCompanionPoked(PokeInfo p) { var h = CompanionPoked; if (h != null) h(p); }
            // (Other Raise* omitted: the self-test only exercises CompanionPoked; referencing the events keeps the
            //  compiler from warning them unused.)
            // Never called: it exists so the events count as "used" under TreatWarningsAsErrors (CS0067).
            internal void TouchEvents() { CompanionSpawned?.Invoke(null); CompanionLanded?.Invoke(null); HostShutdown?.Invoke(); }

            // Split, because Say and SayAll both writing LastSayAll made "did the module route this line to
            // one pet, or broadcast it to all of them?" unassertable -- which is precisely the distinction
            // this release exists to introduce. LastSayAll stays as the union so existing assertions read
            // unchanged; LastSay/LastSayPet carry the routing, which Run asserts after the poke (F350).
            public string LastSay;
            public ICompanion LastSayPet;
            public void Say(ICompanion pet, string text) { LastSay = text; LastSayPet = pet; LastSayAll = text; }
            public void SayAll(string text) { LastSayAll = text; }
            public void Say(ICompanion pet, string text, DesktopAICompanion.Modules.SpeechStyle style) { Say(pet, text); }
            public void SayAll(string text, DesktopAICompanion.Modules.SpeechStyle style) { SayAll(text); }
            public bool TryPlayAnimation(ICompanion pet, string animationName) { return true; }
            public void PlayAnimationAll(IReadOnlyList<string> animationCandidates) { }
            public ScreenContext CaptureScreenContext(ICompanion pet) { return new ScreenContext { WindowTitle = "", ProcessName = "", MonitorBounds = new PixelRect(0, 0, 1920, 1080) }; }
            public IDisposable RegisterHotkey(string combo, Action onPressed) { return new NoopDisposable(); }
            // The root every module's Init is pointed at. It was Path.GetTempPath() itself until
            // 2026-09-29 (F351); Run() hands each host its per-run SelfTestScratch root instead. Null
            // means "no storage", the shape a module without the Storage permission sees, and every
            // in-tree module already tolerates it (ConventionHost hands out exactly that).
            public string StorageRoot;
            public IModuleStorage GetStorage(string moduleId) { return StorageRoot == null ? null : new DirStorage(StorageRoot); }
            public IModuleSettings GetSettings(string moduleId) { return new MemSettings(); }
            public IDisposable RegisterDropResponder(int priority, Func<bool> onDrop) { return new NoopDisposable(); }
            public IDisposable RegisterPokeResponder(string moduleId, int priority, Func<bool> onPoke) { return new NoopDisposable(); }
            public IDisposable RegisterCompanionDropResponder(int priority, Func<ICompanion, bool> onDrop) { return new NoopDisposable(); }
            public IDisposable RegisterCompanionPokeResponder(string moduleId, int priority, Func<ICompanion, bool> onPoke) { return new NoopDisposable(); }
            public bool IsCompanionAlive(ICompanion pet) { return pet != null; }
            // Fullscreen is environmental, so a double reports "no game running" unless a test says
            // otherwise; FullscreenActive lets one say otherwise.
            public bool FullscreenActive;
            public bool IsFullscreenActive { get { return FullscreenActive; } }
            public event Action<bool> FullscreenChanged;
            public void RaiseFullscreen(bool on)
            {
                FullscreenActive = on;
                var h = FullscreenChanged; if (h != null) h(on);
            }
            public bool PlaySound(string moduleId, byte[] audio, double volume) { return false; }
            public bool PlayNotificationSound(string moduleId) { return false; }
            public bool StopSound(string moduleId) { return false; }
            public IDisposable RegisterSpeechResponder(string moduleId, int priority, Func<SpeechRequest, bool> onSpeech) { return new NoopDisposable(); }
            public System.Threading.Tasks.Task<IReadOnlyList<CatalogItem>> FetchCatalogItemsAsync(string kind) { return System.Threading.Tasks.Task.FromResult((IReadOnlyList<CatalogItem>)new List<CatalogItem>()); }
            public System.Threading.Tasks.Task<byte[]> DownloadCatalogItemAsync(string kind, string id) { return System.Threading.Tasks.Task.FromResult(new byte[0]); }
            // A fake host grants nothing: the real permission-gated bridge is exercised through
            // CompanionHost itself, not through these stand-ins.
            public ICompanionManager GetCompanionManager(string moduleId) { return new DenyingCompanionManager(); }
            public bool IsDarkTheme { get { return false; } }
            /// <summary>What modules logged, recorded rather than discarded (RA-284). No assertion reads it now: the
            /// warm check it was added for moved to the module's status seam, because the log line it asserted
            /// absent is written from a pool thread and raced the check. Kept so a failing run's transcript can be
            /// read from the fake.</summary>
            public readonly List<string> LoggedLines = new List<string>();
            public void Log(string moduleId, string message) { LoggedLines.Add((moduleId ?? "") + ": " + (message ?? "")); }
            public IReadOnlyList<string> PickFilesToOpen(string title, string fileKindLabel, IReadOnlyList<string> extensions) { return PickedFiles; }
            public bool OpenLink(string moduleId, string httpsUrl) { return true; }
            public List<string> PickedFiles = new List<string>();
            public void AddTrayItems(IEnumerable<TrayItem> items) { if (items != null) TrayItems.AddRange(items); }
            public void AddOptionsPane(OptionsPane pane) { if (pane != null) OptionsPanes.Add(pane); }
            public void PublishContext(string moduleId, string key, string valueJson) { }
            public string ReadContext(string key) { return ""; }
            public event Action<string> ContextChanged { add { } remove { } }

            private sealed class NoopDisposable : IDisposable { public void Dispose() { } }
            private sealed class DirStorage : IModuleStorage
            {
                public DirStorage(string dir) { DataDirectory = dir; }
                public string DataDirectory { get; private set; }
            }
            /// <summary>A fresh store per call, EMPTY except for one seed: the Fortunes module's smart picker is
            /// OFF (RA-284; R-026's mechanism). An empty store means smart ON, and every Fortunes load in this
            /// flag then warmed the whole corpus on every core until Shutdown cancelled it. Nothing here asserts
            /// a smart pick, so nothing is lost; the one load that still warms is PaneAttribution's, which goes
            /// through a REAL CompanionHost and the isolated data root's empty module settings.</summary>
            private sealed class MemSettings : IModuleSettings
            {
                private readonly Dictionary<string, string> _d = new Dictionary<string, string> { { "smartFortunes", "false" } };
                public string Get(string key, string fallback) { string v; return _d.TryGetValue(key, out v) ? v : fallback; }
                public int GetInt(string key, int fallback) { string v; int n; return (_d.TryGetValue(key, out v) && int.TryParse(v, out n)) ? n : fallback; }
                public bool GetBool(string key, bool fallback) { string v; bool b; return (_d.TryGetValue(key, out v) && bool.TryParse(v, out b)) ? b : fallback; }
                public void Set(string key, string value) { _d[key] = value; }
                public bool Save() { return true; }
            }
        }
    }
}
