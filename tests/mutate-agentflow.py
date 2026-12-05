#!/usr/bin/env python3
"""Mutation harness for AgentFlow's self-test. A guard nobody has seen fail is a guess.

Each case below breaks exactly ONE promise the module's self-test asserts, rebuilds the
module, runs the self-test, and requires it to fail NAMING THE RIGHT ASSERTION. A case
that survives means the self-test does not actually cover that promise; a case that fails
on some other assertion means the suite is coupled in a way nobody intended.

Modelled on tests/mutate-diagnostics.py, and it inherits that file's two hard-won rules
plus one more that came from a harness which is no longer in the tree:

  BASELINE FROM THE WORKING TREE, NEVER FROM GIT. A previous harness in this repo restored
  with `git checkout --`, so every FIRED it printed was measured against a file whose code
  under test no longer existed. The baseline here is read into memory before anything is
  touched, and restore writes that copy back.

  EVERY PATTERN MUST MATCH EXACTLY ONCE. A pattern that silently matches nothing is a
  no-op, and a no-op mutation always looks like a passing test.

  PROVE THE CODE UNDER TEST WAS REBUILT AND RAN. The BUG-002 harness reported 0/7 FIRED
  because it rebuilt the HOST while the code under test compiles into a module DLL. A clean
  0/N is a red flag, never a result. So this builds modules/AgentFlow/AgentFlow.csproj --
  not build.ps1 -- asserts the output DLL's timestamp ADVANCED, and asserts that a WITNESS
  label from the module's own probe appears in the report before trusting any verdict.

  THREE CHANNELS DECIDE A VERDICT, as in tests/mutate-selftest-guards.py (F405, F403, ported
  here by RA-352): the exe's exit code, the column-0 RESULT= line and the FAIL/EXC/SKIP lines
  must agree. A mutant whose probe throws before its first assertion writes `EXC: ...` and
  RESULT=FAIL with no FAIL line and used to print WRONG with an empty list; it is BROKEN (no
  verdict) now, a hang is BROKEN too rather than a traceback, a baseline carrying a SKIP: line
  is refused, and a FAIL line under exit 0 and RESULT=PASS is a plumbing fault the gate would
  stay green on, printed as such and never a firing (R-063).

  Builds and self-tests use the run's marker TEMP. Each child gets a fresh application data
  directory alongside that TEMP, and builds turn off shared compilation. A clean run removes
  the entire run directory. A failed run prints that directory's path when it contains marker
  output or child data. Each non-FIRED case has its own report in the marker directory (R-060, R-065).

    python tests/mutate-agentflow.py [--only=<substring>]
    python tests/mutate-agentflow.py --check-patterns    # every pattern matches its file once; builds nothing

  --only with no match is a refusal (exit 2), not "0/0 fired." (RA-353): a mistyped substring
  used to build the module, run one self-test and report success with nothing measured.
"""

import argparse
from mutation_caseplan import add_selection_arguments, plan_arguments
from mutation_artefacts import ArtefactWatch
import io
import os
import re
import shutil
import subprocess
import mutation_process
from mutation_process import utf8_stdio
from mutation_journal import JournalError, RestoreJournal, journal_path, repaired_loaded_module
import sys
import time
import uuid

# The backslash is built from a code point rather than written as an escape: this file is edited
# by patch scripts, and a literal \\ does not survive every pipeline that has touched it.
BS = chr(92)

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
MODULE_DIR = os.path.join(REPO, "modules", "AgentFlow")
CSPROJ = os.path.join(MODULE_DIR, "AgentFlow.csproj")
DLL = os.path.join(REPO, "build", "DesktopAICompanionPortable", "bin", "Release", "x64",
                   "modules", "agentflow", "AgentFlow.dll")
EXE = os.path.join(REPO, "build", "DesktopAICompanionPortable", "bin", "Release", "x64",
                   "DesktopAICompanion.exe")
# The marker is read from a per-run TEMP that main() creates and hands to the exe through its
# environment (Path.GetTempPath() reads TMP, then TEMP). With the fixed name under the shared per-user
# %TEMP%, a gate in another checkout running --module-selftest=agentflow could overwrite this harness's
# verdict between the exe's write and the read, or read this harness's MUTANT verdict as its own
# (F418). All three are set in main().
RUN_TEMP = None
MARKER = None
CHILD_ENV = None
# The on-disk restore record (tests/mutation_journal.py, N-bd-w6-tests-harness-1-01), set in main() like RUN_TEMP. A
# hard kill runs no finally, so restore() alone left the mutant in the tree with its original text only in the dead
# process's memory; the shard controller's git diff noticed, a direct --only run did not. None when score() is driven by
# a unit test, so a test never touches the record of a real run going on in the same tree.
JOURNAL = None

SPLITTER = os.path.join(MODULE_DIR, "CommandSplitter.cs")
RULES = os.path.join(MODULE_DIR, "PermissionRules.cs")
DETECTOR = os.path.join(MODULE_DIR, "BlockedDetector.cs")
BUDGET = os.path.join(MODULE_DIR, "NotifyBudget.cs")
MODULE = os.path.join(MODULE_DIR, "AgentFlowModule.cs")
READER = os.path.join(MODULE_DIR, "TranscriptReader.cs")
CDP = os.path.join(MODULE_DIR, "CdpApprover.cs")
PROMPTOPTS = os.path.join(MODULE_DIR, "PromptOptions.cs")
BUDGETPRESS = os.path.join(MODULE_DIR, "PressBudget.cs")
PANE = os.path.join(MODULE_DIR, "AgentFlowPane.cs")
DOT = os.path.join(MODULE_DIR, "StatusDot.cs")
MODE = os.path.join(MODULE_DIR, "AgentMode.cs")
QUIPS = os.path.join(MODULE_DIR, "Quips.cs")
FEED = os.path.join(MODULE_DIR, "ApprovalFeed.cs")
PETANIM = os.path.join(MODULE_DIR, "PetAnimations.cs")
VSCODE = os.path.join(MODULE_DIR, "VsCodeSetup.cs")
RULELOADER = os.path.join(MODULE_DIR, "RuleLoader.cs")
CURSOR = os.path.join(MODULE_DIR, "TranscriptCursor.cs")
SESSIONLIMIT = os.path.join(MODULE_DIR, "SessionLimit.cs")
SESSIONLIMIT_MODULE = os.path.join(MODULE_DIR, "AgentFlowModule.SessionLimit.cs")
STATUS = os.path.join(MODULE_DIR, "AgentFlowModule.Status.cs")
CODEXLIMIT = os.path.join(MODULE_DIR, "CodexLimit.cs")
FOCUS = os.path.join(MODULE_DIR, "FocusHold.cs")
CDPGUARD = os.path.join(MODULE_DIR, "CdpGuard.cs")
FAKECDP = os.path.join(MODULE_DIR, "FakeCdpServer.cs")
JSONC = os.path.join(MODULE_DIR, "JsoncPortReader.cs")

TARGETS = (SPLITTER, RULES, DETECTOR, BUDGET, MODULE, READER, CDP, PROMPTOPTS, BUDGETPRESS,
           DOT, MODE, QUIPS, FEED, PETANIM, PANE, VSCODE, RULELOADER, CURSOR,
           SESSIONLIMIT, SESSIONLIMIT_MODULE, STATUS, CODEXLIMIT, FOCUS, CDPGUARD, FAKECDP, JSONC)

