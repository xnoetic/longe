"""W15. Evidence labels cannot silently lose a scenario or fabricate a physical check."""
import sys
from pathlib import Path
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from workbench_evidence import browser_scopes, labels


class ScopeTests(unittest.TestCase):
    def setUp(self):
        self.host = ["Center.T01_T16_T19_Stamp"]
        self.entry = ["S-1, S-2, S-3 S-4 S-5 S-6 S-9 S-10 S-11 S-12 S-13 S-14 S-16 S-17 S-19 / entry"]
        self.agent = ["Desk.T07_T08_Cancel", 'RegressionOrder(scenario: "T10", seed: 1)', "Log.T15_Export"]

    def test_multilabel_and_ordering(self):
        scope = labels(self.host, self.agent, self.entry)
        self.assertEqual(len(scope), 18)
        self.assertEqual(scope["T10"], {"agent": 1, "host": 0, "browser": 1})
        self.assertEqual(scope["T01"]["browser"], 1)
        self.assertEqual(scope["T01"]["host"], 1)

    def test_m3_entry_keeps_the_frozen_m2_counts(self):
        m2, m3 = browser_scopes(self.entry + ["S-20 S-21 / lookup", "S-21 / read only"])
        self.assertEqual(m3, {"S-20": 1, "S-21": 2})
        self.assertEqual(labels(self.host, self.agent, m2), labels(self.host, self.agent, self.entry))
        with self.assertRaises(ValueError):
            browser_scopes(self.entry + ["S-20 / missing S21"])
        # F-9, F-10 & D-43. 六辔, 六辔 Agent and token usage browser evidence are M3 and leave the frozen M2 counts alone.
        m2, m3 = browser_scopes(self.entry + ["S-20 S-21 / lookup", "S-21 / read only", "S-33 S-34 / 六辔",
                                              "S-58 S-59 S-60 S-61 S-62 / 六辔 Agent", "S-63 S-64 S-65 / token usage",
                                              "S-66 S-72 S-76 / 六辔 Agent plain language"])
        self.assertEqual(m3, {"S-20": 1, "S-21": 2, "S-33": 1, "S-34": 1,
                              "S-58": 1, "S-59": 1, "S-60": 1, "S-61": 1, "S-62": 1,
                              "S-63": 1, "S-64": 1, "S-65": 1, "S-66": 1, "S-72": 1, "S-76": 1})
        self.assertEqual(labels(self.host, self.agent, m2), labels(self.host, self.agent, self.entry))
        with self.assertRaises(ValueError):
            browser_scopes(self.entry + ["S-20 S-21 / lookup", "S-2 S-33 / mixed"])
        for extra in ("S-18", "S-99"):
            with self.assertRaises(ValueError):
                browser_scopes(self.entry + ["S-20 S-21 " + extra])
            with self.assertRaises(ValueError):
                m2, _ = browser_scopes(self.entry + ["S-20 S-21 / lookup", extra])
                labels(self.host, self.agent, m2)
        with self.assertRaises(ValueError):
            m2, _ = browser_scopes([self.entry[0].replace("S-17", ""), "S-20 S-21 / lookup"])
            labels(self.host, self.agent, m2)

    def test_missing_and_physical_cases_must_not_pass(self):
        with self.assertRaises(ValueError):
            labels(self.host, self.agent[:-1], self.entry)
        with self.assertRaises(ValueError):
            labels(self.host, self.agent, self.entry + ["S-18 / falsely labelled"])
        with self.assertRaises(ValueError):
            labels(self.host, self.agent + ["Desk.T17_Supplement"], [self.entry[0].replace("S-17", "")])
        with self.assertRaises(ValueError):
            labels(self.host, self.agent, [self.entry[0].replace("S-10", "")])
