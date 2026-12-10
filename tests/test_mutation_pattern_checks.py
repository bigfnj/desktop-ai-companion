"""Synthetic witnesses that the two pattern-staleness checks can FAIL (AgentBroker 1.10.5 marathon, lane T).

mutate-selftest-guards.py --check-patterns, run_agentbroker_hygiene_mutations.py --check and (since the AgentBroker 1.10.8
campaign, lane T) run_agentbroker_pin_diagnostic_mutations.py --check run in the offline gate
(Invoke-OfflineScriptChecks.ps1) against the real harnesses, where a clean tree only ever shows them passing. These cases
feed each check sources it must refuse, on temporary files: nothing is built and no product file is read or written.
Run through tests/run_mutation_capture_checks.py.
"""

import contextlib
import importlib.util
import inspect
import io
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time
import types
import unittest
from unittest import mock

TESTS = Path(__file__).resolve().parent


def load(file_name, module_name):
    spec = importlib.util.spec_from_file_location(module_name, TESTS / file_name)
    module = importlib.util.module_from_spec(spec)
    # Registered before exec_module: on Python 3.11 dataclasses resolves the hygiene runner's postponed annotations
    # through sys.modules (X2's Step 0.6 note).
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


class ScratchCase(unittest.TestCase):
    def setUp(self):
        self.scratch = Path(tempfile.mkdtemp(prefix="pattern-check-"))
        self.addCleanup(shutil.rmtree, self.scratch, True)

    def source(self, name, data):
        path = self.scratch / name
        path.write_bytes(data)
        return path


class ConcurrentBuildChecks(ScratchCase):
    def run_case(self, harness_name, replace_host, restore_failure=None):
        harness = load("mutate-" + harness_name + ".py", "watch_case_" + harness_name)
        source = self.source("source.cs", b"original")
        exe = self.source("host.exe", b"host")
        host_dll = self.source("host.dll", b"host code")
        module = self.source("module.dll", b"module code")
        marker = self.scratch / "pane.txt"
        builds = []

        target = module if harness_name == "agentflow" else exe

        def build(*args, **kwargs):
            builds.append(source.read_bytes())
            if restore_failure and len(builds) == 3:
                if restore_failure == "launch":
                    raise PermissionError("fixture output is still locked")
                return False, "fixture output is still locked"
            stamp = target.stat().st_mtime + 2
            target.write_bytes(source.read_bytes())
            os.utime(target, (stamp, stamp))
            return True, ""

        def selftest():
            if source.read_bytes() == b"original":
                return "PASS: WITNESS\nRESULT=PASS\n", 0
            if replace_host:
                host_dll.write_bytes(b"another build")
            return "PASS: WITNESS\nFAIL: expected assertion\nRESULT=FAIL\n", 1

        def run_pane(*args, **kwargs):
            result, code = selftest()
            marker.write_text(result, encoding="utf-8")
            return subprocess.CompletedProcess(args, code)

        out = io.StringIO()
        with contextlib.ExitStack() as stack, contextlib.redirect_stdout(out):
            def patch(name, value):
                stack.enter_context(mock.patch.object(harness, name, value))
            patch("EXE", str(exe))
            if harness_name == "agentflow":
                patch("DLL", str(module))
                patch("TARGETS", [str(source)])
                patch("build", build)
                patch("run_selftest", selftest)
                stack.enter_context(mock.patch.object(harness.time, "sleep"))
                case = ("replace host", str(source), "original", "mutant", "expected assertion")
                code = harness.score(types.SimpleNamespace(cases=[case], indices=[1]))
            else:
                patch("ROOT", str(self.scratch))
                patch("WPF_RESULT", str(marker))
                patch("build_host", build)
                patch("run_bytes", run_pane)
                patch("CASES", [("replace host", source.name, "original", "mutant", "wpf", "expected assertion")])
                code = harness.score(harness.parse_arguments([]))
        self.assertEqual(source.read_bytes(), b"original")
        output = out.getvalue()
        if replace_host:
            self.assertEqual(code, 2, output)
            self.assertIn("NOT GRADED: replace host", output)
            self.assertEqual(output.count("CHANGED UNDER THIS RUN -- "), 1, output)
            self.assertIn("CHANGED UNDER THIS RUN -- " + str(host_dll), output)
            self.assertNotIn("FIRED", output)
        else:
            self.assertEqual(code, 0, output)
            self.assertIn("FIRED", output)
        self.assertEqual(builds, [b"original", b"mutant", b"original"], "restored source must be rebuilt")
        self.assertEqual(target.read_bytes(), b"mutant" if restore_failure else b"original")
        if restore_failure:
            self.assertIn("the last mutant's", output, output)
            self.assertIn("fixture output is still locked", output)

    def test_agentflow_refuses_replaced_host(self):
        self.run_case("agentflow", True)

    def test_diagnostics_refuses_replaced_host(self):
        self.run_case("diagnostics", True)

    def test_locked_output_reports_failed_restoration(self):
        for name in ("agentflow", "diagnostics"):
            for failure in ("build", "launch"):
                with self.subTest(harness=name, failure=failure):
                    self.run_case(name, True, restore_failure=failure)

    def test_unchanged_host_allows_both_harnesses_to_grade(self):
        for name in ("agentflow", "diagnostics"):
            with self.subTest(harness=name):
                self.run_case(name, False)


class GuardsPatternCheck(ScratchCase):
    @classmethod
    def setUpClass(cls):
        cls.guards = load("mutate-selftest-guards.py", "pattern_check_guards_under_test")

    @staticmethod
    def case(name, path, old):
        return (name, str(path), old, b"replaced\n", None, None, "--synthetic", "synthetic.txt", "never")

    def check_cases(self, cases):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = self.guards.check_patterns(cases)
        return code, out.getvalue()

    def check(self, path, old):
        return self.check_cases([self.case("synthetic case", path, old)])

    def test_GUARDS_PATTERN_SECOND_ENTRY_STALE_FAILS(self):
        # Round 2, T2-14: a healthy first case must not stand for the rest.
        healthy = self.source("a.cs", b"alpha\n")
        stale = self.source("b.cs", b"beta\n")
        code, out = self.check_cases([self.case("healthy first", healthy, b"alpha\n"), self.case("stale second", stale, b"gamma\n")])
        self.assertEqual(code, 1, out)
        self.assertIn("stale second", out)
        self.assertNotIn("healthy first", out)

    def test_GUARDS_PATTERN_DUPLICATE_ID_FAILS(self):
        # Round 2, T2-4: the case-ID rule make_plan applies to every run. Round 3: make_plan compares IDs ignoring case
        # (casefold), so two IDs that differ only in case are duplicates here too.
        path = self.source("a.cs", b"alpha\nbeta\n")
        code, out = self.check_cases([self.case("same id", path, b"alpha\n"), self.case("Same ID", path, b"beta\n")])
        self.assertEqual(code, 1, out)
        self.assertIn("DUPLICATE CASE ID  Same ID", out)
        self.assertNotIn("BAD CASE ID", out)

    def test_GUARDS_PATTERN_BLANK_ID_FAILS(self):
        # Round 3, T3-2: a blank and a whitespace-only ID are each refused on their own branch, not as duplicates of each other.
        path = self.source("a.cs", b"alpha\nbeta\n")
        code, out = self.check_cases([self.case("", path, b"alpha\n"), self.case("   ", path, b"beta\n")])
        self.assertEqual(code, 1, out)
        self.assertEqual(out.count("BAD CASE ID"), 2, out)
        self.assertNotIn("DUPLICATE CASE ID", out)

    def test_GUARDS_PATTERN_MALFORMED_CASE_SUMMARY_PRINTS(self):
        # Round 5, D14: a case that is not a sequence and one too short to name its file are each counted, and the summary
        # still prints; both used to end in a traceback before it.
        code, out = self.check_cases([None, ("only-name",)])
        self.assertEqual(code, 1, out)
        self.assertIn("BAD CASE ID  None", out)
        self.assertIn("BAD CASE SHAPE  only-name (1 fields)", out)
        self.assertIn("2 cases, 2 not matching exactly once.", out)

    def test_GUARDS_PATTERN_ZERO_MATCH_FAILS(self):
        code, out = self.check(self.source("a.cs", b"alpha\n"), b"beta\n")
        self.assertEqual(code, 1)
        self.assertIn("NO-OP (pattern matched 0 times)", out)

    def test_GUARDS_PATTERN_TWO_MATCHES_FAILS(self):
        code, out = self.check(self.source("a.cs", b"same\nsame\n"), b"same\n")
        self.assertEqual(code, 1)
        self.assertIn("NO-OP (pattern matched 2 times)", out)

    def test_GUARDS_PATTERN_MISSING_FILE_FAILS(self):
        code, out = self.check(self.scratch / "absent.cs", b"alpha\n")
        self.assertEqual(code, 1)
        self.assertIn("NO FILE", out)

    def test_GUARDS_PATTERN_CRLF_FILE_LF_PATTERN_PASSES(self):
        # WITNESS: an LF pattern over a CRLF file is the case score() matches through line_ending_variant.
        code, out = self.check(self.source("a.cs", b"one\r\ntwo\r\n"), b"one\ntwo\n")
        self.assertEqual(code, 0, out)
        self.assertIn("1 cases, 0 not matching exactly once.", out)

    def test_GUARDS_PATTERN_APPHOST_ARTEFACT_REFUSED(self):
        # Round 9 (DECISIONS 121): an .exe rebuild artefact (the framework-dependent apphost) is refused even when the
        # pattern matches once; the same case naming a .dll passes. Both arms, so the refusal is not just any failure.
        path = self.source("a.cs", b"alpha\n")
        host = ("apphost case", str(path), b"alpha\n", b"replaced\n", "Host.csproj", str(self.scratch / "Host.exe"),
                "--synthetic", "synthetic.txt", "never")
        code, out = self.check_cases([host])
        self.assertEqual(code, 1, out)
        self.assertIn("APPHOST ARTEFACT  apphost case (Host.exe)", out)
        code, out = self.check_cases([host[:5] + (str(self.scratch / "Host.dll"),) + host[6:]])
        self.assertEqual(code, 0, out)
        self.assertNotIn("APPHOST ARTEFACT", out)

    def test_GUARDS_CATALOGUE_NAMES_NO_APPHOST(self):
        # Round 9: the real catalogue names no .exe rebuild artefact, and every case built by the host project that used to
        # name the apphost names DesktopAICompanion.dll beside it.
        exe = [case[0] for case in self.guards.CASES if isinstance(case[5], str) and case[5].lower().endswith(".exe")]
        host = [case for case in self.guards.CASES if case[4] == self.guards.HOST_CSPROJ and case[5] == self.guards.HOST_DLL]
        self.assertEqual(exe, [])
        self.assertEqual(Path(self.guards.HOST_DLL).name, "DesktopAICompanion.dll")
        self.assertEqual(Path(self.guards.HOST_DLL).parent, Path(self.guards.EXE).parent)
        self.assertGreaterEqual(len(host), 462)

    def test_GUARDS_PATTERN_ONLY_REFUSED(self):
        proc = subprocess.run([sys.executable, "-B", "-X", "utf8", str(TESTS / "mutate-selftest-guards.py"),
                               "--check-patterns", "--only=synthetic"], capture_output=True, text=True, timeout=300)
        self.assertEqual(proc.returncode, 2, proc.stdout + proc.stderr)
        self.assertIn("cannot be combined with --only", proc.stderr)

    # F-A84: two rows that write one mutant and grade it through one self-test are one row declaring the union of their
    # labels. check_patterns refuses the set (same_route_duplicates): each row past the first counts as not matching, so
    # the exit code and the gate's summary line both fail. The real catalogue is clean, so only these cases show the
    # refusal can still happen. Each refusal case fails with same_route_duplicates gutted to return [].
    @staticmethod
    def route_case(name, path, old, new, flag="--synthetic", marker="synthetic.txt"):
        return (name, str(path), old, new, None, None, flag, marker, name + " label")

    def test_GUARDS_PATTERN_SAME_ROUTE_DUPLICATE_FAILS(self):
        path = self.source("a.cs", b"alpha\nbeta\n")
        code, out = self.check_cases([self.route_case("first row", path, b"alpha\n", b"gamma\n"),
                                      self.route_case("second row", path, b"alpha\n", b"gamma\n")])
        self.assertEqual(code, 1, out)
        self.assertEqual(out.count("SAME-ROUTE DUPLICATE"), 1, out)
        self.assertIn("2 rows write one mutant to", out)
        self.assertIn("line unknown (not this file's CASES)  first row", out)
        self.assertIn("line unknown (not this file's CASES)  second row", out)
        self.assertIn("1 same-route duplicate set(s)", out)
        self.assertIn("2 cases, 1 not matching exactly once.", out)

    def test_GUARDS_PATTERN_SAME_FILE_TWO_SPELLINGS_FAILS(self):
        # Review F1: one edit spelled with and without its trailing newline leaves the same file, so it is one mutant.
        # The key is the file the mutant leaves, not the (original, mutant) pattern pair.
        path = self.source("a.cs", b"alpha\nbeta\n")
        code, out = self.check_cases([self.route_case("bare", path, b"alpha", b"gamma"),
                                      self.route_case("with newline", path, b"alpha\n", b"gamma\n")])
        self.assertEqual(code, 1, out)
        self.assertEqual(out.count("SAME-ROUTE DUPLICATE"), 1, out)
        self.assertIn("2 cases, 1 not matching exactly once.", out)

    def test_GUARDS_PATTERN_DIFFERENT_ROUTE_PASSES(self):
        # WITNESS: the same mutant through another self-test is no duplicate, since each route reports its own check.
        # Both arms, so the pass is not a check that refuses nothing.
        path = self.source("a.cs", b"alpha\nbeta\n")
        first = self.route_case("module one", path, b"alpha\n", b"gamma\n", "--module-selftest=one", "m.txt")
        same = self.route_case("module one again", path, b"alpha\n", b"gamma\n", "--module-selftest=one", "m.txt")
        other = self.route_case("module two", path, b"alpha\n", b"gamma\n", "--module-selftest=two", "m.txt")
        code, out = self.check_cases([first, same])
        self.assertEqual(code, 1, out)
        code, out = self.check_cases([first, other])
        self.assertEqual(code, 0, out)
        self.assertNotIn("SAME-ROUTE DUPLICATE", out)
        self.assertIn("2 cases, 0 not matching exactly once.", out)

    def test_GUARDS_PATTERN_SHIMEJI_OTHER_GROUP_PASSES(self):
        # Review F2: for SHIMEJI the marker selects the converter group (shimeji_selftest), so one mutant through two
        # groups is two routes, and through one group a duplicate. Both arms.
        path = self.source("a.cs", b"alpha\nbeta\n")
        shimeji = self.guards.SHIMEJI
        group_a = self.route_case("group a", path, b"alpha\n", b"gamma\n", shimeji, "group-a")
        again_a = self.route_case("group a again", path, b"alpha\n", b"gamma\n", shimeji, "group-a")
        group_b = self.route_case("group b", path, b"alpha\n", b"gamma\n", shimeji, "group-b")
        code, out = self.check_cases([group_a, again_a])
        self.assertEqual(code, 1, out)
        code, out = self.check_cases([group_a, group_b])
        self.assertEqual(code, 0, out)
        self.assertNotIn("SAME-ROUTE DUPLICATE", out)

    def test_GUARDS_PATTERN_MODULE_FLAG_CASE_FAILS(self):
        # Review F8: the host reads --module-selftest= and the module id ignoring case, the id trimmed of spaces and
        # quotes (src/dotNet/Program.cs; ModuleConventionSelfTest.FindRequestedId and Run), so these run one self-test.
        path = self.source("a.cs", b"alpha\nbeta\n")
        code, out = self.check_cases([
            self.route_case("lower", path, b"alpha\n", b"gamma\n", "--module-selftest=remembrance", "m.txt"),
            self.route_case("mixed", path, b"alpha\n", b"gamma\n", "--Module-SelfTest=Remembrance", "m.txt"),
            self.route_case("quoted", path, b"alpha\n", b"gamma\n", '--module-selftest= "Remembrance"', "m.txt")])
        self.assertEqual(code, 1, out)
        self.assertEqual(out.count("SAME-ROUTE DUPLICATE"), 1, out)
        self.assertIn("3 rows write one mutant to", out)
        self.assertIn("3 cases, 2 not matching exactly once.", out)


