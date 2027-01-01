"""Integration tests for M12 P0 formal production profile, dual anonymous pipes, FD_CLOEXEC,
production guards, parallel coexistence with dev profile, and `_ suggest` survival.

Re-runnable against either Debug output or an R2R self-contained published binary via
LONGE_HOST_BIN=<path/to/Longe.Host>.
"""
from __future__ import annotations

from http.client import HTTPConnection
import base64
import json
import os
from pathlib import Path
import queue
import shlex
import stat
import subprocess
import sys
import tempfile
import threading
import time
import unittest


ROOT = Path(__file__).resolve().parents[2]


def default_host_cmd() -> list[str]:
    override = os.environ.get("LONGE_HOST_BIN")
    if override:
        return [override]
    return ["dotnet", str(ROOT / "host/Longe.Host/bin/Debug/net10.0/Longe.Host.dll")]


def clean_env(fake_home: Path, *, inject_dirty: bool = False) -> dict[str, str]:
    env = {
        "HOME": str(fake_home),
        "PATH": os.environ.get("PATH", "/usr/bin:/bin"),
        "TMPDIR": str(fake_home / "tmp"),
        "LANG": os.environ.get("LANG", "C.UTF-8"),
    }
    if inject_dirty:
        env["LONGE_DEV_HOME"] = str(fake_home / "dev-should-be-ignored")
        env["LONGE_DEV_PORT"] = "17399"
        env["LONGE_REVISION"] = "private-environment-canary"
        env["DOTNET_ENVIRONMENT"] = "Development"
        env["ASPNETCORE_ENVIRONMENT"] = "Development"
    return env


def profile_path(fake_home: Path) -> Path:
    if sys.platform == "darwin":
        return fake_home / "Library" / "Application Support" / "Longe"
    return fake_home / ".local" / "share" / "longe"


def pipe_identity(fd):
    item = os.fstat(fd)
    if not stat.S_ISFIFO(item.st_mode):
        raise ValueError("Expected an anonymous pipe")
    return item.st_dev, item.st_ino


# The helper never reads or writes any inherited descriptor. Only its own
# temporary report is opened. A separate positive control covers both directions.
FD_PROBE = """
import errno, json, os, stat, sys
from pathlib import Path
pipes = {}
examined = []
for name in os.listdir('/dev/fd'):
    fd = int(name)
    try:
        item = os.fstat(fd)
    except OSError as exc:
        if exc.errno == errno.EBADF:  # the directory descriptor closed after listdir
            continue
        raise
    examined.append(fd)
    if stat.S_ISFIFO(item.st_mode):
        pipes[name] = [item.st_dev, item.st_ino]
if not {0,1,2}.issubset(examined):
    raise RuntimeError('Incomplete descriptor snapshot')
output = Path(sys.argv[1])
temp = output.with_suffix('.writing')
with temp.open('x') as stream:
    json.dump({'pipes':pipes,'count':len(examined)},stream)
temp.replace(output)
"""


