// D-121, D-129, D-138, D-150, Calendar R-1..R-9. Bundled Longe Calendar app backed by Longe.Calendar.Worker.
const Almanac = globalThis.LongeAlmanac
const Scenes = globalThis.LongeCalendarScenes
const Controls = globalThis.LongeCalendarControls
const Vibe = globalThis.LongeCalendarVibe
const CHUNK_BUDGET = 32 * 1024

const MOODS = [
  ['calm', '平静'],
  ['focused', '专注'],
  ['joy', '喜悦'],
  ['tired', '疲惫'],
  ['reflective', '沉思']
]
const RECUR = [
  ['none', '单次'], ['daily', '每天'], ['weekly', '每周'], ['monthly', '每月'], ['quarterly', '每季'], ['yearly', '每年'], ['lunar_yearly', '农历每年']
]
const RECUR_LABELS = Object.fromEntries(RECUR)
const CAT_LABELS = { preference: '偏好', context: '背景', lesson: '经验', status: '状态' }

const $ = id => document.getElementById(id)
const node = (tag, text, cls) => {
  const el = document.createElement(tag)
  if (text != null) el.textContent = text
  if (cls) el.className = cls
  return el
}
const button = (text, cls, onclick) => {
  const b = node('button', text, cls)
  b.type = 'button'
  b.onclick = onclick
  return b
}
const iconButton = (name, label, cls, onclick) => {
  const b = button(null, 'mini' + (cls ? ' ' + cls : ''), onclick)
  b.append(Controls.icon(name))
  b.setAttribute('aria-label', label)
  b.dataset.tip = label.replace(/：.*$/s, '')
  return b
}
const bead = kind => node('i', null, 'bead ' + kind)
const calm = () => matchMedia('(prefers-reduced-motion: reduce)').matches
const isDark = () => document.documentElement.dataset.theme === 'dark'
const shiftDate = (ds, by) => {
  const p = Almanac.parseDateStr(ds), to = new Date(p.year, p.month - 1, p.day + by)
  return Almanac.formatDate(to.getFullYear(), to.getMonth() + 1, to.getDate())
}
// 列表重排以后，焦点留在原来那一条上
const keepFocus = (box, render) => {
  const from = box.contains(document.activeElement) ? document.activeElement : null, id = from?.closest('[data-id]')?.dataset.id
  render()
  if (!id || box.contains(document.activeElement)) return
  const row = box.querySelector(`[data-id="${CSS.escape(id)}"]`)
  ;(row?.matches(from.localName) ? row : row?.querySelector(from.localName))?.focus({ preventScroll: true })
}
// 重放一次轻动画：换内容时用，减少动态效果时由样式退成淡入
const replay = (el, cls) => { el.classList.remove(cls); void el.offsetWidth; el.classList.add(cls) }

let revision = 0
let dayRevision = 0 // 草稿所依据的版本
let loadedDate = '' // 编辑区里的草稿属于哪一天
let overwriteKey = '' // 用户已得知、再次保存就会覆盖的别处内容
let busy = false
let busyDone = Promise.resolve(), endBusy = () => {}
let stateSeq = 0, daySeq = 0, navSeq = 0
let activeTab = 'calendar'
let selectedDate = Almanac.todayStr()
let viewYear = +selectedDate.slice(0, 4)
let viewMonth = +selectedDate.slice(5, 7)

let monthDaysMap = new Map()
let yearHeatmapMap = new Map()
let allReminders = []
let pendingReminders = []
let stats = { totalDaysWithLogs: 0, totalMoments: 0, totalMemoryLinks: 0, activeReminderCount: 0, pendingInboxCount: 0 }

let currentDay = null
let currentSameDay = []
let currentDayReminders = []
let currentFootprint = { date: '', sessions: [], memories: [] }
let savedSnapshot = { title: '', mood: '', tags: [], sensitivity: 'public', body: '' }
let draftTags = []
let draftMood = ''
let draftSensitivity = 'public'

let statusTimer = 0
function setStatus(text, kind = '') {
  const el = $('statusLine')
  el.textContent = text || ''
  el.className = 'statusLine' + (kind ? ' ' + kind : '')
  clearTimeout(statusTimer)
  // 做成了的提示过一会儿自己退下，没做成的一直留着
  if (kind === 'ok') statusTimer = setTimeout(() => { if (el.classList.contains('ok')) setStatus('') }, 6000)
}

// 没存下来的原因挨着「保存」说。用户已经知道会盖掉别处的内容时，按钮也照实写
function noteSave(text = '') {
  $('saveNoteText').textContent = text
  $('saveNote').hidden = !text
  $('saveDayBtn').textContent = overwriteKey ? '覆盖保存' : '保存'
}

function explainError(err) {
  const code = err?.message || String(err || '')
  const map = {
    STORAGE_PAUSED: '磁盘空间不足，当前仅可浏览，暂不能保存。',
    STALE: '内容刚在别处更新过，请再试一次。',
    CONFLICT: '这一天已在别处改过，草稿还在。再保存一次会盖掉别处的改动。',
    CONFLICT_LEAVING: '这一天已在别处改过。请先保存或放弃草稿，再换日期。',
    INBOX_FULL: '待收提醒已满 50 条，请先处理已有条目。',
    PROVIDER_STOPPED: '日历后台程序未就绪，请稍后重试。',
    DENIED: '当前操作未获授权。',
    BAD_INPUT: '输入格式有误，请检查后重试。',
    UNAVAILABLE: '服务暂时不可用，请稍后重试。',
    duplicate_login: '该 GitHub 账号已绑定到其他人物。',
    duplicate_name: '人物名称已存在。',
    limit_exceeded: '已达到数量上限。',
    managed: '这条提醒由账本管理，请前往账本调整或取消订阅。'
  }
  return map[code] || err?.detail || '操作未完成，请稍后重试。'
}

async function ask(operation, input = {}) {
  const res = await window.Longe.worker(operation, input)
  if (res && res.refused) {
    const err = new Error(res.refused)
    err.detail = res.detail
    throw err
  }
  return res
}

function isDirty() {
  return $('dayTitleInput').value !== savedSnapshot.title ||
    $('journalBody').value !== savedSnapshot.body ||
    draftMood !== savedSnapshot.mood ||
    draftSensitivity !== savedSnapshot.sensitivity ||
    JSON.stringify(draftTags) !== JSON.stringify(savedSnapshot.tags) ||
    !!$('tagInput').value.trim() // 写了还没按回车的标签
}

// 换日期还没读完时，编辑区里仍是上一天，先不让写。
let calStarting = true, discarding = false
const locked = () => calStarting || discarding || loadedDate !== selectedDate

function lockEditor() {
  const pending = locked()
  $('dayTitleInput').readOnly = $('journalBody').readOnly = pending
  $('tagInput').readOnly = pending || draftTags.length >= 16
  $('moodBtn').disabled = $('sensitivityBtn').disabled = $('moreBtn').disabled = pending
  $('tagList').inert = pending
  updateSaveBtn()
  // 右栏这时列的也还是上一天的，先点不动，免得勾错一天
  $('dayRemList').inert = $('momentList').inert = locked()
}

function updateSaveBtn() {
  const dirty = !locked() && isDirty()
  $('saveDayBtn').disabled = busy || !dirty || window.Longe.signal.aborted
  $('discardDraftBtn').hidden = !dirty
  $('discardDraftBtn').disabled = busy || !dirty || window.Longe.signal.aborted
  const n = $('journalBody').value.length
  $('journalChars').textContent = n ? `${n} 字` : ''
}

// ---- 当天：题款与岁时画景 ----

let paintedScene = '', paintedSize = ''
function paintHead() {
  const canvas = $('sceneCanvas'), ghost = $('sceneGhost'), words = $('inscription'), info = Almanac.dayInfo(selectedDate)
  const w = canvas.clientWidth, h = canvas.clientHeight
  if (!w || !h) return
  // 字写到哪里，画就从哪里往右才显出来：题款底下永远是净的瓷面
  $('sceneBanner').style.setProperty('--clear', words.offsetLeft + words.scrollWidth + 6 + 'px')
  const scene = `${info.scene.key}:${info.scene.termIndex}:${isDark()}`, size = `${w}x${h}`
  if (scene === paintedScene && size === paintedSize) return
  if (paintedScene && scene !== paintedScene && !calm()) {
    ghost.width = canvas.width
    ghost.height = canvas.height
    ghost.getContext('2d').drawImage(canvas, 0, 0)
    const fade = { duration: 240, easing: 'cubic-bezier(0.2, 0, 0, 1)' }
    ghost.animate([{ opacity: 1 }, { opacity: 0 }], fade)
    canvas.animate([{ opacity: 0 }, { opacity: 1 }], fade)
  }
  // 构图的留白只跟版式走，按两位数的日子算：同一节气里先看哪天、后看哪天，都是同一幅
  const quiet = Math.min(.56, (words.offsetLeft + parseFloat(getComputedStyle($('bigDay')).fontSize) * 1.24 + 102) / w)
  Scenes.paintScene(canvas, info.scene, isDark(), { quiet, width: w, height: h })
  paintedScene = scene
  paintedSize = size
}

function renderBanner() {
  const info = Almanac.dayInfo(selectedDate)
  if (!info) return
  const rest = { off: '放假', work: '调休上班' }[info.statutory] || ''
  const full = `${info.year} 年 ${info.month} 月 ${info.day} 日 ${info.weekdayText}${rest ? '，' + rest : ''}`
  const moved = $('sceneDate').textContent && $('sceneDate').textContent !== full
  $('sceneDate').textContent = full
  $('bigDay').textContent = String(info.day)
  $('bigWeekday').textContent = info.weekdayText
  const thisYear = info.date.slice(0, 4) === Almanac.todayStr().slice(0, 4)
  $('bigMonth').textContent = `${thisYear ? '' : `${info.year} 年 `}${info.month} 月${rest ? ' · ' + rest : ''}`
  // 印只在交节那天和节日盖
  const seal = $('sceneSeal')
  seal.hidden = !info.scene.isHoliday && !info.term.isTermDay
  seal.textContent = info.scene.badge
  seal.className = 'seal' + (info.scene.isHoliday ? ' holiday' : '')
  $('sceneLunar').textContent = info.lunar ? `农历${info.lunar.monthText}${info.lunar.dayText}` : ''
  $('sceneLunar').hidden = !info.lunar
  $('sceneGanZhi').textContent = info.ganZhi?.fullLabel || ''
  $('sceneGanZhi').hidden = !info.ganZhi
  $('sceneTerm').textContent = `${info.term.name}${info.term.pentadLabel} · ${info.term.pentadName}`
  $('sceneNote').textContent = info.scene.note || ''
  if (moved) replay($('inscription'), 'develop')
  paintHead()
}

// ---- 月历与这一周 ----

