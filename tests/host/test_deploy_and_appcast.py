"""Tests for M12 P3 macOS app bundle assembly, inside-out Mach-O signing (incl. libe_sqlite3.dylib
and D-99 worker launcher), Sparkle 2 compatibility gate, and local 127.0.0.1 update/withdrawal drill.
"""
from __future__ import annotations

from http.server import SimpleHTTPRequestHandler, ThreadingHTTPServer
import importlib.util
import json
from pathlib import Path
import plistlib
import shutil
import subprocess
import tempfile
import threading
import unittest
from urllib.parse import urlparse
from urllib.request import urlopen
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]
DEPLOY_DIR = ROOT / "deploy/macos"


def _load(name: str, path: Path):
    spec = importlib.util.spec_from_file_location(name, path)
    assert spec and spec.loader
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


ASSEMBLE = _load("assemble_and_sign", DEPLOY_DIR / "assemble_and_sign.py")
APPCAST = _load("generate_appcast", DEPLOY_DIR / "generate_appcast.py")


class DeployAndSparkleTests(unittest.TestCase):
    def test_macho_magic_detection_and_code_dir_guard(self):
        sqlite_dylib = ROOT / "runtime/worker/Longe.Worker/bin/Debug/net10.0/runtimes/osx-arm64/native/libe_sqlite3.dylib"
        if sqlite_dylib.exists():
            self.assertTrue(ASSEMBLE.is_macho(sqlite_dylib))
        with tempfile.TemporaryDirectory() as td:
            fake_dll = Path(td) / "App.dll"
            fake_dll.write_bytes(b"MZ-managed-not-macho")
            self.assertFalse(ASSEMBLE.is_macho(fake_dll))
            fake_app = Path(td) / "Longe.app"
            (fake_app / "Contents/Helpers").mkdir(parents=True)
            (fake_app / "Contents/Helpers/bad.json").write_text("{}", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "Non-Mach-O"):
                ASSEMBLE.verify_code_dirs_macho_only(fake_app)

    def test_inside_out_adhoc_signing_and_d99_worker_entitlements(self):
        shell_bin = Path("/tmp/longe-shell-build/Longe")
        shell_dylib = Path("/tmp/longe-shell-build/libLongeShellCore.dylib")
        sqlite_dylib = ROOT / "runtime/worker/Longe.Worker/bin/Debug/net10.0/runtimes/osx-arm64/native/libe_sqlite3.dylib"
        if not (shell_bin.exists() and sqlite_dylib.exists()):
            self.skipTest("Requires built /tmp/longe-shell-build/Longe and osx-arm64 libe_sqlite3.dylib")

        with tempfile.TemporaryDirectory(prefix="longe-app-sign-") as td:
            td_path = Path(td)
            runtime_dir = td_path / "runtime"
            runtime_dir.mkdir()
            # Include real libe_sqlite3.dylib AND a non-Mach-O managed assembly under Resources/runtime/.
            shutil.copy2(sqlite_dylib, runtime_dir / "libe_sqlite3.dylib")
            (runtime_dir / "Longe.Host.dll").write_bytes(b"managed-assembly")

            # Compile a tiny Mach-O host launcher (simulates D-99 worker-capable Helpers/longe-host).
            c_src = td_path / "launcher.c"
            c_src.write_text('#include <stdio.h>\nint main(void){puts("worker-ok");return 0;}\n', encoding="utf-8")
            launcher_bin = td_path / "longe-host"
            subprocess.run(["clang", "-O2", "-o", str(launcher_bin), str(c_src)], check=True)

            out_app = td_path / "Longe.app"
            report = ASSEMBLE.assemble(
                out_app=out_app,
                shell_bin=shell_bin,
                shell_dylib=shell_dylib if shell_dylib.exists() else None,
                host_launcher=launcher_bin,
                runtime_dir=runtime_dir,
                info_plist=ROOT / "desktop/macos/Sources/LongeShell/Info.plist",
                host_entitlements=DEPLOY_DIR / "longe-host.entitlements",
                shell_entitlements=ROOT / "desktop/macos/Sources/LongeShell/LongeShell.entitlements",
                identity="-",
            )
            self.assertTrue(report["adHoc"])
            # Order check: runtime libe_sqlite3.dylib signed BEFORE longe-host, longe-host BEFORE Longe, Longe BEFORE outer .app.
            order = report["signedOrder"]
            idx_sqlite = order.index("Contents/Resources/runtime/libe_sqlite3.dylib")
            idx_host = order.index("Contents/Helpers/longe-host")
            idx_shell = order.index("Contents/MacOS/Longe")
            idx_app = order.index(".")
            self.assertTrue(idx_sqlite < idx_host < idx_shell < idx_app)

            # Verify zero entitlements on outer shell binary, allow-jit on Helpers/longe-host.
            ent_shell = subprocess.run(["codesign", "-d", "--entitlements", "-", "--xml", str(out_app / "Contents/MacOS/Longe")], capture_output=True)
            self.assertNotIn(b"allow-jit", ent_shell.stdout + ent_shell.stderr)
            ent_host = subprocess.run(["codesign", "-d", "--entitlements", "-", "--xml", str(out_app / "Contents/Helpers/longe-host")], capture_output=True)
            self.assertIn(b"com.apple.security.cs.allow-jit", ent_host.stdout)

            # Verify signed Hardened-Runtime launcher executes cleanly (D-99 helper launch sanity).
            run_helper = subprocess.run([str(out_app / "Contents/Helpers/longe-host")], capture_output=True, text=True, check=True)
            self.assertEqual(run_helper.stdout.strip(), "worker-ok")

    def test_appcast_breaking_compatibility_gate(self):
        prev = {
            "version": "0.1.0",
            "build": "1",
            "supportedContracts": {"agent@1": ">=2.0.0 <3.0.0", "documents@1": ">=1.0.0 <2.0.0"},
            "experimentalInterfaces": ["exp.foo@0"],
        }
        non_breaking = {
            "version": "0.1.1",
            "build": "2",
            "supportedContracts": {"agent@1": ">=2.0.0 <3.0.0", "documents@1": ">=1.0.0 <2.0.0"},
            "experimentalInterfaces": ["exp.foo@0"],
        }
        breaking_contract = {
            "version": "0.2.0",
            "build": "3",
            "supportedContracts": {"agent@1": ">=2.1.0 <3.0.0", "documents@1": ">=1.0.0 <2.0.0"},
            "experimentalInterfaces": ["exp.foo@0"],
        }
        breaking_exp = {
            "version": "0.2.1",
            "build": "4",
            "supportedContracts": {"agent@1": ">=2.0.0 <3.0.0", "documents@1": ">=1.0.0 <2.0.0"},
            "experimentalInterfaces": [],
        }
        self.assertEqual(APPCAST.detect_breaking_changes(prev, non_breaking), [])
        self.assertIn("contract_changed:agent@1:>=2.0.0 <3.0.0->>=2.1.0 <3.0.0", APPCAST.detect_breaking_changes(prev, breaking_contract))
        self.assertIn("experimental_removed:exp.foo@0", APPCAST.detect_breaking_changes(prev, breaking_exp))

    def test_loopback_sparkle_upgrade_and_bad_version_withdrawal_drill(self):
        # Strictly D-21: ephemeral Ed25519 keypair in /tmp and HTTP feed on 127.0.0.1 only.
        with tempfile.TemporaryDirectory(prefix="longe-update-drill-") as td:
            td_path = Path(td)
            priv = td_path / "ed25519.priv.pem"
            pub = td_path / "ed25519.pub.pem"
            subprocess.run(["openssl", "genpkey", "-algorithm", "ED25519", "-out", str(priv)], check=True, capture_output=True)
            subprocess.run(["openssl", "pkey", "-in", str(priv), "-pubout", "-out", str(pub)], check=True, capture_output=True)

            v1_zip = td_path / "Longe-0.1.0-arm64.zip"
            v2_zip = td_path / "Longe-0.2.0-arm64.zip"
            v1_zip.write_bytes(b"synthetic-v1-archive")
            v2_zip.write_bytes(b"synthetic-v2-archive-breaking")

            prev_c = {"version": "0.1.0", "build": "1", "supportedContracts": {"agent@1": ">=2.0.0 <3.0.0"}}
            bad_v2_c = {"version": "0.2.0", "build": "2", "supportedContracts": {"agent@1": ">=2.1.0 <3.0.0"}}

            item1 = APPCAST.build_item(prev_c, v1_zip, "http://127.0.0.1/v1.zip", [], private_key_pem=priv)
            reasons = APPCAST.detect_breaking_changes(prev_c, bad_v2_c)
            self.assertTrue(reasons)
            item2 = APPCAST.build_item(bad_v2_c, v2_zip, "http://127.0.0.1/v2.zip", reasons, private_key_pem=priv)

            feed_path = td_path / "appcast.xml"
            raw_feed = APPCAST.write_feed([item2, item1], feed_path)
            feed_sig = APPCAST.sign_bytes_ed25519(raw_feed, priv)
            self.assertTrue(APPCAST.verify_bytes_ed25519(raw_feed, feed_sig, pub))

            # Serve feed on 127.0.0.1 ephemeral port and verify upgrade item carries minimumAutoupdateVersion + EdDSA sig.
            class QuietHandler(SimpleHTTPRequestHandler):
                def __init__(self, *a, **kw):
                    super().__init__(*a, directory=str(td_path), **kw)
                def log_message(self, *a):
                    pass

            httpd = ThreadingHTTPServer(("127.0.0.1", 0), QuietHandler)
            port = httpd.server_address[1]
            t = threading.Thread(target=httpd.serve_forever, daemon=True)
            t.start()
            try:
                fetched = urlopen(f"http://127.0.0.1:{port}/appcast.xml", timeout=5).read()
                self.assertTrue(APPCAST.verify_bytes_ed25519(fetched, feed_sig, pub))
                root = ET.fromstring(fetched)
                items = root.findall("./channel/item")
                self.assertEqual(len(items), 2)
                top = items[0]
                min_auto = top.find(f"{{{APPCAST.SPARKLE_NS}}}minimumAutoupdateVersion")
                self.assertIsNotNone(min_auto)
                self.assertEqual(min_auto.text, "0.2.0")
                sig = top.find("enclosure").attrib[f"{{{APPCAST.SPARKLE_NS}}}edSignature"]
                self.assertTrue(APPCAST.verify_bytes_ed25519(v2_zip.read_bytes(), sig, pub))

                # Withdraw bad build 2 -> rollback clients see only build 1 cleanly.
                removed = APPCAST.withdraw_build(feed_path, "2")
                self.assertEqual(removed, 1)
                rolled = urlopen(f"http://127.0.0.1:{port}/appcast.xml", timeout=5).read()
                remaining = ET.fromstring(rolled).findall("./channel/item")
                self.assertEqual(len(remaining), 1)
                self.assertEqual(remaining[0].find(f"{{{APPCAST.SPARKLE_NS}}}version").text, "1")
            finally:
                httpd.shutdown()
                httpd.server_close()

    def test_info_plist_sparkle_security_pins(self):
        with (ROOT / "desktop/macos/Sources/LongeShell/Info.plist").open("rb") as f:
            info = plistlib.load(f)
        self.assertEqual(info["SUSparkleMinimumVersion"], "2.9.6")
        self.assertIs(info["SUVerifyUpdateBeforeExtraction"], True)
        self.assertIs(info["SURequireSignedFeed"], True)
        self.assertIs(info["SUEnableSystemProfiling"], False)
        self.assertIs(info["SUEnableAutomaticChecks"], True)
        self.assertIs(info["SUAutomaticallyUpdate"], True)
        self.assertNotEqual(urlparse(info["SUFeedURL"]).hostname, "updates.xnoetic.com")


if __name__ == "__main__":
    unittest.main()
