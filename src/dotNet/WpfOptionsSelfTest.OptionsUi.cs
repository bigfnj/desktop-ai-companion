using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DesktopAICompanion.Modules;

namespace DesktopAICompanion
{
    internal static partial class WpfOptionsSelfTest
    {
        internal const string PreferencesSelectionFlag = "--preferences-selection-selftest";

        internal static bool RunPreferencesSelection()
        {
            var report = new StringBuilder();
            using (var stream = File.OpenRead(typeof(WpfOptionsSelfTest).Assembly.Location))
            using (var sha = System.Security.Cryptography.SHA256.Create())
                report.AppendLine("PREFERENCES_ASSEMBLY_SHA256=" + BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", ""));
            // No case runs unless Windows startup registration is redirected to a key this run claimed.
            bool ok = RunWithStartupRedirect(report, StartupGuardLabel, startupRunKey => PreferencesSelectionChecks(report, startupRunKey));
            report.AppendLine(ok ? "RESULT=PASS" : "RESULT=FAIL");
            Console.Out.Write(report.ToString());
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "dp-preferences-selection.txt"), report.ToString()); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            return ok;
        }

        internal const string StartupGuardLabel =
            "startup registration guard: Windows startup registration is redirected to this run's own scratch key before any case runs";
        private const string StartupTestKeyVariable = "DESKTOP_AI_COMPANION_STARTUP_TEST_KEY";
        // The self-test's own branded parent, one per run or case (a GUID follows), as RuntimeHardeningSelfTest names its own.
        private const string SelfTestRegistryParentPrefix = @"Software\DesktopAICompanion-SelfTest-";

        // Seams for the guard's own controls (setref-1207 round 7); only StartupGuardControls sets them, and puts them back.
        [ThreadStatic] private static string startupParentForSelfTest;   // the parent name the next claim tries
        [ThreadStatic] private static string startupFaultForSelfTest;    // a guard step that throws: "readback" or "restore"
        [ThreadStatic] private static bool omitStartupSetForSelfTest;    // the guard skips its own assignment

        private static void StartupFault(string step)
        {
            if (startupFaultForSelfTest == step) throw new InvalidOperationException("injected " + step + " fault (startup guard control)");
        }

        /// <summary>
        /// The startup guard (setref-1207 rounds 6 and 7). A Preferences Apply that posts runAtStartup calls
        /// StartupRegistration.Set, which writes the user's real HKCU Run key unless DESKTOP_AI_COMPANION_STARTUP_TEST_KEY
        /// redirects it, and one fixture's all-fields Apply rewrote the real entry. This claims a fresh branded parent (one
        /// this call created, never one that was there), points the variable at a key under it, reads it back, and runs the
        /// cases only if the readback is exactly that key: an inherited redirect, however scratch-shaped, runs nothing.
        /// Everything after the previous value is captured is inside the protected scope. The restore and the deletion each
        /// have their own guard, so a failing restore still deletes, and either failure is a check failure.
        /// </summary>
        private static bool RunWithStartupRedirect(StringBuilder sb, string guardLabel, Func<string, bool> cases)
        {
            string previous = Environment.GetEnvironmentVariable(StartupTestKeyVariable);
            string claimed = null, now = null;
            bool ok = false;
            try
            {
                claimed = ClaimStartupParent(sb);
                if (claimed != null)
                {
                    sb.AppendLine("NOTE: startup registration scratch parent HKCU\\" + claimed);
                    if (!omitStartupSetForSelfTest) Environment.SetEnvironmentVariable(StartupTestKeyVariable, claimed + @"\SelfTest\Run");
                    StartupFault("readback");
                    now = Environment.GetEnvironmentVariable(StartupTestKeyVariable);
                }
                if (claimed != null && Check(sb, guardLabel + " ('" + (now ?? "(unset)") + "')",
                        StartupRedirectIsExactly(now, claimed + @"\SelfTest\Run")))
                    ok = cases(claimed + @"\SelfTest\Run");
            }
            catch (Exception ex) { ok = Check(sb, guardLabel + " (threw " + ex.GetType().Name + ": " + ex.Message + ")", false); }
            finally
            {
                try
                {
                    StartupFault("restore");
                    Environment.SetEnvironmentVariable(StartupTestKeyVariable, previous);
                }
                catch (Exception ex) { ok = Check(sb, StartupRestoreLabel + " (" + ex.GetType().Name + ": " + ex.Message + ")", false); }
                if (!ReleaseStartupParent(sb, claimed)) ok = false;
            }
            return ok;
        }

        internal const string StartupRestoreLabel = "startup registration guard cleanup: the previous redirect is put back";
        internal const string StartupClaimLabel = "startup registration guard claim: the scratch parent is a fresh branded key this run created";
        internal const string StartupReleaseLabel = "startup registration guard cleanup: the claimed scratch parent is deleted";

        // The readback is exactly the key this run claimed, compared ordinally, and that key is not the real Run key.
        private static bool StartupRedirectIsExactly(string readback, string expected)
        {
            return !string.IsNullOrWhiteSpace(expected) && string.Equals(readback, expected, StringComparison.Ordinal) &&
                IsScratchStartupKey(readback);
        }

        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int RegCreateKeyEx(Microsoft.Win32.SafeHandles.SafeRegistryHandle hKey, string subKey, int reserved,
            string keyClass, int options, int samDesired, IntPtr securityAttributes, out IntPtr result, out int disposition);
        [System.Runtime.InteropServices.DllImport("advapi32.dll")]
        private static extern int RegCloseKey(IntPtr hKey);
        private const int RegCreatedNewKey = 1, KeyWrite = 0x20006;

        // The mutation driver lends this child a journal beside its private marker. Windows sets a
        // registry class only on creation. Deleting the key retires that class even if its name is reused.
        private static string MutationRegistryToken()
        {
            string token = Environment.GetEnvironmentVariable("DESKTOP_AI_COMPANION_MUTATION_REGISTRY_TOKEN");
            return Guid.TryParseExact(token, "N", out _) ? token : null;
        }

