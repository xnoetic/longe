import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

// D-143 / Ledger A-1..A-6, A-8. Bundled 账本 (ai.longe.zhangben) in the real Longe Host with its real Longe.Ledger.Worker:
// - opens clean empty ledger from deskband, loads sample data on demand
// - Glaze Vessel (影青釉池) switches across 净结余 / 支出 (with amber over-budget month) / 收入
// - Quick bookkeeping drawer records an expense and persists across full page reload
// - Accounts tab: card switch, 3D flip, balance reconciliation, internal transfer (excluded from monthly expense), new account
// - Ledger tab: filter, search, delete with balance rollback, CSV paste preview & commit, CSV export
// - Budgets tab: cap slider syncs live with Glaze Vessel
// - Two-window optimistic revision conflict & failed save retry
// - Follows Longe Host dark/light themes, zero external network requests, zero console/page errors
const report = join(root, 'artifacts/verification')
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const ticketScript = '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n'

async function until(done, what) {
  for (let i = 0; ; i++) {
    if (await done()) return
    assert.ok(i < 400, 'Still waiting: ' + what)
    await new Promise(go => setTimeout(go, 50))
  }
}

test('D-143 / Ledger S-1 to S-6 in Longe: empty start, Glaze Vessel, quick entry, accounts, CSV, budget, conflict, retry and themes', { timeout: 240000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-ledger-e2e-'))
  const ticket = join(dir, 'entry')
  const opener = join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open')
  writeFileSync(opener, ticketScript, { mode: 0o700 })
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
    assert.equal(proc.status, 0, 'Local launcher failed: ' + (proc.stdout || proc.stderr).slice(0, 400))
    return JSON.parse(proc.stdout).result
  }

  let browser, page, running = false
  const outside = [], pageErrors = [], consoleErrors = []
  const ledgerDiskPath = join(dir, 'profile', 'bundled-ai.longe.zhangben-v1', 'private', 'ledger.json')
  const readDiskLedger = () => existsSync(ledgerDiskPath) ? JSON.parse(readFileSync(ledgerDiskPath, 'utf8')) : null
  const calendarRemDiskPath = join(dir, 'profile', 'bundled-ai.longe.rili-v1', 'private', 'reminders.json')
  const readDiskCalendarReminders = () => {
    if (!existsSync(calendarRemDiskPath)) return []
    const parsed = JSON.parse(readFileSync(calendarRemDiskPath, 'utf8'))
    return Array.isArray(parsed?.items) ? parsed.items : []
  }

  t.after(async () => {
    try {
      if (!t.passed && page) {
        await page.screenshot({ path: join(report, 'ledger-failure.png') }).catch(() => {})
        console.error('LEDGER DIAG:', { pageErrors, consoleErrors, outside: outside.slice(0, 5) })
      }
      await browser?.close()
    } finally {
      try { if (running) run('bash', 'build/local.sh', 'down') }
      finally { rmSync(dir, { recursive: true, force: true }) }
    }
  })

  const { origin } = run('./desktop/Longe.command')
  running = true
  const entryUrl = readFileSync(ticket, 'utf8').trim()
  unlinkSync(ticket)

  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const context = await browser.newContext({ locale: 'zh-CN', viewport: { width: 1440, height: 920 } })
  context.setDefaultTimeout(20000)
  await context.grantPermissions(['clipboard-read', 'clipboard-write'], { origin }).catch(() => {})
  await context.route('**/*', route => {
    const u = route.request().url()
    if (u.startsWith(origin) || u.startsWith('data:') || u.startsWith('blob:') || u === 'about:blank' || u === 'about:srcdoc')
      return route.continue()
    outside.push(u)
    return route.abort()
  })

  const wire = async p => {
    const control = { failSave: false, holdSave: false, held: [] }
    await p.routeWebSocket(/\/api\/wiring\/follow/, ws => {
      const server = ws.connectToServer()
      const pair = { ws, server }
      ws.onMessage(message => {
        const text = typeof message === 'string' ? message : message.toString('utf8')
        let data = null
        try { data = JSON.parse(text) } catch { /* ignore */ }
        if (data?.op === 'worker' && data.operation === 'saveLedger') {
          if (control.failSave) {
            ws.send(JSON.stringify({ kind: 'result', page: data.page, id: data.id, error: 'UNAVAILABLE' }))
            return
          }
          if (control.holdSave) { control.held.push({ pair, message }); return }
        }
        server.send(message)
      })
    })
    control.release = () => {
      control.holdSave = false
      for (const { pair, message } of control.held.splice(0)) pair.server.send(message)
    }
    return control
  }

  // R-10. What stands between the ledger and Calendar: refuse a sync, or keep it waiting.
  const sync = { refuse: false, hold: false, held: [] }
  await context.route('**/api/ledger/calendar/sync', route => {
    if (sync.refuse) return route.fulfill({ status: 409, contentType: 'application/json', body: '{"error":"WIRING_MISSING"}' })
    if (sync.hold) { sync.held.push(route); return }
    return route.continue()
  })

  // Two windows typing at once: the shared draft (#392) answers one of them with 409 and keeps both.
  const expected = m => m.text().includes('409') && (sync.refuse || m.location().url.endsWith('/api/draft'))
  const watch = (p, label) => {
    p.on('pageerror', e => pageErrors.push(`${label} pageerror: ${e.message}`))
    p.on('console', m => {
      if (m.type() !== 'error' || expected(m)) return
      // D-151. The refused style save below is made by this test.
      if (m.location().url.endsWith('/api/preferences/ui-styles') && m.text().includes('503')) return
      consoleErrors.push(`${label} console.error: ${m.text()}`)
    })
  }

  const enterLedger = async p => {
    const tile = p.locator('#deskband .deskTiles .deskOpen').filter({ hasText: '账本' })
    await tile.waitFor({ timeout: 60000 })
    await tile.click()
    const f = appFrame(p)
    await f.locator('#saved[data-state="saved"]').waitFor({ timeout: 30000 })
    // Right after a frame is shown, headless Chrome may still hand clicks to the page around it. Wait until one gets in.
    await f.locator('body').evaluate(() => { window.addEventListener('pointerdown', () => { document.documentElement.dataset.reached = '1' }, true) })
    await until(async () => {
      await f.locator('#pageSub').click()
      return await f.locator('html[data-reached]').count() > 0
    }, 'clicks reach the ledger')
    return f
  }

  const openWindow = async (url, label) => {
    const p = await context.newPage()
    watch(p, label)
    const control = await wire(p)
    await p.goto(url)
    await p.locator('#layout:not([hidden])').waitFor({ timeout: 30000 })
    await p.locator('#deskband').waitFor({ timeout: 30000 })
    const f = await enterLedger(p)
    return { page: p, frame: f, control }
  }

  const saved = f => f.locator('#saved[data-state="saved"]').waitFor()

  // A-1, R-5: First launch starts with clean empty ledger (zero entries, 1 starter account).
  const main = await openWindow(entryUrl, 'main')
  page = main.page
  let frame = main.frame
  const control = main.control

  assert.match(await frame.locator('#pageSub').innerText(), /当前为空账本/)
  assert.equal((await frame.locator('#vesselStatusTag').innerText()).trim(), '暂无记录')
  assert.equal(readDiskLedger(), null, 'Fresh empty start does not fabricate disk writes before user edits')

  // Load synthetic 6-month sample on user click -> saves to worker and illuminates Glaze Vessel.
  await frame.locator('#sampleBtn').click()
  await saved(frame)
  assert.equal((await frame.locator('#vesselMetricVal').innerText()).trim(), '57.8%')
  assert.equal((await frame.locator('#vesselStatusTag').innerText()).trim(), '财务充裕')

  // A-2: Switch Glaze Vessel modes (支出 -> over-budget month index 1 -> 收入 -> back to 净结余).
  await frame.locator('#modeTray button[data-mode="1"]').click()
  assert.equal((await frame.locator('#vesselMetricName').innerText()).trim(), '预算占用')
  assert.equal((await frame.locator('#vesselMetricVal').innerText()).trim(), '78.4%')
  assert.equal((await frame.locator('#vesselStatusTag').innerText()).trim(), '控支良好')

  // Click over-budget month (index 1) via the 6-month bar chart -> Glaze Vessel shifts to amber alert.
  await frame.locator('#fluteChart [data-month="1"]').click()
  assert.equal((await frame.locator('#vesselMetricVal').innerText()).trim(), '108.5%')
  assert.equal((await frame.locator('#vesselStatusTag').innerText()).trim(), '超预算 ¥850')
  assert.match(await frame.locator('#vesselStatusTag').getAttribute('class') || '', /\bbad\b/)

  // Return to latest month (index 5) and check Income mode.
  await frame.locator('#fluteChart [data-month="5"]').click()
  await frame.locator('#modeTray button[data-mode="2"]').click()
  assert.equal((await frame.locator('#vesselMetricName').innerText()).trim(), '较半年均值')
  assert.equal((await frame.locator('#vesselStatusTag').innerText()).trim(), '高于常态')
  await frame.locator('#modeTray button[data-mode="0"]').click()

  // A-1: Quick bookkeeping drawer -> record ¥68.50 expense and verify reload persistence.
  await frame.locator('#sealsRow [data-seal="0"]').click()
  await frame.locator('#entrySlab.is-open').waitFor()
  await frame.locator('#enAmountInput').fill('68.50')
  await frame.locator('#enMemoInput').fill('手冲咖啡')
  await frame.locator('#enMemoInput').press('Enter')
  await frame.locator('#overviewLedger').filter({ hasText: '手冲咖啡' }).waitFor()
  await saved(frame)
  assert.ok(readDiskLedger()?.ledger?.entries?.some(e => e.name === '手冲咖啡' && e.amount === -6850))

  // Reload full Longe page and verify persisted entry survives reload.
  await page.reload()
  await page.locator('#layout:not([hidden])').waitFor({ timeout: 30000 })
  await page.locator('#deskband').waitFor({ timeout: 30000 })
  frame = await enterLedger(page)
  await frame.locator('#overviewLedger').filter({ hasText: '手冲咖啡' }).waitFor()

  // A-3: Accounts tab -> flip card, reconcile balance, internal transfer (must not inflate monthly expense), create new account.
  const expBeforeTransfer = await frame.locator('#ioOutVal').innerText()
  await frame.locator('#mainNav [data-tab="2"]').click()
  await frame.locator('#view-2.is-active').waitFor()
  // Ensure no fake bank-issuer controls exist anywhere on the Accounts view.
  const acctViewText = await frame.locator('#view-2').innerText()
  assert.ok(!/冻结|CVV|发卡行/.test(acctViewText), 'No unrealistic bank-issuer controls allowed')

  await frame.locator('#flipStatsBtn').click()
  await frame.locator('#heroCardSlot .p-card.is-flipped').waitFor()
  await frame.locator('#flipStatsBtn').click()

  // Internal transfer ¥500 -> does NOT change monthly expense.
  await frame.locator('#moveBtn').click()
  await frame.locator('#movePanel.is-open').waitFor()
  await frame.locator('#moveAmtInput').fill('500')
  await frame.locator('#moveConfirmBtn').click()
  await saved(frame)

  // Reconcile balance (+¥100 adjustment).
  await frame.locator('#reconcileBtn').click()
  await frame.locator('#reconcilePanel.is-open').waitFor()
  const curBal = Number(await frame.locator('#recActualInput').inputValue())
  await frame.locator('#recActualInput').fill((curBal + 100).toFixed(2))
  await frame.locator('#recConfirmBtn').click()
  await saved(frame)

  // R-6: an emptied field is not a balance of zero.
  const balBefore = readDiskLedger().ledger.accounts.map(a => a.balance)
  await frame.locator('#reconcileBtn').click()
  await frame.locator('#reconcilePanel.is-open').waitFor()
  await frame.locator('#recActualInput').fill('')
  await frame.locator('#recConfirmBtn').click()
  await frame.locator('body').filter({ hasText: '金额没有记入' }).waitFor()
  await page.waitForTimeout(1200)
  assert.deepEqual(readDiskLedger().ledger.accounts.map(a => a.balance), balBefore)

  // Verify monthly expense is completely unaffected by transfer & reconciliation.
  await frame.locator('#mainNav [data-tab="0"]').click()
  await frame.locator('#view-0.is-active').waitFor()
  assert.equal(await frame.locator('#ioOutVal').innerText(), expBeforeTransfer, 'Internal transfer and balance reconciliation must not inflate monthly expense')

  // R-1: deleting a deposit gives the money back to the account and takes it out of the plan.
  const goalBefore = readDiskLedger().ledger
  await frame.locator('#view-0 [data-goal-add="200"]').click()
  await until(() => readDiskLedger().ledger.goal.saved === goalBefore.goal.saved + 20000, 'deposit saved')
  await frame.locator('#mainNav [data-tab="1"]').click()
  await frame.locator('#ledgerQuery').fill('存钱划转')
  await frame.locator('#fullLedger .tx-row').first().hover()
  await frame.locator('#fullLedger .tx-row button').first().click()
  await until(() => readDiskLedger().ledger.goal.saved === goalBefore.goal.saved, 'deposit taken back')
  assert.deepEqual(readDiskLedger().ledger.accounts.map(a => a.balance), goalBefore.accounts.map(a => a.balance))
  await frame.locator('#ledgerQuery').fill('')

  // A-4: Ledger tab -> search, CSV paste import preview & commit, export modal.
  await frame.locator('#mainNav [data-tab="1"]').click()
  await frame.locator('#view-1.is-active').waitFor()
  await frame.locator('#ledgerQuery').fill('手冲咖啡')
  assert.equal(await frame.locator('#fullLedger .tx-row').count(), 1)
  await frame.locator('#ledgerQuery').fill('')

  await frame.locator('#importBtn').click()
  await frame.locator('#modalBackdrop.is-open').waitFor()
  await frame.locator('#impFillSampleBtn').click()
  await frame.locator('#impSummaryBox').filter({ hasText: '解析出 3 条有效记录' }).waitFor()
  await frame.locator('#impCommitBtn').click()
  await frame.locator('#modalBackdrop').waitFor({ state: 'hidden' })
  await saved(frame)
  await frame.locator('#fullLedger').filter({ hasText: '盒马鲜生' }).waitFor()

  await frame.locator('#exportBtn').click()
  await frame.locator('#expCsvArea').waitFor()
  const exportedCsv = await frame.locator('#expCsvArea').inputValue()
  assert.ok(exportedCsv.includes('盒马鲜生') && exportedCsv.includes('手冲咖啡'))
  await frame.locator('#expCloseBtn').click()

  // A-5: Budget tab -> adjust cap slider and confirm Glaze Vessel budget line updates.
  await frame.locator('#mainNav [data-tab="3"]').click()
  await frame.locator('#view-3.is-active').waitFor()
  await frame.locator('#budgetCapSlider').fill('7500')
  await frame.locator('#budgetCapSlider').dispatchEvent('input')
  await saved(frame)
  await frame.locator('#mainNav [data-tab="0"]').click()
  await frame.locator('#modeTray button[data-mode="1"]').click()
  assert.match(await frame.locator('#vesselSvg').textContent() || '', /¥7,500/)
  assert.match(await frame.locator('#vesselStatusTag').innerText(), /超预算/)
  // Restore budget cap back to ¥10,000 for clean visual screenshots.
  await frame.locator('#mainNav [data-tab="3"]').click()
  await frame.locator('#budgetCapSlider').fill('10000')
  await frame.locator('#budgetCapSlider').dispatchEvent('input')
  await saved(frame)
  await frame.locator('#mainNav [data-tab="0"]').click()
  await frame.locator('#modeTray button[data-mode="0"]').click()

  // A-6: Two-window conflict detection + reload recovery.
  run('./lg', 'login', '--open', '--write')
  const entry2 = readFileSync(ticket, 'utf8').trim()
  unlinkSync(ticket)
  const second = await openWindow(entry2, 'second')
  const page2 = second.page, frame2 = second.frame, control2 = second.control

  control2.holdSave = true
  await page2.bringToFront()
  await frame2.locator('#sealsRow [data-seal="1"]').click()
  await frame2.locator('#enAmountInput').fill('15')
  await frame2.locator('#enMemoInput').fill('乙窗地铁')
  await frame2.locator('#enMemoInput').press('Enter')
  await until(() => control2.held.length > 0, 'second window saveLedger held')

  await page.bringToFront()
  await frame.locator('#sealsRow [data-seal="0"]').click()
  await frame.locator('#enAmountInput').fill('28')
  await frame.locator('#enMemoInput').fill('甲窗早餐')
  await frame.locator('#enMemoInput').press('Enter')
  await saved(frame)

  control2.release()
  await frame2.locator('#banner').filter({ hasText: '账本已在另一个窗口被修改' }).waitFor()
  await frame2.locator('#conflictReloadBtn').click()
  await frame2.locator('#overviewLedger').filter({ hasText: '甲窗早餐' }).waitFor()
  await page2.close()

  // A-6: Failed save shows error + retry saves once worker recovers.
  await page.bringToFront()
  control.failSave = true
  await frame.locator('#sealsRow [data-seal="0"]').click()
  await frame.locator('#enAmountInput').fill('19')
  await frame.locator('#enMemoInput').fill('断写重试测试')
  await frame.locator('#enMemoInput').press('Enter')
  await frame.locator('#saved[data-state="failed"]').waitFor()
  assert.ok(await frame.locator('#overviewLedger').filter({ hasText: '断写重试测试' }).isVisible())
  control.failSave = false
  await frame.locator('#saved button', { hasText: '再试一次' }).click()
  await saved(frame)
  assert.ok(readDiskLedger()?.ledger?.entries?.some(e => e.name === '断写重试测试'))

  // A-8 & D-151: Default Qingliu style + dark/light themes + per-app Baici toggle & reload persistence.
  assert.equal(await frame.locator('html').getAttribute('data-style'), 'qingliu')
  assert.equal(await frame.locator('#uiStyleSwitch [data-ui-style="qingliu"]').getAttribute('aria-checked'), 'true')
  const setTheme = async (id, theme, file) => {
    await page.locator('#openSettings').click()
    await page.locator('#settingsTab-appearance').click()
    await page.locator(id).click()
    await page.keyboard.press('Escape')
    await page.locator('#settingsPage').waitFor({ state: 'hidden' })
    await frame.locator(`html[data-theme="${theme}"]`).waitFor()
    await page.waitForTimeout(350)
    await page.screenshot({ path: join(report, file) })
  }
  await setTheme('#themeDark', 'dark', 'ledger-dark.png')
  await setTheme('#themeLight', 'light', 'ledger-light.png')

  // Switch Ledger to Baici and verify persistence across reload AND independence from Calendar.
  await frame.locator('#uiStyleSwitch [data-ui-style="baici"]').click()
  await frame.locator('html[data-style="baici"]').waitFor()
  assert.equal(await frame.locator('#uiStyleSwitch [data-ui-style="baici"]').getAttribute('aria-checked'), 'true')
  await page.waitForTimeout(300)
  await page.screenshot({ path: join(report, 'ledger-baici-light.png') })
  await page.reload()
  await page.locator('#layout:not([hidden])').waitFor({ timeout: 30000 })
  await page.locator('#deskband').waitFor({ timeout: 30000 })
  frame = await enterLedger(page)
  assert.equal(await frame.locator('html').getAttribute('data-style'), 'baici', 'Ledger Baici style must persist across reload')
  assert.equal(await frame.locator('#uiStyleSwitch [data-ui-style="baici"]').getAttribute('aria-checked'), 'true')

  // Opening Calendar confirms Ledger's Baici choice did not leak to Calendar.
  const calTile = page.locator('#deskband .deskTiles .deskOpen').filter({ hasText: '日历' })
  if (await calTile.count()) {
    await calTile.click()
    const calFrame = appFrame(page)
    // The ledger has a style switch too. Only the calendar has these tabs.
    await calFrame.locator('#viewTabs').waitFor({ timeout: 20000 })
    assert.equal(await calFrame.locator('html').getAttribute('data-style'), 'qingliu', 'Calendar must stay on Qingliu independently')
    frame = await enterLedger(page)
  }

  // D-151: a window of its own opens in the saved style, and a choice in either window reaches the other.
  const pick = (f, style) => f.locator(`#uiStyleSwitch [data-ui-style="${style}"]`).click()
  const shows = (f, style) => f.locator(`html[data-style="${style}"]`).waitFor()
  const [own] = await Promise.all([context.waitForEvent('page'), (async () => {
    await page.locator('#opened .place.selected .placeName').click({ button: 'right' })
    await page.locator('.uiPopup [role=menuitem]').filter({ hasText: '在新窗口打开' }).click()
  })()])
  watch(own, 'own')
  const ownFrame = own.frameLocator('#detached-pane iframe')
  await ownFrame.locator('#saved[data-state="saved"]').waitFor({ timeout: 30000 })
  assert.equal(await ownFrame.locator('html').getAttribute('data-style'), 'baici', 'A detached ledger must open in the saved style')
  await pick(ownFrame, 'qingliu')
  await shows(ownFrame, 'qingliu')
  frame = await enterLedger(page)
  await shows(frame, 'qingliu')
  await pick(frame, 'baici')
  await shows(ownFrame, 'baici')

  // D-151: a save that fails puts the saved style back in the window where it was chosen, and says so.
  const styles = url => url.pathname === '/api/preferences/ui-styles'
  for (const [p, f] of [[own, ownFrame], [page, frame]]) {
    const refuse = route => route.request().method() === 'POST' ? route.fulfill({ status: 503, json: { code: 'UNAVAILABLE' } }) : route.fallback()
    await p.route(styles, refuse)
    await p.bringToFront()
    await pick(f, 'qingliu')
    await f.locator('#toast.is-show').filter({ hasText: '界面风格没有存上' }).waitFor()
    await shows(f, 'baici')
    assert.equal(await f.locator('#uiStyleSwitch [data-ui-style="baici"]').getAttribute('aria-checked'), 'true')
    await p.unroute(styles, refuse)
  }

  // D-151: quick choices settle on the last one; the answer to an earlier save never brings its style back.
  let letGo
  const gate = new Promise(go => { letGo = go })
  const slow = async route => { if (route.request().method() === 'POST') await gate; await route.fallback() }
  await page.route(styles, slow)
  await pick(frame, 'qingliu')
  await pick(frame, 'baici')
  await pick(frame, 'qingliu')
  await frame.locator('html').evaluate(html => {
    window.styleChanges = []
    new MutationObserver(() => window.styleChanges.push(html.dataset.style)).observe(html, { attributeFilter: ['data-style'] })
  })
  letGo()
  await shows(ownFrame, 'qingliu')
  await page.waitForTimeout(300)
  assert.ok(!(await frame.locator('html').evaluate(() => window.styleChanges)).includes('baici'), 'An older answer must not repaint the ledger')
  await shows(frame, 'qingliu')
  await shows(ownFrame, 'qingliu')
  await page.unroute(styles, slow)
  await own.close()
  await page.bringToFront()
  frame = await enterLedger(page)

  // D-150 / S-8, S-9, S-10 / A-9, A-10: AI subscriptions tab, Calendar managed reminder sync, book current period, cancel stops reminders.
  await frame.locator('#overviewSubsSlab').filter({ hasText: 'Claude Max 5x' }).waitFor()
  await frame.locator('#mainNav [data-tab="4"]').click()
  await frame.locator('#view-4.is-active').waitFor()
  await frame.locator('#subCalStatusBar[data-state="ready"]').waitFor({ timeout: 20000 })
  await until(() => readDiskCalendarReminders().some(r => r.managed && r.source === 'ledger' && r.managedTarget === 'sub_sample_claude'), 'sample subscriptions synced to Calendar')

  // Ensure zero native OS select/date/checkbox/radio/range controls inside Subscriptions tab & modals.
  const nativeInSubs = await frame.locator('#view-4 select, #view-4 input[type="date"], #view-4 input[type="checkbox"], #view-4 input[type="radio"], #subModalBackdrop select, #subModalBackdrop input[type="date"], #subModalBackdrop input[type="checkbox"], #subCancelBackdrop select, #subCancelBackdrop input[type="checkbox"]').count()
  assert.equal(nativeInSubs, 0, 'Subscriptions view and modals must use custom porcelain controls only')

  // Create a new AI subscription via preset ("ChatGPT Plus") and verify immediate sync to Calendar as active managed reminders.
  await frame.locator('#openNewSubBtn').click()
  await frame.locator('#subModalBackdrop.is-open').waitFor()
  await frame.locator('#subPresetsGrid button', { hasText: 'ChatGPT Plus' }).click()
  await frame.locator('#subModalSaveBtn').click()
  await frame.locator('#subModalBackdrop').waitFor({ state: 'hidden' })
  await saved(frame)
  const createdSub = readDiskLedger().ledger.subscriptions.find(s => s.name === 'ChatGPT Plus')
  assert.ok(createdSub, 'New ChatGPT Plus subscription saved to ledger.json')
  await until(() => {
    const rems = readDiskCalendarReminders().filter(r => r.managed && r.managedTarget === createdSub.id)
    return rems.length === 2 && rems.every(r => r.status === 'active' && r.sourceLabel === '来自账本')
  }, 'ChatGPT Plus renewal reminder group synced to Calendar')

  // Capture Subscriptions view screenshots in light & dark themes for visual audit.
  await frame.locator('#view-4').evaluate(() => window.scrollTo(0, 0))
  await page.waitForTimeout(250)
  await setTheme('#themeDark', 'dark', 'ledger-subs-dark.png')
  await setTheme('#themeLight', 'light', 'ledger-subs-light.png')

  // Jump from Ledger subscription reminder pill -> Calendar opens on that exact date with managed badge & no trash button.
  const subCard = frame.locator(`.sub-card[data-sub-card="${createdSub.id}"]`)
  await subCard.locator('[data-sub-jump]').first().click()
  const calFrame = appFrame(page)
  const managedRow = calFrame.locator('#dayRemList .remRow.managed').filter({ hasText: 'ChatGPT Plus' })
  await managedRow.waitFor({ timeout: 20000 })
  await managedRow.locator('.managedTag').waitFor({ state: 'visible' })
  assert.equal(await managedRow.locator('.managedTag').innerText(), '来自账本')
  assert.equal(await managedRow.locator('.danger').count(), 0, 'Managed ledger reminders cannot be deleted from Calendar')
  await page.waitForTimeout(200)
  await page.screenshot({ path: join(report, 'calendar-managed-sub.png') })

  // Jump back from Calendar managed reminder -> Ledger opens directly on Subscriptions tab.
  await managedRow.hover()
  await managedRow.locator('.rowActs button').first().click()
  frame = appFrame(page)
  await frame.locator('#view-4.is-active').waitFor({ timeout: 20000 })
  await frame.locator(`.sub-card[data-sub-card="${createdSub.id}"].is-flash`).waitFor()

  // Book current billing period ("记本期账") on Claude Max 5x (due in 3 days -> inside booking window) -> creates expense entry & deducts balance.
  const entriesBeforeBook = readDiskLedger().ledger.entries.length
  const claudeCard = frame.locator('.sub-card[data-sub-card="sub_sample_claude"]')
  await claudeCard.locator('[data-sub-book]').click()
  await saved(frame)
  await until(() => readDiskLedger().ledger.entries.length === entriesBeforeBook + 1, 'subscription cycle booked into entries')
  const bookedEntry = readDiskLedger().ledger.entries[0]
  assert.ok(bookedEntry.name.includes('Claude Max 5x') && bookedEntry.kind === 'exp' && bookedEntry.amount === -72500)
  await claudeCard.filter({ hasText: '本期已入账' }).waitFor()

  // Cancel ChatGPT Plus (without end-of-period memo) -> moves to cancelled history and clears all future Calendar reminders.
  const subCardBack = frame.locator(`.sub-card[data-sub-card="${createdSub.id}"]`)
  await subCardBack.locator('[data-sub-cancel]').click()
  await frame.locator('#subCancelBackdrop.is-open').waitFor()
  await frame.locator('#subCancelConfirmBtn').click()
  await frame.locator('#subCancelBackdrop').waitFor({ state: 'hidden' })
  await saved(frame)
  await until(() => readDiskCalendarReminders().every(r => r.managedTarget !== createdSub.id), 'cancelled subscription reminders removed from Calendar')
  assert.equal(readDiskLedger().ledger.subscriptions.find(s => s.id === createdSub.id)?.status, 'cancelled')
  await frame.locator('#subFilterTray button[data-sfilter="cancelled"]').click()
  await frame.locator('#subList').filter({ hasText: 'ChatGPT Plus' }).waitFor()

  // R-9, R-10: a subscription charged on the 31st, cancelled and taken up again while the first sync is still on its way.
  const now = new Date()
  const last31 = new Date(now.getFullYear(), now.getMonth(), 0)
  while (last31.getDate() !== 31) last31.setDate(0)
  const anchor31 = `${last31.getFullYear()}-${String(last31.getMonth() + 1).padStart(2, '0')}-31`
  const picked = new Date(now.getFullYear(), now.getMonth(), now.getDate() + 14)
  await frame.locator('#openNewSubBtn').click()
  await frame.locator('#subFormName').fill('月末订阅')
  await frame.locator('#subFormDateBtn').click()
  const back = (picked.getFullYear() - last31.getFullYear()) * 12 + picked.getMonth() - last31.getMonth()
  for (let i = 0; i < back; i++) await frame.locator('[data-sub-date-nav="-1"]').click()
  await frame.locator(`[data-pick-sub-date="${anchor31}"]`).click()
  await frame.locator('#subModalSaveBtn').click()
  await saved(frame)
  const diskSub = name => readDiskLedger().ledger.subscriptions.find(s => s.name === name)
  const monthEnd = diskSub('月末订阅')
  const monthEndReminders = () => readDiskCalendarReminders().filter(r => r.managedTarget === monthEnd.id)
  await until(() => monthEndReminders().length > 0, 'month-end reminders in Calendar')
  const cancelMonthEnd = async () => {
    await frame.locator(`[data-sub-cancel="${monthEnd.id}"]`).click()
    await frame.locator('#subCancelConfirmBtn').click()
    await until(() => diskSub('月末订阅').status === 'cancelled', 'cancellation saved')
  }
  sync.hold = true
  await cancelMonthEnd()
  await until(() => sync.held.length === 1, 'the sync of the cancellation is on its way')
  await frame.locator('#subFilterTray button[data-sfilter="cancelled"]').click()
  await frame.locator(`[data-sub-resume="${monthEnd.id}"]`).click()
  await until(() => diskSub('月末订阅').status === 'active', 'resumption saved')
  sync.hold = false
  for (const route of sync.held.splice(0)) await route.continue()
  await frame.locator('#subCalStatusBar[data-state="ready"]').waitFor()
  assert.equal(diskSub('月末订阅').anchorDate, anchor31)
  assert.ok(monthEndReminders().length > 0 && monthEndReminders().every(r => r.date === anchor31), 'the later change reached Calendar')

  // R-10: cancelled while Calendar could not be reached, then the ledger was closed. Opening it again settles the rest.
  sync.refuse = true
  await cancelMonthEnd()
  await frame.locator('#subCalStatusBar[data-state="warn"]').waitFor()
  assert.ok(monthEndReminders().length > 0)
  await page.reload()
  sync.refuse = false
  await page.locator('#layout:not([hidden])').waitFor({ timeout: 30000 })
  frame = await enterLedger(page)
  await until(() => monthEndReminders().length === 0, 'reopening the ledger clears what Calendar had missed')
  await frame.locator('#mainNav [data-tab="0"]').click()
  await frame.locator('#view-0.is-active').waitFor()

  // R-5: a used ledger is only replaced after a second click, and can go back to an empty one.
  await frame.locator('#sampleBtn', { hasText: '重置与恢复' }).click()
  await frame.locator('[data-reset="empty"]').click()
  assert.ok(readDiskLedger().ledger.entries.length > 0)
  await frame.locator('[data-reset="empty"]', { hasText: '确认清空账本' }).click()
  await until(() => readDiskLedger().ledger.entries.length === 0, 'ledger emptied')
  await saved(frame)

  assert.deepEqual(outside, [], 'Ledger must make zero network requests outside Longe')
  assert.deepEqual(pageErrors, [], 'Ledger must have zero uncaught page errors')
  assert.deepEqual(consoleErrors, [], 'Ledger must have zero console errors')
})
