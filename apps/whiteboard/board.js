// 思维白板 · 一块白板的数据：有哪些内容、怎么核对、怎么摆、怎么写成文字

const KINDS = {
  card: { name: '卡片', w: 264 }, note: { name: '便签', w: 240 }, text: { name: '标题', w: 440 }, flow: { name: '流程节点', w: 176 },
  table: { name: '表格', w: 520 }, todo: { name: '待办清单', w: 340 }, timeline: { name: '时间线', w: 640 }, gantt: { name: '甘特图', w: 700 },
  surface: { name: '交互卡片', w: 440 }, image: { name: '图片', w: 360 }, file: { name: '文件', w: 264 }
}
const STATUSES = [['idea', '想法'], ['open', '待确认'], ['discussing', '讨论中'], ['confirmed', '已确认']]
const STATUS_NAME = Object.fromEntries(STATUSES)
const COLORS = [['', '不着色'], ['green', '绿'], ['amber', '黄'], ['violet', '紫'], ['blue', '蓝'], ['red', '红'], ['teal', '青']]
const SHAPES = [['step', '步骤'], ['start', '起止'], ['decision', '判断'], ['exception', '异常']]
const TEXT_STYLES = [['heading', '大标题'], ['banner', '横幅'], ['callout', '提示']]
const SIZES = [['s', '小'], ['m', '中'], ['l', '大']]
const PROGRESS = [['todo', '未开始'], ['doing', '进行中'], ['done', '已完成'], ['risk', '有风险']]
const PROGRESS_NAME = Object.fromEntries(PROGRESS)
const PRIORITIES = [['', '不分'], ['P0', 'P0'], ['P1', 'P1'], ['P2', 'P2']]
const MAX_ITEMS = 2000, MIN_W = 120, MAX_W = 2400
// 一项内容画多少。数据从来不截，多出来的不画，画布才不会卡住。
const SHOWN = { text: 20000, rows: 500, cols: 40, todo: 500, timeline: 200, gantt: 200 }

const emptyBoard = () => ({ frames: [], cards: [], edges: [] })
const newId = prefix => `${prefix}-${Array.from(crypto.getRandomValues(new Uint8Array(6)), n => n.toString(16).padStart(2, '0')).join('')}`

// ---- 核对：磁盘上的、粘贴的、别处来的数据都先过这里 ----

// R-6。一段截短的名字也可能变成待办正文，不能在表情中间截断。
function asText(value, limit = Infinity) {
  if (typeof value !== 'string') return typeof value === 'number' ? String(value) : ''
  return value.length <= limit ? value : [...value.slice(0, limit * 2)].slice(0, limit).join('')
}
const asLine = (value, limit = Infinity) => asText(value, limit).replace(/\s+/g, ' ').trim()
const asNumber = (value, min, max, otherwise) => Number.isFinite(value) ? Math.round(Math.max(min, Math.min(max, value))) : otherwise
const oneOf = (value, options, otherwise) => options.some(([key]) => key === value) ? value : otherwise
const asList = value => Array.isArray(value) ? value : []
// 行可能有几万，不能展开成参数。
const widest = rows => rows.reduce((most, row) => Math.max(most, row.length), 0)
const asDay = value => isDay(asText(value)) ? value : ''

// 旧数据里写的是色值，按色相归到六种颜色里最近的一种。
function asColor(value) {
  if (oneOf(value, COLORS, null) !== null) return value
  const found = /^#?([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(asText(value))
  if (!found) return ''
  const [r, g, b] = found.slice(1).map(part => parseInt(part, 16) / 255)
  const max = Math.max(r, g, b), span = max - Math.min(r, g, b)
  if (span < 0.2) return ''
  const hue = ((max === r ? (g - b) / span : max === g ? (b - r) / span + 2 : (r - g) / span + 4) * 60 + 360) % 360
  return hue < 18 || hue >= 325 ? 'red' : hue < 65 ? 'amber' : hue < 165 ? 'green' : hue < 205 ? 'teal' : hue < 245 ? 'blue' : 'violet'
}

