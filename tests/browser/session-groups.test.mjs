// D-106 / F-14 / S-91..S-94 (#261).
// Real-Host + real-Chromium E2E acceptance for Session Groups & Custom Session Tags:
// - Zero interference on untouched profiles;
// - Custom tags (first-time suggestions, Settings -> General CRUD/reorder/search);
// - Multi-select grouping, anchoredWorkspace placement, collapsed preferred-tag direct open (D-96);
// - Top sibling switcher bar (#groupBar) across 1024x768 light/dark, 702x587 compact & detached window;
// - Bidirectional @ cross-quoting within same live group (unbound <-> bound project) + cross-project denial;
// - Pending group intent (+ in group), blank-session non-bleed across groups, first-submit promotion;
// - Search & tag filter auto-expand, disband + restoreGroup undo, archiveGroup busy refusal & exact undo;
// - Restart persistence (organization-v1.json + shell-rail-groups-v1.json, shell-rail-v1.json untouched);
// - Concurrent two-window STALE & corrupt organization-v1.json read-only degradation.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { createServer } from 'node:http'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { until } from './apps-harness.mjs'

const report = join(root, 'artifacts/verification')
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/usr/bin/google-chrome',
  '/usr/bin/google-chrome-stable', '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(p => p && existsSync(p))

const app = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const models = page => page.locator('dialog.modelPicker[open]')
const centre = page => page.locator('#settingsPage:not([hidden]) .modelCentre.embedded, dialog.modelCentre[open]')
const sheet = page => page.locator('dialog.uiDialog[open]').last()
const ownerDialog = page => page.locator('dialog.ownerSheet[open]')
const button = (scope, name) => scope.getByRole('button', { name, exact: true })
const shot = (page, name) => page.screenshot({ path: join(report, 'session-groups-' + name + '.png') })

async function loopbackModel(t) {
  const held = new Set()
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
      const last = String(payload.messages?.at(-1)?.content || '')
      res.writeHead(200, { 'content-type': 'text/event-stream' })
      const part = value => res.write('data: ' + JSON.stringify(value) + '\n\n')
      part({ choices: [{ index: 0, delta: { content: '已收到：' + last.slice(0, 24) } }] })
      const finish = () => {
        held.delete(finish)
        part({ choices: [{ index: 0, delta: {}, finish_reason: 'stop' }], usage: { prompt_tokens: 16, completion_tokens: 8 } })
        res.end('data: [DONE]\n\n')
      }
      if (last.includes('慢')) held.add(finish)
      else finish()
    })
  })
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  t.after(() => new Promise(resolve => { server.closeAllConnections(); server.close(resolve) }))
  const baseURL = `http://127.0.0.1:${server.address().port}/v1`
  return {
    release() { for (const fn of [...held]) fn() },
    waiting: () => held.size,
    async connect(page) {
      const desk = app(page), view = centre(page)
      await desk.locator('#model').click()
      await button(models(page), '添加模型提供方').or(button(models(page), '管理模型提供方')).click()
      await button(view, '添加提供方').first().click()
      await button(sheet(page), '没找到？添加自定义').click()
      await sheet(page).getByLabel('显示名称').fill('回环')
      await sheet(page).getByLabel('服务地址').fill(baseURL)
      await button(sheet(page), '添加').click()
      await view.getByRole('heading', { name: '回环' }).waitFor()
      await button(view, '编辑连接').click()
      await button(sheet(page), '高级设置（JSON）').click()
      await sheet(page).getByLabel('高级设置').fill(JSON.stringify({
        kind: 'openai-compatible',
        api: 'openai-completions',
        baseURL,
        displayName: '回环',
        models: [{ id: 'echo', name: '回环模型', contextWindow: 131072, maxTokens: 8192 }]
      }))
      await button(sheet(page), '保存').click()
      await view.getByRole('switch', { name: '在选择器里显示 回环模型' }).waitFor()
      if (await page.locator('#settingsBack').isVisible()) await page.locator('#settingsBack').click()
      else await button(view, '关闭模型提供方').click()
      await view.waitFor({ state: 'hidden' })
      await desk.locator('#model:enabled').waitFor()
    }
  }
}

