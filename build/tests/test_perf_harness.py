"""Pure unit tests for tools/perf/run-pr0.py helpers (no Swift or .NET invocations)."""
import importlib.util
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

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

    def test_a_failed_run_never_owns_or_removes_an_existing_fixture(self):
        with tempfile.TemporaryDirectory() as parent:
            folder = Path(parent) / "fixture"
            folder.mkdir()
            sentinel = folder / "unrelated.txt"
            sentinel.write_text("keep")
            with patch.object(run_pr0.sys, "platform", "darwin"), \
                    patch.object(run_pr0.platform, "machine", return_value="arm64"), \
                    patch.object(run_pr0, "hardware_info", side_effect=RuntimeError("interrupted")):
                with self.assertRaisesRegex(RuntimeError, "interrupted"):
                    run_pr0.main(["--work-dir", parent, "--out-json", str(Path(parent) / "report.json")])
            self.assertEqual(sentinel.read_text(), "keep")
            self.assertEqual(list(Path(parent).iterdir()), [folder])

    def test_two_runs_never_reuse_the_same_directory(self):
        with tempfile.TemporaryDirectory() as parent:
            a = run_pr0.new_run_directory(Path(parent))
            b = run_pr0.new_run_directory(Path(parent))
            self.assertNotEqual(a, b)
            self.assertEqual(a.parent, Path(parent).resolve())
            self.assertEqual(a.stat().st_mode & 0o077, 0)

    def test_probe_rejects_redirects_and_nonlocal_endpoints_before_io(self):
        for authority in ("example.invalid:8123", "127.0.0.1:8000@example.invalid:8123"):
            with self.assertRaises(ValueError):
                run_pr0.http_json("http://" + authority + "/api/session")
        self.assertIsNone(run_pr0.NoRedirect().redirect_request(None, None, 302, "", {}, "http://example.invalid"))

    def test_default_failed_run_does_not_leave_a_fixture_or_delete_a_sibling(self):
        with tempfile.TemporaryDirectory() as parent:
            sentinel = Path(parent) / "keep.json"
            sentinel.write_text("{}")
            with patch.object(run_pr0.sys, "platform", "darwin"), \
                    patch.object(run_pr0.platform, "machine", return_value="arm64"), \
                    patch.object(run_pr0, "hardware_info", side_effect=RuntimeError("interrupted")):
                with self.assertRaisesRegex(RuntimeError, "interrupted"):
                    run_pr0.main(["--work-dir", parent])
            self.assertEqual(list(Path(parent).iterdir()), [sentinel])

    def test_summarize_samples_reports_p50_p95_max(self):
        stats = run_pr0.summarize_samples([float(x) for x in range(1, 21)])
        self.assertEqual(stats["count"], 20)
        self.assertEqual(stats["min"], 1.0)
        self.assertEqual(stats["p50"], 10.0)
        self.assertEqual(stats["p95"], 19.0)
        self.assertEqual(stats["max"], 20.0)


if __name__ == "__main__":
    unittest.main()
