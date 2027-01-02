// 思维白板 · 画布：看哪儿、画出来、选中、拖动、缩放

const byId = name => document.getElementById(name)
const stage = byId('stage'), world = byId('world'), framesLayer = byId('frames'), cardsLayer = byId('cards'), linesLayer = byId('lines'), overlay = byId('overlay')
const MIN_SCALE = 0.1, MAX_SCALE = 3
const view = { x: 0, y: 0, scale: 1 }
const views = new Map()
const picked = new Set()
let tool = 'select', op = null, spaceDown = false
let pointer = { x: 200, y: 200 }

const cardOf = id => app.board.cards.find(card => card.id === id)
const itemOf = id => cardOf(id) || app.board.frames.find(frame => frame.id === id)
const edgeOf = id => app.board.edges.find(edge => edge.id === id)
const pickedItems = () => [...picked].map(itemOf).filter(Boolean)
const pickedCards = () => [...picked].map(cardOf).filter(Boolean)

// ---- 看哪儿 ----

const stageBox = () => stage.getBoundingClientRect()
function toWorld(x, y) {
  const box = stageBox()
  return { x: (x - box.left - view.x) / view.scale, y: (y - box.top - view.y) / view.scale }
}
const toStage = box => ({ x: box.x * view.scale + view.x, y: box.y * view.scale + view.y, w: box.w * view.scale, h: box.h * view.scale })
const seenBox = () => ({ x: -view.x / view.scale, y: -view.y / view.scale, w: stage.clientWidth / view.scale, h: stage.clientHeight / view.scale })
const middle = () => { const box = seenBox(); return { x: box.x + box.w / 2, y: box.y + box.h / 2 } }

function look(next, smooth = false) {
  Object.assign(view, next)
  world.classList.toggle('gliding', smooth)
  world.style.transform = `translate(${view.x}px, ${view.y}px) scale(${view.scale})`
  stage.style.setProperty('--scale', view.scale)
  stage.classList.toggle('far', view.scale < 0.45)
  // 缩小以后点距翻倍，不让底纹糊成一片。
  const grid = 24 * view.scale * 2 ** Math.max(0, Math.ceil(Math.log2(0.6 / view.scale)))
  for (const [name, value] of [['--grid', grid], ['--grid-x', view.x % grid], ['--grid-y', view.y % grid]]) stage.style.setProperty(name, `${value}px`)
  byId('zoomNow').textContent = `${Math.round(view.scale * 100)}%`
  showSelection()
  showMap()
}

function zoomAt(scale, x = stage.clientWidth / 2, y = stage.clientHeight / 2, smooth = false) {
  scale = Math.max(MIN_SCALE, Math.min(MAX_SCALE, scale))
  const ratio = scale / view.scale
  look({ x: x - (x - view.x) * ratio, y: y - (y - view.y) * ratio, scale }, smooth)
}

// 装得下就全部放进来，但不小到看不清；装不下就从左上角看起。
function fit(box, { min = 0.7, max = 1, pad = 40, smooth = true } = {}) {
  if (!box) return look({ x: stage.clientWidth / 2, y: stage.clientHeight / 2, scale: 1 }, smooth)
  const room = { w: stage.clientWidth - pad * 2, h: stage.clientHeight - pad * 2 - 40 }
  const scale = Math.max(min, Math.min(max, room.w / box.w, room.h / box.h))
  const x = box.w * scale <= room.w + 1 ? (stage.clientWidth - box.w * scale) / 2 : pad
  const y = box.h * scale <= room.h + 1 ? (stage.clientHeight - 40 - box.h * scale) / 2 : pad
  look({ x: x - box.x * scale, y: y - box.y * scale, scale }, smooth)
}
const everything = () => boxAround([...app.board.frames, ...app.board.cards.filter(card => nodes.has(card.id))])
const fitAll = () => fit(everything(), { min: MIN_SCALE })