class HardeningPatternCheck(ScratchCase):
    """tests/mutate-hardening-guards.py --check-patterns (N-guards-hardening-check-patterns-01), fed sources it must refuse."""

    @classmethod
    def setUpClass(cls):
        cls.hardening = load("mutate-hardening-guards.py", "pattern_check_hardening_under_test")

    @staticmethod
    def case(name, path, old, new=b"replaced\n", expect="synthetic label"):
        return (name, str(path), old, new, expect)

    def check_cases(self, cases):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = self.hardening.check_patterns(cases)
        return code, out.getvalue()

    def test_HARDENING_PATTERN_ZERO_MATCH_FAILS(self):
        # Zero and two matches alike, each after a healthy case that must not stand for it. One test, so a mutant of the
        # NO-OP branch fails exactly one test (graded through mutate-selftest-guards.py's MUTATION_UNITTESTS).
        healthy = self.source("a.ps1", b"alpha\n")
        stale = self.source("b.ps1", b"beta\n")
        code, out = self.check_cases([self.case("healthy first", healthy, b"alpha\n"), self.case("stale second", stale, b"gamma\n")])
        self.assertEqual(code, 1, out)
        self.assertIn("NO-OP (pattern matched 0 times)  stale second", out)
        self.assertNotIn("healthy first", out)
        self.assertIn("2 cases, 1 not matching exactly once.", out)
        code, out = self.check_cases([self.case("twice", self.source("c.ps1", b"same\nsame\n"), b"same\n")])
        self.assertEqual(code, 1, out)
        self.assertIn("NO-OP (pattern matched 2 times)  twice", out)

    def test_HARDENING_PATTERN_REGEX_COUNTED_AND_RAISING_REPLACEMENT_BROKEN(self):
        path = self.source("a.yml", b"one\ntwo\n")
        once = self.case("regex once", path, re.compile(rb"(?m)^one$"), lambda match: b"uno")
        none = self.case("regex none", path, re.compile(rb"(?m)^three$"), lambda match: b"tres")

        def refuse(match):
            raise ValueError("SYNTHETIC_ANCHOR_GONE")

        raising = self.case("regex raising", path, re.compile(rb"(?m)^two$"), refuse)
        code, out = self.check_cases([once, none, raising])
        self.assertEqual(code, 1, out)
        self.assertNotIn("regex once", out)
        self.assertIn("NO-OP (pattern matched 0 times)  regex none", out)
        self.assertIn("BROKEN (replacement raised ValueError: SYNTHETIC_ANCHOR_GONE)  regex raising", out)

    def test_HARDENING_PATTERN_IDENTICAL_MUTANT_AND_EMPTY_LABEL_FAIL(self):
        path = self.source("a.ps1", b"alpha\nbeta\n")
        code, out = self.check_cases([self.case("same bytes", path, b"alpha\n", b"alpha\n"),
                                      self.case("no label", path, b"beta\n", expect="  ")])
        self.assertEqual(code, 1, out)
        self.assertIn("IDENTICAL MUTANT  same bytes", out)
        self.assertIn("NO EXPECTED LABEL  no label", out)

    def test_HARDENING_PATTERN_IDS_SHAPE_AND_FILE(self):
        path = self.source("a.ps1", b"alpha\nbeta\n")
        code, out = self.check_cases([self.case("same id", path, b"alpha\n"), self.case("Same ID", path, b"beta\n"),
                                      self.case("", path, b"alpha\n"), ("short", str(path), b"alpha\n"),
                                      self.case("absent", self.scratch / "absent.ps1", b"alpha\n")])
        self.assertEqual(code, 1, out)
        self.assertIn("DUPLICATE CASE ID  Same ID", out)
        self.assertIn("BAD CASE ID  ''", out)
        self.assertIn("BAD CASE SHAPE  short (3 fields)", out)
        self.assertIn("NO FILE  absent", out)
        self.assertIn("5 cases, 4 not matching exactly once.", out)

    def test_HARDENING_PATTERN_CRLF_FILE_LF_PATTERN_PASSES(self):
        # WITNESS: an LF pattern over a CRLF file is the case main() matches through line_ending_variant.
        code, out = self.check_cases([self.case("crlf", self.source("a.ps1", b"one\r\ntwo\r\n"), b"one\ntwo\n")])
        self.assertEqual(code, 0, out)
        self.assertIn("1 cases, 0 not matching exactly once.", out)

    def test_HARDENING_PATTERN_ONLY_REFUSED(self):
        proc = subprocess.run([sys.executable, "-B", "-X", "utf8", str(TESTS / "mutate-hardening-guards.py"),
                               "--check-patterns", "--only=synthetic"], capture_output=True, text=True, timeout=300)
        self.assertEqual(proc.returncode, 2, proc.stdout + proc.stderr)
        self.assertIn("cannot be combined with --only", proc.stderr)
        self.assertNotIn("baseline", proc.stdout)


class OfflineScriptsPatternCheck(ScratchCase):
    """tests/mutate-offline-scripts.py (N-guards-unharnessed-scripts-01): its pattern check and its grading, on synthetic
    cases and output only; no PowerShell child is started."""

    @classmethod
    def setUpClass(cls):
        cls.offline = load("mutate-offline-scripts.py", "pattern_check_offline_scripts_under_test")

    def case(self, name, path, old, edition="pwsh", expect="synthetic label", script=None):
        script = script if script is not None else self.source("Test-Synthetic.ps1", b"'ok'\n")
        return (name, str(path), old, b"replaced\n", str(script), edition, expect)

    def check_cases(self, cases):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = self.offline.check_patterns(cases)
        return code, out.getvalue()

    def test_OFFLINE_SCRIPTS_PATTERN_ZERO_MATCH_FAILS(self):
        healthy = self.source("a.ps1", b"alpha\n")
        stale = self.source("b.ps1", b"beta\n")
        code, out = self.check_cases([self.case("healthy first", healthy, b"alpha\n"), self.case("stale second", stale, b"gamma\n")])
        self.assertEqual(code, 1, out)
        self.assertIn("NO-OP (pattern matched 0 times)  stale second", out)
        self.assertNotIn("healthy first", out)
        self.assertIn("2 cases, 1 not matching exactly once.", out)

    def test_OFFLINE_SCRIPTS_PATTERN_REFUSALS(self):
        path = self.source("a.ps1", b"alpha\nbeta\n")
        code, out = self.check_cases([
            self.case("odd edition", path, b"alpha\n", edition="core"),
            self.case("no script", path, b"alpha\n", script=self.scratch / "absent.ps1"),
            self.case("no label", path, b"alpha\n", expect=" "),
            ("same bytes", str(path), b"beta\n", b"beta\n", str(path), "desktop", "label"),
            self.case("same bytes", path, b"beta\n"),
        ])
        self.assertEqual(code, 1, out)
        self.assertIn("UNKNOWN EDITION  odd edition ('core')", out)
        self.assertIn("NO SCRIPT  no script", out)
        self.assertIn("NO EXPECTED LABEL  no label", out)
        self.assertIn("IDENTICAL MUTANT  same bytes", out)
        self.assertIn("DUPLICATE CASE ID  same bytes", out)
        self.assertIn("5 cases, 5 not matching exactly once.", out)

    def test_OFFLINE_SCRIPTS_PATTERN_CRLF_WITNESS(self):
        code, out = self.check_cases([self.case("crlf", self.source("a.ps1", b"one\r\ntwo\r\n"), b"one\ntwo\n")])
        self.assertEqual(code, 0, out)
        self.assertIn("1 cases, 0 not matching exactly once.", out)

    def test_OFFLINE_SCRIPTS_GRADE(self):
        marker = self.offline.CHILD_MARKER
        grade = self.offline.grade
        self.assertEqual(grade(1, "PASS a\n" + marker + "Script: THE LABEL here\n", "THE LABEL"), ("FIRED", "Script: THE LABEL here"))
        self.assertEqual(grade(0, "PASS a\nPASS b\n", "THE LABEL"), ("SURVIVED", ""))
        # Not FIRED without the label, without a non-zero exit, or with two thrown lines.
        self.assertEqual(grade(1, marker + "Script: another check\n", "THE LABEL")[0], "WRONG")
        self.assertEqual(grade(0, marker + "Script: THE LABEL\n", "THE LABEL")[0], "WRONG")
        self.assertEqual(grade(1, marker + "THE LABEL\n" + marker + "THE LABEL\n", "THE LABEL")[0], "WRONG")
        self.assertEqual(grade(1, "a crash with no thrown line\n", "THE LABEL"), ("WRONG", "exit 1 with no thrown line"))

    def test_OFFLINE_SCRIPTS_CHILD_COMMAND_QUOTES_THE_PATH(self):
        command = self.offline.child_command(r"C:\it's here\Test-X.ps1")
        self.assertIn(r"& 'C:\it''s here\Test-X.ps1'", command)
        self.assertIn("'" + self.offline.CHILD_MARKER + "'", command)
        self.assertTrue(command.endswith("exit 0"), command)

    def main_run(self, case, journal, argv=(), write=None):
        """The real main() over one fixture case and a private journal. run() is a stand-in that reads the fixture: it
        fails with the case's label while the mutant is in the file and passes otherwise, so no PowerShell child starts."""
        offline = self.offline
        target, mutant_text = case[1], case[3].rstrip(b"\n")

        def run(script, edition):
            if mutant_text in Path(target).read_bytes():
                return 1, offline.CHILD_MARKER + "Fixture: " + case[6] + "\n"
            return 0, "PASS fixture\n"

        patches = [("CASES", (case,)), ("JOURNAL_PATH", str(journal)), ("JOURNAL", None), ("run", run)]
        if write is not None:
            patches.append(("write", write))
        out = io.StringIO()
        with contextlib.ExitStack() as stack:
            for name, value in patches:
                stack.enter_context(mock.patch.object(offline, name, value))
            stack.enter_context(mock.patch.object(sys, "argv", ["mutate-offline-scripts.py", *argv]))
            stack.enter_context(contextlib.redirect_stdout(out))
            code = offline.main()
        return code, out.getvalue()

    def test_OFFLINE_SCRIPTS_INTERRUPTED_RUN_REPAIRED_BEFORE_VALIDATION(self):
        # Codex's review of 27a85b08: a run killed after writing its mutant leaves the mutant and the journal; the next
        # ordinary run must put the original back byte-identical and remove the journal BEFORE validating the selected
        # anchors (which no longer match the mutant), then go on. Fixture copy and private journal only.
        original = b"alpha\r\nkeep me\r\n"
        target = self.source("fixture.ps1", original)
        script = self.source("Test-Fixture.ps1", b"'ok'\n")
        journal = self.scratch / "private.restore-journal.json"
        case = ("fixture case", str(target), b"alpha\n", b"MUTANT\n", str(script), "pwsh", "FIXTURE_LABEL")
        real_write, writes = self.offline.write, []

        def killed_during_restore(path, data):
            writes.append(data)
            if len(writes) == 2:
                raise OSError("synthetic hard kill before the restore")
            real_write(path, data)

        with self.assertRaises(OSError):
            self.main_run(case, journal, write=killed_during_restore)
        self.assertIn(b"MUTANT", target.read_bytes())
        self.assertTrue(journal.exists())
        # --check-patterns stays read-only with the mutant stranded: it reports and writes nothing.
        code, out = self.check_cases([case])
        self.assertEqual(code, 1, out)
        self.assertIn(b"MUTANT", target.read_bytes())
        self.assertTrue(journal.exists())
        code, out = self.main_run(case, journal)
        self.assertEqual(code, 0, out)
        self.assertIn("REPAIRED: %s" % target, out)
        self.assertNotIn("REFUSED", out)
        self.assertIn("fixture case", out)
        self.assertIn("1/1 fired.", out)
        self.assertEqual(target.read_bytes(), original)
        self.assertFalse(journal.exists())

    def other_drive_scratch(self):
        """A fresh folder on a different drive from the repository, or None. Candidates: the TEMP this process was given and
        the per-user temp folder under LOCALAPPDATA (the OS default TEMP); the first whose drive differs is used."""
        repo_drive = os.path.splitdrive(os.path.abspath(self.offline.REPO))[0].lower()
        candidates = [tempfile.gettempdir(), os.path.join(os.environ.get("LOCALAPPDATA") or "", "Temp")]
        for candidate in candidates:
            drive = os.path.splitdrive(os.path.abspath(candidate))[0].lower()
            if candidate and os.path.isdir(candidate) and drive and drive != repo_drive:
                folder = Path(tempfile.mkdtemp(prefix="pattern-check-xdrive-", dir=candidate))
                self.addCleanup(shutil.rmtree, folder, True)
                return folder
        return None

    def test_OFFLINE_SCRIPTS_MAIN_ACROSS_DRIVES(self):
        # Codex's re-run of 12e7d2f9 with the OS default TEMP (C:) and the checkout on A:: main() printed
        # os.path.relpath(script, REPO), which raises ValueError across drives, so a fixture there stopped the run. The
        # fixture here is deliberately on another drive from the repository; an ordinary run must grade it and show the
        # script's absolute path.
        folder = self.other_drive_scratch()
        if folder is None:
            self.skipTest("only one drive is available (no temp folder on a drive other than the repository's), so the "
                          "cross-drive case is not exercised")
        target = folder / "fixture.ps1"
        target.write_bytes(b"alpha\nkeep me\n")
        script = folder / "Test-Fixture.ps1"
        script.write_bytes(b"'ok'\n")
        journal = folder / "private.restore-journal.json"
        case = ("cross-drive case", str(target), b"alpha\n", b"MUTANT\n", str(script), "pwsh", "FIXTURE_LABEL")
        code, out = self.main_run(case, journal)
        self.assertEqual(code, 0, out)
        self.assertIn("baseline PASS  %s (pwsh)" % os.path.abspath(str(script)), out)
        self.assertIn("1/1 fired.", out)
        self.assertEqual(target.read_bytes(), b"alpha\nkeep me\n")
        self.assertFalse(journal.exists())

    def test_OFFLINE_SCRIPTS_REAL_CATALOGUE_NAMES_EACH_SCRIPT(self):
        # WITNESS: the real catalogue has at least one case for each of the four scripts the backlog item names.
        scripts = set(os.path.basename(case[4]) for case in self.offline.CASES)
        for name in ("Test-ModuleAssertionContracts.ps1", "Test-IsolatedDotnetEnvironment.ps1",
                     "Test-ModulePublishFreshnessRules.ps1", "Test-InstallerNativeCheckTimeout.ps1"):
            self.assertIn(name, scripts)


