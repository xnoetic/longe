import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { launchShiyeHost, report, variant } from './shiye-host.mjs'

// D-145, Shiye S-33 / S-34 / R-25 / R-26 / A-78 / A-79 / A-80.
// Real Chromium E2E over the real Host, shell bridge, bundled worker-backed Shiye,
// global Agent cache persistence across reload, scoped Suban CSS, live fragment sanitization,
// Hans/Hant local switch, inline-note popup, split view, stale detection, and light/dark themes.

const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')

const trusted = (page, path, body) => page.evaluate(async ([p, b]) => {
  const res = await fetch(p, {
    method: b === undefined ? 'GET' : 'POST',
    credentials: 'omit',
    body: b === undefined ? undefined : JSON.stringify(b),
    headers: {
      'Content-Type': 'application/json',
      'X-Longe-Client': 'ui',
      Authorization: 'Bearer ' + sessionStorage.getItem('longe:session')
    }
  })
  const data = await res.json().catch(() => ({}))
  if (!res.ok) throw Object.assign(new Error(data.code || String(res.status)), { code: data.code, status: res.status })
  return data
}, [path, body])

async function press(page, target) {
  for (let i = 0; i < 100; i++) {
    await target.hover({ position: { x: 4 + i % 2, y: 4 } })
    if (await target.evaluate(el => el.matches(':hover'))) return target.click()
    await page.waitForTimeout(50)
  }
  assert.fail('The application frame never received the pointer')
}