function reveal(id) {
  let item = itemOf(id)
  if (!item) return
  // A-13、A-16。目录和查找也不能替用户展开锁定的上级。只展开抵达它所需的那一段。
  const expand = []
  for (let up = item; (up = cardOf(up.parentId));) {
    if (!up.collapsed) continue
    if (up.locked) { item = up; expand.length = 0 }
    else expand.push(up)
  }
  if (item.id !== id) say('上级卡片已锁定，解锁后才能展开。')
  if (expand.length) change(() => { for (const up of expand) delete up.collapsed }, { quiet: true })
  drawNow()
  pick([item.id])
  const box = boxOf(item), scale = Math.max(view.scale, 0.8)
  look({ x: stage.clientWidth / 2 - (box.x + box.w / 2) * scale, y: Math.max(64 - box.y * scale, stage.clientHeight / 2 - (box.y + box.h / 2) * scale), scale }, true)
}

function keepView() { if (app.id && !app.closed) views.set(app.id, [Math.round(view.x), Math.round(view.y), +view.scale.toFixed(3)]) }

function showBoard({ quiet }) {
  finishEditing()
  letGo(stage)
  clearSurfaceViews()
  nodes.clear()
  heights.clear()
  for (const layer of [framesLayer, cardsLayer, linesLayer]) layer.replaceChildren()
  for (const id of picked) if (!itemOf(id) && !edgeOf(id)) picked.delete(id)
  // 换进来的是别处存的样子，再退回这里以前的样子就把那边的改动盖掉了，所以撤销也清空。
  resetHistory()
  lastCell = null
  byId('bar').removeAttribute('data-key')
  // 菜单、连线工具和两边的面板都记着原来的对象，接着用就改到已经不在白板上的那一份去了。
  if (!quiet || !popped?.node.matches('.boardsPop')) closePop(!!quiet)
  if (!quiet || tool === 'link') useTool('select')
  if (!quiet) { picked.clear(); drafts.clear(); deciding = '' }
  byId('closed').hidden = true
  stage.classList.toggle('shut', !!app.closed)
  drawNow()
  showName()
  showSaved()
  if (!quiet) {
    const last = views.get(app.id) || app.prefs.views?.[app.id]
    Array.isArray(last) && last.every(Number.isFinite) && app.board.cards.length ? look({ x: last[0], y: last[1], scale: Math.max(MIN_SCALE, Math.min(MAX_SCALE, last[2])) }) : fit(everything(), { smooth: false })
  }
  showArrivedSurface()
  paintPanels(true)
}

// ---- 画出来 ----

const nodes = new Map()
let drawing = 0
const nodeOf = id => nodes.get(id)?.el
const forget = id => { const node = nodes.get(id); if (node) node.sign = '' }

function redraw() { drawing ||= requestAnimationFrame(drawNow) }

function drawNow() {
  cancelAnimationFrame(drawing)
  drawing = 0
  const { board } = app, hidden = hiddenIds(board), kids = new Map(), seen = new Set()
  for (const card of board.cards) if (card.parentId) kids.set(card.parentId, (kids.get(card.parentId) || 0) + 1)
  const put = (layer, list, make, signOf) => list.forEach((item, place) => {
    seen.add(item.id)
    let node = nodes.get(item.id)
    const sign = signOf(item)
    if (!node || node.sign !== sign && editing?.id !== item.id) {
      const el = make(item), place = placeIn(node?.el)
      if (node) releaseSurfaceView(node.el)
      node?.el.replaceWith(el)
      nodes.set(item.id, node = { el, sign })
      focusAt(el, place)
    }
    if (layer.children[place] !== node.el) layer.insertBefore(node.el, layer.children[place] || null)
    Object.assign(node.el.style, { left: `${item.x}px`, top: `${item.y}px`, width: `${item.w}px`, ...item.kind && item.kind !== 'surface' ? {} : { height: `${item.h}px` } })
    node.el.classList.toggle('picked', picked.has(item.id))
  })
  put(framesLayer, board.frames, renderFrame, frame => JSON.stringify([frame.title, frame.note, frame.color, frame.locked]))
  const day = today()
  put(cardsLayer, board.cards.filter(card => !hidden.has(card.id)), renderCard, card =>
    JSON.stringify({ ...card, ui: undefined, x: 0, y: 0, h: 0, w: card.kind === 'gantt' ? card.w : 0 }) + (kids.get(card.id) || '') + (card.collapsed ? below(board, card.id).length : '') + day)
  for (const [id, { el }] of nodes) if (!seen.has(id)) {
    letGo(el)
    releaseSurfaceView(el)
    el.remove()
    nodes.delete(id)
  }
  for (const card of board.cards) { const el = nodeOf(card.id); if (el) heights.set(card.id, el.offsetHeight) }
  drawLines(hidden)
  byId('empty').hidden = !!(app.closed || board.cards.length || board.frames.length || showing)
  showSelection()
  showMap()
}

