"""What a mutation harness leaves behind when a run is killed, how long a pseudo-flag may run, how a firing is read, and
that it can print what it read.

python -X utf8 -m unittest test_mutation_harness_lifecycle   (from tests/; run_mutation_capture_checks.py runs it too)

N-audit-1106-345 / N-audit-1106-350: a hard kill mid-case left the mutant in the tree with its original bytes only in
the dead process's memory; the restore record (mutation_journal.py) is on disk before the mutant, and the next run puts
it back. N-audit-1106-348: the pseudo-flags kept a flat timeout and were never timed. N-audit-1106-349: a timed-out
runner script was killed and the host it started kept running. N-bd-w4-agentflow-1-03: every AgentFlow firing read
"(+1 other failures)", the host's restatement of the module's verdict. N-bd-w7-aibrain-1-03: a FAIL detail quoting a
check mark ended a run whose stdout was redirected in cp1252.

These checks use private scratch folders and harmless child processes. They do not build or launch the product.
"""

import ast
import contextlib
import hashlib
import importlib.util
import io
import json
import multiprocessing
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tempfile
import time
import types
import unittest
import uuid
from unittest.mock import Mock, patch

import mutation_caseplan
import mutation_journal
from mutation_journal import JournalError, RestoreJournal


TESTS = Path(__file__).resolve().parent


def load(name, tests=TESTS):
    spec = importlib.util.spec_from_file_location("lifecycle_" + name.replace("-", "_"), tests / (name + ".py"))
    module = importlib.util.module_from_spec(spec)
    sys.modules[spec.name] = module
    spec.loader.exec_module(module)
    return module


def launch_name_resolver(tree, modules):
    aliases = {}
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            for name in node.names:
                if name.name in modules:
                    aliases[name.asname or name.name] = name.name
        elif isinstance(node, ast.ImportFrom) and node.module in modules:
            for name in node.names:
                if name.name == "*":
                    raise AssertionError(f"{node.module}:{node.lineno}: launch primitives must have explicit imports")
                aliases[name.asname or name.name] = node.module + "." + name.name

    def qualified(node):
        if isinstance(node, ast.Name):
            return aliases.get(node.id, node.id)
        if isinstance(node, ast.Attribute):
            return qualified(node.value) + "." + node.attr
        return ""

    return qualified


def raw_launch_primitive(name):
    return (name in {"subprocess.run", "subprocess.Popen", "subprocess.call", "subprocess.check_call",
                     "subprocess.check_output", "subprocess.getoutput", "subprocess.getstatusoutput",
                     "mutation_process.run_text", "mutation_process.run_bytes", "mutation_caseplan.run_text",
                     "os.system", "os.popen", "os.startfile"}
            or name.startswith(("os.spawn", "os.exec", "os.posix_spawn")))


# A harmless command with the host's marker contract. The owner of hold controls its exit.
CATALOGUE_PROBE = r"""
from pathlib import Path
import sys
import time

root = Path(sys.argv[1])
(root / "launched").write_text(sys.argv[2], encoding="utf-8")
deadline = time.monotonic() + 30
while (root / "hold").exists():
    if time.monotonic() >= deadline:
        raise RuntimeError("The test did not release the holder.")
    time.sleep(0.02)
(root / "marker.txt").write_text("RESULT=PASS\n", encoding="utf-8")
"""


def _catalogue_probe(harness, flag, folder, suffix, lock_timeout):
    """Run the real catalogue launcher and subprocess capture against a harmless command."""
    acquire = harness.session_mutex
    run = harness.run_bytes
    env = dict(os.environ, TEMP=folder, TMP=folder, DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT="1")

    def private_mutex(name, timeout):
        return acquire(name + "." + suffix if name else None, lock_timeout)

    def launch(argv, **kwargs):
        return run([sys.executable, "-I", "-c", CATALOGUE_PROBE, folder, argv[1]], **kwargs)

    with tempfile.TemporaryDirectory(prefix="guard-probe-data-") as data, \
         patch.object(harness, "RUN_DATA", data), \
         patch.object(harness, "session_mutex", side_effect=private_mutex), \
         patch.object(harness, "DOCUMENTS_REMEMBRANCE", None), \
         patch.object(harness, "RUN_TEMP", folder), \
         patch.object(harness, "CHILD_ENV", env), \
         patch.object(harness, "BASELINE_SECONDS", {}), \
         patch.object(harness, "run_bytes", side_effect=launch):
        return harness.watched_selftest(flag, "marker.txt")


def _hold_catalogue_probe(folder, suffix, tests, released, finish):
    # The spawned process imports the catalogue and its resource helper from a second checkout.
    sys.path.insert(0, str(tests))
    harness = load("mutate-selftest-guards", tests)
    helper = sys.modules[harness.session_mutex.__module__]
    if Path(harness.REPO) != tests.parent or Path(helper.__file__).resolve().parent != tests:
        raise RuntimeError("The holder did not load the second checkout.")
    result = _catalogue_probe(harness, "--aibrain-selftest", folder, suffix, 15)
    if result != ("RESULT=PASS\n", 0, None):
        raise RuntimeError("The holder failed: %r" % (result,))
    released.set()
    if not finish.wait(30):
        raise RuntimeError("The parent did not finish the release check.")


@contextlib.contextmanager
def _keep_mutex_object(name, security_attributes=None):
    """Keep the same kernel object alive while other threads release handles or exit."""
    import ctypes
    from ctypes import wintypes

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateMutexW.argtypes = (wintypes.LPVOID, wintypes.BOOL, wintypes.LPCWSTR)
    kernel.CreateMutexW.restype = wintypes.HANDLE
    kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    kernel.CloseHandle.restype = wintypes.BOOL
    handle = kernel.CreateMutexW(security_attributes, False, name)
    if not handle:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        yield
    finally:
        if not kernel.CloseHandle(handle):
            raise ctypes.WinError(ctypes.get_last_error())


def _exit_owning_mutex(name):
    from mutation_desktop_lock import session_mutex

    with session_mutex(name, 0) as acquired:
        os._exit(0 if acquired else 1)


class SimulatedKill(BaseException):
    """Stands for the process dying: raised where the original bytes would have been written back."""


class RestoreRecordTests(unittest.TestCase):
    def test_a_record_puts_back_the_mutant_a_dead_run_left(self):
        with tempfile.TemporaryDirectory() as folder:
            target = Path(folder, "Source.cs")
            target.write_bytes(b"original\r\n")
            journal = RestoreJournal(os.path.join(folder, "h.restore-journal.json"))
            journal.record(str(target), b"original\r\n", b"mutant\r\n", "synthetic case")
            target.write_bytes(b"mutant\r\n")
            # The run dies here: no clear(). A fresh object stands for the next run.
            lines, repaired = RestoreJournal(journal.path).repair()
            self.assertEqual(target.read_bytes(), b"original\r\n", "restore record: the mutant is replaced by the original bytes")
            self.assertEqual(repaired, str(target))
            self.assertIn("REPAIRED: " + str(target), lines[0])
            self.assertFalse(os.path.exists(journal.path), "restore record: removed once the file is repaired")
            # WITNESS: with no record there is nothing to do.
            self.assertEqual(RestoreJournal(journal.path).repair(), ([], None))

    def test_a_file_matching_neither_is_refused_and_the_record_kept(self):
        with tempfile.TemporaryDirectory() as folder:
            target = Path(folder, "Source.cs")
            journal = RestoreJournal(os.path.join(folder, "h.restore-journal.json"))
            journal.record(str(target), b"original", b"mutant", "synthetic case")
            target.write_bytes(b"edited by hand since")
            with self.assertRaises(JournalError) as refused:
                RestoreJournal(journal.path).repair()
            self.assertIn("matches neither", str(refused.exception))
            self.assertEqual(target.read_bytes(), b"edited by hand since", "restore record: a third state is never overwritten")
            self.assertTrue(os.path.exists(journal.path))
            # WITNESS: a file already holding its original only loses the record.
            target.write_bytes(b"original")
            lines, repaired = RestoreJournal(journal.path).repair()
            self.assertIsNone(repaired)
            self.assertIn("already holds its original bytes", lines[0])
            self.assertFalse(os.path.exists(journal.path))

    def test_a_record_another_run_wrote_is_neither_overwritten_nor_cleared(self):
        with tempfile.TemporaryDirectory() as folder:
            path = os.path.join(folder, "h.restore-journal.json")
            RestoreJournal(path).record(os.path.join(folder, "a.cs"), b"a", b"A", "the other run's case")
            second = RestoreJournal(path)
            with self.assertRaises(JournalError):
                second.record(os.path.join(folder, "b.cs"), b"b", b"B", "this run's case")
            second.clear()
            self.assertTrue(os.path.exists(path), "restore record: clear() removes only a record this run wrote")

    def test_a_repaired_file_this_process_imported_is_named(self):
        self.assertTrue(mutation_journal.repaired_loaded_module(mutation_journal.__file__, sys.modules))
        self.assertFalse(mutation_journal.repaired_loaded_module(os.path.join(str(TESTS), "not-imported.py"), sys.modules))
        self.assertFalse(mutation_journal.repaired_loaded_module(None, sys.modules))