class GuardsModuleGrade(ScratchCase):
    """Round 6 (lane T, DECISIONS 98): the guards runner's grade() and rebuild_problem(), on X2c's probe reports
    (handoff/x2c-01a1e8b9-99ab/outbox/f-audit/module-grader-probe.json) and the two real derived-line shapes."""

    @classmethod
    def setUpClass(cls):
        cls.guards = load("mutate-selftest-guards.py", "module_grade_guards_under_test")

    def grade(self, report, code, expect="EXPECTED"):
        return self.guards.grade(report, code, expect)

    def test_GUARDS_GRADE_SOLE_EXPECTED_FIRED(self):
        # WITNESS (X2c's sole_expected_failure): the one shape that fires.
        outcome, labels = self.grade("  [agentbroker] FAIL: EXPECTED\nRESULT=FAIL\n", 1)
        self.assertEqual((outcome, labels), ("FIRED", ["[agentbroker] FAIL: EXPECTED"]))

    def test_GUARDS_GRADE_UNRELATED_BEFORE_EXPECTED_COLLATERAL(self):
        # Owner-delegated decision N-fulltier-1123-05: an extra label from the expected label's OWN group no longer grades
        # COLLATERAL; an extra from another group still does (the original shape of this test, now across two modules).
        outcome, labels = self.grade("  [other] FAIL: UNRELATED\n  [agentbroker] FAIL: EXPECTED\nRESULT=FAIL\n", 1)
        self.assertTrue(outcome.startswith("COLLATERAL (1 other"), outcome)
        self.assertEqual(labels, ["[other] FAIL: UNRELATED", "[agentbroker] FAIL: EXPECTED"])

    def test_GUARDS_COLLATERAL_REQUIRES_FAILING_CHILD_EXIT(self):
        report = "  [other] FAIL: UNRELATED\n  [agentbroker] FAIL: EXPECTED\nRESULT=FAIL\n"
        outcome, _ = self.grade(report, 0)
        self.assertTrue(outcome.startswith("WRONG (expected FAIL line but exit 0"), outcome)

    def test_GUARDS_COLLATERAL_REQUIRES_COLUMN_ZERO_FAILURE_VERDICT(self):
        report = "  [other] FAIL: UNRELATED\n  [agentbroker] FAIL: EXPECTED\n  RESULT=FAIL\n"
        outcome, _ = self.grade(report, 17)
        self.assertEqual(outcome, "BROKEN (expected FAIL line but no column-0 RESULT=FAIL)")

    # ---- lane bl/e ----
    # N-fulltier-1123-05, both sides of the one rule: extras in the expected label's own group grade FIRED-IN-GROUP and are
    # listed in the outcome; any extra outside it keeps the case COLLATERAL; an ambiguous fragment stays COLLATERAL.
    def test_GUARDS_GRADE_IN_GROUP_EXTRA_FIRED_IN_GROUP_AND_LISTED(self):
        outcome, labels = self.grade("  [agentbroker] FAIL: UNRELATED\n  [agentbroker] FAIL: EXPECTED\nRESULT=FAIL\n", 1)
        self.assertEqual(outcome, "FIRED-IN-GROUP (1 extra label(s) in the expected label's own group [agentbroker]: "
                                  "[agentbroker] FAIL: UNRELATED)")
        self.assertEqual(labels, ["[agentbroker] FAIL: UNRELATED", "[agentbroker] FAIL: EXPECTED"])

    def test_GUARDS_GRADE_HOST_PREFIX_GROUP(self):
        report = "FAIL: host-a11y: settings: one\nFAIL: host-a11y: settings: EXPECTED\nRESULT=FAIL\n"
        outcome, _ = self.grade(report, 1)
        self.assertTrue(outcome.startswith("FIRED-IN-GROUP (1 extra label(s) in the expected label's own group host-a11y:"), outcome)
        # WITNESS: a sibling host group (another prefix) beside it is outside the group.
        outcome, _ = self.grade("FAIL: parity run: one\nFAIL: parity policy: EXPECTED\nRESULT=FAIL\n", 1)
        self.assertTrue(outcome.startswith("COLLATERAL (1 other"), outcome)

    def test_GUARDS_GRADE_MIXED_EXTRAS_STAY_COLLATERAL(self):
        report = "  [m] FAIL: same\n  [n] FAIL: other\n  [m] FAIL: EXPECTED\nRESULT=FAIL\n"
        outcome, _ = self.grade(report, 1)
        self.assertTrue(outcome.startswith("COLLATERAL (2 other"), outcome)

    def test_GUARDS_GRADE_UNGROUPED_EXTRA_STAYS_COLLATERAL(self):
        # A label with no group of its own (no module tag, SelfTest class or "prefix:" form) is never in anyone's group.
        outcome, _ = self.grade("FAIL: a bare failure\n  [m] FAIL: EXPECTED\nRESULT=FAIL\n", 1)
        self.assertTrue(outcome.startswith("COLLATERAL (1 other"), outcome)

    def test_GUARDS_GRADE_IN_GROUP_STILL_NEEDS_EVERY_CHANNEL(self):
        # FIRED-IN-GROUP is FIRED's rule with in-group extras allowed, nothing else: exit 0 is still WRONG.
        outcome, _ = self.grade("  [m] FAIL: same\n  [m] FAIL: EXPECTED\nRESULT=FAIL\n", 0)
        self.assertTrue(outcome.startswith("WRONG (expected FAIL line but exit 0"), outcome)

    def test_GUARDS_LABEL_GROUPS(self):
        group = self.guards.label_group
        self.assertEqual(group("[remembrance] FAIL: x"), "[remembrance]")
        self.assertEqual(group("FAIL TickPackEmitterSelfTest/case: x"), "TickPackEmitterSelfTest")
        self.assertEqual(group("FAIL: host-a11y: settings: x"), "host-a11y:")
        self.assertIsNone(group("FAIL: a bare failure"))

    def test_GUARDS_NOT_RUN_REAL_INPUT_OUTCOME(self):
        # N-fulltier-1123-04: the two real-keypress cases grade NOT RUN, with the reason, when real input is withheld; they
        # are never graded, so never WRONG; with input allowed, and for every other case, there is no such outcome.
        withheld = {self.guards.NO_REAL_INPUT_VARIABLE: "1"}
        for name in self.guards.NEEDS_REAL_INPUT:
            outcome = self.guards.real_input_outcome(name, withheld)
            self.assertTrue(outcome.startswith("NOT RUN (it tests the real Scroll Lock press, which "
                                               "DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT=1 withholds"), outcome)
        self.assertIsNone(self.guards.real_input_outcome(self.guards.NEEDS_REAL_INPUT[0], {}))
        self.assertIsNone(self.guards.real_input_outcome("some other case", withheld))
        self.assertEqual(len(self.guards.NEEDS_REAL_INPUT), 2)

    def test_GUARDS_GRADE_EXPECTED_WITH_SKIP_NOT_FIRED(self):
        outcome, _ = self.grade("  [agentbroker] FAIL: EXPECTED\nSKIP: unexecuted guard\nRESULT=FAIL\n", 1)
        self.assertTrue(outcome.startswith("COLLATERAL (EXC/SKIP"), outcome)

    def test_GUARDS_GRADE_EXPECTED_EXIT_0_NOT_FIRED(self):
        outcome, _ = self.grade("  [agentbroker] FAIL: EXPECTED\nRESULT=FAIL\n", 0)
        self.assertTrue(outcome.startswith("WRONG (expected FAIL line but exit 0"), outcome)

    def test_GUARDS_GRADE_NO_RESULT_FAIL_NOT_FIRED(self):
        outcome, _ = self.grade("  [agentbroker] FAIL: EXPECTED\n", 1)
        self.assertTrue(outcome.startswith("BROKEN (expected FAIL line but no column-0 RESULT=FAIL"), outcome)

    def test_GUARDS_GRADE_MODULE_ECHO_DERIVED_FIRED(self):
        # The real --module-selftest shape: ModuleConventionSelfTest echoes a failed module verdict on its own line.
        report = ("PASS: the module exposes static bool SelfTest(out string detail)\n  [blinkingled] PASS: other\n"
                  "  [blinkingled] FAIL: EXPECTED\n  [blinkingled] RESULT=FAIL\nFAIL: the module's own self-test passed\n"
                  "RESULT=FAIL\n")
        self.assertEqual(self.grade(report, 1), ("FIRED", ["[blinkingled] FAIL: EXPECTED"]))

    def test_GUARDS_GRADE_ECHO_ALONE_IS_A_FAILURE(self):
        # Without a module line beside it the echo is a failure in its own right, never silently dropped.
        outcome, labels = self.grade("FAIL: the module's own self-test passed\nRESULT=FAIL\n", 1)
        self.assertEqual((outcome, labels), ("WRONG -- failed elsewhere", ["FAIL: the module's own self-test passed"]))

    def test_GUARDS_GRADE_CORETESTS_HEADER_DERIVED_FIRED(self):
        report = "PASS: 149 groups\nFAIL: 1 regression group(s).\nFAIL: Group: broke\nRESULT=FAIL\n"
        self.assertEqual(self.grade(report, 1, "Group"), ("FIRED", ["FAIL: Group: broke"]))

    def test_GUARDS_GRADE_AMBIGUOUS_FRAGMENT_COLLATERAL(self):
        outcome, _ = self.grade("  [m] FAIL: EXPECTED one\n  [m] FAIL: EXPECTED two\nRESULT=FAIL\n", 1)
        self.assertTrue(outcome.startswith("COLLATERAL (0 other failing label(s), 1 ambiguous"), outcome)

    def test_GUARDS_GRADE_MULTI_OWNER_FIRED(self):
        # WITNESS: a documented multi-label owner fires on exactly its set.
        outcome, _ = self.grade("  [m] FAIL: ALPHA\n  [m] FAIL: BETA\nRESULT=FAIL\n", 1, ("ALPHA", "BETA"))
        self.assertEqual(outcome, "FIRED")

    def test_setpane_absent_audio_declares_both_failures_in_report_order(self):
        name = "setpane-1207: an absent saved audio device is shown as the default device again"
        declared = next(case[-1] for case in self.guards.CASES if case[0] == name)
        # Stable labels from the Preferences fixture, first with devices and then with an empty list.
        report = ("FAIL: absent choice: the default device chosen over an absent saved audio device is saved\n"
                  "FAIL: absent choice: with no devices enumerated, the system default is offered beside "
                  "an absent saved device and saves an empty id\n"
                  "RESULT=FAIL\n")
        outcome, observed = self.grade(report, 1, declared)
        self.assertEqual(outcome, "FIRED")
        self.assertEqual(["FAIL: " + label for label in declared], observed)

    def test_GUARDS_GRADE_MULTI_OWNER_MISSING_NOT_FIRED(self):
        outcome, _ = self.grade("  [m] FAIL: ALPHA\nRESULT=FAIL\n", 1, ("ALPHA", "BETA"))
        self.assertEqual(outcome, "WRONG -- expected label(s) absent: BETA")

    def test_GUARDS_GRADE_VERDICT_RECORD_KEEPS_EVERY_VERDICT_LINE(self):
        report = ("PASS: fine\n  [m] PASS: also fine\n  [m] FAIL: EXPECTED\nSKIP: part\nEXC: threw\n  [m] RESULT=FAIL\n"
                  "RESULT=FAIL\n")
        self.assertEqual(self.guards.verdict_record(report),
                         ["[m] FAIL: EXPECTED", "SKIP: part", "EXC: threw", "[m] RESULT=FAIL", "RESULT=FAIL"])

    def artifact(self, data, age):
        path = self.source("module.dll", data)
        stamp = path.stat().st_mtime
        return str(path), stamp - age

    def test_GUARDS_REBUILD_APPHOST_NEVER_PROOF(self):
        # Round 9 (DECISIONS 121): the framework-dependent host's build re-touches its apphost .exe with IDENTICAL bytes and
        # changes only the .dll beside it. The rebuild proof refuses the .exe for exactly that reason (bytes unchanged though
        # its mtime advanced) and accepts the .dll: why host cases name the .dll and --check-patterns refuses an .exe artefact.
        exe = self.source("Host.exe", b"apphost bytes")
        dll = self.source("Host.dll", b"code before the mutant")
        baseline = {path: self.guards.artifact_sha256(str(path)) for path in (exe, dll)}
        before = {path: path.stat().st_mtime - 10 for path in (exe, dll)}
        exe.write_bytes(b"apphost bytes")
        dll.write_bytes(b"code after the mutant")
        problem = self.guards.rebuild_problem(str(exe), before[exe], baseline[exe])
        self.assertIsNotNone(problem)
        self.assertIn("Host.exe rebuilt with the baseline SHA-256", problem)
        self.assertIsNone(self.guards.rebuild_problem(str(dll), before[dll], baseline[dll]))

    def test_GUARDS_REBUILD_SAME_SHA_BROKEN(self):
        path, before = self.artifact(b"baseline bytes", 10)
        problem = self.guards.rebuild_problem(path, before, self.guards.artifact_sha256(path))
        self.assertIsNotNone(problem)
        self.assertIn("rebuilt with the baseline SHA-256", problem)

    def test_GUARDS_REBUILD_NOT_ADVANCED_BROKEN(self):
        path, before = self.artifact(b"mutant bytes", -10)
        self.assertEqual(self.guards.rebuild_problem(path, before, "0" * 64), "module.dll not rebuilt")

    def test_GUARDS_REBUILD_UNKNOWN_BASELINE_BROKEN(self):
        # Round 7 (T6-X1C-1, DECISIONS 106): an artefact the baseline never hashed cannot prove the mutant reached it, however
        # new its timestamp.
        path, before = self.artifact(b"mutant bytes", 10)
        self.assertEqual(self.guards.rebuild_problem(path, before, None), "module.dll has no baseline SHA-256")

    def test_GUARDS_REBUILD_CHANGED_SHA_ACCEPTED(self):
        # WITNESS: an advanced timestamp and a changed hash are the proof.
        path, before = self.artifact(b"mutant bytes", 10)
        self.assertIsNone(self.guards.rebuild_problem(path, before, "0" * 64))


