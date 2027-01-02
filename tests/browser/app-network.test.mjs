import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import http from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { begin, report } from './apps-harness.mjs'

// M15 #330 (R-77..R-81, A-122..A-128). Real Chromium E2E over the real Host, shell, sandboxed iframe,
// window.Longe.request bridge, install preview, detail view, upgrade widening reconfirm, and `./lg`.
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

function startMockServer() {
  return new Promise(resolve => {
    const requests = []
    const held = Promise.withResolvers()
    const server = http.createServer((req, res) => {
      const chunks = []
      req.on('data', c => chunks.push(c))
      req.on('end', () => {
        const body = Buffer.concat(chunks).toString('utf8')
        requests.push({ method: req.method, url: req.url, headers: { ...req.headers }, body })
        const url = new URL(req.url || '/', 'http://127.0.0.1')
        if (url.pathname === '/open/v1/hold') {
          // A-126. Keep this request in flight until the owner revokes this exact origin.
          held.resolve()
          return
        }
        if (url.pathname === '/open/v1/redirect') {
          res.writeHead(302, { Location: '/open/v1/books' })
          res.end()
          return
        }
        if (url.pathname === '/open/v1/books' || url.pathname === '/open/v2/items') {
          res.writeHead(200, {
            'Content-Type': 'application/json; charset=utf-8',
            'Set-Cookie': 'sid=browser-strip-me; HttpOnly',
            'X-Request-Id': 'e2e-req-1',
            'X-Private-Header': 'must-be-stripped'
          })
          res.end(JSON.stringify({
            ok: true,
            method: req.method,
            pathname: url.pathname,
            query: Object.fromEntries(url.searchParams.entries()),
            receivedCookie: req.headers.cookie || null,
            body
          }))
          return
        }
        res.writeHead(404, { 'Content-Type': 'application/json; charset=utf-8' })
        res.end(JSON.stringify({ error: 'not_found' }))
      })
    })
    server.listen(0, '127.0.0.1', () => {
      const { port } = server.address()
      resolve({
        port,
        origin: `http://127.0.0.1:${port}`,
        requests,
        inFlight: held.promise,
        close: () => new Promise(r => server.close(r))
      })
    })
  })
}

const appHtml = version => `<!doctype html>
<meta charset="utf-8">
<title>联网应用 ${version}</title>
<button id="ok">OK</button>
<button id="badPath">BAD_PATH</button>
<button id="undeclared">UNDECLARED</button>
<button id="redirect">REDIRECT</button>
<button id="badUrl">BAD_URL</button>
<button id="hold">HOLD</button>
<button id="postV2">POST_V2</button>
<pre id="out"></pre>
<script>
const out = document.getElementById('out')
async function run(dest, opts) {
  out.dataset.done = '0'
  try {
    const res = await window.Longe.request(dest, opts)
    out.textContent = JSON.stringify({ ok: true, res })
  } catch (err) {
    out.textContent = JSON.stringify({ ok: false, code: err.message, detail: err.detail || '' })
  }
  out.dataset.done = '1'
}
document.getElementById('ok').onclick = () => run('mock', { path: '/open/v1/books', query: { q: '素问' }, method: 'GET' })
document.getElementById('badPath').onclick = () => run('mock', { path: '/open/v1/../admin', method: 'GET' })
document.getElementById('undeclared').onclick = () => run('other', { path: '/open/v1/books', method: 'GET' })
document.getElementById('redirect').onclick = () => run('mock', { path: '/open/v1/redirect', method: 'GET' })
document.getElementById('badUrl').onclick = () => run('mock', { path: '/open/v1/books', url: 'https://evil.example' })
document.getElementById('hold').onclick = () => run('mock', { path: '/open/v1/hold', method: 'GET' })
document.getElementById('postV2').onclick = () => run('mock', { path: '/open/v2/items', method: 'POST', body: '{"v":2}' })
window.Longe.ready()
addEventListener('pointermove', () => { out.dataset.felt = '1' }, true)
</script>`