# (name, file, find, replace, expected fragment of the assertion that must fail)
CASES = (
    (
        "bare & no longer checks for a redirection",
        SPLITTER,
        "                    else if (mode != ShellPowerShell && ch == '&' && IsBashAmpersandSeparator(text, i))\n                        length = 1;",
        "                    else if (mode != ShellPowerShell && ch == '&')\n                        length = 1;",
        "2>&1 is a redirection",
    ),
    (
        "heredoc bodies are no longer masked",
        SPLITTER,
        "            string text = mode == ShellPowerShell ? raw : MaskHeredocBodies(raw);",
        "            string text = raw;",
        "heredoc body is never segmented",
    ),
    (
        "quotes no longer suppress a separator",
        SPLITTER,
        "                if (ch == '\\'')\n                {\n                    quote = \"single\";",
        "                if (false)\n                {\n                    quote = \"single\";",
        "; inside single quotes does not split",
    ),
    (
        "grouping depth is ignored",
        SPLITTER,
        "                if (depth == 0)\n                {\n                    int length = 0;",
        "                if (true)\n                {\n                    int length = 0;",
        "$() substitution is not segmented",
    ),
    (
        "the Tool(cmd:*) spelling is not normalized",
        RULES,
        '            if (!inner.EndsWith(":*", StringComparison.Ordinal)) return text;\n            return tool + "(" + inner.Substring(0, inner.Length - 2) + " *)";',
        '            if (!inner.EndsWith(":*", StringComparison.Ordinal)) return text;\n            return text;',
        "Tool(cmd:*) is the same rule",
    ),
    (
        "the bare-command allowance ignores extra wildcards",
        RULES,
        "                if (CommandTools.Contains(tool) && wildcards == 1\n                    && inner.EndsWith(\" *\", StringComparison.Ordinal))",
        "                if (CommandTools.Contains(tool)\n                    && inner.EndsWith(\" *\", StringComparison.Ordinal))",
        "second wildcard removes the bare-command allowance",
    ),
    (
        # Re-pointed 2026-09-29 (lane fix/agentflow): F051 made Evaluate normalise the permission once
        # and call RuleMatchesNormalized(rule, target), so the old `RuleMatches(rule, permission)`
        # pattern matched nothing and the whole run reported this case NO-OP -- the silent loss of
        # coverage the release checklist warns about, found by running the harness whole.
        "allow is evaluated before ask",
        RULES,
        "            foreach (string rule in rules.Ask)\n                if (RuleMatchesNormalized(rule, target)) return RuleVerdict.WouldPrompt;\n            foreach (string rule in rules.Allow)\n                if (RuleMatchesNormalized(rule, target)) return RuleVerdict.WouldAllow;",
        "            foreach (string rule in rules.Allow)\n                if (RuleMatchesNormalized(rule, target)) return RuleVerdict.WouldAllow;\n            foreach (string rule in rules.Ask)\n                if (RuleMatchesNormalized(rule, target)) return RuleVerdict.WouldPrompt;",
        "ask rule beats an allow rule",
    ),
    (
        "a chain's most restrictive part no longer wins",
        RULES,
        "            if (sawDeny) return RuleVerdict.WouldDeny;\n            if (sawPrompt) return RuleVerdict.WouldPrompt;\n            if (sawAllow) return RuleVerdict.WouldAllow;",
        "            if (sawDeny) return RuleVerdict.WouldDeny;\n            if (sawAllow) return RuleVerdict.WouldAllow;\n            if (sawPrompt) return RuleVerdict.WouldPrompt;",
        "most restrictive part of a chain wins",
    ),
    (
        "no mode stands down at all",
        DETECTOR,
        '            if (!string.Equals(mode, ModeDefault, StringComparison.OrdinalIgnoreCase))',
        '            if (string.Equals(mode, "never-matches-anything", StringComparison.OrdinalIgnoreCase))',
        "auto mode stands down",
    ),
    # The defect found on real data: keying the stand-down on `auto` alone let an acceptEdits
    # session fire. This mutation reinstates exactly that bug.
    (
        "REGRESSION: stand down for auto only, as it used to",
        DETECTOR,
        '            if (!string.Equals(mode, ModeDefault, StringComparison.OrdinalIgnoreCase))',
        '            if (string.Equals(mode, "auto", StringComparison.OrdinalIgnoreCase))',
        "'acceptEdits' mode stands down",
    ),
    # The other real-data defect: a call the rules cannot address reported as would-prompt,
    # which made every long-running Agent subagent look like a blocked prompt.
    (
        "REGRESSION: judge a call with no addressable argument",
        RULES,
        '                if (string.IsNullOrEmpty(argument)) return RuleVerdict.Undecidable;',
        '                if (false) return RuleVerdict.Undecidable;',
        "a call the rules cannot address is NOT reported as blocked",
    ),
    (
        "an allowed call is reported as blocked",
        DETECTOR,
        "            if (detection.Verdict == RuleVerdict.WouldAllow)",
        "            if (false)",
        "stalled but allowed is SLOW",
    ),
    (
        "the one-shot per prompt is removed",
        BUDGET,
        "            if (_announced.Contains(key))",
        "            if (false)",
        "same prompt never speaks twice",
    ),
    (
        "the cooldown is removed",
        BUDGET,
        "            if (_lastNotifyUtc != DateTime.MinValue\n                && (nowUtc - _lastNotifyUtc).TotalSeconds < _cooldownSeconds)",
        "            if (false)",
        "different session is still held by the cooldown",
    ),
    (
        "the death-loop guard never pauses",
        BUDGET,
        "                _pausedUntilUtc = nowUtc.AddSeconds(_pauseSeconds);",
        "                _pausedUntilUtc = nowUtc;",
        "death-loop guard closes at the per-window cap",
    ),
    (
        "PRIVACY: the command text reaches the spoken line",
        DETECTOR,
        '            string what = string.IsNullOrEmpty(tool) ? "something" : tool;',
        '            string what = detection.Call != null ? detection.Call.Command : tool;',
        "spoken line carries no command text",
    ),
    (
        "PRIVACY: the full path reaches the spoken line",
        DETECTOR,
        "            string where = ShortProject(detection.Session != null ? detection.Session.Cwd : null);",
        "            string where = detection.Session != null ? detection.Session.Cwd : null;",
        "spoken line carries no full path",
    ),
    # The defect the real app exposed and no test had caught: notifying before a companion is
    # on screen, where the host drops the line silently and the budget spends it anyway.
    # Re-pointed 2026-09-30 (lane burn/agentflow, R-004): the three channels moved into Deliver, where the
    # host is a local, so the `_host.SpeechEnabled` patterns matched nothing and both cases went NO-OP.
    (
        "speaks with no companion on screen (the swallowed-first-notice bug)",
        MODULE,
        "            bool canSpeak = host.SpeechEnabled && AnyCompanionCanSpeak();",
        "            bool canSpeak = host.SpeechEnabled;",
        "says nothing when no companion is on screen",
    ),
    (
        "speaks while speech is switched off",
        MODULE,
        "            bool canSpeak = host.SpeechEnabled && AnyCompanionCanSpeak();",
        "            bool canSpeak = AnyCompanionCanSpeak();",
        "says nothing while speech is switched off",
    ),
    # The other half of that fix, and the half that made the bug PERMANENT rather than merely
    # late: consuming the budget for a notice nobody could have seen. Re-pointed 2026-09-30 at the
    # deferral Deliver's outcome drives (R-004).
    (
        "the budget is spent even when the notice was deferred",
        MODULE,
        '                                  + ": " + delivery.Undelivered);\n                return;',
        '                                  + ": " + delivery.Undelivered);\n                _budget.Record(speakThis, now);\n                return;',
        "held notice is still delivered once a companion appears",
    ),
    # Saving the pane used to REPLACE the budget so a changed cooldown took effect at once, which
    # discarded the announced set with it. This is that code, put back.
    (
        "saving the pane replaces the budget instead of mutating it",
        MODULE,
        "            if (_budget != null) _budget.SetCooldownSeconds(CooldownSeconds);",
        "            _budget = new NotifyBudget(CooldownSeconds, NotifyBudget.DefaultWindowSeconds,\n"
        "                                       NotifyBudget.DefaultMaxPerWindow,\n"
        "                                       NotifyBudget.DefaultPauseSeconds);",
        "saving the pane does not re-arm an announced prompt",
    ),
    # The match caches are bounded. Remove the eviction from ONE of them: the assertion has to
    # notice a single unbounded cache, not only both of them together.
    (
        "the normalized-rule cache grows without bound",
        RULES,
        "                if (NormalizedRules.Count >= MatchCacheLimit) NormalizedRules.Clear();",
        "                if (false) NormalizedRules.Clear();",
        "evict instead of growing without bound",
    ),
    (
        "the compiled-rule cache grows without bound",
        RULES,
        "                if (CompiledRules.Count >= MatchCacheLimit) CompiledRules.Clear();",
        "                if (false) CompiledRules.Clear();",
        "evict instead of growing without bound",
    ),
    # ---- the approval audit, added 2026-09-18 ------------------------------------------
    # This is the half an approval module owes the user: what it LET THROUGH. The privacy case is
    # the one that matters, because this line goes to a log SUPPORT.md tells users to attach to a
    # public issue tracker.
    # ONE mutant, TWO fragments, both required (F400): this case and "the command reaches the tally the log is
    # built from" compiled and ran the same BlockedDetector mutant twice to check two labels; the tuple asks
    # for both in one run, and the grader requires EVERY fragment, so deleting either assertion still fires.
    (
        "the approval line carries the whole command, and the tally too",
        DETECTOR,
        "                string root = RootExecutable(call);",
        "                string root = call.Command ?? RootExecutable(call);",
        # The first fragment is anchored on the WHOLE label (RA-351): "approval line carries no command
        # text" is also inside the log probe's "WITNESS the logged approval line carries no command text",
        # so with the SelfCheckApprovalLog assertion deleted the case still found its fragment there and
        # scored FIRED. Only the :3400 label starts "WITNESS the approval line".
        ("WITNESS the approval line carries no command text", "the tally the log is built from carries no command text"),
    ),
    (
        "an executable given by an absolute path keeps the path",
        DETECTOR,
        "            int slash = first.LastIndexOfAny(new[] { '/', '" + BS + BS + "' });\n"
        "            if (slash >= 0 && slash < first.Length - 1) first = first.Substring(slash + 1);",
        "            int slash = -1;\n"
        "            if (slash >= 0 && slash < first.Length - 1) first = first.Substring(slash + 1);",
        "logged as its leaf only",
    ),
    (
        "calls that would PROMPT are counted as approved too",
        DETECTOR,
        "                if (verdict != RuleVerdict.WouldAllow) continue;",
        "                if (verdict == RuleVerdict.Undecidable) continue;",
        "would prompt for is NOT counted as approved",
    ),
    (
        "every re-read counts the same approvals again",
        DETECTOR,
        "                if (alreadyCounted != null && !alreadyCounted.Add(key)) continue;",
        "                if (alreadyCounted != null) alreadyCounted.Add(key);",
        "second read of the same transcript counts nothing again",
    ),
    (
        "the completed-call list grows without bound",
        READER,
        "            if (Completed.Count > CompletedCap) Completed.RemoveAt(0);",
        "            if (false) Completed.RemoveAt(0);",
        "completed-call list is bounded",
    ),
    # The shadow verdict, which is what makes the module judgeable in auto mode. Both directions:
    # never recording it, and recording Blocked for a call the rules allow.
    (
        "the stand-down records nothing about what it skipped",
        DETECTOR,
        "                detection.WouldHaveBeen = shadow.Outcome;",
        "                detection.WouldHaveBeen = DetectionOutcome.Idle;",
        "but records that it WOULD have been flagged",
    ),
    (
        "the stand-down claims everything would have been flagged",
        DETECTOR,
        "                detection.WouldHaveBeen = shadow.Outcome;",
        "                detection.WouldHaveBeen = DetectionOutcome.Blocked;",
        "when the rules allow the call",
    ),
    # Auto-approve: the only setting in this module that PRESSES something. Five cases, and the
    # first is the one that would matter most if it ever regressed.
    (
        "auto-approve defaults ON",
        MODE,
        "        public static bool Presses(string mode) { return mode == AutoApprove; }",
        "        public static bool Presses(string mode) { return mode != Off; }",
        "auto-approve is OFF until it is asked for",
    ),
    (
        "the pane reports a constant instead of the switch it owns",
        PANE,
        "                { SettingMode, AgentMode.ToDisplay(Mode) },",
        "                { SettingMode, AgentMode.ToDisplay(AgentMode.Notify) },",
        "the pane reports what the tray just did",
    ),
    (
        "the tray shows green whatever the port is doing",
        MODULE,
        # Says "agent panel" since Codex support; this read "Claude Code panel" and so matched
        # nothing at all, which is a guard that stopped guarding without anyone being told.
        # Re-pointed 2026-10-06 (lane feature/agentflow-hosts): agentflow 1.5.0 put a comment between the
        # case label and the return and ended the first string "in VS Code", so the pattern is the return
        # statement alone now; CannotSee answering the plain "on" string is the same mutant as before.
        "                    return _portAnswering\n                        ? \"Auto-approve: on, but cannot see the agent panel in VS Code\"\n                        : \"Auto-approve: on, waiting for VS Code\";",
        "                    return \"Auto-approve: on\";",
        "on-but-unreachable is the orange state",
    ),
    (
        "the tray shows it as on while it is off",
        MODULE,
        "                if (!AutoApprove) return ApproveState.Off;",
        "                if (false) return ApproveState.Off;",
        "the tray says off, and the dot is the off one",
    ),
    (
        "pressing is listed as a peer of watching",
        MODULE,
        "                    Label = AutoApproveTrayLabel(),\n                    IconPng = StatusDot.For(AutoApproveState),\n                    Group = 1,",
        "                    Label = AutoApproveTrayLabel(),\n                    IconPng = StatusDot.For(AutoApproveState),\n                    Group = 0,",
        "in its own group",
    ),
    (
        "the toggle keeps whatever the last probe said",
        MODULE,
        "            _portAnswering = false;",
        "            if (false) _portAnswering = false;",
        "switching it on discards the last probe",
    ),
    # The approve half. These are the safety properties: everything here is a way for the
    # module to press something it should not, or to write something it should not.
    (
        "a greyed-out approve row is pressed anyway",
        MODULE,
        "            if (decision.Index < view.Disabled.Count && view.Disabled[decision.Index])",
        "            if (false)",
        "a greyed-out approve row is not pressed",
    ),
    (
        "a short disabled list is left short",
        CDP,
        # Indented as ViewFrom has it since 1.12.0, where Parse and ParseCards share the per-card read.
        "            while (view.Disabled.Count < view.Options.Count) view.Disabled.Add(false);",
        "            if (false) view.Disabled.Add(false);",
        "a short disabled list is padded",
    ),
    (
        "the refusal quotes the option text into the log",
        PROMPTOPTS,
        '                    "refused: {0} of {1} options unrecognised -- either the capture misread "',
        '                    "refused: {0} of {1} options unrecognised " + decision.UnsafeDetail + " -- either the capture misread "',
        "the refusal does not quote what it read",
    ),
    (
        "the tool name is logged however it reads",
        MODULE,
        '                if (!ok) return "an unrecognised tool";',
        '                if (!ok) return name;',
        "a tool name carrying anything else is not logged verbatim",
    ),
    (
        "the click expression quotes the label by hand",
        CDP,
        '            return JsonSerializer.Serialize(text ?? "");',
        '            return "' + BS + '"" + (text ?? "") + "' + BS + '"";',
        "an option label cannot break out of the click expression",
    ),
    # The press budget -- the death-loop guard BACKLOG.md asked for before this could press.
    # The last case is the important one: every other assertion about the budget passes just
    # as well when nothing calls it.
    (
        "the repeat cap is off by one, in the permissive direction",
        BUDGETPRESS,
        # 1.11.0 (BUG-018): the count moved from one field to one per card. Same off-by-one, against that.
        "repeat.Count >= MaxIdenticalPresses)",
        "repeat.Count > MaxIdenticalPresses)",
        "the same prompt again past the cap is refused",
    ),
    (
        "the rate cap is off by one, in the permissive direction",
        BUDGETPRESS,
        # The cap became a per-user setting in agentflow 1.4.0 and the constant went with it.
        # Same off-by-one, against the field that replaced it.
        "            if (_presses.Count >= _pressLimit)",
        "            if (_presses.Count > _pressLimit)",
        # Label follows the assertion, which was rewritten in agentflow 1.4.0 when the cap
        # became a user setting. The mutation was still being caught; it was caught by a
        # DIFFERENT assertion than this case named, which the harness reports as WRONG
        # rather than as a pass -- the distinction that makes that verdict worth having.
        "a limit the user set is the limit that applies",
    ),
    (
        "the rate window never expires, so the cap latches forever",
        BUDGETPRESS,
        "            while (_presses.Count > 0 && nowUtc - _presses[0] > Window) _presses.RemoveAt(0);",
        "            while (false) _presses.RemoveAt(0);",
        "the rate cap expires rather than latching forever",
    ),
    (
        "a prompt is identified by its tool alone",
        BUDGETPRESS,
        "            if (options != null)",
        "            if (options == null)",
        "different options are different prompts",
    ),
    (
        "the switch no longer clears a stand-down",
        BUDGETPRESS,
        "            _presses.Clear();\n            _repeats.Clear();\n            _seen.Clear();",
        "            if (false) _presses.Clear();",
        "clears a stand-down",
    ),
    (
        "nothing consults the budget before pressing",
        MODULE,
        "            if (budget != null)",
        "            if (false)",
        "Decide consults the budget before it presses anything",
    ),
    # Seeing the prompt at all. The first two reproduce the exact defect that shipped on
    # 2026-09-18 -- a reader pointed at the outer webview shell, which contains nothing but a
    # nested iframe, answering "no prompt" with a prompt plainly on screen.
    (
        "unreachable is folded back into no-prompt",
        CDP,
        "            if (string.Equals(raw, \"unreachable\", StringComparison.Ordinal))\n                return ReadOutcome.Unreachable;",
        "            if (false) return ReadOutcome.Unreachable;",
        "an unreachable panel is not reported as no prompt",
    ),
    (
        "the reader stops descending into the nested frame",
        CDP,
        "      try { if (frames[fi].contentDocument) docs.push(frames[fi].contentDocument); } catch (e) { }",
        "      try { if (false) docs.push(document); } catch (e) { }",
        "the reader descends into the nested webview frame",
    ),
    # Saying what was approved, safely. Four of the five prompt shapes name no tool, which is
    # why the first prompt ever pressed logged itself as "an unnamed tool".
    (
        "the header table is never consulted",
        MODULE,
        "                if (!header.StartsWith(known.Key, StringComparison.Ordinal)) continue;",
        "                if (true) continue;",
        "an edit prompt is named as an edit",
    ),
    (
        # The pattern moved in 1.4.4 when the matcher was extracted, and this case went
        # NO-OP -- it reported neither FIRED nor SURVIVED, so the privacy guard it exists
        # to prove simply stopped being proved. A NO-OP is the quiet failure of a mutation
        # harness and is why the runner prints one rather than skipping.
        "an unrecognised header is echoed into the log",
        MODULE,
        '            if (best == null) return "an unrecognised prompt";',
        "            if (best == null) return header;",
        "an unrecognised header is named, not quoted",
    ),
    (
        # 1.4.4: the shell template, which is the commonest prompt shape of all and is not
        # a table row.
        "the shell template is never recognised",
        MODULE,
        '            if (IsShellHeader(header)) return "a shell command";',
        '            if (false) return "a shell command";',
        "a shell prompt is named, not filed as unrecognised",
    ),
    (
        # The suffix anchor is what stops "Allow this glob command" being called a shell
        # command. Prefix-only is the obvious implementation and it is wrong.
        "the shell template matches on its prefix alone",
        MODULE,
        "                && normalizedHeader.EndsWith(ShellHeaderSuffix, StringComparison.Ordinal)",
        "                && true",
        "the shell template does not swallow its neighbours",
    ),
    (
        # Longest-match degraded to last-match. Survives every assertion made against the
        # REAL table, because no key in it is a prefix of another -- only the synthetic
        # collision in the self-test can catch this one, which is why that exists.
        "the header matcher takes the last match, not the longest",
        MODULE,
        "                if (known.Key.Length <= bestLength) continue;",
        "                if (false) continue;",
        "the longest matching prefix wins, whatever the row order",
    ),
    (
        "the extension filter passes a path through",
        MODULE,
        '                if (!ok) return "";',
        "                if (!ok) return extension;",
        "a SHORT value with anything but letters and digits is dropped",
    ),
    # The dot. Its whole job is to be three different colours for three different states.
    (
        "the able dot is the same colour as the off dot",
        DOT,
        "                        return _able ?? (_able = Draw(Color.FromArgb(60, 190, 90)));",
        "                        return _able ?? (_able = Draw(Color.FromArgb(215, 65, 65)));",
        "three states get three different dots",
    ),
    (
        "the dot is redrawn on every menu open",
        DOT,
        "                        return _able ?? (_able = Draw(Color.FromArgb(60, 190, 90)));",
        "                        return Draw(Color.FromArgb(60, 190, 90));",
        "the dot is cached, not redrawn on every menu open",
    ),
    (
        "green ignores whether the panel could be read",
        MODULE,
        "                return _portAnswering && _panelReadable",
        "                return _portAnswering",
        "a live port with an unreadable panel is still orange",
    ),
    # The mode migration. It runs ONCE, on someone else's machine, months from now, and it is
    # the only thing between an upgrade and a module that silently reverts to defaults.
    (
        "the migration ignores that the user had it switched off",
        MODE,
        "            if (!legacyEnabled) return Off;",
        "            if (false) return Off;",
        "a disabled 1.0.x install migrates to Off",
    ),
    (
        "the migration forgets they were auto-approving",
        MODE,
        "            return legacyAutoApprove ? AutoApprove : Notify;",
        "            return Notify;",
        "an approving install keeps approving",
    ),
    (
        "a stored mode no longer wins over the legacy booleans",
        MODE,
        "            if (IsKnown(stored)) return stored;",
        "            if (false) return stored;",
        "a stored mode is used as-is",
    ),
    (
        "auto-approve goes silent about what it refused",
        MODE,
        "            return mode == Notify || mode == AutoApprove;",
        "            return mode == Notify;",
        "auto-approve still speaks",
    ),
    # The quips.
    (
        "a quip uses a placeholder it does not declare",
        QUIPS,
        '            new Quip("Something in {project} wants a yes or a no.", true, false),',
        '            new Quip("Something in {project} wants a yes or a no.", false, false),',
        "every quip declares exactly the placeholders it uses",
    ),
    (
        "the picker repeats itself",
        QUIPS,
        "                if (!string.Equals(quip.Text, _last, StringComparison.Ordinal)) choices.Add(quip);",
        "                choices.Add(quip);",
        "it never says the same thing twice in a row",
    ),
    (
        "the picker ignores whether it knows the project",
        QUIPS,
        "                if (quip.NeedsProject && !hasProject) continue;",
        "                if (false) continue;",
        "an unknown project never leaves a hole in the sentence",
    ),
    # The approvals feed. The last case is the one that matters: it is the only thing in this
    # module that holds command text, so the assertion worth having is that the LOG still
    # does not.
    (
        "the approvals feed grows for the life of the app",
        FEED,
        "            while (_entries.Count > Cap) _entries.RemoveAt(0);",
        "            while (false) _entries.RemoveAt(0);",
        "the feed is bounded",
    ),
    (
        "the feed shows the oldest approval first",
        FEED,
        "            copy.Reverse();",
        "            if (false) copy.Reverse();",
        "the newest approval is first",
    ),
    (
        "a pasted script is not flattened onto one row",
        FEED,
        "            string flat = command.Replace('\\r', ' ').Replace('\\n', ' ').Replace('\\t', ' ');",
        "            string flat = command;",
        "a multi-line command is flattened to one row",
    ),
    (
        "a very long command is not capped",
        FEED,
        '            if (flat.Length <= Max) return flat;',
        "            return flat;",
        "a very long command is capped",
    ),
    # Reading a pet's own animations. The last case is the defect this replaces.
    (
        "a duplicated animation is listed twice",
        PETANIM,
        "                    if (!seen.Add(name)) continue;",
        "                    seen.Add(name);",
        "a duplicated animation is offered once, not twice",
    ),
    (
        "an empty animation name is offered as a blank row",
        PETANIM,
        "                    if (name.Length == 0) continue;",
        "                    if (false) continue;",
        "an empty name is legal XML and is skipped anyway",
    ),
    (
        "the chosen animation is not tried first",
        PETANIM,
        '            if (!string.IsNullOrEmpty(animation) && animation != AnyPet) list.Add(animation);',
        "            if (false) list.Add(animation);",
        "the chosen animation is tried first",
    ),
    (
        "the any-pet list goes back to the one-pet animation",
        PETANIM,
        '            get { return new[] { "walk", "sit", "turn", "stand", "jump", "run" }; }',
        '            get { return new[] { "boing", "jump", "run" }; }',
        "the any-pet list no longer leads with a one-pet animation",
    ),
    # The three notify channels. They used to be one, so the mutations that matter are the
    # ones that re-couple them.
    (
        "speech fires whether or not it was asked for",
        MODULE,
        # Re-pointed 2026-11-06 (lane burndown/agentflow-1, N-audit-1106-006): the mode is read once into speaksInMode.
        "            bool wantsSpeech = NotifySpeakOn && speaksInMode;",
        "            bool wantsSpeech = true;",
        "a chime with no chatter is possible",
    ),
    (
        # Re-pointed 2026-09-30 (lane burn/agentflow, R-004): the chime is asked for inside Deliver and its
        # answer kept, so the gate is `if (wantsSound)` around a try.
        "the sound fires whether or not it was asked for",
        MODULE,
        "            if (wantsSound)\n            {\n                try { result.Chimed = host.PlayNotificationSound(Info.Id); }",
        "            if (wantsSound || !wantsSound)\n            {\n                try { result.Chimed = host.PlayNotificationSound(Info.Id); }",
        "speech alone speaks and makes no sound",
    ),
    (
        "the animation call site goes back to the hardcoded list",
        MODULE,
        # Moved into PlayChosenAnimation when per-pet playback landed, losing four spaces of
        # indent, and Candidates() no longer takes a pet. `if (_host == null)` rather than
        # `if (false)`: the latter is unreachable code, which this tree compiles as an error.
        '            var candidates = new List<string>(PetAnimations.Candidates(',
        '            var candidates = new List<string> { "boing", "jump", "run" }; if (_host == null) _ = new List<string>(PetAnimations.Candidates(',
        "the animation played is not the one-pet list any more",
    ),
    (
        # Kept as it stands, checked 2026-09-30 by lane fix/followups: the whole run scored this case WRONG
        # for a day after N-host-03 folded the log-path arithmetic into the containment WITNESSes, whose
        # labels said containment while the arithmetic was what failed. SelfCheckRevealPath asserts the
        # arithmetic under its own labels again, this one among them, so the expectation below is unchanged.
        "the log path goes up one level instead of two",
        PANE,
        "                return System.IO.Path.Combine(modules.Parent.FullName, " + chr(34) + "diagnostics.log" + chr(34) + ");",
        "                return System.IO.Path.Combine(modules.FullName, " + chr(34) + "diagnostics.log" + chr(34) + ");",
        "the log is found under an INSTALLED data root",
    ),
    # The audit findings. Each of these SHIPPED, green, before an audit found it.
    (
        "Audio is not declared, so the sound channel is dead in the real host",
        MODULE,
        "                          | ModulePermissions.Audio,",
        "                          ,",
        "it only works because Audio is declared",
    ),
    (
        "the watching tray row writes the retired boolean again",
        MODULE,
        '            string next = enabled ? AgentMode.Notify : AgentMode.Off;',
        '            string next = AgentMode.Notify;',
        "turning watching off from the tray actually stops it",
    ),
    (
        "Log mode speaks, so it is identical to Notify",
        MODULE,
        # Re-pointed 2026-11-06 (lane burndown/agentflow-1, N-audit-1106-006): the mode is read once into speaksInMode.
        "            bool wantsSpeech = NotifySpeakOn && speaksInMode;",
        "            bool wantsSpeech = NotifySpeakOn;",
        "Log is the quiet one, and says nothing out loud",
    ),
    # "Yes, allow ... for all projects". Misclassifying this made the module refuse EVERY bash
    # prompt as ambiguous, and pressing it writes a rule that outlives the session.
    (
        "a for-all-projects row reads as approve-once again",
        PROMPTOPTS,
        "            OptionKind rule = RuleGrantKind(observed);",
        "            OptionKind rule = OptionKind.Unknown;",
        "a for-all-projects row is NOT an approve-once row",
    ),
    (
        "the for-all-projects row is pressed without being asked for",
        PROMPTOPTS,
        "            if (preferAllProjects && allProjects.Count == 1)",
        "            if (allProjects.Count == 1)",
        "by default it presses the one-call row",
    ),
    (
        "the setting unlocks every rule destination, not just all-projects",
        PROMPTOPTS,
        '                return destination == AllProjectsSuffix',
        '                return true',
        "the other rule destinations stay unpressable",
    ),
    (
        "saving a rule for all projects defaults ON",
        MODULE,
        "            get { return _settings != null && _settings.GetBool(SettingApproveAllProjects, false); }",
        "            get { return _settings == null || _settings.GetBool(SettingApproveAllProjects, true); }",
        "saving a rule for all projects is OFF until asked for",
    ),
    (
        "the destination is SEARCHED for instead of anchored at the end",
        PROMPTOPTS,
        "                if (!normalized.EndsWith(destination, StringComparison.Ordinal)) continue;",
        "                if (normalized.IndexOf(destination, StringComparison.Ordinal) < 0) continue;",
        "the phrase inside the command does not make it all-projects",
    ),
    (
        # v1.2.4 field report: the animation dropdown showed the generic seven for a pet that
        # has its own list, and the only cure was changing the pet and changing it back. The
        # memo was caching a FALLBACK, and the fallback is taken on every launch because Pets()
        # returns null for the whole of Init. Caching it pinned the wrong answer under the right
        # key for the life of the pane.
        "a failed animation lookup is cached and so stays failed",
        PANE,
        "            if (authoritative)\n"
        "            {\n"
        "                _choicesPet = key;\n"
        "                _choicesCache = computed;\n"
        "            }",
        "            {\n"
        "                _choicesPet = key;\n"
        "                _choicesCache = computed;\n"
        "            }",
        "a lookup that could not succeed is not cached",
    ),
    (
        # v1.2.4 field report: "agentflow pet does not see pearl". Installed pets were offered
        # ONLY when nothing was on screen, so a pet the owner owns but has not spawned could not
        # be chosen at all.
        "installed pets are hidden whenever any pet is on screen",
        PANE,
        "            Dictionary<string, string> rows = PetRowMap(installed);\n"
        "            foreach (CompanionTypeInfo type in installed)\n"
        "            {\n"
        "                string display = RowOf(type, rows);",
        "            Dictionary<string, string> rows = PetRowMap(installed);\n"
        "            if (choices.Count == 1)\n"
        "            foreach (CompanionTypeInfo type in installed)\n"
        "            {\n"
        "                string display = RowOf(type, rows);",
        "an installed pet that is NOT on screen can still be chosen",
    ),
    # ---- 2026-09-29 audit campaign: each lane adds its cases directly under its own anchor so parallel
    # branches do not touch the same lines. Comments inside the literal are fine for Python.
    # ---- lane fix/gates ----
    (
        # F039: the run used to be an && chain compared against a COUNT of SelfCheck* methods, which a
        # deleted group did not move. Set equality between what is wired and what is declared names it.
        "a SelfCheck group is dropped from the wired run",
        MODULE,
        "                        SelfCheckSplitter,\n                        SelfCheckRules,\n",
        "                        SelfCheckRules,\n",
        "every SelfCheck group declared on this type is wired",
    ),
    (
        # F040: the blind arm had no executing coverage. Report a read that yielded no options as if
        # nothing were on screen, and the WIRE cases that drive a 'blind' target through Sweep fail.
        "a blind card is no longer reported through sawBlind",
        CDP,
        "            sawBlind = sawUnreadableCard;",
        "            sawBlind = false;",
        "card is reported through sawBlind and presses nothing",
    ),
    (
        # F040, the other half: the spoken note must name the AGENT whose card could not be read.
        # Re-pointed 2026-09-30 by lane burn/agentflow: RA-047 moved the sentence into BlindNote(agent),
        # and the whole harness reported this case NO-OP against the moved line.
        "the blind note stops naming the Codex agent",
        CDP,
        "            return \"a \" + (agent == AgentCodex ? \"Codex\" : \"Claude Code\")",
        "            return \"a \" + \"Claude Code\"",
        "WIRE the blind note names the Codex agent",
    ),
    (
        # F391: the strings tests/difftest-prompt-options.py listed without an expectation are now
        # asserted in the self-test. Drop the ')' list-chrome form from the normaliser and the "1) Yes,
        # and don't ask again" assertion is the one that notices.
        "list chrome no longer strips a numbered ')' prefix",
        PROMPTOPTS,
        "            new Regex(@\"^\\s*(?:[>❯▶*\\-]\\s*)?(?:\\(?\\d{1,2}[.)\\]]\\s*)?\", RegexOptions.Compiled);",
        "            new Regex(@\"^\\s*(?:[>❯▶*\\-]\\s*)?(?:\\(?\\d{1,2}[.\\]]\\s*)?\", RegexOptions.Compiled);",
        "a numbered prefix with a parenthesis is list chrome",
    ),
    # ---- lane fix/agentflow ----
    (
        # F061: FixDanglingComma found the dangling comma in comment-STRIPPED text and mapped it back
        # by counting commas, which a comma inside a comment throws off by one. Put the stripped text
        # back and the stock file with the key appended LAST loses the wrong comma again.
        # Re-pointed 2026-09-30 by lane burn/agentflow: RA-052's splice takes the LAST member's preceding
        # comma itself, so the key-last fixture no longer reaches FixDanglingComma and this SURVIVED the
        # whole harness. The backstop has its own fixture now, a dangling comma below a comment with commas.
        "the dangling comma is located in comment-stripped text again",
        VSCODE,
        "            string blanked = BlankLineComments(text);\n            int close = blanked.LastIndexOf('}');",
        "            string blanked = StripLineComments(text);\n            int close = blanked.LastIndexOf('}');",
        "the dangling-comma backstop removes exactly the dangling comma",
    ),
    (
        # F061, the brace half: a `{` in the header comment used to shift the brace count.
        "the top-level brace is located in comment-stripped text again",
        VSCODE,
        "            return BlankLineComments(text).IndexOf('{');",
        "            return StripLineComments(text).IndexOf('{');",
        "a brace inside a header comment does not misplace the inserted key",
    ),
    (
        # F060: the value-end scan used to run to the first comma, newline or brace, so a trailing
        # comment on a LAST member (no comma) was swallowed into the replaced span.
        "the value scan runs to the newline again, swallowing a trailing comment",
        VSCODE,
        "            while (end < blanked.Length && !char.IsWhiteSpace(blanked[end])\n                   && blanked[end] != ',' && blanked[end] != '}') end++;",
        "            while (end < blanked.Length && blanked[end] != '\\n'\n                   && blanked[end] != ',' && blanked[end] != '}') end++;",
        "Enable on a last member with a trailing comment keeps the comment",
    ),
    (
        # F043: the Codex stand-down allow-listed on-request alone, so untrusted sessions -- which ask
        # before every non-trusted command -- were never flagged. Shrink the list back to one.
        "the Codex asking policies shrink back to on-request alone",
        DETECTOR,
        '        public static readonly string[] CodexAskingPolicies = { CodexOnRequest, "untrusted", "on-failure" };',
        '        public static readonly string[] CodexAskingPolicies = { CodexOnRequest };',
        "an untrusted session over the threshold reads as BLOCKED",
    ),
    (
        # F043, the wording half: an unmeasured policy must not be described as one that never asks.
        "an unmeasured Codex policy is described as never asking again",
        DETECTOR,
        '                        detection.Reason = "codex " + mode + ": this approval policy has not been "\n                                           + "measured, so it is not acted on";',
        '                        detection.Reason = "codex " + mode + ": this session never stops to ask, so "\n                                           + "nothing here is waiting on you";',
        "UNMEASURED rather than that the session cannot ask",
    ),
    (
        # F053: project-scope rules were never read. Hand every session the home tiers alone again.
        "project-scope rule files are ignored again",
        MODULE,
        "                RuleSet forSession = agent == TranscriptReader.AgentCodex\n                    ? rules\n                    : RuleLoader.WithProjectRules(rules, session.Cwd,\n                                                  sessions != null ? sessions.Rules : null);",
        "                RuleSet forSession = rules;",
        "a call allowed only by a PROJECT rule reads as slow, not blocked",
    ),
    (
        # F055: the stat key stops matching, so every tick re-parses every file as it used to.
        "the rule cache re-parses unchanged files every tick",
        RULELOADER,
        "            if (_files.TryGetValue(path, out entry) && entry.Exists == exists\n                && entry.WrittenUtc == written && entry.Length == length)\n                return entry;",
        "            if (_files.TryGetValue(path, out entry) && entry.Exists == exists && false\n                && entry.WrittenUtc == written && entry.Length == length)\n                return entry;",
        "a second tick over unchanged settings files parses nothing",
    ),
    (
        # F031: the no-rule-files note was emitted for a Codex-only watcher, which never reads them.
        "the no-rule-files note ignores whether Claude is watched",
        MODULE,
        "            if (sources == 0 && watchClaude && resetNotes != null) resetNotes.Add(NoRuleFilesNote);",
        "            if (sources == 0 && resetNotes != null) resetNotes.Add(NoRuleFilesNote);",
        "a Codex-only watcher is not told about Claude's rule files",
    ),
    (
        # F051: the permission string went through the CACHED normaliser and became a key, one per
        # distinct command. Put that back and forty distinct commands grow the cache by forty.
        "the permission string is cached as a rule again",
        RULES,
        "            string target = NormalizeRuleUncached(permission ?? string.Empty);",
        "            string target = NormalizeRule(permission ?? string.Empty);",
        "none of forty distinct commands becomes a key of the rule cache",
    ),
    (
        # F059: one denied directory used to end the enumeration with nothing more yielded, which for
        # a folder directly under the root was the WHOLE root. Give up on the walk at the denied
        # folder again. (Clearing the pending stack instead SURVIVED: the stack pops in reverse
        # listing order, so the denied folder, sorting first, is popped last, after every other
        # folder has already been listed -- a mutation that changes nothing is not a mutation.)
        "a denied folder ends the transcript walk again",
        READER,
        "                catch (UnauthorizedAccessException) { inaccessible++; }\n                catch (IOException) { }   // removed between listing its parent and listing it: nothing to miss",
        "                catch (UnauthorizedAccessException) { inaccessible++; return new List<string>(); }\n                catch (IOException) { }   // removed between listing its parent and listing it: nothing to miss",
        "the transcripts in every OTHER folder are still found",
    ),
    (
        # F059, the saying half: a denied folder must be COUNTED, or the note is never emitted.
        "a denied folder is skipped without being counted",
        READER,
        "                catch (UnauthorizedAccessException) { inaccessible++; }",
        "                catch (UnauthorizedAccessException) { }",
        "one denied folder is counted and SAID, not swallowed",
    ),
    (
        # N-agentflow-02: the skip used to test only the immediate parent. Skip by name at the
        # point of descent no more; test the parent of each FILE instead, as it used to.
        "the subagents skip tests the immediate parent only again",
        READER,
        "                            if (!string.IsNullOrEmpty(skipDirectoryName)\n                                && string.Equals(child.Name, skipDirectoryName,\n                                                 StringComparison.OrdinalIgnoreCase))\n                                continue;   // a blocked SUBAGENT is not a prompt the user can answer\n                            pending.Push(child);\n                            continue;",
        "                            pending.Push(child);\n                            continue;",
        "the workflow journal under subagents is not a session, at any depth",
    ),
    (
        # F058: hand out every completion the resumed cursor folded, floor or no floor, and the
        # session back from lunch is tallied from byte zero again.
        "a resumed cursor hands out completions below the tally floor",
        CURSOR,
        "            foreach (OutstandingCall call in _state.CompletedSinceSnapshot)\n                if (call.CompletedAtByte > _tallyFloor) session.NoteCompleted(call);",
        "            foreach (OutstandingCall call in _state.CompletedSinceSnapshot)\n                session.NoteCompleted(call);",
        "a resumed session tallies only what was appended, not its history",
    ),
    (
        # F058, the identity half: resume the tally without the head, and a different file under the
        # same name is under-counted because the stale floor is never cleared.
        "a resumed cursor forgets the head that tells a replaced file apart",
        CURSOR,
        "            _tallyFloor = retired.Offset;\n            _createdUtc = retired.CreatedUtc;\n            _head = retired.Head;",
        "            _tallyFloor = retired.Offset;\n            _createdUtc = retired.CreatedUtc;",
        "a different file under the same name clears the floor and is tallied whole",
    ),
    (
        # F057: the byte-level fold is what the cursor runs now. Fold every record as Codex and the
        # Claude fixture yields nothing, so the fold equivalence fails.
        "the byte-level fold dispatches every record to the Codex fold",
        READER,
        "                    if (agent == AgentCodex) FoldCodexRecord(record, state);\n                    else FoldClaudeRecord(record, state);\n                    return true;",
        "                    FoldCodexRecord(record, state);\n                    return true;",
        "folding in two reads equals one whole-file parse",
    ),
    (
        # N-agentflow-03: the scan-equivalence fixture wrote `C:\work` into the JSON, which is not a
        # JSON escape, so its tool_use records never parsed. Put the broken escape back.
        "the scan-equivalence fixture carries an invalid JSON escape again",
        MODULE,
        # The s2 record, which is the one that supplies the OUTSTANDING call the witness asserts on.
        '{\\"cwd\\":\\"C:\\\\\\\\work\\",\\"message\\":{\\"content\\":[{\\"type\\":\\"tool_use\\",\\"id\\":\\"s2\\"',
        '{\\"cwd\\":\\"C:\\\\work\\",\\"message\\":{\\"content\\":[{\\"type\\":\\"tool_use\\",\\"id\\":\\"s2\\"',
        "the fixture's outstanding call and its cwd really folded",
    ),
    (
        # F059 / F031: a state note reported on every tick was written on every tick until the
        # dedupe existed; take the dedupe out.
        "a state note is written on every tick again",
        MODULE,
        "                        statesNow.Add(scanNote);\n                        if (_saidStateNotes.Contains(scanNote)) continue;",
        "                        statesNow.Add(scanNote);",
        "a state note reported on three ticks is written once",
    ),
    (
        # F029: the repeat guard covered confirmed presses too, so N same-shape clicks left one line.
        "the approval log dedupes confirmed presses again",
        MODULE,
        "            if (!pressed && string.Equals(note, _lastApprovalNote, StringComparison.Ordinal)) return;",
        "            if (string.Equals(note, _lastApprovalNote, StringComparison.Ordinal)) return;",
        "two identical confirmed presses on consecutive ticks are two log lines",
    ),
    (
        # F032: the no-tool-calls arm bypassed Explain and logged every tick.
        "a transcript with no tool calls is logged on every tick again",
        MODULE,
        "                    Explain(detection, \"no tool calls yet in session \" + Short(detection.Session)",
        "                    Log(\"no tool calls yet in session \" + Short(detection.Session)",
        "a live transcript with no tool calls is explained once, not once per tick",
    ),
    (
        # F033: "held back a notice" had no repeat guard.
        "a held-back notice is logged on every tick again",
        MODULE,
        "                if (!string.Equals(heldBack, _lastHeldBack, StringComparison.Ordinal))\n                {\n                    _lastHeldBack = heldBack;\n                    Log(heldBack);\n                }",
        "                {\n                    _lastHeldBack = heldBack;\n                    Log(heldBack);\n                }",
        "a notice held back on three consecutive ticks is logged once",
    ),
    (
        # N-agentflow-04: Apply stopped at the first blocked detection, announced or not.
        "the first blocked session keeps the floor after it was announced",
        MODULE,
        "            if (unannounced != null) speakThis = unannounced;",
        "            if (unannounced != null && speakThis == null) speakThis = unannounced;",
        "a second session that blocks while the first still stands IS announced",
    ),
    (
        # F034: "signalled about" was written with every channel off. Re-pointed 2026-09-30 (lane
        # burn/agentflow, R-004) at the verb's condition, since `delivered` is Deliver's outcome now.
        "the notice log claims a signal with every channel off again",
        MODULE,
        "                        : (delivery.Delivered || !speakingMode) ? \"signalled about \"",
        "                        : (delivery.Delivered || !delivery.Delivered || !speakingMode) ? \"signalled about \"",
        "the log does not claim it signalled anyone",
    ),
    (
        # F026: the in-flight press stops following the switch.
        "the in-flight press gate ignores the switch again",
        MODULE,
        "            return _pressArmed && !_shuttingDown && _host != null;",
        "            return _host != null;",
        "switching it off from the tray disarms a press already in flight",
    ),
    (
        # F026, the other half: Decide stops asking. `false &&` rather than `if (false)`: the latter
        # makes the return unreachable, which this tree compiles as an error.
        "Decide no longer takes a last look at the switch",
        MODULE,
        "            if (stillArmed != null && !stillArmed())",
        "            if (false && stillArmed != null && !stillArmed())",
        "a prompt whose switch moved during the sweep is stood down before the click",
    ),
    (
        # F028: the limit written from the UI thread loses its memory semantics.
        "the press limit is a plain int again",
        BUDGETPRESS,
        "        private volatile int _pressLimit = DefaultPressLimit;",
        "        private int _pressLimit = DefaultPressLimit;",
        "the press limit is a volatile int",
    ),
    (
        # F037: the first self-test instance is unseeded again, so its Init starts a real scan.
        # Re-pointed 2026-09-30 by lane burn/agentflow: since RA-036 Init scans only under a UI context,
        # so an unseeded first instance no longer scans under --module-selftest and this SURVIVED the
        # whole harness; the check asserts the seed beside the flag now.
        "the first self-test instance starts a background scan again",
        MODULE,
        "                    host.SettingsFor(\"agentflow\").Set(SettingMode, AgentMode.Off);   // no scan at Init (F037)\n                    var module = new AgentFlowModule();",
        "                    var module = new AgentFlowModule();",
        "the first self-test instance is seeded Off and never started a background scan",
    ),
    (
        # F044: the target list was fetched once per agent. Fetch it a second time again.
        "the sweep fetches /json/list twice again",
        CDP,
        # Re-pointed in the step 11 merge (master 1003063b rewrote the sweep: an out targetsComplete and a
        # braced empty-list block). Same intent: a second fetch, trimmed back so only the request count moves.
        "            List<KeyValuePair<string, string>> work = AgentTargets(port, timeoutMs, out targetsComplete);\n            if (work.Count == 0)\n",
        "            List<KeyValuePair<string, string>> work = AgentTargets(port, timeoutMs, out targetsComplete);\n            work.AddRange(AgentTargets(port, timeoutMs, out targetsComplete)); work.RemoveRange(work.Count / 2, work.Count / 2);\n            if (work.Count == 0)\n",
        "one sweep fetches /json/list ONCE, not once per agent",
    ),
    (
        # F046: a fresh receive buffer per message again, through the counted path.
        "a receive buffer is allocated per message again",
        CDP,
        "                        .ReceiveAsync(new ArraySegment<byte>(_receiveBuffer), _cancel.Token)",
        "                        .ReceiveAsync(new ArraySegment<byte>(NewReceiveBuffer()), _cancel.Token)",
        "one sweep allocates ONE set of receive buffers, not one per message",
    ),
    (
        # F042: the per-load memo of the installed pets is bypassed, so a build asks several times.
        "the pane asks the host for the installed pets on every call again",
        PANE,
        "            return _installedForLoad ?? FetchInstalledPets();",
        "            return FetchInstalledPets();",
        "one pane build asks for the installed pets ONCE",
    ),
    # ---- lane fix/followups ----
    (
        # N-host-03: the data-folder button asks for the app's log two levels up again, the shape the host's
        # PermittedRevealRoot refused on every machine. The self-check pins containment in the module's
        # own storage, so the old answer fails it.
        "the data-folder button asks for the app's log two levels up again",
        PANE,
        '            return System.IO.Path.Combine(storage.DataDirectory, "settings.json");',
        '            return LogPathFrom(storage);',
        "the reveal path stays inside this module's own storage",
    ),
    # ---- lane burn/agentflow ----
    # RA-047: the sweep broke out on the first non-null note, and a refusal is a note, so a standing prompt
    # the module refuses on the first-listed webview ended every sweep there and a pressable prompt on the
    # next webview was never reached. Put the read-not-press break back.
    (
        # Since 1.12.0 each card goes through HandleCard, so the break is put back where the target loop is: out
        # of it after the first panel whose prompt was read, pressed or not.
        "burn: the sweep breaks on the first prompt READ again",
        CDP,
        "                            if (followQueue && FollowsQueue(agent))\n",
        "                            if (views.Count > 0) break;\n                            if (followQueue && FollowsQueue(agent))\n",
        "a refused prompt on the first webview does not starve the second",
    ),
    (
        # RA-047, the log half: every refusal read reaches the one returned note, not only the first.
        "burn: the sweep returns the first refusal alone, dropping the rest",
        CDP,
        "            if (note != null) refusals.Add(note);",
        "            if (note != null && refusals.Count == 0) refusals.Add(note);",
        "both refusals reach the one returned note",
    ),
    (
        # RA-021: the pass records a prompt it left alone, which is what the screen announcement is built from.
        "burn: the pass drops an unpressed prompt from the announcement",
        MODULE,
        # The pattern stopped matching when 1.9.1 put the Settling test on this line, and the case printed NO-OP
        # in every full run since; brought to the line as it reads (1.11.0), with the same break.
        "                if (pressed) PressedAny = true;\n"
        "                // A card still settling is not announced YET (BUG-017): the next sweep reads it again, and it\n"
        "                // is said then if it is still unpressed. The note still goes to the log, so nothing is hidden.\n"
        "                else if (!Settling(view)) Unpressed.Add(new ScreenPrompt",
        "                if (pressed) PressedAny = true;\n"
        "                else if (pressed) Unpressed.Add(new ScreenPrompt",
        "the first-listed webview's prompt is REFUSED, not pressed",
    ),
    (
        # RA-021: the pass records that it pressed, which is what the F029 log split reads.
        "burn: the pass forgets that it pressed",
        MODULE,
        "                if (pressed) PressedAny = true;\n",
        "                if (false) PressedAny = true;\n",
        "with the switch held the same prompt is pressed and recorded as such",
    ),
    (
        # RA-047, the announcement half: several unpressed prompts announce as one notice, not as the first.
        "burn: several unpressed prompts announce only the first",
        MODULE,
        "                if (unpressed.Count == 1) return unpressed[0];",
        "                if (unpressed.Count >= 1) return unpressed[0];",
        "two unpressed prompts announce as one notice naming both subjects",
    ),
    (
        # RA-049: 1.4.0 cleared the repeat counter on every 'clicked', so a card that stays after a click --
        # the loop the guard exists for -- was re-clicked every tick with no stand-down. Put the clear back.
        "burn: a confirmed click clears the repeat counter again",
        MODULE,
        "            pressed = string.Equals(outcome, \"clicked\", StringComparison.Ordinal);\n",
        "            pressed = string.Equals(outcome, \"clicked\", StringComparison.Ordinal);\n            if (pressed && budget != null) budget.NotePromptCleared();\n",
        "a card that stays after a confirmed click stands the module down at the repeat cap",
    ),
    (
        # RA-023: the card's fingerprint is what tells two same-labelled prompts apart in the press signature.
        "burn: the press signature ignores the card's fingerprint",
        BUDGETPRESS,
        "            if (!string.IsNullOrEmpty(fingerprint)) { text.Append('\\u001F'); text.Append(fingerprint); }",
        "            if (fingerprint == null && fingerprint != null) { text.Append('\\u001F'); text.Append(fingerprint); }",
        "two prompts with the same labels and different cards are different prompts",
    ),
    (
        # RA-022: the screen one-shot keyed on agent + labels alone, so a same-labelled prompt on a new card
        # arriving within a tick was never announced.
        "burn: the screen one-shot ignores the card's fingerprint",
        MODULE,
        "                return view.Agent + \"|\" + view.Fingerprint + \"|\" + string.Join(\"|\", view.Options);",
        "                return view.Agent + \"|\" + string.Join(\"|\", view.Options);",
        "a same-labelled prompt on a different card is a different screen prompt",
    ),
    (
        # The Claude reader stops emitting the fingerprint at all; the source-text witness is what notices,
        # since the fake serves canned JSON and cannot run the JavaScript.
        "burn: the Claude reader stops fingerprinting the card",
        CDP,
        "  try { out.fp = fingerprint(cardText(c, '[class*=\"\"buttonContainer\"\"]')); } catch (e) { out.fp = ''; }",
        "  out.fp = '';",
        "both readers fingerprint the card without its buttons",
    ),
    (
        # RA-036: Init's immediate scan ran whether or not a UI thread existed to receive it, so the app's
        # convention runner scanned the developer's real transcripts beside this self-test. Put it back.
        "burn: Init starts the immediate scan with no UI context again",
        MODULE,
        "            if (_ui != null) OnTick(null, EventArgs.Empty);\n            else Log(\"no UI context at Init, so the first scan waits for the timer\");",
        "            OnTick(null, EventArgs.Empty);",
        "with no UI context Init does not start the immediate scan",
    ),
    (
        # RA-036, the other direction: the shipped host has a context and must still get its first scan at once.
        "burn: Init attempts no first tick even with a UI context",
        MODULE,
        "            if (_ui != null) OnTick(null, EventArgs.Empty);",
        "            if (_ui == null && _ui != null) OnTick(null, EventArgs.Empty);",
        "with a UI context Init attempts the first tick at once",
    ),
    (
        # RA-046: the first word was the text up to the first space, so a quoted path with a space in it was
        # cut mid-directory and a directory NAME reached the log. Put the space cut back.
        "burn: RA-046 the first word of a command is cut at its first space again",
        DETECTOR,
        "            first = FirstToken(first, powerShell, out rest);",
        "            int space = first.IndexOfAny(new[] { ' ', '\\t', '\\n', '\\r' });\n            if (space > 0) first = first.Substring(0, space);\n            rest = first;",
        "a quoted executable path with a space is logged as its leaf",
    ),
    (
        # RA-046, PowerShell: the call operator is not the executable.
        "burn: RA-046 PowerShell's call operator is logged as the executable",
        DETECTOR,
        "            if (powerShell && first == \"&\") first = FirstToken(rest, true, out rest);",
        "            if (powerShell && first == \"&&\") first = FirstToken(rest, true, out rest);",
        "PowerShell's call operator on a quoted path logs the executable",
    ),
    (
        # R-004: the chime's outcome becomes the switch again, so a refused chime is logged as a signal.
        "burn: R-004 a refused chime counts as delivered again",
        MODULE,
        "                try { result.Chimed = host.PlayNotificationSound(Info.Id); }",
        "                try { host.PlayNotificationSound(Info.Id); result.Chimed = true; }",
        "a chime the app refused is held back, not logged as a signal",
    ),
    (
        # R-004: the animation reports a pet whether or not one was there.
        "burn: R-004 an animation with no pet counts as delivered again",
        MODULE,
        "            host.PlayAnimationAll(candidates);\n            PruneCompanions();\n            return _companions.Count > 0;",
        "            host.PlayAnimationAll(candidates);\n            PruneCompanions();\n            return true;",
        "an animation with no pet on screen is held back",
    ),
    (
        # RA-025: the screen one-shot is spent before anything could carry it.
        "burn: RA-025 a screen notice nobody can hear spends the one-shot again",
        MODULE,
        "            if (delivery.Wanted && !delivery.Delivered)\n            {\n                LogScreenHeldBack(\"held back a screen notice about \"",
        "            if (false && delivery.Wanted && !delivery.Delivered)\n            {\n                LogScreenHeldBack(\"held back a screen notice about \"",
        "the same screen prompt is still announced once a companion appears",
    ),
    (
        # RA-026: the screen notice goes back to speech alone.
        "burn: RA-026 the screen notice honours speech alone again",
        MODULE,
        "            Delivery delivery = Deliver(seen.Notice ?? (\"Something is waiting for you: \" + seen.Subject + \".\"));",
        "            var delivery = new Delivery { Wanted = true }; if (NotifySpeakOn && AgentMode.Speaks(Mode) && _host.SpeechEnabled && AnyCompanionCanSpeak()) { _host.SayAll(seen.Notice ?? (\"Something is waiting for you: \" + seen.Subject + \".\")); delivery.Spoke = true; }",
        "a screen prompt chimes when the chime is on and speech is off",
    ),
    (
        # RA-048: Retain is fed the Blocked keys alone again, so a call that reads Working for a tick is re-armed.
        "burn: RA-048 Retain forgets a call whose session read Working for one tick",
        MODULE,
        "                if (detection.Session != null && detection.Session.Outstanding != null)\n                    foreach (OutstandingCall call in detection.Session.Outstanding)",
        "                if (detection.Outcome == DetectionOutcome.Blocked && detection.Session != null && detection.Session.Outstanding != null)\n                    foreach (OutstandingCall call in detection.Session.Outstanding)",
        "a call that reads Working for one tick keeps its one-shot",
    ),
    (
        # RA-028: the watch section claims coverage on the port alone again, against the tray's Able.
        "burn: RA-028 the watch section claims coverage while the panel cannot be read",
        MODULE,
        "            get { return WatchStateLine(_lastSessions, _lastStoodDown, AutoApproveState == ApproveState.Able); }",
        "            get { return WatchStateLine(_lastSessions, _lastStoodDown, _portAnswering && AutoApprove); }",
        "the watch section does not claim auto-approve covers prompts while the panel cannot be read",
    ),
    (
        # RA-029: the note drops what project rules still do.
        "burn: RA-029 the no-rule-files note says nothing about project rules again",
        MODULE,
        "            + \"only project-scope rules in a session's own folder can mark a Claude call allowed; every \"\n            + \"other stalled Claude command call is treated as a prompt, and the approvals audit records \"\n            + \"only what those project rules allow until a home file appears\";",
        "            + \"every stalled Claude command call is treated as a prompt (nothing can be recognised as allowed) \"\n            + \"and the approvals audit records nothing until one appears\";",
        "the note says what project rules still do",
    ),
    (
        # RA-027: the count of unlistable folders never reaches the notes channel the tick logs from.
        "burn: RA-027 ScanRoot drops the inaccessible-folder note",
        MODULE,
        "            if (inaccessible > 0 && resetNotes != null) resetNotes.Add(InaccessibleNote(agent, inaccessible));",
        "            if (false && inaccessible > 0 && resetNotes != null) resetNotes.Add(InaccessibleNote(agent, inaccessible));",
        "the scan SAYS a folder could not be listed",
    ),
    (
        # RA-033: an undecidable call is filed under idle again.
        "burn: RA-033 Check now files an undecidable call under idle again",
        MODULE,
        "                    case DetectionOutcome.NotDecidable: undecidable++; break;",
        "                    case DetectionOutcome.NotDecidable: idle++; break;",
        "files a slow-but-allowed call, an undecidable call and a no-calls-yet session under their own names",
    ),
    (
        # RA-030 / RA-053: a sentence names a button by hand again. Any spelling the pane does not offer
        # fails, which is what makes this stronger than a check for the three known-stale names.
        "burn: RA-030 the setup line names a button by hand again",
        MODULE,
        "                    return \"Not set up. Press \\u201c\" + EnableLabel + \"\\u201d, then restart VS Code.\";",
        "                    return \"Not set up. Press \\u201cEnable approving\\u201d, then restart VS Code.\";",
        "every button the setup line, the Enable result and Inspect's two details name is one the pane offers",
    ),
    (
        # RA-043: the press card goes back to promising one-call-only whatever the opt-ins say.
        # The pattern stops at "ticked " on purpose: AgentFlowPane.cs writes its curly quotes as the
        # CHARACTERS (its own convention; AgentFlowModule.cs writes them as \\u201c escapes), and a
        # pattern carrying either spelling of them reported NO-OP against the other -- the silent loss
        # of coverage this harness's header warns about, caught by running the case rather than by
        # reading it. Escape-free text cannot go stale that way.
        "burn: RA-043 the press card ignores the all-projects opt-in again",
        PANE,
        "            if (allProjects)\n                card += \" You have ticked ",
        "            if (false)\n                card += \" You have ticked ",
        "with 'for all projects' ticked the card stops claiming one-call-only",
    ),
    (
        # RA-044: the log note goes back to the unconditional promise.
        "burn: RA-044 the log note drops its condition again",
        PANE,
        "            return \"While diagnostic logging is on for this module (Preferences, Diagnostic log), every \"\n                   + \"press and each distinct refusal is recorded in the app's log\"",
        "            return \"Every press and refusal is recorded in the app's diagnostic log\"",
        "the log note names the condition under which the log has anything in it",
    ),
    (
        # RA-050: the reason string claims a declined one-call row whether or not the prompt had one.
        "burn: RA-050 the all-projects reason claims a declined row that was never there",
        PROMPTOPTS,
        "                    approvals.Count > 0 ? \"declined the one-call row\" : \"this prompt offered no one-call row\");\n                return decision;\n            }\n\n            // Codex's wider row",
        "                    \"declined the one-call row\");\n                return decision;\n            }\n\n            // Codex's wider row",
        "rather than claiming it declined a row that was never there",
    ),
    (
        # RA-052: Disable goes back to deleting the whole line the key sits on, which is right for
        # the pretty-printed file VS Code ships and takes the siblings with it on every other shape.
        "burn: RA-052 Disable deletes the whole line holding the port key again",
        VSCODE,
        "            string spliced = text.Substring(0, start) + text.Substring(cut);\n            return FixDanglingComma(RemoveBlankLineAt(spliced, start));",
        "            int lineStart = text.LastIndexOf('\\n', keyAt) + 1;\n            int lineEnd = text.IndexOf('\\n', keyAt);\n            if (lineEnd < 0) lineEnd = text.Length; else lineEnd++;\n            return FixDanglingComma(text.Substring(0, lineStart) + text.Substring(lineEnd));",
        "a one-line argv.json keeps its sibling members when the port is removed",
    ),
    (
        # R-007: a settings file whose read failed is cached as 'no rules' again, under a stat key
        # that never moves, so the user's rules stay invisible until the file is edited.
        "burn: R-007 the rule cache stores a read that did not happen again",
        RULELOADER,
        "                if (unreadable > 0)\n                {\n                    // DO NOT CACHE A READ THAT DID NOT HAPPEN (R-007).",
        "                if (unreadable < 0)\n                {\n                    // DO NOT CACHE A READ THAT DID NOT HAPPEN (R-007).",
        "an unreadable settings file yields no rules for THIS tick and is not cached as 'no rules'",
    ),
    (
        # RA-051: the cursor allocates its 64 KB chunk on every call again, so each of the fold
        # loop's cursors allocates twice and the live module churns a chunk per touched transcript.
        "burn: RA-051 the cursor allocates its read buffers on every call again",
        CURSOR,
        "                    if (_chunk == null)\n                    {\n                        _chunk = new byte[ChunkBytes];",
        "                    {\n                        _chunk = new byte[ChunkBytes];",
        "each split's cursor allocated its read buffers once across its two reads",
    ),
    (
        # RA-039: the fixture's cwd goes back to a single escaped backslash, invalid JSON that both
        # fold paths drop, so the cwd axis and the four-byte character are never folded.
        "burn: RA-039 the fold fixture's cwd record is invalid JSON again",
        MODULE,
        "C:\\\\\\\\caf\\u00e9\\\\\\\\r\\ud83d\\udd27",
        "C:\\\\caf\\u00e9\\\\r\\ud83d\\udd27",
        "the cwd record folded, backslashes and all",
    ),
    (
        # RA-040: Pets() stops honouring _initialising, so Init's pane build asks the host while the
        # module is not yet registered -- the refusal the host used to cache for the whole session.
        "burn: RA-040 Pets() answers during Init again",
        PANE,
        "            if (_initialising || _host == null) return null;",
        "            if (_host == null) return null;",
        "Init built the pane without asking the manager for a single pet",
    ),
    (
        # RA-041: the kept-pet rule falls back to PetDisplayFor, which yields nothing the installed
        # loop had not listed, so an uninstalled choice shows as (any pet) again.
        "burn: RA-041 a chosen pet that was uninstalled vanishes from the dropdown again",
        PANE,
        "                string display = PetRowFor(stored);",
        "                string display = PetDisplayFor(stored);",
        "a chosen pet that is no longer INSTALLED is still listed",
    ),
    (
        # RA-038: a RESPELLED early return on the optional trigger, which both verbatim negatives
        # pass -- the shape the audit said no test could catch.
        "burn: RA-038 the Codex reader abandons a prompt without a dropdown, respelled",
        CDP,
        # Indented as the per-card loop has it since 1.12.0.
        "    var trigger = form.querySelector('button[aria-label=\"\"Approval options\"\"]');\n    var out = { tool: ''",
        "    var trigger = form.querySelector('button[aria-label=\"\"Approval options\"\"]');\n    if (trigger == null) return 'none';\n    var out = { tool: ''",
        "the reader goes from the optional trigger straight to the form's buttons",
    ),
    (
        # R-006: the chat-only suffix respelled as the pre-F032 fault, without the `-- ` the verbatim
        # negative looks for.
        "burn: R-006 the chat-only session is called a stale adapter again, respelled",
        MODULE,
        "                                       + \" (a busy session that stays this way suggests the \"\n                                       + \"transcript adapter is stale)\");",
        "                                       + \" (adapter may be stale)\");",
        "says what is known in F032's words",
    ),
    (
        # RA-023: the fingerprint joins the signature with a visible character an option label could
        # carry, so a label could forge a card's identity.
        "burn: RA-023 the fingerprint separator becomes a visible character",
        BUDGETPRESS,
        "if (!string.IsNullOrEmpty(fingerprint)) { text.Append('\\u001F'); text.Append(fingerprint); }",
        "if (!string.IsNullOrEmpty(fingerprint)) { text.Append('|'); text.Append(fingerprint); }",
        "the card's fingerprint joins with the same control character",
    ),
    (
        # RA-011: a paren-less rule compiles to an anchored literal again, which no Tool(arg) can equal.
        "burn: RA-011 a paren-less rule is an anchored literal again",
        RULES,
        "            if (BareRule.IsMatch(normalized)) return EscapeLiteral(normalized) + ",
        "            if (false) return EscapeLiteral(normalized) + ",
        "a paren-less allow rule covers every use of the tool",
    ),
    (
        # RA-011: the domain rule is compared with the URL's text again instead of its hostname.
        "burn: RA-011 a WebFetch domain rule is matched as URL text again",
        RULES,
        "                return DomainMatches(ruleDomain, requestedUrl);",
        "                return string.Equals(ruleDomain, requestedUrl, StringComparison.OrdinalIgnoreCase);",
        "WebFetch(domain:example.com) matches the hostname of https://example.com/path",
    ),
    (
        # RA-011: a leading *. matches the bare domain too, which the documented semantics exclude.
        "burn: RA-011 a leading *. in a domain rule matches the bare domain again",
        RULES,
        "                return host != bare && host.EndsWith(\".\" + bare, StringComparison.Ordinal);",
        "                return host.EndsWith(\".\" + bare, StringComparison.Ordinal) || host == bare;",
        "domain:*.docs.test matches a subdomain at any depth and NOT the bare domain",
    ),
    (
        # RA-034: the tray toggle drops Save()'s answer again.
        "burn: RA-034 the tray toggle drops a failed settings write again",
        MODULE,
        "            if (!_settings.Save())\n                Log(\"the tray's auto-approve pick was not persisted (mode \" + Mode + \"), so it reverts at the next launch\");",
        "            _settings.Save();",
        "a tray toggle whose settings write fails says so",
    ),
    # ---- lane fix/deadcode ----
    # F047: the detailed split's separators were produced and read by nothing; the splitter self-test
    # now pins them. F048: FakeCdpServer serves connections concurrently, so the WIRE press case runs
    # Decide -> Click over a second connection inside the sweep. F052: the U+001F signature separator
    # is spelled as an escape and asserted to be a control character. F054: RuleLoader's home override
    # goes through TranscriptReader.FullyQualifiedOverride, and a drive-relative value is refused.
    (
        "deadcode: the splitter stops recording separators",
        SPLITTER,
        "                    segments.Add(new CommandSegment { Value = value, Separator = separator });",
        "                    segments.Add(new CommandSegment { Value = value, Separator = null });",
        "detailed split records each segment's leading separator",
    ),
    (
        "deadcode: Click stops reporting the outcome of the evaluated template",
        CDP,
        # Re-anchored by 1.12.3 (agentflow-focus): the press now detaches before it reports, so the safety net can run.
        "                    if (string.IsNullOrEmpty(result)) return \"gone\";",
        "                    return \"gone\";",
        "WIRE the production callback presses through a second connection",
    ),
    (
        # Pattern carries the option loop since 2026-09-30: lane burn/agentflow's RA-023 added a second
        # Append of the separator for the card's fingerprint, and the bare call matched twice (NO-OP).
        # The fingerprint site has its own case under that lane's anchor.
        "deadcode: the signature separator becomes a visible character",
        BUDGETPRESS,
        "foreach (string option in options) { text.Append('\\u001F'); text.Append(option ?? \"\"); }",
        "foreach (string option in options) { text.Append('|'); text.Append(option ?? \"\"); }",
        "the signature separator is a control character",
    ),
    (
        "deadcode: the home override honours a drive-relative path again",
        RULELOADER,
        "            string over = TranscriptReader.FullyQualifiedOverride(HomeVariable);",
        "            string over = Environment.GetEnvironmentVariable(HomeVariable);",
        "a drive-relative AGENTFLOW_CLAUDE_HOME is ignored",
    ),
    # ---- lane feature/agentflow-hosts ----
    # agentflow 1.5.0 names the app a waiting session runs in: Claude's `entrypoint`, Codex's
    # `session_meta.originator`, mapped to words written in AgentHosts and said in the notice, its log
    # line, the status line, 'Check now', the stand-down lines and a prompt read off the screen.
    (
        "hosts: the Claude entrypoint is not read",
        READER,
        "            if (!string.IsNullOrEmpty(entry)) state.Host = entry;",
        "            if (false) state.Host = entry;",
        "every Claude entrypoint names its app",
    ),
    (
        "hosts: the Codex originator is not read",
        READER,
        "                if (!string.IsNullOrEmpty(originator)) state.Host = originator;",
        "                if (false) state.Host = originator;",
        "every Codex originator names its app",
    ),
    (
        # The shape that looked equivalent: the desktop app writes source "vscode", so this names it nothing.
        "hosts: the Codex app is taken from source, which says vscode for the desktop app too",
        READER,
        "                string originator = GetString(payload, \"originator\");",
        "                string originator = GetString(payload, \"source\");",
        "every Codex originator names its app",
    ),
    (
        # The pre-1.5.0 dispatch: no real session_meta payload carries a "type", so cwd and app are never read.
        "hosts: session_meta is dispatched on the payload's type again",
        READER,
        "            if (string.Equals(GetString(record, \"type\"), \"session_meta\", StringComparison.Ordinal))",
        "            if (string.Equals(GetString(payload, \"type\"), \"session_meta\", StringComparison.Ordinal))",
        ("a Codex session_meta record is folded at all", "every Codex originator names its app"),
    ),
    (
        "hosts: the whole-file reader drops the app",
        READER,
        "                Mode = state.Mode,\n                Host = state.Host,\n",
        "                Mode = state.Mode,\n",
        ("every Claude entrypoint names its app", "every Codex originator names its app"),
    ),
    (
        "hosts: the cursor's snapshot drops the app",
        CURSOR,
        "                Mode = _state.Mode,\n                Host = _state.Host,\n",
        "                Mode = _state.Mode,\n",
        ("every Claude entrypoint names its app", "the app survives a cut at every byte offset"),
    ),
    (
        "hosts: a cursor that starts over keeps the old file's app",
        CURSOR,
        "            // file's app must not be carried onto it.\n            Host = null;",
        "            // file's app must not be carried onto it.",
        "a cursor that starts over forgets the old file's app",
    ),
    (
        "hosts: a value is named for whichever agent wrote it",
        READER,
        "                if (string.Equals(row.Agent, agent, StringComparison.Ordinal)\n                    && string.Equals(row.Raw, raw, StringComparison.Ordinal))",
        "                if (string.Equals(row.Raw, raw, StringComparison.Ordinal))",
        "a value is named only for the agent that writes it",
    ),
    (
        "hosts: the Claude desktop app is called VS Code",
        READER,
        "            new Row(TranscriptReader.AgentClaude, \"claude-desktop\", ClaudeDesktop, false),",
        "            new Row(TranscriptReader.AgentClaude, \"claude-desktop\", ClaudeVsCode, false),",
        ("every Claude entrypoint names its app", "a blocked Claude desktop session is announced by name"),
    ),
    (
        # Re-pointed in the same lane when NoticeFor took the mode (the auto-approve sentence).
        "hosts: the transcript notice drops the app",
        MODULE,
        "            line = NoticeFor(speakThis, line, autoApproving);\n",
        "",
        ("a blocked Claude desktop session is announced by name", "a blocked Codex desktop session is announced by name as well"),
    ),
    (
        "hosts: a session with no named app gets something put in front of its quip",
        MODULE,
        "            if (app == null) return quip;",
        "            if (app == null) return \"Your agent: \" + quip;",
        "is announced as it was before 1.5.0",
    ),
    (
        "hosts: the notice's log line drops the app",
        MODULE,
        # Re-pointed in the same lane when the log line gained the auto-approve clause after the label.
        "                + \"s in \" + SessionLabel(speakThis.Session)\n",
        "                + \"s in session \" + Short(speakThis.Session)\n",
        "the log line of that notice names the app too",
    ),
    (
        "hosts: the status line drops the apps",
        MODULE,
        "            _status = DescribeStatus(results.Count, blocked, stoodDown, waitingApps, waitingUnnamed);",
        "            _status = DescribeStatus(results.Count, blocked, stoodDown);",
        "and so does the status line",
    ),
    (
        "hosts: no named app still gets a parenthesis",
        MODULE,
        "            if (apps == null || apps.Count == 0) return \"\";",
        "            if (apps == null) return \"\";",
        "and the status line keep their old form",
    ),
    (
        "hosts: a waiting session in an unnamed app is not counted",
        MODULE,
        "            string more = unnamed > 0",
        "            string more = unnamed < 0",
        "one in an unnamed app, read as one named and one more",
    ),
    (
        "hosts: 'Check now' drops the apps",
        MODULE,
        "            parts.Add(Count(blocked) + \" waiting for you\" + AppsSuffix(waitingApps, waitingUnnamed));",
        "            parts.Add(Count(blocked) + \" waiting for you\");",
        "'Check now' names the apps its waiting sessions are in",
    ),
    (
        "hosts: the stand-down line drops the app",
        MODULE,
        "                    Explain(detection, \"standing down for \" + SessionLabel(detection.Session)",
        "                    Explain(detection, \"standing down for session \" + Short(detection.Session)",
        "is stood down by name in the log",
    ),
    (
        "hosts: the not-acting line drops the app",
        MODULE,
        "                    Explain(detection, \"not acting on \" + SessionLabel(detection.Session)",
        "                    Explain(detection, \"not acting on session \" + Short(detection.Session)",
        "explained by app as well",
    ),
    (
        "hosts: a prompt read off the screen drops the app",
        MODULE,
        "            return app == null ? subject : subject + \" (\" + app + \")\";",
        "            return subject;",
        ("a prompt read off the screen names the app it is in", "prompt is REFUSED, not pressed",
         "so does the note Notify mode logs for it"),
    ),
    (
        "hosts: a prompt read off the screen is named after the agent's first row, not the one the press reaches",
        READER,
        "                if (row.PressReaches && string.Equals(row.Agent, agent, StringComparison.Ordinal))",
        "                if (string.Equals(row.Agent, agent, StringComparison.Ordinal))",
        "a prompt read off the screen names the app it is in",
    ),
    # Auto-approve and a session its press cannot reach: announced by name, told it is the user's to
    # answer, nothing pressed for it, and a VS Code prompt still pressed as before.
    (
        # The regression the brief asked about: auto-approve handles prompts, so say nothing.
        "beyond: auto-approve stays silent about a session it cannot reach",
        MODULE,
        "            Delivery delivery = Deliver(line);",
        "            if (autoApproving) return;\n            Delivery delivery = Deliver(line);",
        "announced by name, and told AgentFlow cannot answer it there",
    ),
    (
        "beyond: a session the press cannot reach gets the ordinary quip again",
        MODULE,
        "            if (TellsItIsYours(detection, autoApprove)) return BeyondThePressNotice(app, detection);\n",
        "",
        ("announced by name, and told AgentFlow cannot answer it there", "beyond the press too"),
    ),
    (
        "beyond: a press is attempted on the desktop session's behalf",
        MODULE,
        "            line = NoticeFor(speakThis, line, autoApproving);\n",
        "            line = NoticeFor(speakThis, line, autoApproving);\n"
        "            if (TellsItIsYours(speakThis, autoApproving)) { bool seenPanel, seenBlind; CdpApprover.Sweep(CdpPort, new SweepPass(CdpPort, true, false, false, _pressBudget, StillArmed).Handle, 1500, out seenPanel, out seenBlind); }\n",
        "nothing is pressed on its behalf",
    ),
    (
        "beyond: the sentence is said in Notify mode too",
        MODULE,
        "            return autoApprove && AgentHosts.BeyondThePress(detection != null ? detection.Session : null);",
        "            return AgentHosts.BeyondThePress(detection != null ? detection.Session : null);",
        "in Notify mode a desktop session is named and nothing is claimed about auto-approve",
    ),
    (
        "beyond: a VS Code session is told the press cannot reach it",
        READER,
        "            return row != null && !row.PressReaches;",
        "            return row != null;",
        "a VS Code session in auto-approve is named and not told AgentFlow cannot answer it",
    ),
    (
        "beyond: an unlisted app is told the press cannot reach it",
        READER,
        "            return row != null && !row.PressReaches;",
        "            return row == null || !row.PressReaches;",
        "unnamed gets the bare quip and a log line that claims nothing",
    ),
    (
        "beyond: the Claude desktop app is within the press's reach",
        READER,
        "            new Row(TranscriptReader.AgentClaude, \"claude-desktop\", ClaudeDesktop, false),",
        "            new Row(TranscriptReader.AgentClaude, \"claude-desktop\", ClaudeDesktop, true),",
        "announced by name, and told AgentFlow cannot answer it there",
    ),
    (
        "beyond: Codex desktop is within the press's reach",
        READER,
        "            new Row(TranscriptReader.AgentCodex, \"Codex Desktop\", CodexDesktop, false),",
        "            new Row(TranscriptReader.AgentCodex, \"Codex Desktop\", CodexDesktop, true),",
        "beyond the press too",
    ),
    (
        "beyond: the log line drops the clause",
        MODULE,
        "                + (TellsItIsYours(speakThis, autoApproving) ? \", where AgentFlow cannot answer it\" : \"\")",
        "                + \"\"",
        "its log line says AgentFlow cannot answer it there",
    ),
    (
        "beyond: the tray row stops naming VS Code",
        MODULE,
        "                        ? \"Auto-approve: on, but cannot see the agent panel in VS Code\"",
        "                        ? \"Auto-approve: on, but cannot see the agent panel\"",
        "the tray's auto-approve row says whose panel it cannot see",
    ),
    (
        "beyond: the sweep pass ignores the mode and presses nothing",
        MODULE,
        "                if (_mayPress)\n                {\n                    // The opt-ins at the last look",
        "                if (false && _mayPress)\n                {\n                    // The opt-ins at the last look",
        "in auto-approve a VS Code prompt is still pressed as before",
    ),

    # ---- agentflow 1.6.0, the session-limit watch (SessionLimit.cs, AgentFlowModule.SessionLimit.cs) ----
    (
        "session-limit: the threshold is not compared",
        SESSIONLIMIT,
        "            if (session != null && session.Percent >= threshold && session.ResetsAt.HasValue)",
        "            if (session != null && session.ResetsAt.HasValue)",
        "below the threshold nothing is asked and nothing is said",
    ),
    (
        "session-limit: an idle panel is asked too",
        SESSIONLIMIT,
        # 1.10.0 moved this test into SessionLimit.Pausable and the pattern matched nothing from then on; brought
        # to the rule as it reads (1.11.0), with the same break.
        "                   && panel.Reachable && panel.Working && panel.HasInput;",
        "                   && panel.Reachable && panel.HasInput;",
        "past the threshold only the WORKING panel is asked",
    ),
    (
        "session-limit: a panel that took the message is asked again",
        SESSIONLIMIT,
        "                        if (_asked.ContainsKey(panel.TargetId)) continue;",
        "                        if (false) continue;",
        "a panel that took the message is not asked again in the same window",
    ),
    (
        "session-limit: a permission prompt counts against the panel",
        SESSIONLIMIT,
        "            if (outcome == \"prompt\" || outcome == \"draft\") return;",
        "            if (outcome == \"draft\") return;",
        "a permission prompt or the user's draft is waited out",
    ),
    (
        "session-limit: the send no longer checks for a permission prompt",
        SESSIONLIMIT,
        "  if (d.querySelector('[class*=\"\"permissionRequestContainer\"\"]')) return 'prompt';\n  var box",
        "  var box",
        "the send refuses a permission prompt BEFORE any key is built",
    ),
    (
        "session-limit: the send types over the user's draft",
        SESSIONLIMIT,
        "  if ((box.textContent || '').trim()) return 'draft';\n",
        "",
        "refuses the user's unsent draft before it too",
    ),
    (
        "session-limit: Codex panels are read too",
        SESSIONLIMIT,
        "                        if (item.Value != AgentClaude) continue;",
        "                        if (false) continue;",
        "the Codex panel is not even attached to",
    ),
    (
        "session-limit: the banner pattern is matched anywhere in the text",
        SESSIONLIMIT,
        "            @\"^(?:You've used",
        "            @\"(?:You've used",
        "only CONTAINS the banner's words is not a banner",
    ),
    (
        "session-limit: a window whose reset has passed is still used",
        SESSIONLIMIT,
        "                if (reading.ResetsAt.HasValue && reading.ResetsAt.Value <= now) continue;\n",
        "",
        "a reading whose reset has passed describes a window that is over",
    ),
    (
        "session-limit: the banner's hours become the EARLIEST reset",
        SESSIONLIMIT,
        "                case 'h': return now.AddHours(amount + 1);",
        "                case 'h': return now.AddHours(amount);",
        "becomes the LATEST the reset can be",
    ),
    (
        "session-limit: the step no longer re-reads the switch before typing",
        SESSIONLIMIT_MODULE,
        # Re-pointed 2026-11-06 (lane burndown/agentflow-1, N-audit-1106-007): the look is LimitMayType(switch, mode).
        "                    if (_shuttingDown || !LimitMayType(PauseAtLimit, Mode)) break;",
        "                    if (_shuttingDown) break;",
        "the last look: with the switch turned off the step types into no panel",
    ),
    (
        "session-limit: a message the panel did not take is left in the box",
        SESSIONLIMIT,
        "  box.textContent = '';\n",
        "",
        "a message the panel did not take is taken back out of the box",
    ),
    (
        "session-limit: the resume lands on the reset instead of after it",
        SESSIONLIMIT,
        "            DateTimeOffset resume = TimeZoneInfo.ConvertTime(session.ResetsAt.Value + ResumeAfterReset, zone);",
        "            DateTimeOffset resume = TimeZoneInfo.ConvertTime(session.ResetsAt.Value, zone);",
        "a CronCreate resume five minutes after the reset",
    ),
    (
        "session-limit: the user is told on every read",
        SESSIONLIMIT,
        "                if (now >= _sessionNoticedUntil) plan.NoticeSession = true;",
        "                plan.NoticeSession = true;",
        "the user is told once per window",
    ),
    # ---- agentflow 1.6.1: a session whose subagents work while its own chat box is idle (the owner, 2026-10-16) ----
    (
        "session-limit: (1.6.1) a panel whose subagents are working reads as idle again",
        SESSIONLIMIT,
        "    working: !!d.querySelector('button[aria-label=\"\"Stop\"\"]') || subagents,",
        "    working: !!d.querySelector('button[aria-label=\"\"Stop\"\"]'),",
        "the read counts a panel whose subagents are working, through the agent map's label",
    ),
    (
        "session-limit: (1.6.1) the button describes a message it did not send",
        SESSIONLIMIT_MODULE,
        "            if (working == 0) return summary;\n",
        "",
        "the button's answer names no message and no reset when nothing was sent",
    ),
    (
        "session-limit: (1.6.1) the pause message forgets subagents",
        SESSIONLIMIT,
        "                   + \"Finish the current step and stop at a safe point. \" + SubagentsSentence",
        "                   + \"Finish the current step and stop at a safe point. \"",
        "both messages ask for subagents and background tasks to be brought to a safe point",
    ),
    # ---- agentflow 1.7.0: the Status card ----
    (
        "status-card: (1.7.0) the Status card is not pinned to the top",
        STATUS,
        "                FullWidth = true, PinTop = true,",
        "                FullWidth = true, PinTop = false,",
        "the Status card is the schema's first card, full width and pinned to the top",
    ),
    (
        "status-card: (1.7.0) a port that answers into nothing readable reads as connected",
        STATUS,
        "                    if (!panelReadable)\n",
        "                    if (false)\n",
        "a port that answers into nothing readable is a",
    ),
    (
        "status-card: (1.7.0) the read for the card types with the pause switch off",
        SESSIONLIMIT_MODULE,
        "            if (!pauseOn) return outcome;\n",
        "",
        "with the switch off nobody is typed into and nobody is told",
    ),
    # ---- agentflow 1.8.0: the tray's Session limit row ----
    (
        "tray-limit: (1.8.0) the row shows a figure while AgentFlow is off",
        SESSIONLIMIT_MODULE,
        "            if (!Enabled) return \"Session limit: not read (AgentFlow is off)\";\n",
        "",
        "in Off mode the row says it was not read",
    ),
    (
        "tray-limit: (1.8.0) the row drops the pause threshold",
        SESSIONLIMIT_MODULE,
        "            if (pauseOn) text += \" · pause at \"",
        "            if (false) text += \" · pause at \"",
        "the row adds the weekly figure and the pause threshold",
    ),
    # ---- agentflow 1.9.0: clicking the tray's Session limit row pauses the working sessions ----
    (
        "tray-pause: (1.9.0) the row is a read-out again",
        MODULE,
        "                    Click = PauseNowFromTray,\n",
        "",
        "that does something when clicked",
    ),
    (
        "tray-pause: (1.9.0) the click sends nothing",
        SESSIONLIMIT_MODULE,
        "            Task<PauseResult> pausing = PauseNow(\"the tray\");",
        "            Task<PauseResult> pausing = Task.FromResult(new PauseResult());",
        "clicking the row sends the pause to the working panel",
    ),
    (
        "tray-pause: (1.9.0) the click answers nothing aloud",
        SESSIONLIMIT_MODULE,
        "                    try { host.SayAll(spoken); } catch { }\n",
        "",
        "answers aloud, a menu having nowhere to show it",
    ),
    # ---- agentflow 1.9.1, BUG-017: a card is told apart by its ELEMENT as well as its text ----
    (
        "card-identity: (1.9.1) the press signature ignores the card element",
        BUDGETPRESS,
        "if (!string.IsNullOrEmpty(cardId)) {",
        "if (cardId == null && cardId != null) {",
        "two cards with the same labels and the same text are different prompts when they are different elements",
    ),
    (
        "card-identity: (1.9.1) the element id loses its mark",
        BUDGETPRESS,
        "text.Append('#'); ",
        "",
        "an element id with no fingerprint never signs like that fingerprint with no element id",
    ),
    (
        "card-identity: (1.9.1) Decide signs without the element",
        MODULE,
        "view.Fingerprint, view.CardId)",
        "view.Fingerprint)",
        "seven edits to one file, identical cards on seven elements, are all pressed with no stand-down",
    ),
    (
        "card-identity: (1.9.1) Parse drops the element id",
        CDP,
        'CardId = Str(root, "card"),',
        "",
        "reads the card element's id and its first-sight flag",
    ),
    (
        "card-identity: (1.9.1) Parse reads every card as seen before",
        CDP,
        "fresh.ValueKind == JsonValueKind.True;",
        "fresh.ValueKind == JsonValueKind.False;",
        ("reads the card element's id and its first-sight flag",
         "a card read for the first time with its buttons still disabled is not announced on that read"),
    ),
    (
        "card-identity: (1.9.1) the reader mints a new id on every read",
        CDP,
        "if (!cid) {",
        "if (true) {",
        "the Claude reader mints a card id only for an element its map does not hold",
    ),
    (
        "card-identity: (1.9.1) the reader never keeps the id",
        CDP,
        "ids.set(c, cid);",
        "",
        "the Claude reader mints a card id only for an element its map does not hold",
    ),
    (
        "card-identity: (1.9.1) the reader's map lives for one read",
        CDP,
        "var ids = window.__agentflowCards || (window.__agentflowCards = new WeakMap());",
        "var ids = new WeakMap();",
        "the Claude reader mints a card id only for an element its map does not hold",
    ),
    (
        "card-identity: (1.9.1) a settling card is announced at once",
        MODULE,
        "else if (!Settling(view)) Unpressed.Add(",
        "else Unpressed.Add(",
        "a card read for the first time with its buttons still disabled is not announced on that read",
    ),
    (
        "card-identity: (1.9.1) settling forgets it is a first sight",
        MODULE,
        "return view != null && view.FirstSight && view.Disabled.Contains(true);",
        "return view != null && view.Disabled.Contains(true);",
        "the same element still disabled on the next read is announced",
    ),
    (
        "card-identity: (1.9.1) settling holds back an enabled card too",
        MODULE,
        "return view != null && view.FirstSight && view.Disabled.Contains(true);",
        "return view != null && view.FirstSight;",
        "a card read for the first time with its buttons enabled is announced at once when nothing presses it",
    ),
    (
        'pause-scope: (1.10.0) a panel of any agent may be asked',
        SESSIONLIMIT,
        'return panel != null && string.Equals(panel.Agent, CdpApprover.AgentClaude, StringComparison.Ordinal)\n                   && panel.Reachable',
        'return panel != null\n                   && panel.Reachable',
        ('a working Codex panel past the threshold is not asked', 'a panel whose agent the read did not establish is not asked either'),
    ),
    (
        'pause-scope: (1.10.0) Codex is refused by name, not Claude allowed',
        SESSIONLIMIT,
        'string.Equals(panel.Agent, CdpApprover.AgentClaude, StringComparison.Ordinal)',
        '!string.Equals(panel.Agent, CdpApprover.AgentCodex, StringComparison.Ordinal)',
        'a panel whose agent the read did not establish is not asked either',
    ),
    (
        'pause-scope: (1.10.0) the read does not say whose panel it is',
        SESSIONLIMIT,
        '                            panel.Agent = item.Value;\n',
        '',
        "the read marks the panel it read as Claude Code's",
    ),
    (
        'pause-scope: (1.10.0) the send no longer looks at whose panel it is',
        SESSIONLIMIT,
        '            if (!string.Equals(agent, AgentClaude, StringComparison.Ordinal)) return "not-claude";\n',
        '',
        'the send refuses a Codex panel and types nothing',
    ),
    (
        "codex-limits: (1.10.0) used_percent read as Claude's fraction",
        CODEXLIMIT,
        'Percent = Percent(used)',
        'Percent = SessionLimit.ToPercent(used)',
        "the Pro account's used_percent 1.0 reads as 1 %",
    ),
    (
        'codex-limits: (1.10.0) windows filed by slot, not length',
        CODEXLIMIT,
        '            if (minutes == SessionWindowMinutes) into.Session = reading;\n            else if (minutes == WeeklyWindowMinutes) into.Weekly = reading;',
        '            if (slot == "primary") into.Session = reading;\n            else into.Weekly = reading;',
        ('a 10080-minute window in the PRIMARY slot is the weekly one', 'a 300-minute window is the session window'),
    ),
    (
        'codex-limits: (1.10.0) an unlisted plan is named as written',
        CODEXLIMIT,
        '                if (string.Equals(plan[0], raw, StringComparison.Ordinal)) return plan[1];\n            return null;',
        '                if (string.Equals(plan[0], raw, StringComparison.Ordinal)) return plan[1];\n            return raw;',
        'an unlisted plan names nothing',
    ),
    (
        'codex-limits: (1.10.0) a reached limit is never read',
        CODEXLIMIT,
        '&& reached.ValueKind != JsonValueKind.Null;',
        '&& reached.ValueKind == JsonValueKind.Undefined;',
        'rate_limit_reached_type set reads as a limit reached',
    ),
    (
        'codex-limits: (1.10.0) the fold drops token_count',
        READER,
        '                    if (reading != null) state.CodexLimits = reading;\n',
        '',
        ("the rollout's rate_limits reach the session on the cursor's first read", 'the NEWEST rate_limits win'),
    ),
    (
        'codex-limits: (1.10.0) the first figure wins',
        READER,
        'if (reading != null) state.CodexLimits = reading;',
        'if (reading != null && state.CodexLimits == null) state.CodexLimits = reading;',
        'the NEWEST rate_limits win',
    ),
    (
        'codex-limits: (1.10.0) a null rate_limits wipes the reading',
        READER,
        'if (reading != null) state.CodexLimits = reading;',
        'state.CodexLimits = reading;',
        'leaves the last reading standing',
    ),
    (
        'codex-limits: (1.10.0) the whole-file reader drops the figures',
        READER,
        '                CodexLimits = state.CodexLimits,\n',
        '',
        'the NEWEST rate_limits win, through the cursor and the whole-file reader alike',
    ),
    (
        "codex-limits: (1.10.0) the cursor's snapshot drops the figures",
        CURSOR,
        '                CodexLimits = _state.CodexLimits,\n',
        '',
        "the rollout's rate_limits reach the session on the cursor's first read",
    ),
    (
        'codex-limits: (1.10.0) a replaced file keeps the old figures',
        CURSOR,
        '            CodexLimits = null;\n',
        '',
        "a replaced file's figures go with it",
    ),
    (
        'codex-limits: (1.10.0) Claude sessions are read for Codex figures',
        CODEXLIMIT,
        'session.Agent != TranscriptReader.AgentCodex || ',
        '',
        'only Codex sessions that reported are read',
    ),
    (
        'codex-limits: (1.10.0) a group shows its first figure, not its newest',
        CODEXLIMIT,
        'if (!newest.TryGetValue(key, out have) || entry.Reading.CapturedAt > have.Reading.CapturedAt) newest[key] = entry;',
        'if (!newest.TryGetValue(key, out have)) newest[key] = entry;',
        "of one app and plan's sessions the NEWEST figure is shown",
    ),
    (
        'codex-limits: (1.10.0) a window that has reset is still shown',
        CODEXLIMIT,
        'return window.ResetsAt.HasValue && window.ResetsAt.Value <= now ? null : window;',
        'return window;',
        ('a window whose reset has passed is over', 'never against a weekly window, a passed reset'),
    ),
    (
        'codex-limits: (1.10.0) the weekly window is held to the threshold',
        CODEXLIMIT,
        'LimitReading session = reading == null ? null : Live(reading.Session, now);',
        'LimitReading session = reading == null ? null : Live(reading.Session ?? reading.Weekly, now);',
        'never against a weekly window, a passed reset',
    ),
    (
        'codex-limits: (1.10.0) the threshold is said with pause & resume off',
        CODEXLIMIT,
        'if (pauseOn && OverThreshold(reading, now, threshold))',
        'if (OverThreshold(reading, now, threshold))',
        'and with it off, the threshold is not mentioned',
    ),
    (
        'codex-limits: (1.10.0) a scan no longer refreshes the Codex row',
        MODULE,
        '            _codexLine = CodexStatusLine(results, scannedCodex, LimitClock(), PauseAtLimit, PauseAtPercent);\n',
        '',
        "each scan's results refresh the Codex usage row",
    ),
    (
        'codex-limits: (1.10.0) the Status card loses its Codex row',
        STATUS,
        '            yield return new SettingField { Id = "aboutStatusCodex", Label = "Codex usage", Kind = SettingKind.Info, Group = GroupStatus };\n',
        '',
        'its six rows come before the approvals card',
    ),
    # ---- agentflow 1.11.0: every panel in one sweep, the repeat guard per card (BUG-018) at five, the check
    # interval as a setting, Codex cards told apart by element (N-agentflow-card-identity-01) ----
    (
        "multi-press: (1.11.0) the sweep stops at the first press again",
        CDP,
        # The target loop since 1.12.0: out of it after the first panel that pressed anything.
        "                            if (followQueue && FollowsQueue(agent))\n",
        "                            if (pressedHere > 0) break;\n                            if (followQueue && FollowsQueue(agent))\n",
        "one sweep presses the waiting prompt in every panel, once each",
    ),
    (
        "multi-press: (1.11.0) the pass keeps no press notes",
        MODULE,
        '                if (pressed) PressNotes.Add(note ?? "pressed a prompt");\n',
        '',
        "each press has its own note, and the sweep's answer joins all three",
    ),
    (
        "multi-press: (1.11.0) a sweep's presses are logged as one line again",
        MODULE,
        "                foreach (string pressNote in pressNotes) LogApprovalAttempt(pressNote, true);\n",
        "                LogApprovalAttempt(note, true);\n",
        "a sweep that pressed three panels writes three log lines, one per press",
    ),
    (
        "repeat-guard: (1.11.0) the cap is three again",
        BUDGETPRESS,
        "internal const int MaxIdenticalPresses = 5;",
        "internal const int MaxIdenticalPresses = 3;",
        "the repeat cap is five presses of one card",
    ),
    (
        # BUG-018 itself: a press of any other card wipes every count, which is what one shared counter reset
        # by a different signature amounted to.
        "repeat-guard: (1.11.0) BUG-018, a different card resets every count again",
        BUDGETPRESS,
        'if (repeat == null) _repeats[key] = repeat = new Repeat { Target = target ?? "" };',
        'if (repeat == null) { _repeats.Clear(); _repeats[key] = repeat = new Repeat { Target = target ?? "" }; }',
        "BUG-018: a stuck card beside a working panel is pressed up to the cap and no more",
    ),
    (
        "repeat-guard: (1.11.0) the count ignores the panel",
        BUDGETPRESS,
        'return (target ?? "") +',
        'return "" +',
        "alike cards in two panels are two counts",
    ),
    (
        "repeat-guard: (1.11.0) a sweep's end never drops a count",
        BUDGETPRESS,
        "foreach (string key in gone) _repeats.Remove(key);",
        "foreach (string key in gone) { }",
        ("the budget holds a count for each card on screen, not for every card ever pressed",
         "a sweep that read the panel without the card drops its count"),
    ),
    (
        "repeat-guard: (1.11.0) an unread panel's counts are dropped as if it were read",
        BUDGETPRESS,
        "if (!stillListed || (wasRead && !_seen.Contains(entry.Key))) gone.Add(entry.Key);",
        "if (!stillListed || !_seen.Contains(entry.Key)) gone.Add(entry.Key);",
        ("a panel that could not be read keeps its card's count",
         "a panel listed and not read keeps its counts"),
    ),
    (
        "repeat-guard: (1.11.0) a closed panel keeps its counts",
        BUDGETPRESS,
        "if (!stillListed || (wasRead && !_seen.Contains(entry.Key))) gone.Add(entry.Key);",
        "if (wasRead && !_seen.Contains(entry.Key)) gone.Add(entry.Key);",
        "a panel no longer listed loses its counts",
    ),
    (
        "repeat-guard: (1.11.0) a card read and not pressed is not marked seen",
        MODULE,
        "                if (_budget != null && view != null) _budget.NoteSeen(view.TargetId, PressSignature(view));\n",
        "",
        "a stood-down card read once with its rows disabled keeps its count too",
    ),
    (
        "repeat-guard: (1.11.0) SweepOnce never ends the sweep in the budget",
        MODULE,
        "            budget.EndSweep(census.Listed, census.Read);\n",
        "",
        ("the budget holds a count for each card on screen, not for every card ever pressed",
         "a sweep that read the panel without the card drops its count"),
    ),
    (
        "repeat-guard: (1.11.0) the census lists no panel",
        CDP,
        "foreach (KeyValuePair<string, string> listed in work) census.Listed.Add(listed.Key);",
        "foreach (KeyValuePair<string, string> listed in work) { }",
        "BUG-018: a stuck card beside a working panel is pressed up to the cap and no more",
    ),
    (
        "repeat-guard: (1.11.0) a panel with no prompt is not counted as read",
        CDP,
        "                                if (census != null) census.Read.Add(targetId);\n                                continue;",
        "                                continue;",
        "a sweep that read the panel without the card drops its count",
    ),
    (
        "repeat-guard: (1.11.0) a panel with a prompt is not counted as read",
        CDP,
        "                            if (views.Count == 0) continue;\n                            if (census != null) census.Read.Add(targetId);\n",
        "                            if (views.Count == 0) continue;\n",
        "the budget holds a count for each card on screen, not for every card ever pressed",
    ),
    (
        "check-interval: (1.11.0) Save leaves the timer at its old interval",
        MODULE,
        "            if (_timer != null && _timer.Interval != checkMs) _timer.Interval = checkMs;\n",
        "",
        "a saved interval reaches the running timer, not the next launch",
    ),
    (
        "check-interval: (1.11.0) Init ignores the saved interval",
        MODULE,
        "_timer = new Timer { Interval = CheckSeconds * 1000 };",
        "_timer = new Timer { Interval = DefaultCheckSeconds * 1000 };",
        "a saved interval is the timer's from the first tick after launch",
    ),
    (
        "check-interval: (1.11.0) the interval is not clamped",
        MODULE,
        "                return (int)Clamp(value, MinCheckSeconds, MaxCheckSeconds);",
        "                return value;",
        "an out-of-range interval clamps to 1 to 30 seconds",
    ),
    (
        "check-interval: (1.11.0) the box is greyed in Notify and Log",
        PANE,
        "                    EnabledWhen = WhileItLooks,",
        '                    EnabledWhen = SettingMode + "=" + AgentMode.ToDisplay(AgentMode.AutoApprove),',
        "the pane's interval box is a 1 to 30 whole-second field",
    ),
    (
        "check-interval: (1.11.0) the transcripts are read on every tick",
        MODULE,
        "            return nowMs - lastReadMs >= (long)(TranscriptEvery - TranscriptSlack).TotalMilliseconds;",
        "            return true;",
        "at a one-second check the transcripts are read every ten seconds",
    ),
    (
        "check-interval: (1.11.0) the transcripts' beat has no slack",
        MODULE,
        "            return nowMs - lastReadMs >= (long)(TranscriptEvery - TranscriptSlack).TotalMilliseconds;",
        "            return nowMs - lastReadMs >= (long)TranscriptEvery.TotalMilliseconds;",
        ("ten seconds less the slack have passed", "a timer firing 10 ms early included"),
    ),
    (
        "codex-card: (1.11.0) the Codex reader mints a new id on every read",
        CDP,
        "if (!kid) {",
        "if (true) {",
        "the Codex reader mints a card id too",
    ),
    (
        "codex-card: (1.11.0) the Codex reader never keeps the id",
        CDP,
        "cardIds.set(card, kid);",
        "",
        "the Codex reader mints a card id too",
    ),
    (
        "codex-card: (1.11.0) the Codex reader keys on the form",
        CDP,
        "var kid = cardIds.get(card);",
        "var kid = cardIds.get(form);",
        "the Codex reader mints a card id too",
    ),
    # ---- agentflow 1.12.0: every Codex card in a panel, and the queue behind a press, in one sweep (the owner's
    # report of 2026-10-21; measured with docs/agentflow/agentflow_codex_card_count.py) ----
    (
        "codex-queue: (1.12.0) the Codex reader reads the first card only",
        CDP,
        "  for (var ci = 0; ci < cards.length; ci++) {\n    var card = cards[ci];",
        "  for (var ci = 0; ci < Math.min(1, cards.length); ci++) {\n    var card = cards[ci];",
        "the Codex reader reads EVERY card",
    ),
    (
        "codex-queue: (1.12.0) ParseCards keeps the first card only",
        CDP,
        "                            if (view != null && view.Options.Count > 0) views.Add(view);",
        "                            if (view != null && view.Options.Count > 0 && views.Count == 0) views.Add(view);",
        "a read of two cards is two views",
    ),
    (
        "codex-queue: (1.12.0) ParseCards drops the reader's blind count",
        CDP,
        "                            blind = counted;",
        "                            blind = 0;",
        "is counted blind beside the reader's own count",
    ),
    (
        # A pressed first card is followed, and the follow finds the second; a REFUSED first card is not, so the
        # witness that fails is the refused-first stack (the first run of this case SURVIVED on the stacked pair alone).
        "codex-queue: (1.12.0) the sweep hands on a panel's first card only",
        CDP,
        "                            foreach (PromptView view in views)\n                            {",
        "                            foreach (PromptView view in views.GetRange(0, 1))\n                            {",
        "a card beside a refused first card is still pressed on the same sweep",
    ),
    (
        "codex-queue: (1.12.0) the click names no card",
        CDP,
        '                .Replace("__CARD__", JsonEncode(cardId ?? ""));',
        '                .Replace("__CARD__", JsonEncode(""));',
        ("the Codex click names the card it was decided on", "each by its own id"),
    ),
    (
        "codex-queue: (1.12.0) Decide presses without naming the card",
        MODULE,
        # Re-anchored by 1.12.3 (agentflow-focus): the press also carries the sweep's panel list.
        "decision.ChosenRaw, 1500, view.Agent, view.CardId, view.Panels,",
        'decision.ChosenRaw, 1500, view.Agent, "", view.Panels,',
        "each by its own id",
    ),
    (
        "codex-queue: (1.12.0) the click takes the first card when it is not told which",
        CDP,
        "  } else if (cards.length === 1) card = cards[0];",
        "  } else if (cards.length >= 1) card = cards[0];",
        "takes an unnamed card only when it is the only one",
    ),
    (
        "codex-queue: (1.12.0) a press is never followed",
        CDP,
        "                            if (followQueue && FollowsQueue(agent))\n",
        "                            if (false)\n",
        "a queue of three Codex requests in one panel is cleared in ONE sweep",
    ),
    (
        "codex-queue: (1.12.0) Claude Code panels are followed too",
        CDP,
        "            return string.Equals(agent, AgentCodex, StringComparison.Ordinal);",
        "            return true;",
        "a Claude Code panel is still read once a sweep",
    ),
    (
        "codex-queue: (1.12.0) the follow hands on a card it already handed on",
        CDP,
        "                    if (view.CardId.Length == 0 || handed.Contains(view.CardId)) continue;",
        "                    if (view.CardId.Length == 0) continue;",
        "never again inside the sweep that pressed it",
    ),
    (
        "codex-queue: (1.12.0) the follow takes a card with no id for a new one",
        CDP,
        "                    if (view.CardId.Length == 0 || handed.Contains(view.CardId)) continue;",
        "                    if (handed.Contains(view.CardId)) continue;",
        "a next card with no element id is not pressed by the follow",
    ),
    (
        # One check where the cap is reached (the first run SURVIVED against a loop condition the in-round check
        # covered for it, so the follow has one check per case now: this one, and the entry check below).
        "codex-queue: (1.12.0) the follow has no cap of its own",
        CDP,
        "                    if (++presses >= QueuePressesPerPanel) return;",
        "                    ++presses;",
        "a queue that never ends is pressed at most",
    ),
    (
        "codex-queue: (1.12.0) the follow starts past the cap",
        CDP,
        "            if (presses >= QueuePressesPerPanel) return;\n",
        "",
        "the read's own presses count toward the cap",
    ),
    (
        "codex-queue: (1.12.0) the follow ignores the sweep's budget",
        CDP,
        "                long stop = Math.Min(quietUntil, budgetMs);",
        "                long stop = quietUntil;",
        "is followed for the sweep's budget and no longer",
    ),
    (
        "codex-queue: (1.12.0) the follow gives up while the next card is still mounting",
        CDP,
        "                if (outcome == ReadOutcome.NoPrompt) continue;",
        "                if (outcome == ReadOutcome.NoPrompt) return;",
        "a queue of three Codex requests in one panel is cleared in ONE sweep",
    ),
    (
        "codex-queue: (1.12.0) the follow hands on a settling card at once",
        CDP,
        "                if (ready.Count == 0) continue;",
        "                if (ready.Count == 0) ready = fresh;",
        "is waited for and pressed once they enable",
    ),
    (
        "codex-queue: (1.12.0) a press does not reopen the window",
        CDP,
        "                quietUntil = clock.ElapsedMilliseconds + QueueQuietMs;\n",
        "",
        "a queue that drips a card every 450 ms",
    ),

    # ---- lane feature/modules-small ----
    # Campaign 2026-10-26, lane modules-small: N-agentflow-enhancements-01. SelfCheckTickBeat runs OnTick INLINE
    # (RunTickInlineForSelfTest) over a growing transcript fixture with an injected clock (TickClockForSelfTest) and
    # counts the folds; each case below makes the tick read the transcripts every time or never after the first.
    # Names carry the "modules-small:" prefix so `--only=modules-small:` runs the lane.
    (
        "modules-small: the tick reads the transcripts on every tick",
        MODULE,
        "            bool readTranscripts = TranscriptsDue(_lastTranscriptReadMs, nowMs);",
        "            bool readTranscripts = true;",
        "folds a transcript that grows every tick only on the ten-second beat",
    ),
    (
        "modules-small: the tick never records its read, so every tick is the first",
        MODULE,
        "            if (readTranscripts) _lastTranscriptReadMs = nowMs;\n",
        "",
        "folds a transcript that grows every tick only on the ten-second beat",
    ),
    (
        "modules-small: the tick records a read on every tick, so none is ever due again",
        MODULE,
        "            if (readTranscripts) _lastTranscriptReadMs = nowMs;\n",
        "            _lastTranscriptReadMs = nowMs;\n",
        "folds a transcript that grows every tick only on the ten-second beat",
    ),
    (
        "modules-small: the worker reads the transcripts whatever the beat decided",
        MODULE,
        "                if (readTranscripts)\n                {\n                    try\n                    {\n                        results = Scan(",
        "                if (readTranscripts || true)\n                {\n                    try\n                    {\n                        results = Scan(",
        "folds a transcript that grows every tick only on the ten-second beat",
    ),
    (
        "modules-small: the worker reads the transcripts only once",
        MODULE,
        "                if (readTranscripts)\n                {\n                    try\n                    {\n                        results = Scan(",
        "                if (readTranscripts && _lastScanResults == null)\n                {\n                    try\n                    {\n                        results = Scan(",
        "folds a transcript that grows every tick only on the ten-second beat",
    ),
    (
        # The seam itself: OnTick ignores the injected clock, so twenty-one ticks a few milliseconds apart in real
        # time read once. Proof that the check's clock is the one OnTick decides by.
        "modules-small: the tick ignores the injected clock",
        MODULE,
        "            long nowMs = TickClockForSelfTest != null ? TickClockForSelfTest() : Environment.TickCount64;",
        "            long nowMs = Environment.TickCount64;",
        "folds a transcript that grows every tick only on the ten-second beat",
    ),
    # ---- lane feature/modules-fixes ----
    # N-host-options-01: a pet change rebuilds the pane through LoadPending, and the answer has to carry the screen's other
    # unapplied edits. Names carry the "modules-fixes:" prefix so `--only=modules-fixes:` runs the lane.
    (
        "modules-fixes: a pet change drops the other unapplied edits again",
        PANE,
        "                return WithPendingEdits(LoadValues(pet), pending);",
        "                return LoadValues(pet);",
        "pending edits: a pet change keeps the other unapplied edits",
    ),
    (
        "modules-fixes: an animation the new pet does not have is carried over",
        PANE,
        "                    if (offered == null) continue;\n                    edit = offered;",
        "                    if (offered == null) offered = edit;\n                    edit = offered;",
        "pending edits: an animation the new pet does not have is not carried over",
    ),
    (
        "modules-fixes: a display-only row is carried from the screen",
        PANE,
        "                if (field.Kind == SettingKind.Info || field.Kind == SettingKind.Header) continue;\n                string edit;",
        "                string edit;",
        "pending edits: a display-only row is rendered afresh, never carried from the screen",
    ),
    # ---- lane feature/agentflow-no-focus-steal (1.12.3) ----
    # The owner's report of 2026-11-02: a press took focus from the card they were working in. SelfCheckFocusHold runs
    # the REAL press, probe and restore expressions in chakra.dll against FakeFocusPage's DOM model behind FakeCdpServer.
    # Names carry the "agentflow-focus:" prefix so `--only=agentflow-focus:` runs the lane.
    # Round 4 (the owner's live failure of 2026-11-02: a Codex card took focus as it MOUNTED, before any press): a STANDING
    # guard installed by every sweep in every agent panel, decided per call, with the 1000 ms trusted-pointer allowance,
    # removed at Shutdown and when auto-approve or the setting goes off. The press-time hold is gone, so retired with it,
    # their promises now carried by the guard cases below: the Claude click holds nothing; the Codex click holds nothing;
    # the session-limit send holds nothing (all three: the sweep never installs the standing guard); the hold's settle
    # timer is never armed, the hold ignores a card still standing, the hard cap is not enforced (no settle, no cap any
    # more); an overlapping press captures the first press's wrapper (a reinstall captures the wrapper); the user's press
    # ends the hold. Earlier rounds retired the safety net's restore cases and the keydown observer.
    (
        "agentflow-focus: the sweep never installs the standing guard",
        CDP,
        "                            try { raw = session.Evaluate(sessionId, guard != null ? GuardedRead(read, guard) : read); }",
        "                            try { raw = session.Evaluate(sessionId, read); }",
        "with the guard on, a Codex approval card that mounts on its own",
    ),
    (
        "agentflow-focus: the guard installs in the webview shell's realm",
        FOCUS,
        "  var d = a.doc, w = d.defaultView;\n  // One MONOTONIC clock",
        "  var d = a.doc, w = window;\n  // One MONOTONIC clock",
        "with the guard on, a Codex approval card that mounts on its own",
    ),
    (
        "agentflow-focus: the guard is removed after the first press",
        CDP,
        '                    if (string.IsNullOrEmpty(result)) return "gone";\n',
        '                    if (string.IsNullOrEmpty(result)) return "gone";\n                    EvaluateIn(session, targetId, FocusGuardRemoveExpression);\n',
        "a press in a card the user is not in leaves focus in the user's card",
    ),
    (
        "agentflow-focus: the live per-call focus check is removed",
        FOCUS,
        "          else if (g.active && t >= g.allowUntil) {\n            var focused = false;\n            try { focused = d.hasFocus(); } catch (e) { }\n            if (!focused) return undefined;",
        "          else if (g.active && t >= g.allowUntil) {\n            var focused = false;\n            if (!focused) return undefined;",
        "the card's own focus call made while the card has focus goes through",
    ),
    (
        "agentflow-focus: select() is not guarded",
        FOCUS,
        "    g.timer = w.setTimeout(lapse, left);\n  };\n  w.__agentflowFocusGuard = g;\n  try {\n    var targets = [[w.HTMLElement, 'focus'], [w.SVGElement, 'focus'], [w.HTMLInputElement, 'select'], [w.HTMLTextAreaElement, 'select']];",
        "    g.timer = w.setTimeout(lapse, left);\n  };\n  w.__agentflowFocusGuard = g;\n  try {\n    var targets = [[w.HTMLElement, 'focus'], [w.SVGElement, 'focus']];",
        "a press in a card the user is not in leaves focus in the user's card",
    ),
    (
        "agentflow-focus: the gesture allowance is removed",
        FOCUS,
        "          else if (g.active && t >= g.allowUntil) {",
        "          else if (g.active) {",
        "with the card guarded, the user's own press on a dropdown that prevents native",
    ),
    (
        "agentflow-focus: the gesture allowance never expires",
        FOCUS,
        "    g.allowUntil = now() + __GESTURE_MS__;\n",
        "    g.allowUntil = Infinity;\n",
        "once the gesture allowance has passed, a background focus in that card is",
    ),
    (
        "agentflow-focus: the input observer acts on the user's event",
        FOCUS,
        "    if (!e || !e.isTrusted) return;\n    g.allowUntil = now() + __GESTURE_MS__;",
        "    if (!e || !e.isTrusted) return;\n    if (e.preventDefault) e.preventDefault();\n    g.allowUntil = now() + __GESTURE_MS__;",
        "the Codex clicker builds and dispatches no key, and the guard's input observer only",
    ),
    (
        "agentflow-focus: a reinstall captures the wrapper",
        FOCUS,
        "  if (g && g.active && g.version === __VERSION__) {",
        "  if (false) {",
        "a sweep's install is a no-op where the guard stands",
    ),
    (
        "agentflow-focus: removal never puts the originals back",
        FOCUS,
        "    try { w.clearTimeout(g.timer); } catch (e) { }\n    for (var ri = 0; ri < inputs.length; ri++) { try { w.removeEventListener(inputs[ri], onInput, true); } catch (e) { } }\n    for (var si = g.saved.length - 1; si >= 0; si--) {\n      var s = g.saved[si];\n      try { if (s.owner[s.name] === s.held) Object.defineProperty(s.owner, s.name, s.descriptor); } catch (e) { }\n",
        "    try { w.clearTimeout(g.timer); } catch (e) { }\n    for (var ri = 0; ri < inputs.length; ri++) { try { w.removeEventListener(inputs[ri], onInput, true); } catch (e) { } }\n    for (var si = g.saved.length - 1; si >= 0; si--) {\n      var s = g.saved[si];\n",
        "removing the guard puts the exact original focus and select methods back",
    ),
    (
        "agentflow-focus: removal leaves the mousedown listener behind",
        FOCUS,
        "    try { w.clearTimeout(g.timer); } catch (e) { }\n    for (var ri = 0; ri < inputs.length; ri++) { try { w.removeEventListener(inputs[ri], onInput, true); }",
        "    try { w.clearTimeout(g.timer); } catch (e) { }\n    for (var ri = 0; ri < inputs.length; ri++) { try { if (inputs[ri] !== 'mousedown') w.removeEventListener(inputs[ri], onInput, true); }",
        "removing the guard puts the exact original focus and select methods back",
    ),
    (
        "agentflow-focus: removal reaches only the webview shell",
        FOCUS,
        "    try { if (frames[fi].contentDocument) docs.push(frames[fi].contentDocument); } catch (e) { }\n  }\n  var removed = 0;",
        "  }\n  var removed = 0;",
        "removing the guard puts the exact original focus and select methods back",
    ),
    (
        "agentflow-focus: Shutdown does not take the guard out",
        MODULE,
        "                    CdpApprover.RemoveFocusGuard(guardPort, 1000);\n",
        "",
        "Shutdown takes the standing guard out of every panel",
    ),
    (
        "agentflow-focus: the setting off is not honoured",
        MODULE,
        "            get { return Enabled && AutoApprove && KeepCardsFromTakingFocus; }",
        "            get { return Enabled && AutoApprove; }",
        ("the guard is wanted by default while approving, and not once the setting is",
         "turning the setting off takes the guard out of every panel"),
    ),
    (
        "agentflow-focus: the off path never removes the guard",
        MODULE,
        "            int removed = CdpApprover.RemoveFocusGuard(port, 1500);",
        "            int removed = 0;",
        "turning the setting off takes the guard out of every panel",
    ),
    (
        "agentflow-focus: the Codex click dispatches a key",
        CDP,
        "  agentflowNoteAct(a.doc, __ACTION__);\n  b.click();",
        "  agentflowNoteAct(a.doc, __ACTION__);\n  b.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));\n  b.click();",
        "the Codex clicker builds and dispatches no key",
    ),
    (
        "agentflow-focus: the detection ignores whether the card had focus at the act",
        FOCUS,
        "  if (!act.background) return 'was-focused';\n",
        "",
        "a press that found the user already in the card writes no detection line",
    ),
    (
        # Re-pointed by bd-w7-agentflow-1 (N-audit-1106-111): the record is looked up by id in the window's act history,
        # so taking another press's record is the lookup taking the latest act whatever its id.
        "agentflow-focus: the detection takes another press's record",
        FOCUS,
        "  for (var ai = 0; acts && ai < acts.length; ai++) if (acts[ai] && acts[ai].id === __ACTION__) act = acts[ai];",
        "  for (var ai = 0; acts && ai < acts.length; ai++) if (acts[ai]) act = acts[ai];",
        "the pressed panel's record answers only for its own press",
    ),
    (
        # Re-pointed by bd-w7-agentflow-1 (N-audit-1106-111): the look is made once after the sweep and marks the
        # press it answers for; the line is written from that mark.
        "agentflow-focus: the detection line is never written",
        FOCUS,
        '                        look.Moved = string.Equals(moved, "moved", StringComparison.Ordinal);',
        "                        look.Moved = false;",
        "a focus no in-page guard reaches (an extension's reveal) is reported",
    ),
    (
        "agentflow-focus: the sweep does not hand its panel list to the press",
        CDP,
        "                                view.Panels = panels;\n                                if (!HandleCard(view, agent, handle, handed, pressedNotes, refusals)) continue;\n                                pressedHere++;",
        "                                if (!HandleCard(view, agent, handle, handed, pressedNotes, refusals)) continue;\n                                pressedHere++;",
        "a focus no in-page guard reaches (an extension's reveal) is reported",
    ),
    # Round 5 (Codex's review of c7cd714, minimal by the owner's call): the in-page LEASE, renewed on the read every sweep
    # already sends; the cleanup fallback for every lifecycle failure. And the degraded-install line.
    (
        "agentflow-focus: the lease never expires",
        FOCUS,
        "  g = { active: true, version: __VERSION__, allowUntil: 0, saved: [], expiresAt: now() + __LEASE_MS__, timer: 0 };",
        "  g = { active: true, version: __VERSION__, allowUntil: 0, saved: [], expiresAt: Infinity, timer: 0 };",
        "with the page's timers stalled, the first call past the lease goes through",
    ),
    (
        "agentflow-focus: the sweep does not renew the lease",
        FOCUS,
        "    g.expiresAt = now() + __LEASE_MS__;\n    return 'kept';",
        "    return 'kept';",
        "every sweep renews the lease on the read it already sends",
    ),
    (
        "agentflow-focus: expiry does not restore exactly",
        FOCUS,
        "    if (left <= 0) { g.remove(); return; }",
        "    if (left <= 0) { g.active = false; return; }",
        "a guard nobody renews lapses on its own within one lease, restoring exactly",
    ),
    (
        "agentflow-focus: a call past the lease still suppresses",
        FOCUS,
        "          if (g.active && t >= g.expiresAt) g.remove();\n          else if",
        "          if (false) g.remove();\n          else if",
        "with the page's timers stalled, the first call past the lease goes through",
    ),
    (
        "agentflow-focus: a failed install is not reported",
        FOCUS,
        "            else if (outcome == \"failed\") guard.Failed.Add(new KeyValuePair<string, string>(targetId, agent));\n",
        "",
        "a panel where the guard could not be installed is reported once as not protected",
    ),
    # Round 6 (Codex's recheck of 8c24240): a guard from another build is replaced, not renewed; one monotonic clock; a
    # panel that does not answer is unconfirmed, not a failed install.
    (
        "agentflow-focus: a guard from another build is kept and renewed",
        FOCUS,
        "  if (g && g.active) {\n    try { if (typeof g.remove === 'function') g.remove(); } catch (e) { }\n    if (w.__agentflowFocusGuard === g) return 'failed';\n  }\n",
        "",
        "a round-4 guard (no version, no lease) found by this build is removed exactly and",
    ),
    (
        "agentflow-focus: the guard's clock is the wall clock",
        FOCUS,
        "  var now = function () { return w.performance.now(); };",
        "  var now = function () { return Date.now(); };",
        "with the wall clock set back an hour, the gesture allowance still closes after a second",
    ),
    (
        "agentflow-focus: a panel that does not answer is not reported",
        CDP,
        "                            if (guard != null) guard.Unconfirmed.Add(new KeyValuePair<string, string>(targetId, agent));\n                            continue;",
        "                            continue;",
        "a panel whose attach is refused is reported once as unconfirmed",
    ),
    # ---- burndown/agentflow-1 ----
    (
        "bd-agentflow-1: Log mode plays the notification sound again (N-audit-1106-006)",
        MODULE,
        "            bool wantsSound = NotifySoundOn && speaksInMode;",
        "            bool wantsSound = NotifySoundOn;",
        "(N-audit-1106-006) Log mode neither chimes nor animates",
    ),
    (
        "bd-agentflow-1: Log mode plays the animation again (N-audit-1106-006)",
        MODULE,
        "            bool wantsAnimation = Animate && speaksInMode;",
        "            bool wantsAnimation = Animate;",
        "(N-audit-1106-006) Log mode neither chimes nor animates",
    ),
    (
        "bd-agentflow-1: the session-limit last look ignores the mode (N-audit-1106-007)",
        SESSIONLIMIT_MODULE,
        "                    if (_shuttingDown || !LimitMayType(PauseAtLimit, Mode)) break;",
        "                    if (_shuttingDown || !PauseAtLimit) break;",
        "(N-audit-1106-007) in Log mode, with the switch on, the step types into no panel",
    ),
    (
        "bd-agentflow-1: the session-limit switch is taken without the mode (N-audit-1106-007)",
        SESSIONLIMIT_MODULE,
        "            return pauseAtLimit && AgentMode.Speaks(mode);",
        "            return pauseAtLimit;",
        ("(N-audit-1106-007) the tick's snapshot takes the mode with the switch",
         "(N-audit-1106-007) in Log mode, with the switch on, the step types into no panel"),
    ),
    # ---- burndown/w3-agentflow-1 ----
    (
        "bd-w3-agentflow-1: the create-a-Claude-project header row is gone (N-fulltier-1107-03)",
        MODULE,
        '            new KeyValuePair<string, string>("create the claude project", "a new project and its message"),\n',
        "",
        "(N-fulltier-1107-03) a message that creates a Claude project is named",
    ),
    (
        "bd-w3-agentflow-1: the send-to-a-Claude-project header row is gone (N-fulltier-1107-03)",
        MODULE,
        '            new KeyValuePair<string, string>("send this message to the claude project",\n'
        '                                             "a message to a project"),\n',
        "",
        "(N-fulltier-1107-03) a message to an existing Claude project is named",
    ),
    (
        # Re-pointed by bd-w7-agentflow-1: the focus line left Decide's return (N-audit-1106-111), so this line ends it.
        "bd-w3-agentflow-1: a click that did not land carries the pressing reason again (N-audit-1106-096)",
        MODULE,
        '                   + ": " + (pressed ? decision.Reason : NotPressedReason(decision, outcome));\n',
        '                   + ": " + decision.Reason;\n',
        "(N-audit-1106-096) a click that did not land says it did not press",
    ),
    (
        "bd-w3-agentflow-1: the pane's auto-approve switch forgets nothing again (N-audit-1106-099, -100)",
        MODULE,
        "                    if (AgentMode.Presses(Mode) != pressedBefore) PressingSwitched();\n",
        "                    if (false) PressingSwitched();\n",
        ("(N-audit-1106-100) switching it on from the pane discards the last probe too",
         "(N-audit-1106-099) switching it on from the pane clears a stand-down",
         "(N-audit-1106-099) ...and so does switching it off from the pane"),
    ),
    (
        "bd-w3-agentflow-1: every pane Save counts as an auto-approve switch (N-audit-1106-099, -100)",
        MODULE,
        "                    if (AgentMode.Presses(Mode) != pressedBefore) PressingSwitched();\n",
        "                    if (true) PressingSwitched();\n",
        "(N-audit-1106-099, -100) a pane Save that leaves the mode where it was forgets nothing",
    ),
    # ---- burndown/w4-agentflow-1 ----
    (
        "bd-w4-agentflow-1: the tick keeps the last session-limit figure once the port is gone (N-audit-1106-094)",
        MODULE,
        "                            _limitLine = LimitNotAnsweringLine;\n                            _limitTray = LimitNotAnsweringTray;\n",
        "",
        ("(N-audit-1106-094) with VS Code not answering, the tray's session-limit row says it was not read",
         "(N-audit-1106-094) ...and so do the Status card's limit row"),
    ),
    (
        "bd-w4-agentflow-1: the watch waits out its minute after the port comes back (N-audit-1106-094)",
        MODULE,
        "                    _limitWatch.ReadOnNextLook();\n",
        "",
        "(N-audit-1106-094) ...and the first tick that finds the port again reads the panels at once",
    ),
    (
        "bd-w4-agentflow-1: the pass decides on the tick's snapshot of the all-projects box again (N-audit-1106-095)",
        MODULE,
        "                    bool allProjects = _allProjects && (AllProjectsNow == null || AllProjectsNow());\n",
        "                    bool allProjects = _allProjects;\n",
        "(N-audit-1106-095) a for-all-projects box unticked while the prompt was read",
    ),
    (
        "bd-w4-agentflow-1: a pane Save leaves the opt-in mirrors where Init set them (N-audit-1106-095)",
        MODULE,
        "            MirrorWiderOptIns();\n            bool ok = _settings.Save();",
        "            bool ok = _settings.Save();",
        "(N-audit-1106-095) ...and unticking them on the pane reaches it at once",
    ),
    (
        "bd-w4-agentflow-1: a screen notice held by the pause is silent in the log again (N-audit-1106-098)",
        MODULE,
        "                LogScreenHeldBack(\"held back a screen notice about \" + seen.Subject + \": \" + paused);\n",
        "",
        "(N-audit-1106-098) a screen notice held by the death-loop pause is said in the log once",
    ),
    (
        "bd-w4-agentflow-1: the focus guard's once-said set is never pruned again (N-audit-1106-101)",
        MODULE,
        "            _guardDegradedSaid.IntersectWith(ticket.Listed);\n",
        "",
        "(N-audit-1106-101) a panel reported as not protected is forgotten once no sweep lists it",
    ),
    (
        "bd-w4-agentflow-1: the sweep leaves the guard ticket's panel list empty (N-audit-1106-101)",
        CDP,
        "            if (guard != null) guard.Listed.AddRange(panels);\n",
        "",
        "WITNESS (N-audit-1106-101) the sweep's ticket lists every agent panel it found",
    ),
    (
        "bd-w4-agentflow-1: the tray toggle promises single-call approvals whatever the boxes say (N-audit-1106-102)",
        MODULE,
        "                    ? AutoApproveOnSpeech(ApproveForAllProjects, ApproveSimilarCommands)\n",
        "                    ? \"Auto-approve is on. I will only press single-call approvals.\"\n",
        "(N-audit-1106-102) switching auto-approve on from the tray with the all-projects box ticked",
    ),
    (
        "bd-w4-agentflow-1: Disable leaves the real file's port value behind (N-audit-1106-103)",
        VSCODE,
        "            int cut = ValueEnd(blanked, valueStart);",
        "            int cut = valueStart;",
        "(N-audit-1106-103) Disable on the real file, which already asks for a port",
    ),
    (
        "bd-w4-agentflow-1: EndSweep drops no card that went away (N-audit-1106-104)",
        BUDGETPRESS,
        "                if (!stillListed || (wasRead && !_seen.Contains(entry.Key))) gone.Add(entry.Key);",
        "                if (false) gone.Add(entry.Key);",
        "WITNESS (N-audit-1106-104) a prompt that goes away each time never trips the repeat cap",
    ),
    (
        "bd-w4-agentflow-1: the card element leaves the press signature (N-audit-1106-104)",
        BUDGETPRESS,
        "            if (!string.IsNullOrEmpty(cardId)) {",
        "            if (false) {",
        "WITNESS (N-audit-1106-104) a run of compound-command prompts",
    ),
    (
        "bd-w4-agentflow-1: the detector takes the last-listed outstanding call (N-audit-1106-105)",
        DETECTOR,
        "                if (oldest == null || call.StartedUtc < oldest.StartedUtc) oldest = call;",
        "                oldest = call;",
        "the OLDEST outstanding call is the blocker, listed between two newer ones",
    ),
    (
        "bd-w4-agentflow-1: the session-limit step counts the panels planned again (N-audit-1106-106)",
        SESSIONLIMIT_MODULE,
        "                int asked = results.Count;\n",
        "                int asked = plan.SendTo.Count;\n",
        ("(N-audit-1106-106) a step stopped before its first panel says so",
         "(N-audit-1106-106) the log and the notice count the one panel asked"),
    ),
    (
        "bd-w4-agentflow-1: the sessions row ignores the Watch switches again (N-audit-1106-107)",
        MODULE,
        "            _sessionsLine = SessionsLine(results, scannedClaude, scannedCodex, _screenPrompts);",
        "            _sessionsLine = SessionsLine(results);",
        "(N-audit-1106-107) ...and the row Apply writes from a scan names it too",
    ),
    (
        "bd-w4-agentflow-1: the pet dropdown keys pets by display name again (N-audit-1106-109)",
        PANE,
        "                    foreach (string id in ids) rows[id] = rows[id] + \" (\" + id + \")\";",
        "                    foreach (string id in ids) rows[id] = rows[id] + \"\";",
        ("(N-audit-1106-109) two installed pets with the same name are two rows",
         "(N-audit-1106-109) ...and a stored choice of the second is shown as itself"),
    ),
    # ---- burndown/w5-agentflow-1 ----
    # "bd-w5-agentflow-1:" for one --only.
    (
        # The read-without-the-card half of EndSweep goes, the closed-panel half stays: only an empty sweep that READ the
        # panel can tell this apart, which is what the rewritten SelfCheckApprover witness now drives.
        "bd-w5-agentflow-1: EndSweep keeps a card its panel was read without (N-bd-w4-agentflow-1-01)",
        BUDGETPRESS,
        "                if (!stillListed || (wasRead && !_seen.Contains(entry.Key))) gone.Add(entry.Key);",
        "                if (!stillListed) gone.Add(entry.Key);",
        "(N-bd-w4-agentflow-1-01) ...while the same card seen again after an empty sweep is a new prompt",
    ),
    (
        "bd-w5-agentflow-1: the About Codex note claims clicks in every mode again (N-audit-1106-110)",
        PANE,
        "            string opening = AgentMode.Presses(Mode)\n",
        "            string opening = true\n",
        "(N-audit-1106-110) outside auto-approve the Codex note does not say its prompts are clicked for you already",
    ),
    (
        "bd-w5-agentflow-1: a prefix rule's * stops at a line break again (N-audit-1106-112)",
        RULES,
        "inner.Length - 2)) + \"( [\\\\s\\\\S]*)?\\\\)\";",
        "inner.Length - 2)) + \"( .*)?\\\\)\";",
        ("WITNESS (N-audit-1106-112) a prefix rule covers a command whose quoted argument spans lines",
         "(N-audit-1106-112) a heredoc commit the user allowed is would-allow through EvaluateCall"),
    ),
    (
        "bd-w5-agentflow-1: a mid-rule * stops at a line break again (N-audit-1106-112)",
        RULES,
        "            return EscapeLiteral(normalized).Replace(\"*\", \"[\\\\s\\\\S]*\");",
        "            return EscapeLiteral(normalized).Replace(\"*\", \".*\");",
        "(N-audit-1106-112) a mid-rule wildcard spans a line break too",
    ),
    (
        "bd-w5-agentflow-1: Inspect probes a port argv.json names that the module does not read (N-audit-1106-114)",
        VSCODE,
        "            if (expectedPort > 0 && report.Port != expectedPort)\n",
        "            if (false)\n",
        "(N-audit-1106-114) argv.json asking for another port than the module reads is OtherPort",
    ),
    (
        "bd-w5-agentflow-1: the Inert sentence offers the rewrite to argv.json's own port again (N-audit-1106-114)",
        VSCODE,
        "                                + rewriteTo.ToString(CultureInfo.InvariantCulture)\n",
        "                                + report.Port.ToString(CultureInfo.InvariantCulture)\n",
        "(N-audit-1106-114) the Inert sentence offers the rewrite to the port Enable writes",
    ),
    (
        "bd-w5-agentflow-1: the tick inspects argv.json without the module's port (N-audit-1106-114)",
        MODULE,
        "                        SetupReport report = VsCodeSetup.Inspect(argvPathNow, 200, cdpPort);\n",
        "                        SetupReport report = VsCodeSetup.Inspect(argvPathNow, 200);\n",
        "(N-audit-1106-114) the tick reads argv.json naming another port as not answering",
    ),
    (
        # N-agentflow-focus-01 (A0304): the existing focus case on this line keeps the isTrusted test in its replacement.
        "bd-w5-agentflow-1: the gesture allowance opens on an untrusted press (N-agentflow-focus-01)",
        FOCUS,
        "    if (!e || !e.isTrusted) return;\n    g.allowUntil = now() + __GESTURE_MS__;",
        "    if (!e) return;\n    g.allowUntil = now() + __GESTURE_MS__;",
        "(N-agentflow-focus-01) a pointer press the card's own script dispatches opens no gesture allowance",
    ),
    (
        "bd-w5-agentflow-1: an attach that throws is not counted as unconfirmed (N-agentflow-focus-02)",
        CDP,
        "                            if (guard != null) guard.Unconfirmed.Add(new KeyValuePair<string, string>(targetId, agent));\n                            throw;",
        "                            throw;",
        "(N-agentflow-focus-02) a panel whose attach throws is reported once as unconfirmed",
    ),
    # ---- burndown/w6-agentflow-1 ----
    # "bd-w6-agentflow-1:" for one --only.
    (
        # N-cxr-w34-05: the tick's callback hands Apply the switches its scan ran with; read live at the callback, a
        # Watch Codex toggled between the worker and its UI half contradicts the scan in both directions.
        "bd-w6-agentflow-1: the tick's Apply reads the Watch switches at the callback again (N-cxr-w34-05)",
        MODULE,
        "                            Apply(forApply, forWatchClaude, forWatchCodex);",
        "                            Apply(forApply, WatchClaude, WatchCodex);",
        ("(N-cxr-w34-05) a scan that read Codex, applied after Watch Codex went off",
         "(N-cxr-w34-05) a scan that did not read Codex, applied after Watch Codex came on"),
    ),
    (
        "bd-w6-agentflow-1: the sessions row reads the live switches instead of the scan's (N-cxr-w34-05)",
        MODULE,
        "            _sessionsLine = SessionsLine(results, scannedClaude, scannedCodex, _screenPrompts);",
        "            _sessionsLine = SessionsLine(results, WatchClaude, WatchCodex, _screenPrompts);",
        ("(N-cxr-w34-05) a scan that read Codex, applied after Watch Codex went off",
         "(N-cxr-w34-05) a scan that did not read Codex, applied after Watch Codex came on"),
    ),
    (
        "bd-w6-agentflow-1: the Codex usage row reads the live switch instead of the scan's (N-cxr-w34-05)",
        MODULE,
        "            _codexLine = CodexStatusLine(results, scannedCodex, LimitClock(),",
        "            _codexLine = CodexStatusLine(results, WatchCodex, LimitClock(),",
        ("(N-cxr-w34-05) a scan that read Codex, applied after Watch Codex went off",
         "(N-cxr-w34-05) a scan that did not read Codex, applied after Watch Codex came on"),
    ),
    (
        # N-cxr-w34-04: one round is the old per-pet test against display names, which leaves a generated row equal to
        # another pet's literal name.
        "bd-w6-agentflow-1: the pet rows are suffixed in one round again (N-cxr-w34-04)",
        PANE,
        "            for (int round = 0; round <= rows.Count; round++)",
        "            for (int round = 0; round < 1; round++)",
        "(N-cxr-w34-04) a pet literally named as another's generated row has a row of its own",
    ),
    (
        "bd-w6-agentflow-1: a type id is matched in the same pass as the rows again (N-cxr-w34-04)",
        PANE,
        "                if (type != null && string.Equals(RowOf(type, rows), display, StringComparison.OrdinalIgnoreCase))",
        "                if (type != null && (string.Equals(RowOf(type, rows), display, StringComparison.OrdinalIgnoreCase)"
        " || string.Equals(type.TypeId, display, StringComparison.OrdinalIgnoreCase)))",
        "(N-cxr-w34-04) a row is matched before a type id",
    ),
    # ---- burndown/w7-agentflow-1 ----
    # "bd-w7-agentflow-1:" for one --only. N-audit-1106-111: the focus look is made once per sweep, after the sweep has
    # closed its connection, and finds its press by id in the window's act history.
    (
        # The defect itself: each press made while another panel had focus waits the look's 800 ms again, inside the
        # sweep's six-second connection, and ten such presses outlive it.
        "bd-w7-agentflow-1: a press waits for the focus look inside the sweep again (N-audit-1106-111)",
        CDP,
        '                    if (elsewhere && string.Equals(result, "clicked", StringComparison.Ordinal)) focusLook = action;',
        '                    if (elsewhere && string.Equals(result, "clicked", StringComparison.Ordinal)) { Thread.Sleep(FocusCheckAfterMs); focusLook = action; }',
        "(N-audit-1106-111) ten Codex cards in two panels, pressed while the user works in a third",
    ),
    (
        "bd-w7-agentflow-1: the focus look waits again for every panel it asks (N-audit-1106-111)",
        FOCUS,
        "                        string moved = EvaluateIn(session, look.Panel, ForAction(FocusMovedTemplate, look.Action));",
        "                        if (wait != null) wait(FocusCheckAfterMs);\n"
        "                        string moved = EvaluateIn(session, look.Panel, ForAction(FocusMovedTemplate, look.Action));",
        "(N-audit-1106-111) ...and the look at where focus went waits once for the sweep",
    ),
    (
        "bd-w7-agentflow-1: the act record is one slot again (N-audit-1106-111)",
        FOCUS,
        "    while (acts.length > __ACT_HISTORY__) acts.shift();",
        "    while (acts.length > 1) acts.shift();",
        "(N-audit-1106-111) a press that took focus is still reported after a later press in the same",
    ),
    (
        "bd-w7-agentflow-1: every queued press in a panel is looked at (N-audit-1106-111)",
        FOCUS,
        "                    if (look != null && !string.IsNullOrEmpty(look.Panel) && panels.Add(look.Panel)) asked.Add(look);",
        "                    if (look != null && !string.IsNullOrEmpty(look.Panel)) asked.Add(look);",
        "(N-audit-1106-111) focus that reached a panel after two presses there is said once",
    ),
    (
        "bd-w7-agentflow-1: the sweep's note is not rebuilt from the amended press lines (N-audit-1106-111)",
        MODULE,
        "            if (pass.NoteFocusMoved(timeoutMs) && string.Equals(note, joined, StringComparison.Ordinal))\n"
        "                note = string.Join(\" | \", pass.PressNotes.ToArray());\n",
        "            pass.NoteFocusMoved(timeoutMs);\n",
        "a focus no in-page guard reaches (an extension's reveal) is reported on the press's",
    ),
    # ---- lane 1108-t ---- N-bd-int-w3-21: the broker-observation checks AgentFlow 1.12.5 ships (BROKER_PROMPT_CENSUS and
    # BROKER_PROMPT_MULTIPLE_CARDS, AgentFlowModule.BrokerObservation.cs) were proven only by the five hand-run controls
    # docs/agentbroker-180-validation.md records (census handoff, directory completeness, target-row completeness, panel
    # readability, card identity). Each is a case here, so a later harness run re-proves them. "lane 1108-t:" for one --only.
    (
        "lane 1108-t: the sweep never hands its census to the prompt count (N-bd-int-w3-21)",
        MODULE,
        "            pass.CompletePromptObservation(census.Complete);\n",
        "            pass.CompletePromptObservation(true);\n",
        ("BROKER_PROMPT_CENSUS: missing-browser distinguishes", "BROKER_PROMPT_CENSUS: bad-list distinguishes",
         "BROKER_PROMPT_CENSUS: bad-target distinguishes", "BROKER_PROMPT_CENSUS: attach-refused distinguishes",
         "BROKER_PROMPT_CENSUS: no-answer distinguishes", "BROKER_PROMPT_CENSUS: unreachable distinguishes",
         "BROKER_PROMPT_CENSUS: evaluation-error distinguishes", "BROKER_PROMPT_CENSUS_UNREADABLE_CARD:"),
    ),
    (
        "lane 1108-t: a target directory that is not a list reads as complete (N-bd-int-w3-21)",
        CDP,
        "                    if (document.RootElement.ValueKind != JsonValueKind.Array) return claude;\n",
        "                    if (document.RootElement.ValueKind != JsonValueKind.Array) { complete = true; return claude; }\n",
        "BROKER_PROMPT_CENSUS: bad-list distinguishes",
    ),
    (
        "lane 1108-t: a directory row without an id or url reads as complete (N-bd-int-w3-21)",
        CDP,
        "                        { validRows = false; continue; }\n",
        "                        { continue; }\n",
        "BROKER_PROMPT_CENSUS: bad-target distinguishes",
    ),
    # Panel readability: a panel that gave no answer or could not be reached counts as read.
    (
        "lane 1108-t: an unanswered or unreachable panel counts as read (N-bd-int-w3-21)",
        CDP,
        "                            if (outcome == ReadOutcome.NoAnswer\n"
        "                                || outcome == ReadOutcome.Unreachable) continue;\n",
        "                            if (outcome == ReadOutcome.NoAnswer\n"
        "                                || outcome == ReadOutcome.Unreachable) { if (census != null) census.Read.Add(targetId); continue; }\n",
        ("BROKER_PROMPT_CENSUS: no-answer distinguishes", "BROKER_PROMPT_CENSUS: unreachable distinguishes"),
    ),
    (
        "lane 1108-t: a panel with an unreadable card reports a complete census (N-agentflow-census-unreadable-card-01)",
        CDP,
        "census.Complete = targetsComplete && !sawUnreadableCard && census.Listed.TrueForAll(census.Read.Contains);",
        "census.Complete = targetsComplete && census.Listed.TrueForAll(census.Read.Contains);",
        "BROKER_PROMPT_CENSUS_UNREADABLE_CARD:",
    ),
    (
        "lane 1108-t: two cards in one panel count as one prompt (N-bd-int-w3-21)",
        MODULE,
        "                    else codexPromptCards.Add((view.TargetId, view.CardId));\n",
        "                    else codexPromptCards.Add((view.TargetId, \"\"));\n",
        "BROKER_PROMPT_MULTIPLE_CARDS: two distinct waiting cards in one panel count as two prompts",
    ),
    # ---- lane bl/d ----
    # N-audit-1106-093: Shutdown removes the focus guard on its caller's thread again (the removal runs inline).
    (
        "lane bl/d: Shutdown removes the focus guard on its caller's thread (N-audit-1106-093)",
        MODULE,
        "                ShutdownGuardRemovalForSelfTest = System.Threading.Tasks.Task.Run(delegate\n"
        "                {\n"
        "                    ShutdownGuardRemovalThreadForSelfTest = Environment.CurrentManagedThreadId;\n"
        "                    CdpApprover.RemoveFocusGuard(guardPort, 1000);\n"
        "                });\n",
        "                ShutdownGuardRemovalThreadForSelfTest = Environment.CurrentManagedThreadId;\n"
        "                CdpApprover.RemoveFocusGuard(guardPort, 1000);\n"
        "                ShutdownGuardRemovalForSelfTest = System.Threading.Tasks.Task.CompletedTask;\n",
        "Shutdown hands the guard's removal to a worker",
    ),
    # ---- lane bl/d round 2 ---- N-audit-1106-108 (owner decision (A), with (B)'s wording when the screen was not read).
    (
        "lane bl/d r2: the sessions row ignores the prompts read on screen (N-audit-1106-108)",
        STATUS,
        "            int waiting = screenPrompts.HasValue ? Math.Max(0, screenPrompts.Value) : 0;\n",
        "            int waiting = 0;\n",
        "a prompt read on screen counts as waiting though its session's transcript is in an auto mode",
    ),
    (
        "lane bl/d r2: the sessions row counts a VS Code session's transcript beside the screen read (N-audit-1106-108)",
        STATUS,
        "                bool onScreen = screenPrompts.HasValue && AgentHosts.ScreenReads(detection.Session);\n",
        "                bool onScreen = false;\n",
        "with the screen read, a VS Code session is counted from the screen and every other one from its transcript",
    ),
    (
        "lane bl/d r2: with no screen read the sessions row claims None for sessions nothing judged (N-audit-1106-108)",
        STATUS,
        "                               : \"None waiting that the transcripts can show; \")\n",
        "                               : \"None waiting on a prompt; \")\n",
        "with no screen read the row says what it could not judge instead of None",
    ),
    (
        "lane bl/d r2: with the screen read, None does not say the unjudged sessions are outside VS Code (N-audit-1106-108)",
        STATUS,
        "                   + (screenRead ? \" outside VS Code\" : \"\") + (unjudged == 1 ? \" is\" : \" are\") + \" not judged.\";\n",
        "                   + (unjudged == 1 ? \" is\" : \" are\") + \" not judged.\";\n",
        "with the screen read, None names the sessions outside VS Code that nothing judged",
    ),
    # ---- lane 1201-afguard ---- AgentFlow's no-real-input guard (CdpGuard.cs), after a self-test reached the owner's real
    # editor on 2026-11-30. EVERY CASE HERE IS SAFE BY CONSTRUCTION: this harness runs the WHOLE --module-selftest=agentflow
    # for each case (run_selftest), so it cannot limit a mutant to the guard's own checks, and no mutant below lets a
    # connection reach VS Code's default port. For that reason the guard REMOVED outright is not a case; "HttpGet skips the
    # guard for a dynamic-range port" stands in for it (the fakes listen in 49152-65535, the editor's 9321 stays refused),
    # and the WebSocket case is safe because a socket URL comes only from a /json/version GET the guard admitted. A failing
    # SelfCheckCdpGuard also stops the run before any other group (it is first and the one group that returns false).
    # "lane 1201-afguard:" for one --only.
    (
        "lane 1201-afguard: HttpGet skips the guard for a dynamic-range port (stand-in for the guard removed)",
        CDP,
        'if (!CdpGuard.Admits(url, "an HTTP GET")) return null;',
        'if (new Uri(url).Port < 49152 && !CdpGuard.Admits(url, "an HTTP GET")) return null;',
        "cdp guard (a, http)",
    ),
    (
        "lane 1201-afguard: the WebSocket connect no longer asks the guard",
        CDP,
        'if (!CdpGuard.Admits(url, "a WebSocket connect")) throw new WebSocketException(',
        'if (false) throw new WebSocketException(',
        "cdp guard (a, websocket)",
    ),
    (
        "lane 1201-afguard: the setup probe skips the guard for a dynamic-range port",
        VSCODE,
        'if (!CdpGuard.AdmitsPort(port, CdpGuard.WhatProbe)) return false;',
        'if (port < 49152 && !CdpGuard.AdmitsPort(port, CdpGuard.WhatProbe)) return false;',
        "cdp guard (a, probe)",
    ),
    (
        "lane 1201-afguard: every refusal is logged, not the first per port",
        CDPGUARD,
        'if (!RefusalSaid.Add(port)) return;',
        'RefusalSaid.Add(port);',
        "cdp guard (a, log)",
    ),
    (
        "lane 1201-afguard: a fake CDP server no longer registers its port",
        FAKECDP,
        'CdpGuard.Register(IPAddress.Loopback, Port);',
        '_ = Port;',
        "WITNESS cdp guard (b)",
    ),
    # The Codex review of the guard (lanes/broker/REVIEW-afguard.md): the guarded transport, the exact address, the
    # argv.json read. The redirect and the client choice are caught twice, in memory and on the wire, by design.
    (
        "lane 1201-afguard: the guarded transport follows redirects",
        CDP,
        'new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }',
        'new SocketsHttpHandler { AllowAutoRedirect = true, UseProxy = false }',
        ("cdp guard (transport, redirect)", "cdp guard (a, redirect)"),
    ),
    (
        "lane 1201-afguard: the guarded transport uses a proxy",
        CDP,
        'new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }',
        'new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = true }',
        "cdp guard (transport, proxy)",
    ),
    (
        "lane 1201-afguard: a guarded GET goes through the shipped client",
        CDP,
        'return guarded ? GuardedTransport.Client : Http;',
        'return Http;',
        ("cdp guard (transport, select)", "cdp guard (a, redirect)"),
    ),
    (
        "lane 1201-afguard: a guarded WebSocket handshake goes through ClientWebSocket's own handler",
        CDP,
        'return guarded ? GuardedTransport.Invoker : null;',
        'return null;',
        # Twice, like the GET's: ClientWebSocket's own handshake follows the bouncer's 302, which is why the guard
        # routes it through its own handler.
        ("cdp guard (transport, select)", "cdp guard (a, redirect)"),
    ),
    (
        "lane 1201-afguard: a registration admits its port on every loopback address",
        CDPGUARD,
        'return address + "|" + port.ToString(CultureInfo.InvariantCulture);',
        'return "|" + port.ToString(CultureInfo.InvariantCulture);',
        "cdp guard (address)",
    ),
    # ---- lane 1201-afguard rework (Codex B's REWORK of 7e046682) ----
    (
        "lane 1201-afguard rework: the allowance admits a listener another process owns or shares",
        CDPGUARD,
        'if (owners.Count != 1 || owners[0] != listener.Pid) return false;   // nobody, another process, or shared',
        'if (owners.Count == 0) return false;',
        "cdp guard (allowance, unowned)",
    ),
    (
        "lane 1201-afguard rework: the allowance admits a named process that has exited or whose pid was reused",
        CDPGUARD,
        'if (created == null || created.Value != listener.CreationFileTime) return false;   // gone, or the pid reused',
        'if (false) return false;',
        "cdp guard (allowance, expired)",
    ),
    (
        "lane 1201-afguard rework: a malformed allowance record is skipped instead of refusing them all",
        CDPGUARD,
        'return new List<TestListener>();   // one malformed record refuses them all',
        'continue;',
        "cdp guard (allowance, malformed)",
    ),
    (
        "lane 1201-afguard rework: a predicate case's own scope shares the transports' registry",
        CDPGUARD,
        'return new CdpAdmission(new Dictionary<string, int>(StringComparer.Ordinal), () => true, () => listed,',
        'return new CdpAdmission(CdpGuard.Shared.Registry, () => true, () => listed,',
        "cdp guard (isolation)",
    ),
    (
        # Re-pointed by the rework: the text scan it broke is gone; JsoncPortReader parses the whole document.
        "lane 1201-afguard: an argv.json port that cannot be told reads as no port",
        JSONC,
        'if (found > 1 || value == null) return false;',
        'if (found > 1) return false; if (value == null) return true;',
        "cdp guard (allowance, jsonc): an argv.json whose port cannot be told",
    ),
    (
        "lane 1201-afguard rework: an argv.json whose root object never closes reads as no port",
        JSONC,
        'if (reader.AtEnd) return false;   // an interrupted save: the root object never closed',
        'if (reader.AtEnd) break;',
        "cdp guard (jsonc, truncated)",
    ),
    (
        "lane 1201-afguard rework: a block comment that never closes is read as ending the document",
        JSONC,
        'if (close < 0) throw new FormatException("an unterminated block comment");',
        'if (close < 0) { _at = _text.Length; continue; }',
        "cdp guard (jsonc, comment)",
    ),
    (
        # Codex B's review of 6d6dd9cb: the reader that shipped there, a // comment ended at LF alone.
        "lane 1201-afguard rework: a // comment ends at LF only",
        JSONC,
        'int end = _text.IndexOfAny(LineEnds, _at + 2);',
        "int end = _text.IndexOf('" + BS + "n', _at + 2);",
        "cdp guard (jsonc, CR line ends)",
    ),
    (
        "lane 1201-afguard rework: text after the root object is ignored",
        JSONC,
        'if (!reader.AtEnd) return false;   // something after the root object',
        'if (reader.AtEnd && false) return false;',
        # Four times by design: each line-ending check's second half is post-root validation running past a comment.
        ("cdp guard (jsonc, trailing)", "cdp guard (jsonc, LF line ends)", "cdp guard (jsonc, CRLF line ends)",
         "cdp guard (jsonc, CR line ends)"),
    ),
    (
        "lane 1201-afguard: an unset cdpPort falls back to the default for a connection under the guard",
        MODULE,
        'return guardActive && !cdpPortSet ? 0 : cdpPort;',
        'return cdpPort;',
        "cdp guard (c)",
    ),
    (
        "lane 1201-afguard: the pause connects through cdpPort, not the connection port (the incident's path)",
        SESSIONLIMIT_MODULE,
        'int port = ConnectPort;',
        'int port = CdpPort;',
        "cdp guard (pause)",
    ),
    (
        "lane 1201-afguard: a listed VS Code default port is admitted by the test-port allowance",
        CDPGUARD,
        'if (port == VsCodeSetup.DefaultPort) continue;',
        'if (port == -1) continue;',
        "cdp guard (allowance, default)",
    ),
    (
        "lane 1201-afguard: a listed port the real argv.json names is admitted by the test-port allowance",
        CDPGUARD,
        'if (realArgvPorts.Contains(port)) continue;',
        'if (false) continue;',
        "cdp guard (allowance, argv)",
    ),
    (
        "lane 1201-afguard: an unreadable argv.json no longer empties the test-port allowance",
        CDPGUARD,
        'catch (Exception) { return null; }',
        'catch (Exception) { continue; }',
        "cdp guard (allowance, unreadable)",
    ),
    (
        "lane 1201-afguard: Init no longer logs the test-port allowance in effect",
        MODULE,
        'if (allowance != null) Log(allowance);',
        'if (allowance == "never") Log(allowance);',
        "cdp guard (allowance, log)",
    ),
    (
        "lane 1201-afguard: Init no longer says the guard is on",
        MODULE,
        'Log(CdpGuard.NoRealInputVariable + "=1: AgentFlow connects only to ports an in-process test server "',
        'string.Concat(CdpGuard.NoRealInputVariable + "=1: AgentFlow connects only to ports an in-process test server "',
        "cdp guard: under the guard Init says so in the log, once",
    ),
    (
        "lane 1201-afguard: the no-real-input variable reads as set whatever its value",
        CDPGUARD,
        'return value != null && value.Trim() == "1";',
        'return value != null;',
        "WITNESS cdp guard: unset, 0, empty or true do not ask for it",
    ),
    # ---- lane 1201-afguard, the owner's request of 2026-11-30 ---- the session-limit pause default is 88 %, not 90 %;
    # one self-test check pins the value, and the pane check reads it relative to the constant.
    (
        "lane 1201-afguard 88: the session-limit pause default is 90 % again",
        SESSIONLIMIT,
        'internal const int DefaultThreshold = 88;',
        'internal const int DefaultThreshold = 90;',
        "session limit: the switch is OFF until the user turns it on, at 88 %",
    ),
    # ---- lane 1201-afaudit ---- the confirmed AgentFlow findings of codexA-findings-2 (F-A11 to F-A14, F-A20) and
    # codexA-F-A21 (marathon-1201). Each killing mutation puts back the defect, so a FIRED case is also the proof that its
    # check fails on af0c561c.
    (
        "lane 1201-afaudit F-A12: the sessions row returns None active before it reads the screen count",
        STATUS,
        "                return waiting > 0 ? none + \" \" + WaitingClause(waiting, 0, true) : none;\n",
        "                return none;\n",
        ("(F-A12) a prompt read on screen is counted as waiting when no transcript is in the window",
         "(F-A12) a tick that reads a prompt off the screen with no transcript in the window puts it on the Status"),
    ),
    (
        "lane 1201-afaudit F-A12: Apply builds the sessions row without the screen count",
        MODULE,
        "            _sessionsLine = SessionsLine(results, scannedClaude, scannedCodex, _screenPrompts);\n",
        "            _sessionsLine = SessionsLine(results, scannedClaude, scannedCodex, null);\n",
        "(F-A12) a tick that reads a prompt off the screen with no transcript in the window puts it on the Status",
    ),
    (
        "lane 1201-afaudit F-A21: a read that throws part-way commits none of the lines it folded",
        CURSOR,
        "            catch (IOException) { }\n",
        "            catch (IOException) { consumed = 0; }\n",
        "(F-A21) a session retired before a cut read was retried counts only its new call",
    ),
    (
        "lane 1201-afaudit F-A20: an unfinished last record is read again on every poll",
        CURSOR,
        "            bool grew = length > _offset && length != _readTo;\n",
        "            bool grew = length > _offset;\n",
        "(F-A20) three polls that find an unfinished last record unchanged do not read it again",
    ),
    (
        "lane 1201-afaudit F-A11: a failed open still retires the new write time",
        CURSOR,
        "                !grew && _readTo > 0 && resetReason == null && writtenUtc != _checkedUtc;\n",
        "                !grew && _readTo > 0 && resetReason == null && writtenUtc != _writtenUtc;\n",
        "(F-A11) a same-length replacement whose first open failed is caught on the next poll",
    ),
    (
        "lane 1201-afaudit F-A13: the approvals card cuts inside a surrogate pair",
        FEED,
        "            if (char.IsHighSurrogate(flat[keep - 1])) keep--;\n",
        "            // no surrogate check\n",
        "(F-A13) a cut that would end inside a surrogate pair drops the whole character instead",
    ),
    (
        "lane 1201-afaudit F-A14: the reached flag is said after every window it could refer to has reset",
        CODEXLIMIT,
        "                if (ReachedNow(reading, now)) part += ",
        "                if (reading.Reached) part += ",
        "(F-A14) rate_limit_reached is not said once every window it could refer to has reset",
    ),
    (
        "lane 1201-afaudit F-A14 follow-up: rate_limit_reached ignores the primary window's reset",
        CODEXLIMIT,
        "            foreach (string slot in new[] { \"primary\", \"secondary\" })\n",
        "            foreach (string slot in new[] { \"secondary\" })\n",
        "(F-A14) rate_limit_reached is not said once every window it could refer to has reset",
    ),
    (
        "lane 1201-afaudit F-A14 follow-up: a window reset ends every reached type, credits and workspace limits too",
        CODEXLIMIT,
        "            if (reached.ValueKind != JsonValueKind.String\n                || !string.Equals(reached.GetString(), WindowLimitReached, StringComparison.Ordinal)) return null;\n",
        "            if (reached.ValueKind != JsonValueKind.String) return null;\n",
        "(F-A14) a credits-depleted or workspace usage limit is still said after a window resets",
    ),
)