class PipeSession:
    """Spawns longe-host --production --shell-pipe with two inherited anonymous pipes only."""

    def __init__(self, fake_home: Path, *, entry: str = "home", extra_args: list[str] | None = None,
                 inject_dirty: bool = False, command: list[str] | None = None,
                 conserve: bool = False):
        self.h2s_r, self.h2s_w = os.pipe()
        self.s2h_r, self.s2h_w = os.pipe()
        # Compare the ends actually transferred, not their peers. Only Popen's
        # child may make them inheritable, never an unrelated concurrent launch.
        self.control_pipes = {pipe_identity(fd) for fd in (self.h2s_w, self.s2h_r)}

        cmd = (command or default_host_cmd()) + [
            "--production", "--shell-pipe",
            "--pipe-out", str(self.h2s_w),
            "--pipe-in", str(self.s2h_r),
            "--entry", entry,
            *(extra_args or []),
        ]
        (fake_home / "tmp").mkdir(parents=True, exist_ok=True)
        env = clean_env(fake_home, inject_dirty=inject_dirty)
        if conserve:
            env["DOTNET_GCConserveMemory"] = "9"
        self.proc = subprocess.Popen(
            cmd, env=env,
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.PIPE,
            pass_fds=(self.h2s_w, self.s2h_r),
            close_fds=True,
        )
        # Close child ends in parent.
        os.close(self.h2s_w)
        os.close(self.s2h_r)
        self.h2s_w = -1
        self.s2h_r = -1
        self._reader_file = os.fdopen(self.h2s_r, "rb", buffering=0)
        self._write_lock = threading.Lock()
        self.lines: queue.Queue[dict | None] = queue.Queue()
        self._responses: dict[str, queue.Queue[dict]] = {}
        self._requests: queue.Queue[dict] = queue.Queue()
        self._events: queue.Queue[dict] = queue.Queue()
        self._resp_lock = threading.Lock()
        self._reader = threading.Thread(target=self._read_loop, daemon=True)
        self._started_frames = False

    def read_first_line(self, timeout: float = 20.0) -> dict:
        raw = self._read_one_line(timeout)
        if raw is None:
            stderr = self.proc.stderr.read().decode(errors="replace") if self.proc.stderr else ""
            raise AssertionError(f"Host closed pipe before handoff (rc={self.proc.poll()}): {stderr}")
        obj = json.loads(raw.decode("utf-8"))
        return obj

    def _read_one_line(self, timeout: float) -> bytes | None:
        box: list[bytes | None] = [None]
        err: list[Exception] = []

        def grab():
            try:
                line = self._reader_file.readline()
                box[0] = line if line else None
            except Exception as exc:
                err.append(exc)

        t = threading.Thread(target=grab, daemon=True)
        t.start()
        t.join(timeout)
        if t.is_alive():
            raise TimeoutError("Timed out waiting for handoff line")
        if err:
            raise err[0]
        return box[0]

    def start_reader(self):
        if not self._started_frames:
            self._started_frames = True
            self._reader.start()

    def _read_loop(self):
        try:
            while True:
                line = self._reader_file.readline()
                if not line:
                    break
                frame = json.loads(line.decode("utf-8"))
                kind = frame.get("kind")
                if kind == "response":
                    with self._resp_lock:
                        q = self._responses.get(frame.get("id", ""))
                    if q is not None:
                        q.put(frame)
                elif kind == "request":
                    self._requests.put(frame)
                elif kind == "event":
                    self._events.put(frame)
        finally:
            self.lines.put(None)

    def send_raw(self, payload: bytes):
        with self._write_lock:
            os.write(self.s2h_w, payload)

    def send_frame(self, frame: dict):
        self.send_raw((json.dumps(frame) + "\n").encode("utf-8"))

    def request(self, req_id: str, method: str, params: dict | None = None, timeout: float = 10.0) -> dict:
        self.start_reader()
        q: queue.Queue[dict] = queue.Queue()
        with self._resp_lock:
            self._responses[req_id] = q
        frame = {"id": req_id, "kind": "request", "method": method}
        if params is not None:
            frame["params"] = params
        self.send_frame(frame)
        try:
            return q.get(timeout=timeout)
        finally:
            with self._resp_lock:
                self._responses.pop(req_id, None)

    def wait_request(self, timeout: float = 10.0) -> dict:
        self.start_reader()
        return self._requests.get(timeout=timeout)

    def wait_event(self, timeout: float = 10.0) -> dict:
        self.start_reader()
        return self._events.get(timeout=timeout)

    def close_parent_pipe(self):
        if self.s2h_w >= 0:
            os.close(self.s2h_w)
            self.s2h_w = -1

    def cleanup(self):
        self.close_parent_pipe()
        try:
            self.proc.wait(timeout=10)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            self.proc.wait(timeout=5)
        try:
            self._reader_file.close()
        except OSError:
            pass
        if self.proc.stderr:
            self.proc.stderr.close()


