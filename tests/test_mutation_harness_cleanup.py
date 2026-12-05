"""Run-directory retention and diagnostics for the AgentFlow and diagnostics harnesses."""
import contextlib
import io
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import types
import unittest
from unittest.mock import patch

from test_mutation_harness_lifecycle import load


class RunCleanupCases:
    def setUp(self):
        self.harness = load(self.harness_name)
        temporary = tempfile.TemporaryDirectory(prefix="harness-cleanup-")
        self.addCleanup(temporary.cleanup)
        self.outer = Path(temporary.name).resolve()
        self.stdout = io.StringIO()
        self.stderr = io.StringIO()

    def run_harness(self, verdict, *, marker=False, sibling=False, refuse_removal=False, populate=None):
        harness = self.harness

        def score(_):
            self.marker = Path(harness.RUN_TEMP)
            self.run_root = self.marker.parent
            self.assertEqual(self.run_root.parent, self.outer)
            self.assertTrue(self.marker.is_dir())
            if marker:
                (self.marker / "report.txt").write_bytes(b"case report")
            if sibling:
                child = self.run_root / "dp-md-synthetic"
                child.mkdir()
                (child / "evidence.txt").write_bytes(b"child evidence")
            if populate is not None:
                populate(self.marker, self.run_root)
            if isinstance(verdict, Exception):
                raise verdict
            return verdict

        def locked(path, *, ignore_errors=False, onerror=None):
            self.assertEqual(Path(path), self.run_root)
            if not ignore_errors:
                raise PermissionError("synthetic sharing violation")

        with contextlib.ExitStack() as stack:
            stack.enter_context(patch.dict(os.environ, {"TEMP": str(self.outer), "TMP": str(self.outer)}))
            stack.enter_context(patch.object(sys, "argv", [self.harness_name]))
            stack.enter_context(patch.object(harness, "journal_path", return_value=str(self.outer / "journal.json")))
            stack.enter_context(patch.object(harness, "utf8_stdio"))
            stack.enter_context(patch.object(subprocess, "Popen", side_effect=AssertionError("real child forbidden")))
            if self.harness_name == "mutate-agentflow":
                plan = types.SimpleNamespace(summary=lambda: "synthetic")
                stack.enter_context(patch.object(harness, "plan_arguments", return_value=plan))
            stack.enter_context(patch.object(harness, "score", side_effect=score))
            if refuse_removal:
                stack.enter_context(patch.object(harness.shutil, "rmtree", side_effect=locked))
            stack.enter_context(contextlib.redirect_stdout(self.stdout))
            stack.enter_context(contextlib.redirect_stderr(self.stderr))
            return harness.main()

    def assert_run_reported(self):
        self.assertTrue(any(line.endswith("kept for inspection: " + str(self.run_root))
                            for line in self.stdout.getvalue().splitlines()), self.stdout.getvalue())

    def test_clean_run_removes_markers_and_child_data(self):
        self.assertEqual(self.run_harness(0, marker=True, sibling=True), 0)
        self.assertFalse(self.run_root.exists())

    def test_empty_refusal_discards_run(self):
        self.assertEqual(self.run_harness(2), 2)
        self.assertFalse(self.run_root.exists())
        self.assertNotIn("kept for inspection:", self.stdout.getvalue())

    def test_marker_only_refusal_keeps_and_reports_run(self):
        self.assertEqual(self.run_harness(2, marker=True), 2)
        self.assert_run_reported()
        self.assertEqual((self.marker / "report.txt").read_bytes(), b"case report")

    def test_sibling_only_refusal_keeps_and_reports_run(self):
        self.assertEqual(self.run_harness(2, sibling=True), 2)
        self.assert_run_reported()
        self.assertEqual(list(self.marker.iterdir()), [])
        self.assertEqual((self.run_root / "dp-md-synthetic" / "evidence.txt").read_bytes(), b"child evidence")

    def test_score_exception_preserves_sibling_and_primary_error(self):
        failure = RuntimeError("synthetic score failure")
        with self.assertRaises(RuntimeError) as raised:
            self.run_harness(failure, sibling=True)
        self.assertIs(raised.exception, failure)
        self.assert_run_reported()
        self.assertEqual((self.run_root / "dp-md-synthetic" / "evidence.txt").read_bytes(), b"child evidence")

    def test_cleanup_passes_held_files_reports_each_and_preserves_verdict(self):
        candidates = {}
        held = {}
        unlink = os.unlink

        def populate(marker, root):
            child = root / "dp-md-synthetic"
            child.mkdir()
            for directory in (marker, child):
                for suffix in ("one", "two"):
                    file = directory / (directory.name + "-" + suffix)
                    file.write_text(file.name, encoding="utf-8")
                    candidates[file.name] = file
            disposable = root / "disposable"
            disposable.mkdir()
            (disposable / "ordinary.txt").write_bytes(b"free to remove")

        def block_first_in_each_directory(path, *args, **kwargs):
            # rmtree can use a basename and dir_fd, or a full path. All fixture names are unique.
            file = candidates.get(Path(path).name)
            if file is not None and held.setdefault(file.parent, file) == file:
                raise PermissionError("synthetic sharing violation")
            return unlink(path, *args, **kwargs)

        with patch.object(os, "unlink", side_effect=block_first_in_each_directory):
            self.assertEqual(self.run_harness(0, populate=populate), 0, "cleanup changed the primary verdict")
        self.assertEqual(len(held), 2, "cleanup stopped before visiting both directories")
        self.assertEqual(set(self.run_root.rglob("*")), set(held) | set(held.values()),
                         "only held files and their directories should remain")
        warnings = self.stderr.getvalue().splitlines()
        for file in held.values():
            self.assertEqual(file.read_text(encoding="utf-8"), file.name)
            entry_warnings = [line for line in warnings if line.startswith(f"SCRATCH CLEANUP FAILED: {file}: ")]
            self.assertEqual(len(entry_warnings), 1, warnings)
            self.assertIn("synthetic sharing violation", entry_warnings[0])

    def test_failed_clean_removal_reports_exact_run(self):
        self.assertEqual(self.run_harness(0, marker=True, refuse_removal=True), 0)
        self.assertEqual((self.marker / "report.txt").read_bytes(), b"case report")
        self.assertEqual(self.stderr.getvalue().splitlines(),
                         [f"SCRATCH CLEANUP FAILED: {self.run_root}: synthetic sharing violation"])


class DiagnosticsCleanupTests(RunCleanupCases, unittest.TestCase):
    harness_name = "mutate-diagnostics"


class AgentFlowCleanupTests(RunCleanupCases, unittest.TestCase):
    harness_name = "mutate-agentflow"


if __name__ == "__main__":
    unittest.main()
