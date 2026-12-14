import { paintLandscape } from './landscape.js'
import { terms, schools, byKey } from './terms.js'
import { scenarios, refusals } from './scenarios.js'
import { term, play, wire, burst } from './fx.js'

const $ = s => document.querySelector(s)
const el = (tag, cls, text) => {
  const n = document.createElement(tag)
  if (cls) n.className = cls
  if (text != null) n.textContent = text
  return n
}
const icon = id => {
  const s = document.createElementNS('http://www.w3.org/2000/svg', 'svg')
  s.setAttribute('aria-hidden', 'true')
  s.innerHTML = `<use href="#${id}"/>`
  return s
}
const sleep = ms => new Promise(r => setTimeout(r, ms))
const root = document.documentElement
const layout = $('#layout')
const narrow = matchMedia('(max-width:860px)')

// —— 节气：与 Host 的 season.js 同一算法（本地日历日）。 ——
const names = '小寒 大寒 立春 雨水 惊蛰 春分 清明 谷雨 立夏 小满 芒种 夏至 小暑 大暑 立秋 处暑 白露 秋分 寒露 霜降 立冬 小雪 大雪 冬至'.split(' ')
const coefficients = [5.4055, 20.12, 3.87, 18.73, 5.63, 20.646, 4.81, 20.1, 5.52, 21.04, 5.678, 21.37,
  7.108, 22.83, 7.5, 23.13, 7.646, 23.042, 8.318, 23.438, 7.438, 22.36, 7.18, 21.94]
function boundary(year, index) {
  const y = year - 2000
  const correction = year === 2026 && index === 3 ? -1 : 0
  const day = Math.floor(y * .2422 + coefficients[index]) - Math.floor((index < 4 ? y - 1 : y) / 4) + correction
  return new Date(year, index >> 1, day)
}
const two = n => String(n).padStart(2, '0')
function solarTerm(date = new Date()) {
  let year = date.getFullYear(), index = 23
  while (index >= 0 && date < boundary(year, index)) index--
  if (index < 0) { year--; index = 23 }
  const start = boundary(year, index)
  const next = index === 23 ? boundary(year + 1, 0) : boundary(year, index + 1)
  const last = new Date(next.getFullYear(), next.getMonth(), next.getDate() - 1)
  const label = d => two(d.getMonth() + 1) + '.' + two(d.getDate())
  return { index, name: names[index], range: label(start) + ' – ' + label(last) }
}
function drawDial(index) {
  const dial = $('#termDial')
  let html = ''
  for (let i = 0; i < 24; i++) {
    const on = i === index
    html += `<path d="${on ? 'M18 1v8' : i % 6 === 5 ? 'M18 2v5' : 'M18 2v2.5'}" transform="rotate(${(i + 1) * 15} 18 18)"${on ? ' class="now"' : ''}/>`
  }
  dial.innerHTML = html + '<circle cx="18" cy="18" r="4.5"/>'
}
// 与 landscape.js 同一组季色：春青瓷、夏孔雀石、秋赭、冬石板。第三色为赭点。
const palettes = [['#55796c', '#95b6a7', '#b78672'], ['#356662', '#7aa9a4', '#a88b58'],
  ['#79634e', '#c0a88e', '#aa5935'], ['#465c70', '#96abba', '#af744d']]
const today = solarTerm()
let preview = null
function paint() {
  const now = solarTerm(), dark = root.dataset.theme === 'dark'
  const t = preview == null ? now : { index: preview, name: names[preview], range: now.index === preview ? now.range : '' }
  $('#termName').textContent = t.name
  $('#termDates').textContent = t.range
  $('#almanac').toggleAttribute('data-preview', preview != null && preview !== now.index)
  const [day, night, ochre] = palettes[Math.floor(((t.index + 22) % 24) / 6)]
  root.style.setProperty('--ochre', dark ? '#d8c5a2' : ochre)
  root.style.setProperty('--mist', dark ? day : night)
  drawDial(t.index)
  const tone = paintLandscape($('#terrain'), t.index, dark, 'terrain')
  root.style.setProperty('--tone', tone || '#7b919b')
  paintLandscape($('#railPainting'), t.index, dark, 'rail')
  paintLandscape($('#horizon canvas'), t.index, dark, 'view')
}

