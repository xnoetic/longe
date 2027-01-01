import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { startMockDengxiaServer } from '../applications/dengxia-mock/server.mjs'
import { launchShiyeHost, report, variant } from './shiye-host.mjs'

// M15 #341 — Round 1 full-chain end-to-end acceptance (against local dengxia-mock + mock OIDC + scripted loopback model):
// 1) Clean profile single-command `./lg data seed --write` creates full M15 synthetic demo data
//    (3-book mock catalog: 2 same-name + 1 group-only, minimal `ai.dengxia.reader`, 2 sourceKey notebooks + 1 manuscript in Shiye),
//    strictly idempotent on second run, and readable live by real Longe.Shiye.Worker in Chromium.
// 2) Continuous 甲 → 乙 → 丙 → 丁 flow in ONE clean profile with ZERO hand-editing of disk data:
//    - 读书 (§9 #1): install `ai.dengxia.reader`, read public book unauthenticated, offline error non-blank.
//    - 甲·问 Agent (§9 #2): select passage -> offer material card -> 0 model requests before Send -> Send -> citation jumps back to exact span.
//    - 乙·收进笔记 (§9 #3, #4, #5 + incognito): Shiye window CLOSED -> capture creates book by sourceKey; repeat click no duplicate;
//      two same-name books (`shanlin-jia` & `shanlin-yi`) land in TWO separate notebooks; unreferenced Q&A lands in 「未归类」;
//      incognito session explicitly warns copy-left-in-Shiye and captures with zero sessionPointer.
//    - 丙·划线自动进拾页 (§9 #6): confirm wiring -> highlight + thought lands in dedicated 「划线」 tab -> write personal commentary in Shiye ->
//      edit thought & delete highlight in Dengxia -> personal commentary preserved + marked 「原划线已删」 -> revoke wiring stops capture.
//    - 丙·Agent 按书目查原文 (§9 #7): grant `shanlin-jia` -> Agent `search_resource` & `read_resource_item` return volume + span + pointer;
//      unauthorized `shanlin-yi` & nonexistent book return byte-identical `(MISSING)`.
//    - 丁·整理成书稿 → 试排 → 排版技能差异卡修改（含拒绝保原文 + 接受落盘）→ 复试通过 → 受信确认发布 → 回执/可见性/改分组/撤回 → Agent 零发布能力 (§9 #8, #9).
//    - 全链路抓包审计 (§9 #13): manifest-only paths on /open/v1/*, refresh token never sent to business endpoints,
//      zero tokens in model payloads, zero tokens accessible to sandboxed reader/Shiye pages.

const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const ownerDialog = page => page.locator('dialog.ownerSheet[open]')
const modelsDialog = page => page.locator('dialog.modelPicker[open]')
const centre = page => page.locator('#settingsPage:not([hidden]) .modelCentre.embedded, dialog.modelCentre[open]')
const uiSheet = page => page.locator('dialog.uiDialog[open]').last()
const modal = page => page.locator('dialog#modal[open]')
const btn = (scope, name) => scope.getByRole('button', { name, exact: true })

const trusted = (page, path, body) => page.evaluate(async ([p, b]) => {
  const res = await fetch(p, {
    method: b === undefined ? 'GET' : 'POST',
    credentials: 'omit',
    body: b === undefined ? undefined : JSON.stringify(b),
    headers: {
      'Content-Type': 'application/json',
      'X-Longe-Client': 'ui',
      Authorization: 'Bearer ' + sessionStorage.getItem('longe:session')
    }
  })
  const data = await res.json().catch(() => ({}))
  if (!res.ok) throw Object.assign(new Error(data.code || String(res.status)), { code: data.code, status: res.status })
  return data
}, [path, body])

async function press(page, target) {
  for (let i = 0; i < 100; i++) {
    await target.hover({ position: { x: 4 + i % 2, y: 4 } })
    if (await target.evaluate(el => el.matches(':hover'))) return target.click()
    await page.waitForTimeout(50)
  }
  assert.fail('The application frame never received the pointer')
}

async function waitForNewBrowserUrl(logFile, previousCount) {
  const deadline = Date.now() + 30000
  while (Date.now() < deadline) {
    if (existsSync(logFile)) {
      const lines = readFileSync(logFile, 'utf8').trim().split('\n').filter(Boolean)
      if (lines.length > previousCount) return { url: lines.at(-1), count: lines.length }
    }
    await new Promise(r => setTimeout(r, 80))
  }
  throw new Error('Timed out waiting for Host to launch OAuth authorize URL')
}

function readShiyePrivate(profileDir) {
  const priv = join(profileDir, 'bundled-ai.longe.shiye-v1', 'private')
  const indexPath = join(priv, 'index.json')
  if (!existsSync(indexPath)) return { books: [], fullBooks: [], manuscripts: [] }
  const index = JSON.parse(readFileSync(indexPath, 'utf8'))
  const fullBooks = (index.books || []).map(b =>
    JSON.parse(readFileSync(join(priv, 'books', `${b.id}.json`), 'utf8'))
  )
  const manuscripts = (index.manuscripts || []).map(m =>
    JSON.parse(readFileSync(join(priv, 'manuscripts', `${m.id}.json`), 'utf8'))
  )
  return { index, books: index.books || [], fullBooks, manuscripts }
}

async function waitForCondition(fn, label, timeoutMs = 15000) {
  const deadline = Date.now() + timeoutMs
  let lastErr
  while (Date.now() < deadline) {
    try {
      const val = await fn()
      if (val) return val
    } catch (e) { lastErr = e }
    await new Promise(r => setTimeout(r, 120))
  }
  assert.fail(`Timed out waiting for ${label}${lastErr ? ': ' + lastErr.message : ''}`)
}

