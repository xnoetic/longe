import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

// D-127, Host R-103, S-108, A-187..A-191.
// Real Chromium E2E against the real Longe Host and real bundled apps (Skills, Shiye, Calendar, Workbench)
// plus shelf Notes app (generic DOM fallback):
// - A-187: Closing Skills Library shows NO modal; filter text is preserved across close/reopen and cleared when emptied.
// - A-188: Shiye note edits, Calendar journal/moment drafts, and generic Notes edits all survive modal-free close AND Host restart,
//          staying uncommitted (never polluting formal export) until saved or discarded.
// - A-189: When formal content changes elsewhere while a generic draft exists, reopen does NOT overwrite it and shows the conflict banner.
// - A-190: Expired page with fresh unpersisted edits triggers the failure-only close modal (留下 / 仍要关闭);
//          expired page with no fresh unpersisted edits closes directly with no modal.
// - A-191: Rapid Workbench close flushes last keystrokes cleanly; incognito unsent input never persists; zero browser storage leakage.
const report = join(root, 'artifacts/verification')
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const mainFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const mainPane = page => page.locator('#surface .appPane[data-slot="main"]:not([hidden])')
const deskTile = (page, name) => page.locator('#deskband .deskTile').filter({
  has: page.locator('.deskOpen b').getByText(name, { exact: true })
})

async function closeTab(page, name) {
  const tabBtn = page.locator('#opened').getByRole('button', { name: new RegExp(`^关闭${name}( · 已停止)?的页面$`) }).first()
  if (await tabBtn.isVisible().catch(() => false)) {
    await tabBtn.click()
  } else {
    await page.locator('#showPages').click()
    await page.locator('#pagesMenu').getByRole('button', { name: new RegExp(`^关闭${name}( · 已停止)?的页面$`) }).first().click()
  }
}

