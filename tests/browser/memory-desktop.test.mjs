// M11 (#215), D-102. Desktop workbench Memory Management UI, Incognito session,
// Provider EgressTrustLevel picker, and Light/Dark visual verification.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

const output = join(root, 'artifacts/verification')
const chrome = [
  process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/Applications/Chromium.app/Contents/MacOS/Chromium',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'
].find(p => p && existsSync(p))

const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')

test('M11 #215 desktop memory management UI, consolidation/restore, incognito & provider egress trust (light + dark)', { timeout: 120000 }, async t => {
  assert.ok(chrome, 'System Chrome or Chromium required')
  mkdirSync(output, { recursive: true })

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

  // 1. Open Memory Dialog and add two duplicate memories + one pinned preference
  await desk.locator('#openMemory').click()
  const dlg = desk.locator('#memoryDialog[open]')
  await dlg.waitFor({ state: 'visible' })

  // Add pinned preference
  await dlg.locator('#memAddFold summary').click()
  await dlg.locator('#memAddContent').fill('汇报风格：先给三行结论，再列行动项清单')
  await dlg.locator('#memAddCategory').selectOption('preference')
  await dlg.locator('#memAddFold button[role="switch"]').click()
  await dlg.locator('#memAddSubmit').click()
  await dlg.locator('.memRow', { hasText: '先给三行结论' }).waitFor()
  await dlg.locator('#memStatusLine', { hasText: '已保存这条个人记忆' }).waitFor()
  assert.match(await dlg.locator('.memQuotaNums').textContent(), /[1-9]\d* \/ 2048 B/)

  // Add two identical context memories to exercise consolidation & 30-day archive restore
  for (let i = 0; i < 2; i++) {
    await dlg.locator('#memAddFold summary').click()
    await dlg.locator('#memAddContent').fill('例会固定在每周三下午两点进行')
    await dlg.locator('#memAddCategory').selectOption('context')
    await dlg.locator('#memAddSubmit').click()
    await dlg.locator('#memAddContent').waitFor({ state: 'hidden' })
    await dlg.locator('.memRow', { hasText: '例会固定在每周三下午两点进行' }).nth(i).waitFor()
    await dlg.locator('#memStatusLine', { hasText: '已保存这条个人记忆' }).waitFor()
  }

  // Capture Light theme screenshot of Memory Dialog
  await page.screenshot({ path: join(output, 'memory-desktop-light.png') })

  // 2. Run consolidation -> deduplicates the 2 identical entries into 1 active + 1 soft-archived batch
  await dlg.locator('#memConsolidateBtn').click()
  await dlg.locator('#memStatusLine', { hasText: /去重软归档 1 条/ }).waitFor()
  await dlg.locator('#memTab-archived').click()
  await dlg.locator('.memRow', { hasText: '整理批次' }).waitFor()
  await dlg.locator('.memRow button', { hasText: '一键还原批次' }).click()
  await dlg.locator('#memStatusLine', { hasText: /已原子还原批次/ }).waitFor()

  // 3. Switch back to Active tab & test inline Markdown + JSON export inside dialog
  await dlg.locator('#memTab-active').click()
  await dlg.locator('#memExportBtn').click()
  await dlg.locator('#memExportPanel .memExportPre', { hasText: '先给三行结论' }).waitFor()
  await dlg.locator('#memExportPanel button', { hasText: 'JSON' }).click()
  await dlg.locator('#memExportPanel .memExportPre', { hasText: '"memories"' }).waitFor()
  await dlg.locator('#memExportPanel button', { hasText: '收起' }).click()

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
  await page.screenshot({ path: join(output, 'memory-desktop-dark.png') })
  await dlg.locator('#closeMemoryDialog').click()

  // 5. Verify Incognito session creation from #more menu
  await desk.locator('#more').click()
  await desk.locator('#menu:popover-open button', { hasText: '新建无痕会话（零记忆）' }).click()
  await desk.locator('#incognitoBadge').waitFor({ state: 'visible' })
  assert.equal(await desk.locator('#incognitoBadge').textContent(), '无痕会话 · 零记忆')

  assert.deepEqual(pageErrors, [], 'No page errors expected')
})