def read(path):
    # PLAIN utf-8, not utf-8-sig, in BOTH directions. utf-8-sig strips a leading BOM on read and
    # writes one on every write, so restore() handed a BOM to every target that never had one:
    # RuleLoader.cs, TranscriptCursor.cs and VsCodeSetup.cs are BOM-less, and the first run that
    # listed them left all three "restored" one byte longer than the baseline -- a restore that is
    # not byte-identical, in the harness whose header promises exactly that (lane fix/agentflow,
    # 2026-09-29). With plain utf-8 a BOM survives as the U+FEFF character at the head of the text
    # and is written back as it came; no pattern in this file starts at column 0 of line 1, so the
    # character is never inside a match.
    with io.open(path, "r", encoding="utf-8", newline="") as handle:
        return handle.read()


def write(path, text):
    with io.open(path, "w", encoding="utf-8", newline="") as handle:
        handle.write(text)


def run_text(command, **options):
    if options.get("env") is None:
        options["env"] = CHILD_ENV
    return mutation_process.run_with_private_data(mutation_process.run_text, command, RUN_TEMP, **options)


def run_bytes(command, **options):
    if options.get("env") is None:
        options["env"] = CHILD_ENV
    return mutation_process.run_with_private_data(mutation_process.run_bytes, command, RUN_TEMP, **options)


