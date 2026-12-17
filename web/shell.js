// S-1..S-9. The management shell never reads the contents of a user application on startup.
import { createLayout } from './workspace.js'
import { observeConnection } from './connection.js'
import { createSeason } from './season.js'
import { createTransitions } from './navigation.js'
import { sessionCommand, sessionNavigation } from './projects.js'
import { present, dismissAuthority, explain as explainAuthority } from './authority.js'
import { createTerminals } from './terminal.js'
import { createRightPanel } from './rightpanel.js'
import { summarizeUsage } from './usage.js'
import { createSettingsPage } from './settings.js'
import { startDetachedWindow } from './detached.js'
import { backdropClose, commandMenu } from './controls.js'
import { LEVELS, RESUMED, brief, createStorage, explain, userActed } from './storage.js'
const el = id => document.getElementById(id)
const credential = 'longe:session'
const pendingKey = 'longe:operation'
const changes = new BroadcastChannel('longe:app-changes')
const actionNames = { install:'安装', reinstall:'重新安装', upgrade:'升级', disable:'停用', enable:'启用',
  uninstall:'卸载', restore:'恢复', damage:'损坏检查', bootstrap:'安装' }
const labels = { active:'已启用', disabled:'已停用', removed:'已卸载', fresh:'待安装', repair:'需修复', diagnostics:'只读' }
const scopes = { 'data.read':'读取自己的数据', 'data.write':'保存自己的数据',
  'sessions@1':'保存会话和草稿','agent@1':'运行 Agent 任务','materials@1':'读取选定材料',
  'documents@1':'修改项目文件与文档','models@1':'按确认范围连接模型' }
const phases = { probing:'正在试启动', draining:'正在停止', checking:'正在检查', applied:'已生效', failed:'未生效',
  voided:'已作废', reconciling:'待核对' }
const permissions = arr => arr.map(name => scopes[name] || name).join('、') || '无需数据权限'
// T-14..T-16. A user's export is independent of the app's ability to read its data.
const canExport = state => state.data.readable && state.data.saved
const nextId = () => crypto.randomUUID().replaceAll('-','')
let token, snapshot, busy = false, errors = {}, filter = 'installed', current = 'library', active
// R-5, S-4/S-7. Reconcile lost replies by application. Persist the request this window sent,
// never a package or user content, so that R-10 can name exactly that request to the Host.
const unanswered = new Map(), sentCommands = new Map()
// S-6/7. Hold each document in its original iframe. Reparenting it would reload unsaved work.
const pages = new Set()
let companion, choosing = false, sideRequest = 0
if (new URLSearchParams(location.search).has('view')) el('layout').classList.add('detachedWindow')
const workspace = createLayout(toggleSide,renderPages)
// R-10. The Host answered "not found" for this request. Only then is re-confirmation offered.
const checking = new Map(), delayed = new Map(), missing = new Map()
let navigationId = 0, detailView
const connection = observeConnection({
  read: () => api('state'), accept: acceptState, report,
  change(phase,previous) {
    if (!snapshot || phase === 'ended') return
    // Redraw stale rows only once. A timer must not destroy focus on a list action.
    if (previous === 'connected') draw()
    else renderConnection()
  }
})
// OFFLINE in the CLI catalogue includes a developer command. Keep the desktop
// recovery action in this window, including errors raised from a modal.
const message = code => code === 'OFFLINE' ? '暂时连不上 Longe，请稍后重试。' :
  errors[code] || '暂时无法确认结果，请检查本机服务。'
const failure = code => Object.assign(new Error(message(code)),{ code })
const offered = (app, action) => app.installation.actions.find(choice => choice.allowed && choice.action === action)

async function api(path, body, raw = false) {
  if (connection.ended) throw failure('UNAUTHORIZED')
  const headers = { 'X-Longe-Client':'ui' }
  if (token) headers.Authorization = 'Bearer ' + token
  const opts = { method:body === undefined ? 'GET' : 'POST', credentials:'omit',
    redirect:'error', headers, cache:'no-store', signal:AbortSignal.timeout(path==='picker' ? 120000 : path==='usage' ? 50000 : 15000) }
  if (body !== undefined) {
    headers['Content-Type'] = 'application/json'
    opts.body = raw ? body : JSON.stringify(body)
  }
  let response, value
  try {
    response = await fetch('/api/' + path, opts)
    value = await response.json()
  } catch {
    // A missing write reply says nothing about whether the write happened.
    // Probe the state separately, never repeat the application's call.
    if (snapshot && !connection.unavailable && ['call','service','authority'].includes(path))
      connection.refresh().catch(report)
    throw failure('OFFLINE')
  }
  if (connection.ended) throw failure('UNAUTHORIZED')
  if (!response.ok) {
    const error = Object.assign(failure(value.code || 'UNAVAILABLE'),
      { confirmed: response.status < 500, status: response.status, detail: value.message || value.error?.message || '' })
    // App calls, preference reads and receipts do not all pass through report().
    if (error.code === 'UNAUTHORIZED') stopped(error)
    // S-27. The refusal came first. Show the cause everywhere without waiting for the next reading.
    if (error.code === 'STORAGE_PAUSED') storage.refresh()
    throw error
  }
  return value
}


function node(tag, text, cls) {
  const item = document.createElement(tag)
  if (text != null) item.textContent = text
  if (cls) item.className = cls
  return item
}
function icon(name) {
  const ns = 'http://www.w3.org/2000/svg'
  const svg = document.createElementNS(ns,'svg')
  svg.setAttribute('aria-hidden','true')
  const use = document.createElementNS(ns,'use')
  use.setAttribute('href','#i-' + name)
  svg.append(use)
  return svg
}
function button(text, fn, cls = '') {
  const b = node('button',text,cls)
  b.type = 'button'
  b.onclick = e => Promise.resolve(e).then(fn).catch(report)
  return b
}
function rows(items) {
  const box = node('dl')
  for (const [key,value,mono,hint] of items) {
    if (value == null) continue
    const term = node('dt',key)
    if (hint) term.title = hint
    box.append(term,node('dd',value,mono ? 'mono' : ''))
  }
  return box
}
function more(label,items) {
  const d = node('details')
  d.append(node('summary',label),rows(items))
  return d
}
function notice(text = '',bad = false) {
  el('note').textContent = text
  el('note').className = bad ? 'warning' : ''
  el('note').hidden = !text
}
function report(error) {
  if (connection.ended) return
  if (error.code === 'UNAUTHORIZED') return stopped(error)
  if (el('modal').open) {
    el('dialogError').textContent = message(error.code)
    el('dialogError').hidden = false
  } else notice(message(error.code),true)
}
// S-1 / S-4. Match the two actual launchers. A new process needs a new
// desktop launch. An unreachable address alone is not evidence of a restart.
function desktopHint(copy=false) {
  const home = (active && active.key === snapshot.home?.key) || new URLSearchParams(location.search).has('home')
  const entry = home ? 'Longe' : '应用管理'
  return copy ? '请先复制未保存的内容，再从桌面打开「'+entry+'」。' : '请从桌面打开「'+entry+'」。'
}
function showGate(title,hint,retry=false) {
  el('layout').hidden = true
  el('gate').hidden = false
  el('opening').textContent = title
  el('hint').textContent = hint
  el('retryOpen').hidden = !retry
}
function stopped(error) {
  if (connection.ended) return
  connection.end()
  transitions.clear()
  season.update(false,dark)
  token = null
  navigationId++
  sideRequest++
  el('modal').close()
  closeRuntimeDialog(false)
  hideRailTooltip()
  settingsPage?.close(false)
  workspace.dismissDrawer()
  for (const menu of document.querySelectorAll(':popover-open')) menu.hidePopover()
  if (pages.size) {
    // S-7. Revoke every frame, including parked tabs, but leave the user's
    // input in the original document. The Host never needs to read it.
    expirePages()
    return draw()
  }
  const title = error.code === 'UNAUTHORIZED' ? (snapshot ? '连接已结束' : '此窗口未连接') : '暂时连不上 Longe'
  showGate(title,desktopHint())
}
function modal(label,content,actions = []) {
  hideRailTooltip()
  detailView = null
  el('heading').textContent = label
  el('body').replaceChildren(...content)
  el('dialogError').hidden = true
  el('actions').hidden = !actions.length
  el('actions').replaceChildren(...actions)
  if (!el('modal').open) el('modal').showModal()
  el('dismiss').focus()
}
function close() { if (!busy) el('modal').close() }
function glyph(app) {
  const item = node('span',Array.from(app.name)[0], 'glyph c' + (parseInt(app.key.slice(0,2),16) % 6))
  item.setAttribute('aria-hidden','true')
  return item
}
function pageTitle(title) {
  el('title').textContent = title
  document.title = title + ' · Longe Host'
}
function mark(b,selected) {
  if (selected) b.setAttribute('aria-current','page')
  else b.removeAttribute('aria-current')
}
function waiting(entry) {
  return unanswered.has(entry.key) || !!entry.installation.pending
}
function activeEntry(entry) {
  return entry.running && entry.installation.state === 'active' && !waiting(entry)
}
function outstanding() {
  // A renewed view can also see an unfinished operation started in another window.
  const requests = new Map(unanswered)
  for (const app of snapshot.applications) {
    const request = app.installation.pending?.requestId
    if (request && !requests.has(app.key)) requests.set(app.key,request)
  }
  return requests
}
function renderPending() {
  if (connection.ended) return
  const requests = outstanding()
  el('pending').hidden = !requests.size
  const allChecking = requests.size > 0 && [...requests].every(([key,id]) => checking.get(key) === id)
  const retry = [...requests].some(([key,id]) => delayed.get(key) === id)
  const unfound = [...requests].filter(([key]) => canReconfirm(key))
  // A first installation has no row yet; its re-confirmation lives in this banner.
  const rowless = unfound.find(([key]) => !snapshot.applications.some(a => a.key === key))
  el('reconfirm').hidden = !rowless
  el('reconfirm').disabled = busy
  el('reconfirm').onclick = rowless ? () => reconfirm(rowless[0]).catch(report) : null
  el('query').disabled = busy || allChecking
  el('query').textContent = allChecking ? '核对中' : '查询结果'
  // A first installation is not in the snapshot yet; this window kept the name it confirmed.
  const subject = snapshot.applications.find(a => requests.has(a.key))?.name ??
    [...requests.keys()].map(key => sentCommands.get(key)?.name).find(Boolean)
  const summary = requests.size > 1 ? requests.size+' 个应用的操作结果待核对。'
    : subject ? '「'+subject+'」的操作结果待核对。' : '上次操作的结果待核对。'
  const hint = unfound.length ? (requests.size > 1 ? '部分操作未查到，可以重新确认。' : '未查到这次操作，可以重新确认。') :
    retry ? '暂未收到结果，请稍后再查。' : '无需重复操作。'
  el('unanswered').textContent = summary+hint
}
function canReconfirm(key) {
  return !!unanswered.get(key) && missing.get(key) === unanswered.get(key) && sentCommands.has(key) && !checking.has(key)
}
function reconfirmButton(app) {
  const b = button('重新确认',() => { close(); return reconfirm(app.key) },'secondary')
  b.disabled = busy
  return b
}
function checkButton(app,fromDetail = false) {
  const inProgress = checking.has(app.key)
  const b = button(inProgress ? '核对中' : fromDetail ? '查询结果' : '核对',() => {
    if (fromDetail) close()
    return query(app.key)
  },'secondary')
  b.disabled = inProgress
  return b
}
// D-67. Instant hover & focus tooltip for bottom-left rail icon buttons (escapes #rail overflow).
const railTip = el('railTooltip')
const railTipMac = /Mac|iPhone|iPad/.test(navigator.platform)
let railTipTarget = null, railTipTimer = 0
el('openSettings').dataset.shortcut = railTipMac ? '⌘,' : 'Ctrl+,'
function positionRailTooltip(btn) {
  if (!railTip || railTip.hidden || !btn?.isConnected) return
  const rect = btn.getBoundingClientRect()
  if (!rect.width && !rect.height) return hideRailTooltip()
  const w = railTip.offsetWidth, h = railTip.offsetHeight
  const gap = 8, edge = 8
  const center = rect.left + rect.width / 2
  const left = Math.max(edge, Math.min(innerWidth - w - edge, Math.round(center - w / 2)))
  const above = rect.top - gap - h >= edge
  const top = above ? Math.round(rect.top - gap - h) : Math.round(rect.bottom + gap)
  railTip.dataset.side = above ? 'top' : 'bottom'
  railTip.style.left = left + 'px'
  railTip.style.top = top + 'px'
  const arrowX = Math.max(12, Math.min(w - 12, Math.round(center - left)))
  railTip.style.setProperty('--tip-arrow-x', arrowX + 'px')
}
function renderRailTooltip(btn) {
  if (!railTip || !btn) return
  const text = btn.dataset.tooltip || btn.getAttribute('aria-label') || ''
  if (!text) return hideRailTooltip()
  const parts = [node('span', text)]
  if (btn.dataset.shortcut) parts.push(node('kbd', btn.dataset.shortcut, 'uiTooltipKey'))
  railTip.replaceChildren(...parts)
  railTip.hidden = false
  btn.setAttribute('aria-describedby', railTip.id)
  positionRailTooltip(btn)
}
function hideRailTooltip() {
  if (!railTipTimer && !railTipTarget && (!railTip || railTip.hidden)) return
  clearTimeout(railTipTimer)
  railTipTimer = 0
  if (railTipTarget) {
    if (railTipTarget.getAttribute('aria-describedby') === railTip?.id)
      railTipTarget.removeAttribute('aria-describedby')
    railTipTarget = null
  }
  if (railTip) railTip.hidden = true
}
function showRailTooltip(btn, immediate = false) {
  if (!railTip || !btn || btn.hidden || btn.disabled || settingsPage?.openState ||
      document.querySelector('dialog[open]')) return
  clearTimeout(railTipTimer)
  const wasVisible = !railTip.hidden && railTipTarget !== null
  if (railTipTarget && railTipTarget !== btn && railTipTarget.getAttribute('aria-describedby') === railTip.id)
    railTipTarget.removeAttribute('aria-describedby')
  railTipTarget = btn
  if (immediate || wasVisible) renderRailTooltip(btn)
  else railTipTimer = setTimeout(() => { if (railTipTarget === btn) renderRailTooltip(btn) }, 90)
}
function setRailTooltipLabel(btn, tooltipText, ariaLabel = tooltipText) {
  if (!btn) return
  btn.dataset.tooltip = tooltipText
  btn.setAttribute('aria-label', ariaLabel)
  if (railTipTarget === btn && railTip && !railTip.hidden) renderRailTooltip(btn)
}
for (const btn of document.querySelectorAll('#rail .railBottom button[data-tooltip]')) {
  btn.addEventListener('pointerenter', e => { if (e.pointerType !== 'touch') showRailTooltip(btn, false) })
  btn.addEventListener('pointerleave', () => { if (railTipTarget === btn) hideRailTooltip() })
  btn.addEventListener('mouseleave', () => { if (railTipTarget === btn) hideRailTooltip() })
  btn.addEventListener('pointerout', e => { if (railTipTarget === btn && (!e.relatedTarget || !btn.contains(e.relatedTarget))) hideRailTooltip() })
  btn.addEventListener('mouseout', e => { if (railTipTarget === btn && (!e.relatedTarget || !btn.contains(e.relatedTarget))) hideRailTooltip() })
  btn.addEventListener('pointerdown', hideRailTooltip)
  btn.addEventListener('click', hideRailTooltip)
  btn.addEventListener('focusin', () => { if (btn.matches(':focus-visible')) showRailTooltip(btn, true) })
  btn.addEventListener('focusout', () => { if (railTipTarget === btn) hideRailTooltip() })
}
el('rail').addEventListener('mouseleave', hideRailTooltip)
el('rail').addEventListener('pointerleave', hideRailTooltip)
document.addEventListener('pointermove', e => {
  if (railTipTarget && !railTipTarget.contains(e.target)) hideRailTooltip()
})
document.addEventListener('pointerover', e => {
  if (railTipTarget && !railTipTarget.contains(e.target)) hideRailTooltip()
})
window.addEventListener('resize', hideRailTooltip)
window.addEventListener('blur', hideRailTooltip)
document.addEventListener('scroll', hideRailTooltip, true)
document.addEventListener('keydown', e => { if (e.key === 'Escape') hideRailTooltip() })

