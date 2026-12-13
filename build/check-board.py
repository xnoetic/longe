"""Run the whole upstream board contract, including the real pinned vmap renderer.

Use the upstream release archives checked into this worktree. No installation or network.
LONGE_VMAP_ARCHIVE can point at a previously downloaded, identical archive.
"""
from hashlib import sha256
from io import BytesIO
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
# One entry per release archive kept in this repository. Add a platform together with its archive.
DIGEST = {
    "linux-x86_64": "3629469fe4686e3381fbb39608ba196c2e95aba6fdda25506e168f9baa59d697",
    "linux-arm64": "54781a1ce357c32558b9838391a97675963d0397b7a5794cdcfb80d7a8596846",
    "darwin-arm64": "8944dc6072511071d27edb5317f553b7e705f30dc4f0bbfadfb274bdfafbd165",
}
arch = "arm64" if platform.machine() in ("aarch64", "arm64") else platform.machine()
target = f"{sys.platform}-{arch}"
if target not in DIGEST:
    raise SystemExit(f"No verified vmap {VERSION} renderer for {target}.")
name = "vmap-" + target
archives = ROOT / "build/third-party/vmap" / VERSION


def verified_bytes(path, kind):
    if not path.is_file():
        raise SystemExit(f"Missing vmap archive for {kind}.")
    with path.open("rb") as src:
        data = src.read(1_048_577)
    if len(data) > 1_048_576 or sha256(data).hexdigest() != DIGEST[kind]:
        raise SystemExit(f"Unverified vmap archive for {kind}.")
    return data


for kind in DIGEST:
    item = archives / f"vmap-{kind}.tar.gz"
    if item.is_symlink():
        raise SystemExit(f"Unexpected link to vmap archive for {kind}.")
    data = verified_bytes(item, kind)
    if kind == target:
        payload = data

if override := os.environ.get("LONGE_VMAP_ARCHIVE"):
    payload = verified_bytes(Path(override), target)
if sys.argv[1:] == ["--check-target"]:
    # D-20. Refuse an unsupported machine before starting any build or test.
    print(f"Verified vmap {VERSION} for {target}.")
    raise SystemExit(0)

with TemporaryDirectory(prefix="longe-board-") as scratch:
    tmp = Path(scratch)
    binary = tmp / "vmap"
    # Only extract the bytes we hashed, including when the caller supplied the path.
    with tarfile.open(fileobj=BytesIO(payload), mode="r:gz") as package:
        member = package.getmember(name + "/vmap")
        if not member.isfile() or not 0 < member.size < 10_000_000:
            raise SystemExit("Unexpected vmap release contents.")
        with package.extractfile(member) as src:
            binary.write_bytes(src.read())
    binary.chmod(0o700)
    env = dict(os.environ,VMAP_BIN=str(binary))
    print(f"Running real board checks with vmap {VERSION}, verified SHA-256 {DIGEST[target]}",flush=True)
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
