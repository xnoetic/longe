"""Run an explicit unittest suite and persist its real test counts. Optional XP skips stay visible."""
import json
import os
import sys
import unittest
from pathlib import Path

directory, pattern, target = sys.argv[1:]
os.environ["PYTHONDONTWRITEBYTECODE"] = "1"
suite = unittest.defaultTestLoader.discover(directory, pattern=pattern)
result = unittest.TextTestRunner(verbosity=1).run(suite)
report = {
    "tests": result.testsRun,
    "pass": result.wasSuccessful() and result.testsRun > len(result.skipped),
    "failed": len(result.failures) + len(result.errors) + len(result.unexpectedSuccesses),
    "skips": [test.id() for test, reason in result.skipped],
}
if result.skipped and directory != "board/tests":
    report["pass"] = False
if any(not test.startswith(("test_config.", "test_integration.")) for test in report["skips"]):
    report["pass"] = False
Path(target).write_text(json.dumps(report, indent=2) + "\n")
print(f"{directory}: {report['tests']} discovered, {len(report['skips'])} optional XP skips")
if not report["pass"]:
    raise SystemExit(1)
