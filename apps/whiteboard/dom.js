// 思维白板 · 搭界面的小工具：元素、图标、菜单、日期、提示

function h(tag, props, ...children) {
  const el = document.createElement(tag)
  for (const [name, value] of Object.entries(props || {})) {
    if (value == null || value === false) continue
    if (name === 'class') el.className = value
    else if (name === 'on') for (const [type, run] of Object.entries(value)) el.addEventListener(type, run)
    else if (name === 'style') for (const [key, one] of Object.entries(value)) key.startsWith('--') ? el.style.setProperty(key, one) : el.style[key] = one
    else if (name === 'value') el.value = value
    else el.setAttribute(name, value === true ? '' : value)
  }
  return addTo(el, children)
}
// 浏览器自己的 append 会把 false 和 undefined 写成字，所以都从这两个函数走。
function addTo(el, ...children) {
  el.append(...children.flat(Infinity).filter(child => child != null && child !== false))
  return el
}
function fillWith(el, ...children) {
  el.replaceChildren()
  return addTo(el, children)
}

// 16 格的线描图标。界面里不用表情和符号字符，读屏器念的是按钮的名字。
const ICONS = {
  select: 'M3.5 2.5 12.5 7l-4 1.4L7 12.5z',
  card: 'M2.5 3.5h11v9h-11zM5 6.5h6M5 9.5h3.5',
  note: 'M3 2.5h10v7.25L9.75 13H3zM13 9.75H9.75V13',
  text: 'M3.5 5V3.5h9V5M8 3.5v9M6.25 12.5h3.5',
  section: 'M2.5 4.5v-2h2M11.5 2.5h2v2M13.5 11.5v2h-2M4.5 13.5h-2v-2M7 2.5h2M7 13.5h2M2.5 7v2M13.5 7v2',
  link: 'M3 13 12.5 3.5M7 3.5h5.5V9',
  flow: 'M5.25 2h5.5v3h-5.5zM8 5v2.25M8 7.25l3.25 2.9L8 13.05l-3.25-2.9z',
  table: 'M2.5 3h11v10h-11zM2.5 6.25h11M2.5 9.6h11M6.5 3v10',
  todo: 'M2.25 4.5 3.5 5.75 6 3M8.75 4.5h5M2.25 11l1.25 1.25L6 9.5M8.75 11h5',
  timeline: 'M1.5 8h1.75M6.25 8h3.5M12.75 8h1.75M3.25 8a1.5 1.5 0 1 0 3 0 1.5 1.5 0 1 0-3 0M9.75 8a1.5 1.5 0 1 0 3 0 1.5 1.5 0 1 0-3 0M4.75 3v1.5M11.25 11.5V13',
  gantt: 'M2.5 3.25h5v2h-5zM5.5 7h5v2h-5zM8.5 10.75h5v2h-5z',
  image: 'M2.5 3h11v10h-11zM2.5 11.25 5.75 8l2.5 2.5 1.9-1.9 3.35 3.35M10.75 5.75h.01',
  file: 'M4 1.75h5l3.5 3.5v9H4zM9 1.75v3.5h3.5',
  undo: 'M5.5 3 2.5 6l3 3M2.5 6h7a4 4 0 0 1 0 8H7',
  redo: 'M10.5 3l3 3-3 3M13.5 6h-7a4 4 0 0 0 0 8H9',
  plus: 'M8 3v10M3 8h10',
  minus: 'M3 8h10',
  fit: 'M2.5 6V2.5H6M10 2.5h3.5V6M13.5 10v3.5H10M6 13.5H2.5V10',
  search: 'M7 2.5a4.5 4.5 0 1 0 0 9 4.5 4.5 0 1 0 0-9M10.25 10.25l3.25 3.25',
  outline: 'M2.5 3.5h11M5 8h8.5M7.5 12.5h6',
  decide: 'M2.5 3h11v8h-5l-3 2.75V11h-3zM5.5 7l1.75 1.75L10.75 5.25',
  show: 'M2 3h12v8.5H2zM6.75 5.25v4L10 7.25zM6 14h4',
  more: 'M3.1 8a.4.4 0 1 0 .8 0 .4.4 0 1 0-.8 0M7.6 8a.4.4 0 1 0 .8 0 .4.4 0 1 0-.8 0M12.1 8a.4.4 0 1 0 .8 0 .4.4 0 1 0-.8 0',
  close: 'M3.75 3.75l8.5 8.5M12.25 3.75l-8.5 8.5',
  down: 'M4 6l4 4 4-4',
  left: 'M10 4 6 8l4 4',
  right: 'M6 4l4 4-4 4',
  up: 'M4 10l4-4 4 4',
  check: 'M3 8.5 6.25 12 13 4.5',
  trash: 'M2.75 4.25h10.5M6 4.25V2.5h4v1.75M4 4.25l.75 9.25h6.5L12 4.25M6.75 7v4M9.25 7v4',
  copy: 'M5.5 5.5h8v8h-8zM10.5 5.5v-3h-8v8h3',
  lock: 'M3.5 7h9v6.5h-9zM5.25 7V5a2.75 2.75 0 0 1 5.5 0v2',
  unlock: 'M3.5 7h9v6.5h-9zM5.25 7V5a2.75 2.75 0 0 1 5.3-1',
  child: 'M2 5.5h4v5H2zM10 2.5h4v4h-4zM10 9.5h4v4h-4zM6 8h2M10 4.5H8v7h2',
  details: 'M2.5 4.5h5M11.5 4.5h2M9.5 3v3M2.5 11.5h2M8.5 11.5h5M6.5 10v3',
  edit: 'M2.75 13.25l.6-3 7.4-7.4 2.4 2.4-7.4 7.4zM9.25 4.35l2.4 2.4',
  align: 'M2.5 2.5v11M5 4h8.5v2.75H5zM5 9.25h5V12H5z',
  board: 'M2.5 3h11v10h-11zM5 5.75h2.5v2H5zM8.5 8.5H11v2H8.5zM7.5 6.75h2.25V8.5',
  clock: 'M8 2.25a5.75 5.75 0 1 0 0 11.5 5.75 5.75 0 1 0 0-11.5M8 5v3.25l2.25 1.5',
  restore: 'M3 3v3.5h3.5M3.25 6.25A5.25 5.25 0 1 1 3 9.5',
  warn: 'M8 2.25 14.25 13H1.75zM8 6.5v3M8 11.25h.01',
  keys: 'M1.75 4.25h12.5v7.5H1.75zM4.25 6.75h.01M6.75 6.75h.01M9.25 6.75h.01M11.75 6.75h.01M5 9.25h6',
  jump: 'M6 3H3v10h10v-3M9 2.75h4.25V7M13 3 7.5 8.5'
}

