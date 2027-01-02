// M18 (#429, D-141). Real Chromium (Google Chrome) verification for the zero-install remote browser
// workbench hosted on RemoteDaemonServer:
// - Opens browser pairing URI (#pair=...&hfp=...&tls=untrusted);
// - Verifies immediate #pair= fragment scrub via history.replaceState;
// - Verifies WebCrypto P-256 device key stored in IndexedDB with extractable === false (exportKey throws);
// - Verifies zero sessionToken persistence in localStorage, sessionStorage, document.cookie, or IndexedDB;
// - Verifies reload reconnects automatically via P-256 challenge-response without re-pairing;
// - Verifies Light & Dark themes at desktop (1120x860) and narrow mobile (390x844) with zero horizontal
//   overflow, zero console/page errors, and zero external requests.
// - Sends real messages through the page against a local model: streamed text, file approval, a question,
//   a dropped and then blocked WebSocket, a lost answer, the bridged workbench (Path A), and revocation.
import assert from 'node:assert/strict'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createRequire } from 'node:module'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { dirname, join, resolve } from 'node:path'
import { execFileSync, spawnSync } from 'node:child_process'
import { test } from 'node:test'
import { root } from '../../tools/lg/client.mjs'

function loadPlaywright() {
  const candidates = [join(root, 'tests/browser/package.json')]
  if (process.env.LONGE_PLAYWRIGHT_PACKAGE) candidates.push(process.env.LONGE_PLAYWRIGHT_PACKAGE)
  try {
    const commonGit = execFileSync('git', ['rev-parse', '--git-common-dir'], { cwd: root, encoding: 'utf8' }).trim()
    candidates.push(join(dirname(resolve(root, commonGit)), 'tests/browser/package.json'))
  } catch { /* ignore */ }
  for (const pkg of candidates) {
    if (!existsSync(pkg)) continue
    try { return createRequire(pkg)('playwright-core') } catch { /* ignore */ }
  }
  throw new Error('playwright-core not found; install in tests/browser first')
}

const { chromium } = loadPlaywright()

const chrome = [
  process.env.CHROME_BIN,
  process.env.CHROME_PATH,
  process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome',
  '/usr/bin/google-chrome-stable',
  '/usr/bin/chromium',
  '/usr/bin/chromium-browser',
].find(p => p && existsSync(p))

/** An OpenAI-compatible model on loopback. What it does depends on the last thing the user said. */
async function startModel() {
  const state = { turns: 0, hold: null }
  const server = createServer(async (req, res) => {
    let raw = ''
    for await (const chunk of req) raw += chunk
    if (!req.url.endsWith('/chat/completions')) { res.writeHead(404); return res.end('{}') }
    const body = JSON.parse(raw)
    res.writeHead(200, { 'Content-Type': 'text/event-stream' })
    const send = (delta, finish = null) => res.write(`data: ${JSON.stringify({
      id: 'c', object: 'chat.completion.chunk', model: body.model, choices: [{ index: 0, delta, finish_reason: finish }],
    })}\n\n`)
    const finish = reason => {
      send({}, reason)
      res.write(`data: ${JSON.stringify({ id: 'c', choices: [], usage: { prompt_tokens: 10, completion_tokens: 5, total_tokens: 15 } })}\n\n`)
      res.end('data: [DONE]\n\n')
    }
    const last = body.messages.at(-1)
    const said = JSON.stringify(last.content || '')
    if (!body.tools?.length) { send({ content: '标题' }); return finish('stop') }
    state.turns++
    const call = (name, args) => {
      send({ tool_calls: [{ index: 0, id: 'call_' + state.turns, type: 'function', function: { name, arguments: JSON.stringify(args) } }] })
      finish('tool_calls')
    }
    if (last.role === 'user' && said.includes('写一个文件')) return call('write_file', { path: said.includes('桥接') ? 'bridge.txt' : 'note.txt', content: '来自远程的内容\n' })
    if (last.role === 'user' && said.includes('问我')) return call('ask_user', { questions: [{ question: '选哪种颜色？', options: [{ label: '青' }, { label: '朱' }] }] })
    send({ content: '第一段，' })
    await new Promise(resolve => { state.hold = resolve; if (!said.includes('慢慢说')) resolve() })
    send({ content: last.role === 'tool' ? '工具已完成。' : '第二段。' })
    finish('stop')
  })
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  return { state, url: `http://127.0.0.1:${server.address().port}/v1`, close: () => { server.closeAllConnections(); server.close() } }
}

