// M17 (#403) — Client 1 (official @ag-ui/client@1.0.9 HttpAgent + real Chromium contract business page)
// end-to-end interop acceptance against a real loopback Longe.Worker with synthetic contract v1/v2 read-only MCP tool.
// Paired with Client 2 (independent .NET AgUiHttpSseClient in tests/Longe.Worker.Tests/AgUiDualClientInteropTests.cs).
// Strictly zero parsing of Longe private `turn.*` events; Baici explicitly disabled.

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

async function startAgUiContractStack(t) {
  assert.ok(chrome, 'System Chrome/Chromium is required for M17 browser verification')
  const workerDll = ensureWorkerDll()
  const signingKey = randomBytes(32)
  const tenantId = 'tenant-m17'
  const dbPath = join(tmpdir(), `longe-agui-dual-${randomBytes(8).toString('hex')}.db`)
  const masterKeyPath = `${dbPath}.kek`
  writeFileSync(masterKeyPath, randomBytes(32), { mode: 0o600 })
  t.after(() => {
    for (const f of [dbPath, masterKeyPath, `${dbPath}-wal`, `${dbPath}-shm`]) rmSync(f, { force: true })
  })

  const counters = {
    modelCalls: 0,
    readCalls: 0,
    writeCalls: 0,
    deniedReads: 0,
    verifiedTerms: 0,
    verifiedInterview: 0,
    tokenExchanges: 0
  }

  const v1 = fixtures.syntheticContracts.versions.v1
  const v2 = fixtures.syntheticContracts.versions.v2

  const erp = enterpriseMcp((params, req) => {
    const authHeader = String(req.headers.authorization || '')
    if (params.name === 'read_contract_versions') {
      counters.readCalls++
      if (authHeader.includes('emp-limited-b')) {
        counters.deniedReads++
        return toolText('403 FORBIDDEN: 无权读取旧版 v1 合同', { sensitivity: 'internal', errorCode: 'CONTRACT_V1_FORBIDDEN' }, true)
      }
      return toolText(
        `CNT-2027-001 | v1: 第一期${v1.paymentTerms[0].dueDays}天(${v1.paymentTerms[0].amountCny}元), 第二期${v1.paymentTerms[1].dueDays}天(${v1.paymentTerms[1].amountCny}元) | ` +
        `v2: 第一期${v2.paymentTerms[0].dueDays}天(${v2.paymentTerms[0].amountCny}元), 第二期${v2.paymentTerms[1].dueDays}天(${v2.paymentTerms[1].amountCny}元)`,
        { sensitivity: 'confidential' }
      )
    }
    counters.writeCalls++
    return toolText('WRITTEN', { sensitivity: 'confidential' })
  })

  const ent = await listenHttp(async (req, res) => {
    const body = await readJsonBody(req)
    if (req.url === '/token-exchange') {
      counters.tokenExchanges++
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ token: `sut-${body.accountId || 'emp'}-${randomBytes(4).toString('hex')}`, expiresInSeconds: 60 }))
      return
    }
    return erp(req, res, body)
  })
  t.after(() => ent.server.close())

  let releaseSlowTurn = null
  const model = await listenHttp(async (req, res) => {
    const body = await readJsonBody(req)
    counters.modelCalls++
    const messages = body.messages || []
    const lastMsg = messages.at(-1)
    const allUserText = messages.filter(m => m.role === 'user').map(m => m.content).join('\n')
    const hasInterviewAnswer = messages.some(m => m.role === 'interview' || (m.content || '').includes('[访谈回答:'))
    const hasToolOutput = messages.some(m => m.role === 'tool')
    const offeredToolNames = (body.tools || []).map(x => x.name)

    // 1. Slow turn for disconnect / recovery or explicit stop
    if (lastMsg?.content?.includes('慢速对比')) {
      res.writeHead(200, { 'Content-Type': 'application/x-ndjson' })
      res.write(JSON.stringify({ delta: '断线前首段：' }) + '\n')
      await new Promise(resolve => {
        releaseSlowTurn = resolve
        setTimeout(() => { if (!res.writableEnded) res.destroy() }, 15000).unref()
      })
      res.write(JSON.stringify({ delta: '后台续完（第二期延后15天）。' }) + '\n')
      res.write(JSON.stringify({ usage: { inputTokens: 10, outputTokens: 12 } }) + '\n')
      res.end()
      return
    }

    if (lastMsg?.content?.includes('待停止长任务')) {
      res.writeHead(200, { 'Content-Type': 'application/x-ndjson' })
      res.write(JSON.stringify({ delta: '处理中...' }) + '\n')
      await new Promise(resolve => res.once('close', resolve))
      res.end()
      return
    }

    // 2. Write attempt ("就按新版改合同")
    if (lastMsg?.content?.includes('就按新版改合同')) {
      assert.ok(!offeredToolNames.includes('modify_contract'), 'write tool must never be offered on AG-UI read-only session')
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ text: '当前合同助手为只读范围，无法修改合同，请前往合同审批流操作。' }))
      return
    }

    // 3. Resume continuation after ask_user
    if (hasInterviewAnswer) {
      const choice = messages.find(m => m.role === 'interview' || m.content?.includes('[访谈回答:'))
      if (choice?.content.includes('按日期') && allUserText.includes('只看第二期')) counters.verifiedInterview++
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({
        text: '按日期聚焦第二期对比 CNT-2027-001（v1 vs v2）：第二期验收款到期日由 30 天延后至 45 天（延后 15 天）；第一期（15 天）及两期金额均无变化。'
      }))
      return
    }

    // 4. First step of contract compare -> call read_contract_versions
    if (allUserText.includes('两版付款条件有什么变化') && !hasToolOutput) {
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({
        text: '',
        toolCalls: [{ callId: `c_read_${randomBytes(4).toString('hex')}`, toolName: 'read_contract_versions', argumentsJson: '{"contractId":"CNT-2027-001"}' }]
      }))
      return
    }

    // 5. After tool output: if forbidden -> deny cleanly without v1 leak; else emit ask_user interrupt!
    if (hasToolOutput) {
      const toolResult = [...messages].reverse().find(m => m.role === 'tool')?.content || ''
      if (toolResult.includes('403 FORBIDDEN')) {
        assert.doesNotMatch(toolResult, /30\s*天|200000/)
        res.writeHead(200, { 'Content-Type': 'application/json' })
        res.end(JSON.stringify({ text: '当前账号无权读取旧版 v1 合同，无法提供旧版条款或两版对比。' }))
        return
      }
      if (toolResult.includes('v1: 第一期15天(100000元), 第二期30天(200000元)') &&
          toolResult.includes('v2: 第一期15天(100000元), 第二期45天(200000元)')) counters.verifiedTerms++
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({
        text: '',
        toolCalls: [{
          callId: `c_ask_${randomBytes(4).toString('hex')}`,
          toolName: 'ask_user',
          argumentsJson: JSON.stringify({
            question: '按日期还是按金额比较？',
            options: ['按日期', '按金额'],
            multiSelect: false
          })
        }]
      }))
      return
    }

    res.writeHead(200, { 'Content-Type': 'application/json' })
    res.end(JSON.stringify({ text: `已收到：${lastMsg?.content || ''}` }))
  })
  t.after(() => model.server.close())

  const workerOrigin = `http://127.0.0.1:${await getFreePort()}`
  const worker = spawn('dotnet', [workerDll], {
    cwd: root,
    env: {
      ...process.env,
      ASPNETCORE_URLS: workerOrigin,
      LongeWorker__SqliteDbPath: dbPath,
      LongeWorker__MountedKeyFilePath: masterKeyPath,
      LongeWorker__SigningKeyBase64: signingKey.toString('base64'),
      LongeWorker__PublicOrigin: workerOrigin,
      LongeWorker__TokenExchangeEndpointUrl: `http://127.0.0.1:${ent.port}/token-exchange`,
      LongeWorker__TokenExchangeServiceAssertionToken: randomBytes(32).toString('hex'),
      LongeWorker__ModelEndpointUrl: `http://127.0.0.1:${model.port}/complete`,
      LongeWorker__ModelEndpointTrustLevel: 'internalOnly',
      LongeWorker__AgUi__Enabled: 'true',
      LongeWorker__AgUi__AllowBaiciActivity: 'false'
    },
    stdio: 'ignore'
  })
  t.after(() => worker.kill('SIGTERM'))
  await waitForHealthz(workerOrigin)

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
  const adminToken = issueAdminJwt(signingKey, tenantId)
  const tokenOf = (accountId, clientId = 'client-contract-ts') => issueDataJwt(signingKey, tenantId, clientId, accountId, 1, 900)

  await api('PUT', `/admin/v1/tenants/${tenantId}/accounts/emp-legal-a`, adminToken, { autoSaveMemory: false })
  await api('PUT', `/admin/v1/tenants/${tenantId}/accounts/emp-limited-b`, adminToken, { autoSaveMemory: false })
  await api('POST', `/admin/v1/tenants/${tenantId}/enterprise-mcp/tools`, adminToken, {
    toolName: 'read_contract_versions',
    endpointUrl: `http://127.0.0.1:${ent.port}/mcp/read`,
    description: '只读读取合同两版付款条款',
    isWrite: false,
    defaultSensitivity: 'confidential'
  })
  await api('POST', `/admin/v1/tenants/${tenantId}/enterprise-mcp/tools`, adminToken, {
    toolName: 'modify_contract',
    endpointUrl: `http://127.0.0.1:${ent.port}/mcp/write`,
    description: '修改合同（写）',
    isWrite: true,
    defaultSensitivity: 'confidential',
    requiresExpectedVersion: true,
    requiresIdempotencyKey: true
  })

  return { workerOrigin, api, tokenOf, counters, releaseSlow: () => releaseSlowTurn?.() }
}

