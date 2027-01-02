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

// M15 #339 Part 1, M15-11 / M15-12 / M15-14, Shiye S-23..S-25, R-16..R-18, A-49..A-53.
// Real Chromium E2E covering:
// 1) Copying a notebook to an independent manuscript container -> editing manuscript leaves original notebook unchanged.
// 2) Opening & editing manuscripts triggers ZERO automatic model turns and ZERO external network requests.
// 3) Agent proposing multiple edits to the same volume in one turn merges into ONE trusted diff card; unaccepted = zero mutation.
// 4) Accepting model insert + model edit marks inserted paragraph `model`, edited human paragraph `model_edited`,
//    untouched human paragraph `human`; editing 1 char in `model` turns it `model_edited`; splitting into 2 keeps both non-`human`;
//    merging `human` + `model_edited` stays `model_edited`; "来源按操作记" notice is clearly displayed.
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const ownerDialog = page => page.locator('dialog.ownerSheet[open]')
const models = page => page.locator('dialog.modelPicker[open]')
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
  const plan = { nextTools: null, reply: '已完成。' }
  let requestCount = 0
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
      const asked = messages.findLastIndex(m => m.role === 'user')
      const toolMsgs = messages.slice(asked + 1).filter(m => m.role === 'tool')
      const part = v => res.write('data: ' + JSON.stringify(v) + '\n\n')
      res.writeHead(200, { 'content-type': 'text/event-stream' })
      if (!toolMsgs.length && plan.nextTools?.length) {
        const calls = plan.nextTools
        plan.nextTools = null
        calls.forEach((call, idx) => {
          part({
            choices: [{
              index: 0,
              delta: {
                tool_calls: [{
                  index: idx,
                  id: `ms_${Date.now()}_${messages.length}_${idx}`,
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
      const reply = typeof plan.reply === 'function' ? plan.reply(toolMsgs) : plan.reply
      part({ choices: [{ index: 0, delta: { content: reply } }] })
      part({ choices: [{ index: 0, delta: {}, finish_reason: 'stop' }], usage: { prompt_tokens: 28, completion_tokens: 10 } })
      res.end('data: [DONE]\n\n')
    })
  })
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  t.after(() => new Promise(resolve => { server.closeAllConnections(); server.close(resolve) }))
  return { plan, baseURL: `http://127.0.0.1:${server.address().port}/v1`, getRequestCount: () => requestCount }
}

test('M15 #339 Part 1 / Manuscript container, notebook deep copy, provenance evolution, single-card merge & zero-network E2E' + variant, { timeout: 240000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-ms-e2e-'))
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
  // Application calls travel over a WebSocket. A step may hold some of them back for a while.
  let socketGate = null
  await ctx.routeWebSocket(/.*/, ws => {
    const server = ws.connectToServer()
    ws.onMessage(message => socketGate ? socketGate(message, () => server.send(message)) : server.send(message))
  })
  ctx.on('page', p => p.on('pageerror', e => errors.push(e.message)))
  await ctx.route('**/*', route => {
    if (new URL(route.request().url()).origin === origin) return route.continue()
    outside.push(route.request().url())
    return route.abort()
  })

  const page = await ctx.newPage()
  await page.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await page.locator('#developerBadge').waitFor()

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
  if (!state0.applications.some(a => a.key === wbEntry.key)) await installBundle(wbEntry.bundle)
  if (!state0.applications.some(a => a.key === shiyeEntry.key)) await installBundle(shiyeEntry.bundle)
  const wbKey = wbEntry.key
  const shiyeKey = shiyeEntry.key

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
  const readDiskJson = fileName => {
    const file = findFile(env.LONGE_DEV_HOME, fileName)
    assert.ok(file, 'Expected file on disk: ' + fileName)
    return JSON.parse(readFileSync(file, 'utf8'))
  }

  // 1. Open Shiye, create a notebook with 2 notes, then copy it into a standalone manuscript!
  await page.reload()
  await page.locator('#list').waitFor()
  await page.locator(`#list article[data-key="${shiyeKey}"]`).getByRole('button', { name: '打开', exact: true }).click()
  const shFrame = appFrame(page)
  await shFrame.locator('#newBookBtn').waitFor()
  await press(page, shFrame.locator('#newBookBtn'))
  await shFrame.locator('#newBookName').fill('原古籍笔记本')
  await press(page, shFrame.locator('#confirmNewBook'))
  await shFrame.locator('#bookIdTag').waitFor()
  const bookId = (await shFrame.locator('#bookIdTag').innerText()).trim()

  const origNote1Body = '第一段人写正文：春山多胜事。\n\n第二段人写正文：赏玩夜忘归。'
  await press(page, shFrame.locator('#newNoteBtn'))
  await shFrame.locator('#noteTitle').fill('第一卷·山居')
  await shFrame.locator('#noteBody').fill(origNote1Body)
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()

  // R-2: a refresh still on its way neither drops the new draft nor puts its words into the note opened before.
  let refreshReached, releaseRefresh
  const reached = new Promise(done => { refreshReached = done })
  socketGate = (message, pass) => {
    if (releaseRefresh || !message.toString().includes('manuscripts')) return pass()
    releaseRefresh = pass
    refreshReached()
  }
  await shFrame.locator('body').evaluate(() =>
    window.dispatchEvent(new CustomEvent('longe:workspace', { detail: { legacyMigration: { migrated: true } } })))
  await Promise.race([reached, page.waitForTimeout(20000).then(() => assert.fail('the refresh was never sent'))])
  await press(page, shFrame.locator('#newNoteBtn'))
  socketGate = null
  releaseRefresh()
  await page.waitForTimeout(800)
  assert.equal(await shFrame.locator('#noteTitle').inputValue(), '新笔记')
  await shFrame.locator('#noteTitle').fill('第二卷·茶录')
  await shFrame.locator('#noteBody').fill('第二卷人写正文：松风煎茶。')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()

  // D-130 / R-4, R-16. Copying a locked notebook must not make its contents public.
  await press(page, shFrame.locator('#bookSensitivityBtn'))
  await shFrame.locator('#bookSensitivityBtn[aria-pressed="true"]').waitFor()
  await press(page, shFrame.locator('#copyBookToManuscriptBtn'))
  await shFrame.locator('#msIdTag').waitFor({ state: 'visible' })
  const msId = (await shFrame.locator('#msIdTag').innerText()).trim()
  assert.ok(msId.startsWith('ms_'))
  const vol1Id = (await shFrame.locator('#volumeIdTag').innerText()).trim()
  assert.ok(vol1Id.startsWith('vol_'))
  const manuscriptLock = shFrame.locator('#msSensitivityBtn')
  assert.equal(readDiskJson(msId + '.json').sensitivity, 'secret')
  assert.equal(await manuscriptLock.getAttribute('aria-pressed'), 'true')
  await press(page, shFrame.locator('#tabBooks'))
  await shFrame.locator('#bookSensitivityBtn[aria-pressed="true"]').waitFor()
  await press(page, shFrame.locator('#tabManuscripts'))
  await shFrame.locator('#volumeIdTag').waitFor()
  assert.equal(await manuscriptLock.getAttribute('aria-pressed'), 'true')
  await press(page, manuscriptLock)
  await shFrame.locator('#msSensitivityBtn[aria-pressed="false"]').waitFor()
  assert.equal(readDiskJson(bookId + '.json').sensitivity, 'secret', 'unlocking the copy leaves the source locked')

  // Verify provenance-by-operation notice & zero-network/zero-model guard notice are visible!
  await shFrame.locator('#provenanceNotice').getByText('来源按操作记').waitFor()
  await shFrame.locator('.guardNote').getByText('打开笔记或书稿不会自动启动模型任务，也不会联网').waitFor()

  // Edit manuscript title, author, summary, coverColor, and save!
  await shFrame.locator('#msTitleInput').fill('山居新编书稿')
  await shFrame.locator('#msAuthorInput').fill('山人')
  await shFrame.locator('#msSummaryInput').fill('从笔记本整理出的独立书稿副本。')
  await press(page, shFrame.locator('#msCoverPicker button[data-color="zhusha"]'))
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()

  // Verify original notebook on disk & in UI is 100% verbatim unchanged!
  const origBookDisk = readDiskJson(`${bookId}.json`)
  assert.equal(origBookDisk.name, '原古籍笔记本')
  assert.equal(origBookDisk.notes[0].body, origNote1Body)
  assert.equal(origBookDisk.notes[1].body, '第二卷人写正文：松风煎茶。')

  // Verify opening & editing the manuscript caused ZERO model calls and ZERO external network requests!
  assert.equal(mockModel.getRequestCount(), 0)
  assert.deepEqual(outside, [])

  // Capture light screenshot of manuscript editor.
  await page.screenshot({ path: join(report, 'manuscript-editor-light.png') })

  // 2. Open Workbench, wire loopback model, authorize READ & WRITE on the manuscript `msId`.
  await page.locator('#navApps button', { hasText: 'Agent 工作台' }).or(page.locator('#backToHome')).first().click().catch(() => {})
  if (!await page.locator(`#surface .appPane[data-key="${wbKey}"]`).isVisible().catch(() => false)) {
    await page.locator('#barBrand').click().catch(() => {})
    await page.locator(`#list article[data-key="${wbKey}"]`).getByRole('button', { name: '打开', exact: true }).click()
  }
  const desk = appFrame(page)
  await desk.locator('#input').waitFor()

  await press(page, desk.locator('#model'))
  await btn(models(page), '添加模型提供方').or(btn(models(page), '管理模型提供方')).click()
  const view = centre(page)
  await btn(view, '添加提供方').first().click()
  await btn(uiSheet(page), '没找到？添加自定义').click()
  await uiSheet(page).getByLabel('显示名称').fill('书稿回环模型')
  await uiSheet(page).getByLabel('服务地址').fill(mockModel.baseURL)
  await btn(uiSheet(page), '添加').click()
  await view.getByRole('heading', { name: '书稿回环模型' }).waitFor()
  await btn(view, '编辑连接').click()
  await btn(uiSheet(page), '高级设置（JSON）').click()
  await uiSheet(page).getByLabel('高级设置').fill(JSON.stringify({
    kind: 'openai-compatible', api: 'openai-completions', baseURL: mockModel.baseURL,
    displayName: '书稿回环模型', models: [{ id: 'ms-echo', name: '书稿测试模型', contextWindow: 131072, maxTokens: 8192 }]
  }))
  await btn(uiSheet(page), '保存').click()
  await view.getByRole('switch', { name: '在选择器里显示 书稿测试模型' }).waitFor()
  if (await page.locator('#settingsBack').isVisible()) await page.locator('#settingsBack').click()
  else await btn(view, '关闭模型提供方').click()
  await view.waitFor({ state: 'hidden' })
  await press(page, desk.locator('#model'))
  await models(page).locator('.mpRow').filter({ hasText: '书稿测试模型' }).waitFor()
  await page.waitForTimeout(300)
  await models(page).locator('.mpRow').filter({ hasText: '书稿测试模型' }).click()
  await models(page).waitFor({ state: 'hidden' })

  async function sendMessage(text) {
    const beforeReplies = await desk.locator('#record > [data-kind="answer"], #record > [data-kind="failed"]').count()
    await desk.locator('#input').fill(text)
    await desk.locator('#send:enabled').waitFor()
    await press(page, desk.locator('#send'))
    for (let i = 0; i < 300; i++) {
      const nowReplies = await desk.locator('#record > [data-kind="answer"], #record > [data-kind="failed"]').count()
      const stopHidden = await desk.locator('#stop').isHidden()
      if (nowReplies > beforeReplies && stopHidden) return
      await page.waitForTimeout(100)
    }
    assert.fail('Turn did not settle for: ' + text)
  }

  // D-130, R-67. Exercise the actual Host / worker boundary before any manual grant.
  const app = 'ai.longe.shiye'
  const scope = { app, containerId: msId }
  mockModel.plan.nextTools = [
    { name: 'list_app_containers', args: { app } },
    { name: 'read_app_container', args: scope },
    { name: 'search_app_container', args: { ...scope, query: '春山' } },
    { name: 'read_app_item', args: { ...scope, itemId: vol1Id, start: 0, end: 12 } }
  ]
  let bundled = []
  mockModel.plan.reply = messages => {
    bundled = messages.map(m => JSON.parse(m.content))
    return '春山出现在第一卷。'
  }
  await sendMessage('我在拾页写的山居新编里哪一卷提到了春山？')
  assert.equal(bundled.length, 4)
  assert.ok(bundled[0].containers.some(c => c.id === msId))
  assert.ok(bundled[1].items.some(i => i.id === vol1Id))
  assert.ok(bundled[2].hits.some(h => h.itemId === vol1Id))
  assert.equal(bundled[3].itemId, vol1Id)
  assert.match(bundled[3].body, /春山/)

  // Grant read-only on manuscript to fetch volume digest via Agent.
  await press(page, desk.locator('#add'))
  await press(page, desk.getByText('授权外部资料…', { exact: true }))
  const rgSheet = ownerDialog(page)
  await rgSheet.locator(`input[value="${msId}"]`).waitFor()
  await rgSheet.locator(`input[value="${msId}"]`).check()
  await btn(rgSheet, '授权只读一次').click()
  await rgSheet.waitFor({ state: 'hidden' })

  let volDigest = ''
  mockModel.plan.nextTools = [{ name: 'read_resource', args: { resourceId: msId, action: 'read' } }]
  mockModel.plan.reply = toolMsgs => {
    try {
      const parsed = JSON.parse(toolMsgs[0]?.content || '{}')
      const item = (parsed.items || []).find(it => it.id === vol1Id)
      if (item?.digest) volDigest = item.digest
    } catch { /* ignore */ }
    return '已读取书稿第一卷。'
  }
  await sendMessage('读一下山居新编书稿')
  assert.ok(volDigest.length > 0, 'Expected real volume digest from read_resource')

  // Grant write authorization on manuscript `msId`.
  await press(page, desk.locator('#add'))
  await press(page, desk.getByText('授权外部资料写入…', { exact: true }))
  const wgSheet = ownerDialog(page)
  await wgSheet.locator(`input[value="${msId}"]`).waitFor()
  await wgSheet.locator(`input[value="${msId}"]`).check()
  await btn(wgSheet, '授权单本写入提议').click()
  await wgSheet.waitFor({ state: 'hidden' })

  // 3. Agent makes TWO propose_resource_write calls to Volume 1 in ONE turn -> merged into ONE diff card!
  const spot1Body = '第一段人写正文经模型润色：春山多胜事，清风入竹林。\n\n第二段人写正文：赏玩夜忘归。'
  const spot2Append = '第一段人写正文：春山多胜事。\n\n第二段人写正文：赏玩夜忘归。\n\n第三段模型补写：掬水月在手，弄花香满衣。'
  mockModel.plan.nextTools = [
    { name: 'propose_resource_write', args: { containerId: msId, mode: 'update', itemId: vol1Id, expectedDigest: volDigest, title: '第一卷·山居', body: spot1Body } },
    { name: 'propose_resource_write', args: { containerId: msId, mode: 'update', itemId: vol1Id, expectedDigest: volDigest, title: '第一卷·山居', body: spot2Append } }
  ]
  mockModel.plan.reply = '已把第一卷的两处修改合并提交成一张差异卡。'
  await sendMessage('把第一卷第一段润色并补写第三段')

  // Assert ONLY ONE card rendered, showing merged 2 proposals, and disk is STILL untouched!
  await desk.locator('.rwCard').first().waitFor({ state: 'visible' })
  assert.equal(await desk.locator('.rwCard').count(), 1)
  assert.ok((await desk.locator('.rwCard').first().innerText()).includes('已合并 2 次提议'))
  assert.equal(readDiskJson(`${msId}.json`).volumes[0].paragraphs.length, 2)

  // Open trusted diff card and REJECT -> disk text and provenance remain 100% untouched!
  await press(page, desk.locator('.rwCard').first().locator('.rwOpenBtn'))
  const diffReject = ownerDialog(page)
  await diffReject.getByText('已合并本卷 2 次提议').waitFor()
  await btn(diffReject, '拒绝').click()
  await diffReject.waitFor({ state: 'hidden' })
  assert.equal(readDiskJson(`${msId}.json`).volumes[0].paragraphs.length, 2)
  assert.deepEqual(readDiskJson(`${msId}.json`).volumes[0].paragraphs.map(p => p.provenance), ['human', 'human'])

  // 4. Propose again and ACCEPT -> Volume 1 gets paragraph 1 = model_edited, paragraph 2 = human, paragraph 3 = model!
  mockModel.plan.nextTools = [
    { name: 'propose_resource_write', args: { containerId: msId, mode: 'update', itemId: vol1Id, expectedDigest: volDigest, title: '第一卷·山居', body: spot1Body } },
    { name: 'propose_resource_write', args: { containerId: msId, mode: 'update', itemId: vol1Id, expectedDigest: volDigest, title: '第一卷·山居', body: spot2Append } }
  ]
  mockModel.plan.reply = '再次合并提交，请接受。'
  await sendMessage('再提一次差异卡我来接受')
  const card2 = desk.locator('.rwCard').nth(1)
  await card2.waitFor({ state: 'visible' })
  await press(page, card2.locator('.rwOpenBtn'))
  const diffAccept = ownerDialog(page)
  await diffAccept.getByText('已合并本卷 2 次提议').waitFor()
  await btn(diffAccept, '接受并写入').click()
  await diffAccept.waitFor({ state: 'hidden' })
  await card2.locator('.rwState-applied').waitFor()

  // 5. Switch back to Shiye -> verify live provenance badges, 1-char user edit -> model_edited, split -> both non-human, merge -> non-human!
  await page.locator('#barBrand').click().catch(() => {})
  const shOpenBtn = page.locator(`#list article[data-key="${shiyeKey}"]`).getByRole('button', { name: '打开', exact: true })
  if (await shOpenBtn.isVisible().catch(() => false)) await shOpenBtn.click()
  else await page.locator('#navApps button', { hasText: '拾页笔记' }).first().click()
  const shFrame2 = appFrame(page)
  await shFrame2.locator('#paragraphList .paraCard').nth(2).waitFor({ timeout: 15000 })

  const cardsBeforeEdit = shFrame2.locator('#paragraphList .paraCard')
  assert.equal(await cardsBeforeEdit.count(), 3)
  assert.equal(await cardsBeforeEdit.nth(0).getAttribute('data-provenance'), 'model_edited')
  assert.equal(await cardsBeforeEdit.nth(1).getAttribute('data-provenance'), 'human')
  assert.equal(await cardsBeforeEdit.nth(2).getAttribute('data-provenance'), 'model')
  assert.equal((await cardsBeforeEdit.nth(2).locator('.provBadge').innerText()).trim(), '模型写')

  // User edits 1 character in Paragraph 3 (model) -> immediately becomes model_edited & persists after save!
  const p3Textarea = cardsBeforeEdit.nth(2).locator('.paraInput')
  await p3Textarea.fill('第三段模型补写：掬水月在手，弄花香满衣！')
  assert.equal(await cardsBeforeEdit.nth(2).getAttribute('data-provenance'), 'model_edited')
  await press(page, shFrame2.locator('#saveBtn'))
  await shFrame2.locator('#status').getByText('已保存').waitFor()
  assert.equal(readDiskJson(`${msId}.json`).volumes[0].paragraphs[2].provenance, 'model_edited')

  // Split Paragraph 3 (model_edited) into 2 paragraphs -> BOTH are model_edited (neither is human)!
  await press(page, shFrame2.locator('#paragraphList .paraCard').nth(2).locator('.paraSplitBtn'))
  assert.equal(await shFrame2.locator('#paragraphList .paraCard').count(), 4)
  assert.equal(await shFrame2.locator('#paragraphList .paraCard').nth(2).getAttribute('data-provenance'), 'model_edited')
  assert.equal(await shFrame2.locator('#paragraphList .paraCard').nth(3).getAttribute('data-provenance'), 'model_edited')
  await press(page, shFrame2.locator('#saveBtn'))
  await shFrame2.locator('#status').getByText('已保存').waitFor()
  const diskAfterSplit = readDiskJson(`${msId}.json`).volumes[0].paragraphs
  assert.equal(diskAfterSplit.length, 4)
  assert.notEqual(diskAfterSplit[2].provenance, 'human')
  assert.notEqual(diskAfterSplit[3].provenance, 'human')
  assert.equal(diskAfterSplit[2].provenance, 'model_edited')
  assert.equal(diskAfterSplit[3].provenance, 'model_edited')

  // Merge Paragraph 2 (human) with Paragraph 3 (model_edited) -> result is model_edited (NOT human)!
  await press(page, shFrame2.locator('#paragraphList .paraCard').nth(1).locator('.paraMergeBtn'))
  assert.equal(await shFrame2.locator('#paragraphList .paraCard').count(), 3)
  assert.equal(await shFrame2.locator('#paragraphList .paraCard').nth(1).getAttribute('data-provenance'), 'model_edited')
  await press(page, shFrame2.locator('#saveBtn'))
  await shFrame2.locator('#status').getByText('已保存').waitFor()
  const diskAfterMerge = readDiskJson(`${msId}.json`).volumes[0].paragraphs
  assert.equal(diskAfterMerge[1].provenance, 'model_edited')

  // Typing that goes on during a save is kept and stays unsaved, with the caret where it was.
  const box = n => shFrame2.locator('#paragraphList .paraCard').nth(n).locator('.paraInput')
  const holdSave = () => {
    let entered
    const reached = new Promise(resolve => { entered = resolve })
    const waiting = []
    socketGate = (message, send) => {
      if (!String(message).includes('"saveVolume"')) return send()
      waiting.push(send)
      entered()
    }
    return { reached, release: () => { socketGate = null; for (const send of waiting) send() } }
  }
  const saveNow = async () => {
    await press(page, shFrame2.locator('#saveBtn'))
    await shFrame2.locator('#status').getByText('已保存').waitFor()
  }
  await box(0).fill('甲段。\n\n乙段。')
  const held = holdSave()
  await press(page, shFrame2.locator('#saveBtn'))
  await Promise.race([held.reached, page.waitForTimeout(20000).then(() => assert.fail('the save was never sent'))])
  await box(2).click()
  await page.keyboard.press('End')
  await page.keyboard.type('存时续写')
  held.release()
  await shFrame2.locator('#paragraphList .paraCard').nth(3).waitFor()
  await shFrame2.locator('#status').getByText('有修改未保存').waitFor()
  assert.equal(await shFrame2.locator('#paragraphList .paraCard').count(), 4, 'a blank line splits the saved paragraph')
  assert.ok((await box(3).inputValue()).endsWith('存时续写'))
  await page.keyboard.type('，再续')
  assert.ok((await box(3).inputValue()).endsWith('存时续写，再续'), 'the caret stays after what was typed')
  await saveNow()
  const typedDisk = readDiskJson(`${msId}.json`).volumes[0].paragraphs
  assert.deepEqual(typedDisk.slice(0, 2).map(p => p.text), ['甲段。', '乙段。'])
  assert.ok(typedDisk[3].text.endsWith('存时续写，再续'))
  assert.ok(typedDisk.every(p => p.provenance === 'model_edited'))

  // The volume changes elsewhere: nothing is written over, and saving again keeps the text on screen as a new volume.
  const msFile = findFile(env.LONGE_DEV_HOME, `${msId}.json`)
  const elsewhere = JSON.parse(readFileSync(msFile, 'utf8'))
  elsewhere.volumes[0].paragraphs[0].text = '别处改过的甲段。'
  writeFileSync(msFile, JSON.stringify(elsewhere))
  await box(1).fill('我这边改的乙段。')
  await press(page, shFrame2.locator('#saveBtn'))
  await shFrame2.locator('#status').getByText('两份都留').waitFor()
  assert.equal(readDiskJson(`${msId}.json`).volumes[0].paragraphs[1].text, '乙段。')
  await page.screenshot({ path: join(report, 'manuscript-conflict-light.png') })
  const volumesBefore = elsewhere.volumes.length
  await saveNow()
  const kept = readDiskJson(`${msId}.json`).volumes
  assert.equal(kept.length, volumesBefore + 1)
  assert.equal(kept[0].paragraphs[0].text, '别处改过的甲段。')
  assert.equal(kept.at(-1).paragraphs[1].text, '我这边改的乙段。')
  assert.ok(kept.at(-1).paragraphs.every(p => p.provenance === 'model_edited'), 'kept text does not turn into human writing')

  // Deleting a volume takes a second press.
  const deleteVolume = shFrame2.locator('#deleteVolumeBtn')
  await press(page, deleteVolume)
  await deleteVolume.getByText('再点一次').waitFor()
  assert.equal(readDiskJson(`${msId}.json`).volumes.length, volumesBefore + 1)
  await press(page, deleteVolume)
  await shFrame2.locator('#status').getByText('已删除分卷').waitFor()
  assert.equal(readDiskJson(`${msId}.json`).volumes.length, volumesBefore)

  // Dark mode screenshot!
  await page.locator('#arrange').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator('#themeDark').click()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  await page.waitForTimeout(200)
  await page.screenshot({ path: join(report, 'manuscript-editor-dark.png') })

  assert.deepEqual(outside, [], 'No unexpected external network calls')
  assert.deepEqual(errors, [], 'Zero uncaught browser page errors')
})
