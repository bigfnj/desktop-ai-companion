"""Directed controls for an actual registered trace pair. Supply the same six paths as a qualified comparison."""

import argparse
import contextlib
import copy
import hashlib
import io
import json
from pathlib import Path
import subprocess
import tempfile

import compare


def host_observation(args):
    """Run the real host without intermediate trace output and verify what it withheld against the physical on trace."""
    pets, converter = args.observe_host
    with tempfile.TemporaryDirectory(prefix="policy-host-off-") as scratch:
        path = Path(scratch) / "off.jsonl"
        command = [args.host_exe, "--shimeji-parity-run", args.scenario, pets, path, converter, "off"]
        child = subprocess.run(command, capture_output=True, timeout=120)
        assert child.returncode == 0, child.stdout + child.stderr
        on = [(json.loads(line), line) for line in args.host.read_bytes().splitlines()]
        off = [(json.loads(line), line) for line in path.read_bytes().splitlines()]
    a, b = on[-1][0], off[-1][0]
    ticks = json.loads(args.scenario.read_bytes())["ticks"]
    for header in (on[0][0], off[0][0]):
        assert header["build"]["engineSha256"] == compare.sha256_bytes(args.host_engine.read_bytes())
        assert header["build"]["exeSha256"] == compare.sha256_bytes(args.host_exe.read_bytes())
        assert header["scenario"]["sha256"] == compare.sha256_bytes(args.scenario.read_bytes())
    assert on[0][0]["runId"] != off[0][0]["runId"], "reused host run ID"
    for key in ("schema", "runtime", "scenario", "build", "tickMs", "dpiScale", "rng"):
        assert on[0][0][key] == off[0][0][key], "host observation header differs: " + key
    for footer in (a, b):
        assert (footer["type"], footer["status"], footer["ticks"]) == ("footer", "complete", ticks)
        assert type(footer["tapeExhausted"]) is bool
    assert a["tapeExhausted"] == b["tapeExhausted"]
    assert all(row["type"] == "state" and row["tick"] == ticks for row, _ in off[1:-1]), "HOST_TRACE_OFF_MODE"
    final = [line for row, line in on[1:-1] if row["type"] == "state" and row["tick"] == ticks]
    assert final and final == [line for _, line in off[1:-1]], "final states differ"
    assert a["states"] == sum(row["type"] == "state" for row, _ in on[1:-1]) and b["states"] == len(final)
    events = [(row, line) for row, line in on[1:-1] if row["type"] == "event"]
    digest = hashlib.sha256(b"".join(line + b"\n" for _, line in events)).hexdigest()
    draws = sum(row["kind"] == "rng-draw" for row, _ in events)
    assert a["events"] == b["unobservedEvents"] == len(events) and a["draws"] == b["unobservedDraws"] == draws
    assert b["draws"] == b["events"] == 0 and b["eventSequenceSha256"] == digest
    reconciliation = ("parity reconciliation window-effects, active-pending-membership checkpoints "
                      + str(ticks + 1) + " stateRecords final runId " + off[0][0]["runId"])
    assert child.stdout.decode("utf-8").splitlines().count(reconciliation) == 1, "off reconciliation missing"
    print("HOST_TRACE_OFF_MODE passed with", len(events), "events,", draws, "draws and", len(final), "final states")