class SiblingChildEnvironmentTests(unittest.TestCase):
    def exercise_children(self, harness, diagnostics):
        if diagnostics:
            self.assertTrue(harness.run_gate()[0])
            self.assertTrue(harness.run_wpf(False)[0])
            return ["powershell.exe", "dotnet", harness.EXE]
        self.assertTrue(harness.build()[0])
        self.assertEqual(harness.run_selftest()[1], 0)
        return ["dotnet", harness.EXE]

    def check_launches(self, name):
        harness = load(name)
        diagnostics = name == "mutate-diagnostics"
        with tempfile.TemporaryDirectory(prefix="mutation-child-") as folder:
            root = Path(folder).resolve()
            markers = root / "markers"
            markers.mkdir()
            caller = root / "caller"
            caller.mkdir()
            marker = markers / ("dp-wpf-options-selftest.txt" if diagnostics else "dp-module-agentflow-selftest.txt")
            for inherited in ({}, {"DESKTOP_AI_COMPANION_DATA_ROOT": str(caller)}):
                base = {"TEMP": str(root), "TMP": str(root), **inherited}
                seen = []

                def capture(command, *, env, **options):
                    self.assertIn("DESKTOP_AI_COMPANION_DATA_ROOT", env)
                    data = Path(env["DESKTOP_AI_COMPANION_DATA_ROOT"]).resolve()
                    self.assertEqual(data.parent, root)
                    self.assertNotIn(data, [caller, markers])
                    self.assertTrue(data.is_dir() and not any(data.iterdir()))
                    self.assertEqual((env["TEMP"], env["TMP"]), (str(markers), str(markers)))
                    (data / "witness").touch()
                    seen.append((command[0], data))
                    if command[0] == harness.EXE:
                        marker.write_text("RESULT=PASS\n", encoding="utf8")
                    return subprocess.CompletedProcess(command, 0, "", "")

                with patch.dict(os.environ, base, clear=True), patch.object(harness, "RUN_TEMP", str(markers)), \
                        patch.object(harness, "CHILD_ENV", dict(base)), \
                        patch.object(harness, "WPF_RESULT" if diagnostics else "MARKER", str(marker)), \
                        patch.object(harness.mutation_process, "run_text", side_effect=capture), \
                        patch.object(harness.mutation_process, "run_bytes", side_effect=capture), \
                        patch.object(subprocess, "Popen", side_effect=AssertionError("real child forbidden")):
                    expected = self.exercise_children(harness, diagnostics)
                    self.assertEqual(harness.CHILD_ENV, base)
                self.assertEqual([program for program, _ in seen], expected)
                self.assertEqual(len({data for _, data in seen}), len(expected))
                self.assertTrue(all(not data.exists() for _, data in seen))
                self.assertEqual(list(caller.iterdir()), [])

    def test_diagnostics_children_use_private_application_data(self):
        self.check_launches("mutate-diagnostics")

    def test_agentflow_children_use_private_application_data(self):
        self.check_launches("mutate-agentflow")

    def check_run_pin(self, name, pin):
        harness = load(name)
        diagnostics = name == "mutate-diagnostics"
        with tempfile.TemporaryDirectory(prefix="run-pins-") as folder:
            outer = Path(folder).resolve()
            inherited = outer / "caller-data"
            inherited.mkdir()
            base = {"TEMP": str(outer), "TMP": str(outer), "DESKTOP_AI_COMPANION_DATA_ROOT": str(inherited),
                    "DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT": "0"}
            seen = []

            def check_env(env):
                self.assertEqual([key for key in env if key.upper() == pin], [pin], pin)
                if pin == "DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT":
                    self.assertEqual(env.get(pin), "1", pin)
                    return
                self.assertTrue(env.get(pin) and os.path.isabs(env[pin]), pin)
                data = Path(env[pin]).resolve()
                marker_temp = Path(harness.RUN_TEMP).resolve()
                run_root = marker_temp.parent
                self.assertEqual(run_root.parent, outer, pin)
                for key in ("TEMP", "TMP"):
                    self.assertEqual([actual for actual in env if actual.upper() == key], [key], key)
                self.assertEqual((env["TEMP"], env["TMP"]), (str(marker_temp), str(marker_temp)), pin)
                self.assertIn(run_root, data.parents, pin)
                self.assertFalse(data.is_relative_to(marker_temp) or marker_temp.is_relative_to(data), pin)

            def capture(command, *, env, **options):
                check_env(env)
                seen.append((command, env.get("SYNTHETIC_OPTION")))
                if command[0] == harness.EXE:
                    marker = harness.WPF_RESULT if diagnostics else harness.MARKER
                    Path(marker).write_text("RESULT=PASS\n", encoding="utf-8")
                return subprocess.CompletedProcess(command, 0, "", "")

            def metadata(command, **options):
                self.assertIsNone(harness.RUN_TEMP)
                self.assertEqual(list(outer.iterdir()), [inherited])
                self.assertEqual(command, ["git", "-C", harness.REPO, "rev-parse", "--verify", "HEAD"])
                return subprocess.CompletedProcess(command, 0, "a" * 40, "")

            def score(_):
                self.exercise_children(harness, diagnostics)
                # Grade both launch paths regardless of the child program, including an explicit
                # conflicting caller environment that supplies a legitimate unrelated override.
                for launch in (harness.run_text, harness.run_bytes):
                    command = ["synthetic", launch.__name__]
                    before = len(seen)
                    launch(command)
                    launch(command, env=None)
                    conflicting = dict(base, tEmP="caller-temp", tMp="caller-tmp", SYNTHETIC_OPTION="keep")
                    conflicting[pin.lower()] = "caller-alias"
                    launch(command, env=conflicting)
                    self.assertEqual(seen[before:], [(command, None), (command, None), (command, "keep")])
                return 0

            with contextlib.ExitStack() as stack:
                # Model a caller's conflicting defaults without changing the OS process environment.
                stack.enter_context(patch.object(os, "environ", base))
                stack.enter_context(patch.object(sys, "argv", [name]))
                stack.enter_context(patch.object(subprocess, "Popen", side_effect=AssertionError("real child forbidden")))
                stack.enter_context(patch.object(harness, "journal_path", return_value=str(outer / "journal.json")))
                git = stack.enter_context(patch.object(mutation_caseplan, "run_text", side_effect=metadata))
                stack.enter_context(patch.object(harness, "EXE", str(outer / "synthetic-app.exe")))
                stack.enter_context(patch.object(harness.mutation_process, "run_text", side_effect=capture))
                stack.enter_context(patch.object(harness.mutation_process, "run_bytes", side_effect=capture))
                called = stack.enter_context(patch.object(harness, "score", side_effect=score))
                stack.enter_context(contextlib.redirect_stdout(io.StringIO()))
                self.assertEqual(harness.main(), 0)
                called.assert_called_once()
                self.assertEqual(git.call_count, 0 if diagnostics else 1)

    def test_diagnostics_pins_run_data_root(self):
        self.check_run_pin("mutate-diagnostics", "DESKTOP_AI_COMPANION_DATA_ROOT")

    def test_diagnostics_pins_no_real_input(self):
        self.check_run_pin("mutate-diagnostics", "DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT")

    def test_agentflow_pins_run_data_root(self):
        self.check_run_pin("mutate-agentflow", "DESKTOP_AI_COMPANION_DATA_ROOT")

    def test_agentflow_pins_no_real_input(self):
        self.check_run_pin("mutate-agentflow", "DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT")

    def test_sibling_harnesses_use_isolated_launch_helpers(self):
        # Check dormant functions as well as exercised routes. Subprocess aliases and references
        # passed as callbacks count, even if the target program is computed at runtime.
        for name in ("mutate-diagnostics.py", "mutate-agentflow.py"):
            tree = ast.parse((TESTS / name).read_text(encoding="utf-8-sig"), filename=name)
            qualified = launch_name_resolver(tree, {"subprocess", "mutation_process", "mutation_caseplan", "os", "asyncio", "asyncio.subprocess"})
            private = "mutation_process.run_with_private_data"
            allowed = set()
            for fn in tree.body:
                if isinstance(fn, ast.FunctionDef) and fn.name in ("run_text", "run_bytes"):
                    for statement in fn.body:
                        call = statement.value if isinstance(statement, ast.Return) else None
                        if (isinstance(call, ast.Call) and qualified(call.func) == private and call.args
                                and qualified(call.args[0]) == "mutation_process." + fn.name):
                            allowed.update((call.func, call.args[0]))

            for node in ast.walk(tree):
                if not isinstance(node, (ast.Name, ast.Attribute)) or node in allowed:
                    continue
                api = qualified(node)
                launch = raw_launch_primitive(api) or api == private or api.startswith(
                    ("asyncio.create_subprocess_", "asyncio.subprocess.create_subprocess_"))
                self.assertFalse(launch, f"{name}:{node.lineno}: route {api} through run_text or run_bytes")

    def test_failed_sibling_child_keeps_application_data_for_run_verdict(self):
        harness = load("mutate-agentflow")
        with tempfile.TemporaryDirectory() as folder:
            markers = Path(folder, "markers")
            markers.mkdir()
            control = markers / "dp-sweep-control"
            control.mkdir()
            old_time = time.time() - 2 * 3600
            os.utime(control, (old_time, old_time))
            for mode in ("nonzero", "timeout"):
                seen = []

                def fail(command, *, env, **options):
                    self.assertTrue("DESKTOP_AI_COMPANION_DATA_ROOT" in env,
                                    "failed child must receive DESKTOP_AI_COMPANION_DATA_ROOT")
                    data = Path(env["DESKTOP_AI_COMPANION_DATA_ROOT"])
                    self.assertEqual(data.parent, markers.parent)
                    self.assertFalse(data.is_relative_to(markers))
                    (data / "state.txt").write_text(mode, encoding="utf-8")
                    seen.append(data)
                    if mode == "timeout":
                        raise subprocess.TimeoutExpired(command, 1)
                    return subprocess.CompletedProcess(command, 7)

                with patch.object(harness, "RUN_TEMP", str(markers)), \
                        patch.object(harness.mutation_process, "run_bytes", side_effect=fail), \
                        contextlib.redirect_stderr(io.StringIO()) as messages:
                    if mode == "timeout":
                        with self.assertRaises(subprocess.TimeoutExpired):
                            harness.run_bytes(["synthetic"])
                    else:
                        self.assertEqual(harness.run_bytes(["synthetic"]).returncode, 7)
                self.assertEqual(len(seen), 1)
                retained = seen[0]
                state = retained / "state.txt"
                self.assertTrue(state.is_file(), "failed child state must remain at its original path")
                self.assertIn(str(retained), messages.getvalue())
                os.utime(retained, (old_time, old_time))

                def next_child(command, *, env, **options):
                    self.assertTrue("DESKTOP_AI_COMPANION_DATA_ROOT" in env,
                                    "next child must receive DESKTOP_AI_COMPANION_DATA_ROOT")
                    data = Path(env["DESKTOP_AI_COMPANION_DATA_ROOT"])
                    temp = Path(env["TEMP"])
                    self.assertEqual(temp, markers)
                    self.assertEqual(Path(env["TMP"]), markers)
                    self.assertEqual(data.parent, markers.parent)
                    self.assertNotEqual(data, retained)
                    self.assertFalse(data.is_relative_to(temp) or temp.is_relative_to(data))
                    self.assertEqual(list(data.iterdir()), [])
                    self.assertEqual(set(temp.iterdir()), {control}, "later marker TEMP contains earlier child data")
                    # Model SelfTestScratch.SweepOldRoots inside the next child's actual TEMP.
                    cutoff = time.time() - 3600
                    candidates = {p for p in temp.glob("dp-*") if p.is_dir() and p.stat().st_mtime <= cutoff}
                    self.assertEqual(candidates, {control})
                    seen.append(data)
                    return subprocess.CompletedProcess(command, 0)

                with patch.object(harness, "RUN_TEMP", str(markers)), \
                        patch.object(harness.mutation_process, "run_bytes", side_effect=next_child):
                    self.assertEqual(harness.run_bytes(["synthetic-next"]).returncode, 0)
                self.assertEqual(len(seen), 2)
                self.assertFalse(seen[1].exists(), "successful child data must be removed")
                self.assertEqual(state.read_text(encoding="utf-8"), mode)


class GuardHarnessLifecycleTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.harness = load("mutate-selftest-guards")

    def test_directory_change_reader_closes_handles_when_initial_notification_fails(self):
        harness = self.harness
        directory, event = 101, 102
        kernel = Mock()
        kernel.CreateFileW.return_value = directory
        kernel.CreateEventW.return_value = event
        kernel.ReadDirectoryChangesW.return_value = False
        native = Mock()
        native.c_void_p.return_value.value = -1
        native.create_string_buffer.side_effect = bytearray
        native.get_last_error.return_value = 5
        with patch.object(harness, "_kernel32", return_value=(native, None, kernel, types.SimpleNamespace)):
            with self.assertRaises(OSError) as failure:
                harness._DirectoryChanges("synthetic reader", False)

        self.assertEqual((failure.exception.errno, failure.exception.strerror), (5, "ReadDirectoryChangesW refused"))
        kernel.ReadDirectoryChangesW.assert_called_once()
        kernel.CancelIoEx.assert_not_called()
        self.assertCountEqual([args.args[0] for args in kernel.CloseHandle.call_args_list], [directory, event])

    def test_documents_watch_reports_hide_the_watched_path(self):
        harness = self.harness
        path = "C:/synthetic-watch-canary/Documents/SyntheticLeaf"
        # The resolver is independent of the watched path. It can be unavailable on a headless host.
        resolved = harness.documents_folder() or "C:/synthetic-resolved-canary/Documents"
        messages = io.StringIO()
        with contextlib.redirect_stdout(messages), contextlib.redirect_stderr(messages), \
                patch.object(harness, "documents_folder", return_value=resolved), \
                patch.object(harness, "DOCUMENTS_REMEMBRANCE", path), \
                patch.object(harness, "folder_footprint", return_value=(True, "synthetic listing")) as footprint, \
                patch.object(harness, "DocumentsWatch") as watch, \
                patch.object(harness, "selftest", return_value=("synthetic report", 0)):
            watch.return_value.finish.return_value = "synthetic change"
            notice = harness.documents_watch_notice()
            report, code, problem = harness.watched_selftest("--synthetic-selftest", "synthetic-marker")
            with patch.object(harness, "DOCUMENTS_REMEMBRANCE", None):
                missing = harness.documents_watch_notice()

        self.assertTrue(footprint.call_count == watch.call_count == 1
                        and footprint.call_args.args == watch.call_args.args == (path,))
        self.assertTrue((report, code) == ("synthetic report", 0))
        reports = "\n".join((notice, problem, missing, messages.getvalue())).replace("\\", "/").casefold()
        private = ("synthetic-watch-canary", resolved, os.environ.get("USERPROFILE"))
        # Boolean assertions keep private output and path fingerprints out of a failing test's traceback.
        self.assertTrue(all(value.replace("\\", "/").casefold() not in reports for value in private if value)
                        and re.search(r"[0-9a-f]{64}", reports) is None
                        and notice.startswith("DOCUMENTS WATCH: SyntheticLeaf is watched")
                        and "(SyntheticLeaf: synthetic change)" in problem, "PYTHON_DOCUMENTS_WATCH_PATH_PRIVACY")
        self.assertTrue("synthetic listing" in notice and missing.startswith("DOCUMENTS WATCH: NOT WATCHED:"))

    def test_guards_child_receives_its_private_data_root_before_launch(self):
        harness = self.harness
        key = "DESKTOP_AI_COMPANION_DATA_ROOT"
        seen = []
        with tempfile.TemporaryDirectory(prefix="guard-env-", dir=TESTS) as folder:
            scratch = Path(folder) / "run"
            scratch.mkdir()
            data = Path(folder) / "data"
            data.mkdir()
            parent_data = Path(folder) / "caller"
            parent_data.mkdir()
            marker = scratch / "synthetic-marker.txt"

            def capture(command, *, env, **options):
                self.assertTrue(env.get(key), "missing private child data root")
                private = Path(env[key])
                self.assertTrue(private.is_relative_to(folder) and private != parent_data)
                self.assertTrue(private.is_dir() and not list(private.iterdir()))
                self.assertEqual((env["TEMP"], env["TMP"]), (str(scratch), str(scratch)))
                self.assertEqual(env[harness.NO_REAL_INPUT_VARIABLE], "1")
                if command[0] == "powershell.exe":
                    self.assertIn("SyntheticWindowsPowerShellModules", env["PSModulePath"].split(os.pathsep))
                    self.assertNotIn("OtherModules", env["PSModulePath"].split(os.pathsep))
                (private / "synthetic-state").touch()
                if command[0] == harness.EXE:
                    marker.write_text("RESULT=PASS\n", encoding="utf-8")
                seen.append(private)
                return subprocess.CompletedProcess(command, 0, "", "")

            with patch.object(harness.mutation_process, "run_bytes", side_effect=capture), \
                    patch.object(harness.mutation_process, "run_text", side_effect=capture), \
                    patch.object(subprocess, "Popen", side_effect=AssertionError("unexpected real child")), \
                    patch.object(harness, "RUN_TEMP", str(scratch)), patch.object(harness, "RUN_DATA", str(data)), \
                    patch.object(harness, "BASELINE_SECONDS", {}):
                for inherited in ({}, {key: str(parent_data)}):
                    base = {"TEMP": str(scratch), "TMP": str(scratch), harness.NO_REAL_INPUT_VARIABLE: "1",
                            "PSModulePath": os.pathsep.join(("OtherModules", "SyntheticWindowsPowerShellModules")),
                            **inherited}
                    with patch.object(harness, "CHILD_ENV", base.copy()):
                        self.assertEqual(harness.selftest("--synthetic-guards-test", marker.name), ("RESULT=PASS\n", 0))
                        self.assertEqual(harness.template_selftest(5)[1], 0)
                        self.assertEqual(harness.build("synthetic.csproj"), (True, ""))
                        self.assertEqual(harness.CHILD_ENV, base)
            self.assertEqual(len(set(seen)), 6)
            self.assertEqual(list(parent_data.iterdir()), [])

    @contextlib.contextmanager
    def synthetic_main(self, folder, score):
        harness = self.harness
        plan = types.SimpleNamespace(summary=lambda: "synthetic", cases=())
        with tempfile.TemporaryDirectory(prefix="guard-caller-", dir=TESTS) as caller, \
                patch.dict(os.environ, {"DESKTOP_AI_COMPANION_DATA_ROOT": caller}), \
                patch.object(harness, "TEMP", folder), patch.object(harness, "RUN_TEMP", None), \
                patch.object(harness, "RUN_DATA", None, create=True), patch.object(harness, "CHILD_ENV", None), \
                patch.object(harness, "DOCUMENTS_REMEMBRANCE", None), patch.object(harness, "documents_folder", return_value=None), \
                patch.object(harness, "JOURNAL", None), patch.object(harness, "repair_stranded_mutant", return_value=None), \
                patch.object(harness, "plan_arguments", return_value=plan), patch.object(harness, "utf8_stdio"), \
                patch.object(harness, "score", side_effect=score), patch.object(harness.sys, "argv", ["guards"]), \
                patch.object(subprocess, "Popen", side_effect=AssertionError("unexpected real child")), \
                contextlib.redirect_stdout(io.StringIO()) as output:
            yield output

    def test_guards_build_completes_with_empty_run_temp(self):
        harness = self.harness
        shadow = None
        remove = shutil.rmtree

        def compiler(command, *, env, **options):
            nonlocal shadow
            keys = {"USESHAREDCOMPILATION", "MSBUILDDISABLENODEREUSE", "DOTNET_CLI_USE_MSBUILD_SERVER"}
            self.assertCountEqual((k.upper() for k in env if k.upper() in keys), keys)
            self.assertEqual(env["DOTNET_CLI_USE_MSBUILD_SERVER"], "0")
            self.assertEqual(env["MSBUILDDISABLENODEREUSE"], "1")
            if command[0] == "dotnet":
                # A project-level value overrides an environment default, but not a global -p property.
                shared = "-p:UseSharedCompilation=false" not in command
            else:
                self.assertEqual((command[0], command[-1]), ("powershell.exe", harness.TEMPLATE_PS1))
                shared = env.get("UseSharedCompilation", "true").lower() != "false"
            if shared:
                shadow = Path(env["TEMP"], "VBCSCompiler", "AnalyzerAssemblyLoader", "Analyzer.dll")
                shadow.parent.mkdir(parents=True, exist_ok=True)
                shadow.write_bytes(b"synthetic analyzer")
            return subprocess.CompletedProcess(command, 0, "", "")

        def remove_unless_held(directory, *args, **kwargs):
            if shadow and Path(directory) in shadow.parents:
                raise PermissionError("synthetic compiler still holds " + str(shadow))
            return remove(directory, *args, **kwargs)

        def score(plan):
            # A copied Windows environment can contain inherited uppercase names alongside caller overrides.
            harness.CHILD_ENV.update({"USESHAREDCOMPILATION": "true", "msbuilddisablenodereuse": "0",
                                      "dotnet_cli_use_msbuild_server": "1"})
            self.assertTrue(harness.build("synthetic.csproj")[0])
            self.assertEqual(harness.template_selftest(5)[1], 0)
            return 0

        with tempfile.TemporaryDirectory(prefix="compiler-temp-") as folder, self.synthetic_main(folder, score), \
                patch.dict(os.environ, {"UseSharedCompilation": "true", "DOTNET_CLI_USE_MSBUILD_SERVER": "1", "MSBUILDDISABLENODEREUSE": "0"}), \
                patch.object(harness.mutation_process, "run_text", side_effect=compiler) as launched, \
                patch.object(harness.shutil, "rmtree", side_effect=remove_unless_held), \
                contextlib.redirect_stderr(io.StringIO()):
            self.assertEqual(harness.main(), 0)
            self.assertEqual(launched.call_count, 2)
            residue = [path.name for path in Path(folder).rglob("*")]
            self.assertEqual(residue, [], "a completed build left a compiler analyzer in its run TEMP")

    def test_guards_wpf_data_and_temp_are_apart_in_both_directions(self):
        harness = self.harness
        routes = {"--wpf-options-selftest": "dp-wpf-options-selftest.txt",
                  "--preferences-selection-selftest": "dp-preferences-selection.txt"}
        tokens = []

        def capture(command, *, env, **options):
            self.assertIn(command[1], routes)
            self.assertEqual(command, [harness.EXE, command[1]])
            private = Path(env["DESKTOP_AI_COMPANION_DATA_ROOT"]).resolve()
            for name in ("TEMP", "TMP"):
                temp = Path(env[name]).resolve()
                self.assertFalse(private.is_relative_to(temp) or temp.is_relative_to(private),
                                 "WPF catalog uninstall requires disjoint TEMP and data directories")
            token = env["DESKTOP_AI_COMPANION_MUTATION_REGISTRY_TOKEN"]
            self.assertRegex(token, r"^[0-9a-f]{32}$")
            tokens.append(token)
            journal = temp / ("mutation-registry-" + token + ".txt")
            self.assertEqual(journal.read_bytes(), b"")
            name = "Software\\DesktopAICompanion-SelfTest-" + token
            journal.write_text(f"attempt {name}\nexisting {name}\n", encoding="ascii")
            (temp / routes[command[1]]).write_text("RESULT=PASS\n", encoding="utf-8")
            return subprocess.CompletedProcess(command, 0)

        def score(plan):
            with patch.object(harness.mutation_process, "run_bytes", side_effect=capture), \
                    patch.object(harness, "BASELINE_SECONDS", {}):
                for flag, marker in routes.items():
                    self.assertEqual(harness.selftest(flag, marker), ("RESULT=PASS\n", 0))
                self.assertEqual(len(set(tokens)), len(routes))
            return 0

        with tempfile.TemporaryDirectory(prefix="guard-wpf-", dir=TESTS) as folder, self.synthetic_main(folder, score):
            self.assertEqual(harness.main(), 0)
            self.assertEqual(list(Path(folder).iterdir()), [], "a clean run removed both run directories")

    def test_guarded_child_without_registry_attempt_preserves_exit_in_its_infrastructure_failure(self):
        harness = self.harness
        with tempfile.TemporaryDirectory(dir=TESTS) as folder, \
                patch.object(harness, "RUN_TEMP", folder), patch.object(harness, "RUN_DATA", folder):
            for flag, child_exit in (("--wpf-options-selftest", 0), ("--preferences-selection-selftest", 17)):
                with self.subTest(flag=flag, child_exit=child_exit):
                    command = (harness.EXE, flag, "extra-fixture-argument")
                    returned = subprocess.CompletedProcess(command, child_exit)
                    launch = Mock(return_value=returned)
                    with self.assertRaisesRegex(RuntimeError, f"MUTATION_REGISTRY_NO_ATTEMPT: child exit {child_exit};") as caught:
                        harness.run_isolated_child(launch, command, env={})
                    child_env = launch.call_args.kwargs["env"]
                    token = child_env["DESKTOP_AI_COMPANION_MUTATION_REGISTRY_TOKEN"]
                    journal = Path(folder) / ("mutation-registry-" + token + ".txt")
                    self.assertIn(str(journal), str(caught.exception))
                    self.assertEqual(journal.read_bytes(), b"")

    def test_guarded_child_without_registry_attempt_stops_main_with_exit_two(self):
        harness = self.harness
        flag = "--preferences-selection-selftest"
        child = subprocess.CompletedProcess([harness.EXE, flag], 17)

        def score(_):
            harness.selftest(flag, "dp-preferences-selection.txt")
            self.fail("a guarded child without a registry attempt was scored")

        with tempfile.TemporaryDirectory(dir=TESTS) as folder, self.synthetic_main(folder, score) as output, \
                patch.object(harness.mutation_process, "run_bytes", return_value=child) as launch:
            self.assertEqual(harness.main(), 2)
            env = launch.call_args.kwargs["env"]
            token = env[harness.mutation_registry_scratch.TOKEN_VARIABLE]
            journal = Path(env["TEMP"]) / ("mutation-registry-" + token + ".txt")
            self.assertEqual(journal.read_bytes(), b"")
            self.assertIn(f"STOPPED: MUTATION_REGISTRY_NO_ATTEMPT: child exit 17; "
                          f"no registry creation attempt recorded in {journal}", output.getvalue().splitlines())

    def test_guards_coretests_uses_private_temp_and_data(self):
        harness = self.harness
        with tempfile.TemporaryDirectory(prefix="guard-core-", dir=TESTS) as folder:
            run_temp = Path(folder) / "run-temp"
            run_data = Path(folder) / "run-data"
            run_temp.mkdir()
            run_data.mkdir()
            caller = {"DESKTOP_AI_COMPANION_DATA_ROOT": str(Path(folder) / "parent")}
            original_caller = caller.copy()
            seen = []

            def capture(command, *, env, **options):
                private = Path(env["TEMP"])
                data = Path(env["DESKTOP_AI_COMPANION_DATA_ROOT"])
                self.assertEqual(env["TMP"], str(private))
                self.assertEqual(private.parent.parent, run_temp)
                self.assertEqual(data.parent, private.parent)
                self.assertNotEqual(data, private)
                self.assertTrue(data.is_dir())
                self.assertTrue(private.is_dir())
                seen.append(private)
                return subprocess.CompletedProcess(command, 0, "PASS: synthetic layout\n", "")

            with patch.object(harness, "RUN_TEMP", str(run_temp)), patch.object(harness, "RUN_DATA", str(run_data)), \
                    patch.object(harness, "CHILD_ENV", caller), \
                    patch.object(harness, "CORETESTS_EXE", __file__), \
                    patch.object(harness.mutation_process, "run_text", side_effect=capture), \
                    patch.object(subprocess, "Popen", side_effect=AssertionError("unexpected real child")):
                self.assertEqual(harness.coretests(5), ("PASS: synthetic layout\nRESULT=PASS\n", 0))
            self.assertEqual(len(seen), 1)
            self.assertEqual(caller, original_caller)

    def test_guards_legacy_getter_delegates_to_process_anchors(self):
        # Reuse the tolerant-note runner's C# token pattern so both checks ignore the same comments and literals.
        from run_codex_tolerant_note_mutations import CSHARP_LITERALS_AND_COMMENTS

        source = Path(self.harness.APPPATHS).read_text(encoding="utf-8-sig")
        code = CSHARP_LITERALS_AND_COMMENTS.sub(" ", source)
        declaration = r"\bpublic\s+static\s+IList\s*<\s*string\s*>\s*LegacySettingsFiles\b"
        starts = list(re.finditer(declaration, code))
        self.assertEqual(len(starts), 1, "Expected one live LegacySettingsFiles property.")
        body = code[starts[0].end():]
        getter = r"\s*\{\s*get\s*\{\s*return\s+ResolveLegacySettingsFiles\s*\(\s*LegacyMigrationEnabled\s*\)\s*;\s*\}\s*\}"
        self.assertIsNotNone(re.match(getter, body),
                             "The complete getter must delegate its policy to the process-anchor overload.")

    def test_guards_releases_only_successful_child_scratch(self):
        harness = self.harness
        mismatches = []
        with tempfile.TemporaryDirectory(dir=TESTS) as folder, \
                patch.object(harness, "RUN_TEMP", folder), patch.object(harness, "RUN_DATA", folder), \
                patch.object(harness, "CHILD_ENV", {}):
            for command in ([harness.CORETESTS_EXE], ["ordinary"]):
                for outcome in (0, 1, OSError("capture failed")):
                    with self.subTest(command=command, outcome=outcome):
                        before = set(Path(folder).iterdir())
                        launched = []
                        result = subprocess.CompletedProcess(command, outcome if isinstance(outcome, int) else 1)

                        def launch(argv, **kwargs):
                            private, = set(Path(folder).iterdir()) - before
                            evidence = private / "evidence"
                            evidence.touch()
                            launched.append(evidence)
                            if isinstance(outcome, OSError):
                                raise outcome
                            return result

                        if isinstance(outcome, OSError):
                            with self.assertRaises(OSError) as raised:
                                harness.run_isolated_child(launch, command)
                            self.assertIs(raised.exception, outcome)
                        else:
                            self.assertIs(harness.run_isolated_child(launch, command), result)
                        if (launched[0].parent.exists(), launched[0].exists()) != (outcome != 0, outcome != 0):
                            mismatches.append((command, str(outcome)))
        self.assertEqual(mismatches, [], "release scratch only on a successful child exit")

    def test_guards_cleanup_continues_past_a_held_file_and_removes_readonly(self):
        with tempfile.TemporaryDirectory(dir=TESTS) as folder:
            root = Path(folder, "child")
            root.mkdir()
            ordinary = [root / "one", root / "two"]
            for path in ordinary:
                path.touch()
            readonly = root / "readonly"
            readonly.touch()
            readonly.chmod(stat.S_IREAD)
            held = []
            unlink = os.unlink

            def deny_first_ordinary(path, *args, **kwargs):
                target = root / Path(path).name
                if target in ordinary:
                    if not held:
                        held.append(target)
                    if target == held[0]:
                        raise PermissionError("synthetic holder")
                if target == readonly and not readonly.stat().st_mode & stat.S_IWRITE:
                    raise PermissionError("read-only file")
                return unlink(path, *args, **kwargs)

            errors = io.StringIO()
            try:
                with patch.object(os, "unlink", side_effect=deny_first_ordinary), contextlib.redirect_stderr(errors):
                    self.harness.finish_run_directory(str(root), False, "child scratch")
                self.assertEqual(len(held), 1)
                self.assertEqual(list(root.iterdir()), held)
                self.assertIn("SCRATCH CLEANUP FAILED: " + str(held[0]), errors.getvalue())
                self.assertIn("synthetic holder", errors.getvalue())
                self.assertNotIn(str(readonly), errors.getvalue())
            finally:
                if readonly.exists():
                    readonly.chmod(stat.S_IWRITE)

    def test_guards_documents_child_scratch_locations(self):
        for example in ("RUN_DATA/d-*", "RUN_TEMP/c-*"):
            with self.subTest(example=example):
                self.assertIn(example, self.harness.__doc__)

    def test_guards_child_refuses_launch_without_run_scratch(self):
        harness = self.harness

        def unexpected(command, **options):
            self.fail("child launched without usable run scratch")

        with tempfile.TemporaryDirectory(prefix="guard-clean-", dir=TESTS) as folder, \
                patch.object(harness, "CHILD_ENV", {}), patch.object(harness, "RUN_TEMP", folder):
            with patch.object(harness, "RUN_DATA", folder), \
                    patch.object(tempfile, "mkdtemp", side_effect=FileNotFoundError("synthetic allocation failure")), \
                    self.assertRaisesRegex(FileNotFoundError, "synthetic allocation failure"):
                harness.run_isolated_child(unexpected, ["synthetic"])
            with patch.object(harness, "RUN_DATA", None), self.assertRaisesRegex(RuntimeError, "initialized run scratch"):
                harness.run_isolated_child(unexpected, ["synthetic"])
            with patch.object(harness, "RUN_TEMP", str(Path(folder) / "gone")), patch.object(harness, "RUN_DATA", folder), \
                    self.assertRaises(FileNotFoundError):
                harness.run_isolated_child(unexpected, ["synthetic"])

    def test_guards_timeout_sweeps_before_cleanup_and_keeps_the_child_evidence(self):
        harness = self.harness
        paths = []
        events = []
        pid = 4242
        with tempfile.TemporaryDirectory(prefix="guard-orphan-", dir=TESTS) as folder, contextlib.ExitStack() as handles:
            def hold_and_timeout(command, *, env, **options):
                path = Path(env["DESKTOP_AI_COMPANION_DATA_ROOT"]) / "held.txt"
                self.assertTrue(path.is_relative_to(folder))
                holder = handles.enter_context(path.open("w", encoding="utf-8"))
                holder.write("synthetic grandchild evidence")
                holder.flush()
                if os.name == "nt":
                    with self.assertRaises(PermissionError):
                        path.unlink()
                paths.append(path)
                raise subprocess.TimeoutExpired(command, options["timeout"])

            def sweep(match, stop):
                self.assertTrue(stop and match(pid, harness.EXE))
                self.assertTrue(paths[0].exists())
                events.append("sweep")
                return [(pid, harness.EXE)]

            def score(plan):
                # The holder test exercises retention on timeout. The separate environment
                # test owns inheritance, so even a missing override here stays in this run.
                inherited = Path(harness.RUN_DATA, "caller")
                inherited.mkdir()
                harness.CHILD_ENV["DESKTOP_AI_COMPANION_DATA_ROOT"] = str(inherited)
                with patch.object(harness.mutation_process, "run_text", side_effect=hold_and_timeout), \
                        patch.object(harness, "processes_matching", side_effect=sweep), \
                        patch.object(harness, "BASELINE_SECONDS", {harness.MODULE_SELFTESTS: 20.0}):
                    report, reason = harness.selftest(harness.MODULE_SELFTESTS, None)
                self.assertIsNone(report)
                self.assertIn("did not exit", reason)
                self.assertIn("pid 4242", reason)
                return 2

            finish = harness.finish_run_directory

            def finish_after_sweep(directory, keep, description):
                events.append("finish")
                self.assertTrue(keep, "a broken run must keep its evidence")
                return finish(directory, keep, description)

            with self.synthetic_main(folder, score) as output, \
                    patch.object(harness, "finish_run_directory", side_effect=finish_after_sweep):
                self.assertEqual(harness.main(), 2)
            self.assertEqual(events, ["sweep", "finish", "finish"])
            self.assertTrue(paths[0].exists(), "the red run retains the child's data")
            self.assertIn(str(paths[0].parent.parent), output.getvalue())
            handles.close()
            self.assertEqual(paths[0].read_text(encoding="utf-8"), "synthetic grandchild evidence")

    def test_guards_cleanup_failure_reports_its_path_and_preserves_the_launch_exception(self):
        harness = self.harness
        timeout = subprocess.TimeoutExpired(["synthetic"], 1)
        real_scandir = os.scandir
        blocked = []
        stderr = io.StringIO()

        def score(plan):
            blocked.append(harness.RUN_DATA)
            raise timeout

        def deny_data_directory(path):
            if blocked and path == blocked[0]:
                raise PermissionError("synthetic holder")
            return real_scandir(path)

        with tempfile.TemporaryDirectory(prefix="guard-cleanup-", dir=TESTS) as folder, self.synthetic_main(folder, score):
            with patch.object(os, "scandir", side_effect=deny_data_directory), contextlib.redirect_stderr(stderr), \
                    self.assertRaises(Exception) as observed:
                harness.main()
            self.assertIs(observed.exception, timeout)
            self.assertEqual(len(stderr.getvalue().splitlines()), 1)
            self.assertIn("SCRATCH CLEANUP FAILED: " + blocked[0], stderr.getvalue())
            self.assertTrue(Path(blocked[0]).is_dir())
            # The clean-run removal path also reports a deletion failure and leaves the root for the aged sweep.
            with patch.object(shutil, "rmtree", side_effect=PermissionError("synthetic held file")), \
                    contextlib.redirect_stderr(stderr):
                harness.finish_run_directory(blocked[0], False, "child data")
            self.assertEqual(len(stderr.getvalue().splitlines()), 2)
            self.assertIn("synthetic held file", stderr.getvalue().splitlines()[1])
            self.assertTrue(Path(blocked[0]).is_dir())

    def test_guards_launch_primitives_are_confined_to_the_wrappers_and_acl_tools(self):
        tree = ast.parse(Path(self.harness.__file__).read_bytes())
        qualified = launch_name_resolver(tree, {"subprocess", "mutation_process", "mutation_caseplan", "os"})
        allowed = set()
        acl_operations = []
        for function in tree.body:
            if not isinstance(function, ast.FunctionDef):
                continue
            for call in (node for node in ast.walk(function) if isinstance(node, ast.Call)):
                if function.name in ("run_text", "run_bytes") and qualified(call.func) == "run_isolated_child" and call.args:
                    if qualified(call.args[0]) == "mutation_process." + function.name:
                        allowed.add(call.args[0])
                if function.name == "documents_watch_selfcheck" and qualified(call.func) == "subprocess.run" and call.args:
                    argv = call.args[0]
                    if isinstance(argv, ast.List) and len(argv.elts) == 4 and isinstance(argv.elts[0], ast.Constant) and \
                            argv.elts[0].value == "icacls" and isinstance(argv.elts[2], ast.Constant) and \
                            argv.elts[2].value in ("/deny", "/remove:d"):
                        allowed.add(call.func)
                        acl_operations.append(argv.elts[2].value)
        self.assertCountEqual(acl_operations, ["/deny", "/remove:d"])
        unexpected = [(node.lineno, qualified(node)) for node in ast.walk(tree)
                      if isinstance(node, (ast.Name, ast.Attribute)) and node not in allowed and
                      raw_launch_primitive(qualified(node))]
        self.assertEqual(unexpected, [], "guards launches must use run_isolated_child")

    @unittest.skipUnless(os.name == "nt", "The hotkey and its named mutex belong to a Windows session.")
    def test_mutate_selftest_guards_serializes_the_aibrain_hotkey_across_processes(self):
        context = multiprocessing.get_context("spawn")
        suffix = uuid.uuid4().hex
        resource = self.harness.desktop_resource("--aibrain-selftest")
        name = resource + "." + suffix
        with tempfile.TemporaryDirectory() as held, tempfile.TemporaryDirectory() as contender, _keep_mutex_object(name):
            second_tests = Path(held, "checkout", "tests").resolve()
            second_tests.mkdir(parents=True)
            for module in ("mutate-selftest-guards", "mutation_desktop_lock"):
                shutil.copyfile(TESTS / (module + ".py"), second_tests / (module + ".py"))
            shutil.copyfile(TESTS / "selftest-desktop-resources.json", second_tests / "selftest-desktop-resources.json")
            hold = Path(held, "hold")
            hold.touch()
            released, finish = context.Event(), context.Event()
            process = context.Process(target=_hold_catalogue_probe, args=(held, suffix, second_tests, released, finish))
            process.start()
            try:
                deadline = time.monotonic() + 30
                while process.is_alive() and not Path(held, "launched").exists() and time.monotonic() < deadline:
                    time.sleep(0.02)
                self.assertTrue(Path(held, "launched").exists(), "The first command did not start.")

                # Check contention immediately while the first command waits for us to release it.
                report, why, leak = _catalogue_probe(self.harness, "--aibrain-selftest", contender, suffix, 0)
                self.assertIsNone(report, "mutate-selftest-guards.py launched a second process sharing Ctrl+Alt+F24")
                self.assertIn(resource, why)
                self.assertIsNone(leak)
                self.assertFalse(Path(contender, "launched").exists())
                other = _catalogue_probe(self.harness, "--module-selftest=aibrain", contender, suffix, 0)
                self.assertEqual(other, ("RESULT=PASS\n", 0, None))
                self.assertEqual(Path(contender, "launched").read_text(encoding="utf-8"), "--module-selftest=aibrain")
                hold.unlink()
                self.assertTrue(released.wait(10), "The holder did not finish its first command.")
                self.assertTrue(process.is_alive(), "The owner thread must stay alive during the release check.")
                after = _catalogue_probe(self.harness, "--aibrain-selftest", contender, suffix, 0)
                self.assertEqual(after, ("RESULT=PASS\n", 0, None), "mutation_desktop_lock.py did not release CtrlAltF24")
                self.assertEqual(Path(contender, "launched").read_text(encoding="utf-8"), "--aibrain-selftest")
            finally:
                hold.unlink(missing_ok=True)
                finish.set()
                process.join(10)
                if process.is_alive():
                    process.terminate()
                    process.join(5)
            self.assertEqual(process.exitcode, 0)

    @unittest.skipUnless(os.name == "nt", "Abandonment belongs to a Windows mutex.")
    def test_abandoned_desktop_mutex_warns_and_allows_the_next_run(self):
        name = "Local\\DesktopAICompanion.Test.Abandoned." + uuid.uuid4().hex
        quiet = io.StringIO()
        with contextlib.redirect_stderr(quiet), self.harness.session_mutex(name + ".normal", 0) as acquired:
            self.assertTrue(acquired)
        self.assertEqual(quiet.getvalue(), "", "mutation_desktop_lock.py warned on an ordinary acquisition")
        with _keep_mutex_object(name):
            owner = multiprocessing.get_context("spawn").Process(target=_exit_owning_mutex, args=(name,))
            owner.start()
            owner.join(10)
            if owner.is_alive():
                owner.terminate()
                owner.join(5)
                self.fail("The temporary owner did not exit.")
            self.assertEqual(owner.exitcode, 0)
            message = io.StringIO()
            with contextlib.redirect_stderr(message):
                try:
                    with self.harness.session_mutex(name, 0) as acquired:
                        self.assertTrue(acquired, "mutation_desktop_lock.py refused the abandoned mutex")
                except OSError as error:
                    self.fail(f"mutation_desktop_lock.py refused the abandoned mutex: {error}")
            expected = f"Acquired abandoned desktop resource {name}. The previous owner's self-test child may still be running."
            self.assertEqual(message.getvalue().splitlines(), [expected], "The Python abandonment warning must be exact.")

    def test_direct_blinkingled_takes_scroll_lock_and_the_nested_runner_delegates_it(self):
        harness = self.harness
        with patch.object(harness, "CHILD_ENV", {}):
            scroll = harness.desktop_resource("--module-selftest=blinkingled")
            self.assertIsNotNone(scroll, "The direct Blinking LED child needs the Scroll Lock mutex.")
            self.assertEqual(harness.desktop_resource("--module-selftest=BlinkingLED"), scroll)
            self.assertIsNone(harness.desktop_resource(harness.MODULE_SELFTESTS),
                              "Holding Scroll Lock while starting its PowerShell owner would deadlock.")
        with patch.object(harness, "CHILD_ENV", {harness.NO_REAL_INPUT_VARIABLE: " 1 "}):
            self.assertIsNone(harness.desktop_resource("--module-selftest=blinkingled"))

    @unittest.skipUnless(os.name == "nt", "The Windows API reports ERROR_ACCESS_DENIED.")
    def test_desktop_mutex_access_denied_names_the_required_account_and_privilege(self):
        import ctypes

        name = "Local\\DesktopAICompanion.Test.Denied"
        with patch.object(ctypes, "WinDLL") as library, patch.object(ctypes, "get_last_error", return_value=5):
            kernel = library.return_value
            kernel.CreateMutexW.return_value = None
            with self.assertRaises(PermissionError) as refusal:
                with self.harness.session_mutex(name, 0):
                    self.fail("mutation_desktop_lock.py returned after access was denied")
            self.assertIn(name, str(refusal.exception), "mutation_desktop_lock.py omitted the denied desktop resource")
            self.assertIn("same Windows account and privilege level", str(refusal.exception))
            self.assertEqual(refusal.exception.__cause__.winerror, 5)
            kernel.WaitForSingleObject.assert_not_called()

    def test_guards_a_hard_kill_mid_case_is_repaired_by_the_next_run(self):
        harness = self.harness
        with tempfile.TemporaryDirectory() as folder:
            target = os.path.join(folder, "Source.cs")
            Path(target).write_bytes(b"clean guard\n")
            journal = RestoreJournal(os.path.join(folder, "guards.restore-journal.json"))
            case = ("synthetic kill", target, b"clean guard", b"mutant guard", None, None, "--synthetic-selftest", "m.txt",
                    "unused")
            real_write = harness.write

            def write(path, data):
                if data == b"clean guard\n":
                    raise SimulatedKill()
                real_write(path, data)

            with patch.object(harness, "RUN_TEMP", folder), \
                 patch.object(harness, "JOURNAL", journal), \
                 patch.object(harness, "DOCUMENTS_REMEMBRANCE", None), \
                 patch.object(harness, "documents_watch_selfcheck", return_value=[]), \
                 patch.object(harness, "build_all", return_value=(True, "")), \
                 patch.object(harness, "watched_selftest", return_value=("PASS: x\nRESULT=PASS\n", 0, None)), \
                 patch.object(harness, "write", side_effect=write), \
                 patch.object(harness.time, "sleep"), \
                 contextlib.redirect_stdout(io.StringIO()):
                with self.assertRaises(SimulatedKill):
                    harness.score(types.SimpleNamespace(cases=[case], indices=[1]))
            self.assertEqual(Path(target).read_bytes(), b"mutant guard\n", "the synthetic kill left the mutant in place")
            # The next run: main() builds its journal and repairs before anything is planned or built.
            output = io.StringIO()
            with patch.object(harness, "JOURNAL", RestoreJournal(journal.path)), contextlib.redirect_stdout(output):
                stopped = harness.repair_stranded_mutant()
            self.assertEqual(Path(target).read_bytes(), b"clean guard\n",
                             "guard harness: a hard kill mid-case leaves a record the next run repairs the mutant from")
            self.assertIsNone(stopped)
            self.assertIn("REPAIRED", output.getvalue())

    def test_guards_main_repairs_before_it_scores(self):
        harness = self.harness
        previous_run_data = harness.RUN_DATA
        with tempfile.TemporaryDirectory() as folder:
            target = Path(folder, "Source.cs")
            target.write_bytes(b"mutant left behind")
            journal_file = os.path.join(folder, "guards.restore-journal.json")
            RestoreJournal(journal_file).record(str(target), b"original", b"mutant left behind", "synthetic case")
            seen = []
            plan = types.SimpleNamespace(summary=lambda: "synthetic", json=lambda: "{}", cases=())
            with patch.object(harness, "journal_path", return_value=journal_file), \
                 patch.object(harness, "JOURNAL", None), \
                 patch.object(harness, "RUN_TEMP", None), \
                 patch.object(harness, "RUN_DATA", None), \
                 patch.object(harness, "CHILD_ENV", None), \
                 patch.object(harness, "documents_folder", return_value=None), \
                 patch.object(harness, "plan_arguments", return_value=plan), \
                 patch.object(harness, "score", side_effect=lambda p: seen.append(target.read_bytes()) or 0), \
                 patch.object(harness, "TEMP", folder), \
                 patch.object(harness.sys, "argv", ["mutate-selftest-guards.py", "--only=synthetic"]), \
                 contextlib.redirect_stdout(io.StringIO()):
                code = harness.main()
            self.assertEqual(seen, [b"original"], "guard harness: main() repairs a stranded mutant before it scores")
            self.assertEqual(code, 0)
            self.assertIs(harness.RUN_DATA, previous_run_data, "the repair test must restore the caller's RUN_DATA")

    def test_a_pseudo_flag_takes_the_mutant_ceiling(self):
        harness = self.harness
        bounds = []

        def run_text(args, **kwargs):
            bounds.append(kwargs.get("timeout"))
            return subprocess.CompletedProcess(args, 0, "PASS: x\nRESULT=PASS\n", "")

        caps = {harness.MUTATION_UNITTESTS: 600, harness.WINDOWSOAK_JUDGE: 300}
        for flag in (harness.CORETESTS, harness.SHIMEJI, harness.SECURITY, harness.TEMPLATE, harness.MODULE_SELFTESTS,
                     harness.MUTATION_UNITTESTS, harness.WINDOWSOAK_JUDGE):
            with self.subTest(flag=flag):
                del bounds[:]
                timings = {}
                with patch.object(harness, "run_text", side_effect=run_text), \
                     patch.object(harness, "BASELINE_SECONDS", timings), \
                     patch.object(harness, "CHILD_ENV", {}), \
                     patch.object(harness, "CORETESTS_EXE", __file__), \
                     patch.object(harness, "SHIMEJI_EXE", __file__), \
                     patch.object(harness, "WINDOWSOAK_EXE", __file__):
                    first = harness.selftest(flag, None)
                    self.assertIn(flag, timings, "pseudo-flag ceiling: the first run of %s is timed" % flag)
                    timings[flag] = 10.0
                    second = harness.selftest(flag, None)
                cap = caps.get(flag, harness.BACKSTOP_SECONDS)
                self.assertEqual(bounds, [min(cap, harness.BACKSTOP_SECONDS), min(cap, harness.MUTANT_CEILING_FLOOR_SECONDS)],
                                 "pseudo-flag ceiling: a later run of %s is bounded by its timed run" % flag)
                # WITNESS: both runs were graded, so the bound was read from a real call.
                self.assertEqual((first[1], second[1]), (0, 0))

    def test_a_timed_out_runner_stops_the_host_it_left_running(self):
        harness = self.harness
        sweeps = []
        left = (4242, os.path.join(harness.BIN, "DesktopAICompanion.exe"))

        def processes_matching(match, stop=False):
            sweeps.append(stop)
            return [left] if match(*left) else []

        def timed_out(args, **kwargs):
            raise subprocess.TimeoutExpired(args, kwargs["timeout"])

        with tempfile.TemporaryDirectory() as folder, \
             patch.object(harness, "RUN_TEMP", folder), \
             patch.object(harness, "CHILD_ENV", {}), \
             patch.object(harness, "BASELINE_SECONDS", {harness.MODULE_SELFTESTS: 20.0}), \
             patch.object(harness, "processes_matching", side_effect=processes_matching), \
             patch.object(harness, "run_text", side_effect=timed_out):
            report, why = harness.selftest(harness.MODULE_SELFTESTS, None)
            self.assertIsNone(report)
            self.assertEqual(sweeps, [True], "runner timeout: the sweep stops what it finds")
            self.assertIn("pid 4242", why, "runner timeout: a timed-out MODULE-SELFTESTS run stops the host exe it left running")
            # The bound is named; its value is test_a_pseudo_flag_takes_the_mutant_ceiling's to check.
            self.assertRegex(why, r"did not exit in \d+s \(killed; its unmutated run took 20s\)")
            # What the sweep matches: this tree's exe and anything under this run's TEMP, never the same name elsewhere.
            self.assertTrue(harness.is_run_host(1, harness.EXE))
            self.assertTrue(harness.is_run_host(1, os.path.join(folder, "dp-template-source-x", "loader", "DesktopAICompanion.exe")))
            self.assertFalse(harness.is_run_host(1, os.path.join(os.path.dirname(folder), "elsewhere", "DesktopAICompanion.exe")))
        # WITNESS: a run that exits sweeps nothing.
        del sweeps[:]
        with patch.object(harness, "CHILD_ENV", {}), \
             patch.object(harness, "BASELINE_SECONDS", {}), \
             patch.object(harness, "processes_matching", side_effect=processes_matching), \
             patch.object(harness, "run_text", return_value=subprocess.CompletedProcess([], 0, "RESULT=PASS\n", "")):
            harness.selftest(harness.MODULE_SELFTESTS, None)
        self.assertEqual(sweeps, [])

    def test_the_process_sweep_finds_and_stops_a_process_by_its_id(self):
        # A synthetic child of this interpreter, stopped through processes_matching by its pid alone: no other process
        # sharing the interpreter's image can match.
        child = subprocess.Popen([getattr(sys, "_base_executable", sys.executable), "-c", "import time; time.sleep(60)"])
        try:
            only = lambda pid, image: pid == child.pid
            found = self.harness.processes_matching(only)
            self.assertEqual(len(found), 1, "process sweep: the enumeration finds the synthetic child")
            self.assertTrue(found[0][1].lower().endswith(".exe"))
            self.assertIsNone(child.poll(), "process sweep: a lookup without stop leaves the child running")
            stopped = self.harness.processes_matching(only, stop=True)
            self.assertEqual(stopped, found)
            self.assertIsNotNone(child.wait(timeout=10), "process sweep: stop=True ends the child")
        finally:
            if child.poll() is None:
                child.kill()
                child.wait(timeout=10)


class DiagnosticsHarnessLifecycleTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.harness = load("mutate-diagnostics")

    def test_diagnostics_a_hard_kill_mid_case_is_repaired_by_the_next_run(self):
        harness = self.harness
        with tempfile.TemporaryDirectory() as folder:
            Path(folder, "one.ps1").write_bytes(b"guard one\n")
            journal = RestoreJournal(os.path.join(folder, "diagnostics.restore-journal.json"))
            cases = [("synthetic kill", "one.ps1", "guard one", "nothing", "gate", "label one")]
            real_write = harness.write_bytes

            def write_bytes(path, data):
                if data == b"guard one\n":
                    raise SimulatedKill()
                real_write(path, data)

            with patch.object(harness, "ROOT", folder), \
                 patch.object(harness, "CASES", cases), \
                 patch.object(harness, "JOURNAL", journal), \
                 patch.object(harness, "run_gate", return_value=(True, "PASS: label one\n")), \
                 patch.object(harness, "write_bytes", side_effect=write_bytes), \
                 contextlib.redirect_stdout(io.StringIO()):
                with self.assertRaises(SimulatedKill):
                    harness.score(harness.parse_arguments([]))
            self.assertEqual(Path(folder, "one.ps1").read_bytes(), b"nothing\n", "the synthetic kill left the mutant in place")
            # The next run's main(), up to score().
            seen = []
            with patch.object(harness, "journal_path", return_value=journal.path), \
                 patch.object(harness, "JOURNAL", None), \
                 patch.object(harness, "RUN_TEMP", None), \
                 patch.object(harness, "WPF_RESULT", None), \
                 patch.object(harness, "CHILD_ENV", None), \
                 patch.object(harness, "score", side_effect=lambda args: seen.append(Path(folder, "one.ps1").read_bytes()) or 0), \
                 patch.object(harness.sys, "argv", ["mutate-diagnostics.py", "--only=synthetic"]), \
                 patch.dict(harness.os.environ, {"TEMP": folder}), \
                 contextlib.redirect_stdout(io.StringIO()):
                code = harness.main()
            self.assertEqual(seen, [b"guard one\n"],
                             "diagnostics harness: a hard kill mid-case leaves a record the next run repairs the mutant from")
            self.assertEqual(code, 0)


