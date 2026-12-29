#!/usr/bin/env python3
"""M12 P0 publish configuration audit:
- Baseline (JIT + Server GC/DATAS) vs R2R + Server GC/DATAS vs R2R + Workstation GC vs R2R + Workstation GC + ConserveMemory=9
- PublishTrimmed warning inventory (without modifying repo TreatWarningsAsErrors)
- Real T0->T2 handoff latency and macOS phys_footprint (proc_pid_rusage, RUSAGE_INFO_V0)
- Re-runs tests/host/test_production_pipes.py against the R2R published binary.
"""
from __future__ import annotations

from collections import Counter
import argparse
import platform
import statistics
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
from stage_worker import stage_worker
from production_probe import HELPERS, PR0, direct, measure_list, process, template_profile


ROOT = Path(__file__).resolve().parents[2]
CSPROJ = ROOT / "host/Longe.Host/Longe.Host.csproj"


def dir_size_bytes(path: Path) -> int:
    total = 0
    for p in path.rglob("*"):
        if p.is_file() and not p.is_symlink():
            total += p.stat().st_size
    return total


def publish(out_dir: Path, props: list[str]) -> tuple[int, str]:
    cmd = [
        "dotnet", "publish", str(CSPROJ),
        "-c", "Release", "-r", "osx-arm64", "--self-contained", "true",
        "--nologo", "-m:1", "-p:TreatWarningsAsErrors=true", "-o", str(out_dir),
        *props,
    ]
    proc = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True, timeout=600)
    return proc.returncode, proc.stdout + "\n" + proc.stderr



def stats(samples: list[float]) -> dict:
    return {"first": samples[0], "repeat": samples[1:], "maximum": max(samples),
            "median": statistics.median(samples), "repeatMedian": statistics.median(samples[1:])}


