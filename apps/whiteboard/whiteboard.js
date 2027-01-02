// 思维白板 · 改内容、撤销、命令和快捷键、剪贴板、放进文件，以及打开时做什么

// ---- 改动和撤销 ----

const past = [], future = []
const snapshot = () => JSON.stringify(app.board)
const resetHistory = () => { past.length = future.length = 0 }

// 所有改动都从这里过：记下改之前的样子，存盘，重画。merge 相同的连续改动合成一步。
function change(run, { merge = null, quiet = false, then } = {}) {
  if (app.closed || replacing || showing) return
  const before = snapshot(), result = run()
  record(before, merge, quiet)
  if (then) { drawNow(); then(result) }
  return result
}

function record(before, merge = null, quiet = false) {
  const after = snapshot(), last = past.at(-1), now = Date.now()
  if (after === before) return redraw()
  if (!quiet) {
    if (last && merge && (merge === 'last' || last.merge === merge && now - last.at < 1500)) {
      last.at = now
      if (last.before === after) past.pop()
    } else past.push({ before, merge, at: now })
    for (let size = past.reduce((sum, one) => sum + one.before.length, 0); past.length > 200 || size > 4e7 && past.length > 1;) size -= past.shift().before.length
    future.length = 0
  }
  touched()
  redraw()
  showPanels()
}

// 沿用原来的对象，画面上的按钮记着的还是同一项。
function restore(json) {
  const next = JSON.parse(json)
  for (const list of ['frames', 'cards', 'edges']) {
    const old = new Map(app.board[list].map(one => [one.id, one]))
    app.board[list] = next[list].map(one => {
      const was = old.get(one.id)
      if (!was || JSON.stringify(was) === JSON.stringify(one)) return was || one
      for (const key of Object.keys(was)) if (!(key in one)) delete was[key]
      forget(one.id)
      return Object.assign(was, one)
    })
  }
  for (const id of picked) if (!itemOf(id) && !edgeOf(id)) picked.delete(id)
  if (linkFrom && cardOf(linkFrom.id) !== linkFrom) useTool('select')
  byId('bar').removeAttribute('data-key')
  lastCell = null
  redraw()
  showPanels()
}

function travel(from, to, nothing) {
  if (shut()) return
  finishEditing()
  const step = from.pop()
  if (!step) return say(nothing)
  to.push({ before: snapshot(), merge: null, at: 0 })
  restore(step.before)
  touched()
}
const undo = () => travel(past, future, '没有可以撤销的了。')
const redo = () => travel(future, past, '没有可以重做的了。')

// ---- 新建 ----

function make(kind, spot, extra = {}) {
  const card = { ...cleanCard({ kind, x: spot.x, y: spot.y, ...extra }), id: newId('c') }
  if (kind === 'note' && extra.color === undefined) card.color = 'amber'
  if (kind === 'table' && !extra.cols) { card.cols = ['', '', '']; card.rows = [['', '', ''], ['', '', '']] }
  if (kind === 'timeline' && !extra.items) card.items = [{ id: newId('t'), date: shortDay(today()), title: '', note: '', owner: '', status: 'todo' }]
  if (kind === 'gantt' && !extra.items) card.items = [{ id: newId('t'), title: '', owner: '', start: today(), end: addDays(today(), 4), percent: 0, status: 'todo' }]
  app.board.cards.push(card)
  return card
}

function hasRoom(more = 1) {
  if (app.board.frames.length + app.board.cards.length + app.board.edges.length + more <= MAX_ITEMS) return true
  say(REASONS.too_many)
  return false
}

// exact 是点在一项内容上放的，比如给图片加标注，就压在那里。
function addAt(kind, point, exact = false) {
  if (app.closed || !hasRoom()) return
  if (kind === 'section') return addSection(nearSpot({ x: point.x - 320, y: point.y - 210, w: 640, h: 420 }, app.board.frames))
  if (kind === 'media') return chooseFiles(point)
  change(() => make(kind, { x: point.x - KINDS[kind].w / 2, y: point.y - 24 }), { then: made => { if (!exact) settle(made); beginNew(made); keepSeen(made) } })
}

function settle(card) {
  const box = boxOf(card), { x, y } = nearSpot(box, app.board.cards.filter(other => other !== card).map(boxOf))
  if (x === box.x && y === box.y) return
  card.x = Math.round(x)
  card.y = Math.round(y)
  redraw()
}

function beginNew(card) {
  pick([card.id])
  if (['card', 'note', 'text', 'flow'].includes(card.kind)) fresh.add(card.id)
  editItem(card)
}

function addSection(box) {
  if (!hasRoom()) return
  const frame = { id: newId('f'), x: Math.round(box.x), y: Math.round(box.y), w: Math.round(box.w), h: Math.round(box.h), title: '', note: '', color: '' }
  change(() => { app.board.frames.push(frame); return frame }, { then: made => { pick([made.id]); editItem(made) } })
}