test('M18 (#429): Real Chrome zero-install remote workbench pairing, non-extractable key, reload reconnect & responsive UI', async t => {
  assert.ok(chrome, 'A local Chrome/Chromium installation is required')
  const dir = mkdtempSync(join(tmpdir(), 'longe-m18-browser-'))
  const profileHome = join(dir, 'home')
  const projDir = join(dir, 'sample-proj')
  const ticketFile = join(dir, 'ticket')
  const opener = join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open')
  mkdirSync(projDir, { recursive: true })
  writeFileSync(join(projDir, 'README.md'), '# Sample Remote Project\n')
  writeFileSync(opener, '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener, 0o700)

  const env = {
    ...process.env,
    LONGE_DEV_HOME: profileHome,
    LONGE_DEV_PREBUILT: '1',
    LONGE_DEV_MEMORY_VAULT: '1',
    LONGE_TEST_FILE: ticketFile,
    PATH: dir + ':' + process.env.PATH,
  }
  const runCmd = (...args) => {
    const proc = spawnSync(args[0], args.slice(1), {
      cwd: root, env, encoding: 'utf8', timeout: 60000,
    })
    assert.equal(proc.status, 0, `${args.join(' ')} failed:\n${proc.stdout}\n${proc.stderr}`)
    return proc.stdout
  }

  let running = false
  let browser = null
  const model = await startModel()
  t.after(async () => {
    try { if (browser) await browser.close() } catch { /* ignore */ }
    if (running) {
      try { runCmd('bash', 'build/local.sh', 'down') } catch { /* ignore */ }
    }
    model.close()
    rmSync(dir, { recursive: true, force: true })
  })

  // Launch Host via standard desktop launcher so bundled Agent Workbench is prepared & active
  // A profile that already holds data is not a first run, and the workbench reads its models only when it
  // starts, so the first run ends before the model is added
  runCmd('./desktop/Longe.command')
  runCmd('bash', 'build/local.sh', 'down')
  mkdirSync(join(profileHome, 'model-providers-v1'), { recursive: true, mode: 0o700 })
  writeFileSync(join(profileHome, 'model-providers-v1', 'providers.json'), JSON.stringify({
    version: 2,
    providers: { local: { kind: 'openai-compatible', baseURL: model.url, models: [{ id: 'test-model', contextWindow: 200000, maxTokens: 8000 }] } },
    default: { provider: 'local', model: 'test-model' },
  }), { mode: 0o600 })
  const launchOut = JSON.parse(runCmd('./desktop/Longe.command')).result
  running = true
  const localOrigin = launchOut.origin
  const localLaunchUrl = readFileSync(ticketFile, 'utf8').trim()

  browser = await chromium.launch({
    executablePath: chrome,
    headless: true,
    args: ['--disable-background-networking'],
  })

  // Open local Host UI once to trigger bundled workbench install/activation and verify new M18 settings panels
  const localCtx = await browser.newContext({ locale: 'zh-CN', viewport: { width: 1120, height: 860 } })
  localCtx.setDefaultTimeout(20000)
  const localPage = await localCtx.newPage()
  await localPage.goto(localLaunchUrl)
  await localPage.locator('#layout:not([hidden])').waitFor()
  // Wait for bundled Agent Workbench iframe to finish activating if auto-prepared
  await localPage.locator('#surface iframe').first().waitFor({ state: 'attached', timeout: 15000 }).catch(() => {})

  // Verify M18 panels render cleanly in Settings -> 应用管理
  await localPage.locator('#openSettings').click()
  await localPage.locator('#settingsPage').waitFor({ state: 'visible' })
  if (await localPage.locator('#settingsPage .spMobileNavBtn').isVisible()) {
    await localPage.locator('#settingsPage .spMobileNavBtn').click()
  }
  await localPage.locator('#settingsTab-apps').click()
  await localPage.locator('[data-setting-id="remote-hosts-switcher"]').waitFor({ state: 'visible' })
  await localPage.locator('[data-setting-id="remote-daemon-toggle"]').waitFor({ state: 'visible' })

  // Exchange local UI session via owner.key -> /api/ticket -> /api/session
  const ownerKey = readFileSync(join(profileHome, 'owner.key'), 'utf8').trim()

  const ticketRes = await fetch(`${localOrigin}/api/ticket`, {
    method: 'POST',
    headers: {
      Authorization: `Bearer ${ownerKey}`,
      'X-Longe-Client': 'lg',
      'Content-Type': 'application/json',
    },
    body: '{}',
  })
  assert.equal(ticketRes.status, 200)
  const { ticket } = await ticketRes.json()

  const sessRes = await fetch(`${localOrigin}/api/session`, {
    method: 'POST',
    headers: {
      'X-Longe-Client': 'ui',
      Origin: localOrigin,
      'Content-Type': 'application/json',
    },
    body: JSON.stringify({ ticket }),
  })
  assert.equal(sessRes.status, 200)
  const { session } = await sessRes.json()

  const uiApi = async (path, body = null) => {
    const res = await fetch(`${localOrigin}${path}`, {
      method: body === null ? 'GET' : 'POST',
      headers: {
        Authorization: `Bearer ${session}`,
        'X-Longe-Client': 'ui',
        Origin: localOrigin,
        ...(body !== null ? { 'Content-Type': 'application/json' } : {}),
      },
      body: body !== null ? JSON.stringify(body) : undefined,
    })
    const text = await res.text()
    assert.equal(res.status, 200, `${path} -> ${res.status}: ${text}`)
    return JSON.parse(text)
  }

  // Authorize a project and enable RemoteDaemonServer with untrusted browser mode on ephemeral loopback port
  await uiApi('/api/projects', { path: projDir })
  const daemonStatus = await uiApi('/api/daemon/enable', {
    confirmed: true,
    hostName: 'BrowserTestHost',
    listenAddress: '127.0.0.1:0',
    browserUntrustedEnabled: true,
  })
  assert.equal(daemonStatus.enabled, true)
  assert.ok(daemonStatus.boundPort > 0)

  const pairTicket = await uiApi('/api/daemon/pair', {
    role: 'operator',
    maxMode: 'ask',
    browser: true,
  })
  assert.ok(pairTicket.browserUri, 'Expected browserUri for Path C untrusted browser pairing')
  assert.match(pairTicket.browserUri, /^https:\/\/127\.0\.0\.1:\d+\/#pair=/)
  const remoteOrigin = new URL(pairTicket.browserUri).origin

  const context = await browser.newContext({
    locale: 'zh-CN',
    viewport: { width: 1120, height: 860 },
    ignoreHTTPSErrors: true, // Simulates user manually accepting self-signed cert in Path C
  })
  context.setDefaultTimeout(15000)

  const pageErrors = []
  const consoleErrors = []
  const outsideRequests = []
  await context.route('**/*', route => {
    const u = new URL(route.request().url())
    if (u.origin === remoteOrigin) return route.continue()
    outsideRequests.push(u.href)
    return route.abort()
  })

  const page = await context.newPage()
  page.on('pageerror', e => pageErrors.push(`${e.name}: ${e.message}`))
  page.on('console', msg => {
    if (msg.type() === 'error') consoleErrors.push(msg.text())
  })

  // 1) Open pairing URL -> automatic WebCrypto pairing, fragment scrub, and boot into ready workbench
  await page.goto(pairTicket.browserUri)
  try {
    await page.waitForFunction(() => window.__longeRemoteClient?.getPhase() === 'ready', null, { timeout: 15000 })
  } catch (err) {
    const diag = await page.evaluate(() => ({
      phase: window.__longeRemoteClient?.getPhase(),
      heading: document.getElementById('gateHeading')?.textContent,
      desc: document.getElementById('gateDesc')?.textContent,
      alert: document.getElementById('gateAlert')?.textContent,
      hash: window.location.hash,
    })).catch(() => null)
    throw new Error(`Browser failed to reach ready state: ${JSON.stringify({ diag, pageErrors, consoleErrors, outsideRequests })}`)
  }

  // 2) Verify #pair= fragment was scrubbed immediately
  const currentHash = await page.evaluate(() => window.location.hash)
  assert.equal(currentHash, '', '#pair= fragment must be scrubbed immediately via history.replaceState')

  // 3) Verify Path C untrusted warning banner displays hfp and role badge shows operator + ask
  assert.equal(await page.locator('#untrustedBanner').isVisible(), true)
  assert.match(await page.locator('#untrustedHfp').textContent(), new RegExp(pairTicket.hfp))
  assert.match(await page.locator('#hostTitle').textContent(), /BrowserTestHost/)
  assert.match(await page.locator('#roleBadge').textContent(), /操作者/)

  // 4) Verify non-extractable CryptoKey in IndexedDB & ZERO token persistence in Web Storage / Cookies
  const cryptoAudit = await page.evaluate(async () => {
    const storageCheck = {
      localStorageLen: localStorage.length,
      sessionStorageLen: sessionStorage.length,
      cookieLen: document.cookie.length,
    }
    const db = await new Promise((resolve, reject) => {
      const req = indexedDB.open('longe-remote-v1', 1)
      req.onsuccess = () => resolve(req.result)
      req.onerror = () => reject(req.error)
    })
    const rec = await new Promise((resolve, reject) => {
      const tx = db.transaction('hosts', 'readonly')
      const r = tx.objectStore('hosts').get(window.location.origin.toLowerCase())
      r.onsuccess = () => resolve(r.result)
      r.onerror = () => reject(r.error)
    })
    db.close()
    let exportThrew = false
    try {
      await crypto.subtle.exportKey('pkcs8', rec.privateKey)
    } catch {
      exportThrew = true
    }
    return {
      ...storageCheck,
      hasPrivateKey: rec?.privateKey instanceof CryptoKey,
      extractable: rec?.privateKey?.extractable,
      exportThrew,
      hasSessionTokenInIdb: 'sessionToken' in (rec || {}),
    }
  })
  assert.equal(cryptoAudit.localStorageLen, 0)
  assert.equal(cryptoAudit.sessionStorageLen, 0)
  assert.equal(cryptoAudit.cookieLen, 0)
  assert.equal(cryptoAudit.hasPrivateKey, true)
  assert.equal(cryptoAudit.extractable, false, 'Device privateKey MUST be extractable: false')
  assert.equal(cryptoAudit.exportThrew, true, 'Exporting non-extractable privateKey MUST throw')
  assert.equal(cryptoAudit.hasSessionTokenInIdb, false, 'sessionToken must never be persisted to IndexedDB')

  // 5) Verify authorized project appears and operator can create a remote session
  await page.locator('#projectList .rwListItem').first().waitFor({ state: 'visible' })
  await page.locator('#newSessionBtn').click()
  await page.locator('#sessionList .rwListItem').first().waitFor({ state: 'visible' })

  // 6) Reload bare origin (without #pair=) -> automatic P-256 challenge-response reconnect without re-pairing!
  await page.goto(remoteOrigin + '/')
  await page.waitForFunction(() => window.__longeRemoteClient?.getPhase() === 'ready', null, { timeout: 15000 })
  assert.match(await page.locator('#hostTitle').textContent(), /BrowserTestHost/)

  // 6b) Talk to the workbench for real: streamed text, then the finished answer exactly once
  const waitText = (pg, text, timeout = 20000) => pg.locator('#transcript').getByText(text).first().waitFor({ timeout })
  const say = async (pg, text) => {
    await pg.locator('#promptInput').fill(text)
    await pg.locator('#promptInput').press('Control+Enter')
  }
  await page.waitForFunction(() => window.__longeRemoteClient.getTransport() === 'ws')
  for (const id of ['#stopTurnBtn', '#steerBtn']) assert.equal(await page.locator(id).isVisible(), false)
  const sendBox = await page.locator('#sendBtn').boundingBox()
  assert.ok(sendBox.y + sendBox.height <= page.viewportSize().height, 'the composer must stay on screen')
  await say(page, '慢慢说一句')
  await page.locator('#liveMessage').getByText('第一段，').waitFor()
  assert.equal(await page.locator('#stopTurnBtn').isVisible(), true)
  model.state.hold()
  await waitText(page, '第一段，第二段。')
  await page.locator('#liveMessage').waitFor({ state: 'detached' })
  assert.equal(await page.locator('#transcript .rwMsg.assistant').count(), 1)
  assert.equal(await page.locator('#transcript .rwMsg.user').count(), 1)
  assert.equal(await page.locator('#promptInput').inputValue(), '')

  // 6c) A file write waits for approval, shows its content, and happens only after it is approved
  await page.locator('#sendBtn').waitFor()
  await say(page, '写一个文件')
  const card = page.locator('#approvalHost .rwApprovalCard')
  await card.waitFor()
  assert.match(await card.textContent(), /note\.txt/)
  assert.match(await card.textContent(), /来自远程的内容/)
  assert.equal(existsSync(join(projDir, 'note.txt')), false)
  await card.getByRole('button', { name: '批准' }).click()
  await waitText(page, '工具已完成。')
  assert.equal(readFileSync(join(projDir, 'note.txt'), 'utf8'), '来自远程的内容\n')
  await card.waitFor({ state: 'detached' })

  // 6d) A question from the agent can be answered here
  await page.locator('#sendBtn').waitFor()
  await say(page, '问我一个问题')
  await page.locator('#askHost').getByText('选哪种颜色？').waitFor()
  await page.locator('#askHost').getByLabel('青').check()
  await page.locator('#askHost').getByRole('button', { name: '提交回答' }).click()
  await page.locator('#askHost form').waitFor({ state: 'detached' })
  await page.locator('#sendBtn').waitFor()

  // 7) Verify Light & Dark themes at desktop (1120px) and narrow mobile (390px) with zero horizontal overflow
  for (const vp of [{ width: 1120, height: 860 }, { width: 390, height: 844 }]) {
    await page.setViewportSize(vp)
    for (const theme of ['light', 'dark']) {
      const wantDark = theme === 'dark'
      const isDark = await page.evaluate(() => document.documentElement.dataset.theme === 'dark')
      if (isDark !== wantDark) await page.locator('#themeBtn').click()
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)
      assert.ok(overflow <= 1, `Horizontal overflow at ${vp.width}px ${theme}: ${overflow}px`)
    }
  }

  assert.deepEqual(consoleErrors, [], `Console errors: ${consoleErrors.join('; ')}`)
  await page.setViewportSize({ width: 1120, height: 860 })

  // 8) A dropped WebSocket comes back, and a blocked one falls back to the HTTPS stream
  let socket = null
  let block = false
  await page.routeWebSocket(/\/remote\/v1\/stream$/, ws => {
    if (block) return ws.close()
    socket = ws
    ws.connectToServer()
  })
  await page.goto(remoteOrigin + '/')
  await page.waitForFunction(() => window.__longeRemoteClient?.getTransport() === 'ws')
  await say(page, '慢慢说第二句')
  await page.locator('#liveMessage').getByText('第一段，').waitFor()
  const dropped = socket
  await dropped.close()
  await page.waitForFunction(() => window.__longeRemoteClient?.getTransport() === 'ws')
  assert.notEqual(socket, dropped)
  await page.locator('#liveMessage').getByText('第一段，').waitFor()
  model.state.hold()
  await page.locator('#liveMessage').waitFor({ state: 'detached' })
  block = true
  await socket.close()
  await page.waitForFunction(() => window.__longeRemoteClient?.getTransport() === 'ndjson')
  await page.locator('#sendBtn').waitFor()
  await say(page, '慢慢说第三句')
  await page.locator('#liveMessage').getByText('第一段，').waitFor()
  model.state.hold()
  await page.locator('#liveMessage').waitFor({ state: 'detached' })

  // 9) The host accepts a message but its answer is lost: the page asks about it and never sends it twice
  await page.locator('#sendBtn').waitFor()
  const before = model.state.turns
  await page.route('**/remote/v1/workbench/command', async route => {
    if (!route.request().postData().includes('"submit"')) return route.fallback()
    await route.fetch()
    await route.abort()
  })
  await say(page, '只应执行一次')
  await page.locator('#outcomeBanner').waitFor({ state: 'visible' })
  assert.equal(await page.locator('#promptInput').inputValue(), '只应执行一次')
  await page.unroute('**/remote/v1/workbench/command')
  await page.locator('#reconcileBtn').click()
  await page.locator('#outcomeBanner').waitFor({ state: 'hidden' })
  await page.locator('#sendBtn').waitFor()
  assert.equal(await page.locator('#transcript .rwMsg.user').getByText('只应执行一次').count(), 1)
  assert.equal(model.state.turns, before + 1)

  // 10) Path A: this Host's own page opens the paired host's workbench and lends it its session
  const bridged = await uiApi('/api/daemon/pair', { role: 'operator', maxMode: 'ask' })
  await uiApi('/api/remote-bridge/pair', { uri: bridged.uri, deviceName: '桥接设备' })
  await localPage.reload()
  await localPage.locator('#openSettings').click()
  await localPage.locator('#settingsTab-apps').click()
  const pairedNotice = localPage.getByText('设备「桥接设备」已配对（操作者，上限「逐次确认」）。')
  await pairedNotice.waitFor()
  await localPage.locator('[class*="ow"]').filter({ has: pairedNotice }).getByRole('button', { name: '知道了' }).last().click()
  await pairedNotice.waitFor({ state: 'detached' })
  const popup = localPage.waitForEvent('popup')
  await localPage.getByRole('button', { name: '打开工作台' }).click()
  const bridgePage = await popup
  bridgePage.on('pageerror', e => pageErrors.push(`bridge ${e.name}: ${e.message}`))
  for (const reload of [false, true]) {
    if (reload) await bridgePage.reload()
    await bridgePage.waitForFunction(() => window.__longeRemoteClient?.getPhase() === 'ready')
  }
  await bridgePage.locator('#newSessionBtn').click()
  await bridgePage.waitForFunction(() => window.__longeRemoteClient?.getTransport() === 'ndjson')
  await bridgePage.locator('#transcript').getByText('还没有消息').waitFor()
  await say(bridgePage, '桥接写一个文件')
  const bridgeCard = bridgePage.locator('#approvalHost .rwApprovalCard')
  await bridgeCard.waitFor()
  await bridgeCard.getByRole('button', { name: '拒绝' }).click()
  await bridgeCard.waitFor({ state: 'detached' })
  assert.equal(existsSync(join(projDir, 'bridge.txt')), false)

  // 11) Revoking in the local settings, through its dialog, ends the browser at once and for good
  const devices = (await uiApi('/api/daemon')).devices
  const browserDevice = devices.find(d => d.deviceName !== '桥接设备')
  assert.ok(browserDevice?.deviceName)
  await localPage.bringToFront()
  await localPage.locator('.uiRow, .spRow, [class*="ow"]').filter({ hasText: browserDevice.deviceName })
    .getByRole('button', { name: '吊销', exact: true }).last().click()
  await localPage.locator('#modal').getByRole('button', { name: '吊销', exact: true }).click()
  await page.waitForFunction(() => window.__longeRemoteClient?.getPhase() === 'revoked')
  assert.match(await page.locator('#gateHeading').textContent(), /已被主机吊销/)
  assert.equal(await page.locator('#workbenchView').isVisible(), false)

  assert.deepEqual(outsideRequests, [], `Unexpected external requests: ${outsideRequests.join(', ')}`)
  assert.deepEqual(pageErrors, [], `Page errors: ${pageErrors.join('; ')}`)
})
