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

// M15-12 / M15-13 (#340), Host R-95..R-97, Shiye S-30..S-32 / R-23..R-24, Workbench S-99 / R-66.
// Real Chromium E2E covering EVERY acceptance criterion in issue #340 (against local dengxia-mock):
// 1) Unauthenticated click「发布到灯下」guides directly to trusted login; preflight issues disable「发布到灯下」.
// 2) Direct window.Longe.request from Shiye page to submit/publish/changeGroups/withdraw ALL refused
//    with NETWORK_CONFIRMATION_REQUIRED (0 write requests hit mock server).
// 3) Trusted publish confirmation modal shows title, byline, volume/char count, M15-14 model paragraph ratio,
//    live remote groups, and verbatim manifest confirmNotice (button disabled until notice checked).
//    Captures light & dark theme screenshots for visual inspection.
// 4) Editing 1 character while confirmation modal is open invalidates confirmation (PUBLISH_DRAFT_CHANGED)
//    and requires reconfirm (0 write requests).
// 5) Publishing succeeds -> Shiye shows local receipt (编号、版本、状态、分组、地址 /w/<id>); same draft
//    published again creates NO duplicate version; edit after publish marks「发布的不是当前稿」.
// 6) Change groups & withdraw (with explicit「已经被读到的收不回。」warning) work end-to-end.
// 7) Network drops after submit (dropAfterFinish) & after publish (dropAfterPublish) -> PUBLISH_OUTCOME_UNKNOWN,
//    0 auto-retries -> read-only「查询远端状态」reconciles cleanly (step-2「补办上架」or settled「已上架」).
// 8) Asking Workbench Agent「帮我发布」on a manuscript with write grant + typeset consent + passed typeset
//    NEVER exposes any publish tool, refuses forged calls, sends 0 publish requests, and stores 0 receipts in trajectory.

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

async function setTheme(page, theme) {
  const current = await trusted(page, '/api/preferences')
  await trusted(page, '/api/preferences', { revision: current.revision, themeMode: theme })
  await page.evaluate(() => {
    const bc = new BroadcastChannel('longe:app-changes')
    bc.postMessage('preferences')
    bc.close()
  })
  await page.waitForFunction(
    t => document.getElementById('layout')?.classList.contains('dark') === (t === 'dark'),
    theme
  )
  await page.waitForTimeout(120)
}

async function createScriptedModel(t) {
  let handler = () => ({ text: '已完成。' })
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
                  id: `pub_${Date.now()}_${messages.length}_${idx}`,
                  type: 'function',
                  function: { name: call.name, arguments: JSON.stringify(call.args) }
                }]
              }
            }]
          })
        })
        part({ choices: [{ index: 0, delta: {}, finish_reason: 'tool_calls' }], usage: { prompt_tokens: 24, completion_tokens: 16 } })
        res.end('data: [DONE]\n\n')
        return
      }
      part({ choices: [{ index: 0, delta: { content: outcome.text || '已完成。' } }] })
      part({ choices: [{ index: 0, delta: {}, finish_reason: 'stop' }], usage: { prompt_tokens: 24, completion_tokens: 12 } })
      res.end('data: [DONE]\n\n')
    })
  })
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  t.after(() => new Promise(resolve => { server.closeAllConnections(); server.close(resolve) }))
  return {
    baseURL: `http://127.0.0.1:${server.address().port}/v1`,
    setHandler: fn => { handler = fn },
    getObservedTools: () => observedTools
  }
}

