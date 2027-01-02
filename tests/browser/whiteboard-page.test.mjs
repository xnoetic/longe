import assert from 'node:assert/strict'
import { readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import { after, before, test } from 'node:test'
import { chromium } from 'playwright-core'
import { whiteboardSeed } from '../../tools/lg/whiteboard.mjs'
import { MOD, PNG, card, chrome, open, removeProgram, until, wait, worker } from './whiteboard-harness.mjs'

// Whiteboard R-1 to R-9, R-13 and UI 12 (D-128). The page with the signed background program and without a Host, so that
// single calls can be held back: what happens while something is being saved, read or put down, at the limits, with an
// input method, and with the keyboard alone. whiteboard.test.mjs goes through the same page in the real product.
let browser
before(async () => { assert.ok(chrome, 'The local machine needs a system Chrome or Chromium binary'); browser = await chromium.launch({ executablePath: chrome, headless: true, args: ['--disable-background-networking'] }) })
after(async () => { await browser?.close(); removeProgram() })

// Boards are [name, content]; the last one is the one that opens.
async function start(t, boards = [['甲', {}]], options) {
  const back = worker()
  t.after(() => back.stop())
  let last
  for (const [name, content] of boards) last = await back.create(name, content)
  await back.call('setActive', { boardId: last.id })
  return Object.assign(await open(browser, t, back, options), { back })
}
const picture = { name: '图.png', kind: 'image/png', base64: PNG }
const titles = content => content.cards.map(one => one.title)
// Lets a call wait until the test says go.
function hold(it, wanted) {
  const held = []
  it.before = operation => operation === wanted ? new Promise(done => held.push(done)) : null
  return { reached: () => until(() => held.length, `a held ${wanted}`), go: () => { it.before = null; for (const done of held) done() } }
}

test('R-10: a late lock reply stays on its board and the next one stays public', async t => {
  const it = await start(t, [['乙', {}], ['甲', {}]]), change = hold(it, 'setSensitivity')
  const lock = it.app.locator('#boardSensitivity')
  await lock.click()
  await change.reached()
  await it.choose('乙')
  await it.named('乙')
  change.go()
  await until(async () => (await it.back.row('甲')).sensitivity === 'secret', 'the first board to be locked')
  await until(async () => {
    await it.app.click('#boardName')
    const updated = await it.app.locator('.boards button.line', { hasText: '甲' }).locator('.localTag').isVisible()
    await it.key('Escape')
    return updated
  }, 'the original row to show its lock')
  assert.equal(await lock.getAttribute('aria-pressed'), 'false')
  assert.equal((await it.back.row('乙')).sensitivity, 'public')
})

test('R-10: a lock changed in Settings updates even while the editor is saving', async t => {
  const it = await start(t), saving = hold(it, 'saveBoard')
  await it.write(500, 300, '编辑器里的草稿')
  await saving.reached()
  const { id } = await it.back.row('甲')
  await it.back.call('setSensitivity', { boardId: id, sensitivity: 'secret' })
  await it.app.evaluate(() => dispatchEvent(new CustomEvent('longe:workspace', { detail: { agentAccessChanged: true } })))
  await it.app.locator('#boardSensitivity[aria-pressed="true"]').waitFor()
  saving.go()
  const saved = await it.stored('甲')
  assert.equal(saved.row.sensitivity, 'secret')
  assert.deepEqual(titles(saved), ['编辑器里的草稿'])
})

test('R-10: an explicit copy starts locked and a blank board still starts public', async t => {
  const it = await start(t)
  await it.app.click('#boardSensitivity')
  await it.app.locator('#boardSensitivity[aria-pressed="true"]').waitFor()
  await it.choose('再来一份')
  await it.named('甲 副本')
  assert.equal((await it.back.row('甲 副本')).sensitivity, 'secret')
  assert.equal(await it.app.locator('#boardSensitivity').getAttribute('aria-pressed'), 'true')
  await it.choose('新建空白白板')
  await it.named('白板 1')
  assert.equal((await it.back.row('白板 1')).sensitivity, 'public')
})

test('R-1: it says saved only once the program has the words, and another board waits for that', async t => {
  const it = await start(t, [['乙', { cards: [card('b', '乙的卡片', 0, 0)] }], ['甲', {}]]), saving = hold(it, 'saveBoard')
  await it.write(500, 300, '还在路上')
  await saving.reached()
  const states = []
  for (let n = 0; n < 14; n++) { states.push(await it.app.evaluate(() => { const box = document.querySelector('#saved'); return `${box.dataset.state} ${box.textContent}` })); await wait(100) }
  assert.ok(states.every(state => state.startsWith('saving')), states.join(' | '))
  assert.match(states.at(-1), /正在保存…/)
  await it.choose('乙')
  await wait(300)
  assert.equal(await it.app.locator('#boardName b').innerText(), '甲')
  saving.go()
  await it.named('乙')
  assert.deepEqual([titles(await it.stored('甲')), titles(await it.stored('乙'))], [['还在路上'], ['乙的卡片']])
  assert.deepEqual(it.problems, [])
})

test('R-1: what is written while another board is being read stays with its own', async t => {
  const it = await start(t, [['乙', { cards: [card('b', '乙的卡片', 0, 0)] }], ['甲', {}]]), reading = hold(it, 'readBoard')
  await it.choose('乙')
  await reading.reached()
  await it.write(500, 300, '趁这一会儿写的')
  reading.go()
  await it.named('乙')
  assert.deepEqual([titles(await it.stored('甲')), titles(await it.stored('乙'))], [['趁这一会儿写的'], ['乙的卡片']])
})

test('R-1: a file put down just before switching does not land on the other board', async t => {
  const it = await start(t, [['乙', {}], ['甲', {}]]), carrying = hold(it, 'saveAsset')
  await it.drop({ files: [picture, { ...picture, name: '第二张.png' }] })
  await carrying.reached()
  await it.choose('乙')
  await it.named('乙')
  carrying.go()
  await it.heard(/换了白板，有 2 份没有放进来/)
  assert.deepEqual([(await it.stored('甲')).cards, (await it.stored('乙')).cards], [[], []])
})

test('R-1, R-5: releasing a drag after switching cannot put the old board in undo', async t => {
  const it = await start(t, [['乙', { cards: [card('b', '乙的卡片', 0, 0)] }], ['甲', { cards: [card('a', '甲的卡片', 0, 0)] }]])
  const reading = hold(it, 'readBoard')
  await it.choose('乙')
  await reading.reached()
  const { x, y } = await it.box('.item')
  await it.page.mouse.move(x + 30, y + 15)
  await it.page.mouse.down()
  await it.page.mouse.move(x + 90, y + 60)
  reading.go()
  await it.named('乙')
  await it.page.mouse.up()
  await it.canvas()
  await it.key(`${MOD}+z`)
  assert.deepEqual(titles(await it.stored('乙')), ['乙的卡片'])
  assert.deepEqual(titles(await it.stored('甲')), ['甲的卡片'])
  assert.deepEqual(it.problems, [])
})

test('R-1, R-3: a delayed rename cannot relabel the board opened since', async t => {
  const it = await start(t, [['乙', {}], ['甲', {}]]), rename = hold(it, 'renameBoard')
  await it.choose('改名')
  await it.app.locator('.boards input').fill('新名字')
  await it.key('Enter')
  await rename.reached()
  await it.key('Escape')
  await it.choose('乙')
  await it.named('乙')
  rename.go()
  await until(() => it.back.row('新名字'), 'renamed the first board')
  await it.rest()
  assert.equal(await it.app.locator('#boardName b').innerText(), '乙')
  assert.deepEqual(it.problems, [])
})

test('R-3: a conflict can only be resolved once, with the draft kept on failure', async t => {
  const it = await start(t), copy = it.app.locator('#notice .primary')
  await it.back.write('甲', board => board.cards.push(card('a', '那边的', 0, 0)))
  await it.write(450, 300, '这边的')
  await copy.waitFor()
  it.before = operation => operation === 'createBoard' ? 'full' : null
  await copy.click()
  await it.heard(/已经有一百块白板/)
  await it.write(800, 600, '又一张')
  const saving = hold(it, 'createBoard')
  await copy.click()
  await saving.reached()
  await copy.evaluate(button => button.click())
  await it.write(260, 560, '另存还没结束')
  assert.equal(await it.app.locator('.item').count(), 2)
  saving.go()
  await it.named('甲（这里改的）')
  assert.deepEqual(titles(await it.stored('甲（这里改的）')), ['这边的', '又一张'])
  assert.deepEqual(titles(await it.stored('甲')), ['那边的'])
  assert.equal((await it.back.call('state')).boards.length, 2)
  assert.deepEqual(it.problems, [])
})

test('R-3, R-5: a successful retry after restore dismisses the missing-board actions', async t => {
  const it = await start(t), { id: boardId } = await it.back.row('甲')
  await it.back.call('deleteBoard', { boardId })
  await it.write(450, 300, '在这里写的')
  const notice = it.app.locator('#notice')
  await notice.waitFor()
  await it.back.call('restoreBoard', { boardId })
  await it.app.locator('#saved button').click()
  assert.deepEqual(titles(await it.stored('甲')), ['在这里写的'])
  assert.equal(await notice.isVisible(), false)
  assert.deepEqual(it.problems, [])
})

test('R-1, R-5: deleting the last board blocks edits until the new blank board is ready', async t => {
  const it = await start(t), deleting = hold(it, 'deleteBoard')
  await it.choose('删除这块白板')
  await deleting.reached()
  await it.write(450, 300, '删除中')
  assert.equal(await it.app.locator('.item').count(), 0)
  deleting.go()
  await it.named('白板 1')
  await it.write(400, 400, '新白板')
  assert.deepEqual(titles(await it.stored('白板 1')), ['新白板'])
  assert.deepEqual(it.problems, [])
})

test('R-3: the selection toolbar edits the current revision after a refresh', async t => {
  const it = await start(t, [['甲', { cards: [card('a', '原来', 0, 0)] }]])
  await it.app.click('.item')
  await it.back.write('甲', board => { board.cards[0].title = '别处改过' })
  await it.app.evaluate(() => dispatchEvent(new Event('focus')))
  await it.app.locator('.item', { hasText: '别处改过' }).waitFor()
  await it.app.click('#bar [data-key="status"]')
  await it.app.locator('.menu button', { hasText: '讨论中' }).click()
  assert.equal((await it.stored('甲')).cards[0].status, 'discussing')
})

test('R-3: what was saved elsewhere replaces this, and undo does not bring the old one back', async t => {
  const it = await start(t, [['甲', { cards: [card('a', '原来就有', 0, 0)] }]])
  await it.write(500, 600, '这边写的')
  await it.saved()
  await it.back.write('甲', content => { content.cards.push(card('c', '那边写的', 600, 0)) })
  await it.app.evaluate(() => dispatchEvent(new Event('focus')))
  await it.app.locator('.item', { hasText: '那边写的' }).waitFor()
  await it.canvas()
  await it.key(`${MOD}+z`)
  await it.heard(/没有可以撤销的了/)
  assert.deepEqual(titles(await it.stored('甲')), ['原来就有', '这边写的', '那边写的'])
})

test('R-3: after another window saved, what is typed beside the canvas goes to the board that is there now', async t => {
  const it = await start(t, [['甲', { cards: [card('a', '一张', 0, 0, { status: 'open' })] }]])
  const elsewhere = async title => {
    await it.saved()
    await it.back.write('甲', content => { content.cards.push(card(`c${content.cards.length}`, title, 0, 200 * content.cards.length)) })
    await it.app.evaluate(() => dispatchEvent(new Event('focus')))
    await it.app.locator('.item', { hasText: title }).waitFor()
  }
  const spot = await it.box('.item', '一张')
  await it.page.mouse.click(spot.x + 60, spot.y + 12)
  await it.key('e')
  await it.app.locator('#right [aria-label="正文"]').focus()
  await elsewhere('那边写的')
  assert.equal((await it.focused()).label, '正文')
  await it.type('接着写')
  assert.equal((await it.stored('甲')).cards[0].body, '接着写')
  // A menu that was open belongs to the cards from before.
  await it.canvas()
  await it.key('.')
  await it.app.locator('.menu').waitFor()
  await elsewhere('又一张')
  assert.equal(await it.app.locator('.menu').count(), 0)
  assert.equal((await it.focused()).id, 'stage')
  assert.deepEqual(it.problems, [])
})

test('R-2: items that are not known stay in a board of their own before the first change is saved', async t => {
  const unknown = { ...card('y', '后来才有的一种', 0, 200), kind: 'mindmap' }
  const it = await start(t, [['甲', { cards: [card('a', '一张', 0, 0), unknown] }]]), row = await it.back.row('甲')
  await it.heard(/有 1 项认不出，没有显示/)
  await it.app.click('#boardSensitivity')
  await it.app.locator('#boardSensitivity[aria-pressed="true"]').waitFor()
  // The copy cannot be made: then nothing is written over the board either.
  it.before = operation => operation === 'copyBoard' ? 'full' : null
  await it.write(500, 600, '新写的')
  await until(async () => /没存上：已经有一百块白板了/.test(await it.app.locator('#saved').innerText()), 'the reason')
  assert.equal((await it.back.row('甲')).revision, row.revision)
  // Then the copy, and somebody else is first on the board itself: the same original is not copied twice.
  let copies = 0
  it.before = operation => { copies += operation === 'copyBoard'; return operation === 'saveBoard' ? 'conflict' : null }
  await it.heard(/原来的样子留在「甲（原样）」里/)
  await it.app.locator('#notice button', { hasText: '用那边的' }).click()
  await it.app.locator('#notice').waitFor({ state: 'hidden' })
  await it.heard(/有 1 项认不出，没有显示/)
  it.before = operation => { copies += operation === 'copyBoard' }
  await it.write(500, 600, '新写的')
  await it.saved()
  assert.equal(copies, 1)
  assert.equal((await it.back.row('甲（原样）')).sensitivity, 'secret', 'R-10: automatic copies must keep the lock')
  assert.deepEqual([titles(await it.back.read('甲')), titles(await it.back.read('甲（原样）'))], [['一张', '新写的'], ['一张', '后来才有的一种']])
  await it.write(500, 700, '再写一张')
  await it.saved()
  assert.equal((await it.back.call('state')).boards.length, 2)
})

test('R-2: a board that cannot be read is neither shown empty nor written over', async t => {
  const first = worker()
  await first.create('好的', {})
  const { id } = await first.create('坏的', { cards: [card('a', '要紧的内容', 0, 0)] }), file = join(first.home, 'boards', `${id}.json`)
  await first.call('setActive', { boardId: id })
  await first.stop({ keep: true })
  const broken = readFileSync(file, 'utf8').slice(0, -20)
  writeFileSync(file, broken)
  const back = worker(first.home)
  t.after(() => back.stop())
  const it = await open(browser, t, back)
  assert.match(await it.app.locator('.closedCard').innerText(), /读不出来[\s\S]*没有拿空白板顶替/)
  await it.page.mouse.dblclick(300, 700)
  await it.type('c')
  await it.drop({ files: [picture] })
  await wait(700)
  assert.equal(await it.app.locator('.item').count(), 0)
  assert.equal(readFileSync(file, 'utf8'), broken)
  await it.choose('好的')
  await it.named('好的')
  await it.write(500, 300, '别的照常用')
  assert.deepEqual(titles(await it.stored('好的')), ['别的照常用'])
})

test('R-6: at two thousand items nothing more goes on, by any way in', async t => {
  // Lines count too and cost little to draw.
  const cards = [card('a', '左', 0, 0), card('b', '右', 700, 0)], edges = Array.from({ length: 1997 }, (_, n) => ({ id: `e${n}`, from: 'a', to: 'b', label: '', color: '' }))
  const it = await start(t, [['满', { cards, edges }]]), refused = async work => { await work(); await it.heard(/最多两千项/); assert.equal(await it.app.locator('.item').count(), 3) }
  await it.write(500, 650, '第两千项')
  await refused(() => it.page.mouse.dblclick(900, 700))
  await refused(() => it.paste({ data: { 'text/plain': '再贴一张' } }))
  await refused(() => it.drop({ files: [picture] }))
  await it.canvas()
  // A copy brings the lines along, and they count.
  await refused(() => it.key(`${MOD}+z`, 'Escape', `${MOD}+a`, `${MOD}+d`).then(() => it.write(500, 650, '第两千项')).then(() => it.key('Escape', `${MOD}+a`, `${MOD}+d`)))
  await refused(async () => { await it.key('.'); await it.app.locator('.menu button', { hasText: '加到待办清单' }).click() })
  assert.equal((await it.stored('满')).cards.length, 3)
  assert.deepEqual(it.problems, [])
})

test('R-6: at each limit it says which one and what helps', async t => {
  const it = await start(t)
  await it.drop({ files: [{ name: '太大.txt', text: 'x', times: 20 * 1048576 + 1 }] })
  await it.heard(/「太大.txt」有 20.0 MB，一份最多 20 MB。/)
  await it.app.click('#boardName')
  await it.app.locator('.boards button', { hasText: '改名' }).click()
  await it.app.locator('.boards input').fill('很'.repeat(61))
  await it.key('Enter')
  await it.heard(/名字要有一到六十个字/)
  await it.key('Escape')
  it.before = operation => operation === 'createBoard' ? 'full' : null
  await it.choose('新建空白白板')
  await it.heard(/已经有一百块白板了。先删掉几块不用的。/)
  it.before = operation => operation === 'saveBoard' ? 'too_large' : null
  await it.write(500, 300, '再多就放不下了')
  await until(async () => /没存上：这块白板超过 8 MB 了。把一部分内容挪到另一块白板。/.test(await it.app.locator('#saved').innerText()), 'the reason')
  assert.equal(await it.app.locator('#boardName b').innerText(), '甲')
})

// S-2, A-14: sample the first frame, before Playwright can retry a stale assertion or blur the editor.
async function firstTableFrame(button) {
  return button.evaluate(node => new Promise(done => {
    requestAnimationFrame(() => done([...document.querySelectorAll('.item.table tr')].map(row => [...row.cells].map(cell => cell.textContent))))
    node.click()
  }))
}

test('S-2, R-1, R-5: a column disappears on the first frame even while editing another cell', async t => {
  const it = await start(t), { app } = it
  await it.paste({ data: { 'text/plain': '城市\t人口\t面积\n北京\t2189\t16410\n上海\t2487\t6340' } })
  await app.dblclick('[data-cell="0:2"]')
  await it.type('!')
  const saving = hold(it, 'saveBoard')
  await app.click('[data-cell="-1:1"]', { button: 'right' })
  const frame = await firstTableFrame(app.getByRole('menuitem', { name: '删掉这一列' }))
  assert.deepEqual(frame, [['城市', '面积'], ['北京', '16410!'], ['上海', '6340']])
  assert.equal(await app.locator('.cellEdit').count(), 0)
  await saving.reached()
  saving.go()
  await it.key(`${MOD}+z`)
  await it.rest()
  assert.deepEqual(await app.locator('tbody tr').first().locator('td').allTextContents(), ['北京', '2189', '16410!'])
  await it.key(`${MOD}+Shift+z`)
  const [table] = (await it.stored('甲')).cards
  assert.deepEqual([table.cols, ...table.rows], frame)
  assert.deepEqual(it.problems, [])
})

test('S-2, A-14: details follow the clicked cell and structural edits never keep a stale editor', async t => {
  const it = await start(t), { app } = it
  await it.paste({ data: { 'text/plain': '城市\t人口\n北京\t2189' } })
  await it.canvas()
  await it.key('e')
  await app.dblclick('[data-cell="0:0"]')
  await app.click('[data-cell="0:1"]', { button: 'right' })
  await it.key('Escape')
  const move = name => firstTableFrame(app.locator('#right').getByRole('button', { name, exact: true }))
  assert.deepEqual(await move('这一列往左'), [['人口', '城市'], ['2189', '北京']])
  assert.deepEqual(await move('删掉这一列'), [['城市'], ['北京']])
  await app.dblclick('[data-cell="0:0"]')
  assert.equal(await app.locator('.moves button', { hasText: '删掉这一列' }).count(), 0)
  assert.deepEqual(await move('删掉这一行'), [['城市']])
  assert.deepEqual(it.problems, [])
})

test('R-1, A-13, A-14: locking, converting, or dismissing menus during editing updates immediately without stale editors', async t => {
  const it = await start(t, [['甲', { cards: [
    card('a', '卡片', 0, 0, { body: '正文' }),
    card('t', '表格', 400, 0, { kind: 'table', w: 420, cols: ['甲', '乙'], rows: [['一', '二']] })
  ] }]]), { app } = it
  // Dismissing a context menu by clicking another cell on the same table must close the editor and restore the toolbar.
  await app.dblclick('[data-cell="0:0"]')
  await app.click('[data-cell="0:1"]', { button: 'right' })
  await app.locator('.menu').waitFor()
  await app.click('[data-cell="0:1"]')
  await it.rest()
  assert.equal(await app.locator('.cellEdit').count(), 0)
  assert.equal(await app.locator('#bar').isVisible(), true)
  // Locking via context menu while editing must end editing immediately and block further typing.
  await app.dblclick('[data-cell="0:0"]')
  await app.click('[data-cell="0:1"]', { button: 'right' })
  await app.getByRole('menuitem', { name: '锁定' }).click()
  assert.equal(await app.locator('.cellEdit').count(), 0)
  assert.equal(await app.locator('[data-id="t"] .locked').count(), 1)
  await it.type('不该写进去')
  assert.deepEqual((await it.stored('甲')).cards.find(one => one.id === 't').rows, [['一', '二']])
  // Changing color from Details dropdown while editing a card must close the editor and apply the color on screen.
  await app.click('[data-id="a"]')
  await it.canvas()
  await it.key('e')
  await app.dblclick('[data-id="a"]')
  await app.locator('#right [data-key="颜色"]').click()
  await app.getByRole('menuitemradio', { name: '绿' }).click()
  await it.rest()
  assert.equal(await app.locator('[data-id="a"] textarea').count(), 0)
  assert.equal(await app.locator('[data-id="a"]').getAttribute('data-color'), 'green')
  // Converting card -> note via context menu while editing must not keep a detached textarea alive.
  await app.dblclick('[data-id="a"]')
  const box = await it.box('[data-id="a"]')
  await it.page.mouse.click(box.x + 6, box.y + 6, { button: 'right' })
  await app.getByRole('menuitem', { name: '改成便签' }).click()
  assert.equal(await app.locator('[data-id="a"] textarea').count(), 0)
  assert.equal(await app.locator('[data-id="a"].note').count(), 1)
  await it.type('失联输入')
  const savedCard = (await it.stored('甲')).cards.find(one => one.id === 'a')
  assert.equal(savedCard.kind, 'note')
  assert.doesNotMatch(savedCard.body, /失联输入/)
  assert.deepEqual(it.problems, [])
})

test('R-1, S-3: checking or filtering a todo list while editing a row updates on the first frame', async t => {
  const it = await start(t, [['甲', { cards: [card('l', '清单', 0, 0, { kind: 'todo', w: 340, items: [{ text: '买票' }, { text: '借场地' }] })] }]]), { app } = it
  await app.locator('.item.todo .rowText').first().dblclick()
  await it.type('!')
  const checked = await app.locator('.item.todo li').nth(1).locator('.tick').evaluate(node => new Promise(done => {
    requestAnimationFrame(() => done({
      checked: document.querySelectorAll('.item.todo .tick')[1]?.getAttribute('aria-checked'),
      count: document.querySelector('.item.todo .count')?.textContent,
      editing: document.querySelectorAll('.rowEdit').length
    }))
    node.click()
  }))
  assert.deepEqual(checked, { checked: 'true', count: '1 / 2', editing: 0 })
  await app.locator('.item.todo .rowText').first().dblclick()
  const filtered = await app.locator('.item.todo [data-key="filter"]').evaluate(node => new Promise(done => {
    requestAnimationFrame(() => done({
      rows: document.querySelectorAll('.item.todo .rows li').length,
      label: document.querySelector('.item.todo [data-key="filter"]')?.textContent,
      editing: document.querySelectorAll('.rowEdit').length
    }))
    node.click()
  }))
  assert.deepEqual(filtered, { rows: 1, label: '全部', editing: 0 })
  const [list] = (await it.stored('甲')).cards
  assert.deepEqual(list.items.map(one => [one.text, !!one.done]), [['买票!', false], ['借场地', true]])
  assert.equal(list.open, true)
  assert.deepEqual(it.problems, [])
})

// A real press blurs the editor before the click. Give the browser a chance to repaint in between.
async function pressAcrossPaint(it, button, cancel = false) {
  await button.hover()
  await it.page.mouse.down()
  await it.rest()
  if (cancel) await it.page.mouse.move(10, 200)
  await it.page.mouse.up()
  await it.rest()
}

test('S-2, A-14: a single press adds a column or row even when the editor blurs before release', async t => {
  const it = await start(t), { app } = it
  await it.paste({ data: { 'text/plain': '城市\t人口\n北京\t2189' } })
  await app.dblclick('[data-cell="0:0"]')
  await it.type('市')
  const add = key => app.locator('.table [data-key="' + key + '"]')
  await pressAcrossPaint(it, add('addCol'))
  assert.equal(await app.locator('th').count(), 3)
  assert.equal((await it.focused()).label, '第 3 列的名字')
  await it.type('面积')
  await pressAcrossPaint(it, add('addRow'))
  assert.equal((await it.focused()).label, '第 2 行，城市')
  await it.type('上海')
  await pressAcrossPaint(it, add('addCol'), true)
  assert.equal(await app.locator('.cellEdit').count(), 0)
  const [table] = (await it.stored('甲')).cards
  assert.deepEqual([table.cols, ...table.rows], [['城市', '人口', '面积'], ['北京市', '2189', ''], ['上海', '', '']])
  assert.deepEqual(it.problems, [])
})

test('S-3, A-13, A-14: a single press checks or filters tasks across the editor blur', async t => {
  const it = await start(t, [['甲', { cards: [card('l', '清单', 0, 0, { kind: 'todo', items: [{ text: '买票' }, { text: '借场地' }] })] }]]), { app } = it
  const editFirst = () => app.locator('.todo .rowText').first().dblclick()
  await editFirst()
  await it.type('!')
  await pressAcrossPaint(it, app.locator('.todo .tick').nth(1))
  assert.equal(await app.locator('.todo .count').textContent(), '1 / 2')
  assert.equal((await it.focused()).label, '借场地')
  await editFirst()
  await pressAcrossPaint(it, app.locator('.todo [data-key="filter"]'))
  assert.deepEqual(await app.locator('.todo .rowText').allTextContents(), ['买票!'])
  assert.equal((await it.focused()).label, '全部')
  assert.deepEqual(it.problems, [])
})

test('S-2, R-13, A-14: a new column stays clear of a neighbouring card without moving either card', async t => {
  const it = await start(t, [['甲', { cards: [
    card('t', '进度', 0, 0, { kind: 'table', w: 430, cols: ['一', '二', '三', '四', '五'], rows: [] }),
    card('n', '清单', 446, 0, { locked: true })
  ] }]])
  await it.app.click('.table [data-key="addCol"]')
  await it.type('备注')
  const table = await it.box('.table'), next = await it.box('[data-id="n"]')
  assert.ok(table.x + table.width <= next.x, 'the new column must stay visible')
  const [grid, neighbour] = (await it.stored('甲')).cards
  assert.deepEqual([grid.x, neighbour.x, grid.cols.at(-1)], [0, 446, '备注'])
})

test('S-2, A-14: a recent import notice cannot cover the table menu', async t => {
  const it = await start(t, [['甲', {}]], { width: 1120, height: 640 }), { app } = it
  const table = card('t', '进度', 0, 0, { kind: 'table', w: 430, cols: ['任务', '负责人', '状态'], rows: [['核对讲义', '小华', '未完成']] })
  await it.paste({ data: { 'text/plain': JSON.stringify({ name: '读书会准备', cards: [table] }) } })
  await it.named('读书会准备')
  await app.click('[data-cell="-1:1"]', { button: 'right' })
  const covered = await app.locator('.menuPop').evaluate(async pop => {
    await Promise.all(pop.getAnimations().map(anim => anim.finished))
    const menu = pop.getBoundingClientRect(), notice = document.querySelector('#say').getBoundingClientRect()
    const left = Math.max(menu.left, notice.left), right = Math.min(menu.right, notice.right)
    const top = Math.max(menu.top, notice.top), bottom = Math.min(menu.bottom, notice.bottom)
    return left < right && top < bottom && !pop.contains(document.elementFromPoint((left + right) / 2, (top + bottom) / 2))
  })
  assert.equal(covered, false)
  await app.getByRole('menuitem', { name: '删掉这一列' }).click()
  assert.deepEqual(await app.locator('th').allTextContents(), ['任务', '状态'])
})

test('S-2, A-17: quotes inside cells preserve the rest of the table, including negative statuses', async t => {
  const it = await start(t)
  await it.paste({ data: { 'text/plain': '型号\t状态\n屏幕 15"\t未完成\n"甲\n乙"\t未通过\n键盘\t已完成' } })
  const [table] = (await it.stored('甲')).cards
  assert.deepEqual(table.rows, [['屏幕 15"', '未完成'], ['甲\n乙', '未通过'], ['键盘', '已完成']])
  assert.deepEqual(await it.app.locator('td .state').evaluateAll(nodes => nodes.map(node => node.dataset.state)), ['wait', 'bad', 'ok'])
})

test('S-8, R-8: a matching id in an imported board does not borrow the current height', async t => {
  const it = await start(t, [['甲', { cards: [card('x', '当前', 0, 0)] }]])
  await it.paste({ data: { 'text/plain': JSON.stringify({ name: '带来的', cards: [card('x', '带来的', 0, 0, { h: 190 })] }) } })
  await it.named('带来的')
  assert.equal((await it.stored('带来的')).cards[0].h, 190)
})

test('S-2, R-6: every column of a pasted table stays, also under a short first row', async t => {
  const it = await start(t)
  await it.paste({ data: { 'text/plain': '一季度\n城市\t人口\t面积\n北京\t2189\t16410\n' } })
  await it.app.locator('.item.table').waitFor()
  const [table] = (await it.stored('甲')).cards
  assert.deepEqual([table.cols, table.rows], [['一季度', '', ''], [['城市', '人口', '面积'], ['北京', '2189', '16410']]])
})

test('R-8: a dropped board becomes a new one, and what came with it stays here', async t => {
  const it = await start(t), foreign = { name: '别处的', board: { cards: [card('x', '带来的', 0, 0), { id: 'y', kind: '没见过', x: 0, y: 0 }, { ...card('t', '', 400, 0), kind: 'table', cols: ['一'], rows: [['1', '2', '3']] }] } }
  await it.drop({ files: [{ name: '别处的.json', text: JSON.stringify(foreign) }, picture] })
  await it.named('别处的')
  await it.heard(/有 1 项没有带进来/)
  const brought = await it.stored('别处的')
  assert.deepEqual([titles(brought), brought.cards[1].rows], [['带来的', ''], [['1', '2', '3']]])
  assert.deepEqual((await it.stored('甲')).cards.map(one => one.kind), ['image'])
  // The same name is not used twice.
  await it.drop({ files: [{ name: '别处的.json', text: JSON.stringify(foreign) }] })
  await it.named('别处的 2')
  // Numbers do as names of the things on it, and nothing hangs under one that has no name.
  await it.drop({ files: [{ name: '编号.json', text: JSON.stringify({ cards: [{ ...card(1, '上级', 0, 0) }, { ...card(2, '下级', 400, 0), parentId: 1 }, card('', '没有编号', 0, 300)], edges: [{ id: 3, from: 1, to: 2 }] }) }] })
  await it.named('编号')
  const { cards, edges } = await it.stored('编号'), at = title => cards.find(one => one.title === title)
  assert.deepEqual([at('下级').parentId, at('上级').parentId, at('没有编号').parentId, edges.map(edge => [edge.from, edge.to])], [at('上级').id, '', '', [[at('上级').id, at('下级').id]]])
})

test('S-2, S-8: the files of `lg data seed whiteboard` do what it says of them', async t => {
  const { folder, samples } = whiteboardSeed(), it = await start(t)
  t.after(() => rmSync(folder, { recursive: true, force: true }))
  for (const { sample, file, shows, refused, opens, says } of samples) {
    await it.drop({ files: [{ name: sample, base64: readFileSync(file).toString('base64') }] })
    if (opens) await it.named(opens)
    if (opens || refused) await it.heard(says || refused)
    else {
      await it.app.locator('.item.file', { hasText: sample }).getByRole('button', { name: '打开看看' }).click()
      await until(async () => (await it.app.locator('#viewer').innerText()).includes(shows), `${shows} in ${sample}`)
      await it.key('Escape')
    }
  }
  assert.deepEqual((await it.stored('甲')).cards.map(one => one.name), samples.filter(one => one.shows).map(one => one.sample))
  assert.equal(new Set((await it.stored('旧书交换日')).cards.map(one => one.kind)).size, 8)
  // The browser says of the web page among them what it did not let it do.
  assert.deepEqual(it.problems.filter(words => !/^Blocked script execution in 'about:srcdoc'|violates the following Content Security Policy/.test(words)), [])
})

test('R-13: what is put down is seen whole and covers nothing', async t => {
  const it = await start(t, [['甲', { cards: [card('a', '先来的', 0, 0)] }]])
  const seen = async (count = 1) => {
    await it.rest()
    const stage = await it.box('#stage'), boxes = await it.app.locator('.item.picked').evaluateAll(all => all.map(el => { const { left, top, right, bottom } = el.getBoundingClientRect(); return [left, top, right, bottom] }))
    assert.equal(boxes.length, count)
    for (const [left, top, right, bottom] of boxes) assert.ok(left >= stage.x && top >= stage.y && right <= stage.x + stage.width && bottom <= stage.y + stage.height, JSON.stringify([left, top, right, bottom, stage]))
  }
  await it.page.mouse.move(1380, 840)
  await it.paste({ data: { 'text/plain': '贴在角上的一句话' } })
  await seen()
  await it.drop({ files: [picture], at: [1385, 80] })
  await it.app.locator('.item.image').waitFor()
  await seen()
  const first = await it.box('.item', '先来的')
  await it.page.mouse.move(first.x + 30, first.y + 10)
  await it.paste({ data: { 'text/plain': '正好指着先来的那张' } })
  await seen()
  const boxes = await it.app.locator('.item').evaluateAll(all => all.map(el => el.getBoundingClientRect().toJSON()))
  const apart = all => all.forEach((a, n) => all.slice(n + 1).forEach(b => assert.ok(a.right <= b.left || b.right <= a.left || a.bottom <= b.top || b.bottom <= a.top, JSON.stringify([a, b]))))
  apart(boxes)
})

test('R-13: several things put down with the keyboard lie next to each other', async t => {
  const it = await start(t)
  await it.canvas()
  for (const words of ['bianqian', 'biaoge', 'gantetu', 'kapian']) {
    await it.key('/')
    await it.type(words)
    await it.key('Enter')
    await it.type('写点什么')
    await it.key('Escape')
    await it.canvas()
  }
  await it.app.locator('#dock [data-tool="todo"]').focus()
  await it.key('Enter')
  await it.type('一件事')
  await it.key('Escape')
  const { cards } = await it.stored('甲')
  assert.deepEqual(cards.map(one => one.kind), ['note', 'table', 'gantt', 'card', 'todo'])
  cards.forEach((a, n) => cards.slice(n + 1).forEach(b => assert.ok(a.x + a.w <= b.x || b.x + b.w <= a.x || a.y + a.h <= b.y || b.y + b.h <= a.y, `${a.kind} over ${b.kind}`)))
  // One more of the same lies a little beside it, and the canvas follows.
  await it.key('1')
  const stage = await it.box('#stage')
  for (let n = 0; n < 30; n++) await it.key(`${MOD}+d`)
  await it.rest()
  assert.equal((await it.stored('甲')).cards.length, 35)
  const last = await it.box('.item.picked')
  assert.ok(last.x + last.width <= stage.x + stage.width && last.y + last.height <= stage.y + stage.height, JSON.stringify([last, stage]))
  assert.deepEqual(it.problems, [])
})

test('an Enter that only picks a word of an input method does nothing else', async t => {
  const it = await start(t, [['甲', { cards: [{ ...card('t', '清单', 0, 0), kind: 'todo', w: 340, items: [{ text: '买票' }] }, { ...card('g', '表', 500, 0), kind: 'table', w: 420, cols: ['一', '二'], rows: [['', '']] }] }]])
  // WebKit sends this Enter after the composition has ended, so only its key code tells.
  const pick = key => it.app.evaluate(key => { document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key, keyCode: 229, bubbles: true, cancelable: true })) }, key)
  const same = async (...keys) => { const was = await it.focused(); for (const key of keys) await pick(key); assert.deepEqual(await it.focused(), was) }
  await it.page.mouse.dblclick(500, 700)
  await it.type('题目')
  await same('Enter', 'Escape', 'Tab')
  await it.key('Enter')
  assert.equal((await it.focused()).label, '正文')
  await same('Escape')
  await it.key('Escape')
  await it.app.locator('.item.todo .rowText').dblclick()
  await same('Enter', 'Escape')
  assert.equal(await it.app.locator('.item.todo [data-item]').count(), 1)
  await it.key('Escape')
  await it.app.locator('[data-cell="0:0"]').dblclick()
  await same('Enter', 'Tab', 'Escape')
  await it.key('Escape', `${MOD}+f`)
  await it.type('买票')
  await same('Escape', 'Enter')
  assert.equal(await it.app.locator('#left').isVisible(), true)
  await it.app.click('#boardName')
  await it.app.locator('.boards button', { hasText: '改名' }).click()
  await same('Enter', 'Escape')
  assert.equal(await it.app.locator('.boards input').isVisible(), true)
})

