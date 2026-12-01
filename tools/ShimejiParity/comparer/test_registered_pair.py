"""Directed controls for an actual registered trace pair. Supply the same six paths as a qualified comparison."""

import argparse
import contextlib
import copy
import hashlib
import io
import json
from pathlib import Path
import subprocess
import sys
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
    for owner in ("oracle", "host", "both"):
        def legacy_headers(oracle, host):
            for runtime, trace in (("oracle", oracle), ("host", host)):
                trace[0]["schema"] = compare.SCHEMA_TRACE
                if owner not in ("both", runtime):
                    trace[0]["scenario"]["sha256"] = "0" * 64

        label = "trace1-claim-" + owner
        result = case(label, legacy_headers, supplied=None, verdict="unjudgeable", category="scenario-invalid",
                      footprint=untested, predicate="scenario-version-incompatible")
        expected_owners = {"oracle", "host"} if owner == "both" else {owner}
        assert set(result["policy"]["candidates"]) == expected_owners, (label, result["policy"])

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


def cli_precedence_controls(args):
    """Present competing defects to a fresh comparer process and check the first decision."""
    original = [[json.loads(line) for line in p.read_bytes().splitlines()] for p in (args.oracle, args.host)]
    flags = {"oracle": "--oracle-artifact", "host": "--host-exe", "host-engine": "--host-engine"}
    files = {"oracle": args.oracle_artifact, "host": args.host_exe, "host-engine": args.host_engine}
    passed = []
    with tempfile.TemporaryDirectory(prefix="policy-precedence-") as scratch:
        root = Path(scratch)
        paths = [root / "source.jsonl", root / "host.jsonl"]
        report = root / "report.json"
        missing = root / "missing.bin"
        wrong = root / "wrong.bin"
        wrong.write_bytes(b"different artifact\n")

        def run(label, category, *, change=None, scenario=True, replacements=None, detail=None, predicate=None,
                verdict="unjudgeable", footprint_valid=None, expected_message=None):
            traces = copy.deepcopy(original)
            if change is not None:
                change(*traces)
            for path, trace in zip(paths, traces):
                path.write_bytes(b"".join(json.dumps(row).encode("utf-8") + b"\n" for row in trace))
            argv = [sys.executable, "-B", "-X", "utf8", Path(compare.__file__), *paths, "--json", report]
            if scenario:
                argv.extend(["--scenario", args.scenario])
            for key, path in {**files, **(replacements or {})}.items():
                if path is not None:
                    argv.extend([flags[key], path])
            report.unlink(missing_ok=True)
            child = subprocess.run(argv, capture_output=True, timeout=60)
            assert child.returncode == (2 if verdict == "unjudgeable" else 1) and report.is_file(), (
                label, child.returncode, child.stdout[-350:], child.stderr[-350:])
            result = json.loads(report.read_bytes())
            first = result["findings"][0]
            assert (result["verdict"], result["class"]) == (verdict, category), (label, result)
            assert first.get("predicate") == predicate and (detail is None or detail in first["message"]), (label, first)
            if expected_message is not None:
                assert first["message"] == expected_message, (label, first["message"], expected_message)
            for key, file in (replacements or {}).items():
                fact = result["artifacts"][key]
                expected = {"supplied": file is not None, "readable": file == wrong,
                            "matched": False if file == wrong else None}
                assert fact == expected, (label, key, fact, expected)
            policy = result["policy"]
            assert policy["qualified"] is False and policy["footprintEvaluated"] is (footprint_valid is not None), (label, policy)
            assert policy["footprintValid"] is (footprint_valid is True), (label, policy)
            passed.append(label)

        def change_version(source, host):
            source[0]["schema"] = compare.SCHEMA_TRACE

        def unreadable_header(source, host):
            source[0] = {}

        def both_legacy(source, host):
            for trace in (source, host):
                trace[0]["schema"] = compare.SCHEMA_TRACE

        def disagree_legacy(source, host):
            both_legacy(source, host)
            host[0]["scenario"]["sha256"] = "0" * 64

        run("mixed versions precede registered missing input", "trace-version-mismatch", change=change_version, scenario=False)
        run("missing header precedes registered missing input", "missing-field", change=unreadable_header, scenario=False)
        for label, change in (("equal legacy digests", both_legacy), ("different legacy digests", disagree_legacy)):
            run(label, "scenario-invalid", change=change, predicate="scenario-version-incompatible")

        for field, category in (("sha256", "scenario-hash-mismatch"), ("packSha256", "pack-hash-mismatch")):
            def cross(source, host):
                host[0]["scenario"][field] = "0" * 64
            run("cross " + field + " before missing file", category, change=cross, scenario=False,
                replacements={"host-engine": missing})

        def cross_rng(source, host):
            host[0]["rng"]["values"].append(0.25)

        def cross_ticks(source, host):
            footer = host[-1]
            footer["ticks"] -= 1
            host[1:-1] = [row for row in host[1:-1] if row["tick"] <= footer["ticks"]]
            footer["states"] = sum(row["type"] == "state" for row in host)
            footer["events"] = sum(row["type"] == "event" for row in host)
            footer["draws"] = sum(row.get("kind") == "rng-draw" for row in host)

        run("cross RNG before missing file", "scenario-hash-mismatch", change=cross_rng, scenario=False)
        run("cross ticks before missing file", "tick-count-mismatch", change=cross_ticks, scenario=False)
        run("missing file before missing engine", "policy-scenario-required", scenario=False,
            replacements={"host-engine": missing})
        run("wrong engine outranks unreadable EXE", "artifact-hash-mismatch", scenario=False,
            replacements={"host": missing, "host-engine": wrong},
            expected_message="the host-engine artefact given is not the one the trace names")
        run("wrong EXE outranks unreadable JAR", "artifact-hash-mismatch", scenario=False,
            replacements={"oracle": missing, "host": wrong},
            expected_message="the host artefact given is not the one the trace names")

        def bad_start_and_timeout(source, host):
            next(row for row in host if row.get("type") == "state" and row["tick"] == 0)["pending"] = True
            host[-1]["status"] = "timeout"

        for key in files:
            for suffix, value in (("omitted", None), ("unreadable", missing)):
                run(key + " " + suffix + " before starter", "artifact-binding-required", change=bad_start_and_timeout,
                    replacements={key: value}, expected_message="unavailable primary artifacts: " + key)
        run("all unavailable in order", "artifact-binding-required", change=bad_start_and_timeout,
            replacements=dict.fromkeys(files, missing), expected_message="unavailable primary artifacts: oracle, host, host-engine")
        run("starter before timeout", "scenario-start-mismatch", change=bad_start_and_timeout)

        def damage_footprint(source, host):
            if original[0][0]["scenario"]["id"] == "S-cap-at-01":
                next(r for r in host if r.get("kind") == "birth-refused")["reason"] = "different"
            else:
                next(r for r in source if r.get("kind") in ("window-move", "window-minimize"))["extra"] = True

        def timeout_with_damage(source, host):
            damage_footprint(source, host)
            host[-1]["status"] = "timeout"

        def exhaust_with_damage(source, host):
            damage_footprint(source, host)
            tape = host[0]["rng"]["values"]
            template = next(r for r in host if r.get("kind") == "rng-draw")
            # Keep the run internally valid and its declared tape unchanged. Add one draw beyond its end.
            for occurrence in range(host[-1]["draws"] + 1, len(tape) + 2):
                value = tape[occurrence - 1] if occurrence <= len(tape) else 0.5
                host.insert(-1, dict(template, tick=host[-1]["ticks"], occurrence=occurrence, value=value))
                host[-1]["events"] += 1
                host[-1]["draws"] += 1
            host[-1]["tapeExhausted"] = True

        run("timeout before bad footprint", "timeout", change=timeout_with_damage)
        run("exhaustion before bad footprint", "rng-tape-exhausted", change=exhaust_with_damage, verdict="fail")

        def error_and_state(source, host, code):
            for trace in (source, host):
                index = next(i for i, row in enumerate(trace) if row.get("tick") == 6)
                lookup = None if code == "unclassified" else {"imageSet": "Alpha", "behavior": "Absent"}
                trace.insert(index, {"type": "event", "tick": 6, "sid": "m1", "kind": "error",
                                     "message": "synthetic control", "error": {"code": code, "lookup": lookup, "via": []}})
                trace[-1]["events"] += 1
            state = next(row for row in reversed(host) if row.get("type") == "state" and row["sid"] == "m1")
            state["lookRight"] = not state["lookRight"]

        for code in ("unclassified", "behavior-missing"):
            def residual(source, host):
                error_and_state(source, host, code)
            run(code + " leaves later mismatch visible", "state-mismatch", change=residual, verdict="fail",
                footprint_valid=True, detail="lookRight")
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

            for key, value, detail, category in (
                    ("type", "refusal", "unknown record type 'refusal'", "malformed"),
                    ("tick", 6.0, "event 'birth-refused'", "missing-field"),
                    ("sid", "m2", "'sid': 'm2'", "policy-not-qualified"),
                    ("kind", "birth-refusal", "event 'birth-refusal'", "missing-field")):
                check("first refusal envelope " + key, 1, first_refusal, edit(key, value), detail, category)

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

            check("host skipped base action", 1, first_host_state, skipped_action, f"host tick {first_tick}: expected ")
            if effect == "window-move":
                def duplicate_move(trace, index):
                    trace.insert(index + 1, copy.deepcopy(trace[index]))

                check("extra duplicate window-move", 0, lambda row: row.get("kind") == effect,
                      duplicate_move, f"'tick': {first_tick}")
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
        checks = controls(args) + cli_precedence_controls(args) + cli_footprint_controls(args)
        print(f"{len(checks)} controls passed: " + ", ".join(checks))
