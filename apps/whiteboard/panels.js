// 思维白板 · 画布四周：顶栏、工具条、选中后的操作条、左右两栏、白板列表、查看文件和放映

// ---- 顶栏和工具条 ----

function buildTop() {
  byId('top').prepend(
    h('button', { type: 'button', id: 'boardName', class: 'quiet', 'aria-haspopup': 'dialog', on: { click: event => openBoards(event.currentTarget) } }, h('b'), icon('down')),
    h('button', { type: 'button', id: 'boardSensitivity', class: 'quiet localLockBtn', hidden: true, on: { click: toggleBoardSensitivity } })
  )
  const command = id => COMMANDS.find(one => one.id === id)
  const button = (id, picture) => iconButton(picture, command(id).name, () => command(id).run(), { id: `do-${id}`, 'data-tip': `${command(id).name}　${keyName(keysOf(command(id)))}` })
  byId('tools').append(button('undo', 'undo'), button('redo', 'redo'), h('span', { class: 'split' }),
    ...[['outline', 'outline', '目录'], ['find', 'search', '查找'], ['decide', 'decide', '待定'], ['details', 'details', '详情'], ['show', 'show', '放映']].map(([id, picture, name]) => h('button', { type: 'button', class: 'quiet', id: `do-${id}`, 'data-tip': `${name}　${keyName(keysOf(command(id)))}`,
      on: { click: () => command(id).run() } }, icon(picture), h('span', { class: 'word' }, name), id === 'decide' && h('span', { class: 'count', id: 'openCount', hidden: true }))),
    iconButton('more', '更多', event => openMore(event.currentTarget), { 'aria-haspopup': 'menu' }))
}

function buildDock() {
  byId('dock').append(...TOOLS.flatMap(([id, picture, name, keys]) => [id === 'table' && h('span', { class: 'split' }), iconButton(picture, name, event => {
    // 用键盘按下时没有指针可点，直接放在画布中间。
    if (event.detail === 0 && !['select', 'link'].includes(id)) addAt(id, middle())
    else useTool(id)
  }, { 'data-tool': id, 'data-tip': `${name}　${keyName(keys)}` })]).filter(Boolean))
}

function buildZoom() {
  byId('zoom').append(iconButton('minus', '缩小', () => zoomAt(view.scale / 1.25, undefined, undefined, true)), h('button', { type: 'button', id: 'zoomNow', class: 'quiet', 'aria-label': '回到原大小', 'data-tip': '回到原大小　1', on: { click: () => zoomAt(1, undefined, undefined, true) } }, '100%'),
    iconButton('plus', '放大', () => zoomAt(view.scale * 1.25, undefined, undefined, true)), iconButton('fit', '看全部', fitAll, { 'data-tip': '看全部　0' }))
}

function showName() {
  const name = byId('boardName')
  name.firstChild.textContent = app.name || (app.closed ? '白板' : '没有名字')
  name.setAttribute('aria-label', `白板：${app.name}。换一块、新建和管理`)
  const lock = byId('boardSensitivity')
  if (lock) {
    const secret = app.sensitivity === 'secret'
    lock.hidden = !app.id || !!app.closed
    lock.setAttribute('aria-pressed', String(secret))
    lock.replaceChildren(icon(secret ? 'lock' : 'unlock'), h('span', { class: 'word' }, secret ? '仅本机' : '云端可读'))
    lock.dataset.tip = secret
      ? '已设为仅本机：普通云端模型读不到这块白板；点击切回云端可读'
      : '默认云端可读：Agent 可按需只读；点击设为仅本机（对普通云端模型隐藏）'
    lock.setAttribute('aria-label', secret ? '仅本机：已开启，点击切回云端可读' : '仅本机：未开启，点击开启仅本机锁')
  }
}

async function toggleBoardSensitivity() {
  const lock = byId('boardSensitivity'), boardId = app.id
  if (!boardId || app.closed || lock.disabled) return
  lock.disabled = true
  const next = app.sensitivity === 'secret' ? 'public' : 'secret'
  const answer = await attempt(() => ask('setSensitivity', { boardId, sensitivity: next }))
  lock.disabled = false
  if (answer?.board?.id !== boardId) return
  ++refreshSeq
  putRow(answer.board)
  if (app.id !== boardId || app.closed) return
  app.sensitivity = answer.board.sensitivity === 'secret' ? 'secret' : 'public'
  showName()
  say(app.sensitivity === 'secret' ? '已设为仅本机，普通云端模型读不到这块白板。' : '已恢复常规密级，云端模型可以只读这块白板。')
}

function openMore(at) {
  const all = new Set([...app.board.cards, ...app.board.frames].map(item => item.id))
  openMenu(at, [
    { label: '整块复制为 Markdown', icon: 'copy', disabled: !all.size, run: () => copyMarkdown(all, app.name) },
    { label: '理齐所有导图', icon: 'child', disabled: !app.board.cards.some(card => card.parentId), run: () => tidy(app.board.cards) },
    '-', { label: '快捷键', icon: 'keys', hint: '?', run: () => openRight('keys') },
    { label: '怎么整份带走', icon: 'file', run: () => openRight('export') }
  ], { label: '更多' })
}

// ---- 选中后的操作条 ----

function showBar(box) {
  const bar = byId('bar'), id = [...picked][0], edge = picked.size === 1 && edgeOf(id), items = pickedItems()
  if (edge && !showing && !op?.moving && !app.closed) {
    const wire = linesLayer.querySelector(`[data-id="${CSS.escape(id)}"] .wire`)?.getBoundingClientRect(), at = stageBox()
    box = wire && { x: wire.x - at.x + wire.width / 2, y: wire.y - at.y + wire.height / 2, w: 0, h: 0 }
  }
  if (!box) {
    letGo(bar)
    return void (bar.hidden = true)
  }
  const cards = items.filter(item => item.kind === 'card'), color = edge ? edge.color : items.every(item => item.color === items[0].color) ? items[0].color : null
  const key = JSON.stringify([[...picked], color, edge && [edge.dashed], cards.map(card => card.status), items.map(item => item.locked)])
  if (bar.dataset.key !== key || !bar.childElementCount) {
    bar.dataset.key = key
    const place = placeIn(bar), locked = !edge && items.every(item => item.locked)
    const colors = h('button', { type: 'button', class: 'quiet iconOnly', disabled: locked, 'data-key': 'color', 'aria-label': `颜色：${COLORS.find(([one]) => one === color)?.[1] || '不一样'}`, 'data-tip': '颜色', 'aria-haspopup': 'menu', on: { click: event => openMenu(event.currentTarget,
      COLORS.map(([one, name]) => ({ label: name, swatch: one, checked: color === one, run: () => setAll(edge ? [edge] : items, 'color', one) })), { label: '颜色' }) } }, h('span', { class: 'dot', 'data-color': color || '' }))
    fillWith(bar, ...(edge ? [
      h('button', { type: 'button', class: 'quiet', 'data-key': 'label', on: { click: () => editLabel(edge) } }, icon('edit'), '写字'), colors,
      h('button', { type: 'button', class: 'quiet', 'data-key': 'dashed', 'aria-pressed': String(!!edge.dashed), on: { click: () => setAll([edge], 'dashed', edge.dashed ? undefined : true) } }, '虚线'),
      h('button', { type: 'button', class: 'quiet', 'data-key': 'turn', on: { click: () => change(() => { [edge.from, edge.to] = [edge.to, edge.from] }) } }, '掉头'),
      iconButton('trash', '删除连线', removePicked)
    ] : [
      items.length > 1 && h('span', { class: 'howMany' }, `${items.length} 项`),
      cards.length === items.length && h('button', { type: 'button', class: 'quiet', disabled: locked, 'data-key': 'status', 'aria-haspopup': 'menu', on: { click: event => openStatusMenu(event.currentTarget, cards) } }, cards.every(card => card.status === cards[0].status) && cards[0].status ? STATUS_NAME[cards[0].status] : '标状态', icon('down')),
      colors, items.length === 1 && cards.length === 1 && iconButton('child', '接一张下级', () => addChild(cards[0]), { disabled: locked }),
      items.length > 1 && iconButton('align', '对齐', event => openAlign(event.currentTarget, items), { 'aria-haspopup': 'menu' }),
      items.length === 1 && iconButton('details', '详情', () => openRight('details')),
      iconButton('more', '更多', event => openItemMenu(event.currentTarget), { 'aria-haspopup': 'menu', 'data-more': true, 'data-tip': `更多　${keyName(keysOf(COMMANDS.find(one => one.id === 'menu')))}` }), iconButton('trash', '删除', removePicked)
    ]).filter(Boolean))
    bar.hidden = false
    focusAt(bar, place)
  }
  bar.hidden = false
  const wide = bar.offsetWidth, tall = bar.offsetHeight, gap = edge ? 14 : 34
  const above = box.y - gap - tall, below = box.y + box.h + gap, left = Math.max(8, Math.min(stage.clientWidth - wide - 8, box.x + box.w / 2 - wide / 2))
  // 上下两处选不挡东西的，都挡就放上面。
  const free = top => top >= 8 && top + tall < stage.clientHeight - 72 && !app.board.cards.some(card => nodes.has(card.id) && !picked.has(card.id) && overlaps(toStage(boxOf(card)), { x: left, y: top, w: wide, h: tall }))
  bar.style.left = `${left}px`
  bar.style.top = `${free(above) ? above : free(below) ? below : above >= 8 ? above : below + tall < stage.clientHeight - 72 ? below : 8}px`
}