// 把选中的几项框进一个新分区。
function sectionAround(items) {
  const box = boxAround(items)
  addSection({ x: box.x - 32, y: box.y - 72, w: box.w + 64, h: box.h + 104 })
}

// 放到上级旁边，自己的下级跟着一起走。
function placeChild(child, parent) {
  const up = cardOf(parent.parentId), left = up && up.x > parent.x, brothers = childrenOf(app.board, parent.id).filter(one => one !== child), all = [child, ...below(app.board, child.id)]
  const box = boxOf(parent), last = brothers.at(-1), tall = heights.get(child.id) || 44
  const spot = freeSpot(app.board, { x: left ? parent.x - child.w - 64 : box.x + box.w + 64, y: last ? boxOf(last).y + boxOf(last).h + 16 : box.y + box.h / 2 - tall / 2, w: child.w, h: tall }, new Set(all.map(card => card.id)))
  const dx = Math.round(spot.x) - child.x, dy = Math.round(spot.y) - child.y
  for (const card of all) if (!card.locked) { card.x += dx; card.y += dy }
}

function addChild(parent) {
  if (parent.locked) return say('已锁定。')
  if (!hasRoom()) return
  change(() => {
    delete parent.collapsed
    const child = make('card', { x: parent.x, y: parent.y }, { parentId: parent.id })
    placeChild(child, parent)
    return child
  }, { then: child => { beginNew(child); keepSeen(child) } })
}

function addSibling(card) {
  const parent = cardOf(card.parentId)
  if (parent) return addChild(parent)
  const box = boxOf(card)
  if (hasRoom()) change(() => { const spot = freeSpot(app.board, { x: box.x, y: box.y + box.h + 16, w: box.w, h: 44 }); return make('card', spot, { w: card.w }) }, { then: made => { beginNew(made); keepSeen(made) } })
}

const keepSeen = item => bringIntoView(boxOf(item))
function bringIntoView(area) {
  const box = toStage(area)
  const off = (from, size, room) => {
    // 比画面还大的一边怎么挪都放不下：看得见一点就不动，全在外面才从头看起。
    if (size > room) return from > room - 48 || from + size < 48 ? from - 48 : 0
    const pad = Math.min(48, (room - size) / 2)
    return Math.max(0, from + size + pad - room) - Math.max(0, pad - from)
  }
  const dx = off(box.x, box.w, stage.clientWidth), dy = off(box.y, box.h, stage.clientHeight - 48)
  if (dx || dy) look({ x: view.x - dx, y: view.y - dy }, true)
}

function growFrom(card, side) {
  if (card.kind === 'card' && side === 'right') return addChild(card)
  if (!hasRoom(2)) return
  const box = boxOf(card), kind = card.kind === 'flow' ? 'flow' : 'card', w = card.kind === 'flow' ? card.w : KINDS.card.w, tall = card.kind === 'flow' ? box.h : 44
  const spot = { left: { x: box.x - w - 72, y: box.y + (box.h - tall) / 2 }, right: { x: box.x + box.w + 72, y: box.y + (box.h - tall) / 2 }, top: { x: box.x + (box.w - w) / 2, y: box.y - tall - 64 }, bottom: { x: box.x + (box.w - w) / 2, y: box.y + box.h + 64 } }[side]
  change(() => {
    const made = make(kind, freeSpot(app.board, { ...spot, w, h: tall }), { w })
    app.board.edges.push(newEdge(card, made))
    return made
  }, { then: made => { beginNew(made); keepSeen(made) } })
}

// 判断节点接出去的头两条线，先替用户写上「是」和「否」。
function newEdge(from, to) {
  const before = app.board.edges.filter(edge => edge.from === from.id).length
  return { id: newId('e'), from: from.id, to: to.id, label: from.shape === 'decision' ? ['是', '否'][before] || '' : '', color: '' }
}

let linkFrom = null
function linkNext(card, byKey) {
  linkFrom = card
  pick([card.id])
  say(byKey ? `再点另一项就连过去。也可以按 ${keyName('Alt+ArrowRight')} 这样走过去，再按回车。` : '再点另一项，就从这里连过去。')
}

// 用键盘连线：选中两项直接连上，选中一项就从它连出去。
function linkByKey() {
  const cards = pickedCards(), from = cards.length === 1 && cards[0] !== linkFrom ? cards[0] : null
  if (cards.length === 2 && picked.size === 2) return connect(...cards)
  // 已经拿着连线工具时再按一次是放下它，除非又选了一项，那就从新的这项连。
  if (!from || tool !== 'link') useTool('link')
  if (from) linkNext(from, true)
}

const canJoin = (card, up) => card.kind === 'card' && up.kind === 'card' && !card.locked && !up.locked && card.parentId !== up.id && !below(app.board, card.id).includes(up)
const joinTo = (card, up) => change(() => { card.parentId = up.id; delete up.collapsed; placeChild(card, up); return card }, { then: keepSeen })