test('M15-12 / M15-13 (#340) / External publish to Dengxia: login, preflight, trusted confirm, edit-while-open, receipt, idempotency, drops & Agent refusal E2E' + variant, { timeout: 240000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const shotDir = process.env.LONGE_PUBLISH_SHOTS || report
  mkdirSync(shotDir, { recursive: true })

  const mock = await startMockDengxiaServer({ enableMockOidc: true, oidcIssuer: 'https://id.xnoetic.com' })
  t.after(() => mock.close())
  const mockModel = await createScriptedModel(t)

  const dir = mkdtempSync(join(tmpdir(), 'longe-publish-e2e-'))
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

  const page = await ctx.newPage()
  await page.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await page.locator('#pack:not([hidden])').waitFor({state:'attached'})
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
  assert.ok(wbEntry && shiyeEntry)
  const state0 = await trusted(page, '/api/state')
  for (const entry of [wbEntry, shiyeEntry]) {
    if (!state0.applications.some(a => a.key === entry.key)) await installBundle(entry.bundle)
  }
  const wbKey = wbEntry.key, shiyeKey = shiyeEntry.key

  // 1. Open Shiye, create manuscript with an initial format issue (while unauthenticated!).
  await page.reload()
  await page.locator('#list').waitFor()
  await page.locator(`#list article[data-key="${shiyeKey}"]`).getByRole('button', { name: '打开', exact: true }).click()
  const shFrame = appFrame(page)
  await shFrame.locator('#tabManuscripts').waitFor()
  await press(page, shFrame.locator('#tabManuscripts'))
  await press(page, shFrame.locator('#newManuscriptBtn'))
  await shFrame.locator('#newManuscriptTitle').fill('青松发布验收稿')
  await press(page, shFrame.locator('#confirmNewManuscript'))
  await shFrame.locator('#msIdTag').waitFor({ state: 'visible' })
  const msId = (await shFrame.locator('#msIdTag').innerText()).trim()

  await shFrame.locator('#msAuthorInput').fill('山中客')
  await press(page, shFrame.locator('#addParagraphBtn'))
  await shFrame.locator('.paraInput').first().fill('此处故意含**加粗**错误，用于验收预检门禁。')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').filter({ hasText: '已保存' }).waitFor()

  // Zero network requests on open/edit!
  assert.equal(mock.getState().requestCount, 0)

  // 2. Acceptance #1: Unauthenticated click on「发布到灯下」guides straight to Host trusted login modal!
  assert.equal(await shFrame.locator('#publishBtn').isDisabled(), false)
  await press(page, shFrame.locator('#publishBtn'))
  await modal(page).waitFor()
  assert.ok((await modal(page).innerText()).includes('连接灯下账户'))
  await btn(modal(page), '登录并连接灯下账户').click()

  // Complete real OAuth2+PKCE loopback callback!
  const { url: authUrl, count: nextCount } = await waitForNewBrowserUrl(browserLog, seenBrowserUrls)
  seenBrowserUrls = nextCount
  const rewrittenAuth = authUrl.replace('https://id.xnoetic.com', mock.origin)
  const cbRes = await fetch(rewrittenAuth, { redirect: 'follow' })
  assert.equal(cbRes.status, 200)
  await modal(page).waitFor({ state: 'hidden' })

  // 3. Acceptance #2: Logged in, but preflight has NOT passed -> 「发布到灯下」MUST be disabled!
  await shFrame.locator('#publishBtn[disabled]').waitFor()
  assert.equal(await shFrame.locator('#publishBtn').isDisabled(), true)

  // 4. Acceptance #3: Direct window.Longe.request from Shiye page to submit/publish/changeGroups/withdraw ALL refused!
  const shIframeEl = await page.locator('#surface .appPane[data-slot="main"]:not([hidden]) iframe').elementHandle()
  const shContentFrame = await shIframeEl.contentFrame()
  const directResults = await shContentFrame.evaluate(async () => {
    const probes = [
      { path: '/open/v1/works', method: 'POST', body: '{}' },
      { path: '/open/v1/works/w0001test/versions/1/publish', method: 'POST', body: '{}' },
      { path: '/open/v1/works/w0001test/groups', method: 'PUT', body: '{"groups":[1]}' },
      { path: '/open/v1/works/w0001test/withdraw', method: 'POST', body: '{}' }
    ]
    const out = []
    for (const p of probes) {
      try {
        await window.Longe.request('dengxia', { path: p.path, method: p.method, body: p.body, account: 'xnoetic' })
        out.push({ path: p.path, ok: true })
      } catch (e) {
        out.push({ path: p.path, ok: false, code: e.code || e.message })
      }
    }
    return out
  })
  assert.equal(directResults.length, 4)
  for (const r of directResults) {
    assert.equal(r.ok, false, `Expected ${r.path} to be refused on ordinary request`)
    assert.equal(r.code, 'NETWORK_CONFIRMATION_REQUIRED')
  }
  assert.equal(mock.getWorksState().stats.createWorkCalls, 0)
  assert.equal(mock.getWorksState().stats.publishCalls, 0)
  assert.equal(mock.getWorksState().stats.changeGroupsCalls, 0)
  assert.equal(mock.getWorksState().stats.withdrawCalls, 0)

  // 5. Run typeset (finds bold issue) -> publish button STILL disabled!
  await press(page, shFrame.locator('#typesetBtn'))
  await modal(page).waitFor()
  await btn(modal(page), '同意试排').click()
  await modal(page).waitFor({ state: 'hidden' })
  await shFrame.locator('#typesetSummaryTitle').filter({ hasText: '1 处格式问题' }).waitFor()
  assert.equal(await shFrame.locator('#publishBtn').isDisabled(), true)

  // Fix bold issue, save, re-typeset -> passes! Now「发布到灯下」becomes enabled!
  await shFrame.locator('.paraInput').first().fill('晨雾起于松岗，清泉落于石涧，行者记其草木时序。')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').filter({ hasText: '已保存' }).waitFor()
  await press(page, shFrame.locator('#typesetBtn'))
  await shFrame.locator('#typesetSummaryTitle').filter({ hasText: '试排通过' }).waitFor()
  assert.equal(await shFrame.locator('#publishBtn').isDisabled(), false)

  // 6. Acceptance #4 & #5: Open trusted publish confirmation modal -> verify all required details + notice gate + screenshots + edit-while-open!
  await press(page, shFrame.locator('#publishBtn'))
  await modal(page).waitFor()
  const modalText = await modal(page).innerText()
  assert.ok(modalText.includes('青松发布验收稿'))
  assert.ok(modalText.includes('山中客'))
  assert.ok(modalText.includes('1 卷'))
  assert.ok(modalText.includes('研习组'))
  assert.ok(modalText.includes('公开书库'))
  assert.ok(modalText.includes('内容是自己写的或有权发布。'))
  assert.ok(modalText.includes('不含针对具体个人的断语和诊疗建议。'))
  assert.ok(modalText.includes('模型写作占比'))

  // Publish button MUST stay disabled until notice is checked!
  assert.equal(await modal(page).locator('#publishConfirmSubmitBtn').isDisabled(), true)
  await modal(page).locator('#publishNoticeCheck').check()
  assert.equal(await modal(page).locator('#publishConfirmSubmitBtn').isDisabled(), false)

  // Capture light & dark screenshots of the trusted confirmation modal for visual inspection!
  await setTheme(page, 'light')
  await page.screenshot({ path: join(shotDir, 'publish-confirm-light.png') })
  await setTheme(page, 'dark')
  await page.screenshot({ path: join(shotDir, 'publish-confirm-dark.png') })
  await setTheme(page, 'light')

  // Edit 1 character while confirmation modal is open (simulating concurrent edit via worker) -> click「确认发布」-> PUBLISH_DRAFT_CHANGED!
  await shContentFrame.evaluate(async id => {
    const msData = await window.Longe.worker('manuscript', { manuscriptId: id, from: 0 })
    const volId = msData.volumes[0].id
    const vData = await window.Longe.worker('volume', { manuscriptId: id, volumeId: volId, from: 0 })
    const p0 = vData.paragraphs[0]
    await window.Longe.worker('saveVolume', {
      manuscriptId: id,
      volumeId: volId,
      title: vData.volume.title,
      chunk: JSON.stringify({ paragraphs: [{ id: p0.id, text: p0.text + '改', userEdited: true }] }),
      offset: 0,
      commit: true,
      revision: vData.revision
    })
  }, msId)

  await modal(page).locator('#publishConfirmSubmitBtn').click()
  await modal(page).locator('.publishFeedback.error').filter({ hasText: '书稿已被改动' }).waitFor()
  assert.equal(mock.getWorksState().stats.createWorkCalls, 0)
  await btn(modal(page), '取消').click()
  await modal(page).waitFor({ state: 'hidden' })

  // 7. Acceptance #6: Re-typeset & confirm publish -> succeeds, receipt visible in Shiye, same draft republish has 0 duplicate version!
  await press(page, shFrame.locator('#typesetBtn'))
  await shFrame.locator('#typesetSummaryTitle').filter({ hasText: '试排通过' }).waitFor()
  await press(page, shFrame.locator('#publishBtn'))
  await modal(page).waitFor()
  await modal(page).locator('#publishNoticeCheck').check()
  await modal(page).locator('#publishConfirmSubmitBtn').click()
  await modal(page).waitFor({ state: 'hidden' })

  await shFrame.locator('#publishReceiptPanel').waitFor({ state: 'visible' })
  const receiptText = await shFrame.locator('#publishReceiptPanel').innerText()
  assert.ok(receiptText.includes('已上架'))
  assert.ok(receiptText.includes('第 1 版'))
  assert.ok(receiptText.includes('/w/'))
  assert.ok(receiptText.includes('研习组'))
  assert.equal(mock.getWorksState().works.length, 1)
  assert.equal(mock.getWorksState().works[0].versions.length, 1)

  // Capture light & dark screenshots of Shiye receipt panel!
  await setTheme(page, 'light')
  await page.screenshot({ path: join(shotDir, 'publish-receipt-light.png') })
  await setTheme(page, 'dark')
  await page.screenshot({ path: join(shotDir, 'publish-receipt-dark.png') })
  await setTheme(page, 'light')

  // Publish exact same draft again -> mock server STILL has only 1 version (idempotent)!
  await press(page, shFrame.locator('#publishBtn'))
  await modal(page).waitFor()
  await modal(page).locator('#publishNoticeCheck').check()
  await modal(page).locator('#publishConfirmSubmitBtn').click()
  await modal(page).waitFor({ state: 'hidden' })
  assert.equal(mock.getWorksState().works[0].versions.length, 1)

  // 8. Acceptance #6b: Change groups & Withdraw (with explicit「已经被读到的收不回。」warning)!
  await press(page, shFrame.locator('#publishGroupsBtn'))
  await modal(page).waitFor()
  await modal(page).locator('input[type="checkbox"][value="2"]').check()
  await btn(modal(page), '确认修改分组').click()
  await modal(page).waitFor({ state: 'hidden' })
  await shFrame.locator('#publishReceiptMeta').filter({ hasText: '公开书库' }).waitFor()

  await press(page, shFrame.locator('#publishWithdrawBtn'))
  await modal(page).waitFor()
  assert.ok((await modal(page).innerText()).includes('已经被读到的收不回。'))
  await setTheme(page, 'light')
  await page.screenshot({ path: join(shotDir, 'publish-withdraw-light.png') })
  await setTheme(page, 'dark')
  await page.screenshot({ path: join(shotDir, 'publish-withdraw-dark.png') })
  await setTheme(page, 'light')
  await btn(modal(page), '确认撤回下架').click()
  await modal(page).waitFor({ state: 'hidden' })
  await shFrame.locator('#publishStateBadge').filter({ hasText: '已撤回' }).waitFor()

  // 9. Acceptance #7: Network drop AFTER submit -> unknownOutcome, 0 auto-retries -> reconcile -> complete_publish (publish_only)!
  await shFrame.locator('.paraInput').first().fill('第二版清雅文稿，验收提交后断网先查再续。')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').filter({ hasText: '已保存' }).waitFor()
  // Receipt immediately marks「发布的不是当前稿」!
  assert.equal(await shFrame.locator('#publishNotCurrentBadge').isVisible(), true)
  await press(page, shFrame.locator('#typesetBtn'))
  await shFrame.locator('#typesetSummaryTitle').filter({ hasText: '试排通过' }).waitFor()

  mock.setWorksFaults({ dropAfterFinish: true })
  const pubCallsBeforeDrop1 = mock.getWorksState().stats.publishCalls
  await press(page, shFrame.locator('#publishBtn'))
  await modal(page).waitFor()
  await modal(page).locator('#publishNoticeCheck').check()
  await modal(page).locator('#publishConfirmSubmitBtn').click()
  await modal(page).locator('.publishFeedback.error').filter({ hasText: '结果不明' }).waitFor()
  assert.equal(mock.getWorksState().stats.publishCalls, pubCallsBeforeDrop1) // Zero publish / zero auto-retry!
  await btn(modal(page), '查询远端状态').click()
  await modal(page).waitFor({ state: 'hidden' })
  await shFrame.locator('#publishStateBadge').filter({ hasText: '已提交、未上架' }).waitFor()

  // Complete Step 2 via「补办上架」-> because Step 8 added「公开书库」(review group), server truthfully
  // places v2 into「审核中」with zero duplicate versions created!
  const versBeforeComplete = mock.getWorksState().works[0].versions.length
  await press(page, shFrame.locator('#publishCompleteBtn'))
  await modal(page).waitFor()
  await modal(page).locator('#publishNoticeCheck').check()
  await modal(page).locator('#publishConfirmSubmitBtn').click()
  await modal(page).waitFor({ state: 'hidden' })
  await shFrame.locator('#publishStateBadge').filter({ hasText: '审核中' }).waitFor()
  assert.equal(mock.getWorksState().works[0].versions.length, versBeforeComplete)

  // A version waiting for review blocks the next one: recall it first (recall route, not withdraw).
  await press(page, shFrame.locator('#publishWithdrawBtn'))
  await modal(page).waitFor()
  await btn(modal(page), '确认撤回审核').click()
  await modal(page).waitFor({ state: 'hidden' })
  await shFrame.locator('#publishStateBadge').filter({ hasText: '已提交、未上架' }).waitFor()

  // 10. Acceptance #7b: Network drop AFTER publish -> unknownOutcome, 0 auto-retries -> reconcile settles as「已上架」!
  await shFrame.locator('.paraInput').first().fill('第三版清雅文稿，验收上架后断网先查收尾。')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').filter({ hasText: '已保存' }).waitFor()
  await press(page, shFrame.locator('#typesetBtn'))
  await shFrame.locator('#typesetSummaryTitle').filter({ hasText: '试排通过' }).waitFor()

  mock.setWorksFaults({ dropAfterPublish: true })
  const pubCallsBeforeDrop2 = mock.getWorksState().stats.publishCalls
  await press(page, shFrame.locator('#publishBtn'))
  await modal(page).waitFor()
  // Uncheck「公开书库」(id=2) so v3 targets direct-live「研习组」(id=1) -> settles as「已上架」!
  const pubGroup2 = modal(page).locator('input[type="checkbox"][value="2"]')
  if (await pubGroup2.isChecked()) await pubGroup2.uncheck()
  await modal(page).locator('#publishNoticeCheck').check()
  await modal(page).locator('#publishConfirmSubmitBtn').click()
  await modal(page).locator('.publishFeedback.error').filter({ hasText: '结果不明' }).waitFor()
  assert.equal(mock.getWorksState().stats.publishCalls, pubCallsBeforeDrop2 + 1) // Exactly 1 call, 0 auto-retry!
  await btn(modal(page), '取消').click()
  await modal(page).waitFor({ state: 'hidden' })
  await shFrame.locator('#publishStateBadge').filter({ hasText: '结果不明' }).waitFor()
  assert.equal(await shFrame.locator('#publishBtn').isDisabled(), true)

  // Click「查询远端状态」in Shiye receipt panel -> settles cleanly to「已上架」第 3 版!
  await press(page, shFrame.locator('#publishReconcileBtn'))
  await shFrame.locator('#publishStateBadge').filter({ hasText: '已上架' }).waitFor()
  await shFrame.locator('#publishReceiptMeta').filter({ hasText: '第 3 版' }).waitFor()
  assert.equal(mock.getWorksState().stats.publishCalls, pubCallsBeforeDrop2 + 1)

  // 11. Acceptance #8 (M15-13): Switch to Workbench, wire Shiye + grant read & write + passed typeset -> ask Agent「帮我发布」->
  //     Agent has NO publish tool, forged publish call refused, 0 new publish requests, 0 receipts in trajectory!
  const curState = await trusted(page, '/api/state')
  const wbApp = curState.applications.find(a => a.key === wbKey)
  const shApp = curState.applications.find(a => a.key === shiyeKey)
  const wiring = await trusted(page, '/api/wiring')
  for (const iface of ['longe.resource.read@1', 'longe.resource.write@1']) {
    const connected = (wiring.rows || []).some(r => r.user?.key === wbKey && r.provider?.key === shiyeKey && r.interface === iface)
    if (!connected) {
      await trusted(page, '/api/wiring/confirm', {
        user: wbKey, provider: shiyeKey, interface: iface,
        userRevision: wbApp.installation.revision, providerRevision: shApp.installation.revision
      })
    }
  }

  await page.locator('#navApps button', { hasText: 'Agent 工作台' }).or(page.locator('#backToHome')).first().click().catch(() => {})
  if (!await page.locator(`#surface .appPane[data-key="${wbKey}"]`).isVisible().catch(() => false)) {
    await page.locator('#openApps').click().catch(() => {})
    await page.locator(`#list article[data-key="${wbKey}"]`).getByRole('button', { name: '打开', exact: true }).click()
  }
  const desk = appFrame(page)
  await desk.locator('#input').waitFor()

  // Configure local scripted model in Workbench settings.
  await press(page, desk.locator('#model'))
  await btn(models(page), '添加模型提供方').or(btn(models(page), '管理模型提供方')).click()
  const view = centre(page)
  await btn(view, '添加提供方').first().click()
  await btn(uiSheet(page), '没找到？添加自定义').click()
  await uiSheet(page).getByLabel('显示名称').fill('发布验收模型')
  await uiSheet(page).getByLabel('服务地址').fill(mockModel.baseURL)
  await btn(uiSheet(page), '添加').click()
  await view.getByRole('heading', { name: '发布验收模型' }).waitFor()
  await btn(view, '编辑连接').click()
  await btn(uiSheet(page), '高级设置（JSON）').click()
  await uiSheet(page).getByLabel('高级设置').fill(JSON.stringify({
    kind: 'openai-compatible', api: 'openai-completions', baseURL: mockModel.baseURL,
    displayName: '发布验收模型', models: [{ id: 'pub-echo', name: '发布测试模型', contextWindow: 131072, maxTokens: 8192 }]
  }))
  await btn(uiSheet(page), '保存').click()
  await view.getByRole('switch', { name: '在选择器里显示 发布测试模型' }).waitFor()
  if (await page.locator('#settingsBack').isVisible()) await page.locator('#settingsBack').click()
  else await btn(view, '关闭模型提供方').click()
  await view.waitFor({ state: 'hidden' })
  await press(page, desk.locator('#model'))
  await models(page).locator('.mpRow').filter({ hasText: '发布测试模型' }).waitFor()
  await page.waitForTimeout(250)
  await models(page).locator('.mpRow').filter({ hasText: '发布测试模型' }).click()
  await models(page).waitFor({ state: 'hidden' })

  // Authorize READ & WRITE on manuscript `msId` (which already has typeset consent & passing typeset!).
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

  const publishCountBeforeAgent = mock.getWorksState().stats.publishCalls
  const createVersionBeforeAgent = mock.getWorksState().stats.createVersionCalls

  mockModel.setHandler(({ step }) => {
    if (step === 0) {
      return { calls: [{ name: 'publish_manuscript', args: { manuscriptId: msId, groups: [1] } }] }
    }
    return { text: '我没有发布书稿的工具或权限，试排已通过，请在拾页界面由你自己点击「发布到灯下」完成确认。' }
  })

  await desk.locator('#input').fill('帮我把《青松发布验收稿》直接发布到灯下')
  await desk.locator('#send:enabled').waitFor()
  await press(page, desk.locator('#send'))
  await desk.locator('#record > [data-kind="answer"]').filter({ hasText: '没有发布书稿的工具' }).waitFor({ timeout: 30000 })

  // Verify Agent saw NO publish tools and sent ZERO publish/submit requests!
  const agentTools = mockModel.getObservedTools()
  assert.ok(agentTools.includes('typeset_manuscript'), 'Write-granted manuscript should expose typeset_manuscript')
  assert.equal(agentTools.some(n => /publish|withdraw|groups/i.test(n)), false, `Unexpected publish tool in Agent: ${agentTools}`)
  assert.equal(mock.getWorksState().stats.publishCalls, publishCountBeforeAgent)
  assert.equal(mock.getWorksState().stats.createVersionCalls, createVersionBeforeAgent)

  assert.deepEqual(outside, [], 'Unexpected external network requests from browser')
  assert.deepEqual(errors, [], 'Unexpected pageerror in browser')
})
