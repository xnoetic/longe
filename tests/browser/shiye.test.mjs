import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

// M6 #136, D-64 third point, D-68, D-69, D-71 §7, D-99, D-105.
// Real browser E2E over the real Host, shell, sandboxed iframes, trusted authority modal and ./lg data seed shiye.
const report = join(root, 'artifacts', 'verification')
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

test('M6 #136 / Shiye Notes single-book grant, same-name isolation, cross-window revoke and lifecycle', { timeout: 180000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-shiye-e2e-'))
  const env = {
    ...process.env,
    LONGE_DEV_HOME: join(dir, 'profile'),
    LONGE_TEST_FILE: join(dir, 'entry'),
    LONGE_DEV_PREBUILT: '1',
    PATH: dir + ':' + process.env.PATH
  }
  writeFileSync(join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n', { mode: 0o700 })
  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result
  let browser, up = false, seeded
  const outside = [], errors = []

  t.after(async () => {
    try { await browser?.close() }
    finally {
      if (up) run('bash', 'build/local.sh', 'down')
      if (seeded?.folder) rmSync(seeded.folder, { recursive: true, force: true })
      rmSync(dir, { recursive: true, force: true })
    }
  })

  const origin = run('./desktop/应用管理.command').origin
  up = true
  seeded = run('./lg', 'data', 'seed', 'shiye', '--write')
  assert.equal(seeded.workerProcess, false)
  assert.equal(seeded.interface, 'longe.resource.read@1')
  const shiyePkg = JSON.parse(readFileSync(seeded.package, 'utf8'))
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
  await page.locator('#developerBadge').waitFor()

  // Install Shiye package via real preview/trial/apply and verify bundled workbench is already installed.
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

  let state1 = await trusted(page, '/api/state')
  let wbApp = state1.applications.find(a => a.id === 'ai.longe.workbench')
  if (!wbApp) {
    const cat = await trusted(page, '/api/catalogue')
    await installBundle(cat[0].bundle)
    state1 = await trusted(page, '/api/state')
    wbApp = state1.applications.find(a => a.id === 'ai.longe.workbench')
  }
  const wbKey = wbApp.key
  const shiyeKey = await installBundle(shiyePkg)

  // Confirm wiring longe.resource.read@1 (workbench consumes, shiye provides).
  state1 = await trusted(page, '/api/state')
  const wbRev = state1.applications.find(a => a.key === wbKey).installation.revision
  const shRev = state1.applications.find(a => a.key === shiyeKey).installation.revision
  await trusted(page, '/api/wiring/confirm', {
    user: wbKey, provider: shiyeKey, interface: 'longe.resource.read@1', userRevision: wbRev, providerRevision: shRev
  })

  // Seed multi-book data through Shiye's real data.write path.
  const shiyeOpen = await trusted(page, `/api/open/${shiyeKey}`)
  await trusted(page, '/api/call', {
    key: shiyeKey, generation: shiyeOpen.generation, token: shiyeOpen.token,
    operation: 'data.write',
    edit: { text: JSON.stringify(seedData), revision: 0, generation: shiyeOpen.generation }
  })

  // Open Shiye in the real Host UI and capture light screenshot.
  await page.reload()
  await page.locator('#list').waitFor()
  const rowShiye = page.locator('#list article').filter({ has: page.getByRole('heading', { name: '拾页笔记', exact: true }) })
  await rowShiye.getByRole('button', { name: '打开', exact: true }).click()
  const shFrame = appFrame(page)
  await shFrame.getByText('冬季书单').waitFor()
  // Same-name notebooks must be distinguishable at a glance by opaque suffix (#pha001 vs #ta0002).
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

  // Open a second authenticated owner window with Shiye kept open so live wiring calls succeed.
  const openWindow = async () => {
    run('./desktop/应用管理.command')
    const p = await ctx.newPage()
    await p.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
    await p.locator('#list').waitFor()
    return p
  }
  const shiyeTab = await openWindow()
  await shiyeTab.locator('#list article').filter({ has: shiyeTab.getByRole('heading', { name: '拾页笔记', exact: true }) })
    .getByRole('button', { name: '打开', exact: true }).click()
  await appFrame(shiyeTab).getByText('冬季书单').waitFor()

  // Switch page to Workbench and start a real offline practice session (PracticeModel).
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
  await sheet.locator('input[value="bk_valley_alpha001"]').waitFor()
  const modalText = await sheet.innerText()
  assert.ok(modalText.includes('已交给外部模型的内容无法追回。'))
  assert.ok(modalText.includes('bk_valley_alpha001'))
  assert.ok(modalText.includes('bk_valley_beta0002'))
  assert.ok(modalText.includes('同名区分'))
  assert.ok(!modalText.includes('「」'))
  await page.screenshot({ path: join(report, 'shiye-grant-light.png') })

  // Authorize alpha explicitly (one-time receipt).
  await sheet.locator('input[value="bk_valley_alpha001"]').check()
  await sheet.getByRole('button', { name: '授权只读一次' }).click()
  await sheet.waitFor({ state: 'hidden' })
  await wbFrame.locator('#resourceChip').waitFor({ state: 'visible' })
  assert.ok((await wbFrame.locator('#resourceChip').innerText()).includes('只读一次'))

  // Cross-window revoke from a second authenticated owner window on the same session!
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

  // Verify original window reflects revocation (not usable) after poll/refresh.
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

  // Capture dark mode resourceGrant dialog screenshot too, then re-grant alpha and summarize.
  await setTheme(page, true)
  await press(page, wbAfter.locator('#add'))
  await press(page, wbAfter.getByText('授权外部资料…'))
  await sheet.locator('input[value="bk_valley_alpha001"]').waitFor()
  await page.screenshot({ path: join(report, 'shiye-grant-dark.png') })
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
  await shiyeTab.close()

  // Disable -> Enable Shiye keeps saved notes intact!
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
  const exportedAfterToggle = await trusted(page, `/api/export/${shiyeKey}`)
  assert.ok(exportedAfterToggle.text.includes('bk_valley_alpha001'))
  assert.ok(exportedAfterToggle.text.includes('冬季书单'))
  assert.ok(exportedAfterToggle.text.includes('SHIYEX-UNAUTH-BETA-99142'))

  // Uninstall -> Reinstall keeps content intact and voids wiring consent (WIRING_MISSING)!
  st = await trusted(page, '/api/state')
  shInst = st.applications.find(a => a.key === shiyeKey).installation
  await trusted(page, '/api/actions', {
    key: shiyeKey,
    change: { action: 'uninstall', requestId: crypto.randomUUID().replaceAll('-', ''), digest: null, revision: shInst.revision, generation: shInst.generation }
  })
  const exportedAfterUninstall = await trusted(page, `/api/export/${shiyeKey}`)
  assert.ok(exportedAfterUninstall.text.includes('冬季书单'))
  assert.ok(exportedAfterUninstall.text.includes('SHIYEX-UNAUTH-BETA-99142'))

  const rePreview = await trusted(page, '/api/preview', shiyePkg)
  const reChange = { action: 'reinstall', requestId: crypto.randomUUID().replaceAll('-', ''), digest: rePreview.digest, revision: rePreview.revision, generation: rePreview.generation }
  const reTrial = await trusted(page, '/api/trial', { key: rePreview.key, change: reChange, package: shiyePkg, seal: rePreview.seal })
  await trusted(page, '/api/actions', { key: rePreview.key, change: reChange, package: shiyePkg, seal: rePreview.seal, trial: { stamp: reTrial.stamp, ready: true } })
  const wiringAfter = await trusted(page, '/api/wiring')
  const shiyeRow = wiringAfter.rows.find(r => r.interface === 'longe.resource.read@1' && r.provider?.packageId === 'ai.longe.shiye')
  assert.equal(shiyeRow?.code, 'WIRING_MISSING')

  assert.deepEqual(outside, [])
  assert.deepEqual(errors, [])
})