function openAlign(at, items) {
  openMenu(at, [['left', '靠左'], ['center', '左右居中'], ['right', '靠右'], '-', ['top', '靠上'], ['middle', '上下居中'], ['bottom', '靠下'], '-', ['spreadX', '左右等距'], ['spreadY', '上下等距'], ['grid', '排成方阵']]
    .map(one => one === '-' ? one : { label: one[1], run: () => align(items, one[0]) }), { label: '对齐' })
}

const shortName = item => { const name = [...nameOf(item)]; return name.length > 12 ? `${name.slice(0, 12).join('')}…` : name.join('') }
let lastCell = null
// 刚才点进去的那一格，行列删掉了就不算。
const cellIn = card => lastCell?.id === card.id && lastCell.row < card.rows.length && lastCell.col < card.cols.length ? lastCell : null
function openItemMenu(at) {
  const items = pickedItems(), only = items.length === 1 && items[0], cards = pickedCards(), key = id => keyName(keysOf(COMMANDS.find(one => one.id === id)))
  if (!picked.size) return openMenu(at, [...TOOLS.filter(([id]) => ['card', 'note', 'section'].includes(id)).map(([id, picture, name]) => ({ label: `放${id === 'section' ? '一个' : '一张'}${name}`, icon: picture, run: () => addAt(id, 'x' in at ? toWorld(at.x, at.y) : middle()) })),
    { label: '放别的', icon: 'plus', hint: '/', run: openInsert }, '-', { label: '全选', hint: key('all'), run: () => COMMANDS.find(one => one.id === 'all').run() }, { label: '看全部', hint: key('fit'), run: fitAll }], { label: '白板' })
  if (!items.length) return editLabel(edgeOf([...picked][0]))
  const cell = only?.kind === 'table' && !only.locked && cellIn(only)
  openMenu(at, [
    only && !only.locked && { label: only.kind === 'image' || only.kind === 'file' ? '打开看看' : '改内容', icon: 'edit', hint: key('edit'), run: () => editItem(only) },
    ...cell ? ['-', ...cellMoves(only, cell).map(([label, run]) => ({ label, run })), '-'] : [],
    { label: '复制为 Markdown', icon: 'copy', run: () => copyMarkdown(new Set(collect(items).cards.map(card => card.id).concat(items.filter(item => !item.kind).map(item => item.id))), '') },
    { label: '原地再来一份', icon: 'plus', hint: key('duplicate'), run: duplicatePicked },
    cards.length > 0 && cards.every(card => card.kind !== 'todo') && { label: '加到待办清单', icon: 'todo', run: () => addToTodo(cards) },
    only && !only.locked && ['card', 'note'].includes(only.kind) && { label: only.kind === 'card' ? '改成便签' : '改成卡片', icon: only.kind === 'card' ? 'note' : 'card', disabled: only.kind === 'card' && (childrenOf(app.board, only.id).length > 0 || !!only.parentId || !!only.decision), run: () => swapKind(only) },
    ...cards.length === 2 && items.length === 2 ? [
      { label: '从前一项连到后一项', icon: 'link', hint: key('tool-link'), run: () => connect(...cards) },
      canJoin(cards[1], cards[0]) && { label: `接到「${shortName(cards[0])}」下面`, icon: 'child', run: () => joinTo(cards[1], cards[0]) }
    ] : [],
    cards.some(card => !card.locked && card.parentId) && { label: '从上级脱开', icon: 'child', run: () => setAll(cards.filter(card => card.parentId), 'parentId', '') },
    (items.length > 1 || cards.some(card => childrenOf(app.board, card.id).length)) && { label: '理齐', icon: 'align', hint: key('tidy'), run: () => tidy(items) },
    cards.length > 0 && { label: '框进新分区', icon: 'section', run: () => sectionAround(items) },
    '-', { label: '移到最前', disabled: items.every(item => item.locked), run: () => reorder(true) }, { label: '移到最后', disabled: items.every(item => item.locked), run: () => reorder(false) },
    { label: items.every(item => item.locked) ? '解锁' : '锁定', icon: items.every(item => item.locked) ? 'unlock' : 'lock', hint: key('lock'), run: () => COMMANDS.find(one => one.id === 'lock').run() },
    '-', { label: '删除', icon: 'trash', danger: true, hint: key('delete'), run: removePicked }
  ].filter(Boolean), { label: '选中的内容' })
}

function swapKind(item) {
  if (item.locked || cardOf(item.id) !== item) return
  if (editing?.id === item.id) finishEditing()
  const at = app.board.cards.indexOf(item)
  if (at < 0) return
  change(() => {
    const note = item.kind === 'card'
    const next = cleanCard({ ...item, kind: note ? 'note' : 'card', body: note && item.title ? `**${asLine(item.title)}**${item.body ? `\n\n${item.body}` : ''}` : item.body })
    app.board.cards[at] = { ...next, id: item.id }
    forget(item.id)
  })
  drawNow()
}

function cellMoves(card, cell) {
  const { row, col } = cell
  const swap = (list, a, b) => { [list[a], list[b]] = [list[b], list[a]] }
  // S-2、A-14。菜单关闭时焦点可能回到旧格。先结束编辑，否则画布会跳过这张表，旧格也会继续按原坐标写入。
  const run = work => () => {
    if (card.locked || cardOf(card.id) !== card || cellIn(card) !== cell) return
    finishEditing()
    change(work)
    drawNow()
  }
  const addCol = at => run(() => { card.cols.splice(at, 0, ''); card.rows.forEach(one => one.splice(at, 0, '')); if (at <= col) cell.col++ })
  const addRow = at => run(() => { card.rows.splice(at, 0, card.cols.map(() => '')); if (at <= row) cell.row++ })
  return [
    row >= 0 && card.rows.length < SHOWN.rows && ['在上面加一行', addRow(row)], card.rows.length < SHOWN.rows && ['在下面加一行', addRow(row + 1)],
    card.cols.length < SHOWN.cols && ['在左边加一列', addCol(col)], card.cols.length < SHOWN.cols && ['在右边加一列', addCol(col + 1)],
    row > 0 && ['这一行往上', run(() => { swap(card.rows, row, row - 1); lastCell.row-- })], row >= 0 && row < card.rows.length - 1 && ['这一行往下', run(() => { swap(card.rows, row, row + 1); lastCell.row++ })],
    col > 0 && ['这一列往左', run(() => { swap(card.cols, col, col - 1); card.rows.forEach(one => swap(one, col, col - 1)); lastCell.col-- })],
    col < card.cols.length - 1 && ['这一列往右', run(() => { swap(card.cols, col, col + 1); card.rows.forEach(one => swap(one, col, col + 1)); lastCell.col++ })],
    row >= 0 && ['删掉这一行', run(() => { card.rows.splice(row, 1); lastCell = null })], card.cols.length > 1 && ['删掉这一列', run(() => { card.cols.splice(col, 1); card.rows.forEach(one => one.splice(col, 1)); lastCell = null })]
  ].filter(Boolean)
}

