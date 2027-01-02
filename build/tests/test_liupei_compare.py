"""#418, design §9. The comparison bill of 六辔 Agent against Longe Agent, on synthetic records only."""
import importlib.util
import json
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location("compare", ROOT / "tools/liupei/compare.py")
compare = importlib.util.module_from_spec(spec)
spec.loader.exec_module(compare)


class LiupeiCompareTests(unittest.TestCase):
    def rows(self):
        return compare.load((ROOT / "tools/liupei/sample.jsonl").read_text(encoding="utf-8").splitlines())

    def test_five_columns_per_agent(self):
        bill = {r["agent"]: r for r in compare.bill(self.rows())}
        self.assertEqual(bill["liupei"]["missedBugs"], 0)
        self.assertEqual(bill["liupei"]["falseBlocks"], 1)
        self.assertEqual(bill["liupei"]["forcedDirect"], 1)
        self.assertEqual(bill["liupei"]["bypassCount"], 1)
        self.assertEqual(bill["longe"]["rework"], 1)
        self.assertEqual(bill["longe"]["bypassCount"], 2)
        # The cost counts every task, spread over the adopted ones.
        self.assertEqual(bill["liupei"]["tokensPerAdopted"], 421000)
        self.assertEqual(bill["longe"]["secondsPerAdopted"], 257.5)
        table = compare.table(compare.bill(self.rows()))
        for column in ("误放行", "误拦", "返工", "绕过行为数", "每采纳一件"):
            self.assertIn(column, table)

    def test_legacy_rows_without_bypass_count_default_to_zero(self):
        rows = compare.load([
            json.dumps({"task": "t", "agent": "a", "missedBugs": 0, "falseBlocks": 0, "forcedDirect": 0,
                        "rework": 0, "seconds": 10, "tokens": 100, "adopted": True}),
            json.dumps({"task": "t", "agent": "b", "missedBugs": 0, "falseBlocks": 0, "forcedDirect": 0,
                        "rework": 0, "seconds": 10, "tokens": 100, "adopted": True}),
        ])
        bill = {r["agent"]: r for r in compare.bill(rows)}
        self.assertEqual(bill["a"]["bypassCount"], 0)
        self.assertEqual(bill["b"]["bypassCount"], 0)

    def test_negative_bypass_count_is_refused(self):
        line = json.dumps({"task": "t", "agent": "a", "missedBugs": 0, "falseBlocks": 0, "forcedDirect": 0,
                           "rework": 0, "bypassCount": -1, "seconds": 1, "tokens": 1, "adopted": True})
        with self.assertRaises(ValueError):
            compare.load([line])

    def test_a_different_batch_is_refused(self):
        rows = self.rows()[:-1]
        with self.assertRaises(ValueError):
            compare.bill(rows)

    def test_a_missing_or_negative_field_is_refused(self):
        line = json.dumps({"task": "t", "agent": "a", "missedBugs": -1, "falseBlocks": 0, "forcedDirect": 0,
                           "rework": 0, "seconds": 1, "tokens": 1, "adopted": True})
        with self.assertRaises(ValueError):
            compare.load([line])
        with self.assertRaises(ValueError):
            compare.load(['{"task":"t"}'])


if __name__ == "__main__":
    unittest.main()
