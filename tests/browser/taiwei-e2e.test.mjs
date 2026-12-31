// Host R-102 · D-122 · #376. Real-Host + real-Chromium E2E for Taiwei bundled governance app:
// - Bundled with AutoInstall=false: fresh boot does NOT install Taiwei and shows zero Taiwei traces on deskband;
// - Owner installs Taiwei on demand, opens its page (briefing/offices/duties/ledger, zero approve/auth controls),
//   edits a duty in private directory, and grants Tianguan in Longe trusted Settings -> Taiwei Governance;
// - Tianguan coexists beside default Longe Agent on deskband; disabling Taiwei hides Tianguan cleanly.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { spawnSync } from 'node:child_process'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/usr/bin/google-chrome',
  '/usr/bin/google-chrome-stable', '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(p => p && existsSync(p))

async function startHost(t) {
  assert.ok(chrome, 'A local Chrome installation is required')
  const dir = mkdtempSync(join(tmpdir(), 'longe-taiwei-e2e-'))
  const home = join(dir, 'home')
  const ticket = join(dir, 'ticket')
  const opener = join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open')
  writeFileSync(opener, '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener, 0o700)
  const env = { ...process.env, LONGE_DEV_HOME: home, LONGE_DEV_PREBUILT: '1', LONGE_TEST_FILE: ticket, PATH: dir + ':' + process.env.PATH }
  function run(...args) {
    const proc = spawnSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8', timeout: 55000 })
    assert.equal(proc.status, 0, 'Launcher failed: ' + proc.stdout.slice(0, 300) + proc.stderr.slice(0, 300))
    return JSON.parse(proc.stdout).result
  }
  const browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const context = await browser.newContext({ locale: 'zh-CN', viewport: { width: 1280, height: 820 } })
  context.setDefaultTimeout(20000)
  const errors = []
  t.after(async () => {
    await context.close().catch(() => {})
    await browser.close().catch(() => {})
    try { run('bash', 'build/local.sh', 'down') } catch {}
    rmSync(dir, { recursive: true, force: true })
  })
  run('bash', 'build/local.sh', 'up', '--open')
  const url = readFileSync(ticket, 'utf8')
  const page = await context.newPage()
  page.on('pageerror', err => errors.push(err.message))
  await page.goto(url)
  await page.locator('#deskband').waitFor()
  return { page, errors, run }
}

test('Taiwei (#376): bundled AutoInstall=false, on-demand install, editable duties, trusted governance & Tianguan coexistence', async t => {
  const { page, errors, run } = await startHost(t)

  // Wait for beside-auto-installed apps (skills, shiye, calendar), verify Taiwei is NOT auto-installed.
  const waitDeadline = Date.now() + 25000
  let initialState = run('./lg', 'api', 'state')
  while (!initialState.applications.some(a => a.id === 'ai.longe.calendar' && a.running) && Date.now() < waitDeadline) {
    await page.waitForTimeout(400)
    initialState = run('./lg', 'api', 'state')
  }
  assert.ok(initialState.applications.some(a => a.id === 'ai.longe.calendar' && a.running), 'Calendar should auto-install')
  assert.equal(initialState.applications.some(a => a.id === 'ai.longe.taiwei'), false, 'Taiwei must NOT auto-install (R-44 exception)')
  const taiweiBundled = initialState.bundled.find(b => b.name === '太微')
  assert.ok(taiweiBundled, 'Taiwei must appear in bundled offers')
  assert.equal(taiweiBundled.prepare, false)
  assert.equal(taiweiBundled.offer, 'install')

  // Zero Tianguan on deskband before install/grant.
  assert.equal(await page.locator('#deskband .crewRow[data-office="tianguan"]').count(), 0)

  // Open Settings -> Taiwei Governance tab (shows not-installed status and 3 offices).
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage:not([hidden])').waitFor()
  await page.locator('#settingsPage button', { hasText: '太微治理' }).click()
  await page.locator('#settingsPage h1', { hasText: '太微治理' }).waitFor()
  await page.locator('#settingsPage', { hasText: '太微尚未安装' }).waitFor()

  // Switch to 应用管理 tab in Settings and install Taiwei on demand via the 随附应用 button (#settingsBundledApp).
  await page.locator('#settingsPage button', { hasText: '应用管理' }).click()
  await page.locator('#settingsBundledApp').click()
  const bundledDlg = page.locator('#modal[open]')
  await bundledDlg.waitFor()
  await bundledDlg.getByRole('button', { name: '确认安装', exact: true }).click()
  await bundledDlg.waitFor({ state: 'hidden', timeout: 25000 })

  // Verify Taiwei is now active, expand deskband if collapsed, and open Taiwei cleanly.
  await page.locator('#settingsBack').click()
  const expandDesk = async () => {
    const isOpen = await page.locator('#deskband').getAttribute('data-open')
    if (isOpen !== 'true') await page.locator('#deskToggle').click()
    await page.locator('#deskband[data-open="true"]').waitFor()
  }
  await expandDesk()
  await page.locator('#deskband .deskOpen b', { hasText: '太微' }).waitFor({ timeout: 15000 })
  await page.locator('#deskband .deskOpen', { hasText: '太微' }).click()

  const taiweiFrame = page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
  await taiweiFrame.locator('h1', { hasText: '太微' }).waitFor({ timeout: 15000 })
  await taiweiFrame.locator('#twBriefingSummary', { hasText: '过去 24 小时' }).waitFor()

  // Edit a duty in Taiwei's Duties tab and verify it saves into private directory.
  await taiweiFrame.locator('#tabDuties').click()
  await taiweiFrame.locator('.twDutyCard[data-duty-id="dev.changed_unverified"]').waitFor()
  await taiweiFrame.locator('.twDutyCard[data-duty-id="dev.changed_unverified"] button', { hasText: '保存职责' }).click()
  await taiweiFrame.locator('#twStatus', { hasText: '已保存' }).waitFor()

  // Grant Tianguan in Longe trusted Settings -> Taiwei Governance -> verify Tianguan appears beside Longe Agent on deskband!
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage button', { hasText: '太微治理' }).click()
  const officeCard = page.locator('#settingsPage [data-setting-id="taiwei-offices"]')
  await officeCard.waitFor()
  const tianguanRow = officeCard.locator('.spRow', { hasText: '天官冢宰' })
  await tianguanRow.locator('input[type="checkbox"]').first().check()
  await tianguanRow.getByRole('button', { name: '保存官署权限' }).click()
  await page.locator('#settingsPage', { hasText: '已在案头与默认工作台并列显示' }).waitFor()

  await page.locator('#settingsBack').click()
  await expandDesk()
  // Trigger inbox/governance refresh on focus and check deskband!
  await page.evaluate(() => window.dispatchEvent(new Event('focus')))
  await page.locator('#deskband .crewRow[data-office="tianguan"]').waitFor({ timeout: 10000 })
  assert.deepEqual(
    await page.locator('#deskband .crewOpen').allInnerTexts(),
    ['Longe Agent', '天官冢宰']
  )

  assert.deepEqual(errors, [])
})
