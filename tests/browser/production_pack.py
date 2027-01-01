"""A-49, A-50, A-53. Pack from the real production management page, then restart."""
from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
import json
from pathlib import Path
import queue
import re
import shutil
import stat
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tests/host"))
from test_production_pipes import PipeSession, profile_path


def run_window(home: Path, folders: list[Path], fingerprint: str | None = None) -> str:
    profile = profile_path(home)
    public = profile / "author.spki"
    private = profile / "local-author.pk8"
    host = PipeSession(home, entry="apps" if fingerprint else "home")
    try:
        first = host.read_first_line(timeout=90)
        # As in the shell, only the picker reply crosses the native control pipe. No route mocks.
        # The launcher ticket goes directly to the browser over stdin, never argv or the log.
        with ThreadPoolExecutor(max_workers=1) as pool:
            browser = pool.submit(subprocess.run, ["node", "tests/browser/production-pack.mjs"],
                                  input=json.dumps({"port": first["port"], "ticket": first["ticket"],
                                                    "fingerprint": fingerprint}), cwd=ROOT,
                                  text=True, capture_output=True, timeout=120, check=False)
            picked = 0
            while not browser.done() and picked < len(folders):
                try:
                    request = host.wait_request(timeout=0.5)
                except queue.Empty:
                    continue
                if request["method"] != "picker.open" or request["params"]["prompt"] != "选择要打包的应用文件夹":
                    raise AssertionError("Unexpected control request during packing")
                if not fingerprint and picked <= 1 and (public.exists() or private.exists()):
                    raise AssertionError("Local key created before a folder passed admission")
                host.send_frame({"kind": "response", "id": request["id"], "ok": True,
                                 "result": {"folder": str(folders[picked])}})
                picked += 1
            result = browser.result()
        if result.returncode or result.stdout.strip() != "A-53 OK" or picked != len(folders):
            stage = next((line for line in result.stderr.splitlines() if re.fullmatch(r"Pack [a-z-]{1,48}", line)),
                         "browser launch or picker")
            raise RuntimeError(f"Production packing failed at {stage}")
        if not host.request("end-pack", "host.shutdown")["ok"] or host.proc.wait(timeout=20):
            raise RuntimeError("Production Host did not shut down")
    finally:
        host.cleanup()
    if not (profile / ".longe-profile-v1").is_file() or any((profile / name).exists() for name in
            (".longe-dev-v1", "owner.key", "endpoint.json", "developer-mode.json")):
        raise AssertionError("Packing did not preserve a separate production profile")
    if stat.S_IMODE(private.stat().st_mode) != 0o600:
        raise AssertionError("Packing key is not private")
    return sha256(public.read_bytes()).hexdigest()


def check_pack() -> None:
    with tempfile.TemporaryDirectory(prefix="longe-pack-ui-") as temp:
        home = Path(temp).resolve()
        notebook = shutil.copytree(ROOT / "tests/applications/notebook", home / "随记")
        invalid = shutil.copytree(notebook, home / "不兼容")
        manifest = invalid / "longe-plugin.json"
        manifest.write_text(json.dumps({**json.loads(manifest.read_text()), "contract": ">=9.0.0 <10.0.0"}))
        # A-143. The local publisher can sign a page with the reader's package ID,
        # but is not the registered publisher for pointer navigation in production.
        reader = shutil.copytree(notebook, home / "本机阅读样例")
        manifest = reader / "longe-plugin.json"
        manifest.write_text(json.dumps({**json.loads(manifest.read_text()),
                                       "packageId": "ai.dengxia.reader", "name": "本机阅读样例"}))
        # First a refusal, then a cancelled preview, then two confirmed installs.
        fingerprint = run_window(home, [invalid, notebook, notebook, reader])
        # Same folder, same version, different digest. The Host must offer a replacement
        # under the existing publisher, not a fresh install or an identical-package error.
        with (notebook / "note.html").open("a") as page:
            page.write("<!-- A-53 -->")
        if run_window(home, [notebook], fingerprint) != fingerprint:
            raise AssertionError("Production publisher changed across a restart")
    print("A-53 production pack, preview, confirm, restart, publisher and saved note verified")


if __name__ == "__main__":
    check_pack()
