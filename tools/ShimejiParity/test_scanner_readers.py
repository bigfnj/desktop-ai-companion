"""Check comparer and oracle CLI dispatch against the shared scanner fixture in isolated TEMP."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys


HERE = Path(__file__).resolve().parent
SCANNER_SHA = "1d0b5b24a0bc60b10be325345aadd33ba6f2456bf806ad8e42fa335621908c6e"

def python_outcome(raw, candidate):
    if candidate:
        return "scenario-not-registered"
    try:
        json.loads(raw.decode("utf-8"))
    except UnicodeDecodeError:
        return "read"
    except json.JSONDecodeError:
        return "syntax"
    return "scenario-invalid"


def run(argv, log):
    child = subprocess.run(list(map(str, argv)), stdin=subprocess.DEVNULL, capture_output=True, timeout=120)
    data = child.stdout + b"\n" + child.stderr
    log.write_bytes(data)
    return child.returncode, data.decode("utf-8", errors="replace")


def exercise(args):
    raw_fixture = (HERE / "policy/SCANNER-CONTROLS.json").read_bytes()
    assert hashlib.sha256(raw_fixture).hexdigest() == SCANNER_SHA
    rows = json.loads(raw_fixture)["vectors"]
    names = {r["name"] for r in rows}
    assert len(rows) == len(names) == 51
    python = [sys.executable, "-B", "-X", "utf8"]
    work = args.evidence
    logs = work / "logs"
    logs.mkdir(parents=True)
    sets = {key: {} for key in ("legacy", "typed")}
    for group in sets:
        (work / group).mkdir()
    facts = []
    for index, row in enumerate(rows):
        name = row["name"]
        raw = bytes.fromhex(row["inputHex"])
        py = python_outcome(raw, row["candidate"])
        group = "legacy" if py == "scenario-invalid" else "typed"
        ident = f"S-scanner-{index:02d}"
        sets[group][ident] = py
        scenario = work / group / (ident + ".json")
        scenario.write_bytes(raw)
        trace, report = work / (ident + ".jsonl"), work / (ident + "-report.json")
        code, message = run([*python, HERE / "comparer/compare.py", trace, trace, "--scenario", scenario, "--json", report],
                            logs / (ident + "-compare.log"))
        assert code == 2 and "Traceback" not in message, (name, code, message)
        if py in ("read", "syntax"):
            assert "scenario-input-unreadable " + py + ":" in message and not report.exists(), (name, py, message)
        else:
            result = json.loads(report.read_bytes())
            assert result["class"] == "scenario-invalid" and result["verdict"] == "unjudgeable", (name, py, result)
            assert result["findings"][0].get("predicate") == (py if row["candidate"] else None), (name, py, result)
        facts.append({"name": name, "outcome": py, "input": ident})
    for group, cases in sets.items():
        output = work / (group + "-batch")
        argv = [*python, HERE / "oracle/oracle.py", "v1", "--cache-root", args.cache_root, "--jdk-root", args.jdk_root,
                "--output-root", output, "--shared-root", work / group, "--only", ",".join(cases),
                "--data-root", os.environ["DESKTOP_AI_COMPANION_DATA_ROOT"], "--temp-root", os.environ["TEMP"]]
        code, message = run(argv, logs / (group + "-oracle.log"))
        assert code == (2 if group == "typed" else 0) and "Traceback" not in message, (group, code, message)
        batch = json.loads((output / "v1-latest.json").read_bytes())
        assert batch["requested"] == sorted(cases) == [r["scenario"] for r in batch["results"]], group
        for result in batch["results"]:
            ident = result["scenario"]
            outcome = cases[ident]
            assert result["trace"] is None and not (Path(batch["evidence"]) / ident / "trace.jsonl").exists()
            if outcome == "scenario-invalid":
                assert result["status"] == outcome and "predicate" not in result, (ident, result)
            else:
                assert result["status"] == "input-refused" and result["exit_code"] == 2, (ident, result)
                if outcome in ("read", "syntax"):
                    assert result["predicate"] == "scenario-input-unreadable" and outcome + ":" in result["detail"], (ident, result)
                else:
                    assert result["predicate"] == outcome, (ident, result)
    (work / "verified.json").write_text(json.dumps(facts, indent=2), encoding="utf-8")
    print(f"Verified {len(facts)} shared vectors through each CLI. Oracle legacy-only batch retained exit 0.")


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("These tests require Python assertions")
    parser = argparse.ArgumentParser(description=__doc__)
    for arg in ("--jdk-root", "--cache-root", "--evidence"):
        parser.add_argument(arg, type=Path, required=True)
    args = parser.parse_args()
    if Path(os.environ["TEMP"]).resolve() not in args.evidence.resolve().parents:
        parser.error("--evidence must be a new folder under isolated TEMP")
    args.evidence.mkdir()
    exercise(args)
