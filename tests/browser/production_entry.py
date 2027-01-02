"""A-106 and A-53. Exercise production management without and with a profile."""
import json
import re
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tests/host"))
from test_production_pipes import PipeSession, profile_path


def check_entry() -> None:
    with tempfile.TemporaryDirectory(prefix="longe-apps-ui-") as base:
        fake = Path(base)
        apps = PipeSession(fake, entry="apps")
        try:
            handoff = apps.read_first_line()
            # Hand the ticket to Chromium only over a private pipe, never argv or the log.
            reply = subprocess.run(["node", "tests/browser/production-entry.mjs"], cwd=ROOT,
                                   input=json.dumps({k: handoff[k] for k in ("port", "ticket")}),
                                   capture_output=True, text=True, timeout=65, check=False)
            if reply.returncode or reply.stdout.strip() != "A-106 OK":
                diagnostic = next((line for line in reply.stderr.splitlines()
                                   if re.fullmatch(r"Probe [a-z0-9., /-]{1,160}", line)), "browser, first reads or UI")
                raise RuntimeError(f"A-106 production management page failed ({diagnostic})")
            if not apps.request("end-empty", "host.shutdown")["ok"] or apps.proc.wait(timeout=10):
                raise RuntimeError("Empty Host did not shut down")
        finally:
            apps.cleanup()
        if profile_path(fake).exists():
            raise RuntimeError("First --apps window created a profile")
        print("A-106 authenticated empty management window, no profile written")


if __name__ == "__main__":
    from production_pack import check_pack

    check_entry()
    check_pack()
