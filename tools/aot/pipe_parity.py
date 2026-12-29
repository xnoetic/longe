"""Exercise the installed production protocol with both runtimes in disposable homes."""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timedelta
import ctypes
import os
from pathlib import Path
import re
import runpy
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[2]
HELPERS = runpy.run_path(str(ROOT / "tests/host/test_production_pipes.py"))
PipeSession = HELPERS["PipeSession"]
http_json = HELPERS["http_json"]


def require(condition: bool, check: str) -> None:
    if not condition:
        raise RuntimeError("Contract not met: " + check)


def measure(pid: int, started: int, observed: int) -> tuple[float, int | None]:
    # RUSAGE_INFO_V0. Read this child alone. On Darwin T0 is process birth,
    # elsewhere it is the caller's monotonic timestamp immediately before spawn.
    if sys.platform != "darwin":
        return round((observed - started) / 1e6, 3), None

    class Usage(ctypes.Structure):
        _fields_ = [("uuid", ctypes.c_ubyte * 16)] + [
            (field, ctypes.c_uint64) for field in (
                "user", "system", "idle", "interrupts", "pageins", "wired",
                "resident", "footprint", "start", "exit")]

    libc = ctypes.CDLL(None)
    usage = Usage()
    ratio = (ctypes.c_uint32 * 2)()
    require(libc.proc_pid_rusage(pid, 0, ctypes.byref(usage)) == 0 and
            libc.mach_timebase_info(ctypes.byref(ratio)) == 0, "Host resource sample")
    birth = usage.start * ratio[0] // ratio[1]
    require(0 < birth < observed and usage.footprint > 0, "Host birth and footprint")
    return round((observed - birth) / 1e6, 3), usage.footprint


def is_key(value: object) -> bool:
    return isinstance(value, str) and re.fullmatch("[0-9a-f]{64}", value) is not None


def session_contract(grant: dict, before: float, after: float) -> dict:
    """Compare relative expiry only after validating each clock against its own exchange."""
    require(isinstance(grant, dict) and set(grant) == {"session", "expiresAt", "expiresInSeconds"}
            and is_key(grant["session"]), "session grant shape")
    lifetime = grant["expiresInSeconds"]
    stamp = grant["expiresAt"]
    require(type(lifetime) is int and lifetime == 8 * 3600 and isinstance(stamp, str)
            and bool(re.fullmatch(r"\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?(?:Z|\+00:00)", stamp)),
            "session lifetime and UTC expiry")
    try:
        expiry = datetime.fromisoformat(stamp.replace("Z", "+00:00"))
    except ValueError:
        raise RuntimeError("Invalid session expiry") from None
    require(expiry.utcoffset() == timedelta(0) and before - 1 <= expiry.timestamp() - lifetime <= after + 1,
            "expiry matches this exchange")
    return {"session": "<KEY>", "expiresAt": "<EXCHANGE_PLUS_TTL>", "expiresInSeconds": lifetime}


def request(pipe, name: str, verb: str, body=None, error=None) -> dict:
    frame = pipe.request(name, verb, body)
    require(frame["kind"] == "response" and frame["id"] == name, verb + " response correlation")
    if error:
        require(frame["ok"] is False and frame["error"] == error, verb + " refusal")
        return {"error": error}
    require(frame["ok"] is True and isinstance(frame["result"], dict), verb + " success")
    return frame["result"]


def production(cmd: list[str], *, exercise: bool) -> tuple[float, int | None, dict]:
    with tempfile.TemporaryDirectory(prefix="longe-parity-pipe-") as folder:
        fake_home = Path(folder)
        before = time.monotonic_ns()
        pipe = PipeSession(fake_home, command=cmd)
        try:
            first = pipe.read_first_line(45)
            milliseconds, footprint = measure(pipe.proc.pid, before, time.monotonic_ns())
            port = first["port"]
            require(set(first) == {"port", "version", "instance", "ticket"} and
                    type(port) is int and 0 < port < 65536 and is_key(first["ticket"]) and
                    bool(first["instance"]) and bool(first["version"]), "handoff")
            observed = {}
            if exercise:
                observed = interactive(pipe, first)
            require(request(pipe, "end", "host.shutdown") == {"ok": True}, "shutdown acknowledgement")
            require(pipe.proc.wait(timeout=15) == 0, "shutdown exit")
            return milliseconds, footprint, observed
        finally:
            pipe.cleanup()