function packFolder(dir, name, manifest, html, env) {
  const stage = join(dir, 'stage-' + name)
  mkdirSync(stage, { recursive: true, mode: 0o700 })
  writeFileSync(join(stage, 'longe-plugin.json'), JSON.stringify(manifest, null, 2))
  writeFileSync(join(stage, manifest.entry), html)
  const outFile = join(dir, name + '.longe')
  execFileSync('./lg', ['pack', stage, outFile, '--write'], { cwd: root, env, encoding: 'utf8' })
  return outFile
}

// A-122, R-77. A redraw cannot erase the owner's edit or undo a completed change.
test('S-73 / a local address survives refresh, rejection and late queries', { timeout: 90000 }, async t => {
  const { page, context, run, env, errors } = await begin(t, { samples: false })
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage button[data-tab="apps"]').click()
  const box = page.locator('[data-setting-id="app-loopback"]')
  const input = box.getByRole('textbox', { name: '本机地址' })
  const allow = box.getByRole('button', { name: '允许' })
  const address = 'http://127.0.0.1:17399'
  const remove = box.getByRole('button', { name: '移除 ' + address })
  // Wait for the settings pane to have applied the response, not merely received it.
  async function redraw(trigger) {
    const previous = await page.locator('#settingsPack').elementHandle()
    await trigger()
    await page.waitForFunction(button => !button.isConnected, previous)
  }
  const refocus = () => redraw(() => page.evaluate(() => window.dispatchEvent(new Event('focus'))))
  await input.fill('http://127.0.0.1:')
  await input.evaluate(el => el.setSelectionRange(7, 16))
  await refocus()
  assert.equal(await input.inputValue(), 'http://127.0.0.1:')
  assert.deepEqual(await input.evaluate(el => [el.matches(':focus'), el.selectionStart, el.selectionEnd]), [true, 7, 16])

  // A-122. Delay only the page's receipt of the next real response. The harness remains
  // the sole router for both windows, including when reads and writes overlap.
  async function holdResponse(trigger) {
    const release = await page.evaluateHandle(() => {
      const original = window.fetch
      const held = Promise.withResolvers()
      window.fetch = async (...args) => {
        if (args[0] !== '/api/network/loopback') return original(...args)
        window.fetch = original
        const response = await original(...args)
        await held.promise
        return response
      }
      return held.resolve
    })
    await Promise.all([page.waitForResponse('**/api/network/loopback'), trigger()])
    return async () => {
      await release.evaluate(resume => resume())
      await release.dispose()
    }
  }
  const reject = await holdResponse(() => input.press('Enter'))
  await refocus()
  assert.ok(await input.isDisabled() && await allow.isDisabled())
  await reject()
  await box.getByRole('alert').waitFor()
  await refocus()
  assert.match(await box.getByRole('alert').innerText(), /端口/)
  assert.equal(await input.inputValue(), 'http://127.0.0.1:')
  assert.ok(await allow.isEnabled())
  await page.screenshot({ path: join(report, 'local-address-rejected.png') })

  // A change in another window starts a read. Deliver that snapshot after the local write.
  run('./lg', 'login', '--open', '--apps', '--write')
  const peer = await context.newPage()
  await peer.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await peer.locator('#openSettings').click()
  await peer.locator('#settingsPage button[data-tab="apps"]').click()
  const other = 'http://localhost:17398'
  const peerInput = peer.getByRole('textbox', { name: '本机地址' })
  const peerAdd = async () => { await peerInput.fill(other); await peerInput.press('Enter') }
  await input.fill(address)
  const beforeAdd = await holdResponse(peerAdd)
  await allow.click()
  await remove.waitFor()
  await redraw(beforeAdd)
  assert.ok(await remove.isVisible())
  assert.equal(await input.inputValue(), '')
  assert.ok(!await box.getByRole('alert').isVisible())
  await page.screenshot({ path: join(report, 'local-address-allowed.png') })
  const beforeRemove = await holdResponse(() => peer.getByRole('button', { name: '移除 ' + other }).click())
  await remove.click()
  await remove.waitFor({ state: 'detached' })
  await redraw(beforeRemove)
  assert.equal(await remove.count(), 0)

  // Reverse the order. Our reply, held after the Host applied the change, must not hide the peer's later edit.
  await input.fill(address)
  const afterAdd = await holdResponse(() => allow.click())
  await peerAdd()
  const otherRow = box.getByRole('button', { name: '移除 ' + other })
  await otherRow.waitFor()
  assert.ok(await input.isDisabled())
  await afterAdd()
  await box.locator('input:enabled').waitFor()
  assert.ok(await remove.isVisible() && await otherRow.isVisible())
  await page.setViewportSize({ width: 390, height: 844 })
  await box.screenshot({ path: join(report, 'local-address-narrow.png') })
  assert.deepEqual(errors, [])
})