// ---- 左右两栏 ----

let leftOpen = '', rightOpen = '', panelsDue = 0
const PANELS = { outline: ['目录', outlinePanel], find: ['查找', findPanel], details: ['详情', detailsPanel], decide: ['待定', decidePanel], keys: ['快捷键', keysPanel], export: ['整份带走', exportPanel] }

function openLeft(name) { leftOpen = leftOpen === name && name !== 'find' ? '' : name; paintPanels(true); if (name === 'find') byId('left').querySelector('input')?.select() }
function openRight(name) { rightOpen = rightOpen === name ? '' : name; paintPanels(true) }
function openDetails(focus) { rightOpen = 'details'; paintPanels(true); if (focus) byId('right').querySelector('textarea,input')?.focus({ preventScroll: true }) }
function showPanels() { panelsDue ||= requestAnimationFrame(() => paintPanels(false)) }
function showDetails() { if (rightOpen === 'details') paintPanels(true) }

function paintPanels(force) {
  cancelAnimationFrame(panelsDue)
  panelsDue = 0
  for (const [side, name] of [['left', leftOpen], ['right', rightOpen]]) {
    const box = byId(side), active = document.activeElement
    if (!name) letGo(box)
    box.hidden = !name
    if (!name) { box.replaceChildren(); box.dataset.name = ''; continue }
    // 正在这一栏里打字时不重画，免得光标跳走。
    if (!force && box.dataset.name === name && box.contains(active) && active.matches('textarea,input')) continue
    const top = box.dataset.name === name ? box.querySelector('.panelBody')?.scrollTop || 0 : 0
    const place = placeIn(box), [title, fill] = PANELS[name], body = h('div', { class: 'panelBody' })
    box.dataset.name = name
    box.setAttribute('aria-label', title)
    fill(body)
    fillWith(box, h('header', null, h('h2', null, title), iconButton('close', `收起${title}`, () => { side === 'left' ? leftOpen = '' : rightOpen = ''; paintPanels(true); stage.focus({ preventScroll: true }) })), body)
    for (const area of body.querySelectorAll('textarea')) grow(area)
    body.scrollTop = top
    focusAt(box, place)
  }
  for (const [id, on] of Object.entries({ outline: leftOpen === 'outline', find: leftOpen === 'find', details: rightOpen === 'details', decide: rightOpen === 'decide' })) byId(`do-${id}`).setAttribute('aria-pressed', String(on))
  byId('do-undo').disabled = !past.length
  byId('do-redo').disabled = !future.length
  const open = openCards().length
  byId('openCount').hidden = !open
  byId('openCount').textContent = open
  if (leftOpen !== 'find') paintFound(null)
}

const nothing = text => h('p', { class: 'nothing' }, text)

function outlinePanel(body) {
  const { board } = app, cards = board.cards, home = new Map(cards.map(card => [card.id, frameOf(board, rootOf(board, card))]))
  const row = (item, depth) => h('button', { type: 'button', class: `line${picked.has(item.id) ? ' on' : ''}${item.kind ? '' : ' section'}`, 'data-item': item.id, 'data-key': 'line', style: { '--depth': String(depth) }, on: { click: () => reveal(item.id) } },
    icon(item.kind ? TOOLS.find(([id]) => id === item.kind)?.[1] || (item.kind === 'image' ? 'image' : 'file') : 'section'), h('span', null, nameOf(item)), item.status && h('span', { class: 'mini', 'data-status': item.status, title: STATUS_NAME[item.status] }))
  const tree = (card, depth) => [row(card, depth), ...childrenOf(board, card.id).flatMap(child => tree(child, depth + 1))]
  const list = (some, depth) => inReadingOrder(some.filter(card => !card.parentId)).flatMap(card => tree(card, depth))
  const loose = cards.filter(card => !home.get(card.id))
  if (!cards.length && !board.frames.length) return addTo(body, nothing('白板还是空的。'))
  addTo(body, ...inReadingOrder(board.frames).flatMap(frame => [row(frame, 0), ...list(cards.filter(card => home.get(card.id) === frame), 1)]),
    ...loose.length && board.frames.length ? [h('p', { class: 'listHead' }, '分区外面')] : [], ...list(loose, 0))
}

const search = { text: '', status: '', owner: '' }
const wordsOf = item => [item.title, item.body, item.note, item.owner, item.name, item.decision?.text, item.cols?.join(' '), item.rows?.flat().join(' '), item.items?.map(one => [one.text, one.title, one.note, one.owner, one.date].join(' ')).join(' ')].filter(Boolean).join('\n')
const ownersOf = item => [item.owner, ...item.items?.map(one => one.owner) || []].filter(Boolean)

function findPanel(body) {
  const list = h('div', { class: 'found' })
  const run = () => {
    const wanted = search.text.trim().toLowerCase(), hits = !wanted && !search.status && !search.owner ? null : [...app.board.frames, ...app.board.cards].filter(item =>
      (!wanted || wordsOf(item).toLowerCase().includes(wanted)) && (!search.status || item.status === search.status) && (!search.owner || ownersOf(item).includes(search.owner)))
    fillWith(list, ...!hits ? [nothing('题目、正文、表格、待办和负责人都能找。')] : !hits.length ? [nothing('没有找到。')] : [h('p', { class: 'listHead' }, `${hits.length} 项`), ...inReadingOrder(hits).slice(0, 200).map(item => {
      const line = wanted && wordsOf(item).split('\n').find(one => one.toLowerCase().includes(wanted)), at = line ? line.toLowerCase().indexOf(wanted) : 0
      return h('button', { type: 'button', class: 'line tall', 'data-item': item.id, 'data-key': 'line', on: { click: () => reveal(item.id) } }, h('span', null, nameOf(item)),
        line && asLine(line) !== nameOf(item) && h('small', null, at > 14 && '…', line.slice(Math.max(0, at - 14), at), h('mark', null, line.slice(at, at + wanted.length)), line.slice(at + wanted.length, at + wanted.length + 40)))
    })])
    paintFound(hits && new Set(hits.map(item => item.id)))
  }
  const owners = [...new Set(app.board.cards.flatMap(ownersOf))].sort((a, b) => a.localeCompare(b, 'zh'))
  if (!owners.includes(search.owner)) search.owner = ''
  const input = h('input', { type: 'text', class: 'field', placeholder: '找什么', 'aria-label': '找什么', 'data-key': 'find', value: search.text, on: { input: event => { search.text = event.target.value; run() }, keydown: event => {
    if (composing(event)) return
    if (event.key === 'Escape') { event.stopPropagation(); openLeft(''); stage.focus() } else if (event.key === 'Enter') list.querySelector('button')?.click()
  } } })
  const again = (name, value) => { search[name] = value; paintPanels(true) }
  addTo(body, input, h('div', { class: 'pair' }, choice(search.status, [['', '不限状态'], ...STATUSES], value => again('status', value), { label: '状态' }), choice(search.owner, [['', '不限负责人'], ...owners.map(one => [one, one])], value => again('owner', value), { label: '负责人' })), list)
  run()
}

function paintFound(hits) {
  stage.classList.toggle('finding', !!hits)
  for (const [id, { el }] of nodes) el.classList.toggle('found', !!hits?.has(id))
}

// ---- 详情 ----

const labeled = (label, control) => h('div', { class: 'labeled' }, h('span', { class: 'label', 'aria-hidden': 'true' }, label), control)