test('UI 12: walking, picking several, linking, hanging, sizing and naming a line without a mouse', async t => {
  const it = await start(t, [['甲', { cards: [card('a', '左边', 0, 0), card('b', '中间', 400, 0), card('c', '右边', 800, 0), card('d', '右边的下级', 1130, 0, { parentId: 'c' })] }]], { width: 1500 })
  const now = async () => it.stored('甲'), picked = () => it.app.locator('.item.picked .title').allInnerTexts()
  await it.canvas()
  await it.key('Alt+ArrowRight', 'Alt+ArrowLeft', 'Alt+ArrowLeft', 'Alt+ArrowLeft')
  assert.deepEqual(await picked(), ['左边'])
  // The tool in hand first, then the card: it starts there. Pressed once more on the same card, it is put down.
  await it.key('Escape', 'l', 'Alt+ArrowRight', 'l')
  await it.heard(/再点另一项就连过去/)
  await it.key('l')
  assert.equal(await it.app.locator('#stage').getAttribute('data-tool'), 'select')
  await it.key('Alt+ArrowLeft', 'Alt+ArrowLeft', 'Alt+ArrowLeft', 'l', 'Alt+ArrowRight', 'Enter')
  let { edges, cards } = await now()
  assert.deepEqual(edges.map(edge => [edge.from, edge.to]), [['a', 'b']])
  await it.key('Escape', 'Alt+ArrowRight', 'Alt+ArrowLeft', 'Alt+ArrowLeft', 'Alt+ArrowLeft', 'Alt+ArrowRight', 'Alt+Shift+ArrowRight')
  assert.deepEqual(await picked(), ['中间', '右边'])
  await it.key('l')
  assert.deepEqual((await now()).edges.map(edge => [edge.from, edge.to]), [['a', 'b'], ['b', 'c']])
  await it.key('Escape', `${MOD}+z`, 'Alt+ArrowRight', 'Alt+ArrowLeft', 'Alt+ArrowLeft', 'Alt+ArrowLeft', 'Alt+ArrowRight', 'Alt+Shift+ArrowRight', '.')
  await until(async () => { await it.key('ArrowDown'); return /接到「中间」下面/.test((await it.focused()).label) }, 'the item that hangs one under the other')
  await it.key('Enter')
  ;({ cards } = await now())
  const at = id => cards.find(one => one.id === id)
  assert.equal(at('c').parentId, 'b')
  // What hangs under it comes along.
  assert.deepEqual([at('d').x - at('c').x, at('d').y - at('c').y], [330, 0])
  await it.key('Escape', 'Alt+ArrowRight', 'Alt+ArrowLeft', 'Alt+ArrowLeft', 'Alt+ArrowLeft', 'e')
  assert.deepEqual(await picked(), ['左边'])
  await it.app.locator('#right [aria-label="宽"]').focus()
  await it.key(`${MOD}+a`)
  await it.type('320')
  await it.key('Enter')
  await it.app.locator('#right [aria-label="连到「中间」"]').focus()
  await it.key('Enter')
  assert.deepEqual([(await it.focused()).inside, (await it.focused()).label], ['bar', '写字'])
  await it.key('Enter')
  await it.type('接着')
  await it.key('Enter')
  ;({ edges, cards } = await now())
  assert.deepEqual([at('a').w, edges[0].label], [320, '接着'])
  assert.deepEqual(it.problems, [])
})

