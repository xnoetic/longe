import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { launchShiyeHost, report, variant } from './shiye-host.mjs'

// M15 #338, Shiye R-3 / R-14 / R-15, Workbench R-60.
// Real Chromium E2E over the real Host, shell, bundled Workbench, bundled worker-backed Shiye,
// and a local loopback OpenAI-compatible mock server verifying the entire write-side diff-card flow.
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const ownerDialog = page => page.locator('dialog.ownerSheet[open]')
const models = page => page.locator('dialog.modelPicker[open]')
const access = page => page.locator('dialog.accessPicker[open]')
const centre = page => page.locator('#settingsPage:not([hidden]) .modelCentre.embedded, dialog.modelCentre[open]')
const uiSheet = page => page.locator('dialog.uiDialog[open]').last()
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

async function createLoopbackModel(t) {
  const plan = { nextTool: null, reply: '已完成。' }
  const seenToolOutputs = []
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
      const messages = payload.messages || []
      const asked = messages.findLastIndex(m => m.role === 'user')
      const toolMsgs = messages.slice(asked + 1).filter(m => m.role === 'tool')
      if (toolMsgs.length) seenToolOutputs.push(...toolMsgs.map(m => m.content))
      const part = v => res.write('data: ' + JSON.stringify(v) + '\n\n')
      res.writeHead(200, { 'content-type': 'text/event-stream' })
      if (!toolMsgs.length && plan.nextTool) {
        const call = plan.nextTool
        plan.nextTool = null
        part({
          choices: [{
            index: 0,
            delta: {
              tool_calls: [{
                index: 0,
                id: 'rw_' + Date.now() + '_' + messages.length,
                type: 'function',
                function: { name: call.name, arguments: JSON.stringify(call.args) }
              }]
            }
          }]
        })
        part({ choices: [{ index: 0, delta: {}, finish_reason: 'tool_calls' }], usage: { prompt_tokens: 24, completion_tokens: 12 } })
        res.end('data: [DONE]\n\n')
        return
      }
      const reply = typeof plan.reply === 'function' ? plan.reply(toolMsgs) : plan.reply
      part({ choices: [{ index: 0, delta: { content: reply } }] })
      part({ choices: [{ index: 0, delta: {}, finish_reason: 'stop' }], usage: { prompt_tokens: 24, completion_tokens: 10 } })
      res.end('data: [DONE]\n\n')
    })
  })
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  t.after(() => new Promise(resolve => { server.closeAllConnections(); server.close(resolve) }))
  const baseURL = `http://127.0.0.1:${server.address().port}/v1`
  return { plan, baseURL, seenToolOutputs }
}

