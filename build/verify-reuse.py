"""Reused longe-legacy batches under runtime/reuse: provenance, build and the original tests.

Not wired into the Host or the Workbench. Passing here shows the migrated code still behaves as its legacy
tests describe; it does not accept any M4, M7 or M8 scenario.
"""
from __future__ import annotations

import json
import os
from pathlib import Path
import subprocess
import time
from xml.etree import ElementTree as ET

from local_run import local_context

ROOT = Path(__file__).resolve().parents[1]
REUSE = ROOT / "runtime/reuse"
OUT = ROOT / "artifacts/verification"
CONTEXT = local_context()
os.chdir(ROOT)
OUT.mkdir(parents=True, exist_ok=True)
STARTED = time.time_ns()


def run(*args):
    print("+", *args, flush=True)
    subprocess.run(args, cwd=ROOT, check=True, timeout=1800)


def fresh(name):
    path = OUT / name
    if not path.is_file() or path.stat().st_mtime_ns < STARTED or path.stat().st_size == 0:
        raise SystemExit(f"Missing, empty or stale report: {name}")
    return path


def results(name):
    root = ET.parse(fresh(name)).getroot()
    rows = root.findall(".//{*}UnitTestResult")
    outcomes = {}
    for row in rows:
        outcomes.setdefault(row.attrib["outcome"], []).append(row.attrib["testName"])
    return outcomes


def project_file(project):
    found = sorted(REUSE.glob(f"*/{project}/{project}.csproj"))
    if len(found) != 1:
        raise SystemExit(f"Expected one project file for {project}, found {len(found)}")
    return found[0]


def main():
    run("python3", "-B", "build/check-reuse.py", "--report", str(OUT / "reuse-sources.json"))
    # #111, #121: nothing outside runtime/reuse/ may reach it (D-51: the legacy admission is not wired).
    run("python3", "-B", "build/check-host-isolation.py", "--report", str(OUT / "reuse-host-isolation.json"))
    run("dotnet", "build", str(REUSE / "Longe.Reuse.slnx"), "--nologo", "-c", "Debug", "-m:1")
    manifest = json.loads((REUSE / "upstream.json").read_text())
    batches = {}
    for name, batch in manifest["batches"].items():
        allowed_skips = set(batch.get("skips", []))
        counts = {}
        for project, minimum in batch["tests"].items():
            report = f"reuse-{project}.trx"
            run("dotnet", "test", str(project_file(project)), "--no-build", "--nologo",
                "--logger", f"trx;LogFileName={report}", "--results-directory", str(OUT))
            outcomes = results(report)
            passed = len(outcomes.pop("Passed", []))
            skipped = outcomes.pop("NotExecuted", [])
            if outcomes:
                raise SystemExit(f"{project}: unexpected outcomes {sorted(outcomes)}")
            if passed < minimum:
                raise SystemExit(f"{project}: {passed} passed, expected at least {minimum}")
            if set(skipped) - allowed_skips:
                raise SystemExit(f"{project}: undeclared skips {sorted(set(skipped) - allowed_skips)}")
            counts[project] = {"passed": passed, "skipped": sorted(skipped)}
        batches[name] = {"title": batch["title"], "tests": counts}
    sources = json.loads(fresh("reuse-sources.json").read_text())
    isolation = json.loads(fresh("reuse-host-isolation.json").read_text())
    evidence = {**CONTEXT, "sources": sources, "batches": batches, "hostIsolation": isolation,
                "passed": sum(t["passed"] for b in batches.values() for t in b["tests"].values()),
                "wired": False, "pass": sources["pass"] is True and isolation["pass"] is True}
    (OUT / "reuse.json").write_text(json.dumps(evidence, ensure_ascii=False, indent=2) + "\n")
    print("Reuse batches:", json.dumps({k: v["tests"] for k, v in batches.items()}, ensure_ascii=False))


if __name__ == "__main__":
    main()