// S-6 / R-6 / A-32, A-34, S-27 / R-62 (#41). All content ships with the shell. No Host calls, storage or URL changes.
import { mountHelpDetail } from './help-detail/index.js'
import { mountHelpCover } from './help-cover.js'
import {
  MEETING_GAPS,
  MEETING_TIMES,
  diffGaps,
  earliestLabel,
  evaluateCell,
  evaluateGrid,
  evaluatePrediction,
  explainCell
} from './lesson-core.js'

const byId = id => document.getElementById(id)
const reader = byId('helpReader'), reading = byId('helpReading'), chapters = byId('helpChapters')
const search = byId('helpSearch'), menu = byId('helpMenu'), outline = byId('helpOutline')
const results = byId('helpResults'), matches = byId('helpMatches')
const narrow = matchMedia('(max-width: 760px)')
const isCompact = () => {
  const width = reader.getBoundingClientRect().width
  return width > 0 ? width <= 699 : narrow.matches
}
const allTopics = [...reading.querySelectorAll('article')]
const topics = [...allTopics]
const title = topic => topic.querySelector('h1')
let current, headings, selectedTop

function element(tag, text, cls) {
  const node = document.createElement(tag)
  if (text) node.textContent = text
  if (cls) node.className = cls
  return node
}
function button(text, action) {
  const control = element('button',text)
  control.onclick = action
  return control
}
function mark(nav, index, value) {
  nav.querySelectorAll('button').forEach((item,i) => {
    if (i === index) item.setAttribute('aria-current',value)
    else item.removeAttribute('aria-current')
  })
}

function toggleMenu(open) {
  reader.classList.toggle('showChapters',open)
  menu.setAttribute('aria-expanded',String(open))
  if (open) chapters.querySelector('[aria-current]')?.focus()
}
function clearSearch() {
  if (!results.hidden) mark(chapters,topics.indexOf(current),'page')
  search.value = ''
  byId('helpClear').hidden = results.hidden = true
  byId('helpShortcut').hidden = reading.hidden = outline.hidden = false
  matches.replaceChildren()
}
function goTo(heading, focus = true) {
  if (focus) heading.focus({preventScroll:true})
  const index = headings.indexOf(heading)
  reading.scrollTop = index < 0 ? 0 :
    reading.scrollTop + heading.getBoundingClientRect().top - reading.getBoundingClientRect().top - 28
  // At the end several headings can share the same scroll position. Keep the one the user chose.
  selectedTop = reading.scrollTop
  mark(outline,Math.max(0,index),'location')
}
reading.addEventListener('scroll',() => {
  if (!headings || reading.scrollTop === selectedTop) return
  selectedTop = undefined
  const top = reading.getBoundingClientRect().top + 40
  const end = reading.scrollTop + reading.clientHeight >= reading.scrollHeight - 1
  const index = end ? headings.length-1 : headings.findLastIndex(h => h.getBoundingClientRect().top <= top)
  mark(outline,Math.max(0,index),'location')
})
function showTopic(topic, heading = title(topic), focus = true) {
  if (!topics.includes(topic)) return
  reader.dataset.view = 'manual'
  toggleMenu(false)
  clearSearch()
  if (current !== topic) {
    current = topic
    for (const part of topics) part.hidden = part !== topic
    const index = topics.indexOf(topic)
    mark(chapters,index,'page')
    if (!isCompact()) chapters.querySelector('[aria-current]')?.scrollIntoView({block:'nearest'})
    byId('helpPath').textContent = '帮助与教程  /  ' + topic.dataset.group
    headings = [...topic.querySelectorAll('h2')]
    outline.replaceChildren(element('div','本页目录','helpLabel'))
    for (const h of headings) {
      h.tabIndex = -1
      outline.append(button(h.textContent,() => goTo(h)))
    }
    const pager = byId('helpPager')
    pager.replaceChildren()
    for (const [step,label] of [[-1,'上一篇'],[1,'下一篇']]) {
      const target = topics[index+step]
      if (!target) continue
      const next = button('',() => showTopic(target))
      next.append(element('span',label),title(target).textContent)
      if (step > 0) next.className = 'helpNext'
      pager.append(next)
    }
  }
  goTo(heading, focus)
}
// D-67. All built-in help articles, including the offline meeting-room exercise, live permanently inside Settings.
for (const [i,topic] of topics.entries()) {
  if (topic.dataset.group !== topics[i-1]?.dataset.group)
    chapters.append(element('div',topic.dataset.group,'helpLabel'))
  chapters.append(button(title(topic).textContent,() => showTopic(topic)))
}
reading.addEventListener('click',event=>{
  const target=event.target.closest('[data-topic]')
  if (target) showTopic(byId(target.dataset.topic))
})