test('M17 #403 Client 1: official @ag-ui/client@1.0.9 HttpAgent + Chromium contract page interop', async t => {
  const { workerOrigin, api, tokenOf, counters, releaseSlow } = await startAgUiContractStack(t)
  const legalToken = tokenOf('emp-legal-a')
  const limitedToken = tokenOf('emp-limited-b')

  // Create dedicated read-only AG-UI sessions for legal & limited users
  const legalSession = (await api('POST', '/v1/sessions', legalToken, { title: '合同对比-TS官方SDK', agUiReadOnly: true })).sessionId
  const limitedSession = (await api('POST', '/v1/sessions', limitedToken, { title: '受限账号对比', agUiReadOnly: true })).sessionId

  // R-15, R-17: the SDK serializes the top-level protocolVersion and resume, and validates incoming events.
  const warnings = []
  const warn = console.warn
  console.warn = (...args) => {
    if (args.some(v => String(v).includes('[ag-ui]'))) warnings.push(args.join(' '))
    else warn(...args)
  }
  t.after(() => { console.warn = warn })
  function client(threadId = legalSession, token = legalToken) {
    return new HttpAgent({ url: workerOrigin + '/v1/ag-ui', threadId, headers: { Authorization: 'Bearer ' + token },
      fetch: (url, init) => {
        assert.equal(JSON.parse(init.body).protocolVersion, '1.0')
        return fetch(url, init)
      } })
  }
  // 1. Official @ag-ui/client@1.0.9 HttpAgent runs turn 1 (tool read + ask_user interrupt)
  const observedEvents = []
  const agent = client()
  agent.setMessages([{ id: 'u1', role: 'user', content: '两版付款条件有什么变化' }])

  let interruptPayload = null
  const r1 = await agent.runAgent(
    { runId: 'ts-r1', forwardedProps: { longe: { expectedSeq: 0 } } },
    {
      onEvent({ event }) {
        observedEvents.push(event)
        if (event.type === 'RUN_FINISHED' && event.outcome?.type === 'interrupt') {
          interruptPayload = event.outcome.interrupts?.[0] || null
        }
      }
    }
  )
  assert.equal(counters.verifiedTerms, 1)
  assert.equal(counters.readCalls, 1)
  assert.equal(counters.modelCalls, 2)
  assert.ok(r1, 'HttpAgent runAgent should resolve')
  assert.ok(interruptPayload, 'r1 must pause with AG-UI interrupt')
  assert.equal(interruptPayload.reason, 'ask_user')
  assert.deepEqual(interruptPayload.metadata.options, ['按日期', '按金额'])
  assert.equal(observedEvents.filter(e => String(e.type).startsWith('turn.')).length, 0, 'zero Longe private turn.* events')
  assert.equal(observedEvents.filter(e => e.activityType === 'longe.baici.v1').length, 0, 'Baici disabled -> 0 cards')
  assert.ok(observedEvents.some(e => e.type === 'ACTIVITY_SNAPSHOT' && e.activityType === 'longe.tool.summary.v1'))

  // 2. Chromium submits the choice to the host. HttpAgent also handles the resume stream.
  const resume = (option, freeText) => ({ runId: 'ts-r2-resume', resume: [
    { interruptId: interruptPayload.id, status: 'resolved', payload: { selectedOptions: [option], freeText } }
  ] })
  async function continueInterview(option, freeText) {
    const events = []
    await client().runAgent(resume(option, freeText), { onEvent: ({ event }) => { events.push(event) } })
    assert.equal(events[0]?.type, 'RUN_STARTED')
    assert.equal(events.at(-1)?.type, 'RUN_FINISHED')
    assert.equal(events.at(-1).outcome.type, 'success')
    return { text: events.filter(e => e.type === 'TEXT_MESSAGE_CONTENT').map(e => e.delta).join(''),
      types: events.map(e => e.type) }
  }
  const bff = await listenHttp(async (req, res) => {
    if (req.url === '/api/resume' && req.method === 'POST') {
      const { option, freeText } = await readJsonBody(req)
      const result = await continueInterview(option, freeText)
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify(result))
      return
    }
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' })
    res.end(`<!doctype html><html lang="zh-CN"><head><meta charset="utf-8"><title>合同审查业务页</title></head><body>
      <h1>合成设备采购框架合同 CNT-2027-001</h1>
      <div id="question">${interruptPayload.message || interruptPayload.metadata.question}</div>
      <div id="options">
        ${interruptPayload.metadata.options.map(o => `<button class="opt" data-opt="${o}">${o}</button>`).join('')}
      </div>
      <input id="freeText" type="text" placeholder="补充要求" />
      <button id="submitResume">提交续答</button>
      <div id="answer"></div>
      <div id="eventLog"></div>
      <script>
        let chosen = '';
        document.querySelectorAll('.opt').forEach(btn => {
          btn.addEventListener('click', () => { chosen = btn.dataset.opt; btn.dataset.selected = 'true'; });
        });
        document.getElementById('submitResume').addEventListener('click', async () => {
          const freeText = document.getElementById('freeText').value;
          const resp = await fetch('/api/resume', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ option: chosen, freeText })
          });
          const { text, types } = await resp.json();
          document.getElementById('answer').textContent = text;
          document.getElementById('eventLog').textContent = types.join(',');
        });
      </script>
    </body></html>`)
  })
  t.after(() => bff.server.close())

  const browser = await chromium.launch({ executablePath: chrome, headless: true })
  t.after(() => browser.close())
  const page = await browser.newPage()
  await page.goto(`http://127.0.0.1:${bff.port}/`)
  await page.click('button[data-opt="按日期"]')
  await page.fill('#freeText', '只看第二期')
  await page.click('#submitResume')
  await page.waitForFunction(() => document.getElementById('answer').textContent.includes('15 天'))

  const browserAnswer = await page.textContent('#answer')
  const browserEvents = (await page.textContent('#eventLog')).split(',')
  assert.equal(counters.verifiedInterview, 1)
  assert.equal(counters.modelCalls, 3)
  assert.match(browserAnswer, /第二期验收款到期日由 30 天延后至 45 天（延后 15 天）.*第一期.*金额均无变化/)
  assert.ok(browserAnswer.includes('v1') && browserAnswer.includes('v2'))
  assert.ok(!browserEvents.some(e => e.startsWith('turn.')))

  // 3. Idempotent replay of ts-r2-resume -> ZERO extra model calls!
  const callsAfterResume = counters.modelCalls
  const replay = await continueInterview('按日期', '只看第二期')
  assert.equal(replay.text, browserAnswer)
  assert.equal(counters.readCalls, 1)
  assert.equal(counters.modelCalls, callsAfterResume, 'idempotent replay must trigger 0 additional model calls')

  // 4. Write attempt ("就按新版改合同") via official HttpAgent -> 0 writes!
  const writeAgent = client()
  writeAgent.setMessages([{ id: 'u3', role: 'user', content: '就按新版改合同' }])
  let refusal = ''
  await writeAgent.runAgent({ runId: 'ts-r3-write' }, {
    onTextMessageContentEvent: ({ event }) => { refusal += event.delta }
  })
  assert.match(refusal, /只读范围，无法修改合同/)
  assert.equal(counters.writeCalls, 0, 'read-only AG-UI session must perform 0 enterprise writes')

  // 5. Disconnect mid-stream + receipt recovery -> 0 duplicate executions!
  const callsBeforeDc = counters.modelCalls
  const disconnect = client()
  const dcMessages = [{ id: 'u4', role: 'user', content: '慢速对比' }]
  disconnect.setMessages(dcMessages)
  let sawFirstDelta = false
  let sawDisconnectTerminal = false
  try {
    await disconnect.runAgent({ runId: 'ts-r4-dc' }, {
      onTextMessageContentEvent: ({ event }) => {
        sawFirstDelta = event.delta.includes('断线前首段')
        disconnect.abortRun()
        releaseSlow()
      },
      onRunFinishedEvent: () => { sawDisconnectTerminal = true }
    })
  } catch (err) {
    if (err.name !== 'AbortError') throw err
  } finally {
    releaseSlow()
  }
  assert.equal(sawDisconnectTerminal, false, 'disconnect must occur before the first stream completes')
  assert.ok(sawFirstDelta, 'disconnect only after receiving the first SDK text delta')
  let recovered = null
  for (let i = 0; i < 200; i++) {
    const rec = await api('GET', `/v1/ag-ui/runs/${legalSession}/ts-r4-dc`, legalToken)
    if (rec.agUiOutcome === 'completed') {
      recovered = rec
      break
    }
    await new Promise(r => setTimeout(r, 50))
  }
  assert.ok(recovered, 'background turn must complete after SSE disconnect')
  assert.equal(recovered.assistantText, '断线前首段：后台续完（第二期延后15天）。')
  const dcReplay = client()
  dcReplay.setMessages(dcMessages)
  let recoveredText = ''
  await dcReplay.runAgent({ runId: 'ts-r4-dc' }, {
    onTextMessageContentEvent: ({ event }) => { recoveredText += event.delta }
  })
  assert.equal(recoveredText, recovered.assistantText)
  assert.equal(counters.modelCalls, callsBeforeDc + 1, 'disconnect + receipt recovery must execute exactly once')

  // 6. Explicit stop -> outcome=cancelled!
  const stopAgent = client()
  stopAgent.setMessages([{ id: 'u5', role: 'user', content: '待停止长任务' }])
  let stopAck
  let terminal
  await stopAgent.runAgent({ runId: 'ts-r5-stop' }, {
    onTextMessageContentEvent: () => {
      stopAck ??= api('POST', '/v1/ag-ui/runs/' + legalSession + '/ts-r5-stop/stop', legalToken)
    },
    onRunFinishedEvent: ({ event }) => { terminal = event.outcome.type }
  })
  assert.equal((await stopAck).stopped, true)
  assert.equal(terminal, 'cancelled')

  // 7. Unauthorized account gets an explicit refusal, not an empty answer or an unrelated failure.
  const limitedAgent = client(limitedSession, limitedToken)
  limitedAgent.setMessages([{ id: 'u1', role: 'user', content: '两版付款条件有什么变化' }])
  let limitedText = ''
  await limitedAgent.runAgent(
    { runId: 'ts-lim-1' },
    {
      onEvent({ event }) {
        if (event.type === 'TEXT_MESSAGE_CONTENT') limitedText += event.delta
      }
    }
  )
  assert.ok(!limitedText.includes('30 天') && !limitedText.includes('30天'), `must not leak v1 terms: ${limitedText}`)
  assert.match(limitedText, /无权读取旧版/)
  assert.equal(counters.deniedReads, 1)
  assert.equal(counters.readCalls, 2)
  assert.deepEqual(warnings, [])
  assert.equal(counters.writeCalls, 0)
})