function textField(target, name, label, { rows, placeholder = '' } = {}) {
  const props = { class: 'field', 'data-key': name, 'aria-label': label, placeholder, value: target[name] || '', on: { input: event => {
    if (rows) grow(event.target)
    change(() => { target[name] = event.target.value }, { merge: `${target.id}:${name}` })
  }, keydown: event => { if (rows && name !== 'title') listKey(event); if (event.key === 'Escape' && !composing(event)) { event.stopPropagation(); stage.focus() } } } }
  return rows ? h('textarea', { ...props, rows: '1' }) : h('input', { ...props, type: 'text' })
}

const pickOne = (target, name, options, label, extra) => choice(target[name], options, value => { change(() => { target[name] = value }); paintPanels(true) }, { label, ...extra })

function detailsPanel(body) {
  const items = pickedItems(), item = items.length === 1 && picked.size === 1 ? items[0] : null
  if (!item) return addTo(body, nothing(items.length ? `选中了 ${items.length} 项。只选一项时，这里能改它的细节。` : '选中一项内容，这里能改它的细节。'))
  const locked = item.locked, rows = [h('p', { class: 'listHead' }, item.kind ? KINDS[item.kind].name : '分区')]
  if (locked) rows.push(h('p', { class: 'nothing' }, '已锁定。', h('button', { type: 'button', 'data-key': 'unlock', on: { click: () => setAll([item], 'locked', undefined) } }, icon('unlock'), '解锁')))
  else {
    if (item.kind !== 'note') rows.push(labeled('题目', textField(item, 'title', '题目', { rows: 1 })))
    if ('note' in item) rows.push(labeled('说明', textField(item, 'note', '说明', { rows: 1 })))
    if ('body' in item) rows.push(labeled('正文', textField(item, 'body', '正文', { rows: 1, placeholder: '支持 Markdown' })))
    if (item.kind === 'card') rows.push(labeled('状态', choice(item.status, [...STATUSES, ['', '不标状态']], value => setStatus([item], value), { label: '状态' })))
    if ('owner' in item) rows.push(labeled('负责人', textField(item, 'owner', '负责人')))
    if (item.kind === 'flow') rows.push(labeled('形状', pickOne(item, 'shape', SHAPES, '形状')))
    if (item.kind === 'text') rows.push(labeled('样子', pickOne(item, 'style', TEXT_STYLES, '样子')), labeled('大小', pickOne(item, 'size', SIZES, '大小')))
    if (item.kind === 'timeline') rows.push(labeled('方向', choice(item.vertical ? 'v' : 'h', [['h', '横着排'], ['v', '竖着排']], value => { setAll([item], 'vertical', value === 'v' ? true : undefined); paintPanels(true) }, { label: '方向' })))
    rows.push(labeled('颜色', pickOne(item, 'color', COLORS, '颜色', { swatches: true })))
    rows.push(labeled('宽', numberField(item, 'w', '宽', item.kind === 'surface' ? 280 : MIN_W, item.kind ? MAX_W : 2e4)))
    if (!item.kind || item.kind === 'surface') rows.push(labeled('高', numberField(item, 'h', '高', item.kind === 'surface' ? 140 : 80, 2e4)))
    if (item.kind === 'card') rows.push(decisionForm(item))
    if (item.kind === 'table') rows.push(tableTools(item))
    if (item.items) rows.push(entries(item))
    if (item.kind === 'image' || item.kind === 'file') rows.push(h('p', { class: 'nothing' }, [item.name, item.bytes && sizeText(item.bytes)].filter(Boolean).join(' · ')), h('button', { type: 'button', 'data-key': 'open', disabled: !item.asset, on: { click: () => openViewer(item) } }, '打开看看'))
  }
  if (item.kind) rows.push(linesOf(item))
  addTo(body, ...rows)
}

// 从这一项连出去和连过来的。点一条就选中它，写字、换颜色、掉头和删除都在操作条上。
function linesOf(item) {
  const lines = app.board.edges.filter(edge => edge.from === item.id || edge.to === item.id)
  return lines.length > 0 && h('section', null, h('p', { class: 'listHead' }, `连线 ${lines.length}`), lines.map(edge => {
    const out = edge.from === item.id, other = cardOf(out ? edge.to : edge.from)
    return h('button', { type: 'button', class: 'line', 'data-item': edge.id, 'data-key': 'line', 'aria-label': `${out ? '连到' : '来自'}「${nameOf(other)}」${edge.label && `，写着「${edge.label}」`}`, on: { click: () => {
      const at = lineBetween(boxOf(cardOf(edge.from)), boxOf(cardOf(edge.to)))
      bringIntoView({ x: at.x - 80, y: at.y - 40, w: 160, h: 80 })
      pick([edge.id])
      byId('bar').querySelector('button')?.focus({ preventScroll: true })
    } } }, icon(out ? 'right' : 'left'), h('span', null, nameOf(other)), edge.label && h('small', null, edge.label))
  }))
}

function tableTools(card) {
  const cell = cellIn(card)
  return h('section', null, h('p', { class: 'listHead' }, cell ? `${cell.row < 0 ? '表头' : `第 ${cell.row + 1} 行`}，第 ${cell.col + 1} 列` : `${card.rows.length} 行，${card.cols.length} 列`),
    cell ? h('div', { class: 'moves' }, cellMoves(card, cell).map(([label, run]) => h('button', { type: 'button', 'data-key': label, on: { click: () => { run(); paintPanels(true) } } }, label))) : nothing('点进一格，这里能加减和移动它的行列。从 Excel 复制的格子可以直接粘进来。'))
}

function entries(card) {
  const again = work => { change(work); paintPanels(true) }, move = (at, to) => again(() => card.items.splice(to, 0, ...card.items.splice(at, 1)))
  const text = (item, name, label, rows) => textField(item, name, label, { rows, placeholder: label })
  const day = (item, name, label, clear) => dayField(item[name], value => again(() => { item[name] = value; if (item.start && item.end && item.start > item.end) name === 'start' ? item.end = value : item.start = value }), { label, empty: label, clear })
  const forms = {
    todo: item => [h('div', { class: 'entryLine' }, tick(item.done, '做完了', on => again(() => { item.done = on })), text(item, 'text', '要做的事', 1)),
      h('div', { class: 'pair' }, pickOne(item, 'priority', PRIORITIES, '轻重'), day(item, 'due', '截止日', true)), text(item, 'owner', '负责人'), text(item, 'note', '备注')],
    timeline: item => [h('div', { class: 'pair' }, text(item, 'date', '什么时候'), pickOne(item, 'status', PROGRESS, '进度')), text(item, 'title', '到这时要怎样', 1), text(item, 'owner', '负责人'), text(item, 'note', '备注', 1)],
    gantt: item => [text(item, 'title', '要做的事', 1), h('div', { class: 'pair' }, day(item, 'start', '开始', false), day(item, 'end', '结束', false)), h('div', { class: 'pair' }, pickOne(item, 'status', PROGRESS, '进度'), numberField(item, 'percent', '完成百分之几', 0, 100, '%')), text(item, 'owner', '负责人')]
  }[card.kind]
  const blank = { todo: blankTodo, timeline: () => ({ id: newId('t'), date: '', title: '', note: '', owner: '', status: 'todo' }), gantt: () => { const from = card.items.at(-1)?.end || today(); return { id: newId('t'), title: '', owner: '', start: from, end: addDays(from, 4), percent: 0, status: 'todo' } } }[card.kind]
  return h('section', null, h('ol', { class: 'entries' }, card.items.slice(0, SHOWN[card.kind]).map((item, at) => h('li', { 'data-item': item.id }, forms(item), h('div', { class: 'entryTools' },
    iconButton('up', '往前移', () => move(at, at - 1), { disabled: at === 0 }), iconButton('down', '往后移', () => move(at, at + 1), { disabled: at === card.items.length - 1 }), iconButton('trash', '删掉这一条', () => again(() => card.items.splice(at, 1))))))),
  h('button', { type: 'button', class: 'add', 'data-key': 'add', on: { click: () => { if (tooMany(card.items.length, SHOWN[card.kind], '这里', '条')) return; const item = blank(); again(() => card.items.push(item)); byId('right').querySelector(`[data-item="${item.id}"] textarea`)?.focus() } } }, icon('plus'), '加一条'))
}