class AgentFlowHarnessLifecycleTests(unittest.TestCase):
    """N-bd-w6-tests-harness-1-01: mutate-agentflow.py kept a mutated file's original text only in memory."""

    @classmethod
    def setUpClass(cls):
        cls.harness = load("mutate-agentflow")

    def score_patches(self, folder, target_paths, journal, write=None):
        harness = self.harness
        dll = Path(folder, "AgentFlow.dll")
        dll.write_bytes(b"synthetic")
        stamps = [1000000000]

        def build(relaxed=False):
            # Every build "rebuilds" the DLL: its timestamp advances, as the harness requires before it trusts a verdict.
            stamps[0] += 10
            os.utime(str(dll), (stamps[0], stamps[0]))
            return True, ""

        calls = []

        def run_selftest():
            calls.append(1)
            if len(calls) == 1:
                return "PASS: WITNESS synthetic\nRESULT=PASS\n", 0
            return "PASS: WITNESS synthetic\nFAIL: label one\nRESULT=FAIL\n", 1

        patches = [patch.object(harness, "EXE", __file__), patch.object(harness, "DLL", str(dll)),
                   patch.object(harness, "TARGETS", tuple(target_paths)), patch.object(harness, "JOURNAL", journal),
                   patch.object(harness, "RUN_TEMP", folder), patch.object(harness, "build", side_effect=build),
                   patch.object(harness, "run_selftest", side_effect=run_selftest),
                   patch.object(harness.time, "sleep")]
        if write is not None:
            patches.append(patch.object(harness, "write", side_effect=write))
        return patches

    def test_agentflow_a_hard_kill_mid_case_is_repaired_by_the_next_run(self):
        harness = self.harness
        with tempfile.TemporaryDirectory() as folder:
            # A leading BOM, which read() keeps as U+FEFF: the record must hold the file's own bytes, BOM included.
            original = "﻿guard one\n".encode("utf-8")
            target = Path(folder, "Source.cs")
            target.write_bytes(original)
            journal = RestoreJournal(os.path.join(folder, "agentflow.restore-journal.json"))
            case = ("synthetic kill", str(target), "guard one", "nothing", "label one")
            real_write = harness.write

            def write(path, text):
                if text.encode("utf-8") == original:
                    raise SimulatedKill()
                real_write(path, text)

            with contextlib.ExitStack() as stack:
                for one in self.score_patches(folder, [str(target)], journal, write):
                    stack.enter_context(one)
                stack.enter_context(contextlib.redirect_stdout(io.StringIO()))
                with self.assertRaises(SimulatedKill):
                    harness.score(types.SimpleNamespace(cases=[case], indices=[1]))
            self.assertEqual(target.read_bytes(), "﻿nothing\n".encode("utf-8"), "the synthetic kill left the mutant in place")
            # The next run's main(), up to score().
            seen = []
            plan = types.SimpleNamespace(summary=lambda: "synthetic", json=lambda: "{}", cases=[case], indices=[1])
            with patch.object(harness, "journal_path", return_value=journal.path), \
                 patch.object(harness, "JOURNAL", None), \
                 patch.object(harness, "RUN_TEMP", None), \
                 patch.object(harness, "MARKER", None), \
                 patch.object(harness, "CHILD_ENV", None), \
                 patch.object(harness, "plan_arguments", return_value=plan), \
                 patch.object(harness, "score", side_effect=lambda p: seen.append(target.read_bytes()) or 0), \
                 patch.object(harness.sys, "argv", ["mutate-agentflow.py", "--only=synthetic"]), \
                 patch.dict(harness.os.environ, {"TEMP": folder}), \
                 contextlib.redirect_stdout(io.StringIO()):
                code = harness.main()
            self.assertEqual(seen, [original],
                             "agentflow harness: a hard kill mid-case leaves a record the next run repairs the mutant from")
            self.assertEqual(code, 0)
            self.assertFalse(os.path.exists(journal.path), "agentflow harness: the repaired record is removed")

    def test_agentflow_a_clean_run_leaves_no_record(self):
        harness = self.harness
        with tempfile.TemporaryDirectory() as folder:
            targets = [Path(folder, "One.cs"), Path(folder, "Two.cs")]
            targets[0].write_text("guard one\n", encoding="utf-8")
            targets[1].write_text("guard two\n", encoding="utf-8")
            journal = RestoreJournal(os.path.join(folder, "agentflow.restore-journal.json"))
            cases = [("synthetic one", str(targets[0]), "guard one", "nothing", "label one"),
                     ("synthetic two", str(targets[1]), "guard two", "nothing", "label one")]
            with contextlib.ExitStack() as stack:
                for one in self.score_patches(folder, [str(t) for t in targets], journal):
                    stack.enter_context(one)
                output = io.StringIO()
                stack.enter_context(contextlib.redirect_stdout(output))
                code = harness.score(types.SimpleNamespace(cases=cases, indices=[1, 2]))
            # Two cases: a record left by the first would refuse the second's record() before its mutant was written.
            self.assertEqual(code, 0, "agentflow harness: a clean run clears each case's record once its original is back")
            self.assertIn("2/2 fired.", output.getvalue())
            self.assertFalse(os.path.exists(journal.path))
            self.assertEqual([t.read_text(encoding="utf-8") for t in targets], ["guard one\n", "guard two\n"])