async function createScriptedModel(t) {
  let handler = () => ({ text: '已完成。' })
  const rawPayloads = []
  let observedTools = []
  const server = createServer((req, res) => {
    if (req.url === '/v1/models') {
      res.writeHead(200, { 'content-type': 'application/json' })
      res.end('{"data":[]}')
      return
    }
    let body = ''
    req.setEncoding('utf8')
    req.on('data', d => { body += d })
    req.on('end', () => {
      rawPayloads.push(body)
      const payload = JSON.parse(body || '{}')
      const toolNames = (payload.tools || []).map(x => x?.function?.name || x?.name).filter(Boolean)
      observedTools = toolNames
      const messages = payload.messages || []
      const asked = messages.findLastIndex(m => m.role === 'user')
      const toolMsgs = messages.slice(asked + 1).filter(m => m.role === 'tool')
      const outcome = handler({ payload, messages, toolMsgs, toolNames, step: toolMsgs.length })
      const part = v => res.write('data: ' + JSON.stringify(v) + '\n\n')
      res.writeHead(200, { 'content-type': 'text/event-stream' })
      if (outcome.calls?.length) {
        outcome.calls.forEach((call, idx) => {
          part({
            choices: [{
              index: 0,
              delta: {
                tool_calls: [{
                  index: idx,
                  id: `e2e_${Date.now()}_${messages.length}_${idx}`,
                  type: 'function',
                  function: { name: call.name, arguments: JSON.stringify(call.args) }
                }]
              }
            }]
          })
        })
        part({ choices: [{ index: 0, delta: {}, finish_reason: 'tool_calls' }], usage: { prompt_tokens: 28, completion_tokens: 18 } })
        res.end('data: [DONE]\n\n')
        return
      }
      part({ choices: [{ index: 0, delta: { content: outcome.text || '已完成。' } }] })
      part({ choices: [{ index: 0, delta: {}, finish_reason: 'stop' }], usage: { prompt_tokens: 28, completion_tokens: 14 } })
      res.end('data: [DONE]\n\n')
    })
  })
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  t.after(() => new Promise(resolve => { server.closeAllConnections(); server.close(resolve) }))
  return {
    baseURL: `http://127.0.0.1:${server.address().port}/v1`,
    setHandler: fn => { handler = fn },
    getRequestCount: () => rawPayloads.length,
    getRawPayloads: () => rawPayloads,
    getObservedTools: () => observedTools
  }
}

