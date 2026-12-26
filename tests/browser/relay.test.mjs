// R-4..R-7: exercise the distributed ES module with real Chromium SubtleCrypto and streams.
import assert from 'node:assert/strict'
import { readFileSync, existsSync } from 'node:fs'
import { createServer } from 'node:http'
import test from 'node:test'
import { chromium } from 'playwright-core'

test('A-5/A-7/A-8: browser relay orders frames, keeps controls separate and revokes once', async t => {
  const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
    '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/usr/bin/google-chrome',
    '/usr/bin/google-chrome-stable', '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(file => file && existsSync(file))
  assert.ok(chrome, 'A local Chrome installation is required')
  const module = readFileSync(new URL('../../web/relay-e2e.js', import.meta.url))
  const server = createServer((req, res) => {
    const script = req.url === '/relay-e2e.js'
    res.writeHead(script || req.url === '/' ? 200 : 404, {
      'Content-Type': script ? 'text/javascript' : 'text/html',
      'Content-Security-Policy': "default-src 'self'; connect-src 'none'"
    })
    res.end(script ? module : '<!DOCTYPE html><title>relay</title>')
  })
  await new Promise((resolve, reject) => server.on('error', reject).listen(0, '127.0.0.1', resolve))
  t.after(() => server.close())
  const origin = 'http://127.0.0.1:' + server.address().port
  const browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  t.after(() => browser.close())
  const page = await browser.newPage()
  await page.route('**/*', route => new URL(route.request().url()).origin === origin ? route.continue() : route.abort())
  await page.goto(origin)
  const result = await page.evaluate(async () => {
    const r = await import('/relay-e2e.js')
    const code = r.generatePairingCode()
    const a = await r.createInitiatorHandshake(code)
    const b = await r.createResponderHandshake(code)
    const { session: sender, okMessage } = await a.acceptResponderHello(await b.acceptInitiatorHello(a.createHello()))
    const receiver = await b.acceptInitiatorOk(okMessage)
    const frames = await Promise.all([
      sender.encrypt('芯'.repeat(4096)),
      r.encryptBusinessMessage(sender, { type: 'auth', token: 'synthetic', chunk: 'x'.repeat(4096) }),
      sender.encrypt('end')
    ])
    const decoded = await Promise.all(frames.map(frame => receiver.decrypt(frame)))
    const notice = await sender.createControlNotice(r.NOTICE_REVOKED)
    const seen = await Promise.allSettled([receiver.handleControlNotice(notice), receiver.handleControlNotice(notice)])
    return [decoded.map(x => [Number(x.sequence), x.controlAuth, x.compressed]),
      new TextDecoder().decode(decoded[0].payload).length, receiver.closeReason,
      seen.filter(x => x.status === 'fulfilled').length]
  })
  assert.deepEqual(result, [[[0, false, true], [1, true, false], [2, false, false]], 4096, 'revoked', 1])
})