// A-29. The latest state read measures connectivity. A lost write response is not a failed read.
function renderConnection() {
  const connected = !connection.unavailable && snapshot.runtime.ready
  const retry = el('reconnect')
  const message = el('connectionMessage')
  const wasFocused = document.activeElement === retry
  const runtimeRetry = el('runtimeReconnect')
  const runtimeMsg = el('runtimeConnectionMessage')
  const runtimeRetryFocused = document.activeElement === runtimeRetry
  el('stale').hidden = !connection.unavailable
  el('runtimeStale').hidden = !connection.unavailable
  if (connection.unavailable) {
    const phase = connection.phase
    const text = phase === 'ended' ? '连接已结束。'+desktopHint(true) :
      phase === 'paused' ? '仍未连接。'+desktopHint(pages.size > 0) :
      '正在重连，暂时显示上次的记录。'
    if (message.textContent !== text) message.textContent = text
    retry.hidden = connection.ended
    retry.setAttribute('aria-disabled',String(phase === 'retrying'))
    retry.textContent = phase === 'retrying' ? '连接中…' : phase === 'paused' ? '重新连接' : '立即重试'
    if (runtimeMsg.textContent !== text) runtimeMsg.textContent = text
    runtimeRetry.hidden = connection.ended
    runtimeRetry.setAttribute('aria-disabled',String(phase === 'retrying'))
    runtimeRetry.textContent = retry.textContent
  }
  el('ready').classList.toggle('ok',connected)
  el('ready').classList.toggle('lost',connection.unavailable)
  el('ready').textContent = connection.unavailable ? '未连接' : connected ? '已连接' : '未就绪'
  setRailTooltipLabel(
    el('runtime'),
    connection.unavailable ? '运行状态 · 未连接' : connected ? '运行状态' : '运行状态 · 未就绪',
    '运行状态'
  )
  if (wasFocused && (retry.hidden || !connection.unavailable)) el('title').focus({preventScroll:true})
  if (runtimeRetryFocused && (runtimeRetry.hidden || !connection.unavailable)) el('runtimeHeading').focus({preventScroll:true})
}
// D-27, D-67. Keep page selection and the user's preferences on the authenticated
// MessageChannel. Never put titles, folder names or model settings into browser storage.
let launching=false
let preferences={revision:-1,showTutorial:false,themeMode:null,showLandscape:true,showSolarTermName:true,chatWidth:'standard',sendShortcut:'enter',terminalFontSize:13}
const homePage=()=>[...pages].find(p=>p.key===snapshot?.home?.key && !p.expired)
const homeApp=()=>snapshot?.applications.find(a=>a.key===snapshot.home?.key && activeEntry(a))
const projectRail=sessionNavigation({button,node,icon,mark,select:selection=>{
  const page=homePage(),app=homeApp()
  if (!app || connection.unavailable) return
  if (selection.action==='detach') {
    detachView({ appKey:app.key, objectKind:selection.kind, objectId:selection.session, workspace:selection.workspace || '' }).catch(report)
    return
  }
  if (!page) {
    if (selection.action==='new') openApp(app,false,true).catch(report)
    return
  }
  if (!page.sessions || page.expired || !page.port) return
  if (selection.action==='search') {
    page.searchTag=selection.tag
    page.matches=undefined
  } else if (active!==page || current!=='surface') {
    activate(page)
  } else if (['open','new','compose','addProject','batch'].includes(selection.action) ||
      selection.action==='manage' && ['rename','projectName','ungroup','fork','restore'].includes(selection.verb)) {
    workspace.dismissDrawer()
  }
  page.port.postMessage({selection})
},keep:value=>{
  nextRail=value
  savingRail||=saveRail().finally(()=>{savingRail=null})
},onViewChange:()=>{
  settingsPage?.sync({reason:'rail'})
}})
// D-33. Writes go one at a time. When another window saved first, its view wins here too.
let railRevision=-1,nextRail=null,savingRail=null
async function saveRail() {
  while (nextRail) {
    const value=nextRail
    nextRail=null
    try {
      if (railRevision<0) railRevision=(await api('rail')).revision
      railRevision=(await api('rail',{...value,revision:railRevision})).revision
      changes.postMessage('rail')
    } catch {
      nextRail=null
      await readRail()
    }
  }
}
async function readRail() {
  try {
    const value=await api('rail')
    if (nextRail || value.revision<=railRevision) return
    railRevision=value.revision
    projectRail.view(value)
  } catch { /* The view stays in this window. Conversations remain reachable. */ }
}
// D-33. The same commands work from the rail and from the signed page. They only
// navigate: the page still checks its own draft, version and state before acting.
function findSessions() {
  if (!homePage()?.sessions || connection.unavailable) return
  if (!el('rail').getClientRects().length) el('toggleNav').click()
  projectRail.find()
}
document.addEventListener('keydown',e=>{
  const name=sessionCommand(e),page=homePage()
  if (!name || e.defaultPrevented || active!==page || !page?.port || current!=='surface' || connection.unavailable ||
      settingsPage?.openState || document.querySelector('dialog[open],:popover-open')) return
  e.preventDefault()
  if (name==='search') return findSessions()
  workspace.dismissDrawer()
  page.port.postMessage({selection:{action:'command',name}})
})
function renderNavigation() {
  const page=homePage()
  projectRail(page,!!homeApp() && !connection.unavailable,!!page && active===page)
}

// D-29, D-42, D-67. The Host owns a single, stable toolbar and unified appearance/layout preferences.
const root=el('layout')
const season=createSeason(root), transitions=createTransitions(root)
const systemDarkMedia=matchMedia('(prefers-color-scheme: dark)')
let themeMode='light'
try {
  const savedMode=localStorage.getItem('longe:theme')
  if (['light','dark','system'].includes(savedMode)) themeMode=savedMode
  else if (localStorage.getItem('longe:dark')==='true') themeMode='dark'
} catch { /* Window only. */ }
const resolveDark=()=>themeMode==='dark' || (themeMode==='system' && systemDarkMedia.matches)
let dark=resolveDark()
function syncWorkbenchChrome(){
  const page=homePage()
  if (!page?.port) return
  const mode=dark?'dark':'light'
  const chrome=rightPanel?.triggersVisible?76:0
  if (page.theme===mode && page.chrome===chrome) return
  page.theme=mode
  page.chrome=chrome
  page.port.postMessage({preferences:{chrome,theme:mode}})
}
function syncChrome(){
  dark=resolveDark()
  const page=homePage(),home=!!page && active===page
  // A stopped editor keeps its last theme even after it releases the channel.
  const copying = connection.ended && !!active && active.key===snapshot.home?.key
  workspace.setWorkbench(home || copying,!!page || copying)
  root.classList.toggle('dark',dark)
  root.classList.toggle('classic',home && pages.size===1 && !workspace.side)
  season.update(!!page,dark)
  syncUsageEntry(!!page && !page.expired && !connection.ended)
  rightPanel.sync({isHome:home,usable:!!page,connected:!connection.unavailable,isDark:root.classList.contains('dark'),stopped:connection.ended})
  syncWorkbenchChrome()
  settingsPage?.sync({reason:'preferences'})
}
function setThemeMode(mode){
  themeMode=['light','dark','system'].includes(mode)?mode:'light'
  dark=resolveDark()
  try {
    localStorage.setItem('longe:theme',themeMode)
    localStorage.setItem('longe:dark',String(dark))
  } catch { /* Window only. */ }
  syncChrome()
}
systemDarkMedia.addEventListener('change',()=>{ if (themeMode==='system') syncChrome() })

