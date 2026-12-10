"""Exercise mutation teardown against real keys inside one private HKCU fixture."""

import ctypes
from ctypes import wintypes
from contextlib import redirect_stderr, redirect_stdout
import io
import os
from pathlib import Path
import re
import subprocess
import tempfile
import unittest
from unittest.mock import Mock, patch
import uuid

import mutation_process
import mutation_registry_scratch as scratch


class MutationRegistryJournalTests(unittest.TestCase):
    def test_startup_guard_reads_the_mutation_driver_registry_token(self):
        from run_codex_tolerant_note_mutations import CSHARP_LITERALS_AND_COMMENTS, without_csharp_comments

        source = Path(__file__).resolve().parents[1] / "src/dotNet/WpfOptionsSelfTest.OptionsUi.cs"
        text = source.read_text(encoding="utf-8-sig")
        # Find the real declaration. Preserve offsets so the method's string arguments can be read.
        code = CSHARP_LITERALS_AND_COMMENTS.sub(lambda m: " " * len(m[0]), text)
        signatures = list(re.finditer(r"\bprivate\s+static\s+string\s+MutationRegistryToken\s*\(\s*\)\s*\{", code))
        self.assertEqual(len(signatures), 1)
        body = without_csharp_comments(text[signatures[0].end():])
        read_and_return = re.match(
            r'\s*string\s+(\w+)\s*=\s*Environment\s*\.\s*GetEnvironmentVariable\s*\(\s*"([^"]+)"\s*\)\s*;'
            r'\s*return\s+Guid\s*\.\s*TryParseExact\s*\(\s*\1\s*,\s*"N"\s*,\s*out\s+_\s*\)'
            r'\s*\?\s*\1\s*:\s*null\s*;\s*\}', body)
        self.assertIsNotNone(read_and_return, "the guard must validate and return the token it read")
        self.assertEqual(read_and_return[2], scratch.TOKEN_VARIABLE)

    def test_native_refusal_finishes_the_attempt_and_preserves_an_existing_claim(self):
        prefix = "DesktopAICompanion-SelfTest-"
        owned, refused = prefix + uuid.uuid4().hex, prefix + uuid.uuid4().hex
        records = [event + " Software\\" + name for event, name in
                   (("attempt", owned), ("created", owned), ("attempt", owned), ("refused", owned),
                    ("attempt", refused), ("refused", refused))]
        states, pending = scratch._receipts(records)
        self.assertEqual(states, {owned: "created", refused: "refused"})
        self.assertEqual(pending, set())
        with redirect_stdout(io.StringIO()) as output:
            scratch.sweep_registry_scratch(None, uuid.uuid4().hex, records[-2:])
        self.assertEqual(output.getvalue().splitlines(), ["registry scratch " + refused + ": refused"])

    def test_an_unfinished_new_attempt_after_release_is_reported_and_left_alone(self):
        name = "DesktopAICompanion-SelfTest-" + uuid.uuid4().hex
        records = [event + " Software\\" + name for event in ("attempt", "created", "released", "attempt")]
        with patch.object(scratch, "RegistryTransactions") as registry:
            with redirect_stdout(io.StringIO()) as output, self.assertRaisesRegex(RuntimeError, name + ": incomplete create receipt"):
                scratch.sweep_registry_scratch("private fixture", uuid.uuid4().hex, records)
            registry.assert_not_called()
        self.assertEqual(output.getvalue().splitlines(), [
            "registry scratch " + name + ": incomplete create after released, left untouched"])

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

                def launch(args, *, env, **options):
                    journal = Path(folder, "mutation-registry-" + env[scratch.TOKEN_VARIABLE] + ".txt")
                    journal.write_text("\n".join(lines) + "\n", encoding="ascii")
                    return mutation_process.run_bytes(args, env=env, **options)

                def capture():
                    return scratch.run_with_registry_scratch(launch, command, env=env, timeout=1)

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

    def private_fixture(self):
        import winreg

        software = winreg.OpenKey(winreg.HKEY_CURRENT_USER, "Software", 0, winreg.KEY_READ | winreg.KEY_CREATE_SUB_KEY)
        self.addCleanup(software.Close)
        fixture_name = "DesktopAICompanion-MutationFixture-" + uuid.uuid4().hex
        self.assertEqual(self.create(software, fixture_name), 1)
        fixture = winreg.OpenKey(software, fixture_name, 0, winreg.KEY_ALL_ACCESS)
        self.addCleanup(fixture.Close)
        return fixture

    def recreate_after_commit(self, transaction, fixture, name, key_class=None):
        commit = transaction.commit

        def commit_then_replace(handle):
            committed = commit(handle)
            if committed:
                self.assertEqual(self.create(fixture, name, key_class), 1)
            return committed

        return patch.object(transaction, "commit", side_effect=commit_then_replace)

    def test_sweep_removes_only_the_owned_empty_key(self):
        import winreg

        fixture = self.private_fixture()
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
        claim(foreign)  # The nested existing-key open preserves the foreign owner's disposition.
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
        gone = name()
        claim(gone)
        winreg.DeleteKey(fixture, gone)

        with redirect_stdout(io.StringIO()) as output:
            scratch.sweep_registry_scratch(fixture, token, records)
        print(output.getvalue(), end="")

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
        self.assertEqual(output.getvalue().splitlines(), ["registry scratch %s: %s" % entry for entry in (
            (preexisting, "existing"), (owned, "removed owned empty key"), (foreign, "foreign"),
            (with_value, "retained, nonempty (0 subkeys, 1 values)"),
            (with_child, "retained, nonempty (1 subkeys, 0 values)"),
            (replaced, "released"), (stale, "retained, different owner"), (gone, "already absent"))])

        # Force the change at the commit boundary: a new owner arrives before the independent read.
        reused = name()
        self.assertEqual(self.create(fixture, reused, token), 1)
        transaction = scratch.RegistryTransactions()
        with self.recreate_after_commit(transaction, fixture, reused):
            result = transaction.sweep_one(fixture, reused, token)
        self.assertEqual(result, "owned deletion committed, different key class at readback; occupant left untouched")
        with winreg.OpenKey(fixture, reused) as new_owner:
            self.assertEqual(winreg.QueryInfoKey(new_owner)[:2], (0, 0))

        unreadable = name()
        self.assertEqual(self.create(fixture, unreadable, token), 1)
        with patch.object(winreg, "OpenKey", side_effect=PermissionError("fixture access refused")):
            with self.assertRaisesRegex(OSError, "deletion committed, could not verify absence at readback"):
                transaction.sweep_one(fixture, unreadable, token)

    def test_same_token_at_readback_fails_cleanup_and_keeps_the_replacement(self):
        import winreg

        fixture = self.private_fixture()
        token = uuid.uuid4().hex
        name = "DesktopAICompanion-SelfTest-" + uuid.uuid4().hex
        self.assertEqual(self.create(fixture, name, token), 1)
        transaction = scratch.RegistryTransactions()
        with self.recreate_after_commit(transaction, fixture, name, token), self.assertRaises(OSError) as caught:
            transaction.sweep_one(fixture, name, token)
        reason = ("deletion committed, a key with the child's token is present at readback; "
                  "removal could not be confirmed, occupant left untouched")
        self.assertEqual(str(caught.exception), reason)
        with winreg.OpenKey(fixture, name) as replacement:
            self.assertEqual(winreg.QueryInfoKey(replacement)[:2], (0, 0))
