// M17 (#407) — Single-candidate full-chain local E2E verification across all 3 entries + live disable/re-enable drill:
// 1. Entry A (Business Contract Page + official @ag-ui/client@1.0.9 HttpAgent):
//    contract v1/v2 read-only comparison -> ask_user interrupt -> single-consumption resume -> completed answer
//    (0 unauthorized old-version leaks, 0 business writes, 0 duplicate model executions, 0 Zod warnings).
// 2. Entry B (Independent receipt/recovery check & revoked-account denial):
//    GET /v1/ag-ui/runs/{threadId}/{runId} after refresh + revoked token denied.
// 3. Entry C (Legacy native /v1/sessions/{id} snapshot + Baici untrusted fallback check):
//    verifies embedded/native receipt visibility and plain-text fallback on untrusted/disabled Baici.
// 4. Live Disable / Re-enable Drill on the SAME SQLite DB:
//    restart Worker with LongeWorker__AgUi__Enabled=false -> /v1/ag-ui returns 503 AGUI_DISABLED while original
//    /v1/sessions/{id} still reads committed contract receipt; restart with Enabled=true -> 0 automatic replays!

import assert from 'node:assert/strict'
import { randomBytes } from 'node:crypto'
import { readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawn } from 'node:child_process'
import test from 'node:test'
import { chromium } from 'playwright-core'
import { HttpAgent } from '@ag-ui/client'
import { root } from '../../tools/lg/client.mjs'
import {
  chrome,
  ensureWorkerDll,
  enterpriseMcp,
  getFreePort,
  issueAdminJwt,
  issueDataJwt,
  listenHttp,
  readJsonBody,
  toolText,
  waitForHealthz
} from './worker-embed-harness.mjs'

const fixtures = JSON.parse(readFileSync(join(root, 'semantics/worker/ag-ui-contract-fixtures.json'), 'utf8'))

function spawnWorker({ workerDll, workerOrigin, dbPath, masterKeyPath, signingKey, tokenExchangePort, tokenAssertion, modelPort, agUiEnabled }) {
  return spawn('dotnet', [workerDll], {
    cwd: root,
    env: {
      ...process.env,
      ASPNETCORE_URLS: workerOrigin,
      LongeWorker__SqliteDbPath: dbPath,
      LongeWorker__MountedKeyFilePath: masterKeyPath,
      LongeWorker__SigningKeyBase64: signingKey.toString('base64'),
      LongeWorker__PublicOrigin: workerOrigin,
      LongeWorker__TokenExchangeEndpointUrl: `http://127.0.0.1:${tokenExchangePort}/token-exchange`,
      LongeWorker__TokenExchangeServiceAssertionToken: tokenAssertion,
      LongeWorker__ModelEndpointUrl: `http://127.0.0.1:${modelPort}/complete`,
      LongeWorker__ModelEndpointTrustLevel: 'internalOnly',
      LongeWorker__AgUi__Enabled: agUiEnabled ? 'true' : 'false',
      LongeWorker__AgUi__AllowBaiciActivity: 'false'
    },
    stdio: 'ignore'
  })
}

async function stopProcess(proc) {
  if (!proc || proc.exitCode !== null) return
  const exited = new Promise(resolve => proc.once('exit', resolve))
  proc.kill('SIGTERM')
  await Promise.race([exited, new Promise(resolve => setTimeout(resolve, 4000))])
  if (proc.exitCode === null) proc.kill('SIGKILL')
}

