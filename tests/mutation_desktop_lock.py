"""Serialize Windows desktop resources used by mutation-test child processes."""
from contextlib import contextmanager
import ctypes
from ctypes import wintypes
import os
import time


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

    handle = kernel.CreateMutexW(None, False, name)
    if not handle:
        raise ctypes.WinError(ctypes.get_last_error())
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
            yield True
        finally:
            if not kernel.ReleaseMutex(handle):
                raise ctypes.WinError(ctypes.get_last_error())
    finally:
        if not kernel.CloseHandle(handle):
            raise ctypes.WinError(ctypes.get_last_error())
