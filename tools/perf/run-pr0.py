#!/usr/bin/env python3
"""Orchestrate M12 01 PR-0 real large-store baseline on macOS arm64 (zero container, no Xcode).

Measures:
  1. Deterministic synthetic fixture (2,048 desktop .events/.head sessions, 24,576+ events,
     6 signed apps, 12 wiring consents, 2,048 production-schema M11 memories, matching Worker SQLite DB).
  2. Desktop Journal and archive search, production M11 C# lexical BM25, Worker SqliteWorkerStore
     hot paths + EXPLAIN QUERY PLAN snapshots via tools/perf/Longe.PerfHarness.
  3. Empty AppKit first-frame physical floor (docs/desktop-app-plan.md §3.1) via swiftc probe
     (plus optional blank WKWebView post-first-frame creation delta).
  4. Real Longe.Host T0->T2 (first measured process & repeats) + minimal loopback HTTP T2->T3-probe latency and
     /usr/bin/footprint phys_footprint (never substituting RSS, though RSS is recorded alongside
     only to show the macOS compression underestimation gap).

Reuse hook for #240 (P1 native desktop shell):
  --app-bundle / --dmg-path report artifact sizes. --shell-binary records a future comparison
  target only. This stage never executes the shell or claims a full WebKit T3 measurement.
"""
from __future__ import annotations

import argparse
import json
import math
import os
from pathlib import Path
import platform
import re
import select
import shutil
import subprocess
import sys
import tempfile
import time
import urllib.request
import uuid

ROOT = Path(__file__).resolve().parents[2]
FOOTPRINT_RE = re.compile(r"^\s*(phys_footprint(?:_peak)?):\s*([0-9]+(?:\.[0-9]+)?)\s*(B|KB|MB|GB)\s*$", re.M)
UNIT_BYTES = {"B": 1, "KB": 1024, "MB": 1024**2, "GB": 1024**3}


def ensure_safe_workdir(path: Path, repo_root: Path = ROOT) -> Path:
    resolved = path.resolve()
    repo = repo_root.resolve()
    artifacts = repo / "artifacts"
    in_repo = resolved == repo or repo in resolved.parents
    in_artifacts = resolved == artifacts or artifacts in resolved.parents
    if in_repo and not in_artifacts:
        raise ValueError(f"Refusing to place raw PR-0 artifacts inside tracked repo path: {resolved}")
    return resolved


def new_run_directory(parent: Path | None) -> Path:
    """Only this run's private child may be cleaned up, even after a failed build."""
    if parent is not None:
        parent = ensure_safe_workdir(parent)
        parent.mkdir(parents=True, exist_ok=True)
    return Path(tempfile.mkdtemp(prefix="longe-pr0-", dir=parent)).resolve()


def parse_footprint_bytes(text: str) -> dict[str, object]:
    """Parse /usr/bin/footprint text output into phys_footprint bytes (never RSS)."""
    found: dict[str, int] = {}
    raw: dict[str, str] = {}
    for key, num, unit in FOOTPRINT_RE.findall(text):
        found[key] = int(round(float(num) * UNIT_BYTES[unit]))
        raw[key] = f"{num} {unit}"
    if "phys_footprint" not in found:
        raise ValueError("Could not find phys_footprint in /usr/bin/footprint output")
    return {
        "physFootprintBytes": found["phys_footprint"],
        "physFootprintRaw": raw["phys_footprint"],
        "physFootprintPeakBytes": found.get("phys_footprint_peak"),
        "physFootprintPeakRaw": raw.get("phys_footprint_peak"),
    }


def summarize_samples(values: list[float]) -> dict[str, float]:
    ordered = sorted(values)
    if not ordered:
        raise ValueError("Cannot summarize empty sample list")

    def pct(p: float) -> float:
        idx = max(0, min(len(ordered) - 1, math.ceil(p * len(ordered)) - 1))
        return round(ordered[idx], 3)

    return {
        "count": len(ordered),
        "min": round(ordered[0], 3),
        "p50": pct(0.50),
        "p95": pct(0.95),
        "max": round(ordered[-1], 3),
        "mean": round(sum(ordered) / len(ordered), 3),
    }


