"""Exercise the source-IR verifier's own exit status and evidence on stale names."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import unittest


VERIFIER = Path(__file__).resolve().parents[1] / "tools" / "ShimejiConvert" / "verify-source-ir.ps1"


def run_verifier(script, scratch, *arguments):
    scratch.mkdir()
    env = dict(os.environ, TEMP=str(scratch), TMP=str(scratch),
               DESKTOP_AI_COMPANION_DATA_ROOT=str(scratch / "data"),
               DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT="1", MSBUILDDISABLENODEREUSE="1")
    proc = subprocess.run(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-File", str(script),
         "-ScratchRoot", str(scratch), *arguments], env=env,
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=600)
    output = proc.stdout.decode(errors="replace")
    reports = list(scratch.glob("source-ir-verify-*/results.json"))
    if len(reports) != 1:
        raise AssertionError(f"Source-IR verifier exited {proc.returncode} with {len(reports)} reports in {scratch}:\n{output}")
    return proc.returncode, output, json.loads(reports[0].read_text(encoding="utf-8-sig"))


@unittest.skipUnless(os.name == "nt", "the converter verifies Windows desktop output")
class SourceIrDispatchTests(unittest.TestCase):
    def test_build_free_inventory(self):
        with tempfile.TemporaryDirectory(prefix="sir-anchors-") as temp:
            root = Path(temp)
            scratch = root / "inventory"
            scratch.mkdir()
            env = dict(os.environ, TEMP=str(scratch), TMP=str(scratch))

            def inventory(script):
                proc = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-File",
                                       str(script), "-CheckAnchors"], env=env, stdout=subprocess.PIPE,
                                      stderr=subprocess.STDOUT, timeout=90)
                output = proc.stdout.decode(errors="replace")
                self.assertFalse(list(scratch.glob("source-ir-verify-*")), "inventory prepared a build snapshot")
                return proc.returncode, output

            code, output = inventory(VERIFIER)
            self.assertEqual(code, 0, output)
            summary, = re.findall(r"^SOURCE-IR ANCHORS PASS: [1-9]\d* mutation anchors and [1-9]\d* witness names$",
                                  output.replace("\r", ""), re.MULTILINE)
            code, output, prepared = run_verifier(VERIFIER, root / "prepare", "-PrepareOnly")
            self.assertEqual(code, 0, output)
            self.assertFalse(prepared["BuildExecuted"])
            script = Path(prepared["Snapshot"]) / "tools" / "ShimejiConvert" / VERIFIER.name
            source = VERIFIER.read_bytes()
            try:
                for old, stale, expected in (
                    (b"Old = 'RawValue = rawValue;'", b"Old = 'MISSING_OFFLINE_ANCHOR'",
                     "attribute-value matched 0 sites instead of one in ShimejiModel.cs"),
                    (b"Witness = 'expression-grammar-refusal'", b"Witness = 'missing-offline-witness'",
                     "witness 'missing-offline-witness' (tick-expression-refusal) registered 0 times in TickPackEmitterSelfTest.cs"),
                ):
                    self.assertEqual(source.count(old), 1, old)
                    script.write_bytes(source.replace(old, stale))
                    code, output = inventory(script)
                    self.assertNotEqual(code, 0, f"stale target {stale!r} passed: {output}")
                    self.assertIn(expected, " ".join(output.split()))
                    self.assertNotIn("SOURCE-IR ANCHORS PASS", output)
            finally:
                script.write_bytes(source)
            code, output = inventory(script)
            self.assertEqual(code, 0, output)
            self.assertEqual(output.splitlines().count(summary), 1)
            print(summary)

    def assert_refused(self, result, expected):
        code, output, report = result
        self.assertNotEqual(code, 0, output)
        self.assertIn("SOURCE-IR VERIFY FAIL", output)
        self.assertNotIn("SOURCE-IR VERIFY PASS", output)
        self.assertIn(expected, " ".join(output.split()))
        self.assertEqual(report["Status"], "fail")
        self.assertIn(expected, report["Error"])
        self.assertEqual(report["Results"], [])
        self.assertTrue(report["SourceBytesUnchanged"])

    def test_verifier_refuses_bad_dispatch_after_a_green_child(self):
        with tempfile.TemporaryDirectory(prefix="sir-") as temp:
            root = Path(temp)
            code, output, prepared = run_verifier(VERIFIER, root / "prepare", "-PrepareOnly")
            self.assertEqual(code, 0, output)
            script = Path(prepared["Snapshot"]) / "tools" / "ShimejiConvert" / VERIFIER.name
            source = VERIFIER.read_bytes()
            for name, expected, anchor, replacement in (
                ("baseline", "missing-baseline-case", b"$tickCaseNames = @(", b"$tickCaseNames = @('missing-baseline-case', "),
                ("witness", "missing-mutation-witness", b"Witness = 'expression-grammar-refusal'",
                 b"Witness = 'missing-mutation-witness'"),
                ("skip", "0 of 1 selected mutations fired", b"[void](Assert-SafePath $mutation.Path $snapshotRoot)",
                 b"continue # skip this otherwise valid selected mutation"),
            ):
                with self.subTest(name=name):
                    self.assertEqual(source.count(anchor), 1)
                    script.write_bytes(source.replace(anchor, replacement))
                    scratch = root / name
                    result = run_verifier(script, scratch, "-Mutate", "-Only", "tick-expression-refusal")
                    self.assert_refused(result, expected)
                    stdout, = scratch.glob("source-ir-verify-*/baseline-selftest.stdout.log")
                    self.assertIn("SELFTEST PASS", stdout.read_text(encoding="utf-8-sig").splitlines())

            # Both faulty anchors belong to unselected cases. The preflight must report all
            # of them before it builds or changes the snapshot.
            missing = b"Old = 'RawValue = rawValue;'"
            ambiguous = b"Old = 'Actions = actions;'"
            self.assertEqual(source.count(missing), 1)
            self.assertEqual(source.count(ambiguous), 1)
            script.write_bytes(source.replace(missing, b"Old = 'MISSING_ANCHOR_FOR_TEST'")
                               .replace(ambiguous, b"Old = 'public '"))
            scratch = root / "anchors"
            result = run_verifier(script, scratch, "-Mutate", "-Only", "tick-expression-refusal")
            self.assert_refused(result, "attribute-value matched 0 sites")
            self.assertRegex(result[2]["Error"], r"actions-source-attachment matched ([2-9]|[1-9]\d+) sites")
            self.assertEqual(len(result[2]["AnchorFailures"]), 2)
            self.assertFalse(list(scratch.glob("source-ir-verify-*/baseline-build.process.json")))

    def test_unknown_filter_rejected_alongside_known_filter(self):
        with tempfile.TemporaryDirectory(prefix="sir-") as temp:
            result = run_verifier(VERIFIER, Path(temp) / "mixed", "-Mutate", "-Only",
                                  "tick-expression-refusal,missing-mutation-name")
            self.assert_refused(result, "missing-mutation-name")


if __name__ == "__main__":
    if sys.argv[1:] == ["--check-anchors"]:
        unittest.main(argv=[sys.argv[0], "SourceIrDispatchTests.test_build_free_inventory"])
    else:
        unittest.main()
