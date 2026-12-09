"""Mutation test for the diagnostic-log guards.

A guard nobody has seen fail is a guess. Each case below breaks exactly one thing the new logging
module promises, runs the check that claims to cover it, and requires that check to FAIL naming the
right assertion. Anything that survives its mutation is not a guard and should not ship.

Two rules this harness exists to enforce, both learned the hard way in this repo:
  * The baseline is the WORKING TREE, captured in memory before anything is touched, and restored
    from that copy, byte for byte. Restoring with `git checkout --` destroys uncommitted work, and a
    previous run of this harness did exactly that -- every "FIRED" it printed was measured against a
    file whose code under test no longer existed.
  * Every mutation asserts its target text is PRESENT first. A pattern that silently matches nothing
    is a no-op, and a no-op mutation always looks like a passing test.

Usage:  %TOOLBOX_PYTHON% tests/mutate-diagnostics.py [--fast] [--only=<substring>]
        %TOOLBOX_PYTHON% tests/mutate-diagnostics.py --check-patterns
        --check-patterns counts every case's pattern against its file and stops: nothing is built,
        mutated or created (N-audit-1106-344; tests/Invoke-OfflineScriptChecks.ps1 runs it).
        --fast skips the cases that need a rebuild (source-invariant cases only).
        --only selects cases by name, case-insensitively; a selection that matches nothing is a
        refusal (exit 2), not "0/0 fired" (RA-353): with no case there is no baseline either, so a
        mistyped substring used to report success having measured nothing.
        Any other argument is a refusal too (exit 2, N-shimeji-tests-01): an unknown flag, the sibling
        harnesses' --shard included, used to be ignored and the whole mutating suite ran.

A clean run removes the entire run directory. A failed run prints that directory's path when it
contains marker output or child data. Its t subdirectory holds the full output of each non-FIRED
case under a separate name (R-060, R-065).
"""

import argparse
import io
import os
import re
import shutil
import subprocess
import mutation_process
from mutation_process import read_utf8_marker, unwrapped_lines, utf8_stdio
from mutation_journal import JournalError, RestoreJournal, journal_path, repaired_loaded_module
from mutation_artefacts import ArtefactWatch
import sys
import uuid

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "build", "DesktopAICompanionPortable", "bin", "Release", "x64",
                   "DesktopAICompanion.exe")
# The marker lives in a per-run TEMP that main() creates and hands to the exe through its environment
# (Path.GetTempPath() reads TMP, then TEMP). With the fixed name under the shared per-user %TEMP%, a gate
# in another checkout running --wpf-options-selftest could overwrite this harness's verdict between the
# exe's write and the read, or read a mutant's verdict as its own (F418). All three are set in main().
RUN_TEMP = None
WPF_RESULT = None
CHILD_ENV = None
# The on-disk restore record (tests/mutation_journal.py, N-audit-1106-345), also set in main(). None when score() is
# driven by a unit test, so a test never touches the record of a real run going on in the same tree.
JOURNAL = None

OPTIONS = "src/Portable/Wpf/OptionsShell.cs"
OPTIONSWINDOW = "src/Portable/Wpf/OptionsWindow.cs"
ABOUTWINDOW = "src/Portable/Wpf/AboutWindow.cs"
DIAG = "src/dotNet/DiagnosticLog.cs"
STARTUP = "src/dotNet/StartUp.cs"
SETTINGS = "src/Portable/AppSettingsStore.cs"
PROCICON = "src/dotNet/ProcessIcon.cs"
MODULESPANE = "src/Portable/Wpf/ModulesPaneControl.cs"
PENDING_REMOVALS = "src/dotNet/Plugins/PendingModuleRemovals.cs"
WPFTHEME = "src/Portable/Wpf/WpfTheme.cs"   # lane feature/settings-primitives
WPF_SELFTEST_CS = "src/dotNet/WpfOptionsSelfTest.cs"   # lane feature/host-options
COMPANIONSPANE = "src/Portable/Wpf/CompanionsPaneControl.cs"   # lane feature/host-options

