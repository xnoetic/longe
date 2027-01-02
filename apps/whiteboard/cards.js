// 思维白板 · 把一项内容画出来，以及在原处改它

// 正在原处改的那一项：{ id, node, finish }。
let editing = null
// 刚建、还没写字的。没写就离开，当作没建过。
const fresh = new Set()

function edit(item, run, merge = null) { change(() => run(item), { merge }) }

function renderCard(card) {
  const body = { surface: surfaceBody, card: cardBody, note: noteBody, text: titleBody, flow: flowBody, table: tableBody, todo: todoBody, timeline: timelineBody, gantt: ganttBody, image: imageBody, file: fileBody }[card.kind](card)
  return h('article', { class: `item ${card.kind}${card.style ? ` ${card.style} size-${card.size}` : ''}${card.shape ? ` ${card.shape}` : ''}`, 'data-id': card.id, 'data-color': card.color || null,
    'data-status': card.status || null, 'aria-label': `${KINDS[card.kind].name}：${nameOf(card)}`, tabindex: '-1' }, body,
  card.locked && h('span', { class: 'locked', title: '已锁定' }, icon('lock')))
}

const partly = (shown, all, unit) => all > shown && h('p', { class: 'hint small' }, `只画了前 ${shown} ${unit}，一共 ${all} ${unit}。`)
function written(card) {
  if (!card.body?.trim()) return null
  const onTask = card.locked || app.closed ? undefined : (row, on) => edit(card, () => { card.body = setTask(card.body, row, on) })
  return [markdownView(card.body.slice(0, SHOWN.text).replace(/[\ud800-\udbff]$/, ''), { onTask }), partly(SHOWN.text, card.body.length, '字')]
}

function heading(card) {
  return card.title?.trim() ? h('h3', { class: 'title' }, inlineNodes(card.title)) : null
}

function statusButton(card) {
  return card.status && h('button', { type: 'button', class: 'status', disabled: card.locked, 'data-key': 'status', 'data-status': card.status, 'aria-haspopup': 'menu', 'aria-label': `状态：${STATUS_NAME[card.status]}`,
    on: { click: event => { event.stopPropagation(); pick([card.id]); openStatusMenu(event.currentTarget, [card]) } } }, STATUS_NAME[card.status])
}

function cardBody(card) {
  const kids = childrenOf(app.board, card.id), told = card.decision
  return [
    heading(card), written(card),
    !card.title?.trim() && !card.body?.trim() && h('p', { class: 'hint' }, '双击写点什么'),
    told && h('p', { class: `told${told.reopened ? ' reopened' : ''}` }, h('b', null, told.reopened ? '原来的结论' : '结论'), told.text, (told.by || told.at) && h('small', null, [told.by, told.at && shortDay(told.at)].filter(Boolean).join(' · '))),
    (card.status || card.owner) && h('footer', null, statusButton(card), card.owner && h('span', { class: 'owner' }, card.owner)),
    kids.length > 0 && h('button', { type: 'button', class: 'fold', disabled: card.locked, 'data-key': 'fold', 'aria-expanded': String(!card.collapsed), 'aria-label': card.collapsed ? `展开 ${below(app.board, card.id).length} 张下级` : '收起下级',
      on: { click: event => { event.stopPropagation(); change(() => { card.collapsed ? delete card.collapsed : card.collapsed = true }) } } }, card.collapsed ? below(app.board, card.id).length : icon('minus'))
  ]
}

const noteBody = card => written(card) || h('p', { class: 'hint' }, '双击写点什么')
const titleBody = card => [h('h2', { class: 'title' }, card.title?.trim() ? inlineNodes(card.title) : h('span', { class: 'hint' }, '双击写题目')), written(card)]
const flowBody = card => h('div', { class: 'shape' }, h('div', { class: 'shapeText' }, h('h3', { class: 'title' }, card.title?.trim() ? inlineNodes(card.title) : h('span', { class: 'hint' }, SHAPES.find(([key]) => key === card.shape)[1])),
  written(card), card.owner && h('p', { class: 'owner' }, card.owner)))

// ---- 表格 ----

