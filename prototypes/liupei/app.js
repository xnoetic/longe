import { paintLandscape } from './landscape.js'
import { terms, schools, byKey } from './terms.js'
import { scenarios, refusals } from './scenarios.js'
import { start, move, progress, matchRefusal, suggest } from './playback.js'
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
const darkQuery = matchMedia('(prefers-color-scheme: dark)')

// —— 节气：与 Host 的 season.js 同一算法（本地日历日）。 ——
const names = '小寒 大寒 立春 雨水 惊蛰 春分 清明 谷雨 立夏 小满 芒种 夏至 小暑 大暑 立秋 处暑 白露 秋分 寒露 霜降 立冬 小雪 大雪 冬至'.split(' ')
const seasonLabels = ['春', '夏', '秋', '冬']
const coefficients = [5.4055, 20.12, 3.87, 18.73, 5.63, 20.646, 4.81, 20.1, 5.52, 21.04, 5.678, 21.37,
  7.108, 22.83, 7.5, 23.13, 7.646, 23.042, 8.318, 23.438, 7.438, 22.36, 7.18, 21.94]
function boundary(year, index) {
  const y = year - 2000
  const correction = year === 2026 && index === 3 ? -1 : 0
  const day = Math.floor(y * .2422 + coefficients[index]) - Math.floor((index < 4 ? y - 1 : y) / 4) + correction
  return new Date(year, index >> 1, day)
}
const two = n => String(n).padStart(2, '0')
const dateLabel = d => two(d.getMonth() + 1) + '.' + two(d.getDate())
function termInYear(year, index) {
  const startDate = boundary(year, index)
  const next = index === 23 ? boundary(year + 1, 0) : boundary(year, index + 1)
  const last = new Date(next.getFullYear(), next.getMonth(), next.getDate() - 1)
  return { index, year, name: names[index], range: dateLabel(startDate) + ' – ' + dateLabel(last) }
}
function solarTerm(date = new Date()) {
  let year = date.getFullYear(), index = 23
  while (index >= 0 && date < boundary(year, index)) index--
  if (index < 0) { year--; index = 23 }
  return termInYear(year, index)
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
function activeTerm() {
  const now = solarTerm()
  if (preview == null) return now
  const baseYear = now.year - (now.index < 2 ? 1 : 0)
  return termInYear(baseYear + (preview < 2 ? 1 : 0), preview)
}
function paint() {
  const now = solarTerm(), dark = root.dataset.theme === 'dark'
  const t = activeTerm()
  const isPreview = preview != null && preview !== now.index
  $('#termName').textContent = t.name
  $('#termDates').textContent = t.range
  $('#almanac').toggleAttribute('data-preview', isPreview)
  $('#almanac').setAttribute('aria-label', `${t.name} ${t.range}${isPreview ? '（预览季色，点击更换节气）' : '（点击预览二十四节气）'}`)
  const [day, night, ochre] = palettes[Math.floor(((t.index + 22) % 24) / 6)]
  root.style.setProperty('--ochre', dark ? '#d8c5a2' : ochre)
  root.style.setProperty('--mist', dark ? day : night)
  drawDial(t.index)
  const tone = paintLandscape($('#terrain'), t.index, dark, 'terrain')
  root.style.setProperty('--tone', tone || '#7b919b')
  paintLandscape($('#railPainting'), t.index, dark, 'rail')
  paintLandscape($('#horizon canvas'), t.index, dark, 'view')
  syncSeasonBook()
}

// —— 二十四节气选盘（对齐 Host season.js 的立春序与键盘导航） ——
const seasonBook = $('#seasonBook')
const seasonCycle = Array.from({ length: 24 }, (_, i) => (i + 2) % 24)
function syncSeasonBook() {
  if (!seasonBook) return
  const now = solarTerm()
  const t = activeTerm()
  const season = seasonLabels[Math.floor(((t.index + 22) % 24) / 6)]
  $('#studyName').textContent = `${t.name} · ${season}`
  $('#studyDates').textContent = t.range
  $('#resetSeason').hidden = preview == null || preview === now.index
  for (const btn of $('#termChoices').children) {
    const idx = Number(btn.dataset.index)
    const selected = idx === t.index
    btn.setAttribute('aria-checked', String(selected))
    btn.tabIndex = selected ? 0 : -1
    if (idx === now.index) btn.setAttribute('aria-current', 'date')
    else btn.removeAttribute('aria-current')
  }
}
function buildSeasonBook() {
  const choices = $('#termChoices')
  const now = solarTerm()
  const startYear = now.year - (now.index < 2 ? 1 : 0)
  choices.replaceChildren(...seasonCycle.map((idx, pos) => {
    const info = termInYear(startYear + (pos >= 22 ? 1 : 0), idx)
    const btn = el('button', null, info.name)
    btn.type = 'button'
    btn.dataset.index = String(idx)
    btn.dataset.season = String(Math.floor(pos / 6))
    btn.setAttribute('role', 'radio')
    btn.title = `${info.name} ${info.range}`
    btn.onclick = () => selectTerm(idx)
    return btn
  }))
  choices.addEventListener('keydown', e => {
    const cur = seasonCycle.indexOf(activeTerm().index)
    const map = { ArrowLeft: cur - 1, ArrowRight: cur + 1, ArrowUp: cur - 6, ArrowDown: cur + 6, Home: 0, End: 23 }
    if (!Object.hasOwn(map, e.key)) return
    e.preventDefault()
    const nextPos = (map[e.key] + 24) % 24
    selectTerm(seasonCycle[nextPos])
    choices.children[nextPos]?.focus()
  })
  syncSeasonBook()
}
function selectTerm(index) {
  const now = solarTerm()
  preview = index === now.index ? null : index
  paint()
  const shown = [...document.querySelectorAll('main .term')].filter(t => t.offsetParent).slice(0, 8)
  shown.forEach((t, i) => burst(t, i * 100))
}
function positionSeasonBook() {
  const trigger = $('#almanac')
  const r = trigger.getBoundingClientRect()
  const w = seasonBook.offsetWidth, h = seasonBook.offsetHeight
  const left = Math.max(10, Math.min(innerWidth - w - 10, r.left))
  const top = Math.max(10, Math.min(innerHeight - h - 10, r.top - h - 8))
  seasonBook.style.left = left + 'px'
  seasonBook.style.top = top + 'px'
}
$('#almanac').onclick = () => {
  closeCard()
  if (seasonBook.matches(':popover-open')) { seasonBook.hidePopover(); return }
  syncSeasonBook()
  seasonBook.showPopover()
  positionSeasonBook()
  const cur = seasonCycle.indexOf(activeTerm().index)
  $('#termChoices').children[cur]?.focus({ preventScroll: true })
}
$('#resetSeason').onclick = () => selectTerm(solarTerm().index)
seasonBook.addEventListener('toggle', e => {
  if (e.newState === 'closed' && (!document.activeElement || document.activeElement === document.body)) {
    $('#almanac').focus({ preventScroll: true })
  }
})

// —— 术语在示例中的出场索引 ——
const termUses = new Map()
function indexEventTerms(scene, list) {
  for (const ev of list) {
    for (const k of ev.terms || []) {
      if (!termUses.has(k)) termUses.set(k, new Set())
      termUses.get(k).add(scene)
    }
    if (ev.kind === 'finish') {
      if (!termUses.has('循名责实')) termUses.set('循名责实', new Set())
      termUses.get('循名责实').add(scene)
    }
    if (ev.kind === 'ask') {
      for (const branch of Object.values(ev.paths)) indexEventTerms(scene, branch)
    }
  }
}
for (const s of scenarios) indexEventTerms(s, s.events)

// —— 视图切换 ——
const views = ['home', 'thread', 'lexicon']
let activeView = 'home'
function show(view, title) {
  closeCard()
  if (seasonBook.matches(':popover-open')) seasonBook.hidePopover()
  activeView = view
  for (const v of views) $('#' + v).hidden = v !== view
  $('#dock').hidden = view === 'lexicon'
  $('#title').textContent = title
  layout.classList.toggle('home', view === 'home')
  layout.classList.toggle('lexiconView', view === 'lexicon')
  $('#newTask').setAttribute('aria-current', view === 'home' ? 'page' : 'false')
  $('#openLexicon').setAttribute('aria-current', view === 'lexicon' ? 'page' : 'false')
  if (view === 'lexicon' && !$('#ledger').hidden) setLedger(false)
  if (narrow.matches) layout.classList.remove('railOpen')
}

// —— 任务栏 ——
const state = {}
const phaseName = {
  playing: '播放中', paused: '已暂停', waiting: '等你选择',
  done: '副本已核对', draft: '草稿', pending: '仍待核实', stopped: '已停止'
}
const outcomeMeta = {
  done: ['副本已核对', '仅在隔离副本验证，未改线上'],
  draft: ['草稿', '供审阅，尚未落地执行'],
  pending: ['仍待核实', '已有记录，仍缺实测回执'],
  stopped: ['按要求停手', '保留复现线索，未继续修改']
}
function renderTasks() {
  const nav = $('#tasks')
  nav.replaceChildren(...scenarios.map(s => {
    const b = el('button')
    const st = state[s.id] || 'idle'
    b.type = 'button'
    b.dataset.id = s.id
    b.dataset.state = st
    b.append(el('span', 'dot'), el('span', 'taskLabel', s.label))
    if (st !== 'idle') {
      b.title = `${s.label} · ${phaseName[st]}`
      b.setAttribute('aria-label', `${s.label}，${phaseName[st]}`)
    } else {
      b.title = s.label
    }
    b.onclick = () => run(s)
    return b
  }))
}
function markTask(id) {
  for (const b of $('#tasks').children) b.setAttribute('aria-current', String(b.dataset.id === id))
}

// —— 辔记（结构化存储，支持分叉切换时精确回滚） ——
const cols = ['事实', '规则', '建议', '实得']
let ledgerData = Object.fromEntries(cols.map(c => [c, []]))
let ledgerMetaText = '还没有任务。'
function renderLedger(animateLatest = null) {
  $('#ledgerMeta').textContent = ledgerMetaText
  const total = cols.reduce((sum, c) => sum + ledgerData[c].length, 0)
  const badge = $('#ledgerCount')
  badge.textContent = String(total)
  badge.hidden = total === 0
  $('#columns').replaceChildren(...cols.map(c => {
    const sec = el('section', 'col')
    sec.dataset.col = c
    const head = el('h3')
    head.append(el('span', null, c))
    if (ledgerData[c].length) head.append(el('span', 'colCount', String(ledgerData[c].length)))
    sec.append(head)
    const list = el('ol')
    if (!ledgerData[c].length) {
      sec.append(list, el('p', 'empty', '尚无'))
    } else {
      ledgerData[c].forEach((item, idx) => {
        const li = el('li')
        if (item.setback) li.classList.add('setback')
        if (item.keys.length) {
          const t = el('span', 'terms')
          for (const k of item.keys) t.append(term(k))
          li.append(t)
        }
        li.append(el('span', null, item.text))
        list.append(li)
        if (animateLatest && animateLatest.col === c && idx === ledgerData[c].length - 1 && !$('#ledger').hidden) {
          li.querySelectorAll('.term').forEach((t, i) => burst(t, i * 180))
        }
      })
      sec.append(list)
    }
    return sec
  }))
}
function resetLedger(meta) {
  ledgerMetaText = meta
  ledgerData = Object.fromEntries(cols.map(c => [c, []]))
  $('#columns').scrollTop = 0
  renderLedger()
}
function ledgerSnapshot() {
  return Object.fromEntries(cols.map(c => [c, ledgerData[c].length]))
}
function restoreLedger(snap) {
  for (const c of cols) ledgerData[c] = ledgerData[c].slice(0, snap[c] || 0)
  renderLedger()
}
function ledgerAdd(col, text, keys = [], setback = false) {
  if (!ledgerData[col]) return
  ledgerData[col].push({ text, keys: [...keys], setback })
  renderLedger({ col })
}

// —— 静态回放。记录检查结论与出处，不模拟后台实时运行。 ——
const thread = $('#thread')
const setbackStatuses = new Set(['撤回', '未通过', '未复现', '缺证', '超时'])
let current = null
let timer
let agent
let follow = true
let compareTotal = 0
let branchAnchor = null

function updateCompareBadge() {
  const badge = $('#compareCount')
  badge.textContent = String(compareTotal)
  badge.hidden = compareTotal === 0
}
function updateScroll() {
  follow = thread.scrollHeight - thread.scrollTop - thread.clientHeight < 32
  $('#latest').hidden = !current || follow
}
function syncCardOnScroll() {
  if (!cardFor || !card.matches(':popover-open')) return
  if (!cardFor.isConnected) { closeCard(); return }
  const r = cardFor.getBoundingClientRect()
  if (!r.width || r.bottom < 12 || r.top > innerHeight - 12) closeCard()
  else positionCard(cardFor)
}
thread.addEventListener('scroll', () => { syncCardOnScroll(); updateScroll() })
$('#lexicon').addEventListener('scroll', syncCardOnScroll)
$('#columns').addEventListener('scroll', syncCardOnScroll)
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
  return u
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
  const problem = setbackStatuses.has(event.status)
  if (problem) row.classList.add('setback')
  label.append(el('span', 'checkStatus', event.status), el('span', 'checkTitle', event.title))
  const info = el('dl', 'evidence')
  const detail = [['材料', event.source], ['怎么验', event.rule], ['观察', event.observed], ['影响', event.decision]]
  for (const [title, content] of detail) {
    info.append(el('dt', null, title), el('dd', null, content))
  }
  if (event.alternative) {
    info.append(el('dt', 'altDetail', '另一种做法'), el('dd', 'altDetail', event.alternative))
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
    compareTotal++
    updateCompareBadge()
    const compare = el('div', 'ghost')
    compare.append(el('span', 'label', '另一种做法'), el('span', null, event.alternative))
    block.append(compare)
  }
  return block
}