test('UI 12: a button that was pressed keeps the focus when its place is drawn again', async t => {
  const it = await start(t, [['甲', { frames: [{ id: 'f', x: -40, y: -80, w: 900, h: 420, title: '一', note: '', color: '' }, { id: 'g', x: 900, y: -80, w: 400, h: 420, title: '二', note: '', color: '' }],
    cards: [card('a', '上级', 0, 0, { body: '- [ ] 一件事', status: 'open' }), card('b', '下级', 400, 0, { parentId: 'a' })] }]])
  const press = async selector => { await it.app.locator(selector).first().focus(); await it.key('Enter'); await it.rest() }
  await press('.item .tick')
  assert.equal(await it.app.evaluate(() => document.activeElement.getAttribute('aria-checked')), 'true')
  await press('.item .fold')
  assert.match((await it.focused()).label, /展开 1 张下级/)
  await it.key('Enter')
  await it.rest()
  assert.match((await it.focused()).label, /收起下级/)
  const spot = await it.box('.item', '上级')
  await it.page.mouse.click(spot.x + 100, spot.y + 12)
  await press('#bar button')
  await it.key('ArrowDown', 'Enter')
  await it.rest()
  assert.deepEqual([(await it.focused()).inside, (await it.focused()).label], ['bar', '讨论中'])
  await press('#bar [aria-label="删除"]')
  assert.equal((await it.focused()).id, 'stage')
  await it.key(`${MOD}+z`, 'Escape', 'p')
  await it.app.locator('#showBar [data-next]').focus()
  await it.key('Enter')
  // The last page has no next one.
  assert.equal((await it.focused()).id, 'stage')
  assert.match(await it.app.locator('#showBar').innerText(), /二[\s\S]*2 \/ 2/)
  await it.key('ArrowLeft')
  assert.match(await it.app.locator('#showBar').innerText(), /一[\s\S]*1 \/ 2/)
  await it.key('ArrowRight')
  assert.match(await it.app.locator('#showBar').innerText(), /2 \/ 2/)
  await it.key('Escape')
  assert.equal(await it.app.locator('#showBar').isVisible(), false)
})