def run(cmd: list[str], *, cwd: Path = ROOT, env: dict[str, str] | None = None, timeout: int = 600) -> subprocess.CompletedProcess[str]:
    print("+", " ".join(cmd), flush=True)
    res = subprocess.run(cmd, cwd=cwd, env=env, text=True, capture_output=True, timeout=timeout, check=False)
    if res.returncode != 0:
        if res.stdout:
            print(res.stdout[-2000:], file=sys.stderr, flush=True)
        if res.stderr:
            print(res.stderr[-2000:], file=sys.stderr, flush=True)
        raise subprocess.CalledProcessError(res.returncode, cmd, res.stdout, res.stderr)
    return res


def sample_process_memory(pid: int) -> dict[str, object]:
    fp = subprocess.run(["/usr/bin/footprint", "-p", str(pid)], text=True, capture_output=True, timeout=30, check=True)
    parsed = parse_footprint_bytes(fp.stdout)
    ps = subprocess.run(["/bin/ps", "-o", "rss=", "-p", str(pid)], text=True, capture_output=True, timeout=10, check=False)
    rss_kb = int(ps.stdout.strip()) if ps.returncode == 0 and ps.stdout.strip().isdigit() else None
    parsed["psRssBytesForComparisonOnly"] = rss_kb * 1024 if rss_kb is not None else None
    return parsed


def hardware_info() -> dict[str, object]:
    def out(cmd: list[str]) -> str:
        res = subprocess.run(cmd, text=True, capture_output=True, check=False)
        return res.stdout.strip()

    return {
        "os": platform.system(),
        "osVersion": out(["sw_vers", "-productVersion"]) or platform.mac_ver()[0],
        "osBuild": out(["sw_vers", "-buildVersion"]),
        "arch": platform.machine(),
        "model": out(["sysctl", "-n", "hw.model"]),
        "cpu": out(["sysctl", "-n", "machdep.cpu.brand_string"]),
        "memoryBytes": int(out(["sysctl", "-n", "hw.memsize"]) or "0"),
        "swiftVersion": out(["swift", "--version"]).splitlines()[0] if shutil.which("swift") else "missing",
        "dotnetVersion": out(["dotnet", "--version"]),
        "gitSha": out(["git", "rev-parse", "HEAD"]),
        "gitDirty": bool(out(["git", "status", "--porcelain"])),
    }


def measure_empty_appkit(work_dir: Path, runs: int) -> dict[str, object]:
    swift_src = ROOT / "tools/perf/empty_appkit_probe.swift"
    probe_bin = work_dir / "empty_appkit_probe"
    run(["/usr/bin/swiftc", "-O", str(swift_src), "-o", str(probe_bin)])

    main_ms: list[float] = []
    ready_ms: list[float] = []
    t1_ms: list[float] = []
    wk_ms: list[float] = []
    for _ in range(runs):
        res = subprocess.run([str(probe_bin)], text=True, capture_output=True, timeout=30, check=True)
        row = json.loads(res.stdout.strip().splitlines()[-1])
        main_ms.append(float(row["mainMs"]))
        ready_ms.append(float(row["appReadyMs"]))
        t1_ms.append(float(row["t1FirstDrawMs"]))

    # Measure optional blank WKWebView post-first-frame delta and sample empty AppKit phys_footprint.
    for _ in range(min(runs, 6)):
        res = subprocess.run([str(probe_bin), "--probe-webview"], text=True, capture_output=True, timeout=30, check=True)
        row = json.loads(res.stdout.strip().splitlines()[-1])
        if "wkWebViewCreateMs" in row:
            wk_ms.append(float(row["wkWebViewCreateMs"]))

    held = subprocess.Popen([str(probe_bin), "--hold-ms", "2000"], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
    mem = None
    try:
        if not held.stdout or not select.select([held.stdout], [], [], 30)[0]:
            raise TimeoutError("AppKit did not report its first frame")
        line = held.stdout.readline()
        if not line:
            raise RuntimeError("Empty AppKit hold probe exited before reporting")
        time.sleep(0.5)
        mem = sample_process_memory(held.pid)
        held.wait(timeout=10)
    finally:
        if held.poll() is None:
            held.kill()
            held.wait(timeout=5)

    return {
        "activationPolicy": "prohibited (offscreen -10000,-10000)",
        "mainMs": summarize_samples(main_ms),
        "appReadyMs": summarize_samples(ready_ms),
        "t1FirstDrawMs": summarize_samples(t1_ms),
        "t1FirstDrawSamplesMs": [round(value, 3) for value in t1_ms],
        "blankWkWebViewCreateSamplesMs": [round(value, 3) for value in wk_ms],
        "blankWkWebViewCreateAfterFirstFrameMs": summarize_samples(wk_ms) if wk_ms else None,
        "emptyWindowMemory": mem,
    }


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


# The synthetic Host owner key and tickets stay on the original loopback connection,
# regardless of proxy environment variables or a response containing a redirect.
def open_loopback(request: urllib.request.Request, timeout: int):
    if request.type != "http" or not re.fullmatch(r"127\.0\.0\.1:[1-9][0-9]{0,4}", request.host):
        raise ValueError("The probe only accepts the local Host endpoint")
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect)
    return opener.open(request, timeout=timeout)


