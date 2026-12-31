"""Nothing outside runtime/reuse/ may reach it (#111, #121, D-51).

Starts from every solution and MSBuild project file in the repository outside runtime/reuse/, including the
Directory.Build.props and Directory.Build.targets MSBuild picks up, and follows ProjectReference, Import and
solution entries transitively. Build output, restored dependencies, hidden folders and nested checkouts are
skipped. Every path written in a visited file counts, not only references: linked sources and other items
(Compile, Content, None, EmbeddedResource, Analyzer, AdditionalFiles, ...), a Reference's HintPath, and any
other attribute or element value. A path resolves against the folder of the file that writes it, with
either slash, and counts when it lands under runtime/reuse/ (compared case-insensitively). A wildcard
pattern counts when it can match a path there. #307 and #308 also check the workbench command
supervisor's native sources, including local header includes and links outside the reviewed directory.

$(MSBuildThisFileDirectory) and $(MSBuildProjectDirectory) are expanded. Any other $(...), @(...) or %(...)
may stand for any path, so only the folders written before it are checked and the rest is not guessed. A
ProjectReference, Import or solution entry that cannot be followed for that reason fails closed: it cannot
be shown to stay outside runtime/reuse/.
"""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import posixpath
import re
from xml.etree import ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
KNOWN = ("$(MSBuildThisFileDirectory)", "$(MSBuildProjectDirectory)")
SOLUTIONS = {".slnx", ".sln"}
FILES = SOLUTIONS | {".csproj", ".fsproj", ".vbproj", ".proj", ".props", ".targets", ".projitems"}
# bin/ and obj/ hold build output generated from the files checked here (NuGet's *.nuget.g.props/targets
# import packages from the NuGet cache); node_modules/ and TestResults/ hold restored or generated files.
# Hidden folders (.git, .lake, .vs, ...) and folders with their own .git are tool state or other checkouts.
SKIP = {"bin", "obj", "node_modules", "TestResults"}
EDGES = {("ProjectReference", "Include"): "ProjectReference", ("Import", "Project"): "Import"}
UNEXPANDED = re.compile(r"[$@%]\(")
WILDCARD = re.compile(r"[*?]")
QUOTED = re.compile(r"'([^']*)'|\"([^\"]*)\"")
SLN_PROJECT = re.compile(r'^\s*Project\("[^"]*"\)\s*=\s*"[^"]*"\s*,\s*"([^"]+)"', re.M)


def inside(path: Path, parent: Path) -> bool:
    return path == parent or parent in path.parents


def rel(path: Path, root: Path = ROOT) -> str:
    return path.relative_to(root).as_posix() if inside(path, root) else path.as_posix()


def folded(path: Path) -> list[str]:
    return [part.casefold() for part in path.parts]


def sources(root: Path) -> list[Path]:
    """Solution and project files in the repository outside runtime/reuse/."""
    reuse, found = root / "runtime" / "reuse", []
    for folder, folders, files in os.walk(root):
        here = Path(folder)
        folders[:] = sorted(name for name in folders if name not in SKIP and not name.startswith(".")
                            and here / name != reuse and not (here / name / ".git").exists())
        found += [here / name for name in sorted(files) if Path(name).suffix.lower() in FILES]
    return found


def local(name: str) -> str:
    return name.rsplit("}", 1)[-1]


def written(file: Path) -> list[tuple[str, str, bool]]:
    """(kind, value, followed) for every attribute and element value in a solution or project file."""
    if file.suffix.lower() == ".sln":
        return [("Solution", path, True) for path in SLN_PROJECT.findall(file.read_text(errors="replace"))]
    rows = []
    for parent in ET.parse(file).getroot().iter():
        if not isinstance(parent.tag, str):
            continue
        owner = local(parent.tag)
        for name, value in parent.attrib.items():
            name = local(name)
            edge = EDGES.get((owner, name)) or (
                "Solution" if file.suffix.lower() == ".slnx" and (owner, name) == ("Project", "Path") else None)
            rows.append((edge or (owner if name == "Include" else f"{owner} {name}"), value, edge is not None))
        for child in parent:
            if isinstance(child.tag, str) and child.text and child.text.strip():
                rows.append((f"{owner} {local(child.tag)}", child.text, False))
    return rows


def candidates(value: str, followed: bool) -> list[str]:
    """Paths a value may hold: each ;-separated item, and for other values also every quoted part and every
    word of an item that holds several (a condition or a command line)."""
    found = []
    for item in value.split(";"):
        item = item.strip()
        found.append(item)
        if not followed:
            found += [a or b for a, b in QUOTED.findall(item)]
            words = item.split()
            found += words if len(words) > 1 else []
    return list(dict.fromkeys(word.strip("'\"") for word in found if word.strip("'\"")))


def matches(pattern: str, name: str) -> bool:
    expression = "".join("[^/]*" if c == "*" else "[^/]" if c == "?" else re.escape(c) for c in pattern)
    return re.fullmatch(expression, name, re.IGNORECASE) is not None


def reaches(pattern: list[str], target: list[str], strict: bool) -> bool:
    """Can a path matching the MSBuild wildcard segments lie inside the folder `target` (strictly below it
    when `strict`)? `**` stands for any number of folders, `*` and `?` for characters within one."""
    if not target:
        return bool(pattern) or not strict
    if not pattern:
        return False
    if pattern[0] == "**":
        return reaches(pattern[1:], target, strict) or reaches(pattern, target[1:], strict)
    return matches(pattern[0], target[0]) and reaches(pattern[1:], target[1:], strict)


