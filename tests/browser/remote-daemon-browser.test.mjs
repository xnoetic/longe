// M18 (#429, D-141). Real Chromium (Google Chrome) verification for the zero-install remote browser
// workbench hosted on RemoteDaemonServer:
// - Opens browser pairing URI (#pair=...&hfp=...&tls=untrusted);
// - Verifies immediate #pair= fragment scrub via history.replaceState;
// - Verifies WebCrypto P-256 device key stored in IndexedDB with extractable === false (exportKey throws);
// - Verifies zero sessionToken persistence in localStorage, sessionStorage, document.cookie, or IndexedDB;
// - Verifies reload reconnects automatically via P-256 challenge-response without re-pairing;
// - Verifies Light & Dark themes at desktop (1120x860) and narrow mobile (390x844) with zero horizontal
//   overflow, zero console/page errors, and zero external requests.
import assert from 'node:assert/strict'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createRequire } from 'node:module'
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
  t.after(async () => {
    try { if (browser) await browser.close() } catch { /* ignore */ }
    if (running) {
      try { runCmd('bash', 'build/local.sh', 'down') } catch { /* ignore */ }
    }
    rmSync(dir, { recursive: true, force: true })
  })

  // Launch Host via standard desktop launcher so bundled Agent Workbench is prepared & active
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
  await localCtx.close()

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

  assert.deepEqual(outsideRequests, [], `Unexpected external requests: ${outsideRequests.join(', ')}`)
  assert.deepEqual(pageErrors, [], `Page errors: ${pageErrors.join('; ')}`)
  assert.deepEqual(consoleErrors, [], `Console errors: ${consoleErrors.join('; ')}`)
})