const plate = $('monthPlate'), grid = $('daysGrid'), keycap = node('span', null, 'keycap off')
keycap.setAttribute('aria-hidden', 'true')
grid.append(keycap)
let cells = [], cellButtons = [], gridKey = ''
let span = 'month', weekLine = 0
const nearDays = new Map() // 月历两头露出来的邻月日子
const dayMeta = date => monthDaysMap.get(date) || nearDays.get(date)
const hasLogOn = meta => !!(meta && (meta.hasBody || meta.momentCount > 0))
// 每天都有的提醒不在月历上打记号，否则每一格都一样
const remindersOn = cell => allReminders.filter(r => r.status === 'active' && r.recurrence !== 'daily' && reminderMatchesCell(r, cell))

function buildCell(c) {
  const btn = button(null, 'dayCell', () => selectDate(c.date))
  btn.dataset.date = c.date
  btn.disabled = c.year < 2000 || c.year > 2050
  btn.tabIndex = -1
  return btn
}

function fillCell(btn, c, today) {
  const meta = dayMeta(c.date), heat = yearHeatmapMap.get(c.date)
  const log = hasLogOn(meta) || !!heat, mem = !!(meta && meta.memoryLinkCount > 0) || !!heat?.mem, rems = remindersOn(c), rem = rems.length
  const chosen = c.date === selectedDate
  btn.className = 'dayCell' + (c.inMonth ? '' : ' outside') + (c.date === today ? ' today' : '') + (chosen ? ' selected' : '')
  btn.setAttribute('aria-label', [
    `${c.month} 月 ${c.day} 日`, c.date === today ? '今天' : '', c.festival || (c.lunar ? c.lunar.monthText + c.lunar.dayText : ''),
    c.statutory === 'off' ? '休' : c.statutory === 'work' ? '调休上班' : '',
    log ? '有日志' : '', rem ? `${rem} 项提醒` : '', mem ? '已入记忆' : ''
  ].filter(Boolean).join('，'))
  if (chosen) btn.setAttribute('aria-current', 'date')
  else btn.removeAttribute('aria-current')
  // 指到有记号的日子，说清楚那天有什么
  const holds = [meta?.title || (log ? '有日志' : ''), ...rems.slice(0, 3).map(r => r.title), rem > 3 ? `另有 ${rem - 3} 项提醒` : '', mem ? '已入记忆' : ''].filter(Boolean)
  if (holds.length && !chosen) btn.dataset.tip = holds.join(' · ')
  else delete btn.dataset.tip
  const num = node('span', String(c.day), 'dayNum'), parts = [num]
  const plain = c.cellLabelKind === 'lunar'
  parts.push(node('span', c.inMonth || !plain ? c.cellLabel : '\u00a0', 'daySub' + (plain ? '' : ' ' + c.cellLabelKind)))
  const beads = node('span', null, 'beads')
  if (log) beads.append(bead('log'))
  if (rem) beads.append(bead('rem'))
  parts.push(beads)
  if (c.statutory) num.append(node('span', c.statutory === 'off' ? '休' : '班', 'restMark' + (c.statutory === 'work' ? ' work' : '')))
  // 没变的格子不重画：后台刷新时，正按下去的那一下才不会落空
  const face = btn.cloneNode(false)
  face.append(...parts)
  if (!btn.isEqualNode(face)) btn.replaceChildren(...parts)
}

function renderMonthGrid(recenter = false) {
  $('monthTitle').textContent = `${viewYear} 年 ${viewMonth} 月`
  const today = Almanac.todayStr(), key = `${viewYear}-${viewMonth}`, turned = key !== gridKey
  if (turned) {
    cells = Almanac.monthGrid(viewYear, viewMonth)
    for (const b of cellButtons) b.remove()
    cellButtons = cells.map(buildCell)
    grid.append(...cellButtons)
    plate.style.setProperty('--rows', cells.length / 7)
    if (gridKey) replay(grid, 'settle')
    gridKey = key
  }
  cells.forEach((c, i) => fillCell(cellButtons[i], c, today))

  // 键帽滑到所选的那天；翻了月就直接落位
  const at = cells.findIndex(c => c.date === selectedDate)
  keycap.classList.toggle('still', turned || keycap.classList.contains('off'))
  keycap.classList.toggle('off', at < 0)
  if (at >= 0) {
    keycap.style.setProperty('--col', at % 7)
    keycap.style.setProperty('--line', Math.floor(at / 7))
    if (turned || recenter || span !== 'week') weekLine = Math.floor(at / 7)
  } else if (turned) weekLine = 0
  void keycap.offsetWidth
  keycap.classList.remove('still')
  const focused = cellButtons.indexOf(document.activeElement)
  renderWeek(focused >= 0 ? focused : at)
}

function renderWeek(preferred = cellButtons.findIndex(b => b.tabIndex === 0)) {
  if (!cells.length) return
  plate.style.setProperty('--line', weekLine)
  const weekly = span === 'week'
  cellButtons.forEach((b, i) => { b.inert = weekly && Math.floor(i / 7) !== weekLine })
  const available = b => !b.inert && !b.disabled
  const visible = cellButtons.filter(available)
  const stop = visible.includes(cellButtons[preferred]) ? cellButtons[preferred]
    : visible.find(b => b.hasAttribute('aria-current')) || visible.find(b => !b.classList.contains('outside')) || visible[0]
  for (const b of cellButtons) b.tabIndex = b === stop ? 0 : -1
  // 只列有内容的日子，没写的那几天在上面的日期里点
  const week = cells.slice(weekLine * 7, weekLine * 7 + 7), today = Almanac.todayStr()
  // 已经停在今天，就不用「今天」这一枚
  $('todayBtn').hidden = selectedDate === today && today.startsWith(`${viewYear}-${String(viewMonth).padStart(2, '0')}`) && (!weekly || week.some(c => c.date === today))
  const rows = week.filter(c => hasLogOn(dayMeta(c.date)) || remindersOn(c).length)
  const list = $('weekList'), top = list.dataset.week === week[0].date ? list.scrollTop : 0
  list.dataset.week = week[0].date
  keepFocus(list, () => list.replaceChildren(...rows.map(c => {
    const meta = dayMeta(c.date), rems = remindersOn(c)
    const row = button(null, 'weekDay', () => selectDate(c.date))
    row.dataset.id = c.date
    if (c.date === selectedDate) row.setAttribute('aria-current', 'date')
    const said = meta?.title || meta?.excerpt?.split('\n')[0] || (meta?.momentCount ? `${meta.momentCount} 条闪念` : '')
    row.append(node('span', `${c.weekdayText.replace('星期', '周')} ${c.day}`, 'wd'), node('span', said || rems.map(r => r.title).join('、'), 'what' + (said ? '' : ' soft')))
    return row
  })))
  if (!rows.length) list.append(node('p', '这一周还没有记录。', 'weekNone'))
  // 选中的那天始终露在外面，不落进底边的淡出里
  list.scrollTop = top
  const here = list.querySelector('[aria-current]')
  if (here && list.clientHeight) {
    const box = list.getBoundingClientRect(), row = here.getBoundingClientRect(), under = row.bottom + 26 - box.bottom
    list.scrollTop += under > 0 ? under : Math.min(0, row.top - box.top)
  }
  void loadNearDays(week)
}

// 一周跨月时要列出邻月那几天写了什么；跨年的那几天，当年的年图里没有，也从这里补上记号
const nearRead = new Map()
async function loadNearDays(week) {
  if (window.Longe.checking) return
  const near = [...($('weekList').offsetHeight ? week : []), ...cells.filter(c => c.year !== viewYear)]
    .filter(c => c.year >= 2000 && c.year <= 2050 && (c.year !== viewYear || c.month !== viewMonth))
  for (const month of new Set(near.map(c => c.date.slice(0, 7)))) {
    const seen = revision
    if (nearRead.get(month) === seen) continue
    nearRead.set(month, seen)
    try {
      const res = await ask('state', { year: +month.slice(0, 4), month: +month.slice(5) })
      if (nearRead.get(month) !== seen) continue
      for (const date of nearDays.keys()) if (date.startsWith(month)) nearDays.delete(date)
      for (const d of res.monthDays || []) nearDays.set(d.date, d)
      const today = Almanac.todayStr()
      cells.forEach((c, i) => fillCell(cellButtons[i], c, today))
      renderWeek()
    } catch { nearRead.delete(month) } // 旁边那几天只是参考，读不到就留空，下次再试
  }
}

let morphTimer = 0
function setSpan(next, instant = false) {
  span = next
  $('spanBtn').setAttribute('aria-expanded', String(next === 'month'))
  $('spanBtn').firstElementChild.textContent = next === 'week' ? '展开整月' : '收成一周'
  for (const [id, text] of [['prevMonthBtn', next === 'week' ? '上一周' : '上一月'], ['nextMonthBtn', next === 'week' ? '下一周' : '下一月']]) {
    $(id).setAttribute('aria-label', text)
    $(id).dataset.tip = text
  }
  clearTimeout(morphTimer)
  plate.classList.toggle('morph', !instant)
  if (!instant) morphTimer = setTimeout(() => plate.classList.remove('morph'), 320)
  plate.dataset.span = next
  renderWeek()
}

async function stepWeek(dir) {
  const monday = shiftDate(cells[weekLine * 7].date, 7 * dir)
  if (monday > '2050-12-31' || shiftDate(monday, 6) < '2000-01-01') return
  // 跨年那一周只要还有可选的日子，就能翻过去。
  const mid = Almanac.parseDateStr(monday < '2000-01-01' ? '2000-01-01' : shiftDate(monday, 3))
  if (mid.year !== viewYear || mid.month !== viewMonth) await browseMonth(mid.year, mid.month)
  const i = cells.findIndex(c => c.date === monday)
  weekLine = i < 0 ? 0 : i / 7
  renderWeek()
}

function reminderAdvanceDays(r) {
  const adv = Number(r?.advanceDays)
  return Number.isInteger(adv) && adv > 0 && adv <= 30 ? adv : 0
}

function reminderTriggerDate(r) {
  const adv = reminderAdvanceDays(r)
  return adv > 0 ? shiftDate(r.date, -adv) : r.date
}

