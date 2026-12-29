// M15 #329 item 4 standalone verification test:
// Real .NET 10 Kestrel ephemeral 127.0.0.1:0 loopback OAuth callback + D-118 passwordless incremental consent
// driven end-to-end by Playwright Chromium against a local fake IdP (zero product code changes).
import assert from 'node:assert/strict'
import { createHash, randomBytes } from 'node:crypto'
import { execFileSync, spawn } from 'node:child_process'
import { existsSync } from 'node:fs'
import http from 'node:http'
import { createRequire } from 'node:module'
import net from 'node:net'
import { dirname, join, resolve } from 'node:path'
import { createInterface } from 'node:readline'
import { test } from 'node:test'
import { fileURLToPath } from 'node:url'

const here = fileURLToPath(new URL('.', import.meta.url))
const root = resolve(here, '../..')
const probeProj = join(here, 'oauth-loopback-probe/OAuthLoopbackProbe.csproj')

function loadPlaywright() {
  const candidates = [join(root, 'tests/browser/package.json')]
  if (process.env.LONGE_PLAYWRIGHT_PACKAGE) candidates.push(process.env.LONGE_PLAYWRIGHT_PACKAGE)
  try {
    const commonGit = execFileSync('git', ['rev-parse', '--git-common-dir'], { cwd: root, encoding: 'utf8' }).trim()
    candidates.push(join(dirname(resolve(root, commonGit)), 'tests/browser/package.json'))
  } catch {}
  for (const pkg of candidates) {
    if (!existsSync(pkg)) continue
    try { return createRequire(pkg)('playwright-core') } catch {}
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
  '/usr/bin/chromium-browser'
].find(p => p && existsSync(p))

function base64url(buf) {
  return buf.toString('base64').replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '')
}

function makePkce() {
  const verifier = base64url(randomBytes(32))
  const challenge = base64url(createHash('sha256').update(verifier).digest())
  return { verifier, challenge }
}

function isPortRefused(port) {
  return new Promise(resolve => {
    const sock = net.connect({ host: '127.0.0.1', port })
    sock.once('connect', () => { sock.destroy(); resolve(false) })
    sock.once('error', () => { sock.destroy(); resolve(true) })
  })
}

async function startFakeIdp() {
  const codes = new Map()
  const sessions = new Map()
  const server = http.createServer((req, res) => {
    const url = new URL(req.url, 'http://127.0.0.1')
    const cookies = Object.fromEntries(
      (req.headers.cookie || '').split(';').map(s => s.trim().split('=')).filter(p => p.length === 2)
    )
    const loggedInUser = cookies.idp_session ? sessions.get(cookies.idp_session) : null

    if (req.method === 'GET' && url.pathname === '/authorize') {
      const params = Object.fromEntries(url.searchParams.entries())
      assert.equal(params.response_type, 'code')
      assert.equal(params.code_challenge_method, 'S256')
      const redirect = new URL(params.redirect_uri)
      assert.ok(redirect.hostname === '127.0.0.1' || redirect.hostname === '[::1]')

      const needsPassword = !loggedInUser
      const hidden = Object.entries(params)
        .map(([k, v]) => `<input type="hidden" name="${k}" value="${v.replace(/"/g, '&quot;')}">`)
        .join('')
      res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' })
      res.end(`<!doctype html><meta charset="utf-8"><title>假身份提供方</title>
        <h1 id="stage">${needsPassword ? '登录并授权' : '免密增量同意'}</h1>
        <p id="summary">client=${params.client_id} resource=${params.resource} scope=${params.scope}</p>
        <form method="POST" action="/authorize">
          ${hidden}
          ${needsPassword ? '<input id="user" name="user" value="reader@example.test"><input id="pass" name="pass" type="password" value="synthetic-only">' : ''}
          <button id="approve" type="submit">同意</button>
        </form>`)
      return
    }

    if (req.method === 'POST' && url.pathname === '/authorize') {
      let raw = ''
      req.on('data', chunk => { raw += chunk })
      req.on('end', () => {
        const form = new URLSearchParams(raw)
        let sid = cookies.idp_session
        let user = sid ? sessions.get(sid) : null
        if (!user) {
          user = form.get('user') || 'reader@example.test'
          sid = base64url(randomBytes(16))
          sessions.set(sid, user)
        }
        const code = 'code_' + base64url(randomBytes(16))
        codes.set(code, {
          user,
          clientId: form.get('client_id'),
          redirectUri: form.get('redirect_uri'),
          challenge: form.get('code_challenge'),
          resource: form.get('resource'),
          scope: form.get('scope'),
          used: false
        })
        const dest = new URL(form.get('redirect_uri'))
        dest.searchParams.set('code', code)
        dest.searchParams.set('state', form.get('state'))
        res.writeHead(302, {
          Location: dest.toString(),
          'Set-Cookie': `idp_session=${sid}; HttpOnly; Path=/`
        })
        res.end()
      })
      return
    }

    if (req.method === 'POST' && url.pathname === '/token') {
      let raw = ''
      req.on('data', chunk => { raw += chunk })
      req.on('end', () => {
        const form = new URLSearchParams(raw)
        const rec = codes.get(form.get('code'))
        if (!rec || rec.used || rec.clientId !== form.get('client_id') || rec.redirectUri !== form.get('redirect_uri')) {
          res.writeHead(400, { 'Content-Type': 'application/json' })
          res.end(JSON.stringify({ error: 'invalid_grant' }))
          return
        }
        const expectedChallenge = base64url(createHash('sha256').update(form.get('code_verifier') || '').digest())
        if (expectedChallenge !== rec.challenge) {
          res.writeHead(400, { 'Content-Type': 'application/json' })
          res.end(JSON.stringify({ error: 'invalid_grant' }))
          return
        }
        rec.used = true
        res.writeHead(200, { 'Content-Type': 'application/json', 'Cache-Control': 'no-store' })
        res.end(JSON.stringify({
          token_type: 'Bearer',
          access_token: 'at_' + base64url(randomBytes(16)),
          refresh_token: 'rt_' + base64url(randomBytes(16)),
          audience: rec.resource,
          scope: rec.scope,
          expires_in: 3600
        }))
      })
      return
    }

    res.writeHead(404)
    res.end('not found')
  })
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  const port = server.address().port
  return { server, origin: `http://127.0.0.1:${port}`, close: () => new Promise(r => server.close(r)) }
}

