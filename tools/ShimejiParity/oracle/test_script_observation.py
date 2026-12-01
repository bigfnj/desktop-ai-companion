"""Directed section 12.5 checks for the comparison of the two full traced runs."""
import copy
import unittest

from prove_script_observation import compare_observed


class ScriptObservationTest(unittest.TestCase):
    def setUp(self):
        self.traced = [
            {"type": "header"},
            {"type": "event", "kind": "rng-draw", "site": "script:draw", "scriptSite": {"ref": "parent", "attr": "Sound", "k": 1},
             "occurrence": 1, "value": 0.25, "purpose": "script"},
            {"type": "state", "tick": 0, "lookRight": False},
            {"type": "event", "kind": "mute", "clip": "stop"},
            {"type": "footer", "draws": 1, "events": 2, "states": 1, "tapeExhausted": False},
        ]
        self.disabled = copy.deepcopy(self.traced)
        self.disabled[1].update(scriptSite=None, unresolved="unmapped-caller")

    def test_source_only_differences_allowed(self):
        compare_observed(self.traced, self.disabled)

    def test_independent_changes_fail_at_the_affected_record(self):
        for index, field, altered in (
                (1, "value", 0.5), (1, "occurrence", 2), (1, "purpose", "different"),
                (1, "occurrence", True), (1, "occurrence", 1.0), (2, "lookRight", True),
                (2, "lookRight", 0), (3, "clip", "other"), (3, "unresolved", "new field")):
            with self.subTest(index=index, field=field, altered=altered):
                other = copy.deepcopy(self.disabled)
                other[index][field] = altered
                with self.assertRaisesRegex(ValueError, "ordered record at line " + str(index + 1)):
                    compare_observed(self.traced, other)

    def test_order_and_footer(self):
        self.disabled[2], self.disabled[3] = self.disabled[3], self.disabled[2]
        with self.assertRaisesRegex(ValueError, "ordered record at line 3"):
            compare_observed(self.traced, self.disabled)
        self.disabled[-1]["tapeExhausted"] = 0
        with self.assertRaisesRegex(ValueError, "footer field tapeExhausted"):
            compare_observed(self.traced, self.disabled)


if __name__ == "__main__":
    unittest.main()