class HardeningHarnessLifecycleTests(unittest.TestCase):
    """N-bd-w6-tests-harness-1-01: mutate-hardening-guards.py kept a mutated file's original bytes only in memory, and no
    shard controller's git diff watches it."""

    @classmethod
    def setUpClass(cls):
        cls.harness = load("mutate-hardening-guards")

    def test_hardening_a_hard_kill_mid_case_is_repaired_by_the_next_run(self):
        harness = self.harness
        with tempfile.TemporaryDirectory() as folder:
            one, two = Path(folder, "one.ps1"), Path(folder, "two.ps1")
            one.write_bytes(b"guard one\n")
            two.write_bytes(b"guard two\n")
            journal_file = os.path.join(folder, "hardening.restore-journal.json")
            cases = [("synthetic one", str(one), b"guard one", b"nothing", "label one"),
                     ("synthetic two", str(two), b"guard two", b"nothing", "label two")]
            real_write = harness.write

            def write(path, data):
                if data == b"guard one\n":
                    raise SimulatedKill()
                real_write(path, data)

            verdicts = iter([(0, "PASS: x\n"), (1, "label one failed.\n")])
            with patch.object(harness, "journal_path", return_value=journal_file), \
                 patch.object(harness, "JOURNAL", None), \
                 patch.object(harness, "CASES", cases[:1]), \
                 patch.object(harness, "run", side_effect=lambda: next(verdicts)), \
                 patch.object(harness, "write", side_effect=write), \
                 patch.object(harness.sys, "argv", ["mutate-hardening-guards.py", "--only=synthetic"]), \
                 contextlib.redirect_stdout(io.StringIO()):
                with self.assertRaises(SimulatedKill):
                    harness.main()
            self.assertEqual(one.read_bytes(), b"nothing\n", "the synthetic kill left the mutant in place")
            # The next run, with two cases: its baseline must read the repaired tree, and a record the first case left
            # would refuse the second.
            seen = []

            def run():
                if not seen:
                    seen.append(one.read_bytes())
                    return 0, "PASS: x\n"
                return 1, ("label one failed.\n" if one.read_bytes() != b"guard one\n" else "label two failed.\n")

            output = io.StringIO()
            with patch.object(harness, "journal_path", return_value=journal_file), \
                 patch.object(harness, "JOURNAL", None), \
                 patch.object(harness, "CASES", cases), \
                 patch.object(harness, "run", side_effect=run), \
                 patch.object(harness.sys, "argv", ["mutate-hardening-guards.py", "--only=synthetic"]), \
                 contextlib.redirect_stdout(output):
                code = harness.main()
            self.assertEqual(seen, [b"guard one\n"],
                             "hardening harness: a hard kill mid-case leaves a record the next run repairs the mutant from")
            self.assertIn("REPAIRED", output.getvalue())
            self.assertEqual(code, 0, "hardening harness: a clean run clears each case's record once its original is back")
            self.assertFalse(os.path.exists(journal_file))
            self.assertEqual((one.read_bytes(), two.read_bytes()), (b"guard one\n", b"guard two\n"))


class AgentFlowFiringCountTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.harness = load("mutate-agentflow")

    def test_the_hosts_restatement_is_not_another_failure(self):
        report = ("  [agentflow] PASS: WITNESS something ran\n"
                  "  [agentflow] FAIL: the label the case breaks\n"
                  "  [agentflow] RESULT=FAIL\n"
                  "FAIL: the module's own self-test passed\n"
                  "RESULT=FAIL\n")
        lines = self.harness.failure_lines(report)
        hit = [line for line in lines if "the label the case breaks" in line]
        self.assertEqual(self.harness.other_failures(lines, hit), [],
                         "agentflow count: the host's restatement of the module verdict is not another failure")
        # WITNESS: a second module failure still counts, and the restatement is still a failure line.
        second = report.replace("  [agentflow] RESULT=FAIL\n", "  [agentflow] FAIL: a second label\n  [agentflow] RESULT=FAIL\n")
        lines = self.harness.failure_lines(second)
        self.assertEqual(self.harness.other_failures(lines, [l for l in lines if "the label the case breaks" in l]),
                         ["[agentflow] FAIL: a second label"])
        self.assertIn("FAIL: the module's own self-test passed", lines)


def cp1252_console():
    """What python gives a redirected stdout or stderr with no -X utf8 and no PYTHONIOENCODING (python from Git Bash
    with its output sent to a file): a cp1252 TextIOWrapper with strict errors, here over bytes the test can read."""
    raw = io.BytesIO()
    return raw, io.TextIOWrapper(raw, encoding="cp1252", errors="strict", newline="\n")


class HarnessConsoleTests(unittest.TestCase):
    """N-bd-w7-aibrain-1-03: a FAIL detail quoting a check mark raised UnicodeEncodeError out of the guards harness's
    scoring loop under such a console, and the rest of the selected cases never ran. Every harness's main() now makes
    its stdout and stderr UTF-8 before it prints anything (mutation_process.utf8_stdio)."""

    CHECK = chr(0x2713)
    CROSS = chr(0x2717)

    def test_guards_a_fail_detail_with_a_check_mark_prints_under_cp1252(self):
        harness = load("mutate-selftest-guards")
        with tempfile.TemporaryDirectory() as folder:
            target = Path(folder, "Source.cs")
            target.write_bytes(b"clean guard\n")
            case = ("synthetic check mark", str(target), b"clean guard", b"mutant guard", None, None,
                    "--synthetic-selftest", "m.txt", "the pane answers")
            plan = types.SimpleNamespace(cases=[case], indices=[1], summary=lambda: "synthetic", json=lambda: "{}")
            # The real printing site: score() quotes the FAIL line that fired as its detail.
            report = "FAIL: the pane answers %s ready, not %s\nRESULT=FAIL\n" % (self.CHECK, self.CROSS)
            raw, console = cp1252_console()
            error_raw, error_console = cp1252_console()
            with patch.object(harness, "journal_path", return_value=os.path.join(folder, "guards.restore-journal.json")), \
                 patch.object(harness, "JOURNAL", None), \
                 patch.object(harness, "RUN_TEMP", None), \
                 patch.object(harness, "CHILD_ENV", None), \
                 patch.object(harness, "DOCUMENTS_REMEMBRANCE", None), \
                 patch.object(harness, "documents_folder", return_value=None), \
                 patch.object(harness, "plan_arguments", return_value=plan), \
                 patch.object(harness, "documents_watch_selfcheck", return_value=[]), \
                 patch.object(harness, "build_all", return_value=(True, "")), \
                 patch.object(harness, "watched_selftest",
                              side_effect=[("PASS: x\nRESULT=PASS\n", 0, None), (report, 1, None)]), \
                 patch.object(harness.time, "sleep"), \
                 patch.object(harness, "TEMP", folder), \
                 patch.object(harness.sys, "argv", ["mutate-selftest-guards.py", "--only=synthetic"]), \
                 contextlib.redirect_stdout(console), contextlib.redirect_stderr(error_console):
                code = harness.main()
            console.flush()
            self.assertEqual(target.read_bytes(), b"clean guard\n")
        printed = raw.getvalue()
        self.assertIn(("FAIL: the pane answers " + self.CHECK + " ready, not " + self.CROSS).encode("utf-8"), printed,
                      "guard harness: a FAIL detail quoting a check mark prints under a cp1252 console")
        self.assertIn(b"1/1 fired.", printed)
        self.assertEqual(code, 0)

    def assert_utf8_after_main(self, harness, argv, **patches):
        """Run `harness`.main() to its first cheap return under cp1252 consoles, then print a marker through each."""
        raw, console = cp1252_console()
        error_raw, error_console = cp1252_console()
        with contextlib.ExitStack() as stack:
            for name, value in patches.items():
                stack.enter_context(patch.object(harness, name, value))
            stack.enter_context(patch.object(harness.sys, "argv", argv))
            stack.enter_context(contextlib.redirect_stdout(console))
            stack.enter_context(contextlib.redirect_stderr(error_console))
            harness.main()
            print("FAIL: " + self.CHECK)
            print(self.CROSS, file=sys.stderr)
        console.flush()
        error_console.flush()
        self.assertIn(("FAIL: " + self.CHECK).encode("utf-8"), raw.getvalue(),
                      "%s: main() makes stdout UTF-8 before it prints" % argv[0])
        self.assertIn(self.CROSS.encode("utf-8"), error_raw.getvalue(), "%s: main() makes stderr UTF-8 too" % argv[0])

    def test_hardening_main_writes_utf8_under_cp1252(self):
        # A selection that matches nothing returns before the baseline runs anything.
        self.assert_utf8_after_main(load("mutate-hardening-guards"),
                                    ["mutate-hardening-guards.py", "--only=no case is named this"])

    def test_diagnostics_main_writes_utf8_under_cp1252(self):
        self.assert_utf8_after_main(load("mutate-diagnostics"), ["mutate-diagnostics.py", "--check-patterns"],
                                    check_patterns=lambda: 0)

    def test_agentflow_main_writes_utf8_under_cp1252(self):
        self.assert_utf8_after_main(load("mutate-agentflow"), ["mutate-agentflow.py", "--check-patterns"],
                                    check_patterns=lambda: 0)


