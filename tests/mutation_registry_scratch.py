"""Sweep exact, still-owned empty WPF self-test keys after one mutation child."""

from contextlib import ExitStack
import ctypes
from ctypes import wintypes
from pathlib import Path
import re
import subprocess
import sys
import uuid


TOKEN_VARIABLE = "DESKTOP_AI_COMPANION_MUTATION_REGISTRY_TOKEN"
_PARENT = re.compile(r"Software\\(DesktopAICompanion-SelfTest-[a-f0-9]{32})", re.IGNORECASE | re.ASCII)


class RegistryScratchError(RuntimeError):
    """The mutation harness could not verify the guarded child's registry activity."""


def _receipts(lines):
    states = {}
    spellings = {}
    pending = set()
    for line in lines:
        event, _, path = line.rstrip("\n").partition(" ")
        match = _PARENT.fullmatch(path)
        if not match or event not in ("attempt", "created", "existing", "foreign", "released", "refused"):
            raise ValueError("invalid mutation registry receipt: " + repr(line))
        # Windows compares registry names without case. Keep the first spelling for the disposition log.
        name = spellings.setdefault(match[1].casefold(), match[1])
        if event == "attempt":
            if name in pending:
                raise ValueError("overlapping mutation registry attempts: " + name)
            states.setdefault(name, None)
            pending.add(name)
        elif event == "released":
            states[name] = event
        else:
            if name not in pending:
                raise ValueError("mutation registry create result without an attempt: " + name)
            pending.remove(name)
            # Opening or failing to open the same key does not change who created it.
            if event in ("created", "foreign") or states[name] not in ("created", "foreign"):
                states[name] = event
    return states, pending


def _win_function(library, name, result, *arguments):
    function = getattr(library, name)
    function.restype = result
    function.argtypes = arguments
    return function


class RegistryTransactions:
    """Check the instance and its contents and delete in the same Windows transaction."""

    def __init__(self):
        registry = ctypes.WinDLL("advapi32", use_last_error=True)
        transactions = ctypes.WinDLL("ktmw32", use_last_error=True)
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        handle, pointer, word, string = wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD, wintypes.LPCWSTR
        self.start = _win_function(transactions, "CreateTransaction", handle, pointer, pointer, word, word, word, word, string)
        self.commit = _win_function(transactions, "CommitTransaction", wintypes.BOOL, handle)
        self.close = _win_function(kernel, "CloseHandle", wintypes.BOOL, handle)
        self.open_key = _win_function(registry, "RegOpenKeyTransactedW", wintypes.LONG, handle, string, word, word,
                                      ctypes.POINTER(handle), handle, pointer)
        self.query = _win_function(registry, "RegQueryInfoKeyW", wintypes.LONG, handle, wintypes.LPWSTR,
                                   pointer, pointer, pointer, pointer, pointer, pointer, pointer, pointer, pointer, pointer)
        self.delete = _win_function(registry, "RegDeleteKeyTransactedW", wintypes.LONG, handle, string,
                                    word, word, handle, pointer)
        self.close_key = _win_function(registry, "RegCloseKey", wintypes.LONG, handle)

    def _key_info(self, key):
        key_class = ctypes.create_unicode_buffer(256)
        length = wintypes.DWORD(len(key_class))
        children, values = wintypes.DWORD(), wintypes.DWORD()
        status = self.query(key, key_class, ctypes.byref(length), None, ctypes.byref(children),
                            None, None, ctypes.byref(values), None, None, None, None)
        if status:
            raise ctypes.WinError(status)
        return key_class.value, children.value, values.value

    def sweep_one(self, software, name, token):
        import winreg

        transaction = self.start(None, None, 0, 0, 0, 0, None)
        if transaction == ctypes.c_void_p(-1).value or not transaction:
            raise ctypes.WinError(ctypes.get_last_error())
        try:
            key = wintypes.HANDLE()
            access = winreg.KEY_QUERY_VALUE | winreg.KEY_ENUMERATE_SUB_KEYS | 0x10000  # DELETE
            status = self.open_key(int(software), name, 0, access, ctypes.byref(key), transaction, None)
            if status == 2:  # ERROR_FILE_NOT_FOUND: the child already removed the instance.
                return "already absent"
            if status:
                raise ctypes.WinError(status)
            try:
                key_class, children, values = self._key_info(key)
                if key_class != token:
                    return "retained, different owner"
                if children or values:
                    return "retained, nonempty (%d subkeys, %d values)" % (children, values)
                status = self.delete(int(software), name, 0, 0, transaction, None)
                if status:
                    raise ctypes.WinError(status)
            finally:
                self.close_key(key)
            if not self.commit(transaction):
                raise ctypes.WinError(ctypes.get_last_error())
            try:
                try:
                    readback = winreg.OpenKey(software, name, 0, winreg.KEY_QUERY_VALUE)
                except FileNotFoundError:
                    return "removed owned empty key"
                with readback:
                    readback_class, _, _ = self._key_info(int(readback))
            except OSError as error:
                raise OSError("owned deletion committed, could not verify absence at readback: " + str(error)) from error
            if readback_class == token:
                raise OSError("deletion committed, a key with the child's token is present at readback; "
                              "removal could not be confirmed, occupant left untouched")
            return "owned deletion committed, different key class at readback; occupant left untouched"
        finally:
            # Closing the last handle rolls back any uncommitted transaction.
            self.close(transaction)