def build(relaxed=False):
    """Build the MODULE, not the host. Returns True when it compiled.

    TreatWarningsAsErrors is turned OFF for the mutation builds only (relaxed=True), and that is a
    fix rather than a loosening. modules/Directory.Build.props gained WarningLevel 4 and
    TreatWarningsAsErrors on 2026-09-17 (the pin went again under N-bd-w4-contracts-1-01), which
    is right for real code -- and it silently broke
    NINE of this file's cases, taking the suite from 23/23 to 14/23 with the other nine reporting
    BROKEN (does not compile). The cause is that several mutations disable a line with
    `if (false)`, which is CS0162 unreachable code: a warning, and therefore now an error.

    A mutation is a deliberate temporary break whose only job is to make one assertion fail. Its
    build has nothing to prove about warning policy. The BASELINE build and the restoring rebuild
    in the finally run under the real settings, so a genuine new warning in the real source fails
    the baseline here and a tree that no longer builds strictly is reported at the end. That was
    this docstring's claim before 2026-09-30 too, while every build in the file passed the relaxed
    flag (F401); the parameter is what made the sentence true.

    Recorded at length because of how it was found: the suite was run in full as the last step of
    a session, having been run case-by-case for hours. A suite nobody runs whole is a suite that
    reports more coverage than it has, which is the exact defect this file caught in
    mutate-diagnostics.py earlier the same day.
    """
    arguments = ["dotnet", "build", CSPROJ, "-c", "Release", "--nologo", "-v:quiet"]
    if relaxed:
        arguments.append("-p:TreatWarningsAsErrors=false")
    proc = mutation_process.isolated_dotnet_build(run_text, arguments, env=CHILD_ENV, capture_output=True, timeout=900)
    return proc.returncode == 0, proc.stdout or ""