// —— 视图切换 ——
const views = ['home', 'thread', 'lexicon']
function show(view, title) {
  for (const v of views) $('#' + v).hidden = v !== view
  $('#dock').hidden = view === 'lexicon'
  $('#title').textContent = title
  layout.classList.toggle('home', view === 'home')
  if (narrow.matches) layout.classList.remove('railOpen')
}

// —— 任务栏 ——
const state = {}
function renderTasks() {
  const nav = $('#tasks')
  nav.replaceChildren(...scenarios.map(s => {
    const b = el('button')
    b.dataset.id = s.id
    b.dataset.state = state[s.id] || 'idle'
    b.append(el('span', 'dot'), el('span', null, s.label))
    b.onclick = () => run(s)
    return b
  }))
}
function markTask(id) {
  for (const b of $('#tasks').children) b.setAttribute('aria-current', String(b.dataset.id === id))
}

// —— 辔记 ——
const cols = ['事实', '规则', '建议', '实得']
let serial = 6
function resetLedger(meta) {
  $('#ledgerMeta').textContent = meta
  $('#columns').replaceChildren(...cols.map(c => {
    const sec = el('section', 'col')
    sec.dataset.col = c
    sec.append(el('h3', null, c), el('ol'), el('p', 'empty', '尚无'))
    return sec
  }))
}
function ledgerAdd(col, text, keys = []) {
  const sec = $(`#columns [data-col="${col}"]`)
  if (!sec) return
  sec.querySelector('.empty')?.remove()
  const li = el('li')
  if (keys.length) {
    const t = el('span', 'terms')
    for (const k of keys) t.append(term(k))
    li.append(t)
  }
  li.append(el('span', null, text))
  sec.querySelector('ol').append(li)
  if (!$('#ledger').hidden) li.querySelectorAll('.term').forEach((t, i) => burst(t, i * 200))
}

// —— 一轮对话 ——
let token = 0
const thread = $('#thread')
function scrollEnd() { thread.scrollTo({ top: thread.scrollHeight, behavior: 'smooth' }) }
function gutter(keys = []) {
  const g = el('div', 'gutter')
  for (const k of keys) g.append(term(k))
  return g
}
function stagger(node, base = 120) {
  node.querySelectorAll('.term').forEach((t, i) => burst(t, base + i * 260))
}
async function typing(agent, ms, my) {
  const t = el('div', 'typing')
  for (let i = 0; i < 3; i++) { const d = el('i'); d.style.setProperty('--i', i); t.append(d) }
  agent.append(t)
  layout.classList.add('thinking')
  scrollEnd()
  await sleep(ms)
  t.remove()
  layout.classList.remove('thinking')
  return my === token
}
function userTurn(text) {
  const u = el('article', 'turn user')
  u.append(el('p', null, text))
  thread.append(u)
}
function agentTurn() {
  const a = el('article', 'turn agent')
  const who = el('div', 'who')
  who.innerHTML = $('.reinsMark').outerHTML
  who.append('六辔')
  a.append(who)
  thread.append(a)
  return a
}
function addStep(agent, s) {
  const step = el('div', 'step')
  const g = gutter(s.t)
  const body = el('div', 'body')
  body.append(el('p', null, s.p))
  if (s.ghost) {
    const gh = el('div', 'ghost')
    const why = el('span', 'why')
    why.append(term(s.ghost.t), el('span', null, s.ghost.why))
    gh.append(el('span', 'label', '普通做法'), el('s', null, s.ghost.p), why)
    body.append(gh)
  }
  step.append(g, body)
  agent.append(step)
  stagger(step)
  if (s.led) ledgerAdd(s.led[0], s.led[1], s.t)
  scrollEnd()
}