function renderFrame(frame) {
  return h('section', { class: 'frame', 'data-id': frame.id, 'data-color': frame.color || null, 'aria-label': `分区：${nameOf(frame)}` },
    h('header', { class: 'frameHead' }, h('div', { class: 'frameName' }, h('h2', null, frame.title || h('span', { class: 'hint' }, '双击写题目')), frame.note && h('p', null, frame.note)), frame.locked && h('span', { class: 'locked', title: '已锁定' }, icon('lock'))))
}

const svg = (tag, props, ...children) => {
  const el = document.createElementNS('http://www.w3.org/2000/svg', tag)
  for (const [name, value] of Object.entries(props)) if (value != null) el.setAttribute(name, value)
  el.append(...children)
  return el
}

// 线从离得近的两边出来。来回各有一条时各让开一点。
function lineBetween(a, b, shift = 0, tree = false) {
  const ax = a.x + a.w / 2, ay = a.y + a.h / 2, bx = b.x + b.w / 2, by = b.y + b.h / 2
  const across = tree || Math.max(b.x - a.x - a.w, a.x - b.x - b.w) >= Math.max(b.y - a.y - a.h, a.y - b.y - b.h)
  const sign = across ? Math.sign(bx - ax) || 1 : Math.sign(by - ay) || 1
  const from = across ? [sign > 0 ? a.x + a.w : a.x, ay + shift] : [ax + shift, sign > 0 ? a.y + a.h : a.y]
  const to = across ? [sign > 0 ? b.x : b.x + b.w, by + shift] : [bx + shift, sign > 0 ? b.y : b.y + b.h]
  const bend = Math.max(20, Math.min(110, Math.abs(across ? to[0] - from[0] : to[1] - from[1]) / 2)) * sign
  const c1 = across ? [from[0] + bend, from[1]] : [from[0], from[1] + bend], c2 = across ? [to[0] - bend, to[1]] : [to[0], to[1] - bend]
  const half = n => (from[n] + 3 * c1[n] + 3 * c2[n] + to[n]) / 8, wing = 4.5, tip = -9 * sign
  return { d: `M${from}C${c1} ${c2} ${to}`, x: half(0), y: half(1), head: across ? `M${to[0] + tip} ${to[1] - wing}L${to}L${to[0] + tip} ${to[1] + wing}` : `M${to[0] - wing} ${to[1] + tip}L${to}L${to[0] + wing} ${to[1] + tip}` }
}

function drawLines(hidden) {
  const { board } = app, all = [], cards = new Map(board.cards.map(card => [card.id, card])), pairs = new Set(board.edges.map(edge => `${edge.from}>${edge.to}`))
  const colorUp = card => { for (let up = card; up; up = cards.get(up.parentId)) if (up.color) return up.color; return null }
  for (const card of board.cards) {
    const parent = cards.get(card.parentId)
    if (parent && !hidden.has(card.id)) all.push(svg('path', { class: 'branch', d: lineBetween(boxOf(parent), boxOf(card), 0, true).d, 'data-color': colorUp(card) }))
  }
  // 收起来的下级上的连线，画到它露出来的那一级。
  const shown = id => { let card = cards.get(id); while (card && hidden.has(card.id)) card = cards.get(card.parentId); return card }
  for (const edge of board.edges) {
    const from = shown(edge.from), to = shown(edge.to)
    if (!from || !to || from === to) continue
    const line = lineBetween(boxOf(from), boxOf(to), pairs.has(`${edge.to}>${edge.from}`) ? edge.from < edge.to ? 9 : -9 : 0)
    all.push(svg('g', { class: `edge${picked.has(edge.id) ? ' picked' : ''}${edge.dashed ? ' dashed' : ''}`, 'data-id': edge.id, 'data-color': edge.color || null },
      svg('path', { class: 'hit', d: line.d }), svg('path', { class: 'wire', d: line.d }), svg('path', { class: 'head', d: line.head }),
      ...edge.label ? [svg('text', { x: line.x, y: line.y, dy: '0.35em' }, edge.label)] : []))
  }
  fillWith(linesLayer, ...all)
}

