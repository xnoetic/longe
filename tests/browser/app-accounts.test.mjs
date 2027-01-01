import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { createHash, randomBytes } from 'node:crypto'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import http from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

// M15 #331 (R-82..R-86, D-118, D-119, A-129..A-140).
// Real Chromium E2E over the real Host, Kestrel ephemeral loopback OAuth listener, trusted Settings「账户」page,
// sandboxed iframe window.Longe.request(..., { account }) + window.Longe.accountStatus(...),
// shared (issuer, clientId) borrowing & incremental consent, same-issuer different-clientId grouping & sign-out,
// token echo refusal, single-app revoke, and upgrade changing clientId reconfirmation.
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const sha256B64Url = v => createHash('sha256').update(v, 'ascii').digest('base64url')
const randToken = p => p + '_' + randomBytes(12).toString('hex')

function readBody(req) {
  return new Promise(resolve => {
    const chunks = []
    req.on('data', c => chunks.push(c))
    req.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')))
  })
}

async function startMockIdpSuite() {
  const codes = new Map()
  const tokenToChain = new Map()
  const accessTokens = new Map()
  const authorizeCalls = []
  let currentUser = { sub: 'u-100', name: '示例用户' }
  const capturedA = []
  const capturedB = []

  let idpOrigin = ''
  let svcAOrigin = ''
  let svcBOrigin = ''

  const idpServer = http.createServer(async (req, res) => {
    const url = new URL(req.url || '/', idpOrigin)
    if (req.method === 'GET' && url.pathname === '/.well-known/openid-configuration') {
      res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({
        issuer: idpOrigin,
        authorization_endpoint: idpOrigin + '/authorize',
        token_endpoint: idpOrigin + '/token',
        revocation_endpoint: idpOrigin + '/revoke',
        userinfo_endpoint: idpOrigin + '/userinfo'
      }))
      return
    }
    if (req.method === 'GET' && url.pathname === '/authorize') {
      const clientId = url.searchParams.get('client_id') || ''
      const redirectUri = url.searchParams.get('redirect_uri') || ''
      const state = url.searchParams.get('state') || ''
      const challenge = url.searchParams.get('code_challenge') || ''
      const method = url.searchParams.get('code_challenge_method') || ''
      const scopes = (url.searchParams.get('scope') || '').split(/\s+/).filter(Boolean)
      const resources = url.searchParams.getAll('resource').filter(Boolean)
      authorizeCalls.push({ clientId, redirectUri, state, method, scopes, resources, prompt: url.searchParams.get('prompt') })
      if (method !== 'S256' || !challenge || !clientId || !redirectUri) {
        res.writeHead(400); res.end('invalid_authorize_request'); return
      }
      const code = randToken('code')
      codes.set(code, { clientId, redirectUri, challenge, scopes, resources, used: false })
      const sep = redirectUri.includes('?') ? '&' : '?'
      res.writeHead(302, { Location: `${redirectUri}${sep}code=${encodeURIComponent(code)}&state=${encodeURIComponent(state)}` })
      res.end()
      return
    }
    if (req.method === 'POST' && url.pathname === '/token') {
      const form = new URLSearchParams(await readBody(req))
      const grantType = form.get('grant_type') || ''
      const clientId = form.get('client_id') || ''
      if (grantType === 'authorization_code') {
        const code = form.get('code') || ''
        const redirectUri = form.get('redirect_uri') || ''
        const verifier = form.get('code_verifier') || ''
        const resource = form.get('resource') || ''
        const stored = codes.get(code)
        if (!stored || stored.used || stored.clientId !== clientId || stored.redirectUri !== redirectUri ||
            sha256B64Url(verifier) !== stored.challenge) {
          res.writeHead(400, { 'Content-Type': 'application/json' })
          res.end(JSON.stringify({ error: 'invalid_grant' }))
          return
        }
        stored.used = true
        // OpenIddict: no `offline_access`, no refresh token.
        if (!stored.scopes.includes('offline_access')) {
          res.writeHead(200, { 'Content-Type': 'application/json' })
          res.end(JSON.stringify({ access_token: randToken('at'), token_type: 'Bearer', expires_in: 300 }))
          return
        }
        const rt = randToken('rt')
        const aud = resource || stored.resources[0] || idpOrigin
        const at = randToken('at_' + clientId)
        const chain = {
          user: currentUser,
          clientId,
          approvedResources: new Set(stored.resources),
          approvedScopes: new Set(stored.scopes),
          currentRt: rt,
          usedRts: new Set(),
          revoked: false
        }
        tokenToChain.set(rt, chain)
        accessTokens.set(at, { clientId, aud, scopes: stored.scopes, ...chain.user })
        res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
        res.end(JSON.stringify({
          access_token: at, token_type: 'Bearer', expires_in: 300,
          refresh_token: rt, scope: stored.scopes.join(' ')
        }))
        return
      }
      if (grantType === 'refresh_token') {
        const rt = form.get('refresh_token') || ''
        const resource = form.get('resource') || ''
        const reqScopes = (form.get('scope') || '').split(/\s+/).filter(Boolean)
        const chain = tokenToChain.get(rt)
        if (!chain || chain.revoked || chain.usedRts.has(rt) || chain.currentRt !== rt || chain.clientId !== clientId) {
          if (chain) chain.revoked = true
          res.writeHead(400, { 'Content-Type': 'application/json' })
          res.end(JSON.stringify({ error: 'invalid_grant' }))
          return
        }
        if (resource && !chain.approvedResources.has(resource)) {
          res.writeHead(400, { 'Content-Type': 'application/json' })
          res.end(JSON.stringify({ error: 'invalid_target' }))
          return
        }
        if (reqScopes.some(s => !chain.approvedScopes.has(s))) {
          res.writeHead(400, { 'Content-Type': 'application/json' })
          res.end(JSON.stringify({ error: 'invalid_scope' }))
          return
        }
        chain.usedRts.add(rt)
        const nextRt = randToken('rt')
        chain.currentRt = nextRt
        tokenToChain.set(nextRt, chain)
        const at = randToken('at_' + clientId)
        accessTokens.set(at, { clientId, aud: resource, scopes: reqScopes, ...chain.user })
        res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
        res.end(JSON.stringify({
          access_token: at, token_type: 'Bearer', expires_in: 300,
          refresh_token: nextRt, scope: reqScopes.join(' ')
        }))
        return
      }
      res.writeHead(400); res.end()
      return
    }
    if (req.method === 'POST' && url.pathname === '/revoke') {
      const form = new URLSearchParams(await readBody(req))
      const chain = tokenToChain.get(form.get('token') || '')
      if (chain && chain.clientId === form.get('client_id')) chain.revoked = true
      res.writeHead(200, { 'Content-Type': 'application/json' }); res.end('{"revoked":true}')
      return
    }
    if (req.method === 'GET' && url.pathname === '/userinfo') {
      const auth = req.headers.authorization || ''
      const info = auth.startsWith('Bearer ') ? accessTokens.get(auth.slice(7).trim()) : null
      if (!info) { res.writeHead(401); res.end(); return }
      res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({ sub: info.sub, name: info.name }))
      return
    }
    res.writeHead(404); res.end()
  })

  const makeBusiness = (getOrigin, captured) => http.createServer(async (req, res) => {
    const origin = getOrigin()
    const url = new URL(req.url || '/', origin)
    const auth = req.headers.authorization || ''
    const raw = auth.startsWith('Bearer ') ? auth.slice(7).trim() : ''
    const info = accessTokens.get(raw)
    if (!info) { res.writeHead(401); res.end(); return }
    if (info.aud !== origin) {
      res.writeHead(403, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ error: 'audience_mismatch' }))
      return
    }
    captured.push({ method: req.method, path: url.pathname, aud: info.aud, clientId: info.clientId, raw })
    if (url.pathname === '/open/v1/echo-body') {
      res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
      res.end(JSON.stringify({ leaked: raw }))
      return
    }
    res.writeHead(200, { 'Content-Type': 'application/json; charset=utf-8' })
    res.end(JSON.stringify({ ok: true, origin, aud: info.aud, clientId: info.clientId, path: url.pathname }))
  })

  const svcAServer = makeBusiness(() => svcAOrigin, capturedA)
  const svcBServer = makeBusiness(() => svcBOrigin, capturedB)

  await Promise.all([
    new Promise(r => idpServer.listen(0, '127.0.0.1', r)),
    new Promise(r => svcAServer.listen(0, '127.0.0.1', r)),
    new Promise(r => svcBServer.listen(0, '127.0.0.1', r))
  ])
  idpOrigin = `http://127.0.0.1:${idpServer.address().port}`
  svcAOrigin = `http://127.0.0.1:${svcAServer.address().port}`
  svcBOrigin = `http://127.0.0.1:${svcBServer.address().port}`

  return {
    idpOrigin, svcAOrigin, svcBOrigin, authorizeCalls, capturedA, capturedB,
    chooseUser: (sub, name) => { currentUser = { sub, name } },
    close: () => Promise.all([
      new Promise(r => idpServer.close(r)),
      new Promise(r => svcAServer.close(r)),
      new Promise(r => svcBServer.close(r))
    ])
  }
}