async function run(s, typed) {
  const my = ++token
  show('thread', s.label)
  markTask(s.id)
  state[s.id] = 'live'
  thread.replaceChildren()
  resetLedger(`题号 L-${String(++serial).padStart(2, '0')} · 规则版 0.3 · 事实版 1 · 可脱机重放`)
  userTurn(typed || s.prompt)
  const agent = agentTurn()
  if (!await typing(agent, 900, my)) return
  const route = el('div', 'route')
  route.append(gutter(s.route.t), el('p', null, s.route.p))
  agent.append(route)
  stagger(route)
  ledgerAdd('规则', '选路：' + s.route.t.join(' · '), s.route.t)
  for (const step of s.steps) {
    if (!await typing(agent, 650 + step.p.length * 9, my)) return
    addStep(agent, step)
  }
  if (!await typing(agent, 500, my)) return
  if (s.card) {
    const c = el('div', 'cardDraft', s.card)
    c.append(el('small', null, `草稿 · ${[...s.card].length} 字（含标点）`))
    agent.append(c)
  }
  const ask = el('div', 'ask')
  const actions = el('div', 'actions')
  const yes = el('button', 'primary', s.ask.yes)
  const no = el('button', 'secondary', s.ask.no)
  actions.append(yes, no)
  ask.append(el('p', null, s.ask.q), actions)
  agent.append(ask)
  scrollEnd()
  yes.focus({ preventScroll: true })
  const answer = await new Promise(r => { yes.onclick = () => r(true); no.onclick = () => r(false) })
  if (my !== token) return
  ask.classList.add('answered')
  ask.append(el('p', 'answer', answer ? '你同意了：' + s.ask.yes + '。' : '你选择了：' + s.ask.no + '。'))
  if (!answer) {
    if (!await typing(agent, 500, my)) return
    const p = el('div', 'step')
    const b = el('div', 'body')
    b.append(el('p', null, '好的，什么都没有改。上面的推演和撤回条件都留在辔记里，随时可以接着来。'))
    p.append(gutter(['六辔']), b)
    agent.append(p)
    stagger(p)
    state[s.id] = 'idle'
    renderTasks(); markTask(s.id)
    return
  }
  ledgerAdd('实得', '用户批准：' + s.ask.yes)
  const list = el('ol', 'receipts')
  agent.append(list)
  for (const r of s.receipts) {
    if (!await typing(agent, 700, my)) return
    const li = el('li', 'receipt ' + (r.ok ? 'ok' : 'open'))
    li.append(icon(r.ok ? 'i-done' : 'i-wait'), el('span', null, r.p))
    if (r.t) for (const k of r.t) li.append(term(k))
    list.append(li)
    stagger(li)
    ledgerAdd('实得', (r.ok ? '已测 · ' : '未验 · ') + r.p, r.t || [])
    scrollEnd()
  }
  if (!await typing(agent, 800, my)) return
  const d = el('dl', 'deliver')
  for (const [cls, label, text] of [['result', '结果', s.deliver.result], ['basis', '依据', s.deliver.basis],
    ['open', '还不确定', s.deliver.open], ['you', '要你做什么', s.deliver.you]]) {
    const row = el('div', cls)
    row.append(el('dt', null, label), el('dd', null, text))
    d.append(row)
  }
  const step = el('div', 'step')
  const b = el('div', 'body')
  b.append(d)
  step.append(gutter(s.deliver.t), b)
  agent.append(step)
  stagger(step)
  ledgerAdd('实得', '交付：' + s.deliver.result, s.deliver.t)
  state[s.id] = 'done'
  renderTasks(); markTask(s.id)
  scrollEnd()
}