test('D-145 / Shiye Suban one-click UI, global Agent cache persistence, Hans/Hant, popup, stale & light/dark' + variant, { timeout: 180000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-shiye-suban-e2e-'))
  const env = {
    ...process.env,
    TMPDIR: dir,
    LONGE_DEV_HOME: join(dir, 'profile'),
    LONGE_TEST_FILE: join(dir, 'entry'),
    LONGE_DEV_PREBUILT: '1',
    PATH: dir + ':' + process.env.PATH
  }
  writeFileSync(join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n', { mode: 0o700 })
  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result

  let browser, host
  const outside = [], errors = []
  let typesetRequests = 0

  t.after(async () => {
    try { await browser?.close() }
    finally {
      try { await host?.stop() }
      finally { rmSync(dir, { recursive: true, force: true }) }
    }
  })

  host = await launchShiyeHost(env, run)
  const { origin } = host

  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 860 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  ctx.setDefaultTimeout(15000)
  ctx.on('page', p => p.on('pageerror', e => errors.push(e.message)))
  await ctx.route('**/*', route => {
    const url = new URL(route.request().url())
    if (url.origin !== origin) {
      outside.push(route.request().url())
      return route.abort()
    }
    if (url.pathname === '/api/shiye/suban/typeset') typesetRequests++
    return route.continue()
  })

  const page = await ctx.newPage()
  await page.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await page.locator('#pack:not([hidden])').waitFor({ state: 'attached' })

  async function installBundle(bundle) {
    const preview = await trusted(page, '/api/preview', bundle)
    const change = {
      action: 'install',
      requestId: crypto.randomUUID().replaceAll('-', ''),
      digest: preview.digest,
      revision: preview.revision,
      generation: preview.generation
    }
    const trial = await trusted(page, '/api/trial', { key: preview.key, change, package: bundle, seal: preview.seal })
    const applied = await trusted(page, '/api/actions', {
      key: preview.key, change, package: bundle, seal: preview.seal, trial: { stamp: trial.stamp, ready: true }
    })
    assert.equal(applied.phase, 'applied')
    return preview.key
  }

  const cat = await trusted(page, '/api/catalogue')
  const shiyeEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.shiye')
  assert.ok(shiyeEntry, 'Catalogue must include bundled Shiye')
  const st0 = await trusted(page, '/api/state')
  if (!st0.applications.some(a => a.key === shiyeEntry.key)) await installBundle(shiyeEntry.bundle)
  const shiyeKey = shiyeEntry.key
  await page.reload()

  async function openShiye() {
    await page.locator('#pack:not([hidden])').waitFor({ state: 'attached' })
    if (!await page.locator('#list').isVisible().catch(() => false)) {
      const libBtn = page.locator('#library')
      if (await libBtn.isVisible().catch(() => false)) await libBtn.click()
    }
    await page.locator('#list').waitFor({ state: 'visible' })
    const card = page.locator(`#list article[data-key="${shiyeKey}"]`)
    await card.getByRole('button', { name: '打开', exact: true }).click()
    const f = appFrame(page)
    await f.locator('#subanCacheFoot').waitFor({ state: 'visible' })
    await f.locator('#status').getByText(/已保存|已就绪/).waitFor()
    return f
  }

  let shFrame = await openShiye()

  // Create a notebook & plain-text note (zero Agent calls on open/edit/save).
  await press(page, shFrame.locator('#newBookBtn'))
  await shFrame.locator('#newBookName').fill('读书随笔')
  await press(page, shFrame.locator('#confirmNewBook'))
  await shFrame.locator('#bookIdTag').waitFor({ state: 'visible' })
  const bookId = (await shFrame.locator('#bookIdTag').innerText()).trim()

  await press(page, shFrame.locator('#newNoteBtn'))
  await shFrame.locator('#noteTitle').fill('论笔记与素版排印')
  await shFrame.locator('#noteBody').fill('写完纯文本笔记后，只需一键即可交给所选 Agent 转为素版纸页，正文一字不改。')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#noteIdTag').getByText(/^nt_/).waitFor()
  await shFrame.locator('#status').getByText('已保存').waitFor()
  const noteId = (await shFrame.locator('#noteIdTag').innerText()).trim()

  // R-25: Opening & saving notes triggers ZERO typeset calls.
  assert.equal(typesetRequests, 0)

  // Switching to Suban view before typesetting shows the untypeset guidance card.
  await press(page, shFrame.locator('#viewSubanBtn'))
  await shFrame.locator('#untypesetCard').waitFor({ state: 'visible' })
  await shFrame.locator('#untypesetCard').getByText('这篇笔记还没有素版排版').waitFor()
  await press(page, shFrame.locator('#emptyBackRawBtn'))
  await shFrame.locator('#editorBody').waitFor({ state: 'visible' })

  // S-34 / R-26: Open Agent picker popover, toggle autoRunOnPick, verify real Host persistence across reload!
  await press(page, shFrame.locator('#typesetPickBtn'))
  await shFrame.locator('#agentPopover').waitFor({ state: 'visible' })
  await shFrame.locator('#agentPopover').getByText('上次使用（全局默认）').waitFor()
  assert.equal(await shFrame.locator('#autoRunOnPick').isChecked(), true)
  await shFrame.locator('#apSearch').fill('六辔')
  await shFrame.locator('#apBody').getByText('六辔 Agent').waitFor()
  await press(page, shFrame.locator('#apClearSearch'))
  const prefSaved = page.waitForResponse(r => r.url().endsWith('/api/shiye/suban/agent-preference') && r.status() === 200)
  await shFrame.locator('#autoRunOnPick').uncheck()
  await prefSaved
  await shFrame.locator('#agentBackdrop').click({ position: { x: 80, y: 80 } })
  await shFrame.locator('#agentPopover').waitFor({ state: 'hidden' })

  await page.reload()
  shFrame = await openShiye()
  await press(page, shFrame.locator('#typesetPickBtn'))
  await shFrame.locator('#agentPopover').waitFor({ state: 'visible' })
  assert.equal(await shFrame.locator('#autoRunOnPick').isChecked(), false, 'Global autoRunOnPick preference must persist across reload')
  await shFrame.locator('#agentBackdrop').click({ position: { x: 80, y: 80 } })
  await shFrame.locator('#agentPopover').waitFor({ state: 'hidden' })

  // Persist a real Suban HTML snapshot through the real Shiye worker bridge (matching SubanFragmentRenderer output + XSS canary)
  // and verify local read, sanitization, Hans/Hant switch, inline-note popup, reading controls, split view, and stale detection!
  const savedSuban = await shFrame.locator('body').evaluate(async (_, { bId, nId }) => {
    const noteReply = await window.Longe.worker('note', { bookId: bId, noteId: nId, from: 0 })
    if (!noteReply?.note) throw new Error('unexpected noteReply: ' + JSON.stringify(noteReply) + ' for ' + bId + '/' + nId)
    const noteDigest = noteReply.note.digest
    const subanPayload = JSON.stringify({
      noteDigest,
      agentId: 'claude',
      agentLabel: 'Claude Code',
      profile: 'ModernProse',
      profileLabel: '现代精排 · ModernProse',
      bodyClass: 'text modern',
      subanMarkdown: '# 论笔记与素版排印\n\n## 1.1 核心结论\n\n写完纯文本笔记后（无需手写标记），只需一键即可交给所选 Agent 转为素版纸页。\n\n### 思考与讨论\n\n如何在不打断写作节奏的前提下获得出版级阅读体验？',
      htmlHans: '<h2 class="sec-num"><span class="sec-no">1.1</span><span class="sec-sep"> </span><span class="sec-title">核心结论</span></h2><p data-at="0">写完纯文本笔记后<span class="inote" data-nid="n1" data-nlen="6"><span class="inote-raw">（无需手写标记）</span><button type="button" class="inote-pin" data-ui="1" aria-expanded="false" aria-label="展开原书夹注"></button></span>，只需一键即可交给所选 Agent 转为素版纸页。<script>window.__subanXss=1</script></p><section class="tb-band tb-think"><h3 class="tb-head"><span class="tb-tag">思考与讨论</span></h3><p data-at="40">如何在不打断写作节奏的前提下获得出版级阅读体验？</p></section><p data-at="70">此说有据<span class="fnref" data-fnid="fn1" data-fnlayer="footnote" data-tone="zhe"><span class="fnref-raw">[1]</span><button type="button" class="fnref-pin" data-ui="1" data-mark="1" aria-expanded="false" aria-label="查看注释 [1]"></button></span>。</p><div class="fn-section" data-fn-section="1" data-fn-count="1"><button type="button" class="fn-section-toggle" data-ui="1" aria-expanded="false" data-label="本篇注释 · 1 条"></button><div class="fn-section-body"><h2 id="p1">注释</h2><p data-at="80">[1] 文末注释正文。</p></div></div>',
      htmlHant: '<h2 class="sec-num"><span class="sec-no">1.1</span><span class="sec-sep"> </span><span class="sec-title">核心結論</span></h2><p data-at="0">寫完純文字筆記後<span class="inote" data-nid="n1" data-nlen="6"><span class="inote-raw">（無需手寫標記）</span><button type="button" class="inote-pin" data-ui="1" aria-expanded="false" aria-label="展開原書夾注"></button></span>，只需一鍵即可交給所選 Agent 轉為素版紙頁。</p><section class="tb-band tb-think"><h3 class="tb-head"><span class="tb-tag">思考與討論</span></h3><p data-at="40">如何在不打斷寫作節奏的前提下獲得出版級閱讀體驗？</p></section>',
      sourceChars: 34,
      renderedChars: 34,
      exactTextPreserved: false,
      features: ['层级标题', '五色栏目带', '双行/圆点夹注'],
      typesetAt: '2027-01-02T08:00:00.000Z'
    })
    return window.Longe.worker('saveNoteSuban', {
      bookId: bId, noteId: nId, chunk: subanPayload, offset: 0, total: subanPayload.length, commit: true
    })
  }, { bId: bookId, nId: noteId })
  assert.equal(savedSuban.ok, true)
  assert.equal(savedSuban.stale, false)

  // Reload to verify opening a typeset note loads from local worker with ZERO Agent calls!
  await page.reload()
  shFrame = await openShiye()
  await shFrame.locator(`#noteList [data-note-id="${noteId}"] .notePill.ready`).getByText('素版').waitFor()
  await press(page, shFrame.locator('#viewSubanBtn'))
  await shFrame.locator('#subanPaper').waitFor({ state: 'visible' })
  assert.equal(typesetRequests, 0)

  // Verify real Suban structure & strict sanitization (zero <script>, __subanXss undefined).
  const checkPaper = await shFrame.locator('#subanPaper').evaluate(el => ({
    hasBand: Boolean(el.querySelector('section.tb-band.tb-think')),
    hasSecNum: Boolean(el.querySelector('h2.sec-num .sec-no')),
    hasPin: Boolean(el.querySelector('button.inote-pin')),
    pinDisabled: el.querySelector('button.inote-pin')?.hasAttribute('disabled'),
    scripts: el.querySelectorAll('script').length,
    xss: window.__subanXss
  }))
  assert.equal(checkPaper.hasBand, true)
  assert.equal(checkPaper.hasSecNum, true)
  assert.equal(checkPaper.hasPin, true)
  assert.equal(checkPaper.pinDisabled, false)
  assert.equal(checkPaper.scripts, 0)
  assert.equal(checkPaper.xss, undefined)

  // Click .inote-pin -> opens local #inotePopup with exact note text!
  await press(page, shFrame.locator('#subanPaper button.inote-pin'))
  await shFrame.locator('#inotePopup').waitFor({ state: 'visible' })
  await shFrame.locator('#inotePopupBody').getByText('无需手写标记').waitFor()
  await press(page, shFrame.locator('#inotePopupClose'))
  await shFrame.locator('#inotePopup').waitFor({ state: 'hidden' })

  // 注释正文在文末的注释区，圆点弹窗要能取到它（postmortem 462）。
  await press(page, shFrame.locator('#subanPaper button.fnref-pin'))
  await shFrame.locator('#inotePopupBody').getByText('文末注释正文。', { exact: true }).waitFor()
  await press(page, shFrame.locator('#inotePopupClose'))
  await shFrame.locator('#inotePopup').waitFor({ state: 'hidden' })
  // 与原文不一致时不得显示为一致。
  await shFrame.getByText('与原文有出入').first().waitFor({ state: 'visible' })
  assert.equal(await shFrame.getByText('与原文一致', { exact: true }).count(), 0)

  // Switch 简 -> 繁 locally from worker (zero Agent calls!).
  await press(page, shFrame.locator('#scriptHantBtn'))
  await shFrame.locator('#subanPaper').getByText('核心結論').waitFor()
  assert.equal(typesetRequests, 0)
  await press(page, shFrame.locator('#scriptHansBtn'))
  await shFrame.locator('#subanPaper').getByText('核心结论').waitFor()

  // Toggle reading controls & open receipt drawer -> inspect markdown.
  await press(page, shFrame.locator('#palMonoBtn'))
  assert.equal(await shFrame.locator('#subanStage').getAttribute('data-palette'), 'mono')
  await press(page, shFrame.locator('#palFiveBtn'))
  await press(page, shFrame.locator('#receiptToggleBtn'))
  await shFrame.locator('#subanReceiptDrawer').waitFor({ state: 'visible' })
  await press(page, shFrame.locator('#subanReceiptDrawer').getByRole('button', { name: '查看素版中间稿' }))
  await shFrame.locator('#subanReceiptDrawer .rdMarkdownBox').getByText('## 1.1 核心结论').waitFor()
  await press(page, shFrame.locator('#receiptToggleBtn'))

  // Capture light-mode screenshot of real Suban paper inside Shiye!
  await page.screenshot({ path: join(report, 'shiye-suban-light.png') })

  // Switch to split view & edit 1 char -> stale indicator appears immediately!
  await press(page, shFrame.locator('#viewSplitBtn'))
  await shFrame.locator('#editorBody').waitFor({ state: 'visible' })
  await shFrame.locator('#subanStage').waitFor({ state: 'visible' })
  await shFrame.locator('#noteBody').evaluate(ta => {
    ta.value += '新增一字。'
    ta.dispatchEvent(new Event('input', { bubbles: true }))
  })
  await shFrame.locator('#sbStaleBadge').waitFor({ state: 'visible' })
  await shFrame.locator(`#noteList [data-note-id="${noteId}"] .notePill.stale`).getByText('原文已改').waitFor()

  // Switch to dark theme (青墨·铜镜) and capture dark-mode screenshot of split view!
  await page.locator('#arrange').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator('#themeDark').click()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  await page.waitForTimeout(200)
  await page.screenshot({ path: join(report, 'shiye-suban-dark.png') })

  assert.deepEqual(outside, [], 'Shiye Suban view must make ZERO external network requests')
  assert.deepEqual(errors, [], 'Page must have ZERO uncaught script errors')
})