def http_json(url: str, *, method: str = "GET", headers: dict[str, str] | None = None, body: dict | None = None) -> dict:
    data = json.dumps(body).encode("utf-8") if body is not None else None
    req_headers = dict(headers or {})
    if data is not None:
        req_headers.setdefault("Content-Type", "application/json")
    req = urllib.request.Request(url, data=data, headers=req_headers, method=method)
    with open_loopback(req, timeout=60) as resp:
        return json.loads(resp.read().decode("utf-8"))


def wait_for_host_ready(proc: subprocess.Popen[str], endpoint_file: Path, timeout_s: float = 30.0) -> tuple[str, int]:
    deadline = time.perf_counter() + timeout_s
    endpoint = None
    while time.perf_counter() < deadline:
        if proc.poll() is not None:
            stderr = proc.stderr.read() if proc.stderr else ""
            raise RuntimeError(f"Longe.Host exited early ({proc.returncode}): {stderr[:400]}")
        if endpoint_file.is_file():
            try:
                endpoint = json.loads(endpoint_file.read_text(encoding="utf-8"))
                break
            except (OSError, json.JSONDecodeError):
                pass
        time.sleep(0.01)
    if endpoint is None:
        raise TimeoutError("Timed out waiting for endpoint.json")
    port = int(endpoint["port"])
    base_url = f"http://127.0.0.1:{port}"
    health = http_json(f"{base_url}/health/ready")
    if not health.get("ok"):
        raise RuntimeError("Host /health/ready returned not ok")
    return base_url, port


def open_ui_headers(base_url: str, owner_key: str) -> dict[str, str]:
    ticket = http_json(
        f"{base_url}/api/ticket",
        method="POST",
        headers={"Authorization": f"Bearer {owner_key}", "X-Longe-Client": "lg"},
        body={},
    )["ticket"]
    session_token = http_json(
        f"{base_url}/api/session",
        method="POST",
        headers={"Origin": base_url, "X-Longe-Client": "ui"},
        body={"ticket": ticket},
    )["session"]
    return {
        "Origin": base_url,
        "X-Longe-Client": "ui",
        "Authorization": f"Bearer {session_token}",
    }


def install_bundled_workbench(base_url: str, ui_headers: dict) -> tuple[str, int]:
    return install_bundled_fixture(base_url, ui_headers, "ai.longe.workbench")


def install_bundled_fixture(base_url: str, ui_headers: dict, package_id: str) -> tuple[str, int]:
    # Synthetic preparation only. Do not charge a new auto-install to the shell
    # side or claim that this fixture setup has exercised the page trial.
    if package_id not in ("ai.longe.workbench", "ai.longe.skills", "ai.longe.shiye", "ai.longe.calendar", "ai.longe.whiteboard", "ai.longe.ledger", "ai.longe.github"):
        raise ValueError("Unexpected fixture package")
    catalogue = http_json(f"{base_url}/api/catalogue", headers=ui_headers)
    if not catalogue:
        raise RuntimeError("Bundled catalogue is empty")
    entries = [entry for entry in catalogue
               if json.loads(entry["bundle"]["manifest"])["packageId"] == package_id]
    if len(entries) != 1:
        raise RuntimeError(f"Expected one signed package for {package_id}")
    entry = entries[0]
    package_key = str(entry["key"])
    state = http_json(f"{base_url}/api/state", headers=ui_headers)
    existing = [a for a in state.get("applications", []) if a.get("key") == package_key]
    if not existing or existing[0].get("installation", {}).get("state") != "active":
        preview = http_json(f"{base_url}/api/preview", method="POST", headers=ui_headers, body=entry["bundle"])
        decision = {
            "key": preview["key"],
            "change": {
                "requestId": uuid.uuid4().hex,
                "action": preview["action"],
                "revision": preview["revision"],
                "generation": preview["generation"],
                "digest": preview["digest"],
            },
            "package": entry["bundle"],
            "seal": preview["seal"],
        }
        trial = http_json(f"{base_url}/api/trial", method="POST", headers=ui_headers, body=decision)
        decision["trial"] = {"stamp": trial["stamp"], "ready": True}
        receipt = http_json(f"{base_url}/api/actions", method="POST", headers=ui_headers, body=decision)
        if receipt.get("phase") != "applied":
            code = str(receipt.get("code") or "")
            if not re.fullmatch("[A-Z_]{1,48}", code):
                code = "INVALID_RECEIPT"
            raise RuntimeError(f"Failed to install signed fixture {package_id}: {code}")
        state = http_json(f"{base_url}/api/state", headers=ui_headers)
    app_count = len(state.get("applications", []))
    return package_key, app_count


