// R-51..R-54 / S-54..S-56 (D-104, #247). Verify Personal Remote Access settings UI on the real
// prebuilt Host in both Light and Dark themes at desktop (1120px) and narrow (390px) viewports.
import assert from 'node:assert/strict'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

const report = join(root, 'artifacts/verification')
const chrome = [
  process.env.CHROME_BIN,
  process.env.CHROME_PATH,
  process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome',
  '/usr/bin/google-chrome-stable',
  '/usr/bin/chromium',
  '/usr/bin/chromium-browser'
].find(p => p && existsSync(p))

test('S-54..S-56 / A-102 A-104: personal remote access UI defaults OFF, shows restricted banner, light/dark clean', async t => {
  assert.ok(chrome, 'A local Chrome installation is required')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-remote-ui-'))
  const ticket = join(dir, 'ticket')
  const opener = join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open')
  writeFileSync(opener, '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener, 0o700)
  const env = {
    ...process.env,
    LONGE_DEV_HOME: join(dir, 'home'),
    LONGE_DEV_PREBUILT: '1',
    LONGE_TEST_FILE: ticket,
    PATH: dir + ':' + process.env.PATH
  }
  const run = (...args) => {
    const proc = spawnSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8', timeout: 55000 })
    assert.equal(proc.status, 0, 'Local launcher failed: ' + proc.stdout.slice(0, 300) + proc.stderr.slice(0, 300))
    return JSON.parse(proc.stdout).result
  }

  const browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const context = await browser.newContext({ locale: 'zh-CN', viewport: { width: 1120, height: 860 } })
  context.setDefaultTimeout(15000)
  const errors = []
  const outside = []
  let origin = null
  let running = false

  await context.route('**/*', route => {
    const url = new URL(route.request().url())
    if (url.origin === origin) return route.continue()
    outside.push(url.protocol)
    return route.abort()
  })
  context.on('page', p => p.on('pageerror', e => errors.push(`${e.name}: ${e.message}`)))

  t.after(async () => {
    try { await browser.close() }
    finally {
      if (running) run('bash', 'build/local.sh', 'down')
      rmSync(dir, { recursive: true, force: true })
    }
  })

  origin = run('./desktop/Longe.command').origin
  running = true
  const url = readFileSync(ticket, 'utf8')
  unlinkSync(ticket)

  const page = await context.newPage()
  await page.goto(url)
  await page.locator('#layout:not([hidden])').waitFor()

  // Default OFF: remote badge hidden
  assert.equal(await page.locator('#remoteBadge').isHidden(), true)

  // Open Settings -> 应用管理
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage').waitFor({ state: 'visible' })
  if (await page.locator('#settingsPage .spMobileNavBtn').isVisible()) {
    await page.locator('#settingsPage .spMobileNavBtn').click()
  }
  await page.locator('#settingsTab-apps').click()
  await page.locator('[data-setting-id="remote-access"]').waitFor({ state: 'visible' })

  const sw = page.locator('#remoteAccessSwitch')
  assert.equal(await sw.getAttribute('aria-checked'), 'false')

  // Opening switch pops confirmation dialog with capability ceiling
  await sw.click()
  await page.locator('#modal').waitFor({ state: 'visible' })
  const modalText = await page.locator('#modal').textContent()
  assert.match(modalText, /远端连接 · 受限能力/)
  assert.match(modalText, /TerminalHub/)
  assert.match(modalText, /127\.0\.0\.1/)

  // Confirm enable
  await page.locator('#modal button.primary').click()
  await page.locator('#settingsRemoteBadge').waitFor({ state: 'visible' })
  assert.equal(await page.locator('#settingsRemoteBadge').textContent(), '远端连接 · 受限能力')
  assert.equal(await sw.getAttribute('aria-checked'), 'true')

  // Generate high-entropy #pair= fragment
  await page.locator('[data-setting-id="remote-pairing"] button', { hasText: '生成配对码' }).click()
  await page.locator('#remotePairingFragment').waitFor({ state: 'visible' })
  const frag = await page.locator('#remotePairingFragment').textContent()
  assert.match(frag, /^#pair=[A-Za-z0-9\-_]{43,}$/)

  // Verify Light & Dark themes at 1120px and 390px without horizontal overflow or wrapped sidebar heading
  for (const theme of ['light', 'dark']) {
    await page.locator('#settingsTab-appearance').click()
    await page.locator(theme === 'dark' ? '#themeDark' : '#themeLight').click()
    await page.locator('#settingsTab-apps').click()
    await page.locator('[data-setting-id="remote-access"]').waitFor({ state: 'visible' })
    await page.mouse.move(0, 0)
    await page.waitForTimeout(300)
    const headingHeight = await page.locator('.spSidebarHead h1').evaluate(el => el.getBoundingClientRect().height)
    assert.ok(headingHeight < 40, `Settings sidebar heading wrapped (${headingHeight}px)`)
    for (const width of [1120, 390]) {
      await page.setViewportSize({ width, height: 860 })
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth)
      assert.ok(overflow <= 1, `Horizontal overflow in ${theme} at ${width}px: ${overflow}`)
      if (width === 1120) {
        await page.screenshot({ path: join(report, `remote-access-${theme}-1120.png`) })
      }
    }
    await page.setViewportSize({ width: 1120, height: 860 })
  }

  // Emergency disconnect disables remote access and hides banner
  await page.locator('[data-setting-id="remote-pairing"] button', { hasText: '全局紧急断开' }).click()
  await page.locator('#settingsRemoteBadge').waitFor({ state: 'hidden' })
  assert.equal(await page.locator('#remoteBadge').isHidden(), true)
  assert.equal(await sw.getAttribute('aria-checked'), 'false')
  assert.deepEqual(outside, [])
  assert.deepEqual(errors, [])
})
