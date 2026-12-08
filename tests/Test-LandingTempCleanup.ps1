[CmdletBinding()]
param([string]$PythonExecutable = '')
$ErrorActionPreference = 'Stop'
if (-not $PythonExecutable) { $PythonExecutable = $env:TOOLBOX_PYTHON }
if (-not $PythonExecutable) { $PythonExecutable = 'python' }
$python = Get-Command -Name $PythonExecutable -CommandType Application -ErrorAction Stop | Select-Object -First 1
$fixture = @'
import contextlib
import io
import os
from pathlib import Path
import sys
import tempfile
from unittest.mock import Mock, patch

sys.path.insert(0, sys.argv[1])
import run_landing_python as driver


def has_contents(path, expected):
    return path.is_file() and path.read_bytes() == expected


def exercise(parent, mode):
    sibling = parent / 'sibling'
    sentinel = parent / 'sibling-owner.txt'
    run_root = None
    scan_attempts = []

    class JunctionOS:
        # Return actual DirEntry attributes from the two ordinary directories the driver may open.
        def __getattr__(self, name):
            return getattr(os, name)

        def scandir(self, directory):
            directory = Path(directory)
            scan_attempts.append(directory)
            if run_root is None or directory not in (run_root / 'b', run_root / 'b' / 'cache'):
                raise RuntimeError('fixture stopped an unexpected directory scan')
            return os.scandir(directory)

    def run_child(name, env):
        nonlocal run_root
        if name == driver.SUPERVISOR:
            link = Path(env['TEMP'])
            run_root = link.parent
            (link / 'cache').mkdir()
            (link / 'cache' / 'part.tmp').write_bytes(b'child output')
            (link / 'loose.tmp').touch()
            if mode == 'junction':
                sibling.mkdir()
                sentinel.write_bytes(b'keep')
                driver.make_junction(link / 'cache' / 'sibling-link', sibling, env)
            if mode == 'replaced-backing':
                backing = run_root / 'b'
                backing.rename(parent / 'original-backing')
                backing.mkdir()
                (backing / 'replacement-marker.txt').write_bytes(b'keep replacement')
            if mode == 'failed-child':
                raise RuntimeError('synthetic child failure')
        return 'fixture unit passed'

    stdout, stderr = io.StringIO(), io.StringIO()
    failure = None
    stop_descent = Mock(side_effect=RuntimeError('fixture stopped unexpected recursive cleanup'))
    guard = contextlib.nullcontext()
    if mode == 'junction':
        guard = patch.object(driver, 'os', JunctionOS())
    elif mode in ('replaced-backing', 'failed-child'):
        guard = patch.object(driver, 'remove_ordinary_contents', stop_descent)
    with guard, patch.dict(os.environ, TEMP=str(parent)), patch.object(driver, 'run_units', run_child), \
            patch.object(driver, 'check_catalog', return_value='fixture catalog passed'), \
            contextlib.redirect_stdout(stdout), contextlib.redirect_stderr(stderr):
        try:
            driver.main()
        except (OSError, RuntimeError) as error:
            failure = str(error)
    if run_root is None:
        raise RuntimeError('the landing child did not run: ' + str(failure))
    cleaned = 'PASS LANDING_JUNCTION_TEMP_CLEANUP' in stdout.getvalue().splitlines()
    backing = run_root / 'b'
    if mode == 'ordinary':
        if failure or not cleaned or os.path.lexists(run_root):
            raise RuntimeError('LANDING_TEMP_ORDINARY_LEFTOVERS: ' + str(failure))
    elif mode == 'junction':
        if (not failure or 'reparse point in landing TEMP backing' not in failure or cleaned
                or set(scan_attempts) != {backing, backing / 'cache'} or not sibling.is_dir() or any(sibling.iterdir())
                or not has_contents(sentinel, b'keep') or not has_contents(backing / 'loose.tmp', b'')
                or not has_contents(backing / 'cache' / 'part.tmp', b'child output')):
            raise RuntimeError('LANDING_TEMP_JUNCTION_TARGET_PRESERVED: ' + str(failure))
    elif mode == 'replaced-backing':
        if (not failure or 'landing TEMP backing identity changed during cleanup' not in failure or cleaned
                or stop_descent.call_count != 0 or not has_contents(backing / 'replacement-marker.txt', b'keep replacement')):
            raise RuntimeError('LANDING_TEMP_REPLACED_BACKING_PRESERVED: ' + str(failure))
    elif (failure != 'synthetic child failure' or cleaned or 'landing TEMP cleanup failed at' not in stderr.getvalue()
          or stop_descent.call_count != 0 or not has_contents(backing / 'cache' / 'part.tmp', b'child output')):
        raise RuntimeError('LANDING_TEMP_CHILD_FAILURE_PRESERVED: ' + str(failure)
                           + f' (recursive cleanup calls: {stop_descent.call_count})')


try:
    for mode in ('ordinary', 'junction', 'replaced-backing', 'failed-child'):
        with tempfile.TemporaryDirectory(prefix='landing-cleanup-') as folder:
            exercise(Path(folder).resolve(strict=True), mode)
except (OSError, RuntimeError) as error:
    print(error)
    sys.exit(1)
print('PASS LANDING_TEMP_CLEANUP_FIXTURE')
'@
$lines = @($fixture | & $python.Source -I -B -X utf8 - $PSScriptRoot)
if ($LASTEXITCODE -ne 0 -or $lines.Count -ne 1 -or $lines[0] -cne 'PASS LANDING_TEMP_CLEANUP_FIXTURE') {
    throw ('Landing TEMP fixture: ' + ($lines -join ' '))
}
Write-Output $lines[0]