function connect(from, to) {
  useTool('select')
  if (cardOf(from.id) !== from || cardOf(to.id) !== to) return
  const same = app.board.edges.find(edge => edge.from === from.id && edge.to === to.id)
  if (same) return pick([same.id])
  if (hasRoom()) change(() => { const edge = newEdge(from, to); app.board.edges.push(edge); return edge }, { then: edge => pick([edge.id]) })
}

function editLabel(edge) {
  const el = linesLayer.querySelector(`[data-id="${CSS.escape(edge.id)}"] .wire`)
  if (!el || app.closed) return
  const box = el.getBoundingClientRect()
  const field = h('input', { type: 'text', class: 'field', 'aria-label': '连线上写的字', placeholder: '连线上写几个字', maxlength: '200', value: edge.label })
  field.addEventListener('input', () => change(() => { edge.label = field.value }, { merge: `${edge.id}:label` }))
  field.addEventListener('keydown', event => { event.stopPropagation(); if (['Enter', 'Escape'].includes(event.key) && !composing(event)) { event.preventDefault(); closePop(false); stage.focus() } })
  pick([edge.id])
  pop({ x: box.x + box.width / 2 - 100, y: box.y + box.height / 2 }, h('div', { class: 'labelEdit' }, field))
  field.select()
}

// ---- 删、复制、排整齐 ----

// R-5、A-16。删除和剪切用同一组下级，展开或收起都不漏。锁住的下级不能连带删掉。
function branchItems(items) {
  const all = new Set(items)
  for (const item of all) if (item.kind === 'card') for (const child of childrenOf(app.board, item.id)) all.add(child)
  return [...all]
}

function removeItems(ids) {
  const gone = new Set(ids)
  app.board.cards = app.board.cards.filter(card => !gone.has(card.id))
  app.board.frames = app.board.frames.filter(frame => !gone.has(frame.id))
  app.board.edges = app.board.edges.filter(edge => !gone.has(edge.id) && !gone.has(edge.from) && !gone.has(edge.to))
  if (linkFrom && gone.has(linkFrom.id)) useTool('select')
  if (lastCell && gone.has(lastCell.id)) lastCell = null
  return gone.size
}

function removePicked() {
  finishEditing()
  const items = branchItems(pickedItems().filter(item => !item.locked))
  const ids = [...items.map(item => item.id), ...[...picked].filter(edgeOf)]
  if (!ids.length || items.some(item => item.locked)) return picked.size && say('锁定的内容要先解锁才能删。')
  deleteSelection(ids)
}

function deleteSelection(ids) {
  const count = change(() => removeItems(ids))
  pick([])
  if (count > 1) say(`删掉了 ${count} 项。`, { label: '撤销', run: undo })
}

// 选中的内容连同分区里的、收起来的下级，以及它们之间的连线。
function collect(items, cut = false) {
  const all = new Set()
  for (const item of items) {
    all.add(item)
    if (item.collapsed) below(app.board, item.id).forEach(child => all.add(child))
    if (!item.kind) app.board.cards.filter(card => frameOf(app.board, card) === item).forEach(card => all.add(card))
  }
  const ids = new Set((cut ? branchItems(all) : [...all]).map(item => item.id))
  return structuredClone({ frames: app.board.frames.filter(frame => ids.has(frame.id)), cards: withHeights({ cards: app.board.cards.filter(card => ids.has(card.id)) }).cards, edges: app.board.edges.filter(edge => ids.has(edge.from) && ids.has(edge.to)) })
}

const countOf = board => board.frames.length + board.cards.length + board.edges.length

// 另编了号的一组内容，挪开一点放上去。
function insert(board, dx, dy) {
  for (const item of [...board.frames, ...board.cards]) { item.x = Math.round(item.x + dx); item.y = Math.round(item.y + dy); delete item.locked }
  for (const card of board.cards) if (card.h) heights.set(card.id, card.h)
  for (const list of ['frames', 'cards', 'edges']) app.board[list].push(...board[list])
  return [...board.frames, ...board.cards]
}

function duplicate(items, dx = 24, dy = 24) {
  const { board } = cleanBoard(collect(items), { keepIds: false })
  if (!items.length || !hasRoom(countOf(board))) return items
  const made = insert(board, dx, dy)
  drawNow()
  pick(made.map(item => item.id))
  return made
}
function duplicatePicked() {
  const items = pickedItems()
  change(() => duplicate(items), { then: made => { if (made !== items && made.length) bringIntoView(boxAround(made)) } })
}

function reorder(front) {
  const moving = item => !item.locked && picked.has(item.id)
  change(() => {
    for (const list of ['cards', 'frames']) {
      const mine = app.board[list].filter(moving), rest = app.board[list].filter(item => !moving(item))
      app.board[list] = front ? [...rest, ...mine] : [...mine, ...rest]
    }
  })
}

function setAll(items, name, value) {
  if (name === 'locked' && value && editing && items.some(item => item.id === editing.id)) finishEditing()
  const live = items.filter(item => itemOf(item.id) === item || edgeOf(item.id) === item)
  if (!live.length) return
  change(() => {
    for (const item of live) if (!item.locked || name === 'locked') value === undefined ? delete item[name] : item[name] = value
  })
  if (name === 'locked') drawNow()
}

