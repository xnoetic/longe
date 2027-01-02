"""Run through the local launcher, real HTTP, signed packages and isolated profile files.

Only copies under a private temporary directory are damaged. No assignment of a synthetic
"success" value to the installation record, no changes to the checkout or personal profile.
"""
from concurrent.futures import ThreadPoolExecutor
import hashlib
from http.client import HTTPConnection
import json
import os
from pathlib import Path
import shutil
import socket
import stat
import subprocess
import tempfile
import unittest
from urllib.parse import urlsplit
from uuid import uuid4


ROOT = Path(__file__).resolve().parents[2]


def read_json(path):
    return json.loads(path.read_bytes())


def sha(file):
    return hashlib.sha256(file.read_bytes()).hexdigest()


class LocalHost(unittest.TestCase):
    def setUp(self):
        sandbox = tempfile.TemporaryDirectory(prefix="longe-test-")
        self.addCleanup(sandbox.cleanup)
        self.root = Path(sandbox.name) / "repo"
        self.home = Path(sandbox.name) / "profile"
        self.env = dict(os.environ, LONGE_DEV_HOME=str(self.home), LONGE_DEV_PREBUILT="1")
        for component in ("build", "tools/lg", "tools/longe", "contracts", "tests/applications", "host/Longe.Migrate/bin/Debug/net10.0",
                          "host/Longe.Host/bin/Debug/net10.0"):
            shutil.copytree(ROOT / component, self.root / component)
        shutil.copy2(ROOT / "lg", self.root / "lg")
        self.directory = self.home / "applications"
        self.addCleanup(self.cleanup)
        self.online = False

    def cleanup(self):
        if self.online:
            self.stop()

    def command(self, *args, expected=0, timeout=55):
        p = subprocess.run(args, cwd=self.root, env=self.env, text=True,
                           stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=timeout)
        self.assertEqual(p.returncode, expected, f"{args} returned {p.returncode}: {p.stderr[-600:]}")
        self.assertEqual(len(p.stdout.splitlines()), 1, p.stderr[-500:])
        value = json.loads(p.stdout)
        self.assertEqual(value["version"], 1)
        self.assertNotIn("Bearer ", p.stdout + p.stderr)
        self.assertNotIn("ticket=", p.stdout + p.stderr)
        if expected == 0:
            self.assertNotEqual(value["status"], "error")
        return value

    def start(self, *, timeout=55):
        up = self.command("bash", "build/local.sh", "up", timeout=timeout)["result"]
        self.online = True
        self.assertFalse(up["reused"])
        self.assertEqual(up["environment"], "development")
        self.assertEqual(urlsplit(up["origin"]).hostname, "127.0.0.1")
        self.port = urlsplit(up["origin"]).port
        self.origin = up["origin"]
        self.key = (self.home / "owner.key").read_text()
        self.assertRegex(self.key, r"^[0-9a-f]{64}$")
        self.assertEqual(stat.S_IMODE(self.home.stat().st_mode), 0o700)
        self.assertEqual(stat.S_IMODE((self.home / "owner.key").stat().st_mode), 0o600)
        return self.state()

    def stop(self):
        result = self.command("bash", "build/local.sh", "down")["result"]
        self.assertTrue(result["stopped"])
        self.assertFalse((self.home / "endpoint.json").exists())
        self.online = False

    def restart(self):
        self.stop()
        return self.start()

    def request(self, path, data=None, expected=200, *, auth=True, headers=None, text=False):
        request_headers = {"Content-Type":"application/json", "X-Longe-Client":"lg"}
        if auth:
            request_headers["Authorization"] = "Bearer " + self.key
        request_headers.update(headers or {})
        conn = HTTPConnection("127.0.0.1", self.port, timeout=20)
        try:
            conn.request("GET" if data is None else "POST", path,
                         body=None if data is None else json.dumps(data).encode(),
                         headers=request_headers)
            response = conn.getresponse()
            payload = response.read().decode()
            self.assertEqual(response.status, expected, f"{path} {response.status} instead of {expected}")
            self.assertNotIn(self.key, payload)
            return payload if text else json.loads(payload)
        finally:
            conn.close()

    def state(self):
        return self.request("/api/state")

    def ui(self):
        ticket = self.request("/api/ticket", {})["ticket"]
        headers = {"X-Longe-Client": "ui", "Origin": self.origin}
        headers["Authorization"] = "Bearer " + self.request("/api/session", {"ticket": ticket}, auth=False,
                                                            headers=headers)["session"]
        return headers

    # R-22, R-47. On in a profile that never chose. Locally signed packages need it on, and only the
    # management UI switches it back on, after its own confirmation.
    def developer(self):
        if not self.request("/api/developer")["enabled"]:
            mode = self.request("/api/developer", {"enabled": True, "confirmed": True}, auth=False, headers=self.ui())
            self.assertTrue(mode["enabled"])

    # R-47, D-101. On without a record of any choice. The owner closes it once in the management UI.
    def closed(self):
        self.assertTrue(self.request("/api/developer")["enabled"])
        self.assertFalse((self.home / "developer-mode.json").exists())
        mode = self.request("/api/developer", {"enabled": False, "confirmed": True}, auth=False, headers=self.ui())
        self.assertFalse(mode["enabled"])
        self.assertTrue((self.home / "developer-mode.json").exists())

    def samples(self):
        self.developer()
        result = self.command("./lg", "data", "seed", "--write")["result"]
        self.assertEqual(result["installed"], 0)
        self.assertEqual(len(result["files"]), 2)
        self.assertEqual(stat.S_IMODE((self.home/"local-author.pk8").stat().st_mode), 0o600)
        return [read_json(Path(f)) for f in result["files"]]

    def next_package(self, version, *, entry=None, scopes=None):
        self.developer()
        src = self.home.parent / ("app-" + version)
        out = self.home.parent / (version + ".longe")
        shutil.copytree(self.root / "tests/applications/notebook", src)
        meta = src / "longe-plugin.json"
        app = dict(read_json(meta), version=version)
        if entry is not None:
            (src/app["entry"]).write_text(entry)
        if scopes is not None:
            app["capabilities"] = scopes
        meta.write_text(json.dumps(app, ensure_ascii=False))
        self.command("./lg", "pack", str(src), str(out), "--write")
        return read_json(out)

    def choose(self, package):
        preview = self.request("/api/preview", package)
        command = {name:preview[name] for name in ("action", "generation", "revision", "digest")}
        return self.with_trial(dict(key=preview["key"], package=package, seal=preview["seal"],
                                    change=dict(command, requestId=uuid4().hex)))

    def with_trial(self, selection):
        # The HTTP suite exercises the protocol peer. Playwright runs the actual app and the
        # failure-before-ready case; a positive peer response cannot override server checks.
        if selection["change"]["digest"] is None:
            return selection
        trial = self.request("/api/trial", selection)
        self.assertEqual(set(trial), {"stamp","html","capabilities","text","revision"})
        self.assertNotIn(self.key, json.dumps(trial))
        return dict(selection, trial={"stamp":trial["stamp"], "ready":True})

    def install(self, package):
        command = self.choose(package)
        receipt = self.request("/api/actions", command)
        self.assertEqual(receipt["phase"], "applied")
        self.assertEqual(receipt["action"], command["change"]["action"])
        return command["key"]

    def app(self, key):
        return next(a for a in self.state()["applications"] if a["key"] == key)

    def status(self, key):
        return self.app(key)["installation"]

    def action(self, key, name):
        state = self.status(key)
        offered = next(a for a in state["actions"] if a["action"] == name)
        self.assertTrue(offered["allowed"], (name, offered["code"]))
        change = dict(requestId=uuid4().hex, revision=state["revision"], generation=state["generation"],
                      action=name, digest=offered["digest"])
        return self.with_trial(dict(key=key, change=change))

    def apply(self, key, name):
        return self.request("/api/actions", self.action(key, name))

    def session(self, key):
        opened = self.request("/api/open/" + key)
        return {name:opened[name] for name in ("key", "generation", "token")}

    def save(self, session, text="第一章", revision=0, expected=200):
        edit = dict(text=text, revision=revision, generation=session["generation"])
        return self.request("/api/call", dict(session, operation="data.write", edit=edit), expected)

    def read(self, session, expected=200):
        return self.request("/api/call", dict(session, operation="data.read"), expected)

    def export(self, key):
        return self.request("/api/export/" + key)["text"]

    def test_s1_unbuilt_source_checkout_and_launcher_with_spaces(self):
        self.root = self.home.parent / "首次构建 Longe"
        self.root.mkdir()
        # R-13. The three reviewed SKILL.md files are build inputs embedded in Longe.Agent.
        for item in ("build", "tools/lg", "tools/longe", "contracts", "host", "web", "runtime/cordis", "runtime/workbench",
                     "vendor/suban", ".agents/skills", "apps", "tests/applications"):
            shutil.copytree(ROOT / item, self.root / item,
                            ignore=shutil.ignore_patterns(".git", "bin", "obj", "node_modules", "__pycache__", ".lake"))
        shutil.copy2(ROOT / "lg", self.root / "lg")
        # A fresh checkout carries the pinned package source; without it a machine-wide extra source fails restore.
        shutil.copy2(ROOT / "NuGet.config", self.root / "NuGet.config")
        self.env.pop("LONGE_DEV_PREBUILT", None)
        self.assertFalse((self.root / "host/Longe.Host/bin").exists())
        self.assertTrue(self.command("./lg", "doctor")["result"]["ready"])
        # S-1. This launch builds the entire solution first. The launcher's 30 s readiness limit still applies.
        state = self.start(timeout=180)
        self.assertEqual((state["view"],state["applications"]), ("management",[]))
        output = self.root / "host/Longe.Host/bin/Debug/net10.0"
        self.assertTrue((output/"Longe.Host.dll").is_file())
        self.assertFalse((output/"packages").exists())
        key = self.install(self.samples()[0])
        self.assertEqual(self.save(self.session(key), "冷启动")["revision"], 1)
        self.assertEqual(self.export(key), "冷启动")

    def test_s1_s6_first_launch_preview_and_pure_management(self):
        # A-1, A-32, A-34. No installations, signing credentials or application data on launch.
        s = self.start()
        self.assertEqual((s["view"],s["applications"],s["runtime"]["applications"]), ("management",[],[]))
        self.assertTrue(s["runtime"]["ready"])
        self.assertIn("ILifecycleSupervisor", s["runtime"]["services"])
        self.assertFalse((self.home/"local-author.pk8").exists())
        self.assertEqual(self.command("./lg","whoami")["result"]["subject"], "local-owner")
        self.assertTrue(self.command("bash","build/local.sh","up")["result"]["reused"])
        for name in ("live","ready","startup"):
            self.assertTrue(self.request("/health/"+name,auth=False)["ok"])
        html = self.request("/apps", auth=False, text=True)
        self.assertIn("应用管理", html)
        # S-6. The closed, offline guide can mention the workbench. Nothing else on
        # a first launch may offer it. The browser also checks the actual visible UI.
        marker = '<dialog id="helpReader"'
        self.assertEqual(html.count(marker), 1)
        management, _, rest = html.partition(marker)
        attributes, _, rest = rest.partition(">")
        self.assertNotRegex(attributes, r"(?i)\sopen\b")
        guide, end, after = rest.partition("</dialog>")
        self.assertTrue(end)
        self.assertIn("Agent 工作台", guide)
        self.assertIn("功能示意", guide)
        self.assertNotIn("<iframe", guide)
        self.assertNotIn("工作台", management + attributes + after)
        for stale in ("升级到 2.0","随记","待办"):
            self.assertNotIn(stale, html)
        self.assertEqual(self.command("./lg","data","seed")["status"], "preview")
        self.assertFalse((self.home/"samples").exists())
        a,b = self.samples()
        request = self.choose(a)
        self.assertEqual(self.request("/api/actions", dict(request, package=b), 409)["code"], "STALE")
        self.assertEqual(self.request("/api/actions", dict(request, seal=None), 409)["code"], "STALE")
        self.assertEqual(self.request("/api/actions", dict(request, trial=None), 409)["code"], "STALE")
        other_id = dict(request,change=dict(request["change"],requestId=uuid4().hex))
        self.assertEqual(self.request("/api/actions",other_id,409)["code"], "STALE")
        self.assertEqual(list(self.directory.iterdir()), [])
        self.assertEqual(self.state()["applications"], [])
        key = self.install(a)
        decision = self.command("./lg","why","uninstall","dev.longe.notes")["result"]
        self.assertTrue(decision["allowed"])
        self.assertIn("确认", decision["reason"])
        session = self.session(key)
        self.assertEqual(self.save(session)["revision"],1)
        self.assertEqual(self.save(session,"旧草稿",expected=409)["code"],"DRAFT_CONFLICT")
        folder = self.directory / key
        snapshot = {f:sha(f) for f in folder.iterdir()}
        current = self.state()
        for _ in range(3):
            self.assertEqual(self.command("./lg","api","state")["result"], current)
            latest = self.status(key)["latest"]
            self.assertEqual(self.request("/api/receipt/" + key + "/" + latest["requestId"]), latest)
        self.assertEqual(snapshot, {f:sha(f) for f in folder.iterdir()})
        self.restart()
        self.assertEqual(self.status(key)["receiptCount"], 1)
        self.assertEqual(self.export(key), "第一章")
        self.assertEqual(self.read(session,403)["code"], "DENIED")
        for secret in ("第一章", session["token"], self.key):
            self.assertNotIn(secret, (self.home/"host.log").read_text())

    def test_d59_development_port_fixed_across_restart_and_invalid_rejected(self):
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as probe:
            probe.bind(("127.0.0.1", 0))
            port = probe.getsockname()[1]
        self.env["LONGE_DEV_PORT"] = str(port)
        self.start()
        self.assertEqual(self.port, port)
        self.assertEqual(urlsplit(self.origin).port, port)
        self.assertEqual(read_json(self.home / "endpoint.json")["port"], port)
        self.restart()
        self.assertEqual(self.port, port)
        self.assertEqual(read_json(self.home / "endpoint.json")["port"], port)
        self.stop()
        for bad in ("80", "65536", "abc", "-1", ""):
            with self.subTest(bad=bad):
                self.env["LONGE_DEV_PORT"] = bad
                failed = self.command("bash", "build/local.sh", "up", expected=3)
                self.assertEqual(failed["code"], "UNAVAILABLE")
                self.assertFalse((self.home / "endpoint.json").exists())
        self.env.pop("LONGE_DEV_PORT", None)
        self.start()
        self.assertNotEqual(self.port, 0)
        self.assertGreaterEqual(self.port, 1024)
        self.stop()

    def test_d59_development_port_zero_uses_ephemeral_port(self):
        self.env["LONGE_DEV_PORT"] = "0"
        self.start()
        self.assertGreaterEqual(self.port, 1024)
        self.assertEqual(read_json(self.home / "endpoint.json")["port"], self.port)
        self.stop()

    def test_d59_development_port_conflict_is_rejected(self):
        with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as blocker:
            blocker.bind(("127.0.0.1", 0))
            blocker.listen(1)
            port = blocker.getsockname()[1]
            self.assertGreaterEqual(port, 1024)
            self.env["LONGE_DEV_PORT"] = str(port)
            failed = self.command("bash", "build/local.sh", "up", expected=3)
            self.assertEqual(failed["code"], "UNAVAILABLE")
            self.assertFalse((self.home / "endpoint.json").exists())

    def test_owner_ui_origin_and_single_use_ticket(self):
        self.start()
        self.assertEqual(self.request("/api/state",expected=401,auth=False)["code"],"UNAUTHORIZED")
        self.request("/api/state",expected=403,headers={"Host":"invalid.example"})
        self.request("/api/state",expected=403,headers={"Origin":"https://invalid.example"})
        self.request("/api/state",expected=403,headers={"Origin":"null"})
        self.request("/owner.key",expected=404,auth=False,text=True)
        self.request("/packages/bundled.json",expected=404,auth=False,text=True)
        self.request("/api/ticket",{},expected=401,auth=False)
        ticket = self.request("/api/ticket",{})["ticket"]
        headers = {"X-Longe-Client":"ui", "Origin":self.origin}
        res = self.request("/api/session", {"ticket":ticket},auth=False,headers=headers)
        self.request("/api/session",{"ticket":ticket},expected=401,auth=False,headers=headers)
        headers["Authorization"] = "Bearer " + res["session"]
        self.assertEqual(self.request("/api/whoami",headers=headers)["client"],"ui")
        for path in ("/api/ticket","/api/shutdown"):
            self.request(path,{},expected=403,headers=headers)
        self.restart()
        self.request("/api/state",expected=401,headers={"X-Longe-Client":"ui",
                     "Authorization":headers["Authorization"]})

    def test_s7_s8_distinct_scopes_and_independent_faults(self):
        # A-33, A-35, A-36. Matching epochs do not grant access to another application.
        self.start()
        a,b = self.samples()
        ka,kb = self.install(a),self.install(b)
        ca,cb = self.session(ka),self.session(kb)
        self.assertEqual(ca["generation"],cb["generation"])
        self.save(ca)
        self.save(cb,"事项")
        self.assertEqual(self.read(dict(ca,key=kb),403)["code"],"DENIED")
        self.assertEqual(self.save(dict(ca,key=kb),"覆盖",1,403)["code"],"DENIED")
        self.request("/api/call",dict(ca,operation="control.uninstall"),403)
        before = self.app(kb)
        self.apply(ka,"disable")
        self.assertEqual(before,self.app(kb))
        self.assertEqual(self.read(cb)["text"],"事项")
        self.assertEqual(self.read(ca,403)["code"],"DENIED")
        self.assertEqual([i["key"] for i in self.state()["runtime"]["applications"]], [kb])
        self.apply(ka,"enable")
        self.stop()
        registry = self.directory / ka / "registry.json"
        registry.write_text("{")
        self.start()
        self.assertEqual(self.status(ka)["state"],"diagnostics")
        self.assertFalse(any(a["allowed"] for a in self.status(ka)["actions"]))
        self.assertEqual(self.export(ka),"第一章")
        self.assertEqual(self.read(self.session(kb))["text"],"事项")
        self.assertEqual(registry.read_text(),"{")

    def runtime(self):
        return self.state()["runtime"]

    def test_s5_nested_scopes_rebinding_and_recompute_on_the_real_entry(self):
        # S-5, A-33, R-8. The real launcher, HTTP and journal. The Host's own nesting is
        # supervisor -> application directory -> one fiber per running application. Only the
        # application level may change on a switch; the providers it depends on stay in place.
        empty = self.start()["runtime"]
        self.assertEqual((empty["pending"], empty["failed"], empty["applications"]), (0, 0, []))
        providers = set(empty["services"])
        self.assertTrue({"ILifecycleSupervisor", "DirectoryService"} <= providers)
        a, b = self.samples()
        ka, kb = self.install(a), self.install(b)
        two = self.runtime()
        fiber = {i["key"]: i["fiber"] for i in two["applications"]}
        self.assertEqual(set(fiber), {ka, kb})
        self.assertEqual((two["active"], two["pending"], two["failed"]), (empty["active"] + 2, 0, 0))
        self.assertEqual(set(two["services"]), providers)
        for _ in range(3):
            self.assertEqual(self.runtime(), two)
        old = self.session(ka)

        # Recompute after disabling: A's fiber leaves, B keeps its own, the providers stay.
        disable = self.action(ka, "disable")
        receipt = self.request("/api/actions", disable)
        one = self.runtime()
        self.assertEqual(one["applications"], [i for i in two["applications"] if i["key"] == kb])
        self.assertEqual((one["active"], one["pending"], one["failed"]), (empty["active"] + 1, 0, 0))
        self.assertEqual(set(one["services"]), providers)
        self.assertEqual(self.read(old, 403)["code"], "DENIED")
        # A repeated notification of the same request is a replay, not a second switch.
        self.assertEqual(self.request("/api/actions", disable), receipt)
        self.assertEqual(self.runtime(), one)

        # Rebinding: a new fiber and generation for A under the same providers. B is untouched.
        self.apply(ka, "enable")
        again = {i["key"]: i for i in self.runtime()["applications"]}
        self.assertNotEqual(again[ka]["fiber"], fiber[ka])
        self.assertEqual(again[ka]["generation"], self.status(ka)["generation"])
        self.assertEqual(again[kb]["fiber"], fiber[kb])
        self.assertEqual(self.read(old, 403)["code"], "DENIED")

        # A candidate that fails its trial leaves no fiber behind; A keeps its current scope.
        before = self.runtime()
        bad = self.next_package("1.1.0", entry="<title>not ready</title>")
        failure = self.request("/api/actions", self.choose(bad))
        self.assertEqual((failure["phase"], failure["code"]), ("failed", "NOT_READY"))
        after = self.runtime()
        self.assertEqual((after["applications"], after["active"], after["pending"], after["failed"]),
                         (before["applications"], before["active"], 0, 0))
        self.assertEqual(set(after["services"]), providers)

        # A successful switch rebinds A once more; the previous lease is no longer served.
        current = self.session(ka)
        self.assertEqual(self.request("/api/actions", self.choose(self.next_package("1.2.0")))["phase"], "applied")
        switched = {i["key"]: i for i in self.runtime()["applications"]}
        self.assertNotIn(switched[ka]["fiber"], (fiber[ka], again[ka]["fiber"]))
        self.assertEqual(switched[ka]["generation"], again[ka]["generation"] + 1)
        self.assertEqual(switched[kb], again[kb])
        self.assertEqual(self.read(current, 403)["code"], "DENIED")

        # Restart: scopes come back only from the journal, under the same providers.
        restarted = self.restart()["runtime"]
        rebuilt = {i["key"]: i for i in restarted["applications"]}
        self.assertEqual({k: i["generation"] for k, i in rebuilt.items()},
                         {k: i["generation"] for k, i in switched.items()})
        self.assertEqual(set(restarted["services"]), providers)
        self.assertEqual((restarted["pending"], restarted["failed"]), (0, 0))

    def test_s5_ordinary_packages_get_no_script_loader_or_management_entry(self):
        # S-5, A-33 configuration item 5, S-8. The trusted developer runtime is not part of the
        # real entry: no hot reload, scripting, plugin loading or developer console in the build.
        output = self.root / "host/Longe.Host/bin/Debug/net10.0"
        shipped = {p.name for p in output.glob("*.dll")}
        for absent in ("Cordis.Hmr.dll", "Cordis.Scripting.dll", "Cordis.PluginLoading.dll", "Cordis.Console.dll",
                       "Microsoft.CodeAnalysis.dll", "Microsoft.CodeAnalysis.CSharp.dll"):
            self.assertNotIn(absent, shipped)
        self.assertTrue({"Cordis.dll", "Cordis.Loader.dll", "Cordis.Supervision.dll"} <= shipped)
        self.start()
        for path in ("/api/cordis/events/dispatch", "/api/cordis/scenarios/run", "/api/cordis/scopes",
                     "/api/cordis/plugins/reload"):
            self.request(path, {}, 404, text=True)
        a = self.samples()[0]
        key = self.install(a)
        lease = self.session(key)
        for op in ("script.run", "loader.reload", "console.dispatch", "control.disable"):
            self.assertEqual(self.request("/api/call", dict(lease, operation=op), 403)["code"], "DENIED")
        for path, data in (("/api/state", None), ("/api/actions", self.action(key, "disable"))):
            self.request(path, data, 401, auth=False,
                         headers={"Authorization": "Bearer " + lease["token"]})
        self.assertEqual(self.status(key)["state"], "active")
        # The authoring tool runs the Host's own check: undeclared rights cannot even be signed.
        # Control: the same copy with a supported declaration signs normally.
        control = self.request("/api/preview", self.next_package("1.3.0", scopes=["data.read"]))
        self.assertEqual(control["application"]["capabilities"], ["data.read"])
        for scopes in (["data.read", "host.script"], ["loader.manage"], ["console.admin"]):
            src = self.home.parent / ("rights-" + scopes[-1])
            out = self.home.parent / (scopes[-1] + ".longe")
            shutil.copytree(self.root / "tests/applications/notebook", src)
            meta = src / "longe-plugin.json"
            meta.write_text(json.dumps(dict(read_json(meta), capabilities=scopes), ensure_ascii=False))
            # R-11. Packing refuses with the same code as the install preview and signs nothing.
            refused = self.command("./lg", "pack", str(src), str(out), "--write", expected=1)
            self.assertEqual(refused["code"], "UNSUPPORTED_PERMISSION")
            self.assertFalse(out.exists())
        self.assertEqual([i["key"] for i in self.state()["applications"]], [key])

    def test_r22_r24_developer_mode_belongs_to_the_management_ui(self):
        self.start()
        self.closed()
        src = self.root / "tests/applications/notebook"
        out = self.home.parent / "closed.longe"
        # M4-16, R-24. With the mode off, lg packs nothing and creates no key.
        self.assertEqual(self.command("./lg", "pack", str(src), str(out), "--write", expected=1)["code"], "DENIED")
        self.assertFalse(out.exists())
        self.assertFalse((self.home / "local-author.pk8").exists())
        # Only the management UI switches the mode, and only after its confirmation.
        self.assertEqual(self.request("/api/developer", {"enabled": True, "confirmed": True}, 403)["code"], "DENIED")
        ui = self.ui()
        self.request("/api/developer", {"enabled": True, "confirmed": False}, 400, auth=False, headers=ui)
        self.assertFalse(self.request("/api/developer")["enabled"])
        self.assertEqual(self.request("/api/developer/pack", {"folder": str(src)}, 403)["code"], "DENIED")
        self.developer()
        # The management page and lg pack sign with the same local key.
        packed = self.request("/api/developer/pack", {"folder": str(src)}, auth=False, headers=ui)
        self.command("./lg", "pack", str(src), str(out), "--write")
        preview = self.request("/api/preview", read_json(out))
        self.assertEqual((packed["preview"]["key"], packed["preview"]["fingerprint"], packed["preview"]["signer"]),
                         (preview["key"], preview["fingerprint"], "local"))
        self.assertEqual(self.request("/api/developer")["fingerprint"], preview["fingerprint"])
        self.assertEqual(stat.S_IMODE((self.home / "local-author.pk8").stat().st_mode), 0o600)
        key = self.install(read_json(out))
        self.assertTrue(next(a for a in self.state()["applications"] if a["key"] == key)["developer"])
        # Closing the mode disables what relied on it; reopening does not bring it back.
        self.request("/api/developer", {"enabled": False, "confirmed": True}, auth=False, headers=ui)
        self.assertEqual(next(a for a in self.state()["applications"] if a["key"] == key)["installation"]["state"],
                         "disabled")
        self.developer()
        self.assertEqual(next(a for a in self.state()["applications"] if a["key"] == key)["installation"]["state"],
                         "disabled")
        why = self.command("./lg", "why", "enable", self.app(key)["id"])["result"]
        self.assertEqual((why["allowed"], why["code"]), (True, "OK"))

    def test_m4_seed_reproduces_dependency_and_refusal_samples(self):
        self.start()
        self.closed()
        self.assertEqual(self.command("./lg", "data", "seed", "m4", "--write", expected=1)["code"], "DENIED")
        self.developer()
        seeded = self.command("./lg", "data", "seed", "m4", "--write")["result"]
        self.addCleanup(shutil.rmtree, seeded["folder"], True)
        self.assertEqual(seeded["publisher"], self.request("/api/developer")["fingerprint"])
        package = {p["name"]: read_json(Path(p["file"])) for p in seeded["packages"]}
        # S-15. Tasks waits for notes; then both install.
        unmet = self.request("/api/preview", package["tasks-needs-notes"], 409)
        self.assertEqual((unmet["code"], unmet["detail"][0]["reason"]), ("DEPENDENCY_UNMET", "absent"))
        notes = self.install(package["notes-1.0.0"])
        preview = self.request("/api/preview", package["tasks-needs-notes"])
        self.assertEqual([(d["status"], d["otherPublisher"]) for d in preview["dependencies"]], [("present", False)])
        self.install(package["tasks-needs-notes"])
        # S-17, S-20. Past the dependent's range is refused; the same version reinstalls.
        refused = self.request("/api/preview", package["notes-2.0.0"], 409)
        self.assertEqual((refused["code"], refused["detail"][0]["reason"]), ("DEPENDED_ON", "range"))
        self.assertEqual(self.request("/api/preview", package["notes-1.0.0-again"])["action"], "replace")
        self.assertEqual(self.app(notes)["installation"]["version"], "1.0.0")
        # S-12 to S-14. Packing refuses the unsigned folders and signs nothing.
        for source in seeded["sources"]:
            out = Path(seeded["folder"]) / (source["name"] + ".longe")
            refused = self.command("./lg", "pack", source["folder"], str(out), "--write", expected=1)
            self.assertEqual(refused["code"], source["refused"])
            if "detail" in source:
                self.assertEqual(refused["result"]["detail"], source["detail"])
            self.assertFalse(out.exists())

    # Host R-6, R-31 to R-36, S-28 to S-35. The demo samples, and what lg why call says about each state.
    def test_m4_wired_samples_and_why_a_call_is_refused(self):
        self.start()
        self.developer()
        why = lambda *names: self.command("./lg", "why", "call", *names)["result"]
        self.assertEqual((why()["allowed"], why()["code"]), (False, "INTERFACE_NOT_DECLARED"))
        seeded = self.command("./lg", "data", "seed", "m4", "--write")["result"]
        self.addCleanup(shutil.rmtree, seeded["folder"], True)
        package = {p["name"]: read_json(Path(p["file"])) for p in seeded["packages"]}
        name = "dev.longe.wired.notes.lines@1"
        tasks = self.install(package["wired-tasks"])
        self.assertNotIn("candidates", why("dev.longe.wired.tasks"))
        notes = self.install(package["wired-notes"])
        missing = why("dev.longe.wired.tasks")
        self.assertEqual((missing["code"], missing["provider"], missing["interface"]), ("WIRING_MISSING", None, name))
        self.assertEqual([d["reason"] for d in missing["detail"]], ["unconfirmed"])
        self.assertEqual([c["app"] for c in missing["candidates"]], ["dev.longe.wired.notes"])

        def change(user, provider):
            return dict(user=user, provider=provider, interface=name,
                        userRevision=self.status(user)["revision"], providerRevision=self.status(provider)["revision"])
        # lg explains and never decides. Only the owner's window confirms.
        self.request("/api/wiring/confirm", change(tasks, notes), 403)
        self.assertEqual(why()["code"], "WIRING_MISSING")
        self.request("/api/wiring/confirm", change(tasks, notes), auth=False, headers=self.ui())
        stopped = why()
        self.assertEqual((stopped["code"], stopped["provider"]["app"]), ("PROVIDER_STOPPED", "dev.longe.wired.notes"))
        self.assertEqual({(d["side"], d["reason"]) for d in stopped["detail"]}, {("provider", "closed"), ("user", "closed")})
        self.apply(notes, "disable")
        self.assertIn("提供方已停用", [d["text"] for d in why()["detail"]])
        self.apply(notes, "enable")
        # S-31. The new version asks for one more operation than the owner agreed to.
        self.install(package["wired-tasks-wider"])
        wider = why()
        self.assertEqual((wider["code"], wider["detail"]), ("WIRING_RECONFIRM",
            [{"side": "user", "reason": "scope", "items": ["count"], "text": "使用方多用了操作：count"}]))
        self.request("/api/wiring/confirm", change(tasks, notes), auth=False, headers=self.ui())
        # S-35. Installed without the list that was shown, it changes nothing. With it, it takes over.
        memo = self.request("/api/preview", package["wired-memo"])
        self.assertEqual([(t["by"]["packageId"], t["from"]["packageId"]) for t in memo["takeover"]],
                         [("dev.longe.wired.tasks", "dev.longe.wired.notes")])
        choice = self.choose(package["wired-memo"])
        self.assertEqual(self.request("/api/actions", choice, 409)["code"], "TAKEOVER_CHANGED")
        self.assertEqual(why()["provider"]["app"], "dev.longe.wired.notes")
        self.request("/api/actions", dict(choice, takeover=[{n: t[n] for n in ("user", "interface")} for t in memo["takeover"]]))
        self.assertEqual(why()["provider"]["app"], "dev.longe.wired.memo")
        # S-32. Back to the first one, which then withdraws the interface.
        self.request("/api/wiring/confirm", change(tasks, notes), auth=False, headers=self.ui())
        self.assertEqual([x["user"]["packageId"] for x in self.request("/api/preview", package["wired-notes-withdrawn"])["losing"]],
                         ["dev.longe.wired.tasks"])
        self.install(package["wired-notes-withdrawn"])
        withdrawn = why()
        self.assertEqual((withdrawn["code"], withdrawn["detail"][0]["text"]), ("WIRING_MISSING", "提供方撤掉过这个接口"))
        self.assertEqual([c["app"] for c in withdrawn["candidates"]], ["dev.longe.wired.memo"])

    def test_s1_unreadable_registry_never_reinitialized(self):
        self.start()
        ka = self.install(self.samples()[0])
        self.save(self.session(ka))
        self.stop()
        registry = self.directory / ka / "registry.json"
        original = read_json(registry)
        for raw in (b"", b"{", b"{}", json.dumps(dict(original,state="unexpected")).encode(), None):
            with self.subTest(raw_length=None if raw is None else len(raw)):
                if raw is None:
                    registry.unlink()
                else:
                    registry.write_bytes(raw)
                self.start()
                self.assertEqual(self.status(ka)["state"],"diagnostics")
                self.request("/api/open/"+ka,expected=409)
                self.assertEqual(self.export(ka),"第一章")
                self.stop()
                self.assertEqual(registry.read_bytes() if registry.exists() else None,raw)

    def test_s9_signature_and_unsupported_legacy_commands(self):
        self.start()
        a,b = self.samples()
        bad = dict(a,signature=b["signature"])
        self.assertEqual(self.request("/api/preview",bad,400)["code"],"BAD_SIGNATURE")
        self.assertEqual(self.request("/api/preview",dict(a,manifest=b["manifest"]),400)["code"],"BAD_PACKAGE")
        cmd = self.choose(a)
        for name in ("bootstrap","upgrade","damage"):
            illegal = dict(cmd,change=dict(cmd["change"],action=name))
            self.request("/api/actions",illegal,409)
        self.assertEqual(list(self.directory.iterdir()),[])
        self.assertEqual(self.state()["applications"],[])

    def test_s2_failure_and_recovery_keep_contents(self):
        self.start()
        a,b = self.samples()
        ka,kb = self.install(a), self.install(b)
        ca = self.session(ka)
        self.save(ca)
        untouched = self.app(kb)
        older = self.status(ka)
        bad = self.next_package("1.1.0",entry="<title>not ready</title>")
        failure = self.request("/api/actions",self.choose(bad))
        self.assertEqual((failure["phase"],failure["code"]),("failed","NOT_READY"))
        for key in ("version","generation","digest","state"):
            self.assertEqual(self.status(ka)[key],older[key])
        self.assertEqual(self.read(ca)["text"], "第一章")
        self.assertEqual(self.app(kb),untouched)
        self.stop()
        registry = self.directory / ka / "registry.json"
        stored = read_json(registry)
        stored["active"]["signature"] = b["signature"]
        registry.write_text(json.dumps(stored))
        self.start()
        current = self.status(ka)
        self.assertEqual((current["state"],current["latest"]["action"]),("repair","damage"))
        # S-2, T-14. The working recovery copy is not the installed package.
        self.assertEqual(self.app(ka)["capabilities"], [])
        self.assertEqual(self.app(ka)["availableCapabilities"], [])
        self.assertEqual(self.export(ka),"第一章")
        self.assertEqual(self.apply(ka,"restore")["phase"],"applied")
        self.assertEqual(self.status(ka)["generation"],older["generation"]+1)
        self.assertEqual(self.read(self.session(ka))["text"], "第一章")
        self.assertEqual(self.app(kb),untouched)

    def test_s3_disable_remove_reinstall_and_stale_generation(self):
        self.start()
        a = self.samples()[0]
        key = self.install(a)
        self.save(self.session(key))
        declared = self.app(key)["capabilities"]
        self.assertEqual(declared, ["data.read","data.write"])
        self.assertEqual(self.app(key)["availableCapabilities"], declared)
        self.assertEqual(self.apply(key,"disable")["phase"],"applied")
        for _ in range(2):
            self.restart()
            self.assertEqual(self.status(key)["state"],"disabled")
            self.assertEqual(self.app(key)["capabilities"], declared)
            self.assertEqual(self.app(key)["availableCapabilities"], [])
            self.assertEqual(self.export(key), "第一章")
            self.request("/api/open/"+key,expected=409)
        self.assertEqual(self.apply(key,"enable")["generation"],2)
        old = self.session(key)
        remove = self.action(key,"uninstall")
        receipt = self.request("/api/actions",remove)
        for _ in range(2):
            self.restart()
            self.assertEqual(self.status(key)["state"],"removed")
            self.assertEqual(self.app(key)["capabilities"], [])
            self.assertEqual(self.app(key)["availableCapabilities"], [])
            registry = read_json(self.directory / key / "registry.json")
            self.assertIsNone(registry["active"])
            self.assertIsNone(registry["recovery"])
            self.assertEqual(self.export(key),"第一章")
        self.assertEqual(self.install(a),key)
        self.assertEqual(self.status(key)["generation"],3)
        after = self.app(key)
        self.assertEqual(after["availableCapabilities"], declared)
        self.assertEqual(self.request("/api/actions",remove),receipt)
        self.assertEqual(self.save(old,"迟到",revision=1,expected=403)["code"],"DENIED")
        self.assertEqual(self.app(key),after)
        self.assertEqual(self.read(self.session(key))["text"],"第一章")
        # S-3 / T-16. Deliberately saving an empty text is different from never saving.
        self.save(self.session(key), text="", revision=1)
        self.apply(key, "uninstall")
        self.assertEqual(self.status(key)["data"], {"readable": True, "saved": True})
        self.assertEqual(self.export(key), "")

    def test_s4_replay_lost_response_and_conflict(self):
        self.start()
        key = self.install(self.samples()[0])
        update = self.choose(self.next_package("1.2.0",scopes=["data.read"]))
        before = self.action(key,"disable")
        receipt = self.request("/api/actions",update)
        self.assertEqual(receipt["phase"],"applied")
        self.assertEqual(self.request("/api/actions",update),receipt)
        self.assertEqual(self.request("/api/actions",before,409)["code"],"STALE")
        self.assertEqual(self.save(self.session(key),expected=403)["code"],"DENIED")
        self.restart()
        self.assertEqual(self.request("/api/receipt/"+key+"/"+update["change"]["requestId"]),receipt)
        self.assertEqual(self.status(key)["receiptCount"],2)
        self.assertEqual(self.status(key)["generation"],2)
        other = self.action(key,"disable")
        other["change"]["requestId"] = update["change"]["requestId"]
        self.assertEqual(self.request("/api/actions",other,409)["code"],"CONFLICT")

    def test_s4_void_unaccepted_request_in_original_window(self):
        # A-38, R-10. The request never reached the Host. The window voids it, then confirms again.
        self.start()
        notes, tasks = self.samples()
        key = self.install(notes)
        lost = self.action(key,"disable")
        receipt_path = "/api/receipt/"+key+"/"+lost["change"]["requestId"]
        self.assertEqual(self.request(receipt_path,expected=404)["code"],"PENDING")
        voided = self.request("/api/void",dict(key=key,change=lost["change"]))
        self.assertEqual((voided["phase"],voided["code"],voided["generation"]),("voided","VOIDED",1))
        self.assertEqual(self.request("/api/void",dict(key=key,change=lost["change"])),voided)
        self.assertEqual(self.request(receipt_path),voided)
        self.assertEqual(self.request("/api/actions",lost),voided)
        self.assertEqual((self.status(key)["state"],self.status(key)["receiptCount"]),("active",2))
        again = self.action(key,"disable")
        confirmed = self.request("/api/actions",again)
        self.assertEqual(confirmed["phase"],"applied")
        # Accepted first: voiding answers the original receipt and records nothing.
        self.assertEqual(self.request("/api/void",dict(key=key,change=again["change"])),confirmed)
        self.assertEqual(self.request("/api/actions",lost),voided)
        self.restart()
        self.assertEqual(self.request(receipt_path),voided)
        self.assertEqual(self.request("/api/actions",lost),voided)
        state = self.status(key)
        self.assertEqual((state["state"],state["generation"],state["receiptCount"]),("disabled",1,3))
        # A first installation that never arrived: no record exists, and none can appear later.
        first = self.choose(tasks)
        pending = "/api/receipt/"+first["key"]+"/"+first["change"]["requestId"]
        self.assertEqual(self.request(pending,expected=404)["code"],"NO_APP")
        dropped = self.request("/api/void",dict(key=first["key"],change=first["change"]))
        self.assertEqual((dropped["phase"],dropped["action"]),("voided","install"))
        self.assertEqual(self.request(pending),dropped)
        self.assertEqual(self.request("/api/actions",first),dropped)
        self.assertEqual([a["key"] for a in self.state()["applications"]],[key])
        self.assertEqual(self.install(tasks),first["key"])
        self.assertEqual(self.request("/api/actions",first),dropped)
        self.assertEqual(self.status(first["key"])["receiptCount"],1)

    def test_two_clients_racing_on_same_revision(self):
        self.start()
        key = self.install(self.samples()[0])
        commands = [self.action(key,kind) for kind in ("disable","uninstall")]
        def attempt(command):
            conn = HTTPConnection("127.0.0.1", self.port,timeout=20)
            try:
                conn.request("POST","/api/actions",body=json.dumps(command),headers={
                    "Content-Type":"application/json","X-Longe-Client":"lg","Authorization":"Bearer "+self.key})
                res = conn.getresponse()
                return res.status, json.loads(res.read())["code"]
            finally:
                conn.close()
        with ThreadPoolExecutor(max_workers=2) as pool:
            replies = list(pool.map(attempt,commands))
        self.assertEqual(sorted(code for code,_ in replies),[200,409])
        self.assertIn(next(why for code,why in replies if code == 409),("STALE","PENDING"))
        self.assertEqual(self.status(key)["receiptCount"],2)

    def test_cli_seed_reset_and_profile_ownership(self):
        self.start()
        key = self.install(self.samples()[0])
        self.save(self.session(key),"不要覆盖")
        self.samples()
        self.assertEqual(self.export(key),"不要覆盖")
        self.assertEqual(self.command("./lg","reset","--write",expected=1)["code"],"PENDING")
        self.stop()
        self.assertEqual(self.command("./lg","reset")["status"],"preview")
        archived = self.command("./lg","reset","--write")["result"]
        self.assertEqual(read_json(self.home.parent/archived["archive"]/"applications"/key/"content.json")["text"],"不要覆盖")
        self.assertFalse(self.home.exists())
        self.home.mkdir(mode=0o700)
        (self.home/"unrelated").write_text("keep")
        self.assertEqual(self.command("./lg","reset","--write",expected=1)["code"],"READ_ONLY")
        self.assertEqual((self.home/"unrelated").read_text(),"keep")

    def test_s1_s7_private_directories_and_recovery(self):
        # A-1, A-35. The entire temporary tree remains within a private sandbox.
        self.start()
        a, b = self.samples()
        ka, kb = self.install(a), self.install(b)
        self.save(self.session(ka), "甲")
        self.save(self.session(kb), "乙")
        self.stop()
        directory = self.directory / ka
        for folder in (self.home, self.directory, directory, self.directory / kb):
            self.assertEqual(stat.S_IMODE(folder.stat().st_mode), 0o700)
        for file in (self.home / "owner.key", self.home / "local-author.pk8",
                     directory / "registry.json", directory / "content.json"):
            self.assertEqual(stat.S_IMODE(file.stat().st_mode), 0o600)
        content = directory / "content.json"
        saved = content.read_bytes()
        for path in (self.home, self.home / "owner.key"):
            original = stat.S_IMODE(path.stat().st_mode)
            try:
                path.chmod(original | stat.S_IRGRP)
                rejected = self.command("bash", "build/local.sh", "up", expected=1)
                self.assertEqual(rejected["code"], "READ_ONLY")
                self.assertFalse((self.home / "endpoint.json").exists())
            finally:
                path.chmod(original)
        directory.chmod(0o710)
        try:
            view = self.start()
            self.assertEqual((view["view"], view["diagnostic"]), ("management", "PARTIAL"))
            self.assertEqual([x["key"] for x in view["applications"]], [kb])
            self.assertEqual([x["key"] for x in view["runtime"]["applications"]], [kb])
            self.assertEqual(self.read(self.session(kb))["text"], "乙")
            self.stop()
        finally:
            directory.chmod(0o700)
        self.directory.chmod(0o710)
        try:
            view = self.start()
            self.assertEqual((view["view"], view["diagnostic"]), ("diagnostics", "READ_ONLY"))
            self.assertEqual(view["runtime"]["applications"], [])
            self.stop()
        finally:
            self.directory.chmod(0o700)
        self.start()
        self.assertEqual(self.read(self.session(ka))["text"], "甲")
        self.assertEqual(self.read(self.session(kb))["text"], "乙")
        self.assertEqual(content.read_bytes(), saved)

    def test_s10_system_view_tickets_revocation_and_bounds(self):
        # M3 #48, S-10 / R-15. Host-issued view identities, one-time tickets and generation revocation.
        self.start()
        a, b = self.samples()
        ka, kb = self.install(a), self.install(b)
        ticket = self.request("/api/ticket", {})["ticket"]
        ui = {"X-Longe-Client": "ui", "Origin": self.origin}
        ui["Authorization"] = "Bearer " + self.request("/api/session", {"ticket": ticket}, auth=False, headers=ui)["session"]
        # Non-UI clients cannot mutate detached system views.
        self.request("/api/views", {"appKey": ka, "objectKind": "application", "objectId": ka}, expected=403)
        # Registering a pending view mints a one-time ticket; closing revokes the unredeemed ticket.
        blocked = self.request("/api/views", {"appKey": ka, "objectKind": "application", "objectId": ka}, headers=ui)
        self.assertEqual(blocked["view"]["phase"], "pending")
        self.request(f"/api/views/{blocked['view']['viewId']}/close", {"reason": "popup_blocked"}, headers=ui)
        self.request("/api/session", {"ticket": blocked["ticket"]}, expected=401, auth=False, headers={"X-Longe-Client": "ui", "Origin": self.origin})
        self.request(f"/api/views/{blocked['view']['viewId']}/attach", {}, expected=410, headers=ui)
        # Valid detached window redeems its own ticket, attaches once, and revokes on disable while peer stays live.
        opened_a = self.request("/api/views", {"appKey": ka, "objectKind": "application", "objectId": ka}, headers=ui)
        opened_b = self.request("/api/views", {"appKey": kb, "objectKind": "application", "objectId": kb}, headers=ui)
        pop_a = {"X-Longe-Client": "ui", "Origin": self.origin}
        pop_a["Authorization"] = "Bearer " + self.request("/api/session", {"ticket": opened_a["ticket"]}, auth=False, headers=pop_a)["session"]
        self.request("/api/session", {"ticket": opened_a["ticket"]}, expected=401, auth=False, headers=pop_a)
        attached_a = self.request(f"/api/views/{opened_a['view']['viewId']}/attach", {}, headers=pop_a)
        attached_b = self.request(f"/api/views/{opened_b['view']['viewId']}/attach", {}, headers=ui)
        self.assertEqual((attached_a["phase"], attached_b["phase"]), ("active", "active"))
        self.assertEqual(self.request("/api/views")["active"], 2)
        self.apply(ka, "disable")
        self.assertEqual(self.request(f"/api/views/{opened_a['view']['viewId']}")["phase"], "revoked")
        self.request(f"/api/views/{opened_a['view']['viewId']}/attach", {}, expected=403, headers=pop_a)
        self.assertEqual(self.request(f"/api/views/{opened_b['view']['viewId']}")["phase"], "active")
        self.request(f"/api/views/{opened_b['view']['viewId']}/close", {"reason": "window_closed"}, headers=ui)
        self.assertEqual(self.request("/api/views")["active"], 0)

    def test_d101_desk_http_boundaries_and_seed(self):
        # R-46..R-53. Trusted UI boundaries for /api/shelf, /api/source/{key}, and steward confirmation.
        self.start()
        ticket = self.request("/api/ticket", {})["ticket"]
        ui = {"X-Longe-Client": "ui", "Origin": self.origin}
        ui["Authorization"] = "Bearer " + self.request("/api/session", {"ticket": ticket}, auth=False, headers=ui)["session"]
        # Non-UI client (lg) is denied on every desk route.
        self.assertEqual(self.request("/api/shelf", expected=403)["code"], "DENIED")
        self.assertEqual(self.request("/api/shelf", {"id": "notes"}, expected=403)["code"], "DENIED")
        # Cross-origin / opaque null origin (app iframe) is rejected.
        self.request("/api/shelf", expected=403, headers={**ui, "Origin": "null"})
        self.request("/api/shelf", expected=403, headers={**ui, "Origin": "https://evil.example"})
        # Trusted UI reads shelf allowlist and rejects traversal/unknown ids.
        items = self.request("/api/shelf", headers=ui)
        self.assertEqual([x["id"] for x in items], ["notes", "tasks", "codex", "claude", "pi"])
        for bad in ("../", "notes/../tasks", "", "unknown"):
            self.assertEqual(self.request("/api/shelf", {"id": bad}, expected=404, headers=ui)["code"], "NO_APP")
        # Pack and install notes, then verify /api/source/{key} rejects non-UI client.
        packed = self.request("/api/shelf", {"id": "notes"}, headers=ui)
        key = self.install(packed["package"])
        self.assertEqual(self.request(f"/api/source/{key}", expected=403)["code"], "DENIED")
        self.assertEqual(self.request(f"/api/source/{key}", {"text": "<p>x</p>", "name": "x", "version": "1.0.0"}, expected=403)["code"], "DENIED")
        source = self.request(f"/api/source/{key}", headers=ui)
        self.assertEqual((source["own"], source["active"]), (True, True))
        # Unconfirmed steward change is denied on /api/preferences.
        prefs = self.request("/api/preferences", headers=ui)
        self.assertEqual(self.request("/api/preferences", {"revision": prefs["revision"], "steward": "codex"}, expected=403, headers=ui)["code"], "DENIED")
        # End-to-end ./lg data seed desk --write produces valid synthetic samples and stand-ins.
        shutil.copytree(ROOT / "web/shelf", self.root / "web/shelf")
        seeded = self.command("./lg", "data", "seed", "desk", "--write")["result"]
        try:
            self.assertEqual(len(seeded["packages"]), 3)
            self.assertEqual(len(seeded["agents"]), 2)
            for pkg in seeded["packages"]:
                self.assertTrue(Path(pkg["file"]).is_file())
        finally:
            shutil.rmtree(seeded["folder"], ignore_errors=True)
