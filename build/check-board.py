"""Run the whole upstream board contract, including the real pinned vmap renderer.

Use the upstream release archives checked into this private worktree. No installation or network.
LONGE_VMAP_ARCHIVE can point at a previously downloaded, identical archive.
"""
from hashlib import sha256
import json
import re
import os
from pathlib import Path
import platform
import subprocess
import sys
import tarfile
from tempfile import TemporaryDirectory

ROOT = Path(__file__).resolve().parents[1]
REPORT = ROOT / "artifacts/verification/board.json"
VERSION = "v0.7.2"
DIGEST = {
    "x86_64": "3629469fe4686e3381fbb39608ba196c2e95aba6fdda25506e168f9baa59d697",
    "arm64": "54781a1ce357c32558b9838391a97675963d0397b7a5794cdcfb80d7a8596846",
}
if sys.platform != "linux" or not os.environ.get("CALLTABLE_JOB_ID"):
    raise SystemExit("Use ct run workspace or ct run verify on the Linux group.")
arch = "arm64" if platform.machine() == "aarch64" else platform.machine()
if arch not in DIGEST:
    raise SystemExit("No verified Linux renderer for this worker architecture.")
name = "vmap-linux-" + arch
archives = ROOT / "build/third-party/vmap" / VERSION
for kind, digest in DIGEST.items():
    item = archives / f"vmap-linux-{kind}.tar.gz"
    if item.is_symlink() or item.stat().st_size > 1048576 or sha256(item.read_bytes()).hexdigest() != digest:
        raise SystemExit(f"Unverified vmap archive for {kind}.")

with TemporaryDirectory(prefix="longe-board-") as scratch:
    tmp = Path(scratch)
    archive = Path(os.environ.get("LONGE_VMAP_ARCHIVE") or (archives / f"{name}.tar.gz"))
    if sha256(archive.read_bytes()).hexdigest() != DIGEST[arch]:
        raise SystemExit("vmap release digest mismatch.")
    binary = tmp / "vmap"
    with tarfile.open(archive,mode="r:gz") as package:
        member = package.getmember(name + "/vmap")
        if not member.isfile() or not 0 < member.size < 10_000_000:
            raise SystemExit("Unexpected vmap release contents.")
        with package.extractfile(member) as src:
            binary.write_bytes(src.read())
    binary.chmod(0o700)
    env = dict(os.environ,VMAP_BIN=str(binary))
    print(f"Running real board checks with vmap {VERSION}, verified SHA-256 {DIGEST[arch]}",flush=True)
    subprocess.run([sys.executable,"-B","build/check-python.py","board/tests","test_*.py",str(REPORT)],
                   cwd=ROOT,env=env,check=True)
    data = json.loads(REPORT.read_bytes())
    if data["tests"] < 332 or data["skips"]:
        raise SystemExit("Incomplete board tests.")
    subprocess.run([sys.executable,"-B","board/board.py","render","--name","Longe",
                    "--out",str(tmp / "board" / "index.html")],cwd=ROOT,env=env,check=True)
    html = (tmp / "board" / "index.html").read_text()
    scenarios = (ROOT / "semantics/host/02-scenarios.md").read_text()
    flows = re.findall(r"^## (F-[0-9]+) +(.+)$", scenarios, flags=re.MULTILINE)
    if len(flows) < 5 or len(dict(flows)) != len(flows):
        raise SystemExit("Missing or duplicate project mainline.")
    for key, title in flows:
        if title not in html:
            raise SystemExit(f"Missing {key} {title} from temporary HTML.")
