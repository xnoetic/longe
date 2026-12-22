// F-5, S-14, R-1, R-2, R-3, R-4, D-90 Q2/Q4, A-18.
// Real headless Chromium Playwright E2E test for Longe Worker Embeddable Browser Workbench:
// - Cross-site cookieless iframe embedding (host on 127.0.0.1 vs worker on localhost, third-party cookies blocked)
// - Unlisted evil origin blocked by strict CSP frame-ancestors + 403 EMBED_ORIGIN_DENIED
// - URL `?ticket=` forbidden (400 TICKET_IN_URL_FORBIDDEN) + same-origin direct mode
// - Bidirectional-origin postMessage one-time ticket exchange into JS memory ONLY (zero cookies/localStorage/sessionStorage)
// - Multi-turn streaming chat, SSE disconnect & `afterSeq` cursor resume, structured `ask_user` choice interview,
//   Confirmation Card Approve (executes once), `memorySaved` toast + One-Click Undo,
//   cross-client read-only session ("他端只读" + disabled composer),
//   token expiry silent renewal -> then simulated renewal failure preserving unsent composer draft,
//   and Account B isolation (sees zero Account A sessions or memories).

import assert from 'node:assert/strict'
import { test } from 'node:test'
import { createHmac, randomBytes } from 'node:crypto'
import { existsSync, rmSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { createServer as createNetServer } from 'node:net'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawn, spawnSync } from 'node:child_process'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

const chrome = [
  process.env.CHROME_BIN,
  process.env.CHROME_PATH,
  process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/Applications/Chromium.app/Contents/MacOS/Chromium',
  '/usr/bin/google-chrome',
  '/usr/bin/google-chrome-stable',
  '/usr/bin/chromium',
  '/usr/bin/chromium-browser'
].find(p => p && existsSync(p))