def run_selftest():
    """(report, exit code) from the module self-test, or (None, why) when nothing can be concluded.

    The exit code travels with the report since RA-352: it is one of the three channels the ladder
    grades, and a hang is a named non-result (the sibling's shape) rather than a traceback out of
    subprocess.run.
    """
    try:
        os.remove(MARKER)
    except OSError:
        pass
    if os.path.isfile(MARKER):
        return None, "stale marker could not be removed: " + MARKER
    try:
        proc = run_bytes([EXE, "--module-selftest=agentflow"],
                              capture_output=True, timeout=900, env=CHILD_ENV)
    except subprocess.TimeoutExpired:
        return None, "--module-selftest=agentflow did not exit in 900s"
    if not os.path.isfile(MARKER):
        return None, "no marker file written (exit %d)" % proc.returncode
    return read(MARKER), proc.returncode


def _verdict_lines(report, prefixes):
    """Lines whose prefix-stripped form starts with one of `prefixes`, allowing the "[moduleid] "
    prefix ModuleConventionSelfTest puts in front of a module's own lines."""
    out = []
    for line in report.splitlines():
        stripped = line.strip()
        if stripped.startswith("RESULT="):
            continue
        verdict = stripped
        if verdict.startswith("[") and "] " in verdict:
            verdict = verdict.split("] ", 1)[1].strip()
        if verdict.startswith(prefixes):
            out.append(stripped)
    return out