def audit(work: Path, runs: int) -> dict:
    bootstrap = work / "bootstrap"
    PR0.run(["dotnet", "build", str(CSPROJ), "-c", "Release", "-o", str(bootstrap),
             "-p:TreatWarningsAsErrors=true", "-m:1"])
    PR0.run(["dotnet", "build", "tools/perf/Longe.PerfHarness/Longe.PerfHarness.csproj",
             "-c", "Release", "--nologo", "-m:1"])
    fixture = work / "fixture"
    PR0.run(["dotnet", "tools/perf/Longe.PerfHarness/bin/Release/net10.0/Longe.PerfHarness.dll",
             "generate", "--out", str(fixture), "--sessions", "2048", "--events-per-session", "12",
             "--memories", "2048", "--apps", "6", "--wirings", "12", "--seed", "42", "--repo-root", str(ROOT)])
    profile, key, metadata = template_profile(fixture, work / "template", ["dotnet", str(bootstrap / "Longe.Host.dll")])
    print("Synthetic production profile", metadata, flush=True)
    report = {"fixture": metadata, "revision": subprocess.check_output(
        ["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip(),
        "dirty": bool(subprocess.check_output(["git", "status", "--porcelain"], cwd=ROOT)), "configs": {}}
    configs = {
        "jit-server-datas": (False, True),
        "r2r-server-datas": (True, True),
        "r2r-workstation": (True, False),
    }
    for name, (r2r, server) in configs.items():
        folder = work / name
        rc, log = publish(folder, [f"-p:PublishReadyToRun={str(r2r).lower()}",
                                   f"-p:ServerGarbageCollection={str(server).lower()}"])
        if rc:
            raise RuntimeError(f"Cannot publish {name}: {log[-1200:]}")
        stage_worker(PR0, folder, work / ("worker-" + name), ready_to_run=r2r)
        if not (folder / "libe_sqlite3.dylib").is_file():
            raise RuntimeError(f"No M11 SQLite runtime in {name}")
        config = json.loads((folder / "Longe.Host.runtimeconfig.json").read_text())
        if config["runtimeOptions"]["configProperties"].get("System.GC.Server", False) is not server:
            raise RuntimeError(f"GC mode mismatch in {name}")
    selected = "r2r-workstation"
    modes = [*configs, selected + "-conserve9"]
    for index in range(runs):
        # Rotate the first mode and retain every observation, including first-run system checks.
        rotate = index % len(modes)
        for name in modes[rotate:] + modes[:rotate]:
            conserve = name.endswith("-conserve9")
            folder = work / (selected if conserve else name)
            item = report["configs"].setdefault(name, {"publishBytes": dir_size_bytes(folder), "samples": []})
            with tempfile.TemporaryDirectory(dir=work, prefix="production-") as td:
                fake = Path(td)
                shutil.copytree(profile, HELPERS["profile_path"](fake))
                def pipe(home):
                    return HELPERS["PipeSession"](home, command=[str(folder / "Longe.Host")], conserve=conserve)
                with direct(fake, pipe) as (child, first, start, handoff, initial):
                    sample = {"handoffMs": handoff, "handoffBytes": initial, **measure_list(first, key, start)}
                    sample["afterListBytes"] = process(child.proc.pid)[1]
                    item["samples"].append(sample)
                    print(name, index + 1, sample, flush=True)
    for item in report["configs"].values():
        item["summary"] = {field: stats([sample[field] for sample in item["samples"]])
                           for field in ("handoffMs", "handoffBytes", "listReturnedMs", "listDurationMs", "afterListBytes")}

    # Trimming is an audit, not the shipping configuration. Preserve the strict failure
    # and its diagnostics. Never ship a trimmed output just because both sides warned.
    rc, log = publish(work / "trim-audit", ["-p:PublishTrimmed=true", "-p:TrimMode=partial",
                                           "-p:PublishReadyToRun=false"])
    diagnostics = set()
    for line in log.splitlines():
        match = re.search(r"\b(IL\d{4})\b", line)
        if match:
            diagnostics.add((match[1], line.strip()))
    if rc and not diagnostics:
        raise RuntimeError(f"Unexpected trim failure: {log[-1200:]}")
    report["trimAudit"] = {"exitCode": rc, "canShip": rc == 0 and not diagnostics,
                           "distinctDiagnostics": dict(Counter(code for code, _ in diagnostics))}
    print("Strict trimming audit", report["trimAudit"], flush=True)
    result = subprocess.run([sys.executable, "-B", "-m", "unittest", "tests.host.test_production_pipes", "-v"],
                            cwd=ROOT, env=dict(os.environ, LONGE_HOST_BIN=str(work / selected / "Longe.Host")),
                            capture_output=True, text=True, timeout=240)
    ran = re.search(r"Ran (\d+) tests?", result.stderr)
    if result.returncode or not ran or int(ran[1]) < 7 or "skipped=" in result.stderr:
        raise RuntimeError("R2R entry regression: " + result.stderr[-1100:])
    report["r2rPipeTests"] = int(ran[1])
    # Repeat the authenticated --apps UI entry against the published host,
    # after measurements, so browser startup cannot bias the timed sample.
    result = subprocess.run([sys.executable, "-B", "tests/browser/production_entry.py"],
                            cwd=ROOT, env=dict(os.environ, LONGE_HOST_BIN=str(work / selected / "Longe.Host")),
                            capture_output=True, text=True, timeout=120)
    if result.returncode or "A-106 authenticated empty management window, no profile written" not in result.stdout:
        raise RuntimeError("R2R empty management regression (rerun tests/browser/production_entry.py)")
    report["r2rEmptyManagement"] = True
    layout = subprocess.run([sys.executable, "-B", "tests/browser/production_layout.py"],
                            cwd=ROOT, env=dict(os.environ, LONGE_HOST_BIN=str(work / selected / "Longe.Host")),
                            capture_output=True, text=True, timeout=210)
    if layout.returncode or "A-108 independent stores" not in layout.stdout:
        raise RuntimeError("R2R layout regression (rerun tests/browser/production_layout.py)")
    report["r2rLayoutRecovery"] = True
    return report


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--out-json", type=Path)
    parser.add_argument("--runs", type=int, default=5)
    args = parser.parse_args()
    if sys.platform != "darwin" or platform.machine() != "arm64" or args.runs < 2:
        parser.error("requires macOS arm64 and at least two runs")
    if args.out_json:
        if args.out_json.exists() or args.out_json.is_symlink():
            parser.error("--out-json must be a new file")
        destination = PR0.ensure_safe_workdir(args.out_json)
    else:
        destination = PR0.new_run_directory(None) / "p0-publish-audit.json"
    os.umask(0o077)
    with tempfile.TemporaryDirectory(prefix="longe-p0-publish-") as directory:
        report = audit(Path(directory), args.runs)
    with destination.open("x") as out:
        json.dump(report, out, ensure_ascii=False, indent=2, allow_nan=False)
        out.write("\n")
    print(f"Saved report to {destination}", flush=True)


if __name__ == "__main__":
    main()