# (name, file, find, replace, checker, expected fragment of the failing assertion)
CASES = [
    # --- source invariants: the gate reads the file, so no rebuild needed --------------------
    # 324d1e97 (setref-1207 R4) put the self-test sink between the log write and the window hand-off, so the
    # four-line body moves as one: the window call goes first and the write and the sink keep their order.
    ("AddDebugInfo logs after the window instead of before", STARTUP,
     "            DiagnosticLog.Write(DiagnosticLog.Infer(text), type.ToString(), null, text);\n"
     "            Action<DEBUG_TYPE, string> sink = DebugLineSinkForSelfTest;\n"
     "            if (sink != null) sink(type, text);\n"
     "            ShowInDebugWindow(type, text);",
     "            ShowInDebugWindow(type, text);\n"
     "            DiagnosticLog.Write(DiagnosticLog.Infer(text), type.ToString(), null, text);\n"
     "            Action<DEBUG_TYPE, string> sink = DebugLineSinkForSelfTest;\n"
     "            if (sink != null) sink(type, text);",
     "gate", "AddDebugInfo writes to the log first"),

    ("a guard clause returns before the log write", STARTUP,
     "            DiagnosticLog.Write(DiagnosticLog.Infer(text), type.ToString(), null, text);",
     "            if (text == null) return;\n"
     "            DiagnosticLog.Write(DiagnosticLog.Infer(text), type.ToString(), null, text);",
     "gate", "AddDebugInfo writes to the log first"),

    ("rotation keeps only the current run", SETTINGS,
     "DiagnosticLogKeep = 2,", "DiagnosticLogKeep = 1,",
     "gate", "keeps at least the previous run"),

    ("rotation truncates instead of shifting", DIAG,
     "File.Move(Current(i - 1), Current(i));", "File.Delete(Current(i - 1));",
     "gate", "keeps at least the previous run"),

    # This case was STALE and had been a no-op since 1.1.1: it looked for
    # '"tray icon set: success="', which is the weak line that hid BUG-001 and was replaced by
    # 'noThrow=' plus 'shellHasIt=' when the invariant was strengthened. The harness printed
    # "pattern matched 0 times", and nothing ran it for long enough to read that -- so a
    # mutation suite reported 19 cases while covering 18 of them. The mutation now drops the
    # SHELL's verdict from the line, which is the half the strengthened invariant exists for:
    # noThrow alone cannot tell a dropped NIM_ADD from a working one.
    ("the tray line stops carrying the shell's verdict", PROCICON,
     '" shellHasIt=" + (shellHasIt.HasValue ? shellHasIt.Value.ToString() : "unknown") +',
     '" shell=" + (shellHasIt.HasValue ? shellHasIt.Value.ToString() : "unknown") +',
     "gate", "SetIcon records the SHELL"),

    # SettingField.Min/Max are honoured as of 1.1.5, after an audit found them read by nothing.
    # Both directions: a clamp that never fires leaves the ABI members decorative again, and one
    # that fires on unparseable text invents a value the user never typed.
    # Re-anchored by the F-A18 rework (marathon-1201 lane modkit): the clamp now sits in an if over the range, after
    # the parse, so the mutant makes that condition never hold for a bounded field. Same intent, new bytes.
    ("the declared Int bounds stop being applied", OPTIONSWINDOW,
     "            if (f.Min != f.Max)",
     "            if (f.Min != f.Max && f.Min == f.Max)",
     "wpf", "a value above Max is clamped down"),

    ("unparseable text is clamped into the range instead of being left alone", OPTIONSWINDOW,
     "            if (!TryParseTypedInt(text, out value)) return text;",
     "            if (!TryParseTypedInt(text, out value)) value = f.Min;",
     "wpf", "left for the module's own fallback"),

    # --- behaviour: these need the binary rebuilt -------------------------------------------
    ("the pane reads the muted list as an ALLOW list", OPTIONS,
     "                if (string.Equals(t, name, StringComparison.OrdinalIgnoreCase)) return false;",
     "                if (string.Equals(t, name, StringComparison.OrdinalIgnoreCase)) return true;",
     "wpf", "a muted category reads as OFF"),

    ("the pane shows Animation ticked on a fresh install", OPTIONS,
     "            return c != DesktopAICompanion.LogCategory.Animation;",
     "            return true;",
     "wpf", "Animation defaults to OFF"),

    ("the pane ignores a muted module", OPTIONS,
     "                if (string.Equals(raw.Trim(), moduleId, StringComparison.OrdinalIgnoreCase)) return false;",
     "                if (string.Equals(raw.Trim(), moduleId, StringComparison.OrdinalIgnoreCase)) return true;",
     "wpf", "a muted module reads as OFF"),

    ("Animation is no longer muted by default", DIAG,
     "                if (!WasNamed(mutedCategories, LogCategory.Animation) &&\n"
     "                    !WasUnmuted(mutedCategories, LogCategory.Animation))\n"
     "                    _mutedCategories.Add(LogCategory.Animation);",
     "                { }",
     "wpf", "Animation is still muted by default"),

    ("Animation can never be opted back in", DIAG,
     "                if (!WasNamed(mutedCategories, LogCategory.Animation) &&\n"
     "                    !WasUnmuted(mutedCategories, LogCategory.Animation))\n"
     "                    _mutedCategories.Add(LogCategory.Animation);",
     "                _mutedCategories.Add(LogCategory.Animation);",
     "wpf", "Animation can be opted back IN"),

    ("the log ignores the per-module mute", DIAG,
     "                if (!string.IsNullOrEmpty(moduleId) && _mutedModules.Contains(moduleId)) return false;\n"
     "                return true;",
     "                return true;",
     "wpf", "a muted module's own lines stop being recorded"),

    # Write() must not carry its own copy of the filter. IsEnabled is the only thing the pane self-test can
    # reach, so a second, drifting copy inside Write would decide what actually gets recorded while every
    # assertion kept passing -- measured, not assumed: with the copy in place, deleting Write's per-module
    # check SURVIVED the whole suite. These two cases guard the delegation that replaced it.
    ("Write stops filtering at all", DIAG,
     "                if (!IsEnabled(category, moduleId)) return;\n",
     "",
     "gate", "keeps no second copy of the rules"),

    ("Write grows a private copy of the rules back", DIAG,
     "                if (!IsEnabled(category, moduleId)) return;",
     "                if (_mutedCategories.Contains(category)) return;",
     "gate", "keeps no second copy of the rules"),

    # The classifier. None of this was covered until a real log was read, so these cases exist to prove
    # the new assertions actually bite rather than restating the prefix table back to itself.
    ("the level column exactly equals the longest level name again", DIAG,
     'level ?? "info").PadRight(9)', 'level ?? "info").PadRight(7)',
     "gate", "level column is wider than the longest level name"),

    ("sound staging falls back to App", DIAG,
     '            new KeyValuePair<string, LogCategory>("adding sound", LogCategory.Audio),\n',
     "",
     "wpf", "sound staging is Audio, not App"),

    ("animation dead-ends fall back to App", DIAG,
     '            new KeyValuePair<string, LogCategory>("no next animation", LogCategory.Animation),\n',
     "",
     "wpf", "a dead-end in the animation graph is Animation"),

    ("child teardown falls back to App", DIAG,
     '            new KeyValuePair<string, LogCategory>("removing child", LogCategory.Animation),\n',
     "",
     "wpf", "with Animation muted, animation churn is genuinely not recorded"),

    ("companion spawn falls back to App", DIAG,
     '            new KeyValuePair<string, LogCategory>("new pet", LogCategory.Companions),\n',
     "",
     "wpf", "spawning a companion is Companions, not App"),

    # The near-miss, in the other direction: a load failure swept into the muted Animation bucket
    # disappears exactly when someone needs it.
    ("a companion with no animations gets muted along with the churn", DIAG,
     '            new KeyValuePair<string, LogCategory>("no animations for", LogCategory.Companions),',
     '            new KeyValuePair<string, LogCategory>("no animations for", LogCategory.Animation),',
     "wpf", "a companion that has no animations still reports itself"),

    ("the master switch does nothing", DIAG,
     "                if (!_enabled) return false;\n"
     "                if (_mutedCategories.Contains(category)) return false;",
     "                if (_mutedCategories.Contains(category)) return false;",
     "wpf", "the master switch turns everything off"),
    # ---- 2026-09-29 audit campaign: each lane adds its cases directly under its own anchor so parallel
    # branches do not touch the same lines. Comments inside the literal are fine for Python.
    # ---- lane fix/gates ----

    # F315: section 4 of --wpf-options-selftest used to call the test's OWN InvokeAsync delegate and compare
    # the result with the literal that delegate returns, so no PaneView code ran between the call and the
    # check. It now clicks the rendered button. These two put back the regressions that used to pass: a
    # Click handler that runs nothing, and an action row that is never rendered for an InvokeAsync-only action.
    # `await Task.FromResult` rather than a bare literal so the async lambda keeps an await (CS1998 is an error).
    ("the action button's Click handler stops invoking the action", OPTIONSWINDOW,
     "                        result = action.InvokeWithPendingAsync != null\n"
     "                            ? await action.InvokeWithPendingAsync(Collect()) ?? \"\"\n"
     "                            : action.InvokeAsync != null ? await action.InvokeAsync() ?? \"\" : \"\";",
     "                        result = await System.Threading.Tasks.Task.FromResult(\"\");",
     "wpf", "pane action invokes + returns a status"),

    # The PANE-level site (Build's action grouping), not the list-card one: section 4's "Probe action" is a
    # pane action. The first draft of this case mutated the list-card renderer and SURVIVED, which is how the
    # two sites were told apart.
    ("an InvokeAsync-only action gets no button", OPTIONSWINDOW,
     "                    if (!CanRenderAction(a)) continue;",
     "                    if (!CanRenderAction(a) || (a.InvokeWithPendingAsync == null && _catalogHost?.IsBoundCatalogAction(a) != true)) continue;",
     "wpf", "the pane renders a button for its action"),

    # ---- lane fix/host ----

    # F372: the pure fit stops clamping the height, so the 1366x768 probe gets 820 back.
    ("the settings window's fit stops clamping the height to the work area", OPTIONSWINDOW,
     "                height = Math.Min(height, workArea.Height - WorkAreaClearance);",
     "                height = preferred.Height;",
     "wpf", "fits a 1366x768 laptop"),

    # F375: the view-identity half of the guard is removed, so a ReloadPaneAfter finishing after a pane
    # switch rebuilds its pane over the one the user moved to. The _closed half stays, because a field that
    # is written and never read is a warning, and warnings are errors: the mutation has to compile.
    # Re-pointed 2026-09-30 by lane burn/host-shell: the guard keys on the build generation (RA-329,
    # RA-330), which a pane switch also advances, so dropping it still fires this case (and the same-pane
    # case below it). `gen` stays read by the NotifyDirty delegate, so the mutant compiles.
    ("a late ReloadPaneAfter rebuilds its pane over the one on screen again", OPTIONSWINDOW,
     "                if (_closed || gen != _buildGeneration) return false;\n",
     "                if (_closed) return false;\n",
     "wpf", "does not rebuild its pane over the one on screen"),

    # F375: the declined rebuild leaves its stash in the one slot for the next build to consume.
    # Re-pointed 2026-10-06 by lane feature/settings-primitives: the block also takes back the collapsible
    # cards' view state now; the mutant keeps that take, so it removes only the action stash's, as before.
    ("a declined rebuild leaves its stash behind", OPTIONSWINDOW,
     "                    if (!_requestReload())\n"
     "                    {\n"
     "                        TakeActionRebuild(_pane);\n"
     "                        TakeViewState(_pane);\n"
     "                        return;\n"
     "                    }",
     "                    if (!_requestReload()) { TakeViewState(_pane); return; }",
     "wpf", "leaves nothing stashed"),

    # F368: a redirect by title switches panes over unsaved edits again. Re-pointed 2026-09-30 by lane
    # burn/host-shell: the guard gained the busy-pane term (RA-328); deleting the whole line still fires
    # this case (and the busy case below it).
    ("a redirect by title discards unsaved edits again", OPTIONSWINDOW,
     "            if ((IsDirty || IsCurrentPaneBusy) && !discardEdits) return false;\n",
     "",
     "wpf", "REFUSED while the pane has unsaved edits"),

    # F376: the resolved file is compared against the UNRESOLVED root again, which refuses every file
    # under a root reached through a junction.
    ("reveal containment compares the resolved file against the unresolved root again", OPTIONSWINDOW,
     "            if (!IsUnder(real, realRoot)) { refusal = outside; return null; }",
     "            if (!IsUnder(real, dataRoot)) { refusal = outside; return null; }",
     "wpf", "reached through a junction still allows"),

    # F316: the owned-storage probe points its directories back at the live data root.
    ("the owned-storage probe writes into the live data root again", "src/dotNet/WpfOptionsSelfTest.cs",
     "                string alphaProbeRoot = Path.Combine(scratchDataRoot, \"modules\", \"alphaprobe\");",
     "                string alphaProbeRoot = DesktopAICompanion.Wpf.PaneView.RevealRootFor(\"alphaprobe\");",
     "wpf", "never under the live data root"),

    # F377: the nav ListBox gets WPF's horizontal Auto back.
    ("the nav list can grow a horizontal scrollbar again", OPTIONSWINDOW,
     "            ScrollViewer.SetHorizontalScrollBarVisibility(nav, ScrollBarVisibility.Disabled);\n",
     "",
     "wpf", "never grows a horizontal scrollbar"),

    # ---- lane burn/host-shell ----

    # RA-329, RA-330: the reload guard keys on PANE identity again, the F375 shape. A pane switch still
    # declines (the F375 case above covers that), but a stale continuation from a torn-down view of the SAME
    # pane rebuilds over the fresh view. Only the same-pane check can tell the two guards apart.
    ("burn/host-shell: the reload guard keys on pane identity instead of the build generation", OPTIONSWINDOW,
     "                if (_closed || gen != _buildGeneration) return false;\n",
     "                if (_closed || !ReferenceEquals(_current, pane)) return false;\n",
     "wpf", "does not rebuild over the fresh view"),

    # RA-328: the busy-pane term leaves the redirect guard, so a redirect lands over a download again.
    ("burn/host-shell: a redirect by title cancels a custom pane's download again", OPTIONSWINDOW,
     "            if ((IsDirty || IsCurrentPaneBusy) && !discardEdits) return false;\n",
     "            if (IsDirty && !discardEdits) return false;\n",
     "wpf", "REFUSED while the custom pane has a download in flight"),

    # RA-331: the Load-only cascade never overlays its stash (the condition can never hold), so the rebuilt
    # pane shows the stored value again and the edit snaps back.
    ("burn/host-shell: a ReloadOnChange rebuild on a Load-only pane drops the stash again", OPTIONSWINDOW,
     "                if (pending != null && pending.Count > 0)\n                {\n                    var overlaid",
     "                if (pending != null && pending.Count < 0)\n                {\n                    var overlaid",
     "wpf", "shows the value just picked, not the stored one"),

    # RA-332: a deferred card on a Save-less pane stages its ticks again, for a flush that never comes.
    ("burn/host-shell: a deferred card on a pane without Save stages its ticks again", OPTIONSWINDOW,
     "                        if (lc.DeferChanges && _pane != null && _pane.Save != null)\n",
     "                        if (lc.DeferChanges)\n",
     "wpf", "reaches SetChecked at once"),

    # RA-326, both halves. The pure conversion stops scaling, so a 125% panel is fitted in pixels read as
    # DIPs (a window 25% too tall for it); and the constructor goes back to the primary's work area, which
    # the re-pointed F372 source invariant refuses. The gate fragment sits in the label's first 80
    # characters on purpose: powershell.exe wraps a thrown message at the console width when its output is
    # captured, and the ladder then read only the line that ends in "failed." (the first draft of this case
    # read WRONG on exactly that wrap). Gate output is read as thrown since N-bd-w9-tests-harness-1-03
    # (unwrapped_lines), so the position no longer decides the verdict.
    ("burn/host-shell: the work area stops being converted to the monitor's DIPs", OPTIONSWINDOW,
     "            double scale = dpi > 0 ? 96.0 / dpi : 1.0;\n",
     "            double scale = 1.0;\n",
     "wpf", "fitted in that panel's DIPs"),
    ("burn/host-shell: the window is fitted to the primary work area again", OPTIONSWINDOW,
     "            Size fitted = InitialSize(PreferredSize, MinimumSize, StartupWorkArea());\n",
     "            Size fitted = InitialSize(PreferredSize, MinimumSize, SystemParameters.WorkArea);\n",
     "gate", "fitted to the monitor it opens on"),

    # RA-312: the About window renders any absolute URI live again, whatever the click would do with it.
    ("burn/host-shell: the About window renders a link the click would refuse", ABOUTWINDOW,
     "            if (!opens || !Uri.TryCreate(url, UriKind.Absolute, out uri))\n",
     "            if (!Uri.TryCreate(url, UriKind.Absolute, out uri))\n",
     "wpf", "renders as plain text, since the click would refuse it"),

    # ---- lane fix/settings ----

    # ---- lane feature/modules-update-all ----
    # The Modules pane's Update all and the update-path fixes the addendum added (no build this host cannot run
    # is offered; a staged update is shown as staged; an uninstall waiting for the start is not undone), each
    # guard broken alone. All rebuild the host: the pane, PendingModuleUpdates and PendingModuleRemovals compile
    # into it, and --wpf-options-selftest drives the pane over ModulesPaneSeams fakes.
    ("feature/modules-update-all: Update all leaves the footer's button row", MODULESPANE,
     "            footerButtons.Children.Add(_updateAllButton);\n"
     "            footer.Children.Add(footerButtons);\n",
     "            footer.Children.Add(footerButtons);\n"
     "            footer.Children.Add(_updateAllButton);\n",
     "wpf", "in the footer beside the Check button"),
    ("feature/modules-update-all: Update all shows for a single offer", MODULESPANE,
     "            if (taken.Count < 2)\n",
     "            if (taken.Count < 1)\n",
     "wpf", "WITNESS one offer shows no Update all"),
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the row's Update is also held while its own download runs
    # (N-audit-1201-F-C04), so the mutant drops only the Update all half of the condition.
    ("feature/modules-update-all: a row's Update is not held while Update all runs", MODULESPANE,
     "                    IsEnabled = !_updatingAll && !updateDownloading,   // Update all is staging this module, or another, right now\n",
     "                    IsEnabled = !updateDownloading,   // Update all is staging this module, or another, right now\n",
     "wpf", "while it runs, Update all, every row's Update and Uninstall"),
    ("feature/modules-update-all: Uninstall is not held while Update all runs", MODULESPANE,
     "Width = 80, VerticalAlignment = VerticalAlignment.Center, IsEnabled = !_updatingAll };",
     "Width = 80, VerticalAlignment = VerticalAlignment.Center };",
     "wpf", "while it runs, Update all, every row's Update and Uninstall"),
    ("feature/modules-update-all: Update all's own button is not held while it runs", MODULESPANE,
     "            _updateAllButton.IsEnabled = !_updatingAll;\n",
     "            _updateAllButton.IsEnabled = true;\n",
     "wpf", "while it runs, Update all, every row's Update and Uninstall"),
    ("feature/modules-update-all: the Check button is not held while Update all runs", MODULESPANE,
     "            _updatingAll = true;\n"
     "            _checkButton.IsEnabled = false;\n",
     "            _updatingAll = true;\n",
     "wpf", "while it runs, Update all, every row's Update and Uninstall"),
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the card is also held while its own download runs
    # (N-audit-1201-F-C04), so the mutant drops only the Update all half of the condition.
    ("feature/modules-update-all: an Install card is not held while Update all runs", MODULESPANE,
     "            install.IsEnabled = runnable && !_updatingAll && !_publishing.Contains(module.Id);",
     "            install.IsEnabled = runnable && !_publishing.Contains(module.Id);",
     "wpf", "while it runs, Update all, every row's Update and Uninstall"),
    ("feature/modules-update-all: a second press starts a second run", MODULESPANE,
     "            if (_updatingAll) return;   // a second press while the run is going\n",
     "",
     "wpf", "a second press while it runs starts nothing"),
    ("feature/modules-update-all: the progress line stops naming the module", MODULESPANE,
     "                            _status.Text = \"Downloading \" + module.Name + \" v\" + module.Version +\n"
     "                                           \" (\" + (n + 1) + \" of \" + toFetch.Count + \")…\";",
     "                            _status.Text = \"Downloading update \" + (n + 1) + \" of \" + toFetch.Count + \"…\";",
     "wpf", "the progress names each module as it is fetched"),
    # Re-pointed by lane 1201-pfhost (F-A35): Update all stages and marks the row's folder.
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the mark is the publication now (Publish, PublishStaged, round
    # 3); the mutant hands the payload to nobody and lets go of it, as dropping MarkForUpdate did.
    # Re-anchored by modfix-1207 (N-modules-updateall-partial-dead-01): the call assigns no result now, so the mutant drops it.
    ("feature/modules-update-all: Update all stops marking what it staged", MODULESPANE,
     "                                Publish(folder, stagedHere, null);\n",
     "",
     "wpf", "a press stages both through the row's path"),
    ("feature/modules-update-all: Update all asks to restart once per module", MODULESPANE,
     "                                staged.Add(folder);\n",
     "                                staged.Add(folder);\n"
     "                                RestartToApply(staged.Count);\n",
     "wpf", "asks to restart exactly ONCE"),
    ("feature/modules-update-all: the result stops naming a staged module", MODULESPANE,
     "                                lines[toFetch[n]] = \"✓ \" + module.Name + \" v\" + module.Version + \" is ready to apply.\";",
     "                                lines[toFetch[n]] = null;",
     "wpf", "the result names each module, then says once"),
    # Re-pointed at the 2026-11-28 backlog burn-down: cf3ec084 stops the run only when .NET was replaced under the
    # app; a break after the failure line would now be unreachable code, so the mutant makes that stop unconditional.
    ("feature/modules-update-all: one failed download stops the rest of the run", MODULESPANE,
     "                                if (replaced != null)\n",
     "                                if (replaced != null || ex != null)\n",
     "wpf", "a download that fails its check stages the others"),
    ("feature/modules-update-all: a run that staged nothing still asks to restart", MODULESPANE,
     "                    delegate { return staged.Count > 0; },",
     "                    delegate { return true; },",
     "wpf", "when nothing could be staged no restart is asked for"),
    ("feature/modules-update-all: the run takes an update that needs a newer app", MODULESPANE,
     "                    if (offer.NeedsNewerApp != null)\n"
     "                    {\n"
     "                        lines[i] = \"✗ Left \" + name + \" as it is. Needs a newer app: \"",
     "                    if (offer.NeedsNewerApp == \"never\")\n"
     "                    {\n"
     "                        lines[i] = \"✗ Left \" + name + \" as it is. Needs a newer app: \"",
     "wpf", "an update that needs a newer app is left out"),
    ("feature/modules-update-all: Update all counts an update that needs a newer app", MODULESPANE,
     "                    if (offer.Offerable && !offer.BeingRemoved)\n",
     "                    if (!offer.Staged && !offer.BeingRemoved)\n",
     "wpf", "an update that needs a newer app is left out"),
    ("feature/modules-update-all: a row offers an update that needs a newer app", MODULESPANE,
     "            else if (offer != null && offer.NeedsNewerApp != null)\n",
     "            else if (offer != null && offer.NeedsNewerApp == \"never\")\n",
     "wpf", "a row whose update needs a newer app offers no Update button"),
    ("feature/modules-update-all: the run takes a module set to be uninstalled", MODULESPANE,
     "                    if (offer.BeingRemoved)\n",
     "                    if (offer.BeingRemoved && offer.Module == null)\n",
     "wpf", "a module set to be uninstalled is left out"),
    ("feature/modules-update-all: Update all counts a module set to be uninstalled", MODULESPANE,
     "                    if (offer.Offerable && !offer.BeingRemoved)\n",
     "                    if (offer.Offerable)\n",
     "wpf", "a module set to be uninstalled is left out"),
    # Re-pointed at the 2026-11-28 backlog burn-down: 63f160d6 made the query read each marker entry's folder.
    ("feature/modules-update-all: the pending-uninstall query never finds the id", PENDING_REMOVALS,
     "                if (string.Equals(FolderOf(line), wanted, StringComparison.OrdinalIgnoreCase)) return true;\n",
     "                if (string.Equals(FolderOf(line), wanted, StringComparison.OrdinalIgnoreCase)) return false;\n",
     "wpf", "a module set to be uninstalled is left out"),
    ("feature/modules-update-all: a staged update is offered again", MODULESPANE,
     "            if (_seams.IsStaged(id)) return new UpdateOffer { Installed = info, Folder = id, Staged = true };",
     "            if (_seams.IsStaged(id) && info == null) return new UpdateOffer { Installed = info, Folder = id, Staged = true };",
     "wpf", "an update already staged shows as staged on its row"),
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the redraw moved to the finally, once the folder is free
    # (N-audit-1201-F-C04), and is asked for by this flag.
    ("feature/modules-update-all: the row is not redrawn after its own update stages", MODULESPANE,
     "                // Restart declined: the row now says the update is staged, rather than offering it again.\n"
     "                redraw = true;\n",
     "                // Restart declined: the row now says the update is staged, rather than offering it again.\n",
     "wpf", "once the row's own update is staged and the restart declined"),
    ("feature/modules-update-all: the Check button stays disabled after the run", MODULESPANE,
     "                    _checkButton.IsEnabled = true;\n"
     "                    // The buttons come back",
     "                    // The buttons come back",
     "wpf", "WITNESS once the run has finished every button left is enabled again"),
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the question takes the row's folder now.
    ("feature/modules-update-all: Update all asks no consent", MODULESPANE,
     "                    if (!ConfirmUpdatePermissions(offer.Module, offer.Folder, out added))\n",
     "                    added = ModulePermissions.None;\n"
     "                    if (added != ModulePermissions.None)\n",
     "wpf", "consent is asked per module whose update widens its permissions"),
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the declined line names what was asked through AskedFor now.
    ("feature/modules-update-all: a declined consent is fetched anyway", MODULESPANE,
     "                                   + AskedFor(offer.Module, added) + \".\";\n"
     "                        continue;\n"
     "                    }\n"
     "                    toFetch.Add(i);\n",
     "                                   + AskedFor(offer.Module, added) + \".\";\n"
     "                    }\n"
     "                    toFetch.Add(i);\n",
     "wpf", "consent is asked per module whose update widens its permissions"),
    ("feature/modules-update-all: Update all starts beside a row's own download", MODULESPANE,
     "            if (_downloadsInFlight > 0 || _checkInFlight)\n",
     "            if (_checkInFlight)\n",
     "wpf", "pressed while a row's own update is downloading, it starts nothing"),
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the row's save is the publication now (Publish, round 3); the
    # mutant hands the payload to nobody and lets go of it, as dropping MarkForUpdate did.
    ("feature/modules-update-all: the row's own Update stops marking its payload", MODULESPANE,
     "                        string partial = Publish(folder, stagedHere, reviewedRemoval);\n",
     "                        string partial = null;\n",
     "wpf", "WITNESS the row's own Update still stages its one module"),

    # OptionsWindow.cs (the addendum's host fix): carried action messages keyed by card and label, and the
    # stored baseline a ReloadPaneAfter rebuild measures unsaved edits against.
    ("feature/modules-update-all: a carried action message is keyed by its label alone again", OPTIONSWINDOW,
     "            return (scope ?? \"\") + \" :: \" + (label ?? \"\");\n",
     "            return label ?? \"\";\n",
     "wpf", "no action row shows the message of a same-label row"),
    ("feature/modules-update-all: the action's own message is not carried across its rebuild", OPTIONSWINDOW,
     "                    if (action.Label != null) messages[messageKey] = result;\n",
     "",
     "wpf", "WITNESS the row whose action ran shows its message after the rebuild"),
    ("feature/modules-update-all: a view rebuilt by an action takes its restored values as what Load said", OPTIONSWINDOW,
     "            _stored = stored;\n",
     "            _stored = afterAction != null ? values : stored;\n",
     "wpf", "a second ReloadPaneAfter action keeps the edit the first one put back"),
    ("feature/modules-update-all: the action's stash hands on what the view showed as its baseline", OPTIONSWINDOW,
     "                        Before = _stored,\n",
     "                        Before = _loaded,\n",
     "wpf", "a second ReloadPaneAfter action keeps the edit the first one put back"),
    # Re-pointed by lane feature/host-options: the line gained the fallback for a key Load did not answer.
    ("feature/modules-update-all: unsaved edits are measured against what the view showed", OPTIONSWINDOW,
     "                if (!_stored.TryGetValue(kv.Key, out wasLoaded) && !(unansweredToo && _shownAtBuild.TryGetValue(kv.Key, out wasLoaded))) continue;\n",
     "                if (!_loaded.TryGetValue(kv.Key, out wasLoaded) && !(unansweredToo && _shownAtBuild.TryGetValue(kv.Key, out wasLoaded))) continue;\n",
     "wpf", "a second ReloadPaneAfter action keeps the edit the first one put back"),
    ("feature/modules-update-all: the stored baseline is taken after the RA-331 overlay", OPTIONSWINDOW,
     "            if (stored == null) stored = new Dictionary<string, string>(StringComparer.Ordinal);\n",
     "            stored = values;\n",
     "wpf", "a ReloadPaneAfter action after a ReloadOnChange cascade keeps the cascade's edits"),

    # ---- lane feature/catalog-insight ----
    # What the Modules pane says about the catalog (BUG-014): the refused module entries by name and rule, and a
    # failed fetch in its own case's words. --wpf-options-selftest builds the pane over the Update all probe's
    # fakes and hands the failures in through ShowFetchFailure, so each guard is broken alone and the host rebuilt.
    # The problem panel the owner picked (mockup M2), each part broken alone.
    ("feature/catalog-insight: the Modules pane shows no panel for a refused module entry", MODULESPANE,
     "            ShowProblem(catalog == null ? null : CatalogText.ProblemForRefusals(\n"
     "                catalog.RefusedOf(CatalogRejection.Module), catalog.ReadAt, _occasion, InstalledVersion));\n",
     "            ShowProblem(null);\n",
     "wpf", "catalog: one refused module entry opens the amber panel"),
    ("feature/catalog-insight: the Modules panel lists every kind's refusals", MODULESPANE,
     "                catalog.RefusedOf(CatalogRejection.Module), catalog.ReadAt, _occasion, InstalledVersion));\n",
     "                catalog.Rejected, catalog.ReadAt, _occasion, InstalledVersion));\n",
     "wpf", "and no pack is named"),
    ("feature/catalog-insight: the Modules pane calls a refused catalog unreachable again", MODULESPANE,
     "            ShowProblem(CatalogText.ProblemForFailure(failure, now, _occasion));\n",
     "            ShowProblem(CatalogText.ProblemForFailure(new Exception(CatalogText.Reason(failure)), now, _occasion));\n",
     "wpf", "catalog: a catalog reached and refused opens the red panel"),
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the refused entry is looked up under the admitted catalog id.
    ("feature/catalog-insight: the skipped module's row says nothing about its missing update", MODULESPANE,
     "            CatalogRejection refusedEntry = offer == null && info != null ? RefusedEntry(CatalogIdOf(id, info)) : null;\n",
     "            CatalogRejection refusedEntry = null;\n",
     "wpf", "the skipped module's row says why its update is not offered"),
    ("feature/catalog-insight: Copy details copies the title alone", MODULESPANE,
     "                _seams.CopyText(_shownProblem.ForCopy());\n",
     "                _seams.CopyText(_shownProblem.Title);\n",
     "wpf", "Copy details copies the panel's own words"),
    ("feature/catalog-insight: Try again does not check again", MODULESPANE,
     "                CheckButton_Click(sender, e);\n",
     "                Reload();\n",
     "wpf", "Try again checks again"),
    ("feature/catalog-insight: a clean read leaves the panel up", MODULESPANE,
     "                _problemPanel.Child = null;\n"
     "                _problemPanel.Visibility = Visibility.Collapsed;\n"
     "                return;\n",
     "                return;\n",
     "wpf", "takes the panel and the row's line away"),
    ("feature/catalog-insight: the status line stops saying when it checked", MODULESPANE,
     "            _status.Text = \"Checked today at \" + (catalog != null ? catalog.ReadAt : DateTime.Now).ToString(\n",
     "            _status.Text = \"\" + (catalog != null ? catalog.ReadAt : DateTime.Now).ToString(\n",
     "wpf", "and the status line says when it checked"),
    # ---- lane feature/settings-primitives ----
    # The host 1.4.0 settings primitives. --wpf-options-selftest draws its probe panes under each theme's own
    # resources and reads the pixels, so P0's cases are graded on what a greyed row LOOKS like, which a check on
    # IsEnabled could not see. The XAML cases are single-quoted: the C# verbatim string doubles its quotes.

    # P0: the row EnabledWhen greys is no longer dimmed. Both themes' checks name it, so the fragment is the
    # phrase their two labels share. (Re-pointed by the P2 commit, which added the dim-once term to the line.)
    ("feature/settings-primitives: a row greyed by EnabledWhen is no longer dimmed", OPTIONSWINDOW,
     "                    DimGreyed(target, !live && (cardLive == null || cardLive()));\n",
     "",
     "wpf", "a greyed row of every control kind renders dimmer than its live twin"),
    # P0: each theme's own amount. Without the resource the dim reference resolves to nothing, full opacity.
    ("feature/settings-primitives: the dark theme names no disabled opacity", WPFTHEME,
     "            res[DisabledOpacityKey] = DarkDisabledOpacity;\n",
     "",
     "wpf", "P0: in the dark theme a greyed row"),
    ("feature/settings-primitives: the light theme names no disabled opacity", WPFTHEME,
     "            res[DisabledOpacityKey] = LightDisabledOpacity;\n",
     "",
     "wpf", "P0: in the light theme a greyed row"),
    # P0: the dark Button style keeps its colours but loses its template, which is exactly the shape before
    # host 1.4.0: an enabled button looks right, a disabled one is Aero2's pale box.
    ("feature/settings-primitives: the dark Button falls back to the stock template's pale disabled box", WPFTHEME,
     '    <Setter Property=""Template"">\n      <Setter.Value>\n        <ControlTemplate TargetType=""{x:Type Button}"">\n',
     '    <Setter Property=""Tag"">\n      <Setter.Value>\n        <ControlTemplate TargetType=""{x:Type Button}"">\n',
     "wpf", "a disabled button keeps the dark surface"),
    ("feature/settings-primitives: a disabled dark button keeps a full-contrast caption", WPFTHEME,
     '              <Setter TargetName=""cp"" Property=""TextElement.Foreground"" Value=""{StaticResource dpDisabledText}""/>\n',
     "",
     "wpf", "a disabled button's caption is dimmer"),
    # The FullWidth overhang: a spanning card is given the panel's width again. The masonry probe and the
    # rendered-card check both name it, through the phrase their labels share.
    ("feature/settings-primitives: a full-width card spans the panel instead of the columns", OPTIONSWINDOW,
     "            return Math.Min(panelWidth, cols * ColumnWidth);\n",
     "            return panelWidth;\n",
     "wpf", "not past the last column"),
    ("feature/settings-primitives: a full-width card is arranged across the panel again", OPTIONSWINDOW,
     "                    child.Arrange(new Rect(0, top, SpanWidth(cols, finalSize.Width), child.DesiredSize.Height));\n",
     "                    child.Arrange(new Rect(0, top, finalSize.Width, child.DesiredSize.Height));\n",
     "wpf", "not past the last column"),
    # ...and measured at the panel's width while arranged at the columns': a card whose wrapping text wants all
    # of the width it was measured with keeps the wider one and overhangs. Only the rendered-card check sees
    # this (the masonry probe's children have fixed sizes).
    ("feature/settings-primitives: a full-width card is measured at the panel's width", OPTIONSWINDOW,
     "                    child.Measure(new Size(SpanWidth(cols, fullWidth), double.PositiveInfinity));\n",
     "                    child.Measure(new Size(fullWidth, double.PositiveInfinity));\n",
     "wpf", "FullWidth: a full-width card lines up with the column grid"),
    # P2, SettingField.CardEnabledWhen. The card's gate is never read, so nothing greys.
    ("feature/settings-primitives: CardEnabledWhen is never read", OPTIONSWINDOW,
     "                string cardWhen = lead != null && !string.IsNullOrEmpty(lead.CardEnabledWhen) ? lead.CardEnabledWhen : null;\n",
     "                string cardWhen = null;\n",
     "wpf", "P2: every row and every button in a greyed card is disabled"),
    # ...or read from a later field as well as the first, which the "Later" card's second field must not do.
    ("feature/settings-primitives: CardEnabledWhen is honoured on the group's second field too", OPTIONSWINDOW,
     "                string cardWhen = lead != null && !string.IsNullOrEmpty(lead.CardEnabledWhen) ? lead.CardEnabledWhen : null;\n",
     "                string cardWhen = groupFields[g].Count > 1 && !string.IsNullOrEmpty(groupFields[g][1].CardEnabledWhen)\n"
     "                    ? groupFields[g][1].CardEnabledWhen\n"
     "                    : (lead != null && !string.IsNullOrEmpty(lead.CardEnabledWhen) ? lead.CardEnabledWhen : null);\n",
     "wpf", "P2: CardEnabledWhen on a field that is not the group's first is ignored"),
    # The body is not disabled: rows and buttons stay live, and so the button's refusal never triggers. Both
    # checks name "in a greyed card".
    ("feature/settings-primitives: a greyed card's body is not disabled", OPTIONSWINDOW,
     "                body.IsEnabled = live;\n",
     "",
     "wpf", "in a greyed card"),
    # The refusal: a raised click on a disabled button runs its action again.
    ("feature/settings-primitives: a disabled action button runs a raised click", OPTIONSWINDOW,
     "                if (!btn.IsEnabled) return;\n",
     "",
     "wpf", "P2: a button in a greyed card refuses a raised click"),
    # The look: the body is disabled but not dimmed.
    ("feature/settings-primitives: a greyed card's body is not dimmed", OPTIONSWINDOW,
     "                DimGreyed(body, !live);\n",
     "",
     "wpf", "P2: a greyed card's rows render dimmer than in the live card"),
    # Dim once: a row greyed by its own EnabledWhen inside a greyed card is dimmed again on top of the card.
    ("feature/settings-primitives: a row greyed inside a greyed card is dimmed twice", OPTIONSWINDOW,
     "                    DimGreyed(target, !live && (cardLive == null || cardLive()));\n",
     "                    DimGreyed(target, !live);\n",
     "wpf", "is dimmed once, like its siblings"),
    # The reason line: never shown, named by id rather than label, and a Bool's true/false leaking through.
    ("feature/settings-primitives: a greyed card shows no reason line", OPTIONSWINDOW,
     "                reasonBlock.Visibility = live ? Visibility.Collapsed : Visibility.Visible;\n",
     "                reasonBlock.Visibility = Visibility.Collapsed;\n",
     "wpf", "P2: a greyed card says why under its title"),
    ("feature/settings-primitives: the reason line names the field by its id", OPTIONSWINDOW,
     "            string label = other != null && !string.IsNullOrEmpty(other.Label) ? other.Label : otherId;\n",
     "            string label = otherId;\n",
     "wpf", "naming the field by its label and its value"),
    ("feature/settings-primitives: the reason line reads a Bool as true/false", OPTIONSWINDOW,
     "            if (other != null && other.Kind == SettingKind.Bool) value = ParseBool(value) ? \"on\" : \"off\";\n",
     "",
     "wpf", "P2: a card gated on a Bool reads on/off"),
    # P3, SettingField.Collapsible / StartCollapsed. Never read; read from the second field too; StartCollapsed
    # ignored (the fresh-open witness rests on it as well).
    ("feature/settings-primitives: Collapsible is never read", OPTIONSWINDOW,
     "                bool collapsible = lead != null && lead.Collapsible;\n",
     "                bool collapsible = false;\n",
     "wpf", "P3: Collapsible on a group's first field makes the card an expander"),
    ("feature/settings-primitives: Collapsible is honoured on the group's second field too", OPTIONSWINDOW,
     "                bool collapsible = lead != null && lead.Collapsible;\n",
     "                bool collapsible = (lead != null && lead.Collapsible) || (groupFields[g].Count > 1 && groupFields[g][1].Collapsible);\n",
     "wpf", "P3: Collapsible on a field that is not the group's first is ignored"),
    ("feature/settings-primitives: StartCollapsed is ignored, every collapsible card starts open", OPTIONSWINDOW,
     "            return !lead.StartCollapsed;\n",
     "            return true;\n",
     "wpf", "StartCollapsed s"),
    # The count beside the title counts a Header as a setting.
    ("feature/settings-primitives: a collapsible card's count includes its Header and Info rows", OPTIONSWINDOW,
     "                    if (f != null && f.Kind != SettingKind.Info && f.Kind != SettingKind.Header) settings++;\n",
     "                    if (f != null) settings++;\n",
     "wpf", "P3: a collapsible card's title counts what it holds"),
    # Carrying the open state across rebuilds. The rebuilt view ignores what it was handed (all three carries
    # fail, through the phrase their labels share), or the expander never records being opened.
    # (The lookup stays and its answer is dropped: deleting the line leaves `open` unused, CS0168, an error.)
    ("feature/settings-primitives: a rebuilt view ignores the card states it was handed", OPTIONSWINDOW,
     "            if (_carriedOpen != null && _carriedOpen.TryGetValue(key, out open)) return open;\n",
     "            if (_carriedOpen != null && _carriedOpen.TryGetValue(key, out open)) { }\n",
     "wpf", "stays open across"),
    ("feature/settings-primitives: opening a collapsible card is never recorded", OPTIONSWINDOW,
     "                expander.Expanded += delegate(object sender, RoutedEventArgs e) { if (ReferenceEquals(e.OriginalSource, expander)) _cardOpen[key] = true; };\n",
     "",
     "wpf", "stays open across"),
    # Each of the three rebuild paths forgets to hand the state on.
    ("feature/settings-primitives: a ReloadOnChange rebuild does not carry the card states", OPTIONSWINDOW,
     "            StashPendingRebuildValues(_pane, Collect());\n            StashViewState();\n",
     "            StashPendingRebuildValues(_pane, Collect());\n",
     "wpf", "P3: an opened card stays open across a ReloadOnChange rebuild"),
    ("feature/settings-primitives: a ReloadPaneAfter rebuild does not carry the card states", OPTIONSWINDOW,
     "                    // ...and which collapsible cards were open, so the card this button sits in stays open.\n"
     "                    StashViewState();\n",
     "",
     "wpf", "P3: an opened card stays open across a ReloadPaneAfter rebuild"),
    ("feature/settings-primitives: the refresh after Apply does not carry the card states", OPTIONSWINDOW,
     "                    _current.CarryViewStateIntoRebuild();\n",
     "",
     "wpf", "P3: an opened card stays open across the refresh after Apply"),
    # A declined rebuild leaves the states in the slot, for an unrelated later build to open its cards with.
    ("feature/settings-primitives: a declined ReloadOnChange rebuild leaves the card states stashed", OPTIONSWINDOW,
     "{ TakePendingRebuildValues(_pane); TakeViewState(_pane); return; }",
     "{ TakePendingRebuildValues(_pane); return; }",
     "wpf", "P3: a ReloadOnChange rebuild the window declines leaves no card state stashed"),
    ("feature/settings-primitives: a declined ReloadPaneAfter rebuild leaves the card states stashed", OPTIONSWINDOW,
     "                        TakeActionRebuild(_pane);\n                        TakeViewState(_pane);\n",
     "                        TakeActionRebuild(_pane);\n",
     "wpf", "P3: a ReloadPaneAfter rebuild the window declines leaves no card state stashed"),
    # The slot is never emptied by the build that takes it, so one view's open cards reach every later open.
    # Re-pointed 2026-10-07 by lane feature/pane-rebuild: the slot carries a ViewState (the open cards and the
    # scroll offset) instead of the bare dictionary, so the line that empties it names the new field.
    ("feature/settings-primitives: taking the card states does not empty the slot", OPTIONSWINDOW,
     "            _viewStatePane = null; _viewState = null;\n",
     "",
     "wpf", "P3: WITNESS a fresh open of the pane starts the card as its StartCollapsed says"),
    # P4, SettingKind.FilePath / FolderPath. The kinds fall through to the plain text box (the old-host degrade
    # path), so nothing shows a name. The case labels are renumbered rather than deleted, so the editor is
    # still called and the mutant compiles.
    ("feature/settings-primitives: the path kinds render as plain text boxes", OPTIONSWINDOW,
     "                case SettingKind.FilePath:\n                case SettingKind.FolderPath:\n",
     "                case (SettingKind)1000:\n                case (SettingKind)1001:\n",
     "wpf", "P4: a path field shows the file name in the box"),
    # What the box shows: the whole path instead of the name, no folder line, no tooltip.
    ("feature/settings-primitives: a path field's box shows the whole path", OPTIONSWINDOW,
     "                parts.Name.Text = name;\n",
     "                parts.Name.Text = value;\n",
     "wpf", "P4: a path field shows the file name in the box"),
    ("feature/settings-primitives: a path field's folder line is empty", OPTIONSWINDOW,
     "                parts.Folder.Text = dir;\n",
     "                parts.Folder.Text = \"\";\n",
     "wpf", "P4: a path field shows the file name in the box"),
    ("feature/settings-primitives: a path field has no tooltip naming the whole path", OPTIONSWINDOW,
     "                parts.Box.ToolTip = value;\n",
     "",
     "wpf", "P4: a path field shows the file name in the box"),
    # A root (a drive, a share) has no leaf, and splitting it anyway names it "" with the root as its folder.
    # (A first version guarded roots with an explicit GetPathRoot comparison; this harness showed that guard
    # could not change an outcome, since GetFileName already answers "" for a root, and it was removed.)
    ("feature/settings-primitives: a root path is split like any other", OPTIONSWINDOW,
     "                if (string.IsNullOrEmpty(leaf)) return;\n",
     "",
     "wpf", "a root, a drive or a share, names itself"),
    # Blank: no EmptyHint, or not muted.
    ("feature/settings-primitives: a blank path field does not show its EmptyHint", OPTIONSWINDOW,
     "                    parts.Name.Text = f.EmptyHint ?? \"\";\n",
     "                    parts.Name.Text = \"\";\n",
     "wpf", "P4: a blank path field shows its EmptyHint"),
    ("feature/settings-primitives: a blank path field's EmptyHint is not muted", OPTIONSWINDOW,
     "                    parts.Name.Foreground = MutedBrush;\n",
     "",
     "wpf", "P4: a blank path field shows its EmptyHint"),
    # Browse: the choice is dropped, is not an edit, or a cancel blanks the field.
    ("feature/settings-primitives: Browse drops the path it was handed", OPTIONSWINDOW,
     "                value = picked;\n",
     "",
     "wpf", "P4: Browse puts the choice in the field as an unsaved edit"),
    ("feature/settings-primitives: Browse does not mark the pane dirty", OPTIONSWINDOW,
     "                FieldChanged(f);\n            };\n            parts.Clear.Click += delegate\n",
     "            };\n            parts.Clear.Click += delegate\n",
     "wpf", "P4: Browse puts the choice in the field as an unsaved edit"),
    ("feature/settings-primitives: a cancelled Browse blanks the field", OPTIONSWINDOW,
     "                if (string.IsNullOrEmpty(picked) || string.Equals(picked, value, StringComparison.Ordinal)) return;   // cancelled, or no change\n",
     "                if (picked == null) picked = \"\";\n"
     "                if (string.Equals(picked, value, StringComparison.Ordinal)) return;\n",
     "wpf", "P4: a cancelled Browse changes nothing"),
    # Clear does not clear; a greyed row's Browse opens the dialog anyway.
    ("feature/settings-primitives: clear leaves the path in the field", OPTIONSWINDOW,
     "                value = \"\";\n                show();\n",
     "                show();\n",
     "wpf", "P4: clear empties the field"),
    ("feature/settings-primitives: a greyed path row's Browse opens the dialog", OPTIONSWINDOW,
     "                if (!parts.Browse.IsEnabled) return;\n",
     "",
     "wpf", "P4: a greyed path row's Browse refuses"),
    # The dialog filter keeps a leading dot, so ".bin" becomes "*..bin".
    ("feature/settings-primitives: the Browse filter keeps a dotted extension's dot", OPTIONSWINDOW,
     "                    string bare = (ext ?? \"\").Trim().TrimStart('.', '*');\n",
     "                    string bare = (ext ?? \"\").Trim();\n",
     "wpf", "P4: the Browse dialog filters on FileExtensions"),
    # P5, ListCard.MasterToggle. Never read (the condition can no longer hold for the probe's cards).
    ("feature/settings-primitives: MasterToggle is never read", OPTIONSWINDOW,
     "                if (!string.IsNullOrEmpty(lc.MasterToggle))\n",
     "                if (!string.IsNullOrEmpty(lc.MasterToggle) && lc.Title == \"never\")\n",
     "wpf", "P5: MasterToggle adds an All row"),
    # Its click moves no item, so nothing runs and nothing is staged.
    ("feature/settings-primitives: the All row's click moves no item", OPTIONSWINDOW,
     "                    if ((r.Value.IsChecked == true) != target) r.Value.IsChecked = target;\n",
     "                    { }\n",
     "wpf", "P5: ticking All runs SetChecked once per item that changed"),
    # Two-state instead of three, and no count.
    ("feature/settings-primitives: the All row is two-state", OPTIONSWINDOW,
     "                master.IsChecked = on == 0 ? (bool?)false : (on == rows.Count ? (bool?)true : null);\n",
     "                master.IsChecked = on == rows.Count;\n",
     "wpf", "P5: MasterToggle adds an All row that reads the items, tri-state"),
    ("feature/settings-primitives: the All row shows no count", OPTIONSWINDOW,
     "                count.Text = on + \" of \" + rows.Count;\n",
     "",
     "wpf", "P5: MasterToggle adds an All row"),
    # The All row and the headers are refreshed by a single tick no longer, or not after a group's click.
    ("feature/settings-primitives: a single tick refreshes neither the All row nor the headers", OPTIONSWINDOW,
     "                    r.Value.Checked += delegate { if (!_syncingGroup) refreshAll(); };\n",
     "",
     "wpf", "P5: a single tick updates the All row"),
    ("feature/settings-primitives: a group header's click refreshes only its own group", OPTIONSWINDOW,
     "                            _syncingGroup = false;\n                            refreshAll();\n                        };\n",
     "                            _syncingGroup = false;\n                            refreshGroupCheck();\n                        };\n",
     "wpf", "P5: a group header's click updates the All row too"),
    # P6, list counts and the muted detail column. The header's count is never written.
    ("feature/settings-primitives: a group header shows no ticked-of-total count", OPTIONSWINDOW,
     "                            groupCount.Text = on + \" of \" + groupBoxes.Count;\n",
     "",
     "wpf", "P6: a group header counts ticked of total"),
    # The detail column is never built (the item is a bare box again, detail lost), or it is not muted.
    # Re-pointed at the step 11 master merge: master's list-card change (host-a11y B3) reads the trimmed detail into
    # detailText first, so hasDetail is now decided from it; same intent.
    ("feature/settings-primitives: an item's Detail gets no column", OPTIONSWINDOW,
     "                    bool hasDetail = detailText.Length > 0;\n",
     "                    bool hasDetail = false;\n",
     "wpf", "P6: an item's Detail renders as a muted column"),
    ("feature/settings-primitives: an item's Detail column is not muted", OPTIONSWINDOW,
     "                            Foreground = MutedBrush,\n                            Margin = new Thickness(8, 0, 4, 0),\n",
     "                            Margin = new Thickness(8, 0, 4, 0),\n",
     "wpf", "P6: an item's Detail renders as a muted column"),
    # The filter hides the box and leaves its row, detail and all, on screen.
    ("feature/settings-primitives: the filter hides the box but not its row", OPTIONSWINDOW,
     "                            shownAs[r.Value].Visibility = MatchesFilter(r.Key, q) ? Visibility.Visible : Visibility.Collapsed;\n",
     "                            r.Value.Visibility = MatchesFilter(r.Key, q) ? Visibility.Visible : Visibility.Collapsed;\n",
     "wpf", "P6: the filter hides an item's whole row"),
    # P7, the coloured EmptyHint: never boxed (the early return always taken; written as a condition the
    # compiler cannot fold, or the code after it is unreachable, CS0162), or boxed but left grey.
    ("feature/settings-primitives: a marked EmptyHint is never boxed", OPTIONSWINDOW,
     "            if (!pass && !fail) return text;\n",
     "            if (pass || fail || !pass) return text;\n",
     "wpf", "P7: an EmptyHint starting with"),
    ("feature/settings-primitives: a marked EmptyHint is boxed but stays grey", OPTIONSWINDOW,
     "            text.Foreground = pass ? Brushes.LimeGreen : Brushes.Salmon;\n",
     "",
     "wpf", "P7: an EmptyHint starting with"),
    # The inert default. Every card gets the body panel whether or not it names a card-level primitive, so a
    # shipped module's tree changes; or a row whose EnabledWhen is met is dimmed anyway.
    ("feature/settings-primitives: every card is dressed, primitives or not", OPTIONSWINDOW,
     "                bool dressed = cardWhen != null || collapsible;\n",
     "                bool dressed = true;\n",
     "wpf", "inert: a pane naming no host 1.4.0 member builds none of its chrome"),
    ("feature/settings-primitives: a row whose EnabledWhen is met is dimmed anyway", OPTIONSWINDOW,
     "                    DimGreyed(target, !live && (cardLive == null || cardLive()));\n",
     "                    DimGreyed(target, cardLive == null || cardLive());\n",
     "wpf", "inert: ...and leaves the opacity of every row it does not grey untouched"),
    # ---- lane feature/pane-rebuild ----
    # A pane rebuild keeps the user's place (host 1.5.0). --wpf-options-selftest drives a REAL settings window, never
    # shown and laid out by hand, through each rebuild: N-rem-cloud-01 (the scroll offset), N-cli-token-04 (a typed
    # secret), and the unsaved-edit signal the window used to decline after a rebuild. All rebuild the host.
    #
    # The offset is never stashed: StashViewState reads 0 (the field stays read, or CS0414 breaks the build), so a
    # pane with no collapsible card hands nothing on, and all three rebuilds go back to the top.
    ("feature/pane-rebuild: the pane's scroll offset is never stashed", OPTIONSWINDOW,
     "            double offset = _scroller != null ? _scroller.VerticalOffset : 0;\n",
     "            double offset = _scroller != null ? 0 : 0;\n",
     "wpf", "keeps the pane's scroll offset"),
    # The stash goes back to the card states' old condition, so a pane with no collapsible card stashes nothing.
    ("feature/pane-rebuild: a pane with no collapsible card hands nothing on", OPTIONSWINDOW,
     "            if (_cardOpen.Count == 0 && offset <= 0) return;\n",
     "            if (_cardOpen.Count == 0) return;\n",
     "wpf", "keeps the pane's scroll offset"),
    # The rebuilt view never asks for the place it was handed.
    ("feature/pane-rebuild: a rebuilt view never asks for the place it was handed", OPTIONSWINDOW,
     "            if (carried != null && carried.VerticalOffset > 0) _scroller.ScrollToVerticalOffset(carried.VerticalOffset);\n",
     "",
     "wpf", "keeps the pane's scroll offset"),
    # The site comment's claim: a request clamped by hand before the pane has laid out clamps against a scrollable
    # height of 0 and restores to the top.
    ("feature/pane-rebuild: the restore is clamped by hand before the pane has laid out", OPTIONSWINDOW,
     "_scroller.ScrollToVerticalOffset(carried.VerticalOffset);\n",
     "_scroller.ScrollToVerticalOffset(Math.Min(carried.VerticalOffset, _scroller.ScrollableHeight));\n",
     "wpf", "keeps the pane's scroll offset"),
    # N-cli-token-04: the typed secret the rebuild carried is not put back in its box (`typed` stays read).
    ("feature/pane-rebuild: a typed secret is not put back in its box", OPTIONSWINDOW,
     "                    if (typed != null) pw.Password = typed;\n",
     "                    if (typed != null) pw.Password = \"\";\n",
     "wpf", "a secret typed and not applied is back in its box after a ReloadPaneAfter rebuild"),
    # The box is filled from Load's own answer too: the comparison with the stored baseline goes, so the saved
    # token's hint "set" lands in its box.
    ("feature/pane-rebuild: a secret's box is filled from Load's own answer", OPTIONSWINDOW,
     "            if (_stored.TryGetValue(id, out said) && string.Equals(shown, said ?? \"\", StringComparison.Ordinal)) return null;\n",
     "            if (_stored.TryGetValue(id, out said) && said == \"never\") return null;\n",
     "wpf", "a secret nobody typed is still an empty box"),
    # The saved-value hint reads the value on screen again, so a refilled secret claims a save that never was.
    ("feature/pane-rebuild: the saved-value hint reads the value on screen", OPTIONSWINDOW,
     "                    bool alreadySet = _stored.TryGetValue(f.Id, out said) && !string.IsNullOrEmpty(said);\n",
     "                    bool alreadySet = !string.IsNullOrEmpty(cur) || (_stored.TryGetValue(f.Id, out said) && !string.IsNullOrEmpty(said));\n",
     "wpf", "without the saved-value hint, since nothing is saved for it yet"),
    # The window declines the re-raise of the view whose own rebuild it ran (the defect before this lane), so Apply
    # goes grey after every rebuild that carried an edit.
    ("feature/pane-rebuild: the window declines the re-raise of the view whose rebuild it ran", OPTIONSWINDOW,
     "                _rebuiltFrom = gen;\n",
     "",
     "wpf", "Apply stays lit after a ReloadOnChange cascade"),
    # The window never forgets which view's rebuild it ran, so a view left behind by a nav switch sets Apply on the
    # pane the user moved to. A schema view asks its own released pane, which answers "no edits", so what the window
    # shows is that pane's Apply GREYED over an unsaved edit: the "lights" witness survived the full tier at e20decd
    # and the expected label is the check added for it (N-fulltier-1107-01).
    ("feature/pane-rebuild: a view left behind by a nav switch can light Apply", OPTIONSWINDOW,
     "            _rebuiltFrom = 0;\n",
     "",
     "wpf", "a view left behind by a nav switch cannot grey the Apply of the pane the user moved to"),
    # The two re-raises the window now honours, each removed: neither had a case, and the window-level checks are
    # the first that can see them.
    ("feature/pane-rebuild: a ReloadPaneAfter action does not re-raise the edits it carried", OPTIONSWINDOW,
     "                    if (hadUnsavedEdits) Dirty();\n",
     "",
     "wpf", "Apply stays lit after a ReloadPaneAfter rebuild that carried an unsaved edit"),
    ("feature/pane-rebuild: a ReloadOnChange cascade does not re-raise the edit that started it", OPTIONSWINDOW,
     "            if (!_requestReload()) { TakePendingRebuildValues(_pane); TakeViewState(_pane); return; }\n            Dirty();\n",
     "            if (!_requestReload()) { TakePendingRebuildValues(_pane); TakeViewState(_pane); return; }\n",
     "wpf", "Apply stays lit after a ReloadOnChange cascade"),

    # ---- lane feature/host-options ----
    # The options window's backlog: the LoadPending stored baseline (N-modules-update-all-02, N-pane-rebuild-02), the
    # Secret baselines (N-pane-rebuild-01), Apply asked of the view on screen (N-cli-model-effort-06), the label gap and
    # the chosen option's tooltip (-10), model ids kept whole in Info rows (-08), the Browse dialog's title
    # (N-layout-remembrance-01), the blank-render note (N-codex-project-docs-02) and the automation names
    # (N-settings-accessibility-01). Every case rebuilds the host and runs --wpf-options-selftest.
    ("feature/host-options: a LoadPending cascade takes its stored baseline from the pending answer again", OPTIONSWINDOW,
     "                    stored = ask(new Dictionary<string, string>(StringComparer.Ordinal));\n"
     "                    values = ask(pending);\n",
     "                    values = ask(pending);\n"
     "                    stored = values;\n",
     "wpf", "Apply stays lit after a LoadPending pane's cascade"),
    # The order the site comment insists on: asked second, the stored read leaves the module's schema at the stored pet.
    ("feature/host-options: the stored read runs after the pending one", OPTIONSWINDOW,
     "                    stored = ask(new Dictionary<string, string>(StringComparer.Ordinal));\n"
     "                    values = ask(pending);\n",
     "                    values = ask(pending);\n"
     "                    stored = ask(new Dictionary<string, string>(StringComparer.Ordinal));\n",
     "wpf", "so a later field is rebuilt from a choice that is not saved yet"),
    ("feature/host-options: an action rebuild on a LoadPending pane does not hand the module its carried edits", OPTIONSWINDOW,
     "                    values = carry.Count > 0 ? ask(carry) : stored;\n",
     "                    values = stored;\n",
     "wpf", "keeps the cascade's edits and Apply lit"),
    ("feature/host-options: an action rebuild hands the module everything on screen, the action's own write included", OPTIONSWINDOW,
     "                    Dictionary<string, string> carry = EditsToCarry(stored, afterAction.Before, afterAction.OnScreen);\n",
     "                    Dictionary<string, string> carry = new Dictionary<string, string>(afterAction.OnScreen, StringComparer.Ordinal);\n",
     "wpf", "an action's own write wins over the edit it replaced"),
    ("feature/host-options: a LoadPending cascade does not put the typed secret back over the module's hint", OPTIONSWINDOW,
     "                    askedPending = pending;\n",
     "",
     "wpf", "back in its box after a LoadPending pane's ReloadOnChange cascade"),
    ("feature/host-options: a secret Load leaves out gets no baseline", OPTIONSWINDOW,
     "                else if (!result.ContainsKey(f.Id))\n"
     "                    result[f.Id] = \"\";\n",
     "",
     "wpf", "a secret typed on a pane whose Load omits its key is back in its box"),
    ("feature/host-options: the window lights Apply on every edit without asking the view", OPTIONSWINDOW,
     "SetDirty(pane.HasEditsToApply); };",
     "SetDirty(true); };",
     "wpf", "a radio flipped away and back greys Apply again"),
    ("feature/host-options: a staged tick is not counted as something to apply", OPTIONSWINDOW,
     "            return _pendingChecks.Count > 0 || HasUnsavedEdits(true);\n",
     "            return HasUnsavedEdits(true);\n",
     "wpf", "a staged tick on a deferred list card keeps Apply lit"),
    ("feature/host-options: a Bool is compared as text", OPTIONSWINDOW,
     "                return ParseBool(onScreen) == ParseBool(baseline);\n",
     "                return string.Equals(onScreen ?? \"\", baseline ?? \"\", StringComparison.Ordinal);\n",
     "wpf", "a Bool the module answers as \"True\" ticked away and back greys Apply again"),
    ("feature/host-options: a key Load left out is not measured against what its editor first showed", OPTIONSWINDOW,
     "|| HasUnsavedEdits(true);",
     "|| HasUnsavedEdits(false);",
     "wpf", "an edit to a field whose key Load left out lights Apply"),
    ("feature/host-options: a secret is compared with its presence hint", OPTIONSWINDOW,
     "                if (_secretIds.Contains(kv.Key)) { if (!string.IsNullOrEmpty(kv.Value)) return true; continue; }\n",
     "",
     "wpf", "a secret typed to the same text as its saved-value hint still lights Apply"),
    ("feature/host-options: the label column has no gap on its right", OPTIONSWINDOW,
     "Margin = new Thickness(0, 0, LabelGap, 0), ",
     "",
     "wpf", "a label that fills its column keeps a gap before its editor"),
    ("feature/host-options: an Enum dropdown's tooltip does not follow a new choice", OPTIONSWINDOW,
     "                    combo.SelectionChanged += delegate { showChoice(); FieldChanged(f); };\n",
     "                    combo.SelectionChanged += delegate { FieldChanged(f); };\n",
     "wpf", "an Enum dropdown's tooltip is its chosen option in full"),
    ("feature/host-options: an Enum dropdown starts with no tooltip", OPTIONSWINDOW,
     "                    showChoice();\n                    _readers[f.Id] = () => combo.SelectedItem as string ?? \"\";\n",
     "                    _readers[f.Id] = () => combo.SelectedItem as string ?? \"\";\n",
     "wpf", "an Enum dropdown's tooltip is its chosen option in full"),
    ("feature/host-options: an Info row draws its text unchanged", OPTIONSWINDOW,
     "            string shown = InfoDisplayText(text);\n",
     "            string shown = text;\n",
     "wpf", "an Info row keeps a model id whole at that width"),
    ("feature/host-options: an Info row is named from its display text", OPTIONSWINDOW,
     "InfoAutomationName(label != null ? label.Text : null, text));",
     "InfoAutomationName(label != null ? label.Text : null, shown));",
     "wpf", "an Info row's automation name is the module's own text"),
    ("feature/host-options: the Browse dialog is titled with the whole label again", OPTIONSWINDOW,
     "            string title = PathDialogTitle(f);\n",
     "            string title = string.IsNullOrEmpty(f.Label) ? PathDialogTitle(f) : f.Label;\n",
     "wpf", "a path field's Browse dialog is titled Choose and the label cut at its first parenthesis"),
    ("feature/host-options: a path field's name is not cut at its parenthesis", OPTIONSWINDOW,
     "            if (cut >= 0) label = label.Substring(0, cut);\n",
     "",
     "wpf", "a path field's Browse dialog is titled Choose and the label cut at its first parenthesis"),
    ("feature/host-options: a blank render is never recognised", WPF_SELFTEST_CS,
     "                Blank = !sawBackground;\n",
     "                Blank = sawBackground && !sawBackground;\n",
     "wpf", "a render that never drew reads as blank"),
    ("feature/host-options: every render is read as blank", WPF_SELFTEST_CS,
     "                Blank = !sawBackground;\n",
     "                Blank = sawBackground || !sawBackground;\n",
     "wpf", "WITNESS a normal render is not read as blank"),
    ("feature/host-options: a failing pixel check does not name a blank render", WPF_SELFTEST_CS,
     "                if (render != null && render.Blank) return name + \" \" + BlankRenderNote;\n",
     "                if (render != null && render.Blank) return name;\n",
     "wpf", "a render that never drew reads as blank"),
    ("feature/host-options: an editor is given no name and no label", OPTIONSWINDOW,
     "            if (editor == null) return;\n",
     "            if (editor != null) return;\n",
     "wpf", "every interactive control has an automation name"),
    # With a LabeledBy and no name of its own a control is named after the label, so only the radios can tell.
    ("feature/host-options: an editor is labelled but not named", OPTIONSWINDOW,
     "            System.Windows.Automation.AutomationProperties.SetName(editor, name ?? \"\");\n",
     "",
     "wpf", "each radio option is named by its own text"),
    ("feature/host-options: a card is a plain Border again", OPTIONSWINDOW,
     "            var card = new SettingsCard\n",
     "            var card = new Border\n",
     "wpf", "every card is a Group named after its title"),
    ("feature/host-options: a collapsible card's expander is not named", OPTIONSWINDOW,
     "                LabelForAutomation(expander, title, !string.IsNullOrEmpty(group) ? group : (_pane != null ? (_pane.Title ?? \"\") : \"\"), count);\n",
     "",
     "wpf", "every interactive control has an automation name"),
    ("feature/host-options: a list group's expander is not named", OPTIONSWINDOW,
     "                        LabelForAutomation(expander, null, g);\n",
     "",
     "wpf", "every interactive control has an automation name"),
    ("feature/host-options: a list group's whole-group box is not named", OPTIONSWINDOW,
     "                        LabelForAutomation(groupCheck, null, \"All in \" + g, \"Turn this whole group on or off\");\n",
     "",
     "wpf", "every interactive control has an automation name"),
    ("feature/host-options: a list card's filter box is not named", OPTIONSWINDOW,
     "                    LabelForAutomation(filterBox, null, string.IsNullOrEmpty(lc.Title) ? \"Filter\" : \"Filter \" + lc.Title);\n",
     "",
     "wpf", "every interactive control has an automation name"),
    ("feature/host-options: the Companions size slider is not named", COMPANIONSPANE,
     "            System.Windows.Automation.AutomationProperties.SetName(slider, \"Size of \" + displayName);\n",
     "",
     "wpf", "every interactive control has an automation name"),
    ("feature/host-options: an Info row is named by its display text alone", OPTIONSWINDOW,
     "            System.Windows.Automation.AutomationProperties.SetName(info, InfoAutomationName(label != null ? label.Text : null, text));\n",
     "",
     "wpf", "an Info row is named by its label and its value"),
    ("feature/host-options: a path field's buttons are named by their glyphs", OPTIONSWINDOW,
     "            string fieldName = PathFieldName(f);\n"
     "            LabelForAutomation(parts.Browse, label, PathDialogTitle(f), parts.Browse.ToolTip as string);\n"
     "            LabelForAutomation(parts.Clear, label, fieldName.Length > 0 ? \"Clear \" + fieldName : \"Clear\");\n",
     "",
     "wpf", "a path field's buttons are named for what they do"),
    ("feature/host-options: an unlabelled path field's clear button is named with a dangling space", OPTIONSWINDOW,
     "fieldName.Length > 0 ? \"Clear \" + fieldName : \"Clear\");",
     "\"Clear \" + fieldName);",
     "wpf", "a path field with no label has buttons named Choose a file and Clear"),
    ("feature/host-options: the nav list is not named", OPTIONSWINDOW,
     "            System.Windows.Automation.AutomationProperties.SetName(nav, \"Settings sections\");\n",
     "",
     "wpf", "the nav entries are list items named after their panes"),
    # ---- lane feature/abi-pane-actions ----
    # PaneAction.EnabledWhen (host 1.7.0, BACKLOG N-cli-model-effort-05), graded by --wpf-options-selftest's "abi:" checks.
    # Each case is the defect the member's contract rules out: never read, greyed in look only, a parser of its own,
    # settled once at build, group cards only, the message wiped, the dim lost or doubled. "abi-pane-actions:" for --only.
    ("abi-pane-actions: PaneAction.EnabledWhen is never read", OPTIONSWINDOW,
     "            if (!string.IsNullOrEmpty(action.EnabledWhen))\n",
     "            if (action.EnabledWhen == \"never set by anyone\")\n",
     "wpf", "abi: an unmet PaneAction.EnabledWhen greys its action's whole row"),
    ("abi-pane-actions: a greyed action looks greyed and still presses", OPTIONSWINDOW,
     "                    actionRow.IsEnabled = actionLive;\n",
     "",
     "wpf", "abi: a button greyed by its own EnabledWhen refuses a raised click"),
    ("abi-pane-actions: an action's condition is parsed by a split of its own", OPTIONSWINDOW,
     "                    bool actionLive = IsSatisfied(actionWhen);\n",
     "                    bool actionLive = CurrentValueOf(actionWhen.Split('=')[0]) == actionWhen.Substring(actionWhen.IndexOf('=') + 1);\n",
     "wpf", "abi: PaneAction.EnabledWhen is read by the fields' parser"),
    ("abi-pane-actions: an action's condition reads only fields with an editor", OPTIONSWINDOW,
     "                    bool actionLive = IsSatisfied(actionWhen);\n",
     "                    bool actionLive = IsSatisfied(actionWhen) && _readers.ContainsKey(actionWhen.Split('=')[0].Trim());\n",
     "wpf", "abi: PaneAction.EnabledWhen can name a display-only field"),
    ("abi-pane-actions: an action's grey-out is settled once and never again", OPTIONSWINDOW,
     "                    bool actionLive = IsSatisfied(actionWhen);\n",
     "                    bool actionLive = IsSatisfied(actionWhen);\n"
     "                    if (actionRow.Tag != null) return;\n"
     "                    actionRow.Tag = \"settled\";\n",
     "wpf", "abi: the grey-out lifts LIVE when the field it names changes"),
    ("abi-pane-actions: only a field group's actions are gated", OPTIONSWINDOW,
     "            if (!string.IsNullOrEmpty(action.EnabledWhen))\n",
     "            if (!string.IsNullOrEmpty(action.EnabledWhen) && scope.StartsWith(\"group \", StringComparison.Ordinal))\n",
     "wpf", "abi: an action in a list card greys by its EnabledWhen too"),
    ("abi-pane-actions: a greyed action's message is wiped", OPTIONSWINDOW,
     "                    actionRow.IsEnabled = actionLive;\n",
     "                    actionRow.IsEnabled = actionLive;\n"
     "                    if (!actionLive) status.Text = \"\";\n",
     "wpf", "abi: ...and it greys again when the field moves away, keeping the message"),
    ("abi-pane-actions: a greyed action's row is not dimmed", OPTIONSWINDOW,
     "                    DimGreyed(actionRow, !actionLive && (cardLive == null || cardLive()));\n",
     "",
     "wpf", "abi: a greyed action's result line renders dimmer than while it was live"),
    ("abi-pane-actions: an action greyed inside a greyed card is dimmed twice", OPTIONSWINDOW,
     "                    DimGreyed(actionRow, !actionLive && (cardLive == null || cardLive()));\n",
     "                    DimGreyed(actionRow, !actionLive);\n",
     "wpf", "abi: an action greyed by its own EnabledWhen inside a greyed card is dimmed once"),
    # ---- lane feature/host-fixes ----
    # N-settings-accessibility-01: the expanders' header toggles. The walk in SettingsWindowNamesEveryControl now judges
    # an Expander's header toggle (a template part it used to skip), so each defect fails the per-pane line; the
    # help-text one fails only the toggle line. "host-fixes:" for one --only.
    ("host-fixes: a collapsible card's header toggle is left unnamed", OPTIONSWINDOW,
     "            System.Windows.Automation.AutomationProperties.SetName(toggle, System.Windows.Automation.AutomationProperties.GetName(this));\n",
     "",
     "wpf", "every interactive control has an automation name, pane Every kind"),
    ("host-fixes: a collapsible card is a plain Expander again", OPTIONSWINDOW,
     "                var expander = new CardExpander { Header = header, Content = body, IsExpanded = IsCardOpen(key, collapsibleLead) };\n",
     "                var expander = new Expander { Header = header, Content = body, IsExpanded = IsCardOpen(key, collapsibleLead) };\n",
     "wpf", "every interactive control has an automation name, pane Every kind"),
    ("host-fixes: a list group is a plain Expander again", OPTIONSWINDOW,
     "                        var expander = new CardExpander\n",
     "                        var expander = new Expander\n",
     "wpf", "every interactive control has an automation name, pane Every kind"),
    ("host-fixes: a collapsible card's header toggle loses the count", OPTIONSWINDOW,
     "            if (!string.IsNullOrEmpty(help)) System.Windows.Automation.AutomationProperties.SetHelpText(toggle, help);\n",
     "",
     "wpf", "each expander's header toggle is reached by the walk and named after its card, a collapsible card's count as its help text"),
    # ---- lane feature/host-abi-180 ----
    # SettingField.VisibleWhen (host 1.8.0, BACKLOG N-coordinator-02), graded by --wpf-options-selftest's "abi180:" checks.
    # Each case is a defect the member's contract rules out: never read, greying instead of hiding, a hidden row keeping
    # its space, a parser of its own, settled once at build, a hidden field's value dropped, EnabledWhen hiding too, and
    # a row that names none of it touched. "abi180:" for --only.
    ("abi180: VisibleWhen is never read", OPTIONSWINDOW,
     "            if (!string.IsNullOrEmpty(f.VisibleWhen))\n",
     "            if (f.VisibleWhen == \"never set by anyone\")\n",
     "wpf", "abi180: an unmet VisibleWhen hides its row, label and all"),
    ("abi180: VisibleWhen greys its row instead of hiding it", OPTIONSWINDOW,
     "                    shown.Visibility = IsSatisfied(visibleWhen) ? Visibility.Visible : Visibility.Collapsed;\n",
     "                    shown.IsEnabled = IsSatisfied(visibleWhen);\n",
     "wpf", "abi180: an unmet VisibleWhen hides its row, label and all"),
    ("abi180: a hidden row keeps its space", OPTIONSWINDOW,
     "IsSatisfied(visibleWhen) ? Visibility.Visible : Visibility.Collapsed;",
     "IsSatisfied(visibleWhen) ? Visibility.Visible : Visibility.Hidden;",
     "wpf", "abi180: an unmet VisibleWhen hides its row, label and all, and the card closes up over it"),
    ("abi180: VisibleWhen is parsed by a split of its own", OPTIONSWINDOW,
     "shown.Visibility = IsSatisfied(visibleWhen) ?",
     "shown.Visibility = CurrentValueOf(visibleWhen.Split('=')[0]) == visibleWhen.Substring(visibleWhen.IndexOf('=') + 1) ?",
     "wpf", "abi180: VisibleWhen is read by EnabledWhen's parser"),
    ("abi180: VisibleWhen reads only fields with an editor", OPTIONSWINDOW,
     "shown.Visibility = IsSatisfied(visibleWhen) ?",
     "shown.Visibility = IsSatisfied(visibleWhen) && _readers.ContainsKey(visibleWhen.Split('=')[0].Trim()) ?",
     "wpf", "abi180: VisibleWhen can name a display-only field"),
    ("abi180: VisibleWhen is settled once and never again", OPTIONSWINDOW,
     "                    shown.Visibility = IsSatisfied(visibleWhen) ? Visibility.Visible : Visibility.Collapsed;\n",
     "                    if (shown.Tag != null) return;\n"
     "                    shown.Tag = \"settled\";\n"
     "                    shown.Visibility = IsSatisfied(visibleWhen) ? Visibility.Visible : Visibility.Collapsed;\n",
     "wpf", "abi180: a hidden row comes back LIVE when the field it names changes"),
    ("abi180: a hidden field's value is dropped from what Save is handed", OPTIONSWINDOW,
     "                    shown.Visibility = IsSatisfied(visibleWhen) ? Visibility.Visible : Visibility.Collapsed;\n",
     "                    shown.Visibility = IsSatisfied(visibleWhen) ? Visibility.Visible : Visibility.Collapsed;\n"
     "                    if (shown.Visibility != Visibility.Visible) _readers.Remove(f.Id);\n",
     "wpf", "abi180: a hidden field is collected and saved exactly as without VisibleWhen"),
    ("abi180: EnabledWhen hides its row too", OPTIONSWINDOW,
     "                    target.IsEnabled = live;\n",
     "                    target.IsEnabled = live;\n"
     "                    target.Visibility = live ? Visibility.Visible : Visibility.Collapsed;\n",
     "wpf", "abi180: WITNESS an unmet EnabledWhen still only greys"),
    ("abi180: every row gets a Visibility, VisibleWhen or not", OPTIONSWINDOW,
     "            if (!string.IsNullOrEmpty(f.VisibleWhen))\n",
     "            if (true)\n",
     "wpf", "abi180: WITNESS a row with no VisibleWhen keeps the Visibility it was built with"),
    # The shared Claude Code sign-in's grant (host 1.8.0, BACKLOG N-cli-token-02), graded by the "abi180: grant:" checks:
    # a yes that records nothing, a question that does not say what the grant allows, an Allow that does not ask, and the
    # row's button missing or offered to a module that does not declare the flag.
    ("abi180: a yes to an update adding ClaudeCodeSignIn records no grant", MODULESPANE,
     "            if (yes && _seams.SetSignInGrant != null) _seams.SetSignInGrant(module.Id, true);\n",
     "",
     "wpf", "abi180: grant: a yes to that update records the module's grant"),
    ("abi180: the update question says nothing of what the grant allows", "src/dotNet/Plugins/ModulePermissionConsent.cs",
     "                body += SignInGrantSentence(name) + Environment.NewLine + Environment.NewLine;\n",
     "                body += \"\" + Environment.NewLine + Environment.NewLine;\n",
     "wpf", "abi180: grant: an update adding ClaudeCodeSignIn says what the grant allows"),
    ("abi180: Allow sign-in records the grant without asking", MODULESPANE,
     "            if (allow && !_seams.AskYesNo(\n",
     "            if (allow && id == null && !_seams.AskYesNo(\n",
     "wpf", "abi180: grant: Allow sign-in asks first"),
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the row is offered from the loader's admission (AdmittedSignIn,
    # round 3), which never answers true with a null id, so the added test is false at run time without a constant the
    # compiler would flag.
    ("abi180: the installed row offers no sign-in button", MODULESPANE,
     "            if (_seams.SignInGranted != null && AdmittedSignIn(id, out grantId))\n",
     "            if (_seams.SignInGranted != null && AdmittedSignIn(id, out grantId) && grantId == null)\n",
     "wpf", "abi180: grant: a loaded module declaring ClaudeCodeSignIn says it is not allowed and offers one Allow sign-in"),
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the declaration read is the admitted one (round 3).
    ("abi180: a module not declaring ClaudeCodeSignIn is offered the button too", MODULESPANE,
     "            if (!admitted.HasValue || (admitted.Value & ModulePermissions.ClaudeCodeSignIn) != ModulePermissions.ClaudeCodeSignIn) return false;\n",
     "            if (!admitted.HasValue) return false;\n",
     "wpf", "abi180: grant: a loaded module declaring ClaudeCodeSignIn says it is not allowed and offers one Allow sign-in"),
    # ---- lane feature/audit-host ----
    # N-audit-20261029-13 (the 2026-10-29 host audit, A-host-06): the installed row reads the grants record two ways again,
    # so a record that cannot be read says "Not allowed" and offers an Allow. Run by hand on 2026-10-29 (FIRED, restored
    # byte-identical) because this harness refuses a disconnected session's red pixel baseline; --module-host-selftest's
    # "audit-host: modules row:" checks grade the seam and the words in tests/mutate-selftest-guards.py.
    ("audit-host: the installed row reads an unreadable grants record as not allowed", MODULESPANE,
     "                    Text = SignInRowText(granted, out signInCaption),\n",
     "                    Text = SignInRowText(granted == true, out signInCaption),\n",
     "wpf", "audit-host: modules row: a grants record that cannot be read is said so"),
    # ---- burndown/options-ui-1 ----
    # The 2026-11-06 audit burn-down, host options UI. "bd-options-ui-1:" for one --only.
    # N-audit-1106-033: a pane not rebuilt after Apply keeps measuring edits against its pre-Apply Load again.
    ("bd-options-ui-1: a successful Save keeps the pre-Apply field baseline", OPTIONSWINDOW,
     "                if (rebased.ContainsKey(kv.Key)) rebased[kv.Key] = kv.Value;\n",
     "",
     "wpf", "options-ui rebase: a field changed back after Apply to its pre-Apply value lights Apply"),
    ("bd-options-ui-1: a successful Save keeps each deferred box's pre-Apply tick", OPTIONSWINDOW,
     "            foreach (Action rebase in _rebaseDeferredBoxes) rebase();\n",
     "",
     "wpf", "options-ui rebase: a deferred box ticked back after Apply lights Apply"),
    # N-audit-1106-260: Preferences writes the posted volume tenth back whether or not the field was touched.
    ("bd-options-ui-1: Preferences writes the rounded volume back on every Apply", OPTIONS,
     "                        if (tenth != (int)Math.Round(data.GetVolume() * 10.0)) ok &= data.SetVolume(tenth / 10.0);\n",
     "                        ok &= data.SetVolume(tenth / 10.0);\n",
     "wpf", "options-ui volume: an Apply that leaves the volume field alone keeps a stored volume off the 0.1 grid"),
    # ---- burndown/w2-host-1 ----
    # N-audit-1106-030: the chime description Preferences' Load shows waits on a sleeping drive again, through either
    # caller of the bounded probe. "bd-w2-host-1:" for one --only.
    ("bd-w2-host-1: FileExistsBounded calls the filesystem without its deadline", OPTIONS,
     "            return ProbeBounded(delegate { return exists(path); }, timeoutMs);\n",
     "            return exists(path);\n",
     "wpf", "the chime description gives the settings window back when its drive hangs"),
    ("bd-w2-host-1: DescribeNotificationSound asks the filesystem directly", OPTIONS,
     "            bool? there = FileExistsBounded(path, FileProbeMs);\n",
     "            bool? there = System.IO.File.Exists(path);\n",
     "wpf", "the chime description says its hung drive did not answer"),
    # N-audit-1106-031: Install and Reinstall, pressed against ModulesPaneProbe's fakes now that InstallModuleAsync takes
    # the download, the staging root and both markers through the seams.
    ("bd-w2-host-1: Install leaves the new module in its staging folder", MODULESPANE,
     "                Directory.Move(stagedHere, installDir);\n",
     "",
     "wpf", "install-press: Install downloads the module and moves it whole into modules/<id>"),
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the move and the cancel are one step under the removal lease
    # (InstallUnlessRemovedSince); the mutant moves the module into place and cancels nothing. Re-pointed by round 5: the
    # placement also takes whether it is a reinstall.
    ("bd-w2-host-1: Install keeps a pending uninstall of the id it installed", MODULESPANE,
     "                _seams.InstallUnlessRemovedSince(module.Id, reviewedRemoval, replacing, delegate\n",
     "                new Action<string, string, bool, Action>((f, r, x, p) => p())(module.Id, reviewedRemoval, replacing, delegate\n",
     "wpf", "install-press: Install forgets a pending uninstall"),
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the reinstall's mark is the publication now (Publish, round 3).
    ("bd-w2-host-1: Reinstall stages without marking it for the next launch", MODULESPANE,
     "                            string partial = Publish(module.Id, stagedHere, reviewedRemoval);\n",
     "                            string partial = null;\n",
     "wpf", "install-press: Reinstall stages the payload and marks it for the next launch"),
    # ---- burndown/w7-options-ui-1 ----
    # Modules pane rows, burn-down wave 7. "bd-w7-options-ui-1:" for one --only. Each rebuilds the host and runs
    # --wpf-options-selftest over ModulesPaneProbe's fakes.
    # N-audit-1106-259: the Reinstall row asks the loader's question with no requirement, so a build this host cannot
    # run is offered, downloaded and staged again.
    ("bd-w7-options-ui-1: Reinstall no longer asks the loader's question (N-audit-1106-259)", MODULESPANE,
     "                            System.Windows.Forms.Application.ProductVersion, offered.MinHostVersion, out requirement))\n",
     "                            System.Windows.Forms.Application.ProductVersion, \"\", out requirement))\n",
     "wpf", "reinstall-newer: Reinstall of a build this host cannot run is held and downloads nothing"),
    # The held button keeps its handler, so a press still downloads.
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the press goes through ReinstallModuleAsync (round 1's question).
    ("bd-w7-options-ui-1: a held Reinstall keeps its Click handler (N-audit-1106-259)", MODULESPANE,
     "                if (offersReinstall)\n                    repair.Click += async delegate { await ReinstallModuleAsync(offered, repair); };\n",
     "                if (offered != null)\n                    repair.Click += async delegate { await ReinstallModuleAsync(offered, repair); };\n",
     "wpf", "reinstall-newer: Reinstall of a build this host cannot run is held and downloads nothing"),
    # The row says nothing about the build it holds back.
    ("bd-w7-options-ui-1: a held Reinstall says nothing about what the build needs (N-audit-1106-259)", MODULESPANE,
     "                        Text = \"v\" + offered.Version + \" needs a newer app: \" + reinstallNeeds,\n",
     "                        Text = \"\",\n",
     "wpf", "reinstall-newer: the row names the build and the app it needs"),
    # N-audit-1106-258: the row stops asking whether its uninstall waits for the next start.
    ("bd-w7-options-ui-1: a row whose uninstall waits says nothing again (N-audit-1106-258)", MODULESPANE,
     "            if (_seams.IsBeingRemoved(id))\n",
     "            if (_seams.IsBeingRemoved(\"no such module\"))\n",
     "wpf", "uninstall-pending: each row whose uninstall waits for the next start says so"),
    # It says the uninstall waits, but not that the row's Update cancels it.
    ("bd-w7-options-ui-1: the pending-uninstall line leaves out what Update does (N-audit-1106-258)", MODULESPANE,
     "                    ? \" Updating it cancels the uninstall.\"\n",
     "                    ? \"\"\n",
     "wpf", "uninstall-pending: a row still offering Update or Reinstall says that pressing it cancels the uninstall"),
    # N-audit-1106-257: the pane looks a loaded module up by Info.Id again instead of by the folder it came from.
    ("bd-w7-options-ui-1: the live lookup matches the folder against Info.Id again (N-audit-1106-257)", MODULESPANE,
     # Re-pointed by lane 1201-pfhost (F-A38 rework): the lookup matches one Info snapshot per module.
     "                if (string.Equals(from ?? info.Id, folder, StringComparison.OrdinalIgnoreCase))\n",
     "                if (string.Equals(info.Id, folder, StringComparison.OrdinalIgnoreCase))\n",
     "wpf", "renamed-folder: a module loaded from a folder not named after its id shows its live version on its row"),
    # ---- lane 1201-pfhost (F-A35, Codex A's alpha-in-beta case) ----
    # The row's path stages under the catalog id again, so alpha's payload goes looking for a folder named alpha.
    ("pfhost: F-A35 row: the row stages under the catalog id again", MODULESPANE,
     "                stagedHere = await StageUpdateAsync(module, folder, _netCts.Token);\n",
     "                stagedHere = await StageUpdateAsync(module, module.Id, _netCts.Token);\n",
     "wpf", "alias-folder: the row stages alpha's payload into the folder it was loaded from"),
    # Update all stages under the catalog id again.
    ("pfhost: F-A35 all: Update all stages under the catalog id again", MODULESPANE,
     "                                string folder = offers[toFetch[n]].Folder;   // where it lands, not the catalog id (F-A35)\n",
     "                                string folder = module.Id;\n",
     "wpf", "alias-folder: Update all stages alpha's payload into the folder it was loaded from"),
    # F-A35 rework (Codex A): the physical folder is validated by the catalog-id rule again, so a folder named with a space
    # is refused before the download. Row and Update all share StageUpdateAsync by design, so this one mutant carries the
    # declared pair (the row case and the Update all witness): run alone, it fails both and nothing else.
    ("pfhost: F-A35 spaced: the physical folder is validated as a catalog id again", MODULESPANE,
     "            string installDir = DesktopAICompanion.Plugins.ModuleUpdateDirectories.Child(ModulesRoot(), folder, string.Empty);\n",
     "            string installDir = SafeModuleDir(folder);\n",
     "wpf", "alias-folder: the row stages alpha into a folder named with a space"),
    # A loaded module's own id is listed as a new install again.
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the own id is the admitted one (CatalogIdOf, round 3); the
    # mutant adds only the folder name back.
    ("pfhost: F-A35 new: a loaded module's own id is offered as a new install again", MODULESPANE,
     "                local.Add(CatalogIdOf(folder, LoadedInfo(folder)));\n",
     "                local.Add(folder);\n",
     "wpf", "alias-folder: alpha loaded from folder beta is offered alpha 2.0, never beta 3.0, and not as a new install"),
    # The sign-in grant is asked under the row's folder, which the store's gate never checks.
    # Re-pointed by marathon-1201 lane w2-hostmods round 4: the grant id is the admitted one (AdmittedSignIn, round 3).
    ("bd-w7-options-ui-1: the sign-in grant is keyed by the row's folder (N-audit-1106-257)", MODULESPANE,
     "            grantId = id.Trim();\n",
     "            grantId = folder;\n",
     "wpf", "renamed-folder: its sign-in row reads the grant recorded under the module's own id"),
    # ---- burndown/w9-host-2 ----
    # Host entries of burn-down wave 9. "bd-w9-host-2:" for one --only. Each rebuilds the host and runs
    # --wpf-options-selftest.
    # N-audit-1106-253: the window lets a pane's build exception escape, so a broken pane takes the window down.
    ("bd-w9-host-2: the window lets a pane's build exception escape (N-audit-1106-253)", OPTIONSWINDOW,
     "            try { content = _current.BuildContent(); }\n"
     "            catch (Exception ex) { content = new TextBlock { Text = \"This pane failed to load: \" + ex.Message, Margin = new Thickness(6), TextWrapping = TextWrapping.Wrap }; }\n",
     "            content = _current.BuildContent();\n",
     "wpf", "pane-contain: a pane whose build throws opens as a line saying it failed to load"),
    # N-audit-1106-250: the _closed half of the reload guard stops declining. Kept READ (a field written and never read
    # is a warning, and warnings are errors), through a term that is never true: gen starts at 1.
    ("bd-w9-host-2: a reload continuation rebuilds its pane into a closed window (N-audit-1106-250)", OPTIONSWINDOW,
     "                if (_closed || gen != _buildGeneration) return false;\n",
     "                if ((_closed && gen == 0) || gen != _buildGeneration) return false;\n",
     "wpf", "reload-closed: a ReloadPaneAfter action finishing after the window closed does not rebuild its pane into it"),
    # N-audit-1106-251: the refresh after Apply forgets Header rows, or rebuilds every pane.
    ("bd-w9-host-2: the refresh after Apply forgets Header rows (N-audit-1106-251)", OPTIONSWINDOW,
     "                    if (f != null && (f.Kind == SettingKind.Info || f.Kind == SettingKind.Header)) return true;\n",
     "                    if (f != null && f.Kind == SettingKind.Info) return true;\n",
     "wpf", "apply-refresh: Apply rebuilds a pane that holds a Header row and no Info row"),
    ("bd-w9-host-2: the refresh after Apply rebuilds every pane (N-audit-1106-251)", OPTIONSWINDOW,
     "                    if (f != null && (f.Kind == SettingKind.Info || f.Kind == SettingKind.Header)) return true;\n"
     "                return false;\n",
     "                    if (f != null && (f.Kind == SettingKind.Info || f.Kind == SettingKind.Header)) return true;\n"
     "                return true;\n",
     "wpf", "apply-refresh: Apply leaves a pane with neither an Info nor a Header row on the view it had"),
    # N-audit-1106-252: the Modules pane's "the pane went away during the download" returns, and its Unloaded cancel.
    ("bd-w9-host-2: an Install lands after its pane went away (N-audit-1106-252)", MODULESPANE,
     "                byte[] bytes = await _seams.DownloadVerified(module, _netCts.Token);\n"
     "                if (!IsUp) return;\n",
     "                byte[] bytes = await _seams.DownloadVerified(module, _netCts.Token);\n",
     "wpf", "pane-gone: an Install whose pane went away during the download moves nothing into modules/<id>"),
    ("bd-w9-host-2: an Update stages after its pane went away (N-audit-1106-252)", MODULESPANE,
     "            byte[] bytes = await _seams.DownloadVerified(module, token);\n"
     "            if (!IsUp) return null;\n",
     "            byte[] bytes = await _seams.DownloadVerified(module, token);\n",
     "wpf", "pane-gone: an Update whose pane went away during the download stages and marks nothing"),
    ("bd-w9-host-2: leaving the Modules pane no longer cancels its download (N-audit-1106-252)", MODULESPANE,
     "            Unloaded += delegate { try { if (_netCts != null) { _netCts.Cancel(); _netCts.Dispose(); _netCts = null; } } catch { } };\n",
     "            Unloaded += delegate { try { if (_netCts != null) { _netCts.Dispose(); _netCts = null; } } catch { } };\n",
     "wpf", "pane-gone: leaving the pane (Unloaded) cancels the token its download holds"),
    # N-audit-1106-254: the check now reads only the built-in card; it must still see a row on a classic card.
    ("bd-w9-host-2: the built-in classic card carries a switch row (N-audit-1106-254)", COMPANIONSPANE,
     "            FrameworkElement egg = BuildEggArrivalRow(addId, row.DisplayName ?? row.Id, GetStats(addId).OffersEgg);\n",
     "            FrameworkElement egg = BuildEggArrivalRow(addId, row.DisplayName ?? row.Id, GetStats(addId).OffersEgg || row.IsBuiltIn);\n",
     "wpf", "tick switches: the gallery's built-in classic companion shows no switch"),
    # ---- burndown/w10-options-ui-1 ----
    # N-bd-w9-tests-scripts-2-03: RevealsPath starts Explorer by a name ShellExecute searches for, current directory first.
    # Each rebuilds the host and runs --wpf-options-selftest; nothing opens Explorer, which only builds the start.
    # "bd-w10-options-ui-1:" for one --only.
    ("bd-w10-options-ui-1: the reveal starts the bare name explorer.exe again (N-bd-w9-tests-scripts-2-03)", OPTIONSWINDOW,
     "                FileName = System.IO.Path.Combine(windows, \"explorer.exe\"),\n",
     "                FileName = \"explorer.exe\",\n",
     "wpf", "reveal-explorer: RevealsPath starts Explorer by its full path in the Windows folder"),
    ("bd-w10-options-ui-1: the reveal looks for Explorer in System32, where it does not live (N-bd-w9-tests-scripts-2-03)", OPTIONSWINDOW,
     "                FileName = System.IO.Path.Combine(windows, \"explorer.exe\"),\n",
     "                FileName = System.IO.Path.Combine(Environment.SystemDirectory, \"explorer.exe\"),\n",
     "wpf", "reveal-explorer: RevealsPath starts Explorer by its full path in the Windows folder"),
    ("bd-w10-options-ui-1: the reveal drops the quotes around the file it selects (N-bd-w9-tests-scripts-2-03)", OPTIONSWINDOW,
     "                Arguments = \"/select,\\\"\" + full + \"\\\"\",\n",
     "                Arguments = \"/select,\" + full,\n",
     "wpf", "WITNESS reveal-explorer: explorer.exe is a file in this machine's Windows folder"),

    # ---- AgentBroker 1.10.5 marathon, lane H (host accessibility) ----
    # B2 (N-broker-checkbox-focus-01) and B3 (N-broker-row-accessibility-01), graded by --wpf-options-selftest's "host-a11y:"
    # checks. Every case needs a connected desktop session: a blank render fails the pane self-test's pixel checks, so the
    # wpf baseline refuses and no case of this block runs (see above).
    # Round 2, H-7: the labelled box's EFFECTIVE cue. If removing the Style trigger does not fail the labelled check, the
    # stock template trigger does not outrank the setter after all and H-7 is disproved; the run says which.
    ("host-a11y: H-7 the HasContent trigger removed", WPFTHEME,
     "            style.Triggers.Add(labelled);\n",
     "",
     "wpf", "host-a11y: focus: a labelled dark CheckBox resolves the theme's focus cue"),
    ("host-a11y: the content-less setter removed", WPFTHEME,
     "            style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, focusCue));\n",
     "",
     "wpf", "host-a11y: focus: a content-less dark CheckBox resolves the theme's focus cue"),
    ("host-a11y: the dark RadioButton gets no cue", WPFTHEME,
     "            ImplicitWithFocusCue(res, typeof(RadioButton), focusCue);\n",
     "            Implicit(res, typeof(RadioButton), new Setter(Control.ForegroundProperty, Text));\n",
     "wpf", "host-a11y: focus: a dark RadioButton's keyboard focus cue is the theme's"),
    # H-15: the shape the cue check asserts, thickness and dashes, each with its own mutant.
    ("host-a11y: H-15 the cue's stroke is two DIPs thick", WPFTHEME,
     "            rect.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, 1.0);\n",
     "            rect.SetValue(System.Windows.Shapes.Shape.StrokeThicknessProperty, 2.0);\n",
     "wpf", "host-a11y: focus: a dark CheckBox's keyboard focus cue is a 1 px dashed rectangle in the theme text colour"),
    ("host-a11y: H-15 the cue's stroke is solid", WPFTHEME,
     "            rect.SetValue(System.Windows.Shapes.Shape.StrokeDashArrayProperty, dashes);\n",
     "",
     "wpf", "host-a11y: focus: a dark CheckBox's keyboard focus cue is a 1 px dashed rectangle in the theme text colour"),
    # H-8: a template-less cue in the light theme, which a Rectangle-only witness passed.
    ("host-a11y: H-8 the light theme takes a template-less cue", WPFTHEME,
     "            res[FieldBorderKey] = LightFieldBorder;\n",
     "            res[FieldBorderKey] = LightFieldBorder;\n"
     "            Implicit(res, typeof(CheckBox), new Setter(FrameworkElement.FocusVisualStyleProperty, new Style()));\n",
     "wpf", "host-a11y: focus: WITNESS the light theme keeps the stock focus cue"),
    # Round 3, R2-1: an explicit null-valued setter also replaces the stock cue; the witness judges the setter's property.
    ("host-a11y: R2-1 the light theme takes an explicit null cue", WPFTHEME,
     "            res[FieldBorderKey] = LightFieldBorder;\n",
     "            res[FieldBorderKey] = LightFieldBorder;\n"
     "            Implicit(res, typeof(CheckBox), new Setter(FrameworkElement.FocusVisualStyleProperty, null));\n",
     "wpf", "host-a11y: focus: WITNESS the light theme keeps the stock focus cue"),
    # Round 3, R2-2: a trigger-only cue (no ordinary setter), which only the witness's trigger scan can see. The control
    # proving that branch is live (this mutant plus the scan removed: the witness passes) is a hand run in the lane report.
    ("host-a11y: R2-2 the light theme takes a trigger-only cue", WPFTHEME,
     "            res[FieldBorderKey] = LightFieldBorder;\n",
     "            res[FieldBorderKey] = LightFieldBorder;\n"
     "            { var trigged = new Style(typeof(CheckBox)); var onLabel = new Trigger { Property = ContentControl.HasContentProperty, Value = true }; "
     "onLabel.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, BuildDarkFocusVisual())); trigged.Triggers.Add(onLabel); res[typeof(CheckBox)] = trigged; }\n",
     "wpf", "host-a11y: focus: WITNESS the light theme keeps the stock focus cue"),
    # H-14: a whitespace-only Detail is a detail again.
    ("host-a11y: H-14 the detail is not trimmed", OPTIONSWINDOW,
     '                    string detailText = (it.Detail ?? "").Trim();\n',
     '                    string detailText = it.Detail ?? "";\n',
     "wpf", "host-a11y: list-card: WITNESS a row without a detail keeps its bare label"),
    ("host-a11y: the focus cue is drawn in the card's border colour", WPFTHEME,
     "            rect.SetValue(System.Windows.Shapes.Shape.StrokeProperty, Text);\n",
     "            rect.SetValue(System.Windows.Shapes.Shape.StrokeProperty, Border);\n",
     "wpf", "host-a11y: focus: a dark CheckBox's keyboard focus cue is a 1 px dashed rectangle in the theme text colour"),
    # The pixel check's own mutants: every property the style checks read stays right, and the cue still does not stand
    # out. The second is the half-strength antialiased stroke the pixel check found before the fix (0.41 of ink).
    ("host-a11y: the focus cue is drawn faded", WPFTHEME,
     "            rect.SetValue(RenderOptions.EdgeModeProperty, EdgeMode.Aliased);\n",
     "            rect.SetValue(RenderOptions.EdgeModeProperty, EdgeMode.Aliased);\n"
     "            rect.SetValue(UIElement.OpacityProperty, 0.15);\n",
     "wpf", "host-a11y: focus: drawn on the dark card, the cue's dashes stand out from it"),
    ("host-a11y: the focus cue's stroke is antialiased across two pixels again", WPFTHEME,
     "            rect.SetValue(RenderOptions.EdgeModeProperty, EdgeMode.Aliased);\n",
     "",
     "wpf", "host-a11y: focus: drawn on the dark card, the cue's dashes stand out from it"),
    ("host-a11y: the light theme takes the dark focus cue too", WPFTHEME,
     "            res[FieldBorderKey] = LightFieldBorder;\n",
     "            res[FieldBorderKey] = LightFieldBorder;\n"
     "            Implicit(res, typeof(CheckBox), new Setter(FrameworkElement.FocusVisualStyleProperty, BuildDarkFocusVisual()));\n",
     "wpf", "host-a11y: focus: WITNESS the light theme keeps the stock focus cue"),
    ("host-a11y: a list-card row's box is named by its label alone", OPTIONSWINDOW,
     '                        hasDetail ? text + ", " + detailText : text,\n',
     '                        text,\n',
     "wpf", "host-a11y: list-card: a row's checkbox is named by its label and its detail"),
    ("host-a11y: a list-card row's detail is not its box's help text", OPTIONSWINDOW,
     "                        hasDetail ? detailText : null);\n",
     "                        null);\n",
     "wpf", "host-a11y: list-card: a row's detail is its checkbox's help text"),
    ("host-a11y: a list-card row's detail goes ahead of its box again", OPTIONSWINDOW,
     "                        line.Children.Add(cb);\n"
     "                        line.Children.Add(detail);\n",
     "                        line.Children.Add(detail);\n"
     "                        line.Children.Add(cb);\n",
     "wpf", "host-a11y: list-card: a row's checkbox precedes its detail in the automation tree"),
    ("host-a11y: a list-card row without a detail is named as if it had one", OPTIONSWINDOW,
     '                        hasDetail ? text + ", " + detailText : text,\n',
     '                        text + ", " + detailText,\n',
     "wpf", "host-a11y: list-card: WITNESS a row without a detail keeps its bare label"),
]


HOST_CSPROJ = os.path.join(ROOT, "src", "DesktopAICompanion_Portable.csproj")


def run_text(command, **options):
    if options.get("env") is None:
        options["env"] = CHILD_ENV
    return mutation_process.run_with_private_data(mutation_process.run_text, command, RUN_TEMP, **options)


def run_bytes(command, **options):
    if options.get("env") is None:
        options["env"] = CHILD_ENV
    return mutation_process.run_with_private_data(mutation_process.run_bytes, command, RUN_TEMP, **options)


def windows_powershell_env():
    """A child environment whose PSModulePath is Windows PowerShell's own.

    Launched from pwsh 7, a powershell.exe child inherits pwsh's PSModulePath with the PowerShell 7
    module folders FIRST, and the 5.1 engine then autoloads Get-FileHash from the 7-only manifest it
    cannot run, so the invariant script dies with "Get-FileHash is not recognized" and the baseline is
    refused; from a Windows shell the same command passes (N-fortunes-01, measured 2026-09-29/30 on
    the sibling harness, which spawns the same script). The child keeps only the WindowsPowerShell
    entries it inherited and is guaranteed the two system defaults.
    """
    env = dict(os.environ if CHILD_ENV is None else CHILD_ENV)
    kept = [p for p in (env.get("PSModulePath") or "").split(os.pathsep)
            if p and "windowspowershell" in p.lower()]
    for default in (os.path.join(env.get("ProgramFiles", r"C:\Program Files"), "WindowsPowerShell", "Modules"),
                    os.path.join(env.get("SystemRoot", r"C:\Windows"), "System32", "WindowsPowerShell", "v1.0", "Modules")):
        if default.lower() not in [p.lower() for p in kept]:
            kept.append(default)
    env["PSModulePath"] = os.pathsep.join(kept)
    return env


def read_bytes(path):
    with io.open(path, "rb") as handle:
        return handle.read()


def write_bytes(path, data):
    with io.open(path, "wb") as handle:
        handle.write(data)


def line_ending_variant(base, old, new):
    """Pick the (old, new) pair whose line endings match the FILE being mutated.

    Every pattern in CASES is written with LF. src/dotNet/StartUp.cs is CRLF in the working tree, and a
    CRLF file cannot contain an LF pattern, so once the targets are handled as bytes (below) its two
    cases would print NO-OP and cover nothing -- the exact rot the sibling harnesses documented and
    fixed the same way (their line_ending_variant). The bytes are written back exactly as read, so a
    file's line endings are never rewritten by a mutation run.
    """
    if base.count(old) == 1:
        return old, new
    as_crlf = lambda b: b.replace(b"\r\n", b"\n").replace(b"\n", b"\r\n")
    crlf_old, crlf_new = as_crlf(old), as_crlf(new)
    if base.count(crlf_old) == 1:
        return crlf_old, crlf_new
    return old, new


# The bound on one run of the invariant script, the sibling's (mutate-hardening-guards.py run_gate). An unmutated run
# takes well under a minute; the bound exists for a mutant that stalls it.
GATE_TIMEOUT = 900


def run_gate():
    """Source invariants only. Returns (ok, text); ok is None when the script did not exit in GATE_TIMEOUT.

    BOUNDED (N-audit-1106-395). This was the one child in either harness with no timeout, so a stalled powershell.exe
    hung the run with the mutant still in the source tree, instead of reading BROKEN and restoring it. A timeout is no
    verdict either way, the way run_wpf reports a self-test that did not exit."""
    try:
        p = run_text(["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass",
                            "-File", os.path.join(ROOT, "tests", "runtime-hardening-selftest.ps1")],
                           cwd=ROOT, capture_output=True, timeout=GATE_TIMEOUT, env=windows_powershell_env())
    except subprocess.TimeoutExpired:
        return None, "the invariant script did not exit in %ds" % GATE_TIMEOUT
    return p.returncode == 0, p.stdout + p.stderr


# The ONE baseline failure a branch is allowed to carry (RA-354). The invariant script compares
# SMOKETEST.md's "N source invariants" figure to its own assertion count, so a branch that ADDS an
# assertion is red there until the doc catches up at the merge. Tolerating it is rigorous, not
# convenient: the script runs under ErrorActionPreference Stop and Assert-True throws, so it aborts at
# its FIRST failing assertion, and this label belongs to its LAST one -- seeing it means everything
# before it passed. The tolerance used to match the substring "count matches", which five labels carry,
# four of them mid-file (Readme project count, self-test counts, MAPPING.md skins, converted pets): a
# baseline red on any of those would have been waved through while it masked every assertion after it.
# Matched on any line that is not a PASS, the sibling's shape (mutate-hardening-guards.py), because
# Windows PowerShell word-wraps a thrown message at the console width it inherited (RA-355). Any line of the
# message as it was thrown, not as the console wrapped it (unwrapped_lines, N-bd-w9-tests-harness-1-03): the label's
# own words can straddle that wrap, and a degraded baseline read line by line was refused as not green.
DOC_COUNT_DRIFT = "source-invariant count matches this file"


def saw_doc_count_drift(text):
    return any(DOC_COUNT_DRIFT in ln and not ln.strip().startswith("PASS:")
               for ln in unwrapped_lines(text))


def keep_output(index, name, text):
    """Keep a non-FIRED case's full output in t under the run directory main() prints on failure (R-060, R-065)."""
    slug = re.sub(r"[^A-Za-z0-9]+", "-", name).strip("-")[:60]
    with io.open(os.path.join(RUN_TEMP, "case-%03d-%s.txt" % (index, slug)), "w", encoding="utf-8") as handle:
        handle.write(text)


def build_host():
    """`dotnet build` of the HOST project alone. Returns (ok, text).

    build.ps1 -Release ran here, for the baseline and again for every wpf case: the host plus all eight
    module projects, when every wpf target (OptionsShell.cs, OptionsWindow.cs, DiagnosticLog.cs) compiles
    into the host alone and --wpf-options-selftest loads no module (F402). The sibling harnesses build the
    one csproj that contains the code under test; so does this. The csproj fixes its OutputPath on
    Configuration alone, so no platform argument is needed, and run_wpf's timestamp assertion is what
    proves the exe was rebuilt.
    """
    command = ["dotnet", "build", HOST_CSPROJ, "-c", "Release", "--nologo", "-v:quiet"]
    p = mutation_process.isolated_dotnet_build(run_text, command, env=CHILD_ENV, cwd=ROOT, capture_output=True, timeout=1800)
    return p.returncode == 0, (p.stdout or "") + (p.stderr or "")


def run_wpf(expect_rebuild, watch=None):
    """Rebuild, then the in-process pane self-test. Returns (ok, text); ok is None when NOTHING can be
    concluded, which both callers report as BROKEN rather than as a verdict.

    Four non-results used to be graded from whatever marker was already sitting in %TEMP% (F403): a
    build that did not reach the exe, a self-test that hung or died before its final WriteAllText, a
    WriteAllText that threw into its swallowing catch, and a marker no run of ours wrote. The gate's
    own marker from the last run-gate.ps1 -- RESULT=PASS -- was usually the file being read, so a dead
    run printed SURVIVED and told the maintainer to add a guard that exists. Each is now its own
    refusal: the artefact must have been rebuilt when a mutation is in place, the previous marker must
    be gone before the run, the run must exit within the bound and leave a marker, and the marker's
    verdict must agree with the exit code (Program.cs exits Run() ? 0 : 1 from the same bool that
    chose the RESULT line).

    `expect_rebuild` is False for the baseline, whose build is legitimately up to date.
    """
    if watch is not None and not watch.unchanged("before the pane build"):
        return None, "another build replaced the host"
    before = os.path.getmtime(EXE) if os.path.isfile(EXE) else 0.0
    built, build_text = build_host()
    if watch is not None:
        watch.snapshot()
    if not built:
        # A mutation that will not compile proves nothing about the check, so say so rather than
        # counting it as a pass.
        return None, "BUILD FAILED: " + build_text[-600:].strip()
    if expect_rebuild and (not os.path.isfile(EXE) or os.path.getmtime(EXE) <= before):
        return None, ("the exe was not rebuilt (its timestamp did not advance), so the mutation never "
                      "reached the binary")
    try:
        os.remove(WPF_RESULT)
    except OSError:
        pass
    if os.path.isfile(WPF_RESULT):
        return None, "stale marker could not be removed: " + WPF_RESULT
    try:
        p = run_bytes([EXE, "--wpf-options-selftest"], cwd=ROOT, capture_output=True,
                           timeout=900, env=CHILD_ENV)
    except subprocess.TimeoutExpired:
        return None, "the self-test did not exit in 900s"
    if not os.path.isfile(WPF_RESULT):
        return None, "no marker written (exit %d): %s" % (p.returncode, (p.stdout or "")[-400:].strip())
    try:
        text = read_utf8_marker(WPF_RESULT)
    except (OSError, UnicodeError) as e:
        return None, "the marker could not be read: %s" % e
    # Column 0: the verdict line itself, not a mention of it inside an assertion label.
    ok = any(ln.startswith("RESULT=PASS") for ln in text.splitlines())
    if ok != (p.returncode == 0):
        return None, "marker and exit code disagree (exit %d, RESULT=PASS %s)" % (
            p.returncode, "present" if ok else "absent")
    return ok, text


def parse_arguments(argv):
    """--fast, --only=<substring> and --check-patterns, and nothing else (N-shimeji-tests-01; --check-patterns since
    N-audit-1106-344, alone). The loop this replaces read the first two out
    of sys.argv and ignored every other argument, so a sibling harness's --shard or --check-patterns, or a mistyped
    --olny=, started the full mutating suite instead of being refused. Abbreviations are refused as well: a prefix
    argparse would complete today can come to mean another flag the day one is added."""
    parser = argparse.ArgumentParser(prog="mutate-diagnostics.py", allow_abbrev=False)
    parser.add_argument("--fast", action="store_true",
                        help="skip the cases that need a rebuild (source-invariant cases only)")
    parser.add_argument("--only", default="", metavar="SUBSTRING",
                        help="run only the cases whose name holds SUBSTRING, case-insensitively")
    parser.add_argument("--check-patterns", action="store_true",
                        help="count every case's pattern against its file, build nothing, and stop")
    args = parser.parse_args(argv)
    if args.check_patterns and (args.fast or args.only):
        parser.error("--check-patterns cannot combine with --fast or --only")
    return args


def check_patterns():
    """Every case's pattern counted against its file, nothing built and nothing written (N-audit-1106-344), the
    sibling's --check-patterns (mutate-agentflow.py). A case whose pattern matches nothing prints NO-OP in a full run
    and is never reached by a --only run, so it can sit guarding nothing; this is about a second, so the offline
    script checks run it for the gate and CI. The same line-ending choice as a mutation run (line_ending_variant).
    Exit 1 on any case not matching exactly once."""
    bad = 0
    for name, rel, find, repl, _checker, _expect in CASES:
        path = os.path.join(ROOT, rel)
        if not os.path.isfile(path):
            print("  MISSING FILE  %s (%s)" % (name, rel))
            bad += 1
            continue
        source = read_bytes(path)
        find_b, _ = line_ending_variant(source, find.encode("utf-8"), repl.encode("utf-8"))
        count = source.count(find_b)
        if count != 1:
            print("  NO-OP (pattern matched %d times)  %s" % (count, name))
            bad += 1
    print("%d cases, %d not matching exactly once." % (len(CASES), bad))
    return 1 if bad else 0


def main():
    global RUN_TEMP, WPF_RESULT, CHILD_ENV, JOURNAL
    # Before anything is printed: the pane lines this harness quotes can carry check marks and crosses, which a redirected
    # cp1252 stdout cannot encode (N-bd-w7-aibrain-1-03; mutation_process.utf8_stdio says why UTF-8).
    utf8_stdio()
    # Parsed before anything is created, so a refused argument leaves nothing behind.
    args = parse_arguments(sys.argv[1:])
    if args.check_patterns:
        return check_patterns()
    # Before score() reads any target as its baseline: put back a mutant a hard-killed run left (N-audit-1106-345). A
    # record that cannot be acted on stops the run, and so does a repaired file this process already imported (a case
    # mutating a harness), since the rest of the run would execute the mutant.
    JOURNAL = RestoreJournal(journal_path(__file__))
    try:
        lines, repaired = JOURNAL.repair()
    except JournalError as error:
        print("REFUSED: " + str(error))
        return 2
    for line in lines:
        print(line)
    if repaired_loaded_module(repaired, sys.modules):
        print("STOPPED: this run loaded that file as the mutant; run the harness again")
        return 2
    # Measured 2026-12-05 with a 100-character caller TEMP: the marker directory <run>/t was 122 characters
    # and the deepest measured child data root <run>/dp-md-<8 characters> was 135. Nested files add to these lengths.
    run_root = os.path.abspath(os.path.join(os.environ.get("TEMP", "."), "dp-mdg-" + uuid.uuid4().hex[:12]))
    RUN_TEMP = os.path.join(run_root, "t")
    WPF_RESULT = os.path.join(RUN_TEMP, "dp-wpf-options-selftest.txt")
    os.makedirs(run_root)
    keep = True
    try:
        os.mkdir(RUN_TEMP)
        # The launch wrapper applies TEMP, TMP, the fresh data root and the no-real-input pin to every child.
        CHILD_ENV = dict(os.environ)
        code = score(args)
        keep = code != 0
        return code
    finally:
        # Keep marker output and any sibling data left by a failed child. An empty marker directory is disposable.
        if keep and (any(name != "t" for name in os.listdir(run_root)) or
                     (os.path.isdir(RUN_TEMP) and os.listdir(RUN_TEMP))):
            print("output kept for inspection: " + run_root)
        else:
            try:
                shutil.rmtree(run_root, onerror=mutation_process.scratch_removal_error)
            except OSError as error:
                print(f"SCRATCH CLEANUP FAILED: {run_root}: {error}", file=sys.stderr)


def failure_line(ln):
    """Whether one line of a check's output is a failing assertion: the baseline filter and the grader both ask this.

    Column 0 only. PowerShell renders a thrown error over several lines and the wrapped CategoryInfo tail can itself end
    in "failed.", which would otherwise be miscounted as a second assertion and hide the fact that exactly one fired.
    The pane self-test's own summary line reads RESULT=FAIL, which is a restatement of the verdict rather than an
    assertion; counting it would make every case look like it broke two things and hide a genuine second failure.
    A PASS line is never a failure (F-A48, marathon 2026-12-01): "PASS: REMOVAL_PANE_MISSING_INSTALL_GUIDANCE" (since
    e13dc5fd) contains MISSING, so every pane case read "(+1 other failures)" and a red baseline listed a passing check.
    EXC: as well. A caught exception writes 'EXC: <type>: <message>' plus RESULT=FAIL and no FAIL line, so a case whose
    fragment is not in the EXC text reads WRONG with the exception named, instead of WRONG with an empty 'got:' list.
    """
    if not ln or ln[:1].isspace() or ln.startswith("+"):
        return False
    if ln.startswith("RESULT=") or ln.startswith("PASS:"):
        return False
    return "FAIL" in ln or "EXC:" in ln or "MISSING" in ln or ln.rstrip().endswith("failed.")


def score(args):
    fast = args.fast
    only = args.only
    cases = [c for c in CASES if not (fast and c[4] == "wpf") and (not only or only.lower() in c[0].lower())]
    if not cases:
        print("no case matched --only=%s%s" % (only, " with --fast" if fast else ""))
        return 2

    # BYTES, both ways. This read with universal newlines and wrote with utf-8-sig, so the CRLF StartUp.cs
    # came back as LF from its first case and from every restore(), and a BOM-less target would have
    # gained a BOM -- invisible to git (eol=lf), harmless to the gate, but not the working tree this
    # docstring promises to restore (F404). Bytes in, the same bytes out.
    baseline = {}
    for _, rel, _, _, _, _ in cases:
        path = os.path.join(ROOT, rel)
        baseline[rel] = read_bytes(path)

    def restore():
        for rel, data in baseline.items():
            write_bytes(os.path.join(ROOT, rel), data)

    # BASELINE MUST BE GREEN FIRST. Without this the whole run is worthless: if a check is already
    # failing before anything is mutated, every mutation "fails" too, the expected assertion is sitting
    # right there in the output, and all N cases report FIRED. That happened -- 20/20 was reported
    # against a red baseline, and only the gate caught it afterwards. A mutation test can only measure
    # the DIFFERENCE a mutation makes, so the starting point has to be known-good.
    checkers = set(c[4] for c in cases)
    watch = ArtefactWatch([EXE, os.path.splitext(EXE)[0] + ".dll"] if "wpf" in checkers else [])
    watch.snapshot()
    for checker in sorted(checkers):
        ok, text = (run_gate() if checker == "gate" else run_wpf(False, watch))
        if not watch.unchanged("baseline " + checker):
            return 2
        if ok is None:
            # No verdict at all: the exe did not build, wrote no marker, hung, or its marker and exit
            # code disagree. Nothing can be scored against that, and it is not the tolerated doc-count
            # mismatch below -- a stale RESULT=PASS used to satisfy this guard (F403).
            print("\nBASELINE BROKEN for '%s' -- refusing to run: %s" % (checker, text))
            return 2
        if checker == "gate" and ok and "PASS:" not in text:
            # Exit 0 and not one PASS line is not a green baseline, it is no run at all: powershell.exe
            # with no console has returned 0 and printed nothing on this box (RA-355's verifier), and a
            # mutation scored against that would read SURVIVED.
            print("\nBASELINE BROKEN for 'gate' -- the invariant script exited 0 without printing a "
                  "single PASS: line, so nothing ran: %s" % text.strip()[:300])
            return 2
        if not ok:
            # The gate's lines as thrown (unwrapped_lines), so a wrapped failure is listed whole and not as its tail.
            # Not the pane marker's: nothing wraps a file, and a FAIL line ending in a space must stay its own.
            failing = [ln.strip() for ln in (unwrapped_lines(text) if checker == "gate" else text.splitlines())
                       if failure_line(ln)]
            # ...with ONE tolerated exception, added 2026-09-17. The doc-count invariants in
            # runtime-hardening-selftest.ps1 compare that file's own assertion count against the
            # number written in SMOKETEST.md, so a branch that ADDS an invariant has a legitimately
            # red baseline until the doc catches up at merge -- and this harness then refused to run
            # at all, on exactly the branches most likely to need it. Measured: a working branch
            # printed "BASELINE NOT GREEN for 'gate'" and scored nothing.
            #
            # Narrow on purpose, and narrowed again by RA-354: it tolerates THAT one assertion, the
            # script's last, identified by its exact label on any non-PASS line (DOC_COUNT_DRIFT), and
            # nothing else. Because the script aborts at its first failure there cannot be a second
            # failing assertion beside it, so seeing the label IS the proof that everything before it
            # passed; a red pane self-test is never tolerated.
            if checker == "gate" and saw_doc_count_drift(text):
                print("\nBASELINE: tolerating a documented-count mismatch and continuing "
                      "(the doc catches up at merge):")
                for ln in [ln for ln in unwrapped_lines(text) if DOC_COUNT_DRIFT in ln][:2]:
                    print("   " + ln.strip())
            else:
                print("\nBASELINE NOT GREEN for '%s' -- refusing to run. Fix this first:" % checker)
                for ln in failing[:10] or [str(text)[:400]]:
                    print("   " + ln)
                return 2

    results = []

    def record(verdict, name, detail):
        # PRINTED AS IT IS MEASURED (N-audit-1106-346). The verdicts used to be printed only after the last case, so
        # an interrupt, a build timeout or a capture error mid-run discarded every verdict already measured, the
        # FIRED ones without a trace (only a non-FIRED case keeps its output on disk). The flush keeps the line
        # ahead of a hard kill when the console is a pipe.
        results.append((verdict, name, detail))
        print("%-9s %s\n          %s" % (verdict, name, detail), flush=True)

    print("")
    rebuilt = True
    try:
        for index, (name, rel, find, repl, checker, expect) in enumerate(cases, 1):
            if not watch.unchanged(name + " before writing the mutation"):
                return 2
            src = baseline[rel]
            find_b, repl_b = line_ending_variant(src, find.encode("utf-8"), repl.encode("utf-8"))
            if src.count(find_b) != 1:
                record("NO-OP", name,
                       "pattern matched %d times in %s -- the mutation would change nothing"
                       % (src.count(find_b), rel))
                continue
            mutant = src.replace(find_b, repl_b)
            # ON DISK before the mutant is (N-audit-1106-345): restore() below and in the finally are the only repair,
            # and a hard kill runs neither, so the original bytes must not live in this process alone. main() repairs
            # from the record at the start of the next run.
            if JOURNAL is not None:
                JOURNAL.record(os.path.join(ROOT, rel), src, mutant, name)
            write_bytes(os.path.join(ROOT, rel), mutant)
            ok, text = (run_gate() if checker == "gate" else run_wpf(True, watch))
            if not watch.unchanged(name + " during its check"):
                return 2
            restore()
            if JOURNAL is not None:
                JOURNAL.clear()

            if ok is None:
                record("BROKEN", name, text.strip()[:200])
                keep_output(index, name, text)
                continue
            if ok:
                record("SURVIVED", name, "the check still passed -- it does not cover this")
                keep_output(index, name, text)
                continue
            # The two checks report failure differently: the gate THROWS ("<name> failed."), so it stops
            # at the first one; the pane self-test prints "FAIL: <name>" for each and runs to the end.
            is_failure = failure_line
            if checker == "gate":
                # A GATE case is graded the way mutate-hardening-guards.py grades the same script (RA-355):
                # the fragment on ANY line that is not a PASS, with the non-zero exit (ok is False here) as
                # the evidence that something threw. Windows PowerShell word-wraps the thrown message at
                # the console width the harness inherited -- measured on this box, a 157-character label
                # split at column 100 -- so requiring the fragment and "failed." on ONE column-0 line read
                # WRONG for four of this file's five gate labels whenever the width was narrower than the
                # label. There is no "+N other failures" for a gate case: the script aborts at its first
                # failing assertion, so there cannot be a second one.
                #
                # A line as the message was thrown, not as the console wrapped it (unwrapped_lines, shared with the
                # sibling since N-bd-w9-tests-harness-1-03). Matching any one physical line still read WRONG for a
                # fragment that straddles the wrap, however short: reproduced 2026-11-08 in a hidden 84-column
                # console, where "Write stops filtering at all" printed its label broken before "rules", the
                # FullyQualifiedErrorId record broken inside "keeps", and scored WRONG with "got: rules failed.".
                lines = unwrapped_lines(text)
                hits = [ln.strip() for ln in lines if expect in ln and not ln.strip().startswith("PASS:")]
                others = []
            else:
                lines = text.splitlines()
                hits = [ln.strip() for ln in lines if is_failure(ln) and expect in ln]
                others = [ln.strip() for ln in lines if is_failure(ln) and expect not in ln]
            if not hits:
                got = others if others else [ln.strip() for ln in lines if is_failure(ln)]
                record("WRONG", name,
                       "failed, but not on '%s'; got: %s" % (expect, "; ".join(got[:3])))
                keep_output(index, name, text)
            else:
                extra = " (+%d other failures)" % len(others) if others else ""
                record("FIRED", name, hits[0][:120] + extra)
    finally:
        restore()
        # Only once the original bytes are back; clear() removes nothing this run did not record.
        if JOURNAL is not None:
            JOURNAL.clear()
        # Leave build\ current with the restored source, the rule the sibling harnesses follow. A wpf case
        # compiles its mutant into build\...\DesktopAICompanion.exe and restore() alone puts the SOURCE
        # back, so every run that ended on a wpf case left a mutant exe for the next hand-run smoke or
        # self-test to load (F406's larger instance, per its verifier). Checked, not discarded: a clean
        # rebuild that fails is the one thing this rebuild exists to prevent.
        if "wpf" in checkers:
            watch.unchanged("before the restored host build")
            try:
                rebuilt, rebuild_text = build_host()
            except (OSError, subprocess.TimeoutExpired) as failure:
                rebuilt, rebuild_text = False, str(failure)
            if not rebuilt:
                print("\nTHE CLEAN REBUILD FAILED -- build\\ may still hold the last mutant's exe:")
                print(rebuild_text[-800:])

    if watch.stopped:
        return 2
    bad = [r for r in results if r[0] != "FIRED"]
    if bad:
        # The same lines again, together, since a long run scrolls them apart.
        print("\nnot FIRED:")
        for verdict, name, detail in bad:
            print("%-9s %s\n          %s" % (verdict, name, detail))
    print("\n%d/%d fired" % (len(results) - len(bad), len(results)))
    return 1 if bad or not rebuilt or not results else 0


if __name__ == "__main__":
    sys.exit(main())