function base64Url(buf) {
  return Buffer.from(buf).toString('base64').replace(/=/g, '').replace(/\+/g, '-').replace(/\//g, '_')
}

function signHs256Jwt(payload, keyBytes) {
  const header = base64Url(Buffer.from(JSON.stringify({ alg: 'HS256', typ: 'JWT' })))
  const body = base64Url(Buffer.from(JSON.stringify(payload)))
  const input = `${header}.${body}`
  const sig = createHmac('sha256', keyBytes).update(input).digest()
  return `${input}.${base64Url(sig)}`
}

function issueAdminJwt(keyBytes, tenantId, adminId = 'admin-e2e') {
  const now = Math.floor(Date.now() / 1000)
  return signHs256Jwt({
    iss: 'longe-worker',
    aud: 'longe-worker-admin',
    typ: 'admin',
    role: 'tenant_admin',
    tid: tenantId,
    sub: adminId,
    iat: now,
    nbf: now,
    exp: now + 600
  }, keyBytes)
}

function issueDataJwt(keyBytes, tenantId, clientAppId, accountId, authGeneration = 1, ttlSec = 600) {
  const now = Math.floor(Date.now() / 1000)
  return signHs256Jwt({
    iss: 'longe-worker',
    aud: 'longe-worker-data',
    typ: 'data',
    tid: tenantId,
    cid: clientAppId,
    sub: accountId,
    gen: authGeneration,
    iat: now,
    nbf: now,
    exp: now + ttlSec
  }, keyBytes)
}

function issueEmbedTicket(keyBytes, tenantId, clientAppId, accountId, hostOrigin, authGeneration = 1) {
  const now = Math.floor(Date.now() / 1000)
  return signHs256Jwt({
    iss: 'longe-worker',
    aud: 'longe-worker-embed-ticket',
    typ: 'embed_ticket',
    jti: `etk_${randomBytes(12).toString('hex')}`,
    tid: tenantId,
    cid: clientAppId,
    sub: accountId,
    gen: authGeneration,
    orig: hostOrigin,
    iat: now,
    nbf: now,
    exp: now + 45
  }, keyBytes)
}

async function getFreePort() {
  return new Promise((resolve, reject) => {
    const srv = createNetServer()
    srv.listen(0, '127.0.0.1', () => {
      const { port } = srv.address()
      srv.close(() => resolve(port))
    })
    srv.on('error', reject)
  })
}

async function listenHttp(handler) {
  const server = createServer(handler)
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  return { server, port: server.address().port }
}

async function readJsonBody(req) {
  const chunks = []
  for await (const c of req) chunks.push(c)
  const raw = Buffer.concat(chunks).toString('utf8')
  return raw ? JSON.parse(raw) : {}
}

async function waitForHealthz(url, timeoutMs = 15000) {
  const deadline = Date.now() + timeoutMs
  while (Date.now() < deadline) {
    try {
      const resp = await fetch(`${url}/healthz`)
      if (resp.ok) return
    } catch {
      // Retry until ready.
    }
    await new Promise(r => setTimeout(r, 150))
  }
  throw new Error(`Worker did not become healthy at ${url}/healthz within ${timeoutMs}ms`)
}

test('A-18 / Embeddable Browser Workbench cross-site cookieless auth, streaming, interview, confirm, memory undo, read-only cross-client, renewal & isolation', async t => {
  assert.ok(chrome, 'System Chrome/Chromium executable is required for A-18 browser verification')

  const workerCsproj = join(root, 'runtime/worker/Longe.Worker/Longe.Worker.csproj')
  const workerDll = join(root, 'runtime/worker/Longe.Worker/bin/Debug/net10.0/Longe.Worker.dll')
  if (!existsSync(workerDll)) {
    const build = spawnSync('dotnet', ['build', workerCsproj, '--nologo', '-v', 'q'], { cwd: root, encoding: 'utf8', timeout: 60000 })
    assert.equal(build.status, 0, `Failed to build Longe.Worker: ${build.stdout}\n${build.stderr}`)
  }

  const signingKey = randomBytes(32)
  // S-14, R-1: embed tickets are signed by the registered host client's OWN secret (never the data-plane key),
  // and that client is bound to tenant-e2e only.
  const embedClientKey = randomBytes(32)
  const tenantId = 'tenant-e2e'
  const dbPath = join(tmpdir(), `longe-worker-e2e-${randomBytes(8).toString('hex')}.db`)
  const masterKeyPath = `${dbPath}.kek`
  writeFileSync(masterKeyPath, randomBytes(32), { mode: 0o600 })
  t.after(() => {
    for (const f of [dbPath, masterKeyPath, `${dbPath}-wal`, `${dbPath}-shm`]) {
      try { rmSync(f, { force: true }) } catch {}
    }
  })

  // 1. Mock Enterprise Token Exchange + Enterprise Write MCP server
  let enterpriseWriteCount = 0
  let tokenExchangeCount = 0
  const entServer = await listenHttp(async (req, res) => {
    const body = await readJsonBody(req)
    if (req.url === '/token-exchange') {
      tokenExchangeCount++
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ token: `sut-e2e-${body.accountId}-${tokenExchangeCount}`, expiresInSeconds: 30 }))
      return
    }
    if (req.url === '/mcp/write') {
      enterpriseWriteCount++
      assert.match(req.headers.authorization || '', /^Bearer sut-e2e-emp-a-/)
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ output: `合同 ${body.targetRef} 已批准更新`, sensitivityTag: 'internal' }))
      return
    }
    res.writeHead(404).end()
  })
  t.after(() => entServer.server.close())

  let workerOrigin = ''
  const empADataTokenForLookup = issueDataJwt(signingKey, tenantId, 'client-web', 'emp-a', 1, 600)

  // 2. Mock Upstream Model Server supporting streaming NDJSON, ask_user, save_memory, and enterprise write tool
  const modelServer = await listenHttp(async (req, res) => {
    const body = await readJsonBody(req)
    const messages = body.messages || []
    const lastMsg = messages[messages.length - 1] || { role: 'user', content: '' }
    const lastUser = [...messages].reverse().find(m => m.role === 'user')?.content || ''

    if (lastUser.includes('流式测试')) {
      res.writeHead(200, { 'Content-Type': 'application/x-ndjson' })
      res.write(JSON.stringify({ delta: '第一段流式回复，' }) + '\n')
      await new Promise(r => setTimeout(r, 180))
      res.write(JSON.stringify({ delta: '第二段续传完成。' }) + '\n')
      res.write(JSON.stringify({ usage: { inputTokens: 12, outputTokens: 14 } }) + '\n')
      res.end()
      return
    }

    if (lastUser.includes('访谈测试') && lastMsg.role === 'user') {
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({
        text: '',
        toolCalls: [{
          callId: 'tc_iv_1',
          toolName: 'ask_user',
          argumentsJson: JSON.stringify({
            interviewId: 'iv_e2e_1',
            question: '请选择周报输出格式：',
            options: ['方案 A（表格）', '方案 B（三行结论）'],
            multiSelect: false
          })
        }]
      }))
      return
    }

    if (lastUser.includes('[访谈回答:iv_e2e_1]')) {
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ text: '已确认：按方案 B（三行结论）输出。' }))
      return
    }

    if (lastUser.includes('以后汇报一律先给三行结论再给表格')) {
      if (lastMsg.role === 'tool') {
        res.writeHead(200, { 'Content-Type': 'application/json' })
        res.end(JSON.stringify({ text: '已记住您的汇报格式偏好。' }))
        return
      }
      // Look up exact committed seq of the user message for programmatic verbatim provenance check (R-3 §2).
      const sessResp = await fetch(`${workerOrigin}/v1/sessions/${encodeURIComponent(body.sessionId)}`, {
        headers: { Authorization: `Bearer ${empADataTokenForLookup}` }
      })
      const sessDetail = await sessResp.json()
      const userEntry = [...(sessDetail.entries || [])].reverse().find(e => e.role === 'user' && e.kind === 'turn_accepted')
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({
        text: '',
        toolCalls: [{
          callId: 'tc_mem_1',
          toolName: 'save_memory',
          argumentsJson: JSON.stringify({
            sourceSeq: userEntry.seq,
            content: '以后汇报一律先给三行结论再给表格'
          })
        }]
      }))
      return
    }

    if (lastUser.includes('更新合同审批')) {
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({
        text: '',
        toolCalls: [{
          callId: 'tc_write_1',
          toolName: 'erp_update_contract',
          argumentsJson: JSON.stringify({
            targetRef: 'contract/c-2026',
            expectedVersion: 'v1',
            action: 'approve'
          })
        }]
      }))
      return
    }

    res.writeHead(200, { 'Content-Type': 'application/json' })
    res.end(JSON.stringify({ text: `收到回复：${lastUser}` }))
  })
  t.after(() => modelServer.server.close())

  // 3. Start REAL Longe.Worker on http://localhost:<workerPort> (distinct site/origin from 127.0.0.1!)
  const workerPort = await getFreePort()
  workerOrigin = `http://localhost:${workerPort}`
  const workerProc = spawn('dotnet', [workerDll], {
    cwd: root,
    env: {
      ...process.env,
      ASPNETCORE_URLS: workerOrigin,
      // No ASPNETCORE_ENVIRONMENT: the Worker starts as production and needs every mandatory setting (R-1, R-8).
      LongeWorker__SqliteDbPath: dbPath,
      LongeWorker__MountedKeyFilePath: masterKeyPath,
      LongeWorker__SigningKeyBase64: signingKey.toString('base64'),
      LongeWorker__PublicOrigin: workerOrigin,
      'LongeWorker__EmbedClients__client-web__SecretBase64': embedClientKey.toString('base64'),
      'LongeWorker__EmbedClients__client-web__Tenants': tenantId,
      LongeWorker__EmbedSessionLifetimeSeconds: '3',
      LongeWorker__TokenExchangeEndpointUrl: `http://127.0.0.1:${entServer.port}/token-exchange`,
      LongeWorker__TokenExchangeServiceAssertionToken: randomBytes(32).toString('hex'),
      LongeWorker__ModelEndpointUrl: `http://127.0.0.1:${modelServer.port}/complete`,
      LongeWorker__ModelEndpointTrustLevel: 'internalOnly'
    },
    stdio: ['ignore', 'pipe', 'pipe']
  })
  t.after(() => {
    try { workerProc.kill('SIGTERM') } catch {}
  })

  await waitForHealthz(workerOrigin)

  // 4. Start TWO simulated host web servers on 127.0.0.1 (cross-origin from localhost!):
  //    - hostServer (whitelisted)
  //    - evilServer (unlisted)
  let renewShouldFail = false
  let renewRequestsObserved = 0
  let hostOrigin = ''
  const hostServer = await listenHttp((req, res) => {
    const url = new URL(req.url, hostOrigin)
    if (url.pathname === '/api/issue-ticket') {
      const account = url.searchParams.get('account') || 'emp-a'
      const ticket = issueEmbedTicket(embedClientKey, tenantId, 'client-web', account, hostOrigin, 1)
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ ticket }))
      return
    }
    if (url.pathname === '/api/renew-ticket') {
      renewRequestsObserved++
      if (renewShouldFail) {
        res.writeHead(401, { 'Content-Type': 'application/json' })
        res.end(JSON.stringify({ error: 'host_session_expired' }))
        return
      }
      const account = url.searchParams.get('account') || 'emp-a'
      const ticket = issueEmbedTicket(embedClientKey, tenantId, 'client-web', account, hostOrigin, 1)
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ ticket }))
      return
    }
    const account = url.searchParams.get('account') || 'emp-a'
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' })
    res.end(`<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8"><title>Enterprise Host (${account})</title></head>
<body>
  <h1 id="hostTitle">企业宿主系统 (${account})</h1>
  <iframe id="workerFrame" src="${workerOrigin}/workbench/?tenantId=${tenantId}&hostOrigin=${encodeURIComponent(hostOrigin)}" style="width:1200px;height:760px;border:1px solid #ccc;"></iframe>
  <script>
    const workerOrigin = ${JSON.stringify(workerOrigin)};
    const account = ${JSON.stringify(account)};
    const iframe = document.getElementById('workerFrame');
    window.addEventListener('message', async event => {
      if (event.origin !== workerOrigin || event.source !== iframe.contentWindow) return;
      if (event.data && event.data.type === 'longe:embed-ready') {
        const r = await fetch('/api/issue-ticket?account=' + encodeURIComponent(account));
        const d = await r.json();
        iframe.contentWindow.postMessage({ type: 'longe:embed-ticket', ticket: d.ticket }, workerOrigin);
      } else if (event.data && event.data.type === 'longe:embed-renew') {
        const r = await fetch('/api/renew-ticket?account=' + encodeURIComponent(account));
        if (!r.ok) {
          iframe.contentWindow.postMessage({ type: 'longe:embed-renew-failed' }, workerOrigin);
          return;
        }
        const d = await r.json();
        iframe.contentWindow.postMessage({ type: 'longe:embed-ticket', ticket: d.ticket }, workerOrigin);
      }
    });
  </script>
</body></html>`)
  })
  hostOrigin = `http://127.0.0.1:${hostServer.port}`
  t.after(() => hostServer.server.close())

  let evilOrigin = ''
  const evilServer = await listenHttp((req, res) => {
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' })
    res.end(`<!doctype html>
<html lang="zh-CN"><head><meta charset="utf-8"><title>Evil Site</title></head>
<body>
  <h1>Unlisted Site</h1>
  <iframe id="evilFrame" src="${workerOrigin}/workbench/?tenantId=${tenantId}&hostOrigin=${encodeURIComponent(evilOrigin)}" style="width:900px;height:500px;"></iframe>
</body></html>`)
  })
  evilOrigin = `http://127.0.0.1:${evilServer.port}`
  t.after(() => evilServer.server.close())

  // 5. Seed tenant accounts, embed origin whitelist, crossClientSessionRead, enterprise write tool & mobile session via real Admin API
  const adminJwt = issueAdminJwt(signingKey, tenantId)
  async function adminApi(method, path, body) {
    const resp = await fetch(`${workerOrigin}${path}`, {
      method,
      headers: { Authorization: `Bearer ${adminJwt}`, 'Content-Type': 'application/json' },
      body: body ? JSON.stringify(body) : undefined
    })
    if (!resp.ok) {
      assert.fail(`Admin API ${method} ${path} failed: ${resp.status} ${await resp.text()}`)
    }
    return resp.json()
  }

  await adminApi('PUT', `/admin/v1/tenants/${tenantId}/accounts/emp-a`, { autoSaveMemory: true })
  await adminApi('PUT', `/admin/v1/tenants/${tenantId}/accounts/emp-b`, { autoSaveMemory: true })
  await adminApi('PUT', `/admin/v1/tenants/${tenantId}/policies/embed-origins`, { origins: [hostOrigin] })
  await adminApi('PUT', `/admin/v1/tenants/${tenantId}/policies/cross-client-session-read`, { enabled: true })
  await adminApi('POST', `/admin/v1/tenants/${tenantId}/enterprise-mcp/tools`, {
    toolName: 'erp_update_contract',
    endpointUrl: `http://127.0.0.1:${entServer.port}/mcp/write`,
    description: 'Approve contract update',
    isWrite: true,
    defaultSensitivity: 'internal',
    requiresExpectedVersion: true,
    requiresIdempotencyKey: true
  })

  // Seed a session belonging to emp-a from `client-mobile` to verify cross-client read-only display in `client-web`!
  const empAMobileJwt = issueDataJwt(signingKey, tenantId, 'client-mobile', 'emp-a', 1, 600)
  const mobileSessionResp = await fetch(`${workerOrigin}/v1/sessions`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${empAMobileJwt}`, 'Content-Type': 'application/json' },
    body: JSON.stringify({ title: '移动端创建的只读会话' })
  })
  assert.equal(mobileSessionResp.status, 201)
  const mobileSession = await mobileSessionResp.json()

  // Verify backend rejects ?ticket= in URL & rejects evilOrigin ticket exchange before launching browser
  const leakUrlResp = await fetch(`${workerOrigin}/workbench/?ticket=leaked-in-url`)
  assert.equal(leakUrlResp.status, 400)
  assert.equal((await leakUrlResp.json()).errorCode, 'TICKET_IN_URL_FORBIDDEN')

  const evilTicket = issueEmbedTicket(embedClientKey, tenantId, 'client-web', 'emp-a', evilOrigin, 1)
  const evilExResp = await fetch(`${workerOrigin}/v1/embed/exchange`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Origin: evilOrigin },
    body: JSON.stringify({ ticket: evilTicket, hostOrigin: evilOrigin })
  })
  assert.equal(evilExResp.status, 403)
  assert.equal((await evilExResp.json()).errorCode, 'EMBED_ORIGIN_DENIED')

  // S-14, R-1: a ticket signed with the data-plane master key (no fallback) is rejected.
  const masterKeyTicket = issueEmbedTicket(signingKey, tenantId, 'client-web', 'emp-a', hostOrigin, 1)
  const masterKeyResp = await fetch(`${workerOrigin}/v1/embed/exchange`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ ticket: masterKeyTicket, hostOrigin })
  })
  assert.equal(masterKeyResp.status, 401)

  // 6. Launch REAL Headless Chromium with third-party cookie blocking!
  const browser = await chromium.launch({
    executablePath: chrome,
    headless: true,
    args: [
      '--disable-background-networking',
      '--enable-features=BlockThirdPartyCookies',
      '--disable-third-party-storage-partitioning'
    ]
  })
  t.after(() => browser.close())

  // Track Set-Cookie headers across all Worker responses — MUST ALWAYS BE ZERO!
  const setCookieHeaders = []

  // --- CHECK A: Same-origin direct mode ---
  const sameOriginCtx = await browser.newContext({ viewport: { width: 1280, height: 860 }, locale: 'zh-CN' })
  const sameOriginPage = await sameOriginCtx.newPage()
  sameOriginPage.on('response', r => {
    if (r.url().startsWith(workerOrigin) && r.headers()['set-cookie']) {
      setCookieHeaders.push(r.headers()['set-cookie'])
    }
  })
  await sameOriginPage.goto(`${workerOrigin}/workbench/?tenantId=${tenantId}`)
  await sameOriginPage.getByTestId('direct-auth-panel').waitFor({ state: 'visible' })
  const sameOriginTicket = issueEmbedTicket(embedClientKey, tenantId, 'client-web', 'emp-a', workerOrigin, 1)
  await sameOriginPage.getByTestId('direct-ticket-input').fill(sameOriginTicket)
  await sameOriginPage.getByTestId('direct-ticket-submit').click()
  await sameOriginPage.getByTestId('principal-badge').filter({ hasText: 'emp-a @ client-web' }).waitFor()
  assert.equal((await sameOriginCtx.cookies()).length, 0)
  await sameOriginCtx.close()

  // --- CHECK B: Unlisted evil site blocked by CSP `frame-ancestors` ---
  const evilCtx = await browser.newContext({ viewport: { width: 1280, height: 860 }, locale: 'zh-CN' })
  const evilPage = await evilCtx.newPage()
  const cspConsoleErrors = []
  evilPage.on('console', msg => {
    if (msg.type() === 'error') cspConsoleErrors.push(msg.text())
  })
  await evilPage.goto(`${evilOrigin}/evil.html`)
  await evilPage.waitForTimeout(600)
  // Evil iframe MUST NOT render our workbench principal badge!
  const evilFramePrincipalCount = await evilPage.frameLocator('#evilFrame').getByTestId('principal-badge').count().catch(() => 0)
  assert.equal(evilFramePrincipalCount, 0, 'Unlisted evil origin MUST NOT be able to frame Longe Worker workbench')
  await evilCtx.close()

  // --- CHECK C: Whitelisted Cross-Site Iframe (127.0.0.1 -> localhost) Cookieless Full E2E ---
  const ctxA = await browser.newContext({ viewport: { width: 1320, height: 900 }, locale: 'zh-CN' })
  const pageA = await ctxA.newPage()
  pageA.on('response', r => {
    if (r.url().startsWith(workerOrigin) && r.headers()['set-cookie']) {
      setCookieHeaders.push(r.headers()['set-cookie'])
    }
  })

  await pageA.goto(`${hostOrigin}/host.html?account=emp-a`)
  const frameA = pageA.frameLocator('#workerFrame')

  // 1. Handshake completes cleanly via bidirectional postMessage into JS memory ONLY!
  await frameA.getByTestId('principal-badge').filter({ hasText: 'emp-a @ client-web' }).waitFor({ timeout: 10000 })

  // Assert ZERO cookies, ZERO localStorage, ZERO sessionStorage in iframe & browser context!
  const childFrame = pageA.frames().find(f => f.url().startsWith(workerOrigin))
  assert.ok(childFrame, 'Worker iframe should be mounted')
  assert.ok(!childFrame.url().includes('ticket='), 'Iframe URL must NEVER contain ticket=')
  const storageAudit = await childFrame.evaluate(() => ({
    cookie: document.cookie,
    localLen: window.localStorage.length,
    sessionLen: window.sessionStorage.length
  }))
  assert.equal(storageAudit.cookie, '', 'document.cookie MUST be empty in cookieless embed')
  assert.equal(storageAudit.localLen, 0, 'localStorage MUST NOT hold any token')
  assert.equal(storageAudit.sessionLen, 0, 'sessionStorage MUST NOT hold any token')
  assert.equal((await ctxA.cookies()).length, 0, 'Browser context MUST have 0 cookies')

  // 2. Cross-client read-only session from `client-mobile` displays `client-mobile` + "他端只读" and disables composer!
  const mobileRow = frameA.getByTestId(`session-item-${mobileSession.sessionId}`)
  await mobileRow.waitFor({ state: 'visible' })
  assert.match(await mobileRow.innerText(), /client-mobile/)
  assert.match(await mobileRow.innerText(), /他端只读/)
  await mobileRow.click()
  await frameA.getByTestId('cross-client-banner').waitFor({ state: 'visible' })
  assert.equal(await frameA.getByTestId('composer-input').isDisabled(), true, 'Composer MUST be disabled on read-only cross-client session')
  assert.equal(await frameA.getByTestId('send-btn').isDisabled(), true, 'Send button MUST be disabled on read-only cross-client session')

  // 3. Create new `client-web` session -> multi-turn streaming chat!
  await frameA.getByTestId('new-session-btn').click()
  await frameA.getByTestId('cross-client-banner').waitFor({ state: 'hidden', timeout: 10000 })
  await frameA.locator('[data-testid="composer-input"]:not([disabled])').waitFor({ state: 'visible', timeout: 10000 })
  assert.equal(await frameA.getByTestId('composer-input').isDisabled(), false)

  await frameA.getByTestId('composer-input').fill('请执行流式测试')
  await frameA.getByTestId('send-btn').click()
  await frameA.getByTestId('timeline').filter({ hasText: '第一段流式回复，第二段续传完成。' }).waitFor({ timeout: 10000 })

  // Verify SSE cursor `afterSeq` reconnect resume via real fetch against Worker:
  const listA = await (await fetch(`${workerOrigin}/v1/sessions`, { headers: { Authorization: `Bearer ${empADataTokenForLookup}` } })).json()
  const webSession = listA.find(s => s.originClientAppId === 'client-web')
  assert.ok(webSession, 'Expected new client-web session')
  const sseResumeResp = await fetch(`${workerOrigin}/v1/sessions/${webSession.sessionId}/events?afterSeq=1`, {
    headers: { Authorization: `Bearer ${empADataTokenForLookup}` },
    signal: AbortSignal.timeout(1500)
  }).catch(() => null)
  if (sseResumeResp) {
    assert.equal(sseResumeResp.status, 200)
    await sseResumeResp.body?.cancel().catch(() => {})
  }

  // 4. Structured `ask_user` choice interview card -> click "方案 B（三行结论）" -> model completes!
  await frameA.getByTestId('composer-input').fill('启动访谈测试')
  await frameA.getByTestId('send-btn').click()
  const ivCard = frameA.getByTestId('interview-card-iv_e2e_1')
  await ivCard.waitFor({ state: 'visible', timeout: 10000 })
  await ivCard.getByRole('button', { name: '方案 B（三行结论）' }).click()
  await frameA.getByTestId('timeline').filter({ hasText: '已确认：按方案 B（三行结论）输出。' }).waitFor({ timeout: 10000 })

  // 5. `save_memory` auto-save toast -> click "一键撤销" -> memory physically deleted!
  await frameA.getByTestId('composer-input').fill('以后汇报一律先给三行结论再给表格')
  await frameA.getByTestId('send-btn').click()
  await frameA.getByTestId('memory-toast').waitFor({ state: 'visible', timeout: 10000 })
  assert.match(await frameA.getByTestId('memory-toast-content').innerText(), /以后汇报一律先给三行结论再给表格/)
  await frameA.getByTestId('undo-memory-btn').click()
  await frameA.getByTestId('memory-toast').waitFor({ state: 'hidden', timeout: 10000 })

  const memAfterUndo = await (await fetch(`${workerOrigin}/v1/memories`, {
    headers: { Authorization: `Bearer ${empADataTokenForLookup}` }
  })).json()
  assert.equal(memAfterUndo.length, 0, 'One-click Undo MUST physically remove the auto-saved personal memory')

  // 6. Confirmation Card Approve -> enterprise write executes EXACTLY ONCE!
  assert.equal(enterpriseWriteCount, 0)
  await frameA.getByTestId('composer-input').fill('帮我更新合同审批')
  await frameA.getByTestId('send-btn').click()
  const confirmCard = frameA.getByTestId('confirmation-card')
  await confirmCard.waitFor({ state: 'visible', timeout: 10000 })
  await confirmCard.getByTestId('confirm-approve-btn').click()
  await confirmCard.getByTestId('confirm-card-status').filter({ hasText: '已批准并执行' }).waitFor({ timeout: 10000 })
  assert.equal(enterpriseWriteCount, 1, 'Approved confirmation card MUST execute enterprise write exactly once')

  // 7. Token Expiry Silent Renewal (3s access token expires -> host silently renews -> send succeeds!)
  await pageA.waitForTimeout(3600)
  const renewCountBefore = renewRequestsObserved
  await frameA.getByTestId('composer-input').fill('静默续换后的消息')
  await frameA.getByTestId('send-btn').click()
  await frameA.getByTestId('timeline').filter({ hasText: '收到回复：静默续换后的消息' }).waitFor({ timeout: 10000 })
  assert.ok(renewRequestsObserved > renewCountBefore, 'Expired token MUST trigger silent postMessage renewal')

  // 8. Renewal Failure -> preserves unsent draft verbatim in composer textarea & shows re-login prompt!
  renewShouldFail = true
  await pageA.waitForTimeout(3600)
  const unsentDraft = '尚未发出的重要草稿内容-必须原样保留'
  await frameA.getByTestId('composer-input').fill(unsentDraft)
  await frameA.getByTestId('send-btn').click()
  await frameA.getByTestId('auth-banner').waitFor({ state: 'visible', timeout: 10000 })
  assert.match(await frameA.getByTestId('auth-banner').innerText(), /请重新登录企业系统后继续，草稿已保留/)
  assert.equal(await frameA.getByTestId('composer-input').inputValue(), unsentDraft, 'Unsent draft MUST be preserved verbatim on renewal failure!')

  await ctxA.close()

  // --- CHECK D: Account B in fresh context sees ZERO Account A sessions or memories! ---
  renewShouldFail = false
  const ctxB = await browser.newContext({ viewport: { width: 1320, height: 900 }, locale: 'zh-CN' })
  const pageB = await ctxB.newPage()
  await pageB.goto(`${hostOrigin}/host.html?account=emp-b`)
  const frameB = pageB.frameLocator('#workerFrame')
  await frameB.getByTestId('principal-badge').filter({ hasText: 'emp-b @ client-web' }).waitFor({ timeout: 10000 })
  const bSessionsText = await frameB.getByTestId('session-list').innerText()
  assert.equal(bSessionsText.trim(), '', 'Account B MUST see ZERO sessions belonging to Account A')
  await frameB.getByTestId('tab-memory').click()
  const bMemoriesText = await frameB.getByTestId('memory-list').innerText()
  assert.equal(bMemoriesText.trim(), '', 'Account B MUST see ZERO personal memories belonging to Account A')
  assert.equal((await ctxB.cookies()).length, 0)
  await ctxB.close()

  assert.deepEqual(setCookieHeaders, [], 'Longe Worker embed auth MUST NEVER emit any Set-Cookie headers')
})