function reminderMatchesCell(r, cell) {
  const adv = reminderAdvanceDays(r)
  const effectiveDate = adv > 0 ? shiftDate(cell.date, adv) : cell.date
  if (r.date === effectiveDate) return true
  if (effectiveDate < r.date) return false
  const orig = Almanac.parseDateStr(r.date)
  const eff = adv > 0 ? Almanac.parseDateStr(effectiveDate) : cell
  if (!orig || !eff) return false
  if (r.recurrence === 'daily') return true
  if (r.recurrence === 'weekly') {
    const ow = new Date(orig.year, orig.month - 1, orig.day).getDay()
    const ew = new Date(eff.year, eff.month - 1, eff.day).getDay()
    return ow === ew
  }
  if (r.recurrence === 'monthly') {
    const last = new Date(eff.year, eff.month, 0).getDate()
    return eff.day === Math.min(orig.day, last)
  }
  if (r.recurrence === 'quarterly') {
    const monthsDiff = (eff.year - orig.year) * 12 + (eff.month - orig.month)
    if (monthsDiff < 0 || monthsDiff % 3 !== 0) return false
    const last = new Date(eff.year, eff.month, 0).getDate()
    return eff.day === Math.min(orig.day, last)
  }
  if (r.recurrence === 'yearly') {
    const last = new Date(eff.year, eff.month, 0).getDate()
    return eff.month === orig.month && eff.day === Math.min(orig.day, last)
  }
  if (r.recurrence === 'lunar_yearly') {
    const lunar = adv > 0 ? Almanac.dayInfo(effectiveDate)?.lunar : cell.lunar
    return Almanac.matchesLunar(r, lunar)
  }
  return false
}

// ---- 待收提醒 ----

const sessionOf = r => r.sessionPointer?.startsWith('longe://session/') ? r.sessionPointer.slice('longe://session/'.length) : ''
const openSession = id => window.Longe.calendarOpenSession(id).catch(() => {})
const openLedgerSubscription = target => {
  if (typeof window.Longe.calendarOpenLedgerSubscription !== 'function') return
  window.Longe.calendarOpenLedgerSubscription(target || '').catch(() => {
    setStatus('未能打开账本，请确认账本应用处于运行状态。', 'error')
  })
}

function inboxRows(items) {
  return items.map(r => {
    const box = node('div', null, 'inboxItem'), acts = node('div', null, 'inboxActs'), sid = sessionOf(r)
    const when = r.recurrence && r.recurrence !== 'none' ? nearDate(r.date) + '起 · ' + repeatText(r) : nearDate(r.date)
    const meta = node('div', null, 'inboxMeta num')
    for (const piece of [`${when} ${r.time || '全天'}`, ...(r.sourceLabel || 'Agent 提议').split(' · '), r.notes]) if (piece) meta.append(node('span', piece))
    if (sid) acts.append(iconButton('jump', '回原会话', '', () => openSession(sid)))
    acts.append(button('收下', 'btn', () => resolveInbox(r.id, 'accept')), iconButton('close', '忽略：' + r.title, '', () => resolveInbox(r.id, 'dismiss')))
    box.append(
      node('div', r.title, 'inboxTitle'),
      meta,
      acts)
    return box
  })
}

function renderInbox() {
  const n = pendingReminders.length
  $('inboxStrip').hidden = $('allInboxPanel').hidden = $('remTabBadge').hidden = n === 0
  $('remTabBadge').textContent = String(n)
  $('inboxCount').textContent = `${n} 条提醒待收`
  $('inboxFirst').textContent = pendingReminders[0]?.title || ''
  $('tabReminders').setAttribute('aria-label', n ? `提醒，${n} 条待收` : '提醒')
  $('allInboxList').replaceChildren(...inboxRows(pendingReminders))
  placeTabs()
}

// ---- 状态、密级与标签 ----

const glaze = key => {
  const drop = bead(key ? 'log' : 'none')
  if (key) drop.style.setProperty('--bead', `var(--glaze-${key})`)
  return drop
}
const setMood = Controls.chooser($('moodBtn'), [['', '不记', '状态'], ...MOODS], {
  mark: glaze,
  align: 'start',
  onPick: key => {
    if (locked()) return
    draftMood = key
    renderMoodAndTags()
    updateSaveBtn()
    markCalScratchDirty()
  }
})

function renderMoodAndTags() {
  setMood(draftMood)
  $('tagInput').readOnly = locked() || draftTags.length >= 16
  $('moodBtn').firstElementChild.style.setProperty('--bead', `var(--glaze-${draftMood})`)

  const lock = $('sensitivityBtn'), secret = draftSensitivity === 'secret'
  lock.setAttribute('aria-pressed', String(secret))
  lock.setAttribute('aria-label', '仅本机')
  lock.replaceChildren(Controls.icon(secret ? 'lock' : 'open'), secret ? '仅本机' : '')
  lock.dataset.tip = secret ? '外部云模型读不到这一天' : '已授权的模型可以按需读到这一天，点一下改成仅本机'

  $('tagList').replaceChildren(...draftTags.map(t => {
    const chip = node('span', null, 'tagChip')
    chip.append(node('span', '#'), node('b', t), iconButton('close', '移除标签：' + t, '', () => {
      if (locked()) return
      draftTags = draftTags.filter(x => x !== t)
      renderMoodAndTags()
      updateSaveBtn()
      markCalScratchDirty()
    }))
    return chip
  }))
  fitTags()
}

function fitTags() {
  const wrap = $('tagWrap'), input = $('tagInput'), chips = [...$('tagList').children], open = wrap.contains(document.activeElement)
  wrap.classList.toggle('open', open)
  for (const chip of chips) chip.hidden = false
  input.placeholder = !chips.length ? '添加标签' : open ? '添加' : '+'
  if (open || !wrap.clientHeight) return
  const spills = () => input.getBoundingClientRect().bottom > wrap.getBoundingClientRect().bottom + 1
  for (let n = 1; n < chips.length && spills(); n++) {
    chips[chips.length - n].hidden = true
    input.placeholder = `+${n}`
  }
}

// ---- 提醒 ----

const isDoneHere = r => r.occurrenceDone ?? r.status === 'done'

function nearDate(ds) {
  const today = Almanac.todayStr()
  const near = { [today]: '今天', [shiftDate(today, 1)]: '明天', [shiftDate(today, 2)]: '后天', [shiftDate(today, -1)]: '昨天' }[ds]
  if (near) return near
  const info = Almanac.dayInfo(ds)
  if (!info) return ds
  // 半年以内的日子不写年份
  const year = ds > shiftDate(today, -184) && ds < shiftDate(today, 184) ? '' : `${info.year} 年 `
  return `${year}${info.month} 月 ${info.day} 日 ${info.weekdayText.replace('星期', '周')}`
}

function repeatText(r) {
  const info = Almanac.dayInfo(r.date)
  const base = !info ? (RECUR_LABELS[r.recurrence] || r.recurrence) : ({
    daily: '每天',
    weekly: '每' + info.weekdayText.replace('星期', '周'),
    monthly: `每月 ${info.day} 日`,
    quarterly: `每季 ${info.day} 日`,
    yearly: `每年 ${info.month} 月 ${info.day} 日`,
    lunar_yearly: '农历每年' + Almanac.lunarLabel(r)
  }[r.recurrence] || r.recurrence)
  const adv = reminderAdvanceDays(r)
  return adv > 0 ? `${base}（提前 ${adv} 天）` : base
}

function buildReminderRow(r, showDate = false, dateSaid = false) {
  const repeats = !!r.recurrence && r.recurrence !== 'none'
  const managed = !!r.managed || r.source === 'ledger'
  const adv = reminderAdvanceDays(r)
  const done = showDate ? r.status === 'done' : isDoneHere(r)
  const row = node('div', null, 'remRow' + (done ? ' done' : '') + (managed ? ' managed' : ''))
  row.dataset.id = r.id
  if (managed) row.dataset.managed = 'true'
  const cb = document.createElement('input')
  cb.type = 'checkbox'
  cb.checked = done
  const action = managed && showDate
    ? '由账本自动维护，请前往账本调整或取消订阅'
    : !repeats ? (done ? '标为未完成' : '标为已完成')
    : showDate ? (done ? '恢复整条重复提醒' : '结束整条重复提醒')
    : r.status === 'done' ? '整条重复提醒已结束，可在「提醒」里恢复' : done ? '标为当天未完成' : '标为当天已完成，以后照常提醒'
  cb.dataset.tip = action
  cb.setAttribute('aria-label', `${action}：${r.title}`)
  cb.disabled = (managed && showDate) || (!showDate && repeats && r.status === 'done')
  cb.onchange = () => {
    if (managed && showDate) { cb.checked = done; return }
    return showDate ? toggleReminderDone(r) : toggleOccurrence(r)
  }

  // 当天只写标题和时刻，来源和备注指到时再说；「提醒」里照实写全
  const main = node('div')
  const sourceFact = managed ? (r.sourceLabel || '来自账本') : (r.source === 'agent' ? r.sourceLabel || 'Agent' : '')
  const advFact = adv > 0 && (!repeats || !showDate) ? `提前 ${adv} 天` : ''
  const facts = [sourceFact, advFact, r.notes].filter(Boolean)
  if (showDate && repeats) facts.unshift(nearDate(r.date) + '起')
  const titleEl = node('div', r.title, 'remTitle')
  main.append(titleEl)
  if (showDate && facts.length) {
    const meta = node('div', null, 'remMeta')
    if (managed) meta.append(node('span', '来自账本', 'managedTag'))
    meta.append(...facts.filter(f => !managed || f !== (r.sourceLabel || '来自账本')).map(f => node('span', f)))
    main.append(meta)
  } else {
    if (managed) {
      const subLine = node('div', null, 'remMeta')
      subLine.append(node('span', '来自账本', 'managedTag'))
      if (adv > 0) subLine.append(node('span', `提前 ${adv} 天`))
      main.append(subLine)
    }
    if (!showDate && (facts.length || r.title.length > 24)) {
      main.dataset.tip = [r.title, ...facts].join(' · ')
      if (facts.length && !managed) main.append(node('span', facts.join('，'), 'vh'))
    }
  }

  const ops = node('div', null, 'rowActs'), sid = sessionOf(r)
  if (managed) {
    ops.append(iconButton('jump', '前往账本调整或取消订阅：' + r.title, '', () => openLedgerSubscription(r.managedTarget || '')))
  } else {
    if (sid) ops.append(iconButton('jump', '回原会话', '', () => openSession(sid)))
    ops.append(iconButton('trash', '删除提醒：' + r.title, 'danger', () => removeReminder(r.id)))
  }
  const day = !showDate
    ? (repeats ? RECUR_LABELS[r.recurrence] : '')
    : dateSaid ? '' : repeats ? repeatText(r) : nearDate(reminderTriggerDate(r))
  const when = [day, r.time || (day && !showDate ? '' : '全天')].filter(Boolean).join(' ')
  const side = node('div', null, 'remSide')
  side.append(node('span', when, 'at'), ops)
  row.append(cb, main, side)
  return row
}

const REM_SHOWN = 5
let remOpenOn = '' // 在哪一天点过「展开其余」
function renderDayReminders() {
  const box = $('dayRemList'), rest = remOpenOn === selectedDate ? 0 : currentDayReminders.length - REM_SHOWN
  const rows = (rest > 1 ? currentDayReminders.slice(0, REM_SHOWN) : currentDayReminders).map(r => buildReminderRow(r, false))
  if (rest > 1) {
    const more = button(`其余 ${rest} 项`, 'moreRows', () => {
      remOpenOn = selectedDate
      renderDayReminders()
      box.children[REM_SHOWN]?.querySelector('input')?.focus({ preventScroll: true })
    })
    more.append(Controls.icon('down'))
    rows.push(more)
  }
  keepFocus(box, () => box.replaceChildren(...rows))
}

