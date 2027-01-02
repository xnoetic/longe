import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { startMockDengxiaServer } from '../applications/dengxia-mock/server.mjs'
import { launchShiyeHost, report, variant } from './shiye-host.mjs'

// M15 #337 (F-11, S-27..S-29, R-19..R-20, A-55..A-62).
// Real Chromium E2E test over real Host, real bundled Shiye Notes worker, and local signed Dengxia reader covering:
// 1) Dengxia (non-bundled) gets NO R-35 default wiring; pre-wiring highlight writes ZERO notes to Shiye.
// 2) Wiring confirmation modal clearly shows 「灯下里新划的线和写的笔记会自动写进拾页」 + caller publisher & fingerprint.
// 3) After wiring, Dengxia asks user ONCE whether to backfill pre-existing highlights (ZERO silent write before confirm).
// 4) Highlights land in dedicated 「划线」 tab separated from 「笔记」, sorted by natural volume order & code point span;
//    editing thought updates same entry in-place without duplicates.
// 5) User writes personal commentary (「我在拾页写的话」) in Shiye -> Dengxia updates thought -> Dengxia deletes highlight ->
//    personal commentary stays completely intact, captured thought updated, and entry clearly marked 「原划线已删」.
// 6) Revoking wiring stops further captures; re-wiring asks once before backfilling (ZERO silent write before confirm).
// 7) Disabling Shiye -> 3 highlights queued locally in order -> re-enabling Shiye auto-flushes all 3 in order without duplicates.
// 8) Pending queue full at 200 items clearly alerts user and preserves all 200 existing items without dropping any.
// 9) Zero model requests, zero memory writes, zero external browser requests, light & dark Shiye highlight screenshots.

const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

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

function packMockReader(dir, origin, env) {
  const src = join(dir, 'dengxia-highlights-reader-src')
  const out = join(dir, 'dengxia-highlights-reader-1.0.0.longe')
  mkdirSync(src, { recursive: true })
  const baseManifest = JSON.parse(readFileSync(join(root, 'tests/applications/dengxia-reader/longe-plugin.json'), 'utf8'))
  const manifest = {
    ...baseManifest,
    network: [{ id: 'dengxia', origin, paths: ['/open/v1/'], methods: ['GET'] }]
  }
  delete manifest.accounts
  writeFileSync(join(src, 'longe-plugin.json'), JSON.stringify(manifest, null, 2))
  copyFileSync(join(root, 'tests/applications/dengxia-reader/reader.html'), join(src, 'reader.html'))
  const packed = JSON.parse(execFileSync('./lg', ['pack', src, out, '--write'], { cwd: root, env, encoding: 'utf8' }))
  assert.equal(packed.code, 'OK', `packMockReader failed: ${JSON.stringify(packed)}`)
  return out
}

function readShiyePrivate(profileDir) {
  const priv = join(profileDir, 'bundled-ai.longe.shiye-v1', 'private')
  const indexPath = join(priv, 'index.json')
  if (!existsSync(indexPath)) return { books: [], fullBooks: [] }
  const index = JSON.parse(readFileSync(indexPath, 'utf8'))
  const fullBooks = (index.books || []).map(b =>
    JSON.parse(readFileSync(join(priv, 'books', `${b.id}.json`), 'utf8'))
  )
  return { index, books: index.books || [], fullBooks }
}

