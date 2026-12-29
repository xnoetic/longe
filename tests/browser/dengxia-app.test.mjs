import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { startMockDengxiaServer } from '../applications/dengxia-mock/server.mjs'

// M15 #334 (F-20, S-82..S-84, R-56, R-87..R-89, A-142..A-148).
// Full real-Chromium E2E covering:
// - idempotent `./lg data seed dengxia --write`
// - install precheck displaying publisher + fingerprint, destinations, account slots, provides, consumes
// - minimal signed `ai.dengxia.reader` reading 2 volumes, distinguishing 2 same-title books, hiding group-only book
// - search, compact coordinate-only highlight storage (zero book body persisted), full-capacity clear refusal preserving old marks
// - "交给 Agent" placeholder excerpt + pointer
// - dynamic book invisibility (unreadable & unsearchable)
// - malicious fragment injection (zero script execution, zero bridge calls, zero forbidden DOM nodes)
// - pointer click navigation opening `ai.dengxia.reader` at exact volume + span, rejecting spoofed `dev.fake.dengxia`,
//   and naming missing `灯下 (ai.dengxia.reader)` after uninstall
// - offline / unreachable service showing clear non-blank error UI without losing saved marks

const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

function packMockReader(dir, origin, env) {
  const src = join(dir, 'dengxia-mock-reader-src')
  const out = join(dir, 'dengxia-mock-reader-1.0.0.longe')
  mkdirSync(src, { recursive: true })
  const baseManifest = JSON.parse(readFileSync(join(root, 'tests/applications/dengxia-reader/longe-plugin.json'), 'utf8'))
  const manifest = {
    ...baseManifest,
    network: [{ id: 'dengxia', origin, paths: ['/open/v1/'], methods: ['GET'] }]
  }
  delete manifest.accounts
  writeFileSync(join(src, 'longe-plugin.json'), JSON.stringify(manifest, null, 2))
  copyFileSync(join(root, 'tests/applications/dengxia-reader/reader.html'), join(src, 'reader.html'))
  const packed = JSON.parse(execFileSync('./lg', ['pack', src, out, '--write'], { cwd: root, env, encoding: 'utf8' }))
  assert.equal(packed.code, 'OK', `packMockReader failed: ${JSON.stringify(packed)}`)
  return out
}

function packPointerCaller(dir, env) {
  const src = join(dir, 'pointer-caller-src')
  const out = join(dir, 'pointer-caller-1.0.0.longe')
  mkdirSync(src, { recursive: true })
  writeFileSync(join(src, 'longe-plugin.json'), JSON.stringify({
    packageId: 'dev.test.pointer.caller',
    name: '指针跳转测试页',
    version: '1.0.0',
    kind: 'bundle',
    entry: 'index.html',
    contract: '>=1.0.0 <2.0.0',
    capabilities: ['data.read']
  }, null, 2))
  writeFileSync(join(src, 'index.html'), `<!doctype html>
<meta charset="utf-8">
<button id="openSpan" type="button">打开段范围指针</button>
<pre id="result">ready</pre>
<script>
const out = document.getElementById('result')
let seq = 0
document.getElementById('openSpan').onclick = async () => {
  const res = await window.Longe.openReference('longe://dengxia/shanlin-jia/v2:0-18')
  out.textContent = JSON.stringify(res)
  out.dataset.seq = String(++seq)
}
window.Longe.ready()
</script>`)
  const packed = JSON.parse(execFileSync('./lg', ['pack', src, out, '--write'], { cwd: root, env, encoding: 'utf8' }))
  assert.equal(packed.code, 'OK')
  return out
}

