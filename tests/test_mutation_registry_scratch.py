"""Exercise mutation teardown against real keys inside one private HKCU fixture."""

import ctypes
from ctypes import wintypes
from contextlib import redirect_stderr
import io
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import Mock, patch
import uuid

import mutation_process
import mutation_registry_scratch as scratch


class MutationRegistryJournalTests(unittest.TestCase):
    def test_native_refusal_finishes_the_attempt_and_preserves_an_existing_claim(self):
        prefix = "DesktopAICompanion-SelfTest-"
        owned, refused = prefix + uuid.uuid4().hex, prefix + uuid.uuid4().hex
        records = [event + " Software\\" + name for event, name in
                   (("attempt", owned), ("created", owned), ("attempt", owned), ("refused", owned),
                    ("attempt", refused), ("refused", refused))]
        states, pending = scratch._receipts(records)
        self.assertEqual(states, {owned: "created", refused: "refused"})
        self.assertEqual(pending, set())

    def test_an_unfinished_new_attempt_after_release_is_reported_and_left_alone(self):
        name = "DesktopAICompanion-SelfTest-" + uuid.uuid4().hex
        records = [event + " Software\\" + name for event in ("attempt", "created", "released", "attempt")]
        with patch.object(scratch, "RegistryTransactions") as registry:
            with self.assertRaisesRegex(RuntimeError, name + ": incomplete create receipt"):
                scratch.sweep_registry_scratch("private fixture", uuid.uuid4().hex, records)
            registry.assert_not_called()

    def test_capture_must_finish_or_reap_before_the_registry_is_swept(self):
        for outcome in ("returned", "reaped timeout", "unreaped timeout"):
            with self.subTest(outcome=outcome), tempfile.TemporaryDirectory() as folder:
                events = []
                child = Mock(returncode=None)
                command = ["private-fixture"]

                def wait(timeout):
                    if not events and outcome != "returned":
                        events.append("timeout")
                        raise subprocess.TimeoutExpired(command, timeout=timeout)
                    if outcome == "unreaped timeout":
                        raise subprocess.TimeoutExpired(command, timeout=timeout)
                    child.returncode = 0 if outcome == "returned" else 1
                    events.append("exit confirmed")
                    return child.returncode

                child.wait.side_effect = wait
                child.kill.side_effect = lambda: events.append("kill")
                env = {"TEMP": folder}
                log = io.StringIO()
                name = "Software\\DesktopAICompanion-SelfTest-" + uuid.uuid4().hex
                lines = ["attempt " + name, "created " + name]

                def sweep(software, token, observed):
                    self.assertEqual(token, env[scratch.TOKEN_VARIABLE])
                    self.assertEqual(lines, observed)
                    events.append("sweep")

                def capture():
                    with scratch.watch_registry_scratch(env):
                        journal = Path(folder, "mutation-registry-" + env[scratch.TOKEN_VARIABLE] + ".txt")
                        journal.write_text("\n".join(lines) + "\n", encoding="ascii")
                        mutation_process.run_bytes(command, timeout=1)

                with patch.object(subprocess, "Popen", return_value=child), redirect_stderr(log), \
                        patch.object(mutation_process, "_CAPTURE_DIRECTORY", folder), \
                        patch.object(scratch, "sweep_registry_scratch", side_effect=sweep):
                    if outcome == "returned":
                        capture()
                        self.assertEqual(events, ["exit confirmed", "sweep"])
                    elif outcome == "reaped timeout":
                        with self.assertRaises(subprocess.TimeoutExpired):
                            capture()
                        self.assertEqual(events, ["timeout", "kill", "exit confirmed", "sweep"])
                    else:
                        with self.assertRaisesRegex(mutation_process.CaptureError, "could not reap"):
                            capture()
                        self.assertEqual(events, ["timeout", "kill"])
                        journal = Path(folder, "mutation-registry-" + env[scratch.TOKEN_VARIABLE] + ".txt")
                        self.assertIn(str(journal), log.getvalue())
                        self.assertEqual(journal.read_text(encoding="ascii").splitlines(), lines)