// D-43, D-67 / R-33. Trusted Host "用量与额度" entry at the bottom of #rail.
// Never probes /api/usage during cold boot; activates lazy 5-min polling only after user interaction.
let usageActivated = false, usagePollTimer = 0
function usageLease() {
  const page = homePage()
  return page?.lease && !page.expired && !connection.ended && !connection.unavailable ? page.lease : null
}
function paintUsageBadges(summary) {
  const exhausted = summary?.exhausted || 0
  const alerts = summary?.alerts || 0
  const critical = summary?.critical || 0
  const exEl = el('usageExhaustedBadge'), alEl = el('usageAlertBadge'), btn = el('openUsage')
  // Show only the single highest-severity compact indicator dot on the bottom-left icon; full counts live in aria-label/title.
  if (exhausted > 0) {
    exEl.hidden = false
    alEl.hidden = true
  } else if (alerts > 0) {
    exEl.hidden = true
    alEl.className = 'usageStatusDot ' + (critical > 0 ? 'bad' : 'warn')
    alEl.hidden = false
  } else {
    exEl.hidden = true
    alEl.hidden = true
  }
  const parts = ['用量与额度']
  if (exhausted > 0) parts.push(`${exhausted} 项耗尽`)
  if (alerts > 0) parts.push(`${alerts} 条提醒`)
  const label = parts.join('，')
  const tip = parts.join(' · ')
  setRailTooltipLabel(btn, tip, label)
  settingsPage?.setUsageSummary(summary)
}
function dismissUsage() {
  if (settingsPage?.openState && settingsPage.activeTab === 'usage') settingsPage.sync({ reason: 'state' })
  el('openUsage').setAttribute('aria-expanded', 'false')
}
function syncUsageEntry(available) {
  el('openUsage').hidden = !available
  if (!available) {
    dismissUsage()
    paintUsageBadges(null)
    clearInterval(usagePollTimer)
    usagePollTimer = 0
    usageActivated = false
  }
}
async function callUsage(input) {
  const lease = usageLease()
  if (!lease) throw failure('DENIED')
  const { key, generation, token: leaseToken } = lease
  return api('usage', { key, generation, token: leaseToken, operation: 'usage', input })
}
async function pollUsageBadges() {
  if (!usageActivated || !usageLease()) return
  if (settingsPage?.openState && settingsPage.activeTab === 'usage') {
    settingsPage.reloadUsage()
    return
  }
  try {
    const snap = await callUsage({ operation: 'state' })
    paintUsageBadges(summarizeUsage(snap))
  } catch { /* quiet background badge check */ }
}

// D-42, R-23, R-24. Project Right Sidebar & Terminals belong to this trusted Host page.
// Terminals never accept paths or commands from the sandboxed document; files preview in Host.
function workbenchContext() {
  const page=homePage()
  if (!page?.lease || connection.unavailable) return null
  const session=page.selected || ''
  const row=session ? page.sessions?.find(r => r.session === session) : null
  const summary=page.panelSummary
  const sameSummary=!!summary && (summary.session || '') === session
  const workspace=sameSummary ? (summary.workspace || '') : (row?.workspace || '')
  const bound=sameSummary ? !!summary.bound : !!row?.workspace
  const folderKnown=sameSummary ? !!summary.folderKnown : false
  const readOnly=sameSummary ? !!summary.readOnly : !!row?.readOnly
  const tutorial=sameSummary ? !!summary.tutorial : !!row?.tutorial
  const projectName=(sameSummary && summary.projectName) || row?.alias || row?.project || ''
  return { page, lease:page.lease, session, workspace, bound, folderKnown, readOnly, tutorial, projectName }
}
// The project view has closed, but the workbench is still reading its result. Until then the context
// names the old scope, and a terminal or tab opened now would end up there, out of sight.
let adopting=null
function adoptProject(page,session) {
  const known=()=>{
    const ctx=workbenchContext()
    return !ctx || ctx.page!==page || ctx.session!==session || ctx.bound && !!ctx.workspace
  }
  const wait=(async()=>{
    for (let i=0;i<100 && !known();i++) await new Promise(done=>setTimeout(done,50))
  })().finally(()=>{ if (adopting===wait) adopting=null })
  adopting=wait
}
function openHostProjectPicker() {
  const ctx=workbenchContext()
  if (!ctx || !ctx.session || document.querySelector('dialog[open]')) {
    homePage()?.port?.postMessage({selection:{action:'addProject'}})
    return Promise.resolve(false)
  }
  const req=(path,operation,body)=>api(path,{key:ctx.page.key,generation:ctx.page.generation,token:ctx.lease.token,operation,input:body})
  return present({view:'project',session:ctx.session,owner:ctx.page,pageName:ctx.page.name,
    snapshot:(after=0)=>req('service','snapshot',{session:ctx.session,after}),
    call:(method,args={})=>req(method==='picker'?'picker':'authority',method,args)})
    .then(changed=>{
      if (changed) {
        adoptProject(ctx.page,ctx.session)
        rightPanel.invalidateFiles()
        ctx.page.port?.postMessage({selection:{action:'refresh'}})
        changes.postMessage('sessions')
      }
      return changed
    })
}
const rightPanel=createRightPanel({
  panel:el('projectPanel'), triggers:el('projectPanelTriggers'),
  openBtn:el('openProjectPanel'), termBtn:el('openProjectTerminal'), layout:root,
  node, button, icon, namedIcon, context:workbenchContext, settling:()=>adopting,
  callService(op,input) {
    const ctx=workbenchContext()
    if (!ctx) return Promise.reject(failure('DENIED'))
    return api('service',{key:ctx.page.key,generation:ctx.page.generation,token:ctx.lease.token,operation:op,input})
  },
  openFile(fileId) {
    const ctx=workbenchContext()
    if (!ctx || !ctx.session || document.querySelector('dialog[open]')) return
    const req=(path,operation,body)=>api(path,{key:ctx.page.key,generation:ctx.page.generation,token:ctx.lease.token,operation,input:body})
    return present({view:'file',session:ctx.session,material:fileId,owner:ctx.page,pageName:ctx.page.name,
      snapshot:(after=0)=>req('service','snapshot',{session:ctx.session,after}),
      call:(method,args={})=>req(method==='picker'?'picker':'authority',method,args)})
  },
  linkProject:openHostProjectPicker,
  addProject() { homePage()?.port?.postMessage({selection:{action:'addProject'}}) },
  quoteFile(path,folder) { homePage()?.port?.postMessage({selection:{action:'quoteFile',path,folder:!!folder}}) },
  panelAction(action) { homePage()?.port?.postMessage({selection:{action:'panelAction',...action}}) },
  onLayoutChange() { syncWorkbenchChrome() }
})
const terminals=createTerminals({
  container:rightPanel.terminalContainer,
  api, node, button, icon, namedIcon, context:workbenchContext, linkProject:openHostProjectPicker,
  stream:path=>fetch('/api/'+path,{credentials:'omit',redirect:'error',cache:'no-store',
    headers:{'X-Longe-Client':'ui',Authorization:'Bearer '+token}}),
  onTabsChange(allViews) { rightPanel.syncTerminalTabs(allViews) },
  onCreated(created) { rightPanel.activateCreatedTerminal(created) }
})
rightPanel.attachTerminals(terminals)

function applyPreferences(value) {
  if (value.revision<preferences.revision) return
  preferences={
    revision:value.revision,
    showTutorial:!!value.showTutorial,
    themeMode:['light','dark','system'].includes(value.themeMode)?value.themeMode:null,
    showLandscape:value.showLandscape!==false,
    showSolarTermName:value.showSolarTermName!==false,
    chatWidth:value.chatWidth==='wide'?'wide':'standard',
    sendShortcut:value.sendShortcut==='mod-enter'?'mod-enter':'enter',
    terminalFontSize:Number.isInteger(value.terminalFontSize)?value.terminalFontSize:13
  }
  if (preferences.themeMode && preferences.themeMode!==themeMode) setThemeMode(preferences.themeMode)
  season.setVisible(preferences.showLandscape)
  season.setAlmanacVisible(preferences.showSolarTermName)
  terminals.setFontSize(preferences.terminalFontSize)
  document.documentElement.dataset.tutorial=String(preferences.showTutorial)
  window.dispatchEvent(new CustomEvent('longe:preferences',{detail:preferences}))
  const page=homePage()
  if (page) {
    page.port?.postMessage({preferences})
  }
  settingsPage?.sync({reason:'preferences'})
}
async function readPreferences() {
  try {
    applyPreferences(await api('preferences'))
  } catch { /* Settings page reports save/read failures inline when open. */ }
}
function optimisticPreferences(patch) {
  applyPreferences({ ...preferences, ...patch, revision: preferences.revision })
}
async function savePreferences(patch) {
  if (preferences.revision<0) await readPreferences()
  const baseRevision=preferences.revision
  // Optimistically reflect UI controls immediately while preserving server revision for the write.
  optimisticPreferences(patch)
  const next=await api('preferences',{revision:baseRevision,...patch})
  applyPreferences(next)
  changes.postMessage('preferences')
  return next
}

// S-26, S-27. Settings, the library and the workbench all show this one snapshot.
const storage = createStorage({
  read: () => api('storage'), check: () => api('storage/recheck', {}),
  relay: message => changes.postMessage(message), ended: () => connection.ended || !token
})
async function recheckStorage() {
  const button = el('storageCheck')
  if (button.ariaDisabled === 'true') return
  // Disabling it for real would drop the keyboard focus.
  button.ariaDisabled = 'true'
  button.textContent = '正在检查…'
  try { await storage.recheck() }
  finally { button.ariaDisabled = null; button.textContent = '重新检查' }
}
function renderStorage() {
  const s = storage.current
  const shown = !!s && ['severe','paused'].includes(s.status) && !active && !connection.ended
  const focused = !shown && el('storageNotice').contains(document.activeElement)
  el('storageNotice').hidden = !shown
  if (focused) el('openSettings').focus({ preventScroll:true })
  if (!shown) return
  el('storageNotice').dataset.status = s.status
  const text = LEVELS[s.status].label + '：' + explain(s) +
    (s.admissionPaused && current === 'library' ? '现在不能安装、更新、启用、停用、卸载或恢复应用，导出照常。' : '')
  if (el('storageText').textContent !== text) el('storageText').textContent = text
}
const openStorage = trigger => settingsPage.open('about',{ trigger, focusSetting:'storage' })
storage.subscribe((next,{resumed,changed}) => {
  homePage()?.port?.postMessage({storage:brief(next)})
  renderStorage()
  settingsPage.sync({reason:'storage',resumed})
  if (resumed && !active && !settingsPage.openState) notice(RESUMED)
  // The actions on offer come from the Host, so ask it again once they may have changed.
  if (changed && snapshot) refresh().catch(report)
})