        private static void RecordMutationRegistryEvent(string token, string action, string parent)
        {
            if (token == null) return;
            string journal = MutationRegistryJournal(token);
            byte[] line = Encoding.ASCII.GetBytes(action + " " + parent + "\n");
            using (var stream = new FileStream(journal, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                stream.Seek(0, SeekOrigin.End);
                stream.Write(line, 0, line.Length);
            }
        }

        private static string MutationRegistryJournal(string token) =>
            Path.Combine(Path.GetTempPath(), "mutation-registry-" + token + ".txt");

        private static int CreateStartupParent(string parent, bool caseOwner, out int disposition)
        {
            string token = MutationRegistryToken();
            RecordMutationRegistryEvent(token, "attempt", parent);
            int status = RegCreateKeyEx(Microsoft.Win32.Registry.CurrentUser.Handle, parent, 0, caseOwner ? token : null,
                0, KeyWrite, IntPtr.Zero, out IntPtr key, out disposition);
            if (status == 0)
            {
                RegCloseKey(key);
                string action = disposition == RegCreatedNewKey ? (caseOwner ? "created" : "foreign") : "existing";
                RecordMutationRegistryEvent(token, action, parent);
            }
            else RecordMutationRegistryEvent(token, "refused", parent);
            return status;
        }

        /// <summary>Claims a branded parent (the self-test's prefix and a 32-digit GUID, nothing else) in one step: the
        /// key is created and Windows says whether this call created it. A key that was already there is left intact and
        /// nothing is returned, so no case runs and nothing is deleted.</summary>
        private static string ClaimStartupParent(StringBuilder sb)
        {
            string parent = startupParentForSelfTest ?? SelfTestRegistryParentPrefix + Guid.NewGuid().ToString("N");
            if (!IsSelfTestParentName(parent))
            {
                Check(sb, StartupClaimLabel + " (refused '" + parent + "', which is not the self-test's branded name)", false);
                return null;
            }
            int disposition;
            int status = CreateStartupParent(parent, true, out disposition);
            if (status != 0)
            {
                Check(sb, StartupClaimLabel + " (HKCU\\" + parent + " could not be created, error " + status + ")", false);
                return null;
            }
            if (disposition != RegCreatedNewKey)
            {
                Check(sb, StartupClaimLabel + " (HKCU\\" + parent + " already existed and is left intact)", false);
                return null;
            }
            return parent;
        }

        // Non-empty and not the real Run key's path, compared trimmed and case-insensitively.
        private static bool IsScratchStartupKey(string redirect)
        {
            if (string.IsNullOrWhiteSpace(redirect)) return false;
            return !string.Equals(redirect.Trim().Trim('\\'), @"Software\Microsoft\Windows\CurrentVersion\Run",
                StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSelfTestParentName(string parent)
        {
            string suffix = parent != null && parent.StartsWith(SelfTestRegistryParentPrefix, StringComparison.Ordinal)
                ? parent.Substring(SelfTestRegistryParentPrefix.Length) : "";
            return suffix.Length == 32 && suffix.All(Uri.IsHexDigit);
        }

        /// <summary>Deletes a parent ClaimStartupParent created (null: nothing was claimed, so nothing is deleted) and
        /// says if any of it is left, as a check failure.</summary>
        // The whole tree goes because the self-test is the sole writer of its own fresh GUID-named branded parent (marathon
        // row 732): the claim's REG_CREATED_NEW_KEY receipt says this run created it, and nothing else writes under that name.
        private static bool ReleaseStartupParent(StringBuilder sb, string claimed)
        {
            if (claimed == null) return true;
            return DeleteStartupParentAndCheck(sb, claimed, MutationRegistryToken(),
                parent => Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(parent, false),
                parent => { using (var left = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(parent, false)) return left == null; });
        }

        private static bool DeleteStartupParentAndCheck(StringBuilder sb, string claimed, string token,
            Action<string> delete, Func<string, bool> isAbsent)
        {
            try
            {
                delete(claimed);
                RecordMutationRegistryEvent(token, "released", claimed);
                return isAbsent(claimed) || Check(sb, StartupReleaseLabel + " (HKCU\\" + claimed + " was left behind)", false);
            }
            catch (Exception ex)
            {
                return Check(sb, StartupReleaseLabel + " (HKCU\\" + claimed + ": " + ex.GetType().Name + ": " + ex.Message + ")", false);
            }
        }

        internal const string StartupInheritedControlLabel =
            "startup guard control: an inherited scratch redirect that is not the claimed key runs no case and is put back";
        internal const string StartupReadbackFaultControlLabel =
            "startup guard control: a fault after the redirect is set puts the previous redirect back and deletes the claimed parent";
        internal const string StartupRestoreFaultControlLabel =
            "startup guard control: a failing restore still deletes the claimed parent and fails the run";
        internal const string StartupOwnershipControlLabel =
            "startup guard control: a branded parent that already exists is left intact and runs no case";
        internal const string StartupCaseExactControlLabel =
            "startup guard control: an identity case under a redirect that is not this run's key does not run";

        private const string StartupMutationReceiptLabel =
            "startup guard control: a successful deletion retires its mutation receipt before independent readback";

        private static bool StartupMutationReceiptControl(StringBuilder sb)
        {
            string token = Guid.NewGuid().ToString("N"), journal = MutationRegistryJournal(token);
            string parent = SelfTestRegistryParentPrefix + Guid.NewGuid().ToString("N");
            string claim = "attempt " + parent + "\ncreated " + parent + "\n";
            string released = "released " + parent + "\n";
            void Claim()
            {
                RecordMutationRegistryEvent(token, "attempt", parent);
                RecordMutationRegistryEvent(token, "created", parent);
            }
            var detail = new StringBuilder();
            try
            {
                using (new FileStream(journal, FileMode.CreateNew, FileAccess.Write)) { }
                try
                {
                    Claim();
                    bool readAfterRefusal = false;
                    bool refused = DeleteStartupParentAndCheck(detail, parent, token,
                        _ => { throw new IOException("fixture delete refused"); },
                        _ => { readAfterRefusal = true; return true; });
                    bool outstanding = File.ReadAllText(journal) == claim;
                    bool replacementPresent = false, spentBeforeRead = false;
                    bool replaced = DeleteStartupParentAndCheck(detail, parent, token,
                        _ => { replacementPresent = true; },
                        _ => { spentBeforeRead = File.ReadAllText(journal) == claim + released; return !replacementPresent; });
                    Claim();
                    bool spentBeforeThrow = false;
                    bool readFailed = DeleteStartupParentAndCheck(detail, parent, token, _ => { }, _ =>
                    {
                        spentBeforeThrow = File.ReadAllText(journal) == claim + released + claim + released;
                        throw new IOException("fixture read refused");
                    });
                    string text = detail.ToString();
                    return Check(sb, StartupMutationReceiptLabel,
                        !refused && !readAfterRefusal && outstanding && text.Contains("fixture delete refused") &&
                        !replaced && replacementPresent && spentBeforeRead && text.Contains("was left behind") &&
                        !readFailed && spentBeforeThrow && text.Contains("fixture read refused"));
                }
                finally { File.Delete(journal); }
            }
            catch (Exception ex) { return Check(sb, StartupMutationReceiptLabel + " (" + ex.Message + ")", false); }
        }

        /// <summary>
        /// Controls for the startup guard itself (setref-1207 round 7, codexh's round-6 read), each in a private report. Every
        /// key involved is the self-test's own: a branded parent with a fresh GUID that each control finds absent first,
        /// and an inherited redirect naming a branded key that is never created. Never the real Run key.
        /// </summary>
        private static bool StartupGuardControls(StringBuilder sb, string runKey)
        {
            string never = SelfTestRegistryParentPrefix + Guid.NewGuid().ToString("N") + @"\SelfTest\Run";
            // Every control runs through GuardControlCase (setstart-1208 A9), which reads the control's exact parent path itself
            // once the control returns and, where the control's sentinel parent must exist first, is that parent's owner.
            bool ok = GuardControlCase(sb, StartupInheritedControlLabel, runKey, false, inherited: never, omitSet: true);
            ok &= StartupMutationReceiptControl(sb);
            ok &= GuardControlCase(sb, StartupReadbackFaultControlLabel, runKey, false, fault: "readback");
            ok &= GuardControlCase(sb, StartupRestoreFaultControlLabel, runKey, false, fault: "restore");
            ok &= GuardControlCase(sb, StartupOwnershipControlLabel, runKey, true);
            ok &= GuardControlCase(sb, StartupForeignControlLabel, runKey, false, foreignOccupant: true);
            ok &= GuardControlCase(sb, StartupReadFaultControlLabel, runKey, true, readFault: "parent");
            ok &= GuardControlCase(sb, StartupCaptureFaultControlLabel, runKey, true, fixtureFault: "redirect capture");
            ok &= GuardControlCase(sb, StartupOtherOwnerFaultControlLabel, runKey, false, foreignOccupant: true,
                fixtureFault: "other owner's sentinel");
            // A14: a parent another owner makes under the same name once the control has released its own must survive the
            // owner's fallback, which deletes only a claim the control's cleanup did not discharge.
            ok &= GuardControlCase(sb, StartupReplacementControlLabel, runKey, true, replaceAfterRelease: true);
            // A14: a second failure beside the expected capture failure is not absorbed by it. Each witness runs the capture
            // fault control with one more fault in a private report: that control must fail, naming both.
            ok &= SecondFaultWitness(sb, StartupRestoreWitnessLabel, runKey, "redirect restore", "restore failure 'the redirect restore read threw");
            ok &= SecondFaultWitness(sb, StartupFinalReadWitnessLabel, runKey, "final redirect", "final read failure 'the final redirect read threw");
            // The case-level check: an identity case handed a key that is not the run-wide redirect refuses before it seeds.
            var inner = new StringBuilder();
            bool ran = LoadedModuleIdentityCase(inner, IdentityKind.ChangedId, never);
            string after = Environment.GetEnvironmentVariable(StartupTestKeyVariable);
            ok &= Check(sb, StartupCaseExactControlLabel + " (returned " + ran + ", redirect after '" + after + "')",
                !ran && inner.ToString().Contains("(not run: the run-wide startup redirect is not this run's key)") &&
                !inner.ToString().Contains("PASS: ") && after == runKey);
            return ok;
        }

        internal const string StartupForeignControlLabel =
            "startup guard control: a branded parent another owner creates after the absence check is left to that owner and runs no case";
        internal const string StartupReadFaultControlLabel =
            "startup guard control: a read that throws after the run is a failure naming the read, and the control's own parent is still deleted";
        internal const string StartupCaptureFaultControlLabel =
            "startup guard control: a redirect capture that throws after the claim is a failure naming it, and the claimed parent is still deleted";
        internal const string StartupOtherOwnerFaultControlLabel =
            "startup guard control: another owner's sentinel capture that throws is a failure naming it, and that owner's parent is still deleted";
        internal const string StartupReplacementControlLabel =
            "startup guard control: a parent another owner makes under the same name after the control's release survives the owner's fallback";
        internal const string StartupRestoreWitnessLabel =
            "startup guard control witness: a redirect restore that throws beside the expected capture failure fails the control, and both are named";
        internal const string StartupFinalReadWitnessLabel =
            "startup guard control witness: a final redirect read that throws beside the expected capture failure fails the control, and both are named";

        private static bool SecondFaultWitness(StringBuilder sb, string label, string runKey, string secondFault, string named)
        {
            var report = new StringBuilder();
            bool control = GuardControlCase(report, StartupCaptureFaultControlLabel, runKey, true, fixtureFault: "redirect capture",
                secondFault: secondFault);
            // The control's own label is shortened here, so a run that fails that control and this witness together names
            // each once.
            string text = report.ToString().Trim().Replace(StartupCaptureFaultControlLabel, "the capture fault control");
            // The fault skipped a restore or a read the control would have made; the run-wide redirect is still this run's key.
            string redirect = Environment.GetEnvironmentVariable(StartupTestKeyVariable);
            return Check(sb, label + " (the control returned " + control + ", redirect after '" + redirect + "': " + text + ")",
                !control && text.Contains("capture failure 'the redirect capture read threw") && text.Contains(named) &&
                text.Contains("read after the control returned: absent") && redirect == runKey);
        }

        // The owner's receipt for a control parent GuardControlCase claimed (A14). It stays outstanding until the control's own
        // cleanup has deleted the parent by it, so the owner's fallback deletes only a claim nothing has discharged.
        private sealed class ControlParentReceipt { internal bool Outstanding; }

        /// <summary>
        /// One guard control (setstart-1208 A9). Its parent's name is chosen here, so this reads that exact path itself once
        /// the control has returned: residue is seen apart from the control's own report. With ownParent this is also the
        /// sentinel parent's owner: it claims the parent (RegCreateKeyEx, kept only on REG_CREATED_NEW_KEY) before the
        /// control runs, lends the control that receipt, and deletes by it in a finally that nothing the control does can
        /// skip, after its own read. No other key is read or deleted.
        /// </summary>
        private static bool GuardControlCase(StringBuilder sb, string label, string runKey, bool ownParent, string inherited = null,
            bool omitSet = false, string fault = null, bool foreignOccupant = false, string readFault = null, string fixtureFault = null,
            string secondFault = null, bool replaceAfterRelease = false)
        {
            string parent = SelfTestRegistryParentPrefix + Guid.NewGuid().ToString("N");
            var inner = new StringBuilder();
            var receipt = new ControlParentReceipt();
            bool controlOk = false, residue = false, replacementReceipt = false, replacementKept = false, replacementRemoved = true;
            string escaped = null, residueFailure = null, releaseFailure = null, replacementFailure = null;
            using (var existing = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(parent, false))
                if (existing != null) return Check(sb, label + " (not run: its fresh parent HKCU\\" + parent + " already exists)", false);
            try   // a replacement owner's lifetime (A14): from its claim below to its own receipt-bound delete
            {
                try
                {
                    if (ownParent && !(receipt.Outstanding = ClaimControlParent(parent, true)))
                        return Check(sb, label + " (not run: HKCU\\" + parent + " could not be claimed as a new key)", false);
                    try
                    {
                        controlOk = StartupGuardControl(inner, label, runKey, parent, receipt, inherited, omitSet, fault, foreignOccupant,
                            readFault, fixtureFault, secondFault);
                    }
                    catch (Exception ex) { escaped = ex.GetType().Name + ": " + ex.Message; }
                    try { using (var left = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(parent, false)) residue = left != null; }
                    catch (Exception ex) { residueFailure = ex.GetType().Name + ": " + ex.Message; }
                    // The seam: another owner takes the same name after the absence read, holding its own receipt.
                    if (replaceAfterRelease && (replacementReceipt = ClaimControlParent(parent)))
                        using (var made = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(parent + @"\SelfTest\Run"))
                            made.SetValue("sentinel", "replacement");
                }
                finally
                {
                    // The fallback, only for a claim the control's own cleanup did not discharge (a cleanup it skipped).
                    if (receipt.Outstanding)
                        try
                        {
                            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(parent, false);
                            receipt.Outstanding = false;
                            RecordMutationRegistryEvent(MutationRegistryToken(), "released", parent);
                        }
                        catch (Exception ex) { releaseFailure = ex.GetType().Name + ": " + ex.Message; }
                }
            }
            finally
            {
                if (replacementReceipt)
                {
                    try
                    {
                        using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(parent + @"\SelfTest\Run", false))
                            replacementKept = run != null && run.GetValue("sentinel") as string == "replacement";
                    }
                    catch (Exception ex) { replacementFailure = ex.GetType().Name + ": " + ex.Message; }
                    finally
                    {
                        try
                        {
                            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(parent, false);
                            using (var gone = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(parent, false)) replacementRemoved = gone == null;
                        }
                        catch (Exception) { replacementRemoved = false; }
                    }
                }
            }
            return Check(sb, label + " (control: " + (escaped != null ? "escaped " + escaped : inner.ToString().Trim()) +
                "; HKCU\\" + parent + " read after the control returned: " + (residueFailure ?? (residue ? "present" : "absent")) +
                (releaseFailure != null ? "; the owner's release threw " + releaseFailure : "") +
                (replaceAfterRelease ? "; a replacement made after the release: claimed " + replacementReceipt + ", kept " + replacementKept +
                    (replacementFailure != null ? " (its read threw " + replacementFailure + ")" : "") + ", removed by its owner " + replacementRemoved : "") + ")",
                controlOk && escaped == null && residueFailure == null && !residue && releaseFailure == null &&
                (!replaceAfterRelease || (replacementReceipt && replacementKept && replacementFailure == null && replacementRemoved)));
        }

        // A claim made the way ClaimStartupParent makes the guard's: one RegCreateKeyEx, kept only when Windows says this
        // call created the key. That disposition is the receipt its owner deletes by (setstart-1208, A7).
        private static bool ClaimControlParent(string parent, bool caseOwner = false)
        {
            if (!IsSelfTestParentName(parent)) return false;
            if (CreateStartupParent(parent, caseOwner, out int disposition) != 0) return false;
            return disposition == RegCreatedNewKey;
        }

        private static void StartupReadFault(string readFault, string step)
        {
            if (readFault == step) throw new InvalidOperationException("injected " + step + " read fault (startup guard control)");
        }

        // A read or capture after the claim: a throw is this control's failure, naming the step, and never skips a cleanup.
        private static string StartupControlRead(string failures, string readFault, string step, Action read)
        {
            try
            {
                StartupReadFault(readFault, step);
                read();
                return failures;
            }
            catch (Exception ex) { return (failures == null ? "" : failures + "; ") + "the " + step + " read threw " + ex.GetType().Name + ": " + ex.Message; }
        }

        /// <summary>The control itself. `owned` is the receipt GuardControlCase lent it for a sentinel parent it claimed; the
        /// simulated other owner claims inside the run and holds its own. Each owner's lifetime, from its claim through every
        /// capture, is inside a try whose finally is that owner's receipt-bound delete (A9).</summary>
        private static bool StartupGuardControl(StringBuilder sb, string label, string runKey, string parent, ControlParentReceipt receipt,
            string inherited, bool omitSet, string fault, bool foreignOccupant, string readFault, string fixtureFault, string secondFault)
        {
            var inner = new StringBuilder();
            bool owned = receipt != null && receipt.Outstanding;
            bool result = false, entered = false, foreignReceipt = false, parentLeft = false, cleaned = true, unownedLeft = false;
            bool foreignKept = false, foreignRemoved = true;
            string threw = null, after = null, sentinel = null, readFailure = null, captureFailure = null, cleanupFailure = null;
            string foreignFailure = null, restoreFailure = null, finalFailure = null;
            void RunUnderGuard()
            {
                try
                {
                    if (owned)
                        using (var made = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(parent + @"\SelfTest\Run"))
                            made.SetValue("sentinel", "kept");
                    // The seam: another owner creates the parent between the absence check and the run, with its own receipt.
                    if (foreignOccupant)
                    {
                        foreignReceipt = ClaimControlParent(parent);
                        if (foreignReceipt)
                            using (var made = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(parent + @"\SelfTest\Run"))
                                made.SetValue("sentinel", "foreign");
                    }
                    if (inherited != null) Environment.SetEnvironmentVariable(StartupTestKeyVariable, inherited);
                    startupParentForSelfTest = parent;
                    omitStartupSetForSelfTest = omitSet;
                    startupFaultForSelfTest = fault;
                    result = RunWithStartupRedirect(inner, "startup guard control run", key => { entered = true; return true; });
                }
                catch (Exception ex) { threw = ex.GetType().Name + ": " + ex.Message; }
                finally
                {
                    startupParentForSelfTest = null;
                    omitStartupSetForSelfTest = false;
                    startupFaultForSelfTest = null;
                }
            }
            try   // the other owner's lifetime: from its claim inside the run to its own receipt-bound delete below
            {
                try   // this control's lifetime: the run and every capture, then its receipt-bound cleanup
                {
                    RunUnderGuard();
                    captureFailure = StartupControlRead(captureFailure, fixtureFault, "redirect capture", () => {
                        after = Environment.GetEnvironmentVariable(StartupTestKeyVariable); });
                    // The restore's result is its own (A14): an expected capture failure must not absorb it.
                    restoreFailure = StartupControlRead(restoreFailure, secondFault, "redirect restore", () => {
                        Environment.SetEnvironmentVariable(StartupTestKeyVariable, runKey); });
                    readFailure = StartupControlRead(readFailure, readFault, "parent", () => {
                        using (var left = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(parent, false)) parentLeft = left != null; });
                    readFailure = StartupControlRead(readFailure, readFault, "sentinel", () => {
                        using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(parent + @"\SelfTest\Run", false))
                            if (run != null) sentinel = run.GetValue("sentinel") as string; });
                }
                finally
                {
                    // Only a parent this control holds a receipt for is deleted, and the guard releases its own claim. A parent
                    // still here with no receipt is another owner's: it is named in the line below and left.
                    try
                    {
                        if (owned)
                        {
                            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(parent, false);
                            receipt.Outstanding = false;   // spent (A14): the owner's fallback must not delete this name again
                            RecordMutationRegistryEvent(MutationRegistryToken(), "released", parent);
                            using (var gone = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(parent, false)) cleaned = gone == null;
                        }
                        else
                            using (var unowned = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(parent, false)) unownedLeft = unowned != null;
                    }
                    catch (Exception ex) { cleaned = false; cleanupFailure = ex.GetType().Name + ": " + ex.Message; }
                }
            }
            finally
            {
                // The other owner, after the control's cleanup: its capture (is its sentinel still there?), then its delete.
                if (foreignReceipt)
                {
                    try
                    {
                        foreignFailure = StartupControlRead(foreignFailure, fixtureFault, "other owner's sentinel", () => {
                            using (var run = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(parent + @"\SelfTest\Run", false))
                                foreignKept = run != null && run.GetValue("sentinel") as string == "foreign"; });
                    }
                    finally
                    {
                        try
                        {
                            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(parent, false);
                            using (var gone = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(parent, false)) foreignRemoved = gone == null;
                        }
                        catch (Exception) { foreignRemoved = false; }
                    }
                }
            }
            string text = inner.ToString();
            // Named like every other read (A14): a throw here is this control's failure and keeps the diagnostics above.
            string now = null;
            finalFailure = StartupControlRead(finalFailure, secondFault, "final redirect", () => {
                now = Environment.GetEnvironmentVariable(StartupTestKeyVariable); });
            bool expected = !result && threw == null && cleaned && cleanupFailure == null && unownedLeft == foreignOccupant && now == runKey &&
                restoreFailure == null && finalFailure == null &&
                (readFault == null ? readFailure == null : readFailure != null && readFailure.Contains("the " + readFault + " read threw")) &&
                (fixtureFault == "redirect capture" ? captureFailure != null && captureFailure.Contains("the redirect capture read threw")
                    : captureFailure == null) &&
                (fixtureFault == "other owner's sentinel" ? foreignFailure != null && foreignFailure.Contains("the other owner's sentinel read threw")
                    : foreignFailure == null);
            if (inherited != null) expected &= !entered && after == inherited && !parentLeft && text.Contains("FAIL: startup guard control run ('");
            else if (fault == "readback") expected &= !entered && after == runKey && !parentLeft && text.Contains("injected readback fault");
            else if (fault == "restore") expected &= entered && after == parent + @"\SelfTest\Run" && !parentLeft && text.Contains(StartupRestoreLabel);
            else if (foreignOccupant) expected &= foreignReceipt && !owned && !entered && after == runKey && sentinel == "foreign" &&
                foreignKept == (fixtureFault == null) && foreignRemoved && text.Contains("already existed and is left intact");
            else if (owned) expected &= !entered && after == (fixtureFault == "redirect capture" ? null : runKey) && sentinel == "kept" &&
                text.Contains("already existed and is left intact");
            else expected = false;
            return Check(sb, label + " (result " + result + ", entered " + entered + ", threw " + (threw ?? "nothing") + ", redirect after '" +
                (after ?? "(not captured)") + "', parent left " + parentLeft + ", sentinel '" + (sentinel ?? "(none)") + "', receipt " + owned +
                ", unowned parent left " + unownedLeft + (foreignReceipt ? ", other owner's sentinel kept " + foreignKept + ", removed by its owner " + foreignRemoved : "") +
                ", read failure '" + (readFailure ?? "none") + "', capture failure '" + (captureFailure ?? "none") + "'" +
                (restoreFailure != null ? ", restore failure '" + restoreFailure + "'" : "") +
                (finalFailure != null ? ", final read failure '" + finalFailure + "'" : "") +
                (foreignFailure != null ? ", other owner's failure '" + foreignFailure + "'" : "") +
                ", control cleanup " + cleaned + (cleanupFailure != null ? " (" + cleanupFailure + ")" : "") + ")",
                expected);
        }

        internal const string StartupKeepsOtherLabel =
            "run at startup: an Apply that changes only the volume keeps another copy's registration";
        internal const string StartupNoRestoreLabel =
            "run at startup: an Apply that changes only the volume does not put back a registration another copy removed";
        internal const string StartupKeepsAddedLabel =
            "run at startup: an Apply that changes only the volume keeps a registration another copy added after Load";
        internal const string StartupUntickLabel = "run at startup: unticking and applying removes the registration";
        internal const string StartupTickLabel = "run at startup: ticking and applying registers this copy's executable";
        // The two denied-untick cases prove the baseline on the SAME pane (A12.6): a second Save on the descriptor whose first
        // Save was refused. A rebuilt window reloads the pane, and its Load reads the box from the best-effort IsEnabled.
        internal const string StartupDeniedUntickLabel =
            "run at startup: an untick whose write and readback were both refused, with the settings save failed too, stays a change, so the same pane's next Apply removes the registration";
        internal const string StartupFailedSaveLabel =
            "run at startup: after an Apply whose registry write held but whose settings save failed, unticking and applying removes the registration";
        internal const string StartupDeniedSavedLabel =
            "run at startup: an untick whose write and readback were both refused, with the other settings saved, stays a change, so the same pane's next Apply removes the registration";
        // The refusal each path shows, captured through OptionsShell's seam (A12.5): its words follow the registry's result and,
        // separately, the store's.
        internal const string StartupDeniedUntickWarningLabel =
            "run at startup refusal: a refused untick whose settings save failed too says the Run key could not be written and that the other settings were not saved";
        internal const string StartupDeniedSavedWarningLabel =
            "run at startup refusal: a refused untick with the other settings saved says the Run key could not be written and that they were saved";
        internal const string StartupUnconfirmedWarningLabel =
            "run at startup refusal: an untick written but not read back, with the other settings saved, says Windows could not confirm the change";
        // A15: Set returns true and writes nothing when both values are already gone, so the could-not-confirm words must not
        // claim a write, nor any particular readback result.
        internal const string StartupNoOpUnconfirmedWarningLabel =
            "run at startup refusal: an untick another copy had already made after Load, with its readback refused and the other settings saved, says only that Windows could not confirm the change and claims no write";

        private enum StartupApplyKind { KeepsOther, NoRestore, KeepsAdded, Untick, Tick, FailedSave, DeniedUntick, DeniedUntickSaved, UnconfirmedUntick, NoOpUnconfirmedUntick }

        // What the Preferences Save would have shown as its run-at-startup refusal, captured through its seam (A12). Every
        // case below runs with the seam set, so no case can put that MessageBox on the desktop, whatever a mutant does.
        private static readonly List<string> startupRefusalsShown = new List<string>();

        // N-settings-run-at-startup-redirect-01 (setstart-1208). Every Apply posts every field, so the Run-key value (shared by
        // every copy of the app) was rewritten to this copy, or removed, on an Apply that never touched the box.
        private static bool RunAtStartupApplyCases(StringBuilder sb, string expectedRunKey)
        {
            Action<string> previousRefusalSeam = Wpf.OptionsShell.ShowStartupRefusalForSelfTest;
            Wpf.OptionsShell.ShowStartupRefusalForSelfTest = text => startupRefusalsShown.Add(text);
            try
            {
                bool ok = RunAtStartupApplyCase(sb, StartupApplyKind.KeepsOther, expectedRunKey);
                ok &= RunAtStartupApplyCase(sb, StartupApplyKind.NoRestore, expectedRunKey);
                ok &= RunAtStartupApplyCase(sb, StartupApplyKind.KeepsAdded, expectedRunKey);
                ok &= RunAtStartupApplyCase(sb, StartupApplyKind.Untick, expectedRunKey);
                ok &= RunAtStartupApplyCase(sb, StartupApplyKind.Tick, expectedRunKey);
                ok &= RunAtStartupApplyCase(sb, StartupApplyKind.FailedSave, expectedRunKey);
                ok &= RunAtStartupApplyCase(sb, StartupApplyKind.DeniedUntick, expectedRunKey);
                ok &= RunAtStartupApplyCase(sb, StartupApplyKind.DeniedUntickSaved, expectedRunKey);
                ok &= RunAtStartupApplyCase(sb, StartupApplyKind.UnconfirmedUntick, expectedRunKey);
                ok &= RunAtStartupApplyCase(sb, StartupApplyKind.NoOpUnconfirmedUntick, expectedRunKey);
                return ok;
            }
            finally
            {
                Wpf.OptionsShell.ShowStartupRefusalForSelfTest = previousRefusalSeam;
                startupRefusalsShown.Clear();
            }
        }

        /// <summary>One case on its own private store and its own claimed scratch key (refused unless the run-wide redirect is
        /// exactly this run's key). The pane posts every field Load returned except Info fields, as Apply does. The run-wide
        /// key must hold no value at the end, so a case whose own redirect was lost would show here.</summary>
        private static bool RunAtStartupApplyCase(StringBuilder sb, StartupApplyKind kind, string expectedRunKey)
        {
            const string other = @"""C:\fixture\other-copy\DesktopAICompanion.exe""";
            string label = kind == StartupApplyKind.KeepsOther ? StartupKeepsOtherLabel
                : kind == StartupApplyKind.NoRestore ? StartupNoRestoreLabel
                : kind == StartupApplyKind.KeepsAdded ? StartupKeepsAddedLabel
                : kind == StartupApplyKind.Untick ? StartupUntickLabel
                : kind == StartupApplyKind.Tick ? StartupTickLabel
                : kind == StartupApplyKind.FailedSave ? StartupFailedSaveLabel
                : kind == StartupApplyKind.DeniedUntick ? StartupDeniedUntickLabel
                : kind == StartupApplyKind.DeniedUntickSaved ? StartupDeniedSavedLabel
                : kind == StartupApplyKind.UnconfirmedUntick ? StartupUnconfirmedWarningLabel : StartupNoOpUnconfirmedWarningLabel;
            bool denied = kind == StartupApplyKind.DeniedUntick || kind == StartupApplyKind.DeniedUntickSaved;
            // A15's no-op untick: both values are removed after Load, so Set(false) completes without writing anything.
            bool noOp = kind == StartupApplyKind.NoOpUnconfirmedUntick;
            bool unconfirmed = kind == StartupApplyKind.UnconfirmedUntick || noOp;
            bool faulted = denied || unconfirmed;
            // A denied case grades its refusal on a line of its own; each unconfirmed case is only its refusal.
            string warningLabel = kind == StartupApplyKind.DeniedUntick ? StartupDeniedUntickWarningLabel
                : kind == StartupApplyKind.DeniedUntickSaved ? StartupDeniedSavedWarningLabel : null;
            string warningDetail = "(not run)";
            bool warningPassed = false;
            startupRefusalsShown.Clear();
            string runWide = Environment.GetEnvironmentVariable(StartupTestKeyVariable);
            if (!StartupRedirectIsExactly(runWide, expectedRunKey))
                return Check(sb, label + " (not run: the run-wide startup redirect is not this run's key)", false);
            var scratch = Path.Combine(Path.GetTempPath(), "dp-pref-startup-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(scratch, "settings.json");
            LocalData previous = Program.MyData;
            string library = AppPaths.LibraryOverrideForSelfTest;
            string detail = "(not run)";
            bool ok = false, passed = false;
            try
            {
                Directory.CreateDirectory(scratch);
                AppPaths.LibraryOverrideForSelfTest = scratch;
                LocalData data = Program.MyData = new LocalData(new AppSettingsStore(path, new string[0]));
                if (!data.SetVolume(0.5)) throw new IOException("Could not write the case's settings.");
                ok = RunWithStartupRedirect(sb, "startup isolation guard: the run-at-startup case's own claimed scratch key is in effect before it seeds", ownRunKey =>
                {
                    string Value()
                    {
                        using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ownRunKey, false))
                            return key == null ? null : key.GetValue(StartupRegistration.ValueName) as string;
                    }
                    void Seed(string seed)
                    {
                        using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(ownRunKey))
                        {
                            if (seed == null) key.DeleteValue(StartupRegistration.ValueName, false);
                            else key.SetValue(StartupRegistration.ValueName, seed);
                        }
                    }
                    bool seeded = kind == StartupApplyKind.KeepsOther || kind == StartupApplyKind.NoRestore || kind == StartupApplyKind.Untick ||
                        faulted;
                    Seed(seeded ? other : null);
                    var pane = Wpf.OptionsShell.BuildPreferencesPane(new KeyValuePair<string, string>[0],
                        () => new List<KeyValuePair<string, string>>(), null, () => new List<CompanionCountEntry>());
                    IReadOnlyDictionary<string, string> shown = pane.Load();
                    var info = new HashSet<string>(pane.Schema.Where(f => f.Kind == SettingKind.Info).Select(f => f.Id));
                    var post = shown.Where(p => !info.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);
                    string shownStartup = shown.TryGetValue("runAtStartup", out string s) ? s : "(absent)";
                    post["volume"] = shown["volume"] == "3" ? "4" : "3";
                    if (kind == StartupApplyKind.NoRestore) Seed(null);         // another copy unregistered after Load
                    if (kind == StartupApplyKind.KeepsAdded) Seed(other);       // another copy registered after Load
                    string valuesBeforeSave = "(not read)";
                    if (noOp)
                    {
                        // A15: another copy unregistered after Load, under both names, so the untick below is already in
                        // effect and Set(false) completes without a write.
                        using (var runKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(ownRunKey))
                        {
                            runKey.DeleteValue(StartupRegistration.ValueName, false);
                            runKey.DeleteValue(StartupRegistration.LegacyValueName, false);
                        }
                        using (var runKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ownRunKey, false))
                            valuesBeforeSave = runKey == null ? "no key"
                                : runKey.GetValue(StartupRegistration.ValueName) == null && runKey.GetValue(StartupRegistration.LegacyValueName) == null
                                    ? "none" : "a value";
                    }
                    if (kind == StartupApplyKind.Untick || faulted) post["runAtStartup"] = "false";
                    if (kind == StartupApplyKind.Tick || kind == StartupApplyKind.FailedSave) post["runAtStartup"] = "true";
                    // N-settings-run-at-startup-redirect-01 (testres-1209): a volume-only Apply must POST the unchanged box, as
                    // the real Collect does, or the Save below never reaches the Run-key branch and the case passes on the
                    // pre-fix code. Read from what is posted, not from what Load showed.
                    bool volumeOnly = kind == StartupApplyKind.KeepsOther || kind == StartupApplyKind.NoRestore ||
                        kind == StartupApplyKind.KeepsAdded;
                    string postedStartup = post.TryGetValue("runAtStartup", out string posted) ? posted : "(absent)";
                    bool applied, firstApplied = true, firstValueHeld = true;
                    if (kind == StartupApplyKind.FailedSave)
                    {
                        // The settings file is held open without write or delete sharing, so the JSON save fails while the
                        // registry write before it holds; then the lock is released and the box is unticked and applied again.
                        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                            firstApplied = pane.Save(post);
                        firstValueHeld = Value() != null;
                        post["runAtStartup"] = "false";
                    }
                    var firstRefusals = new List<string>();
                    if (faulted)
                    {
                        // A8: the write and every read of this case's own redirected key throw, as a denied key's do (a
                        // StartupRegistration seam; no ACL changes). In the A8 case the settings save fails too; in the A12
                        // case it succeeds, and the refusal must still be said. In the unconfirmed cases only the reads throw,
                        // so Set completes (with a write, or with nothing to write in A15's no-op case) and its readback is
                        // refused. Then the faults (and the lock) are cleared and the same pane applies the same values again.
                        try
                        {
                            StartupRegistration.FaultKeyForSelfTest = ownRunKey;
                            StartupRegistration.FaultReadsOnlyForSelfTest = unconfirmed;
                            if (kind == StartupApplyKind.DeniedUntick)
                            {
                                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                                    firstApplied = pane.Save(post);
                            }
                            else firstApplied = pane.Save(post);
                        }
                        finally
                        {
                            StartupRegistration.FaultKeyForSelfTest = null;
                            StartupRegistration.FaultReadsOnlyForSelfTest = false;
                        }
                        firstValueHeld = Value() != null;
                        firstRefusals.AddRange(startupRefusalsShown);
                        startupRefusalsShown.Clear();
                    }
                    applied = pane.Save(post);
                    var refusals = new List<string>(startupRefusalsShown);
                    string value = Value();
                    string mine = "\"" + System.Windows.Forms.Application.ExecutablePath + "\"";
                    bool expectedValue = kind == StartupApplyKind.KeepsOther || kind == StartupApplyKind.KeepsAdded ? value == other
                        : kind == StartupApplyKind.Tick ? value == mine : value == null;
                    // The store's result and the registry's are read apart (A12.5): the first Apply's own result, and whether
                    // the value was still there after it.
                    bool firstHeld = kind == StartupApplyKind.FailedSave || kind == StartupApplyKind.DeniedUntick ? !firstApplied && firstValueHeld
                        : kind == StartupApplyKind.DeniedUntickSaved ? firstApplied && firstValueHeld
                        : unconfirmed ? firstApplied && !firstValueHeld : true;
                    string Shown(List<string> said) { return "[" + string.Join(" | ", said.Select(r => r.Replace("\r", " ").Replace("\n", " "))) + "]"; }
                    detail = "(Load showed '" + shownStartup + "'" + (volumeOnly ? ", posted '" + postedStartup + "'" : "") +
                        ", Apply " + applied +
                        (kind == StartupApplyKind.FailedSave || faulted ? ", first Apply " + firstApplied +
                            " with the registry value " + (firstValueHeld ? "present" : "absent") : "") +
                        (faulted ? ", the first Apply's refusals " + firstRefusals.Count + " " + Shown(firstRefusals) : "") +
                        (noOp ? ", values before the first Apply: " + valuesBeforeSave : "") +
                        ", the Apply's refusals " + refusals.Count +
                        ", the case's key now holds " + (value ?? "no value") + ")";
                    passed = applied && expectedValue && shownStartup == (seeded ? "true" : "false") && firstHeld &&
                        (!noOp || valuesBeforeSave == "none") &&
                        (!volumeOnly || postedStartup == (seeded ? "true" : "false"));
                    if (faulted)
                    {
                        // A12.5: the first Apply says its refusal once, in the words for what the registry did (refused the
                        // write, or took it and could not show it back) and, apart from that, for what the store did; the
                        // Apply that then confirms the untick says nothing.
                        string registryWords = unconfirmed ? "Windows could not confirm the change to \"Run at Windows startup\""
                            : "Windows refused the change to \"Run at Windows startup\": the HKCU Run key could not be written.";
                        string storeWords = kind == StartupApplyKind.DeniedUntick ? "The other settings could not be saved either."
                            : "The other settings were saved.";
                        warningPassed = firstRefusals.Count == 1 && firstRefusals[0].Contains(registryWords) &&
                            firstRefusals[0].Contains(storeWords) && refusals.Count == 0;
                        string claimsWrite = "";
                        if (noOp)
                        {
                            // A15.2: exactly the could-not-confirm sentence, then the sentence for the store's own result
                            // (the first Apply's return), and the word "written" nowhere: nothing was written.
                            string storeResult = firstApplied ? "The other settings were saved." : "The other settings could not be saved either.";
                            bool wrote = firstRefusals.Any(r => r.IndexOf("written", StringComparison.OrdinalIgnoreCase) >= 0);
                            warningPassed = firstRefusals.Count == 1 && !wrote &&
                                firstRefusals[0] == "Windows could not confirm the change to \"Run at Windows startup\".\n\n" + storeResult &&
                                refusals.Count == 0;
                            claimsWrite = ", claims a write " + wrote;
                        }
                        warningDetail = "(first Apply " + firstApplied + ", it showed " + firstRefusals.Count + " " + Shown(firstRefusals) +
                            claimsWrite + ", the next Apply showed " + refusals.Count + " " + Shown(refusals) + ")";
                        if (unconfirmed) passed &= warningPassed;
                        if (noOp) detail += " (" + claimsWrite.TrimStart(',', ' ') + ")";
                    }
                    return true;
                });
            }
            catch (Exception ex) { detail = "(threw " + ex.GetType().Name + ": " + ex.Message + ")"; }
            finally
            {
                Program.MyData = previous;
                AppPaths.LibraryOverrideForSelfTest = library;
            }
            try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
            catch (Exception ex) { detail += " (cleanup: " + ex.GetType().Name + ": " + ex.Message + ")"; passed = false; }
            string runWideValue;
            using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(expectedRunKey, false))
                runWideValue = key == null ? null : key.GetValue(StartupRegistration.ValueName) as string;
            bool caseOk = Check(sb, label + " " + detail + (runWideValue != null ? " (the run-wide key holds " + runWideValue + ")" : ""),
                ok && passed && runWideValue == null);
            if (warningLabel != null) caseOk &= Check(sb, warningLabel + " " + warningDetail, ok && warningPassed);
            return caseOk;
        }

        // Exercise the schema's Load/Save without a window or hardware. Post the three enum
        // values just as Apply does, but leave the unrelated Windows startup registration out.
        private static bool PreferencesSelectionChecks(StringBuilder sb, string startupRunKey)
        {
            const string speaker = "defaultSpeakingCompanion", module = "triggerSpeech", device = "audioDevice";
            const string missingModule = "absent-module";
            const string audioId = "21111111-1111-1111-1111-111111111111";
            const string missingAudio = "31111111-1111-1111-1111-111111111111";
            const string newerAudio = "41111111-1111-1111-1111-111111111111";
            var scratch = Path.Combine(Path.GetTempPath(), "dp-pref-select-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(scratch, "settings.json");
            LocalData previous = Program.MyData;
            string library = AppPaths.LibraryOverrideForSelfTest;
            LocalData ReadDisk() { return new LocalData(new AppSettingsStore(path, new string[0])); }
            bool ok = true;
            try
            {
                // V04 grades a display-name collision, not the wording, so the colliding name is whatever label the builder
                // gives a saved module that is not loaded; the wording is graded by TriggerSpeechWithoutResponderCase. A
                // missing map registration is named here rather than thrown out of the fixture; whether the label is
                // listed is V04's own check below.
                List<string> missingLabels;
                Dictionary<string, string> missingLabelToModule, missingModuleToLabel;
                Wpf.OptionsShell.BuildTriggerSpeechOptions(out missingLabels, out missingLabelToModule, out missingModuleToLabel,
                    missingModule, () => new List<KeyValuePair<string, string>>(), () => new List<KeyValuePair<string, string>>());
                string missingLabel;
                if (!missingModuleToLabel.TryGetValue(missingModule, out missingLabel))
                    throw new InvalidOperationException("V04 fixture: BuildTriggerSpeechOptions registered no moduleToLabel entry for the saved module '" +
                        missingModule + "'");
                if (!missingLabelToModule.ContainsKey(missingLabel))
                    throw new InvalidOperationException("V04 fixture: BuildTriggerSpeechOptions registered no labelToModule entry for the label '" +
                        missingLabel + "' of the saved module '" + missingModule + "'");
                Directory.CreateDirectory(scratch);
                AppPaths.LibraryOverrideForSelfTest = scratch;
                LocalData data = Program.MyData = ReadDisk();
                if (!data.SetDefaultSpeakingPet("absent-speaker") || !data.SetTriggerSpeechModule("", missingModule) ||
                    !data.SetAudioDeviceId(missingAudio))
                    throw new IOException("Could not seed unavailable choices.");
                var devices = new[] { new KeyValuePair<string, string>(Guid.Empty.ToString(), "System default"),
                    new KeyValuePair<string, string>(audioId, "Fixture output") };
                var responders = new List<KeyValuePair<string, string>> {
                    new KeyValuePair<string, string>("other-module", missingLabel) };
                var audioChanges = new List<string>();
                var pane = Wpf.OptionsShell.BuildPreferencesPane(devices, () => responders, audioChanges.Add,
                    () => new List<CompanionCountEntry> { new CompanionCountEntry { Id = "fixture-speaker", Count = 1 } });
                var shown = pane.Load();
                var speechField = pane.Schema.Single(f => f.Id == module);
                var deviceField = pane.Schema.Single(f => f.Id == device);
                // The on-screen pet, not the default and not the absent saved speaker's own entry.
                string alternateSpeaker = pane.Schema.Single(f => f.Id == speaker).Options
                    .Single(s => s != Wpf.OptionsShell.SpeakerDefaultLabel &&
                        !s.EndsWith(Wpf.OptionsShell.SpeakerAbsentSuffix, StringComparison.Ordinal));
                string otherLabel = missingLabel + " (other-module)";
                ok &= Check(sb, "V04 missing module is a selectable option even on a display-name collision",
                    speechField.Options.Count(s => s == missingLabel) == 1 && speechField.Options.Contains(otherLabel));
                bool missingSelected = shown[module] == missingLabel;
                // How the absent saved speaker and device are SHOWN is AbsentChoiceDefaultCase's to grade, one field
                // each (N-settings-absent-choice-default-01), so this fixture does not stop on it.
                if (!deviceField.Options.Contains("Fixture output")) throw new InvalidDataException("Unexpected fixture options.");

                // The tray and Preferences share this LocalData. An unconditional stale module setter
                // would write the old missing ID even when the new dropdown displays that ID correctly.
                if (!data.SetTriggerSpeechModule("", "newer-module") || !data.SetDefaultSpeakingPet("newer-speaker") ||
                    !data.SetAudioDeviceId(newerAudio)) throw new IOException("Could not simulate a later tray change.");
                bool newSpeech = !data.GetSpeechEnabled();
                bool posted = pane.Save(new Dictionary<string, string> {
                    { speaker, shown[speaker] }, { module, shown[module] }, { device, shown[device] },
                    { "speech", newSpeech ? "true" : "false" } });
                var disk = ReadDisk();
                ok &= Check(sb, "C21 unrelated Apply writes the changed speech setting", posted && disk.GetSpeechEnabled() == newSpeech);
                ok &= Check(sb, "C21 unrelated Apply preserves the speaker", posted && disk.GetDefaultSpeakingPet() == "newer-speaker");
                ok &= Check(sb, "C21 unrelated Apply preserves the trigger module", posted && disk.GetTriggerSpeechModule("") == "newer-module");
                ok &= Check(sb, "C21 unrelated Apply preserves the audio device", posted &&
                    disk.GetAudioDeviceId() == newerAudio && audioChanges.Count == 0);

                if (!data.SetTriggerSpeechModule("", missingModule)) throw new IOException("Could not restore the missing ID.");
                pane.Load();
                bool cleared = pane.Save(new Dictionary<string, string> { { module, Wpf.OptionsShell.TriggerSpeechDefaultLabel } });
                ok &= Check(sb, "V04 Load selects the missing module and explicit Default clears its ID",
                    missingSelected && cleared && ReadDisk().GetTriggerSpeechModule("") == "");
                // The explicit-choice controls start from a known durable state even if the earlier clear failed.
                if (!data.SetTriggerSpeechModule("", "")) throw new IOException("Could not seed the explicit-choice control.");
                pane.Load();
                bool chosen = pane.Save(new Dictionary<string, string> {
                    { speaker, alternateSpeaker }, { module, missingLabel }, { device, "Fixture output" } });
                disk = ReadDisk();
                bool changed = chosen && disk.GetDefaultSpeakingPet() == "fixture-speaker" &&
                    disk.GetTriggerSpeechModule("") == "other-module" &&
                    disk.GetAudioDeviceId() == audioId && audioChanges.LastOrDefault() == audioId;
                // The colliding responder loses its suffix once the missing ID is no longer saved.
                // Rebuild with an unavailable ID so the actual field includes both exact labels again.
                if (!data.SetTriggerSpeechModule("", missingModule)) throw new IOException("Could not prepare both module labels.");
                pane.Load();
                bool other = pane.Save(new Dictionary<string, string> { { module, otherLabel } });
                bool resolvedOther = other && ReadDisk().GetTriggerSpeechModule("") == "other-module";
                bool back = pane.Save(new Dictionary<string, string> { { module, missingLabel } });
                bool resolvedMissing = back && ReadDisk().GetTriggerSpeechModule("") == missingModule;
                ok &= Check(sb, "V04 choosing either colliding label round-trips its own module ID", resolvedOther && resolvedMissing);

                // No intervening Load: going back to the option shown before the first Apply is deliberate.
                pane.Load();
                bool defaults = pane.Save(new Dictionary<string, string> {
                    { speaker, Wpf.OptionsShell.SpeakerDefaultLabel }, { device, "System default" } });
                bool selectedAgain = pane.Save(new Dictionary<string, string> {
                    { speaker, alternateSpeaker }, { device, "Fixture output" } });
                disk = ReadDisk();
                ok &= Check(sb, "C21 successive Applies can explicitly change selections back", changed && defaults &&
                    selectedAgain && disk.GetDefaultSpeakingPet() == "fixture-speaker" && disk.GetAudioDeviceId() == audioId);
                responders.Add(new KeyValuePair<string, string>(missingModule, "Restored module"));
                var reloaded = pane.Load();
                ok &= Check(sb, "V04 reinstall shows the installed responder name on reload",
                    reloaded[module] == "Restored module" && speechField.Options.Contains("Restored module"));
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXC: preferences selection: " + ex.GetType().Name + ": " + ex.Message);
                ok = false;
            }
            finally
            {
                Program.MyData = previous;
                AppPaths.LibraryOverrideForSelfTest = library;
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
                catch (IOException ex) { sb.AppendLine("EXC: preferences cleanup: " + ex.Message); ok = false; }
                catch (UnauthorizedAccessException ex) { sb.AppendLine("EXC: preferences cleanup: " + ex.Message); ok = false; }
            }
            // Its own stores, after the shared fixture, so a throw above cannot skip it and it cannot skip a check above.
            bool speakerCase = AbsentChoiceDefaultCase(sb, speakerField: true);
            bool deviceCase = AbsentChoiceDefaultCase(sb, speakerField: false);
            bool noDeviceCase = AbsentChoiceDefaultCase(sb, speakerField: false, noEnumeratedDevices: true);
            bool silentModule = TriggerSpeechWithoutResponderCase(sb);
            bool copyLeg = CorruptPrimaryLeg(sb, copyFails: true);
            bool deleteLeg = CorruptPrimaryLeg(sb, copyFails: false);
            bool unreadable = UnreadableRefusalCases(sb);
            bool traySpeech = TraySpeechInstalledCase(sb);
            bool throwingNeighbour = LoadedModuleIdentityCase(sb, IdentityKind.ThrowingNeighbour, startupRunKey);
            bool changedId = LoadedModuleIdentityCase(sb, IdentityKind.ChangedId, startupRunKey);
            bool ownInfoThrows = LoadedModuleIdentityCase(sb, IdentityKind.OwnInfoThrows, startupRunKey);
            bool ownInfoMissing = LoadedModuleIdentityCase(sb, IdentityKind.OwnInfoMissing, startupRunKey);
            bool responderNames = ResponderNamesCase(sb);
            bool startupGuard = StartupGuardControls(sb, startupRunKey);
            bool runAtStartup = RunAtStartupApplyCases(sb, startupRunKey);
            return ok && speakerCase && deviceCase && noDeviceCase && silentModule && copyLeg && deleteLeg && unreadable && traySpeech &&
                throwingNeighbour && changedId && ownInfoThrows && ownInfoMissing && responderNames && startupGuard && runAtStartup;
        }

        internal const string UnreadableApplyLabel = "unreadable refusal: Preferences Apply names the unreadable settings file";
        internal const string UnreadableBuiltInSoundLabel = "unreadable refusal: Use the built-in sound names the unreadable settings file";
        internal const string UnreadableSoundChoiceLabel = "unreadable refusal: a chosen notification sound names the unreadable settings file";
        internal const string UnreadableResetLabel = "unreadable refusal: Reset to default settings names the unreadable settings file";
        internal const string UnreadableEggLabel = "unreadable refusal: the Companions pane's Arrive as an egg names the unreadable settings file";
        internal const string UnreadableSwitchLabel = "unreadable refusal: a Companions pane switch names the unreadable settings file";
        internal const string UnreadableUseLabel = "unreadable refusal: Use names the unreadable settings file";
        internal const string UnreadableUseRestoreLabel = "unreadable refusal: a Use whose restore is refused names the unreadable settings file";
        internal const string UnreadableDropLabel = "unreadable refusal: a dropped pet whose save is refused names the unreadable settings file";
        internal const string UnreadableSoundLinkLabel = "unreadable refusal: a companion's sound link names the unreadable settings file";
        internal const string UnreadableSizeLabel = "unreadable refusal: a companion's size slider names the unreadable settings file";
        internal const string UnreadableScreenLabel = "unreadable refusal: a companion's screen choice names the unreadable settings file";
        internal const string StaleRefusalLabel = "stale refusal: a card setter that made no store write does not show an earlier refusal";
        internal const string UnreadableTraySpeechLabel = "unreadable refusal: a tray speech choice names the unreadable settings file";
        internal const string UnreadableTrayResetLabel = "unreadable refusal: the tray's Reset all companions names the unreadable settings file";
        internal const string UnreadableMixLabel = "unreadable refusal: the on-screen mix save names the unreadable settings file";
        internal const string UnreadableStartupCommitLabel = "unreadable refusal: the startup pet commit names the unreadable settings file";
        internal const string UnreadableStagedPetLabel = "unreadable refusal: the staged-pet write names the unreadable settings file";
        internal const string WorkerRefusalLabel =
            "refusal attribution: a background worker's refused write does not attach to the settings window's Apply";

        /// <summary>
        /// N-settings-unreadable-refusal-01. While settings.json is unreadable every save is refused, and the callers said a
        /// generic "could not be saved" or nothing. One case per user-visible caller, each on its own private store whose
        /// settings.json is made unreadable after the load: each drives the caller as the user would reach it and asserts the
        /// text it shows starts with that caller's own words and names the file. Three callers compose their text in a
        /// helper because the shown surface is a MessageBox or needs a running host: the window's Apply
        /// (OptionsWindow.ApplyFailureText), the pane's Use (CompanionsPaneControl.WithSaveRefusal) and a dropped pet
        /// (FormCompanion.DroppedPetRejectedText); their cases drive the real write and then that helper. The pane's sound
        /// link and size slider save through Program.Mainthread (StartUp.SetPetSound and SetPetScalePercent), which needs a
        /// running host, so their cases drive the real control with SavePetSound and SavePetSize set to the store call
        /// those two make. A last case grades the freshness compare: a card setter that returns false without a write does
        /// not show the refusal an earlier save met.
        /// </summary>
        private static bool UnreadableRefusalCases(StringBuilder sb)
        {
            var noPairs = new List<KeyValuePair<string, string>>();
            OptionsPane Prefs() { return Wpf.OptionsShell.BuildPreferencesPane(new KeyValuePair<string, string>[0], () => noPairs, null,
                () => new List<CompanionCountEntry>(), () => noPairs); }
            bool ok = true;
            ok &= UnreadableCase(sb, UnreadableApplyLabel, Wpf.OptionsWindow.ApplyFailedText, (data, scratch) =>
            {
                var pane = Prefs();
                pane.Load();
                int before = data.SaveAttempts;
                bool saved = pane.Save(new Dictionary<string, string> { { "speech", data.GetSpeechEnabled() ? "false" : "true" } });
                // A module pane's Apply writes no host settings: the attempt count does not move and the text stays generic.
                string modulePane = Wpf.OptionsWindow.ApplyFailureText(data, data.SaveAttempts);
                if (saved) return "the Apply saved";
                if (modulePane != Wpf.OptionsWindow.ApplyFailedText) return "a module pane's text was '" + modulePane + "'";
                return Wpf.OptionsWindow.ApplyFailureText(data, before);
            });
            ok &= UnreadableCase(sb, UnreadableBuiltInSoundLabel, "✗ that couldn't be saved; the notification sound is unchanged.",
                (data, scratch) => Prefs().Actions.Single(a => a.Label == "Use the built-in sound").InvokeAsync().Result);
            ok &= UnreadableCase(sb, UnreadableSoundChoiceLabel, "✗ that path couldn't be saved.", (data, scratch) =>
            {
                string wav = Path.Combine(scratch, "chime.wav");
                File.WriteAllBytes(wav, AudioOutputSelfTest.PcmWav(AudioOutputSelfTest.Tone(44100, 2, 4410), 44100, 2));
                return Wpf.OptionsShell.ApplyNotificationSoundChoice(wav);
            });
            ok &= UnreadableCase(sb, UnreadableResetLabel, "Reset failed: the settings could not be saved, so nothing was changed.",
                (data, scratch) =>
                {
                    // Reset writes the Run key once its commit succeeds. A probe proves the store refuses first, so this
                    // case can never reach the registry, whatever a mutant does to the refusal.
                    if (data.SetVolume(data.GetVolume() > 0.5f ? 0.25 : 0.75) || data.LastSaveRefusal == null)
                        return "the probe save was not refused for an unreadable file, so Reset was not run";
                    return Wpf.OptionsShell.ResetToDefaultSettingsForSelfTest();
                });
            ok &= UnreadableCase(sb, UnreadableEggLabel,
                "Couldn't confirm the requested change to Arrive as an egg for Fixture egg. The current value is on.", (data, scratch) =>
                {
                    var pane = new Wpf.CompanionsPaneControl(() => new System.Windows.Forms.Screen[0]);
                    var box = (System.Windows.Controls.CheckBox)pane.BuildEggArrivalRow("fixture-egg", "Fixture egg", true);
                    if (box.IsChecked != true) return "the egg box did not start on";
                    box.IsChecked = false;
                    return pane.StatusTextForSelfTest;
                });
            ok &= UnreadableCase(sb, UnreadableSwitchLabel,
                "Couldn't confirm the requested change to Breeding for Fixture tick. The current value is on.", (data, scratch) =>
                {
                    var pane = new Wpf.CompanionsPaneControl(() => new System.Windows.Forms.Screen[0]);
                    var rows = new List<Shimeji.TickSettingRow> {
                        new Shimeji.TickSettingRow { Key = Shimeji.TickTypeSwitches.Breeding, Label = "Breeding", DefaultOn = true } };
                    var panel = (System.Windows.Controls.Panel)pane.BuildTickSwitchRows("fixture-tick", "Fixture tick", rows);
                    var box = (System.Windows.Controls.CheckBox)panel.Children[0];
                    if (box.IsChecked != true) return "the switch did not start on";
                    box.IsChecked = false;
                    return pane.StatusTextForSelfTest;
                });
            foreach (bool restore in new[] { false, true })
            {
                ok &= UnreadableCase(sb, restore ? UnreadableUseRestoreLabel : UnreadableUseLabel,
                    restore ? "Couldn't apply that companion: Couldn't apply the companion or restore the previous active companion choice."
                            : "Couldn't apply that companion: Could not save the active companion choice.", (data, scratch) =>
                    {
                        const string picked = "fixture-picked";
                        string path = Path.Combine(scratch, "settings.json");
                        string folder = Path.Combine(scratch, picked);
                        Directory.CreateDirectory(folder);
                        File.WriteAllText(Path.Combine(folder, "animations.xml"), "<animations><header><name>Fixture</name></header></animations>");
                        byte[] damaged = File.ReadAllBytes(path);
                        var runtime = new RecordingUsePetRuntime();
                        if (restore)
                        {
                            // The choice is saved first; the file turns unreadable while the runtime refuses, so the restore
                            // is what is refused.
                            File.WriteAllBytes(path, UnreadableGood ?? new byte[0]);
                            runtime.BeforeRefusal = () => File.WriteAllBytes(path, damaged);
                        }
                        // As the pane's Use button does it: count the writes, Use, then compose its status line.
                        int before = data.SaveAttempts;
                        Options.OpResult used = new Options.CompanionsController(runtime).UsePet(picked);
                        if (used.Ok) return "the Use succeeded";
                        return Wpf.CompanionsPaneControl.WithSaveRefusal(
                            "Couldn't apply that companion: " + Wpf.PaneText.Short(used.Message), data, before);
                    });
            }
            ok &= UnreadableCase(sb, UnreadableDropLabel, FormCompanion.DroppedPetRejected, (data, scratch) =>
            {
                // A drop reaches the store through LoadNewXMLFromString's TrySetPetAssets, which needs a running host;
                // the same write is made here, then the drop's dialog text is composed as Form2_DragDrop composes it.
                int before = data.SaveAttempts;
                if (data.TrySetPetAssets("<animations/>", "", "", "")) return "the staged pet was saved";
                string text = FormCompanion.DroppedPetRejectedText(data, before);
                // A drop refused before any save (an XML the host rejects) keeps the plain text.
                string early = FormCompanion.DroppedPetRejectedText(data, data.SaveAttempts);
                return early == FormCompanion.DroppedPetRejected ? text : "a drop refused before saving showed '" + early + "'";
            });
            ok &= UnreadableCase(sb, UnreadableSoundLinkLabel,
                "Couldn't confirm the requested change to the sound setting for Fixture sound. The current value is on.", (data, scratch) =>
                {
                    var pane = new Wpf.CompanionsPaneControl(() => new System.Windows.Forms.Screen[0]);
                    // StartUp.SetPetSound's own body: the store's per-pet sound setter.
                    pane.SavePetSound = (id, enabled) => Program.MyData != null && Program.MyData.SetPetSoundEnabled(id, enabled);
                    var line = (System.Windows.Controls.TextBlock)pane.BuildStatsLineForSelfTest("fixture-sound", "Fixture sound", 2);
                    var link = line.Inlines.OfType<System.Windows.Documents.Hyperlink>().SingleOrDefault();
                    if (link == null) return "the stats line had no sound link";
                    link.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Documents.Hyperlink.ClickEvent));
                    return pane.StatusTextForSelfTest;
                });
            ok &= UnreadableCase(sb, UnreadableSizeLabel,
                "Couldn't confirm the requested change to the size for Fixture size. The current value is 100%.", (data, scratch) =>
                {
                    var pane = new Wpf.CompanionsPaneControl(() => new System.Windows.Forms.Screen[0]);
                    // StartUp.SetPetScalePercent's store call; its registry step only drops a staged copy.
                    pane.SavePetSize = (id, percent) => Program.MyData.SetPetScalePercent(id ?? "", percent);
                    var row = (System.Windows.Controls.Panel)pane.BuildSizeRowForSelfTest("fixture-size", "Fixture size");
                    var slider = row.Children.OfType<System.Windows.Controls.Slider>().Single();
                    if ((int)slider.Value != 100) return "the slider did not start at 100%";
                    slider.Value = 200; // a keyboard or track-click change: no drag, so it persists at once
                    return pane.StatusTextForSelfTest;
                });
            ok &= UnreadableCase(sb, UnreadableScreenLabel,
                "Couldn't confirm the requested change to the screen for Fixture screen. The current value is Any screen.", (data, scratch) =>
                {
                    System.Windows.Forms.Screen main = System.Windows.Forms.Screen.PrimaryScreen;
                    var pane = new Wpf.CompanionsPaneControl(() => new[] { main, main });
                    var row = (System.Windows.Controls.Panel)pane.BuildMonitorRowForSelfTest("fixture-screen", "Fixture screen");
                    if (row == null) return "the screen row was not built for two screens";
                    var box = row.Children.OfType<System.Windows.Controls.ComboBox>().Single();
                    if (box.SelectedIndex != 0) return "the screen choice did not start on Any screen";
                    box.SelectedIndex = 1;
                    return pane.StatusTextForSelfTest;
                });
            ok &= UnreadableCase(sb, StaleRefusalLabel,
                "Couldn't confirm the requested change to Fixture switch for Fixture stale. The current value is on.", (data, scratch) =>
                {
                    if (data.SetVolume(data.GetVolume() > 0.5f ? 0.25 : 0.75) || data.LastSaveRefusal == null)
                        return "the earlier save was not refused for an unreadable file";
                    var pane = new Wpf.CompanionsPaneControl(() => new System.Windows.Forms.Screen[0]);
                    // A control character makes the key unacceptable, so SetCompanionSwitch returns false before any write.
                    var rows = new List<Shimeji.TickSettingRow> {
                        new Shimeji.TickSettingRow { Key = "fixture" + (char)1, Label = "Fixture switch", DefaultOn = true } };
                    var panel = (System.Windows.Controls.Panel)pane.BuildTickSwitchRows("fixture-stale", "Fixture stale", rows);
                    var box = (System.Windows.Controls.CheckBox)panel.Children[0];
                    if (box.IsChecked != true) return "the switch did not start on";
                    int before = data.SaveAttempts;
                    box.IsChecked = false;
                    if (data.SaveAttempts != before) return "the switch's setter asked the store for a write";
                    return pane.StatusTextForSelfTest;
                }, named: false);
            // The debug-window routes (the lead's ruling: the Shift-start debug window is on screen). The two tray routes run
            // their real code through ForSelfTest wrappers that return the line logged. The mix save, the startup commit and
            // the staged-pet write run their real StartUp caller, and the line read is the one AddDebugInfo recorded (its
            // self-test sink), so a caller that stops delivering it fails (codexg's round-3 and round-4 delta reviews). The
            // staged pet's caller runs on a bare host whose tray icon is headless, so it reaches its write with nothing shown.
            ok &= UnreadableCase(sb, UnreadableTraySpeechLabel, "Could not save the tray speech settings.", (data, scratch) =>
                // As the tray's source item saves it (ContextMenus.BuildSpeechSourceMenu: child.Click).
                ContextMenus.SavePetSpeechForSelfTest(d => d.SetTriggerSpeechModule("", "fixture-module")) ?? "(the save succeeded)");
            ok &= UnreadableCase(sb, UnreadableTrayResetLabel, "Could not save the tray speech settings.", (data, scratch) =>
                ContextMenus.ResetAllPetSpeechForSelfTest() ?? "(the reset succeeded)");
            ok &= UnreadableCase(sb, UnreadableMixLabel, StartUp.MixSaveFailure, (data, scratch) =>
                // PersistMix itself, on a host with nothing on screen; the stored mix (seeded while the file read) differs,
                // so it asks for a write and meets the damaged file.
                RecordedLine(StartUp.DEBUG_TYPE.error, StartUp.MixSaveFailure, StartUp.PersistEmptyMixForSelfTest),
                seed: data => data.PersistObservedPetMix(
                    new List<CompanionCountEntry> { new CompanionCountEntry { Id = "fixture-mix", Count = 2 } }));
            ok &= UnreadableCase(sb, UnreadableStartupCommitLabel, "The active pet could not be persisted; ", (data, scratch) =>
            {
                // LoadActivePet itself, as a launch runs it: the built-in companion stages from its companion file, and the
                // commit of its copy meets the damaged file. Its notices and the active animation binding are put back.
                string previousOverride = Program.InitialXmlOverride, previousOverridePath = Program.InitialXmlOverridePath;
                Xml previousActive = Animations.Xml;
                try
                {
                    Program.InitialXmlOverride = "";
                    Program.InitialXmlOverridePath = "";
                    return RecordedLine(StartUp.DEBUG_TYPE.warning, "The active pet could not be persisted; ", () =>
                    {
                        Xml xml;
                        Animations animations;
                        bool custom;
                        StartUp.LoadActivePet((message, submitted) => { }, out xml, out animations, out custom);
                        using (xml)
                        using (animations) { }
                    });
                }
                finally
                {
                    Program.InitialXmlOverride = previousOverride;
                    Program.InitialXmlOverridePath = previousOverridePath;
                    typeof(Animations).GetProperty(nameof(Animations.Xml)).SetValue(null, previousActive);
                }
            });
            ok &= UnreadableCase(sb, UnreadableStagedPetLabel, "Could not activate the staged pet: " + StartUp.StagedPetSaveFailure,
                (data, scratch) =>
                {
                    // LoadNewXMLFromString itself: the built-in companion's own XML stages, its write meets the damaged
                    // file, and its catch logs the refusal and rolls back. The active animation binding is put back.
                    Xml previousActive = Animations.Xml;
                    try
                    {
                        int before = data.SaveAttempts;
                        string state = null;
                        string line = RecordedLine(StartUp.DEBUG_TYPE.error, "Could not activate the staged pet: ",
                            () => state = StartUp.StageRefusedPetForSelfTest(Properties.Resources.animations));
                        const string rolledBack = "returned False; timer as before True; host companion untouched True; " +
                            "active binding released True; balloons 0";
                        if (state != rolledBack) return "the staged load: " + state;
                        if (data.SaveAttempts == before || string.IsNullOrEmpty(data.LastSaveRefusal))
                            return "the staged pet's write was not refused (" + (data.SaveAttempts - before) + " write(s))";
                        string exact = "Could not activate the staged pet: " + StartUp.StagedPetSaveFailureText(data, before);
                        return line == exact ? line : "recorded '" + line + "', expected '" + exact + "'";
                    }
                    finally
                    {
                        typeof(Animations).GetProperty(nameof(Animations.Xml)).SetValue(null, previousActive);
                    }
                });
            // Review finding 6: the settings window's Apply on a pane that fails without a host write, while a worker (the
            // catalog check's SetPetUpdateResult) makes a refused write between the window's count and its read.
            ok &= UnreadableCase(sb, WorkerRefusalLabel, Wpf.OptionsWindow.ApplyFailedText, (data, scratch) =>
            {
                int before = data.SaveAttempts;
                bool workerSaved = true;
                string workerRefusal = null;
                var worker = new System.Threading.Thread(() =>
                {
                    workerSaved = data.SetPetUpdateResult(DateTimeOffset.UtcNow);
                    workerRefusal = data.LastSaveRefusal;
                });
                worker.Start();
                worker.Join();
                if (workerSaved || string.IsNullOrEmpty(workerRefusal)) return "the worker's write was not refused for an unreadable file";
                return Wpf.OptionsWindow.ApplyFailureText(data, before);
            }, named: false);
            return ok;
        }

        // The line of this type, starting with prefix, that StartUp.AddDebugInfo recorded on this thread while drive ran
        // (through its self-test sink: what the log and the debug window were given), or what it recorded instead.
        private static string RecordedLine(StartUp.DEBUG_TYPE type, string prefix, Action drive)
        {
            var lines = new List<KeyValuePair<StartUp.DEBUG_TYPE, string>>();
            Action<StartUp.DEBUG_TYPE, string> previous = StartUp.DebugLineSinkForSelfTest;
            StartUp.DebugLineSinkForSelfTest = (t, text) => lines.Add(new KeyValuePair<StartUp.DEBUG_TYPE, string>(t, text ?? ""));
            try { drive(); }
            finally { StartUp.DebugLineSinkForSelfTest = previous; }
            foreach (KeyValuePair<StartUp.DEBUG_TYPE, string> line in lines)
                if (line.Key == type && line.Value.StartsWith(prefix, StringComparison.Ordinal)) return line.Value;
            return "(no such line recorded; recorded: " + string.Join(" | ", lines.Select(l => l.Key + ": " + l.Value)) + ")";
        }

        // The readable settings bytes UnreadableCase saw before it damaged the file, for a case that restores them.
        [ThreadStatic] private static byte[] UnreadableGood;

        // named: the shown text starts with generic and names the file. Not named: it is exactly generic, with no file name.
        // seed: a write made while the file still reads, before it is damaged (a stored value the route must differ from).
        private static bool UnreadableCase(StringBuilder sb, string label, string generic, Func<LocalData, string, string> drive,
            bool named = true, Func<LocalData, bool> seed = null)
        {
            var scratch = Path.Combine(Path.GetTempPath(), "dp-pref-unread-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(scratch, "settings.json");
            LocalData previous = Program.MyData;
            string library = AppPaths.LibraryOverrideForSelfTest;
            byte[] damaged = new UTF8Encoding(false).GetBytes("{ \"schemaVersion\": 2, \"volume\": ");
            bool ok;
            try
            {
                Directory.CreateDirectory(scratch);
                AppPaths.LibraryOverrideForSelfTest = scratch;
                LocalData data = Program.MyData = new LocalData(new AppSettingsStore(path, new string[0]));
                if (seed != null && !seed(data)) throw new IOException("Could not seed " + label + ".");
                UnreadableGood = File.ReadAllBytes(path);
                File.WriteAllBytes(path, damaged);
                string shown = drive(data, scratch) ?? "(null)";
                string full = Path.GetFullPath(path);
                bool stillUnreadable = File.ReadAllBytes(path).AsSpan().SequenceEqual(damaged);
                // The full path as a whole token: after ": " and before ". ". A text naming settings.json.bak, or any path
                // that merely starts with the primary's, does not pass (review finding 5).
                bool text = named
                    ? shown.StartsWith(generic, StringComparison.Ordinal) && shown.Contains(": " + full + ". ", StringComparison.Ordinal)
                    : shown == generic && !shown.Contains("settings.json", StringComparison.OrdinalIgnoreCase);
                ok = Check(sb, label + " (shown '" + shown + "'; file still unreadable " + stillUnreadable + ")", text && stillUnreadable);
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXC: " + label + ": " + ex.GetType().Name + ": " + ex.Message);
                ok = false;
            }
            finally
            {
                UnreadableGood = null;
                Program.MyData = previous;
                AppPaths.LibraryOverrideForSelfTest = library;
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
                catch (IOException ex) { sb.AppendLine("EXC: " + label + " cleanup: " + ex.Message); ok = false; }
                catch (UnauthorizedAccessException ex) { sb.AppendLine("EXC: " + label + " cleanup: " + ex.Message); ok = false; }
            }
            return ok;
        }

        internal const string TraySilentModuleLabel =
            "tray speech: a saved module that is installed but has no responder is labelled installed and keeps its ID";
        internal const string TrayAbsentModuleLabel =
            "tray speech: a saved module that is not loaded is labelled not loaded and keeps its ID";

        /// <summary>
        /// N-tray-trigger-speech-installed-01. The tray's Pet Speech submenu labelled a saved module with no responder "not
        /// installed" whatever the reason, so a loaded module that registers no responder read as not installed. Built as
        /// the tray builds it (BuildTriggerSpeechOptions without a saved module, then BuildSpeechSourceMenu for the
        /// all-companions entry), on a private store: a loaded module without a responder, then one that is not loaded.
        /// Each reads the first item's label and the stored ID after the build.
        /// </summary>
        private static bool TraySpeechInstalledCase(StringBuilder sb)
        {
            const string silentId = "silent-module", silentName = "Silent Module", absentId = "gone-module";
            var scratch = Path.Combine(Path.GetTempPath(), "dp-tray-silent-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(scratch, "settings.json");
            LocalData previous = Program.MyData;
            LocalData ReadDisk() { return new LocalData(new AppSettingsStore(path, new string[0])); }
            bool ok = true;
            try
            {
                Directory.CreateDirectory(scratch);
                LocalData data = Program.MyData = ReadDisk();
                var responders = new List<KeyValuePair<string, string>> {
                    new KeyValuePair<string, string>("speaking-module", "Speaking Module") };
                var loaded = new List<KeyValuePair<string, string>> {
                    new KeyValuePair<string, string>("speaking-module", "Speaking Module"),
                    new KeyValuePair<string, string>(silentId, silentName) };
                List<string> labels;
                Dictionary<string, string> labelToModule, moduleToLabel;
                Wpf.OptionsShell.BuildTriggerSpeechOptions(out labels, out labelToModule, out moduleToLabel, null, () => responders, () => loaded);
                foreach (bool installed in new[] { true, false })
                {
                    string id = installed ? silentId : absentId;
                    if (!data.SetTriggerSpeechModule("", id)) throw new IOException("Could not seed the saved module.");
                    System.Windows.Forms.ToolStripMenuItem menu =
                        ContextMenus.BuildSpeechSourceMenuForSelfTest("All companions", "", labels, labelToModule, moduleToLabel, () => loaded);
                    var first = menu.DropDownItems.Count > 0 ? menu.DropDownItems[0] as System.Windows.Forms.ToolStripMenuItem : null;
                    string shown = first != null ? first.Text ?? "" : "(none)";
                    bool marked = first != null && first.Checked && !first.Enabled;
                    ContextMenus.DisposeItemTree(menu);
                    string kept = ReadDisk().GetTriggerSpeechModule("");
                    bool worded = installed
                        ? shown == "Silent Module (installed, does not answer a right-click)"
                        : shown.StartsWith(absentId + " ", StringComparison.Ordinal) && shown.EndsWith(" not loaded", StringComparison.Ordinal);
                    ok &= Check(sb, (installed ? TraySilentModuleLabel : TrayAbsentModuleLabel) + " (shown '" + shown + "', kept '" + kept + "')",
                        worded && marked && kept == id);
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXC: tray speech without a responder: " + ex.GetType().Name + ": " + ex.Message);
                ok = false;
            }
            finally
            {
                Program.MyData = previous;
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
                catch (IOException ex) { sb.AppendLine("EXC: tray speech cleanup: " + ex.Message); ok = false; }
                catch (UnauthorizedAccessException ex) { sb.AppendLine("EXC: tray speech cleanup: " + ex.Message); ok = false; }
            }
            return ok;
        }

        internal const string CorruptCopyFailsLabel =
            "settings recovery: an unreadable settings.json whose copy fails is left as it was, saves refuse while it stays unreadable, and resume once it is absent";
        internal const string CorruptDeleteNamesCopyLabel =
            "settings recovery: an unreadable settings.json whose delete fails after its copy is named by LastRecoveryFile";
        internal const string CorruptDeleteFailsLabel =
            "settings recovery: an unreadable settings.json whose delete fails after its copy leaves both, saves refuse while it stays unreadable, and resume once it reads";

        /// <summary>
        /// F11(e) of N-hostrt-b-guard-followups-01, OBSERVED (lane setpane-1207): PreserveCorruptPrimary copies the unreadable
        /// primary aside and then deletes it. Each leg makes one of the two steps fail on a private store with a good backup
        /// beside it: the copy, by denying this user file creation in the folder (the lease file is made first, so the lock
        /// still opens); the delete, by holding settings.json open for reading without delete sharing, as another program can.
        /// Then the failure is lifted, a save is asked for while settings.json is still unreadable, and again once it is absent
        /// (copy leg) or readable (delete leg). The label's detail records what each step left, the backup's state included,
        /// which is recorded rather than asserted (see the lane report).
        /// </summary>
        private static bool CorruptPrimaryLeg(StringBuilder sb, bool copyFails)
        {
            string label = copyFails ? CorruptCopyFailsLabel : CorruptDeleteFailsLabel;
            var scratch = Path.Combine(Path.GetTempPath(), "dp-pref-corrupt-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(scratch, "settings.json");
            var utf8 = new UTF8Encoding(false);
            byte[] damaged = utf8.GetBytes("{ \"schemaVersion\": 2, \"volume\": ");
            var deny = new System.Security.AccessControl.FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User,
                System.Security.AccessControl.FileSystemRights.CreateFiles,
                System.Security.AccessControl.InheritanceFlags.None,
                System.Security.AccessControl.PropagationFlags.None,
                System.Security.AccessControl.AccessControlType.Deny);
            bool denied = false;
            FileStream holder = null;
            void Allow()
            {
                if (!denied) return;
                var info = new DirectoryInfo(scratch);
                System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(info);
                acl.RemoveAccessRule(deny);
                FileSystemAclExtensions.SetAccessControl(info, acl);
                denied = false;
            }
            bool ok;
            try
            {
                // A good backup, written by a real store elsewhere and copied in, so the leg can see what recovery does to it.
                string donor = Path.Combine(Path.GetTempPath(), "dp-pref-donor-" + Guid.NewGuid().ToString("N"), "settings.json");
                var donorData = new LocalData(new AppSettingsStore(donor, new string[0]));
                if (!donorData.SetVolume(0.5)) throw new IOException("Could not write the donor settings.");
                byte[] good = File.ReadAllBytes(donor);
                Directory.Delete(Path.GetDirectoryName(donor), true);
                Directory.CreateDirectory(scratch);
                File.WriteAllBytes(path, damaged);
                File.WriteAllBytes(path + ".bak", good);
                File.WriteAllBytes(path + ".lock", new byte[0]);
                if (copyFails)
                {
                    var info = new DirectoryInfo(scratch);
                    System.Security.AccessControl.DirectorySecurity acl = FileSystemAclExtensions.GetAccessControl(info);
                    acl.AddAccessRule(deny);
                    FileSystemAclExtensions.SetAccessControl(info, acl);
                    denied = true;
                }
                else holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);

                var store = new AppSettingsStore(path, new string[0]);
                var data = new LocalData(store);
                double loadedVolume = data.GetVolume();
                string[] copies = Directory.GetFiles(scratch, "settings.corrupt-*.json");
                bool originalKept = File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(damaged);
                bool copyKept = copies.Length == 1 && File.ReadAllBytes(copies[0]).AsSpan().SequenceEqual(damaged);
                string notice = data.SettingsRecoveryNotice ?? "";
                bool noticeTrue = copyFails
                    ? notice.Contains("A copy of the unreadable file could not be kept.", StringComparison.Ordinal)
                    : copies.Length == 1 && notice.Contains("kept as " + copies[0], StringComparison.Ordinal);

                if (copyFails) Allow();
                else { holder.Dispose(); holder = null; }
                bool savedUnreadable = data.SetVolume(0.7);
                bool stillUnreadable = File.ReadAllBytes(path).AsSpan().SequenceEqual(damaged);

                if (copyFails) File.Delete(path);
                else File.WriteAllBytes(path, good);
                bool savedAfter = data.SetVolume(0.7);
                double reread = new LocalData(new AppSettingsStore(path, new string[0])).GetVolume();
                string backup = !File.Exists(path + ".bak") ? "absent"
                    : File.ReadAllBytes(path + ".bak").AsSpan().SequenceEqual(good) ? "the good backup"
                    : File.ReadAllBytes(path + ".bak").AsSpan().SequenceEqual(damaged) ? "the unreadable primary's bytes" : "other bytes";
                ok = Check(sb, label + " (loaded volume " + loadedVolume.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) +
                    "; primary kept " + originalKept + "; recovery copies " + copies.Length + (copyFails ? "" : ", same bytes " + copyKept) +
                    "; notice true " + noticeTrue + "; LastRecoveryFile " + (store.LastRecoveryFile ?? "null") +
                    "; load warning '" + (data.SettingsWarning ?? "") + "'; save while unreadable " + savedUnreadable +
                    ", still unreadable " + stillUnreadable + "; save once " + (copyFails ? "absent " : "readable ") + savedAfter +
                    ", reread volume " + reread.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) +
                    "; settings.json.bak now holds " + backup + ")",
                    originalKept && (copyFails ? copies.Length == 0 : copyKept) && noticeTrue && !savedUnreadable && stillUnreadable &&
                    savedAfter && Math.Abs(reread - 0.7) < 0.001);
                // N-settings-recovery-file-unset-01 (setstart-1208): the copy that was made is named even though the delete failed.
                // testres-1209: on a fresh store the old order left the property null, which told nothing about a store that
                // had recovered before; the second leg below makes the old order show the stale first path instead.
                if (!copyFails)
                {
                    bool freshNamed = copies.Length == 1 && string.Equals(store.LastRecoveryFile, copies[0], StringComparison.Ordinal);
                    bool secondNamed = SecondRecoveryNamesNewCopy(out string secondDetail);
                    ok &= Check(sb, CorruptDeleteNamesCopyLabel + " (fresh store: recovery copies " + copies.Length + "; LastRecoveryFile " +
                        (store.LastRecoveryFile ?? "null") + "; named " + freshNamed + ") (" + secondDetail + "; named " + secondNamed + ")",
                        freshNamed && secondNamed);
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXC: " + label + ": " + ex.GetType().Name + ": " + ex.Message);
                ok = false;
            }
            finally
            {
                holder?.Dispose();
                try { Allow(); }
                catch (Exception ex) { sb.AppendLine("EXC: " + label + " ACL restore: " + ex.Message); ok = false; }
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
                catch (IOException ex) { sb.AppendLine("EXC: " + label + " cleanup: " + ex.Message); ok = false; }
                catch (UnauthorizedAccessException ex) { sb.AppendLine("EXC: " + label + " cleanup: " + ex.Message); ok = false; }
            }
            return ok;
        }

        /// <summary>
        /// N-settings-recovery-file-unset-01 (testres-1209). One store on a private folder with a good backup recovers twice:
        /// first from one damaged primary, whose copy and delete both succeed, then, after the primary is damaged again with
        /// different bytes and held open without delete sharing, from that one, whose delete fails. The second copy is found
        /// by set difference, its bytes are checked, the first copy must still hold the first bytes, and LastRecoveryFile must
        /// name the second copy. Named only after the delete, the property keeps the first copy's path, which the detail shows.
        /// </summary>
        private static bool SecondRecoveryNamesNewCopy(out string detail)
        {
            var scratch = Path.Combine(Path.GetTempPath(), "dp-pref-corrupt2-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(scratch, "settings.json");
            var utf8 = new UTF8Encoding(false);
            byte[] firstDamaged = utf8.GetBytes("{ \"schemaVersion\": 2, \"volume\": ");
            byte[] secondDamaged = utf8.GetBytes("{ \"schemaVersion\": 2, \"speechBubbles\": [ second damage");
            FileStream holder = null;
            bool named = false;
            detail = "second recovery on a store that recovered before: (not run)";
            try
            {
                // The donor lives inside the case's own scratch folder, so the finally below removes it whatever fails
                // first (Codex K's review). The corrupt-copy listings read the top folder only, never the donor's.
                Directory.CreateDirectory(scratch);
                string donor = Path.Combine(scratch, "donor", "settings.json");
                if (!new LocalData(new AppSettingsStore(donor, new string[0])).SetVolume(0.5))
                    throw new IOException("Could not write the donor settings.");
                byte[] good = File.ReadAllBytes(donor);
                Directory.Delete(Path.GetDirectoryName(donor), true);
                File.WriteAllBytes(path, firstDamaged);
                File.WriteAllBytes(path + ".bak", good);

                var store = new AppSettingsStore(path, new string[0]);
                store.Load();
                string[] afterFirst = Directory.GetFiles(scratch, "settings.corrupt-*.json");
                string firstCopy = afterFirst.Length == 1 ? afterFirst[0] : null;
                bool firstRecovered = firstCopy != null && File.ReadAllBytes(firstCopy).AsSpan().SequenceEqual(firstDamaged) &&
                    string.Equals(store.LastRecoveryFile, firstCopy, StringComparison.Ordinal);

                File.WriteAllBytes(path, secondDamaged);
                holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                store.Load();
                string[] fresh = Directory.GetFiles(scratch, "settings.corrupt-*.json").Except(afterFirst, StringComparer.Ordinal).ToArray();
                string secondCopy = fresh.Length == 1 ? fresh[0] : null;
                bool secondBytes = secondCopy != null && File.ReadAllBytes(secondCopy).AsSpan().SequenceEqual(secondDamaged);
                bool deleteFailed = File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(secondDamaged);
                bool firstKept = firstCopy != null && File.Exists(firstCopy) && File.ReadAllBytes(firstCopy).AsSpan().SequenceEqual(firstDamaged);
                string property = store.LastRecoveryFile;
                named = firstRecovered && secondBytes && deleteFailed && firstKept && secondCopy != null &&
                    !string.Equals(secondCopy, firstCopy, StringComparison.Ordinal) &&
                    string.Equals(property, secondCopy, StringComparison.Ordinal);
                detail = "second recovery on a store that recovered before: first copy " + (firstCopy ?? "none") +
                    ", first recovery named it " + firstRecovered + "; new copies " + fresh.Length + ", new copy " + (secondCopy ?? "none") +
                    " holds the second bytes " + secondBytes + "; delete failed, primary kept " + deleteFailed +
                    "; first copy kept " + firstKept + "; LastRecoveryFile " + (property ?? "null") +
                    (property != null && string.Equals(property, firstCopy, StringComparison.Ordinal) ? " (the stale first path)" : "");
            }
            catch (Exception ex)
            {
                detail = "second recovery on a store that recovered before: threw " + ex.GetType().Name + ": " + ex.Message;
                named = false;
            }
            finally
            {
                holder?.Dispose();
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
                catch (Exception ex) { detail += " (cleanup: " + ex.GetType().Name + ": " + ex.Message + ")"; named = false; }
            }
            return named;
        }

        internal const string SilentModuleLabel =
            "trigger speech: a saved module that is installed but has no responder is shown as installed and keeps its ID";
        internal const string AbsentModuleLabel =
            "trigger speech: a saved module that is not loaded is shown as not loaded and keeps its ID";

        /// <summary>
        /// F11(b) of N-hostrt-b-guard-followups-01. A saved trigger module with no registered responder was always shown as
        /// "(not installed)", although a loaded module can register none. Two checks on one private store: a loaded module
        /// without a responder, then a module that is not loaded at all. Each reads the label Load shows (and that it is
        /// selectable) and the stored ID after an Apply that leaves the field as shown.
        /// </summary>
        private static bool TriggerSpeechWithoutResponderCase(StringBuilder sb)
        {
            const string module = "triggerSpeech";
            const string silentId = "silent-module", silentName = "Silent Module", absentId = "gone-module";
            var scratch = Path.Combine(Path.GetTempPath(), "dp-pref-silent-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(scratch, "settings.json");
            LocalData previous = Program.MyData;
            string library = AppPaths.LibraryOverrideForSelfTest;
            LocalData ReadDisk() { return new LocalData(new AppSettingsStore(path, new string[0])); }
            bool ok = true;
            try
            {
                Directory.CreateDirectory(scratch);
                AppPaths.LibraryOverrideForSelfTest = scratch;
                LocalData data = Program.MyData = ReadDisk();
                var responders = new List<KeyValuePair<string, string>> {
                    new KeyValuePair<string, string>("speaking-module", "Speaking Module") };
                var loaded = new List<KeyValuePair<string, string>> {
                    new KeyValuePair<string, string>("speaking-module", "Speaking Module"),
                    new KeyValuePair<string, string>(silentId, silentName) };
                var pane = Wpf.OptionsShell.BuildPreferencesPane(new KeyValuePair<string, string>[0], () => responders, null,
                    () => new List<CompanionCountEntry>(), () => loaded);
                foreach (bool installed in new[] { true, false })
                {
                    string id = installed ? silentId : absentId;
                    // Written here, not taken from OptionsShell.TriggerSpeechSilentSuffix, so a change to that wording fails.
                    string expected = installed ? "Silent Module (installed, does not answer a right-click)" : absentId + " (not loaded)";
                    if (!data.SetTriggerSpeechModule("", id)) throw new IOException("Could not seed the saved module.");
                    string shown = pane.Load()[module];
                    bool listed = pane.Schema.Single(f => f.Id == module).Options.Contains(shown);
                    bool saved = pane.Save(new Dictionary<string, string> { { module, shown } });
                    string kept = ReadDisk().GetTriggerSpeechModule("");
                    ok &= Check(sb, (installed ? SilentModuleLabel : AbsentModuleLabel) + " (shown '" + shown + "', kept '" + kept + "')",
                        shown == expected && listed && saved && kept == id);
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXC: trigger speech without a responder: " + ex.GetType().Name + ": " + ex.Message);
                ok = false;
            }
            finally
            {
                Program.MyData = previous;
                AppPaths.LibraryOverrideForSelfTest = library;
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
                catch (IOException ex) { sb.AppendLine("EXC: trigger speech cleanup: " + ex.Message); ok = false; }
                catch (UnauthorizedAccessException ex) { sb.AppendLine("EXC: trigger speech cleanup: " + ex.Message); ok = false; }
            }
            return ok;
        }

        internal const string AdmittedThrowingNeighbourLabel =
            "loaded module identity: a loaded module without a responder stays installed in the tray and Preferences when an unrelated module's Info getter throws";
        internal const string AdmittedChangedIdLabel =
            "loaded module identity: a loaded module without a responder whose live Info id changed stays installed in the tray and Preferences";
        internal const string AdmittedOwnInfoThrowsLabel =
            "loaded module identity: a loaded module without a responder whose own Info getter throws is named by its admitted id in the tray and Preferences";
        internal const string AdmittedOwnInfoMissingLabel =
            "loaded module identity: a loaded module without a responder and with no Info is named by its admitted id in the tray and Preferences";
        internal const string ResponderNamesLabel =
            "loaded module identity: a speech responder after a module whose Info getter throws keeps its own name";

        private enum IdentityKind { ThrowingNeighbour, ChangedId, OwnInfoThrows, OwnInfoMissing }

        /// <summary>
        /// codexg's round-4 delta review: the speech responders' display names were read from every module's live Info under
        /// one catch, so a module whose getter throws dropped the names of every responder after it. Named through the real
        /// OptionsShell.ResponderNames with a hostile admission list: the throwing module's responder falls back to its
        /// admitted id, and the responder after it keeps its name.
        /// </summary>
        private static bool ResponderNamesCase(StringBuilder sb)
        {
            try
            {
                var admissions = new List<Plugins.ModuleAdmission> {
                    new Plugins.ModuleAdmission { Module = new ThrowingInfoFixtureModule(), Id = "first-module" },
                    new Plugins.ModuleAdmission { Module = new FixedInfoFixtureModule("second-module", "Second Module"), Id = "second-module" } };
                string shown;
                try
                {
                    List<KeyValuePair<string, string>> named =
                        Wpf.OptionsShell.ResponderNames(new[] { "first-module", "second-module" }, admissions);
                    shown = string.Join(", ", named.Select(p => p.Key + "=" + p.Value));
                }
                // The naming's own throw is this case's failure: no responder could be named.
                catch (Exception ex) { shown = "threw " + ex.GetType().Name + ": " + ex.Message; }
                return Check(sb, ResponderNamesLabel + " (" + shown + ")",
                    shown == "first-module=first-module, second-module=Second Module");
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXC: " + ResponderNamesLabel + ": " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// N-tray-trigger-speech-installed-01, codexg's round-3 delta review. The tray and Preferences decide "loaded" through
        /// the running host's modules. That lookup read every module's live Info first, inside one catch, so an unrelated
        /// module whose getter throws made a loaded module read "not loaded", and so did a module whose live Info.Id is no
        /// longer the id it was admitted with. Both surfaces here go through the real lookup (no loaded-module seam), with
        /// the host's admissions stood in: the saved module is admitted, registers no responder, and must read as installed
        /// in the Preferences field and the tray's first item, its saved id kept. Round 4 (codexg's round-4 delta review):
        /// the same list also reaches the pane's diagnostic module switches, built and loaded as Preferences builds them,
        /// which must be keyed by the admitted ids; the shown entry must be one of the field's options, and an Apply of
        /// everything Load showed must leave the saved module alone. The module's own Info throwing, or missing, names it
        /// by its admitted id.
        /// </summary>
        private static bool LoadedModuleIdentityCase(StringBuilder sb, IdentityKind kind, string expectedRunKey)
        {
            const string module = "triggerSpeech", silentId = "silent-module";
            bool named = kind == IdentityKind.ThrowingNeighbour || kind == IdentityKind.ChangedId;
            // Written here, not taken from OptionsShell.TriggerSpeechSilentSuffix.
            string expected = (named ? "Silent Module" : silentId) + " (installed, does not answer a right-click)";
            string label = kind == IdentityKind.ThrowingNeighbour ? AdmittedThrowingNeighbourLabel
                : kind == IdentityKind.ChangedId ? AdmittedChangedIdLabel
                : kind == IdentityKind.OwnInfoThrows ? AdmittedOwnInfoThrowsLabel : AdmittedOwnInfoMissingLabel;
            // The diagnostic switches' field ids, written here: one per admitted id, in admission order.
            string expectedSwitches = kind == IdentityKind.ThrowingNeighbour
                ? "diagMod_unrelated-module, diagMod_silent-module" : "diagMod_silent-module";
            var scratch = Path.Combine(Path.GetTempPath(), "dp-pref-admitted-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(scratch, "settings.json");
            LocalData previous = Program.MyData;
            string library = AppPaths.LibraryOverrideForSelfTest;
            Func<IEnumerable<Plugins.ModuleAdmission>> previousAdmissions = Wpf.OptionsShell.AdmissionsForSelfTest;
            // Its own startup registration key, apart from the run-wide one (setref-1207 rounds 6 and 7): the all-fields
            // Apply below posts runAtStartup, and StartupRegistration writes whichever key the redirect names.
            string caseName = kind == IdentityKind.ThrowingNeighbour ? "throwing-neighbour" : kind == IdentityKind.ChangedId ? "changed-id"
                : kind == IdentityKind.OwnInfoThrows ? "own-Info-throws" : "no-Info";
            string isolationLabel = "startup isolation: the " + caseName + " identity case shows Run at startup from its own seeded scratch key";
            string caseGuardLabel = "startup isolation guard: the " + caseName + " identity case's own claimed scratch key is in effect before it seeds";
            // Only under exactly this run's redirect: then even a case that lost its own would not reach the real key, and an
            // inherited redirect, however scratch-shaped, runs nothing.
            string runWideStartupKey = Environment.GetEnvironmentVariable(StartupTestKeyVariable);
            if (!StartupRedirectIsExactly(runWideStartupKey, expectedRunKey))
                return Check(sb, label + " (not run: the run-wide startup redirect is not this run's key)", false);
            LocalData ReadDisk() { return new LocalData(new AppSettingsStore(path, new string[0])); }
            bool ok;
            try
            {
                Directory.CreateDirectory(scratch);
                AppPaths.LibraryOverrideForSelfTest = scratch;
                LocalData data = Program.MyData = ReadDisk();
                if (!data.SetTriggerSpeechModule("", silentId)) throw new IOException("Could not seed the saved module.");
                // The case's own key is claimed, redirected to and checked by the same guard as the run's; the body runs only
                // when that key is in effect, and the guard puts the run-wide key back and deletes only what it claimed.
                ok = RunWithStartupRedirect(sb, caseGuardLabel, ownRunKey => {
                // Seeded enabled under the current name, pointing at another copy, so a ticked box shows the read went to
                // this case's key: the run-wide key is empty.
                using (var run = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(ownRunKey))
                    run.SetValue(StartupRegistration.ValueName, @"""C:\fixture\other-copy\DesktopAICompanion.exe""");
                var admissions = new List<Plugins.ModuleAdmission>();
                // Admitted before the saved module, so a lookup that reads each module's Info on its way meets it first.
                if (kind == IdentityKind.ThrowingNeighbour)
                    admissions.Add(new Plugins.ModuleAdmission { Module = new ThrowingInfoFixtureModule(), Id = "unrelated-module" });
                IModule saved = kind == IdentityKind.OwnInfoThrows ? new ThrowingInfoFixtureModule()
                    : kind == IdentityKind.OwnInfoMissing ? (IModule)new NoInfoFixtureModule()
                    : new FixedInfoFixtureModule(kind == IdentityKind.ChangedId ? "renamed-module" : silentId, "Silent Module");
                admissions.Add(new Plugins.ModuleAdmission { Module = saved, Id = silentId });
                Wpf.OptionsShell.AdmissionsForSelfTest = () => admissions;
                var responders = new List<KeyValuePair<string, string>> {
                    new KeyValuePair<string, string>("speaking-module", "Speaking Module") };
                // Each surface's own throw is this case's failure (Preferences or the tray menu could not be built), recorded
                // as such, so the other surface is still read.
                string paneShown = "(not built)", trayShown = "(not built)", switches = "", paneThrew = null, trayThrew = null;
                string startupShown = "(not read)";
                bool listed = false, switchesLoaded = false, applied = false;
                try
                {
                    // Built as Preferences builds it: its diagnostic module switches read the same stood-in admissions.
                    var pane = Wpf.OptionsShell.BuildPreferencesPane(new KeyValuePair<string, string>[0], () => responders, null,
                        () => new List<CompanionCountEntry>());
                    IReadOnlyDictionary<string, string> shownValues = pane.Load();
                    paneShown = shownValues[module];
                    string startupValue;
                    startupShown = shownValues.TryGetValue("runAtStartup", out startupValue) ? startupValue : "(absent)";
                    listed = pane.Schema.Single(f => f.Id == module).Options.Contains(paneShown);
                    switches = string.Join(", ", pane.Schema.Where(f => f.Id.StartsWith("diagMod_", StringComparison.Ordinal))
                        .Select(f => f.Id));
                    switchesLoaded = pane.Schema.Where(f => f.Id.StartsWith("diagMod_", StringComparison.Ordinal))
                        .All(f => shownValues.ContainsKey(f.Id));
                    // Apply posts every field as Load showed it.
                    applied = pane.Save(shownValues);
                }
                catch (Exception ex) { paneThrew = ex.GetType().Name + ": " + ex.Message; }
                try
                {
                    List<string> labels;
                    Dictionary<string, string> labelToModule, moduleToLabel;
                    Wpf.OptionsShell.BuildTriggerSpeechOptions(out labels, out labelToModule, out moduleToLabel, null, () => responders);
                    System.Windows.Forms.ToolStripMenuItem menu =
                        ContextMenus.BuildSpeechSourceMenuForSelfTest("All companions", "", labels, labelToModule, moduleToLabel, null);
                    var first = menu.DropDownItems.Count > 0 ? menu.DropDownItems[0] as System.Windows.Forms.ToolStripMenuItem : null;
                    trayShown = first != null ? first.Text ?? "" : "(none)";
                    ContextMenus.DisposeItemTree(menu);
                }
                catch (Exception ex) { trayThrew = ex.GetType().Name + ": " + ex.Message; }
                string kept = ReadDisk().GetTriggerSpeechModule("");
                bool caseOk = Check(sb, label + " (Preferences '" + paneShown + "' listed " + listed + ", tray '" + trayShown +
                    "', diagnostic switches [" + switches + "] loaded " + switchesLoaded + ", Apply " + applied + ", kept '" + kept + "'" +
                    (paneThrew != null ? "; Preferences threw " + paneThrew : "") + (trayThrew != null ? "; the tray threw " + trayThrew : "") + ")",
                    paneThrew == null && trayThrew == null && paneShown == expected && listed && trayShown == expected &&
                    switches == expectedSwitches && switchesLoaded && applied && kept == silentId);
                // Whether Apply rewrites the seeded value is not asserted: N-settings-run-at-startup-redirect-01 changes that.
                caseOk &= Check(sb, isolationLabel + " (Run at startup shown '" + startupShown + "')", startupShown == "true");
                return caseOk;
                });
            }
            catch (Exception ex) { ok = Check(sb, label + " (threw " + ex.GetType().Name + ": " + ex.Message + ")", false); }
            finally
            {
                // Each restore on its own, so one failing cannot skip another; the startup redirect is the guard's.
                Wpf.OptionsShell.AdmissionsForSelfTest = previousAdmissions;
                Program.MyData = previous;
                AppPaths.LibraryOverrideForSelfTest = library;
            }
            try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
            catch (Exception ex) { ok = Check(sb, label + " (cleanup: " + ex.GetType().Name + ": " + ex.Message + ")", false); }
            return ok;
        }

        /// <summary>An admitted module whose Info getter throws, as a third-party getter can after admission.</summary>
        private sealed class ThrowingInfoFixtureModule : IModule
        {
            public ModuleInfo Info { get { throw new InvalidOperationException("metadata getter fails (loaded-module identity fixture)"); } }
            public void Init(IHost host) { }
            public void Shutdown() { }
        }

        /// <summary>An admitted module whose Info is null.</summary>
        private sealed class NoInfoFixtureModule : IModule
        {
            public ModuleInfo Info { get { return null; } }
            public void Init(IHost host) { }
            public void Shutdown() { }
        }

        /// <summary>An admitted module answering a fixed live Info, whose id need not be the one it was admitted with.</summary>
        private sealed class FixedInfoFixtureModule : IModule
        {
            private readonly ModuleInfo _info;
            public FixedInfoFixtureModule(string liveId, string name) { _info = new ModuleInfo { Id = liveId, Name = name, Version = "1.0.0" }; }
            public ModuleInfo Info { get { return _info; } }
            public void Init(IHost host) { }
            public void Shutdown() { }
        }

        internal const string AbsentSpeakerDefaultLabel =
            "absent choice: First companion on screen chosen over an absent saved speaker is saved";
        internal const string AbsentDeviceDefaultLabel =
            "absent choice: the default device chosen over an absent saved audio device is saved";
        internal const string AbsentDeviceNoEnumerationLabel =
            "absent choice: with no devices enumerated, the system default is offered beside an absent saved device and saves an empty id";

        /// <summary>
        /// N-settings-absent-choice-default-01. A saved speaker whose pet is not on screen, or a saved output device that
        /// is not listed, used to be SHOWN as the default (First companion on screen, the first device), so choosing that
        /// default posted exactly what Load had shown and the shown-value skip in Save dropped it: the absent choice stayed
        /// stored and came back with its pet or device. One case per field, each on its own private store with only that
        /// field's choice absent, so a regression in one field fails only its own label. Each asserts that the absent
        /// choice is shown as a selectable entry of its own, that an Apply leaving the field as shown keeps the stored
        /// value (the pet or device may return), and that choosing the default then stores "" (and, for the device, that
        /// the runtime is told "").
        /// </summary>
        // noEnumeratedDevices (review finding 2): the device enumeration returned nothing, so the system default is not
        // among the listed devices; Preferences must still offer it beside the absent saved device, and choosing it saves "".
        private static bool AbsentChoiceDefaultCase(StringBuilder sb, bool speakerField, bool noEnumeratedDevices = false)
        {
            const string absentSpeaker = "absent-speaker";
            const string absentAudio = "51111111-1111-1111-1111-111111111111";
            string field = speakerField ? "defaultSpeakingCompanion" : "audioDevice";
            string fallback = speakerField ? Wpf.OptionsShell.SpeakerDefaultLabel : "System default";
            string absentValue = speakerField ? absentSpeaker : absentAudio;
            string label = speakerField ? AbsentSpeakerDefaultLabel
                : noEnumeratedDevices ? AbsentDeviceNoEnumerationLabel : AbsentDeviceDefaultLabel;
            var scratch = Path.Combine(Path.GetTempPath(), "dp-pref-absent-" + Guid.NewGuid().ToString("N"));
            var path = Path.Combine(scratch, "settings.json");
            LocalData previous = Program.MyData;
            string library = AppPaths.LibraryOverrideForSelfTest;
            LocalData ReadDisk() { return new LocalData(new AppSettingsStore(path, new string[0])); }
            string Stored(LocalData from) { return speakerField ? from.GetDefaultSpeakingPet() : from.GetAudioDeviceId(); }
            bool ok;
            try
            {
                Directory.CreateDirectory(scratch);
                AppPaths.LibraryOverrideForSelfTest = scratch;
                LocalData data = Program.MyData = ReadDisk();
                if (!(speakerField ? data.SetDefaultSpeakingPet(absentSpeaker) : data.SetAudioDeviceId(absentAudio)))
                    throw new IOException("Could not seed the absent choice.");
                var devices = noEnumeratedDevices ? new KeyValuePair<string, string>[0]
                    : new[] { new KeyValuePair<string, string>(Guid.Empty.ToString(), "System default"),
                        new KeyValuePair<string, string>("21111111-1111-1111-1111-111111111111", "Fixture output") };
                var audioChanges = new List<string>();
                var pane = Wpf.OptionsShell.BuildPreferencesPane(devices, () => new List<KeyValuePair<string, string>>(),
                    audioChanges.Add,
                    () => new List<CompanionCountEntry> { new CompanionCountEntry { Id = "fixture-speaker", Count = 1 } });
                string shown = pane.Load()[field];
                string[] options = pane.Schema.Single(f => f.Id == field).Options;
                bool listed = options.Contains(shown);
                // The default the user can pick: the visible entry itself, taken from the field's options and posted as
                // chosen there, not a label posted blind (codexg's round-3 delta review: a default kept in the map but
                // missing from the list passed).
                string offered = options.FirstOrDefault(o => o == fallback);
                // Apply posts every field; this one left as Load showed it.
                bool untouched = pane.Save(new Dictionary<string, string> { { field, shown } });
                string kept = Stored(ReadDisk());
                bool chosen = offered != null && pane.Save(new Dictionary<string, string> { { field, offered } });
                string stored = Stored(ReadDisk());
                bool told = speakerField || (audioChanges.Count == 1 && audioChanges[0] == "");
                ok = Check(sb, label + " (shown '" + shown + "', default offered '" + (offered ?? "(none)") + "', kept '" + kept +
                    "', stored '" + stored + "', runtime told " + audioChanges.Count + " time(s): '" + string.Join("', '", audioChanges) + "')",
                    shown != fallback && listed && offered != null && untouched && kept == absentValue && chosen && stored == "" && told);
            }
            catch (Exception ex)
            {
                sb.AppendLine("EXC: " + label + ": " + ex.GetType().Name + ": " + ex.Message);
                ok = false;
            }
            finally
            {
                Program.MyData = previous;
                AppPaths.LibraryOverrideForSelfTest = library;
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
                catch (IOException ex) { sb.AppendLine("EXC: " + label + " cleanup: " + ex.Message); ok = false; }
                catch (UnauthorizedAccessException ex) { sb.AppendLine("EXC: " + label + " cleanup: " + ex.Message); ok = false; }
            }
            return ok;
        }


        internal const string ResultDialogFlag = "--companion-result-dialog-selftest";

        internal static bool RunResultDialog()
        {
            var output = new StringBuilder();
            bool ok = false;
            try { ok = ResultDialogHasSettingsOwner(output); }
            catch (Exception ex) { output.AppendLine("EXC: " + ex.GetType().Name + ": " + ex.Message); }
            return WriteOptionsResult(output, ok);
        }

        private static bool ResultDialogHasSettingsOwner(StringBuilder output)
        {
            var parent = new System.Windows.Window { ShowInTaskbar = false };
            try
            {
                var pane = new Wpf.CompanionsPaneControl();
                parent.Content = pane;
                bool ObservedOwner(System.Windows.Window expected)
                {
                    int calls = 0;
                    bool matched = false;
                    try
                    {
                        pane.Inform("Kept files", "A test file was kept.", dialog =>
                        {
                            calls++;
                            matched = ReferenceEquals(dialog.Owner, expected) && !parent.IsVisible && !dialog.IsVisible;
                            dialog.Close();
                        });
                    }
                    catch (InvalidOperationException) { return false; }
                    return calls == 1 && matched;
                }

                bool ok = Check(output, "C30 an uncreated Settings window leaves the result unowned", ObservedOwner(null));
                // WPF permits ownership once the handle exists. No call to Show is needed.
                new System.Windows.Interop.WindowInteropHelper(parent).EnsureHandle();
                return Check(output, "C30 result dialog belongs to its Settings window", ObservedOwner(parent)) && ok;
            }
            finally { parent.Close(); }
        }
        /// <summary>
        /// N-audit-1106-033: after a successful Apply on a pane that is not rebuilt (no Info or Header field), the view
        /// measured edits against its PRE-Apply baseline, so a field changed back to what it was before the Apply left
        /// Apply grey, and that value could never be saved. Same for a deferred list box ticked back. Driven through the
        /// window's own Apply on a laid-out window, and the module's Save and SetChecked record what reached it.
        /// </summary>
        private static bool ApplyRebasesTheBaseline(StringBuilder sb)
        {
            bool ok = true;
            IReadOnlyDictionary<string, string> lastSave = null;
            var sent = new List<string>();
            var pane = new OptionsPane
            {
                Title = "Rebase",
                Schema = new[] { new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Text, Group = "Rebase" } },
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal) { { "note", "first" } }; },
                Save = delegate(IReadOnlyDictionary<string, string> values) { lastSave = values; return true; },
                Lists = new[]
                {
                    new ListCard
                    {
                        Title = "Deferred",
                        DeferChanges = true,
                        SetChecked = delegate(string id, bool on) { sent.Add(id + "=" + (on ? "on" : "off")); },
                        LoadItems = delegate { return new[] { new ListItem { Id = "a", Label = "Item a", Checked = false } }; },
                    },
                },
            };
            var probe = new LaidOutWindow(pane, ElsewherePane());
            System.Windows.Controls.TextBox note = probe.TextRow(0);
            System.Windows.Controls.CheckBox item = BoxTagged(probe, "a");
            if (note == null || item == null) return Check(sb, "options-ui rebase: the pane rendered its text row and its deferred box", false);

            note.Text = "second";
            probe.Apply();
            string saved;
            ok &= Check(sb, "options-ui rebase: WITNESS Apply saved the edit and greyed Apply",
                lastSave != null && lastSave.TryGetValue("note", out saved) && saved == "second" && !probe.Window.IsDirty);
            note.Text = "first";
            ok &= Check(sb, "options-ui rebase: a field changed back after Apply to its pre-Apply value lights Apply", probe.Window.IsDirty);
            probe.Apply();
            ok &= Check(sb, "options-ui rebase: ...and Apply saves that value",
                lastSave != null && lastSave.TryGetValue("note", out saved) && saved == "first");

            item.IsChecked = true;
            probe.Apply();
            ok &= Check(sb, "options-ui rebase: WITNESS Apply sent the staged tick (" + string.Join(", ", sent) + ")",
                sent.Count == 1 && sent[0] == "a=on" && !probe.Window.IsDirty);
            item.IsChecked = false;
            ok &= Check(sb, "options-ui rebase: a deferred box ticked back after Apply lights Apply", probe.Window.IsDirty);
            probe.Apply();
            ok &= Check(sb, "options-ui rebase: ...and Apply sends the untick (" + string.Join(", ", sent) + ")",
                sent.Count == 2 && sent[1] == "a=off");
            return ok;
        }

        /// <summary>
        /// N-audit-1106-260: Preferences shows the volume rounded to tenths and Apply posts every field, so a stored
        /// volume off the 0.1 grid was rewritten by any unrelated Apply. Driven through the pane's own Load and Save on a
        /// scratch settings file; only the volume key is posted, so the Save touches nothing outside the scratch store
        /// (no Run key: that write happens only when runAtStartup is posted).
        /// </summary>
        private static bool PreferencesKeepsAnOffGridVolume(StringBuilder sb)
        {
            bool ok = true;
            LocalData previous = Program.MyData;
            string scratch = Path.Combine(Path.GetTempPath(), "dp-volume-grid-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            try
            {
                Directory.CreateDirectory(scratch);
                Program.MyData = new LocalData(new AppSettingsStore(Path.Combine(scratch, "settings.json"), null));
                Program.MyData.SetVolume(0.37);
                OptionsPane prefs = DesktopAICompanion.Wpf.OptionsShell.BuildPreferencesPane();
                IReadOnlyDictionary<string, string> shown = prefs.Load();
                string tenth;
                bool showsRounded = shown != null && shown.TryGetValue("volume", out tenth) && tenth == "4";
                ok &= Check(sb, "options-ui volume: WITNESS the pane shows a 0.37 volume as the tenth 4", showsRounded);
                if (!showsRounded) return ok;

                bool savedUntouched = prefs.Save(new Dictionary<string, string>(StringComparer.Ordinal) { { "volume", "4" } });
                float kept = Program.MyData.GetVolume();
                ok &= Check(sb, "options-ui volume: an Apply that leaves the volume field alone keeps a stored volume off the 0.1 grid (now "
                    + kept.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + ")",
                    savedUntouched && Math.Abs(kept - 0.37f) < 0.0001f);

                bool savedChanged = prefs.Save(new Dictionary<string, string>(StringComparer.Ordinal) { { "volume", "6" } });
                ok &= Check(sb, "options-ui volume: WITNESS a changed volume field is written",
                    savedChanged && Math.Abs(Program.MyData.GetVolume() - 0.6f) < 0.0001f);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: options-ui volume threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                Program.MyData = previous;
                try { Directory.Delete(scratch, true); } catch { }
            }
            return ok;
        }

        private sealed class RecordingUsePetRuntime : Options.ICompanionRuntime
        {
            public int Calls;
            public string LastXml;
            public bool LastFromPack;
            public Action BeforeRefusal;
            public string ActivePetId { get { return null; } }
            public bool AddPetFromTray(string id) { throw new InvalidOperationException("Unexpected AddPet in UsePet."); }
            public bool LoadNewXMLFromString(string xml, bool fromPack)
            {
                Calls++;
                LastXml = xml;
                LastFromPack = fromPack;
                BeforeRefusal?.Invoke();
                return false;
            }
        }

        private static bool UsePetRequiresADurableChoice(StringBuilder sb)
        {
            const string label = "options-ui active choice: a refused active-id save stops activation and a refused rollback is reported";
            const string picked = "fixture-picked", other = "fixture-other";
            const string xml = "<animations><header><name>Fixture</name></header></animations>";
            string scratch = Path.Combine(Path.GetTempPath(), "dp-active-choice-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(scratch, "settings.json");
            string savedLibrary = AppPaths.LibraryOverrideForSelfTest;
            LocalData savedData = Program.MyData;
            AppSettingsStore Store() { return new AppSettingsStore(path, new string[0]); }
            try
            {
                string library = Path.Combine(scratch, "companions");
                string folder = Path.Combine(library, picked);
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "animations.xml"), xml);
                AppPaths.LibraryOverrideForSelfTest = library;
                Program.MyData = new LocalData(Store());
                if (!Program.MyData.SetActivePetId(picked) || !new LocalData(Store()).SetActivePetId(other))
                    throw new IOException("Could not seed the two active-id writers.");

                var runtime = new RecordingUsePetRuntime();
                var controller = new Options.CompanionsController(runtime);
                Options.OpResult blocked;
                using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                    blocked = controller.UsePet(picked);
                bool stopped = !blocked.Ok && blocked.Message == "Could not save the active companion choice." &&
                    runtime.Calls == 0 && Store().Load().ActivePetId == other;

                // The released file is a positive control for the same XML. The recording runtime
                // observes the durable choice, then refuses activation without constructing a pet.
                Program.MyData = new LocalData(Store());
                bool sawChoice = false;
                runtime.BeforeRefusal = () => sawChoice = Store().Load().ActivePetId == picked;
                int before = runtime.Calls;
                Options.OpResult refused = controller.UsePet(picked);
                bool restored = !refused.Ok && refused.Message == "Couldn't apply companion." && sawChoice &&
                    runtime.Calls == before + 1 && runtime.LastXml == xml && runtime.LastFromPack &&
                    Store().Load().ActivePetId == other;

                FileStream hold = null;
                Options.OpResult failedRestore;
                try
                {
                    runtime.BeforeRefusal = () => { hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None); };
                    failedRestore = controller.UsePet(picked);
                }
                finally { if (hold != null) hold.Dispose(); }
                bool reported = !failedRestore.Ok && failedRestore.Message ==
                    "Couldn't apply the companion or restore the previous active companion choice." &&
                    Store().Load().ActivePetId == picked;
                return Check(sb, label, stopped && restored && reported);
            }
            catch (Exception ex)
            {
                sb.AppendLine("NOTE: active-choice fixture: " + ex.GetType().Name + ": " + ex.Message);
                return Check(sb, label, false);
            }
            finally
            {
                Program.MyData = savedData;
                AppPaths.LibraryOverrideForSelfTest = savedLibrary;
                try { if (Directory.Exists(scratch)) Directory.Delete(scratch, true); }
                catch (IOException ex) { sb.AppendLine("NOTE: active-choice fixture retained at " + scratch + ": " + ex.Message); }
                catch (UnauthorizedAccessException ex) { sb.AppendLine("NOTE: active-choice fixture retained at " + scratch + ": " + ex.Message); }
            }
        }

        // ---- burndown/w9-host-2 ----

        /// <summary>
        /// N-audit-1106-253: the window contains a pane whose build throws. OptionsWindow.ShowPane catches what
        /// BuildContent throws and shows "This pane failed to load: ..." in the content area, so one broken module pane
        /// cannot take the settings window down with it. ThrowingOptionsSchema was only ever built through
        /// SchemaShellPane.BuildContent directly; here it is the window's FIRST pane, built by the window's own
        /// constructor, which is where a throw would have escaped. WITNESS: the nav still reaches the pane beside it.
        /// </summary>
        private static bool WindowContainsAPaneThatFailsToBuild(StringBuilder sb)
        {
            bool ok = true;
            var failing = new OptionsPane
            {
                Title = "Fails to build",
                Schema = new ThrowingOptionsSchema(),
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal); },
            };
            DesktopAICompanion.Wpf.OptionsWindow window = null;
            string threw = null;
            try
            {
                window = new DesktopAICompanion.Wpf.OptionsWindow(new List<DesktopAICompanion.Wpf.ShellPane>
                {
                    new DesktopAICompanion.Wpf.SchemaShellPane(failing),
                    new DesktopAICompanion.Wpf.SchemaShellPane(ElsewherePane()),
                });
            }
            catch (Exception ex) { threw = ex.GetType().Name + ": " + ex.Message; }
            try
            {
                var shown = window != null ? window.CurrentContent as System.Windows.Controls.TextBlock : null;
                string text = shown != null ? (shown.Text ?? "") : (threw != null ? "the window threw " + threw : "no TextBlock in the content area");
                ok &= Check(sb, "pane-contain: a pane whose build throws opens as a line saying it failed to load, and the window opens (" + text + ")",
                    window != null && window.SelectedNavIndex == 0 &&
                    text.StartsWith("This pane failed to load: ", StringComparison.Ordinal) &&
                    text.EndsWith("Synthetic schema failure.", StringComparison.Ordinal));
                ok &= Check(sb, "pane-contain: WITNESS the nav still reaches the pane beside the broken one",
                    window != null && window.ShowPane("Elsewhere") && window.CurrentPaneTitle == "Elsewhere" &&
                    !(window.CurrentContent is System.Windows.Controls.TextBlock));
            }
            finally { if (window != null) window.Close(); }
            return ok;
        }

        /// <summary>
        /// N-audit-1106-250: the CLOSED half of the reload guard (F375, RA-329). A ReloadPaneAfter action's continuation
        /// runs after an await, and the window may have closed in between: OnClosed released the view, and the guard's
        /// _closed term is what declines the rebuild then. Nothing else was built after the click, so the build
        /// generation still matches and only that term stands between the continuation and a rebuild of the pane into
        /// the closed window. The pane-switch and same-pane cases are section 14c's; this one closes the window.
        /// </summary>
        private static bool ReloadAfterTheWindowClosedIsDeclined(StringBuilder sb)
        {
            bool ok = true;
            TaskCompletionSource<string> slow = null;
            var pane = new OptionsPane
            {
                Title = "Slow on close",
                Schema = new[] { new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Text } },
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal) { { "note", "" } }; },
                Save = delegate { return true; },
                Actions = new[]
                {
                    new PaneAction
                    {
                        Label = "Slow reset",
                        ReloadPaneAfter = true,
                        InvokeAsync = delegate { slow = new TaskCompletionSource<string>(); return slow.Task; },
                    },
                },
            };
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            var window = new DesktopAICompanion.Wpf.OptionsWindow(new List<DesktopAICompanion.Wpf.ShellPane>
            {
                new DesktopAICompanion.Wpf.SchemaShellPane(pane),
            });
            try
            {
                var buttons = new List<System.Windows.Controls.Button>();
                CollectAll(window.CurrentContent as System.Windows.DependencyObject, buttons);
                System.Windows.Controls.Button reset = buttons.Find(delegate(System.Windows.Controls.Button b) { return (b.Content as string) == "Slow reset"; });
                if (reset == null) return Check(sb, "reload-closed: the slow pane rendered its action button", false);
                reset.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                object before = window.CurrentContent;
                window.Close();
                bool running = slow != null && !slow.Task.IsCompleted;
                if (slow != null) slow.SetResult("reset done");
                PumpDispatcher();
                System.Windows.Controls.TextBlock status = StatusOf(reset);
                ok &= Check(sb, "reload-closed: WITNESS the action was still running when the window closed, and finished after it (" +
                    (status != null ? status.Text : "no status line") + ")",
                    running && status != null && status.Text == "reset done");
                ok &= Check(sb, "reload-closed: a ReloadPaneAfter action finishing after the window closed does not rebuild its pane into it",
                    ReferenceEquals(window.CurrentContent, before));
                ok &= Check(sb, "reload-closed: ...and leaves nothing stashed for the next open of that pane",
                    !DesktopAICompanion.Wpf.PaneView.ActionRebuildIsStashed && !DesktopAICompanion.Wpf.PaneView.ViewStateIsStashed);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                window.Close();
            }
            return ok;
        }

        /// <summary>
        /// N-audit-1106-251: the window's refresh after Apply rebuilds a pane holding an Info OR a Header row and leaves
        /// every other pane on the view it had (SchemaShellPane.RefreshAfterApply). Every pane Apply was pressed on held
        /// an Info row, so the Header clause could go, or the rule answer yes for every pane, with every check passing.
        /// Driven through the window's own Apply; the module's Save counts witness that each Apply ran.
        /// </summary>
        private static bool RefreshAfterApplyFollowsInfoOrHeader(StringBuilder sb)
        {
            bool ok = true;
            int headedSaves = 0, plainSaves = 0;
            var headed = new OptionsPane
            {
                Title = "Headed",
                Schema = new[]
                {
                    new SettingField { Id = "about", Label = "What this pane does", Kind = SettingKind.Header },
                    new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Text },
                },
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal) { { "about", "Read from the settings." }, { "note", "kept" } }; },
                Save = delegate { headedSaves++; return true; },
            };
            var plain = new OptionsPane
            {
                Title = "Plain",
                Schema = new[] { new SettingField { Id = "note", Label = "Note", Kind = SettingKind.Text } },
                Load = delegate { return new Dictionary<string, string>(StringComparer.Ordinal) { { "note", "kept" } }; },
                Save = delegate { plainSaves++; return true; },
            };
            var headedProbe = new LaidOutWindow(headed);
            var plainProbe = new LaidOutWindow(plain);
            try
            {
                object headedBefore = headedProbe.Window.CurrentContent;
                headedProbe.Apply();
                ok &= Check(sb, "apply-refresh: Apply rebuilds a pane that holds a Header row and no Info row (saves " + headedSaves + ")",
                    headedSaves == 1 && !ReferenceEquals(headedBefore, headedProbe.Window.CurrentContent));
                object plainBefore = plainProbe.Window.CurrentContent;
                plainProbe.Apply();
                ok &= Check(sb, "apply-refresh: Apply leaves a pane with neither an Info nor a Header row on the view it had (saves " + plainSaves + ")",
                    plainSaves == 1 && ReferenceEquals(plainBefore, plainProbe.Window.CurrentContent));
            }
            finally
            {
                headedProbe.Window.Close();
                plainProbe.Window.Close();
            }
            return ok;
        }

        /// <summary>
        /// N-audit-1106-252: the Modules pane once it has gone away during a download. Every other ModulesPaneProbe case
        /// sets CountsAsLoaded, so the pane's IsUp was always true and its "the pane went away" returns ran under no check,
        /// and nothing raised its Unloaded. Here the probe clears CountsAsLoaded once the download has begun (a headless
        /// pane is never Loaded, so IsUp is then false, as it is shipped for a pane that was left or a window that was
        /// closed) and lets the download land: an Install moves nothing into modules/&lt;id&gt;, an Update stages and marks
        /// nothing, and neither writes the status line of the pane it no longer has. A third pane gets Unloaded raised
        /// mid-download, which must cancel the token the download holds.
        /// </summary>
        private static bool ModulesPaneGoneDuringTheDownload(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("pane-gone");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                // ---- Install: the pane goes away before the download lands ----
                var install = new ModulesPaneProbe(root, "install");
                install.Available("gamma", "Gamma", "1.2.0");
                install.Held["gamma"] = new TaskCompletionSource<byte[]>();
                install.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(install.Buttons(), "Install"));
                bool installBegan = PumpUntil(delegate { return install.Downloads.Count == 1; }, 20000);
                string installStatus = install.Pane.StatusText;
                install.Seams.CountsAsLoaded = false;
                install.Held["gamma"].SetResult(ModulesPaneProbe.Payload(install.Catalog.Modules[0]));
                bool installDone = PumpUntil(delegate { return !install.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "pane-gone: WITNESS the Install download began and the pane said so (" + installStatus + ")",
                    installBegan && installStatus.StartsWith("Downloading Gamma", StringComparison.Ordinal));
                ok &= Check(sb, "pane-gone: an Install whose pane went away during the download moves nothing into modules/<id> (" +
                    install.Describe() + "; status " + install.Pane.StatusText + ")",
                    installDone && !Directory.Exists(Path.Combine(install.ModulesRoot, "gamma")) &&
                    !Directory.Exists(Path.Combine(install.StagingRoot, "gamma.staged")) && install.RestartQuestions() == 0 &&
                    install.Pane.StatusText == installStatus);

                // ---- Update: the same, through the staging an update takes ----
                var update = new ModulesPaneProbe(root, "update");
                update.Offer("zeta", "Zeta", "1.0.0", "1.1.0");
                update.Held["zeta"] = new TaskCompletionSource<byte[]>();
                update.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(update.Buttons(), "Update to v1.1.0"));
                bool updateBegan = PumpUntil(delegate { return update.Downloads.Count == 1; }, 20000);
                string updateStatus = update.Pane.StatusText;
                update.Seams.CountsAsLoaded = false;
                update.Held["zeta"].SetResult(ModulesPaneProbe.Payload(update.Catalog.Modules[0]));
                bool updateDone = PumpUntil(delegate { return !update.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "pane-gone: WITNESS the Update download began (" + update.Describe() + ")", updateBegan);
                ok &= Check(sb, "pane-gone: an Update whose pane went away during the download stages and marks nothing (" +
                    update.Describe() + "; status " + update.Pane.StatusText + ")",
                    updateDone && !Directory.Exists(Path.Combine(update.StagingRoot, "zeta.staged")) &&
                    update.MarkedIds().Length == 0 && update.RestartQuestions() == 0 && update.Pane.StatusText == updateStatus);

                // ---- Unloaded: leaving the pane cancels the download it started ----
                var leaving = new ModulesPaneProbe(root, "leaving");
                leaving.Available("eta", "Eta", "1.0.0");
                leaving.Held["eta"] = new TaskCompletionSource<byte[]>();
                leaving.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(leaving.Buttons(), "Install"));
                bool leavingBegan = PumpUntil(delegate { return leaving.Tokens.Count == 1; }, 20000);
                ok &= Check(sb, "pane-gone: WITNESS the download's token is live while the pane is up",
                    leavingBegan && !leaving.Tokens[0].IsCancellationRequested);
                leaving.Seams.CountsAsLoaded = false;
                leaving.Pane.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.FrameworkElement.UnloadedEvent));
                ok &= Check(sb, "pane-gone: leaving the pane (Unloaded) cancels the token its download holds",
                    leavingBegan && leaving.Tokens[0].IsCancellationRequested);
                leaving.Held["eta"].SetCanceled();
                bool leavingDone = PumpUntil(delegate { return !leaving.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "pane-gone: ...and the cancelled Install leaves nothing behind (" + leaving.Describe() + ")",
                    leavingDone && !Directory.Exists(Path.Combine(leaving.ModulesRoot, "eta")) &&
                    !Directory.Exists(Path.Combine(leaving.StagingRoot, "eta.staged")));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the pane-gone probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: pane-gone scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// N-audit-1106-247: the exit path's CloseOpenWindow closes the About window too. KillSheeps calls it so that no
        /// modal outlives the exit request, and it closed only the settings window, so an Exit from the tray menu while
        /// About was up left the process behind it. The tray's own OpenAbout is driven with the modal loop stood in for
        /// (OptionsShell.ShowAboutForSelfTest): while the window is "up", the exit's close is asked for, and the window
        /// must close and be forgotten. Nothing reaches the desktop: the window is never shown.
        /// </summary>
        private static bool ExitClosesTheAboutWindow(StringBuilder sb)
        {
            bool ok = true;
            bool tracked = false, closed = false, handed = false;
            try
            {
                DesktopAICompanion.Wpf.OptionsShell.ShowAboutForSelfTest = delegate (System.Windows.Window window)
                {
                    handed = true;
                    tracked = DesktopAICompanion.Wpf.OptionsShell.IsAboutOpen;
                    window.Closed += delegate { closed = true; };
                    DesktopAICompanion.Wpf.OptionsShell.CloseOpenWindow();
                    return null;
                };
                DesktopAICompanion.Wpf.OptionsShell.OpenAbout("Synthetic author", "Synthetic pet", "1.0", "Synthetic info");
                ok &= Check(sb, "about: WITNESS the tray's About window is built and tracked while it is up (" +
                    (handed ? "handed over" : "never shown") + ", tracked " + tracked + ")", handed && tracked);
                ok &= Check(sb, "about: the exit's CloseOpenWindow closes the About window, so no modal outlives the exit (closed " +
                    closed + ")", closed);
                ok &= Check(sb, "about: a closed About window is forgotten (open " + DesktopAICompanion.Wpf.OptionsShell.IsAboutOpen + ")",
                    !DesktopAICompanion.Wpf.OptionsShell.IsAboutOpen);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: about: the exit probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                DesktopAICompanion.Wpf.OptionsShell.ShowAboutForSelfTest = null;
            }
            return ok;
        }

        /// <summary>
        /// Marathon-1201 lane w2-hostmods: the Modules pane's halves of audit slice 2, each pressed on its own probe.
        /// F-C02: a failed module's Reinstall asks about every flag its catalog build declares before any download.
        /// F-C04: a declined restart after Uninstall redraws the row with its uninstall line; an uninstall confirmed while that
        /// row's update downloads is kept and the update is not marked. F-V01: a reinstall staged with the restart declined
        /// holds the row's Reinstall and says so. F-V02: a swap that failed at launch (a file under the module held open) is
        /// reported, and the row says why instead of "applies at the next restart". F-C09: an update whose catalog entry
        /// declares a name this app cannot name asks and says so, and the install row counts such names.
        /// </summary>
        private static bool ModulesPaneHostModsFixes(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("hostmods");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                // ---- F-C02: Reinstall asks first ----
                var consent = new ModulesPaneProbe(root, "reinstall-consent");
                consent.FailedToLoad("foo", "Foo", "2.0.0", "Could not load file or assembly.");
                consent.Catalog.Modules[consent.Catalog.Modules.Count - 1].Permissions = ModulePermissions.Speech | ModulePermissions.AgentTranscripts;
                consent.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(consent.Buttons(), "Reinstall v2.0.0"));
                PumpUntil(delegate { return !consent.Pane.IsBusy; }, 20000);
                string firstQuestion = consent.Asked.Count > 0 ? consent.Asked[0] : "(none)";
                ok &= Check(sb, "reinstall-consent: Reinstall of a failed module asks about the flags its catalog build declares before any download, and a no fetches nothing (F-C02; " +
                    consent.Describe() + ")",
                    firstQuestion.StartsWith("Reinstall Foo? | ", StringComparison.Ordinal) && firstQuestion.Contains("AgentTranscripts") &&
                    consent.DownloadsWhenAsked.Count > 0 && consent.DownloadsWhenAsked[0] == 0 && consent.Downloads.Count == 0 &&
                    consent.MarkedIds().Length == 0);
                consent.Answer = delegate (string caption, string text) { return caption == "Reinstall Foo?"; };
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(consent.Buttons(), "Reinstall v2.0.0"));
                bool consented = PumpUntil(delegate { return consent.Downloads.Count == 1 && !consent.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "reinstall-consent: WITNESS a yes reinstalls, asked once more and then the restart (" + consent.Describe() + ")",
                    consented && consent.MarkedAre("foo") && consent.RestartQuestions() == 1);

                // ---- F-V01: a staged reinstall is not offered again ----
                var staged = new ModulesPaneProbe(root, "reinstall-staged");
                staged.FailedToLoad("bar", "Bar", "2.0.0", "Could not load file or assembly.");
                staged.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(staged.Buttons(), "Reinstall v2.0.0"));
                bool stagedOnce = PumpUntil(delegate { return staged.Pane.StatusText.StartsWith("Bar ", StringComparison.Ordinal) && !staged.Pane.IsBusy; }, 20000);
                System.Windows.Controls.Button again = ModulesPaneProbe.Find(staged.Buttons(), "Reinstall v2.0.0");
                ok &= Check(sb, "reinstall-staged: after a declined restart the failed row holds Reinstall and says the reinstall is staged (F-V01; " +
                    (again == null ? "no Reinstall button" : "enabled " + again.IsEnabled) + "; " + staged.Describe() + ")",
                    stagedOnce && staged.MarkedAre("bar") && again != null && !again.IsEnabled &&
                    staged.CountText(DesktopAICompanion.Wpf.ModulesPaneControl.ReinstallStagedNote) == 1);
                ModulesPaneProbe.Press(again);
                PumpUntil(delegate { return !staged.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "reinstall-staged: WITNESS pressing the held Reinstall downloads nothing more (" + staged.Describe() + ")",
                    staged.Downloads.Count == 1 && staged.StagedHolds("bar", "Bar", "2.0.0"));

                // ---- F-C04 (a): the declined restart after Uninstall redraws the row ----
                var declined = new ModulesPaneProbe(root, "uninstall-declined");
                declined.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                declined.Build();
                declined.Answer = delegate (string caption, string text) { return caption == "Uninstall module"; };
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(declined.Buttons(), "Uninstall"));
                ok &= Check(sb, "uninstall-declined: a declined restart after Uninstall redraws the row with its uninstall line (F-C04; marked " +
                    DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("alpha", declined.RemovalMarker) + ")",
                    DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("alpha", declined.RemovalMarker) &&
                    declined.CountText(PendingRemovalNote + " Updating it cancels the uninstall.") == 1 && declined.RestartQuestions() == 1);

                // ---- F-C04 (b): an uninstall confirmed during the row's own download wins ----
                var racing = new ModulesPaneProbe(root, "uninstall-during-download");
                racing.Offer("beta", "Beta", "1.0.0", "1.1.0");
                racing.Held["beta"] = new TaskCompletionSource<byte[]>();
                racing.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(racing.Buttons(), "Update to v1.1.0"));
                bool racingBegan = PumpUntil(delegate { return racing.Downloads.Count == 1; }, 20000);
                racing.Answer = delegate (string caption, string text) { return caption == "Uninstall module"; };
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(racing.Buttons(), "Uninstall"));
                racing.Held["beta"].SetResult(ModulesPaneProbe.Payload(racing.Catalog.Modules[0]));
                bool racingDone = PumpUntil(delegate { return !racing.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "uninstall-during-download: an uninstall confirmed while that row's update downloads is kept, and the update is not marked (F-C04; " +
                    racing.Describe() + "; " + racing.Pane.StatusText + ")",
                    racingBegan && racingDone && DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("beta", racing.RemovalMarker) &&
                    racing.MarkedIds().Length == 0 && !Directory.Exists(Path.Combine(racing.StagingRoot, "beta.staged")) &&
                    racing.Pane.StatusText.Contains("the uninstall still runs at the next start"));

                // ---- F-V02: a swap that failed at launch says why on the row ----
                var failedSwap = new ModulesPaneProbe(root, "update-swap-failed");
                failedSwap.Offer("demo", "Demo", "1.0.0", "1.1.0");
                failedSwap.StageBeforeBuild("demo", "Demo", "1.1.0");
                var reported = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                using (new FileStream(Path.Combine(failedSwap.ModulesRoot, "demo", "Demo.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
                    DesktopAICompanion.Plugins.PendingModuleUpdates.ProcessPending(failedSwap.ModulesRoot, failedSwap.StagingRoot, failedSwap.Marker,
                        null, (folder, message) => reported[folder] = message);
                string swapReason;
                reported.TryGetValue("demo", out swapReason);
                // The actionable reason, not only the opening words (the review's F-V02 evidence point).
                ok &= Check(sb, "update-swap-failed: the launch reports the failed swap of demo with its reason (F-V02; " + (swapReason ?? "no report") + ")",
                    swapReason != null && swapReason.Contains("could not be applied at this start") &&
                    swapReason.Contains("Close other copies of the app and any program using its files, then restart.") &&
                    swapReason.Contains("It stays staged, and the next start tries again."));
                foreach (KeyValuePair<string, string> notice in reported) failedSwap.UpdateNotices[notice.Key] = notice.Value;
                failedSwap.Build();
                ok &= Check(sb, "update-swap-failed: the staged row says why instead of \"applies at the next restart\" (F-V02)",
                    swapReason != null && failedSwap.CountText(swapReason) == 1 && failedSwap.CountText(ModulesPaneProbe.StagedNote) == 0 &&
                    ModulesPaneProbe.Find(failedSwap.Buttons(), "Update to v1.1.0") == null);

                // ---- F-C09: names this app cannot name ----
                var unknown = new ModulesPaneProbe(root, "consent-unknown");
                unknown.Offer("gizmo", "Gizmo", "1.0.0", "1.1.0", ModulePermissions.Speech, ModulePermissions.Speech);
                unknown.Catalog.Modules[unknown.Catalog.Modules.Count - 1].UnknownPermissions = 1;
                unknown.Available("widget", "Widget", "1.0.0");
                unknown.Catalog.Modules[unknown.Catalog.Modules.Count - 1].UnknownPermissions = 2;
                unknown.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(unknown.Buttons(), "Update to v1.1.0"));
                PumpUntil(delegate { return !unknown.Pane.IsBusy; }, 20000);
                string unknownQuestion = unknown.Asked.Count > 0 ? unknown.Asked[0] : "(none)";
                ok &= Check(sb, "consent-unknown: an update whose catalog entry declares a name this app cannot name asks, and says so (F-C09; " +
                    unknown.Describe() + ")",
                    unknownQuestion.StartsWith("Update Gizmo? | ", StringComparison.Ordinal) &&
                    unknownQuestion.Contains("1 permission this version of the app cannot name") && unknown.Downloads.Count == 0);
                ok &= Check(sb, "consent-unknown: the install row counts the names this app cannot name",
                    unknown.CountText("wants: 2 permissions this version of the app cannot name") == 1);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the hostmods probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: hostmods scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// Marathon-1201 lane w2-hostmods, round 2: the Modules pane's halves of the review's findings, each on its own probe.
        /// F-C01 follow-through: the update question's baseline and catalog id are the loader's admission, through the row and
        /// Update all. F-C09: an equal count of unnamed permissions still asks, through both routes. F-C04: an uninstall
        /// confirmed again during the update that would cancel the first wins; a redraw mid-download holds the row's Update;
        /// one copy's failed attempt leaves another copy's published payload. F-V02: an update notice whose module's folder is
        /// gone has a line of its own, and a fresh update staged after a refused one replaces the old notice.
        /// </summary>
        private static bool ModulesPaneHostModsRound2(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("hostmods2");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                // ---- F-C01 follow-through: the admission is the baseline, not the module's Info as it reads now ----
                Func<string, ModulesPaneProbe> grownSince = delegate (string name)
                {
                    var probe = new ModulesPaneProbe(root, name);
                    probe.Offer("gadget", "Gadget", "1.0.0", "1.1.0", ModulePermissions.Speech, ModulePermissions.Speech | ModulePermissions.InputSynthesis);
                    probe.Offer("gizmo", "Gizmo", "1.0.0", "1.1.0", ModulePermissions.Speech, ModulePermissions.Speech | ModulePermissions.AgentTranscripts);
                    // Each module's Info reports a wider set than the loader admitted it with: what it says now, not what the host
                    // enforces until the next start.
                    probe.Loaded["gadget"].Permissions = ModulePermissions.Speech | ModulePermissions.InputSynthesis;
                    probe.Loaded["gizmo"].Permissions = ModulePermissions.Speech | ModulePermissions.AgentTranscripts;
                    probe.Build();
                    return probe;
                };
                ModulesPaneProbe grownRow = grownSince("admitted-baseline-row");
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(grownRow.Buttons(), "Update to v1.1.0"));
                PumpUntil(delegate { return !grownRow.Pane.IsBusy; }, 20000);
                string grownQuestion = grownRow.Asked.Count > 0 ? grownRow.Asked[0] : "(none)";
                ok &= Check(sb, "admitted-baseline: the row's update asks about a permission the module's Info gained after admission (F-C01; " + grownRow.Describe() + ")",
                    grownQuestion.StartsWith("Update Gadget? | ", StringComparison.Ordinal) && grownQuestion.Contains("    InputSynthesis") &&
                    grownRow.Downloads.Count == 0 && grownRow.MarkedIds().Length == 0);
                ModulesPaneProbe grownAll = grownSince("admitted-baseline-all");
                ModulesPaneProbe.Press(ModulesPaneProbe.UpdateAll(grownAll.Buttons()));
                PumpUntil(delegate { return !grownAll.Pane.IsBusy; }, 20000);
                string allQuestions = string.Join(" || ", grownAll.Asked.ToArray());
                ok &= Check(sb, "admitted-baseline: Update all asks about the permissions each module's Info gained after admission (F-C01; " + grownAll.Describe() + ")",
                    grownAll.ConsentQuestions() == 2 && allQuestions.Contains("    InputSynthesis") && allQuestions.Contains("    AgentTranscripts") &&
                    grownAll.Downloads.Count == 0 && grownAll.MarkedIds().Length == 0);

                // The catalog id too: a module admitted as "imp" whose Info now answers "gizmo" is offered imp's build, not gizmo's.
                var renamed = new ModulesPaneProbe(root, "admitted-id");
                renamed.Offer("imp", "Imp", "1.0.0", "1.2.0");
                renamed.Available("gizmo", "Gizmo", "1.1.0");
                renamed.AdmittedIds["imp"] = "imp";
                renamed.Loaded["imp"].Id = "gizmo";
                renamed.Build();
                List<System.Windows.Controls.Button> renamedButtons = renamed.Buttons();
                ok &= Check(sb, "admitted-baseline: the row looks its update up under the id the loader admitted, not the one its Info answers now (F-C01; " +
                    ModulesPaneProbe.Captions(renamedButtons) + ")",
                    ModulesPaneProbe.Find(renamedButtons, "Update to v1.2.0") != null && ModulesPaneProbe.Find(renamedButtons, "Update to v1.1.0") == null);

                // ---- F-C09: one unnamed permission in place of another is still asked about, through both routes ----
                Func<string, ModulesPaneProbe> swappedUnknown = delegate (string name)
                {
                    var probe = new ModulesPaneProbe(root, name);
                    ModulePermissions unnamed = (ModulePermissions)(1 << 30);
                    probe.Offer("gadget", "Gadget", "1.0.0", "1.1.0", ModulePermissions.Speech | unnamed, ModulePermissions.Speech);
                    probe.Catalog.Modules[probe.Catalog.Modules.Count - 1].UnknownPermissions = 1;
                    probe.Offer("gizmo", "Gizmo", "1.0.0", "1.1.0", ModulePermissions.Speech | unnamed, ModulePermissions.Speech);
                    probe.Catalog.Modules[probe.Catalog.Modules.Count - 1].UnknownPermissions = 1;
                    probe.Build();
                    return probe;
                };
                ModulesPaneProbe swappedRow = swappedUnknown("unknown-swapped-row");
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(swappedRow.Buttons(), "Update to v1.1.0"));
                PumpUntil(delegate { return !swappedRow.Pane.IsBusy; }, 20000);
                string swappedQuestion = swappedRow.Asked.Count > 0 ? swappedRow.Asked[0] : "(none)";
                ok &= Check(sb, "unknown-swapped: a row's update declaring as many unnamed permissions as the installed copy held still asks, and discloses them (F-C09; " +
                    swappedRow.Describe() + ")",
                    swappedQuestion.StartsWith("Update Gadget? | ", StringComparison.Ordinal) &&
                    swappedQuestion.Contains("    1 permission this version of the app cannot name") &&
                    swappedQuestion.Contains("whether the installed copy already had it") && swappedRow.Downloads.Count == 0);
                ModulesPaneProbe swappedAll = swappedUnknown("unknown-swapped-all");
                ModulesPaneProbe.Press(ModulesPaneProbe.UpdateAll(swappedAll.Buttons()));
                PumpUntil(delegate { return !swappedAll.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "unknown-swapped: Update all asks about each update declaring as many unnamed permissions as its installed copy held (F-C09; " +
                    swappedAll.Describe() + ")",
                    swappedAll.ConsentQuestions() == 2 && swappedAll.Downloads.Count == 0 && swappedAll.MarkedIds().Length == 0);

                // ---- F-C04: an uninstall confirmed AGAIN during the update that would cancel the first one wins ----
                var reconfirmed = new ModulesPaneProbe(root, "uninstall-reconfirmed");
                reconfirmed.Offer("beta", "Beta", "1.0.0", "1.1.0");
                reconfirmed.Held["beta"] = new TaskCompletionSource<byte[]>();
                reconfirmed.Build();
                reconfirmed.Answer = delegate (string caption, string text) { return caption == "Uninstall module"; };
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(reconfirmed.Buttons(), "Uninstall"));
                bool markedFirst = DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("beta", reconfirmed.RemovalMarker);
                // The user chooses the module (its update may cancel that uninstall, F352)...
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(reconfirmed.Buttons(), "Update to v1.1.0"));
                bool reconfirmedBegan = PumpUntil(delegate { return reconfirmed.Downloads.Count == 1; }, 20000);
                // ...and then confirms the uninstall again while it downloads.
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(reconfirmed.Buttons(), "Uninstall"));
                reconfirmed.Held["beta"].SetResult(ModulesPaneProbe.Payload(reconfirmed.Catalog.Modules[0]));
                bool reconfirmedDone = PumpUntil(delegate { return !reconfirmed.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "uninstall-reconfirmed: an uninstall confirmed again during the update that would cancel the first one wins (F-C04; marked first " +
                    markedFirst + ", " + reconfirmed.Describe() + "; " + reconfirmed.Pane.StatusText + ")",
                    markedFirst && reconfirmedBegan && reconfirmedDone &&
                    DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("beta", reconfirmed.RemovalMarker) &&
                    reconfirmed.MarkedIds().Length == 0 && AttemptFolders(reconfirmed) == 0 &&
                    !Directory.Exists(Path.Combine(reconfirmed.StagingRoot, "beta.staged")) &&
                    reconfirmed.Pane.StatusText.Contains("the uninstall still runs at the next start"));

                // ---- F-C04: a redraw before the download completes holds that row's Update ----
                var redrawn = new ModulesPaneProbe(root, "redraw-mid-download");
                redrawn.FailedToLoad("bar", "Bar", "2.0.0", "Could not load file or assembly.");
                redrawn.Offer("beta", "Beta", "1.0.0", "1.1.0");
                redrawn.Offer("gamma", "Gamma", "1.0.0", "1.1.0", ModulePermissions.ClaudeCodeSignIn, ModulePermissions.ClaudeCodeSignIn);
                redrawn.Held["beta"] = new TaskCompletionSource<byte[]>();
                redrawn.Held["bar"] = new TaskCompletionSource<byte[]>();
                redrawn.Build();
                // bar's Reinstall first (a failed row), then beta's Update: both download while the rows are drawn again.
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(redrawn.Buttons(), "Reinstall v2.0.0"));
                bool reinstallBegan = PumpUntil(delegate { return redrawn.Downloads.Count == 1; }, 20000);
                System.Windows.Controls.Button betaBefore = ModulesPaneProbe.Find(redrawn.Buttons(), "Update to v1.1.0");
                ModulesPaneProbe.Press(betaBefore);
                bool redrawBegan = reinstallBegan && PumpUntil(delegate { return redrawn.Downloads.Count == 2; }, 20000);
                // The rows are drawn again while beta downloads: the user allows gamma the shared sign-in.
                redrawn.Answer = delegate (string caption, string text) { return caption == "Allow the shared Claude Code sign-in?"; };
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(redrawn.Buttons(), "Allow sign-in"));
                List<System.Windows.Controls.Button> updatesAfter = redrawn.Buttons().FindAll(delegate (System.Windows.Controls.Button b)
                {
                    return (b.Content as string) == "Update to v1.1.0";
                });
                System.Windows.Controls.Button betaAfter = updatesAfter.Count > 0 ? updatesAfter[0] : null;
                System.Windows.Controls.Button barAfter = ModulesPaneProbe.Find(redrawn.Buttons(), "Reinstall v2.0.0");
                string heldGot = betaAfter == null ? "no button" : "enabled " + betaAfter.IsEnabled + ", tooltip " + (betaAfter.ToolTip as string ?? "none");
                string reinstallHeld = barAfter == null ? "no button" : "enabled " + barAfter.IsEnabled + ", tooltip " + (barAfter.ToolTip as string ?? "none");
                ModulesPaneProbe.Press(betaAfter);    // the redrawn buttons: held, with no handler
                ModulesPaneProbe.Press(barAfter);
                ModulesPaneProbe.Press(betaBefore);   // the button drawn before: its press is refused
                PumpDispatcher();
                int downloadsWhileHeld = redrawn.Downloads.Count;
                redrawn.Answer = delegate { return false; };
                redrawn.Held["beta"].SetResult(ModulesPaneProbe.Payload(redrawn.Catalog.Modules[1]));
                redrawn.Held["bar"].SetResult(ModulesPaneProbe.Payload(redrawn.Catalog.Modules[0]));
                bool redrawDone = PumpUntil(delegate { return !redrawn.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "redraw-mid-download: a redraw while a row's update downloads holds that row's Update, and no second download starts (F-C04; " +
                    heldGot + "; downloads while held " + downloadsWhileHeld + "; " + redrawn.Describe() + ")",
                    redrawBegan && redrawDone && redrawn.GrantCalls.Count == 1 && betaAfter != null && !betaAfter.IsEnabled &&
                    (betaAfter.ToolTip as string) == DesktopAICompanion.Wpf.ModulesPaneControl.DownloadingNote &&
                    downloadsWhileHeld == 2 && redrawn.Downloads.Count == 2 && redrawn.MarkedAre("bar", "beta") && redrawn.StagedHolds("beta", "Beta", "1.1.0"));
                ok &= Check(sb, "redraw-mid-download: a redraw while a failed row's reinstall downloads holds its Reinstall (F-C04, F-V01; " + reinstallHeld + ")",
                    barAfter != null && !barAfter.IsEnabled && (barAfter.ToolTip as string) == DesktopAICompanion.Wpf.ModulesPaneControl.DownloadingNote &&
                    downloadsWhileHeld == 2 && redrawn.StagedHolds("bar", "Bar", "2.0.0"));
                ok &= Check(sb, "redraw-mid-download: WITNESS once both have published, the rows are drawn again and say each is staged",
                    redrawn.CountText(ModulesPaneProbe.StagedNote) == 1 && redrawn.CountText(DesktopAICompanion.Wpf.ModulesPaneControl.ReinstallStagedNote) == 1 &&
                    updatesAfter.Count == 2 &&
                    redrawn.Buttons().FindAll(delegate (System.Windows.Controls.Button b) { return (b.Content as string) == "Update to v1.1.0"; }).Count == 1);

                // ---- F-C04: a check while a module installs holds its Install on the list drawn again ----
                var installing = new ModulesPaneProbe(root, "install-mid-download");
                installing.Available("delta", "Delta", "1.0.0");
                installing.Held["delta"] = new TaskCompletionSource<byte[]>();
                installing.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(installing.Buttons(), "Install"));
                bool installBegan = PumpUntil(delegate { return installing.Downloads.Count == 1; }, 20000);
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(installing.Buttons(), "Check for modules online"));
                PumpUntil(delegate { return installing.Refreshes == 1 && installing.Pane.StatusText.StartsWith("Checked", StringComparison.Ordinal); }, 20000);
                System.Windows.Controls.Button installAfter = ModulesPaneProbe.Find(installing.Buttons(), "Install");
                string installHeld = installAfter == null ? "no button" : "enabled " + installAfter.IsEnabled + ", tooltip " + (installAfter.ToolTip as string ?? "none");
                ModulesPaneProbe.Press(installAfter);   // held: its press is refused, nothing more is fetched
                PumpDispatcher();
                int installDownloads = installing.Downloads.Count;
                installing.Held["delta"].SetResult(ModulesPaneProbe.Payload(installing.Catalog.Modules[0]));
                PumpUntil(delegate { return !installing.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "install-mid-download: a check while a module installs holds its Install on the list drawn again (F-C04; " + installHeld +
                    "; downloads " + installDownloads + ")",
                    installBegan && installAfter != null && !installAfter.IsEnabled &&
                    (installAfter.ToolTip as string) == DesktopAICompanion.Wpf.ModulesPaneControl.DownloadingNote && installDownloads == 1);

                // ---- F-C04: two copies of the app at one folder: one's failed attempt leaves the other's published payload ----
                var copyA = new ModulesPaneProbe(root, "overlap");
                copyA.Offer("beta", "Beta", "1.0.0", "1.1.0");
                copyA.Held["beta"] = new TaskCompletionSource<byte[]>();
                copyA.Build();
                var copyB = new ModulesPaneProbe(root, "overlap");   // a second copy over the same modules, staging and markers
                copyB.Offer("beta", "Beta", "1.0.0", "1.1.0");
                copyB.Held["beta"] = new TaskCompletionSource<byte[]>();
                copyB.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(copyA.Buttons(), "Update to v1.1.0"));
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(copyB.Buttons(), "Update to v1.1.0"));
                bool bothBegan = PumpUntil(delegate { return copyA.Downloads.Count == 1 && copyB.Downloads.Count == 1; }, 20000);
                copyB.Held["beta"].SetResult(ModulesPaneProbe.Payload(copyB.Catalog.Modules[0]));
                PumpUntil(delegate { return !copyB.Pane.IsBusy; }, 20000);
                bool bPublished = copyB.MarkedAre("beta") && copyB.StagedHolds("beta", "Beta", "1.1.0");
                copyA.Held["beta"].SetResult(new byte[] { 1, 2, 3 });   // no zip: the unpack fails and its cleanup runs
                bool aDone = PumpUntil(delegate { return !copyA.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "overlap: one copy's failed attempt at a folder leaves the payload another copy published for it (F-C04; B published " +
                    bPublished + "; " + copyA.Describe() + "; attempt folders " + AttemptFolders(copyA) + ")",
                    bothBegan && bPublished && aDone && copyA.MarkedAre("beta") && copyA.StagedHolds("beta", "Beta", "1.1.0") && AttemptFolders(copyA) == 0);

                // ---- F-V02: an update notice whose module's folder is gone has a line of its own ----
                var missing = new ModulesPaneProbe(root, "update-folder-missing");
                missing.Offer("alpha", "Alpha", "1.0.0", "1.0.0");
                string demoFolder = Directory.CreateDirectory(Path.Combine(missing.ModulesRoot, "demo")).FullName;
                File.WriteAllText(Path.Combine(demoFolder, "Demo.dll"), "demo 1.0.0");
                missing.StageBeforeBuild("demo", "Demo", "1.1.0");
                DesktopAICompanion.Plugins.PendingModuleUpdates.ProcessPending(missing.ModulesRoot, missing.StagingRoot, missing.Marker, null,
                    (folder, message) => missing.UpdateNotices[folder] = message,
                    delegate (string step) { return step == "swap-in" || step == "restore" ? new IOException("held for the test", unchecked((int)0x80070020)) : null; });
                string missingNotice;
                missing.UpdateNotices.TryGetValue("demo", out missingNotice);
                missing.Build();
                ok &= Check(sb, "update-folder-missing: an update notice whose module's folder is gone still has a line of its own (F-V02; folder " +
                    Directory.Exists(demoFolder) + "; " + (missingNotice ?? "no notice") + ")",
                    !Directory.Exists(demoFolder) && missingNotice != null && missingNotice.Contains("the module's folder is missing") &&
                    missing.CountText(missingNotice) == 1);

                // ---- F-V02: a fresh update staged after a refused one replaces the refusal on its row ----
                var restaged = new ModulesPaneProbe(root, "update-restaged");
                restaged.Offer("demo", "Demo", "1.0.0", "1.1.0");
                string refusedPayload = DesktopAICompanion.Plugins.PendingModuleUpdates.PrepareStagingDirectory("demo", restaged.StagingRoot);
                File.WriteAllText(Path.Combine(refusedPayload, "readme.txt"), "no module here");
                DesktopAICompanion.Plugins.PendingModuleUpdates.MarkForUpdate("demo", restaged.Marker);
                DesktopAICompanion.Plugins.PendingModuleUpdates.ProcessPending(restaged.ModulesRoot, restaged.StagingRoot, restaged.Marker, null,
                    (folder, message) => restaged.UpdateNotices[folder] = message);
                string refusedNotice;
                restaged.UpdateNotices.TryGetValue("demo", out refusedNotice);
                restaged.Build();
                bool refusalShown = refusedNotice != null && restaged.CountText(refusedNotice) == 1;
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(restaged.Buttons(), "Update to v1.1.0"));
                bool restagedDone = PumpUntil(delegate { return !restaged.Pane.IsBusy && restaged.MarkedIds().Length == 1; }, 20000);
                ok &= Check(sb, "update-restaged: a fresh update staged after a refused one replaces the refusal on its row (F-V02; shown first " + refusalShown +
                    ", superseded " + string.Join(",", restaged.Superseded.ToArray()) + "; " + restaged.Describe() + ")",
                    refusalShown && restagedDone && restaged.Superseded.Contains("demo") && restaged.CountText(refusedNotice) == 0 &&
                    restaged.CountText(ModulesPaneProbe.StagedNote) == 1 && restaged.StagedHolds("demo", "Demo", "1.1.0"));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the hostmods round-2 probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: hostmods round-2 scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// Marathon-1201 lane w2-hostmods, round 3: the Modules pane's halves of the review's second and fifth points, and the
        /// two display lookups that fall out of the admission binding. The sign-in row's eligibility, the id its answer is
        /// read and written under, and the name its question uses are the loader's admission of the folder, whatever the
        /// module's live Info says now or whether it can be read. Update all checks again after the download and refuses over
        /// an uninstall confirmed since; a publication whose uninstall could not be cancelled is partial progress. The install
        /// cards and the refused-entry line look a module up by its admitted id.
        /// </summary>
        private static bool ModulesPaneHostModsRound3(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("hostmods3");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            FileStream holdRemovals = null;
            try
            {
                // ---- the sign-in row is bound to the admission: a live Info answering another module's id ----
                var swapped = new ModulesPaneProbe(root, "signin-admitted-id");
                swapped.Offer("aibrain", "AI Brain", "1.0.0", "1.0.0", ModulePermissions.ClaudeCodeSignIn, ModulePermissions.ClaudeCodeSignIn);
                swapped.AdmittedIds["aibrain"] = "aibrain";
                swapped.Loaded["aibrain"].Id = "remembrance";     // what the module's Info answers now, after admission
                swapped.Loaded["aibrain"].Name = "Remembrance";
                swapped.Granted.Add("remembrance");                // another module's standing consent
                swapped.Build();
                List<System.Windows.Controls.Button> swappedButtons = swapped.Buttons();
                System.Windows.Controls.Button allow = ModulesPaneProbe.Find(swappedButtons, "Allow sign-in");
                swapped.Answer = delegate (string caption, string text) { return caption == "Allow the shared Claude Code sign-in?"; };
                ModulesPaneProbe.Press(allow);
                PumpDispatcher();
                string swappedQuestion = swapped.Asked.Count > 0 ? swapped.Asked[0] : "(none)";
                ok &= Check(sb, "signin-admitted: the sign-in button reads, asks and writes under the admitted id when the live Info answers another (round 3; " +
                    ModulesPaneProbe.Captions(swappedButtons) + "; " + swappedQuestion + "; " + string.Join(", ", swapped.GrantCalls.ToArray()) + ")",
                    allow != null && swapped.Asked.Count == 1 &&
                    swappedQuestion == "Allow the shared Claude Code sign-in? | " + DesktopAICompanion.Plugins.ModulePermissionConsent.GrantPromptText("aibrain") &&
                    swapped.GrantCalls.Count == 1 && swapped.GrantCalls[0] == "aibrain=allow after 0 downloads" && swapped.Granted.Contains("remembrance"));

                // ---- ...and Revoke stays offered while the admitted grant is effective ----
                var dropped = new ModulesPaneProbe(root, "signin-admitted-flag");
                dropped.Offer("aibrain", "AI Brain", "1.0.0", "1.0.0", ModulePermissions.ClaudeCodeSignIn, ModulePermissions.ClaudeCodeSignIn);
                dropped.Offer("remembrance", "Remembrance", "1.0.0", "1.0.0", ModulePermissions.ClaudeCodeSignIn, ModulePermissions.ClaudeCodeSignIn);
                dropped.Loaded["aibrain"].Permissions = ModulePermissions.None;   // the live Info drops the flag after admission
                dropped.Loaded.Remove("remembrance");                             // and this one's Info cannot be read now
                dropped.AdmittedIds["remembrance"] = "remembrance";
                dropped.Granted.Add("aibrain");
                dropped.Granted.Add("remembrance");
                dropped.Build();
                List<System.Windows.Controls.Button> revokes = dropped.Buttons().FindAll(delegate (System.Windows.Controls.Button b)
                {
                    return (b.Content as string) == "Revoke sign-in";
                });
                foreach (System.Windows.Controls.Button revoke in revokes) ModulesPaneProbe.Press(revoke);
                PumpDispatcher();
                var revoked = new List<string>(dropped.GrantCalls);
                revoked.Sort(StringComparer.Ordinal);
                ok &= Check(sb, "signin-admitted: Revoke stays offered while the admitted grant is effective, when the live Info drops the flag or cannot be read (round 3; revoke buttons " +
                    revokes.Count + "; " + string.Join(", ", revoked.ToArray()) + ")",
                    revokes.Count == 2 && revoked.Count == 2 && revoked[0] == "aibrain=revoke after 0 downloads" &&
                    revoked[1] == "remembrance=revoke after 0 downloads" && dropped.Granted.Count == 0);

                // ---- the install cards by the admitted id: a live Info answering "gizmo" hides gizmo's card no more ----
                var renamed = new ModulesPaneProbe(root, "admitted-id-available");
                renamed.Offer("imp", "Imp", "1.0.0", "1.2.0");
                renamed.Available("gizmo", "Gizmo", "1.1.0");
                renamed.AdmittedIds["imp"] = "imp";
                renamed.Loaded["imp"].Id = "gizmo";
                renamed.Build();
                List<System.Windows.Controls.Button> renamedButtons = renamed.Buttons();
                ok &= Check(sb, "admitted-available: a module whose live Info answers another id leaves that module's install card offered (round 3; " +
                    ModulesPaneProbe.Captions(renamedButtons) + ")",
                    ModulesPaneProbe.Find(renamedButtons, "Install") != null);

                // ---- the refused-entry line by the admitted id, for a module loaded from a folder named otherwise ----
                var refused = new ModulesPaneProbe(root, "admitted-id-refused");
                refused.Installed("af-folder", "AgentFlow", "1.4.2");
                refused.Loaded["af-folder"].Id = "agentflow";
                refused.AdmittedIds["af-folder"] = "agentflow";
                refused.Catalog.Rejected.Add(new CatalogRejection
                {
                    Kind = CatalogRejection.Module, Index = 0, Id = "agentflow", Name = "AgentFlow", Version = "1.5.0",
                    Rule = "description is 1049 characters, the limit is 1024",
                });
                refused.Build();
                ok &= Check(sb, "admitted-refused: a row loaded from a folder named otherwise says its catalog entry was refused, found under its admitted id (round 3)",
                    refused.CountText("v1.5.0 is in the catalog but its entry is invalid, so it is not offered (see above).") == 1);

                // ---- Update all checks again after the download: an uninstall confirmed since wins ----
                // Two offers, since Update all is shown for two or more: alpha is served at once, beta is held.
                var allRaced = new ModulesPaneProbe(root, "update-all-uninstall-since");
                allRaced.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                allRaced.Offer("beta", "Beta", "1.0.0", "1.1.0");
                allRaced.Held["beta"] = new TaskCompletionSource<byte[]>();
                allRaced.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.UpdateAll(allRaced.Buttons()));
                bool allBegan = PumpUntil(delegate { return allRaced.Downloads.Count == 2; }, 20000);
                // Another copy of the app confirms an uninstall of beta while it downloads.
                DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval("beta", "beta", allRaced.RemovalMarker);
                allRaced.Held["beta"].SetResult(ModulesPaneProbe.Payload(allRaced.Catalog.Modules[1]));
                bool allDone = PumpUntil(delegate { return !allRaced.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "update-all-uninstall-since: Update all leaves a module whose uninstall was confirmed while it downloaded, and the uninstall stays (round 3; " +
                    allRaced.Describe() + "; " + allRaced.Pane.StatusText.Replace(Environment.NewLine, " / ") + ")",
                    allBegan && allDone && DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("beta", allRaced.RemovalMarker) &&
                    allRaced.MarkedAre("alpha") && allRaced.StagedHolds("alpha", "Alpha", "1.1.0") && AttemptFolders(allRaced) == 0 &&
                    !Directory.Exists(Path.Combine(allRaced.StagingRoot, "beta.staged")) &&
                    allRaced.Pane.StatusText.Contains("✗ Left Beta as it is. ") &&
                    allRaced.Pane.StatusText.Contains("the uninstall still runs at the next start"));

                // ---- a publication whose uninstall could not be cancelled is partial progress, said so ----
                var stays = new ModulesPaneProbe(root, "update-uninstall-stays");
                stays.Offer("beta", "Beta", "1.0.0", "1.1.0");
                stays.Build();
                stays.Answer = delegate (string caption, string text) { return caption == "Uninstall module"; };
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(stays.Buttons(), "Uninstall"));
                bool staysMarked = DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("beta", stays.RemovalMarker);
                int restartsBefore = stays.RestartQuestions();
                stays.Answer = delegate { return false; };
                // The removal marker is held as the publication begins: the hand-over succeeds, the cancel cannot be written.
                stays.BeforePublish = delegate (string folder)
                {
                    if (holdRemovals == null)
                        holdRemovals = new FileStream(stays.RemovalMarker, FileMode.Open, FileAccess.Read, FileShare.Read);
                };
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(stays.Buttons(), "Update to v1.1.0"));
                bool staysDone = PumpUntil(delegate { return stays.Downloads.Count == 1 && !stays.Pane.IsBusy; }, 20000);
                bool held = holdRemovals != null;
                if (holdRemovals != null) { holdRemovals.Dispose(); holdRemovals = null; }
                string staysStatus = stays.Pane.StatusText;
                ok &= Check(sb, "update-uninstall-stays: an update handed over whose uninstall could not be cancelled is reported as staged with the uninstall still waiting (round 3; held " +
                    held + "; " + stays.Describe() + "; " + staysStatus + ")",
                    staysMarked && staysDone && held &&
                    staysStatus.StartsWith("Beta v1.1.0 is staged, but the uninstall waiting for the next start could not be cancelled (", StringComparison.Ordinal) &&
                    staysStatus.EndsWith("so the next start uninstalls it first and the staged copy is then discarded.", StringComparison.Ordinal) &&
                    stays.Superseded.Contains("beta") && stays.MarkedAre("beta") && stays.StagedHolds("beta", "Beta", "1.1.0") &&
                    DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("beta", stays.RemovalMarker) &&
                    stays.RestartQuestions() == restartsBefore);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the hostmods round-3 probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (holdRemovals != null) holdRemovals.Dispose();
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: hostmods round-3 scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// Marathon-1201 lane w2-hostmods, round 4: the review's second and third points, at the pane. (2) The removal revision
        /// a single Update or Reinstall may cancel is read at the press, before its permission question: an uninstall another
        /// copy of the app confirms while the question is open refuses the publication and stays. (3) A reinstall whose install
        /// folder went during the download (an uninstall whose cleanup still waits) places the module only under the revision
        /// its press reviewed: an uninstall confirmed since stays, nothing is placed. The WITNESS: an uninstall that already
        /// waited at an Install's press, its folder gone, is the one the placement cancels.
        /// </summary>
        private static bool ModulesPaneHostModsRound4(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("hostmods4");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                // ---- (2) Update: an uninstall confirmed while the permission question is open ----
                var asking = new ModulesPaneProbe(root, "update-review-at-press");
                asking.Offer("gadget", "Gadget", "1.0.0", "1.1.0", ModulePermissions.Speech, ModulePermissions.Speech | ModulePermissions.InputSynthesis);
                asking.Build();
                string updateConfirmed = null;
                asking.Answer = delegate (string caption, string text)
                {
                    if (caption != "Update Gadget?") return false;
                    // Another copy of the app confirms an uninstall of gadget while this question is on screen; the user says yes.
                    DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval("gadget", "gadget", asking.RemovalMarker);
                    updateConfirmed = DesktopAICompanion.Plugins.PendingModuleRemovals.RevisionOf("gadget", asking.RemovalMarker);
                    return true;
                };
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(asking.Buttons(), "Update to v1.1.0"));
                bool askingDone = PumpUntil(delegate { return asking.Downloads.Count == 1 && !asking.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "update-review-at-press: an uninstall confirmed while the update's question is open refuses the publication, and stays (round 4; " +
                    asking.Describe() + "; " + asking.Pane.StatusText + ")",
                    askingDone && updateConfirmed != null &&
                    DesktopAICompanion.Plugins.PendingModuleRemovals.RevisionOf("gadget", asking.RemovalMarker) == updateConfirmed &&
                    asking.MarkedIds().Length == 0 && AttemptFolders(asking) == 0 &&
                    !Directory.Exists(Path.Combine(asking.StagingRoot, "gadget.staged")) &&
                    asking.Pane.StatusText.Contains("the uninstall still runs at the next start"));

                // ---- (2) Reinstall: the same, while the reinstall's question is open ----
                var repairing = new ModulesPaneProbe(root, "reinstall-review-at-press");
                repairing.FailedToLoad("bar", "Bar", "2.0.0", "Could not load file or assembly.");
                repairing.Catalog.Modules[repairing.Catalog.Modules.Count - 1].Permissions = ModulePermissions.Speech;   // so it asks
                repairing.Build();
                string reinstallConfirmed = null;
                repairing.Answer = delegate (string caption, string text)
                {
                    if (caption != "Reinstall Bar?") return false;
                    DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval("bar", "bar", repairing.RemovalMarker);
                    reinstallConfirmed = DesktopAICompanion.Plugins.PendingModuleRemovals.RevisionOf("bar", repairing.RemovalMarker);
                    return true;
                };
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(repairing.Buttons(), "Reinstall v2.0.0"));
                bool repairingDone = PumpUntil(delegate { return repairing.Downloads.Count == 1 && !repairing.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "reinstall-review-at-press: an uninstall confirmed while the reinstall's question is open refuses the publication, and stays (round 4; " +
                    repairing.Describe() + "; " + repairing.Pane.StatusText + ")",
                    repairingDone && reinstallConfirmed != null &&
                    DesktopAICompanion.Plugins.PendingModuleRemovals.RevisionOf("bar", repairing.RemovalMarker) == reinstallConfirmed &&
                    repairing.MarkedIds().Length == 0 && AttemptFolders(repairing) == 0 &&
                    !Directory.Exists(Path.Combine(repairing.StagingRoot, "bar.staged")) &&
                    repairing.Pane.StatusText.Contains("the uninstall still runs at the next start"));

                // ---- (3) Reinstall whose install folder goes during the download, with an uninstall confirmed since ----
                var gone = new ModulesPaneProbe(root, "reinstall-folder-gone");
                gone.FailedToLoad("bar", "Bar", "2.0.0", "Could not load file or assembly.");
                gone.Held["bar"] = new TaskCompletionSource<byte[]>();
                gone.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(gone.Buttons(), "Reinstall v2.0.0"));
                bool goneBegan = PumpUntil(delegate { return gone.Downloads.Count == 1; }, 20000);
                // Another copy of the app confirms an uninstall of bar, and its start removes the install folder; the data cleanup
                // still waits, so the line stays.
                DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval("bar", "bar", gone.RemovalMarker);
                string goneConfirmed = DesktopAICompanion.Plugins.PendingModuleRemovals.RevisionOf("bar", gone.RemovalMarker);
                string barFolder = Path.Combine(gone.ModulesRoot, "bar");
                Directory.Delete(barFolder, true);
                gone.Held["bar"].SetResult(ModulesPaneProbe.Payload(gone.Catalog.Modules[0]));
                bool goneDone = PumpUntil(delegate { return !gone.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "reinstall-folder-gone: a reinstall whose install folder went during the download places nothing over an uninstall confirmed since, and it stays (round 4; folder " +
                    Directory.Exists(barFolder) + "; " + gone.Describe() + "; " + gone.Pane.StatusText + ")",
                    goneBegan && goneDone && goneConfirmed != null && !Directory.Exists(barFolder) &&
                    DesktopAICompanion.Plugins.PendingModuleRemovals.RevisionOf("bar", gone.RemovalMarker) == goneConfirmed &&
                    AttemptFolders(gone) == 0 && gone.Pane.StatusText.Contains("the uninstall still runs at the next start"));

                // ---- WITNESS: an uninstall that waited at the press, its folder gone, is the one an Install's placement cancels ----
                var back = new ModulesPaneProbe(root, "install-cancels-reviewed");
                back.Available("delta", "Delta", "1.0.0");
                DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval("delta", "delta", back.RemovalMarker);
                back.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(back.Buttons(), "Install"));
                bool backDone = PumpUntil(delegate { return back.Downloads.Count == 1 && !back.Pane.IsBusy; }, 20000);
                string placed = Path.Combine(back.ModulesRoot, "delta", "Delta.dll");
                ok &= Check(sb, "install-cancels-reviewed: WITNESS an uninstall that waited at the Install's press is the one its placement cancels (round 4; placed " +
                    File.Exists(placed) + "; " + back.Describe() + "; " + back.Pane.StatusText + ")",
                    backDone && File.Exists(placed) && File.ReadAllText(placed) == "delta 1.0.0" &&
                    !DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("delta", back.RemovalMarker) && AttemptFolders(back) == 0);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the hostmods round-4 probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: hostmods round-4 scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// Marathon-1201 lane w2-hostmods, round 5, at the pane. (1) A failed row's Reinstall whose install folder a later
        /// uninstall removed and FINISHED during the download (another copy of the app and its start, so the line went too)
        /// puts nothing back, and says so. (2) An Install over an uninstall whose cancel cannot be written places nothing, and
        /// says the uninstall still runs at the next start. (3) A refusal says only that the pending uninstall does not match
        /// what the press checked, never when it was confirmed: a marker the press could not read, and in Update all a
        /// confirmation made before that module's transfer began.
        /// </summary>
        private static bool ModulesPaneHostModsRound5(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("hostmods5");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            FileStream hold = null;
            try
            {
                // ---- (1) Reinstall whose folder a later uninstall removed and finished during the download ----
                var finished = new ModulesPaneProbe(root, "reinstall-uninstall-finished");
                finished.FailedToLoad("bar", "Bar", "2.0.0", "Could not load file or assembly.");
                finished.Held["bar"] = new TaskCompletionSource<byte[]>();
                finished.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(finished.Buttons(), "Reinstall v2.0.0"));
                bool finishedBegan = PumpUntil(delegate { return finished.Downloads.Count == 1; }, 20000);
                // Another copy of the app confirms an uninstall of bar, and a start removes it and finishes.
                DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval("bar", "bar", finished.RemovalMarker);
                IReadOnlyList<string> finishedLeft = DesktopAICompanion.Plugins.PendingModuleRemovals.ProcessPending(finished.ModulesRoot,
                    finished.RemovalMarker, Path.Combine(root, "reinstall-uninstall-finished", "data"), finished.StagingRoot, null);
                string barFolder = Path.Combine(finished.ModulesRoot, "bar");
                bool finishedFirst = finishedLeft.Count == 0 && !Directory.Exists(barFolder) && !File.Exists(finished.RemovalMarker);
                finished.Held["bar"].SetResult(ModulesPaneProbe.Payload(finished.Catalog.Modules[0]));
                bool finishedDone = PumpUntil(delegate { return !finished.Pane.IsBusy; }, 20000);
                ok &= Check(sb, "reinstall-uninstall-finished: a reinstall whose install folder a later uninstall removed and finished puts nothing back, and says so (round 5; finished first " +
                    finishedFirst + ", folder " + Directory.Exists(barFolder) + "; " + finished.Describe() + "; " + finished.Pane.StatusText + ")",
                    finishedBegan && finishedDone && finishedFirst && !Directory.Exists(barFolder) && AttemptFolders(finished) == 0 &&
                    finished.MarkedIds().Length == 0 && finished.RestartQuestions() == 0 &&
                    finished.Pane.StatusText == "Didn't reinstall Bar: its install folder was not there when the app looked, and no uninstall the " +
                        "app checked when you pressed the button is waiting for it, so the app did not put it back. Install it again if you want it.");

                // ---- (2) Install over an uninstall whose cancel cannot be written ----
                var stuck = new ModulesPaneProbe(root, "install-cancel-fails");
                stuck.Available("delta", "Delta", "1.0.0");
                DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval("delta", "delta", stuck.RemovalMarker);
                string stuckReviewed = DesktopAICompanion.Plugins.PendingModuleRemovals.RevisionOf("delta", stuck.RemovalMarker);
                stuck.Build();
                // Held for reading only: the press and the placement read the marker, and the cancel (a delete) fails.
                hold = new FileStream(stuck.RemovalMarker, FileMode.Open, FileAccess.Read, FileShare.Read);
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(stuck.Buttons(), "Install"));
                bool stuckDone = PumpUntil(delegate { return stuck.Downloads.Count == 1 && !stuck.Pane.IsBusy; }, 20000);
                hold.Dispose();
                hold = null;
                string stuckStatus = stuck.Pane.StatusText;
                ok &= Check(sb, "install-cancel-fails: an Install whose uninstall cannot be cancelled places nothing and says the uninstall still runs (round 5; installed " +
                    Directory.Exists(Path.Combine(stuck.ModulesRoot, "delta")) + "; " + stuck.Describe() + "; " + stuckStatus + ")",
                    stuckDone && !Directory.Exists(Path.Combine(stuck.ModulesRoot, "delta")) && AttemptFolders(stuck) == 0 &&
                    DesktopAICompanion.Plugins.PendingModuleRemovals.RevisionOf("delta", stuck.RemovalMarker) == stuckReviewed &&
                    stuck.RestartQuestions() == 0 &&
                    stuckStatus.StartsWith("Didn't install Delta: the uninstall waiting for the next start could not be cancelled (", StringComparison.Ordinal) &&
                    stuckStatus.EndsWith("so nothing was put in place, and that uninstall still runs at the next start. Install it again after the restart if you want it.", StringComparison.Ordinal));

                // ---- (3a) An uninstall waiting before the press, the marker unreadable at the press and readable at landing ----
                var unread = new ModulesPaneProbe(root, "unreadable-at-press");
                unread.Available("delta", "Delta", "1.0.0");
                DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval("delta", "delta", unread.RemovalMarker);
                string unreadLine = DesktopAICompanion.Plugins.PendingModuleRemovals.RevisionOf("delta", unread.RemovalMarker);
                unread.Held["delta"] = new TaskCompletionSource<byte[]>();
                unread.Build();
                hold = new FileStream(unread.RemovalMarker, FileMode.Open, FileAccess.Read, FileShare.None);
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(unread.Buttons(), "Install"));
                bool unreadBegan = PumpUntil(delegate { return unread.Downloads.Count == 1; }, 20000);
                hold.Dispose();
                hold = null;
                unread.Held["delta"].SetResult(ModulesPaneProbe.Payload(unread.Catalog.Modules[0]));
                bool unreadDone = PumpUntil(delegate { return !unread.Pane.IsBusy; }, 20000);
                string unreadStatus = unread.Pane.StatusText;
                ok &= Check(sb, "unreadable-at-press: a refusal over an uninstall the press could not read says only that it does not match, never when it was confirmed (round 5; " +
                    unread.Describe() + "; " + unreadStatus + ")",
                    unreadBegan && unreadDone && !Directory.Exists(Path.Combine(unread.ModulesRoot, "delta")) && AttemptFolders(unread) == 0 &&
                    DesktopAICompanion.Plugins.PendingModuleRemovals.RevisionOf("delta", unread.RemovalMarker) == unreadLine &&
                    unreadStatus == "Didn't apply Delta v1.0.0: an uninstall of it is waiting for the next start that does not match what the app " +
                        "checked when you pressed the button, so the app left it in place, and the uninstall still runs at the next start.");

                // ---- (3b) Update all: an uninstall confirmed after the run checked every module, before this one's transfer ----
                var early = new ModulesPaneProbe(root, "update-all-before-transfer");
                early.Offer("alpha", "Alpha", "1.0.0", "1.1.0");
                early.Offer("beta", "Beta", "1.0.0", "1.1.0");
                early.Held["alpha"] = new TaskCompletionSource<byte[]>();
                early.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.UpdateAll(early.Buttons()));
                bool earlyBegan = PumpUntil(delegate { return early.Downloads.Count == 1; }, 20000);
                // Another copy of the app confirms an uninstall of beta while alpha downloads: beta's transfer has not begun.
                DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval("beta", "beta", early.RemovalMarker);
                int downloadsAtConfirmation = early.Downloads.Count;
                early.Held["alpha"].SetResult(ModulesPaneProbe.Payload(early.Catalog.Modules[0]));
                bool earlyDone = PumpUntil(delegate { return !early.Pane.IsBusy; }, 20000);
                string earlyStatus = early.Pane.StatusText;
                ok &= Check(sb, "update-all-before-transfer: Update all's refusal over an uninstall confirmed before that module's transfer says only that it does not match (round 5; downloads at the confirmation " +
                    downloadsAtConfirmation + "; " + early.Describe() + "; " + earlyStatus.Replace(Environment.NewLine, " / ") + ")",
                    earlyBegan && earlyDone && downloadsAtConfirmation == 1 && early.Downloads.Count == 2 &&
                    DesktopAICompanion.Plugins.PendingModuleRemovals.IsMarked("beta", early.RemovalMarker) &&
                    early.MarkedAre("alpha") && AttemptFolders(early) == 0 &&
                    earlyStatus.Contains("✗ Left Beta as it is. An uninstall of it is waiting for the next start that does not match what the app " +
                        "checked when you pressed Update all, so the app left it in place, and the uninstall still runs at the next start.") &&
                    !earlyStatus.Contains("while it downloaded"));
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the hostmods round-5 probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                if (hold != null) hold.Dispose();
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: hostmods round-5 scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>
        /// Marathon-1201 lane w2-hostmods, round 6, the review's second point, at the pane. A failed row's Reinstall finds no
        /// install folder as its download finishes (a later uninstall removed and finished it, as in round 5's first case), and
        /// another copy of the app puts a module in that folder before the placement. The refusal is right, and the status line
        /// says what the app finds once it refuses, something in the folder, never that the folder is not there.
        /// </summary>
        private static bool ModulesPaneHostModsRound6(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("hostmods6");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                var refilled = new ModulesPaneProbe(root, "reinstall-folder-refilled");
                refilled.FailedToLoad("bar", "Bar", "2.0.0", "Could not load file or assembly.");
                refilled.Held["bar"] = new TaskCompletionSource<byte[]>();
                refilled.Build();
                ModulesPaneProbe.Press(ModulesPaneProbe.Find(refilled.Buttons(), "Reinstall v2.0.0"));
                bool began = PumpUntil(delegate { return refilled.Downloads.Count == 1; }, 20000);
                // Another copy of the app confirms an uninstall of bar, and a start removes it and finishes.
                DesktopAICompanion.Plugins.PendingModuleRemovals.MarkForRemoval("bar", "bar", refilled.RemovalMarker);
                IReadOnlyList<string> leftAtStart = DesktopAICompanion.Plugins.PendingModuleRemovals.ProcessPending(refilled.ModulesRoot,
                    refilled.RemovalMarker, Path.Combine(root, "reinstall-folder-refilled", "data"), refilled.StagingRoot, null);
                string barFolder = Path.Combine(refilled.ModulesRoot, "bar");
                bool removedFirst = leftAtStart.Count == 0 && !Directory.Exists(barFolder) && !File.Exists(refilled.RemovalMarker);
                // Then another copy of the app installs bar while this one unpacks: the module is in the folder before this
                // copy's placement looks.
                string siblingDll = Path.Combine(barFolder, "bar.dll");
                refilled.BeforePlacement = delegate (string folder)
                {
                    Directory.CreateDirectory(barFolder);
                    File.WriteAllText(siblingDll, "another copy's install");
                };
                refilled.Held["bar"].SetResult(ModulesPaneProbe.Payload(refilled.Catalog.Modules[0]));
                bool done = PumpUntil(delegate { return !refilled.Pane.IsBusy; }, 20000);
                string status = refilled.Pane.StatusText;
                string folderNow = Directory.Exists(barFolder)
                    ? string.Join(",", Array.ConvertAll(Directory.GetFileSystemEntries(barFolder), entry => Path.GetFileName(entry))) + " " +
                      (File.Exists(siblingDll) ? File.ReadAllText(siblingDll) : "no dll")
                    : "gone";
                ok &= Check(sb, "reinstall-folder-refilled: a reinstall refused over a folder another copy filled meanwhile says the folder has something in it, never that it is not there (round 6; removed first " +
                    removedFirst + ", folder " + folderNow + "; " + refilled.Describe() + "; " + status + ")",
                    began && done && removedFirst && folderNow == "bar.dll another copy's install" && AttemptFolders(refilled) == 0 &&
                    refilled.MarkedIds().Length == 0 && refilled.RestartQuestions() == 0 &&
                    status == "Didn't reinstall Bar: something was put in its install folder after the download finished, so the app " +
                        "left that as it is and put nothing over it." &&
                    status.IndexOf("not there", StringComparison.Ordinal) < 0 && status.IndexOf("no longer", StringComparison.Ordinal) < 0);
            }
            catch (Exception ex)
            {
                ok = false;
                sb.AppendLine("FAIL: the hostmods round-6 probe threw " + ex.GetType().Name + ": " + ex.Message);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: hostmods round-6 scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        /// <summary>How many attempt folders (N-audit-1201-F-C04) are left under a probe's staging root.</summary>
        private static int AttemptFolders(ModulesPaneProbe probe)
        {
            try
            {
                return Directory.Exists(probe.StagingRoot)
                    ? Directory.GetDirectories(probe.StagingRoot, "*" + DesktopAICompanion.Plugins.PendingModuleUpdates.AttemptSuffix).Length
                    : 0;
            }
            catch { return -1; }
        }

        // ==== marathon-1201 lane modfix-1207 ====

        /// <summary>
        /// N-modules-install-redraw-unguarded-01: InstallModuleAsync's finally drew the rows again with RenderAvailable(DiffNew())
        /// outside any catch, so a modules folder that passed Directory.Exists and then refused its listing faulted the async
        /// click handler, and the app exited through LastChance with code 70, after a reinstall had been published or an install
        /// placed. The real method, awaited (by reflection, so the Task's fault is observed and not posted to the dispatcher),
        /// through the pane seams with a populated catalog. List Folder is denied on the probe's modules folder through the
        /// pane's BeforeInstallRedrawListing seam (round 2), which runs after the finally's Reload has finished, its own two
        /// listings (the list, and Update all's offers in RefreshUpdateAllButton) included, and before DiffNew's: that last
        /// listing alone is refused. Round 1 denied it from inside Reload, where Update all's offers listing failed as well and
        /// was swallowed. A declined-restart Reinstall and a fresh Install whose payload holds a discoverable module DLL each
        /// complete without fault, keep what they published or placed, ask the restart question exactly once, and say the
        /// listing failed; the hook ran once, the folder was listable before it and refused after it. The denial throws
        /// UnauthorizedAccessException, so a guard narrowed to IOException fails both as well.
        /// </summary>
        private static bool ModulesPaneInstallRedrawGuarded(StringBuilder sb)
        {
            bool ok = true;
            string root = DesktopAICompanion.Plugins.SelfTestScratch.Create("modfix-redraw");
            SynchronizationContext previousContext = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                System.Reflection.MethodInfo install = typeof(DesktopAICompanion.Wpf.ModulesPaneControl).GetMethod("InstallModuleAsync",
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
                ok &= Check(sb, "modfix-redraw: WITNESS the pane's InstallModuleAsync is there to await",
                    install != null && install.ReturnType == typeof(Task));
                if (install != null)
                {
                    ok &= InstallRedrawCase(sb, root, install, true);
                    ok &= InstallRedrawCase(sb, root, install, false);
                }
            }
            catch (Exception ex) { ok = false; sb.AppendLine("EXC (modfix redraw): " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(previousContext);
                string releaseDetail;
                if (!DesktopAICompanion.Plugins.SelfTestScratch.TryRelease(root, out releaseDetail))
                    sb.AppendLine("NOTE: scratch left for the next sweep (" + releaseDetail + ")");
            }
            return ok;
        }

        private static bool InstallRedrawCase(StringBuilder sb, string root, System.Reflection.MethodInfo install, bool reinstall)
        {
            string id = reinstall ? "rfoo" : "ibar", name = reinstall ? "RFoo" : "IBar";
            var probe = new ModulesPaneProbe(root, reinstall ? "redraw-reinstall" : "redraw-install");
            if (reinstall) probe.FailedToLoad(id, name, "2.0.0", "Could not load file or assembly.");
            else probe.Available(id, name, "2.0.0");
            var folder = new DirectoryInfo(probe.ModulesRoot);
            System.Security.AccessControl.FileSystemAccessRule denyListing = null;
            int hooks = 0;
            bool listableBefore = false;
            probe.Answer = delegate (string caption, string text)
            {
                return false;   // the restart declined; no other question is asked on this path
            };
            probe.BeforeRedrawListing = delegate
            {
                hooks++;
                if (denyListing != null) return;
                try { Directory.GetDirectories(probe.ModulesRoot); listableBefore = true; }
                catch (UnauthorizedAccessException) { listableBefore = false; }
                using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                {
                    denyListing = new System.Security.AccessControl.FileSystemAccessRule(identity.User,
                        System.Security.AccessControl.FileSystemRights.ListDirectory, System.Security.AccessControl.InheritanceFlags.None,
                        System.Security.AccessControl.PropagationFlags.None, System.Security.AccessControl.AccessControlType.Deny);
                    var acl = folder.GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
                    acl.AddAccessRule(denyListing);
                    folder.SetAccessControl(acl);
                }
            };
            probe.Build();
            string fault = "not run";
            bool listingDenied = false;
            try
            {
                CatalogModule module = probe.Catalog.Modules.Find(m => m.Id == id);
                var task = (Task)install.Invoke(probe.Pane, new object[] { module, new System.Windows.Controls.Button(), null, reinstall });
                bool finished = PumpUntil(delegate { return task.IsCompleted; }, 20000);
                fault = !finished ? "still running" : task.IsFaulted ? "faulted " + task.Exception.GetBaseException().GetType().Name
                    : task.IsCanceled ? "cancelled" : "completed";
                try { Directory.GetDirectories(probe.ModulesRoot); }
                catch (UnauthorizedAccessException) { listingDenied = true; }
            }
            finally
            {
                if (denyListing != null)
                {
                    var restore = folder.GetAccessControl(System.Security.AccessControl.AccessControlSections.Access);
                    restore.RemoveAccessRuleSpecific(denyListing);
                    folder.SetAccessControl(restore);
                }
            }
            string status = probe.Pane.StatusText ?? "";
            bool kept = reinstall
                ? probe.MarkedAre(id) && probe.StagedHolds(id, name, "2.0.0")
                : File.Exists(Path.Combine(probe.ModulesRoot, id, name + ".dll"));
            string got = fault + ", hook runs " + hooks + ", listable before " + listableBefore + ", listing denied " + listingDenied + ", kept " + kept +
                ", restart questions " + probe.RestartQuestions() + ", status \"" + status + "\"";
            return Check(sb, (reinstall
                    ? "modfix-redraw: a declined-restart Reinstall whose last listing is refused completes, keeps its published payload and says the listing failed ("
                    : "modfix-redraw: a fresh Install whose last listing is refused completes, keeps the installed folder and says the listing failed (") + got + ")",
                fault == "completed" && hooks == 1 && listableBefore && listingDenied && kept && probe.RestartQuestions() == 1 &&
                status.Contains("Couldn't list the modules again: ") && !status.Contains("Couldn't list modules: "));
        }
    }
}