def locate(file: Path, raw: str, reuse: Path, root: Path) -> dict:
    """Where one written path points: whether it can land under runtime/reuse/, the path to show, whether an
    unexpanded property hid part of it, and the file to follow when it names one exactly."""
    text = raw
    for token in KNOWN:
        text = text.replace(token, file.parent.as_posix() + "/")
    text = text.replace("\\", "/")
    hidden = UNEXPANDED.search(text)
    if hidden:
        # The rest may be any path: keep only the folders written before it.
        text = text[:text.rfind("/", 0, hidden.start()) + 1]
        if not text:
            return {"lands": False, "shown": None, "hidden": True, "follow": None}
    parts = posixpath.normpath(posixpath.join(file.parent.as_posix(), text)).split("/")
    cut = next((i for i, part in enumerate(parts) if WILDCARD.search(part)), len(parts))
    fixed, pattern = Path("/".join(parts[:cut]) or "/").resolve(), parts[cut:]
    base, target = folded(fixed), folded(reuse)
    lands = base[:len(target)] == target or (
        target[:len(base)] == base and reaches(pattern, target[len(base):], strict=not hidden))
    return {"lands": lands, "shown": "/".join([rel(fixed, root), *pattern]), "hidden": bool(hidden),
            "follow": None if hidden or pattern else fixed}


def check_native_commands(root: Path, offending: list, unresolved: list) -> list[str]:
    """The workbench builds its own audited subset. A C include is a dependency too."""
    native = root / "runtime/workbench/Longe.Agent/native"
    if not native.parent.is_dir():
        return []  # Standalone checker fixtures may contain only the Host.
    required = {native / "longe-command.c", native / "command-sandbox.h"}
    files = sorted(required | {p for p in native.rglob("*") if p.suffix in (".c", ".h")})
    for file in files:
        row = {"from": rel(file, root), "kind": "command helper", "reference": rel(file, root)}
        if not inside(file.resolve(), native):
            offending.append({**row, "to": rel(file.resolve(), root)})
            continue
        if not file.is_file():
            unresolved.append(row)
            continue
        text = file.read_text().replace("\\\n", "")
        for include in re.findall(r'^\s*#\s*(?:include|import)\s*(.+)$', text, re.M):
            if re.fullmatch(r'<[\w./-]+>', include) and '..' not in include and not include.startswith('</'):
                continue  # System header.
            item = {**row, "kind": "native include", "reference": include}
            quoted = re.fullmatch(r'"([^"]+)"', include)
            if not quoted:
                unresolved.append(item)
                continue
            target = (file.parent / quoted[1]).resolve()
            if not inside(target, native):
                offending.append({**item, "to": rel(target, root)})
            elif target not in files:
                unresolved.append(item)
    return [rel(file, root) for file in files]


def check(root: Path = ROOT) -> dict:
    root = root.resolve()
    reuse = root / "runtime" / "reuse"
    start = sources(root)
    queue, seen = list(start), set()
    offending, unresolved = [], []
    while queue:
        entry = queue.pop(0)
        file = entry.resolve()
        if inside(file, reuse):
            offending.append({"from": rel(entry, root), "kind": "link", "reference": rel(entry, root),
                              "to": rel(file, root)})
            continue
        if file in seen or not file.is_file():
            continue
        seen.add(file)
        try:
            values = written(file)
        except (ET.ParseError, OSError) as error:
            unresolved.append({"from": rel(file, root), "kind": "unreadable", "reference": str(error)})
            continue
        for kind, raw, followed in values:
            for path in candidates(raw, followed):
                found = locate(file, path, reuse, root)
                row = {"from": rel(file, root), "kind": kind, "reference": path}
                if found["lands"]:
                    if {**row, "to": found["shown"]} not in offending:
                        offending.append({**row, "to": found["shown"]})
                elif followed and found["hidden"]:
                    unresolved.append(row)
                elif followed and found["follow"] is not None and found["follow"].is_file():
                    queue.append(found["follow"])
    native_files = check_native_commands(root, offending, unresolved)
    host = root / "host"
    host_projects = sorted(rel(p, root) for p in start if p.suffix == ".csproj" and inside(p, host))
    return {"projects": [rel(p, root) for p in start], "hostProjects": host_projects,
            "filesVisited": len(seen), "commandSources": native_files, "references": offending, "unresolved": unresolved,
            "pass": bool(host_projects) and not offending and not unresolved}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--report", type=Path)
    args = parser.parse_args()
    result = check()
    if args.report:
        args.report.write_text(json.dumps(result, ensure_ascii=False, indent=2) + "\n")
    for row in result["references"]:
        print(f"{row['from']} reaches runtime/reuse: {row['to']} ({row['kind']}: {row['reference']})")
    for row in result["unresolved"]:
        print(f"unresolved reference: {row['from']}: {row['reference']} ({row['kind']})")
    print(f"Isolation from runtime/reuse: {len(result['projects'])} solution and project files outside it "
          f"({len(result['hostProjects'])} host projects), {result['filesVisited']} files visited, "
          f"{len(result['references'])} references into runtime/reuse")
    return 0 if result["pass"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
