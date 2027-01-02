import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { act, chrome, install, manage, modal, report, review, row, shots, trusted, visit, wire, wireAct } from './apps-harness.mjs'

// M5 #135, D-71, R-90..R-93, A-149..A-155.
// Real Host, real bundled workbench, real Settings page and zero-secret test-only fixtures (never preinstalled).
async function startM5(t) {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-m5-browser-'))
  const env = {
    ...process.env,
    LONGE_DEV_HOME: join(dir, 'profile'),
    LONGE_TEST_FILE: join(dir, 'entry'),
    LONGE_DEV_PREBUILT: '1',
    PATH: dir + ':' + process.env.PATH
  }
  writeFileSync(
    join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n',
    { mode: 0o700 }
  )
  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result
  const runRaw = (...args) => {
    try {
      return { ok: true, data: JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })) }
    } catch (err) {
      const out = (err.stdout || err.stderr || '').toString()
      return { ok: false, data: out ? JSON.parse(out) : null }
    }
  }
  const own = { dir, env, run, runRaw, up: false, browser: null, outside: [], errors: [], origin: '' }
  t.after(async () => {
    try { await own.browser?.close() }
    finally {
      if (own.up) run('bash', 'build/local.sh', 'down')
      rmSync(dir, { recursive: true, force: true })
    }
  })
  own.origin = run('./desktop/应用管理.command').origin
  own.up = true
  own.browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  own.context = await own.browser.newContext({ viewport: { width: 1120, height: 760 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  own.context.setDefaultTimeout(15000)
  own.context.on('page', p => p.on('pageerror', e => own.errors.push(e.message)))
  await own.context.route('**/*', route => {
    if (new URL(route.request().url()).origin === own.origin) return route.continue()
    own.outside.push(route.request().url())
    return route.abort()
  })
  own.page = await own.context.newPage()
  await own.page.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await own.page.locator('#pack:not([hidden])').waitFor({state:'attached'})
  const seeded = run('./lg', 'data', 'seed', 'm5', '--write')
  t.after(() => rmSync(seeded.folder, { recursive: true, force: true }))
  own.file = name => seeded.packages.find(p => p.name === name).file
  own.badFolder = seeded.sources.find(s => s.name === 'm5-terminal-taker').folder
  return own
}

async function openSettingsTab(page, label) {
  await page.locator('#openSettings').click()
  const settings = page.locator('#settingsPage')
  await settings.waitFor({ state: 'visible' })
  await settings.getByRole('tab', { name: label }).click()
  return settings
}

async function closeSettings(page) {
  const settings = page.locator('#settingsPage')
  if (await settings.isVisible()) {
    await settings.getByRole('button', { name: '返回' }).click()
    await settings.waitFor({ state: 'hidden' })
  }
}

async function installBundledWorkbench(page) {
  const trigger = page.locator('#firstBundled:visible, #bundled:visible').first()
  const label = (await trigger.innerText()).trim()
  await trigger.click()
  if (label === '打开工作台') {
    await page.locator('#surface iframe[title="Agent 工作台"]').waitFor({ timeout: 60000 })
    await page.locator('#barBrand').click()
    await row(page, 'Agent 工作台').getByText('运行中').waitFor()
    return
  }
  await modal(page).locator('#actions .primary').waitFor()
  await modal(page).locator('#actions .primary').click()
  await row(page, 'Agent 工作台').getByText('运行中').waitFor()
}

test('M5 S-85..S-89 / replaceable workbench modules takeover, fallback, zero-secret view and terminal refusal', { timeout: 240000 }, async t => {
  const own = await startM5(t)
  const { page } = own

  // Install bundled workbench first so all three module interfaces are declared and built-in.
  await installBundledWorkbench(page)
  const modules0 = await trusted(page, '/api/workbench/modules')
  assert.equal(modules0.available, true)
  const byKind = (view, kind) => view.modules.find(m => m.kind === kind)
  assert.equal(byKind(modules0, 'models').own, true)
  assert.equal(byKind(modules0, 'usage').own, true)
  assert.equal(byKind(modules0, 'terminal').own, true)
  assert.equal(byKind(modules0, 'terminal').replaceable, false)

  // S-89 / A-154: packing a terminal takeover package is hard-refused before confirmation.
  const badPack = own.runRaw('./lg', 'pack', own.badFolder, join(own.dir, 'bad-terminal.longe'), '--write')
  assert.equal(badPack.ok, false)
  assert.equal(badPack.data?.code, 'TERMINAL_TAKEOVER_FORBIDDEN')

  // S-86 / A-151: unmarked terminal and models providers install without changing any workbench module.
  await review(page, own.file('m5-terminal-unmarked'))
  assert.equal(await modal(page).getByRole('heading', { name: '接替' }).count(), 0)
  await act(page, '确认安装')
  await row(page, '测试终端未标').getByText('运行中').waitFor()

  await review(page, own.file('m5-models-unmarked'))
  assert.equal(await modal(page).getByRole('heading', { name: '接替' }).count(), 0)
  await act(page, '确认安装')
  await row(page, '测试模型面板未标').getByText('运行中').waitFor()

  const modulesUnmarked = await trusted(page, '/api/workbench/modules')
  assert.equal(byKind(modulesUnmarked, 'models').own, true)
  assert.equal(byKind(modulesUnmarked, 'usage').own, true)
  assert.equal(byKind(modulesUnmarked, 'terminal').own, true)

  // Wiring list shows terminal locked with zero action buttons (R-91 / R-23).
  const termRow = page.locator('#wiringList .wire').filter({ hasText: 'longe.workbench.terminal@1' })
  await termRow.getByText('终端暂不开放接替。').waitFor()
  assert.equal(await termRow.locator('button').count(), 0)

  // S-85 / A-149: install marked models taker A — preview highlights workbench module takeover; cancel changes nothing.
  await review(page, own.file('m5-models-taker-a'))
  await modal(page).getByRole('heading', { name: '接替' }).waitFor()
  const previewText = await modal(page).locator('#body').innerText()
  assert.ok(previewText.includes('接替工作台的「模型配置」'), previewText)
  await act(page, '取消')
  assert.equal(byKind(await trusted(page, '/api/workbench/modules'), 'models').own, true)

  await review(page, own.file('m5-models-taker-a'))
  await modal(page).getByRole('heading', { name: '接替' }).waitFor()
  await act(page, '确认安装')
  await row(page, '测试模型面板甲').getByText('运行中').waitFor()
  const afterA = await trusted(page, '/api/workbench/modules')
  assert.equal(byKind(afterA, 'models').own, false)
  assert.equal(byKind(afterA, 'models').provider.packageId, 'dev.longe.m5.models.a')

  // Open taker A page so the embedded replacement view mounts inside Settings -> 模型提供方.
  await visit(page, '测试模型面板甲')
  await manage(page)
  const settings = await openSettingsTab(page, '模型提供方')
  await settings.locator('.spModuleBanner').getByText('「模型配置」当前由「测试模型面板甲」接替').waitFor()
  const frameEl = settings.locator('iframe.spModuleFrame')
  await frameEl.waitFor({ state: 'visible' })
  assert.equal(await frameEl.getAttribute('sandbox'), 'allow-scripts')
  const frame = page.frameLocator('iframe.spModuleFrame')
  await frame.getByText('未接收任何密钥或工作台自带设置。').waitFor()
  await frame.getByText('沙箱来源：null').waitFor()
  // The page is held to an application's own policy: this Host's own files are out of its reach too.
  assert.equal(await frame.locator('body').evaluate((body, url) => new Promise(done => {
    document.addEventListener('securitypolicyviolation', e => done(e.effectiveDirective), { once: true })
    const script = document.createElement('script')
    script.onload = () => done('loaded')
    script.src = url
    body.append(script)
  }), new URL('/shell.js', page.url()).href), 'script-src-elem')

  // Verify light & dark screenshots at 1120px and 390px without horizontal overflow.
  await shots(page, 'm5-models-replaced', '#settingsPage .spMain', [1120, 390])
  await closeSettings(page)

  // S-85 / A-150: install second taker B — preview names taker A as replaced, B takes over while A stays running.
  await review(page, own.file('m5-models-taker-b'))
  const previewB = await modal(page).locator('#body').innerText()
  assert.ok(previewB.includes('测试模型面板甲'), previewB)
  assert.ok(previewB.includes('接替工作台的「模型配置」'), previewB)
  await act(page, '确认安装')
  await row(page, '测试模型面板乙').getByText('运行中').waitFor()
  await row(page, '测试模型面板甲').getByText('运行中').waitFor()
  assert.equal(byKind(await trusted(page, '/api/workbench/modules'), 'models').provider.packageId, 'dev.longe.m5.models.b')

  // R-93. Keep the settings slot mounted over the workbench in a second window.
  await visit(page, '测试模型面板乙')
  await manage(page)
  own.run('./desktop/Longe.command')
  const observer = await own.context.newPage()
  await observer.goto(readFileSync(own.env.LONGE_TEST_FILE, 'utf8'))
  await observer.locator('#surface iframe[title="Agent 工作台"]').waitFor({ timeout: 60000 })
  const observed = await openSettingsTab(observer, '模型提供方')
  await observed.locator('iframe.spModuleFrame').waitFor()
  await observed.locator('.spModuleBanner').getByText(/测试模型面板乙/).waitFor()

  // S-87 / A-152: disable B -> automatic fallback to built-in; uninstall B -> consent voided, stays built-in.
  await row(page, '测试模型面板乙').getByRole('button', { name: '管理测试模型面板乙' }).click()
  await act(page, '停用')
  await act(page, '确认停用')
  await modal(page).waitFor({ state: 'hidden' })
  const fb = byKind(await trusted(page, '/api/workbench/modules'), 'models')
  await observed.locator('iframe.spModuleFrame').waitFor({ state: 'detached' })
  await observed.locator('.spModuleBanner').getByText('已自动回到工作台自带的「模型配置」').waitFor()
  await observer.close()
  assert.equal(fb.own, true)
  assert.equal(fb.status, 'fallback')
  assert.equal(fb.idle.packageId, 'dev.longe.m5.models.b')

  await openSettingsTab(page, '模型提供方')
  await settings.locator('.spModuleBanner').getByText('已自动回到工作台自带的「模型配置」').waitFor()
  await closeSettings(page)

  await row(page, '测试模型面板乙').getByRole('button', { name: '管理测试模型面板乙' }).click()
  await act(page, '卸载')
  await act(page, '确认卸载')
  await modal(page).waitFor({ state: 'hidden' })
  const afterRemove = byKind(await trusted(page, '/api/workbench/modules'), 'models')
  assert.equal(afterRemove.own, true)
  assert.equal(afterRemove.status, 'builtin')
  assert.equal(afterRemove.idle, null)

  // Usage module takeover + terminal locked note in Settings -> 终端.
  await install(own, 'm5-usage-taker', '测试用量面板')
  assert.equal(byKind(await trusted(page, '/api/workbench/modules'), 'usage').provider.packageId, 'dev.longe.m5.usage.a')
  await openSettingsTab(page, '终端')
  await settings.locator('.spModuleLockNote').getByText('终端暂不开放接替').waitFor()
  await closeSettings(page)

  // Revoke usage wiring back to built-in.
  const wbMod = byKind(await trusted(page, '/api/workbench/modules'), 'usage')
  const allApps = (await trusted(page, '/api/state')).applications
  const wbApp = allApps.find(a => a.id === 'ai.longe.workbench')
  const usApp = allApps.find(a => a.id === 'dev.longe.m5.usage.a')
  await trusted(page, '/api/wiring/revoke', {
    user: wbApp.key,
    provider: usApp.key,
    interface: 'longe.workbench.usage@1',
    userRevision: wbApp.installation.revision,
    providerRevision: usApp.installation.revision
  })
  assert.equal(byKind(await trusted(page, '/api/workbench/modules'), 'usage').own, true)

  assert.deepEqual(own.outside, [])
  assert.deepEqual(own.errors, [])
  assert.ok(wbMod.consentSerial >= 0)
})
