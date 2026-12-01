"""Exercise the read-only anchor CLI on actual registrations and comment-only copies."""
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

import run_codex_tolerant_note_mutations as runner


class NoteAnchorTests(unittest.TestCase):
    def test_comment_markers_in_strings_are_preserved(self):
        label = "check https://example.test/x /* fixture */"
        for lead in (r'''var a = "quoted \" // text"; ''',
                     r'''var b = @"quote "" /* data */"; ''',
                     '''var c = """ // raw /* string */ """; ''',
                     """char d = '/'; /* a comment */ """):
            with self.subTest(lead=lead):
                self.assertTrue(runner.contains_failure_label(lead + "check(" + json.dumps(label) + ");", label))

    def test_public_check_rejects_retired_registrations(self):
        by_name = {item.name: item for item in runner.WITNESSES}

        def test_path(witness):
            family = runner.FAMILIES[witness.family]
            return Path(family.project).with_name(family.failure_file)

        runner_path = Path(runner.__file__).relative_to(runner.ROOT)
        paths = {runner_path}
        for item in runner.WITNESSES:
            paths.update((Path(item.source), test_path(item)))
        with tempfile.TemporaryDirectory(prefix="note-anchor-check-") as temp:
            root = Path(temp)
            for relative in paths:
                target = root / relative
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(runner.ROOT / relative, target)

            def check(expected):
                proc = subprocess.run([sys.executable, "-B", root / runner_path, "--check-anchors"],
                                      capture_output=True, text=True, timeout=40)
                lines = proc.stdout.splitlines()
                self.assertEqual(proc.returncode, int(bool(expected)), (lines, proc.stderr))
                self.assertEqual(lines[-1], f"{len(runner.WITNESSES)} witnesses, {len(expected)} stale")
                self.assertEqual({line.split()[1] for line in lines[:-1]}, expected)
                self.assertEqual(len(lines), len(expected) + 1)
                for line in lines[:-1]:
                    self.assertIn("missing failure label", line)
                    self.assertTrue(line.endswith(by_name[line.split()[1]].failure_label), line)

            check(set())
            pane = 'paneNoteRendering.Add(("codex-combined",'
            worker = (root / test_path(by_name["observer-start-match"])).read_text(encoding="utf-8-sig")
            loop = "        foreach (bool samePid in new[] { false, true })"
            start = worker.index(loop)
            end = worker.index("\n        }", start) + len("\n        }")
            loop = worker[start:end]
            literal = json.dumps(by_name["tray-notes-whole"].failure_label)
            cases = [
                ("notes-whole", pane, "// " + pane + "\n            " + pane.replace("codex-combined","codex-retired"),
                 {"notes-own-line","notes-whole"}),
                ("tray-notes-whole", literal, "/* " + literal + ' */ "retired tray label"', {"tray-notes-whole"}),
                ("observer-start-match", loop, "/*\n" + loop + "\n*/\n" + loop.replace("false, true", "false"),
                 {"observer-start-match"}),
            ]
            for name, old, new, expected in cases:
                with self.subTest(name=name):
                    path = root / test_path(by_name[name])
                    saved = path.read_bytes()
                    newline = "\r\n" if b"\r\n" in saved else "\n"
                    before = old.replace("\n", newline).encode()
                    after = new.replace("\n", newline).encode()
                    self.assertEqual(saved.count(before), 1)
                    path.write_bytes(saved.replace(before, after))
                    try:
                        check(expected)
                    finally:
                        path.write_bytes(saved)
            check(set())


if __name__ == "__main__":
    unittest.main()
