"""PR-0 production profile helpers for P0, the WebKit shell and published AOT builds."""
from __future__ import annotations

import contextlib
import ctypes
import hashlib
import json
from pathlib import Path
import re
import runpy
import shutil
import time
from types import SimpleNamespace

ROOT = Path(__file__).resolve().parents[2]
LIB = ctypes.CDLL(None)
HELPERS = runpy.run_path(str(ROOT / "tests/host/test_production_pipes.py"))
PR0 = SimpleNamespace(**runpy.run_path(str(ROOT / "tools/perf/run-pr0.py")))


def process(pid: int) -> tuple[int, int]:
    # Darwin sys/resource.h, RUSAGE_INFO_V0. Both dispatch uptime and Python's
    # monotonic_ns are mach_absolute_time. Exclude process creation overhead in T0.
    class Usage(ctypes.Structure):
        _fields_ = [("uuid", ctypes.c_ubyte * 16)] + [
            (key, ctypes.c_uint64) for key in (
                "user", "system", "idle", "interrupts", "pageins", "wired",
                "resident", "phys_footprint", "start", "exit")]
    usage = Usage()
    ratio = (ctypes.c_uint32 * 2)()
    if LIB.proc_pid_rusage(pid, 0, ctypes.byref(usage)) or LIB.mach_timebase_info(ctypes.byref(ratio)):
        raise RuntimeError("cannot sample selected process")
    return usage.start * ratio[0] // ratio[1], usage.phys_footprint


def elapsed(start: int, tick: int) -> float:
    return round((tick - start) / 1e6, 3)


@contextlib.contextmanager
def direct(fake: Path, pipe):
    child = pipe(fake)
    try:
        first = child.read_first_line(timeout=120)
        now = time.monotonic_ns()
        start, footprint = process(child.proc.pid)
        if not (1024 <= first.get("port", 0) <= 65535 and first.get("instance") and first.get("version")
                and re.fullmatch("[0-9a-f]{64}", first.get("ticket", ""))):
            raise RuntimeError("no valid production handoff")
        yield child, first, start, elapsed(start, now), footprint
        child.close_parent_pipe()
        if child.proc.wait(timeout=30):
            raise RuntimeError("Host failed to shut down")
    finally:
        child.cleanup()


def open_ui(pr0, first: dict):
    base = f"http://127.0.0.1:{first['port']}"
    headers = {"Origin": base, "X-Longe-Client": "ui"}
    grant = pr0.http_json(base + "/api/session", method="POST", headers=headers, body={"ticket": first["ticket"]})
    headers["Authorization"] = "Bearer " + grant["session"]
    return base, headers



def template_profile(fixture: Path, template: Path, command: list[str]) -> tuple[Path, str, dict]:
    manifest = json.loads((fixture / "fixture-manifest.json").read_text())
    expected = {"desktopSessions": 2048, "desktopTotalEvents": 24576, "m11Memories": 2048, "seed": 42}
    if any(manifest.get(key) != value for key, value in expected.items()):
        raise ValueError("production timing requires the canonical #248 synthetic dataset")
    template.mkdir(mode=0o700)
    profile = HELPERS["profile_path"](template)
    with direct(template, lambda home: HELPERS["PipeSession"](home, command=command)) as data:
        _, first, _, setup_ms, setup_bytes = data
        base, headers = open_ui(PR0, first)
        key, _ = PR0.install_bundled_workbench(base, headers)
        skills, _ = PR0.install_bundled_fixture(base, headers, "ai.longe.skills")
        shiye, apps = PR0.install_bundled_fixture(base, headers, "ai.longe.shiye")
        state = PR0.http_json(f"{base}/api/state", headers=headers)
        active = {item.get("key") for item in state["applications"] if item.get("installation", {}).get("state") == "active"}
        if apps != 3 or len({key, skills, shiye}) != 3 or active != {key, skills, shiye} or any(row.get("prepare") for row in state["bundled"]):
            raise RuntimeError("The shared P0/P1 profile must already have all bundled apps active")
    # No owner keys, development publisher profiles or application installs are copied.
    target = profile / "workbench-sessions-v1"
    origin = fixture / "desktop-profile" / target.name
    files = sorted(origin.rglob("*"))
    if origin.is_symlink() or any(path.is_symlink() for path in files):
        raise ValueError("unexpected symlink in fixture")
    if target.exists() and any(target.glob("*.events")):
        raise ValueError("production benchmark profile already contains sessions")
    shutil.copytree(origin, target, dirs_exist_ok=True)
    digest = hashlib.sha256()
    for path in files:
        if path.is_file():
            digest.update(path.relative_to(origin).as_posix().encode())
            digest.update(path.read_bytes())
    return profile, key, {**expected, "fixtureDigest": digest.hexdigest(), "installed": apps,
                          "setupHandoffMs": setup_ms, "setupHostBytes": setup_bytes}


def measure_list(first: dict, key: str, start: int) -> dict:
    base, headers = open_ui(PR0, first)
    opened = PR0.http_json(f"{base}/api/open/{key}", headers=headers)
    called = time.monotonic_ns()
    response = PR0.http_json(base + "/api/service", method="POST", headers=headers, body={
        "key": key, "generation": opened["generation"], "token": opened["token"],
        "operation": "list", "input": {}})
    returned = time.monotonic_ns()
    rows = response["sessions"]
    if len(rows) != 2048 or len({row["session"] for row in rows}) != 2048:
        raise RuntimeError("production user entry returned an incomplete session list")
    return {"listReturnedMs": elapsed(start, returned), "listDurationMs": elapsed(called, returned),
            "count": len(rows)}