const STATE_WORDS = [[/风险|逾期|阻塞|失败|否$|异常|[未不]通过|不正常/, 'bad'], [/未|待|暂停/, 'wait'], [/进行|推进|处理|评审|讨论/, 'busy'], [/完成|正常|通过|已确认|上线|是$/, 'ok']]
const stateOf = text => STATE_WORDS.find(([words]) => words.test(text.trim()))?.[1] || 'plain'

function tableBody(card) {
  const states = new Set(card.cols.map((col, n) => /状态$/.test(col.trim()) ? n : -1))
  const cell = (tag, text, row, col) => h(tag, { 'data-cell': `${row}:${col}`, scope: tag === 'th' ? 'col' : null }, row >= 0 && states.has(col) && text.trim() ? h('span', { class: 'state', 'data-state': stateOf(text) }, text) : text.includes('\n') ? text.split('\n').flatMap((line, n) => n ? [h('br'), ...inlineNodes(line)] : inlineNodes(line)) : inlineNodes(text))
  return [heading(card), written(card), h('div', { class: 'grid' }, h('table', null, h('thead', null, h('tr', null, card.cols.slice(0, SHOWN.cols).map((text, col) => cell('th', text, -1, col)))),
    h('tbody', null, card.rows.slice(0, SHOWN.rows).map((row, at) => h('tr', null, row.slice(0, SHOWN.cols).map((text, col) => cell('td', text, at, col))))))),
  partly(SHOWN.rows, card.rows.length, '行'), partly(SHOWN.cols, card.cols.length, '列'),
  !card.locked && h('div', { class: 'addRow' }, h('button', { type: 'button', class: 'quiet', 'data-key': 'addRow', on: { click: () => { if (addRow(card)) editCell(card, card.rows.length - 1, 0) } } }, icon('plus'), '加一行'),
    h('button', { type: 'button', class: 'quiet', 'data-key': 'addCol', on: { click: () => appendColumn(card) } }, icon('plus'), '加一列'))]
}

function tooMany(now, most, what, unit) {
  if (now >= most) say(`${what}最多 ${most} ${unit}。`)
  return now >= most
}
function addRow(card) {
  if (tooMany(card.rows.length, SHOWN.rows, '一张表格', '行')) return false
  change(() => card.rows.push(card.cols.map(() => '')))
  return true
}

function appendColumn(card) {
  if (tooMany(card.cols.length, SHOWN.cols, '一张表格', '列')) return
  change(() => {
    card.cols.push('')
    card.rows.forEach(row => row.push(''))
    // R-13、A-14。只用表格右边的空地，挨着别的卡片时在原宽度里分列。
    const extra = { x: card.x + card.w, y: card.y, w: Math.min(120, MAX_W - card.w), h: boxOf(card).h }
    for (const other of app.board.cards) {
      if (other !== card && overlaps(extra, boxOf(other), 8)) extra.w = Math.max(0, other.x - extra.x - 8)
    }
    card.w += extra.w
  })
  editCell(card, -1, card.cols.length - 1)
}

const readCell = (card, row, col) => row < 0 ? card.cols[col] : card.rows[row][col]
function writeCell(card, row, col, text) { row < 0 ? card.cols[col] = text : card.rows[row][col] = text }

function editCell(card, row, col) {
  finishEditing()
  if (card.locked || app.closed || col >= card.cols.length || row >= card.rows.length) return
  drawNow()
  const spot = nodeOf(card.id)?.querySelector(`[data-cell="${row}:${col}"]`)
  if (!spot) return
  const box = h('textarea', { class: 'cellEdit', rows: '1', 'aria-label': row < 0 ? `第 ${col + 1} 列的名字` : `第 ${row + 1} 行，${card.cols[col] || `第 ${col + 1} 列`}`, value: readCell(card, row, col) })
  fillWith(spot, box)
  spot.classList.add('writing')
  const go = (nextRow, nextCol) => {
    if (nextCol >= card.cols.length) { nextCol = 0; nextRow++ }
    if (nextCol < 0) { nextCol = card.cols.length - 1; nextRow-- }
    if (nextRow < -1) return finishEditing()
    if (nextRow >= card.rows.length && !addRow(card)) return
    editCell(card, nextRow, nextCol)
  }
  box.addEventListener('input', () => { grow(box); edit(card, () => writeCell(card, row, col, box.value), `${card.id}:${row}:${col}`) })
  box.addEventListener('keydown', event => {
    event.stopPropagation()
    if (composing(event)) return
    if (event.key === 'Tab') { event.preventDefault(); go(row, col + (event.shiftKey ? -1 : 1)) }
    else if (event.key === 'Enter' && !event.shiftKey) { event.preventDefault(); go(row + 1, col) }
    else if (event.key === 'Escape') { event.preventDefault(); finishEditing(); stage.focus() }
  })
  box.addEventListener('paste', event => {
    const cells = tableFrom(event.clipboardData?.getData('text/plain'))
    if (!cells) return
    event.preventDefault()
    finishEditing()
    change(() => pasteCells(card, row, col, cells))
  })
  begin(card, box, { cell: [row, col] })
}