// Search the actual articles a section at a time, including the lead, with no second copy of the text.
function addMatch(topic, heading, content, term) {
  const top = heading === title(topic)
  const groupHit = top && topic.dataset.group.toLowerCase().includes(term)
  const headingHit = groupHit || heading.textContent.toLowerCase().includes(term)
  const text = [...content].map(node => node.textContent).join(' ').replace(/\s+/g,' ').trim()
  const index = text.toLowerCase().indexOf(term)
  if (index < 0 && !headingHit) return
  const item = button('',() => showTopic(topic,heading))
  const prefix = top ? (groupHit ? topic.dataset.group : '') : title(topic).textContent
  const label = (prefix ? prefix + ' · ' : '') + heading.textContent
  const name = element('strong'), preview = element('span')
  if (headingHit) {
    const start = label.toLowerCase().indexOf(term)
    name.append(label.slice(0,start),element('mark',label.slice(start,start+term.length)),label.slice(start+term.length))
    preview.textContent = text.length > 58 ? text.slice(0,58) + '…' : text
  } else {
    name.textContent = label
    // Prefer a whole sentence around the match. Bound the preview even for long paragraphs.
    const end = index + term.length
    const from = text.slice(0,index).lastIndexOf('。') + 1
    const stop = text.indexOf('。',end)
    const before = text.slice(from,index).trimStart()
    const after = text.slice(end,stop < 0 ? text.length : stop+1)
    preview.append(before.length > 28 ? '…' + before.slice(-28) : before,
      element('mark',text.slice(index,end)),after.length > 50 ? after.slice(0,50) + '…' : after)
  }
  item.append(name,preview)
  matches.append(item)
}
function find() {
  const term = search.value.trim().toLowerCase()
  if (!term) return clearSearch()
  if (results.hidden) mark(chapters,-1,'page')
  toggleMenu(false)
  reading.hidden = outline.hidden = byId('helpShortcut').hidden = true
  results.hidden = byId('helpClear').hidden = false
  matches.replaceChildren()
  for (const topic of topics) {
    addMatch(topic,title(topic),topic.querySelectorAll(':scope > p, .helpIntro p'),term)
    for (const section of topic.querySelectorAll('section'))
      addMatch(topic,section.querySelector('h2'),section.querySelectorAll(':scope > :not(h2)'),term)
  }
  const count = matches.childElementCount
  byId('helpCount').textContent = count ? '找到 ' + count + ' 条结果' : '没有找到匹配的内容'
  if (!count) {
    matches.append(element('p','试试更短的词，例如「安装」「导出」或「会话」。'),
      button('返回正文',() => showTopic(current)))
  }
  results.scrollTop = 0
}
search.oninput = find
search.onkeydown = event => {
  if (event.isComposing || results.hidden) return
  if (event.key === 'Enter' && matches.firstElementChild?.matches('button')) matches.firstElementChild.click()
  if (event.key === 'ArrowDown') {
    event.preventDefault()
    matches.querySelector('button')?.focus()
  }
}
byId('helpClear').onclick = () => { clearSearch(); search.focus() }
byId('helpShortcut').textContent = /Mac/i.test(navigator.platform) ? '⌘ K' : 'Ctrl K'
menu.onclick = () => {
  clearSearch()
  toggleMenu(!reader.classList.contains('showChapters'))
}
narrow.onchange = () => {
  if (!reader.open) return
  toggleMenu(false)
  if (isCompact() && chapters.contains(document.activeElement)) menu.focus()
}
reader.onkeydown = event => {
  if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === 'k') {
    event.preventDefault()
    if (reader.dataset.view === 'intro') detail.open('start')
    toggleMenu(false)
    search.focus()
    search.select()
  }
}
reader.oncancel = event => {
  if (helpMode === 'embedded') {
    event.preventDefault()
    return
  }
  if (!results.hidden) {
    event.preventDefault()
    clearSearch()
    search.focus()
  } else if (reader.classList.contains('showChapters')) {
    event.preventDefault()
    toggleMenu(false)
    menu.focus()
  }
}
const detail = mountHelpDetail(reader,showTopic)
const cover = mountHelpCover(reader,detail,search)
const helpNotice = byId('helpNotice')
const practiceSection = byId('helpWorkbenchPractice')
const practiceStartBtn = byId('startWorkbenchPractice')
const practiceHint = byId('helpPracticeHint')
const practiceSessionsBox = byId('helpPracticeSessions')
const originalParent = reader.parentNode
// Explicit presentation mode: 'closed' | 'modal' | 'embedded' | 'detached'
let helpMode = 'closed'
let suppressCloseFocus = false
let detachEpoch = 0
let returnFocusEl = null
let practiceBridge = null
function closeQuietly() {
  if (!reader.open) return
  suppressCloseFocus = true
  reader.close()
}
function ensureDialogMode(inline) {
  if (!reader.open) return
  const isModal = typeof reader.matches === 'function' && reader.matches(':modal')
  if (isModal === inline) closeQuietly()
}
function setHelpNotice(text = '') {
  if (!helpNotice) return
  helpNotice.textContent = text
  helpNotice.hidden = !text
}
export function syncHelpPractice(bridge = practiceBridge) {
  practiceBridge = bridge
  if (!practiceSection) return
  if (helpMode === 'detached' || !bridge) {
    practiceSection.hidden = true
    return
  }
  practiceSection.hidden = false
  const canStart = !!bridge.canStart
  if (practiceStartBtn) {
    practiceStartBtn.disabled = !canStart
    practiceStartBtn.onclick = () => { if (canStart) bridge.start({ exercise: true }) }
  }
  if (practiceHint) {
    practiceHint.textContent = canStart ? '' : '请先在「应用管理」启用 Agent 工作台后再开始实操练习。'
    practiceHint.hidden = canStart
  }
  if (practiceSessionsBox) {
    const items = bridge.sessions || []
    practiceSessionsBox.replaceChildren()
    practiceSessionsBox.hidden = !items.length
    if (items.length) {
      practiceSessionsBox.append(element('h3', '继续练习'))
      const list = element('div', '', 'helpPracticeList')
      for (const item of items) {
        const b = element('button', '', 'helpPracticeRow')
        b.type = 'button'
        b.disabled = !!item.broken
        const meta = [item.busy ? '执行中' : '', item.hasDraft ? '有草稿' : '', item.readOnly ? '只读' : '',
          item.updated ? new Date(item.updated).toLocaleString('zh-CN') : ''].filter(Boolean).join(' · ')
        b.append(element('span', item.title || '会议室练习', 'helpPracticeTitle'))
        if (meta) b.append(element('small', meta, 'helpPracticeMeta'))
        b.onclick = () => bridge.start({ session: item.session })
        list.append(b)
      }
      practiceSessionsBox.append(list)
    }
  }
}
export function mountEmbeddedHelp(container, { topic = 'cover', gap: nextGap = null, focusContent = true, practice = null } = {}) {
  detachEpoch++
  ensureDialogMode(true)
  helpMode = 'embedded'
  returnFocusEl = null
  reader.classList.remove('detachedHelp')
  reader.classList.add('embeddedHelp')
  setHelpNotice()
  clearSearch()
  toggleMenu(false)
  if (reader.parentNode !== container) container.append(reader)
  syncHelpPractice(practice)
  if (topic === 'cover') {
    cover.show({ focus: focusContent })
  } else {
    if (!reader.open) reader.show()
    if (nextGap != null && (topic === 'terms' || topic === 'lesson')) {
      const opt = [...reading.querySelectorAll('#guideLesson [data-gap]')].find(b => Number(b.dataset.gap) === nextGap)
      opt?.click()
    }
    const target = byId('guide' + topic.slice(0,1).toUpperCase() + topic.slice(1)) || byId('guideStart')
    showTopic(target, title(target), focusContent)
  }
}
export function unmountEmbeddedHelp() {
  if (helpMode !== 'embedded') return
  detachEpoch++
  helpMode = 'closed'
  setHelpNotice()
  clearSearch()
  toggleMenu(false)
  closeQuietly()
  reader.classList.remove('embeddedHelp')
  if (originalParent && reader.parentNode !== originalParent) originalParent.append(reader)
}
export function handleEmbeddedEscape() {
  if (helpMode !== 'embedded' || !reader.open) return false
  if (!results.hidden) {
    clearSearch()
    search.focus()
    return true
  }
  if (reader.classList.contains('showChapters')) {
    toggleMenu(false)
    menu.focus()
    return true
  }
  return false
}
export function isEmbeddedHelpOpen() {
  return helpMode === 'embedded' && reader.open
}
byId('helpHome').onclick = () => {
  clearSearch()
  toggleMenu(false)
  setHelpNotice()
  cover.show()
}
byId('helpClose').onclick = () => reader.close()
byId('helpDetach').onclick = () => {
  setHelpNotice()
  const epoch = ++detachEpoch
  const topic = reader.dataset.view === 'intro' ? 'cover' :
    (current?.id?.startsWith('guide') ? current.id.slice('guide'.length).toLowerCase() : 'start')
  window.dispatchEvent(new CustomEvent('longe:detach-help', {
    detail: { topic, gap: topic === 'lesson' || topic === 'terms' ? gap : null,
      done(ok, message) {
        if (epoch !== detachEpoch || helpMode === 'closed') return
        if (ok) {
          if (helpMode !== 'embedded') reader.close()
        } else setHelpNotice(message || '系统阻止了打开新窗口。你可以继续在当前窗口阅读帮助。')
      } }
  }))
}
window.addEventListener('longe:open-help', event => {
  const { topic = 'cover', gap: nextGap, standalone = false, returnFocus = null } = event.detail || {}
  detachEpoch++
  ensureDialogMode(!!standalone)
  helpMode = standalone ? 'detached' : 'modal'
  returnFocusEl = returnFocus
  reader.classList.remove('embeddedHelp')
  reader.classList.toggle('detachedHelp', !!standalone)
  if (originalParent && reader.parentNode !== originalParent) originalParent.append(reader)
  syncHelpPractice(null)
  setHelpNotice()
  clearSearch()
  toggleMenu(false)
  if (topic === 'cover') {
    if (standalone) {
      reader.dataset.view = 'intro'
      if (!reader.open) reader.show()
    } else cover.show()
    return
  }
  if (standalone) {
    if (!reader.open) reader.show()
    detail.open(topic, undefined, nextGap ?? undefined)
    return
  }
  detail.open(topic, returnFocus || byId('openSettings'), nextGap ?? undefined)
})
reader.onclose = () => {
  if (reader.open) return
  const wasSuppressed = suppressCloseFocus
  suppressCloseFocus = false
  const prevMode = helpMode
  if (!wasSuppressed) helpMode = 'closed'
  setHelpNotice()
  clearSearch()
  toggleMenu(false)
  if (wasSuppressed || prevMode === 'detached' || prevMode === 'embedded') return
  // Restore focus to the trigger inside Settings (or fall back to #openSettings / #toggleNav).
  const preferred = returnFocusEl && document.contains(returnFocusEl) && returnFocusEl.getClientRects().length ? returnFocusEl : null
  returnFocusEl = null
  const fallback = byId('openSettings')
  const target = preferred || (fallback?.getClientRects().length ? fallback : byId('toggleNav'))
  target?.focus({preventScroll:true})
}

