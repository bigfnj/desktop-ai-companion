"""Exercise the desktop-owning PowerShell launch sites with a console stand-in in a private session mutex namespace."""
from contextlib import ExitStack, contextmanager
import json
import multiprocessing
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
import uuid
from unittest.mock import patch

from mutation_desktop_lock import read_desktop_resources, session_mutex
from test_mutation_harness_lifecycle import _exit_owning_mutex, _keep_mutex_object, load


@contextmanager
def deny_new_mutex_handles(name):
    """Hold a unique kernel object whose empty DACL refuses another process's open."""
    import ctypes
    from ctypes import wintypes

    class SecurityAttributes(ctypes.Structure):
        _fields_ = [("length", wintypes.DWORD), ("descriptor", wintypes.LPVOID), ("inherit", wintypes.BOOL)]

    advapi = ctypes.WinDLL("advapi32", use_last_error=True)
    convert = advapi.ConvertStringSecurityDescriptorToSecurityDescriptorW
    convert.argtypes = (wintypes.LPCWSTR, wintypes.DWORD, ctypes.POINTER(wintypes.LPVOID), wintypes.LPVOID)
    convert.restype = wintypes.BOOL
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.LocalFree.argtypes = (wintypes.LPVOID,)
    kernel.LocalFree.restype = wintypes.LPVOID
    descriptor = wintypes.LPVOID()
    if not convert("D:P", 1, ctypes.byref(descriptor), None):
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        attributes = SecurityAttributes(ctypes.sizeof(SecurityAttributes), descriptor, False)
        with _keep_mutex_object(name, ctypes.byref(attributes)):
            yield
    finally:
        if kernel.LocalFree(descriptor):
            raise ctypes.WinError(ctypes.get_last_error())


TESTS = Path(__file__).resolve().parent
POWERSHELL_EDITIONS = ("powershell.exe", "pwsh")
MAP = "selftest-desktop-resources.json"
HELPER = "SelfTestDesktopResource.ps1"

STAND_IN = """
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
public class StandIn {
    public static int Main(string[] args) {
        if (args.Length != 1) return 2;
        var temp = Path.GetTempPath();
        using (var started = new StreamWriter(new FileStream(Path.Combine(temp, "started"),
                FileMode.Create, FileAccess.Write, FileShare.None))) {
            started.Write(args[0]);
            started.Flush();
            var budget = Stopwatch.StartNew();
            while (File.Exists(Path.Combine(temp, "hold"))) {
                if (budget.Elapsed.TotalSeconds > 15) return 3;
                Thread.Sleep(10);
            }
        }
        string marker = args[0].StartsWith("--module-selftest=")
            ? "dp-module-" + args[0].Substring("--module-selftest=".Length) + "-selftest.txt"
            : "dp-aibrain-selftest.txt";
        var lines = new System.Collections.Generic.List<string>();
        int wrapper = args[0] == "--aibrain-selftest" ? AIBRAIN_WRAPPER_FLOOR : 8;
        for (int i = 0; i < wrapper; i++) lines.Add("PASS: stand-in " + i);
        if (args[0] == "--aibrain-selftest") {
            for (int i = 0; i < AIBRAIN_ENGINE_FLOOR; i++) lines.Add("    PASS: stand-in engine " + i);
        }
        lines.Add("RESULT=PASS");
        File.WriteAllLines(Path.Combine(temp, marker), lines);
        return 0;
    }
}
"""


def aibrain_floors():
    """The wrapper and engine minima the launcher's own grader applies to --aibrain-selftest."""
    rows = re.findall(r"(?m)^[ ]+'--aibrain-selftest'\s*=\s*([1-9][0-9]*), ([1-9][0-9]*)(?:\s*#.*)?$",
                      (TESTS / "Invoke-SelfTests.ps1").read_text(encoding="utf-8"))
    if len(rows) != 1:
        raise AssertionError(f"Expected one --aibrain-selftest floor row in Invoke-SelfTests.ps1, found {len(rows)}")
    return int(rows[0][0]), int(rows[0][1])


