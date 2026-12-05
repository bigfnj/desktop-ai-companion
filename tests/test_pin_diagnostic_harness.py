"""Synthetic selection/baseline checks; never build or mutate product sources."""
from dataclasses import replace
import contextlib
import importlib.util
import io
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest
from unittest.mock import Mock, patch


class PinDiagnosticHarnessTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        path = Path(__file__).with_name('run_agentbroker_pin_diagnostic_mutations.py')
        spec = importlib.util.spec_from_file_location('synthetic_pin_harness', path)
        cls.harness = importlib.util.module_from_spec(spec)
        sys.modules[spec.name] = cls.harness
        spec.loader.exec_module(cls.harness)

    def runner(self, broken=None, empty=None):
        instance = object.__new__(self.harness.Runner)
        instance.build = lambda *args: None
        calls = []
        # A real existing run prints each check once, however many witnesses name it as their allowed failure (closure of
        # 1.10.3: three mcpcall envelope witnesses share MCP_CALL_ENVELOPE_BODY_OVER_LIMIT and two share
        # MCP_CALL_ENVELOPE_BODY_AT_LIMIT), so each distinct label passes exactly once here too.
        named = '\n'.join('PASS: ' + label for label in dict.fromkeys(
            label for witness in self.harness.WITNESSES
            for label in witness.allowed_existing_failures if witness.family == 'worker'))

        def test(family, label, args=(), **kwargs):
            calls.append((family, args))
            if args == broken:
                raise RuntimeError('synthetic unhealthy selected group')
            return {'assertions': 0 if args == empty else 1, 'output': named}

        instance.test = test
        return instance, calls

    def witness(self, name='synthetic'):
        return self.harness.Witness(name, 'runtime', 'worker', ('--metadata-only',), 'MetadataChecks.cs', ())

    def test_selected_group_is_green_before_any_mutation_and_deduplicated(self):
        runner, calls = self.runner()
        runner.healthy('baseline', ('worker',), (self.witness(), self.witness('same-group')))
        self.assertEqual(calls.count(('worker', ('--metadata-only',))), 1,
                         'run_agentbroker_pin_diagnostic_mutations.py: SELECTED_HEALTHY_GROUP_REQUIRED')

    def test_failing_selected_group_refuses_healthy_phase(self):
        runner, _ = self.runner(broken=('--metadata-only',))
        with self.assertRaisesRegex(RuntimeError, 'synthetic unhealthy selected group'):
            runner.healthy('baseline', ('worker',), (self.witness(),))

    def test_healthy_phase_explicitly_requests_600_seconds_only_for_unfiltered_worker(self):
        focused = self.witness()
        full = replace(focused, test_args=())
        groups = (focused, full, replace(full, family='desktop'))
        for phase in ('baseline', 'restored'):
            with self.subTest(phase=phase):
                runner, _ = self.runner()
                runner.test = Mock(wraps=runner.test)
                runner.healthy(phase, ('worker', 'desktop'), groups)
                exceptions = []
                for call in runner.test.call_args_list:
                    family, _, args = call.args
                    seconds = call.kwargs.get('timeout', 180)
                    if seconds != 180:
                        exceptions.append((family, args, seconds))
                self.assertEqual(exceptions, [('worker', (), 600)])

    def test_worker_existing_deadline_applies_to_healthy_and_named_failure_runs(self):
        runner = object.__new__(self.harness.Runner)
        runner.built_artifacts = {"worker": {}, "desktop": {}}
        suite = ("--existing-tests-only",)
        cases = [
            ("worker", suite, {"existing": True}, 360),
            ("desktop", suite, {"existing": True}, 180),
            ("worker", suite, {"named_failures": ("expected diagnostic",)}, 360),
            ("worker", suite, {"named_failures": ("expected diagnostic",), "timeout": 420}, 420),
            ("worker", ("--pin-diagnostics-only",), {"focused": True}, 180),
            ("worker", (), {"timeout": 600}, 600),
        ]
        with patch.object(self.harness, "artifact_snapshot", return_value={}):
            for family, args, options, expected in cases:
                with self.subTest(family=family, args=args, options=options):
                    runner.invoke = Mock(side_effect=RuntimeError("reached process deadline"))
                    with self.assertRaisesRegex(RuntimeError, "reached process deadline"):
                        runner.test(family, "test", args, **options)
                    seconds = runner.invoke.call_args.args[2]
                    self.assertEqual(seconds, expected, "run_agentbroker_pin_diagnostic_mutations.py selected the wrong suite deadline")

    def test_claude_reporting_rejects_a_different_scenario_assertion_in_the_same_file(self):
        witness = next(item for item in self.harness.WITNESSES if item.name == "claude-reporting")
        runner = object.__new__(self.harness.Runner)
        runner.built_artifacts = {"worker": {}}
        fail_at = None
        expected = {
            "unsupported-version": "Claude stale public version is refused with its specific compatibility diagnostic",
            "hash-mismatch": "Claude supported public version with an unverified full image hash is refused with its distinct reason",
            "mixed": "Claude mixed discovery retains its exactly pinned supported session and reports a stale peer in the same pass",
            "recovery": "Claude stale-version diagnostic clears when the same process becomes an exactly verified supported candidate",
            "bounded-snapshot": "Claude discovery diagnostics retain the sorted 128-process scan and an explicit incomplete-census note",
        }

        def invoke(label, args, deadline):
            scenario = args[-1]
            if scenario == "early-reject" and scenario != fail_at:
                return {"exitCode": 0, "output": "RESULT=PASS assertions=1"}
            reported = expected["unsupported-version"] if scenario == fail_at else expected[scenario]
            return {"exitCode": 1, "output": f"System.InvalidOperationException: {reported}\n{witness.failure_file}\nRESULT=FAIL"}

        runner.invoke = invoke
        with patch.object(self.harness, "artifact_snapshot", return_value={}):
            checks = runner.claude_reporting_checks(witness)
            self.assertEqual([row["scenario"] for row in checks],
                             ["early-reject", "unsupported-version", "hash-mismatch", "mixed", "recovery", "bounded-snapshot"])
            self.assertEqual(checks[0]["expectedOutcome"], "pass")
            for row in checks[1:]:
                self.assertTrue(row["expectedFailureCheck"])
                self.assertEqual(row["failedCheck"], row["expectedFailureCheck"])
            fail_at = "mixed"
            with self.assertRaisesRegex(RuntimeError, "PIN_INTENDED_ASSERTION_REQUIRED: claude-reporting-mixed"):
                runner.claude_reporting_checks(witness)
            fail_at = "early-reject"
            with self.assertRaisesRegex(RuntimeError, "required healthy or existing regression test failed"):
                runner.claude_reporting_checks(witness)

    def test_static_check_names_a_removed_failure_label_and_discloses_the_fixture_exception(self):
        complete = replace(self.witness(), failure_check="the synthetic named assertion")
        exception = self.witness("codex-adapter-capability-observation")
        for label, expected in ((complete.failure_check, 0), (None, 1), ("", 1), (" padded ", 1), ("two\nlines", 1), (42, 1)):
            candidate = replace(complete, failure_check=label)
            output = io.StringIO()
            with patch.object(self.harness, "WITNESSES", (candidate, exception)), \
                    patch.object(self.harness, "check_anchors", return_value=0) as anchors, \
                    patch.object(sys, "argv", ["synthetic", "--check"]), contextlib.redirect_stdout(output):
                self.assertEqual(self.harness.main(), expected)
            anchors.assert_called_once()
            self.assertIn("FILE_ONLY codex-adapter-capability-observation: DesktopAdapterException", output.getvalue())
            self.assertEqual("MISSING_FAILURE_CHECK synthetic:" in output.getvalue(), expected == 1)

    def test_apply_rejects_a_missing_label_before_touching_the_output(self):
        output = io.StringIO()
        candidate = self.witness()
        with patch.object(self.harness, "WITNESSES", (candidate,)), \
                patch.object(sys, "argv", ["synthetic", "--apply", "--case", candidate.name]), \
                patch.object(self.harness, "refuse_links", side_effect=AssertionError("accessed output before validation")), \
                contextlib.redirect_stdout(output):
            self.assertEqual(self.harness.main(), 1)
        self.assertIn("MISSING_FAILURE_CHECK synthetic:", output.getvalue())

    def test_a_new_named_label_invalidates_its_file_only_exception(self):
        witness = replace(self.witness("synthetic"), failure_check="newly named assertion")
        output = io.StringIO()
        with patch.object(self.harness, "FILE_ONLY_FAILURES", {witness.name: "generic exception"}), \
                contextlib.redirect_stdout(output):
            self.assertEqual(self.harness.check_failure_labels((witness,)), 1)
        self.assertEqual(output.getvalue().strip(), "STALE_FILE_ONLY_EXCEPTION synthetic: a named assertion is now provided")

    def test_disputed_label_preflight_refuses_apply_and_discloses_the_missing_evidence(self):
        witness = replace(self.witness(), failure_check_provenance="disputed_source_review")
        with contextlib.redirect_stdout(io.StringIO()) as output:
            self.assertEqual(self.harness.check_failure_labels((witness,)), 0)
            self.assertEqual(self.harness.check_failure_labels((witness,), applying=True), 1)
        self.assertEqual(output.getvalue().count("DISPUTED_FAILURE_CHECK synthetic:"), 2)

    def test_apply_prints_catalogue_and_selection_counts_and_persists_the_summary(self):
        named = replace(self.witness(), failure_check="first", failure_check_provenance="source_review")
        other = replace(named, name="unselected", failure_check_provenance="fixture_only")
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            output = io.StringIO()
            destination = root / "artifacts" / "pin-diagnostic-mutations-synthetic"
            args = ["synthetic", "--apply", "--case", named.name, "--output", str(destination)]
            with patch.object(self.harness, "WITNESSES", (named, other)), patch.object(self.harness, "ROOT", root), \
                    patch.object(sys, "argv", args), patch.object(self.harness, "Runner") as create, \
                    patch.object(self.harness, "finish_run", return_value=False), contextlib.redirect_stdout(output):
                runner = create.return_value
                runner.original = {}
                runner.built_artifacts = {"worker": {}}
                runner.witness.return_value = {"name": named.name, "verdict": "FIRED"}
                self.assertEqual(self.harness.main(), 0)
            report = json.loads((destination / "results.json").read_text(encoding="utf-8"))
            self.assertEqual(report["evidence"], "artifacts/pin-diagnostic-mutations-synthetic")
            initial, final = output.getvalue().split("\n", 1)
            self.assertEqual(json.loads(initial)["catalogueWithoutOriginalRun"], 2)
            self.assertEqual(json.loads(initial)["selectedWithoutOriginalRun"], 1)
            counts = json.loads(final)["failureEvidence"]
            self.assertEqual(counts, report["failureEvidence"])
            self.assertEqual(counts["remainingWithoutOriginalRun"], 0)
            self.assertEqual(counts["catalogueRemainingWithoutOriginalRun"], 1)
            self.assertEqual(report["catalogueFailureCheckProvenance"], {"synthetic": "source_review"})

    def test_empty_selected_group_refuses_healthy_phase(self):
        runner, _ = self.runner(empty=('--metadata-only',))
        with self.assertRaisesRegex(RuntimeError, 'proved no healthy assertions'):
            runner.healthy('restored', ('worker',), (self.witness(),))

    def test_held_lock_creates_no_evidence_and_starts_no_runner(self):
        with tempfile.TemporaryDirectory(prefix='pin-lock-fixture-', dir=Path(__file__).parent) as directory:
            root = Path(directory)
            artifacts = root / 'artifacts'
            artifacts.mkdir()
            lock = artifacts / '.pin-diagnostics-mutation.lock'
            lock.write_bytes(b'synthetic-existing-owner')
            evidence = artifacts / 'pin-diagnostic-mutations-locked'
            args = ['synthetic', '--apply', '--case', self.harness.WITNESSES[0].name, '--output', str(evidence)]
            with patch.object(self.harness, 'ROOT', root), patch.object(sys, 'argv', args), \
                    patch.object(self.harness, 'Runner') as launch:
                with self.assertRaises(FileExistsError):
                    self.harness.main()
                launch.assert_not_called()
            self.assertFalse(evidence.exists(), 'run_agentbroker_pin_diagnostic_mutations.py: LOCK_PRECEDES_EVIDENCE')
            self.assertEqual(lock.read_bytes(), b'synthetic-existing-owner')

    def test_evidence_collision_releases_only_the_new_lock(self):
        with tempfile.TemporaryDirectory(prefix='pin-lock-fixture-', dir=Path(__file__).parent) as directory:
            root = Path(directory)
            artifacts = root / 'artifacts'
            artifacts.mkdir()
            evidence = artifacts / 'pin-diagnostic-mutations-collision'
            evidence.mkdir()
            sentinel = evidence / 'sentinel.txt'
            sentinel.write_bytes(b'preserved')
            args = ['synthetic', '--apply', '--case', self.harness.WITNESSES[0].name, '--output', str(evidence)]
            # An alternate spelling of the same root must reach the evidence collision on any filesystem.
            root_alias = root / '..' / root.name
            with patch.object(self.harness, 'ROOT', root_alias), patch.object(sys, 'argv', args), \
                    patch.object(self.harness, 'Runner') as launch:
                with self.assertRaises(FileExistsError):
                    self.harness.main()
                launch.assert_not_called()
            self.assertFalse((artifacts / '.pin-diagnostics-mutation.lock').exists())
            self.assertEqual(sentinel.read_bytes(), b'preserved')

    def test_report_path_failure_releases_the_acquired_lock(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory).resolve()
            artifacts = root / "artifacts"
            lock_path = artifacts / ".pin-diagnostics-mutation.lock"
            evidence = artifacts / "pin-diagnostic-mutations-path-error"
            argv = ["synthetic", "--apply", "--case", self.harness.WITNESSES[0].name, "--output", str(evidence)]
            opened = []
            open_file = os.open

            def open_lock(path, flags):
                descriptor = open_file(path, flags)
                opened.append((descriptor, os.fstat(descriptor)))
                return descriptor

            try:
                with patch.object(self.harness, "ROOT", root), patch.object(sys, "argv", argv), \
                        patch.object(os, "open", side_effect=open_lock), patch.object(self.harness, "Runner") as launch, \
                        patch.object(Path, "relative_to", side_effect=ValueError("synthetic report path failure")), \
                        contextlib.redirect_stdout(io.StringIO()):
                    with self.assertRaisesRegex(ValueError, "synthetic report path failure"):
                        self.harness.main()
                launch.assert_not_called()
                self.assertEqual(len(opened), 1)
                self.assertFalse(lock_path.exists(), "report path failure left the acquired lock on disk")
                with self.assertRaises(OSError):
                    os.fstat(opened[0][0])
            finally:
                # A regression must not leave an open descriptor that masks the assertion during fixture cleanup.
                if opened:
                    descriptor, identity = opened[0]
                    with contextlib.suppress(OSError):
                        if os.path.samestat(identity, os.fstat(descriptor)):
                            os.close(descriptor)


class PinArtifactWitnessTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        path = Path(__file__).with_name('run_agentbroker_pin_diagnostic_mutations.py')
        spec = importlib.util.spec_from_file_location('synthetic_pin_artifact_harness', path)
        cls.harness = importlib.util.module_from_spec(spec)
        sys.modules[spec.name] = cls.harness
        spec.loader.exec_module(cls.harness)

    def setUp(self):
        scratch = tempfile.TemporaryDirectory(prefix='pin-artifact-fixture-', dir=Path(__file__).parent)
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.assembly = self.root / 'worker' / 'AgentBroker.Worker.Tests.dll'
        self.assembly.parent.mkdir()
        for name in (self.assembly.name, *self.harness.ARTIFACT_NAMES['worker']):
            path = self.assembly.parent / name
            path.write_bytes(('before:' + name).encode('ascii'))
            stamp = time.time_ns() - 5_000_000_000
            os.utime(path, ns=(stamp, stamp))
        for attribute, value in (('ROOT', self.root), ('ASSEMBLIES', {'worker': self.assembly})):
            replacement = patch.object(self.harness, attribute, value)
            replacement.start()
            self.addCleanup(replacement.stop)
        self.runner = object.__new__(self.harness.Runner)
        self.runner.owned_current = {}
        self.runner.built_artifacts = {}
        self.runner.steps = []
        self.calls = []

    def install_fake_sdk(self, mode='all', test_mutation=False, failure_output=None):
        def invoke(label, args, timeout):
            self.calls.append((label, args))
            if args[1] == 'build':
                names = (self.assembly.name, *self.harness.ARTIFACT_NAMES['worker']) if mode == 'all' else (
                    ('AgentBroker.Worker.Tests.dll',) if mode == 'test-only' else ())
                for name in names:
                    path = self.assembly.parent / name
                    previous = path.stat().st_mtime_ns
                    path.write_bytes((label + ':' + name).encode('ascii'))
                    stamp = max(time.time_ns(), previous + 100_000)
                    os.utime(path, ns=(stamp, stamp))
            if args[1].endswith('.dll') and test_mutation:
                (self.assembly.parent / 'AgentBroker.Worker.dll').write_bytes(b'changed-during-test')
            entry = {'exitCode': 1 if args[1].endswith('.dll') and failure_output else 0,
                     'output': failure_output or 'RESULT=PASS assertions=1\n'}
            self.runner.steps.append(entry)
            return entry
        self.runner.invoke = invoke

    def test_success_exit_cannot_claim_stale_artifacts_were_built(self):
        self.install_fake_sdk('none')
        with self.assertRaisesRegex(RuntimeError, 'PIN_ARTIFACT_NOT_REBUILT',
                                   msg='run_agentbroker_pin_diagnostic_mutations.py: PIN_BUILD_ARTIFACT_REBUILD_REQUIRED'):
            self.runner.build('worker', 'synthetic-stale')

    def test_dependency_must_rebuild_when_test_assembly_does(self):
        self.install_fake_sdk('test-only')
        with self.assertRaisesRegex(RuntimeError, 'PIN_ARTIFACT_NOT_REBUILT: AgentBroker.Worker.dll',
                                   msg='run_agentbroker_pin_diagnostic_mutations.py: PIN_DEPENDENCY_REBUILD_REQUIRED'):
            self.runner.build('worker', 'synthetic-dependency-stale')

    def test_real_build_caller_records_and_executes_the_same_artifacts(self):
        self.install_fake_sdk()
        self.runner.build('worker', 'synthetic-fresh')
        self.assertIn('--no-incremental', self.calls[-1][1])
        proof = self.runner.steps[-1]['artifactBuildProof']['after']
        result = self.runner.test('worker', 'synthetic-test', ())
        self.assertEqual(result['executedArtifactProof'], proof,
                         'run_agentbroker_pin_diagnostic_mutations.py: PIN_EXECUTION_BINDS_BUILD')
        self.assertEqual(len(proof), 1 + len(self.harness.ARTIFACT_NAMES['worker']))

    def test_overdue_full_worker_stops_at_healthy_and_mutated_deadlines(self):
        self.install_fake_sdk()
        self.runner.build('worker', 'synthetic-build')
        del self.runner.invoke  # Use the real process launcher with just its child replaced.
        self.runner.serial = 0
        self.runner.evidence = self.root
        full = self.harness.Witness('synthetic', 'runtime', 'worker', (), 'Fixture.cs', ())
        child = Mock(pid=1234)

        def finish_after_601_seconds(timeout=None):
            if timeout is None or timeout >= 601:
                self.fail('run_agentbroker_pin_diagnostic_mutations.py: the 601-second child reached completion')
            raise subprocess.TimeoutExpired('synthetic-worker', timeout)

        child.wait.side_effect = finish_after_601_seconds
        with patch.object(self.harness, 'WRAPPER', self.root / 'wrapper.ps1'), \
                patch.object(subprocess, 'Popen', return_value=child), \
                patch.object(self.runner, 'stop_owned_tree') as stop:
            for phase, expected in (('healthy', 600), ('mutated', 180)):
                with self.subTest(phase=phase):
                    stop.reset_mock()
                    with self.assertRaises(subprocess.TimeoutExpired) as expired:
                        if phase == 'healthy':
                            self.runner.healthy('baseline', (), (full,))
                        else:
                            self.runner.test('worker', 'synthetic-mutated', (), failure_file='Fixture.cs')
                    self.assertEqual(expired.exception.timeout, expected)
                    stop.assert_called_once_with(child)
                    self.assertTrue(self.runner.steps[-1]['interrupted'])

    def test_changed_artifacts_refuse_before_test_launch(self):
        self.install_fake_sdk()
        self.runner.build('worker', 'synthetic-fresh')
        (self.assembly.parent / 'AgentBroker.Worker.dll').write_bytes(b'foreign-change')
        before_calls = len(self.calls)
        with self.assertRaisesRegex(RuntimeError, 'PIN_EXECUTION_ARTIFACTS_DIFFER_FROM_BUILD',
                                   msg='run_agentbroker_pin_diagnostic_mutations.py: PIN_EXECUTION_BUILD_MATCH_REQUIRED'):
            self.runner.test('worker', 'synthetic-test', ())
        self.assertEqual(len(self.calls), before_calls)

    def test_artifact_change_during_test_refuses_its_result(self):
        self.install_fake_sdk(test_mutation=True)
        self.runner.build('worker', 'synthetic-fresh')
        with self.assertRaisesRegex(RuntimeError, 'PIN_EXECUTION_ARTIFACTS_CHANGED_DURING_TEST',
                                   msg='run_agentbroker_pin_diagnostic_mutations.py: PIN_EXECUTION_ARTIFACT_STABILITY_REQUIRED'):
            self.runner.test('worker', 'synthetic-test', ())

    def test_restored_phase_build_and_execution_need_fresh_proof(self):
        self.install_fake_sdk()
        self.runner.build('worker', 'baseline-build')
        baseline = self.runner.built_artifacts['worker']
        self.runner.test('worker', 'baseline-test', ())
        self.runner.build('worker', 'restored-build')
        restored = self.runner.built_artifacts['worker']
        self.runner.test('worker', 'restored-test', ())
        self.assertTrue(all(restored[name]['mtimeNs'] > baseline[name]['mtimeNs'] for name in baseline),
                        'run_agentbroker_pin_diagnostic_mutations.py: PIN_RESTORED_BUILD_PROOF_REQUIRED')
        self.assertEqual(sum('artifactBuildProof' in step for step in self.runner.steps), 2)
        self.assertEqual(sum('executedArtifactProof' in step for step in self.runner.steps), 2)

    def test_representative_mutation_requires_its_intended_assertion(self):
        self.install_fake_sdk()
        self.runner.build('worker', 'synthetic-fresh')
        wrong = 'System.IO.IOException: unrelated error\nCodexPinDiagnosticChecks.cs\nRESULT=FAIL\n'
        self.install_fake_sdk(failure_output=wrong)
        with self.assertRaisesRegex(RuntimeError, 'PIN_INTENDED_ASSERTION_REQUIRED',
                                   msg='run_agentbroker_pin_diagnostic_mutations.py: PIN_INTENDED_ASSERTION_MUST_MATCH'):
            self.runner.test('worker', 'synthetic-wrong-failure', (), failure_file='CodexPinDiagnosticChecks.cs', failure_check='expected check')
        right = 'System.InvalidOperationException: expected check\nCodexPinDiagnosticChecks.cs\nRESULT=FAIL\n'
        self.install_fake_sdk(failure_output=right)
        result = self.runner.test('worker', 'synthetic-right-failure', (), failure_file='CodexPinDiagnosticChecks.cs', failure_check='expected check')
        self.assertEqual(result['failedCheck'], 'expected check')

    def test_mutation_requires_changed_dependency_hash_even_with_fresh_timestamps(self):
        relative = 'tools/AgentBroker.Worker/synthetic-input.txt'
        source = self.root / relative
        source.parent.mkdir(parents=True)
        source.write_bytes(b'before')
        self.runner.original = {relative: b'before'}

        def mutate(witness):
            source.write_bytes(b'after')

        def fresh_unchanged_build(family, label):
            for name in (self.assembly.name, *self.harness.ARTIFACT_NAMES['worker']):
                path = self.assembly.parent / name
                stamp = max(time.time_ns(), path.stat().st_mtime_ns + 100_000)
                os.utime(path, ns=(stamp, stamp))
            self.runner.built_artifacts[family] = self.harness.artifact_snapshot(family)

        self.runner.mutate = mutate
        self.runner.build = fresh_unchanged_build
        self.runner.restore = lambda: source.write_bytes(b'before')
        self.runner.test = Mock(return_value={'exitCode': 1, 'expectedOutcome': 'new_test_failed', 'assertions': 1})
        witness = self.harness.Witness('synthetic', 'codex', 'worker', (), 'FakeChecks.cs', ())
        with patch.object(self.harness, 'SOURCES', {'codex': relative}):
            with self.assertRaisesRegex(RuntimeError, 'PIN_MUTATED_DEPENDENCY_UNCHANGED',
                                       msg='run_agentbroker_pin_diagnostic_mutations.py: PIN_MUTATED_DEPENDENCY_HASH_REQUIRED'):
                self.runner.witness(witness, self.harness.artifact_snapshot(witness.family))
        self.runner.test.assert_not_called()
        self.assertEqual(source.read_bytes(), b'before')

    def test_noop_after_changed_row_compares_to_healthy_family_build(self):
        relative = "tools/AgentBroker.Worker/synthetic-input.txt"
        source = self.root / relative
        source.parent.mkdir(parents=True)
        source.write_bytes(b"hello")
        self.runner.original = {relative: b"hello"}
        self.runner.owned_current = dict(self.runner.original)
        self.install_fake_sdk()
        self.runner.build("worker", "healthy")
        baseline = self.harness.artifact_snapshot("worker")
        self.runner.test = Mock(side_effect=[
            {"exitCode": 1, "expectedOutcome": "new_test_failed"},
            {"exitCode": 0, "assertions": 1},
            {"exitCode": 1, "expectedOutcome": "new_test_failed"},
            {"exitCode": 0, "assertions": 1},
        ])
        first = self.harness.Witness("changed", "codex", "worker", (), "SyntheticChecks.cs", (("hello", "world"),))
        second = replace(first, name="noop", replacements=(("hello", "hello "),))
        build = self.runner.build

        def synthetic_build(family, label):
            # Both rows rebuild the stand-in. The second source edit emits exactly the healthy bytes.
            build(family, "healthy" if label == "noop-build" else label)

        self.runner.build = synthetic_build
        with patch.object(self.harness, "SOURCES", {"codex": relative}):
            result = self.runner.witness(first, baseline)
            self.assertEqual(result["verdict"], "FIRED")
            proof = result["mutatedDependencyProof"]
            self.assertNotEqual(proof["before"]["sha256"], proof["after"]["sha256"])
            with self.assertRaisesRegex(RuntimeError, "PIN_MUTATED_DEPENDENCY_UNCHANGED",
                                        msg="PIN_NOOP_AFTER_CHANGED_ROW_REQUIRES_HEALTHY_BASELINE"):
                self.runner.witness(second, baseline)
        self.assertEqual(self.runner.test.call_count, 2)
        self.assertEqual(source.read_bytes(), b"hello")
        print("PASS PIN_NOOP_AFTER_CHANGED_ROW_REQUIRES_HEALTHY_BASELINE", flush=True)

    def test_completed_file_only_result_keeps_its_reason_and_has_its_own_verdict(self):
        relative = "tools/AgentBroker.Worker/synthetic-input.txt"
        source = self.root / relative
        source.parent.mkdir(parents=True)
        source.write_bytes(b"hello")
        self.runner.original = {relative: b"hello"}
        self.runner.owned_current = dict(self.runner.original)
        self.install_fake_sdk()
        candidate = self.harness.Witness("synthetic-file", "codex", "worker", (), "SyntheticChecks.cs", (("hello", "world"),))
        self.runner.test = Mock(side_effect=[{"exitCode": 1, "expectedOutcome": "new_test_failed"},
                                             {"exitCode": 0, "assertions": 7}])
        reason = "synthetic wait timed out before the assertion"
        with patch.object(self.harness, "SOURCES", {"codex": relative}), \
                patch.object(self.harness, "FILE_ONLY_FAILURES", {candidate.name: reason}):
            row = self.runner.witness(candidate, self.harness.artifact_snapshot(candidate.family))
        self.assertEqual(row["verdict"], "FILE_ONLY")
        self.assertEqual(row["assertionOutcome"], "not_graded")
        self.assertEqual(row["unnamedFailureReason"], reason)
        self.assertEqual(source.read_bytes(), b"hello")
        observed = replace(candidate, name="named", failure_check="known", failure_check_provenance="source_review")
        unrun = replace(observed, name="unrun", failure_check_provenance="fixture_only")
        counts = self.harness.failure_evidence_summary((candidate, observed, unrun), [row, {"name": "named", "verdict": "FIRED"}])
        self.assertEqual(counts["fileOnly"], 1)
        self.assertEqual(counts["fired"], 1)
        self.assertEqual(counts["selectedWithoutOriginalRun"], 2)
        self.assertEqual(counts["remainingWithoutOriginalRun"], 1)


if __name__ == '__main__':
    unittest.main()