class FakeTree:
    """Fake csproj builds over scratch files, for score() in GuardsScoreCarryOver. A project owns artefacts, each compiled from
    its sources' CURRENT bytes (so two projects can share a source); every write advances the artefact's mtime. The fake
    self-test loads every artefact and script at once and fails one label for each that holds a mutant, which is the
    carry-over's worst case: a stale artefact anywhere shows up in the next case's labels."""

    def __init__(self, scratch):
        self.scratch = scratch
        (scratch / "src").mkdir()
        (scratch / "bin").mkdir()
        self.projects = {}
        self.labels = {}
        self.builds = []
        self.build_all_calls = 0
        self.faults = {}
        self.skip_on_baseline = set()
        self.head = "aaaaaaaaaaaa"
        self.clock = time.time()

    def source(self, name):
        path = self.scratch / "src" / name
        if not path.exists():
            path.write_bytes(b"clean\n")
        return str(path)

    def project(self, name, artifacts):
        """artifacts: [(artefact name, [source names], label)]; returns the csproj and the artefact paths."""
        csproj = str(self.scratch / name)
        owned = []
        for artifact, sources, label in artifacts:
            path = str(self.scratch / "bin" / artifact)
            owned.append((path, [self.source(source) for source in sources]))
            self.labels[path] = label
        self.projects[csproj] = owned
        return csproj, [path for path, _ in owned]

    def script(self, name, label):
        """A csproj-None case's script, which the self-test reads directly (the TEMPLATE and MODULE-SELFTESTS shape)."""
        path = self.source(name)
        self.labels[path] = label
        return path

    def put(self, path, data):
        Path(path).write_bytes(data)
        self.clock += 10
        os.utime(path, (self.clock, self.clock))

    def compile(self, csproj, skip=()):
        for path, sources in self.projects[csproj]:
            if path not in skip:
                os.makedirs(os.path.dirname(path), exist_ok=True)
                self.put(path, b"BUILT " + b"+".join(Path(source).read_bytes() for source in sources))

    def build(self, csproj):
        self.builds.append(csproj)
        fault = self.faults.get((csproj, self.builds.count(csproj)))
        if fault == "raise":
            raise subprocess.TimeoutExpired(["dotnet", "build", csproj], 1800)
        if fault == "fail":
            return False, "synthetic: error CS0000 before any output"
        if isinstance(fault, tuple) and fault[0] == "skip":
            # Design v3: a rebuild that leaves one output as it was (here, still the previous case's mutant).
            self.compile(csproj, skip=(fault[1],))
            return True, ""
        self.compile(csproj)
        if isinstance(fault, tuple) and fault[0] == "add":
            os.makedirs(os.path.dirname(fault[1]), exist_ok=True)
            self.put(fault[1], b"a file the baseline did not have")
        if fault == "partial":
            return False, "synthetic: error CS0000 after a partial write"
        if isinstance(fault, tuple) and fault[0] == "omit":
            os.remove(fault[1])
        if isinstance(fault, tuple) and fault[0] == "drift":
            self.put(fault[1], b"DRIFT " + Path(fault[1]).read_bytes())
            if len(fault) > 2:
                self.head = fault[2]
        return True, ""

    def build_all(self):
        self.build_all_calls += 1
        for csproj in self.projects:
            self.compile(csproj, self.skip_on_baseline if self.build_all_calls == 1 else ())
        return True, ""

    def watched_selftest(self, flag, marker):
        failing = [label for path, label in self.labels.items()
                   if os.path.isfile(path) and b"MUTANT" in Path(path).read_bytes()]
        report = "PASS: synthetic\n" + "".join("FAIL: %s\n" % label for label in failing)
        return report + ("RESULT=FAIL\n" if failing else "RESULT=PASS\n"), (1 if failing else 0), None


class GuardsInputPolicyChecks(ScratchCase):
    """Run a flag-free synthetic plan through the scorer with every terminal launch intercepted."""

    held = ("the SendInput P/Invoke resolves against a DLL that does not exist",
            "the self-test's pairing keypress is deleted")
    ordinary = "ordinary Blinking LED row"

    def check_default(self, *, caller_pin=None, only=None, refusal=None):
        import mutation_caseplan

        guards = load("mutate-selftest-guards.py", "guard_input_policy")
        key = guards.NO_REAL_INPUT_VARIABLE
        blink = "--module-selftest=blinkingled"
        marker = "policy.txt"
        tree = FakeTree(self.scratch)
        project, (artifact,) = tree.project("policy.csproj", [("policy.dll", ["policy.cs"], "input policy")])
        source = Path(tree.source("policy.cs"))
        cases = [(name, str(source), b"clean", ("row-%d" % i).encode(), project, artifact, blink, marker, "input policy")
                 for i, name in enumerate((*self.held, self.ordinary))]
        exe = str(self.source("synthetic-host.exe", b"inert host"))
        core = str(self.source("synthetic-core.exe", b"inert core"))
        parent = {"TEMP": str(self.scratch), "TMP": str(self.scratch)}
        if caller_pin is not None:
            parent[key] = caller_pin
        selected = [case[0] for case in cases if only is None or only in case[0]]
        routes = set()
        led = []
        locks = []
        output = io.StringIO()

        @contextlib.contextmanager
        def capture_mutex(resource, timeout):
            locks.append(resource)
            yield True

        def terminal(command, *, env, **options):
            self.assertEqual({k: v for k, v in env.items() if k.upper() == key}, {key: "1"},
                             "terminal child must receive exactly one canonical input suppression pin: %s" % command)
            if "EXPLICIT_POLICY_PROBE" in env:
                routes.add(env["EXPLICIT_POLICY_PROBE"])
            elif command == [core]:
                routes.add("CoreTests")
            elif command[0] == "powershell.exe":
                routes.add("PowerShell")
            elif command[:3] == ["dotnet", "build", project]:
                routes.add("build")
                tree.compile(project)
            else:
                self.assertEqual(command, [exe, blink], "unexpected child in the synthetic input-policy test")
                label = source.read_text(encoding="utf-8").strip()
                led.append(label)
                self.assertIn(label, ("clean", "row-2"), "a withheld case reached the process boundary")
                failing = label != "clean" or refusal == "baseline"
                report = "FAIL: input policy\nRESULT=FAIL\n" if failing else "PASS: input policy\nRESULT=PASS\n"
                Path(env["TEMP"], marker).write_text(report, encoding="utf-8")
                return subprocess.CompletedProcess(command, int(failing), b"", b"")
            return subprocess.CompletedProcess(command, 0, "PASS: synthetic\n", "")

        def build_all():
            guards.coretests(5)
            guards.module_selftests_runner(5)
            # A raw explicit dictionary can contain both Windows spellings. Both wrappers must normalize it.
            overrides = {key: "1", key.lower(): "0", "EXPLICIT_POLICY_PROBE": "explicit-text"}
            guards.run_text([exe, blink], env=overrides)
            guards.run_bytes([exe, "--ordinary-selftest"], env={**overrides, "EXPLICIT_POLICY_PROBE": "explicit-bytes"})
            return guards.build(project)

        def check_startup():
            notices = [line for line in output.getvalue().splitlines() if line.startswith("REAL INPUT:")]
            reason = "by %s=1" % key if (caller_pin or "").strip() == "1" else "by default"
            self.assertTrue(notices and notices[0].startswith("REAL INPUT: withheld " + reason), notices)
            self.assertCountEqual(notices[1:], ["REAL INPUT: NOT RUN (%s) %s" %
                                               ("selected" if name in selected else "unselected", name)
                                               for name in self.held])

        repair = guards.repair_stranded_mutant

        def check_before_repair():
            check_startup()
            return 2 if refusal == "recovery" else repair()

        settings = {"CASES": cases, "EXE": exe, "CORETESTS_EXE": core, "HOST_DLL": str(self.scratch / "host.dll"),
                    "TEMP": str(self.scratch), "OWNED_TREES": {}, "build_all": build_all, "worktree_head": lambda: "a" * 40,
                    "documents_folder": lambda: None, "documents_watch_selfcheck": lambda scratch: [],
                    "journal_path": lambda path: str(self.scratch / "journal.json"), "utf8_stdio": lambda: None,
                    "time": types.SimpleNamespace(sleep=lambda seconds: None, monotonic=time.monotonic),
                    "session_mutex": capture_mutex, "repair_stranded_mutant": check_before_repair}
        with contextlib.ExitStack() as stack:
            for name, value in settings.items():
                stack.enter_context(mock.patch.object(guards, name, value))
            stack.enter_context(mock.patch.object(os, "environ", parent))
            argv = ["mutate-selftest-guards.py"] + (["--only", only] if only else [])
            stack.enter_context(mock.patch.object(sys, "argv", argv))
            stack.enter_context(mock.patch.object(subprocess, "Popen", side_effect=AssertionError("real child forbidden")))
            stack.enter_context(mock.patch.object(mutation_caseplan, "run_text", return_value=subprocess.CompletedProcess(
                ["git"], 0, "a" * 40, "")))
            for name in ("run_text", "run_bytes"):
                stack.enter_context(mock.patch.object(guards.mutation_process, name, side_effect=terminal))
            stack.enter_context(contextlib.redirect_stdout(output))
            self.assertEqual(guards.main(), 2 if refusal else 0, output.getvalue())

        check_startup()
        if not refusal and any(name in selected for name in self.held):
            reason = "by %s=1" % key if (caller_pin or "").strip() == "1" else "by default"
            summaries = [line for line in output.getvalue().splitlines() if "case(s) NOT RUN:" in line]
            self.assertEqual(len(summaries), 1)
            self.assertIn("real input was withheld " + reason, summaries[0])
        self.assertEqual(source.read_bytes(), b"clean\n")
        self.assertEqual(routes, set() if refusal == "recovery" else
                         {"CoreTests", "PowerShell", "explicit-text", "explicit-bytes", "build"})
        expected_led = [] if refusal == "recovery" else ["clean"]
        if not refusal and self.ordinary in selected:
            expected_led.append("row-2")
        self.assertEqual(led, expected_led)
        self.assertEqual(locks, [None] * len(led), "withheld children must not acquire the Scroll Lock mutex")
        for name in (*self.held, self.ordinary):
            outcomes = [line.strip()[len(name):].strip() for line in output.getvalue().splitlines()
                        if line.startswith(" ") and line.lstrip().startswith(name)]
            if refusal or name not in selected:
                self.assertEqual(outcomes, [], name)
            elif name == self.ordinary:
                self.assertEqual(outcomes, ["FIRED"], name)
            else:
                self.assertEqual(len(outcomes), 1, name)
                self.assertTrue(outcomes[0].startswith("NOT RUN") and key + "=1" in outcomes[0], (name, outcomes))

    def test_GUARDS_ACL_SELF_CHECK_PINS_BOTH_NATIVE_CHILDREN(self):
        guards = load("mutate-selftest-guards.py", "guard_acl_input_policy")
        key = guards.NO_REAL_INPUT_VARIABLE
        commands = []

        def record(command, **options):
            commands.append((command[0], command[2], {k: v for k, v in options.get("env", {}).items() if k.upper() == key}))
            return subprocess.CompletedProcess(command, 0, b"", b"")

        watch = mock.Mock()
        watch.finish.side_effect = ["a change was seen", "a change was seen", "could not be listed whole", None, None]
        with mock.patch.object(os, "environ", {key.lower(): "0"}), \
                mock.patch.object(guards, "DocumentsWatch", return_value=watch), \
                mock.patch.object(subprocess, "run", side_effect=record):
            self.assertEqual(guards.documents_watch_selfcheck(str(self.scratch / "acl-cases")), [])
        self.assertEqual(commands, [("icacls", "/deny", {key: "1"}), ("icacls", "/remove:d", {key: "1"})])

    def test_GUARDS_CLI_DEFAULT_WITHHOLDS_REAL_INPUT(self):
        self.check_default()

    def test_GUARDS_ATTENDED_REQUEST_RESPECTS_EXPLICIT_VETO(self):
        guards = load("mutate-selftest-guards.py", "guard_input_veto")
        key = guards.NO_REAL_INPUT_VARIABLE
        with mock.patch.object(guards, "CHILD_ENV", {}), mock.patch.object(os, "environ", {}):
            self.assertEqual(guards.input_environment({key: "1"}, attended=True)[key], "1")

    def test_GUARDS_PARSER_REJECTS_ABBREVIATED_INPUT_OPTION(self):
        guards = load("mutate-selftest-guards.py", "guard_input_spelling")
        error = io.StringIO()
        with contextlib.redirect_stderr(error), self.assertRaises(SystemExit) as refused:
            guards.argument_parser().parse_args(["--allow"])
        self.assertEqual(refused.exception.code, 2)
        self.assertIn("unrecognized arguments: --allow", error.getvalue())

    def test_GUARDS_CLI_CALLER_ZERO_STAYS_WITHHELD(self):
        self.check_default(caller_pin="0")

    def test_GUARDS_CLI_CALLER_ONE_STAYS_WITHHELD(self):
        self.check_default(caller_pin=" 1 ")

    def test_GUARDS_CLI_ORDINARY_FILTER_NAMES_BOTH_UNSELECTED(self):
        self.check_default(only=self.ordinary)

    def test_GUARDS_CLI_HELD_FILTER_NAMES_SELECTED_AND_UNSELECTED(self):
        self.check_default(only=self.held[0])

    def test_GUARDS_CLI_STARTUP_PRECEDES_RECOVERY_REFUSAL(self):
        self.check_default(refusal="recovery")

    def test_GUARDS_CLI_STARTUP_PRECEDES_BASELINE_REFUSAL(self):
        self.check_default(refusal="baseline")


