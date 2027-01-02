// M11 (#215), D-102. Desktop workbench Memory Management UI, fixed dialog geometry,
// custom non-native controls, consolidation/restore, incognito & provider egress trust (light + dark).
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

const output = join(root, 'artifacts/verification')
const extraShotsDir = process.env.LONGE_EXTRA_MEM_SHOTS || ''
const chrome = [
  process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/Applications/Chromium.app/Contents/MacOS/Chromium',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'
].find(p => p && existsSync(p))

const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')

async function pickMemSelect(dlg, triggerSelector, optionValue) {
  await dlg.locator(triggerSelector).click()
  const popup = dlg.locator('.memSelectPopup:popover-open')
  await popup.waitFor({ state: 'visible' })
  await popup.locator(`[role="option"][data-value="${optionValue}"]`).click()
  await popup.waitFor({ state: 'hidden' })
}

async function assertDialogStable(dlg, expected, label) {
  const box = await dlg.boundingBox()
  assert.ok(box, `${label}: memoryDialog must have boundingBox`)
  assert.ok(Math.abs(box.width - expected.width) <= 1, `${label}: dialog width jumped ${expected.width} -> ${box.width}`)
  assert.ok(Math.abs(box.height - expected.height) <= 1, `${label}: dialog height jumped ${expected.height} -> ${box.height}`)
  assert.ok(Math.abs(box.x - expected.x) <= 1, `${label}: dialog x shifted ${expected.x} -> ${box.x}`)
  assert.ok(Math.abs(box.y - expected.y) <= 1, `${label}: dialog y shifted ${expected.y} -> ${box.y}`)
}

const focusedId = dlg => dlg.evaluate(el => el.ownerDocument.activeElement?.id || '')

async function assertNoNativeControlsOrOverflow(dlg, label) {
  const check = await dlg.evaluate(el => {
    const nativeCount = el.querySelectorAll('select, input[type="search"], input[type="checkbox"], input[type="radio"], details').length
    const dlgOverflow = el.scrollWidth > el.clientWidth + 1
    const scrollEl = el.querySelector('.memScroll')
    const scrollOverflow = scrollEl ? scrollEl.scrollWidth > scrollEl.clientWidth + 1 : false
    return { nativeCount, dlgOverflow, scrollOverflow }
  })
  assert.equal(check.nativeCount, 0, `${label}: forbidden native OS controls found inside #memoryDialog`)
  assert.equal(check.dlgOverflow, false, `${label}: #memoryDialog horizontal overflow`)
  assert.equal(check.scrollOverflow, false, `${label}: .memScroll horizontal overflow`)
}