// ---- 选中 ----

function pick(ids, { add = false } = {}) {
  const before = [...picked].join()
  if (!add) picked.clear()
  for (const id of ids) add && picked.has(id) ? picked.delete(id) : picked.add(id)
  if ([...picked].join() === before) return
  if (editing && !picked.has(editing.id)) finishEditing()
  for (const [id, { el }] of nodes) el.classList.toggle('picked', picked.has(id))
  for (const el of linesLayer.querySelectorAll('.edge')) el.classList.toggle('picked', picked.has(el.dataset.id))
  showSelection()
  showDetails()
}

function showSelection() {
  const items = pickedItems().filter(item => nodes.has(item.id)), only = items.length === 1 && picked.size === 1 ? items[0] : null
  const busy = op?.moving || showing || app.closed
  overlay.replaceChildren()
  if (!items.length || showing) return showBar(null)
  const box = toStage(boxAround(items))
  if (items.length > 1) overlay.append(h('div', { class: 'around', style: { left: `${box.x - 8}px`, top: `${box.y - 8}px`, width: `${box.w + 16}px`, height: `${box.h + 16}px` } }))
  if (only && !only.locked && !busy) {
    // 交互卡片能调宽高，其他卡片随内容长高。
    const spots = only.kind ? [[only.kind === 'surface' ? 'se' : 'e', box.x + box.w, box.y + box.h]] : [['nw', box.x, box.y], ['ne', box.x + box.w, box.y], ['sw', box.x, box.y + box.h], ['se', box.x + box.w, box.y + box.h]]
    for (const [side, x, y] of spots) overlay.append(h('span', { class: `size ${side}`, 'data-size': side, style: { left: `${x}px`, top: `${y}px` } }))
    if (only.kind && !editing) for (const [side, x, y] of [['top', box.x + box.w / 2, box.y - 20], ['right', box.x + box.w + (childrenOf(app.board, only.id).length ? 34 : 24), box.y + box.h / 2], ['bottom', box.x + box.w / 2, box.y + box.h + 20], ['left', box.x - 24, box.y + box.h / 2]])
      overlay.append(h('button', { type: 'button', class: 'grow', tabindex: '-1', 'data-grow': side, 'data-tip': '点一下接出一个，拖过去连线', 'aria-label': `从${{ top: '上', right: '右', bottom: '下', left: '左' }[side]}边接出一个`, style: { left: `${x}px`, top: `${y}px` } }, icon('plus')))
  }
  showBar(busy || editing ? null : box)
}

// ---- 指针 ----

function hitCard(x, y, except = new Set()) {
  const point = toWorld(x, y)
  return app.board.cards.filter(card => nodes.has(card.id) && !except.has(card.id) && inside(boxOf(card), point.x, point.y)).at(-1) || null
}

// 拖一项会带上什么：分区带上框里的，卡片带上它的下级。锁住的不动。
function withContents(items) {
  const all = new Set()
  const add = item => {
    if (item.locked || all.has(item)) return
    all.add(item)
    if (item.kind === 'card') below(app.board, item.id).forEach(add)
    if (!item.kind) {
      app.board.cards.filter(card => frameOf(app.board, card) === item).forEach(add)
      app.board.frames.filter(frame => frame !== item && frame.x >= item.x && frame.y >= item.y && frame.x + frame.w <= item.x + item.w && frame.y + frame.h <= item.y + item.h).forEach(add)
    }
  }
  items.forEach(add)
  return [...all]
}