function numberField(item, name, label, least, most, unit = '') {
  return h('input', { type: 'text', inputmode: 'numeric', class: 'field', 'data-key': name, 'aria-label': label, value: item[name] + unit, on: {
    change: event => { const value = asNumber(parseInt(event.target.value, 10), least, most, item[name]); change(() => { item[name] = value }); event.target.value = value + unit } } })
}

// ---- 待定，R-9 ----

const openCards = () => inReadingOrder(app.board.cards.filter(card => ['open', 'discussing'].includes(card.status)))
const decidedCards = () => app.board.cards.filter(card => card.decision).sort((a, b) => b.decision.at.localeCompare(a.decision.at))
let deciding = ''
// D-127 / A-188、白板 R-9。复制白板会沿用卡片编号，未确认的结论只属于原来的板和卡片。
const drafts = new Map(), submitted = new Set()
const decisionKey = (board, card) => JSON.stringify([board, card])
let draftEpoch = 0, savedEpoch = 0, draftTimer = 0, draftWrite = null, draftReadFailed = false

async function readDecisions() {
  if (!Longe.draft) return
  try {
    const saved = await Longe.draft.read()
    if (!saved.exists) return
    const d = JSON.parse(saved.payload)
    if (d.kind !== 'whiteboard.v1' || !Array.isArray(d.entries) ||
        d.entries.some(row => !row || ![row.board, row.card, row.text, row.by].every(x => typeof x === 'string'))) throw new Error('unreadable')
    for (const row of d.entries) drafts.set(decisionKey(row.board, row.card), row)
  } catch {
    // 读不出来时仍可在屏幕上编辑，但不能用空的或不全的记录盖掉原稿。
    draftReadFailed = true
    say('上次的结论草稿读不出来。新写的结论请先复制一份。')
  }
}

function markDecisions() {
  if (!Longe.draft) return
  draftEpoch++
  showSaved()
  clearTimeout(draftTimer)
  draftTimer = setTimeout(flushDecisions, 400)
}

function flushDecisions() {
  clearTimeout(draftTimer)
  return draftWrite ||= saveDecisions().finally(() => { draftWrite = null })
}

async function saveDecisions() {
  while (draftEpoch !== savedEpoch) {
    const epoch = draftEpoch
    try {
      if (draftReadFailed) throw new Error('UNAVAILABLE')
      if (drafts.size) await Longe.draft.write({ kind: 'whiteboard.v1', entries: [...drafts.values()] })
      else await Longe.draft.clear()
      savedEpoch = epoch
    } catch (error) {
      if (epoch === draftEpoch) return { saved: false, hasUnsaved: !!drafts.size, reason: error.message }
    }
  }
  showSaved()
  return { saved: true, hasUnsaved: !!drafts.size }
}

// 点了「定下来」后，等这块白板真正存好，才撤下这份草稿。期间新打的字仍要保留。
function retireDecisions(board) {
  let changed = false
  for (const key of submitted) if (drafts.get(key)?.board === board) {
    drafts.delete(key)
    submitted.delete(key)
    changed = true
  }
  if (changed) { markDecisions(); void flushDecisions() }
}

function decisionForm(card) {
  const board = app.id, key = decisionKey(board, card.id), told = card.decision
  const draft = !submitted.has(key) && drafts.get(key) || { board, card: card.id, text: told?.text || '', by: told?.by || '' }
  const keep = () => {
    submitted.delete(key)
    if (draft.text === (told?.text || '') && draft.by === (told?.by || '')) drafts.delete(key)
    else drafts.set(key, draft)
    markDecisions()
  }
  const submit = work => {
    if (drafts.has(key)) submitted.add(key)
    change(work)
    if (!saver.dirty && !saver.running) retireDecisions(board)
  }
  const button = h('button', { type: 'button', class: 'primary', 'data-key': 'settle', disabled: !draft.text.trim(), on: { click: () => {
    submit(() => { card.decision = { text: draft.text.trim(), by: asLine(draft.by), at: today() }; card.status = 'confirmed' })
    deciding = ''
    paintPanels(true)
    say(`「${nameOf(card)}」定下来了。`, { label: '撤销', run: undo })
  } } }, told ? '改成这样' : '定下来')
  return h('section', { class: 'decision' }, labeled('结论', h('textarea', { class: 'field', rows: '1', 'aria-label': '怎么定的', placeholder: '怎么定的', 'data-key': `${card.id}decide`, value: draft.text, on: { input: event => { draft.text = event.target.value; keep(); button.disabled = !draft.text.trim(); grow(event.target) } } })),
    labeled('谁定的', h('input', { type: 'text', class: 'field', 'data-key': 'by', 'aria-label': '谁定的，可以不写', placeholder: '可以不写', value: draft.by, on: { input: event => { draft.by = event.target.value; keep() } } })),
    h('div', { class: 'actions' }, button, told && h('button', { type: 'button', class: 'quiet', 'data-key': 'drop', on: { click: () => { submit(() => delete card.decision); paintPanels(true) } } }, '去掉结论')))
}

function decidePanel(body) {
  const open = openCards(), decided = decidedCards(), asked = app.board.cards.filter(card => !['confirmed', 'open', 'discussing'].includes(card.status) && ['card', 'note'].includes(card.kind))
    .flatMap(card => [...questionsIn(card.title), ...questionsIn(card.body)].map(question => ({ card, question })))
  const name = (card, key = 'name') => h('button', { type: 'button', class: 'line', 'data-key': key, on: { click: () => reveal(card.id) } }, h('span', { class: 'mini', 'data-status': card.status || null }), h('span', null, nameOf(card)))
  addTo(body, h('p', { class: 'listHead' }, `待定 ${open.length}`), ...open.length ? open.map(card => h('article', { 'data-item': card.id }, name(card), h('p', { class: 'small' }, [STATUS_NAME[card.status], card.owner && `负责人 ${card.owner}`].filter(Boolean).join(' · ')),
    questionsIn(card.body).slice(0, 3).map(question => h('p', { class: 'question' }, question)),
    card.locked ? nothing('已锁定。') : deciding === card.id ? decisionForm(card) : h('button', { type: 'button', 'data-key': 'write', on: { click: () => { deciding = card.id; paintPanels(true); byId('right').querySelector(`[data-key="${card.id}decide"]`)?.focus() } } }, '写结论'))) : [nothing('没有待确认或讨论中的卡片。')])
  if (asked.length) addTo(body, h('p', { class: 'listHead' }, `带问号的句子 ${asked.length}`), ...asked.slice(0, 60).map(({ card, question }) => h('button', { type: 'button', class: 'line tall', 'data-item': card.id, 'data-key': question, on: { click: () => reveal(card.id) } }, h('span', null, question), asLine(card.title) !== question && h('small', null, nameOf(card)))))
  if (decided.length) addTo(body, h('p', { class: 'listHead' }, `已定 ${decided.length}`), ...decided.map(card => h('article', { 'data-item': card.id }, name(card, 'told'), h('p', null, card.decision.text), h('p', { class: 'small' }, [card.decision.by, shortDay(card.decision.at), card.decision.reopened && '重新讨论中'].filter(Boolean).join(' · ')))))
  if (open.length || decided.length) addTo(body, h('div', { class: 'actions' }, h('button', { type: 'button', 'data-key': 'copy', on: { click: () => say(copyText(minutes(open, decided)) ? '纪要复制好了，可以贴到聊天或文档里。' : '没能复制。') } }, icon('copy'), '复制纪要')))
}