@unittest.skipUnless(os.name == "nt", "requires the Windows registry")
class MutationRegistryScratchTests(unittest.TestCase):
    def create(self, parent, name, key_class=None):
        import winreg

        create = scratch._win_function(ctypes.WinDLL("advapi32"), "RegCreateKeyExW", wintypes.LONG,
                                       wintypes.HANDLE, wintypes.LPCWSTR, wintypes.DWORD, wintypes.LPWSTR,
                                       wintypes.DWORD, wintypes.DWORD, ctypes.c_void_p,
                                       ctypes.POINTER(wintypes.HANDLE), ctypes.POINTER(wintypes.DWORD))
        key, disposition = wintypes.HANDLE(), wintypes.DWORD()
        status = create(int(parent), name, 0, key_class, 0, winreg.KEY_ALL_ACCESS, None,
                        ctypes.byref(key), ctypes.byref(disposition))
        if status:
            raise ctypes.WinError(status)
        winreg.CloseKey(key.value)
        if disposition.value == 1:
            self.addCleanup(self.remove_if_present, parent, name)
        return disposition.value

    @staticmethod
    def remove_if_present(parent, name):
        import winreg

        try:
            winreg.DeleteKey(parent, name)
        except FileNotFoundError:
            pass

    def test_sweep_removes_only_the_owned_empty_key(self):
        import winreg

        software = winreg.OpenKey(winreg.HKEY_CURRENT_USER, "Software", 0, winreg.KEY_READ | winreg.KEY_CREATE_SUB_KEY)
        self.addCleanup(software.Close)
        fixture_name = "DesktopAICompanion-MutationFixture-" + uuid.uuid4().hex
        self.assertEqual(self.create(software, fixture_name), 1)
        fixture = winreg.OpenKey(software, fixture_name, 0, winreg.KEY_ALL_ACCESS)
        self.addCleanup(fixture.Close)
        token = uuid.uuid4().hex
        records = []

        def name():
            return "DesktopAICompanion-SelfTest-" + uuid.uuid4().hex

        def record(event, leaf):
            records.append(event + " Software\\" + leaf)

        def claim(leaf, owner=True):
            record("attempt", leaf)
            result = self.create(fixture, leaf, token if owner else None)
            record(("created" if owner else "foreign") if result == 1 else "existing", leaf)

        preexisting, owned, foreign, unreported, with_value, with_child, stale = [name() for _ in range(7)]
        replaced = name()[:-1] + "a"  # Ensure this exact GUID has a case variant.
        # Even a preexisting key with our class is ineligible. An open is not a fresh creation receipt.
        self.assertEqual(self.create(fixture, preexisting, token), 1)
        claim(preexisting)
        claim(owned)
        claim(owned)  # A nested open must not discharge this case's earlier create.
        claim(foreign, owner=False)
        self.assertEqual(self.create(fixture, unreported), 1)  # An independent owner sends no journal event.
        claim(with_value)
        with winreg.OpenKey(fixture, with_value, 0, winreg.KEY_SET_VALUE) as key:
            winreg.SetValueEx(key, "sentinel", 0, winreg.REG_SZ, "keep")
        claim(with_child)
        self.assertEqual(self.create(fixture, with_child + "\\child"), 1)
        claim(replaced)
        release_spelling = replaced[:-1] + "A"
        winreg.DeleteKey(fixture, release_spelling)
        record("released", release_spelling)
        # An empty second instance at the released name must survive even with the same class.
        self.assertEqual(self.create(fixture, replaced, token), 1)
        claim(stale)
        winreg.DeleteKey(fixture, stale)
        self.assertEqual(self.create(fixture, stale), 1)  # A foreign replacement before a release was recorded.

        scratch.sweep_registry_scratch(fixture, token, records)

        for kept in (preexisting, foreign, unreported, with_value, with_child, replaced, stale):
            with self.subTest(kept=kept), winreg.OpenKey(fixture, kept) as key:
                if kept == with_value:
                    self.assertEqual(winreg.QueryValueEx(key, "sentinel")[0], "keep")
                if kept == with_child:
                    self.assertEqual(winreg.EnumKey(key, 0), "child")
                if kept in (unreported, replaced):
                    self.assertEqual(winreg.QueryInfoKey(key)[:2], (0, 0))
        with self.assertRaises(FileNotFoundError, msg="the newly owned empty registry key leaked"):
            with winreg.OpenKey(fixture, owned):
                pass