// ---- 闪念、那年今日与足迹 ----

function renderMoments() {
  $('momentList').replaceChildren(...(currentDay?.moments || []).map(m => {
    const row = node('div', null, 'momentRow'), side = node('span', null, 'momentSide'), ops = node('div', null, 'rowActs')
    if (m.memoryId) {
      side.dataset.tip = '已入记忆'
      side.append(Controls.icon('remembered'), node('span', '已入记忆', 'vh'))
    } else ops.append(iconButton('memory', '记入记忆', '', () => pushSnippetToMemory(m.text, m.id)))
    side.append(node('span', m.time || '--:--', 'at'))
    ops.append(iconButton('trash', '删除闪念', 'danger', () => deleteMoment(m.id)))
    row.append(node('div', m.text, 'momentBody'), side, ops)
    return row
  }))
}

function renderJournalMemoryLinks() {
  const links = currentDay?.memoryLinks || [], pill = node('span', null, 'pill mem')
  pill.append(Controls.icon('remembered'), links.length > 1 ? String(links.length) : '')
  pill.setAttribute('role', 'img')
  pill.dataset.tip = ['已入记忆', ...links.map(l => `${CAT_LABELS[l.category] || l.category}${l.excerpt ? '：' + l.excerpt : ''}`)].join(' · ')
  pill.setAttribute('aria-label', pill.dataset.tip)
  $('memLinksBar').replaceChildren(...links.length ? [pill] : [])
  $('journalSavedMeta').textContent = currentDay?.updatedAt
    ? new Date(currentDay.updatedAt).toLocaleTimeString('zh-CN', { hour: '2-digit', minute: '2-digit' }) + ' 存过'
    : ''
}

// 字在左，时刻或年份在右；放不下的字和多出来的话指到时再说
function footRow(text, at, onclick, more) {
  const row = onclick ? button(null, 'footRow', onclick) : node('div', null, 'footRow'), tip = [text.length > 24 ? text : '', more].filter(Boolean).join(' · ')
  row.append(node('span', text, 't'), node('span', at, 'at'))
  if (tip) row.dataset.tip = tip
  return row
}

function renderSameDayHistory() {
  $('sameDayPanel').hidden = !currentSameDay.length
  $('sameDayList').replaceChildren(...currentSameDay.map(h =>
    footRow(h.title || h.excerpt || `${h.momentCount || ''} 条闪念`, h.date.slice(0, 4), () => visit(h.date), h.title ? h.excerpt : '')))
}

function renderFootprint() {
  const sessions = currentFootprint.sessions || [], memories = currentFootprint.memories || []
  $('footprintPanel').hidden = !sessions.length && !memories.length
  $('footprintList').replaceChildren(...sessions.map(s => {
    const row = footRow(s.title, s.time, () => openSession(s.sessionId), [s.project, `${s.messageCount} 条消息`].filter(Boolean).join(' · '))
    row.setAttribute('aria-label', `打开会话：${s.title}`)
    return row
  }), ...memories.map(m => footRow(m.content, m.time, null, `新记忆 · ${CAT_LABELS[m.category] || m.category}`)))
}

// ---- 提醒总览：按时间分组 ----

const emptyHub = node('div', null, 'blank')
emptyHub.append(node('canvas'), node('b', '还没有提醒'), node('p', '新建一条，或者在工作台里跟 Agent 说一声。'))
emptyHub.firstChild.setAttribute('aria-hidden', 'true')
function paintHub() {
  const canvas = emptyHub.firstChild, term = Almanac.dayInfo(Almanac.todayStr()).term.index
  if (canvas.clientWidth) Scenes.paintScene(canvas, { key: 'term_' + term, isHoliday: false, termIndex: term }, isDark(), { width: canvas.clientWidth, height: canvas.clientHeight })
}

function renderRemindersHub() {
  const today = Almanac.todayStr()
  const active = allReminders.filter(r => r.status === 'active'), done = allReminders.filter(r => r.status === 'done')
  const byTime = (a, b) => (reminderTriggerDate(a) + (a.time || '99')).localeCompare(reminderTriggerDate(b) + (b.time || '99'))
  const once = active.filter(r => !r.recurrence || r.recurrence === 'none').sort(byTime)
  const group = (title, rows, { late = false, dateSaid = false } = {}) => {
    const box = node('section', null, 'group'), head = node('div', null, 'groupHead')
    head.append(node('h2', title, late ? 'late' : ''), node('span', String(rows.length), 'sub'))
    box.append(head, ...rows.map(r => buildReminderRow(r, true, dateSaid)))
    box.setAttribute('aria-label', `${title}，${rows.length} 项`)
    return box
  }
  const groups = [
    ['之前未完成', once.filter(r => reminderTriggerDate(r) < today), { late: true }],
    ['今天', once.filter(r => reminderTriggerDate(r) === today), { dateSaid: true }],
    ['接下来', once.filter(r => reminderTriggerDate(r) > today)],
    ['重复提醒', active.filter(r => r.recurrence && r.recurrence !== 'none').sort((a, b) => (a.time || '99').localeCompare(b.time || '99'))]
  ].filter(([, rows]) => rows.length)
  keepFocus($('activeRemList').parentElement, () => {
    $('activeRemList').replaceChildren(...groups.length ? groups.map(g => group(...g)) : done.length ? [node('p', '眼下没有要办的提醒。', 'emptyHint')] : [emptyHub])
    $('doneRemList').replaceChildren(...done.length ? [group('已完成', done.sort((a, b) => byTime(b, a)))] : [])
  })
  if (!$('fullRemDate').value) setFullDate(selectedDate)
  paintHub()
}

// ---- 岁时足迹：一年的日志与二十四节气图鉴 ----

let heatYear = 0, heatShown = 0, heatCells = [], termCards = [], termsPainted = ''
function renderYearView() {
  $('yearHeatmapTitle').textContent = `${viewYear} 年`
  $('yearDays').textContent = `写了 ${yearHeatmapMap.size} 天`
  $('statDays').textContent = String(stats.totalDaysWithLogs || 0)
  $('statMoments').textContent = String(stats.totalMoments || 0)
  $('statMemories').textContent = String(stats.totalMemoryLinks || 0)
  const today = Almanac.todayStr()

  if (heatYear !== viewYear) {
    heatYear = viewYear
    const box = $('heatmapGrid'), lead = (new Date(viewYear, 0, 1).getDay() + 6) % 7
    const count = Math.round((Date.UTC(viewYear + 1, 0, 1) - Date.UTC(viewYear, 0, 1)) / 86400000), weeks = Math.ceil((lead + count) / 7)
    box.parentElement.style.setProperty('--weeks', weeks)
    heatCells = Array.from({ length: count }, (_, i) => {
      const ds = shiftDate(`${viewYear}-01-01`, i), b = button(null, 'hmCell', () => visit(ds))
      b.dataset.date = ds
      return b
    })
    heatCells[0].style.gridRowStart = lead + 1
    box.replaceChildren(...heatCells)
    $('heatMonths').replaceChildren(...Array.from({ length: 12 }, (_, m) => {
      const first = Math.round((Date.UTC(viewYear, m, 1) - Date.UTC(viewYear, 0, 1)) / 86400000), name = node('span', `${m + 1} 月`)
      name.style.gridColumnStart = Math.floor((lead + first) / 7) + 1
      return name
    }))
    const names = Almanac.solarTermDatesInYear(viewYear)
    if (!termCards.length) {
      termCards = names.map(t => {
        const card = button(null, 'termCard', () => visit(card.dataset.date)), text = node('span', null, 'termText'), canvas = node('canvas')
        canvas.setAttribute('aria-hidden', 'true')
        text.append(node('b', t.name), node('time'), node('span', t.note))
        card.append(canvas, text)
        return card
      })
      $('termsGallery').replaceChildren(...termCards)
    }
    const now = Almanac.dayInfo(today).term
    names.forEach((t, i) => {
      const card = termCards[i], p = Almanac.parseDateStr(t.date)
      card.dataset.date = t.date
      card.querySelector('time').textContent = `${p.month} 月 ${p.day} 日`
      card.toggleAttribute('aria-current', now.index === i && now.year === viewYear)
    })
  }

  for (const b of heatCells) {
    const ds = b.dataset.date, hm = yearHeatmapMap.get(ds), p = Almanac.parseDateStr(ds)
    b.className = 'hmCell' + (hm ? ` lv${hm.score}${hm.mem ? ' hasMem' : ''}` : '') + (ds === today ? ' today' : '')
    const words = `${p.month} 月 ${p.day} 日${hm ? ' · 有日志' : ''}${hm?.mem ? ' · 已入记忆' : ''}`
    b.dataset.tip = words
    b.setAttribute('aria-label', words)
    b.tabIndex = -1
  }
  const now = heatCells.find(b => b.dataset.date === today)
  ;(now || heatCells[0]).tabIndex = 0
  // 窄窗口里一年放不下，先停在今天这一段
  if (heatShown !== viewYear) {
    heatShown = viewYear
    const box = $('heatmapGrid').parentElement
    box.scrollLeft = now ? now.offsetLeft + now.offsetWidth * 4 - box.clientWidth : 0
  }
  paintTerms()
}

// 24 幅小画分到几帧里画，不挡住点按
function paintTerms() {
  const card = termCards[0]
  if (!card || !card.offsetWidth) return
  const key = `${isDark()}:${card.offsetWidth}`
  if (key === termsPainted) return
  termsPainted = key
  let i = 0
  const step = () => {
    if (termsPainted !== key || activeTab !== 'year') { if (termsPainted === key && i < 24) termsPainted = ''; return }
    const until = performance.now() + 9
    do {
      const canvas = termCards[i].firstElementChild
      Scenes.paintScene(canvas, { key: 'term_' + i, isHoliday: false, termIndex: i }, isDark(), { width: canvas.clientWidth, height: canvas.clientHeight })
      i++
    } while (i < 24 && performance.now() < until)
    if (i < 24) requestAnimationFrame(step)
  }
  requestAnimationFrame(step)
}

