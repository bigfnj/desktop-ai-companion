"""Run synthetic fixture key supervisor mutations on disposable script copies.

List cases without starting any process. Pass --only NAME to grade one, or --apply for all.
Each selected test must pass on the original source and fail by name on its mutated copy.
"""
import argparse
from dataclasses import dataclass
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

TESTS = Path(__file__).resolve().parent
PS_HELPER = 'AgentBrokerLauncherFixtureKeys.ps1'
PS_TEST = 'Test-AgentBrokerLauncherAuditContracts.ps1'
PY_HELPER = 'fixture_key_supervisor.py'
PY_TEST = 'test_fixture_key_supervisor.py'
POWERSHELLS = ('powershell.exe', 'pwsh.exe')
PYTHON = ('python',)


@dataclass(frozen=True)
class Case:
    name: str
    runtimes: tuple[str, ...]
    old: str
    new: str
    witness: str


CASES = (
    Case('legacy-taskkill-status', POWERSHELLS, 'if ($LASTEXITCODE -ne 0)', 'if ($false)',
         'FIXTURE_LAUNCHER_LEGACY_STOP_REFUSED'),
    Case('completed-recovery-report', POWERSHELLS, 'FIXTURE_LAUNCHER_RECOVERED: benchmark',
         'FIXTURE_LAUNCHER_KEYS: benchmark', 'FIXTURE_LAUNCHER_RECOVERY_COMPLETE'),
    Case('unrelated-key-count', POWERSHELLS, 'NewUnrelated=$newUnrelated.Count;', 'NewUnrelated=0;',
         'FIXTURE_LAUNCHER_UNRELATED_COUNT'),
    Case('unrelated-owned-name-alias', POWERSHELLS, '$newUnrelated.ExceptWith($unregistered)', '# keep owned aliases',
         'FIXTURE_LAUNCHER_UNRELATED_COUNT'),
    Case('nonascii-work-root', POWERSHELLS, r"if ($full -cmatch '[^\x00-\x7F]')", 'if ($false)',
         'FIXTURE_LAUNCHER_NONASCII_REFUSED'),
    Case('unsupported-python-command', PYTHON, 'if names_fixture_suite(arguments):', 'if False:',
         'test_unrecognized_fixture_executable_or_dll_reports_gap_once'),
    Case('prepare-breadcrumbs', PYTHON, 'if operation == "prepare" and result.returncode == 0:', 'if False:',
         'test_forwarded_prepare_breadcrumbs_match_the_managed_output'),
    Case('python310-cleanup-notes', PYTHON, 'error.__notes__ = [*getattr(error, "__notes__", ()), detail]',
         'error.__notes__ = [detail]', 'test_cleanup_note_on_python_310_preserves_the_original_exception'),
)


def run_script(folder: Path, runtime: str, phase: str) -> subprocess.CompletedProcess:
    temp, data = folder / (phase + '-temp'), folder / (phase + '-data')
    temp.mkdir()
    data.mkdir()
    env = dict(os.environ, TEMP=str(temp), TMP=str(temp), DESKTOP_AI_COMPANION_DATA_ROOT=str(data),
               DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT='1', MSBUILDDISABLENODEREUSE='1',
               PYTHONDONTWRITEBYTECODE='1', PYTHONUTF8='1', PYTHONPATH=str(TESTS))
    if runtime == 'python':
        command = [sys.executable, '-B', str(folder / PY_TEST), '-v']
    else:
        if runtime == 'powershell.exe':
            env['PSModulePath'] = str(Path(os.environ['SystemRoot'], 'System32/WindowsPowerShell/v1.0/Modules'))
        # Capture the thrown exception once, independent of the edition's error rendering.
        command = [runtime, '-NoProfile', '-NonInteractive', '-Command',
                   f"try {{ & './{PS_TEST}' }} catch {{ [Console]::WriteLine('FAIL ' + $_.Exception.Message); exit 1 }}"]
    return subprocess.run(command, cwd=folder, env=env, stdin=subprocess.DEVNULL,
                          stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding='utf-8',
                          errors='replace', timeout=45, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))


def grade(case: Case, runtime: str) -> None:
    python = runtime == 'python'
    helper, driver = (PY_HELPER, PY_TEST) if python else (PS_HELPER, PS_TEST)
    with tempfile.TemporaryDirectory(prefix='agentbroker-fixture-mutation-') as private:
        folder = Path(private)
        source = folder / helper
        shutil.copyfile(TESTS / helper, source)
        shutil.copyfile(TESTS / driver, folder / driver)
        original = source.read_bytes()
        if original.count(case.old.encode()) != 1:
            raise ValueError(f'{case.name}: expected exactly one mutation anchor in {helper}')
        baseline = run_script(folder, runtime, 'baseline')
        healthy = (re.search(rf'(?m)^{case.witness} \(', baseline.stdout) and 'OK' in baseline.stdout.splitlines()
                   if python else baseline.stdout.splitlines().count('PASS ' + case.witness) == 1)
        if baseline.returncode != 0 or not healthy:
            raise RuntimeError(f'{case.name}: missing healthy {case.witness} in {runtime}\n{baseline.stdout}')
        source.write_bytes(original.replace(case.old.encode(), case.new.encode()))
        mutant = run_script(folder, runtime, 'mutated')
        if python:
            failures = re.findall(r'(?m)^(?:FAIL|ERROR): (\w+) \(', mutant.stdout)
            fired = failures == [case.witness] and 'FAILED (failures=1)' in mutant.stdout.splitlines()
        else:
            fired = re.findall(r'(?m)^FAIL (\w+):', mutant.stdout) == [case.witness]
        if mutant.returncode != 1 or not fired:
            raise RuntimeError(f'{case.name}: expected only {case.witness} in {runtime}\n{mutant.stdout}')
    print(f'FIRED {case.name} [{runtime}]: {case.witness}', flush=True)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    action = parser.add_mutually_exclusive_group()
    action.add_argument('--check', action='store_true', help='check every source anchor without running a case')
    action.add_argument('--apply', action='store_true', help='run every case on disposable copies')
    action.add_argument('--only', choices=[case.name for case in CASES], help='run one named case')
    options = parser.parse_args()
    if options.check:
        stale = []
        for case in CASES:
            helpers = {PY_HELPER if runtime == 'python' else PS_HELPER for runtime in case.runtimes}
            for helper in sorted(helpers):
                if (TESTS / helper).read_bytes().count(case.old.encode()) != 1:
                    stale.append(f'{helper}: {case.name}')
        for name in stale:
            print(f'STALE {name}')
        print(f'{len(CASES)} witnesses, {len(stale)} stale')
        if stale:
            raise SystemExit(1)
        return
    if not options.apply and not options.only:
        for case in CASES:
            print(case.name)
        return
    chosen = [case for case in CASES if options.apply or case.name == options.only]
    for case in chosen:
        for runtime in case.runtimes:
            grade(case, runtime)
    print(f'FIRED {len(chosen)}/{len(chosen)}')


if __name__ == '__main__':
    main()