const makeAppHtml = (title, destId, path, method = 'GET') => `<!doctype html>
<meta charset="utf-8">
<title>${title}</title>
<button id="statusBtn">STATUS</button>
<button id="callBtn">CALL</button>
<button id="echoBtn">ECHO</button>
<pre id="out"></pre>
<script>
const out = document.getElementById('out')
async function run(fn) {
  out.dataset.done = '0'
  try {
    const res = await fn()
    out.textContent = JSON.stringify({ ok: true, res })
  } catch (err) {
    out.textContent = JSON.stringify({ ok: false, code: err.message, detail: err.detail || '' })
  }
  out.dataset.done = '1'
}
document.getElementById('statusBtn').onclick = () => run(() => window.Longe.accountStatus('main'))
document.getElementById('callBtn').onclick = () => run(() => window.Longe.request('${destId}', {
  path: '${path}', method: '${method}', ${method === 'POST' ? "body: '{\"x\":1}'," : ''} account: 'main'
}))
document.getElementById('echoBtn').onclick = () => run(() => window.Longe.request('${destId}', {
  path: '/open/v1/echo-body', method: 'GET', account: 'main'
}))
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

async function waitForNewBrowserUrl(logFile, previousCount) {
  const deadline = Date.now() + 10000
  while (Date.now() < deadline) {
    if (existsSync(logFile)) {
      const lines = readFileSync(logFile, 'utf8').trim().split('\n').filter(Boolean)
      if (lines.length > previousCount) return { url: lines.at(-1), count: lines.length }
    }
    await new Promise(r => setTimeout(r, 80))
  }
  throw new Error('Timed out waiting for Host to launch browser authorize URL')
}

test('M15 #331 / browser E2E: trusted 账户 page, Kestrel loopback login, shared borrowing, incremental consent, clientId grouping, echo refusal & upgrade reconfirm', { timeout: 120000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  const suite = await startMockIdpSuite()
  const dir = mkdtempSync(join(tmpdir(), 'longe-acc-e2e-'))
  const browserLog = join(dir, 'browser-urls.log')
  const env = {
    ...process.env,
    TMPDIR: dir,
    LONGE_DEV_HOME: join(dir, 'profile'),
    LONGE_TEST_FILE: join(dir, 'entry'),
    LONGE_BROWSER_LOG: browserLog,
    LONGE_DEV_PREBUILT: '1',
    LONGE_DEV_MEMORY_VAULT: '1',
    PATH: dir + ':' + process.env.PATH
  }
  // Shim open/xdg-open: records desktop entry URL to LONGE_TEST_FILE AND appends every launched URL to browserLog.
  writeFileSync(join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\nprintf "%s\\n" "$1" >> "$LONGE_BROWSER_LOG"\n',
    { mode: 0o700 })

  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result

  let browser
  const pageErrors = []
  t.after(async () => {
    try { await browser?.close() }
    finally {
      try { run('bash', 'build/local.sh', 'down') } catch {}
      try { await suite.close() } catch {}
      rmSync(dir, { recursive: true, force: true })
    }
  })

  run('./desktop/应用管理.command')
  let seenBrowserUrls = readFileSync(browserLog, 'utf8').trim().split('\n').filter(Boolean).length

  // Verify `./lg data seed accounts --write` works cleanly.
  const seeded = run('./lg', 'data', 'seed', 'accounts', '--write')
  assert.equal(seeded.installed, 0)
  assert.ok(existsSync(seeded.packages.readerClientA.file))
  assert.ok(existsSync(seeded.packages.readerChangedClientId.file))
  assert.ok(existsSync(seeded.packages.singleSiteOmittedIssuer.file))
  assert.ok(existsSync(seeded.mockIdpSuite.script))
  t.after(() => rmSync(seeded.folder, { recursive: true, force: true }))

  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 860 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  ctx.setDefaultTimeout(15000)
  ctx.on('page', p => p.on('pageerror', e => pageErrors.push(e.message)))
  const page = await ctx.newPage()
  await page.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await page.locator('#library').waitFor()

  // 1. Allowlist mock IdP + Service A + Service B loopback origins via trusted Settings UI.
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage button[data-tab="apps"]').click()
  const lbInput = page.locator('[data-setting-id="developer-loopback"] input.spLoopbackInput')
  await lbInput.waitFor()
  for (const orig of [suite.idpOrigin, suite.svcAOrigin, suite.svcBOrigin]) {
    await lbInput.fill(orig)
    await page.locator('[data-setting-id="developer-loopback"] button', { hasText: '允许' }).click()
    await page.locator('[data-setting-id="developer-loopback"] .relations', { hasText: orig }).waitFor()
  }
  await page.keyboard.press('Escape')

  // Pack test packages:
  // - App 1: (idp, client-a) -> svc-a (GET /open/v1/)
  // - App 1 v2: upgrades clientId client-a -> client-b (triggers ACCOUNT_RECONFIRM)
  // - App 2: (idp, client-a) -> svc-a (shares same triple & audience -> instant local consent borrowing!)
  // - App 3: (idp, client-a) -> svc-b (shares same triple, new audience -> passwordless incremental consent!)
  // - App 4: (idp, client-b) -> svc-a (same issuer, distinct clientId -> shows clientId on 账户 page!)
  const pkgApp1 = packFolder(dir, 'acc-app1-v1', {
    packageId: 'test.acc.app1', name: '账户甲阅读', version: '1.0.0', kind: 'bundle', entry: 'app.html',
    contract: '>=1.0.0 <2.0.0', capabilities: ['data.read'],
    network: [{ id: 'svc-a', origin: suite.svcAOrigin, paths: ['/open/v1/'], methods: ['GET'] }],
    accounts: [{
      id: 'main', issuer: suite.idpOrigin, clientId: 'client-a', destination: 'svc-a',
      scopes: ['profile', 'books:read'], paths: ['/open/v1/'], methods: ['GET']
    }]
  }, makeAppHtml('账户甲阅读', 'svc-a', '/open/v1/books/1'), env)

  const pkgApp1V2 = packFolder(dir, 'acc-app1-v2', {
    packageId: 'test.acc.app1', name: '账户甲阅读', version: '2.0.0', kind: 'bundle', entry: 'app.html',
    contract: '>=1.0.0 <2.0.0', capabilities: ['data.read'],
    network: [{ id: 'svc-a', origin: suite.svcAOrigin, paths: ['/open/v1/'], methods: ['GET'] }],
    accounts: [{
      id: 'main', issuer: suite.idpOrigin, clientId: 'client-b', destination: 'svc-a',
      scopes: ['profile', 'books:read'], paths: ['/open/v1/'], methods: ['GET']
    }]
  }, makeAppHtml('账户甲阅读 2.0', 'svc-a', '/open/v1/books/1'), env)

  const pkgApp2 = packFolder(dir, 'acc-app2', {
    packageId: 'test.acc.app2', name: '账户甲同服', version: '1.0.0', kind: 'bundle', entry: 'app.html',
    contract: '>=1.0.0 <2.0.0', capabilities: ['data.read'],
    network: [{ id: 'svc-a', origin: suite.svcAOrigin, paths: ['/open/v1/'], methods: ['GET'] }],
    accounts: [{
      id: 'main', issuer: suite.idpOrigin, clientId: 'client-a', destination: 'svc-a',
      scopes: ['books:read'], paths: ['/open/v1/books/'], methods: ['GET']
    }]
  }, makeAppHtml('账户甲同服', 'svc-a', '/open/v1/books/2'), env)

  const pkgApp3 = packFolder(dir, 'acc-app3', {
    packageId: 'test.acc.app3', name: '账户甲跨服', version: '1.0.0', kind: 'bundle', entry: 'app.html',
    contract: '>=1.0.0 <2.0.0', capabilities: ['data.read'],
    network: [{ id: 'svc-b', origin: suite.svcBOrigin, paths: ['/open/v1/'], methods: ['POST'] }],
    accounts: [{
      id: 'main', issuer: suite.idpOrigin, clientId: 'client-a', destination: 'svc-b',
      scopes: ['works:write'], paths: ['/open/v1/works/'], methods: ['POST']
    }]
  }, makeAppHtml('账户甲跨服', 'svc-b', '/open/v1/works/pub', 'POST'), env)

  const pkgApp4 = packFolder(dir, 'acc-app4', {
    packageId: 'test.acc.app4', name: '账户乙独立', version: '1.0.0', kind: 'bundle', entry: 'app.html',
    contract: '>=1.0.0 <2.0.0', capabilities: ['data.read'],
    network: [{ id: 'svc-a', origin: suite.svcAOrigin, paths: ['/open/v1/'], methods: ['GET'] }],
    accounts: [{
      id: 'main', issuer: suite.idpOrigin, clientId: 'client-b', destination: 'svc-a',
      scopes: ['books:read'], paths: ['/open/v1/books/'], methods: ['GET']
    }]
  }, makeAppHtml('账户乙独立', 'svc-a', '/open/v1/books/4'), env)

  const modal = page.locator('#modal')
  async function installPkg(pkgFile, expectAccountPreview = false) {
    await page.locator('#file').setInputFiles([])
    await page.locator('#file').setInputFiles(pkgFile)
    await modal.waitFor()
    if (expectAccountPreview) {
      const txt = await modal.innerText()
      assert.ok(txt.includes('账户槽位'))
      assert.ok(txt.includes(suite.idpOrigin))
      assert.ok(txt.includes('client-a'))
    }
    await modal.getByRole('button', { name: '确认安装' }).click()
    await modal.waitFor({ state: 'hidden' })
  }

  // 2. Install App 1, App 2, App 3 (all sharing issuer + client-a).
  await installPkg(pkgApp1, true)
  await installPkg(pkgApp2)
  await installPkg(pkgApp3)

  // 3. Open trusted Settings -> 账户 tab.
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage button[data-tab="accounts"]').click()
  const groupA = page.locator('.spAccountGroup[data-account-client-id="client-a"]')
  await groupA.waitFor()
  // Only 1 clientId under this issuer so far -> clientId tag MUST NOT be shown (D-119 #3).
  assert.equal(await groupA.locator('.spAccountClientTag').count(), 0)

  // Login App 1 -> opens system browser -> simulate user completing login -> Kestrel callback completes!
  await groupA.locator('button[data-account-connect="test.acc.app1:main"]').click()
  await modal.waitFor()
  await modal.locator('#confirmAccountConsent').click()
  await modal.waitFor({ state: 'hidden' })

  const { url: authUrl1, count: c1 } = await waitForNewBrowserUrl(browserLog, seenBrowserUrls)
  seenBrowserUrls = c1
  assert.ok(authUrl1.startsWith(suite.idpOrigin + '/authorize'))
  const cbRes1 = await fetch(authUrl1, { redirect: 'follow' })
  assert.equal(cbRes1.status, 200)

  // Wait for trusted Settings「账户」page to reflect signed-in & authorized state.
  await groupA.locator('.spAccountHead .spPill.ok', { hasText: '已登录' }).waitFor()
  await groupA.locator('[data-account-app="test.acc.app1"] .spPill.ok', { hasText: '已授权' }).waitFor()

  // 4. Connect App 2 (same issuer, client-a, svc-a): MUST show 「将使用已登录的账户」 and NOT open browser!
  await groupA.locator('button[data-account-connect="test.acc.app2:main"]').click()
  await modal.waitFor()
  const borrowModalText = await modal.innerText()
  assert.ok(borrowModalText.includes('将使用已登录的账户'), 'Consent dialog must disclose borrowing existing login')
  assert.ok(borrowModalText.includes('示例用户'))
  await modal.locator('#confirmAccountConsent').click()
  await modal.waitFor({ state: 'hidden' })
  await groupA.locator('[data-account-app="test.acc.app2"] .spPill.ok', { hasText: '已授权' }).waitFor()
  assert.equal(readFileSync(browserLog, 'utf8').trim().split('\n').filter(Boolean).length, seenBrowserUrls,
    'Same-audience borrow must not launch browser')

  // S-81. Add a second login for the same client. Its grants must not include App 2.
  assert.equal(new URL(authUrl1).searchParams.get('prompt'), 'select_account')
  suite.chooseUser('u-200', '另一账户')
  await groupA.locator('[data-account-switch]').click()
  await modal.locator('[data-account-add="test.acc.app1:main"]').click()
  await modal.locator('#confirmAccountConsent').click()
  const addition = await waitForNewBrowserUrl(browserLog, seenBrowserUrls)
  seenBrowserUrls = addition.count
  assert.equal(new URL(addition.url).searchParams.get('prompt'), 'select_account')
  assert.equal((await fetch(addition.url, { redirect: 'follow' })).status, 200)
  await groupA.locator('.spAccountMeta', { hasText: '另一账户' }).waitFor()
  await groupA.locator('[data-account-app="test.acc.app2"] button[data-account-connect]').waitFor()
  await groupA.locator('[data-account-switch]').click()
  await modal.locator('[data-account-use]').click()
  await groupA.locator('.spAccountMeta', { hasText: '示例用户' }).waitFor()
  await groupA.locator('[data-account-app="test.acc.app2"] .spPill.ok').waitFor()
  await groupA.locator('[data-account-switch]').click()
  await modal.locator('[data-account-forget]').click()
  await modal.locator('#confirmAccountSignOut').click()
  await modal.waitFor({ state: 'hidden' })
  assert.equal(readFileSync(browserLog, 'utf8').trim().split('\n').filter(Boolean).length, seenBrowserUrls)
  suite.chooseUser('u-100', '示例用户')

  // 5. Connect App 3 (same issuer, client-a, Service B): shows 「将使用已登录的账户」 + opens browser incremental consent!
  await groupA.locator('button[data-account-connect="test.acc.app3:main"]').click()
  await modal.waitFor()
  assert.ok((await modal.innerText()).includes('将使用已登录的账户'))
  await modal.locator('#confirmAccountConsent').click()
  await modal.waitFor({ state: 'hidden' })
  const { url: authUrl3, count: c3 } = await waitForNewBrowserUrl(browserLog, seenBrowserUrls)
  seenBrowserUrls = c3
  assert.ok(authUrl3.includes('prompt=consent'))
  assert.equal((await fetch(authUrl3, { redirect: 'follow' })).status, 200)
  await groupA.locator('[data-account-app="test.acc.app3"] .spPill.ok', { hasText: '已授权' }).waitFor()

  await page.keyboard.press('Escape')

  // 6. Open App 1 & App 3 in sandboxed iframes -> test window.Longe.accountStatus, blind injection & token echo refusal!
  const clickFrameBtn = async btnId => {
    const frame = page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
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

  await page.locator('#list .row', { hasText: '账户甲阅读' }).getByRole('button', { name: '打开' }).click()
  const st1 = await clickFrameBtn('statusBtn')
  assert.equal(st1.ok, true)
  assert.equal(st1.res.available, true)
  assert.equal(st1.res.displayName, '示例用户')

  const call1 = await clickFrameBtn('callBtn')
  assert.equal(call1.ok, true)
  assert.equal(call1.res.status, 200)
  assert.equal(JSON.parse(call1.res.body).aud, suite.svcAOrigin)

  // Echoed access token in response body MUST be discarded with ACCOUNT_TOKEN_ECHO_REFUSED!
  const echo1 = await clickFrameBtn('echoBtn')
  assert.equal(echo1.ok, false)
  assert.equal(echo1.code, 'ACCOUNT_TOKEN_ECHO_REFUSED')

  // App 3 hits Service B with aud === svcBOrigin!
  await page.locator('#openApps').click()
  await page.locator('#library').waitFor()
  await page.locator('#list .row', { hasText: '账户甲跨服' }).getByRole('button', { name: '打开' }).click()
  const call3 = await clickFrameBtn('callBtn')
  assert.equal(call3.ok, true)
  assert.equal(call3.res.status, 200)
  assert.equal(JSON.parse(call3.res.body).aud, suite.svcBOrigin)

  // 7. Install App 4 with SAME issuer + DIFFERENT clientId='client-b' -> Settings 账户 MUST now show clientId on BOTH groups!
  await page.locator('#openApps').click()
  await page.locator('#library').waitFor()
  await installPkg(pkgApp4)

  await page.locator('#openSettings').click()
  await page.locator('#settingsPage button[data-tab="accounts"]').click()
  const groupB = page.locator('.spAccountGroup[data-account-client-id="client-b"]')
  await groupB.waitFor()
  assert.equal(await groupA.locator('.spAccountClientTag').count(), 1)
  assert.equal(await groupB.locator('.spAccountClientTag').count(), 1)
  assert.ok((await groupB.locator('.spAccountHead').innerText()).includes('未登录'))

  // Revoke App 1 only -> App 2 & App 3 remain authorized!
  await groupA.locator('button[data-account-revoke="test.acc.app1:main"]').click()
  await groupA.locator('[data-account-app="test.acc.app1"] .spPill', { hasText: '未授权' }).waitFor()
  await groupA.locator('[data-account-app="test.acc.app2"] .spPill.ok', { hasText: '已授权' }).waitFor()

  // Login client-b independently, then sign out client-a -> client-b MUST stay signed in!
  await groupB.locator('button[data-account-connect="test.acc.app4:main"]').click()
  await modal.waitFor()
  await modal.locator('#confirmAccountConsent').click()
  await modal.waitFor({ state: 'hidden' })
  const { url: authUrl4, count: c4 } = await waitForNewBrowserUrl(browserLog, seenBrowserUrls)
  seenBrowserUrls = c4
  assert.equal((await fetch(authUrl4, { redirect: 'follow' })).status, 200)
  await groupB.locator('.spAccountHead .spPill.ok', { hasText: '已登录' }).waitFor()

  await groupA.locator('button[data-account-signout]').click()
  await modal.waitFor()
  await modal.locator('#confirmAccountSignOut').click()
  await modal.waitFor({ state: 'hidden' })
  await groupA.locator('.spAccountHead .spPill', { hasText: '未登录' }).waitFor()
  assert.ok((await groupB.locator('.spAccountHead').innerText()).includes('已登录'))

  await page.keyboard.press('Escape')

  // 8. Upgrade App 1 changing clientId (client-a -> client-b) -> prominent ACCOUNT_RECONFIRM prompt!
  await page.locator('#file').setInputFiles([])
  await page.locator('#file').setInputFiles(pkgApp1V2)
  await modal.waitFor()
  const upgText = await modal.innerText()
  assert.ok(upgText.includes('账户权限变化，需要重新确认'))
  assert.ok(upgText.includes('client-a → client-b'))
  // Cancel leaves v1.0.0 intact!
  await modal.getByRole('button', { name: '取消' }).click()
  await modal.waitFor({ state: 'hidden' })
  assert.ok((await page.locator('#list .row', { hasText: '账户甲阅读' }).innerText()).includes('1.0.0'))

  // Re-select and confirm upgrade -> v2.0.0 active!
  await page.locator('#file').setInputFiles([])
  await page.locator('#file').setInputFiles(pkgApp1V2)
  await modal.waitFor()
  await modal.getByRole('button', { name: '重新确认并升级' }).click()
  await modal.waitFor({ state: 'hidden' })
  await page.locator('#list .row', { hasText: '账户甲阅读' }).filter({ hasText: '2.0.0' }).waitFor()

  assert.equal(pageErrors.length, 0, 'Unexpected page errors: ' + pageErrors.join('; '))
})