test('UI 12: the focus never lands on another button than the one that was pressed', async t => {
  const it = await start(t, [['甲', { cards: [{ ...card('t', '清单', 0, 0), kind: 'todo', w: 340, items: [{ text: '一' }, { text: '二' }] }, card('a', '左', 500, 0), card('b', '右', 900, 0), card('c', '锁着', 500, 300, { locked: true })] }]])
  const pick = async title => { const spot = await it.box('.item', title); await it.page.mouse.click(spot.x + 60, spot.y + 12) }
  // The first tick brings a button in front of it.
  await it.app.locator('.item.todo li:nth-child(1) .tick').focus()
  await it.key('Enter')
  await it.rest()
  assert.equal(await it.app.locator('.item.todo header button').innerText(), '只看没做的')
  assert.equal((await it.focused()).label, '一')
  // The entry itself goes out of sight.
  await it.app.locator('.item.todo header button').focus()
  await it.key('Enter')
  await it.rest()
  await it.app.locator('.item.todo li:nth-child(1) .tick').focus()
  await it.key('Enter')
  await it.rest()
  assert.equal((await it.focused()).id, 'stage')
  // From the two cards to the line between them: Enter once more must not turn it round.
  await it.key('Escape')
  await pick('左')
  await it.key('Alt+Shift+ArrowRight')
  await it.app.locator('#bar [data-more]').focus()
  await it.key('Enter')
  await until(async () => { await it.key('ArrowDown'); return /从前一项连到后一项/.test((await it.focused()).label) }, 'the item that links')
  await it.key('Enter')
  await it.rest()
  assert.equal((await it.focused()).id, 'stage')
  assert.deepEqual((await it.stored('甲')).edges.map(edge => [edge.from, edge.to]), [['a', 'b']])
  // What unlocks is gone afterwards, and the fields that come instead do not catch the keys.
  await pick('锁着')
  await it.key('e')
  await it.app.locator('#right button', { hasText: '解锁' }).focus()
  await it.key('Enter')
  await it.rest()
  assert.equal((await it.focused()).id, 'stage')
  // An entry moved up: the button goes along with it. The panel closed by its key: back to the canvas.
  await pick('清单')
  await it.app.locator('#right li:nth-child(2) [aria-label="往前移"]').focus()
  await it.key('Enter')
  await it.rest()
  assert.equal((await it.focused()).id, 'stage')
  assert.deepEqual((await it.stored('甲')).cards[0].items.map(item => item.text), ['二', '一'])
  await it.app.locator('#right li:nth-child(1) [aria-label="往后移"]').focus()
  await it.key('e')
  assert.equal(await it.app.locator('#right').isVisible(), false)
  assert.equal((await it.focused()).id, 'stage')
  assert.deepEqual(it.problems, [])
})