class GuardsScoreCarryOver(ScratchCase):
    """Marathon-1106 lane G round 1 (N-P4-cross-artifact-mutant-carryover-01; 1105 DECISIONS 150, X1d's 010): score() must leave
    the switched-away target at its clean bytes before the next case, and stop the run when it cannot. The real score(),
    grade() and rebuild_problem() run over FakeTree; nothing is built and no product file is read or written. The killing
    mutations and their expected failing sets are in the round's killers file (E6 lanes/G/r01; v4: killers-v3)."""

    @classmethod
    def setUpClass(cls):
        cls.guards = load("mutate-selftest-guards.py", "carryover_guards_under_test")

    def setUp(self):
        super().setUp()
        self.tree = FakeTree(self.scratch)
        (self.scratch / "run").mkdir()

    def case(self, name, csproj, source, artifact, label):
        return (name, source, b"clean", b"MUTANT", csproj, artifact, "--synthetic", "synthetic.txt", label)

    def score(self, cases, catalogue=None, owned=None, patches=()):
        """(exit, stdout, rows): rows maps a case name to [outcome, failing labels]. owned: OWNED_TREES for the run (none by
        default, so the real AgentBroker worker path is never walked). patches: further (object, name, value) for this run."""
        guards = self.guards
        out = io.StringIO()
        # The artefact watch's host exe and dll (N-guards-concurrent-build-01) are scratch paths unless a test names its own,
        # so a real build of this tree during the unit tests cannot read as a change under a synthetic run.
        defaults = ((guards, "EXE", str(self.scratch / "bin" / "absent-host.exe")),
                    (guards, "HOST_DLL", str(self.scratch / "bin" / "absent-host.dll")))
        with contextlib.ExitStack() as stack:
            for target, name, value in tuple(defaults) + tuple(patches):
                stack.enter_context(mock.patch.object(target, name, value))
            for name, value in (("RUN_TEMP", str(self.scratch / "run")), ("CASES", list(catalogue or cases)),
                                ("OWNED_TREES", dict(owned or {})),
                                ("build", self.tree.build), ("build_all", self.tree.build_all),
                                ("watched_selftest", self.tree.watched_selftest),
                                ("documents_watch_selfcheck", lambda scratch: []),
                                ("documents_watch_notice", lambda: "DOCUMENTS WATCH: synthetic"),
                                ("worktree_head", lambda: self.tree.head),
                                ("time", types.SimpleNamespace(sleep=lambda seconds: None, monotonic=time.monotonic))):
                stack.enter_context(mock.patch.object(guards, name, value))
            stack.enter_context(contextlib.redirect_stdout(out))
            code = guards.score(types.SimpleNamespace(cases=cases, indices=list(range(1, len(cases) + 1))))
        rows, current = {}, None
        for line in out.getvalue().splitlines():
            if line.startswith("  ") and not line.startswith("   ") and len(line) > 55:
                current = line[2:54].rstrip()
                rows[current] = [line[55:], None]
            elif current is not None and line.startswith("        failing labels ("):
                text = line.split("): ", 1)[1]
                rows[current][1] = [] if text == "none" else text.split(" | ")
        return code, out.getvalue(), rows

    def gallery_score(self, available, alter=None, prepared=False):
        guards = self.guards
        linked = "GALLERY_LINKED_XML"
        labels = list(dict.fromkeys(label for c in guards.CASES if c[6] == guards.GALLERY_FLAG
                                    for label in guards.gallery_expectations(c[8])))
        self.assertIn(linked, labels)
        self.assertGreater(len(labels), 1)
        # A future row outside this shard must still have observable evidence in every partial baseline.
        future = "GALLERY_FUTURE_UNSELECTED"
        labels.append(future)
        all_labels = labels + ["OTHER_FIXTURE"]
        project, (artifact,) = self.tree.project("gallery.csproj", [
            ("gallery.dll", [label + ".cs" for label in all_labels], "Gallery")])
        plan = [(label, self.tree.source(label + ".cs"), b"clean", ("MUTANT-" + label).encode(), project,
                 artifact, "--other-fixture" if label == "OTHER_FIXTURE" else guards.GALLERY_FLAG,
                 "fixture.txt", label) for label in all_labels]
        def report(flag, marker):
            loaded = Path(artifact).read_bytes().split(b"+")
            active = next((label for label in all_labels if any(
                segment.removeprefix(b"BUILT ").strip() == ("MUTANT-" + label).encode() for segment in loaded)), None)
            if flag == "--other-fixture":
                if active == "OTHER_FIXTURE":
                    return "FAIL: OTHER_FIXTURE\nRESULT=FAIL\n", 1, None
                return "PASS: OTHER_FIXTURE\nRESULT=PASS\n", 0, None
            self.assertEqual(flag, guards.GALLERY_FLAG)
            lines = ["GALLERY_HOST_SHA256=" + "a" * 64]
            for label in labels:
                if label == linked and not available:
                    lines.append(guards.GALLERY_LINK_MARKER)
                else:
                    lines.append(("FAIL: " if active == label else "PASS: ") + label)
            code = 1 if active or not available else 0
            lines.append("RESULT=FAIL" if active else ("RESULT=PASS" if available else "RESULT=NOT_RUN"))
            if alter:
                lines, code = alter(lines, code, active)
            return "\n".join(lines) + "\n", code, None
        child = {"DESKTOP_AI_COMPANION_GALLERY_LINK_FIXTURE": str(self.scratch / "gallery-link-fixture")} if prepared else {}
        self.tree.watched_selftest = report
        selected = [case for case in plan if case[0] != future]
        return self.score(selected, catalogue=plan, patches=((guards, "CHILD_ENV", child),)), [c[0] for c in selected]

    def test_GUARDS_GALLERY_MISSING_LINK_GRADES_RUNNABLE_ROWS(self):
        (code, text, rows), labels = self.gallery_score(False)
        self.assertEqual(code, 0, text)
        self.assertEqual(rows["GALLERY_LINKED_XML"][0], self.guards.GALLERY_LINK_OUTCOME)
        for label in labels:
            if label != "GALLERY_LINKED_XML":
                self.assertEqual(rows[label], ["FIRED", ["FAIL: " + label]], text)
        self.assertEqual(len(self.tree.builds), len(labels) - 1)
        self.assertIn("%d/%d fired." % (len(labels) - 1, len(labels) - 1), text)
        self.assertIn("1 case(s) NOT RUN: " + self.guards.GALLERY_LINK_REASON, text)

    def test_GUARDS_GALLERY_PREPARED_LINK_GRADES_EVERY_ROW(self):
        (code, text, rows), labels = self.gallery_score(True, prepared=True)
        self.assertEqual(code, 0, text)
        for label in labels:
            self.assertEqual(rows[label], ["FIRED", ["FAIL: " + label]], text)
        self.assertEqual(len(self.tree.builds), len(labels))
        self.assertNotIn("case(s) NOT RUN:", text)

    def test_GUARDS_GALLERY_REFUSES_UNPROVEN_BASELINES(self):
        for name, available, prepared, old, new in (
            ("missing sibling", False, False, "PASS: GALLERY_LINKED_ENTRY", ""),
            ("missing unselected future witness", False, False, "PASS: GALLERY_FUTURE_UNSELECTED", ""),
            ("duplicate sibling", False, False, "PASS: GALLERY_LINKED_ENTRY", "PASS: GALLERY_LINKED_ENTRY\nPASS: GALLERY_LINKED_ENTRY"),
            ("missing strong proof", True, True, "PASS: GALLERY_LINKED_XML", ""),
            ("malformed claim", True, True, "PASS: GALLERY_LINKED_XML", "FAIL: GALLERY_LINKED_XML"),
            ("claimed unavailable", False, True, "", ""),
            ("failing sibling", False, False, "PASS: GALLERY_LINKED_ENTRY", "FAIL: GALLERY_LINKED_ENTRY"),
            ("unknown prerequisite", False, False, self.guards.GALLERY_LINK_MARKER, "NOT RUN: unknown"),
        ):
            with self.subTest(name=name):
                def alter(lines, code, active):
                    lines = [line.replace(old, new) for line in lines] if old else lines
                    if any(line.startswith("FAIL:") for line in lines):
                        lines[-1] = "RESULT=FAIL"
                        code = 1
                    return lines, code
                (code, text, _), _ = self.gallery_score(available, alter, prepared)
                self.assertEqual(code, 2, text)
                self.assertIn("BASELINE NOT GREEN for " + self.guards.GALLERY_FLAG, text)
                self.assertFalse(self.tree.builds)

    def test_GUARDS_GALLERY_PASSING_SIBLING_MUTANT_STILL_SURVIVES(self):
        def alter(lines, code, active):
            if active == "GALLERY_LINKED_ENTRY":
                lines = [line.replace("FAIL: GALLERY_LINKED_ENTRY", "PASS: GALLERY_LINKED_ENTRY") for line in lines]
                lines[-1] = "RESULT=NOT_RUN"
            return lines, code
        (code, text, rows), _ = self.gallery_score(False, alter)
        self.assertEqual(code, 1, text)
        self.assertEqual(rows["GALLERY_LINKED_ENTRY"], ["SURVIVED", []], text)

    def restore_lines(self, text):
        return [line for line in text.splitlines() if line.startswith("        switch restore of ")]

    def stop_lines(self, text):
        return [line for line in text.splitlines() if line.startswith("THE SWITCHED-AWAY TARGET WAS NOT RESTORED -- ")]

    def unproven_lines(self, text):
        return [line for line in text.splitlines() if line.startswith("THE OWNED TREE CANNOT BE PROVEN -- ")]

    @staticmethod
    def walk_refusing(locked):
        """os.walk, except that a folder named `locked` cannot be listed: onerror gets a PermissionError naming it and the walk
        goes on without it, which is what os.walk does with a folder that scandir refuses."""
        real = os.walk

        def walk(top, topdown=True, onerror=None, followlinks=False):
            for current, dirs, names in real(top, topdown, onerror, followlinks):
                if os.path.basename(current) == locked:
                    if onerror is not None:
                        onerror(PermissionError(13, "Access is denied", current))
                    dirs[:] = []
                    continue
                yield current, dirs, names
        return walk

    def two_targets(self):
        p, (a,) = self.tree.project("P.csproj", [("A.dll", ["a.cs"], "alpha guard")])
        q, (b,) = self.tree.project("Q.csproj", [("B.dll", ["b.cs"], "beta guard")])
        return p, a, q, b

    def test_GUARDS_CARRYOVER_SWITCH_RESTORES(self):
        # P4's shape: a case on one target, then a case on another. The second must carry no label of the first.
        p, a, q, b = self.two_targets()
        cases = [self.case("first target", p, self.tree.source("a.cs"), a, "alpha"),
                 self.case("second target", q, self.tree.source("b.cs"), b, "beta")]
        code, text, rows = self.score(cases)
        self.assertEqual(code, 0, text)
        self.assertEqual(rows["first target"], ["FIRED", ["FAIL: alpha guard"]], text)
        self.assertEqual(rows["second target"], ["FIRED", ["FAIL: beta guard"]], text)
        self.assertEqual(len(self.restore_lines(text)), 1, text)
        self.assertIn("switch restore of P.csproj after a mutant of A.dll", text)
        self.assertIn("switch restores: 1 rebuild(s)", text)
        self.assertEqual([Path(self.tree.source(name)).read_bytes() for name in ("a.cs", "b.cs")], [b"clean\n"] * 2)

    def watched_run(self, replace_on_call):
        """N-guards-concurrent-build-01: two cases on one target, with a fixture host exe and dll standing for the real ones.
        On the self-test call numbered replace_on_call (1 is the baseline), another build replaces the fixture host exe."""
        p, (a,) = self.tree.project("P.csproj", [("A.dll", ["a.cs"], "alpha guard")])
        host = self.scratch / "bin" / "Host.exe"
        host_dll = self.scratch / "bin" / "Host.dll"
        host.write_bytes(b"host exe as this run found it")
        host_dll.write_bytes(b"host dll as this run found it")
        real, calls = self.tree.watched_selftest, []

        def selftest(flag, marker):
            calls.append(flag)
            if len(calls) == replace_on_call:
                host.write_bytes(b"host exe from another build")
            return real(flag, marker)

        self.tree.watched_selftest = selftest
        cases = [self.case("first case", p, self.tree.source("a.cs"), a, "alpha"),
                 self.case("second case", p, self.tree.source("a.cs"), a, "alpha")]
        code, text, rows = self.score(cases, patches=((self.guards, "EXE", str(host)), (self.guards, "HOST_DLL", str(host_dll))))
        return code, text, rows, host

    def test_GUARDS_WATCH_HOST_REPLACED_DURING_A_CASE_STOPS(self):
        code, text, rows, host = self.watched_run(2)
        self.assertEqual(code, 2, text)
        self.assertEqual(rows["first case"][0], "NOT GRADED (an artefact changed under the run while its self-test ran)", text)
        self.assertNotIn("second case", rows, text)
        self.assertIn("CHANGED UNDER THIS RUN -- %s: " % host, text)
        self.assertIn("STOPPED: the cases graded above stand; the rest were not run.", text)
        self.assertEqual(Path(self.tree.source("a.cs")).read_bytes(), b"clean\n")

    def test_GUARDS_WATCH_UNCHANGED_HOST_GRADES_EVERY_CASE(self):
        # WITNESS: the same run with nothing replaced grades both cases, and the watch says what it hashed.
        code, text, rows, _ = self.watched_run(0)
        self.assertEqual(code, 0, text)
        self.assertEqual([rows["first case"][0], rows["second case"][0]], ["FIRED", "FIRED"], text)
        self.assertIn("artefact watch: 3 file(s) hashed at baseline", text)
        self.assertNotIn("CHANGED UNDER THIS RUN", text)

    def test_GUARDS_CARRYOVER_TEMPLATE_RESTORES(self):
        # A csproj-None case (TEMPLATE, MODULE-SELFTESTS) after a built target counts as a switch; a second one after it does
        # not, because the restore cleared the dirty state and a csproj-None case builds nothing.
        p, a, q, b = self.two_targets()
        cases = [self.case("built target", p, self.tree.source("a.cs"), a, "alpha"),
                 self.case("template case", None, self.tree.script("template.ps1", "delta guard"), None, "delta"),
                 self.case("second template case", None, self.tree.script("module.ps1", "omega guard"), None, "omega")]
        code, text, rows = self.score(cases)
        self.assertEqual(code, 0, text)
        self.assertEqual(rows["template case"], ["FIRED", ["FAIL: delta guard"]], text)
        self.assertEqual(rows["second template case"], ["FIRED", ["FAIL: omega guard"]], text)
        self.assertEqual(len(self.restore_lines(text)), 1, text)
        self.assertEqual(self.tree.builds, [p, p], text)

    def test_GUARDS_CARRYOVER_SECOND_ARTEFACT_RESTORED(self):
        # The Host's Contracts copy shape: a project owning two case artefacts, a case on the second, then a switch. Both are
        # hashed on the restore, the first named only by a catalogue entry outside the selection.
        p, (a1, a2) = self.tree.project("P.csproj", [("A1.dll", ["a1.cs"], "alpha guard"),
                                                     ("A2.dll", ["a2.cs"], "kappa guard")])
        q, (b,) = self.tree.project("Q.csproj", [("B.dll", ["b.cs"], "beta guard")])
        cases = [self.case("second artefact", p, self.tree.source("a2.cs"), a2, "kappa"),
                 self.case("other target", q, self.tree.source("b.cs"), b, "beta")]
        catalogue = cases + [self.case("unselected first artefact", p, self.tree.source("a1.cs"), a1, "alpha")]
        code, text, rows = self.score(cases, catalogue)
        self.assertEqual(code, 0, text)
        self.assertEqual(rows["other target"], ["FIRED", ["FAIL: beta guard"]], text)
        restores = self.restore_lines(text)
        self.assertEqual(len(restores), 1, text)
        self.assertIn("A1.dll ", restores[0])
        self.assertIn("A2.dll ", restores[0])
        self.assertTrue(restores[0].endswith(" match the baseline"), restores[0])

    def test_GUARDS_CARRYOVER_SHARED_SOURCE_RESTORED_BEFORE_WRITE(self):
        # AiBrain and Remembrance both compile CLI_RUNNER, and adjacent cases mutate it alike. A restore after the next case's
        # write would compile that case's mutant into the switched-away target.
        p, (a,) = self.tree.project("P.csproj", [("A.dll", ["shared.cs"], "alpha guard")])
        q, (b,) = self.tree.project("Q.csproj", [("B.dll", ["shared.cs"], "beta guard")])
        shared = self.tree.source("shared.cs")
        cases = [self.case("shared on P", p, shared, a, "alpha"), self.case("shared on Q", q, shared, b, "beta")]
        code, text, rows = self.score(cases)
        self.assertEqual(code, 0, text)
        self.assertEqual(rows["shared on P"], ["FIRED", ["FAIL: alpha guard"]], text)
        self.assertEqual(rows["shared on Q"], ["FIRED", ["FAIL: beta guard"]], text)
        self.assertEqual(self.stop_lines(text), [], text)

    def test_GUARDS_CARRYOVER_FAILED_BUILD_RESTORED(self):
        # A compile that fails after writing part of its output leaves the target dirty too.
        p, a, q, b = self.two_targets()
        self.tree.faults[(p, 1)] = "partial"
        cases = [self.case("does not compile", p, self.tree.source("a.cs"), a, "alpha"),
                 self.case("after the failed build", q, self.tree.source("b.cs"), b, "beta")]
        code, text, rows = self.score(cases)
        self.assertEqual(rows["does not compile"][0], "BROKEN (does not compile)", text)
        self.assertEqual(rows["after the failed build"], ["FIRED", ["FAIL: beta guard"]], text)
        self.assertEqual(len(self.restore_lines(text)), 1, text)
        self.assertEqual(code, 1, text)

    def test_GUARDS_CARRYOVER_SAME_TARGET_NO_EXTRA_BUILD(self):
        # Two cases of one target: the second case's own build recompiles what the first changed, so no restore is built.
        p, (a1, a2) = self.tree.project("P.csproj", [("A1.dll", ["a1.cs"], "alpha guard"),
                                                     ("A2.dll", ["a2.cs"], "kappa guard")])
        cases = [self.case("first of P", p, self.tree.source("a1.cs"), a1, "alpha"),
                 self.case("second of P", p, self.tree.source("a2.cs"), a2, "kappa")]
        code, text, rows = self.score(cases)
        self.assertEqual(code, 0, text)
        self.assertEqual(self.tree.builds, [p, p], text)
        self.assertEqual(rows["second of P"], ["FIRED", ["FAIL: kappa guard"]], text)
        self.assertEqual(self.restore_lines(text), [], text)
        self.assertIn("switch restores: 0 rebuild(s)", text)

    def test_GUARDS_CARRYOVER_RESTORE_FAILURE_STOPS(self):
        # Every named restore outcome is a whole-run stop: exit 2, its column-0 line, no later case (the next case's mutant is
        # never written), and build_all only twice (the baseline and the outer finally).
        scenarios = (("compile", "fail", "P.csproj: the rebuild did not compile"),
                     ("raise", "raise", "P.csproj: the rebuild raised TimeoutExpired: "),
                     ("missing", "omit", "A.dll: the artefact is missing after the rebuild"),
                     ("hash", "drift", "A.dll: it rebuilt to "),
                     ("head", "drift-head", " (HEAD moved from aaaaaaaaaaaa to bbbbbbbbbbbb)"),
                     ("baseline", "ghost", "G.dll: it has no baseline SHA-256"))
        for label, fault, expected in scenarios:
            with self.subTest(label):
                shutil.rmtree(self.scratch)
                self.scratch.mkdir()
                self.tree = FakeTree(self.scratch)
                (self.scratch / "run").mkdir()
                p, a, q, b = self.two_targets()
                catalogue = []
                if fault == "ghost":
                    p, (a, ghost) = self.tree.project("P.csproj", [("A.dll", ["a.cs"], "alpha guard"),
                                                                   ("G.dll", ["g.cs"], "gamma guard")])
                    self.tree.skip_on_baseline.add(ghost)
                    catalogue = [self.case("unselected ghost", p, self.tree.source("g.cs"), ghost, "gamma")]
                else:
                    self.tree.faults[(p, 2)] = {"omit": ("omit", a), "drift": ("drift", a),
                                                "drift-head": ("drift", a, "bbbbbbbbbbbb")}.get(fault, fault)
                cases = [self.case("dirty target", p, self.tree.source("a.cs"), a, "alpha"),
                         self.case("restore refused here", q, self.tree.source("b.cs"), b, "beta"),
                         self.case("later case", q, self.tree.source("b.cs"), b, "beta")]
                code, text, rows = self.score(cases, cases + catalogue)
                self.assertEqual(code, 2, text)
                stops = self.stop_lines(text)
                self.assertEqual(len(stops), 1, text)
                self.assertIn(expected, stops[0])
                if fault == "drift":
                    self.assertNotIn("HEAD moved", stops[0])
                self.assertEqual(sorted(rows), ["dirty target"], text)
                self.assertEqual(Path(self.tree.source("b.cs")).read_bytes(), b"clean\n")
                self.assertEqual(self.tree.build_all_calls, 2, text)
                self.assertIn("restoring and rebuilding the clean tree", text)

    def owned_tree_target(self):
        """An AgentBroker-shaped target: a named DLL and an owned tree no case names, all compiled from one source. The tree holds
        one file at its top and one a folder down (v4, X3's K2 and the lead's N7: the real worker tree has files in its licenses folder,
        so the walk's recursion must be an axis a test varies). Returns p, a, top, nested, q, b, cases, owned."""
        p, (a, top, nested) = self.tree.project("P.csproj", [
            ("A.dll", ["a.cs"], "alpha guard"),
            (os.path.join("worker", "w0.bin"), ["a.cs"], "top tree guard"),
            (os.path.join("worker", "sub", "w1.bin"), ["a.cs"], "nested tree guard")])
        q, (b,) = self.tree.project("Q.csproj", [("B.dll", ["b.cs"], "beta guard")])
        cases = [self.case("owned-tree target", p, self.tree.source("a.cs"), a, ("alpha", "top tree", "nested tree")),
                 self.case("next target", q, self.tree.source("b.cs"), b, "beta")]
        return p, a, top, nested, q, b, cases, {p: (str(self.scratch / "bin" / "worker"),)}

    def test_GUARDS_CARRYOVER_OWNED_TREE_RESTORED(self):
        # Design v3 (G-DESIGN-01): the restore proves the target's owned tree too. Here the rebuild leaves the NESTED tree file
        # holding the previous mutant; no case names it, so only the owned tree can stop the run before the next case loads it.
        p, a, top, nested, q, b, cases, owned = self.owned_tree_target()
        self.tree.faults[(p, 2)] = ("skip", nested)
        code, text, rows = self.score(cases, owned=owned)
        self.assertEqual(code, 2, text)
        stops = self.stop_lines(text)
        self.assertEqual(len(stops), 1, text)
        self.assertTrue(stops[0].startswith("THE SWITCHED-AWAY TARGET WAS NOT RESTORED -- %s: it rebuilt to " % nested), stops[0])
        self.assertNotIn("HEAD moved", stops[0])
        self.assertEqual(sorted(rows), ["owned-tree target"], text)

    def test_GUARDS_CARRYOVER_OWNED_TREE_ADDED_FILE_RECORDED(self):
        # A file the baseline tree did not have, here a folder down, is recorded in the restore line, not a stop: the next case
        # runs clean. Tree files are counted, never named.
        p, a, top, nested, q, b, cases, owned = self.owned_tree_target()
        extra = os.path.join(os.path.dirname(nested), "extra.bin")
        self.tree.faults[(p, 2)] = ("add", extra)
        code, text, rows = self.score(cases, owned=owned)
        self.assertEqual(code, 0, text)
        self.assertEqual(rows["owned-tree target"],
                         ["FIRED", ["FAIL: alpha guard", "FAIL: top tree guard", "FAIL: nested tree guard"]], text)
        self.assertEqual(rows["next target"], ["FIRED", ["FAIL: beta guard"]], text)
        restores = self.restore_lines(text)
        self.assertEqual(len(restores), 1, text)
        self.assertIn("A.dll ", restores[0])
        self.assertIn("owned tree: 2 file(s) match the baseline", restores[0])
        self.assertIn("1 file(s) not in the baseline tree, recorded, not a stop: extra.bin", restores[0])
        self.assertNotIn("w0.bin", restores[0])
        self.assertNotIn("w1.bin", restores[0])

    def test_GUARDS_CARRYOVER_OWNED_TREES_NAMES_WORKER(self):
        # v4 (DECISIONS 65 item 1; the lead's F2, X3's K1): every other test patches OWNED_TREES, so this one reads the real
        # value. The published AgentBroker worker tree is the one owned tree, at its BIN path.
        guards = self.guards
        self.assertEqual(guards.OWNED_TREES,
                         {guards.AGENTBROKER_CSPROJ: (os.path.join(guards.BIN, "modules", "agentbroker", "worker"),)})
        self.assertEqual(os.path.dirname(guards.OWNED_TREES[guards.AGENTBROKER_CSPROJ][0]),
                         os.path.dirname(guards.AGENTBROKER_DLL))

    def test_GUARDS_CARRYOVER_OWNED_TREE_BASELINE_COUNTED(self):
        # v4: one column-0 line per declared tree at the baseline, with its count, so a tree that shrank is visible on every run.
        p, a, top, nested, q, b, cases, owned = self.owned_tree_target()
        code, text, rows = self.score(cases, owned=owned)
        self.assertEqual([line for line in text.splitlines() if line.startswith("owned tree of ")],
                         ["owned tree of P.csproj: 2 file(s) hashed at baseline under %s" % owned[p][0]], text)

    def test_GUARDS_CARRYOVER_OWNED_TREE_EMPTY_AT_BASELINE_STOPS(self):
        # v4: a declared tree with no file at the baseline stops the run before any case (exit 2, its column-0 line, nothing
        # mutated, so no clean rebuild): no switch restore could prove a tree the baseline does not hold.
        p, a, q, b = self.two_targets()
        empty = self.scratch / "bin" / "empty"
        empty.mkdir()
        cases = [self.case("first target", p, self.tree.source("a.cs"), a, "alpha"),
                 self.case("second target", q, self.tree.source("b.cs"), b, "beta")]
        code, text, rows = self.score(cases, owned={p: (str(empty),)})
        self.assertEqual(code, 2, text)
        self.assertEqual(self.unproven_lines(text), ["THE OWNED TREE CANNOT BE PROVEN -- %s: no file under it at baseline, so no "
                                                     "switch restore could prove it" % empty], text)
        self.assertEqual(rows, {}, text)
        self.assertEqual(self.tree.build_all_calls, 1, text)
        self.assertEqual([Path(self.tree.source(name)).read_bytes() for name in ("a.cs", "b.cs")], [b"clean\n"] * 2)

    def test_GUARDS_CARRYOVER_OWNED_TREE_UNLISTABLE_AT_BASELINE_STOPS(self):
        # v4 (X3's V3-X3-01): a root that is missing, or a folder under it the walk cannot list, stops the run before any case,
        # naming the path; a tree read in part must never pass for a smaller tree.
        for label in ("missing root", "locked folder"):
            with self.subTest(label):
                shutil.rmtree(self.scratch)
                self.scratch.mkdir()
                self.tree = FakeTree(self.scratch)
                (self.scratch / "run").mkdir()
                p, a, top, nested, q, b, cases, owned = self.owned_tree_target()
                patches = ()
                if label == "missing root":
                    path = str(self.scratch / "bin" / "absent")
                    owned = {p: (path,)}
                    reason = ": it could not be listed at baseline (FileNotFoundError: "
                else:
                    locked_file = str(self.scratch / "bin" / "worker" / "locked" / "w2.bin")
                    self.tree.projects[p].append((locked_file, [self.tree.source("a.cs")]))
                    self.tree.labels[locked_file] = "locked tree guard"
                    path = os.path.dirname(locked_file)
                    patches = ((os, "walk", self.walk_refusing("locked")),)
                    reason = ": it could not be listed at baseline (PermissionError: Access is denied)"
                code, text, rows = self.score(cases, owned=owned, patches=patches)
                self.assertEqual(code, 2, text)
                lines = self.unproven_lines(text)
                if label == "missing root":
                    # N8 (lane G round 2, the record route): a missing root is both unlistable and empty, so exactly two
                    # lines, the listing line first; its strerror is the OS's, so that line is matched by its prefix.
                    self.assertEqual(len(lines), 2, text)
                    self.assertTrue(lines[0].startswith("THE OWNED TREE CANNOT BE PROVEN -- " + path + reason), text)
                    self.assertEqual(lines[1], "THE OWNED TREE CANNOT BE PROVEN -- %s: no file under it at baseline, so no "
                                               "switch restore could prove it" % path, text)
                else:
                    self.assertEqual(lines, ["THE OWNED TREE CANNOT BE PROVEN -- " + path + reason], text)
                self.assertEqual(rows, {}, text)
                self.assertEqual(self.tree.build_all_calls, 1, text)

    def test_GUARDS_CARRYOVER_OWNED_TREE_UNLISTABLE_AT_RESTORE_STOPS(self):
        # v4: at the switch restore, a folder under the tree that the walk cannot list is a whole-run stop naming it.
        p, a, top, nested, q, b, cases, owned = self.owned_tree_target()
        locked = os.path.join(owned[p][0], "locked")
        self.tree.faults[(p, 2)] = ("add", os.path.join(locked, "x.bin"))
        code, text, rows = self.score(cases, owned=owned, patches=((os, "walk", self.walk_refusing("locked")),))
        self.assertEqual(code, 2, text)
        self.assertEqual(self.stop_lines(text), ["THE SWITCHED-AWAY TARGET WAS NOT RESTORED -- %s: the owned tree could not be "
                                                 "listed (PermissionError: Access is denied)" % locked], text)
        self.assertEqual(sorted(rows), ["owned-tree target"], text)

    def test_GUARDS_CARRYOVER_OWNED_TREE_UNREADABLE_FILE_STOPS(self):
        # v4 (the lead's N15): a tree file the restore cannot read is a whole-run stop naming it, not a traceback.
        p, a, top, nested, q, b, cases, owned = self.owned_tree_target()
        real = self.guards.artifact_sha256

        def sha(path):
            if path == nested and self.tree.builds.count(p) >= 2:
                raise PermissionError(13, "The process cannot access the file", path)
            return real(path)
        code, text, rows = self.score(cases, owned=owned, patches=((self.guards, "artifact_sha256", sha),))
        self.assertEqual(code, 2, text)
        self.assertEqual(self.stop_lines(text), ["THE SWITCHED-AWAY TARGET WAS NOT RESTORED -- %s: it could not be read "
                                                 "(PermissionError: The process cannot access the file)" % nested], text)
        self.assertEqual(sorted(rows), ["owned-tree target"], text)

    def test_GUARDS_CARRYOVER_OWNED_TREE_UNREADABLE_AT_BASELINE_STOPS(self):
        # Lane G round 2 (DECISIONS 81 (a), N1): a tree file the baseline cannot read is named by its own stop line before any
        # case, symmetric with UNREADABLE_FILE_STOPS at the restore, not a traceback out of score().
        p, a, top, nested, q, b, cases, owned = self.owned_tree_target()
        real = self.guards.artifact_sha256

        def sha(path):
            if path == nested and self.tree.builds.count(p) == 0:
                raise PermissionError(13, "The process cannot access the file", path)
            return real(path)
        code, text, rows = self.score(cases, owned=owned, patches=((self.guards, "artifact_sha256", sha),))
        self.assertEqual(code, 2, text)
        self.assertEqual(self.unproven_lines(text), ["THE OWNED TREE CANNOT BE PROVEN -- %s: it could not be read at baseline "
                                                     "(PermissionError: The process cannot access the file)" % nested], text)
        self.assertEqual(rows, {}, text)
        self.assertEqual(self.tree.build_all_calls, 1, text)
        self.assertEqual([Path(self.tree.source(name)).read_bytes() for name in ("a.cs", "b.cs")], [b"clean\n"] * 2)

    def test_GUARDS_CARRYOVER_OWNED_TREES_PLAN_ONLY(self):
        # v4 (the lead's N10): only the targets of the selected cases have their trees walked. U.csproj is in the catalogue and in
        # OWNED_TREES but no selected case builds it; its root does not exist, so walking it would also stop the run.
        p, a, top, nested, q, b, cases, owned = self.owned_tree_target()
        u = str(self.scratch / "U.csproj")
        owned[u] = (str(self.scratch / "bin" / "absent"),)
        catalogue = cases + [self.case("unselected U case", u, self.tree.source("u.cs"), str(self.scratch / "bin" / "U.dll"),
                                       "upsilon")]
        real, walked = self.guards.owned_tree_files, []

        def recording(csproj):
            walked.append(csproj)
            return real(csproj)
        code, text, rows = self.score(cases, catalogue, owned=owned,
                                      patches=((self.guards, "owned_tree_files", recording),))
        # Both selected targets are asked (Q declares no tree, so nothing is walked for it); U never is.
        self.assertEqual(sorted(set(walked)), sorted([p, q]), text)
        self.assertNotIn(u, walked)
        self.assertNotIn("U.csproj", text)

    def test_GUARDS_CARRYOVER_RESTORE_SIGNATURE(self):
        # The frozen tools-v2 wrapper (repro_exact.py) calls restore_switched_target with exactly these four arguments.
        self.assertEqual(list(inspect.signature(self.guards.restore_switched_target).parameters),
                         ["csproj", "baseline", "head", "after"])

    def test_GUARDS_CARRYOVER_REBUILD_PROOF_UNCHANGED(self):
        # After a switch restore, a mutant that compiles to the baseline bytes is still BROKEN: the proof reads the case's own
        # baseline hash, which no restore replaces.
        p, a, q, b = self.two_targets()
        cases = [self.case("dirty target", p, self.tree.source("a.cs"), a, "alpha"),
                 self.case("mutant never compiled", q, self.tree.source("unbuilt.cs"), b, "beta")]
        code, text, rows = self.score(cases)
        self.assertEqual(rows["mutant never compiled"][0],
                         "BROKEN (B.dll rebuilt with the baseline SHA-256: the mutant did not reach it)", text)
        self.assertEqual(len(self.restore_lines(text)), 1, text)
        self.assertEqual(code, 1, text)

    def test_GUARDS_CARRYOVER_BUILD_PASSES_RELEASE_PUBLICATION_PROPERTIES(self):
        # The 2026-11-21 full tier: the shard PREBUILD is build.ps1 -Release, and a build() without its publication properties
        # recompiled ModuleKit to other bytes (two embedded obj sources), so a switch restore after any ModuleKit recompile read
        # as unrestored. build() must pass exactly the -p: entries of build.ps1's $releasePublicationArguments. The real
        # build.ps1 is read; run_text is replaced, so nothing is built.
        text = (TESTS.parent / "build.ps1").read_text(encoding="utf-8-sig")
        lists = [re.findall(r"'([^']*)'", body)
                 for body in re.findall(r"^\s*\$releasePublicationArguments\s*=\s*@\(([^)]*)\)", text, re.MULTILINE)]
        filled = [entries for entries in lists if entries]
        self.assertEqual(len(filled), 1, "build.ps1 must assign one non-empty $releasePublicationArguments: %r" % (lists,))
        expected = [entry for entry in filled[0] if entry.startswith("-p:")]
        # WITNESS: the list read is the -Release one (its --no-incremental is there) and it names properties, so an empty
        # read cannot pass against an empty build().
        self.assertIn("--no-incremental", filled[0])
        self.assertTrue(expected, filled[0])
        calls = []

        def run_text(args, **kwargs):
            calls.append(list(args))
            return subprocess.CompletedProcess(args, 0, "", "")
        csproj = str(self.scratch / "P.csproj")
        with mock.patch.object(self.guards, "run_text", side_effect=run_text):
            built, _ = self.guards.build(csproj)
        self.assertTrue(built)
        self.assertEqual(len(calls), 1, calls)
        self.assertEqual(calls[0][:5], ["dotnet", "build", csproj, "-c", "Release"], calls)
        # Compiler process lifetime is orthogonal to the release publication settings.
        properties = [arg for arg in calls[0] if arg.startswith("-p:") and arg != "-p:UseSharedCompilation=false"]
        self.assertEqual(sorted(properties), sorted(expected), calls)


