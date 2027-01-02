// Shared by the whiteboard page tests (D-128). The page is put together from its sources as PrepareBundledApp does it and
// shown in a sandboxed frame with the policy of a Longe application. Its background program is the one in the signed
// package. There is no Host in between: a test can hold back or refuse any single call.
import assert from 'node:assert/strict'
import { spawn, spawnSync } from 'node:child_process'
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { createInterface } from 'node:readline'
import { root } from '../../tools/lg/client.mjs'

export const chrome = [process.env.CHROME_BIN, process.env.CHROME_PATH, process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH,
  '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome',
  '/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/opt/google/chrome/google-chrome',
  '/usr/bin/chromium', '/usr/bin/chromium-browser'].find(path => path && existsSync(path))
export const POLICY = "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; form-action 'none'; base-uri 'none'"
export const PNG = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8/5+hHgAHggJ/PzWvWQAAAABJRU5ErkJggg=='
export const MOD = process.platform === 'darwin' ? 'Meta' : 'Control'
export const source = name => readFileSync(join(root, name === 'baici.generated.js' ? 'apps/workbench' : 'apps/whiteboard', name), 'utf8')
export const wait = ms => new Promise(done => setTimeout(done, ms))

export async function until(done, what, limit = 15000) {
  for (const end = Date.now() + limit; ;) {
    const value = await done()
    if (value) return value
    assert.ok(Date.now() < end, `Still waiting: ${what}`)
    await wait(40)
  }
}