def sweep_registry_scratch(software, token, lines):
    receipts, pending = _receipts(lines)
    with ExitStack() as handles:
        if software is None and any(state == "created" and name not in pending for name, state in receipts.items()):
            import winreg
            software = handles.enter_context(winreg.OpenKey(winreg.HKEY_CURRENT_USER, "Software"))
        _sweep_receipts(software, token, receipts, pending)


def _sweep_receipts(software, token, receipts, pending):
    transactions = None
    failures = []
    for name, state in receipts.items():
        disposition = state
        if name in pending:
            disposition = "incomplete create after %s, left untouched" % (state or "no previous claim")
            failures.append(name + ": incomplete create receipt")
        elif state == "created":
            try:
                if transactions is None:
                    transactions = RegistryTransactions()
                disposition = transactions.sweep_one(software, name, token)
            except OSError as error:
                disposition = "cleanup failed: " + str(error)
                failures.append(name + ": " + str(error))
        print("registry scratch %s: %s" % (name, disposition), flush=True)
    if failures:
        raise RegistryScratchError("mutation registry scratch cleanup incomplete: " + "; ".join(failures))


def run_with_registry_scratch(launch, command, *, env, **options):
    """A returned child must journal an attempt. A cleanup failure then aborts the stock run.

    A reaped timeout retains its timeout verdict and reports secondary cleanup failures. Other
    capture errors defer cleanup and keep the journal because the direct child may still be writing.
    """
    token = uuid.uuid4().hex
    journal = Path(env["TEMP"]) / ("mutation-registry-" + token + ".txt")
    journal.touch(exist_ok=False)
    env[TOKEN_VARIABLE] = token
    try:
        result = launch(command, env=env, **options)
    except subprocess.TimeoutExpired as child_error:
        # run_bytes rethrows TimeoutExpired only after the direct child was killed and reaped.
        try:
            sweep_registry_scratch(None, token, journal.read_text(encoding="ascii").splitlines())
        except (OSError, ValueError, RuntimeError) as error:
            print("registry scratch cleanup failed after %r: %s (journal %s)" % (child_error, error, journal),
                  file=sys.stderr, flush=True)
        raise
    except BaseException as error:
        # In particular, a capture that could not reap the child may still have a live registry writer.
        print("registry scratch cleanup deferred after capture error (%s); journal %s" % (error, journal),
              file=sys.stderr, flush=True)
        raise
    lines = journal.read_text(encoding="ascii").splitlines()
    if not any(line.startswith("attempt ") for line in lines):
        raise RegistryScratchError(f"MUTATION_REGISTRY_NO_ATTEMPT: child exit {result.returncode}; "
                                   f"no registry creation attempt recorded in {journal}")
    sweep_registry_scratch(None, token, lines)
    return result