const itemsOf = {
  todo: raw => asList(raw.items || raw.todoItems).map(one => ({ id: newId('t'), text: asText(one?.text), done: !!one?.done, priority: oneOf(one?.priority, PRIORITIES, ''),
    owner: asLine(one?.owner), due: asDay(one?.due), note: asText(one?.note), from: asText(one?.from || one?.sourceCardId) })),
  timeline: raw => asList(raw.items || raw.tlItems).map(one => ({ id: newId('t'), date: asLine(one?.date), title: asLine(one?.title), note: asText(one?.note ?? one?.desc),
    owner: asLine(one?.owner), status: oneOf(one?.status, PROGRESS, 'todo') })),
  gantt: raw => asList(raw.items || raw.tasks).map(one => {
    const start = asDay(one?.start) || today(), end = asDay(one?.end)
    return { id: newId('t'), title: asLine(one?.title ?? one?.name), owner: asLine(one?.owner), start, end: end && end >= start ? end : start,
      percent: asNumber(one?.percent ?? one?.pct, 0, 100, 0), status: oneOf(one?.status, PROGRESS, 'todo') }
  })
}

function cleanCard(raw) {
  const kind = Object.hasOwn(KINDS, raw.kind) ? raw.kind : raw.kind === undefined ? 'card' : null
  if (!kind || !Number.isFinite(raw.x) || !Number.isFinite(raw.y)) return null
  const card = { id: '', kind, x: asNumber(raw.x, -1e6, 1e6), y: asNumber(raw.y, -1e6, 1e6), w: asNumber(raw.w, MIN_W, MAX_W, KINDS[kind].w), h: asNumber(raw.h, 0, 1e5, 0), color: asColor(raw.color) }
  if (raw.locked) card.locked = true
  if (kind !== 'note') card.title = asText(raw.title)
  if (!['todo', 'timeline', 'gantt', 'surface'].includes(kind)) card.body = asText(raw.body)
  if (kind === 'surface') {
    // R-14. A description is opaque board data until the worker approves its exact bytes.
    // Keep invalid records intact for recovery, even when they cannot be displayed here.
    card.ui = raw.ui
    if (typeof raw.receipt === 'string' && /^[a-f0-9]{64}$/.test(raw.receipt)) card.receipt = raw.receipt
    card.w = Math.max(280, card.w)
    card.h = Math.max(140, card.h || 360)
  } else if (kind === 'card') {
    card.status = oneOf(raw.status, STATUSES, '')
    card.owner = asLine(raw.owner)
    card.parentId = asText(raw.parentId)
    if (raw.collapsed) card.collapsed = true
    const told = asText(raw.decision?.text ?? raw.confirmedText).trim()
    if (told) card.decision = { text: told, by: asLine(raw.decision?.by ?? raw.confirmedBy), at: asDay(raw.decision?.at) || '', ...raw.decision?.reopened && { reopened: true } }
  } else if (kind === 'text') {
    card.style = oneOf(raw.style ?? raw.textStyle, TEXT_STYLES, 'heading')
    card.size = oneOf({ sm: 's', md: 'm', lg: 'l', xl: 'l' }[raw.fontSize] ?? raw.size, SIZES, 'm')
  } else if (kind === 'flow') {
    card.shape = oneOf(raw.shape ?? raw.flowShape, SHAPES, 'step')
    card.owner = asLine(raw.owner)
  } else if (kind === 'table') {
    const rows = asList(raw.rows).filter(Array.isArray), cols = asList(raw.cols)
    // 有的行比表头长，按最长的那一行补齐表头，不丢格子。
    card.cols = Array.from({ length: Math.max(widest(rows), cols.length) || 2 }, (_, n) => asText(cols[n]))
    card.rows = rows.map(row => card.cols.map((_, n) => asText(row[n])))
  } else if (itemsOf[kind]) {
    card.items = itemsOf[kind](raw)
    if (kind === 'timeline' && (raw.vertical || raw.tlLayout === 'vertical')) card.vertical = true
    if (kind === 'todo' && (raw.open || raw.todoFilter === 'pending')) card.open = true
  } else if (kind === 'image' || kind === 'file') {
    card.asset = /^[0-9a-f]{64}\.[a-z0-9]{1,8}$/.test(raw.asset) ? raw.asset : ''
    card.name = asLine(raw.name ?? raw.fileName, 255)
    card.bytes = asNumber(raw.bytes ?? raw.fileSize, 0, 1e9, 0)
    if (kind === 'image') card.ratio = Number.isFinite(raw.ratio) && raw.ratio > 0.02 && raw.ratio < 50 ? raw.ratio : 0
  }
  return card
}