// 从 Excel 或网页复制来的一块格子：用制表符分开。
function tableFrom(text) {
  if (!text?.includes('\t')) return null
  const rows = officeParseDelimited(text.replace(/\r?\n$/, ''), '\t')
  return rows.length && rows.some(row => row.length > 1) ? rows : null
}

// 放得下的部分。放不下时说清楚，不悄悄丢掉。
function cellsThatFit(cells, rows, cols) {
  if (cells.length > rows || widest(cells) > cols) say(`一张表格最多 ${SHOWN.rows} 行、${SHOWN.cols} 列，多出来的没有放进来。`)
  return cells.slice(0, rows).map(row => row.slice(0, cols))
}

function pasteCells(card, row, col, cells) {
  cells = cellsThatFit(cells, SHOWN.rows - row, SHOWN.cols - col)
  while (card.cols.length < col + widest(cells)) { card.cols.push(''); card.rows.forEach(one => one.push('')) }
  cells.forEach((one, down) => {
    if (row + down >= card.rows.length) card.rows.push(card.cols.map(() => ''))
    one.forEach((text, across) => writeCell(card, row + down, col + across, text))
  })
}

// ---- 待办清单 ----

const overdue = item => item.due && !item.done && item.due < today()

function todoBody(card) {
  const done = card.items.filter(item => item.done).length, shown = card.items.filter(item => !card.open || !item.done)
  // R-1、S-3。正在编辑待办条目时勾选或筛选，焦点仍在这张卡片里，须先结束编辑并立即重画。
  return [h('header', null, heading(card) || h('h3', { class: 'title hint' }, '待办清单'), h('span', { class: 'count' }, `${done} / ${card.items.length}`),
    done > 0 && h('button', { type: 'button', class: 'quiet small', disabled: card.locked, 'data-key': 'filter', on: { click: () => { finishEditing(); change(() => { card.open ? delete card.open : card.open = true }); drawNow() } } }, card.open ? '全部' : '只看没做的')),
  h('ul', { class: 'rows' }, shown.slice(0, SHOWN.todo).map(item => h('li', { class: item.done ? 'done' : null, 'data-item': item.id },
    tick(item.done, item.text || '没写内容的待办', !card.locked && (on => { finishEditing(); if (card.items.includes(item)) edit(card, () => { item.done = on }); drawNow() })),
    h('div', { class: 'rowMain' }, h('div', { class: 'rowText' }, inlineNodes(item.text || ''), !item.text && h('span', { class: 'hint' }, '写一件要做的事')), item.note && h('p', { class: 'small' }, item.note),
      (item.priority || item.owner || item.due) && h('p', { class: 'meta' }, item.priority && h('span', { class: 'priority', 'data-priority': item.priority }, item.priority), item.owner && h('span', { class: 'owner' }, item.owner),
        item.due && h('span', { class: `due${overdue(item) ? ' late' : ''}` }, overdue(item) ? `${shortDay(item.due)} 已过期` : shortDay(item.due)))),
    item.from && app.board.cards.some(one => one.id === item.from) && iconButton('jump', '看原来的卡片', event => { event.stopPropagation(); reveal(item.from) }, { class: 'iconOnly quiet tiny' })))),
  !shown.length && card.items.length > 0 && h('p', { class: 'hint' }, '都做完了。'), partly(SHOWN.todo, shown.length, '条'),
  !card.locked && h('div', { class: 'addRow' }, h('button', { type: 'button', class: 'quiet', 'data-key': 'add', on: { click: () => addTodo(card) } }, icon('plus'), '加一条'))]
}

