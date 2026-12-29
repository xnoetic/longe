// S-27 (#41), S-28 (#46). Real Host + headless Chrome end-to-end verification.
// Strictly excludes #40 / 待裁定 8 (XP public tutorial redistribution remains blocked).
import assert from 'node:assert/strict'
import { createHash } from 'node:crypto'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { evaluateGrid, verifyEightCellGrid } from '../../web/lesson-core.js'

const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/Applications/Chromium.app/Contents/MacOS/Chromium',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome', '/usr/bin/chromium',
  '/usr/bin/chromium-browser'].find(file => file && existsSync(file))

const sha = path => createHash('sha256').update(readFileSync(path)).digest('hex')
const outDir = join(root, 'artifacts/verification')

function startHost(profileDir, dir) {
  const env = {
    ...process.env,
    LONGE_DEV_HOME: profileDir,
    LONGE_TEST_FILE: join(dir, 'entry-' + Math.random().toString(16).slice(2)),
    LONGE_DEV_PREBUILT: '1',
    PATH: dir + ':' + process.env.PATH
  }
  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result
  const opener = join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open')
  if (!existsSync(opener)) {
    writeFileSync(opener, '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n', { mode: 0o700 })
  }
  const host = run('./desktop/应用管理.command')
  const url = new URL(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  return { host, url, down: () => run('bash', 'build/local.sh', 'down') }
}

async function openLessonInSettings(page) {
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage').waitFor()
  const mobileNav = page.locator('#settingsPage .spMobileNavBtn')
  if (await mobileNav.isVisible() && await page.locator('#settingsTab-help').isHidden()) {
    await mobileNav.click()
  }
  await page.locator('#settingsTab-help').click()
  await page.locator('#helpReader.embeddedHelp').waitFor()
  if (await page.locator('#coverDetails').isVisible()) {
    await page.locator('#coverDetails').click()
  }
  await page.locator('#helpChapters').getByRole('button', { name: '会议室练习' }).click()
  await page.locator('#guideLesson').waitFor()
}

test('S-27 S-28 / offline lesson, and isolated P/Q project transfer',
  { timeout: 180000 }, async t => {
    assert.ok(chrome, 'System Chrome or Chromium required')
    mkdirSync(outDir, { recursive: true })
    const dir = mkdtempSync(join(tmpdir(), 'longe-m3-e2e-'))
    const profileDir = join(dir, 'profile')
    const projP = join(dir, 'project-p')
    const projQ = join(dir, 'project-q')
    const secretFile = join(dir, 'outside-secret.md')
    mkdirSync(join(projP, 'semantics'), { recursive: true })
    mkdirSync(join(projQ, 'semantics'), { recursive: true })
    writeFileSync(secretFile, 'DO-NOT-READ-SECRET\n')
    const pRules = join(projP, 'semantics/rules.md')
    const pNotes = join(projP, 'semantics/notes.md')
    const pDecisions = join(projP, 'semantics/decisions.md')
    const qRules = join(projQ, 'semantics/rules.md')
    const pInitial = '# 规则 P\n\n主动卸载后不自动装回。\n'
    const qInitial = '# 规则 Q\n\n会议之间至少留空 5 分钟。\n'
    writeFileSync(pRules, pInitial)
    writeFileSync(pNotes, '# 补充说明\n\n待完善。\n')
    writeFileSync(pDecisions, '# 项目裁定\n\nD-5：主动卸载后不自动装回。\n')
    writeFileSync(qRules, qInitial)
    symlinkSync(secretFile, join(projP, 'AGENTS.md'))
    const qInitialHash = sha(qRules)

    let browser, hostCtrl
    t.after(async () => {
      try { await browser?.close() }
      finally {
        try { hostCtrl?.down() } catch {}
        rmSync(dir, { recursive: true, force: true })
      }
    })

    // --- PART 1: S-27 (#41) Offline Meeting-Room First Lesson ---
    hostCtrl = startHost(profileDir, dir)
    browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
    const context = await browser.newContext({ viewport: { width: 1120, height: 760 }, locale: 'zh-CN', reducedMotion: 'reduce' })
    const page = await context.newPage()
    page.setDefaultTimeout(10000)
    const errors = [], outside = []
    await context.route('**/*', route => {
      if (new URL(route.request().url()).origin === hostCtrl.host.origin) return route.continue()
      outside.push(route.request().url())
      return route.abort()
    })
    page.on('pageerror', e => errors.push(e.message))

    await page.goto(hostCtrl.url.href)
    await page.locator('#openSettings').waitFor()
    await openLessonInSettings(page)

    // Strict mutant negative check directly on imported lesson-core.js
    assert.equal(verifyEightCellGrid(evaluateGrid({ strict: true })).ok, false)

    // Offline while interacting with the first lesson: zero network requests.
    const requests = []
    const watch = req => requests.push(req.url())
    await context.setOffline(true)
    page.on('request', watch)

    const reader = page.locator('#helpReader')
    assert.match(await reader.locator('#helpOfflineBadge').textContent(), /离线练习/)
    assert.equal(await reader.locator('#helpRevealPanel').isVisible(), false)
    // Clicking Reveal without predicting keeps panel hidden and prompts user.
    await reader.locator('#helpReveal').click()
    assert.equal(await reader.locator('#helpRevealPanel').isVisible(), false)
    assert.match(await reader.locator('#helpPredictStatus').textContent(), /请先选择/)

    // Predict 允许 for 10:00, reveal 8-cell matrix.
    await reader.locator('[data-predict="允许"]').press('Enter')
    await reader.locator('#helpReveal').press('Enter')
    await reader.locator('#helpRevealPanel').waitFor({ state: 'visible' })
    assert.match(await reader.locator('#helpPredictStatus').textContent(), /一致/)

    // Verify all 8 cells verbatim.
    for (const [gap, time, expected, badge] of [
      ['0', '09:59', '拒绝', '未变'], ['0', '10:00', '允许', '翻转'], ['0', '10:09', '允许', '翻转'], ['0', '10:10', '允许', '未变'],
      ['10', '09:59', '拒绝', '未变'], ['10', '10:00', '拒绝', '翻转'], ['10', '10:09', '拒绝', '翻转'], ['10', '10:10', '允许', '未变']
    ]) {
      const cell = reader.locator(`#helpMatrix td[data-row-gap="${gap}"][data-time="${time}"]`)
      assert.equal(await cell.locator('strong').textContent(), expected)
      assert.equal(await cell.locator('.helpCellBadge').textContent(), badge)
    }

    // Switching interval keeps prediction intact and flips feedback.
    await reader.locator('#guideLesson [data-gap="10"]').click()
    assert.equal(await reader.locator('[data-predict="允许"]').getAttribute('aria-pressed'), 'true')
    assert.match(await reader.locator('#helpPredictStatus').textContent(), /实际为「拒绝」/)
    await reader.locator('#helpTimes').getByRole('button', { name: /10:10/ }).click()
    assert.match(await reader.locator('#helpReason').textContent(), /恰好满足较严规则/)
    await reader.locator('#helpTimes').getByRole('button', { name: /09:59/ }).click()
    assert.match(await reader.locator('#helpReason').textContent(), /重叠 1 分钟/)
    await reader.locator('#helpTimes').getByRole('button', { name: /10:09/ }).click()
    assert.match(await reader.locator('#helpReason').textContent(), /还差 1 分钟/)

    // Screenshot desktop light.
    await page.screenshot({ path: join(outDir, 'm3-lesson-1120.png') })

    // Narrow 390px overflow check & screenshot.
    await page.setViewportSize({ width: 390, height: 844 })
    assert.equal(await reader.locator('#helpReading').evaluate(n => n.scrollWidth <= n.clientWidth + 1), true)
    await page.screenshot({ path: join(outDir, 'm3-lesson-390.png') })
    await page.setViewportSize({ width: 1120, height: 760 })

    // Cover <-> Detail <-> Lesson preserves gap & prediction.
    await reader.locator('#helpHome').click()
    await reader.locator('#coverDetails').click()
    await reader.locator('#helpChapters').getByRole('button', { name: '会议室练习' }).click()
    assert.equal(await reader.locator('#guideLesson [data-gap="10"]').getAttribute('aria-pressed'), 'true')
    assert.equal(await reader.locator('[data-predict="允许"]').getAttribute('aria-pressed'), 'true')

    // Open 「带到我的项目」 -> cancel returns focus with ZERO file reads or network requests.
    await reader.locator('#helpBringToProject').click()
    const xfer = page.locator('#m3TransferDialog')
    await xfer.waitFor()
    assert.match(await xfer.textContent(), /尚未选择项目，未读取任何文件/)
    assert.match(await xfer.textContent(), /主动卸载后能否自动装回/)
    await xfer.getByRole('button', { name: '取消', exact: true }).click()
    await xfer.waitFor({ state: 'hidden' })
    assert.equal(await page.evaluate(() => document.activeElement?.id), 'helpBringToProject')

    page.off('request', watch)
    await context.setOffline(false)
    assert.deepEqual(requests, [])
    assert.equal(readFileSync(pRules, 'utf8'), pInitial)

    // --- PART 2: S-28 (#46) Transfer method into project P while keeping project Q untouched ---
    await reader.locator('#helpBringToProject').click()
    await xfer.waitFor()
    await xfer.getByRole('button', { name: '选择工作区与文件' }).click()
    await xfer.locator('label:has-text("工作区目录") input').fill(projP)
    await xfer.locator('label:has-text("要读取的具体文件") textarea').fill('semantics/rules.md\nsemantics/decisions.md')
    await xfer.locator('label:has-text("候选文档 1 内容") textarea').fill('# 规则 P\n\n两场会议之间至少留空 10 分钟。\n')
    await xfer.getByRole('button', { name: '预览差异' }).click()
    await xfer.locator('.m3Problem').filter({ hasText: '练习字面量' }).waitFor()

    // Clean two-candidate preview with D-24 auto-discover skipped AGENTS.md symlink + reused D-5.
    await xfer.locator('label:has-text("候选文档 1 内容") textarea').fill('# 规则 P\n\n区分首次未装与主动卸载（引用 D-5）。\n')
    await xfer.locator('details summary:has-text("第二份候选")').click()
    await xfer.locator('label:has-text("候选文档 2 目标") input').fill('semantics/notes.md')
    await xfer.locator('label:has-text("候选文档 2 内容") textarea').fill('# 补充说明\n\n已补反例。\n')
    await xfer.locator('label:has-text("隔离检查") textarea').fill('会议之间至少留空 5 分钟')
    await xfer.getByRole('button', { name: '预览差异' }).click()
    await xfer.locator('.m3Card.m3Candidate').first().waitFor()
    assert.match(await xfer.textContent(), /AGENTS\.md/)
    assert.match(await xfer.textContent(), /D-5/)
    assert.match(await xfer.textContent(), /未开始（0\/2）/)
    await page.screenshot({ path: join(outDir, 'm3-transfer-1120.png') })

    // Separate meaning/plan steps NEVER write files.
    await xfer.getByRole('button', { name: '定下含义（不写入）' }).click()
    await xfer.getByRole('button', { name: '接受计划（不写入）' }).click()
    assert.equal(readFileSync(pRules, 'utf8'), pInitial)

    // Approve ONLY candidate 1 -> partial (1/2), candidate 2 stays untouched.
    const cand1 = xfer.locator('[data-candidate-target="semantics/rules.md"]')
    await cand1.getByRole('button', { name: '批准写入此文件' }).click()
    await xfer.locator('.m3Chip', { hasText: '部分完成（1/2）' }).waitFor()
    assert.match(readFileSync(pRules, 'utf8'), /区分首次未装与主动卸载/)
    assert.equal(readFileSync(pNotes, 'utf8'), '# 补充说明\n\n待完善。\n')

    // External drift on candidate 2 (v7 -> v8) before approving -> stale, zero writes.
    const notesV8 = '# 补充说明\n\n外部修改 v8。\n'
    writeFileSync(pNotes, notesV8)
    const cand2 = xfer.locator('[data-candidate-target="semantics/notes.md"]')
    await cand2.getByRole('button', { name: '批准写入此文件' }).click()
    await cand2.locator('.m3Chip', { hasText: '原件已漂移' }).waitFor()
    assert.equal(readFileSync(pNotes, 'utf8'), notesV8)
    // Rejecting/cancelling leaves v8 and project Q completely untouched.
    await xfer.getByRole('button', { name: '取消并返回练习' }).click()
    await xfer.waitFor({ state: 'hidden' })
    assert.equal(sha(qRules), qInitialHash)

    // Narrow dark screenshot of transfer dialog.
    await page.evaluate(() => document.getElementById('layout').classList.add('dark'))
    await page.setViewportSize({ width: 390, height: 844 })
    await reader.locator('#helpBringToProject').click()
    await xfer.waitFor()
    await page.screenshot({ path: join(outDir, 'm3-transfer-dark-390.png') })
    await xfer.getByRole('button', { name: '取消', exact: true }).click()
    await page.setViewportSize({ width: 1120, height: 760 })
    await page.evaluate(() => document.getElementById('layout').classList.remove('dark'))

    assert.deepEqual(errors, [])
    assert.deepEqual(outside, [])
  })
