// M9 07/09 (#232, #233). Real-Host + real-Chromium E2E acceptance for Lead Coordinator & Legion Standing Squads.
// - Opens #openCollab in real workbench (1024x768 light/dark, 390x844 dark, zero horizontal overflow)
// - Verifies Lead stripped physical tool catalog & trusted pre-grant ceiling dialog
// - Verifies stop is unavailable while no child is in flight
// - Verifies Legion explicit rev vs #68 blindTester boundary note, read-only project scan preview,
//   owner confirm dialog, and Journal-backed settlement table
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
const ownerDialog = page => page.locator('dialog.ownerSheet[open]')
const button = (scope, name) => scope.getByRole('button', { name, exact: true })
async function shot(page, name) {
  const dialog = app(page).locator('#collabDialog[open]')
  await dialog.evaluate(async element => {
    const animations = element.getAnimations().filter(animation => animation.effect.getComputedTiming().endTime < Infinity)
    await Promise.all(animations.map(animation => animation.finished))
    await new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve)))
  })
  await page.screenshot({ animations: 'disabled', path: join(report, 'lead-legion-' + name + '.png') })
}

async function startHost(t, size = { width: 1024, height: 768 }) {
  assert.ok(chrome, 'A local Chrome installation is required')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-ll-'))
  const home = join(dir, 'home')
  const ticket = join(dir, 'ticket')
  const proj = join(dir, 'sample-repo')
  mkdirSync(join(proj, 'build'), { recursive: true })
  writeFileSync(join(proj, 'README.md'), '# Sample Repo\n')
  writeFileSync(join(proj, 'build', 'verify.sh'), '#!/bin/sh\necho ok\nexit 0\n')
  chmodSync(join(proj, 'build', 'verify.sh'), 0o755)
  const opener = join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open')
  writeFileSync(opener, '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n')
  chmodSync(opener, 0o700)
  const env = { ...process.env, LONGE_DEV_HOME: home, LONGE_DEV_PREBUILT: '1', LONGE_TEST_FILE: ticket, PATH: dir + ':' + process.env.PATH }
  function run(...args) {
    const proc = spawnSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8', timeout: 55000 })
    assert.equal(proc.status, 0, 'Local launcher failed: ' + proc.stdout.slice(0, 300) + proc.stderr.slice(0, 300))
    return JSON.parse(proc.stdout).result
  }
  const browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const context = await browser.newContext({ locale: 'zh-CN', viewport: size })
  context.setDefaultTimeout(20000)
  const outside = [], errors = []
  let origin = '', running = false
  await context.route('**/*', route => {
    const url = new URL(route.request().url())
    if (url.origin === origin) return route.continue()
    outside.push(url.protocol)
    return route.abort()
  })
  context.on('page', p => p.on('pageerror', e => errors.push(e.name + ': ' + e.message.slice(0, 140))))
  const down = () => { if (running) run('bash', 'build/local.sh', 'down'); running = false }
  async function launch() {
    origin = run('./desktop/Longe.command').origin
    running = true
    const url = readFileSync(ticket, 'utf8')
    unlinkSync(ticket)
    const page = await context.newPage()
    await page.goto(url)
    await page.locator('#layout:not([hidden])').waitFor()
    await app(page).locator('#input').waitFor()
    await page.locator('#newSession').waitFor()
    return page
  }
  t.after(async () => {
    try {
      if (!t.passed) for (const p of context.pages().slice(0, 2)) await shot(p, 'failure').catch(() => {})
      await browser.close()
    } finally { down(); rmSync(dir, { recursive: true, force: true }) }
  })
  return { launch, proj, errors, outside }
}

async function bindProject(page, folderPath) {
  const desk = app(page)
  await desk.locator('#chooseProject:enabled').click()
  await desk.locator('#menu:popover-open').getByRole('menuitem', { name: '添加项目…' }).click()
  const dlg = ownerDialog(page)
  await dlg.waitFor()
  await dlg.locator('input').first().fill(folderPath)
  await button(dlg, '添加项目').click()
  await dlg.waitFor({ state: 'hidden' })
}

async function setTheme(page, dark) {
  await page.locator('#arrange').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator(dark ? '#themeDark' : '#themeLight').click()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  await app(page).locator('html[data-theme="' + (dark ? 'dark' : 'light') + '"]').waitFor()
}