def controls(args):
    scenario = compare.ScenarioInput(args.scenario.read_bytes(), args.scenario)
    entry = scenario.row
    assert entry is not None, "the test needs a signed scenario"
    original = [[json.loads(line) for line in path.read_bytes().splitlines()] for path in (args.oracle, args.host)]
    artifacts = {key: compare.sha256_bytes(path.read_bytes()) for key, path in
                 (("oracle", args.oracle_artifact), ("host", args.host_exe), ("host-engine", args.host_engine))}
    passed = []

    def case(name, change=None, supplied=scenario, bindings=artifacts, verdict=None, category=None,
             footprint=None, predicate=None, raw=None):
        traces = copy.deepcopy(original)
        if change:
            change(*traces)
        for trace in traces:
            footer = trace[-1]
            if not isinstance(footer, dict) or footer.get("type") != "footer":
                continue
            footer["states"] = sum(row.get("type") == "state" for row in trace[1:-1])
            footer["events"] = sum(row.get("type") == "event" for row in trace[1:-1])
            footer["draws"] = sum(row.get("kind") == "rng-draw" for row in trace[1:-1])
        result = compare.compare(*traces, scenario=supplied, artifacts=bindings)
        actual = (result["verdict"], result["class"])
        expected = (verdict, category)
        assert actual == expected, (name, actual, expected, result["findings"][:1])
        if footprint is not None:
            p = result["policy"]
            assert tuple(p[key] for key in ("footprintEvaluated", "footprintValid", "qualified")) == footprint, (name,p)
        if predicate:
            assert result["findings"][0].get("predicate") == predicate, (name, result)
        if raw:
            assert result["rawComparison"]["verdict"] == raw, (name, result["rawComparison"])
        passed.append(name)
        return result

    untested, invalid, residual = (False, False, False), (True, False, False), (True, True, False)
    good = case("qualified", verdict="policy:" + entry.id, footprint=(True,True,True))
    engine_sha = artifacts["host-engine"]
    assert compare.qualified_policy_success(good, engine_sha)
    assert not compare.qualified_policy_success(good, None), ("success-gate", "unsupplied engine")
    assert not compare.qualified_policy_success(good, "0" * 64), ("success-gate", "different supplied engine")
    bad = copy.deepcopy(good)
    bad["artifacts"]["host-engine"]["matched"] = 1
    assert not compare.qualified_policy_success(bad, engine_sha), ("success-gate", "artifact flag wire type")
    for key, value in (("qualified", False), ("entry", {}), ("packSha256", "0" * 64),
                       ("registry", "unverified"), ("candidates", {"host": good["policy"]["entry"]})):
        bad = copy.deepcopy(good)
        bad["policy"][key] = value
        assert not compare.qualified_policy_success(bad, engine_sha), ("success-gate", key)
    assert not compare.qualified_policy_success({"verdict":"policy:" + entry.id}, engine_sha)
    for label, target, key, value in (
            ("proof missing", "policy", "hostProof", {}),
            ("different loaded engine", "hostProof", "engineSha256", "0" * 64),
            ("incomplete proof scope", "hostProof", "scope", ["window-effects"]),
            ("unsupported proof claim", "hostProof", "noEffect", "proved")):
        bad = copy.deepcopy(good)
        obj = bad["policy"] if target == "policy" else bad["policy"]["hostProof"]
        obj[key] = value
        assert not compare.qualified_policy_success(bad, engine_sha), ("success-gate", label)
    if entry.id == "birth-cap":
        for key, value in (("declared", {"maximumCompanions": 18, "classicPets": 2}),
                           ("declared", {"maximumCompanions": 16.0, "classicPets": False}),
                           ("observed", ""), ("evidence", "proved")):
            bad = copy.deepcopy(good)
            bad["policy"]["capScope"][key] = value
            assert not compare.qualified_policy_success(bad, engine_sha), ("success-gate", "birth configuration", key)
    case("missing-scenario", supplied=None, bindings={}, verdict="unjudgeable", category="policy-scenario-required", footprint=untested)
    case("unavailable-engine", bindings=dict(artifacts, **{"host-engine":None}), verdict="unjudgeable",
         category="artifact-binding-required", footprint=untested)
    case("wrong-engine-before-missing-file", supplied=None, bindings=dict(artifacts, **{"host-engine":"0"*64}),
         verdict="unjudgeable", category="artifact-hash-mismatch", footprint=untested)
    for side in (0, 1, 2):
        def trace1(o, h):
            for index, trace in enumerate((o,h)):
                trace[0]["schema"] = compare.SCHEMA_TRACE
                if side != 2 and index != side:
                    trace[0]["scenario"]["sha256"] = "0"*64
        case("trace1-side-" + str(side), trace1, supplied=None, verdict="unjudgeable", category="scenario-invalid",
             footprint=untested, predicate="scenario-version-incompatible")

    def mismatch(o,h):
        state = next(row for row in reversed(h) if row["type"] == "state" and row["sid"] == "m1")
        state["lookRight"] = not state["lookRight"]
    case("unrelated-residual", mismatch, verdict="fail", category="state-mismatch", footprint=residual)

    def error(o,h,code):
        for trace in (o,h):
            first = next(i for i,r in enumerate(trace) if r.get("tick") == 6)
            trace.insert(first, {"type":"event", "tick":6, "sid":"m1", "kind":"error", "message":"synthetic evidence",
                                 "error":{"code":code,"lookup":None if code == "unclassified" else
                                          {"imageSet":"Alpha","behavior":"Absent"}, "via":[]}})
    case("unknown-error",lambda o,h:error(o,h,"unclassified"),verdict="unjudgeable",category="error-unclassified",footprint=residual)
    case("known-error",lambda o,h:error(o,h,"behavior-missing"),verdict="fail",category="policy-not-qualified",footprint=residual)
    def errors_and_mismatch(o,h):
        error(o,h,"unclassified")
        mismatch(o,h)
    case("unknown-with-later-mismatch",errors_and_mismatch,verdict="fail",category="state-mismatch",footprint=residual)

    def damage_delta(o,h):
        if entry.id == "birth-cap":
            next(r for r in h if r.get("kind") == "birth-refused")["reason"] = "other"
        elif entry.case == "window-minimize-off":
            next(r for r in o if r.get("kind") == "window-minimize")["extra"] = True
        else:
            next(r for r in o if r.get("kind") == "window-move")["to"][0] += 1
    case("incomplete-delta",damage_delta,verdict="fail",category="policy-not-qualified",footprint=invalid)
    def delta_and_mismatch(o,h):
        damage_delta(o,h)
        mismatch(o,h)
    case("footprint-before-residual",delta_and_mismatch,verdict="fail",category="policy-not-qualified",footprint=invalid,raw="fail")
    if entry.id == "birth-cap":
        def clone(o,h):
            s = next(r for r in o if r.get("type") == "state" and r["sid"] == "m1.b17" and r["tick"] == 9)
            s["lookRight"] = not s["lookRight"]
        case("removed-child-must-match-reference",clone,verdict="fail",category="policy-not-qualified",footprint=invalid)
        def ordinal(o,h):
            next(r for r in h if r.get("kind") == "birth-refused")["attempt"] = 16.0
        case("refusal-attempt-wire-type",ordinal,verdict="fail",category="policy-not-qualified",footprint=invalid)
    else:
        def same(o,h):
            o[:] = [r for r in o if r.get("kind") not in ("window-move","window-minimize")]
        frozen = case("equal-bodies-without-positive-effect",same,verdict="fail",category="policy-not-qualified",footprint=invalid,raw="exact")
        assert frozen["rawComparison"]["firstDivergence"] is None
    return passed