function buildProbeDll() {
  execFileSync('dotnet', ['build', probeProj, '-c', 'Debug', '--nologo', '-v', 'q'], { cwd: root, stdio: 'pipe' })
  return join(here, 'oauth-loopback-probe/bin/Debug/net10.0/OAuthLoopbackProbe.dll')
}

function spawnListener(dll, state, timeoutMs = 15000) {
  const child = spawn('dotnet', [dll, 'listen', '--state', state, '--timeout-ms', String(timeoutMs)], {
    cwd: root,
    stdio: ['ignore', 'pipe', 'pipe']
  })
  const rl = createInterface({ input: child.stdout })
  let resolveListen, resolveClose
  const listening = new Promise(r => { resolveListen = r })
  const closed = new Promise(r => { resolveClose = r })
  rl.on('line', line => {
    const msg = JSON.parse(line)
    if (msg.eventType === 'listening') resolveListen(msg)
    else if (msg.eventType === 'closed') resolveClose(msg)
  })
  const exit = new Promise((resolve, reject) => {
    let errText = ''
    child.stderr.on('data', d => { errText += d.toString() })
    child.on('exit', code => code === 0 ? resolve() : reject(new Error(`Probe exited ${code}: ${errText}`)))
  })
  return { listening, closed, exit, kill: () => child.kill() }
}

