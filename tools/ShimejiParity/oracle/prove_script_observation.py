"""Check the four physical traces from one producer under CONTRACT sections 10.5.3 and 12.5."""
import argparse
import hashlib
import json
from pathlib import Path
import sys
import uuid
from copy import copy


def require(condition, reason):
    if not condition:
        raise ValueError(reason)


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "duplicate JSON field " + key)
        result[key] = value
    return result


def canonical(value):
    # JSON spelling separates Boolean from integer and integer from float even when Python compares them equal.
    return json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=False, allow_nan=False)


def read_trace(path):
    physical = path.read_bytes().splitlines()
    rows = [json.loads(line, object_pairs_hook=unique_object) for line in physical]
    require(len(rows) >= 2 and rows[0].get("type") == "header" and rows[-1].get("type") == "footer",
            "incomplete trace " + str(path))
    return physical, rows


def verify_recording_modes(traced_footer, withheld_footer):
    require(not {"unobservedEvents", "unobservedDraws"}.intersection(traced_footer),
            "trace-on carries a trace-off counter")
    for field in ("draws", "events"):
        require(type(withheld_footer.get(field)) is int and withheld_footer[field] == 0,
                "trace-off " + field + " must be integer zero")


def prove_pair(driver, compare, traced, withheld, enabled, expected_scenario, rng, ticks):
    raw, on = traced
    _, off = withheld
    verify_recording_modes(on[-1], off[-1])
    runtime = on[0]["runtime"]
    require(runtime in ("oracle", "host"), "unknown runtime")
    try:
        compare.load_trace([line.decode("utf-8") for line in raw], runtime)
    except compare.Unjudgeable as failure:
        raise ValueError(f"{runtime} {failure.cls}: {failure}") from failure
    for rows in (on, off):
        header, footer = rows[0], rows[-1]
        require(header["schema"] == "shimeji-parity-trace/2" and canonical(header["scenario"]) == canonical(expected_scenario)
                and canonical(header["rng"]) == canonical(rng), "scenario, pack, RNG or schema differs")
        if enabled:
            require(type(header.get("scriptSites")) is int and header["scriptSites"] == 1, "source capability missing")
        else:
            require("scriptSites" not in header, "source capability present in disabled run")
        require(footer.get("status") == "complete" and type(footer.get("ticks")) is int and footer["ticks"] == ticks,
                "run did not complete the requested ticks")
        states = sum(row.get("type") == "state" for row in rows[1:-1])
        require(type(footer.get("states")) is int and footer["states"] == states, "state count differs")
    driver.v2_observation_tally(on, off)
    for field in ("draws", "events"):
        count = on[-1][field]
        require(type(count) is int and off[-1]["unobserved" + field.title()] == count, "withheld " + field + " differ")
    final = [r for r in on[1:-1] if r.get("type") == "state" and r["tick"] == ticks]
    require(canonical(final) == canonical(off[1:-1]), "trace-off final states differ")
    event_bytes = (line + b"\n" for line, row in zip(raw, on) if row.get("type") == "event")
    digest = hashlib.sha256(b"".join(event_bytes)).hexdigest()
    require(off[-1].get("eventSequenceSha256") == digest, "withheld event digest differs from written bytes")
    if runtime == "oracle" or "eventSequenceSha256" in on[-1]:
        require(on[-1].get("eventSequenceSha256") == digest, "traced event digest differs from written bytes")
    return digest


def observable_record(row):
    if row.get("type") == "event" and row.get("kind") == "rng-draw" and row.get("site") == "script:draw":
        return {key: value for key, value in row.items() if key not in ("scriptSite", "unresolved")}
    return row


def compare_observed(enabled, disabled):
    """Compare all records in physical order, preserving JSON types and every non-provenance field."""
    for key in ("draws", "events", "states", "tapeExhausted"):
        require(canonical(enabled[-1][key]) == canonical(disabled[-1][key]), "observer changed footer field " + key)
    require(len(enabled) == len(disabled), "observer changed record count")
    for index, (left, right) in enumerate(zip(enabled[1:-1], disabled[1:-1]), 2):
        require(canonical(observable_record(left)) == canonical(observable_record(right)),
                "observer changed ordered record at line " + str(index))


