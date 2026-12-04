"""Serialize Windows desktop resources used by mutation-test child processes."""
from contextlib import contextmanager
import ctypes
from ctypes import wintypes
import json
import os
from pathlib import Path
import re
import sys
import time


def read_desktop_resources(path):
    try:
        resources = json.loads(path.read_text(encoding="utf-8-sig"))
    except json.JSONDecodeError as exc:
        raise ValueError(f"Invalid {path.name}: {exc.msg}") from exc
    if not isinstance(resources, dict) or not resources:
        raise ValueError(f"Invalid {path.name}: expected a nonempty object of desktop self-test flags")
    for flag, entry in resources.items():
        if not re.fullmatch(r"--[a-z0-9][a-z0-9=-]*", flag):
            raise ValueError(f"Invalid {path.name} flag {flag!r}: expected a lowercase self-test flag")
        if not isinstance(entry, dict) or set(entry) != {"mutex", "realInputOnly"}:
            raise ValueError(f"Invalid {path.name} entry {flag}: expected the fields mutex and realInputOnly")
        name = entry["mutex"]
        if (not isinstance(name, str) or not name.startswith("Local\\") or not name[6:].strip()
                or "\\" in name[6:]):
            raise ValueError(f"Invalid {path.name} entry {flag}: mutex must name a Local\\ resource")
        if not isinstance(entry["realInputOnly"], bool):
            raise ValueError(f"Invalid {path.name} entry {flag}: realInputOnly must be a boolean")
    return resources


DESKTOP_RESOURCES = read_desktop_resources(Path(__file__).with_name("selftest-desktop-resources.json"))


@contextmanager
def session_mutex(name, timeout):
    """Yield whether the resource was acquired. Unrelated launches need no mutex."""
    if name is None or os.name != "nt":
        yield True
        return

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateMutexW.argtypes = (wintypes.LPVOID, wintypes.BOOL, wintypes.LPCWSTR)
    kernel.CreateMutexW.restype = wintypes.HANDLE
    kernel.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
    kernel.WaitForSingleObject.restype = wintypes.DWORD
    kernel.ReleaseMutex.argtypes = kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
    kernel.ReleaseMutex.restype = kernel.CloseHandle.restype = wintypes.BOOL

    # Run concurrent catalogue shards at the same privilege level in one interactive session.
    # Keep the creator's default DACL. A mismatched token must never run unlocked.
    handle = kernel.CreateMutexW(None, False, name)
    if not handle:
        error = ctypes.WinError(ctypes.get_last_error())
        if error.winerror == 5:
            raise PermissionError(f"Access denied to desktop resource {name}. Use the same Windows "
                                  "account and privilege level for concurrent catalogue runs.") from error
        raise error
    try:
        # Short waits let Python deliver Ctrl+C while another shard owns the mutex.
        deadline = time.monotonic() + timeout
        while True:
            remaining = max(0, deadline - time.monotonic())
            result = kernel.WaitForSingleObject(handle, min(250, int(remaining * 1000)))
            if result in (0, 0x80):  # WAIT_OBJECT_0 or WAIT_ABANDONED both confer ownership
                break
            if result != 0x102:  # WAIT_TIMEOUT
                raise ctypes.WinError(ctypes.get_last_error())
            if time.monotonic() >= deadline:
                yield False
                return
        try:
            if result == 0x80:
                print(f"Acquired abandoned desktop resource {name}. The previous owner's self-test "
                      "child may still be running.", file=sys.stderr, flush=True)
            yield True
        finally:
            if not kernel.ReleaseMutex(handle):
                raise ctypes.WinError(ctypes.get_last_error())
    finally:
        if not kernel.CloseHandle(handle):
            raise ctypes.WinError(ctypes.get_last_error())