function renderSwitchBar(event, chosenLabel, container) {
  const others = Object.keys(event.paths).filter(k => k !== chosenLabel)
  if (!others.length) return null
  const bar = el('div', 'branchSwitch')
  bar.append(el('span', 'branchHint', '换一条路对照'))
  for (const alt of others) {
    const b = el('button', 'secondary', alt)
    b.type = 'button'
    b.onclick = () => switchBranch(alt)
    bar.append(b)
  }
  container.append(bar)
  return bar
}

function switchBranch(altLabel) {
  if (!current || !branchAnchor) return
  const next = move(current, 'switch', altLabel)
  if (next === current) return
  closeCard()
  clearTimeout(timer)
  // 清理分叉点之后的全部对话内容，并把辔记和对照计数恢复到分叉前快照。
  const { turnEl, panel, event, ledgerSnap, compareSnap } = branchAnchor
  while (turnEl.nextSibling) turnEl.nextSibling.remove()
  while (panel.nextSibling) panel.nextSibling.remove()
  panel.querySelector('.branchSwitch')?.remove()
  restoreLedger(ledgerSnap)
  compareTotal = compareSnap
  updateCompareBadge()
  renderSwitchBar(event, altLabel, panel)
  current = next
  userTurn(altLabel, '切换选择')
  ledgerAdd('事实', '本次选择 · ' + altLabel)
  follow = true
  paintPlayback()
  schedule()
  thread.focus({ preventScroll: true })
}