// Offline exercise from S-27 / R-62 (#41). Uses lesson-core.js pure evaluator; zero storage/network.
const gaps = [...reader.querySelectorAll('[data-gap]')]
const predictButtons = [...reader.querySelectorAll('[data-predict]')]
const revealBtn = byId('helpReveal')
const resetBtn = byId('helpLessonReset')
const predictStatus = byId('helpPredictStatus')
const revealPanel = byId('helpRevealPanel')
const matrixBody = byId('helpMatrix')?.querySelector('tbody')
const flipSummary = byId('helpFlipSummary')
const bringBtn = byId('helpBringToProject')
let gap = 0, selected = 0, prediction = null, revealed = false

function renderMatrix() {
  if (!matrixBody) return
  const grid = evaluateGrid()
  const diff = diffGaps()
  const rows = MEETING_GAPS.map(rowGap => {
    const tr = document.createElement('tr')
    if (rowGap === gap) tr.className = 'helpActiveRow'
    const th = element('th', `${rowGap} 分钟`)
    th.scope = 'row'
    if (rowGap === gap) th.append(element('span', '当前', 'helpCellBadge current'))
    tr.append(th)
    MEETING_TIMES.forEach((slot, i) => {
      const verdict = grid[rowGap][i]
      const flipped = diff.flipped.includes(slot.label)
      const td = element('td', '')
      td.dataset.rowGap = String(rowGap)
      td.dataset.time = slot.label
      td.className = flipped ? 'helpCellFlipped' : 'helpCellUnchanged'
      const text = element('strong', verdict)
      const badge = element('span', flipped ? '翻转' : '未变', 'helpCellBadge ' + (flipped ? 'flip' : 'stay'))
      td.append(text, badge)
      tr.append(td)
    })
    return tr
  })
  matrixBody.replaceChildren(...rows)
  if (flipSummary) {
    flipSummary.textContent = `切换间隔（0 ↔ 10 分钟）仅翻转：${diff.flipped.join('、')}；保持不变：${diff.unchanged.join('、')}。`
  }
}