// 返回 { board, dropped }：认不出的去掉并数一数。keepIds 为假时全部另编号，用来粘贴。
function cleanBoard(raw, { keepIds = true } = {}) {
  const board = emptyBoard(), ids = new Map(), used = new Set()
  let dropped = 0
  // 别处的编号有写成数字的，也有空着的。空的不算编号，不然没写上级的都会接到它下面。
  const name = (old, prefix) => {
    old = asText(old)
    const id = keepIds && /^[A-Za-z0-9_-]{1,64}$/.test(old) && !used.has(old) ? old : newId(prefix)
    used.add(id)
    if (old && !ids.has(old)) ids.set(old, id)
    return id
  }
  const room = () => board.frames.length + board.cards.length + board.edges.length < MAX_ITEMS
  for (const one of asList(raw?.frames)) {
    if (!one || ![one.x, one.y, one.w, one.h].every(Number.isFinite) || !room()) { dropped++; continue }
    const frame = { id: name(one.id, 'f'), x: asNumber(one.x, -1e6, 1e6), y: asNumber(one.y, -1e6, 1e6), w: asNumber(one.w, 120, 2e4), h: asNumber(one.h, 80, 2e4),
      title: asLine(one.title), note: asText(one.note ?? one.sub), color: asColor(one.color) }
    if (one.locked) frame.locked = true
    board.frames.push(frame)
  }
  const cards = []
  for (const one of asList(raw?.cards)) {
    const card = one && typeof one === 'object' && room() ? cleanCard(one) : null
    if (!card) { dropped++; continue }
    card.id = name(one.id, 'c')
    if (card.id !== one.id) delete card.receipt
    cards.push(card)
    board.cards.push(card)
  }
  const byId = new Map(cards.map(card => [card.id, card]))
  for (const card of cards) {
    if (card.kind === 'todo') for (const item of card.items) item.from = byId.has(ids.get(item.from)) ? ids.get(item.from) : ''
    if (card.kind !== 'card') continue
    const parent = byId.get(ids.get(card.parentId))
    card.parentId = parent?.kind === 'card' && parent !== card ? parent.id : ''
  }
  // 上级绕成一圈的，从绕回来的那一处断开。
  for (const card of cards) for (let up = card, seen = new Set(); up?.parentId; up = byId.get(up.parentId)) {
    if (seen.has(up.id)) { up.parentId = ''; break }
    seen.add(up.id)
  }
  for (const one of asList(raw?.edges)) {
    const from = ids.get(asText(one?.from)), to = ids.get(asText(one?.to))
    if (!byId.has(from) || !byId.has(to) || from === to || !room()) { dropped++; continue }
    const edge = { id: name(one.id, 'e'), from, to, label: asLine(one.label), color: asColor(one.color) }
    if (one.dashed || one.style === 'dashed') edge.dashed = true
    board.edges.push(edge)
  }
  return { board, dropped }
}

// ---- 摆放 ----