function minutes(open, decided) {
  const told = card => `- **${nameOf(card)}**：${asLine(card.decision.text)}${card.decision.by || card.decision.at ? `（${[card.decision.by, shortDay(card.decision.at)].filter(Boolean).join('，')}）` : ''}`
  const final = decided.filter(card => !card.decision.reopened), reopened = decided.filter(card => card.decision.reopened)
  return [`# ${app.name}：纪要`, final.length && `## 已定\n\n${final.map(told).join('\n')}`,
    reopened.length && `## 重新讨论中\n\n${reopened.map(told).join('\n')}`,
    open.length && `## 待定\n\n${open.map(card => `- ${nameOf(card)}（${[STATUS_NAME[card.status], card.owner && `负责人 ${card.owner}`].filter(Boolean).join('，')}）`).join('\n')}`].filter(Boolean).join('\n\n') + '\n'
}

// ---- 快捷键和带走 ----

function keysPanel(body) {
  let waiting = null
  const custom = app.prefs.keys || {}
  const set = keys => { savePrefs({ keys }); paintPanels(true) }
  const row = command => h('div', { class: 'keyRow' }, h('span', null, command.name), h('button', { type: 'button', class: 'keyCap', 'data-key': command.id, 'aria-label': `${command.name}：${keyName(keysOf(command))}。按下以后再按新的键`, on: {
    click: event => { waiting = command; event.currentTarget.textContent = '按新的键' }, blur: event => { if (waiting === command) { waiting = null; event.currentTarget.textContent = keyName(keysOf(command)) } },
    keydown: event => {
      if (waiting !== command) return
      event.preventDefault()
      event.stopPropagation()
      const keys = keysFrom(event)
      if (event.key === 'Escape') return event.currentTarget.blur()
      if (!keys) return
      const taken = COMMANDS.find(one => one !== command && (keysOf(one) === keys || one.also === keys))
      if (taken) return say(`${keyName(keys)} 已经是「${taken.name}」了，换一个。`)
      waiting = null
      const { [command.id]: _, ...rest } = custom
      set(keys === command.keys ? rest : { ...rest, [command.id]: keys })
    } } }, keyName(keysOf(command))))
  addTo(body, h('p', { class: 'nothing' }, '点右边的键，再按新的，就能换掉。'), ...['放', '改', '看'].flatMap(group => [h('p', { class: 'listHead' }, { 放: '放内容', 改: '改内容', 看: '看' }[group]), ...COMMANDS.filter(one => one.group === group).map(row)]),
    h('p', { class: 'listHead' }, '不能换的'), ...[['拖动画布', '空格 + 拖动'], ['缩放', `${KEY_NAMES.Mod} + 滚轮`], ['走到旁边那一项', `${KEY_NAMES.Alt} + 方向键`], ['多选旁边那一项', `${KEY_NAMES.Alt} + ${KEY_NAMES.Shift} + 方向键`], ['挪一点，多挪一点', '方向键，Shift + 方向键'], ['拖出一份', `${KEY_NAMES.Alt} + 拖动`], ['拖动时不对齐', `${KEY_NAMES.Mod} + 拖动`]].map(([name, keys]) => h('div', { class: 'keyRow' }, h('span', null, name), h('kbd', null, keys))),
    Object.keys(custom).length > 0 && h('div', { class: 'actions' }, h('button', { type: 'button', 'data-key': 'restore', on: { click: () => set({}) } }, icon('restore'), '全部换回原来的')))
}

function exportPanel(body) {
  addTo(body, ...['应用不能自己往电脑里写文件，要整份带走，从 Longe 里导出。', '打开「应用管理」，在「白板」那一行选「导出数据」，存下一个压缩包。'].map(text => h('p', null, text)),
    h('ul', { class: 'plainList' }, h('li', null, h('code', null, 'files/text'), ' 里每块白板有一份 Markdown，能直接读'), h('li', null, h('code', null, 'files/assets'), ' 里是图片和文件的原件'), h('li', null, h('code', null, 'files/boards'), ' 里是白板本身。把其中一份拖进来，就成了一块新白板')),
    h('p', null, '只要一部分的话，选中以后复制，或者在「更多」里选「整块复制为 Markdown」。'))
}

// ---- 白板列表 ----

function whenText(at) {
  const time = new Date(at), day = dayText(time)
  return Number.isNaN(+time) ? '' : day === today() ? `今天 ${pad2(time.getHours())}:${pad2(time.getMinutes())}` : day === addDays(today(), -1) ? '昨天' : shortDay(day)
}
const nextName = () => { for (let n = 1; ; n++) if (!app.boards.some(row => row.name === `白板 ${n}`)) return `白板 ${n}` }
// 名字最多六十个字，看不见的字符去掉，只留拼表情用的那个连接符。
const cutName = (name, most = 60) => [...asText(name).replace(/(?!\u200d)[\p{C}\p{Zl}\p{Zp}]/gu, '')].slice(0, most).join('').trim()
// 没人用的名字。后面要接的字和号总在，太长时截前面的。
function freeName(base, tail = '') {
  for (let n = 1; ; n++) {
    const end = n === 1 ? tail : `${tail} ${n}`, name = cutName(base, 60 - end.length) + end
    if (!app.boards.some(row => row.name === name)) return name
  }
}

async function attempt(work) {
  try { return await work() } catch (error) { say(inWords(error)); return null }
}

async function newBoard(name, board, source) {
  closePop(false)
  const turn = ++opening
  if (!await settled()) return say('这块白板还没存上，先不换。')
  const row = await attempt(() => createBoard(cutName(name), board || emptyBoard(), source))
  if (row && turn === opening && !showing) await openBoard(row.id)
}

