// D-121, Calendar R-1..R-7. Bundled Longe Calendar app backed by Longe.Calendar.Worker.
// Strictly offline, zero external network requests, every worker round-trip <= 64 KiB UTF-8 JSON.
const Almanac = globalThis.LongeAlmanac
const Scenes = globalThis.LongeCalendarScenes
const CHUNK_BUDGET = 32 * 1024

const MOODS = [
  ['calm', '平静'],
  ['focused', '专注'],
  ['joy', '喜悦'],
  ['tired', '疲惫'],
  ['reflective', '沉思']
]
const RECUR_LABELS = {
  none: '单次', daily: '每天', weekly: '每周', monthly: '每月', yearly: '每年', lunar_yearly: '农历每年'
}
const CAT_LABELS = { preference: '偏好', context: '背景', lesson: '经验', status: '状态' }

const $ = id => document.getElementById(id)
const node = (tag, text, cls) => {
  const el = document.createElement(tag)
  if (text != null) el.textContent = text
  if (cls) el.className = cls
  return el
}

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

function setStatus(text, kind = '') {
  const el = $('statusLine')
  el.textContent = text || ''
  el.className = 'statusLine' + (kind ? ' ' + kind : '')
}

function explainError(err) {
  const code = err?.message || String(err || '')
  const map = {
    STORAGE_PAUSED: '磁盘空间不足，当前仅可浏览，暂不能保存。',
    STALE: '内容刚在别处更新过，请再试一次。',
    CONFLICT: '这一天已在别处改过，草稿还在。再按一次保存会覆盖别处的改动。',
    CONFLICT_LEAVING: '这一天已在别处改过。请先保存或放弃草稿，再换日期。',
    INBOX_FULL: '待收提醒已满 50 条，请先处理已有条目。',
    PROVIDER_STOPPED: '日历后台程序未就绪，请稍后重试。',
    DENIED: '当前操作未获授权。',
    BAD_INPUT: '输入格式有误，请检查后重试。'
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
    JSON.stringify(draftTags) !== JSON.stringify(savedSnapshot.tags)
}

// 换日期还没读完时，编辑区里仍是上一天，先不让写。
const locked = () => loadedDate !== selectedDate

function lockEditor() {
  $('dayTitleInput').readOnly = $('journalBody').readOnly = locked()
}

function updateSaveBtn() {
  const dirty = !locked() && isDirty()
  $('saveDayBtn').disabled = busy || !dirty || window.Longe.signal.aborted
  $('discardDraftBtn').hidden = !dirty
  $('journalChars').textContent = `${$('journalBody').value.length} 字`
}

function renderBanner() {
  const info = Almanac.dayInfo(selectedDate)
  if (!info) return
  $('sceneDate').textContent = `${info.year} 年 ${info.month} 月 ${info.day} 日 · ${info.weekdayText}`
  const seal = $('sceneSeal')
  seal.textContent = info.scene.badge
  seal.className = 'sceneSeal' + (info.scene.isHoliday ? '' : ' termSeal')
  $('sceneLunar').textContent = info.lunar ? `${info.lunar.fullLabel}（${info.lunar.zodiac}年）` : ''
  $('sceneTerm').textContent = `${info.term.name} · ${info.term.pentadLabel} · ${info.term.pentadName}` +
    (info.statutory === 'off' ? ' · 法定节假日' : info.statutory === 'work' ? ' · 调休上班' : '')
  $('sceneNote').textContent = info.scene.note || ''
  const dark = document.documentElement.dataset.theme === 'dark'
  Scenes.paintScene($('sceneCanvas'), info.scene, dark)
}

function renderMonthGrid() {
  $('monthTitle').textContent = `${viewYear} 年 ${viewMonth} 月`
  const grid = $('daysGrid')
  grid.replaceChildren()
  const today = Almanac.todayStr()
  const cells = Almanac.monthGrid(viewYear, viewMonth)

  // Map reminders matching each visible cell date
  const remDates = new Set()
  for (const c of cells) {
    if (allReminders.some(r => r.status === 'active' && reminderMatchesCell(r, c))) remDates.add(c.date)
  }

  for (const c of cells) {
    const btn = document.createElement('button')
    btn.type = 'button'
    btn.className = 'dayCell' +
      (c.inMonth ? '' : ' outside') +
      (c.date === today ? ' today' : '') +
      (c.date === selectedDate ? ' selected' : '')
    btn.dataset.date = c.date
    btn.setAttribute('aria-label', `${c.date} ${c.lunar ? c.lunar.monthText + c.lunar.dayText : ''} ${c.festival || ''}`.trim())
    if (c.date === selectedDate) btn.setAttribute('aria-current', 'date')

    if (c.statutory === 'off' || c.statutory === 'work') {
      btn.append(node('span', c.statutory === 'off' ? '休' : '班', 'statBadge ' + c.statutory))
    }
    btn.append(node('span', String(c.day), 'dayNum'))
    btn.append(node('span', c.cellLabel, 'daySub' + (c.cellLabelKind !== 'lunar' ? ' ' + c.cellLabelKind : '')))

    const meta = monthDaysMap.get(c.date)
    const hasLog = !!(meta && (meta.hasBody || meta.momentCount > 0))
    const hasMem = !!(meta && meta.memoryLinkCount > 0)
    const hasRem = remDates.has(c.date)
    if (hasLog || hasRem || hasMem) {
      const dots = node('span', null, 'dayDots')
      if (hasLog) dots.append(node('span', null, 'dot log'))
      if (hasRem) dots.append(node('span', null, 'dot rem'))
      if (hasMem) dots.append(node('span', null, 'dot mem'))
      btn.append(dots)
    }

    btn.onclick = () => selectDate(c.date)
    grid.append(btn)
  }

  $('statDays').textContent = String(stats.totalDaysWithLogs || 0)
  $('statMoments').textContent = String(stats.totalMoments || 0)
  $('statMemories').textContent = String(stats.totalMemoryLinks || 0)
}

function reminderMatchesCell(r, cell) {
  if (r.date === cell.date) return true
  if (cell.date < r.date) return false
  const orig = Almanac.parseDateStr(r.date)
  if (!orig) return false
  if (r.recurrence === 'daily') return true
  if (r.recurrence === 'weekly') {
    const ow = new Date(orig.year, orig.month - 1, orig.day).getDay()
    return ow === cell.weekday
  }
  if (r.recurrence === 'monthly') {
    const last = new Date(cell.year, cell.month, 0).getDate()
    return cell.day === Math.min(orig.day, last)
  }
  if (r.recurrence === 'yearly') {
    const last = new Date(cell.year, cell.month, 0).getDate()
    return cell.month === orig.month && cell.day === Math.min(orig.day, last)
  }
  if (r.recurrence === 'lunar_yearly' && cell.lunar && r.lunarMonth && r.lunarDay) {
    return cell.lunar.month === r.lunarMonth && cell.lunar.day === r.lunarDay && (!!cell.lunar.isLeap === !!r.lunarLeap)
  }
  return false
}

function renderInboxInto(container, items) {
  container.replaceChildren()
  for (const r of items) {
    const box = node('div', null, 'inboxItem')
    box.append(node('div', r.title, 'inboxItemTitle'))
    const meta = [
      r.date + (r.time ? ' ' + r.time : ' 全天'),
      r.recurrence && r.recurrence !== 'none' ? RECUR_LABELS[r.recurrence] || r.recurrence : '',
      r.sourceLabel || 'Agent 提议'
    ].filter(Boolean).join(' · ')
    box.append(node('div', meta, 'inboxItemMeta'))
    if (r.notes) box.append(node('div', r.notes, 'inboxItemMeta'))
    const acts = node('div', null, 'inboxActions')
    const acceptBtn = node('button', '收下', 'primary')
    acceptBtn.type = 'button'
    acceptBtn.onclick = () => resolveInbox(r.id, 'accept')
    const dismissBtn = node('button', '忽略', 'quiet')
    dismissBtn.type = 'button'
    dismissBtn.onclick = () => resolveInbox(r.id, 'dismiss')
    acts.append(acceptBtn, dismissBtn)
    if (r.sessionPointer && r.sessionPointer.startsWith('longe://session/')) {
      const sid = r.sessionPointer.slice('longe://session/'.length)
      const jumpBtn = node('button', '回原会话', 'quiet')
      jumpBtn.type = 'button'
      jumpBtn.onclick = () => window.Longe.calendarOpenSession(sid).catch(() => {})
      acts.append(jumpBtn)
    }
    box.append(acts)
    container.append(box)
  }
}

function renderInbox() {
  const n = pendingReminders.length
  $('inboxCard').hidden = n === 0
  $('allInboxPanel').hidden = n === 0
  $('inboxCount').textContent = String(n)
  $('remTabBadge').textContent = n > 0 ? ` (${n})` : ''
  if (n > 0) {
    renderInboxInto($('inboxList'), pendingReminders)
    renderInboxInto($('allInboxList'), pendingReminders)
  }
}

function renderMoodAndTags() {
  const mg = $('moodGroup')
  mg.replaceChildren()
  for (const [key, label] of MOODS) {
    const b = node('button', label, 'moodBtn')
    b.type = 'button'
    b.setAttribute('aria-pressed', String(draftMood === key))
    b.onclick = () => {
      if (locked()) return
      draftMood = draftMood === key ? '' : key
      renderMoodAndTags()
      updateSaveBtn()
      markCalScratchDirty()
    }
    mg.append(b)
  }

  const lock = $('sensitivityBtn')
  const isSecret = draftSensitivity === 'secret'
  lock.setAttribute('aria-pressed', String(isSecret))
  lock.textContent = isSecret ? '仅本机 · 云模型不可读' : '公开 · 允许模型回查'

  const tl = $('tagList')
  tl.replaceChildren()
  for (const t of draftTags) {
    const chip = node('span', null, 'tagChip')
    chip.append(node('span', '#' + t))
    const rm = node('button', '×')
    rm.type = 'button'
    rm.setAttribute('aria-label', '移除标签 ' + t)
    rm.onclick = () => {
      if (locked()) return
      draftTags = draftTags.filter(x => x !== t)
      renderMoodAndTags()
      updateSaveBtn()
      markCalScratchDirty()
    }
    chip.append(rm)
    tl.append(chip)
  }
}

const isDoneHere = r => r.occurrenceDone ?? r.status === 'done'

function buildReminderRow(r, showDate = false) {
  const repeats = !!r.recurrence && r.recurrence !== 'none'
  const done = showDate ? r.status === 'done' : isDoneHere(r)
  const row = node('div', null, 'remRow' + (done ? ' done' : ''))
  const cb = document.createElement('input')
  cb.type = 'checkbox'
  cb.checked = done
  cb.title = !repeats ? (done ? '标为未完成' : '标为已完成')
    : showDate ? (done ? '恢复整条重复提醒' : '结束整条重复提醒')
    : r.status === 'done' ? '整条重复提醒已结束，可在「提醒」里恢复' : done ? '标为当天未完成' : '标为当天已完成，以后照常提醒'
  cb.setAttribute('aria-label', `${cb.title}：${r.title}`)
  cb.disabled = !showDate && repeats && r.status === 'done'
  cb.onchange = () => showDate ? toggleReminderDone(r) : toggleOccurrence(r)

  const main = node('div', null, 'remMain')
  main.append(node('div', r.title, 'remTitle'))
  const meta = node('div', null, 'remMeta')
  if (showDate) meta.append(node('span', r.date))
  meta.append(node('span', r.time || '全天'))
  if (r.recurrence && r.recurrence !== 'none') meta.append(node('span', RECUR_LABELS[r.recurrence] || r.recurrence, 'pill'))
  if (r.source === 'agent') meta.append(node('span', r.sourceLabel || 'Agent', 'pill agent'))
  if (r.notes) meta.append(node('span', r.notes))
  main.append(meta)

  const ops = node('div', null, 'remRowActions')
  if (r.sessionPointer && r.sessionPointer.startsWith('longe://session/')) {
    const sid = r.sessionPointer.slice('longe://session/'.length)
    const jump = node('button', '回会话', 'quiet')
    jump.type = 'button'
    jump.onclick = () => window.Longe.calendarOpenSession(sid).catch(() => {})
    ops.append(jump)
  }
  const del = node('button', '删除', 'quiet danger')
  del.type = 'button'
  del.onclick = () => removeReminder(r.id)
  ops.append(del)

  row.append(cb, main, ops)
  return row
}

function renderDayReminders() {
  const list = $('dayRemList')
  list.replaceChildren()
  const activeCount = currentDayReminders.filter(r => !isDoneHere(r)).length
  $('dayRemSub').textContent = currentDayReminders.length
    ? `${activeCount} 项待办 / 共 ${currentDayReminders.length} 项`
    : '今天暂无提醒'
  if (currentDayReminders.length === 0) {
    list.append(node('p', '在下方添加今日提醒，或直接告诉工作台 Agent 帮你记下来。', 'emptyHint'))
    return
  }
  for (const r of currentDayReminders) list.append(buildReminderRow(r, false))
}

function renderMoments() {
  const list = $('momentList')
  list.replaceChildren()
  const moments = currentDay?.moments || []
  if (moments.length === 0) {
    list.append(node('p', '今天还没有闪念，随时写一句留个时间戳。', 'emptyHint'))
    return
  }
  for (const m of moments) {
    const row = node('div', null, 'momentRow')
    row.append(node('span', m.time || '--:--', 'momentTime'))
    row.append(node('div', m.text, 'momentBody'))
    const ops = node('div', null, 'momentOps')
    if (m.memoryId) {
      ops.append(node('span', '已入记忆', 'pill mem'))
    } else {
      const memBtn = node('button', '记入记忆', 'quiet')
      memBtn.type = 'button'
      memBtn.onclick = () => pushSnippetToMemory(m.text, m.id)
      ops.append(memBtn)
    }
    const delBtn = node('button', '删', 'quiet danger')
    delBtn.type = 'button'
    delBtn.title = '删除这条闪念'
    delBtn.onclick = () => deleteMoment(m.id)
    ops.append(delBtn)
    row.append(ops)
    list.append(row)
  }
}

function renderJournalMemoryLinks() {
  const bar = $('memLinksBar')
  bar.replaceChildren()
  const links = currentDay?.memoryLinks || []
  for (const l of links) {
    const pill = node('span', `已入记忆 · ${CAT_LABELS[l.category] || l.category}`, 'pill mem')
    pill.title = l.excerpt || ''
    bar.append(pill)
  }
  $('journalSavedMeta').textContent = currentDay?.updatedAt
    ? '上次保存 ' + new Date(currentDay.updatedAt).toLocaleTimeString('zh-CN', { hour: '2-digit', minute: '2-digit' })
    : '尚未保存'
}

function renderSameDayHistory() {
  const panel = $('sameDayPanel')
  const list = $('sameDayList')
  list.replaceChildren()
  if (!currentSameDay.length) {
    panel.hidden = true
    return
  }
  panel.hidden = false
  for (const h of currentSameDay) {
    const row = node('div', null, 'footRow')
    const left = node('div')
    left.append(node('strong', h.date + (h.title ? ' · ' + h.title : '')))
    if (h.excerpt) left.append(node('div', h.excerpt))
    const openBtn = node('button', '查看', 'quiet')
    openBtn.type = 'button'
    openBtn.onclick = () => selectDate(h.date)
    row.append(left, openBtn)
    list.append(row)
  }
}

function renderFootprint() {
  const list = $('footprintList')
  list.replaceChildren()
  const sessions = currentFootprint.sessions || []
  const memories = currentFootprint.memories || []
  if (!sessions.length && !memories.length) {
    list.append(node('p', '这一天暂无非无痕工作台会话或新增记忆记录。', 'emptyHint'))
    return
  }
  for (const s of sessions) {
    const row = node('div', null, 'footRow')
    const left = node('div')
    left.append(node('strong', `${s.time} · ${s.title}`))
    if (s.project) left.append(node('span', ` （${s.project} · ${s.messageCount} 条消息）`))
    const jump = node('button', '打开会话', 'quiet')
    jump.type = 'button'
    jump.onclick = () => window.Longe.calendarOpenSession(s.sessionId).catch(() => {})
    row.append(left, jump)
    list.append(row)
  }
  for (const m of memories) {
    const row = node('div', null, 'footRow')
    row.append(node('span', `记忆 [${CAT_LABELS[m.category] || m.category}] ${m.content}`), node('span', m.time, 'num'))
    list.append(row)
  }
}

function renderRemindersHub() {
  const active = allReminders.filter(r => r.status === 'active')
  const done = allReminders.filter(r => r.status === 'done')
  $('activeRemCount').textContent = `${active.length} 项`
  $('doneRemCount').textContent = `${done.length} 项`
  const al = $('activeRemList'), dl = $('doneRemList')
  al.replaceChildren()
  dl.replaceChildren()
  if (!active.length) al.append(node('p', '暂无进行中的提醒。', 'emptyHint'))
  else for (const r of active) al.append(buildReminderRow(r, true))
  if (!done.length) dl.append(node('p', '暂无已完成提醒。', 'emptyHint'))
  else for (const r of done) dl.append(buildReminderRow(r, true))
  if (!$('fullRemDate').value) $('fullRemDate').value = selectedDate
}

function renderYearView() {
  $('yearHeatmapTitle').textContent = `${viewYear} 年日志足迹`
  $('termsGalleryTitle').textContent = `${viewYear} 年二十四节气岁时图鉴`

  const grid = $('heatmapGrid')
  grid.replaceChildren()
  for (let m = 1; m <= 12; m++) {
    const box = node('div', null, 'hmMonth')
    box.append(node('div', `${m} 月`, 'hmMonthTitle'))
    const cells = node('div', null, 'hmCells')
    const days = new Date(viewYear, m, 0).getDate()
    for (let d = 1; d <= days; d++) {
      const ds = Almanac.formatDate(viewYear, m, d)
      const hm = yearHeatmapMap.get(ds)
      const b = document.createElement('button')
      b.type = 'button'
      b.className = 'hmCell' + (hm ? ` lv${hm.score}${hm.mem ? ' hasMem' : ''}` : '')
      b.title = hm ? `${ds}（已记录${hm.mem ? ' · 已入记忆' : ''}）` : ds
      b.setAttribute('aria-label', b.title)
      b.onclick = () => {
        switchTab('calendar')
        selectDate(ds)
      }
      cells.append(b)
    }
    box.append(cells)
    grid.append(box)
  }

  const gallery = $('termsGallery')
  gallery.replaceChildren()
  for (const t of Almanac.solarTermDatesInYear(viewYear)) {
    const card = node('button', null, 'termCard')
    card.type = 'button'
    card.append(node('strong', t.name), node('span', t.date), node('span', t.note))
    card.onclick = () => {
      switchTab('calendar')
      selectDate(t.date)
    }
    gallery.append(card)
  }
}

function switchTab(tab) {
  activeTab = tab
  $('tabCalendar').setAttribute('aria-selected', String(tab === 'calendar'))
  $('tabReminders').setAttribute('aria-selected', String(tab === 'reminders'))
  $('tabYear').setAttribute('aria-selected', String(tab === 'year'))
  $('viewCalendar').hidden = tab !== 'calendar'
  $('viewReminders').hidden = tab !== 'reminders'
  $('viewYear').hidden = tab !== 'year'
  if (tab === 'reminders') renderRemindersHub()
  if (tab === 'year') renderYearView()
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
  const seq = ++daySeq
  const fresh = await fetchDay(date)
  if (seq !== daySeq || date !== selectedDate) return
  revision = Math.max(revision, fresh.revision)
  currentDay = fresh.day
  currentSameDay = fresh.sameDayHistory
  currentDayReminders = fresh.reminders

  if (discard || date !== loadedDate || !isDirty()) {
    loadedDate = date
    dayRevision = fresh.revision
    overwriteKey = ''
    $('dayTitleInput').value = fresh.content.title
    $('journalBody').value = fresh.content.body
    draftMood = fresh.content.mood
    draftTags = [...fresh.content.tags]
    draftSensitivity = fresh.content.sensitivity
    savedSnapshot = readDraft()
    $('discardDraftBtn').hidden = true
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
  if (date !== selectedDate) return
  currentFootprint = fp || { date, sessions: [], memories: [] }
  renderFootprint()
}

const refreshAll = () => Promise.all([loadState(), loadDay(selectedDate)])

async function browseMonth(year, month) {
  try { await loadState(year, month) }
  catch (err) { setStatus(explainError(err), 'error') }
}

async function selectDate(date) {
  if (!Almanac.parseDateStr(date)) return
  const nav = ++navSeq
  if (loadedDate && date !== loadedDate && isDirty()) {
    // 没存下来就留在原处。这里不算用户同意覆盖别处的改动。
    if (!await saveDay({ leaving: true })) return
    if (nav !== navSeq) return
  }
  selectedDate = date
  lockEditor()
  renderBanner()
  try {
    const y = +date.slice(0, 4), m = +date.slice(5, 7)
    if (y !== viewYear || m !== viewMonth) await loadState(y, m)
    else renderMonthGrid()
    if (nav === navSeq) await loadDay(date)
  } catch (err) {
    if (nav !== navSeq) return
    if (loadedDate) selectedDate = loadedDate
    lockEditor()
    renderBanner()
    renderMonthGrid()
    setStatus(explainError(err), 'error')
  }
}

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
async function saveDay({ leaving = false } = {}) {
  while (busy && leaving) await busyDone
  if (busy || locked() || window.Longe.signal.aborted) return false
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
        if (key !== contentKey(savedSnapshot) && key !== contentKey(draft) && (leaving || key !== overwriteKey)) {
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
    $('discardDraftBtn').hidden = true
    setStatus('已保存', 'ok')
    window.Longe.calendarChanged()
    void persistCalScratch()
  } catch (err) {
    setStatus(explainError(err), 'error')
    $('discardDraftBtn').hidden = false
    return false
  } finally {
    lockEditor()
    setBusy(false)
  }
  await refreshAll().catch(() => {})
  return true
}

async function discardDraft() {
  if (busy) return
  try {
    await loadDay(selectedDate, { discard: true })
    await clearCalScratchJournal()
    setStatus('已放弃草稿，载入最新内容', 'ok')
  } catch (err) { setStatus(explainError(err), 'error') }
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
      $('momentInput').value === text) $('momentInput').value = ''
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
  if (locked() || (isDirty() && !await saveDay())) return
  const p = Almanac.parseDateStr(selectedDate)
  const startDt = new Date(p.year, p.month - 1, p.day - 6)
  const fromDate = Almanac.formatDate(startDt.getFullYear(), startDt.getMonth() + 1, startDt.getDate())
  const toDate = selectedDate
  try {
    const range = await ask('rangeDays', { fromDate, toDate, includeSecret: false })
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
  if (currentFootprint.sessions?.length) {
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

async function runSearch() {
  const q = $('searchInput').value.trim()
  const box = $('searchResults')
  box.replaceChildren()
  if (!q) return
  try {
    const res = await ask('search', { query: q })
    if (!res.hits?.length && !res.reminders?.length) {
      box.append(node('p', '没有找到匹配的日志或提醒。', 'emptyHint'))
      return
    }
    for (const h of (res.hits || [])) {
      const btn = node('button', null, 'searchHit')
      btn.type = 'button'
      btn.append(node('strong', `${h.date}${h.title ? ' · ' + h.title : ''}`), node('span', h.snippet || ''))
      btn.onclick = () => {
        $('searchBar').hidden = true
        switchTab('calendar')
        selectDate(h.date)
      }
      box.append(btn)
    }
    for (const r of (res.reminders || [])) {
      const btn = node('button', null, 'searchHit')
      btn.type = 'button'
      btn.append(node('strong', `[提醒] ${r.date}${r.time ? ' ' + r.time : ''} · ${r.title}`), node('span', r.notes || r.sourceLabel || ''))
      btn.onclick = () => {
        $('searchBar').hidden = true
        switchTab('calendar')
        selectDate(r.date)
      }
      box.append(btn)
    }
  } catch (err) {
    setStatus(explainError(err), 'error')
  }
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

$('tabCalendar').onclick = () => switchTab('calendar')
$('tabReminders').onclick = () => switchTab('reminders')
$('tabYear').onclick = () => switchTab('year')
$('todayBtn').onclick = () => { switchTab('calendar'); void selectDate(Almanac.todayStr()) }
$('toggleSearchBtn').onclick = () => {
  $('searchBar').hidden = !$('searchBar').hidden
  if (!$('searchBar').hidden) $('searchInput').focus()
}
$('searchCloseBtn').onclick = () => { $('searchBar').hidden = true }
$('searchRunBtn').onclick = () => void runSearch()
$('searchInput').onkeydown = e => {
  if (e.key === 'Enter') { e.preventDefault(); void runSearch() }
  else if (e.key === 'Escape') $('searchBar').hidden = true
}
$('exportIcsBtn').onclick = () => void exportIcsFile()

$('prevMonthBtn').onclick = () => {
  let y = viewYear, m = viewMonth - 1
  if (m < 1) { m = 12; y-- }
  void browseMonth(y, m)
}
$('nextMonthBtn').onclick = () => {
  let y = viewYear, m = viewMonth + 1
  if (m > 12) { m = 1; y++ }
  void browseMonth(y, m)
}
$('prevYearBtn').onclick = () => void browseMonth(Math.max(2000, viewYear - 1), viewMonth)
$('nextYearBtn').onclick = () => void browseMonth(Math.min(2050, viewYear + 1), viewMonth)
$('hmPrevYearBtn').onclick = () => void browseMonth(Math.max(2000, viewYear - 1), viewMonth)
$('hmNextYearBtn').onclick = () => void browseMonth(Math.min(2050, viewYear + 1), viewMonth)

$('dayTitleInput').oninput = () => { updateSaveBtn(); markCalScratchDirty() }
$('journalBody').oninput = () => { updateSaveBtn(); markCalScratchDirty() }
$('momentInput').oninput = markCalScratchDirty
$('quickRemTitle').oninput = markCalScratchDirty
$('quickRemTime').onchange = markCalScratchDirty
$('quickRemRecur').onchange = markCalScratchDirty
$('fullRemTitle').oninput = markCalScratchDirty
$('fullRemDate').onchange = markCalScratchDirty
$('fullRemTime').onchange = markCalScratchDirty
$('fullRemRecur').onchange = markCalScratchDirty
$('saveDayBtn').onclick = () => void saveDay()
$('pushMemoryBtn').onclick = () => void pushSnippetToMemory()
$('distillAgentBtn').onclick = () => void distillRecentWithAgent()
$('draftFromFootprintBtn').onclick = generateLocalDraftFromFootprint
$('refreshFootprintBtn').onclick = () => void loadFootprint(selectedDate)

$('sensitivityBtn').onclick = () => void toggleSensitivity()
$('discardDraftBtn').onclick = () => void discardDraft()

$('tagInput').onkeydown = e => {
  if (e.key === 'Enter' && !e.isComposing) {
    e.preventDefault()
    if (locked()) return
    const raw = $('tagInput').value.trim().replace(/^#+/, '').slice(0, 24)
    if (raw && !draftTags.includes(raw) && draftTags.length < 16) {
      draftTags.push(raw)
      renderMoodAndTags()
      updateSaveBtn()
      markCalScratchDirty()
    }
    $('tagInput').value = ''
  }
}

const submitMoment = () => {
  void addMoment($('momentInput').value).then(() => { void persistCalScratch() })
}
$('momentAddBtn').onclick = submitMoment
$('momentInput').onkeydown = e => {
  if (e.key === 'Enter' && !e.isComposing) {
    e.preventDefault()
    submitMoment()
  }
}

const submitQuickRem = () => {
  const title = $('quickRemTitle').value
  if (!title.trim()) return
  void createReminder({
    title,
    date: selectedDate,
    time: $('quickRemTime').value,
    recurrence: $('quickRemRecur').value
  }).then(ok => {
    if (!ok) return
    $('quickRemTitle').value = ''
    $('quickRemTime').value = ''
    $('quickRemRecur').value = 'none'
    void persistCalScratch()
  })
}
$('quickRemAddBtn').onclick = submitQuickRem
$('quickRemTitle').onkeydown = e => {
  if (e.key === 'Enter' && !e.isComposing) {
    e.preventDefault()
    submitQuickRem()
  }
}

const submitFullRem = () => {
  const title = $('fullRemTitle').value
  const date = $('fullRemDate').value || selectedDate
  if (!title.trim()) return
  void createReminder({
    title,
    date,
    time: $('fullRemTime').value,
    recurrence: $('fullRemRecur').value
  }).then(ok => {
    if (!ok) return
    $('fullRemTitle').value = ''
    $('fullRemTime').value = ''
    $('fullRemRecur').value = 'none'
    void persistCalScratch()
  })
}
$('fullRemAddBtn').onclick = submitFullRem
$('fullRemTitle').onkeydown = e => {
  if (e.key === 'Enter' && !e.isComposing) {
    e.preventDefault()
    submitFullRem()
  }
}

document.addEventListener('keydown', e => {
  if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 's') {
    e.preventDefault()
    if (!$('saveDayBtn').disabled) void saveDay()
  }
})

window.addEventListener('resize', () => renderBanner())

window.addEventListener('longe:workspace', ({ detail }) => {
  if (detail?.preferences?.theme) {
    document.documentElement.dataset.theme = detail.preferences.theme
    renderBanner()
  }
  if (!detail?.calendarUpdated || window.Longe.checking || window.Longe.signal.aborted) return
  if (detail.calendarUpdated.openToday) {
    switchTab('calendar')
    void selectDate(Almanac.todayStr())
  } else void busyDone.then(refreshAll).catch(() => {})
})

async function syncExternalChanges() {
  if (busy || window.Longe.checking || window.Longe.signal.aborted) return
  try {
    const res = await ask('state', { year: viewYear, month: viewMonth })
    if (!busy && !window.Longe.signal.aborted && (res.revision !== revision || locked())) await refreshAll()
  } catch { /* Non-fatal background sync */ }
}
window.addEventListener('focus', () => void syncExternalChanges())
document.addEventListener('visibilitychange', () => { if (!document.hidden) void syncExternalChanges() })

window.Longe.signal.addEventListener('abort', () => {
  for (const el of document.querySelectorAll('button, input, textarea, select')) el.disabled = true
  setStatus('应用已停止或版本已变化', 'error')
})

// D-127, R-103. Temporary unsaved draft scratchpad for Calendar (journal + moment + reminder forms).
let calEpoch = 0, calSavedEpoch = 0, calTimer = 0, calInFlight = null, calLastError = null, calRestoring = false
const journalContentKey = c => JSON.stringify([c.title, c.mood, c.tags, c.body])

function buildCalScratch() {
  const journalDirty = !locked() && (
    $('dayTitleInput').value !== savedSnapshot.title ||
    $('journalBody').value !== savedSnapshot.body ||
    draftMood !== savedSnapshot.mood ||
    JSON.stringify(draftTags) !== JSON.stringify(savedSnapshot.tags)
  )
  const momentText = $('momentInput').value
  const quickTitle = $('quickRemTitle').value
  const fullTitle = $('fullRemTitle').value
  if (!journalDirty && !momentText.trim() && !quickTitle.trim() && !fullTitle.trim()) return null
  return {
    kind: 'calendar.v1',
    date: loadedDate || selectedDate,
    baseKey: journalDirty ? journalContentKey(savedSnapshot) : null,
    journal: journalDirty ? {
      title: $('dayTitleInput').value,
      body: $('journalBody').value,
      mood: draftMood,
      tags: [...draftTags]
    } : null,
    moment: momentText.trim() ? momentText : '',
    quickRem: quickTitle.trim() ? {
      title: quickTitle,
      time: $('quickRemTime').value,
      recurrence: $('quickRemRecur').value
    } : null,
    fullRem: fullTitle.trim() ? {
      title: fullTitle,
      date: $('fullRemDate').value,
      time: $('fullRemTime').value,
      recurrence: $('fullRemRecur').value
    } : null
  }
}

function markCalScratchDirty() {
  if (calRestoring || window.Longe.checking) return
  calEpoch++
  calLastError = null
  if (window.Longe.signal.aborted) return
  clearTimeout(calTimer)
  calTimer = setTimeout(() => {
    calInFlight = persistCalScratch().finally(() => { calInFlight = null })
  }, 400)
}

async function persistCalScratch() {
  if (window.Longe.checking || window.Longe.signal.aborted || !window.Longe.draft) return
  const ep = calEpoch
  const data = buildCalScratch()
  if (!data) {
    try { await window.Longe.draft.clear(); if (calEpoch === ep) { calSavedEpoch = ep; calLastError = null } }
    catch {}
    return
  }
  try {
    await window.Longe.draft.write(data)
    if (calEpoch === ep) { calSavedEpoch = ep; calLastError = null }
  } catch (err) {
    calLastError = err?.message || 'UNAVAILABLE'
  }
}

async function clearCalScratchJournal() {
  const banner = $('draftConflictBanner')
  if (banner) { banner.hidden = true; banner.replaceChildren() }
  calEpoch++
  await persistCalScratch()
}

async function flushCalScratchNow() {
  clearTimeout(calTimer)
  if (calInFlight) { try { await calInFlight } catch {} }
  const data = buildCalScratch()
  if (!data) {
    if (calSavedEpoch !== calEpoch && !window.Longe.signal.aborted) {
      try { await window.Longe.draft?.clear(); calSavedEpoch = calEpoch; calLastError = null } catch {}
    }
    return { saved: true, hasUnsaved: false, reason: null }
  }
  if (calSavedEpoch === calEpoch && !calLastError) return { saved: true, hasUnsaved: true, reason: null }
  if (window.Longe.signal.aborted) return { saved: false, hasUnsaved: true, reason: 'DENIED' }
  const ep = calEpoch
  try {
    await window.Longe.draft?.write(data)
    if (calEpoch === ep) calSavedEpoch = ep
    calLastError = null
    return { saved: true, hasUnsaved: true, reason: null }
  } catch (err) {
    calLastError = err?.message || 'UNAVAILABLE'
    return { saved: false, hasUnsaved: true, reason: calLastError }
  }
}

function applyCalJournalDraft(j) {
  calRestoring = true
  try {
    $('dayTitleInput').value = j.title || ''
    $('journalBody').value = j.body || ''
    draftMood = j.mood || ''
    draftTags = Array.isArray(j.tags) ? [...j.tags] : []
    renderMoodAndTags()
    updateSaveBtn()
    $('discardDraftBtn').hidden = false
    setStatus('已恢复未保存草稿', 'dirty')
  } finally {
    calRestoring = false
  }
}

function showCalConflictBanner(d) {
  const banner = $('draftConflictBanner')
  if (!banner) return
  const head = node('div', null, 'panelHead')
  const msg = node('p', '检测到该日此前未保存的草稿，但正式日志已在别处更新。未覆盖当前正式内容。')
  msg.style.margin = '0'
  const acts = node('div', null, 'dayActions')
  const applyBtn = node('button', '恢复到编辑区', 'primary')
  applyBtn.type = 'button'
  applyBtn.onclick = () => {
    banner.hidden = true
    banner.replaceChildren()
    applyCalJournalDraft(d.journal)
    overwriteKey = contentKey(savedSnapshot)
    markCalScratchDirty()
  }
  const copyBtn = node('button', '复制草稿')
  copyBtn.type = 'button'
  copyBtn.onclick = async () => {
    const text = [d.journal.title, d.journal.body].filter(Boolean).join('\n\n')
    try { await navigator.clipboard.writeText(text); copyBtn.textContent = '已复制草稿' }
    catch { setStatus('复制失败，请恢复到编辑区后手动复制', 'error') }
  }
  const dropBtn = node('button', '放弃草稿')
  dropBtn.type = 'button'
  dropBtn.onclick = () => { void clearCalScratchJournal(); setStatus('已放弃草稿') }
  acts.append(applyBtn, copyBtn, dropBtn)
  head.append(msg, acts)
  banner.replaceChildren(head)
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
    else renderMonthGrid()
    await loadDay(d.date, { discard: true })
    if (window.Longe.signal.aborted) return
  }
  calRestoring = true
  try {
    if (typeof d.moment === 'string' && d.moment && !$('momentInput').value) $('momentInput').value = d.moment
    if (d.quickRem && typeof d.quickRem.title === 'string' && !$('quickRemTitle').value) {
      $('quickRemTitle').value = d.quickRem.title
      if (typeof d.quickRem.time === 'string') $('quickRemTime').value = d.quickRem.time
      if (typeof d.quickRem.recurrence === 'string') $('quickRemRecur').value = d.quickRem.recurrence
    }
    if (d.fullRem && typeof d.fullRem.title === 'string' && !$('fullRemTitle').value) {
      $('fullRemTitle').value = d.fullRem.title
      if (typeof d.fullRem.date === 'string') $('fullRemDate').value = d.fullRem.date
      if (typeof d.fullRem.time === 'string') $('fullRemTime').value = d.fullRem.time
      if (typeof d.fullRem.recurrence === 'string') $('fullRemRecur').value = d.fullRem.recurrence
    }
  } finally {
    calRestoring = false
  }
  if (d.journal && !isDirty()) {
    const currentKey = journalContentKey(savedSnapshot)
    if (d.baseKey && d.baseKey !== currentKey) {
      showCalConflictBanner(d)
      return
    }
    applyCalJournalDraft(d.journal)
    calSavedEpoch = calEpoch
  }
}

lockEditor()
renderBanner()
renderMonthGrid()
renderMoodAndTags()
window.Longe.draft?.onFlush(flushCalScratchNow)
window.Longe.ready()
if (!window.Longe.checking) {
  void refreshAll().then(() => restoreCalScratch()).catch(err => setStatus(explainError(err), 'error'))
}