// 卡片有多高看写了多少字，量出来的高度由画布记在这里。
const heights = new Map()
const boxOf = item => ({ x: item.x, y: item.y, w: item.w, h: item.kind ? heights.get(item.id) || item.h || 90 : item.h })
const boxAround = items => items.map(boxOf).reduce((all, box) => !all ? { ...box } : {
  x: Math.min(all.x, box.x), y: Math.min(all.y, box.y),
  w: Math.max(all.x + all.w, box.x + box.w) - Math.min(all.x, box.x), h: Math.max(all.y + all.h, box.y + box.h) - Math.min(all.y, box.y)
}, null)
const overlaps = (a, b, gap = 0) => a.x < b.x + b.w + gap && b.x < a.x + a.w + gap && a.y < b.y + b.h + gap && b.y < a.y + a.h + gap
const centerOf = item => { const box = boxOf(item); return { x: box.x + box.w / 2, y: box.y + box.h / 2 } }
const inside = (box, x, y) => x >= box.x && x <= box.x + box.w && y >= box.y && y <= box.y + box.h

// 中心落在哪个分区就算哪个，叠着时取最小的。
function frameOf(board, item) {
  const box = boxOf(item)
  return board.frames.filter(frame => frame !== item && inside(frame, box.x + box.w / 2, box.y + box.h / 2) && (item.kind || frame.w * frame.h > item.w * item.h))
    .sort((a, b) => a.w * a.h - b.w * b.h)[0] || null
}

function inReadingOrder(items) {
  const rest = items.map(item => [boxOf(item), item]).sort(([a], [b]) => a.y - b.y || a.x - b.x), order = []
  while (rest.length) {
    const edge = rest[0][0].y + rest[0][0].h / 2 + 1
    let n = 1
    while (n < rest.length && rest[n][0].y < edge) n++
    order.push(...rest.splice(0, n).sort(([a], [b]) => a.x - b.x).map(([, item]) => item))
  }
  return order
}

const childrenOf = (board, id) => board.cards.filter(card => card.parentId === id).sort((a, b) => a.y - b.y)
function below(board, id) {
  const all = [], open = [id], byParent = Map.groupBy ? Map.groupBy(board.cards, card => card.parentId) : board.cards.reduce((map, card) => map.set(card.parentId, [...map.get(card.parentId) || [], card]), new Map())
  while (open.length) for (const child of byParent.get(open.pop()) || []) { all.push(child); open.push(child.id) }
  return all
}
const rootOf = (board, card) => { for (let up; (up = board.cards.find(one => one.id === card.parentId));) card = up; return card }

function hiddenIds(board) {
  const hidden = new Set()
  for (const card of board.cards) if (card.collapsed && !hidden.has(card.id)) for (const child of below(board, card.id)) hidden.add(child.id)
  return hidden
}

// 从一张卡片往右排开它的导图：下级竖着排，上级对着它们的中间。
function layoutTree(board, root) {
  const gapX = 64, gapY = 16, hidden = hiddenIds(board)
  const tall = card => {
    const children = childrenOf(board, card.id).filter(child => !hidden.has(child.id))
    const sum = children.reduce((all, child) => all + tall(child), 0) + gapY * Math.max(0, children.length - 1)
    return Math.max(boxOf(card).h, sum)
  }
  const place = (card, x, top) => {
    const all = tall(card), children = childrenOf(board, card.id).filter(child => !hidden.has(child.id))
    const sum = children.reduce((total, child) => total + tall(child), 0) + gapY * Math.max(0, children.length - 1)
    if (card !== root && !card.locked) Object.assign(card, { x: Math.round(x), y: Math.round(top + (all - boxOf(card).h) / 2) })
    let at = top + (all - sum) / 2
    for (const child of children) { place(child, x + card.w + gapX, at); at += tall(child) + gapY }
  }
  place(root, root.x, root.y + boxOf(root).h / 2 - tall(root) / 2)
}

