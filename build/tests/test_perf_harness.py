"""Pure unit tests for tools/perf/run-pr0.py helpers (no Swift or .NET invocations)."""
import importlib.util
from pathlib import Path
import unittest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("run_pr0", ROOT / "tools/perf/run-pr0.py")
run_pr0 = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(run_pr0)


class PerfHarnessTests(unittest.TestCase):
    def test_parse_footprint_bytes_reads_phys_footprint_and_peak(self):
        sample = """
        sleep [1234]: 64-bit    Footprint: 864 KB (16384 bytes per page)
        Auxiliary data:
            phys_footprint: 112.5 MB
            phys_footprint_peak: 1.25 GB
        """
        parsed = run_pr0.parse_footprint_bytes(sample)
        self.assertEqual(parsed["physFootprintBytes"], int(round(112.5 * 1024 * 1024)))
        self.assertEqual(parsed["physFootprintPeakBytes"], int(round(1.25 * 1024 * 1024 * 1024)))

    def test_parse_footprint_bytes_rejects_rss_only_output(self):
        with self.assertRaises(ValueError):
            run_pr0.parse_footprint_bytes("RSS: 10 MB\n")

    def test_ensure_safe_workdir_blocks_tracked_repo_dirs_and_allows_artifacts(self):
        with self.assertRaises(ValueError):
            run_pr0.ensure_safe_workdir(ROOT / "docs/perf/raw", ROOT)
        allowed = run_pr0.ensure_safe_workdir(ROOT / "artifacts/perf-pr0", ROOT)
        self.assertEqual(allowed, (ROOT / "artifacts/perf-pr0").resolve())

    def test_summarize_samples_reports_p50_p95_max(self):
        stats = run_pr0.summarize_samples([float(x) for x in range(1, 21)])
        self.assertEqual(stats["count"], 20)
        self.assertEqual(stats["min"], 1.0)
        self.assertEqual(stats["p50"], 10.0)
        self.assertEqual(stats["p95"], 19.0)
        self.assertEqual(stats["max"], 20.0)


if __name__ == "__main__":
    unittest.main()
