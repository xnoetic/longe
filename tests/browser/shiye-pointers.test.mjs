import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { launchShiyeHost, report, variant } from './shiye-host.mjs'

// M6 #229 + M15 #332, D-92 §4, D-105, D-116. Real-browser E2E for longe://note/<bookId>/<noteId>:
// 1) Legacy pure-page Shiye: PROVIDER_STOPPED -> one-click 打开, @note: isolation, <=600-char card, live collapse.
// 2) Bundled worker-backed Shiye (after cross-identity migration): window CLOSED still resolves migrated pointer
//    directly without opening Shiye, unauthorized book B stays indistinguishable (MISSING).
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

async function press(page, target) {
  for (let i = 0; i < 100; i++) {
    await target.hover({ position: { x: 4 + i % 2, y: 4 } })
    if (await target.evaluate(el => el.matches(':hover'))) return target.click()
    await page.waitForTimeout(50)
  }
  assert.fail('The application frame never received the pointer')
}

test('M6 #229 + M15 #332 / Shiye longe://note pointers: legacy PROVIDER_STOPPED + worker closed-window & live collapse' + variant, { timeout: 240000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-shiye-ptr-e2e-'))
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
  const legacyShiyePkg = JSON.parse(readFileSync(seeded.legacyPackage, 'utf8'))
  const seedData = JSON.parse(readFileSync(seeded.seedFile, 'utf8'))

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
  await page.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await page.locator('#pack:not([hidden])').waitFor({state:'attached'})

  async function installBundle(bundle) {
    const preview = await trusted(page, '/api/preview', bundle)
    const change = { action: 'install', requestId: crypto.randomUUID().replaceAll('-', ''), digest: preview.digest, revision: preview.revision, generation: preview.generation }
    const trial = await trusted(page, '/api/trial', { key: preview.key, change, package: bundle, seal: preview.seal })
    const applied = await trusted(page, '/api/actions', { key: preview.key, change, package: bundle, seal: preview.seal, trial: { stamp: trial.stamp, ready: true } })
    assert.equal(applied.phase, 'applied')
    return preview.key
  }

  let st = await trusted(page, '/api/state')
  const cat = await trusted(page, '/api/catalogue')
  const wbEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.workbench')
  const bundledShiyeEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.shiye')
  if (!st.applications.some(a => a.key === wbEntry.key)) await installBundle(wbEntry.bundle)
  const wbKey = wbEntry.key
  const legacyKey = await installBundle(legacyShiyePkg)
  st = await trusted(page, '/api/state')
  await trusted(page, '/api/wiring/confirm', {
    user: wbKey, provider: legacyKey, interface: 'longe.resource.read@1',
    userRevision: st.applications.find(a => a.key === wbKey).installation.revision,
    providerRevision: st.applications.find(a => a.key === legacyKey).installation.revision
  })

  const shOpen = await trusted(page, `/api/open/${legacyKey}`)
  await trusted(page, '/api/call', {
    key: legacyKey, generation: shOpen.generation, token: shOpen.token,
    operation: 'data.write',
    edit: { text: JSON.stringify(seedData), revision: 0, generation: shOpen.generation }
  })

  async function startPractice(target) {
    await target.locator('#openSettings').click()
    await target.locator('#settingsPage').waitFor()
    await target.locator('#settingsTab-help').click()
    await target.locator('#helpReader.embeddedHelp').waitFor()
    if (await target.locator('#coverDetails').isVisible().catch(() => false))
      await target.locator('#coverDetails').click()
    await target.locator('#helpChapters').getByRole('button', { name: '会议室练习' }).click()
    await target.locator('#guideLesson').waitFor()
    await target.locator('#startWorkbenchPractice').click()
    await target.locator('#settingsPage').waitFor({ state: 'hidden' })
  }
  async function setTheme(target, toDark) {
    await target.locator('#arrange').click()
    await target.locator('#settingsPage').waitFor()
    await target.locator(toDark ? '#themeDark' : '#themeLight').click()
    await target.keyboard.press('Escape')
    await target.locator('#settingsPage').waitFor({ state: 'hidden' })
  }

  // Part 1: Legacy pure-page Shiye -> PROVIDER_STOPPED when page is closed, one-click 打开, and live collapse.
  run('./desktop/应用管理.command')
  const shTab = await ctx.newPage()
  await shTab.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await shTab.locator('#list').waitFor()
  await shTab.locator('#list article').filter({ has: shTab.getByRole('heading', { name: '拾页笔记', exact: true }) })
    .getByRole('button', { name: '打开', exact: true }).click()
  await appFrame(shTab).getByText('冬季书单').waitFor()

  await startPractice(page)
  const wb = appFrame(page)
  await wb.locator('#add').waitFor()
  await press(page, wb.locator('#add'))
  await press(page, wb.getByText('授权外部资料…'))
  const sheet = page.locator('dialog.ownerSheet')
  await sheet.locator(`input[name="resourceProvider"][value="${legacyKey}"]`).waitFor()
  await sheet.locator(`input[name="resourceProvider"][value="${legacyKey}"]`).check()
  await sheet.locator('input[value="bk_valley_alpha001"]').waitFor()
  await sheet.locator('input[value="bk_valley_alpha001"]').check()
  await sheet.getByRole('button', { name: '授权只读一次' }).click()
  await sheet.waitFor({ state: 'hidden' })
  await wb.locator('#resourceChip').waitFor({ state: 'visible' })

  // Close legacy pure-page Shiye -> @note: must show 「拾页未打开」 and NEVER silently launch it!
  await shTab.close()
  await page.waitForTimeout(300)
  await wb.locator('#input').fill('@note:')
  await wb.locator('#suggestions').getByText('拾页未打开').waitFor()
  assert.equal(await page.locator('iframe[title*="拾页笔记"]').count(), 0)
  await page.screenshot({ path: join(report, 'shiye-pointers-light.png') })

  // Click the one-click 「打开」 option -> opens Shiye side pane explicitly!
  await press(page, wb.locator('#suggestions').getByText('拾页未打开'))
  await page.locator('#surface .appPane iframe[title*="拾页笔记"]').waitFor({ timeout: 15000 })
  const sideSh = page.frameLocator('#surface .appPane iframe[title*="拾页笔记"]')
  await sideSh.getByText('冬季书单').waitFor()

  // Switch theme to dark and check @note: lists ONLY book A notes (same-name book B completely invisible).
  await setTheme(page, true)
  await wb.locator('#input').fill('@note:')
  await wb.locator('#suggestions').getByText('冬季书单').waitFor()
  const suggestText = await wb.locator('#suggestions').innerText()
  assert.ok(suggestText.includes('冬季书单'))
  assert.ok(suggestText.includes('展架备注'))
  assert.ok(!suggestText.includes('未授权乙本密记'))
  assert.ok(!suggestText.includes('SHIYEX-UNAUTH-BETA-99142'))
  assert.ok(!suggestText.includes('桂花观察'))
  await page.screenshot({ path: join(report, 'shiye-pointers-dark.png') })

  // Select 冬季书单 -> inserts @[冬季书单](longe://note/bk_valley_alpha001/nt_valley_a_0001)
  await press(page, wb.locator('#suggestions').getByText('冬季书单'))
  const drafted = await wb.locator('#input').inputValue()
  assert.ok(drafted.includes('longe://note/bk_valley_alpha001/nt_valley_a_0001'))

  // Send turn 1 -> PracticeModel replies grounded on <=600-char <referenced_objects> card!
  await wb.locator('#input').fill('请总结 ' + drafted.trim())
  await press(page, wb.locator('#send'))
  await wb.getByText('山中来信').waitFor({ timeout: 20000 })
  const turn1Text = await wb.locator('body').innerText()
  assert.ok(turn1Text.includes('longe://note/bk_valley_alpha001/nt_valley_a_0001'))
  assert.ok(!turn1Text.includes('SHIYEX-UNAUTH-BETA-99142'))

  // Revoke grant -> turn 2 replay collapses historic <=600-char summary to (MISSING)!
  await press(page, wb.locator('#clearResource'))
  await sheet.getByRole('button', { name: '撤回授权' }).waitFor()
  await sheet.getByRole('button', { name: '撤回授权' }).click()
  await sheet.waitFor({ state: 'hidden' })
  await wb.locator('#input').fill('请再复述刚才引用的笔记')
  await press(page, wb.locator('#send'))
  await wb.getByText('(MISSING)').first().waitFor({ timeout: 20000 })

  // Part 2 (M15 #332): Ensure bundled worker-backed Shiye is active alongside legacy Shiye, migrate legacy notes,
  // verify deterministic bundled-first priority and CLOSED-WINDOW resolution of the exact same legacy URI!
  st = await trusted(page, '/api/state')
  const bundledKey = bundledShiyeEntry.key
  if (!st.applications.some(a => a.key === bundledKey)) await installBundle(bundledShiyeEntry.bundle)
  const migRes = await trusted(page, '/api/shiye/migrate', { sourceKey: legacyKey, targetKey: bundledKey })
  assert.equal(migRes.ok, true)
  assert.equal(migRes.booksImported, 3)

  // Authorize book A on bundled Shiye (which is deterministically listed FIRST ahead of legacy Shiye!).
  await press(page, wb.locator('#add'))
  await press(page, wb.getByText('授权外部资料…'))
  await sheet.locator(`input[name="resourceProvider"][value="${bundledKey}"]:checked`).waitFor()
  await sheet.locator('input[value="bk_valley_alpha001"]').waitFor()
  await sheet.locator('input[value="bk_valley_alpha001"]').check()
  await sheet.getByRole('button', { name: '授权只读一次' }).click()
  await sheet.waitFor({ state: 'hidden' })

  // Even with ZERO bundled Shiye windows opened, @note: lists book A directly via worker!
  await wb.locator('#input').fill('@note:')
  await wb.locator('#suggestions').getByText('冬季书单').waitFor()
  assert.ok(!(await wb.locator('#suggestions').innerText()).includes('SHIYEX-UNAUTH-BETA-99142'))

  // #334, R-87. Clicking the pointer in an answer opens the bundled application, not the legacy one, at that very note.
  await wb.locator('#input').fill('')
  await press(page, wb.locator('button.refLink[data-ref-uri="longe://note/bk_valley_alpha001/nt_valley_a_0001"]').first())
  const notes = page.locator('#surface .appPane[data-slot="side"]:not([hidden])').frameLocator('iframe')
  await notes.locator('#noteTitle').waitFor()
  await assert.doesNotReject(async () => {
    for (let i = 0; i < 100; i++) {
      if ((await notes.locator('#noteTitle').inputValue()).includes('冬季书单')) return
      await page.waitForTimeout(100)
    }
    throw new Error('The note a pointer names was not opened')
  })
  await page.screenshot({ path: join(report, 'shiye-pointer-opened.png') })
  // #336. The same pointer with a range selects just those code points in the note.
  await wb.locator('button.refLink').first().evaluate(btn => {
    const uri = btn.dataset.refUri + ':1-4'
    btn.onclick = () => window.Longe.openReference(uri)
  })
  await press(page, wb.locator('button.refLink').first())
  await assert.doesNotReject(async () => {
    for (let i = 0; i < 100; i++) {
      const got = await notes.locator('#noteBody').evaluate(el => ({
        picked: el.value.slice(el.selectionStart, el.selectionEnd), want: [...el.value].slice(1, 4).join('')
      }))
      if (got.want && got.picked === got.want) return
      await page.waitForTimeout(100)
    }
    throw new Error('The range a pointer names was not selected')
  })

  assert.deepEqual(outside, [])
  assert.deepEqual(errors, [])
})