function icon(name) {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg')
  const path = document.createElementNS('http://www.w3.org/2000/svg', 'path')
  svg.setAttribute('viewBox', '0 0 16 16')
  svg.setAttribute('class', 'ico')
  svg.setAttribute('aria-hidden', 'true')
  path.setAttribute('d', ICONS[name])
  svg.append(path)
  return svg
}

const IS_MAC = /Mac|iPhone|iPad/.test(navigator.platform)
// 输入法正在选字。WebKit 里确认候选的那一下回车，isComposing 已经变回 false，只剩 229 认得出来。
const composing = event => event.isComposing || event.keyCode === 229

const backToStage = () => document.getElementById('stage').focus({ preventScroll: true })
// 重画一块地方以后，焦点回到原来那个控件，用键盘的人不用从头再走一遍。认的是控件的记号和它在哪一条里，不是第几个：
// 前面多出或少掉一个时，第几个就成了别的按钮。那个控件没了或按不了，就回到画布。
const rowOf = el => el.closest('[data-item]')?.dataset.item
function placeIn(box) {
  const at = document.activeElement
  return box?.contains(at) ? { key: at.dataset.key, row: rowOf(at) } : null
}
function focusAt(box, place) {
  if (!place) return
  const at = place.key && [...box.querySelectorAll('[data-key]')].find(one => one.dataset.key === place.key && rowOf(one) === place.row)
  at && !at.disabled ? at.focus({ preventScroll: true }) : backToStage()
}
// 一块地方要清空或收起来了，焦点还在里面就先交给画布。
const letGo = box => { if (box.contains(document.activeElement)) backToStage() }