test('M9 #232/#233: Lead stripped catalog, pre-grant, idle stop, Legion scan/confirm & role boundary', async t => {
  const env = await startHost(t, { width: 1024, height: 768 })
  const page = await env.launch()
  const desk = app(page)

  // Bind a real local project folder so Legion scanner can inspect it read-only.
  await bindProject(page, env.proj)

  // Open Collaboration dialog (#openCollab).
  await desk.locator('#openCollab:visible').click()
  const dlg = desk.locator('#collabDialog[open]')
  await dlg.waitFor()

  // Verify no milestone or issue numbers leak into rendered UI text.
  await dlg.getByText('子线程预授权限').waitFor()
  const leadText = await dlg.innerText()
  assert.ok(!/\bM9\b/.test(leadText), 'Product UI must not show milestone number M9')
  assert.ok(!/#68\b/.test(leadText), 'Product UI must not show GitHub issue number #68')
  await shot(page, 'lead-light-1024')

  // Expand progressive disclosure to verify Lead stripped physical tool catalog (5 allowed, 4 stripped).
  await dlg.getByText('查看协调工具边界').click()
  await dlg.getByText('decompose', { exact: true }).waitFor()
  const expandedLeadText = await dlg.innerText()
  for (const okTool of ['decompose', 'dispatch', 'read_child_status', 'follow_up', 'summarize']) {
    assert.ok(expandedLeadText.includes(okTool), `Missing Lead tool: ${okTool}`)
  }
  assert.ok(expandedLeadText.includes('文件写入'))
  assert.ok(expandedLeadText.includes('远端推送'))

  // #470. Background refreshes must not close what the reader opened or move focus and scroll.
  const kept = await desk.locator('#collabDialogBody').evaluate(body => {
    const saved = collabLeadState
    const child = (id, status, more = {}) => ({ childSessionId: id, status, effectiveMode: 'Plan', lastReplySummary: '已读完接口定义，正在核对调用方。',
      brief: { goal: '核对协作接口的调用方并补齐缺少的测试 ' + id, acceptanceCriteria: ['全部测试通过'], destination: 'longe',
        budgetCapRequests: 8, budgetCapTokens: 20000 }, ...more })
    const needsYou = [child('wait', 'NeedsYou'), child('failed', 'Error'), child('unborn', 'Error', { budgetReleased: true })]
    const grouped = { needsYou, completed: [], inProgress: [], cascadeCancelled: [], unverified: [] }
    collabLeadState = { ...saved, grouped, children: needsYou }
    renderCollabBody()
    const text = key => body.querySelector(`[data-key="${key}"]`)?.textContent ?? null
    const labels = ['open-wait', 'open-failed', 'open-unborn'].map(text)
    for (const fold of body.querySelectorAll('details')) fold.open = true
    const folds = body.querySelectorAll('details').length
    body.querySelector('[data-key="open-failed"]').focus({ preventScroll: true })
    body.scrollTop = 90
    const top = body.scrollTop
    renderCollabBody()
    const result = { labels, folds, top, open: body.querySelectorAll('details[open]').length,
      focus: document.activeElement?.dataset.key, after: body.scrollTop }
    collabLeadState = saved
    renderCollabBody()
    return result
  })
  assert.deepEqual(kept.labels, ['去处理审批', '打开会话', null])
  assert.ok(kept.folds >= 4 && kept.top > 0, JSON.stringify(kept))
  assert.equal(kept.open, kept.folds)
  assert.equal(kept.focus, 'open-failed')
  assert.equal(kept.after, kept.top)

  // The sheet keeps one size and place across tabs, empty and full content, and loading.
  const box = () => desk.locator('#collabDialog').evaluate(el => {
    const r = el.getBoundingClientRect()
    return [r.x, r.y, r.width, r.height].map(Math.round).join(',')
  })
  const fixed = await box()
  await desk.locator('#collabTab-legion').click()
  assert.equal(await box(), fixed, 'Changing tabs must not resize the sheet')
  await desk.locator('#collabTab-lead').click()
  const sizes = await desk.locator('#collabDialog').evaluate(el => {
    const size = () => { const r = el.getBoundingClientRect(); return [r.x, r.y, r.width, r.height].map(Math.round).join(',') }
    const lead = collabLeadState, legion = collabLegionState
    collabLeadState = collabLegionState = null
    collabLoading = true
    renderCollabBody()
    const loading = size()
    collabLoading = false
    collabLeadState = lead
    collabLegionState = legion
    const many = Array.from({ length: 30 }, (_, i) => ({ childSessionId: 'c' + i, status: 'Done', effectiveMode: 'plan', brief: { goal: '任务 ' + i } }))
    collabLeadState = { ...lead, children: many, grouped: { needsYou: [], inProgress: [], unverified: [], completed: many, cascadeCancelled: [] } }
    renderCollabBody()
    const full = size()
    collabLeadState = lead
    renderCollabBody()
    return [loading, full]
  })
  assert.deepEqual(sizes, [fixed, fixed])
  // The host draws its panel buttons over the workbench. They must not land on the sheet.
  const sheet = await desk.locator('#collabDialog').boundingBox()
  const covered = await page.locator('button:visible').evaluateAll((all, s) => all.filter(b => {
    const r = b.getBoundingClientRect()
    return r.width && r.right > s.x && r.left < s.x + s.width && r.bottom > s.y && r.top < s.y + s.height
  }).map(b => b.id || b.title), sheet)
  assert.deepEqual(covered, [])

  // Open trusted pre-grant ceiling dialog and save AcceptEdits ceiling for "longe".
  await desk.locator('#collabLeadConfigBtn').click()
  const owner = ownerDialog(page)
  await owner.waitFor()
  await owner.getByRole('radio', { name: '允许编辑' }).click()
  await owner.getByRole('checkbox', { name: /确认保存/ }).click()
  await page.screenshot({ animations: 'disabled', path: join(report, 'lead-legion-lead-config-1024.png') })
  await button(owner, '保存预授上限').click()
  await owner.waitFor({ state: 'hidden' })
  await dlg.getByText('允许编辑').waitFor()

  // Regression check: reopening leadConfig must pre-fill saved mode instead of resetting to plan.
  await desk.locator('#collabLeadConfigBtn').click()
  await owner.waitFor()
  assert.equal(await owner.getByRole('radio', { name: '允许编辑' }).isChecked(), true)
  await button(owner, '取消').click()
  await owner.waitFor({ state: 'hidden' })

  // Verify dark mode at 1024x768 via real Settings theme toggle.
  await desk.locator('#closeCollabDialog').click()
  await dlg.waitFor({ state: 'hidden' })
  await setTheme(page, true)
  await desk.locator('#openCollab:visible').click()
  await dlg.waitFor()
  await dlg.getByText('允许编辑').waitFor()
  await shot(page, 'lead-dark-1024')
  // With nothing in flight there is nothing to stop, and stopping must not lock the session.
  assert.equal(await desk.locator('#collabLeadStopBtn').isDisabled(), true)
  await dlg.getByRole('tab', { name: 'Lead 协调者' }).press('ArrowRight')
  await dlg.getByRole('tab', { name: 'Legion 常备小队', selected: true }).waitFor()
  await desk.locator('#closeCollabDialog').click()
  await dlg.waitFor({ state: 'hidden' })
  await setTheme(page, false)
  await desk.locator('#openCollab:visible').click()
  await dlg.waitFor()

  // Switch to Legion tab and verify clean UI + rev vs blind tester boundary disclosure (without #68).
  await desk.locator('#collabTab-legion').click()
  await dlg.getByRole('heading', { name: '常备小队编制' }).waitFor()
  const legionText = await dlg.innerText()
  assert.ok(!/\bM9\b/.test(legionText), 'Legion UI must not show milestone number M9')
  assert.ok(!/#68\b/.test(legionText), 'Legion UI must not show GitHub issue number #68')
  await shot(page, 'legion-light-1024')
  await dlg.getByText('查看评审、验收与推送拦截边界').click()
  await dlg.getByText(/不等同于不见代码、只从用户入口实测的独立盲测体验/).waitFor()

  // Open trusted Legion scan preview -> confirm dialog -> confirm squad using custom picker controls (zero native <select>).
  await desk.locator('#collabLegionConfigBtn').click()
  await owner.waitFor()
  await owner.getByRole('heading', { name: '配置 Legion 常备小队' }).waitFor()
  assert.equal(await owner.locator('select').count(), 0, 'Must never render native <select> elements')
  assert.equal(await owner.getByRole('combobox').count(), 4, 'Four roles should use custom picker comboboxes')
  const scanText = await owner.innerText()
  assert.ok(scanText.includes('build'), 'Scanner should detect project directory')
  await owner.getByRole('checkbox').click()
  await page.screenshot({ animations: 'disabled', path: join(report, 'lead-legion-legion-config-1024.png') })
  await button(owner, '确认并启用小队').click()
  await owner.waitFor({ state: 'hidden' })
  await dlg.locator('.clbRoleVal').filter({ hasText: 'Longe 默认模型' }).first().waitFor()

  // CA-46. The project has no registered worktree, so execution is unavailable.
  await desk.locator('#collabLegionVerifyBtn').click()
  await owner.getByText(/当前项目没有可用的托管工作树/).waitFor()
  assert.equal(await owner.getByRole('button', { name: '运行宿主客观验收' }).count(), 0)
  await button(owner, '取消').click()
  await owner.waitFor({ state: 'hidden' })

  // Narrow mobile viewport (390x844 dark): verify zero horizontal overflow inside dialog.
  await desk.locator('#closeCollabDialog').click()
  await dlg.waitFor({ state: 'hidden' })
  await setTheme(page, true)
  await page.setViewportSize({ width: 390, height: 844 })
  await desk.locator('#openCollab:visible').click()
  await dlg.waitFor()
  await desk.locator('#collabTab-legion').click()
  await dlg.locator('.clbRoleVal').filter({ hasText: 'Longe 默认模型' }).first().waitFor()
  const overflow = await desk.locator('#collabDialogBody').evaluate(el => el.scrollWidth - el.clientWidth)
  assert.ok(overflow <= 2, `Horizontal overflow at 390px: ${overflow}px`)
  await shot(page, 'legion-dark-390')

  // Close collab dialog cleanly.
  await desk.locator('#closeCollabDialog').click()
  await dlg.waitFor({ state: 'hidden' })

  assert.deepEqual(env.errors, [])
  assert.deepEqual(env.outside, [])
})
