"""Exercise registered producer refusals through the V1 CLI with ordinary files in isolated TEMP."""

import argparse
from contextlib import ExitStack, redirect_stderr, redirect_stdout
import json
import os
from pathlib import Path
import shutil
import sys
from unittest.mock import patch

import oracle


CASE = "S-cap-at-01"
NEXT = CASE + "_next"
INPUTS = Path(__file__).resolve().parents[1] / "policy" / "inputs"
SENTINEL = b"existing output\n"
CASES = {"occupied": "occupied-run-folder", "unregistered": "scenario-not-registered",
         "unregistered-empty": "scenario-not-registered",
         "wrong-pack": "pack-not-registered", "absent-pack": "pack-invalid", "syntax": "scenario-input-unreadable",
         "late-header.json": "occupied-run-folder", "late-launch.json": "occupied-run-folder", "late-trace": "occupied-run-folder",
         "changed-scenario": "scenario-input-changed", "changed-pack": "pack-input-changed"}


def seed(path):
    with path.open("xb") as stream:
        stream.write(SENTINEL)


def exercise(args, mode, expected):
    base = args.evidence / mode
    inputs, output = base / "inputs", base / "out"
    inputs.mkdir(parents=True)
    template = (INPUTS / (CASE + ".json")).read_bytes()
    source = INPUTS / "packs" / "breed-cap"
    clean = json.loads(template)
    clean.update(schema="shimeji-parity-scenario/1", id=NEXT, pack="packs/next", ticks=3)
    del clean["policy"]
    shutil.copytree(source, inputs / "packs" / "next")
    (inputs / (NEXT + ".json")).write_text(json.dumps(clean), encoding="utf-8")
    selected = inputs / (CASE + ".json")
    if mode == "syntax":
        selected.write_bytes(b"{")
    elif mode in {"unregistered", "unregistered-empty"}:
        selected.write_bytes(template + b" ")
    else:
        selected.write_bytes(template)
    if mode != "absent-pack":
        shutil.copytree(source, inputs / "packs" / "breed-cap")
    if mode == "wrong-pack":
        (inputs / "packs" / "breed-cap" / "extra.txt").write_bytes(b"other data")

    actual_prepare, actual_open, actual_command = oracle.v1_prepare, oracle.new_case_file, oracle.command
    actual_copy = oracle.v1_copy_pack
    seeded = []
    def plant(path):
        seed(path)
        seeded.append(path)

    def prepare(producer_args, root):
        case_directory, _ = oracle.v1_run_directory(root, CASE)
        if mode in {"occupied", "unregistered", "wrong-pack"}:
            case_directory.mkdir()
            plant(case_directory / "trace.jsonl")
        return actual_prepare(producer_args, root)

    def open_file(path):
        if path.parent.name == CASE and mode == "late-" + path.name:
            plant(path)
        return actual_open(path)

    def command(argv, cwd, **options):
        if oracle.V1_MAIN_CLASS in argv and Path(argv[-2]) == selected:
            if mode == "late-trace":
                plant(Path(argv[-1]))
            elif mode == "changed-scenario":
                # Replace only the description in the admitted bytes, leaving even the formatting intact.
                original = json.loads(template)["description"].encode("utf-8")
                assert template.count(original) == 1
                selected.write_bytes(template.replace(original, b"changed description"))
        return actual_command(argv, cwd, **options)

    def copy_pack(files, workdir):
        if mode == "changed-pack" and workdir.parent.name == CASE:
            member = inputs / "packs" / "breed-cap" / "img" / "Alpha" / "conf" / "actions.xml"
            with member.open("ab") as stream:
                stream.write(b"\n")
        return actual_copy(files, workdir)

    argv = ["oracle.py", "v1", "--cache-root", str(args.cache_root), "--jdk-root", str(args.jdk_root),
            "--output-root", str(output), "--shared-root", str(inputs), "--only", CASE,
            "--data-root", os.environ["DESKTOP_AI_COMPANION_DATA_ROOT"], "--temp-root", os.environ["TEMP"]]
    with ExitStack() as stack:
        for name, replacement in (("v1_prepare", prepare), ("new_case_file", open_file),
                                  ("command", command), ("v1_copy_pack", copy_pack)):
            stack.enter_context(patch.object(oracle, name, replacement))
        stack.enter_context(patch.object(sys, "argv", argv))
        log = stack.enter_context((base / "producer.log").open("x", encoding="utf-8"))
        stack.enter_context(redirect_stderr(log))
        stack.enter_context(redirect_stdout(log))
        try:
            oracle.main()
        except SystemExit as status:
            assert status.code == 2, ("ORACLE_CASE_EXIT", mode, status.code)
        else:
            raise AssertionError(("ORACLE_CASE_EXIT", mode, 0))
    report = json.loads((output / "v1-latest.json").read_bytes())
    assert report["requested"] == [CASE, NEXT], (mode, report["requested"])
    first, second = report["results"]
    assert (first["scenario"], first["status"], first["predicate"], first["trace"]) == (
        CASE, "input-refused", expected, None), ("ORACLE_CASE_REFUSAL_ORDER", mode, first)
    assert second["scenario"] == NEXT and second["status"] == "complete" and Path(second["trace"]).is_file()
    assert report["exit_code"] == 2 and json.loads((Path(report["evidence"]) / "results.json").read_bytes()) == report
    case_directory, _ = oracle.v1_run_directory(Path(report["evidence"]), CASE)
    for path in seeded:
        assert path.is_file() and path.read_bytes() == SENTINEL, ("ORACLE_OUTPUT_PRESERVED", mode, path.name)
    if mode in {"occupied", "unregistered", "wrong-pack", "late-trace", "late-header.json", "late-launch.json"}:
        assert len(seeded) == 1, (mode, seeded)
    trace = case_directory / "trace.jsonl"
    assert trace in seeded or not trace.exists(), ("ORACLE_CASE_HAS_NEW_TRACE", mode, trace)
    if mode in {"occupied", "unregistered", "wrong-pack"}:
        assert list(case_directory.iterdir()) == seeded
    elif mode == "unregistered-empty":
        assert not case_directory.exists(), ("ORACLE_UNREGISTERED_OUTPUT_DIRECTORY", case_directory)
    if mode in {"late-trace", "changed-scenario"}:
        launched = json.loads((case_directory / "launch.json").read_bytes())
        assert launched["exit_code"] == 2 and "V1_INPUT_REFUSED " + expected in launched["stderr"].splitlines()
        if mode == "changed-scenario":
            assert "-Dshimeji.parity.scenarioSha256=" + oracle.sha(template) in launched["argv"]
    elif mode == "changed-pack":
        assert not (case_directory / "header.json").exists() and not (case_directory / "launch.json").exists()
    elif mode == "occupied":
        assert str(case_directory) in first["detail"], first
    print(mode, expected, "preserved, later scenario completed, exit 2", flush=True)


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("These tests require Python assertions")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cache-root", type=Path, required=True)
    parser.add_argument("--jdk-root", type=Path, required=True)
    parser.add_argument("--evidence", type=Path, required=True)
    parser.add_argument("--only", choices=CASES)
    args = parser.parse_args()
    if Path(os.environ["TEMP"]).resolve() not in args.evidence.resolve().parents:
        parser.error("--evidence must be a new folder under isolated TEMP")
    args.evidence.mkdir()
    for mode, expected in CASES.items():
        if args.only is None or mode == args.only:
            exercise(args, mode, expected)