// D-67. Full-screen Cindy-inspired Settings page in the trusted Host document.
const settingsPage=createSettingsPage({
  isEnded:()=>connection.ended,
  isUnavailable:()=>connection.unavailable,
  getSnapshot:()=>snapshot,
  getPreferences:()=>({...preferences,themeMode}),
  optimisticPreferences,
  savePreferences,
  reloadPreferences:readPreferences,
  setThemeMode,
  setShowLandscape:next=>season.setVisible(next),
  setShowSolarTermName:next=>season.setAlmanacVisible(next),
  setTerminalFontSize:next=>terminals.setFontSize(next),
  currentSolarTerm:()=>season.currentTerm(),
  openSolarDial:()=>season.openDial(),
  getLayoutState:()=>workspace.getState(),
  setDock:(id,side)=>workspace.setDock(id,side),
  setTabs:value=>workspace.setTabs(value),
  setFocus:value=>workspace.setFocus(value),
  resetLayout:()=>workspace.resetLayout(),
  getRailView:()=>projectRail.getView(),
  setRailView:(k,v)=>projectRail.setView(k,v),
  homePage,
  canOpenWorkbench:()=>!!homeApp() || snapshot?.home?.action==='prepare',
  openWorkbench:()=>{
    const app=homeApp()
    if (app) return openApp(app).catch(report)
    if (snapshot?.home?.action==='prepare') return launchHome().catch(report)
  },
  getModelsBridge:()=>{
    const page=homePage()
    if (!page?.lease || page.expired || connection.ended || !page.canConfigureModels) return null
    const { key, generation, token: leaseToken }=page.lease
    return {
      leaseKey:`${key}:${generation}`,
      call:(method,args={})=>api('authority',{key,generation,token:leaseToken,operation:method,input:args}),
      explain:explainAuthority
    }
  },
  onModelsChanged:()=>{
    homePage()?.port?.postMessage({selection:{action:'refresh'}})
    changes.postMessage('sessions')
    pollUsageBadges()
  },
  getUsageBridge:()=>{
    const lease=usageLease()
    if (!lease) return null
    return { leaseKey:`${lease.key}:${lease.generation}`, call:callUsage }
  },
  activateUsagePolling:()=>{
    usageActivated=true
    if (!usagePollTimer) usagePollTimer=setInterval(pollUsageBadges,60000)
  },
  onUsageSummary:snap=>paintUsageBadges(summarizeUsage(snap)),
  getTerminalBridge:()=>terminals,
  getStorage:()=>storage.current,
  recheckStorage:()=>storage.recheck(),
  hasPendingApps:()=>!!snapshot && outstanding().size>0,
  glyph,
  isWaiting:waiting,
  isActiveEntry:activeEntry,
  offeredAction:offered,
  pendingActionButton:app=>canReconfirm(app.key)?reconfirmButton(app):checkButton(app),
  openApp:app=>openApp(app).catch(report),
  confirmAppAction:(app,offer)=>confirmAction(app,offer),
  showAppDetail:app=>detail(app),
  exportApp:app=>exportData(app).catch(report),
  choosePackage:key=>choose(key),
  canInstallBundled:()=>{
    const prepared=snapshot?.home?.action==='prepare'
    const installed=snapshot?.applications?.find(a=>a.key===snapshot.home?.key)?.installation.state
    return !installed || installed==='removed' || prepared
  },
  openBundled:()=>el('bundled').click(),
  openLibrary:()=>{
    history.replaceState(null,'','/apps')
    navigate('library')
    refresh().catch(report)
  },
  getTutorialSessions:()=>homePage()?.sessions?.filter(s=>s.tutorial)||[],
  startWorkbenchPractice:async ({session=null,exercise=true}={})=>{
    const selection={action:'tutorial',session,exercise}
    const existing=homePage()
    if (existing) {
      activate(existing)
      if (existing.port) existing.port.postMessage({selection})
      else existing.pendingSelection=selection
      return true
    }
    const app=homeApp()
    if (app) {
      await openApp(app)
      const opened=homePage()
      if (opened?.port) opened.port.postMessage({selection})
      else if (opened) opened.pendingSelection=selection
      return true
    }
    if (snapshot?.home?.action==='prepare') {
      await launchHome()
      const opened=homePage()
      if (opened?.port) opened.port.postMessage({selection})
      else if (opened) opened.pendingSelection=selection
      return true
    }
    return false
  },
  refreshState:()=>refresh().catch(report),
  onOpenChange:(open,tab)=>{
    if (open) hideRailTooltip()
    el('openSettings').setAttribute('aria-expanded',String(open && tab!=='appearance' && tab!=='usage'))
    el('arrange').setAttribute('aria-expanded',String(open && tab==='appearance'))
    el('openUsage').setAttribute('aria-expanded',String(open && tab==='usage'))
  }
})
workspace.onChange(()=>settingsPage.sync({reason:'layout'}))
el('openSettings').onclick=()=>{
  if (settingsPage.openState && settingsPage.activeTab==='general') settingsPage.close()
  else settingsPage.open('general',{trigger:el('openSettings')})
}
el('arrange').onclick=()=>{
  if (settingsPage.openState && settingsPage.activeTab==='appearance') settingsPage.close()
  else settingsPage.open('appearance',{trigger:el('arrange')})
}
el('openUsage').onclick=()=>{
  if (!usageLease()) return
  if (settingsPage.openState && settingsPage.activeTab==='usage') settingsPage.close()
  else settingsPage.open('usage',{trigger:el('openUsage')})
}

