import assert from 'node:assert/strict'
import { spawnSync } from 'node:child_process'
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, unlinkSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { test } from 'node:test'
import zlib from 'node:zlib'
import { chromium } from 'playwright-core'
import { root } from '../../tools/lg/client.mjs'

// D-128 / Whiteboard S-1 to S-6 and the example of S-3. The bundled 思维白板 in the real Longe Host with its real
// Longe.Whiteboard.Worker, driven in a real Chromium window:
// - opens empty as 白板 1, writes a mind map by keyboard, pastes a table with an image, a PNG and a .docx drop
// - survives a full page reload with count, words and positions, and keeps three 54,000-character notes whole
// - detects a save conflict from a second window and saves this side as a new board, leaving both boards
// - says why a failed save did not save, keeps the content, and saves again on 再试一次
// - deletes and restores from 最近删除, marks 待确认, decides it into 已确认 and copies the minutes
// - presents section by section, follows Longe's dark/light theme, makes no request outside Longe and logs no errors
const report = join(root, 'artifacts/verification')
const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))

const appFrame = page => page.frameLocator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')
const appIframe = page => page.locator('#surface .appPane[data-slot="main"]:not([hidden]) iframe')

async function until(done, what) {
  for (let i = 0; ; i++) {
    if (await done()) return
    assert.ok(i < 400, 'Still waiting: ' + what)
    await new Promise(go => setTimeout(go, 50))
  }
}

// Keep the new entry ticket: the fake `open` writes the one-time address to LONGE_TEST_FILE instead of a browser.
const ticketScript = '#!/bin/sh\numask 077\nprintf "%s" "$1" > "$LONGE_TEST_FILE"\n'

const crcTable = Array.from({ length: 256 }, (_, n) => { let c = n; for (let k = 0; k < 8; k++) c = c & 1 ? 0xEDB88320 ^ (c >>> 1) : c >>> 1; return c >>> 0 })
function crc32(buf) { let c = 0xFFFFFFFF; for (const b of buf) c = crcTable[(c ^ b) & 0xFF] ^ (c >>> 8); return (c ^ 0xFFFFFFFF) >>> 0 }
function makeZip(entries, { deflate = false } = {}) {
  const locals = [], centrals = []
  let offset = 0
  for (const e of entries) {
    const name = Buffer.from(e.name, 'utf8')
    const data = Buffer.isBuffer(e.data) ? e.data : Buffer.from(e.data)
    const method = e.method ?? (deflate ? 8 : 0)
    const comp = method === 8 ? zlib.deflateRawSync(data) : data
    const crc = crc32(data)
    const lh = Buffer.alloc(30)
    lh.writeUInt32LE(0x04034b50, 0); lh.writeUInt16LE(20, 4); lh.writeUInt16LE(0x0800, 6); lh.writeUInt16LE(method, 8)
    lh.writeUInt16LE(0, 10); lh.writeUInt16LE(0, 12); lh.writeUInt32LE(crc, 14); lh.writeUInt32LE(comp.length, 18)
    lh.writeUInt32LE(data.length, 22); lh.writeUInt16LE(name.length, 26); lh.writeUInt16LE(0, 28)
    locals.push(lh, name, comp)
    const ch = Buffer.alloc(46)
    ch.writeUInt32LE(0x02014b50, 0); ch.writeUInt16LE(20, 4); ch.writeUInt16LE(20, 6); ch.writeUInt16LE(0x0800, 8)
    ch.writeUInt16LE(method, 10); ch.writeUInt16LE(0, 12); ch.writeUInt16LE(0, 14); ch.writeUInt32LE(crc, 16)
    ch.writeUInt32LE(comp.length, 20); ch.writeUInt32LE(data.length, 24); ch.writeUInt16LE(name.length, 28)
    ch.writeUInt16LE(0, 30); ch.writeUInt16LE(0, 32); ch.writeUInt16LE(0, 34); ch.writeUInt16LE(0, 36)
    ch.writeUInt32LE(0, 38); ch.writeUInt32LE(offset, 42)
    centrals.push(ch, name)
    offset += lh.length + name.length + comp.length
  }
  const cd = Buffer.concat(centrals)
  const eocd = Buffer.alloc(22)
  eocd.writeUInt32LE(0x06054b50, 0); eocd.writeUInt16LE(0, 4); eocd.writeUInt16LE(0, 6)
  eocd.writeUInt16LE(entries.length, 8); eocd.writeUInt16LE(entries.length, 10)
  eocd.writeUInt32LE(cd.length, 12); eocd.writeUInt32LE(offset, 16); eocd.writeUInt16LE(0, 20)
  return Buffer.concat([...locals, cd, eocd])
}
const NS_W = 'http://schemas.openxmlformats.org/wordprocessingml/2006/main'
function docxBytes() {
  const doc = `<w:document xmlns:w="${NS_W}"><w:body>
<w:p><w:pPr><w:pStyle w:val="Heading1"/></w:pPr><w:r><w:t>上线计划</w:t></w:r></w:p>
<w:p><w:r><w:rPr><w:b/></w:rPr><w:t>新功能先做评审</w:t></w:r></w:p>
</w:body></w:document>`
  return makeZip([{ name: 'word/document.xml', data: doc }])
}