class HygieneAnchorCheck(ScratchCase):
    @classmethod
    def setUpClass(cls):
        cls.hygiene = load("run_agentbroker_hygiene_mutations.py", "pattern_check_hygiene_under_test")

    # A group the real runner pins, so a fixture witness is judged on its anchors alone (round 2, T2-3 flags unpinned ones).
    PINNED = ("--instructions-only",)

    def witness(self, name, path, replacements, args=PINNED):
        return self.hygiene.Witness(name, str(path), "worker", args, tuple(replacements), "SYNTHETIC_CHECK")

    def check_witnesses(self, witnesses):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            code = self.hygiene.check_anchors(witnesses)
        return code, out.getvalue()

    def check(self, path, replacements):
        return self.check_witnesses([self.witness("synthetic-witness", path, replacements)])

    def test_HYGIENE_CHECK_UNPINNED_GROUP_FAILS(self):
        # Round 2, T2-3: a witness whose healthy group --apply would refuse as unpinned is not healthy.
        path = self.source("a.cs", b"a\n")
        code, out = self.check_witnesses([self.witness("synthetic-witness", path, [("a\n", "b\n", 1)], args=("--synthetic-only",))])
        self.assertEqual(code, 1, out)
        self.assertIn("UNPINNED synthetic-witness: worker:--synthetic-only", out)

    def test_HYGIENE_CHECK_SECOND_WITNESS_STALE_FAILS(self):
        # Round 2, T2-14: a healthy first witness must not stand for the rest.
        healthy = self.source("a.cs", b"a\n")
        stale = self.source("b.cs", b"b\n")
        code, out = self.check_witnesses([self.witness("healthy-first", healthy, [("a\n", "x\n", 1)]),
                                          self.witness("stale-second", stale, [("c\n", "x\n", 1)])])
        self.assertEqual(code, 1, out)
        self.assertIn("STALE stale-second", out)
        self.assertNotIn("healthy-first", out)

    def test_HYGIENE_CHECK_COUNT_MISMATCH_FAILS(self):
        over, out_over = self.check(self.source("a.cs", b"a\na\n"), [("a\n", "b\n", 1)])
        under, out_under = self.check(self.source("b.cs", b"a\n"), [("a\n", "b\n", 2)])
        self.assertEqual((over, under), (1, 1), out_over + out_under)
        self.assertIn("STALE synthetic-witness: ANCHOR_COUNT: expected 1, found 2", out_over)
        self.assertIn("STALE synthetic-witness: ANCHOR_COUNT: expected 2, found 1", out_under)

    def test_HYGIENE_CHECK_SEQUENTIAL_SECOND_ANCHOR(self):
        # The second anchor exists only after the first replacement: counted in order it passes...
        made, out_made = self.check(self.source("a.cs", b"alpha beta\n"), [("alpha", "gamma", 1), ("gamma beta", "delta", 1)])
        # ...and here the first replacement doubles the second anchor, which the original bytes hold once.
        doubled, out_doubled = self.check(self.source("b.cs", b"alpha beta\n"), [("alpha", "beta", 1), ("beta", "x", 1)])
        self.assertEqual(made, 0, out_made)
        self.assertEqual(doubled, 1, out_doubled)
        self.assertIn("expected 1, found 2", out_doubled)

    def test_HYGIENE_CHECK_CRLF(self):
        # WITNESS: an LF anchor over a CRLF file is the case replace_exact normalises.
        code, out = self.check(self.source("a.cs", b"one\r\ntwo\r\n"), [("one\ntwo\n", "x\n", 1)])
        self.assertEqual(code, 0, out)
        self.assertIn("1 witnesses, 0 stale", out)

    def test_HYGIENE_CHECK_MISSING_SOURCE_FAILS(self):
        code, out = self.check(self.scratch / "absent.cs", [("a\n", "b\n", 1)])
        self.assertEqual(code, 1)
        self.assertIn("NO_SOURCE synthetic-witness", out)

    def test_HYGIENE_CHECK_APPLY_REFUSED(self):
        proc = subprocess.run([sys.executable, "-B", "-X", "utf8", str(TESTS / "run_agentbroker_hygiene_mutations.py"),
                               "--check", "--apply"], capture_output=True, text=True, timeout=300)
        self.assertNotEqual(proc.returncode, 0, proc.stdout + proc.stderr)
        self.assertIn("--check reads only", proc.stderr)

    # ---- lane 1108-t ---- N-bd-int-w3-16: --check reads every witness, so a selection or an ignored argument is refused
    # before a single anchor is counted (no "witnesses, 0 stale" summary the offline row would accept).
    def check_refusal(self, *extra):
        proc = subprocess.run([sys.executable, "-B", "-X", "utf8", str(TESTS / "run_agentbroker_hygiene_mutations.py"),
                               "--check", *extra], capture_output=True, text=True, timeout=300)
        return proc.returncode, proc.stdout, proc.stderr

    def test_HYGIENE_CHECK_CASE_REFUSED(self):
        code, out, err = self.check_refusal("--case", self.hygiene.WITNESSES[0].name)
        self.assertNotEqual(code, 0, out + err)
        self.assertIn("--check reads every witness", err)
        self.assertNotIn("stale", out)

    def test_HYGIENE_CHECK_OUTPUT_REFUSED(self):
        code, out, err = self.check_refusal("--output", str(self.scratch / "never-written"))
        self.assertNotEqual(code, 0, out + err)
        self.assertIn("--check reads every witness", err)
        self.assertNotIn("stale", out)
        self.assertFalse((self.scratch / "never-written").exists())

    def test_HYGIENE_CHECK_HEALTHY_GROUP_REFUSED(self):
        code, out, err = self.check_refusal("--healthy-group", "worker:--instructions-only")
        self.assertNotEqual(code, 0, out + err)
        self.assertIn("--check reads every witness", err)
        self.assertNotIn("stale", out)

    def test_HYGIENE_CHECK_WHOLE_INVENTORY_WITNESS(self):
        # WITNESS for the three refusals: --check alone still runs and prints its summary for every witness.
        code, out, err = self.check_refusal()
        self.assertEqual(code, 0, out + err)
        self.assertIn("%d witnesses, 0 stale" % len(self.hygiene.WITNESSES), out)


