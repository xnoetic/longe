"""W15. Evidence labels cannot silently lose a scenario or fabricate a physical check."""
import sys
from pathlib import Path
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from workbench_evidence import ADDITIONAL_CASES, WORKBENCH_TEST_FILES, browser_scopes, is_workbench_case, labels


class ScopeTests(unittest.TestCase):
    def setUp(self):
        self.host = ["Center.T01_T16_T19_Stamp"]
        self.entry = ["S-1, S-2, S-3 S-4 S-5 S-6 S-9 S-10 S-11 S-12 S-13 S-14 S-16 S-17 S-19 / entry"]
        self.agent = ["Desk.T07_T08_Cancel", 'RegressionOrder(scenario: "T10", seed: 1)', "Log.T15_Export"]

    def test_host_trail_and_worktree_have_independent_evidence(self):
        earlier = self.entry + ["S-20 S-21 / lookup", "S-56 / previous project attachment"]
        extras = list(ADDITIONAL_CASES)
        actual = {}
        original = browser_scopes(earlier)
        self.assertEqual(original, browser_scopes(earlier + extras, additional=actual))
        self.assertEqual(actual, {"host/S-56": 1, "workbench/S-90": 1, "skills/S-2": 1,
                                  "workbench/S-100..S-102": 1})
        self.assertEqual(original, browser_scopes(earlier + extras))
        for invalid in (extras[1:], extras[:-1], extras * 2, extras + ["S-90 / unexpected"],
                        extras + ["S-90 S-18 / mixed"], extras + ["S-91 / new"]):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                browser_scopes(earlier + invalid, additional={})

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
                                              "S-66 S-72 S-76 / 六辔 Agent plain language",
                                              "S-77 S-81 S-83 S-84 / 六辔 Agent gate"])
        self.assertEqual(m3, {"S-20": 1, "S-21": 2, "S-33": 1, "S-34": 1,
                              "S-58": 1, "S-59": 1, "S-60": 1, "S-61": 1, "S-62": 1,
                              "S-63": 1, "S-64": 1, "S-65": 1, "S-66": 1, "S-72": 1, "S-76": 1,
                              "S-77": 1, "S-81": 1, "S-83": 1, "S-84": 1})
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

    def test_host_glossary_does_not_add_workbench_scenarios(self):
        with self.assertRaisesRegex(ValueError, r"unexpected \[55\]"):
            labels(self.host + ["CenterScenarios.T55_Bundled"], self.agent, self.entry)
        self.assertEqual(labels(self.host, self.agent, self.entry),
                         labels(self.host + ["CenterScenarios.A91_Bundled"], self.agent, self.entry))

    def test_missing_and_physical_cases_must_not_pass(self):
        with self.assertRaises(ValueError):
            labels(self.host, self.agent[:-1], self.entry)
        with self.assertRaises(ValueError):
            labels(self.host, self.agent, self.entry + ["S-18 / falsely labelled"])
        with self.assertRaises(ValueError):
            labels(self.host, self.agent + ["Desk.T17_Supplement"], [self.entry[0].replace("S-17", "")])
        with self.assertRaises(ValueError):
            labels(self.host, self.agent, [self.entry[0].replace("S-10", "")])

    def test_split_workbench_suite_manifest(self):
        # #146: keep every split workbench file registered, non-empty and unique.
        root = Path(__file__).resolve().parents[2] / "tests" / "browser"
        names = [name for name, _ in WORKBENCH_TEST_FILES]
        self.assertEqual(len(names), len(set(names)))
        self.assertCountEqual(names, [path.name for path in root.glob("workbench-*.test.mjs")])
        self.assertGreaterEqual(sum(count for _, count in WORKBENCH_TEST_FILES), 58)
        self.assertFalse((root / "workbench.test.mjs").exists())
        for name, expected in WORKBENCH_TEST_FILES:
            path = root / name
            self.assertTrue(path.is_file(), name)
            found = sum(1 for line in path.read_text(encoding="utf-8").splitlines() if line.startswith("test("))
            self.assertEqual(found, expected, name)
            self.assertTrue(is_workbench_case({"file": f"tests/browser/{name}"}))
            self.assertFalse(is_workbench_case({"file": f"tests/browser/extra-{name}"}))