// Keep each Host view's reading position in this window. App documents own
// their own scroll/selection and never need to expose it to the Host.
const scrollPositions=new Map()
let deskView
function draw() {
  if (connection.ended) {
    if (!pages.size) return showGate('连接已结束',desktopHint())
    // Only already open documents remain available for copying.
    dismissUsage()
    for (const id of ['desk','openApps','barBrand','runtime','arrange','note','pending','warning','openUsage','openSettings']) el(id).hidden = true
    pageTitle(active ? pageName(active) : '已打开的页面')
    renderConnection()
    renderStorage()
    renderPages()
    return
  }
  if (launching) return
  const desk=el('desk')
  const changed=deskView!==current
  if (changed && deskView && deskView!=='surface') scrollPositions.set(deskView,desk.scrollTop)
  deskView=current
  el('gate').hidden = true
  el('layout').hidden = false
  const apps = snapshot.applications
  const isList = current === 'library'
  mark(el('manage'),isList)
  mark(el('barBrand'),isList)
  el('page').classList.toggle('app',!!active)
  // The companion may stay open alongside management.
  el('library').hidden = !isList
  renderConnection()
  renderStorage()
  el('desk').hidden = !!active
  renderPages()
  el('warning').hidden = !snapshot.diagnostic
  el('warning').textContent = snapshot.diagnostic ? message(snapshot.diagnostic) : ''
  const empty = !apps.length && !snapshot.diagnostic && !snapshot.previousContent
  el('add').hidden = !isList || empty || snapshot.view === 'diagnostics'
  el('addActions').hidden = el('add').hidden
  el('firstBundled').disabled = el('bundled').disabled = busy || storage.paused
  const prepared=snapshot.home?.action==='prepare'
  const installed=apps.find(a=>a.key===snapshot.home?.key)?.installation.state
  for(const control of [el('firstBundled'),el('bundled')]){
    control.hidden=!!installed&&installed!=='removed'
    control.textContent=prepared?'打开工作台':'随附应用'
  }
  el('empty').querySelector('h2').textContent=prepared?'Agent 工作台随 Longe 提供':'还没有安装应用'
  el('empty').querySelector('p').textContent=prepared?'可以直接打开工作台，也可以添加本机签名包。':'选择本机签名包，核对发布者和权限。'
  el('first').disabled = el('add').disabled = busy || storage.paused
  el('empty').hidden = !empty
  el('previous').hidden = !snapshot.previousContent
  el('filters').hidden = !apps.length
  const archives=snapshot.histories || []
  el('retained').hidden=!archives.length
  if (archives.length) el('retained').replaceChildren(...archives.map(a=>
    button('导出旧版'+a.name+'会话 · '+a.key.slice(0,6),()=>exportData({...a,id:'Longe'},true),'secondary')))
  el('tools').hidden = el('filters').hidden && el('add').hidden
  renderPending()
  pageTitle(isList ? '应用管理' : active.name)
  if (isList) renderList()
  if (el('runtimeDialog').open) renderRuntime()
  if (changed && !active) desk.scrollTop=scrollPositions.get(current) || 0
  if (detailView && el('modal').open) refreshDetail()
  settingsPage?.sync({reason:'state'})
}
function renderList() {
  const apps = snapshot.applications
  const removed = apps.filter(app => app.installation.state === 'removed').length
  if (!removed) filter = 'installed'
  const tabs = [['installed','已安装',apps.length-removed],['removed','已卸载',removed]]
  el('tabs').replaceChildren(...tabs.filter(t => t[0] === 'installed' || t[2]).map(([value,label,total]) => {
    const b = button(label + '  ' + total,() => { filter = value; renderList() })
    b.setAttribute('aria-pressed',String(value === filter))
    return b
  }))
  el('find').hidden = apps.length < 5
  const term = el('find').hidden ? '' : el('search').value.trim().toLowerCase()
  const list = apps.filter(app => (app.installation.state === 'removed') === (filter === 'removed') &&
    (app.id+' '+app.name).toLowerCase().includes(term))
  el('list').replaceChildren(...list.map(app => {
    const row = node('article',null,'row'), state = app.installation
    const title = node('div',null,'meta')
    const caption = state.state === 'removed' ?
      (!state.data.readable ? '无法读取已保存的内容' : state.data.saved ? '已保存的内容仍在本机' : '尚无内容') :
      [state.publisher,state.version].filter(Boolean).join(' · ')
    title.append(node('h3',app.name),node('p',caption))
    const status = waiting(app) ? '待核对' : connection.unavailable ? '待刷新' : app.problem ? '启动失败' :
      activeEntry(app) ? '运行中' : labels[state.state]
    row.append(glyph(app),title,node('span',status,'status ' + (connection.unavailable ? '' : activeEntry(app) ? 'running' :
      state.diagnostic || app.problem ? 'bad' : '')))
    let primary
    if (waiting(app)) primary = canReconfirm(app.key) ? reconfirmButton(app) : checkButton(app)
    else if (activeEntry(app)) primary = button('打开',() => openApp(app),'secondary')
    else if (offered(app,'enable')) primary = button('启用',() => confirmAction(app,offered(app,'enable')),'secondary')
    else if (state.state === 'removed') {
      primary = button('重装',() => choose(app.key),'secondary')
      primary.disabled = storage.paused
    }
    else primary = button('查看',() => detail(app),'secondary')
    const menu = button(null,() => detail(app),'icon')
    menu.append(icon('more'))
    menu.setAttribute('aria-label','管理' + app.name)
    // S-3. Let the owner take a copy even if the publisher is no longer available.
    if (state.state === 'removed' && canExport(state)) {
      const actions = node('div',null,'retained')
      actions.append(button('导出数据',() => exportData(app),'secondary'),primary)
      row.append(actions,menu)
    } else row.append(primary,menu)
    return row
  }))
  if (!list.length && apps.length) el('list').append(node('p',term ? '没有匹配的应用' : '当前没有已安装的应用'))
}
let runtimeTrigger = null
function renderRuntime() {
  if (!snapshot) return
  const r = snapshot.runtime
  const services = { DirectoryService:'应用运行记录', ILifecycleSupervisor:'生命周期监督', IBoundaryStateRegistry:'边界状态', RenderedComposition:'运行配置' }
  function line(a,b,technical) {
    const item = node('div',null,'service')
    if (technical) item.title = technical
    item.append(node('span',a),node('span',b))
    return item
  }
  el('runtimeHeading').textContent = connection.unavailable ? '运行状态 · 上次记录' : '运行状态'
  const out = [
    node('h3','Longe Host'),
    rows([['宿主',r.ready ? '运行中' : '未就绪'],
      ['应用',r.applications.length+' 个运行中'],
      ['插件实例',r.active+' 个活跃，'+r.pending+' 个等待，'+r.failed+' 个失败']]),
    node('h3','运行中的应用')
  ]
  if (r.applications.length) {
    const appList = node('div',null,'runtimeList')
    for (const entry of r.applications) {
      const app = snapshot.applications.find(a => a.key === entry.key)
      appList.append(line(app?.name || '应用','第 '+entry.generation+' 代'))
    }
    out.push(appList)
  } else {
    out.push(node('p','没有正在运行的应用。','runtimeEmpty'))
  }
  // The runtime's type names stay out of the Chinese UI; hover shows them for diagnostics.
  const svcList = node('div',null,'runtimeList')
  for (const name of r.services) svcList.append(line(services[name] || '其他服务','已注册',name))
  out.push(node('h3','宿主服务'),svcList)
  el('runtimeBody').replaceChildren(...out)
}
function openRuntimeDialog(trigger = el('runtime')) {
  if (connection.ended || !snapshot) return
  hideRailTooltip()
  for (const menu of document.querySelectorAll(':popover-open')) {
    try { menu.hidePopover() } catch {}
  }
  const dialog = el('runtimeDialog')
  runtimeTrigger = trigger
  renderRuntime()
  renderConnection()
  if (!dialog.open) {
    dialog.showModal()
    el('runtime').setAttribute('aria-expanded','true')
    el('runtimeHeading').focus({preventScroll:true})
  }
  refresh().catch(report)
}
function closeRuntimeDialog(restoreFocus = true) {
  const dialog = el('runtimeDialog')
  if (!restoreFocus) runtimeTrigger = null
  if (dialog.open) dialog.close()
  el('runtime').setAttribute('aria-expanded','false')
}
function navigate(view) {
  navigationId++
  workspace.dismissDrawer()
  active = null
  notice()
  current = view
  draw()
  el('title').focus({preventScroll:true})
}
function identity(id, fingerprint, digest) {
  return more('签名与内容摘要',[['应用 ID',id,true],['公钥指纹',fingerprint,true],['内容摘要',digest,true,'SHA-256']])
}
async function exportData(app,history=false) {
  const {text} = await api(history ? 'history/'+app.key : app ? 'export/'+app.key : 'previous')
  const url = URL.createObjectURL(new Blob([text],{type:'text/plain;charset=utf-8'}))
  const a = node('a')
  a.href = url
  a.download = (app?.id || 'Longe-本地草稿') + (history ? '-会话.jsonl' : '.txt')
  a.click()
  setTimeout(() => URL.revokeObjectURL(url),2000)
}
// S-3, S-4. Only a read-only detail follows cross-window changes. A confirmation
// keeps the revision the person actually reviewed and may be rejected as stale.
function detailRevision(app) {
  return JSON.stringify([app,connection.unavailable,unanswered.get(app.key),checking.get(app.key),missing.get(app.key),
    snapshot.view])
}
function refreshDetail() {
  const app = snapshot.applications.find(item => item.key === detailView.key)
  if (!app) { close(); return }
  if (detailView.revision === detailRevision(app)) return
  const body = el('body')
  const expanded = [...body.querySelectorAll('details[open] summary')].map(x => x.textContent)
  const focused = body.contains(document.activeElement) ? document.activeElement.textContent : null
  detail(app,detailView.note)
  for (const title of body.querySelectorAll('summary')) {
    if (expanded.includes(title.textContent)) title.parentNode.open = true
  }
  if (focused) [...body.querySelectorAll('button,summary')].find(x => x.textContent === focused)?.focus()
}
// R-10. After a void, `note` says so above the current version and impact, and the person
// confirms again from the same actions as always. Nothing is resent automatically.
function detail(app,note) {
  const s = app.installation
  const unknown = connection.unavailable ? '待刷新' : waiting(app) ? '待核对' : null
  const status = unknown ?? (app.problem ? '启动失败' : app.running ? '运行中' : labels[s.state])
  const declared = s.digest != null ? permissions(app.capabilities) :
    s.state === 'removed' ? '已移除安装包' : '无可核验的安装包'
  // R-7. Never infer live access from a declaration or an old state response.
  const available = unknown ?? (app.availableCapabilities.length ? permissions(app.availableCapabilities) : '无')
  const facts = note ? [node('p',note,'note')] : []
  facts.push(rows([['状态',status],['当前版本',s.version],['发布者',s.publisher],
    ['数据',s.data.readable ? (s.data.saved ? '已保存在本机' : '尚无内容') : '无法读取'],
    ['声明能力',declared],['当前可用权限',available]]))
  if (s.diagnostic || app.problem) facts.push(node('p', message(app.problem || s.diagnostic),'warning'))
  const pendingId = unanswered.get(app.key)
  const last = pendingId ? { phase:'reconciling',requestId:pendingId } : s.pending || s.latest
  if (last) facts.push(more('最近操作',[['动作',actionNames[last.action]],['结果',phases[last.phase]],
    ['目标版本',last.targetVersion],['安装代次',last.generation],['请求号',last.requestId,true]]))
  facts.push(identity(app.id,s.fingerprint,s.digest))
  const options = node('div',null,'split')
  if (canExport(s)) options.append(button('导出数据',() => exportData(app),'secondary'))
  if (app.hasSessions) options.append(button('导出会话',() => exportData(app,true),'secondary'))
  if (waiting(app)) {
    options.append(checkButton(app,true))
    if (canReconfirm(app.key)) options.append(reconfirmButton(app))
  } else if (snapshot.view !== 'diagnostics') {
    for (const action of ['disable','enable','restore']) {
      const offer = offered(app,action)
      if (!offer) continue
      const title = action === 'restore' ? '恢复到 '+offer.targetVersion : actionNames[action]
      options.append(button(title,() => confirmAction(app,offer),'secondary'))
    }
    if (['repair','removed','active','fresh'].includes(s.state))
      options.append(button('选择安装包',() => { close(); choose(app.key) },'secondary'))
    // Removal stays last and apart from the everyday actions.
    const removal = offered(app,'uninstall')
    if (removal) options.append(button(actionNames.uninstall,() => confirmAction(app,removal),'secondary remove'))
  }
  facts.push(options)
  modal(app.name,facts)
  detailView = { key:app.key,revision:detailRevision(app),note }
}
function confirmAction(app,choice) {
  if (!choice || waiting(app) || busy) return
  const s = app.installation
  const reasons = {
    disable:'关闭应用入口并撤销当前调用权限。已保存的内容和安装包留在本机。',
    uninstall:'移除安装包、运行入口和当前权限。已保存的内容保留在本机，可从「已卸载」直接导出。',
    restore:'使用已核验的本机副本恢复到 '+choice.targetVersion+'。保留已保存的内容，旧权限继续失效。',
    enable:'重新核验安装包并启用应用。之前窗口的调用凭据仍然失效。'
  }
  const action = choice.action
  modal(actionNames[action]+'「'+app.name+'」？',[node('p',reasons[action])],
    [button('取消',close,'secondary'),button('确认'+actionNames[action],() => commit({
      key:app.key,change:{ action,digest:choice.digest,generation:s.generation,revision:s.revision,requestId:nextId() }
    },app.name),action === 'uninstall' ? 'danger' : 'primary')])
}
let expectedKey
function choose(key) {
  if (busy || (key && outstanding().has(key))) return
  if (storage.paused) return report(failure('STORAGE_PAUSED'))
  expectedKey = key
  el('file').value = ''
  el('file').click()
}
async function preview(file) {
  if (!file || busy) return
  busy = true
  notice()
  try {
    if (file.size > 1024*1024) throw failure('BAD_PACKAGE')
    let bundle
    const source = await file.text()
    try { bundle = JSON.parse(source) } catch { throw failure('BAD_PACKAGE') }
    if (!bundle || Array.isArray(bundle) || typeof bundle !== 'object') throw failure('BAD_PACKAGE')
    // Forward the original bytes; duplicate JSON names must be rejected at the .NET boundary.
    const review = await api('preview',source,true)
    if (expectedKey && expectedKey !== review.key) throw failure('BAD_PACKAGE')
    if (outstanding().has(review.key)) throw failure('PENDING')
    const app = review.application, text = actionNames[review.action]
    const facts = [node('p','签名验证通过。请核对这份本机安装包。'),
      rows([['发布者',review.publisher],['版本',review.currentVersion ? review.currentVersion+' → '+app.version : app.version],
        ['来源',file.name],['声明能力',permissions(app.capabilities)]]),
      identity(app.packageId,review.fingerprint,review.digest)]
    if (review.action !== 'install') facts.push(node('p','保留已有数据。当前窗口的凭据将在切换后失效。'))
    const change = { action:review.action, digest:review.digest, generation:review.generation,
      revision:review.revision, requestId:nextId() }
    modal(text+'「'+app.name+'」',facts,[button('取消',close,'secondary'),
      button('确认'+text,() => commit({ key:review.key, change, package:bundle, seal:review.seal },app.name),'primary')])
  } catch (e) {
    modal('无法添加应用',[node('p',message(e.code))],[button('取消',close,'secondary'),
      button('重新选择',() => { close(); choose(expectedKey) },'primary')])
  } finally {
    busy = false
    el('first').disabled = el('add').disabled = false
    renderPending()
  }
}
function remember(key,requestId,change,name) {
  delayed.delete(key)
  missing.delete(key)
  if (requestId) unanswered.set(key,requestId)
  else unanswered.delete(key)
  if (requestId && change) sentCommands.set(key,{ change:{ ...change },name })
  else if (!requestId) sentCommands.delete(key)
  if (unanswered.size) {
    const entries = Array.from(unanswered,([key,requestId]) => ({key,requestId,...sentCommands.get(key)}))
    sessionStorage.setItem(pendingKey,JSON.stringify(entries))
  } else sessionStorage.removeItem(pendingKey)
  renderPending()
}
// The name is passed beside the request: a first installation is not in the snapshot yet.
function completed(key,requestId,receipt,queried = false,name) {
  if (receipt.requestId !== requestId || !['applied','failed','voided'].includes(receipt.phase)) return
  if (unanswered.get(key) === requestId) remember(key,null)
  if (!queried && receipt.phase === 'applied') {
    filter = receipt.action === 'uninstall' ? 'removed' : 'installed'
    el('search').value = ''
  }
  // S-4. A background answer cannot navigate away from another app's confirmation.
  if (!queried || (!busy && !el('modal').open && current === 'library')) {
    const label = snapshot.applications.find(item => item.key === key)?.name ?? name
    if (receipt.phase === 'applied') notice((label ? '「'+label+'」' : '')+'已'+actionNames[receipt.action]+'。')
    else notice(message(receipt.code),receipt.phase === 'failed')
  }
  changes.postMessage('changed')
}
// R-2, A-12. This channel has no network adapter and no app token. It operates exclusively
// on the ephemeral data copy bound to the selected package, request and original revision.
// W03/W05. Only the parent knows the generation token. Retain the unanswered envelope
// for this page without storing the user's text or any credential in browser storage.
// The page only says where its button is. The Host keeps that point inside the page's own area.
function placed(target,at) {
  const r=target.pane.querySelector('iframe')?.getBoundingClientRect()
  if (!r || !at || !['left','top','right','bottom'].every(k=>Number.isFinite(at[k]))) return null
  const x=v=>Math.max(r.left,Math.min(r.right,r.left+v)), y=v=>Math.max(r.top,Math.min(r.bottom,r.top+v))
  return {left:x(at.left),right:x(at.right),top:y(at.top),bottom:y(at.bottom)}
}
async function scoped(target,payload,data) {
  const live=()=>pages.has(target) && !target.expired
  if (!live() || !payload.capabilities.includes('sessions@1')) throw failure('DENIED')
  const op=data.text, input=data.revision
  const session=input?.session
  const request=(path,operation,body)=> {
    if (!live()) throw failure('DENIED')
    return api(path,{key:target.key,generation:target.generation,token:payload.token,operation,input:body})
  }
  const valid=typeof session==='string' && /^[a-f0-9]{32}$/.test(session)
  if (data.operation==='authority') {
    if (!valid || target.pane.hidden || document.querySelector('dialog[open]') ||
        !['materials','model','models','editor','review','publication','project','access','material','file','export'].includes(op)) throw failure('DENIED')
    const workspaceId = target.sessions?.find(r => r.session === session)?.workspace || ''
    const result=await present({view:op,session,task:input.task,material:input.material,anchor:placed(target,input.anchor),owner:target,pageName:target.name,
      openModelsCentre:({focus,register})=>settingsPage.openModelsAuthority({focus,register}),
      snapshot:(after=0)=>request('service','snapshot',{session,after}),
      call:(method,args={})=>request(method==='picker'?'picker':'authority',method,args),
      onDetach:op==='review' ? () => detachView({ appKey:target.key, objectKind:'review', objectId:session, workspace:workspaceId, silent:true }) : undefined})
    if (live() && !['export','material','file'].includes(op)) changes.postMessage('sessions')
    if (live() && op==='project' && result) {
      if (target===homePage()) adoptProject(target,session)
      rightPanel.invalidateFiles()
    }
    return result
  }
  if (data.operation!=='service' || (!valid && !['list','search','skills'].includes(op))) throw failure('DENIED')
  const key='longe:request:'+target.key+':'+session
  if (op==='pending') return JSON.parse(sessionStorage.getItem(key)||'null')
  if (!['list','search','organize','fork','reference','create','snapshot','draft','attach','detach','attachment','erase','lookup','submit','void','stop','answer','output','compress','reconcile','reattach','skills','files','find'].includes(op))
    throw failure('DENIED')
  if (op==='submit' && typeof input.request==='string') {
    const pending=JSON.parse(sessionStorage.getItem(key)||'null')
    if (pending && pending.request!==input.request) throw failure('PENDING')
    const {request,expected,draftVersion,revision,model,write,skill,attachments}=input
    sessionStorage.setItem(key,JSON.stringify({session,request,expected,draftVersion,revision,model,write,skill,attachments}))
  }
  const clear=()=> {
    if (JSON.parse(sessionStorage.getItem(key)||'null')?.request===input.request) sessionStorage.removeItem(key)
  }
  try {
    const result=await request('service',op,input)
    if (target.pendingDraft===session && op==='draft') delete target.pendingDraft
    if (live() && target===homePage()) {
      if (op==='list') {
        target.sessions=result.sessions
        target.projectTree=result.projectTree
        renderNavigation()
        settingsPage?.sync({reason:'sessions'})
      } else if (op==='search' && result.tag===target.searchTag) {
        target.matches=result.matches
        renderNavigation()
      } else if (['create','draft','attach','detach','erase','submit','fork','organize','answer'].includes(op)) {
        changes.postMessage('sessions')
      } else if (op==='snapshot') {
        target.tutorial=!!result.tutorial
        if (target.selected!==session) {
          target.selected=session
          renderNavigation()
          syncChrome()
        }
      }
    }
    if (['submit','void','lookup'].includes(op) && ['accepted','voided'].includes(result.state)) clear()
    return result
  } catch (e) {
    // S-4 / A-29. Losing an autosave reply leaves its outcome unknown.
    // Keep that warning across failed background reads of this same session.
    // A state refresh cannot acknowledge a draft. Never retry the write.
    if (live() && target.key===snapshot.home?.key && e.code==='OFFLINE' && e.status==null) {
      if (op==='draft') target.pendingDraft=session
      if (op==='draft' || op==='create' || (op==='snapshot' && target.pendingDraft===session))
        throw failure('STORAGE')
    }
    if (op==='submit' && e.confirmed && !['STORAGE','UNAVAILABLE'].includes(e.code)) clear()
    throw e
  }
}