function setStatus(cards, status) {
  change(() => {
    for (const card of cards) {
      if (card.locked) continue
      card.status = status
      if (card.decision) status === 'confirmed' ? delete card.decision.reopened : card.decision.reopened = true
    }
  })
}
function openStatusMenu(at, cards) {
  openMenu(at, [...STATUSES, ['', '不标状态']].map(([key, name]) => ({ label: name, checked: cards.every(card => card.status === key), run: () => setStatus(cards, key) })), { label: '状态' })
}

function tidy(items) {
  const roots = [...new Set(items.filter(item => item.kind === 'card').map(card => rootOf(app.board, card)))].filter(root => childrenOf(app.board, root.id).length)
  if (roots.length) change(() => roots.forEach(root => layoutTree(app.board, root)))
  else align(items, 'grid')
}

// 锁定的不动，也不拿它当基准。
function align(items, how) {
  const free = items.filter(item => !item.locked)
  if (free.length > 1) change(() => alignItems(free, how))
  else if (items.length > 1) say('锁定的内容不会动，要先解锁。')
}

function nudge(dx, dy) {
  const items = withContents(pickedItems())
  if (items.length) change(() => items.forEach(item => { item.x += dx; item.y += dy }), { merge: 'nudge' })
}

function addToTodo(cards) {
  const seen = seenBox(), lists = app.board.cards.filter(card => card.kind === 'todo' && !card.locked && card.items.length < SHOWN.todo), list = lists.find(card => overlaps(boxOf(card), seen)) || lists[0]
  if (!list && !hasRoom()) return
  const wanted = cards.filter(card => !list?.items.some(item => item.from === card.id)), room = SHOWN.todo - (list?.items.length || 0)
  change(() => {
    const box = boxAround(cards), into = list || make('todo', freeSpot(app.board, { x: box.x + box.w + 48, y: box.y, w: KINDS.todo.w, h: 160 }), { title: '待办清单', items: [] })
    into.items.push(...wanted.slice(0, room).map(card => ({ ...blankTodo(), text: nameOf(card), owner: card.owner || '', from: card.id })))
    return into
  }, { then: into => say(!wanted.length ? `「${nameOf(into)}」里已经有了。` : wanted.length > room ? `「${nameOf(into)}」最多 ${SHOWN.todo} 条，还有 ${wanted.length - room} 项没加进去。` : `加进了「${nameOf(into)}」。`, { label: '看一眼', run: () => reveal(into.id) }) })
}

// ---- 剪贴板 ----

let clip = null
const CLIP_TYPE = 'application/x-longe-whiteboard'

function takeCopy(event, cut) {
  const items = pickedItems()
  // 在两边的栏里选中了一段字，要的是那段字。点回画布以后，那段字还显得是选中的，就不算了。
  if (event.target.closest?.('textarea,input,.viewer,.boardSurface') || String(getSelection()) && !stage.contains(document.activeElement) || !items.length || shut()) return
  const data = collect(items, cut), all = [...data.cards, ...data.frames]
  if (cut && all.some(item => item.locked)) return say('锁定的内容要先解锁才能删。')
  const ids = new Set(all.map(item => item.id)), text = markdownOf(app.board, ids)
  event.preventDefault()
  clip = { data, text, times: cut ? -1 : 0 }
  event.clipboardData.setData('text/plain', text)
  try { event.clipboardData.setData(CLIP_TYPE, JSON.stringify(data)) } catch { /* 有的浏览器不收自定类型，那就只在这个窗口里能贴回原样 */ }
  if (cut) deleteSelection(ids)
}
addEventListener('copy', event => takeCopy(event, false))
addEventListener('cut', event => takeCopy(event, true))

// 打不开的白板、放映中和看着文件时，什么也不往白板上放。
const shut = () => app.closed || replacing || showing || !byId('viewer').hidden

addEventListener('paste', event => {
  if (event.target.closest?.('textarea,input,.boardSurface') || shut()) return
  const data = event.clipboardData, text = data.getData('text/plain')
  // Word 和 Excel 复制时会同时带一张图，这时要的是字；从文件夹里复制文件时，字只是文件名。
  const files = [...data.files].filter((file, n, all) => !text.trim() || all.some(one => text.includes(one.name)))
  event.preventDefault()
  const over = pointer.x > 0 && stage.contains(document.elementFromPoint(pointer.x, pointer.y)), at = over ? toWorld(pointer.x, pointer.y) : middle()
  let raw = null
  try { raw = JSON.parse(data.getData(CLIP_TYPE)) } catch { raw = clip && text === clip.text ? clip.data : null }
  if (raw) return pasteItems(raw, clip?.text === text ? clip : null, at)
  if (files.length) return addFiles(files, at)
  if (!text.trim()) return
  const board = boardFrom(text)
  if (board) return bringIn(board, '粘贴的白板')
  const cells = tableFrom(text)
  if (!hasRoom()) return
  if (cells) {
    const [cols, ...rows] = cellsThatFit(cells, SHOWN.rows + 1, SHOWN.cols)
    change(() => make('table', at, { cols, rows, w: Math.max(320, Math.min(960, widest([cols, ...rows]) * 140)) }), { then: putDown })
  } else if (text.length > SHOWN.text) addFiles([new File([text], '粘贴的文字.txt')], at)
  else change(() => make(text.length > 400 || text.includes('\n') ? 'note' : 'card', at, text.length > 400 || text.includes('\n') ? { body: text.trim(), w: 320 } : { title: text.trim() }), { then: putDown })
})