const TABS = [
  ['calendar', 'tabCalendar', 'viewCalendar'],
  ['reminders', 'tabReminders', 'viewReminders'],
  ['year', 'tabYear', 'viewYear'],
  ['vibe', 'tabVibe', 'viewVibe']
]
function switchTab(tab) {
  const prev = activeTab
  activeTab = tab
  for (const [name, tabId, viewId] of TABS) {
    const on = name === tab
    $(tabId).setAttribute('aria-selected', String(on))
    $(tabId).tabIndex = on ? 0 : -1
    if (on && $(viewId).hidden) replay($(viewId), 'settle')
    $(viewId).hidden = !on
  }
  $('exportIcsBtn').hidden = tab !== 'reminders'
  placeTabs()
  if (prev === 'vibe' && tab !== 'vibe') Vibe?.deactivate()
  if (tab === 'calendar') paintHead()
  if (tab === 'reminders') renderRemindersHub()
  if (tab === 'year') renderYearView()
  if (tab === 'vibe') Vibe?.activate()
}

// ---- Worker Data Loading & Saving ----
// 草稿属于 loadedDate 这一天，只有用户换日期、保存或明确放弃才会离开编辑区。
// 其他操作做完只刷新周围的内容，绝不重填正在写的字。

function setBusy(on) {
  if (on) busyDone = new Promise(resolve => { endBusy = resolve })
  busy = on
  updateSaveBtn()
  if (!on) endBusy()
}

async function loadState(year = viewYear, month = viewMonth) {
  const seq = ++stateSeq
  const res = await ask('state', { year, month })
  if (seq !== stateSeq) return
  revision = Math.max(revision, res.revision)
  viewYear = res.year
  viewMonth = res.month
  monthDaysMap = new Map((res.monthDays || []).map(d => [d.date, d]))
  yearHeatmapMap = new Map((res.yearHeatmap || []).map(d => [d.date, d]))
  allReminders = res.reminders || []
  pendingReminders = res.pendingReminders || []
  stats = res.stats || stats
  renderMonthGrid()
  renderInbox()
  if (activeTab === 'reminders') renderRemindersHub()
  if (activeTab === 'year') renderYearView()
}

// 一天可能要分几次读完。中途有别的写入就从头再读，免得把两个版本拼在一起。
async function fetchDay(date) {
  for (let attempt = 0; attempt < 5; attempt++) {
    let first = null, body = '', moments = [], from = 0, momentsFrom = 0
    while (true) {
      const res = await ask('day', { date, from, momentsFrom })
      if (!first) first = res
      else if (res.revision !== first.revision) { first = null; break }
      body += res.body || ''
      moments = moments.concat(res.day?.moments || [])
      if (res.next == null && res.nextMoment == null) break
      from = res.next ?? res.totalLength
      momentsFrom = res.nextMoment ?? moments.length
    }
    if (!first) continue
    const day = { ...first.day, moments }
    return {
      revision: first.revision,
      day,
      sameDayHistory: first.sameDayHistory || [],
      reminders: first.reminders || [],
      content: {
        title: day.title || '',
        mood: day.mood || '',
        tags: [...(day.tags || [])],
        sensitivity: day.sensitivity === 'secret' ? 'secret' : 'public',
        body
      }
    }
  }
  throw new Error('STALE')
}

const contentKey = c => JSON.stringify([c.title, c.mood, c.tags, c.sensitivity, c.body])

const readDraft = () => ({
  title: $('dayTitleInput').value,
  mood: draftMood,
  tags: [...draftTags],
  sensitivity: draftSensitivity,
  body: $('journalBody').value
})

async function loadDay(date, { discard = false } = {}) {
  const seq = ++daySeq, edit = calEpoch
  const fresh = await fetchDay(date)
  if (discard && !discarding && edit !== calEpoch) return
  if (seq !== daySeq || date !== selectedDate) return
  revision = Math.max(revision, fresh.revision)
  // R-6. 新日期的足迹单独读取，期间不能显示或拼入上一天的会话。
  if (currentFootprint.date !== date) {
    currentFootprint = { date, sessions: [], memories: [] }
    renderFootprint()
  }
  currentDay = fresh.day
  currentSameDay = fresh.sameDayHistory
  currentDayReminders = fresh.reminders

  if (discard || date !== loadedDate || !isDirty()) {
    loadedDate = date
    dayRevision = fresh.revision
    overwriteKey = ''
    $('dayTitleInput').value = fresh.content.title
    $('journalBody').value = fresh.content.body
    $('tagInput').value = ''
    draftMood = fresh.content.mood
    draftTags = [...fresh.content.tags]
    draftSensitivity = fresh.content.sensitivity
    savedSnapshot = readDraft()
    noteSave()
  } else if (contentKey(fresh.content) === contentKey(savedSnapshot)) {
    dayRevision = fresh.revision
  }

  lockEditor()
  renderBanner()
  renderMoodAndTags()
  renderDayReminders()
  renderMoments()
  renderJournalMemoryLinks()
  renderSameDayHistory()
  updateSaveBtn()
  void loadFootprint(date)
}

async function loadFootprint(date) {
  let fp = null
  try { fp = await window.Longe.calendarFootprint(date) } catch { /* 足迹只是参考，读不到就留空。 */ }
  if (date !== selectedDate || date !== loadedDate) return
  const next = fp?.date === date ? fp : { date, sessions: [], memories: [] }
  // 没有变化就不重排，正点着的那一行才不会被换掉
  if (JSON.stringify(next) === JSON.stringify(currentFootprint)) return
  currentFootprint = next
  renderFootprint()
}

const refreshAll = () => Promise.all([loadState(), loadDay(selectedDate)])

let aim = null // 正翻去的月份。还没读完又点了一下，就从它往下数
async function browseMonth(year, month) {
  const to = aim = [year, month]
  try { await loadState(year, month) }
  catch (err) { if (aim === to) setStatus(explainError(err), 'error') }
  if (aim === to) aim = null
}

async function selectDate(date) {
  if (calStarting) await calendarReady
  const day = Almanac.parseDateStr(date)
  if (!day || day.year < 2000 || day.year > 2050) return
  const nav = ++navSeq
  // 没存下来就留在原处。这里不算用户同意覆盖别处的改动。存的时候又改了，就再存一次。
  while (loadedDate && date !== loadedDate && isDirty()) {
    if (!await saveDay({ leaving: true })) return
    if (nav !== navSeq) return
  }
  selectedDate = date
  lockEditor()
  renderBanner()
  try {
    const y = +date.slice(0, 4), m = +date.slice(5, 7)
    if (y !== viewYear || m !== viewMonth) await loadState(y, m)
    else renderMonthGrid(true)
    if (nav === navSeq) {
      await loadDay(date)
      Vibe?.syncDate(date)
    }
  } catch (err) {
    if (nav !== navSeq) return
    if (loadedDate) selectedDate = loadedDate
    lockEditor()
    renderBanner()
    renderMonthGrid()
    setStatus(explainError(err), 'error')
  }
}

// 从别处点到某一天。原来点的那一行没有了，焦点就落在月历里的这一天
async function visit(date) {
  switchTab('calendar')
  await selectDate(date)
  if (!document.activeElement.offsetParent) focusDay() // 已经回到 body，或者还停在藏起来的那一页上
}
const focusDay = () => cellButtons[cells.findIndex(c => c.date === selectedDate)]?.focus({ preventScroll: true })

// 按写进 JSON 以后的字节数切段，不切开一个字符。
function chunkEnd(body, offset) {
  let used = 0, i = offset
  while (i < body.length) {
    const c = body.codePointAt(i)
    const cost = c > 0xffff ? 12 : c < 0x20 || c === 0x22 || c === 0x5c || (c >= 0x7f && c < 0xa0) || (c >= 0xd800 && c < 0xe000) ? 6 : c < 0x80 ? 1 : 3
    if (used + cost > CHUNK_BUDGET) break
    used += cost
    i += c > 0xffff ? 2 : 1
  }
  return i
}

async function sendDay(date, draft, rev) {
  const { body, ...fields } = draft
  const meta = { date, ...fields, revision: rev }
  if (chunkEnd(body, 0) >= body.length) return ask('saveDay', { ...meta, body, commit: true })
  let res, offset = 0, uploadId
  while (offset < body.length) {
    const end = chunkEnd(body, offset)
    res = await ask('saveDay', { ...meta, chunk: body.slice(offset, end), offset, total: body.length, uploadId, commit: end >= body.length })
    uploadId = res.uploadId || uploadId
    offset = end
  }
  return res
}

/** 存下编辑区里的草稿，成功才返回 true。失败时草稿原样留着。 */
async function saveDay({ leaving = false, explicit = false } = {}) {
  while (busy && leaving) await busyDone
  if (busy || locked() || window.Longe.signal.aborted) return false
  commitTag()
  if (!isDirty()) return true
  const date = loadedDate, draft = readDraft()
  setBusy(true)
  $('dayTitleInput').readOnly = $('journalBody').readOnly = leaving
  setStatus('正在保存…')
  try {
    let res = null, rev = dayRevision
    for (let attempt = 0; !res; attempt++) {
      try { res = await sendDay(date, draft, rev) }
      catch (err) {
        if (err?.message !== 'STALE' || attempt >= 3) throw err
        // 版本号变了不等于这一天变了，先看看这一天现在是什么样。
        const fresh = await fetchDay(date)
        const key = contentKey(fresh.content)
        // R-3.3. 换日、记入记忆、请 Agent 提炼都不能代替用户点「覆盖保存」。
        if (key !== contentKey(savedSnapshot) && key !== contentKey(draft) && (!explicit || key !== overwriteKey)) {
          if (!leaving) overwriteKey = key
          throw new Error(leaving ? 'CONFLICT_LEAVING' : 'CONFLICT')
        }
        rev = fresh.revision
      }
    }
    revision = Math.max(revision, res.revision)
    dayRevision = res.revision
    overwriteKey = ''
    savedSnapshot = draft
    noteSave()
    setStatus('已保存', 'ok')
    window.Longe.calendarChanged()
    void syncCalScratch()
  } catch (err) {
    setStatus('')
    noteSave(explainError(err))
    return false
  } finally {
    lockEditor()
    setBusy(false)
  }
  await refreshAll().catch(() => {})
  return true
}

async function discardDraft() {
  if (busy || locked()) return
  discarding = true
  setBusy(true)
  lockEditor()
  try {
    const seq = calEpoch, date = selectedDate
    await loadDay(date, { discard: true })
    if (date !== loadedDate || seq !== calEpoch || isDirty()) return
    if (!(await syncCalScratch()).saved) return setStatus('草稿还没清除，请稍后再试。', 'error')
    setStatus('已放弃草稿，载入最新内容', 'ok')
  } catch (err) { setStatus(explainError(err), 'error') }
  finally {
    discarding = false
    lockEditor()
    setBusy(false)
  }
}

/** 一次不涉及草稿正文的写入。版本号过期时刷新后再试一次；做完只刷新周围内容。 */
async function act(work, okText) {
  if (busy || window.Longe.signal.aborted) return false
  setBusy(true)
  let ok = false
  try {
    let res
    try { res = await work() }
    catch (err) {
      if (err?.message !== 'STALE') throw err
      await loadState()
      res = await work()
    }
    if (res?.revision) revision = Math.max(revision, res.revision)
    ok = true
    if (okText) setStatus(okText, 'ok')
    window.Longe.calendarChanged()
  } catch (err) {
    setStatus(explainError(err), 'error')
  }
  await refreshAll().catch(() => {})
  setBusy(false)
  return ok
}