// 只有图标的按钮，名字给读屏器和悬停提示。
function iconButton(name, label, run, props = {}) {
  return h('button', { type: 'button', class: 'iconOnly quiet', 'aria-label': label, 'data-tip': label, 'data-key': name, ...props, on: { click: run } }, icon(name))
}

// ---- 浮层：菜单、日历和小表单共用一处，同时只开一个 ----

let popped = null, onPopClose = null

function closePop(returnFocus = true) {
  if (!popped) return
  const { node, back, onClose } = popped
  popped = null
  node.remove()
  onClose?.()
  if (returnFocus) back?.isConnected ? back.focus({ preventScroll: true }) : backToStage()
  onPopClose?.(returnFocus)
}

// at 是一个元素，或者屏幕上的一点 { x, y }。
function pop(at, node, { onClose, className = '' } = {}) {
  closePop(false)
  const back = document.activeElement
  const shell = h('div', { class: `pop ${className}` }, node)
  document.body.append(shell)
  const spot = at instanceof Element ? at.getBoundingClientRect() : new DOMRect(at.x, at.y, 0, 0)
  const gap = at instanceof Element ? 6 : 0
  const { offsetWidth: w, offsetHeight: tall } = shell
  const below = innerHeight - spot.bottom - gap - 8, above = spot.top - gap - 8
  const under = tall <= below || below >= above
  shell.style.maxHeight = `${Math.max(160, under ? below : above)}px`
  shell.style.left = `${Math.max(8, Math.min(innerWidth - w - 8, spot.left))}px`
  shell.style.top = `${under ? spot.bottom + gap : Math.max(8, spot.top - gap - Math.min(tall, above))}px`
  popped = { node: shell, back, onClose, at }
  return shell
}

addEventListener('pointerdown', event => {
  if (popped && !popped.node.contains(event.target) && !(popped.at instanceof Element && popped.at.contains(event.target))) closePop(false)
}, true)

// 一项：{ label, icon, hint, run, checked, danger, disabled, swatch }；'-' 是分隔线；{ heading } 是小标题。
function openMenu(at, items, { label = '菜单', filter = '', onClose } = {}) {
  if (popped?.at === at && at instanceof Element) return closePop()
  const list = h('div', { class: 'menu', role: 'menu', 'aria-label': label })
  const search = filter && h('input', { class: 'menuFilter', type: 'text', placeholder: filter, 'aria-label': filter, autocomplete: 'off', spellcheck: 'false' })
  const fill = () => {
    const wanted = search ? search.value.trim().toLowerCase() : ''
    const shown = items.filter(item => item && (!wanted || item.label?.toLowerCase().includes(wanted) || item.words?.includes(wanted)))
    fillWith(list, ...shown.map(item => item === '-' ? h('hr') : item.heading ? h('p', { class: 'menuHead' }, item.heading)
      : h('button', {
        type: 'button', role: item.checked === undefined ? 'menuitem' : 'menuitemradio', 'aria-checked': item.checked === undefined ? null : String(item.checked),
        class: item.danger ? 'danger' : '', disabled: item.disabled, tabindex: '-1', on: { click: () => { closePop(); item.run() } }
      }, item.swatch !== undefined ? h('span', { class: 'dot', 'data-color': item.swatch }) : item.icon ? icon(item.icon) : h('span', { class: 'noIcon' }),
      h('span', { class: 'menuLabel' }, item.label), item.hint && h('kbd', null, item.hint), item.checked && icon('check'))))
    if (wanted && !shown.length) list.append(h('p', { class: 'menuHead' }, '没有这一项'))
  }
  fill()
  const shell = pop(at, h('div', null, search, list), { onClose, className: 'menuPop' })
  const rows = () => [...list.querySelectorAll('button:not(:disabled)')]
  shell.addEventListener('keydown', event => {
    if (composing(event)) return event.stopPropagation()
    const all = rows(), now = all.indexOf(document.activeElement)
    const go = { ArrowDown: now + 1, ArrowUp: now < 0 ? all.length - 1 : now - 1, Home: search ? null : 0, End: search ? null : all.length - 1 }[event.key]
    if (event.key === 'Escape') { event.preventDefault(); event.stopPropagation(); closePop() }
    else if (event.key === 'Tab') { event.preventDefault(); closePop() }
    else if (go != null && all.length) { event.preventDefault(); all[(go + all.length) % all.length].focus() }
    else if (event.key === 'Enter' && document.activeElement === search) { event.preventDefault(); all[0]?.click() }
    else event.stopPropagation()
  })
  search ? search.addEventListener('input', fill) : null
  ;(search || rows().find(row => row.getAttribute('aria-checked') === 'true') || rows()[0])?.focus({ preventScroll: true })
}

