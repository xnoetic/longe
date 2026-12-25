#!/usr/bin/env python3
"""M12 P0 publish configuration audit:
- Baseline (JIT + Server GC/DATAS) vs R2R + Server GC/DATAS vs R2R + Workstation GC vs R2R + Workstation GC + ConserveMemory=9
- PublishTrimmed warning inventory (without modifying repo TreatWarningsAsErrors)
- Real T0->T2 handoff latency and macOS phys_footprint (/usr/bin/footprint)
- Re-runs tests/host/test_production_pipes.py against the R2R published binary.
"""
from __future__ import annotations

from collections import Counter
from http.client import HTTPConnection
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time


ROOT = Path(__file__).resolve().parents[2]
CSPROJ = ROOT / "host/Longe.Host/Longe.Host.csproj"


def dir_size_bytes(path: Path) -> int:
    total = 0
    for p in path.rglob("*"):
        if p.is_file() and not p.is_symlink():
            total += p.stat().st_size
    return total


def footprint_mb(pid: int) -> float | None:
    if sys.platform != "darwin":
        return None
    proc = subprocess.run(["/usr/bin/footprint", "-p", str(pid)], capture_output=True, text=True, timeout=15)
    if proc.returncode != 0:
        return None
    m = re.search(r"phys_footprint:\s*([\d.]+)\s*([KMG]?B)", proc.stdout, re.IGNORECASE)
    if not m:
        return None
    val = float(m.group(1))
    unit = m.group(2).upper()
    if unit == "KB":
        return round(val / 1024.0, 2)
    if unit == "GB":
        return round(val * 1024.0, 2)
    if unit == "B":
        return round(val / (1024.0 * 1024.0), 2)
    return round(val, 2)


