// S-6 / R-6 / A-32, A-34. All content ships with the shell. No Host calls, storage or URL changes.
import { mountHelpDetail } from './help-detail/index.js'
import { mountHelpCover } from './help-cover.js'

const byId = id => document.getElementById(id)
const reader = byId('helpReader'), reading = byId('helpReading'), chapters = byId('helpChapters')
const search = byId('helpSearch'), menu = byId('helpMenu'), outline = byId('helpOutline')
const results = byId('helpResults'), matches = byId('helpMatches')
const narrow = matchMedia('(max-width: 760px)')
const allTopics = [...reading.querySelectorAll('article')]
let topics = []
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
  if (open) chapters.querySelector('[aria-current]').focus()
}
function clearSearch() {
  if (!results.hidden) mark(chapters,topics.indexOf(current),'page')
  search.value = ''
  byId('helpClear').hidden = results.hidden = true
  byId('helpShortcut').hidden = reading.hidden = outline.hidden = false
  matches.replaceChildren()
}
function goTo(heading) {
  heading.focus({preventScroll:true})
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
function showTopic(topic, heading = title(topic)) {
  if (!topics.includes(topic)) return
  reader.dataset.view = 'manual'
  toggleMenu(false)
  clearSearch()
  if (current !== topic) {
    current = topic
    for (const part of topics) part.hidden = part !== topic
    const index = topics.indexOf(topic)
    mark(chapters,index,'page')
    if (!narrow.matches) chapters.querySelector('[aria-current]').scrollIntoView({block:'nearest'})
    byId('helpPath').textContent = '帮助  /  ' + topic.dataset.group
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
  goTo(heading)
}
// D-27. Remove the opt-in lesson from the index, pager and search source together.
const lesson=byId('guideLesson'), link=byId('lessonLink'), paragraph=link.parentElement
function tutorialVisibility(show) {
  if (topics.length && topics.includes(lesson)===show) return
  const visible=reader.open && reader.dataset.view==='manual'
  const selected=current
  const query=search.value
  topics=allTopics.filter(topic=>show || topic!==lesson)
  if (show) paragraph.append(link)
  else { link.remove();lesson.hidden=true }
  current=null
  chapters.replaceChildren()
  for (const [i,topic] of topics.entries()) {
    if (topic.dataset.group !== topics[i-1]?.dataset.group)
      chapters.append(element('div',topic.dataset.group,'helpLabel'))
    chapters.append(button(title(topic).textContent,() => showTopic(topic)))
  }
  byId('helpPager').replaceChildren()
  matches.replaceChildren()
  if (visible) {
    showTopic(topics.includes(selected)?selected:byId('guideStart'))
    if (query) { search.value=query;find();search.focus() }
  }
}
window.addEventListener('longe:preferences',event=>tutorialVisibility(event.detail.showTutorial))
tutorialVisibility(document.documentElement.dataset.tutorial==='true')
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
  if (narrow.matches && chapters.contains(document.activeElement)) menu.focus()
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
let standaloneHelp = false
let returnFocusEl = null
function setHelpNotice(text = '') {
  if (!helpNotice) return
  helpNotice.textContent = text
  helpNotice.hidden = !text
}
byId('helpHome').onclick = () => {
  clearSearch()
  toggleMenu(false)
  setHelpNotice()
  cover.show()
}
if (byId('openHelp')) byId('openHelp').onclick = () => { returnFocusEl = byId('openHelp'); setHelpNotice(); cover.show() }
byId('helpClose').onclick = () => reader.close()
byId('helpDetach').onclick = () => {
  setHelpNotice()
  const topic = reader.dataset.view === 'intro' ? 'cover' :
    (current?.id?.startsWith('guide') ? current.id.slice('guide'.length).toLowerCase() : 'start')
  window.dispatchEvent(new CustomEvent('longe:detach-help', {
    detail: { topic, gap: topic === 'lesson' || topic === 'terms' ? gap : null,
      done(ok, message) {
        if (ok) reader.close()
        else setHelpNotice(message || '系统阻止了打开新窗口。你可以继续在当前窗口阅读帮助。')
      } }
  }))
}
window.addEventListener('longe:open-help', event => {
  const { topic = 'cover', gap: nextGap, standalone = false, returnFocus = null } = event.detail || {}
  standaloneHelp = !!standalone
  returnFocusEl = returnFocus
  reader.classList.toggle('detachedHelp', standaloneHelp)
  setHelpNotice()
  if (topic === 'cover') {
    if (standaloneHelp) {
      reader.dataset.view = 'intro'
      if (!reader.open) reader.show()
    } else cover.show()
    return
  }
  if (standaloneHelp) {
    if (!reader.open) reader.show()
    detail.open(topic, undefined, nextGap ?? undefined)
    return
  }
  detail.open(topic, returnFocus || byId('openSettings'), nextGap ?? undefined)
})
reader.onclose = () => {
  if (reader.open) return
  setHelpNotice()
  clearSearch()
  toggleMenu(false)
  if (standaloneHelp) return
  // Restore focus to the trigger inside Settings (or fall back to #openSettings / #toggleNav).
  const preferred = returnFocusEl && document.contains(returnFocusEl) && returnFocusEl.getClientRects().length ? returnFocusEl : null
  returnFocusEl = null
  const fallback = byId('openSettings')
  const target = preferred || (fallback?.getClientRects().length ? fallback : byId('toggleNav'))
  target?.focus({preventScroll:true})
}

// Offline exercise from docs/agent.md. Compare offsets from 10:00, never parse a local date.
const gaps = [...reader.querySelectorAll('[data-gap]')]
const times = [[-1,'09:59'],[0,'10:00'],[9,'10:09'],[10,'10:10']]
let gap = 0, selected = 0
function explain() {
  for (const option of gaps) option.setAttribute('aria-pressed',String(Number(option.dataset.gap) === gap))
  byId('helpRule').textContent = gap ? '最早可以在 10:10 开始。' : '最早可以在 10:00 开始。'
  for (const [i,[minutes,time]] of times.entries()) {
    const choice = byId('helpTimes').children[i]
    const verdict = minutes >= gap ? '允许' : '拒绝'
    choice.setAttribute('aria-pressed',String(minutes === selected))
    choice.lastElementChild.textContent = verdict
    if (minutes !== selected) continue
    const reason = minutes < 0 ? '上一场还没有结束，两场会重叠 1 分钟。' :
      minutes < gap ? '距离允许开始的时间还差 ' + (gap-minutes) + ' 分钟。' :
      minutes === gap ? '正好达到最早允许的开始时间。' : '上一场已经结束，且无需额外间隔。'
    byId('helpReason').textContent = time + ' ' + verdict + '。' + reason
  }
}
for (const option of gaps) option.onclick = () => { gap = Number(option.dataset.gap); explain() }
for (const [minutes,time] of times) {
  const choice = button('',() => { selected = minutes; explain() })
  choice.append(element('strong',time),element('span'))
  byId('helpTimes').append(choice)
}
explain()