async function startHost(t, size = { width: 1024, height: 768 }) {
  assert.ok(chrome, 'A local Chrome installation is required')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-sg-'))
  const home = join(dir, 'home')
  const ticket = join(dir, 'ticket')
  const projA = join(dir, 'project-alpha')
  const projB = join(dir, 'project-beta')
  mkdirSync(projA, { recursive: true })
  mkdirSync(projB, { recursive: true })
  writeFileSync(join(projA, 'README.md'), '# Alpha\n')
  writeFileSync(join(projB, 'README.md'), '# Beta\n')
  const opener = join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open')
  writeFileSync(opener, '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener, 0o700)
  const env = { ...process.env, LONGE_DEV_HOME: home, LONGE_DEV_PREBUILT: '1', LONGE_TEST_FILE: ticket, PATH: dir + ':' + process.env.PATH }
  function run(...args) {
    const proc = spawnSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8', timeout: 55000 })
    assert.equal(proc.status, 0, 'Local launcher failed: ' + proc.stdout.slice(0, 300) + proc.stderr.slice(0, 300))
    return JSON.parse(proc.stdout).result
  }
  const browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const context = await browser.newContext({ locale: 'zh-CN', viewport: size, acceptDownloads: true })
  context.setDefaultTimeout(20000)
  const outside = [], errors = []
  let origin = '', running = false
  await context.route('**/*', route => {
    const url = new URL(route.request().url())
    if (url.origin === origin) return route.continue()
    outside.push(url.protocol)
    return route.abort()
  })
  context.on('page', p => p.on('pageerror', e => errors.push(e.name + ': ' + e.message.slice(0, 140))))
  const down = () => { if (running) run('bash', 'build/local.sh', 'down'); running = false }
  async function launch() {
    origin = run('./desktop/Longe.command').origin
    running = true
    const url = readFileSync(ticket, 'utf8')
    unlinkSync(ticket)
    const page = await context.newPage()
    await page.goto(url)
    await page.locator('#layout:not([hidden])').waitFor()
    const desk = app(page)
    await desk.locator('#input').waitFor()
    await page.locator('#newSession').waitFor()
    return page
  }
  t.after(async () => {
    try {
      if (!t.passed) for (const p of context.pages().slice(0, 2)) await shot(p, 'failure').catch(() => {})
      await browser.close()
    } finally { down(); rmSync(dir, { recursive: true, force: true }) }
  })
  return { launch, down, home, projA, projB, context, errors, outside, getOrigin: () => origin }
}

async function secondWindow(host, page) {
  const other = await host.context.newPage()
  await other.goto(host.getOrigin() + '/apps')
  await other.evaluate(tok => sessionStorage.setItem('longe:session', tok), await page.evaluate(() => sessionStorage.getItem('longe:session')))
  await other.goto(host.getOrigin() + '/apps?home')
  await other.locator('#layout:not([hidden])').waitFor()
  await app(other).locator('#input').waitFor()
  return other
}

async function selectLoopbackModel(page) {
  const desk = app(page)
  await desk.locator('#model:enabled').click()
  await models(page).locator('.mpRow').filter({ hasText: '回环模型' }).waitFor()
  await page.waitForTimeout(260)
  await models(page).locator('.mpRow').filter({ hasText: '回环模型' }).click()
  await models(page).waitFor({ state: 'hidden' })
}

async function bindProject(page, folderPath) {
  const desk = app(page)
  await desk.locator('#chooseProject:enabled').click()
  await desk.locator('#menu:popover-open').getByRole('menuitem', { name: '添加项目…' }).click()
  const dlg = ownerDialog(page)
  await dlg.waitFor()
  await dlg.locator('input').first().fill(folderPath)
  await button(dlg, '添加项目').click()
  await dlg.waitFor({ state: 'hidden' })
}

async function sendAndFinish(page, text, { waitDone = true } = {}) {
  const desk = app(page)
  await desk.locator('#input').fill(text)
  await desk.locator('#send:enabled').click()
  if (waitDone) {
    await desk.locator('#record .answer').filter({ hasText: '已收到：' }).last().waitFor()
    // Send stays in view while a turn runs, because a running turn can be steered. Stop is what goes away.
    await desk.locator('#stop').waitFor({ state: 'hidden' })
  }
}

async function setTheme(page, dark) {
  await page.locator('#arrange').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator(dark ? '#themeDark' : '#themeLight').click()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  const surface = app(page).locator('html[data-theme="' + (dark ? 'dark' : 'light') + '"]')
  await surface.waitFor()
  // Both documents toggle independently. Wait for the actual CSS transitions, even
  // with reduced motion, without masking a transient frame with a fixed sleep.
  for (const doc of [page.locator('html'), surface]) {
    await doc.evaluate(async el => {
      const next = () => new Promise(resolve => requestAnimationFrame(resolve))
      await next()
      const transitions = el.ownerDocument.getAnimations().filter(a => a instanceof CSSTransition)
      await Promise.allSettled(transitions.map(t => t.finished))
      await next()
    })
  }
}

function findOrgFile(home) {
  const store = join(home, 'workbench-sessions-v1')
  return join(store, 'organization-v1.json')
}

test('S-91 S-92 / D-106 groups, custom tags, preferred target, top bar, @ cross-quoting, pending intent & detached window', { timeout: 240000 }, async t => {
  const model = await loopbackModel(t)
  const host = await startHost(t, { width: 1024, height: 768 })
  let page = await host.launch()
  let desk = app(page)
  await model.connect(page)

  // Zero interference on untouched profile
  assert.equal(await desk.locator('#groupBar').isVisible(), false)
  assert.equal(await page.locator('#projects .sessionGroup').count(), 0)
  assert.equal(await page.locator('#projects .navOrgNotice').isVisible(), false)

  // 1. Create unbound session A ("设计方案")
  await selectLoopbackModel(page)
  await sendAndFinish(page, '设计阶段方案要点：采用会话组与自定义标签两层结构')
  const rowA = page.locator('#projects .session').filter({ hasText: '设计阶段方案要点' }).first()
  await rowA.waitFor()
  const sidA = await rowA.getAttribute('data-session')

  // 2. Create project-alpha session B ("实现引擎")
  await page.locator('#newSession').click()
  await desk.locator('#chooseProject:enabled').waitFor()
  await bindProject(page, host.projA)
  await selectLoopbackModel(page)
  await sendAndFinish(page, '项目A实现任务：完成会话组引擎与顶栏切换条')
  const rowB = page.locator('#projects .session').filter({ hasText: '项目A实现任务' }).first()
  await rowB.waitFor()
  const sidB = await rowB.getAttribute('data-session')

  // 3. Create project-beta session C (separate project, must never mix or @-quote across projects)
  await page.locator('#newSession').click()
  await desk.locator('#chooseProject:enabled').waitFor()
  await bindProject(page, host.projB)
  await selectLoopbackModel(page)
  await sendAndFinish(page, '项目B无关任务：完全隔离的独立仓库')
  const rowC = page.locator('#projects .session').filter({ hasText: '项目B无关任务' }).first()
  await rowC.waitFor()

  // 4. First-time empty tag dialog shows 4 suggestion chips; create 「设计」 for session A
  await rowA.click()
  await desk.locator('#title').filter({ hasText: '设计阶段方案要点' }).waitFor({ state: 'attached' })
  await desk.locator('#input:focus').waitFor()
  await desk.locator('#more').click()
  await desk.locator('#menu:popover-open').getByRole('menuitem', { name: '管理标签…' }).click()
  const orgDlg = desk.locator('#organizer[open]')
  await orgDlg.waitFor()
  for (const w of ['设计', '实现', 'Review', '验证']) {
    await orgDlg.getByRole('button', { name: '+ ' + w, exact: true }).waitFor()
  }
  await orgDlg.getByRole('button', { name: '+ 设计', exact: true }).click()
  // S-91. Creating a tag and assigning it have distinct receipts. Saving before
  // the create call returns would submit the empty selection from the first paint.
  await orgDlg.getByRole('button', { name: '设计', exact: true, pressed: true }).waitFor()
  await button(orgDlg, '保存').click()
  await orgDlg.waitFor({ state: 'hidden' })
  await rowA.locator('.sessionTag').filter({ hasText: '设计' }).waitFor()

  // 5. Full-screen Settings -> General -> 「会话标签」: search jump, create, rename, reorder
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator('#settingsSearch').fill('标签')
  await page.locator('#settingsSearchResults').getByText('会话标签管理').click()
  await page.locator('#newSessionTagInput').waitFor()
  await page.locator('#settingsPage').getByText('已用于 1 条会话').waitFor()
  await page.locator('#newSessionTagInput').fill('实现')
  await page.locator('#addSessionTagBtn').click()
  await page.locator('#settingsPage .spTagRow').filter({ hasText: '实现' }).waitFor()
  await page.locator('#newSessionTagInput').fill('Review')
  await page.locator('#addSessionTagBtn').click()
  const reviewRow = page.locator('#settingsPage .spTagRow').filter({ hasText: 'Review' })
  await reviewRow.waitFor()
  await button(reviewRow, '重命名').click()
  const editBox = page.locator('#settingsPage .spTagEditBar input')
  await editBox.fill('复核')
  await editBox.press('Enter')
  await page.locator('#settingsPage .spTagRow').filter({ hasText: '复核' }).waitFor()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })

  // 6. Tag session B with 「实现」. Wait for the D-96 keyboard hand-off so it cannot
  // dismiss the menu while we are choosing an operation for this conversation.
  await rowB.click()
  await desk.locator('#title').filter({ hasText: '项目A实现任务' }).waitFor({ state: 'attached' })
  await desk.locator('#input:focus').waitFor()
  await desk.locator('#more').click()
  await desk.locator('#menu:popover-open').getByRole('menuitem', { name: '管理标签…' }).click()
  await orgDlg.waitFor()
  await orgDlg.getByRole('button', { name: '实现', exact: true }).click()
  await orgDlg.getByRole('button', { name: '实现', exact: true, pressed: true }).waitFor()
  await button(orgDlg, '保存').click()
  await orgDlg.waitFor({ state: 'hidden' })
  await rowB.locator('.sessionTag').filter({ hasText: '实现' }).waitFor()

  // 7. Multi-select A & B -> 「聚成一组…」 with preferred tag 「实现」
  await page.locator('#projects button[aria-label="多选会话"]').click()
  await page.locator(`#projects .session[data-session="${sidA}"]`).click()
  await page.locator(`#projects .session[data-session="${sidB}"]`).click()
  await page.locator('#projects .navBatch').getByRole('button', { name: '操作', exact: true }).click()
  await page.locator('#projectMenu:popover-open').getByRole('menuitem', { name: '聚成一组…' }).click()
  await orgDlg.waitFor()
  await orgDlg.locator('input').fill('工作台重构')
  await orgDlg.locator('select').selectOption({ label: '实现' })
  await button(orgDlg, '创建会话组').click()
  await orgDlg.waitFor({ state: 'hidden' })

  // Group renders in left rail with preferred tag badge and top sibling switcher bar appears
  const sgHead = page.locator('#projects .sessionGroupHead').filter({ hasText: '工作台重构' })
  await sgHead.waitFor()
  await sgHead.locator('.sgPrefTag').filter({ hasText: '实现' }).waitFor()
  await desk.locator('#groupBar').waitFor()
  assert.equal(await desk.locator('#groupBar .gbPill').count(), 2)
  await shot(page, '1024-light')

  // Dark theme visual verification
  await setTheme(page, true)
  await shot(page, '1024-dark')
  await setTheme(page, false)

  // Compact 702x587 visual verification
  await page.setViewportSize({ width: 702, height: 587 })
  await page.emulateMedia({ reducedMotion: 'reduce' })
  for (const dark of [false, true]) {
    await setTheme(page, dark)
    await desk.locator('#groupBar').waitFor()
    const dimensions = await desk.locator('#groupBar').evaluate(el => ({
      width: el.getBoundingClientRect().right, window: document.documentElement.clientWidth,
      height: el.getBoundingClientRect().height
    }))
    assert.ok(dimensions.width <= dimensions.window + 1 && dimensions.height > 0, JSON.stringify(dimensions))
    const gap = await desk.locator('#reading').evaluate(el => el.scrollHeight - el.clientHeight - el.scrollTop)
    assert.ok(gap < 2, 'the latest reply stays above the composer after resizing, gap=' + gap)
    await shot(page, dark ? '702-dark' : '702-light')
  }
  const reading = desk.locator('#reading')
  await reading.evaluate(async el => {
    el.scrollTop = 0
    await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
  })
  await page.setViewportSize({ width: 702, height: 557 })
  const stayed = await reading.evaluate(async el => {
    await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
    return el.scrollTop
  })
  assert.equal(stayed, 0, 'do not steal the reading position after someone scrolls up')
  await setTheme(page, false)
  await page.setViewportSize({ width: 1024, height: 768 })

  // 8. Collapse group -> switch to unrelated session C -> click collapsed group row -> lands directly on preferred target B!
  await sgHead.locator('.sgToggle').click()
  await page.locator('#projects .sessionGroup.collapsed').waitFor()
  await rowC.click()
  await desk.locator('#groupBar').waitFor({ state: 'hidden' })
  await sgHead.locator('.sgMain').click()
  await desk.locator('#groupBar').waitFor()
  await desk.locator(`#groupBar .gbPill[data-session="${sidB}"][aria-current="page"]`).waitFor()

  // 9. Bidirectional @ cross-quoting within same live group (project B -> unbound A, and unbound A -> project B)
  await desk.locator('#input').fill('@')
  const sugg = desk.locator('#suggestions')
  await sugg.waitFor()
  // The first actual keyboard choice must be the sibling before files and the note namespace.
  const firstConvOpt = sugg.locator('[role="option"]').first()
  await sugg.locator('[role="option"]').filter({ hasText: '@note:' }).waitFor()
  const firstText = await firstConvOpt.innerText()
  assert.match(firstText, /设计阶段方案要点/)
  assert.match(firstText, /同组/)
  assert.match(firstText, /未绑定项目/)
  assert.doesNotMatch(await sugg.innerText(), /项目B无关任务/)
  await desk.locator('#input').press('Enter')
  await orgDlg.waitFor()
  assert.match(await orgDlg.innerText(), /回环/)
  assert.match(await orgDlg.innerText(), /未绑定项目/)
  await orgDlg.locator('.excerpt summary').first().click()
  await orgDlg.locator('.excerpt button').first().click()
  await orgDlg.waitFor({ state: 'hidden' })
  assert.match(await desk.locator('#input').inputValue(), /引用《设计阶段方案要点/)
  await desk.locator('#input').fill('')

  // Switch via top switcher bar to unbound session A and @-quote bound session B
  await desk.locator(`#groupBar .gbPill[data-session="${sidA}"]`).click()
  await desk.locator(`#groupBar .gbPill[data-session="${sidA}"][aria-current="page"]`).waitFor()
  await desk.locator('#input').fill('@')
  await sugg.waitFor()
  assert.match(await sugg.locator('[role="option"]').first().innerText(), /项目A实现任务/)
  await sugg.locator('[role="option"]').first().click()
  await orgDlg.waitFor()
  await orgDlg.locator('.excerpt summary').first().click()
  await orgDlg.locator('.excerpt button').first().click()
  await orgDlg.waitFor({ state: 'hidden' })
  assert.match(await desk.locator('#input').inputValue(), /引用《项目A实现任务/)
  await desk.locator('#input').fill('')

  // 10. Pending intent (+ in group), blank-session non-bleed across groups, first-submit promotion
  await desk.locator('#groupBar button[aria-label="在此会话组新建会话"]').click()
  await desk.locator('#pendingOrgChip').waitFor()
  assert.match(await desk.locator('#pendingOrgName').innerText(), /工作台重构/)
  await desk.locator('#input').fill('组内待发送草稿不串用')
  await page.waitForTimeout(450)
  // Open standalone new session -> must NOT carry group draft or pendingOrgChip
  await page.locator('#newSession').click()
  await desk.locator('#pendingOrgChip').waitFor({ state: 'hidden' })
  assert.equal(await desk.locator('#input').inputValue(), '')
  // Return to group + -> recovers group draft, submit promotes it to 3rd member!
  await sgHead.locator('.sgMain').click()
  await desk.locator('#groupBar').waitFor()
  await desk.locator('#groupBar button[aria-label="在此会话组新建会话"]').click()
  await desk.locator('#pendingOrgChip').waitFor()
  assert.equal(await desk.locator('#input').inputValue(), '组内待发送草稿不串用')
  await selectLoopbackModel(page)
  await sendAndFinish(page, '组内待发送草稿不串用：正式转正')
  await desk.locator('#groupBar').waitFor()
  assert.equal(await desk.locator('#groupBar .gbPill').count(), 3)

  // 11. Detached window supports #groupBar and organization verb (web/detached.js whitelist)
  await sgHead.locator('.sgToggle').click()
  const memberB = page.locator(`#projects .sessionRow`).filter({ has: page.locator(`[data-session="${sidB}"]`) })
  await memberB.hover()
  await memberB.locator('.rowMenu').click()
  const [detached] = await Promise.all([
    host.context.waitForEvent('page'),
    page.locator('#projectMenu:popover-open').getByRole('menuitem', { name: '在新窗口打开会话' }).click()
  ])
  await detached.locator('#surface iframe').waitFor()
  const detachedDesk = detached.frameLocator('#surface iframe')
  await detachedDesk.locator('#groupBar').waitFor()
  assert.equal(await detachedDesk.locator('#groupBar .gbPill').count(), 3)
  await detachedDesk.locator('#groupBar button[aria-label="会话组操作"]').click()
  await detachedDesk.locator('#menu:popover-open').getByRole('menuitem', { name: '重命名组' }).click()
  const dDlg = detachedDesk.locator('#organizer[open]')
  await dDlg.waitFor()
  await dDlg.locator('input').fill('工作台重构-独立窗改名')
  await button(dDlg, '保存').click()
  await dDlg.waitFor({ state: 'hidden' })
  await page.locator('#projects .sessionGroupHead').filter({ hasText: '工作台重构-独立窗改名' }).waitFor()
  await detached.close()

  // 12. Verify shell-rail-groups-v1.json persists opaque IDs only & shell-rail-v1.json stays clean; restart preserves all state
  const railGroupsPath = join(host.home, 'shell-rail-groups-v1.json')
  assert.ok(existsSync(railGroupsPath), 'shell-rail-groups-v1.json should exist')
  const rgRaw = readFileSync(railGroupsPath, 'utf8')
  assert.doesNotMatch(rgRaw, /工作台重构/)
  if (existsSync(join(host.home, 'shell-rail-v1.json'))) {
    const railObj = JSON.parse(readFileSync(join(host.home, 'shell-rail-v1.json'), 'utf8'))
    assert.deepEqual(Object.keys(railObj).sort(), ['archive', 'grouping', 'projects', 'revision', 'sessions', 'sorting'])
  }

  host.down()
  await page.close()
  page = await host.launch()
  desk = app(page)
  await page.locator('#projects .sessionGroupHead').filter({ hasText: '工作台重构-独立窗改名' }).waitFor()
  assert.deepEqual(host.errors, [])
  assert.deepEqual(host.outside, [])
})

