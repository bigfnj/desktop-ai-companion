"""Reserve private scratch for a Worker or Network test and finalize its exact fixture keys after exit."""
import os
from pathlib import Path
import subprocess
import sys
import uuid

RUN_VARIABLE = "AGENTBROKER_TEST_KEY_MANIFEST"
SUITES = {"AgentBroker.Worker.Tests", "AgentBroker.Network.Tests"}


def stop_owned_tree(process):
    """Report whether the owned tree was stopped before its direct child was reaped."""
    if process.poll() is not None:
        # A wrapper can exit while a descendant still owns a fixture.
        return False
    if os.name == "nt":
        stopped = subprocess.run(["taskkill", "/PID", str(process.pid), "/T", "/F"],
                                 stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                 stderr=subprocess.DEVNULL, timeout=20, check=False)
        if stopped.returncode:
            if process.poll() is None:
                raise RuntimeError(f"Could not stop the owned process tree: taskkill returned {stopped.returncode}.")
            return False
    else:
        process.kill()
    process.wait(timeout=20)
    return True


class FixtureKeyRun:
    def __init__(self, repository, arguments, env=None, report=None, launcher=None):
        self.env = env
        self.report = report
        self.launcher = launcher or ["dotnet"]
        self.assembly = None
        self.root = None
        self.reaped = True
        if os.name != "nt" or len(arguments) < 2 or arguments[0] != "dotnet":
            return
        assembly = Path(repository, arguments[1]).absolute()
        if (assembly.suffix.lower() != ".dll" or assembly.stem not in SUITES or
                assembly.parent != Path(repository, "tests", assembly.stem, "bin", "Release", "net10.0-windows")):
            return
        self.assembly = assembly
        self.env = dict(os.environ if env is None else env)
        token = uuid.uuid4().hex
        self.root = assembly.parent / "scratch" / ("run-" + token)
        self.env[RUN_VARIABLE] = str(self.root / "key-intents.jsonl")
        self.env["DESKTOP_AI_COMPANION_SELFTEST_NO_REAL_INPUT"] = "1"
        self.env["MSBUILDDISABLENODEREUSE"] = "1"
        self.supervisor_env = self.env.copy()

    def __enter__(self):
        if self.assembly:
            self.root.parent.mkdir(exist_ok=True)
            if self.root.parent.resolve() != self.root.parent:
                raise OSError("Fixture key supervisor refuses a redirected scratch directory")
            self.root.mkdir(exist_ok=False)
            self._supervisor("prepare")
            temp = self.root / "process" / "temp"
            data = self.root / "process" / "data"
            self.env.update(TEMP=str(temp), TMP=str(temp), DESKTOP_AI_COMPANION_DATA_ROOT=str(data))
        return self

    def _supervisor(self, operation):
        result = subprocess.run([*self.launcher, str(self.assembly), "--fixture-key-supervisor", operation],
                                env=self.supervisor_env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                stderr=subprocess.STDOUT, timeout=45, check=False)
        if operation == "finish":
            if self.report is None:
                print(result.stdout.decode("utf-8", errors="replace").strip(), file=sys.stderr)
            else:
                with self.report.open("xb") as stream:
                    stream.write(result.stdout)
        if result.returncode:
            detail = result.stdout.decode("utf-8", errors="replace").strip()
            raise RuntimeError(f"Fixture key {operation} returned {result.returncode} for {self.root}: {detail}")

    def run(self, command, timeout, **options):
        if self.assembly is None:
            return subprocess.run(command, timeout=timeout, env=self.env, check=False, **options)
        process = subprocess.Popen(command, env=self.env, **options)
        return subprocess.CompletedProcess(command, self.wait(process, timeout))

    def wait(self, process, timeout, stop_tree=stop_owned_tree):
        try:
            return process.wait(timeout=timeout)
        except BaseException as interrupted:
            self.reaped = False
            try:
                self.reaped = stop_tree(process)
                if not self.reaped and self.assembly is not None:
                    interrupted.add_note("The wrapper exited without confirmation that its descendants stopped.")
            except (OSError, RuntimeError, subprocess.SubprocessError) as cleanup:
                if self.assembly is None:
                    raise
                interrupted.add_note(f"Owned process tree stop unconfirmed: {cleanup}")
            raise

    def __exit__(self, error_type, error, trace):
        if self.assembly:
            if not self.reaped:
                detail = f"Fixture key audit deferred because tree exit is unconfirmed. Retained {self.env[RUN_VARIABLE]}"
                if error is not None:
                    error.add_note(detail)
                print(detail, file=sys.stderr)
                return
            try:
                self._supervisor("finish")
            except (OSError, RuntimeError, subprocess.SubprocessError) as cleanup:
                if error is None:
                    raise
                print(str(cleanup), file=sys.stderr)
        return False
