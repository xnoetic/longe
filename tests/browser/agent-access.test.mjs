import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

// D-130 / Host R-98 / Workbench R-67 / Whiteboard R-10.
// End-to-end Chromium verification of:
// 1. Bundled 思维白板 defaults to 云端可读 (public) and toggles immediately to 仅本机 (secret) with persistence across reload.
// 2. Settings → 「Agent 权限」 interactive 3-column flow-ribbon control surface:
//    - displays real bundled apps, unused pill, 7/30/90-day segmented window, 4-column SVG flow-ribbon diagram
//    - reflects live whiteboard container sensitivity synced from the worker
//    - toggles per-container (云端 / 本机 / 关) and per-app mode (默认开放 / 仅单次 / 关闭) live against Host
//    - shows isolated 六辔 Agent inspector when clicking its node
//    - renders cleanly with zero console/page errors or outside requests in BOTH light (宣纸清琉) & dark (月夜青墨) themes.
const report = join(root, 'artifacts/verification')
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const ticketScript = '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n'

test('D-130 / Agent 权限 flow-ribbon panel and Whiteboard local-only lock in real Chromium (light & dark)', { timeout: 180000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-agent-access-e2e-'))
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

  t.after(async () => {
    try {
      if (!t.passed && page) {
        console.error('DIAG:', { pageErrors, consoleErrors, outside: outside.slice(0, 5) })
        await page.screenshot({ path: join(report, 'agent-access-failure.png') }).catch(() => {})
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
  const context = await browser.newContext({ locale: 'zh-CN', viewport: { width: 1440, height: 900 } })
  context.setDefaultTimeout(20000)
  await context.route('**/*', route => {
    const u = route.request().url()
    if (u.startsWith(origin) || u.startsWith('data:') || u.startsWith('blob:') || u === 'about:blank' || u === 'about:srcdoc')
      return route.continue()
    outside.push(u)
    return route.abort()
  })

  page = await context.newPage()
  page.on('pageerror', e => pageErrors.push(e.message))
  page.on('console', m => { if (m.type() === 'error') consoleErrors.push(m.text()) })

  await page.goto(entryUrl)
  await page.locator('#layout:not([hidden])').waitFor({ timeout: 30000 })
  await page.locator('#deskband').waitFor({ timeout: 30000 })

  // 1. Open bundled 思维白板, verify default 云端可读 (public), toggle to 仅本机 (secret), and confirm persistence.
  const wbTile = page.locator('#deskband .deskTiles .deskOpen').filter({ hasText: '思维白板' })
  await wbTile.waitFor({ timeout: 60000 })
  await wbTile.click()
  const frame = appFrame(page)
  await frame.locator('#saved[data-state="saved"]').waitFor({ timeout: 30000 })

  const sensBtn = frame.locator('#boardSensitivity')
  await sensBtn.waitFor({ state: 'visible' })
  assert.equal(await sensBtn.getAttribute('aria-pressed'), 'false', 'New board must default to public (云端可读)')
  assert.match((await sensBtn.innerText()).trim(), /云端可读/)

  await sensBtn.click()
  await frame.locator('#boardSensitivity[aria-pressed="true"]').waitFor({ timeout: 10000 })
  assert.match((await sensBtn.innerText()).trim(), /仅本机/)

  // Board switcher shows 仅本机 badge.
  await frame.locator('#boardName').click()
  await frame.locator('.boardList .localTag').filter({ hasText: '仅本机' }).first().waitFor({ timeout: 5000 })
  await page.keyboard.press('Escape')

  // 2. Open Settings -> 「Agent 权限」 and verify flow-ribbon UI + live sync with Whiteboard.
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage:not([hidden])').waitFor()
  await page.locator('#settingsTab-agent-access').click()

  const panel = page.locator('#agentAccessPanel')
  await panel.waitFor({ state: 'visible' })
  await panel.locator('svg.aaSvg').waitFor({ state: 'visible', timeout: 15000 })
  await panel.getByText('Agent 权限').waitFor()

  // Select 思维白板 read entry and verify 白板 1 is listed as 本机 (secret) synced from Whiteboard!
  const wbRow = panel.locator('.aaRow[data-entry-id="ai.longe.whiteboard:longe.resource.read@1"]')
  await wbRow.waitFor({ state: 'visible' })
  await wbRow.click()
  await panel.locator('.aaDetailCol h3').filter({ hasText: 'Longe Agent 可读取 思维白板' }).waitFor()

  const boardContainer = panel.locator('.aaContainerRow').first()
  await boardContainer.waitFor({ state: 'visible' })
  assert.equal(await boardContainer.locator('button[data-aa-access="secret"]').getAttribute('aria-pressed'), 'true',
    'Agent 权限 panel must reflect 仅本机 state set in Whiteboard')

  // Capture Light theme (宣纸清琉) screenshot for visual verification.
  await page.screenshot({ path: join(report, 'agent-access-light.png') })

  // Toggle container to 云端 (public), then 关 (off), then back to 云端 (public).
  await boardContainer.locator('button[data-aa-access="public"]').click()
  await boardContainer.locator('button[data-aa-access="public"][aria-pressed="true"]').waitFor()

  await boardContainer.locator('button[data-aa-access="off"]').click()
  await panel.locator('.aaContainerRow.is-off').first().waitFor()

  await boardContainer.locator('button[data-aa-access="public"]').click()
  await boardContainer.locator('button[data-aa-access="public"][aria-pressed="true"]').waitFor()

  // Toggle app mode: 仅单次 (manual) -> 默认开放 (default).
  await panel.locator('button[data-aa-mode="manual"]').click()
  await panel.locator('button[data-aa-mode="manual"][aria-pressed="true"]').waitFor()
  await panel.locator('button[data-aa-mode="default"]').click()
  await panel.locator('button[data-aa-mode="default"][aria-pressed="true"]').waitFor()

  // Switch time window 7 天 -> 30 天.
  await panel.locator('button[data-aa-days="7"]').click()
  await panel.locator('button[data-aa-days="7"][aria-pressed="true"]').waitFor()
  await panel.locator('button[data-aa-days="30"]').click()
  await panel.locator('button[data-aa-days="30"][aria-pressed="true"]:enabled').waitFor()

  // R-98. Updating a control must not send keyboard focus back to the start of Settings.
  const ninety = panel.locator('button[data-aa-days="90"]')
  await ninety.focus()
  await page.keyboard.press('Enter')
  await panel.locator('button[data-aa-days="90"][aria-pressed="true"]:enabled').waitFor()
  assert.ok(await ninety.evaluate(el => el === document.activeElement))
  await panel.locator('button[data-aa-days="30"]').click()
  await panel.locator('button[data-aa-days="30"][aria-pressed="true"]:enabled').waitFor()

  // R-98. Compact and standard desktop settings must keep the list and controls reachable.
  for (const [width, height] of [[1024, 768], [702, 587]]) {
    await page.setViewportSize({ width, height })
    await panel.locator('button[data-aa-mode="manual"]').scrollIntoViewIfNeeded()
    assert.deepEqual(await panel.evaluate(root => [...root.querySelectorAll('.aaCard,.aaBody,.aaModeSeg,.aaContainerRow')]
      .filter(el => el.scrollWidth > el.clientWidth + 1).map(el => el.className)), [])
    await page.screenshot({ path: join(report, 'agent-access-' + width + '.png') })
  }
  await page.setViewportSize({ width: 1440, height: 900 })

  // Click 六辔 Agent node in SVG diagram -> isolated inspector renders.
  await panel.locator('.aaNodeChip[aria-label="Agent：六辔 Agent"]').click()
  await panel.locator('.aaDetailCol h3').filter({ hasText: '六辔 Agent' }).waitFor()
  await panel.locator('.aaDetailCol button').filter({ hasText: '查看 Longe Agent 权限' }).click()
  await panel.locator('.aaDetailCol h3').filter({ hasText: 'Longe Agent 可读取 思维白板' }).waitFor()

  // Switch to Dark theme (月夜青墨) and verify rendering + capture screenshot.
  await page.locator('#settingsTab-appearance').click()
  await page.locator('[data-setting-id="theme-mode"] button').filter({ hasText: '深色' }).click()
  await page.locator('#layout.dark').waitFor()
  await page.locator('#settingsTab-agent-access').click()
  await panel.locator('svg.aaSvg').waitFor({ state: 'visible' })
  await page.screenshot({ path: join(report, 'agent-access-dark.png') })

  // Close settings and verify Whiteboard top-bar button synced back to 云端可读!
  await page.locator('#settingsBack').click()
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  // A-7. An open board reflects the new policy without losing the editor by reloading it.
  await frame.locator('#boardSensitivity[aria-pressed="false"]').waitFor({ timeout: 10000 })
  await page.reload()
  await page.locator('#layout:not([hidden])').waitFor({ timeout: 30000 })
  await wbTile.click()
  const frame2 = appFrame(page)
  await frame2.locator('#boardSensitivity[aria-pressed="false"]').waitFor({ timeout: 20000 })

  assert.deepEqual(outside, [], 'Zero external network requests allowed')
  assert.deepEqual(pageErrors, [], 'Zero page errors allowed')
  assert.deepEqual(consoleErrors, [], 'Zero console errors allowed')
})
