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
import { randomBytes } from 'node:crypto'
import { rmSync, writeFileSync } from 'node:fs'
import { readFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawn } from 'node:child_process'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import {
  chrome, enterpriseMcp, ensureWorkerDll, getFreePort, issueAdminJwt, issueDataJwt, issueEmbedTicket, listenHttp, readJsonBody,
  startWorkbench, toolText, waitForHealthz, withoutSourceSeq
} from './worker-embed-harness.mjs'

// The help-index table of workbench S-33.
const liupeiTable = `\`\`\`liupei-graph
{"goal":{"id":"U","name":"新旧标题都只找到新页"},
 "factors":[{"id":"K","name":"旧条目"},{"id":"G","name":"别名表"},{"id":"N","name":"新页"}],
 "links":[{"from":"K","to":"U","effect":"hinders","state":"effective"},{"from":"K","to":"G","effect":"helps","state":"effective"},
  {"from":"G","to":"U","effect":"helps","state":"effective"},{"from":"N","to":"U","effect":"helps","state":"effective"},
  {"from":"U","to":"G","effect":"unknown","state":"unknown"}],
 "remedies":[{"factor":"K","via":"G","action":"旧标题留作指向新页的别名，撤下旧正文"}],"protect":["旧正文不得出现"],"budget":3}
\`\`\``

