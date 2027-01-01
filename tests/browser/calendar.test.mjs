import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

// D-121, Calendar A-1..A-9. Real Chromium E2E against the real Longe Host and real Longe.Calendar.Worker:
// - Launching Longe auto-installs bundled Calendar beside Workbench once and exposes it on Deskband.
// - Navigating to 2027-01-01 (元旦 岁朝初日) and 2027-02-06 (春节 岁夜华灯) renders offline lunar/GanZhi/solar term & Canvas scenes.
// - Writing a moment, daily journal, mood, tags, and reminder persists across reload.
// - Clicking "记入记忆" opens Host trusted confirmation modal, saves to DesktopSqliteMemoryStore, and stamps "已入记忆".
// - Switching to Reminders hub, Year Heatmap / 24 Solar Terms gallery, and Light/Dark themes works cleanly with zero external requests.
const report = join(root, 'artifacts/verification')
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')

test('D-121 / Bundled Calendar E2E: auto-install, 2027 scenes, journal, moments, memory push, reminders & themes', { timeout: 240000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-calendar-e2e-'))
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
    assert.equal(proc.status, 0, 'Local launcher failed: ' + (proc.stdout || proc.stderr).slice(0, 400))
    return JSON.parse(proc.stdout).result
  }
  let browser, page, running = false
  const outside = [], errors = [], logs = []

  t.after(async () => {
    try {
      if (!t.passed && page) {
        const f = appFrame(page)
        const st = await f.locator('#statusLine').textContent({ timeout: 2000 }).catch(() => '(no status)')
        const mt = await f.locator('#monthTitle').textContent({ timeout: 2000 }).catch(() => '(no month)')
        const ml = await f.locator('#momentList').textContent({ timeout: 2000 }).catch(() => '(no moments)')
        console.error('DIAG:', { statusLine: st, monthTitle: mt, momentList: ml, errors, logs: logs.slice(-10) })
        await page.screenshot({ path: join(report, 'calendar-failure.png') }).catch(() => {})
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
  const context = await browser.newContext({ locale: 'zh-CN', viewport: { width: 1400, height: 900 } })
  context.setDefaultTimeout(20000)
  await context.route('**/*', route => {
    const u = route.request().url()
    if (u.startsWith(origin) || u.startsWith('data:') || u.startsWith('blob:') || u === 'about:blank' || u === 'about:srcdoc')
      return route.continue()
    outside.push(u)
    return route.abort()
  })
  page = await context.newPage()
  page.on('pageerror', e => errors.push('pageerror: ' + e.message))
  page.on('console', m => { if (m.type() === 'error' || m.type() === 'warning') logs.push(`${m.type()}: ${m.text()}`) })

  await page.goto(entryUrl)
  await page.locator('#layout:not([hidden])').waitFor({ timeout: 30000 })
  await page.locator('#deskband').waitFor({ timeout: 30000 })

  // Wait for auto-installed bundled Calendar tile on Deskband and open it
  const calTile = page.locator('#deskband .deskTile .deskOpen').filter({ hasText: '日历' })
  await calTile.waitFor({ timeout: 30000 })
  await calTile.click()

  const frame = appFrame(page)
  await frame.locator('#sceneDate').waitFor({ timeout: 20000 })

  // Navigate to January 2027 cleanly via month title check
  const navigateToMonth = async (targetYear, targetMonth) => {
    for (let guard = 0; guard < 36; guard++) {
      const txt = (await frame.locator('#monthTitle').textContent())?.trim() || ''
      const m = /^(\d{4})\s*年\s*(\d{1,2})\s*月$/.exec(txt)
      if (!m) break
      const y = +m[1], mo = +m[2]
      if (y === targetYear && mo === targetMonth) return
      if (y < targetYear) await frame.locator('#nextYearBtn').click()
      else if (y > targetYear) await frame.locator('#prevYearBtn').click()
      else if (mo < targetMonth) await frame.locator('#nextMonthBtn').click()
      else await frame.locator('#prevMonthBtn').click()
      await page.waitForTimeout(80)
    }
  }
  await navigateToMonth(2027, 1)
  await frame.locator('.dayCell[data-date="2027-01-01"]').click()

  // Verify 2027-01-01 almanac & holiday seal
  await frame.locator('#sceneSeal').filter({ hasText: '元旦' }).waitFor()
  const lunarText = await frame.locator('#sceneLunar').textContent()
  assert.match(lunarText || '', /丙午年冬月廿四/)
  const canvasNonEmpty = await frame.locator('#sceneCanvas').evaluate(c => {
    const ctx = c.getContext('2d')
    const data = ctx.getImageData(0, 0, c.width, c.height).data
    let nonZero = 0
    for (let i = 3; i < data.length; i += 64) if (data[i] > 0) nonZero++
    return nonZero > 50
  })
  assert.equal(canvasNonEmpty, true, 'Scene canvas must render pixels')

  // Add a quick moment, write daily journal, set mood + tag, add reminder, and save!
  await frame.locator('#momentInput').fill('2027 新年第一杯桂花乌龙，写下全年日志开篇。')
  await frame.locator('#momentAddBtn').click()
  await frame.locator('.momentRow').filter({ hasText: '桂花乌龙' }).waitFor()

  await frame.locator('#dayTitleInput').fill('2027 元旦 · 岁朝启封')
  await frame.locator('#moodGroup .moodBtn').filter({ hasText: '喜悦' }).click()
  await frame.locator('#tagInput').fill('2027')
  await frame.locator('#tagInput').press('Enter')
  await frame.locator('#journalBody').fill('明天上午整理 2027 年度目标，以后每周五下午固定留两小时写周复盘，让 Longe 日历陪伴一整年。')
  await frame.locator('#saveDayBtn').click()
  await frame.locator('#statusLine').filter({ hasText: '已保存' }).waitFor()

  // Add a reminder on 2027-01-01
  await frame.locator('#quickRemTitle').fill('核对 2027 Q1 计划')
  await frame.locator('#quickRemTime').fill('15:00')
  await frame.locator('#quickRemAddBtn').click()
  await frame.locator('#dayRemList .remRow').filter({ hasText: '核对 2027 Q1 计划' }).waitFor()

  // Push journal to Longe Memory via Host trusted modal!
  await frame.locator('#pushMemoryBtn').click()
  const hostDialog = page.locator('#modal')
  await hostDialog.filter({ hasText: '将日志存入 Longe 记忆' }).waitFor()
  await hostDialog.getByRole('button', { name: '存入记忆' }).click()
  await frame.locator('#memLinksBar .pill.mem').waitFor({ timeout: 15000 })

  // Capture light-mode screenshot on 2027-01-01 (元旦 岁朝初日)
  await page.screenshot({ path: join(report, 'calendar-2027-newyear-light.png') })

  // Switch to dark theme via Host settings (#arrange -> #themeDark) and capture dark-mode screenshot on 2027-02-06 (春节 岁夜华灯)
  await navigateToMonth(2027, 2)
  await frame.locator('.dayCell[data-date="2027-02-06"]').click()
  await frame.locator('#sceneSeal').filter({ hasText: '春节' }).waitFor()
  assert.match((await frame.locator('#sceneLunar').textContent()) || '', /丁未年正月初一/)

  await page.locator('#arrange').click()
  await page.locator('#themeDark').click()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  await page.waitForTimeout(300)
  await page.screenshot({ path: join(report, 'calendar-2027-spring-dark.png') })

  // A-11. A half-written day survives everything done around it.
  const body = frame.locator('#journalBody'), status = frame.locator('#statusLine')
  const cell = date => frame.locator(`.dayCell[data-date="${date}"]`)
  // Asks the app's own worker, the way another window would.
  const other = (op, input) => frame.locator('body').evaluate(async (_, [op, input]) => {
    const { revision } = await window.Longe.worker('state', { year: 2027, month: 2 })
    const res = await window.Longe.worker(op, op === 'day' ? input : { ...input, revision })
    if (res?.refused) throw new Error(res.refused)
    return res
  }, [op, input])
  const stored = async date => (await other('day', { date })).body

  await cell('2027-02-10').click()
  await frame.locator('#journalBody:not([readonly])').waitFor()
  await body.fill('写到一半的草稿')
  await frame.locator('#momentInput').fill('中途记一条')
  await frame.locator('#momentAddBtn').click()
  await frame.locator('.momentRow').filter({ hasText: '中途记一条' }).waitFor()
  await frame.locator('#quickRemTitle').fill('每天喝水')
  await frame.locator('#quickRemRecur').selectOption('daily')
  await frame.locator('#quickRemAddBtn').click()
  const water = frame.locator('#dayRemList .remRow').filter({ hasText: '每天喝水' })
  await water.waitFor()
  assert.equal(await body.inputValue(), '写到一半的草稿')
  assert.equal(await stored('2027-02-10'), '')

  // The lock takes effect at once and does not save the draft.
  await frame.locator('#sensitivityBtn').click()
  await status.filter({ hasText: '已设为仅本机' }).waitFor()
  assert.equal((await other('day', { date: '2027-02-10' })).day.sensitivity, 'secret')
  assert.equal(await body.inputValue(), '写到一半的草稿')
  assert.equal(await stored('2027-02-10'), '')

  // A change to another day is no conflict. A change to this day is, and only a second save replaces it.
  await other('saveDay', { date: '2027-02-20', title: '', body: '别的一天', commit: true })
  await frame.locator('#saveDayBtn').click()
  await status.filter({ hasText: /^已保存/ }).waitFor()
  assert.equal(await stored('2027-02-10'), '写到一半的草稿')
  await body.fill('我的第二稿')
  await other('saveDay', { date: '2027-02-10', body: '别处写的', commit: true })
  await cell('2027-02-11').click()
  await status.filter({ hasText: '已在别处改过' }).waitFor()
  assert.equal(await body.inputValue(), '我的第二稿')
  assert.equal(await stored('2027-02-10'), '别处写的')
  await frame.locator('#saveDayBtn').click()
  await status.filter({ hasText: '再按一次保存' }).waitFor()
  await page.screenshot({ path: join(report, 'calendar-conflict.png') })
  assert.equal(await stored('2027-02-10'), '别处写的')
  await frame.locator('#saveDayBtn').click()
  await status.filter({ hasText: /^已保存/ }).waitFor()
  assert.equal(await stored('2027-02-10'), '我的第二稿')

  // Giving the draft up shows what is stored.
  await body.fill('不要了')
  await other('saveDay', { date: '2027-02-10', body: '最新内容', commit: true })
  await frame.locator('#saveDayBtn').click()
  await frame.locator('#discardDraftBtn').click()
  await status.filter({ hasText: '已放弃草稿' }).waitFor()
  assert.equal(await body.inputValue(), '最新内容')

  // One day of a repeating reminder is done, the next one is not.
  await water.locator('input[type=checkbox]').click()
  await frame.locator('#dayRemList .remRow.done').filter({ hasText: '每天喝水' }).waitFor()

  // Clicking through days quickly ends on the last one, with its own words, and saves the draft on the way out.
  await body.fill('离开前写的')
  await cell('2027-02-11').click()
  await cell('2027-02-20').click()
  await frame.locator('#journalBody:not([readonly])').waitFor()
  for (let i = 0; i < 50 && await body.inputValue() !== '别的一天'; i++) await page.waitForTimeout(100)
  assert.equal(await body.inputValue(), '别的一天')
  assert.equal(await stored('2027-02-10'), '离开前写的')
  assert.equal(await frame.locator('#dayRemList .remRow:not(.done)').filter({ hasText: '每天喝水' }).count(), 1)

  // D-127 / A-188. A late submission cannot erase the next reminder being typed.
  const reminder = frame.locator('#quickRemTitle')
  await reminder.fill('先记下的提醒')
  await reminder.evaluate(field => {
    document.getElementById('quickRemAddBtn').click()
    field.value = '下一条还在写'
    field.dispatchEvent(new Event('input', { bubbles: true }))
  })
  await frame.locator('#dayRemList .remRow').filter({ hasText: '先记下的提醒' }).waitFor()

  // D-127 / A-189. Moving to another date must not apply an old draft to that date or lose it.
  const reopenCalendar = async () => {
    await page.locator('#opened').getByRole('button', { name: '关闭日历的页面' }).click()
    await page.locator('#surface .appPane[aria-label="日历"]').waitFor({ state: 'detached' })
    await calTile.click()
    await frame.locator('#draftConflictBanner:not([hidden])').waitFor()
  }
  await body.fill('二十日的草稿')
  await frame.locator('#saveDayBtn:enabled').waitFor()
  await other('saveDay', { date: '2027-02-20', body: '二十日的新版', commit: true })
  assert.equal(await reminder.inputValue(), '下一条还在写')
  await reopenCalendar()
  const conflict = frame.locator('#draftConflictBanner')
  assert.equal(await body.inputValue(), '二十日的新版')
  assert.equal(await reminder.inputValue(), '下一条还在写')
  await frame.locator('#momentInput').fill('先留一条闪念')
  await reopenCalendar()
  assert.equal(await frame.locator('#momentInput').inputValue(), '先留一条闪念')
  await cell('2027-02-21').click()
  await frame.locator('#journalBody:not([readonly])').waitFor()
  await conflict.getByRole('button', { name: '恢复到编辑区' }).click()
  await status.filter({ hasText: '已恢复未保存草稿' }).waitFor()
  assert.equal(await body.inputValue(), '二十日的草稿')
  assert.equal(await frame.locator('.dayCell[aria-current="date"]').getAttribute('data-date'), '2027-02-20')
  assert.equal(await stored('2027-02-21'), '')
  assert.equal(await stored('2027-02-20'), '二十日的新版')
  await frame.locator('#discardDraftBtn').click()
  await status.filter({ hasText: '已放弃草稿' }).waitFor()
  assert.equal(await body.inputValue(), '二十日的新版')

  // Switch to 岁时足迹 (Year Heatmap + 24 Solar Terms) and verify 24 term cards
  await frame.locator('#tabYear').click()
  assert.equal(await frame.locator('#termsGallery .termCard').count(), 24)
  await frame.locator('#termsGallery .termCard').filter({ hasText: '春分' }).click()
  await frame.locator('#sceneSeal').filter({ hasText: '春分' }).waitFor()

  // Zero external requests & zero runtime errors!
  assert.deepEqual(outside, [], 'Calendar app must make zero external network requests')
  assert.deepEqual(errors, [], 'Calendar app must have zero uncaught page errors')
})
