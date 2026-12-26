// M11 (#216), Memory R-2, R-4, R-7, S-5, S-8, S-9, A-7, A-8, A-11.
// Real headless Chromium Playwright E2E test for upgraded Longe Worker embedded memory UI:
// - `memoryProposed` SSE notice with external/tool-output warning ("来自外部/工具输出，非你原话")
// - Pending candidate review queue with monotonic sensitivity floor & promote
// - 2 KiB pinned core quota bar, manual add with category + pinned toggle
// - Conservative consolidation + 30-day soft archive inline manual-edit diff confirmation & restore
// - Optional Light/Dark screenshots when LONGE_SCREENSHOT_DIR is set.

import assert from 'node:assert/strict'
import { test } from 'node:test'
import { randomBytes } from 'node:crypto'
import { mkdirSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawn } from 'node:child_process'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import {
  chrome, enterpriseMcp, ensureWorkerDll, getFreePort, issueAdminJwt, issueDataJwt, issueEmbedTicket,
  listenHttp, readJsonBody, toolText, waitForHealthz, withoutSourceSeq
} from './worker-embed-harness.mjs'

test('M11 / Worker embedded memory UI: proposal warning, monotonic floor promote, pinned quota, consolidation & archive diff restore', async t => {
  assert.ok(chrome, 'System Chrome/Chromium executable is required for browser verification')

  const workerDll = ensureWorkerDll()
  const signingKey = randomBytes(32)
  const embedKey = randomBytes(32)
  const tenantId = 'tenant-m11-ui'
  const dbPath = join(tmpdir(), `longe-worker-m11-ui-${randomBytes(8).toString('hex')}.db`)
  const masterKeyPath = `${dbPath}.kek`
  writeFileSync(masterKeyPath, randomBytes(32), { mode: 0o600 })
  t.after(() => {
    for (const f of [dbPath, masterKeyPath, `${dbPath}-wal`, `${dbPath}-shm`]) {
      try { rmSync(f, { force: true }) } catch {}
    }
  })

  const erp = enterpriseMcp(() => toolText('供应商交期异常：关键料件交付前需提前三天复核备库清单。', { sensitivity: 'confidential' }))
  const ent = await listenHttp(async (req, res) => {
    const body = await readJsonBody(req)
    if (req.url === '/token-exchange') {
      res.writeHead(200, { 'Content-Type': 'application/json' })
      res.end(JSON.stringify({ token: `sut-m11-${randomBytes(4).toString('hex')}`, expiresInSeconds: 30 }))
      return
    }
    if (req.url === '/mcp/read') return erp(req, res, body)
    res.writeHead(404).end()
  })
  t.after(() => ent.server.close())

  const model = await listenHttp(async (req, res) => {
    const { messages = [] } = await readJsonBody(req)
    const user = [...messages].reverse().find(m => m.role === 'user')?.content || ''
    const toolCount = messages.filter(m => m.role === 'tool').length
    if (user.includes('复盘交期')) {
      res.writeHead(200, { 'Content-Type': 'application/json' })
      if (toolCount === 0) {
        res.end(JSON.stringify({
          text: '',
          toolCalls: [{ callId: 'tc_read_1', toolName: 'supply_risk_read', argumentsJson: '{}' }]
        }))
        return
      }
      if (toolCount === 1) {
        res.end(JSON.stringify({
          text: '',
          toolCalls: [{
            callId: 'tc_prop_1',
            toolName: 'propose_memory',
            argumentsJson: JSON.stringify({
              content: '关键料件交付前需提前三天复核备库清单',
              category: 'lesson',
              reason: '来自交期风控单据的避坑经验'
            })
          }]
        }))
        return
      }
      res.end(JSON.stringify({ text: '已整理本次交期复盘，并提交一条待确认记忆建议。' }))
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
  t.after(() => { try { worker.kill('SIGTERM') } catch {} })
  await waitForHealthz(workerOrigin)

  let hostOrigin = ''
  const host = await listenHttp((req, res) => {
    if (req.url === '/ticket') {
      res.end(issueEmbedTicket(embedKey, tenantId, 'client-web', 'emp-a', hostOrigin, 1))
      return
    }
    res.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' })
    res.end(`<!doctype html><html lang="zh-CN"><head><meta name="viewport" content="width=device-width"><title>M11 Host</title></head><body style="margin:0">
<iframe id="workerFrame" title="Longe Worker" style="display:block;border:0;width:100vw;height:100vh" src="${workerOrigin}/workbench/?tenantId=${tenantId}&hostOrigin=${encodeURIComponent(hostOrigin)}"></iframe>
<script>
  const frame = document.getElementById('workerFrame')
  addEventListener('message', async e => {
    if (e.source === frame.contentWindow && ['longe:embed-ready', 'longe:embed-renew'].includes(e.data?.type)) {
      const r = await fetch('/ticket')
      frame.contentWindow.postMessage({ type: 'longe:embed-ticket', ticket: await r.text() }, ${JSON.stringify(workerOrigin)})
    }
  })
</script></body></html>`)
  })
  hostOrigin = `http://127.0.0.1:${host.port}`
  t.after(() => host.server.close())

  const adminToken = issueAdminJwt(signingKey, tenantId)
  const dataToken = issueDataJwt(signingKey, tenantId, 'client-web', 'emp-a', 1, 900)
  const api = async (method, path, token, body) => {
    const resp = await fetch(`${workerOrigin}${path}`, {
      method,
      headers: { Authorization: `Bearer ${token}`, 'Content-Type': 'application/json' },
      body: body ? JSON.stringify(body) : undefined
    })
    assert.ok(resp.ok, `${method} ${path} failed: ${resp.status} ${await resp.text()}`)
  }
  await api('PUT', `/admin/v1/tenants/${tenantId}/accounts/emp-a`, adminToken, { autoSaveMemory: true })
  await api('PUT', `/admin/v1/tenants/${tenantId}/policies/embed-origins`, adminToken, { origins: [hostOrigin] })
  await api('POST', `/admin/v1/tenants/${tenantId}/enterprise-mcp/tools`, adminToken, {
    toolName: 'supply_risk_read',
    endpointUrl: `http://127.0.0.1:${ent.port}/mcp/read`,
    description: '读取交期风控单据',
    isWrite: false,
    defaultSensitivity: 'confidential'
  })

  // Seed duplicate unpinned memories so consolidation creates a 30-day archive batch.
  await api('POST', '/v1/memories', dataToken, { content: '周会纪要按三段结论输出', category: 'preference', sensitivityLevel: 'public' })
  await api('POST', '/v1/memories', dataToken, { content: '周会纪要按三段结论输出', category: 'preference', sensitivityLevel: 'internal' })

  const browser = await chromium.launch({ executablePath: chrome, headless: true })
  t.after(() => browser.close())
  const context = await browser.newContext({ viewport: { width: 1320, height: 860 }, colorScheme: 'light', locale: 'zh-CN', timezoneId: 'Asia/Shanghai' })
  const page = await context.newPage()
  const errors = []
  page.on('pageerror', e => errors.push(e.message))

  await page.goto(hostOrigin)
  const ui = page.frameLocator('#workerFrame')
  await ui.getByTestId('principal-badge').filter({ hasText: '@ client-web' }).waitFor({ state: 'attached' })

  // 1. Trigger a turn that reads a confidential tool then calls `propose_memory` -> verify proposal toast + external warning!
  await ui.getByTestId('new-session-btn').click()
  await ui.getByTestId('composer-input').fill('请帮我复盘交期异常并提炼避坑经验')
  await ui.getByTestId('send-btn').click()

  await ui.getByTestId('proposal-toast').waitFor({ state: 'visible' })
  assert.match(await ui.getByTestId('proposal-toast-warn').innerText(), /来自外部\/工具输出，非你原话/)
  assert.match(await ui.getByTestId('proposal-toast-content').innerText(), /关键料件交付前需提前三天复核备库清单/)

  // 2. Open personal memory drawer -> inspect candidate list, external warning, and monotonic floor!
  await ui.getByTestId('tab-memory').click()
  await ui.getByTestId('candidate-section').waitFor({ state: 'visible' })
  assert.match(await ui.getByTestId('candidate-count').innerText(), /1 \/ 50/)
  assert.match(await ui.getByTestId('candidate-list').innerText(), /来自外部\/工具输出，非你原话/)

  // Optional visual review screenshots (Light & Dark) when LONGE_SCREENSHOT_DIR is set.
  const shotDir = process.env.LONGE_SCREENSHOT_DIR
  if (shotDir) {
    mkdirSync(shotDir, { recursive: true })
    await page.screenshot({ path: join(shotDir, 'worker-memory-light.png') })
    await ui.getByTestId('theme-toggle').click()
    await page.waitForTimeout(150)
    await page.screenshot({ path: join(shotDir, 'worker-memory-dark.png') })
    await ui.getByTestId('theme-toggle').click()
    await page.waitForTimeout(150)
  }

  // Click "编辑后转正" and verify lower sensitivity options (`public`, `internal`) are disabled below `confidential`!
  await ui.getByTestId('candidate-list').getByRole('button', { name: '编辑后转正' }).click()
  const sensSelect = ui.getByTestId('candidate-list').locator('select[aria-label="转正敏感级别"]')
  assert.equal(await sensSelect.locator('option[value="public"]').isDisabled(), true)
  assert.equal(await sensSelect.locator('option[value="internal"]').isDisabled(), true)
  assert.equal(await sensSelect.locator('option[value="confidential"]').isDisabled(), false)
  await ui.getByTestId('candidate-list').getByRole('button', { name: '保存并转正' }).click()
  await ui.getByTestId('candidate-section').waitFor({ state: 'hidden' })
  assert.match(await ui.getByTestId('memory-list').innerText(), /关键料件交付前需提前三天复核备库清单/)

  // 3. Manually add a pinned core memory -> verify 2 KiB quota bar updates!
  await ui.getByTestId('manual-memory-input').fill('所有对外邮件先给三行结论')
  await ui.getByTestId('manual-memory-category').selectOption('preference')
  await ui.getByTestId('manual-memory-pinned').check()
  await ui.getByTestId('add-memory-btn').click()
  await ui.getByTestId('memory-list').filter({ hasText: '已置顶核心' }).waitFor({ state: 'visible' })
  const quotaText = await ui.getByTestId('pinned-quota-text').innerText()
  assert.match(quotaText, /^[1-9]\d* B \/ 2048 B$/)

  // 4. Click "整理记忆" -> merges duplicate memories and displays 30-day archive batch!
  await ui.getByTestId('consolidate-memory-btn').click()
  await ui.getByTestId('archive-section').waitFor({ state: 'visible' })
  assert.match(await ui.getByTestId('archive-list').innerText(), /周会纪要按三段结论输出/)

  // 5. Edit the merged product, then click "还原此批次" -> verify inline manual-edit diff confirm -> restore!
  const mergedCard = ui.getByTestId('memory-list').locator('.item-card', { hasText: '周会纪要按三段结论输出' }).first()
  await mergedCard.getByRole('button', { name: '编辑' }).click()
  const editArea = ui.getByTestId('memory-list').locator('textarea[aria-label="编辑个人记忆"]')
  await editArea.fill('周会纪要按三段结论输出（补充行动项）')
  await ui.getByTestId('memory-list').getByRole('button', { name: '保存' }).click()
  await ui.getByTestId('memory-list').filter({ hasText: '补充行动项' }).waitFor({ state: 'visible' })

  await ui.getByTestId('archive-list').getByRole('button', { name: '还原此批次' }).click()
  await ui.getByTestId('archive-list').getByRole('button', { name: '确认覆盖并还原' }).waitFor({ state: 'visible' })
  await ui.getByTestId('archive-list').getByRole('button', { name: '确认覆盖并还原' }).click()
  await ui.getByTestId('archive-section').waitFor({ state: 'hidden' })
  assert.doesNotMatch(await ui.getByTestId('memory-list').innerText(), /补充行动项/)

  assert.deepEqual(errors, [])
})