test('A-18 / Embeddable Browser Workbench cross-site cookieless auth, streaming, interview, confirm, memory undo, read-only cross-client, renewal & isolation', async t => {
  assert.ok(chrome, 'System Chrome/Chromium executable is required for A-18 browser verification')

  const workerDll = ensureWorkerDll()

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
  const erp = enterpriseMcp((params, req) => {
    enterpriseWriteCount++
    assert.match(req.headers.authorization || '', /^Bearer sut-e2e-emp-a-/)
    return toolText(`合同 ${params._meta['io.github.xnoetic.longe/write'].targetRef} 已批准更新`, { sensitivity: 'internal' })
  })
  const entServer = await listenHttp(async (req, res) => {
    const body = await readJsonBody(req)
    if (req.url === '/token-exchange') {
      tokenExchangeCount++
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ token: `sut-e2e-${body.accountId}-${tokenExchangeCount}`, expiresInSeconds: 30 }))
      return
    }
    if (req.url === '/mcp/write') return erp(req, res, body)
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
      // R-3 §2: cite the message by the number the model was given with it.
      const sourceSeq = Number(/^\[sourceSeq=(\d+)\]\n/.exec(lastUser)?.[1])
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({
        text: '',
        toolCalls: [{
          callId: 'tc_mem_1',
          toolName: 'save_memory',
          argumentsJson: JSON.stringify({
            sourceSeq,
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
    res.end(JSON.stringify({ text: `收到回复：${withoutSourceSeq(lastUser)}` }))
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

  // The `afterSeq` cursor resumes inside the retained window: the stream opens as a delta and replays what followed.
  // Reconnects of the page itself are covered by the page-level tests below.
  const listA = await (await fetch(`${workerOrigin}/v1/sessions`, { headers: { Authorization: `Bearer ${empADataTokenForLookup}` } })).json()
  const webSession = listA.find(s => s.originClientAppId === 'client-web')
  assert.ok(webSession, 'Expected new client-web session')
  const webDetail = await (await fetch(`${workerOrigin}/v1/sessions/${webSession.sessionId}`, { headers: { Authorization: `Bearer ${empADataTokenForLookup}` } })).json()
  const sseAbort = new AbortController()
  const sseTimeout = setTimeout(() => sseAbort.abort(), 5000)
  const sseResumeResp = await fetch(`${workerOrigin}/v1/sessions/${webSession.sessionId}/events?afterSeq=${encodeURIComponent(`${webDetail.eventEpoch}:1`)}`, {
    headers: { Authorization: `Bearer ${empADataTokenForLookup}` },
    signal: sseAbort.signal
  })
  assert.equal(sseResumeResp.status, 200)
  let sseText = ''
  const sseDecoder = new TextDecoder()
  for await (const chunk of sseResumeResp.body) {
    sseText += sseDecoder.decode(chunk, { stream: true })
    if (sseText.includes('event: turn.completed')) break
  }
  clearTimeout(sseTimeout)
  assert.match(sseText, /event: cursor\.attached/)
  assert.match(sseText, new RegExp(`id: ${webDetail.eventEpoch}:2\\n`))
  assert.doesNotMatch(sseText, new RegExp(`id: ${webDetail.eventEpoch}:1\\n`))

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
  // The server ends the stream with its token, so the page renews on its own, before anything is sent.
  const renewCountBefore = renewRequestsObserved
  await pageA.waitForTimeout(3600)
  await frameA.getByTestId('composer-input').fill('静默续换后的消息')
  await frameA.getByTestId('send-btn').click()
  await frameA.getByTestId('timeline').filter({ hasText: '收到回复：静默续换后的消息' }).waitFor({ timeout: 10000 })
  assert.ok(renewRequestsObserved > renewCountBefore, 'Expired token MUST trigger silent postMessage renewal')

  // 8. Renewal Failure -> preserves unsent draft verbatim in composer textarea & shows re-login prompt!
  // The stream ends with the token, so the prompt appears on its own while the draft is still being written.
  const unsentDraft = '尚未发出的重要草稿内容-必须原样保留'
  await frameA.getByTestId('composer-input').fill(unsentDraft)
  renewShouldFail = true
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

// Page-level cases: everything below goes through the page a person sees, never through a direct API call standing in for it.
test('A-18 / Embedded workbench page behaviour', async t => {
  const wb = await startWorkbench(t)
  const { state, api, admin, token, open, writes } = wb
  const tokenA = token('emp-a')
  const tokenB = token('emp-b')

  const count = (text, part) => text.split(part).length - 1
  const timelineText = ui => ui.getByTestId('timeline').innerText()
  const createSession = (title, tok = tokenA) => api('POST', '/v1/sessions', tok, { title })
  const say = async (sessionId, text, tok = tokenA) => {
    await api('POST', `/v1/sessions/${sessionId}/turns`, tok, { requestId: `seed_${randomBytes(5).toString('hex')}`, userText: text })
    for (let i = 0; i < 100; i++) {
      const detail = await api('GET', `/v1/sessions/${sessionId}`, tok)
      if (!detail.turnRunning && detail.entries.length > 1) return
      await new Promise(r => setTimeout(r, 50))
    }
    assert.fail('Seeded turn did not finish')
  }
  // By keyboard: on a busy machine Chromium sometimes hands a click over the cross-site frame to the host page's IFRAME
  // element, and the workbench gets no event at all. Keys follow the focus, which is already inside the frame.
  const send = async (ui, text) => {
    await ui.getByTestId('composer-input').fill(text)
    await ui.getByTestId('send-btn').press('Enter')
  }
  const select = async (ui, sessionId) => {
    await ui.getByTestId(`session-item-${sessionId}`).click()
    await ui.locator(`[data-testid="session-item-${sessionId}"][aria-current="true"]`).waitFor()
  }
  // A held route: `reached` resolves when the page asked, `release` lets the real answer through.
  const hold = async (page, pattern, method = 'GET') => {
    let release
    let reached
    const released = new Promise(r => { release = r })
    const arrived = new Promise(r => { reached = r })
    await page.route(pattern, async route => {
      if (route.request().method() !== method) return route.fallback()
      reached()
      await released
      await route.continue().catch(() => {})
    })
    return { release, arrived }
  }
  const poll = async (check, message, timeoutMs = 10000) => {
    const deadline = Date.now() + timeoutMs
    for (;;) {
      if (await check()) return
      if (Date.now() > deadline) assert.fail(message)
      await new Promise(r => setTimeout(r, 50))
    }
  }

  const secretSession = await createSession('甲的薪资会话')
  await say(secretSession.sessionId, '甲的薪资是多少')
  const secondSession = await createSession('甲的第二个会话')
  await say(secondSession.sessionId, '甲的报销明细')
  await api('POST', '/v1/memories', tokenB, { content: '乙自己的偏好' })
  const sessionOfB = await createSession('乙的会话', tokenB)

  await t.test('account switch drops late responses and clears every form, badge and panel', async t => {
    const { page, ui, frame, errors, switchHost } = await open(t)
    await select(ui, secondSession.sessionId)
    await ui.getByTestId('timeline').filter({ hasText: '收到：甲的报销明细' }).waitFor()
    await ui.getByTestId('tab-mcp').click()
    await ui.getByTestId('byok-adder').locator('summary').click()
    await ui.getByTestId('pmcp-adder').locator('summary').click()
    await ui.getByTestId('byok-key-input').fill('sk-of-a')
    await ui.getByTestId('pmcp-credential-input').fill('token-of-a')
    await ui.getByTestId('tab-routines').click()
    await ui.getByTestId('routine-prompt-input').fill('甲的例行提示')
    await ui.getByTestId('tab-memory').click()
    await ui.getByTestId('manual-memory-input').fill('甲的私密背景')
    await ui.getByTestId('composer-input').fill('甲没发出的草稿')
    await ui.getByTestId('incognito-toggle').check()

    const heldSession = await hold(page, `**/v1/sessions/${secretSession.sessionId}`)
    const heldList = await hold(page, '**/v1/memories/export')
    await ui.getByTestId(`session-item-${secretSession.sessionId}`).click()
    await ui.getByTestId('tab-memory').click()
    await ui.getByTestId('tab-memory').click()
    await Promise.all([heldSession.arrived, heldList.arrived])

    state.account = 'emp-b'
    t.after(() => { state.account = 'emp-a' })
    await switchHost()
    await ui.getByTestId('principal-badge').filter({ hasText: 'emp-b @ client-web' }).waitFor()
    await ui.getByTestId(`session-item-${sessionOfB.sessionId}`).waitFor()
    heldSession.release()
    heldList.release()
    await page.waitForTimeout(600)

    const left = await frame.evaluate(() => ({
      fields: [...document.querySelectorAll('input:not([type=checkbox]), textarea')].filter(f => f.value).map(f => `${f.id}=${f.value}`),
      incognito: document.getElementById('incognitoToggle').checked,
      drawerHidden: document.getElementById('inspectorDrawer').hidden,
      text: document.body.textContent
    }))
    assert.deepEqual(left.fields, [], 'No form field may keep the previous person\'s input')
    assert.equal(left.incognito, false)
    assert.equal(left.drawerHidden, true)
    assert.doesNotMatch(left.text, /甲的|薪资|报销/, 'Nothing of account A may remain or arrive late')

    await ui.getByTestId('tab-memory').click()
    await ui.getByTestId('memory-list').filter({ hasText: '乙自己的偏好' }).waitFor()
    assert.deepEqual(errors, [])
  })

  await t.test('a 401 retry never replays a write as a different account', async t => {
    const { page, ui, errors } = await open(t)
    t.after(() => { state.account = 'emp-a' })
    await ui.getByTestId('tab-memory').click()
    const attempts = []
    let expire = true
    await page.route('**/v1/memories', async route => {
      if (route.request().method() !== 'POST') return route.fallback()
      attempts.push(route.request().postDataJSON().content)
      if (!expire) return route.continue()
      expire = false
      await route.fulfill({ status: 401, contentType: 'application/json', body: '{}' })
    })

    // Same person renews: the write goes through once.
    await ui.getByTestId('manual-memory-input').fill('甲续换后保存的偏好')
    await ui.getByTestId('add-memory-btn').click()
    await ui.getByTestId('memory-list').filter({ hasText: '甲续换后保存的偏好' }).waitFor()
    assert.deepEqual(attempts, ['甲续换后保存的偏好', '甲续换后保存的偏好'])

    // The host now answers the renewal with somebody else's ticket.
    expire = true
    state.account = 'emp-b'
    await ui.getByTestId('manual-memory-input').fill('甲的家庭住址')
    await ui.getByTestId('add-memory-btn').click()
    await ui.getByTestId('principal-badge').filter({ hasText: 'emp-b @ client-web' }).waitFor()
    await ui.getByTestId(`session-item-${sessionOfB.sessionId}`).waitFor()
    await page.waitForTimeout(400)
    assert.equal(attempts.length, 3, 'The rejected write must be dropped, not retried')
    for (const tok of [tokenA, tokenB]) {
      const saved = await api('GET', '/v1/memories', tok)
      assert.ok(!saved.some(m => m.content.includes('家庭住址')))
    }
    assert.deepEqual(errors, [])
  })

  await t.test('stream resumes after a drop, a clean close and an unknown cursor without repeating anything', async t => {
    const { page, ui, frame, errors } = await open(t)
    const streams = () => frame.evaluate(() => window.__streams)
    await ui.getByTestId('new-session-btn').click()
    await poll(async () => (await streams()).length >= 2, 'Stream of the new session did not open')
    await ui.locator('[data-testid="send-btn"]:not([disabled])').waitFor()

    // Dropped in the middle of a reply.
    await send(ui, '慢慢说')
    await ui.getByTestId('timeline').filter({ hasText: '第2段。' }).waitFor()
    let opened = (await streams()).length
    await frame.evaluate(() => window.__endStream('error'))
    await poll(async () => (await streams()).length > opened, 'Did not reconnect after an error')
    await ui.getByTestId('stream-status').filter({ hasText: '已完成' }).waitFor()
    let text = await timelineText(ui)
    assert.equal(count(text, '第1段。第2段。第3段。第4段。第5段。第6段。第7段。第8段。'), 1)
    assert.equal(count(text, '第1段。'), 1, 'Backfill must not repeat the reply')
    assert.equal(count(text, '慢慢说'), 1)
    assert.match(decodeURIComponent((await streams()).at(-1)), /afterSeq=[0-9a-f]+:[1-9]\d*$/, 'The opaque epoch:seq cursor is sent back')

    // Closed cleanly by a proxy or a restart: the next reply still arrives.
    opened = (await streams()).length
    await frame.evaluate(() => window.__endStream('close'))
    await send(ui, '断流之后')
    await ui.getByTestId('timeline').filter({ hasText: '收到：断流之后' }).waitFor()
    assert.ok((await streams()).length > opened)

    // A cursor of another epoch is answered with a snapshot, which replaces the transcript instead of adding to it.
    await page.route('**/events?*', route => {
      const url = new URL(route.request().url())
      url.searchParams.set('afterSeq', 'another-epoch:3')
      return route.continue({ url: url.href })
    }, { times: 1 })
    opened = (await streams()).length
    await frame.evaluate(() => window.__endStream('close'))
    await poll(async () => (await streams()).length > opened, 'Did not reconnect for the resync')
    await send(ui, '重对之后')
    await ui.getByTestId('timeline').filter({ hasText: '收到：重对之后' }).waitFor()
    text = await timelineText(ui)
    for (const part of ['第1段。', '收到：断流之后', '收到：重对之后']) assert.equal(count(text, part), 1, part)

    // Signed out and back in as the same person: the stream comes back, the transcript and draft stay.
    state.renew = 'fail'
    t.after(() => { state.renew = 'ok' })
    await page.evaluate(() => window.sendTicket())
    await ui.getByTestId('auth-banner').waitFor()
    assert.equal(await ui.getByTestId('send-btn').isDisabled(), true)
    assert.equal(await ui.getByTestId('new-session-btn').isDisabled(), true)
    assert.equal(await ui.getByTestId('tab-memory').isDisabled(), true)
    await ui.getByTestId('composer-input').fill('重新登录后再发')
    state.renew = 'ok'
    await ui.getByTestId('retry-auth-btn').click()
    await ui.getByTestId('auth-banner').waitFor({ state: 'hidden' })
    await ui.getByTestId('send-btn').click()
    await ui.getByTestId('timeline').filter({ hasText: '收到：重新登录后再发' }).waitFor()
    assert.equal(count(await timelineText(ui), '收到：重对之后'), 1)
    assert.deepEqual(errors, [])
  })

  await t.test('fast session switching only ever shows the selected session', async t => {
    const one = await createSession('会话一')
    const two = await createSession('会话二')
    await say(one.sessionId, '一号内容')
    await say(two.sessionId, '二号内容')
    const { page, ui, errors } = await open(t)
    await select(ui, two.sessionId)
    await ui.getByTestId('composer-input').fill('写给会话二的草稿')
    const held = await hold(page, `**/v1/sessions/${one.sessionId}`)
    await select(ui, one.sessionId)
    await held.arrived
    assert.doesNotMatch(await timelineText(ui), /二号内容/, 'The previous transcript leaves at once')
    assert.equal(await ui.getByTestId('composer-input').inputValue(), '')
    await select(ui, two.sessionId)
    held.release()
    await ui.getByTestId('timeline').filter({ hasText: '收到：二号内容' }).waitFor()
    await page.waitForTimeout(500)
    assert.doesNotMatch(await timelineText(ui), /一号内容/)
    assert.equal(await ui.getByTestId('composer-input').inputValue(), '写给会话二的草稿')

    // A reply requested in one session does not land in the other.
    await send(ui, '慢慢说')
    await ui.getByTestId('timeline').filter({ hasText: '第1段。' }).waitFor()
    await select(ui, one.sessionId)
    await ui.getByTestId('timeline').filter({ hasText: '收到：一号内容' }).waitFor()
    await page.waitForTimeout(2300)
    assert.doesNotMatch(await timelineText(ui), /段。/)
    assert.deepEqual(errors, [])
  })

  await t.test('confirmation card shows the full payload as text and stays final once decided', async t => {
    const session = await createSession('合同会话')
    const { page, ui, frame, errors } = await open(t)
    await select(ui, session.sessionId)
    await ui.locator('[data-testid="send-btn"]:not([disabled])').waitFor()

    // The event carries the content, so the card is complete without a second request.
    const failing = route => route.fulfill({ status: 500, contentType: 'application/json', body: '{}' })
    await page.route('**/decisions', failing)
    await send(ui, '请审批更新合同')
    const card = ui.getByTestId('confirmation-card')
    await card.getByTestId('confirm-approve-btn').waitFor()
    await page.unroute('**/decisions', failing)

    // While the content cannot be read there is nothing to approve.
    let block = true
    const partial = await open(t, {
      before: async other => {
        await other.route('**/decisions', route => block ? failing(route) : route.continue())
        await other.route(`**/v1/sessions/${session.sessionId}`, async route => {
          const resp = await route.fetch()
          const detail = await resp.json()
          for (const entry of detail.entries.filter(e => e.kind === 'confirmation_requested')) {
            entry.payloadJson = JSON.stringify({ ...JSON.parse(entry.payloadJson), payloadJson: undefined })
          }
          await route.fulfill({ response: resp, json: detail })
        })
      }
    })
    await select(partial.ui, session.sessionId)
    const unread = partial.ui.getByTestId('confirmation-card')
    await unread.filter({ hasText: '暂时不能批准' }).waitFor()
    assert.equal(await unread.getByTestId('confirm-approve-btn').count(), 0)
    block = false
    await unread.getByRole('button', { name: '重新读取' }).click()
    await unread.getByTestId('confirm-approve-btn').waitFor()
    await partial.page.close()

    const shown = await card.innerText()
    for (const part of ['erp_update_contract', 'contract/c-2026', 'v1', '98000', '12345678901234567890', '加急', '第二行说明', '<img src=x onerror=alert(1)>']) {
      assert.ok(shown.includes(part), `Card must show ${part}`)
    }
    assert.equal(await frame.evaluate(() => document.querySelectorAll('.payload img').length), 0, 'Payload is text, never markup')

    const before = writes.length
    await card.getByTestId('confirm-approve-btn').click()
    await card.getByTestId('confirm-card-status').filter({ hasText: '已批准并执行' }).waitFor()
    assert.equal(writes.length, before + 1)
    assert.equal(await card.getByRole('button').count(), 0)
    await ui.getByTestId('watermark-badge').filter({ hasText: '机密' }).waitFor()

    await send(ui, '请再审批一次')
    const second = card.nth(1)
    await second.getByTestId('confirm-reject-btn').click()
    await second.getByTestId('confirm-card-status').filter({ hasText: '已拒绝' }).waitFor()
    assert.equal(writes.length, before + 1)

    // The object moved on: the old card is void and a new one carries the new version.
    state.conflictVersion = 'v2'
    await send(ui, '请审批第三次')
    await card.nth(2).getByTestId('confirm-approve-btn').click()
    await card.nth(2).getByTestId('confirm-card-status').filter({ hasText: '版本冲突，已作废' }).waitFor()
    assert.equal(await card.nth(2).getByRole('button').count(), 0)
    assert.match(await card.nth(3).getByTestId('confirm-payload').innerText(), /expectedVersion\s+v2/)
    assert.equal(await card.count(), 4)
    await card.nth(3).getByTestId('confirm-reject-btn').click()
    await card.nth(3).getByTestId('confirm-card-status').filter({ hasText: '已拒绝' }).waitFor()
    assert.equal(writes.length, before + 1)

    // After reopening the page all cards are still there, decided, without buttons.
    const again = await open(t)
    await select(again.ui, session.sessionId)
    const reopened = again.ui.getByTestId('confirmation-card')
    await reopened.nth(3).waitFor()
    assert.equal(await reopened.count(), 4)
    assert.match(await reopened.nth(0).innerText(), /已批准并执行/)
    assert.match(await reopened.nth(0).innerText(), /98000/)
    assert.match(await reopened.nth(1).innerText(), /已拒绝/)
    assert.equal(await reopened.getByRole('button').count(), 0)
    assert.deepEqual([...errors, ...again.errors], [])
  })

  await t.test('answers are laid out from text only, and Enter sends while Shift+Enter breaks the line', async t => {
    const session = await createSession('排版会话')
    const { page, ui, frame, errors } = await open(t)
    await select(ui, session.sessionId)
    await ui.locator('[data-testid="send-btn"]:not([disabled])').waitFor()
    const input = ui.getByTestId('composer-input')
    await input.fill('排版\n\n## 结论')
    await input.press('Shift+Enter')
    await page.keyboard.insertText('- **先办** `a_b`\n- [点我](https://evil.example/) ![图](https://evil.example/x.png)\n\n| 项 | 数 |\n| --- | --- |\n| <b>甲</b> | 2 |\n\n```\n<script>window.__x = 1</script>\n```')
    await input.press('Enter')
    const answer = ui.locator('.msg.assistant .msg-text').last()
    await answer.locator('table').waitFor()
    assert.equal(await input.inputValue(), '')
    assert.equal(await answer.locator('h3').innerText(), '结论')
    assert.equal(await answer.locator('li strong').innerText(), '先办')
    assert.equal(await answer.locator('li code').innerText(), 'a_b')
    assert.equal(await answer.locator('td').first().innerText(), '<b>甲</b>')
    assert.match(await answer.locator('pre').innerText(), /<script>window/)
    // Links and pictures in an answer may come from untrusted tool output: they stay as typed.
    assert.match(await answer.innerText(), /\[点我\]\(https:\/\/evil\.example\/\)/)
    assert.equal(await answer.locator('a, img, script').count(), 0)
    assert.equal(await frame.evaluate(() => window.__x), undefined)
    assert.deepEqual(errors, [])
  })

  await t.test('a lost answer never sends a message twice, and personal models are offered for chat only', async t => {
    const session = await createSession('重发会话')
    const { page, ui, errors } = await open(t, {
      before: async page => {
        // Bootstrap may already open the newest session. Intercept before navigation, not after open().
        await page.route('**/v1/sessions/*/events?*', route => route.fulfill({ status: 503 }))
        await page.route('**/v1/byok', route => route.fulfill({
          json: [{ keyId: 'k1', aliasId: 'byok:k1', providerTemplate: 'openai', modelName: '我的模型', maxSensitivity: 'public', keyConfigured: true, enabled: true }]
        }))
      }
    })
    await select(ui, session.sessionId)
    await ui.locator('[data-testid="send-btn"]:not([disabled])').waitFor()
    assert.match(await ui.getByTestId('model-select').locator('option[value="byok:k1"]').textContent(), /我的模型（BYOK） 最高公开/)
    assert.equal(await ui.getByTestId('coldreview-model-select').locator('option[value="byok:k1"]').count(), 0)

    let lost = true
    let provisional = []
    const expected = []
    const ids = []
    await page.route(`**/v1/sessions/${session.sessionId}/turns`, async route => {
      expected.push(route.request().postDataJSON().expectedSeq)
      ids.push(route.request().postDataJSON().requestId)
      if (!lost) return route.continue()
      lost = false
      provisional = await ui.locator('.msg.user[data-status="pending"]').allTextContents()
      await route.fetch()
      await route.abort()
    })
    await send(ui, '只发一次')
    await ui.getByTestId('composer-note').filter({ hasText: '还没收到回执' }).waitFor()
    assert.equal(await ui.getByTestId('composer-input').inputValue(), '只发一次')
    assert.equal(provisional.length, 1)
    assert.match(provisional[0], /等待服务端确认/)
    assert.doesNotMatch(provisional[0], /只发一次/)
    assert.equal(await ui.locator('.msg.user[data-status="unsure"]').count(), 1)
    await poll(async () => (await api('GET', `/v1/sessions/${session.sessionId}`, tokenA)).turnRunning === false, 'Turn did not finish')
    await send(ui, '只发一次')
    await poll(async () => await ui.getByTestId('composer-input').inputValue() === '', 'Second send was not accepted')
    const detail = await api('GET', '/v1/sessions/' + session.sessionId, tokenA)
    assert.equal(detail.entries.filter(e => e.role === 'user').length, 1)
    assert.ok(ids[0])
    assert.deepEqual(ids, [ids[0], ids[0]])
    assert.deepEqual(expected, [0, 0])
    assert.equal(await ui.locator('.msg.user').count(), 1)
    assert.match(await ui.locator('.msg.user').innerText(), /只发一次/)
    assert.deepEqual(errors, [])
  })

  await t.test('A-19 / 六辔 Agent is chosen beside the model, shows the kernel steps and survives a refresh', async t => {
    // Create the cross-client session first so later client-web sessions remain newest for subsequent subtests.
    const foreign = await createSession('他端六辔会话', token('emp-a', 'client-other'))
    await api('POST', `/v1/sessions/${foreign.sessionId}/turns`, token('emp-a', 'client-other'), {
      requestId: `ro_${randomBytes(4).toString('hex')}`, userText: '旧条目能不能直接删？\n' + liupeiTable, executor: 'liupei'
    })
    await poll(async () => (await api('GET', `/v1/sessions/${foreign.sessionId}`, token('emp-a', 'client-other'))).turnRunning === false, 'Foreign turn did not finish')

    const session = await createSession('六辔会话')
    const { page, ui, frame, errors } = await open(t)
    await select(ui, session.sessionId)
    const agent = ui.getByTestId('executor-select')
    assert.equal(await agent.inputValue(), 'longe')
    await ui.locator('[data-testid="send-btn"]:not([disabled])').waitFor()
    await agent.selectOption('liupei')
    assert.match(await ui.getByTestId('composer-input').getAttribute('placeholder'), /说说遇到的事/)

    // Delay the /turns HTTP response so SSE `turn.liupei` arrives first; the user message must still land above the kernel result.
    await page.route(`**/v1/sessions/${session.sessionId}/turns`, async route => {
      const resp = await route.fetch()
      await new Promise(r => setTimeout(r, 250))
      await route.fulfill({ response: resp })
    }, { times: 1 })

    await send(ui, '旧条目能不能直接删？\n'+liupeiTable)
    const kernel = ui.getByTestId('kernel-result')
    await kernel.waitFor()
    assert.match(await kernel.locator('summary').innerText(), /六辔内核 · 已入场/)
    assert.match(await kernel.innerText(), /保留通路：只断「旧条目」对目标的直接妨碍/)
    assert.match(await kernel.innerText(), /撤回条件[\s\S]*撤回此案/)
    assert.match(await kernel.innerText(), /改后要回查[\s\S]*复测保护项「旧正文不得出现」/)
    // Terms stand only beside steps that changed the next action.
    assert.ok(await kernel.locator('small').filter({ hasText: '忌神、元神' }).count())
    await ui.locator('.msg.assistant .msg-text:not(:empty)').waitFor()
    await poll(async () => (await api('GET', `/v1/sessions/${session.sessionId}`, tokenA)).turnRunning === false, 'Turn did not finish')
    await ui.locator('.msg.user').waitFor()
    assert.ok(await ui.locator('.timeline').evaluate(line => {
      const nodes = [...line.children]
      const u = nodes.findIndex(n => n.matches('.msg.user'))
      const k = nodes.findIndex(n => n.matches('.kernel'))
      const a = nodes.findIndex(n => n.matches('.msg.assistant'))
      return u >= 0 && u < k && k < a
    }), 'Order must stay user -> kernel -> assistant even when SSE arrives before /turns resolves')

    // Reconnecting with a snapshot resync must never duplicate the kernel card.
    await page.route('**/events?*', route => {
      const url = new URL(route.request().url())
      url.searchParams.set('afterSeq', 'another-epoch:1')
      return route.continue({ url: url.href })
    }, { times: 1 })
    const beforeStreams = await frame.evaluate(() => window.__streams.length)
    await frame.evaluate(() => window.__endStream('close'))
    await poll(async () => (await frame.evaluate(() => window.__streams.length)) > beforeStreams, 'Did not reconnect for resync')
    await page.waitForTimeout(200)
    assert.equal(await kernel.count(), 1, 'Kernel result must not duplicate after SSE resync')

    // Refused topic reaches neither the kernel nor the model.
    await send(ui, '这只股票该不该买？')
    await ui.locator('.msg.assistant').nth(1).filter({ hasText: '六辔 Agent 不替你判断' }).waitFor()
    assert.equal(await kernel.count(), 1)
    await poll(async () => (await api('GET', `/v1/sessions/${session.sessionId}`, tokenA)).turnRunning === false, 'Refusal turn did not finish')

    // Creating a new empty session resets the selector back to Longe Agent; coming back restores 六辔 Agent.
    await ui.getByTestId('new-session-btn').click()
    await poll(async () => await agent.inputValue() === 'longe', 'A new session must default back to Longe Agent')
    await select(ui, session.sessionId)
    await kernel.waitFor()
    await poll(async () => await agent.inputValue() === 'liupei', 'The Agent of the last turn was not restored')

    // Full page reload restores both the stored kernel card and the last turn's Agent.
    await page.reload()
    await ui.getByTestId('principal-badge').filter({ hasText: '@ client-web' }).waitFor({ state: 'attached' })
    await select(ui, session.sessionId)
    await ui.getByTestId('kernel-result').waitFor()
    await poll(async () => await ui.getByTestId('executor-select').inputValue() === 'liupei', 'Reload did not restore 六辔 Agent')

    // Cross-client read-only session disables the Agent picker while still showing the stored kernel result.
    await select(ui, foreign.sessionId)
    await ui.getByTestId('cross-client-banner').waitFor({ state: 'visible' })
    await ui.getByTestId('kernel-result').waitFor()
    assert.equal(await ui.getByTestId('executor-select').isDisabled(), true, 'Read-only session must disable executor-select')
    assert.deepEqual(errors, [])
  })

  await t.test('A-20 / plain words are enough: the page shows the steps, the checked passages and what is still open', async t => {
    const session = await createSession('采购单')
    const { page, ui, frame, errors } = await open(t)
    await select(ui, session.sessionId)
    await ui.locator('[data-testid="send-btn"]:not([disabled])').waitFor()
    await ui.getByTestId('executor-select').selectOption('liupei')
    await send(ui, '采购单 PO-7 为什么卡住？')
    const kernel = ui.getByTestId('kernel-result')
    await kernel.waitFor()
    await ui.locator('.msg.assistant .msg-text').filter({ hasText: '卡在发票' }).waitFor()
    await poll(async () => (await api('GET', `/v1/sessions/${session.sessionId}`, tokenA)).turnRunning === false, 'Plain-word turn did not finish')
    // The answer comes first; the reasoning is one click away.
    assert.equal(await kernel.evaluate(node => node.open), false)
    assert.match(await kernel.locator('summary').innerText(), /3 条已核对，1 条不确定/)
    await kernel.locator('summary').press('Enter')
    const text = await kernel.innerText()
    assert.match(text, /保留通路/)
    assert.match(text, /撤回条件[\s\S]*撤回此案/)
    assert.match(text, /purchase_order：「货到后仓库能开验收单」/)
    assert.match(text, /「部门主管出差」妨碍「采购单 PO-7 付款」\s*没有原文/)
    assert.doesNotMatch(text, /依赖表|表中/)
    assert.equal(await kernel.locator('li[data-status="confirmed"]').count(), 3)
    // Snapshot resync must not duplicate the plain-word kernel card either.
    await page.route('**/events?*', route => {
      const url = new URL(route.request().url())
      url.searchParams.set('afterSeq', 'another-epoch:1')
      return route.continue({ url: url.href })
    }, { times: 1 })
    const beforeStreams = await frame.evaluate(() => window.__streams.length)
    await frame.evaluate(() => window.__endStream('close'))
    await poll(async () => (await frame.evaluate(() => window.__streams.length)) > beforeStreams, 'Did not reconnect for A-20 resync')
    await page.waitForTimeout(200)
    assert.equal(await kernel.count(), 1, 'Plain-word kernel result must not duplicate after SSE resync')
    // The stored session shows the same.
    await page.reload()
    const again = page.frameLocator('#workerFrame')
    await again.getByTestId(`session-item-${session.sessionId}`).click()
    await again.getByTestId('kernel-result').waitFor()
    assert.equal(await again.locator('.kernel li[data-status="confirmed"]').count(), 3)
    assert.deepEqual(errors, [])
  })

  await t.test('single column at 320, 390 and 768 with reachable, dismissible overlays', async t => {
    for (const width of [320, 390, 768]) {
      const { page, ui, frame, errors } = await open(t, { width, height: 780 })
      await ui.locator('[data-testid="send-btn"]:not([disabled])').waitFor()
      const inside = async (locator, label) => {
        const box = await locator.boundingBox()
        assert.ok(box && box.x >= 0 && box.x + box.width <= width + 0.5 && box.y >= 0 && box.y + box.height <= 780.5, `${label} is off screen at ${width}: ${JSON.stringify(box)}`)
        return box
      }
      const focused = () => frame.evaluate(() => document.activeElement?.dataset.testid)
      assert.equal((await inside(ui.getByTestId('chat-pane'), 'chat')).width, width)
      await inside(ui.getByTestId('send-btn'), 'send')
      assert.equal(await frame.evaluate(() => document.documentElement.scrollWidth), width, 'No horizontal overflow')
      assert.equal(await ui.getByTestId('sidebar').isVisible(), false)

      await ui.getByTestId('sidebar-toggle').click()
      await inside(ui.getByTestId('close-sidebar-btn'), 'close sessions')
      assert.equal(await focused(), 'close-sidebar-btn')
      await page.keyboard.press('Escape')
      await ui.getByTestId('sidebar').waitFor({ state: 'hidden' })
      assert.equal(await focused(), 'sidebar-toggle')

      for (const tab of ['memory', 'routines', 'mcp', 'coldreview']) {
        await ui.getByTestId('more-toggle').click()
        await inside(ui.getByTestId(`tab-${tab}`), tab)
        await ui.getByTestId(`tab-${tab}`).click()
        await inside(ui.getByTestId('close-inspector-btn'), `close ${tab}`)
        assert.equal(await focused(), 'close-inspector-btn')
        // Focus stays inside the overlay.
        await page.keyboard.press('Shift+Tab')
        assert.equal(await frame.evaluate(() => document.getElementById('inspectorDrawer').contains(document.activeElement)), true)
        if (tab === 'memory') await page.keyboard.press('Escape')
        else await ui.getByTestId('close-inspector-btn').click()
        await ui.getByTestId('inspector-drawer').waitFor({ state: 'hidden' })
        assert.equal(await focused(), 'more-toggle')
      }
      assert.equal((await ui.getByTestId('chat-pane').boundingBox()).width, width)
      assert.deepEqual(errors, [])
    }
  })

  await t.test('panels report failures, mirror the server setting and export a real file', async t => {
    await admin('PUT', '/policies/personal-mcp', { enabled: false })
    await api('PUT', '/v1/memories/preferences', tokenA, { autoSaveEnabled: false })
    const { page, ui, frame, errors } = await open(t)
    await ui.getByTestId('tab-memory').click()
    const toggle = ui.locator('[data-testid="autosave-memory-toggle"]:not([disabled])')
    await toggle.waitFor()
    assert.equal(await toggle.isChecked(), false, 'Toggle shows what the server has')

    await page.route('**/v1/memories/preferences', route => route.fulfill({ status: 503, contentType: 'application/json', body: '{"message":"服务暂不可用（R-3）"}' }), { times: 1 })
    await toggle.click()
    await ui.getByTestId('autosave-note').filter({ hasText: '没有改成：服务暂不可用' }).waitFor()
    assert.doesNotMatch(await ui.getByTestId('autosave-note').innerText(), /R-3/)
    assert.equal(await toggle.isChecked(), false)
    await toggle.click()
    await poll(async () => (await api('GET', '/v1/memories/export', tokenA)).autoSaveEnabled, 'Toggle did not reach the server')

    const [download] = await Promise.all([page.waitForEvent('download'), ui.getByTestId('export-memory-btn').click()])
    assert.match(download.suggestedFilename(), /^个人记忆-\d{4}-\d{2}-\d{2}\.json$/)
    const exported = JSON.parse(await readFile(await download.path(), 'utf8'))
    assert.equal(exported.accountId, 'emp-a')
    assert.ok(exported.items.some(m => m.content === '甲续换后保存的偏好'))

    // S-14: a memory can be edited by hand; a refused edit keeps the typed text.
    const memory = ui.locator('[data-memory-id]').filter({ hasText: '甲续换后保存的偏好' })
    const memoryId = await memory.getAttribute('data-memory-id')
    const card = ui.locator(`[data-memory-id="${memoryId}"]`)
    await card.getByRole('button', { name: '编辑' }).click()
    await card.getByLabel('编辑个人记忆').fill('   ')
    await card.getByRole('button', { name: '保存' }).click()
    await card.filter({ hasText: '请先填写要记住的内容' }).waitFor()
    await page.route(`**/v1/memories/${memoryId}`, route => route.fulfill({ status: 503, contentType: 'application/json', body: '{"message":"服务暂不可用"}' }), { times: 1 })
    await card.getByLabel('编辑个人记忆').fill('甲手动改过的偏好')
    await card.getByRole('button', { name: '保存' }).click()
    await card.filter({ hasText: '服务暂不可用' }).waitFor()
    assert.equal(await card.getByLabel('编辑个人记忆').inputValue(), '甲手动改过的偏好')
    await card.getByRole('button', { name: '保存' }).click()
    await card.getByRole('button', { name: '编辑' }).waitFor()
    assert.match(await card.innerText(), /甲手动改过的偏好/)
    assert.ok((await api('GET', '/v1/memories/export', tokenA)).items.some(m => m.memoryId === memoryId && m.content === '甲手动改过的偏好'))

    await ui.getByTestId('tab-mcp').click()
    await ui.getByTestId('pmcp-adder').locator('summary').click()
    await ui.getByTestId('pmcp-name-input').fill('翻译')
    await ui.getByTestId('pmcp-url-input').fill('https://tool.example.com/mcp')
    await ui.getByTestId('add-pmcp-btn').click()
    await ui.getByTestId('pmcp-note').filter({ hasText: '管理员未开启' }).waitFor()
    assert.equal(await ui.getByTestId('pmcp-name-input').inputValue(), '翻译', 'A failed form keeps its input')

    // Every field has a real label, the composer shows its focus, and no raw level leaks into the page.
    const audit = await frame.evaluate(() => {
      document.getElementById('composerInput').focus()
      return {
        unlabeled: [...document.querySelectorAll('input, select, textarea')].filter(f => !f.labels?.length).map(f => f.id),
        outline: getComputedStyle(document.querySelector('.composer-box')).outlineStyle,
        // `innerText` leaves out the options of a closed list.
        text: [document.body.innerText, ...[...document.querySelectorAll('option')].map(o => o.textContent)].join('\n')
      }
    })
    assert.deepEqual(audit.unlabeled, [])
    assert.equal(audit.outline, 'solid')
    assert.doesNotMatch(audit.text, /\b(public|internal|confidential|secret)\b/i)
    assert.deepEqual(errors, [])
  })

  await t.test('empty states tell the person what to do next', async t => {
    await admin('PUT', '/accounts/emp-c', { autoSaveMemory: true })
    state.account = 'emp-c'
    t.after(() => { state.account = 'emp-a' })
    const { ui, errors } = await open(t)
    await ui.getByTestId('session-empty').filter({ hasText: '还没有会话' }).waitFor()
    await ui.getByTestId('tab-memory').click()
    await ui.getByTestId('memory-empty').filter({ hasText: '还没有个人记忆' }).waitFor()
    // Sending without a session creates one and keeps the text.
    await send(ui, '第一条消息')
    await ui.getByTestId('timeline').filter({ hasText: '收到：第一条消息' }).waitFor()
    await ui.getByTestId('session-empty').waitFor({ state: 'hidden' })
    assert.deepEqual(errors, [])
  })

  await t.test('routines confirm by payload hash and say when a run was skipped or not verified', async t => {
    const session = await createSession('例行会话')
    const { eventEpoch, headEventSeq } = await api('GET', '/v1/sessions/' + session.sessionId, tokenA)
    assert.ok(eventEpoch && Number.isSafeInteger(headEventSeq))
    const { page, ui, errors } = await open(t, {
      before: async page => {
        let first = true
        await page.route(`**/v1/sessions/${session.sessionId}/events?*`, async route => {
          if (!first) return // Keep the reconnect pending so the note stays on screen.
          first = false
          const notice = { routineId: 'r1', routineName: '每日待办简报', slotTimeUtc: '2026-12-22T00:30:00Z', notice: '未能核实账号状态', detail: 'timeout' }
          const skipped = { routineId: 'r1', routineName: '每日待办简报', status: 'skipped_stale' }
          await route.fulfill({
            contentType: 'text/event-stream',
            body: `id: obsolete:999\nevent: routine.skipped\ndata: {"routineName":"过期世代","status":"skipped_stale"}\n\nid: ${eventEpoch}:${headEventSeq + 1}\nevent: routine.unverifiedNotice\ndata: ${JSON.stringify(notice)}\n\nid: ${eventEpoch}:${headEventSeq + 2}\nevent: routine.skipped\ndata: ${JSON.stringify(skipped)}\n\n`
          })
        })
      }
    })
    const outcomes = ui.getByTestId('routine-outcome')
    await outcomes.nth(1).waitFor()
    assert.equal(await outcomes.count(), 2)
    assert.doesNotMatch(await timelineText(ui), /过期世代/)
    assert.match(await outcomes.nth(0).innerText(), /每日待办简报.*本次没有执行：未能核实账号状态/)
    assert.match(await outcomes.nth(1).innerText(), /本次没有执行：已过新鲜度窗口/)

    await ui.getByTestId('tab-routines').click()
    await ui.getByTestId('routine-empty').filter({ hasText: '还没有定时例行' }).waitFor()
    await ui.getByTestId('routine-name-input').fill('半小时巡检')
    await ui.getByTestId('routine-schedule-input').fill('每 30 分钟')
    await ui.getByTestId('routine-prompt-input').fill('看看待办')
    // The next run on the card is pinned so its rendering in the routine's own zone can be checked.
    const draftRequests = []
    await page.route('**/v1/routines/draft', async route => {
      draftRequests.push(route.request().postDataJSON())
      const resp = await route.fetch()
      const body = await resp.json()
      body.confirmationCard.nextRunUtc = '2026-12-23T00:30:00Z'
      await route.fulfill({ response: resp, json: body })
    })
    await ui.getByTestId('routine-schedule-input').fill('')
    await ui.getByTestId('draft-routine-btn').click()
    await ui.getByTestId('routine-note').filter({ hasText: '请填写例行名称、触发计划和执行提示' }).waitFor()
    assert.equal(draftRequests.length, 0, 'A schedule is required')
    await ui.getByTestId('routine-schedule-input').fill('每 30 分钟')
    await ui.getByTestId('draft-routine-btn').click()
    const draft = ui.getByTestId('routine-draft-card')
    await draft.waitFor()
    assert.match(await draft.innerText(), /每 30 分钟[\s\S]*12\/23 08:30[\s\S]*Asia\/Shanghai[\s\S]*看看待办/)
    assert.equal(draftRequests[0].timezone, 'Asia/Shanghai')
    assert.equal('cronOrIntervalSeconds' in draftRequests[0] || 'schedule' in draftRequests[0], false, 'Only one schedule form is sent')

    // An expired card cannot be confirmed any more; the page offers a new one from the same input.
    await page.route('**/v1/routines/*/confirm', route => route.fulfill({
      status: 409, json: { errorCode: 'ROUTINE_CARD_EXPIRED', message: '确认卡上的首次运行时间已过，请重新起草后确认。' }
    }), { times: 1 })
    await ui.getByTestId('confirm-routine-btn').click()
    await draft.filter({ hasText: '首次运行时间已过' }).waitFor()
    assert.equal(await ui.getByTestId('confirm-routine-btn').count(), 0)
    await draft.getByRole('button', { name: '重新起草' }).click()
    await ui.getByTestId('confirm-routine-btn').waitFor()
    assert.deepEqual(draftRequests[1], draftRequests[0])
    const lastRun = { runId: 'run1', slotTimeUtc: '2026-12-22T00:30:00Z', status: 'skipped_unverified', detail: 'timeout', userNotice: '未能核实账号状态' }
    await page.route('**/v1/routines/*/runs', route => route.fulfill({ json: [lastRun] }))
    // Holds on both API shapes: the latest run inside the list, or read from /runs.
    await page.route('**/v1/routines', async route => {
      const resp = await route.fetch()
      const items = await resp.json()
      await route.fulfill({ response: resp, json: items.map(item => 'lastRun' in item ? { ...item, lastRun } : item) })
    })
    const [confirm] = await Promise.all([
      page.waitForRequest(r => r.url().endsWith('/confirm')),
      ui.getByTestId('confirm-routine-btn').click()
    ])
    assert.match(confirm.postDataJSON().payloadSha256, /^[0-9a-f]{64}$/)
    const row = ui.getByTestId('routine-list')
    await row.filter({ hasText: '已启用' }).waitFor()
    await ui.getByTestId('routine-last-run').filter({ hasText: '跳过：未能核实账号状态' }).waitFor()
    assert.equal(count(await ui.getByTestId('routine-last-run').innerText(), '未能核实账号状态'), 1)
    // Normalized schedule and a run that was cut short, with the notice written for the person.
    await page.route('**/v1/routines', async route => {
      const resp = await route.fetch()
      const [routine] = await resp.json()
      await route.fulfill({
        response: resp,
        json: [{
          ...routine,
          timezone: 'Asia/Shanghai',
          schedule: { kind: 'weekly', timezone: 'Asia/Shanghai', timeOfDay: '08:30', daysOfWeek: ['mon', 'tue', 'wed', 'thu', 'fri'] },
          lastRun: { slotTimeUtc: '2026-12-22T00:30:00Z', status: 'interrupted', detail: '', userNotice: '稍后会重试' }
        }]
      })
    })
    await ui.getByTestId('tab-routines').click()
    await ui.getByTestId('tab-routines').click()
    await ui.getByTestId('routine-last-run').filter({ hasText: '最近一次（12/22 08:30）：服务停止，没有完成，稍后会重试' }).waitFor()
    assert.match(await row.innerText(), /每周一、二、三、四、五 08:30 · 时区 Asia\/Shanghai/)
    assert.match(await row.innerText(), /下次执行：\d{2}\/\d{2} \d{2}:\d{2}/)

    // Refused actions explain themselves next to the button.
    await page.route('**/v1/routines/*/pause', route => route.fulfill({
      status: 409, json: { errorCode: 'ROUTINE_MAX_ACTIVE_EXCEEDED', message: '当前活跃例行数已达租户上限（R-11）。' }
    }), { times: 1 })
    await row.getByRole('button', { name: '暂停' }).click()
    await row.filter({ hasText: '当前活跃例行数已达租户上限。' }).waitFor()
    await page.route('**/v1/routines/*/pause', route => route.fulfill({
      status: 409, json: { errorCode: 'ROUTINE_STATE_CHANGED', message: '例行状态已变化，请刷新后重试。' }
    }), { times: 1 })
    await row.getByRole('button', { name: '暂停' }).click()
    await ui.getByTestId('routine-note').filter({ hasText: '状态刚刚变了，列表已更新' }).waitFor()
    assert.deepEqual(errors, [])
  })

  await t.test('a routine draft can still be confirmed after a page refresh', async t => {
    const first = await open(t)
    await first.ui.getByTestId('tab-routines').click()
    // The empty list already opens the form. Also run independently of the previous scenario.
    const adder = first.ui.getByTestId('routine-adder')
    if (!(await adder.evaluate(node => node.open))) await adder.locator('summary').click()
    await first.ui.getByTestId('routine-name-input').fill('刷新后确认')
    await first.ui.getByTestId('routine-schedule-input').fill('每 2 小时')
    await first.ui.getByTestId('routine-prompt-input').fill('汇总未读')
    await first.ui.getByTestId('draft-routine-btn').click()
    await first.ui.getByTestId('confirm-routine-btn').waitFor()
    const drafted = (await api('GET', '/v1/routines', tokenA)).find(r => r.name === '刷新后确认')
    assert.equal(drafted.status, 'draft')
    await first.page.close()

    const { page, ui, errors } = await open(t)
    await ui.getByTestId('tab-routines').click()
    const row = ui.locator(`[data-routine-id="${drafted.routineId}"]`)
    await row.getByTestId('open-routine-draft-btn').click()
    const card = ui.getByTestId('routine-draft-card')
    await card.waitFor()
    assert.match(await card.innerText(), /刷新后确认[\s\S]*每 2 小时[\s\S]*Asia\/Shanghai[\s\S]*汇总未读/)
    const [confirm] = await Promise.all([
      page.waitForRequest(r => r.url().endsWith('/confirm')),
      ui.getByTestId('confirm-routine-btn').click()
    ])
    assert.equal(confirm.postDataJSON().payloadSha256, drafted.confirmationCard.payloadSha256)
    await row.filter({ hasText: '已启用' }).waitFor()
    assert.equal(await row.getByTestId('open-routine-draft-btn').count(), 0)
    assert.deepEqual(errors, [])
  })

  await t.test('A-21 / accepted SSE survives a lost HTTP receipt and preserves a newer draft', async t => {
    const session = await createSession('流式先受理会话')
    const { page, ui, frame, errors } = await open(t)
    await select(ui, session.sessionId)
    await poll(async () => frame.evaluate(() => window.__streams.length > 0), 'No event stream')
    let done
    const release = new Promise(resolve => { done = resolve })
    try {
      await page.route('**/v1/sessions/*/turns', async route => {
        await route.fetch()
        await release
        await route.abort()
      }, { times: 1 })
      await send(ui, '先见回执')
      await ui.getByTestId('timeline').filter({ hasText: '收到：先见回执' }).waitFor()
      assert.equal(await ui.getByTestId('composer-input').inputValue(), '')
      await ui.getByTestId('composer-input').fill('下一条没发送')
    } finally { done() }
    await ui.locator('[data-testid="send-btn"]:not([disabled])').waitFor()
    assert.equal(await ui.getByTestId('composer-input').inputValue(), '下一条没发送')
    assert.equal(await ui.locator('.msg.user').count(), 1)
    assert.equal(await ui.locator('.msg.user[data-status]').count(), 0)
    assert.equal(await ui.getByTestId('composer-note').textContent(), '')
    const detail = await api('GET', '/v1/sessions/' + session.sessionId, tokenA)
    assert.equal(detail.entries.filter(e => e.role === 'user').length, 1)
    assert.deepEqual(errors, [])
  })

  await t.test('A-21 / 连发两轮使用已提交的末条记录，不能拿助手气泡或事件游标作序号', async t => {
    const session = await createSession('每次提交对齐末条记录')
    const { ui, page, errors } = await open(t)
    await select(ui,session.sessionId)
    await ui.locator('[data-testid="send-btn"]:not([disabled])').waitFor()
    const heads = []
    await page.route('**/v1/sessions/*/turns', route => {
      heads.push(route.request().postDataJSON().expectedSeq)
      return route.continue()
    })
    await send(ui,'确认第一轮')
    await ui.getByTestId('timeline').filter({ hasText:'收到：确认第一轮' }).waitFor()
    const read = () => api('GET','/v1/sessions/'+session.sessionId,tokenA)
    const detail = await read()
    assert.equal(detail.entries.at(-1).kind, 'turn_completed')
    assert.ok(detail.headSeq > detail.entries.findLast(x => x.kind === 'assistant_message').seq)
    await send(ui,'紧接的第二轮')
    await ui.getByTestId('timeline').filter({ hasText:'收到：紧接的第二轮' }).waitFor()
    assert.deepEqual(heads,[0,detail.headSeq])
    assert.equal((await read()).entries.filter(row => row.role === 'user').length,2)
    assert.deepEqual(errors,[])
  })

  await t.test('A-21 / 并发窗口提交后，旧序号只能核对，不能自动重发', async t => {
    const session = await createSession('等待其他窗口')
    const { ui, page, errors } = await open(t, { before: page =>
      page.route('**/v1/sessions/*/events?*', route => route.fulfill({ status:503 })) })
    await select(ui,session.sessionId)
    await ui.locator('[data-testid="send-btn"]:not([disabled])').waitFor()
    await say(session.sessionId,'另一窗口已提交')
    const read = () => api('GET','/v1/sessions/'+session.sessionId,tokenA)
    const head = (await read()).headSeq
    assert.ok(head > 0)
    const attempts = []
    await page.route('**/v1/sessions/*/turns', route => {
      attempts.push(route.request().postDataJSON().expectedSeq)
      return route.continue()
    })
    await send(ui,'保留这份草稿')
    await ui.getByTestId('composer-note').filter({hasText:'草稿已保留'}).waitFor()
    await ui.getByTestId('timeline').filter({hasText:'另一窗口已提交'}).waitFor()
    assert.doesNotMatch(await timelineText(ui),/保留这份草稿/)
    assert.equal(await ui.getByTestId('composer-input').inputValue(),'保留这份草稿')
    assert.deepEqual(attempts,[0])
    assert.equal((await read()).headSeq,head)
    await ui.getByTestId('send-btn').press('Enter')
    await poll(async () => await ui.getByTestId('composer-input').inputValue() === '', 'Manual resubmit not acknowledged')
    assert.deepEqual(attempts,[0,head])
    assert.equal((await read()).entries.filter(row => row.role === 'user').length,2)
    assert.deepEqual(errors,[])
  })

  await t.test('A-21 / 首条消息未能核实新会话，留在原输入框且不提交', async t => {
    await admin('PUT','/accounts/emp-first',{autoSaveMemory:true})
    state.account = 'emp-first'
    t.after(() => { state.account = 'emp-a' })
    const { ui, page, errors } = await open(t)
    await ui.getByTestId('session-empty').filter({hasText:'还没有会话'}).waitFor()
    let turns = 0
    await page.route('**/v1/sessions/*/turns', route => { turns++; return route.abort() })
    await page.route('**/v1/sessions/*', route => route.fulfill({status:503,json:{errorCode:'TEMPORARY'}}))
    await send(ui,'等待会话详情')
    await ui.getByTestId('timeline').filter({hasText:'会话载入失败'}).waitFor()
    assert.equal(await ui.getByTestId('composer-input').inputValue(),'等待会话详情')
    assert.equal(await ui.getByTestId('send-btn').isDisabled(),true)
    assert.equal(turns,0)
    assert.deepEqual(errors,[])
  })

  await t.test('A-21 / 等待新建回执时改选会话，迟到结果不能覆盖选择和输入', async t => {
    const target = await createSession('明确的新选择')
    const original = await createSession('原来的选择')
    const { ui, page, errors } = await open(t)
    await select(ui,original.sessionId)
    const pending = await hold(page,'**/v1/sessions','POST')
    const button = ui.getByTestId('new-session-btn')
    try {
      await button.click()
      await pending.arrived
      await select(ui,target.sessionId)
      await ui.getByTestId('composer-input').fill('切换后新写的内容')
    } finally { pending.release() }
    await poll(async () => await button.isEnabled(),'New session remained pending')
    assert.equal(await ui.getByTestId('session-item-'+target.sessionId).getAttribute('aria-current'),'true')
    assert.equal(await ui.getByTestId('composer-input').inputValue(),'切换后新写的内容')
    assert.deepEqual(errors,[])
  })

  for (const [reason, name] of [
    ['stream', 'a denied reconnect removes the old transcript and leaves typed text untouched'],
    ['cursor', '重连游标过期后拒读快照，撤下旧历史并隔离输入'],
    ['sequence', '提交序号冲突后拒读快照，撤下旧历史并隔离输入'],
    ['submit', '提交时会话已不可见，隔离草稿且区分个人模型或配置缺失']
  ]) {
    await t.test('A-21 / ' + name, async t => {
      const session = await createSession('撤权后隐藏历史')
      await say(session.sessionId, '过期权限内容')
      const { page, ui, frame, errors } = await open(t)
      await select(ui, session.sessionId)
      await ui.getByTestId('timeline').filter({ hasText: '过期权限内容' }).waitFor()
      await poll(async () => frame.evaluate(() => window.__streams.length > 0), 'No event stream')
      await ui.getByTestId('composer-input').fill('只留在当前输入框')
      let snapshotDenied = 0, attempts = 0
      if (reason !== 'stream') {
        await page.route('**/v1/sessions/' + session.sessionId, route => {
          snapshotDenied++
          return route.fulfill({ status: reason === 'cursor' ? 404 : 403 })
        })
      }
      let release
      const waiting = new Promise(resolve => { release = resolve })
      let stale, finished
      if (reason === 'cursor') {
        await page.route('**/v1/sessions/search?*', async route => {
          stale = await route.fetch()
          await waiting
          await route.fulfill({ response: stale })
          finished = true
        }, { times: 1 })
        await ui.getByTestId('session-search').fill('撤权后隐藏历史')
        await poll(() => !!stale, 'Search did not start')
        assert.ok((await stale.json()).some(s => s.sessionId === session.sessionId))
      }
      await page.route('**/v1/sessions/*/turns', route => {
        attempts++
        if (reason === 'submit') {
          const errorCode = ['BYOK_NOT_FOUND', 'PROFILE_NOT_FOUND'][attempts - 1] || 'NOT_FOUND'
          return route.fulfill({ status: 404, json: { errorCode } })
        }
        return route.fulfill({ status: 409, json: { errorCode: 'STALE_SEQ' } })
      })
      try {
        if (reason === 'submit' || reason === 'sequence') {
          if (reason === 'submit') {
            for (let n = 1; n <= 2; n++) {
              await ui.getByTestId('send-btn').click()
              await poll(() => attempts === n, 'Expected a user-initiated retry')
              await ui.getByTestId('composer-note').filter({ hasText: '草稿已保留' }).waitFor()
              await ui.locator('[data-testid="send-btn"]:not([disabled])').waitFor()
              assert.match(await timelineText(ui), /过期权限内容/)
              assert.equal(await ui.getByTestId('composer-input').inputValue(), '只留在当前输入框')
            }
          }
          await ui.getByTestId('send-btn').click()
        } else {
          await page.route('**/v1/sessions/*/events?*',
            route => route.fulfill({ status: reason === 'cursor' ? 400 : 403 }), { times: 1 })
          await frame.evaluate(() => window.__endStream('close'))
        }
        await ui.getByTestId('timeline').filter({ hasText: '这个会话已不能读取' }).waitFor()
      } finally {
        release()
      }
      if (reason === 'cursor') {
        await poll(() => !!finished, 'Search response not released')
        await frame.evaluate(() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r))))
      }
      assert.equal(await ui.getByTestId('session-item-' + session.sessionId).count(), 0)
      assert.equal(snapshotDenied, ['stream', 'submit'].includes(reason) ? 0 : 1)
      assert.doesNotMatch(await timelineText(ui), /过期权限内容/)
      const box = ui.getByTestId('composer-input')
      assert.equal(await box.inputValue(),'只留在当前输入框')
      let posts = 0
      await page.route('**/v1/sessions', route => {
        if (route.request().method() === 'POST') posts++
        return route.continue()
      })
      assert.equal(await ui.getByTestId('send-btn').isDisabled(),true)
      await box.press('Enter')
      await ui.getByTestId('new-session-btn').click()
      const keep = ui.getByRole('button',{name:'保留草稿',exact:true})
      await keep.waitFor()
      assert.ok(await keep.evaluate(b => document.activeElement === b))
      await keep.press('Enter')
      assert.equal(await box.inputValue(),'只留在当前输入框')
      assert.ok(await box.evaluate(b => document.activeElement === b))
      assert.equal(posts,0)
      await ui.getByTestId('new-session-btn').click()
      await ui.getByRole('button',{name:'放弃草稿并继续',exact:true}).click()
      await ui.locator('[data-testid="send-btn"]:not([disabled])').waitFor()
      assert.equal(await box.inputValue(),'')
      await poll(async () => posts === 1,'Expected exactly one explicit new session')
      assert.equal(attempts,reason === 'submit' ? 3 : reason === 'sequence' ? 1 : 0)
      assert.deepEqual(errors, [])
    })
  }

  for (const [reason, stale] of [['重连被拒', false], ['快照被拒', true]]) {
    await t.test('A-22 / ' + reason + '后撤回凭据确认，隔离未发草稿', async t => {
      const profileId = stale ? 'warn-snapshot' : 'warn-reconnect'
      await admin('POST', '/profiles/' + profileId + '/publish', {
        allowedModelAliases: ['internal-default'], externalZeroPermission: false, phishingDefenseMode: 'warnConfirm'
      })
      const { sessionId } = await api('POST', '/v1/sessions', tokenA, { title: '切断旧会话 ' + reason, profileId })
      await say(sessionId, '旧会话的内容')
      const { page, ui, frame, errors } = await open(t)
      await select(ui, sessionId)
      await ui.getByTestId('timeline').filter({ hasText: '旧会话的内容' }).waitFor()
      await poll(() => frame.evaluate(id => window.__streams.at(-1)?.includes(id) &&
        typeof window.__endStream === 'function', sessionId), 'Missing selected session stream')
      let posts = 0
      page.on('request', req => {
        if (req.method() === 'POST' && /\/v1\/sessions(?:\/[^/]+\/turns)?$/.test(req.url())) posts++
      })
      const draft = 'sk-proj-' + '9xK2mN4pQ6rS8tU0vW2yZ4aB6cD8eF0gH2iJ'
      await send(ui, draft)
      const confirm = ui.getByTestId('phishing-confirm-btn')
      await confirm.waitFor()
      const path = '**/v1/sessions/' + sessionId
      if (stale) await page.route(path, route => route.fulfill({ status: 404, json: {} }), { times: 1 })
      await page.route(path + '/events?*', route => route.fulfill({ status: stale ? 400 : 403 }), { times: 1 })
      await frame.evaluate(() => window.__endStream('close'))
      await ui.getByTestId('timeline').filter({ hasText: '这个会话已不能读取' }).waitFor()
      assert.doesNotMatch(await timelineText(ui), /旧会话的内容|sk-proj-/)
      assert.equal(await ui.getByTestId('session-item-' + sessionId).count(), 0)
      assert.ok(await confirm.isHidden())
      await confirm.evaluate(btn => btn.click())
      const box = ui.getByTestId('composer-input')
      assert.equal(await box.inputValue(), draft)
      assert.ok(await ui.getByTestId('send-btn').isDisabled())
      await box.press('Enter')
      const other = ui.getByTestId('session-item-' + secondSession.sessionId)
      await other.press('Enter')
      const keep = ui.getByRole('button', { name: '保留草稿', exact: true })
      await keep.waitFor()
      assert.ok(await keep.evaluate(btn => btn === document.activeElement))
      await keep.press('Enter')
      assert.ok(await box.evaluate(node => node === document.activeElement))
      assert.equal(await box.inputValue(), draft)
      await other.press('Enter')
      await ui.getByRole('button', { name: '放弃草稿并继续', exact: true }).press('Enter')
      await ui.getByTestId('timeline').filter({ hasText: '甲的报销明细' }).waitFor()
      assert.equal(await box.inputValue(), '')
      assert.equal(posts, 0)
      assert.deepEqual(errors, [])
    })
  }

  await t.test('A-21 / #235 ThreadStateLedger survives iframe remount, SSE drop, and concurrent stale snapshot without losing or duplicating messages', async t => {
    const session = await createSession('账本稳健会话')
    await say(session.sessionId, '历史消息一')

    // 1. Mount iframe, start streaming, trigger a 400 cursor resync returning a stale GET snapshot behind live cursor.
    const first = await open(t)
    const { page, ui, frame, errors } = first
    assert.equal(await frame.evaluate(() => typeof globalThis.createThreadStateLedger), 'function', 'Worker workbench must load shared thread-state-ledger.js')
    await select(ui, session.sessionId)
    await ui.getByTestId('timeline').filter({ hasText: '历史消息一' }).waitFor()
    const staleDetail = await api('GET', `/v1/sessions/${session.sessionId}`, tokenA)

    const streams = () => frame.evaluate(() => window.__streams)
    await send(ui, '慢慢说')
    await ui.getByTestId('timeline').filter({ hasText: '第2段。' }).waitFor()

    // Force connectSse() 400-fallback path to fetch a stale snapshot (headEventSeq: 0, missing turn 2) while turn 2 is live!
    let staleGetServed = false
    await page.route(`**/v1/sessions/${session.sessionId}/events?*`, route => route.fulfill({ status: 400, json: { errorCode: 'BAD_CURSOR' } }), { times: 1 })
    await page.route(`**/v1/sessions/${session.sessionId}`, async route => {
      if (!staleGetServed && route.request().method() === 'GET') {
        staleGetServed = true
        await route.fulfill({ json: {
          ...staleDetail, headEventSeq: 0, session: { ...staleDetail.session, readOnlyCrossClient: true }
        } })
        return
      }
      await route.continue()
    }, { times: 1 })

    const opened = (await streams()).length
    await frame.evaluate(() => window.__endStream('error'))
    await poll(() => staleGetServed, 'Stale concurrent GET snapshot was not fetched')
    // Let showSnapshot() finish reconciling before checking the DOM.
    await frame.evaluate(() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r))))
    const duringText = await timelineText(ui)
    assert.equal(await ui.getByTestId('composer-input').isDisabled(), false, 'Stale permissions may not replace current state')
    // The mock assistant echoes "收到：<text>", so "历史消息一" appears once in the user bubble and once in the echo.
    assert.equal(count(duringText, '收到：历史消息一'), 1, 'History must survive stale snapshot')
    assert.equal(count(duringText, '历史消息一'), 2, 'History user + echo must not duplicate after stale snapshot')
    assert.equal(count(duringText, '慢慢说'), 1, 'Accepted user turn must survive stale snapshot')
    assert.equal(await ui.locator('.msg.user').count(), 2, 'User bubble count must stay 2 during stale snapshot')
    assert.ok(duringText.includes('第2段。'), 'Live streaming delta must survive stale snapshot')

    // `!resp.ok` responses are not appended to `window.__streams`, so the post-400 reconnect is `opened + 1`.
    await poll(async () => (await streams()).length > opened, 'Did not continue SSE reconnect after 400 fallback')
    await ui.getByTestId('stream-status').filter({ hasText: '已完成' }).waitFor()
    const afterText = await timelineText(ui)
    assert.equal(count(afterText, '收到：历史消息一'), 1)
    assert.equal(count(afterText, '历史消息一'), 2)
    assert.equal(count(afterText, '慢慢说'), 1)
    assert.equal(await ui.locator('.msg.user').count(), 2)
    assert.equal(count(afterText, '第1段。第2段。第3段。第4段。第5段。第6段。第7段。第8段。'), 1)
    await page.unrouteAll({ behavior: 'ignoreErrors' })

    // 2. Full iframe remount (close page + reopen fresh embed) restores server history cleanly with zero duplicates.
    await first.page.close()
    const second = await open(t)
    await select(second.ui, session.sessionId)
    await second.ui.getByTestId('timeline').filter({ hasText: '第8段。' }).waitFor()
    const text = await timelineText(second.ui)
    assert.equal(count(text, '收到：历史消息一'), 1)
    assert.equal(count(text, '历史消息一'), 2)
    assert.equal(count(text, '慢慢说'), 1)
    assert.equal(await second.ui.locator('.msg.user').count(), 2)
    assert.equal(count(text, '第1段。第2段。第3段。第4段。第5段。第6段。第7段。第8段。'), 1)
    assert.deepEqual(errors, [])
    assert.deepEqual(second.errors, [])
  })

  await t.test('A-22 / 确认发送不替代服务端回执，错配后重试并在撤权时隔离草稿', async t => {
    const profileId = 'warn-receipt'
    await admin('POST', '/profiles/' + profileId + '/publish', {
      allowedModelAliases: ['internal-default'], externalZeroPermission: false, phishingDefenseMode: 'warnConfirm'
    })
    const { sessionId } = await api('POST', '/v1/sessions', tokenA, { title: '确认与回执', profileId })
    await say(sessionId, '需要撤回的会话记录')
    const { page, ui, errors } = await open(t)
    await select(ui, sessionId)
    await ui.getByTestId('timeline').filter({ hasText: '需要撤回的会话记录' }).waitFor()
    const draft = 'sk-proj-' + '9xK2mN4pQ6rS8tU0vW2yZ4aB6cD8eF0gH2iJ'
    const ids = []
    await page.route('**/v1/sessions/' + sessionId + '/turns', async route => {
      const { requestId, confirmSecretWarning } = route.request().postDataJSON()
      assert.equal(confirmSecretWarning, true)
      ids.push(requestId)
      if (ids.length === 1) return route.fulfill({ status: 204 })
      if (ids.length === 2) return route.fulfill({ json: { requestId: 'unrelated', acceptedSeq: 9 } })
      if (ids.length === 3) return route.fulfill({ json: { requestId, acceptedSeq: 0 } })
      return route.fulfill({ status: 404, json: { errorCode: 'NOT_FOUND' } })
    })
    const box = ui.getByTestId('composer-input')
    const sendBtn = ui.getByTestId('send-btn')
    const confirm = ui.getByTestId('phishing-confirm-btn')
    await box.fill(draft)
    for (let n = 0; n < 4; n++) {
      await sendBtn.press('Enter')
      await confirm.waitFor()
      assert.equal(ids.length, n)
      await confirm.press('Enter')
      if (n < 3) {
        await ui.getByTestId('composer-note').filter({ hasText: '还没收到回执' }).waitFor({ timeout: 5000 })
        assert.equal(await ui.locator('.msg.user[data-status="unsure"]').count(), 1)
      } else {
        await ui.getByTestId('timeline').filter({ hasText: '这个会话已不能读取' }).waitFor({ timeout: 5000 })
        assert.doesNotMatch(await timelineText(ui), /需要撤回的会话记录/)
        assert.ok(await sendBtn.isDisabled())
      }
      assert.equal(ids.length, n + 1)
      assert.equal(await box.inputValue(), draft)
      assert.doesNotMatch(await timelineText(ui), /sk-proj-/)
      assert.ok(await confirm.isHidden())
    }
    assert.equal(new Set(ids).size, 1)
    assert.match(ids[0], /^req_[a-f0-9]{32}$/)
    assert.deepEqual(errors, [])
  })

  await t.test('A-22 / phishing defense banners, pre-submit block/warnConfirm, draft retention, and SSE truncation survive reload (light & dark)', async t => {
    const secret = 'sk-proj-' + '9xK2mN4pQ6rS8tU0vW2yZ4aB6cD8eF0gH2iJ'
    const placeholder = 'AKIAIOSFODNN7EXAMPLE'

    await admin('POST', '/profiles/ext-block/publish', {
      allowedModelAliases: ['internal-default'],
      externalZeroPermission: true,
      phishingDefenseMode: 'block'
    })
    await admin('POST', '/profiles/team-warn/publish', {
      allowedModelAliases: ['internal-default'],
      externalZeroPermission: false,
      phishingDefenseMode: 'warnConfirm'
    })

    const blockSes = await api('POST', '/v1/sessions', tokenA, { title: '对外零权限阻断', profileId: 'ext-block' })
    const warnSes = await api('POST', '/v1/sessions', tokenA, { title: '内部协作确认', profileId: 'team-warn' })

    const { page, ui, errors } = await open(t, { colorScheme: 'light' })
    const turnPosts = []
    page.on('request', req => {
      if (req.method() === 'POST' && /\/v1\/sessions\/[^/]+\/turns$/.test(req.url())) turnPosts.push(req.postDataJSON())
    })

    // 1. Block mode (light): secret blocked client-side BEFORE fetch, draft kept!
    await ui.getByTestId(`session-item-${blockSes.sessionId}`).click()
    await ui.getByTestId('composer-input').fill(`我的密钥是 ${secret}`)
    await ui.getByTestId('send-btn').click()
    const banner = ui.getByTestId('phishing-banner')
    await banner.waitFor()
    assert.match(await ui.getByTestId('phishing-banner-text').innerText(), /已拦截发送/)
    assert.equal(await ui.getByTestId('phishing-confirm-btn').isVisible(), false)
    assert.equal(await ui.getByTestId('composer-input').inputValue(), `我的密钥是 ${secret}`)
    assert.equal(turnPosts.length, 0)
    assert.equal(await banner.getAttribute('role'), 'alert')
    if (process.env.LONGE_CAPTURE_EMBED === '1') {
      await page.screenshot({ path: join(root, 'artifacts', 'embed-block-light.png') })
    }
    await ui.getByTestId('phishing-dismiss-btn').press('Enter')
    assert.equal(await banner.isHidden(), true)
    assert.equal(await ui.getByTestId('composer-input').evaluate(node => node === document.activeElement), true)

    await ui.getByTestId('composer-input').fill('sk-proj-' + '9xK2mN4pQ6rS8xxxxxxxxnH2iJ')
    await ui.getByTestId('send-btn').click()
    await banner.waitFor()
    assert.equal(turnPosts.length, 0)
    // 2. Public doc placeholder passes cleanly on block profile!
    await ui.getByTestId('composer-input').fill(`文档示例 ${placeholder}`)
    await ui.getByTestId('send-btn').click()
    await ui.getByTestId('timeline').filter({ hasText: `收到：文档示例 ${placeholder}` }).waitFor()
    assert.equal(turnPosts.length, 1)

    // 3. Mid-stream phishing split across SSE turn.delta chunks is replaced and survives reload!
    const status = ui.getByTestId('stream-status')
    await status.evaluate(node => {
      node.dataset.dropped = 'no'
      new MutationObserver(() => {
        if (node.textContent.includes('连接中断')) node.dataset.dropped = 'yes'
      }).observe(node, { childList: true, characterData: true, subtree: true })
    })
    const resumed = page.waitForRequest(req => req.url().includes('/sessions/' + blockSes.sessionId + '/events?afterSeq='))
    await ui.getByTestId('composer-input').fill('钓鱼流测试')
    await ui.getByTestId('send-btn').click()
    const blockedMsg = ui.getByTestId('phishing-blocked-message')
    await blockedMsg.waitFor()
    await resumed
    assert.equal(await status.getAttribute('data-dropped'), 'no')
    assert.equal(await ui.getByTestId('timeline').locator('.streaming').count(), 0)
    assert.match(await blockedMsg.innerText(), /【安全阻断】/)
    assert.equal((await ui.getByTestId('timeline').innerText()).includes('贴在聊天里发给我核验'), false)

    await page.reload()
    await ui.getByTestId('principal-badge').filter({ hasText: '@ client-web' }).waitFor({ state: 'attached' })
    await ui.getByTestId(`session-item-${blockSes.sessionId}`).click()
    await ui.getByTestId('phishing-blocked-message').waitFor()
    assert.equal((await ui.getByTestId('timeline').innerText()).includes('贴在聊天里发给我核验'), false)

    // 4. WarnConfirm mode (dark): requires explicit click on「确认仍要发送」, then posts with confirmSecretWarning=true.
    await ui.getByTestId('theme-toggle').click()
    await ui.getByTestId(`session-item-${warnSes.sessionId}`).click()
    await ui.getByTestId('composer-input').fill(`协作核对 ${secret}`)
    await ui.getByTestId('send-btn').click()
    await ui.getByTestId('phishing-confirm-btn').waitFor()
    assert.match(await ui.getByTestId('phishing-banner-text').innerText(), /检测到疑似真实密钥/)
    assert.equal(await ui.getByTestId('composer-input').inputValue(), `协作核对 ${secret}`)
    const postsBeforeConfirm = turnPosts.length
    if (process.env.LONGE_CAPTURE_EMBED === '1') {
      await page.screenshot({ path: join(root, 'artifacts', 'embed-confirm-dark.png') })
    }
    await ui.getByTestId('executor-select').selectOption('liupei')
    assert.equal(await banner.isHidden(), true)
    await ui.getByTestId('executor-select').selectOption('longe')
    await ui.getByTestId('send-btn').click()
    await ui.getByTestId('phishing-confirm-btn').waitFor()
    await ui.getByTestId('composer-input').fill('协作核对 ' + secret + ' ')
    assert.equal(await banner.isHidden(), true)
    await ui.getByTestId('send-btn').click()
    await ui.getByTestId('phishing-confirm-btn').waitFor()
    assert.equal(turnPosts.length, postsBeforeConfirm)
    await ui.getByTestId('phishing-confirm-btn').press('Enter')
    await ui.getByTestId('timeline').filter({ hasText: '收到：协作核对' }).waitFor()
    assert.equal(turnPosts.length, postsBeforeConfirm + 1)
    assert.equal(turnPosts.at(-1).confirmSecretWarning, true)
    assert.deepEqual(errors, [])
  })
})
