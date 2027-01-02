// R-73..R-76 / S-70..S-72 (D-104, #247). Verify Personal Remote Access settings UI on the real
// prebuilt Host in both Light and Dark themes at desktop (1120px) and narrow (390px) viewports.
import assert from 'node:assert/strict'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawn, spawnSync } from 'node:child_process'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { once } from 'node:events'
import { createInterface } from 'node:readline'
import { createHash } from 'node:crypto'
import * as relay from '../../web/relay-e2e.js'
import { root } from '../../tools/lg/client.mjs'

async function loopback(t) {
  const child = spawn('dotnet', [join(root, 'tests/Longe.WiringFixture/bin/Debug/net10.0/Longe.WiringFixture.dll'),
    '--test-relay'], { stdio: ['pipe', 'pipe', 'inherit'] })
  const lines = createInterface({ input: child.stdout })
  t.after(async () => {
    if (child.exitCode === null && !child.signalCode) {
      const ended = once(child, 'exit')
      child.stdin.end('stop\n')
      await ended
    }
  })
  const [address] = await once(lines, 'line', { signal: AbortSignal.timeout(10000) })
  assert.match(address, /^ws:\/\/127\.0\.0\.1:\d+\/relay$/)
  return address
}

async function pairPeer(t, address, frag) {
  const code = relay.parsePairingFragment(frag)
  const routingToken = await relay.deriveRoutingTokenHex(code)
  const socket = new WebSocket(address + '?role=initiator&routingToken=' + routingToken)
  t.after(() => socket.close())
  const queued = []
  let resolveNext
  socket.addEventListener('message', e => {
    const frame = JSON.parse(e.data)
    assert.equal(frame.routingToken, routingToken)
    const bytes = Buffer.from(frame.frame, 'base64')
    if (resolveNext) { const deliver = resolveNext; resolveNext = null; deliver(bytes) }
    else queued.push(bytes)
  })
  await once(socket, 'open', { signal: AbortSignal.timeout(8000) })
  const send = bytes => socket.send(JSON.stringify({ routingToken, frame: Buffer.from(bytes).toString('base64') }))
  const read = async () => {
    if (queued.length) return queued.shift()
    return new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error('中继未按期返回测试帧')), 8000)
      resolveNext = bytes => { clearTimeout(timer); resolve(bytes) }
    })
  }
  const start = await relay.createInitiatorHandshake(code)
  send(start.createHello())
  const { session, okMessage } = await start.acceptResponderHello(await read())
  send(okMessage)
  send(await relay.encryptAuthMessage(session, { type:'auth', deviceName:'旅途中的平板' }))
  const auth = relay.decodeTunnelMessage((await session.decrypt(await read())).payload)
  assert.equal(auth.type, 'auth_ok')
  const text = JSON.stringify({ targetVersion:'v12', text:'仅供本次授权核对' })
  const hash = createHash('sha256').update(text).digest('hex')
  const request = async card => {
    send(await relay.encryptBusinessMessage(session, {
      type:'http_req', id:'review', method:'POST', path:'/api/remote/write',
      headers: card ? { 'X-Longe-Confirmation': card } : {},
      bodyBase64: Buffer.from(text).toString('base64')
    }))
    const result = relay.decodeTunnelMessage((await session.decrypt(await read())).payload)
    return { status:result.status, body:JSON.parse(Buffer.from(result.bodyBase64,'base64').toString()) }
  }
  return { request, hash, async revoked() {
    await session.handleControlNotice(await read())
    assert.equal(session.closeReason, 'revoked')
  } }
}

const report = join(root, 'artifacts/verification')
const chrome = [
  process.env.CHROME_BIN,
  process.env.CHROME_PATH,
  process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome',
  '/usr/bin/google-chrome-stable',
  '/usr/bin/chromium',
  '/usr/bin/chromium-browser'
].find(p => p && existsSync(p))