function snap(box, others) {
  const near = 6 / view.scale, best = { x: null, y: null }
  for (const other of others) for (const [axis, size] of [['x', 'w'], ['y', 'h']]) for (const mine of [0, 0.5, 1]) for (const theirs of [0, 0.5, 1]) {
    const at = other[axis] + other[size] * theirs, off = at - (box[axis] + box[size] * mine)
    if (Math.abs(off) <= near && (!best[axis] || Math.abs(off) < Math.abs(best[axis].off))) best[axis] = { off, at }
  }
  return best
}

function showGuides(best) {
  fillWith(byId('guides'), ...['x', 'y'].filter(axis => best?.[axis]).map(axis => h('i', { class: axis, style: axis === 'x' ? { left: `${best.x.at * view.scale + view.x}px` } : { top: `${best.y.at * view.scale + view.y}px` } })))
}

function moving(items, start, copyFirst) {
  const before = snapshot(), still = { move() {}, end() {} }
  if (copyFirst) {
    const made = duplicate(items, 0, 0)
    // 满了，没有拖出来的那一份，原来的也不动。
    if (made === items) return still
    items = made
  }
  const all = withContents(items), from = all.map(item => [item.x, item.y]), first = items.filter(item => !item.locked), box = first.length && boxAround(first)
  if (!all.length) return still
  const ids = new Set(all.map(item => item.id)), seen = seenBox()
  const others = [...app.board.cards, ...app.board.frames].filter(item => !ids.has(item.id) && nodes.has(item.id)).map(boxOf).filter(other => overlaps(other, seen)).slice(0, 300)
  const joins = items.length === 1 && items[0].kind === 'card'
  let onto = null
  const mark = (id, name) => { for (const el of world.querySelectorAll(`.${name}`)) el.classList.remove(name); if (id) nodeOf(id)?.classList.add(name) }
  return {
    moving: true,
    move(point, event) {
      let dx = point.x - start.x, dy = point.y - start.y
      const best = event.metaKey || event.ctrlKey ? null : snap({ ...box, x: box.x + dx, y: box.y + dy }, others)
      if (best?.x) dx += best.x.off
      if (best?.y) dy += best.y.off
      all.forEach((item, n) => { item.x = Math.round(from[n][0] + dx); item.y = Math.round(from[n][1] + dy) })
      // 拖到另一张卡片上松手，就接到它下面。两边都没有上下级时要按住 Alt，免得叠放时误接。
      const target = joins && hitCard(event.clientX, event.clientY, ids)
      onto = target?.kind === 'card' && !target.locked && (event.altKey || target.parentId || items[0].parentId || childrenOf(app.board, target.id).length) ? target : null
      mark(onto?.id, 'joining')
      mark(!onto && items[0].kind && frameOf(app.board, items[0])?.id, 'receiving')
      showGuides(onto ? null : best)
      redraw()
    },
    end() {
      mark(null, 'joining')
      mark(null, 'receiving')
      showGuides(null)
      if (onto) { items[0].parentId = onto.id; delete onto.collapsed; placeChild(items[0], onto) }
      record(before)
    },
    cancel() { mark(null, 'joining'); mark(null, 'receiving'); showGuides(null); restore(before) }
  }
}

function sizing(item, side, start) {
  const before = snapshot(), was = { x: item.x, y: item.y, w: item.w, h: item.h }
  return {
    moving: true,
    move(point) {
      const dx = Math.round(point.x - start.x), dy = Math.round(point.y - start.y)
      if (side.includes('e')) item.w = Math.max(item.kind === 'surface' ? 280 : MIN_W, Math.min(MAX_W * (item.kind ? 1 : 8), was.w + dx))
      if (side.includes('w')) { item.w = Math.max(MIN_W, was.w - dx); item.x = was.x + was.w - item.w }
      if (side.includes('s')) item.h = Math.max(item.kind === 'surface' ? 140 : 80, Math.min(2e4, was.h + dy))
      if (side.includes('n')) { item.h = Math.max(80, was.h - dy); item.y = was.y + was.h - item.h }
      redraw()
    },
    end() { record(before) },
    cancel() { Object.assign(item, was); redraw() }
  }
}

