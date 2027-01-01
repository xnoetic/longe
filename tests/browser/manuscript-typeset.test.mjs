import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { startMockDengxiaServer } from '../applications/dengxia-mock/server.mjs'
import { launchShiyeHost, report, variant } from './shiye-host.mjs'

// M15-11 (#339 Part 2), Host R-94, Shiye S-26 / R-21 / R-22, Workbench S-98 / R-65, Skills S-6 / R-8.
// Real Chromium E2E covering ALL #339 Part 2 acceptance items (against local dengxia-mock):
// 1) Opening & editing manuscripts makes ZERO network requests and ZERO automatic model turns.
// 2) Unauthenticated user can write/edit/save freely, sees clear explanation why typeset requires login.
// 3) Real OAuth2+PKCE login + per-manuscript trusted consent modal -> 3-volume 3-issue manuscript lists all 3 issues.
// 4) Preview text matches reading fragment verbatim (against dengxia-mock); malicious fragment executes 0 scripts / 0 bridge calls.
// 5) Editing 1 character immediately marks old typeset result「不是这一稿的」.
// 6) Bundled「灯下排版」skill selectable via `/` in Workbench -> Agent fixes 3 issues via 3 diff cards ->
//    user accepts diff cards -> Agent automatically re-typesets and passes with 0 issues & records formatVersion in evidence.
// 7) Revoking consent blocks Agent (0 requests) with in-place trusted button; revoking write grant blocks Agent (0 requests);
//    typesetting still works when Shiye window is closed.

const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const ownerDialog = page => page.locator('dialog.ownerSheet[open]')
const models = page => page.locator('dialog.modelPicker[open]')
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

async function createScriptedModel(t) {
  let handler = () => ({ text: '已完成。' })
  let requestCount = 0
  const seenInstructions = []
  const server = createServer((req, res) => {
    if (req.url === '/v1/models') {
      res.writeHead(200, { 'content-type': 'application/json' })
      res.end('{"data":[]}')
      return
    }
    requestCount++
    let body = ''
    req.setEncoding('utf8')
    req.on('data', d => { body += d })
    req.on('end', () => {
      const payload = JSON.parse(body || '{}')
      const messages = payload.messages || []
      const contentText = c => typeof c === 'string' ? c : Array.isArray(c) ? c.map(p => p?.text || '').join('\n') : ''
      const sys = messages.filter(m => m.role === 'system' || m.role === 'developer')
        .map(m => contentText(m.content)).join('\n')
      seenInstructions.push(sys)
      const asked = messages.findLastIndex(m => m.role === 'user')
      const toolMsgs = messages.slice(asked + 1).filter(m => m.role === 'tool')
      const outcome = handler({ payload, messages, toolMsgs, step: toolMsgs.length })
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
                  id: `ts_${Date.now()}_${messages.length}_${idx}`,
                  type: 'function',
                  function: { name: call.name, arguments: JSON.stringify(call.args) }
                }]
              }
            }]
          })
        })
        part({ choices: [{ index: 0, delta: {}, finish_reason: 'tool_calls' }], usage: { prompt_tokens: 32, completion_tokens: 20 } })
        res.end('data: [DONE]\n\n')
        return
      }
      part({ choices: [{ index: 0, delta: { content: outcome.text || '已完成。' } }] })
      part({ choices: [{ index: 0, delta: {}, finish_reason: 'stop' }], usage: { prompt_tokens: 32, completion_tokens: 12 } })
      res.end('data: [DONE]\n\n')
    })
  })
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  t.after(() => new Promise(resolve => { server.closeAllConnections(); server.close(resolve) }))
  return {
    baseURL: `http://127.0.0.1:${server.address().port}/v1`,
    setHandler: fn => { handler = fn },
    getRequestCount: () => requestCount,
    seenInstructions
  }
}

