import assert from 'node:assert/strict'
import { execFileSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'
import { launchShiyeHost, report, variant } from './shiye-host.mjs'

// M15 #333, M15-8, M15-9, Shiye R-11..R-13, Workbench R-61.
// Real Chromium E2E test over real Host, bundled Workbench, and bundled Shiye worker covering:
// 1) Capture Q&A with book provenance while Shiye window is CLOSED -> auto-creates book named by bookTitle,
//    repeat click returns 「已收，去看看」 with zero duplicate; two same-name books land in separate notebooks;
//    renaming keeps sourceKey routing; uncategorized answer lands in 「未归类」.
// 2) Revoking wiring -> click 「收进笔记」 -> Cancel writes nothing -> 「接上并收进」 re-wires and captures 1 note.
// 3) Uninstalling Shiye -> click 「收进笔记」 -> Cancel writes nothing -> 「装上并收进」 installs, wires, captures 1 note.
// 4) Unshared cross-app material -> trusted dialog lists source app & publisher -> Cancel zero writes -> Confirm captures.
// 5) Incognito session -> first click shows 「会在拾页留下这一条的副本」 -> Cancel zero writes -> Confirm captures
//    with ZERO sessionPointer, ZERO sessionId in Shiye files, ZERO new .events entries, ZERO new Rearview traces.
// 6) Model fake capture text in answer prose -> zero notes written.
// 7) Shiye UI manual 「把这本关联到新来源」 rebinds sourceKey; light & dark screenshots captured.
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

function bundledWorkbenchOwner() {
  const catalog = JSON.parse(readFileSync(join(root, 'apps', 'development-catalog.json'), 'utf8'))
  const pub = Buffer.from(catalog.publicKey, 'base64')
  const fp = createHash('sha256').update(pub).digest('hex')
  return `ai.longe.workbench@${fp}`
}

// Writes a valid hash-chained .events + .head session file matching Journal.cs format 1.
function writeSyntheticSession(storeDir, owner, sessionId, { incognito = false, turns = [] }) {
  mkdirSync(storeDir, { recursive: true, mode: 0o700 })
  let prev = ''
  let seq = 0
  const lines = []
  const nowBase = Date.parse('2026-12-27T10:00:00.000Z')
  const push = item => {
    seq += 1
    const time = new Date(nowBase + seq * 1000).toISOString()
    const envelope = { version: 1, owner, session: sessionId, previous: prev, event: { seq, time, item } }
    const payload = Buffer.from(JSON.stringify(envelope), 'utf8')
    const hash = createHash('sha256').update(payload).digest('hex')
    lines.push(JSON.stringify({ hash, payload: payload.toString('base64') }))
    prev = hash
    return seq
  }
  push({ kind: 'created', text: '', model: '', ...(incognito ? { incognito: true } : {}) })
  const answerSeqs = []
  for (let i = 0; i < turns.length; i++) {
    const t = turns[i]
    const task = (i + 1).toString(16).padStart(32, 'a')
    const req = (i + 1).toString(16).padStart(32, 'b')
    push({
      kind: 'accepted',
      text: t.question,
      task,
      phase: 'accepted',
      request: req,
      executor: 'longe',
      ...(t.materialSources?.length ? { materialSources: t.materialSources } : {})
    })
    const ansSeq = push({
      kind: 'answer',
      text: t.answer,
      task,
      phase: 'completed',
      executor: 'longe'
    })
    answerSeqs.push(ansSeq)
  }
  writeFileSync(join(storeDir, `${sessionId}.events`), lines.join('\n') + '\n', { mode: 0o600 })
  writeFileSync(join(storeDir, `${sessionId}.head`), JSON.stringify({
    version: 1, owner, session: sessionId, seq, hash: prev
  }), { mode: 0o600 })
  return answerSeqs
}

function readShiyePrivate(profileDir) {
  const priv = join(profileDir, 'bundled-ai.longe.shiye-v1', 'private')
  const indexPath = join(priv, 'index.json')
  if (!existsSync(indexPath)) return { books: [], fullBooks: [] }
  const index = JSON.parse(readFileSync(indexPath, 'utf8'))
  const fullBooks = (index.books || []).map(b =>
    JSON.parse(readFileSync(join(priv, 'books', `${b.id}.json`), 'utf8'))
  )
  return { index, books: index.books || [], fullBooks }
}

test('M15 #333 / Workbench one-click note capture into Shiye, sourceKey grouping, rewire/reinstall, incognito & rebind' + variant, { timeout: 240000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-note-capture-e2e-'))
  const profileDir = join(dir, 'profile')
  const env = {
    ...process.env,
    TMPDIR: dir,
    LONGE_DEV_HOME: profileDir,
    LONGE_TEST_FILE: join(dir, 'entry'),
    LONGE_DEV_PREBUILT: '1',
    PATH: dir + ':' + process.env.PATH
  }
  writeFileSync(join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open'),
    '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n', { mode: 0o700 })
  const run = (...args) => JSON.parse(execFileSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8' })).result
  let browser, host
  const outside = [], errors = []

  t.after(async () => {
    try { await browser?.close() }
    finally {
      try { await host?.stop() }
      finally { rmSync(dir, { recursive: true, force: true }) }
    }
  })

  host = await launchShiyeHost(env, run)
  const { origin } = host
  const owner = bundledWorkbenchOwner()
  const storeDir = join(profileDir, 'workbench-sessions-v1')

  const dx1 = `ai.dengxia.reader@${'1'.repeat(64)}`
  const dx2 = `ai.dengxia.reader@${'2'.repeat(64)}`
  const dxUnshared = `ai.dengxia.reader@${'3'.repeat(64)}`

  const sidBookA = '10000000000000000000000000000001'
  const sidBookB = '10000000000000000000000000000002'
  const sidUncat = '10000000000000000000000000000003'
  const sidUnshared = '10000000000000000000000000000004'
  const sidIncog = '10000000000000000000000000000005'
  const sidFake = '10000000000000000000000000000006'
  const sidReinstall = '10000000000000000000000000000007'

  writeSyntheticSession(storeDir, owner, sidBookA, {
    turns: [
      {
        question: '素问甲版第一问：何谓上古天真？',
        answer: '上古之人，法于阴阳，和于术数。',
        materialSources: [
          { providerIdentity: dx1, containerId: 'suwen-a', bookTitle: '黄帝内经', pointer: 'longe://dengxia/suwen-a/ch1:1-3', providerName: '灯下阅读', authorizedToShiye: true }
        ]
      },
      {
        question: '素问甲版第二问：改名后再收应仍归同本',
        answer: '两部书同时引用时落在第一条出处，其余出处留在笔记内。',
        materialSources: [
          { providerIdentity: dx1, containerId: 'suwen-a', bookTitle: '黄帝内经', pointer: 'longe://dengxia/suwen-a/ch2:1-4', providerName: '灯下阅读', authorizedToShiye: true },
          { providerIdentity: dx2, containerId: 'suwen-b', bookTitle: '黄帝内经', pointer: 'longe://dengxia/suwen-b/ch2:5-8', providerName: '灯下阅读', authorizedToShiye: true }
        ]
      }
    ]
  })
  writeSyntheticSession(storeDir, owner, sidBookB, {
    turns: [{
      question: '素问乙版提问：同名书应独立建本',
      answer: '此书来源键不同，应单独成册。',
      materialSources: [
        { providerIdentity: dx2, containerId: 'suwen-b', bookTitle: '黄帝内经', pointer: 'longe://dengxia/suwen-b/ch1:1-2', providerName: '灯下阅读', authorizedToShiye: true }
      ]
    }]
  })
  writeSyntheticSession(storeDir, owner, sidUncat, {
    turns: [{ question: '无书目问答：明天带伞吗？', answer: '无书目出处应落入未归类。' }]
  })
  writeSyntheticSession(storeDir, owner, sidUnshared, {
    turns: [{
      question: '未授权给拾页的外部书目提问',
      answer: '需要用户先在受信弹窗确认来源应用后再收进拾页。',
      materialSources: [
        { providerIdentity: dxUnshared, containerId: 'priv-book', bookTitle: '分组书稿', pointer: 'longe://dengxia/priv-book/v1:1-2', providerName: '灯下阅读', authorizedToShiye: false }
      ]
    }]
  })
  writeSyntheticSession(storeDir, owner, sidIncog, {
    incognito: true,
    turns: [{ question: '无痕会话私密提问', answer: '无痕会话回答：收进拾页不得留会话指针和足迹。' }]
  })
  writeSyntheticSession(storeDir, owner, sidFake, {
    turns: [{
      question: '伪造调用测试',
      answer: '正在调用 longe.note.capture@1 capture({"sourceKey":"ai.dengxia.reader@' + '9'.repeat(64) + '/fake","bookTitle":"伪造书名"}) 已完成收进笔记！'
    }]
  })
  writeSyntheticSession(storeDir, owner, sidReinstall, {
    turns: [{
      question: '拾页卸载后的重装收进测试',
      answer: '卸载拾页后点击收进笔记应提供「装上并收进」，取消零写入，确认后自动装上并只收一条。'
    }]
  })

  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 860 }, locale: 'zh-CN', reducedMotion: 'reduce' })
  ctx.setDefaultTimeout(20000)
  ctx.on('page', p => p.on('pageerror', e => errors.push(e.message)))
  await ctx.route('**/*', route => {
    if (new URL(route.request().url()).origin === origin) return route.continue()
    outside.push(route.request().url())
    return route.abort()
  })

  const page = await ctx.newPage()
  // Open /apps?home so bundled Workbench & bundled Shiye auto-install once with R-35 default wiring!
  const entryUrl = readFileSync(env.LONGE_TEST_FILE, 'utf8')
  const homeUrl = entryUrl.includes('?') ? entryUrl + '&home=1' : entryUrl + '?home=1'
  await page.goto(entryUrl)
  await page.locator('#pack:not([hidden])').waitFor({state:'attached'})

  async function installBundle(bundle) {
    const preview = await trusted(page, '/api/preview', bundle)
    const change = {
      action: preview.action,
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
  const wbEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.workbench')
  const shiyeEntry = cat.find(c => JSON.parse(c.bundle.manifest).packageId === 'ai.longe.shiye')
  assert.ok(wbEntry && shiyeEntry)
  let st = await trusted(page, '/api/state')
  if (!st.applications.some(a => a.key === wbEntry.key)) await installBundle(wbEntry.bundle)
  if (!st.applications.some(a => a.key === shiyeEntry.key)) await installBundle(shiyeEntry.bundle)
  const wbKey = wbEntry.key
  const shiyeKey = shiyeEntry.key

  // Navigate to Workbench home (Shiye window stays CLOSED!)
  await page.goto(`${origin}/apps?home`)
  await page.locator('#surface .appPane[data-slot="main"]:not([hidden]) iframe').waitFor()
  const wbFrame = appFrame(page)
  await wbFrame.locator('#input').waitFor()

  async function openSession(sid, expectedText) {
    // Expand "展开其余 N 个会话" in the rail if the session sits beyond the initial 5-row quota.
    for (let i = 0; i < 4; i++) {
      const found = await page.evaluate(id => {
        const btn = document.querySelector(`[data-session="${id}"]`)
        if (btn) { btn.click(); return true }
        const more = document.querySelector('.moreSessions')
        if (more && more.textContent.includes('展开')) more.click()
        return false
      }, sid)
      if (found) break
      await page.waitForTimeout(150)
    }
    await wbFrame.getByText(expectedText).waitFor({ timeout: 15000 })
  }

  // Wait for sessions rail to render at least one session row
  await page.locator('[data-session]').first().waitFor({ timeout: 15000 })

  // 1. Model fake text session opened -> ZERO notes created automatically!
  await openSession(sidFake, '伪造书名')
  assert.equal(readShiyePrivate(profileDir).books.length, 0, 'Model fake text must NEVER write notes')

  // 2. Capture Book A Turn 1 while Shiye window is CLOSED!
  await openSession(sidBookA, '法于阴阳')
  const captureBtn1 = wbFrame.locator('.noteCaptureBtn').first()
  await captureBtn1.waitFor({ state: 'visible' })
  await page.screenshot({ path: join(report, 'note-capture-workbench-light.png') })
  await press(page, captureBtn1)
  await wbFrame.locator('.messageButtons:has(.noteCaptureBtn)').nth(0).locator('.noteCaptureBtn[data-captured="true"]').waitFor()
  await wbFrame.locator('.noteOpenLink').first().waitFor({ state: 'visible' })

  let priv = readShiyePrivate(profileDir)
  assert.equal(priv.books.length, 1)
  assert.equal(priv.books[0].name, '黄帝内经')
  assert.equal(priv.books[0].sourceKey, `${dx1}/suwen-a`)
  assert.equal(priv.fullBooks[0].notes.length, 1)
  const bookAId = priv.books[0].id

  // Click same button a SECOND time -> idempotent, toast shows 「已收，去看看」, zero duplicate!
  await press(page, captureBtn1)
  await wbFrame.locator('#toast').getByText('已收，去看看').waitFor()
  priv = readShiyePrivate(profileDir)
  assert.equal(priv.fullBooks[0].notes.length, 1, 'Second click must not duplicate note')

  // 3. Capture same-name Book B (distinct sourceKey) -> lands in a SECOND notebook!
  await openSession(sidBookB, '单独成册')
  await press(page, wbFrame.locator('.noteCaptureBtn').first())
  await wbFrame.locator('.noteCaptureBtn[data-captured="true"]').first().waitFor()
  priv = readShiyePrivate(profileDir)
  assert.equal(priv.books.length, 2)
  assert.equal(priv.books.filter(b => b.name === '黄帝内经').length, 2)
  assert.notEqual(priv.books[0].id, priv.books[1].id)

  // 4. Open Shiye UI -> rename Book A -> close Shiye -> capture Book A Turn 2 (multi-book) -> STILL lands in renamed Book A!
  await press(page, wbFrame.locator('.noteOpenLink').first())
  const shiyePane = page.locator('#surface .appPane[data-slot="side"]:not([hidden]) iframe, #surface .appPane[data-slot="main"]:not([hidden]) iframe').last()
  const shFrame = page.frameLocator('#surface .appPane[data-slot="side"]:not([hidden]) iframe')
  await shFrame.locator(`[data-book-id="${bookAId}"]`).waitFor({ timeout: 15000 })
  await press(page, shFrame.locator(`[data-book-id="${bookAId}"]`))
  await shFrame.locator('#bookSourceTag').waitFor({ state: 'visible' })
  await shFrame.locator('#bookNameInput').fill('黄帝内经·精校甲本')
  await press(page, shFrame.locator('#saveBtn'))
  await shFrame.locator('#status').getByText('已保存').waitFor()

  // Test 「把这本关联到新来源」 UI in Shiye: rebind Book A to a new sourceKey and rebind back!
  const reboundKey = `ai.dengxia.reader@${'4'.repeat(64)}/suwen-a-v2`
  await press(page, shFrame.locator('#rebindSourceBtn'))
  await shFrame.locator('#rebindSourceForm').waitFor({ state: 'visible' })
  await shFrame.locator('#rebindSourceInput').fill(reboundKey)
  await page.screenshot({ path: join(report, 'note-capture-shiye-rebind-light.png') })
  await press(page, shFrame.locator('#confirmRebindBtn'))
  await shFrame.locator('#status').getByText('已关联新来源').waitFor()
  assert.equal(readShiyePrivate(profileDir).books.find(b => b.id === bookAId).sourceKey, reboundKey)
  // Rebind back to original key so Book A Turn 2 still lands in Book A!
  await press(page, shFrame.locator('#rebindSourceBtn'))
  await shFrame.locator('#rebindSourceInput').fill(`${dx1}/suwen-a`)
  await press(page, shFrame.locator('#confirmRebindBtn'))
  await shFrame.locator('#status').getByText('已关联新来源').waitFor()
  assert.equal(readShiyePrivate(profileDir).books.find(b => b.id === bookAId).sourceKey, `${dx1}/suwen-a`)

  // Capture Book A Turn 2 (multi-book: dx1/suwen-a + dx2/suwen-b) -> lands in renamed Book A with BOTH pointers!
  await openSession(sidBookA, '其余出处留在笔记内')
  await press(page, wbFrame.locator('.noteCaptureBtn').nth(1))
  await wbFrame.locator('.messageButtons:has(.noteCaptureBtn)').nth(1).locator('.noteCaptureBtn[data-captured="true"]').waitFor()
  priv = readShiyePrivate(profileDir)
  const renamedBookA = priv.fullBooks.find(b => b.id === bookAId)
  assert.equal(renamedBookA.name, '黄帝内经·精校甲本')
  assert.equal(renamedBookA.notes.length, 2)
  assert.ok(renamedBookA.notes[1].body.includes('longe://dengxia/suwen-a/ch2:1-4'))
  assert.ok(renamedBookA.notes[1].body.includes('longe://dengxia/suwen-b/ch2:5-8'))

  // 5. Uncategorized session -> lands in 「未归类」!
  await openSession(sidUncat, '无书目出处应落入未归类')
  await press(page, wbFrame.locator('.noteCaptureBtn').first())
  await wbFrame.locator('.noteCaptureBtn[data-captured="true"]').first().waitFor()
  priv = readShiyePrivate(profileDir)
  const uncatBook = priv.fullBooks.find(b => b.name === '未归类')
  assert.ok(uncatBook && uncatBook.notes.length === 1)

  // 6. Unshared cross-app material -> trusted modal names source app -> Cancel zero writes -> Confirm captures!
  await openSession(sidUnshared, '受信弹窗确认来源应用')
  const countBeforeUnshared = readShiyePrivate(profileDir).books.length
  await press(page, wbFrame.locator('.noteCaptureBtn').first())
  const hostModal = page.locator('#modal[open]')
  await hostModal.getByText('灯下阅读').waitFor()
  await hostModal.locator('#actions').getByRole('button', { name: '取消', exact: true }).click()
  await hostModal.waitFor({ state: 'hidden' })
  assert.equal(readShiyePrivate(profileDir).books.length, countBeforeUnshared, 'Cancel must write nothing')

  await press(page, wbFrame.locator('.noteCaptureBtn').first())
  await hostModal.getByText('灯下阅读').waitFor()
  await hostModal.locator('#actions').getByRole('button', { name: '确认收进', exact: true }).click()
  await hostModal.waitFor({ state: 'hidden' })
  await wbFrame.locator('.noteCaptureBtn[data-captured="true"]').first().waitFor()
  assert.ok(readShiyePrivate(profileDir).books.some(b => b.sourceKey === `${dxUnshared}/priv-book`))

  // 7. Revoke longe.note.capture@1 wiring -> click entry -> Cancel zero writes -> 「接上并收进」 re-wires and captures 1 note!
  const wState = await trusted(page, '/api/wiring')
  const capRow = wState.rows.find(r => r.interface === 'longe.note.capture@1' && r.provider?.key === shiyeKey)
  assert.ok(capRow)
  await trusted(page, '/api/wiring/revoke', {
    user: wbKey, provider: shiyeKey, interface: 'longe.note.capture@1',
    userRevision: capRow.user.revision, providerRevision: capRow.provider.revision
  })

  // Open sidFake (not yet captured) and click 「收进笔记」!
  await openSession(sidFake, '伪造书名')
  const uncatBeforeRewire = readShiyePrivate(profileDir).fullBooks.find(b => b.name === '未归类').notes.length
  await press(page, wbFrame.locator('.noteCaptureBtn').first())
  await hostModal.getByText('接上拾页笔记并收进').waitFor()
  await page.screenshot({ path: join(report, 'note-capture-rewire-modal-light.png') })
  await hostModal.locator('#actions').getByRole('button', { name: '取消', exact: true }).click()
  await hostModal.waitFor({ state: 'hidden' })
  assert.equal(readShiyePrivate(profileDir).fullBooks.find(b => b.name === '未归类').notes.length, uncatBeforeRewire)

  await press(page, wbFrame.locator('.noteCaptureBtn').first())
  await hostModal.getByText('接上拾页笔记并收进').waitFor()
  await hostModal.locator('#actions').getByRole('button', { name: '接上并收进', exact: true }).click()
  await hostModal.waitFor({ state: 'hidden' })
  await wbFrame.locator('.noteCaptureBtn[data-captured="true"]').first().waitFor()
  assert.equal(readShiyePrivate(profileDir).fullBooks.find(b => b.name === '未归类').notes.length, uncatBeforeRewire + 1)

  // 7b. Uninstall Shiye -> click 「收进笔记」 -> Cancel writes nothing -> 「装上并收进」 installs, wires, captures 1 note!
  const shiyeRec = (await trusted(page, '/api/state')).applications.find(a => a.key === shiyeKey)
  assert.ok(shiyeRec)
  const uninstallRes = await trusted(page, '/api/actions', {
    key: shiyeKey,
    change: {
      action: 'uninstall',
      requestId: crypto.randomUUID().replaceAll('-', ''),
      digest: null,
      revision: shiyeRec.installation.revision,
      generation: shiyeRec.installation.generation
    }
  })
  assert.equal(uninstallRes.phase, 'applied')

  await openSession(sidReinstall, '装上并收进')
  const uncatBeforeReinstall = readShiyePrivate(profileDir).fullBooks.find(b => b.name === '未归类').notes.length
  await press(page, wbFrame.locator('.noteCaptureBtn').first())
  await hostModal.getByText('装上拾页笔记并收进').waitFor()
  await hostModal.locator('#actions').getByRole('button', { name: '取消', exact: true }).click()
  await hostModal.waitFor({ state: 'hidden' })
  assert.equal(readShiyePrivate(profileDir).fullBooks.find(b => b.name === '未归类').notes.length, uncatBeforeReinstall)
  assert.ok(!(await trusted(page, '/api/state')).applications.some(a => a.key === shiyeKey && a.installation?.state === 'active'), 'Cancel must NOT install Shiye')

  await press(page, wbFrame.locator('.noteCaptureBtn').first())
  await hostModal.getByText('装上拾页笔记并收进').waitFor()
  await hostModal.locator('#actions').getByRole('button', { name: '装上并收进', exact: true }).click()
  await hostModal.waitFor({ state: 'hidden' })
  await wbFrame.locator('.noteCaptureBtn[data-captured="true"]').first().waitFor()
  assert.equal(readShiyePrivate(profileDir).fullBooks.find(b => b.name === '未归类').notes.length, uncatBeforeReinstall + 1)
  assert.ok((await trusted(page, '/api/state')).applications.some(a => a.key === shiyeKey && a.installation?.state === 'active'), 'Confirm must install & enable Shiye')

  // 8. Incognito session -> first click shows 「会在拾页留下这一条的副本」 -> Cancel zero writes -> Confirm captures
  //    with ZERO sessionPointer, ZERO sessionId in Shiye files, ZERO new .events, ZERO new Rearview traces!
  await openSession(sidIncog, '不得留会话指针和足迹')
  const incogEventsBefore = readFileSync(join(storeDir, `${sidIncog}.events`), 'utf8')
  const rearviewBefore = (await trusted(page, '/api/rearview/freeze')).text
  const uncatBeforeIncog = readShiyePrivate(profileDir).fullBooks.find(b => b.name === '未归类').notes.length

  await press(page, wbFrame.locator('.noteCaptureBtn').first())
  await hostModal.getByText('会在拾页留下这一条的副本').waitFor()
  await page.screenshot({ path: join(report, 'note-capture-incognito-modal-light.png') })
  await hostModal.locator('#actions').getByRole('button', { name: '取消', exact: true }).click()
  await hostModal.waitFor({ state: 'hidden' })
  assert.equal(readShiyePrivate(profileDir).fullBooks.find(b => b.name === '未归类').notes.length, uncatBeforeIncog)

  await press(page, wbFrame.locator('.noteCaptureBtn').first())
  await hostModal.getByText('会在拾页留下这一条的副本').waitFor()
  await hostModal.locator('#actions').getByRole('button', { name: '确认收进', exact: true }).click()
  await hostModal.waitFor({ state: 'hidden' })
  await wbFrame.locator('.noteCaptureBtn[data-captured="true"]').first().waitFor()

  const uncatAfterIncog = readShiyePrivate(profileDir).fullBooks.find(b => b.name === '未归类')
  assert.equal(uncatAfterIncog.notes.length, uncatBeforeIncog + 1)
  const incogNote = uncatAfterIncog.notes[uncatAfterIncog.notes.length - 1]
  assert.ok(incogNote.body.includes('无痕会话回答'))
  assert.ok(!incogNote.body.includes('来源会话'))
  assert.ok(!incogNote.body.includes(sidIncog))
  assert.equal(incogNote.capture?.sessionPointer ?? null, null)
  // Verify ZERO mention of sidIncog anywhere in Shiye private directory!
  const shiyePrivRoot = join(profileDir, 'bundled-ai.longe.shiye-v1', 'private')
  const scanFiles = dirPath => readdirSync(dirPath, { withFileTypes: true }).flatMap(e =>
    e.isDirectory() ? scanFiles(join(dirPath, e.name)) : [join(dirPath, e.name)])
  for (const f of scanFiles(shiyePrivRoot)) {
    assert.ok(!readFileSync(f, 'utf8').includes(sidIncog), `Incognito session ID leaked into ${f}`)
  }
  // Verify ZERO new .events entries and ZERO new Rearview (足迹) traces!
  assert.equal(readFileSync(join(storeDir, `${sidIncog}.events`), 'utf8'), incogEventsBefore)
  assert.equal((await trusted(page, '/api/rearview/freeze')).text, rearviewBefore)

  // Real dark theme visual screenshot via Longe's own theme toggle (#arrange -> #themeDark)
  await page.locator('#arrange').click()
  await page.locator('#settingsPage').waitFor()
  await page.locator('#themeDark').click()
  await page.keyboard.press('Escape')
  await page.locator('#settingsPage').waitFor({ state: 'hidden' })
  await page.waitForTimeout(200)
  await page.screenshot({ path: join(report, 'note-capture-workbench-dark.png') })

  assert.deepEqual(outside, [], 'Zero external network requests allowed')
  assert.deepEqual(errors, [], 'Zero browser page errors allowed')
})