def interactive(pipe, first: dict) -> dict:
    port = first["port"]
    headers = {"Origin": f"http://127.0.0.1:{port}", "X-Longe-Client": "ui"}
    auth = {"ticket": first["ticket"]}
    before = time.time()
    status, grant = http_json(port, "POST", "/api/session", auth, headers)
    session = session_contract(grant, before, time.time())
    require(status == 200 and is_key(grant["session"]), "one-time handoff")
    require(http_json(port, "POST", "/api/session", auth, headers)[0] == 401, "ticket replay")
    headers["Authorization"] = "Bearer " + grant["session"]
    status, who = http_json(port, "GET", "/api/whoami", headers=headers)
    require(status == 200 and who["environment"] == "production" and who["client"] == "ui",
            "production session")
    request(pipe, "deny", "app.install", error="DENIED")
    with ThreadPoolExecutor(max_workers=1) as pool:
        # Hold one real picker request while the opposite direction remains usable.
        pending = pool.submit(http_json, port, "POST", "/api/preferences/instructions-folder", {}, headers)
        picker = pipe.wait_request()
        require(picker["method"] == "picker.open" and bool(picker["id"]), "outbound picker")
        try:
            issued = request(pipe, "renew", "ticket.issue")
            require(is_key(issued["ticket"]) and issued["ticket"] != first["ticket"], "ticket renewal")
            tasks = request(pipe, "tasks", "tasks.status")
            require(tasks["canQuitImmediately"] is True and
                    all(tasks[key] == [] for key in ("activeTasks", "pendingOps", "activeTerminals")),
                    "idle inventory")
            stopped = request(pipe, "stop", "tasks.stop", {"reason": "SHUTDOWN"})
            require(stopped == {"requested": 0, "remaining": 0}, "empty stop")
            malformed = request(pipe, "badId", "view.close", {"viewId": "missing-view"}, "BAD_INPUT")
            closed = request(pipe, "close", "view.close", {"viewId": "f" * 32}, "NO_VIEW")
        finally:
            pipe.send_frame({"id": picker["id"], "kind": "response", "ok": True, "result": {"folder": ""}})
        status, answer = pending.result(timeout=15)
        require(status == 200 and answer["folder"] == "", "picker cancellation")
    pipe.send_raw(b'{"id":"big","kind":"request","method":"tasks.status","pad":"' +
                  b"x" * 70000 + b'"}\n')
    event = pipe.wait_event()
    require(event["event"] == "protocol.error" and event["payload"]["code"] == "FRAME_TOO_LARGE",
            "oversized frame rejection")
    require(request(pipe, "again", "tasks.status") == tasks, "recovery after oversized frame")
    # Never copy live ports, instance identifiers, sessions or tickets into the evidence.
    return {"version": first["version"], "grant": session, "taskStatus": tasks, "tasksStop": stopped,
            "viewClose": closed, "invalidView": malformed, "picker": answer, "protocolError": event["payload"]["code"]}


def failure_paths(cmd: list[str]) -> dict:
    with tempfile.TemporaryDirectory(prefix="longe-parity-negative-") as folder:
        fake = Path(folder)
        profile = HELPERS["profile_path"](fake)
        profile.mkdir(mode=0o700, parents=True)
        marker = profile / ".longe-profile-v1"
        original = b'{"formatVersion":99,"kind":"production"}\n'
        marker.write_bytes(original)
        os.chmod(marker, 0o600)
        newer = PipeSession(fake, command=cmd)
        try:
            response = newer.read_first_line(45)
            require(response["event"] == "startup.error" and response["payload"]["error"] == "PROFILE_TOO_NEW"
                    and response["payload"]["readOnly"] is True and newer.proc.wait(timeout=10) != 0
                    and marker.read_bytes() == original, "preserve newer profile")
        finally:
            newer.cleanup()
        orphan = PipeSession(fake / "eof", command=cmd)
        try:
            require(is_key(orphan.read_first_line(45)["ticket"]), "EOF handoff")
            orphan.close_parent_pipe()
            require(orphan.proc.wait(timeout=15) == 0, "parent EOF")
        finally:
            orphan.cleanup()
        return {"startupError": response["payload"]["error"], "eof": "exited"}