function explain() {
  for (const option of gaps) option.setAttribute('aria-pressed', String(Number(option.dataset.gap) === gap))
  byId('helpRule').textContent = `最早可以在 ${earliestLabel(gap)} 开始。`
  for (const [i, slot] of MEETING_TIMES.entries()) {
    const choice = byId('helpTimes').children[i]
    const verdict = evaluateCell(gap, slot.minutes)
    choice.setAttribute('aria-pressed', String(slot.minutes === selected))
    choice.lastElementChild.textContent = verdict
    if (slot.minutes !== selected) continue
    byId('helpReason').textContent = explainCell(gap, slot.minutes)
  }
  for (const btn of predictButtons) {
    btn.setAttribute('aria-pressed', String(btn.dataset.predict === prediction))
  }
  const feedback = evaluatePrediction(gap, prediction)
  if (revealPanel) revealPanel.hidden = !revealed
  if (predictStatus) {
    predictStatus.textContent = revealed
      ? feedback.message
      : prediction
        ? `已记录你的预测「${prediction}」。点「揭示结果」查看八格判定表与翻转原因。`
        : '尚未揭示。先选你对 10:00 的预测，再揭示结果。'
  }
  if (revealed) renderMatrix()
}

for (const option of gaps) option.onclick = () => { gap = Number(option.dataset.gap); explain() }
for (const btn of predictButtons) btn.onclick = () => { prediction = btn.dataset.predict; explain() }
if (revealBtn) revealBtn.onclick = () => {
  if (!prediction) {
    if (predictStatus) predictStatus.textContent = '请先选择「预测：允许」或「预测：拒绝」，再揭示结果。'
    predictButtons[0]?.focus({ preventScroll: true })
    return
  }
  revealed = true
  explain()
}
if (resetBtn) resetBtn.onclick = () => {
  gap = 0
  selected = 0
  prediction = null
  revealed = false
  explain()
  predictButtons[0]?.focus({ preventScroll: true })
}
if (bringBtn) bringBtn.onclick = event => {
  window.dispatchEvent(new CustomEvent('longe:open-m3-transfer', {
    detail: { returnFocus: event.currentTarget, gap, prediction }
  }))
}
for (const slot of MEETING_TIMES) {
  const choice = button('', () => { selected = slot.minutes; explain() })
  choice.append(element('strong', slot.label), element('span'))
  byId('helpTimes').append(choice)
}
explain()