function openBoards(at) {
  if (popped?.at === at) return closePop()
  const box = h('div', { class: 'boards', role: 'dialog', 'aria-label': '白板', 'data-ui': true })
  const back = title => h('header', null, iconButton('left', '返回', () => show(main)), h('b', null, title))
  const settleIn = () => { const at = box.querySelector('input') || box.querySelector('[aria-current]') || box.querySelector('button'); at?.focus({ preventScroll: true }); at?.select?.() }
  const show = fill => { fillWith(box, ...fill().flat().filter(Boolean)); settleIn() }
  const item = (picture, label, run, props) => h('button', { type: 'button', class: 'line', ...props, on: { click: run } }, icon(picture), h('span', null, label))
  const main = () => {
    const list = h('div', { class: 'boardList' }), rows = [...app.boards].sort((a, b) => b.updatedAt.localeCompare(a.updatedAt))
    const fill = wanted => fillWith(list, ...rows.filter(row => row.name.toLowerCase().includes(wanted)).map(row => h('button', { type: 'button', class: 'line', 'aria-current': row.id === app.id ? 'true' : null, on: { click: async () => { closePop(false); if (row.id !== app.id || app.closed) await openBoard(row.id); stage.focus() } } },
      icon(row.id === app.id ? 'check' : 'board'), h('span', null, row.name || '读不出名字的白板'), row.sensitivity === 'secret' && h('small', { class: 'localTag' }, '仅本机'), h('small', null, whenText(row.updatedAt)))))
    fill('')
    return [rows.length > 8 && h('input', { type: 'text', class: 'field', placeholder: '找一块白板', 'aria-label': '找一块白板', on: { input: event => fill(event.target.value.trim().toLowerCase()) } }), list, h('hr'),
      item('plus', '新建空白白板', () => newBoard(nextName())), item('gantt', '从项目计划开始', () => newBoard(freeName('项目计划'), planBoard())), item('show', '看看示例', () => newBoard(freeName('示例'), exampleBoard())), h('hr'),
      !app.closed && item('edit', '改名', () => show(rename)), !app.closed && item('copy', '再来一份', () => newBoard(freeName(app.name, ' 副本'), app.board, copySource())), app.id && item('clock', '每日副本', () => showCopies()), app.id && app.boards.some(row => row.id === app.id) && item('trash', '删除这块白板', removeBoard),
      app.deleted.length > 0 && [h('hr'), item('restore', `最近删除 ${app.deleted.length}`, () => show(deleted))]]
  }
  const rename = () => {
    const input = h('input', { type: 'text', class: 'field', 'aria-label': '白板的名字', maxlength: '120', value: app.name })
    const done = async () => {
      const name = input.value.trim()
      if (name === app.name) return closePop()
      const answer = await attempt(() => ask('renameBoard', { boardId: app.id, name }))
      if (!answer) return
      // R-1、R-3。改名的答复到达时，可能已经切到另一块白板或另一个菜单。
      putRow(answer.board)
      if (app.id === answer.board.id) { app.name = answer.board.name; showName() }
      if (input.isConnected) closePop()
    }
    input.addEventListener('keydown', event => { if (event.key === 'Enter' && !composing(event)) { event.preventDefault(); done() } })
    return [back('改名'), input, h('div', { class: 'actions' }, h('button', { type: 'button', class: 'primary', on: { click: done } }, '改成这个'))]
  }
  const removeBoard = () => replaceCurrent('delete', async () => {
    const { id, name } = app
    if (!await settled()) return say('这块白板还没存上，先不删。')
    const state = await attempt(() => ask('deleteBoard', { boardId: id }))
    if (!state) return
    takeState(state)
    say(`「${name}」放进了「最近删除」，三十天内能放回来。`, { label: '放回来', run: () => putBack(id) })
    state.active ? await openBoard(state.active) : await start()
  })
  const putBack = async id => { closePop(false); const state = await attempt(() => ask('restoreBoard', { boardId: id })); if (state) { takeState(state); await openBoard(id) } }
  const deleted = () => [back('最近删除'), h('p', { class: 'nothing' }, '留三十天，最多三十块。'), h('div', { class: 'boardList' }, app.deleted.map(row => h('div', { class: 'kept' }, h('span', null, row.name || '读不出名字的白板', h('small', null, `${whenText(row.deletedAt)} 删除`)),
    h('button', { type: 'button', on: { click: () => putBack(row.id) } }, '放回来'), h('button', { type: 'button', class: 'danger', on: { click: async event => {
      const button = event.currentTarget
      if (!button.dataset.sure) { button.dataset.sure = 'yes'; button.textContent = '找不回来，确定删'; return }
      const state = await attempt(() => ask('forgetBoard', { boardId: row.id }))
      if (state) { takeState(state); app.deleted.length ? show(deleted) : show(main) }
    } } }, '彻底删除'))))]
  const showCopies = async () => {
    const answer = await attempt(() => ask('copies', { boardId: app.id }))
    if (answer) show(() => copyRows(answer.copies, back('每日副本')))
  }
  show(main)
  pop(at, box, { className: 'boardsPop' })
  box.addEventListener('keydown', event => {
    event.stopPropagation()
    if (composing(event)) return
    const all = [...box.querySelectorAll('button.line')], now = all.indexOf(document.activeElement)
    if (event.key === 'Escape') { event.preventDefault(); closePop() }
    else if (['ArrowDown', 'ArrowUp'].includes(event.key) && all.length) { event.preventDefault(); all[(now + (event.key === 'ArrowDown' ? 1 : -1) + all.length) % all.length].focus() }
  })
  settleIn()
}

function copyRows(copies, head) {
  const { id, name } = app
  return [head, h('p', { class: 'nothing' }, copies.length ? '每个改过它的日子，最后的样子。恢复会开一块新白板，这块不动。' : '还没有。到了新的一天再改它时，会先留下前一次的样子。'),
    h('div', { class: 'boardList' }, copies.map(copy => h('div', { class: 'kept' }, h('span', null, shortDay(copy.day), h('small', null, `${copy.items} 项`)), h('button', { type: 'button', on: { click: async () => {
      closePop(false)
      const answer = await attempt(() => ask('copyBoard', { boardId: id, day: copy.day, name: freeName(name || '白板', `（${shortDay(copy.day)}）`) }))
      if (answer) { putRow(answer.board); await openBoard(answer.board.id) }
    } } }, '恢复成新白板'))))]
}

// ---- 打不开、两处同时改 ----

function showClosed(error) {
  const box = byId('closed')
  box.hidden = false
  if (!error) return fillWith(box, h('p', { class: 'waiting' }, '正在打开…'))
  const lost = app.id && ['unreadable', 'bad_board'].includes(error.code)
  fillWith(box, h('div', { class: 'closedCard' }, icon('warn'), h('h2', null, app.closed), lost && h('p', null, '没有拿空白板顶替，也没有动那份文件。可以再读一次，或者从每日副本恢复。'),
    h('div', { class: 'actions' }, h('button', { type: 'button', class: 'primary', on: { click: () => app.id ? openBoard(app.id) : start() } }, '再读一次'), lost && h('button', { type: 'button', on: { click: async event => {
      const at = event.currentTarget, answer = await attempt(() => ask('copies', { boardId: app.id }))
      if (answer) pop(at, h('div', { class: 'boards', 'data-ui': true }, copyRows(answer.copies, h('header', null, h('b', null, '每日副本')))), { className: 'boardsPop' })
    } } }, '看每日副本'))))
}

function showConflict(code) {
  const notice = byId('notice'), gone = code === 'missing'
  const resolve = copy => replaceCurrent('resolve', async () => {
    let id = gone ? null : app.id
    if (copy) {
      const row = await attempt(() => createBoard(freeName(app.name.replace(/（这里改的）( \d+)?$/, ''), '（这里改的）'), app.board, copySource()))
      if (!row) return
      id = row.id
    }
    notice.hidden = true
    Object.assign(saver, { dirty: false, problem: null })
    await (id ? openBoard(id) : start())
  })
  fillWith(notice, icon('warn'), h('span', null, gone ? '这块白板在别处删掉了，这里的改动没有地方存。' : '这块白板在别处改过，这里的改动还没存。'),
    h('button', { type: 'button', on: { click: () => resolve(false) } }, gone ? '不要这些改动' : '用那边的'),
    h('button', { type: 'button', class: 'primary', on: { click: () => resolve(true) } }, '把我这份另存为新白板'))
  notice.hidden = false
}

// ---- 查看图片和文件 ----

let viewerBack = null
function openViewer(card) {
  if (!card.asset) return
  finishEditing()
  const box = byId('viewer'), body = h('div', { class: 'viewerBody' }, h('p', { class: 'waiting' }, '正在打开…')), note = h('p', { class: 'small' })
  viewerBack = document.activeElement
  fillWith(box, h('header', null, h('div', null, h('h2', null, card.title || card.name || KINDS[card.kind].name), note), iconButton('close', '关上', closeViewer)), body)
  box.hidden = false
  document.querySelector('.app').inert = true
  box.setAttribute('aria-label', `查看${KINDS[card.kind].name}：${nameOf(card)}`)
  box.querySelector('button').focus()
  const load = card.kind === 'image'
    ? assetUrl(card.asset).then(url => { const image = h('img', { src: url, alt: nameOf(card), title: '点一下换成原大小', on: { click: () => image.classList.toggle('full') } }); return { view: image, note: [card.name, card.bytes && sizeText(card.bytes)].filter(Boolean).join(' · ') } })
    : receive('readAsset', { asset: card.asset }).then(({ bytes }) => previewFile(card.name || card.asset, bytes))
  load.then(({ view, note: words }) => { fillWith(body, view); note.textContent = words }, error => fillWith(body, nothing(error.code === 'missing' ? '这份文件不在这台电脑上。' : inWords(error))))
}
function closeViewer() {
  byId('viewer').hidden = true
  byId('viewer').replaceChildren()
  document.querySelector('.app').inert = false
  ;(viewerBack?.isConnected ? viewerBack : stage).focus({ preventScroll: true })
}
byId('viewer').addEventListener('keydown', event => {
  if (event.key !== 'Tab') return
  const all = [...byId('viewer').querySelectorAll('button,iframe')], last = all.at(-1)
  if (event.shiftKey ? document.activeElement === all[0] : document.activeElement === last) { event.preventDefault(); (event.shiftKey ? last : all[0]).focus() }
})

// ---- 放映 ----