def failure_lines(report):
    # STARTS WITH, not contains. A passing assertion whose LABEL mentions failure is prose, not a
    # verdict: the aibrain self-test has "reported as a FAILURE, not a green tick" on a PASS line,
    # and a bare substring match turns a green report red. Allows the "[moduleid] " prefix the
    # module self-tests print in front of the verdict.
    return _verdict_lines(report, ("FAIL",))


# The host's convention runner restates a failing module verdict on a line of its own (ModuleConventionSelfTest.cs,
# Check(sb, "the module's own self-test passed", result)), untagged, so EVERY firing case printed "(+1 other failures)"
# and the "exactly one failure" reading was off by one in every run (N-bd-w4-agentflow-1-03). It is a restatement, like
# RESULT=FAIL, so it is left out of that count only. It still counts as a failure line everywhere else: when it is the
# only one (the module returned false without saying why) a case reads WRONG on it, never FIRED.
MODULE_VERDICT_RESTATEMENT = "FAIL: the module's own self-test passed"


def other_failures(lines, hit):
    """The failure lines of a FIRED case that are neither its hit nor the host's restatement of the module's verdict."""
    return [line for line in lines if line not in hit and line != MODULE_VERDICT_RESTATEMENT]


def aborted_lines(report):
    """EXC: (a probe that threw instead of asserting) and SKIP: (one that did not run part of
    itself). Neither is a failed assertion and neither is a pass: a report carrying one has no
    verdict on the mutation (RA-352, the F405 rung this file lacked). The same prefixes
    Test-ModuleSelfTests.ps1 refuses."""
    return _verdict_lines(report, ("EXC", "SKIP:"))


