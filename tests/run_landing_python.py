"""Run the landing set's five Python entry points under one private Windows junction."""
import ctypes
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile


TESTS = Path(__file__).resolve().parent
PYTHON = [sys.executable, "-B", "-X", "utf8"]
SUPERVISOR = "test_fixture_key_supervisor.py"
CATALOGS = (
    "run_agentbroker_fixture_key_mutations.py",
    "run_agentbroker_hygiene_mutations.py",
    "run_agentbroker_pin_diagnostic_mutations.py",
)
PIN_TEST = "test_pin_diagnostic_harness.py"
PIN_MARKER = "PIN_NOOP_AFTER_CHANGED_ROW_REQUIRES_HEALTHY_BASELINE"

# A fresh interpreter has no cached tempfile.tempdir from creating the fixture.
TEMP_PROBE = """
import os, stat, sys, tempfile
link, backing = sys.argv[1:]
for path in (os.environ['TEMP'], os.environ['TMP'], tempfile.gettempdir()):
    if path != link or not os.path.samefile(path, backing):
        raise SystemExit('junction TEMP spelling or physical target differed')
if os.lstat(link).st_reparse_tag != stat.IO_REPARSE_TAG_MOUNT_POINT:
    raise SystemExit('TEMP is not a directory junction')
print('PASS LANDING_JUNCTION_TEMP_IDENTITY')
"""


def invoke(name, command, env, *, cwd, timeout):
    result = subprocess.run(command, env=env, cwd=cwd, stdin=subprocess.DEVNULL,
                            capture_output=True, encoding="utf-8", errors="replace",
                            creationflags=subprocess.CREATE_NO_WINDOW, timeout=timeout)
    if result.returncode:
        detail = (result.stdout + "\n" + result.stderr).strip().splitlines()[-8:]
        raise RuntimeError(f"{name} exited {result.returncode}: " + "\n".join(detail))
    return result


def long_path(path):
    name = str(path)
    if name.startswith("\\\\?\\"):
        return name
    if name.startswith("\\\\"):
        return "\\\\?\\UNC\\" + name[2:]
    return "\\\\?\\" + name


def make_junction(link, backing, env):
    system = ctypes.create_unicode_buffer(32768)
    if not 0 < ctypes.windll.kernel32.GetSystemDirectoryW(system, len(system)) < len(system):
        raise OSError("could not locate the Windows system directory")
    cmd = Path(system.value) / "cmd.exe"
    # The paths stay literal, including spaces and percent signs, on either drive.
    setup_env = dict(env, DP_LANDING_LINK=long_path(link), DP_LANDING_BACKING=long_path(backing))
    command = f'"{cmd}" /d /v:off /c mklink /J "%DP_LANDING_LINK%" "%DP_LANDING_BACKING%"'
    invoke("mklink /J", command, setup_env, cwd=system.value, timeout=10)


def run_units(name, env):
    result = invoke(name, PYTHON + [str(TESTS / name)], env, cwd=TESTS.parent, timeout=120)
    # unittest writes its count and verdict to stderr. Its "OK (skipped=...)" is incomplete.
    lines = result.stderr.strip().splitlines()
    summaries = [line for line in lines if line.startswith("Ran ")]
    count = re.fullmatch(r"Ran ([1-9][0-9]*) tests? in [0-9.]+s", summaries[0]) if len(summaries) == 1 else None
    verdicts = [line for line in lines if re.match(r"^(OK|FAILED|ERROR|FAIL)\b", line)]
    if not count or verdicts != ["OK"] or lines[-1] != "OK":
        raise RuntimeError(f"{name}: expected a positive unittest count and plain OK")
    detail = f"{count[1]} tests, OK"
    if name == PIN_TEST:
        if [line for line in result.stdout.splitlines() if line.endswith(PIN_MARKER)] != ["PASS " + PIN_MARKER]:
            raise RuntimeError(f"{name}: expected exactly one PASS for {PIN_MARKER}")
        detail += "; " + PIN_MARKER
    return f"PASS {name}: {detail}"