const blankTodo = () => ({ id: newId('t'), text: '', done: false, priority: '', owner: '', due: '', note: '', from: '' })

function addTodo(card, after = card.items.length - 1) {
  finishEditing()
  if (tooMany(card.items.length, SHOWN.todo, '一份清单', '条')) return
  const item = blankTodo()
  change(() => card.items.splice(after + 1, 0, item))
  editTodo(card, item)
}

function editTodo(card, item) {
  finishEditing()
  if (card.locked || app.closed) return
  drawNow()
  const spot = nodeOf(card.id)?.querySelector(`[data-item="${item.id}"] .rowText`)
  if (!spot) return
  const box = h('textarea', { class: 'rowEdit', rows: '1', 'aria-label': '待办内容', placeholder: '写一件要做的事', value: item.text })
  fillWith(spot, box)
  const at = () => card.items.indexOf(item)
  // 空着的一条在收尾时就去掉了，这里只管回到上一条。
  const drop = () => { const near = card.items[at() - 1]; finishEditing(); if (near) editTodo(card, near) }
  box.addEventListener('input', () => { grow(box); edit(card, () => { item.text = box.value }, `${item.id}`) })
  box.addEventListener('keydown', event => {
    event.stopPropagation()
    if (composing(event)) return
    if (event.key === 'Enter' && !event.shiftKey) { event.preventDefault(); item.text.trim() ? addTodo(card, at()) : drop() }
    else if (event.key === 'Backspace' && !box.value) { event.preventDefault(); drop() }
    else if (event.key === 'Escape') { event.preventDefault(); finishEditing(); stage.focus() }
    else if (event.altKey && (event.key === 'ArrowUp' || event.key === 'ArrowDown')) {
      event.preventDefault()
      const from = at(), to = from + (event.key === 'ArrowUp' ? -1 : 1)
      // 空着的一条一离开就去掉了，没有可移的。
      if (!item.text.trim() || to < 0 || to >= card.items.length) return
      finishEditing()
      change(() => { card.items.splice(to, 0, ...card.items.splice(from, 1)) })
      editTodo(card, item)
    }
  })
  begin(card, box, { onFinish: () => { if (!item.text.trim() && at() >= 0) change(() => card.items.splice(at(), 1), { merge: 'last' }) } })
}

// ---- 时间线 ----

function timelineBody(card) {
  return [heading(card), h('ol', { class: `line${card.vertical ? ' vertical' : ''}` }, card.items.slice(0, SHOWN.timeline).map(item => h('li', { 'data-progress': item.status, 'data-item': item.id },
    h('span', { class: 'when' }, item.date || '没写时间'),
    h('button', { type: 'button', class: 'stop', 'data-key': 'stop', 'aria-haspopup': 'menu', 'aria-label': `${item.title || '没写题目'}：${PROGRESS_NAME[item.status]}`, disabled: card.locked, on: { click: event => { event.stopPropagation(); openProgressMenu(event.currentTarget, card, item) } } }),
    h('b', null, item.title || h('span', { class: 'hint' }, '没写题目')), h('small', { class: 'progress' }, PROGRESS_NAME[item.status], item.owner && ` · ${item.owner}`), item.note && h('p', null, inlineNodes(item.note))))),
  partly(SHOWN.timeline, card.items.length, '条'), !card.items.length && h('p', { class: 'hint' }, '还是空的，在「详情」里加。')]
}

function openProgressMenu(at, card, item) {
  openMenu(at, PROGRESS.map(([key, name]) => ({ label: name, checked: item.status === key, run: () => edit(card, () => { item.status = key }) })), { label: '进度' })
}

// ---- 甘特图 ----

function ganttSpan(card) {
  const starts = card.items.map(item => item.start).sort(), ends = card.items.map(item => item.end).sort()
  const from = addDays(starts[0] || today(), -2)
  return { from, days: Math.max(14, daysBetween(from, ends.at(-1) || today()) + 4) }
}

