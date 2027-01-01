// M3 #48, Host S-10, Workbench R-15. Real separate OS browser windows verified via CDP windowId.
// Exercises detach/reattach, popup refusal, multi-window subscription without duplication,
// workspace isolation, disable/uninstall/reinstall revocation, and repeated cycle cleanup.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { execFileSync } from 'node:child_process'
import { createServer } from 'node:http'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

const output = join(root, 'artifacts/verification')
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/Applications/Chromium.app/Contents/MacOS/Chromium',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/usr/bin/chromium', '/usr/bin/chromium-browser']
  .find(p => p && existsSync(p))
const shot = (page, name) => page.screenshot({ path: join(output, 'window-' + name + '.png') })
const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const button = (scope, name) => scope.getByRole('button', { name, exact: true })
const models = page => page.locator('dialog.modelPicker[open]')
const centre = page => page.locator('#settingsPage:not([hidden]) .modelCentre.embedded, dialog.modelCentre[open]')
const sheet = page => page.locator('dialog.uiDialog[open]')

async function loopbackModel(t) {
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
      const parsed = JSON.parse(body || '{}')
      const messages = parsed.messages || []
      const asked = messages.findLastIndex(m => m.role === 'user')
      res.writeHead(200, { 'content-type': 'text/event-stream' })
      const work = [['read_file', { path: 'notice.md' }],
        ['edit_file', { path: 'notice.md', old: '九点', new: '十点' }]][(messages.length - asked - 1) / 2]
      if (String(messages[asked]?.content).includes('动手') && work) {
        res.write('data: ' + JSON.stringify({ choices: [{ index: 0, delta: { tool_calls: [{ index: 0, id: 'call_' + messages.length, type: 'function',
          function: { name: work[0], arguments: JSON.stringify(work[1]) } }] } }] }) + '\n\n')
        res.write('data: ' + JSON.stringify({ choices: [{ index: 0, delta: {}, finish_reason: 'tool_calls' }], usage: { prompt_tokens: 18, completion_tokens: 4 } }) + '\n\n')
        return res.end('data: [DONE]\n\n')
      }
      res.write('data: ' + JSON.stringify({ choices: [{ index: 0, delta: { content: '已记下。' } }] }) + '\n\n')
      res.write('data: ' + JSON.stringify({ choices: [{ index: 0, delta: {}, finish_reason: 'stop' }], usage: { prompt_tokens: 18, completion_tokens: 4 } }) + '\n\n')
      res.end('data: [DONE]\n\n')
    })
  })
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve))
  t.after(() => new Promise(resolve => { server.closeAllConnections(); server.close(resolve) }))
  const baseURL = `http://127.0.0.1:${server.address().port}/v1`
  return {
    async connect(page) {
      const desk = appFrame(page), view = centre(page)
      await desk.locator('#model').click()
      await button(models(page), '添加模型提供方').or(button(models(page), '管理模型提供方')).click()
      await button(view, '添加提供方').first().click()
      await button(sheet(page), '没找到？添加自定义').click()
      await sheet(page).getByLabel('显示名称').fill('回环')
      await sheet(page).getByLabel('服务地址').fill(baseURL)
      await button(sheet(page), '添加').click()
      await sheet(page).waitFor({ state: 'hidden' })
      await view.getByRole('heading', { name: '回环' }).waitFor()
      await page.waitForTimeout(150)
      await page.locator('#settingsPage:not([hidden]) .modelCentre.embedded:not([aria-busy]), dialog.modelCentre[open]:not([aria-busy])').waitFor()
      await button(view, '编辑连接').click()
      await button(sheet(page), '高级设置（JSON）').click()
      await sheet(page).getByLabel('高级设置').fill(JSON.stringify({
        kind: 'openai-compatible', api: 'openai-completions', baseURL, displayName: '回环',
        models: [{ id: 'echo', name: '回环模型', contextWindow: 131072, maxTokens: 8192 }]
      }))
      await button(sheet(page), '保存').click()
      await view.getByRole('switch', { name: '在选择器里显示 回环模型' }).waitFor()
      if (await page.locator('#settingsBack').isVisible()) await page.locator('#settingsBack').click()
      else await button(view, '关闭模型提供方').click()
      await view.waitFor({ state: 'hidden' })
      await desk.locator('#model:enabled').waitFor()
    },
    async pick(page) {
      await appFrame(page).locator('#model').click()
      const row = models(page).locator('.mpRow').filter({ hasText: '回环模型' })
      await row.waitFor()
      await page.waitForTimeout(300)
      await row.click()
      await models(page).waitFor({ state: 'hidden' })
      await appFrame(page).locator('#model:enabled').waitFor()
    }
  }
}

