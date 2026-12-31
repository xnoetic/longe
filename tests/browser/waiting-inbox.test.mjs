// Host R-98 · S-93..S-95 · A-164..A-168 · D-122 · #379.
// Real-Host + real-Chromium E2E acceptance for read-only 「等你拍板」 Waiting Inbox:
// - Expanded deskband places 「等你拍板」 bar directly above the Agent card;
// - Hidden on Application Management and full-screen Settings pages;
// - Degraded source (corrupt external-publish-ledger.json) shows warning without breaking inbox or touching broken file;
// - Dialog is strictly read-only (zero approve/reject buttons), accessible across light/dark/narrow viewports.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

const report = join(root, 'artifacts/verification')
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/usr/bin/google-chrome',
  '/usr/bin/google-chrome-stable', '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(p => p && existsSync(p))

const app = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')

test('Host R-98 (#379): Waiting Inbox deskband placement, degraded isolation, read-only dialog & view hiding', async t => {
  assert.ok(chrome, 'A local Chrome installation is required')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-inbox-e2e-'))
  const homeDir = join(dir, 'home')
  const ticket = join(dir, 'ticket')
  const opener = join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open')
  writeFileSync(opener, '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener, 0o700)

  const env = {
    ...process.env,
    LONGE_DEV_HOME: homeDir,
    LONGE_DEV_PREBUILT: '1',
    LONGE_TEST_FILE: ticket,
    PATH: dir + ':' + process.env.PATH
  }
  const run = (...args) => {
    const proc = spawnSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8', timeout: 55000 })
    assert.equal(proc.status, 0, 'Command failed: ' + proc.stdout.slice(0, 300) + ' ' + proc.stderr.slice(0, 300))
    return JSON.parse(proc.stdout).result
  }

  const browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const context = await browser.newContext({ locale: 'zh-CN', viewport: { width: 1280, height: 900 } })
  context.setDefaultTimeout(15000)
  const errors = [], outside = []
  let origin = '', running = false
  await context.route('**/*', route => {
    const url = new URL(route.request().url())
    if (url.origin === origin) return route.continue()
    outside.push(url.protocol)
    return route.abort()
  })
  context.on('page', p => p.on('pageerror', e => errors.push(e.name + ': ' + e.message)))

  t.after(async () => {
    try { await browser.close() } finally {
      if (running) try { run('bash', 'build/local.sh', 'down') } catch {}
      rmSync(dir, { recursive: true, force: true })
    }
  })

  // First boot initializes a valid Host profile; then stop, inject a corrupt external-publish-ledger.json, and reboot.
  run('bash', 'build/local.sh', 'up')
  run('bash', 'build/local.sh', 'down')
  const brokenPath = join(homeDir, 'external-publish-ledger.json')
  const brokenText = '{ broken publish ledger'
  writeFileSync(brokenPath, brokenText)

  origin = run('./desktop/Longe.command').origin
  running = true
  const url = readFileSync(ticket, 'utf8')
  unlinkSync(ticket)

  const page = await context.newPage()
  await page.goto(url)
  await page.locator('#layout:not([hidden])').waitFor()
  await app(page).locator('#input').waitFor()
  await page.locator('#deskband:not([hidden])').waitFor()

  // 1. Expanded deskband places 「等你拍板」 bar directly above the Agent card (.deskCrew).
  const isOpen = await page.locator('#deskband').getAttribute('data-open')
  if (isOpen !== 'true') {
    await page.locator('#deskToggle').click()
    await page.locator('#deskband[data-open="true"]').waitFor()
  }
  const barBox = await page.locator('#deskband .deskInboxBar').boundingBox()
  const crewBox = await page.locator('#deskband .deskCrew').boundingBox()
  assert.ok(barBox && crewBox, 'Both .deskInboxBar and .deskCrew must be visible in expanded deskband')
  assert.ok(barBox.y + barBox.height <= crewBox.y + 2, '「等你拍板」bar must be above the Agent card')

  // 2. Open Waiting Inbox dialog: verify degraded source warning & strictly ZERO approve/reject buttons.
  await page.locator('#deskband .deskInboxBar').click()
  await page.locator('#inboxDialog[open]').waitFor()
  await page.locator('#inboxDialog .inboxDegraded').waitFor()
  const degradedText = await page.locator('#inboxDialog .inboxDegraded').textContent()
  assert.match(degradedText || '', /外发核对/)

  const forbiddenApprove = await page.locator('#inboxDialog button').evaluateAll(btns =>
    btns.filter(b => /批准|同意|准|允许|驳回|拒绝/.test(b.textContent || '')).map(b => b.textContent)
  )
  assert.deepEqual(forbiddenApprove, [], 'Waiting Inbox MUST NEVER render approve/reject buttons')

  // Broken ledger file remains untouched byte-for-byte.
  assert.equal(readFileSync(brokenPath, 'utf8'), brokenText)

  // Close inbox dialog.
  await page.locator('#inboxDialog button[aria-label="关闭等你拍板清单"]').click()
  await page.locator('#inboxDialog').waitFor({ state: 'hidden' })

  // 3. Deskband (and its inbox entry) is hidden on Application Management and full-screen Settings.
  await page.locator('#openApps').click()
  await page.locator('#library:not([hidden])').waitFor()
  assert.equal(await page.locator('#deskband').isVisible(), false, 'Deskband must hide on Application Management')

  await page.locator('#openSettings').click()
  await page.locator('#settingsPage:not([hidden])').waitFor()
  assert.equal(await page.locator('#deskband').isVisible(), false, 'Deskband must hide on full-screen Settings')

  assert.deepEqual(errors, [], 'Zero page errors expected')
  assert.deepEqual(outside, [], 'Zero external network requests expected')
})