def passed(report):
    """A column-0 RESULT=PASS line, unstripped. ModuleConventionSelfTest re-emits the module's own
    RESULT=PASS as '  [agentflow] RESULT=PASS', so `"RESULT=PASS" in report` was true whenever the
    module's probe passed and a host-side convention check (tray icons, unsubscribe on Shutdown)
    did not."""
    return any(line.startswith("RESULT=PASS") for line in report.splitlines())


def unhealthy(report, code):
    """Why a report is not a clean pass, or None when it is: the exit code, the column-0 verdict and
    the absence of any FAIL/EXC/SKIP line must agree."""
    problems = []
    if code != 0:
        problems.append("exit code %d" % code)
    if not passed(report):
        problems.append("no RESULT=PASS at column 0")
    problems.extend(failure_lines(report)[:3])
    problems.extend(aborted_lines(report)[:3])
    return "; ".join(problems) if problems else None


def keep_report(index, name, report):
    """A non-FIRED case's WHOLE report under a per-case name (R-060, R-065): every case rewrites the
    one marker. On failure main() prints the enclosing run directory. Its t subdirectory holds this report."""
    slug = re.sub(r"[^A-Za-z0-9]+", "-", name).strip("-")[:60]
    with io.open(os.path.join(RUN_TEMP, "case-%03d-%s.txt" % (index, slug)), "w", encoding="utf-8") as handle:
        handle.write(report)