function connecting(card, side) {
  const line = svg('path', { class: 'wire drawing' })
  linesLayer.append(line)
  let target = null
  return {
    moving: true,
    move(point, event) {
      const hit = hitCard(event.clientX, event.clientY, new Set([card.id]))
      if (hit !== target) { nodeOf(target?.id)?.classList.remove('joining'); nodeOf(hit?.id)?.classList.add('joining'); target = hit }
      line.setAttribute('d', lineBetween(boxOf(card), target ? boxOf(target) : { x: point.x, y: point.y, w: 0, h: 0 }).d)
    },
    end(point, event, moved) {
      line.remove()
      nodeOf(target?.id)?.classList.remove('joining')
      if (!moved) return side ? growFrom(card, side) : linkNext(card)
      useTool('select')
      if (target) connect(card, target)
      else if (hasRoom(2)) change(() => { const made = make(card.kind === 'flow' ? 'flow' : 'card', { x: point.x - 80, y: point.y - 24 }); app.board.edges.push(newEdge(card, made)); return made }, { then: made => { settle(made); beginNew(made); keepSeen(made) } })
    },
    cancel() { line.remove(); nodeOf(target?.id)?.classList.remove('joining') }
  }
}

function rubberBand(start, add) {
  const box = byId('marquee'), base = add ? [...picked] : [], areaOf = point => ({ x: Math.min(start.x, point.x), y: Math.min(start.y, point.y), w: Math.abs(point.x - start.x), h: Math.abs(point.y - start.y) })
  const section = tool === 'section'
  return {
    move(point) {
      const area = areaOf(point), at = toStage(area)
      Object.assign(box.style, { left: `${at.x}px`, top: `${at.y}px`, width: `${at.w}px`, height: `${at.h}px` })
      box.hidden = false
      if (section) return
      const hit = [...app.board.cards.filter(card => nodes.has(card.id) && overlaps(boxOf(card), area)), ...app.board.frames.filter(frame => frame.x >= area.x && frame.y >= area.y && frame.x + frame.w <= area.x + area.w && frame.y + frame.h <= area.y + area.h)]
      pick([...new Set([...base, ...hit.map(item => item.id)])])
    },
    end(point, event, moved) {
      box.hidden = true
      if (!section) return moved || pick(base)
      const area = areaOf(point)
      useTool('select')
      addSection(moved && area.w > 60 && area.h > 40 ? area : { x: start.x, y: start.y, w: 640, h: 420 })
    },
    cancel() { box.hidden = true }
  }
}

function panning(event) {
  const from = { x: event.clientX - view.x, y: event.clientY - view.y }
  stage.classList.add('grabbing')
  const stop = () => stage.classList.remove('grabbing')
  return { move(point, event) { look({ x: event.clientX - from.x, y: event.clientY - from.y }) }, end: stop, cancel: stop }
}

function dragBar(card, bar, event) {
  const item = card.items.find(one => one.id === bar.closest('[data-item]').dataset.item), end = event.target.dataset.end, before = snapshot()
  const { days } = ganttSpan(card), day = bar.parentElement.getBoundingClientRect().width / days, startX = event.clientX, was = { start: item.start, end: item.end }
  return {
    moving: true,
    move(point, event) {
      const n = Math.round((event.clientX - startX) / day)
      if (end !== 'end') item.start = addDays(was.start, n)
      if (end !== 'start') item.end = addDays(was.end, n)
      if (item.start > item.end) end === 'start' ? item.start = item.end : item.end = item.start
      const shift = daysBetween(was.start, item.start), length = daysBetween(item.start, item.end) + 1
      Object.assign(bar.style, { transform: `translateX(${shift * day / view.scale}px)`, width: `${length / days * 100}%` })
      bar.title = `${shortDay(item.start)} 至 ${shortDay(item.end)}`
    },
    end() { record(before); forget(card.id); redraw() },
    cancel() { Object.assign(item, was); forget(card.id); redraw() }
  }
}