function decision(event) {
  const panel = el('div', 'ask')
  const actions = el('div', 'actions')
  panel.append(el('p', null, event.text), actions)
  const pending = current
  const hostTurn = agent
  for (const label of Object.keys(event.paths)) {
    const button = el('button', 'secondary', label)
    button.type = 'button'
    button.onclick = () => {
      if (current !== pending) return
      const snap = ledgerSnapshot()
      const cmpSnap = compareTotal
      branchAnchor = { turnEl: hostTurn, panel, event, ledgerSnap: snap, compareSnap: cmpSnap }
      actions.remove()
      panel.classList.add('answered')
      renderSwitchBar(event, label, panel)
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
  const wrap = el('div', 'deliverWrap')
  const result = el('dl', 'deliver')
  const [badge, note] = outcomeMeta[event.state] || [phaseName[event.state] || event.state, '']
  const head = el('div', 'deliverHead')
  head.dataset.state = event.state
  head.append(el('span', 'deliverBadge', badge), el('span', 'deliverScope', note))
  result.append(head)
  for (const [cls, title, content] of [['result', '结果', event.result], ['basis', '依据', event.basis],
    ['open', '还不确定', event.open], ['you', '下一步', event.next]]) {
    const row = el('div', cls)
    row.append(el('dt', null, title), el('dd', null, content))
    result.append(row)
  }
  wrap.append(result)
  if (branchAnchor && current?.chosen) {
    // 交付卡已呈现，收起上方分叉处重复的切换条，保持每屏只有一个切换入口。
    branchAnchor.panel.querySelector('.branchSwitch')?.remove()
    renderSwitchBar(branchAnchor.event, current.chosen, wrap)
  }
  return wrap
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
    case 'check': {
      const problem = setbackStatuses.has(event.status)
      addStep(event.terms, checkRow(event))
      ledgerAdd('事实', event.source)
      ledgerAdd('实得', event.status + ' · ' + event.observed, [], problem)
      ledgerAdd('规则', event.rule, event.terms)
      ledgerAdd('建议', event.decision)
      break
    }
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
  const p = progress(current)
  const stepText = p.hasBranch ? `第 ${p.shown} / ${p.total} 步（前段）` : `第 ${p.shown} / ${p.total} 步`
  const status = `模拟回放 · ${stepText} · ${phaseName[phase]}`
  const stateEl = $('#playState')
  stateEl.dataset.state = phase
  if (stateEl.textContent !== status) stateEl.textContent = status
  const task = $('#tasks button[aria-current=true]')
  if (task) {
    task.dataset.state = phase
    task.title = `${scene.label} · ${phaseName[phase]}`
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
  compareTotal = 0
  branchAnchor = null
  updateCompareBadge()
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
  const refuse = matchRefusal(text, refusals)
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
      b.type = 'button'
      b.onclick = () => run(scene)
      list.append(b)
    }
    agent.append(list)
  }
  thread.scrollTop = 0
}

// —— 术语谱（支持筛选、流派快跳与「示例已用」联动） ——
let lexQuery = ''
let lexUsedOnly = false
let lexSchool = ''
const usedTermCount = terms.filter(t => termUses.has(t.k)).length

function renderLexControls() {
  const bar = $('#lexSchools')
  const allBtn = el('button', 'schoolChip', '全部')
  allBtn.type = 'button'
  allBtn.dataset.school = ''
  allBtn.setAttribute('aria-pressed', 'true')
  allBtn.onclick = () => { lexSchool = ''; syncLexFilters(); renderLexicon() }
  const chips = schools.map(([key]) => {
    const b = el('button', 'schoolChip', key)
    b.type = 'button'
    b.dataset.school = key
    b.setAttribute('aria-pressed', 'false')
    b.onclick = () => { lexSchool = lexSchool === key ? '' : key; syncLexFilters(); renderLexicon() }
    return b
  })
  bar.replaceChildren(allBtn, ...chips)
  $('#lexUsedOnly').textContent = `只看示例用到 (${usedTermCount})`
}
function syncLexFilters() {
  $('#lexUsedOnly').setAttribute('aria-pressed', String(lexUsedOnly))
  for (const b of $('#lexSchools').children) {
    b.setAttribute('aria-pressed', String(b.dataset.school === lexSchool))
  }
}
function renderLexicon() {
  const wrap = $('#lexGroups')
  const q = lexQuery.trim().toLowerCase()
  let total = 0
  const nodes = []
  for (const [key, title] of schools) {
    if (lexSchool && lexSchool !== key) continue
    const list = terms.filter(t => {
      if (t.school !== key) return false
      if (lexUsedOnly && !termUses.has(t.k)) return false
      if (!q) return true
      return [t.k, t.plain, t.note, t.src, title].some(s => s.toLowerCase().includes(q))
    })
    if (!list.length) continue
    total += list.length
    const g = el('section', 'lexGroup')
    g.append(el('h3', null, `${title} · ${list.length}`))
    const grid = el('div', 'lexGrid')
    for (const t of list) {
      const c = el('article', 'lexCard')
      const head = el('div', 'lexCardHead')
      head.append(term(t.k))
      const uses = termUses.get(t.k)
      if (uses?.size) {
        const tag = el('span', 'useTag', `见 ${uses.size} 例`)
        tag.title = '在模拟示例中出场，点击词条可直达'
        head.append(tag)
      }
      c.append(head, el('p', null, t.plain), el('small', null, t.src))
      grid.append(c)
    }
    g.append(grid)
    nodes.push(g)
  }
  $('#lexCount').textContent = `显示 ${total} / ${terms.length} 词 · 其中 ${usedTermCount} 词在 8 段示例中出场`
  if (!nodes.length) {
    const empty = el('div', 'lexEmpty')
    empty.append(el('p', null, '没有符合条件的词条。'))
    const reset = el('button', 'secondary', '清除筛选')
    reset.type = 'button'
    reset.onclick = () => {
      lexQuery = ''
      lexUsedOnly = false
      lexSchool = ''
      $('#lexSearch').value = ''
      syncLexFilters()
      renderLexicon()
    }
    empty.append(reset)
    wrap.replaceChildren(empty)
  } else {
    wrap.replaceChildren(...nodes)
  }
}
function openLexicon() {
  clearPlayback()
  show('lexicon', '术语谱')
  const all = [...$('#lexicon').querySelectorAll('.term')]
  all.slice(0, 18).forEach((t, i) => burst(t, 200 + i * 110))
}
$('#lexSearch').addEventListener('input', e => { lexQuery = e.target.value; renderLexicon() })
$('#lexUsedOnly').onclick = () => { lexUsedOnly = !lexUsedOnly; syncLexFilters(); renderLexicon() }

// —— 词卡（视口双向夹紧 + 滚动关闭 + 示例直达） ——
const card = $('#card')
let cardFor = null
function closeCard() {
  if (card.matches(':popover-open')) card.hidePopover()
}
function positionCard(trigger) {
  const r = trigger.getBoundingClientRect(), w = card.offsetWidth, h = card.offsetHeight
  const left = Math.max(10, Math.min(innerWidth - w - 10, r.left))
  const below = r.bottom + 8 + h < innerHeight
  const rawTop = below ? r.bottom + 8 : r.top - h - 8
  const top = Math.max(10, Math.min(innerHeight - h - 10, rawTop))
  card.style.left = left + 'px'
  card.style.top = top + 'px'
}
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
  const usesBox = $('#cardUses')
  const uses = [...(termUses.get(d.k) || [])]
  if (uses.length) {
    usesBox.replaceChildren(...uses.map(scene => {
      const b = el('button', 'useLink', scene.label)
      b.type = 'button'
      b.onclick = () => { closeCard(); run(scene) }
      return b
    }))
  } else {
    usesBox.replaceChildren(el('span', 'useNone', d.k === '不入术'
      ? '在输入框尝试投资、医疗、安全等话题触发'
      : '本轮 8 段示例未直接出场，作术语对照保留'))
  }
  card.showPopover()
  positionCard(t)
})
card.addEventListener('toggle', e => {
  if (e.newState === 'closed' && cardFor) {
    if (cardFor.isConnected) cardFor.focus({ preventScroll: true })
    cardFor = null
  }
})
window.addEventListener('resize', () => {
  closeCard()
  if (seasonBook.matches(':popover-open')) positionSeasonBook()
})

