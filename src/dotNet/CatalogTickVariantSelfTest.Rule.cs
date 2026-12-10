using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using DesktopAICompanion.Plugins;

namespace DesktopAICompanion
{
    /// <summary>What the rule's legs share with <see cref="CatalogTickVariantSelfTest"/>'s library legs: the scratch
    /// library, the synthetic pet and its releases.</summary>
    internal sealed class RuleFixture
    {
        public string Library;
        public string Bundled;
        public CatalogCompanion Pet;
        public CatalogTickVariant Variant;
        public CatalogTickVariant Second;
        public CatalogTickVariant Dropped;
        /// <summary>The main member and two helpers (dp-tickpet-helper-b, dp-tickpet-helper-c): Codex B's pack.</summary>
        public CatalogTickVariant TwoHelpers;
        public Dictionary<string, byte[]> TwoHelperBytes;
        public Dictionary<string, byte[]> Bytes;
        public Dictionary<string, byte[]> Release2;
        public Dictionary<string, byte[]> MainOnly;
        public byte[] Main;
        public byte[] Helper;
        public byte[] Helper2;
        public byte[] Edited;
        public byte[] EditedAgain;
        public byte[] ClassicBytes;
        public Func<string, string, string, byte[]> Doc;
    }

    internal static partial class CatalogTickVariantSelfTest
    {
        private static void ObservedCatalogMessages(Action<string, bool> check, RuleFixture f,
            Func<CatalogTickVariant, TickInstallPlan> plan, Action reset)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string main = Path.Combine(mainDir, "animations.xml");
            string record = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            string marker = Path.Combine(mainDir, CatalogTickInstall.ConflictFileName);
            string intent = Path.Combine(mainDir, CatalogTickInstall.IntentFileName);
            Func<TickInstallPlan> readPlan = () => CatalogTickInstall.PlanInstall(f.Pet, f.Variant, library, f.Bundled, false);
            Func<TickInstallPlan, string> cardText = p => CatalogTickInstall.FreshnessText(p, CatalogTickInstall.Freshness(p, library), library);

            reset();
            File.WriteAllBytes(intent, CatalogTickInstall.IntentBytes(new CatalogReplaceIntent
            {
                Backup = "." + CatalogTickInstall.RecordFileName + "." + Guid.NewGuid().ToString("N") + ".replaced",
                Expected = new CatalogFileObservation { State = CatalogFileState.Hashed, Hash = new string('e', 64) },
                NewSha = CompanionProvenance.HashFile(record),
            }));
            TickInstallPlan pending = readPlan();
            File.Delete(intent);
            string pendingText = cardText(pending);
            check("catalog-followups: observed intent is described after a repair between the plan and the card",
                pendingText == "The record of what the catalog installed for this companion reads whole, and a replace of it left its intent file behind. " +
                    "Updating checks it again first, and asks before setting it aside only if it is still in conflict." && !CatalogTickInstall.ReadRecord(EntryId, library).Conflict);

            File.WriteAllText(marker, "{}");
            TickInstallPlan marked = readPlan();
            File.Delete(marker);
            check("catalog-followups: Updates describes the marker observed before it was removed",
                !CatalogTickInstall.ReadRecord(EntryId, library).Conflict &&
                cardText(marked) == "The record of what the catalog installed for this companion reads whole, but an interrupted replace left it " +
                    "in conflict, so nothing is changed until it is set aside. Updating asks first.");

            Directory.CreateDirectory(intent);
            TickInstallPlan occupied = readPlan();
            string occupiedText = cardText(occupied);
            check("catalog-followups: observed directory at the intent name is described as a non-file on the Updates card",
                occupiedText == "The record of what the catalog installed for this companion reads whole, and a folder or other item that is not a plain file " +
                    "occupies the name catalog.install.json.replacing. Updating checks it again first, and asks before setting it aside only if it is still in conflict." &&
                Directory.Exists(intent));

            reset();
            File.WriteAllBytes(main, f.Edited);
            File.Delete(Path.Combine(mainDir, "catalog.sha256")); // Only the existing main file needs a replacement decision.
            File.WriteAllText(marker, "{}");
            byte[] beforeSetAside = File.ReadAllBytes(record);
            TickInstallPlan asking = plan(null);
            var asked = new TickInstallOutcome();
            int questions = 0;
            CatalogConsent consent;
            using (var held = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                consent = CatalogTickInstall.Ask(ref asking, delegate
                {
                    held.Dispose();
                    File.Delete(marker);
                    return plan(null);
                }, library, "Tick pet", delegate (string q) { return ++questions == 1; }, asked);
            }
            string refusal = CatalogTickInstall.RefusalText("Tick pet", asked);
            check("catalog-followups: observed earlier marker is described in the past after Ask alone declines replacement",
                consent == null && questions == 2 && !File.Exists(marker) && File.Exists(record + ".damaged") &&
                Convert.ToBase64String(File.ReadAllBytes(record + ".damaged")) == Convert.ToBase64String(beforeSetAside) &&
                Convert.ToBase64String(File.ReadAllBytes(main)) == Convert.ToBase64String(f.Edited) &&
                refusal == "The record of what the app installed for “Tick pet”, which read whole but was in conflict, was set aside as " +
                    EntryId + "\\catalog.install.json.damaged, but its conflict marker could not be set aside at the same time: " + EntryId +
                    "\\catalog.install.json.conflict (catalog.install.json.conflict is in use by another program; try again when it is closed). " +
                    "The app stopped before installing or updating any of the companion's files: " + EntryId + "\\animations.xml was kept.");

            reset();
            TickInstallPlan locked;
            using (var held = new FileStream(record, FileMode.Open, FileAccess.Read, FileShare.None)) { locked = readPlan(); }
            TickInstallOutcome admission = CatalogTickInstall.Execute(locked, f.Bytes, CatalogConsent.None, library, f.Bundled, null);
            check("catalog-followups: observed unreadable record is reported as unread when Execute admits a prebuilt plan",
                locked.Record.Status == CatalogRecordStatus.Unreadable && !admission.Complete && admission.Written.Count == 0 &&
                admission.Refusal == "the record of what the app installed could not be read (in use by another program; try again when it is closed)");

            File.Delete(record);
            string standIn = Path.Combine(mainDir, CatalogTickInstall.UnreleasedRecordFileName);
            File.WriteAllText(standIn, "my note");
            TickInstallPlan readableStandIn = readPlan();
            TickInstallPlan heldStandIn;
            using (new FileStream(standIn, FileMode.Open, FileAccess.Read, FileShare.None)) { heldStandIn = readPlan(); }
            TickInstallOutcome stopped = CatalogTickInstall.Execute(heldStandIn, f.Bytes, CatalogConsent.None, library, f.Bundled, null);
            check("catalog-followups: direct admission identifies an unreadable stand-in and the absent record",
                !stopped.Complete && stopped.Written.Count == 0 && !File.Exists(record) && File.ReadAllText(standIn) == "my note" &&
                stopped.Refusal == "the app found no install record, and the app could not read the file at the name catalog.pack.json: " +
                    "in use by another program; try again when it is closed");
            stopped = CatalogTickInstall.Execute(readableStandIn, f.Bytes, CatalogConsent.None, library, f.Bundled, null);
            check("catalog-followups: direct admission names a readable stand-in without attributing its bytes",
                !stopped.Complete && stopped.Written.Count == 0 && !File.Exists(record) && File.ReadAllText(standIn) == "my note" &&
                stopped.Refusal == "the app found no install record, and its folder holds a file at the name catalog.pack.json");

            File.Delete(standIn);
            Directory.CreateDirectory(standIn);
            TickInstallPlan folder = readPlan();
            string generic = CompanionProvenance.Describe(CompanionFreshness.Unreadable);
            check("catalog-followups: observed generic unreadable freshness does not assume a file read failure",
                generic == "The app could not check whether this companion is current. Updating checks again and explains what the app finds.");
            var folderAsk = new TickInstallOutcome();
            int folderQuestions = 0;
            CatalogConsent folderConsent = CatalogTickInstall.Ask(ref folder, readPlan, library, "Tick pet",
                delegate (string q) { folderQuestions++; return false; }, folderAsk);
            check("catalog-followups: observed folder at the legacy record name is named in the Ask refusal",
                folderConsent == null && folderQuestions == 0 && Directory.Exists(standIn) &&
                CatalogTickInstall.RefusalText("Tick pet", folderAsk) == "The app did not install or update any of the companion's files: a folder or other item " +
                    "that is not a plain file occupies the name catalog.pack.json, which the app keeps for an unreleased build's record.");

            Directory.Delete(standIn);
            Directory.CreateDirectory(record);
            TickInstallPlan canonicalFolder = readPlan();
            var canonicalAsk = new TickInstallOutcome();
            CatalogConsent canonicalConsent = CatalogTickInstall.Ask(ref canonicalFolder, readPlan, library, "Tick pet",
                delegate (string q) { folderQuestions++; return false; }, canonicalAsk);
            check("catalog-followups: observed folder at the current record name is named in the Ask refusal",
                canonicalConsent == null && folderQuestions == 0 && Directory.Exists(record) &&
                CatalogTickInstall.RefusalText("Tick pet", canonicalAsk) == "The app did not install or update any of the companion's files: a folder or other item " +
                    "that is not a plain file occupies the name catalog.install.json.");
        }

        /// <summary>The second process's flag: "--catalog-peer &lt;op&gt; &lt;library&gt; &lt;argument&gt; &lt;output&gt;".</summary>
        internal const string PeerFlag = "--catalog-peer";

        // These are expectations for the visible wording, independent of the production formatter.
        private const string ExpectedConflictProblem = "an interrupted replace left it in conflict";
        private const string ExpectedUnreleasedProblem = "it was written by an unreleased build";

        /// <summary>
        /// The second process (round three, Codex B's two-process witnesses): one operation on a scratch library, the result
        /// to the output file. "cancel" runs CatalogTickInstall.Cancel on the entry; "plan" runs PlanInstall with recovery
        /// (a classic plan: recovery comes before planning whatever is planned); "hold" holds the library's lease for the
        /// given milliseconds, writing "held" (or "busy") to the output first. Refused (3) unless the library is under this
        /// process's TEMP, which for the self-test is the run's own folder: a peer never acts on a real library.
        /// </summary>
        internal static int Peer(string[] args)
        {
            int at = Array.IndexOf(args, PeerFlag);
            if (at < 0 || args.Length < at + 5) return 2;
            string op = args[at + 1], library = args[at + 2], argument = args[at + 3], output = args[at + 4];
            if (!PeerConfined(library, output)) return 3;
            string result;
            switch (op)
            {
                case "cancel":
                    // A card built just now: the peer stands for another instance whose card is current.
                    TickInstallOutcome cancelled = CatalogTickInstall.Cancel(argument, CatalogTickInstall.CardToken(argument, library), library, null);
                    result = "complete=" + cancelled.Complete + "|refusal=" + (cancelled.Refusal ?? "") + "|error=" + (cancelled.Error ?? "") +
                        "|removed=" + string.Join(",", cancelled.Removed.ToArray());
                    break;
                case "plan":
                    TickInstallPlan planned = CatalogTickInstall.PlanInstall(new CatalogCompanion { Id = argument, Sha256 = new string('0', 64) }, null, library, null, true);
                    result = "busy=" + planned.Busy + "|problem=" + (planned.RecordProblem ?? "") + "|blocked=" + string.Join("; ", planned.Blocked.ToArray());
                    break;
                case "hold":
                    int milliseconds;
                    if (!int.TryParse(argument, out milliseconds)) return 2;
                    using (IDisposable lease = CatalogTickInstall.AcquireLease(library, 5000))
                    {
                        if (!WritePeerResult(output, lease == null ? "busy" : "held")) return 4;
                        if (lease != null) System.Threading.Thread.Sleep(milliseconds);
                    }
                    return 0;
                default:
                    return 2;
            }
            return WritePeerResult(output, result + "|pid=" + System.Diagnostics.Process.GetCurrentProcess().Id) ? 0 : 4;
        }

        /// <summary>The peer's result, created NEW (an existing file is never replaced); false when it could not be.</summary>
        private static bool WritePeerResult(string output, string text)
        {
            try
            {
                byte[] bytes = new UTF8Encoding(false).GetBytes(text);
                using (var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None)) file.Write(bytes, 0, bytes.Length);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        /// <summary>
        /// Whether the peer may act (Codex B's review of 80ca4d63: the lexical TEMP check did not establish physical
        /// containment): the library must be "library" in a fixture folder named "dp-tickvariant-..." directly in TEMP, the
        /// output directly in that fixture, and the REAL paths (read through handles that follow links) must say the same,
        /// so a link anywhere on the way, the fixture or the library being one, is refused.
        /// </summary>
        private static bool PeerConfined(string library, string output)
        {
            string temp, lib, fixture, outDir;
            try
            {
                temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\');
                lib = Path.GetFullPath(library).TrimEnd('\\');
                fixture = Path.GetDirectoryName(lib);
                outDir = Path.GetDirectoryName(Path.GetFullPath(output));
            }
            catch (Exception) { return false; }
            if (fixture == null || !string.Equals(Path.GetDirectoryName(fixture), temp, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(fixture).StartsWith("dp-tickvariant-", StringComparison.Ordinal) ||
                !string.Equals(Path.GetFileName(lib), "library", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(outDir, fixture, StringComparison.OrdinalIgnoreCase))
                return false;
            string realTemp = CatalogFiles.RealPath(temp), realFixture = CatalogFiles.RealPath(fixture), realLibrary = CatalogFiles.RealPath(lib);
            if (realTemp == null || realFixture == null || realLibrary == null) return false;
            if (!string.Equals(realFixture, realTemp.TrimEnd('\\') + "\\" + Path.GetFileName(fixture), StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(realLibrary, realFixture + "\\library", StringComparison.OrdinalIgnoreCase))
                return false;
            // Admission checks the entries as they stand. A replacement between this check and the later
            // CrossSessionLock open is outside this test peer's preflight.
            return CatalogFiles.PeerLeaseConfined(lib + ".locks", realFixture + "\\library.locks");
        }

        /// <summary>Start the peer process (this executable, with the run's own TEMP and data root inherited, the run's TEMP as
        /// its current directory).</summary>
        private static System.Diagnostics.Process StartPeer(string op, string library, string argument, string output)
        {
            var start = new System.Diagnostics.ProcessStartInfo(System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath(),
            };
            foreach (string a in new[] { PeerFlag, op, library, argument, output }) start.ArgumentList.Add(a);
            return System.Diagnostics.Process.Start(start);
        }

        /// <summary>Run the peer to its end and return what it wrote ("timeout" or "no output" otherwise).</summary>
        private static string RunPeer(string op, string library, string argument)
        {
            return RunPeer(op, library, argument, Path.Combine(Path.GetDirectoryName(Path.GetFullPath(library)),
                "dp-catalog-peer-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".txt"));
        }

        private static string RunPeer(string op, string library, string argument, string output)
        {
            using (System.Diagnostics.Process peer = StartPeer(op, library, argument, output))
            {
                if (!peer.WaitForExit(30000)) { try { peer.Kill(); } catch (Exception) { } return "timeout"; }
                if (peer.ExitCode != 0) return "exit " + peer.ExitCode;
            }
            string text = File.Exists(output) ? File.ReadAllText(output) : "no output";
            try { if (File.Exists(output)) File.Delete(output); } catch (Exception) { }
            return text;
        }

        /// <summary>Start a peer that holds the library's lease for <paramref name="milliseconds"/>, and return it once it
        /// says it holds it (null when it did not).</summary>
        private static System.Diagnostics.Process HoldLease(string library, int milliseconds)
        {
            string output = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(library)), "dp-catalog-hold-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".txt");
            System.Diagnostics.Process peer = StartPeer("hold", library, milliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture), output);
            var waited = System.Diagnostics.Stopwatch.StartNew();
            while (waited.ElapsedMilliseconds < 20000 && !peer.HasExited)
            {
                if (File.Exists(output))
                {
                    string said = "";
                    try { said = File.ReadAllText(output); } catch (Exception) { }
                    if (said == "held") { try { File.Delete(output); } catch (Exception) { } return peer; }
                    if (said == "busy") break;
                }
                System.Threading.Thread.Sleep(20);
            }
            try { if (!peer.HasExited) peer.Kill(); } catch (Exception) { }
            peer.Dispose();
            try { if (File.Exists(output)) File.Delete(output); } catch (Exception) { }
            return null;
        }

        private const string EntryId = "dp-tickpet";
        private const string HelperId = "dp-tickpet-helper-b";

        private enum ScheduledMainLoss { FileRemoved, FolderRemoved, ReappearsDuringCallback }

        // The confirmed survey scheduled both types. Losing the helper externally before its removal must
        // still retire its in-memory type, exactly as a normally removed main retires its own.
        private static void AbsentScheduledUninstall(Action<string, bool> check, RuleFixture f, Action reset)
        {
            foreach (ScheduledMainLoss loss in Enum.GetValues(typeof(ScheduledMainLoss)))
            {
                reset();
                bool missingFolder = loss == ScheduledMainLoss.FolderRemoved;
                bool reappears = loss == ScheduledMainLoss.ReappearsDuringCallback;
                string mainDir = Path.Combine(f.Library, EntryId), helperDir = Path.Combine(f.Library, HelperId);
                string helperFile = Path.Combine(helperDir, "animations.xml");
                var record = CatalogTickInstall.ReadRecord(EntryId, f.Library).Record;
                bool installed = record != null && File.Exists(helperFile) &&
                    CatalogTickInstall.ProvenSha(record, HelperId + "/animations.xml") == CompanionProvenance.HashBytes(f.Helper);
                var registry = new CompanionTypeRegistry();
                registry.Add(HelperId, null, null);
                registry.Add(EntryId, null, null);
                var other = registry.Add("dp-d11-unrelated", null, null);
                var calls = new List<string>();
                bool removedExternally = false;
                int questions = 0;
                try
                {
                    var seams = new CatalogSeams
                    {
                        Fault = delegate (string step)
                        {
                            // The confirmed survey has finished but RemoveRows has not opened the folder.
                            if (missingFolder && step == "temporaries:removed:" + EntryId &&
                                File.Exists(helperFile) && Directory.GetFileSystemEntries(helperDir).Length == 1)
                            {
                                File.Delete(helperFile);
                                Directory.Delete(helperDir);
                                removedExternally = true;
                            }
                        },
                        BeforeAct = delegate (string action, string file)
                        {
                            if (!missingFolder && action == "remove" && file == HelperId + "/animations.xml" && File.Exists(helperFile))
                            {
                                File.Delete(helperFile);
                                removedExternally = true;
                            }
                        },
                        BeforeTypeRemoved = delegate (string id)
                        {
                            string dir = Path.Combine(f.Library, id);
                            string observed = File.Exists(Path.Combine(dir, "animations.xml")) ? "present" :
                                Directory.Exists(dir) ? "file absent" : "folder absent";
                            calls.Add(id + ": " + observed);
                            StartUp.ForgetInstalledEntry(registry, id);
                            if (reappears && id == HelperId && observed == "file absent")
                                File.WriteAllBytes(helperFile, f.Edited);
                        },
                    };
                    var outcome = CatalogTickInstall.Uninstall(EntryId, "Tick pet", f.Library, delegate { questions++; return true; }, seams);
                    string expected = HelperId + (missingFolder ? ": folder absent" : ": file absent");
                    CompanionTypeRegistry.Entry remaining;
                    if (reappears)
                    {
                        var saved = CatalogTickInstall.ReadRecord(EntryId, f.Library).Record;
                        check("catalog install: D11 a main restored during its absent callback keeps the replacement and its pending uninstall row (" +
                            string.Join(", ", calls) + "; " + (outcome.Error ?? outcome.Refusal ?? "finished") + ")",
                            installed && questions == 1 && removedExternally && !outcome.Complete && calls.Count == 1 && calls[0] == expected &&
                            outcome.Error == HelperId + "\\animations.xml could no longer be confirmed absent; nothing more was removed" &&
                            outcome.Removed.Count == 0 && File.Exists(helperFile) && CompanionProvenance.HashFile(helperFile) == CompanionProvenance.HashBytes(f.Edited) &&
                            File.Exists(Path.Combine(mainDir, "animations.xml")) && saved?.Pending?.Operation == "uninstall" &&
                            CatalogTickInstall.ProvenSha(saved, HelperId + "/animations.xml") == CompanionProvenance.HashBytes(f.Helper) &&
                            !registry.TryGet(HelperId, out remaining) && registry.TryGet(EntryId, out remaining) &&
                            registry.TryGet(other.Id, out remaining) && ReferenceEquals(remaining, other));
                        continue;
                    }
                    string label = missingFolder ? "a missing scheduled member folder" : "a scheduled main already absent";
                    check("catalog install: D11 " + label + " retires its type once and leaves the unrelated registry entry (" +
                        string.Join(", ", calls) + "; " + (outcome.Error ?? outcome.Refusal ?? "finished") + ")",
                        installed && questions == 1 && removedExternally && outcome.Complete && calls.Count == 2 &&
                        calls[0] == expected && calls[1] == EntryId + ": present" && !registry.TryGet(HelperId, out remaining) &&
                        !registry.TryGet(EntryId, out remaining) && registry.TryGet(other.Id, out remaining) && ReferenceEquals(remaining, other) &&
                        !Directory.Exists(helperDir) && !Directory.Exists(mainDir));
                }
                finally { registry.DisposeAll(); }
            }
        }

        /// <summary>
        /// The proven-files removal rule (design "Proven-files removal rule for every catalog-installed companion", section
        /// 4.1 items 1-10, scope S1-S5, amendments A1, A2, A6, A7 and the adopted set-aside reservation), on the scratch
        /// library. Each leg starts from a known library; "fresh" means CatalogTickInstall.ResetForSelfTest, the engine as
        /// after a restart. Labels start "catalog install:".
        /// </summary>
        private static void Rule(Action<string, bool> check, RuleFixture f)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string mainFile = Path.Combine(mainDir, "animations.xml");
            string stampFile = Path.Combine(mainDir, "catalog.sha256");
            string helperDir = Path.Combine(library, HelperId);
            string helperFile = Path.Combine(helperDir, "animations.xml");
            string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            Func<CatalogTickVariant, TickInstallPlan> plan = delegate (CatalogTickVariant v) { return CatalogTickInstall.PlanInstall(f.Pet, v, library, f.Bundled, true); };
            Func<TickInstallPlan, Dictionary<string, byte[]>, CatalogSeams, TickInstallOutcome> run = delegate (TickInstallPlan p, Dictionary<string, byte[]> b, CatalogSeams s)
            { return CatalogTickInstall.Execute(p, b, CatalogConsent.None, library, f.Bundled, s); };
            Func<TickInstallPlan, Dictionary<string, byte[]>, CatalogSeams, TickInstallOutcome> agreed = delegate (TickInstallPlan p, Dictionary<string, byte[]> b, CatalogSeams s)
            { return CatalogTickInstall.Execute(p, b, CatalogConsent.To(p), library, f.Bundled, s); };
            Func<string, CatalogSeams> faultAt = delegate (string at)
            { return new CatalogSeams { Fault = delegate (string step) { if (step == at) throw new IOException("injected crash at " + at); } }; };
            Func<string, bool> yes = delegate (string q) { return true; };
            // The pane's card as it is listed now, clicked at once (its token is the entry as it is now).
            Func<CatalogSeams, TickInstallOutcome> cancelNow = delegate (CatalogSeams s)
            { return CatalogTickInstall.Cancel(EntryId, CatalogTickInstall.CardToken(EntryId, library), library, s); };
            Action fresh = CatalogTickInstall.ResetForSelfTest;
            Action clear = delegate { fresh(); foreach (string d in Directory.GetDirectories(library)) Directory.Delete(d, true); };
            Action reset = delegate { clear(); run(plan(f.Variant), f.Bytes, null); };
            // Every file and row of a first install written, stopped at its commit: an unfinished install a cancel finishes.
            Action unfinished = delegate { clear(); run(plan(f.Variant), f.Bytes, faultAt("commit")); };
            Action<string, byte[]> place = delegate (string id, byte[] data)
            {
                Directory.CreateDirectory(Path.Combine(library, id));
                File.WriteAllBytes(Path.Combine(library, id, "animations.xml"), data);
            };
            Func<string, string> sha = delegate (string path) { return CompanionProvenance.HashFile(path); };
            // What a file holds, or "missing": a leg reads a file a mutant may have removed, and must fail, not throw.
            Func<string, string> bytesAt = delegate (string path) { return File.Exists(path) ? Convert.ToBase64String(File.ReadAllBytes(path)) : "missing"; };
            Func<string, string> textAt = delegate (string path) { return File.Exists(path) ? File.ReadAllText(path) : "missing"; };
            Func<byte[], string> shaOf = CompanionProvenance.HashBytes;
            Func<List<CatalogLeft>, string> said = delegate (List<CatalogLeft> left) { return CatalogTickInstall.LeftList(left).Replace("\n", " "); };
            Func<List<CatalogLeft>, string, CatalogLeftReason, bool> lists = delegate (List<CatalogLeft> left, string path, CatalogLeftReason reason)
            { return left.Exists(l => string.Equals(l.Path, path, StringComparison.OrdinalIgnoreCase) && l.Reason == reason); };
            Func<CatalogInstallRecord> recordNow = delegate
            {
                CatalogRecordRead r = CatalogTickInstall.ReadRecord(EntryId, library);
                return r.Status == CatalogRecordStatus.Valid ? r.Record : null;
            };

            // ---- 4.1 item 1: the main file, a sidecar and a set-aside record are protected ---------------------------
            reset();
            File.WriteAllText(Path.Combine(helperDir, "notes.txt"), "mine");
            File.WriteAllText(recordFile + ".damaged", "{ an earlier record");
            string asked = null;
            string recordBeforeQuestion = bytesAt(recordFile);
            // The edit made while the question is open: under the lease again the uninstall sees a changed library and
            // removes nothing (round three); the next uninstall keeps the edited main file, still installed.
            TickInstallOutcome oneStopped = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library,
                delegate (string q) { asked = q; File.WriteAllBytes(mainFile, f.Edited); return true; }, null);
            bool oneNothing = !oneStopped.Complete && oneStopped.Removed.Count == 0 && oneStopped.Error != null &&
                oneStopped.Error.IndexOf("changed while you were deciding", StringComparison.Ordinal) >= 0 &&
                File.Exists(helperFile) && bytesAt(recordFile) == recordBeforeQuestion;
            TickInstallOutcome one = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            CatalogInstallRecord oneRecord = recordNow();
            check("catalog install: 1 an uninstall keeps the main file edited during its question, a sidecar in a member folder and a set-aside record, and lists each (" +
                  said(one.Left) + ")",
                  oneNothing &&
                  one.Complete && one.StillInstalled && sha(mainFile) == shaOf(f.Edited) && lists(one.Left, EntryId + "\\animations.xml", CatalogLeftReason.Changed) &&
                  File.Exists(Path.Combine(helperDir, "notes.txt")) && lists(one.Left, HelperId + "\\notes.txt", CatalogLeftReason.NotWritten) &&
                  !File.Exists(helperFile) && File.Exists(recordFile + ".damaged") &&
                  lists(one.Left, EntryId + "\\" + CatalogTickInstall.RecordFileName + ".damaged", CatalogLeftReason.SetAside) &&
                  oneRecord != null && oneRecord.IsTombstone && oneRecord.Released.Contains(HelperId) &&
                  asked != null && asked.IndexOf("Uninstall “Tick pet”? This deletes it from your companion library.", StringComparison.Ordinal) == 0 &&
                  CatalogTickInstall.ResultText("Tick pet", one, library).IndexOf("“Tick pet” is still installed: " + EntryId + "\\animations.xml is still there, and the app removes only what it can show it wrote.", StringComparison.Ordinal) == 0);

            // ---- item 2: an interruption before the first write adopts nothing -----------------------------------------
            clear();
            run(plan(f.Variant), f.Bytes, faultAt("write:" + HelperId));
            place(HelperId, f.Helper);
            fresh();
            TickInstallOutcome twoCancel = cancelNow(null);
            bool twoKept = sha(helperFile) == shaOf(f.Helper) && lists(twoCancel.Left, HelperId + "\\animations.xml", CatalogLeftReason.Interrupted);
            clear();
            run(plan(f.Variant), f.Bytes, faultAt("write:" + EntryId));
            fresh();
            TickInstallOutcome twoWitness = cancelNow(null);
            check("catalog install: 2 an interruption before the first write adopts nothing: a cancel keeps and lists the planned helper's exact bytes; WITNESS after the helper's row it removes it (" +
                  said(twoCancel.Left) + "; removed " + string.Join(", ", twoWitness.Removed.ToArray()) + ")",
                  twoCancel.Complete && twoKept && twoCancel.Removed.Count == 0 &&
                  twoWitness.Complete && twoWitness.Removed.Contains(HelperId) && !Directory.Exists(helperDir));

            // ---- item 3: identical content nobody can show the app wrote is not adopted --------------------------------
            clear();
            place(EntryId, f.Main);
            place("unnamed-helper", f.Helper);
            CatalogEntryKind threeKind = CatalogTickInstall.KindOf(EntryId, library);
            TickInstallPlan threePlan = plan(f.Variant);
            TickInstallOutcome threeRun = run(threePlan, f.Bytes, null);
            check("catalog install: 3 identical bytes the app cannot show it wrote adopt nothing: the install asks, writes nothing without a yes, the folder stays NotCatalog, an identical helper elsewhere is untouched (" +
                  threeKind + "; " + threePlan.Questions.Count + " questions; " + (threeRun.Refusal ?? "no refusal") + ")",
                  threeKind.Kind == CatalogKind.NotCatalog && threePlan.Questions.Exists(w => w.File == EntryId + "/animations.xml") &&
                  threeRun.Refusal != null && !File.Exists(recordFile) && !Directory.Exists(helperDir) && sha(mainFile) == shaOf(f.Main) &&
                  sha(Path.Combine(library, "unnamed-helper", "animations.xml")) == shaOf(f.Helper) &&
                  CatalogTickInstall.KindOf("unnamed-helper", library).Kind == CatalogKind.NotCatalog);

            // ---- item 4: the recheck at the last moment ---------------------------------------------------------------
            reset();
            TickInstallOutcome fourRemove = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, new CatalogSeams
            {
                BeforeAct = delegate (string action, string file) { if (action == "remove" && file == HelperId + "/animations.xml") File.WriteAllBytes(helperFile, f.Edited); },
            });
            check("catalog install: 4 a member edited just before its removal is kept and listed as changed (" + said(fourRemove.Left) + ")",
                  fourRemove.Complete && sha(helperFile) == shaOf(f.Edited) && lists(fourRemove.Left, HelperId + "\\animations.xml", CatalogLeftReason.Changed) &&
                  !File.Exists(mainFile));
            reset();
            File.WriteAllBytes(helperFile, f.Edited);
            TickInstallOutcome fourRace = agreed(plan(f.Second), f.Release2, new CatalogSeams
            {
                WriteRace = delegate (string target) { if (target.EndsWith(HelperId + "\\animations.xml", StringComparison.OrdinalIgnoreCase)) File.WriteAllBytes(target, f.EditedAgain); },
            });
            check("catalog install: 4 a replace raced after its last check keeps the displaced copy as .kept-1 and lists it (" + said(fourRace.Left) + ")",
                  fourRace.Complete && sha(helperFile) == shaOf(f.Helper2) && sha(helperFile + ".kept-1") == shaOf(f.EditedAgain) &&
                  lists(fourRace.Left, HelperId + "\\animations.xml.kept-1", CatalogLeftReason.YourCopy));

            // ---- item 5: a partial migration resumes ------------------------------------------------------------------
            clear();
            place(EntryId, f.ClassicBytes);
            CompanionProvenance.WriteStamp(mainDir, shaOf(f.ClassicBytes));
            run(plan(f.Variant), f.Bytes, faultAt("write:" + EntryId));
            fresh();
            TickInstallPlan fiveRetry = plan(f.Variant);
            TickInstallOutcome fiveDone = run(fiveRetry, f.Bytes, null);
            CatalogInstallRecord fiveRecord = recordNow();
            check("catalog install: 5 a migration interrupted after the helper's row resumes asking nothing and finishes with exactly the rows it wrote (" +
                  fiveRetry.Questions.Count + " questions; " + (fiveDone.Error ?? fiveDone.Refusal ?? "finished") + ")",
                  fiveRetry.Questions.Count == 0 && fiveDone.Complete && fiveRecord != null && fiveRecord.Written.Count == 3 &&
                  fiveRecord.Written.TrueForAll(r => r.Proof == "write") &&
                  CatalogTickInstall.ProvenSha(fiveRecord, EntryId + "/animations.xml") == shaOf(f.Main) &&
                  CatalogTickInstall.ProvenSha(fiveRecord, HelperId + "/animations.xml") == shaOf(f.Helper));
            clear();
            place(EntryId, f.ClassicBytes);
            CompanionProvenance.WriteStamp(mainDir, shaOf(f.ClassicBytes));
            run(plan(f.Variant), f.Bytes, faultAt("record:after-write:" + EntryId));
            fresh();
            TickInstallPlan fiveAsk = plan(f.Variant);
            check("catalog install: 5 a crash between a write and its row leaves that file unproven: the retry asks exactly one question, naming it (" +
                  string.Join(", ", fiveAsk.Questions.ConvertAll(w => w.Shown).ToArray()) + ")",
                  fiveAsk.Questions.Count == 1 && fiveAsk.Questions[0].File == EntryId + "/animations.xml");

            // N-catalog-unrecorded-write-promise-01 (catfix-1207): a first install's main file is created and its row's save
            // then fails, through the fault after the write (U1) and as a save that returns a failure because another program
            // holds the record against replacement (U2). Each leaves the new bytes, the prior pending record with no row for
            // the file, and an answer (the formatter the pane shows) that never says the write was recorded and does say the
            // app could not record it; with any hold released, the retry asks one question, naming it. Round 5 (lead's ruling
            // on Codex G's review of b313f8a8): the answer says that fact and that the next attempt checks the library again,
            // never what that attempt asks; the question count is the retry's own behaviour, checked apart.
            // Round 2 (Codex G's review of 5a729810): the record as it stood at that step (the helper's row in it) must be the
            // record after, byte for byte, and the retry's question is counted through a real Ask callback. U3 and U4: a save
            // that wrote the record with the row (another writer's bytes displaced and kept) says the row is recorded, and one
            // whose result cannot be told says that; neither says the row could not be recorded.
            // Round 3 (Codex G's review of c0e703ee): each expected answer is written out whole, the error included, so a claim
            // the error itself makes cannot ride along unread.
            // Round 4 (Codex G's review of b781bbcd): the system's words for the sharing refusal U2 and U5b provoke are taken at
            // run time, from the same File.Replace over a file held the same way (read, sharing read) in a scratch folder
            // beside the library, and the provoked error must be ERROR_SHARING_VIOLATION (32), so the expected answers hold
            // in any display language.
            string uSharing = null;
            int uSharingCode = 0;
            string uProbe = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(library)), "dp-catalog-share-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                Directory.CreateDirectory(uProbe);
                string uProbeTarget = Path.Combine(uProbe, "target.json");
                string uProbeNew = Path.Combine(uProbe, "new.tmp");
                File.WriteAllText(uProbeTarget, "target");
                File.WriteAllText(uProbeNew, "new");
                using (new FileStream(uProbeTarget, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    try { File.Replace(uProbeNew, uProbeTarget, Path.Combine(uProbe, "target.replaced"), true); }
                    catch (IOException uProbeEx) { uSharing = uProbeEx.Message; uSharingCode = uProbeEx.HResult & 0xFFFF; }
                }
            }
            finally { try { if (Directory.Exists(uProbe)) Directory.Delete(uProbe, true); } catch (Exception) { } }
            bool uSharingSeen = uSharing != null && uSharingCode == 32 && !Directory.Exists(uProbe);
            string uStep = "record:after-write:" + EntryId;
            byte[] uPrior = null;
            Func<TickInstallOutcome, string> uAnswer = delegate (TickInstallOutcome o)
            {
                string status;
                return o.Error == null ? "no error: " + (o.Refusal ?? (o.Complete ? "complete" : "not complete")) :
                    CatalogTickInstall.UnfinishedText("Tick pet", o, false, out status);
            };
            Func<TickInstallOutcome, string, string, bool> uLeft = delegate (TickInstallOutcome o, string answer, string expected)
            {
                string uWhy;
                CatalogInstallRecord uPriorRecord = uPrior == null ? null : CatalogTickInstall.Validate(new UTF8Encoding(false).GetString(uPrior), EntryId, out uWhy);
                bool uSame = uPrior != null && bytesAt(recordFile) == Convert.ToBase64String(uPrior) &&
                    uPriorRecord != null && uPriorRecord.Pending != null && CatalogTickInstall.ProvenSha(uPriorRecord, HelperId + "/animations.xml") == shaOf(f.Helper) &&
                    CatalogTickInstall.ProvenSha(uPriorRecord, EntryId + "/animations.xml") == null;
                fresh();
                TickInstallPlan uRetry = plan(f.Variant);
                int uAsks = 0;
                string uQuestion = "";
                CatalogTickInstall.Ask(ref uRetry, delegate { return plan(f.Variant); }, library, "Tick pet",
                    delegate (string q) { uAsks++; uQuestion = q; return false; }, new TickInstallOutcome());
                return o.Error != null && !o.Complete && sha(mainFile) == shaOf(f.Main) && uSame &&
                    answer == expected &&
                    uAsks == 1 && uQuestion.IndexOf("- " + EntryId + "\\animations.xml (", StringComparison.Ordinal) >= 0 &&
                    File.Exists(mainFile) && sha(mainFile) == shaOf(f.Main);
            };
            clear();
            uPrior = null;
            TickInstallOutcome uFault = run(plan(f.Variant), f.Bytes, new CatalogSeams
            {
                Fault = delegate (string step)
                {
                    if (step != uStep) return;
                    uPrior = File.ReadAllBytes(recordFile);
                    throw new IOException("injected crash at " + uStep);
                },
            });
            string uFaultSaid = uAnswer(uFault);
            check("catalog install: catfix-1207 U1 a created main file whose row a fault kept out of the record is said as not recorded, with no claim of what " +
                  "the next attempt asks, and that attempt asks once, naming it (" +
                  uFaultSaid + ")", uLeft(uFault, uFaultSaid, "Couldn't finish downloading Tick pet: injected crash at record:after-write:dp-tickpet. " +
                      "The app wrote dp-tickpet\\animations.xml but could not record that it did. Download again to retry: the app checks the companion library again after the files download and pass validation."));
            clear();
            uPrior = null;
            FileStream uHold = null;
            TickInstallOutcome uHeld;
            try
            {
                uHeld = run(plan(f.Variant), f.Bytes, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (step == uStep && uHold == null)
                        {
                            uPrior = File.ReadAllBytes(recordFile);
                            uHold = new FileStream(recordFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                        }
                    },
                });
            }
            finally { if (uHold != null) uHold.Dispose(); }
            string uHeldSaid = uAnswer(uHeld);
            check("catalog install: catfix-1207 U2 a created main file whose row's save failed with the record held is said as not recorded, with no claim " +
                  "of what the next attempt asks, and that attempt asks once, naming it (" +
                  uHeldSaid + ")", uHold != null && uSharingSeen && uLeft(uHeld, uHeldSaid, "Couldn't finish downloading Tick pet: the record could not be written: " +
                      "Unreadable: catalog.install.json could not be replaced: " + uSharing + ". " +
                      "The app wrote dp-tickpet\\animations.xml but could not record that it did. Download again to retry: the app checks the companion library again after the files download and pass validation."));

            // U3: at that save another program writes the record; the replace displaces its bytes (kept as .kept-1) and the
            // record holds the row.
            clear();
            byte[] uOther = new UTF8Encoding(false).GetBytes("{ another writer's record }");
            bool uArmed = false, uRaced = false;
            TickInstallOutcome uKept = run(plan(f.Variant), f.Bytes, new CatalogSeams
            {
                Fault = delegate (string step) { if (step == uStep) uArmed = true; },
                RecordRace = delegate (string target) { if (uArmed && !uRaced) { uRaced = true; File.WriteAllBytes(target, uOther); } },
            });
            string uKeptSaid = uAnswer(uKept);
            CatalogInstallRecord uKeptRecord = recordNow();
            check("catalog install: catfix-1207 U3 a created main file whose row was saved in a record that displaced another writer's bytes is said as recorded, never that it could not be (" +
                  uKeptSaid + ")",
                  uRaced && sha(mainFile) == shaOf(f.Main) && bytesAt(recordFile + ".kept-1") == Convert.ToBase64String(uOther) &&
                  uKeptRecord != null && CatalogTickInstall.ProvenSha(uKeptRecord, EntryId + "/animations.xml") == shaOf(f.Main) &&
                  uKeptSaid == "Couldn't finish downloading Tick pet: the record was replaced and its backup was kept (Done (the replaced bytes were kept as " +
                      "catalog.install.json.kept-1)); the entry is in conflict. The app wrote " + EntryId + "\\animations.xml, and its record shows that.");

            // U4: the replace is interrupted after a backup copy exists, so whether the record was written cannot be told.
            clear();
            bool uCutArmed = false, uCut = false;
            TickInstallOutcome uUnknown = run(plan(f.Variant), f.Bytes, new CatalogSeams
            {
                Fault = delegate (string step) { if (step == uStep) uCutArmed = true; },
                RecordRace = delegate (string target)
                {
                    if (!uCutArmed || uCut) return;
                    uCut = true;
                    var uIntent = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(mainDir, CatalogTickInstall.IntentFileName)));
                    File.Copy(target, Path.Combine(mainDir, uIntent["backup"].GetValue<string>()));
                    throw new IOException("interrupted replace");
                },
            });
            string uUnknownSaid = uAnswer(uUnknown);
            check("catalog install: catfix-1207 U4 a created main file whose row's save cannot be told to have happened is said as unconfirmed, never as recorded or as not recorded (" +
                  uUnknownSaid + ")",
                  uCut && sha(mainFile) == shaOf(f.Main) && uUnknown.Error != null &&
                  uUnknown.Error.StartsWith("the app could not confirm whether the record was replaced (", StringComparison.Ordinal) &&
                  uUnknownSaid == "Couldn't finish downloading Tick pet: " + uUnknown.Error + ". The app wrote " + EntryId +
                      "\\animations.xml, and could not confirm whether its record shows that.");

            // Round 3 (Codex G's review of c0e703ee). The next attempt after each stop, as the pane makes it: a fresh plan, its
            // questions through a real Ask callback (every one counted and kept), and Execute; the main file's step in that plan.
            // Round 5 (Codex G's review of b313f8a8): as the pane's download branch (CompanionsPaneControl, after
            // CatalogTickInstall.Ask), Ask's consent and outcome are kept: a refusal is Ask's own and nothing is executed; a
            // consent (every question answered no means none, so only a plan that asks nothing has one) goes to Execute with
            // Ask's outcome. The questions asked are kept in uAskedNow, apart from what the attempt then did.
            var uAskedNow = new List<string>();
            Func<string> uNext = delegate
            {
                fresh();
                TickInstallPlan uRetry = plan(f.Variant);
                uAskedNow.Clear();
                var uAskedOutcome = new TickInstallOutcome();
                CatalogConsent uConsent = CatalogTickInstall.Ask(ref uRetry, delegate { return plan(f.Variant); }, library, "Tick pet",
                    delegate (string q) { uAskedNow.Add(q); return false; }, uAskedOutcome);
                TickWrite uMain = uRetry.Writes.Find(w => w.Id == EntryId && w.Name == "animations.xml");
                string uDid;
                if (uConsent == null) uDid = "Ask refused: " + (uAskedOutcome.Refusal ?? "no refusal");
                else
                {
                    TickInstallOutcome uDone = CatalogTickInstall.Execute(uRetry, f.Bytes, uConsent, library, f.Bundled, null, uAskedOutcome);
                    uDid = uDone.Complete ? "complete" : uDone.Error ?? uDone.Refusal ?? "not complete";
                }
                return uAskedNow.Count + " asked" + (uAskedNow.Count > 0 ? " (" + string.Join(" | ", uAskedNow.ToArray()) + ")" : "") +
                    "; main " + (uMain == null ? "not planned" : uMain.Step.ToString()) + "; " + uDid +
                    "; main " + (File.Exists(mainFile) && sha(mainFile) == shaOf(f.Main) ? "as written" : "changed or gone");
            };
            const string uKeptNext = "0 asked; main Keep; complete; main as written";

            // U5, the repair route: the companion is installed, its main file is removed, and the download creates the same
            // bytes again; PlanWrite plans Create, and the earlier row stays in the saved record. Its new row's save is stopped
            // by a fault (U5a) or fails with the record held (U5b). The record is the one before, byte for byte, with the
            // earlier row proving those bytes; the answer says the file was written again with the bytes its record shows, and
            // (round 5) only that the next attempt checks the library again; and the next attempt asks nothing, keeps it and
            // finishes.
            string u5Tail = " The app wrote dp-tickpet\\animations.xml again, with the same bytes its record already shows for it. " +
                "Download again to retry: the app checks the companion library again after the files download and pass validation.";
            Func<byte[], bool> u5Prior = delegate (byte[] prior)
            {
                string u5Why;
                CatalogInstallRecord u5Record = prior == null ? null : CatalogTickInstall.Validate(new UTF8Encoding(false).GetString(prior), EntryId, out u5Why);
                CatalogWrittenRow u5Row = u5Record == null ? null : u5Record.Written.Find(r => r.File == EntryId + "/animations.xml");
                return u5Row != null && u5Row.Sha256 == shaOf(f.Main) && u5Row.Proof == "write" && u5Record.Installed != null &&
                    bytesAt(recordFile) == Convert.ToBase64String(prior);
            };
            reset();
            bool u5aRemoved = File.Exists(recordFile) && File.Exists(mainFile);
            if (File.Exists(mainFile)) File.Delete(mainFile);
            u5aRemoved = u5aRemoved && !File.Exists(mainFile);
            byte[] u5aPrior = null;
            TickInstallOutcome u5a = run(plan(f.Variant), f.Bytes, new CatalogSeams
            {
                Fault = delegate (string step)
                {
                    if (step != uStep) return;
                    u5aPrior = File.ReadAllBytes(recordFile);
                    throw new IOException("injected crash at " + uStep);
                },
            });
            string u5aSaid = uAnswer(u5a);
            bool u5aRow = File.Exists(mainFile) && sha(mainFile) == shaOf(f.Main) && u5Prior(u5aPrior);
            string u5aNext = uNext();
            reset();
            bool u5bRemoved = File.Exists(recordFile) && File.Exists(mainFile);
            if (File.Exists(mainFile)) File.Delete(mainFile);
            u5bRemoved = u5bRemoved && !File.Exists(mainFile);
            byte[] u5bPrior = null;
            FileStream u5Hold = null;
            TickInstallOutcome u5b;
            try
            {
                u5b = run(plan(f.Variant), f.Bytes, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (step != uStep || u5Hold != null) return;
                        u5bPrior = File.ReadAllBytes(recordFile);
                        u5Hold = new FileStream(recordFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                    },
                });
            }
            finally { if (u5Hold != null) u5Hold.Dispose(); }
            string u5bSaid = uAnswer(u5b);
            bool u5bRow = File.Exists(mainFile) && sha(mainFile) == shaOf(f.Main) && u5Prior(u5bPrior);
            string u5bNext = uNext();
            check("catalog install: catfix-1207 U5 a repair that writes again the bytes its record's row already proves, whose new row's save then fails, " +
                  "keeps that row, says the record already shows those bytes with no claim of what the next attempt keeps, and that attempt asks nothing (" +
                  u5aSaid + " | " + u5aNext + " || " + u5bSaid + " | " + u5bNext + ")",
                  u5aRemoved && u5aRow && u5aSaid == "Couldn't finish downloading Tick pet: injected crash at record:after-write:dp-tickpet." + u5Tail &&
                  u5aNext == uKeptNext &&
                  u5bRemoved && u5Hold != null && u5bRow && uSharingSeen && u5bSaid == "Couldn't finish downloading Tick pet: the record could not be written: Unreadable: " +
                      "catalog.install.json could not be replaced: " + uSharing + "." + u5Tail &&
                  u5bNext == uKeptNext);

            // U6: a first install's main file is created and the record is replaced with its row, and the step right after that
            // replace throws. The record holds the row (the replace's intent and backup are left), so the answer says the app
            // could not confirm whether its record shows the file, never that it could not record it; the next attempt settles
            // the replace, asks nothing, keeps the file and finishes.
            clear();
            bool u6Armed = false, u6Thrown = false;
            TickInstallOutcome u6 = run(plan(f.Variant), f.Bytes, new CatalogSeams
            {
                Fault = delegate (string step)
                {
                    if (step == uStep) { u6Armed = true; return; }
                    if (!u6Armed || u6Thrown || step != "replace:after:" + CatalogTickInstall.RecordFileName) return;
                    u6Thrown = true;
                    throw new IOException("injected crash after the record was replaced");
                },
            });
            string u6Said = uAnswer(u6);
            string u6Why;
            CatalogInstallRecord u6Record = File.Exists(recordFile) ? CatalogTickInstall.Validate(File.ReadAllText(recordFile), EntryId, out u6Why) : null;
            CatalogWrittenRow u6Row = u6Record == null ? null : u6Record.Written.Find(r => r.File == EntryId + "/animations.xml");
            bool u6Left = u6Thrown && u6Row != null && u6Row.Sha256 == shaOf(f.Main) && u6Row.Proof == "write" &&
                File.Exists(Path.Combine(mainDir, CatalogTickInstall.IntentFileName)) && Directory.GetFiles(mainDir, ".*.replaced").Length == 1 &&
                File.Exists(mainFile) && sha(mainFile) == shaOf(f.Main);
            string u6Next = uNext();
            check("catalog install: catfix-1207 U6 a created main file whose row's record was replaced before the step after it threw is said as unconfirmed, " +
                  "never as not recorded, and the next attempt asks nothing (" + u6Said + " | " + u6Next + ")",
                  u6Left && u6Said == "Couldn't finish downloading Tick pet: injected crash after the record was replaced. The app wrote " +
                      "dp-tickpet\\animations.xml, and could not confirm whether its record shows that." &&
                  u6Next == uKeptNext && !File.Exists(Path.Combine(mainDir, CatalogTickInstall.IntentFileName)));

            // Round 4 (Codex G's review of b781bbcd, F-D07): at the step between the main file's write and its row's save,
            // another program replaces the record with one that reads whole. U7, U5's repair: the other record is the one
            // before minus only the main file's row, so the row "already shows" named is gone. U8, U1's first install: the
            // other record is the one before plus a row proving the very bytes the app wrote, so "could not record" no longer
            // holds. The save finds the record changed and writes nothing. Each answer says the app found its record changed
            // or unreadable when it stopped (round 5: its own sentence, apart from a replace that cannot be told), never what
            // the next attempt does; the other program's bytes stay as written, and the next attempt does what that record
            // says, its questions counted through a real Ask callback and its consent handled as the pane handles it.
            string uMainRow = EntryId + "/animations.xml";
            Func<byte[], byte[], string> uChanged = delegate (byte[] uFrom, byte[] uTo)
            {
                return "Couldn't finish downloading Tick pet: the record could not be written: Changed: catalog.install.json changed since it was " +
                    "looked at (sha256 " + shaOf(uFrom).Substring(0, 12) + "..., now sha256 " + shaOf(uTo).Substring(0, 12) + "...). The app wrote " +
                    "dp-tickpet\\animations.xml, but found its record changed or unreadable when it stopped, so it cannot say what the record shows " +
                    "for that file. Download again to retry: the app checks the companion library again after the files download and pass validation.";
            };
            Func<byte[], CatalogInstallRecord> uParse = delegate (byte[] uRaw)
            {
                string uParseWhy;
                return uRaw == null ? null : CatalogTickInstall.Validate(new UTF8Encoding(false).GetString(uRaw), EntryId, out uParseWhy);
            };
            reset();
            bool u7Removed = File.Exists(recordFile) && File.Exists(mainFile);
            if (File.Exists(mainFile)) File.Delete(mainFile);
            u7Removed = u7Removed && !File.Exists(mainFile);
            byte[] u7Prior = null, u7Other = null;
            TickInstallOutcome u7 = run(plan(f.Variant), f.Bytes, new CatalogSeams
            {
                Fault = delegate (string step)
                {
                    if (step != uStep || u7Prior != null) return;
                    u7Prior = File.ReadAllBytes(recordFile);
                    CatalogInstallRecord u7Edit = uParse(u7Prior);
                    if (u7Edit == null) return;
                    u7Edit.Written.RemoveAll(u7r => u7r.File == uMainRow);
                    u7Other = CatalogTickInstall.Serialize(u7Edit);
                    File.WriteAllBytes(recordFile, u7Other);
                },
            });
            string u7Said = uAnswer(u7);
            CatalogInstallRecord u7Before = uParse(u7Prior), u7Disk = uParse(u7Other);
            bool u7Left = u7Removed && u7Other != null && bytesAt(recordFile) == Convert.ToBase64String(u7Other) &&
                u7Before != null && u7Before.Pending != null && CatalogTickInstall.ProvenSha(u7Before, uMainRow) == shaOf(f.Main) &&
                u7Disk != null && u7Disk.Pending != null && CatalogTickInstall.ProvenSha(u7Disk, uMainRow) == null &&
                CatalogTickInstall.ProvenSha(u7Disk, HelperId + "/animations.xml") == shaOf(f.Helper) &&
                u7Disk.Written.Count == u7Before.Written.Count - 1 &&
                File.Exists(mainFile) && sha(mainFile) == shaOf(f.Main);
            string u7Next = uNext();
            string u7Question = "Updating " + (char)0x201C + "Tick pet" + (char)0x201D + " replaces your changes to these files, which the app cannot show it wrote:\n\n" +
                "- dp-tickpet\\animations.xml (sha256 " + shaOf(f.Main).Substring(0, 12) + "...)\n\n" +
                "Your copy of each is kept beside it as a .kept file. Go ahead? If one of them changes before the app gets to it, the update " +
                "stops there and that file is left as it is; a change made at the very moment it is replaced is kept beside it as a .kept file too. " +
                "Another instance of this app waits its turn; another program can still write to these files.";
            check("catalog install: catfix-1207 U7 a repair whose record another program replaced before the new row's save, with the main file's row " +
                  "taken out, is said as a changed record, never as one that already shows the bytes, and the next attempt asks once, naming it, " +
                  "and on a no keeps it (" + u7Said + " | " + u7Next + ")",
                  u7Left && u7Prior != null && u7Said == uChanged(u7Prior, u7Other) &&
                  u7Next == "1 asked (" + u7Question + "); main Replace; Ask refused: dp-tickpet\\animations.xml was kept; main as written");
            clear();
            byte[] u8Prior = null, u8Other = null;
            TickInstallOutcome u8 = run(plan(f.Variant), f.Bytes, new CatalogSeams
            {
                Fault = delegate (string step)
                {
                    if (step != uStep || u8Prior != null) return;
                    u8Prior = File.ReadAllBytes(recordFile);
                    CatalogInstallRecord u8Edit = uParse(u8Prior);
                    if (u8Edit == null) return;
                    u8Edit.Written.Add(new CatalogWrittenRow { File = uMainRow, Sha256 = shaOf(f.Main), Proof = "write" });
                    u8Other = CatalogTickInstall.Serialize(u8Edit);
                    File.WriteAllBytes(recordFile, u8Other);
                },
            });
            string u8Said = uAnswer(u8);
            CatalogInstallRecord u8Before = uParse(u8Prior), u8Disk = uParse(u8Other);
            bool u8Left = u8Other != null && bytesAt(recordFile) == Convert.ToBase64String(u8Other) &&
                u8Before != null && u8Before.Pending != null && CatalogTickInstall.ProvenSha(u8Before, uMainRow) == null &&
                CatalogTickInstall.ProvenSha(u8Before, HelperId + "/animations.xml") == shaOf(f.Helper) &&
                u8Disk != null && u8Disk.Pending != null && CatalogTickInstall.ProvenSha(u8Disk, uMainRow) == shaOf(f.Main) &&
                CatalogTickInstall.ProvenSha(u8Disk, HelperId + "/animations.xml") == shaOf(f.Helper) &&
                u8Disk.Written.Count == u8Before.Written.Count + 1 &&
                File.Exists(mainFile) && sha(mainFile) == shaOf(f.Main);
            string u8Next = uNext();
            check("catalog install: catfix-1207 U8 a first install whose record another program replaced before the main file's row was saved, with a row " +
                  "proving the bytes written added, is said as a changed record, never as one that does not show the write, and the next attempt " +
                  "asks nothing and finishes (" + u8Said + " | " + u8Next + ")",
                  u8Left && u8Prior != null && u8Said == uChanged(u8Prior, u8Other) && u8Next == uKeptNext);

            // U9 (Codex G's review of b313f8a8, F-D07): a first install; at the step between the main file's write and its row's
            // save a folder appears at the replace intent's name, and the step returns normally. The row's save cannot write
            // its intent, so it replaces nothing: the main file holds the bytes written and the pending record is the one
            // before, byte for byte, with no row for the main file (the record the app last saved, so the stop says the write
            // was not recorded). The whole answer states that and that the next attempt checks the library again; the next
            // attempt's first question, through the real Ask, is whether to set the record aside, not one about the file. The
            // folder is removed inside the case.
            clear();
            string u9Intent = Path.Combine(mainDir, CatalogTickInstall.IntentFileName);
            byte[] u9Prior = null;
            bool u9Made = false, u9Left = false;
            string u9Said = "", u9Next = "", u9First = "";
            try
            {
                TickInstallOutcome u9 = run(plan(f.Variant), f.Bytes, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (step != uStep || u9Prior != null) return;
                        u9Prior = File.ReadAllBytes(recordFile);
                        Directory.CreateDirectory(u9Intent);
                        u9Made = Directory.Exists(u9Intent);
                    },
                });
                u9Said = uAnswer(u9);
                CatalogInstallRecord u9Before = uParse(u9Prior);
                u9Left = u9Made && Directory.Exists(u9Intent) && u9Prior != null && bytesAt(recordFile) == Convert.ToBase64String(u9Prior) &&
                    u9Before != null && u9Before.Pending != null && CatalogTickInstall.ProvenSha(u9Before, uMainRow) == null &&
                    CatalogTickInstall.ProvenSha(u9Before, HelperId + "/animations.xml") == shaOf(f.Helper) &&
                    File.Exists(mainFile) && sha(mainFile) == shaOf(f.Main);
                u9Next = uNext();
                u9First = uAskedNow.Count > 0 ? uAskedNow[0] : "no question";
            }
            finally { if (Directory.Exists(u9Intent)) Directory.Delete(u9Intent, true); }
            string u9Opening = "The record of what the app installed for " + (char)0x201C + "Tick pet" + (char)0x201D + " reads whole, but ";
            check("catalog install: catfix-1207 U9 a first install whose row's save met a folder at the replace intent's name is said as not recorded, " +
                  "with no claim of what the next attempt asks, and that attempt's first question is the set-aside one (" + u9Said + " | " + u9Next + ")",
                  u9Left && !Directory.Exists(u9Intent) &&
                  u9Said == "Couldn't finish downloading Tick pet: the record could not be written: Unreadable: catalog.install.json could not be replaced: " +
                      "the record's replace intent could not be written: Changed: catalog.install.json.replacing changed since it was looked at (absent, " +
                      "now not a file (a folder or a link, not a file the app wrote)). The app wrote dp-tickpet\\animations.xml but could not record that it did. " +
                      "Download again to retry: the app checks the companion library again after the files download and pass validation." &&
                  u9First.StartsWith(u9Opening, StringComparison.Ordinal) &&
                  u9First.IndexOf("\n\nSet the record aside (it is kept beside the files as catalog.install.json.damaged", StringComparison.Ordinal) > 0 &&
                  u9First.IndexOf("- dp-tickpet\\animations.xml (", StringComparison.Ordinal) < 0);

            // N-catalog-card-token-library-scan-01 (catfix-1207): Cancel, Clear and Show what stays check the selected card's
            // token from that entry alone. With two unrelated companions installed, every look the checks make
            // (UnfinishedLookSeam, which fires for each id UnfinishedInstalls reads a record and a main file for) names no other
            // id. Each card's token is the one the pane's whole list gives it; each unchanged card still completes; a changed
            // entry and a folder removed since its card was built are still refused.
            // Round 2 (Codex G's review of 5a729810): the count is of real opens (CatalogFiles.OpenSeam, before every file
            // observation and every folder open) under either unrelated companion's folder, across the whole engine call; a
            // witness shows the counter sees the whole list's opens of those main files. Cancel and Clear prove they ran by
            // what they changed on disk.
            var cOthers = new List<string>();
            string[] cUnrelatedIds = { "dp-unrelated-a", "dp-unrelated-b" };
            Action<string> cCount = delegate (string opened)
            {
                foreach (string cId in cUnrelatedIds)
                    if (opened.IndexOf(Path.DirectorySeparatorChar + cId, StringComparison.OrdinalIgnoreCase) >= 0) cOthers.Add(opened);
            };
            Action cUnrelated = delegate { place("dp-unrelated-a", f.Main); place("dp-unrelated-b", f.Edited); };
            Func<string> cListed = delegate
            {
                CatalogUnfinished card = CatalogTickInstall.UnfinishedInstalls(library).Find(u => string.Equals(u.Id, EntryId, StringComparison.OrdinalIgnoreCase));
                return card == null ? "no card" : card.Token;
            };
            Func<string, TickInstallOutcome> cCancel = delegate (string token)
            {
                CatalogFiles.OpenSeam = cCount;
                try { return CatalogTickInstall.Cancel(EntryId, token, library, null); }
                finally { CatalogFiles.OpenSeam = null; }
            };
            Func<string, List<CatalogLeft>> cShow = delegate (string token)
            {
                CatalogFiles.OpenSeam = cCount;
                try { return CatalogTickInstall.StayingFor(EntryId, token, library); }
                finally { CatalogFiles.OpenSeam = null; }
            };
            var cSaid = new List<string>();
            unfinished();
            cUnrelated();
            // The witness: the whole library's list opens each unrelated companion's main file, and the counter sees it.
            CatalogFiles.OpenSeam = cCount;
            try { CatalogTickInstall.UnfinishedInstalls(library); }
            finally { CatalogFiles.OpenSeam = null; }
            bool cWitness = Array.TrueForAll(cUnrelatedIds, cId => cOthers.Exists(o =>
                o.EndsWith(Path.DirectorySeparatorChar + cId + Path.DirectorySeparatorChar + "animations.xml", StringComparison.OrdinalIgnoreCase)));
            cSaid.Add("witness: " + cOthers.Count + " opens");
            cOthers.Clear();
            bool cPendingBefore = File.Exists(mainFile) && File.Exists(helperFile);
            TickInstallOutcome cPending = cCancel(cListed());
            bool cPendingDone = cPendingBefore && cPending.Refusal == null && cPending.Error == null && cPending.Complete &&
                !File.Exists(mainFile) && !File.Exists(helperFile) && !File.Exists(recordFile);
            cSaid.Add("cancel: " + (cPending.Refusal ?? cPending.Error ?? "done"));
            reset();
            File.WriteAllText(Path.Combine(mainDir, "notes.txt"), "mine");
            CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            // The note cleared away by its owner: the tombstone's Clear has the record left to remove.
            File.Delete(Path.Combine(mainDir, "notes.txt"));
            cUnrelated();
            string cTombToken = cListed();
            bool cTombBefore = File.Exists(recordFile);
            TickInstallOutcome cClear = cCancel(cTombToken);
            bool cClearDone = cTombToken.StartsWith(CatalogUnfinishedState.Tombstone + "|", StringComparison.Ordinal) && cTombBefore &&
                cClear.Refusal == null && cClear.Error == null && !File.Exists(recordFile) &&
                CatalogTickInstall.CardToken(EntryId, library) == CatalogTickInstall.NoCard;
            cSaid.Add("clear: " + (cClear.Refusal ?? cClear.Error ?? "done"));
            clear();
            Directory.CreateDirectory(mainDir);
            File.WriteAllText(recordFile, "{ damaged");
            File.WriteAllText(Path.Combine(mainDir, "left.txt"), "kept");
            cUnrelated();
            string cShowToken = cListed();
            List<CatalogLeft> cShown = cShow(cShowToken);
            File.WriteAllText(recordFile, "{ damaged, and changed since the card");
            List<CatalogLeft> cChanged = cShow(cShowToken);
            cSaid.Add("show: " + (cShown == null ? "refused" : cShown.Count + " listed") + "; changed: " + (cChanged == null ? "refused" : "listed"));
            unfinished();
            cUnrelated();
            string cGoneToken = cListed();
            Directory.Delete(mainDir, true);
            TickInstallOutcome cGone = cCancel(cGoneToken);
            cSaid.Add("removed: " + (cGone.Refusal ?? cGone.Error ?? "done"));
            check("catalog install: catfix-1207 C1 Cancel, Clear and Show what stays check the selected card's token without looking at any other companion, still complete for an unchanged card, and still refuse a changed or removed entry (" +
                  string.Join("; ", cSaid.ToArray()) + "; unrelated opens: " + (cOthers.Count == 0 ? "none" : string.Join(", ", cOthers.ToArray())) + ")",
                  cWitness && cOthers.Count == 0 && cPendingDone && cClearDone &&
                  cShown != null && cShown.Exists(l => l.Path == EntryId + "\\left.txt") && cChanged == null &&
                  cGone.Refusal == CatalogTickInstall.StaleCardText(EntryId) && cGone.Removed.Count == 0);
            clear();

            // ---- item 6: the record is observed before every action, after its callback -------------------------------
            reset();
            TickInstallOutcome sixOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, new CatalogSeams
            {
                BeforeAct = delegate (string action, string file) { if (action == "remove" && file == HelperId + "/animations.xml") File.AppendAllText(recordFile, " "); },
            });
            reset();
            File.WriteAllBytes(helperFile, f.Edited);
            TickInstallOutcome sixWrite = agreed(plan(f.Second), f.Release2, new CatalogSeams
            {
                BeforeAct = delegate (string action, string file) { if (action == "write" && file == HelperId + "/animations.xml") File.AppendAllText(recordFile, " "); },
            });
            check("catalog install: 6 a record rewritten in a callback stops the very action it precedes (" + (sixOut.Error ?? "no stop") + "; " + (sixWrite.Error ?? "no stop") + ")",
                  !sixOut.Complete && sixOut.Error != null && File.Exists(helperFile) && File.Exists(mainFile) && sixOut.Removed.Count == 0 &&
                  !sixWrite.Complete && sha(helperFile) == shaOf(f.Edited));

            reset();
            int screenChanges = 0;
            string changedRecord = null;
            TickInstallOutcome screenStop = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, new CatalogSeams
            {
                BeforeTypeRemoved = delegate (string id)
                {
                    if (id != HelperId) return;
                    screenChanges++;
                    File.AppendAllText(recordFile, " ");
                    changedRecord = bytesAt(recordFile);
                },
            });
            check("catalog install: D11 a record changed by the screen callback stops the verified removal and lists the untouched helper (" +
                  (screenStop.Error ?? "no stop") + ")",
                  screenChanges == 1 && !screenStop.Complete && screenStop.Removed.Count == 0 &&
                  screenStop.Error != null && screenStop.Error.StartsWith("the record of what the app installed changed", StringComparison.Ordinal) &&
                  screenStop.Error.EndsWith("; nothing more was removed", StringComparison.Ordinal) && changedRecord == bytesAt(recordFile) &&
                  sha(helperFile) == shaOf(f.Helper) && File.Exists(mainFile) &&
                  screenStop.Left.Exists(item => item.Path == HelperId + "\\animations.xml" && item.Reason == CatalogLeftReason.NotYetRemoved));

            AbsentScheduledUninstall(check, f, reset);

            // ---- item 7: a changed or repaired record forces a new plan ------------------------------------------------
            reset();
            byte[] goodRecord = File.ReadAllBytes(recordFile);
            File.WriteAllText(recordFile, "{ damaged one");
            TickInstallPlan sevenPlan = plan(f.Variant);
            var sevenOut = new TickInstallOutcome();
            CatalogConsent sevenConsent = CatalogTickInstall.Ask(ref sevenPlan, delegate { return plan(f.Variant); }, library, "Tick pet",
                delegate (string q) { File.WriteAllBytes(recordFile, goodRecord); return true; }, sevenOut);
            bool sevenRepaired = sevenConsent == null && !File.Exists(recordFile + ".damaged") && bytesAt(recordFile) == Convert.ToBase64String(goodRecord) &&
                plan(f.Variant).RecordProblem == null && plan(f.Variant).Questions.Count == 0;
            reset();
            File.WriteAllBytes(helperFile, f.Edited);
            TickInstallPlan sevenR = plan(f.Second);
            var sevenROut = new TickInstallOutcome();
            CatalogConsent sevenRConsent = CatalogTickInstall.Ask(ref sevenR, delegate { return plan(f.Second); }, library, "Tick pet",
                delegate (string q) { File.AppendAllText(recordFile, "\n"); return true; }, sevenROut);
            TickInstallOutcome sevenRRun = sevenRConsent == null ? sevenROut : CatalogTickInstall.Execute(sevenR, f.Release2, sevenRConsent, library, f.Bundled, null);
            check("catalog install: 7 a record repaired or changed during a question forces a new plan: nothing set aside, nothing written (" +
                  (sevenOut.Refusal ?? "no refusal") + "; " + (sevenRRun.Error ?? "no stop") + ")",
                  sevenRepaired && !sevenRRun.Complete && (sevenRRun.Error ?? sevenRRun.Refusal) != null && sha(helperFile) == shaOf(f.Edited));

            // ---- item 8: a set-aside only with consent, on the same state ---------------------------------------------
            reset();
            File.WriteAllText(recordFile, "{ damaged one");
            TickInstallPlan eight = plan(f.Variant);
            CatalogTickInstall.Ask(ref eight, delegate { return plan(f.Variant); }, library, "Tick pet",
                delegate (string q) { File.WriteAllText(recordFile, "{ damaged two"); return true; }, new TickInstallOutcome());
            bool eightMoved = !File.Exists(recordFile + ".damaged") && textAt(recordFile) == "{ damaged two";
            File.WriteAllText(recordFile, "{ damaged one");
            TickInstallPlan eightNo = plan(f.Variant);
            CatalogTickInstall.Ask(ref eightNo, delegate { return plan(f.Variant); }, library, "Tick pet", delegate (string q) { return false; }, new TickInstallOutcome());
            bool eightDeclined = !File.Exists(recordFile + ".damaged");
            TickInstallPlan eightYes = plan(f.Variant);
            CatalogTickInstall.Ask(ref eightYes, delegate { return plan(f.Variant); }, library, "Tick pet", yes, new TickInstallOutcome());
            check("catalog install: 8 a set-aside renames only the record its question was about: changed then yes renames nothing, no renames nothing; WITNESS yes renames it",
                  eightMoved && eightDeclined && textAt(recordFile + ".damaged") == "{ damaged one");

            // ...and not while another operation of this app on the entry is under way (the per-entry busy lock).
            reset();
            File.WriteAllText(recordFile, "{ damaged one");
            TickInstallPlan busy = plan(f.Variant);
            var busyOut = new TickInstallOutcome();
            CatalogConsent busyConsent;
            IDisposable heldLease = CatalogTickInstall.AcquireLease(library);
            bool held = heldLease != null;
            try { busyConsent = CatalogTickInstall.Ask(ref busy, delegate { return plan(f.Variant); }, library, "Tick pet", yes, busyOut); }
            finally { if (heldLease != null) heldLease.Dispose(); }
            check("catalog install: 8 a set-aside waits for the entry's other operation: while one is under way nothing is set aside (" +
                  (busyOut.Refusal ?? "no refusal") + ")",
                  held && busyConsent == null && busyOut.Refusal == CatalogTickInstall.BusyText &&
                  !File.Exists(recordFile + ".damaged") && textAt(recordFile) == "{ damaged one");
            // Round 10 (Codex D's review of d937db83, R9-1): the busy reason is the reason only; the answer's opening says what
            // the app did not do, never "so nothing was changed" (false after a set-aside in the same action). Read whole. The
            // check above owns whether the refusal is reached; this one owns its words, once it is (cat9 Q1: one owner each).
            string busyText = CatalogTickInstall.RefusalText("Tick pet", busyOut);
            check("catalog install: R10 a download refused while another instance holds the library says only that it did not install the companion's files, never that nothing was changed (" +
                  busyText + ")",
                  busyOut.Refusal != CatalogTickInstall.BusyText ||
                  busyText == "The app did not install or update any of the companion's files: another instance of the app is changing your companion library; try again in a moment.");

            // ---- round three (Codex B's review of 1318355b): the library lease, the durable set-aside ---------------------
            // W-i, two real processes: a peer's Cancel while this process is installing. The lease makes the peer busy and
            // the install completes, recorded; without it the peer removed the pending record and the install left an
            // unrecorded main file (NotCatalog).
            clear();
            string peerCancel = null;
            TickInstallOutcome leaseInstall = run(plan(f.Variant), f.Bytes, new CatalogSeams
            {
                BeforeAct = delegate (string action, string file)
                {
                    if (action == "write" && file == EntryId + "/animations.xml" && peerCancel == null) peerCancel = RunPeer("cancel", library, EntryId);
                },
            });
            check("catalog install: R3 a peer process's cancel during an install is refused by the library's lease, and the install completes, recorded (" +
                  (peerCancel ?? "no peer") + "; " + (leaseInstall.Error ?? leaseInstall.Refusal ?? "complete") + ")",
                  peerCancel != null && peerCancel.IndexOf("complete=False|refusal=" + CatalogTickInstall.BusyText, StringComparison.Ordinal) == 0 &&
                  leaseInstall.Complete && File.Exists(mainFile) && File.Exists(recordFile) &&
                  CatalogTickInstall.KindOf(EntryId, library).Kind == CatalogKind.Recorded);

            // W-ii, two real processes: a peer's planning (with recovery) while this process replaces the record. The peer is
            // busy and leaves the live intent alone; without the lease it took the intent for an interrupted replace and
            // made the entry Damaged under a writer that then reported Complete.
            reset();
            string peerPlan = null;
            TickInstallOutcome leaseUpdate = run(plan(f.Second), f.Release2, new CatalogSeams
            {
                RecordRace = delegate (string target) { if (peerPlan == null) peerPlan = RunPeer("plan", library, EntryId); },
            });
            check("catalog install: R3 a peer process's planning during a record replace is busy and leaves the writer's intent alone (" +
                  (peerPlan ?? "no peer") + "; " + (leaseUpdate.Error ?? leaseUpdate.Refusal ?? "complete") + ")",
                  peerPlan != null && peerPlan.IndexOf("busy=True|", StringComparison.Ordinal) == 0 && leaseUpdate.Complete &&
                  CatalogTickInstall.KindOf(EntryId, library).Kind == CatalogKind.Recorded &&
                  !File.Exists(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName)) && sha(helperFile) == shaOf(f.Helper2));

            // Two processes: an uninstall's question is answered while a peer holds the library. Under the lease again,
            // the uninstall finds it busy and removes nothing.
            reset();
            System.Diagnostics.Process uninstallHolder = null;
            TickInstallOutcome heldUninstall = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library,
                delegate (string q) { uninstallHolder = HoldLease(library, 2500); return true; }, null);
            if (uninstallHolder != null) { uninstallHolder.WaitForExit(15000); uninstallHolder.Dispose(); }
            check("catalog install: R3 an uninstall answered while a peer process holds the library removes nothing (" +
                  (heldUninstall.Error ?? heldUninstall.Refusal ?? "complete") + ")",
                  uninstallHolder != null && !heldUninstall.Complete && heldUninstall.Error == CatalogTickInstall.BusyText &&
                  heldUninstall.Removed.Count == 0 && File.Exists(mainFile) && File.Exists(helperFile) && File.Exists(recordFile));

            // Two processes: a set-aside answered while a peer holds the library sets nothing aside.
            reset();
            File.WriteAllText(recordFile, "{ damaged one");
            TickInstallPlan heldAside = plan(f.Variant);
            var heldAsideOut = new TickInstallOutcome();
            System.Diagnostics.Process asideHolder = null;
            CatalogConsent heldAsideConsent = CatalogTickInstall.Ask(ref heldAside, delegate { return plan(f.Variant); }, library, "Tick pet",
                delegate (string q) { if (asideHolder == null) asideHolder = HoldLease(library, 2500); return true; }, heldAsideOut);
            if (asideHolder != null) { asideHolder.WaitForExit(15000); asideHolder.Dispose(); }
            check("catalog install: R3 a set-aside answered while a peer process holds the library sets nothing aside (" +
                  (heldAsideOut.Refusal ?? "no refusal") + ")",
                  asideHolder != null && heldAsideConsent == null && heldAsideOut.Refusal == CatalogTickInstall.BusyText &&
                  !File.Exists(recordFile + ".damaged") && textAt(recordFile) == "{ damaged one");

            // The set-aside's reservation is durable: yes to the set-aside and no to the replace keeps an edited helper a
            // member, after a restart too, and a later successful retry keeps it so.
            reset();
            File.WriteAllBytes(helperFile, f.Edited);
            File.WriteAllBytes(mainFile, f.ClassicBytes);
            CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            Directory.CreateDirectory(mainDir);
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), "{ conflict }");
            TickInstallPlan declined = plan(f.Dropped);
            var declinedOut = new TickInstallOutcome();
            var declinedAsked = new List<string>();
            CatalogConsent declinedConsent = CatalogTickInstall.Ask(ref declined, delegate { return plan(f.Dropped); }, library, "Tick pet",
                delegate (string q) { declinedAsked.Add(q); return declinedAsked.Count == 1; }, declinedOut);
            CatalogEntryKind afterDecline = CatalogTickInstall.KindOf(HelperId, library);
            fresh();
            CatalogEntryKind afterRestart = CatalogTickInstall.KindOf(HelperId, library);
            TickInstallPlan retry = plan(f.Dropped);
            CatalogConsent retryConsent = CatalogTickInstall.Ask(ref retry, delegate { return plan(f.Dropped); }, library, "Tick pet", yes, new TickInstallOutcome());
            TickInstallOutcome retried = retryConsent == null ? null : CatalogTickInstall.Execute(retry, f.MainOnly, retryConsent, library, f.Bundled, null);
            CatalogEntryKind afterRetry = CatalogTickInstall.KindOf(HelperId, library);
            check("catalog install: R3 a set-aside then a declined replace keeps an edited helper a member, after a restart and a later retry (" +
                  afterDecline + "; " + afterRestart + "; " + (retried == null ? "not run" : retried.Error ?? retried.Refusal ?? "complete") + "; " + afterRetry + ")",
                  declinedConsent == null && declinedAsked.Count == 2 && declinedOut.SetAsideAs != null &&
                  afterDecline.Kind == CatalogKind.Member && afterDecline.Entry == EntryId &&
                  afterRestart.Kind == CatalogKind.Member && retried != null && retried.Complete &&
                  afterRetry.Kind == CatalogKind.Member && sha(helperFile) == shaOf(f.Edited) &&
                  declinedAsked[1].IndexOf("a change made at the very moment it is replaced is kept beside it as a .kept file too", StringComparison.Ordinal) >= 0);

            // Round 9: what the record is called and the boundary after it are R9's checks; this one keeps the set-aside's name.
            string declinedText = CatalogTickInstall.RefusalText("Tick pet", declinedOut);
            check("catalog install: R3 a download that stops after a set-aside says the record was set aside (" + declinedText + ")",
                  declinedText.IndexOf(" was set aside as " + EntryId + "\\" + CatalogTickInstall.RecordFileName + ".damaged", StringComparison.Ordinal) > 0);

            // A set-aside's yes rechecks the damage under the lease: a conflict cleared while the question was open leaves the
            // healthy record alone.
            reset();
            byte[] healthy = File.ReadAllBytes(recordFile);
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), "{ conflict }");
            TickInstallPlan repairedPlan = plan(f.Variant);
            var repairedOut = new TickInstallOutcome();
            CatalogConsent repairedConsent = CatalogTickInstall.Ask(ref repairedPlan, delegate { return plan(f.Variant); }, library, "Tick pet",
                delegate (string q) { File.Delete(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName)); return true; }, repairedOut);
            check("catalog install: R3 a set-aside's yes rechecks the damage: a record repaired while asked is not set aside (" +
                  (repairedOut.Refusal ?? "no refusal") + ")",
                  repairedPlan.RecordProblem != null && repairedConsent == null && repairedOut.Refusal != null &&
                  repairedOut.Refusal.IndexOf("was repaired while you were deciding", StringComparison.Ordinal) >= 0 &&
                  !File.Exists(recordFile + ".damaged") && bytesAt(recordFile) == Convert.ToBase64String(healthy) &&
                  CatalogTickInstall.KindOf(EntryId, library).Kind == CatalogKind.Recorded);
            // Round 10 (R9-1): only the set-aside that stopped, never "nothing was written". Read whole, once the check above
            // has it refused with nothing set aside (that check owns the reach, this one the words).
            string repairedText = CatalogTickInstall.RefusalText("Tick pet", repairedOut);
            check("catalog install: R10 a set-aside whose record was repaired while asked says the selected record was not set aside and the companion's files were not installed, never that nothing was written (" +
                  repairedText + ")",
                  repairedConsent != null || repairedOut.SetAsideAs != null || repairedOut.SetAsideLeft != null ||
                  repairedText == "The app did not install or update any of the companion's files: the record of what the app installed for Tick pet was " +
                      "repaired while you were deciding, so it was not set aside; try again.");

            // ...and is bound to the damage as it was seen: a conflict marker replaced by another while asked (still damaged,
            // the record's bytes unchanged) is a different damage, and nothing is set aside.
            reset();
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), "{ conflict one }");
            TickInstallPlan otherDamage = plan(f.Variant);
            var otherDamageOut = new TickInstallOutcome();
            CatalogConsent otherDamageConsent = CatalogTickInstall.Ask(ref otherDamage, delegate { return plan(f.Variant); }, library, "Tick pet",
                delegate (string q) { File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), "{ conflict two }"); return true; }, otherDamageOut);
            check("catalog install: R3 a set-aside's yes is bound to the damage it was asked about: a different conflict sets nothing aside (" +
                  (otherDamageOut.Refusal ?? "no refusal") + ")",
                  otherDamageConsent == null && otherDamageOut.Refusal != null &&
                  otherDamageOut.Refusal.IndexOf("changed while you were deciding", StringComparison.Ordinal) >= 0 &&
                  !File.Exists(recordFile + ".damaged") && textAt(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName)) == "{ conflict two }");

            // ...and SetAside itself reads the record through the handle that copies it and compares it with the bytes asked
            // about: a record changed after the checks (another program's write) sets nothing aside.
            reset();
            File.WriteAllText(recordFile, "{ damaged one");
            TickInstallPlan raceAside = plan(f.Variant);
            var raceAsideOut = new TickInstallOutcome();
            CatalogConsent raceAsideConsent;
            CatalogTickInstall.SetAsideRaceSeam = delegate (string entry) { File.WriteAllText(recordFile, "{ damaged two"); };
            try { raceAsideConsent = CatalogTickInstall.Ask(ref raceAside, delegate { return plan(f.Variant); }, library, "Tick pet", yes, raceAsideOut); }
            finally { CatalogTickInstall.SetAsideRaceSeam = null; }
            check("catalog install: R3 SetAside sets aside only the bytes it was asked about, read through the handle that keeps them (" +
                  (raceAsideOut.Refusal ?? "no refusal") + ")",
                  raceAsideConsent == null && raceAsideOut.Refusal != null && raceAsideOut.Refusal.IndexOf("changed while you were deciding", StringComparison.Ordinal) >= 0 &&
                  !File.Exists(recordFile + ".damaged") && textAt(recordFile) == "{ damaged two");
            // Round 10 (R9-1): the same, from SetAside's own read. Read whole, once refused with nothing set aside.
            string raceAsideText = CatalogTickInstall.RefusalText("Tick pet", raceAsideOut);
            check("catalog install: R10 a set-aside whose record changed before its copy says the selected record was not set aside and the companion's files were not installed, never that nothing was written (" +
                  raceAsideText + ")",
                  raceAsideConsent != null || raceAsideOut.SetAsideAs != null || raceAsideOut.SetAsideLeft != null ||
                  raceAsideText == "The app did not install or update any of the companion's files: the record changed while you were deciding, so it was not set aside.");

            // ---- round three, Codex B's review of 80ca4d63 ---------------------------------------------------------------
            // The retirement is bound to the damage that authorized it through the change: the conflict marker cleared at
            // the last seam before SetAside keeps the healthy installed record (80ca4d63 retired it).
            reset();
            string healthyBytes = bytesAt(recordFile);
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), "{ conflict }");
            TickInstallPlan clearedLate = plan(f.Variant);
            var clearedLateOut = new TickInstallOutcome();
            CatalogConsent clearedLateConsent;
            CatalogTickInstall.SetAsideRaceSeam = delegate (string entry) { File.Delete(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName)); };
            try { clearedLateConsent = CatalogTickInstall.Ask(ref clearedLate, delegate { return plan(f.Variant); }, library, "Tick pet", yes, clearedLateOut); }
            finally { CatalogTickInstall.SetAsideRaceSeam = null; }
            CatalogInstallRecord afterClearedLate = recordNow();
            check("catalog install: R3 a conflict repaired just before SetAside keeps the healthy installed record (" +
                  (clearedLateOut.Refusal ?? "no refusal") + ")",
                  clearedLateConsent == null && clearedLateOut.Refusal != null && clearedLateOut.Refusal.IndexOf("repaired or changed", StringComparison.Ordinal) >= 0 &&
                  bytesAt(recordFile) == healthyBytes && afterClearedLate != null && afterClearedLate.Installed != null && afterClearedLate.Pending == null &&
                  !File.Exists(recordFile + ".damaged"));
            // ...and held still through the record's replacement: the marker cannot be deleted while SetAside retires the record.
            reset();
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), "{ conflict }");
            TickInstallPlan heldDamage = plan(f.Variant);
            string deleteDuringRetire = "not tried";
            var heldDamageOut = new TickInstallOutcome();
            CatalogTickInstall.SetAsideHeldSeam = delegate (string entry)
            {
                try { File.Delete(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName)); deleteDuringRetire = "deleted"; }
                catch (IOException ex) { deleteDuringRetire = "refused: " + ex.GetType().Name; }
                catch (UnauthorizedAccessException ex) { deleteDuringRetire = "refused: " + ex.GetType().Name; }
            };
            try
            {
                CatalogTickInstall.Ask(ref heldDamage, delegate { return plan(f.Variant); }, library, "Tick pet",
                    delegate (string q) { return q.StartsWith("The record", StringComparison.Ordinal); }, heldDamageOut);
            }
            finally { CatalogTickInstall.SetAsideHeldSeam = null; }
            check("catalog install: R3 the damage that authorized a set-aside is held still while the record is retired (" + deleteDuringRetire + ")",
                  deleteDuringRetire.StartsWith("refused", StringComparison.Ordinal) && heldDamageOut.SetAsideAs != null &&
                  File.Exists(recordFile + ".damaged"));

            // The operation is decided before a damaged plan returns: an installed companion's set-aside records an update,
            // an interrupted first download's an install.
            reset();
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), "{ conflict }");
            File.WriteAllBytes(mainFile, f.ClassicBytes);
            TickInstallPlan updateAside = plan(f.Variant);
            CatalogTickInstall.Ask(ref updateAside, delegate { return plan(f.Variant); }, library, "Tick pet", delegate (string q) { return q.StartsWith("The record", StringComparison.Ordinal); }, new TickInstallOutcome());
            CatalogInstallRecord updateAsideRecord = recordNow();
            clear();
            run(plan(f.Variant), f.Bytes, faultAt("write:" + EntryId));
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), "{ conflict }");
            TickInstallPlan installAside = plan(f.Variant);
            CatalogTickInstall.Ask(ref installAside, delegate { return plan(f.Variant); }, library, "Tick pet", delegate (string q) { return q.StartsWith("The record", StringComparison.Ordinal); }, new TickInstallOutcome());
            CatalogInstallRecord installAsideRecord = recordNow();
            List<CatalogUnfinished> asideCards = CatalogTickInstall.UnfinishedInstalls(library);
            check("catalog install: R3 a set-aside records the operation it was for: an update of an installed companion, an install of an interrupted download (" +
                  (updateAsideRecord == null || updateAsideRecord.Pending == null ? "none" : updateAsideRecord.Pending.Operation) + "; " +
                  (installAsideRecord == null || installAsideRecord.Pending == null ? "none" : installAsideRecord.Pending.Operation) + ")",
                  updateAsideRecord != null && updateAsideRecord.Pending != null && updateAsideRecord.Pending.Operation == "update" &&
                  installAsideRecord != null && installAsideRecord.Pending != null && installAsideRecord.Pending.Operation == "install" &&
                  asideCards.Exists(u => u.Id == EntryId && u.State == CatalogUnfinishedState.Pending && u.Reason == "install"));

            // ---- round three, Codex B's review of 536c5d35 ---------------------------------------------------------------
            // A first install interrupted at its commit (its main file written, nothing installed) stays an install through
            // a set-aside, and the unfinished card says so.
            clear();
            run(plan(f.Variant), f.Bytes, faultAt("commit"));
            CatalogInstallRecord atCommitBefore = recordNow();
            bool atCommitShape = File.Exists(mainFile) && atCommitBefore != null && atCommitBefore.Installed == null &&
                atCommitBefore.Pending != null && atCommitBefore.Pending.Operation == "install";
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), "{ conflict }");
            TickInstallPlan atCommit = plan(f.Variant);
            CatalogTickInstall.Ask(ref atCommit, delegate { return plan(f.Variant); }, library, "Tick pet",
                delegate (string q) { return q.StartsWith("The record", StringComparison.Ordinal); }, new TickInstallOutcome());
            CatalogInstallRecord atCommitRecord = recordNow();
            check("catalog install: R3 a first install interrupted at its commit stays an install through a set-aside (" +
                  (atCommitRecord == null || atCommitRecord.Pending == null ? "none" : atCommitRecord.Pending.Operation) + ")",
                  atCommitShape && atCommitRecord != null && atCommitRecord.Pending != null && atCommitRecord.Pending.Operation == "install" &&
                  CatalogTickInstall.UnfinishedInstalls(library).Exists(u => u.Id == EntryId && u.State == CatalogUnfinishedState.Pending && u.Reason == "install"));

            // ...and a retry of it, interrupted again, is still an install.
            clear();
            run(plan(f.Variant), f.Bytes, faultAt("commit"));
            TickInstallPlan retryAtCommit = plan(f.Variant);
            run(retryAtCommit, f.Bytes, faultAt("commit"));
            CatalogInstallRecord retryRecord = recordNow();
            check("catalog install: R3 a retried first install interrupted at its commit is still an install (" +
                  (retryAtCommit.Operation ?? "none") + "; " + (retryRecord == null || retryRecord.Pending == null ? "none" : retryRecord.Pending.Operation) + ")",
                  retryAtCommit.Operation == "install" && retryRecord != null && retryRecord.Installed == null &&
                  retryRecord.Pending != null && retryRecord.Pending.Operation == "install");

            // An unreleased build's record (bl/c's catalog.pack.json) selected for a set-aside is held still while the
            // record is replaced: a write at the seam inside the hold is refused, and the set-aside completes, the original
            // bytes kept aside and the file retired.
            string packFile = Path.Combine(mainDir, CatalogTickInstall.UnreleasedRecordFileName);
            clear();
            place(EntryId, f.Main);
            File.WriteAllText(packFile, "{ \"schema\": 2 }");
            TickInstallPlan legacyAside = plan(f.Variant);
            string legacySelected = legacyAside.SetAsideFile;
            string legacyWrite = "not tried";
            var legacyOut = new TickInstallOutcome();
            CatalogTickInstall.SetAsideHeldSeam = delegate (string entry)
            {
                try { File.WriteAllText(packFile, "{ newer }"); legacyWrite = "written"; }
                catch (IOException ex) { legacyWrite = "refused: " + ex.GetType().Name; }
                catch (UnauthorizedAccessException ex) { legacyWrite = "refused: " + ex.GetType().Name; }
            };
            try
            {
                CatalogTickInstall.Ask(ref legacyAside, delegate { return plan(f.Variant); }, library, "Tick pet",
                    delegate (string q) { return q.IndexOf("\n\nSet catalog.pack.json aside (", StringComparison.Ordinal) >= 0; }, legacyOut);
            }
            finally { CatalogTickInstall.SetAsideHeldSeam = null; }
            check("catalog install: R3 an unreleased build's record is held still while it is set aside (" + legacyWrite + "; " +
                  (legacyOut.SetAsideAs ?? legacyOut.Refusal ?? "nothing") + ")",
                  legacySelected == CatalogTickInstall.UnreleasedRecordFileName && legacyWrite.StartsWith("refused", StringComparison.Ordinal) &&
                  legacyOut.SetAsideAs != null && !File.Exists(packFile) && textAt(packFile + ".damaged") == "{ \"schema\": 2 }" && File.Exists(recordFile));

            // ...and when it changes after it is let go, before it is removed, the set-aside is undone and nothing is
            // reported as done: no record, no copy, the newer bytes where they were.
            clear();
            place(EntryId, f.Main);
            File.WriteAllText(packFile, "{ \"schema\": 2 }");
            TickInstallPlan legacyLate = plan(f.Variant);
            var legacyLateOut = new TickInstallOutcome();
            CatalogConsent legacyLateConsent;
            CatalogTickInstall.SetAsideRetireSeam = delegate (string entry) { File.WriteAllText(packFile, "{ newer }"); };
            try { legacyLateConsent = CatalogTickInstall.Ask(ref legacyLate, delegate { return plan(f.Variant); }, library, "Tick pet", yes, legacyLateOut); }
            finally { CatalogTickInstall.SetAsideRetireSeam = null; }
            check("catalog install: R3 an unreleased build's record changed before its removal undoes the set-aside (" +
                  (legacyLateOut.Refusal ?? "no refusal") + ")",
                  legacyLateConsent == null && legacyLateOut.SetAsideAs == null && legacyLateOut.Refusal != null &&
                  legacyLateOut.Refusal.IndexOf("so the record was not set aside", StringComparison.Ordinal) >= 0 &&
                  !File.Exists(recordFile) && !File.Exists(packFile + ".damaged") && textAt(packFile) == "{ newer }");

            // ...and when the fresh record was changed too, it is not taken back: the copy stays and the answer says so.
            clear();
            place(EntryId, f.Main);
            File.WriteAllText(packFile, "{ \"schema\": 2 }");
            TickInstallPlan legacyBoth = plan(f.Variant);
            var legacyBothOut = new TickInstallOutcome();
            CatalogTickInstall.SetAsideRetireSeam = delegate (string entry)
            {
                File.WriteAllText(packFile, "{ newer }");
                File.WriteAllText(recordFile, "{ another writer }");
            };
            try { CatalogTickInstall.Ask(ref legacyBoth, delegate { return plan(f.Variant); }, library, "Tick pet", yes, legacyBothOut); }
            finally { CatalogTickInstall.SetAsideRetireSeam = null; }
            // Round 11 (cat10 R11-2): the fresh record stays, so the set-aside happened: the answer is the stopped one, with the
            // copy by name (this check owns that reach; the one after it the words).
            string legacyBothCopy = EntryId + "\\" + CatalogTickInstall.UnreleasedRecordFileName + ".damaged";
            bool legacyBothReached = legacyBothOut.SetAsideAs == legacyBothCopy && legacyBothOut.SetAsideStopped;
            check("catalog install: R3 a set-aside it cannot take back keeps its copy and says so (" + (legacyBothOut.Refusal ?? "no refusal") + ")",
                  legacyBothReached && legacyBothOut.Refusal != null &&
                  legacyBothOut.Refusal.IndexOf("could not be taken back", StringComparison.Ordinal) >= 0 &&
                  textAt(packFile + ".damaged") == "{ \"schema\": 2 }" && textAt(recordFile) == "{ another writer }" && textAt(packFile) == "{ newer }");
            Func<byte[], string> seen12 = delegate (byte[] b) { return b == null ? "none" : "sha256 " + shaOf(b).Substring(0, 12) + "..."; };
            string legacyBothText = CatalogTickInstall.RefusalText("Tick pet", legacyBothOut);
            // The stopped answer's opening and boundary are the R7 and R8 checks' (cat9 Q1: one owner each); this one owns the
            // whole answer's words once the check above has it reached. catfix-1207 (N-catalog-setaside-result-subject-01): gated
            // on the reach alone, never on the opening it checks, which let a wrong subject pass; with no record the stand-in
            // the question named is the subject.
            check("catalog install: R11 a set-aside whose fresh record could not be taken back is said as done: the copy by name, the fresh record written, and why the app stopped, never that it was not set aside (" +
                  legacyBothText + ")",
                  !legacyBothReached ||
                  legacyBothText == "The file " + EntryId + "\\catalog.pack.json, found where the app has no install record for “Tick pet”, was copied as " +
                      legacyBothCopy + " and a fresh record was written; the unreleased " +
                      "build's record changed while it was being set aside (Changed: catalog.pack.json holds other bytes than the app expected (" +
                      seen12(new UTF8Encoding(false).GetBytes("{ newer }")) + ")), and the fresh record could not be taken back (the record was not " +
                      "removed: Changed: catalog.install.json holds other bytes than the app expected (" +
                      seen12(new UTF8Encoding(false).GetBytes("{ another writer }")) + ")); its copy is kept as catalog.pack.json.damaged. The app " +
                      "stopped there, before installing or updating any of the companion's files.");

            // N-catalog-setaside-result-subject-01 (catfix-1207): with no install record and the main file present, a yes to the
            // question about a readable stand-in (catalog.pack.json, or a conflict marker alone) and a no to the replace question
            // after it end with an answer, read from the formatter the pane shows (UnfinishedText), that names the stand-in and
            // its kept copy and never a damaged record (SA1); an error in Execute after the set-aside opens the same way (SA2).
            // The main file's bytes and the kept copy's are checked apart from the words. The damaged-record (R10 "an error
            // after a set-aside") and in-conflict ("which read whole but was in conflict") answers keep their own checks.
            var saOneSaid = new List<string>();
            var saTwoSaid = new List<string>();
            bool saOne = true, saTwo = true;
            foreach (string standIn in new[] { CatalogTickInstall.UnreleasedRecordFileName, CatalogTickInstall.ConflictFileName })
            {
                string standInPath = Path.Combine(mainDir, standIn);
                // Round 2 (Codex G's review of 5a729810): written as bytes and compared as bytes; each whole answer is written
                // out here, not built from the production refusal.
                byte[] standInBytes = new UTF8Encoding(false).GetBytes("{ \"schema\": 2, \"stand-in\": \"" + standIn + "\" }");
                string keptAs = EntryId + "\\" + standIn + ".damaged";
                string subject = "The file " + EntryId + "\\" + standIn + ", found where the app has no install record for “Tick pet”,";
                Func<List<string>, bool> askedInOrder = delegate (List<string> questions)
                {
                    return questions.Count == 2 &&
                        questions[0].StartsWith("The app found no install record for “Tick pet”. It found a readable file at " + standIn + " instead.", StringComparison.Ordinal) &&
                        questions[1].StartsWith("Updating “Tick pet” replaces your changes to these files", StringComparison.Ordinal);
                };

                clear();
                place(EntryId, f.Main);
                File.WriteAllBytes(standInPath, standInBytes);
                TickInstallPlan noPlan = plan(f.Variant);
                var noOut = new TickInstallOutcome();
                var noAsked = new List<string>();
                CatalogConsent noConsent = CatalogTickInstall.Ask(ref noPlan, delegate { return plan(f.Variant); }, library, "Tick pet",
                    delegate (string q) { noAsked.Add(q); return noAsked.Count == 1; }, noOut);
                string noShown;
                string noText = noOut.Refusal == null ? "no refusal" : CatalogTickInstall.UnfinishedText("Tick pet", noOut, false, out noShown);
                string noKept = noOut.SetAsideAs;
                saOneSaid.Add(noText);
                saOne &= noConsent == null && askedInOrder(noAsked) && noKept == keptAs &&
                    bytesAt(Path.Combine(library, keptAs)) == Convert.ToBase64String(standInBytes) && sha(mainFile) == shaOf(f.Main) &&
                    noText == subject + " was set aside as " + keptAs + ". The app stopped before installing or updating any of the companion's files: " +
                        EntryId + "\\animations.xml was kept.";

                clear();
                place(EntryId, f.Main);
                File.WriteAllBytes(standInPath, standInBytes);
                string errBefore = null, errAfter = null;
                TickInstallPlan errPlan = plan(f.Variant);
                var errAsk = new TickInstallOutcome();
                var errAsked = new List<string>();
                CatalogConsent errConsent = CatalogTickInstall.Ask(ref errPlan, delegate { return plan(f.Variant); }, library, "Tick pet",
                    delegate (string q) { errAsked.Add(q); return true; }, errAsk);
                TickInstallOutcome errRun = errConsent == null ? null : CatalogTickInstall.Execute(errPlan, f.Bytes, errConsent, library, f.Bundled, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (step != "execute:check:" + EntryId || errBefore != null) return;
                        errBefore = sha(recordFile);
                        File.AppendAllText(recordFile, " ");
                        errAfter = sha(recordFile);
                    },
                }, errAsk);
                string errStatus;
                string errText = errRun == null || errRun.Error == null ? "no error: " + (errAsk.Refusal ?? "consented") :
                    CatalogTickInstall.UnfinishedText("Tick pet", errRun, false, out errStatus);
                string errKept = errRun == null ? null : errRun.SetAsideAs;
                saTwoSaid.Add(errText);
                saTwo &= errRun != null && !errRun.Complete && askedInOrder(errAsked) && errKept == keptAs &&
                    bytesAt(Path.Combine(library, keptAs)) == Convert.ToBase64String(standInBytes) && sha(mainFile) == shaOf(f.Main) &&
                    errBefore != null && errAfter != null &&
                    errText == subject + " was set aside as " + keptAs + ". Couldn't finish downloading Tick pet: the record of what the app installed " +
                        "changed while this was under way (sha256 " + errBefore.Substring(0, 12).ToLowerInvariant() + "..., now sha256 " +
                        errAfter.Substring(0, 12).ToLowerInvariant() + "...), so the app stopped before writing any of the companion's files. " +
                        "Download again to retry: the app checks the companion library again after the files download and pass validation.";
            }
            check("catalog install: catfix-1207 SA1 with no install record, a yes to setting a readable stand-in aside and a no to the replace end with an answer naming that file and its kept copy, never a damaged record (" +
                  string.Join(" | ", saOneSaid.ToArray()) + ")", saOne);
            check("catalog install: catfix-1207 SA2 with no install record, an error after a stand-in was set aside opens by naming that file and its kept copy, never a damaged record (" +
                  string.Join(" | ", saTwoSaid.ToArray()) + ")", saTwo);
            clear();

            // N-catalog-oversized-standin-loop-01 (catfix-1207): with no record, a stand-in of 1,048,577 bytes (one past the
            // 1 MiB a record may be) is never read through in the whole planning pass and Ask (CatalogFiles.PayloadReadSeam
            // counts each file read to be hashed), no set-aside is asked, its bytes stay, and the answer names the file and
            // the limit; at exactly 1,048,576 bytes it is asked about and set aside as before, its copy identical and a fresh
            // record written. StandInObserveSeam stays null: it would replace the very look under test. O1 is catalog.pack.json,
            // O2 a lone conflict marker.
            var oSaid = new List<string>[] { new List<string>(), new List<string>() };
            var oOk = new[] { true, true };
            string[] oNames = { CatalogTickInstall.UnreleasedRecordFileName, CatalogTickInstall.ConflictFileName };
            for (int oi = 0; oi < oNames.Length; oi++)
            {
                string oName = oNames[oi];
                string oPath = Path.Combine(mainDir, oName);
                foreach (int oSize in new[] { 1024 * 1024 + 1, 1024 * 1024 })
                {
                    clear();
                    place(EntryId, f.Main);
                    var oBytes = new byte[oSize];
                    for (int b = 0; b < oBytes.Length; b++) oBytes[b] = (byte)'x';
                    File.WriteAllBytes(oPath, oBytes);
                    int oReads = 0;
                    var oAsked = new List<string>();
                    var oOut = new TickInstallOutcome();
                    CatalogConsent oConsent;
                    CatalogFiles.PayloadReadSeam = delegate (string p)
                    {
                        if (p.EndsWith("\\" + oName, StringComparison.OrdinalIgnoreCase)) oReads++;
                    };
                    try
                    {
                        TickInstallPlan oPlan = plan(f.Variant);
                        oConsent = CatalogTickInstall.Ask(ref oPlan, delegate { return plan(f.Variant); }, library, "Tick pet",
                            delegate (string q) { oAsked.Add(q); return true; }, oOut);
                    }
                    finally { CatalogFiles.PayloadReadSeam = null; }
                    string oText = oOut.Refusal != null ? CatalogTickInstall.RefusalText("Tick pet", oOut) : "consented; set aside as " + (oOut.SetAsideAs ?? "nothing");
                    oSaid[oi].Add(oSize + " bytes: " + oReads + " reads, " + oAsked.Count + " questions; " + oText);
                    if (oSize > 1024 * 1024)
                        oOk[oi] &= oReads == 0 && oAsked.Count == 0 && oConsent == null && oOut.SetAsideAs == null &&
                            sha(oPath) == shaOf(oBytes) && sha(mainFile) == shaOf(f.Main) &&
                            oText == CatalogTickInstall.NotInstalledText + "the app found no install record, and the file at the name " + oName +
                                " is larger than 1 MiB (1048576 bytes), the most the app reads of a record, so the app did not read it." &&
                            oText.IndexOf("while you were deciding", StringComparison.Ordinal) < 0;
                    else
                    {
                        CatalogRecordRead oRecord = CatalogTickInstall.ReadRecord(EntryId, library);
                        oOk[oi] &= oAsked.Count == 2 &&
                            oAsked[0].StartsWith("The app found no install record for “Tick pet”. It found a readable file at " + oName + " instead.", StringComparison.Ordinal) &&
                            oConsent != null && oOut.SetAsideAs == EntryId + "\\" + oName + ".damaged" &&
                            sha(oPath + ".damaged") == shaOf(oBytes) && !File.Exists(oPath) &&
                            oRecord.Status == CatalogRecordStatus.Valid && sha(mainFile) == shaOf(f.Main);
                    }
                }
            }
            check("catalog install: catfix-1207 O1 a catalog.pack.json one byte past 1 MiB is never read, asked about or set aside, and is named with the limit; at exactly 1 MiB it is set aside as before (" +
                  string.Join(" | ", oSaid[0].ToArray()) + ")", oOk[0]);
            check("catalog install: catfix-1207 O2 a lone conflict marker one byte past 1 MiB is never read, asked about or set aside, and is named with the limit; at exactly 1 MiB it is set aside as before (" +
                  string.Join(" | ", oSaid[1].ToArray()) + ")", oOk[1]);
            clear();

            // The peer's confinement covers the lease's own folder: a library.locks that is a link elsewhere is refused, and
            // no lock file is made at its target.
            string locksProbe = Path.Combine(Path.GetTempPath(), "dp-tickvariant-probe-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string locksTarget = Path.Combine(locksProbe, "elsewhere");
            Directory.CreateDirectory(Path.Combine(locksProbe, "library"));
            Directory.CreateDirectory(locksTarget);
            bool locksLinked = MakeJunction(Path.Combine(locksProbe, "library.locks"), locksTarget);
            // A bad duration would return 2 after admission; a refusal must return 3 before then.
            string locksPeer = locksLinked ? RunPeer("hold", Path.Combine(locksProbe, "library"), "invalid", Path.Combine(locksProbe, "hold.txt")) : "no junction";
            bool locksClean = !File.Exists(Path.Combine(locksTarget, "library.lock"));
            try { if (locksLinked) Directory.Delete(Path.Combine(locksProbe, "library.locks"), false); } catch (Exception) { }
            try { if (File.Exists(Path.Combine(locksTarget, "library.lock"))) File.Delete(Path.Combine(locksTarget, "library.lock")); } catch (Exception) { }
            try { if (File.Exists(Path.Combine(locksProbe, "hold.txt"))) File.Delete(Path.Combine(locksProbe, "hold.txt")); } catch (Exception) { }
            try { Directory.Delete(locksTarget, false); } catch (Exception) { }
            try { Directory.Delete(Path.Combine(locksProbe, "library"), false); } catch (Exception) { }
            try { Directory.Delete(locksProbe, false); } catch (Exception) { }
            check("catalog install: R3 the peer's confinement covers the library's lease folder: a link there is refused (" + locksPeer + ")",
                  locksLinked && locksPeer == "exit 3" && locksClean && !Directory.Exists(locksProbe));

            // Exercise admission directly. None of these probes should open the lease for writing or create a result.
            string leafFixture = Path.Combine(Path.GetTempPath(), "dp-tickvariant-" + Guid.NewGuid().ToString("N"));
            string leafLibrary = Path.Combine(leafFixture, "library"), leafOutput = Path.Combine(leafFixture, "peer.txt");
            string leaseFolder = leafLibrary + ".locks", leaseFile = Path.Combine(leaseFolder, "library.lock");
            Directory.CreateDirectory(leafLibrary);
            try
            {
                bool missingFolder = PeerConfined(leafLibrary, leafOutput);
                Directory.CreateDirectory(leaseFolder);
                bool missingFile = PeerConfined(leafLibrary, leafOutput);
                File.WriteAllText(leaseFile, "existing lease");
                bool ordinary = PeerConfined(leafLibrary, leafOutput) && File.ReadAllText(leaseFile) == "existing lease";
                File.Delete(leaseFile);
                Directory.CreateDirectory(leaseFile);
                check("catalog install: the peer admits a missing or ordinary lease file and refuses a directory at its name",
                      missingFolder && missingFile && ordinary && !PeerConfined(leafLibrary, leafOutput) && !File.Exists(leafOutput));
                check("catalog install: the peer refuses a redirected, multiply linked or unresolved lease file",
                      !CatalogFiles.PeerLeaseEntryMatches(FileAttributes.ReparsePoint, 1, false, leaseFile, leaseFile) &&
                      !CatalogFiles.PeerLeaseEntryMatches(FileAttributes.Normal, 2, false, leaseFile, leaseFile) &&
                      !CatalogFiles.PeerLeaseEntryMatches(FileAttributes.Normal, 1, false, leafOutput, leaseFile) &&
                      !CatalogFiles.PeerLeaseEntryMatches(FileAttributes.Normal, 1, false, null, leaseFile));
            }
            finally { Directory.Delete(leafFixture, true); }

            // ---- round three, Codex B's review of ee875b4f ---------------------------------------------------------------
            // An undone set-aside says nothing was set aside and nothing was written only when its copy is confirmed gone: a
            // copy another program has open is named as still there and an edited one as unverified, at each of the three
            // places a set-aside is undone (its removal failing, the damage changed, the damage not held still).
            string copyFile = packFile + ".damaged";
            string copyShown = EntryId + "\\" + CatalogTickInstall.UnreleasedRecordFileName + ".damaged";
            var copyHandles = new List<FileStream>();
            Action<string> openCopy = delegate (string entry) { copyHandles.Add(new FileStream(copyFile, FileMode.Open, FileAccess.Read, FileShare.Read)); };
            Func<Action<string>, Action<string>, TickInstallOutcome> undoWith = delegate (Action<string> afterCopy, Action<string> beforeRetire)
            {
                clear();
                place(EntryId, f.Main);
                File.WriteAllText(packFile, "{ \"schema\": 2 }");
                TickInstallPlan p = plan(f.Variant);
                var o = new TickInstallOutcome();
                CatalogTickInstall.SetAsideCopiedSeam = afterCopy;
                CatalogTickInstall.SetAsideRetireSeam = beforeRetire;
                try { CatalogTickInstall.Ask(ref p, delegate { return plan(f.Variant); }, library, "Tick pet", yes, o); }
                finally
                {
                    CatalogTickInstall.SetAsideCopiedSeam = null;
                    CatalogTickInstall.SetAsideRetireSeam = null;
                    foreach (FileStream h in copyHandles) h.Dispose();
                    copyHandles.Clear();
                }
                return o;
            };
            Func<TickInstallOutcome, string> refusalOf = delegate (TickInstallOutcome o) { return o.Refusal ?? "no refusal"; };
            Func<TickInstallOutcome, bool> notComplete = delegate (TickInstallOutcome o)
            { return o.SetAsideAs == null && o.Refusal != null && o.Refusal.IndexOf("nothing was written", StringComparison.Ordinal) < 0; };

            TickInstallOutcome undoneOpen = undoWith(null, delegate (string entry) { File.WriteAllText(packFile, "{ newer }"); openCopy(entry); });
            check("catalog install: R3 a set-aside undone with its copy open says the copy is still there (" + refusalOf(undoneOpen) + ")",
                  notComplete(undoneOpen) && undoneOpen.Refusal.IndexOf("still there as " + copyShown, StringComparison.Ordinal) >= 0 &&
                  textAt(copyFile) == "{ \"schema\": 2 }" && !File.Exists(recordFile) && textAt(packFile) == "{ newer }");

            TickInstallOutcome undoneEdited = undoWith(null, delegate (string entry) { File.WriteAllText(packFile, "{ newer }"); File.WriteAllText(copyFile, "{ edited }"); });
            check("catalog install: R3 a set-aside undone with its copy edited names the copy as unverified (" + refusalOf(undoneEdited) + ")",
                  notComplete(undoneEdited) && undoneEdited.Refusal.IndexOf(copyShown + ", was changed since it was made", StringComparison.Ordinal) >= 0 &&
                  undoneEdited.Refusal.IndexOf("unverified", StringComparison.Ordinal) >= 0 && textAt(copyFile) == "{ edited }" && !File.Exists(recordFile));

            TickInstallOutcome changedOpen = undoWith(delegate (string entry) { File.WriteAllText(packFile, "{ newer }"); openCopy(entry); }, null);
            check("catalog install: R3 a set-aside refused on a changed damage with its copy open says the copy is still there (" + refusalOf(changedOpen) + ")",
                  notComplete(changedOpen) && changedOpen.Refusal.StartsWith("the record was repaired or changed while you were deciding", StringComparison.Ordinal) &&
                  changedOpen.Refusal.IndexOf("still there as " + copyShown, StringComparison.Ordinal) >= 0 &&
                  textAt(copyFile) == "{ \"schema\": 2 }" && !File.Exists(recordFile));

            TickInstallOutcome unheldOpen = undoWith(delegate (string entry)
            {
                copyHandles.Add(new FileStream(packFile, FileMode.Open, FileAccess.Read, FileShare.None));
                openCopy(entry);
            }, null);
            check("catalog install: R3 a set-aside that cannot hold its damage still, with its copy open, says the copy is still there (" + refusalOf(unheldOpen) + ")",
                  notComplete(unheldOpen) && unheldOpen.Refusal.StartsWith("the record's conflict state could not be held still", StringComparison.Ordinal) &&
                  unheldOpen.Refusal.IndexOf("still there as " + copyShown, StringComparison.Ordinal) >= 0 &&
                  textAt(copyFile) == "{ \"schema\": 2 }" && !File.Exists(recordFile));

            // ---- round three, Codex B's review of feddb663 ---------------------------------------------------------------
            // The entry folder renamed just after the copy is made: the copy is neither verified nor removed, and the answer
            // says so by the name it was created under, the entry named once, with no claim of an undo; the moved copy and
            // the moved record stay intact, and no record is written.
            string movedDir = mainDir + "-moved";
            TickInstallOutcome movedAway = undoWith(delegate (string entry) { Directory.Move(mainDir, movedDir); }, null);
            check("catalog install: R3 a set-aside whose folder was moved after the copy says the copy could not be verified or removed (" +
                  refusalOf(movedAway) + ")",
                  notComplete(movedAway) &&
                  movedAway.Refusal.IndexOf("the app could not verify or remove the copy created as " + copyShown + " (" + EntryId + " is not there)", StringComparison.Ordinal) >= 0 &&
                  movedAway.Refusal.IndexOf("still there", StringComparison.Ordinal) < 0 &&
                  textAt(Path.Combine(movedDir, CatalogTickInstall.UnreleasedRecordFileName + ".damaged")) == "{ \"schema\": 2 }" &&
                  textAt(Path.Combine(movedDir, CatalogTickInstall.UnreleasedRecordFileName)) == "{ \"schema\": 2 }" &&
                  !File.Exists(Path.Combine(movedDir, CatalogTickInstall.RecordFileName)) && !Directory.Exists(mainDir));

            // Repeat the backup-open failure with an occupied entry name. The original copy and the new file must both survive.
            const string placeholder = "entry name occupied";
            TickInstallOutcome replacedFolder = undoWith(delegate (string entry)
            {
                Directory.Move(mainDir, movedDir);
                File.WriteAllText(mainDir, placeholder);
            }, null);
            try
            {
                string reason = refusalOf(replacedFolder);
                check("catalog install: a file in place of the backup folder leaves the named copy and the replacement intact (" + reason + ")",
                      notComplete(replacedFolder) && replacedFolder.SetAsideLeft == copyShown &&
                      reason.Contains("the app could not verify or remove the copy created as " + copyShown + " (" + CatalogFiles.LinkReason + ")") &&
                      !reason.Contains("still there") && textAt(mainDir) == placeholder &&
                      textAt(Path.Combine(movedDir, CatalogTickInstall.UnreleasedRecordFileName + ".damaged")) == "{ \"schema\": 2 }" &&
                      textAt(Path.Combine(movedDir, CatalogTickInstall.UnreleasedRecordFileName)) == "{ \"schema\": 2 }" &&
                      !File.Exists(Path.Combine(movedDir, CatalogTickInstall.RecordFileName)));
            }
            finally { File.Delete(mainDir); }

            // Execute compares the files the operation would leave with the approved plan's: a note that appears in a dropped
            // helper's folder while the replace question is open stops the update before any write; on the retry the note is
            // in the result.
            reset();
            File.WriteAllBytes(mainFile, f.ClassicBytes);
            TickInstallPlan dropAsked = plan(f.Dropped);
            CatalogConsent dropConsent = CatalogTickInstall.Ask(ref dropAsked, delegate { return plan(f.Dropped); }, library, "Tick pet",
                delegate (string q) { File.WriteAllText(Path.Combine(helperDir, "notes.txt"), "mine"); return true; }, new TickInstallOutcome());
            TickInstallOutcome dropStopped = dropConsent == null ? null : CatalogTickInstall.Execute(dropAsked, f.MainOnly, dropConsent, library, f.Bundled, null);
            bool dropNothing = dropStopped != null && !dropStopped.Complete && dropStopped.Refusal != null &&
                dropStopped.Refusal.IndexOf("changed since the plan was made", StringComparison.Ordinal) >= 0 && sha(mainFile) == shaOf(f.ClassicBytes);
            TickInstallPlan dropRetry = plan(f.Dropped);
            TickInstallOutcome dropDone = agreed(dropRetry, f.MainOnly, null);
            check("catalog install: R3 Execute compares the files to keep: a note new in a dropped folder stops the update, and the retry lists it (" +
                  (dropStopped == null ? "not run" : dropStopped.Refusal ?? dropStopped.Error ?? "complete") + "; " + said(dropDone.Left) + ")",
                  dropNothing && dropDone.Complete && lists(dropDone.Left, HelperId + "\\notes.txt", CatalogLeftReason.NotWritten) &&
                  File.Exists(Path.Combine(helperDir, "notes.txt")));

            // The peer acts only inside this run's fixture, by real path: a library reached through a junction (lexically a
            // fixture of its own) is refused, and so is a result file that already exists.
            string probeFixture = Path.Combine(Path.GetTempPath(), "dp-tickvariant-probe-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            string probeLibrary = Path.Combine(probeFixture, "library");
            Directory.CreateDirectory(probeFixture);
            bool probeLinked = MakeJunction(probeLibrary, library);
            string throughLink = probeLinked ? RunPeer("plan", probeLibrary, EntryId) : "no junction";
            string existingOutput = Path.Combine(Path.GetDirectoryName(library), "dp-catalog-peer-existing.txt");
            File.WriteAllText(existingOutput, "kept");
            string overExisting = RunPeer("plan", library, EntryId, existingOutput);
            bool existingKept = textAt(existingOutput) == "kept";
            if (File.Exists(existingOutput)) File.Delete(existingOutput);
            try { if (probeLinked) Directory.Delete(probeLibrary, false); } catch (Exception) { }
            try { Directory.Delete(probeFixture, false); } catch (Exception) { }
            check("catalog install: R3 the peer acts only inside this run's fixture by real path, and never over an existing result (" +
                  throughLink + "; " + overExisting + ")",
                  probeLinked && throughLink == "exit 3" && overExisting == "exit 4" && existingKept && !Directory.Exists(probeFixture));

            // Execute plans again under the lease: a folder that appeared where the plan would create a helper is a changed
            // plan, and nothing is written into it.
            clear();
            TickInstallPlan stalePlan = plan(f.Variant);
            Directory.CreateDirectory(helperDir);
            File.WriteAllText(Path.Combine(helperDir, "notes.txt"), "a folder made after the plan");
            TickInstallOutcome staleRun = run(stalePlan, f.Bytes, null);
            check("catalog install: R3 Execute plans again under the lease and writes nothing when the library changed since the plan (" +
                  (staleRun.Refusal ?? staleRun.Error ?? "no refusal") + ")",
                  staleRun.Refusal != null && staleRun.Refusal.IndexOf("changed since the plan was made", StringComparison.Ordinal) >= 0 &&
                  !File.Exists(helperFile) && !File.Exists(mainFile) && !File.Exists(recordFile));

            // ---- round three, the pane's partial results: a stopped uninstall or cancel lists every file it left ----------
            // The main file held by another program that still lets it be read (seen proven, refused at the delete): Codex
            // B's partial-uninstall fixture.
            reset();
            File.WriteAllText(Path.Combine(mainDir, "notes.txt"), "mine");
            TickInstallOutcome partial;
            using (new FileStream(mainFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                partial = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            string partialStatus = CatalogTickInstall.StatusText("Tick pet", partial);
            string partialResult = CatalogTickInstall.ResultText("Tick pet", partial, library);
            int retrySentences = partialStatus.Split(new[] { "Uninstall again to finish" }, StringSplitOptions.None).Length - 1;
            check("catalog install: R3 an uninstall that stops part way says why once and lists every file it left, the sidecar included (" +
                  partialStatus + ")",
                  !partial.Complete && retrySentences == 1 && lists(partial.Left, EntryId + "\\notes.txt", CatalogLeftReason.NotWritten) &&
                  lists(partial.Left, EntryId + "\\animations.xml", CatalogLeftReason.InUse) &&
                  partialResult.IndexOf("Couldn't finish uninstalling “Tick pet”", StringComparison.Ordinal) == 0 &&
                  partialResult.IndexOf(EntryId + "\\notes.txt (not written by the app)", StringComparison.Ordinal) >= 0 &&
                  partialResult.IndexOf(EntryId + "\\animations.xml (in use by another program", StringComparison.Ordinal) >= 0);
            // A cancel finishes only what is unfinished (N-audit-1201-F-C36, round 2): a first install stopped at its commit,
            // every file and row the install above has, still pending.
            unfinished();
            File.WriteAllText(Path.Combine(mainDir, "notes.txt"), "mine");
            TickInstallOutcome partialCancel;
            using (new FileStream(mainFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                partialCancel = cancelNow(null);
            string partialCancelText = CatalogTickInstall.CancelText(EntryId, partialCancel, library);
            check("catalog install: R3 a cancel that stops part way lists every file it left (" + partialCancelText.Split('\n')[0] + ")",
                  !partialCancel.Complete && partialCancelText.IndexOf(EntryId + "\\notes.txt (not written by the app)", StringComparison.Ordinal) >= 0 &&
                  partialCancelText.IndexOf(EntryId + "\\animations.xml (in use by another program", StringComparison.Ordinal) >= 0);

            // ---- round four, Codex B's review of d489e9b7: a stop lists what it never reached -----------------------------
            // The helper's file held by another program that lets it be read: the uninstall stops at the helper, and the main
            // member's files it never reached are listed as the app's own, left for the retry; the retry removes them and
            // keeps the sidecar. The same for a cancel; for a failure part way; and a member folder already gone is not listed.
            string notYet = CatalogTickInstall.LeftText(CatalogLeftReason.NotYetRemoved, null);
            reset();
            File.WriteAllText(Path.Combine(helperDir, "notes.txt"), "mine");
            bool heldStamp = File.Exists(stampFile);
            TickInstallOutcome heldHelper;
            using (new FileStream(helperFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                heldHelper = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            string heldHelperText = CatalogTickInstall.ResultText("Tick pet", heldHelper, library);
            bool heldOnDisk = File.Exists(mainFile) && File.Exists(stampFile) && File.Exists(helperFile);
            TickInstallOutcome heldRetry = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            check("catalog install: R4 an uninstall that stops lists the files it never reached as left for the retry, and the retry removes them (" +
                  said(heldHelper.Left) + ")",
                  !heldHelper.Complete && heldStamp && heldOnDisk &&
                  lists(heldHelper.Left, HelperId + "\\animations.xml", CatalogLeftReason.InUse) &&
                  !lists(heldHelper.Left, HelperId + "\\animations.xml", CatalogLeftReason.NotYetRemoved) &&
                  lists(heldHelper.Left, HelperId + "\\notes.txt", CatalogLeftReason.NotWritten) &&
                  lists(heldHelper.Left, EntryId + "\\animations.xml", CatalogLeftReason.NotYetRemoved) &&
                  lists(heldHelper.Left, EntryId + "\\catalog.sha256", CatalogLeftReason.NotYetRemoved) &&
                  heldHelperText.IndexOf(EntryId + "\\animations.xml (" + notYet + ")", StringComparison.Ordinal) >= 0 &&
                  heldRetry.Complete && !File.Exists(mainFile) && !File.Exists(helperFile) && File.Exists(Path.Combine(helperDir, "notes.txt")));

            unfinished();
            File.WriteAllText(Path.Combine(helperDir, "notes.txt"), "mine");
            TickInstallOutcome heldCancel;
            using (new FileStream(helperFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                heldCancel = cancelNow(null);
            string heldCancelText = CatalogTickInstall.CancelText(EntryId, heldCancel, library);
            check("catalog install: R4 a cancel that stops lists the files it never reached as left for the retry (" + said(heldCancel.Left) + ")",
                  !heldCancel.Complete && File.Exists(mainFile) && File.Exists(helperFile) &&
                  lists(heldCancel.Left, HelperId + "\\animations.xml", CatalogLeftReason.InUse) &&
                  !lists(heldCancel.Left, HelperId + "\\animations.xml", CatalogLeftReason.NotYetRemoved) &&
                  lists(heldCancel.Left, EntryId + "\\animations.xml", CatalogLeftReason.NotYetRemoved) &&
                  heldCancelText.IndexOf(EntryId + "\\animations.xml (" + notYet + ")", StringComparison.Ordinal) >= 0);

            // A stop after earlier rows were removed: the helper's file is gone and not listed, the main file is in use, the
            // stamp never reached is listed for the retry, and a sidecar stays the user's, worded as before.
            reset();
            File.WriteAllText(Path.Combine(mainDir, "notes.txt"), "mine");
            TickInstallOutcome afterSome;
            using (new FileStream(mainFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                afterSome = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            check("catalog install: R4 a stop after earlier removals lists only what it never reached, apart from the user's files (" + said(afterSome.Left) + ")",
                  !afterSome.Complete && afterSome.Removed.Contains(HelperId) && !File.Exists(helperFile) &&
                  !afterSome.Left.Exists(l => l.Path.StartsWith(HelperId + "\\", StringComparison.OrdinalIgnoreCase)) &&
                  lists(afterSome.Left, EntryId + "\\animations.xml", CatalogLeftReason.InUse) &&
                  lists(afterSome.Left, EntryId + "\\catalog.sha256", CatalogLeftReason.NotYetRemoved) &&
                  lists(afterSome.Left, EntryId + "\\notes.txt", CatalogLeftReason.NotWritten) &&
                  !lists(afterSome.Left, EntryId + "\\notes.txt", CatalogLeftReason.NotYetRemoved));

            reset();
            TickInstallOutcome faultStop = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, faultAt("remove:" + HelperId));
            check("catalog install: R4 an uninstall stopped by a failure part way lists the files it never reached (" + said(faultStop.Left) + ")",
                  !faultStop.Complete && faultStop.Error != null && File.Exists(helperFile) && File.Exists(mainFile) &&
                  lists(faultStop.Left, HelperId + "\\animations.xml", CatalogLeftReason.NotYetRemoved) &&
                  lists(faultStop.Left, EntryId + "\\animations.xml", CatalogLeftReason.NotYetRemoved));

            reset();
            TickInstallOutcome goneHelper;
            var goneSeams = new CatalogSeams
            {
                // After the final survey, before OpenFolder holds the helper against deletion.
                Fault = delegate (string step)
                {
                    if (step == "temporaries:removed:" + EntryId && Directory.Exists(helperDir)) Directory.Delete(helperDir, true);
                },
            };
            using (new FileStream(mainFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                goneHelper = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, goneSeams);
            check("catalog install: R4 a stop does not list the files of a member folder that was already gone (" + said(goneHelper.Left) + ")",
                  !goneHelper.Complete && !Directory.Exists(helperDir) &&
                  lists(goneHelper.Left, EntryId + "\\animations.xml", CatalogLeftReason.InUse) &&
                  !goneHelper.Left.Exists(l => l.Path.StartsWith(HelperId + "\\", StringComparison.OrdinalIgnoreCase)));

            // ---- round five, Codex B's review of e7e08e36: a stop reports what is on disk now -----------------------------
            // Codex B's pack (two helpers) and a note. The first helper's file held for reads; at its removal step the second
            // helper's file is edited and the main file deleted. The stop lists the held file in use, the edited one as
            // changed (the user's, never as the app's for the retry), not the deleted one, and the stamp, still the app's, as
            // not removed yet, under its own heading apart from the files for the user to remove; the retry keeps the edit and
            // the note. The same for a cancel, of the same files left by a first install stopped at its commit (a cancel
            // finishes only what is unfinished: N-audit-1201-F-C36, round 2; Codex C's review asked for exactly this).
            string helperCDir = Path.Combine(library, "dp-tickpet-helper-c");
            string helperCFile = Path.Combine(helperCDir, "animations.xml");
            string pendingHeading = "Not removed yet, the app's own files; the next attempt removes those still unchanged:";
            Func<bool, TickInstallOutcome> twoHelperStop = delegate (bool cancel)
            {
                clear();
                CatalogTickInstall.Execute(CatalogTickInstall.PlanInstall(f.Pet, f.TwoHelpers, library, f.Bundled, true), f.TwoHelperBytes,
                    CatalogConsent.None, library, f.Bundled, cancel ? faultAt("commit") : null);
                File.WriteAllText(Path.Combine(mainDir, "notes.txt"), "mine");
                var changing = new CatalogSeams
                {
                    BeforeAct = delegate (string action, string file)
                    {
                        if (action != "remove" || file != HelperId + "/animations.xml" || !File.Exists(mainFile)) return;
                        File.WriteAllBytes(helperCFile, f.Edited);
                        File.Delete(mainFile);
                    },
                };
                using (new FileStream(helperFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    return cancel ? cancelNow(changing) : CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, changing);
            };
            // The stop as it is on disk: the held file in use, the edited one changed, no deleted main file, the stamp the app's.
            Func<TickInstallOutcome, bool> asOnDisk = delegate (TickInstallOutcome o)
            {
                return !o.Complete && lists(o.Left, HelperId + "\\animations.xml", CatalogLeftReason.InUse) &&
                    lists(o.Left, "dp-tickpet-helper-c\\animations.xml", CatalogLeftReason.Changed) &&
                    !lists(o.Left, "dp-tickpet-helper-c\\animations.xml", CatalogLeftReason.NotYetRemoved) &&
                    !o.Left.Exists(l => string.Equals(l.Path, EntryId + "\\animations.xml", StringComparison.OrdinalIgnoreCase)) &&
                    lists(o.Left, EntryId + "\\catalog.sha256", CatalogLeftReason.NotYetRemoved) &&
                    lists(o.Left, EntryId + "\\notes.txt", CatalogLeftReason.NotWritten);
            };
            // The text keeps the app's own rows under their heading, after the files for the user to remove.
            Func<string, bool> grouped = delegate (string text)
            {
                int yours = text.IndexOf("for you to remove:", StringComparison.Ordinal), pending = text.IndexOf(pendingHeading, StringComparison.Ordinal);
                int stamp = text.IndexOf(EntryId + "\\catalog.sha256 (", StringComparison.Ordinal);
                int note = text.IndexOf(EntryId + "\\notes.txt (", StringComparison.Ordinal);
                int edited = text.IndexOf("dp-tickpet-helper-c\\animations.xml (changed since the app wrote it)", StringComparison.Ordinal);
                return yours >= 0 && pending > yours && stamp > pending && note > yours && note < pending && edited > yours && edited < pending;
            };
            TickInstallOutcome twoUninstall = twoHelperStop(false);
            string twoUninstallText = CatalogTickInstall.ResultText("Tick pet", twoUninstall, library);
            TickInstallOutcome twoRetry = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            check("catalog install: R5 an uninstall that stops reports the files it never reached as they are now, the app's own apart (" +
                  said(twoUninstall.Left) + ")",
                  asOnDisk(twoUninstall) && grouped(twoUninstallText) &&
                  sha(helperCFile) == shaOf(f.Edited) && !File.Exists(helperFile) && !File.Exists(stampFile) && File.Exists(Path.Combine(mainDir, "notes.txt")));
            TickInstallOutcome stoppedCancel = twoHelperStop(true);
            string stoppedCancelText = CatalogTickInstall.CancelText(EntryId, stoppedCancel, library);
            check("catalog install: R5 a cancel that stops reports the files it never reached as they are now, the app's own apart (" +
                  said(stoppedCancel.Left) + ")",
                  asOnDisk(stoppedCancel) && grouped(stoppedCancelText));

            // An unreached file another program holds without sharing reads is reported in use, one that became a folder as
            // a folder; an unchanged one is still the app's for the retry.
            clear();
            CatalogTickInstall.Execute(CatalogTickInstall.PlanInstall(f.Pet, f.TwoHelpers, library, f.Bundled, true), f.TwoHelperBytes,
                CatalogConsent.None, library, f.Bundled, null);
            FileStream stampHold = null;
            var odd = new CatalogSeams
            {
                BeforeAct = delegate (string action, string file)
                {
                    if (action != "remove" || file != HelperId + "/animations.xml" || stampHold != null) return;
                    File.Delete(helperCFile);
                    Directory.CreateDirectory(helperCFile);
                    stampHold = new FileStream(stampFile, FileMode.Open, FileAccess.Read, FileShare.None);
                },
            };
            TickInstallOutcome oddStop;
            try
            {
                using (new FileStream(helperFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    oddStop = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, odd);
            }
            finally { if (stampHold != null) stampHold.Dispose(); }
            check("catalog install: R5 a stop reports an unreached file it cannot read, or that became a folder, as such (" + said(oddStop.Left) + ")",
                  !oddStop.Complete && stampHold != null && lists(oddStop.Left, "dp-tickpet-helper-c\\animations.xml", CatalogLeftReason.Link) &&
                  lists(oddStop.Left, EntryId + "\\catalog.sha256", CatalogLeftReason.InUse) &&
                  lists(oddStop.Left, EntryId + "\\animations.xml", CatalogLeftReason.NotYetRemoved));

            // ---- round six, Codex B's review of b12744db: the report trusts the member folder, not its path --------------
            // At the first helper's removal step the second helper's folder is moved outside the library and a link left in
            // its place: the stop reports that member's file as a link, never reading the file outside or calling it the
            // app's or the user's.
            string outsideC = Path.Combine(Path.GetDirectoryName(library), "dp-outside-helper-c");
            bool linkedC = false;
            clear();
            CatalogTickInstall.Execute(CatalogTickInstall.PlanInstall(f.Pet, f.TwoHelpers, library, f.Bundled, true), f.TwoHelperBytes,
                CatalogConsent.None, library, f.Bundled, null);
            var linking = new CatalogSeams
            {
                BeforeAct = delegate (string action, string file)
                {
                    if (action != "remove" || file != HelperId + "/animations.xml" || linkedC) return;
                    Directory.Move(helperCDir, outsideC);
                    linkedC = MakeJunction(helperCDir, outsideC);
                },
            };
            TickInstallOutcome linkStop;
            using (new FileStream(helperFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                linkStop = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, linking);
            bool outsideKept = File.Exists(Path.Combine(outsideC, "animations.xml"));
            try { if (linkedC) Directory.Delete(helperCDir, false); } catch (Exception) { }
            try { if (Directory.Exists(outsideC)) Directory.Delete(outsideC, true); } catch (Exception) { }
            check("catalog install: R6 a stop does not look through a member folder that became a link to elsewhere (" + said(linkStop.Left) + ")",
                  linkedC && !linkStop.Complete && outsideKept &&
                  lists(linkStop.Left, "dp-tickpet-helper-c\\animations.xml", CatalogLeftReason.Link) &&
                  !lists(linkStop.Left, "dp-tickpet-helper-c\\animations.xml", CatalogLeftReason.NotYetRemoved) &&
                  !lists(linkStop.Left, "dp-tickpet-helper-c\\animations.xml", CatalogLeftReason.Changed) && !Directory.Exists(outsideC));

            // ...and when the second helper's folder cannot be opened (listing it denied to this user at that step), the stop
            // claims none of its files: the file is reported as unreadable, never as the app's or the user's.
            var listDeny = new System.Security.AccessControl.FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User,
                System.Security.AccessControl.FileSystemRights.ListDirectory,
                System.Security.AccessControl.InheritanceFlags.None,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Deny);
            bool deniedC = false;
            clear();
            CatalogTickInstall.Execute(CatalogTickInstall.PlanInstall(f.Pet, f.TwoHelpers, library, f.Bundled, true), f.TwoHelperBytes,
                CatalogConsent.None, library, f.Bundled, null);
            var denying = new CatalogSeams
            {
                BeforeAct = delegate (string action, string file)
                {
                    if (action != "remove" || file != HelperId + "/animations.xml" || deniedC) return;
                    var info = new DirectoryInfo(helperCDir);
                    System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(info);
                    acl.AddAccessRule(listDeny);
                    FileSystemAclExtensions.SetAccessControl(info, acl);
                    deniedC = true;
                },
            };
            TickInstallOutcome deniedStop;
            try
            {
                using (new FileStream(helperFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    deniedStop = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, denying);
            }
            finally
            {
                if (deniedC)
                {
                    var info = new DirectoryInfo(helperCDir);
                    System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(info);
                    acl.RemoveAccessRule(listDeny);
                    FileSystemAclExtensions.SetAccessControl(info, acl);
                }
            }
            check("catalog install: R6 a stop whose member folder cannot be opened claims none of its files (" + said(deniedStop.Left) + ")",
                  deniedC && !deniedStop.Complete &&
                  lists(deniedStop.Left, "dp-tickpet-helper-c\\animations.xml", CatalogLeftReason.Unreadable) &&
                  !lists(deniedStop.Left, "dp-tickpet-helper-c\\animations.xml", CatalogLeftReason.NotYetRemoved) &&
                  !lists(deniedStop.Left, "dp-tickpet-helper-c\\animations.xml", CatalogLeftReason.Changed));

            // ---- round four: what a download says after a set-aside, and the plain delete's admission --------------------
            // A set-aside that did not happen but left its copy (in use when it was to be removed): the download's answer
            // names it and never says nothing was changed; one whose copy was removed still says nothing was changed.
            TickInstallOutcome leftCopy = undoWith(null, delegate (string entry) { File.WriteAllText(packFile, "{ newer }"); openCopy(entry); });
            string leftCopyText = CatalogTickInstall.RefusalText("Tick pet", leftCopy);
            TickInstallOutcome noCopy = undoWith(delegate (string entry) { File.WriteAllText(packFile, "{ newer }"); }, null);
            string noCopyText = CatalogTickInstall.RefusalText("Tick pet", noCopy);
            check("catalog install: R4 a download stopped by a set-aside that left its copy names it, and never says nothing was changed (" + leftCopyText + ")",
                  leftCopy.SetAsideLeft == copyShown && !leftCopyText.StartsWith(CatalogTickInstall.NotInstalledText, StringComparison.Ordinal) &&
                  leftCopyText.IndexOf("still there as " + copyShown, StringComparison.Ordinal) >= 0);
            // Round 11 (cat10 R11-1): the whole answer against words chosen here: what did not happen to the selected record,
            // never "nothing was set aside" (planning in the same action can keep a displaced backup), and the copy this
            // set-aside made, by name, with what is known of it. The opening and boundary are the R4 and R9 checks'; this one
            // owns the words once the answer has that shape (cat9 Q1).
            // catfix-1207 (N-catalog-setaside-result-subject-01): gated on the reach alone (the R4 check's), never on the opening
            // it checks; with no record the stand-in the question named is the subject.
            Func<string, string> text12 = delegate (string s) { return "sha256 " + shaOf(new UTF8Encoding(false).GetBytes(s)).Substring(0, 12) + "..."; };
            check("catalog install: R11 a download stopped by a set-aside that left its copy says the selected record was not set aside and names the copy this set-aside made, never that nothing was set aside (" +
                  leftCopyText + ")",
                  leftCopy.SetAsideLeft != copyShown ||
                  leftCopyText == "The file " + EntryId + "\\catalog.pack.json, found where the app has no install record for “Tick pet”, was copied, but the unreleased build's record changed while it was being set aside " +
                      "(Changed: catalog.pack.json holds other bytes than the app expected (" + text12("{ newer }") +
                      ")), so the record was not set aside; the copy this set-aside made of it was not confirmed removed: the copy it made is still there as " +
                      copyShown + " (InUse: catalog.pack.json.damaged is in use by another program; try again when it is closed). The app stopped before " +
                      "installing or updating any of the companion's files.");
            // Round 9 (Codex D's review of c9540453, Q1): with nothing set aside and no copy left, the answer says the boundary
            // the app can check, never "Nothing was changed" (planning in the same action can settle an intent or mark a
            // conflict). Round 10 (review of d937db83, R9-1 and Q1): its own check, and the whole answer against words chosen
            // here, never the production reason as the expected tail (which accepted "and nothing was written").
            check("catalog install: R10 a download stopped by a set-aside undone with no copy left says the selected record was not set aside and the companion's files were not installed, never that nothing was written (" +
                  noCopyText + ")",
                  noCopy.SetAsideLeft == null && !File.Exists(copyFile) &&
                  noCopyText == "The app did not install or update any of the companion's files: the record was repaired or changed while you were deciding, so the record was not set aside.");

            // A set-aside, then a plan that changed before Execute (the main file edited while the replace question was open,
            // Codex B's case): with Ask's outcome carried, Execute keeps the edit, refuses, and still says where the record
            // was set aside.
            reset();
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), "{ conflict }");
            string carriedRecordBefore = bytesAt(recordFile);
            TickInstallPlan carried = plan(f.Variant);
            var carriedAsk = new TickInstallOutcome();
            CatalogConsent carriedConsent = CatalogTickInstall.Ask(ref carried, delegate { return plan(f.Variant); }, library, "Tick pet",
                delegate (string q)
                {
                    if (!q.StartsWith("The record", StringComparison.Ordinal)) File.WriteAllBytes(mainFile, f.Edited);
                    return true;
                }, carriedAsk);
            TickInstallOutcome carriedRun = carriedConsent == null ? null :
                CatalogTickInstall.Execute(carried, f.Bytes, carriedConsent, library, f.Bundled, null, carriedAsk);
            string carriedText = carriedRun == null ? "no consent: " + (carriedAsk.Refusal ?? "") : CatalogTickInstall.RefusalText("Tick pet", carriedRun);
            bool carriedReached = carriedRun != null && !carriedRun.Complete && carriedRun.Refusal != null && carriedRun.SetAsideAs != null;
            bool carriedCopyKept = File.Exists(recordFile + ".damaged") && bytesAt(recordFile + ".damaged") == carriedRecordBefore;
            bool carriedEditKept = sha(mainFile) == shaOf(f.Edited);

            // Round 10 (Codex D's review of d937db83, Q2): the same path with a conflict marker that stayed. Another program
            // holds the marker open while the set-aside runs, so it stays; it is gone by the replan, and the main file is
            // edited while the replace question is open. Execute refuses the stale plan; its answer says the marker could not
            // be set aside when the record was, never that the companion is still in conflict (the app did not look again).
            reset();
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), "{ conflict }");
            string stayedRecordBefore = bytesAt(recordFile);
            TickInstallPlan stayed = plan(f.Variant);
            var stayedAsk = new TickInstallOutcome();
            CatalogConsent stayedConsent;
            FileStream stayedHeld = new FileStream(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                stayedConsent = CatalogTickInstall.Ask(ref stayed,
                    delegate
                    {
                        if (stayedHeld != null) { stayedHeld.Dispose(); stayedHeld = null; }
                        File.Delete(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName));
                        return plan(f.Variant);
                    },
                    library, "Tick pet",
                    delegate (string q)
                    {
                        if (!q.StartsWith("The record", StringComparison.Ordinal)) File.WriteAllBytes(mainFile, f.Edited);
                        return true;
                    }, stayedAsk);
            }
            finally { if (stayedHeld != null) { stayedHeld.Dispose(); stayedHeld = null; } }
            TickInstallOutcome stayedRun = stayedConsent == null ? null :
                CatalogTickInstall.Execute(stayed, f.Bytes, stayedConsent, library, f.Bundled, null, stayedAsk);
            string stayedText = stayedRun == null ? "no consent: " + (stayedAsk.Refusal ?? "") : CatalogTickInstall.RefusalText("Tick pet", stayedRun);
            bool stayedReached = stayedRun != null && !stayedRun.Complete && stayedRun.Refusal != null && stayedRun.SetAsideAs != null;

            // The R4 check owns that both runs reach Execute's refusal of the stale plan with the set-aside carried (the same
            // steps; round 10's run adds only the marker); the R10 checks below own the words, once they do (cat9 Q1: one
            // owner each).
            check("catalog install: R4 a set-aside then a plan that changed before Execute still says where the record was set aside (" + carriedText +
                  " | with a marker that stayed: " + stayedText + ")",
                  carriedReached && carriedAsk.SetAsideAs != null && carriedRun.SetAsideAs == carriedAsk.SetAsideAs && carriedEditKept &&
                  stayedReached);
            // Round 9 (Codex D's review of c9540453, Q1): Execute carries what the set-aside was about, so its answer calls the
            // record that read whole in conflict what the question called it. Round 10 (review of d937db83, R9-1): the whole
            // answer, against words chosen here, never "so nothing was written" after this action wrote the copy and a fresh
            // record; and the copy on disk, holding the record as it was before the set-aside.
            check("catalog install: R10 a set-aside then a plan that changed before Execute is said whole: the record as the question called it, where it was set aside, and only that the companion's files were not installed (" +
                  carriedText + ")",
                  !carriedReached ||
                  (carriedText == "The record of what the app installed for “Tick pet”, which read whole but was in conflict, was set aside as " + EntryId +
                      "\\catalog.install.json.damaged. The app stopped before installing or updating any of the companion's files: your companion library " +
                      "changed since the plan was made; try again." && carriedCopyKept));
            check("catalog install: F-C36 R10 a stale plan after a set-aside whose conflict marker stayed says the marker could not be set aside then, never that it is still in conflict (" +
                  stayedText + ")",
                  // Round 11 (cat10 R11-5): on this fixture the marker stays (held open through the set-aside), so a missing
                  // MarkerLeft is a failure, never a pass; and the historical message is compared whole, in words chosen here.
                  !stayedReached ||
                  (stayedAsk.MarkerLeft != null &&
                   stayedText == "The record of what the app installed for “Tick pet”, which read whole but was in conflict, was set aside as " + EntryId +
                       "\\catalog.install.json.damaged, but its conflict marker could not be set aside at the same time: " + EntryId +
                       "\\catalog.install.json.conflict (catalog.install.json.conflict is in use by another program; try again when it is closed). The app " +
                       "stopped before installing or updating any of the companion's files: your companion library changed since the plan was made; try again." &&
                   !File.Exists(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName)) && bytesAt(recordFile + ".damaged") == stayedRecordBefore));

            // The plain delete calls its before-delete step (the pane's: companions off the screen) only once admitted: not
            // when busy, not for a pack member, and for a plain folder while the folder is still there.
            clear();
            place("dp-plain-screen", f.Main);
            var screened = new List<string>();
            Action<string> screen = delegate (string id) { screened.Add(id + (Directory.Exists(Path.Combine(library, id)) ? ":present" : ":gone")); };
            System.Diagnostics.Process screenHolder = HoldLease(library, 2000);
            string screenBusy = CompanionManagerBridge.DeletePlainFolder("dp-plain-screen", library, screen);
            int screenedWhileBusy = screened.Count;
            if (screenHolder != null) { screenHolder.WaitForExit(15000); screenHolder.Dispose(); }
            reset();
            string screenMember = CompanionManagerBridge.DeletePlainFolder(HelperId, library, screen);
            int screenedForMember = screened.Count;
            place("dp-plain-screen", f.Main);
            string screenDone = CompanionManagerBridge.DeletePlainFolder("dp-plain-screen", library, screen);
            check("catalog install: R4 the plain delete takes companions off the screen only once it is admitted, before the folder goes (" +
                  string.Join(", ", screened.ToArray()) + ")",
                  screenHolder != null && screenBusy == CatalogTickInstall.BusyText && screenedWhileBusy == 0 &&
                  screenMember != null && screenedForMember == 0 && File.Exists(helperFile) &&
                  screenDone == null && screened.Count == 1 && screened[0] == "dp-plain-screen:present" &&
                  !Directory.Exists(Path.Combine(library, "dp-plain-screen")));

            // The one plain-folder delete (the pane's uninstall and the module API's): under the library's lease, and only
            // while the folder is still not a catalog install. A peer holding the lease makes it busy; a pack member is refused.
            clear();
            string plainDir = Path.Combine(library, "dp-plain-delete");
            place("dp-plain-delete", f.Main);
            System.Diagnostics.Process plainHolder = HoldLease(library, 2000);
            string plainBusy = CompanionManagerBridge.DeletePlainFolder("dp-plain-delete", library);
            bool plainKeptWhileHeld = Directory.Exists(plainDir);
            if (plainHolder != null) { plainHolder.WaitForExit(15000); plainHolder.Dispose(); }
            reset();
            string memberRefused = CompanionManagerBridge.DeletePlainFolder(HelperId, library);
            bool memberKept = File.Exists(helperFile);
            place("dp-plain-delete", f.Main);
            string plainDone = CompanionManagerBridge.DeletePlainFolder("dp-plain-delete", library);
            check("catalog install: R3 a plain folder is deleted only under the library's lease, and never once it is a catalog install (" +
                  (plainBusy ?? "deleted") + "; " + (memberRefused ?? "member deleted") + ")",
                  plainHolder != null && plainBusy == CatalogTickInstall.BusyText && plainKeptWhileHeld &&
                  memberRefused != null && memberKept && plainDone == null && !Directory.Exists(plainDir));

            // ---- item 9: a failure to read grants no removal -----------------------------------------------------------
            reset();
            CatalogEntryKind nineHeld;
            TickInstallOutcome nineHeldOut;
            using (new FileStream(recordFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                nineHeld = CatalogTickInstall.KindOf(EntryId, library);
                nineHeldOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            }
            File.Delete(recordFile);
            Directory.CreateDirectory(recordFile);
            CatalogEntryKind nineFolder = CatalogTickInstall.KindOf(EntryId, library);
            TickInstallOutcome nineFolderOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            bool nineFilesKept = File.Exists(mainFile) && File.Exists(helperFile);
            clear();
            place("dp-stamped", f.Main);
            Directory.CreateDirectory(Path.Combine(library, "dp-stamped", "catalog.sha256"));
            CatalogEntryKind nineStamp = CatalogTickInstall.KindOf("dp-stamped", library);
            check("catalog install: 9 a record or stamp that cannot be read grants no removal (" + nineHeld + " " + nineHeldOut.Damaged + " " + nineHeldOut.Removed.Count +
                  " " + (nineHeldOut.Error ?? nineHeldOut.Refusal ?? "") + "; " + nineFolder + " " + nineFolderOut.Damaged + " " + nineFolderOut.Removed.Count +
                  " " + (nineFolderOut.Error ?? nineFolderOut.Refusal ?? "") + "; files kept " + nineFilesKept + ")",
                  nineHeld.Kind == CatalogKind.Damaged && nineHeldOut.Damaged && nineHeldOut.Removed.Count == 0 &&
                  nineFolder.Kind == CatalogKind.Damaged && nineFolderOut.Damaged && nineFolderOut.Removed.Count == 0 &&
                  nineFilesKept);
            check("catalog install: 9 a folder named catalog.sha256 is not a stamp, and not nothing (" + nineStamp + ")",
                  nineStamp.Kind == CatalogKind.Damaged);

            // ---- item 10: an offline cancel over a damaged record is truthful ------------------------------------------
            clear();
            run(plan(f.Variant), f.Bytes, faultAt("write:" + EntryId));
            File.WriteAllText(recordFile, "{ damaged");
            fresh();
            List<CatalogUnfinished> tenListed = CatalogTickInstall.UnfinishedInstalls(library);
            TickInstallOutcome tenOut = cancelNow(null);
            string tenText = CatalogTickInstall.CancelText(EntryId, tenOut, library);
            bool tenFirst = tenListed.Exists(u => u.Id == EntryId && u.State == CatalogUnfinishedState.Damaged) && tenOut.Damaged && !tenOut.Complete &&
                tenOut.Removed.Count == 0 && File.Exists(helperFile) && textAt(recordFile) == "{ damaged" &&
                tenText.IndexOf("is damaged", StringComparison.Ordinal) >= 0 && tenText.IndexOf("cannot be identified", StringComparison.Ordinal) >= 0;
            File.Move(recordFile, recordFile + ".damaged");
            List<CatalogUnfinished> tenAside = CatalogTickInstall.UnfinishedInstalls(library);
            TickInstallOutcome tenAsideOut = cancelNow(null);
            string tenAsideText = CatalogTickInstall.CancelText(EntryId, tenAsideOut, library);
            check("catalog install: 10 an offline cancel over a damaged or set-aside record removes nothing and says so (" +
                  tenText.Split('\n')[0] + " | " + tenAsideText.Split('\n')[0] + ")",
                  tenFirst && tenAside.Exists(u => u.Id == EntryId && u.State == CatalogUnfinishedState.SetAside) && tenAsideOut.Damaged &&
                  tenAsideOut.Removed.Count == 0 && File.Exists(helperFile) &&
                  tenAsideText.IndexOf("was set aside as " + EntryId + "\\" + CatalogTickInstall.RecordFileName + ".damaged", StringComparison.Ordinal) >= 0);

            // ---- scope S1-S5 (owner decision: every catalog-installed pet) ---------------------------------------------
            clear();
            place(EntryId, f.ClassicBytes);
            CompanionProvenance.WriteStamp(mainDir, shaOf(f.ClassicBytes));
            File.WriteAllText(Path.Combine(mainDir, "notes.txt"), "mine");
            CatalogEntryKind s1Kind = CatalogTickInstall.KindOf(EntryId, library);
            TickInstallOutcome s1 = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            check("catalog install: S1 a classic catalog install from before records follows the rule: its file and stamp go, a sidecar stays (" +
                  s1Kind + "; " + said(s1.Left) + ")",
                  s1Kind.Kind == CatalogKind.Legacy && s1.Complete && !File.Exists(mainFile) && !File.Exists(stampFile) &&
                  File.Exists(Path.Combine(mainDir, "notes.txt")) && lists(s1.Left, EntryId + "\\notes.txt", CatalogLeftReason.NotWritten));

            // N-catalog-uninstall-tmp-origin-01 (catfix-1207): the uninstall question and its result call a leading-dot ".tmp"
            // or ".replaced" name an interrupted write's only in the writers' own shape, and then only as possible; a personal
            // name with the suffix alone, or a near miss of the shape, is not written by the app. Every one stays, bytes intact.
            clear();
            place(EntryId, f.ClassicBytes);
            CompanionProvenance.WriteStamp(mainDir, shaOf(f.ClassicBytes));
            const string tmpHex = "0123456789abcdef0123456789abcdef";
            // The near misses: a GUID with a letter past f (no case variant: the file system would fold it onto the valid name),
            // and one a digit short.
            string[] tmpPersonal = { ".notes.tmp", ".notes.replaced", ".animations.xml." + tmpHex.Substring(0, 31) + "g.tmp",
                                     ".animations.xml." + tmpHex.Substring(1) + ".replaced" };
            string[] tmpShaped = { ".animations.xml." + tmpHex + ".tmp", ".animations.xml." + tmpHex + ".replaced" };
            // Round 2 (Codex G's review of 5a729810): each kept file is compared as bytes, so a byte order mark or any other
            // change the text would hide fails.
            Func<string, byte[]> tmpBytes = delegate (string n) { return new UTF8Encoding(false).GetBytes("kept " + n); };
            foreach (string n in tmpPersonal) File.WriteAllBytes(Path.Combine(mainDir, n), tmpBytes(n));
            foreach (string n in tmpShaped) File.WriteAllBytes(Path.Combine(mainDir, n), tmpBytes(n));
            string tmpAsked = null;
            TickInstallOutcome tmpOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, delegate (string q) { tmpAsked = q; return true; }, null);
            Func<string[], string, bool> tmpEach = delegate (string[] names, string why)
            {
                foreach (string n in names)
                {
                    string row = EntryId + "\\" + n + " (" + why + ")";
                    if (bytesAt(Path.Combine(mainDir, n)) != Convert.ToBase64String(tmpBytes(n)) || tmpAsked == null ||
                        tmpAsked.IndexOf("- " + row + "\n", StringComparison.Ordinal) < 0 ||
                        !tmpOut.Left.Exists(l => l.ToString() == row))
                        return false;
                }
                return true;
            };
            bool tmpRemoved = tmpOut.Complete && !File.Exists(mainFile) && !File.Exists(stampFile);
            check("catalog install: catfix-1207 T1 an uninstall says a personal leading-dot .tmp or .replaced name, and a near miss of the writers' shape, is not written by the app, and keeps it (" +
                  said(tmpOut.Left) + ")",
                  tmpRemoved && tmpEach(tmpPersonal, "not written by the app"));
            check("catalog install: catfix-1207 T2 an uninstall says a name in the writers' .tmp or .replaced shape is named like an interrupted write's leftover, never that the app wrote it, and keeps it (" +
                  said(tmpOut.Left) + ")",
                  tmpRemoved && tmpEach(tmpShaped, "named like a file an interrupted write leaves, but the app has no record that it wrote it") &&
                  tmpAsked.IndexOf("left by an interrupted write", StringComparison.Ordinal) < 0);
            clear();
            place(EntryId, f.ClassicBytes);
            CompanionProvenance.WriteStamp(mainDir, shaOf(f.Main));
            TickInstallOutcome s1b = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            check("catalog install: S1b a stamp that does not match its file proves nothing: both stay, listed (" + said(s1b.Left) + ")",
                  s1b.Complete && s1b.Removed.Count == 0 && sha(mainFile) == shaOf(f.ClassicBytes) && File.Exists(stampFile) &&
                  lists(s1b.Left, EntryId + "\\animations.xml", CatalogLeftReason.NotWritten));
            clear();
            place("dp-plain", f.Main);
            Directory.CreateDirectory(Path.Combine(library, "dp-leftover"));
            File.WriteAllText(Path.Combine(library, "dp-leftover", CatalogTickInstall.RecordFileName + ".damaged"), "{ old");
            CatalogEntryKind s2Plain = CatalogTickInstall.KindOf("dp-plain", library), s2Left = CatalogTickInstall.KindOf("dp-leftover", library);
            check("catalog install: S2 WITNESS a plain folder is NotCatalog, and one holding only a set-aside record is not (" + s2Plain + "; " + s2Left + ")",
                  s2Plain.Kind == CatalogKind.NotCatalog && s2Left.Kind == CatalogKind.Damaged);
            reset();
            File.WriteAllBytes(helperFile, f.Edited);
            TickInstallPlan s3Plan = plan(f.Dropped);
            TickInstallOutcome s3 = run(s3Plan, f.MainOnly, null);
            check("catalog install: S3 a dropped edited member is listed and kept, never asked about or removed, and stays a member of its entry (" + said(s3.Left) + ")",
                  s3Plan.Questions.Count == 0 && s3.Complete && sha(helperFile) == shaOf(f.Edited) &&
                  lists(s3.Left, HelperId + "\\animations.xml", CatalogLeftReason.Changed) &&
                  CatalogTickInstall.KindOf(HelperId, library).Kind == CatalogKind.Member);
            var s4 = new[]
            {
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.NotWritten, "not written by the app"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.Changed, "changed since the app wrote it"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.Interrupted, "the app may have written it before an interruption, but has no record that it did"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.SetAside, "a record the app set aside"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.YourCopy, "your copy, kept when an update replaced the file"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.PartialWrite, "left by an interrupted write"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.Unreadable, "could not be read: R"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.InUse, "in use by another program; try again when it is closed"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.ReadOnly, "read-only. Clear the read-only attribute and try again"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.Link, "a folder or a link, not a file the app wrote"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.RecordDamaged, "the app's record of what it installed, which is damaged: R"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.CannotShow, "the app cannot show it wrote it, because its record is damaged"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.NotYetRemoved, "written by the app and still as it wrote it, not removed yet because the removal stopped first; running it again removes it if it is still unchanged"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.Unrecognised, "named like one of the app's record files, but the app has no record of where it came from"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.RecordInConflict, "the app's record reads whole, but R"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.StandInWithoutRecord, "a file at an earlier catalog record name; the app has no record of who wrote it"),
                new KeyValuePair<CatalogLeftReason, string>(CatalogLeftReason.ProvenInConflict, "written by the app and still as it wrote it; the app keeps it while its record is in conflict"),
            };
            var s4Wrong = new List<string>();
            foreach (KeyValuePair<CatalogLeftReason, string> pair in s4)
                if (CatalogTickInstall.LeftText(pair.Key, "R") != pair.Value) s4Wrong.Add(pair.Key + ": " + CatalogTickInstall.LeftText(pair.Key, "R"));
            check("catalog install: S4 each reason in the closed set is worded as the design says (" + (s4Wrong.Count == 0 ? "all " + s4.Length : string.Join("; ", s4Wrong.ToArray())) + ")",
                  s4Wrong.Count == 0 && Enum.GetValues(typeof(CatalogLeftReason)).Length == s4.Length);
            clear();
            place("aa-studio-main", f.Main);
            place("zz-studio-helper", f.Edited);
            File.WriteAllText(Path.Combine(library, "zz-studio-helper", "studio-notes.txt"), "studio");
            TickInstallOutcome s5 = run(plan(f.Variant), f.Bytes, null);
            check("catalog install: S5 an install beside a Studio copy of the pack removes nothing there, names the winner, and leaves the copy NotCatalog (" +
                  string.Join(", ", s5.Shadowed.ToArray()) + ")",
                  s5.Complete && s5.Shadowed.Contains(f.Variant.MainKey + ": aa-studio-main") &&
                  sha(Path.Combine(library, "aa-studio-main", "animations.xml")) == shaOf(f.Main) &&
                  sha(Path.Combine(library, "zz-studio-helper", "animations.xml")) == shaOf(f.Edited) &&
                  CatalogTickInstall.KindOf("aa-studio-main", library).Kind == CatalogKind.NotCatalog &&
                  CatalogTickInstall.KindOf("zz-studio-helper", library).Kind == CatalogKind.NotCatalog &&
                  CatalogTickInstall.UpdateText("Tick pet", s5).IndexOf("Another copy of this pack in your library runs instead of this install's " + f.Variant.MainKey + ": aa-studio-main.", StringComparison.Ordinal) >= 0);

            // ---- A1: ownership across the library, members included -----------------------------------------------------
            reset();
            string a1Asked = null;
            TickInstallOutcome a1 = CatalogTickInstall.Uninstall(HelperId, "Helper B", library, delegate (string q) { a1Asked = q; return true; }, null);
            check("catalog install: A1 a member card's uninstall routes to its main entry and uninstalls the pack under the rule (" +
                  (a1.RoutedFrom ?? "not routed") + " -> " + a1.Entry + "; removed " + string.Join(", ", a1.Removed.ToArray()) + ")",
                  a1.RoutedFrom == HelperId && a1.Entry == EntryId && a1.Complete && !Directory.Exists(helperDir) && !Directory.Exists(mainDir) &&
                  a1Asked != null && a1Asked.IndexOf("“Helper B” was installed with “" + EntryId + "”; uninstalling it uninstalls the pack.", StringComparison.Ordinal) == 0);
            reset();
            File.WriteAllText(recordFile, "{ damaged");
            CatalogEntryKind a1Orphan = CatalogTickInstall.KindOf(HelperId, library);
            File.Move(recordFile, recordFile + ".damaged");
            CatalogEntryKind a1Absent = CatalogTickInstall.KindOf(HelperId, library);
            clear();
            place("dp-old", f.Main);
            File.WriteAllText(Path.Combine(library, "dp-old", CatalogTickInstall.UnreleasedRecordFileName), "{ \"schema\": 2 }");
            CatalogEntryKind a1Schema2 = CatalogTickInstall.KindOf("dp-old", library);
            check("catalog install: A1 an orphan under a damaged or absent main record, and a schema-2 folder, are Damaged (" +
                  a1Orphan + "; " + a1Absent + "; " + a1Schema2 + ")",
                  a1Orphan.Kind == CatalogKind.Damaged && a1Absent.Kind == CatalogKind.Damaged && a1Schema2.Kind == CatalogKind.Damaged &&
                  a1Schema2.Reason.IndexOf("unreleased build", StringComparison.Ordinal) >= 0);

            // ---- design 2.5: the module API refuses a catalog install, a pack member included ---------------------------
            reset();
            place("dp-studio-plain", f.Main);
            string refusedMain = CompanionManagerBridge.CatalogRefusal(EntryId, library);
            string refusedMember = CompanionManagerBridge.CatalogRefusal(HelperId, library);
            string refusedPlain = CompanionManagerBridge.CatalogRefusal("dp-studio-plain", library);
            check("catalog install: 2.5 the module API refuses to uninstall a catalog install, a pack member included, and leaves a plain folder to its own uninstall (" +
                  (refusedMember ?? "not refused") + ")",
                  refusedMain != null && refusedMember != null && refusedPlain == null &&
                  refusedMember.IndexOf("“" + HelperId + "” was installed from the catalog; uninstall it in Options, Companions", StringComparison.Ordinal) == 0);

            // ---- A2 and A7 (g): a crash right after a member's replace --------------------------------------------------
            reset();
            File.WriteAllBytes(helperFile, f.Edited);
            TickInstallOutcome a2Crash = agreed(plan(f.Second), f.Release2, faultAt("replace:after:" + HelperId + "/animations.xml"));
            fresh();
            CatalogEntryKind a2Kind = CatalogTickInstall.KindOf(EntryId, library);
            string a2Settled = CatalogTickInstall.Reconcile(EntryId, library, null, null);
            fresh();
            string[] a2Kept = Directory.GetFiles(helperDir, "animations.xml.kept-*");
            check("catalog install: A2 a crash right after a member's replace leaves a fresh engine in conflict, and reconciliation keeps the user's earlier bytes (" +
                  a2Kind + "; " + (a2Settled ?? "settled") + "; " + a2Kept.Length + " kept)",
                  !a2Crash.Complete && a2Kind.Kind == CatalogKind.Damaged && a2Settled == null && a2Kept.Length == 1 && sha(a2Kept[0]) == shaOf(f.Edited) &&
                  sha(helperFile) == shaOf(f.Helper2) && Directory.GetFiles(helperDir, ".*.replaced").Length == 0 &&
                  CatalogTickInstall.KindOf(EntryId, library).Kind == CatalogKind.Recorded);

            // ---- A2: a crash right after the record's replace, the clean case -------------------------------------------
            reset();
            TickInstallOutcome a2RecordCrash = run(plan(f.Second), f.Release2, faultAt("replace:after:" + CatalogTickInstall.RecordFileName));
            fresh();
            CatalogEntryKind a2RecordKind = CatalogTickInstall.KindOf(EntryId, library);
            string a2RecordSettled = CatalogTickInstall.Reconcile(EntryId, library, null, null);
            fresh();
            check("catalog install: A2 a crash right after the record's replace is settled by a fresh engine, removing only the app's own earlier record (" +
                  a2RecordKind + "; " + (a2RecordSettled ?? "settled") + ")",
                  !a2RecordCrash.Complete && a2RecordKind.Kind == CatalogKind.Damaged && a2RecordSettled == null &&
                  !File.Exists(Path.Combine(mainDir, CatalogTickInstall.IntentFileName)) && !File.Exists(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName)) &&
                  Directory.GetFiles(mainDir, ".*.replaced").Length == 0 && CatalogTickInstall.KindOf(EntryId, library).Kind == CatalogKind.Recorded &&
                  sha(helperFile) == shaOf(f.Helper));

            // ---- A6 (a), (b): a survivor keeps durable evidence ------------------------------------------------------------
            reset();
            File.WriteAllBytes(helperFile, f.Edited);
            TickInstallOutcome a6a = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            CatalogInstallRecord tomb = recordNow();
            byte[] tombBytes = File.Exists(recordFile) ? File.ReadAllBytes(recordFile) : new byte[0];
            fresh();
            TickInstallOutcome a6b = CatalogTickInstall.Uninstall(HelperId, "Helper B", library, yes, null);
            check("catalog install: A6 a pack uninstall with an edited helper leaves a tombstone naming it, and a fresh engine routes the helper's own uninstall to it, removing nothing (" +
                  said(a6a.Left) + "; " + (a6b.RoutedFrom ?? "not routed") + ")",
                  a6a.Complete && !File.Exists(mainFile) && !File.Exists(stampFile) && lists(a6a.Left, HelperId + "\\animations.xml", CatalogLeftReason.Changed) &&
                  tomb != null && tomb.IsTombstone && tomb.Released.Count == 1 && tomb.Released[0] == HelperId &&
                  a6b.RoutedFrom == HelperId && a6b.Removed.Count == 0 && lists(a6b.Left, HelperId + "\\animations.xml", CatalogLeftReason.Changed) &&
                  sha(helperFile) == shaOf(f.Edited) && bytesAt(recordFile) == Convert.ToBase64String(tombBytes));

            // ---- A6 (c), (d), (e): Clear ------------------------------------------------------------------------------------
            TickInstallOutcome a6d = cancelNow(null);
            bool a6dKept = a6d.Removed.Count == 0 && sha(helperFile) == shaOf(f.Edited) &&
                bytesAt(recordFile) == Convert.ToBase64String(tombBytes);
            if (Directory.Exists(helperDir)) Directory.Delete(helperDir, true);
            Directory.CreateDirectory(mainDir);
            File.WriteAllText(Path.Combine(mainDir, "notes.txt"), "mine");
            TickInstallOutcome a6e = cancelNow(null);
            bool a6eKept = File.Exists(recordFile) && recordNow() != null && recordNow().IsTombstone;
            File.Delete(Path.Combine(mainDir, "notes.txt"));
            TickInstallOutcome a6c = cancelNow(null);
            check("catalog install: A6 Clear removes the tombstone only when every folder it names is gone, the entry's own record family aside (" +
                  a6dKept + ", " + a6eKept + ", " + a6c.Complete + ")",
                  a6dKept && a6e.Tombstone && a6eKept && a6c.Complete && !a6c.Tombstone && !File.Exists(recordFile) && !Directory.Exists(mainDir));

            // ---- A7 (f): an approved replacement keeps the user's bytes ----------------------------------------------------
            reset();
            File.WriteAllBytes(helperFile, f.Edited);
            TickInstallOutcome a7f = agreed(plan(f.Second), f.Release2, null);
            check("catalog install: A7 an approved replacement keeps the old bytes as .kept-1 and lists them (" + said(a7f.Left) + ")",
                  a7f.Complete && sha(helperFile) == shaOf(f.Helper2) && sha(helperFile + ".kept-1") == shaOf(f.Edited) &&
                  lists(a7f.Left, HelperId + "\\animations.xml.kept-1", CatalogLeftReason.YourCopy));

            // ---- A7 (h), member: a canonical that changed before reconciliation ---------------------------------------------
            reset();
            agreed(plan(f.Second), f.Release2, faultAt("replace:after:" + HelperId + "/animations.xml"));
            File.WriteAllBytes(helperFile, f.EditedAgain);
            fresh();
            string a7mSettled = CatalogTickInstall.Reconcile(EntryId, library, null, null);
            CatalogInstallRecord a7mRecord = recordNow();
            string[] a7mKept = Directory.GetFiles(helperDir, "animations.xml.kept-*");
            check("catalog install: A7 a member replace whose file changed before reconciliation keeps the backup and drops that file's row (" +
                  (a7mSettled ?? "settled") + "; " + a7mKept.Length + " kept)",
                  a7mSettled == null && a7mRecord != null && CatalogTickInstall.ProvenSha(a7mRecord, HelperId + "/animations.xml") == null &&
                  a7mKept.Length == 1 && sha(a7mKept[0]) == shaOf(f.Helper) && sha(helperFile) == shaOf(f.EditedAgain));

            // ---- A7 (h), record: a second writer's record displaced by a crashed replace ------------------------------------
            reset();
            byte[] r0 = File.ReadAllBytes(recordFile);
            byte[] other = new UTF8Encoding(false).GetBytes(new UTF8Encoding(false).GetString(r0) + " ");
            TickInstallOutcome hCrash = run(plan(f.Second), f.Release2, new CatalogSeams
            {
                RecordRace = delegate (string target) { File.WriteAllBytes(target, other); },
                Fault = delegate (string step) { if (step == "replace:after:" + CatalogTickInstall.RecordFileName) throw new IOException("injected crash"); },
            });
            fresh();
            CatalogEntryKind hFirst = CatalogTickInstall.KindOf(EntryId, library);
            string hSettled = CatalogTickInstall.Reconcile(EntryId, library, null, null);
            fresh();
            CatalogEntryKind hSecond = CatalogTickInstall.KindOf(EntryId, library);
            TickInstallOutcome hUninstall = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            TickInstallOutcome hCancel = cancelNow(null);
            bool hNothing = hUninstall.Damaged && hUninstall.Removed.Count == 0 && hCancel.Damaged && hCancel.Removed.Count == 0 &&
                File.Exists(helperFile) && File.Exists(mainFile) && File.Exists(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName)) &&
                bytesAt(recordFile + ".kept-1") == Convert.ToBase64String(other);
            TickInstallPlan hUpdate = plan(f.Variant);
            CatalogConsent hConsent = CatalogTickInstall.Ask(ref hUpdate, delegate { return plan(f.Variant); }, library, "Tick pet", yes, new TickInstallOutcome());
            TickInstallOutcome hDone = hConsent == null ? null : CatalogTickInstall.Execute(hUpdate, f.Bytes, hConsent, library, f.Bundled, null);
            CatalogInstallRecord hRecord = recordNow();
            check("catalog install: A7 a record replace that displaced another writer's record stays in conflict for every fresh engine until a set-aside, after which the old rows prove nothing (" +
                  hFirst + "; " + (hSettled ?? "settled") + "; " + hSecond + "; " + (hDone == null ? "not run" : hDone.Error ?? hDone.Refusal ?? "finished") + ")",
                  !hCrash.Complete && hFirst.Kind == CatalogKind.Damaged && hSettled == null && hSecond.Kind == CatalogKind.Damaged && hNothing &&
                  hDone != null && hDone.Complete && hRecord != null &&
                  CatalogTickInstall.ProvenSha(hRecord, HelperId + "/animations.xml") == null &&
                  !File.Exists(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName)) && CatalogTickInstall.KindOf(EntryId, library).Kind == CatalogKind.Recorded);

            // ---- adopted condition 2: a set-aside keeps the membership reservation ------------------------------------------
            reset();
            File.WriteAllBytes(helperFile, f.Edited);
            CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            Directory.CreateDirectory(mainDir);
            File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.ConflictFileName), "{ conflict }");
            TickInstallPlan reserve = plan(f.Dropped);
            CatalogConsent reserveConsent = CatalogTickInstall.Ask(ref reserve, delegate { return plan(f.Dropped); }, library, "Tick pet", yes, new TickInstallOutcome());
            TickInstallOutcome reserved = reserveConsent == null ? null : CatalogTickInstall.Execute(reserve, f.MainOnly, reserveConsent, library, f.Bundled, null);
            CatalogInstallRecord reservedRecord = recordNow();
            CatalogEntryKind reservedKind = CatalogTickInstall.KindOf(HelperId, library);
            check("catalog install: A7 a set-aside to a pack without an edited surviving helper keeps it a member of the entry, never removed (" +
                  (reserved == null ? "not run" : reserved.Error ?? reserved.Refusal ?? "finished") + "; " + reservedKind + ")",
                  reserved != null && reserved.Complete && reservedRecord != null && reservedRecord.Released.Contains(HelperId) &&
                  reservedKind.Kind == CatalogKind.Member && reservedKind.Entry == EntryId && sha(helperFile) == shaOf(f.Edited));

            ObservedCatalogMessages(check, f, plan, reset);
            AuditSlice5(check, f, plan, run, faultAt, yes, fresh, clear, reset);
            AuditRecoveryFollowups(check, f, plan, clear, reset);
            StoppedAnswerFallback(check, f, plan, reset);
            clear();
        }

        // catfu-1208 (Codex H's review of cf4f0274, 0ba4c076; DECISIONS 718): an update stopped by an error that none of the
        // written-file statements covers (a member another program holds at its replace, nothing set aside) is answered with
        // the error and then only "The next attempt checks the companion library again." for an update, and for a download when the library is checked (hostfu-1209),
        // through the formatter the pane shows (UnfinishedText); never that what was done is recorded or that a retry
        // finishes it. Each answer is compared whole, the status line too, with words chosen here.
        private static void StoppedAnswerFallback(Action<string, bool> check, RuleFixture f, Func<CatalogTickVariant, TickInstallPlan> plan, Action reset)
        {
            string library = f.Library;
            string helperFile = Path.Combine(library, HelperId, "animations.xml");
            reset();
            string helperBefore = CompanionProvenance.HashFile(helperFile);
            TickInstallPlan held = plan(f.Second);
            TickInstallOutcome stopped = null;
            using (new FileStream(helperFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                stopped = CatalogTickInstall.Execute(held, f.Release2, CatalogConsent.To(held), library, f.Bundled, null);
            bool fallback = stopped != null && !stopped.Complete && stopped.Refusal == null && stopped.Error != null &&
                stopped.Error.IndexOf(HelperId + "\\animations.xml", StringComparison.Ordinal) >= 0 &&
                !stopped.RecordChangedBeforeWriting && stopped.UnrecordedWrite == null && stopped.ChangedRecordWrite == null &&
                stopped.UnconfirmedWrite == null && stopped.RecordedWrite == null && stopped.ProvenWrite == null && stopped.SetAsideAs == null &&
                held.Questions.Count == 0 && CompanionProvenance.HashFile(helperFile) == helperBefore;
            string error = stopped == null || stopped.Error == null ? "no error" : stopped.Error;
            const string tail = ". The next attempt checks the companion library again.";
            // N-catalog-retry-recheck-copy-01 (hostfu-1209): a download's retry can stop at its fetch or validation, before it
            // looks at the library, so its sentence says when the library is checked.
            const string downloadTail = ". Download again to retry: the app checks the companion library again after the files download and pass validation.";
            string updateShown = "no error", downloadShown = "no error", update = "no error", download = "no error";
            if (stopped != null && stopped.Error != null)
            {
                update = CatalogTickInstall.UnfinishedText("Tick pet", stopped, true, out updateShown);
                download = CatalogTickInstall.UnfinishedText("Tick pet", stopped, false, out downloadShown);
            }
            check("catalog install: catfu-1208 W1 an update stopped by a member another program holds says the error and then only that the next attempt checks the companion library again (" +
                  update + ")",
                  fallback && update == "Couldn't finish updating Tick pet: " + error + tail &&
                  updateShown == "Couldn't finish updating Tick pet: " + Wpf.PaneText.Short(error) + tail);
            check("catalog install: catfu-1208 W2 the same stop said of a download says the error and then only that a new download checks the companion library again after its files download and pass validation (" +
                  download + ")",
                  fallback && download == "Couldn't finish downloading Tick pet: " + error + downloadTail &&
                  downloadShown == "Couldn't finish downloading Tick pet: " + Wpf.PaneText.Short(error) + downloadTail);
            reset();
        }

        private static void AuditRecoveryFollowups(Action<string, bool> check, RuleFixture f,
            Func<CatalogTickVariant, TickInstallPlan> plan, Action clear, Action reset)
        {
            string directory = Path.Combine(f.Library, EntryId);
            string record = Path.Combine(directory, "catalog.install.json");
            string intent = record + ".replacing", marker = record + ".conflict", kept = record + ".kept-1";
            const string backupName = ".catalog.install.json.0123456789abcdef0123456789abcdef.replaced";
            string backup = Path.Combine(directory, backupName);
            string payload = Path.Combine(directory, "animations.xml");
            string entry = EntryId + "\\";
            var utf8 = new UTF8Encoding(false);
            Func<string, string> hash = delegate (string path) { return File.Exists(path) ? CompanionProvenance.HashFile(path) : "missing"; };
            Action<string, string> putIntent = delegate (string oldSha, string newSha)
            {
                File.WriteAllBytes(intent, CatalogTickInstall.IntentBytes(new CatalogReplaceIntent
                {
                    Backup = backupName, Expected = new CatalogFileObservation { State = CatalogFileState.Hashed, Hash = oldSha },
                    NewSha = newSha,
                }));
            };
            Func<string> askNo = delegate
            {
                TickInstallPlan p = plan(f.Variant);
                string question = null;
                CatalogTickInstall.Ask(ref p, delegate { return plan(f.Variant); }, f.Library, "Tick pet",
                    delegate (string q) { question = q; return false; }, new TickInstallOutcome());
                return question;
            };

            // A crash can leave exactly this state between persisting the intent and calling File.Replace.
            reset();
            string prior = hash(record), priorPayload = hash(payload);
            string candidate = Path.Combine(directory, ".catalog.install.json.fedcba9876543210fedcba9876543210.tmp");
            File.WriteAllText(candidate, File.ReadAllText(record) + " ", utf8);
            string proposed = hash(candidate);
            putIntent(prior, proposed);
            string stop = CatalogTickInstall.Reconcile(EntryId, f.Library, null, null);
            bool simple = stop == null && !File.Exists(intent) && !File.Exists(backup) && !File.Exists(kept) && !File.Exists(marker) &&
                prior != proposed && hash(candidate) == proposed && hash(record) == prior && hash(payload) == priorPayload &&
                CatalogTickInstall.KindOf(EntryId, f.Library).Kind == CatalogKind.Recorded;
            // A prior set-aside leaves kept records and numbered markers. They do not belong to this replace.
            string olderMarker = marker + "-2";
            File.WriteAllText(kept, "prior displaced record", utf8);
            File.WriteAllText(olderMarker, "prior numbered marker", utf8);
            string keptBefore = hash(kept), markerBefore = hash(olderMarker);
            putIntent(prior, proposed);
            stop = CatalogTickInstall.Reconcile(EntryId, f.Library, null, null);
            check("catalog-followups: recovery clears the pre-replace intent and preserves the unmodified record",
                simple && stop == null && !File.Exists(intent) && !File.Exists(backup) && !File.Exists(marker) &&
                hash(kept) == keptBefore && hash(olderMarker) == markerBefore && hash(candidate) == proposed &&
                hash(record) == prior && hash(payload) == priorPayload && CatalogTickInstall.KindOf(EntryId, f.Library).Kind == CatalogKind.Recorded);

            // Before the uninstall question recovery deletes a verified backup and intent; declining keeps the payload.
            reset();
            prior = hash(record);
            priorPayload = hash(payload);
            File.WriteAllText(backup, File.ReadAllText(record) + " ", utf8);
            putIntent(hash(backup), prior);
            bool declined = false;
            TickInstallOutcome uninstall = CatalogTickInstall.Uninstall(EntryId, "Tick pet", f.Library,
                delegate (string q) { declined = true; return false; }, null);
            string expectedStatus = "Recovery removed " + entry + backupName + ". Recovery removed " + entry + "catalog.install.json.replacing." +
                "\n\nRemoval result after recovery\nNothing was removed: you kept it.";
            check("catalog-followups: recovery names the deleted backup and intent in a declined uninstall status",
                declined && CatalogTickInstall.StatusText("Tick pet", uninstall) == expectedStatus &&
                CatalogTickInstall.ResultText("Tick pet", uninstall, f.Library) == expectedStatus &&
                !File.Exists(backup) && !File.Exists(intent) && !File.Exists(marker) && hash(record) == prior && hash(payload) == priorPayload);

            // Use a readable invalid record so the damaged-card cancel has a short, deterministic list.
            Action seedDamaged = delegate
            {
                clear();
                Directory.CreateDirectory(directory);
                File.WriteAllText(record, "{}", utf8);
                File.WriteAllText(backup, "displaced record", utf8);
                putIntent(new string('a', 64), hash(record));
            };
            seedDamaged();
            string displaced = hash(backup), intentBefore = hash(intent);
            string renames = "Recovery renamed " + entry + backupName + " to " + entry + "catalog.install.json.kept-1. " +
                "Recovery renamed " + entry + "catalog.install.json.replacing to " + entry + "catalog.install.json.conflict.";
            CatalogUnfinished card = CatalogTickInstall.UnfinishedInstalls(f.Library).Find(x => x.Id == EntryId);
            TickInstallOutcome cancel = CatalogTickInstall.Cancel(EntryId, card == null ? null : card.Token, f.Library, null);
            string expectedCancel = renames + "\n\nRemoval result after recovery\nNothing was removed. The record of what the app installed for “" +
                EntryId + "” is damaged (its schema is not 3), so the app cannot tell which files it wrote.\n\nEverything stays where it is:\n" +
                "- " + entry + "catalog.install.json (the app's record of what it installed, which is damaged: its schema is not 3)\n" +
                "- " + entry + "catalog.install.json.conflict (the conflict marker beside the app's record: an interrupted replace left it in conflict)\n" +
                "- " + entry + "catalog.install.json.kept-1 (left by an interrupted write)\n" +
                "Other folders the app may have written for it cannot be identified without that record.";
            check("catalog-followups: recovery names the displaced backup and marker in the damaged card's cancel answer",
                card != null && cancel.Damaged && CatalogTickInstall.CancelText(EntryId, cancel, f.Library) == expectedCancel &&
                !File.Exists(backup) && !File.Exists(intent) && hash(kept) == displaced && hash(marker) == intentBefore);

            // Round 2 of the merge reconciliation (lead decision 2 on Codex F's cold review of 4e81ed86): a folder at the record's
            // name with a readable marker beside it. No record stands there, so Show what stays and the damaged card's cancel say
            // what does: the marker's line names the folder at the record's name, never "the app's record".
            clear();
            Directory.CreateDirectory(record);
            File.WriteAllText(marker, "marker beside a folder", utf8);
            string besideBefore = hash(marker);
            string markerLine = "- " + entry + "catalog.install.json.conflict (a file at the conflict marker's name, beside a folder or other item at " +
                "catalog.install.json, where the app expects its record; the app has no record of who wrote it)\n";
            string besideShown = CatalogTickInstall.LeftList(CatalogTickInstall.Staying(EntryId, f.Library));
            CatalogUnfinished besideCard = CatalogTickInstall.UnfinishedInstalls(f.Library).Find(x => x.Id == EntryId);
            TickInstallOutcome besideCancel = CatalogTickInstall.Cancel(EntryId, besideCard == null ? null : besideCard.Token, f.Library, null);
            string besideAnswer = CatalogTickInstall.CancelText(EntryId, besideCancel, f.Library) ?? "";
            check("reconcile-next2: O1 a marker beside a folder at the record name is listed beside that folder, not beside a record, in Show what stays and the damaged cancel (" +
                  besideShown.Replace("\n", " ") + "| " + besideAnswer.Replace("\n", " ") + ")",
                besideCard != null && besideCard.State == CatalogUnfinishedState.Damaged && besideShown.Contains(markerLine) &&
                besideCancel.Damaged && besideAnswer.Contains(markerLine) &&
                besideShown.IndexOf("beside the app's record", StringComparison.Ordinal) < 0 &&
                besideAnswer.IndexOf("beside the app's record", StringComparison.Ordinal) < 0 &&
                Directory.Exists(record) && hash(marker) == besideBefore);

            const string next =" Setting the record aside leaves the companion files in place. The app asks before replacing a companion file it cannot show it wrote.";
            const string markerOffer = " If a conflict marker is present when the app checks after writing the fresh record, the app sets it aside when it can rename the file. If the marker stays, the app reports it.";
            const string canonicalOffer = "\n\nSet the record aside (it is kept beside the files as catalog.install.json.damaged, or under a numbered name when that one is taken) and go on? ";
            reset();
            File.WriteAllText(backup, "displaced record", utf8);
            putIntent(new string('a', 64), hash(record));
            displaced = hash(backup);
            intentBefore = hash(intent);
            string whole = askNo();
            string expectedWhole = "The record of what the app installed for “Tick pet” reads whole, but an interrupted replace left it in conflict. " +
                "It still shows which files the app wrote.\n\n" + renames + canonicalOffer +
                "The app then starts a fresh record that shows none of the files the old one did." + markerOffer + next;
            check("catalog-followups: recovery is named in the whole record's set-aside question",
                whole == expectedWhole && !File.Exists(backup) && !File.Exists(intent) && hash(kept) == displaced && hash(marker) == intentBefore);

            seedDamaged();
            displaced = hash(backup);
            intentBefore = hash(intent);
            string damaged = askNo();
            string expectedDamaged = "The record of what the app installed for “Tick pet” is damaged: its schema is not 3. " +
                "The app cannot tell which files it wrote.\n\n" + renames + canonicalOffer + "The app then starts a fresh install record." + markerOffer + next;
            check("catalog-followups: recovery is named in the damaged record's set-aside question",
                damaged == expectedDamaged && !File.Exists(backup) && !File.Exists(intent) && hash(kept) == displaced && hash(marker) == intentBefore);

            clear();
            Directory.CreateDirectory(directory);
            string standIn = Path.Combine(directory, "catalog.pack.json");
            File.WriteAllText(standIn, "legacy record", utf8);
            string legacy = askNo();
            string expectedLegacy = "The app found no install record for “Tick pet”. It found a readable file at catalog.pack.json instead." +
                "\n\nSet catalog.pack.json aside (it is kept beside the files as catalog.pack.json.damaged, or under a numbered name when that one is taken) and go on? " +
                "The app then starts a fresh install record. After copying catalog.pack.json, the app removes the original if its bytes still match the copy." + markerOffer + next;
            bool declinedLegacy = legacy == expectedLegacy && !File.Exists(record) && File.ReadAllText(standIn) == "legacy record" &&
                !File.Exists(standIn + ".damaged") && !File.Exists(marker);
            TickInstallPlan legacyPlan = plan(f.Variant);
            var accepted = new TickInstallOutcome();
            string acceptedQuestion = null;
            try
            {
                CatalogTickInstall.SetAsideWrittenSeam = delegate { File.WriteAllText(marker, "later marker", utf8); };
                CatalogTickInstall.Ask(ref legacyPlan, delegate { return plan(f.Variant); }, f.Library, "Tick pet", delegate (string q)
                {
                    if (acceptedQuestion != null) return false;
                    acceptedQuestion = q;
                    return true;
                }, accepted);
            }
            finally { CatalogTickInstall.SetAsideWrittenSeam = null; }
            check("catalog-followups: recovery question names the absent record and the selected legacy file",
                declinedLegacy && acceptedQuestion == expectedLegacy && accepted.SetAsideAs == entry + "catalog.pack.json.damaged" &&
                CatalogTickInstall.ReadRecord(EntryId, f.Library).Status == CatalogRecordStatus.Valid && !File.Exists(standIn) &&
                File.ReadAllText(standIn + ".damaged") == "legacy record" && !File.Exists(marker) &&
                File.Exists(marker + ".damaged") && File.ReadAllText(marker + ".damaged") == "later marker");

            Func<string, bool> declineStandIn = delegate (string filename)
            {
                clear();
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, filename);
                File.WriteAllText(path, "keep these bytes", utf8);
                string before = hash(path);
                TickInstallPlan askPlan = plan(f.Variant);
                var answer = new TickInstallOutcome();
                int asked = 0;
                CatalogConsent consent = CatalogTickInstall.Ask(ref askPlan, delegate { return plan(f.Variant); }, f.Library,
                    "Harbor fox", delegate { asked++; return false; }, answer);
                string written = "The app did not install or update any of the companion's files: the app found no install record for “Harbor fox”, " +
                    "and you kept the file at " + filename + ".";
                return asked == 1 && consent == null && CatalogTickInstall.RefusalText("Harbor fox", answer) == written &&
                    hash(path) == before && !File.Exists(record) && !File.Exists(path + ".damaged");
            };
            bool legacyDeclined = declineStandIn("catalog.pack.json");
            bool markerDeclined = declineStandIn("Catalog.Install.Json.Conflict");
            check("catalog-followups: recovery decline identifies the kept stand-in and the absent install record", legacyDeclined && markerDeclined);
            clear();
        }

        /// <summary>
        /// The catalog half of audit slice 5 (marathon-1201 lane w2-catalog): a finished record write stopped before its
        /// intent went (N-audit-1201-F-C35), a cancel of an update left pending (F-C36), a backup name Windows forbids
        /// (F-C44), and a stopped record write's temporary file at an uninstall (F-C45). Each leg starts from a known library.
        /// </summary>
        private static void AuditSlice5(Action<string, bool> check, RuleFixture f, Func<CatalogTickVariant, TickInstallPlan> plan,
            Func<TickInstallPlan, Dictionary<string, byte[]>, CatalogSeams, TickInstallOutcome> run, Func<string, CatalogSeams> faultAt,
            Func<string, bool> yes, Action fresh, Action clear, Action reset)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string mainFile = Path.Combine(mainDir, "animations.xml");
            string stampFile = Path.Combine(mainDir, "catalog.sha256");
            string helperDir = Path.Combine(library, HelperId);
            string helperFile = Path.Combine(helperDir, "animations.xml");
            string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            string intentFile = Path.Combine(mainDir, CatalogTickInstall.IntentFileName);
            string markerFile = Path.Combine(mainDir, CatalogTickInstall.ConflictFileName);
            Func<string, string> sha = delegate (string path) { return File.Exists(path) ? CompanionProvenance.HashFile(path) : "missing"; };
            var utf8 = new UTF8Encoding(false);
            // The pane's card as it is listed now, clicked at once.
            Func<CatalogSeams, TickInstallOutcome> cancelNow = delegate (CatalogSeams s)
            { return CatalogTickInstall.Cancel(EntryId, CatalogTickInstall.CardToken(EntryId, library), library, s); };

            // ---- F-C35: the record at the intent's new bytes, its backup gone: the write finished ----------------------------
            // RecordGuard.Write settles the backup of the app's own record (removing it) and only then removes the intent, and
            // Reconcile's clean case does the same; a stop between the two leaves exactly this, written here as IntentBytes
            // writes an intent, naming a backup that does not exist and the record's own hash.
            Action<string> intentFor = delegate (string newSha)
            {
                File.WriteAllBytes(intentFile, CatalogTickInstall.IntentBytes(new CatalogReplaceIntent
                {
                    Backup = "." + CatalogTickInstall.RecordFileName + "." + Guid.NewGuid().ToString("N") + ".replaced",
                    Expected = new CatalogFileObservation { State = CatalogFileState.Hashed, Hash = new string('e', 64) },
                    NewSha = newSha,
                }));
            };
            reset();
            string c35Record = sha(recordFile);
            intentFor(c35Record);
            fresh();
            string c35Settled = CatalogTickInstall.Reconcile(EntryId, library, null, null);
            fresh();
            CatalogEntryKind c35Kind = CatalogTickInstall.KindOf(EntryId, library);
            check("catalog install: F-C35 a finished record write stopped before its intent went is settled: only the intent goes, and the entry reads as recorded (" +
                  (c35Settled ?? "settled") + "; " + c35Kind + ")",
                  c35Settled == null && c35Kind.Kind == CatalogKind.Recorded && !File.Exists(intentFile) && !File.Exists(markerFile) &&
                  sha(recordFile) == c35Record && File.Exists(mainFile) && File.Exists(helperFile));
            // The same state beside a kept copy of a record is what a replace that displaced another writer's record leaves
            // when stopped between renaming those bytes aside and turning its intent into the conflict marker: it stays a
            // conflict, the kept copy untouched.
            reset();
            File.WriteAllText(recordFile + ".kept-1", "{ another writer's record }");
            intentFor(sha(recordFile));
            fresh();
            string c35KeptSettled = CatalogTickInstall.Reconcile(EntryId, library, null, null);
            fresh();
            CatalogEntryKind c35KeptKind = CatalogTickInstall.KindOf(EntryId, library);
            check("catalog install: F-C35 the same state beside a kept copy of a record stays a conflict, as a stopped displacing replace must (" +
                  (c35KeptSettled ?? "settled") + "; " + c35KeptKind + ")",
                  c35KeptSettled == null && c35KeptKind.Kind == CatalogKind.Damaged && File.Exists(markerFile) && !File.Exists(intentFile) &&
                  File.Exists(recordFile + ".kept-1") && File.ReadAllText(recordFile + ".kept-1") == "{ another writer's record }");

            // ---- F-C36: a cancel never uninstalls a companion an update left pending ------------------------------------------
            // A release whose main member changed, stopped at the main member's write: the update is pending, every row of the
            // committed install still in the record.
            byte[] main2 = utf8.GetBytes(utf8.GetString(f.Main) + "\n<!-- release 2 of the main member -->");
            var updated = new List<KeyValuePair<string, byte[]>>
            {
                new KeyValuePair<string, byte[]>(MainKey, main2), new KeyValuePair<string, byte[]>(HelperKey, f.Helper),
            };
            CatalogTickVariant update = VariantOf("1.13.0", PackId, updated);
            reset();
            string c36Committed = sha(mainFile);
            TickInstallOutcome c36Stop = run(plan(update), BytesOf(updated), faultAt("write:" + EntryId));
            fresh();
            List<CatalogUnfinished> c36Listed = CatalogTickInstall.UnfinishedInstalls(library);
            TickInstallOutcome c36Cancel = cancelNow(null);
            string c36Text = CatalogTickInstall.CancelText(EntryId, c36Cancel, library);
            // N-catalog-pending-update-completion-copy-01 (hostfu-1209): Update tries again, never "finishes the update".
            string c36Refusal = "an update of " + (char)0x201C + EntryId + (char)0x201D + " did not finish and a cancel never uninstalls a " +
                "companion; Update tries the update again, and Uninstall removes the companion";
            check("catalog install: F-C36 a cancel of an update left pending removes nothing and names Update again (" +
                  string.Join(", ", c36Listed.ConvertAll(u => u.Id + " " + u.State + " " + u.Reason).ToArray()) + "; " + c36Text.Split('\n')[0] + ")",
                  !c36Stop.Complete && c36Listed.Exists(u => u.Id == EntryId && u.State == CatalogUnfinishedState.Pending && u.Reason == "update") &&
                  !c36Cancel.Complete && c36Cancel.Removed.Count == 0 && c36Cancel.Error == null && c36Cancel.Refusal != null &&
                  c36Cancel.Refusal == c36Refusal && c36Text.IndexOf(c36Refusal, StringComparison.Ordinal) >= 0 &&
                  sha(mainFile) == c36Committed && File.Exists(helperFile) && File.Exists(stampFile) &&
                  CatalogTickInstall.HasPending(EntryId, library));
            // WITNESS: the uninstall the refusal names, which asks, still removes a companion an update left pending.
            reset();
            run(plan(update), BytesOf(updated), faultAt("write:" + EntryId));
            fresh();
            TickInstallOutcome c36Uninstall = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            check("catalog install: F-C36 WITNESS an uninstall, which asks, removes a companion an update left pending (" +
                  (c36Uninstall.Error ?? c36Uninstall.Refusal ?? "finished") + ")",
                  c36Uninstall.Complete && !Directory.Exists(mainDir) && !Directory.Exists(helperDir));

            // ---- F-C44: a backup name Windows forbids -------------------------------------------------------------------------
            // Two damaged inputs: a record whose replace row names ".x<y.replaced", and an intent that names it. Each is set up
            // afresh before each operation, so every operation meets the damage as it was written.
            Action rowDamage = delegate
            {
                reset();
                JsonObject rec = (JsonObject)JsonNode.Parse(File.ReadAllText(recordFile));
                rec["pending"] = new JsonObject
                {
                    ["operation"] = "update",
                    ["planned"] = new JsonArray(),
                    ["replacing"] = new JsonArray(new JsonObject
                    {
                        ["file"] = EntryId + "/animations.xml", ["backup"] = ".x<y.replaced", ["oldSha256"] = new string('a', 64),
                        ["newSha256"] = new string('b', 64), ["oldProof"] = "row",
                    }),
                };
                File.WriteAllText(recordFile, rec.ToJsonString());
                fresh();
            };
            Action intentDamage = delegate
            {
                reset();
                File.WriteAllText(intentFile, "{\"backup\":\".x<y.replaced\",\"oldSha256\":\"" + new string('a', 64) + "\",\"newSha256\":\"" + sha(recordFile) + "\"}");
                fresh();
            };
            Func<Action, string> damagedEverywhere = delegate (Action damage)
            {
                var wrong = new List<string>();
                damage();
                TickInstallOutcome u = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                if (!u.Damaged || u.Error != null || u.Removed.Count > 0) wrong.Add("uninstall " + (u.Error ?? (u.Damaged ? "damaged" : "not damaged")));
                damage();
                TickInstallOutcome c = cancelNow(null);
                if (!c.Damaged || c.Error != null || c.Removed.Count > 0) wrong.Add("cancel " + (c.Error ?? (c.Damaged ? "damaged" : "not damaged")));
                damage();
                try
                {
                    TickInstallPlan p = plan(f.Variant);
                    if (p.RecordProblem == null || p.SetAsideFile == null) wrong.Add("plan offers no set-aside (" + (p.RecordProblem ?? "no problem") + ")");
                }
                catch (Exception ex) { wrong.Add("plan threw " + ex.GetType().Name + ": " + ex.Message); }
                if (!File.Exists(mainFile) || !File.Exists(helperFile)) wrong.Add("a file was removed");
                return wrong.Count == 0 ? null : string.Join("; ", wrong.ToArray());
            };
            string c44Row = damagedEverywhere(rowDamage);
            check("catalog install: F-C44 a record whose replace row names a backup Windows forbids is damaged: uninstall and cancel say so, and a plan offers the set-aside (" +
                  (c44Row ?? "as designed") + ")", c44Row == null);
            string c44Intent = damagedEverywhere(intentDamage);
            check("catalog install: F-C44 an intent naming a backup Windows forbids is a conflict: uninstall and cancel say damaged, and a plan offers the set-aside (" +
                  (c44Intent ?? "as designed") + ")", c44Intent == null);

            // ---- F-C45: a stopped record write's temporary file goes with the record ---------------------------------------------
            // Each as WriteIfUnchanged names its temporary file: "." + the name a record-family writer passes it + "." + a GUID +
            // ".tmp": the record and its intent (RecordGuard.Write), and a set-aside's copies (SetAside: the record's, bl/c's
            // record's, the conflict marker's, the second free name included). Round 2: decided once, so the question never
            // lists one as staying, the uninstall removes each, and the result lists none.
            reset();
            var c45Names = new List<string>
            {
                "." + CatalogTickInstall.RecordFileName + "." + Guid.NewGuid().ToString("N") + ".tmp",
                "." + CatalogTickInstall.IntentFileName + "." + Guid.NewGuid().ToString("N") + ".tmp",
                "." + CatalogTickInstall.SetAsideName(CatalogTickInstall.RecordFileName, 2) + "." + Guid.NewGuid().ToString("N") + ".tmp",
                "." + CatalogTickInstall.SetAsideName(CatalogTickInstall.UnreleasedRecordFileName, 1) + "." + Guid.NewGuid().ToString("N") + ".tmp",
                "." + CatalogTickInstall.SetAsideName(CatalogTickInstall.ConflictFileName, 1) + "." + Guid.NewGuid().ToString("N") + ".tmp",
            };
            foreach (string name in c45Names) File.WriteAllText(Path.Combine(mainDir, name), "{ a write stopped part way");
            string c45Asked = null;
            TickInstallOutcome c45 = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, delegate (string q) { c45Asked = q; return true; }, null);
            List<CatalogUnfinished> c45Left = CatalogTickInstall.UnfinishedInstalls(library);
            string c45Result = CatalogTickInstall.ResultText("Tick pet", c45, library);
            bool c45Unsaid = c45Asked != null && c45Asked.IndexOf("These stay", StringComparison.Ordinal) < 0 &&
                !c45Names.Exists(n => c45Asked.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0 || c45Result.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    c45.Left.Exists(l => l.Path.IndexOf(n, StringComparison.OrdinalIgnoreCase) >= 0));
            check("catalog install: F-C45 an uninstall removes a stopped record write's temporary files with the record, so no damaged card stays, and neither its question nor its result lists one as staying (" +
                  (c45.Error ?? c45.Refusal ?? "finished") + "; " + string.Join(", ", c45Left.ConvertAll(u => u.Id + " " + u.State + " " + u.Reason).ToArray()) +
                  "; asked: " + (c45Asked ?? "nothing").Replace("\n", " ") + "; left: " + CatalogTickInstall.LeftList(c45.Left).Replace("\n", " ") + ")",
                  c45.Complete && !c45.Tombstone && !Directory.Exists(mainDir) && !Directory.Exists(helperDir) && c45Left.Count == 0 && c45Unsaid &&
                  c45Asked.IndexOf("Uninstall “Tick pet”? This deletes it from your companion library.", StringComparison.Ordinal) == 0 &&
                  c45Result.IndexOf("Uninstalled “Tick pet”.", StringComparison.Ordinal) == 0);
            // WITNESS: only that shape is the app's temporary file; a near miss is not removed.
            reset();
            string nearMiss = Path.Combine(mainDir, "." + CatalogTickInstall.RecordFileName + ".0123456789abcdef.tmp");
            File.WriteAllText(nearMiss, "not the app's");
            TickInstallOutcome c45Near = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            check("catalog install: F-C45 WITNESS a record-family name that is not a temporary file's shape is never removed (" +
                  (c45Near.Error ?? c45Near.Refusal ?? "finished") + ")",
                  c45Near.Complete && File.Exists(nearMiss) && File.ReadAllText(nearMiss) == "not the app's" && !File.Exists(mainFile));

            AuditSlice5Round2(check, f, plan, run, faultAt, yes, fresh, clear, reset);
            AuditSlice5Round3(check, f, plan, run, faultAt, yes, clear, reset);
            AuditSlice5Round4(check, f, plan, run, yes, clear, reset);
            AuditSlice5Round5(check, f, plan, run, yes, clear, reset);
            AuditSlice5Round6(check, f, plan, run, faultAt, yes, fresh, clear, reset);
            AuditSlice5Round7(check, f, plan, run, faultAt, fresh, clear, reset);
            AuditSlice5Round8(check, f, plan, run, faultAt, fresh, clear, reset);
            AuditSlice5Round9(check, f, plan, clear, reset);
            AuditSlice5Round10(check, f, plan, clear, reset);
            AuditSlice5Round11(check, f, plan, clear, reset);
            clear();
        }

        /// <summary>
        /// Round 2 of audit slice 5's catalog half (Codex C's review of 1654b326, the lead's decisions): a cancel card bound to
        /// what it showed, and a cancel of a completed install refused (F-C36); the record family's temporary files told by the
        /// exact names its writers use, a folder of nothing but them, and a kept record-family file keeping the record as a
        /// tombstone (F-C45). Each leg starts from a known library.
        /// </summary>
        private static void AuditSlice5Round2(Action<string, bool> check, RuleFixture f, Func<CatalogTickVariant, TickInstallPlan> plan,
            Func<TickInstallPlan, Dictionary<string, byte[]>, CatalogSeams, TickInstallOutcome> run, Func<string, CatalogSeams> faultAt,
            Func<string, bool> yes, Action fresh, Action clear, Action reset)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string mainFile = Path.Combine(mainDir, "animations.xml");
            string helperDir = Path.Combine(library, HelperId);
            string helperFile = Path.Combine(helperDir, "animations.xml");
            string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            Func<string, string> sha = delegate (string path) { return File.Exists(path) ? CompanionProvenance.HashFile(path) : "missing"; };
            Func<string, CatalogUnfinished> cardOf = delegate (string id)
            { return CatalogTickInstall.UnfinishedInstalls(library).Find(u => string.Equals(u.Id, id, StringComparison.OrdinalIgnoreCase)); };
            Func<CatalogUnfinished, TickInstallOutcome> click = delegate (CatalogUnfinished card)
            { return CatalogTickInstall.Cancel(card == null ? EntryId : card.Id, card == null ? null : card.Token, library, null); };
            Func<string> cards = delegate
            { return string.Join(", ", CatalogTickInstall.UnfinishedInstalls(library).ConvertAll(u => u.Id + " " + u.State + " " + u.Reason).ToArray()); };
            Func<List<CatalogLeft>, string, CatalogLeftReason, bool> lists = delegate (List<CatalogLeft> left, string path, CatalogLeftReason reason)
            { return left.Exists(l => string.Equals(l.Path, path, StringComparison.OrdinalIgnoreCase) && l.Reason == reason); };

            // ---- F-C36: a cancel of a completed install ---------------------------------------------------------------------
            // A card built from the install as it is now (no card lists it, so this is the engine's own refusal): nothing is
            // unfinished, so there is nothing to cancel, and the answer names Uninstall, which asks.
            reset();
            string doneRecord = sha(recordFile), doneMain = sha(mainFile);
            TickInstallOutcome done = CatalogTickInstall.Cancel(EntryId, CatalogTickInstall.CardToken(EntryId, library), library, null);
            string doneText = CatalogTickInstall.CancelText(EntryId, done, library);
            check("catalog install: F-C36 a cancel of a completed install removes nothing and names Uninstall (" + doneText.Split('\n')[0] + ")",
                  !done.Complete && done.Removed.Count == 0 && done.Error == null && done.Refusal == CatalogTickInstall.InstalledText(EntryId) &&
                  done.Refusal.IndexOf("Uninstall", StringComparison.Ordinal) >= 0 && doneText.IndexOf("Nothing was removed: ", StringComparison.Ordinal) == 0 &&
                  sha(recordFile) == doneRecord && sha(mainFile) == doneMain && File.Exists(helperFile) && cardOf(EntryId) == null);

            // ---- F-C36: a card that outlives what it showed ----------------------------------------------------------------
            // (a) The card of a first install stopped before its main file; another writer then finishes that install. (b) The
            // card of the same stop; another writer removes it and installs again, stopped at its commit: unfinished again, but
            // not what the card showed. Each click removes nothing. WITNESS (c): the card listed now removes what (b) left.
            clear();
            run(plan(f.Variant), f.Bytes, faultAt("write:" + EntryId));
            CatalogUnfinished staleA = cardOf(EntryId);
            run(plan(f.Variant), f.Bytes, null);
            string finishedRecord = sha(recordFile);
            TickInstallOutcome outlivedA = click(staleA);
            bool outlivedAKept = staleA != null && staleA.State == CatalogUnfinishedState.Pending && !outlivedA.Complete && outlivedA.Removed.Count == 0 &&
                outlivedA.Refusal == CatalogTickInstall.StaleCardText(EntryId) && sha(recordFile) == finishedRecord && File.Exists(mainFile) && File.Exists(helperFile);
            clear();
            run(plan(f.Variant), f.Bytes, faultAt("write:" + EntryId));
            CatalogUnfinished staleB = cardOf(EntryId);
            TickInstallOutcome removedMeanwhile = click(cardOf(EntryId));
            bool removedB = removedMeanwhile.Complete && !Directory.Exists(mainDir) && !Directory.Exists(helperDir);
            run(plan(f.Variant), f.Bytes, faultAt("commit"));
            string againRecord = sha(recordFile);
            TickInstallOutcome outlivedB = click(staleB);
            bool outlivedBKept = staleB != null && removedB && !outlivedB.Complete && outlivedB.Removed.Count == 0 &&
                outlivedB.Refusal == CatalogTickInstall.StaleCardText(EntryId) && sha(recordFile) == againRecord && File.Exists(mainFile) && File.Exists(helperFile);
            TickInstallOutcome current = click(cardOf(EntryId));
            check("catalog install: F-C36 a card that outlives what it showed removes nothing: its install finished, or was removed and made again, meanwhile (" +
                  (outlivedA.Refusal ?? outlivedA.Error ?? "not refused") + " | " + (outlivedB.Refusal ?? outlivedB.Error ?? "not refused") +
                  "; WITNESS " + (current.Error ?? current.Refusal ?? "removed") + ")",
                  outlivedAKept && outlivedBKept && current.Complete && !Directory.Exists(mainDir) && !Directory.Exists(helperDir));

            // ---- F-C45: a temporary file's name for a target no writer uses -------------------------------------------------
            // A full lowercase GUID and the record family's prefix, but a target none of the writers passes: a notes file beside
            // the record, a kept copy, a set-aside's first copy spelled "-1", a second one spelled with a leading zero. Each
            // stays as it was, and the question and the result both list it, round 3: as a name the app has no record of,
            // never as an interrupted write's or a set-aside (N-audit-1201-F-C45, Codex C's review of 5bf825a6).
            string oddReason = " (" + CatalogTickInstall.LeftText(CatalogLeftReason.Unrecognised, null) + ")";
            reset();
            var oddNames = new List<string>
            {
                "." + CatalogTickInstall.RecordFileName + ".notes." + Guid.NewGuid().ToString("N") + ".tmp",
                "." + CatalogTickInstall.RecordFileName + ".kept-1." + Guid.NewGuid().ToString("N") + ".tmp",
                "." + CatalogTickInstall.RecordFileName + ".damaged-1." + Guid.NewGuid().ToString("N") + ".tmp",
                "." + CatalogTickInstall.RecordFileName + ".damaged-02." + Guid.NewGuid().ToString("N") + ".tmp",
            };
            foreach (string name in oddNames) File.WriteAllText(Path.Combine(mainDir, name), "not the app's: " + name);
            string oddAsked = null;
            TickInstallOutcome odd = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, delegate (string q) { oddAsked = q; return true; }, null);
            string oddResult = CatalogTickInstall.ResultText("Tick pet", odd, library);
            var oddWrong = new List<string>();
            foreach (string name in oddNames)
            {
                string path = Path.Combine(mainDir, name), shown = EntryId + "\\" + name;
                if (!File.Exists(path) || File.ReadAllText(path) != "not the app's: " + name) oddWrong.Add(name + " not kept as it was");
                else if (oddAsked == null || oddAsked.IndexOf(shown + oddReason, StringComparison.Ordinal) < 0) oddWrong.Add(name + " not in the question as unrecognised");
                else if (!odd.Left.Exists(l => string.Equals(l.Path, shown, StringComparison.OrdinalIgnoreCase) && l.Reason == CatalogLeftReason.Unrecognised) ||
                         oddResult.IndexOf(shown + oddReason, StringComparison.Ordinal) < 0)
                    oddWrong.Add(name + " not in the result as unrecognised");
            }
            check("catalog install: F-C45 a temporary file's name for a target no writer uses, with a full GUID, is kept and listed in the question and the result (" +
                  (odd.Error ?? odd.Refusal ?? "finished") + (oddWrong.Count == 0 ? "" : "; " + string.Join("; ", oddWrong.ToArray())) + ")",
                  odd.Complete && oddWrong.Count == 0 && !File.Exists(mainFile));

            // ---- F-C45: a record-family file kept beside the record --------------------------------------------------------
            // A set-aside copy (never removed) keeps the entry's folder, so it keeps the record: a tombstone, whose card is
            // Uninstalled with Clear and Show what was kept, never a damaged card. Once the copy is gone, Clear finishes.
            reset();
            string asideCopy = recordFile + ".damaged";
            File.WriteAllText(asideCopy, "{ an earlier record");
            TickInstallOutcome kept = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            CatalogRecordRead keptRecord = CatalogTickInstall.ReadRecord(EntryId, library);
            CatalogUnfinished keptCard = cardOf(EntryId);
            List<CatalogLeft> keptShown = CatalogTickInstall.Kept(EntryId, library);
            string keptCards = cards();
            File.Delete(asideCopy);
            TickInstallOutcome cleared = click(cardOf(EntryId));
            check("catalog install: F-C45 a record-family file kept beside the record keeps it as a tombstone, with its card, and Clear finishes once it is gone (" +
                  keptCards + "; " + (cleared.Error ?? cleared.Refusal ?? (cleared.Tombstone ? "still a tombstone" : "cleared")) + ")",
                  kept.Complete && kept.Tombstone && !File.Exists(mainFile) && keptRecord.Status == CatalogRecordStatus.Valid && keptRecord.Record.IsTombstone &&
                  keptRecord.Record.Released.Exists(r => string.Equals(r, EntryId, StringComparison.OrdinalIgnoreCase)) &&
                  keptCard != null && keptCard.State == CatalogUnfinishedState.Tombstone &&
                  lists(keptShown, EntryId + "\\" + CatalogTickInstall.RecordFileName + ".damaged", CatalogLeftReason.SetAside) &&
                  lists(kept.Left, EntryId + "\\" + CatalogTickInstall.RecordFileName + ".damaged", CatalogLeftReason.SetAside) &&
                  CatalogTickInstall.ResultText("Tick pet", kept, library).IndexOf("The app keeps its record of this companion", StringComparison.Ordinal) >= 0 &&
                  cleared.Complete && !cleared.Tombstone && !Directory.Exists(mainDir) && cardOf(EntryId) == null);

            // ---- F-C45: a folder of nothing but the record family's temporary files ------------------------------------------
            // What a first record write killed before its rename leaves, or an uninstall before the fix left: no record, and
            // only those files. Its card says so and its removal takes them and the folder. WITNESS: one file of any other
            // kind beside them keeps the folder damaged, and nothing is removed.
            clear();
            Directory.CreateDirectory(mainDir);
            string leftRecord = Path.Combine(mainDir, "." + CatalogTickInstall.RecordFileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
            string leftIntent = Path.Combine(mainDir, "." + CatalogTickInstall.IntentFileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
            File.WriteAllText(leftRecord, "{ a first record write stopped");
            File.WriteAllText(leftIntent, "{ an intent write stopped");
            CatalogUnfinished leftCard = cardOf(EntryId);
            TickInstallOutcome leftRemoved = click(leftCard);
            bool leftGone = leftCard != null && leftCard.State == CatalogUnfinishedState.Leftovers && leftRemoved.Complete && !leftRemoved.Damaged &&
                !Directory.Exists(mainDir) && cardOf(EntryId) == null;
            Directory.CreateDirectory(mainDir);
            File.WriteAllText(leftRecord, "{ a first record write stopped");
            File.WriteAllText(Path.Combine(mainDir, "notes.txt"), "mine");
            CatalogUnfinished mixedCard = cardOf(EntryId);
            TickInstallOutcome mixedOut = click(mixedCard);
            bool mixedKept = mixedCard != null && mixedCard.State == CatalogUnfinishedState.Damaged && mixedOut.Damaged && mixedOut.Removed.Count == 0 &&
                File.Exists(leftRecord) && File.Exists(Path.Combine(mainDir, "notes.txt"));
            check("catalog install: F-C45 a folder of nothing but a stopped record write's temporary files has a card that removes them and the folder (" +
                  (leftCard == null ? "no card" : leftCard.State + " " + leftCard.Reason) + "; " + (leftRemoved.Error ?? leftRemoved.Refusal ?? (leftRemoved.Damaged ? "damaged" : "removed")) +
                  "; WITNESS " + (mixedCard == null ? "no card" : mixedCard.State.ToString()) + ")",
                  leftGone && mixedKept);
            clear();
        }

        /// <summary>
        /// Round 3 of audit slice 5's catalog half (Codex C's review of 5bf825a6, the lead's rulings R3-1 to R3-7): a card's
        /// token binds the card it displays, and a stale card is refused before any recovery (F-C36); the record proven
        /// absent carried into the removal of a folder of temporaries, an early stop listing them, a set-aside copy's
        /// spelling, the held folder the temporaries are read through, a temporary that could not be read, and one changed
        /// while the question was open (F-C45). Each leg starts from a known library.
        /// </summary>
        private static void AuditSlice5Round3(Action<string, bool> check, RuleFixture f, Func<CatalogTickVariant, TickInstallPlan> plan,
            Func<TickInstallPlan, Dictionary<string, byte[]>, CatalogSeams, TickInstallOutcome> run, Func<string, CatalogSeams> faultAt,
            Func<string, bool> yes, Action clear, Action reset)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string mainFile = Path.Combine(mainDir, "animations.xml");
            string helperFile = Path.Combine(library, HelperId, "animations.xml");
            string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            string intentFile = Path.Combine(mainDir, CatalogTickInstall.IntentFileName);
            Func<CatalogUnfinished> cardNow = delegate
            { return CatalogTickInstall.UnfinishedInstalls(library).Find(u => string.Equals(u.Id, EntryId, StringComparison.OrdinalIgnoreCase)); };
            Func<CatalogUnfinished, string> named = delegate (CatalogUnfinished card) { return card == null ? "no card" : card.State.ToString(); };
            Func<CatalogUnfinished, CatalogSeams, TickInstallOutcome> click = delegate (CatalogUnfinished card, CatalogSeams s)
            { return CatalogTickInstall.Cancel(EntryId, card == null ? null : card.Token, library, s); };
            Func<TickInstallOutcome, string> said = delegate (TickInstallOutcome o)
            { return o.Refusal ?? o.Error ?? (o.Damaged ? "damaged" : o.Complete ? "removed" : "not complete"); };
            // Every file under the library with its SHA-256, in order: what a leg that must change nothing compares.
            Func<string> files = delegate
            {
                var all = new List<string>();
                foreach (string path in Directory.GetFiles(library, "*", SearchOption.AllDirectories))
                    all.Add(path.Substring(library.Length + 1) + "=" + CompanionProvenance.HashFile(path));
                all.Sort(StringComparer.OrdinalIgnoreCase);
                return string.Join("; ", all.ToArray());
            };
            Func<string, string> temporary = delegate (string target) { return "." + target + "." + Guid.NewGuid().ToString("N") + ".tmp"; };
            string stale = CatalogTickInstall.StaleCardText(EntryId);

            // ---- F-C36: a destructive card whose entry now shows another card --------------------------------------------
            // (a) A folder of nothing but a record write's temporary file has the Remove them card; a note then lands beside
            // it, and the entry's card is Damaged, which only shows what stays. (b) A first install crashed right after the
            // record replace that followed its main file's write: every file it wrote is in the record, the replace's intent
            // and backup are still there and the main file is present, so its card is the unfinished install's; the main file
            // is then removed by hand, and the entry's card is Damaged. Each card shown first removes nothing and recovers
            // nothing (its intent and backup stay), and says the entry changed.
            clear();
            Directory.CreateDirectory(mainDir);
            File.WriteAllText(Path.Combine(mainDir, temporary(CatalogTickInstall.RecordFileName)), "{ a first record write stopped");
            CatalogUnfinished leftoversCard = cardNow();
            File.WriteAllText(Path.Combine(mainDir, "notes.txt"), "mine");
            string noteBefore = files();
            TickInstallOutcome noteClick = click(leftoversCard, null);
            CatalogUnfinished noteNow = cardNow();
            bool noteKept = leftoversCard != null && leftoversCard.State == CatalogUnfinishedState.Leftovers && noteNow != null &&
                noteNow.State == CatalogUnfinishedState.Damaged && noteClick.Refusal == stale && noteClick.Removed.Count == 0 && files() == noteBefore;
            clear();
            bool mainWritten = false;
            run(plan(f.Variant), f.Bytes, new CatalogSeams
            {
                Fault = delegate (string step)
                {
                    if (step == "record:after-write:" + EntryId) mainWritten = true;
                    else if (mainWritten && step == "replace:after:" + CatalogTickInstall.RecordFileName) throw new IOException("injected crash after the record's replace");
                },
            });
            CatalogUnfinished pendingCard = cardNow();
            bool replaceLeft = File.Exists(intentFile) && Directory.GetFiles(mainDir, ".*.replaced").Length == 1 && File.Exists(mainFile) && File.Exists(helperFile);
            if (File.Exists(mainFile)) File.Delete(mainFile);
            string mainGoneBefore = files();
            TickInstallOutcome mainGoneClick = click(pendingCard, null);
            CatalogUnfinished mainGoneNow = cardNow();
            bool mainGoneKept = pendingCard != null && pendingCard.State == CatalogUnfinishedState.Pending && replaceLeft && mainGoneNow != null &&
                mainGoneNow.State == CatalogUnfinishedState.Damaged && mainGoneClick.Refusal == stale && mainGoneClick.Removed.Count == 0 && files() == mainGoneBefore;
            check("catalog install: F-C36 a destructive card whose entry now shows another card removes nothing and recovers nothing (" +
                  named(leftoversCard) + " to " + named(noteNow) + ": " + said(noteClick) + " | " + named(pendingCard) + (replaceLeft ? "" : " without its replace") +
                  " to " + named(mainGoneNow) + ": " + said(mainGoneClick) + ")",
                  noteKept && mainGoneKept);

            // ---- F-C36: a stale card is refused before any recovery ---------------------------------------------------------
            // The card of a first install stopped at its commit; a retry then crashes right after its first record replace,
            // leaving that replace's intent and backup. The old card is refused before anything is settled: the intent and the
            // backup stay, and every file is as it was.
            clear();
            run(plan(f.Variant), f.Bytes, faultAt("commit"));
            CatalogUnfinished committedCard = cardNow();
            run(plan(f.Variant), f.Bytes, faultAt("replace:after:" + CatalogTickInstall.RecordFileName));
            bool retryLeft = File.Exists(intentFile) && Directory.GetFiles(mainDir, ".*.replaced").Length == 1;
            string retryBefore = files();
            TickInstallOutcome retryClick = click(committedCard, null);
            check("catalog install: F-C36 a stale card is refused before any recovery: an unsettled record replace keeps its intent and backup (" +
                  named(committedCard) + "; " + (retryLeft ? "intent and backup left" : "no replace left") + "; " + said(retryClick) + ")",
                  committedCard != null && retryLeft && retryClick.Refusal == stale && retryClick.Removed.Count == 0 && files() == retryBefore);

            // ---- F-C45: a record restored after the temporaries were surveyed ---------------------------------------------
            // A folder of nothing but record writes' temporary files, removed through its card. Between the survey that proved
            // the record absent and the removal, another program (a sync, a restore) puts a valid record back. The removal
            // stops: the record keeps its exact bytes, no temporary is touched, and each is listed as not reached.
            reset();
            byte[] restored = File.ReadAllBytes(recordFile);
            clear();
            Directory.CreateDirectory(mainDir);
            var restoreTemps = new List<string> { temporary(CatalogTickInstall.RecordFileName), temporary(CatalogTickInstall.IntentFileName) };
            foreach (string name in restoreTemps) File.WriteAllText(Path.Combine(mainDir, name), "{ a record write stopped: " + name);
            CatalogUnfinished restoreCard = cardNow();
            TickInstallOutcome restoreOut = click(restoreCard, new CatalogSeams
            {
                Fault = delegate (string step) { if (step == "leftovers:surveyed:" + EntryId) File.WriteAllBytes(recordFile, restored); },
            });
            var restoreWrong = new List<string>();
            if (!File.Exists(recordFile) || CompanionProvenance.HashFile(recordFile) != CompanionProvenance.HashBytes(restored))
                restoreWrong.Add("the restored record is not as it was put back");
            foreach (string name in restoreTemps)
            {
                string path = Path.Combine(mainDir, name);
                if (!File.Exists(path) || File.ReadAllText(path) != "{ a record write stopped: " + name) restoreWrong.Add(name + " was touched");
                else if (!restoreOut.Left.Exists(l => string.Equals(l.Path, EntryId + "\\" + name, StringComparison.OrdinalIgnoreCase) && l.Reason == CatalogLeftReason.NotYetRemoved))
                    restoreWrong.Add(name + " is not listed as not reached");
            }
            string restoreText = CatalogTickInstall.CancelText(EntryId, restoreOut, library);
            // Each temporary's own line in the rendered text, its name with that reason (round 4, Codex C's evidence review
            // of da4236e3: the shared reason alone was checked).
            foreach (string name in restoreTemps)
                if (restoreText.IndexOf(EntryId + "\\" + name + " (" + CatalogTickInstall.LeftText(CatalogLeftReason.NotYetRemoved, null) + ")", StringComparison.Ordinal) < 0)
                    restoreWrong.Add(name + " is not in the text as not reached");
            check("catalog install: F-C45 a record restored after the temporaries were surveyed stops their removal: the record keeps its bytes, no temporary is touched, and each is listed as not reached (" +
                  named(restoreCard) + "; " + said(restoreOut) + (restoreWrong.Count == 0 ? "" : "; " + string.Join("; ", restoreWrong.ToArray())) + ")",
                  restoreCard != null && restoreCard.State == CatalogUnfinishedState.Leftovers && !restoreOut.Complete && restoreOut.Error != null &&
                  restoreOut.Removed.Count == 0 && restoreWrong.Count == 0);

            // ---- F-C45: a set-aside copy's temporary in the spelling its directory entry has ----------------------------------
            // bl/c's record spelled "Catalog.Pack.json" is set aside under that spelling (PlanCore copies the directory entry's
            // name): every temporary file the writers make doing it is the app's own, and a folder holding only its copy's
            // temporary is cleared by its card. The suffix, the number and the GUID stay exact, and the record's own copy keeps
            // its constant's spelling: a near miss of each is not the app's. A conflict marker in any case is.
            clear();
            Directory.CreateDirectory(mainDir);
            File.WriteAllText(Path.Combine(mainDir, "Catalog.Pack.json"), "{ a schema-2 record }");
            var made = new List<string>();
            Func<string, string, string> priorTempSeam = CatalogFiles.TempPathSeam;
            CatalogFiles.TempPathSeam = delegate (string folder, string name) { made.Add(name); return Path.Combine(folder, name); };
            TickInstallPlan mixed = plan(f.Variant);
            var mixedOut = new TickInstallOutcome();
            try { CatalogTickInstall.Ask(ref mixed, delegate { return plan(f.Variant); }, library, "Tick pet", yes, mixedOut); }
            finally { CatalogFiles.TempPathSeam = priorTempSeam; }
            string copyTemporary = made.Find(n => n.StartsWith(".Catalog.Pack.json.damaged.", StringComparison.Ordinal));
            List<string> unrecognised = made.FindAll(n => !CatalogTickInstall.IsRecordTemporary(n));
            // A fixed GUID with lowercase hex letters, so its upper-case near miss differs from it (round 4, Codex C's evidence
            // review of da4236e3: a random one of digits only would make that control pass for the wrong reason).
            const string guid = "0123456789abcdef0123456789abcdef";
            var nearMisses = new List<string>
            {
                ".Catalog.Install.json.damaged." + guid + ".tmp", ".Catalog.Pack.json.DAMAGED." + guid + ".tmp", ".Catalog.Pack.json.damaged-02." + guid + ".tmp",
                ".Catalog.Pack.json.damaged-1." + guid + ".tmp", ".Catalog.Pack.json.damaged." + guid.ToUpperInvariant() + ".tmp", ".Catalog.Pack.json.notes." + guid + ".tmp",
            };
            List<string> passed = nearMisses.FindAll(CatalogTickInstall.IsRecordTemporary);
            bool anyCaseMarker = CatalogTickInstall.IsRecordTemporary("." + CatalogTickInstall.SetAsideName("CATALOG.INSTALL.JSON.CONFLICT", 3) + "." + guid + ".tmp");
            bool copyCleared = false;
            if (copyTemporary != null)
            {
                clear();
                Directory.CreateDirectory(mainDir);
                File.WriteAllText(Path.Combine(mainDir, copyTemporary), "{ a set-aside copy stopped");
                CatalogUnfinished copyCard = cardNow();
                TickInstallOutcome copyOut = click(copyCard, null);
                copyCleared = copyCard != null && copyCard.State == CatalogUnfinishedState.Leftovers && copyOut.Complete && !Directory.Exists(mainDir);
            }
            check("catalog install: F-C45 a set-aside copy's temporary in the spelling its directory entry has is the app's own, and the suffix, number and GUID stay exact (" +
                  (mixedOut.SetAsideAs ?? "not set aside") + "; made " + string.Join(", ", made.ToArray()) +
                  (unrecognised.Count == 0 ? "" : "; not recognised " + string.Join(", ", unrecognised.ToArray())) +
                  (passed.Count == 0 ? "" : "; near misses passed " + string.Join(", ", passed.ToArray())) + ")",
                  mixedOut.SetAsideAs != null && copyTemporary != null && unrecognised.Count == 0 && passed.Count == 0 && anyCaseMarker && copyCleared);

            // ---- F-C45: the temporaries' surveys read each one through the held entry folder ------------------------------------
            // While a survey reads a temporary file, the entry's folder is held, so another program cannot move it away and put
            // something else at its path. Tried from both surveys: the card's (a folder of nothing but temporaries) and an
            // uninstall's (a temporary beside the record, at its question and again after it).
            var moves = new List<string>();
            Action<string> tryMove = delegate (string id)
            {
                string from = Path.Combine(library, id), to = Path.Combine(library, id + "-moved");
                try { Directory.Move(from, to); moves.Add(id + " moved"); Directory.Move(to, from); }
                catch (IOException) { moves.Add(id + " held"); }
                catch (UnauthorizedAccessException) { moves.Add(id + " held"); }
            };
            clear();
            Directory.CreateDirectory(mainDir);
            File.WriteAllText(Path.Combine(mainDir, temporary(CatalogTickInstall.RecordFileName)), "{ a first record write stopped");
            CatalogUnfinished heldCard;
            CatalogTickInstall.TemporaryHeldSeam = tryMove;
            try { heldCard = cardNow(); }
            finally { CatalogTickInstall.TemporaryHeldSeam = null; }
            int cardSurveys = moves.Count;
            reset();
            File.WriteAllText(Path.Combine(mainDir, temporary(CatalogTickInstall.RecordFileName)), "{ a record write stopped");
            TickInstallOutcome heldOut;
            CatalogTickInstall.TemporaryHeldSeam = tryMove;
            try { heldOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null); }
            finally { CatalogTickInstall.TemporaryHeldSeam = null; }
            check("catalog install: F-C45 the temporaries' surveys read each one through the held entry folder, which cannot be moved meanwhile (" +
                  string.Join(", ", moves.ToArray()) + "; " + named(heldCard) + "; " + said(heldOut) + ")",
                  cardSurveys > 0 && moves.Count > cardSurveys && moves.TrueForAll(m => m == EntryId + " held") &&
                  heldCard != null && heldCard.State == CatalogUnfinishedState.Leftovers && heldOut.Complete && !Directory.Exists(mainDir));

            // ---- F-C45: a genuine temporary that could not be read ---------------------------------------------------------------
            // Held by another program through the uninstall: listed as in use, in the question and the result, never as an
            // interrupted write's leftover, and it stays.
            reset();
            string busyTemp = Path.Combine(mainDir, temporary(CatalogTickInstall.RecordFileName));
            File.WriteAllText(busyTemp, "{ a record write stopped");
            string busyShown = EntryId + "\\" + Path.GetFileName(busyTemp) + " (" + CatalogTickInstall.LeftText(CatalogLeftReason.InUse, null) + ")";
            string busyAsked = null;
            TickInstallOutcome busyOut;
            using (new FileStream(busyTemp, FileMode.Open, FileAccess.Read, FileShare.None))
                busyOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, delegate (string q) { busyAsked = q; return true; }, null);
            string busyResult = CatalogTickInstall.ResultText("Tick pet", busyOut, library);
            check("catalog install: F-C45 a genuine temporary that could not be read is listed as it was observed, in use, in the question and the result, and stays (" +
                  said(busyOut) + "; " + CatalogTickInstall.LeftList(busyOut.Left).Replace("\n", " ") + ")",
                  busyOut.Complete && File.Exists(busyTemp) && busyAsked != null && busyAsked.IndexOf(busyShown, StringComparison.Ordinal) >= 0 &&
                  busyResult.IndexOf(busyShown, StringComparison.Ordinal) >= 0 &&
                  busyOut.Left.Exists(l => l.Reason == CatalogLeftReason.InUse && string.Equals(l.Path, EntryId + "\\" + Path.GetFileName(busyTemp), StringComparison.OrdinalIgnoreCase)));

            // ---- F-C45: a temporary changed while the uninstall's question was open -----------------------------------------------
            // The question was about two temporaries as they were; the second (in the order they are removed) changes while it
            // is open. Nothing is removed: not the changed one, and not the first, which the question showed as going.
            reset();
            string firstTemp = Path.Combine(mainDir, "." + CatalogTickInstall.RecordFileName + "." + new string('0', 32) + ".tmp");
            string secondTemp = Path.Combine(mainDir, "." + CatalogTickInstall.IntentFileName + "." + new string('f', 32) + ".tmp");
            File.WriteAllText(firstTemp, "{ a record write stopped");
            File.WriteAllText(secondTemp, "{ an intent write stopped");
            TickInstallOutcome changedOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library,
                delegate (string q) { File.WriteAllText(secondTemp, "{ changed while the question was open"); return true; }, null);
            check("catalog install: F-C45 a temporary changed while the uninstall's question was open removes nothing, the other temporary included (" +
                  said(changedOut) + ")",
                  !changedOut.Complete && changedOut.Removed.Count == 0 && changedOut.Error != null &&
                  changedOut.Error.IndexOf("changed while you were deciding", StringComparison.Ordinal) >= 0 &&
                  File.Exists(firstTemp) && File.ReadAllText(firstTemp) == "{ a record write stopped" && File.Exists(mainFile) && File.Exists(helperFile) &&
                  // The changed one keeps the bytes it was changed to (Codex C's review of da4236e3, round 4).
                  File.Exists(secondTemp) && File.ReadAllText(secondTemp) == "{ changed while the question was open");
            clear();
        }

        /// <summary>
        /// Round 4 of audit slice 5's catalog half (Codex C's review of da4236e3, the lead's rulings 1 to 3): Show what stays
        /// tells the truth about a proven file while its record is in conflict (F-C36); one writer grammar for the card, its
        /// reason, the detail and KindOf, a conflict marker in mixed case included; and the latest observation in what an
        /// operation reports: a temporary gone since the listing, a member folder another program holds, a record that
        /// appeared while a folder of temporaries was cleared (F-C45). Each leg starts from a known library.
        /// </summary>
        private static void AuditSlice5Round4(Action<string, bool> check, RuleFixture f, Func<CatalogTickVariant, TickInstallPlan> plan,
            Func<TickInstallPlan, Dictionary<string, byte[]>, CatalogSeams, TickInstallOutcome> run, Func<string, bool> yes, Action clear, Action reset)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string mainFile = Path.Combine(mainDir, "animations.xml");
            string helperFile = Path.Combine(library, HelperId, "animations.xml");
            string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            Func<CatalogUnfinished> cardNow = delegate
            { return CatalogTickInstall.UnfinishedInstalls(library).Find(u => string.Equals(u.Id, EntryId, StringComparison.OrdinalIgnoreCase)); };
            Func<List<CatalogLeft>, string> said = delegate (List<CatalogLeft> left) { return CatalogTickInstall.LeftList(left).Replace("\n", " "); };
            Func<List<CatalogLeft>, string, CatalogLeftReason, bool> lists = delegate (List<CatalogLeft> left, string path, CatalogLeftReason reason)
            { return left.Exists(l => string.Equals(l.Path, path, StringComparison.OrdinalIgnoreCase) && l.Reason == reason); };
            Func<string> files = delegate
            {
                var all = new List<string>();
                foreach (string path in Directory.GetFiles(library, "*", SearchOption.AllDirectories))
                    all.Add(path.Substring(library.Length + 1) + "=" + CompanionProvenance.HashFile(path));
                all.Sort(StringComparer.OrdinalIgnoreCase);
                return string.Join("; ", all.ToArray());
            };
            Func<string, string> temporary = delegate (string target) { return "." + target + "." + Guid.NewGuid().ToString("N") + ".tmp"; };

            // ---- F-C36: Show what stays while a record is in conflict -------------------------------------------------------
            // A first install crashed right after the record replace that followed its main file's write, then its main file
            // removed by hand: the record reads whole, its replace is unresolved, and the card is Damaged. The list says the
            // helper the record's row proves is the app's, kept while the record is in conflict, and only while it holds the
            // row's bytes: changed, it is said to be changed. Showing changes nothing.
            clear();
            bool mainWrote = false;
            run(plan(f.Variant), f.Bytes, new CatalogSeams
            {
                Fault = delegate (string step)
                {
                    if (step == "record:after-write:" + EntryId) mainWrote = true;
                    else if (mainWrote && step == "replace:after:" + CatalogTickInstall.RecordFileName) throw new IOException("injected crash after the record's replace");
                },
            });
            if (File.Exists(mainFile)) File.Delete(mainFile);
            CatalogUnfinished conflictCard = cardNow();
            string showBefore = files();
            List<CatalogLeft> provenStays = CatalogTickInstall.Staying(EntryId, library);
            bool showChangedNothing = files() == showBefore;
            File.WriteAllBytes(helperFile, f.Edited);
            List<CatalogLeft> changedStays = CatalogTickInstall.Staying(EntryId, library);
            string helperShown = HelperId + "\\animations.xml";
            check("catalog install: F-C36 Show what stays calls a proven file the app's while its record is in conflict, only while it holds the row's bytes (" +
                  (conflictCard == null ? "no card" : conflictCard.State + " " + conflictCard.Reason) + "; as written: " + said(provenStays) + "; changed: " + said(changedStays) + ")",
                  conflictCard != null && conflictCard.State == CatalogUnfinishedState.Damaged && conflictCard.Reason == ExpectedConflictProblem &&
                  showChangedNothing && lists(provenStays, helperShown, CatalogLeftReason.ProvenInConflict) &&
                  lists(changedStays, helperShown, CatalogLeftReason.Changed) && !lists(changedStays, helperShown, CatalogLeftReason.ProvenInConflict) &&
                  !provenStays.Exists(l => l.Reason == CatalogLeftReason.CannotShow));

            // ---- F-C45: one writer grammar for the card, its reason, the detail and KindOf ----------------------------------
            // Each name alone in a folder with no record: the card, its reason, KindOf's reason, Show what stays and a
            // Damaged uninstall's list all say the same of it. Only the exact names the writers make, with their numbers as
            // they write them, are the app's; anything else of the family has no known origin and stays as it is.
            Func<string, string> holds = delegate (string name) { return "its folder holds " + name + " and no record"; };
            var grammar = new List<Tuple<string, CatalogUnfinishedState, CatalogLeftReason, string>>
            {
                Tuple.Create("catalog.install.json.damaged-notes", CatalogUnfinishedState.Damaged, CatalogLeftReason.Unrecognised, (string)null),
                Tuple.Create("catalog.pack.json.notes", CatalogUnfinishedState.Damaged, CatalogLeftReason.Unrecognised, (string)null),
                Tuple.Create("catalog.install.json.conflict-2", CatalogUnfinishedState.Damaged, CatalogLeftReason.PartialWrite, (string)null),
                Tuple.Create("catalog.install.json.conflict-02", CatalogUnfinishedState.Damaged, CatalogLeftReason.Unrecognised, (string)null),
                Tuple.Create("catalog.install.json.conflict-1", CatalogUnfinishedState.Damaged, CatalogLeftReason.Unrecognised, (string)null),
                Tuple.Create("catalog.install.json.kept-xyz.kept-0", CatalogUnfinishedState.Damaged, CatalogLeftReason.Unrecognised, (string)null),
                Tuple.Create("catalog.install.json.kept-0", CatalogUnfinishedState.Damaged, CatalogLeftReason.Unrecognised, (string)null),
                // Controls: the writers' own names.
                Tuple.Create("catalog.install.json.damaged-2", CatalogUnfinishedState.SetAside, CatalogLeftReason.SetAside, (string)null),
                Tuple.Create("catalog.install.json.kept-2", CatalogUnfinishedState.Damaged, CatalogLeftReason.PartialWrite, (string)null),
                Tuple.Create(CatalogTickInstall.UnreleasedRecordFileName, CatalogUnfinishedState.Damaged, CatalogLeftReason.StandInWithoutRecord, ExpectedUnreleasedProblem),
            };
            var grammarWrong = new List<string>();
            foreach (Tuple<string, CatalogUnfinishedState, CatalogLeftReason, string> g in grammar)
            {
                clear();
                Directory.CreateDirectory(mainDir);
                string path = Path.Combine(mainDir, g.Item1), shown = EntryId + "\\" + g.Item1;
                File.WriteAllText(path, "not the app's: " + g.Item1);
                string reason = g.Item4 ?? holds(g.Item1);
                CatalogUnfinished card = cardNow();
                CatalogEntryKind kind = CatalogTickInstall.KindOf(EntryId, library);
                List<CatalogLeft> stays = CatalogTickInstall.Staying(EntryId, library);
                TickInstallOutcome u = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                Func<List<CatalogLeft>, bool> right = delegate (List<CatalogLeft> left)
                {
                    return left.Count == 1 && string.Equals(left[0].Path, shown, StringComparison.OrdinalIgnoreCase) && left[0].Reason == g.Item3 &&
                        (g.Item3 != CatalogLeftReason.StandInWithoutRecord || left[0].Detail == g.Item1);
                };
                bool kept = File.Exists(path) && File.ReadAllText(path) == "not the app's: " + g.Item1;
                if (card == null || card.State != g.Item2 || card.Reason != reason || kind.Kind != CatalogKind.Damaged || kind.Reason != reason ||
                    !right(stays) || !u.Damaged || !right(u.Left) || !kept)
                    grammarWrong.Add(g.Item1 + ": card " + (card == null ? "none" : card.State + " (" + card.Reason + ")") + ", KindOf " + kind.Kind + " (" + kind.Reason +
                        "), shown " + said(stays) + ", uninstall " + (u.Damaged ? "damaged" : "not damaged") + " " + said(u.Left) + (kept ? "" : ", not kept"));
            }
            check("catalog install: F-C45 one writer grammar for the card, its reason, the detail and KindOf: only the names the writers make are the app's (" +
                  (grammarWrong.Count == 0 ? "all " + grammar.Count : string.Join(" | ", grammarWrong.ToArray())) + ")",
                  grammarWrong.Count == 0);

            // ---- F-C45: a conflict marker spelled in mixed case ----------------------------------------------------------------
            // The app reads the marker by its path, so the file system finds it in any spelling. It is the conflict on the
            // card, in KindOf, in a plan and its set-aside question, and in what stays, never an unreleased build's record.
            clear();
            Directory.CreateDirectory(mainDir);
            const string mixedMarker = "Catalog.Install.JSON.Conflict";
            File.WriteAllText(Path.Combine(mainDir, mixedMarker), "{ an intent another program renamed }");
            CatalogUnfinished markerCard = cardNow();
            CatalogEntryKind markerKind = CatalogTickInstall.KindOf(EntryId, library);
            TickInstallPlan markerPlan = plan(f.Variant);
            string markerQuestion = markerPlan.RecordProblem == null ? "" : CatalogTickInstall.SetAsideQuestion(markerPlan, "Tick pet");
            List<CatalogLeft> markerStays = CatalogTickInstall.Staying(EntryId, library);
            check("catalog install: F-C45 a conflict marker spelled in mixed case is the conflict on its card, in KindOf, in a plan and its question, and in what stays (" +
                  (markerCard == null ? "no card" : markerCard.State + " " + markerCard.Reason) + "; KindOf " + markerKind.Reason + "; plan " + (markerPlan.RecordProblem ?? "no problem") +
                  " setting aside " + (markerPlan.SetAsideFile ?? "nothing") + "; shown " + said(markerStays) + ")",
                  markerCard != null && markerCard.State == CatalogUnfinishedState.Damaged && markerCard.Reason == ExpectedConflictProblem &&
                  markerKind.Kind == CatalogKind.Damaged && markerKind.Reason == ExpectedConflictProblem &&
                  markerPlan.RecordProblem == ExpectedConflictProblem && markerPlan.SetAsideFile == mixedMarker &&
                  markerQuestion.IndexOf("It found a readable file at " + mixedMarker + " instead.", StringComparison.Ordinal) >= 0 &&
                  markerQuestion.IndexOf(mixedMarker + ".damaged", StringComparison.Ordinal) >= 0 &&
                  markerStays.Count == 1 && markerStays[0].Reason == CatalogLeftReason.StandInWithoutRecord && markerStays[0].Detail == mixedMarker &&
                  File.Exists(Path.Combine(mainDir, mixedMarker)));

            TickInstallOutcome markerUninstall = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            check("catalog-followups: uninstall names the observed stand-in with no install record",
                markerUninstall.RecordAbsent && markerUninstall.Removed.Count == 0 && File.Exists(Path.Combine(mainDir, mixedMarker)) &&
                CatalogTickInstall.StatusText("Tick pet", markerUninstall) ==
                    "“Tick pet” was not uninstalled: the app found no record of what it installed for it (its folder holds a file at the name " +
                    mixedMarker + "). Nothing was removed.");
            check("catalog-followups: Show what stays names the readable file at the marker name",
                CatalogTickInstall.LeftList(markerStays) == "- " + EntryId + "\\" + mixedMarker +
                    " (a file at the conflict marker's name; the app has no record of who wrote it)\n");

            // ---- F-C45: a temporary gone since the listing --------------------------------------------------------------------
            // Two temporaries beside the record; while the uninstall's survey holds the folder to read the first, another
            // program deletes one. The held look proves it gone: it is in neither the question nor the result nor what stays,
            // and the uninstall finishes.
            reset();
            string goneTemp = Path.Combine(mainDir, temporary(CatalogTickInstall.RecordFileName));
            string otherTemp = Path.Combine(mainDir, temporary(CatalogTickInstall.IntentFileName));
            File.WriteAllText(goneTemp, "{ a record write stopped");
            File.WriteAllText(otherTemp, "{ an intent write stopped");
            string goneName = Path.GetFileName(goneTemp);
            bool goneDeleted = false;
            string goneAsked = null;
            TickInstallOutcome goneOut;
            CatalogTickInstall.TemporaryHeldSeam = delegate (string id)
            {
                if (goneDeleted) return;
                goneDeleted = true;
                File.Delete(goneTemp);
            };
            try { goneOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, delegate (string q) { goneAsked = q; return true; }, null); }
            finally { CatalogTickInstall.TemporaryHeldSeam = null; }
            string goneResult = CatalogTickInstall.ResultText("Tick pet", goneOut, library);
            check("catalog install: F-C45 a temporary the held look proved gone since the listing is listed nowhere, and the uninstall finishes (" +
                  (goneOut.Error ?? goneOut.Refusal ?? "finished") + "; left: " + said(goneOut.Left) + ")",
                  goneDeleted && goneOut.Complete && !File.Exists(otherTemp) && !Directory.Exists(mainDir) && goneAsked != null &&
                  goneAsked.IndexOf(goneName, StringComparison.OrdinalIgnoreCase) < 0 && goneResult.IndexOf(goneName, StringComparison.OrdinalIgnoreCase) < 0 &&
                  !goneOut.Left.Exists(l => l.Path.IndexOf(goneName, StringComparison.OrdinalIgnoreCase) >= 0));

            // ---- F-C45: a member folder another program holds, reported in use -----------------------------------------------
            // Codex B's pack (two helpers). The first helper's file is held for reads, so the uninstall stops at it; at that
            // step another program opens the second helper's folder and shares it with no one. The stop reports that
            // member's file as in use, as a held look reports it, never as one that could not be read.
            clear();
            CatalogTickInstall.Execute(CatalogTickInstall.PlanInstall(f.Pet, f.TwoHelpers, library, f.Bundled, true), f.TwoHelperBytes,
                CatalogConsent.None, library, f.Bundled, null);
            string helperCDir = Path.Combine(library, "dp-tickpet-helper-c");
            Microsoft.Win32.SafeHandles.SafeFileHandle helperCHeld = null;
            var holding = new CatalogSeams
            {
                BeforeAct = delegate (string action, string file)
                {
                    if (action != "remove" || file != HelperId + "/animations.xml" || helperCHeld != null) return;
                    helperCHeld = HoldFolderUnshared(helperCDir);
                },
            };
            TickInstallOutcome heldStop;
            try
            {
                using (new FileStream(helperFile, FileMode.Open, FileAccess.Read, FileShare.Read))
                    heldStop = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, holding);
            }
            finally { if (helperCHeld != null) helperCHeld.Dispose(); }
            check("catalog install: F-C45 a stop reports a member folder another program holds as in use, not as unreadable (" + said(heldStop.Left) + ")",
                  helperCHeld != null && !heldStop.Complete && lists(heldStop.Left, "dp-tickpet-helper-c\\animations.xml", CatalogLeftReason.InUse) &&
                  lists(heldStop.Left, EntryId + "\\animations.xml", CatalogLeftReason.NotYetRemoved));

            // ---- F-C45: a record that appears while a folder of temporaries is cleared ----------------------------------------
            // A folder of nothing but record writes' temporaries, cleared through its card. After they are removed, another
            // program (a sync, a restore) puts a record there. The app leaves it, reports it as it is, and the clear is not
            // complete: the folder was never emptied.
            reset();
            byte[] appeared = File.ReadAllBytes(recordFile);
            clear();
            Directory.CreateDirectory(mainDir);
            var appearTemps = new List<string> { temporary(CatalogTickInstall.RecordFileName), temporary(CatalogTickInstall.IntentFileName) };
            foreach (string name in appearTemps) File.WriteAllText(Path.Combine(mainDir, name), "{ a record write stopped: " + name);
            CatalogUnfinished appearCard = cardNow();
            TickInstallOutcome appearOut = CatalogTickInstall.Cancel(EntryId, appearCard == null ? null : appearCard.Token, library, new CatalogSeams
            {
                Fault = delegate (string step) { if (step == "temporaries:removed:" + EntryId) File.WriteAllBytes(recordFile, appeared); },
            });
            string appearText = CatalogTickInstall.CancelText(EntryId, appearOut, library);
            string appearShown = EntryId + "\\" + CatalogTickInstall.RecordFileName + " (" + CatalogTickInstall.LeftText(CatalogLeftReason.Unrecognised, null) + ")";
            check("catalog install: F-C45 a record that appears while a folder of temporaries is cleared is reported as there, and the clear is not complete (" +
                  (appearCard == null ? "no card" : appearCard.State.ToString()) + "; " + (appearOut.Error ?? appearOut.Refusal ?? (appearOut.Complete ? "complete" : "not complete")) +
                  "; left: " + said(appearOut.Left) + ")",
                  appearCard != null && appearCard.State == CatalogUnfinishedState.Leftovers && !appearOut.Complete &&
                  appearOut.Error == CatalogTickInstall.RecordAppearedText(EntryId) &&
                  lists(appearOut.Left, EntryId + "\\" + CatalogTickInstall.RecordFileName, CatalogLeftReason.Unrecognised) &&
                  File.Exists(recordFile) && CompanionProvenance.HashFile(recordFile) == CompanionProvenance.HashBytes(appeared) &&
                  appearTemps.TrueForAll(n => !File.Exists(Path.Combine(mainDir, n))) &&
                  appearText.IndexOf("Nothing more was removed: " + CatalogTickInstall.RecordAppearedText(EntryId) + ".", StringComparison.Ordinal) == 0 &&
                  appearText.IndexOf(appearShown, StringComparison.Ordinal) >= 0);

            // ---- F-C36: an uninstall or cancel of a record in conflict says what that record proves ---------------------------
            // A finished install, then the conflict marker beside its record: the uninstall removes nothing, as before, but
            // the record reads whole, so its list is Show what stays' list (the main file and the helper the rows prove are
            // the app's, kept while the record is in conflict) and its text never says the app cannot tell which files it
            // wrote or that other folders cannot be identified. The same for a cancel of an install stopped at its commit
            // with the marker beside its record (a Pending card: the main file is there). Nothing changes on disk.
            reset();
            string conflictMarker = Path.Combine(mainDir, CatalogTickInstall.ConflictFileName);
            File.WriteAllText(conflictMarker, "{ conflict }");
            string inConflictBefore = files();
            TickInstallOutcome inConflict = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            bool inConflictSame = files() == inConflictBefore;
            List<CatalogLeft> inConflictStays = CatalogTickInstall.Staying(EntryId, library);
            string inConflictText = CatalogTickInstall.ResultText("Tick pet", inConflict, library);
            string inConflictStatus = CatalogTickInstall.StatusText("Tick pet", inConflict);
            clear();
            run(plan(f.Variant), f.Bytes, new CatalogSeams { Fault = delegate (string step) { if (step == "commit") throw new IOException("injected crash at commit"); } });
            File.WriteAllText(conflictMarker, "{ conflict }");
            CatalogUnfinished pendingCard = cardNow();
            string pendingBefore = files();
            TickInstallOutcome pendingCancel = CatalogTickInstall.Cancel(EntryId, pendingCard == null ? null : pendingCard.Token, library, null);
            bool pendingSame = files() == pendingBefore;
            List<CatalogLeft> pendingStays = CatalogTickInstall.Staying(EntryId, library);
            string pendingText = CatalogTickInstall.CancelText(EntryId, pendingCancel, library);
            Func<string, bool> untrue = delegate (string text)
            {
                // The record reads whole. Neither the heading nor the list should call it damaged.
                return text.IndexOf("cannot be identified", StringComparison.Ordinal) >= 0 || text.IndexOf("cannot tell which", StringComparison.Ordinal) >= 0 ||
                    text.IndexOf("its record is damaged (", StringComparison.Ordinal) >= 0;
            };
            string mainShown = EntryId + "\\animations.xml", helperProven = HelperId + "\\animations.xml";
            string provenLine = helperProven + " (" + CatalogTickInstall.LeftText(CatalogLeftReason.ProvenInConflict, null) + ")";
            check("catalog install: F-C36 an uninstall or cancel of a record in conflict lists what that record proves, and never says its files or folders cannot be identified (" +
                  "uninstall: " + inConflictStatus + " left " + said(inConflict.Left) + "; card " + (pendingCard == null ? "none" : pendingCard.State.ToString()) +
                  "; cancel: " + (pendingCancel.Damaged ? "damaged" : pendingCancel.Error ?? pendingCancel.Refusal ?? "not damaged") + " left " + said(pendingCancel.Left) + ")",
                  inConflict.Damaged && inConflict.RecordInConflict && inConflict.Removed.Count == 0 && inConflictSame &&
                  said(inConflict.Left) == said(inConflictStays) && lists(inConflict.Left, mainShown, CatalogLeftReason.ProvenInConflict) &&
                  lists(inConflict.Left, helperProven, CatalogLeftReason.ProvenInConflict) && !inConflict.Left.Exists(l => l.Reason == CatalogLeftReason.CannotShow) &&
                  !untrue(inConflictText) && inConflictText.IndexOf("The record still shows which files the app wrote", StringComparison.Ordinal) >= 0 &&
                  inConflictText.IndexOf(provenLine, StringComparison.Ordinal) >= 0 &&
                  !untrue(inConflictStatus) && inConflictStatus.IndexOf("its record reads whole", StringComparison.Ordinal) >= 0 &&
                  pendingCard != null && pendingCard.State == CatalogUnfinishedState.Pending &&
                  pendingCancel.Damaged && pendingCancel.RecordInConflict && pendingCancel.Removed.Count == 0 && pendingSame &&
                  said(pendingCancel.Left) == said(pendingStays) && lists(pendingCancel.Left, helperProven, CatalogLeftReason.ProvenInConflict) &&
                  !pendingCancel.Left.Exists(l => l.Reason == CatalogLeftReason.CannotShow) &&
                  !untrue(pendingText) && pendingText.IndexOf("The record still shows which files the app wrote", StringComparison.Ordinal) >= 0 &&
                  pendingText.IndexOf(provenLine, StringComparison.Ordinal) >= 0);

            // ---- F-C45: one wording for a record in conflict -------------------------------------------------------------------
            // A finished install with the conflict marker beside its record and its main file gone: the card, KindOf, a plan,
            // an uninstall's reason and the record's line in Show what stays all give the conflict the card's one wording.
            // Round 5 (Codex D's review of c0e7552f): and the plan's set-aside question, as the user reads it, says the record
            // reads whole and still shows which files the app wrote, never that the app cannot tell, and says what consenting
            // changes: the copy kept as .damaged, a fresh record that shows none of the old one's files, nothing removed.
            reset();
            File.WriteAllText(conflictMarker, "{ conflict }");
            File.Delete(mainFile);
            CatalogUnfinished wordingCard = cardNow();
            CatalogEntryKind wordingKind = CatalogTickInstall.KindOf(EntryId, library);
            TickInstallPlan wordingPlan = plan(f.Variant);
            string wordingQuestion = wordingPlan.RecordProblem == null ? "" : CatalogTickInstall.SetAsideQuestion(wordingPlan, "Gallery pet");
            TickInstallOutcome wordingOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
            List<CatalogLeft> wordingStays = CatalogTickInstall.Staying(EntryId, library);
            CatalogLeft wordingRecord = wordingStays.Find(l => string.Equals(l.Path, EntryId + "\\" + CatalogTickInstall.RecordFileName, StringComparison.OrdinalIgnoreCase));
            check("catalog install: F-C45 one wording for a record in conflict: its card, KindOf, a plan, its set-aside question, an uninstall and what stays say the same (" +
                  "card " + (wordingCard == null ? "none" : wordingCard.Reason) + "; KindOf " + wordingKind.Reason + "; plan " + (wordingPlan.RecordProblem ?? "none") +
                  "; asked: " + wordingQuestion.Replace("\n", " ") +
                  "; uninstall " + wordingOut.DamagedReason + "; record line " + (wordingRecord == null ? "none" : wordingRecord.Detail) + ")",
                  wordingCard != null && wordingCard.State == CatalogUnfinishedState.Damaged && wordingCard.Reason == ExpectedConflictProblem &&
                  wordingKind.Kind == CatalogKind.Damaged && wordingKind.Reason == ExpectedConflictProblem &&
                  wordingPlan.RecordProblem == ExpectedConflictProblem &&
                  wordingQuestion == "The record of what the app installed for “Gallery pet” reads whole, but an interrupted replace left it in conflict. " +
                      "It still shows which files the app wrote.\n\nSet the record aside (it is kept beside the files as catalog.install.json.damaged, " +
                      "or under a numbered name when that one is taken) and go on? The app then starts a fresh record that shows none of the files the old one did. " +
                      "If a conflict marker is present when the app checks after writing the fresh record, the app sets it aside when it can rename the file. If the marker stays, the app reports it. " +
                      "Setting the record aside leaves the companion files in place. The app asks before replacing a companion file it cannot show it wrote." &&
                  wordingOut.Damaged && wordingOut.DamagedReason == ExpectedConflictProblem &&
                  wordingRecord != null && wordingRecord.Reason == CatalogLeftReason.RecordInConflict && wordingRecord.Detail == ExpectedConflictProblem);
            clear();
        }

        /// <summary>
        /// Round 5 of audit slice 5's catalog half (Codex D's review of c0e7552f, every HIGH and MEDIUM verified by the
        /// lead): Show what stays and a removal's last look read through the folder held (F-C36, F-C45); a damaged survey
        /// says what one read of the record says, and Show what stays for a card that outlived its state lists nothing under
        /// that card's label (F-C36); a folder a clear could not remove is the result (F-C45); each record-family file's own
        /// origin, a folder named like a set-aside copy, and a listed link kept in both views (F-C45); a kept copy listed
        /// once after recovery (F-C45); and the writers' bound at 999. Each leg starts from a known library. The links a leg
        /// makes, and the folder outside the library they point to, are removed by exact path when the round ends.
        /// </summary>
        private static void AuditSlice5Round5(Action<string, bool> check, RuleFixture f, Func<CatalogTickVariant, TickInstallPlan> plan,
            Func<TickInstallPlan, Dictionary<string, byte[]>, CatalogSeams, TickInstallOutcome> run, Func<string, bool> yes, Action clear, Action reset)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string mainFile = Path.Combine(mainDir, "animations.xml");
            string helperDir = Path.Combine(library, HelperId);
            string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            string conflictMarker = Path.Combine(mainDir, CatalogTickInstall.ConflictFileName);
            string helperShown = HelperId + "\\animations.xml";
            string outside = Path.Combine(Path.GetDirectoryName(library), "r5-outside-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Func<CatalogUnfinished> cardNow = delegate
            { return CatalogTickInstall.UnfinishedInstalls(library).Find(u => string.Equals(u.Id, EntryId, StringComparison.OrdinalIgnoreCase)); };
            Func<List<CatalogLeft>, string> said = delegate (List<CatalogLeft> left) { return CatalogTickInstall.LeftList(left).Replace("\n", " "); };
            Func<List<CatalogLeft>, string, CatalogLeftReason, bool> lists = delegate (List<CatalogLeft> left, string path, CatalogLeftReason reason)
            { return left.Exists(l => string.Equals(l.Path, path, StringComparison.OrdinalIgnoreCase) && l.Reason == reason); };
            Func<string, string> temporary = delegate (string target) { return "." + target + "." + Guid.NewGuid().ToString("N") + ".tmp"; };
            // A leg's cleanup removes only a link it put there. When a mutant keeps its seam from firing, the path is still
            // the library's own folder, which the next reset or clear removes; deleting it here would throw (not empty) and
            // end every later leg (measured in round 5's r5-mutate-lane).
            Func<string, bool> isLink = delegate (string path)
            { return Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; };
            var junctions = new List<string>();
            try
            {
                Directory.CreateDirectory(outside);

                // ---- F-C36: Show what stays reads a proven file through its folder held ---------------------------------------
                // A finished install with the conflict marker beside its record and its main file gone (a Damaged card). After
                // the listing let go of the helper's folder and before the helper's proven file is read again, another program
                // moves that folder out of the library and leaves a link to it in its place. The held read refuses the link:
                // the line says a link, and a file outside the library is never called the app's, kept while in conflict.
                reset();
                File.WriteAllText(conflictMarker, "{ conflict }");
                File.Delete(mainFile);
                string movedHelper = Path.Combine(outside, "helper-moved");
                bool proofSwapped = false, proofLinked = false;
                List<CatalogLeft> swapStays;
                CatalogTickInstall.ProofReadSeam = delegate (string id)
                {
                    if (proofSwapped || !string.Equals(id, HelperId, StringComparison.OrdinalIgnoreCase)) return;
                    proofSwapped = true;
                    Directory.Move(helperDir, movedHelper);
                    junctions.Add(helperDir);
                    proofLinked = MakeJunction(helperDir, movedHelper);
                };
                try { swapStays = CatalogTickInstall.Staying(EntryId, library); }
                finally { CatalogTickInstall.ProofReadSeam = null; }
                bool movedIntact = File.Exists(Path.Combine(movedHelper, "animations.xml"));
                check("catalog install: F-C36 R5 Show what stays reads a proven file through its folder held: a folder swapped for a link after the listing is a link, never the app's file (" +
                      (proofSwapped ? proofLinked ? "swapped" : "moved, no link" : "not swapped") + "; " + said(swapStays) + ")",
                      proofSwapped && proofLinked && movedIntact && lists(swapStays, helperShown, CatalogLeftReason.Link) &&
                      !lists(swapStays, helperShown, CatalogLeftReason.ProvenInConflict));
                if (isLink(helperDir)) Directory.Delete(helperDir, false);
                junctions.Remove(helperDir);

                // ---- F-C45: the last look of a clear reads through the entry's folder held ------------------------------------
                // A folder of nothing but record writes' temporaries, cleared through its card. After the folder is removed and
                // before the last look, another program puts a link where it was, to a folder outside the library that holds a
                // record. The held look refuses the link: the clear is not complete, the folder is reported as a link, and no
                // record outside the library is reported as one that appeared here.
                reset();
                byte[] recordBytes = File.ReadAllBytes(recordFile);
                clear();
                Directory.CreateDirectory(mainDir);
                var lookTemps = new List<string> { temporary(CatalogTickInstall.RecordFileName), temporary(CatalogTickInstall.IntentFileName) };
                foreach (string name in lookTemps) File.WriteAllText(Path.Combine(mainDir, name), "{ a record write stopped: " + name);
                CatalogUnfinished lookCard = cardNow();
                string elsewhere = Path.Combine(outside, "entry-elsewhere");
                Directory.CreateDirectory(elsewhere);
                string elsewhereRecord = Path.Combine(elsewhere, CatalogTickInstall.RecordFileName);
                File.WriteAllBytes(elsewhereRecord, recordBytes);
                bool lookGone = false, lookLinked = false;
                TickInstallOutcome lookOut = CatalogTickInstall.Cancel(EntryId, lookCard == null ? null : lookCard.Token, library, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (step != "removal:last-look:" + EntryId) return;
                        lookGone = !Directory.Exists(mainDir);
                        junctions.Add(mainDir);
                        lookLinked = MakeJunction(mainDir, elsewhere);
                    },
                });
                string lookText = CatalogTickInstall.CancelText(EntryId, lookOut, library);
                bool elsewhereIntact = File.Exists(elsewhereRecord) && CompanionProvenance.HashFile(elsewhereRecord) == CompanionProvenance.HashBytes(recordBytes);
                check("catalog install: F-C45 R5 the last look of a clear reads through the entry's folder held: a link put where the folder was is a link, and no record outside the library one that appeared (" +
                      (lookCard == null ? "no card" : lookCard.State.ToString()) + "; " + (lookOut.Error ?? lookOut.Refusal ?? (lookOut.Complete ? "complete" : "not complete")) +
                      "; left: " + said(lookOut.Left) + ")",
                      lookCard != null && lookCard.State == CatalogUnfinishedState.Leftovers && lookGone && lookLinked && !lookOut.Complete &&
                      lookOut.Error == CatalogTickInstall.FolderStaysText(EntryId, CatalogTickInstall.LinkNowText) &&
                      lists(lookOut.Left, EntryId, CatalogLeftReason.Link) && !lookOut.Left.Exists(l => l.Reason == CatalogLeftReason.Unrecognised) &&
                      lookText.IndexOf(CatalogTickInstall.RecordAppearedText(EntryId), StringComparison.Ordinal) < 0 && elsewhereIntact);
                if (isLink(mainDir)) Directory.Delete(mainDir, false);
                junctions.Remove(mainDir);

                // ---- F-C45: a folder a clear could not remove is the result -----------------------------------------------------
                // The same folder of temporaries, cleared through its card; after the folder is listed and before it is removed,
                // another program writes an ordinary file into it. The folder stays: the clear is not complete, and its result
                // names the folder, why it stays and the file in it, which nothing removed.
                clear();
                Directory.CreateDirectory(mainDir);
                var stayTemps = new List<string> { temporary(CatalogTickInstall.RecordFileName), temporary(CatalogTickInstall.IntentFileName) };
                foreach (string name in stayTemps) File.WriteAllText(Path.Combine(mainDir, name), "{ a record write stopped: " + name);
                CatalogUnfinished stayCard = cardNow();
                string notes = Path.Combine(mainDir, "notes.txt");
                TickInstallOutcome stayOut = CatalogTickInstall.Cancel(EntryId, stayCard == null ? null : stayCard.Token, library, new CatalogSeams
                {
                    Fault = delegate (string step) { if (step == "removal:emptying:" + EntryId) File.WriteAllText(notes, "the user's notes"); },
                });
                string stayText = CatalogTickInstall.CancelText(EntryId, stayOut, library);
                string stayWhy = CatalogTickInstall.FolderStaysText(EntryId, EntryId + " is not empty");
                check("catalog install: F-C45 R5 a folder a clear could not remove is reported with what is in it, and the clear is not complete (" +
                      (stayCard == null ? "no card" : stayCard.State.ToString()) + "; " + (stayOut.Error ?? stayOut.Refusal ?? (stayOut.Complete ? "complete" : "not complete")) +
                      "; left: " + said(stayOut.Left) + ")",
                      stayCard != null && stayCard.State == CatalogUnfinishedState.Leftovers && !stayOut.Complete && stayOut.Error == stayWhy &&
                      stayOut.Left.Count == 1 && lists(stayOut.Left, EntryId + "\\notes.txt", CatalogLeftReason.NotWritten) &&
                      Directory.Exists(mainDir) && File.Exists(notes) && File.ReadAllText(notes) == "the user's notes" &&
                      stayTemps.TrueForAll(n => !File.Exists(Path.Combine(mainDir, n))) &&
                      stayText.IndexOf("Nothing more was removed: " + stayWhy + ".", StringComparison.Ordinal) == 0 &&
                      stayText.IndexOf(EntryId + "\\notes.txt (" + CatalogTickInstall.LeftText(CatalogLeftReason.NotWritten, null) + ")", StringComparison.Ordinal) >= 0);

                // ---- F-C36: a damaged survey says what ONE read of the record says ------------------------------------------------
                // A finished install with the conflict marker beside its record. Right after the uninstall's survey classifies the
                // entry as damaged by the conflict, another program damages the record. The outcome's flag, reason and list all
                // come from the read the survey classified: a record in conflict that reads whole, and its proven files the app's.
                reset();
                File.WriteAllText(conflictMarker, "{ conflict }");
                TickInstallOutcome oneRead = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, new CatalogSeams
                {
                    Fault = delegate (string step) { if (step == "survey:damaged:" + EntryId) File.WriteAllText(recordFile, "{ damaged meanwhile"); },
                });
                string oneReadText = CatalogTickInstall.ResultText("Tick pet", oneRead, library);
                CatalogLeft oneReadRecord = oneRead.Left.Find(l => string.Equals(l.Path, EntryId + "\\" + CatalogTickInstall.RecordFileName, StringComparison.OrdinalIgnoreCase));
                check("catalog install: F-C36 R5 a damaged survey's flag, reason and list come from one read of the record (" +
                      (oneRead.Damaged ? oneRead.RecordInConflict ? "in conflict" : "damaged" : "not damaged") + " (" + oneRead.DamagedReason + "); left: " + said(oneRead.Left) + ")",
                      oneRead.Damaged && oneRead.RecordInConflict && oneRead.DamagedReason == ExpectedConflictProblem &&
                      oneReadRecord != null && oneReadRecord.Reason == CatalogLeftReason.RecordInConflict && oneReadRecord.Detail == ExpectedConflictProblem &&
                      lists(oneRead.Left, helperShown, CatalogLeftReason.ProvenInConflict) && !oneRead.Left.Exists(l => l.Reason == CatalogLeftReason.CannotShow) &&
                      oneReadText.IndexOf("reads whole, but " + ExpectedConflictProblem, StringComparison.Ordinal) >= 0 &&
                      File.ReadAllText(recordFile) == "{ damaged meanwhile");

                // ---- F-C45: "still installed" is said only of the entry's own folder ---------------------------------------------
                // The same uninstall of a record in conflict. Right after the survey classifies it, another program moves the
                // entry's folder out of the library and leaves a link to it in its place. The host loads no pet through a link,
                // so the outcome does not say the companion is still installed, and its list calls the folder a link.
                reset();
                File.WriteAllText(conflictMarker, "{ conflict }");
                string movedEntry = Path.Combine(outside, "entry-moved");
                bool entrySwapped = false, entryLinked = false;
                TickInstallOutcome swappedOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (step != "survey:damaged:" + EntryId || entrySwapped) return;
                        entrySwapped = true;
                        Directory.Move(mainDir, movedEntry);
                        junctions.Add(mainDir);
                        entryLinked = MakeJunction(mainDir, movedEntry);
                    },
                });
                check("catalog install: F-C45 R5 an uninstall says a companion is still installed only of a file in its own folder, never through a link (" +
                      (entrySwapped ? entryLinked ? "swapped" : "moved, no link" : "not swapped") + "; " + (swappedOut.StillInstalled ? "still installed" : "not installed") +
                      "; left: " + said(swappedOut.Left) + ")",
                      entrySwapped && entryLinked && swappedOut.Damaged && !swappedOut.StillInstalled &&
                      File.Exists(Path.Combine(movedEntry, "animations.xml")) && lists(swappedOut.Left, EntryId, CatalogLeftReason.Link));
                if (isLink(mainDir)) Directory.Delete(mainDir, false);
                junctions.Remove(mainDir);

                // ---- F-C36: Show what stays for a card that outlived its state ------------------------------------------------------
                // The Damaged card of a record in conflict (its main file gone): shown at once, its list is what stays. While the
                // list is read, the conflict clears (another program removes the marker): nothing is returned under the card's
                // label, and nothing is afterwards either.
                reset();
                File.WriteAllText(conflictMarker, "{ conflict }");
                File.Delete(mainFile);
                CatalogUnfinished staleCard = cardNow();
                string staleToken = staleCard == null ? null : staleCard.Token;
                List<CatalogLeft> currentFor = CatalogTickInstall.StayingFor(EntryId, staleToken, library);
                bool markerCleared = false;
                List<CatalogLeft> clearedFor;
                CatalogTickInstall.ProofReadSeam = delegate (string id)
                {
                    if (markerCleared) return;
                    markerCleared = true;
                    File.Delete(conflictMarker);
                };
                try { clearedFor = CatalogTickInstall.StayingFor(EntryId, staleToken, library); }
                finally { CatalogTickInstall.ProofReadSeam = null; }
                List<CatalogLeft> afterFor = CatalogTickInstall.StayingFor(EntryId, staleToken, library);
                check("catalog install: F-C36 R5 Show what stays for a card that outlived its state lists nothing under that card's label (" +
                      (staleCard == null ? "no card" : staleCard.State + " " + staleCard.Reason) + "; at once: " + (currentFor == null ? "nothing" : said(currentFor)) +
                      "; cleared while read: " + (clearedFor == null ? "nothing" : said(clearedFor)) + "; after: " + (afterFor == null ? "nothing" : said(afterFor)) + ")",
                      staleCard != null && staleCard.State == CatalogUnfinishedState.Damaged && currentFor != null &&
                      lists(currentFor, helperShown, CatalogLeftReason.ProvenInConflict) && markerCleared && clearedFor == null && afterFor == null &&
                      cardNow() == null);

                // ---- F-C45: each record-family file of a damaged folder has its own origin -----------------------------------------
                // A folder with no record holding both stand-ins: the conflict marker and bl/c's record. The card and KindOf give
                // the folder the first one's damage; Show what stays and an uninstall give each file its own.
                clear();
                Directory.CreateDirectory(mainDir);
                string unreleased = Path.Combine(mainDir, CatalogTickInstall.UnreleasedRecordFileName);
                File.WriteAllText(conflictMarker, "{ an intent another program renamed }");
                File.WriteAllText(unreleased, "{ an unreleased build's record }");
                CatalogUnfinished pairCard = cardNow();
                CatalogEntryKind pairKind = CatalogTickInstall.KindOf(EntryId, library);
                List<CatalogLeft> pairStays = CatalogTickInstall.Staying(EntryId, library);
                TickInstallOutcome pairOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                Func<List<CatalogLeft>, bool> ownOrigin = delegate (List<CatalogLeft> left)
                {
                    return left.Count == 2 &&
                        left.Exists(l => string.Equals(l.Path, EntryId + "\\" + CatalogTickInstall.ConflictFileName, StringComparison.OrdinalIgnoreCase) &&
                            l.Reason == CatalogLeftReason.StandInWithoutRecord && l.Detail == CatalogTickInstall.ConflictFileName) &&
                        left.Exists(l => string.Equals(l.Path, EntryId + "\\" + CatalogTickInstall.UnreleasedRecordFileName, StringComparison.OrdinalIgnoreCase) &&
                            l.Reason == CatalogLeftReason.StandInWithoutRecord && l.Detail == CatalogTickInstall.UnreleasedRecordFileName);
                };
                check("catalog install: F-C45 R5 each record-family file of a damaged folder has its own origin: both stand-ins with no record, in what stays and an uninstall (" +
                      "card " + (pairCard == null ? "none" : pairCard.State + " " + pairCard.Reason) + "; KindOf " + pairKind.Reason + "; shown " + said(pairStays) +
                      "; uninstall " + said(pairOut.Left) + ")",
                      pairCard != null && pairCard.State == CatalogUnfinishedState.Damaged && pairCard.Reason == ExpectedConflictProblem &&
                      pairKind.Kind == CatalogKind.Damaged && pairKind.Reason == ExpectedConflictProblem &&
                      ownOrigin(pairStays) && pairOut.Damaged && ownOrigin(pairOut.Left) && File.Exists(conflictMarker) && File.Exists(unreleased));

                // ---- F-C45: a folder named like a set-aside copy is a folder ------------------------------------------------------
                // Control for the item type: an empty folder named as a set-aside copy, in a folder with no record. The writers
                // make no such folder, so it is no record the app set aside: not on the card, not in what stays or an uninstall.
                clear();
                string dirName = CatalogTickInstall.RecordFileName + ".damaged";
                string dirPath = Path.Combine(mainDir, dirName);
                Directory.CreateDirectory(dirPath);
                CatalogUnfinished dirCard = cardNow();
                CatalogEntryKind dirKind = CatalogTickInstall.KindOf(EntryId, library);
                List<CatalogLeft> dirStays = CatalogTickInstall.Staying(EntryId, library);
                TickInstallOutcome dirOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                string dirReason = "its folder holds " + dirName + " and no record";
                Func<List<CatalogLeft>, bool> aFolder = delegate (List<CatalogLeft> left)
                {
                    return left.Count == 1 && string.Equals(left[0].Path, EntryId + "\\" + dirName, StringComparison.OrdinalIgnoreCase) && left[0].Reason == CatalogLeftReason.Link;
                };
                check("catalog install: F-C45 R5 a folder named like a set-aside copy is a folder, not a record the app set aside: its card, KindOf, what stays and an uninstall (" +
                      "card " + (dirCard == null ? "none" : dirCard.State + " " + dirCard.Reason) + "; KindOf " + dirKind.Reason + "; shown " + said(dirStays) +
                      "; uninstall " + said(dirOut.Left) + ")",
                      dirCard != null && dirCard.State == CatalogUnfinishedState.Damaged && dirCard.Reason == dirReason &&
                      dirKind.Kind == CatalogKind.Damaged && dirKind.Reason == dirReason &&
                      aFolder(dirStays) && dirOut.Damaged && aFolder(dirOut.Left) && Directory.Exists(dirPath));

                // ---- F-C45: a damaged record's uninstall keeps what the listing said ----------------------------------------------
                // A damaged record with a link beside it, to a folder outside the library: Show what stays and the uninstall both
                // say a link (the uninstall said the app cannot show it wrote it), and both lists are the same.
                clear();
                Directory.CreateDirectory(mainDir);
                File.WriteAllText(recordFile, "{ damaged");
                string linkTarget = Path.Combine(outside, "linked-target");
                Directory.CreateDirectory(linkTarget);
                File.WriteAllText(Path.Combine(linkTarget, "elsewhere.txt"), "outside the library");
                string linked = Path.Combine(mainDir, "linked");
                junctions.Add(linked);
                bool linkMade = MakeJunction(linked, linkTarget);
                List<CatalogLeft> linkStays = CatalogTickInstall.Staying(EntryId, library);
                TickInstallOutcome linkOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                check("catalog install: F-C45 R5 a damaged record's uninstall keeps what the listing said: a link beside it is a link in what stays and in the uninstall (" +
                      "shown " + said(linkStays) + "; uninstall " + said(linkOut.Left) + ")",
                      linkMade && lists(linkStays, EntryId + "\\linked", CatalogLeftReason.Link) && linkOut.Damaged &&
                      lists(linkOut.Left, EntryId + "\\linked", CatalogLeftReason.Link) && said(linkStays) == said(linkOut.Left) &&
                      File.Exists(Path.Combine(linkTarget, "elsewhere.txt")));
                if (isLink(linked)) Directory.Delete(linked, false);
                junctions.Remove(linked);

                // Replace a recorded stamp with a junction to a private target outside the test library.
                reset();
                string stampLink = Path.Combine(mainDir, CatalogTickInstall.StampFileName);
                string stampEntry = EntryId + "/" + CatalogTickInstall.StampFileName;
                string stampShown = EntryId + "\\" + CatalogTickInstall.StampFileName;
                CatalogRecordRead stampProof = CatalogTickInstall.ReadRecord(EntryId, library);
                bool stampRecorded = stampProof.Status == CatalogRecordStatus.Valid && File.Exists(stampLink) &&
                    stampProof.Record.Written.Exists(row => row.File == stampEntry &&
                        string.Equals(row.Sha256, CompanionProvenance.HashFile(stampLink), StringComparison.OrdinalIgnoreCase));
                File.Delete(stampLink);
                string stampTarget = Path.Combine(outside, "recorded-stamp-target");
                Directory.CreateDirectory(stampTarget);
                string targetNote = Path.Combine(stampTarget, "note.bin");
                byte[] noteBytes = { 0, 127, 128, 255 };
                File.WriteAllBytes(targetNote, noteBytes);
                junctions.Add(stampLink);
                bool stampLinked = MakeJunction(stampLink, stampTarget);
                Func<bool> stampIntact = delegate
                {
                    return isLink(stampLink) && File.Exists(targetNote) &&
                        Convert.ToBase64String(File.ReadAllBytes(targetNote)) == Convert.ToBase64String(noteBytes);
                };
                string stampQuestion = "";
                TickInstallOutcome firstStamp = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library,
                    q => { stampQuestion = q; return true; }, null);
                bool intactAfterFirst = stampIntact();
                TickInstallOutcome secondStamp = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                check("catalog-followups: two uninstalls leave a junction at the recorded stamp path and its target bytes intact",
                      stampRecorded && stampLinked && stampQuestion.Contains("- " + stampShown + " (") &&
                      firstStamp.Complete && firstStamp.Tombstone && lists(firstStamp.Left, stampShown, CatalogLeftReason.Link) &&
                      intactAfterFirst && secondStamp.Complete && secondStamp.Tombstone &&
                      lists(secondStamp.Left, stampShown, CatalogLeftReason.Link) && stampIntact());
                if (isLink(stampLink)) Directory.Delete(stampLink, false);
                junctions.Remove(stampLink);

                // ---- F-C45: a record copy the uninstall's recovery kept is listed once --------------------------------------------
                // An update whose record replace displaced another writer's record crashed (A7 (h)); then an uninstall. Its
                // recovery keeps the displaced record as catalog.install.json.kept-1 and marks the conflict, and the uninstall
                // lists what stays: the kept copy is one line.
                reset();
                byte[] r0 = File.ReadAllBytes(recordFile);
                byte[] other = new UTF8Encoding(false).GetBytes(new UTF8Encoding(false).GetString(r0) + " ");
                run(plan(f.Second), f.Release2, new CatalogSeams
                {
                    RecordRace = delegate (string target) { File.WriteAllBytes(target, other); },
                    Fault = delegate (string step) { if (step == "replace:after:" + CatalogTickInstall.RecordFileName) throw new IOException("injected crash"); },
                });
                CatalogTickInstall.ResetForSelfTest();
                TickInstallOutcome keptOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                string keptShown = EntryId + "\\" + CatalogTickInstall.RecordFileName + ".kept-1";
                string keptText = CatalogTickInstall.ResultText("Tick pet", keptOut, library);
                int keptLines = 0;
                foreach (string line in keptText.Split('\n')) if (line.IndexOf(keptShown + " (", StringComparison.OrdinalIgnoreCase) >= 0) keptLines++;
                check("catalog install: F-C45 R5 a record copy the uninstall's recovery kept is listed once (" + keptLines + " lines; left: " + said(keptOut.Left) + ")",
                      keptOut.Damaged && keptOut.RecordInConflict && File.Exists(recordFile + ".kept-1") && keptLines == 1 &&
                      keptOut.Left.FindAll(l => string.Equals(l.Path, keptShown, StringComparison.OrdinalIgnoreCase)).Count == 1);

                // ---- F-C45: a helper's copy the uninstall's recovery kept is listed once ---------------------------------------
                // The same line in an uninstall that goes on: an approved update that replaced an edited helper crashed right
                // after the replace (A2). The uninstall's recovery keeps the user's earlier bytes as animations.xml.kept-1, the
                // record then reads whole and not in conflict, and the uninstall removes the app's files; the kept copy stays,
                // listed once (found by round 5's grading: the A7h mutant showed the damaged branch's merge missing here).
                reset();
                string helperKept = Path.Combine(helperDir, "animations.xml.kept-1");
                File.WriteAllBytes(Path.Combine(helperDir, "animations.xml"), f.Edited);
                TickInstallPlan memberPlan = plan(f.Second);
                CatalogTickInstall.Execute(memberPlan, f.Release2, CatalogConsent.To(memberPlan), library, f.Bundled, new CatalogSeams
                {
                    Fault = delegate (string step) { if (step == "replace:after:" + HelperId + "/animations.xml") throw new IOException("injected crash"); },
                });
                bool memberKeptBefore = File.Exists(helperKept);
                CatalogTickInstall.ResetForSelfTest();
                TickInstallOutcome memberOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                string memberShown = HelperId + "\\animations.xml.kept-1";
                string memberText = CatalogTickInstall.ResultText("Tick pet", memberOut, library);
                int memberLines = 0;
                foreach (string line in memberText.Split('\n')) if (line.IndexOf(memberShown + " (", StringComparison.OrdinalIgnoreCase) >= 0) memberLines++;
                check("catalog install: F-C45 R5 a helper's copy the uninstall's recovery kept is listed once, in an uninstall that goes on (" +
                      memberLines + " lines; " + (memberOut.Damaged ? "damaged" : memberOut.Complete ? "complete" : (memberOut.Error ?? memberOut.Refusal ?? "not complete")) +
                      "; left: " + said(memberOut.Left) + ")",
                      !memberKeptBefore && !memberOut.Damaged && memberOut.Complete && File.Exists(helperKept) &&
                      CompanionProvenance.HashFile(helperKept) == CompanionProvenance.HashBytes(f.Edited) && memberLines == 1 &&
                      memberOut.Left.FindAll(l => string.Equals(l.Path, memberShown, StringComparison.OrdinalIgnoreCase)).Count == 1 &&
                      lists(memberOut.Left, memberShown, CatalogLeftReason.YourCopy));

                // ---- F-C45: the writers' numbers stop at 999 (Codex D's AFTER-SEAL note) -----------------------------------------
                // The shared numbered predicate's bound itself: a conflict marker and a kept copy numbered 999 are the writers',
                // 1000 is no writer's, in the predicate and in what stays; a set-aside copy the same at its own bound.
                clear();
                Directory.CreateDirectory(mainDir);
                foreach (string n in new[] { "999", "1000" }) File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.RecordFileName + ".kept-" + n), "{ kept " + n);
                List<CatalogLeft> boundStays = CatalogTickInstall.Staying(EntryId, library);
                check("catalog install: F-C45 R5 the writers' numbers stop at 999: a marker or a kept copy numbered 1000 is no writer's (" + said(boundStays) + ")",
                      CatalogTickInstall.IsConflictMarker(CatalogTickInstall.ConflictFileName + "-999") && !CatalogTickInstall.IsConflictMarker(CatalogTickInstall.ConflictFileName + "-1000") &&
                      CatalogTickInstall.IsSetAsideCopy(CatalogTickInstall.RecordFileName + ".damaged-999") && !CatalogTickInstall.IsSetAsideCopy(CatalogTickInstall.RecordFileName + ".damaged-1000") &&
                      lists(boundStays, EntryId + "\\" + CatalogTickInstall.RecordFileName + ".kept-999", CatalogLeftReason.PartialWrite) &&
                      lists(boundStays, EntryId + "\\" + CatalogTickInstall.RecordFileName + ".kept-1000", CatalogLeftReason.Unrecognised));
                clear();
            }
            finally
            {
                CatalogTickInstall.ProofReadSeam = null;
                foreach (string link in junctions)
                    try { if (Directory.Exists(link)) Directory.Delete(link, false); } catch (Exception) { }
                try { if (Directory.Exists(outside)) Directory.Delete(outside, true); } catch (Exception) { }
            }
        }

        /// <summary>
        /// Round 6 of audit slice 5's catalog half (Codex D's review of 5f9d620a; findings A, B, D and the Q3 gap verified by
        /// the lead): a removal acts on the read that classified it, and a conflict that appeared since stops it (A); an
        /// uninstall says "Uninstalled" only of a main file confirmed gone (B); a record that appeared is reported with what
        /// arrived beside it, and an empty folder made again as a folder (C); the set-aside question promises only what the
        /// set-aside does, and its answer names a marker that stayed (D); Show what stays binds the card's token to the read
        /// its list comes from (E); a folder at a stand-in's name blocks whatever it holds (Q3); and a folder named like a
        /// member's kept copy is a folder (Q1.4). Each leg starts from a known library; the link a leg makes, and the folder
        /// outside the library it points to, are removed by exact path when the round ends.
        /// </summary>
        private static void AuditSlice5Round6(Action<string, bool> check, RuleFixture f, Func<CatalogTickVariant, TickInstallPlan> plan,
            Func<TickInstallPlan, Dictionary<string, byte[]>, CatalogSeams, TickInstallOutcome> run, Func<string, CatalogSeams> faultAt,
            Func<string, bool> yes, Action fresh, Action clear, Action reset)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string mainFile = Path.Combine(mainDir, "animations.xml");
            string helperDir = Path.Combine(library, HelperId);
            string helperFile = Path.Combine(helperDir, "animations.xml");
            string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            string conflictMarker = Path.Combine(mainDir, CatalogTickInstall.ConflictFileName);
            string outside = Path.Combine(Path.GetDirectoryName(library), "r6-outside-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Func<string, string> sha = delegate (string path) { return File.Exists(path) ? CompanionProvenance.HashFile(path) : "missing"; };
            Func<CatalogUnfinished> cardNow = delegate
            { return CatalogTickInstall.UnfinishedInstalls(library).Find(u => string.Equals(u.Id, EntryId, StringComparison.OrdinalIgnoreCase)); };
            Func<List<CatalogLeft>, string> said = delegate (List<CatalogLeft> left) { return CatalogTickInstall.LeftList(left).Replace("\n", " "); };
            Func<List<CatalogLeft>, string, CatalogLeftReason, bool> lists = delegate (List<CatalogLeft> left, string path, CatalogLeftReason reason)
            { return left.Exists(l => string.Equals(l.Path, path, StringComparison.OrdinalIgnoreCase) && l.Reason == reason); };
            Func<TickInstallOutcome, string> how = delegate (TickInstallOutcome o)
            { return o.Error ?? o.Refusal ?? (o.Damaged ? "damaged" : o.Complete ? "complete" : "not complete"); };
            Func<string, string> temporary = delegate (string target) { return "." + target + "." + Guid.NewGuid().ToString("N") + ".tmp"; };
            // As in round 5: a leg's cleanup removes only a link it put there.
            Func<string, bool> isLink = delegate (string path)
            { return Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; };
            var junctions = new List<string>();
            try
            {
                Directory.CreateDirectory(outside);

                // ---- A: a removal acts on the read that classified it ------------------------------------------------------------
                // A first install stopped before its main file (a Pending card), cancelled through its card: no question, so no
                // second survey. Right after the survey classifies the entry, another program rewrites the record, still whole
                // (a space at the end). The survey is the classified read, so the guard sees the change: nothing is removed.
                clear();
                run(plan(f.Variant), f.Bytes, faultAt("write:" + EntryId));
                fresh();
                CatalogUnfinished aCard = cardNow();
                bool aHelperBefore = File.Exists(helperFile);
                string aChanged = File.ReadAllText(recordFile) + " ";
                bool aFired = false;
                TickInstallOutcome aOut = CatalogTickInstall.Cancel(EntryId, aCard == null ? null : aCard.Token, library, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (aFired || step != "survey:classified:" + EntryId) return;
                        aFired = true;
                        File.WriteAllText(recordFile, aChanged);
                    },
                });
                check("catalog install: F-C36 R6 a removal acts on the read that classified it: a record changed in between stops a cancel, which removes nothing (" +
                      (aCard == null ? "no card" : aCard.State + " " + aCard.Reason) + "; " + (aFired ? "changed" : "not changed") + "; " + how(aOut) + "; left: " + said(aOut.Left) + ")",
                      aCard != null && aCard.State == CatalogUnfinishedState.Pending && aHelperBefore && aFired && !aOut.Complete && aOut.Removed.Count == 0 &&
                      aOut.Error == "the record changed while you were deciding; nothing was removed" &&
                      File.Exists(helperFile) && File.ReadAllText(recordFile) == aChanged);

                // The same cancel; between the two points another program puts the conflict marker beside the record and leaves
                // the record's bytes as they were. The guard alone would not see it; the look again before acting does.
                clear();
                run(plan(f.Variant), f.Bytes, faultAt("write:" + EntryId));
                fresh();
                CatalogUnfinished mCard = cardNow();
                string mRecord = sha(recordFile);
                bool mFired = false;
                TickInstallOutcome mOut = CatalogTickInstall.Cancel(EntryId, mCard == null ? null : mCard.Token, library, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (mFired || step != "survey:classified:" + EntryId) return;
                        mFired = true;
                        File.WriteAllText(conflictMarker, "{ conflict }");
                    },
                });
                check("catalog install: F-C36 R6 a conflict marker that appears after a removal's survey read the record stops it, though the record's bytes are the same (" +
                      (mCard == null ? "no card" : mCard.State + " " + mCard.Reason) + "; " + (mFired ? "marked" : "not marked") + "; " + how(mOut) + "; left: " + said(mOut.Left) + ")",
                      mCard != null && mCard.State == CatalogUnfinishedState.Pending && mFired && !mOut.Complete && mOut.Removed.Count == 0 &&
                      mOut.Error == CatalogTickInstall.ConflictAppearedText(EntryId) &&
                      File.Exists(helperFile) && sha(recordFile) == mRecord && File.Exists(conflictMarker));

                // ---- B: "Uninstalled" only of a main file confirmed gone ------------------------------------------------------------
                // A finished install with the user's notes beside it, uninstalled: the app's files go, the notes keep the folder
                // and the record stays as a tombstone. Before the main file is looked at for the last time, another program moves
                // the folder out of the library, adds an animations.xml there and leaves a link at its old name. The gallery's
                // held XML reader refuses the linked entry. The final catalog check reports that the install could not be verified.
                reset();
                File.WriteAllText(Path.Combine(mainDir, "notes.txt"), "the user's notes");
                string movedEntry = Path.Combine(outside, "entry-moved");
                bool bSwapped = false, bLinked = false;
                TickInstallOutcome bOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (bSwapped || step != "removal:main-check:" + EntryId) return;
                        bSwapped = true;
                        Directory.Move(mainDir, movedEntry);
                        File.WriteAllBytes(Path.Combine(movedEntry, "animations.xml"), f.Main);
                        junctions.Add(mainDir);
                        bLinked = MakeJunction(mainDir, movedEntry);
                    },
                });
                string bStatus = CatalogTickInstall.StatusText("Tick pet", bOut);
                string bResult = CatalogTickInstall.ResultText("Tick pet", bOut, library);
                string bSaid = CatalogTickInstall.UnverifiedText("Tick pet", bOut);
                check("catalog install: F-C45 R6 an uninstall says Uninstalled only of a main file confirmed gone, and names why one could not be checked (" +
                      (bSwapped ? bLinked ? "swapped" : "moved, no link" : "not swapped") + "; " + how(bOut) + "; " + (bOut.InstallUnverified ?? "verified") +
                      "; status: " + bStatus + ")",
                      bSwapped && bLinked && bOut.Complete && bOut.Tombstone && !bOut.StillInstalled && bOut.InstallUnverified == CatalogTickInstall.MainNotPlainText &&
                      bStatus.IndexOf("Uninstalled", StringComparison.Ordinal) < 0 && bResult.IndexOf("Uninstalled", StringComparison.Ordinal) < 0 &&
                      bStatus.IndexOf(bSaid + ".", StringComparison.Ordinal) == 0 && bResult.IndexOf(bSaid + ".", StringComparison.Ordinal) == 0 &&
                      bSaid.IndexOf(CatalogTickInstall.MainNotPlainText, StringComparison.Ordinal) >= 0 &&
                      // Round 7 (Codex D's review of 9c5d28bb): the reason describes this check, read from the text itself.
                      bSaid.IndexOf("this check reads only a plain file in the companion's own folder", StringComparison.Ordinal) > 0 &&
                      File.Exists(Path.Combine(movedEntry, "animations.xml")) && File.Exists(Path.Combine(movedEntry, "notes.txt")));
                if (isLink(mainDir)) Directory.Delete(mainDir, false);
                junctions.Remove(mainDir);

                // ---- C: a record that appeared is reported with what arrived beside it --------------------------------------------
                // A folder of nothing but record writes' temporaries, cleared through its card. After the folder was listed and
                // before it is removed, another program puts a record and a note there. The folder stays; the result names the
                // record and the note, and the clear is not complete.
                reset();
                byte[] cRecord = File.ReadAllBytes(recordFile);
                clear();
                Directory.CreateDirectory(mainDir);
                var cTemps = new List<string> { temporary(CatalogTickInstall.RecordFileName), temporary(CatalogTickInstall.IntentFileName) };
                foreach (string name in cTemps) File.WriteAllText(Path.Combine(mainDir, name), "{ a record write stopped: " + name);
                CatalogUnfinished cCard = cardNow();
                string cNotes = Path.Combine(mainDir, "notes.txt");
                TickInstallOutcome cOut = CatalogTickInstall.Cancel(EntryId, cCard == null ? null : cCard.Token, library, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (step != "removal:emptying:" + EntryId) return;
                        File.WriteAllBytes(recordFile, cRecord);
                        File.WriteAllText(cNotes, "the user's notes");
                    },
                });
                string cText = CatalogTickInstall.CancelText(EntryId, cOut, library);
                check("catalog install: F-C45 R6 a record that appeared during a removal is reported with what arrived beside it (" +
                      (cCard == null ? "no card" : cCard.State.ToString()) + "; " + how(cOut) + "; left: " + said(cOut.Left) + ")",
                      cCard != null && cCard.State == CatalogUnfinishedState.Leftovers && !cOut.Complete && cOut.Error == CatalogTickInstall.RecordAppearedText(EntryId) &&
                      cOut.Left.Count == 2 && lists(cOut.Left, EntryId + "\\" + CatalogTickInstall.RecordFileName, CatalogLeftReason.Unrecognised) &&
                      lists(cOut.Left, EntryId + "\\notes.txt", CatalogLeftReason.NotWritten) &&
                      cText.IndexOf(EntryId + "\\notes.txt (" + CatalogTickInstall.LeftText(CatalogLeftReason.NotWritten, null) + ")", StringComparison.Ordinal) >= 0 &&
                      File.Exists(recordFile) && File.ReadAllText(cNotes) == "the user's notes");

                // The same clear; after the folder was removed and before the last look, another program makes it again, empty.
                // The held look opened it, so it is a folder the app did not make, never one that could not be read.
                clear();
                Directory.CreateDirectory(mainDir);
                var eTemps = new List<string> { temporary(CatalogTickInstall.RecordFileName), temporary(CatalogTickInstall.IntentFileName) };
                foreach (string name in eTemps) File.WriteAllText(Path.Combine(mainDir, name), "{ a record write stopped: " + name);
                CatalogUnfinished eCard = cardNow();
                bool eGone = false;
                TickInstallOutcome eOut = CatalogTickInstall.Cancel(EntryId, eCard == null ? null : eCard.Token, library, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (step != "removal:last-look:" + EntryId) return;
                        eGone = !Directory.Exists(mainDir);
                        Directory.CreateDirectory(mainDir);
                    },
                });
                check("catalog install: F-C45 R6 an empty folder made again after a removal is reported as a folder the app did not make, not as unreadable (" +
                      (eCard == null ? "no card" : eCard.State.ToString()) + "; " + how(eOut) + "; left: " + said(eOut.Left) + ")",
                      eCard != null && eCard.State == CatalogUnfinishedState.Leftovers && eGone && !eOut.Complete &&
                      eOut.Error == CatalogTickInstall.FolderStaysText(EntryId, "it was made again after the app removed it") &&
                      eOut.Left.Count == 1 && lists(eOut.Left, EntryId, CatalogLeftReason.NotWritten) && Directory.Exists(mainDir));

                // ---- D: the set-aside question promises only what the set-aside does --------------------------------------------
                // A finished install with the conflict marker beside its record; another program holds the marker open (reading,
                // sharing reads only) while the update's set-aside runs. The record is set aside; the marker cannot be renamed.
                // The question promised that only when it can, and the answer names the marker and why it stayed.
                reset();
                File.WriteAllText(conflictMarker, "{ conflict }");
                TickInstallPlan dPlan = plan(f.Variant);
                string dAsked = null;
                var dOut = new TickInstallOutcome();
                CatalogConsent dConsent;
                FileStream dHeld = null;
                try
                {
                    dHeld = new FileStream(conflictMarker, FileMode.Open, FileAccess.Read, FileShare.Read);
                    dConsent = CatalogTickInstall.Ask(ref dPlan, delegate { return plan(f.Variant); }, library, "Tick pet",
                        delegate (string q) { if (dAsked == null) dAsked = q; return true; }, dOut);
                }
                finally { if (dHeld != null) dHeld.Dispose(); }
                // The answer as the pane shows it (CatalogTickInstall.UnfinishedText, the formatter ReportUnfinished calls; round 11
                // closing fix, F3), compared whole below with words chosen here.
                string dShown;
                string dText = CatalogTickInstall.UnfinishedText("Tick pet", dOut, true, out dShown);
                // The question, whole: the marker goes aside only when the app can rename it, and the app says so when it cannot.
                string dQuestion = "The record of what the app installed for “Tick pet” reads whole, but an interrupted replace left it in conflict. " +
                    "It still shows which files the app wrote.\n\nSet the record aside (it is kept beside the files as catalog.install.json.damaged, " +
                    "or under a numbered name when that one is taken) and go on? The app then starts a fresh record that shows none of the files the old one did. " +
                    "If a conflict marker is present when the app checks after writing the fresh record, the app sets it aside when it can rename the file. If the marker stays, the app reports it. " +
                    "Setting the record aside leaves the companion files in place. The app asks before replacing a companion file it cannot show it wrote.";
                // Round 9 (Codex D's review of c9540453, Q1): the answer calls the record what the question called it, whole and in
                // conflict, and before the reason says only the boundary that holds; the prefix an error after it gets calls it the
                // same. Closing fix F3: each compared whole, the marker that stayed and why in words chosen here.
                string dSubject = "The record of what the app installed for “Tick pet”, which read whole but was in conflict, was set aside as " +
                    EntryId + "\\catalog.install.json.damaged";
                string dStayed = ", but its conflict marker was not set aside, so it is still in conflict: " + EntryId + "\\catalog.install.json.conflict " +
                    "(catalog.install.json.conflict is in use by another program; try again when it is closed).";
                string dPrefix = CatalogTickInstall.SetAsideSentence("Tick pet", dOut);
                // The answer as the pane shows it; the reason in words chosen here (the replan still finds the marker beside the
                // fresh record). R6 reads it whole for the marker that stayed (its reach), R10 for the record and the boundary.
                string dAnswer = dSubject + dStayed + " The app stopped before installing or updating any of the companion's files: an interrupted replace left it in conflict.";
                check("catalog install: F-C36 R6 a set-aside's question promises the conflict marker goes aside only when it can, and its answer names a marker that stayed (" +
                      (dOut.SetAsideAs ?? "not set aside") + "; " + (dOut.MarkerLeft ?? "no marker left") + "; said: " + dText + ")",
                      dAsked == dQuestion &&
                      dConsent == null && dOut.SetAsideAs == EntryId + "\\" + CatalogTickInstall.RecordFileName + ".damaged" &&
                      dOut.MarkerLeft == EntryId + "\\catalog.install.json.conflict (catalog.install.json.conflict is in use by another program; try again when it is closed)" &&
                      dText == dAnswer &&
                      File.Exists(conflictMarker) && !File.Exists(conflictMarker + ".damaged") && File.Exists(recordFile + ".damaged"));
                check("catalog install: the locked marker refusal clips the status line at the user-visible limit (" + dShown + ")",
                      dText.Length > 200 && dShown == dText.Substring(0, 200) + "…");
                check("catalog install: F-C36 R10 the completed answer after a set-aside with a marker that stayed calls the record what the question called it and says only the boundary that holds (" +
                      dText + ")",
                      dText == dAnswer);
                check("catalog install: F-C36 R10 the error prefix after a set-aside with a marker that stayed calls the record what the question called it (" +
                      dPrefix + ")",
                      dPrefix == dSubject + dStayed + " ");

                // ---- E: Show what stays binds the card's token to the read its list comes from -----------------------------------
                // The Damaged card of a record in conflict (its main file gone). Before the click another program rewrites the
                // record (still whole, a space at the end), so the card is stale; while the list would be read, the record's old
                // bytes come back. The list comes from the read the token is compared with: nothing under the card's label. The
                // card that matches the record as it is now still gets its list.
                reset();
                File.WriteAllText(conflictMarker, "{ conflict }");
                File.Delete(mainFile);
                CatalogUnfinished sCard = cardNow();
                string sToken = sCard == null ? null : sCard.Token;
                byte[] sBefore = File.ReadAllBytes(recordFile);
                File.WriteAllText(recordFile, new UTF8Encoding(false).GetString(sBefore) + " ");
                bool sBack = false;
                List<CatalogLeft> sFor;
                CatalogTickInstall.ProofReadSeam = delegate (string id)
                {
                    if (sBack) return;
                    sBack = true;
                    File.WriteAllBytes(recordFile, sBefore);
                };
                try { sFor = CatalogTickInstall.StayingFor(EntryId, sToken, library); }
                finally { CatalogTickInstall.ProofReadSeam = null; }
                File.WriteAllBytes(recordFile, sBefore);
                List<CatalogLeft> sNow = CatalogTickInstall.StayingFor(EntryId, sToken, library);
                check("catalog install: F-C36 R6 Show what stays binds the card's token to the read its list comes from: a card stale when clicked gets nothing though its state came back (" +
                      (sCard == null ? "no card" : sCard.State + " " + sCard.Reason) + "; " + (sBack ? "came back while read" : "not read") +
                      "; stale: " + (sFor == null ? "nothing" : said(sFor)) + "; now: " + (sNow == null ? "nothing" : said(sNow)) + ")",
                      sCard != null && sCard.State == CatalogUnfinishedState.Damaged && sFor == null && sNow != null &&
                      lists(sNow, HelperId + "\\animations.xml", CatalogLeftReason.ProvenInConflict));

                // ---- Q3: a folder at a stand-in's name blocks whatever it holds ------------------------------------------------------
                // A pet folder with no record and no stamp, beside a folder named as bl/c's record or as the conflict marker: empty,
                // then holding a note. Either way the folder is damaged by that name: KindOf, a plan that offers no set-aside of a
                // folder, and an uninstall that removes nothing (a populated one was listed only by what it held, and the pet was
                // then no catalog install at all).
                foreach (string standIn in new[] { CatalogTickInstall.UnreleasedRecordFileName, CatalogTickInstall.ConflictFileName })
                {
                    var wrong = new List<string>();
                    foreach (bool populated in new[] { false, true })
                    {
                        string shape = populated ? "holding a note" : "empty";
                        clear();
                        Directory.CreateDirectory(mainDir);
                        File.WriteAllBytes(mainFile, f.Main);
                        string folderAt = Path.Combine(mainDir, standIn);
                        string inside = Path.Combine(folderAt, "notes.txt");
                        Directory.CreateDirectory(folderAt);
                        if (populated) File.WriteAllText(inside, "the user's notes");
                        CatalogEntryKind kind = CatalogTickInstall.KindOf(EntryId, library);
                        if (kind.Kind != CatalogKind.Damaged) wrong.Add(shape + ": KindOf " + kind.Kind);
                        TickInstallPlan p = plan(f.Variant);
                        if (p.RecordProblem == null || p.SetAsideFile != null || p.Blocked.Count == 0)
                            wrong.Add(shape + ": plan " + (p.RecordProblem ?? "no problem") + ", setting aside " + (p.SetAsideFile ?? "nothing") + ", " + p.Blocked.Count + " blocked");
                        // Round 7 (Codex D's review of 9c5d28bb): said as a folder that occupies the name, never in the
                        // provenance words of the file the app reads by that name.
                        string occupied = "a folder or other item that is not a plain file occupies the name " + standIn + ", which the app keeps for ";
                        if (kind.Reason == null || kind.Reason.IndexOf(occupied, StringComparison.Ordinal) != 0) wrong.Add(shape + ": KindOf says " + (kind.Reason ?? "nothing"));
                        if (p.RecordProblem == null || p.RecordProblem.IndexOf(occupied, StringComparison.Ordinal) != 0) wrong.Add(shape + ": the plan says " + (p.RecordProblem ?? "nothing"));
                        TickInstallOutcome u = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                        if (!u.Damaged || u.NotCatalog || u.Removed.Count > 0) wrong.Add(shape + ": uninstall " + (u.NotCatalog ? "not a catalog install" : how(u)));
                        if (!File.Exists(mainFile) || !Directory.Exists(folderAt) || (populated && !File.Exists(inside))) wrong.Add(shape + ": a file was removed");
                    }
                    check("catalog install: F-C45 R6 a folder at the name " + standIn + " blocks as a stand-in, empty or holding files (" +
                          (wrong.Count == 0 ? "as designed" : string.Join("; ", wrong.ToArray())) + ")", wrong.Count == 0);
                }

                // ---- Q1.4: a folder named like a member's kept copy is a folder -------------------------------------------------------
                // A finished install with an empty folder named as KeepAs names a kept copy, beside the main file, and a kept copy
                // that is a file beside the helper's. The uninstall lists the folder as a folder and the file as your copy.
                reset();
                string keptFolder = Path.Combine(mainDir, "animations.xml.kept-1");
                string keptFile = Path.Combine(helperDir, "animations.xml.kept-1");
                Directory.CreateDirectory(keptFolder);
                File.WriteAllBytes(keptFile, f.Edited);
                TickInstallOutcome kOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                check("catalog install: F-C45 R6 a folder named like a member's kept copy is a folder, not your copy (" + how(kOut) + "; left: " + said(kOut.Left) + ")",
                      kOut.Complete && lists(kOut.Left, EntryId + "\\animations.xml.kept-1", CatalogLeftReason.Link) &&
                      !lists(kOut.Left, EntryId + "\\animations.xml.kept-1", CatalogLeftReason.YourCopy) &&
                      lists(kOut.Left, HelperId + "\\animations.xml.kept-1", CatalogLeftReason.YourCopy) &&
                      Directory.Exists(keptFolder) && File.Exists(keptFile));
                clear();
            }
            finally
            {
                CatalogTickInstall.ProofReadSeam = null;
                foreach (string link in junctions)
                    try { if (Directory.Exists(link)) Directory.Delete(link, false); } catch (Exception) { }
                try { if (Directory.Exists(outside)) Directory.Delete(outside, true); } catch (Exception) { }
            }
        }

        /// <summary>
        /// Round 7 of audit slice 5's catalog half (Codex D's review of 9c5d28bb; F1 to F4 verified by the lead): a set-aside
        /// stopped after its fresh record was written says so (F1); an uninstall's main file that stays is never said to
        /// have changed only because it stayed (F3); a cancel names a set-aside copy by the name it has (F4); a no to the
        /// set-aside of a record in conflict says it reads whole (b); and an intent that appears after a removal's survey
        /// stops it as a marker does (d). F2, (a) and (c) are read in round 6's D, Q3 and B legs. The folder a leg moves out
        /// of the library is removed by exact path when the round ends.
        /// </summary>
        private static void AuditSlice5Round7(Action<string, bool> check, RuleFixture f, Func<CatalogTickVariant, TickInstallPlan> plan,
            Func<TickInstallPlan, Dictionary<string, byte[]>, CatalogSeams, TickInstallOutcome> run, Func<string, CatalogSeams> faultAt,
            Action fresh, Action clear, Action reset)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string mainFile = Path.Combine(mainDir, "animations.xml");
            string helperFile = Path.Combine(library, HelperId, "animations.xml");
            string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            string conflictMarker = Path.Combine(mainDir, CatalogTickInstall.ConflictFileName);
            string outside = Path.Combine(Path.GetDirectoryName(library), "r7-outside-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Func<string, string> sha = delegate (string path) { return File.Exists(path) ? CompanionProvenance.HashFile(path) : "missing"; };
            Func<string, string> b64 = delegate (string path) { return File.Exists(path) ? Convert.ToBase64String(File.ReadAllBytes(path)) : "missing"; };
            Func<CatalogUnfinished> cardNow = delegate
            { return CatalogTickInstall.UnfinishedInstalls(library).Find(u => string.Equals(u.Id, EntryId, StringComparison.OrdinalIgnoreCase)); };
            Func<TickInstallOutcome, string> how = delegate (TickInstallOutcome o)
            { return o.Error ?? o.Refusal ?? (o.Damaged ? "damaged" : o.Complete ? "complete" : "not complete"); };
            try
            {
                Directory.CreateDirectory(outside);

                // ---- F1: a set-aside stopped after its fresh record was written says what it did ----------------------------
                // An installed companion whose record is damaged; the update's set-aside is agreed to. Right after the fresh
                // record is written, another program moves the entry's folder out of the library, so the app cannot open it
                // again. The answer says the record was copied and a fresh one written, names the copy as it was made, and says
                // what could not be checked; never that the record was not set aside.
                reset();
                File.WriteAllText(recordFile, "{ damaged");
                string damaged = b64(recordFile);
                string moved = Path.Combine(outside, "entry-moved");
                string moving = "not moved";
                CatalogTickInstall.SetAsideWrittenSeam = delegate (string entry)
                {
                    if (moving != "not moved") return;
                    try { Directory.Move(mainDir, moved); moving = "moved"; }
                    catch (Exception ex) { moving = "could not move: " + ex.Message; }
                };
                TickInstallPlan wPlan = plan(f.Variant);
                var wOut = new TickInstallOutcome();
                CatalogConsent wConsent;
                try { wConsent = CatalogTickInstall.Ask(ref wPlan, delegate { return plan(f.Variant); }, library, "Tick pet", delegate (string q) { return true; }, wOut); }
                finally { CatalogTickInstall.SetAsideWrittenSeam = null; }
                string wText = CatalogTickInstall.RefusalText("Tick pet", wOut);
                string wCopy = Path.Combine(moved, CatalogTickInstall.RecordFileName + ".damaged");
                string wFresh = Path.Combine(moved, CatalogTickInstall.RecordFileName);
                check("catalog install: F-C36 R7 a set-aside stopped after its fresh record was written says the fresh record was written and names the copy as it was made (" +
                      moving + "; " + how(wOut) + "; said: " + wText + ")",
                      moving == "moved" && wConsent == null &&
                      wText.IndexOf("The damaged record of “Tick pet” was copied as " + EntryId + "\\" + CatalogTickInstall.RecordFileName +
                          ".damaged and a fresh record was written; ", StringComparison.Ordinal) == 0 &&
                      wText.IndexOf("could not open " + EntryId + " again (", StringComparison.Ordinal) > 0 &&
                      wText.IndexOf("whether a conflict marker is still beside the record", StringComparison.Ordinal) > 0 &&
                      wText.IndexOf("not set aside", StringComparison.Ordinal) < 0 &&
                      b64(wCopy) == damaged && File.Exists(wFresh) && b64(wFresh) != damaged);
                // Round 8 (Codex D's review of 0d823e9e, F1): the answer says the boundary that holds, that the app stopped
                // before any companion file, never that nothing else was changed (the replace's intent removal is not checked).
                check("catalog install: F-C36 R8 a stopped set-aside says it stopped before installing or updating any companion file, not that nothing else changed (" +
                      wText + ")",
                      wText.EndsWith(". The app stopped there, before installing or updating any of the companion's files.", StringComparison.Ordinal) &&
                      wText.IndexOf("Nothing else was changed", StringComparison.Ordinal) < 0);
                // Round 8 (F1's fixture): the fresh record is read on its own, not only found to differ from the damaged bytes:
                // schema 3, this entry, a pending update (an installed companion was being updated), and nothing written.
                string wParsed;
                try
                {
                    var wRecord = (JsonObject)JsonNode.Parse(File.ReadAllText(wFresh));
                    var wPending = wRecord["pending"] as JsonObject;
                    var wWritten = wRecord["written"] as JsonArray;
                    wParsed = "schema " + (int?)wRecord["schema"] + ", entry " + (string)wRecord["entry"] + ", pending " +
                        (wPending == null ? "none" : (string)wPending["operation"]) + ", written " + (wWritten == null ? "none" : wWritten.Count.ToString());
                }
                catch (Exception ex) { wParsed = "not read: " + ex.GetType().Name + " " + ex.Message; }
                check("catalog install: F-C36 R8 the fresh record a stopped set-aside wrote reads as this entry's, with a pending update and nothing written (" + wParsed + ")",
                      wParsed == "schema 3, entry " + EntryId + ", pending update, written 0");

                // ---- F3: a main file that stays is not said to have changed because it stayed --------------------------------
                // An installed companion, uninstalled while another program holds its main file open (no sharing) through the
                // question and the removal, and lets it go right before the last look. The file is unchanged: the question and
                // the result say what is known (the app cannot show it wrote it as it is now; it is still there), and the list in
                // the same dialog says why (in use).
                reset();
                FileStream held = null;
                string asked = null;
                bool released = false;
                TickInstallOutcome sOut;
                try
                {
                    held = new FileStream(mainFile, FileMode.Open, FileAccess.Read, FileShare.None);
                    FileStream h = held;
                    sOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, delegate (string q) { if (asked == null) asked = q; return true; }, new CatalogSeams
                    {
                        Fault = delegate (string step)
                        {
                            if (released || step != "removal:main-check:" + EntryId) return;
                            released = true;
                            h.Dispose();
                        },
                    });
                }
                finally { if (held != null) held.Dispose(); }
                string sResult = CatalogTickInstall.ResultText("Tick pet", sOut, library);
                check("catalog install: F-C45 R7 an uninstall whose main file stays for another reason than a change says neither in its question nor in its result that it changed (" +
                      how(sOut) + "; asked: " + (asked ?? "nothing").Replace("\n", " ") + "; result: " + sResult.Replace("\n", " ") + ")",
                      asked != null && released && sOut.Complete && sOut.MainLeft && sOut.StillInstalled &&
                      asked.IndexOf("Uninstall “Tick pet”? The app cannot show it wrote its file as it is now, so ", StringComparison.Ordinal) == 0 &&
                      asked.IndexOf(EntryId + "\\animations.xml (in use by another program", StringComparison.Ordinal) > 0 &&
                      asked.IndexOf("changed since", StringComparison.Ordinal) < 0 &&
                      sResult.IndexOf("“Tick pet” is still installed: " + EntryId + "\\animations.xml is still there", StringComparison.Ordinal) == 0 &&
                      sResult.IndexOf("changed since", StringComparison.Ordinal) < 0 &&
                      sha(mainFile) == CompanionProvenance.HashBytes(f.Main));
                // Round 8 (Codex D's review of 0d823e9e): the same question says the main path is left alone, and makes no
                // promise that the companion stays in the Gallery, which lists no entry whose main path is not a file.
                check("catalog install: F-C45 R8 an uninstall whose main file stays says the app leaves that path where it is, never that the companion stays in your companions (" +
                      (asked ?? "nothing").Split('\n')[0] + ")",
                      asked != null &&
                      asked.IndexOf("so it leaves " + EntryId + "\\animations.xml where it is and removes only what it can show it wrote.", StringComparison.Ordinal) > 0 &&
                      asked.IndexOf("stays in your companions", StringComparison.Ordinal) < 0);

                // ---- F4: a cancel names a set-aside copy by the name it has ----------------------------------------------------
                // A first install stopped before its main file, its record damaged and then set aside by hand under the second
                // numbered name. The cancel removes nothing and names that copy, never the unnumbered name.
                clear();
                run(plan(f.Variant), f.Bytes, faultAt("write:" + EntryId));
                File.WriteAllText(recordFile, "{ damaged");
                fresh();
                File.Move(recordFile, recordFile + ".damaged-2");
                CatalogUnfinished nCard = cardNow();
                TickInstallOutcome nOut = CatalogTickInstall.Cancel(EntryId, nCard == null ? null : nCard.Token, library, null);
                string nText = CatalogTickInstall.CancelText(EntryId, nOut, library);
                check("catalog install: F-C36 R7 a cancel over a record set aside under a numbered name names that copy, not the unnumbered one (" +
                      (nCard == null ? "no card" : nCard.State.ToString()) + "; " + how(nOut) + "; said: " + nText.Split('\n')[0] + ")",
                      nCard != null && nCard.State == CatalogUnfinishedState.SetAside && nOut.Damaged && nOut.Removed.Count == 0 &&
                      nText.IndexOf("was set aside as " + EntryId + "\\" + CatalogTickInstall.RecordFileName + ".damaged-2,", StringComparison.Ordinal) > 0 &&
                      nText.IndexOf(CatalogTickInstall.RecordFileName + ".damaged,", StringComparison.Ordinal) < 0 &&
                      File.Exists(recordFile + ".damaged-2") && File.Exists(helperFile));

                // ---- (b): a no to the set-aside of a record in conflict says it reads whole ---------------------------------------
                // An installed companion with the conflict marker beside its record; the set-aside is declined. The answer
                // makes the question's distinction: the record reads whole, and it is in conflict; nothing is set aside.
                reset();
                File.WriteAllText(conflictMarker, "{ conflict }");
                TickInstallPlan dPlan = plan(f.Variant);
                var dOut = new TickInstallOutcome();
                CatalogConsent dConsent = CatalogTickInstall.Ask(ref dPlan, delegate { return plan(f.Variant); }, library, "Tick pet", delegate (string q) { return false; }, dOut);
                string dText = CatalogTickInstall.RefusalText("Tick pet", dOut);
                check("catalog install: F-C36 R7 a no to the set-aside of a record in conflict says it reads whole, not that it is damaged (" + dText + ")",
                      dConsent == null && dOut.SetAsideAs == null &&
                      dText.IndexOf("the record of what the app installed for Tick pet reads whole, but an interrupted replace left it in conflict, and you kept it", StringComparison.Ordinal) > 0 &&
                      dText.IndexOf("damaged", StringComparison.Ordinal) < 0 &&
                      File.Exists(conflictMarker) && !File.Exists(recordFile + ".damaged"));

                // ---- (d): an intent that appears after a removal's survey stops it -----------------------------------------------
                // As round 6's marker leg, with the other thing that puts a record in conflict: right after the survey classifies
                // the entry, another program leaves an unfinished replace's intent beside the record, whose bytes stay the same.
                clear();
                run(plan(f.Variant), f.Bytes, faultAt("write:" + EntryId));
                fresh();
                CatalogUnfinished iCard = cardNow();
                string iRecord = sha(recordFile);
                string intent = Path.Combine(mainDir, CatalogTickInstall.IntentFileName);
                bool iFired = false;
                TickInstallOutcome iOut = CatalogTickInstall.Cancel(EntryId, iCard == null ? null : iCard.Token, library, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (iFired || step != "survey:classified:" + EntryId) return;
                        iFired = true;
                        File.WriteAllText(intent, "{ an unfinished replace }");
                    },
                });
                check("catalog install: F-C36 R7 an unfinished replace's intent that appears after a removal's survey read the record stops it, though the record's bytes are the same (" +
                      (iCard == null ? "no card" : iCard.State + " " + iCard.Reason) + "; " + (iFired ? "intent left" : "no intent") + "; " + how(iOut) + ")",
                      iCard != null && iCard.State == CatalogUnfinishedState.Pending && iFired && !iOut.Complete && iOut.Removed.Count == 0 &&
                      iOut.Error != null && iOut.Error.IndexOf("a conflict marker or an unfinished replace appeared beside the record of " + EntryId, StringComparison.Ordinal) == 0 &&
                      File.Exists(helperFile) && sha(recordFile) == iRecord && File.Exists(intent));
                clear();
            }
            finally
            {
                CatalogTickInstall.SetAsideWrittenSeam = null;
                try { if (Directory.Exists(outside)) Directory.Delete(outside, true); } catch (Exception) { }
            }
        }

        /// <summary>Round 8 (Codex D's review of 0d823e9e): a stopped set-aside of a record that read whole in conflict is
        /// said as that (F1); a plain file at a stand-in's name that cannot be read is said as that read failure in KindOf,
        /// on its card, in the refusal and in Show what stays ((a)); and a conflict marker's set-aside copy is neither headed
        /// nor listed as a record (F4).</summary>
        private static void AuditSlice5Round8(Action<string, bool> check, RuleFixture f, Func<CatalogTickVariant, TickInstallPlan> plan,
            Func<TickInstallPlan, Dictionary<string, byte[]>, CatalogSeams, TickInstallOutcome> run, Func<string, CatalogSeams> faultAt,
            Action fresh, Action clear, Action reset)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            string conflictMarker = Path.Combine(mainDir, CatalogTickInstall.ConflictFileName);
            string outside = Path.Combine(Path.GetDirectoryName(library), "r8-outside-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Func<string, string> b64 = delegate (string path) { return File.Exists(path) ? Convert.ToBase64String(File.ReadAllBytes(path)) : "missing"; };
            Func<CatalogUnfinished> cardNow = delegate
            { return CatalogTickInstall.UnfinishedInstalls(library).Find(u => string.Equals(u.Id, EntryId, StringComparison.OrdinalIgnoreCase)); };
            Func<TickInstallOutcome, string> how = delegate (TickInstallOutcome o)
            { return o.Error ?? o.Refusal ?? (o.Damaged ? "damaged" : o.Complete ? "complete" : "not complete"); };
            try
            {
                Directory.CreateDirectory(outside);

                // ---- F1: a stopped set-aside of a record that read whole, in conflict -------------------------------------------
                // An installed companion with the conflict marker beside its whole record; the update's set-aside is agreed to,
                // and right after the fresh record is written another program moves the entry's folder out of the library. The
                // answer calls the record what the question called it, whole and in conflict, never damaged.
                reset();
                File.WriteAllText(conflictMarker, "{ conflict }");
                string whole = b64(recordFile);
                string moved = Path.Combine(outside, "entry-moved");
                string moving = "not moved";
                CatalogTickInstall.SetAsideWrittenSeam = delegate (string entry)
                {
                    if (moving != "not moved") return;
                    try { Directory.Move(mainDir, moved); moving = "moved"; }
                    catch (Exception ex) { moving = "could not move: " + ex.Message; }
                };
                TickInstallPlan cPlan = plan(f.Variant);
                var cOut = new TickInstallOutcome();
                CatalogConsent cConsent;
                bool cAsked = false;
                try { cConsent = CatalogTickInstall.Ask(ref cPlan, delegate { return plan(f.Variant); }, library, "Tick pet", delegate (string q) { cAsked = true; return true; }, cOut); }
                finally { CatalogTickInstall.SetAsideWrittenSeam = null; }
                string cText = CatalogTickInstall.RefusalText("Tick pet", cOut);
                check("catalog install: F-C36 R8 a stopped set-aside of a record that read whole in conflict says so, never that the record was damaged (" +
                      moving + "; " + how(cOut) + "; said: " + cText + ")",
                      moving == "moved" && cAsked && cConsent == null &&
                      cText.IndexOf("The record of what the app installed for “Tick pet”, which read whole but was in conflict, was copied as " + EntryId + "\\" +
                          CatalogTickInstall.RecordFileName + ".damaged and a fresh record was written; ", StringComparison.Ordinal) == 0 &&
                      cText.IndexOf("damaged record", StringComparison.Ordinal) < 0 &&
                      b64(Path.Combine(moved, CatalogTickInstall.RecordFileName + ".damaged")) == whole);

                // ---- (a): a plain file at a stand-in's name that cannot be read now ---------------------------------------------
                // Each name the app reads a record stand-in by, alone in the entry's folder as a plain file that another program
                // holds open with no sharing. KindOf, the unfinished card, the refusal of an install and Show what stays each say
                // the read failure the app observed, never the history the name would mean if the file could be read; the file
                // stays as it was.
                var aKind = new List<string>();
                var aCard = new List<string>();
                var aRefusal = new List<string>();
                var aStays = new List<string>();
                foreach (string name in new[] { CatalogTickInstall.UnreleasedRecordFileName, CatalogTickInstall.ConflictFileName })
                {
                    clear();
                    Directory.CreateDirectory(mainDir);
                    string path = Path.Combine(mainDir, name);
                    File.WriteAllText(path, "{ held open by another program }");
                    string before = b64(path);
                    string expected = "the app could not read the file at the name " + name + ": " + CatalogFiles.InUseReason;
                    CatalogEntryKind kind;
                    CatalogUnfinished card;
                    List<CatalogLeft> stays;
                    var aOut = new TickInstallOutcome();
                    CatalogConsent aConsent;
                    bool asked = false;
                    using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                    {
                        kind = CatalogTickInstall.KindOf(EntryId, library);
                        card = cardNow();
                        stays = card == null ? null : CatalogTickInstall.StayingFor(EntryId, card.Token, library);
                        TickInstallPlan aPlan = plan(f.Variant);
                        aConsent = CatalogTickInstall.Ask(ref aPlan, delegate { return plan(f.Variant); }, library, "Tick pet", delegate (string q) { asked = true; return true; }, aOut);
                    }
                    if (kind.Kind != CatalogKind.Damaged || kind.Reason != expected) aKind.Add(name + ": " + kind.Kind + " (" + kind.Reason + ")");
                    if (card == null || card.Reason != expected) aCard.Add(name + ": " + (card == null ? "no card" : card.State + " (" + card.Reason + ")"));
                    string refusal = CatalogTickInstall.RefusalText("Tick pet", aOut);
                    bool kept = b64(path) == before;
                    string expectedRefusal = "the app found no install record, and " + expected;
                    if (aConsent != null || asked || aOut.Refusal != expectedRefusal ||
                        !refusal.EndsWith(expectedRefusal + ".", StringComparison.Ordinal) || !kept)
                        aRefusal.Add(name + ": " + (asked ? "asked; " : "") + refusal + (kept ? "" : "; the file changed"));
                    string listed = stays == null ? "no list" : CatalogTickInstall.LeftList(stays);
                    string expectedList = "- " + EntryId + "\\" + name + " (could not be read: " + CatalogFiles.InUseReason + ")\n";
                    if (stays == null || stays.Count != 1 || !string.Equals(stays[0].Path, EntryId + "\\" + name, StringComparison.OrdinalIgnoreCase) ||
                        stays[0].Reason != CatalogLeftReason.Unreadable || stays[0].Detail != CatalogFiles.InUseReason || listed != expectedList)
                        aStays.Add(name + ": " + listed);
                }
                check("catalog install: F-C45 R8 a plain file at a stand-in name that cannot be read is that read failure in KindOf (" +
                      (aKind.Count == 0 ? "both names" : string.Join(" | ", aKind.ToArray())) + ")", aKind.Count == 0);
                check("catalog install: F-C45 R8 a plain file at a stand-in name that cannot be read is that read failure on its unfinished card (" +
                      (aCard.Count == 0 ? "both names" : string.Join(" | ", aCard.ToArray())) + ")", aCard.Count == 0);
                check("catalog install: F-C45 R8 a plain file at a stand-in name that cannot be read is that read failure in the refusal, which keeps it (" +
                      (aRefusal.Count == 0 ? "both names" : string.Join(" | ", aRefusal.ToArray())) + ")", aRefusal.Count == 0);
                check("catalog install: F-C45 R8 a plain file at a stand-in name that cannot be read is that read failure in Show what stays (" +
                      (aStays.Count == 0 ? "both names" : string.Join(" | ", aStays.ToArray())) + ")", aStays.Count == 0);

                // ---- F4: set-aside copies that are not all the record's ---------------------------------------------------------
                // A first install stopped before its main file, its record damaged and set aside by hand, with an archived
                // conflict marker beside the copy; then an archived conflict marker alone. A cancel removes nothing in either; its
                // heading says these files were set aside, never that the record was, and each copy is listed as what it is.
                clear();
                run(plan(f.Variant), f.Bytes, faultAt("write:" + EntryId));
                File.WriteAllText(recordFile, "{ damaged");
                fresh();
                File.Move(recordFile, recordFile + ".damaged");
                File.WriteAllText(conflictMarker + ".damaged", "{ an archived conflict marker }");
                CatalogUnfinished mCard = cardNow();
                TickInstallOutcome mOut = CatalogTickInstall.Cancel(EntryId, mCard == null ? null : mCard.Token, library, null);
                string mText = CatalogTickInstall.CancelText(EntryId, mOut, library);
                clear();
                Directory.CreateDirectory(mainDir);
                File.WriteAllText(conflictMarker + ".damaged", "{ an archived conflict marker }");
                CatalogUnfinished oCard = cardNow();
                List<CatalogLeft> oStays = oCard == null ? null : CatalogTickInstall.StayingFor(EntryId, oCard.Token, library);
                TickInstallOutcome oOut = CatalogTickInstall.Cancel(EntryId, oCard == null ? null : oCard.Token, library, null);
                string oText = CatalogTickInstall.CancelText(EntryId, oOut, library);
                bool oKept = File.Exists(conflictMarker + ".damaged");
                string recordCopy = EntryId + "\\" + CatalogTickInstall.RecordFileName + ".damaged";
                string markerCopy = EntryId + "\\" + CatalogTickInstall.ConflictFileName + ".damaged";
                string mHead = mText.Split('\n')[0], oHead = oText.Split('\n')[0];
                check("catalog install: F-C36 R8 a cancel over set-aside copies that are not all the record's says these files were set aside, not that the record was (" +
                      how(mOut) + ": " + mHead + " | " + how(oOut) + ": " + oHead + ")",
                      mOut.Damaged && mOut.Removed.Count == 0 && oOut.Damaged && oOut.Removed.Count == 0 && oKept &&
                      mHead.StartsWith("Nothing was removed. These files were set aside: ", StringComparison.Ordinal) &&
                      mHead.IndexOf(recordCopy + ",", StringComparison.Ordinal) > 0 && mHead.IndexOf(markerCopy + ",", StringComparison.Ordinal) > 0 &&
                      // Round 11 (cat10 R11-3): the companion named, with no download the app did not see.
                      oHead == "Nothing was removed. These files were set aside: " + markerCopy + ", and the app cannot tell which files it wrote for “" + EntryId + "”." &&
                      mText.IndexOf("The record of what the unfinished download", StringComparison.Ordinal) < 0 &&
                      oText.IndexOf("The record of what the unfinished download", StringComparison.Ordinal) < 0);
                string oListed = oStays == null ? "no list" : CatalogTickInstall.LeftList(oStays).Replace("\n", " ");
                check("catalog install: F-C36 R8 a conflict marker's set-aside copy is listed as a conflict marker, never as a record (cancel: " +
                      mText.Replace("\n", " ") + " | shown: " + oListed + ")",
                      mText.IndexOf("- " + markerCopy + " (a conflict marker the app set aside)\n", StringComparison.Ordinal) > 0 &&
                      mText.IndexOf("- " + recordCopy + " (a record the app set aside)\n", StringComparison.Ordinal) > 0 &&
                      oText.IndexOf("- " + markerCopy + " (a conflict marker the app set aside)\n", StringComparison.Ordinal) > 0 &&
                      oStays != null && oStays.Count == 1 && oStays[0].ToString() == markerCopy + " (a conflict marker the app set aside)");
                // Round 11 closing fix (lead row 507, F4): the mixed cancel's last sentence, whole. It names no download the app
                // did not see (R11-3); the copy alone ends the same way.
                string mLast = mText.Substring(mText.LastIndexOf('\n') + 1), oLast = oText.Substring(oText.LastIndexOf('\n') + 1);
                check("catalog install: R11 a cancel over set-aside copies that are not all the record's ends by the folders the app may have written, never a download's (" +
                      mLast + " | " + oLast + ")",
                      mLast == "Other folders the app may have written for it cannot be identified without its record." &&
                      oLast == "Other folders the app may have written for it cannot be identified without its record.");
                clear();
            }
            finally
            {
                CatalogTickInstall.SetAsideWrittenSeam = null;
                try { if (Directory.Exists(outside)) Directory.Delete(outside, true); } catch (Exception) { }
            }
        }

        /// <summary>Round 9 (Codex D's review of c9540453): a set-aside of a record that read whole in conflict that left its
        /// copy is said as that, with the boundary that holds (Q1); a later look at a listed stand-in decides what is said of
        /// it, gone or no longer a file (the observation fallback); and a folder at the main file's name with no written row
        /// is a folder the app did not write, never an interrupted write's file.</summary>
        private static void AuditSlice5Round9(Action<string, bool> check, RuleFixture f, Func<CatalogTickVariant, TickInstallPlan> plan,
            Action clear, Action reset)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string mainFile = Path.Combine(mainDir, "animations.xml");
            string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            string conflictMarker = Path.Combine(mainDir, CatalogTickInstall.ConflictFileName);
            Func<TickInstallOutcome, string> how = delegate (TickInstallOutcome o)
            { return o.Error ?? o.Refusal ?? (o.Damaged ? "damaged" : o.Complete ? "complete" : "not complete"); };
            try
            {
                // ---- Q1: a set-aside that left its copy, of a record that read whole in conflict -----------------------------
                // An installed companion with the conflict marker beside its whole record; the update's set-aside is agreed to,
                // and while the marker is held another program adds a space to the record. The fresh record is refused, the copy
                // stays, and the answer calls the record what the question called it, with the boundary that holds.
                reset();
                File.WriteAllText(conflictMarker, "{ conflict }");
                CatalogTickInstall.SetAsideHeldSeam = delegate (string entry) { File.AppendAllText(recordFile, " "); };
                TickInstallPlan bPlan = plan(f.Variant);
                var bOut = new TickInstallOutcome();
                CatalogConsent bConsent;
                try { bConsent = CatalogTickInstall.Ask(ref bPlan, delegate { return plan(f.Variant); }, library, "Tick pet", delegate (string q) { return true; }, bOut); }
                finally { CatalogTickInstall.SetAsideHeldSeam = null; }
                string bText = CatalogTickInstall.RefusalText("Tick pet", bOut);
                check("catalog install: F-C36 R9 a set-aside of a record that read whole in conflict that left its copy says what the question was about and only the boundary that holds (" +
                      how(bOut) + "; said: " + bText + ")",
                      bConsent == null && bOut.SetAsideAs == null && bOut.Refusal != null &&
                      bOut.SetAsideLeft == EntryId + "\\" + CatalogTickInstall.RecordFileName + ".damaged" &&
                      bText == "The record of what the app installed for “Tick pet”, which read whole but was in conflict, was copied, but " + bOut.Refusal +
                          ". The app stopped before installing or updating any of the companion's files." &&
                      File.Exists(recordFile + ".damaged"));

                // ---- the observation fallback: a later look at a listed stand-in ------------------------------------------------
                // Given deterministically: a look that finds the file gone, or no longer a file, after a listing found a plain
                // file. The reason says what the look found, never the history the name would mean; a look that hashed it
                // (the control) keeps that history.
                var gone = new CatalogFileObservation { State = CatalogFileState.Absent };
                var notAFile = new CatalogFileObservation { State = CatalogFileState.NotAFile, Reason = "a folder now" };
                var hashed = new CatalogFileObservation { State = CatalogFileState.Hashed, Hash = new string('a', 64) };
                var goneWrong = new List<string>();
                var notAFileWrong = new List<string>();
                foreach (string name in new[] { CatalogTickInstall.UnreleasedRecordFileName, CatalogTickInstall.ConflictFileName })
                {
                    string history = string.Equals(name, CatalogTickInstall.ConflictFileName, StringComparison.Ordinal)
                        ? ExpectedConflictProblem : ExpectedUnreleasedProblem;
                    string control = CatalogTickInstall.StandInProblem(name, true, hashed);
                    string saidGone = CatalogTickInstall.StandInProblem(name, true, gone);
                    if (control != history || saidGone != "the file at the name " + name + " was gone when the app looked at it again")
                        goneWrong.Add(name + ": " + saidGone + " (hashed: " + control + ")");
                    string saidNotAFile = CatalogTickInstall.StandInProblem(name, true, notAFile);
                    if (control != history || !saidNotAFile.StartsWith("a folder or other item that is not a plain file occupies the name " + name + ",", StringComparison.Ordinal) ||
                        saidNotAFile.IndexOf(history, StringComparison.Ordinal) >= 0)
                        notAFileWrong.Add(name + ": " + saidNotAFile + " (hashed: " + control + ")");
                }
                check("catalog install: F-C45 R9 a stand-in a later look found gone is said as gone, never with its name's history (" +
                      (goneWrong.Count == 0 ? "both names" : string.Join(" | ", goneWrong.ToArray())) + ")", goneWrong.Count == 0);
                check("catalog install: F-C45 R9 a stand-in a later look found no longer a file is said as what occupies the name, never with a file's history (" +
                      (notAFileWrong.Count == 0 ? "both names" : string.Join(" | ", notAFileWrong.ToArray())) + ")", notAFileWrong.Count == 0);

                // The same looks in the card and in Show what stays, over a lone plain catalog.pack.json: gone, the card says it
                // was not read and the list leaves it out; no longer a file, the list says what it is now. Unseamed, the list
                // keeps the name's history (the control).
                clear();
                Directory.CreateDirectory(mainDir);
                File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.UnreleasedRecordFileName), "{ \"schema\": 2 }");
                string loneShown = EntryId + "\\" + CatalogTickInstall.UnreleasedRecordFileName;
                List<CatalogLeft> asRead = CatalogTickInstall.Staying(EntryId, library);
                List<CatalogLeft> asGone, asNotAFile;
                CatalogUnfinished goneCard;
                CatalogTickInstall.StandInObserveSeam = delegate (string path) { return gone; };
                try
                {
                    asGone = CatalogTickInstall.Staying(EntryId, library);
                    goneCard = CatalogTickInstall.UnfinishedInstalls(library).Find(u => string.Equals(u.Id, EntryId, StringComparison.OrdinalIgnoreCase));
                }
                finally { CatalogTickInstall.StandInObserveSeam = null; }
                CatalogTickInstall.StandInObserveSeam = delegate (string path) { return notAFile; };
                try { asNotAFile = CatalogTickInstall.Staying(EntryId, library); }
                finally { CatalogTickInstall.StandInObserveSeam = null; }
                bool controlRight = asRead.Count == 1 && asRead[0].Reason == CatalogLeftReason.StandInWithoutRecord && asRead[0].Detail == CatalogTickInstall.UnreleasedRecordFileName;
                check("catalog install: F-C45 R9 Show what stays leaves out a stand-in a later look found gone (as read: " + CatalogTickInstall.LeftList(asRead).Replace("\n", " ") +
                      "; gone: " + CatalogTickInstall.LeftList(asGone).Replace("\n", " ") + ")",
                      controlRight && asGone.Count == 0);
                check("catalog install: F-C45 R9 Show what stays lists a stand-in a later look found no longer a file as what it is, never with a file's history (" +
                      CatalogTickInstall.LeftList(asNotAFile).Replace("\n", " ") + ")",
                      controlRight && asNotAFile.Count == 1 && string.Equals(asNotAFile[0].Path, loneShown, StringComparison.OrdinalIgnoreCase) &&
                      asNotAFile[0].Reason == CatalogLeftReason.Link);
                check("catalog install: F-C45 R9 the card of a stand-in a later look found gone says it was not read, never that it is damaged (" +
                      (goneCard == null ? "no card" : goneCard.State + " (" + goneCard.Reason + "); not read: " + goneCard.NotRead) + ")",
                      goneCard != null && goneCard.State == CatalogUnfinishedState.Damaged && goneCard.NotRead &&
                      goneCard.Reason == "the file at the name " + CatalogTickInstall.UnreleasedRecordFileName + " was gone when the app looked at it again");

                // ---- a folder at the main file's name, with no written row --------------------------------------------------------
                // The reviewer's shape: an installed companion's record rewritten to a pending update with every member planned
                // and no written row, and an ordinary empty folder where the main file was. The uninstall's question lists that
                // folder as a folder the app did not write, never as a file an interrupted write may have left; declined, it
                // changes nothing.
                reset();
                CatalogRecordRead dirRead = CatalogTickInstall.ReadRecord(EntryId, library);
                CatalogInstallRecord dirRecord = dirRead.Status == CatalogRecordStatus.Valid ? dirRead.Record : null;
                string dirAsked = null;
                TickInstallOutcome dirOut = null;
                if (dirRecord != null && dirRecord.Installed != null)
                {
                    dirRecord.Written.Clear();
                    dirRecord.Pending = new CatalogPending { Operation = "update" };
                    dirRecord.Pending.Planned.AddRange(dirRecord.Installed.Members);
                    File.WriteAllBytes(recordFile, CatalogTickInstall.Serialize(dirRecord));
                    File.Delete(mainFile);
                    Directory.CreateDirectory(mainFile);
                    dirOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, delegate (string q) { if (dirAsked == null) dirAsked = q; return false; }, null);
                }
                check("catalog install: F-C45 R9 a folder at the main file's name with no written row is listed as a folder the app did not write, never as an interrupted write (" +
                      (dirOut == null ? "not run" : how(dirOut)) + "; asked: " + (dirAsked ?? "nothing").Replace("\n", " ") + ")",
                      dirOut != null && dirAsked != null && !dirOut.Complete && Directory.Exists(mainFile) &&
                      dirAsked.IndexOf(EntryId + "\\animations.xml (a folder or a link, not a file the app wrote)", StringComparison.Ordinal) >= 0 &&
                      dirAsked.IndexOf(EntryId + "\\animations.xml (the app may have written it before an interruption", StringComparison.Ordinal) < 0);
                clear();
            }
            finally
            {
                CatalogTickInstall.SetAsideHeldSeam = null;
                CatalogTickInstall.StandInObserveSeam = null;
            }
        }

        /// <summary>Round 10 (Codex D's review of d937db83): no answer says nothing was changed or written once the same action
        /// wrote something, each read whole against words chosen here (R9-1); a record that could not be read, and a folder
        /// that could not be listed, are said as not read on the card, in the list and in the uninstall's answer; the
        /// planner explains a stand-in by its newest look; and Execute says a conflict marker the set-aside could not move as
        /// what happened then (Q2).</summary>
        private static void AuditSlice5Round10(Action<string, bool> check, RuleFixture f, Func<CatalogTickVariant, TickInstallPlan> plan,
            Action clear, Action reset)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string mainFile = Path.Combine(mainDir, "animations.xml");
            string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            string conflictMarker = Path.Combine(mainDir, CatalogTickInstall.ConflictFileName);
            Func<string, string> b64 = delegate (string path) { return File.Exists(path) ? Convert.ToBase64String(File.ReadAllBytes(path)) : "missing"; };
            Func<TickInstallOutcome, string> how = delegate (TickInstallOutcome o)
            { return o.Error ?? o.Refusal ?? (o.Damaged ? "damaged" : o.Complete ? "complete" : "not complete"); };
            Func<CatalogUnfinished> cardNow = delegate
            { return CatalogTickInstall.UnfinishedInstalls(library).Find(u => string.Equals(u.Id, EntryId, StringComparison.OrdinalIgnoreCase)); };
            // Round 11 (cat10 R11-5): words chosen here, never the production constant the answers are built from.
            const string inUse = "in use by another program; try again when it is closed";
            FileStream held = null;
            try
            {
                // ---- a record that could not be read: the refusal, the uninstall's answer, the card and its list --------------
                // An installed companion whose record another program holds open with no sharing. A download is refused with
                // the read failure and nothing about what was not changed; an uninstall says the record could not be read,
                // never that it is damaged. Then, its main file gone, the card says the app cannot tell what it installed, and
                // Show what stays lists the record as a file that could not be read.
                reset();
                var nOut = new TickInstallOutcome();
                CatalogConsent nConsent;
                bool nAsked = false;
                TickInstallOutcome nUninstall;
                held = new FileStream(recordFile, FileMode.Open, FileAccess.Read, FileShare.None);
                try
                {
                    TickInstallPlan nPlan = plan(f.Variant);
                    nConsent = CatalogTickInstall.Ask(ref nPlan, delegate { return plan(f.Variant); }, library, "Tick pet",
                        delegate (string q) { nAsked = true; return true; }, nOut);
                    nUninstall = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, delegate (string q) { return true; }, null);
                }
                finally { held.Dispose(); held = null; }
                string nText = CatalogTickInstall.RefusalText("Tick pet", nOut);
                check("catalog install: R10 a download refused because the record could not be read says only that it did not install the companion's files, never that nothing was changed (" +
                      nText + ")",
                      nConsent == null && !nAsked &&
                      nText == "The app did not install or update any of the companion's files: the record of what the app installed for Tick pet could not be read (" + inUse + ").");
                string nResult = CatalogTickInstall.ResultText("Tick pet", nUninstall, library);
                string nStatus = CatalogTickInstall.StatusText("Tick pet", nUninstall);
                check("catalog install: F-C45 R10 an uninstall of a companion whose record could not be read says that read failure, never that the record is damaged (" +
                      nResult.Split('\n')[0] + ")",
                      nUninstall.Damaged && nUninstall.Removed.Count == 0 &&
                      nResult.Split('\n')[0] == "“Tick pet” was not uninstalled. The record of what the app installed for it could not be read (" + inUse +
                          "), so the app cannot tell which of its files it wrote, and removes none of them." &&
                      nResult.IndexOf("damaged", StringComparison.Ordinal) < 0 && File.Exists(mainFile));
                check("catalog install: F-C45 R10 the status line of an uninstall whose record could not be read says that read failure, never that the record is damaged (" +
                      nStatus + ")",
                      nStatus == "“Tick pet” was not uninstalled: its record could not be read (" + inUse + "). Nothing was removed.");

                File.Delete(mainFile);
                CatalogUnfinished nCard;
                List<CatalogLeft> nStays;
                held = new FileStream(recordFile, FileMode.Open, FileAccess.Read, FileShare.None);
                try
                {
                    nCard = cardNow();
                    nStays = nCard == null ? null : CatalogTickInstall.StayingFor(EntryId, nCard.Token, library);
                }
                finally { held.Dispose(); held = null; }
                check("catalog install: F-C45 R10 the card of a companion whose record could not be read says it was not read, never that it is damaged (" +
                      (nCard == null ? "no card" : nCard.State + " (" + nCard.Reason + "); not read: " + nCard.NotRead) + ")",
                      nCard != null && nCard.State == CatalogUnfinishedState.Damaged && nCard.NotRead && nCard.Reason == inUse);
                string nListed = nStays == null ? "no list" : CatalogTickInstall.LeftList(nStays);
                check("catalog install: F-C45 R10 Show what stays lists a record that could not be read as that read failure, never as damaged (" +
                      nListed.Replace("\n", " ") + ")",
                      nStays != null && nListed.IndexOf("- " + EntryId + "\\catalog.install.json (could not be read: " + inUse + ")\n", StringComparison.Ordinal) >= 0 &&
                      nListed.IndexOf("damaged", StringComparison.Ordinal) < 0);

                // ---- a folder that could not be listed: the card --------------------------------------------------------------
                // An entry folder with no record and no main file, which this user may not list. The card says the app cannot
                // tell what it installed, never that a record is damaged.
                clear();
                Directory.CreateDirectory(mainDir);
                var listDeny = new System.Security.AccessControl.FileSystemAccessRule(
                    System.Security.Principal.WindowsIdentity.GetCurrent().User,
                    System.Security.AccessControl.FileSystemRights.ListDirectory,
                    System.Security.AccessControl.InheritanceFlags.None,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Deny);
                CatalogUnfinished lCard;
                bool denied = false;
                try
                {
                    var info = new DirectoryInfo(mainDir);
                    System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(info);
                    acl.AddAccessRule(listDeny);
                    FileSystemAclExtensions.SetAccessControl(info, acl);
                    denied = true;
                    lCard = cardNow();
                }
                finally
                {
                    if (denied)
                    {
                        var info = new DirectoryInfo(mainDir);
                        System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(info);
                        acl.RemoveAccessRule(listDeny);
                        FileSystemAclExtensions.SetAccessControl(info, acl);
                    }
                }
                check("catalog install: F-C45 R10 the card of a folder that could not be listed says it was not read, never that a record is damaged (" +
                      (lCard == null ? "no card" : lCard.State + " (" + lCard.Reason + "); not read: " + lCard.NotRead) + ")",
                      denied && lCard != null && lCard.State == CatalogUnfinishedState.Damaged && lCard.NotRead && lCard.Reason == "its folder could not be listed");

                // ---- an error after a set-aside ---------------------------------------------------------------------------------
                // A damaged record is set aside and the replace agreed to; between Execute's plan and its record check another
                // program appends to the fresh record. The error says what stopped and only that the app had not written the
                // companion's files, never that nothing was written (the copy and the fresh record were); the copy holds the
                // damaged record.
                reset();
                File.WriteAllText(recordFile, "{ damaged one");
                string eMainBefore = b64(mainFile);
                TickInstallPlan ePlan = plan(f.Variant);
                var eAsk = new TickInstallOutcome();
                CatalogConsent eConsent = CatalogTickInstall.Ask(ref ePlan, delegate { return plan(f.Variant); }, library, "Tick pet", delegate (string q) { return true; }, eAsk);
                // The record's bytes before and after the append, read by the fixture that makes the change.
                string eBefore = null, eAfter = null;
                TickInstallOutcome eRun = eConsent == null ? null : CatalogTickInstall.Execute(ePlan, f.Bytes, eConsent, library, f.Bundled, new CatalogSeams
                {
                    Fault = delegate (string step)
                    {
                        if (step != "execute:check:" + EntryId) return;
                        eBefore = CompanionProvenance.HashBytes(File.ReadAllBytes(recordFile));
                        File.AppendAllText(recordFile, " ");
                        eAfter = CompanionProvenance.HashBytes(File.ReadAllBytes(recordFile));
                    },
                }, eAsk);
                string eError = eRun == null ? "no consent: " + (eAsk.Refusal ?? "") : eRun.Error ?? "no error: " + how(eRun);
                // Round 11 (cat10 R11-5), closing fix F3: the whole answer and the status line the pane shows for an error, read
                // from the formatter the pane's ReportUnfinished calls (CatalogTickInstall.UnfinishedText), and the set-aside
                // sentence before it, each against words chosen here, the hashes from the bytes the fixture changed.
                string eStatus = "no error";
                string eShown = eRun == null || eRun.Error == null ? eError : CatalogTickInstall.UnfinishedText("Tick pet", eRun, false, out eStatus);
                string ePrefix = eRun == null ? "no run" : CatalogTickInstall.SetAsideSentence("Tick pet", eRun);
                string eWhole = eBefore == null || eAfter == null ? "no change was made" :
                    "The damaged record of “Tick pet” was set aside as " + EntryId + "\\catalog.install.json.damaged. Couldn't finish downloading " +
                    "Tick pet: the record of what the app installed changed while this was under way (sha256 " + eBefore.Substring(0, 12) + "..., now sha256 " +
                    eAfter.Substring(0, 12) + "...), so the app stopped before writing any of the companion's files. Download again to retry: the app checks the companion library again after the files download and pass validation.";
                check("catalog install: R10 an error after a set-aside says only that the app stopped before writing the companion's files, never that nothing was written (" +
                      eShown + " | prefix: " + ePrefix + ")",
                      eRun != null && !eRun.Complete && eBefore != null && eAfter != null &&
                      eShown == eWhole && eStatus == eWhole &&
                      ePrefix == "The damaged record of “Tick pet” was set aside as " + EntryId + "\\catalog.install.json.damaged. " &&
                      File.ReadAllText(recordFile + ".damaged") == "{ damaged one" && b64(mainFile) == eMainBefore);

                // ---- the planner's look at a stand-in listed as a folder -------------------------------------------------------
                // A folder at catalog.pack.json, no record. The planner's look, given deterministically, decides what is said:
                // gone, it is gone and no set-aside is offered; a file now, the file the name means, offered for the set-aside;
                // unreadable, that read failure. Unseamed (the control), the folder occupies the name.
                clear();
                Directory.CreateDirectory(Path.Combine(mainDir, CatalogTickInstall.UnreleasedRecordFileName));
                TickInstallPlan pControl = plan(f.Variant);
                TickInstallPlan pGone, pFile, pUnread;
                var pGoneOut = new TickInstallOutcome();
                bool pGoneAsked = false;
                CatalogTickInstall.StandInObserveSeam = delegate (string path) { return new CatalogFileObservation { State = CatalogFileState.Absent }; };
                try
                {
                    pGone = plan(f.Variant);
                    TickInstallPlan asked = plan(f.Variant);
                    CatalogTickInstall.Ask(ref asked, delegate { return plan(f.Variant); }, library, "Tick pet", delegate (string q) { pGoneAsked = true; return true; }, pGoneOut);
                }
                finally { CatalogTickInstall.StandInObserveSeam = null; }
                CatalogTickInstall.StandInObserveSeam = delegate (string path) { return new CatalogFileObservation { State = CatalogFileState.Hashed, Hash = new string('a', 64) }; };
                try { pFile = plan(f.Variant); }
                finally { CatalogTickInstall.StandInObserveSeam = null; }
                CatalogTickInstall.StandInObserveSeam = delegate (string path) { return new CatalogFileObservation { State = CatalogFileState.Unreadable, Reason = "R" }; };
                try { pUnread = plan(f.Variant); }
                finally { CatalogTickInstall.StandInObserveSeam = null; }
                check("catalog install: F-C45 R10 WITNESS a stand-in name listed as a folder that the planner's look also finds no file is said as occupied, with no set-aside (" +
                      (pControl.RecordProblem ?? "no problem") + ")",
                      pControl.RecordProblem != null && pControl.SetAsideFile == null &&
                      pControl.RecordProblem.StartsWith("a folder or other item that is not a plain file occupies the name catalog.pack.json,", StringComparison.Ordinal));
                check("catalog install: F-C45 R10 a stand-in name listed as a folder and gone at the planner's look is said as gone, and offers no set-aside (" +
                      (pGone.RecordProblem ?? "no problem") + "; asked: " + pGoneAsked + ")",
                      pGone.SetAsideFile == null && !pGoneAsked && pGoneOut.Refusal != null &&
                      pGone.RecordProblem == "the folder or other item at the name catalog.pack.json was gone when the app looked at it again");
                check("catalog install: F-C45 R10 a stand-in name listed as a folder that is a file at the planner's look is said as that file, the one the set-aside is offered for (" +
                      (pFile.RecordProblem ?? "no problem") + "; set aside: " + (pFile.SetAsideFile ?? "nothing") + ")",
                      pFile.SetAsideFile == "catalog.pack.json" && pFile.RecordProblem == "it was written by an unreleased build");
                check("catalog install: F-C45 R10 a stand-in name listed as a folder that the planner's look could not read is said as that read failure (" +
                      (pUnread.RecordProblem ?? "no problem") + ")",
                      pUnread.SetAsideFile == null && pUnread.RecordProblem == "the app could not read what is at the name catalog.pack.json: R");
                clear();
            }
            finally
            {
                if (held != null) held.Dispose();
                CatalogTickInstall.StandInObserveSeam = null;
            }
        }

        /// <summary>
        /// Round 11 (cat10, lead row 489; the last catalog round): a set-aside's answer says what happened to the record the
        /// question was about (R11-1); a replace that happened is said as one (R11-2); a card or a cancel built from archives
        /// alone tells no history the app did not observe (R11-3); and "damaged" is said only of a record the app read and
        /// found damaged (R11-4). Every answer is compared whole with words chosen here; the disk is checked beside it.
        /// </summary>
        private static void AuditSlice5Round11(Action<string, bool> check, RuleFixture f, Func<CatalogTickVariant, TickInstallPlan> plan,
            Action clear, Action reset)
        {
            string library = f.Library;
            string mainDir = Path.Combine(library, EntryId);
            string mainFile = Path.Combine(mainDir, "animations.xml");
            string recordFile = Path.Combine(mainDir, CatalogTickInstall.RecordFileName);
            string conflictMarker = Path.Combine(mainDir, CatalogTickInstall.ConflictFileName);
            Func<string, string> b64 = delegate (string path) { return File.Exists(path) ? Convert.ToBase64String(File.ReadAllBytes(path)) : "missing"; };
            Func<string, bool> yes = delegate (string q) { return true; };
            Func<CatalogUnfinished> cardNow = delegate
            { return CatalogTickInstall.UnfinishedInstalls(library).Find(u => string.Equals(u.Id, EntryId, StringComparison.OrdinalIgnoreCase)); };
            Func<TickInstallOutcome> cancelNow = delegate
            { return CatalogTickInstall.Cancel(EntryId, CatalogTickInstall.CardToken(EntryId, library), library, null); };
            Func<string, string> oneLine = delegate (string s) { return s.Replace("\n", " | "); };
            const string inUse = "in use by another program; try again when it is closed";
            var listDeny = new System.Security.AccessControl.FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User,
                System.Security.AccessControl.FileSystemRights.ListDirectory,
                System.Security.AccessControl.InheritanceFlags.None,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Deny);
            FileStream held = null;
            bool denied = false;
            try
            {
                // ---- R11-1: a recovery before the question, then a record repaired while it is open -----------------------------
                // A replace of the record displaced another writer's record and stopped before it settled: planning keeps the
                // displaced bytes as catalog.install.json.kept-1 and marks the conflict (Reconcile, in this same action), and the
                // set-aside is asked. While the question is open the conflict marker is removed, and the yes finds the record
                // repaired. The answer names the selected record and says it was not set aside, never "nothing was set aside";
                // the record and the kept copy planning made stay as they are.
                reset();
                byte[] kBefore = File.ReadAllBytes(recordFile);
                byte[] kOther = new UTF8Encoding(false).GetBytes(new UTF8Encoding(false).GetString(kBefore) + " ");
                CatalogTickInstall.Execute(plan(f.Second), f.Release2, CatalogConsent.None, library, f.Bundled, new CatalogSeams
                {
                    RecordRace = delegate (string target) { File.WriteAllBytes(target, kOther); },
                    Fault = delegate (string step) { if (step == "replace:after:" + CatalogTickInstall.RecordFileName) throw new IOException("injected crash"); },
                });
                CatalogTickInstall.ResetForSelfTest();
                byte[] kCanonical = File.ReadAllBytes(recordFile);
                TickInstallPlan kPlan = plan(f.Variant);
                bool kRecovered = File.Exists(recordFile + ".kept-1") && File.Exists(conflictMarker);
                var kOut = new TickInstallOutcome();
                bool kAsked = false;
                CatalogConsent kConsent = CatalogTickInstall.Ask(ref kPlan, delegate { return plan(f.Variant); }, library, "Tick pet",
                    delegate (string q) { kAsked = true; File.Delete(conflictMarker); return true; }, kOut);
                string kText = CatalogTickInstall.RefusalText("Tick pet", kOut);
                check("catalog install: R11 a set-aside whose record was repaired after planning's own recovery names that record and says it was not set aside, never that nothing was set aside (" +
                      kText + ")",
                      kRecovered && kAsked && kConsent == null && kOut.SetAsideAs == null && kOut.SetAsideLeft == null &&
                      kText == "The app did not install or update any of the companion's files: the record of what the app installed for Tick pet was " +
                          "repaired while you were deciding, so it was not set aside; try again." &&
                      b64(recordFile) == Convert.ToBase64String(kCanonical) && b64(recordFile + ".kept-1") == Convert.ToBase64String(kOther) &&
                      !File.Exists(recordFile + ".damaged"));

                // ---- R11-2: a replace that happened and displaced another writer's bytes --------------------------------------
                // A damaged record is set aside; at the replace itself another program writes the record. The fresh record is
                // written and the other writer's bytes are kept (catalog.install.json.kept-1); the entry is in conflict. The answer
                // says the record was copied and a fresh record written, the guard's reason with the conflict, and where the app
                // stopped; never that it could not be replaced or was not set aside.
                reset();
                File.WriteAllText(recordFile, "{ damaged one");
                byte[] xOther = new UTF8Encoding(false).GetBytes("{ another writer's record }");
                TickInstallPlan xPlan = plan(f.Variant);
                var xOut = new TickInstallOutcome();
                CatalogConsent xConsent;
                CatalogTickInstall.SetAsideSeams = new CatalogSeams { RecordRace = delegate (string target) { File.WriteAllBytes(target, xOther); } };
                try { xConsent = CatalogTickInstall.Ask(ref xPlan, delegate { return plan(f.Variant); }, library, "Tick pet", yes, xOut); }
                finally { CatalogTickInstall.SetAsideSeams = null; }
                string xText = CatalogTickInstall.RefusalText("Tick pet", xOut);
                CatalogRecordRead xRead = CatalogTickInstall.ReadRecord(EntryId, library);
                bool xReached = xConsent == null && xOut.SetAsideAs == EntryId + "\\" + CatalogTickInstall.RecordFileName + ".damaged" && xOut.SetAsideStopped &&
                    xOut.SetAsideLeft == null;
                check("catalog install: R11 a set-aside whose fresh record displaced another writer's record is said as done, with the copy's name (" +
                      (xOut.SetAsideAs ?? "not set aside") + "; stopped: " + xOut.SetAsideStopped + "; " + (xOut.Refusal ?? "no refusal") + ")",
                      xReached && File.ReadAllText(recordFile + ".damaged") == "{ damaged one" &&
                      b64(recordFile + ".kept-1") == Convert.ToBase64String(xOther) && File.Exists(conflictMarker) &&
                      xRead.Status == CatalogRecordStatus.Valid && xRead.Record.Pending != null && xRead.Record.Written.Count == 0);
                bool xShaped = xReached &&
                    xText.StartsWith("The damaged record of “Tick pet” was copied as " + EntryId + "\\catalog.install.json.damaged and a fresh record was written; ", StringComparison.Ordinal) &&
                    xText.EndsWith(". The app stopped there, before installing or updating any of the companion's files.", StringComparison.Ordinal);
                check("catalog install: R11 a set-aside whose fresh record displaced another writer's record says the record was replaced and the entry is in conflict, never that it could not be replaced (" +
                      xText + ")",
                      !xShaped ||
                      xText == "The damaged record of “Tick pet” was copied as " + EntryId + "\\catalog.install.json.damaged and a fresh record was written; " +
                          "the record was replaced and its backup was kept (Done (the replaced bytes were kept as " +
                          "catalog.install.json.kept-1)); the entry is in conflict. The app stopped there, before installing or updating any of the companion's files.");

                // A backup left by an interrupted replace does not establish whether the replace happened.
                reset();
                File.WriteAllText(recordFile, "{ original damage");
                TickInstallPlan interruptedPlan = plan(f.Variant);
                var interruptedOut = new TickInstallOutcome();
                string interruptedBackup = null;
                CatalogTickInstall.SetAsideSeams = new CatalogSeams { RecordRace = delegate (string target)
                {
                    var intent = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(mainDir, CatalogTickInstall.IntentFileName)));
                    interruptedBackup = Path.Combine(mainDir, intent["backup"].GetValue<string>());
                    File.Copy(target, interruptedBackup);
                    throw new IOException("interrupted replace");
                } };
                try { CatalogTickInstall.Ask(ref interruptedPlan, delegate { return plan(f.Variant); }, library, "Tick pet", yes, interruptedOut); }
                finally { CatalogTickInstall.SetAsideSeams = null; }
                string interruptedText = CatalogTickInstall.RefusalText("Tick pet", interruptedOut);
                check("catalog-followups: an interrupted replace with a backup reports that its result is unknown (" + interruptedText + ")",
                      !interruptedOut.SetAsideStopped && interruptedOut.SetAsideLeft == EntryId + "\\catalog.install.json.damaged" &&
                      interruptedBackup != null && File.Exists(interruptedBackup) && File.ReadAllText(recordFile) == "{ original damage" &&
                      File.ReadAllText(recordFile + ".damaged") == "{ original damage" && File.Exists(conflictMarker) &&
                      interruptedText.Contains("the app could not confirm whether the record was replaced") &&
                      interruptedText.Contains("replacement was interrupted") && interruptedText.Contains("a backup was found as") &&
                      !interruptedText.Contains("could not be replaced") && !interruptedText.Contains("was not set aside"));

                // A non-file at the backup name does not establish that a backup file exists.
                reset();
                File.WriteAllText(recordFile, "{ original damage");
                TickInstallPlan unknownBackupPlan = plan(f.Variant);
                var unknownBackupOut = new TickInstallOutcome();
                string unknownBackupName = null;
                CatalogTickInstall.SetAsideSeams = new CatalogSeams { RecordRace = delegate (string target)
                {
                    var intent = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(mainDir, CatalogTickInstall.IntentFileName)));
                    unknownBackupName = intent["backup"].GetValue<string>();
                    Directory.CreateDirectory(Path.Combine(mainDir, unknownBackupName));
                    throw new IOException("interrupted replace");
                } };
                try { CatalogTickInstall.Ask(ref unknownBackupPlan, delegate { return plan(f.Variant); }, library, "Tick pet", yes, unknownBackupOut); }
                finally { CatalogTickInstall.SetAsideSeams = null; }
                string unknownBackupText = CatalogTickInstall.RefusalText("Tick pet", unknownBackupOut);
                check("catalog-followups: an unverified backup name is reported without claiming a backup file (" + unknownBackupText + ")",
                      unknownBackupName != null && Directory.Exists(Path.Combine(mainDir, unknownBackupName)) && File.Exists(conflictMarker) &&
                      File.ReadAllText(recordFile) == "{ original damage" && File.ReadAllText(recordFile + ".damaged") == "{ original damage" &&
                      unknownBackupText.Contains("the app could not verify a backup at " + unknownBackupName + ")") &&
                      !unknownBackupText.Contains("a backup was found as"));

                // The replacement can finish and its read-back fail without anyone having written different bytes.
                reset();
                File.WriteAllText(recordFile, "{ original damage");
                TickInstallPlan unverifiedPlan = plan(f.Variant);
                var unverifiedOut = new TickInstallOutcome();
                CatalogTickInstall.SetAsideSeams = new CatalogSeams { Fault = delegate (string step)
                {
                    if (step == "replace:after:" + CatalogTickInstall.RecordFileName)
                        held = new FileStream(recordFile, FileMode.Open, FileAccess.Read, FileShare.None);
                } };
                try { CatalogTickInstall.Ask(ref unverifiedPlan, delegate { return plan(f.Variant); }, library, "Tick pet", yes, unverifiedOut); }
                finally
                {
                    CatalogTickInstall.SetAsideSeams = null;
                    if (held != null) { held.Dispose(); held = null; }
                }
                string unverifiedText = CatalogTickInstall.RefusalText("Tick pet", unverifiedOut);
                check("catalog-followups: a finished replace with an unreadable result reports verification failure (" + unverifiedText + ")",
                      unverifiedOut.SetAsideStopped && unverifiedOut.SetAsideAs == EntryId + "\\catalog.install.json.damaged" &&
                      File.ReadAllText(recordFile + ".damaged") == "{ original damage" &&
                      File.Exists(recordFile + ".kept-1") && File.ReadAllText(recordFile + ".kept-1") == "{ original damage" &&
                      CatalogTickInstall.ReadRecord(EntryId, library).Status == CatalogRecordStatus.Valid && File.Exists(conflictMarker) &&
                      unverifiedText.Contains("the record was replaced, but the app could not verify the result") &&
                      !unverifiedText.Contains("another writer"));

                // A readable valid record replaced the fresh bytes after the write and before the guard read them back.
                reset();
                byte[] otherRecord = File.ReadAllBytes(recordFile);
                File.WriteAllText(recordFile, "{ original damage");
                TickInstallPlan mismatchPlan = plan(f.Variant);
                var mismatchOut = new TickInstallOutcome();
                bool sawFreshRecord = false;
                CatalogTickInstall.SetAsideSeams = new CatalogSeams { Fault = delegate (string step)
                {
                    if (step != "replace:after:" + CatalogTickInstall.RecordFileName) return;
                    var intent = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(mainDir, CatalogTickInstall.IntentFileName)));
                    string intendedHash = intent["newSha256"].GetValue<string>();
                    sawFreshRecord = CompanionProvenance.HashBytes(File.ReadAllBytes(recordFile)) == intendedHash &&
                        CompanionProvenance.HashBytes(otherRecord) != intendedHash;
                    File.WriteAllBytes(recordFile, otherRecord);
                } };
                CatalogConsent mismatchConsent;
                try { mismatchConsent = CatalogTickInstall.Ask(ref mismatchPlan, delegate { return plan(f.Variant); }, library, "Tick pet", yes, mismatchOut); }
                finally { CatalogTickInstall.SetAsideSeams = null; }
                string mismatchText = CatalogTickInstall.RefusalText("Tick pet", mismatchOut);
                check("catalog-followups: a replacement that reads back as different readable bytes reports verification failure (" + mismatchText + ")",
                      sawFreshRecord && mismatchConsent == null && b64(recordFile) == Convert.ToBase64String(otherRecord) &&
                      mismatchText.Contains("the record was replaced, but the app could not verify the result (") &&
                      mismatchText.Contains("catalog.install.json does not read back as the bytes written"));

                var backupProblems = new List<string>();
                foreach (bool holdBackup in new[] { false, true })
                {
                    reset();
                    const string originalDamage = "{ original damage";
                    File.WriteAllText(recordFile, originalDamage);
                    TickInstallPlan backupPlan = plan(f.Variant);
                    var backupOut = new TickInstallOutcome();
                    string backupPath = null;
                    string writtenSha = null;
                    CatalogTickInstall.SetAsideSeams = new CatalogSeams { Fault = delegate (string step)
                    {
                        if (step != "replace:after:" + CatalogTickInstall.RecordFileName) return;
                        var intent = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(mainDir, CatalogTickInstall.IntentFileName)));
                        backupPath = Path.Combine(mainDir, intent["backup"].GetValue<string>());
                        writtenSha = intent["newSha256"].GetValue<string>();
                        if (holdBackup) held = new FileStream(backupPath, FileMode.Open, FileAccess.Read, FileShare.None);
                        else File.Delete(backupPath);
                    } };
                    try { CatalogTickInstall.Ask(ref backupPlan, delegate { return plan(f.Variant); }, library, "Tick pet", yes, backupOut); }
                    finally
                    {
                        CatalogTickInstall.SetAsideSeams = null;
                        if (held != null) { held.Dispose(); held = null; }
                    }
                    string answer = CatalogTickInstall.RefusalText("Tick pet", backupOut);
                    string detail = holdBackup ? "the bytes it replaced could not be accounted for" : "the bytes it replaced could not be found";
                    bool backupAsExpected = backupPath != null && (holdBackup
                        ? File.Exists(backupPath) && File.ReadAllText(backupPath) == originalDamage
                        : !File.Exists(backupPath));
                    if (!backupAsExpected || !backupOut.SetAsideStopped || !File.Exists(conflictMarker) ||
                        File.ReadAllText(recordFile + ".damaged") != originalDamage ||
                        writtenSha != CompanionProvenance.HashBytes(File.ReadAllBytes(recordFile)) ||
                        !answer.Contains("the app verified the new record, but could not account for the earlier version (") ||
                        !answer.Contains(detail) || !answer.Contains(Path.GetFileName(backupPath)) ||
                        !answer.Contains("the entry is in conflict"))
                        backupProblems.Add((holdBackup ? "held: " : "missing: ") + answer);
                }
                check("catalog-followups: a verified replacement distinguishes an unaccounted earlier version (" +
                      string.Join(" | ", backupProblems.ToArray()) + ")", backupProblems.Count == 0);

                clear();
                Directory.CreateDirectory(mainDir);
                var conflictTombstone = new CatalogInstallRecord { Entry = EntryId };
                conflictTombstone.Released.Add(HelperId);
                byte[] tombstoneBytes = CatalogTickInstall.Serialize(conflictTombstone);
                File.WriteAllBytes(recordFile, tombstoneBytes);
                File.WriteAllText(conflictMarker, "{ conflict }");
                CatalogUnfinished tombstoneCard = cardNow();
                TickInstallOutcome tombstoneOut = cancelNow();
                string tombstoneText = CatalogTickInstall.CancelText(EntryId, tombstoneOut, library);
                check("catalog-followups: a cancel over a tombstone in conflict attributes no unfinished download (" + oneLine(tombstoneText) + ")",
                      tombstoneCard != null && tombstoneCard.InConflict && tombstoneOut.RecordInConflict && tombstoneOut.Removed.Count == 0 &&
                      b64(recordFile) == Convert.ToBase64String(tombstoneBytes) && File.Exists(conflictMarker) &&
                      tombstoneText.Contains("The record of what the app installed for “" + EntryId + "” reads whole") &&
                      !tombstoneText.Contains("the unfinished download"));

                // ---- R11-3: a completed install's record archived alone -----------------------------------------------------------
                // An update archives a completed install's record by the same name a stopped download's gets. A folder holding
                // only that copy has a SetAside card, and its cancel removes nothing and names the companion and the copy, never
                // an unfinished download the app did not see.
                reset();
                byte[] completed = File.ReadAllBytes(recordFile);
                CatalogRecordRead completedRead = CatalogTickInstall.ReadRecord(EntryId, library);
                clear();
                Directory.CreateDirectory(mainDir);
                File.WriteAllBytes(recordFile + ".damaged", completed);
                CatalogUnfinished cCard = cardNow();
                TickInstallOutcome cOut = cancelNow();
                string cText = CatalogTickInstall.CancelText(EntryId, cOut, library);
                check("catalog install: R11 a cancel over a completed install's record set aside alone names the companion and the copy, never an unfinished download (" +
                      oneLine(cText) + ")",
                      completedRead.Status == CatalogRecordStatus.Valid && completedRead.Record.Installed != null && completedRead.Record.Pending == null &&
                      cCard != null && cCard.State == CatalogUnfinishedState.SetAside && cOut.Damaged && cOut.Removed.Count == 0 &&
                      cText == "Nothing was removed. The app's record for “" + EntryId + "” was set aside as " + EntryId + "\\catalog.install.json.damaged, so the " +
                          "app cannot tell which files it wrote for it.\n\nEverything stays where it is:\n- " + EntryId + "\\catalog.install.json.damaged (a record " +
                          "the app set aside)\nOther folders the app may have written for it cannot be identified without that record." &&
                      b64(recordFile + ".damaged") == Convert.ToBase64String(completed));

                reset();
                string legacyPath = Path.Combine(mainDir, CatalogTickInstall.UnreleasedRecordFileName);
                File.WriteAllText(legacyPath, "kept bytes");
                string heldQuestion = "";
                using (new FileStream(legacyPath, FileMode.Open, FileAccess.Read, FileShare.None))
                    CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, q => { heldQuestion = q; return false; }, null);
                check("catalog-followups: uninstall with a valid record identifies a held legacy file in the question (" + oneLine(heldQuestion) + ")",
                      heldQuestion.Contains(EntryId + "\\catalog.pack.json (" + inUse + ")") &&
                      File.ReadAllText(legacyPath) == "kept bytes" && File.Exists(mainFile));

                // A written path that now holds a folder is left with the user's contents.
                reset();
                File.Delete(mainFile);
                Directory.CreateDirectory(mainFile);
                string ownerNote = Path.Combine(mainFile, "note.txt");
                File.WriteAllText(ownerNote, "kept bytes");
                string folderQuestion = "";
                TickInstallOutcome folderOut = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, q => { folderQuestion = q; return true; }, null);
                bool directoryRemains = Directory.Exists(mainFile);
                string noteAfterUninstall = File.Exists(ownerNote) ? Convert.ToBase64String(File.ReadAllBytes(ownerNote)) : "(missing)";
                check("catalog-followups: uninstall preserves a directory at the recorded main-file path and its contents (question: " +
                      oneLine(folderQuestion) + "; complete: " + folderOut.Complete + "; tombstone: " + folderOut.Tombstone +
                      "; main left: " + folderOut.MainLeft + "; directory remains: " + directoryRemains + "; note base64: " + noteAfterUninstall + ")",
                      folderOut.MainLeft && folderOut.Complete && folderOut.Tombstone &&
                      folderQuestion.Contains("so it leaves " + EntryId + "\\animations.xml where it is") &&
                      directoryRemains && noteAfterUninstall == "a2VwdCBieXRlcw==");

                Func<string, string, bool> occupiedRowSurvives = delegate (string id, string leaf)
                {
                    reset();
                    string path = Path.Combine(library, id, leaf);
                    File.Delete(path);
                    Directory.CreateDirectory(path);
                    string note = Path.Combine(path, "note.txt");
                    File.WriteAllText(note, "owner's note");
                    string shown = id + "\\" + leaf + "\\note.txt";
                    var takenOffScreen = new List<string>();
                    var hooks = new CatalogSeams { BeforeTypeRemoved = takenOffScreen.Add };
                    string firstQuestion = "";
                    TickInstallOutcome first = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library,
                        q => { firstQuestion = q; return true; }, hooks);
                    TickInstallOutcome again = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, hooks);
                    return firstQuestion.Contains(shown + " (not written by the app)") &&
                        first.Complete && first.Tombstone && again.Complete && again.Tombstone &&
                        first.Left.Exists(item => item.Path == shown) && again.Left.Exists(item => item.Path == shown) &&
                        (leaf != "animations.xml" || !takenOffScreen.Contains(id)) &&
                        Directory.Exists(path) && File.Exists(note) && File.ReadAllText(note) == "owner's note";
                };
                check("catalog-followups: two uninstalls leave a helper's occupied animation path on disk and off the removal list",
                    occupiedRowSurvives(HelperId, "animations.xml"));
                check("catalog-followups: two uninstalls leave a populated directory at the recorded stamp path",
                    occupiedRowSurvives(EntryId, "catalog.sha256"));

                // ---- R11-4 (b, c): a record another program holds open: the cancel and what an uninstall keeps -------------------
                clear();
                Directory.CreateDirectory(mainDir);
                File.WriteAllText(recordFile, "{ a record held open }");
                File.WriteAllText(Path.Combine(mainDir, "notes.txt"), "mine");
                TickInstallOutcome lCancel;
                string lKept;
                held = new FileStream(recordFile, FileMode.Open, FileAccess.Read, FileShare.None);
                try
                {
                    lCancel = cancelNow();
                    lKept = CatalogTickInstall.LeftList(CatalogTickInstall.Kept(EntryId, library));
                }
                finally { held.Dispose(); held = null; }
                string lText = CatalogTickInstall.CancelText(EntryId, lCancel, library);
                check("catalog install: R11 a cancel over a record that could not be read says that read failure, never that the record is damaged (" +
                      oneLine(lText) + ")",
                      lCancel.Damaged && lCancel.Removed.Count == 0 &&
                      lText == "Nothing was removed. The record of what the app installed for “" + EntryId + "” could not be read (" + inUse + "), so the app " +
                          "cannot tell which files it wrote.\n\nEverything stays where it is:\n- " + EntryId + "\\catalog.install.json (could not be read: " + inUse +
                          ")\n- " + EntryId + "\\notes.txt (the app cannot show it wrote it, because its record could not be read)\nOther folders the app may have " +
                          "written for it cannot be identified without that record." &&
                      File.Exists(Path.Combine(mainDir, "notes.txt")));
                check("catalog install: R11 what is kept beside a record that could not be read is said as that, never as a damaged record (" + oneLine(lKept) + ")",
                      lKept == "- " + EntryId + "\\catalog.install.json (the app cannot show it wrote it, because its record could not be read)\n- " + EntryId +
                          "\\notes.txt (the app cannot show it wrote it, because its record could not be read)\n");

                // ---- R11-4 (a, b): no record, a readable conflict marker, and a folder this user may not list -------------------
                clear();
                Directory.CreateDirectory(mainDir);
                File.WriteAllBytes(mainFile, f.Main);
                File.WriteAllText(conflictMarker, "{ conflict }");
                TickInstallOutcome dUninstall, dCancel;
                try
                {
                    var info = new DirectoryInfo(mainDir);
                    System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(info);
                    acl.AddAccessRule(listDeny);
                    FileSystemAclExtensions.SetAccessControl(info, acl);
                    denied = true;
                    dUninstall = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                    dCancel = cancelNow();
                }
                finally
                {
                    if (denied)
                    {
                        var info = new DirectoryInfo(mainDir);
                        System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(info);
                        acl.RemoveAccessRule(listDeny);
                        FileSystemAclExtensions.SetAccessControl(info, acl);
                        denied = false;
                    }
                }
                string dResult = CatalogTickInstall.ResultText("Tick pet", dUninstall, library);
                string dStatus = CatalogTickInstall.StatusText("Tick pet", dUninstall);
                string dCancelText = CatalogTickInstall.CancelText(EntryId, dCancel, library);
                // What stays is the folder, said as the read failure the app met there.
                Func<Func<int, string>, string> deniedFolderLine = nativeMessage =>
                    "- " + EntryId + " (could not be read: " + EntryId + " could not be opened: " + nativeMessage(5) + ")\n";
                string dLine = deniedFolderLine(code => new System.ComponentModel.Win32Exception(code).Message);
                check("catalog-followups: the expected folder listing uses the native access-denied message",
                      deniedFolderLine(code => code == 5 ? "Zugriff verweigert." : "unexpected code") ==
                      "- " + EntryId + " (could not be read: " + EntryId + " could not be opened: Zugriff verweigert.)\n");
                check("catalog install: R11 an uninstall of a companion with no record whose folder could not be listed says what was observed, never a damaged record (" +
                      oneLine(dResult) + " | status: " + dStatus + ")",
                      dUninstall.Damaged && dUninstall.Removed.Count == 0 &&
                      dResult == "“Tick pet” was not uninstalled. The app found no record of what it installed for it (its folder could not be listed), so the app " +
                          "cannot tell which of its files it wrote, and removes none of them.\n\nEverything stays where it is:\n" + dLine +
                          "Other folders installed with it cannot be identified without a record." &&
                      dStatus == "“Tick pet” was not uninstalled: the app found no record of what it installed for it (its folder could not be listed). Nothing was removed." &&
                      File.Exists(mainFile) && File.Exists(conflictMarker));
                check("catalog install: R11 a cancel over a folder with no record that could not be listed says what was observed, never a damaged record (" +
                      oneLine(dCancelText) + ")",
                      dCancel.Damaged && dCancel.Removed.Count == 0 &&
                      dCancelText == "Nothing was removed. The app found no record of what it installed for “" + EntryId + "” (its folder could not be listed), so " +
                          "the app cannot tell which files it wrote.\n\nEverything stays where it is:\n" + dLine +
                          "Other folders the app may have written for it cannot be identified without a record.");

                // ---- R11-4 (a, c): no record, only an archive --------------------------------------------------------------------
                clear();
                Directory.CreateDirectory(mainDir);
                File.WriteAllBytes(mainFile, f.Main);
                File.WriteAllText(recordFile + ".damaged", "{ an archived record }");
                TickInstallOutcome aUninstall = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                string aResult = CatalogTickInstall.ResultText("Tick pet", aUninstall, library);
                string aStatus = CatalogTickInstall.StatusText("Tick pet", aUninstall);
                string aKept = CatalogTickInstall.LeftList(CatalogTickInstall.Kept(EntryId, library));
                check("catalog install: R11 an uninstall of a companion whose folder holds only an archived record says it found no record, never a damaged one (" +
                      oneLine(aResult) + " | status: " + aStatus + ")",
                      aUninstall.Damaged && aUninstall.Removed.Count == 0 &&
                      aResult == "“Tick pet” was not uninstalled. The app found no record of what it installed for it (its folder holds catalog.install.json.damaged " +
                          "and no record), so the app cannot tell which of its files it wrote, and removes none of them.\n\nEverything stays where it is:\n- " + EntryId +
                          "\\animations.xml (the app cannot show it wrote it, because the app's record of what it installed is not there)\n- " + EntryId +
                          "\\catalog.install.json.damaged (a record the app set aside)\nOther folders installed with it cannot be identified without a record." &&
                      aStatus == "“Tick pet” was not uninstalled: the app found no record of what it installed for it (its folder holds catalog.install.json.damaged " +
                          "and no record). Nothing was removed." &&
                      File.Exists(mainFile));
                check("catalog install: R11 what is kept beside no record is said as no record, never as a damaged one (" + oneLine(aKept) + ")",
                      aKept == "- " + EntryId + "\\animations.xml (the app cannot show it wrote it, because the app's record of what it installed is not there)\n- " +
                          EntryId + "\\catalog.install.json.damaged (the app cannot show it wrote it, because the app's record of what it installed is not there)\n");

                // ---- R11-4 control: a record the app read and found damaged is still said as damaged ----------------------------
                reset();
                File.WriteAllText(recordFile, "{ damaged one");
                TickInstallOutcome vUninstall = CatalogTickInstall.Uninstall(EntryId, "Tick pet", library, yes, null);
                string vHead = CatalogTickInstall.ResultText("Tick pet", vUninstall, library).Split('\n')[0];
                string vStatus = CatalogTickInstall.StatusText("Tick pet", vUninstall);
                string vKept = CatalogTickInstall.LeftList(CatalogTickInstall.Kept(EntryId, library));
                TickInstallPlan vPlan = plan(f.Variant);
                CompanionFreshness vFresh = CatalogTickInstall.Freshness(vPlan, library);
                File.Delete(mainFile);
                string vCancelHead = CatalogTickInstall.CancelText(EntryId, cancelNow(), library).Split('\n')[0];
                check("catalog install: R11 WITNESS a record the app read and found damaged is still said as damaged by the uninstall, the cancel, what is kept and the update's state (" +
                      vHead + " | " + vStatus + " | " + vCancelHead + " | " + vFresh + ")",
                      vUninstall.Damaged && !vUninstall.RecordAbsent && !vUninstall.RecordNotRead &&
                      vHead.StartsWith("“Tick pet” was not uninstalled. The record of what the app installed for it is damaged (", StringComparison.Ordinal) &&
                      vStatus.StartsWith("“Tick pet” was not uninstalled: its record is damaged (", StringComparison.Ordinal) &&
                      vCancelHead.StartsWith("Nothing was removed. The record of what the app installed for “" + EntryId + "” is damaged (", StringComparison.Ordinal) &&
                      vKept.IndexOf("because its record is damaged)", StringComparison.Ordinal) > 0 &&
                      vFresh == CompanionFreshness.RecordDamaged &&
                      CompanionProvenance.Describe(vFresh) == "The record of what the catalog installed for this companion is damaged, so nothing is changed until it is set aside. Updating asks first.");

                // ---- R11-4 (d), closing fix F1: the Updates card, as the pane gets it ------------------------------------------------
                // The freshness and the card's line come from StaleInstalledDescribed, which the pane's DiffStale calls (with the
                // running host and library) and whose line BuildUpdateCard shows as it is. Each case has the main file installed;
                // each line is compared whole with words chosen here: what was observed of the record, and "Updating asks first"
                // only where Ask asks (a set-aside is offered).
                var uCatalog = new RemoteCatalog();
                uCatalog.Pets.Add(f.Pet);
                CompanionFreshness seenState = CompanionFreshness.NotInstalled;
                Func<string> updatesNow = delegate
                {
                    InstalledFreshness seen;
                    bool listed = CompanionProvenance.StaleInstalledDescribed(uCatalog, "1.13.0", library).TryGetValue(EntryId, out seen);
                    seenState = listed ? seen.Freshness : CompanionFreshness.NotInstalled;
                    return listed ? seen.Text : "not on the Updates list";
                };
                // A whole record in conflict by its marker, which only a set-aside clears.
                reset();
                File.WriteAllText(conflictMarker, "{ conflict }");
                string uConflict = updatesNow();
                CompanionFreshness uConflictState = seenState;
                check("catalog install: R11 the Updates card of a record that reads whole but is in conflict says so, and that updating asks first (" + uConflict + ")",
                      File.Exists(mainFile) &&
                      uConflict == "The record of what the catalog installed for this companion reads whole, but an interrupted replace " +
                          "left it in conflict, so nothing is changed until it is set aside. Updating asks first.");
                // Row 521 (1): a replace of the record that finished and stopped before its intent went (the record at the
                // intent's new bytes, its backup gone, no kept copy). The Update click's recovery settles it and asks nothing
                // (F-C35), so the card promises the check, and a question only if the conflict is still there.
                string uConditional = "The record of what the catalog installed for this companion reads whole, and {0}. Updating checks it " +
                    "again first, and asks before setting it aside only if it is still in conflict.";
                reset();
                File.WriteAllBytes(Path.Combine(mainDir, CatalogTickInstall.IntentFileName), CatalogTickInstall.IntentBytes(new CatalogReplaceIntent
                {
                    Backup = "." + CatalogTickInstall.RecordFileName + "." + Guid.NewGuid().ToString("N") + ".replaced",
                    Expected = new CatalogFileObservation { State = CatalogFileState.Hashed, Hash = new string('e', 64) },
                    NewSha = CompanionProvenance.HashFile(recordFile),
                }));
                string uSettled = updatesNow();
                CompanionFreshness uSettledState = seenState;
                check("catalog install: R11 row 521 the Updates card of a finished replace whose intent stayed says the intent was left and that updating checks it again before any question (" +
                      uSettled + ")",
                      File.Exists(mainFile) && uSettled == string.Format(uConditional, "a replace of it left its intent file behind"));
                // The record's own replace rows, which the recovery also settles before Ask: the same promise, by what was read.
                reset();
                JsonObject uRows = (JsonObject)JsonNode.Parse(File.ReadAllText(recordFile));
                uRows["pending"] = new JsonObject
                {
                    ["operation"] = "update",
                    ["planned"] = new JsonArray(),
                    ["replacing"] = new JsonArray(new JsonObject
                    {
                        ["file"] = EntryId + "/animations.xml", ["backup"] = ".animations.xml." + Guid.NewGuid().ToString("N") + ".replaced",
                        ["oldSha256"] = new string('a', 64), ["newSha256"] = new string('b', 64), ["oldProof"] = "row",
                    }),
                };
                File.WriteAllText(recordFile, uRows.ToJsonString());
                string uListed = updatesNow();
                CompanionFreshness uListedState = seenState;
                check("catalog install: R11 row 521 the Updates card of a record listing an unfinished replace of the companion's files says so and that updating checks it again before any question (" +
                      uListed + ")",
                      File.Exists(mainFile) && uListed == string.Format(uConditional, "it lists a replace of the companion's files that did not finish"));
                // A conflict that stays: what a displacing replace leaves once recovered, a kept copy of a record and the marker.
                reset();
                File.WriteAllText(recordFile + ".kept-1", "{ another writer's record }");
                File.WriteAllText(conflictMarker, "{ conflict }");
                string uPersistent = updatesNow();
                CompanionFreshness uPersistentState = seenState;
                check("catalog install: R11 row 521 the Updates card of a conflict that stays (a kept copy and the marker) says it is in conflict and that updating asks first (" +
                      uPersistent + ")",
                      File.Exists(mainFile) &&
                      uPersistent == "The record of what the catalog installed for this companion reads whole, but an interrupted replace " +
                          "left it in conflict, so nothing is changed until it is set aside. Updating asks first.");
                // No record; a plain file at bl/c's record name, which the plan reads and offers for the set-aside. Row 521 (2): said
                // as a file at that name where the record should be, never who wrote it; the same for a note of the user's own.
                string uStandInText = "The app found no record of what the catalog installed for this companion; its folder holds a file " +
                    "at the name catalog.pack.json (the name an unreleased build used for its record), where the record should be, so nothing is " +
                    "changed until that file is set aside. Updating asks first.";
                reset();
                File.Delete(recordFile);
                File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.UnreleasedRecordFileName), "{ \"schema\": 2 }");
                string uStandIn = updatesNow();
                CompanionFreshness uStandInState = seenState;
                check("catalog install: R11 the Updates card of no record with a readable stand-in says what stands at the record's name, and that updating asks first (" +
                      uStandIn + ")",
                      File.Exists(mainFile) && uStandIn == uStandInText);
                reset();
                File.Delete(recordFile);
                File.WriteAllText(Path.Combine(mainDir, CatalogTickInstall.UnreleasedRecordFileName), "My notes on the tick pet: it naps after lunch.\r\n");
                string uNote = updatesNow();
                CompanionFreshness uNoteState = seenState;
                check("catalog install: R11 row 521 the Updates card of no record with a note of the user's own at that name says only what stands there, never who wrote it (" +
                      uNote + ")",
                      File.Exists(mainFile) && uNote == uStandInText);
                reset();
                File.Delete(recordFile);
                File.WriteAllText(conflictMarker, "A note saved at the marker's name.");
                string markerUpdate = updatesNow();
                check("catalog install: a file at the marker name without a record is described by its name on the Updates card (" + markerUpdate + ")",
                      markerUpdate == "The app found no record of what the catalog installed for this companion; its folder holds " +
                          "a file at the conflict marker's name (catalog.install.json.conflict), so nothing is changed until that file is set aside. Updating asks first.");

                // The record held open by another program: not read, no set-aside offered.
                reset();
                string uLocked;
                held = new FileStream(recordFile, FileMode.Open, FileAccess.Read, FileShare.None);
                try { uLocked = updatesNow(); }
                finally { held.Dispose(); held = null; }
                CompanionFreshness uLockedState = seenState;
                check("catalog install: R11 the Updates card says an unreadable record will be read again before updating (" + uLocked + ")",
                      File.Exists(mainFile) &&
                      uLocked == "The record of what the catalog installed for this companion could not be read (" + inUse + "), so whether it " +
                          "is current is unknown. Updating reads it again, and installs or updates nothing while it cannot.");
                // A record the app read and found damaged.
                reset();
                File.WriteAllText(recordFile, "{ damaged one");
                string uInvalid = updatesNow();
                CompanionFreshness uInvalidState = seenState;
                check("catalog install: R11 the Updates card of a record the app read and found damaged says it is damaged, and that updating asks first (" + uInvalid + ")",
                      File.Exists(mainFile) &&
                      uInvalid == "The record of what the catalog installed for this companion is damaged, so nothing is changed until it is " +
                          "set aside. Updating asks first.");
                // No record; a folder at bl/c's record name: nothing was unreadable, and no set-aside is offered (lead's addendum).
                reset();
                File.Delete(recordFile);
                Directory.CreateDirectory(Path.Combine(mainDir, CatalogTickInstall.UnreleasedRecordFileName));
                string uFolder = updatesNow();
                CompanionFreshness uFolderState = seenState;
                check("catalog install: freshness distinguishes a whole conflict, a missing record, a folder, a read failure and invalid content (" +
                      uConflictState + ", " + uSettledState + ", " + uListedState + ", " + uPersistentState + ", " +
                      uStandInState + ", " + uNoteState + ", " + uLockedState + ", " + uInvalidState + ", " + uFolderState + ")",
                      uConflictState == CompanionFreshness.RecordInConflict && uSettledState == CompanionFreshness.RecordInConflict &&
                      uListedState == CompanionFreshness.RecordInConflict && uPersistentState == CompanionFreshness.RecordInConflict &&
                      uStandInState == CompanionFreshness.RecordMissing && uNoteState == CompanionFreshness.RecordMissing &&
                      uLockedState == CompanionFreshness.Unreadable && uInvalidState == CompanionFreshness.RecordDamaged &&
                      uFolderState == CompanionFreshness.RecordNameOccupied);
                check("catalog install: R11 the Updates card of no record with a folder at the record's name says what occupies the name and promises no question (" +
                      uFolder + ")",
                      File.Exists(mainFile) &&
                      uFolder == "The app found no record of what the catalog installed for this companion, and a folder or other item that is " +
                          "not a plain file occupies the name catalog.pack.json, which the app keeps for an unreleased build's record. Updating looks " +
                          "again, and installs or updates nothing while that is so.");

                reset();
                File.Delete(recordFile);
                Directory.CreateDirectory(recordFile);
                string canonicalFolderText = updatesNow();
                check("catalog install: a directory at the canonical record name has its own freshness state and description (" + canonicalFolderText + ")",
                      seenState == CompanionFreshness.RecordNameOccupied &&
                      canonicalFolderText == "A folder or other item occupies catalog.install.json, where the catalog expects a record file. " +
                          "Updating checks that name again and leaves the companion's files in place while it is occupied.");
                clear();
                Directory.CreateDirectory(mainDir);
                File.WriteAllText(conflictMarker, "A note.");
                CatalogUnfinished missingMarkerCard = cardNow();
                check("catalog install: the unfinished card carries the observed marker name when the canonical record is absent",
                      missingMarkerCard != null && missingMarkerCard.StandInName == "catalog.install.json.conflict");
                File.Delete(conflictMarker);
                File.WriteAllText(Path.Combine(mainDir, "catalog.pack.json"), "A second note.");
                CatalogUnfinished missingLegacyCard = cardNow();
                check("catalog install: the unfinished card carries the observed legacy stand-in name when the canonical record is absent",
                      missingLegacyCard != null && missingLegacyCard.StandInName == "catalog.pack.json");

                // ---- R11-4 (e): the card of a record that reads whole but is in conflict, its main file gone ----------------------
                reset();
                File.WriteAllText(conflictMarker, "{ conflict }");
                File.Delete(mainFile);
                CatalogUnfinished eCard = cardNow();
                check("catalog install: R11 the card of a record that reads whole but is in conflict is marked as in conflict, never as a damaged record (" +
                      (eCard == null ? "no card" : eCard.State + " (" + eCard.Reason + "); in conflict: " + eCard.InConflict) + ")",
                      eCard != null && eCard.State == CatalogUnfinishedState.Damaged && eCard.InConflict && !eCard.NotRead &&
                      eCard.Reason == "an interrupted replace left it in conflict");

                // ---- R11-4 (a): another folder of the pack is the one whose record could not be read ---------------------------------
                // The helper's folder has no record; the entry's record, which names it, is held open by another program. The
                // helper's uninstall says it found no record for it and why: the other folder's record could not be read.
                reset();
                string helperDir = Path.Combine(library, HelperId);
                TickInstallOutcome pUninstall;
                string pKindReason;
                held = new FileStream(recordFile, FileMode.Open, FileAccess.Read, FileShare.None);
                try
                {
                    pKindReason = CatalogTickInstall.KindOf(HelperId, library).Reason ?? "no reason";
                    pUninstall = CatalogTickInstall.Uninstall(HelperId, "Helper", library, yes, null);
                }
                finally { held.Dispose(); held = null; }
                string pStatus = CatalogTickInstall.StatusText("Helper", pUninstall);
                File.WriteAllText(recordFile, "{ damaged one");
                string pDamagedReason = CatalogTickInstall.KindOf(HelperId, library).Reason ?? "no reason";
                File.Move(recordFile, recordFile + ".damaged");
                string pNoRecordReason = CatalogTickInstall.KindOf(HelperId, library).Reason ?? "no reason";
                check("catalog install: R11 a folder whose pack's other folder holds a record that could not be read says that folder's read failure, never this entry's damaged record (" +
                      pKindReason + " | " + pStatus + " | " + pDamagedReason + " | " + pNoRecordReason + ")",
                      pKindReason == "another folder of its pack, " + EntryId + ", holds a record the app could not read (" + inUse + ")" &&
                      pUninstall.Damaged && pUninstall.Removed.Count == 0 &&
                      pStatus == "“Helper” was not uninstalled: the app found no record of what it installed for it (another folder of its pack, " + EntryId +
                          ", holds a record the app could not read (" + inUse + ")). Nothing was removed." &&
                      pDamagedReason == "another folder of its pack, " + EntryId + ", holds a damaged record" &&
                      pNoRecordReason == "another folder of its pack, " + EntryId + ", holds the app's record files but no record" &&
                      Directory.Exists(helperDir));
                // Closing fix F2: the same other folder (its record set aside, so no record), now with its listing denied. Its
                // record files cannot be seen, so the reason is the failed listing with its reason, never record files found.
                string pUnlistedReason, pUnlistedStatus;
                try
                {
                    var info = new DirectoryInfo(mainDir);
                    System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(info);
                    acl.AddAccessRule(listDeny);
                    FileSystemAclExtensions.SetAccessControl(info, acl);
                    denied = true;
                    pUnlistedReason = CatalogTickInstall.KindOf(HelperId, library).Reason ?? "no reason";
                    pUnlistedStatus = CatalogTickInstall.StatusText("Helper", CatalogTickInstall.Uninstall(HelperId, "Helper", library, yes, null));
                }
                finally
                {
                    if (denied)
                    {
                        var info = new DirectoryInfo(mainDir);
                        System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(info);
                        acl.RemoveAccessRule(listDeny);
                        FileSystemAclExtensions.SetAccessControl(info, acl);
                        denied = false;
                    }
                }
                // Row 521 (3): the native part is the host's own message for the access-denied code, in the display language
                // Windows gives it; the app's wording around it stays exact.
                string pUnlisted = "another folder of its pack, " + EntryId + ", could not be listed (" + EntryId + " could not be opened: " +
                    new System.ComponentModel.Win32Exception(5).Message + ")";
                check("catalog install: R11 a folder whose pack's other folder could not be listed says that listing failed, never that it holds the app's record files (" +
                      pUnlistedReason + " | " + pUnlistedStatus + ")",
                      pUnlistedReason == pUnlisted &&
                      pUnlistedStatus == "“Helper” was not uninstalled: the app found no record of what it installed for it (" + pUnlisted + "). Nothing was removed." &&
                      Directory.Exists(helperDir) && File.Exists(recordFile + ".damaged"));
                File.Delete(recordFile + ".damaged");
                Directory.CreateDirectory(recordFile + ".damaged");
                string emptyDirectoryReason = CatalogTickInstall.KindOf(HelperId, library).Reason;
                string nestedName = Path.Combine(recordFile + ".damaged", "note.txt");
                File.WriteAllText(nestedName, "kept bytes");
                string nestedDirectoryReason = CatalogTickInstall.KindOf(HelperId, library).Reason;
                string directoryReason = "another folder of its pack, " + EntryId + ", has entries at the app's record names but no record file";
                check("catalog-followups: peer record-family directories are described without claiming plain record files",
                      emptyDirectoryReason == directoryReason && nestedDirectoryReason == directoryReason && File.ReadAllText(nestedName) == "kept bytes");
                clear();
            }
            finally
            {
                if (held != null) held.Dispose();
                CatalogTickInstall.SetAsideSeams = null;
                if (denied)
                {
                    var info = new DirectoryInfo(mainDir);
                    System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(info);
                    acl.RemoveAccessRule(listDeny);
                    FileSystemAclExtensions.SetAccessControl(info, acl);
                }
            }
        }
    }
}