stage.addEventListener('pointerdown', event => {
  const { target } = event
  if (op || event.button === 2 || target.closest('[data-ui],textarea,input')) return
  closePop(false)
  const start = toWorld(event.clientX, event.clientY)
  const item = itemOf(target.closest('.item,.frame')?.dataset.id), edge = target.closest('.edge')
  const free = event.button === 1 || spaceDown || tool === 'hand' || showing || app.closed || event.pointerType === 'touch' && !item && !edge && tool === 'select'
  // 分区只有题目那一条和选中以后才能拖，框里的空地照样能拉出选择框。
  const frameGrip = item && !item.kind && (target.closest('.frameHead') || picked.has(item.id))
  let next = null
  if (free) next = panning(event)
  else if (target.dataset.size) next = sizing(pickedItems()[0], target.dataset.size, start)
  else if (target.closest('[data-grow]')) next = connecting(pickedCards()[0], target.closest('[data-grow]').dataset.grow)
  else if (target.closest('button')) return
  else if (tool === 'link') { if (!item?.kind) return useTool('select'); if (linkFrom && linkFrom !== item) return connect(linkFrom, item); next = connecting(item, null) }
  else if (tool !== 'select' && tool !== 'section') { event.preventDefault(); const kind = tool; useTool('select'); return addAt(kind, start, !!item?.kind) }
  else if (edge) return pick([edge.dataset.id], { add: event.shiftKey })
  else if (item?.kind || frameGrip) {
    const bar = target.closest('.bar'), was = picked.has(item.id)
    if (event.shiftKey) pick([item.id], { add: true })
    else if (!was) pick([item.id])
    if (!picked.has(item.id)) return
    next = bar && !item.locked ? dragBar(item, bar, event) : { late: true, one: !event.shiftKey && was && item.id, alt: event.altKey }
  } else next = rubberBand(start, event.shiftKey)
  if (editing && !nodeOf(editing.id)?.contains(target)) finishEditing()
  op = { ...next, start, x: event.clientX, y: event.clientY, id: event.pointerId, moved: false }
  if (event.button === 1) event.preventDefault()
})

addEventListener('pointermove', event => {
  pointer = { x: event.clientX, y: event.clientY }
  if (!op || event.pointerId !== op.id) return
  if (!op.moved) {
    if (Math.hypot(event.clientX - op.x, event.clientY - op.y) < 4) return
    op.moved = true
    try { stage.setPointerCapture(event.pointerId) } catch { /* 指针已经松开 */ }
    if (op.late) op = { ...op, ...moving(pickedItems(), op.start, op.alt) }
    showSelection()
  }
  op.move(toWorld(event.clientX, event.clientY), event)
})

addEventListener('pointerup', event => {
  if (!op || event.pointerId !== op.id) return
  const done = op
  op = null
  if (done.late && !done.moved) { if (done.one) pick([done.one]) }
  else done.end(toWorld(event.clientX, event.clientY), event, done.moved)
  showSelection()
})
addEventListener('pointercancel', () => cancelOp())
function cancelOp() {
  if (!op) return false
  const stopped = op
  op = null
  if (stopped.moved || !stopped.late) stopped.cancel?.()
  showSelection()
  return true
}

stage.addEventListener('dblclick', event => {
  const { target } = event
  if (app.closed || showing || target.closest('[data-ui],button,textarea,input,.bar') || tool !== 'select') return
  const item = itemOf(target.closest('.item,.frameHead')?.closest('[data-id]').dataset.id), edge = target.closest('.edge'), cell = target.closest('[data-cell]'), row = target.closest('[data-item]')
  if (edge) return editLabel(edgeOf(edge.dataset.id))
  if (cell && item) return editCell(item, ...cell.dataset.cell.split(':').map(Number))
  if (row && item?.kind === 'todo') return editTodo(item, item.items.find(one => one.id === row.dataset.item))
  if (item) return editItem(item)
  addAt('card', toWorld(event.clientX, event.clientY))
})

