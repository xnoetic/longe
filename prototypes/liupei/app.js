import { paintLandscape } from './landscape.js'
import { terms, schools, byKey } from './terms.js'
import { scenarios, refusals } from './scenarios.js'
import { start, move, suggest } from './playback.js'
import { term, play, wire, burst } from './fx.js'

const $ = s => document.querySelector(s)
const el = (tag, cls, text) => {
  const n = document.createElement(tag)
  if (cls) n.className = cls
  if (text != null) n.textContent = text
  return n
}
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
function resetLedger(meta) {
  $('#ledgerMeta').textContent = meta
  $('#columns').scrollTop = 0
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

// —— 静态回放。记录检查结论与出处，不模拟后台实时运行。 ——
const thread = $('#thread')
const phaseName = {
  playing: '播放中', paused: '已暂停', waiting: '等你选择',
  done: '副本已核对', draft: '草稿', pending: '仍待核实', stopped: '已停止'
}
let current = null
let timer
let agent
let follow = true

function updateScroll() {
  follow = thread.scrollHeight - thread.scrollTop - thread.clientHeight < 32
  $('#latest').hidden = !current || follow
}
thread.addEventListener('scroll', updateScroll)
new ResizeObserver(updateScroll).observe(thread)
function scrollEnd() {
  if (follow) thread.scrollTop = thread.scrollHeight
  updateScroll()
}
$('#latest').onclick = () => { follow = true; scrollEnd(); thread.focus({ preventScroll: true }) }

function gutter(keys = []) {
  const g = el('div', 'gutter')
  for (const k of keys) g.append(term(k))
  return g
}
function stagger(node, base = 120) {
  node.querySelectorAll('.term').forEach((t, i) => burst(t, base + i * 260))
}
function userTurn(text, caption = '模拟提问') {
  const u = el('article', 'turn user')
  if (caption) u.append(el('small', null, caption))
  u.append(el('p', null, text))
  thread.append(u)
  agent = null
}
function agentTurn() {
  const a = el('article', 'turn agent')
  const who = el('div', 'who')
  who.append($('.reinsMark').cloneNode(true), '六辔')
  a.append(who)
  thread.append(a)
  return a
}
function addStep(keys, item) {
  const step = el('div', 'step')
  const body = el('div', 'body')
  body.append(item)
  step.append(gutter(keys), body)
  agent.append(step)
  stagger(step)
}

// 每条记录都是简短的操作摘要。展开时暂停，阅读旧记录时不自动跳走。
function checkRow(event) {
  const row = el('details', 'check')
  const label = el('summary')
  const problem = ['撤回', '未通过', '未复现', '缺证', '超时'].includes(event.status)
  if (problem) row.classList.add('setback')
  label.append(el('span', 'checkStatus', event.status), el('span', 'checkTitle', event.title))
  const info = el('dl', 'evidence')
  const detail = [['材料', event.source], ['怎么验', event.rule], ['观察', event.observed], ['影响', event.decision]]
  for (const [title, content] of detail) {
    info.append(el('dt', null, title), el('dd', null, content))
  }
  row.append(label, info)
  row.ontoggle = () => {
    if (!thread.contains(row)) return
    if (!row.open) { updateScroll(); return }
    updateScroll()
    if (current?.phase === 'playing') advance('pause')
    const rect = row.getBoundingClientRect(), viewport = thread.getBoundingClientRect()
    if (rect.bottom > viewport.bottom) {
      thread.scrollTop += Math.min(Math.max(0, rect.top - viewport.top - 10), rect.bottom - viewport.bottom + 12)
    }
  }
  const block = el('div', 'checkBlock')
  block.append(row)
  if (problem || event.status === '改道') block.append(el('p', 'revisionNote', event.decision))
  if (event.alternative) {
    const compare = el('div', 'ghost')
    compare.append(el('span', 'label', '另一种做法'), el('span', null, event.alternative))
    block.append(compare)
  }
  return block
}

function decision(event) {
  const panel = el('div', 'ask')
  const actions = el('div', 'actions')
  panel.append(el('p', null, event.text), actions)
  const pending = current
  for (const label of Object.keys(event.paths)) {
    const button = el('button', 'secondary', label)
    button.onclick = () => {
      if (current !== pending) return
      actions.remove()
      panel.classList.add('answered')
      userTurn(label, '你的选择')
      ledgerAdd('事实', '本次选择 · ' + label)
      follow = true
      advance('answer', label)
      thread.focus({ preventScroll: true })
    }
    actions.append(button)
  }
  return panel
}
function delivery(event) {
  const result = el('dl', 'deliver')
  for (const [cls, title, content] of [['result', '结果', event.result], ['basis', '依据', event.basis],
    ['open', '还不确定', event.open], ['you', '下一步', event.next]]) {
    const row = el('div', cls)
    row.append(el('dt', null, title), el('dd', null, content))
    result.append(row)
  }
  return result
}
function renderEvent(event) {
  if (event.kind === 'reply') {
    userTurn(event.text, '模拟补充')
    ledgerAdd('事实', '补充 · ' + event.text)
    return
  }
  if (!agent) agent = agentTurn()
  switch (event.kind) {
    case 'say':
      addStep(event.terms, el('p', null, event.text))
      ledgerAdd('建议', event.text, event.terms)
      break
    case 'check':
      addStep(event.terms, checkRow(event))
      ledgerAdd('事实', event.source)
      ledgerAdd('实得', event.status + ' · ' + event.observed)
      ledgerAdd('规则', event.rule, event.terms)
      ledgerAdd('建议', event.decision)
      break
    case 'draft': {
      const sample = el('div', 'cardDraft')
      sample.append(el('small', null, event.title), el('p', null, event.text))
      agent.append(sample)
      ledgerAdd('建议', event.title + ' · ' + event.text)
      break
    }
    case 'ask':
      agent.append(decision(event))
      break
    case 'finish':
      addStep(['循名责实'], delivery(event))
      ledgerAdd('实得', event.result + ' ' + event.open, ['循名责实'])
      break
  }
}

function paintPlayback() {
  const { scene, phase } = current
  const able = phase === 'playing' || phase === 'paused'
  $('#pause').textContent = phase === 'paused' ? '继续' : '暂停'
  for (const id of ['pause', 'next', 'skip']) $('#' + id).hidden = !able
  const status = '模拟回放 · ' + phaseName[phase]
  if ($('#playState').textContent !== status) $('#playState').textContent = status
  const task = $('#tasks button[aria-current=true]')
  if (task) {
    task.dataset.state = phase
    task.setAttribute('aria-label', scene.label + '，' + phaseName[phase])
  }
  if (!able && phase !== 'waiting') state[scene.id] = phase
  if (phase === 'waiting' && document.activeElement === document.body && follow) {
    thread.querySelector('.ask .actions button')?.focus({ preventScroll: true })
  }
  scrollEnd()
}
function schedule() {
  clearTimeout(timer)
  if (current?.phase !== 'playing') return
  const frame = current
  timer = setTimeout(() => {
    if (frame === current) advance('tick')
  }, frame.events[frame.index]?.kind === 'reply' ? 2300 : 1650)
}
function advance(action, answer) {
  if (!current) return
  const next = move(current, action, answer)
  if (next === current) return
  current = next
  if (action === 'tick' || action === 'step') renderEvent(current.events[current.index - 1])
  paintPlayback()
  schedule()
}
function clearPlayback() {
  clearTimeout(timer)
  current = null
  follow = true
  thread.replaceChildren()
  agent = null
  $('#transport').hidden = true
  $('#composer').hidden = false
  updateScroll()
  renderTasks()
  resetLedger('还没有任务。')
}
function run(scene) {
  clearPlayback()
  show('thread', scene.label)
  markTask(scene.id)
  delete state[scene.id]
  current = start(scene)
  $('#composer').hidden = true
  $('#transport').hidden = false
  resetLedger('模拟记录 · ' + scene.label + ' · 未连接真实系统')
  ledgerAdd('事实', scene.prompt)
  userTurn(scene.prompt)
  advance('tick')
  $('#title').focus({ preventScroll: true })
}
$('#pause').onclick = () => advance(current?.phase === 'paused' ? 'resume' : 'pause')
$('#next').onclick = () => { follow = true; advance('step') }
$('#skip').onclick = () => {
  follow = true
  while (current && ['paused', 'playing'].includes(current.phase)) {
    const before = current
    advance('step')
    if (before === current) break
  }
  const target = thread.querySelector('.ask .actions button') || thread
  target.focus({ preventScroll: true })
}
$('#replay').onclick = () => { if (current) run(current.scene) }
$('#changeTask').onclick = () => $('#newTask').click()

function respond(text) {
  clearPlayback()
  show('thread', '查找示例')
  userTurn(text, '')
  agent = agentTurn()
  const refuse = refusals.find(r => r.keys.some(k => text.includes(k)))
  if (refuse) {
    addStep(['不入术'], el('p', null, '这是' + refuse.what + '方面的决定。这里不用术数判断，也不会代你决定。'))
    resetLedger('仅匹配本地示例')
    ledgerAdd('规则', '不入术 · ' + refuse.what, ['不入术'])
  } else {
    const suggestions = suggest(text, scenarios)
    addStep([], el('p', null, suggestions.length
      ? '找到了相近的模拟会话。点选后会播放示例自己的材料和结果，没有读取你的文件。'
      : '没有匹配的示例。这里只能回放预写的会话。可以修改关键词，或从下面选一段。'))
    const list = el('div', 'actions matches')
    for (const scene of suggestions.length ? suggestions : scenarios) {
      const b = el('button', 'secondary', scene.label)
      b.onclick = () => run(scene)
      list.append(b)
    }
    agent.append(list)
  }
  thread.scrollTop = 0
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
  clearPlayback()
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
  scrollEnd()
}
$('#toggleCompare').onclick = e => {
  const on = e.currentTarget.getAttribute('aria-pressed') !== 'true'
  toggle(e.currentTarget, on)
  thread.classList.toggle('compare', on)
  scrollEnd()
}
// 中等宽度放不下三栏：辔记打开时任务栏让位，反之亦然。
const middle = matchMedia('(min-width:861px) and (max-width:1199px)')
function setLedger(open) {
  if (open && (middle.matches || narrow.matches)) setRail(false)
  $('#ledger').hidden = !open
  layout.classList.toggle('ledgerOpen', open)
  toggle($('#toggleLedger'), open)
  if (open) $('#ledger').querySelectorAll('.term').forEach((t, i) => setTimeout(() => play(t), i * 80))
}
$('#toggleLedger').onclick = () => setLedger($('#ledger').hidden)
$('#closeLedger').onclick = () => { setLedger(false); $('#toggleLedger').focus() }
function setRail(open) {
  if (open && (middle.matches || narrow.matches) && !$('#ledger').hidden) setLedger(false)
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
  $('#theme').setAttribute('aria-label', dark ? '切换浅色' : '切换深色')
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
$('#newTask').onclick = () => { clearPlayback(); show('home', '新任务'); $('#input').focus() }
$('#openLexicon').onclick = openLexicon
document.addEventListener('pointerdown', e => {
  if (narrow.matches && layout.classList.contains('railOpen') && !e.target.closest('#rail,#showRail')) setRail(false)
})
document.addEventListener('keydown', e => {
  if (e.key !== 'Escape' || !narrow.matches || card.matches(':popover-open')) return
  if (layout.classList.contains('railOpen')) $('#hideRail').click()
  else if (!$('#ledger').hidden) $('#closeLedger').click()
})

// —— 输入 ——
const input = $('#input')
$('#dock').onsubmit = e => {
  e.preventDefault()
  const text = input.value.trim()
  if (!text) { input.focus(); return }
  if (!current) respond(text)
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