def measure_binary(binary: Path, runs: int = 5, runtime_env: dict[str, str] | None = None) -> dict:
    t2_ms: list[float] = []
    fp_t2: list[float] = []
    fp_after_api: list[float] = []

    for i in range(runs):
        with tempfile.TemporaryDirectory(prefix="longe-p0-bench-") as td:
            fake_home = Path(td)
            (fake_home / "tmp").mkdir()
            h2s_r, h2s_w = os.pipe()
            s2h_r, s2h_w = os.pipe()
            os.set_inheritable(h2s_r, False)
            os.set_inheritable(s2h_w, False)
            os.set_inheritable(h2s_w, True)
            os.set_inheritable(s2h_r, True)

            env = {
                "HOME": str(fake_home),
                "PATH": os.environ.get("PATH", "/usr/bin:/bin"),
                "TMPDIR": str(fake_home / "tmp"),
                "LANG": "C.UTF-8",
                **(runtime_env or {}),
            }
            t0 = time.monotonic()
            proc = subprocess.Popen(
                [str(binary), "--production", "--shell-pipe", "--pipe-out", str(h2s_w), "--pipe-in", str(s2h_r), "--entry", "home"],
                env=env,
                stdin=subprocess.DEVNULL,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.PIPE,
                pass_fds=(h2s_w, s2h_r),
                close_fds=True,
            )
            os.close(h2s_w)
            os.close(s2h_r)
            try:
                with os.fdopen(h2s_r, "rb", buffering=0) as rf:
                    line = rf.readline()
                    t2 = (time.monotonic() - t0) * 1000.0
                    handoff = json.loads(line.decode("utf-8"))
                    t2_ms.append(round(t2, 2))
                    fp = footprint_mb(proc.pid)
                    if fp is not None:
                        fp_t2.append(fp)

                    # Exchange session and hit /api/state to measure post-boot footprint.
                    port = handoff["port"]
                    origin = f"http://127.0.0.1:{port}"
                    conn = HTTPConnection("127.0.0.1", port, timeout=15)
                    conn.request("POST", "/api/session",
                                 body=json.dumps({"ticket": handoff["ticket"]}).encode(),
                                 headers={"Content-Type": "application/json", "X-Longe-Client": "ui", "Origin": origin})
                    sess = json.loads(conn.getresponse().read().decode())["session"]
                    conn.request("GET", "/api/state",
                                 headers={"X-Longe-Client": "ui", "Origin": origin, "Authorization": "Bearer " + sess})
                    conn.getresponse().read()
                    conn.close()
                    fp2 = footprint_mb(proc.pid)
                    if fp2 is not None:
                        fp_after_api.append(fp2)
            finally:
                os.close(s2h_w)
                try:
                    proc.wait(timeout=10)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=5)
                if proc.stderr:
                    proc.stderr.close()

    def stats(xs: list[float]) -> dict:
        if not xs:
            return {"min": None, "p50": None, "max": None}
        s = sorted(xs)
        return {"min": s[0], "p50": s[len(s) // 2], "max": s[-1]}

    return {"runs": runs, "t0ToT2Ms": stats(t2_ms), "footprintT2Mb": stats(fp_t2), "footprintAfterStateMb": stats(fp_after_api)}


def publish(out_dir: Path, props: list[str]) -> tuple[int, str]:
    cmd = [
        "dotnet", "publish", str(CSPROJ),
        "-c", "Release", "-r", "osx-arm64", "--self-contained", "true",
        "--nologo", "-o", str(out_dir),
        *props,
    ]
    proc = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True, timeout=600)
    return proc.returncode, proc.stdout + "\n" + proc.stderr


def main():
    work = Path(tempfile.mkdtemp(prefix="longe-p0-publish-"))
    print(f"Audit workspace: {work}", flush=True)
    report: dict = {"configs": {}, "trimAudit": {}, "r2rPipeTests": {}}

    configs = [
        ("jit-server-datas", ["-p:PublishReadyToRun=false", "-p:ServerGarbageCollection=true"], None),
        ("r2r-server-datas", ["-p:PublishReadyToRun=true", "-p:ServerGarbageCollection=true"], None),
        ("r2r-workstation", ["-p:PublishReadyToRun=true", "-p:ServerGarbageCollection=false"], None),
        ("r2r-workstation-conserve9", ["-p:PublishReadyToRun=true", "-p:ServerGarbageCollection=false"],
         {"DOTNET_GCConserveMemory": "9"}),
    ]

    r2r_binary: Path | None = None
    for name, props, runtime_env in configs:
        out_dir = work / name
        if name == "r2r-workstation-conserve9":
            # Reuse r2r-workstation build with DOTNET_GCConserveMemory=9.
            out_dir = work / "r2r-workstation"
        else:
            print(f"Publishing {name} ...", flush=True)
            rc, log = publish(out_dir, props)
            if rc != 0:
                report["configs"][name] = {"ok": False, "error": log[-2000:]}
                print(f"FAILED {name}: rc={rc}", flush=True)
                continue
        binary = out_dir / "Longe.Host"
        if name == "r2r-workstation":
            r2r_binary = binary
        print(f"Measuring {name} ...", flush=True)
        size_mb = round(dir_size_bytes(out_dir) / (1024 * 1024), 2)
        metrics = measure_binary(binary, runs=5, runtime_env=runtime_env)
        report["configs"][name] = {"ok": True, "sizeMb": size_mb, **metrics}
        print(f"  {name}: size={size_mb}MB T2 p50={metrics['t0ToT2Ms']['p50']}ms fp={metrics['footprintT2Mb']['p50']}MB->{metrics['footprintAfterStateMb']['p50']}MB", flush=True)

    # Trim warning inventory (do NOT change repo TreatWarningsAsErrors).
    print("Auditing PublishTrimmed warnings ...", flush=True)
    trim_dir = work / "trimmed"
    rc, trim_log = publish(trim_dir, [
        "-p:PublishTrimmed=true",
        "-p:TrimMode=partial",
        "-p:TreatWarningsAsErrors=false",
        "-p:PublishReadyToRun=false",
    ])
    codes = Counter(re.findall(r"\b(IL\d{4})\b", trim_log))
    assemblies: Counter[str] = Counter()
    sample_lines: list[str] = []
    for line in trim_log.splitlines():
        if re.search(r"warning IL\d{4}", line):
            if len(sample_lines) < 25:
                sample_lines.append(line.strip())
            m = re.search(r"\[(.+?\.csproj)\]", line)
            if m:
                assemblies[Path(m.group(1)).name] += 1
            else:
                m2 = re.match(r"^\s*([A-Za-z0-9_.]+)\s*:", line)
                if m2:
                    assemblies[m2.group(1)] += 1
    report["trimAudit"] = {
        "exitCode": rc,
        "totalWarnings": sum(codes.values()),
        "byCode": dict(codes.most_common(20)),
        "bySource": dict(assemblies.most_common(20)),
        "samples": sample_lines,
    }
    print(f"  trim exit={rc}, total IL warnings={sum(codes.values())}, top={codes.most_common(8)}", flush=True)

    # Re-run production pipe + guard + _ suggest suite against the R2R published binary.
    if r2r_binary and r2r_binary.is_file():
        print(f"Running test_production_pipes.py against R2R binary {r2r_binary} ...", flush=True)
        env = dict(os.environ, LONGE_HOST_BIN=str(r2r_binary))
        test_proc = subprocess.run(
            [sys.executable, "-B", "-m", "unittest", "tests.host.test_production_pipes", "-v"],
            cwd=ROOT, env=env, capture_output=True, text=True, timeout=180
        )
        report["r2rPipeTests"] = {
            "exitCode": test_proc.returncode,
            "summary": (test_proc.stderr or test_proc.stdout)[-2000:],
        }
        print(f"  R2R pipe tests exit={test_proc.returncode}", flush=True)

    out_json = Path("/tmp/p0-publish-audit.json")
    out_json.write_text(json.dumps(report, indent=2, ensure_ascii=False), encoding="utf-8")
    print(f"Saved report to {out_json}", flush=True)
    shutil.rmtree(work, ignore_errors=True)


if __name__ == "__main__":
    main()