// —— 开关与主题 ——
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

let themeOverride = false
function applyTheme(dark) {
  root.dataset.theme = dark ? 'dark' : 'light'
  $('#theme use').setAttribute('href', dark ? '#i-sun' : '#i-moon')
  const label = dark ? '切换浅色' : '切换深色'
  $('#theme').setAttribute('aria-label', label)
  $('#theme').setAttribute('title', label)
  paint()
}
$('#theme').onclick = () => {
  themeOverride = true
  applyTheme(root.dataset.theme !== 'dark')
}
darkQuery.addEventListener('change', e => {
  if (!themeOverride) applyTheme(e.matches)
})

$('#toggleEntrance').onclick = e => {
  const on = e.currentTarget.getAttribute('aria-pressed') !== 'true'
  toggle(e.currentTarget, on)
  root.dataset.entrance = on ? 'dazzle' : 'calm'
  const sample = [...document.querySelectorAll('main .term')].filter(t => t.offsetParent).slice(0, 6)
  sample.forEach((t, i) => burst(t, i * 160))
}
$('#newTask').onclick = () => { clearPlayback(); show('home', '新任务'); $('#input').focus() }
$('#openLexicon').onclick = openLexicon
document.addEventListener('pointerdown', e => {
  if (!narrow.matches) return
  if (layout.classList.contains('railOpen') && !e.target.closest('#rail,#showRail,#seasonBook,#card')) setRail(false)
  if (!$('#ledger').hidden && !e.target.closest('#ledger,#toggleLedger,#card')) setLedger(false)
})
document.addEventListener('keydown', e => {
  if (card.matches(':popover-open') || seasonBook.matches(':popover-open')) return
  if (e.key === 'Escape' && narrow.matches) {
    if (layout.classList.contains('railOpen')) $('#hideRail').click()
    else if (!$('#ledger').hidden) $('#closeLedger').click()
    return
  }
  if (!current || activeView !== 'thread') return
  const tag = document.activeElement?.tagName
  if (['TEXTAREA', 'INPUT', 'BUTTON', 'SUMMARY', 'A'].includes(tag)) return
  if (e.key === ' ' && (current.phase === 'playing' || current.phase === 'paused')) {
    e.preventDefault()
    advance(current.phase === 'paused' ? 'resume' : 'pause')
  } else if (e.key === 'ArrowRight' && (current.phase === 'playing' || current.phase === 'paused')) {
    e.preventDefault()
    follow = true
    advance('step')
  }
})

// —— 输入 ——
const input = $('#input')
$('#dock').onsubmit = e => {
  e.preventDefault()
  const text = input.value.trim()
  if (!text) { input.focus(); return }
  if (!current) {
    input.value = ''
    respond(text)
  }
}
input.addEventListener('keydown', e => {
  if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); $('#dock').requestSubmit() }
})

// —— 首页 ——
function renderHome() {
  const eyebrow = $('#introTerm')
  eyebrow.append(term('六辔'))
  eyebrow.append(el('span', 'eyebrowText', '在手，循名责实'))
  $('#chips').replaceChildren(...scenarios.map(s => {
    const b = el('button', null, s.label)
    b.type = 'button'
    b.onclick = () => run(s)
    return b
  }))
  burst(eyebrow.querySelector('.term'), 400)
}

root.dataset.entrance = 'dazzle'
wire(document.body)
buildSeasonBook()
applyTheme(darkQuery.matches)
renderTasks()
renderHome()
renderLexControls()
renderLexicon()
resetLedger('还没有任务。')
show('home', '新任务')
setRail(!narrow.matches)