function putDown(card) {
  settle(card)
  pick([card.id])
  keepSeen(card)
}

function pasteItems(raw, own, at) {
  const { board, dropped } = cleanBoard(raw, { keepIds: false }), box = boxAround([...board.frames, ...board.cards])
  if (!box) return say('没有能贴上来的内容。')
  if (!hasRoom(countOf(board))) return
  const times = own ? ++own.times : 1, inView = overlaps(box, seenBox())
  const [dx, dy] = inView ? [times * 24, times * 24] : [at.x - box.x - box.w / 2, at.y - box.y - box.h / 2]
  change(() => insert(board, dx, dy), { then: made => { pick(made.map(item => item.id)); bringIntoView(boxAround(made)) } })
  if (dropped) say(`有 ${dropped} 项没有贴上来：认不出，或者超过了两千项。`)
}

function copyMarkdown(ids, title) {
  const done = copyText(markdownOf(app.board, ids, title))
  say(done ? '复制好了，可以贴到文档或聊天里。' : '没能复制。请选中内容后按 ' + keyName('Mod+C') + '。')
}

// ---- 放进图片、文件和别处的白板 ----

const OLD_OFFICE = new Set(['doc', 'xls', 'ppt'])
const MAX_FILE = 20 * 1048576

function chooseFiles(point = middle()) {
  const input = h('input', { type: 'file', multiple: true, class: 'offscreen' })
  input.addEventListener('change', () => { addFiles([...input.files], point); input.remove() })
  input.addEventListener('cancel', () => input.remove())
  document.body.append(input)
  input.click()
}

// 放在哪一块在放下的时候就定了，读和传的这一会儿换了白板，就不往新的那块上放。
async function addFiles(files, point) {
  const { id } = app, here = () => app.id === id && !app.closed && !replacing, boards = []
  let spot = { x: point.x, y: point.y }, left = 0
  for (const file of files) {
    const before = boards.length
    try {
      const made = here() ? await addFile(file, spot, here, boards) : null
      if (made) spot = { x: made.x + made.w + 24, y: made.y }
    } catch (error) { say(inWords(error)) }
    if (!here() && boards.length === before) left++
  }
  if (left) say(`换了白板，有 ${left} 份没有放进来。`)
  // 白板文件会换到新开的那块，所以最后才开。
  for (const { board, name } of boards) await bringIn(board, name)
}

async function addFile(file, spot, here, boards) {
  const name = file.name || '粘贴的图片.png', extension = extensionOf(name) || { 'image/png': 'png', 'image/jpeg': 'jpg', 'image/gif': 'gif', 'image/webp': 'webp' }[file.type] || ''
  if (file.size > MAX_FILE) throw new Error(`「${name}」有 ${sizeText(file.size)}，一份最多 20 MB。`)
  const bytes = new Uint8Array(await file.arrayBuffer())
  if (extension === 'json') { const board = boardFrom(decoder.decode(bytes)); if (board) return void boards.push({ board, name: name.replace(/\.json$/i, '') }) }
  if (!here() || !hasRoom()) return null
  const image = Object.hasOwn(MIME, extension)
  let ratio = 0, width = 0
  if (image) ({ ratio, width } = await measureImage(`data:${MIME[extension]};base64,${toBase64(bytes)}`, name))
  else if (OLD_OFFICE.has(extension)) throw new Error(`「${name}」是旧格式。在 Office 里另存为 .${extension}x 再放进来。`)
  // 先看打不打得开：放进来又打不开，不如不收。
  else await previewFile(name, bytes).catch(error => { throw new Error(/不是文本/.test(error.message) ? `思维白板打不开「${name}」。能收图片，Word、Excel、PowerPoint 的新格式，CSV 和各种纯文本。` : `「${name}」：${error.message}`) })
  if (bytes.length > PART * 8) say(`正在放进「${name}」…`)
  const { asset } = await send('saveAsset', { extension: extension || 'txt' }, bytes)
  if (bytes.length > PART * 8) hush()
  if (!here() || !hasRoom()) return null
  return change(() => make(image ? 'image' : 'file', spot, { asset, name, bytes: bytes.length, ratio, ...image && { w: Math.max(MIN_W, Math.min(560, width || 360)) } }), { then: putDown })
}