def http_json(port: int, method: str, path: str, body: dict | None = None,
              headers: dict[str, str] | None = None) -> tuple[int, dict]:
    conn = HTTPConnection("127.0.0.1", port, timeout=15)
    try:
        hdrs = dict(headers or {})
        raw = None
        if body is not None:
            raw = json.dumps(body).encode("utf-8")
            hdrs.setdefault("Content-Type", "application/json")
        conn.request(method, path, body=raw, headers=hdrs)
        resp = conn.getresponse()
        data = resp.read().decode("utf-8")
        return resp.status, (json.loads(data) if data else {})
    finally:
        conn.close()


def open_terminal_follower(port: int, headers: dict[str, str]) -> tuple[str, callable]:
    client_box: list[str] = []
    ready = threading.Event()
    conn = HTTPConnection("127.0.0.1", port, timeout=30)

    def pump():
        try:
            conn.request("GET", "/api/terminal/follow", headers=headers)
            resp = conn.getresponse()
            line = resp.readline()
            if line:
                frame = json.loads(line.decode("utf-8"))
                client_box.append(frame["client"])
            ready.set()
            while resp.readline():
                pass
        except OSError:
            ready.set()
        finally:
            try:
                conn.close()
            except OSError:
                pass

    t = threading.Thread(target=pump, daemon=True)
    t.start()
    if not ready.wait(timeout=10.0) or not client_box:
        raise AssertionError("Failed to register terminal follower")

    def close():
        try:
            conn.close()
        except OSError:
            pass

    return client_box[0], close