let showing = null
function startShow() {
  cancelOp()
  finishEditing()
  const steps = inReadingOrder(app.board.frames).map(frame => ({ id: frame.id, name: nameOf(frame), box: boxOf(frame) })), all = everything()
  if (!all) return say('白板还是空的，没有可以放映的。')
  if (!steps.length) steps.push({ id: '', name: app.name, box: all })
  closePop(false)
  pick([])
  showing = { steps, at: 0, back: { ...view } }
  // S-3。放映时仍可平移，但卡片内按钮不接收点击或键盘焦点。
  world.inert = true
  document.body.classList.add('showing')
  byId('showBar').hidden = false
  goShow(0)
  stage.focus({ preventScroll: true })
}

function goShow(at) {
  const { steps } = showing
  showing.at = at = Math.max(0, Math.min(steps.length - 1, at))
  const { id, name, box } = steps[at], frame = itemOf(id)
  fit({ x: box.x, y: box.y, w: box.w, h: box.h }, { min: MIN_SCALE, max: 2, pad: 32 })
  for (const [key, { el }] of nodes) { const item = itemOf(key); el.classList.toggle('aside', !!frame && item !== frame && !(item && inside(frame, boxOf(item).x + boxOf(item).w / 2, boxOf(item).y + boxOf(item).h / 2))) }
  const bar = byId('showBar'), place = placeIn(bar)
  fillWith(bar, iconButton('left', '上一屏', () => goShow(at - 1), { disabled: at === 0 }), h('span', { 'aria-live': 'polite' }, h('b', null, name), h('small', null, `${at + 1} / ${steps.length}`)),
    iconButton('right', '下一屏', () => goShow(at + 1), { 'data-next': true, disabled: at === steps.length - 1 }), h('button', { type: 'button', class: 'quiet', 'data-key': 'end', on: { click: endShow } }, '结束放映'))
  focusAt(bar, place)
}

function endShow() {
  const { back } = showing
  showing = null
  world.inert = false
  document.body.classList.remove('showing')
  byId('showBar').hidden = true
  for (const { el } of nodes.values()) el.classList.remove('aside')
  look(back)
  drawNow()
  stage.focus({ preventScroll: true })
}

function showKey(event) {
  const to = { ArrowRight: 1, ArrowDown: 1, PageDown: 1, ' ': 1, Enter: 1, ArrowLeft: -1, ArrowUp: -1, PageUp: -1, Home: -1e4, End: 1e4 }[event.key]
  if (event.key === 'Escape') { event.preventDefault(); endShow() }
  else if (to && !([' ', 'Enter'].includes(event.key) && event.target.closest?.('button'))) { event.preventDefault(); goShow(showing.at + to) }
}

// ---- 起手的白板 ----

function exampleBoard() {
  const at = n => addDays(today(), n)
  return cleanBoard({
    frames: [
      { id: 'ideas', x: 0, y: 0, w: 900, h: 500, title: '先把想法摊开', note: '双击空白处写卡片，选中按 Tab 接下级', color: 'green' },
      { id: 'steps', x: 940, y: 0, w: 560, h: 500, title: '再理清步骤', note: '点节点边上的加号接出下一步', color: 'blue' },
      { id: 'plan', x: 0, y: 540, w: 1500, h: 316, title: '然后安排下去', note: '拖动甘特图上的条改日期', color: 'amber' }
    ],
    cards: [
      { id: 'root', kind: 'card', x: 32, y: 250, w: 200, title: '办一次社区读书会', body: '' },
      { id: 'book', kind: 'card', x: 300, y: 72, w: 260, parentId: 'root', color: 'green', title: '选书', body: '大家投票，票数最多的那本', status: 'confirmed', owner: '组织者', decision: { text: '先读一本短篇小说集，两周读完', by: '组织者', at: at(-1) } },
      { id: 'room', kind: 'card', x: 300, y: 280, w: 260, parentId: 'root', color: 'amber', title: '场地', body: '社区活动室周末借得到吗？', status: 'open', owner: '联络人' },
      { id: 'news', kind: 'card', x: 300, y: 402, w: 260, parentId: 'root', color: 'violet', title: '通知', status: 'discussing' },
      { id: 'post', kind: 'card', x: 624, y: 417, w: 240, parentId: 'news', title: '海报贴在哪几处' },
      { id: 'tip', kind: 'note', x: 624, y: 72, w: 240, color: 'teal', body: '右上角的「待定」会列出还没定的卡片。\n\n- [x] 正文支持 **Markdown**\n- [ ] 点方框试试' },
      { id: 'sign', kind: 'flow', shape: 'start', x: 1130, y: 84, w: 180, title: '收集报名' },
      { id: 'enough', kind: 'flow', shape: 'decision', x: 1120, y: 200, w: 200, title: '够八个人吗' },
      { id: 'go', kind: 'flow', shape: 'step', x: 1290, y: 392, w: 180, title: '订场地，发通知' },
      { id: 'wait', kind: 'flow', shape: 'exception', x: 972, y: 392, w: 180, title: '延后一周再看' },
      { id: 'rooms', kind: 'table', x: 32, y: 612, w: 440, title: '场地对比', cols: ['地方', '能坐', '状态'], rows: [['社区活动室', '20 人', '待确认'], ['街角咖啡馆', '12 人', '已确认'], ['线上', '不限', '备用']] },
      { id: 'jobs', kind: 'todo', x: 504, y: 612, w: 320, title: '要做的事', items: [{ text: '问活动室哪天空着', priority: 'P0', owner: '联络人', due: at(1), from: 'room' }, { text: '做一张海报', priority: 'P1', due: at(4) }, { text: '建一个群', done: true }] },
      { id: 'days', kind: 'gantt', x: 856, y: 612, w: 612, title: '排期', items: [{ title: '报名', start: at(0), end: at(6), percent: 30, status: 'doing' }, { title: '读书', start: at(5), end: at(18), status: 'todo' }, { title: '聚会', start: at(19), end: at(19), status: 'todo' }] }
    ],
    edges: [{ id: 'e1', from: 'sign', to: 'enough' }, { id: 'e2', from: 'enough', to: 'go', label: '够' }, { id: 'e3', from: 'enough', to: 'wait', label: '不够', dashed: true }]
  }).board
}

function planBoard() {
  const at = n => addDays(today(), n)
  return cleanBoard({
    frames: [{ id: 'why', x: 0, y: 0, w: 900, h: 300, title: '为什么做', color: 'green' }, { id: 'when', x: 0, y: 340, w: 900, h: 260, title: '几个关键的日子', color: 'blue' }, { id: 'who', x: 0, y: 640, w: 900, h: 460, title: '谁在什么时候做什么', color: 'amber' }],
    cards: [
      { id: 'goal', kind: 'card', x: 32, y: 72, w: 264, title: '做成以后', body: '谁能做到以前做不到的什么事？', status: 'open' },
      { id: 'scope', kind: 'card', x: 318, y: 72, w: 264, title: '这次不做', body: '写下来，免得后来又加进去。' },
      { id: 'risk', kind: 'card', x: 604, y: 72, w: 264, title: '最可能卡在哪儿', body: '谁先去试一下？', status: 'open' },
      { id: 'marks', kind: 'timeline', x: 32, y: 404, w: 836, title: '', items: [{ date: shortDay(at(0)), title: '开始', status: 'doing' }, { date: shortDay(at(7)), title: '方案定下来' }, { date: shortDay(at(21)), title: '自己人先用' }, { date: shortDay(at(35)), title: '正式开放' }] },
      { id: 'jobs', kind: 'todo', x: 32, y: 712, w: 300, title: '马上要做的', items: [{ text: '定下谁负责', due: at(1) }, { text: '约第一次碰头', due: at(2) }] },
      { id: 'days', kind: 'gantt', x: 356, y: 712, w: 512, title: '排期', items: [{ title: '定方案', start: at(0), end: at(7), status: 'doing' }, { title: '动手做', start: at(8), end: at(20) }, { title: '试用和改', start: at(21), end: at(34) }] }
    ]
  }).board
}