def line_ending_variant(base, old, new):
    """Pick the (old, new) pair whose line endings match the FILE being mutated.

    Every pattern in this file is written with LF. Several target files are CRLF in the working tree,
    and a CRLF file cannot contain an LF pattern, so those cases printed "NO-OP (pattern matched 0
    times)" and covered nothing at all -- a silent loss of coverage, which the release checklist is
    explicit is worse than a failure because it looks like a result.

    Measured 2026-09-25, and recorded first in mutate-hardening-guards.py, whose copy of this function
    this one is: line endings accounted for ALL SEVEN no-op cases across that harness and this one (one
    there, six here). Every one of them was read as "the source moved"; none of them had. The example
    that note gives, CompanionsPaneControl.cs (1014 CRLF lines and 0 bare LF), is one of that harness's
    targets, not this one's (N-audit-1106-394: the note was pasted here with "here" still meaning there).

    Restoring is unaffected either way: this harness reads and writes its targets as text with
    newline="" (read() and write()), so restore() writes back the ORIGINAL text, line endings
    included, and a file's line endings are never rewritten by a mutation run.
    """
    if base.count(old) == 1:
        return old, new
    # TYPE-AGNOSTIC on purpose. This harness carries its patterns as str while its two siblings use
    # bytes, so a bytes-only implementation raised TypeError here rather than returning a variant.
    if isinstance(old, bytes):
        crlf, lf = b"\r\n", b"\n"
    else:
        crlf, lf = "\r\n", "\n"
    as_crlf = lambda x: x.replace(crlf, lf).replace(lf, crlf)
    crlf_old, crlf_new = as_crlf(old), as_crlf(new)
    if base.count(crlf_old) == 1:
        return crlf_old, crlf_new
    return old, new

def repair_stranded_mutant():
    """Put back a mutant a hard-killed run left (N-bd-w6-tests-harness-1-01). Returns None to go on, or the exit code to
    stop with: 2 when the record cannot be acted on, or when the file it put back is one this process already imported,
    which would run the rest as the mutant."""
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
    return None


def main():
    global RUN_TEMP, MARKER, CHILD_ENV
    global RUN_TEMP, MARKER, CHILD_ENV, JOURNAL
    # Before anything is printed: the module report lines this harness quotes can carry the pane's markers, which a
    # redirected cp1252 stdout cannot encode (N-bd-w7-aibrain-1-03; mutation_process.utf8_stdio says why UTF-8).
    utf8_stdio()
    parser = argparse.ArgumentParser()
    add_selection_arguments(parser)
    parser.add_argument("--check-patterns", action="store_true",
                        help="count every case's pattern against its file, build nothing, and stop")
    args = parser.parse_args()

    if args.check_patterns and (args.only is not None or args.shard is not None or args.list_cases_json):
        parser.error("--check-patterns cannot combine with case selection/listing")
    if args.check_patterns:
        return check_patterns()

    plan = plan_arguments(parser, CASES, REPO, args)
    if args.list_cases_json:
        print(plan.json())
        return 0
    print("CASEPLAN " + plan.summary())
    # Before score() reads any target as its baseline: put back a mutant a hard-killed run left
    # (N-bd-w6-tests-harness-1-01), the same first act as the guard and diagnostics harnesses.
    JOURNAL = RestoreJournal(journal_path(__file__))
    stopped = repair_stranded_mutant()
    if stopped is not None:
        return stopped
    # Measured 2026-12-05 with a 100-character caller TEMP: the marker directory <run>/t was 122 characters
    # and the deepest measured child data root <run>/dp-md-<8 characters> was 135. Nested files add to these lengths.
    run_root = os.path.abspath(os.path.join(os.environ.get("TEMP", "."), "dp-maf-" + uuid.uuid4().hex[:12]))
    RUN_TEMP = os.path.join(run_root, "t")
    MARKER = os.path.join(RUN_TEMP, "dp-module-agentflow-selftest.txt")
    os.makedirs(run_root)
    keep = True
    try:
        os.mkdir(RUN_TEMP)
        # The launch wrapper applies TEMP, TMP, the fresh data root and the no-real-input pin to every child.
        CHILD_ENV = dict(os.environ)
        code = score(plan)
        keep = code != 0
        return code
    finally:
        # Keep marker output and any sibling data left by a failed child. An empty marker directory is disposable.
        if keep and (any(name != "t" for name in os.listdir(run_root)) or
                     (os.path.isdir(RUN_TEMP) and os.listdir(RUN_TEMP))):
            print("markers kept for inspection: " + run_root)
        else:
            try:
                shutil.rmtree(run_root, onerror=mutation_process.scratch_removal_error)
            except OSError as error:
                print(f"SCRATCH CLEANUP FAILED: {run_root}: {error}", file=sys.stderr)


def check_patterns():
    """Every case's pattern counted against its file, nothing built (1.11.0). A case whose pattern matches nothing prints
    NO-OP in a full run, among two hundred others, and a --only run never reaches it, so three cases sat guarding nothing
    from 1.9.1 and 1.10.0 on. One second, so a lane can run it beside its --only. Exit 1 on any case not matching once."""
    bad = 0
    for name, path, find, replace, _expected in CASES:
        if not os.path.isfile(path):
            print("  MISSING FILE  %s (%s)" % (name, path))
            bad += 1
            continue
        source = read(path)
        find_v, _ = line_ending_variant(source, find, replace)
        count = source.count(find_v)
        if count != 1:
            print("  NO-OP (pattern matched %d times)  %s" % (count, name))
            bad += 1
    print("%d cases, %d not matching exactly once." % (len(CASES), bad))
    return 1 if bad else 0


def score(plan):
    cases = plan.cases

    if not os.path.isfile(EXE):
        print("Cannot run: %s is missing. Build first (tests\\run-gate.ps1)." % EXE)
        return 2

    baseline = {}
    for path in TARGETS:
        if not os.path.isfile(path):
            print("Cannot run: %s is missing." % path)
            return 2
        baseline[path] = read(path)

    def restore():
        for target, text in baseline.items():
            write(target, text)
        # Only once every original is back; clear() removes nothing this run did not record.
        if JOURNAL is not None:
            JOURNAL.clear()

    # ---- BASELINE MUST BE GREEN FIRST -------------------------------------------------
    # 20/20 was once reported against a red baseline in this repo, and only the gate
    # caught it afterwards. Every verdict below is meaningless if this is not clean.
    print("baseline: building the module and running its self-test")
    watch = ArtefactWatch([EXE, os.path.splitext(EXE)[0] + ".dll", DLL])
    watch.snapshot()
    compiled, output = build()
    if not compiled:
        print("BASELINE IS NOT GREEN: the module does not build.")
        print(output[-1500:])
        return 2
    watch.snapshot([DLL])
    report, code = run_selftest()
    if not watch.unchanged("baseline module self-test"):
        return 2
    if report is None:
        print("BASELINE IS NOT GREEN: the self-test could not run -- " + code)
        return 2
    why = unhealthy(report, code)
    if why is not None:
        print("BASELINE IS NOT GREEN: " + why)
        return 2
    witnesses = report.count("WITNESS")
    if witnesses == 0:
        print("BASELINE IS SUSPECT: the report names no WITNESS assertion, so there is no")
        print("evidence the new code ran at all. Refusing to score mutations.")
        return 2
    print("  baseline PASS, %d witness assertions present\n" % witnesses)

    print("mutation run: %d case(s)\n" % len(cases))
    fired = 0
    try:
        for index, (name, path, find, replace, expected) in zip(plan.indices, cases):
            if not watch.unchanged(name + " before writing the mutation"):
                return 2
            source = baseline[path]
            find_v, replace_v = line_ending_variant(source, find, replace)
            count = source.count(find_v)
            if count != 1:
                print("  %-52s NO-OP (pattern matched %d times)" % (name, count))
                continue

            before_stamp = os.path.getmtime(DLL) if os.path.isfile(DLL) else 0.0
            mutant = source.replace(find_v, replace_v)
            # ON DISK before the mutant is (N-bd-w6-tests-harness-1-01): main() repairs from the record at the start of
            # the next run. As bytes, the way read() and write() turn text into the file (plain utf-8, newline=""), so
            # the record's original is the file's own bytes and a BOM read as U+FEFF goes back as it came.
            if JOURNAL is not None:
                JOURNAL.record(path, source.encode("utf-8"), mutant.encode("utf-8"), name)
            write(path, mutant)
            # A same-second rebuild can leave the timestamp unchanged on a coarse
            # filesystem clock, which would read as "never rebuilt".
            time.sleep(1.1)
            if not watch.unchanged(name + " before building the module"):
                return 2
            compiled, output = build(relaxed=True)
            # This project builds only the module. A changed host still belongs to another build.
            watch.snapshot([DLL])
            if not watch.unchanged(name + " during the module build"):
                return 2
            if not compiled:
                print("  %-52s BROKEN (does not compile)" % name)
                restore()
                continue

            after_stamp = os.path.getmtime(DLL) if os.path.isfile(DLL) else 0.0
            if after_stamp <= before_stamp:
                # The exact failure that made an earlier harness in this repo report a
                # confident 0/7: the thing under test was never rebuilt.
                print("  %-52s BROKEN (DLL timestamp did not advance -- not rebuilt)" % name)
                restore()
                continue

            report, code = run_selftest()
            if not watch.unchanged(name + " during the module self-test"):
                return 2
            restore()

            if report is None:
                print("  %-52s BROKEN (%s)" % (name, code))
                continue

            # The ladder the sibling harness grades with (RA-352). `code` is the exe's exit code here.
            lines = failure_lines(report)
            aborted = aborted_lines(report)
            green = code == 0 and passed(report)
            if lines and green:
                # A FAIL line inside a run the gate would read as green (R-063): a plumbing fault, not a
                # firing -- the regression this case covers would pass Test-ModuleSelfTests.ps1 and CI.
                print("  %-52s WRONG (FAIL line but exit 0 and RESULT=PASS: the gate would stay green)" % name)
                for line in lines[:2]:
                    print("        %s" % line)
                keep_report(index, name, report)
                continue
            if not lines and (aborted or not green):
                # No FAIL line and no clean pass either: the probe threw or skipped before it asserted, or
                # the exe exited without a column-0 verdict. Never SURVIVED, never WRONG with an empty list.
                print("  %-52s BROKEN (no verdict: %s)" % (
                    name, (aborted[0] if aborted else "exit %s, RESULT=PASS %s" % (
                        code, "present" if passed(report) else "absent"))[:120]))
                keep_report(index, name, report)
                continue
            if "WITNESS" not in report:
                print("  %-52s BROKEN (report names no witness; did the new code run?)" % name)
                keep_report(index, name, report)
                continue
            if not lines:
                print("  %-52s SURVIVED -- the self-test does not cover this" % name)
                keep_report(index, name, report)
                continue

            # `expected` may be a tuple of fragments; EVERY one must appear among the failing lines. An
            # any-match would let a merged case pass with one of its assertions deleted, which is exactly
            # the coverage loss this harness exists to catch (F400).
            fragments = expected if isinstance(expected, tuple) else (expected,)
            hit = [line for line in lines if any(fragment in line for fragment in fragments)]
            missing = [fragment for fragment in fragments if not any(fragment in line for line in lines)]
            if hit and not missing:
                fired += 1
                others = other_failures(lines, hit)
                extra = (" (+%d other failures)" % len(others)) if others else ""
                print("  %-52s FIRED%s" % (name, extra))
                print("        %s" % hit[0])
            else:
                print("  %-52s WRONG -- failed on something else:" % name)
                for fragment in missing:
                    print("        missing: %s" % fragment)
                for line in lines[:3]:
                    print("        %s" % line)
                keep_report(index, name, report)
    finally:
        restore()
        # Leave the tree building, so a later gate run is not measuring a mutant -- under the REAL
        # settings, and CHECKED. This call passed the relaxed flag and discarded its result (F401), so a
        # restored tree that no longer built strictly was the one outcome nobody would have seen here.
        # A concurrent build invalidates the score. The restored source still needs its strict rebuild.
        watch.unchanged("before the restored module build")
        try:
            strict_rebuilt, strict_output = build()
        except (OSError, subprocess.TimeoutExpired) as failure:
            strict_rebuilt, strict_output = False, str(failure)
        if not strict_rebuilt:
            print("\nTHE STRICT REBUILD OF THE RESTORED TREE FAILED -- build\\ may hold the last mutant's DLL:")
            print(strict_output[-800:])

    if watch.stopped:
        return 2
    print("\n%d/%d fired." % (fired, len(cases)))
    return 0 if cases and fired == len(cases) and strict_rebuilt else 1


if __name__ == "__main__":
    sys.exit(main())