def cli_footprint_controls(args):
    """Edit a physical trace and require the actual command's exit, class and first failed requirement."""
    scenario = compare.ScenarioInput(args.scenario.read_bytes(), args.scenario)
    entry = scenario.row
    original = [[json.loads(line) for line in path.read_bytes().splitlines()] for path in (args.oracle, args.host)]
    passed = []
    with tempfile.TemporaryDirectory(prefix="policy-footprint-") as scratch:
        root = Path(scratch)
        paths = [root / "source.jsonl", root / "host.jsonl"]
        output = root / "verdict.json"
        cli = ["compare.py", *map(str, paths), "--scenario", str(args.scenario), "--host-exe", str(args.host_exe),
               "--host-engine", str(args.host_engine), "--oracle-artifact", str(args.oracle_artifact),
               "--json", str(output)]

        def check(label, runtime, select, change, detail, category="policy-not-qualified"):
            pair = copy.deepcopy(original)
            trace = pair[runtime]
            index = next(i for i, row in enumerate(trace) if select(row))
            change(trace, index)
            for path, rows in zip(paths, pair):
                footer = rows[-1]
                footer["states"] = sum(row["type"] == "state" for row in rows)
                footer["events"] = sum(row["type"] == "event" for row in rows)
                footer["draws"] = sum(row.get("kind") == "rng-draw" for row in rows)
                path.write_text("".join(json.dumps(row) + "\n" for row in rows), encoding="utf-8")
            output.unlink(missing_ok=True)
            diagnostic = io.StringIO()
            with contextlib.redirect_stdout(diagnostic), contextlib.redirect_stderr(diagnostic):
                code = compare.main(cli)
            report = json.loads(output.read_bytes())
            finding = next((item["message"] for item in report["findings"]), "")
            expected = (1, "fail") if category == "policy-not-qualified" else (2, "unjudgeable")
            assert (code, report["verdict"]) == expected and report["class"] == category and detail in finding, (
                label, code, report["verdict"], report["class"], finding)
            assert not report["policy"]["qualified"], label
            passed.append(label)

        def edit(key, value):
            def update(trace, index):
                trace[index][key] = value
            return update

        if entry.id == "birth-cap":
            for ordinal in (16, 17):
                def refusal(row):
                    return row.get("kind") == "birth-refused" and row.get("attempt") == ordinal

                for key, value in (("attempt", float(ordinal)), ("reason", "different"), ("child", "m1.b18"),
                                   ("ordinal", ordinal)):
                    check(f"refusal {ordinal} {key}", 1, refusal, edit(key, value), "'birth-refused'")
            def first_refusal(row):
                return row.get("kind") == "birth-refused" and row.get("attempt") == 16

            def swap_next(trace, index):
                trace[index], trace[index + 1] = trace[index + 1], trace[index]

            check("refusals out of order", 1, first_refusal, swap_next, "'attempt': 17")
            for ordinal in (16, 17):
                child = f"m1.b{ordinal}"
                def entry_event(row):
                    return row.get("kind") == "behavior" and row.get("sid") == child

                def request(row):
                    return row.get("kind") == "birth-request" and row.get("child") == child

                def activation(row):
                    return row.get("kind") == "birth-activate" and row.get("child") == child

                check(child + " forced entry missing", 0, entry_event, lambda trace, i: trace.pop(i), "'forced'")
                for key, value in (("attempt", float(ordinal)), ("ordinal", float(ordinal)),
                                   ("anchor", [640.0, 680]), ("anchor", [640, 680.0])):
                    check(f"{child} birth request {key} {value}", 0, request, edit(key, value), f"'{key}': {value}")
                check(child + " activation missing", 0, activation, lambda trace, i: trace.pop(i), "'birth-activate'")
                for tick in (6, 7):
                    def child_state(row):
                        return row["type"] == "state" and row["sid"] == child and row["tick"] == tick

                    pose = {"image": "img/Alpha/shime5.png", "imageRight": None, "index": 0}
                    for key, value in (("actionAge", 12), ("lookRight", True), ("vars", {"other": 1}),
                                       ("pose", pose), ("poseAnchor", [31, 64]), ("origin", [609, 616]),
                                       ("visible", tick == 6)):
                        check(f"{child} tick {tick} {key}", 0, child_state, edit(key, value),
                              f"{child} differs from same-age m1.b1 in {key}")
        else:
            effect = "window-minimize" if entry.case == "window-minimize-off" else "window-move"
            ticks = {"window-minimize-off": (6,), "window-carry-off": range(1, 71),
                     "window-throw-off": range(1, 11)}[entry.case]
            source_effect = next(r for r in original[0] if r.get("kind") == effect)
            first_tick = source_effect["tick"]
            def first_host_state(row):
                return row.get("type") == "state" and row["tick"] == first_tick

            check("unexpected host " + effect, 1, first_host_state,
                  lambda trace, i: trace.insert(i, copy.deepcopy(source_effect)), repr(effect))
            def skipped_action(trace, index):
                trace[index]["action"] = "Stand"

            check("host skipped base action", 1, first_host_state, skipped_action, "expected ")
            for tick in ticks:
                def at_tick(row):
                    return row.get("kind") == effect and row["tick"] == tick

                check(f"{effect} missing tick {tick}", 0, at_tick, lambda trace, i: trace.pop(i), repr(effect))
                check(f"{effect} wrong sid at {tick}", 0, at_tick, edit("sid", "m2"), "'sid': 'm2'")
                if tick == 1:
                    check(effect + " boolean tick", 0, at_tick, edit("tick", True), "'tick': True")
                if effect == "window-move":
                    for key in ("from", "to"):
                        for edge in range(4):
                            def shift(trace, index):
                                trace[index][key][edge] += 1
                            check(f"tick {tick} {key}[{edge}]", 0, at_tick, shift, repr(effect))
                else:
                    check("minimize with payload", 0, at_tick, edit("rect", [300, 200, 600, 500]), repr(effect))
    return passed


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("These tests require Python assertions")
    parser = argparse.ArgumentParser(description=__doc__)
    for flag in ("--scenario","--oracle","--host","--oracle-artifact","--host-exe","--host-engine"):
        parser.add_argument(flag, type=Path, required=True)
    parser.add_argument("--observe-host", nargs=2, metavar=("PETS", "CONVERTER"), type=Path,
                        help="run the observation proof for the supplied host trace")
    args = parser.parse_args()
    if args.observe_host:
        host_observation(args)
    else:
        checks = controls(args) + cli_footprint_controls(args)
        print(f"{len(checks)} controls passed: " + ", ".join(checks))
