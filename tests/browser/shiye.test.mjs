import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { launchShiyeHost, report, variant } from './shiye-host.mjs'

// M6 #136, D-64 third point, D-68, D-71 §7, D-99, D-105, M15 #332 (D-116 M15-5).
// Real browser E2E over the real Host, shell, bundled worker-backed Shiye, legacy pure-page Shiye migration,
// corrupted-draft interception, 300,000-char chunked save & R-43 ZIP export, window-closed single-book grant,
// cross-window revoke and disable/uninstall/reinstall lifecycle.
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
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

async function waitForBooks(sheet) {
  try {
    await sheet.locator('input[value="bk_valley_alpha001"]').waitFor()
  } catch (cause) {
    const providers = await sheet.locator('input[name="resourceProvider"]').count()
    const warning = await sheet.locator('.ownerWarning').allTextContents()
    throw new Error(`拾页目录未加载，候选应用 ${providers} 个，提示 ${warning.join('、').slice(0, 96) || '无'}`, { cause })
  }
}

async function press(page, target) {
  for (let i = 0; i < 100; i++) {
    await target.hover({ position: { x: 4 + i % 2, y: 4 } })
    if (await target.evaluate(el => el.matches(':hover'))) return target.click()
    await page.waitForTimeout(50)
  }
  assert.fail('The application frame never received the pointer')
}

