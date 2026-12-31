"""D-120. End-to-end acceptance tests for the resident `longe` CLI against real Longe.Host and Longe.Migrate.

Runs completely inside an isolated temporary directory (custom LONGE_INSTALL_DIR, LONGE_BIN_DIR,
LONGE_DEV_HOME, LONGE_SERVICE_MODE=direct, fake browser opener, and local bare git origin/main)
so the user's real profile and LaunchAgent are never touched.
"""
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


ROOT = Path(__file__).resolve().parents[2]
PREBUILT_HOST = ROOT / "host/Longe.Host/bin/Debug/net10.0"
PREBUILT_MIGRATE = ROOT / "host/Longe.Migrate/bin/Debug/net10.0"


def pick_free_port():
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def git(cwd, *args):
    subprocess.run(
        ["git", *args],
        cwd=cwd,
        check=True,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
        env={
            **os.environ,
            "GIT_AUTHOR_NAME": "Longe Test",
            "GIT_AUTHOR_EMAIL": "test@longe.invalid",
            "GIT_COMMITTER_NAME": "Longe Test",
            "GIT_COMMITTER_EMAIL": "test@longe.invalid",
        },
    )


class LongeCliEndToEnd(unittest.TestCase):
    def setUp(self):
        self.assertTrue((PREBUILT_HOST / "Longe.Host.dll").is_file(), "Build host/Longe.slnx first")
        self.assertTrue((PREBUILT_MIGRATE / "Longe.Migrate.dll").is_file(), "Build host/Longe.slnx first")

        self.sandbox = tempfile.TemporaryDirectory(prefix="longe-cli-e2e-")
        self.addCleanup(self.sandbox.cleanup)
        base = Path(self.sandbox.name)

        self.install_dir = base / "install"
        self.bin_dir = base / "bin"
        self.profile_home = base / "longe-host" / "development"
        self.backups_dir = base / "longe-host" / "backups"
        self.opened_log = base / "opened-urls.txt"
        self.port = pick_free_port()

        # Fake browser opener that records the launched URL without opening a real window.
        self.opener = base / "fake-open.sh"
        self.opener.write_text(
            f"#!/usr/bin/env bash\nprintf '%s\\n' \"$1\" >> '{self.opened_log}'\n",
            encoding="utf-8",
        )
        self.opener.chmod(0o700)

        # Create a minimal local bare git remote + working clone simulating xnoetic/longe main branch.
        self.remote_bare = base / "origin.git"
        self.seed_repo = base / "seed-repo"
        self.remote_bare.mkdir()
        git(self.remote_bare, "init", "--bare", "-b", "main")
        self.seed_repo.mkdir()
        git(self.seed_repo, "init", "-b", "main")
        git(self.seed_repo, "remote", "add", "origin", str(self.remote_bare))

        shutil.copytree(ROOT / "tools/longe", self.seed_repo / "tools/longe")
        (self.seed_repo / "contracts").mkdir(parents=True)
        shutil.copy2(ROOT / "contracts/errors.json", self.seed_repo / "contracts/errors.json")
        (self.seed_repo / "host/Longe.Host").mkdir(parents=True)
        shutil.copy2(ROOT / "host/Directory.Build.props", self.seed_repo / "host/Directory.Build.props")
        (self.seed_repo / "host/Longe.Host/Longe.Host.csproj").write_text("<Project />\n", encoding="utf-8")
        (self.seed_repo / "marker.txt").write_text("v1\n", encoding="utf-8")
        git(self.seed_repo, "add", ".")
        git(self.seed_repo, "commit", "-m", "v1 initial")
        git(self.seed_repo, "push", "-u", "origin", "main")
        self.rev_v1 = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=self.seed_repo, text=True).strip()

        self.env = {
            **os.environ,
            "LONGE_INSTALL_DIR": str(self.install_dir),
            "LONGE_BIN_DIR": str(self.bin_dir),
            "LONGE_DEV_HOME": str(self.profile_home),
            "LONGE_DEV_PORT": str(self.port),
            "LONGE_SERVICE_MODE": "direct",
            "LONGE_BROWSER_CMD": str(self.opener),
            "LONGE_PREBUILT_HOST_DIR": str(PREBUILT_HOST),
            "LONGE_PREBUILT_MIGRATE_DIR": str(PREBUILT_MIGRATE),
        }
        self.longe_bin = self.bin_dir / "longe"
        self.addCleanup(self.cleanup_service)

    def cleanup_service(self):
        if self.longe_bin.exists():
            subprocess.run(
                [str(self.longe_bin), "stop"],
                env=self.env,
                stdout=subprocess.DEVNULL,
                stderr=subprocess.DEVNULL,
                timeout=25,
            )

    def run_cli(self, *args, expected=0, use_installed=True):
        cmd = [str(self.longe_bin), *args] if use_installed else ["node", str(ROOT / "tools/longe/cli.mjs"), *args]
        p = subprocess.run(cmd, env=self.env, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=60)
        self.assertEqual(
            p.returncode,
            expected,
            f"{cmd} exited {p.returncode} != {expected}\nSTDOUT:\n{p.stdout}\nSTDERR:\n{p.stderr}",
        )
        # Never leak owner.key or one-time ticket to stdout/stderr.
        self.assertNotIn("#ticket=", p.stdout + p.stderr)
        key_file = self.profile_home / "owner.key"
        if key_file.is_file():
            self.assertNotIn(key_file.read_text(encoding="utf-8").strip(), p.stdout + p.stderr)
        return p

    def read_opened_urls(self):
        if not self.opened_log.exists():
            return []
        return [line for line in self.opened_log.read_text(encoding="utf-8").splitlines() if line.strip()]

    def push_new_commit(self, label):
        (self.seed_repo / "marker.txt").write_text(f"{label}\n", encoding="utf-8")
        git(self.seed_repo, "add", "marker.txt")
        git(self.seed_repo, "commit", "-m", label)
        git(self.seed_repo, "push", "origin", "main")
        return subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=self.seed_repo, text=True).strip()

    def status_json(self):
        return json.loads(self.run_cli("status", "--json").stdout)

    def test_install_open_without_restart_update_and_incompatibility_flows(self):
        # 1. Install from seed repo on fixed port and open Web UI.
        self.run_cli("install", "--from", str(self.seed_repo), "--port", str(self.port), use_installed=False)
        self.assertTrue(self.longe_bin.exists())
        st1 = self.status_json()
        self.assertTrue(st1["running"])
        self.assertEqual(st1["host"]["port"], self.port)
        self.assertEqual(st1["host"]["revision"], self.rev_v1)
        self.assertTrue(st1["compatibility"]["live"]["compatible"])
        inst1 = st1["host"]["instance"]
        urls = self.read_opened_urls()
        self.assertEqual(len(urls), 1)
        self.assertTrue(urls[0].startswith(f"http://127.0.0.1:{self.port}/apps?home#ticket="))

        # 2. Running `longe` re-opens Web UI WITHOUT restarting the service (same instance ID and fixed port).
        self.run_cli()
        st2 = self.status_json()
        self.assertEqual(st2["host"]["instance"], inst1)
        self.assertEqual(st2["host"]["port"], self.port)
        urls = self.read_opened_urls()
        self.assertEqual(len(urls), 2)
        self.assertTrue(urls[1].startswith(f"http://127.0.0.1:{self.port}/apps?home#ticket="))
        self.assertNotEqual(urls[0], urls[1])  # Fresh one-time ticket each time.

        # 3. Plant user assets/data in profile and reinstall: ZERO asset/data loss.
        sessions_dir = self.profile_home / "workbench-sessions-v1"
        sessions_dir.mkdir(mode=0o700, exist_ok=True)
        asset_file = sessions_dir / "user-asset.txt"
        asset_file.write_text("precious-user-session", encoding="utf-8")
        os.chmod(asset_file, 0o600)
        original_key = (self.profile_home / "owner.key").read_text(encoding="utf-8")

        self.run_cli("install", "--from", str(self.seed_repo), "--port", str(self.port), "--no-open")
        self.assertEqual(asset_file.read_text(encoding="utf-8"), "precious-user-session")
        self.assertEqual((self.profile_home / "owner.key").read_text(encoding="utf-8"), original_key)

        # 4. Push a new commit to origin/main and run `longe update`:
        # fetches main, restarts service, updates live revision, opens Web UI, preserves user data.
        rev_v2 = self.push_new_commit("v2 new feature")
        self.run_cli("update")
        st3 = self.status_json()
        self.assertTrue(st3["running"])
        self.assertEqual(st3["host"]["revision"], rev_v2)
        self.assertEqual(st3["host"]["port"], self.port)
        self.assertEqual(asset_file.read_text(encoding="utf-8"), "precious-user-session")
        self.assertEqual(len(self.read_opened_urls()), 3)
        inst_v2 = st3["host"]["instance"]

        # 5. Running `longe update` again when already at latest main does NOT restart the service.
        self.run_cli("update")
        st4 = self.status_json()
        self.assertEqual(st4["host"]["instance"], inst_v2)
        self.assertEqual(len(self.read_opened_urls()), 4)

        # 6. Simulate incompatibility (broken app identity -> Host diagnostic PARTIAL).
        bad_slot = self.profile_home / "applications" / ("a" * 64)
        bad_slot.mkdir(mode=0o700)
        bad_id = bad_slot / "identity.json"
        bad_id.write_text("{corrupt-identity", encoding="utf-8")
        os.chmod(bad_id, 0o600)

        rev_v3 = self.push_new_commit("v3 triggers compat check")

        # 6a. Non-interactive without flag MUST exit 10 and NOT touch user data.
        res_unresolved = self.run_cli("update", expected=10)
        self.assertIn("PARTIAL", res_unresolved.stderr)
        self.assertEqual(asset_file.read_text(encoding="utf-8"), "precious-user-session")

        # 6b. `--on-incompatible=rollback` restores previous release (v2) and leaves data untouched.
        self.run_cli("update", "--force", "--no-open", "--on-incompatible=rollback")
        st_rb = self.status_json()
        self.assertEqual(st_rb["host"]["revision"], rev_v2)
        self.assertEqual(asset_file.read_text(encoding="utf-8"), "precious-user-session")

        # 6c. `--on-incompatible=backup` moves old profile intact into backups/ and starts clean v3!
        self.run_cli("update", "--force", "--on-incompatible=backup")
        st_bkp = self.status_json()
        self.assertEqual(st_bkp["host"]["revision"], rev_v3)
        self.assertTrue(st_bkp["compatibility"]["live"]["compatible"])
        backups = [p for p in self.backups_dir.iterdir() if p.is_dir()]
        self.assertEqual(len(backups), 1)
        self.assertEqual(
            (backups[0] / "workbench-sessions-v1" / "user-asset.txt").read_text(encoding="utf-8"),
            "precious-user-session",
        )
        self.assertEqual(stat.S_IMODE(self.profile_home.stat().st_mode), 0o700)

        # 7. Simulate pre-start marker incompatibility and resolve with `--on-incompatible=clean`.
        self.run_cli("stop")
        (self.profile_home / ".longe-dev-v1").write_text("longe-dev-v999\n", encoding="utf-8")
        rev_v4 = self.push_new_commit("v4 clean incompatible")
        self.run_cli("update", "--on-incompatible=clean")
        st_clean = self.status_json()
        self.assertEqual(st_clean["host"]["revision"], rev_v4)
        self.assertTrue(st_clean["compatibility"]["live"]["compatible"])

        # 8. Stop service, then run bare `longe`: auto-starts service and opens Web UI.
        self.run_cli("stop")
        self.assertFalse(self.status_json()["running"])
        self.run_cli()
        st_resumed = self.status_json()
        self.assertTrue(st_resumed["running"])
        self.assertEqual(st_resumed["host"]["port"], self.port)

        # 9. Verify real HTTP health endpoint responds directly on the fixed port.
        conn = HTTPConnection("127.0.0.1", self.port, timeout=10)
        try:
            conn.request("GET", "/health/ready")
            resp = conn.getresponse()
            body = json.loads(resp.read().decode("utf-8"))
            self.assertEqual(resp.status, 200)
            self.assertTrue(body["ok"])
            self.assertEqual(body["revision"], rev_v4)
        finally:
            conn.close()

        # 10. Uninstall removes CLI entry while keeping user profile data intact.
        self.run_cli("uninstall")
        self.assertFalse(self.longe_bin.exists())
        self.assertTrue(self.profile_home.is_dir())


if __name__ == "__main__":
    unittest.main()