test('S-3, UI 9: presentation and locked lists cannot change a task', async t => {
  const list = (id, x, locked) => card(id, id, x, 0, { kind: 'todo', items: [{ text: id }], locked })
  const it = await start(t, [['甲', { cards: [list('a', 0, false), list('b', 450, true)] }]])
  const press = async id => {
    const b = await it.box(`[data-id="${id}"] .tick`)
    await it.page.mouse.click(b.x + b.width / 2, b.y + b.height / 2)
  }
  await it.canvas()
  await it.key('p')
  await it.rest()
  await press('a')
  await it.key('Escape')
  await it.rest()
  await press('b')
  const done = async () => (await it.stored('甲')).cards.map(one => !!one.items[0].done)
  assert.deepEqual(await done(), [false, false])
  await press('a')
  assert.deepEqual(await done(), [true, false])
  assert.deepEqual(it.problems, [])
})

test('A-13: a locked card cannot be converted or edited from its toolbar', async t => {
  const it = await start(t, [['甲', { cards: [card('a', '锁住的卡片', 0, 0, { locked: true, status: 'open' })] }]])
  await it.app.click('.item', { button: 'right' })
  assert.equal(await it.app.locator('.menu button:enabled', { hasText: '改成便签' }).count(), 0)
  await it.key('Escape')
  assert.equal(await it.app.locator('#bar [data-key="status"]').isDisabled(), true)
  assert.equal(await it.app.locator('#bar [data-key="color"]').isDisabled(), true)
  await it.app.click('#do-decide')
  assert.equal(await it.app.locator('#right [data-key="write"]').count(), 0)
  assert.match(await it.app.locator('#right').innerText(), /已锁定/)
  assert.equal((await it.stored('甲')).cards[0].kind, 'card')
})

test('A-13, A-16: revealing a descendant cannot silently expand a locked parent', async t => {
  const it = await start(t, [['甲', { cards: [
    card('p', '项目', 0, 0, { collapsed: true, locked: true }),
    card('c', '计划', 360, 0, { parentId: 'p', collapsed: true }),
    card('g', '资料', 720, 0, { parentId: 'c' })
  ] }]]), { app } = it
  await app.click('#do-outline')
  const leaf = app.locator('#left [data-item="g"]')
  await leaf.click()
  await it.rest()
  assert.equal(await app.locator('.item.picked').getAttribute('data-id'), 'p')
  assert.equal(await app.locator('.item').count(), 1)
  await it.heard(/已锁定/)
  assert.deepEqual((await it.stored('甲')).cards.slice(0, 2).map(card => card.collapsed), [true, true])
  await it.canvas()
  await it.key(`${MOD}+Shift+k`)
  await it.rest()
  await leaf.click()
  await it.rest()
  assert.equal(await app.locator('.item.picked').getAttribute('data-id'), 'g')
  assert.equal(await app.locator('.item').count(), 3)
  assert.deepEqual(it.problems, [])
})