test('S-93 S-94 / D-106 disband+undo, archiveGroup busy/undo, tag filter, search, two-window STALE & broken catalog', { timeout: 240000 }, async t => {
  const model = await loopbackModel(t)
  const host = await startHost(t, { width: 1024, height: 768 })
  const page = await host.launch()
  const desk = app(page)
  await model.connect(page)

  // Create unbound U, projectA A1, projectB B1
  await selectLoopbackModel(page)
  await sendAndFinish(page, '未绑定方案草稿会话')
  const sidU = await page.locator('#projects .session').filter({ hasText: '未绑定方案草稿会话' }).first().getAttribute('data-session')

  await page.locator('#newSession').click()
  await desk.locator('#chooseProject:enabled').waitFor()
  await bindProject(page, host.projA)
  await selectLoopbackModel(page)
  await sendAndFinish(page, '项目A编码实现会话')
  const sidA = await page.locator('#projects .session').filter({ hasText: '项目A编码实现会话' }).first().getAttribute('data-session')

  await page.locator('#newSession').click()
  await desk.locator('#chooseProject:enabled').waitFor()
  await bindProject(page, host.projB)
  await selectLoopbackModel(page)
  await sendAndFinish(page, '项目B独立仓库会话')
  const sidB = await page.locator('#projects .session').filter({ hasText: '项目B独立仓库会话' }).first().getAttribute('data-session')

  // Helper to invoke organization verb directly via workbench iframe Longe.service
  const orgCall = (frame, input) => frame.locator('body').evaluate(async (_el, arg) => {
    try { return { ok: true, value: await window.Longe.service('organization', arg) } }
    catch (e) { return { ok: false, code: e?.message || String(e) } }
  }, input)
  const listCall = frame => frame.locator('body').evaluate(() => window.Longe.service('list', {}))

  // Create tag 「设计」 and group 「协作组」 with [U, A]
  let l = await listCall(desk)
  const tRes = await orgCall(desk, { action: 'createTag', expectedOrgRevision: l.orgRevision, name: '设计' })
  assert.equal(tRes.ok, true)
  const tagId = tRes.value.tag.id
  const stRes = await orgCall(desk, { action: 'setSessionTags', expectedOrgRevision: tRes.value.orgRevision, session: sidU, tagIds: [tagId] })
  assert.equal(stRes.ok, true)
  const gRes = await orgCall(desk, { action: 'createGroup', expectedOrgRevision: stRes.value.orgRevision, name: '协作组', sessions: [sidU, sidA], preferredTagId: tagId })
  assert.equal(gRes.ok, true)
  const gid = gRes.value.group.id

  // 1. Cross-project addToGroup is rejected with CROSS_PROJECT
  const cross = await orgCall(desk, { action: 'addToGroup', expectedOrgRevision: gRes.value.orgRevision, groupId: gid, sessions: [sidB] })
  assert.equal(cross.ok, false)
  assert.equal(cross.code, 'CROSS_PROJECT')

  // Reload list in UI
  await page.locator(`#projects .session[data-session="${sidA}"]`).click()
  const sgHead = page.locator('#projects .sessionGroupHead').filter({ hasText: '协作组' })
  await sgHead.waitFor()

  // 2. Collapse, then test tag filter & search auto-expand
  await sgHead.locator('.sgToggle').click()
  await page.locator('#projects .sessionGroup.collapsed').waitFor()
  await page.locator('#projects button[aria-label="视图选项"]').click()
  await page.locator('#projectMenu:popover-open').getByRole('menuitemradio', { name: '设计' }).click()
  await page.locator('#projects .navTagFilter').filter({ hasText: '设计' }).waitFor()
  await page.locator(`#projects .session[data-session="${sidU}"]`).waitFor()
  await page.locator('#projects .navTagFilter button').click()

  await page.locator('#projects button[aria-label="搜索会话"]').click()
  await page.locator('#findSessions').fill('协作组')
  await page.locator(`#projects .session[data-session="${sidU}"]`).waitFor()
  await page.locator('#findSessions').press('Escape')

  // 3. Disband + Undo (restoreGroup) preserves tags and restores group
  await desk.locator('#groupBar button[aria-label="会话组操作"]').click()
  await desk.locator('#menu:popover-open').getByRole('menuitem', { name: '拆散分组' }).click()
  await desk.locator('#groupBar').waitFor({ state: 'hidden' })
  // While disbanded, @ reference across unbound <-> bound must be denied
  const refDenied = await desk.locator('body').evaluate(async (_el, s) => {
    try { await window.Longe.service('reference', { session: s.a, source: s.u }); return 'OK' }
    catch (e) { return e.message }
  }, { a: sidA, u: sidU })
  assert.equal(refDenied, 'DENIED')
  // Undo disband via toast button
  await desk.locator('#toast button').filter({ hasText: '撤销' }).click()
  await desk.locator('#groupBar').waitFor()

  // 4. Busy member blocks archiveGroup; once idle, archiveGroup succeeds and Undo restores exact members
  await sendAndFinish(page, '慢一点回答，用来测忙拦截', { waitDone: false })
  await desk.locator('#stop').waitFor({ state: 'visible' })
  await until(() => model.waiting(), 'the held answer')
  // The page reads its progress several times a second. The bar stays as it is meanwhile, or a press on it is lost.
  await desk.locator('#groupBar .gbDot.active').waitFor()
  const more = await desk.locator('#groupBar button[aria-label="会话组操作"]').elementHandle()
  for (let i = 0; i < 4; i++) await page.waitForResponse(r => new URL(r.url()).pathname === '/api/service' &&
    r.request().postDataJSON().operation === 'snapshot')
  assert.equal(await more.evaluate(el => el.isConnected), true)
  await more.click()
  await desk.locator('#menu:popover-open').getByRole('menuitem', { name: '归档整组' }).click()
  await desk.locator('#banner').filter({ hasText: '正在执行' }).waitFor()
  model.release()
  await desk.locator('#stop').waitFor({ state: 'hidden' })

  await desk.locator('#groupBar button[aria-label="会话组操作"]').click()
  await desk.locator('#menu:popover-open').getByRole('menuitem', { name: '归档整组' }).click()
  const orgDlg = desk.locator('#organizer[open]')
  await orgDlg.waitFor()
  await button(orgDlg, '归档整组').click()
  await orgDlg.waitFor({ state: 'hidden' })
  await desk.locator('#toast').filter({ hasText: '已归档整组' }).waitFor()
  await desk.locator('#toast button').filter({ hasText: '撤销' }).click()
  await page.locator('#projects .sessionGroupHead').filter({ hasText: '协作组' }).waitFor()

  // D-27. Once the rail has dropped the group, 新会话 counts. Choosing where to go next must not overrule it.
  await sgHead.locator('.sgToggle[aria-expanded=false]').click()
  await page.locator(`#projects .session[data-session="${sidA}"]`).click()
  await desk.locator('#groupBar').waitFor()
  await desk.locator('#input:not([readonly])').waitFor()
  await desk.locator('#groupBar button[aria-label="会话组操作"]').click()
  await desk.locator('#menu:popover-open').getByRole('menuitem', { name: '归档整组' }).click()
  await orgDlg.waitFor()
  // The list read after the one that drops the group answers late, with what it read before the click.
  let lists = -1
  const slowly = async route => {
    const { operation, input } = route.request().postDataJSON()
    if (operation === 'organization' && input.action === 'archiveGroup') lists = 0
    if (lists < 0 || operation !== 'list' || ++lists !== 2) return route.fallback()
    const response = await route.fetch()
    await new Promise(resolve => setTimeout(resolve, 2500))
    await route.fulfill({ response })
  }
  await page.route(url => url.pathname === '/api/service', slowly)
  await button(orgDlg, '归档整组').click()
  await page.locator(`#projects .session[data-session="${sidA}"]`).waitFor({ state: 'hidden' })
  await page.locator('#newSession').click()
  await page.locator('#projects .blankSession[aria-current=page]').waitFor()
  await desk.locator('#toast').filter({ hasText: '已归档整组' }).waitFor()
  await page.waitForTimeout(3000)
  assert.equal(await page.locator('#projects .blankSession[aria-current=page]').count(), 1)
  assert.equal(await desk.locator('#input').inputValue(), '')
  await page.unrouteAll({ behavior: 'wait' })
  await desk.locator('#toast button').filter({ hasText: '撤销' }).click()
  await page.locator('#projects .sessionGroupHead').filter({ hasText: '协作组' }).waitFor()

  // 5. Concurrent two-window STALE check (two tabs reading same orgRevision; 2nd write gets STALE)
  const page2 = await secondWindow(host, page)
  const desk2 = app(page2)
  const revBefore = (await listCall(desk)).orgRevision
  const w1 = await orgCall(desk, { action: 'renameGroup', expectedOrgRevision: revBefore, groupId: gid, name: '窗口一改名' })
  assert.equal(w1.ok, true)
  const w2 = await orgCall(desk2, { action: 'renameGroup', expectedOrgRevision: revBefore, groupId: gid, name: '窗口二过期改名' })
  assert.equal(w2.ok, false)
  assert.equal(w2.code, 'STALE')
  await page2.close()

  // 6. Corrupt organization-v1.json -> non-blocking banner, read-only degradation, @ cross-quoting tightened back to DENIED
  const orgFile = findOrgFile(host.home)
  assert.ok(existsSync(orgFile), 'organization-v1.json must exist')
  writeFileSync(orgFile, '{ corrupt json !!!')
  await page.reload()
  await page.locator('#layout:not([hidden])').waitFor()
  await page.locator('#projects .navOrgNotice').waitFor()
  await page.locator(`#projects .session[data-session="${sidA}"]`).waitFor()
  const brokenWrite = await orgCall(desk, { action: 'createTag', expectedOrgRevision: 0, name: '不应写入' })
  assert.equal(brokenWrite.ok, false)
  assert.equal(brokenWrite.code, 'READ_ONLY')
  const brokenRef = await desk.locator('body').evaluate(async (_el, s) => {
    try { await window.Longe.service('reference', { session: s.a, source: s.u }); return 'OK' }
    catch (e) { return e.message }
  }, { a: sidA, u: sidU })
  assert.equal(brokenRef, 'DENIED')

  assert.deepEqual(host.errors, [])
  assert.deepEqual(host.outside, [])
})

