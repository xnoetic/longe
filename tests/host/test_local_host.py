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
        for component in ("build", "tools/lg", "contracts", "host/Longe.Migrate/bin/Debug/net10.0",
                          "host/Longe.Host/bin/Debug/net10.0"):
            shutil.copytree(ROOT / component, self.root / component)
        shutil.copy2(ROOT / "lg", self.root / "lg")
        self.packages = self.root / "host/Longe.Host/bin/Debug/net10.0/packages"
        self.registry = self.home / "registry.json"
        self.draft = self.home / "workbench.json"
        self.addCleanup(self.cleanup)
        self.online = False

    def cleanup(self):
        if self.online:
            self.stop()

    def command(self, *args, expected=0):
        p = subprocess.run(args, cwd=self.root, env=self.env, text=True,
                           stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=55)
        self.assertEqual(p.returncode, expected, f"{args} returned {p.returncode}: {p.stderr[-600:]}")
        self.assertEqual(len(p.stdout.splitlines()), 1, p.stderr[-500:])
        value = json.loads(p.stdout)
        self.assertEqual(value["version"], 1)
        self.assertNotIn("Bearer ", p.stdout + p.stderr)
        self.assertNotIn("ticket=", p.stdout + p.stderr)
        if expected == 0:
            self.assertNotEqual(value["status"], "error")
        return value

    def start(self):
        up = self.command("bash", "build/local.sh", "up")["result"]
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

    def action(self, state, name):
        offered = next(a for a in state["actions"] if a["action"] == name)
        self.assertTrue(offered["allowed"], (name, offered["code"]))
        return dict(requestId=uuid4().hex, revision=state["revision"], generation=state["generation"],
                    action=name, digest=offered["digest"])

    def apply(self, name):
        return self.request("/api/actions", self.action(self.state(), name))

    def save(self, text="第一章", revision=0, generation=None, expected=200):
        if generation is None:
            generation = self.state()["generation"]
        return self.request("/api/draft", dict(text=text, revision=revision, generation=generation), expected)

    def test_s1_unbuilt_source_checkout_and_launcher_with_spaces(self):
        # Replay the user's command including its implicit dotnet build. No existing bin or obj.
        self.root = self.home.parent / "首次构建 Longe"
        self.root.mkdir()
        for item in ("build", "tools/lg", "contracts", "host", "web", "apps/workbench"):
            shutil.copytree(ROOT / item, self.root / item,
                            ignore=shutil.ignore_patterns("bin","obj","node_modules","__pycache__"))
        # Directory.Build.props is included in host/ above. The root only supplies the CLI.
        shutil.copy2(ROOT / "lg",self.root / "lg")
        self.env.pop("LONGE_DEV_PREBUILT",None)
        self.assertFalse((self.root / "host/Longe.Host/bin").exists())
        self.assertTrue(self.command("./lg","doctor")["result"]["ready"])
        state = self.start()
        self.assertEqual((state["state"],state["generation"],state["receiptCount"]),("active",1,1))
        self.assertTrue((self.root / "host/Longe.Host/bin/Debug/net10.0/Longe.Host.dll").is_file())
        self.assertEqual(self.save("冷启动")["revision"],1)
        self.assertEqual(self.request("/api/export")["text"],"冷启动")

    def test_s1_first_launch_and_pure_management(self):
        # A-1, A-3, A-32. Reopening either view must not update a receipt or user data.
        s = self.start()
        self.assertEqual((s["state"],s["version"],s["generation"],s["receiptCount"]), ("active","1.0",1,1))
        self.assertEqual(s["latest"]["action"], "bootstrap")
        self.assertEqual(s["latest"]["phase"], "applied")
        self.assertEqual(self.command("./lg","whoami")["result"]["subject"], "local-owner")
        decision = self.command("./lg","why","uninstall")["result"]
        self.assertTrue(decision["allowed"])
        self.assertIn("确认",decision["reason"])
        self.assertNotIn("已完成",decision["reason"])
        self.assertTrue(self.command("bash","build/local.sh","up")["result"]["reused"])
        for name in ("live","ready","startup"):
            self.assertTrue(self.request("/health/"+name,auth=False)["ok"])
        hashes = (sha(self.registry), sha(self.draft))
        for _ in range(3):
            self.assertIn("应用管理", self.request("/apps", auth=False, text=True))
            self.assertEqual(self.request("/api/receipt/" + s["latest"]["requestId"]),s["latest"])
            self.assertEqual(self.command("./lg","api","state")["result"], s)
        self.assertEqual(hashes,(sha(self.registry),sha(self.draft)))
        self.assertEqual(self.save()["revision"],1)
        self.assertEqual(self.save("旧草稿",expected=409)["code"], "DRAFT_CONFLICT")
        self.assertEqual(self.restart(), self.state())
        self.assertEqual(self.state()["receiptCount"], 1)
        self.assertEqual(self.request("/api/workbench")["draft"]["text"], "第一章")
        self.assertNotIn("第一章", (self.home/"host.log").read_text())
        self.assertNotIn(self.key, (self.home/"host.log").read_text())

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
        for path in ("/api/ticket","/api/shutdown","/api/seed"):
            self.request(path,{},expected=403,headers=headers)
        self.restart()
        self.request("/api/state",expected=401,headers={"X-Longe-Client":"ui",
                     "Authorization":headers["Authorization"]})

    def test_unreadable_registry_has_no_fresh_default(self):
        # A-2, A-7. Malformed, empty, unknown and absent all fail closed.
        self.start()
        self.save()
        self.stop()
        original = read_json(self.registry)
        for raw in (b"", b"{", b"{}", json.dumps(dict(original,state="unexpected")).encode(), None):
            with self.subTest(raw_length=None if raw is None else len(raw)):
                if raw is None:
                    self.registry.unlink()
                else:
                    self.registry.write_bytes(raw)
                s = self.start()
                self.assertEqual(s["state"], "diagnostics")
                self.assertFalse(any(a["allowed"] for a in s["actions"]))
                self.assertEqual(self.request("/api/workbench",expected=409)["code"],"READ_ONLY")
                self.assertEqual(self.request("/api/export")["text"],"第一章")
                self.stop()
                self.assertEqual(self.registry.read_bytes() if self.registry.exists() else None, raw)

    def test_reject_tampered_first_package_once(self):
        # A-9. No execution or silent retry. Repair is a separate explicit command.
        file = self.packages/"bundled.json"
        original = file.read_bytes()
        pkg = read_json(file)
        pkg["runtime"] += "\nthrow new Error('MUST_NOT_EXECUTE')"
        file.write_text(json.dumps(pkg))
        s = self.start()
        self.assertEqual((s["state"],s["receiptCount"],s["generation"]),("repair",1,0))
        self.assertEqual(s["latest"]["code"],"BAD_PACKAGE")
        self.assertEqual(self.restart()["receiptCount"], 1)
        self.stop()
        file.write_bytes(original)
        self.assertEqual(self.start()["state"],"repair")
        self.assertEqual(self.apply("restore")["phase"],"applied")
        self.assertEqual(self.state()["generation"],1)

    def test_confirmed_corruption_preserves_draft_and_recovery(self):
        # A-13, A-14. Only damage confirmed by the host can change this status.
        s = self.start()
        self.save()
        self.stop()
        raw = read_json(self.registry)
        raw["active"]["html"] += "<!-- corrupted -->"
        self.registry.write_text(json.dumps(raw))
        damaged = self.start()
        self.assertEqual((damaged["state"],damaged["latest"]["action"]),("repair","damage"))
        self.assertEqual(self.request("/api/export")["text"],"第一章")
        self.assertEqual(self.apply("restore")["phase"], "applied")
        self.assertEqual(self.state()["generation"], s["generation"]+1)
        self.assertEqual(self.request("/api/workbench")["draft"]["text"],"第一章")

    def test_s2_candidate_exits_before_ready_and_schema_rejected(self):
        # A-12. Both are legitimately signed by the same dev key. Neither may damage the active copy.
        file = self.packages/"candidate.json"
        shutil.copy2(ROOT/"tests/fixtures/exits-before-ready.json",file)
        original = self.start()
        self.save()
        draft = sha(self.draft)
        failed = self.apply("upgrade")
        self.assertEqual((failed["phase"],failed["code"]),("failed","NOT_READY"))
        for key in ("version","generation","digest","state"):
            self.assertEqual(self.state()[key],original[key])
        self.assertEqual(sha(self.draft),draft)
        self.stop()
        shutil.copy2(ROOT/"tests/fixtures/cannot-migrate.json",file)
        s = self.start()
        self.assertEqual(s["version"],"1.0")
        self.assertFalse(next(x for x in s["actions"] if x["action"] == "upgrade")["allowed"])
        self.assertEqual(self.command("./lg","why","upgrade")["result"]["code"],"BAD_PACKAGE")
        self.assertEqual(sha(self.draft),draft)

    def test_s3_disable_remove_reinstall_and_stale_generation(self):
        # A-5, A-6, A-17..A-22, A-30. The same publisher does not imply the same generation.
        s = self.start()
        self.save()
        self.assertEqual(self.apply("disable")["phase"],"applied")
        for _ in range(2):
            self.assertEqual(self.restart()["state"],"disabled")
            self.request("/api/workbench",expected=409)
        self.assertEqual(self.apply("enable")["generation"],s["generation"]+1)
        old = self.state()
        remove = self.action(old,"uninstall")
        receipt = self.request("/api/actions",remove)
        for _ in range(2):
            self.assertEqual(self.restart()["state"],"removed")
            self.assertIsNone(read_json(self.registry)["active"])
            self.assertEqual(self.request("/api/export")["text"],"第一章")
        self.assertEqual(self.apply("reinstall")["generation"],old["generation"]+1)
        after = self.state()
        self.assertEqual(self.request("/api/actions",remove),receipt)
        self.assertEqual(self.save("迟到",revision=1,generation=old["generation"],expected=409)["code"],"STALE")
        self.assertEqual(self.state(),after)
        self.assertEqual(self.request("/api/workbench")["draft"]["text"],"第一章")

    def test_s4_replay_lost_response_and_conflict(self):
        # A-27, A-28, A-31. Lost response is obtained from durable storage after a restart.
        self.start()
        a = self.action(self.state(),"upgrade")
        b = self.action(self.state(),"disable")
        receipt = self.request("/api/actions",a)
        self.assertEqual(receipt["phase"],"applied")
        current = self.restart()
        self.assertEqual((current["generation"],current["version"]),(2,"2.0"))
        self.assertEqual(self.request("/api/receipt/"+a["requestId"]),receipt)
        self.assertEqual(self.request("/api/actions",a),receipt)
        self.assertEqual(self.request("/api/actions",dict(a,digest="1"*64),409)["code"],"CONFLICT")
        self.assertEqual(self.request("/api/actions",b,409)["code"],"STALE")
        self.assertEqual(current,self.state())

    def test_two_clients_racing_on_same_revision(self):
        start = self.start()
        commands = (self.action(start,"disable"),self.action(start,"uninstall"))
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
        self.assertEqual(self.state()["receiptCount"],start["receiptCount"]+1)

    def test_cli_seed_reset_and_profile_ownership(self):
        self.start()
        draft = sha(self.draft)
        self.assertEqual(self.command("./lg","data","seed")["status"],"preview")
        self.assertEqual(sha(self.draft),draft)
        self.command("./lg","data","seed","--write")
        self.assertEqual(self.request("/api/export")["text"],"第一章")
        self.save("不要覆盖",revision=1)
        self.command("./lg","data","seed","--write")
        self.assertEqual(self.request("/api/export")["text"],"不要覆盖")
        self.assertEqual(self.command("./lg","reset","--write",expected=1)["code"],"PENDING")
        self.stop()
        self.assertEqual(self.command("./lg","reset")["status"],"preview")
        archived = self.command("./lg","reset","--write")["result"]
        self.assertEqual(read_json(self.home.parent/archived["archive"]/"workbench.json")["text"],"不要覆盖")
        self.assertFalse(self.home.exists())
        self.home.mkdir(mode=0o700)
        (self.home/"unrelated").write_text("keep")
        self.assertEqual(self.command("./lg","reset","--write",expected=1)["code"],"READ_ONLY")
        self.assertEqual((self.home/"unrelated").read_text(),"keep")