const whole = () => source('index.html').replace(/\/\* @([\w.-]+) \*\//g, (_, name) => source(name))

let program = null
export function removeProgram() { if (program) rmSync(program, { recursive: true, force: true }); program = null }
function programFolder() {
  if (program) return program
  program = mkdtempSync(join(tmpdir(), 'longe-whiteboard-program-'))
  const unpacked = spawnSync('python3', ['-I', '-m', 'zipfile', '-e', join(root, 'apps/whiteboard-program.zip'), program], { encoding: 'utf8' })
  assert.equal(unpacked.status, 0, unpacked.stderr)
  writeFileSync(join(program, 'Longe.Whiteboard.Worker.runtimeconfig.json'),
    JSON.stringify({ runtimeOptions: { tfm: 'net10.0', framework: { name: 'Microsoft.NETCore.App', version: '10.0.0' } } }))
  return program
}

// The background program, spoken to as the Host does it: one JSON line each way, at most 64 KiB.
export function worker(home = mkdtempSync(join(tmpdir(), 'longe-whiteboard-home-'))) {
  const child = spawn('dotnet', [join(programFolder(), 'Longe.Whiteboard.Worker.dll')], { stdio: ['pipe', 'pipe', 'inherit'] })
  const waiting = new Map(), gone = new Promise(done => child.on('exit', done))
  let next = 1, start
  const ready = new Promise(done => { start = done })
  createInterface({ input: child.stdout }).on('line', line => {
    const answer = JSON.parse(line)
    if (answer.ready) return start()
    const { resolve, reject } = waiting.get(answer.id)
    waiting.delete(answer.id)
    answer.failed ? reject(new Error('PROVIDER_FAILED')) : resolve(answer.output)
  })
  child.stdin.write(JSON.stringify({ longe: 1, home }) + '\n')
  const call = async (operation, input = {}, caller = {}) => {
    await ready
    assert.ok(Buffer.byteLength(JSON.stringify(input)) <= 65536, `${operation}: the call is larger than the Host takes`)
    const id = next++, answer = new Promise((resolve, reject) => waiting.set(id, { resolve, reject }))
    child.stdin.write(JSON.stringify({ id, interface: null, operation, input, ...caller }) + '\n')
    const output = await answer
    assert.ok(Buffer.byteLength(JSON.stringify(output)) <= 65536, `${operation}: the answer is larger than the Host takes`)
    return output
  }
  const send = async (operation, input, value) => {
    const bytes = Buffer.from(JSON.stringify(value))
    for (let offset = 0, upload; ;) {
      const answer = await call(operation, { ...input, ...upload && { upload }, offset, total: bytes.length, chunk: bytes.subarray(offset, offset + 45000).toString('base64') })
      if (answer.next == null) return answer.board
      ;({ upload, next: offset } = answer)
    }
  }
  const row = async name => { const state = await call('state'); return state.boards.find(board => name ? board.name === name : board.id === state.active) }
  // What is on the disk now: { row, frames, cards, edges }.
  const read = async name => {
    const { id } = await row(name), parts = []
    let answer = await call('readBoard', { boardId: id })
    const { board } = answer
    for (parts.push(answer.chunk); answer.next != null; parts.push(answer.chunk)) answer = await call('readBoard', { boardId: id, revision: board.revision, offset: answer.next })
    return { row: board, ...JSON.parse(Buffer.concat(parts.map(part => Buffer.from(part, 'base64')))) }
  }
  return {
    home, call, row, read,
    create: (name, { frames = [], cards = [], edges = [] } = {}) => send('createBoard', { name }, { frames, cards, edges }),
    // As another window would: over the newest revision.
    write: async (name, edit) => { const { row: board, ...content } = await read(name); edit(content); return send('saveBoard', { boardId: board.id, base: board.revision }, content) },
    stop: async ({ keep = false } = {}) => { child.stdin.end(); await gone; if (!keep) rmSync(home, { recursive: true, force: true }) }
  }
}

export const card = (id, title, x, y, more = {}) => ({ id, kind: 'card', x, y, w: 264, h: 40, title, body: '', status: '', owner: '', parentId: '', color: '', ...more })

// One window with the whiteboard in it. `it.before(operation, input)` sees every call first: a word it returns becomes a
// refusal, 'throw' a program that does not answer, and a promise holds the call back.
export async function open(browser, t, back, { width = 1400, height = 860 } = {}) {
  const it = { before: null }, problems = []
  const server = createServer((request, response) => {
    response.setHeader('content-type', 'text/html; charset=utf-8')
    if (!request.url.startsWith('/app')) return response.end('<body style="margin:0"><iframe name="app" sandbox="allow-scripts" src="/app" style="border:0;width:100vw;height:100vh;display:block"></iframe>')
    response.setHeader('content-security-policy', POLICY)
    response.end(whole().replace('<head>', `<head><script>window.Longe={theme:'light',checking:false,signal:new AbortController().signal,ready(){window.isReady=true},worker:(operation,input)=>window.askWorker(operation,input)}
      window.told=[];addEventListener('DOMContentLoaded',()=>{const bar=document.querySelector('#say');new MutationObserver(()=>{if(!bar.hidden)told.push(bar.textContent)}).observe(bar,{childList:true,attributes:true})})</script>`))
  })
  await new Promise(done => server.listen(0, '127.0.0.1', done))
  const origin = `http://127.0.0.1:${server.address().port}`, page = await browser.newPage({ viewport: { width, height } })
  t.after(async () => { await page.close(); server.close() })
  page.setDefaultTimeout(15000)
  page.on('pageerror', error => problems.push(String(error.stack || error)))
  page.on('console', message => { if (message.type() === 'error') problems.push(message.text()) })
  // Only what the policy lets through comes this far.
  await page.route(url => url.origin !== origin && !/^(data|about):$/.test(url.protocol), route => { problems.push('asked for ' + route.request().url()); return route.abort() })
  await page.exposeBinding('askWorker', async (_, operation, input) => {
    const word = await it.before?.(operation, input)
    if (word === 'throw') throw new Error('PROVIDER_FAILED')
    return word ? { refused: word } : back.call(operation, input)
  })
  await page.goto(origin)
  const app = page.frame('app')
  await app.waitForFunction(() => window.isReady && (document.querySelector('#saved').dataset.state === 'saved' || document.querySelector('.closedCard')))
  const focused = () => app.evaluate(() => { const at = document.activeElement; return { id: at.id, tag: at.tagName, label: at.getAttribute('aria-label') || at.textContent.trim().slice(0, 40), inside: at.closest('[id]')?.id || '' } })
  const transfer = (type, { data = {}, files = [], at = [500, 400] }) => app.evaluate(([type, data, files, [clientX, clientY]]) => {
    const carried = new DataTransfer(), stage = document.querySelector('#stage')
    for (const [kind, text] of Object.entries(data)) carried.setData(kind, text)
    for (const { name, kind = '', text, base64 = '', times = 1 } of files) carried.items.add(new File(text !== undefined ? [text.repeat(times)] : [Uint8Array.from(atob(base64), char => char.charCodeAt(0))], name, { type: kind }))
    const props = { bubbles: true, cancelable: true }
    if (type === 'drop') stage.dispatchEvent(new DragEvent('drop', { ...props, dataTransfer: carried, clientX, clientY }))
    else (document.activeElement?.matches('textarea,input') ? document.activeElement : stage).dispatchEvent(new ClipboardEvent('paste', { ...props, clipboardData: carried }))
  }, [type, data, files, at])
  Object.assign(it, {
    page, app, problems, focused,
    key: async (...keys) => { for (const key of keys) await page.keyboard.press(key) },
    type: text => page.keyboard.type(text),
    canvas: () => app.evaluate(() => document.querySelector('#stage').focus()),
    // What was said since the last time, also when it is gone from the screen again.
    heard: words => until(() => app.evaluate(([text, source]) => {
      const at = window.told.findIndex(one => source ? new RegExp(source).test(one) : one.includes(text))
      return at >= 0 && !!window.told.splice(0, at + 1)
    }, [String(words), words.source]), `to be told ${words}`),
    // Drawn, and nothing gliding any more: only then places can be measured.
    rest: async () => {
      await app.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))))
      await until(() => app.evaluate(() => !document.querySelector('#world').getAnimations().length), 'the canvas to rest')
    },
    saved: () => app.waitForFunction(() => document.querySelector('#saved').dataset.state === 'saved'),
    stored: async name => { await it.saved(); return back.read(name) },
    named: name => app.waitForFunction(name => document.querySelector('#boardName b').textContent === name, name),
    choose: async name => { await app.click('#boardName'); await app.locator('.boards button.line', { hasText: name }).first().click() },
    write: async (x, y, text) => { await page.mouse.dblclick(x, y); await page.keyboard.type(text); await page.keyboard.press('Escape') },
    // Drawn again in between, a place has no size for a moment.
    box: (selector, hasText) => until(() => app.locator(selector, hasText ? { hasText } : {}).first().boundingBox(), `the place of ${selector}`),
    paste: options => transfer('paste', options),
    drop: options => transfer('drop', options)
  })
  // S-1. The worker can reply before Chromium has painted the sandboxed frame. Until then a raw
  // mouse double-click can land on the outer iframe and never reach the stage.
  await it.rest()
  return it
}