test('M15 #330 / browser E2E: loopback allowlist, preview, window.Longe.request, detail, upgrade widening reconfirm, lg why request', { timeout: 120000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  const mock = await startMockServer()
  const dir = mkdtempSync(join(tmpdir(), 'longe-net-e2e-'))
  const env = {
    ...process.env,
    TMPDIR: dir,
    LONGE_DEV_HOME: join(dir, 'profile'),
    LONGE_TEST_FILE: join(dir, 'entry'),
    LONGE_DEV_PREBUILT: '1',
    PATH: dir + ':' + process.env.PATH
  }
  writeFileSync(join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n', { mode: 0o700 })
  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result

  let browser
  const pageErrors = []
  t.after(async () => {
    try { await browser?.close() }
    finally {
      try { run('bash', 'build/local.sh', 'down') } catch {}
      try { await mock.close() } catch {}
      rmSync(dir, { recursive: true, force: true })
    }
  })

  const { origin } = run('./desktop/应用管理.command')

  // Verify `./lg data seed network --write` works cleanly on the live dev profile.
  const seeded = run('./lg', 'data', 'seed', 'network', '--write')
  assert.equal(seeded.installed, 0)
  assert.ok(existsSync(seeded.packages.base.file))
  assert.ok(existsSync(seeded.packages.widenedUpgrade.file))
  assert.ok(existsSync(seeded.mockServer.script))
  t.after(() => rmSync(seeded.folder, { recursive: true, force: true }))

  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 860 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  ctx.setDefaultTimeout(15000)
  ctx.on('page', p => p.on('pageerror', e => pageErrors.push(e.message)))
  const page = await ctx.newPage()
  await page.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await page.locator('#library').waitFor()

  // 1. Add mock loopback origin via trusted UI (Settings -> 应用管理 -> 本机地址).
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage button[data-tab="apps"]').click()
  const lbInput = page.locator('[data-setting-id="app-loopback"] input.spLoopbackInput')
  await lbInput.waitFor()
  await lbInput.fill(mock.origin)
  await page.locator('[data-setting-id="app-loopback"] button', { hasText: '允许' }).click()
  await page.locator('[data-setting-id="app-loopback"] .relations', { hasText: mock.origin }).waitFor()
  await page.keyboard.press('Escape')

  // Pack v1.0.0 (GET /open/v1/) and widened v1.1.0 (GET/POST /open/v1/, /open/v2/).
  const pkgV1 = packFolder(dir, 'net-v1', {
    packageId: 'test.net.e2e',
    name: '联网测试应用',
    version: '1.0.0',
    kind: 'bundle',
    entry: 'app.html',
    contract: '>=1.0.0 <2.0.0',
    capabilities: ['data.read'],
    network: [{ id: 'mock', origin: mock.origin, paths: ['/open/v1/'], methods: ['GET'] }]
  }, appHtml('1.0.0'), env)

  const pkgV2 = packFolder(dir, 'net-v2', {
    packageId: 'test.net.e2e',
    name: '联网测试应用',
    version: '1.1.0',
    kind: 'bundle',
    entry: 'app.html',
    contract: '>=1.0.0 <2.0.0',
    capabilities: ['data.read'],
    network: [{ id: 'mock', origin: mock.origin, paths: ['/open/v1/', '/open/v2/'], methods: ['GET', 'POST'] }]
  }, appHtml('1.1.0'), env)

  // 2. Install preview shows declared destination origin, ID, path prefixes, methods & loopback tag.
  await page.locator('#file').setInputFiles(pkgV1)
  const modal = page.locator('#modal')
  await modal.waitFor()
  const previewText = await modal.innerText()
  assert.ok(previewText.includes('联网目的地'))
  assert.ok(previewText.includes(mock.origin))
  assert.ok(previewText.includes('/open/v1/'))
  assert.ok(previewText.includes('GET'))
  assert.ok(previewText.includes('本机地址'))
  await modal.getByRole('button', { name: '确认安装' }).click()
  await modal.waitFor({ state: 'hidden' })

  // 3. Open app detail modal -> verifies declared network destinations shown.
  await page.getByRole('button', { name: '管理联网测试应用' }).click()
  await modal.waitFor()
  const detailText = await modal.innerText()
  assert.ok(detailText.includes('1 个目的地'))
  assert.ok(detailText.includes('本机地址'))
  assert.ok(detailText.includes(mock.origin))
  assert.ok(detailText.includes('/open/v1/'))
  await page.locator('#dismiss').click()
  await modal.waitFor({ state: 'hidden' })

  // 4. Open app page and invoke window.Longe.request inside sandboxed iframe.
  await page.locator('#list .row', { hasText: '联网测试应用' }).getByRole('button', { name: '打开' }).click()
  const frame = page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
  const clickAndRead = async btnId => {
    // A frame that has just opened runs in its own process, and for a moment the browser still gives the pointer to the
    // window around it. A click then is lost, so wait until the page itself feels the pointer.
    for (let i = 0; i < 100 && !await frame.locator('#out[data-felt]').count(); i++) {
      await frame.locator('#' + btnId).hover()
      await page.waitForTimeout(50)
    }
    await frame.locator('#' + btnId).click()
    await frame.locator('#out[data-done="1"]').waitFor()
    return JSON.parse(await frame.locator('#out').innerText())
  }

  // Whitelisted GET + structured query -> 200 OK, Set-Cookie stripped, private header stripped.
  const okRes = await clickAndRead('ok')
  assert.equal(okRes.ok, true)
  assert.equal(okRes.res.status, 200)
  assert.equal(okRes.res.headers['set-cookie'], undefined)
  assert.equal(okRes.res.headers['x-private-header'], undefined)
  assert.equal(okRes.res.headers['x-request-id'], 'e2e-req-1')
  const bodyJson = JSON.parse(okRes.res.body)
  assert.equal(bodyJson.query.q, '素问')
  assert.equal(bodyJson.receivedCookie, null)

  // Traversal path refused.
  const badPathRes = await clickAndRead('badPath')
  assert.equal(badPathRes.ok, false)
  assert.equal(badPathRes.code, 'NETWORK_PATH_REFUSED')
  assert.ok(badPathRes.detail.length > 0)

  // Undeclared destination refused.
  const undeclRes = await clickAndRead('undeclared')
  assert.equal(undeclRes.ok, false)
  assert.equal(undeclRes.code, 'NETWORK_DESTINATION_UNDECLARED')

  // Redirect refused without following.
  const hitsBeforeRedir = mock.requests.length
  const redirRes = await clickAndRead('redirect')
  assert.equal(redirRes.ok, false)
  assert.equal(redirRes.code, 'NETWORK_REDIRECT_REFUSED')
  assert.equal(mock.requests.length, hitsBeforeRedir + 1)

  // Passing raw `url` rejected at bridge with BAD_INPUT.
  const badUrlRes = await clickAndRead('badUrl')
  assert.equal(badUrlRes.ok, false)
  assert.equal(badUrlRes.code, 'BAD_INPUT')

  // 5. Upgrade widening shows prominent reconfirm prompt; cancelling leaves v1.0.0 running!
  await page.locator('#barBrand').click()
  await page.locator('#library').waitFor()
  await page.locator('#file').setInputFiles(pkgV2)
  await modal.waitFor()
  const upgradeText = await modal.innerText()
  assert.ok(upgradeText.includes('联网范围变宽，需要重新确认'))
  assert.ok(upgradeText.includes('/open/v2/'))
  assert.ok(upgradeText.includes('POST'))
  const reconfirmBtn = modal.getByRole('button', { name: '重新确认并升级' })
  assert.ok(await reconfirmBtn.isVisible())

  // Cancel upgrade -> v1.0.0 stays running!
  await modal.getByRole('button', { name: '取消' }).click()
  await modal.waitFor({ state: 'hidden' })
  assert.ok((await page.locator('#list .row', { hasText: '联网测试应用' }).innerText()).includes('1.0.0'))

  // Re-select and confirm widened upgrade -> v1.1.0 active and POST /open/v2/items works!
  await page.locator('#file').setInputFiles([])
  await page.locator('#file').setInputFiles(pkgV2)
  await modal.waitFor()
  await modal.getByRole('button', { name: '重新确认并升级' }).click()
  await modal.waitFor({ state: 'hidden' })
  // The dialog closes before the upgrade settles; the row says when the new version is in place.
  const upgraded = page.locator('#list .row', { hasText: '联网测试应用' }).filter({ hasText: '1.1.0' })
  await upgraded.waitFor()

  await upgraded.getByRole('button', { name: '打开' }).click()
  // The stopped page of the old version is still in front until the new one takes its place.
  await page.locator('#surface .appPane[data-slot="main"]:not([hidden]):has(.pageWarning[hidden])').waitFor()
  const postRes = await clickAndRead('postV2')
  assert.equal(postRes.ok, true)
  assert.equal(postRes.res.status, 200)
  assert.equal(JSON.parse(postRes.res.body).method, 'POST')

  // A-126. Revoke the single address from the real settings page while a request is pending.
  await frame.locator('#hold').click()
  await Promise.race([mock.inFlight, new Promise((_, reject) => {
    setTimeout(() => reject(new Error('The pending request did not reach the local service')), 15000).unref()
  })])
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage button[data-tab="apps"]').click()
  const allowed = page.locator('[data-setting-id="app-loopback"] .relation', { hasText: mock.origin })
  await allowed.getByRole('button', { name: '移除 '+mock.origin, exact:true }).click()
  await allowed.waitFor({ state:'detached' })
  await page.keyboard.press('Escape')
  await frame.locator('#out[data-done="1"]').waitFor()
  const cancelled = JSON.parse(await frame.locator('#out').innerText())
  assert.deepEqual([cancelled.ok, cancelled.code], [false, 'NETWORK_CANCELLED'])
  const afterRevocation = mock.requests.length
  assert.equal((await clickAndRead('ok')).ok, false)
  assert.equal(mock.requests.length, afterRevocation)

  // 6. `./lg why request` against the live Host explains recent requests & refusals.
  const why = run('./lg', 'why', 'request', 'test.net.e2e')
  assert.equal(why.action, 'request')
  assert.ok(why.count >= 4)
  assert.ok(why.recent.some(r => r.code === 'NETWORK_PATH_REFUSED'))
  assert.ok(why.recent.some(r => r.code === 'NETWORK_REDIRECT_REFUSED'))
  assert.equal(pageErrors.length, 0, 'Unexpected page errors: ' + pageErrors.join('; '))
})
