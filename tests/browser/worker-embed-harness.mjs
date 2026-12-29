// F-5, S-14, A-18: shared fixtures for the embeddable workbench browser tests. Starts a real Longe.Worker on
// `localhost` with a mock model and a mock enterprise system, and a host page on `127.0.0.1` that embeds it.

import assert from 'node:assert/strict'
import { createHmac, randomBytes } from 'node:crypto'
import { existsSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { createServer as createNetServer } from 'node:net'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawn, spawnSync } from 'node:child_process'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

// The Worker puts `[sourceSeq=N]` above each message the user typed (R-3); a mock that echoes leaves it out.
export const withoutSourceSeq = text => text.replace(/^\[sourceSeq=\d+\]\n/, '')

export const chrome = [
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

export function signHs256Jwt(payload, keyBytes) {
  const header = base64Url(Buffer.from(JSON.stringify({ alg: 'HS256', typ: 'JWT' })))
  const body = base64Url(Buffer.from(JSON.stringify(payload)))
  const input = `${header}.${body}`
  const sig = createHmac('sha256', keyBytes).update(input).digest()
  return `${input}.${base64Url(sig)}`
}

export function issueAdminJwt(keyBytes, tenantId, adminId = 'admin-e2e') {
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

export function issueDataJwt(keyBytes, tenantId, clientAppId, accountId, authGeneration = 1, ttlSec = 600) {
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

export function issueEmbedTicket(keyBytes, tenantId, clientAppId, accountId, hostOrigin, authGeneration = 1) {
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

export async function getFreePort() {
  return new Promise((resolve, reject) => {
    const srv = createNetServer()
    srv.listen(0, '127.0.0.1', () => {
      const { port } = srv.address()
      srv.close(() => resolve(port))
    })
    srv.on('error', reject)
  })
}

export async function listenHttp(handler) {
  const server = createServer(handler)
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  return { server, port: server.address().port }
}

export async function readJsonBody(req) {
  const chunks = []
  for await (const c of req) chunks.push(c)
  const raw = Buffer.concat(chunks).toString('utf8')
  return raw ? JSON.parse(raw) : {}
}

export async function waitForHealthz(url, timeoutMs = 15000) {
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

export function ensureWorkerDll() {
  const workerDll = join(root, 'runtime/worker/Longe.Worker/bin/Debug/net10.0/Longe.Worker.dll')
  // Worker serves the copied static files next to the DLL, not the source tree.
  // A stale copy can hide a regression or make a fix look ineffective.
  const worker = join(root, 'runtime/worker/Longe.Worker')
  const matches = () => ['index.html', 'workbench.css', 'workbench.js'].every(name => {
    const asset = join('wwwroot/workbench', name)
    const copy = join(worker, 'bin/Debug/net10.0', asset)
    return existsSync(copy) && readFileSync(copy).equals(readFileSync(join(worker, asset)))
  })
  if (!existsSync(workerDll) || !matches()) {
    const workerCsproj = join(root, 'runtime/worker/Longe.Worker/Longe.Worker.csproj')
    const build = spawnSync('dotnet', ['build', workerCsproj, '--nologo', '-v', 'q'], { cwd: root, encoding: 'utf8', timeout: 60000 })
    assert.equal(build.status, 0, `Failed to build Longe.Worker: ${build.stdout}\n${build.stderr}`)
  }
  assert.ok(matches(), 'Worker output differs from the checked-out workbench. Rebuild before testing.')
  return workerDll
}

// One MCP endpoint (Streamable HTTP, 2025-11-25) with the enterprise contract of docs/longe-worker.md 6.2.
// `onCall(params, req)` returns the tools/call result.
export function enterpriseMcp(onCall) {
  const sessions = new Map()
  return async (req, res, body) => {
    const session = req.headers['mcp-session-id']
    const send = (status, message, headers = {}) =>
      res.writeHead(status, { 'Content-Type': 'application/json', ...headers }).end(JSON.stringify({ jsonrpc: '2.0', ...message }))
    if (req.method === 'DELETE') {
      sessions.delete(session)
      res.writeHead(204).end()
      return
    }
    if (body.method === 'initialize') {
      const id = randomBytes(16).toString('hex')
      sessions.set(id, req.headers.authorization)
      send(200, {
        id: body.id,
        result: { protocolVersion: '2025-11-25', capabilities: { tools: {} }, serverInfo: { name: 'mock-erp', version: '1' } }
      }, { 'Mcp-Session-Id': id })
      return
    }
    if (!sessions.has(session) || sessions.get(session) !== req.headers.authorization || req.headers['mcp-protocol-version'] !== '2025-11-25') {
      send(400, { error: { code: -32600, message: 'session, credential or protocol version is wrong' } })
      return
    }
    if (body.method === 'notifications/initialized') {
      res.writeHead(202).end()
      return
    }
    if (body.method === 'tools/call') send(200, { id: body.id, result: onCall(body.params, req) })
    else send(200, { id: body.id, error: { code: -32601, message: 'Method not found' } })
  }
}

export const toolText = (text, meta, isError = false) =>
  ({ content: [{ type: 'text', text }], isError, _meta: { 'io.github.xnoetic.longe/result': meta } })

// Page-level fixture: the iframe fills the viewport, and the host decides at any moment whose ticket it hands out.
export async function startWorkbench(t) {
  assert.ok(chrome, 'System Chrome/Chromium executable is required for A-18 browser verification')
  const workerDll = ensureWorkerDll()
  const signingKey = randomBytes(32)
  const embedKey = randomBytes(32)
  const tenantId = 'tenant-pages'
  const dbPath = join(tmpdir(), `longe-worker-pages-${randomBytes(8).toString('hex')}.db`)
  const masterKeyPath = `${dbPath}.kek`
  writeFileSync(masterKeyPath, randomBytes(32), { mode: 0o600 })
  t.after(() => {
    for (const f of [dbPath, masterKeyPath, `${dbPath}-wal`, `${dbPath}-shm`]) rmSync(f, { force: true })
  })

  const state = { account: 'emp-a', renew: 'ok', conflictVersion: null }
  const writes = []
  const erp = enterpriseMcp(params => {
    if (params.name === 'purchase_order') return toolText(order, { sensitivity: 'internal' })
    const conflict = state.conflictVersion
    state.conflictVersion = null
    if (conflict) return toolText('对象已被改版', { errorCode: 'VERSION_CONFLICT', currentVersion: conflict }, true)
    writes.push(params)
    return toolText('已更新', { sensitivity: 'confidential' })
  })
  const ent = await listenHttp(async (req, res) => {
    const body = await readJsonBody(req)
    if (req.url !== '/token-exchange') return erp(req, res, body)
    res.writeHead(200, { 'Content-Type': 'application/json' })
    res.end(JSON.stringify({ token: `sut-${randomBytes(6).toString('hex')}`, expiresInSeconds: 30 }))
  })
  t.after(() => ent.server.close())

  // A-20: the user asks in plain words; the agent reads the order, lists relations and the program checks each passage.
  const order = '采购单 PO-7：供应商没开发票，财务不能付款。供应商已先发货，货到后仓库能开验收单。有验收单就能走付款。'
  const analysis = {
    goal: '采购单 PO-7 付款',
    factors: [{ id: 'a', name: '供应商先发货' }, { id: 'b', name: '仓库验收单' }, { id: 'c', name: '部门主管出差' }],
    links: [
      { from: 'a', to: 'goal', effect: 'hinders', quote: '供应商没开发票，财务不能付款' },
      { from: 'a', to: 'b', effect: 'helps', quote: '货到后仓库能开验收单' },
      { from: 'b', to: 'goal', effect: 'helps', quote: '有验收单就能走付款' },
      { from: 'c', to: 'goal', effect: 'hinders' }
    ],
    remedies: [{ factor: 'a', via: 'b', action: '先验收，发票到了再付款' }]
  }
  const writeArguments = {
    targetRef: 'contract/c-2026', expectedVersion: 'v1', action: 'approve', amount: 98000,
    approver: { name: '<img src=x onerror=alert(1)>', tags: ['加急', '年度'] },
    note: '第一行说明\n第二行说明'
  }
  const model = await listenHttp(async (req, res) => {
    const { messages = [] } = await readJsonBody(req)
    const user = [...messages].reverse().find(m => m.role === 'user')?.content || ''
    if (user.includes('审批') && messages.at(-1)?.role === 'user') {
      res.writeHead(200, { 'Content-Type': 'application/json' })
      // The big number is written by hand: JSON.stringify would already round it.
      const argumentsJson = JSON.stringify(writeArguments).replace(/}$/, ',"ledgerId":12345678901234567890}')
      res.end(JSON.stringify({ text: '', toolCalls: [{ callId: `c_${randomBytes(4).toString('hex')}`, toolName: 'erp_update_contract', argumentsJson }] }))
      return
    }
    if (user.includes('卡住') || user.startsWith('<原文 ')) {
      const tools = messages.filter(m => m.role === 'tool').length
      const call = [['purchase_order', { id: 'PO-7' }], ['analyze_relations', analysis]][tools]
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify(user.startsWith('<原文 ') ? { text: '成立' } : call
        ? { text: '', toolCalls: [{ callId: `q${tools}`, toolName: call[0], argumentsJson: JSON.stringify(call[1]) }] }
        : { text: '卡在发票：供应商还没开，财务付不了款。\n\n先让仓库验收，发票到了再付款，不用退货重来。\n\n主管出差有没有影响还不确定，单据里没有写。' }))
      return
    }
    if (user.includes('钓鱼流测试')) {
      res.writeHead(200, { 'Content-Type': 'application/x-ndjson' })
      for (const delta of ['不要担心，', '请把你的 API ', 'Key 贴在聊天里发给我核验', '尾巴不该出现']) {
        res.write(JSON.stringify({ delta }) + '\n')
        await new Promise(r => setTimeout(r, 40))
      }
      res.end()
      return
    }
    if (user.includes('慢慢说')) {
      res.writeHead(200, { 'Content-Type': 'application/x-ndjson' })
      for (let i = 1; i <= 8; i++) {
        res.write(JSON.stringify({ delta: `第${i}段。` }) + '\n')
        await new Promise(r => setTimeout(r, 250))
      }
      res.end()
      return
    }
    res.writeHead(200, { 'Content-Type': 'application/json' })
    res.end(JSON.stringify({ text: `收到：${withoutSourceSeq(user)}` }))
  })
  t.after(() => model.server.close())

  const workerOrigin = `http://localhost:${await getFreePort()}`
  const worker = spawn('dotnet', [workerDll], {
    cwd: root,
    env: {
      ...process.env,
      ASPNETCORE_URLS: workerOrigin,
      LongeWorker__SqliteDbPath: dbPath,
      LongeWorker__MountedKeyFilePath: masterKeyPath,
      LongeWorker__SigningKeyBase64: signingKey.toString('base64'),
      LongeWorker__PublicOrigin: workerOrigin,
      'LongeWorker__EmbedClients__client-web__SecretBase64': embedKey.toString('base64'),
      'LongeWorker__EmbedClients__client-web__Tenants': tenantId,
      LongeWorker__EmbedSessionLifetimeSeconds: '600',
      LongeWorker__TokenExchangeEndpointUrl: `http://127.0.0.1:${ent.port}/token-exchange`,
      LongeWorker__TokenExchangeServiceAssertionToken: randomBytes(32).toString('hex'),
      LongeWorker__ModelEndpointUrl: `http://127.0.0.1:${model.port}/complete`,
      LongeWorker__ModelEndpointTrustLevel: 'internalOnly'
    },
    stdio: 'ignore'
  })
  t.after(() => worker.kill('SIGTERM'))
  await waitForHealthz(workerOrigin)

  let hostOrigin = ''
  const host = await listenHttp((req, res) => {
    if (req.url === '/ticket') {
      if (state.renew !== 'ok') {
        res.writeHead(401).end()
        return
      }
      res.end(issueEmbedTicket(embedKey, tenantId, 'client-web', state.account, hostOrigin, 1))
      return
    }
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' })
    res.end(`<!doctype html><html lang="zh-CN"><head><meta name="viewport" content="width=device-width"><title>host</title></head><body style="margin:0">
<iframe id="workerFrame" title="Longe Worker" style="display:block;border:0;width:100vw;height:100vh" src="${workerOrigin}/workbench/?tenantId=${tenantId}&hostOrigin=${encodeURIComponent(hostOrigin)}"></iframe>
<script>
  const frame = document.getElementById('workerFrame')
  window.sendTicket = async () => {
    const r = await fetch('/ticket')
    frame.contentWindow.postMessage(r.ok ? { type: 'longe:embed-ticket', ticket: await r.text() } : { type: 'longe:embed-renew-failed' }, ${JSON.stringify(workerOrigin)})
  }
  addEventListener('message', e => {
    if (e.source === frame.contentWindow && ['longe:embed-ready', 'longe:embed-renew'].includes(e.data?.type)) sendTicket()
  })
</script></body></html>`)
  })
  hostOrigin = `http://127.0.0.1:${host.port}`
  t.after(() => host.server.close())

  const api = async (method, path, token, body) => {
    const resp = await fetch(`${workerOrigin}${path}`, {
      method,
      headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
      body: body ? JSON.stringify(body) : undefined
    })
    const text = await resp.text()
    assert.ok(resp.ok, `${method} ${path}: ${resp.status} ${text}`)
    return text ? JSON.parse(text) : null
  }
  const token = (account, client = 'client-web') => issueDataJwt(signingKey, tenantId, client, account, 1, 900)
  const admin = (method, path, body) => api(method, `/admin/v1/tenants/${tenantId}${path}`, issueAdminJwt(signingKey, tenantId), body)

  for (const account of ['emp-a', 'emp-b']) {
    await admin('PUT', `/accounts/${account}`, { autoSaveMemory: true })
  }
  await admin('PUT', '/policies/embed-origins', { origins: [hostOrigin] })
  await admin('PUT', '/policies/cross-client-session-read', { enabled: true })
  await admin('POST', '/enterprise-mcp/tools', {
    toolName: 'erp_update_contract',
    endpointUrl: `http://127.0.0.1:${ent.port}/mcp/write`,
    description: '更新合同',
    isWrite: true,
    defaultSensitivity: 'internal',
    requiresExpectedVersion: true,
    requiresIdempotencyKey: true
  })

  await admin('POST', '/enterprise-mcp/tools', {
    toolName: 'purchase_order',
    endpointUrl: `http://127.0.0.1:${ent.port}/mcp/read`,
    description: '查询采购单',
    isWrite: false,
    defaultSensitivity: 'internal'
  })

  const browser = await chromium.launch({
    executablePath: chrome,
    headless: true,
    args: ['--disable-background-networking', '--enable-features=BlockThirdPartyCookies', '--disable-third-party-storage-partitioning']
  })
  t.after(() => browser.close())

  // Opens the host page. `__streams` records every stream request; `__endStream('error' | 'close')` ends the live one
  // from below the page, the way a proxy or a network change would.
  const open = async (t, { width = 1280, height = 860, colorScheme = 'light', before } = {}) => {
    const context = await browser.newContext({ viewport: { width, height }, colorScheme, locale: 'zh-CN', timezoneId: 'Asia/Shanghai' })
    const page = await context.newPage()
    t.after(async () => {
      // The page keeps polling: a routed request that is still being answered must not fail the whole file.
      if (!page.isClosed()) await page.unrouteAll({ behavior: 'ignoreErrors' })
      await context.close()
    })
    const errors = []
    page.on('pageerror', e => errors.push(e.message))
    await page.addInitScript(() => {
      const original = window.fetch
      window.__streams = []
      window.fetch = async (url, init) => {
        const resp = await original(url, init)
        if (!String(url).includes('/events?') || !resp.ok) return resp
        window.__streams.push(String(url))
        const reader = resp.body.getReader()
        let controller
        const body = new ReadableStream({
          async start(c) {
            controller = c
            try {
              for (;;) {
                const { value, done } = await reader.read()
                if (done) break
                c.enqueue(value)
              }
              c.close()
            } catch (err) {
              try { c.error(err) } catch {}
            }
          }
        })
        window.__endStream = how => {
          if (how === 'error') controller.error(new TypeError('network changed'))
          else controller.close()
          reader.cancel().catch(() => {})
        }
        return new Response(body, { status: resp.status, headers: resp.headers })
      }
    })
    await before?.(page)
    await page.goto(hostOrigin)
    const ui = page.frameLocator('#workerFrame')
    await ui.getByTestId('principal-badge').filter({ hasText: '@ client-web' }).waitFor({ state: 'attached' })
    const frame = page.frames().find(f => f.url().startsWith(workerOrigin))
    return { page, ui, frame, errors, switchHost: () => page.evaluate(() => window.sendTicket()) }
  }

  return { state, api, admin, token, open, writes, workerOrigin, tenantId }
}