function applicationDocument(html,nonce,checking,startNew=false,workbench=false) {
  const bridge = `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; form-action 'none'; base-uri 'none'">
    <script>(() => {
      const pending = new Map()
      // S-5, A-33. Cooperative cleanup belongs to this document. Host access still
      // goes through R-7 on every call, independently of whether the page cooperates.
      const lifetime = new AbortController()
      function stop() {
        if (lifetime.signal.aborted) return
        lifetime.abort()
        // A result in transit may already have committed. Do not label it a failed write.
        for (const call of pending.values()) call.reject(lifetime.signal.reason)
        pending.clear()
      }
      addEventListener('pagehide',stop,{once:true})
      let sequence = 0, readyToReceive = false
      const queued = []
      function deliver(data) {
        if (lifetime.signal.aborted) return
        if (!readyToReceive) { queued.push(data); return }
        window.dispatchEvent(new CustomEvent('longe:workspace',{detail:data}))
      }
      const available = new Promise(resolve => {
        function receive(event) {
          if (event.source !== parent || event.data?.bind !== '${nonce}' || !event.ports[0]) return
          removeEventListener('message',receive)
          const port = event.ports[0]
          port.onmessage = ({data}) => {
            if (data.stopped === true) return stop()
            if (data.selection || data.preferences || data.storage) return deliver(data)
            const item = pending.get(data.id)
            if (!item) return
            pending.delete(data.id)
            if (data.error) item.reject(new Error(data.error))
            else item.resolve(data.value)
          }
          resolve(port)
        }
        addEventListener('message',receive)
        parent.postMessage({ hello:'${nonce}' },'*')
      })
      async function call(operation,text,revision) {
        const port = await available
        if (lifetime.signal.aborted) throw new Error('DENIED')
        return new Promise((resolve,reject) => {
          const id = ++sequence
          pending.set(id,{resolve,reject})
          port.postMessage({ id,operation,text,revision })
        })
      }
      const checking = ${checking}
      let announced = false
      const announce = ready => {
        if (!checking || announced) return
        announced = true
        available.then(port => port.postMessage({ ready }))
      }
      if (checking) {
        const failure = e => { e.preventDefault(); announce(false) }
        addEventListener('error',failure,true)
        addEventListener('unhandledrejection',failure)
        addEventListener('load',() => {
          // The only script in a static document is the host bridge itself.
          if (document.scripts.length === 1) announce(true)
        },{ once:true })
      }
      let lastPointer = 0
      const notifyPointer = (force = false) => {
        const now = Date.now()
        if (!force && now - lastPointer < 120) return
        lastPointer = now
        available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ pointer:true }) })
      }
      document.addEventListener('pointerenter',()=>notifyPointer(true),true)
      document.addEventListener('pointermove',()=>notifyPointer(false),{passive:true})
      document.addEventListener('pointerdown',()=>notifyPointer(true),{passive:true})
      document.addEventListener('pointerleave',()=>{ lastPointer = 0 },true)
      Object.defineProperty(window,'Longe',{value:Object.freeze({
        signal:lifetime.signal, checking, startNew:${startNew}, showTutorial:${!checking && preferences.showTutorial},
        sendShortcut:'${preferences.sendShortcut==='mod-enter'?'mod-enter':'enter'}',
        chatWidth:'${preferences.chatWidth==='wide'?'wide':'standard'}',
        service:(operation,input={})=>call('service',operation,input),
        present:(view,session,task,material,anchor)=>call('authority',view,{session,task,material,anchor}),
        clear:()=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ blank:true }) }) },
        rail:name=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ rail:name }) }) },
        panel:name=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ panel:name }) }) },
        // S-27. Asks the Host window to check again or to show the details. It can change nothing else.
        storage:action=>call('storage',action),
        focus:()=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ focus:true }) }) },
        panelSummary:summary=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ panelSummary:summary }) }) },
        ready:()=>{
          announce(true)
          if (!readyToReceive) {
            readyToReceive = true
            while (queued.length && !lifetime.signal.aborted)
              window.dispatchEvent(new CustomEvent('longe:workspace',{detail:queued.shift()}))
          }
        },
        read:()=>call('data.read'), save:(text,revision)=>call('data.write',text,revision)
      })})
    })()</script>`
  // As with the bridge, only Host-owned static markup is added. The signed
  // archive stays unchanged. Neither trial pages nor other apps get this theme.
  const appearance=workbench && !checking ? el('workbenchAppearance').innerHTML : ''
  return '<!doctype html><meta charset="utf-8">' + bridge + appearance + html.replace(/<!doctype html>/i,'')
}
function runTrial(copy) {
  if (!/<!doctype html>/i.test(copy.html)) return Promise.resolve(false)
  return new Promise(resolve => {
    const frame = node('iframe')
    frame.hidden = true
    frame.title = '试运行'
    frame.referrerPolicy = 'no-referrer'
    frame.setAttribute('sandbox','allow-scripts')
    const nonce = nextId()
    let revision = copy.revision, text = copy.text, port, done = false
    const stop = ready => {
      if (done) return
      done = true
      clearTimeout(deadline)
      window.removeEventListener('message',connect)
      port?.close()
      frame.remove()
      resolve(ready)
    }
    function connect(event) {
      if (port || done || event.source !== frame.contentWindow || event.origin !== 'null' ||
          event.data?.hello !== nonce) return
      window.removeEventListener('message',connect)
      const channel = new MessageChannel()
      port = channel.port1
      port.onmessage = ({data}) => {
        if (done) return
        if (typeof data?.ready === 'boolean') return stop(data.ready)
        if (!Number.isSafeInteger(data?.id)) return
        const reply = result => port.postMessage({ id:data.id,...result })
        if (!copy.capabilities.includes(data.operation)) return reply({error:'DENIED'})
        if (data.operation === 'data.write') {
          if (data.revision !== revision) return reply({error:'DRAFT_CONFLICT'})
          if (typeof data.text !== 'string' || data.text.length > 24000) return reply({error:'BAD_INPUT'})
          text = data.text
          revision++
        } else if (data.operation !== 'data.read') return reply({error:'DENIED'})
        reply({value:{ text,revision }})
      }
      frame.contentWindow.postMessage({ bind:nonce },'*',[channel.port2])
    }
    const deadline = setTimeout(()=>stop(false),8000)
    window.addEventListener('message',connect)
    frame.srcdoc = applicationDocument(copy.html,nonce,true)
    document.body.append(frame)
  })
}
async function commit(input,name) {
  if (busy || outstanding().has(input.key)) return
  busy = true
  el('modal').querySelectorAll('button').forEach(b => { b.disabled = true })
  try {
    if (input.change.digest != null) {
      const progress = node('p','正在用副本试运行…')
      progress.setAttribute('role','status')
      el('body').append(progress)
      const copy = await api('trial',input)
      input.trial = { stamp:copy.stamp, ready:await runTrial(copy) }
    }
    // Only this request can publish an installation. A missing response must be reconciled.
    notice()
    remember(input.key,input.change.requestId,input.change,name)
    const receipt = await api('actions',input)
    el('modal').close()
    completed(input.key,input.change.requestId,receipt,false,name)
  } catch (e) {
    el('modal').close()
    const sent = unanswered.get(input.key) === input.change.requestId
    if (e.confirmed && sent) remember(input.key,null)
    if (!sent || e.code !== 'OFFLINE') report(e)
  } finally {
    busy = false
    el('dismiss').disabled = false
    renderPending()
    await refresh()
  }
}
// A-29 / S-7. A read never takes the page's submission lock. Render each result as
// it arrives, even when a different app's receipt is still waiting on the network.
async function queryOne(key,id) {
  try {
    const receipt = await api('receipt/'+key+'/'+id)
    if (outstanding().get(key) === id) completed(key,id,receipt,true)
  } catch (error) {
    if (error.code === 'UNAUTHORIZED') throw error
    // R-10. Neither a receipt nor an unfinished operation exists for this request (and for a
    // first installation, no installation record yet). Offer re-confirmation; never void here.
    const unfound = error.status === 404 && ['PENDING','NO_APP'].includes(error.code)
    if (outstanding().get(key) === id && unfound && unanswered.get(key) === id) missing.set(key,id)
    else if (outstanding().get(key) === id) {
      delayed.set(key,id)
      if (error.code !== 'OFFLINE' && !busy && !el('modal').open) report(error)
    }
  } finally {
    if (checking.get(key) === id) checking.delete(key)
  }
  await refresh()
}
async function query(onlyKey) {
  if (busy) return
  const entries = [...outstanding()].filter(([key]) => (!onlyKey || onlyKey === key) && !checking.has(key))
  if (!entries.length) return
  for (const [key,id] of entries) {
    delayed.delete(key)
    missing.delete(key)
    checking.set(key,id)
  }
  renderPending()
  if (current === 'library') renderList()
  await Promise.all(entries.map(([key,id]) => queryOne(key,id)))
}
// R-10, S-4. The Host decides in the same exclusive update as execution: it voids the request only
// if it was never accepted and nothing is pending. If it was accepted first, its own receipt is
// the answer. After a void the person sees the current version and confirms again, or not.
async function reconfirm(key) {
  const requestId = unanswered.get(key), record = sentCommands.get(key)
  if (busy || !canReconfirm(key)) return
  busy = true
  notice()
  renderPending()
  if (current === 'library') renderList()
  let receipt, code
  try {
    receipt = await api('void',{ key,change:record.change })
  } catch (e) {
    // STALE: the confirmation can no longer execute, since the revision never goes back.
    if (e.code !== 'STALE') {
      if (e.code === 'PENDING') missing.delete(key)
      report(e)
      return
    }
    code = 'STALE'
  } finally {
    busy = false
    renderPending()
  }
  if (receipt && receipt.requestId === requestId && ['applied','failed'].includes(receipt.phase)) {
    completed(key,requestId,receipt,false,record.name)
    return refresh()
  }
  if (receipt && receipt.requestId === requestId && receipt.code === 'PENDING') {
    // Accepted after the window's query and still running: keep checking the original only.
    missing.delete(key)
    notice(message('PENDING'))
    return refresh()
  }
  if (!code && !(receipt?.requestId === requestId && receipt.phase === 'voided')) return refresh()
  remember(key,null)
  changes.postMessage('changed')
  await refresh()
  const app = snapshot.applications.find(item => item.key === key)
  const label = '「'+(record.name || '应用')+'」'
  if (app) detail(app,message(code || 'VOIDED'))
  else modal(actionNames[record.change.action]+label,
    [node('p','原请求没有被受理，已作废。'+label+'尚未安装。')],
    [button('取消',close,'secondary'),button('选择安装包',() => { close(); choose(key) },'primary')])
}
// A page can be visible, beside another one, or parked in the same window. Closing the
// page is the only navigation action that destroys it. Deactivation stops its authority.
function releasePage(page) {
  dismissAuthority(page)
  pages.delete(page)
  window.removeEventListener('message',page.bind)
  page.port?.close()
  page.pane.remove()
}
function runningVersion(page) {
  return snapshot.applications.find(a => a.key===page.key && a.running &&
    a.installation.state==='active' && a.installation.generation===page.generation)
}
function expirePages() {
  for (const page of pages) {
    if (connection.ended) page.banner.hidden = true
    if (page.expired || (!connection.ended && runningVersion(page))) continue
    page.expired = true
    dismissAuthority(page)
    page.port?.postMessage({stopped:true})
    page.banner.hidden = connection.ended
    if (page===active) notice()
  }
}
function requestClose(page) {
  if (busy || !pages.has(page)) return
  el('pagesMenu').hidePopover()
  modal('关闭「'+page.name+'」的页面？',[
    node('p','未保存的内容会丢失。关闭页面不会停用应用。')
  ],[button('取消',close,'secondary'),button('关闭页面',() => {
    if (busy) return
    close()
    const wasActive = active===page
    // Continue with the next tab, or the previous one at the end of the list.
    // Closing a main document should never take a visible companion out of its slot.
    const candidates = [...pages].filter(p=>p!==companion || !workspace.side)
    const index = candidates.indexOf(page)
    const neighbor = candidates[index+1] || candidates[index-1]
    if (page===companion) {
      sideRequest++
      companion = null
      choosing = false
      workspace.showSide(false)
    }
    releasePage(page)
    if (!wasActive) draw()
    else if (neighbor) activate(neighbor)
    else navigate('library')
    el('title').focus({preventScroll:true})
  },'primary')])
}
function namedIcon(id,label,fn) {
  const b = button(null,fn,'icon')
  b.append(icon(id))
  b.title = label
  b.setAttribute('aria-label',label)
  return b
}
function pageName(page) {
  return page.name+(page.expired ? ' · 已停止' : '')
}
// S-10 / R-15. Open a real standalone OS browser window backed by a Host-registered view.
// If the browser or OS blocks the popup, immediately cancel the pending view and keep the original page intact.
async function detachView({ appKey, objectKind, objectId, workspace = '', gap = null, silent = false }) {
  if (connection.ended || connection.unavailable) {
    if (!silent) notice('当前未连接到 Longe Host，无法拆出独立窗口。', true)
    return false
  }
  const { view, ticket } = await api('views', {
    appKey, objectKind, objectId, workspace: workspace || null, gap
  })
  const width = Math.min(980, Math.max(680, Math.round((window.outerWidth || 1120) * 0.78)))
  const height = Math.min(760, Math.max(560, Math.round((window.outerHeight || 760) * 0.85)))
  const left = Math.max(0, (window.screenX || 0) + 48)
  const top = Math.max(0, (window.screenY || 0) + 40)
  const features = `popup=yes,resizable=yes,scrollbars=yes,width=${width},height=${height},left=${left},top=${top}`
  const url = '/apps?view=' + encodeURIComponent(view.viewId) + '#ticket=' + ticket
  let popup = null
  try { popup = window.open(url, 'longe-view-' + view.viewId, features) } catch { popup = null }
  if (!popup) {
    await api('views/' + encodeURIComponent(view.viewId) + '/close', { reason: 'popup_blocked' }).catch(() => {})
    if (!silent) notice('系统阻止了打开新窗口。原视图和未保存的内容已保留。', true)
    return false
  }
  try { popup.focus() } catch { /* ignore */ }
  return true
}
function detachPage(page) {
  if (!page || page.expired) return
  el('pagesMenu').hidePopover()
  if (page === homePage() && page.selected) {
    const ws = page.sessions?.find(r => r.session === page.selected)?.workspace || ''
    return detachView({ appKey: page.key, objectKind: 'session', objectId: page.selected, workspace: ws })
  }
  return detachView({ appKey: page.key, objectKind: 'application', objectId: page.key })
}
function tabFor(page, showDetach = false) {
  const tab = node('div',null,'place')
  const name = pageName(page)
  tab.classList.toggle('selected',active===page)
  const select = button(null,() => activate(page),'placeName')
  select.title = name
  select.append(glyph(page),node('span',name,'truncate'))
  mark(select,active===page)
  // The outline offers the side panel, the filled half says a page is already there.
  if (workspace.side && !choosing && companion===page) {
    select.append(icon('beside'))
    select.setAttribute('aria-label',name+'，在辅助栏')
  }
  tab.append(select)
  if (showDetach && !page.expired && !connection.ended)
    tab.append(namedIcon('detach','在新窗口打开'+page.name,() => detachPage(page)))
  else if (!showDetach) {
    tab.oncontextmenu = e => {
      e.preventDefault()
      commandMenu(select, [
        ...(!page.expired && !connection.ended ? [['在新窗口打开', () => detachPage(page)]] : []),
        ['关闭页面', () => requestClose(page)]
      ], 'start')
    }
  }
  tab.append(namedIcon('close','关闭'+name+'的页面',() => requestClose(page)))
  return tab
}
function railButton(app,side=false) {
  const b = button(null,() => {
    el('appsMenu').hidePopover()
    return openApp(app,side)
  },'appLink')
  b.title = app.name
  b.append(glyph(app),node('span',app.name,'truncate'))
  if (side) b.setAttribute('aria-label','选择'+app.name+'并排打开')
  else mark(b,active?.key===app.key && !active.expired)
  return b
}
let pageSignature, documentNumber = 0
function renderPages() {
  if (!snapshot) return
  renderNavigation()
  const usable = connection.ended ? [] : snapshot.applications.filter(activeEntry)
  const side = workspace.side && !choosing ? companion : null
  const displays = (page,app) => page?.key===app.key && !page.expired
  const choices = usable.filter(app=>!displays(active,app) && !displays(companion,app))
  const hasPages = pages.size>0
  const opened = el('opened')
  const tabs = workspace.tabs && hasPages
  el('showPages').hidden = !hasPages
  el('pageCount').textContent = pages.size
  el('showPages').title = '已打开的页面，'+pages.size+' 个'
  el('showPages').setAttribute('aria-label',el('showPages').title)
  el('toggleSide').hidden = !workspace.side && !companion && !choices.length
  el('shortcuts').hidden = !usable.length
  el('sideHead').hidden = !workspace.side
  el('sideChoices').hidden = !workspace.side || !!side
  el('pickSide').hidden = !side || !choices.length
  el('detachSide').hidden = !side || side.expired || connection.ended
  el('promote').hidden = !side
  const promotion = active?'交换位置':'移到主区'
  el('promote').textContent = promotion
  el('promote').title = promotion
  el('promote').setAttribute('aria-label',promotion)
  opened.hidden = !tabs
  el('workbar').classList.toggle('has-tabs',tabs)
  for (const page of pages) {
    page.pane.hidden = page!==active && page!==side
    page.pane.dataset.slot = page===side?'side':'main'
  }
  // A background status refresh must not replace focused controls or scroll a tab list.
  const signature = JSON.stringify([current,workspace.side,choosing,workspace.tabs,
    usable.map(a=>[a.key,a.name,a.installation.generation]),
    [...pages].map(p=>[p.key,p.generation,p.expired,p===active,p===side])])
  syncChrome()
  if (pageSignature===signature) return
  pageSignature=signature
  el('pinned').replaceChildren(...usable.map(app => {
    const line = node('div',null,'railItem')
    const main = railButton(app)
    line.append(main)
    if (displays(side,app)) {
      main.title = app.name+'，在辅助栏'
      main.setAttribute('aria-label',main.title)
      main.append(icon('beside'))
    } else if (!displays(active,app))
      line.append(namedIcon('pair','在辅助栏打开'+app.name,() => {
        el('appsMenu').hidePopover()
        return openApp(app,true)
      }))
    return line
  }))
  const previous=transitions.anchor()
  opened.replaceChildren(...[...pages].map(p => tabFor(p,false)))
  el('pageList').replaceChildren(...[...pages].map(p => tabFor(p,true)))
  workspace.pagesChanged()
  syncChrome()
  transitions.show(active?.pane || el(current),side?.pane,previous)
  for (const id of ['toggleSide','sideGrip','hideSide'])
    el(id).setAttribute('aria-controls','sideHead '+(side?.pane.id || 'sideChoices'))
  const title = el('sideTitle')
  if (side) title.replaceChildren(glyph(side),node('span',pageName(side),'truncate'))
  else title.textContent = '并排打开'
  if (workspace.side && !side) {
    const heading = node('p',choices.length?'选择一个应用，与主区一起使用。':'没有其他可并排打开的应用。')
    el('sideChoices').replaceChildren(heading,...choices.map(app=>railButton(app,true)))
    if (companion && choosing) el('sideChoices').append(button('取消',() => {
      sideRequest++
      choosing = false
      renderPages()
      el('sideTitle').focus()
    },'secondary'))
  }
}
function toggleSide(visible) {
  sideRequest++
  choosing = false
  workspace.showSide(visible)
  renderPages()
  if (visible) el('sideTitle').focus({preventScroll:true})
}
function activate(page,side=false) {
  if (!pages.has(page)) return
  el('pagesMenu').hidePopover()
  workspace.dismissDrawer()
  if (side) {
    if (active===page) return
    sideRequest++
    companion = page
    choosing = false
    workspace.showSide(true)
  } else {
    navigationId++
    if (companion===page) {
      sideRequest++
      companion = workspace.side && !choosing ? active : null
      if (!companion && !choosing) workspace.showSide(false)
    }
    active = page
    current = 'surface'
    notice()
  }
  draw()
  if (side) el('sideTitle').focus({preventScroll:true})
  else el('title').focus({preventScroll:true})
}
async function openApp(app,side=false,startNew=false) {
  if (busy || waiting(app)) return
  const seq = side ? ++sideRequest : ++navigationId
  const outdated = () => seq!==(side ? sideRequest:navigationId)
  const existing = () => [...pages].find(p=>!p.expired && p.key===app.key &&
    p.generation===app.installation.generation)
  const shown = existing()
  if (shown) return activate(shown,side)
  let payload
  try { payload = await api('open/'+app.key) }
  catch (error) { if (!outdated()) throw error;return }
  if (outdated()) return
  const same = existing()
  if (same) return activate(same,side)
  const live = snapshot.applications.find(a=>a.key===app.key)
  if (!live || !activeEntry(live) || live.installation.generation!==payload.generation ||
      app.installation.generation!==payload.generation) {
    await refresh()
    throw failure('STALE')
  }
  const frame = node('iframe')
  frame.setAttribute('sandbox','allow-scripts')
  frame.referrerPolicy = 'no-referrer'
  frame.title = app.name
  const pane = node('section',null,'appPane')
  pane.id = 'document-'+String(++documentNumber)
  pane.setAttribute('aria-label',app.name)
  const banner = node('p','应用已停止或版本已改变。请复制未保存的内容，再重新打开。','pageWarning')
  banner.setAttribute('role','status')
  banner.hidden = true
  pane.hidden = true
  const nonce = nextId()
  const target = { key:app.key, name:app.name, generation:payload.generation,pane,banner,
    lease:{ key:app.key,generation:payload.generation,token:payload.token } }
  pages.add(target)
  // T-32, D-67. The same centre as the composer's picker opens, embedded inside full-screen Settings.
  target.canConfigureModels = payload.capabilities.includes('models@1')
  target.configure = target.canConfigureModels ? () => {
    if (target.expired || document.querySelector('dialog[open]')) return
    settingsPage.open('providers', { trigger: el('openSettings') })
  } : null
  // R-7. The owner credential, the application token and the choice of target stay in Host.
  // No message can substitute a URL, an identity, another generation or a management command.
  target.bind = event => {
    if (!pages.has(target) || target.port || event.source !== frame.contentWindow ||
        event.origin !== 'null' || event.data?.hello !== nonce) return
    window.removeEventListener('message',target.bind)
    const channel = new MessageChannel()
    target.port = channel.port1
    target.port.onmessage = async ({data}) => {
      if (!pages.has(target)) return
      if (data?.pointer === true) { hideRailTooltip(); return }
      if (data?.blank === true && target === homePage() && !target.expired) {
        if (target.tutorial) dismissAuthority(target)
        target.tutorial = false
        target.panelSummary = null
        rightPanel.setSummary(null)
        if (target.selected !== null) {
          target.selected = null
          renderNavigation()
        }
        syncChrome()
        return
      }
      if (data?.rail === 'search' && target === homePage() && target === active && !target.expired) return findSessions()
      if (data?.panel && ['files','info','results'].includes(data.panel) && target === homePage() && target === active && !target.expired) {
        rightPanel.openKind(data.panel)
        return
      }
      // R-23. The page asks before it takes the keyboard back. Someone may be typing in the terminal or
      // another field here, and the rest of that line would land in the conversation.
      if (data?.focus === true) {
        if (target === homePage() && target === active && !target.expired && !settingsPage?.openState && !document.querySelector('dialog[open]') &&
            !document.activeElement?.closest('input,textarea,[contenteditable],#projectPanel'))
          target.port.postMessage({selection:{action:'focus'}})
        return
      }
      if (data?.panelSummary && typeof data.panelSummary === 'object' && target === homePage() && !target.expired) {
        target.panelSummary = data.panelSummary
        rightPanel.setSummary(data.panelSummary)
        syncChrome()
        return
      }
      if (!Number.isSafeInteger(data?.id)) return
      const reply = result => { if (pages.has(target) && !target.expired) target.port.postMessage({ id:data.id,...result }) }
      if (target.expired) return
      const operation = data.operation
      if (operation==='storage') {
        if (target !== homePage()) return reply({error:'DENIED'})
        if (data.text==='recheck') {
          if (!userActed()) return reply({error:'DENIED'})
          try { reply({value:brief(await storage.recheck())}) }
          catch (e) { reply({error:e.code || 'OFFLINE'}) }
        } else {
          if (data.text==='details') openStorage(el('openSettings'))
          reply({value:null})
        }
        return
      }
      if (operation==='service' || operation==='authority') {
        // Input events do not cross a frame boundary. Settle the rail when
        // the workbench starts work; initial reads and polling are not edits.
        if (target===homePage() && !['list','snapshot','pending','files','find'].includes(data.text)) season.settle()
        try { reply({value:await scoped(target,payload,data)}) }
        catch(e) { reply({error:e.code || 'DENIED'}) }
        return
      }
      if (!['data.read','data.write'].includes(operation)) return reply({ error:'DENIED' })
      const edit = operation === 'data.write' ?
        { text:data.text, revision:data.revision, generation:target.generation } : null
      if (edit && (typeof edit.text !== 'string' || edit.text.length > 24000 || !Number.isSafeInteger(edit.revision)))
        return reply({ error:'BAD_INPUT' })
      try {
        const value = await api('call',{ key:target.key,generation:target.generation,token:payload.token,operation,edit })
        reply({ value })
      } catch (error) { reply({ error:error.code || 'DENIED' }) }
    }
    frame.contentWindow.postMessage({ bind:nonce },'*',[channel.port2])
    // Deactivation can win the race with the frame's first binding message.
    if (target.expired) target.port.postMessage({stopped:true})
    else {
      syncChrome()
      if (target===homePage() && preferences.revision>=0) target.port.postMessage({preferences})
      if (target===homePage() && storage.current) target.port.postMessage({storage:brief(storage.current)})
      if (target.pendingSelection) {
        const pendingSelection = target.pendingSelection
        delete target.pendingSelection
        target.port.postMessage({ selection: pendingSelection })
      }
    }
  }
  window.addEventListener('message',target.bind)
  frame.srcdoc = applicationDocument(payload.html,nonce,false,startNew,app.key===snapshot.home?.key)
  pane.append(banner,frame)
  el('surface').append(pane)
  activate(target,side)
}
el('pickSide').onclick = () => {
  sideRequest++
  choosing = true
  renderPages()
  el('sideChoices').querySelector('button')?.focus()
}
el('promote').onclick = () => { if (companion) activate(companion) }
el('detachSide').onclick = () => { if (companion && !companion.expired) detachPage(companion).catch(report) }
window.addEventListener('longe:detach-help', event => {
  const { topic = 'cover', gap = null, done } = event.detail || {}
  detachView({ appKey: 'host:tutorial', objectKind: 'tutorial', objectId: topic, gap, silent: true })
    .then(ok => {
      if (ok && settingsPage.openState && settingsPage.activeTab === 'help') settingsPage.close(false)
      done?.(ok)
    })
    .catch(err => done?.(false, message(err.code)))
})
el('pagesMenu').addEventListener('toggle',() => {
  if (el('pagesMenu').matches(':popover-open'))
    el('pageList').querySelector('.placeName')?.focus()
})
// State changes require a fresh read, even if an earlier probe is in flight.
function refresh() { return connection.refresh(true) }
function acceptState(data) {
  snapshot = data
  expirePages()
  draw()
}
// D-27. A read-only management visit never asks for installation. Longe prepares
// only the designated signed package, through the normal preview, trial and receipt.
async function launchHome() {
  async function prepare() {
    await refresh()
    const home=snapshot.home
    if (home?.action!=='prepare' || outstanding().has(home.key) || connection.unavailable) return
    const item=(await api('catalogue')).find(row=>row.key===home.key)
    if (!item) throw failure('UNAVAILABLE')
    const review=await api('preview',item.bundle)
    if (review.key!==home.key || review.action!=='install' || review.revision!==0 || review.generation!==0) {
      await refresh()
      return
    }
    const change={action:'install',digest:review.digest,revision:0,generation:0,requestId:nextId()}
    await commit({key:review.key,change,package:item.bundle,seal:review.seal},item.name)
  }
  if (snapshot.home?.action==='prepare') {
    // The Host still validates the sealed revision and generation if two browsers race.
    if (navigator.locks) await navigator.locks.request('longe:prepare-home',prepare)
    else await prepare()
  }
  const app=homeApp()
  if (snapshot.home?.action==='open' && app && !connection.unavailable) await openApp(app)
}
async function start() {
  const params = new URLSearchParams(location.search)
  const ticket = new URLSearchParams(location.hash.slice(1)).get('ticket')
  const viewId = params.get('view')
  const home = params.has('home')
  if (ticket !== null) history.replaceState(null,'',viewId ? '/apps?view=' + encodeURIComponent(viewId) : home ? '/apps?home' : '/apps')
  // An unavailable error catalogue must not prevent the launcher opening its page.
  try { errors = await (await fetch('/errors.json',{cache:'no-store',credentials:'omit'})).json() }
  catch { errors = {} }
  if (ticket) {
    token = (await api('session',{ ticket })).session
    sessionStorage.setItem(credential,token)
  } else token = sessionStorage.getItem(credential)
  if (!token) throw failure('UNAUTHORIZED')
  storage.refresh()
  if (viewId) {
    await startDetachedWindow({
      viewId, api, getToken: () => token, message, failure, applicationDocument,
      present, dismissAuthority, changes, storage,
      getDark: () => dark,
      setDark(next) {
        dark = !!next
        themeMode = dark ? 'dark' : 'light'
        try {
          localStorage.setItem('longe:dark', String(dark))
          localStorage.setItem('longe:theme', themeMode)
        } catch { /* Window only. */ }
        // D-67. The theme lives in the owner's profile, so the main window keeps this choice.
        api('preferences')
          .then(current => api('preferences', { revision: current.revision, themeMode }))
          .then(() => changes.postMessage('preferences'))
          .catch(() => { /* Window keeps its local choice. */ })
      }
    })
    return
  }
  const previous = sessionStorage.getItem(pendingKey)
  if (previous) {
    try {
      const value = JSON.parse(previous)
      // The earlier developer build persisted just one request.
      for (const record of Array.isArray(value) ? value : [value]) {
        if (typeof record?.key === 'string' && typeof record.requestId === 'string' &&
            /^[a-f0-9]{64}$/.test(record.key) && /^[a-f0-9]{32}$/.test(record.requestId)) {
          unanswered.set(record.key,record.requestId)
          // Earlier builds kept the identifier only: such a request can still be checked.
          const c = record.change
          if (c && c.requestId === record.requestId && typeof c.action === 'string' && c.action.length <= 32 &&
              Number.isSafeInteger(c.revision) && c.revision >= 0 && Number.isSafeInteger(c.generation) &&
              c.generation >= 0 && (c.digest === null || /^[a-f0-9]{64}$/.test(c.digest ?? '')))
            sentCommands.set(record.key,{ change:c,name:typeof record.name === 'string' ? record.name.slice(0,48) : undefined })
        }
      }
    } catch { sessionStorage.removeItem(pendingKey) }
  }
  // A first failed state read has no list to preserve. Retry that read from
  // the gate without redeeming the one-time launcher ticket a second time.
  el('retryOpen').onclick = () => openWindow(home).catch(stopped)
  await openWindow(home)
}
async function openWindow(home) {
  const retry = el('retryOpen')
  if (retry.disabled || connection.ended || snapshot) return
  retry.disabled = true
  retry.textContent = '连接中…'
  if (!retry.hidden) el('hint').textContent = '正在连接…'
  launching=home
  try {
    const [state] = await Promise.all([api('state'),readPreferences(),readRail()])
    if (connection.ended) return
    // Preparing the home app can take longer than the read. Retire the
    // recovery action before the first launch or it could start a second one.
    if (!retry.hidden) showGate('正在打开 Longe…','')
    acceptState(state)
  } catch (error) {
    if (!connection.ended && error.code === 'OFFLINE') {
      showGate('暂时连不上 Longe','如果重试后仍未连接，'+desktopHint(),true)
      return
    }
    throw error
  } finally {
    retry.disabled = false
    retry.textContent = '重新连接'
    if (!retry.hidden) retry.focus()
  }
  if (launching) {
    try {
      if (!unanswered.size) await launchHome()
    } catch (error) {
      if (error.code==='UNAUTHORIZED') throw error
      await refresh()
      report(error)
    } finally {
      launching=false
      if (token && snapshot) draw()
    }
  }
  if (unanswered.size) query().catch(report)
}
el('barBrand').onclick = el('manage').onclick = () => {
  el('appsMenu').hidePopover()
  history.replaceState(null,'','/apps')
  navigate('library')
  refresh().catch(report)
}
el('storageCheck').onclick = () => recheckStorage().catch(report)
el('storageDetails').onclick = e => openStorage(e.currentTarget)
el('runtime').onclick = () => openRuntimeDialog(el('runtime'))
el('runtimeDismiss').onclick = () => closeRuntimeDialog(true)
el('reload').onclick = () => connection.refresh().catch(report)
el('runtimeReconnect').onclick = () => connection.refresh().catch(report)
el('runtimeDialog').onclose = () => {
  el('runtime').setAttribute('aria-expanded','false')
  const trigger = runtimeTrigger
  runtimeTrigger = null
  if (!trigger) return
  const target = document.contains(trigger) && trigger.getClientRects().length ? trigger
    : el('runtime').getClientRects().length ? el('runtime') : el('toggleNav')
  try { target?.focus({preventScroll:true}) } catch {}
}
backdropClose(el('runtimeDialog'), () => closeRuntimeDialog(true))
el('reconnect').onclick = () => connection.refresh().catch(report)
el('first').onclick = el('add').onclick = () => choose()
el('bundled').onclick = el('firstBundled').onclick = async () => {
  if (busy) return
  try {
    if(snapshot?.home?.action==='prepare'){await launchHome();return}
    const available=await api('catalogue')
    if (!available.length) throw failure('UNAVAILABLE')
    expectedKey=null
    const select=row=>preview(new File([JSON.stringify(row.bundle)],row.name+' · 随附签名包'))
    if (available.length===1) await select(available[0])
    else modal('随附应用',available.map(row=>button(row.name,()=>select(row),'secondary')))
  } catch(e) { report(e) }
}
el('file').onchange = e => preview(e.target.files[0]).catch(report)
el('search').oninput = renderList
el('query').onclick = () => query().catch(report)
el('exportOld').onclick = () => exportData(null).catch(report)
el('dismiss').onclick = close
el('modal').oncancel = e => { if (busy) e.preventDefault() }
backdropClose(el('modal'), close)
function autoRefresh(changed=false) {
  if (!busy && snapshot && (!el('modal').open || detailView)) connection.refresh(changed).catch(report)
}
window.addEventListener('focus',() => autoRefresh())
window.addEventListener('online',() => { if (connection.unavailable) autoRefresh() })
async function reattachView(view) {
  if (!view || connection.ended) return
  try { window.focus() } catch { /* ignore */ }
  if (view.objectKind === 'tutorial') {
    settingsPage.open('help', {
      helpTopic: view.objectId || 'cover',
      helpGap: view.gap ?? null
    })
    return
  }
  await refresh()
  const app = snapshot?.applications.find(a => a.key === view.appKey && activeEntry(a))
  if (!app) return
  await openApp(app)
  if (['session', 'tools', 'review'].includes(view.objectKind)) {
    const page = homePage()
    if (page?.port) page.port.postMessage({ selection: { action: 'open', session: view.objectId } })
    else if (page) page.pendingSelection = { action: 'open', session: view.objectId }
  }
}
changes.onmessage = event => {
  if (connection.ended) return
  if (event.data?.type === 'reattach') { reattachView(event.data.view).catch(report); return }
  if (event.data?.type === 'storage') { storage.accept(event.data.snapshot);return }
  if (event.data==='preferences') { readPreferences();return }
  if (event.data==='rail') { readRail();return }
  if (event.data==='sessions') { homePage()?.port?.postMessage({selection:{action:'refresh'}});return }
  pollUsageBadges()
  autoRefresh(true)
}
start().catch(stopped)
