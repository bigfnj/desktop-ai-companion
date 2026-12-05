"""Fixture cleanup after a timed-out mutation run, with synthetic subprocesses only."""
from contextlib import ExitStack, redirect_stderr, redirect_stdout
import io
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import Mock, patch

import fixture_key_supervisor as supervisor
import run_agentbroker_hygiene_mutations as hygiene
import run_agentbroker_pin_diagnostic_mutations as pin


class FixtureKeySupervisorTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.repository = Path(temporary.name).resolve()
        data, temp = self.repository / 'data', self.repository / 'temp'
        data.mkdir()
        temp.mkdir()
        self.contexts = ExitStack()
        self.addCleanup(self.contexts.close)
        self.contexts.enter_context(patch.dict(os.environ, {
            'DESKTOP_AI_COMPANION_DATA_ROOT': str(data), 'TEMP': str(temp), 'TMP': str(temp),
            'DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT': '1', 'MSBUILDDISABLENODEREUSE': '1',
        }))
        # Select the Windows launch path without changing the host's filesystem semantics.
        self.contexts.enter_context(patch.object(supervisor, 'os', Mock(name='os', wraps=os, environ=os.environ)))
        supervisor.os.name = 'nt'
        suite = 'AgentBroker.Worker.Tests'
        assembly = Path('tests', suite, 'bin', 'Release', 'net10.0-windows', suite + '.dll')
        (self.repository / assembly.parent).mkdir(parents=True)
        self.arguments = ['dotnet', str(assembly)]
        self.waits = []
        self.calls = []
        self.exited = False
        self.cleanup_code = 0
        self.timeout = 7
        self.launch_command = None
        self.original = None
        self.journal = None
        self.contexts.enter_context(patch.object(subprocess, 'Popen', side_effect=self.start_process))
        self.contexts.enter_context(patch.object(subprocess, 'run', side_effect=self.run_tool))

    def start_process(self, command, **kwargs):
        self.assertIsNone(self.launch_command, 'Unexpected second test process')
        self.launch_command = command
        self.original = subprocess.TimeoutExpired(command, self.timeout)
        return Mock(pid=428, wait=self.wait_process, poll=lambda: 0 if self.exited else None)

    def wait_process(self, timeout):
        self.waits.append(timeout)
        if len(self.waits) == 1:
            raise self.original
        self.assertGreater(timeout, 0)
        self.assertLessEqual(timeout, 30, 'Reaping the direct process must be bounded')
        self.assertTrue(self.exited)
        return 0

    def run_tool(self, command, **options):
        if command[0].lower() in ('taskkill', 'taskkill.exe'):
            self.assertEqual(command[1:], ['/PID', '428', '/T', '/F'])
            self.assertGreater(options['timeout'], 0)
            self.assertLessEqual(options['timeout'], 30)
            self.calls.append('taskkill')
            # A wrapper can exit even when taskkill reports it failed to kill the tree.
            self.exited = True
            return subprocess.CompletedProcess(command, self.cleanup_code)
        self.assertEqual(command[-2], '--fixture-key-supervisor', 'Unexpected external command')
        operation = command[-1]
        self.calls.append(operation)
        journal = Path(options['env'][supervisor.RUN_VARIABLE])
        if operation == 'prepare':
            self.journal = journal
            journal.write_bytes(b'synthetic intent')
        elif operation == 'finish':
            self.assertEqual(journal, self.journal)
            journal.unlink()
        else:
            self.fail(f'Unexpected supervisor operation {operation}')
        output = (f'WITNESS: synthetic baseline\nFIXTURE_KEY_RUN={journal}\n'
                  f'FIXTURE_KEY_FINISH=synthetic finish\nFIXTURE_KEY_PREVIOUS_RUN=prior.jsonl\n') if operation == 'prepare' else 'synthetic fixture report'
        return subprocess.CompletedProcess(command, 0, stdout=output.encode())

    def run_harness(self, module):
        # The runners' constructors back up the real source tree for mutation. Their
        # invocation paths only require an evidence folder, step counter and step list.
        runner = module.Runner.__new__(module.Runner)
        runner.evidence, runner.serial, runner.steps = self.repository, 0, []
        self.contexts.enter_context(patch.object(module, 'ROOT', self.repository))
        if module is pin:
            self.contexts.enter_context(patch.object(pin, 'WRAPPER', self.repository / 'synthetic-wrapper.ps1'))
            invoke = runner.invoke
        else:
            invoke = runner.run
        with self.assertRaises(subprocess.TimeoutExpired) as error:
            invoke('synthetic', self.arguments, self.timeout)
        self.assertIs(error.exception, self.original, 'Cleanup replaced the original timeout')
        self.assertEqual(error.exception.cmd, self.launch_command)
        self.assertEqual(error.exception.timeout, self.timeout)

    def test_unrecognized_fixture_executable_or_dll_reports_gap_once(self):
        for command in (['AgentBroker.Worker.Tests.exe'], ['dotnet', Path('Debug/AgentBroker.Network.Tests.dll')],
                        ['dotnet', 'exec', 'AgEnTbRoKeR.Worker.Tests.DLL'],
                        ['dotnet', 'run', '--project=tests/AgentBroker.Network.Tests'],
                        ['dotnet', 'test', 'AgentBroker.Worker.Tests.csproj']):
            with redirect_stderr(io.StringIO()) as messages:
                fixture = supervisor.FixtureKeyRun(self.repository, command)
            self.assertIsNone(fixture.assembly)
            self.assertEqual(messages.getvalue().count('FIXTURE_KEY_REGISTRATION_GAP:'), 1, command)
        with redirect_stderr(io.StringIO()) as messages:
            supervisor.FixtureKeyRun(self.repository, ['dotnet', 'build', 'AgentBroker.Worker.Tests.csproj'])
        self.assertEqual(messages.getvalue(), '')

    def test_forwarded_prepare_breadcrumbs_match_the_managed_output(self):
        with redirect_stdout(io.StringIO()) as stdout:
            self.run_harness(hygiene)
        lines = [line for line in stdout.getvalue().splitlines() if line.startswith('FIXTURE_KEY_')]
        self.assertEqual(lines, [f'FIXTURE_KEY_RUN={self.journal}', 'FIXTURE_KEY_FINISH=synthetic finish',
                                 'FIXTURE_KEY_PREVIOUS_RUN=prior.jsonl'])
        self.assertNotIn('WITNESS: synthetic baseline', stdout.getvalue())

    def test_cleanup_note_on_python_310_preserves_the_original_exception(self):
        class OlderTimeout(subprocess.TimeoutExpired):
            add_note = None

        failure = OlderTimeout('synthetic', 7)
        supervisor.add_cleanup_note(failure, 'first')
        supervisor.add_cleanup_note(failure, 'second')
        self.assertEqual(failure.__notes__, ['first', 'second'])
        self.assertEqual((failure.cmd, failure.timeout), ('synthetic', 7))

    def test_failed_tree_stop_retains_journal_after_wrapper_exits(self):
        self.cleanup_code = 1
        self.run_harness(pin)
        self.assertEqual(self.calls, ['prepare', 'taskkill'],
                         'FIXTURE_TREE_STOP_UNCONFIRMED: finalization after unsuccessful tree termination')
        self.assertEqual(self.journal.read_bytes(), b'synthetic intent')
        self.assertTrue(any(str(self.journal) in note for note in self.original.__notes__))

    def test_successful_tree_stop_and_reap_permit_finalization(self):
        self.run_harness(hygiene)
        self.assertEqual(self.calls, ['prepare', 'taskkill', 'finish'])
        self.assertEqual(len(self.waits), 2)
        self.assertFalse(self.journal.exists())

    def test_exited_root_skips_taskkill_and_retains_journal(self):
        self.exited = True
        self.run_harness(hygiene)
        self.assertEqual(self.calls, ['prepare'])
        self.assertEqual(self.journal.read_bytes(), b'synthetic intent')


if __name__ == '__main__':
    unittest.main()