def prove(scenario_path, enabled_on, enabled_off, disabled_on, disabled_off, driver=None):
    if driver is None:
        import oracle as driver
    compare = driver.comparer()
    scenario_bytes = scenario_path.read_bytes()
    scenario = json.loads(scenario_bytes, object_pairs_hook=unique_object)
    try:
        admission = compare.ScenarioInput(scenario_bytes, scenario_path)
        compare.validate_scenario(admission if admission.row is not None else scenario)
        pack_sha = compare.pack_sha256(str(scenario_path.parent / scenario["pack"]))
        admission.check_pack(pack_sha)
    except compare.Unjudgeable as failure:
        raise ValueError(f"{failure.cls}: {failure}") from failure
    expected = {"id": scenario["id"], "sha256": admission.sha, "packSha256": pack_sha}
    paths = (enabled_on, enabled_off, disabled_on, disabled_off)
    traces = [read_trace(path) for path in paths]
    headers = [rows[0] for _, rows in traces]
    ids = [h.get("runId") for h in headers]
    require(all(isinstance(i, str) and i for i in ids) and len(set(ids)) == 4, "four distinct run IDs required")
    for field in ("schema", "runtime", "scenario", "build", "tickMs", "dpiScale", "rng"):
        require(len({canonical(h[field]) for h in headers}) == 1, "four-mode binding differs in " + field)
    digests = [prove_pair(driver, compare, traces[i], traces[i + 1], i == 0, expected, scenario["rng"], scenario["ticks"])
               for i in (0, 2)]
    enabled, disabled = traces[0][1], traces[2][1]
    compare_observed(enabled, disabled)
    draws = [r for r in enabled[1:-1] if r.get("kind") == "rng-draw" and r.get("site") == "script:draw"]
    require(draws, "fixture did not exercise a script draw")
    return dict(scenario=expected, runtime=headers[0]["runtime"], build=headers[0]["build"], runIds=ids,
                eventDigests=digests, scriptDraws=draws, draws=enabled[-1]["draws"], states=enabled[-1]["states"])


def verify_fixture(case, result, records):
    actions = "Alpha|img/Alpha/conf/actions.xml|/Mascot[1]/ActionList[1]/Action"
    group = "Alpha|img/Alpha/conf/behaviors.xml|/Mascot[1]/BehaviorList[1]/Condition[1]"
    unresolved = result["runtime"] == "oracle"
    sites = {
        "skip": [(actions + "[2]", "Sound", 2)],
        "guards": [(group, "Condition", 1), (group + "/Behavior[1]", "Condition", 1)],
        "reference": [(actions + "[3]/ActionReference[1]", "Sound", 1)],
        "retained": [(actions + "[3]", "Sound", 1)],
        "unresolved": [None] if unresolved else [(actions + "[2]", "Sound", 1)],
    }
    draws = result["scriptDraws"]
    expected = [None if entry is None else dict(ref=entry[0], attr=entry[1], k=entry[2]) for entry in sites[case]]
    require(canonical([r["scriptSite"] for r in draws]) == canonical(expected), case + " source sites differ")
    require([r["occurrence"] for r in draws] == list(range(1, len(draws) + 1)), case + " draw order differs")
    if case == "unresolved" and unresolved:
        require(draws[0]["unresolved"] == "unmapped-caller", "source-sensitive caller reason differs")
    if case == "reference":
        require(any(r.get("kind") == "mute" and r.get("clip") == "x" for r in records), "cached reference did not mute x")
    if case == "retained":
        tick = draws[0]["tick"]
        require(any(r.get("kind") == "transform" and r.get("toImageSet") == "Beta" and r["tick"] < tick for r in records)
                and any(r.get("type") == "state" and r["tick"] == tick and r.get("imageSet") == "Beta" for r in records),
                "original member's draw did not follow the change to Beta")


def run(args, driver):
    """Build one runner and exercise the five fixed source-site fixtures through the normal producer."""
    if args.shared_root is None:
        raise driver.Refusal("SCRIPT_OBSERVATION_INPUTS_REQUIRED")
    driver.validate_shared_output(args.shared_root)
    driver.check_source(args)
    root = args.output_root / ("script-sites-" + uuid.uuid4().hex[:8])
    root.mkdir()
    compare = driver.comparer()
    state, classpath, runner, build = driver.v1_prepare(args, root)
    cases = []
    for case in ("skip", "guards", "reference", "retained", "unresolved"):
        path = args.shared_root / ("S-script-sites-" + case + "-01.json")
        paths = []
        for mode in ("enabled", "disabled"):
            control = copy(args)
            control.no_script_sites = mode == "disabled"
            for observe in (True, False):
                row = driver.v1_run(control, compare, path, root / mode, classpath, runner, build, observe=observe)
                require(row["status"] == "complete" and row["exit_code"] == 0, str(row))
                paths.append(Path(row["trace"]))
        result = prove(path, *paths, driver=driver)
        verify_fixture(case, result, read_trace(paths[0])[1])
        result["traces"] = [dict(path=str(p), sha256=driver.sha(p.read_bytes())) for p in paths]
        cases.append(result)
    driver.validate_v1_build(state, (driver.HERE / "edit-spec.json").read_bytes(), driver.HERE / "draft")
    driver.validate_draft_resources(args, state)
    summary = dict(status="pass", artifact=state["artifact"], runner=str(runner), cases=cases, evidence=str(root),
                   comparerSha256=driver.sha(Path(compare.__file__).read_bytes()))
    driver.write_json(root / "results.json", summary)
    return summary


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("scenario_path", "enabled_on", "enabled_off", "disabled_on", "disabled_off"):
        parser.add_argument(name, type=Path)
    try:
        print(json.dumps(prove(**vars(parser.parse_args())), indent=2))
    except (OSError, ValueError, KeyError, TypeError, RuntimeError) as failure:
        print("SCRIPT_OBSERVATION_REFUSED " + str(failure), file=sys.stderr)
        sys.exit(1)
