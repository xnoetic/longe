"""D-20. Describe the checkout and the machine that actually ran a check."""
import platform
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def local_context():
    if sys.platform not in ("linux", "darwin"):
        raise SystemExit("Full Longe verification requires Linux or macOS.")

    def git(*args):
        return subprocess.check_output(["git", *args], cwd=ROOT, text=True).strip()

    return {
        "execution": "local",
        "os": platform.system(),
        "architecture": platform.machine(),
        "revision": git("rev-parse", "HEAD"),
        "dirty": bool(git("status", "--porcelain")),
    }


def check_context(report, expected):
    for field, value in expected.items():
        if report.get(field) != value or type(report.get(field)) is not type(value):
            raise ValueError(f"Local verification context mismatch: {field}")
