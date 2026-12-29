"""W02 / W12. Prepare explicitly, then run DSH originals and the shared inputs offline."""
from __future__ import annotations

import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
from xml.etree import ElementTree as ET

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
LOCK = json.loads((HERE.parent / "baselines.json").read_bytes())
REVISION = LOCK["dsh"]
# Sorted relative filename -> unmodified git blob id for the selected tree.
TREE = "57221e51503449842aeb3f87e928a7a74f6a0b2574106e76249b5d8ad7832524"
CACHE = ROOT / "artifacts/dsh-acceptance"
SOURCE = CACHE / "source"
RUNNER = CACHE / "runner"
REPORT = ROOT / "artifacts/verification/dsh-source.xml"
NATIVE = {
    "native/system/packages/entry/src/flock.ts", "native/system/packages/entry/src/flock.c",
    "native/system/package.json", "native/system/README.md", "native/system/tsconfig.json",
    "native/system/tsconfig.base.json", "native/system/packages/entry/tsconfig.json",
    "native/system/packages/entry/package.json",
}
EXT = {".ts", ".json", ".md", ".tsx", ".yaml", ".css", ".txt", ".yml",
       ".mjs", ".js", ".patch", ".mts", ".cjs", ".html"}
BUILT = {"cordis", "dsh-session", "dsh-session-persistence-jsonl"}
DRIVER = {"paired.longe.spec.ts", "paired.longe.json", "counts.longe.json", "vite.longe.ts"}


def wanted(path):
    return (str(path) in NATIVE or str(path) == "LICENSE" or
            path.suffix in EXT and (len(path.parts) == 1 or path.parts[0] in {"packages", "vendor", "scripts", "patches"}))


def verify_source():
    found = {}
    for path in SOURCE.rglob("*"):
        relative = path.relative_to(SOURCE)
        if not wanted(relative) or str(relative) in DRIVER or path.is_symlink() or not path.is_file():
            continue
        data = path.read_bytes()
        found[str(relative)] = hashlib.sha1(b"blob %d\0" % len(data) + data).hexdigest()
    tree = hashlib.sha256(json.dumps(found, sort_keys=True, separators=(",", ":")).encode()).hexdigest()
    if len(found) != 15037 or tree != TREE:
        raise ValueError("Wrong DSH content, use a fresh ignored artifacts/dsh-acceptance directory")
    for filename in json.loads((HERE / "counts.longe.json").read_bytes()):
        if found.get(filename) != LOCK["dshFiles"][filename]:
            raise ValueError("Changed DSH original " + filename)


def materialize():
    if SOURCE.exists():
        verify_source()
        return
    # No checkout hooks, symlinks or build scripts from the external repository.
    raw = subprocess.check_output(["gh", "api", "repos/deepseek-ai/deepseek-harness/tarball/" + REVISION],
                                  timeout=300)
    with tempfile.TemporaryDirectory(dir=CACHE) as tmp:
        base = Path(tmp) / "snapshot"
        with tarfile.open(fileobj=io.BytesIO(raw), mode="r:gz") as archive:
            for node in archive:
                relative = Path(*Path(node.name).parts[1:])
                if not node.isfile() or relative.is_absolute() or ".." in relative.parts or not wanted(relative):
                    continue
                out = base / relative
                out.parent.mkdir(parents=True, exist_ok=True)
                out.write_bytes(archive.extractfile(node).read())
        base.rename(SOURCE)
    verify_source()


def runtimes():
    node = shutil.which(os.environ.get("LONGE_DSH_NODE", "node"))
    if not node:
        raise ValueError("Node is required")
    actual = subprocess.check_output([node, "-p", "process.versions.node"], text=True).strip()
    version = tuple(map(int, actual.split(".")))
    if not ((24, 22, 3) <= version < (25,) or version >= (26, 13, 1)):
        raise ValueError("Use the DSH Node engine ^24.22.3 or >=26.13.1")
    # The full source lane needs a local outbound filter. The normal, small
    # reference and the Longe side of these cases also run without this lane.
    if not loopback_only():
        raise ValueError("Loopback-only traffic needs sandbox-exec on macOS or bwrap on Linux")
    return node, actual


def loopback_only():
    """The command prefix that keeps the original suites off the network, or nothing when this machine has none."""
    if sys.platform == "darwin" and Path("/usr/bin/sandbox-exec").exists():
        return ["/usr/bin/sandbox-exec", "-p",
                '(version 1)(allow default)(deny network-outbound (remote tcp))(deny network-outbound (remote udp))'
                '(allow network-outbound (remote tcp "localhost:*"))']
    if sys.platform == "linux" and shutil.which("bwrap"):
        # A new network namespace has its own loopback interface and no route out.
        return [shutil.which("bwrap"), "--dev-bind", "/", "/", "--unshare-net", "--die-with-parent", "--"]
    return []


def isolated(node, home):
    return dict(PATH=os.pathsep.join([str(Path(node).parent), "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin"]),
                HOME=str(home), TMPDIR=str(home), TZ="UTC", LANG="en_US.UTF-8", CI="1", NO_COLOR="1")


