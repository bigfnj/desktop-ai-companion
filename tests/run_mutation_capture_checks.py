r"""Run mutation-infrastructure checks with checkout-local TEMP.

python -X utf8 tests/run_mutation_capture_checks.py
Most inputs are synthetic. On Windows the registry cleanup test creates its own
HKCU\Software\DesktopAICompanion-MutationFixture-<guid> tree. It requires permission to
create that tree and to read and delete its keys. It also requires working Windows registry
transactions to open and delete a key and commit the deletion. No product build, mutation
run, or live client input is performed.
"""

import argparse
import os
from pathlib import Path
import tempfile
import unittest
import uuid


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--skip-pin-diagnostics", action="store_true",
                        help="The offline dispatcher runs the pin diagnostic suite separately to check its witness.")
    args = parser.parse_args()
    tests = Path(__file__).resolve().parent
    scratch = tests / ("capture-checks-" + uuid.uuid4().hex)
    scratch.mkdir()
    os.environ["TEMP"] = str(scratch)
    os.environ["TMP"] = str(scratch)
    tempfile.tempdir = str(scratch)
    try:
        modules = [
            "test_mutation_process",
            "test_mutation_capture",
            "test_mutation_capture_harnesses",
            "test_mutation_baseline_reports",
            "test_mutation_caseplan",
            "test_codex_tolerant_note_anchors",
            "test_mutation_stale_artefacts",
            "test_mutation_diagnostics_driver",
            "test_mutation_runner_restore",
            "test_mutation_hardening_driver",
            "test_mutation_harness_lifecycle",
            "test_mutation_harness_cleanup",
            "test_mutation_registry_scratch",
            "test_mutation_powershell_desktop_lock",
            "test_pin_diagnostic_harness",
            "test_fixture_key_supervisor",
            "test_installer_witness_grading",
            "test_mutation_pattern_checks",
        ]
        if args.skip_pin_diagnostics:
            modules.remove("test_pin_diagnostic_harness")
        suite = unittest.defaultTestLoader.loadTestsFromNames(modules)
        result = unittest.TextTestRunner(verbosity=2).run(suite)
    finally:
        # An unexpected leftover is evidence. Do not recursively remove it.
        if not any(scratch.iterdir()):
            scratch.rmdir()
    print(f"MutationCaptureChecks={result.testsRun}; Failures={len(result.failures)}; "
          f"Errors={len(result.errors)}; Skipped={len(result.skipped)}", flush=True)
    raise SystemExit(0 if result.wasSuccessful() else 1)