function measureImage(url, name) {
  return new Promise((resolve, reject) => {
    const image = new Image()
    image.onload = () => resolve({ ratio: image.naturalWidth && image.naturalHeight ? image.naturalWidth / image.naturalHeight : 1.5, width: image.naturalWidth })
    image.onerror = () => reject(new Error(`「${name}」不是能显示的图片，可能已经损坏。`))
    image.src = url
  })
}

// 认出别处导出的白板：导出数据里 boards 文件夹中的一份，或者只有内容的 JSON。
function boardFrom(text) {
  if (!/^\s*\{/.test(text) || !text.includes('"cards"')) return null
  try {
    const raw = JSON.parse(text), board = Array.isArray(raw.cards) ? raw : raw.board
    return Array.isArray(board?.cards) ? { ...board, name: raw.name } : null
  } catch { return null }
}

async function bringIn(raw, name) {
  if (shut()) return
  const turn = ++opening
  const { board, dropped } = cleanBoard(raw)
  try {
    const row = await createBoard(freeName(cutName(raw.name) || cutName(name) || '带进来的白板'), board)
    if (turn !== opening || shut()) return
    if (await openBoard(row.id)) {
      let missing = 0
      for (const asset of new Set(board.cards.map(card => card.asset).filter(Boolean))) await ask('readAsset', { asset }).catch(error => { if (error.code === 'missing') missing++ })
      say([`开了一块新白板「${row.name}」。`, dropped && `有 ${dropped} 项没有带进来：认不出，或者超过了两千项。`, missing && `有 ${missing} 份图片或文件不在这台电脑上。`].filter(Boolean).join(''))
    }
  } catch (error) { say(inWords(error)) }
}

stage.addEventListener('dragover', event => { if (event.dataTransfer.types.includes('Files') && !shut()) { event.preventDefault(); stage.classList.add('dropping') } })
stage.addEventListener('dragleave', event => { if (!stage.contains(event.relatedTarget)) stage.classList.remove('dropping') })
stage.addEventListener('drop', event => {
  event.preventDefault()
  stage.classList.remove('dropping')
  if (!shut()) addFiles([...event.dataTransfer.files], toWorld(event.clientX, event.clientY))
})
addEventListener('dragover', event => event.preventDefault())
addEventListener('drop', event => event.preventDefault())

// ---- 工具、命令和快捷键 ----

function useTool(name) {
  tool = tool === name ? 'select' : name
  if (tool !== 'link') linkFrom = null
  stage.dataset.tool = tool
  for (const button of byId('dock').querySelectorAll('[data-tool]')) button.setAttribute('aria-pressed', String(button.dataset.tool === tool))
}

const TOOLS = [
  ['select', 'select', '选择', 'V'], ['card', 'card', '卡片', 'C'], ['note', 'note', '便签', 'N'], ['text', 'text', '标题', 'T'], ['flow', 'flow', '流程节点', 'F'], ['link', 'link', '连线', 'L'], ['section', 'section', '分区', 'G'],
  ['table', 'table', '表格', 'B'], ['todo', 'todo', '待办清单', 'D'], ['timeline', 'timeline', '时间线', 'M'], ['gantt', 'gantt', '甘特图', 'A'], ['media', 'image', '图片和文件', 'I']
]
const INSERT_WORDS = { card: 'card kapian', note: 'note bianqian', text: 'title biaoti', flow: 'flow liucheng', section: 'section fenqu', table: 'table biaoge', todo: 'todo daiban', timeline: 'timeline shijianxian', gantt: 'gantt gantetu', media: 'image file tupian wenjian' }

const one = kind => { const items = pickedItems(); return items.length === 1 && (!kind || items[0].kind === kind) ? items[0] : null }
const COMMANDS = [
  { group: '改', id: 'undo', name: '撤销', keys: 'Mod+Z', run: undo },
  { group: '改', id: 'redo', name: '重做', keys: 'Mod+Shift+Z', run: redo },
  { group: '改', id: 'edit', name: '改选中的内容', keys: 'F2', run: () => editItem(one()) },
  { group: '改', id: 'child', name: '接一张下级', keys: 'Tab', when: () => one('card'), run: () => addChild(one()) },
  { group: '改', id: 'next', name: '在导图里加同级，别处是改内容', keys: 'Enter', when: () => one(), run: () => { const item = one(); item.kind === 'card' && (item.parentId || childrenOf(app.board, item.id).length) ? addSibling(item) : editItem(item) } },
  { group: '改', id: 'duplicate', name: '原地再来一份', keys: 'Mod+D', run: duplicatePicked },
  { group: '改', id: 'delete', name: '删除', keys: 'Backspace', also: 'Delete', when: () => picked.size, run: removePicked },
  { group: '改', id: 'menu', name: '选中的内容还能做什么', keys: '.', run: () => menuForPicked() },
  { group: '改', id: 'tidy', name: '理齐', keys: 'Mod+Shift+L', run: () => {
    const items = pickedItems(), branches = app.board.cards.filter(card => card.parentId)
    items.length || branches.length ? tidy(items.length ? items : branches) : say('先选中几项，再理齐。')
  } },
  { group: '改', id: 'lock', name: '锁定或解锁', keys: 'Mod+Shift+K', when: () => pickedItems().length, run: () => setAll(pickedItems(), 'locked', pickedItems().every(item => item.locked) ? undefined : true) },
  { group: '看', id: 'fit', name: '看全部', keys: '0', run: fitAll },
  { group: '看', id: 'actual', name: '原大小', keys: '1', run: () => zoomAt(1, undefined, undefined, true) },
  { group: '看', id: 'in', name: '放大', keys: '=', also: '+', run: () => zoomAt(view.scale * 1.25, undefined, undefined, true) },
  { group: '看', id: 'out', name: '缩小', keys: '-', run: () => zoomAt(view.scale / 1.25, undefined, undefined, true) },
  { group: '看', id: 'all', name: '全选', keys: 'Mod+A', run: () => pick([...app.board.frames, ...app.board.cards].filter(item => nodes.has(item.id)).map(item => item.id)) },
  { group: '看', id: 'find', name: '查找', keys: 'Mod+F', run: () => openLeft('find') },
  { group: '看', id: 'outline', name: '目录', keys: 'O', run: () => openLeft('outline') },
  { group: '看', id: 'decide', name: '待定', keys: 'Q', run: () => openRight('decide') },
  { group: '看', id: 'details', name: '详情', keys: 'E', run: () => openRight('details') },
  { group: '看', id: 'show', name: '放映', keys: 'P', run: () => startShow() },
  { group: '看', id: 'help', name: '快捷键', keys: '?', run: () => openRight('keys') },
  { group: '放', id: 'insert', name: '选一种内容放进来', keys: '/', run: () => openInsert() },
  ...TOOLS.map(([id, , name, keys]) => ({ group: '放', id: `tool-${id}`, name, keys, run: () => id === 'link' ? linkByKey() : useTool(id) })),
  { group: '放', id: 'tool-hand', name: '拖动画布', keys: 'H', run: () => useTool('hand') }
]
const keysOf = command => app.prefs.keys?.[command.id] ?? command.keys

const KEY_NAMES = { Mod: IS_MAC ? '⌘' : 'Ctrl', Shift: IS_MAC ? '⇧' : 'Shift', Alt: IS_MAC ? '⌥' : 'Alt', Backspace: IS_MAC ? '⌫' : '退格', Enter: '回车', Escape: 'Esc', ' ': '空格', ArrowUp: '↑', ArrowDown: '↓', ArrowLeft: '←', ArrowRight: '→' }
const keyName = keys => keys.split(/\+(?=.)/).map(part => KEY_NAMES[part] || part).join(IS_MAC ? '' : '+')

function keysFrom(event) {
  const key = event.key.length === 1 ? event.key.toUpperCase() : event.key
  if (['Shift', 'Alt', 'Meta', 'Control', 'Dead', 'Process', 'Unidentified'].includes(key)) return ''
  // 问号、加号这类字符本来就要按 Shift，不再另记。
  const shift = event.shiftKey && (key.length > 1 || /[A-Z0-9]/.test(key))
  return [(IS_MAC ? event.metaKey : event.ctrlKey) && 'Mod', event.altKey && 'Alt', shift && 'Shift', key].filter(Boolean).join('+')
}

addEventListener('keydown', event => {
  // R-14. In a shadow tree the event target outside is the surface, not the focused input.
  if (replacing || event.target.closest?.('.boardSurface')) return
  const typing = event.target.closest?.('textarea,input'), inPanel = event.target.closest?.('[data-panel]')
  if (event.key === ' ' && !typing && !event.target.closest?.('button')) { event.preventDefault(); spaceDown = true; stage.classList.add('grab') }
  if (composing(event) || typing) return
  if (showing) return showKey(event)
  if (event.key === 'Escape') {
    if (popped) closePop()
    else if (cancelOp()) { /* 停下正在拖的 */ } else if (tool !== 'select') useTool('select')
    else if (!byId('viewer').hidden) closeViewer()
    else if (inPanel) stage.focus({ preventScroll: true })
    else if (picked.size) pick([])
    else return
    return event.preventDefault()
  }
  if (popped || !byId('viewer').hidden) return
  if (tool === 'link' && linkFrom && event.key === 'Enter' && one()?.kind && one() !== linkFrom) { event.preventDefault(); return connect(linkFrom, one()) }
  const keys = keysFrom(event)
  const command = COMMANDS.find(one => (keysOf(one) === keys || one.also === keys && !app.prefs.keys?.[one.id]) && (!one.when || one.when()))
  // 焦点在按钮或面板里时，Tab、回车和空格照常用来走动和按下。
  if (command && !(event.target !== stage && event.target !== document.body && !event.target.closest('.item') && ['Tab', 'Enter', ' '].includes(event.key))) {
    if (app.closed && command.group !== '看') return
    event.preventDefault()
    return command.run()
  }
  const step = { ArrowLeft: [-1, 0], ArrowRight: [1, 0], ArrowUp: [0, -1], ArrowDown: [0, 1] }[event.key]
  if (step && !inPanel && !event.metaKey && !event.ctrlKey) {
    event.preventDefault()
    if (event.altKey) return walk(...step, event.shiftKey)
    const far = event.shiftKey ? 40 : 8
    picked.size ? nudge(step[0] * far, step[1] * far) : look({ x: view.x - step[0] * 80, y: view.y - step[1] * 80 }, true)
  }
})
addEventListener('keyup', event => { if (event.key === ' ') { spaceDown = false; stage.classList.remove('grab') } })
addEventListener('blur', () => { spaceDown = false; stage.classList.remove('grab'); if (saver.dirty && !saver.problem) save() })

// 按住 Alt 用方向键，走到那个方向上最近的一项，再按住 Shift 就是多选一项。还没选中时，从画面中间最近的一项开始。
function walk(dx, dy, add) {
  const from = pickedItems().at(-1), { x, y } = from ? centerOf(from) : middle()
  if (!from) {
    const first = app.board.cards.filter(card => nodes.has(card.id)).map(card => ({ card, far: Math.hypot(centerOf(card).x - x, centerOf(card).y - y) })).sort((a, b) => a.far - b.far)[0]
    if (first) { pick([first.card.id]); keepSeen(first.card) }
    return
  }
  const near = app.board.cards.filter(card => nodes.has(card.id) && !picked.has(card.id)).map(card => { const at = centerOf(card); return { card, along: (at.x - x) * dx + (at.y - y) * dy, off: Math.abs(dx ? at.y - y : at.x - x) } })
    .filter(one => one.along > 8).sort((a, b) => a.along + a.off * 2 - b.along - b.off * 2)[0]
  if (near) { pick([near.card.id], { add }); keepSeen(near.card) }
}

// 从键盘打开选中内容的菜单，挨着操作条上的「更多」。
function menuForPicked() {
  const more = byId('bar').querySelector('[data-more]'), box = stageBox()
  openItemMenu(more && !byId('bar').hidden ? more : { x: box.left + box.width / 2 - 100, y: box.top + box.height / 3 })
}

const openInsert = () => {
  const point = stage.contains(document.elementFromPoint(pointer.x, pointer.y)) ? { ...pointer } : null, at = point || { x: innerWidth / 2 - 120, y: innerHeight / 3 }
  openMenu(at, TOOLS.filter(([id]) => INSERT_WORDS[id]).map(([id, picture, name, keys]) => ({ label: name, words: INSERT_WORDS[id], icon: picture, hint: keyName(keysOf(COMMANDS.find(one => one.id === `tool-${id}`))), run: () => addAt(id, point ? toWorld(point.x, point.y) : middle()) })), { label: '放进来', filter: '放什么进来' })
}

// ---- 打开 ----

function useTheme(theme) {
  if (theme === 'dark' || theme === 'light') document.documentElement.dataset.theme = theme
  showMap()
}

function savePrefs(changes) {
  Object.assign(app.prefs, changes)
  return ask('savePrefs', { prefs: app.prefs }).catch(() => say(REASONS.bad_prefs))
}

function leave() {
  save()
  keepView()
  const kept = Object.fromEntries([...Object.entries(app.prefs.views || {}).filter(([id]) => !views.has(id) && app.boards.some(row => row.id === id)), ...views].slice(-40))
  if (JSON.stringify(kept) !== JSON.stringify(app.prefs.views || {})) savePrefs({ views: kept })
}

document.addEventListener('visibilitychange', () => document.visibilityState === 'hidden' ? leave() : refresh())
addEventListener('pagehide', () => { finishEditing(); leave() })
addEventListener('focus', refresh)
addEventListener('longe:workspace', ({ detail }) => {
  if (detail?.preferences?.theme) useTheme(detail.preferences.theme)
  if (detail?.agentAccessChanged) void refresh({ locksOnly: true })
})

buildTop()
buildDock()
buildZoom()
useTool('select')
useTheme(Longe.theme)
if (Longe.checking) {
  // 试启动时还不能找后台程序，画得出界面就算好。
  app.closed = ''
  showBoard({})
  Longe.ready()
} else {
  // D-127, R-103. Flush active inline edit and debounced board save before close;
  // registering onFlush also keeps generic DOM scraping off dynamic canvas editors.
  Longe.draft?.onFlush(async () => {
    finishEditing()
    if (!app.closed) await settled()
    const result = await flushDecisions()
    if (saver.dirty || saver.running || saver.problem) {
      const code = saver.problem?.code
      return {
        saved: false,
        hasUnsaved: true,
        reason: app.closed ? 'OFFLINE' : code === 'STORAGE_PAUSED' ? 'STORAGE_PAUSED' : (code === 'too_large' ? 'DRAFT_TOO_LARGE' : 'UNAVAILABLE')
      }
    }
    return result
  })
  Longe.ready()
  void readDecisions().then(start)
}