class PinAnchorCheck(ScratchCase):
    """---- lane 1108-t ---- N-bd-int-w3-15 (S-012): run_agentbroker_pin_diagnostic_mutations.py --check counts every
    witness's anchors as --apply meets them (mutated_source, in order, against each expected count) and builds, writes
    and starts nothing. Synthetic sources under a scratch ROOT; the real inventory only through the WITNESS below."""

    RELATIVE = "tools/AgentBroker.Worker/Synthetic.cs"

    @classmethod
    def setUpClass(cls):
        cls.pin = load("run_agentbroker_pin_diagnostic_mutations.py", "pattern_check_pin_under_test")

    def witness(self, name, replacements, counts=(), source="synthetic", family="worker"):
        return self.pin.Witness(name, source, family, ("--pin-diagnostics-only",), "SyntheticChecks.cs",
                                tuple(replacements), tuple(counts))

    def check_witnesses(self, data, witnesses):
        path = self.scratch / self.RELATIVE
        path.parent.mkdir(parents=True, exist_ok=True)
        if data is not None:
            path.write_bytes(data)
        out = io.StringIO()
        with mock.patch.object(self.pin, "ROOT", self.scratch), \
                mock.patch.object(self.pin, "SOURCES", {"synthetic": self.RELATIVE}), contextlib.redirect_stdout(out):
            code = self.pin.check_anchors(witnesses)
        return code, out.getvalue()

    def test_PIN_CHECK_HEALTHY_SUMMARY(self):
        code, out = self.check_witnesses(b"one\ntwo\n", [self.witness("healthy", [("one\n", "uno\n")])])
        self.assertEqual(code, 0, out)
        self.assertEqual(out.splitlines()[-1], "1 witnesses, 0 stale")

    def test_PIN_CHECK_STALE_ANCHOR_FAILS(self):
        # The mutant the item asks for: one anchor rewritten in its source, and only --check (not --apply) sees it.
        code, out = self.check_witnesses(b"one rewritten\n", [self.witness("broken-anchor", [("one\n", "uno\n")])])
        self.assertEqual(code, 1, out)
        self.assertIn("STALE broken-anchor: Mutation anchor did not match its exact expected occurrence count: expected 1, found 0", out)
        self.assertEqual(out.splitlines()[-1], "1 witnesses, 1 stale")

    def test_PIN_CHECK_COUNTS_ARE_THE_WITNESS_OWN(self):
        # replacement_counts is honoured: twice where two are declared, refused where one is.
        declared, out_declared = self.check_witnesses(b"a\na\n", [self.witness("two-declared", [("a\n", "b\n")], counts=(2,))])
        default, out_default = self.check_witnesses(b"a\na\n", [self.witness("one-by-default", [("a\n", "b\n")])])
        self.assertEqual((declared, default), (0, 1), out_declared + out_default)
        self.assertIn("expected 1, found 2", out_default)

    def test_PIN_CHECK_SECOND_ANCHOR_COUNTED_IN_ORDER(self):
        made, out_made = self.check_witnesses(b"alpha beta\n", [self.witness("made", [("alpha", "gamma"), ("gamma beta", "delta")])])
        doubled, out_doubled = self.check_witnesses(b"alpha beta\n", [self.witness("doubled", [("alpha", "beta"), ("beta", "x")])])
        self.assertEqual((made, doubled), (0, 1), out_made + out_doubled)
        self.assertIn("STALE doubled", out_doubled)

    def test_PIN_CHECK_SECOND_WITNESS_STALE_FAILS(self):
        code, out = self.check_witnesses(b"one\n", [self.witness("healthy-first", [("one\n", "x\n")]),
                                                    self.witness("stale-second", [("two\n", "x\n")])])
        self.assertEqual(code, 1, out)
        self.assertIn("STALE stale-second", out)
        self.assertNotIn("healthy-first", out)

    def test_PIN_CHECK_UNPAIRED_COUNTS_FAIL(self):
        code, out = self.check_witnesses(b"a\nb\n", [self.witness("unpaired", [("a\n", "x\n"), ("b\n", "y\n")], counts=(1,))])
        self.assertEqual(code, 1, out)
        self.assertIn("STALE unpaired: 2 replacements but 1 counts", out)

    def test_PIN_CHECK_MISSING_SOURCE_AND_FAMILY_FAIL(self):
        missing, out_missing = self.check_witnesses(None, [self.witness("missing", [("a\n", "b\n")])])
        unknown, out_unknown = self.check_witnesses(b"a\n", [self.witness("unknown-key", [("a\n", "b\n")], source="absent")])
        family, out_family = self.check_witnesses(b"a\n", [self.witness("odd-family", [("a\n", "b\n")], family="nowhere")])
        self.assertEqual((missing, unknown, family), (1, 1, 1), out_missing + out_unknown + out_family)
        self.assertIn("NO_SOURCE missing", out_missing)
        self.assertIn("NO_SOURCE unknown-key", out_unknown)
        self.assertIn("UNKNOWN_FAMILY odd-family: nowhere", out_family)

    def run_cli(self, *extra):
        proc = subprocess.run([sys.executable, "-B", "-X", "utf8", str(TESTS / "run_agentbroker_pin_diagnostic_mutations.py"),
                               "--check", *extra], capture_output=True, text=True, timeout=300)
        return proc.returncode, proc.stdout, proc.stderr

    def test_PIN_CHECK_REFUSES_APPLY_CASE_AND_OUTPUT(self):
        for extra in (("--apply",), ("--case", self.pin.WITNESSES[0].name), ("--output", str(self.scratch / "never"))):
            with self.subTest(extra=extra[0]):
                code, out, err = self.run_cli(*extra)
                self.assertNotEqual(code, 0, out + err)
                self.assertIn("--check reads every witness", err)
                self.assertNotIn("stale", out)
        self.assertFalse((self.scratch / "never").exists())

    def test_PIN_CHECK_WHOLE_INVENTORY_WITNESS(self):
        # WITNESS: the real inventory, read only; the same line tests/Invoke-OfflineScriptChecks.ps1 requires.
        code, out, err = self.run_cli()
        self.assertEqual(code, 0, out + err)
        self.assertEqual(out.splitlines()[-1], "%d witnesses, 0 stale" % len(self.pin.WITNESSES))


if __name__ == "__main__":
    unittest.main()