test('R-5, A-13: deleting a parent cannot remove a locked descendant or leave a dangling line', async t => {
  const it = await start(t, [['甲', { cards: [card('p', '项目', 0, 0), card('c', '计划', 400, 0, { parentId: 'p', locked: true })] }]])
  await it.app.click('[data-id="p"]')
  await it.key('Backspace')
  assert.deepEqual(titles(await it.stored('甲')), ['项目', '计划'])
  await it.app.click('[data-id="c"]')
  await it.key(`${MOD}+Shift+k`, 'l', 'Backspace')
  await it.app.click('[data-id="p"]')
  const stored = await it.stored('甲')
  assert.deepEqual([titles(stored), stored.edges], [['项目'], []])
  assert.deepEqual(it.problems, [])
})

test('S-8, R-5: cutting an expanded branch carries its descendants and internal links', async t => {
  const cards = [card('a', '根', 0, 0), card('b', '枝', 400, 0, { parentId: 'a' }), card('c', '叶', 800, 0, { parentId: 'b' })]
  const it = await start(t, [['乙', {}], ['甲', { cards, edges: [{ id: 'e', from: 'a', to: 'c' }] }]])
  await it.app.click('[data-id="a"]')
  const data = await it.app.evaluate(() => {
    const clipboardData = new DataTransfer()
    document.activeElement.dispatchEvent(new ClipboardEvent('cut', { bubbles: true, cancelable: true, clipboardData }))
    return Object.fromEntries(clipboardData.types.map(type => [type, clipboardData.getData(type)]))
  })
  await it.choose('乙')
  await it.named('乙')
  await it.paste({ data })
  const next = await it.stored('乙')
  assert.deepEqual(titles(await it.stored('甲')), [])
  assert.deepEqual(titles(next), ['根', '枝', '叶'])
  const [root, branch, leaf] = next.cards
  assert.deepEqual([branch.parentId, leaf.parentId, next.edges[0].from, next.edges[0].to], [root.id, branch.id, root.id, leaf.id])
  assert.deepEqual(it.problems, [])
})

test('UI 13, R-1: while a file is open or the board is shown, nothing is put on it', async t => {
  const it = await start(t, [['甲', { cards: [card('a', '一张', 0, 0)] }]])
  await it.drop({ files: [{ name: '说明.txt', text: '一行字。\n', times: 700000 }], at: [700, 600] })
  // R-6: a text file may be as large as any other. The preview says how much of it is shown.
  const look = it.app.locator('.item.file button', { hasText: '打开看看' })
  await look.waitFor()
  await look.focus()
  await it.key('Enter')
  await it.app.locator('#viewer .plain').waitFor()
  assert.match(await it.app.locator('#viewer header').innerText(), /共 3500000 字，只显示前 400,000 字/)
  assert.equal(await it.app.evaluate(() => document.querySelector('.app').inert), true)
  await it.paste({ data: { 'text/plain': '不该放上去' } })
  await it.key('Tab', 'Escape')
  assert.equal((await it.focused()).label, '打开看看')
  await it.canvas()
  await it.key('p')
  await it.drop({ files: [picture] })
  await it.paste({ data: { 'text/plain': '也不该' } })
  await wait(300)
  await it.key('Escape')
  assert.deepEqual((await it.stored('甲')).cards.map(one => one.kind), ['card', 'file'])
  assert.deepEqual(it.problems, [])
})

test('UI 2: at any width every entry and tool is whole, and nothing lies over another', async t => {
  const it = await start(t, [['一块名字写得相当长的白板，长到窄窗口里放不下', { cards: [card('a', '一张卡片', 0, 0)] }]])
  for (const width of [340, 441, 560, 711, 940, 1400]) {
    await it.page.setViewportSize({ width, height: 620 })
    await it.app.waitForFunction(width => innerWidth === width, width)
    await it.rest()
    const wrong = await it.app.evaluate(() => {
      const box = element => element.getBoundingClientRect(), shown = element => box(element).width > 0
      const inside = (a, b) => a.left >= b.left - .5 && a.right <= b.right + .5 && a.top >= b.top - .5 && a.bottom <= b.bottom + .5
      const apart = (a, b) => a.right <= b.left + .5 || b.right <= a.left + .5 || a.bottom <= b.top + .5 || b.bottom <= a.top + .5
      const view = { left: 0, top: 0, right: innerWidth, bottom: innerHeight }, dock = document.querySelector('#dock'), name = document.querySelector('#boardName'), saved = document.querySelector('#saved'), tools = document.querySelector('#tools')
      return [...[...dock.querySelectorAll('button')].filter(button => !inside(box(button), box(dock))).map(button => button.getAttribute('aria-label')),
        ...[...document.querySelectorAll('button')].filter(button => shown(button) && !inside(box(button), view)).map(button => 'outside: ' + (button.getAttribute('aria-label') || button.textContent)),
        ...[[dock, document.querySelector('.corner')], [name, saved], [saved, tools], [name, tools]].filter(([a, b]) => shown(a) && shown(b) && !apart(box(a), box(b))).map(([a, b]) => `${a.id} over ${b.id || b.className}`)]
    })
    assert.deepEqual(wrong, [], `at ${width}`)
  }
})

test('a line that was begun does not go on to another board, nor to the same one read anew', async t => {
  const it = await start(t, [['乙', { cards: [card('b', '乙的卡片', 0, 0)] }], ['甲', { cards: [card('a', '甲的卡片', 0, 0), card('c', '另一张', 500, 0)] }]])
  const tool = () => it.app.locator('#stage').getAttribute('data-tool'), press = async title => { const spot = await it.box('.item', title); await it.page.mouse.click(spot.x + 60, spot.y + 12) }
  await it.app.click('#dock [data-tool="link"]')
  await press('甲的卡片')
  await it.heard(/再点另一项，就从这里连过去/)
  await it.back.write('甲', content => { content.cards.push(card('d', '那边写的', 0, 300)) })
  await it.app.evaluate(() => dispatchEvent(new Event('focus')))
  await it.app.locator('.item', { hasText: '那边写的' }).waitFor()
  assert.equal(await tool(), 'select')
  await press('甲的卡片')
  await it.app.click('#dock [data-tool="link"]')
  await press('甲的卡片')
  await it.choose('乙')
  await it.named('乙')
  assert.equal(await tool(), 'select')
  await press('乙的卡片')
  await it.key('ArrowDown')
  assert.deepEqual([(await it.stored('乙')).edges, (await it.stored('甲')).edges], [[], []])
  assert.deepEqual(it.problems, [])
})

test('what is locked stays where it is, and it is said why', async t => {
  const locked = { locked: true }, it = await start(t, [['甲', { cards: [card('a', '一', 0, 0, locked), card('b', '二', 300, 90, locked), card('c', '三', 700, 200), card('d', '四', 90, 400)] }]])
  const places = async () => (await it.stored('甲')).cards.map(one => [one.x, one.y])
  await it.canvas()
  await it.key(`${MOD}+a`, `${MOD}+Shift+l`)
  const now = await places()
  assert.deepEqual(now.slice(0, 2), [[0, 0], [300, 90]])
  assert.notDeepEqual(now.slice(2), [[700, 200], [90, 400]])
  await it.key('ArrowRight', 'Backspace')
  assert.deepEqual(await places(), [[0, 0], [300, 90]])
  for (const [keys, words] of [[[`${MOD}+a`, `${MOD}+Shift+l`], /锁定的内容不会动/], [['Backspace'], /要先解锁才能删/]]) { await it.key(...keys); await it.heard(words) }
  await it.app.locator('#bar [aria-label="对齐"]').click()
  await it.app.locator('.menu button', { hasText: '靠左' }).click()
  assert.deepEqual(await places(), [[0, 0], [300, 90]])
  assert.deepEqual(it.problems, [])
})

test('S-3: an empty entry of a list cannot be moved, and the others keep their order', async t => {
  const it = await start(t, [['甲', { cards: [{ ...card('t', '清单', 0, 0), kind: 'todo', w: 340, items: [{ text: '一' }, { text: '二' }, { text: '三' }] }] }]]), texts = async () => (await it.stored('甲')).cards[0].items.map(item => item.text)
  await it.app.locator('.item.todo .rowText').nth(1).dblclick()
  await it.key('Alt+ArrowUp', 'End', 'Enter', 'Alt+ArrowUp', 'Alt+ArrowUp', 'Escape')
  assert.deepEqual(await texts(), ['二', '一', '三'])
  // Only the cards that are not in it yet are added.
  await it.write(700, 600, '一张卡片')
  for (const words of [/加进了「清单」/, /里已经有了/]) {
    await it.key('.')
    await it.app.locator('.menu button', { hasText: '加到待办清单' }).click()
    await it.heard(words)
  }
  assert.deepEqual(await texts(), ['二', '一', '三', '一张卡片'])
})

test('R-6: a card name copied into a task never contains half an emoji', async t => {
  const expected = '字'.repeat(59) + '😀'
  const it = await start(t, [['甲', { cards: [card('a', expected, 0, 0)] }]])
  await it.app.click('.item', { button: 'right' })
  await it.app.locator('.menu button', { hasText: '加到待办清单' }).click()
  await it.rest()
  assert.equal(await it.app.locator('.rowText').innerText(), expected)
  assert.equal((await it.stored('甲')).cards[1].items[0].text, expected)
})