function ganttBody(card) {
  const { from, days } = ganttSpan(card), at = day => `${daysBetween(from, day) / days * 100}%`, now = daysBetween(from, today())
  const step = [1, 2, 7, 14, 30, 61, 91, 183, 365].find(size => days / size <= Math.max(4, (card.w - 200) / 64)) || 730
  const marks = Array.from({ length: Math.ceil(days / step) }, (_, n) => addDays(from, n * step))
  return [heading(card), h('div', { class: 'gantt', style: { '--days': String(days) } },
    h('div', { class: 'ganttHead' }, h('span'), h('div', { class: 'scale' }, marks.map(day => h('span', { style: { left: at(day) } }, shortDay(day).replace(' 月 ', '/').replace(' 日', ''))))),
    card.items.slice(0, SHOWN.gantt).map(item => h('div', { class: 'ganttRow', 'data-item': item.id },
      h('span', { class: 'ganttName', title: item.title }, item.title || h('span', { class: 'hint' }, '没写内容'), item.owner && h('small', null, item.owner)),
      h('div', { class: 'track' }, h('div', { class: 'bar', role: 'img', 'data-progress': item.status, 'aria-label': `${item.title}：${shortDay(item.start)} 至 ${shortDay(item.end)}，${PROGRESS_NAME[item.status]}，完成 ${item.percent}%`,
        title: `${shortDay(item.start)} 至 ${shortDay(item.end)}，${daysBetween(item.start, item.end) + 1} 天`, style: { left: at(item.start), width: `${(daysBetween(item.start, item.end) + 1) / days * 100}%` } },
      h('i', { style: { width: `${item.percent}%` } }), item.percent > 0 && h('span', { class: daysBetween(from, item.end) / days > 0.9 ? 'before' : null }, `${item.percent}%`), !card.locked && [h('u', { 'data-end': 'start' }), h('u', { 'data-end': 'end' })])))),
    now >= 0 && now <= days && h('div', { class: 'nowLine', style: { '--now': String((now + 0.5) / days) }, title: '今天' })),
  partly(SHOWN.gantt, card.items.length, '条'), !card.items.length && h('p', { class: 'hint' }, '还是空的，在「详情」里加。')]
}

// ---- 图片和文件 ----

function imageBody(card) {
  const img = h('img', { alt: card.title || card.name || '图片', draggable: 'false' })
  const frame = h('div', { class: 'picture', style: { aspectRatio: String(card.ratio || 1.5) } }, img)
  if (!card.asset) fillWith(frame, h('p', { class: 'hint' }, `图片${card.name ? `「${card.name}」` : ''}不在这台电脑上。`))
  else assetUrl(card.asset).then(url => { img.src = url }, error => fillWith(frame, h('p', { class: 'hint' }, error.code === 'missing' ? '这张图片不在这台电脑上。' : '图片没读出来，重新打开白板再看。')))
  return [frame, (card.title?.trim() || card.body?.trim()) && h('div', { class: 'caption' }, heading(card), written(card))]
}

const sizeText = bytes => bytes < 1024 ? `${bytes} 字节` : bytes < 1048576 ? `${Math.round(bytes / 1024)} KB` : `${(bytes / 1048576).toFixed(1)} MB`

function fileBody(card) {
  return [h('div', { class: 'fileHead' }, icon('file'), h('div', null, h('h3', { class: 'title' }, card.title || card.name || '文件'),
    h('small', null, [card.title && card.name !== card.title && card.name, extensionOf(card.name).toUpperCase(), card.bytes && sizeText(card.bytes)].filter(Boolean).join(' · ')))),
  written(card), h('div', { class: 'addRow' }, h('button', { type: 'button', 'data-key': 'open', disabled: !card.asset, on: { click: () => openViewer(card) } }, card.asset ? '打开看看' : '文件不在这台电脑上'))]
}

// ---- 在原处改 ----

const grow = box => { box.style.height = '0'; box.style.height = `${box.scrollHeight}px` }

