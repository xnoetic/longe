"""D-20. A previous build, another machine or an incomplete receipt cannot pass."""
import os
import platform
import runpy
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "build"))
from cordis_storage import check_directory_tests, directory_exclusions
from local_run import check_context, local_context


class LocalVerification(unittest.TestCase):
    def test_local_checkout_needs_no_scheduler(self):
        with patch.dict(os.environ, {"PATH": os.environ["PATH"]}, clear=True):
            here = local_context()
        expected = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
        self.assertEqual(here["execution"], "local")
        self.assertEqual(here["revision"], expected)
        self.assertEqual(here["os"], platform.system())
        self.assertEqual(here["architecture"], platform.machine())
        self.assertIs(type(here["dirty"]), bool)
        self.assertNotIn("jobId", here)

    def test_unsupported_system_is_refused(self):
        with patch("local_run.sys.platform", "win32"), self.assertRaises(SystemExit):
            local_context()

    def test_directory_results_must_match_the_running_system(self):
        owner = "Longe.LocalStorage.Tests.OwnerOnlyPathTests."
        cases = [
            owner + "Linux_restrictive_creation_checks_procfd_authority_on_older_kernels",
            owner + "Linux_restrictive_creation_normalization_never_chmods_a_symlink_target",
            owner + "MacOS_missing_directory_below_the_trusted_tmp_symlink_is_created_owner_only",
        ]
        for system, excluded in (("darwin", cases[:2]), ("linux", cases[2:])):
            with self.subTest(system=system), patch.object(sys, "platform", system):
                self.assertEqual(set(directory_exclusions()), set(excluded))
                rows = [dict(testName=name, outcome="NotExecuted" if name in excluded else "Passed")
                        for name in cases]
                check_directory_tests(rows)
                swapped = [rows[0] | {"outcome": rows[2]["outcome"]}, rows[1],
                           rows[2] | {"outcome": rows[0]["outcome"]}]
                for bad in (swapped, rows[1:], rows + rows[:1],
                            [r | {"outcome": "Passed"} for r in rows]):
                    with self.assertRaises(ValueError):
                        check_directory_tests(bad)

    def test_renderer_preflight_only_accepts_verified_targets(self):
        script = str(ROOT / "build/check-board.py")

        def preflight(system, arch, override=""):
            with (patch.object(sys, "platform", system), patch("platform.machine", return_value=arch),
                  patch.object(sys, "argv", [script, "--check-target"]),
                  patch.dict(os.environ, {"LONGE_VMAP_ARCHIVE": override}),
                  patch("subprocess.run") as run, patch("builtins.print"),
                  self.assertRaises(SystemExit) as result):
                runpy.run_path(script)
            run.assert_not_called()
            return result.exception.code

        for system, arch in (("linux", "x86_64"), ("linux", "aarch64"),
                             ("linux", "arm64"), ("darwin", "arm64")):
            with self.subTest(system=system, arch=arch):
                self.assertEqual(preflight(system, arch), 0)
        for system, arch in (("darwin", "x86_64"), ("linux", "riscv64"), ("win32", "arm64")):
            self.assertIn(f"{system}-{arch}", preflight(system, arch))
        archives = ROOT / "build/third-party/vmap/v0.7.2"
        self.assertEqual(preflight("darwin", "arm64", str(archives / "vmap-darwin-arm64.tar.gz")), 0)
        wrong = str(archives / "vmap-linux-arm64.tar.gz")
        self.assertIn("Unverified", preflight("darwin", "arm64", wrong))

    def test_reject_missing_or_different_evidence(self):
        here = local_context()
        check_context(dict(here, passed=True), here)
        for field, value in here.items():
            with self.subTest(field=field):
                missing = here.copy()
                del missing[field]
                with self.assertRaisesRegex(ValueError, field):
                    check_context(missing, here)
                other = int(value) if isinstance(value, bool) else value + "-other"
                with self.assertRaisesRegex(ValueError, field):
                    check_context({**here, field: other}, here)
