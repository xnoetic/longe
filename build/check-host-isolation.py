"""Projects under host/ must not reach any project under runtime/reuse/ (#111, D-51).

Walks host/Longe.slnx and every host project file, follows ProjectReference and Import
transitively, including the Directory.Build.props and Directory.Build.targets that MSBuild
picks up for each visited project, and fails if any resolved path lies under runtime/reuse/.
A reference whose path still contains an unexpanded MSBuild property also fails: it cannot
be shown to stay outside runtime/reuse/.
"""
from __future__ import annotations

import argparse
import json
from pathlib import Path
import re
from xml.etree import ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
KNOWN = ("$(MSBuildThisFileDirectory)", "$(MSBuildProjectDirectory)")


def inside(path: Path, parent: Path) -> bool:
    return path == parent or parent in path.parents


def rel(path: Path, root: Path = ROOT) -> str:
    return path.relative_to(root).as_posix() if inside(path, root) else path.as_posix()


def auto_imports(project: Path, root: Path = ROOT) -> list[Path]:
    found = []
    for name in ("Directory.Build.props", "Directory.Build.targets"):
        folder = project.parent
        while inside(folder, root):
            if (folder / name).is_file():
                found.append(folder / name)
                break
            folder = folder.parent
    return found


def references(file: Path) -> list[tuple[str, str]]:
    root = ET.parse(file).getroot()
    rows = []
    for element in root.iter():
        tag = element.tag.rsplit("}", 1)[-1]
        if tag == "ProjectReference" and "Include" in element.attrib:
            rows.append(("ProjectReference", element.attrib["Include"]))
        elif tag == "Import" and "Project" in element.attrib:
            rows.append(("Import", element.attrib["Project"]))
        elif tag == "Project" and file.suffix == ".slnx" and "Path" in element.attrib:
            rows.append(("Solution", element.attrib["Path"]))
    return rows


def resolve(file: Path, raw: str) -> Path | None:
    text = raw
    for token in KNOWN:
        text = text.replace(token, str(file.parent) + "/")
    if "$(" in text or "@(" in text or "%(" in text:
        return None
    return Path(re.sub(r"[\\/]+", "/", text) if Path(text).is_absolute() else
                str(file.parent / re.sub(r"[\\/]+", "/", text))).resolve()


def check(root: Path = ROOT) -> dict:
    root = root.resolve()
    host, reuse = root / "host", root / "runtime/reuse"
    # bin/ and obj/ hold build output generated from the project files checked here
    # (NuGet's *.nuget.g.props/targets import packages from the NuGet cache).
    def source(path: Path) -> bool:
        return not {"bin", "obj"} & set(path.relative_to(host).parts)
    start = [path for pattern in ("*.slnx", "*.csproj", "*.props", "*.targets")
             for path in sorted(host.rglob(pattern)) if source(path)]
    queue, seen = list(start), set()
    offending, unresolved = [], []
    while queue:
        file = queue.pop(0).resolve()
        if file in seen or not file.is_file():
            continue
        seen.add(file)
        if file.suffix == ".csproj":
            queue.extend(auto_imports(file, root))
        for kind, raw in references(file):
            target = resolve(file, raw)
            if target is None:
                unresolved.append({"from": rel(file, root), "kind": kind, "reference": raw})
                continue
            if inside(target, reuse):
                offending.append({"from": rel(file, root), "kind": kind, "to": rel(target, root)})
            elif target.is_file():
                queue.append(target)
    host_projects = sorted(rel(p.resolve(), root) for p in host.rglob("*.csproj") if source(p))
    return {"hostProjects": host_projects, "filesVisited": len(seen),
            "references": offending, "unresolved": unresolved,
            "pass": bool(host_projects) and not offending and not unresolved}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    result = check()
    if args.report:
        args.report.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n")
    for row in result["references"]:
        print(f"host reaches runtime/reuse: {row['from']} -> {row['to']} ({row['kind']})")
    for row in result["unresolved"]:
        print(f"unresolved reference: {row['from']}: {row['reference']} ({row['kind']})")
    print(f"Host isolation: {len(result['hostProjects'])} host projects, "
          f"{result['filesVisited']} files visited, {len(result['references'])} references into runtime/reuse")
    return 0 if result["pass"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
