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

  // Any month is two steps away: open the month, turn to the year.
  const navigateToMonth = async (year, month) => {
    const title = frame.locator('#monthTitle'), want = `${year} 年 ${month} 月`
    if (await title.textContent() === want) return
    await frame.locator('#monthBtn').click()
    const pick = frame.getByRole('dialog', { name: '选择月份' })
    for (let shown; (shown = parseInt(await pick.locator('b').textContent(), 10)) !== year;)
      await pick.getByRole('button', { name: shown < year ? '下一年' : '上一年' }).click()
    await pick.getByRole('button', { name: `${month} 月`, exact: true }).click()
    await title.filter({ hasText: want }).waitFor()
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
  await frame.locator('#moodBtn').click()
  await frame.getByRole('option', { name: '喜悦' }).click()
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
  await frame.locator('#moreBtn').click()
  await frame.getByRole('menuitem', { name: /^记入记忆/ }).click()
  const hostDialog = page.locator('#modal')
  await hostDialog.filter({ hasText: '将日志存入 Longe 记忆' }).waitFor()
  await hostDialog.getByRole('button', { name: '存入记忆' }).click()
  await frame.locator('#memLinksBar .pill.mem').waitFor({ timeout: 15000 })
  // The Host says so in a strip above the page and takes it away after five seconds, which moves the whole page up.
  await page.locator('#note').filter({ hasText: '已存入 Longe 记忆' }).waitFor({ state: 'hidden', timeout: 15000 })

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

  // R-2. One solar term is one painting whichever of its days is opened first, and nothing is painted under the words.
  const cell = date => frame.locator(`.dayCell[data-date="${date}"]`)
  const painted = async day => {
    await cell(`2027-02-${String(day).padStart(2, '0')}`).click()
    await frame.locator('#sceneDate').filter({ hasText: `2027 年 2 月 ${day} 日` }).waitFor({ state: 'attached' })
    // Compared small: reading the canvas itself makes the browser change how it draws edges.
    return frame.locator('#sceneCanvas').evaluate(canvas => {
      const small = new OffscreenCanvas(64, 24).getContext('2d', { willReadFrequently: true })
      small.drawImage(canvas, 0, 0, 64, 24)
      const words = document.getElementById('inscription'), clear = parseFloat(getComputedStyle(canvas).getPropertyValue('--clear'))
      return { ink: [...small.getImageData(0, 0, 64, 24).data].filter((_, i) => i % 4 === 3), covered: words.offsetLeft + words.scrollWidth - clear }
    })
  }
  const apart = (a, b) => Math.max(...a.ink.map((v, i) => Math.abs(v - b.ink[i])))
  const plain = await painted(17), nextTerm = await painted(20)
  const holiday = await painted(9) // a public holiday: a longer line of words over the same painting
  assert.ok(apart(plain, nextTerm) > 60, 'Another solar term must be another painting')
  assert.ok(apart(plain, holiday) < 12, `The painting moved by ${apart(plain, holiday)} within one solar term`)
  for (const day of [plain, holiday]) assert.ok(day.covered <= 0, `The painting shows through ${day.covered}px of the words`)

  // A-11. A half-written day survives everything done around it.
  const body = frame.locator('#journalBody'), status = frame.locator('#statusLine')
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
  await frame.locator('#quickRemRecur').click()
  await frame.getByRole('option', { name: '每天' }).click()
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
  const note = frame.locator('#saveNote'), save = frame.locator('#saveDayBtn')
  await note.filter({ hasText: '已在别处改过' }).waitFor()
  assert.equal(await save.textContent(), '保存')
  assert.equal(await body.inputValue(), '我的第二稿')
  assert.equal(await stored('2027-02-10'), '别处写的')
  await save.click()
  await note.filter({ hasText: '会盖掉别处的改动' }).waitFor()
  assert.equal(await save.textContent(), '覆盖保存')
  await page.screenshot({ path: join(report, 'calendar-conflict.png') })
  // R-3, R-4. Neither memory action is consent to overwrite an edit from another window.
  const idle = () => frame.locator('body').evaluate(async () => { await busyDone })
  for (const id of ['pushMemoryBtn', 'distillAgentBtn']) {
    await frame.locator('#moreBtn').click()
    await frame.locator('#' + id).click()
    await idle()
    assert.equal(await hostDialog.isVisible(), false)
    assert.equal(await stored('2027-02-10'), '别处写的')
    assert.equal(await body.inputValue(), '我的第二稿')
    assert.equal(await save.textContent(), '覆盖保存')
  }
  assert.equal(await stored('2027-02-10'), '别处写的')
  await save.click()
  await status.filter({ hasText: /^已保存/ }).waitFor()
  assert.equal(await note.isVisible(), false)
  assert.equal(await save.textContent(), '保存')
  assert.equal(await stored('2027-02-10'), '我的第二稿')

  // Hold actual worker requests while interacting with the page, then wait for their replies.
  const hold = () => frame.locator('body').evaluate(() => {
    const real = window.ask, gate = new Promise(go => { window.letGo = () => { window.ask = real; go() } })
    window.ask = async (...call) => { await gate; return real(...call) }
  })
  const letGo = () => frame.locator('body').evaluate(() => window.letGo())

  // Giving the draft up shows what is stored.
  await body.fill('不要了')
  await other('saveDay', { date: '2027-02-10', body: '最新内容', commit: true })
  await frame.locator('#saveDayBtn').click()
  await note.filter({ hasText: '会盖掉别处的改动' }).waitFor()
  await hold()
  await frame.locator('#discardDraftBtn').click()
  assert.equal(await body.isEditable(), false)
  assert.equal(await frame.locator('#tagInput').isEditable(), false)
  await letGo()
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

  // A-11. While loading another day even an uncommitted tag belongs to the old editor.
  await hold()
  await cell('2027-02-12').click()
  assert.equal(await body.isEditable(), false)
  assert.equal(await frame.locator('#tagInput').isEditable(), false)
  await letGo()
  await frame.locator('#journalBody:not([readonly])').waitFor()
  await cell('2027-02-20').click()
  await frame.locator('#journalBody:not([readonly])').waitFor()

  // What is changed while the draft is being saved on the way out is saved too, and so is a tag typed without Enter. Neither follows to the next day.
  await frame.locator('#tagInput').fill('晨读')
  await hold()
  await cell('2027-02-11').click()
  await frame.locator('#moodBtn').click()
  await frame.getByRole('option', { name: '沉思' }).click()
  await letGo()
  await frame.locator('#sceneDate').filter({ hasText: '2027 年 2 月 11 日' }).waitFor({ state: 'attached' })
  await frame.locator('#journalBody:not([readonly])').waitFor()
  const left = (await other('day', { date: '2027-02-20' })).day
  assert.deepEqual([left.tags, left.mood], [['晨读'], 'reflective'])
  assert.equal(await frame.locator('#tagInput').inputValue(), '')

  // The next reminder can be typed while the last one is still being added.
  const title = frame.locator('#quickRemTitle')
  await hold()
  await title.fill('先加这一条')
  await title.press('Enter')
  await title.fill('接着写下一条')
  await letGo()
  await frame.locator('#dayRemList .remRow').filter({ hasText: '先加这一条' }).waitFor()
  await frame.locator('body').evaluate(async () => { await busyDone })
  assert.equal(await title.inputValue(), '接着写下一条')
  await hold()
  await title.press('Enter')
  await frame.locator('#quickRemTime').fill('18:45')
  await frame.locator('#quickRemRecur').click()
  await frame.getByRole('option', { name: '每周', exact: true }).click()
  await letGo()
  await idle()
  assert.equal(await title.inputValue(), '接着写下一条')
  assert.equal(await frame.locator('#quickRemTime').inputValue(), '18:45')
  assert.equal(await frame.locator('#quickRemRecur').evaluate(b => b.value), 'weekly')
  await title.fill('')

  // Search results open again after they were closed once, and opening one goes to its day.
  const search = frame.locator('#searchInput'), hits = frame.locator('#searchResults .hit')
  // A-3. A late response cannot take the place of an unrelated open menu.
  await hold()
  await search.fill('桂花乌龙')
  await search.press('Enter')
  await frame.locator('#searchCloseBtn').click()
  await frame.locator('#moreBtn').click()
  await letGo()
  await other('day', { date: '2027-02-11' })
  assert.equal(await frame.locator('#pushMemoryBtn').isVisible(), true)
  assert.equal(await frame.locator('#searchResults').isVisible(), false)
  await page.keyboard.press('Escape')
  await search.fill('桂花乌龙')
  await hits.first().waitFor()
  await search.press('Escape')
  await hits.first().waitFor({ state: 'detached' })
  await search.fill('别的一天')
  await hits.filter({ hasText: '2 月 20 日' }).click()
  await frame.locator('#sceneDate').filter({ hasText: '2027 年 2 月 20 日' }).waitFor({ state: 'attached' })
  await frame.locator('#searchCloseBtn').click()

  // D-127 / A-188, A-189. Unsaved reminder/moment drafts survive close & reopen with custom controls,
  // and moving to another date must not apply a conflicting draft to that date or lose it.
  const reopenCalendar = async () => {
    await page.locator('#opened').getByRole('button', { name: '关闭日历的页面' }).click()
    await page.locator('#surface .appPane[aria-label="日历"]').waitFor({ state: 'detached' })
    await calTile.click()
    await frame.locator('#draftConflictBanner:not([hidden])').waitFor()
  }
  await title.fill('下一条还在写')
  await body.fill('二十日的草稿')
  await frame.locator('#saveDayBtn:enabled').waitFor()
  await other('saveDay', { date: '2027-02-20', body: '二十日的新版', commit: true })
  await reopenCalendar()
  const conflict = frame.locator('#draftConflictBanner')
  assert.equal(await body.inputValue(), '二十日的新版')
  assert.equal(await title.inputValue(), '下一条还在写')
  assert.equal(await frame.locator('#quickRemTime').inputValue(), '18:45')
  assert.equal(await frame.locator('#quickRemRecur').evaluate(b => b.value), 'weekly')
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
  await frame.locator('#momentInput').fill('')
  await title.fill('')
  await frame.locator('#quickRemTime').fill('')
  await frame.locator('#quickRemRecur').click()
  await frame.getByRole('option', { name: '单次', exact: true }).click()
  await frame.locator('#quickRemRecur').evaluate(b => b.blur())

  // In a smaller window the day's reminders, moments and footprint move below the journal and must still be reachable.
  const size = page.viewportSize()
  // S-2. Arrow keys and week paging must leave exactly one visible tab stop.
  await page.setViewportSize({ width: 960, height: 900 })
  await frame.locator('#monthPlate[data-span="week"]').waitFor()
  await cell('2027-02-20').focus()
  await page.keyboard.press('ArrowDown')
  assert.equal(await cell('2027-02-27').evaluate(b => b === document.activeElement), true)
  await frame.locator('#prevMonthBtn').click()
  assert.equal(await frame.locator('.dayCell:not([inert])[tabindex="0"]').count(), 1)
  await frame.locator('#nextMonthBtn').click()
  assert.equal(await cell('2027-02-27').evaluate(b => b.inert), false)
  await page.setViewportSize({ width: 1280, height: 800 })
  assert.equal(await frame.locator('.rail').evaluate(rail => rail.scrollHeight - rail.clientHeight), 0, 'Part of the day is cut off where no scrolling reaches it')
  await frame.locator('#momentInput').click()
  await page.setViewportSize(size)

  // A tall window writes the week out under the month. Last year's days that show in January carry the marks that list goes by, and the chosen day is in view there.
  await page.setViewportSize({ width: size.width, height: 1100 })
  for (const day of [28, 29, 30, 31]) await other('saveDay', { date: `2026-12-${day}`, title: `十二月 ${day} 日`, body: '去年写的', commit: true })
  await navigateToMonth(2027, 1)
  await cell('2027-01-01').click()
  await cell('2026-12-28').locator('.bead.log').waitFor()
  const week = frame.locator('#weekList')
  await week.getByText('十二月 28 日').waitFor()
  assert.equal(await week.locator('.weekDay').count(), 5)
  const below = await week.evaluate(list => list.querySelector('[aria-current]').getBoundingClientRect().bottom - list.getBoundingClientRect().bottom)
  assert.ok(below <= -25, `The chosen day ends ${below}px past the clear part of the week list`)
  await page.setViewportSize(size)

  // Switch to 岁时足迹 (Year Heatmap + 24 Solar Terms) and verify 24 term cards
  await frame.locator('#tabYear').click()
  assert.equal(await frame.locator('#yearDays').textContent(), '写了 3 天')
  assert.equal(await frame.locator('#statDays').textContent(), '7')
  assert.equal(await frame.locator('#termsGallery .termCard').count(), 24)
  await frame.locator('#termsGallery .termCard').filter({ hasText: '春分' }).click()
  await frame.locator('#sceneSeal').filter({ hasText: '春分' }).waitFor()

  // A-8. Confirm the actual lunar recurrence and start on the reminders page. The 30th
  // of the third lunar month falls on the 29th in a short month, in the grid and on the day.
  await other('saveReminder', { date: '2026-05-16', title: '农历生日', recurrence: 'lunar_yearly',
    lunarMonth: 3, lunarDay: 30, lunarLeap: false, status: 'active', time: '09:30' })
  await navigateToMonth(2027, 5)
  await cell('2027-05-05').locator('.bead.rem').waitFor()
  await cell('2027-05-05').click()
  await frame.locator('#dayRemList .remRow').filter({ hasText: '农历生日' }).waitFor()
  await frame.locator('#tabReminders').click()
  const birthday = frame.locator('#activeRemList .remRow').filter({ hasText: '农历生日' })
  // 起始日靠近本机今天时，会写成「昨天」「今天」等相对日期。
  assert.match(await birthday.locator('.remMeta').textContent(), /^(?:.*5 月 16 日.*|昨天|今天|明天|后天)起$/)
  assert.equal(await birthday.locator('.at').textContent(), '农历每年三月三十 09:30')
  await frame.locator('#fullRemTitle').fill('非法时刻不应写入')
  await frame.locator('#fullRemTime').fill('六十')
  await frame.locator('#fullRemAddBtn').click()
  await status.filter({ hasText: '没看懂这个时刻' }).waitFor()
  assert.equal(await frame.locator('#fullRemTime').inputValue(), '六十')
  assert.equal(await frame.locator('#activeRemList').getByText('非法时刻不应写入').count(), 0)

  // Zero external requests & zero runtime errors!
  assert.deepEqual(outside, [], 'Calendar app must make zero external network requests')
  assert.deepEqual(errors, [], 'Calendar app must have zero uncaught page errors')
})