test('R-9, R-11: reopened decisions do not look final in minutes or Markdown', async t => {
  const it = await start(t, [['甲', { cards: [card('a', '地点', 0, 0, { status: 'confirmed', decision: { text: '活动室', at: '2026-12-31' } })] }]])
  await it.app.click('.item .status')
  await it.app.locator('.menu button', { hasText: '讨论中' }).click()
  await it.app.click('#do-decide')
  await it.app.evaluate(() => addEventListener('copy', event => { window.copied = event.target.value; event.preventDefault() }, { once: true }))
  await it.app.locator('#right [data-key="copy"]').click()
  const minutes = await it.app.evaluate(() => window.copied)
  assert.match(minutes, /重新讨论中[\s\S]*活动室/)
  assert.doesNotMatch(minutes, /## 已定/)
  await it.canvas()
  const markdown = await it.app.evaluate(() => {
    const clipboardData = new DataTransfer()
    document.activeElement.dispatchEvent(new ClipboardEvent('copy', { bubbles: true, cancelable: true, clipboardData }))
    return clipboardData.getData('text/plain')
  })
  assert.match(markdown, /原来的结论：活动室/)
})

test('S-3: a conclusion half written stays while something else is done, and it gets the day', async t => {
  const it = await start(t, [['甲', { cards: [card('a', '借不借场地', 0, 0, { status: 'open', body: '周末行吗？' }), card('b', '别的', 500, 0)] }]]), right = it.app.locator('#right')
  await it.canvas()
  await it.key('q')
  await right.locator('button', { hasText: '写结论' }).click()
  await right.locator('[aria-label="怎么定的"]').fill('借小间，')
  // Something else on the board moves, and the list beside it is drawn again.
  const spot = await it.box('.item', '别的')
  await it.page.mouse.click(spot.x + 60, spot.y + 12)
  await it.key('ArrowDown')
  await it.saved()
  assert.equal(await right.locator('[aria-label="怎么定的"]').inputValue(), '借小间，')
  await right.locator('[aria-label="怎么定的"]').fill('借小间，周日下午')
  await right.locator('[aria-label="谁定的，可以不写"]').fill('联络人')
  await right.locator('button', { hasText: '定下来' }).click()
  const [told] = (await it.stored('甲')).cards, { at } = told.decision
  assert.deepEqual([told.status, told.decision], ['confirmed', { text: '借小间，周日下午', by: '联络人', at }])
  // Midnight may have passed since.
  assert.ok(Math.abs(new Date() - new Date(`${at}T12:00`)) < 36 * 36e5, at)
  assert.match(await it.app.locator('.item', { hasText: '借不借场地' }).innerText(), new RegExp(`借小间，周日下午[\\s\\S]*联络人 · ${+at.slice(5, 7)} 月 ${+at.slice(8)} 日`))
  assert.deepEqual(it.problems, [])
})

test('S-1: a decision, its branches, lines, a section that carries what is in it, and everything undone', async t => {
  const it = await start(t), { page, app } = it, now = () => it.stored('甲')
  const drag = async (from, to, key) => { if (key) await page.keyboard.down(key); await page.mouse.move(...from); await page.mouse.down(); await page.mouse.move((from[0] + to[0]) / 2, (from[1] + to[1]) / 2, { steps: 4 }); await page.mouse.move(...to, { steps: 4 }); await page.mouse.up(); if (key) await page.keyboard.up(key) }
  const middle = async (selector, text) => { const { x, y, width, height } = await it.box(selector, text); return [x + width / 2, y + height / 2] }
  await app.click('#dock [data-tool="flow"]')
  await page.mouse.click(300, 330)
  await it.type('起点')
  await it.key('Escape')
  await app.locator('[data-grow="right"]').click()
  await it.type('够不够')
  await it.key('Escape', 'e')
  await app.locator('#right [aria-label^="形状"]').click()
  await app.locator('.menu button', { hasText: '判断' }).click()
  // The whole text of a step is shown, not only its beginning.
  await app.locator('#right [aria-label="正文"]').fill('一'.repeat(900) + '完')
  await it.key('Escape', 'e')
  await app.locator('.item.flow', { hasText: '一完' }).waitFor()
  await it.key(`${MOD}+z`)
  await app.locator('[data-grow="bottom"]').click()
  await it.type('走这边')
  await it.key('Escape')
  await page.mouse.click(...await middle('.item', '够不够'))
  await app.locator('[data-grow="right"]').click()
  await it.type('走那边')
  await it.key('Escape')
  let content = await now()
  const of = title => content.cards.find(one => one.title === title)
  assert.deepEqual(content.edges.map(edge => [edge.from, edge.to, edge.label]), [[of('起点').id, of('够不够').id, ''], [of('够不够').id, of('走这边').id, '是'], [of('够不够').id, of('走那边').id, '否']])
  // A line dragged to an empty place brings a new step along. Left blank, both are gone again.
  const [x, y] = await middle('[data-grow="top"]')
  await drag([x, y], [x + 60, y - 120])
  await it.key('Escape')
  assert.deepEqual([(await now()).cards.length, (await now()).edges.length], [4, 3])
  // A section by dragging, then it takes along what lies in it.
  const [a, b] = [await it.box('.item', '起点'), await it.box('.item', '够不够')]
  await app.click('#dock [data-tool="section"]')
  await drag([a.x - 40, a.y - 70], [b.x + b.width + 24, b.y + b.height + 30])
  await it.type('流程')
  await it.key('Escape')
  const was = await now(), head = await it.box('.frameHead')
  await drag([head.x + 120, head.y + 10], [head.x + 170, head.y + 60])
  content = await now()
  const moved = title => [of(title).x - was.cards.find(one => one.title === title).x, of(title).y - was.cards.find(one => one.title === title).y], shift = [content.frames[0].x - was.frames[0].x, content.frames[0].y - was.frames[0].y]
  assert.ok(shift[0] > 0 && shift[1] > 0)
  assert.deepEqual([moved('起点'), moved('够不够'), moved('走那边')], [shift, shift, [0, 0]])
  // A copy pulled out with Alt, a card made wider at its corner, a branch folded.
  await it.key('Escape')
  await it.write(300, 720, '导图')
  await it.key('Tab')
  await it.type('下级')
  await it.key('Escape')
  const card = await middle('.item', '导图')
  await drag(card, [card[0] + 40, card[1] - 110], 'Alt')
  content = await now()
  assert.equal(content.cards.filter(one => one.title === '导图').length, 2)
  await it.key(`${MOD}+z`, 'Escape')
  await page.mouse.click(...card)
  const [cx, cy] = await middle('.size.e')
  await drag([cx, cy], [cx + 60, cy])
  content = await now()
  assert.ok(of('导图').w > 300)
  await app.locator('.fold').first().click()
  await until(async () => await app.locator('.item', { hasText: '下级' }).count() === 0, 'the branch to fold')
  await it.canvas()
  for (let n = 0; n < 40; n++) await it.key(`${MOD}+z`)
  content = await now()
  assert.deepEqual([content.cards, content.frames, content.edges], [[], [], []])
  assert.deepEqual(it.problems, [])
})

test('S-8, R-11: a copy goes to another board with its links and places', async t => {
  const it = await start(t), own = await it.stored('甲')
  await it.choose('看看示例')
  await it.named('示例')
  assert.deepEqual(await it.stored('甲'), own)
  const first = await it.stored('示例')
  await it.canvas()
  await it.key(`${MOD}+a`)
  const copy = () => it.app.evaluate(() => { const carried = new DataTransfer(); document.activeElement.dispatchEvent(new ClipboardEvent('copy', { bubbles: true, cancelable: true, clipboardData: carried })); return Object.fromEntries(carried.types.map(type => [type, carried.getData(type)])) })
  // Words marked beside the canvas are copied as they are, not the cards that are picked.
  await it.key('q')
  const asked = await it.box('#right .question')
  await it.page.mouse.dblclick(asked.x + 20, asked.y + 8)
  assert.deepEqual([await it.app.evaluate(() => String(getSelection()).length > 0), await copy()], [true, {}])
  await it.canvas()
  const data = await copy()
  for (const words of ['# ', '办一次社区读书会', '| 社区活动室 | 20 人 | 待确认 |', '- [x] 建一个群', '结论：先读一本短篇小说集']) assert.ok(data['text/plain'].includes(words), words)
  await it.choose('新建空白白板')
  await it.named('白板 1')
  await it.paste({ data })
  const next = await it.stored('白板 1'), shift = [next.cards[0].x - first.cards[0].x, next.cards[0].y - first.cards[0].y]
  assert.deepEqual([titles(next), next.frames.length, next.edges.length], [titles(first), first.frames.length, first.edges.length])
  assert.ok(next.cards.every((one, n) => one.x - first.cards[n].x === shift[0] && one.y - first.cards[n].y === shift[1]))
  assert.equal(next.cards.find(one => one.title === '选书').parentId, next.cards.find(one => one.title === '办一次社区读书会').id)
  // What lies outside of the sections is told apart from them.
  await it.canvas()
  await it.key('Escape', '0')
  await it.write(1080, 60, '在外面的')
  await it.canvas()
  await it.key(`${MOD}+a`)
  assert.match((await copy())['text/plain'], /\n## 不在分区里的\n\n### 在外面的\n/)
  // R-11: each board is also there to be read without Longe.
  assert.equal(readdirSync(join(it.back.home, 'text')).length, 3)
  // A long name keeps the words that tell a copy from its original.
  await it.app.click('#boardName')
  await it.app.locator('.boards button', { hasText: '改名' }).click()
  await it.app.locator('.boards input').fill('很'.repeat(60))
  await it.key('Enter')
  await it.named('很'.repeat(60))
  await it.choose('再来一份')
  await it.named('很'.repeat(57) + ' 副本')
  assert.deepEqual(it.problems, [])
})

// R-14, A-18, A-19. The Host-side proxy is simulated only at the worker's stdio boundary.
// The card renderer, application controls, revision checks and stored files are real.
const surfaceCopy = {
  version: '1.0', createSurface: {
    catalogId: 'https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json',
    surfaceId: 'copy', dataModel: { amount: 80, label: '只在白板里的文字' },
    components: [
      { id: 'root', component: 'Column', children: ['total', 'amount', 'label', 'action'] },
      { id: 'total', component: 'Stat', label: '两倍', main: true, value: { '@call': 'calc', args: { expr: 'amount*2' } } },
      { id: 'amount', component: 'Slider', label: '金额', min: 20, max: 100, step: 5, value: { '@path': '/amount' } },
      { id: 'label', component: 'TextField', label: '备注', value: { '@path': '/label' } },
      { id: 'action', component: 'Button', label: '确认', action: { event: { name: 'confirm', userMessage: '不发送' } } }
    ]
  }
}
const trustedWorkbench = { callerIdentity: 'ai.longe.workbench@' + 'a'.repeat(64), callerTrustedProxy: true }
const makeDelivery = row => ({ boardId: row.id, base: row.revision, requestId: 'first', title: '试算独立副本',
  payload: Buffer.from(JSON.stringify(surfaceCopy)).toString('base64') })

test('R-14 A-18: only the trusted proxy appends to the chosen live revision, retries do not duplicate or expose it', async t => {
  let back = worker()
  t.after(() => back.stop())
  const existing = card('anchor', '原来的卡', 20, 40)
  const target = await back.create('甲', { cards: [existing] }), other = await back.create('乙')
  const input = makeDelivery(target)
  const send = (changes = {}) => back.call('receiveSurface', { ...input, ...changes }, trustedWorkbench)
  const read = (operation, data) => back.call(operation, { containerId: target.id, ...data }, { interface: 'longe.resource.read@1' })
  assert.equal((await back.call('surfaceBoards')).refused, 'denied')
  assert.equal((await back.call('receiveSurface', input)).refused, 'denied')
  assert.equal((await back.call('receiveSurface', input, { ...trustedWorkbench, callerIdentity: 'ai.longe.other@abc' })).refused, 'denied')
  assert.equal((await send({ payload: Buffer.from('{}').toString('base64') })).refused, 'bad_surface')
  assert.equal((await send({ base: 2 })).refused, 'conflict')
  const result = await send()
  assert.equal(result.boardId, target.id)
  assert.equal(result.revision, 2)
  assert.equal((await send({ requestId: 'different' })).refused, 'conflict')
  assert.equal((await send({ title: '改了投递内容' })).refused, 'conflict')
  const home = back.home
  await back.stop({ keep: true })
  back = worker(home)
  assert.deepEqual(await send(), result)
  const board = await back.read('甲')
  assert.equal(board.cards.length, 2)
  assert.deepEqual(board.cards[0], existing)
  assert.equal(board.cards[1].id, result.cardId)
  assert.deepEqual(JSON.parse(board.cards[1].ui), surfaceCopy)
  assert.equal((await back.read('乙')).cards.length, 0)
  const visible = await read('readContainer')
  assert.equal(visible.container.itemCount, 1)
  assert.deepEqual(visible.items.map(item => item.id), ['anchor'])
  assert.doesNotMatch(JSON.stringify(visible), /试算独立副本|只在白板里的文字/)
  assert.deepEqual((await read('search', { query: '只在白板里的文字' })).hits, [])
  await back.call('deleteBoard', { boardId: other.id })
  assert.equal((await send({ boardId: other.id })).refused, 'missing')
  assert.deepEqual((await back.call('surfaceBoards', {}, trustedWorkbench)).boards.map(row => row.id), [target.id])
})

test('R-14 A-19: edit a copy without dragging the board, undo, reload, and keep invalid descriptions inert', async t => {
  const it = await start(t), back = it.back, input = makeDelivery(await back.row())
  const arrived = await back.call('receiveSurface', input, trustedWorkbench)
  await it.app.evaluate(detail => window.dispatchEvent(new CustomEvent('longe:surface', { detail })), arrived)
  const tile = it.app.locator('article.item.surface'), range = tile.locator('input[type=range]')
  const total = tile.locator('[data-part=Stat] .vh')
  await range.waitFor()
  await it.rest()
  assert.equal(await tile.locator('button.btn').isDisabled(), true)
  const before = await tile.boundingBox()
  await range.press('ArrowRight')
  assert.equal(await range.inputValue(), '85')
  assert.equal(await total.textContent(), '170')
  assert.deepEqual(await tile.boundingBox(), before)
  await it.canvas()
  await it.key(MOD+'+z')
  await until(async () => await range.inputValue() === '80', 'the previous amount')
  await range.press('ArrowLeft')
  const text = tile.locator('[data-part=TextField] input')
  await text.fill('改过的值')
  await text.press('Backspace')
  await until(async () => JSON.parse((await back.read()).cards[0].ui).createSurface.dataModel.label === '改过的', 'the input to reach disk')
  await it.page.reload()
  const copy = it.page.frameLocator('iframe').locator('article.item.surface')
  assert.equal(await copy.locator('input[type=range]').inputValue(), '75')
  assert.equal(await copy.locator('[data-part=TextField] input').inputValue(), '改过的')
  assert.equal(await copy.locator('[data-part=Stat] .vh').textContent(), '150')
  assert.deepEqual(await back.call('receiveSurface', input, trustedWorkbench), { ...arrived, revision: (await back.row()).revision })
  await back.write('甲', board => { board.cards[0].ui = '{"version":"1.0","createSurface":{"components":[]}}' })
  await it.page.reload()
  await copy.getByText('这张交互卡片暂时无法显示，原内容已保留。').waitFor()
  assert.equal(await copy.locator('button.btn').count(), 0)
  assert.equal((await back.read()).cards.length, 1)
  assert.deepEqual(it.problems, [])
})

// #421. The renderer writes what was typed, and the validator refuses some of it. Such a card could not be shown again.
test('R-14 A-19: a value the validator refuses never replaces the last one that can be shown', async t => {
  const it = await start(t), back = it.back
  const ui = structuredClone(surfaceCopy), { components } = ui.createSurface
  components[0].children.push('heading', 'years')
  components.push({ id: 'heading', component: 'Stat', label: { '@path': '/label' }, value: 1 },
    { id: 'years', component: 'NumberField', label: '年限', min: 1, max: 30, step: 1, value: { '@path': '/years' } })
  ui.createSurface.dataModel.years = 20
  const arrived = await back.call('receiveSurface',
    { ...makeDelivery(await back.row()), payload: Buffer.from(JSON.stringify(ui)).toString('base64') }, trustedWorkbench)
  await it.app.evaluate(detail => window.dispatchEvent(new CustomEvent('longe:surface', { detail })), arrived)
  const stored = async () => JSON.parse((await back.read()).cards[0].ui).createSurface.dataModel
  const tile = it.app.locator('article.item.surface'), unsaved = tile.locator('.unsaved')
  const text = tile.locator('[data-part=TextField] input'), years = tile.locator('[data-part=NumberField] input')
  await text.waitFor()
  await text.fill('')
  await tile.getByText('现在填的内容不能保存，白板里仍是上次的内容。').waitFor()
  await it.saved()
  assert.equal((await stored()).label, '只在白板里的文字')
  assert.equal(await text.inputValue(), '', 'what is being typed stays in the field')
  await text.fill('新的备注')
  await unsaved.waitFor({ state: 'hidden' })
  await until(async () => (await stored()).label === '新的备注', 'the next valid text to reach disk')
  it.before = operation => operation === 'validateSurface' ? 'throw' : null
  await years.fill('25')
  await tile.getByText('刚才的改动还没存上，正在重试。').waitFor()
  await it.saved()
  assert.equal((await stored()).years, 20)
  it.before = null
  await until(async () => (await stored()).years === 25, 'the edit to go in once the program answers again')
  await unsaved.waitFor({ state: 'hidden' })
  await years.fill('200')
  await unsaved.waitFor()
  await it.saved()
  assert.equal((await stored()).years, 25)
  await it.page.reload()
  const copy = it.page.frameLocator('iframe').locator('article.item.surface')
  assert.equal(await copy.locator('[data-part=NumberField] input').inputValue(), '25')
  assert.equal(await copy.locator('[data-part=TextField] input').inputValue(), '新的备注')
  assert.deepEqual(it.problems, [])
})

test('R-14 A-19: drag by the heading, resize in two directions and edit a duplicate independently', async t => {
  const it = await start(t), back = it.back
  const arrived = await back.call('receiveSurface', makeDelivery(await back.row()), trustedWorkbench)
  await it.app.evaluate(detail => window.dispatchEvent(new CustomEvent('longe:surface', { detail })), arrived)
  const tiles = it.app.locator('article.item.surface')
  const range = el => el.locator('input[type=range]')
  await range(tiles).waitFor()
  await it.rest()
  const drag = async (target, dx, dy) => {
    const box = await target.boundingBox()
    const x = box.x + box.width/2, y = box.y + box.height/2
    await it.page.mouse.move(x, y)
    await it.page.mouse.down()
    await it.page.mouse.move(x + dx, y + dy, { steps: 6 })
    await it.page.mouse.up()
    await it.rest()
  }
  const before = await tiles.boundingBox()
  await drag(tiles.locator('.surfaceTitle'), 80, 35)
  const moved = await tiles.boundingBox()
  assert.ok(moved.x > before.x + 50 && moved.y > before.y + 20)
  await drag(it.app.locator('[data-size=se]'), 75, 38)
  const resized = await tiles.boundingBox()
  assert.ok(resized.width > moved.width + 50 && resized.height > moved.height + 20)
  await it.canvas()
  await it.key(MOD+'+d')
  await range(tiles.last()).waitFor()
  assert.equal(await tiles.count(), 2)
  await range(tiles.last()).press('ArrowRight')
  assert.equal(await range(tiles.first()).inputValue(), '80')
  assert.equal(await range(tiles.last()).inputValue(), '85')
  await until(async () => {
    const result = await back.read()
    return result.cards.length === 2 && JSON.parse(result.cards[1].ui).createSurface.dataModel.amount === 85
  }, 'two independent card models')
  const [original, copy] = (await back.read()).cards
  assert.notEqual(original.id, copy.id)
  assert.equal(original.id, arrived.cardId)
  assert.equal(copy.receipt, undefined)
  assert.equal(JSON.parse(original.ui).createSurface.dataModel.amount, 80)
  assert.deepEqual(it.problems, [])
})
