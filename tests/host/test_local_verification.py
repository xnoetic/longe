"""D-20. A previous build, another machine or an incomplete receipt cannot pass."""
import os
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "build"))
from local_run import check_context, local_context


class LocalVerification(unittest.TestCase):
    def test_local_checkout_needs_no_scheduler(self):
        with patch.dict(os.environ, {"PATH": os.environ["PATH"]}, clear=True):
            here = local_context()
        expected = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
        self.assertEqual(here["execution"], "local")
        self.assertEqual(here["revision"], expected)
        self.assertIn(here["os"], ("Linux", "Darwin"))
        self.assertTrue(here["architecture"])
        self.assertIs(type(here["dirty"]), bool)
        self.assertNotIn("jobId", here)

    def test_unsupported_system_is_refused(self):
        with patch("local_run.sys.platform", "win32"), self.assertRaises(SystemExit):
            local_context()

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
