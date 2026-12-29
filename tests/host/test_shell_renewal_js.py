"""Static and behavioral contract checks for M12 P1 macOS shell security boundaries and
proactive WebSocket/session renewal (`web/wiring.js`, `web/terminal.js`, `desktop/macos/`).
"""
from __future__ import annotations

from pathlib import Path
import plistlib
import subprocess
import unittest


ROOT = Path(__file__).resolve().parents[2]


class ShellContractsAndRenewalTests(unittest.TestCase):
    def test_info_plist_and_zero_jit_entitlements(self):
        info_path = ROOT / "desktop/macos/Sources/LongeShell/Info.plist"
        with info_path.open("rb") as f:
            info = plistlib.load(f)
        self.assertEqual(info["CFBundleIdentifier"], "ai.longe.desktop")
        self.assertEqual(info["LSMinimumSystemVersion"], "14.0")
        for key in (
            "NSDesktopFolderUsageDescription",
            "NSDocumentsFolderUsageDescription",
            "NSDownloadsFolderUsageDescription",
        ):
            self.assertIn(key, info)

        ent_path = ROOT / "desktop/macos/Sources/LongeShell/LongeShell.entitlements"
        with ent_path.open("rb") as f:
            ent = plistlib.load(f)
        self.assertEqual(ent, {}, "Shell executable MUST carry zero JIT entitlements (D-76 / §5.2)")

    def test_wiring_renew_session_rotates_token_without_401(self):
        script = r"""
import assert from 'node:assert/strict'
import { createWiring } from './web/wiring.js'

const sockets = []
class FakeSocket {
  constructor(url) {
    this.url = url
    this.readyState = 1
    this.sent = []
    sockets.push(this)
    queueMicrotask(() => this.onopen?.())
  }
  send(data) {
    const msg = JSON.parse(data)
    this.sent.push(msg)
    if (msg.op === 'hello') {
      queueMicrotask(() => this.onmessage?.({ data: JSON.stringify({ kind: 'hello' }) }))
    }
  }
  close() { this.closed = true }
}

let token = 'a'.repeat(64)
const wiring = createWiring({
  session: () => token,
  ended: () => false,
  address: 'ws://127.0.0.1:54321/api/wiring/follow',
  open: url => new FakeSocket(url)
})
const page = wiring.attend({ key: 'k', generation: 1, token: 't' }, () => {})
await new Promise(r => setTimeout(r, 20))
assert.equal(sockets.length, 1)
assert.equal(sockets[0].sent[0].session, 'a'.repeat(64))

// A sent call cannot be answered on the closed connection, so it must settle.
const sent = page.call('longe.test@1', 'read')
const settled = sent.then(() => 'answered', error => error.code)

// Proactive renewal swaps onto token2 cleanly with re-announced attend and zero errors.
token = 'b'.repeat(64)
wiring.renewSession()
await new Promise(r => setTimeout(r, 20))
assert.equal(sockets.length, 2)
assert.equal(sockets[0].closed, true)
assert.equal(sockets[1].sent[0].op, 'hello')
assert.equal(sockets[1].sent[0].session, 'b'.repeat(64))
assert.equal(sockets[1].sent[1].op, 'attend')
assert.equal(await Promise.race([settled, new Promise(r => setTimeout(r, 200, 'hung'))]), 'OFFLINE')

// A call made before the new connection is ready is still sent once.
wiring.renewSession()
const queued = page.call('longe.test@1', 'read')
queued.catch(() => {})
wiring.renewSession()
await new Promise(r => setTimeout(r, 20))
assert.equal(sockets.at(-1).sent.filter(message => message.op === 'call').length, 1)
page.leave()
"""
        proc = subprocess.run(
            ["node", "--input-type=module", "-e", script],
            cwd=ROOT,
            capture_output=True,
            text=True,
            timeout=15,
        )
        self.assertEqual(proc.returncode, 0, proc.stderr + proc.stdout)

    def test_web_modules_parse_cleanly(self):
        for rel in ("web/shell.js", "web/wiring.js", "web/terminal.js"):
            proc = subprocess.run(["node", "--check", rel], cwd=ROOT, capture_output=True, text=True, timeout=10)
            self.assertEqual(proc.returncode, 0, f"{rel}: {proc.stderr}")


if __name__ == "__main__":
    unittest.main()