test('S-93 / D-106 a half-typed tag name outlives what another window changes', { timeout: 120000 }, async t => {
  const host = await startHost(t)
  const page = await host.launch()
  const other = await secondWindow(host, page)
  for (const p of [page, other]) {
    await p.locator('#openSettings').click()
    await p.locator('#newSessionTagInput:enabled').waitFor()
  }
  const box = page.locator('#newSessionTagInput')
  const listed = name => page.locator('#settingsPage .spTagRow').filter({ hasText: name })
  // Once the new tag is on this window's list, this window has redrawn the page.
  const addElsewhere = async name => {
    await other.locator('#newSessionTagInput').fill(name)
    await other.locator('#addSessionTagBtn').click()
    await listed(name).waitFor()
    // The other window adds the next one from its own list, which catches up separately.
    await other.locator('#settingsPage .spTagRow').filter({ hasText: name }).waitFor()
    await other.locator('#addSessionTagBtn:enabled').waitFor()
  }

  // The text, the caret in the middle of it and the focus: typing simply goes on.
  await box.pressSequentially('设计稿')
  await box.press('ArrowLeft')
  await addElsewhere('实现')
  await page.keyboard.type('初')
  assert.equal(await box.inputValue(), '设计初稿')

  // Pinyin the input method has not committed yet. Esc only puts its candidates away.
  const ime = await host.context.newCDPSession(page)
  const compose = text => ime.send('Input.imeSetComposition', { text, selectionStart: text.length, selectionEnd: text.length })
  const commit = text => ime.send('Input.insertText', { text })
  await compose('ping')
  await addElsewhere('Review')
  await page.keyboard.press('Escape')
  await commit('评')
  assert.equal(await box.inputValue(), '设计初评稿')
  assert.equal(await page.locator('#settingsPage').isVisible(), true)

  // A refused name stays to be corrected, including when submitted with the mouse.
  await box.fill('实现')
  await page.locator('#addSessionTagBtn').click()
  await page.locator('#settingsPage').getByText('已存在同名标签').waitFor()
  assert.equal(await box.inputValue(), '实现')
  assert.ok(await box.evaluate(el => el === document.activeElement))
  await box.fill('设计')
  await box.press('Enter')
  await listed('设计').waitFor()
  assert.equal(await box.inputValue(), '')

  // The rename box keeps its text too, and does not pull the cursor back to itself.
  await button(listed('Review'), '重命名').click()
  const rename = page.getByLabel('重命名标签')
  await rename.and(page.locator(':focus')).waitFor()
  await rename.fill('实现')
  await button(page.locator('.spTagEditBar'), '保存').click()
  await page.locator('#settingsPage').getByText('已存在同名标签').waitFor()
  assert.equal(await rename.inputValue(), '实现')
  assert.ok(await rename.evaluate(el => el === document.activeElement))
  await rename.fill('复')
  await compose('he')
  await page.keyboard.press('Escape')
  await commit('核')
  await box.pressSequentially('验')
  await addElsewhere('发布')
  await page.keyboard.type('证')
  assert.equal(await box.inputValue(), '验证')
  assert.equal(await rename.inputValue(), '复核')

  // Reordering and even opening deletion controls for a different tag must leave both drafts alone.
  await button(listed('实现'), '删除').click()
  await button(listed('实现'), '取消').click()
  assert.equal(await rename.inputValue(), '复核')
  await button(listed('实现'), '下移标签「实现」').click()
  await page.locator('.spTagRow').first().getByLabel('重命名标签').waitFor()
  assert.equal(await rename.inputValue(), '复核')

  // Another category and back, settings closed and opened again.
  await page.locator('#settingsTab-appearance').click()
  await box.waitFor({ state: 'detached' })
  await page.locator('#settingsTab-general').click()
  assert.equal(await box.inputValue(), '验证')
  await page.locator('#settingsBack').click()
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  await page.locator('#openSettings').click()
  assert.equal(await box.inputValue(), '验证')
  assert.equal(await rename.inputValue(), '复核')

  // The editor is local to this window and never writes a draft to storage.
  await page.reload()
  await app(page).locator('#input').waitFor()
  await page.locator('#openSettings').click()
  await listed('Review').waitFor()
  assert.equal(await box.inputValue(), '')
  assert.equal(await rename.count(), 0)

  assert.deepEqual(host.errors, [])
  assert.deepEqual(host.outside, [])
})