// ---- 日期。浏览器自带的日期框和界面不是一个样子，所以自己画 ----

const pad2 = n => String(n).padStart(2, '0')
const dayText = date => `${date.getFullYear()}-${pad2(date.getMonth() + 1)}-${pad2(date.getDate())}`
const today = () => dayText(new Date())
const isDay = value => /^\d{4}-\d{2}-\d{2}$/.test(value) && dayText(dayOf(value)) === value
function dayOf(value) {
  const [y, m, d] = value.split('-').map(Number)
  return new Date(y, m - 1, d, 12)
}
const addDays = (value, n) => { const date = dayOf(value); date.setDate(date.getDate() + n); return dayText(date) }
const daysBetween = (from, to) => Math.round((dayOf(to) - dayOf(from)) / 864e5)
// 离今天半年以内的不写年份，不会弄错。
const shortDay = value => !isDay(value) ? value : `${Math.abs(daysBetween(today(), value)) < 183 ? '' : `${value.slice(0, 4)} 年 `}${+value.slice(5, 7)} 月 ${+value.slice(8)} 日`

function pickDay(at, value, onPick, { clear = true } = {}) {
  let shown = isDay(value) ? value : today()
  const body = h('div', { class: 'calendar', role: 'dialog', 'aria-label': '选日期' })
  const move = next => { shown = next; paint(); body.querySelector('[data-now]')?.focus({ preventScroll: true }) }
  const month = n => { const date = dayOf(shown); date.setDate(1); date.setMonth(date.getMonth() + n); move(dayText(date)) }
  const choose = day => { closePop(); onPick(day) }
  const paint = () => {
    const first = dayOf(shown.slice(0, 8) + '01'), lead = (first.getDay() + 6) % 7
    const start = addDays(dayText(first), -lead)
    fillWith(body, 
      h('div', { class: 'calendarHead' }, iconButton('left', '上个月', () => month(-1)), h('b', null, `${first.getFullYear()} 年 ${first.getMonth() + 1} 月`), iconButton('right', '下个月', () => month(1))),
      h('div', { class: 'calendarDays' }, [...'一二三四五六日'].map(day => h('span', { class: 'weekday' }, day)),
        Array.from({ length: 42 }, (_, n) => addDays(start, n)).map(day => h('button', {
          type: 'button', class: `day${day.slice(0, 7) === shown.slice(0, 7) ? '' : ' other'}${day === today() ? ' today' : ''}`, tabindex: day === shown ? '0' : '-1',
          'aria-label': shortDay(day), 'aria-pressed': String(day === value), 'data-now': day === shown, on: { click: () => choose(day) }
        }, +day.slice(8)))),
      h('div', { class: 'calendarFoot' }, h('button', { type: 'button', class: 'quiet', on: { click: () => choose(today()) } }, '今天'),
        clear && value && h('button', { type: 'button', class: 'quiet', on: { click: () => choose('') } }, '不要日期')))
  }
  paint()
  body.addEventListener('keydown', event => {
    const step = { ArrowLeft: -1, ArrowRight: 1, ArrowUp: -7, ArrowDown: 7 }[event.key]
    if (event.key === 'Escape') { event.preventDefault(); closePop() }
    else if (step && event.target.classList.contains('day')) { event.preventDefault(); move(addDays(shown, step)) }
    event.stopPropagation()
  })
  pop(at, body)
  body.querySelector('[data-now]').focus({ preventScroll: true })
}