def stand_in_source():
    # The stand-in's marker must pass the launcher's real grader, so its PASS counts follow the floor
    # table instead of copying it: a copy went red when 5b8fa4a9 raised the floors to the hosted counts.
    wrapper, engine = aibrain_floors()
    return STAND_IN.replace("AIBRAIN_WRAPPER_FLOOR", str(wrapper)).replace("AIBRAIN_ENGINE_FLOOR", str(engine))

# Exercise the launcher's own control flow against a console stand-in. Only the flag loop or
# module function is projected. The top-level setup and TEMP sweep never run.
PROBE = r"""
param([string]$Launcher, [string]$FlagName, [int]$TimeoutSeconds, [switch]$ObserveWait, [string]$StopFault)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$Flag = '--' + $FlagName
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($Launcher, [ref]$tokens, [ref]$errors)
if ($errors) { throw "Could not parse $Launcher" }
$imports = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.CommandAst] -and
    $n.InvocationOperator -eq 'Dot' -and $n.Extent.Text.Contains('SelfTestDesktopResource.ps1') }, $true))
if ($imports.Count -ne 1) { throw "Expected one desktop resource import in $Launcher" }
$warningPaths = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.AssignmentStatementAst] -and
    $n.Left.Extent.Text -ceq '$desktopResourceWarningDirectory' }, $true))
if ($warningPaths.Count -ne 1) { throw "Expected one run warning directory in $Launcher" }
$parts = @($imports[0], $warningPaths[0])
$autoLogDirectory = $false
$runTemp = $PSScriptRoot
$exe = Join-Path $PSScriptRoot 'stand-in.exe'
$module = $Flag.StartsWith('--module-selftest=')
if ($module) {
    foreach ($name in 'Get-ModuleTimeoutSeconds', 'Invoke-ModuleSelfTest') {
        $function = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name }, $true))
        if ($function.Count -ne 1) { throw "Expected one $name in $Launcher" }
        $parts += $function[0]
    }
    $Id = $FlagName.Substring('module-selftest='.Length)
    $ModuleTimeoutSeconds = @{}
    $moduleTimings = @{}
    $UseCiInheritedEnvironment = $false
    $script:ModuleIdsRun = New-Object 'System.Collections.Generic.List[string]'
    $realInputSkipPattern = '^SKIPPED: real input'
}
else {
    $floor = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $n.Name -ceq 'Get-HostSelfTestFloorFailure' }, $true))
    if ($floor.Count -ne 1) { throw "Expected one host marker grader in $Launcher" }
    $parts += $floor[0]
    $gradedCount = 0
    $ranMarkers = [Collections.Generic.List[string]]::new()
    $unconfirmedChild = $false
    $loop = @($ast.FindAll({ param($n) $n -is [Management.Automation.Language.ForEachStatementAst] -and
        $n.Condition.Extent.Text -eq '$SelfTestFlags.Keys' }, $true))
    if ($loop.Count -ne 1) { throw "Expected one self-test flag loop in $Launcher" }
    $parts += $loop[0]
    $ExecutablePath = $exe
    $SelfTestFlags = [ordered]@{ $Flag = 'dp-aibrain-selftest.txt' }
    $LogDirectory = $PSScriptRoot
    $FailurePrefix = 'SELFTEST-FAILURE: '
    $anyFailure = $false
}
$source = @($parts | Sort-Object { $_.Extent.StartOffset } | ForEach-Object { $_.Extent.Text })
if ($module) { $source += 'Invoke-ModuleSelfTest $Id' }
$site = Join-Path $PSScriptRoot 'call-site.ps1'
[IO.File]::WriteAllLines($site, [string[]]$source, (New-Object Text.UTF8Encoding($true)))
if ($StopFault) {
    # Exercise a live process that cannot be confirmed stopped, without leaving an actual orphan.
    function Start-Process {
        [CmdletBinding()]
        param($FilePath, $ArgumentList, [switch]$PassThru, [switch]$NoNewWindow, $WindowStyle,
              $RedirectStandardOutput, $RedirectStandardError)
        if ($RedirectStandardOutput) { [IO.File]::WriteAllText($RedirectStandardOutput, 'synthetic cleanup stdout tail') }
        if ($RedirectStandardError) { [IO.File]::WriteAllText($RedirectStandardError, 'synthetic cleanup stderr tail') }
        $fake = [pscustomobject]@{ Handle = 1; HasExited = $false }
        $fake | Add-Member ScriptMethod WaitForExit { param($Milliseconds) return $false }
        $fake | Add-Member ScriptMethod Kill { if ($StopFault -eq 'kill') { throw 'synthetic kill refusal' } }
        $fake | Add-Member ScriptMethod Dispose {}
        return $fake
    }
}
if ($ObserveWait) {
    # Put the witnesses at the real acquire and result check. A marker at script startup precedes both.
    $helper = Join-Path $PSScriptRoot 'SelfTestDesktopResource.ps1'
    $before = @(Select-String -LiteralPath $helper -SimpleMatch '$mutex = [System.Threading.Mutex]::new(')
    $after = @(Select-String -LiteralPath $helper -SimpleMatch 'if (-not $owned) { throw')
    if ($before.Count -ne 1 -or $after.Count -ne 1) { throw 'Cannot observe the desktop acquire and result check.' }
    $null = Set-PSBreakpoint -Script $helper -Line $before[0].LineNumber -Action {
        [IO.File]::WriteAllText((Join-Path $env:TEMP 'acquiring'), '')
    }
    $null = Set-PSBreakpoint -Script $helper -Line $after[0].LineNumber -Action {
        [IO.File]::WriteAllText((Join-Path $env:TEMP 'wait-returned'), '')
    }
}
[IO.File]::WriteAllText((Join-Path $PSScriptRoot 'ready'), 'ready')
try {
    $result = @(. $site)
    if ($module) {
        if ($result.Count -ne 1) { throw 'The module launcher must return one verdict.' }
        if ($StopFault -and ($result[0].Result -ne 'TIMEOUT' -or -not $script:ModuleIdsRun.Contains($Id))) {
            throw 'A started module must retain its timeout verdict and evidence after an unconfirmed stop.'
        }
        if ($result[0].Result -ne 'PASS') { throw ($result[0].Reasons -join ' / ') }
    }
    elseif ($anyFailure -or $result.Count) { throw ($result -join ' / ') }
    exit 0
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 7
}
"""