test('S-70..S-72 / A-118 A-120: personal remote access UI defaults OFF, shows restricted banner, light/dark clean', async t => {
  assert.ok(chrome, 'A local Chrome installation is required')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-remote-ui-'))
  const ticket = join(dir, 'ticket')
  const opener = join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open')
  writeFileSync(opener, '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener, 0o700)
  const env = {
    ...process.env,
    LONGE_DEV_HOME: join(dir, 'home'),
    LONGE_DEV_PREBUILT: '1',
    LONGE_TEST_FILE: ticket,
    PATH: dir + ':' + process.env.PATH
  }
  const run = (...args) => {
    const proc = spawnSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8', timeout: 55000 })
    assert.equal(proc.status, 0, 'Local launcher failed: ' + proc.stdout.slice(0, 300) + proc.stderr.slice(0, 300))
    return JSON.parse(proc.stdout).result
  }

  const browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const context = await browser.newContext({ locale: 'zh-CN', viewport: { width: 1120, height: 860 } })
  context.setDefaultTimeout(15000)
  const errors = []
  const outside = []
  let origin = null
  let running = false

  await context.route('**/*', route => {
    const url = new URL(route.request().url())
    if (url.origin === origin) return route.continue()
    outside.push(url.protocol)
    return route.abort()
  })
  context.on('page', p => p.on('pageerror', e => errors.push(`${e.name}: ${e.message}`)))

  t.after(async () => {
    try { await browser.close() }
    finally {
      if (running) run('bash', 'build/local.sh', 'down')
      rmSync(dir, { recursive: true, force: true })
    }
  })

  origin = run('./desktop/Longe.command').origin
  running = true
  const url = readFileSync(ticket, 'utf8')
  unlinkSync(ticket)

  const page = await context.newPage()
  await page.goto(url)
  await page.locator('#layout:not([hidden])').waitFor()

  // Default OFF: remote badge hidden
  assert.equal(await page.locator('#remoteBadge').isHidden(), true)

  // Open the real shortcut twice. Each window must exchange its own ticket.
  // Disabled remote access should not require a focus listener for changes
  // made in another visible window to take effect.
  assert.equal(run('./desktop/Longe.command').origin, origin)
  const observer = await context.newPage()
  const observerUrl = readFileSync(ticket, 'utf8')
  unlinkSync(ticket)
  assert.ok(observerUrl !== url, 'Each window needs a distinct ticket')
  await observer.goto(observerUrl)
  await observer.locator('#layout:not([hidden])').waitFor()
  const peerBadge = observer.locator('#remoteBadge')
  assert.equal(await peerBadge.isHidden(), true)
  await page.bringToFront()

  // Open Settings -> 应用管理
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage').waitFor({ state: 'visible' })
  if (await page.locator('#settingsPage .spMobileNavBtn').isVisible()) {
    await page.locator('#settingsPage .spMobileNavBtn').click()
  }
  await page.locator('#settingsTab-apps').click()
  await page.locator('[data-setting-id="remote-access"]').waitFor({ state: 'visible' })

  const sw = page.locator('#remoteAccessSwitch')
  assert.equal(await sw.getAttribute('aria-checked'), 'false')

  // Opening switch pops confirmation dialog with capability ceiling
  await sw.click()
  await page.locator('#modal').waitFor({ state: 'visible' })
  const modalText = await page.locator('#modal').textContent()
  assert.match(modalText, /远端连接 · 受限能力/)
  assert.match(modalText, /TerminalHub/)
  assert.match(modalText, /127\.0\.0\.1/)

  // Confirm enable
  await page.locator('#modal button.primary').click()
  await page.locator('#settingsRemoteBadge').waitFor({ state: 'visible' })
  assert.equal(await page.locator('#settingsRemoteBadge').textContent(), '远端连接 · 受限能力')
  assert.equal(await sw.getAttribute('aria-checked'), 'true')
  await peerBadge.waitFor({ state: 'visible', timeout: 5000 })
  assert.equal(await peerBadge.textContent(), '远端连接 · 受限能力')

  const address = await loopback(t)
  // Generate high-entropy #pair= fragment
  await page.locator('[data-setting-id="remote-pairing"] button', { hasText: '生成配对码' }).click()
  const endpoint = page.locator('#remoteRelayUrl')
  await endpoint.fill('ws://example.invalid/untrusted')
  await endpoint.press('Enter')
  await page.locator('#remotePairError').waitFor({ state:'visible' })
  const unavailable = address.replace('/relay', '/wrong-relay')
  await endpoint.fill(unavailable)
  await endpoint.press('Enter')
  await page.locator('#remotePairError').filter({ hasText: '无法连接此中继' }).waitFor()
  assert.equal(await endpoint.inputValue(), unavailable)
  assert.equal(await page.locator('#remotePairingFragment').count(), 0)
  await endpoint.fill(address)
  await endpoint.press('Enter')
  await page.locator('#remotePairingFragment').waitFor({ state: 'visible' })
  const frag = await page.locator('#remotePairingFragment').textContent()
  assert.match(frag, /^#pair=[A-Za-z0-9\-_]{43,}$/)

  const peer = await pairPeer(t, address, frag)
  await page.locator('#remotePairingFragment').waitFor({ state:'detached' })
  assert.equal(await page.evaluate(fragment => JSON.stringify([sessionStorage,localStorage]).includes(fragment),frag), false)
  const challenge = await peer.request()
  assert.equal(challenge.status,403)
  assert.equal(challenge.body.confirmationCard.payloadHash,peer.hash)
  const review = page.getByRole('button',{name:'核对请求'})
  await review.waitFor()
  await review.focus()
  await page.keyboard.press('Enter')
  assert.equal(await page.locator('#modal .remoteHash').innerText(), peer.hash)
  await page.getByRole('button',{name:'拒绝',exact:true}).click()
  await review.waitFor({state:'hidden'})
  assert.equal((await peer.request(challenge.body.confirmationCard.cardId)).status,403)
  const next = await peer.request()
  await review.waitFor()

  // Verify Light & Dark themes at 1120px and 390px without horizontal overflow or wrapped sidebar heading
  for (const theme of ['light', 'dark']) {
    await page.locator('#settingsTab-appearance').click()
    await page.locator(theme === 'dark' ? '#themeDark' : '#themeLight').click()
    await page.locator('#settingsTab-apps').click()
    await page.locator('[data-setting-id="remote-access"]').waitFor({ state: 'visible' })
    await page.mouse.move(0, 0)
    await page.waitForTimeout(300)
    const headingHeight = await page.locator('.spSidebarHead h1').evaluate(el => el.getBoundingClientRect().height)
    assert.ok(headingHeight < 40, `Settings sidebar heading wrapped (${headingHeight}px)`)
    for (const width of [1120, 390]) {
      await page.setViewportSize({ width, height: 860 })
      // Settings redraws this card whenever the Host state changes, which can replace the button halfway through a scroll.
      // A trial click scrolls to it without pressing, and starts over on the new one.
      await review.click({ trial: true })
      await page.evaluate(async () => { await Promise.all(document.getAnimations().filter(a =>
        a.effect?.getTiming().iterations !== Infinity).map(a => a.finished.catch(() => {}))) })
      const overflow = await review.evaluate(button => {
        const section = button.closest('.spSection')
        const fields = [section, ...section.querySelectorAll('.spRowHint, .spRowTitle, .spRowControl')]
        return Math.max(document.documentElement.scrollWidth - document.documentElement.clientWidth,
          ...fields.map(el => el.scrollWidth - el.clientWidth))
      })
      assert.ok(overflow <= 1, `Horizontal overflow in ${theme} at ${width}px: ${overflow}`)
      {
        await page.screenshot({ path: join(report, `remote-access-${theme}-${width}.png`) })
      }
    }
    await page.setViewportSize({ width: 1120, height: 860 })
  }

  await review.click()
  await page.getByRole('button',{name:'仅确认一次'}).click()
  await review.waitFor({ state:'hidden' })
  const confirmed = await peer.request(next.body.confirmationCard.cardId)
  assert.equal(confirmed.status,200)
  assert.equal(confirmed.body.applied,false)
  assert.equal((await peer.request(next.body.confirmationCard.cardId)).status,403)
  await page.getByRole('button',{name:'吊销',exact:true}).click()
  await peer.revoked()
  await page.getByText('已吊销', {exact:true}).waitFor()
  // A-121. Hold the successful, real pairing response. Owner controls must
  // still work, and the delayed response must never restore a fragment.
  let releaseReply
  const wait = new Promise(resolve => { releaseReply = resolve })
  let connected
  const responseReady = new Promise(resolve => {
    const timeout = setTimeout(() => resolve(false), 13000).unref()
    connected = ok => { clearTimeout(timeout); resolve(ok) }
  })
  await page.route(origin + '/api/remote/pair', async route => {
    const response = await route.fetch({ maxRedirects: 0 })
    connected(response.ok())
    await wait
    await route.fulfill({ response })
  }, { times: 1 })
  const ticketCancelled = page.waitForResponse(res => res.url().endsWith('/cancel') &&
    res.url().includes('/api/remote/pair/') && res.request().method() === 'POST').catch(() => null)
  try {
    await page.getByRole('button', { name: '生成配对码', exact: true }).click()
    await endpoint.fill(address)
    await endpoint.press('Enter')
    assert.equal(await responseReady, true)
    await page.getByRole('button', { name: '取消', exact: true }).click()
    await endpoint.waitFor({ state: 'hidden', timeout: 2500 })
    await page.locator('[data-setting-id="remote-pairing"] button', { hasText: '全局紧急断开' }).click()
    await page.locator('#settingsRemoteBadge').waitFor({ state: 'hidden', timeout: 4000 })
  } finally { releaseReply() }
  assert.equal((await ticketCancelled)?.ok(), true)
  await peerBadge.waitFor({ state: 'hidden', timeout: 5000 })
  assert.equal(await observer.locator('#remotePairingFragment').count(), 0)
  assert.equal(await page.locator('#remotePairingFragment').count(), 0)
  await page.locator('#settingsRemoteBadge').waitFor({ state: 'hidden' })
  assert.equal(await page.locator('#remoteBadge').isHidden(), true)
  assert.equal(await sw.getAttribute('aria-checked'), 'false')
  assert.deepEqual(outside, [])
  assert.deepEqual(errors, [])
})