def ensure_workbench_installed(host_dll: Path, profile_dir: Path, owner_key: str, env: dict[str, str]) -> tuple[str, int]:
    """Install the bundled workbench once before timed Host T0->T2 runs so /api/service list exercises all sessions."""
    endpoint_file = profile_dir / "endpoint.json"
    if endpoint_file.exists():
        endpoint_file.unlink()
    proc = subprocess.Popen(
        ["dotnet", str(host_dll)], cwd=ROOT, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE, text=True
    )
    try:
        base_url, _ = wait_for_host_ready(proc, endpoint_file)
        ui_headers = open_ui_headers(base_url, owner_key)
        wb_key, app_count = install_bundled_workbench(base_url, ui_headers)
        try:
            http_json(f"{base_url}/api/shutdown", method="POST", headers={"Authorization": f"Bearer {owner_key}", "X-Longe-Client": "lg"}, body={})
        except Exception:
            pass
        proc.wait(timeout=15)
        return wb_key, app_count
    finally:
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=5)


def measure_host_t0_t2(profile_dir: Path, host_config: str, runs: int, expected_sessions: int) -> dict[str, object]:
    host_dll = ROOT / f"host/Longe.Host/bin/{host_config}/net10.0/Longe.Host.dll"
    if not host_dll.is_file():
        raise FileNotFoundError(f"Missing built Longe.Host.dll: {host_dll}")
    owner_key = (profile_dir / "owner.key").read_text(encoding="ascii").strip()
    endpoint_file = profile_dir / "endpoint.json"
    env = dict(
        {k: v for k, v in os.environ.items() if not k.startswith("LONGE_")},
        DOTNET_ENVIRONMENT="Development",
        ASPNETCORE_ENVIRONMENT="Development",
        LONGE_DEV_HOME=str(profile_dir),
        LONGE_DEV_PORT="0",
    )

    wb_key, installed_apps = ensure_workbench_installed(host_dll, profile_dir, owner_key, env)

    t0_to_t2_ms: list[float] = []
    t2_to_list_ms: list[float] = []
    mem_ready_bytes: list[int] = []
    mem_after_list_bytes: list[int] = []
    rss_after_list_bytes: list[int] = []
    samples: list[dict[str, object]] = []

    for i in range(runs):
        if endpoint_file.exists():
            endpoint_file.unlink()
        t0 = time.perf_counter()
        proc = subprocess.Popen(
            ["dotnet", str(host_dll)],
            cwd=ROOT,
            env=env,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.PIPE,
            text=True,
        )
        try:
            base_url, _ = wait_for_host_ready(proc, endpoint_file)
            t2 = time.perf_counter()
            mem_ready = sample_process_memory(proc.pid)
            # External footprint collection can take hundreds of ms. Exclude it from the UI probe.
            probe_start = time.perf_counter()

            # Minimal loopback probe: ticket -> session -> GET /apps -> open workbench -> POST /api/service list.
            ui_headers = open_ui_headers(base_url, owner_key)
            apps_req = urllib.request.Request(f"{base_url}/apps", headers=ui_headers)
            with open_loopback(apps_req, timeout=30) as resp:
                apps_bytes = len(resp.read())
            opened = http_json(f"{base_url}/api/open/{wb_key}", headers=ui_headers)
            list_start = time.perf_counter()
            list_res = http_json(
                f"{base_url}/api/service",
                method="POST",
                headers=ui_headers,
                body={
                    "key": wb_key,
                    "generation": opened["generation"],
                    "token": opened["token"],
                    "operation": "list",
                    "input": {},
                },
            )
            t3_probe = time.perf_counter()
            mem_after = sample_process_memory(proc.pid)

            t0_t2 = round((t2 - t0) * 1000.0, 3)
            t2_t3 = round((t3_probe - probe_start) * 1000.0, 3)
            t0_to_t2_ms.append(t0_t2)
            t2_to_list_ms.append(t2_t3)
            mem_ready_bytes.append(int(mem_ready["physFootprintBytes"]))
            mem_after_list_bytes.append(int(mem_after["physFootprintBytes"]))
            if isinstance(mem_after.get("psRssBytesForComparisonOnly"), int):
                rss_after_list_bytes.append(int(mem_after["psRssBytesForComparisonOnly"]))
            session_count = len((list_res or {}).get("sessions", []))
            if session_count != expected_sessions:
                raise RuntimeError(f"Expected {expected_sessions} sessions from live Host, got {session_count}")
            samples.append({
                "run": i + 1,
                "kind": "first-measured-process" if i == 0 else "warm-repeat",
                "t0ToT2Ms": t0_t2,
                "t2ToHttpProbeListMs": t2_t3,
                "listOnlyMs": round((t3_probe - list_start) * 1000.0, 3),
                "appsHtmlBytes": apps_bytes,
                "installedApps": installed_apps,
                "listedSessions": session_count,
                "memoryAtReady": mem_ready,
                "memoryAfterList": mem_after,
            })

            try:
                http_json(f"{base_url}/api/shutdown", method="POST", headers={"Authorization": f"Bearer {owner_key}", "X-Longe-Client": "lg"}, body={})
            except Exception:
                pass
            proc.wait(timeout=15)
        finally:
            if proc.poll() is None:
                proc.terminate()
                try:
                    proc.wait(timeout=5)
                except subprocess.TimeoutExpired:
                    proc.kill()
                    proc.wait(timeout=5)

    return {
        "hostConfig": host_config,
        "hostDll": str(host_dll.relative_to(ROOT)),
        "installedApps": installed_apps,
        "expectedSessions": expected_sessions,
        "t0ToT2Ms": summarize_samples(t0_to_t2_ms),
        "t2ToHttpProbeListMs": summarize_samples(t2_to_list_ms),
        "listOnlyMs": summarize_samples([float(x["listOnlyMs"]) for x in samples]),
        "physFootprintAtReadyBytes": summarize_samples([float(x) for x in mem_ready_bytes]),
        "physFootprintAfterListBytes": summarize_samples([float(x) for x in mem_after_list_bytes]),
        "psRssAfterListBytesComparisonOnly": summarize_samples([float(x) for x in rss_after_list_bytes]) if rss_after_list_bytes else None,
        "samples": samples,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="Run M12 01 PR-0 baseline on macOS arm64.")
    parser.add_argument("--work-dir", type=Path, help="External temp dir for raw fixtures/results (auto-created & cleaned by default).")
    parser.add_argument("--out-json", type=Path, help="Path for aggregated JSON output (outside tracked repo unless artifacts/).")
    parser.add_argument("--keep-fixture", action="store_true", help="Keep synthetic fixture directory after completion.")
    parser.add_argument("--sessions", type=int, default=2048)
    parser.add_argument("--events-per-session", type=int, default=12)
    parser.add_argument("--memories", type=int, default=2048)
    parser.add_argument("--apps", type=int, default=6)
    parser.add_argument("--wirings", type=int, default=12)
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--iterations", type=int, default=15)
    parser.add_argument("--warmup", type=int, default=3)
    parser.add_argument("--appkit-runs", type=int, default=12)
    parser.add_argument("--host-runs", type=int, default=4)
    parser.add_argument("--host-config", choices=["Debug", "Release"], default="Debug")
    # Reuse hooks for #240 (P1 native desktop shell).
    parser.add_argument("--shell-binary", type=Path, help="Reserved for #240: path to Longe.app/Contents/MacOS/Longe.")
    parser.add_argument("--app-bundle", type=Path, help="Reserved for #240: path to Longe.app for size accounting.")
    parser.add_argument("--dmg-path", type=Path, help="Reserved for #240: path to Longe.dmg for size accounting.")
    args = parser.parse_args(argv)

    if sys.platform != "darwin" or platform.machine() != "arm64":
        raise SystemExit("tools/perf/run-pr0.py requires macOS arm64 (uses swiftc AppKit probe and /usr/bin/footprint).")

    if min(args.iterations, args.host_runs, args.appkit_runs, args.sessions, args.memories) < 1 or args.warmup < 0:
        parser.error("sample counts must be positive and warmup must be nonnegative")
    if args.events_per_session < 7 or args.apps < 2 or args.wirings < 0:
        parser.error("need at least 7 events per session, 2 apps and a nonnegative wiring count")
    if args.out_json and (args.out_json.exists() or args.out_json.is_symlink()):
        parser.error("--out-json must be a new file")
    output = ensure_safe_workdir(args.out_json) if args.out_json else None
    work_dir = new_run_directory(args.work_dir)
    out_json = output or work_dir / "pr0-results.json"
    raw_dir = work_dir / "raw"
    raw_dir.mkdir(mode=0o700)
    print(f"PR-0 private run directory: {work_dir}", flush=True)

    try:
        hw = hardware_info()
        print("PR-0 hardware:", json.dumps(hw, ensure_ascii=False), flush=True)

        # Build Host (matching requested config) and Longe.PerfHarness.
        run(["dotnet", "build", "host/Longe.Host/Longe.Host.csproj", "--nologo", "-c", args.host_config, "-m:1"])
        run(["dotnet", "build", "tools/perf/Longe.PerfHarness/Longe.PerfHarness.csproj", "--nologo", "-c", "Release", "-m:1"])

        harness_dll = ROOT / "tools/perf/Longe.PerfHarness/bin/Release/net10.0/Longe.PerfHarness.dll"
        fixture_dir = raw_dir / "fixture"
        run([
            "dotnet", str(harness_dll), "generate",
            "--out", str(fixture_dir),
            "--sessions", str(args.sessions),
            "--events-per-session", str(args.events_per_session),
            "--memories", str(args.memories),
            "--apps", str(args.apps),
            "--wirings", str(args.wirings),
            "--seed", str(args.seed),
            "--repo-root", str(ROOT),
        ])

        bench_json = raw_dir / "harness-bench.json"
        run([
            "dotnet", str(harness_dll), "bench",
            "--fixture", str(fixture_dir),
            "--out", str(bench_json),
            "--iterations", str(args.iterations),
            "--warmup", str(args.warmup),
        ])
        bench = json.loads(bench_json.read_text(encoding="utf-8"))

        appkit = measure_empty_appkit(raw_dir, args.appkit_runs)
        host_probe = measure_host_t0_t2(
            fixture_dir / "desktop-profile",
            args.host_config,
            args.host_runs,
            args.sessions,
        )

        # Placeholder hook reserved for #240 (P1 native shell + WebKit three-process footprint).
        native_shell: dict[str, object] = {
            "status": "not measured (PR-0 only, see #240)",
            "shellBinary": str(args.shell_binary) if args.shell_binary else None,
            "appBundleBytes": None,
            "dmgBytes": None,
        }
        if args.app_bundle and args.app_bundle.exists():
            native_shell["appBundleBytes"] = sum(
                p.stat().st_size for p in args.app_bundle.rglob("*") if p.is_file()
            )
        if args.dmg_path and args.dmg_path.is_file():
            native_shell["dmgBytes"] = args.dmg_path.stat().st_size

        result = {
            "schema": "longe-pr0-report-v2",
            "hardware": hw,
            "fixture": bench["fixture"],
            "harness": {
                "runtimeVersion": bench["runtimeVersion"],
                "optimizeBuild": bench["optimizeBuild"],
                "isServerGc": bench["isServerGc"],
                "desktopJournal": bench["desktopJournal"],
                "m11Memory": bench["m11Memory"],
                "workerSqlite": bench["workerSqlite"],
                "explainQueryPlans": bench["explainQueryPlans"],
            },
            "emptyAppKitFloor": appkit,
            "hostT0ToT2": host_probe,
            "nativeShellHook": native_shell,
        }

        out_json.parent.mkdir(parents=True, exist_ok=True)
        with out_json.open("x", encoding="utf-8") as report:
            json.dump(result, report, indent=2, ensure_ascii=False)
            report.write("\n")
        print(f"PR-0 complete: {out_json}", flush=True)
        return 0
    finally:
        if not args.keep_fixture:
            # Preserve the aggregate when no --out-json was given. No other file survives.
            shutil.rmtree(raw_dir if output is None and out_json.is_file() else work_dir)


if __name__ == "__main__":
    raise SystemExit(main())