test('M11 #215 desktop memory management UI, fixed geometry, custom controls, consolidation/restore, incognito & provider egress trust (light + dark)', { timeout: 120000 }, async t => {
  assert.ok(chrome, 'System Chrome or Chromium required')
  mkdirSync(output, { recursive: true })
  if (extraShotsDir) mkdirSync(extraShotsDir, { recursive: true })

  const dir = mkdtempSync(join(tmpdir(), 'longe-m11-ui-'))
  const env = {
    ...process.env,
    LONGE_DEV_HOME: join(dir, 'profile'),
    LONGE_TEST_FILE: join(dir, 'entry'),
    PATH: dir + ':' + process.env.PATH
  }
  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result
  let browser, host
  t.after(async () => {
    try {
      if (!t.passed && browser) {
        const p = browser.contexts()[0]?.pages()[0]
        if (p) {
          const deskF = appFrame(p)
          const st = await deskF.locator('#memStatusLine').textContent().catch(() => '')
          const bn = await deskF.locator('#banner').textContent().catch(() => '')
          const rows = await deskF.locator('#memActiveList').textContent().catch(() => '')
          console.error('DIAG:', { st, bn, rows, pageErrors })
        }
      }
      await browser?.close()
    }
    finally {
      if (host) run('bash', 'build/local.sh', 'down')
      rmSync(dir, { recursive: true, force: true })
    }
  })

  writeFileSync(join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n', { mode: 0o700 })

  host = run('./desktop/Longe.command')
  const url = new URL(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  assert.equal(url.origin, host.origin)

  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const context = await browser.newContext({ viewport: { width: 1240, height: 820 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  const page = await context.newPage()
  page.setDefaultTimeout(12000)
  const pageErrors = []
  page.on('pageerror', e => pageErrors.push(e.message))

  await page.goto(url.href)
  await page.locator('#layout').waitFor()
  const desk = appFrame(page)
  await desk.locator('#input').waitFor()
  await desk.locator('#openMemory').waitFor({ state: 'visible' })

  // 1. Open Memory Dialog and record baseline geometry (must never jump across any state!)
  await desk.locator('#openMemory').click()
  const dlg = desk.locator('#memoryDialog[open]')
  await dlg.waitFor({ state: 'visible' })
  const baseBox = await dlg.boundingBox()
  assert.ok(baseBox && baseBox.width >= 680 && baseBox.height >= 540, `unexpected dialog size: ${JSON.stringify(baseBox)}`)
  await assertNoNativeControlsOrOverflow(dlg, 'initial empty active tab')
  if (extraShotsDir) await page.screenshot({ path: join(extraShotsDir, '01-empty-active.png') })

  // Open New Memory panel and test custom combobox (popup inside viewport + Escape closes popup only)
  await dlg.locator('#memAddToggle').click()
  await dlg.locator('#memAddPanel').waitFor({ state: 'visible' })
  await assertDialogStable(dlg, baseBox, 'add panel open')
  await assertNoNativeControlsOrOverflow(dlg, 'add panel open')

  await dlg.locator('#memAddCategory').click()
  const popup = dlg.locator('.memSelectPopup:popover-open')
  await popup.waitFor({ state: 'visible' })
  const popCheck = await popup.evaluate(el => {
    const r = el.getBoundingClientRect()
    return r.left >= 0 && r.top >= 0 && r.right <= window.innerWidth && r.bottom <= window.innerHeight
  })
  assert.equal(popCheck, true, 'custom select popup must stay within viewport')
  if (extraShotsDir) await page.screenshot({ path: join(extraShotsDir, '02-add-form-dropdown.png') })

  await page.keyboard.press('Escape')
  await popup.waitFor({ state: 'hidden' })
  assert.equal(await dlg.isVisible(), true, 'Escape on open combobox must not close #memoryDialog')

  // Tab leaves an open list from its trigger, not from the removed popup
  await dlg.locator('#memAddCategory').click()
  await popup.waitFor({ state: 'visible' })
  await page.keyboard.press('Tab')
  await popup.waitFor({ state: 'hidden' })
  assert.equal(await focusedId(dlg), 'memAddScope', 'Tab from an open list must move to the next field')

  // A press outside the dialog first dismisses the list, even when held, and only the next one closes the dialog
  await dlg.locator('#memAddCategory').click()
  await popup.waitFor({ state: 'visible' })
  await page.mouse.move(baseBox.x + baseBox.width / 2, baseBox.y - 12)
  await page.mouse.down()
  await page.waitForTimeout(500)
  await page.mouse.up()
  await popup.waitFor({ state: 'hidden' })
  assert.equal(await dlg.isVisible(), true, 'Dismissing the list must not close #memoryDialog')

  // Add pinned preference
  await dlg.locator('#memAddContent').fill('汇报风格：先给三行结论，再列行动项清单')
  await pickMemSelect(dlg, '#memAddCategory', 'preference')
  await dlg.locator('#memAddPinSwitch').click()
  await dlg.locator('#memAddSubmit').click()
  await dlg.locator('.memRow', { hasText: '先给三行结论' }).waitFor()
  await dlg.locator('#memStatusLine', { hasText: '已保存这条个人记忆' }).waitFor()
  assert.match(await dlg.locator('.memQuotaNums').textContent(), /[1-9]\d* \/ 2048 B/)
  await assertDialogStable(dlg, baseBox, 'after saving first memory with status strip')

  // Add two identical context memories to exercise consolidation & 30-day archive restore
  for (let i = 0; i < 2; i++) {
    await dlg.locator('#memAddToggle').click()
    await dlg.locator('#memAddContent').fill('例会固定在每周三下午两点进行')
    await pickMemSelect(dlg, '#memAddCategory', 'context')
    await dlg.locator('#memAddSubmit').click()
    await dlg.locator('#memAddContent').waitFor({ state: 'hidden' })
    await dlg.locator('.memRow', { hasText: '例会固定在每周三下午两点进行' }).nth(i).waitFor()
    await dlg.locator('#memStatusLine', { hasText: '已保存这条个人记忆' }).waitFor()
  }
  await assertDialogStable(dlg, baseBox, 'after adding 3 memories')
  await assertNoNativeControlsOrOverflow(dlg, '3 active memories')

  // Capture Light theme screenshot of Memory Dialog
  await page.screenshot({ path: join(output, 'memory-desktop-light.png'), animations: 'disabled' })

  // Verify search filtering -> 0 matches does not collapse dialog height, and custom clear works
  await dlg.locator('#memSearchInput').fill('绝对不会命中的关键词')
  await dlg.locator('.memEmptyState', { hasText: '没有匹配的记忆' }).waitFor()
  await assertDialogStable(dlg, baseBox, 'search with 0 matches')
  await dlg.locator('.memSearchClear').click()
  await dlg.locator('.memRow', { hasText: '先给三行结论' }).waitFor()
  await assertDialogStable(dlg, baseBox, 'after clearing search')

  // Verify inline edit uses custom controls and keeps dialog size steady
  const firstRow = dlg.locator('.memRow', { hasText: '先给三行结论' })
  await firstRow.getByRole('button', { name: '编辑' }).click()
  await dlg.locator('.memInlineForm').waitFor({ state: 'visible' })
  assert.equal(await dlg.locator('.memInlineForm textarea').evaluate(el => el === document.activeElement), true, 'editing must focus the form')
  await assertNoNativeControlsOrOverflow(dlg, 'inline edit form')
  await assertDialogStable(dlg, baseBox, 'inline edit form open')
  await dlg.locator('.memInlineForm').getByRole('button', { name: '取消' }).click()

  // Verify keyboard tab navigation (ArrowRight -> 待确认建议) and empty tab keeps exact same dialog size
  await dlg.locator('#memTab-active').focus()
  await page.keyboard.press('ArrowRight')
  assert.equal(await dlg.locator('#memTab-candidates').getAttribute('aria-selected'), 'true')
  await dlg.locator('.memEmptyState', { hasText: '没有待确认的建议' }).waitFor()
  await assertDialogStable(dlg, baseBox, 'empty candidates tab')
  if (extraShotsDir) await page.screenshot({ path: join(extraShotsDir, '03-empty-candidates.png') })
  await dlg.locator('#memTab-active').click()

  // 2. Run consolidation -> deduplicates the 2 identical entries into 1 active + 1 soft-archived batch
  await dlg.locator('#memConsolidateBtn').click()
  await dlg.locator('#memStatusLine', { hasText: /去重软归档 1 条/ }).waitFor()
  await assertDialogStable(dlg, baseBox, 'after consolidation')
  await dlg.locator('#memTab-archived').click()
  await dlg.locator('.memRow', { hasText: '整理批次' }).waitFor()
  await assertDialogStable(dlg, baseBox, 'archived tab with batch')
  if (extraShotsDir) await page.screenshot({ path: join(extraShotsDir, '04-archived-batch.png') })
  await dlg.locator('.memRow button', { hasText: '一键还原批次' }).click()
  await dlg.locator('#memStatusLine', { hasText: /已原子还原批次/ }).waitFor()
  await assertDialogStable(dlg, baseBox, 'archived tab empty after restore')

  // 3. Switch back to Active tab & test inline Markdown + JSON export inside dialog
  await dlg.locator('#memTab-active').click()
  await dlg.locator('#memExportBtn').click()
  await dlg.locator('#memExportPanel .memExportPre', { hasText: '先给三行结论' }).waitFor()
  await assertDialogStable(dlg, baseBox, 'export markdown view')
  if (extraShotsDir) await page.screenshot({ path: join(extraShotsDir, '05-export-view.png') })
  await dlg.locator('#memExportPanel button', { hasText: 'JSON' }).click()
  await dlg.locator('#memExportPanel .memExportPre', { hasText: '"memories"' }).waitFor()
  await assertDialogStable(dlg, baseBox, 'export json view')
  // No tab is selected here, yet the tab list keeps one keyboard stop
  assert.equal(await dlg.locator('#memTab-active').getAttribute('aria-selected'), 'false')
  assert.equal(await dlg.locator('#memDlgTabs [role=tab][tabindex="0"]').count(), 1, 'export view must keep a tab stop')
  await dlg.locator('#memExportPanel button', { hasText: '收起' }).click()
  await assertDialogStable(dlg, baseBox, 'after closing export view')

  // Acting on a row far down the list keeps the scroll position, though the scroller is rebuilt
  for (let i = 0; i < 6; i++) {
    await dlg.locator('#memAddToggle').click()
    await dlg.locator('#memAddContent').fill(`滚动用例第 ${i} 条：列表要长到需要滚动`)
    await dlg.locator('#memAddSubmit').click()
    await dlg.locator('#memAddContent').waitFor({ state: 'hidden' })
  }
  const scroller = dlg.locator('#memActiveScroll')
  const before = await scroller.evaluate(el => { el.scrollTop = 160; return el.scrollTop })
  assert.ok(before > 100, `list must scroll, got ${before}`)
  await dlg.locator('#memStatusClose').click()
  await dlg.locator('#memAutoSwitch').click()
  await dlg.locator('#memStatusLine', { hasText: '已关闭自动记住' }).waitFor()
  assert.ok(Math.abs(await scroller.evaluate(el => el.scrollTop) - before) <= 1, 'refreshing the list must keep its scroll position')
  assert.equal(await focusedId(dlg), 'memAutoSwitch', 'the rebuilt switch keeps the keyboard focus')
  await dlg.locator('#memAutoSwitch').click()
  await dlg.locator('#memStatusLine', { hasText: '已开启自动记住' }).waitFor()

  // A failed settings write leaves the switch at the saved value and is reported inside the dialog
  await page.route('**/*', route => route.request().postData()?.includes('autoSaveEnabled')
    ? route.fulfill({ status: 500, contentType: 'application/json', body: '{}' }) : route.continue())
  await dlg.locator('#memAutoSwitch').click()
  await dlg.locator('#memStatusLine.error').waitFor()
  assert.equal(await desk.locator('#banner').isVisible(), false, 'the error must not land behind the dialog')
  await dlg.locator('#memAutoSwitch[aria-checked="true"]').waitFor()
  await page.unroute('**/*')
  await dlg.locator('#memAutoSwitch').click()
  await dlg.locator('#memStatusLine', { hasText: '已关闭自动记住' }).waitFor()
  await dlg.locator('#memAutoSwitch').click()
  await dlg.locator('#memStatusLine', { hasText: '已开启自动记住' }).waitFor()

  // 4. Close Memory Dialog, switch to Dark theme, reopen Memory Dialog & capture Dark theme screenshot
  await dlg.locator('#closeMemoryDialog').click()
  await dlg.waitFor({ state: 'hidden' })

  await page.locator('#arrange').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator('#themeDark').click()

  // Also verify Provider EgressTrustLevel selector in Model Centre (add Ollama local provider and inspect edit sheet)
  await page.locator('#settingsTab-providers').click()
  const mc = page.locator('#settingsPage .modelCentre.embedded')
  await mc.waitFor()
  await mc.getByRole('button', { name: '添加提供方' }).first().click()
  const addSheet = page.locator('dialog.uiDialog[open]').last()
  await addSheet.getByRole('button', { name: '没找到？添加自定义' }).click()
  await addSheet.getByLabel('显示名称').fill('本机回环')
  await addSheet.getByLabel('服务地址').fill('http://127.0.0.1:11434/v1')
  await addSheet.getByRole('button', { name: '添加', exact: true }).click()
  await addSheet.waitFor({ state: 'hidden' })
  await mc.locator('.mcTrustTag', { hasText: '本机/内网' }).waitFor()
  await mc.getByRole('button', { name: '编辑连接' }).click()
  const editSheet = page.locator('dialog.uiDialog[open]').last()
  await editSheet.getByRole('combobox', { name: /^出域信任级别：/ }).waitFor()
  await editSheet.getByRole('button', { name: '取消', exact: true }).click()

  // Exit settings back to workbench in Dark theme
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })

  await desk.locator('#openMemory').click()
  await dlg.waitFor({ state: 'visible' })
  await assertDialogStable(dlg, baseBox, 'dark theme reopened')
  await assertNoNativeControlsOrOverflow(dlg, 'dark theme active memories')
  await page.screenshot({ path: join(output, 'memory-desktop-dark.png'), animations: 'disabled' })

  // Verify narrow/compact viewport layout stability & zero horizontal overflow
  await page.setViewportSize({ width: 520, height: 680 })
  await dlg.locator('#memTab-active').waitFor({ state: 'visible' })
  const narrowBox = await dlg.boundingBox()
  await assertNoNativeControlsOrOverflow(dlg, 'narrow viewport active tab')
  if (extraShotsDir) await page.screenshot({ path: join(extraShotsDir, '06-dark-narrow.png') })
  await dlg.locator('#memTab-candidates').click()
  await assertDialogStable(dlg, narrowBox, 'narrow viewport candidates tab')
  await dlg.locator('#closeMemoryDialog').click()
  await page.setViewportSize({ width: 1240, height: 820 })

  // 5. Verify Incognito session creation from #more menu
  await desk.locator('#more').click()
  await desk.locator('#menu:popover-open button', { hasText: '新建无痕会话（零记忆）' }).click()
  await desk.locator('#incognitoBadge').waitFor({ state: 'visible' })
  assert.equal(await desk.locator('#incognitoBadge').textContent(), '无痕会话 · 零记忆')

  assert.deepEqual(pageErrors, [], 'No page errors expected')
})