test('S-93 / D-106 rename needs confirmation for the latest name, never a stale one', { timeout: 120000 }, async t => {
  const host = await startHost(t)
  const page = await host.launch()
  const other = await secondWindow(host, page)
  const card = p => p.locator('[data-setting-id="session-tags"]')
  const listed = (p, name) => card(p).locator('.spTagRow').filter({ hasText: name })
  const edit = p => card(p).getByLabel('重命名标签')
  for (const p of [page, other]) {
    await p.locator('#openSettings').click()
    await p.locator('#newSessionTagInput:enabled').waitFor()
  }
  await page.locator('#newSessionTagInput').fill('Review')
  await page.locator('#newSessionTagInput').press('Enter')
  await button(listed(page, 'Review'), '重命名').click()
  const draft = edit(page)
  await draft.and(page.locator(':focus')).waitFor()
  await draft.fill('复核')
  await draft.press('ArrowLeft')
  const renameElsewhere = async (from, to) => {
    await button(listed(other, from), '重命名').click()
    await edit(other).and(other.locator(':focus')).waitFor()
    await edit(other).fill(to)
    await edit(other).press('Enter')
    await listed(other, to).waitFor()
    await card(page).locator('[role="status"]').filter({ hasText: '已改为「' + to + '」' }).waitFor()
  }
  await renameElsewhere('Review', '评审')
  assert.equal(await draft.inputValue(), '复核')
  assert.deepEqual(await draft.evaluate(el => [el === document.activeElement, el.selectionStart]), [true, 1])
  // Holding Enter to submit the draft must not also accept the newly opened confirmation.
  await page.keyboard.down('Enter')
  await page.keyboard.down('Enter')
  await page.keyboard.up('Enter')
  await sheet(page).getByText(/评审.*复核/).waitFor()
  await button(sheet(page), '取消').click()
  assert.equal(await draft.inputValue(), '复核')
  await listed(other, '评审').waitFor()

  // An intervening rename while the confirmation is open invalidates this confirmation.
  await button(card(page), '保存').click()
  await sheet(page).getByText(/评审.*复核/).waitFor()
  await renameElsewhere('评审', '审核')
  await button(sheet(page), '确认保存').click()
  await draft.and(page.locator(':read-write')).waitFor()
  assert.equal(await draft.inputValue(), '复核')
  await listed(other, '审核').waitFor()

  // The complete proposed name must be readable before confirmation, even in a narrow window.
  await page.setViewportSize({ width: 390, height: 844 })
  const longest = 'W'.repeat(24)
  await draft.fill(longest)
  await draft.press('Enter')
  const body = sheet(page).locator('.uiDialogBody')
  await body.getByText(longest).waitFor()
  assert.ok(await body.evaluate(el => el.scrollWidth <= el.clientWidth))
  await button(sheet(page), '取消').click()
  await draft.fill('复核')
  await draft.press('Enter')
  await sheet(page).getByText(/审核.*复核/).waitFor()

  // The real write is held at the network boundary, without replacing the Host implementation.
  const release = Promise.withResolvers()
  const isRename = request => request.url().includes('/api/service') && request.postDataJSON()?.input?.action === 'renameTag'
  let writes = 0
  await page.route('**/api/service**', async route => {
    if (isRename(route.request())) {
      writes++
      await release.promise
    }
    await route.continue()
  })
  try {
    await Promise.all([page.waitForRequest(isRename), button(sheet(page), '确认保存').click()])
    assert.equal(await draft.isEditable(), false)
    assert.equal(await button(card(page), '保存').isEnabled(), false)
    await page.keyboard.type('X')
    await page.keyboard.press('Enter')
    assert.equal(await draft.inputValue(), '复核')
  } finally { release.resolve() }
  await listed(page, '复核').waitFor()
  await listed(other, '复核').waitFor()
  assert.equal(writes, 1)
  assert.equal(await draft.count(), 0)

  assert.deepEqual(host.errors, [])
  assert.deepEqual(host.outside, [])
})