// 滚轮平移，按住 Ctrl 或 ⌘ 缩放。触控板双指捏合在浏览器里就是带 Ctrl 的滚轮。
stage.addEventListener('wheel', event => {
  if (event.target.closest('[data-ui]')) return
  event.preventDefault()
  const unit = event.deltaMode === 1 ? 16 : 1, box = stageBox()
  if (event.ctrlKey || event.metaKey) zoomAt(view.scale * Math.exp(-Math.max(-60, Math.min(60, event.deltaY * unit)) * 0.008), event.clientX - box.left, event.clientY - box.top)
  else look({ x: view.x - (event.shiftKey && !event.deltaX ? event.deltaY : event.deltaX) * unit, y: view.y - (event.shiftKey && !event.deltaX ? 0 : event.deltaY) * unit })
}, { passive: false })
// Safari 的捏合是另一组事件。
let pinchFrom = 1
stage.addEventListener('gesturestart', event => { event.preventDefault(); pinchFrom = view.scale })
stage.addEventListener('gesturechange', event => { event.preventDefault(); const box = stageBox(); zoomAt(pinchFrom * event.scale, event.clientX - box.left, event.clientY - box.top) })

stage.addEventListener('contextmenu', event => {
  if (event.target.closest('textarea,input,[data-ui]')) return
  event.preventDefault()
  if (app.closed || showing) return
  // 用键盘按出来的，没有指着哪一项，管的是选中的内容。
  if (event.pointerId === -1) return menuForPicked()
  const id = event.target.closest('.item,.frame,.edge')?.dataset.id
  if (id && !picked.has(id)) pick([id])
  if (!id) pick([])
  const cell = event.target.closest('[data-cell]')?.dataset.cell.split(':').map(Number)
  lastCell = cell ? { id, row: cell[0], col: cell[1] } : null
  showDetails()
  openItemMenu({ x: event.clientX, y: event.clientY })
})

// ---- 小地图：看不全时才出现 ----

const map = byId('map')
let mapScale = 1, mapFrom = { x: 0, y: 0 }
function showMap() {
  const all = everything(), seen = seenBox()
  const needed = all && !showing && !app.closed && stage.clientWidth > 720 && (all.x < seen.x - 8 || all.y < seen.y - 8 || all.x + all.w > seen.x + seen.w + 8 || all.y + all.h > seen.y + seen.h + 8)
  map.hidden = !needed
  if (!needed) return
  const area = { x: Math.min(all.x, seen.x), y: Math.min(all.y, seen.y) }
  area.w = Math.max(all.x + all.w, seen.x + seen.w) - area.x
  area.h = Math.max(all.y + all.h, seen.y + seen.h) - area.y
  mapScale = Math.min(map.width / area.w, map.height / area.h)
  mapFrom = { x: area.x - (map.width / mapScale - area.w) / 2, y: area.y - (map.height / mapScale - area.h) / 2 }
  const pen = map.getContext('2d'), css = getComputedStyle(map)
  const fill = (box, color) => { pen.fillStyle = color; pen.fillRect((box.x - mapFrom.x) * mapScale, (box.y - mapFrom.y) * mapScale, Math.max(2, box.w * mapScale), Math.max(2, box.h * mapScale)) }
  pen.clearRect(0, 0, map.width, map.height)
  for (const frame of app.board.frames) fill(frame, css.getPropertyValue('--map-section'))
  for (const card of app.board.cards) if (nodes.has(card.id)) fill(boxOf(card), css.getPropertyValue('--map-item'))
  pen.strokeStyle = css.getPropertyValue('--map-view')
  pen.lineWidth = 2
  pen.strokeRect((seen.x - mapFrom.x) * mapScale + 1, (seen.y - mapFrom.y) * mapScale + 1, seen.w * mapScale - 2, seen.h * mapScale - 2)
}
function goByMap(event) {
  const box = map.getBoundingClientRect(), ratio = map.width / box.width
  const x = (event.clientX - box.left) * ratio / mapScale + mapFrom.x, y = (event.clientY - box.top) * ratio / mapScale + mapFrom.y
  look({ x: stage.clientWidth / 2 - x * view.scale, y: stage.clientHeight / 2 - y * view.scale })
}
map.addEventListener('pointerdown', event => { map.setPointerCapture(event.pointerId); goByMap(event) })
map.addEventListener('pointermove', event => { if (map.hasPointerCapture(event.pointerId)) goByMap(event) })
new ResizeObserver(() => { showSelection(); showMap() }).observe(stage)