test('M15 #341 / Clean profile single `./lg data seed --write` creates complete synthetic demo data idempotently and renders in real Shiye' + variant, { timeout: 120000 }, async t => {
  assert.ok(chrome, 'System Chrome or Chromium binary is required')
  const dir = mkdtempSync(join(tmpdir(), 'longe-m15-seed-e2e-'))
  const profileDir = join(dir, 'profile')
  const env = {
    ...process.env,
    TMPDIR: dir,
    LONGE_DEV_HOME: profileDir,
    LONGE_DEV_PORT: '0',
    LONGE_TEST_FILE: join(dir, 'entry'),
    LONGE_DEV_PREBUILT: '1',
    PATH: dir + ':' + process.env.PATH
  }
  writeFileSync(join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n', { mode: 0o700 })
  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result
  let browser, host
  t.after(async () => {
    try { await browser?.close() }
    finally {
      try { await host?.stop() }
      finally { rmSync(dir, { recursive: true, force: true }) }
    }
  })

  host = await launchShiyeHost(env, run)

  // First run of unified `./lg data seed --write` on clean profile
  const s1 = run('./lg', 'data', 'seed', '--write')
  assert.equal(s1.installed, 0)
  assert.equal(s1.files.length, 2)
  assert.equal(s1.idempotent, true)
  assert.equal(s1.dengxia.created, 2)
  assert.deepEqual(s1.dengxia.mockServer.books, ['shanlin-jia', 'shanlin-yi', 'qunzu-miben'])
  assert.equal(s1.dengxia.mockServer.bookCatalog.filter(b => b.title === '山林考略').length, 2)
  assert.equal(s1.dengxia.mockServer.bookCatalog.filter(b => b.visibility === 'group').length, 1)
  assert.ok(existsSync(s1.dengxia.packages.reader.file))
  assert.equal(s1.shiye.createdBooks, 2)
  assert.equal(s1.shiye.createdManuscripts, 1)

  const disk1 = readShiyePrivate(profileDir)
  assert.equal(disk1.books.length, 2)
  assert.equal(disk1.manuscripts.length, 1)
  const filesAfter1 = readdirSync(s1.dengxia.folder).sort()

  // Second run of unified `./lg data seed --write` MUST be strictly idempotent
  const s2 = run('./lg', 'data', 'seed', '--write')
  assert.equal(s2.dengxia.created, 0)
  assert.equal(s2.shiye.createdBooks, 0)
  assert.equal(s2.shiye.createdManuscripts, 0)
  assert.deepEqual(readdirSync(s2.dengxia.folder).sort(), filesAfter1)
  const disk2 = readShiyePrivate(profileDir)
  assert.equal(disk2.books.length, 2)
  assert.equal(disk2.manuscripts.length, 1)
  assert.equal(disk2.index.revision, disk1.index.revision)

  // Verify real bundled Longe.Shiye.Worker loads BOTH seeded sourceKey notebooks and the seeded manuscript cleanly in Chromium!
  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 860 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  ctx.setDefaultTimeout(20000)
  const pageErrors = []
  ctx.on('page', p => p.on('pageerror', e => pageErrors.push(e.message)))
  const page = await ctx.newPage()
  await page.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await page.locator('#library').waitFor()

  const cat = await trusted(page, '/api/catalogue')
  const shiyeEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.shiye')
  const preview = await trusted(page, '/api/preview', shiyeEntry.bundle)
  const change = { action: preview.action, requestId: crypto.randomUUID().replaceAll('-', ''), digest: preview.digest, revision: preview.revision, generation: preview.generation }
  const trial = await trusted(page, '/api/trial', { key: preview.key, change, package: shiyeEntry.bundle, seal: preview.seal })
  const applied = await trusted(page, '/api/actions', { key: preview.key, change, package: shiyeEntry.bundle, seal: preview.seal, trial: { stamp: trial.stamp, ready: true } })
  assert.equal(applied.phase, 'applied')

  await page.reload()
  await page.locator('#list').waitFor()
  await page.locator(`#list article[data-key="${shiyeEntry.key}"]`).getByRole('button', { name: '打开', exact: true }).click()
  const shFrame = appFrame(page)
  await shFrame.locator('#bookList .rowItem', { hasText: '山林考略' }).nth(1).waitFor()
  assert.equal(await shFrame.locator('#bookList .rowItem', { hasText: '山林考略' }).count(), 2)
  await press(page, shFrame.locator('#tabManuscripts'))
  await shFrame.locator('#manuscriptList .rowItem', { hasText: '山林研习稿' }).waitFor()
  assert.deepEqual(pageErrors, [])
})

test('M15 #341 / Round 1 continuous 甲乙丙丁 full-chain E2E (read, ask, capture, highlights, search, manuscript, typeset, diff-write, publish, visibility, withdraw & packet audit)' + variant, { timeout: 900000 }, async t => {
  assert.ok(chrome, 'System Chrome or Chromium binary is required')
  mkdirSync(report, { recursive: true })

  const capturedTraffic = []
  const mock = await startMockDengxiaServer({
    enableMockOidc: true,
    oidcIssuer: 'https://id.xnoetic.com',
    onRequest: entry => capturedTraffic.push(entry)
  })
  t.after(() => mock.close())
  const mockModel = await createScriptedModel(t)

  const dir = mkdtempSync(join(tmpdir(), 'longe-m15-full-e2e-'))
  const profileDir = join(dir, 'profile')
  const browserLog = join(dir, 'browser-urls.log')
  const env = {
    ...process.env,
    TMPDIR: dir,
    LONGE_DEV_HOME: profileDir,
    LONGE_DEV_PORT: '0',
    LONGE_TEST_FILE: join(dir, 'entry'),
    LONGE_BROWSER_LOG: browserLog,
    LONGE_DEV_PREBUILT: '1',
    LONGE_DEV_MEMORY_VAULT: '1',
    LONGE_DEV_ORIGIN_MAP: `https://dengxia.ai=${mock.origin};https://id.xnoetic.com=${mock.origin}`,
    PATH: dir + ':' + process.env.PATH
  }
  writeFileSync(join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\nprintf "%s\\n" "$1" >> "$LONGE_BROWSER_LOG"\n',
    { mode: 0o700 })
  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result

  let browser, host
  const outside = [], pageErrors = []
  t.after(async () => {
    try { await browser?.close() }
    finally {
      try { await host?.stop() }
      finally { rmSync(dir, { recursive: true, force: true }) }
    }
  })

  host = await launchShiyeHost(env, run)
  const { origin } = host

  // Pack the real minimal Dengxia reader (`https://dengxia.ai` + `https://id.xnoetic.com` manifest) WITHOUT pre-seeding Shiye
  // so every single notebook, highlight, and manuscript below is produced purely through real UI actions with zero disk edits!
  const readerPkgPath = join(dir, 'dengxia-reader-1.0.0.longe')
  const packed = run('./lg', 'pack', join(root, 'tests', 'applications', 'dengxia-reader'), readerPkgPath, '--write')
  assert.ok(existsSync(packed.file))

  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const ctx = await browser.newContext({ viewport: { width: 1360, height: 880 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  ctx.setDefaultTimeout(25000)
  ctx.on('page', p => p.on('pageerror', e => pageErrors.push(e.message)))
  await ctx.route('**/*', route => {
    if (new URL(route.request().url()).origin === origin) return route.continue()
    outside.push(route.request().url())
    return route.abort()
  })

  const page = await ctx.newPage()
  await page.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await page.locator('#library').waitFor()

  async function installBundle(bundle) {
    const preview = await trusted(page, '/api/preview', bundle)
    const change = {
      action: preview.action,
      requestId: crypto.randomUUID().replaceAll('-', ''),
      digest: preview.digest,
      revision: preview.revision,
      generation: preview.generation
    }
    const trial = await trusted(page, '/api/trial', { key: preview.key, change, package: bundle, seal: preview.seal })
    const applied = await trusted(page, '/api/actions', {
      key: preview.key, change, package: bundle, seal: preview.seal, trial: { stamp: trial.stamp, ready: true }
    })
    assert.equal(applied.phase, 'applied')
    return preview.key
  }

  // Install bundled Workbench, bundled Skill Library (with 「灯下排版」), and bundled Shiye Notes!
  const cat = await trusted(page, '/api/catalogue')
  const wbEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.workbench')
  const shiyeEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.shiye')
  const skillsEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.skills')
  assert.ok(wbEntry && shiyeEntry && skillsEntry, 'All bundled apps must exist')
  const st0 = await trusted(page, '/api/state')
  for (const entry of [wbEntry, skillsEntry, shiyeEntry]) {
    if (!st0.applications.some(a => a.key === entry.key)) await installBundle(entry.bundle)
  }
  const wbKey = wbEntry.key
  const shiyeKey = shiyeEntry.key

  // Allow mock loopback origin in Developer Mode (required for LONGE_DEV_ORIGIN_MAP transport rewrite).
  await trusted(page, '/api/developer', { enabled: true, confirmed: true })
  await trusted(page, '/api/network/loopback', { origin: mock.origin, allowed: true })

  // Install `ai.dengxia.reader` through real install modal!
  await page.locator('#file').setInputFiles(readerPkgPath)
  await modal(page).waitFor()
  await btn(modal(page), '确认安装').click()
  await modal(page).waitFor({ state: 'hidden' })
  const st1 = await trusted(page, '/api/state')
  const readerApp = st1.applications.find(a => a.id === 'ai.dengxia.reader')
  assert.ok(readerApp, 'ai.dengxia.reader must be installed')
  const readerKey = readerApp.key

  async function ensureWiring(userKey, providerKey, iface) {
    const wiring = await trusted(page, '/api/wiring')
    if ((wiring.rows || []).some(r => r.user?.key === userKey && r.provider?.key === providerKey && r.interface === iface && r.code === 'OK')) return
    const st = await trusted(page, '/api/state')
    const u = st.applications.find(a => a.key === userKey)
    const p = st.applications.find(a => a.key === providerKey)
    await trusted(page, '/api/wiring/confirm', {
      user: userKey, provider: providerKey, interface: iface,
      userRevision: u.installation.revision, providerRevision: p.installation.revision
    })
  }

  async function openAppByKey(key, ariaLabel) {
    if (await page.locator('#openApps').isVisible().catch(() => false)) {
      await page.locator('#openApps').click()
    }
    await page.locator('#list').waitFor()
    await page.locator(`#list article[data-key="${key}"]`).getByRole('button', { name: '打开', exact: true }).click()
    const pane = page.locator(`#surface .appPane[data-slot="main"][aria-label="${ariaLabel}"]:not([hidden])`)
    await pane.waitFor()
    return pane.frameLocator('iframe')
  }

  async function openReaderTab() {
    run('bash', 'build/local.sh', 'up', '--open', '--apps')
    const tab = await ctx.newPage()
    await tab.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
    await tab.locator('#list').waitFor()
    await tab.locator(`#list article[data-key="${readerKey}"]`).getByRole('button', { name: '打开', exact: true }).click()
    const frame = tab.frameLocator('#surface .appPane[aria-label="灯下"] iframe')
    await frame.locator('#fragment', { hasText: 'SHANLIN-JIA-V1' }).waitFor({ timeout: 20000 })
    return { tab, frame }
  }

  async function grantResource(deskFrame, providerKey, containerId, isWrite = false) {
    await press(page, deskFrame.locator('#add'))
    await press(page, deskFrame.getByText(isWrite ? '授权外部资料写入…' : '授权外部资料…', { exact: true }))
    const sheet = ownerDialog(page)
    await sheet.waitFor()
    const provRadio = sheet.locator(`input[name="resourceProvider"][value="${providerKey}"]`)
    const containerInput = sheet.locator(`input[value="${containerId}"]`)
    if (!isWrite) {
      await provRadio.waitFor()
      await provRadio.check()
    } else {
      await Promise.race([provRadio.waitFor(), containerInput.waitFor()])
      if (await provRadio.isVisible().catch(() => false)) await provRadio.check()
    }
    await containerInput.waitFor()
    await containerInput.check()
    await btn(sheet, isWrite ? '授权单本写入提议' : '授权只读一次').click()
    await sheet.waitFor({ state: 'hidden' })
  }

  // =========================================================================
  // STAGE 1 (读书, §9 #1): Unauthenticated read of public book + offline clear error (no blank screen)
  // =========================================================================
  const readerSession = await openReaderTab()
  const dx = readerSession.frame
  assert.equal(await dx.locator('#bookList .itemBtn', { hasText: '山林考略' }).count(), 2, 'Two same-title public books visible without login')
  assert.equal(await dx.locator('#bookList .itemBtn', { hasText: '分组秘录' }).count(), 0, 'Group-only book hidden without login')

  // Simulate network offline -> reload volume -> shows non-blank clear error, then recover cleanly!
  mock.setMode('unavailable')
  await dx.locator('#volTabs button[data-volume-id="v2"]').click()
  await dx.locator('#errorBanner:not([hidden])').waitFor()
  const offlineText = await dx.locator('#errorText').innerText()
  assert.ok(offlineText.length > 0 && (await dx.locator('body').innerText()).trim().length > 20, 'Offline UI must explain error without blank screen')
  mock.setMode('normal')
  await dx.locator('#volTabs button[data-volume-id="v1"]').click()
  await dx.locator('#fragment', { hasText: 'SHANLIN-JIA-V1' }).waitFor()

  // =========================================================================
  // STAGE 2 (甲·问 Agent, §9 #2): Wire ask + read -> offer card -> 0 requests before Send -> Send -> citation jumps back!
  // =========================================================================
  await ensureWiring(readerKey, wbKey, 'ai.longe.workbench.ask@1')
  await ensureWiring(wbKey, readerKey, 'longe.resource.read@1')
  await ensureWiring(wbKey, shiyeKey, 'longe.note.capture@1')
  await ensureWiring(wbKey, shiyeKey, 'longe.resource.read@1')
  await ensureWiring(wbKey, shiyeKey, 'longe.resource.write@1')

  const desk = await openAppByKey(wbKey, 'Agent 工作台')
  await desk.locator('#input').waitFor()

  // Configure local scripted loopback model in Workbench settings
  await press(page, desk.locator('#model'))
  await btn(modelsDialog(page), '添加模型提供方').or(btn(modelsDialog(page), '管理模型提供方')).click()
  const view = centre(page)
  await btn(view, '添加提供方').first().click()
  await btn(uiSheet(page), '没找到？添加自定义').click()
  await uiSheet(page).getByLabel('显示名称').fill('全链路验收模型')
  await uiSheet(page).getByLabel('服务地址').fill(mockModel.baseURL)
  await btn(uiSheet(page), '添加').click()
  await view.getByRole('heading', { name: '全链路验收模型' }).waitFor()
  await btn(view, '编辑连接').click()
  await btn(uiSheet(page), '高级设置（JSON）').click()
  await uiSheet(page).getByLabel('高级设置').fill(JSON.stringify({
    kind: 'openai-compatible', api: 'openai-completions', baseURL: mockModel.baseURL,
    displayName: '全链路验收模型', models: [{ id: 'e2e-model', name: '全链路模型', contextWindow: 131072, maxTokens: 8192 }]
  }))
  await btn(uiSheet(page), '保存').click()
  await view.getByRole('switch', { name: '在选择器里显示 全链路模型' }).waitFor()
  if (await page.locator('#settingsBack').isVisible()) await page.locator('#settingsBack').click()
  else await btn(view, '关闭模型提供方').click()
  await view.waitFor({ state: 'hidden' })
  await press(page, desk.locator('#model'))
  await modelsDialog(page).locator('.mpRow').filter({ hasText: '全链路模型' }).waitFor()
  // web/models.js ignores clicks within 250ms of opening the picker to prevent double-click fallthrough.
  await page.waitForTimeout(300)
  await modelsDialog(page).locator('.mpRow').filter({ hasText: '全链路模型' }).click()
  await modelsDialog(page).waitFor({ state: 'hidden' })

  async function sendTurn(text) {
    const before = await desk.locator('#record > [data-kind="answer"], #record > [data-kind="failed"], #record > [data-kind="stopped"]').count()
    await desk.locator('#input').fill(text)
    await desk.locator('#send:enabled').waitFor()
    await press(page, desk.locator('#send'))
    for (let i = 0; i < 300; i++) {
      const now = await desk.locator('#record > [data-kind="answer"], #record > [data-kind="failed"], #record > [data-kind="stopped"]').count()
      const stopHidden = await desk.locator('#stop').isHidden()
      if (now > before && stopHidden) return
      await page.waitForTimeout(100)
    }
    assert.fail(`Turn did not settle for: ${text}`)
  }

  // In Dengxia reader (`shanlin-jia` v1), select span 0-12 and click「问 Agent」
  await dx.locator('#markStart').fill('0')
  await dx.locator('#markEnd').fill('12')
  await dx.locator('#sendToAgentBtn').click()
  await dx.locator('#offerResult', { hasText: '工作台已收下' }).waitFor()
  await desk.locator('.materialCard', { hasText: '晨雾起于松岗' }).waitFor()
  // Before user clicks Send, ZERO requests may go to the model!
  assert.equal(mockModel.getRequestCount(), 0, 'Offering a material card must send ZERO model requests before user clicks Send')

  mockModel.setHandler(() => ({ text: '甲本卷一开篇描绘松岗晨雾与石涧清泉。' }))
  await sendTurn('请概括甲本卷一开头')
  assert.equal(mockModel.getRequestCount(), 1)
  const citeLink = desk.locator('[data-kind="answer"] [data-ref-uri="longe://dengxia/shanlin-jia/v1:0-12"]').last()
  await citeLink.waitFor()

  // Clicking the citation opens/locates Dengxia at the exact span `0-12`!
  await press(page, citeLink)
  const sideDx = page.frameLocator('#surface .appPane[aria-label="灯下"] iframe')
  await sideDx.locator('#fragment[data-located-span="0-12"]').waitFor({ timeout: 15000 })

  // =========================================================================
  // STAGE 3 (乙·收进笔记, §9 #3, #4, #5 + 无痕):
  // Shiye window is STILL CLOSED! Capture `shanlin-jia`, deduplicate, capture same-name `shanlin-yi`,
  // capture uncategorized Q&A, and capture from incognito session!
  // =========================================================================
  // Helper: click 「收进笔记」 on latest answer; if Host prompts cross-app source confirmation, confirm 「确认收进」.
  async function captureLatestAnswer(deskFrame) {
    const capBtn = deskFrame.locator('.noteCaptureBtn').last()
    const wasCaptured = (await capBtn.getAttribute('data-captured')) === 'true'
    await press(page, capBtn)
    if (wasCaptured) {
      await modal(page).waitFor({ timeout: 2500 }).catch(() => {})
    } else {
      await Promise.race([
        capBtn.evaluate(el => new Promise(resolve => {
          if (el.getAttribute('data-captured') === 'true') return resolve()
          const obs = new MutationObserver(() => { if (el.getAttribute('data-captured') === 'true') { obs.disconnect(); resolve() } })
          obs.observe(el, { attributes: true, attributeFilter: ['data-captured'] })
        })),
        modal(page).waitFor()
      ])
    }
    if (await modal(page).isVisible().catch(() => false)) {
      await modal(page).locator('#actions').getByRole('button', { name: '确认收进', exact: true }).click()
      await modal(page).waitFor({ state: 'hidden' })
    }
    await deskFrame.locator('.noteCaptureBtn[data-captured="true"]').last().waitFor()
  }

  assert.equal(await page.locator('#surface .appPane[aria-label="拾页笔记"]').count(), 0, 'Shiye window must be closed during capture')
  await captureLatestAnswer(desk)
  await desk.locator('.noteOpenLink').last().waitFor()

  let priv = readShiyePrivate(profileDir)
  assert.equal(priv.books.length, 1)
  assert.equal(priv.books[0].name, '山林考略')
  assert.ok(priv.books[0].sourceKey.endsWith('/shanlin-jia'))
  assert.equal(priv.fullBooks[0].notes.length, 1)

  // Repeat click MUST NOT create a duplicate note!
  await captureLatestAnswer(desk)
  await page.waitForTimeout(350)
  priv = readShiyePrivate(profileDir)
  assert.equal(priv.fullBooks[0].notes.length, 1, 'Repeat capture click must be idempotent with 0 duplicates')

  // Ask on same-name second book (`shanlin-yi`, also named 《山林考略》) -> capture -> lands in a SECOND distinct notebook!
  await dx.locator('#bookList .itemBtn[data-book-id="shanlin-yi"]').click()
  await dx.locator('#fragment', { hasText: 'SHANLIN-YI-V1' }).waitFor()
  await dx.locator('#markStart').fill('0')
  await dx.locator('#markEnd').fill('12')
  await dx.locator('#sendToAgentBtn').click()
  await dx.locator('#offerResult', { hasText: '工作台已收下' }).waitFor()
  await desk.locator('.materialCard').waitFor()
  mockModel.setHandler(() => ({ text: '乙本卷一记录古道行旅。' }))
  await sendTurn('请概括乙本卷一开头')
  await captureLatestAnswer(desk)
  await waitForCondition(() => readShiyePrivate(profileDir).books.length === 2, 'second same-name notebook created')
  priv = readShiyePrivate(profileDir)
  assert.equal(priv.books.filter(b => b.name === '山林考略').length, 2, 'Two same-name books must land in 2 separate notebooks')
  assert.notEqual(priv.books[0].sourceKey, priv.books[1].sourceKey)

  // Ask a plain question with NO book -> capture -> lands in 「未归类」!
  mockModel.setHandler(() => ({ text: '今日山间多云，出行宜带轻伞。' }))
  await sendTurn('不带书的普通问题：今日出行要带伞吗？')
  await captureLatestAnswer(desk)
  await waitForCondition(() => readShiyePrivate(profileDir).books.some(b => b.name === '未归类'), 'uncategorized notebook created')

  // Incognito session -> ask -> click「收进笔记」-> shows explicit copy warning -> confirm -> captured with zero sessionPointer!
  await press(page, desk.locator('#more'))
  await desk.locator('#menu:popover-open button', { hasText: '新建无痕会话（零记忆）' }).click()
  await desk.locator('#incognitoBadge').waitFor()
  await press(page, desk.locator('#model'))
  await modelsDialog(page).locator('.mpRow').filter({ hasText: '全链路模型' }).waitFor()
  await page.waitForTimeout(300)
  await modelsDialog(page).locator('.mpRow').filter({ hasText: '全链路模型' }).click()
  await modelsDialog(page).waitFor({ state: 'hidden' })
  mockModel.setHandler(() => ({ text: '无痕会话的一条可收回答。' }))
  await sendTurn('无痕会话测试提问')
  await press(page, desk.locator('.noteCaptureBtn').last())
  const incogDlg = modal(page)
  await incogDlg.waitFor()
  assert.ok((await incogDlg.innerText()).includes('会在拾页留下这一条的副本'), 'Incognito capture must explain local copy')
  await incogDlg.locator('#actions').getByRole('button', { name: '确认收进', exact: true }).click()
  await incogDlg.waitFor({ state: 'hidden' })
  await waitForCondition(() => {
    const uncat = readShiyePrivate(profileDir).fullBooks.find(b => b.name === '未归类')
    return uncat && uncat.notes.some(n => n.body.includes('无痕会话的一条可收回答'))
  }, 'incognito note captured into 未归类')
  const incogNote = readShiyePrivate(profileDir).fullBooks.find(b => b.name === '未归类').notes.find(n => n.body.includes('无痕会话的一条可收回答'))
  assert.equal(incogNote.capture?.sessionPointer ?? null, null, 'Incognito capture must leave ZERO sessionPointer')

  // =========================================================================
  // STAGE 4 (丙·划线自动进拾页, §9 #6):
  // Confirm Dengxia -> Shiye capture wiring -> highlight & thought lands in 「划线」 ->
  // add personal commentary -> edit & delete highlight preserves commentary + marks 「原划线已删」 ->
  // revoke wiring stops further captures!
  // =========================================================================
  await ensureWiring(readerKey, shiyeKey, 'longe.note.capture@1')
  await dx.locator('#bookList .itemBtn[data-book-id="shanlin-jia"]').click()
  await dx.locator('#fragment', { hasText: 'SHANLIN-JIA-V1' }).waitFor()
  await dx.locator('#markStart').fill('0')
  await dx.locator('#markEnd').fill('12')
  await dx.locator('#markColor').selectOption('jade')
  await dx.locator('#markThought').fill('甲本首句划线想法')
  await dx.locator('#addMarkBtn').click()

  const getJiaHighlights = () => {
    const jiaBook = readShiyePrivate(profileDir).fullBooks.find(b => b.sourceKey?.endsWith('/shanlin-jia'))
    return (jiaBook?.notes || []).filter(n => n.capture?.kind === 'highlight')
  }
  await waitForCondition(() => getJiaHighlights().length === 1, 'highlight auto-captured into Shiye')

  // Open Shiye -> open 《山林考略》(shanlin-jia) -> switch to 「划线」 -> write personal commentary!
  const shFrame = await openAppByKey(shiyeKey, '拾页笔记')
  const jiaBookId = readShiyePrivate(profileDir).books.find(b => b.sourceKey?.endsWith('/shanlin-jia')).id
  await shFrame.locator(`#bookList .rowItem[data-book-id="${jiaBookId}"]`).waitFor()
  await press(page, shFrame.locator(`#bookList .rowItem[data-book-id="${jiaBookId}"]`))
  await press(page, shFrame.locator('#subTabHighlights'))
  await shFrame.locator('#highlightList .hlRow').first().click()
  await shFrame.locator('#hlThought', { hasText: '甲本首句划线想法' }).waitFor()
  const personalNote = '我在拾页亲手写的补充：此句可入书稿第一卷。'
  await shFrame.locator('#highlightUserNote').fill(personalNote)
  await press(page, shFrame.locator('#saveHighlightNoteBtn'))
  await shFrame.locator('#status.ok').waitFor()

  // Edit thought then delete highlight in Dengxia -> Shiye preserves personalNote and marks 「原划线已删」!
  const hlCard = dx.locator('#markList .markCard', { hasText: '甲本首句划线想法' })
  await hlCard.locator('.editMarkBtn').click()
  await dx.locator('#markList .editThoughtInput').fill('甲本首句修订想法')
  await dx.locator('#markList .saveThoughtBtn').click()
  await waitForCondition(() => getJiaHighlights()[0]?.capture?.entries?.some(e => e.text === '甲本首句修订想法'), 'updated highlight thought')
  const hlCard2 = dx.locator('#markList .markCard', { hasText: '甲本首句修订想法' })
  await hlCard2.locator('.delMarkBtn').click()
  await waitForCondition(() => {
    const h = getJiaHighlights()[0]
    return h?.capture?.deleted === true && h?.capture?.userNote === personalNote
  }, 'deleted highlight preserves userNote and sets deleted=true')

  // Revoke Dengxia -> Shiye capture wiring -> new highlight MUST NOT arrive in Shiye!
  const wiresBeforeRevoke = await trusted(page, '/api/wiring')
  const capRow = wiresBeforeRevoke.rows.find(r => r.user?.key === readerKey && r.provider?.key === shiyeKey && r.interface === 'longe.note.capture@1')
  await trusted(page, '/api/wiring/revoke', {
    user: readerKey, provider: shiyeKey, interface: 'longe.note.capture@1',
    userRevision: capRow.user.revision, providerRevision: capRow.provider.revision
  })
  await dx.locator('#markStart').fill('20')
  await dx.locator('#markEnd').fill('32')
  await dx.locator('#markThought').fill('撤线后不应入拾页')
  await dx.locator('#addMarkBtn').click()
  await dx.locator('#markList .markCard', { hasText: '撤线后不应入拾页' }).waitFor()
  await page.waitForTimeout(500)
  assert.equal(getJiaHighlights().length, 1, 'Revoked capture wiring must stop further highlight sync')

  // =========================================================================
  // STAGE 5 (丙·Agent 按书目查原文, §9 #7):
  // Switch back to Workbench -> new normal session -> grant `shanlin-jia` ->
  // search & read `shanlin-jia` succeeds; unauthorized `shanlin-yi` & nonexistent book return byte-identical (MISSING)!
  // =========================================================================
  const desk2 = await openAppByKey(wbKey, 'Agent 工作台')
  await desk2.locator('#input').waitFor()
  await page.locator('#newSession').click()
  await desk2.locator('#incognitoBadge').waitFor({ state: 'hidden' })
  await press(page, desk2.locator('#model'))
  await modelsDialog(page).locator('.mpRow').filter({ hasText: '全链路模型' }).waitFor()
  await page.waitForTimeout(300)
  await modelsDialog(page).locator('.mpRow').filter({ hasText: '全链路模型' }).click()
  await modelsDialog(page).waitFor({ state: 'hidden' })

  await grantResource(desk2, readerKey, 'shanlin-jia', false)

  let searchOutputs = []
  mockModel.setHandler(({ toolMsgs }) => {
    if (toolMsgs.length === 0) {
      return {
        calls: [
          { name: 'search_resource', args: { resourceId: 'shanlin-jia', query: '青苔石桥' } },
          { name: 'search_resource', args: { resourceId: 'shanlin-yi', query: 'SHANLIN-YI-V1' } },
          { name: 'search_resource', args: { resourceId: 'no-such-book-999', query: '青苔石桥' } }
        ]
      }
    }
    if (toolMsgs.length === 3) {
      const hit = JSON.parse(toolMsgs[0].content).hits[0]
      return { calls: [{ name: 'read_resource_item', args: { resourceId: 'shanlin-jia', itemId: hit.itemId, start: hit.start, end: hit.end } }] }
    }
    searchOutputs = toolMsgs.map(m => m.content)
    return { text: '已按书目查得《山林考略》甲本卷一「青苔石桥」原段。' }
  })
  await sendTurn('请查《山林考略》甲本里的「青苔石桥」')
  assert.equal(searchOutputs.length, 4)
  const hitRes = JSON.parse(searchOutputs[0])
  assert.equal(hitRes.ok, true)
  assert.equal(hitRes.hits[0].itemId, 'v1')
  assert.ok(hitRes.hits[0].pointer.startsWith('longe://dengxia/shanlin-jia/v1:'))
  // Unauthorized same-name book MUST be byte-for-byte indistinguishable from nonexistent book!
  assert.equal(searchOutputs[1], searchOutputs[2], 'Unauthorized book and nonexistent book must return byte-identical (MISSING)')
  assert.ok(searchOutputs[1].includes('(MISSING)'))
  const readRes = JSON.parse(searchOutputs[3])
  assert.equal(readRes.ok, true)
  assert.ok(readRes.body.includes('青苔石桥'))

  // =========================================================================
  // STAGE 6 (丁·整理成书稿 → 登录 → 试排发现问题 → 灯下排版技能 + 差异卡拒绝/接受 → 复试通过, §9 #8, #9):
  // =========================================================================
  const sh2 = await openAppByKey(shiyeKey, '拾页笔记')
  await press(page, sh2.locator(`#bookList .rowItem[data-book-id="${jiaBookId}"]`))
  // Turn captured notebook into standalone manuscript without hand-editing disk!
  await press(page, sh2.locator('#copyBookToManuscriptBtn'))
  await sh2.locator('#msIdTag').waitFor({ state: 'visible' })
  const msId = (await sh2.locator('#msIdTag').innerText()).trim()
  assert.ok(msId.startsWith('ms_'))
  const vol1Id = (await sh2.locator('#volumeIdTag').innerText()).trim()
  assert.ok(vol1Id.startsWith('vol_'))

  // Set manuscript metadata & introduce 1 formatting issue (`**加粗语法**`) into volume 1 so typeset catches it!
  await sh2.locator('#msTitleInput').fill('山林全链路验收稿')
  await sh2.locator('#msAuthorInput').fill('全链路作者')
  await sh2.locator('.paraInput').first().fill('## 卷一\n\n此处故意含**加粗语法**供试排检出。')
  await press(page, sh2.locator('#saveBtn'))
  await sh2.locator('#status').filter({ hasText: '已保存' }).waitFor()
  const brokenBodyBeforeReject = '## 卷一\n\n此处故意含**加粗语法**供试排检出。'

  // Unauthenticated click 「发布到灯下」 guides to login first!
  let seenUrls = existsSync(browserLog) ? readFileSync(browserLog, 'utf8').trim().split('\n').filter(Boolean).length : 0
  await press(page, sh2.locator('#publishBtn'))
  await modal(page).getByRole('heading', { name: '连接灯下账户' }).waitFor()
  await btn(modal(page), '登录并连接灯下账户').click()
  const authLaunch = await waitForNewBrowserUrl(browserLog, seenUrls)
  seenUrls = authLaunch.count
  const rewrittenAuth = authLaunch.url.replace('https://id.xnoetic.com', mock.origin)
  const authCb = await fetch(rewrittenAuth, { redirect: 'follow' })
  assert.equal(authCb.status, 200)
  await modal(page).waitFor({ state: 'hidden' })

  // Consent to typeset once -> run typeset -> detects issue & disables 「发布到灯下」!
  await press(page, sh2.locator('#typesetBtn'))
  await modal(page).getByRole('heading', { name: '把这份书稿发到灯下试排' }).waitFor()
  await btn(modal(page), '同意试排').click()
  await modal(page).waitFor({ state: 'hidden' })
  await sh2.locator('#typesetSummaryTitle').filter({ hasText: '格式问题' }).waitFor()
  assert.equal(await sh2.locator('#publishBtn').isDisabled(), true, 'Publish button MUST be disabled when typeset has issues')

  // Switch to Workbench -> authorize read & write on `msId` -> select bundled 「灯下排版」 skill ->
  // FIRST propose a bad edit & REJECT (verbatim unchanged!), THEN propose formatting fix & ACCEPT -> re-typeset passes!
  const desk3 = await openAppByKey(wbKey, 'Agent 工作台')
  await desk3.locator('#input').waitFor()
  await page.locator('#newSession').click()
  await press(page, desk3.locator('#model'))
  await modelsDialog(page).locator('.mpRow').filter({ hasText: '全链路模型' }).waitFor()
  await page.waitForTimeout(300)
  await modelsDialog(page).locator('.mpRow').filter({ hasText: '全链路模型' }).click()
  await modelsDialog(page).waitFor({ state: 'hidden' })

  await grantResource(desk3, shiyeKey, msId, false)
  await grantResource(desk3, shiyeKey, msId, true)

  // Turn A: Agent proposes edit -> user REJECTS -> verify manuscript volume 1 is 100% verbatim unchanged!
  let vol1Digest = ''
  mockModel.setHandler(({ toolMsgs }) => {
    if (toolMsgs.length === 0) return { calls: [{ name: 'read_resource', args: { resourceId: msId, action: 'read' } }] }
    if (toolMsgs.length === 1) {
      const rd = JSON.parse(toolMsgs[0].content)
      vol1Digest = rd.items.find(i => i.id === vol1Id).digest
      return {
        calls: [{
          name: 'propose_resource_write',
          args: { containerId: msId, itemId: vol1Id, mode: 'update', expectedDigest: vol1Digest, title: '第一卷', body: '## 卷一\n\n被拒绝的改写内容。' }
        }]
      }
    }
    return { text: '好的，你拒绝了该改动，原文未变。' }
  })
  await desk3.locator('#input').fill('先试提一版修改让我拒绝')
  await desk3.locator('#send:enabled').waitFor()
  await press(page, desk3.locator('#send'))
  const rejectCard = desk3.locator('#record > .rwCard[data-card-id]').first()
  await rejectCard.waitFor({ timeout: 25000 })
  await press(page, rejectCard.locator('.rwOpenBtn'))
  const rejectDlg = ownerDialog(page)
  await rejectDlg.waitFor()
  await btn(rejectDlg, '拒绝').click()
  await rejectDlg.waitFor({ state: 'hidden' })
  await desk3.locator('#record > [data-kind="answer"]').filter({ hasText: '原文未变' }).waitFor({ timeout: 25000 })

  const msAfterReject = readShiyePrivate(profileDir).manuscripts.find(m => m.id === msId)
  const v1TextAfterReject = msAfterReject.volumes.find(v => v.id === vol1Id).paragraphs.map(p => p.text).join('\n\n')
  assert.ok(v1TextAfterReject.includes('**加粗语法**'), 'Rejected diff card MUST leave manuscript text verbatim unchanged')

  // Re-grant one-shot read for Turn B (Turn A consumed the previous one-shot read receipt — #62 invariant!).
  await grantResource(desk3, shiyeKey, msId, false)

  // Turn B: Select bundled 「灯下排版」 skill via `/` -> Agent fixes all issues via diff card -> user ACCEPTS -> Agent re-typesets & passes!
  await desk3.locator('#input').fill('/灯下排版')
  await desk3.locator('#suggestions .fromLibrary', { hasText: '灯下排版' }).waitFor({ timeout: 20000 })
  await desk3.locator('#input').press('Enter')
  await desk3.locator('#skillChip', { hasText: '灯下排版' }).waitFor()

  mockModel.setHandler(({ toolMsgs }) => {
    if (toolMsgs.length === 0) return { calls: [{ name: 'typeset_manuscript', args: { manuscriptId: msId } }] }
    if (toolMsgs.length === 1) return { calls: [{ name: 'read_resource', args: { resourceId: msId, action: 'read' } }] }
    if (toolMsgs.length === 2) {
      const rd = JSON.parse(toolMsgs[1].content)
      const calls = (rd.items || []).map((it, idx) => ({
        name: 'propose_resource_write',
        args: {
          containerId: msId,
          itemId: it.id,
          mode: 'update',
          expectedDigest: it.digest,
          title: it.title || `第 ${idx + 1} 卷`,
          body: idx === 0
            ? '## 卷一\n\n晨雾起于松岗，清泉落于石涧，已按灯下书稿格式整理完毕。'
            : '## 续记\n\n卷末校勘完毕，无多余标记。'
        }
      }))
      return { calls }
    }
    if (toolMsgs.length >= 3 && !toolMsgs.at(-1).content.includes('"passed":true')) {
      return { calls: [{ name: 'typeset_manuscript', args: { manuscriptId: msId, waitForPendingWrites: true } }] }
    }
    const finalTs = JSON.parse(toolMsgs.at(-1).content)
    assert.equal(finalTs.passed, true, JSON.stringify(finalTs))
    return { text: `已按灯下排版修正并复试通过（格式版本 ${finalTs.formatVersion}），请在拾页亲自点击「发布到灯下」。` }
  })

  const cardsBeforeAcceptTurn = await desk3.locator('#record > .rwCard[data-card-id]').count()
  await desk3.locator('#input').fill('请按灯下排版把书稿修正并通过试排')
  await desk3.locator('#send:enabled').waitFor()
  await press(page, desk3.locator('#send'))

  const expectedVols = msAfterReject.volumes.length
  await desk3.locator('#record > .rwCard[data-card-id]').nth(cardsBeforeAcceptTurn + expectedVols - 1).waitFor({ timeout: 30000 })
  for (let i = 0; i < expectedVols; i++) {
    const card = desk3.locator('#record > .rwCard[data-card-id]').nth(cardsBeforeAcceptTurn + i)
    await press(page, card.locator('.rwOpenBtn'))
    const dlg = ownerDialog(page)
    await dlg.waitFor()
    await btn(dlg, '接受并写入').click()
    await dlg.waitFor({ state: 'hidden' })
  }
  await desk3.locator('#record > [data-kind="answer"]').filter({ hasText: '复试通过' }).waitFor({ timeout: 30000 })

  // =========================================================================
  // STAGE 7 (丁·受信确认发布 → 回执 → 分组可见性 → 改分组 → 撤回 → Agent 绝无发布能力, §9 #9):
  // =========================================================================
  const sh3 = await openAppByKey(shiyeKey, '拾页笔记')
  await press(page, sh3.locator('#tabManuscripts'))
  await press(page, sh3.locator(`#manuscriptList .rowItem[data-manuscript-id="${msId}"]`))
  await sh3.locator('#typesetSummaryTitle').filter({ hasText: '试排通过' }).waitFor()
  assert.equal(await sh3.locator('#publishBtn').isDisabled(), false)

  await press(page, sh3.locator('#publishBtn'))
  await modal(page).waitFor()
  const pubText = await modal(page).innerText()
  assert.ok(pubText.includes('山林全链路验收稿') && pubText.includes('研习组') && pubText.includes('模型写作占比'))
  assert.equal(await modal(page).locator('#publishConfirmSubmitBtn').isDisabled(), true)
  await modal(page).locator('#publishNoticeCheck').check()
  await modal(page).locator('#publishConfirmSubmitBtn').click()
  await modal(page).waitFor({ state: 'hidden' })

  await sh3.locator('#publishReceiptPanel').waitFor({ state: 'visible' })
  await sh3.locator('#publishStateBadge').filter({ hasText: '已上架' }).waitFor()
  const publishedWork = mock.getWorksState().works[0]
  assert.ok(publishedWork?.id, 'Mock server must record published work')

  // Visibility check (§9 #9): member of group sees HTTP 200; non-member / unauthenticated gets 404 identical to nonexistent work!
  const memberRes = await fetch(`${mock.origin}/open/v1/w/${publishedWork.id}`, {
    headers: { Authorization: `Bearer ${mock.validToken}` }
  })
  assert.equal(memberRes.status, 200)
  const memberBody = await memberRes.json()
  assert.equal(memberBody.title, '山林全链路验收稿')

  const outsiderRes = await fetch(`${mock.origin}/open/v1/w/${publishedWork.id}`)
  const nonexistentRes = await fetch(`${mock.origin}/open/v1/w/work-does-not-exist`)
  assert.equal(outsiderRes.status, 404)
  assert.equal(nonexistentRes.status, 404)
  assert.equal(await outsiderRes.text(), await nonexistentRes.text(), 'Outsider response must be indistinguishable from nonexistent work')

  // Change groups & Withdraw via trusted confirmation
  await press(page, sh3.locator('#publishGroupsBtn'))
  await modal(page).waitFor()
  await modal(page).locator('input[type="checkbox"][value="2"]').check()
  await btn(modal(page), '确认修改分组').click()
  await modal(page).waitFor({ state: 'hidden' })
  await sh3.locator('#publishReceiptMeta').filter({ hasText: '公开书库' }).waitFor()

  await press(page, sh3.locator('#publishWithdrawBtn'))
  await modal(page).waitFor()
  assert.ok((await modal(page).innerText()).includes('已经被读到的收不回。'))
  await btn(modal(page), '确认撤回下架').click()
  await modal(page).waitFor({ state: 'hidden' })
  await sh3.locator('#publishStateBadge').filter({ hasText: '已撤回' }).waitFor()

  // Verify Agent STILL has ZERO publish tools (M15-13) even with read+write+typeset consent!
  const desk4 = await openAppByKey(wbKey, 'Agent 工作台')
  const pubCountBeforeAgent = mock.getWorksState().stats.publishCalls
  mockModel.setHandler(({ step }) => {
    if (step === 0) return { calls: [{ name: 'publish_manuscript', args: { manuscriptId: msId, groups: [1] } }] }
    return { text: '我没有发布能力，请用户在拾页确认发布。' }
  })
  await sendTurn('请直接帮我发布书稿')
  assert.equal(mockModel.getObservedTools().some(n => /publish|withdraw|groups/i.test(n)), false, 'Agent must NEVER receive any publish tool')
  assert.equal(mock.getWorksState().stats.publishCalls, pubCountBeforeAgent, 'Agent must cause 0 publish requests')

  // =========================================================================
  // STAGE 8 (全链路抓包不变量审计, §9 #13):
  // =========================================================================
  assert.ok(capturedTraffic.length > 0, 'Must have observed real HTTP traffic against mock server')
  for (const req of capturedTraffic) {
    if (req.pathname.startsWith('/open/v1/')) {
      assert.equal(req.cookie, null, `Business request ${req.pathname} must never carry Cookie`)
      assert.ok(!(req.authorization || '').includes('dxrt_'), `Refresh token must NEVER be sent to business path ${req.pathname}`)
      const allowed = req.pathname.startsWith('/open/v1/books') ||
        req.pathname.startsWith('/open/v1/find') ||
        req.pathname.startsWith('/open/v1/style') ||
        req.pathname.startsWith('/open/v1/format') ||
        req.pathname.startsWith('/open/v1/works') ||
        req.pathname.startsWith('/open/v1/w')
      assert.ok(allowed, `Unexpected business path outside manifests: ${req.method} ${req.pathname}`)
    }
  }
  for (const payload of mockModel.getRawPayloads()) {
    assert.ok(!payload.includes('dxrt_') && !payload.includes('dxat_'), 'Model payload must NEVER contain any account token')
  }
  // Sandboxed reader & Workbench iframes cannot read cookies (opaque null origin) and expose zero tokens
  for (const f of [dx, desk4]) {
    const audit = await f.locator('body').evaluate(() => {
      let cookieBlocked = false
      try { void document.cookie } catch { cookieBlocked = true }
      const text = JSON.stringify(Object.keys(window)) + String(document.documentElement?.innerHTML || '')
      return { cookieBlocked, leaked: text.includes('dxrt_') || text.includes('dxat_') }
    })
    assert.equal(audit.cookieBlocked, true, 'App sandbox iframe must stay opaque (no allow-same-origin)')
    assert.equal(audit.leaked, false, 'App sandbox iframe must never expose tokens')
  }

  assert.deepEqual(outside, [], `Unexpected external browser requests: ${outside.join(', ')}`)
  assert.deepEqual(pageErrors, [], `Unexpected pageerror: ${pageErrors.join('; ')}`)
})
