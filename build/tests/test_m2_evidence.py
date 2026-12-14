"""W15. Evidence labels cannot silently lose a scenario or fabricate a physical check."""
import sys
from pathlib import Path
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from workbench_evidence import labels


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

    def test_missing_and_physical_cases_must_not_pass(self):
        with self.assertRaises(ValueError):
            labels(self.host, self.agent[:-1], self.entry)
        with self.assertRaises(ValueError):
            labels(self.host, self.agent, self.entry + ["S-18 / falsely labelled"])
        with self.assertRaises(ValueError):
            labels(self.host, self.agent + ["Desk.T17_Supplement"], [self.entry[0].replace("S-17", "")])
        with self.assertRaises(ValueError):
            labels(self.host, self.agent, [self.entry[0].replace("S-10", "")])