function getBookHighlights(profileDir, bookTitle) {
  const { fullBooks } = readShiyePrivate(profileDir)
  const book = fullBooks.find(b => b.name === bookTitle)
  if (!book) return []
  return (book.notes || []).filter(n => n.capture?.kind === 'highlight')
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

test('M15 #337 / S-27 S-28 S-29 / A-55..A-62: Dengxia highlights auto-capture into Shiye, separate lane, user commentary preservation, revoke/backfill, offline replay & 200-item queue cap' + variant, { timeout: 480000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const mock = await startMockDengxiaServer()
  const dir = mkdtempSync(join(tmpdir(), 'longe-highlights-capture-e2e-'))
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
  const outside = [], errors = []

  t.after(async () => {
    try { await browser?.close() }
    finally {
      try { await host?.stop() }
      finally {
        try { await mock.close() } catch {}
        rmSync(dir, { recursive: true, force: true })
      }
    }
  })

  host = await launchShiyeHost(env, run)
  const { origin } = host

  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const ctx = await browser.newContext({ viewport: { width: 1360, height: 880 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  ctx.setDefaultTimeout(20000)
  ctx.on('page', p => p.on('pageerror', e => errors.push(e.message)))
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

  // Install bundled Shiye Notes + allow mock loopback + install local-signed Dengxia minimal reader.
  const cat = await trusted(page, '/api/catalogue')
  const shiyeEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.shiye')
  assert.ok(shiyeEntry, 'bundled Shiye must exist in catalogue')
  let st = await trusted(page, '/api/state')
  if (!st.applications.some(a => a.key === shiyeEntry.key)) await installBundle(shiyeEntry.bundle)
  const shiyeKey = shiyeEntry.key

  // Enable Developer Mode, pack Dengxia reader (initializes local dev signing key if needed), & allow mock loopback origin.
  await trusted(page, '/api/developer', { enabled: true, confirmed: true })
  await trusted(page, '/api/network/loopback', { origin: mock.origin, allowed: true })
  const readerPkgPath = packMockReader(dir, mock.origin, env)
  const devInfo = await trusted(page, '/api/developer')
  assert.ok(devInfo.enabled && devInfo.fingerprint, `developer mode must be active with fingerprint, got: ${JSON.stringify(devInfo)}`)
  const devFp = devInfo.fingerprint

  await page.locator('#file').setInputFiles(readerPkgPath)
  const modal = page.locator('#modal')
  await modal.waitFor()
  await modal.getByRole('button', { name: '确认安装' }).click()
  await modal.waitFor({ state: 'hidden' })

  st = await trusted(page, '/api/state')
  const readerApp = st.applications.find(a => a.id === 'ai.dengxia.reader')
  assert.ok(readerApp, 'Dengxia reader must be installed')
  const readerKey = readerApp.key

  // 1. A-56 / R-20: Non-bundled Dengxia gets NO R-35 default wiring!
  const wiringBefore = await trusted(page, '/api/wiring')
  const dxCaptureRow = wiringBefore.rows.find(r =>
    r.user.key === readerKey && r.interface === 'longe.note.capture@1')
  assert.ok(dxCaptureRow, 'Dengxia must declare consumes longe.note.capture@1')
  assert.equal(dxCaptureRow.code, 'WIRING_MISSING', 'Non-bundled Dengxia must NOT have default R-35 wiring')
  assert.equal(dxCaptureRow.default, false)

  // Open Dengxia reader and add a PRE-WIRING highlight -> ZERO notes written to Shiye.
  async function openAppByName(name) {
    await page.locator('#barBrand').click()
    await page.locator('#library').waitFor()
    await page.locator('#list .row', { hasText: name }).first().getByRole('button', { name: '打开' }).click()
    const pane = page.locator(`#surface .appPane[aria-label="${name}"]`)
    await pane.waitFor()
    return pane.frameLocator('iframe')
  }

  const dxFrame = await openAppByName('灯下')
  await dxFrame.locator('#fragment', { hasText: 'SHANLIN-JIA-V1' }).waitFor()
  await dxFrame.locator('#syncStatus', { hasText: '未接拾页' }).waitFor()

  await dxFrame.locator('#markStart').fill('0')
  await dxFrame.locator('#markEnd').fill('12')
  await dxFrame.locator('#markColor').selectOption('jade')
  await dxFrame.locator('#markThought').fill('接线前旧划线想法')
  await dxFrame.locator('#addMarkBtn').click()
  await dxFrame.locator('#markList .markCard', { hasText: '接线前旧划线想法' }).waitFor()
  assert.equal(readShiyePrivate(profileDir).books.length, 0, 'Pre-wiring highlight must NOT write to Shiye')

  // 2. A-56 / R-20: Confirm wiring in 应用管理 -> modal MUST show required auto-capture text + caller publisher & fingerprint!
  await page.locator('#barBrand').click()
  await page.locator('#wirings').waitFor()
  const dxWireRow = page.locator(`#wiringList li[data-row^="${readerKey} longe.note.capture@1"]`)
  await dxWireRow.waitFor()
  await dxWireRow.getByRole('button', { name: /接线/ }).click()
  await modal.waitFor()
  const confirmText = await modal.innerText()
  assert.ok(confirmText.includes('灯下里新划的线和写的笔记会自动写进拾页'),
    `Confirmation modal must explicitly state auto-capture copy; got: ${confirmText}`)
  assert.ok(confirmText.includes('本机开发者'), 'Confirmation modal must list caller publisher')
  assert.ok(confirmText.includes(devFp), 'Confirmation modal must list caller publisher fingerprint')
  assert.ok(confirmText.includes('不会发给模型') && confirmText.includes('不会自动写入记忆') && confirmText.includes('读不到拾页里的任何内容'),
    'Confirmation modal must state automation & read-isolation redlines')
  await page.screenshot({ path: join(report, 'highlights-wiring-confirm-light.png') })
  await modal.getByRole('button', { name: '确认接线' }).click()
  await modal.waitFor({ state: 'hidden' })

  // 3. A-59 / R-20: Return to Dengxia -> backfill prompt MUST appear, and ZERO notes written before user confirms!
  const dxFrame2 = await openAppByName('灯下')
  await dxFrame2.locator('#backfillBanner:not([hidden])', { hasText: '检测到此前已有 1 条尚未收进拾页的划线' }).waitFor()
  assert.equal(readShiyePrivate(profileDir).books.length, 0, 'Existing highlight must NOT be written silently before user confirms backfill')

  // Click 「补收进拾页」 -> pre-existing highlight lands in Shiye!
  await dxFrame2.locator('#backfillConfirmBtn').click()
  await dxFrame2.locator('#backfillBanner').waitFor({ state: 'hidden' })
  await waitForCondition(() => getBookHighlights(profileDir, '山林考略').length === 1, 'backfilled highlight in Shiye')

  // 4. A-57 / R-19: Add highlights on v2 (0-18) then v1 (20-32) -> verify sorting in Shiye is v1:0-12, v1:20-32, v2:0-18!
  await dxFrame2.locator('#volTabs button[data-volume-id="v2"]').click()
  await dxFrame2.locator('#fragment', { hasText: '卷二续记山脊松柏' }).waitFor()
  await dxFrame2.locator('#markStart').fill('0')
  await dxFrame2.locator('#markEnd').fill('18')
  await dxFrame2.locator('#markColor').selectOption('amber')
  await dxFrame2.locator('#markThought').fill('卷二初版想法')
  await dxFrame2.locator('#addMarkBtn').click()
  await waitForCondition(() => getBookHighlights(profileDir, '山林考略').length === 2, 'v2 highlight in Shiye')

  await dxFrame2.locator('#volTabs button[data-volume-id="v1"]').click()
  await dxFrame2.locator('#fragment', { hasText: 'SHANLIN-JIA-V1' }).waitFor()
  await dxFrame2.locator('#markStart').fill('20')
  await dxFrame2.locator('#markEnd').fill('32')
  await dxFrame2.locator('#markColor').selectOption('crimson')
  await dxFrame2.locator('#markThought').fill('卷一靠后划线')
  await dxFrame2.locator('#addMarkBtn').click()
  await waitForCondition(() => getBookHighlights(profileDir, '山林考略').length === 3, 'v1 second highlight in Shiye')

  // Edit thought of first highlight (v1:0-12) in Dengxia -> updates SAME entry, NO duplicate!
  const firstCard = dxFrame2.locator('#markList .markCard', { hasText: '接线前旧划线想法' })
  await firstCard.locator('.editMarkBtn').click()
  await dxFrame2.locator('#markList .editThoughtInput').fill('卷一修改后的想法')
  await dxFrame2.locator('#markList .saveThoughtBtn').click()
  await waitForCondition(() => {
    const hls = getBookHighlights(profileDir, '山林考略')
    return hls.length === 3 && hls.some(h => h.capture?.entries?.some(e => e.role === 'thought' && e.text === '卷一修改后的想法'))
  }, 'updated thought in Shiye without duplicate')

  // 5. A-57 / A-58: Open Shiye Notes -> create 1 regular note under 《山林考略》 to verify separate 「笔记」 vs 「划线」 tabs,
  // verify sorting, write user personal commentary on v1:0-12, then update & delete from Dengxia!
  const shiyeFrame = await openAppByName('笔记')
  await shiyeFrame.locator('#bookList .rowItem', { hasText: '山林考略' }).waitFor()
  await shiyeFrame.locator('#bookList .rowItem', { hasText: '山林考略' }).click()

  // Because regular notes == 0 and highlights == 3, Shiye opens directly on 「划线」 tab showing 3 sorted items!
  await shiyeFrame.locator('#subTabHighlights[aria-selected="true"]').waitFor()
  await shiyeFrame.locator('#highlightsTabCount', { hasText: '3' }).waitFor()
  const sortedLocs = await shiyeFrame.locator('#highlightList .hlRow .rowSub').evaluateAll(els => els.map(e => e.textContent))
  assert.ok(sortedLocs[0].includes('v1 · 0–12'), `Expected v1 0-12 first, got: ${JSON.stringify(sortedLocs)}`)
  assert.ok(sortedLocs[1].includes('v1 · 20–32'), `Expected v1 20-32 second, got: ${JSON.stringify(sortedLocs)}`)
  assert.ok(sortedLocs[2].includes('v2 · 0–18'), `Expected v2 0-18 third, got: ${JSON.stringify(sortedLocs)}`)

  // Add a regular note in the same book to confirm 「笔记」 and 「划线」 stay cleanly separated.
  await shiyeFrame.locator('#newNoteBtn').click()
  await shiyeFrame.locator('#noteTitle').fill('读书问答记录')
  await shiyeFrame.locator('#noteBody').fill('这是一条普通笔记，应与划线栏分开显示。')
  await shiyeFrame.locator('#saveBtn').click()
  await shiyeFrame.locator('#status.ok').waitFor()
  await shiyeFrame.locator('#notesTabCount', { hasText: '1' }).waitFor()
  await shiyeFrame.locator('#highlightsTabCount', { hasText: '3' }).waitFor()

  // Switch back to 「划线」 tab, select v1:0-12, and write personal commentary 「我在拾页写的话」!
  await shiyeFrame.locator('#subTabHighlights').click()
  await shiyeFrame.locator('#highlightList .hlRow').first().click()
  await shiyeFrame.locator('#hlThought', { hasText: '卷一修改后的想法' }).waitFor()
  const myWords = '我在拾页里自己写的话：此句与卷二松柏意象相呼应，万不可被覆盖。'
  // D-127 / A-188. Reopening must fill the real textarea, so typing appends to the recovered words.
  const personalNote = shiyeFrame.locator('#highlightUserNote')
  await personalNote.fill(myWords.slice(0, -1))
  await page.locator('#opened').getByRole('button', { name: '关闭笔记的页面' }).click()
  await page.locator('#surface .appPane[aria-label="笔记"]').waitFor({ state: 'detached' })
  await openAppByName('笔记')
  await shiyeFrame.locator('#status', { hasText: '已恢复未保存修改' }).waitFor()
  assert.equal(await personalNote.inputValue(), myWords.slice(0, -1))
  await personalNote.focus()
  await personalNote.evaluate(field => field.setSelectionRange(field.value.length, field.value.length))
  await page.keyboard.insertText(myWords.slice(-1))
  assert.equal(await personalNote.inputValue(), myWords)
  await shiyeFrame.locator('#saveHighlightNoteBtn').click()
  await shiyeFrame.locator('#status.ok').waitFor()
  await shiyeFrame.locator('#highlightList .hlRow').first().locator('.hlBadge.userNote', { hasText: '有我的话' }).waitFor()

  // Return to Dengxia: edit thought of v1:0-12 AGAIN -> Shiye thought updates while myWords stays untouched!
  const dxFrame3 = await openAppByName('灯下')
  const cardEdited = dxFrame3.locator('#markList .markCard', { hasText: '卷一修改后的想法' })
  await cardEdited.waitFor()
  await cardEdited.locator('.editMarkBtn').click()
  await dxFrame3.locator('#markList .editThoughtInput').fill('卷一第三次修订想法')
  await dxFrame3.locator('#markList .saveThoughtBtn').click()
  await waitForCondition(() => {
    const hl = getBookHighlights(profileDir, '山林考略').find(h => h.capture?.spanStart === 0 && h.capture?.volumeId === 'v1')
    return hl && hl.capture?.entries?.some(e => e.role === 'thought' && e.text === '卷一第三次修订想法') &&
      hl.capture?.userNote === myWords
  }, 'third thought update preserving userNote')

  // Delete v1:0-12 highlight in Dengxia -> Shiye KEEPS entry, keeps myWords, and marks 「原划线已删」!
  const cardToDelete = dxFrame3.locator('#markList .markCard', { hasText: '卷一第三次修订想法' })
  await cardToDelete.locator('.delMarkBtn').click()
  await waitForCondition(() => {
    const hl = getBookHighlights(profileDir, '山林考略').find(h => h.capture?.spanStart === 0 && h.capture?.volumeId === 'v1')
    return hl && hl.capture?.deleted === true && hl.capture?.userNote === myWords
  }, 'deleted mark preserving entry and userNote')

  // Inspect Shiye Notes UI in BOTH light and dark themes + verify layout has no horizontal overflow!
  const shiyeFrame2 = await openAppByName('笔记')
  await shiyeFrame2.locator('#subTabHighlights').click()
  await shiyeFrame2.locator('#highlightList .hlRow').first().click()
  await shiyeFrame2.locator('#hlDeletedBanner:not([hidden])', { hasText: '原划线已删' }).waitFor()
  await shiyeFrame2.locator('#hlThought', { hasText: '卷一第三次修订想法' }).waitFor()
  assert.equal(await shiyeFrame2.locator('#highlightUserNote').inputValue(), myWords)
  const lightOverflow = await shiyeFrame2.locator('body').evaluate(b => b.scrollWidth > b.clientWidth + 2)
  assert.equal(lightOverflow, false, 'Shiye highlight view (light) must not overflow horizontally')
  await page.screenshot({ path: join(report, 'highlights-shiye-light.png') })

  // Switch to dark theme via Longe's real theme toggle (#openSettings -> appearance tab -> #themeDark) and capture dark screenshot.
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator('#settingsPage button[data-tab="appearance"]').click()
  await page.locator('#themeDark').click()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  await shiyeFrame2.locator('html[data-theme="dark"]').waitFor()
  const darkOverflow = await shiyeFrame2.locator('body').evaluate(b => b.scrollWidth > b.clientWidth + 2)
  assert.equal(darkOverflow, false, 'Shiye highlight view (dark) must not overflow horizontally')
  await page.screenshot({ path: join(report, 'highlights-shiye-dark.png') })
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator('#settingsPage button[data-tab="appearance"]').click()
  await page.locator('#themeLight').click()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })

  // 6. A-59: Revoke wiring -> subsequent highlight does NOT enter Shiye -> re-wire asks once before backfilling!
  await page.locator('#barBrand').click()
  await page.locator('#wirings').waitFor()
  const wireRowToRevoke = page.locator(`#wiringList li[data-row^="${readerKey} longe.note.capture@1"]`)
  await wireRowToRevoke.getByRole('button', { name: '撤回' }).click()
  await wireRowToRevoke.locator('.wireState', { hasText: '还没有接线' }).waitFor()

  const dxFrame4 = await openAppByName('灯下')
  await dxFrame4.locator('#syncStatus', { hasText: '未接拾页' }).waitFor()
  await dxFrame4.locator('#markStart').fill('40')
  await dxFrame4.locator('#markEnd').fill('52')
  await dxFrame4.locator('#markColor').selectOption('slate')
  await dxFrame4.locator('#markThought').fill('撤回接线后的划线')
  await dxFrame4.locator('#addMarkBtn').click()
  await dxFrame4.locator('#markList .markCard', { hasText: '撤回接线后的划线' }).waitFor()
  await page.waitForTimeout(400)
  assert.equal(getBookHighlights(profileDir, '山林考略').length, 3, 'Highlight after wiring revoke must NOT write to Shiye')

  // Re-wire Dengxia -> Shiye in 应用管理.
  await page.locator('#barBrand').click()
  await page.locator('#wirings').waitFor()
  await page.locator(`#wiringList li[data-row^="${readerKey} longe.note.capture@1"]`).getByRole('button', { name: /接线/ }).click()
  await modal.waitFor()
  await modal.getByRole('button', { name: '确认接线' }).click()
  await modal.waitFor({ state: 'hidden' })

  // Return to Dengxia -> MUST ask once before backfilling, ZERO silent write before confirm!
  const dxFrame5 = await openAppByName('灯下')
  await dxFrame5.locator('#backfillBanner:not([hidden])', { hasText: '检测到此前已有 1 条尚未收进拾页的划线' }).waitFor()
  assert.equal(getBookHighlights(profileDir, '山林考略').length, 3, 'Post-revoke highlight must NOT be written silently on re-wire')
  await dxFrame5.locator('#backfillConfirmBtn').click()
  await dxFrame5.locator('#backfillBanner').waitFor({ state: 'hidden' })
  await waitForCondition(() => getBookHighlights(profileDir, '山林考略').length === 4, 'backfilled post-revoke highlight')
  // Shiye has it. The reader still has to hear so, or the highlight stays in its queue and is counted below.
  await dxFrame5.locator('#syncStatus', { hasText: '已接拾页 · 划线与想法自动写入拾页' }).waitFor()

  // 7. A-60: Disable Shiye -> add 3 highlights while disabled -> re-enable Shiye -> all 3 arrive in order with NO duplicates!
  async function setShiyeAction(action) {
    const sNow = await trusted(page, '/api/state')
    const sh = sNow.applications.find(a => a.key === shiyeKey)
    const change = {
      action,
      requestId: crypto.randomUUID().replaceAll('-', ''),
      digest: action === 'enable' ? sh.installation.digest : null,
      revision: sh.installation.revision,
      generation: sh.installation.generation
    }
    let trial = null
    if (action === 'enable') {
      const tr = await trusted(page, '/api/trial', { key: shiyeKey, change })
      trial = { stamp: tr.stamp, ready: true }
    }
    const res = await trusted(page, '/api/actions', { key: shiyeKey, change, trial })
    assert.equal(res.phase, 'applied')
  }

  await setShiyeAction('disable')
  await dxFrame5.locator('#volTabs button[data-volume-id="v2"]').click()
  await dxFrame5.locator('#fragment', { hasText: '卷二续记山脊松柏' }).waitFor()

  for (const [s, e, text] of [[20, 26, '停用期第一条'], [30, 36, '停用期第二条'], [40, 46, '停用期第三条']]) {
    await dxFrame5.locator('#markStart').fill(String(s))
    await dxFrame5.locator('#markEnd').fill(String(e))
    await dxFrame5.locator('#markColor').selectOption('amber')
    await dxFrame5.locator('#markThought').fill(text)
    await dxFrame5.locator('#addMarkBtn').click()
    await dxFrame5.locator('#markList .markCard', { hasText: text }).waitFor()
  }
  await dxFrame5.locator('#syncStatus', { hasText: '待送队列 3 / 200 条' }).waitFor()
  assert.equal(getBookHighlights(profileDir, '山林考略').length, 4, 'No highlights written while Shiye is disabled')

  // Re-enable Shiye -> Dengxia auto-flushes all 3 queued items in order without duplicates!
  await setShiyeAction('enable')
  await waitForCondition(() => getBookHighlights(profileDir, '山林考略').length === 7, 'all 3 queued highlights flushed after Shiye re-enabled', 20000)
  await dxFrame5.locator('#syncStatus', { hasText: '已接拾页 · 划线与想法自动写入拾页' }).waitFor()
  const finalHls = getBookHighlights(profileDir, '山林考略')
  assert.equal(finalHls.length, 7, 'Exactly 7 unique highlights (zero duplicates)')
  const replayThoughts = finalHls
    .filter(h => h.capture?.volumeId === 'v2' && h.capture?.spanStart >= 20)
    .sort((a, b) => a.capture.spanStart - b.capture.spanStart)
    .map(h => h.capture.entries.find(e => e.role === 'thought')?.text)
  assert.deepEqual(replayThoughts, ['停用期第一条', '停用期第二条', '停用期第三条'])

  // 8. A-61: Queue full at 200 items -> clearly alerts user AND keeps all 200 existing items without dropping any!
  await setShiyeAction('disable')
  // Seed 200 compact queued items directly via reader's own Longe storage API (still well under 24,000 chars),
  // then try adding item #201 via the UI and verify the queue-full alert and zero lost older items!
  const seededOk = await dxFrame5.locator('body').evaluate(async () => {
    const cur = await window.Longe.read()
    const obj = JSON.parse(cur.text || '{"s":1,"g":{}}')
    obj.q = []
    for (let i = 1; i <= 200; i++) {
      // Few distinct passages, so that draining does not wait for the per-minute request allowance.
      // Every fortieth row points far past the end of the volume.
      const at = i % 40 ? 1 + i % 20 : 90000 + i
      obj.q.push(['q_' + i, 'shanlin-jia/v2', at, at + 1, 'amber'])
    }
    const serialized = JSON.stringify(obj)
    if (serialized.length > 24000) return { ok: false, len: serialized.length }
    await window.Longe.save(serialized, cur.revision)
    return { ok: true, len: serialized.length }
  })
  assert.equal(seededOk.ok, true, `200 compact queued items must fit within 24,000 chars (len=${seededOk.len})`)

  // Reload Dengxia page so it reads the 200-item pending queue from storage.
  await page.reload()
  await page.locator('#library').waitFor()
  const dxFrame6 = await openAppByName('灯下')
  await dxFrame6.locator('#fragment', { hasText: 'SHANLIN-JIA-V1' }).waitFor()
  await dxFrame6.locator('#queueFullBanner:not([hidden])', { hasText: '200 / 200' }).waitFor()

  // Attempt to add highlight #201 -> MUST keep queue full banner visible and preserve all 200 older items!
  await dxFrame6.locator('#markStart').fill('55')
  await dxFrame6.locator('#markEnd').fill('60')
  await dxFrame6.locator('#markThought').fill('第201条不应挤掉旧条')
  await dxFrame6.locator('#addMarkBtn').click()
  await dxFrame6.locator('#queueFullBanner:not([hidden])', { hasText: '200 / 200' }).waitFor()

  const readContent = () => JSON.parse(readFileSync(join(profileDir, 'applications', readerKey, 'content.json'), 'utf8'))
  // The banner was already up before the click, so wait for the save itself.
  await waitForCondition(() => JSON.parse(readContent().text).u?.length === 1, 'the 201st highlight on disk')
  const contentOnDisk = readContent()
  const diskStore = JSON.parse(contentOnDisk.text)
  assert.equal(diskStore.q.length, 200, 'Pending queue must stay capped at 200 items')
  assert.equal(diskStore.q[0][0], 'q_1', 'Oldest queued item q_1 must NOT be dropped')
  assert.equal(diskStore.q[199][0], 'q_200', '200th queued item q_200 must stay intact')
  assert.ok(!contentOnDisk.text.includes('晨雾起于松岗'), 'Local storage must NEVER persist book body text')

  // The highlight itself is saved, and nothing goes out on its own once the queue has drained: the reader asks again.
  await dxFrame6.locator('#markList .markCard', { hasText: '第201条不应挤掉旧条' }).waitFor()
  assert.deepEqual(diskStore.u.length, 1, 'The highlight that did not fit must be remembered as not sent')
  await setShiyeAction('enable')
  // Rows that point past the end of the volume are refused one by one and must not hold up the ones behind them.
  await dxFrame6.locator('#backfillBanner:not([hidden])', { hasText: '1 条' }).waitFor({ timeout: 90_000 })
  const drained = getBookHighlights(profileDir, '山林考略')
  assert.ok(drained.length > 7, 'Readable queued highlights must have arrived')
  assert.equal(drained.some(h => JSON.stringify(h).includes('第201条')), false, 'Must not be sent before the user agrees')
  await dxFrame6.locator('#backfillConfirmBtn').click()
  await waitForCondition(() => getBookHighlights(profileDir, '山林考略').some(h => JSON.stringify(h).includes('第201条')), 'the 201st highlight')
  const keys = getBookHighlights(profileDir, '山林考略').map(h => h.capture.dedupeKey)
  assert.equal(new Set(keys).size, keys.length)
  assert.ok(keys.every(k => /^[0-9a-z]{8}-/.test(k)), 'Keys must carry the prefix of this store')

  // 9. A-62: Automation redline — zero model requests, zero memory database files created, zero external browser requests, zero page errors!
  assert.equal(existsSync(join(profileDir, 'workbench-sessions-v1')), false, 'Auto highlight capture must NOT create any Workbench session or trigger model calls')
  assert.equal(existsSync(join(profileDir, 'memory.db')), false, 'Auto highlight capture must NOT write to memory database')
  assert.deepEqual(outside, [], `Unexpected external browser requests: ${outside.join(', ')}`)
  assert.deepEqual(errors, [], `Unexpected page errors: ${errors.join('; ')}`)
})