class DesktopResourceContractTests(unittest.TestCase):
    def test_committed_mutex_names_match_existing_checkouts(self):
        # A runner on the previous release holds these same Windows kernel objects.
        resources = read_desktop_resources(TESTS / MAP)
        self.assertEqual(resources["--aibrain-selftest"]["mutex"], r"Local\DesktopAICompanion.SelfTest.CtrlAltF24")
        self.assertEqual(resources["--module-selftest=blinkingled"]["mutex"], r"Local\DesktopAICompanion.SelfTest.ScrollLock")

    @unittest.skipUnless(os.name == "nt", "Both map readers are available on Windows.")
    def test_invalid_resource_maps_name_the_bad_entry_without_powershell_strict_mode(self):
        flag = "--module-selftest=blinkingled"
        good = {"mutex": r"Local\Test.DesktopResource", "realInputOnly": True}
        # Each case supplies the part of the error that identifies the offending input.
        cases = [
            ("empty", {}, "nonempty"), ("array", [{flag: good}], "nonempty"),
            ("key-case", {flag.upper(): good}, flag.upper()),
            ("invalid-flag", {"--bad flag": good}, "--bad flag"),
            ("renamed", {flag: {"name": good["mutex"], "realInputOnly": True}}, flag),
            ("field-case", {flag: {"Mutex": good["mutex"], "realInputOnly": True}}, flag),
            ("bad-entry", {flag: None}, flag), ("array-entry", {flag: [good]}, flag),
            ("not-local", {flag: dict(good, mutex="Global\\Test")}, flag),
            ("unnamed", {flag: dict(good, mutex="Local\\")}, flag),
            ("nested-name", {flag: dict(good, mutex="Local\\A\\B")}, flag),
            ("not-bool", {flag: dict(good, realInputOnly="false")}, flag),
        ]
        with tempfile.TemporaryDirectory(prefix="desktop-map-") as folder:
            root = Path(folder)
            shutil.copyfile(TESTS / HELPER, root / HELPER)
            for case, value, reason in cases:
                content = json.dumps(value)
                (root / (case + ".candidate")).write_text(content, encoding="utf-8")
                (root / MAP).write_text(content, encoding="utf-8")
                with self.subTest(reader="Python", case=case):
                    with self.assertRaises(ValueError) as refused:
                        read_desktop_resources(root / MAP)
                    self.assertIn(MAP, str(refused.exception))
                    self.assertIn(reason, str(refused.exception))
            (root / "valid.candidate").write_text(json.dumps({flag: good}), encoding="utf-8-sig")
            shutil.copyfile(root / "valid.candidate", root / MAP)
            self.assertEqual(read_desktop_resources(root / MAP), {flag: good})
            script = root / "read-maps.ps1"
            script.write_text("""
Set-StrictMode -Off
$ErrorActionPreference = 'Stop'
foreach ($candidate in Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.candidate') {
    [IO.File]::Copy($candidate.FullName, (Join-Path $PSScriptRoot 'selftest-desktop-resources.json'), $true)
    $errorText = ''
    try { . (Join-Path $PSScriptRoot 'SelfTestDesktopResource.ps1') } catch { $errorText = $_.Exception.Message }
    [pscustomobject]@{ Case = $candidate.BaseName; Error = $errorText } | ConvertTo-Json -Compress
}
""", encoding="utf-8")
            reader_errors = []
            for shell in POWERSHELL_EDITIONS:
                if shell == "pwsh" and not shutil.which(shell):
                    with self.subTest(shell=shell):
                        self.skipTest("PowerShell 7 is unavailable in this Windows session.")
                    continue
                result = subprocess.run([shell, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", str(script)],
                                        cwd=root, env=dict(os.environ, TEMP=folder, TMP=folder), capture_output=True,
                                        text=True, timeout=45, creationflags=subprocess.CREATE_NO_WINDOW)
                self.assertEqual(result.returncode, 0, result.stderr)
                outcomes = {row["Case"]: row["Error"] for row in map(json.loads, result.stdout.splitlines())}
                self.assertEqual(outcomes["valid"], "")
                for case, _, reason in cases:
                    error = outcomes.get(case, "<no row printed>")
                    if MAP not in error or reason.lower() not in error.lower():
                        reader_errors.append(f"{shell} {case}: expected {MAP} and {reason!r} in {error!r}")
            if reader_errors:
                self.fail("\n".join(reader_errors))

    def test_nested_desktop_timeout_has_no_mutation_verdict(self):
        harness = load("mutate-selftest-guards")
        harness.CHILD_ENV = dict(os.environ)
        flag = "--module-selftest=blinkingled"
        contention = ("blinkingled : expected PASS, got LAUNCHFAILED -- Timed out after 180s waiting for "
                      f"desktop resource Local\\Test.DesktopResource for {flag}.")
        def run(problem):
            output = subprocess.CompletedProcess([], 1, stdout=f"  PROBLEM: {problem}\n", stderr="")
            with patch.object(harness, "run_text", return_value=output):
                return harness.watched_selftest(harness.MODULE_SELFTESTS, None)

        report, reason, leak = run(contention)
        self.assertIsNone(report, "Desktop resource contention must not reach the mutation grader.")
        self.assertIn(contention, reason)
        self.assertIsNone(leak)
        self.assertNotIn(harness.MODULE_SELFTESTS, harness.BASELINE_SECONDS)
        for ordinary in (contention.replace("LAUNCHFAILED", "FAIL"), contention.replace(flag + ".", "--module-selftest=other."),
                         "blinkingled : expected PASS, got LAUNCHFAILED -- The executable could not start."):
            with self.subTest(problem=ordinary):
                report, code, leak = run(ordinary)
                self.assertEqual(harness.grade(report, code, "blinkingled : expected PASS")[0], "FIRED")
                self.assertIsNone(leak)


@unittest.skipUnless(os.name == "nt", "Desktop launchers share a Windows session mutex.")
class PowerShellDesktopResourceTests(unittest.TestCase):
    def test_ctrl_c_interrupts_the_contended_powershell_mutex_wait(self):
        from powershell_mutex_interrupt import interrupt_wait

        problems = []
        for shell in POWERSHELL_EDITIONS:
            if shell == "pwsh" and not shutil.which(shell):
                with self.subTest(shell=shell):
                    self.skipTest("PowerShell 7 is unavailable in this Windows session.")
                continue
            problem = interrupt_wait(shell, TESTS / HELPER)
            if problem:
                problems.append(problem)
        if problems:
            self.fail("\n".join(problems))

    def test_held_desktop_mutex_delays_powershell_launch_and_covers_the_child(self):
        with tempfile.TemporaryDirectory(prefix="fa82-") as folder:
            root = Path(folder, "run")
            root.mkdir()
            env = dict(os.environ, TEMP=str(root), TMP=str(root), DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT="0")
            resources = json.loads((TESTS / MAP).read_text(encoding="utf-8"))
            suffix = "." + uuid.uuid4().hex
            for entry in resources.values():
                entry["mutex"] += suffix
            (root / MAP).write_text(json.dumps(resources), encoding="utf-8")
            shutil.copyfile(TESTS / HELPER, root / HELPER)
            shutil.copyfile(TESTS / "mutation_desktop_lock.py", root / "mutation_desktop_lock.py")
            with patch.dict(sys.modules, {"mutation_desktop_lock": load("mutation_desktop_lock", root)}):
                harness = load("mutate-selftest-guards")
            harness.CHILD_ENV = env

            def mutex_name(flag):
                name = harness.desktop_resource(flag)
                self.assertEqual(name, resources[flag]["mutex"], "The Python launcher must read the renamed mutex.")
                return name

            (root / "probe.ps1").write_text(PROBE, encoding="utf-8")
            (root / "stand-in.cs").write_text(stand_in_source(), encoding="utf-8")
            build = subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                                    "Add-Type -Path ./stand-in.cs -OutputAssembly ./stand-in.exe -OutputType ConsoleApplication -ErrorAction Stop"],
                                   cwd=root, env=env, capture_output=True, text=True, timeout=45,
                                   creationflags=subprocess.CREATE_NO_WINDOW)
            self.assertEqual(build.returncode, 0, build.stderr)
            started, ready, hold = (root / key for key in ("started", "ready", "hold"))

            @contextmanager
            def contender(shell, launcher, flag, timeout, observe_wait=False, stop_fault=None):
                ready.unlink(missing_ok=True)
                started.unlink(missing_ok=True)
                args = [shell, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                        str(root / "probe.ps1"), str(TESTS / launcher), flag.removeprefix("--"), str(timeout)]
                if stop_fault:
                    args.extend(["-StopFault", stop_fault])
                if observe_wait:
                    for item in ("acquiring", "wait-returned"):
                        (root / item).unlink(missing_ok=True)
                    args.append("-ObserveWait")
                with (root / "probe.stdout").open("wb") as stdout, (root / "probe.stderr").open("wb") as stderr:
                    with subprocess.Popen(args, cwd=root, env=env, stdout=stdout, stderr=stderr,
                                          creationflags=subprocess.CREATE_NO_WINDOW) as proc:
                        try:
                            yield proc
                        finally:
                            hold.unlink(missing_ok=True)
                            if proc.poll() is None:
                                try:
                                    proc.wait(timeout=5)
                                except subprocess.TimeoutExpired:
                                    proc.kill()
                                    proc.wait(timeout=5)

            def diagnostic():
                return (root / "probe.stderr").read_text(encoding="utf-8", errors="replace")

            def finish(proc):
                proc.wait(timeout=25)
                return diagnostic()

            def wait_for(marker, proc):
                deadline = time.monotonic() + 12
                while not marker.exists() and proc.poll() is None and time.monotonic() < deadline:
                    time.sleep(0.02)
                if not marker.exists():
                    self.fail(f"{marker.name} missing, exit={proc.poll()}, stderr={diagnostic()}")

            def check_abandoned(shell, launcher, flag, name):
                directory = root if launcher == "Invoke-SelfTests.ps1" else root.with_name(root.name + "-warnings")
                log = directory / "desktop-resource-warnings.log"
                before = log.read_text(encoding="utf-8").splitlines() if log.exists() else []
                warning = f"Acquired abandoned desktop resource {name}. The previous owner's self-test child may still be running."
                with _keep_mutex_object(name):
                    owner = multiprocessing.get_context("spawn").Process(target=_exit_owning_mutex, args=(name,))
                    owner.start()
                    owner.join(10)
                    if owner.is_alive():
                        owner.terminate()
                        owner.join(5)
                    self.assertEqual(owner.exitcode, 0)
                    with contender(shell, launcher, flag, 5) as proc:
                        error = finish(proc)
                        self.assertEqual(proc.returncode, 0, error)
                        self.assertEqual(started.read_text(encoding="utf-8"), flag, "The abandoned owner must let the child run.")
                        self.assertEqual(error.splitlines().count(warning), 1, "Missing or repeated abandonment warning on stderr.")
                        self.assertTrue(log.is_file(), "Missing desktop resource warning log.")
                        self.assertEqual(log.read_text(encoding="utf-8").splitlines(), before + [warning])

            for shell in POWERSHELL_EDITIONS:
                if shell == "pwsh" and not shutil.which(shell):
                    with self.subTest(shell=shell):
                        self.skipTest("PowerShell 7 is unavailable in this Windows session.")
                    continue
                for launcher, flag in (("Invoke-SelfTests.ps1", "--aibrain-selftest"),
                                       ("Test-ModuleSelfTests.ps1", "--module-selftest=blinkingled")):
                    name = mutex_name(flag)
                    with session_mutex(name, 1) as owner:
                        self.assertTrue(owner)
                        with contender(shell, launcher, flag, 1) as proc:
                            wait_for(ready, proc)
                            deadline = time.monotonic() + 20
                            while proc.poll() is None and not started.exists() and time.monotonic() < deadline:
                                time.sleep(0.02)
                            self.assertFalse(started.exists(), f"{launcher} launched its child while Python held {flag}")
                            self.assertIsNotNone(proc.poll(), f"{launcher} did not report its 1s desktop mutex timeout")
                            error = finish(proc)
                            self.assertEqual(proc.returncode, 7, error)
                            self.assertIn(f"Timed out after 1s waiting for desktop resource {name} for {flag}.", error)

                    with ExitStack() as children:
                        with session_mutex(name, 0) as owner:
                            self.assertTrue(owner)
                            hold.touch()
                            proc = children.enter_context(contender(shell, launcher, flag, 10, observe_wait=True))
                            wait_for(root / "acquiring", proc)
                            returned = root / "wait-returned"
                            held_until = time.monotonic() + 1.5
                            while not returned.exists() and proc.poll() is None and time.monotonic() < held_until:
                                time.sleep(0.02)
                            self.assertFalse(returned.exists(), f"{launcher} returned from its wait while Python held {flag}")
                            self.assertIsNone(proc.poll(), diagnostic())
                            self.assertFalse(started.exists())
                        wait_for(started, proc)
                        self.assertTrue(returned.exists(), "The helper must return from its wait before child startup.")
                        with session_mutex(name, 0) as early:
                            self.assertFalse(early, f"{launcher} released its resource before the stand-in exited")
                        hold.unlink()
                        error = finish(proc)
                        self.assertEqual(proc.returncode, 0, error)
                        self.assertEqual(started.read_text(encoding="utf-8"), flag)
                        with session_mutex(name, 0) as released:
                            self.assertTrue(released, f"{launcher} did not release its resource")
                    check_abandoned(shell, launcher, flag, name)
                    with deny_new_mutex_handles(name):
                        with contender(shell, launcher, flag, 5) as proc:
                            error = finish(proc)
                            self.assertFalse(started.exists(), f"{launcher} started a child after desktop resource access was denied")
                            self.assertEqual(proc.returncode, 7, error)
                            self.assertIn(f"Access denied to desktop resource {name} for {flag}.", error)
                            self.assertIn("same account and privilege level", error)

                flag = "--module-selftest=blinkingled"
                scroll = mutex_name(flag)
                with session_mutex(scroll, 1) as owner:
                    self.assertTrue(owner)
                    env["DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT"] = " 1 "
                    try:
                        with contender(shell, "Test-ModuleSelfTests.ps1", flag, 5) as proc:
                            error = finish(proc)
                            self.assertEqual(proc.returncode, 0, error)
                            self.assertEqual(started.read_text(encoding="utf-8"), flag)
                    finally:
                        env["DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT"] = "0"

                # Give the CLR time to start before testing cleanup of a running child.
                child_timeout = 8
                hold.touch()
                with contender(shell, "Test-ModuleSelfTests.ps1", flag, child_timeout) as proc:
                    wait_for(ready, proc)
                    wait_for(started, proc)
                    error = finish(proc)
                    self.assertEqual(proc.returncode, 7, error)
                    self.assertIn(f"blinkingled did not exit within its {child_timeout}s limit", error)
                    # The stand-in holds this file exclusively for as long as its child wait runs.
                    self.assertEqual(started.read_text(encoding="utf-8"), flag)
                    with session_mutex(scroll, 0) as released:
                        self.assertTrue(released, "The timed-out child's resource was not released.")

                for launcher, flag, fault in (("Invoke-SelfTests.ps1", "--aibrain-selftest", "kill"),
                                              ("Test-ModuleSelfTests.ps1", "--module-selftest=blinkingled", "grace")):
                    with contender(shell, launcher, flag, 1, stop_fault=fault) as proc:
                        error = finish(proc)
                        self.assertEqual(proc.returncode, 7, error)
                        warnings = [line for line in error.splitlines() if line.startswith(f"The self-test child for {flag} may still be running.")]
                        self.assertEqual(len(warnings), 1, "Missing warning on unconfirmed child termination.")
                        directory = root if fault == "kill" else root.with_name(root.name + "-warnings")
                        log = (directory / "desktop-resource-warnings.log").read_text(encoding="utf-8").splitlines()
                        self.assertEqual(log[-1], warnings[0])
                        if fault == "kill":
                            self.assertIn("synthetic kill refusal", warnings[0])
                            self.assertIn("did not exit in 1 s", error)
                            stdout = (root / "probe.stdout").read_text(encoding="utf-8", errors="replace")
                            self.assertIn("synthetic cleanup stdout tail", stdout)
                            self.assertIn("synthetic cleanup stderr tail", stdout)
                        else:
                            self.assertIn("within 5s", warnings[0])
                            self.assertIn("blinkingled did not exit within its 1s limit", error)



if __name__ == "__main__":
    unittest.main()