class ProductionPipeTests(unittest.TestCase):
    def test_s59_apps_entry_stays_empty_while_home_initializes(self):
        with tempfile.TemporaryDirectory(prefix="longe-empty-apps-") as tmp:
            fake = Path(tmp)
            apps = PipeSession(fake, entry="apps")
            self.addCleanup(apps.cleanup)
            handshake = apps.read_first_line()
            port = handshake["port"]
            headers = {"X-Longe-Client": "ui", "Origin": f"http://127.0.0.1:{port}"}
            status, grant = http_json(port, "POST", "/api/session",
                                      {"ticket": handshake["ticket"]}, headers=headers)
            self.assertEqual(status, 200)
            headers["Authorization"] = "Bearer " + grant["session"]

            def check_empty():
                status, state = http_json(port, "GET", "/api/state", headers=headers)
                self.assertEqual(status, 200)
                self.assertEqual(state["view"], "management")
                self.assertEqual(state["applications"], [])
                self.assertEqual(state["home"]["action"], "management")
                self.assertEqual(state["diagnostic"], "READ_ONLY")
                self.assertEqual(state["bundled"], [])
                self.assertEqual(http_json(port, "GET", "/api/shelf", headers=headers), (200, []))
                self.assertFalse(http_json(port, "GET", "/api/remote", headers=headers)[1]["enabled"])
                # A-49, A-106. A profile-less management window never gains a signer or a picker,
                # even when a different Host creates the real profile while this window is open.
                self.assertEqual(http_json(port, "GET", "/api/pack", headers=headers),
                                 (200, {"available": False, "fingerprint": None, "useLocalDengxiaPublisher": False}))
                for path in ("rail", "rail/groups", "preferences", "catalogue", "storage"):
                    self.assertEqual(http_json(port, "GET", "/api/" + path, headers=headers)[0], 200)
                for path in ("preferences", "actions", "storage/recheck", "service", "rail/groups", "team/join",
                             "remote/enabled", "shelf", "pack/folder", "pack"):
                    code, body = http_json(port, "POST", "/api/" + path, {}, headers=headers)
                    self.assertEqual((code, body["code"]), (403, "READ_ONLY"))

            check_empty()
            self.assertFalse(profile_path(fake).exists())
            home = PipeSession(fake, entry="home")
            self.addCleanup(home.cleanup)
            self.assertNotEqual(home.read_first_line()["port"], port)
            self.assertTrue((profile_path(fake) / ".longe-profile-v1").is_file())
            check_empty()
            self.assertTrue(apps.request("end-empty", "host.shutdown")["ok"])
            self.assertEqual(apps.proc.wait(timeout=10), 0)
            self.assertTrue(home.request("end-home", "host.shutdown")["ok"])
            self.assertEqual(home.proc.wait(timeout=10), 0)

    def test_s60_handoff_rejects_a_file_as_a_pipe(self):
        with tempfile.TemporaryDirectory(prefix="longe-bad-pipe-") as tmp:
            fake = Path(tmp)
            (fake / "tmp").mkdir()
            read_fd, write_fd = os.pipe()
            try:
                with (fake / "capture").open("wb") as sink:
                    out_fd = sink.fileno()
                    result = subprocess.run([*default_host_cmd(), "--production", "--shell-pipe",
                                             "--pipe-out", str(out_fd), "--pipe-in", str(read_fd)],
                                            env=clean_env(fake), pass_fds=(out_fd, read_fd),
                                            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                            stderr=subprocess.PIPE, timeout=10)
                self.assertNotEqual(result.returncode, 0)
                self.assertEqual((fake / "capture").stat().st_size, 0)
                self.assertFalse(profile_path(fake).exists())
            finally:
                os.close(read_fd)
                os.close(write_fd)

    def test_s59_s60_s62_handoff_guards_interleaving_oversized_eof_and_cloexec(self):
        with tempfile.TemporaryDirectory(prefix="longe-prod-pipe-") as td:
            fake_home = Path(td)
            session = PipeSession(fake_home, inject_dirty=True)
            self.addCleanup(session.cleanup)

            handoff = session.read_first_line()
            for field in ("port", "instance", "version", "ticket"):
                self.assertIn(field, handoff)
            port = handoff["port"]
            self.assertGreaterEqual(port, 1024)
            self.assertEqual(len(handoff["ticket"]), 64)

            prof = profile_path(fake_home)
            self.assertTrue(prof.is_dir())
            self.assertEqual(stat.S_IMODE(prof.stat().st_mode), 0o700)
            self.assertTrue((prof / ".longe-profile-v1").is_file())
            self.assertFalse((prof / ".longe-dev-v1").exists())
            self.assertFalse((prof / "owner.key").exists())
            self.assertFalse((prof / "endpoint.json").exists())

            # Health reports production and never leaks challenge proof.
            code, health = http_json(port, "GET", "/health/ready")
            self.assertEqual(code, 200)
            self.assertEqual(health["environment"], "production")
            self.assertIsNone(health.get("proof"))
            self.assertEqual(health["instance"], handoff["instance"])
            self.assertNotIn("private-environment-canary", json.dumps(health))

            # Production guard negative HTTP tests.
            for hdrs, expected_code in (
                ({"X-Longe-Challenge": "a" * 48}, "DEBUG_HEADER_FORBIDDEN"),
                ({"X-Longe-Debug": "1"}, "DEBUG_HEADER_FORBIDDEN"),
                ({"X-Longe-Dev": "1"}, "DEBUG_HEADER_FORBIDDEN"),
                ({"X-Longe-Client": "lg"}, "LG_FORBIDDEN"),
            ):
                status, body = http_json(port, "GET", "/health/live", headers=hdrs)
                self.assertEqual(status, 403)
                self.assertEqual(body["code"], expected_code)

            origin = f"http://127.0.0.1:{port}"
            status, body = http_json(port, "POST", "/api/session", {"ticket": handoff["ticket"]},
                                     headers={"X-Longe-Client": "ui", "Origin": origin})
            self.assertEqual(status, 200)
            ui_token = body["session"]
            self.assertIn("expiresAt", body)
            self.assertGreater(body["expiresInSeconds"], 0)

            ui_headers = {"X-Longe-Client": "ui", "Origin": origin, "Authorization": "Bearer " + ui_token}
            status, who = http_json(port, "GET", "/api/whoami", headers=ui_headers)
            self.assertEqual(status, 200)
            self.assertEqual(who["environment"], "production")
            self.assertEqual(who["client"], "ui")

            # lg routes disabled in production.
            for route in ("/api/ticket", "/api/shutdown"):
                status, body = http_json(port, "POST", route, {}, headers=ui_headers)
                self.assertEqual(status, 403)
                self.assertEqual(body["code"], "LG_ROUTE_FORBIDDEN")

            # Unauthorized control method rejected.
            denied = session.request("deny-1", "app.install", {})
            self.assertFalse(denied["ok"])
            self.assertEqual(denied["error"], "DENIED")

            # Full-duplex interleaving: block picker.open while concurrently issuing ticket + tasks.status + view.close.
            picker_result: dict = {}

            def call_picker():
                status, body = http_json(port, "POST", "/api/preferences/instructions-folder", {}, headers=ui_headers)
                picker_result["status"] = status
                picker_result["body"] = body

            picker_thread = threading.Thread(target=call_picker, daemon=True)
            picker_thread.start()

            inbound = session.wait_request(timeout=10.0)
            self.assertEqual(inbound["method"], "picker.open")
            self.assertTrue(inbound["id"])

            # While picker.open is still pending on the pipe, other requests complete with zero deadlock.
            tkt_resp = session.request("tkt-1", "ticket.issue")
            self.assertTrue(tkt_resp["ok"])
            self.assertEqual(len(tkt_resp["result"]["ticket"]), 64)

            tasks_resp = session.request("tsk-1", "tasks.status")
            self.assertTrue(tasks_resp["ok"])
            self.assertTrue(tasks_resp["result"]["canQuitImmediately"])

            view_resp = session.request("vw-1", "view.close", {"viewId": "missing-view", "reason": "window_closed"})
            self.assertIn("ok", view_resp)

            # Now answer picker.open with empty string (cancelled).
            session.send_frame({"id": inbound["id"], "kind": "response", "ok": True, "result": {"folder": ""}})
            picker_thread.join(timeout=10.0)
            self.assertEqual(picker_result["status"], 200)
            self.assertEqual(picker_result["body"]["folder"], "")

            # Oversized frame (> 64 KiB) is rejected via protocol.error without wedging the pipe.
            oversized = b'{"id":"big","kind":"request","method":"tasks.status","pad":"' + (b"x" * 70000) + b'"}\n'
            session.send_raw(oversized)
            evt = session.wait_event(timeout=10.0)
            self.assertEqual(evt["event"], "protocol.error")
            self.assertEqual(evt["payload"]["code"], "FRAME_TOO_LARGE")
            after_big = session.request("after-big", "tasks.status")
            self.assertTrue(after_big["ok"])

            # FD_CLOEXEC check via real terminal process (zsh).
            client_id, close_follow = open_terminal_follower(port, ui_headers)
            self.addCleanup(close_follow)
            term_status, term = http_json(port, "POST", "/api/terminal/open",
                                          {"client": client_id, "shell": None, "project": None,
                                           "folder": str(fake_home), "cols": 80, "rows": 24},
                                          headers=ui_headers)
            self.assertEqual(term_status, 200, term)
            term_id = term["id"]
            # Check activeTerminals reports it.
            t_with_term = session.request("tsk-2", "tasks.status")
            self.assertTrue(any(t["id"] == term_id for t in t_with_term["result"]["activeTerminals"]))
            self.assertFalse(t_with_term["result"]["canQuitImmediately"])

            # Close parent pipe -> EOF triggers graceful shutdown and releases host.lock.
            session.close_parent_pipe()
            rc = session.proc.wait(timeout=15)
            self.assertEqual(rc, 0)

            # Confirm host.lock is released immediately by relaunching cleanly.
            relaunch = PipeSession(fake_home)
            self.addCleanup(relaunch.cleanup)
            handoff2 = relaunch.read_first_line()
            self.assertNotEqual(handoff2["instance"], handoff["instance"])
            self.assertEqual(relaunch.request("stop-1", "host.shutdown")["ok"], True)
            self.assertEqual(relaunch.proc.wait(timeout=15), 0)

    def test_s59_debug_args_and_future_profile_and_dev_marker_rejected(self):
        with tempfile.TemporaryDirectory(prefix="longe-prod-neg-") as td:
            fake_home = Path(td)
            # 1. Debug arg rejected immediately.
            p = subprocess.run(
                default_host_cmd() + ["--production", "--shell-pipe", "--pipe-out", "3", "--pipe-in", "4", "--debug"],
                env=clean_env(fake_home), capture_output=True, text=True, timeout=15
            )
            self.assertNotEqual(p.returncode, 0)
            self.assertIn("DEBUG_ARG_FORBIDDEN", p.stderr)

            # 2. Future profile format emits PROFILE_TOO_NEW without mutating the marker.
            prof = profile_path(fake_home)
            prof.mkdir(parents=True, mode=0o700)
            os.chmod(prof, 0o700)
            marker = prof / ".longe-profile-v1"
            original = '{"formatVersion":99,"kind":"production"}\n'
            marker.write_text(original, encoding="utf-8")
            os.chmod(marker, 0o600)
            s = PipeSession(fake_home)
            self.addCleanup(s.cleanup)
            evt = s.read_first_line()
            self.assertEqual(evt["event"], "startup.error")
            self.assertEqual(evt["payload"]["error"], "PROFILE_TOO_NEW")
            self.assertTrue(evt["payload"]["readOnly"])
            self.assertEqual(marker.read_text(encoding="utf-8"), original)
            self.assertNotEqual(s.proc.wait(timeout=10), 0)

            # 3. Development marker inside production profile rejected.
            dev_fake = Path(td) / "dev-fake"
            dev_prof = profile_path(dev_fake)
            dev_prof.mkdir(parents=True, mode=0o700)
            os.chmod(dev_prof, 0o700)
            (dev_prof / ".longe-dev-v1").write_text("longe-dev-v1\n", encoding="utf-8")
            s2 = PipeSession(dev_fake)
            self.addCleanup(s2.cleanup)
            evt2 = s2.read_first_line()
            self.assertEqual(evt2["event"], "startup.error")
            self.assertEqual(evt2["payload"]["error"], "INVALID_PROFILE")
            self.assertNotEqual(s2.proc.wait(timeout=10), 0)

    def test_s62_suggest_subcommand_survives_dev_env_variables(self):
        with tempfile.TemporaryDirectory(prefix="longe-suggest-env-") as td:
            env = dict(os.environ)
            env["LONGE_DEV_HOME"] = str(Path(td) / "nonexistent-dev")
            env["DOTNET_ENVIRONMENT"] = "Development"
            env["ASPNETCORE_ENVIRONMENT"] = "Development"
            # Even with invalid/absent socket input, _ suggest exits cleanly without crashing on guards.
            p = subprocess.run(
                default_host_cmd() + ["_", "suggest", td],
                input="ls\n",
                env=env,
                capture_output=True,
                text=True,
                timeout=10,
            )
            self.assertEqual(p.returncode, 0, p.stderr)
            self.assertNotIn("Local Host unavailable", p.stderr)

    def test_s60_child_shell_cannot_inherit_pipe_fds(self):
        with tempfile.TemporaryDirectory(prefix="longe-cloexec-") as td:
            fake_home = Path(td)
            session = PipeSession(fake_home)
            self.addCleanup(session.cleanup)
            handoff = session.read_first_line()
            port = handoff["port"]
            origin = f"http://127.0.0.1:{port}"
            _, body = http_json(port, "POST", "/api/session", {"ticket": handoff["ticket"]},
                                headers={"X-Longe-Client": "ui", "Origin": origin})
            ui_headers = {"X-Longe-Client": "ui", "Origin": origin, "Authorization": "Bearer " + body["session"]}
            client_id, close_follow = open_terminal_follower(port, ui_headers)
            self.addCleanup(close_follow)
            status, term = http_json(port, "POST", "/api/terminal/open",
                                     {"client": client_id, "shell": None, "project": None,
                                      "folder": str(fake_home), "cols": 80, "rows": 24},
                                     headers=ui_headers)
            self.assertEqual(status, 200, term)
            script = fake_home / "fd probe.py"
            script.write_text(FD_PROBE)
            command = [sys.executable, "-I", "-B", str(script)]
            a, b = os.pipe()
            c, d = os.pipe()
            positive = fake_home / "positive.json"
            try:
                subprocess.run([*command, str(positive)], pass_fds=(a, d), timeout=10, check=True,
                               env=clean_env(fake_home))
                inherited = json.loads(positive.read_bytes())["pipes"]
                for fd in (a, d):
                    self.assertEqual(tuple(inherited[str(fd)]), pipe_identity(fd))
                for fd in (b, c):
                    self.assertNotIn(str(fd), inherited)
            finally:
                for fd in (a, b, c, d):
                    os.close(fd)
            # A fixed program and quoted argv also exercise spaces in local paths.
            report = fake_home / "terminal result.json"
            line = shlex.join([*command, str(report)]) + "\r"
            status, _ = http_json(port, "POST", "/api/terminal/input",
                                  {"client": client_id, "id": term["id"],
                                   "data": base64.b64encode(line.encode()).decode()}, headers=ui_headers)
            self.assertEqual(status, 200)
            deadline = time.monotonic() + 10
            while not report.exists() and time.monotonic() < deadline:
                time.sleep(0.05)
            self.assertTrue(report.is_file(), "PTY descriptor check did not finish")
            child = json.loads(report.read_bytes())
            self.assertGreaterEqual(child["count"], 3)
            self.assertTrue(session.request("alive-1", "tasks.status")["ok"])
            for identity in child["pipes"].values():
                self.assertNotIn(tuple(identity), session.control_pipes, "Terminal inherited a control pipe")
            session.close_parent_pipe()
            self.assertEqual(session.proc.wait(timeout=15), 0)

    def test_s59_parallel_with_development_profile_is_isolated(self):
        with tempfile.TemporaryDirectory(prefix="longe-both-") as td:
            fake_home = Path(td)
            dev_home = Path(td) / "dev-profile"
            dev_home.mkdir(mode=0o700)
            os.chmod(dev_home, 0o700)
            (dev_home / ".longe-dev-v1").write_text("longe-dev-v1\n", encoding="utf-8")
            (dev_home / "owner.key").write_text("a" * 64, encoding="utf-8")
            os.chmod(dev_home / "owner.key", 0o600)

            dev_env = dict(os.environ,
                           LONGE_DEV_HOME=str(dev_home),
                           LONGE_DEV_PORT="0",
                           DOTNET_ENVIRONMENT="Development",
                           ASPNETCORE_ENVIRONMENT="Development")
            dev_proc = subprocess.Popen(
                default_host_cmd(),
                env=dev_env,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.PIPE,
            )
            self.addCleanup(lambda: (
                (dev_proc.terminate(), dev_proc.wait(timeout=10)) if dev_proc.poll() is None else None,
                dev_proc.stderr.close() if dev_proc.stderr else None,
            ))
            ep_file = dev_home / "endpoint.json"
            deadline = time.time() + 15.0
            while not ep_file.exists() and time.time() < deadline:
                time.sleep(0.1)
            self.assertTrue(ep_file.exists(), "Dev host failed to start")
            dev_ep = json.loads(ep_file.read_text())

            # Start production host in parallel.
            prod = PipeSession(fake_home)
            self.addCleanup(prod.cleanup)
            prod_handoff = prod.read_first_line()

            self.assertNotEqual(dev_ep["port"], prod_handoff["port"])
            self.assertNotEqual(dev_ep["instance"], prod_handoff["instance"])
            _, dev_health = http_json(dev_ep["port"], "GET", "/health/ready")
            _, prod_health = http_json(prod_handoff["port"], "GET", "/health/ready")
            self.assertEqual(dev_health["environment"], "development")
            self.assertEqual(prod_health["environment"], "production")
            prod.close_parent_pipe()
            self.assertEqual(prod.proc.wait(timeout=15), 0)
            dev_proc.terminate()
            dev_proc.wait(timeout=10)


if __name__ == "__main__":
    unittest.main()