async function addMoment(text) {
  if (!text.trim()) return
  const now = new Date()
  const time = String(now.getHours()).padStart(2, '0') + ':' + String(now.getMinutes()).padStart(2, '0')
  const date = selectedDate
  if (await act(() => ask('addMoment', { date, time, text: text.trim(), revision }), '已记下一条闪念') &&
      $('momentInput').value === text) {
    $('momentInput').value = ''
    fold()
    void syncCalScratch()
  }
}

function deleteMoment(momentId) {
  const date = currentDay.date
  return act(() => ask('updateMoment', { date, momentId, deleted: true, revision }), '已删除闪念')
}

function createReminder({ title, date, time, recurrence }) {
  return act(() => {
    const payload = { title: title.trim(), date, time: time || '', recurrence: recurrence || 'none', status: 'active', revision }
    if (payload.recurrence === 'lunar_yearly') {
      const info = Almanac.dayInfo(date)
      if (!info?.lunar) throw new Error('BAD_INPUT')
      payload.lunarMonth = info.lunar.month
      payload.lunarDay = info.lunar.day
      payload.lunarLeap = !!info.lunar.isLeap
    }
    return ask('saveReminder', payload)
  }, '已添加提醒')
}

// 在某一天里打勾，只算这一天做完了；重复提醒之后照常出现。
function toggleOccurrence(r) {
  const date = currentDay.date
  return act(() => ask('completeOccurrence', { id: r.id, date, done: !isDoneHere(r), revision }))
}

// 在提醒总览里打勾，是整条提醒结束或恢复。
function toggleReminderDone(r) {
  const status = r.status === 'done' ? 'active' : 'done'
  return act(() => {
    const now = allReminders.find(x => x.id === r.id) || r
    return ask('saveReminder', {
      id: now.id, title: now.title, date: now.date, time: now.time || '', notes: now.notes || '',
      recurrence: now.recurrence || 'none', lunarMonth: now.lunarMonth, lunarDay: now.lunarDay, lunarLeap: now.lunarLeap,
      status, revision
    })
  })
}

const removeReminder = id => act(() => ask('deleteReminder', { id, revision }), '已删除提醒')

const resolveInbox = (id, action) =>
  act(() => ask('resolveInboxReminder', { id, action, revision }), action === 'accept' ? '已收下提醒' : '已忽略待收提醒')

// 「仅本机」点一下就生效，不等保存：只改这一项，正文草稿不受影响。没存下来时按钮保持原样。
function toggleSensitivity() {
  if (locked()) return
  const date = loadedDate, sensitivity = draftSensitivity === 'secret' ? 'public' : 'secret'
  return act(async () => {
    const res = await ask('saveDay', { date, sensitivity, revision })
    if (date === loadedDate) draftSensitivity = savedSnapshot.sensitivity = sensitivity
    return res
  }, sensitivity === 'secret' ? '这一天已设为仅本机' : '这一天已允许模型回查')
}

async function pushSnippetToMemory(explicitText = '', momentId = null) {
  if (locked()) return
  let content = explicitText.trim()
  if (!content) {
    const area = $('journalBody')
    const start = area.selectionStart || 0, end = area.selectionEnd || 0
    if (end > start) content = area.value.slice(start, end).trim()
    else content = [ $('dayTitleInput').value.trim(), area.value.trim() ].filter(Boolean).join('\n').trim()
  }
  if (!content && currentDay?.moments?.length) {
    content = currentDay.moments.map(m => `[${m.time}] ${m.text}`).join('\n')
  }
  if (!content) {
    setStatus('先写一点日志或选中一段文字，再记入记忆。', 'error')
    return
  }
  const date = loadedDate
  if (isDirty() && !await saveDay()) return
  if (locked() || date !== loadedDate) return
  try {
    const res = await window.Longe.calendarSaveToMemory({ date, content, momentId, localOnly: savedSnapshot.sensitivity === 'secret' })
    if (res?.cancelled) return
    if (res?.ok) {
      setStatus('已存入 Longe 记忆', 'ok')
      await refreshAll().catch(() => {})
    } else if (res?.error) {
      setStatus(res.error, 'error')
    }
  } catch (err) {
    setStatus(explainError(err), 'error')
  }
}

async function distillRecentWithAgent() {
  const toDate = loadedDate
  if (locked() || (isDirty() && !await saveDay()) || toDate !== selectedDate) return
  const p = Almanac.parseDateStr(toDate)
  const startDt = new Date(p.year, p.month - 1, p.day - 6)
  const fromDate = Almanac.formatDate(startDt.getFullYear(), startDt.getMonth() + 1, startDt.getDate())
  try {
    const range = await ask('rangeDays', { fromDate, toDate, includeSecret: false })
    if (toDate !== selectedDate) return
    if (!range.days?.length) {
      setStatus(`${fromDate} 至 ${toDate} 暂无可提炼的公开日志。`, 'error')
      return
    }
    const res = await window.Longe.calendarDistillWithAgent({
      fromDate: range.fromDate,
      toDate: range.toDate,
      days: range.days,
      skippedSecret: range.skippedSecret || 0,
      omittedDays: range.omittedDays || 0
    })
    if (res?.ok) setStatus(`已将 ${res.count} 篇日志带入工作台草稿`, 'ok')
  } catch (err) {
    setStatus(explainError(err), 'error')
  }
}

function generateLocalDraftFromFootprint() {
  const lines = []
  if (locked()) return
  const doneRems = currentDayReminders.filter(isDoneHere)
  const openRems = currentDayReminders.filter(r => !isDoneHere(r))
  if (doneRems.length) {
    lines.push('### 今日已办')
    for (const r of doneRems) lines.push(`- [x] ${r.time ? r.time + ' ' : ''}${r.title}`)
    lines.push('')
  }
  if (openRems.length) {
    lines.push('### 仍待跟进')
    for (const r of openRems) lines.push(`- [ ] ${r.time ? r.time + ' ' : ''}${r.title}`)
    lines.push('')
  }
  if (currentFootprint.date === loadedDate && currentFootprint.sessions?.length) {
    lines.push('### 今日 Longe 工作主题')
    for (const s of currentFootprint.sessions) {
      lines.push(`- ${s.time} ${s.title}${s.project ? `（${s.project}）` : ''}`)
    }
    lines.push('')
  }
  if (!lines.length) {
    setStatus('今天暂无提醒或非无痕会话足迹可拼接。', 'error')
    return
  }
  const area = $('journalBody')
  const draft = lines.join('\n').trim()
  area.value = area.value.trim() ? area.value.trimEnd() + '\n\n' + draft : draft
  updateSaveBtn()
  markCalScratchDirty()
  setStatus('已本地生成草稿（尚未保存，可自行修改）', 'ok')
}

// ---- 搜索：边打边找，结果浮在搜索框下面 ----

let searchTimer = 0, searchSeq = 0
const searchList = node('div', null, 'searchList')
searchList.id = 'searchResults'
searchList.setAttribute('role', 'group')
searchList.setAttribute('aria-label', '搜索结果')
const hits = () => [...searchList.querySelectorAll('.hit')]
Controls.roam(searchList, hits, 1, step => { if (step < 0) $('searchInput').focus() })

// S-3. 输入改变或离开搜索立即撤销旧查询，迟到的结果不能抢走新菜单。
function cancelSearch() {
  clearTimeout(searchTimer)
  searchSeq++
}
function closeSearch() {
  cancelSearch()
  if (Controls.isOpen($('searchBar'))) Controls.hidePop()
}
async function runSearch() {
  clearTimeout(searchTimer)
  const q = $('searchInput').value.trim(), seq = ++searchSeq
  if (!q || document.activeElement !== $('searchInput')) return
  const current = () => seq === searchSeq && document.activeElement === $('searchInput')
  let res
  try { res = await ask('search', { query: q }) }
  catch (err) { if (current()) setStatus(explainError(err), 'error'); return }
  if (!current()) return
  const go = (date, title, text) => {
    const b = button(null, 'hit', () => {
      Controls.hidePop()
      void visit(date)
    })
    b.append(node('b', title), node('span', text))
    return b
  }
  const rows = [
    ...(res.hits || []).map(h => go(h.date, `${nearDate(h.date)}${h.title ? ' · ' + h.title : ''}`, h.snippet || '')),
    ...(res.reminders || []).map(r => {
      const targetDate = reminderTriggerDate(r)
      return go(targetDate, `提醒 · ${r.title}`, `${nearDate(targetDate)} ${r.time || '全天'}${r.notes ? ' · ' + r.notes : ''}`)
    })
  ]
  searchList.replaceChildren(...rows.length ? rows : [node('p', `没有找到「${q}」。`, 'emptyHint')])
  rows.forEach((b, i) => { b.tabIndex = i ? -1 : 0 })
  if (!Controls.isOpen($('searchBar'))) Controls.showPop($('searchBar'), searchList, { align: 'end', wide: 420, fit: true, back: $('searchInput') })
}

async function exportIcsFile() {
  try {
    let text = '', from = 0
    while (true) {
      const res = await ask('exportIcs', { from })
      text += res.text || ''
      if (res.next == null) break
      from = res.next
    }
    const name = `longe-calendar-${viewYear}.ics`
    if (typeof window.Longe.calendarExportIcs === 'function') {
      await window.Longe.calendarExportIcs(text, name)
    }
    setStatus('已导出 .ics 日历文件', 'ok')
  } catch (err) {
    setStatus(explainError(err), 'error')
  }
}

// ---- Wire Events ----

const placeTabs = Controls.glide($('viewTabs'), () => $('viewTabs').querySelector('[aria-selected="true"]'))
const placeStyleSwitch = Controls.glide($('uiStyleSwitch'), () => $('uiStyleSwitch').querySelector('[aria-checked="true"]'))
const UI_STYLES = ['qingliu', 'baici']
let uiStyle = 'qingliu'

function applyUiStyle(next, persist = false) {
  const style = next === 'baici' ? 'baici' : 'qingliu'
  uiStyle = style
  document.documentElement.dataset.style = style
  for (const btn of $('uiStyleSwitch').querySelectorAll('[data-ui-style]')) {
    const active = btn.dataset.uiStyle === style
    btn.setAttribute('aria-checked', String(active))
    btn.tabIndex = active ? 0 : -1
  }
  placeStyleSwitch()
  placeTabs(true)
  if (persist && !window.Longe.checking && typeof window.Longe.setUiStyle === 'function') {
    // D-151. Longe puts the page back to the saved style; this only says why.
    void window.Longe.setUiStyle(style).then(() => {
      if ($('statusLine').textContent.startsWith('界面风格没有存上')) setStatus('')
    }, err => setStatus('界面风格没有存上：' + explainError(err), 'error'))
  }
}