test('M15-11 (#339 Part 2) / Manuscript typeset, sanitized preview, bundled 灯下排版 skill, auto re-typeset & consent guards E2E' + variant, { timeout: 240000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })

  const mock = await startMockDengxiaServer({ enableMockOidc: true, oidcIssuer: 'https://id.xnoetic.com' })
  t.after(() => mock.close())
  const mockModel = await createScriptedModel(t)

  const dir = mkdtempSync(join(tmpdir(), 'longe-typeset-e2e-'))
  const browserLog = join(dir, 'browser-urls.log')
  const env = {
    ...process.env,
    TMPDIR: dir,
    LONGE_DEV_HOME: join(dir, 'profile'),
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
  const outside = [], errors = []

  t.after(async () => {
    try { await browser?.close() }
    finally {
      try { await host?.stop() }
      finally { rmSync(dir, { recursive: true, force: true }) }
    }
  })

  host = await launchShiyeHost(env, run)
  const { origin } = host
  let seenBrowserUrls = existsSync(browserLog) ? readFileSync(browserLog, 'utf8').trim().split('\n').filter(Boolean).length : 0

  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 860 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  ctx.setDefaultTimeout(20000)
  ctx.on('page', p => p.on('pageerror', e => errors.push(e.message)))
  await ctx.route('**/*', route => {
    if (new URL(route.request().url()).origin === origin) return route.continue()
    outside.push(route.request().url())
    return route.abort()
  })

  // Application calls travel over a WebSocket. A step may hold some of them back for a while.
  let socketGate = null
  await ctx.routeWebSocket(/.*/, ws => {
    const server = ws.connectToServer()
    ws.onMessage(message => socketGate ? socketGate(message, () => server.send(message)) : server.send(message))
  })

  const page = await ctx.newPage()
  await page.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await page.locator('#pack:not([hidden])').waitFor({state:'attached'})

  // Allowlist local mock loopback origin in Settings.
  await trusted(page, '/api/network/loopback', { origin: mock.origin, allowed: true })

  async function installBundle(bundle) {
    const preview = await trusted(page, '/api/preview', bundle)
    const change = {
      action: 'install',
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

  const cat = await trusted(page, '/api/catalogue')
  const wbEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.workbench')
  const shiyeEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.shiye')
  const skillsEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.skills')
  assert.ok(wbEntry && shiyeEntry && skillsEntry)
  const state0 = await trusted(page, '/api/state')
  for (const entry of [wbEntry, shiyeEntry, skillsEntry]) {
    if (!state0.applications.some(a => a.key === entry.key)) await installBundle(entry.bundle)
  }
  const wbKey = wbEntry.key, shiyeKey = shiyeEntry.key

  // 1. Open Shiye & create 3-volume manuscript with 3 format issues (while unauthenticated!).
  await page.reload()
  await page.locator('#list').waitFor()
  await page.locator(`#list article[data-key="${shiyeKey}"]`).getByRole('button', { name: '打开', exact: true }).click()
  const shFrame = appFrame(page)
  await shFrame.locator('#tabManuscripts').waitFor()
  await press(page, shFrame.locator('#tabManuscripts'))
  await press(page, shFrame.locator('#newManuscriptBtn'))
  await shFrame.locator('#newManuscriptTitle').fill('山谷试排三卷稿')
  await press(page, shFrame.locator('#confirmNewManuscript'))
  await shFrame.locator('#msIdTag').waitFor({ state: 'visible' })
  const msId = (await shFrame.locator('#msIdTag').innerText()).trim()
  assert.ok(msId.startsWith('ms_'))

  // Verify unauthenticated status is clearly explained AND writing/editing/saving still works!
  await shFrame.locator('#typesetStatusText').filter({ hasText: '未登录灯下账户，可继续写作，暂不能试排' }).waitFor()

  // Populate Volume 1 with issue 1 (**bold**)
  const vol1Id = (await shFrame.locator('#volumeIdTag').innerText()).trim()
  await press(page, shFrame.locator('#addParagraphBtn'))
  await shFrame.locator('#volumeTitleInput').fill('第一卷·凡例')
  await shFrame.locator('.paraInput').first().fill('## 凡例\n\n须遵循**灯下书稿格式**。')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()

  // Volume 2 with issue 2 (#### heading)
  await press(page, shFrame.locator('#newVolumeBtn'))
  await shFrame.locator('#status').getByText('已新建分卷').waitFor()
  const vol2Id = (await shFrame.locator('#volumeIdTag').innerText()).trim()
  await press(page, shFrame.locator('#addParagraphBtn'))
  await shFrame.locator('#volumeTitleInput').fill('第二卷·层级')
  await shFrame.locator('.paraInput').first().fill('#### 四级标题不应出现\n\n正文只用二三级标题。')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()

  // Volume 3 with issue 3 (unmatched paren) + verbatim reading paragraph for parity check
  await press(page, shFrame.locator('#newVolumeBtn'))
  await shFrame.locator('#status').getByText('已新建分卷').waitFor()
  const vol3Id = (await shFrame.locator('#volumeIdTag').innerText()).trim()
  await press(page, shFrame.locator('#addParagraphBtn'))
  await shFrame.locator('#volumeTitleInput').fill('第三卷·校记')
  await shFrame.locator('.paraInput').first().fill('春山多胜事，赏玩夜忘归。（夹注未闭合。')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()

  // Zero outbound requests & zero model calls from opening & editing manuscript!
  const mockState0 = await (await fetch(`${mock.origin}/__mock/state`)).json()
  assert.equal(mockState0.requestCount, 0)
  assert.equal(mockModel.getRequestCount(), 0)
  assert.deepEqual(outside, [])

  // 2. Click 「试排」 -> complete real OAuth2+PKCE login -> confirm per-manuscript consent -> verify 3 issues & preview!
  await press(page, shFrame.locator('#typesetBtn'))
  await modal(page).getByRole('heading', { name: '连接灯下账户' }).waitFor()
  // Escape is a cancellation: the page stops waiting and can ask again.
  await page.keyboard.press('Escape')
  await shFrame.locator('#status').getByText('已取消试排').waitFor()
  await press(page, shFrame.locator('#typesetBtn'))
  await modal(page).getByRole('heading', { name: '连接灯下账户' }).waitFor()
  await modal(page).getByRole('button', { name: '登录并连接灯下账户', exact: true }).click()
  const launched = await waitForNewBrowserUrl(browserLog, seenBrowserUrls)
  seenBrowserUrls = launched.count
  const authResp = await fetch(launched.url, { redirect: 'follow' })
  assert.equal(authResp.status, 200)

  // Trusted consent modal opens automatically next!
  await modal(page).getByRole('heading', { name: '把这份书稿发到灯下试排' }).waitFor()
  await page.keyboard.press('Escape')
  await shFrame.locator('#status').getByText('已取消试排').waitFor()
  assert.equal((await (await fetch(`${mock.origin}/__mock/state`)).json()).checkRequestCount, 0)
  await press(page, shFrame.locator('#typesetBtn'))
  await modal(page).getByRole('heading', { name: '把这份书稿发到灯下试排' }).waitFor()
  await modal(page).getByRole('button', { name: '同意试排', exact: true }).click()
  await modal(page).waitFor({ state: 'hidden' })

  // Verify 3 issues listed & formatVersion shown & preview rendered!
  await shFrame.locator('#typesetSummaryTitle').filter({ hasText: '试排发现 3 处格式问题' }).waitFor()
  assert.equal(await shFrame.locator('#typesetIssuesList .typesetIssueRow').count(), 3)
  await shFrame.locator('#typesetFormatBadge').filter({ hasText: '格式版本' }).waitFor()
  await shFrame.locator('#typesetStaleBadge').waitFor({ state: 'hidden' })

  // Verbatim preview parity check (against dengxia-mock): fetch a real reading fragment volume from
  // dengxia-mock's book endpoint and verify /open/v1/works/check preview matches a prose paragraph character-for-character!
  const readBook = await fetch(`${mock.origin}/open/v1/books/shanlin-jia/v1`, {
    headers: { Authorization: `Bearer ${mock.validToken}` }
  }).then(r => r.json())
  const readVol = mock.getVolume('shanlin-jia', 'v1')
  assert.ok(readBook.html && readVol?.plainText, 'Expected reading fragment volume from dengxia-mock')
  const readPlainLine = readVol.plainText.split('\n').map(s => s.trim()).find(s => s.length >= 12 && !s.startsWith('#') && !s.startsWith('原注：') && !s.includes('（'))
  assert.ok(readPlainLine, 'Expected reading fragment paragraph from dengxia-mock')
  assert.ok(readBook.html.replace(/<[^>]+>/g, '').includes(readPlainLine), 'Expected reading HTML to contain paragraph')
  const checkRes = await fetch(`${mock.origin}/open/v1/works/check`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${mock.validToken}` },
    body: JSON.stringify({ volume: '第一卷', title: '对拍', markdown: `# 对拍 第一卷\n\n${readPlainLine}`, script: 'hans', page: 1 })
  }).then(r => r.json())
  assert.equal(checkRes.ok, true)
  const previewParagraphText = checkRes.preview.html.replace(/<[^>]+>/g, '').trim()
  assert.ok(previewParagraphText.includes(readPlainLine), 'Preview paragraph must match reading fragment verbatim (against mock)')
  await press(page, shFrame.locator('#typesetPreviewTabs button').nth(2))
  await shFrame.locator('#typesetPreviewBody').filter({ hasText: '春山多胜事，赏玩夜忘归' }).waitFor()
  const previewText = await shFrame.locator('#typesetPreviewBody').innerText()
  assert.ok(previewText.includes('春山多胜事，赏玩夜忘归'), 'Expected preview to include volume prose')
  // The sanitizer must really be there: rebuilt elements on screen, never the HTML source as text.
  assert.ok(await shFrame.locator('#typesetPreviewBody p').filter({ hasText: '春山多胜事，赏玩夜忘归' }).count() > 0,
    'Expected preview prose inside a rebuilt paragraph element')
  assert.doesNotMatch(previewText, /<\/?[a-z][^>]*>/i, 'Preview must not show raw HTML tags')
  await shFrame.locator('#typesetPreviewBody').screenshot({ path: join(report, 'typeset-preview.png') })

  // 3. Malicious fragment sanitization check: switch dengxia-mock to malicious mode -> typeset -> 0 script exec / 0 dangerous nodes!
  await fetch(`${mock.origin}/__mock/mode`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ mode: 'malicious' })
  })
  await press(page, shFrame.locator('#typesetBtn'))
  await shFrame.locator('#typesetSummaryTitle').filter({ hasText: '试排发现 3 处格式问题' }).waitFor()
  const sanitizeAudit = await shFrame.locator('#typesetPreviewBody').evaluate(el => ({
    ids: el.querySelectorAll('[id]').length,
    rebuilt: el.children.length > 0 && !/<\/?[a-z][^>]*>/i.test(el.textContent),
    scripts: el.querySelectorAll('script, iframe, object, embed, svg, img, style, form').length,
    inlineHandlers: [...el.querySelectorAll('*')].filter(n => [...n.attributes].some(a => a.name.toLowerCase().startsWith('on') || a.name === 'style')).length,
    pwned: Boolean(window.__longePwned || window.__xssRan || window.__dengxiaXss)
  }))
  assert.deepEqual(sanitizeAudit, { ids: 0, rebuilt: true, scripts: 0, inlineHandlers: 0, pwned: false })
  await fetch(`${mock.origin}/__mock/mode`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ mode: 'normal' })
  })

  // 4. Edit 1 character -> old typeset result IMMEDIATELY displays 「不是这一稿的」!
  await shFrame.locator('.paraInput').first().fill('春山多胜事，赏玩夜忘归！（夹注未闭合。')
  await shFrame.locator('#typesetStaleBadge').filter({ hasText: '不是这一稿的' }).waitFor({ state: 'visible' })
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()
  await shFrame.locator('#typesetStaleBadge').filter({ hasText: '不是这一稿的' }).waitFor({ state: 'visible' })

  // Words typed while a save looks up the old check result stay on screen and stay unsaved.
  const lookedUp = Promise.withResolvers(), held = []
  socketGate = (message, send) => {
    if (!String(message).includes('"typesetResult"')) return send()
    held.push(send)
    lookedUp.resolve()
  }
  const kept = '春山多胜事，赏玩夜忘归！（夹注未闭合。'
  await shFrame.locator('.paraInput').first().fill(kept + '临时')
  await press(page, shFrame.locator('#saveBtn'))
  await Promise.race([lookedUp.promise, new Promise((_, no) =>
    setTimeout(no, 20000, new Error('Saving never looked up the old check result')).unref())])
  await shFrame.locator('.paraInput').first().fill(kept)
  socketGate = null
  for (const send of held) send()
  await shFrame.locator('#status').getByText('有修改未保存').waitFor()
  await shFrame.locator('#saveBtn:enabled').waitFor()
  assert.equal(await shFrame.locator('.paraInput').first().inputValue(), kept)
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()

  await page.screenshot({ path: join(report, 'manuscript-typeset-shiye.png') })

  // 5. Open Workbench -> verify bundled 「灯下排版」 skill in `/`, grant read+write on msId,
  //    run Agent turn -> 3 diff cards -> user accepts -> Agent auto re-typesets & passes with 0 issues!
  await page.locator('#navApps button', { hasText: 'Agent 工作台' }).or(page.locator('#backToHome')).first().click().catch(() => {})
  if (!await page.locator(`#surface .appPane[data-key="${wbKey}"]`).isVisible().catch(() => false)) {
    await page.locator('#openApps').click().catch(() => {})
    await page.locator(`#list article[data-key="${wbKey}"]`).getByRole('button', { name: '打开', exact: true }).click()
  }
  const desk = appFrame(page)
  await desk.locator('#input').waitFor()

  // Connect scripted loopback model.
  await press(page, desk.locator('#model'))
  await btn(models(page), '添加模型提供方').or(btn(models(page), '管理模型提供方')).click()
  const view = centre(page)
  await btn(view, '添加提供方').first().click()
  await btn(uiSheet(page), '没找到？添加自定义').click()
  await uiSheet(page).getByLabel('显示名称').fill('试排测试模型')
  await uiSheet(page).getByLabel('服务地址').fill(mockModel.baseURL)
  await btn(uiSheet(page), '添加').click()
  await view.getByRole('heading', { name: '试排测试模型' }).waitFor()
  await btn(view, '编辑连接').click()
  await btn(uiSheet(page), '高级设置（JSON）').click()
  await uiSheet(page).getByLabel('高级设置').fill(JSON.stringify({
    kind: 'openai-compatible', api: 'openai-completions', baseURL: mockModel.baseURL,
    displayName: '试排测试模型', models: [{ id: 'ts-echo', name: '试排模型', contextWindow: 131072, maxTokens: 8192 }]
  }))
  await btn(uiSheet(page), '保存').click()
  await view.getByRole('switch', { name: '在选择器里显示 试排模型' }).waitFor()
  if (await page.locator('#settingsBack').isVisible()) await page.locator('#settingsBack').click()
  else await btn(view, '关闭模型提供方').click()
  await view.waitFor({ state: 'hidden' })
  await press(page, desk.locator('#model'))
  await models(page).locator('.mpRow').filter({ hasText: '试排模型' }).waitFor()
  await page.waitForTimeout(250)
  await models(page).locator('.mpRow').filter({ hasText: '试排模型' }).click()
  await models(page).waitFor({ state: 'hidden' })

  // Authorize READ & WRITE on manuscript `msId`.
  await press(page, desk.locator('#add'))
  await press(page, desk.getByText('授权外部资料…', { exact: true }))
  const rgSheet = ownerDialog(page)
  await rgSheet.locator(`input[value="${msId}"]`).waitFor()
  await rgSheet.locator(`input[value="${msId}"]`).check()
  await btn(rgSheet, '授权只读一次').click()
  await rgSheet.waitFor({ state: 'hidden' })

  await press(page, desk.locator('#add'))
  await press(page, desk.getByText('授权外部资料写入…', { exact: true }))
  const wgSheet = ownerDialog(page)
  await wgSheet.locator(`input[value="${msId}"]`).waitFor()
  await wgSheet.locator(`input[value="${msId}"]`).check()
  await btn(wgSheet, '授权单本写入提议').click()
  await wgSheet.waitFor({ state: 'hidden' })

  // Select bundled 「灯下排版」 skill via `/`!
  await desk.locator('#input').fill('/灯下排版')
  const skillOpt = desk.locator('#suggestions .fromLibrary').filter({ hasText: '灯下排版' })
  await skillOpt.waitFor({ timeout: 20000 })
  await desk.locator('#input').press('Enter')
  await desk.locator('#skillChip').filter({ hasText: '灯下排版' }).waitFor()

  // Script multi-step Agent flow: typeset -> read_resource -> 3 diff cards -> typeset(waitForPendingWrites=true) -> answer!
  const volDigests = {}
  let formatVerSeen = ''
  mockModel.setHandler(({ toolMsgs }) => {
    if (toolMsgs.length === 0) {
      return { calls: [{ name: 'typeset_manuscript', args: { manuscriptId: msId } }] }
    }
    if (toolMsgs.length === 1) {
      const ts1 = JSON.parse(toolMsgs[0].content)
      assert.equal(ts1.issueCount, 3)
      assert.ok(ts1.formatVersion)
      formatVerSeen = ts1.formatVersion
      return { calls: [{ name: 'read_resource', args: { resourceId: msId, action: 'read' } }] }
    }
    if (toolMsgs.length === 2) {
      const rd = JSON.parse(toolMsgs[1].content)
      for (const it of rd.items || []) volDigests[it.id] = it.digest
      return {
        calls: [
          { name: 'propose_resource_write', args: { containerId: msId, itemId: vol1Id, mode: 'update', expectedDigest: volDigests[vol1Id], title: '第一卷·凡例', body: '## 凡例\n\n须遵循灯下书稿格式。' } },
          { name: 'propose_resource_write', args: { containerId: msId, itemId: vol2Id, mode: 'update', expectedDigest: volDigests[vol2Id], title: '第二卷·层级', body: '### 三级标题示例\n\n正文只用二三级标题。' } },
          { name: 'propose_resource_write', args: { containerId: msId, itemId: vol3Id, mode: 'update', expectedDigest: volDigests[vol3Id], title: '第三卷·校记', body: '春山多胜事，赏玩夜忘归。（夹注已闭合。）' } }
        ]
      }
    }
    if (toolMsgs.length === 5) {
      return { calls: [{ name: 'typeset_manuscript', args: { manuscriptId: msId, waitForPendingWrites: true } }] }
    }
    const tsFinal = JSON.parse(toolMsgs.at(-1).content)
    assert.equal(tsFinal.passed, true)
    assert.equal(tsFinal.issueCount, 0)
    return { text: `三处格式问题已全部修正并自动复试通过，依据灯下格式版本 ${tsFinal.formatVersion}。` }
  })

  await desk.locator('#input').fill('帮我按灯下排版检查并修正三处问题')
  await desk.locator('#send:enabled').waitFor()
  await press(page, desk.locator('#send'))

  // Wait for all 3 diff cards to appear while the turn is running & awaiting user acceptance!
  await desk.locator('#record > .rwCard[data-card-id]').nth(2).waitFor({ timeout: 30000 })
  for (let i = 0; i < 3; i++) {
    const card = desk.locator('#record > .rwCard[data-card-id]').nth(i)
    await press(page, card.locator('.rwOpenBtn'))
    const dlg = ownerDialog(page)
    await dlg.waitFor()
    await btn(dlg, '接受并写入').click()
    await dlg.waitFor({ state: 'hidden' })
  }

  // WITHOUT any extra user prompt, Agent automatically wakes up, re-typesets & finishes with 0 issues!
  await desk.locator('#record > [data-kind="answer"]').filter({ hasText: '自动复试通过' }).waitFor({ timeout: 30000 })
  assert.ok(formatVerSeen.length > 0)
  await desk.locator('#record .typesetCard').filter({ hasText: `格式版本 ${formatVerSeen}` }).first().waitFor()
  assert.ok(mockModel.seenInstructions.some(s => s.includes('灯下排版')), 'Expected bundled 灯下排版 skill text in system prompt')

  await page.screenshot({ path: join(report, 'manuscript-typeset-workbench.png') })

  // 6. Revoke consent -> Agent turn is blocked with 0 check requests & renders in-place trusted button;
  //    clicking in-place button re-grants consent via trusted Host modal; revoking write grant hides typeset tool!
  await trusted(page, '/api/shiye/typeset/revoke', { manuscriptId: msId })
  const checksBeforeRevoke = (await (await fetch(`${mock.origin}/__mock/state`)).json()).checkRequestCount
  mockModel.setHandler(({ toolMsgs }) => {
    if (toolMsgs.length === 0) return { calls: [{ name: 'typeset_manuscript', args: { manuscriptId: msId } }] }
    return { text: '缺少试排同意，请点击原处按钮同意。' }
  })
  await desk.locator('#input').fill('再试排一次')
  await desk.locator('#send:enabled').waitFor()
  await press(page, desk.locator('#send'))
  await desk.locator('#record > [data-kind="answer"]').nth(1).waitFor({ timeout: 25000 })
  const checksAfterRevoke = (await (await fetch(`${mock.origin}/__mock/state`)).json()).checkRequestCount
  assert.equal(checksAfterRevoke, checksBeforeRevoke, 'Revoked consent must send 0 check requests')
  const setupBtn = desk.locator('#record .typesetSetupBtn').filter({ hasText: '同意把这份书稿发到灯下试排…' })
  await setupBtn.waitFor()

  // Click in-place trusted button to re-grant consent directly from the conversation!
  await press(page, setupBtn)
  await modal(page).getByRole('heading', { name: '把这份书稿发到灯下试排' }).waitFor()
  await modal(page).getByRole('button', { name: '同意试排', exact: true }).click()
  await modal(page).waitFor({ state: 'hidden' })
  await desk.locator('#record .typesetCard').filter({ hasText: '已补齐，可继续让 Agent 试排。' }).waitFor()

  // Revoke write grant -> Agent no longer even receives typeset_manuscript tool & sends 0 check requests!
  await press(page, desk.locator('#clearResourceWrite'))
  const revokeWriteDlg = ownerDialog(page)
  await revokeWriteDlg.waitFor()
  await btn(revokeWriteDlg, '撤回写入授权').click()
  await revokeWriteDlg.waitFor({ state: 'hidden' })
  let sawTypesetToolWithoutWriteGrant = null
  mockModel.setHandler(({ payload }) => {
    sawTypesetToolWithoutWriteGrant = (payload.tools || []).some(t => t.function?.name === 'typeset_manuscript')
    return { text: '当前没有该书稿的写入授权，不能发起试排。' }
  })
  await desk.locator('#input').fill('撤回写入授权后再试排')
  await desk.locator('#send:enabled').waitFor()
  await press(page, desk.locator('#send'))
  await desk.locator('#record > [data-kind="answer"]').nth(2).waitFor({ timeout: 25000 })
  assert.equal(sawTypesetToolWithoutWriteGrant, false, 'Without write grant, typeset_manuscript must NOT be exposed to Agent')
  const checksAfterNoWrite = (await (await fetch(`${mock.origin}/__mock/state`)).json()).checkRequestCount
  assert.equal(checksAfterNoWrite, checksBeforeRevoke, 'Revoked write grant must send 0 check requests')

  // 7. Closed Shiye window: while Shiye pane is hidden/closed, Host typeset succeeds via background worker!
  assert.equal(await page.locator(`#surface .appPane[data-key="${shiyeKey}"]`).isVisible().catch(() => false), false)
  const closedRes = await trusted(page, '/api/shiye/typeset', { manuscriptId: msId })
  assert.equal(closedRes.ok, true)
  assert.equal(closedRes.issues.length, 0)

  assert.deepEqual(outside, [])
  assert.deepEqual(errors, [])
})