async function windowInfo(page) {
  const cdp = await page.context().newCDPSession(page)
  try {
    return await cdp.send('Browser.getWindowForTarget')
  } finally {
    await cdp.detach()
  }
}

async function moveWindow(page, bounds) {
  const cdp = await page.context().newCDPSession(page)
  try {
    const { windowId } = await cdp.send('Browser.getWindowForTarget')
    await cdp.send('Browser.setWindowBounds', { windowId, bounds })
    return await cdp.send('Browser.getWindowForTarget')
  } finally {
    await cdp.detach()
  }
}

async function hostViews(env) {
  const raw = execFileSync('./lg', ['api', 'views'], { cwd: root, env, encoding: 'utf8' })
  return JSON.parse(raw).result
}

async function waitViews(env, check, timeoutMs = 8000) {
  const deadline = Date.now() + timeoutMs
  let last
  while (Date.now() < deadline) {
    last = await hostViews(env)
    if (check(last)) return last
    await new Promise(r => setTimeout(r, 80))
  }
  assert.fail('Timed out waiting for Host views: ' + JSON.stringify(last))
}

async function setup(t, launcher) {
  assert.ok(chrome, 'System Chrome or Chromium required')
  mkdirSync(output, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-win-'))
  const env = {
    ...process.env,
    LONGE_DEV_HOME: join(dir, 'profile'),
    LONGE_TEST_FILE: join(dir, 'entry'),
    LONGE_DEV_PREBUILT: '1',
    PATH: dir + ':' + process.env.PATH
  }
  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result
  writeFileSync(join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n', { mode: 0o700 })
  let browser, host
  t.after(async () => {
    try { await browser?.close() }
    finally {
      if (host) run('bash', 'build/local.sh', 'down')
      rmSync(dir, { recursive: true, force: true })
    }
  })
  host = run(launcher)
  const url = new URL(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  assert.equal(url.origin, host.origin)
  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const context = await browser.newContext({ viewport: { width: 1180, height: 760 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  let externalRequests = 0
  await context.route('**/*', route => {
    if (new URL(route.request().url()).origin === host.origin) return route.continue()
    externalRequests++
    return route.abort()
  })
  const errors = []
  const track = page => {
    page.setDefaultTimeout(12000)
    page.on('pageerror', e => errors.push(e.message || e.name))
  }
  const page = await context.newPage()
  track(page)
  await page.goto(url.href)
  return { dir, env, run, host, browser, context, page, track, errors, external: () => externalRequests }
}

// D-42. The active tab's context menu opens it in a new window. The top bar has no button for this.
async function detachActiveTab(page) {
  await page.locator('#opened .place.selected .placeName').click({ button: 'right' })
  await page.locator('.uiPopup [role=menuitem]').filter({ hasText: '在新窗口打开' }).click()
}
async function waitForIframeHover(page, frame) {
  const [x, y] = await page.evaluate(() => {
    const box = document.querySelector('#surface .appPane[data-slot="main"]:not([hidden]) iframe').getBoundingClientRect()
    return [box.x + box.width / 2, box.y + box.height / 2]
  })
  for (let i = 0; i < 100; i++) {
    await page.mouse.move(x + (i % 2), y)
    if (await frame.locator('html').evaluate(el => el.matches(':hover'))) break
    await page.waitForTimeout(50)
  }
  await page.mouse.move(0, 0)
}

/** Connects the model, adds the folder as a project and leaves one file edit waiting for a decision. */
async function editAwaitingApproval({ page, desk, owner, model, folder }) {
  mkdirSync(folder, { recursive: true })
  writeFileSync(join(folder, 'notice.md'), '# 通知\n\n上午九点集合。\n')
  await model.connect(page)
  await page.locator('#projects').getByRole('button', { name: '添加项目' }).click()
  await owner.waitFor()
  await owner.getByLabel('项目文件夹', { exact: true }).fill(folder)
  await button(owner, '添加项目').click()
  await owner.waitFor({ state: 'hidden' })
  await model.pick(page)
  await desk.locator('#input').fill('动手把 notice.md 改成十点')
  await desk.locator('#send').click()
  await desk.locator('#wait').waitFor()
}

/** Holds matching Host calls until release(), so a click can be placed while a read is still on its way. */
async function hold(scope, matches) {
  let open, arrived
  const gate = new Promise(resolve => { open = resolve }), held = new Promise(resolve => { arrived = resolve })
  await scope.route(url => url.pathname.startsWith('/api/'), async route => {
    const request = route.request()
    if (matches(new URL(request.url()).pathname, request.postDataJSON())) { arrived(); await gate }
    await route.fallback()
  })
  return { held, release: open }
}

test('S-10 / detach tutorial, session, tools and review into distinct OS windows, handle popup refusal and isolate workspaces', { timeout: 120000 }, async t => {
  const ctx = await setup(t, './desktop/Longe.command')
  const { page, context, env, track, errors } = ctx
  const desk = appFrame(page)
  await desk.locator('#input').waitFor()
  await waitForIframeHover(page, desk)

  const mainWin = await windowInfo(page)
  const evidence = {
    distinctOsWindows: 0,
    independentBoundsVerified: false,
    tutorialReattached: false,
    sameSessionTasks: 0,
    closeViewPreservedTask: false,
    explicitStopTerminated: false,
    crossWorkspaceLeaks: 0,
    popupRefusalPreservedDraft: false,
    externalRequests: 0
  }

  // 1. Open embedded Help & Tutorial inside Settings and detach Meeting Room Lesson into a real OS window.
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator('#settingsTab-help').click()
  await page.locator('#helpReader.embeddedHelp').waitFor()
  await page.locator('#coverDetails').click()
  await page.locator('#helpChapters').getByRole('button', { name: '会议室练习' }).click()
  await page.locator('#guideLesson [data-gap="10"]').click()
  assert.match(await page.locator('#helpRule').textContent(), /10:10/)

  const [tutorialPop] = await Promise.all([
    context.waitForEvent('page'),
    page.locator('#helpDetach').click()
  ])
  track(tutorialPop)
  await tutorialPop.locator('#detachedBar').waitFor()
  await tutorialPop.locator('#helpRule').waitFor()
  assert.match(await tutorialPop.locator('#helpRule').textContent(), /10:10/)
  assert.equal(await tutorialPop.locator('#detachedKind').textContent(), '教程')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  assert.equal(await page.locator('#helpReader').isVisible(), false)
  // Workbench remains usable side-by-side in the main OS window.
  assert.equal(await desk.locator('#input').isVisible(), true)

  const tutorialWin = await windowInfo(tutorialPop)
  assert.notEqual(tutorialWin.windowId, mainWin.windowId, 'Detached tutorial must be a separate OS window, not a tab')
  evidence.distinctOsWindows++
  const movedTut = await moveWindow(tutorialPop, { left: 260, top: 120, width: 880, height: 640 })
  const mainAfterMove = await windowInfo(page)
  assert.equal(movedTut.bounds.width, 880)
  assert.equal(mainAfterMove.bounds.width, mainWin.bounds.width)
  evidence.independentBoundsVerified = true
  await tutorialPop.setViewportSize({ width: 880, height: 640 })
  await shot(tutorialPop, 'detached-tutorial')

  // Reattach tutorial back to Settings → 帮助与教程 in the main window, preserving topic and 10-minute gap.
  const tutorialClosed = tutorialPop.waitForEvent('close')
  await tutorialPop.locator('#reattachView').click()
  await tutorialClosed
  await page.locator('#settingsPage').waitFor()
  await page.locator('#helpReader.embeddedHelp[open]').waitFor()
  assert.match(await page.locator('#helpRule').textContent(), /10:10/)
  evidence.tutorialReattached = true
  await page.locator('#settingsBack').click()
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  await page.locator('#helpReader').waitFor({ state: 'hidden' })
  await waitViews(env, v => v.active === 0 && v.pending === 0)

  // 2. Create a bound-project task waiting for ask-mode edit approval (D-40 default), then open the same
  //    session in a second OS window, a tools/trajectory OS window, and a detached review OS window.
  const wsRoot = mkdtempSync(join(tmpdir(), 'longe-ws-'))
  t.after(() => rmSync(wsRoot, { recursive: true, force: true }))
  const dirReview = join(wsRoot, 'ProjectReview')
  const owner = page.locator('dialog.ownerSheet[open]')
  const model = await loopbackModel(t)
  await editAwaitingApproval({ page, desk, owner, model, folder: dirReview })
  assert.match(await desk.locator('#phase').textContent(), /等待.*决定/)

  // Detach the same session to OS window 2 from the tab context menu.
  const [sessionPop] = await Promise.all([
    context.waitForEvent('page'),
    detachActiveTab(page)
  ])
  track(sessionPop)
  await sessionPop.locator('#detachedBar').waitFor()
  const sessionDesk = appFrame(sessionPop)
  await sessionDesk.locator('#wait').waitFor()
  const sessionWin = await windowInfo(sessionPop)
  assert.notEqual(sessionWin.windowId, mainWin.windowId)
  evidence.distinctOsWindows++
  assert.equal(await sessionPop.locator('#detachedKind').textContent(), '会话')
  assert.match(await sessionPop.locator('#detachedGen').textContent(), /第 \d+ 代/)
  // Confirm zero task duplication across both OS windows.
  const turnsMain = await desk.locator('#record [data-kind=accepted]').count()
  const turnsPop = await sessionDesk.locator('#record [data-kind=accepted]').count()
  assert.equal(turnsMain, 1)
  assert.equal(turnsPop, 1)
  evidence.sameSessionTasks = turnsMain
  await shot(sessionPop, 'detached-session')

  // Verify dark mode inside detached OS window as well (DESIGN.md 月夜青墨).
  await sessionPop.locator('#detachedTheme').click()
  assert.equal(await sessionPop.locator('#layout').evaluate(el => el.classList.contains('dark')), true)
  await shot(sessionPop, 'detached-session-dark')
  await sessionPop.locator('#detachedTheme').click()

  // Close the detached session view: task in main window MUST still be waiting (not stopped!).
  const sessionClosed = sessionPop.waitForEvent('close')
  await sessionPop.locator('#closeView').click()
  await sessionClosed
  await waitViews(env, v => v.active === 0 && v.pending === 0)
  assert.match(await desk.locator('#phase').textContent(), /等待.*决定/)
  assert.equal(await desk.locator('#wait').isVisible(), true)
  evidence.closeViewPreservedTask = true

  // 3. Detach the trusted review dialog to its own OS window ("独立窗口审阅").
  await desk.locator('#confirm').click()
  await owner.waitFor()
  const [reviewPop] = await Promise.all([
    context.waitForEvent('page'),
    button(owner, '独立窗口审阅').click()
  ])
  track(reviewPop)
  await owner.waitFor({ state: 'hidden' })
  await reviewPop.locator('#detachedKind').waitFor()
  assert.equal(await reviewPop.locator('#detachedKind').textContent(), '待审操作')
  const reviewWin = await windowInfo(reviewPop)
  assert.notEqual(reviewWin.windowId, mainWin.windowId)
  evidence.distinctOsWindows++
  const popOwner = reviewPop.locator('dialog.ownerSheet[open]')
  await popOwner.waitFor()
  await shot(reviewPop, 'detached-review')
  // Close the review sheet inside the detached window without deciding, inspect the live tools ledger,
  // and explicitly request stop to distinguish close-view from request-stop -> stopped.
  await button(popOwner, '关闭').click()
  await popOwner.waitFor({ state: 'hidden' })
  await reviewPop.locator('#detachedInspector .inspectorList li').first().waitFor()
  await shot(reviewPop, 'detached-tools')
  await button(reviewPop.locator('#detachedInspector'), '请求停止任务').click()
  await reviewPop.locator('#detachedInspector .inspectorSummary').filter({ hasText: '状态：已终止' }).waitFor()
  await desk.locator('#phase').filter({ hasText: /已终止/ }).waitFor()
  evidence.explicitStopTerminated = true
  const reviewClosed = reviewPop.waitForEvent('close')
  await reviewPop.locator('#closeView').click()
  await reviewClosed
  await waitViews(env, v => v.active === 0 && v.pending === 0)

  // 4. Two distinct workspaces P and Q: detached window for P must never leak Q's name or text.
  //    Under D-33, only sessions with a sent message stay listed in the sidebar after switching away.
  const dirP = join(wsRoot, 'ProjectAlpha')
  const dirQ = join(wsRoot, 'ProjectBeta')
  mkdirSync(dirP, { recursive: true })
  mkdirSync(dirQ, { recursive: true })
  writeFileSync(join(dirP, 'rules.md'), '# 规则甲\nALPHA_ONLY_TOKEN\n')
  writeFileSync(join(dirQ, 'rules.md'), '# 规则乙\nBETA_SECRET_TOKEN\n')

  await page.locator('#projects').getByRole('button', { name: '添加项目' }).click()
  await owner.waitFor()
  await owner.getByLabel('项目文件夹', { exact: true }).fill(dirP)
  await button(owner, '添加项目').click()
  await owner.waitFor({ state: 'hidden' })
  await model.pick(page)
  await desk.locator('#input').fill('核对项目甲的规则')
  await desk.locator('#send').click()
  await desk.locator('#record').filter({ hasText: '已记下。' }).waitFor()

  await page.locator('#projects').getByRole('button', { name: '添加项目' }).click()
  await owner.waitFor()
  await owner.getByLabel('项目文件夹', { exact: true }).fill(dirQ)
  await button(owner, '添加项目').click()
  await owner.waitFor({ state: 'hidden' })
  await desk.locator('#input').fill('BETA_SECRET_TOKEN 不可泄露')
  await desk.locator('#draft').filter({ hasText: /已保存/ }).waitFor()

  // Open session menu for ProjectAlpha and detach as tools view.
  const alphaRow = page.locator('#projects').getByRole('group', { name: 'ProjectAlpha' }).locator('.sessionRow').first()
  await alphaRow.hover()
  await alphaRow.locator('.rowMenu').click()
  const [alphaPop] = await Promise.all([
    context.waitForEvent('page'),
    page.locator('#projectMenu').getByRole('menuitem', { name: '在新窗口查看工具与轨迹' }).click()
  ])
  track(alphaPop)
  await alphaPop.locator('#detachedInspector .inspectorSummary').waitFor()
  const alphaTitle = await alphaPop.title()
  const alphaText = await alphaPop.locator('body').innerText()
  if (alphaTitle.includes('ProjectBeta') || alphaTitle.includes('BETA_SECRET_TOKEN') ||
      alphaText.includes('ProjectBeta') || alphaText.includes('BETA_SECRET_TOKEN')) {
    evidence.crossWorkspaceLeaks++
  }
  assert.equal(evidence.crossWorkspaceLeaks, 0)
  assert.match(alphaTitle, /ProjectAlpha/)
  const alphaClosed = alphaPop.waitForEvent('close')
  await alphaPop.locator('#closeView').click()
  await alphaClosed
  await waitViews(env, v => v.active === 0 && v.pending === 0)

  // 5. Popup refusal: window.open returns null -> pending view cancelled, original view & draft preserved.
  const unsaved = '拒弹后保留的未提交草稿'
  await desk.locator('#input').fill(unsaved)
  await page.evaluate(() => { window.__origOpen = window.open; window.open = () => null })
  await detachActiveTab(page)
  await page.locator('#note').filter({ hasText: /系统阻止了打开新窗口/ }).waitFor()
  await page.evaluate(() => { window.open = window.__origOpen; delete window.__origOpen })
  assert.equal(await desk.locator('#input').inputValue(), unsaved)
  const afterRefusal = await waitViews(env, v => v.pending === 0 && v.active === 0)
  assert.equal(afterRefusal.active, 0)
  evidence.popupRefusalPreservedDraft = true

  evidence.externalRequests = ctx.external()
  assert.equal(evidence.externalRequests, 0)
  assert.deepEqual(errors, [])
  writeFileSync(join(output, 'windows-workbench.json'), JSON.stringify(evidence, null, 2) + '\n')
})

test('S-10 / detached app revokes on disable, uninstall and reinstall while peer saves, and repeat detach releases all resources', { timeout: 120000 }, async t => {
  const ctx = await setup(t, './desktop/应用管理.command')
  const { page, context, env, run, track, errors } = ctx
  await page.locator('#first').waitFor()
  const mainWin = await windowInfo(page)

  // R-47 (A-49, D-101). A profile that never chose starts with developer mode on, so lg may sign.
  await page.locator('#developerBadge').waitFor()

  // Install two signed apps: 随记 (notes) and 待办 (tasks).
  const [notesPkg, tasksPkg] = run('./lg', 'data', 'seed', '--write').files
  for (const [index, pkg] of [notesPkg, tasksPkg].entries()) {
    const trigger = index === 0 ? page.locator('#first') : page.locator('#add')
    await trigger.waitFor({ state: 'visible' })
    const chooser = page.waitForEvent('filechooser')
    await trigger.click()
    await button(page.locator('#modal'), '从文件添加').click()
    await (await chooser).setFiles(pkg)
    await button(page.locator('#modal'), '确认安装').click()
    await page.locator('#modal').waitFor({ state: 'hidden' })
  }
  const appRow = name => page.locator('#list article').filter({ has: page.getByRole('heading', { name, exact: true }) })
  await appRow('随记').getByRole('button', { name: '打开', exact: true }).click()
  const notesFrame = appFrame(page)
  await notesFrame.getByText('已打开', { exact: true }).waitFor()
  await notesFrame.locator('textarea').fill('主窗初稿')
  await notesFrame.getByRole('button', { name: '保存' }).click()
  await notesFrame.getByRole('status').filter({ hasText: '已保存' }).waitFor()

  // Open 待办 in main window too so both apps are mounted.
  if (await page.locator('#deskband').getAttribute('data-open') === 'false') await page.locator('#deskToggle').press('Enter')
  await page.locator('#deskTop').getByRole('button', { name: '打开待办', exact: true }).click()
  const tasksFrame = appFrame(page)
  await tasksFrame.getByText('已打开', { exact: true }).waitFor()

  // Switch back to 随记 and detach it into a standalone OS window.
  await page.locator('#opened .placeName').filter({ hasText: '随记' }).click()
  const [notesPop] = await Promise.all([
    context.waitForEvent('page'),
    detachActiveTab(page)
  ])
  track(notesPop)
  const popFrame = appFrame(notesPop)
  await popFrame.getByText('已打开', { exact: true }).waitFor()
  const notesPopWin = await windowInfo(notesPop)
  assert.notEqual(notesPopWin.windowId, mainWin.windowId)
  assert.equal(await popFrame.locator('textarea').inputValue(), '主窗初稿')
  // S-19 (D-64 eighth point). The separate window's top bar says, in words, that developer mode is on.
  await notesPop.locator('#detachedDeveloper').filter({ hasText: '开发者模式' }).waitFor()
  await shot(notesPop, 'detached-developer')

  // Save from the detached window, then verify the shell never persisted user text into browser storage.
  const secretDraft = '独立窗口保存的正文'
  await popFrame.locator('textarea').fill(secretDraft)
  await popFrame.getByRole('button', { name: '保存' }).click()
  await popFrame.getByRole('status').filter({ hasText: '已保存' }).waitFor()
  const storageDump = await notesPop.evaluate(() =>
    JSON.stringify([Object.entries(localStorage), Object.entries(sessionStorage)]))
  assert.equal(storageDump.includes(secretDraft), false, 'Shell storage must never store application content')

  // R-46. The desk in the main window shows it without being opened again.
  await page.locator('#deskTop').getByText(secretDraft, { exact: true }).waitFor()

  // Capture viewId before disable so we can verify late attach callback cannot resurrect it.
  const viewId = new URL(notesPop.url()).searchParams.get('view')
  assert.match(viewId, /^[a-f0-9]{32}$/)

  // Disable 随记 from main window 应用管理.
  await page.locator('#barBrand').click()
  await appRow('随记').getByRole('button', { name: '管理随记' }).click()
  await button(page.locator('#modal'), '停用').click()
  await button(page.locator('#modal'), '确认停用').click()
  await page.locator('#modal').waitFor({ state: 'hidden' })

  // Detached 随记 OS window revokes immediately; cannot save; late attach is rejected by Host.
  await notesPop.locator('#detachedBanner').filter({ hasText: /权限已撤销/ }).waitFor()
  assert.equal(await notesPop.locator('#reattachView').isDisabled(), true)
  await shot(notesPop, 'detached-revoked')
  const lateAttachStatus = await notesPop.evaluate(async id => {
    const token = sessionStorage.getItem('longe:session')
    const r = await fetch('/api/views/' + id + '/attach', {
      method: 'POST',
      headers: { 'X-Longe-Client': 'ui', Authorization: 'Bearer ' + token, 'Content-Type': 'application/json' },
      body: '{}'
    })
    return r.status
  }, viewId)
  assert.equal(lateAttachStatus, 403, 'Late attach callback must never resurrect a revoked view')

  // Healthy peer app (待办) continues reading and saving cleanly.
  await page.locator('#opened .placeName').filter({ hasText: '待办' }).click()
  await tasksFrame.getByLabel('新待办').fill('停用随记后待办仍可保存')
  await tasksFrame.getByRole('button', { name: '添加' }).click()
  await tasksFrame.getByRole('status').filter({ hasText: '已保存' }).waitFor()

  // D-127 / A-190. Only new text after revocation needs a warning, including on native shutdown.
  assert.equal(await notesPop.evaluate(() => window.__longeFlushDrafts()), true)
  await popFrame.locator('textarea').fill('停用以后新输入的字')
  assert.equal(await notesPop.evaluate(() => window.__longeFlushDrafts()), false)
  await notesPop.locator('#closeView').click()
  await button(notesPop.locator('#modal'), '留下').click()
  assert.equal(await popFrame.locator('textarea').inputValue(), '停用以后新输入的字')
  const popClosed = notesPop.waitForEvent('close')
  await notesPop.locator('#closeView').click()
  await button(notesPop.locator('#modal'), '仍要关闭').click()
  await popClosed

  // Re-enable -> detach gen 2 -> uninstall -> reinstall (gen 3): gen 2 view revokes and cannot attach.
  await page.locator('#barBrand').click()
  await appRow('随记').getByRole('button', { name: '启用', exact: true }).click()
  await button(page.locator('#modal'), '确认启用').click()
  await page.locator('#modal').waitFor({ state: 'hidden' })
  await appRow('随记').getByRole('button', { name: '打开', exact: true }).click()
  const [gen2Pop] = await Promise.all([
    context.waitForEvent('page'),
    detachActiveTab(page)
  ])
  track(gen2Pop)
  await appFrame(gen2Pop).getByText('已打开', { exact: true }).waitFor()
  const gen2Id = new URL(gen2Pop.url()).searchParams.get('view')
  assert.match(await gen2Pop.locator('#detachedGen').textContent(), /第 2 代/)

  await page.locator('#barBrand').click()
  await appRow('随记').getByRole('button', { name: '管理随记' }).click()
  await button(page.locator('#modal'), '卸载').click()
  await button(page.locator('#modal'), '确认卸载').click()
  await page.locator('#modal').waitFor({ state: 'hidden' })
  await gen2Pop.locator('#detachedBanner').filter({ hasText: /权限已撤销/ }).waitFor()

  // Reinstall 随记 -> gen 3; gen 2 view still stays revoked!
  await page.locator('#tabs').getByRole('button', { name: /已卸载/ }).click()
  const chooser = page.waitForEvent('filechooser')
  await appRow('随记').getByRole('button', { name: '重装', exact: true }).click()
  await (await chooser).setFiles(notesPkg)
  await button(page.locator('#modal'), '确认重新安装').click()
  await page.locator('#modal').waitFor({ state: 'hidden' })
  const gen2Status = await gen2Pop.evaluate(async id => {
    const token = sessionStorage.getItem('longe:session')
    const r = await fetch('/api/views/' + id + '/attach', {
      method: 'POST',
      headers: { 'X-Longe-Client': 'ui', Authorization: 'Bearer ' + token, 'Content-Type': 'application/json' },
      body: '{}'
    })
    return r.status
  }, gen2Id)
  assert.equal(gen2Status, 403)
  const gen2Closed = gen2Pop.waitForEvent('close')
  await gen2Pop.locator('#closeView').click()
  await gen2Closed

  // Repeated detach / attach / reattach / close cycles on 待办 -> 0 active/pending views leaked.
  await page.locator('#opened .placeName').filter({ hasText: '待办' }).click()
  const cycles = 8
  for (let i = 0; i < cycles; i++) {
    const [pop] = await Promise.all([
      context.waitForEvent('page'),
      detachActiveTab(page)
    ])
    track(pop)
    await appFrame(pop).getByText('已打开', { exact: true }).waitFor()
    const closed = pop.waitForEvent('close')
    if (i % 2 === 0) await pop.locator('#reattachView').click()
    else await pop.locator('#closeView').click()
    await closed
  }
  const finalViews = await waitViews(env, v => v.active === 0 && v.pending === 0)
  assert.equal(finalViews.active, 0)
  assert.equal(finalViews.pending, 0)
  assert.ok(finalViews.closed >= cycles)
  assert.ok(finalViews.revoked >= 2)
  assert.equal(ctx.external(), 0)
  assert.deepEqual(errors, [])

  const wbEvidence = JSON.parse(readFileSync(join(output, 'windows-workbench.json'), 'utf8'))
  writeFileSync(join(output, 'windows.json'), JSON.stringify({
    pass: true,
    tests: 2,
    ...wbEvidence,
    revokedOnDisable: true,
    revokedOnUninstallReinstall: true,
    lateAttachBlocked: true,
    peerAppSaved: true,
    shellStorageHasDraft: false,
    repeatCycles: cycles,
    activeViewsAfterClose: finalViews.active,
    pendingViewsAfterClose: finalViews.pending,
    externalRequests: ctx.external() + wbEvidence.externalRequests
  }, null, 2) + '\n')
})

// Both calls are fast, so a click or a look rarely lands before they return. Holding them makes it certain.
test('S-10 / a review detaches while it is still being read, and the new window names its kind only once attached', { timeout: 90000 }, async t => {
  const ctx = await setup(t, './desktop/Longe.command')
  const { page, context, env, track, errors } = ctx
  const desk = appFrame(page), owner = page.locator('dialog.ownerSheet[open]')
  const detach = button(owner, '独立窗口审阅'), refused = owner.getByText(/系统阻止了打开新窗口/)
  await desk.locator('#input').waitFor()
  await waitForIframeHover(page, desk)
  const folder = join(ctx.dir, 'ProjectReview')
  await editAwaitingApproval({ page, desk, owner, model: await loopbackModel(t), folder })
  const reading = async () => {
    const read = await hold(page, (path, body) => path === '/api/authority' && body?.operation === 'review')
    await desk.locator('#confirm').click()
    await read.held
    await owner.getByRole('heading', { name: '正在核对…' }).waitFor()
    return read
  }

  // A refused window leaves this dialog as it was: the review still arrives and can be detached again.
  let read = await reading()
  await page.evaluate(() => { window.__origOpen = window.open; window.open = () => null })
  await detach.click()
  await refused.waitFor()
  assert.equal(await owner.getAttribute('aria-busy'), 'true')
  await page.evaluate(() => { window.open = window.__origOpen; delete window.__origOpen })
  read.release()
  await owner.getByRole('heading', { name: '核对文件修改' }).waitFor()
  assert.equal(await refused.isVisible(), true)
  assert.equal(await owner.getAttribute('aria-busy'), null)
  await waitViews(env, v => v.active === 0 && v.pending === 0)
  await button(owner, '关闭').click()
  await owner.waitFor({ state: 'hidden' })

  // The window opens although this page is still reading, and this dialog gives way to it.
  read = await reading()
  const attach = await hold(context, path => /^\/api\/views\/[a-f0-9]{32}\/attach$/.test(path))
  const [pop] = await Promise.all([context.waitForEvent('page'), detach.click()])
  track(pop)
  await owner.waitFor({ state: 'hidden' })

  // Until it is attached, the window does not know its kind and shows no empty label for it.
  await attach.held
  await pop.locator('#detachedBar').waitFor()
  assert.equal(await pop.locator('#detachedKind').isVisible(), false)
  attach.release()
  await pop.locator('#detachedKind').waitFor()
  assert.equal(await pop.locator('#detachedKind').textContent(), '待审操作')
  await pop.locator('dialog.ownerSheet[open]').getByRole('heading', { name: '核对文件修改' }).waitFor()

  // The late answer does not bring the dialog back here, and nothing was decided.
  read.release()
  await desk.locator('#confirm:enabled').waitFor()
  assert.equal(await owner.count(), 0)
  assert.match(await desk.locator('#phase').textContent(), /等待.*决定/)
  assert.match(readFileSync(join(folder, 'notice.md'), 'utf8'), /九点/)
  const closed = pop.waitForEvent('close')
  await button(pop.locator('dialog.ownerSheet[open]'), '关闭').click()
  await pop.locator('#closeView').click()
  await closed
  await waitViews(env, v => v.active === 0 && v.pending === 0)
  assert.equal(ctx.external(), 0)
  assert.deepEqual(errors, [])
})

// The new window's bar is usable before the window is attached. Holding a call keeps it in that moment.
test('S-10 / 「收回到主窗口」 brings the view back even when clicked before the new window is ready', { timeout: 90000 }, async t => {
  const ctx = await setup(t, './desktop/Longe.command')
  const { page, context, env, track, errors } = ctx
  const desk = appFrame(page), reader = page.locator('#helpReader[open]')
  const attaching = path => /^\/api\/views\/[a-f0-9]{32}\/attach$/.test(path)
  await desk.locator('#input').waitFor()
  await waitForIframeHover(page, desk)
  const detach = async (open, matches) => {
    const call = await hold(context, matches)
    const [pop] = await Promise.all([context.waitForEvent('page'), open()])
    track(pop)
    await call.held
    await pop.locator('#detachedBar').waitFor()
    return { pop, release: call.release, closed: pop.waitForEvent('close') }
  }
  const lesson = async () => {
    await page.locator('#settingsPage').waitFor()
    await reader.waitFor()
    assert.equal(await page.locator('#guideLesson').isVisible(), true)
    assert.match(await page.locator('#helpRule').textContent(), /10:10/)
  }
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator('#settingsTab-help').click()
  await page.locator('#helpReader.embeddedHelp').waitFor()
  await page.locator('#coverDetails').click()
  await page.locator('#helpChapters').getByRole('button', { name: '会议室练习' }).click()
  await page.locator('#guideLesson [data-gap="10"]').click()

  // Not attached yet: the window cannot say which view to return, so the click waits for that.
  let view = await detach(() => page.locator('#helpDetach').click(), attaching)
  await reader.waitFor({ state: 'hidden' })
  await view.pop.locator('#reattachView').dblclick()
  view.release()
  await view.closed
  await lesson()

  // Attached, but the chapter is not on screen yet: the one that was detached comes back, not a default.
  view = await detach(() => page.locator('#helpDetach').click(), path => path === '/api/preferences')
  await view.pop.locator('#detachedKind').waitFor()
  await view.pop.locator('#reattachView').click()
  await view.closed
  view.release()
  await lesson()

  // The Host refuses the window: it stays open with the reason, and the main window is left alone.
  view = await detach(() => page.locator('#helpDetach').click(), attaching)
  await view.pop.locator('#reattachView').click()
  const id = new URL(view.pop.url()).searchParams.get('view')
  assert.equal(await page.evaluate(async id => (await fetch('/api/views/' + id + '/close', {
    method: 'POST',
    headers: { 'X-Longe-Client': 'ui', Authorization: 'Bearer ' + sessionStorage.getItem('longe:session'), 'Content-Type': 'application/json' },
    body: JSON.stringify({ reason: 'window_closed' })
  })).status, id), 200)
  view.release()
  await view.pop.locator('#detachedBanner').waitFor()
  assert.equal(await view.pop.locator('#reattachView').isDisabled(), true)
  assert.equal(await reader.count(), 0)
  await view.pop.locator('#closeView').click()
  await view.closed
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })

  // A conversation comes back to the page it was detached from.
  view = await detach(() => detachActiveTab(page), attaching)
  await page.locator('#barBrand').click()
  await page.locator('#library').waitFor()
  await view.pop.locator('#reattachView').click()
  view.release()
  await view.closed
  await desk.locator('#input').waitFor()
  assert.equal(await page.locator('#library').isVisible(), false)

  await waitViews(env, v => v.active === 0 && v.pending === 0)
  assert.equal(ctx.external(), 0)
  assert.deepEqual(errors, [])
})
