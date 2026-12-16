"""Take files from the pinned longe-legacy commit into runtime/reuse and keep upstream.json in step.

build/check-reuse.py checks the result; this script only records what was taken, adapted or added.

Usage (from the repository root):
    python3 -B build/reuse-take.py --legacy ../longe-legacy take <legacy-path>... [--to <local-path>]
    python3 -B build/reuse-take.py adapt <local-path> "<reason>"     # after editing a taken file
    python3 -B build/reuse-take.py add <local-path> "<reason>"       # a file written for this repository
    python3 -B build/reuse-take.py drop <local-path>                 # remove a file and its entry
    python3 -B build/reuse-take.py refresh                           # re-record adapted and added digests

Paths in runtime/reuse mirror the legacy tree unless --to says otherwise. Directories are taken whole.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
REUSE = ROOT / "runtime/reuse"
MANIFEST = REUSE / "upstream.json"
PINNED = "7d9f6a6c78c72ac2d0db4843995c2861809e18a4"


def digest(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def load() -> dict:
    if MANIFEST.exists():
        return json.loads(MANIFEST.read_text())
    return {"repository": "xnoetic/longe-legacy", "commit": PINNED, "batches": {}, "files": {}, "added": {}}


def save(manifest: dict) -> None:
    manifest["files"] = dict(sorted(manifest["files"].items()))
    manifest["added"] = dict(sorted(manifest["added"].items()))
    MANIFEST.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n")


def git(legacy: Path, *args: str) -> bytes:
    return subprocess.run(["git", *args], cwd=legacy, capture_output=True, check=True).stdout


def take(manifest: dict, legacy: Path, sources: list[str], to: str | None) -> None:
    commit = manifest["commit"]
    for source in sources:
        listing = [f for f in git(legacy, "ls-tree", "-r", "--name-only", commit, "--", source).decode().splitlines()
                   if "/bin/" not in f and "/obj/" not in f]
        if not listing:
            raise SystemExit(f"not found at {commit[:9]}: {source}")
        for file in listing:
            if to is None:
                local = file
            elif len(listing) == 1 and file == source:
                local = to
            else:
                local = str(Path(to) / file[len(source.rstrip("/")) + 1:])
            data = git(legacy, "cat-file", "blob", f"{commit}:{file}")
            target = REUSE / local
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(data)
            entry = {"upstream": digest(data)}
            if local != file:
                entry["from"] = file
            manifest["files"][local] = entry
            print("take", local)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0])
    parser.add_argument("--legacy", type=Path, default=ROOT.parent / "longe-legacy",
                        help="local clone of longe-legacy (default: ../longe-legacy)")
    commands = parser.add_subparsers(dest="command", required=True)
    p_take = commands.add_parser("take")
    p_take.add_argument("sources", nargs="+")
    p_take.add_argument("--to")
    for name in ("adapt", "add"):
        p = commands.add_parser(name)
        p.add_argument("path")
        p.add_argument("reason")
    commands.add_parser("drop").add_argument("path")
    commands.add_parser("refresh")
    args = parser.parse_args()

    manifest = load()
    if args.command == "take":
        take(manifest, args.legacy, args.sources, args.to)
    elif args.command == "adapt":
        entry = manifest["files"][args.path]
        current = digest((REUSE / args.path).read_bytes())
        if current == entry["upstream"]:
            raise SystemExit(f"{args.path} is unchanged; do not mark it adapted")
        entry["reason"], entry["local"] = args.reason, current
    elif args.command == "add":
        manifest["added"][args.path] = {"sha256": digest((REUSE / args.path).read_bytes()), "reason": args.reason}
    elif args.command == "drop":
        manifest["files"].pop(args.path, None)
        manifest["added"].pop(args.path, None)
        (REUSE / args.path).unlink(missing_ok=True)
    elif args.command == "refresh":
        for local, entry in manifest["files"].items():
            current = digest((REUSE / local).read_bytes())
            if "reason" in entry:
                entry["local"] = current
            elif current != entry["upstream"]:
                print("unrecorded change:", local)
        for local, entry in manifest["added"].items():
            entry["sha256"] = digest((REUSE / local).read_bytes())
    save(manifest)


if __name__ == "__main__":
    main()