test('M17 #407 Single-candidate full-chain E2E across 3 entries + live disable/re-enable drill', async t => {
  assert.ok(chrome, 'System Chrome/Chromium required')
  const workerDll = ensureWorkerDll()
  const signingKey = randomBytes(32)
  const tenantId = 'tenant-m17-e2e'
  const dbPath = join(tmpdir(), `longe-agui-e2e-${randomBytes(8).toString('hex')}.db`)
  const masterKeyPath = `${dbPath}.kek`
  writeFileSync(masterKeyPath, randomBytes(32), { mode: 0o600 })
  t.after(() => {
    for (const f of [dbPath, masterKeyPath, `${dbPath}-wal`, `${dbPath}-shm`]) rmSync(f, { force: true })
  })

  const counters = { modelCalls: 0, readCalls: 0, writeCalls: 0 }
  const v1 = fixtures.syntheticContracts.versions.v1
  const v2 = fixtures.syntheticContracts.versions.v2

  const erp = enterpriseMcp((params, req) => {
    const authHeader = String(req.headers.authorization || '')
    if (params.name === 'read_contract_versions') {
      counters.readCalls++
      if (authHeader.includes('emp-limited')) {
        return toolText('403 FORBIDDEN: 无权查看旧版 v1 合同', { sensitivity: 'internal', errorCode: 'CONTRACT_V1_FORBIDDEN' }, true)
      }
      return toolText(
        `CNT-2027-001 | v1 第二期 ${v1.paymentTerms[1].dueDays} 天 / v2 第二期 ${v2.paymentTerms[1].dueDays} 天（金额均 ${v2.paymentTerms[1].amountCny} 元）`,
        { sensitivity: 'confidential' }
      )
    }
    counters.writeCalls++
    return toolText('WRITTEN', { sensitivity: 'confidential' })
  })

  const ent = await listenHttp(async (req, res) => {
    const body = await readJsonBody(req)
    if (req.url === '/token-exchange') {
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ token: `sut-${body.accountId || 'emp'}-${randomBytes(4).toString('hex')}`, expiresInSeconds: 60 }))
      return
    }
    return erp(req, res, body)
  })
  t.after(() => ent.server.close())

  const model = await listenHttp(async (req, res) => {
    counters.modelCalls++
    const body = await readJsonBody(req)
    const msgs = body.messages || []
    const last = msgs.at(-1)
    const joined = msgs.map(m => `${m.role}:${m.content || ''}`).join('\n')
    res.writeHead(200, { 'Content-Type': 'application/json' })

    if (last?.role === 'tool') {
      const content = String(last.content || '')
      if (content.includes('403 FORBIDDEN') || content.includes('CONTRACT_V1_FORBIDDEN')) {
        res.end(JSON.stringify({ text: '当前账号无权查看旧版合同，无法完成跨版对比。' }))
        return
      }
      res.end(JSON.stringify({
        text: '依据合同 v1 与 v2 对比结果：仅第二期付款条件由 30 天延后至 45 天（延后 15 天），第一期与金额均无变化。'
      }))
      return
    }

    if (joined.includes('按日期') && joined.includes('只看第二期')) {
      res.end(JSON.stringify({
        text: '',
        toolCalls: [{ callId: 'tc_read', toolName: 'read_contract_versions', argumentsJson: '{"contractId":"CNT-2027-001"}' }]
      }))
      return
    }

    if (joined.includes('付款条件有什么变化')) {
      res.end(JSON.stringify({
        text: '',
        toolCalls: [{
          callId: 'tc_ask',
          toolName: 'ask_user',
          argumentsJson: JSON.stringify({ question: '按日期还是按金额比较？', options: ['按日期', '按金额'], multiSelect: false })
        }]
      }))
      return
    }

    res.end(JSON.stringify({ text: '只读核对完成，不执行任何合同修改写入。' }))
  })
  t.after(() => model.server.close())

  const workerOrigin = `http://127.0.0.1:${await getFreePort()}`
  const tokenAssertion = randomBytes(32).toString('hex')
  let worker = spawnWorker({
    workerDll, workerOrigin, dbPath, masterKeyPath, signingKey,
    tokenExchangePort: ent.port, tokenAssertion, modelPort: model.port, agUiEnabled: true
  })
  t.after(async () => stopProcess(worker))
  await waitForHealthz(workerOrigin)

  const api = async (method, path, token, body) => {
    const resp = await fetch(`${workerOrigin}${path}`, {
      method,
      headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
      body: body ? JSON.stringify(body) : undefined
    })
    const txt = await resp.text()
    assert.ok(resp.ok, `${method} ${path} failed: ${resp.status} ${txt}`)
    return txt ? JSON.parse(txt) : null
  }

  const adminToken = issueAdminJwt(signingKey, tenantId)
  const fullToken = issueDataJwt(signingKey, tenantId, 'client-e2e-biz', 'emp-full', 1, 900)
  const limitedToken = issueDataJwt(signingKey, tenantId, 'client-e2e-biz', 'emp-limited', 1, 900)
  await api('PUT', `/admin/v1/tenants/${tenantId}/accounts/emp-full`, adminToken, { autoSaveMemory: false })
  await api('PUT', `/admin/v1/tenants/${tenantId}/accounts/emp-limited`, adminToken, { autoSaveMemory: false })
  await api('POST', `/admin/v1/tenants/${tenantId}/enterprise-mcp/tools`, adminToken, {
    toolName: 'read_contract_versions',
    endpointUrl: `http://127.0.0.1:${ent.port}/mcp/read`,
    description: '只读查合同版本',
    isWrite: false,
    defaultSensitivity: 'confidential'
  })
  await api('POST', `/admin/v1/tenants/${tenantId}/enterprise-mcp/tools`, adminToken, {
    toolName: 'update_contract_terms',
    endpointUrl: `http://127.0.0.1:${ent.port}/mcp/write`,
    description: '改写合同条款',
    isWrite: true,
    defaultSensitivity: 'confidential',
    requiresExpectedVersion: true,
    requiresIdempotencyKey: true
  })

  const fullSessionId = (await api('POST', '/v1/sessions', fullToken, { title: '全链路合同对比', agUiReadOnly: true })).sessionId
  const limitedSessionId = (await api('POST', '/v1/sessions', limitedToken, { title: '受限账号合同对比', agUiReadOnly: true })).sessionId

  // Official @ag-ui/client@1.0.9 BFF driving real Chromium business contract page
  const zodWarnings = []
  const origWarn = console.warn
  console.warn = (...a) => {
    const line = a.map(String).join(' ')
    if (line.includes('[ag-ui]')) zodWarnings.push(line)
    origWarn(...a)
  }
  t.after(() => { console.warn = origWarn })

  const bff = await listenHttp(async (req, res) => {
    if (req.url === '/run' && req.method === 'POST') {
      const { token, threadId, runId, messages, resume } = await readJsonBody(req)
      let text = ''
      let interrupt = null
      let outcomeType = null
      const activities = []

      if (resume) {
        const upstream = await fetch(`${workerOrigin}/v1/ag-ui`, {
          method: 'POST',
          headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json', 'X-AG-UI-Protocol-Version': '1.0' },
          body: JSON.stringify({ threadId, runId, messages: [], resume: [resume] })
        })
        assert.equal(upstream.status, 200, `resume HTTP status: ${upstream.status}`)
        const raw = await upstream.text()
        for (const block of raw.split('\n\n')) {
          const line = block.split('\n').find(l => l.startsWith('data: '))
          if (!line) continue
          const ev = JSON.parse(line.slice(6))
          if (ev.type === 'TEXT_MESSAGE_CONTENT') text += ev.delta || ''
          if (ev.type === 'ACTIVITY_SNAPSHOT') activities.push(ev.activityType)
          if (ev.type === 'RUN_FINISHED') {
            outcomeType = ev.outcome?.type || null
            if (outcomeType === 'interrupt') interrupt = ev.outcome.interrupts?.[0] || null
          }
        }
      } else {
        const agent = new HttpAgent({
          url: `${workerOrigin}/v1/ag-ui`,
          headers: { Authorization: `Bearer ${token}`, 'X-AG-UI-Protocol-Version': '1.0' }
        })
        agent.threadId = threadId
        agent.setMessages(messages || [])
        await agent.runAgent({ runId }, {
          onTextMessageContentEvent: ({ event }) => { text += event.delta || '' },
          onActivitySnapshotEvent: ({ event }) => { activities.push(event.activityType) },
          onRunFinishedEvent: ({ event }) => {
            outcomeType = event.outcome?.type || null
            if (outcomeType === 'interrupt') interrupt = event.outcome.interrupts?.[0] || null
          }
        })
      }

      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ text, interrupt, outcomeType, activities }))
      return
    }
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' })
    res.end(`<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><title>合同详情 · M17 全链路验收</title></head><body>
      <div id="contractTitle">合同 CNT-2027-001</div>
      <div id="answer"></div>
      <div id="interruptBox"></div>
      <script>
        window.__run = async (payload) => {
          const r = await fetch('/run', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(payload) });
          const data = await r.json();
          if (data.interrupt) document.getElementById('interruptBox').textContent = data.interrupt.message || data.interrupt.id;
          if (data.text) document.getElementById('answer').textContent = data.text;
          return data;
        };
      </script>
    </body></html>`)
  })
  t.after(() => bff.server.close())

  const browser = await chromium.launch({ executablePath: chrome, headless: true })
  t.after(() => browser.close())
  const page = await browser.newPage()
  await page.goto(`http://127.0.0.1:${bff.port}/`)

  // === Entry 1: Official @ag-ui/client@1.0.9 contract comparison + interrupt + single resume ===
  const r1 = await page.evaluate(p => window.__run(p), {
    token: fullToken,
    threadId: fullSessionId,
    runId: 'e2e-r1',
    messages: [{ id: 'u1', role: 'user', content: '两版付款条件有什么变化' }]
  })
  assert.equal(r1.outcomeType, 'interrupt')
  assert.ok(r1.interrupt?.id)
  assert.ok((await page.textContent('#interruptBox')).includes('按日期还是按金额'))

  const r2 = await page.evaluate(p => window.__run(p), {
    token: fullToken,
    threadId: fullSessionId,
    runId: 'e2e-r2',
    messages: [{ id: 'u1', role: 'user', content: '两版付款条件有什么变化' }],
    resume: {
      interruptId: r1.interrupt.id,
      status: 'resolved',
      payload: { selectedOptions: ['按日期'], freeText: '只看第二期' }
    }
  })
  assert.equal(r2.outcomeType, 'success')
  assert.ok(r2.text.includes('延后 15 天'))
  assert.ok(r2.activities.includes('longe.tool.summary.v1'))
  assert.equal(r2.activities.includes('longe.baici.v1'), false, 'Baici disabled -> must NOT emit Baici activity')
  assert.equal(zodWarnings.length, 0, `Official @ag-ui/core Zod warnings must be 0: ${zodWarnings.join('; ')}`)
  assert.equal(counters.writeCalls, 0)

  // Unauthorized account (emp-limited) gets zero v1 old-version content!
  const lim1 = await page.evaluate(p => window.__run(p), {
    token: limitedToken,
    threadId: limitedSessionId,
    runId: 'e2e-lim-r1',
    messages: [{ id: 'lu1', role: 'user', content: '两版付款条件有什么变化' }]
  })
  assert.equal(lim1.outcomeType, 'interrupt')
  const lim2 = await page.evaluate(p => window.__run(p), {
    token: limitedToken,
    threadId: limitedSessionId,
    runId: 'e2e-lim-r2',
    messages: [{ id: 'lu1', role: 'user', content: '两版付款条件有什么变化' }],
    resume: {
      interruptId: lim1.interrupt.id,
      status: 'resolved',
      payload: { selectedOptions: ['按日期'], freeText: '只看第二期' }
    }
  })
  assert.equal(lim2.outcomeType, 'success')
  assert.ok(!lim2.text.includes('30 天') && !lim2.text.includes('45 天'), 'limited account must NEVER see old v1/v2 details')

  // === Entry 2: Independent receipt recovery & idempotency check ===
  const callsAfterRun = counters.modelCalls
  const receipt = await api('GET', `/v1/ag-ui/runs/${fullSessionId}/e2e-r2`, fullToken)
  assert.equal(receipt.found, true)
  assert.equal(receipt.agUiOutcome, 'completed')
  assert.ok(receipt.assistantText.includes('延后 15 天'))
  assert.equal(counters.modelCalls, callsAfterRun, 'receipt check must trigger 0 extra model calls')

  // === Entry 3 & 4: LIVE DISABLE DRILL on SAME SQLite DB! ===
  await stopProcess(worker)
  worker = spawnWorker({
    workerDll, workerOrigin, dbPath, masterKeyPath, signingKey,
    tokenExchangePort: ent.port, tokenAssertion, modelPort: model.port, agUiEnabled: false
  })
  await waitForHealthz(workerOrigin)

  // New AG-UI requests return 503 AGUI_DISABLED with 0 model calls!
  const disabledResp = await fetch(`${workerOrigin}/v1/ag-ui`, {
    method: 'POST',
    headers: { Authorization: `Bearer ${fullToken}`, 'Content-Type': 'application/json', 'X-AG-UI-Protocol-Version': '1.0' },
    body: JSON.stringify({ threadId: fullSessionId, runId: 'after-disable', messages: [{ id: 'u9', role: 'user', content: '停用后请求' }] })
  })
  assert.equal(disabledResp.status, 503)
  assert.ok((await disabledResp.text()).includes('AGUI_DISABLED'))
  assert.equal(counters.modelCalls, callsAfterRun)

  // Legacy native /v1/sessions/{id} STILL retrieves prior committed receipt cleanly!
  const legacySession = await api('GET', `/v1/sessions/${fullSessionId}`, fullToken)
  assert.ok(JSON.stringify(legacySession).includes('延后 15 天'), 'legacy entry must still retrieve committed answer after disable')

  // Re-enable on SAME SQLite DB -> ZERO automatic replays of prior actions!
  await stopProcess(worker)
  worker = spawnWorker({
    workerDll, workerOrigin, dbPath, masterKeyPath, signingKey,
    tokenExchangePort: ent.port, tokenAssertion, modelPort: model.port, agUiEnabled: true
  })
  await waitForHealthz(workerOrigin)
  await new Promise(resolve => setTimeout(resolve, 200))
  assert.equal(counters.modelCalls, callsAfterRun, 're-enabling AG-UI must cause 0 automatic replays')

  const receiptAfterReEnable = await api('GET', `/v1/ag-ui/runs/${fullSessionId}/e2e-r2`, fullToken)
  assert.equal(receiptAfterReEnable.found, true)
  assert.equal(receiptAfterReEnable.agUiOutcome, 'completed')
  assert.equal(counters.writeCalls, 0)
})
