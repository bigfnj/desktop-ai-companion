"""Exercise Ctrl+C in a real PowerShell host without sending an event to the caller's console."""
import ctypes
from ctypes import wintypes
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import uuid


PROBE = r"""
param([string]$Helper, [string]$Name)
$ErrorActionPreference = 'Stop'
try {
    # Git Bash can leave native descendants ignoring Ctrl+C. Enable it only in this private host.
    Add-Type -Namespace DesktopMutexProbe -Name ConsoleControl -MemberDefinition @'
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetConsoleCtrlHandler(System.IntPtr handler, bool add);
'@
    if (-not [DesktopMutexProbe.ConsoleControl]::SetConsoleCtrlHandler([IntPtr]::Zero, $false)) {
        throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
    }
    . $Helper
    $fn = (Get-Command Enter-SelfTestDesktopMutex).ScriptBlock.Ast
    $calls = @($fn.FindAll({ param($n)
        $n -is [Management.Automation.Language.InvokeMemberExpressionAst] -and $n.Member.Value -eq 'WaitOne'
    }, $true))
    if ($calls.Count -ne 1) { throw 'Expected one mutex wait site.' }
    $script:visits = 0
    $null = Set-PSBreakpoint -Script $Helper -Line $calls[0].Extent.StartLineNumber -Action {
        $script:visits++
        if ($script:visits -le 2) {
            [IO.File]::WriteAllText((Join-Path $env:TEMP "wait-$script:visits"), "$PID")
        }
    }
    $mutex = [Threading.Mutex]::new($false, $Name)
    $owned = $false
    try {
        Enter-SelfTestDesktopMutex $mutex 30 ([ref]$owned)
        [IO.File]::WriteAllText((Join-Path $env:TEMP 'returned'), "$owned")
    }
    finally {
        try { if ($owned) { $mutex.ReleaseMutex() } }
        finally {
            $mutex.Dispose()
            [IO.File]::WriteAllText((Join-Path $env:TEMP 'unwound'), "$PID")
        }
    }
}
catch {
    [IO.File]::WriteAllText((Join-Path $env:TEMP 'probe-error'), $_.Exception.ToString())
    throw
}
"""


def send_private_ctrl_c(shell_pid):
    """Run in a short-lived sender. Ctrl+C goes to every attached process, so check both exact PIDs."""
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    pids = (wintypes.DWORD * 8)()
    if kernel.GetConsoleProcessList(pids, len(pids)) and not kernel.FreeConsole():
        raise ctypes.WinError(ctypes.get_last_error())
    if not kernel.AttachConsole(shell_pid):
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        if not kernel.SetConsoleCtrlHandler(None, True):
            raise ctypes.WinError(ctypes.get_last_error())
        count = kernel.GetConsoleProcessList(pids, len(pids))
        if count != 2 or set(pids[:count]) != {os.getpid(), shell_pid}:
            raise RuntimeError("The new console must contain exactly the selected shell and this sender.")
        if not kernel.GenerateConsoleCtrlEvent(0, 0):
            raise ctypes.WinError(ctypes.get_last_error())
    finally:
        kernel.FreeConsole()


def saw_marker(proc, path, seconds):
    deadline = time.monotonic() + seconds
    while not path.exists() and proc.poll() is None and time.monotonic() < deadline:
        time.sleep(0.02)
    return path.exists()


def interrupt_wait(shell, helper):
    from mutation_desktop_lock import session_mutex

    name = "Local\\DesktopAICompanion.Test.CtrlC-" + uuid.uuid4().hex
    with tempfile.TemporaryDirectory(prefix="desktop-cancel-") as folder, session_mutex(name, 1) as held:
        if not held:
            raise RuntimeError("Could not acquire the private fixture mutex")
        root = Path(folder)
        script = root / "probe.ps1"
        script.write_text(PROBE, encoding="utf-8-sig")
        env = dict(os.environ, TEMP=folder, TMP=folder)
        args = [shell, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", str(script), str(helper), name]
        # A new group starts with Ctrl+C ignored, exercising the Git Bash case from every test runner.
        flags = subprocess.CREATE_NO_WINDOW | subprocess.CREATE_NEW_PROCESS_GROUP
        with subprocess.Popen(args, cwd=root, env=env, creationflags=flags) as proc:
            try:
                if not saw_marker(proc, root / "wait-1", 10):
                    error = root / "probe-error"
                    detail = error.read_text(encoding="utf-8-sig") if error.exists() else f"exit={proc.poll()}"
                    raise RuntimeError(f"{shell} did not enter its mutex wait: {detail}")
                # A second visit proves the first blocked slice returned while the mutex was still owned.
                # Also send the event to a single-wait mutant, which cannot produce that second visit.
                repeated = saw_marker(proc, root / "wait-2", 1.5)
                subprocess.run([sys.executable, "-B", str(Path(__file__).resolve()), "--send", str(proc.pid)],
                               env=env, check=True, timeout=8, creationflags=subprocess.CREATE_NO_WINDOW)
                try:
                    proc.wait(timeout=3)
                except subprocess.TimeoutExpired:
                    return f"{shell} did not unwind after Ctrl+C while the desktop mutex was held"
                if not repeated or not (root / "unwound").exists() or (root / "returned").exists():
                    return f"{shell} did not unwind an active sliced wait after Ctrl+C (exit {proc.returncode})"
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait(timeout=5)
    return None


if __name__ == "__main__":
    if len(sys.argv) != 3 or sys.argv[1] != "--send":
        raise SystemExit("Expected --send and the PID of the private PowerShell fixture")
    send_private_ctrl_c(int(sys.argv[2]))
