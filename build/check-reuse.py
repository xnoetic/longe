"""Reused longe-legacy batches under runtime/reuse. Check provenance without network.

Every file under runtime/reuse is either copied from the pinned legacy commit (byte-identical or a recorded
adaptation with a reason) or a recorded new file. Unlisted files and silent edits fail.

Usage:
    python3 -B build/check-reuse.py [--legacy ../longe-legacy] [--report artifacts/verification/reuse-sources.json]
"""
from __future__ import annotations

import argparse
import hashlib
import json
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
REUSE = ROOT / "runtime/reuse"
# Generated build output and the two documents that describe the batches themselves.
SKIP_DIRS = {"bin", "obj", "TestResults", ".lake"}
UNTRACKED = {"README.md", "upstream.json"}


def digest(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def present() -> set[str]:
    found = set()
    for path in REUSE.rglob("*"):
        if path.is_file() and not SKIP_DIRS.intersection(path.relative_to(REUSE).parts):
            found.add(path.relative_to(REUSE).as_posix())
    return found - UNTRACKED


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--legacy", type=Path, help="local clone of longe-legacy to recompute upstream digests")
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()

    manifest = json.loads((REUSE / "upstream.json").read_text())
    files, added, batches = manifest["files"], manifest["added"], manifest["batches"]
    commit = manifest["commit"]
    problems = []
    adapted = 0

    for local, entry in files.items():
        path = REUSE / local
        if not path.is_file():
            problems.append(f"missing: {local}")
            continue
        actual = digest(path.read_bytes())
        if "reason" in entry:
            adapted += 1
            if not entry["reason"].strip() or entry.get("local") == entry["upstream"]:
                problems.append(f"adaptation without reason or change: {local}")
            elif actual != entry.get("local"):
                problems.append(f"unrecorded edit to adapted file: {local}")
        elif actual != entry["upstream"]:
            problems.append(f"differs from upstream without a recorded reason: {local}")

    for local, entry in added.items():
        path = REUSE / local
        if not path.is_file():
            problems.append(f"missing added file: {local}")
        elif not entry["reason"].strip() or digest(path.read_bytes()) != entry["sha256"]:
            problems.append(f"added file without reason or with unrecorded edit: {local}")

    unlisted = sorted(present() - set(files) - set(added))
    problems += [f"unlisted: {p}" for p in unlisted]

    for name, batch in batches.items():
        for project in batch["projects"] + list(batch["tests"]):
            if not any(p.endswith(f"/{project}.csproj") or p.endswith(f"{project}/{project}.csproj")
                       for p in [*files, *added]):
                problems.append(f"batch {name}: project not present: {project}")
        for project, minimum in batch["tests"].items():
            if not isinstance(minimum, int) or minimum < 1:
                problems.append(f"batch {name}: test minimum must be positive: {project}")

    upstream_checked = 0
    if args.legacy:
        for local, entry in files.items():
            source = entry.get("from", local)
            blob = subprocess.run(["git", "cat-file", "blob", f"{commit}:{source}"], cwd=args.legacy,
                                  capture_output=True, check=False)
            if blob.returncode != 0 or digest(blob.stdout) != entry["upstream"]:
                problems.append(f"upstream digest does not match {commit[:9]}:{source}")
            upstream_checked += 1

    summary = {
        "commit": commit, "files": len(files), "verbatim": len(files) - adapted, "adapted": adapted,
        "added": len(added), "batches": sorted(batches), "upstreamRecomputed": upstream_checked,
        "pass": not problems,
    }
    if args.report:
        args.report.parent.mkdir(parents=True, exist_ok=True)
        args.report.write_text(json.dumps(summary, ensure_ascii=False, indent=2) + "\n")
    if problems:
        raise SystemExit("\n".join(problems))
    print("Reuse sources:", json.dumps(summary, ensure_ascii=False))


if __name__ == "__main__":
    main()