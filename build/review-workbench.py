"""W02. Recompute the review lock offline from immutable Git objects and a DSH tree export."""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import subprocess
from xml.etree import ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
LOCK = ROOT / "tests/workbench/baselines.json"


def legacy_blob(repo, revision, path):
    return subprocess.check_output(["git", "-C", repo, "show", f"{revision}:{path}"])


def tree(repo, revision):
    raw = subprocess.check_output(["git", "-C", repo, "ls-tree", "-r", "-t", "-z", revision])
    entries = {}
    for row in raw.decode().split("\0"):
        if row:
            info, path = row.split("\t", 1)
            _, kind, oid = info.split(" ")
        if kind == "blob" or (kind == "tree" and path.startswith("src/") and path.count("/") == 1):
            entries[path] = oid
    return entries


def closure(graph, roots, expected):
    found = set(roots)
    while True:
        extra = {child for parent in found for child in graph[parent]} - found
        if not extra:
            break
        found.update(extra)
    if len(found) != expected:
        raise ValueError(f"Dependency graph changed: expected {expected}, got {len(found)}")
    return sorted(found)


def inventory(repo, upstream, manifest):
    revision = manifest["legacy"]
    old = tree(repo, revision)
    here = tree(ROOT, manifest["longe"])
    if upstream["sha"] != manifest["dsh"] or upstream.get("truncated", True):
        raise ValueError("Missing or mismatched DSH source tree.")
    dsh = {row["path"]: row["sha"] for row in upstream["tree"] if row["type"] == "blob"}
    manifest["dshFiles"] = {p: dsh[p] for p in manifest["dshFiles"]}
    manifest["legacyFiles"] = {p: old[p] for p in manifest["legacyFiles"]}
    if manifest["legacyBehavior"].encode() not in legacy_blob(repo, revision, "AGENTS.md"):
        raise ValueError("Legacy behavior anchor mismatch.")

    def read(path):
        return legacy_blob(repo, revision, path)

    graph = {}
    todo = list(manifest["roots"])
    while todo:
        name = todo.pop()
        if name in graph:
            continue
        entry = f"src/{name}/{name}.csproj"
        project = ET.fromstring(read(entry))
        refs = {Path(node.attrib["Include"].replace("\\", "/")).stem
                for node in project.iter("ProjectReference")}
        graph[name] = refs
        todo.extend(refs)
    projects = closure(graph, manifest["roots"], 44)
    indirect = set(projects) - set(manifest["roots"]) - set(manifest["existing"])
    if set(manifest["indirect"]) != indirect:
        raise ValueError(f"Review required for {indirect ^ set(manifest['indirect'])}")
    manifest["projects"] = {
        name: {"project": old[f"src/{name}/{name}.csproj"], "tree": old["src/" + name],
               "referencedBy": sorted(k for k in projects if name in graph[k])} for name in projects
    }

    packages = [p for p in old if p.startswith("web/packages/") and
                p.endswith("/package.json") and len(Path(p).parts) == 5]
    raw = {p: json.loads(read(p)) for p in packages}
    names = {pkg["name"]: path for path, pkg in raw.items()}
    web = {pkg["name"]: (set(pkg.get("dependencies", {})) | set(pkg.get("peerDependencies", {}))) & names.keys()
           for pkg in raw.values()}
    selected = closure(web, [raw[f"web/packages/{path}/package.json"]["name"] for path in manifest["webRoots"]], 68)
    if len(web) != 234:
        raise ValueError("Legacy UI package count changed.")
    manifest["webPackages"] = {names[name]: old[names[name]] for name in selected}

    prefix = "src/Longe.LocalStorage/"
    shared = {p: old[p] for p in old if p.startswith(prefix)}
    current = {p.removeprefix("runtime/cordis/"): sha for p, sha in here.items()
               if p.startswith("runtime/cordis/" + prefix)}
    if current != shared or len(shared) != 30:
        raise ValueError("Existing LocalStorage source no longer matches the original.")
    manifest["localStorage"] = shared
    return manifest


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--legacy", type=Path, required=True)
    parser.add_argument("--dsh-tree", type=Path, required=True)
    parser.add_argument("--write", action="store_true")
    args = parser.parse_args()
    current = LOCK.read_text(encoding="utf-8")
    result = inventory(args.legacy.resolve(), json.loads(args.dsh_tree.read_bytes()), json.loads(current))
    new = json.dumps(result, indent=2, ensure_ascii=False) + "\n"
    if args.write:
        LOCK.write_text(new, encoding="utf-8")
    elif current != new:
        raise SystemExit("Review lock differs from resolved sources.")
    print("W02: 44 projects, 68 / 234 UI packages, 30 identical LocalStorage files,",
          len(result["legacyFiles"]), "legacy blobs,", len(result["dshFiles"]), "DSH blobs.")
