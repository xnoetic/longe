// S-13 / R-5. Run the real desktop settings surface in an isolated profile. Never unlock the device keychain.
import assert from 'node:assert/strict'
import { test } from 'node:test'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

const output = join(root, 'artifacts/verification')
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', '/Applications/Chromium.app/Contents/MacOS/Chromium',
  '/usr/bin/google-chrome', '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(p => p && existsSync(p))

test('S-13 search settings require explicit configuration and never unlock credentials on open', { timeout: 180000 }, async t => {
  assert.ok(chrome, 'System Chrome or Chromium required')
  mkdirSync(output, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-s13-web-'))
  const env = { ...process.env, LONGE_DEV_HOME: join(dir, 'profile'), LONGE_TEST_FILE: join(dir, 'entry'), PATH: dir + ':' + process.env.PATH }
  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result
  let browser, host
  t.after(async () => {
    try { await browser?.close() }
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
  const page = await browser.newPage({ viewport: { width: 1024, height: 768 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  const errors = []
  page.on('pageerror', err => errors.push(err.message))
  await page.goto(url.href)
  await page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe').locator('#input').waitFor()
  await page.locator('#arrange').click()
  await page.locator('#settingsTab-web').click()
  await page.locator('#webEndpoint').waitFor()
  assert.equal(await page.locator('#webCredential').getAttribute('type'), 'password')
  assert.equal(await page.locator('#webCredential').inputValue(), '')
  assert.ok(await page.locator('#webSave').isDisabled())
  await page.screenshot({ path: join(output, 'web-search-light.png') })
  if (await page.locator('#webEndpoint').isEnabled()) {
    // The invalid endpoint is rejected before a secret can be saved to the device.
    await page.locator('#webEndpoint').fill('file:///not-a-web-endpoint')
    await page.locator('#webCredential').fill('synthetic-input')
    await page.locator('#webSave').click()
    await page.locator('.spWebSettings [role=status]').filter({ hasText: 'HTTPS' }).waitFor()
    assert.equal(await page.locator('#webCredential').inputValue(), '')
    assert.equal(await page.locator('#webClear').count(), 0)
  }
  await page.locator('#settingsTab-appearance').click()
  await page.locator('#themeDark').click()
  await page.locator('#settingsTab-web').click()
  await page.locator('#webEndpoint').waitFor()
  await page.setViewportSize({ width: 390, height: 844 })
  assert.ok(await page.locator('.spWebSettings').evaluate(el => el.scrollWidth <= el.clientWidth + 1))
  await page.screenshot({ path: join(output, 'web-search-dark.png') })
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  // Exercise the actual Host dialog component with a synthetic bridge, never a network provider.
  // The full admission / grant / egress path is exercised separately in WebTests on AgentDesk.
  for (const once of [true, false]) {
    if (!once) await page.setViewportSize({ width: 1024, height: 768 })
    await page.evaluate(async once => {
      const source = performance.getEntriesByType('resource').find(x => new URL(x.name).pathname.endsWith('/authority.js'))
      const { present } = await import(source.name)
      window.reviewResult = null
      void present({ owner: {}, session: 'session', task: 'job', view: 'review', pageName: '工作台',
        call: async (op, input) => {
          if (op === 'review') return {
            kind: 'action', web: true, once, tool: once ? 'web_fetch' : 'web_search',
            value: once ? 'https://docs.example.test/guide/' + 'x'.repeat(88) : '查询词 <script> 示例',
            service: 'https://search.example.test/api', decision: 'one'
          }
          if (op !== 'decide') throw new Error('Unexpected operation')
          window.reviewResult = input
          return { ok: true }
        } })
    }, once)
    const sheet = page.locator('dialog.ownerSheet[open]')
    await sheet.getByRole('heading', { name: '核对联网请求' }).waitFor()
    const allow = sheet.getByRole('button', { name: once ? '仅允许这一次' : '允许本会话联网' })
    await allow.waitFor()
    assert.equal(await sheet.getByText('完全访问并批准').count(), 0)
    assert.ok(await sheet.evaluate(el => el.scrollWidth <= el.clientWidth + 1))
    if (!once) assert.equal(await sheet.locator('pre').textContent(), '查询词 <script> 示例')
    await page.screenshot({ path: join(output, once ? 'web-review-once.png' : 'web-review-session.png') })
    await allow.click()
    await sheet.waitFor({ state: 'hidden' })
    assert.deepEqual(await page.evaluate(() => window.reviewResult),
      { session: 'session', task: 'job', decision: 'one', approve: true })
  }
  assert.deepEqual(errors, [])
})