def check_catalog(name, env):
    result = invoke(name + " --check", PYTHON + [str(TESTS / name), "--check"], env, cwd=TESTS.parent, timeout=120)
    lines = result.stdout.splitlines() + result.stderr.splitlines()
    summaries = [line for line in result.stdout.splitlines() if re.match(r"^[+-]?\d+ witnesses\b", line)]
    if (len(summaries) != 1 or not re.fullmatch(r"[1-9][0-9]* witnesses, 0 stale", summaries[0])
            or any(re.match(r"^(STALE|FAIL(?:ED)?|ERROR|SKIP(?:PED)?)\b", line) for line in lines)):
        raise RuntimeError(f"{name} --check: expected one positive, zero-stale witness count")
    return f"PASS {name} --check: {summaries[0]}"


def remove_ordinary_contents(backing):
    # Children have exited. Check the whole backing tree before removing any of its contents.
    directories = [backing]
    files = []
    for directory in directories:
        with os.scandir(directory) as children:
            for child in children:
                attributes = child.stat(follow_symlinks=False).st_file_attributes
                if attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                    raise RuntimeError(f"reparse point in landing TEMP backing: {child.path}")
                path = Path(child.path)
                if attributes & stat.FILE_ATTRIBUTE_DIRECTORY:
                    directories.append(path)
                else:
                    files.append(path)
    for path in files:
        path.unlink()
    for directory in reversed(directories[1:]):
        directory.rmdir()


def clean(root, original, link, backing, successful_backing):
    current = root.lstat()
    if not os.path.samestat(original, current) or current.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise RuntimeError("landing scratch identity changed during cleanup")
    paths = (link, backing, root)
    for path in paths:
        try:
            entry = path.lstat()
        except FileNotFoundError:
            continue
        if path == link and entry.st_reparse_tag != stat.IO_REPARSE_TAG_MOUNT_POINT:
            raise RuntimeError("landing TEMP is no longer a junction")
        if path == backing and successful_backing is not None:
            if entry.st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT or not os.path.samestat(successful_backing, entry):
                raise RuntimeError("landing TEMP backing identity changed during cleanup")
            remove_ordinary_contents(backing)
        path.rmdir()
    for path in paths:
        try:
            path.lstat()
        except FileNotFoundError:
            continue
        raise RuntimeError(f"landing TEMP entry still exists: {path}")


def main():
    if os.name != "nt" or sys.version_info < (3, 10):
        raise RuntimeError("the junction landing set requires Windows and Python 3.10 or later")
    parent = Path(os.environ["TEMP"]).resolve(strict=True)
    root = Path(tempfile.mkdtemp(prefix="dpl-", dir=parent))
    original = root.lstat()
    backing, link = root / "b", root / "j"
    backing_identity = None
    try:
        backing.mkdir()
        backing_identity = backing.lstat()
        # Only child environments change. All five inherit the same spelling as the real tempfile probe.
        env = dict(os.environ, TEMP=str(link), TMP=str(link), TMPDIR=str(link))
        make_junction(link, backing, os.environ)
        probe = invoke("junction TEMP probe", PYTHON + ["-c", TEMP_PROBE, str(link), str(backing)],
                       env, cwd=TESTS.parent, timeout=15)
        if probe.stdout.splitlines() != ["PASS LANDING_JUNCTION_TEMP_IDENTITY"]:
            raise RuntimeError("Python did not confirm the junction TEMP identity")
        receipts = [probe.stdout.strip(), run_units(SUPERVISOR, env)]
        receipts.extend(check_catalog(catalog, env) for catalog in CATALOGS)
        receipts.append(run_units(PIN_TEST, env))
    finally:
        primary_error = sys.exc_info()[1]
        try:
            # Failed checks may have left evidence for diagnosis. Only clear leftovers after success.
            clean(root, original, link, backing, backing_identity if primary_error is None else None)
        except (OSError, RuntimeError) as error:
            detail = f"landing TEMP cleanup failed at {root}: {error}"
            if primary_error is None:
                raise RuntimeError(detail) from error
            print(detail, file=sys.stderr, flush=True)
    print(*receipts, "PASS LANDING_JUNCTION_TEMP_CLEANUP", sep="\n", flush=True)


if __name__ == "__main__":
    try:
        main()
    except (OSError, RuntimeError, KeyError, subprocess.SubprocessError) as error:
        raise SystemExit(f"landing Python checks failed: {error}")