const PNG = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8/5+hHgAHggJ/PzWvWQAAAABJRU5ErkJggg=='

test('D-128 / Whiteboard S-1 to S-6 in Longe: mind map, paste, drop, long notes, conflict, retry, trash, decide, show and themes', { timeout: 240000 }, async t => {
  assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary')
  mkdirSync(report, { recursive: true })
  const dir = mkdtempSync(join(tmpdir(), 'longe-whiteboard-e2e-'))
  const ticket = join(dir, 'entry')
  const opener = join(dir, process.platform === 'darwin' ? 'open' : 'xdg-open')
  writeFileSync(opener, ticketScript, { mode: 0o700 })
  chmodSync(opener, 0o700)
  const env = {
    ...process.env,
    TMPDIR: dir,
    LONGE_DEV_HOME: join(dir, 'profile'),
    LONGE_TEST_FILE: ticket,
    LONGE_DEV_PREBUILT: '1',
    PATH: dir + ':' + process.env.PATH
  }
  const run = (...args) => {
    const proc = spawnSync(args[0], args.slice(1), { cwd: root, env, encoding: 'utf8', timeout: 60000 })
    assert.equal(proc.status, 0, 'Local launcher failed: ' + (proc.stdout || proc.stderr).slice(0, 400))
    return JSON.parse(proc.stdout).result
  }
  let browser, page, running = false
  const outside = [], pageErrors = [], consoleErrors = [], warnings = []
  const boardsDir = join(dir, 'profile', 'bundled-ai.longe.whiteboard-v1', 'private', 'boards')
  const readBoards = () => existsSync(boardsDir) ? readdirSync(boardsDir).filter(name => name.endsWith('.json'))
    .map(name => JSON.parse(readFileSync(join(boardsDir, name), 'utf8'))) : []
  const boardNamed = name => readBoards().find(board => board.name === name)

  t.after(async () => {
    try {
      if (!t.passed && page) {
        const f = appFrame(page)
        const saved = await f.locator('#saved').textContent({ timeout: 2000 }).catch(() => '(no saved)')
        const name = await f.locator('#boardName b').textContent({ timeout: 2000 }).catch(() => '(no board)')
        console.error('DIAG:', { saved, name, pageErrors, consoleErrors, warnings, outside: outside.slice(0, 5) })
        await page.screenshot({ path: join(report, 'whiteboard-failure.png') }).catch(() => {})
      }
      await browser?.close()
    } finally {
      try { if (running) run('bash', 'build/local.sh', 'down') }
      finally { rmSync(dir, { recursive: true, force: true }) }
    }
  })

  const { origin } = run('./desktop/Longe.command')
  running = true
  const entryUrl = readFileSync(ticket, 'utf8').trim()
  unlinkSync(ticket)

  browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] })
  const context = await browser.newContext({ locale: 'zh-CN', viewport: { width: 1400, height: 900 } })
  context.setDefaultTimeout(20000)
  await context.grantPermissions(['clipboard-read', 'clipboard-write'], { origin }).catch(() => {})
  await context.route('**/*', route => {
    const u = route.request().url()
    if (u.startsWith(origin) || u.startsWith('data:') || u.startsWith('blob:') || u === 'about:blank' || u === 'about:srcdoc')
      return route.continue()
    outside.push(u)
    return route.abort()
  })

  // The worker calls travel over the window's own WebSocket (/api/wiring/follow), which page.route does not see.
  // This route lets one window hold or refuse `saveBoard` calls and forward everything else untouched.
  const wire = async p => {
    const control = { failSave: false, holdSave: false, held: [] }
    await p.routeWebSocket(/\/api\/wiring\/follow/, ws => {
      const server = ws.connectToServer()
      const pair = { ws, server }
      ws.onMessage(message => {
        const text = typeof message === 'string' ? message : message.toString('utf8')
        let data = null
        try { data = JSON.parse(text) } catch { /* not ours */ }
        if (data?.op === 'worker' && data.operation === 'saveBoard') {
          if (control.failSave) {
            ws.send(JSON.stringify({ kind: 'result', page: data.page, id: data.id, error: 'UNAVAILABLE' }))
            return
          }
          if (control.holdSave) { control.held.push({ pair, message }); return }
        }
        server.send(message)
      })
    })
    control.release = () => {
      control.holdSave = false
      for (const { pair, message } of control.held.splice(0)) pair.server.send(message)
    }
    return control
  }

  const watch = (p, label) => {
    p.on('pageerror', e => pageErrors.push(`${label} pageerror: ${e.message}`))
    p.on('console', m => {
      if (m.type() === 'error') consoleErrors.push(`${label} console.error: ${m.text()}`)
      else if (m.type() === 'warning') warnings.push(`${label} console.warn: ${m.text()}`)
    })
  }

  const enter = async p => {
    const tile = p.locator('#deskband .deskTiles .deskOpen').filter({ hasText: '白板' })
    await tile.waitFor({ timeout: 60000 })
    await tile.click()
    const f = appFrame(p)
    await f.locator('#saved[data-state="saved"]').waitFor({ timeout: 30000 })
    return f
  }

  const openWindow = async (url, label) => {
    const p = await context.newPage()
    watch(p, label)
    const control = await wire(p)
    await p.goto(url)
    await p.locator('#layout:not([hidden])').waitFor({ timeout: 30000 })
    await p.locator('#deskband').waitFor({ timeout: 30000 })
    const f = await enter(p)
    return { page: p, frame: f, control }
  }

  const boardName = f => f.locator('#boardName b')
  const waitBoard = (f, name) => until(async () => (await boardName(f).innerText()).trim() === name, 'board named ' + name)
  const saved = f => f.locator('#saved[data-state="saved"]').waitFor()
  const settleFrame = f => f.locator('body').evaluate(async () => {
    await Promise.all(document.querySelector('#world').getAnimations().map(anim => anim.finished.catch(() => {})))
    await new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)))
  })

  const dblclickBlank = async (p, x, y) => {
    const box = await appIframe(p).boundingBox()
    await p.mouse.dblclick(box.x + x, box.y + y)
  }

  const paste = (f, data, files = []) => f.locator('body').evaluate((_, { data, files }) => {
    const transfer = new DataTransfer()
    for (const [type, text] of Object.entries(data)) transfer.setData(type, text)
    for (const [name, type, base] of files) transfer.items.add(new File([Uint8Array.from(atob(base), c => c.charCodeAt(0))], name, { type }))
    const target = document.activeElement?.matches('textarea,input') ? document.activeElement : document.querySelector('#stage')
    target.dispatchEvent(new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData: transfer }))
  }, { data, files })

  const dropFile = (f, name, buffer, type = '') => f.locator('#stage').evaluate((stage, { name, data, type }) => {
    const bytes = Uint8Array.from(atob(data), c => c.charCodeAt(0))
    const transfer = new DataTransfer()
    transfer.items.add(new File([bytes], name, { type }))
    stage.dispatchEvent(new DragEvent('drop', { bubbles: true, cancelable: true, dataTransfer: transfer, clientX: 300, clientY: 300 }))
  }, { name, data: buffer.toString('base64'), type })

  const insertCard = async (p, f, text) => {
    await f.locator('#stage').evaluate(el => el.focus())
    await p.keyboard.press('/')
    await p.keyboard.type('卡片')
    await p.keyboard.press('Enter')
    await p.keyboard.type(text)
    await p.keyboard.press('Escape')
    await f.locator('.item.card').filter({ hasText: text }).waitFor()
  }

  const main = await openWindow(entryUrl, 'main')
  page = main.page
  let frame = main.frame
  const control = main.control

  // S-1, R-12. The first opening is an empty 白板 1.
  await waitBoard(frame, '白板 1')
  assert.equal(await frame.locator('.item').count(), 0)
  assert.equal(await frame.locator('.frame').count(), 0)

  // S-1, R-1, R-13. Double-click blank space, write the root, Tab makes a child, Enter makes the next sibling.
  await dblclickBlank(page, 320, 260)
  await page.keyboard.type('新功能上线方案')
  await page.keyboard.press('Tab')
  await page.keyboard.type('需求梳理')
  await page.keyboard.press('Escape')
  await page.keyboard.press('Enter')
  await page.keyboard.type('方案评审')
  await page.keyboard.press('Escape')
  await page.keyboard.press('Enter')
  await page.keyboard.type('排期上线')
  await page.keyboard.press('Escape')
  await saved(frame)
  assert.deepEqual(await frame.locator('.item.card .title').allInnerTexts(), ['新功能上线方案', '需求梳理', '方案评审', '排期上线'])
  const map = boardNamed('白板 1')
  assert.ok(map, '白板 1 is on disk')
  const rootCard = map.board.cards.find(card => card.title === '新功能上线方案')
  assert.deepEqual(map.board.cards.filter(card => card.parentId === rootCard.id).map(card => card.title).sort(), ['排期上线', '方案评审', '需求梳理'].sort())

  // S-2, R-7, R-13. Paste spreadsheet cells that bring a picture along; paste a PNG; drop a .docx and open it.
  await paste(frame, { 'text/plain': '城市\t人口\n北京\t2189\n上海\t2487\n' }, [['image.png', 'image/png', PNG]])
  await frame.locator('.item.table').waitFor()
  const tableText = await frame.locator('.item.table').innerText()
  for (const word of ['城市', '人口', '北京', '2189', '上海', '2487']) assert.ok(tableText.includes(word), 'table shows ' + word)
  assert.equal(await frame.locator('.item.image').count(), 0, 'the along-picture of a spreadsheet paste is not added')

  // S-2, A-14. Adding a column leaves the editor open. The next menu action must also update the table immediately.
  await frame.locator('.item.table [data-key="addCol"]').click()
  await page.keyboard.type('备注')
  await frame.locator('[data-cell="-1:1"]').click({ button: 'right' })
  await frame.getByRole('menuitem', { name: '删掉这一列' }).click()
  assert.deepEqual(await frame.locator('.item.table th').allTextContents(), ['城市', '备注'])
  await saved(frame)
  assert.deepEqual(boardNamed('白板 1').board.cards.find(one => one.kind === 'table').rows, [['北京', ''], ['上海', '']])

  await paste(frame, {}, [['图片.png', 'image/png', PNG]])
  await frame.locator('.item.image').waitFor()
  await frame.locator('.item.image img').waitFor()

  await dropFile(frame, '上线计划.docx', docxBytes())
  await frame.locator('.item.file').waitFor()
  assert.match(await frame.locator('.item.file').innerText(), /上线计划\.docx/)
  await frame.locator('.item.file button', { hasText: '打开看看' }).click()
  await frame.locator('#viewer').waitFor({ state: 'visible' })
  await frame.locator('#viewer .paper').waitFor()
  const viewerText = await frame.locator('#viewer').innerText()
  assert.ok(viewerText.includes('上线计划') && viewerText.includes('新功能先做评审'), 'docx preview shows its words: ' + viewerText.slice(0, 120))
  await page.keyboard.press('Escape')
  await frame.locator('#viewer').waitFor({ state: 'hidden' })
  await saved(frame)

  // S-1, R-1. After a full reload everything is back: count, words and positions.
  const layoutBefore = await frame.locator('.item').evaluateAll(els => els.map(el => ({ name: el.getAttribute('aria-label'), left: el.style.left, top: el.style.top })))
  const diskBefore = JSON.stringify(boardNamed('白板 1').board)
  assert.equal(layoutBefore.length, 7)
  await page.reload()
  await page.locator('#layout:not([hidden])').waitFor({ timeout: 30000 })
  await page.locator('#deskband').waitFor({ timeout: 30000 })
  frame = await enter(page)
  await waitBoard(frame, '白板 1')
  assert.equal(await frame.locator('.item').count(), 7)
  assert.deepEqual(await frame.locator('.item.table th').allTextContents(), ['城市', '备注'])
  for (const text of ['新功能上线方案', '需求梳理', '方案评审', '排期上线', '城市', '北京', '上线计划.docx']) {
    assert.ok((await frame.locator('#cards').innerText()).includes(text), 'after reload shows ' + text)
  }
  assert.equal(await frame.locator('.item.image').count(), 1)
  const layoutAfter = await frame.locator('.item').evaluateAll(els => els.map(el => ({ name: el.getAttribute('aria-label'), left: el.style.left, top: el.style.top })))
  assert.deepEqual(layoutAfter, layoutBefore, 'positions are the same after reload')
  assert.equal(JSON.stringify(boardNamed('白板 1').board), diskBefore)

  // S-4, R-1, R-6. A new board, then three 54,000-character Chinese notes; after reload they are all whole.
  await frame.locator('#boardName').click()
  await frame.locator('.boards button.line', { hasText: '新建空白白板' }).click()
  await waitBoard(frame, '白板 2')
  await saved(frame)
  const longBodies = [0, 1, 2].map(n => ('第' + n + '份').padEnd(54000, '白板上写了很多字。'))
  await frame.locator('body').evaluate(() => {
    const el = document.querySelector('#saved')
    window.__savedStates = []
    new MutationObserver(() => {
      const state = el.dataset.state
      if (window.__savedStates.at(-1) !== state) window.__savedStates.push(state)
    }).observe(el, { attributes: true, attributeFilter: ['data-state'] })
  })
  // R-1: hold the first part of the upload. As long as the program has not got the words, it does not count as saved.
  control.holdSave = true
  for (let n = 0; n < 3; n++) {
    await frame.locator('#stage').evaluate(el => el.focus())
    await page.keyboard.press('/')
    await page.keyboard.type('便签')
    await page.keyboard.press('Enter')
    await frame.locator('body').evaluate((_, words) => {
      const box = document.activeElement
      box.setRangeText(words)
      box.dispatchEvent(new Event('input', { bubbles: true }))
    }, longBodies[n])
    await page.keyboard.press('Escape')
    await frame.locator('.item.note').nth(n).waitFor()
  }
  await until(() => control.held.length > 0, 'the long save reaches the worker')
  const held = await frame.locator('body').evaluate(() => window.__savedStates.slice())
  assert.ok(!held.includes('saved'), 'not saved while the program has not answered: ' + held.join(' → '))
  await frame.locator('#saved').filter({ hasText: '正在保存' }).waitFor()
  control.release()
  await until(() => boardNamed('白板 2')?.board.cards.length === 3, 'the three long notes are on disk')
  await saved(frame)
  assert.equal(await frame.locator('.item.note').count(), 3)
  const diskLong = boardNamed('白板 2')
  assert.equal(diskLong.board.cards.length, 3)
  assert.deepEqual(diskLong.board.cards.map(card => card.body).sort(), longBodies.slice().sort(), 'the three 54,000-character bodies are stored whole')
  assert.ok(diskLong.board.cards.every(card => card.body.length === 54000))
  for (const hint of await frame.locator('.item.note .hint').allInnerTexts()) assert.match(hint, /一共 54000 字/)

  await page.reload()
  await page.locator('#layout:not([hidden])').waitFor({ timeout: 30000 })
  await page.locator('#deskband').waitFor({ timeout: 30000 })
  frame = await enter(page)
  await waitBoard(frame, '白板 2')
  assert.equal(await frame.locator('.item.note').count(), 3)
  assert.ok((await frame.locator('.item.note .hint').allInnerTexts()).every(hint => /一共 54000 字/.test(hint)))
  const reopened = boardNamed('白板 2')
  assert.deepEqual(reopened.board.cards.map(card => card.body).sort(), longBodies.slice().sort(), 'after reload every character is still on disk')

  // S-5, R-1, R-3. A small board in a second window of the same browser: while that window's save is held,
  // this window saves first; when released, the second window sees the conflict and saves its side as a new board.
  await frame.locator('#boardName').click()
  await frame.locator('.boards button.line', { hasText: '新建空白白板' }).click()
  await waitBoard(frame, '白板 3')
  await saved(frame)
  await insertCard(page, frame, '协作初稿')
  await saved(frame)

  run('./lg', 'login', '--open', '--write')
  const entry2 = readFileSync(ticket, 'utf8').trim()
  unlinkSync(ticket)
  const right = await openWindow(entry2, 'second')
  const page2 = right.page, frame2 = right.frame, control2 = right.control
  await waitBoard(frame2, '白板 3')
  assert.ok((await frame2.locator('#cards').innerText()).includes('协作初稿'))

  control2.holdSave = true
  await page2.bringToFront()
  await insertCard(page2, frame2, '乙窗口先写')
  await until(() => control2.held.length > 0, 'second window save is held')

  await page.bringToFront()
  // R-10. The other window has a pending edit and has not seen this lock yet.
  await frame.locator('#boardSensitivity').click()
  await frame.locator('#boardSensitivity[aria-pressed="true"]').waitFor()
  await insertCard(page, frame, '甲窗口先写')
  await saved(frame)
  assert.ok((await frame.locator('#cards').innerText()).includes('甲窗口先写'))

  control2.release()
  await frame2.locator('#notice').filter({ hasText: '在别处改过' }).waitFor()
  assert.ok((await frame2.locator('#notice').innerText()).includes('这里的改动还没存'))
  assert.ok(await frame2.locator('.item.card').filter({ hasText: '乙窗口先写' }).isVisible(), 'the second window keeps its words on screen')
  await frame2.locator('#notice').getByRole('button', { name: '把我这份另存为新白板', exact: true }).click()
  await waitBoard(frame2, '白板 3（这里改的）')
  await saved(frame2)
  assert.deepEqual((await frame2.locator('.item.card .title').allInnerTexts()).sort(), ['协作初稿', '乙窗口先写'].sort())
  await until(() => {
    const mine = boardNamed('白板 3')
    const other = boardNamed('白板 3（这里改的）')
    return mine?.board.cards.some(card => card.title === '甲窗口先写') && other?.board.cards.some(card => card.title === '乙窗口先写')
  }, 'both boards are on disk')
  const original = boardNamed('白板 3'), copy = boardNamed('白板 3（这里改的）')
  assert.equal(copy.sensitivity, 'secret', 'R-10: a conflict copy respects the latest saved lock')
  assert.deepEqual(original.board.cards.map(card => card.title).sort(), ['协作初稿', '甲窗口先写'].sort())
  assert.deepEqual(copy.board.cards.map(card => card.title).sort(), ['协作初稿', '乙窗口先写'].sort())
  await page2.close()

  // S-4, R-1. A failed save says why, keeps the content on screen, and 再试一次 saves it once the worker answers.
  await page.bringToFront()
  control.failSave = true
  await insertCard(page, frame, '存不上也要留在屏幕上')
  await frame.locator('#saved[data-state="failed"]').waitFor()
  assert.match(await frame.locator('#saved').innerText(), /没存上：思维白板的后台程序没有回应。/)
  assert.equal(await frame.locator('#saved button').innerText(), '再试一次')
  assert.ok(await frame.locator('.item.card').filter({ hasText: '存不上也要留在屏幕上' }).isVisible(), 'unsaved content stays on screen')
  control.failSave = false
  await frame.locator('#saved button').click()
  await frame.locator('#saved[data-state="saved"]').waitFor()
  assert.ok(boardNamed('白板 3').board.cards.some(card => card.title === '存不上也要留在屏幕上'), 'retry saved the content')

  // S-6, R-5. Delete this board, see it in 最近删除, put it back with its name and content.
  assert.equal((await boardName(frame).innerText()).trim(), '白板 3')
  await frame.locator('#boardName').click()
  await frame.locator('.boards button.line', { hasText: '删除这块白板' }).click()
  await frame.locator('#say').filter({ hasText: '放进了「最近删除」' }).waitFor()
  await until(async () => (await boardName(frame).innerText()).trim() !== '白板 3', 'another board is opened after delete')
  await saved(frame)
  await frame.locator('#boardName').click()
  await frame.locator('.boards button.line', { hasText: /最近删除/ }).click()
  const kept = frame.locator('.boards .kept').filter({ hasText: '白板 3' })
  await kept.waitFor()
  await kept.getByRole('button', { name: '放回来', exact: true }).click()
  await waitBoard(frame, '白板 3')
  await saved(frame)
  assert.ok(await frame.locator('.item.card').filter({ hasText: '存不上也要留在屏幕上' }).isVisible(), 'restored board keeps its content')

  // S-3, R-9. Mark a card 待确认, see it under 待定, write the conclusion so it becomes 已确认, copy the minutes.
  await frame.locator('.item.card').filter({ hasText: '甲窗口先写' }).click({ position: { x: 20, y: 12 } })
  await frame.locator('#bar').waitFor({ state: 'visible' })
  await frame.locator('#bar button').first().click()
  await frame.locator('.menu button', { hasText: '待确认' }).click()
  await frame.locator('.item.card[data-status="open"]').filter({ hasText: '甲窗口先写' }).waitFor()
  await frame.locator('#do-decide').click()
  await frame.locator('#right').waitFor({ state: 'visible' })
  assert.match(await frame.locator('#right').innerText(), /待定 1/)
  const article = frame.locator('#right article').filter({ hasText: '甲窗口先写' })
  await article.waitFor()
  await article.getByRole('button', { name: '写结论', exact: true }).click()
  const conclusion = '先上线再评估'
  await frame.locator('#right textarea[aria-label="怎么定的"]').fill(conclusion)
  // D-127 / A-188 and Whiteboard R-9. A copied board has the same card IDs, but no drafts from the original.
  const by = frame.locator('#right [aria-label="谁定的，可以不写"]')
  await by.fill('当班同事')
  await saved(frame)
  assert.ok(!JSON.stringify(boardNamed('白板 3').board).includes(conclusion))
  await frame.locator('#boardName').click()
  await frame.locator('.boards button.line', { hasText: '再来一份' }).click()
  await waitBoard(frame, '白板 3 副本')
  await article.getByRole('button', { name: '写结论', exact: true }).click()
  assert.equal(await frame.locator('#right textarea[aria-label="怎么定的"]').inputValue(), '')
  assert.equal(await by.inputValue(), '')
  await frame.locator('#boardName').click()
  await frame.locator('.boards .boardList button span', { hasText: /^白板 3$/ }).click()
  await waitBoard(frame, '白板 3')
  await article.getByRole('button', { name: '写结论', exact: true }).click()
  assert.equal(await frame.locator('#right textarea[aria-label="怎么定的"]').inputValue(), conclusion)
  await by.fill('当班同事和组长')
  await page.locator('#opened').getByRole('button', { name: '关闭白板的页面' }).click()
  await page.locator('#surface .appPane[aria-label="白板"]').waitFor({ state: 'detached' })
  frame = await enter(page)
  await waitBoard(frame, '白板 3')
  await frame.locator('#do-decide').click()
  await article.getByRole('button', { name: '写结论', exact: true }).click()
  assert.equal(await frame.locator('#right textarea[aria-label="怎么定的"]').inputValue(), conclusion)
  assert.equal(await by.inputValue(), '当班同事和组长')
  assert.ok(!JSON.stringify(boardNamed('白板 3').board).includes(conclusion))
  await frame.locator('#right button', { hasText: '定下来' }).click()
  await frame.locator('.item.card[data-status="confirmed"]').filter({ hasText: '甲窗口先写' }).waitFor()
  const confirmed = await frame.locator('#right').innerText()
  assert.match(confirmed, /已定 1/)
  assert.ok(confirmed.includes(conclusion))
  assert.equal(await frame.locator('.item.card').filter({ hasText: '甲窗口先写' }).locator('.status').innerText(), '已确认')
  await frame.locator('#right button', { hasText: '复制纪要' }).click()
  await frame.locator('#say').filter({ hasText: '纪要复制好了' }).waitFor()
  assert.ok(!(await frame.locator('#say').innerText()).includes('没能复制'))
  const clipboard = await page.evaluate(() => navigator.clipboard.readText()).catch(() => '')
  if (clipboard) assert.ok(clipboard.includes(conclusion), 'copied minutes carry the conclusion: ' + clipboard.slice(0, 80))
  await saved(frame)
  assert.equal(boardNamed('白板 3').board.cards.find(card => card.title === '甲窗口先写').decision.by, '当班同事和组长')
  await until(async () => !await frame.locator('body').evaluate(async () => (await window.Longe.draft.read()).exists), 'no draft after the decision is saved')
  await frame.locator('#right button[aria-label="收起待定"]').click()
  await frame.locator('#right').waitFor({ state: 'hidden' })

  // S-3, R-12, T-12. Present an example board section by section and leave with Esc.
  await frame.locator('#boardName').click()
  await frame.locator('.boards button.line', { hasText: '看看示例' }).click()
  await waitBoard(frame, '示例')
  await saved(frame)
  await frame.locator('.frame').nth(2).waitFor()
  await frame.locator('#do-show').click()
  await frame.locator('#showBar').waitFor({ state: 'visible' })
  await until(async () => /先把想法摊开/.test(await frame.locator('#showBar').innerText()) && /1\s*\/\s*3/.test(await frame.locator('#showBar').innerText()), 'first section')
  await frame.locator('#showBar [data-next]').click()
  await until(async () => /再理清步骤/.test(await frame.locator('#showBar').innerText()) && /2\s*\/\s*3/.test(await frame.locator('#showBar').innerText()), 'second section')
  await frame.locator('#showBar [data-next]').click()
  await until(async () => /然后安排下去/.test(await frame.locator('#showBar').innerText()) && /3\s*\/\s*3/.test(await frame.locator('#showBar').innerText()), 'third section')
  assert.equal(await frame.locator('#showBar [data-next]').isDisabled(), true)
  await page.keyboard.press('Escape')
  await frame.locator('#showBar').waitFor({ state: 'hidden' })
  assert.equal(await frame.locator('body').evaluate(el => el.classList.contains('showing')), false)
  await frame.locator('#zoom button[aria-label="看全部"]').click()
  await settleFrame(frame)
  await frame.locator('#say').waitFor({ state: 'hidden', timeout: 6000 })

  // UI 14. Dark and light theme follow Longe's settings; a screenshot of each.
  const setTheme = async (id, theme, file) => {
    await page.locator('#openSettings').click()
    await page.locator('#settingsTab-appearance').click()
    await page.locator(id).click()
    await page.keyboard.press('Escape')
    await page.locator('#settingsPage').waitFor({ state: 'hidden' })
    await frame.locator(`html[data-theme="${theme}"]`).waitFor()
    await settleFrame(frame)
    await page.screenshot({ path: join(report, file) })
  }
  await setTheme('#themeDark', 'dark', 'whiteboard-dark.png')
  await setTheme('#themeLight', 'light', 'whiteboard-light.png')

  assert.deepEqual(outside, [], 'Whiteboard must make zero network requests outside Longe')
  assert.deepEqual(pageErrors, [], 'Whiteboard must have zero uncaught page errors')
  assert.deepEqual(consoleErrors, [], 'Whiteboard must have zero console errors')
})