function dayField(value, onPick, { label, empty = '选日期', clear = true } = {}) {
  return h('button', { type: 'button', class: `field pick${value ? '' : ' blank'}`, 'data-key': label, 'aria-label': `${label}：${value ? shortDay(value) : '没选'}`,
    on: { click: event => pickDay(event.currentTarget, value, onPick, { clear }) } }, value ? shortDay(value) : empty)
}

// options：[[值, 名字]]
function choice(value, options, onPick, { label, swatches = false } = {}) {
  const now = options.find(([key]) => key === value) || options[0]
  return h('button', { type: 'button', class: 'field pick', 'data-key': label, 'aria-haspopup': 'menu', 'aria-label': `${label}：${now[1]}`, on: { click: event =>
    openMenu(event.currentTarget, options.map(([key, name]) => ({ label: name, checked: key === value, swatch: swatches ? key : undefined, run: () => onPick(key) })), { label }) } },
  swatches && h('span', { class: 'dot', 'data-color': now[0] }), h('span', null, now[1]), icon('down'))
}

function tick(on, label, onChange, key = 'tick') {
  return h('button', { type: 'button', role: 'checkbox', class: 'tick', disabled: !onChange, 'data-key': key, 'aria-checked': String(!!on), 'aria-label': label, on: { click: event => { event.stopPropagation(); onChange(!on) } } }, icon('check'))
}

// ---- 一句话的提示，读屏器也听得到 ----

let sayTimer = 0
function say(text, action) {
  const bar = document.getElementById('say')
  clearTimeout(sayTimer)
  letGo(bar)
  fillWith(bar, h('span', null, text), action && h('button', { type: 'button', on: { click: () => { hush(); action.run() } } }, action.label))
  bar.hidden = false
  sayTimer = setTimeout(hush, action ? 9000 : 4500)
}
function hush() {
  const bar = document.getElementById('say')
  clearTimeout(sayTimer)
  letGo(bar)
  bar.hidden = true
}

// 网页沙箱不给用剪贴板接口，所以走浏览器自己的复制命令。
function copyText(text) {
  const box = h('textarea', { class: 'offscreen', readonly: true, 'aria-hidden': 'true', value: text })
  const back = document.activeElement
  document.body.append(box)
  box.select()
  let done = false
  try { done = document.execCommand('copy') } catch { /* 下面按没复制成处理 */ }
  box.remove()
  back?.focus?.({ preventScroll: true })
  return done
}

// ---- 悬停或用键盘走到时，说一句这个按钮是什么 ----

let tipTimer = 0
function showTip(target) {
  const tip = document.getElementById('tip')
  clearTimeout(tipTimer)
  tip.hidden = true
  if (!target || popped) return
  tipTimer = setTimeout(() => {
    if (!target.getClientRects().length || popped) return // 等的这一会儿里按钮可能已经收起来了
    tip.textContent = target.dataset.tip
    tip.hidden = false
    const spot = target.getBoundingClientRect(), below = spot.top < 80
    tip.style.left = `${Math.max(8, Math.min(innerWidth - tip.offsetWidth - 8, spot.left + spot.width / 2 - tip.offsetWidth / 2))}px`
    tip.style.top = `${below ? spot.bottom + 8 : spot.top - tip.offsetHeight - 8}px`
  }, 450)
}
addEventListener('pointerover', event => { if (event.pointerType !== 'touch') showTip(event.target.closest?.('[data-tip]')) })
for (const kind of ['pointerdown', 'keydown']) addEventListener(kind, () => showTip(null), true)
addEventListener('focusin', event => showTip(event.target.matches(':focus-visible') ? event.target.closest('[data-tip]') : null))