// 新内容放在想放的地方，被占住就往下让。
function freeSpot(board, box, ignore = new Set()) {
  const others = board.cards.filter(card => !ignore.has(card.id)).map(boxOf)
  for (let tries = 0; tries < 200; tries++) {
    const hit = others.find(other => overlaps(box, other, 8))
    if (!hit) break
    box = { ...box, y: Math.round(hit.y + hit.h + 16) }
  }
  return box
}

// 没压着别的就留在原处，压着了就挪到最近的一块空地。往上挪不划算：新内容写长了会往下长。
function nearSpot(box, others) {
  const clear = at => !others.some(other => overlaps(at, other, 8))
  if (clear(box)) return box
  const far = other => Math.abs(other.x + other.w / 2 - box.x - box.w / 2) + Math.abs(other.y + other.h / 2 - box.y - box.h / 2)
  const near = [...others].sort((a, b) => far(a) - far(b)).slice(0, 40)
  const xs = [box.x, ...near.flatMap(other => [other.x + other.w + 16, other.x - box.w - 16])], ys = [box.y, ...near.flatMap(other => [other.y + other.h + 16, other.y - box.h - 16])]
  const cost = at => Math.abs(at.x - box.x) + Math.max(2 * (at.y - box.y), 5 * (box.y - at.y))
  return xs.flatMap(x => ys.map(y => ({ ...box, x, y }))).sort((a, b) => cost(a) - cost(b)).find(clear)
    || { ...box, y: Math.max(...others.map(other => other.y + other.h)) + 16 }
}

function alignItems(items, how) {
  const all = boxAround(items)
  const across = [...items].sort((a, b) => a.x - b.x), down = [...items].sort((a, b) => a.y - b.y)
  const spread = (list, axis, size) => {
    const boxes = list.map(boxOf), free = all[size] - boxes.reduce((sum, box) => sum + box[size], 0), gap = Math.max(16, free / (list.length - 1))
    let at = all[axis]
    list.forEach((item, n) => { item[axis] = Math.round(at); at += boxes[n][size] + gap })
  }
  if (how === 'spreadX') return spread(across, 'x', 'w')
  if (how === 'spreadY') return spread(down, 'y', 'h')
  if (how === 'grid') {
    const order = inReadingOrder(items), columns = Math.ceil(Math.sqrt(items.length)), boxes = order.map(boxOf)
    let y = all.y
    for (let row = 0; row < order.length; row += columns) {
      let x = all.x
      for (let n = row; n < Math.min(row + columns, order.length); n++) { Object.assign(order[n], { x: Math.round(x), y: Math.round(y) }); x += Math.max(...boxes.map(box => box.w)) + 24 }
      y += Math.max(...boxes.slice(row, row + columns).map(box => box.h)) + 24
    }
    return
  }
  for (const item of items) {
    const box = boxOf(item)
    if (how === 'left') item.x = all.x
    if (how === 'center') item.x = Math.round(all.x + (all.w - box.w) / 2)
    if (how === 'right') item.x = Math.round(all.x + all.w - box.w)
    if (how === 'top') item.y = all.y
    if (how === 'middle') item.y = Math.round(all.y + (all.h - box.h) / 2)
    if (how === 'bottom') item.y = Math.round(all.y + all.h - box.h)
  }
}

// ---- 文字 ----

