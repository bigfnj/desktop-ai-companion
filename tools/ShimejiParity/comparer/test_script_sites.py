"""Directed comparison and wire validity for CONTRACT section 12.4."""
import copy
import json
import unittest

import compare


def draw(trace):
    return next(event for event in trace if event.get("kind") == "rng-draw")


def pair():
    traces = compare._trace2_reference({"kind": "tape", "values": [0.5]})
    for trace in traces:
        trace[0]["scriptSites"] = 1
        draw(trace).update(site="script:draw", purpose="script", scriptSite={
            "ref": "Alpha|actions.xml|/Mascot[1]/Action[1]", "attr": "X", "k": 1})
    return traces


class ScriptSiteTests(unittest.TestCase):
    def grade(self, traces, verdict, category):
        report = compare.compare(*traces)
        self.assertEqual((verdict, category), (report["verdict"], report["class"]), report["findings"])
        return report

    def test_resolved_sites(self):
        self.grade(pair(), "exact", None)
        for name, value in (("ref", "Beta|actions.xml|/Mascot[1]/Action[1]"), ("attr", "x"), ("k", 2)):
            with self.subTest(field=name):
                traces = pair()
                draw(traces[1])["scriptSite"][name] = value
                report = self.grade(traces, "fail", "event-mismatch")
                finding = report["findings"][0]
                self.assertNotEqual(finding["oracle"]["scriptSite"][name], finding["host"]["scriptSite"][name])

    def test_missing_capability_or_unresolved_site(self):
        for sides in ((0,), (1,), (0, 1)):
            for defect in ("missing-capability", "unresolved"):
                with self.subTest(sides=sides, defect=defect):
                    traces = pair()
                    for side in sides:
                        if defect == "missing-capability":
                            del traces[side][0]["scriptSites"]
                        else:
                            draw(traces[side]).update(scriptSite=None, unresolved="unmapped-caller")
                    self.grade(traces, "pending", "script-site-unmapped")

    def test_capability_wire_type(self):
        for value in (True, 1.0, "1", 2, None):
            with self.subTest(value=value):
                traces = pair()
                traces[1][0]["scriptSites"] = value
                self.grade(traces, "unjudgeable", "missing-field")

    def test_script_site_shape(self):
        resolved = draw(pair()[0])["scriptSite"]
        cases = [
            {"site": resolved},
            {"scriptSite": "Alpha"},
            {"scriptSite": {"ref": resolved["ref"], "k": 1}},
            {"scriptSite": dict(resolved, attr="")},
            {"scriptSite": dict(resolved, ref="unbound")},
            {"scriptSite": dict(resolved, extra=None)},
            {"scriptSite": dict(resolved, k=0)},
            {"scriptSite": dict(resolved, k=True)},
            {"scriptSite": dict(resolved, k=1.5)},
            {"scriptSite": None},
            {"scriptSite": None, "unresolved": ""},
            {"unresolved": "alias"},
            {"site": "script:legacy"},
            {"site": "builtin:behavior-select"},
        ]
        for fields in cases:
            with self.subTest(fields=fields):
                traces = pair()
                draw(traces[1]).update(fields)
                self.grade(traces, "unjudgeable", "missing-field")
        traces = pair()
        del draw(traces[0])["scriptSite"]
        self.grade(traces, "unjudgeable", "missing-field")

    def test_wire_duplicates(self):
        for key, value in (("scriptSites", "1"), ("site", '"script:draw"'), ("k", "1"), ("scriptSite", "null")):
            with self.subTest(key=key):
                traces = pair()
                wire = [json.dumps(row) for row in traces[1]]
                prefix = json.dumps(key) + ": "
                self.assertEqual(1, sum(line.count(prefix) for line in wire))
                repeated = [line.replace(prefix, prefix + value + ", " + prefix) for line in wire]
                self.grade((traces[0], repeated), "unjudgeable", "missing-field")

    def test_legacy_prefix_and_unsupported_site_payload(self):
        for site in ("script:Alpha#X#1", None, draw(pair()[0])["scriptSite"]):
            with self.subTest(site=site):
                traces = pair()
                for trace in traces:
                    del trace[0]["scriptSites"]
                    event = draw(trace)
                    del event["scriptSite"]
                    event["site"] = site
                self.grade(traces, "pending", "script-site-unmapped")

    def test_earlier_failures(self):
        for fault, expected in (("no-rng", ("fail", "rng-unexpected-draw")),
                                ("exhausted", ("fail", "rng-tape-exhausted")),
                                ("count", ("fail", "rng-draw-count")),
                                ("timeout", ("unjudgeable", "timeout"))):
            with self.subTest(fault=fault):
                traces = pair()
                draw(traces[0]).update(scriptSite=None, unresolved="alias")
                if fault == "count":
                    traces[1].remove(draw(traces[1]))
                elif fault == "timeout":
                    traces[0][-1]["status"] = "timeout"
                else:
                    rng = {"kind": "none"} if fault == "no-rng" else {"kind": "tape", "values": []}
                    for trace in traces:
                        trace[0]["rng"] = rng
                for trace in traces:
                    compare._trace2_refoot(trace)
                self.grade(traces, *expected)

    def test_other_payload_and_state_still_compared(self):
        traces = pair()
        draw(traces[1])["value"] = 0.25
        self.grade(traces, "unjudgeable", "rng-invalid")
        traces = pair()
        state = next(row for row in traces[1] if row.get("type") == "state" and row["tick"] == 1)
        state["lookRight"] = not state["lookRight"]
        self.grade(traces, "fail", "state-mismatch")

    def test_same_value_draws_keep_their_source_ordinals(self):
        oracle, host = pair()
        for trace in (oracle, host):
            trace[0]["rng"]["values"].append(0.5)
            first = draw(trace)
            second = copy.deepcopy(first)
            second.update(occurrence=2)
            second["scriptSite"]["k"] = 2
            trace.insert(trace.index(first) + 1, second)
            compare._trace2_refoot(trace)
        self.grade((oracle, host), "exact", None)
        first_host = draw(host)
        first_host["scriptSite"]["k"] = 2
        self.grade((oracle, host), "fail", "event-mismatch")


if __name__ == "__main__":
    unittest.main()