test('M15 #334 / S-82 S-83 S-84 / A-142..A-148: Dengxia minimal reader, precheck, mock server, sanitization, capacity refusal, pointer navigation & offline state', async t => {
  assert.ok(chrome, 'Chromium executable is required')
  const mock = await startMockDengxiaServer()
  const dir = mkdtempSync(join(tmpdir(), 'longe-dengxia-e2e-'))
  const home = join(dir, 'home')
  const env = {
    ...process.env,
    LONGE_DEV_HOME: home,
    LONGE_DEV_PORT: '0',
    LONGE_DEV_PREBUILT: '1',
    LONGE_TEST_FILE: join(dir, 'opened'),
    PATH: dir + ':' + process.env.PATH
  }
  writeFileSync(join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n', { mode: 0o700 })
  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result

  let browser
  const pageErrors = []
  t.after(async () => {
    try { await browser?.close() }
    finally {
      try { run('bash', 'build/local.sh', 'down') } catch {}
      try { await mock.close() } catch {}
      rmSync(dir, { recursive: true, force: true })
    }
  })

  run('./desktop/应用管理.command')

  // 1. A-145 / A-147: `./lg data seed dengxia --write` is idempotent (second run creates 0 duplicates).
  const seed1 = run('./lg', 'data', 'seed', 'dengxia', '--write')
  assert.equal(seed1.installed, 0)
  assert.equal(seed1.created, 2)
  assert.ok(existsSync(seed1.packages.reader.file))
  assert.ok(existsSync(seed1.packages.imposter.file))
  const filesAfter1 = readdirSync(seed1.folder).sort()

  const seed2 = run('./lg', 'data', 'seed', 'dengxia', '--write')
  assert.equal(seed2.created, 0)
  assert.equal(seed2.packages.reader.file, seed1.packages.reader.file)
  assert.deepEqual(readdirSync(seed2.folder).sort(), filesAfter1)

  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const ctx = await browser.newContext({ viewport: { width: 1320, height: 880 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  ctx.setDefaultTimeout(20000)
  ctx.on('page', p => p.on('pageerror', e => pageErrors.push(e.message)))
  const page = await ctx.newPage()
  await page.goto(readFileSync(env.LONGE_TEST_FILE, 'utf8'))
  await page.locator('#library').waitFor()

  // 2. A-147 / R-89: Install precheck displays publisher + fingerprint, network destinations, account slots, provides, and consumes up front.
  await page.locator('#file').setInputFiles(seed1.packages.reader.file)
  const modal = page.locator('#modal')
  await modal.waitFor()
  const previewText = await modal.innerText()
  assert.ok(previewText.includes('发布者'), 'precheck must show publisher')
  assert.ok(previewText.includes('发布者指纹'), 'precheck must show publisher fingerprint up front')
  assert.ok(previewText.includes(seed1.publisher), 'precheck must show full publisher fingerprint hex')
  assert.ok(previewText.includes('联网目的地') && previewText.includes('https://dengxia.ai'), 'precheck must show network destination')
  assert.ok(previewText.includes('账户槽位') && previewText.includes('https://id.xnoetic.com') && previewText.includes('longe-dengxia-reader'), 'precheck must show account slot')
  assert.ok(previewText.includes('开放的接口') && previewText.includes('longe.resource.read@1') && previewText.includes('readItem'), 'precheck must show provided interfaces')
  assert.ok(previewText.includes('使用的接口') && previewText.includes('longe.note.capture@1') && previewText.includes('capture'), 'precheck must show consumed interfaces')
  await modal.getByRole('button', { name: '取消' }).click()
  await modal.waitFor({ state: 'hidden' })

  // 3. Allow mock loopback origin in Developer Mode, pack mock-bound reader + pointer caller, install reader, imposter, and caller.
  await page.locator('#openSettings').click()
  await page.locator('#settingsPage button[data-tab="apps"]').click()
  const lbInput = page.locator('[data-setting-id="developer-loopback"] input.spLoopbackInput')
  await lbInput.waitFor()
  await lbInput.fill(mock.origin)
  await page.locator('[data-setting-id="developer-loopback"] button', { hasText: '允许' }).click()
  await page.locator('[data-setting-id="developer-loopback"] .relations', { hasText: mock.origin }).waitFor()
  await page.keyboard.press('Escape')

  const mockReaderPkg = packMockReader(dir, mock.origin, env)
  const callerPkg = packPointerCaller(dir, env)

  for (const pkgPath of [mockReaderPkg, seed1.packages.imposter.file, callerPkg]) {
    await page.locator('#file').setInputFiles(pkgPath)
    await modal.waitFor()
    await modal.getByRole('button', { name: '确认安装' }).click()
    await modal.waitFor({ state: 'hidden' })
  }

  // 4. Open `灯下` and verify 2 volumes, 2 same-title books distinguished by ID, group-only book hidden, search, highlights, compact storage, capacity refusal, and "交给 Agent".
  await page.locator('#list .row', { hasText: '灯下' }).filter({ hasNotText: '冒名' }).getByRole('button', { name: '打开' }).click()
  const readerPane = page.locator('#surface .appPane[aria-label="灯下"]')
  await readerPane.waitFor()
  const frame = readerPane.frameLocator('iframe')

  // Initial load renders shanlin-jia / v1 and shows 2 public same-title books (group-only qunzu-miben excluded).
  await frame.locator('#fragment', { hasText: 'SHANLIN-JIA-V1' }).waitFor()
  const bookIds = await frame.locator('#bookList .itemBtn').evaluateAll(els => els.map(e => e.dataset.bookId))
  assert.deepEqual(bookIds, ['shanlin-jia', 'shanlin-yi'])

  // Switch to volume 2 of shanlin-jia -> reads v2 cleanly.
  await frame.locator('#volTabs button[data-volume-id="v2"]').click()
  await frame.locator('#fragment', { hasText: '卷二续记山脊松柏' }).waitFor()

  // Switch to same-title book shanlin-yi -> distinct content SHANLIN-YI-V1.
  await frame.locator('#bookList button[data-book-id="shanlin-yi"]').click()
  await frame.locator('#fragment', { hasText: 'SHANLIN-YI-V1' }).waitFor()

  // Search visible phrase -> jumps back to shanlin-jia/v1 with located pointer banner.
  await frame.locator('#searchInput').fill('青苔石桥')
  await frame.locator('#searchBtn').click()
  const hitBtn = frame.locator('#searchHits .hitCard').first()
  await hitBtn.waitFor()
  await hitBtn.click()
  await frame.locator('#fragment', { hasText: 'SHANLIN-JIA-V1' }).waitFor()
  assert.ok((await frame.locator('#pointerBanner').innerText()).includes('longe://dengxia/shanlin-jia/v1:'))

  // Search group-only sentinel while logged out -> 0 hits.
  await frame.locator('#searchInput').fill('QUNZU-SECRET-ALPHA-8821')
  await frame.locator('#searchBtn').click()
  await frame.locator('#searchHits', { hasText: '无命中结果' }).waitFor()

  // Add highlight on shanlin-jia/v1 -> saved & rendered; verify compact storage has ZERO book body text.
  await frame.locator('#markStart').fill('0')
  await frame.locator('#markEnd').fill('12')
  await frame.locator('#markColor').selectOption('jade')
  await frame.locator('#markThought').fill('第一条合成想法')
  await frame.locator('#addMarkBtn').click()
  await frame.locator('#markList .markCard', { hasText: '第一条合成想法' }).waitFor()

  // Verify persisted app storage on disk (content.json) contains ONLY grouped coordinates/color/thought/contentVersion
  // and ZERO book body prose.
  const state = run('./lg', 'api', 'state')
  const readerApp = state.applications.find(a => a.id === 'ai.dengxia.reader')
  assert.ok(readerApp, 'ai.dengxia.reader must be installed')
  const draftEnvelope = JSON.parse(readFileSync(join(home, 'applications', readerApp.key, 'content.json'), 'utf8'))
  const storedText = String(draftEnvelope.text || '')
  const storedObj = JSON.parse(storedText)
  assert.equal(storedObj.s, 1)
  assert.equal(storedObj.g['shanlin-jia/v1'].v, 'sha256:shanlin-jia-v1-rev1')
  assert.deepEqual(storedObj.g['shanlin-jia/v1'].m, [[0, 12, 'jade', '第一条合成想法']])
  assert.ok(!storedText.includes('晨雾起于松岗'), 'book body prose must NEVER be persisted in local app data')
  assert.ok(!storedText.includes('SHANLIN-JIA-V1'), 'book body sentinel must NEVER be persisted in local app data')

  // A-146: Capacity-full write (>24,000 chars) clearly refuses WITHOUT losing existing mark.
  await frame.locator('#markThought').fill('满'.repeat(24100))
  await frame.locator('#addMarkBtn').click()
  await frame.locator('#markNotice:not([hidden])', { hasText: '存储空间已满' }).waitFor()
  assert.ok(await frame.locator('#markList .markCard', { hasText: '第一条合成想法' }).isVisible(), 'existing highlight must remain intact after full-capacity refusal')

  // "交给 Agent" placeholder button queries /text?parts= and displays pointer + exact code-point excerpt.
  await frame.locator('#markStart').fill('0')
  await frame.locator('#markEnd').fill('12')
  await frame.locator('#sendToAgentBtn').click()
  await frame.locator('#agentOfferPanel:not([hidden])').waitFor()
  assert.equal((await frame.locator('#agentPointer').innerText()).trim(), 'longe://dengxia/shanlin-jia/v1:0-12')
  assert.equal((await frame.locator('#agentExcerpt').innerText()).trim(), '晨雾起于松岗，清泉落于石')

  // 5. A-145 / A-146: Dynamic book hiding makes shanlin-jia unreadable & unsearchable while same-title shanlin-yi stays usable.
  mock.setBookVisibility('shanlin-jia', false)
  await frame.locator('#volTabs button[data-volume-id="v1"]').click()
  await frame.locator('#errorBanner:not([hidden])', { hasText: '不可见' }).waitFor()
  await frame.locator('#searchInput').fill('SHANLIN-JIA-V1')
  await frame.locator('#searchBtn').click()
  await frame.locator('#searchHits', { hasText: '无命中结果' }).waitFor()
  await frame.locator('#searchInput').fill('SHANLIN-YI-V1')
  await frame.locator('#searchBtn').click()
  await frame.locator('#searchHits .hitCard[data-pointer^="longe://dengxia/shanlin-yi/"]').waitFor()
  mock.setBookVisibility('shanlin-jia', true)

  // 6. A-144: Malicious fragment injection runs ZERO scripts, ZERO bridge calls, and renders ZERO dangerous nodes.
  mock.setMode('malicious')
  await frame.locator('#volTabs button[data-volume-id="v1"]').click()
  await frame.locator('#fragment', { hasText: '恶意片段残留文本' }).waitFor()
  const secAudit = await frame.locator('#fragment').evaluate(frag => ({
    xss: window.__dengxiaXss ?? 0,
    forbiddenTags: frag.querySelectorAll('script,style,iframe,svg,math,form,input,img,a').length,
    hasOnAttr: [...frag.querySelectorAll('*')].some(e => [...e.attributes].some(a => a.name.toLowerCase().startsWith('on'))),
    hasStyleAttr: [...frag.querySelectorAll('*')].some(e => e.hasAttribute('style'))
  }))
  assert.equal(secAudit.xss, 0, 'malicious fragment must execute zero scripts')
  assert.equal(secAudit.forbiddenTags, 0, 'malicious fragment must leave zero forbidden tags')
  assert.equal(secAudit.hasOnAttr, false, 'malicious fragment must leave zero inline event attributes')
  assert.equal(secAudit.hasStyleAttr, false, 'malicious fragment must leave zero inline style attributes')
  assert.ok(await frame.locator('#markList .markCard', { hasText: '第一条合成想法' }).isVisible(), 'malicious fragment must not overwrite saved marks via bridge')
  mock.setMode('normal')

  // 7. A-143: Pointer click navigation opens `ai.dengxia.reader` at exact volume & span, NEVER opening imposter `dev.fake.dengxia`.
  await page.locator('#openApps').click()
  await page.locator('#list .row', { hasText: '指针跳转测试页' }).getByRole('button', { name: '打开' }).click()
  const callerPane = page.locator('#surface .appPane[aria-label="指针跳转测试页"]')
  await callerPane.waitFor()
  const callerFrame = callerPane.frameLocator('iframe')
  // R-87. A page that nobody clicked can neither take the view nor learn which applications exist.
  // Every evaluate counts as a user gesture for about five seconds, so the page itself waits that out before it asks.
  const unprompted = await callerFrame.locator('body').evaluate(async () => {
    await new Promise(done => setTimeout(done, 7000))
    try { return { value: await window.Longe.openReference('longe://dengxia/shanlin-jia/v2') } }
    catch (error) { return { code: error.code || error.message } }
  })
  assert.deepEqual(unprompted, { code: 'DENIED' })
  assert.ok(await callerPane.isVisible())
  await callerFrame.locator('#openSpan').click()
  await callerFrame.locator('#result[data-seq="1"]').waitFor({ state: 'attached' })
  const openRes = JSON.parse(await callerFrame.locator('#result').textContent())
  assert.equal(openRes.ok, true)
  assert.equal(openRes.opened, 'ai.dengxia.reader')

  // Reader is now focused and navigated to shanlin-jia/v2 with located span 0-18.
  await frame.locator('#fragment[data-located-span="0-18"]', { hasText: '卷二续记山脊松柏' }).waitFor()
  assert.ok((await frame.locator('#pointerBanner').innerText()).includes('longe://dengxia/shanlin-jia/v2:0-18'))

  // 8. A-146: Offline / unreachable mock server clearly explains failure without blank screen or losing marks.
  await mock.close()
  await frame.locator('#volTabs button[data-volume-id="v1"]').click()
  await frame.locator('#errorBanner:not([hidden])', { hasText: '连不上灯下服务' }).waitFor()
  assert.ok(await frame.locator('#retryBtn').isVisible(), 'offline state must provide retry button')
  // Saved mark on v1 stays visible even while offline!
  await frame.locator('#markList .markCard', { hasText: '第一条合成想法' }).waitFor()

  // 9. A-143: After uninstalling `ai.dengxia.reader`, imposter `dev.fake.dengxia` STILL cannot take over `dengxia` pointer;
  // clicking the pointer clearly tells user `灯下 (ai.dengxia.reader)` is not installed.
  await page.locator('#openApps').click()
  await page.getByRole('button', { name: '管理灯下', exact: true }).click()
  await modal.waitFor()
  await modal.getByRole('button', { name: '卸载' }).click()
  await modal.getByRole('button', { name: '确认卸载' }).click()
  await modal.waitFor({ state: 'hidden' })

  // Switch back to installed tab, open pointer caller page, and click the same pointer again.
  await page.locator('#tabs button', { hasText: '已安装' }).click()
  await page.locator('#list .row', { hasText: '指针跳转测试页' }).getByRole('button', { name: '打开' }).click()
  await callerFrame.locator('#openSpan').click()
  await callerFrame.locator('#result[data-seq="2"]').waitFor({ state: 'attached' })
  const missingRes = JSON.parse(await callerFrame.locator('#result').textContent())
  assert.equal(missingRes.ok, false)
  assert.equal(missingRes.code, 'APP_NOT_INSTALLED')
  assert.equal(missingRes.requiredApp.packageId, 'ai.dengxia.reader')
  assert.ok(missingRes.message.includes('灯下') && missingRes.message.includes('ai.dengxia.reader'))
  // Shell notice bar also surfaces the clear missing-app message.
  await page.locator('#note', { hasText: 'ai.dengxia.reader' }).waitFor()

  assert.deepEqual(pageErrors, [], `unexpected page errors: ${pageErrors.join('; ')}`)
})