async function respond(text) {
  const my = ++token
  show('thread', '新任务')
  markTask(null)
  thread.replaceChildren()
  userTurn(text)
  const agent = agentTurn()
  const refuse = refusals.find(r => r.keys.some(k => text.includes(k)))
  resetLedger(`题号 L-${String(++serial).padStart(2, '0')} · 规则版 0.3`)
  if (!await typing(agent, 900, my)) return
  const step = el('div', 'step refusal')
  const b = el('div', 'body')
  if (refuse) {
    b.append(el('p', null, `这是${refuse.what}方面的决定。六辔不对这类事用任何术，也不替你拿主意。`),
      el('p', null, '我可以把你已经知道的事实整理清楚，由你或有资质的专业人士来判断。'))
    step.append(gutter(['不入术']), b)
    ledgerAdd('规则', `门槛：${refuse.what} → 不入术，不提供建议`, ['不入术'])
  } else {
    b.append(el('p', null, '这件事眼下没有需要分开的解释，现成的规则就能决定下一步，我按普通方法处理，不动用章法。'),
      el('p', null, '原型里只演示了左侧七道题。换一种说法，或直接选一道试试。'))
    step.append(gutter(['立问']), b)
    ledgerAdd('规则', '门槛：现成判据已能决定 → 普通方法', ['立问'])
  }
  agent.append(step)
  stagger(step)
}

function classify(text) {
  let best = null, score = 0
  for (const s of scenarios) {
    const n = s.keys.filter(k => text.toLowerCase().includes(k.toLowerCase())).length
    if (n > score) { best = s; score = n }
  }
  return best
}

// —— 术语谱 ——
function renderLexicon() {
  const wrap = $('#lexGroups')
  wrap.replaceChildren(...schools.map(([key, title]) => {
    const g = el('section', 'lexGroup')
    g.append(el('h3', null, title))
    const grid = el('div', 'lexGrid')
    for (const t of terms.filter(t => t.school === key)) {
      const c = el('article', 'lexCard')
      c.append(term(t.k), el('p', null, t.plain), el('small', null, t.src))
      grid.append(c)
    }
    g.append(grid)
    return g
  }))
}
function openLexicon() {
  token++
  layout.classList.remove('thinking')
  markTask(null)
  show('lexicon', '术语谱')
  const all = [...$('#lexicon').querySelectorAll('.term')]
  all.slice(0, 18).forEach((t, i) => burst(t, 200 + i * 110))
}

// —— 词卡 ——
const card = $('#card')
let cardFor = null
document.addEventListener('click', e => {
  const t = e.target.closest('.term')
  if (!t) return
  const d = byKey[t.dataset.term]
  if (!d) return
  if (cardFor === t && card.matches(':popover-open')) { card.hidePopover(); return }
  cardFor = t
  $('#cardTerm').textContent = d.k
  $('#cardSchool').textContent = schools.find(s => s[0] === d.school)?.[1] || ''
  $('#cardPlain').textContent = d.plain
  $('#cardNote').textContent = d.note
  $('#cardSrc').textContent = d.src
  card.showPopover()
  const r = t.getBoundingClientRect(), w = card.offsetWidth, h = card.offsetHeight
  const left = Math.max(10, Math.min(innerWidth - w - 10, r.left))
  const below = r.bottom + 8 + h < innerHeight
  card.style.left = left + 'px'
  card.style.top = (below ? r.bottom + 8 : Math.max(10, r.top - h - 8)) + 'px'
})
card.addEventListener('toggle', e => { if (e.newState === 'closed' && cardFor) { cardFor.focus({ preventScroll: true }); cardFor = null } })