for (const btn of $('uiStyleSwitch').querySelectorAll('[data-ui-style]')) {
  btn.onclick = () => applyUiStyle(btn.dataset.uiStyle, true)
}
$('uiStyleSwitch').addEventListener('keydown', e => {
  const i = UI_STYLES.indexOf(uiStyle), n = UI_STYLES.length
  const to = { ArrowRight: (i + 1) % n, ArrowDown: (i + 1) % n, ArrowLeft: (i + n - 1) % n, ArrowUp: (i + n - 1) % n, Home: 0, End: n - 1 }[e.key]
  if (to == null) return
  e.preventDefault()
  applyUiStyle(UI_STYLES[to], true)
  $('uiStyleSwitch').querySelector(`[data-ui-style="${UI_STYLES[to]}"]`)?.focus()
})

for (const [name, tabId] of TABS) $(tabId).onclick = () => switchTab(name)
$('viewTabs').addEventListener('keydown', e => {
  const i = TABS.findIndex(([name]) => name === activeTab), n = TABS.length
  const to = { ArrowRight: (i + 1) % n, ArrowLeft: (i + n - 1) % n, Home: 0, End: n - 1 }[e.key]
  if (to == null) return
  e.preventDefault()
  switchTab(TABS[to][0])
  $(TABS[to][1]).focus()
})
$('todayBtn').onclick = async () => {
  const held = document.activeElement === $('todayBtn')
  await selectDate(Almanac.todayStr())
  if (held && $('todayBtn').hidden) focusDay()
}
$('inboxStrip').onclick = () => {
  switchTab('reminders')
  $('allInboxList').querySelector('.btn')?.focus({ preventScroll: true })
}
$('exportIcsBtn').onclick = () => void exportIcsFile()

const typed = () => {
  const some = !!$('searchInput').value
  $('searchBar').classList.toggle('set', some)
  $('searchCloseBtn').hidden = !some
}
$('searchBar').addEventListener('popclose', cancelSearch)
$('searchBar').addEventListener('focusout', e => {
  if (!$('searchBar').contains(e.relatedTarget) && !searchList.contains(e.relatedTarget)) closeSearch()
})
function scheduleSearch(e) {
  typed()
  closeSearch()
  if (!e.isComposing && $('searchInput').value.trim()) searchTimer = setTimeout(runSearch, 220)
}
$('searchInput').oninput = scheduleSearch
$('searchInput').addEventListener('compositionend', scheduleSearch)
$('searchInput').onfocus = e => { if ($('searchInput').value.trim() && !searchList.contains(e.relatedTarget)) void runSearch() } // 从结果里退回来的，不再弹一次
$('searchInput').onkeydown = e => {
  if (e.isComposing) return
  if (e.key === 'Enter') { e.preventDefault(); void runSearch() }
  else if (e.key === 'ArrowDown' && Controls.isOpen($('searchBar'))) { e.preventDefault(); hits()[0]?.focus() }
  else if (e.key === 'Escape') {
    closeSearch()
    if (!$('searchInput').value) $('searchInput').blur()
  }
}
$('searchCloseBtn').onclick = () => {
  $('searchInput').value = ''
  typed()
  closeSearch()
  $('searchInput').focus()
}

const stepMonth = by => {
  const [year, month] = aim || [viewYear, viewMonth], to = new Date(year, month - 1 + by, 1)
  if (to.getFullYear() >= 2000 && to.getFullYear() <= 2050) return browseMonth(to.getFullYear(), to.getMonth() + 1)
}
$('prevMonthBtn').onclick = () => void (span === 'week' ? stepWeek(-1) : stepMonth(-1))
$('nextMonthBtn').onclick = () => void (span === 'week' ? stepWeek(1) : stepMonth(1))
Controls.monthField($('monthBtn'), () => [viewYear, viewMonth], (y, m) => void browseMonth(y, m))
$('hmPrevYearBtn').onclick = () => void stepMonth(-12)
$('hmNextYearBtn').onclick = () => void stepMonth(12)
$('spanBtn').onclick = () => setSpan(span === 'week' ? 'month' : 'week')

// 方向键在日期之间走，走出这个月就翻过去
Controls.roam(grid, () => cellButtons, 7, async (step, i) => {
  const to = shiftDate(cells[i].date, step), p = Almanac.parseDateStr(to)
  if (p.year < 2000 || p.year > 2050) return
  if (!cells.some(c => c.date === to)) await browseMonth(p.year, p.month)
  const at = cells.findIndex(c => c.date === to)
  if (at < 0) return
  if (span === 'week') weekLine = Math.floor(at / 7)
  renderWeek(at)
  cellButtons[at].focus()
})
Controls.roam($('heatmapGrid'), () => heatCells, 7, null, true)

$('dayTitleInput').oninput = () => { updateSaveBtn(); markCalScratchDirty() }
$('journalBody').oninput = () => { updateSaveBtn(); markCalScratchDirty() }
$('dayTitleInput').onkeydown = e => { if (e.key === 'Enter' && !e.isComposing) { e.preventDefault(); $('journalBody').focus() } }
$('saveDayBtn').onclick = () => void saveDay({ explicit: true })
Controls.menu($('moreBtn'), [
  { id: 'draftFromFootprintBtn', icon: 'draft', text: '生成今日草稿', hint: '把提醒和会话标题拼成草稿，不调用模型', run: generateLocalDraftFromFootprint },
  { id: 'distillAgentBtn', icon: 'agent', text: '请 Agent 提炼', hint: '带上最近七天的日志，你看过再发送', run: () => void distillRecentWithAgent() },
  { id: 'pushMemoryBtn', icon: 'memory', text: '记入记忆', hint: '选中一段就只记这一段，没选就记整天', run: () => void pushSnippetToMemory() }
])

$('sensitivityBtn').onclick = () => void toggleSensitivity()
$('discardDraftBtn').onclick = () => void discardDraft()

// 按回车加上一个标签。没按回车的，保存和换日期时也一并算上
function commitTag() {
  const raw = $('tagInput').value.trim().replace(/^#+/, '').slice(0, 24)
  if (locked()) return
  $('tagInput').value = ''
  if (raw && !draftTags.includes(raw) && draftTags.length < 16) {
    draftTags.push(raw)
    renderMoodAndTags()
  }
  updateSaveBtn()
}
$('tagWrap').addEventListener('focusin', fitTags)
$('tagWrap').addEventListener('focusout', () => setTimeout(fitTags))
$('tagInput').oninput = () => { updateSaveBtn(); markCalScratchDirty() }
$('tagInput').onkeydown = e => {
  if (e.key === 'Enter' && !e.isComposing) {
    e.preventDefault()
    commitTag()
    markCalScratchDirty()
  } else if (e.key === 'Backspace' && !$('tagInput').value && draftTags.length && !locked()) {
    draftTags = draftTags.slice(0, -1)
    renderMoodAndTags()
    updateSaveBtn()
    markCalScratchDirty()
  }
}

const onEnter = (input, run) => {
  input.onkeydown = e => {
    if (e.key === 'Enter' && !e.isComposing) {
      e.preventDefault()
      run()
    }
  }
}
// 鼠标松开了才变高矮，不然按下去的那一下会落在别的东西上
const composers = [...document.querySelectorAll('.composer:not(.form)')]
let pressing = false
const fold = () => setTimeout(() => {
  if (!pressing) for (const box of composers) box.classList.toggle('open', box.contains(document.activeElement) || Controls.opensFrom(box) || [...box.querySelectorAll('input')].some(i => i.value) || !!box.querySelector('.chooser.set'))
})
for (const box of composers) {
  box.addEventListener('click', e => { if (!e.target.closest('button, input')) box.querySelector('input').focus() })
  for (const type of ['focusin', 'focusout', 'popclose', 'input']) box.addEventListener(type, fold)
}
document.addEventListener('pointerdown', () => { pressing = true }, true)
for (const type of ['pointerup', 'pointercancel', 'contextmenu']) document.addEventListener(type, () => { pressing = false; fold() }, true)
$('momentInput').addEventListener('input', markCalScratchDirty)
const submitMoment = () => void addMoment($('momentInput').value)
$('momentAddBtn').onclick = submitMoment
onEnter($('momentInput'), submitMoment)

// 两处新建提醒：当天的一条，和总览里带日期的一条
const setFullDate = Controls.dateField($('fullRemDate'))
const reminderForms = {}
function reminderForm(prefix, dateOf) {
  const title = $(prefix + 'Title'), clock = Controls.timeField($(prefix + 'Time'), $(prefix + 'TimeBtn'))
  let setRepeat
  setRepeat = Controls.chooser($(prefix + 'Recur'), RECUR, {
    onPick: value => { setRepeat(value); fold(); markCalScratchDirty() }
  })
  title.addEventListener('input', markCalScratchDirty)
  $(prefix + 'Time').addEventListener('input', markCalScratchDirty)
  $(prefix + 'Time').addEventListener('change', markCalScratchDirty)
  if (prefix === 'fullRem') $('fullRemDate').addEventListener('change', markCalScratchDirty)
  const read = () => ({
    title: title.value,
    date: dateOf(),
    time: $(prefix + 'Time').value,
    recurrence: $(prefix + 'Recur').value
  })
  const apply = form => {
    title.value = form.title || ''
    if (prefix === 'fullRem' && typeof form.date === 'string' && Almanac.parseDateStr(form.date)) setFullDate(form.date)
    if (typeof form.time === 'string') clock.set(form.time)
    if (typeof form.recurrence === 'string' && RECUR.some(([v]) => v === form.recurrence)) setRepeat(form.recurrence)
  }
  const submit = () => {
    const text = title.value, time = clock.read()
    if (!text.trim()) { title.focus(); return }
    if (time === null) {
      setStatus('没看懂这个时刻，写成 15:00 这样就行。', 'error')
      $(prefix + 'Time').focus()
      return
    }
    const date = dateOf(), recurrence = $(prefix + 'Recur').value
    void createReminder({ title: text, date, time, recurrence }).then(ok => {
      // A-11. 同一标题也可能接着改时刻、重复方式或日期。
      if (!ok || title.value !== text || $(prefix + 'Time').value !== time || $(prefix + 'Recur').value !== recurrence || dateOf() !== date) return
      title.value = ''
      clock.clear()
      setRepeat('none')
      fold()
      void syncCalScratch()
    })
  }
  $(prefix + 'AddBtn').onclick = submit
  onEnter(title, submit)
  onEnter($(prefix + 'Time'), submit)
  reminderForms[prefix] = { read, apply }
}
reminderForm('quickRem', () => selectedDate)
reminderForm('fullRem', () => $('fullRemDate').value || selectedDate)

document.addEventListener('keydown', e => {
  if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 's') {
    e.preventDefault()
    if (!$('saveDayBtn').disabled && activeTab === 'calendar') $('saveDayBtn').click()
  }
})