test('M6 #136 + M15 #332 / Bundled Shiye worker, legacy migration, 300k note, closed-window grant & lifecycle' + variant, { timeout: 240000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-shiye-e2e-'))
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

  host = await launchShiyeHost(env, run)
  const { origin } = host
  const seeded = run('./lg', 'data', 'seed', 'shiye', '--write')
  assert.equal(seeded.bundled, true)
  assert.equal(seeded.workerProcess, true)
  assert.equal(seeded.interface, 'longe.resource.read@1')
  const legacyShiyePkg = JSON.parse(readFileSync(seeded.legacyPackage, 'utf8'))
  const seedData = JSON.parse(readFileSync(seeded.seedFile, 'utf8'))
  const corruptedDraft = readFileSync(seeded.corruptedSeedFile, 'utf8')

  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 860 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  ctx.setDefaultTimeout(15000)
  ctx.on('page', p => p.on('pageerror', e => errors.push(e.message)))
  await ctx.route('**/*', route => {
    if (new URL(route.request().url()).origin === origin) return route.continue()
    outside.push(route.request().url())
    return route.abort()
  })

  const page = await ctx.newPage()
  let pauseNextChunk
  await page.routeWebSocket(/.*/, ws => {
    const server = ws.connectToServer()
    ws.onMessage(message => {
      const data = pauseNextChunk && JSON.parse(String(message))
      const input = data?.operation === 'note' ? JSON.parse(data.input) : null
      if (input?.from > 0 && input.noteId === pauseNextChunk.noteId) {
        pauseNextChunk.resolve(() => server.send(message))
        pauseNextChunk = null
      } else server.send(message)
    })
  })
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

  // Install bundled Workbench and bundled Shiye (which gets default wiring longe.resource.read@1 via R-35).
  const cat = await trusted(page, '/api/catalogue')
  const wbEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.workbench')
  const shiyeEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.shiye')
  assert.ok(wbEntry && shiyeEntry, 'Catalogue must include bundled workbench and bundled Shiye')
  let state1 = await trusted(page, '/api/state')
  if (!state1.applications.some(a => a.key === wbEntry.key)) await installBundle(wbEntry.bundle)
  if (!state1.applications.some(a => a.key === shiyeEntry.key)) await installBundle(shiyeEntry.bundle)
  const shiyeKey = shiyeEntry.key

  // Verify default wiring for bundled Shiye is active without manual confirm!
  const wiringInit = await trusted(page, '/api/wiring')
  const defaultRow = wiringInit.rows.find(r => r.interface === 'longe.resource.read@1' && r.provider?.key === shiyeKey)
  assert.ok(defaultRow?.code === 'OK' || defaultRow?.code === 'NO_APP', 'unexpected wiring code: ' + defaultRow?.code)
  assert.equal(defaultRow?.default, true)

  // Install legacy-identity pure-page Shiye and first seed a 1-char corrupted draft to test R-9 interception.
  const legacyKey = await installBundle(legacyShiyePkg)
  assert.notEqual(legacyKey, shiyeKey)
  const legOpen = await trusted(page, `/api/open/${legacyKey}`)
  await trusted(page, '/api/call', {
    key: legacyKey, generation: legOpen.generation, token: legOpen.token,
    operation: 'data.write',
    edit: { text: corruptedDraft, revision: 0, generation: legOpen.generation }
  })
  const badMig = await trusted(page, '/api/shiye/migrate', { sourceKey: legacyKey, targetKey: shiyeKey })
  assert.equal(badMig.ok, false)
  assert.equal(badMig.corrupted, true)

  // Now seed the valid 3-book legacy draft (two same-name "山谷书店" + "秋日手札").
  await trusted(page, '/api/call', {
    key: legacyKey, generation: legOpen.generation, token: legOpen.token,
    operation: 'data.write',
    edit: { text: JSON.stringify(seedData), revision: 1, generation: legOpen.generation }
  })

  // Open bundled Shiye in the real Host UI -> one-time migration prompt MUST appear!
  await page.reload()
  await page.locator('#list').waitFor()
  const bundledCard = page.locator(`#list article[data-key="${shiyeKey}"]`)
  const openBundledBtn = (await bundledCard.count())
    ? bundledCard.getByRole('button', { name: '打开', exact: true })
    : page.locator('#list article').filter({ has: page.getByRole('heading', { name: '拾页笔记', exact: true }) }).first().getByRole('button', { name: '打开', exact: true })
  await openBundledBtn.click()
  const shFrame = appFrame(page)
  await shFrame.locator('#migrateBanner').waitFor({ state: 'visible' })

  // Click 「把旧笔记搬过来」 -> Host trusted migration dialog opens -> confirm migration!
  await press(page, shFrame.locator('#migrateNowBtn'))
  const hostModal = page.locator('#modal[open]')
  await hostModal.getByText('搬运旧拾页笔记').waitFor()
  await hostModal.getByText('山谷书店').first().waitFor()
  await hostModal.getByText('秋日手札').waitFor()
  await hostModal.getByRole('button', { name: '确认搬运', exact: true }).click()
  await hostModal.getByText(/搬运完成/).waitFor({ timeout: 20000 })
  await hostModal.locator('#actions').getByRole('button', { name: '关闭', exact: true }).click()
  await hostModal.waitFor({ state: 'hidden' })

  // Dismiss the one-time banner -> hides banner while keeping 「搬运旧笔记…」 in topbar!
  await press(page, shFrame.locator('#dismissMigrateBtn'))
  await shFrame.locator('#migrateBanner').waitFor({ state: 'hidden' })
  await shFrame.locator('#openMigrateBtn').waitFor({ state: 'visible' })

  // Migrated books and same-name suffix indicators must be visible!
  await shFrame.getByText('冬季书单').waitFor()
  await shFrame.getByText('同名 #pha001').waitFor()
  await shFrame.getByText('同名 #ta0002').waitFor()
  await page.screenshot({ path: join(report, 'shiye-app-light.png') })

  // Verify rename keeps opaque bookId stable across save!
  assert.equal((await shFrame.locator('#bookIdTag').innerText()).trim(), 'bk_valley_alpha001')
  await shFrame.locator('#bookNameInput').fill('山谷书店·北街')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()
  assert.equal((await shFrame.locator('#bookIdTag').innerText()).trim(), 'bk_valley_alpha001')
  await shFrame.locator('#bookNameInput').fill('山谷书店')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()
  assert.equal((await shFrame.locator('#bookIdTag').innerText()).trim(), 'bk_valley_alpha001')

  // Verify 300,000-char long note chunked save via real UI & R-43 ZIP export!
  await press(page, shFrame.locator('#newNoteBtn'))
  await shFrame.locator('#noteTitle').fill('三十万字书稿')
  const headMark = '【长稿开头-E2E-300K】'
  const tailMark = '【长稿结尾-E2E-300K】'
  const longText = headMark + '页'.repeat(300000 - headMark.length - tailMark.length) + tailMark
  await shFrame.locator('#noteBody').evaluate((ta, text) => {
    ta.value = text
    ta.dispatchEvent(new Event('input', { bubbles: true }))
  }, longText)
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor({ timeout: 30000 })
  await shFrame.locator('#noteChars').getByText('300,000 字').waitFor()

  // Text typed while a save is on its way stays unsaved, and going to another note saves it first.
  const bodyOf = frame => frame.locator('#noteBody').evaluate(ta => ta.value)
  const write = (frame, text) => frame.locator('#noteBody').evaluate((ta, value) => {
    ta.value += value
    ta.dispatchEvent(new Event('input', { bubbles: true }))
  }, text)
  await shFrame.locator('#noteBody').evaluate(ta => {
    ta.value += '第一句'
    ta.dispatchEvent(new Event('input', { bubbles: true }))
    document.getElementById('saveBtn').click()
    ta.value += '第二句'
    ta.dispatchEvent(new Event('input', { bubbles: true }))
  })
  await shFrame.locator('#status').getByText('有修改未保存').waitFor()
  await shFrame.locator('#saveBtn:enabled').waitFor({ timeout: 30000 })
  assert.ok((await bodyOf(shFrame)).endsWith('第一句第二句'))
  const other = shFrame.locator('#noteList .rowItem').filter({ hasNotText: '三十万字书稿' }).first()
  await press(page, other)
  await shFrame.locator('#noteTitle').evaluate(async el => {
    for (let i = 0; el.value === '三十万字书稿' && i < 600; i++) await new Promise(r => setTimeout(r, 50))
  })
  await press(page, shFrame.locator('#noteList .rowItem').filter({ hasText: '三十万字书稿' }))
  await shFrame.locator('#noteChars').getByText('300,006 字').waitFor({ timeout: 30000 })
  assert.ok((await bodyOf(shFrame)).endsWith('第一句第二句'))

  const longId = (await shFrame.locator('#noteIdTag').innerText()).trim()
  const longRow = frame => frame.locator(`#noteList [data-note-id="${longId}"]`).filter({ hasText: '三十万字书稿' })

  // The same note changed in a second window: neither text is lost.
  await press(page, shFrame.locator('#newNoteBtn'))
  await shFrame.locator('#noteTitle').fill('两处同改')
  await shFrame.locator('#noteBody').fill('原文')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()
  // Written first: a page with nothing unsaved takes in the other save by itself, and there is no conflict.
  await write(shFrame, '，甲处添')
  run('./desktop/应用管理.command')
  const rival = await ctx.newPage()
  await rival.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await rival.locator(`#list article[data-key="${shiyeKey}"]`).getByRole('button', { name: '打开', exact: true }).click()
  const rivalFrame = appFrame(rival)
  await press(rival, rivalFrame.locator('#noteList .rowItem').filter({ hasText: '两处同改' }))
  await rivalFrame.locator('#noteChars').getByText('2 字', { exact: true }).waitFor()
  await write(rivalFrame, '，乙处添')
  await press(rival, rivalFrame.locator('#saveBtn'))
  await rivalFrame.locator('#status').getByText('已保存').waitFor()

  // R-2 / A-21: prepare the draft before the first window changes the book again.
  // A clean second window can refresh its list on focus after the conflict save.
  assert.equal((await rivalFrame.locator('#bookIdTag').innerText()).trim(), 'bk_valley_alpha001')
  await press(rival, longRow(rivalFrame))
  await rivalFrame.locator('#noteChars').getByText('300,006 字').waitFor()
  assert.equal((await rivalFrame.locator('#noteIdTag').innerText()).trim(), longId)
  const revised = '新版' + longText + '第一句第二句末尾'
  await rivalFrame.locator('#noteBody').fill(revised)
  await rivalFrame.locator('#saveBtn:enabled').waitFor()

  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('两份都留').waitFor()
  assert.equal(await bodyOf(shFrame), '原文，甲处添')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()
  const twins = shFrame.locator('#noteList .rowItem').filter({ hasText: '两处同改' })
  assert.equal(await twins.count(), 2)
  // R-2: both notes have the same title, length and save status. Wait for the
  // editor's loaded ID, not the list selection that changes before the read.
  const twinIds = await twins.evaluateAll(rows => rows.map(row => row.dataset.noteId))
  assert.equal(new Set(twinIds).size, 2)
  const kept = new Set()
  for (const noteId of twinIds) {
    assert.ok(noteId)
    await press(page, shFrame.locator(`#noteList [data-note-id="${noteId}"]`))
    await shFrame.locator('#noteIdTag').getByText(noteId, { exact: true }).waitFor()
    await shFrame.locator('#noteChars').getByText('6 字', { exact: true }).waitFor()
    await shFrame.locator('#status').getByText('已保存').waitFor()
    kept.add(await bodyOf(shFrame))
  }
  assert.deepEqual(kept, new Set(['原文，甲处添', '原文，乙处添']))

  // R-2 / A-21: another window replaces both ends between two reads of the same note.
  const paused = new Promise(resolve => { pauseNextChunk = { noteId: longId, resolve } })
  await press(page, longRow(shFrame))
  const resume = await paused
  await press(rival, rivalFrame.locator('#saveBtn'))
  await rivalFrame.locator('#status').getByText('已保存').waitFor()
  resume()
  await shFrame.locator('#status').getByText('已保存').waitFor()
  assert.ok(await bodyOf(shFrame) === revised, 'Opening a note must never mix two versions')
  await rival.close()

  async function setTheme(target, toDark) {
    await target.locator('#arrange').click()
    await target.locator('#settingsPage').waitFor()
    await target.locator(toDark ? '#themeDark' : '#themeLight').click()
    await target.keyboard.press('Escape')
    await target.locator('#settingsPage').waitFor({ state: 'hidden' })
  }
  async function startPractice(target, continueLast = false) {
    await target.locator('#openSettings').click()
    await target.locator('#settingsPage').waitFor()
    await target.locator('#settingsTab-help').click()
    await target.locator('#helpReader.embeddedHelp').waitFor()
    if (await target.locator('#coverDetails').isVisible().catch(() => false))
      await target.locator('#coverDetails').click()
    await target.locator('#helpChapters').getByRole('button', { name: '会议室练习' }).click()
    await target.locator('#guideLesson').waitFor()
    const btn = continueLast
      ? target.locator('#helpPracticeSessions .helpPracticeRow').first()
      : target.locator('#startWorkbenchPractice')
    await btn.waitFor()
    await btn.click()
    await target.locator('#settingsPage').waitFor({ state: 'hidden' })
  }

  // Capture Shiye dark theme screenshot following Longe's own theme toggle.
  await setTheme(page, true)
  await page.waitForTimeout(200)
  await page.screenshot({ path: join(report, 'shiye-app-dark.png') })
  await setTheme(page, false)

  // Switch page to Workbench (leaving ZERO open Shiye windows -> tests worker-backed closed-window reads!).
  await startPractice(page)
  const wbFrame = appFrame(page)
  await wbFrame.locator('#add').waitFor()

  // Opening Shiye must NOT have auto-granted anything to the Agent.
  assert.ok(await wbFrame.locator('#resourceChip').isHidden().catch(() => true))

  // Open trusted resourceGrant dialog via + menu -> 授权外部资料….
  await press(page, wbFrame.locator('#add'))
  await press(page, wbFrame.getByText('授权外部资料…'))
  const sheet = page.locator('dialog.ownerSheet')
  await sheet.getByRole('heading', { name: '授权外部只读资料' }).waitFor()
  await waitForBooks(sheet)
  const modalText = await sheet.innerText()
  assert.ok(modalText.includes('已交给外部模型的内容无法追回。'))
  assert.ok(modalText.includes('bk_valley_alpha001'))
  assert.ok(modalText.includes('bk_valley_beta0002'))
  assert.ok(modalText.includes('同名区分'))
  assert.ok(modalText.includes('后台程序已就绪'))
  assert.ok(!modalText.includes('「」'))
  const confirmOnce = sheet.getByRole('button', { name: '授权只读一次' })
  assert.equal(await confirmOnce.isDisabled(), true)
  assert.equal(await sheet.locator('input[name=resourceContainer]:checked').count(), 0)
  await sheet.locator('input[value="bk_valley_alpha001"]').press('Space')
  assert.equal(await confirmOnce.isEnabled(), true)
  await page.screenshot({ path: join(report, 'shiye-grant-light.png') })

  // Authorize alpha explicitly (one-time receipt).
  await sheet.locator('input[value="bk_valley_alpha001"]').check()
  await sheet.getByRole('button', { name: '授权只读一次' }).click()
  await sheet.waitFor({ state: 'hidden' })
  await wbFrame.locator('#resourceChip').waitFor({ state: 'visible' })
  assert.ok((await wbFrame.locator('#resourceChip').innerText()).includes('只读一次'))

  // Cross-window revoke from a second authenticated owner window on the same session!
  const openWindow = async () => {
    run('./desktop/应用管理.command')
    const p = await ctx.newPage()
    await p.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
    await p.locator('#list').waitFor()
    return p
  }
  const page2 = await openWindow()
  await page2.locator('#list article').filter({ has: page2.getByRole('heading', { name: 'Agent 工作台', exact: true }) })
    .getByRole('button', { name: '打开', exact: true }).click()
  await appFrame(page2).locator('#add').waitFor()
  await startPractice(page2, true)
  const wbFrame2 = appFrame(page2)
  await wbFrame2.locator('#clearResource').waitFor({ state: 'visible' })
  await press(page2, wbFrame2.locator('#clearResource'))
  const sheet2 = page2.locator('dialog.ownerSheet')
  await sheet2.getByRole('heading', { name: /外部只读资料授权/ }).waitFor()
  assert.ok((await sheet2.innerText()).includes('已交给外部模型的内容无法追回。'))
  await sheet2.getByRole('button', { name: '撤回授权' }).click()
  await sheet2.waitFor({ state: 'hidden' })
  await page2.close()

  // Verify original window reflects revocation.
  await wbFrame.locator('#resourceChip[data-status="revoked"], #resourceChip[hidden]').first().waitFor({ timeout: 10000 }).catch(async () => {
    await page.reload()
    await page.locator('#list').waitFor()
    await page.locator('#list article').filter({ has: page.getByRole('heading', { name: 'Agent 工作台', exact: true }) })
      .getByRole('button', { name: '打开', exact: true }).click()
    await appFrame(page).locator('#add').waitFor()
  })
  const wbAfter = appFrame(page)
  const chipHidden = await wbAfter.locator('#resourceChip').isHidden().catch(() => true)
  const chipText = chipHidden ? '' : await wbAfter.locator('#resourceChip').innerText()
  assert.ok(chipHidden || chipText.includes('已撤回'))

  // Capture dark mode resourceGrant dialog screenshot too, then re-grant alpha and summarize WITH SHIYE WINDOW CLOSED!
  await setTheme(page, true)
  await press(page, wbAfter.locator('#add'))
  await press(page, wbAfter.getByText('授权外部资料…'))
  await waitForBooks(sheet)
  assert.equal(await confirmOnce.isDisabled(), true)
  await page.setViewportSize({ width: 390, height: 844 })
  assert.ok(await sheet.evaluate(el => el.scrollWidth <= el.clientWidth + 1))
  await page.screenshot({ path: join(report, 'shiye-grant-dark.png') })
  await page.setViewportSize({ width: 1280, height: 860 })
  await sheet.locator('input[value="bk_valley_alpha001"]').check()
  await sheet.getByRole('button', { name: '授权只读一次' }).click()
  await sheet.waitFor({ state: 'hidden' })
  await wbAfter.locator('#input').fill('请总结这本笔记')
  await press(page, wbAfter.locator('#send'))
  await wbAfter.getByText('冬季书单').waitFor({ timeout: 20000 })
  const summaryText = await wbAfter.locator('body').innerText()
  assert.ok(summaryText.includes('bk_valley_alpha001'))
  assert.ok(!summaryText.includes('SHIYEX-UNAUTH-BETA-99142'))
  assert.ok(!summaryText.includes('bk_valley_beta0002'))

  // Disable -> Enable -> Uninstall -> Reinstall bundled Shiye: R-43 ZIP preserves content (including 300k note) & voids wiring!
  let st = await trusted(page, '/api/state')
  let shInst = st.applications.find(a => a.key === shiyeKey).installation
  await trusted(page, '/api/actions', {
    key: shiyeKey,
    change: { action: 'disable', requestId: crypto.randomUUID().replaceAll('-', ''), digest: null, revision: shInst.revision, generation: shInst.generation }
  })
  st = await trusted(page, '/api/state')
  shInst = st.applications.find(a => a.key === shiyeKey).installation
  const enableChange = { action: 'enable', requestId: crypto.randomUUID().replaceAll('-', ''), digest: shInst.digest, revision: shInst.revision, generation: shInst.generation }
  const enableTrial = await trusted(page, '/api/trial', { key: shiyeKey, change: enableChange })
  await trusted(page, '/api/actions', { key: shiyeKey, change: enableChange, trial: { stamp: enableTrial.stamp, ready: true } })

  st = await trusted(page, '/api/state')
  shInst = st.applications.find(a => a.key === shiyeKey).installation
  await trusted(page, '/api/actions', {
    key: shiyeKey,
    change: { action: 'uninstall', requestId: crypto.randomUUID().replaceAll('-', ''), digest: null, revision: shInst.revision, generation: shInst.generation }
  })
  // R-43 ZIP export while uninstalled must return valid zip bytes without starting worker!
  const zipSize = await page.evaluate(async key => {
    const res = await fetch('/api/files/' + key, {
      headers: { 'X-Longe-Client': 'ui', Authorization: 'Bearer ' + sessionStorage.getItem('longe:session') }
    })
    if (!res.ok) throw new Error('export failed ' + res.status)
    const buf = new Uint8Array(await res.arrayBuffer())
    return buf.length
  }, shiyeKey)
  assert.ok(zipSize > 1000, 'R-43 export ZIP must be non-empty while uninstalled')

  const rePreview = await trusted(page, '/api/preview', shiyeEntry.bundle)
  const reChange = { action: 'reinstall', requestId: crypto.randomUUID().replaceAll('-', ''), digest: rePreview.digest, revision: rePreview.revision, generation: rePreview.generation }
  const reTrial = await trusted(page, '/api/trial', { key: rePreview.key, change: reChange, package: shiyeEntry.bundle, seal: rePreview.seal })
  await trusted(page, '/api/actions', { key: rePreview.key, change: reChange, package: shiyeEntry.bundle, seal: rePreview.seal, trial: { stamp: reTrial.stamp, ready: true } })
  const wiringAfter = await trusted(page, '/api/wiring')
  const shiyeRow = wiringAfter.rows.find(r => r.interface === 'longe.resource.read@1' && r.provider?.key === shiyeKey)
  assert.equal(shiyeRow?.code, 'WIRING_MISSING')

  assert.deepEqual(outside, [])
  assert.deepEqual(errors, [])
})