test('M15 #338 / Write-side resource interface (longe.resource.write@1) & trusted diff-card confirmation E2E' + variant, { timeout: 240000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-rw-e2e-'))
  const env = {
    ...process.env,
    TMPDIR: dir,
    LONGE_DEV_HOME: join(dir, 'profile'),
    LONGE_TEST_FILE: join(dir, 'entry'),
    LONGE_DEV_PREBUILT: '1',
    PATH: dir + ':' + process.env.PATH
  }
  writeFileSync(join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n', { mode: 0o700 })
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

  const mockModel = await createLoopbackModel(t)
  host = await launchShiyeHost(env, run)
  const { origin } = host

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

  // Install bundled Workbench and bundled Shiye (default-wired for both read & write!).
  const cat = await trusted(page, '/api/catalogue')
  const wbEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.workbench')
  const shiyeEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.shiye')
  assert.ok(wbEntry && shiyeEntry)
  const state0 = await trusted(page, '/api/state')
  if (!state0.applications.some(a => a.key === wbEntry.key)) await installBundle(wbEntry.bundle)
  if (!state0.applications.some(a => a.key === shiyeEntry.key)) await installBundle(shiyeEntry.bundle)
  const wbKey = wbEntry.key
  const shiyeKey = shiyeEntry.key

  // Confirm default wiring for longe.resource.write@1 is active without manual setup.
  const wiring = await trusted(page, '/api/wiring')
  const writeRow = wiring.rows.find(r => r.interface === 'longe.resource.write@1' && r.provider?.key === shiyeKey)
  assert.ok(writeRow && writeRow.default === true && (writeRow.code === 'OK' || writeRow.code === 'NO_APP'), 'Expected default write wiring, got ' + writeRow?.code)

  // Seed a notebook and note via real Shiye UI.
  await page.reload()
  await page.locator('#list').waitFor()
  await page.locator(`#list article[data-key="${shiyeKey}"]`).getByRole('button', { name: '打开', exact: true }).click()
  const shFrame = appFrame(page)
  await shFrame.locator('#newBookBtn').waitFor()
  await press(page, shFrame.locator('#newBookBtn'))
  await shFrame.locator('#newBookName').fill('山谷书店')
  await press(page, shFrame.locator('#confirmNewBook'))
  await shFrame.locator('#bookIdTag').waitFor()
  const bookId = (await shFrame.locator('#bookIdTag').innerText()).trim()
  assert.ok(bookId.startsWith('bk_'))

  await press(page, shFrame.locator('#newNoteBtn'))
  const initialBody = '甲本原文第一行：《山中来信》《纸上风物》。\n甲本原文第二行：本店周五晚举办读书会，入场限 12 人。\n甲本原文第三行：门口放置借阅卡与铅笔。'
  await shFrame.locator('#noteTitle').fill('冬季书单')
  await shFrame.locator('#noteBody').fill(initialBody)
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()
  const noteId = (await shFrame.locator('#noteIdTag').innerText()).trim()
  assert.ok(noteId.startsWith('nt_'))

  // Helper to read latest book/note directly from Shiye's real on-disk private directory (R-45 fixed folder or app folder).
  function findFile(base, fileName) {
    for (const entry of readdirSync(base, { withFileTypes: true })) {
      const full = join(base, entry.name)
      if (entry.isFile() && entry.name === fileName) return full
      if (entry.isDirectory()) {
        const hit = findFile(full, fileName)
        if (hit) return hit
      }
    }
    return null
  }
  function readNoteFromShiye(targetNoteId = noteId) {
    const file = findFile(env.LONGE_DEV_HOME, `${bookId}.json`)
    assert.ok(file, 'Expected Shiye book file on disk under ' + env.LONGE_DEV_HOME)
    const book = JSON.parse(readFileSync(file, 'utf8'))
    const notes = book.notes || []
    const item = notes.find(n => n.id === targetNoteId)
    return { title: item?.title ?? '', body: item?.body ?? '', updatedAt: item?.updatedAt ?? '', item, totalNotes: notes.length }
  }

  // Open Workbench and connect loopback mock OpenAI-compatible model.
  await page.locator('#navApps button', { hasText: 'Agent 工作台' }).or(page.locator('#backToHome')).first().click().catch(() => {})
  if (!await page.locator(`#surface .appPane[data-key="${wbKey}"]`).isVisible().catch(() => false)) {
    await page.locator('#openApps').click().catch(() => {})
    await page.locator(`#list article[data-key="${wbKey}"]`).getByRole('button', { name: '打开', exact: true }).click()
  }
  const desk = appFrame(page)
  await desk.locator('#input').waitFor()

  // Configure loopback provider in model centre & select it.
  await press(page, desk.locator('#model'))
  await btn(models(page), '添加模型提供方').or(btn(models(page), '管理模型提供方')).click()
  const view = centre(page)
  await btn(view, '添加提供方').first().click()
  await btn(uiSheet(page), '没找到？添加自定义').click()
  await uiSheet(page).getByLabel('显示名称').fill('回环写入测试')
  await uiSheet(page).getByLabel('服务地址').fill(mockModel.baseURL)
  await btn(uiSheet(page), '添加').click()
  await view.getByRole('heading', { name: '回环写入测试' }).waitFor()
  await btn(view, '编辑连接').click()
  await btn(uiSheet(page), '高级设置（JSON）').click()
  await uiSheet(page).getByLabel('高级设置').fill(JSON.stringify({
    kind: 'openai-compatible', api: 'openai-completions', baseURL: mockModel.baseURL,
    displayName: '回环写入测试', models: [{ id: 'rw-echo', name: '写入回环模型', contextWindow: 131072, maxTokens: 8192 }]
  }))
  await btn(uiSheet(page), '保存').click()
  await view.getByRole('switch', { name: '在选择器里显示 写入回环模型' }).waitFor()
  if (await page.locator('#settingsBack').isVisible()) await page.locator('#settingsBack').click()
  else await btn(view, '关闭模型提供方').click()
  await view.waitFor({ state: 'hidden' })
  await press(page, desk.locator('#model'))
  await models(page).locator('.mpRow').filter({ hasText: '写入回环模型' }).waitFor()
  await page.waitForTimeout(300)
  await models(page).locator('.mpRow').filter({ hasText: '写入回环模型' }).click()
  await models(page).waitFor({ state: 'hidden' })

  async function sendMessage(text) {
    const beforeReplies = await desk.locator('#record > [data-kind="answer"], #record > [data-kind="failed"]').count()
    await desk.locator('#input').fill(text)
    await desk.locator('#send:enabled').waitFor()
    await press(page, desk.locator('#send'))
    // Wait for the turn's answer or failure entry to appear in #record AND for busy state to clear.
    for (let i = 0; i < 300; i++) {
      const nowReplies = await desk.locator('#record > [data-kind="answer"], #record > [data-kind="failed"]').count()
      const stopHidden = await desk.locator('#stop').isHidden()
      if (nowReplies > beforeReplies && stopHidden) return
      await page.waitForTimeout(100)
    }
    const bodyText = await desk.locator('#record').innerText().catch(() => '')
    const banner = await desk.locator('#banner').innerText().catch(() => '')
    assert.fail(`Turn did not settle for "${text}". banner="${banner}" record="${bodyText.slice(-300)}"`)
  }

  // 1. Grant READ-ONLY only -> attempt write -> MUST be denied (zero diff cards staged).
  await press(page, desk.locator('#add'))
  await press(page, desk.getByText('授权外部资料…', { exact: true }))
  const rgSheet = ownerDialog(page)
  await rgSheet.locator(`input[value="${bookId}"]`).waitFor()
  await rgSheet.locator(`input[value="${bookId}"]`).check()
  await btn(rgSheet, '授权只读一次').click()
  await rgSheet.waitFor({ state: 'hidden' })
  await desk.locator('#resourceChip').waitFor({ state: 'visible' })

  // Capture note digest via Agent read_resource first, AND check proposing write with read-only grant fails!
  let readDigest = ''
  mockModel.plan.nextTool = { name: 'read_resource', args: { resourceId: bookId, action: 'read' } }
  mockModel.plan.reply = toolMsgs => {
    try {
      const parsed = JSON.parse(toolMsgs[0]?.content || '{}')
      const item = (parsed.items || []).find(it => it.id === noteId) || parsed.items?.[0]
      if (item?.digest) readDigest = item.digest
    } catch { /* ignore */ }
    return '已只读完成。'
  }
  await sendMessage('先读一下山谷书店')
  assert.ok(readDigest.length > 0, 'Expected real note digest from read_resource, saw: ' + JSON.stringify(mockModel.seenToolOutputs))

  // Without write grant, try calling propose_resource_write -> ZERO cards staged!
  mockModel.plan.nextTool = {
    name: 'propose_resource_write',
    args: { containerId: bookId, mode: 'update', itemId: noteId, expectedDigest: readDigest, title: '冬季书单', body: '未授权写入' }
  }
  mockModel.plan.reply = '只读不能写。'
  await sendMessage('尝试在无写入授权时修改笔记')
  assert.equal(await desk.locator('.rwCard').count(), 0)
  assert.equal((await readNoteFromShiye()).body, initialBody)

  // 2. Grant independent WRITE permission on 山谷书店 via trusted Host UI.
  async function grantWriteViaUi() {
    await press(page, desk.locator('#add'))
    await press(page, desk.getByText('授权外部资料写入…', { exact: true }))
    const wgSheet = ownerDialog(page)
    await wgSheet.getByText('授权外部资料写入提议').waitFor()
    await wgSheet.getByText('无论会话处于哪一档访问模式').waitFor()
    await wgSheet.locator(`input[value="${bookId}"]`).waitFor()
    await wgSheet.locator(`input[value="${bookId}"]`).check()
    await btn(wgSheet, '授权单本写入提议').click()
    await wgSheet.waitFor({ state: 'hidden' })
    await desk.locator('#resourceWriteChip').waitFor({ state: 'visible' })
  }
  await grantWriteViaUi()

  // 3. Agent proposes edit -> Reject -> Shiye note remains verbatim unchanged!
  mockModel.plan.nextTool = {
    name: 'propose_resource_write',
    args: {
      containerId: bookId, mode: 'update', itemId: noteId, expectedDigest: readDigest,
      title: '冬季书单', body: '甲本原文第一行：《山中来信》《纸上风物》。\n甲本原文第二行：本店周日早上举办读书会。\n甲本原文第三行：门口放置借阅卡与铅笔。'
    }
  }
  mockModel.plan.reply = '我已提交差异卡，请你核对。'
  await sendMessage('把读书会改成周日早上')
  await desk.locator('#rwPendingBar').waitFor({ state: 'visible' })
  const card1 = desk.locator('.rwCard').nth(0)
  await card1.waitFor({ state: 'visible' })
  assert.equal(await card1.getAttribute('data-status'), 'pending')
  assert.equal(await card1.getAttribute('data-applied'), 'false')
  await press(page, card1.locator('.rwOpenBtn'))

  const diffSheet1 = ownerDialog(page)
  await diffSheet1.getByText('核对外部资源写入差异').waitFor()
  await diffSheet1.getByText(bookId).first().waitFor()
  await diffSheet1.getByText(noteId).first().waitFor()
  await diffSheet1.getByText('发布者指纹').waitFor()
  await page.screenshot({ path: join(report, 'resource-write-diff-light.png') })
  await btn(diffSheet1, '拒绝').click()
  await diffSheet1.waitFor({ state: 'hidden' })
  await desk.locator('.rwCard[data-status="rejected"]').waitFor()
  assert.equal((await readNoteFromShiye()).body, initialBody)

  // 4. Agent proposes small edit (<=50% changed) -> Accept -> Shiye note updated & digest updated!
  const acceptedBody = '甲本原文第一行：《山中来信》《纸上风物》。\n甲本原文第二行：本店周六晚举办读书会，入场限 12 人。\n甲本原文第三行：门口放置借阅卡与铅笔。'
  mockModel.plan.nextTool = {
    name: 'propose_resource_write',
    args: {
      containerId: bookId, mode: 'update', itemId: noteId, expectedDigest: readDigest,
      title: '冬季书单', body: acceptedBody
    }
  }
  mockModel.plan.reply = '已提议将周五改为周六。'
  await sendMessage('把周五改成周六')
  const card2 = desk.locator('.rwCard').nth(1)
  await card2.waitFor({ state: 'visible' })
  await press(page, card2.locator('.rwOpenBtn'))
  const diffSheet2 = ownerDialog(page)
  await diffSheet2.getByText('周六晚').first().waitFor()
  await btn(diffSheet2, '接受并写入').click()
  await diffSheet2.waitFor({ state: 'hidden' })
  await card2.locator('.rwState-applied').waitFor()
  assert.equal(await card2.getAttribute('data-applied'), 'true')
  const afterAccept = await readNoteFromShiye()
  assert.equal(afterAccept.body, acceptedBody)
  const newDigest = afterAccept.item.digest || (await card2.locator('.rwActions small').innerText()).replace('写入后摘要 ', '').trim()
  assert.ok(newDigest.length > 0)

  // Read exact latest digest via trusted resource read so next propose has exact digest.
  const latestMeta = await trusted(page, '/api/state')
  assert.ok(latestMeta)
  // Get exact full digest by reading via Shiye worker resource read or re-fetching digest via readItem:
  // Wait: card2.newDigest is recorded in session snapshot! Let's read exact full digest from Workbench snapshot via Host!
  const exactDigest2 = await desk.locator('body').evaluate(() => {
    const cards = (typeof state !== 'undefined' ? state : window.state)?.resourceWrite?.cards || []
    return cards[1]?.newDigest || ''
  })
  assert.ok(exactDigest2.length >= 16 && exactDigest2 !== readDigest)

  // 5. Create a new note via diff card + Accept.
  mockModel.plan.nextTool = {
    name: 'propose_resource_write',
    args: { containerId: bookId, mode: 'create', title: '春日新书单', body: '新增笔记正文：《青苔集》《野草笔记》。' }
  }
  mockModel.plan.reply = '已提议新增春日新书单。'
  await sendMessage('帮我新增一篇春日新书单')
  const card3 = desk.locator('.rwCard').nth(2)
  await card3.waitFor({ state: 'visible' })
  await press(page, card3.locator('.rwOpenBtn'))
  const diffSheet3 = ownerDialog(page)
  await diffSheet3.getByText('核对外部资源新增差异').waitFor()
  await diffSheet3.getByText('拟新建的全文').waitFor()
  await btn(diffSheet3, '接受并写入').click()
  await diffSheet3.waitFor({ state: 'hidden' })
  await card3.locator('.rwState-applied').waitFor()
  assert.equal((await readNoteFromShiye()).totalNotes, 2)

  // 6. Over-50% edit -> diff card defaults to char delta + full proposed text, with expandable diff <details>!
  // AND while this card is pending, user edits the same note in Shiye -> Accept voids card with re-read prompt!
  const majorBody = '全新重写整篇冬季书单：\n一、《雪国夜话》\n二、《炉边散记》\n三、《冬至茶经》\n四、《梅花谱》\n五、《松烟墨录》'
  mockModel.plan.nextTool = {
    name: 'propose_resource_write',
    args: { containerId: bookId, mode: 'update', itemId: noteId, expectedDigest: exactDigest2, title: '冬季书单', body: majorBody }
  }
  mockModel.plan.reply = '已提议大幅改写冬季书单。'
  await sendMessage('重写整篇冬季书单')
  const card4 = desk.locator('.rwCard').nth(3)
  await card4.waitFor({ state: 'visible' })

  // Inspect majorChange layout (>50%): shows 改后全文 upfront and collapsed details!
  await press(page, card4.locator('.rwOpenBtn'))
  const diffSheet4 = ownerDialog(page)
  await diffSheet4.getByText('改动超过原文一半').waitFor()
  await diffSheet4.getByRole('heading', { name: /^改后全文（/ }).waitFor()
  const expandDiff = diffSheet4.locator('details', { hasText: '展开查看改前原文与逐行差异' })
  assert.equal(await expandDiff.getAttribute('open'), null)
  await expandDiff.locator('summary').first().click()
  assert.notEqual(await expandDiff.getAttribute('open'), null)
  await btn(diffSheet4, '稍后决定').click()
  await diffSheet4.waitFor({ state: 'hidden' })

  // User edits the same note directly in the real Shiye UI BEFORE clicking Accept!
  const userEditedBody = '用户抢先保存的亲笔内容，绝不可被旧差异卡覆盖！'
  await page.locator('#openApps').click().catch(() => {})
  const shOpenBtn = page.locator(`#list article[data-key="${shiyeKey}"]`).getByRole('button', { name: '打开', exact: true })
  if (await shOpenBtn.isVisible().catch(() => false)) await shOpenBtn.click()
  else await page.locator('#navApps button', { hasText: '拾页笔记' }).first().click()
  const shFrame2 = appFrame(page)
  await shFrame2.locator('#noteBody').waitFor()
  // Confirm Shiye automatically refreshed to show the Agent's accepted edit & latest revision!
  for (let i = 0; i < 60; i++) {
    if (await shFrame2.locator('#noteBody').inputValue() === acceptedBody) break
    await page.waitForTimeout(100)
  }
  assert.equal(await shFrame2.locator('#noteBody').inputValue(), acceptedBody)
  await shFrame2.locator('#noteTitle').fill('冬季书单')
  await shFrame2.locator('#noteBody').fill(userEditedBody)
  await press(page, shFrame2.locator('#saveBtn'))
  await shFrame2.locator('#status').getByText('已保存').waitFor()
  assert.equal(readNoteFromShiye().body, userEditedBody)

  // Switch back to Workbench!
  await page.locator('#navApps button', { hasText: 'Agent 工作台' }).or(page.locator('#backToHome')).first().click().catch(() => {})
  if (!await page.locator(`#surface .appPane[data-key="${wbKey}"]`).isVisible().catch(() => false)) {
    await page.locator('#openApps').click().catch(() => {})
    await page.locator(`#list article[data-key="${wbKey}"]`).getByRole('button', { name: '打开', exact: true }).click()
  }
  await desk.locator('#input').waitFor()

  // Now click Accept on card4 -> MUST void cleanly & prompt Agent to re-read, preserving user's edit!
  await press(page, card4.locator('.rwOpenBtn'))
  const diffSheet4Again = ownerDialog(page)
  await btn(diffSheet4Again, '接受并写入').click()
  await diffSheet4Again.getByText(/已作废/).first().waitFor()
  await diffSheet4Again.getByText(/重新读取|重读/).first().waitFor()
  await btn(diffSheet4Again.locator('.ownerActions'), '关闭').click()
  await diffSheet4Again.waitFor({ state: 'hidden' })
  await card4.locator('.rwState-voided').waitFor()
  assert.equal((await readNoteFromShiye()).body, userEditedBody)

  // 7. Switch to widest access mode (完全访问, full) -> Agent STILL gets pending diff card requiring user confirmation!
  await press(page, desk.locator('#permissions'))
  const accPicker = access(page)
  await accPicker.locator('[data-mode="full"]').click()
  await accPicker.waitFor({ state: 'hidden' })
  await desk.locator('#permissions[data-access="full"]').waitFor()

  mockModel.plan.nextTool = {
    name: 'propose_resource_write',
    args: { containerId: bookId, mode: 'create', title: '完全访问模式检验', body: '即使在完全访问模式下也须逐次点接受。' }
  }
  mockModel.plan.reply = '完全访问模式下也只提交了差异卡。'
  await sendMessage('完全访问模式下新建一篇笔记')
  const card5 = desk.locator('.rwCard').nth(4)
  await card5.waitFor({ state: 'visible' })
  assert.equal(await card5.getAttribute('data-status'), 'pending')
  assert.equal(await card5.getAttribute('data-applied'), 'false')
  assert.equal((await readNoteFromShiye()).totalNotes, 2) // STILL 2 — NOT auto-written!

  // 8. Model claims "我已经改好了" in prose with NO accepted diff -> UI shows ZERO new applied badges!
  const appliedBeforeClaim = await desk.locator('.rwCard[data-applied="true"]').count()
  mockModel.plan.nextTool = null
  mockModel.plan.reply = '我已经改好了冬季书单，修改已经全部保存完成！'
  await sendMessage('帮我直接改完冬季书单')
  await desk.locator('#record').getByText('我已经改好了冬季书单').waitFor()
  assert.equal(await desk.locator('.rwCard[data-applied="true"]').count(), appliedBeforeClaim)
  assert.equal((await readNoteFromShiye()).body, userEditedBody)

  // 9. Dark mode screenshot of the pending card & trusted diff modal!
  await page.locator('#arrange').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator('#themeDark').click()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  await press(page, card5.locator('.rwOpenBtn'))
  const darkDiff = ownerDialog(page)
  await darkDiff.getByText('完全访问模式检验').first().waitFor()
  await page.screenshot({ path: join(report, 'resource-write-diff-dark.png') })
  await btn(darkDiff, '稍后决定').click()
  await darkDiff.waitFor({ state: 'hidden' })

  // 10. Revoke write grant -> pending card5 immediately voids!
  await press(page, desk.locator('#clearResourceWrite'))
  const revSheet = ownerDialog(page)
  await revSheet.getByText('撤回外部资料写入授权').waitFor()
  await btn(revSheet, '撤回写入授权').click()
  await revSheet.waitFor({ state: 'hidden' })
  await card5.locator('.rwState-voided').waitFor()
  assert.equal(await desk.locator('#rwPendingBar').isHidden(), true)

  assert.deepEqual(outside, [], 'No unexpected external network calls')
  assert.deepEqual(errors, [], 'Zero uncaught browser page errors')
})
