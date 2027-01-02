"""A-108. Two independent Chromium stores on an isolated production profile."""
import json
from pathlib import Path
import re
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools/perf"))
from production_probe import HELPERS, PR0, open_ui


def check_layout():
    with tempfile.TemporaryDirectory(prefix="longe-layout-ui-") as base:
        fake = Path(base).resolve()
        child = HELPERS["PipeSession"](fake, entry="home")
        try:
            first = child.read_first_line(timeout=90)
            origin, headers = open_ui(PR0, first)
            PR0.install_bundled_workbench(origin, headers)
            PR0.install_bundled_fixture(origin, headers, "ai.longe.skills")
            PR0.install_bundled_fixture(origin, headers, "ai.longe.shiye")
            PR0.install_bundled_fixture(origin, headers, "ai.longe.calendar")
            PR0.install_bundled_fixture(origin, headers, "ai.longe.whiteboard")
            PR0.install_bundled_fixture(origin, headers, "ai.longe.ledger")
            tickets = [child.request(f"layout-{i}", "ticket.issue")["result"]["ticket"] for i in range(3)]
            result = subprocess.run(["node", "tests/browser/production-layout.mjs"], cwd=ROOT,
                                    input=json.dumps({"port": first["port"], "tickets": tickets}),
                                    capture_output=True, text=True, timeout=105, check=False)
            if result.returncode or result.stdout.strip() != "A-108 OK":
                stage = next((line for line in result.stderr.splitlines()
                              if re.fullmatch(r"Layout [a-z0-9-]{1,44}", line)), "launch")
                raise RuntimeError(f"Production browser layout failed at {stage}")
            if not child.request("layout-end", "host.shutdown")["ok"] or child.proc.wait(timeout=20):
                raise RuntimeError("Host did not shut down")
        finally:
            child.cleanup()
    print("A-108 independent stores, conflicting writes, read failure and keyboard recovery passed")


if __name__ == "__main__":
    check_layout()