def prepare(node):
    materialize()
    RUNNER.mkdir(exist_ok=True)
    for name in ("package.json", "package-lock.json"):
        shutil.copyfile(HERE / name, RUNNER / name)
    modules = RUNNER / "node_modules"
    if modules.is_symlink():
        raise ValueError("Unexpected runner link")
    # No real profile, credential settings, npm lifecycle scripts or paid inference.
    # Only the download needs the machine's extra trusted roots, e.g. behind a company proxy.
    trusted = {key: os.environ[key] for key in ("NODE_EXTRA_CA_CERTS",) if key in os.environ}
    with tempfile.TemporaryDirectory(dir=CACHE) as home:
        subprocess.run(["npm", "ci", "--ignore-scripts", "--legacy-peer-deps", "--no-fund", "--no-audit",
                        "--registry=https://registry.npmjs.org", "--maxsockets=5", "--fetch-retries=2"],
                       cwd=RUNNER, env=isolated(node, home) | trusted, check=True, timeout=600)
    link = SOURCE / "node_modules"
    if not link.exists():
        link.symlink_to(modules, target_is_directory=True)
    if link.resolve() != modules:
        raise ValueError("Unexpected source dependencies")
    scope = modules / "@deepseek-ai"
    scope.mkdir(exist_ok=True)
    for parent in ("packages", "vendor"):
        for path in (SOURCE / parent).rglob("package.json"):
            if {"tests", "fixtures", "node_modules"}.intersection(path.relative_to(SOURCE).parts):
                continue
            name = json.loads(path.read_bytes()).get("name", "")
            if not re.fullmatch(r"@deepseek-ai/[a-z0-9_-]+", name) or name.split("/")[1] in BUILT:
                continue
            if not (modules / name).exists():
                (modules / name).symlink_to(path.parent, target_is_directory=True)
    arch = {"arm64": "arm64", "aarch64": "arm64", "x86_64": "x64"}[platform.machine()]
    addon = scope / f"node-addon-system-{sys.platform}-{arch}"
    # The upstream loader looks for the C library's own directory on Linux only.
    linux = sys.platform == "linux"
    binary = addon / "bin" / ("glibc" if linux else "") / "system.node"
    binary.parent.mkdir(parents=True, exist_ok=True)
    (addon / "package.json").write_text(json.dumps({"name": "@deepseek-ai/" + addon.name}))
    headers = next((p for p in [Path(node).resolve().parents[1] / "include/node",
                                Path("/opt/homebrew/include/node"), Path("/usr/local/include/node")]
                    if (p / "node_api.h").exists()), None)
    if not headers:
        raise ValueError("Node-API headers are required for the native flock tests")
    compiler = ["cc", "-shared", "-fPIC"] if linux else ["clang", "-bundle", "-undefined", "dynamic_lookup"]
    subprocess.run([*compiler, "-I" + str(headers), str(SOURCE / "native/system/packages/entry/src/flock.c"),
                    "-o", str(binary)], check=True)
    print("Prepared verified DSH source files", REVISION, TREE)


def check_report(path):
    report = ET.parse(path).getroot()
    expected = json.loads((HERE / "counts.longe.json").read_bytes())
    expected["paired.longe.spec.ts"] = 14
    suites = report.findall("testsuite")
    names = {s.get("name"): len(s.findall("testcase")) for s in suites}
    if (len(suites) != len(expected) or names != expected or
            any(report.find(".//" + t) is not None for t in ("error", "failure", "skipped")) or
            any(int(s.get(k, 0)) for s in [report, *suites] for k in ("errors", "failures", "skipped"))):
        raise ValueError("Changed, failed or skipped DSH comparison suite")
    paired = next(s for s in suites if s.get("name") == "paired.longe.spec.ts")
    observed = {case.attrib["name"].split()[0] for case in paired.findall("testcase")}
    if observed != {f"A{index:02d}" for index in range(1, 15)}:
        raise ValueError("Invalid DSH paired report")


def run(node, version):
    verify_source()
    for name in ("package.json", "package-lock.json"):
        if (RUNNER / name).read_bytes() != (HERE / name).read_bytes():
            raise ValueError("Run --prepare after a lock change")
    for name in DRIVER:
        src = HERE.parent / "paired.json" if name == "paired.longe.json" else HERE / name
        dst = SOURCE / name
        if dst.is_symlink():
            raise ValueError("Unexpected driver link")
        shutil.copyfile(src, dst)
    shutil.copyfile(HERE / "build-holder.mjs", RUNNER / "build-holder.mjs")
    REPORT.parent.mkdir(exist_ok=True, parents=True)
    with tempfile.TemporaryDirectory(dir=CACHE) as home:
        def execute(*args):
            subprocess.run([*loopback_only(), node, *args],
                           env=isolated(node, home), cwd=SOURCE, timeout=240, check=True)

        execute("../runner/build-holder.mjs")
        target = SOURCE / "packages/session/session-persistence-jsonl/lib/index.js"
        compiled = RUNNER / "compiled/dsh-session-persistence-jsonl.js"
        target.parent.mkdir(exist_ok=True)
        if not target.exists():
            target.symlink_to(compiled)
        if target.resolve() != compiled:
            raise ValueError("Wrong two-process holder")
        result = Path(home) / "report.xml"
        execute("node_modules/vitest/vitest.mjs", "run", "--config", "vite.longe.ts", "--reporter=default",
                "--reporter=junit", "--outputFile.junit=" + str(result))
        check_report(result)
        shutil.copyfile(result, REPORT)
    print("DSH source comparison, Node", version, "originals 679, shared inputs 14, skipped 0")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--prepare", action="store_true", help="fetch immutable public sources and install test dependencies only")
    args = parser.parse_args()
    CACHE.mkdir(parents=True, exist_ok=True)
    executable, engine = runtimes()
    if args.prepare:
        prepare(executable)
    else:
        run(executable, engine)