// R-1、A-14。焦点落到卡片壳（tabindex="-1"）或浮层关掉后已离开输入框，不能继续留着编辑态跳过重画。
const settleEditing = () => {
  if (!editing) return
  const active = document.activeElement
  if (editing.node.contains(active) && active.matches('textarea,input') || popped?.node.contains(active)) return
  // A-14。按下同一张卡片的按钮就会失焦。松手前换掉按钮，浏览器就不会派发 click。
  if (editing.node.querySelector('button:active')) return requestAnimationFrame(settleEditing)
  finishEditing()
}
onPopClose = returned => returned ? settleEditing() : setTimeout(settleEditing)

function begin(item, box, { onFinish, cell } = {}) {
  pick([item.id])
  const node = nodeOf(item.id)
  editing = { id: item.id, node, cell, finish: () => { editing = null; onFinish?.() } }
  // 切到别的窗口不算离开：那时焦点还记在这个框里。
  node.addEventListener('focusout', () => setTimeout(settleEditing))
  grow(box)
  box.focus({ preventScroll: true })
  box.setSelectionRange(box.value.length, box.value.length)
  showSelection()
  if (cell) { lastCell = { id: item.id, row: cell[0], col: cell[1] }; showDetails() }
}

function finishEditing() {
  if (!editing) return
  const { id, finish } = editing
  finish()
  forget(id)
  redraw()
}

function editItem(item) {
  if (!item || item.locked || app.closed || showing) return
  if (item.kind === 'table') return editCell(item, item.rows.length ? 0 : -1, 0)
  if (item.kind === 'todo') return item.items.length ? editTodo(item, item.items.at(-1)) : addTodo(item)
  if (['timeline', 'gantt', 'surface'].includes(item.kind)) return openDetails(true)
  if (item.kind === 'file' || item.kind === 'image') return item.asset ? openViewer(item) : null
  finishEditing()
  drawNow()
  const node = nodeOf(item.id)
  if (!node) return
  const isFrame = !item.kind, hasBody = !isFrame && item.kind !== 'flow', hasTitle = item.kind !== 'note'
  const title = hasTitle ? h('textarea', { class: 'titleEdit', rows: '1', 'aria-label': '题目', placeholder: isFrame ? '分区的题目' : '题目', value: item.title || '' }) : null
  const body = hasBody ? h('textarea', { class: 'bodyEdit', rows: '1', 'aria-label': '正文', placeholder: item.kind === 'note' ? '写点什么，支持 Markdown' : '正文，支持 Markdown', value: item.body || '' }) : null
  const spot = isFrame ? node.querySelector('.frameName') : item.kind === 'flow' ? node.querySelector('.shapeText') : node
  fillWith(spot, title, body)
  node.classList.add('writing')
  title?.addEventListener('input', () => { grow(title); edit(item, () => { item.title = title.value.replace(/\n/g, ' ') }, `${item.id}:title`) })
  body?.addEventListener('input', () => { grow(body); edit(item, () => { item.body = body.value }, `${item.id}:body`) })
  const done = event => { event.preventDefault(); finishEditing(); stage.focus({ preventScroll: true }) }
  title?.addEventListener('keydown', event => {
    event.stopPropagation()
    if (composing(event)) return
    if (event.key === 'Escape' || event.key === 'Enter' && (event.metaKey || event.ctrlKey || !body)) done(event)
    else if (event.key === 'Enter' || event.key === 'ArrowDown' && body && title.selectionEnd === title.value.length) { event.preventDefault(); body.focus(); body.setSelectionRange(0, 0) }
    // 导图里写完一张接着建下一张。
    else if (event.key === 'Tab' && item.kind === 'card' && !event.shiftKey) { done(event); addChild(item) }
  })
  body?.addEventListener('keydown', event => {
    event.stopPropagation()
    if (composing(event)) return
    if (event.key === 'Escape' || event.key === 'Enter' && (event.metaKey || event.ctrlKey)) done(event)
    else if (event.key === 'Backspace' && title && !body.value) { event.preventDefault(); title.focus() }
    else listKey(event)
  })
  if (body) grow(body)
  begin(item, title || body, { onFinish: () => {
    if (fresh.delete(item.id) && item.kind && !item.title?.trim() && !item.body?.trim()) change(() => removeItems([item.id]), { merge: 'last' })
  } })
}