# ---- lane 1108-t ----
# N-shared-runner-exit-paths-01 (marathon-1106 DECISIONS 30 and 31): the two AgentBroker mutation runners record their
# artefacts' identities on every exit path, guard every action of their exit path on its own, and write their report
# whatever happens. Each runner's REAL main() and exit path run here with its Runner replaced by a stand-in that fails
# where a case says; nothing is built, no repository source is read or written, and the scratch is a temporary folder.
class PinRunnerExitPathTests(unittest.TestCase):
    HEALTHY = {"AgentBroker.Worker.Tests.dll": {"sha256": "healthy-tests"}, "AgentBroker.Worker.dll": {"sha256": "healthy-worker"}}
    MUTANT = {"AgentBroker.Worker.Tests.dll": {"sha256": "healthy-tests"}, "AgentBroker.Worker.dll": {"sha256": "mutant-worker"}}

    DESKTOP_HEALTHY = {"desktop.dll": {"sha256": "healthy-desktop"}}

    @classmethod
    def setUpClass(cls):
        cls.pin = load("run_agentbroker_pin_diagnostic_mutations")

    def run_main(self, witness_error=None, restore_error=None, restored_error=None, write_error=None, unlink_error=None,
                 start_error=None, on_disk=None, selected_families=("worker",)):
        scratch = tempfile.TemporaryDirectory(prefix="pin-exit-path-")
        self.addCleanup(scratch.cleanup)
        root = Path(scratch.name)
        (root / "src").mkdir()
        (root / "src" / "A.cs").write_bytes(b"synthetic original")
        disk = {"worker": dict(self.HEALTHY if on_disk is None else on_disk)}
        calls = []
        healthy_sets = {"worker": self.HEALTHY, "desktop": self.DESKTOP_HEALTHY}
        mutant_sets = {"worker": self.MUTANT, "desktop": {"desktop.dll": {"sha256": "mutant-desktop"}}}

        class StandIn:
            def __init__(self, evidence):
                if start_error is not None:
                    raise start_error
                self.original = {"src/A.cs": b"synthetic original"}
                self.steps = [{"label": "synthetic", "output": "not kept"}]
                self.built_artifacts = {}
                self.mutation_attempted = False

            def healthy(self, prefix, families, witnesses):
                calls.append(("healthy", prefix))
                if prefix == "restored" and restored_error is not None:
                    raise restored_error
                for family in families:
                    disk[family] = dict(healthy_sets[family])
                    self.built_artifacts[family] = dict(disk[family])

            def witness(self, witness, healthy_artifacts):
                calls.append(("witness", witness.family, dict(healthy_artifacts)))
                self.mutation_attempted = True
                disk[witness.family] = dict(mutant_sets[witness.family])
                if witness_error is not None:
                    raise witness_error
                return {"name": witness.name, "verdict": "FIRED"}

            def restore(self):
                calls.append(("restore",))
                if restore_error is not None:
                    raise restore_error

            def build(self, family, label):
                calls.append(("build", label))
                disk[family] = dict(healthy_sets[family])

        evidence = root / "artifacts" / "pin-diagnostic-mutations-exitpath"
        argv = ["run_agentbroker_pin_diagnostic_mutations.py", "--apply", "--output", str(evidence)]
        for family in selected_families:
            name = next(w.name for w in self.pin.WITNESSES if w.family == family)
            argv.extend(["--case", name])
        out = io.StringIO()
        with contextlib.ExitStack() as stack:
            stack.enter_context(patch.object(self.pin, "ROOT", root))
            stack.enter_context(patch.object(self.pin, "Runner", StandIn))
            stack.enter_context(patch.object(self.pin, "artifact_snapshot", lambda family, missing_ok=False: dict(disk[family])))
            stack.enter_context(patch.object(sys, "argv", argv))
            if write_error is not None:
                stack.enter_context(patch.object(Path, "write_text", side_effect=write_error))
            if unlink_error is not None:
                stack.enter_context(patch.object(Path, "unlink", side_effect=unlink_error))
            stack.enter_context(contextlib.redirect_stdout(out))
            code = self.pin.main()
        results = evidence / "results.json"
        report = json.loads(results.read_text(encoding="utf-8")) if results.is_file() else None
        return code, report, calls, out.getvalue(), root / "artifacts" / ".pin-diagnostics-mutation.lock"

    @staticmethod
    def summary(out):
        """The run's closing summary: the last JSON object main() prints, which starts at a line holding only "{"."""
        lines = out.splitlines()
        start = max(index for index, line in enumerate(lines) if line == "{")
        return json.loads("\n".join(lines[start:]))

    def test_pin_a_clean_run_records_healthy_artefacts(self):
        # WITNESS for the fault cases below: with nothing failing, the stand-in run passes and its final artefacts are the
        # baseline's, so a case that fails is failing on its fault.
        code, report, calls, out, lock = self.run_main(selected_families=("worker", "desktop"))
        self.assertEqual((code, report["verdict"]), (0, "PASS"), out)
        self.assertCountEqual([call for call in calls if call[0] == "witness"],
                              [("witness", "worker", self.HEALTHY), ("witness", "desktop", self.DESKTOP_HEALTHY)],
                              "each witness must receive the healthy snapshot for its own family")
        self.assertEqual(report["finalArtifacts"], {"worker": self.HEALTHY, "desktop": self.DESKTOP_HEALTHY})
        self.assertIs(report["finalArtifactsMatchBaseline"], True)
        self.assertIs(report["lockReleased"], True)
        self.assertEqual((self.summary(out)["verdict"], self.summary(out)["lockReleased"]), ("PASS", True))
        self.assertFalse(lock.exists())

    def test_pin_a_runner_that_cannot_start_still_records_the_artefacts(self):
        # Codex's review of lane 1108-t, finding 1: the constructor fails while it backs the sources up, before anything
        # is built or mutated; the families are known, so their artefacts are still recorded, a missing one as missing.
        on_disk = {"AgentBroker.Worker.Tests.dll": {"sha256": "healthy-tests"}, "AgentBroker.Worker.dll": None}
        code, report, calls, out, lock = self.run_main(start_error=OSError("synthetic backup failure"), on_disk=on_disk)
        self.assertEqual((code, report["verdict"]), (1, "FAIL"), out)
        self.assertIn("synthetic backup failure", report["error"])
        self.assertEqual(report.get("finalArtifacts"),
                         {"worker": {"AgentBroker.Worker.Tests.dll": {"sha256": "healthy-tests"},
                                     "AgentBroker.Worker.dll": {"state": "missing"}}},
                         "pin runner: a run whose Runner could not start records its artefacts, a missing one as missing")
        self.assertIsNone(report["finalArtifactsMatchBaseline"])
        self.assertEqual(calls, [], "pin runner: nothing is built or restored when the Runner never started")
        self.assertFalse(lock.exists())

    def test_pin_a_failed_restored_rebuild_still_records_the_artefacts(self):
        code, report, calls, out, lock = self.run_main(witness_error=RuntimeError("synthetic witness failure"),
                                                       restored_error=RuntimeError("synthetic rebuild failure"))
        self.assertEqual(code, 1)
        self.assertIsNotNone(report, "pin runner: the report is written after a failed rebuild")
        self.assertEqual(report["verdict"], "FAIL")
        self.assertEqual(report["finalArtifacts"], {"worker": self.MUTANT},
                         "pin runner: the artefacts a failed rebuild left behind are recorded")
        self.assertIs(report["finalArtifactsMatchBaseline"], False)
        self.assertIn("synthetic rebuild failure", report["restorationOrFinalCheckError"])
        self.assertFalse(lock.exists())

    def test_pin_an_interrupt_rebuilds_before_it_reports(self):
        code, report, calls, out, lock = self.run_main(witness_error=KeyboardInterrupt())
        self.assertEqual((code, report["verdict"]), (1, "INTERRUPTED"))
        self.assertIn(("build", "interrupted-restore-build-worker"), calls,
                      "pin runner: an interrupt still rebuilds the restored sources, so no mutant DLL is left")
        self.assertNotIn(("healthy", "restored"), calls, "pin runner: no regression run after an interrupt")
        self.assertTrue(report["restoredBuild"].startswith("REBUILT_AFTER_INTERRUPT"), report["restoredBuild"])
        self.assertEqual(report["finalArtifacts"], {"worker": self.HEALTHY})
        self.assertIs(report["finalArtifactsMatchBaseline"], True)

    def test_pin_a_failed_restore_refuses_the_rebuild_and_still_reports(self):
        code, report, calls, out, lock = self.run_main(witness_error=RuntimeError("synthetic witness failure"),
                                                       restore_error=RuntimeError("synthetic restore failure"))
        self.assertEqual(code, 1)
        self.assertIs(report["sourceBytesRestored"], False)
        self.assertTrue(report["restoredBuild"].startswith("REFUSED"), report["restoredBuild"])
        self.assertNotIn(("healthy", "restored"), calls, "pin runner: sources not restored are never rebuilt")
        self.assertEqual(report["finalArtifacts"], {"worker": self.MUTANT})
        self.assertIn("synthetic restore failure", report["sourceRestoreError"])
        self.assertFalse(lock.exists())

    def test_pin_a_report_that_cannot_be_written_goes_to_stdout(self):
        code, report, calls, out, lock = self.run_main(write_error=OSError("synthetic disk full"))
        self.assertEqual(code, 1)
        self.assertIn("REPORT_WRITE_FAILED OSError: synthetic disk full; the report follows", out)
        printed = out.split("REPORT_WRITE_FAILED", 1)[1]
        self.assertIn('"finalArtifacts"', printed, "pin runner: the unwritten report is printed whole")
        self.assertIn('"verdict": "FAIL"', printed, "pin runner: the printed report of a run that exits 1 does not say PASS")
        self.assertEqual(self.summary(out)["verdict"], "FAIL", "pin runner: the closing summary agrees with exit 1")
        self.assertFalse(lock.exists(), "pin runner: the lock is released after a failed report write")

    def test_pin_a_lock_that_cannot_be_removed_fails_every_verdict(self):
        # Codex's review of lane 1108-t, finding 2: the lock was released after the report was saved, so a run that exited 1
        # with its lock left behind saved and printed PASS. Released and recorded first, the three now agree.
        code, report, calls, out, lock = self.run_main(unlink_error=PermissionError("synthetic lock held"))
        self.assertEqual(code, 1, "pin runner: a lock left behind fails the run")
        self.assertIsNotNone(report, "pin runner: the report is still written")
        self.assertIn("LOCK_RELEASE_FAILED unlink: PermissionError: synthetic lock held", out)
        self.assertEqual((report["verdict"], report["lockReleased"]), ("FAIL", False),
                         "pin runner: the saved report records the lock left behind and does not say PASS")
        self.assertEqual(report["lockReleaseErrors"], ["unlink: PermissionError: synthetic lock held"])
        self.assertEqual((self.summary(out)["verdict"], self.summary(out)["lockReleased"]), ("FAIL", False),
                         "pin runner: the printed summary agrees with exit 1")


class HygieneRunnerExitPathTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.hygiene = load("run_agentbroker_hygiene_mutations")

    def scratch_root(self):
        scratch = tempfile.TemporaryDirectory(prefix="hygiene-exit-path-")
        self.addCleanup(scratch.cleanup)
        return Path(scratch.name)

    def stand_in(self, restored_error=None, start_error=None):
        class StandIn:
            groups = [("core", ("--hygiene-only",))]
            sources = []
            original = {}
            steps = []
            cleanup_errors = []
            mutation_attempted = True

            def __init__(self, *args):
                if start_error is not None:
                    raise start_error

            def restore(self):
                pass

            def healthy(self, phase):
                if phase == "restored" and restored_error is not None:
                    raise restored_error
                return {"artifacts": {"core": {}}, "groups": []}

            def witness(self, witness, healthy):
                return {"name": witness.name, "verdict": "FIRED"}
        return StandIn

    def run_main(self, runner_class, write_error=None):
        root = self.scratch_root()
        argv = ["run_agentbroker_hygiene_mutations.py", "--apply", "--case", self.hygiene.WITNESSES[0].name,
                "--output", "artifacts/hygiene-exit-path"]
        out = io.StringIO()
        with contextlib.ExitStack() as stack:
            stack.enter_context(patch.object(self.hygiene, "ROOT", root))
            stack.enter_context(patch.object(self.hygiene, "Runner", runner_class))
            stack.enter_context(patch.object(sys, "argv", argv))
            if write_error is not None:
                stack.enter_context(patch.object(Path, "write_text", side_effect=write_error))
            stack.enter_context(contextlib.redirect_stdout(out))
            code = self.hygiene.main()
        results = root / "artifacts" / "hygiene-exit-path" / "results.json"
        return code, (json.loads(results.read_text(encoding="utf-8")) if results.is_file() else None), out.getvalue()

    def test_hygiene_a_clean_run_reports_its_artefacts(self):
        # WITNESS for the fault cases below.
        code, report, out = self.run_main(self.stand_in())
        self.assertEqual((code, report["verdict"]), (0, "PASS"), out)
        self.assertIn("core", report["finalArtifacts"])

    def test_hygiene_a_failed_rebuild_still_records_the_artefacts(self):
        root = self.scratch_root()
        folder = root / self.hygiene.PROJECTS["core"][1]
        folder.mkdir(parents=True)
        names = list(self.hygiene.PROOF_FIELDS["core"][1].values())
        for name in names:
            (folder / name).write_bytes(("mutant:" + name).encode("ascii"))
        report = {}
        with patch.object(self.hygiene, "ROOT", root):
            ok = self.hygiene.cleanup_owned(self.stand_in(restored_error=RuntimeError("synthetic rebuild failure"))(),
                                            {"artifacts": {"core": {}}}, report)
        self.assertFalse(ok)
        self.assertIs(report["artifactsRestored"], False)
        self.assertIn("synthetic rebuild failure", report["artifactCleanupError"])
        self.assertEqual({name: identity["sha256"] for name, identity in report["finalArtifacts"]["core"].items()},
                         {name: hashlib.sha256(("mutant:" + name).encode("ascii")).hexdigest() for name in names},
                         "hygiene runner: the artefacts a failed rebuild left behind are recorded")

    def test_hygiene_a_report_that_cannot_be_written_goes_to_stdout(self):
        code, report, out = self.run_main(self.stand_in(), write_error=OSError("synthetic disk full"))
        self.assertEqual(code, 1)
        self.assertIn("REPORT_WRITE_FAILED OSError: synthetic disk full; the report follows", out)
        printed = out.split("REPORT_WRITE_FAILED", 1)[1]
        self.assertIn('"finalArtifacts"', printed, "hygiene runner: the unwritten report is printed whole")
        self.assertIn('"verdict": "FAIL"', printed, "hygiene runner: the printed report of a run that exits 1 does not say PASS")
        self.assertEqual(PinRunnerExitPathTests.summary(out)["verdict"], "FAIL",
                         "hygiene runner: the closing summary agrees with exit 1")

    def test_hygiene_a_runner_that_cannot_start_still_reports(self):
        code, report, out = self.run_main(self.stand_in(start_error=OSError("synthetic backup failure")))
        self.assertEqual(code, 1)
        self.assertIsNotNone(report, "hygiene runner: a run that could not start still writes its report")
        self.assertEqual(report["verdict"], "FAIL")
        self.assertIn("synthetic backup failure", report["error"])
        # Codex's review of lane 1108-t, finding 1: the selected witness's project is known before the Runner starts, so
        # its artefacts are recorded too; none exists under this scratch root, and each is recorded as missing, by name.
        project = self.hygiene.WITNESSES[0].project
        names = list(self.hygiene.PROOF_FIELDS[project][1].values())
        self.assertEqual(report.get("finalArtifacts"),
                         {project: {name: {"name": name, "state": "missing"} for name in names}},
                         "hygiene runner: a run whose Runner could not start records its artefacts, a missing one as missing")


if __name__ == "__main__":
    unittest.main()