// —— 开关 ——
function toggle(btn, on) {
  btn.setAttribute('aria-pressed', String(on))
}
$('#toggleMethod').onclick = e => {
  const on = e.currentTarget.getAttribute('aria-pressed') !== 'true'
  toggle(e.currentTarget, on)
  thread.classList.toggle('noMethod', !on)
}
$('#toggleCompare').onclick = e => {
  const on = e.currentTarget.getAttribute('aria-pressed') !== 'true'
  toggle(e.currentTarget, on)
  thread.classList.toggle('compare', on)
  if (on) thread.querySelectorAll('.ghost .term').forEach((t, i) => burst(t, i * 200))
}
// 中等宽度放不下三栏：辔记打开时任务栏让位，反之亦然。
const middle = matchMedia('(min-width:861px) and (max-width:1199px)')
function setLedger(open) {
  if (open && middle.matches) setRail(false)
  $('#ledger').hidden = !open
  layout.classList.toggle('ledgerOpen', open)
  toggle($('#toggleLedger'), open)
  if (open) $('#ledger').querySelectorAll('.term').forEach((t, i) => setTimeout(() => play(t), i * 80))
}
$('#toggleLedger').onclick = () => setLedger($('#ledger').hidden)
$('#closeLedger').onclick = () => { setLedger(false); $('#toggleLedger').focus() }
function setRail(open) {
  if (open && middle.matches && !$('#ledger').hidden) setLedger(false)
  if (narrow.matches) layout.classList.toggle('railOpen', open)
  else layout.classList.toggle('railClosed', !open)
  $('#showRail').hidden = narrow.matches ? false : open
}
$('#hideRail').onclick = () => { setRail(false); $('#showRail').focus() }
$('#showRail').onclick = () => setRail(narrow.matches ? !layout.classList.contains('railOpen') : true)
narrow.addEventListener('change', () => { layout.classList.remove('railOpen', 'railClosed'); setRail(!narrow.matches) })
$('#theme').onclick = () => {
  const dark = root.dataset.theme !== 'dark'
  root.dataset.theme = dark ? 'dark' : 'light'
  $('#theme use').setAttribute('href', dark ? '#i-sun' : '#i-moon')
  paint()
}
$('#toggleEntrance').onclick = e => {
  const on = e.currentTarget.getAttribute('aria-pressed') !== 'true'
  toggle(e.currentTarget, on)
  root.dataset.entrance = on ? 'dazzle' : 'calm'
  const sample = [...document.querySelectorAll('main .term')].filter(t => t.offsetParent).slice(0, 6)
  sample.forEach((t, i) => burst(t, i * 160))
}
// 点节气盘，依次预览下一个节气的季色；转回今天即退出预览。
$('#almanac').onclick = () => {
  const next = ((preview ?? today.index) + 1) % 24
  preview = next === today.index ? null : next
  paint()
  const shown = [...document.querySelectorAll('main .term')].filter(t => t.offsetParent).slice(0, 8)
  shown.forEach((t, i) => burst(t, i * 120))
}
$('#newTask').onclick = () => { token++; layout.classList.remove('thinking'); markTask(null); show('home', '新任务'); $('#input').focus() }
$('#openLexicon').onclick = openLexicon
document.addEventListener('pointerdown', e => {
  if (narrow.matches && layout.classList.contains('railOpen') && !e.target.closest('#rail,#showRail')) setRail(false)
})
document.addEventListener('keydown', e => {
  if (e.key === 'Escape' && narrow.matches && layout.classList.contains('railOpen')) setRail(false)
})

// —— 输入 ——
const input = $('#input')
$('#dock').onsubmit = e => {
  e.preventDefault()
  const text = input.value.trim()
  if (!text) { input.focus(); return }
  input.value = ''
  const s = classify(text)
  if (s && !refusals.some(r => r.keys.some(k => text.includes(k)))) run(s, text)
  else respond(text)
}
input.addEventListener('keydown', e => {
  if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); $('#dock').requestSubmit() }
})

// —— 首页 ——
function renderHome() {
  const eyebrow = $('#introTerm')
  eyebrow.append(term('六辔', { tag: 'span' }))
  eyebrow.append(el('span', 'eyebrowText', '在手，循名责实'))
  $('#chips').replaceChildren(...scenarios.slice(0, 5).map(s => {
    const b = el('button', null, s.label)
    b.onclick = () => run(s)
    return b
  }))
  burst(eyebrow.querySelector('.term'), 400)
}

root.dataset.entrance = 'dazzle'
wire(document.body)
paint()
renderTasks()
renderHome()
renderLexicon()
resetLedger('还没有任务。')
setRail(!narrow.matches)