const plainLine = text => (text || '').split('\n').map(line => line.replace(/^\s*(#{1,6}|[-*+>]|\d+[.)])\s+(\[[ xX]\]\s+)?/, '').replace(/[*_~`=]{2,}|`/g, '').trim()).find(Boolean) || ''
function nameOf(item) {
  const name = asLine(item.title, 400) || plainLine(item.body) || item.name || (item.kind ? '' : '没有题目的分区')
  const short = asText(name, 60)
  return !name ? `没有题目的${KINDS[item.kind].name}` : short === name ? name : `${short}…`
}

function textOf(card) {
  const cell = text => asText(text).replace(/\|/g, '\\|').replace(/\s*\n\s*/g, '<br>')
  const aside = (...parts) => (parts = parts.filter(Boolean)).length ? `（${parts.join('，')}）` : ''
  const lines = {
    table: () => [card.cols, card.cols.map(() => '---'), ...card.rows].map(row => `| ${row.map(cell).join(' | ')} |`),
    todo: () => card.items.map(one => `- [${one.done ? 'x' : ' '}] ${one.text}${aside(one.priority, one.owner && `负责人 ${one.owner}`, one.due && `截止 ${one.due}`)}${one.note ? `，${asLine(one.note)}` : ''}`),
    timeline: () => card.items.map(one => `- ${one.date ? `${one.date}：` : ''}${one.title}${aside(PROGRESS_NAME[one.status], one.owner && `负责人 ${one.owner}`)}${one.note ? `，${asLine(one.note)}` : ''}`),
    gantt: () => card.items.map(one => `- ${one.title}：${one.start} 至 ${one.end}${aside(PROGRESS_NAME[one.status], one.percent && `完成 ${one.percent}%`, one.owner && `负责人 ${one.owner}`)}`)
  }[card.kind]?.() || []
  const facts = [card.status && `状态：${STATUS_NAME[card.status]}`, card.owner && `负责人：${card.owner}`,
    card.decision && `${card.decision.reopened ? '原来的结论' : '结论'}：${asLine(card.decision.text)}${aside(card.decision.by, card.decision.at)}`, card.name && card.name !== card.title && `文件名：${card.name}`].filter(Boolean)
  return [facts.join('；'), card.body?.trim(), lines.join('\n')].filter(Boolean).join('\n\n')
}

// 选中的内容写成 Markdown。导图写成一层层的列表，分区写成标题。
function markdownOf(board, ids, title = '') {
  const cards = board.cards.filter(card => ids.has(card.id)), picked = new Set(cards.map(card => card.id)), out = title ? [`# ${title}`] : []
  const tree = (card, depth) => {
    const pad = '  '.repeat(depth), text = textOf(card)
    return [`${pad}- ${asLine(card.title) || plainLine(card.body) || '没有题目'}`, ...text ? text.split('\n').map(line => line ? `${pad}  ${line}` : '') : [],
      ...childrenOf(board, card.id).filter(child => picked.has(child.id)).flatMap(child => tree(child, depth + 1))]
  }
  const write = (list, level) => {
    for (const card of inReadingOrder(list.filter(card => !card.parentId || !picked.has(card.parentId)))) {
      if (childrenOf(board, card.id).some(child => picked.has(child.id))) out.push(tree(card, 0).join('\n'))
      else {
        const name = asLine(card.title)
        out.push([name && `${'#'.repeat(level)} ${name}`, textOf(card)].filter(Boolean).join('\n\n'))
      }
    }
  }
  const home = new Map(cards.map(card => [card.id, frameOf(board, rootOf(board, card))]))
  for (const frame of inReadingOrder(board.frames)) {
    const here = cards.filter(card => home.get(card.id) === frame)
    if (!here.length && !ids.has(frame.id)) continue
    out.push([`## ${frame.title || '没有题目的分区'}`, frame.note.trim()].filter(Boolean).join('\n\n'))
    write(here, 3)
  }
  const loose = cards.filter(card => !home.get(card.id)), sections = out.length > (title ? 1 : 0)
  if (sections && loose.length) out.push('## 不在分区里的')
  write(loose, title && !sections ? 2 : 3)
  return out.filter(Boolean).join('\n\n') + '\n'
}

// 正文里的问句：提醒看一眼有没有答案，不改内容。
function questionsIn(text) {
  return (text || '').replace(/```[\s\S]*?```|`[^`]*`|https?:\/\/\S+/g, ' ').replace(/[。！？!?；;]/g, '$&\n').split('\n').map(plainLine)
    .filter(line => /[?？]$/.test(line) && line.length > 2).slice(0, 20)
}