test('M15 #329 item 4: .NET ephemeral 127.0.0.1:0 loopback callback + D-118 incremental consent', async t => {
  const dll = buildProbeDll()

  // 1. Empirically compare System.Net.HttpListener :0 vs Kestrel Listen(IPAddress.Loopback / IPv6Loopback, 0)
  const bindReport = JSON.parse(execFileSync('dotnet', [dll, 'probe-bind'], { cwd: root, encoding: 'utf8' }).trim())
  assert.ok(bindReport.kestrelIpv4Port > 0 && bindReport.kestrelIpv4Released === true)
  assert.ok(bindReport.kestrelIpv6Port > 0 && bindReport.kestrelIpv6Released === true)

  const idp = await startFakeIdp()
  t.after(() => idp.close())

  const launchOpts = chrome
    ? { executablePath: chrome, headless: true, args: ['--disable-background-networking'] }
    : { headless: true, args: ['--disable-background-networking'] }
  const browser = await chromium.launch(launchOpts)
  t.after(() => browser.close())
  const context = await browser.newContext({ locale: 'zh-CN' })
  const page = await context.newPage()

  // 2. Round 1: Initial login on random ephemeral port P1 (including wrong-state rejection before valid callback)
  const state1 = 'st1_' + base64url(randomBytes(12))
  const pkce1 = makePkce()
  const listener1 = spawnListener(dll, state1)
  const listen1 = await listener1.listening

  // Probe wrong state rejected with HTTP 400 and listener stays alive for genuine callback
  const wrongStateRes = await fetch(`${listen1.redirectUri}?code=forged&state=wrong-state`)
  assert.equal(wrongStateRes.status, 400)

  const authUrl1 = new URL('/authorize', idp.origin)
  authUrl1.searchParams.set('response_type', 'code')
  authUrl1.searchParams.set('client_id', 'longe')
  authUrl1.searchParams.set('redirect_uri', listen1.redirectUri)
  authUrl1.searchParams.set('scope', 'dengxia:read')
  authUrl1.searchParams.set('resource', 'https://dengxia.example')
  authUrl1.searchParams.set('state', state1)
  authUrl1.searchParams.set('code_challenge', pkce1.challenge)
  authUrl1.searchParams.set('code_challenge_method', 'S256')

  await page.goto(authUrl1.toString())
  assert.equal(await page.locator('#stage').textContent(), '登录并授权')
  await page.locator('#approve').click()
  await page.locator('#done').waitFor()

  const close1 = await listener1.closed
  await listener1.exit
  assert.equal(close1.status, 'ok')
  assert.equal(close1.rejectedWrongState, 1)
  assert.equal(close1.portReleased, true)
  assert.ok(close1.code?.startsWith('code_'))
  assert.equal(await isPortRefused(listen1.port), true, `Port P1=${listen1.port} must be closed immediately`)

  // Exchange round-1 code with PKCE verifier
  const token1Res = await fetch(`${idp.origin}/token`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({
      grant_type: 'authorization_code',
      client_id: 'longe',
      code: close1.code,
      redirect_uri: listen1.redirectUri,
      code_verifier: pkce1.verifier
    })
  })
  assert.equal(token1Res.status, 200)
  const token1 = await token1Res.json()
  assert.equal(token1.audience, 'https://dengxia.example')
  assert.equal(token1.scope, 'dengxia:read')

  // 3. Round 2: D-118 passwordless incremental consent on NEW random ephemeral port P2
  const state2 = 'st2_' + base64url(randomBytes(12))
  const pkce2 = makePkce()
  const listener2 = spawnListener(dll, state2)
  const listen2 = await listener2.listening
  assert.notEqual(listen2.port, listen1.port, 'Incremental consent must allocate a fresh ephemeral port')

  const authUrl2 = new URL('/authorize', idp.origin)
  authUrl2.searchParams.set('response_type', 'code')
  authUrl2.searchParams.set('client_id', 'longe')
  authUrl2.searchParams.set('redirect_uri', listen2.redirectUri)
  authUrl2.searchParams.set('scope', 'dengxia:read dengxia:works')
  authUrl2.searchParams.set('resource', 'https://works.example')
  authUrl2.searchParams.set('state', state2)
  authUrl2.searchParams.set('code_challenge', pkce2.challenge)
  authUrl2.searchParams.set('code_challenge_method', 'S256')

  await page.goto(authUrl2.toString())
  // Same browser session -> skips password entry, shows passwordless incremental consent!
  assert.equal(await page.locator('#stage').textContent(), '免密增量同意')
  assert.equal(await page.locator('#pass').count(), 0)
  await page.locator('#approve').click()
  await page.locator('#done').waitFor()

  const close2 = await listener2.closed
  await listener2.exit
  assert.equal(close2.status, 'ok')
  assert.equal(close2.portReleased, true)
  assert.equal(await isPortRefused(listen1.port), true, 'Port P1 remains closed')
  assert.equal(await isPortRefused(listen2.port), true, `Port P2=${listen2.port} must be closed immediately`)

  const token2Res = await fetch(`${idp.origin}/token`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/x-www-form-urlencoded' },
    body: new URLSearchParams({
      grant_type: 'authorization_code',
      client_id: 'longe',
      code: close2.code,
      redirect_uri: listen2.redirectUri,
      code_verifier: pkce2.verifier
    })
  })
  assert.equal(token2Res.status, 200)
  const token2 = await token2Res.json()
  assert.equal(token2.audience, 'https://works.example')
  assert.equal(token2.scope, 'dengxia:read dengxia:works')
  assert.notEqual(token2.refresh_token, token1.refresh_token)

  // 4. Timeout cleanup verification: no callback arrives -> listener closes on timeout & releases port
  const listener3 = spawnListener(dll, 'st3_timeout', 400)
  const listen3 = await listener3.listening
  const close3 = await listener3.closed
  await listener3.exit
  assert.equal(close3.status, 'timeout')
  assert.equal(close3.portReleased, true)
  assert.equal(await isPortRefused(listen3.port), true, `Timeout port P3=${listen3.port} must be released`)

  console.log('\n[M15 #329 Item 4 OAuth Loopback Probe Summary]')
  console.log('  Bind probe:', JSON.stringify(bindReport))
  console.log(`  Round 1 (initial login):       P1=${listen1.port}, wrongStateRejected=${close1.rejectedWrongState}, released=${close1.portReleased}, aud=${token1.audience}`)
  console.log(`  Round 2 (incremental consent): P2=${listen2.port}, passwordless=true, released=${close2.portReleased}, aud=${token2.audience}`)
  console.log(`  Round 3 (timeout cleanup):     P3=${listen3.port}, status=${close3.status}, released=${close3.portReleased}`)
})