const repaint = () => {
  if (activeTab === 'calendar') { paintHead(); fitTags() }
  if (activeTab === 'reminders') paintHub()
  if (activeTab === 'year') paintTerms()
}
let resizeTimer = 0
new ResizeObserver(() => {
  clearTimeout(resizeTimer)
  resizeTimer = setTimeout(() => { renderWeek(); repaint() }, 90)
}).observe($('calApp'))
const narrow = matchMedia('(max-width: 819px)')
narrow.addEventListener('change', () => setSpan(narrow.matches ? 'week' : 'month', true))

window.addEventListener('longe:workspace', ({ detail }) => {
  if (detail?.preferences?.theme) {
    document.documentElement.dataset.theme = detail.preferences.theme
    repaint()
  }
  if (detail?.preferences?.uiStyle) {
    applyUiStyle(detail.preferences.uiStyle, false)
  }
  if (!detail?.calendarUpdated || window.Longe.checking || window.Longe.signal.aborted) return
  if (detail.calendarUpdated.openToday) {
    switchTab('calendar')
    void selectDate(Almanac.todayStr())
  } else if (typeof detail.calendarUpdated.openDate === 'string' && /^20\d{2}-\d{2}-\d{2}$/.test(detail.calendarUpdated.openDate)) {
    const targetDate = detail.calendarUpdated.openDate
    // D-127, R-103. Starting still restores the unsaved draft and its day; going elsewhere comes after that.
    void calendarReady.then(() => busyDone).then(async () => {
      await loadState(+targetDate.slice(0, 4), +targetDate.slice(5, 7))
      await visit(targetDate)
    }).catch(() => {})
  } else void busyDone.then(refreshAll).catch(() => {})
})

async function syncExternalChanges() {
  if (calStarting || busy || window.Longe.checking || window.Longe.signal.aborted) return
  void loadFootprint(selectedDate)
  try {
    const res = await ask('state', { year: viewYear, month: viewMonth })
    if (!busy && !window.Longe.signal.aborted && (res.revision !== revision || locked())) {
      await refreshAll()
      Vibe?.onExternalRevision()
    }
  } catch { /* Non-fatal background sync */ }
}
window.addEventListener('focus', () => void syncExternalChanges())
document.addEventListener('visibilitychange', () => { if (!document.hidden) void syncExternalChanges() })

window.Longe.signal.addEventListener('abort', () => {
  for (const el of document.querySelectorAll('button, input, textarea')) el.disabled = true
  setStatus('应用已停止或版本已变化', 'error')
})

// D-127, R-103. Temporary unsaved draft scratchpad for Calendar (journal + moment + reminder forms).
let calEpoch = 0, calSavedEpoch = 0, calTimer = 0, calInFlight = null
const calConflicts = []
const journalContentKey = c => JSON.stringify([c.title, c.mood, c.tags, c.body])

function buildCalScratch() {
  const journal = !locked() && isDirty() ? { ...readDraft(), pendingTag: $('tagInput').value } : null
  const moment = $('momentInput').value
  const quickRem = reminderForms.quickRem.read(), fullRem = reminderForms.fullRem.read()
  const hasReminder = r => r.title || r.time || r.recurrence !== 'none'
  if (!journal && !moment && !hasReminder(quickRem) && !hasReminder(fullRem) && !calConflicts.length) return null
  return {
    kind: 'calendar.v1', date: loadedDate || selectedDate,
    baseKey: journal ? journalContentKey(savedSnapshot) : null,
    journal, moment,
    quickRem: hasReminder(quickRem) ? quickRem : null,
    fullRem: hasReminder(fullRem) ? fullRem : null,
    // An unresolved journal must survive typing in a different form or on a different day.
    conflicts: calConflicts
  }
}

function markCalScratchDirty() {
  if (window.Longe.checking || !window.Longe.draft) return
  calEpoch++
  window.Longe.draft.setDirty?.(true)
  clearTimeout(calTimer)
  if (!window.Longe.signal.aborted) calTimer = setTimeout(flushCalScratchNow, 400)
}

function syncCalScratch() {
  markCalScratchDirty()
  return flushCalScratchNow()
}

function flushCalScratchNow() {
  clearTimeout(calTimer)
  return calInFlight ||= persistCalScratch().finally(() => { calInFlight = null })
}

async function persistCalScratch() {
  while (calSavedEpoch !== calEpoch) {
    const ep = calEpoch, data = buildCalScratch()
    try {
      if (window.Longe.signal.aborted) throw new Error('DENIED')
      if (data) await window.Longe.draft.write(data)
      else await window.Longe.draft.clear()
      calSavedEpoch = ep
    } catch (err) {
      if (ep === calEpoch) return { saved: false, hasUnsaved: !!data, reason: err?.message || 'UNAVAILABLE' }
    }
  }
  window.Longe.draft?.setDirty?.(false)
  return { saved: true, hasUnsaved: !!buildCalScratch() }
}

function applyCalJournalDraft(j) {
  $('dayTitleInput').value = j.title || ''
  $('journalBody').value = j.body || ''
  $('tagInput').value = j.pendingTag || ''
  draftMood = j.mood || ''
  draftTags = Array.isArray(j.tags) ? [...j.tags] : []
  renderMoodAndTags()
  updateSaveBtn()
  setStatus('已恢复未保存草稿', 'dirty')
}

function showCalConflictBanner() {
  const banner = $('draftConflictBanner'), d = calConflicts[0]
  banner.replaceChildren()
  banner.hidden = !d
  if (!d) return
  const msg = node('p', d.date + ' 的日志已在别处更新。草稿还在，你可以恢复或复制。')
  const acts = node('div', null, 'draftConflictActs')
  const applyBtn = button('恢复到编辑区', 'btn primary', async () => {
    if (busy || locked() || isDirty()) return setStatus('请先保存或放弃正在编辑的日志。', 'error')
    // Restoring an earlier date must never replace the day the user has since selected.
    if (d.date !== selectedDate) await selectDate(d.date)
    if (calConflicts[0] !== d || busy || locked() || loadedDate !== d.date || isDirty()) return
    calConflicts.shift()
    showCalConflictBanner()
    applyCalJournalDraft(d.journal)
    markCalScratchDirty()
  })
  const copyBtn = button('复制草稿', 'btn', async () => {
    const text = [d.journal.title, d.journal.body].filter(Boolean).join('\n\n')
    try { await navigator.clipboard.writeText(text); copyBtn.textContent = '已复制草稿' }
    catch {
      const field = banner.querySelector('textarea') || node('textarea')
      field.readOnly = true
      field.setAttribute('aria-label', '草稿内容')
      field.value = text
      banner.append(field)
      field.select()
      setStatus('已选中草稿，请手动复制。')
    }
  })
  const dropBtn = button('放弃草稿', 'btn', async () => {
    if (calConflicts[0] !== d) return
    calConflicts.shift()
    if (!(await syncCalScratch()).saved) {
      calConflicts.unshift(d)
      return setStatus('草稿还没清除，请稍后再试。', 'error')
    }
    showCalConflictBanner()
    setStatus('已放弃草稿')
  })
  acts.append(applyBtn, copyBtn, dropBtn)
  banner.replaceChildren(msg, acts)
  banner.hidden = false
}

async function restoreCalScratch() {
  if (window.Longe.checking || window.Longe.signal.aborted || !window.Longe.draft) return
  let saved
  try { saved = await window.Longe.draft.read() } catch { return }
  if (!saved?.exists || typeof saved.payload !== 'string' || window.Longe.signal.aborted) return
  let d
  try { d = JSON.parse(saved.payload) } catch { return }
  if (!d || d.kind !== 'calendar.v1') return
  if (d.date && Almanac.parseDateStr(d.date) && d.date !== selectedDate && (d.journal || d.moment || d.quickRem)) {
    selectedDate = d.date
    const y = +d.date.slice(0, 4), m = +d.date.slice(5, 7)
    if (y !== viewYear || m !== viewMonth) await loadState(y, m)
    else renderMonthGrid(true)
    await loadDay(d.date, { discard: true })
    if (window.Longe.signal.aborted) return
  }
  if (typeof d.moment === 'string' && !$('momentInput').value) $('momentInput').value = d.moment
  for (const prefix of ['quickRem', 'fullRem']) {
    const form = d[prefix]
    if (!form || typeof form.title !== 'string' || $(prefix + 'Title').value) continue
    reminderForms[prefix].apply(form)
  }
  fold()
  if (Array.isArray(d.conflicts)) calConflicts.push(...d.conflicts.filter(c => c?.journal && Almanac.parseDateStr(c.date)))
  if (d.journal && d.date === loadedDate) {
    if (d.baseKey && d.baseKey !== journalContentKey(savedSnapshot)) {
      calConflicts.push({ date: d.date, journal: d.journal })
    } else applyCalJournalDraft(d.journal)
  }
  showCalConflictBanner()
}

lockEditor()
setSpan(narrow.matches ? 'week' : 'month', true)
renderBanner()
renderMonthGrid()
renderMoodAndTags()
Vibe?.init({
  ask,
  getRevision: () => revision,
  setRevision: r => { if (typeof r === 'number') revision = Math.max(revision, r) },
  getSelectedDate: () => selectedDate,
  setStatus,
  explainError,
  appendToDraft: async (date, text) => {
    switchTab('calendar')
    if (date !== selectedDate) await selectDate(date)
    if (selectedDate !== date || loadedDate !== date || locked()) return
    const area = $('journalBody')
    area.value = area.value.trim() ? area.value.trimEnd() + '\n\n' + text : text
    updateSaveBtn()
    markCalScratchDirty()
    area.focus()
    setStatus('已将 Vibe Coding 痕迹填入当日日志草稿，确认后点击保存。', 'ok')
  }
})
applyUiStyle(window.Longe?.uiStyle || document.documentElement.dataset.style || 'qingliu', false)
placeTabs()
placeStyleSwitch(true)
window.Longe.draft?.onFlush(flushCalScratchNow)
window.Longe.ready()
// Keep input locked until the previous date and its draft have both been read (A-188).
const formFields = ['momentInput', 'quickRemTitle', 'quickRemTime', 'quickRemTimeBtn', 'quickRemRecur', 'fullRemTitle', 'fullRemDate', 'fullRemTime', 'fullRemTimeBtn', 'fullRemRecur']
for (const id of formFields) $(id).disabled = true
const calendarReady = window.Longe.checking ? Promise.resolve() : refreshAll().then(restoreCalScratch)
  .catch(err => setStatus(explainError(err), 'error'))
  .finally(() => {
    calStarting = false
    if (window.Longe.signal.aborted) return
    for (const id of formFields) $(id).disabled = false
    lockEditor()
    updateSaveBtn()
  })