test('D-127 / App temporary drafts, modal-free close, cross-restart recovery, conflict banner & failure-only prompt', { timeout: 240000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-drafts-e2e-'))
  const ticket = join(dir, 'entry')
  const opener = join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open')
  writeFileSync(opener, '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener, 0o700)
  const env = {
    ...process.env,
    TMPDIR: dir,
    LONGE_DEV_HOME: join(dir, 'profile'),
    LONGE_TEST_FILE: ticket,
    LONGE_DEV_PREBUILT: '1',
    PATH: dir + ':' + process.env.PATH
  }
  const run = (...args) => {
    const proc = spawnSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8', timeout: 60000 })
    assert.equal(proc.status, 0, 'Command failed: ' + args.join(' ') + '\n' + (proc.stdout || proc.stderr).slice(0, 500))
    return JSON.parse(proc.stdout).result
  }
  let browser, context, page, running = false
  const outside = [], errors = []

  t.after(async () => {
    try {
      if (!t.passed && page) {
        await page.screenshot({ path: join(report, 'app-drafts-failure.png') }).catch(() => {})
        console.error('app-drafts errors:', errors)
      }
      await browser?.close()
    } finally {
      try { if (running) run('bash', 'build/local.sh', 'down') }
      finally { rmSync(dir, { recursive: true, force: true }) }
    }
  })

  const launchHost = () => {
    run('./desktop/Longe.command')
    running = true
    const entryUrl = readFileSync(ticket, 'utf8').trim()
    unlinkSync(ticket)
    return { entryUrl }
  }

  let { entryUrl } = launchHost()
  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  context = await browser.newContext({ locale: 'zh-CN', viewport: { width: 1400, height: 900 } })
  context.setDefaultTimeout(20000)
  await context.route('**/*', route => {
    const u = route.request().url()
    if (u.startsWith('http://127.0.0.1:') || u.startsWith('data:') || u.startsWith('blob:') || u === 'about:blank' || u === 'about:srcdoc')
      return route.continue()
    outside.push(u)
    return route.abort()
  })
  page = await context.newPage()
  page.on('pageerror', e => errors.push('pageerror: ' + e.message))

  await page.goto(entryUrl)
  await page.locator('#layout:not([hidden])').waitFor({ timeout: 30000 })
  await page.locator('#deskband').waitFor({ timeout: 30000 })

  // Wait for all three companion bundled apps to finish silent auto-install
  for (const name of ['技能库', '拾页笔记', '日历']) {
    await deskTile(page, name).waitFor({ timeout: 30000 })
  }

  // ---- A-187: Skills Library closes with ZERO modal, preserves non-empty filter, clears when emptied ----
  await deskTile(page, '技能库').locator('.deskOpen').click()
  const skillsFrame = mainFrame(page)
  await skillsFrame.locator('#filter').waitFor({ timeout: 20000 })
  await closeTab(page, '技能库')
  await page.waitForFunction(() => document.querySelectorAll('#surface .appPane[aria-label="技能库"]').length === 0)
  assert.ok(!await page.locator('#modal').isVisible(), 'Closing Skills Library must NOT show a modal')

  await deskTile(page, '技能库').locator('.deskOpen').click()
  await skillsFrame.locator('#filter').fill('草稿保留筛选词')
  await closeTab(page, '技能库')
  await page.waitForFunction(() => document.querySelectorAll('#surface .appPane[aria-label="技能库"]').length === 0)
  assert.ok(!await page.locator('#modal').isVisible(), 'Closing Skills Library with filter must NOT show a modal')

  await deskTile(page, '技能库').locator('.deskOpen').click()
  await skillsFrame.locator('#filter').waitFor()
  await skillsFrame.getByRole('button', { name: '清空筛选' }).waitFor()
  assert.equal(await skillsFrame.locator('#filter').inputValue(), '草稿保留筛选词')
  const clearedFilter = page.waitForResponse(r => r.url().endsWith('/api/draft') && r.request().postDataJSON().operation === 'clear')
  await skillsFrame.getByRole('button', { name: '清空筛选' }).click()
  await closeTab(page, '技能库')
  await page.waitForFunction(() => document.querySelectorAll('#surface .appPane[aria-label="技能库"]').length === 0)

  assert.ok((await clearedFilter).ok(), 'Clearing a restored filter must remove the saved draft')

  // ---- A-188a: Shiye Notes unsaved draft survives close & discard, and does NOT pollute formal content ----
  await deskTile(page, '拾页笔记').locator('.deskOpen').click()
  const shiyeFrame = mainFrame(page)
  await shiyeFrame.locator('#newBookBtn').waitFor({ timeout: 20000 })
  await shiyeFrame.locator('#newBookBtn').click()
  await shiyeFrame.locator('#newBookName').fill('草稿验收本')
  await shiyeFrame.locator('#confirmNewBook').click()
  await shiyeFrame.locator('#newNoteBtn:not([disabled])').waitFor()
  await shiyeFrame.locator('#newNoteBtn').click()
  await shiyeFrame.locator('#noteTitle').fill('第一章')
  await shiyeFrame.locator('#noteBody').fill('正式已保存正文V1')
  await shiyeFrame.locator('#saveBtn').click()
  await shiyeFrame.locator('#status').filter({ hasText: '已保存' }).waitFor()

  // Edit without saving and close immediately (NO modal!)
  await shiyeFrame.locator('#noteBody').fill('拾页未保存草稿V2')
  await closeTab(page, '拾页笔记')
  await page.waitForFunction(() => document.querySelectorAll('#surface .appPane[aria-label="拾页笔记"]').length === 0)
  assert.ok(!await page.locator('#modal').isVisible(), 'Closing Shiye with unsaved note must NOT show a modal')

  // Reopen Shiye -> draft restored, status dirty, discard button visible
  await deskTile(page, '拾页笔记').locator('.deskOpen').click()
  await shiyeFrame.locator('#noteBody').waitFor()
  await shiyeFrame.locator('#status').filter({ hasText: '已恢复未保存修改' }).waitFor()
  assert.equal(await shiyeFrame.locator('#noteBody').inputValue(), '拾页未保存草稿V2')
  assert.ok(await shiyeFrame.locator('#discardBtn').isVisible())

  // Discard reverts cleanly to formal V1
  await shiyeFrame.locator('#discardBtn').click()
  await shiyeFrame.locator('#status').filter({ hasText: '已放弃未保存修改' }).waitFor()
  assert.equal(await shiyeFrame.locator('#noteBody').inputValue(), '正式已保存正文V1')

  // Now create a cross-restart draft in Shiye and close
  await shiyeFrame.locator('#noteBody').fill('拾页跨重启草稿V3')
  await closeTab(page, '拾页笔记')
  await page.waitForFunction(() => document.querySelectorAll('#surface .appPane[aria-label="拾页笔记"]').length === 0)

  // ---- A-188b: Calendar unsaved journal + moment input survive close with zero modal ----
  await deskTile(page, '日历').locator('.deskOpen').click()
  const calFrame = mainFrame(page)
  await calFrame.locator('#journalBody:not([readonly])').waitFor({ timeout: 20000 })
  await calFrame.locator('#dayTitleInput').fill('未保存日志标题')
  await calFrame.locator('#journalBody').fill('日历未保存日志正文')
  await calFrame.locator('#momentInput').fill('还没回车的闪念')
  await closeTab(page, '日历')
  await page.waitForFunction(() => document.querySelectorAll('#surface .appPane[aria-label="日历"]').length === 0)
  assert.ok(!await page.locator('#modal').isVisible(), 'Closing Calendar with unsaved journal must NOT show a modal')

  await deskTile(page, '日历').locator('.deskOpen').click()
  await calFrame.locator('#journalBody').waitFor()
  await calFrame.locator('#statusLine').filter({ hasText: '已恢复未保存草稿' }).waitFor()
  assert.equal(await calFrame.locator('#dayTitleInput').inputValue(), '未保存日志标题')
  assert.equal(await calFrame.locator('#journalBody').inputValue(), '日历未保存日志正文')
  assert.equal(await calFrame.locator('#momentInput').inputValue(), '还没回车的闪念')
  await calFrame.locator('#discardDraftBtn').click()
  await calFrame.locator('#statusLine').filter({ hasText: '已放弃草稿' }).waitFor()
  assert.equal(await calFrame.locator('#journalBody').inputValue(), '')
  await calFrame.locator('#momentInput').fill('')
  await closeTab(page, '日历')
  await page.waitForFunction(() => document.querySelectorAll('#surface .appPane[aria-label="日历"]').length === 0)

  // ---- A-188c, A-189, A-190: Generic DOM fallback on shelf Notes app + conflict banner + expired failure-only modal ----
  await page.locator('#deskband').getByRole('button', { name: '添加应用' }).click()
  const shelfNotes = page.locator('#modal .shelfRow').filter({ has: page.locator('b').getByText('随记', { exact: true }) })
  await shelfNotes.getByRole('button', { name: '装上' }).click()
  await page.locator('#modal').getByRole('button', { name: '确认安装' }).click()
  await page.locator('#modal').waitFor({ state: 'hidden' })
  await deskTile(page, '随记').waitFor({ timeout: 20000 })

  await deskTile(page, '随记').locator('.deskOpen').click()
  const notesFrame = mainFrame(page)
  await notesFrame.getByText('已打开', { exact: true }).waitFor()
  await notesFrame.getByLabel('正文').fill('随记正式版本一')
  await notesFrame.locator('#save').click()
  await notesFrame.getByText('已保存', { exact: true }).waitFor()

  // A-188..191. Delay one write until the user has continued typing. Closing
  // must persist the last edit, and must not include private controls.
  await notesFrame.getByLabel('正文').evaluate(el => {
    for (const [name, attrs] of [['password',{type:'password'}], ['otp',{autocomplete:'one-time-code'}], ['private',{'data-longe-no-draft':''}]]) {
      const field = document.createElement('input')
      field.id = name
      for (const [key, value] of Object.entries(attrs)) field.setAttribute(key, value)
      el.after(field)
      field.value = '不该暂存的内容-' + name
      field.dispatchEvent(new Event('input',{bubbles:true}))
    }
  })
  const held = Promise.withResolvers(), resume = Promise.withResolvers(), writes = []
  const holdWrite = async route => {
    const body = route.request().postDataJSON()
    if (body.operation === 'write') {
      writes.push(body.payload)
      if (writes.length === 1) { held.resolve(); await resume.promise }
    }
    await route.continue()
  }
  await page.route('**/api/draft', holdWrite)
  try {
    await notesFrame.getByLabel('正文').fill('随记未保存')
    await held.promise
    await notesFrame.getByLabel('正文').fill('随记未保存通用草稿')
    await closeTab(page, '随记')
  } finally { resume.resolve() }
  await page.waitForFunction(() => document.querySelectorAll('#surface .appPane[aria-label="随记"]').length === 0)
  assert.ok(!await page.locator('#modal').isVisible(), 'Closing shelf Notes must NOT show a modal')
  await page.unroute('**/api/draft', holdWrite)
  assert.ok(writes.length >= 2)
  assert.ok(writes.at(-1).includes('随记未保存通用草稿'))
  assert.ok(writes.every(payload => !payload.includes('不该暂存的内容')))

  // A-188. Use the same export action and file a user receives.
  await page.locator('#openApps').click()
  const notesRow = page.locator('#list .row').filter({ hasText: '随记' })
  await notesRow.getByRole('button', { name: '管理随记' }).click()
  const download = page.waitForEvent('download')
  await page.locator('#modal').getByRole('button', { name: '导出数据', exact: true }).click()
  assert.equal(readFileSync(await (await download).path(), 'utf8'), '随记正式版本一')
  await page.keyboard.press('Escape')

  // Reopen Notes from the visible library after exporting.
  await notesRow.getByRole('button', { name:'打开', exact:true }).click()
  await notesFrame.getByText('有修改未保存', { exact: true }).waitFor()
  assert.equal(await notesFrame.getByLabel('正文').inputValue(), '随记未保存通用草稿')

  // A-189. Another real window saves a new formal version while the first is still open.
  // Its clear/write requests must never destroy a scratchpad that only the first window saw.
  const other = await context.newPage()
  other.on('pageerror', e => errors.push('second window: ' + e.message))
  await other.goto(launchHost().entryUrl)
  await deskTile(other, '随记').locator('.deskOpen').click()
  const otherNotes = mainFrame(other)
  await otherNotes.getByText('已打开', { exact: true }).waitFor()
  assert.equal(await otherNotes.getByLabel('正文').inputValue(), '随记正式版本一')
  await closeTab(page, '随记')
  await page.locator('.appPane[aria-label="随记"]').waitFor({ state: 'detached' })
  await otherNotes.getByLabel('正文').fill('别处更新的正式版本二')
  await otherNotes.locator('#save').click()
  await otherNotes.getByText('已保存', { exact: true }).waitFor()
  await closeTab(other, '随记')
  await other.locator('.appPane[aria-label="随记"]').waitFor({ state: 'detached' })
  await other.close()

  await deskTile(page, '随记').locator('.deskOpen').click()
  await notesFrame.getByText('已打开', { exact: true }).waitFor()
  const conflictBanner = mainPane(page).locator('.draftConflict')
  await conflictBanner.waitFor({ state: 'visible', timeout: 10000 })
  assert.equal(await notesFrame.getByLabel('正文').inputValue(), '别处更新的正式版本二', 'Conflict must NEVER silently overwrite newer formal content')
  await page.screenshot({ path:join(report, 'draft-conflict.png') })
  await conflictBanner.getByRole('button', { name: '恢复到编辑区' }).click()
  await notesFrame.getByText('有修改未保存', { exact:true }).waitFor()
  assert.equal(await notesFrame.getByLabel('正文').inputValue(), '随记未保存通用草稿')
  await closeTab(page, '随记')
  await page.locator('.appPane[aria-label="随记"]').waitFor({ state:'detached' })
  await deskTile(page, '随记').locator('.deskOpen').click()
  await notesFrame.getByText('有修改未保存', { exact:true }).waitFor()
  await conflictBanner.getByRole('button', { name: '放弃草稿' }).click()
  await conflictBanner.waitFor({ state: 'hidden' })
  assert.equal(await notesFrame.getByLabel('正文').inputValue(), '别处更新的正式版本二')
  await notesFrame.getByText('已打开', { exact:true }).waitFor()

  // A-190: Disable Notes while open -> typing new text into expired page triggers failure-only close modal (留下 / 仍要关闭)
  const storedBeforeStop = page.waitForResponse(r => r.url().endsWith('/api/draft') &&
    r.request().postDataJSON().payload?.includes('停用前已暂存草稿'))
  await notesFrame.getByLabel('正文').fill('停用前已暂存草稿')
  assert.ok((await storedBeforeStop).ok())
  // Disable via management without closing the open Notes page
  await page.locator('#openApps').click()
  await notesRow.getByRole('button', { name: '管理随记' }).click()
  await page.locator('#modal').getByRole('button', { name: '停用' }).click()
  await page.locator('#modal').getByRole('button', { name: '确认停用' }).click()
  await page.locator('#modal').waitFor({ state: 'hidden' })

  // Switch back to the expired Notes tab and type new unpersisted text
  await page.locator('#opened .placeName').filter({ hasText: '随记 · 已停止' }).click()
  await mainPane(page).locator('.pageWarning').waitFor({ state: 'visible' })
  await notesFrame.getByLabel('正文').fill('停用后新打的无法落盘文字')
  await closeTab(page, '随记')
  // Failure-only modal MUST appear
  await page.locator('#modal').waitFor({ state: 'visible' })
  await page.locator('#modal').getByText('「随记」有内容未能暂存').waitFor()
  assert.equal(await page.locator('#modal :focus').textContent(), '留下')
  await page.screenshot({ path:join(report, 'draft-failed.png') })
  await page.locator('#modal').getByRole('button', { name: '留下' }).click()
  await page.locator('#modal').waitFor({ state: 'hidden' })
  assert.equal(await notesFrame.getByLabel('正文').inputValue(), '停用后新打的无法落盘文字')
  // Confirm forced close
  await closeTab(page, '随记')
  await page.locator('#modal').waitFor({ state: 'visible' })
  await page.locator('#modal').getByRole('button', { name: '仍要关闭' }).click()
  await page.locator('#modal').waitFor({ state: 'hidden' })
  await page.waitForFunction(() => document.querySelectorAll('#surface .appPane[aria-label="随记"]').length === 0)

  // Re-enable Notes -> pre-disable scratchpad ('停用前已暂存草稿') is recovered!
  await page.locator('#openApps').click()
  await page.locator('#list .row').filter({ hasText: '随记' }).getByRole('button', { name: '管理随记' }).click()
  await page.locator('#modal').getByRole('button', { name: '启用' }).click()
  await page.locator('#modal').getByRole('button', { name: '确认启用' }).click()
  await page.locator('#modal').waitFor({ state: 'hidden' })
  await page.locator('#list .row').filter({ hasText: '随记' }).getByRole('button', { name: '打开' }).click()
  await notesFrame.getByText('有修改未保存', { exact: true }).waitFor()
  assert.equal(await notesFrame.getByLabel('正文').inputValue(), '停用前已暂存草稿')
  await closeTab(page, '随记')
  await page.waitForFunction(() => document.querySelectorAll('#surface .appPane[aria-label="随记"]').length === 0)

  // ---- A-191: Workbench normal rapid close flushes draft immediately; zero browser storage leakage ----
  await page.locator('#opened .placeName').filter({ hasText: 'Agent 工作台' }).click()
  const wbFrame = mainFrame(page)
  await wbFrame.locator('#input').waitFor({ timeout: 20000 })
  // A-192. The Host knows it is still writing. A slow response is not a failed write.
  // Delay only the real receipt, past the iframe response limit, without delaying input.
  let initialWrites = 0
  const slowReceipt = async route => {
    const request = route.request().postDataJSON()
    const text = request.operation === 'create' ? request.input?.initialDraft : request.operation === 'draft' ? request.input?.text : null
    if (text !== '工作台极速关闭不丢字') return route.continue()
    initialWrites++
    const response = await route.fetch()
    await new Promise(resolve => setTimeout(resolve, 1700))
    await route.fulfill({ response })
  }
  await page.route('**/api/service', slowReceipt)
  await wbFrame.locator('#input').fill('工作台极速关闭不丢字')
  // Close IMMEDIATELY without waiting 280ms
  await closeTab(page, 'Agent 工作台')
  await page.waitForFunction(() => document.querySelectorAll('#surface .appPane[aria-label="Agent 工作台"]').length === 0)
  await page.unroute('**/api/service', slowReceipt)
  assert.equal(initialWrites, 1, 'Close and debounce must not write the first draft twice')
  assert.ok(!await page.locator('#modal').isVisible(), 'Closing Workbench must NOT show a modal')

  // Verify ZERO draft content exists anywhere in browser localStorage or sessionStorage!
  const browserStorageDump = await page.evaluate(() =>
    JSON.stringify({ local: { ...localStorage }, session: { ...sessionStorage } }))
  for (const secret of ['草稿保留筛选词', '拾页跨重启草稿V3', '随记未保存通用草稿', '停用前已暂存草稿', '工作台极速关闭不丢字']) {
    assert.ok(!browserStorageDump.includes(secret), 'Browser storage leaked draft text: ' + secret)
  }

  // ---- Cross-restart check: shut down Host completely, relaunch, and verify Shiye & Workbench drafts survive ----
  await page.close()
  run('bash', 'build/local.sh', 'down')
  running = false
  ;({ entryUrl } = launchHost())
  page = await context.newPage()
  page.on('pageerror', e => errors.push('pageerror: ' + e.message))
  await page.goto(entryUrl)
  await page.locator('#layout:not([hidden])').waitFor({ timeout: 30000 })

  // Workbench auto-opens with the rapidly flushed draft still intact (wait for boot() to load recent session).
  const wbAfterRestart = mainFrame(page)
  await wbAfterRestart.locator('#input').waitFor({ timeout: 20000 })
  await wbAfterRestart.locator('#input').evaluate(async el => {
    for (let i = 0; i < 200 && el.value !== '工作台极速关闭不丢字'; i++) {
      await new Promise(r => setTimeout(r, 50))
    }
  })
  assert.equal(await wbAfterRestart.locator('#input').inputValue(), '工作台极速关闭不丢字')

  // ---- A-191: Workbench incognito session must NEVER persist unsent drafts to disk ----
  await wbAfterRestart.locator('#more').click()
  await wbAfterRestart.getByRole('menuitem', { name: '新建无痕会话（零记忆）' }).click()
  await wbAfterRestart.locator('#incognitoBadge:not([hidden])').waitFor({ timeout: 15000 })
  const incognitoSecret = '无痕机密绝不落盘_D127'
  await wbAfterRestart.locator('#input').fill(incognitoSecret)
  await page.waitForTimeout(450)
  await closeTab(page, 'Agent 工作台')
  await page.waitForFunction(() => document.querySelectorAll('#surface .appPane[aria-label="Agent 工作台"]').length === 0)
  assert.ok(!await page.locator('#modal').isVisible(), 'Closing incognito Workbench must NOT show a modal')
  // A-191. Journal entries carry base64-encoded JSON, including escaped Unicode.
  // A normal draft is the positive control for the same decoder and profile.
  const profile = join(dir, 'profile')
  const events = readdirSync(profile, { recursive:true }).filter(file => file.endsWith('.events'))
    .flatMap(file => readFileSync(join(profile, file), 'utf8').trim().split('\n').filter(Boolean))
    .map(line => JSON.parse(Buffer.from(JSON.parse(line).payload, 'base64').toString('utf8')))
  const journal = JSON.stringify(events)
  assert.ok(journal.includes('工作台极速关闭不丢字'), 'The normal draft must be visible in the journal')
  assert.ok(!journal.includes(incognitoSecret), 'An unsent incognito draft reached the journal')
  const browserStorageDump2 = await page.evaluate(() =>
    JSON.stringify({ local: { ...localStorage }, session: { ...sessionStorage } }))
  assert.ok(!browserStorageDump2.includes(incognitoSecret), 'Browser storage leaked incognito draft text')

  // Shiye cross-restart draft V3 is STILL recovered automatically!
  await page.locator('#list .row').filter({ hasText: '拾页笔记' }).getByRole('button', { name: '打开' }).click()
  const shiyeAfterRestart = mainFrame(page)
  await shiyeAfterRestart.locator('#status').filter({ hasText: '已恢复未保存修改' }).waitFor({ timeout: 20000 })
  assert.equal(await shiyeAfterRestart.locator('#noteBody').inputValue(), '拾页跨重启草稿V3')

  assert.deepEqual(outside, [], 'Unexpected external requests: ' + outside.join(', '))
  assert.deepEqual(errors, [], 'Page errors: ' + errors.join('; '))
})
