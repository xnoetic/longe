// S-1..S-9. The management shell never reads the contents of a user application on startup.
import { createLayout } from './workspace.js'
import { observeConnection } from './connection.js'
import { createSeason } from './season.js'
import { createTransitions } from './navigation.js'
import { sessionCommand, sessionNavigation } from './projects.js'
import { present, dismissAuthority, confirmGitHubWrite, explain as explainAuthority } from './authority.js'
import { createTerminals } from './terminal.js'
import { createRightPanel } from './rightpanel.js'
import { summarizeUsage } from './usage.js'
import { createSettingsPage } from './settings.js'
import { startDetachedWindow } from './detached.js'
import { SLOTS, isAllowedSandboxPanelSlot, currentDisplays, buildLayoutEntry, resolveFocusTarget, renderLeaveDialog, stopListedTask, applyWindowBounds } from './layout-recovery.js'
import { backdropClose, closePopup, commandMenu } from './controls.js'
import { LEVELS, RESUMED, brief, createStorage, explain, userActed } from './storage.js'
import { createWiring, relayWiring } from './wiring.js'
import { createWirings } from './wirings.js'
import { createAppWorkers } from './appworker.js'
import { createDeskband } from './deskband.js'
import { createSurfaceCopies } from './kept-ui.js'
import { agentMark, appMark } from './deskart.js'
import { mountM3Panels } from './m3-panels.js'
import { createRemoteController } from './remote.js'
import { createStandardRegistry, matchesReferenceOwner, parseReferenceUri } from './references.js'
const el = id => document.getElementById(id)
mountM3Panels({ api })
const credential = 'longe:session'
const pendingKey = 'longe:operation'
const changes = new BroadcastChannel('longe:app-changes')
const actionNames = { install:'安装', reinstall:'重新安装', upgrade:'升级', disable:'停用', enable:'启用',
  uninstall:'卸载', restore:'恢复', damage:'损坏检查', bootstrap:'安装', replace:'重装同一版本' }
const labels = { active:'已启用', disabled:'已停用', removed:'已卸载', fresh:'待安装', repair:'需修复', diagnostics:'只读' }
const scopes = { 'data.read':'读取自己的数据', 'data.write':'保存自己的数据',
  'sessions@1':'保存会话和草稿','agent@1':'运行 Agent 任务','materials@1':'读取选定材料',
  'documents@1':'修改项目文件与文档','models@1':'按确认范围连接模型' }
const phases = { probing:'正在试启动', draining:'正在停止', checking:'正在检查', applied:'已生效', failed:'未生效',
  voided:'已作废', reconciling:'待核对' }
const permissions = arr => arr.map(name => scopes[name] || name).join('、') || '无需数据权限'
// M4, R-11..R-25. Every word below comes from the host glossary (T-23..T-39) and 05-ui.
// T-24 / R-12. The six declarations, always named in this order.
const declarations = { patches:'配置补丁', replaces:'替换内置组件', assembly:'加载 DLL 插件',
  sensorPresets:'定时运行命令的传感器配方', blueprintTemplates:'蓝图模板', themes:'主题' }
// R-13, R-25. Why a startup re-check moved an application to repair (05-ui, 需修复的应用).
const repairReasons = { OUTDATED_MANIFEST:'清单写法过时', BAD_SIGNATURE:'签名不受信', UNSUPPORTED_PERMISSION:'试验接口已正式发布或取消' }
// T-28, T-29. How one dependency stands, and why another application stops this one (R-6 code table).
const situations = { present:'已启用', absent:'未安装', disabled:'已停用', repair:'需修复', pending:'待核对',
  version:'在用版本不在范围内', self:'不能依赖自己' }
const blockers = { enabled:'启用中', range:'不接受这个版本' }
// R-6. Refusals the page explains before any confirmation. Others keep their one sentence.
const explained = new Set(['UNSUPPORTED_DECLARATION','INCOMPATIBLE','DATA_VERSION_CHANGED','OUTDATED_MANIFEST',
  'DEPENDENCY_UNMET','DEPENDED_ON','DEPENDENCY_CYCLE','NETWORK_LOOPBACK_NOT_ALLOWED','NETWORK_RECONFIRM','ACCOUNT_RECONFIRM'])
// R-24. Packing decides only on the folder. These come from the install preview that follows it.
const previewOnly = new Set(['DEPENDENCY_UNMET','DEPENDED_ON','DEPENDENCY_CYCLE','VERSION_CONFLICT',
  'DATA_VERSION_CHANGED','PENDING'])
// T-14..T-16. A user's export is independent of the app's ability to read its data.
const canExport = state => state.data.readable && state.data.saved
// R-43. With a worker, the files it keeps count too.
const exportable = app => app.files || canExport(app.installation)
const nextId = () => crypto.randomUUID().replaceAll('-','')
let token, snapshot, errors = {}, filter = 'installed', current = 'library', active
// Explicit window lifecycle ('booting' | 'launching' | 'ready' | 'ended') and
// exclusive mutation phase ('idle' | 'packing' | 'previewing' | 'committing' | 'reconfirming' | 'wiring').
let windowPhase = 'booting', mutationPhase = 'idle'
const isBusy = () => mutationPhase !== 'idle'
// R-5, S-4/S-7, R-10. Single authoritative state per application key for pending operations:
// { requestId, local: boolean, status: 'idle' | 'checking' | 'delayed' | 'missing', command: { change, name } | null }
const pendingOps = new Map()
const unansweredId = key => { const op = pendingOps.get(key); return op?.local ? op.requestId : undefined }
const hasLocalPending = () => { for (const op of pendingOps.values()) if (op.local) return true; return false }
const isCheckingOp = (key, id) => { const op = pendingOps.get(key); return !!op && op.status === 'checking' && (id === undefined || op.requestId === id) }
const isDelayedOp = (key, id) => { const op = pendingOps.get(key); return !!op && op.status === 'delayed' && op.requestId === id }
// S-6/7. Hold each document in its original iframe. Reparenting it would reload unsaved work.
const pages = new Set()
const activeTrials = new Set()
let companion = null, sideRequest = 0, sidePulseTimer = 0
const isDetachedWindow = new URLSearchParams(location.search).has('view')
if (isDetachedWindow) el('layout').classList.add('detachedWindow')
let onUnauthorized = null
const workspace = createLayout(toggleSide,renderPages,saveLayout)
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
// R-6, R-18, R-21. The Host marks cross-application refusals on the offer before confirmation.
const refused = (app, action) => app.installation.actions.find(choice =>
  !choice.allowed && choice.action === action && explained.has(choice.code))

// `started`: the answer is a file. It is called when the file begins, and neither part has a time limit (R-43).
async function api(path, body, raw = false, started = null) {
  if (connection.ended) throw failure('UNAUTHORIZED')
  const headers = { 'X-Longe-Client':'ui' }
  if (token) headers.Authorization = 'Bearer ' + token
  const opts = { method:body === undefined ? 'GET' : 'POST', credentials:'omit',
    redirect:'error', headers, cache:'no-store',
    signal:started ? null : AbortSignal.timeout(['picker','pack/folder','preferences/instructions-folder'].includes(path) ? 120000 :
      // R-38. Trying a version may wait for the program in use to go and then for the new one to come up.
      ['usage','actions','worker/retry'].includes(path) ? 50000 :
      // M18. The other owner may take 10 minutes to confirm a pairing; stopping a listener waits for its connections.
      path === 'remote-bridge/pair' ? 660000 : path.startsWith('daemon/') ? 60000 :
      // Calendar R-8 & Shiye D-145. One busy query or Agent Suban typeset takes longer than 15 seconds.
      path === 'shiye/suban/typeset' ? 240000 : path === 'calendar/vibe/query' ? 180000 : path === 'calendar/vibe/status' ? 20000 : 15000) }
  if (body !== undefined) {
    headers['Content-Type'] = 'application/json'
    opts.body = raw ? body : JSON.stringify(body)
  }
  let response, value
  try {
    response = await fetch('/api/' + path, opts)
    if (started && response.ok) {
      started()
      value = await response.blob()
    } else value = await response.json()
  } catch {
    // A missing write reply says nothing about whether the write happened.
    // Probe the state separately, never repeat the application's call.
    if (snapshot && !connection.unavailable && ['call','service','authority'].includes(path))
      connection.refresh().catch(report)
    throw failure('OFFLINE')
  }
  if (connection.ended) throw failure('UNAUTHORIZED')
  if (!response.ok) {
    // R-6, M4 code table. `info` keeps the Host's itemized reason exactly as it was sent.
    const error = Object.assign(failure(value.code || 'UNAVAILABLE'),
      { confirmed: response.status < 500, status: response.status, detail: value.message || value.error?.message || '',
        info: value.detail })
    // App calls, preference reads and receipts do not all pass through report().
    if (error.code === 'UNAUTHORIZED') {
      if (onUnauthorized) onUnauthorized(error)
      else stopped(error)
    }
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
    const data = node('dd',value instanceof Node ? null : value,mono ? 'mono' : '')
    if (value instanceof Node) data.append(value)
    box.append(term,data)
  }
  return box
}
function more(label,items) {
  const d = node('details')
  d.append(node('summary',label),rows(items))
  return d
}
let noticeTimer = 0
function notice(text = '',bad = false) {
  el('note').textContent = text
  el('note').className = bad ? 'warning' : ''
  el('note').hidden = !text
  settingsPage?.setAppsNotice?.(text,bad)
  // R-46. What was added is already in view on the desk. These words leave after a few seconds.
  clearTimeout(noticeTimer)
  if (text && !bad && current !== 'library') noticeTimer = setTimeout(() => { if (el('note').textContent === text) notice() },5000)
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
  if (isDetachedWindow && onUnauthorized) { onUnauthorized(error); return }
  if (connection.ended) return
  windowPhase = 'ended'
  mutationPhase = 'idle'
  connection.end()
  storage.dispose()
  wirings.dispose()
  for (const cancelTrial of [...activeTrials]) cancelTrial(false)
  activeTrials.clear()
  clearInterval(usagePollTimer)
  usagePollTimer = 0
  usageActivated = false
  usageBadgeEpoch++
  wakeAdopt?.()
  transitions.clear()
  season.update(false,dark)
  token = null
  detailView = null
  expectedKey = null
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
function close() { if (!isBusy()) el('modal').close() }
function glyph(app) {
  const item = node('span',Array.from(app.name)[0], 'glyph c' + (parseInt(app.key.slice(0,2),16) % 6))
  item.setAttribute('aria-hidden','true')
  // T-106. An agent shell shows the mark of its agent, not an initial.
  const id = app.id || snapshot?.applications?.find(a => a.key === app.key)?.id || ''
  const agent = ['codex','claude','pi'].find(name => id === 'ai.longe.agent.'+name)
  if (agent) { item.replaceChildren(agentMark(agent));item.classList.add('ofAgent') }
  else {
    const art = appMark(id)
    if (art) { item.replaceChildren(art);item.classList.add('ofApp') }
  }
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
// R-44. Installs this window is running that nobody asked it for. There is nothing for the owner to reconcile.
const unasked = new Map()
const arriving = entry => !!entry.installation.pending && entry.installation.pending.requestId === unasked.get(entry.key)
function waiting(entry) {
  return !!unansweredId(entry.key) || !!entry.installation.pending && !arriving(entry)
}
function activeEntry(entry) {
  return entry.running && entry.installation.state === 'active' && !waiting(entry)
}
function outstanding() {
  // A renewed view can also see an unfinished operation started in another window.
  const requests = new Map()
  for (const [key, op] of pendingOps) {
    if (op.local) requests.set(key, op.requestId)
  }
  for (const app of snapshot.applications) {
    const request = app.installation.pending?.requestId
    if (request && !requests.has(app.key) && !arriving(app)) requests.set(app.key,request)
  }
  return requests
}
function renderPending() {
  if (connection.ended) return
  const requests = outstanding()
  el('pending').hidden = !requests.size
  const allChecking = requests.size > 0 && [...requests].every(([key,id]) => isCheckingOp(key, id))
  const retry = [...requests].some(([key,id]) => isDelayedOp(key, id))
  const unfound = [...requests].filter(([key]) => canReconfirm(key))
  // A first installation has no row yet; its re-confirmation lives in this banner.
  const rowless = unfound.find(([key]) => !snapshot.applications.some(a => a.key === key))
  el('reconfirm').hidden = !rowless
  el('reconfirm').disabled = isBusy()
  el('reconfirm').onclick = rowless ? () => reconfirm(rowless[0]).catch(report) : null
  el('query').disabled = isBusy() || allChecking
  el('query').textContent = allChecking ? '核对中' : '查询结果'
  // A first installation is not in the snapshot yet; this window kept the name it confirmed.
  const subject = snapshot.applications.find(a => requests.has(a.key))?.name ??
    [...requests.keys()].map(key => pendingOps.get(key)?.command?.name).find(Boolean)
  const summary = requests.size > 1 ? requests.size+' 个应用的操作结果待核对。'
    : subject ? '「'+subject+'」的操作结果待核对。' : '上次操作的结果待核对。'
  const hint = unfound.length ? (requests.size > 1 ? '部分操作未查到，可以重新确认。' : '未查到这次操作，可以重新确认。') :
    retry ? '暂未收到结果，请稍后再查。' : '无需重复操作。'
  el('unanswered').textContent = summary+hint
}
function canReconfirm(key) {
  const op = pendingOps.get(key)
  return !!op && op.local && op.status === 'missing' && !!op.command
}
function reconfirmButton(app) {
  const b = button('重新确认',() => { close(); return reconfirm(app.key) },'secondary')
  b.disabled = isBusy()
  return b
}
function checkButton(app,fromDetail = false) {
  const inProgress = isCheckingOp(app.key)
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
  if (!railTip || !btn || btn.hidden || btn.disabled || connection.ended || settingsPage?.openState ||
      document.querySelector('dialog[open]')) return
  clearTimeout(railTipTimer)
  const wasVisible = !railTip.hidden && railTipTarget !== null
  if (railTipTarget && railTipTarget !== btn && railTipTarget.getAttribute('aria-describedby') === railTip.id)
    railTipTarget.removeAttribute('aria-describedby')
  railTipTarget = btn
  if (immediate || wasVisible) renderRailTooltip(btn)
  else railTipTimer = setTimeout(() => {
    railTipTimer = 0
    if (railTipTarget !== btn || btn.hidden || btn.disabled || connection.ended ||
        settingsPage?.openState || document.querySelector('dialog[open]')) return hideRailTooltip()
    renderRailTooltip(btn)
  }, 90)
}
function setRailTooltipLabel(btn, tooltipText, ariaLabel = tooltipText) {
  if (!btn) return
  btn.dataset.tooltip = tooltipText
  btn.setAttribute('aria-label', ariaLabel)
  if (railTipTarget === btn && railTip && !railTip.hidden) renderRailTooltip(btn)
}
if (!isDetachedWindow) {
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
}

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
let preferences={revision:-1,showTutorial:false,themeMode:null,showLandscape:true,showSolarTermName:true,chatWidth:'standard',sendShortcut:'enter',terminalFontSize:13,userInstructionsDir:null,
  layoutNav:'left',layoutSide:'right',layoutNavWidth:null,layoutSideWidth:null,layoutSideHeight:330,layoutRail:true,layoutTabs:true,rightPanelWidth:0,
  deskStyle:'shore',deskOpen:true,deskHints:true,deskPassed:[],steward:'longe',
  repeatedCallThreshold:20,reasoningLoopMinSpan:4000,runawayArgsWindow:16384,streamIdleTimeoutSeconds:60,streamAbsoluteTimeoutMinutes:60}
// R-63. Paint immediately, but only a Host acknowledgement can replace this fallback.
let confirmedPreferences = preferences
// The host path of the user instructions folder stays in the trusted shell; sandboxed pages never get it (D-83).
// Neither do the marks of reminders the owner turned down (R-50), host window geometry (R-63),
// nor host runtime guard thresholds (D-108).
const sandboxPreferences=()=>{const {userInstructionsDir:_hostOnly,deskPassed:_marks,
  layoutNav:_ln,layoutSide:_ls,layoutNavWidth:_lnw,layoutSideWidth:_lsw,layoutSideHeight:_lsh,layoutRail:_lr,layoutTabs:_lt,rightPanelWidth:_rpw,
  repeatedCallThreshold:_g1,reasoningLoopMinSpan:_g2,runawayArgsWindow:_g3,streamIdleTimeoutSeconds:_g4,streamAbsoluteTimeoutMinutes:_g5,
  ...rest}=preferences;return rest}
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
    if (selection.action==='new') openApp(app,false,true,railKeys.held).catch(report)
    return
  }
  if (!page.sessions || page.expired || !page.port) return
  if (selection.action==='search') {
    page.searchTag=selection.tag
    page.matches=undefined
  } else if (active!==page || current!=='surface') {
    activate(page,false,railKeys.held)
  } else if (['open','new','compose','addProject','batch','org'].includes(selection.action) ||
      selection.action==='manage' && ['rename','projectName','ungroup','fork','restore'].includes(selection.verb)) {
    workspace.dismissDrawer(railKeys.held)
  }
  page.port.postMessage({selection})
},keep:value=>{
  railSync.queued=value
  if (railSync.phase==='idle') saveRail()
},keepGroups:collapsedGroups=>{
  railGroupsSync.queued={collapsedGroups}
  if (railGroupsSync.phase==='idle') saveRailGroups()
},onViewChange:()=>{
  settingsPage?.sync({reason:'rail'})
}})
// D-33. Writes go one at a time. When another window saved first, its view wins here too.
const railSync={phase:'idle',revision:-1,queued:null}
async function saveRail() {
  if (railSync.phase!=='idle') return
  railSync.phase='saving'
  try {
    while (railSync.queued && !connection.ended) {
      const value=railSync.queued
      railSync.queued=null
      try {
        if (railSync.revision<0) railSync.revision=(await api('rail')).revision
        railSync.revision=(await api('rail',{...value,revision:railSync.revision})).revision
        changes.postMessage('rail')
      } catch {
        railSync.queued=null
        await readRail()
      }
    }
  } finally {
    railSync.phase='idle'
  }
}
async function readRail() {
  try {
    const value=await api('rail')
    if (railSync.queued || value.revision<=railSync.revision) return
    railSync.revision=value.revision
    projectRail.view(value)
  } catch { /* The view stays in this window. Conversations remain reachable. */ }
}
// D-106 / D-16 / D-103. Additive collapse state for session groups (shell-rail-groups-v1.json).
const railGroupsSync={phase:'idle',revision:-1,queued:null}
async function saveRailGroups() {
  if (railGroupsSync.phase!=='idle') return
  railGroupsSync.phase='saving'
  try {
    while (railGroupsSync.queued && !connection.ended) {
      const value=railGroupsSync.queued
      railGroupsSync.queued=null
      try {
        if (railGroupsSync.revision<0) railGroupsSync.revision=(await api('rail/groups')).revision
        railGroupsSync.revision=(await api('rail/groups',{...value,revision:railGroupsSync.revision})).revision
        changes.postMessage('railGroups')
      } catch {
        railGroupsSync.queued=null
        await readRailGroups()
      }
    }
  } finally {
    railGroupsSync.phase='idle'
  }
}
async function readRailGroups() {
  try {
    const value=await api('rail/groups')
    if (railGroupsSync.queued || value.revision<=railGroupsSync.revision) return
    railGroupsSync.revision=value.revision
    projectRail.groupsView?.(value)
  } catch { /* Collapse state falls back to current window memory. */ }
}
// R-23, D-96. Is the rail worked from the keyboard right now? A press of the mouse says no, also when letters
// follow it. Focus that moves without one says yes, whether Tab or a screen reader moved it. The button that
// opens a folded rail belongs to it, because the keyboard waits there while the rail is out of sight.
const railKeys=(()=>{
  let mouse=false,clicking=false,held=false,at=null
  const inside=node=>el('rail').contains(node) || node===el('toggleNav')
  const place=node=>inside(node) ? node.dataset.ref || node : null
  document.addEventListener('pointerdown',({target})=>{
    mouse=true
    clicking=false
    held=false
    at=place(target?.closest?.('button,input'))
  },true)
  // The Host moves the focus itself while it answers a click, for example back from a menu.
  document.addEventListener('click',({detail})=>{
    clicking=detail>0
    if (clicking) queueMicrotask(()=>{ clicking=false })
  },true)
  document.addEventListener('keydown',()=>{ mouse=false;clicking=false },true)
  // Focus went into a page. The keys pressed there are not heard here, so only a new press counts as the mouse.
  const leftToFrame=()=>{
    if (document.activeElement?.tagName==='IFRAME') { mouse=held=false;at=null }
  }
  window.addEventListener('blur',()=>{
    leftToFrame()
    queueMicrotask(leftToFrame)
  })
  document.addEventListener('focusin',({target})=>{
    const next=place(target)
    // Drawing the rail again puts the focus back on the same button. Nobody moved it.
    if (next && next===at) return
    // A dialog that the mouse closed gives the focus back later, from outside the rail.
    held=!!next && !clicking && (!mouse || !!at)
    at=next
  })
  return {
    // A row can disappear while the keyboard is on it. The focus is then nowhere, which is not the same as free.
    get held() { return held && (document.activeElement===document.body || inside(document.activeElement)) }
  }
})()
// D-33. The same commands work from the rail and from the signed page. They only
// navigate: the page still checks its own draft, version and state before acting.
function findSessions() {
  if (!homePage()?.sessions || connection.unavailable) return
  if (!el('rail').getClientRects().length) el('toggleNav').click()
  projectRail.find()
}
if (!isDetachedWindow) {
  document.addEventListener('keydown',e=>{
    const name=sessionCommand(e),page=homePage()
    if (!name || e.defaultPrevented || active!==page || !page?.port || current!=='surface' || connection.unavailable ||
        settingsPage?.openState || document.querySelector('dialog[open],:popover-open')) return
    e.preventDefault()
    if (name==='search') return findSessions()
    workspace.dismissDrawer(railKeys.held)
    page.port.postMessage({selection:{action:'command',name}})
  })
}
function renderNavigation() {
  if (snapshot && !isDetachedWindow) {
    deskband.update()
    scheduleCalendarAlertRefresh()
  }
  const page=homePage()
  projectRail(page,!!homeApp() && !connection.unavailable,!!page && active===page)
}

// D-29, D-42, D-67. The Host owns a single, stable toolbar and unified appearance/layout preferences.
const root=el('layout')
const season=createSeason(root), transitions=createTransitions(root)
const systemDarkMedia=matchMedia('(prefers-color-scheme: dark)')
// R-63, T-77. Read the boot theme marker injected by the native shell (or <html data-boot-theme>)
// instead of localStorage so WKWebsiteDataStore.nonPersistent() avoids any dark-mode cold flash.
let themeMode='light'
{
  const boot=document.documentElement.dataset.bootTheme || globalThis.__LONGE_BOOT_THEME__
  if (['light','dark','system'].includes(boot)) themeMode=boot
}
const startupThemeMode = themeMode
const resolveDark=()=>themeMode==='dark' || (themeMode==='system' && systemDarkMedia.matches)
let dark=resolveDark()
function notifyShellTheme(mode) {
  try { window.dispatchEvent(new CustomEvent('longe:shell-theme',{detail:{themeMode:mode,dark:resolveDark()}})) } catch {}
}
function syncWorkbenchChrome(){
  const mode=dark?'dark':'light'
  const page=homePage()
  if (page?.port) {
    const chrome=rightPanel?.triggersVisible?76:0
    // D-142. In the side pane the workbench has no right sidebar beside it and shows its own trace drawer.
    const sidebar=page===active
    if (page.theme!==mode || page.chrome!==chrome || page.sidebar!==sidebar) {
      page.theme=mode
      page.chrome=chrome
      page.sidebar=sidebar
      page.port.postMessage({preferences:{chrome,theme:mode,sidebar}})
    }
  }
  // R-46. Application pages follow Longe's own light/dark theme, not the OS color scheme.
  for (const other of pages.values()) {
    if (other===page || !other.port || other.expired || other.theme===mode) continue
    other.theme=mode
    other.port.postMessage({preferences:{theme:mode}})
  }
}
let settingsSeen={}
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
  rightPanel.sync({isHome:home,usable:!!page,connected:!connection.unavailable,isDark:root.classList.contains('dark'),stopped:connection.ended,
    terminalAllowed:!!page && !page.expired && !connection.ended && !connection.unavailable})
  syncWorkbenchChrome()
  // D-106. This runs each time a task reports something, and Settings draws its open tab anew. Only what the tab depends
  // on is a reason to, or what is being typed there would be lost and a press would miss its button.
  const seen={page,themeMode,dark,ended:!!connection.ended,away:!!connection.unavailable}
  const same=Object.keys(seen).every(k=>seen[k]===settingsSeen[k])
  settingsSeen=seen
  settingsPage?.sync(same ? {} : {reason:'preferences'})
  if (snapshot && !isDetachedWindow) deskband.update()
}
function setThemeMode(mode){
  themeMode=['light','dark','system'].includes(mode)?mode:'light'
  dark=resolveDark()
  document.documentElement.dataset.bootTheme=themeMode
  notifyShellTheme(themeMode)
  syncChrome()
}
systemDarkMedia.addEventListener('change',()=>{ if (themeMode==='system') syncChrome() })

// D-43, D-67 / R-33. Trusted Host "用量与额度" entry at the bottom of #rail.
// Never probes /api/usage during cold boot; activates lazy 5-min polling only after user interaction.
let usageActivated = false, usagePollTimer = 0, usageBadgeEpoch = 0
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
    usageBadgeEpoch++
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
  const epoch = ++usageBadgeEpoch
  try {
    const snap = await callUsage({ operation: 'state' })
    if (epoch !== usageBadgeEpoch || !usageActivated || !usageLease()) return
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
let adopting=null, wakeAdopt=null
function adoptProject(page,session) {
  const known=()=>{
    const ctx=workbenchContext()
    return !ctx || ctx.page!==page || ctx.session!==session || ctx.bound && !!ctx.workspace
  }
  wakeAdopt?.()
  if (known()) { adopting=null; return }
  const wait=new Promise(resolve=>{
    let timer=0
    const finish=()=>{
      clearTimeout(timer)
      if (wakeAdopt===check) wakeAdopt=null
      resolve()
    }
    const check=()=>{ if (connection.ended || known()) finish() }
    wakeAdopt=check
    timer=setTimeout(finish,5000)
  }).finally(()=>{ if (adopting===wait) adopting=null })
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
        if (changed.detached) notice('已绑定新项目；会话已自动移出「'+(changed.detachedFromGroupName||'会话组')+'」，原有标签已保留。')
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
  panelAction(action) {
    if (action?.kind === 'openGeneralSettings') {
      settingsPage.open('general', { focusSetting: action.focusSetting || 'user-instructions-dir' })
      return
    }
    if (action?.kind === 'goMessage' && action.focus !== false) {
      homePage()?.pane?.querySelector('iframe')?.focus({ preventScroll: true })
    }
    homePage()?.port?.postMessage({selection:{action:'panelAction',...action}})
  },
  notice,
  mainWidth:workspace.mainWidth, exitSide,
  onLayoutChange() { syncWorkbenchChrome() },
  onPersistWidth(next) { saveLayout({rightPanelWidth:next}) }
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
    terminalFontSize:Number.isInteger(value.terminalFontSize)?value.terminalFontSize:13,
    userInstructionsDir:typeof value.userInstructionsDir==='string'&&value.userInstructionsDir?value.userInstructionsDir:null,
    deskStyle:value.deskStyle || 'shore',
    deskOpen:value.deskOpen!==false,
    deskHints:value.deskHints!==false,
    deskPassed:Array.isArray(value.deskPassed)?value.deskPassed:[],
    steward:value.steward || 'longe',
    layoutNav:value.layoutNav==='right'?'right':'left',
    layoutSide:value.layoutSide==='left'?'left':'right',
    layoutNavWidth:Number.isInteger(value.layoutNavWidth)?value.layoutNavWidth:null,
    layoutSideWidth:Number.isInteger(value.layoutSideWidth)?value.layoutSideWidth:null,
    layoutSideHeight:Number.isInteger(value.layoutSideHeight)?value.layoutSideHeight:330,
    layoutRail:value.layoutRail!==false,
    layoutTabs:value.layoutTabs!==false,
    rightPanelWidth:Number.isInteger(value.rightPanelWidth)?value.rightPanelWidth:0,
    repeatedCallThreshold:Number.isInteger(value.repeatedCallThreshold)?Math.max(20,value.repeatedCallThreshold):20,
    reasoningLoopMinSpan:Number.isInteger(value.reasoningLoopMinSpan)?Math.max(4000,value.reasoningLoopMinSpan):4000,
    runawayArgsWindow:Number.isInteger(value.runawayArgsWindow)?Math.max(16384,value.runawayArgsWindow):16384,
    streamIdleTimeoutSeconds:Number.isInteger(value.streamIdleTimeoutSeconds)?value.streamIdleTimeoutSeconds:60,
    streamAbsoluteTimeoutMinutes:Number.isInteger(value.streamAbsoluteTimeoutMinutes)?value.streamAbsoluteTimeoutMinutes:60
  }
  workspace.applyPreferences(preferences)
  rightPanel.setWidth(preferences.rightPanelWidth)
  const chosenTheme = preferences.themeMode || (isDetachedWindow ? themeMode : startupThemeMode)
  if (chosenTheme !== themeMode) setThemeMode(chosenTheme)
  season.setVisible(preferences.showLandscape)
  season.setAlmanacVisible(preferences.showSolarTermName)
  if (!isDetachedWindow) deskband.apply(preferences)
  terminals.setFontSize(preferences.terminalFontSize)
  document.documentElement.dataset.tutorial=String(preferences.showTutorial)
  window.dispatchEvent(new CustomEvent('longe:preferences',{detail:preferences}))
  const page=homePage()
  if (page) {
    // Keep host filesystem path strictly on the trusted Host surface.
    page.port?.postMessage({preferences:sandboxPreferences()})
  }
  settingsPage?.sync({reason:'preferences'})
}
function confirmPreferences(value) {
  if (value.revision >= confirmedPreferences.revision) confirmedPreferences = value
}
async function readPreferences() {
  try {
    confirmPreferences(await api('preferences'))
    // A newer revision read from another window is evidence for recovery,
    // never authority to submit an older pending edit with that revision.
    if (!pendingPrefWrites) applyPreferences(confirmedPreferences)
  } catch { /* A failed read cannot erase the last confirmed layout. */ }
}
const layoutWarning = '布局保存未确认，请核对后重试。'
function saveLayout(patch) {
  savePreferences(patch).then(() => {
    if (el('note').textContent === layoutWarning) notice()
  }, () => {
    if (!connection.ended) notice(layoutWarning, true)
  })
}
function optimisticPreferences(patch) {
  const next = { ...preferences, ...patch, revision: preferences.revision }
  if (patch.clearLayoutNavWidth) next.layoutNavWidth = null
  if (patch.clearLayoutSideWidth) next.layoutSideWidth = null
  if (patch.deskPass && !preferences.deskPassed.includes(patch.deskPass))
    next.deskPassed = [...preferences.deskPassed.slice(-59), patch.deskPass]
  applyPreferences(next)
}
// R-22, R-24, R-61. The Host checks the current profile. Its first local package creates a key.
let packing = { available:false, fingerprint:null }
let loopbackAllowlist = { origins:[] }
let accountsState = { readable:true, vaultAvailable:true, revision:0, groups:[], pendingLogins:[] }
function notifyPagesAccountChanged(broadcast = true) {
  for (const p of pages) {
    if (!p.expired) p.port?.postMessage({ accountChanged: true })
  }
  if (broadcast) changes.postMessage('accounts')
}
async function readAccounts() {
  try {
    const view = await api('accounts')
    if (view && Array.isArray(view.groups)) {
      accountsState = view
      settingsPage?.sync({ reason:'accounts' })
    }
  } catch (error) { if (error.code === 'UNAUTHORIZED') throw error }
  return accountsState
}
async function previewAccountConsent(appKey, slotId, chooseAccount = false) {
  return api('accounts/consent-preview', { appKey, slotId, chooseAccount })
}
async function connectAccount(appKey, slotId, chooseAccount = false, savedAccountId = null) {
  const res = await api('accounts/connect', { appKey, slotId, chooseAccount, savedAccountId })
  await readAccounts()
  if (res.phase === 'completed') notifyPagesAccountChanged()
  return res
}
async function pollAccountLogin(loginId) {
  return api('accounts/login/' + encodeURIComponent(loginId))
}
async function cancelAccountLogin(loginId) {
  const res = await api('accounts/login/' + encodeURIComponent(loginId) + '/cancel', {})
  await readAccounts()
  return res
}
async function openAccountLoginBrowser(loginId) {
  return api('accounts/login/' + encodeURIComponent(loginId) + '/open-browser', {})
}
async function revokeAppAccount(appKey, slotId) {
  const view = await api('accounts/revoke-app', { appKey, slotId })
  if (view && Array.isArray(view.groups)) accountsState = view
  notifyPagesAccountChanged()
  settingsPage?.sync({ reason:'accounts' })
  return accountsState
}
async function signOutAccount(issuer, clientId, accountId = null) {
  const res = await api('accounts/sign-out', { issuer, clientId, accountId })
  await readAccounts()
  notifyPagesAccountChanged()
  return res
}
async function getGitHubDraftCount(issuer, clientId, accountId = null) {
  try {
    return await api('accounts/github/draft-count', { issuer, clientId, accountId })
  } catch {
    return { draftCount: 0 }
  }
}
// R-77, A-122. Neither an older query nor a late reply from this window can undo a newer list.
let loopbackRevision = 0
async function readLoopback() {
  const revision = ++loopbackRevision
  try {
    const view = await api('network/loopback')
    if (revision === loopbackRevision && Array.isArray(view?.origins)) loopbackAllowlist = view
  } catch (error) { if (error.code === 'UNAUTHORIZED') throw error }
}
async function setLoopbackOrigin(origin, allowed) {
  const before = loopbackRevision
  const view = await api('network/loopback', { origin, allowed })
  changes.postMessage('loopback')
  if (before !== loopbackRevision) {
    // A second window changed the list while the write was pending. Ask for the final order.
    await readLoopback()
  } else {
    ++loopbackRevision
    if (Array.isArray(view?.origins)) loopbackAllowlist = view
  }
  settingsPage.sync({ reason:'state' })
  return loopbackAllowlist
}
async function readPacking() {
  try {
    const view = await api('pack')
    if (typeof view?.available === 'boolean') packing = view
  } catch (error) { if (error.code === 'UNAUTHORIZED') throw error }
}
let remoteSettingsRef = null
const remote = createRemoteController({
  api, modal, close, notice, report,
  onState: () => {
    if (remoteSettingsRef?.openState && remoteSettingsRef.activeTab === 'apps') {
      remoteSettingsRef.sync({ reason: 'state' })
    }
  },
  onChange: () => changes.postMessage('remote'),
  lendSession: give => { if (token && !connection.ended) give(token) }
})
// Keep a single entry point next to the install actions, in the empty state or the list.
function renderPacking() {
  const pack = el('pack')
  const actions = el('empty').hidden ? el('addActions') : el('empty').querySelector('.bundleActions')
  if (pack.parentNode !== actions) actions.prepend(pack)
  pack.hidden = !packing.available || snapshot?.view === 'diagnostics'
  pack.disabled = isBusy() || storage.paused
  const settingsPack = el('settingsPack')
  if (settingsPack) settingsPack.disabled = pack.disabled
}
// S-23, R-24. The system's own folder dialog, then the Host decides and signs with the local key.
// A refusal lists every reason and signs nothing; a packed folder goes straight to the review.
async function packFolder() {
  if (isBusy() || !packing.available || connection.ended) return
  if (storage.paused) return report(failure('STORAGE_PAUSED'))
  mutationPhase = 'packing'
  notice()
  renderPacking()
  let folder = '', packed = null, refusal = null
  try {
    folder = (await api('pack/folder',{})).folder || ''
    if (folder) packed = await api('pack',{ folder })
  } catch (e) {
    if (e.code === 'UNAUTHORIZED') throw e
    refusal = e
  } finally {
    if (mutationPhase === 'packing') mutationPhase = 'idle'
    renderPacking()
  }
  if (connection.ended) return
  if (!refusal && !packed) return
  // Even when a dependency blocks installation, a successful signing may have created the key.
  if (!packing.fingerprint && !packed) await readPacking()
  if (connection.ended) return
  if (refusal) {
    // A folder that passed and was signed can still be refused by the install preview that follows.
    // That is the refusal a chosen file would get (R-16..R-21), not a packing one.
    const later = previewOnly.has(refusal.code)
    return modal(later ? '无法添加应用' : '无法打包',explanation(refusal.code,refusal.info,
      { context:later ? 'preview' : 'pack',subject:{ fingerprint:packing.fingerprint } }),
    [button('取消',close,'secondary'),button('重新选择',() => { close(); return packFolder() },'primary')])
  }
  if (outstanding().has(packed.preview.key)) return report(failure('PENDING'))
  expectedKey = null
  showReview(packed.preview,packed.package,folder.split(/[\\/]/).filter(Boolean).pop() || folder)
}
el('pack').onclick = () => packFolder().catch(report)
// Workbench R-51. The owner's word goes to the desk of agents first and covers one new conversation. The page of the
// workbench can ask for that conversation, but it cannot give the word.
async function deliverSelection(page,selection) {
  try {
    if (selection.action === 'new' && selection.agent && !['longe','liupei'].includes(selection.agent)) {
      const { key,generation,token } = page.lease
      await api('authority',{ key,generation,token,operation:'nod',input:{ agent:selection.agent } })
    }
    page.port?.postMessage({ selection })
  } catch (e) { report(e) }
}
// R-46. The desk only starts what this page already does: open, review an installation, save a preference.
async function openAgent(agent,text) {
  const selection = agent || text ? { action:'new',agent,text } : { action:'compose' }
  if (!homePage()) {
    const app = homeApp()
    if (app) await openApp(app)
    else if (snapshot?.home?.action === 'prepare') await launchHome()
    else { const held = snapshot?.applications.find(a => a.key === snapshot.home?.key);if (held) return detail(held) }
  } else activate(homePage())
  const page = homePage()
  if (page?.port) await deliverSelection(page,selection)
  else if (page) page.pendingSelection = selection
}
// R-104. The board receives only a refresh hint, never the conversation or the copied data.
function refreshSurfaceBoard(detail) {
  for (const page of pages) {
    if (page.expired || !snapshot?.bundled?.some(item=>item.key===page.key) ||
        !snapshot.applications.some(app=>app.key===page.key && app.id==='ai.longe.baiban')) continue
    page.port?.postMessage({surfaceDelivered:detail})
  }
}
const surfaceCopies=createSurfaceCopies({api,node,button,modal,close,notice,report,theme:()=>dark,
  delivered:detail=>{refreshSurfaceBoard(detail);changes.postMessage({surfaceDelivered:detail})},
  review(preview,bundle,source,note){
    if (outstanding().has(preview.key)) { close(); return report(failure('PENDING')) }
    expectedKey = null
    showReview(preview,bundle,source,note)
  },
  openApp(key){
    const live = snapshot?.applications.find(a => a.key === key)
    if (live) activeEntry(live) ? openApp(live).catch(report) : detail(live)
  }})
changes.addEventListener('message',({data})=>{if(data?.surfaceDelivered)refreshSurfaceBoard(data.surfaceDelivered)})
const deskband = createDeskband({
  openKept:surfaceCopies.list,
  root:el('layout'), api, node, button, icon, modal, close, report, glyph,
  menu:(trigger,rows,align='end') => commandMenu(trigger,rows,align),
  snapshot:() => snapshot, ended:() => connection.ended, homePage,
  save:savePreferences, told:text => notice(text),
  // 磁贴画好以后应用可能已经升级，打开前按现在的记录来。
  openApp(app,side) {
    const live = snapshot?.applications.find(a => a.key === app.key)
    if (live) activeEntry(live) ? openApp(live,side).catch(report) : detail(live)
  },
  detail(app) { const live = snapshot?.applications.find(a => a.key === app.key);if (live) detail(live) },
  openAgent:(agent,text) => openAgent(agent,text).catch(report),
  openSession:session => {
    const page = homePage()
    if (!page) return
    activate(page)
    page.port?.postMessage({ selection:{ action:'open',session } })
  },
  choose:() => choose(null), pack:() => packFolder().catch(report), packable:() => packing.available && !storage.paused,
  networkList,
  // 应用管理里已经是完整的一份，案头让开，同一屏不列两遍。
  managing:() => current === 'library',
  showing:app => active?.key === app.key && !active.expired ? 'main' :
    workspace.side && companion?.key === app.key && !companion.expired ? 'side' : '',
  review(preview,bundle,source) {
    if (outstanding().has(preview.key)) return report(failure('PENDING'))
    expectedKey = null
    showReview(preview,bundle,source)
  }
})
// S-52 / A-97. Sandboxed app iframes do not bubble pointer events to the Host document, so native
// popover="auto" light-dismiss cannot observe clicks inside the active or side pane on its own.
function dismissPopoversOnFramePress() {
  if (settingsPage?.openState || document.querySelector('dialog[open]')) return
  closePopup(false)
  rightPanel.closeMenus?.()
  if (!isDetachedWindow) deskband.dismissPanel(false)
  for (const menu of document.querySelectorAll(':popover-open')) {
    try { menu.hidePopover() } catch {}
  }
}
if (!isDetachedWindow) {
  const dismissIfFocusedFrame = () => {
    if (document.activeElement?.tagName === 'IFRAME') dismissPopoversOnFramePress()
  }
  window.addEventListener('blur', () => {
    dismissIfFocusedFrame()
    queueMicrotask(dismissIfFocusedFrame)
  })
}
// 应用管理和案头用同一个「添加应用」。
function addApplication() {
  if (isBusy() || connection.ended) return
  if (storage.paused) return report(failure('STORAGE_PAUSED'))
  deskband.addApp().catch(report)
}
let prefQueue = Promise.resolve()
let pendingPrefWrites = 0
let prefFailure = null
function savePreferences(patch) {
  pendingPrefWrites++
  if (preferences.revision >= 0 && !prefFailure) optimisticPreferences(patch)
  const run = async () => {
    try {
      if (prefFailure) throw prefFailure
      if (preferences.revision < 0) {
        confirmPreferences(await api('preferences'))
        applyPreferences(confirmedPreferences)
        optimisticPreferences(patch)
      }
      const next = await api('preferences', {...patch, revision: preferences.revision})
      confirmPreferences(next)
      // Only this queue's own receipt may advance the next edit's base.
      preferences = {...preferences, revision: next.revision}
      changes.postMessage('preferences')
      return next
    } catch (error) {
      if (!prefFailure) {
        prefFailure = error
        await readPreferences()
      }
      throw error
    } finally {
      if (--pendingPrefWrites === 0) {
        prefFailure = null
        applyPreferences(confirmedPreferences)
      }
    }
  }
  const result = prefQueue.then(run, run)
  prefQueue = result.catch(() => {})
  return result
}

// R-31, R-36. Application pages here that open or want interfaces share one connection.
const wiring = createWiring({ session: () => token, ended: () => connection.ended || !token, changed: () => { if (!isDetachedWindow) wirings.soon() } })
// M5 #135, R-90..R-93. Cached read-only ownership snapshot of the three workbench modules.
let workbenchModules = { available: false, moduleEpoch: 0, modules: [] }
async function refreshWorkbenchModules() {
  if (isDetachedWindow || connection.ended) return workbenchModules
  if (!homeApp()) {
    if (workbenchModules.available || workbenchModules.modules.length) {
      workbenchModules = { available: false, moduleEpoch: 0, modules: [] }
      settingsPage?.sync({ reason: 'state' })
    }
    return workbenchModules
  }
  try {
    const next = await api('workbench/modules')
    if (homeApp() && next?.moduleEpoch >= workbenchModules.moduleEpoch && Array.isArray(next.modules)) workbenchModules = next
  } catch (error) {
    if (error.code === 'UNAUTHORIZED') throw error
  }
  settingsPage?.sync({ reason: 'state' })
  return workbenchModules
}

// S-28 to S-38. The owner's side: what is wired, why it does not work now, and every decision about it.
const wirings = createWirings({ api, node, button, icon, rows, modal, close, notice, report, message, permissions,
  publisherOf: fingerprint => publisherOf(fingerprint),
  find: key => snapshot?.applications.find(app => app.key === key),
  openApp: app => activeEntry(app) ? openApp(app) : detail(app), detail: app => detail(app),
  isBusy, isPaused: () => storage.paused, isUnavailable: () => connection.unavailable,
  isEnded: () => connection.ended,
  isFree: () => !connection.ended && !el('modal').open && !isBusy(),
  announce: () => { changes.postMessage('changed'); notifyWiringChanged() },
  onChange() {
    if (current === 'library' && !connection.ended && snapshot) renderWirings()
    refreshWorkbenchModules().catch(() => {})
    settingsPage?.sync({reason:'state'})
  },
  async exclusive(work) {
    mutationPhase = 'wiring'
    const held = [...el('modal').querySelectorAll('button')].filter(b => !b.disabled)
    held.forEach(b => { b.disabled = true })
    try { return await work() }
    finally {
      if (mutationPhase === 'wiring') mutationPhase = 'idle'
      held.forEach(b => { b.disabled = false })
    }
  }
})
// The list is replaced as a whole. The control the person was on comes back by its wiring and its word.
function renderWirings() {
  const box = el('wirings'), held = box.contains(document.activeElement) ? document.activeElement : null
  const row = held?.closest('[data-row]')?.dataset.row, word = held?.dataset.wire
  const content = wirings.content()
  box.hidden = !content.length
  el('wiringList').replaceChildren(...content)
  if (!held || box.hidden) return
  const line = [...box.querySelectorAll('[data-row]')].find(item => item.dataset.row === row)
  ;([...(line?.querySelectorAll('[data-wire]') ?? [])].find(b => b.dataset.wire === word) ??
    line?.querySelector('[data-wire]') ?? el('wiringTitle')).focus({ preventScroll:true })
}
// R-38 to R-43. An application's background program: how it stands, one more try, and its files.
const appWorkers = createAppWorkers({ api, node, button, icon, notice, report, message, save, refresh,
  announce: () => { changes.postMessage('changed'); notifyWiringChanged() }, isEnded: () => connection.ended, isUnavailable: () => connection.unavailable,
  opened: key => detailView?.key === key && el('modal').open, redraw: () => refreshDetail() })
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
const openStorage = (trigger, autoScanStorage = false) =>
  settingsPage.open('about', { trigger, focusSetting: autoScanStorage ? 'storage-cleanup' : 'storage', autoScanStorage })
if (!isDetachedWindow) {
  storage.subscribe((next,{resumed,changed}) => {
    homePage()?.port?.postMessage({storage:brief(next)})
    renderStorage()
    settingsPage.sync({reason:'storage',resumed})
    if (resumed && !active && !settingsPage.openState) notice(RESUMED)
    // The actions on offer come from the Host, so ask it again once they may have changed.
    if (changed && snapshot) refresh().catch(report)
  })
}

// D-67. Full-screen Cindy-inspired Settings page in the trusted Host document.
const settingsPage=createSettingsPage({
  getCommandEnvironment:()=>api('command-environment'),
  isEnded:()=>connection.ended,
  isUnavailable:()=>connection.unavailable,
  getSnapshot:()=>snapshot,
  getPreferences:()=>({...preferences,themeMode}),
  optimisticPreferences,
  savePreferences,
  reloadPreferences:readPreferences,
  pickInstructionsFolder:()=>api('preferences/instructions-folder',{}),
  setThemeMode,
  setShowLandscape:next=>season.setVisible(next),
  setShowSolarTermName:next=>season.setAlmanacVisible(next),
  deskStylePicker:()=>deskband.stylePicker(),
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
  getOrganizationState:()=>{
    const page=homePage()
    return page?.org ? {...page.org,sessions:page.sessions||[]} : null
  },
  getOrganizationBridge:()=>{
    const page=homePage()
    if (!page?.lease || page.expired || connection.ended || connection.unavailable) return null
    const { key, generation, token: leaseToken }=page.lease
    return {
      call:input=>api('service',{key,generation,token:leaseToken,operation:'organization',input}),
      list:()=>api('service',{key,generation,token:leaseToken,operation:'list',input:{}})
    }
  },
  onOrganizationChanged:()=>{
    homePage()?.port?.postMessage({selection:{action:'refresh'}})
    changes.postMessage('sessions')
  },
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
  getAgentAccess:days=>api('agent-access?days='+encodeURIComponent(String(days || 30))),
  setAgentAccessMode:body=>api('agent-access/mode',body),
  setAgentContainerAccess:body=>api('agent-access/container',body),
  turnOffUnusedAgentAccess:body=>api('agent-access/turn-off-unused',body),
  onAgentAccessChanged:()=>{
    notifyAgentAccessChanged()
    changes.postMessage('agentAccess')
    homePage()?.port?.postMessage({selection:{action:'refresh'}})
    changes.postMessage('sessions')
    refresh().catch(report)
  },
  getWorkbenchModule:kind=>workbenchModules.modules?.find(m=>m.kind===kind) || null,
  openAppByKey:key=>{
    const app=snapshot?.applications?.find(a=>a.key===key)
    if (app) return openApp(app).catch(report)
  },
  openModuleView:async ({kind,providerKey,hostAppKey,consentSerial})=>{
    const openedView=await api('views',{appKey:providerKey,objectKind:'module',objectId:kind,hostAppKey,consentSerial})
    const viewId=openedView.view.viewId
    try {
      await api('views/'+encodeURIComponent(viewId)+'/attach',{})
      const page=await api('open/'+encodeURIComponent(providerKey))
      return { viewId, html:moduleDocument(page.html), version:page.version }
    } catch (error) {
      await api('views/'+encodeURIComponent(viewId)+'/close',{reason:'window_closed'}).catch(()=>{})
      throw error
    }
  },
  closeModuleView:viewId=>{
    if (viewId && !connection.ended) api('views/'+encodeURIComponent(viewId)+'/close',{reason:'window_closed'}).catch(()=>{})
  },
  activateUsagePolling:()=>{
    usageActivated=true
    if (!usagePollTimer) usagePollTimer=setInterval(pollUsageBadges,60000)
  },
  onUsageSummary:snap=>{ usageBadgeEpoch++; paintUsageBadges(summarizeUsage(snap)) },
  getTerminalBridge:()=>terminals,
  getStorage:()=>storage.current,
  recheckStorage:()=>storage.recheck(),
  getStorageOverview:()=>api('storage/overview'),
  scanStorage:(input={})=>api('storage/scan',input),
  cleanStorage:async input=>{
    const res=await api('storage/clean',input)
    if (res?.storage) storage.accept(res.storage,true)
    return res
  },
  auditStorage:()=>api('storage/audit',{}),
  getRearviewSummary:()=>api('rearview/summary'),
  getRearviewFreeze:()=>api('rearview/freeze'),
  async resolveTrail(uri) {
    const current=workbenchContext()
    if (!current?.session || current.readOnly) return null
    const {page,lease,session}=current
    const card=await api('references/resolve',{key:page.key,generation:page.generation,token:lease.token,session,uri})
    const now=workbenchContext()
    if (now?.lease!==lease || now.session!==session || now.page!==page || now.readOnly) return null
    return card
  },
  hasPendingApps:()=>!!snapshot && outstanding().size>0,
  glyph,
  isWaiting:waiting,
  isActiveEntry:activeEntry,
  offeredAction:offered,
  // M4. The same dependency hints, refusals and packing as the main 应用管理 (R-13..R-24).
  refusedAction:refused,
  explainAppOffer:(app,offer)=>explainOffer(app,offer),
  wiringContent:options=>wirings.content(options),
  appMarks:app=>marks(app),
  canExportApp:app=>exportable(app),
  packable:()=>packing.available,
  loopbackState:()=>loopbackAllowlist,
  setLoopbackOrigin:(origin,allowed)=>setLoopbackOrigin(origin,allowed),
  accountsState:()=>accountsState,
  readAccounts,
  previewAccountConsent,
  connectAccount,
  pollAccountLogin,
  cancelAccountLogin,
  openAccountLoginBrowser,
  revokeAppAccount,
  signOutAccount,
  getGitHubDraftCount,
  notifyPagesAccountChanged,
  modal,
  closeModal:close,
  message,
  remoteState:()=>remote.getState(),
  remoteSection:args=>remote.renderSection(args),
  isBusy:()=>isBusy(),
  packFolder:()=>packFolder().catch(report),
  pendingActionButton:app=>canReconfirm(app.key)?reconfirmButton(app):checkButton(app),
  openApp:app=>openApp(app).catch(report),
  confirmAppAction:(app,offer)=>confirmAction(app,offer),
  showAppDetail:app=>detail(app),
  exportApp:app=>exportData(app).catch(report),
  choosePackage:key=>key ? choose(key) : addApplication(),
  canInstallBundled:()=>{
    const prepared=snapshot?.home?.action==='prepare'
    const installed=snapshot?.applications?.find(a=>a.key===snapshot.home?.key)?.installation.state
    return !installed || installed==='removed' || prepared || !!bundledOffers().length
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
    if (open) {
      hideRailTooltip()
      if (tab !== 'help') refreshWorkbenchModules().catch(()=>{})
    }
    el('openSettings').setAttribute('aria-expanded',String(open && tab!=='appearance' && tab!=='usage'))
    el('arrange').setAttribute('aria-expanded',String(open && tab==='appearance'))
    el('openUsage').setAttribute('aria-expanded',String(open && tab==='usage'))
  }
})
remoteSettingsRef = settingsPage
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
    for (const id of ['desk','barBrand','runtime','arrange','note','pending','warning','openUsage','openSettings']) el(id).hidden = true
    pageTitle(active ? pageName(active) : '已打开的页面')
    renderConnection()
    renderStorage()
    renderPages()
    return
  }
  if (windowPhase === 'launching') return
  const desk=el('desk')
  const changed=deskView!==current
  if (changed && deskView && deskView!=='surface') scrollPositions.set(deskView,desk.scrollTop)
  deskView=current
  el('gate').hidden = true
  el('layout').hidden = false
  const apps = snapshot.applications
  const isList = current === 'library'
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
  const lockTriggers = storage.paused || (isBusy() && mutationPhase !== 'previewing')
  el('firstBundled').disabled = el('bundled').disabled = lockTriggers
  const prepared=snapshot.home?.action==='prepare'
  for(const control of [el('firstBundled'),el('bundled')]){
    control.hidden=!prepared && !bundledOffers().length
    control.textContent=prepared?'打开工作台':'随附应用'
  }
  el('empty').querySelector('h2').textContent=prepared?'Agent 工作台随 Longe 提供':'还没有安装应用'
  el('empty').querySelector('p').textContent=prepared?'可以直接打开工作台，也可以添加本机签名包。':'选择本机签名包，核对发布者和权限。'
  el('first').disabled = el('add').disabled = lockTriggers
  el('empty').hidden = !empty
  renderPacking()
  el('previous').hidden = !snapshot.previousContent
  el('filters').hidden = !apps.length
  const archives=snapshot.histories || []
  el('retained').hidden=!archives.length
  if (archives.length) el('retained').replaceChildren(...archives.map(a=>
    button('导出旧版'+a.name+'会话 · '+a.key.slice(0,6),()=>exportData({...a,id:'Longe'},true),'secondary')))
  el('tools').hidden = el('filters').hidden && el('add').hidden
  renderPending()
  pageTitle(isList ? '应用管理' : active.name)
  if (isList) { renderList(); renderWirings() }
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
  const hideFind = apps.length < 5
  if (hideFind && !el('find').hidden) el('search').value = ''
  el('find').hidden = hideFind
  const term = hideFind ? '' : el('search').value.trim().toLowerCase()
  const list = apps.filter(app => (app.installation.state === 'removed') === (filter === 'removed') &&
    (app.id+' '+app.name).toLowerCase().includes(term))
  el('list').replaceChildren(...list.map(app => {
    const row = node('article',null,'row'), state = app.installation
    row.dataset.key = app.key
    const title = node('div',null,'meta')
    const caption = state.state === 'removed' ?
      (!state.data.readable ? '无法读取已保存的内容' : exportable(app) ? '已保存的内容仍在本机' : '尚无内容') :
      [state.publisher,state.version].filter(Boolean).join(' · ')
    // The heading stays the bare name; marks sit beside it (T-32, T-37).
    const name = node('div',null,'nameLine')
    name.append(node('h3',app.name),...marks(app))
    title.append(name,node('p',caption))
    const status = waiting(app) ? '待核对' : connection.unavailable ? '待刷新' : app.problem ? '启动失败' :
      activeEntry(app) ? '运行中' : labels[state.state]
    row.append(glyph(app),title,node('span',status,'status ' + (connection.unavailable ? '' : activeEntry(app) ? 'running' :
      state.diagnostic || app.problem ? 'bad' : '')))
    let primary
    if (waiting(app)) primary = canReconfirm(app.key) ? reconfirmButton(app) : checkButton(app)
    else if (activeEntry(app)) primary = button('打开',() => openApp(app),'secondary')
    else if (offered(app,'enable')) primary = button('启用',() => confirmAction(app,offered(app,'enable')),'secondary')
    // R-13, R-17. Enabling is refused before any confirmation; the button says why instead.
    else if (refused(app,'enable')) primary = button('启用',() => explainOffer(app,refused(app,'enable')),'secondary')
    else if (state.state === 'removed') {
      primary = button('重装',() => choose(app.key),'secondary')
      primary.disabled = storage.paused
    }
    else primary = button('查看',() => detail(app),'secondary')
    const menu = button(null,() => detail(app),'icon')
    menu.append(icon('more'))
    menu.setAttribute('aria-label','管理' + app.name)
    // S-3. Let the owner take a copy even if the publisher is no longer available.
    if (state.state === 'removed' && exportable(app)) {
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
  if (app?.files && !history) return appWorkers.exportFiles(app)
  const {text} = await api(history ? 'history/'+app.key : app ? 'export/'+app.key : 'previous')
  save(new Blob([text],{type:'text/plain;charset=utf-8'}),(app?.id || 'Longe-本地草稿') + (history ? '-会话.jsonl' : '.txt'))
}
function save(blob,name) {
  const url = URL.createObjectURL(blob)
  const a = node('a')
  a.href = url
  a.download = name
  a.click()
  setTimeout(() => URL.revokeObjectURL(url),2000)
}
// S-3, S-4. Only a read-only detail follows cross-window changes. A confirmation
// keeps the revision the person actually reviewed and may be rejected as stale.
function detailRevision(app) {
  const op = pendingOps.get(app.key)
  return JSON.stringify([app,connection.unavailable,op?.requestId,op?.local,op?.status,
    snapshot.view,appWorkers.revision(app)])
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
  // T-54, R-40. Its page still opens. Only what the background program does is out of reach.
  const worker = appWorkers.note(app)
  if (worker) facts.push(worker)
  // R-13, R-25. A startup re-check names why the application needs repair.
  const reason = s.state === 'repair' && !app.problem ? repairReasons[s.diagnostic] : null
  facts.push(rows([['状态',status],['当前版本',s.version],['发布者',s.publisher],
    ['数据',s.data.readable ? (exportable(app) ? '已保存在本机' : '尚无内容') : '无法读取'],
    ['后台程序',unknown ? null : appWorkers.state(app)],
    ['声明能力',declared],['当前可用权限',available],
    ['联网目的地',app.network?.length ? app.network.length+' 个目的地' : '无联网权限'],
    ['修复原因',reason]]))
  if (reason) facts.push(node('p',(bundledOffers().some(item => item.key === app.key) ? '可以用随附应用恢复。' :
    '请选择新写法或重新打包的新版本。') + '恢复前仍可导出已保存的内容。','warning'))
  else if (s.diagnostic || app.problem) facts.push(node('p', message(app.problem || s.diagnostic),'warning'))
  // T-32, R-20. Only a mark: this application keeps running while what it depends on is repaired.
  const repairing = repairingDependencies(app)
  if (repairing.length) facts.push(repairNote(repairing))
  const pendingId = unansweredId(app.key)
  const last = pendingId ? { phase:'reconciling',requestId:pendingId } : s.pending || s.latest
  if (last) facts.push(more('最近操作',[['动作',actionNames[last.action]],['结果',phases[last.phase]],
    ['目标版本',last.targetVersion],['安装代次',last.generation],['请求号',last.requestId,true]]))
  // R-77. Declared outbound network destinations on record.
  if (app.network?.length) {
    const netSection = group('联网目的地',networkList(app.network))
    netSection.open = true
    facts.push(netSection)
  }
  // R-82. Declared remote account slots on record.
  if (app.accounts?.length) {
    const accSection = group('账户槽位',accountsList(app.accounts,app.network))
    accSection.open = true
    facts.push(accSection)
  }
  // R-16, R-18. What this application needs, and which enabled applications need it.
  if (app.dependencies?.length) facts.push(group('依赖',relations(app.dependencies,{subject:s})))
  if (app.dependents?.length) facts.push(group('依赖它的应用',relations(app.dependents,{code:'DEPENDED_ON',subject:s})))
  facts.push(identity(app.id,s.fingerprint,s.digest))
  const exported = appWorkers.outcome(app)
  if (exported) facts.push(exported)
  const options = node('div',null,'split')
  if (exportable(app)) options.append(appWorkers.pressed(button('导出数据',() => exportData(app),'secondary'),app))
  if (app.id === 'ai.longe.biji' && app.running && snapshot?.bundled?.some(item => item.key === app.key))
    options.append(button('搬运旧拾页笔记…',() => openShiyeMigrationModal(),'secondary'))
  if (app.hasSessions) options.append(button('导出会话',() => exportData(app,true),'secondary'))
  if (waiting(app)) {
    options.append(checkButton(app,true))
    if (canReconfirm(app.key)) options.append(reconfirmButton(app))
  } else if (snapshot.view !== 'diagnostics') {
    for (const action of ['disable','enable','restore']) {
      const offer = offered(app,action), blocked = refused(app,action)
      // 05-ui. A refused action stays visible and explains who or what stops it, before any confirmation.
      if (blocked) options.append(button(actionNames[action],() => explainOffer(app,blocked),'secondary'))
      if (!offer) continue
      const title = action === 'restore' ? '恢复到 '+offer.targetVersion : actionNames[action]
      options.append(button(title,() => confirmAction(app,offer),'secondary'))
    }
    if (['repair','removed','active','fresh'].includes(s.state))
      options.append(button('选择安装包',() => { close(); choose(app.key) },'secondary'))
    if (app.accounts?.length)
      options.append(button('管理账户授权',() => { close(); readAccounts().catch(() => {}); settingsPage.open('accounts') },'secondary'))
    // Removal stays last and apart from the everyday actions.
    const removal = offered(app,'uninstall'), blocked = refused(app,'uninstall')
    if (removal) options.append(button(actionNames.uninstall,() => confirmAction(app,removal),'secondary remove'))
    else if (blocked) options.append(button(actionNames.uninstall,() => explainOffer(app,blocked),'secondary remove'))
  }
  facts.push(options)
  modal(app.name,facts)
  detailView = { key:app.key,revision:detailRevision(app),note }
  appWorkers.watch(app)
}
function confirmAction(app,choice) {
  if (!choice || waiting(app) || isBusy()) return
  const s = app.installation
  const reasons = {
    disable:'关闭应用入口并撤销当前调用权限。已保存的内容和安装包留在本机。',
    uninstall:'移除安装包、运行入口和当前权限。已保存的内容保留在本机，可从「已卸载」直接导出。',
    restore:'使用已核验的本机副本恢复到 '+choice.targetVersion+'。保留已保存的内容，旧权限继续失效。',
    enable:'重新核验安装包并启用应用。之前窗口的调用凭据仍然失效。'
  }
  const action = choice.action
  const content = [node('p',reasons[action])]
  // T-32, R-20 (D-63 first point). Stopping an application whose dependency is being repaired
  // cannot be undone until that repair: say so first, and stop only after confirmation.
  const repairing = action === 'disable' ? repairingDependencies(app) : []
  if (repairing.length) content.unshift(node('p','被依赖的应用修好之前，启用不回来。','note'),
    node('p',repairing.map(item => '「'+(item.name || item.packageId)+'」').join('')+'需修复。'))
  modal(actionNames[action]+'「'+app.name+'」？',content,
    [button('取消',close,'secondary'),button('确认'+actionNames[action],() => commit({
      key:app.key,change:{ action,digest:choice.digest,generation:s.generation,revision:s.revision,requestId:nextId() }
    },app.name),action === 'uninstall' ? 'danger' : 'primary')])
}
// M4, R-6. A refused offer explains itself instead of asking for a confirmation it could not honour.
function explainOffer(app,offer) {
  if (!offer || waiting(app) || isBusy()) return
  const actions = [button('取消',close,'secondary')]
  const removal = offered(app,'uninstall')
  // R-13, R-17 (D-62 third point, D-74 third point). An outdated manifest, or a dependency now out of
  // its range: the way forward is to uninstall, which keeps the content, and install another version.
  if (offer.action === 'enable' && removal && (offer.code === 'OUTDATED_MANIFEST' || outOfRange(offer.code,offer.detail)))
    actions.push(button(actionNames.uninstall,() => confirmAction(app,removal),'secondary remove'))
  modal('无法'+actionNames[offer.action]+'「'+app.name+'」',
    explanation(offer.code,offer.detail,{ context:offer.action,subject:app.installation }),actions)
}
// T-32. Enabled applications whose dependency is being repaired after a startup re-check.
function repairingDependencies(app) {
  return app.installation.state === 'active' ? (app.dependencies || []).filter(item => item.status === 'repair') : []
}
// T-32. Marks beside the name on a row. Text always, an icon for the hint.
function marks(app) {
  const out = []
  const held = appWorkers.flag(app)
  if (held) out.push(held)
  const repairing = repairingDependencies(app)
  if (repairing.length) {
    const flag = node('span',null,'flag')
    flag.append(icon('alert'),node('span','依赖待修复：'+repairing.map(item => item.name || item.packageId).join('、')))
    out.push(flag)
  }
  return out
}
// T-32, R-20. Points from the dependent to each application being repaired.
function repairNote(items) {
  const box = node('div',null,'flagNote')
  const copy = node('div')
  copy.append(node('strong','依赖待修复'),
    node('p',items.map(item => '「'+(item.name || item.packageId)+'」').join('')+'需修复。打开和保存不受影响。'))
  const links = node('div',null,'links')
  for (const item of items) {
    const target = snapshot.applications.find(app => app.key === item.key)
    if (target) links.append(button('查看'+target.name,() => detail(target),'secondary'))
  }
  if (links.childNodes.length) copy.append(links)
  box.append(icon('alert'),copy)
  return box
}
function group(label,content) {
  const box = node('details')
  box.append(node('summary',label),content)
  return box
}
// T-34. Resolve a local publisher by the profile key, never by the contents of a file.
function publisherOf(fingerprint) {
  if (fingerprint && fingerprint === packing.fingerprint) return node('span','本机打包')
  const owner = snapshot?.applications.find(app => app.installation.fingerprint === fingerprint && app.installation.publisher)
  if (owner) return node('span',owner.installation.publisher)
  const short = node('span',String(fingerprint).slice(0,12)+'…','mono')
  short.title = fingerprint
  return short
}
// R-6, R-16..R-21. One line per application: name when installed, publisher, package ID, range and
// how it stands. Each installed one opens its own detail. Nothing here acts on the other application.
function relations(items,{ code,subject } = {}) {
  const list = node('ul',null,'relations')
  for (const item of items) {
    const line = node('li',null,'relation')
    const body = node('div',null,'relationBody')
    const head = node('div',null,'relationName')
    head.append(item.name ? node('span',item.name) : node('span',item.packageId,'mono'))
    const other = item.otherPublisher ?? (!!subject?.fingerprint && item.publisher !== subject.fingerprint)
    if (other) head.append(node('span','另一位发布者的应用','tag'))
    const meta = node('div',null,'relationMeta')
    meta.append('发布者 ',publisherOf(item.publisher),' · 包 ID ',node('span',item.packageId,'mono'))
    if (item.versions) meta.append(' · 版本范围 ',node('span',item.versions,'mono'))
    body.append(head,meta)
    line.append(body)
    const reason = item.status ?? item.reason
    const target = item.key ? snapshot.applications.find(app => app.key === item.key) : null
    const said = code === 'DEPENDED_ON' ? blockers[reason] : code === 'DEPENDENCY_CYCLE' ? null :
      reason === 'absent' && target?.installation.state === 'removed' ? labels.removed : situations[reason]
    if (said) line.append(node('span',said,'relationState' + (code !== 'DEPENDED_ON' && reason !== 'present' ? ' bad' : '')))
    if (target) {
      const view = button('查看',() => detail(target),'secondary')
      view.setAttribute('aria-label','查看'+target.name)
      line.append(view)
    }
    list.append(line)
  }
  return list
}
// T-55, R-44. What came with this Longe and its owner can still do something with. The Host decides which and what.
const bundledOffers = () => (snapshot?.bundled || []).filter(item => item.offer)
const bundledNotes = {
  install:() => '还没有安装。',
  reinstall:app => '已卸载'+(exportable(app) || app.hasSessions ? '，已保存的内容仍在本机。' : '。'),
  restore:() => '需修复，可以用这一份恢复。',
  upgrade:(app,version) => '有新版，'+app.installation.version+' → '+version+'。'
}
function bundledList(rows,select) {
  const list = node('ul',null,'relations bundledList')
  for (const row of rows) {
    const { offer,version } = bundledOffers().find(item => item.key === row.key)
    const line = node('li',null,'relation')
    const body = node('div',null,'relationBody')
    body.append(node('div',row.name,'relationName'),
      node('div',bundledNotes[offer](snapshot.applications.find(app => app.key === row.key),version),'relationMeta'))
    const act = button(actionNames[offer],() => select(row),'secondary')
    act.setAttribute('aria-label',actionNames[offer]+row.name)
    line.append(body,act)
    list.append(line)
  }
  return list
}
function isLoopbackOriginText(origin) {
  return typeof origin === 'string' && /^https?:\/\/(127\.0\.0\.1|localhost|\[::1\]):\d+$/.test(origin)
}
// R-77. Renders declared outbound network destinations (origin, destination ID, path prefixes, methods).
function networkList(destinations) {
  const list = node('ul',null,'relations')
  for (const dest of destinations) {
    const line = node('li',null,'relation')
    const body = node('div',null,'relationBody')
    const head = node('div',null,'relationName')
    head.append(node('span',dest.origin,'mono'),node('span',dest.id,'tag'))
    if (isLoopbackOriginText(dest.origin)) head.append(node('span','本机地址','tag'))
    const meta = node('div',null,'relationMeta')
    meta.append('路径前缀 ',node('span',(dest.paths || []).join('、'),'mono'),
      ' · 方法 ',node('span',(dest.methods || []).join('、'),'mono'))
    body.append(head,meta)
    if (Array.isArray(dest.requiresConfirmation) && dest.requiresConfirmation.length) {
      head.append(node('span','含要确认路径','tag'))
      const confMeta = node('div',null,'relationMeta')
      confMeta.append('需受信确认 ',node('span',dest.requiresConfirmation.map(r => `${(r.methods || []).join('/')} ${r.path}`).join('；'),'mono'))
      body.append(confMeta)
    }
    if (Array.isArray(dest.confirmNotice) && dest.confirmNotice.length) {
      const noticeMeta = node('div',null,'relationMeta')
      noticeMeta.append('发布须知：',dest.confirmNotice.join(' '))
      body.append(noticeMeta)
    }
    line.append(body)
    list.append(line)
  }
  return list
}
// R-78, R-95. Prominent upgrade/replace network widening diff requiring explicit user reconfirmation.
function networkWideningNote(widening) {
  const box = node('div',null,'flagNote')
  const copy = node('div')
  copy.append(node('strong','联网范围变宽，需要重新确认'),
    node('p','新版本扩大了联网目的地、路径前缀或请求方法，或放宽了需确认路径规则。取消不会改变正在运行的旧版本。'))
  const items = node('ul',null,'points')
  for (const d of widening.addedDestinations || []) {
    items.append(node('li','新增目的地 '+d.origin+'（'+d.id+'；路径 '+(d.paths || []).join('、')+'；方法 '+(d.methods || []).join('、')+'）'))
  }
  for (const p of widening.widenedPaths || []) {
    items.append(node('li','放宽路径前缀 '+p.origin+'（'+p.destinationId+'）：'+(p.addedPaths || []).join('、')))
  }
  for (const m of widening.addedMethods || []) {
    items.append(node('li','新增请求方法 '+m.origin+'（'+m.destinationId+'）：'+(m.addedMethods || []).join('、')))
  }
  for (const w of widening.weakenedConfirmations || []) {
    items.append(node('li','移除了需确认路径保护 '+w.origin+'（'+w.destinationId+'）：'+(w.removedOrWeakened || []).map(r => `${(r.methods || []).join('/')} ${r.path}`).join('；')))
  }
  if (items.childNodes.length) copy.append(items)
  box.append(icon('alert'),copy)
  return box
}
// R-82, D-118, D-119. Renders declared remote account slots (issuer, clientId, destination/audience, scopes, paths, methods).
function accountsList(slots, destinations = []) {
  const destMap = new Map((destinations || []).map(d => [d.id, d.origin]))
  const list = node('ul',null,'relations')
  for (const slot of slots) {
    const destOrigin = destMap.get(slot.destination) || ''
    const issuer = slot.issuer || destOrigin
    const audience = slot.audience || destOrigin
    const line = node('li',null,'relation')
    const body = node('div',null,'relationBody')
    const head = node('div',null,'relationName')
    head.append(node('span',issuer,'mono'),node('span',slot.id,'tag'),node('span','clientId: ' + slot.clientId,'tag'))
    if (isLoopbackOriginText(issuer)) head.append(node('span','本机地址','tag'))
    const meta = node('div',null,'relationMeta')
    meta.append('目的地 ',node('span',slot.destination + (audience ? ' (' + audience + ')' : ''),'mono'),
      ' · 范围 ',node('span',(slot.scopes || []).join('、'),'mono'),
      ' · 路径 ',node('span',(slot.paths || []).join('、'),'mono'),
      ' · 方法 ',node('span',(slot.methods || []).join('、'),'mono'))
    body.append(head,meta)
    line.append(body)
    list.append(line)
  }
  return list
}
// R-82, D-119. Prominent upgrade/replace account widening or clientId change notice requiring explicit reconfirmation.
function accountsWideningNote(widening) {
  const box = node('div',null,'flagNote')
  const copy = node('div')
  copy.append(node('strong','账户权限变化，需要重新确认'),
    node('p','新版本更改了账户槽位的身份提供方、客户端标识或授权范围。确认后旧三元组不再有其他应用使用时将清理旧主凭据；取消不会改变正在运行的旧版本。'))
  const items = node('ul',null,'points')
  for (const s of widening.addedSlots || []) {
    items.append(node('li','新增账户槽位 '+s.id+'（身份提供方 '+s.issuer+'；clientId '+s.clientId+'；受众 '+s.audience+'；范围 '+(s.scopes || []).join('、')+'）'))
  }
  for (const c of widening.changedIdentities || []) {
    const parts = []
    if (c.oldClientId !== c.newClientId) parts.push('clientId '+c.oldClientId+' → '+c.newClientId)
    if (c.oldIssuer !== c.newIssuer) parts.push('身份提供方 '+c.oldIssuer+' → '+c.newIssuer)
    if (c.oldDestination !== c.newDestination) parts.push('目的地 '+c.oldDestination+' → '+c.newDestination)
    items.append(node('li','槽位 '+c.slotId+' 变更：'+parts.join('，')))
  }
  for (const sc of widening.widenedScopes || []) {
    items.append(node('li','槽位 '+sc.slotId+'（'+sc.issuer+' / '+sc.clientId+'）新增范围：'+(sc.addedScopes || []).join('、')))
  }
  for (const p of widening.widenedPaths || []) {
    items.append(node('li','槽位 '+p.slotId+'（'+p.issuer+' / '+p.clientId+'）放宽路径：'+(p.addedPaths || []).join('、')))
  }
  for (const m of widening.addedMethods || []) {
    items.append(node('li','槽位 '+m.slotId+'（'+m.issuer+' / '+m.clientId+'）新增方法：'+(m.addedMethods || []).join('、')))
  }
  if (items.childNodes.length) copy.append(items)
  box.append(icon('alert'),copy)
  return box
}
// M15 #334 (S-84, R-89). Renders declared provided interfaces and operations in install precheck.
function providesList(items) {
  const list = node('ul',null,'relations')
  for (const item of items) {
    const line = node('li',null,'relation')
    const body = node('div',null,'relationBody')
    const head = node('div',null,'relationName')
    head.append(node('span',item.interface,'mono'))
    const ops = item.operations || []
    const meta = node('div',null,'relationMeta')
    if (ops.length) {
      const desc = ops.map(op => op.name + '（' + (op.effect === 'write' ? '写入' : '只读') + '）').join('、')
      meta.append('操作 ',node('span',desc,'mono'))
    } else {
      meta.append('无声明操作')
    }
    body.append(head,meta)
    line.append(body)
    list.append(line)
  }
  return list
}
// M15 #334 (S-84, R-89). Renders declared consumed interfaces, scope, and cardinality in install precheck.
function consumesList(items) {
  const list = node('ul',null,'relations')
  for (const item of items) {
    const line = node('li',null,'relation')
    const body = node('div',null,'relationBody')
    const head = node('div',null,'relationName')
    head.append(node('span',item.interface,'mono'),
      node('span',item.providers === 'many' ? '多个提供方' : '单个提供方','tag'))
    const meta = node('div',null,'relationMeta')
    meta.append('请求范围 ',node('span',(item.scope || []).join('、') || '全部','mono'))
    body.append(head,meta)
    line.append(body)
    list.append(line)
  }
  return list
}
// R-6, M4 code table. The same explanation for preview, packing, a refused offer and a refused commit.
// `context` is the action or 'preview' / 'pack'. The Host's detail is shown, never reinterpreted.
function explanation(code,info,{ context,subject } = {}) {
  const out = [node('p',message(code))]
  if (code === 'UNSUPPORTED_DECLARATION' && Array.isArray(info)) {
    const list = node('ul',null,'points')
    const named = [...Object.keys(declarations).filter(name => info.includes(name)),...info.filter(name => !declarations[name])]
    for (const name of named) list.append(node('li',declarations[name] || name))
    out.push(list)
  } else if (code === 'NETWORK_LOOPBACK_NOT_ALLOWED') {
    if (Array.isArray(info) && info.length) {
      const list = node('ul',null,'points')
      for (const origin of info) list.append(node('li',origin,'mono'))
      out.push(list)
    }
    out.push(node('p','只有本机打包的应用能用本机地址。请在「设置 → 应用管理 → 本机地址」逐个允许。'))
  } else if (code === 'NETWORK_RECONFIRM' && info) {
    out.push(networkWideningNote(info))
  } else if (code === 'ACCOUNT_RECONFIRM' && info) {
    out.push(accountsWideningNote(info))
  } else if (code === 'INCOMPATIBLE' && info?.required) {
    out.push(rows([['需要的范围',info.required,true],['本机支持',(info.supported || []).join('、'),true]]))
  } else if (code === 'DATA_VERSION_CHANGED' && info && 'candidate' in info) {
    // R-15, D-74 second point. `current` is null when the retained content's data version is unknown.
    out.push(rows([['数据版本',(info.current ?? '无法确定')+' → '+info.candidate]]))
    if (info.current == null || subject?.state === 'removed' && (canExport(subject) ||
      snapshot?.applications.some(app => app.installation === subject && app.files)))
      out.push(node('p','已保存的内容仍可导出。'))
  } else if (code === 'WORKER_NOT_ALLOWED') {
    // R-37, S-45. Why, not only that.
    out.push(node('p','后台程序以你的身份运行，Longe 拦不住它读写别的文件。'))
  } else if (code === 'OUTDATED_MANIFEST') {
    if (context === 'enable') out.push(node('p','要先卸载，再装新写法的版本。卸载不删内容。'))
    else if (context !== 'pack') out.push(node('p','请等作者用新写法发布新版本。'))
  } else if (Array.isArray(info) && info.length && ['DEPENDENCY_UNMET','DEPENDED_ON','DEPENDENCY_CYCLE'].includes(code)) {
    out.push(node('h3',{ DEPENDENCY_UNMET:'依赖未满足',DEPENDED_ON:'依赖它的应用',DEPENDENCY_CYCLE:'环上的应用' }[code]))
    out.push(relations(info,{ code,subject }))
    // D-74 third point. A disabled application whose dependency moved out of its range comes back
    // as another version of itself.
    if (context === 'enable' && outOfRange(code,info)) out.push(node('p','要先卸载，再装接受新范围的版本。卸载不删内容。'))
  }
  return out
}
const outOfRange = (code,info) => code === 'DEPENDENCY_UNMET' && Array.isArray(info) && info.some(item => item.reason === 'version')
let expectedKey
function choose(key) {
  if (isBusy() || (key && outstanding().has(key))) return
  if (storage.paused) return report(failure('STORAGE_PAUSED'))
  expectedKey = key
  el('file').value = ''
  el('file').click()
}
// `subject` is the application this package would change, when this window knows it (R-16 marks).
async function preview(file,subject = null) {
  if (!file || isBusy() || connection.ended) return
  mutationPhase = 'previewing'
  notice()
  renderPacking()
  // Keep #first/#add/#bundled enabled while previewing so Chromium preserves focus for <dialog> return-focus;
  // re-entry is already blocked by isBusy().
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
    showReview(review,bundle,file.name)
  } catch (e) {
    if (connection.ended) return
    // 05-ui, 添加应用. Each refusal is explained item by item and never offers a confirmation. An untrusted
    // signature or a package that is not Longe's keeps its single sentence (R-11).
    const known = subject ?? snapshot.applications.find(app => app.key === expectedKey)?.installation
    modal('无法添加应用',explanation(e.code,e.info,{ context:'preview',subject:known }),[button('取消',close,'secondary'),
      button('重新选择',() => { close(); choose(expectedKey) },'primary')])
  } finally {
    if (mutationPhase === 'previewing') mutationPhase = 'idle'
    el('first').disabled = el('add').disabled = el('firstBundled').disabled = el('bundled').disabled = storage.paused
    renderPacking()
    renderPending()
  }
}
// S-1, S-20..S-23. One review for a chosen file and for a folder packed just now. Nothing is installed
// without the confirmation below; a dependency that is not present leaves no confirmation at all.
function showReview(review,bundle,source,note) {
  const app = review.application, text = actionNames[review.action]
  // R-22. Only the Host identifies the profile's signer, including a first pack made from the shelf.
  const local = review.signer === 'local'
  if (local && packing.fingerprint !== review.fingerprint) {
    packing.fingerprint = review.fingerprint
    changes.postMessage('packing')
  }
  const trust = local ? '这份是在这台电脑上打包的，没有别人核过里面的内容。' : '签名验证通过。请核对这份安装包。'
  const deps = review.dependencies || []
  // D-93, D-95. Never installed yet: its first trial failed. Recorded as a restore, and it takes over like an install.
  const retry = review.action === 'restore' && review.generation === 0
  const facts = [...(note ? [node('p',note,'note')] : []),
    node('p',(retry ? '「'+app.name+'」上次没有装成，这次等于重新安装。' : '')+trust),
    rows([['发布者',review.publisher],['发布者指纹',review.fingerprint,true],
      ['版本',review.currentVersion && review.action !== 'replace' ? review.currentVersion+' → '+app.version : app.version],
      ['来源',source],['声明能力',permissions(app.capabilities)],
      // T-35. Not part of any contract version yet: it can change or be withdrawn later.
      ['试验接口',review.experimental?.length ? experimentalNote(review.experimental) : null]])]
  // R-37, R-38. What it adds to the machine besides a page.
  if (app.worker) facts.push(node('p','带一个后台程序，用到时以你的身份运行，闲下来自动停。'))
  // R-77, R-78. Declared outbound network destinations and upgrade widening reconfirmation.
  if (review.networkWidened) facts.push(networkWideningNote(review.networkWidened))
  if (app.network?.length) facts.push(node('h3','联网目的地'),networkList(app.network))
  // R-82, D-118, D-119. Declared remote account slots and upgrade widening / clientId change reconfirmation.
  if (review.accountsWidened) facts.push(accountsWideningNote(review.accountsWidened))
  if (app.accounts?.length) facts.push(node('h3','账户槽位'),accountsList(app.accounts,app.network))
  // M15 #334 (S-84, R-89). Declared interfaces this application provides and consumes.
  if (app.provides?.length) facts.push(node('h3','开放的接口'),providesList(app.provides))
  if (app.consumes?.length) facts.push(node('h3','使用的接口'),consumesList(app.consumes))
  // R-16, D-63 fifth point. Each dependency as it stands now; another publisher's is marked, confirmed with this install.
  if (deps.length) facts.push(node('h3','依赖'),relations(deps,{ subject:review }))
  // S-35, S-32. Whom it takes over from, and who loses an interface with it. Both are the Host's lists.
  facts.push(...wirings.takeover(review),...wirings.losing(review))
  facts.push(identity(app.packageId,review.fingerprint,review.digest))
  if (review.action !== 'install' && !retry) facts.push(node('p','保留已有数据。当前窗口的凭据将在切换后失效。'))
  const change = { action:review.action, digest:review.digest, generation:review.generation,
    revision:review.revision, requestId:nextId() }
  const ready = deps.every(item => item.status === 'present')
  const confirmLabel = review.networkWidened || review.accountsWidened ? '重新确认并'+text :
    retry && review.takeover?.length ? '恢复并接替' : '确认'+text
  modal(text+'「'+app.name+'」',facts,[button('取消',close,'secondary'),...(ready ? [
    // R-34, R-78, R-82. The takeover list and widening digests just shown go with the confirmation.
    button(confirmLabel,() => commit({ key:review.key, change, package:bundle, seal:review.seal,
      takeover:(review.takeover ?? []).map(line => ({ user:line.user, interface:line.interface })),
      ...(review.networkWidened ? { networkWideningDigest:review.networkWidened.digest } : {}),
      ...(review.accountsWidened ? { accountWideningDigest:review.accountsWidened.digest } : {}) },app.name,source),'primary')] : [])])
}
function experimentalNote(names) {
  const box = node('span')
  box.append(node('span',names.join('、'),'mono'),node('span','以后可能改变或取消。','hint'))
  return box
}
function remember(key,requestId,change,name) {
  if (requestId) {
    pendingOps.set(key, {
      requestId, local: true, status: 'idle',
      command: change ? { change: { ...change }, name } : null
    })
  } else {
    pendingOps.delete(key)
  }
  const entries = []
  for (const [k, op] of pendingOps) {
    if (op.local) entries.push({ key: k, requestId: op.requestId, ...(op.command || {}) })
  }
  if (entries.length) sessionStorage.setItem(pendingKey, JSON.stringify(entries))
  else sessionStorage.removeItem(pendingKey)
  renderPending()
}
// The name is passed beside the request: a first installation is not in the snapshot yet.
function completed(key,requestId,receipt,queried = false,name) {
  if (receipt.requestId !== requestId || !['applied','failed','voided'].includes(receipt.phase)) return
  const op = pendingOps.get(key)
  if (op?.requestId === requestId) {
    if (op.local) remember(key,null)
    else pendingOps.delete(key)
  }
  if (!queried && receipt.phase === 'applied') {
    filter = receipt.action === 'uninstall' ? 'removed' : 'installed'
    el('search').value = ''
  }
  // S-4. A background answer cannot navigate away from another app's confirmation.
  if (!queried || (!isBusy() && !el('modal').open && current === 'library')) {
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
    if (op==='usage') {
      if (!valid || target!==homePage() || target.pane.hidden || document.querySelector('dialog[open]')) throw failure('DENIED')
      settingsPage.open('usage', { trigger: el('openUsage') })
      return true
    }
    if ((!valid && op!=='taskBoardAuth') || target.pane.hidden || document.querySelector('dialog[open]') ||
        !['externalAgUi','agent','materials','model','models','editor','review','publication','project','access','worktree','material','file','export','coldReview','hostVerify','background','normsCheckup','resourceGrant','resourceRevoke','resourceWriteGrant','resourceWriteRevoke','resourceWriteReview','taskBoardAuth','leadConfig','leadStop','legionConfig','legionVerify','legionAdopt'].includes(op)) throw failure('DENIED')
    const workspaceId = target.sessions?.find(r => r.session === session)?.workspace || ''
    const result=await present({view:op,session,task:input.task,material:input.material,anchor:placed(target,input.anchor),owner:target,pageName:target.name,
      openModelsCentre:({focus,register})=>settingsPage.openModelsAuthority({focus,register}),
      snapshot:op==='taskBoardAuth' ? ()=>request('service','taskBoard',{action:'snapshot'}) : (after=0)=>request('service','snapshot',{session,after}),
      call:(method,args={})=>request(method==='picker'?'picker':method==='externalAgUiList'?'service':'authority',method,args),
      onDetach:op==='review' ? () => detachView({ appKey:target.key, objectKind:'review', objectId:session, workspace:workspaceId, silent:true }) : undefined})
    if (live() && !['export','material','file'].includes(op)) changes.postMessage('sessions')
    if (live() && op==='project' && result) {
      if (target===homePage()) adoptProject(target,session)
      rightPanel.invalidateFiles()
    }
    return result
  }
  if (data.operation!=='service' || (!valid && !['list','search','skills','organization','memoryList','memorySave','memoryDelete','memoryMaintain','taskBoard'].includes(op))) throw failure('DENIED')
  const key='longe:request:'+target.key+':'+session
  if (op==='pending') return JSON.parse(sessionStorage.getItem(key)||'null')
  if (!['list','search','organize','organization','fork','reference','create','snapshot','draft','attach','detach','attachment','erase','lookup','submit','steer','void','stop','answer','output','compress','reconcile','reattach','materialCard','resourceState','resourceWriteState','noteReferences','skills','files','find','coldReviewStop','attributeDeviation','triageColdReview','memoryList','memorySave','memoryDelete','memoryMaintain','taskBoard','leadState','legionState'].includes(op))
    throw failure('DENIED')
  if (op==='submit' && typeof input.request==='string') {
    const pending=JSON.parse(sessionStorage.getItem(key)||'null')
    if (pending && pending.request!==input.request) throw failure('PENDING')
    const {request,expected,draftVersion,revision,model,write,skill,attachments,continuePlanSeq,skillReview,executor}=input
    sessionStorage.setItem(key,JSON.stringify({session,request,expected,draftVersion,revision,model,write,skill,attachments,continuePlanSeq,skillReview,executor}))
  }
  const clear=()=> {
    if (JSON.parse(sessionStorage.getItem(key)||'null')?.request===input.request) sessionStorage.removeItem(key)
  }
  const asked=target.asked=(target.asked || 0)+1
  try {
    const result=await trackDraftWrite(target,op,input,request('service',op,input))
    if (target.pendingDraft===session && op==='draft') delete target.pendingDraft
    if (live() && target===homePage()) {
      if (op==='list') {
        if (Array.isArray(result.reconciledDetachments) && result.reconciledDetachments.length) {
          notice(result.reconciledDetachments.map(d=>'已将跨项目会话移出「'+(d.groupName||'会话组')+'」，原有标签已保留。').join(' '))
        }
        // Answers can overtake each other. The rail only ever moves on to a newer list.
        if (asked<(target.listed || 0)) return result
        target.listed=asked
        target.sessions=result.sessions
        restoreSessionReference(target)
        target.projectTree=result.projectTree
        target.org={
          orgRevision:result.orgRevision??0,
          organizationBroken:!!result.organizationBroken,
          tags:result.tags||[],
          groups:result.groups||[]
        }
        renderNavigation()
        wakeAdopt?.()
        settingsPage?.sync({reason:'sessions'})
      } else if (op==='search' && result.tag===target.searchTag) {
        target.matches=result.matches
        renderNavigation()
      } else if (['create','draft','attach','detach','erase','submit','steer','fork','organize','organization','answer','taskBoard'].includes(op)) {
        if (op==='taskBoard' && input?.action==='snapshot') return result
        changes.postMessage('sessions')
      } else if (op==='snapshot') {
        // D-33. The conversation read last is the one on show. An answer that was asked for before the page moved on
        // must not take the rail, the side panel and the terminal back to the one it left.
        if (target.selected===session || asked>(target.moved || 0)) {
          target.tutorial=!!result.tutorial
          target.layoutSelection = { session, workspace: result.workspace || '', folder: result.folder }
          if (target.selected!==session) {
            delete target.pendingDraft
            target.selected=session
            target.moved=target.asked
            renderNavigation()
            syncChrome()
          }
        }
        finishLayoutRestore(target)
        wakeAdopt?.()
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

const applicationPolicy = `<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data:; form-action 'none'; base-uri 'none'">`
// D-71 point 8, R-93. A module view gets the same policy as any application page and no bridge to the Host.
function moduleDocument(html) {
  return '<!doctype html><meta charset="utf-8">' + applicationPolicy +
    `<script>document.documentElement.dataset.theme='${dark ? 'dark' : 'light'}'</script>` + html.replace(/<!doctype html>/i,'')
}

function applicationDocument(html,nonce,checking,startNew=false,workbench=false,identity='',hasRightPanel=false) {
  const bridge = `${applicationPolicy}
    <script>(() => {
      document.documentElement.dataset.theme = '${dark ? 'dark' : 'light'}'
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
            if (data.flushDraft != null) {
              const reqId = data.flushDraft
              ;(async () => {
                try {
                  if (draftFlushHandler) {
                    port.postMessage({ flushAck: reqId })
                    const res = await draftFlushHandler()
                    port.postMessage({
                      flushReply: reqId,
                      saved: res?.saved !== false,
                      hasUnsaved: !!res?.hasUnsaved,
                      reason: res?.reason || null
                    })
                    return
                  }
                  if (checking || isWorkbench) {
                    port.postMessage({ flushReply: reqId, saved: true, hasUnsaved: false, reason: null })
                    return
                  }
                  port.postMessage({ flushAck: reqId })
                  const res = await flushGenericNow()
                  port.postMessage({ flushReply: reqId, ...res })
                } catch (err) {
                  port.postMessage({
                    flushReply: reqId,
                    saved: false,
                    hasUnsaved: true,
                    reason: err?.message || 'UNAVAILABLE'
                  })
                }
              })()
              return
            }
            if (data.applyGenericDraft === true) { applyPendingGenericDraft(); return }
            if (data.discardGenericDraft === true) { discardPendingGenericDraft(); return }
            if (data.stopped === true) return stop()
            if (data.surfaceDelivered) { window.dispatchEvent(new CustomEvent('longe:surface',{detail:data.surfaceDelivered})); return }
            if (data.accountChanged === true) { window.dispatchEvent(new CustomEvent('longe:account',{detail:{changed:true}})); return }
            if (data.wiringChanged === true) { window.dispatchEvent(new CustomEvent('longe:wiring',{detail:{changed:true}})); return }
            if (data.preferences?.theme) document.documentElement.dataset.theme = data.preferences.theme
            if (data.active === true || data.selection || data.preferences || data.storage || data.legacyMigration || data.noteCaptured || data.agentAccessChanged || data.calendarUpdated || data.ledgerFocus || data.reference) return deliver(data)
            if (data.request) return answer(port,data.request)
            const item = pending.get(data.id)
            if (!item) return
            pending.delete(data.id)
            if (data.error) item.reject(Object.assign(new Error(data.error),
              data.interface ? {interface:data.interface} : {},
              typeof data.detail === 'string' && data.detail ? {detail:data.detail} : {}))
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
          try { port.postMessage({ id,operation,text,revision }) }
          catch (error) { pending.delete(id); reject(error) }
        })
      }
      // R-36 (#333). Another application's call: operation, input, and Host-verified callerIdentity metadata.
      let handlers = null
      async function answer(port,request) {
        try {
          const table = Object.hasOwn(handlers ?? {},request.interface) ? handlers[request.interface] : {}
          if (!Object.hasOwn(table,request.operation)) throw new Error('INTERFACE_NOT_DECLARED')
          const meta = Object.freeze({ callerIdentity:request.callerIdentity ?? null, interface:request.interface, operation:request.operation })
          const output = await table[request.operation](request.input,meta)
          if (!lifetime.signal.aborted) port.postMessage({ answer:request.id,output:output === undefined ? null : output })
        } catch { if (!lifetime.signal.aborted) port.postMessage({ answer:request.id,failed:true }) }
      }
      addEventListener('pagehide',() => {
        available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ leaving:true }) })
      })
      const checking = ${checking}
      const isWorkbench = ${!!workbench}
      // D-127, R-103. Structured draft API + generic DOM fallback for non-adapted pages.
      let draftFlushHandler = null
      let knownRevision = null, initialValues = new Map()
      const dirtyFields = new Map()
      let inputEpoch = 0, savedEpoch = 0, genericTimer = 0, genericInFlight = null
      let restoring = false, pendingConflictDraft = null, readyCalled = false
      let genericRead = null, formalSave = null, genericHasDraft = false
      function isDraftableControl(el) {
        if (!el || el.nodeType !== 1 || el.disabled || el.readOnly) return false
        if (el.hasAttribute('data-longe-no-draft') || el.closest?.('[data-longe-no-draft]')) return false
        const ac = (el.getAttribute('autocomplete') || '').toLowerCase()
        if (ac.includes('password') || ac.includes('one-time-code')) return false
        const tag = el.tagName
        if (tag === 'TEXTAREA') return true
        if (tag === 'INPUT') {
          const type = (el.getAttribute('type') || 'text').toLowerCase()
          if (['password','hidden','file','button','submit','reset','image','checkbox','radio'].includes(type)) return false
          return true
        }
        return !!el.isContentEditable
      }
      function controlKey(el) {
        if (el.id) return '#' + el.id
        const tag = el.tagName.toLowerCase()
        if (el.name) return tag + '[name=' + el.name + ']'
        const aria = el.getAttribute('aria-label')
        if (aria) return tag + '[aria=' + aria + ']'
        const list = [...document.querySelectorAll(tag)]
        return tag + ':' + list.indexOf(el)
      }
      function findControl(key) {
        for (const el of document.querySelectorAll('textarea, input, [contenteditable]'))
          if (isDraftableControl(el) && controlKey(el) === key) return el
        return null
      }
      const readControl = el => el.isContentEditable ? (el.textContent ?? '') : (el.value ?? '')
      function writeControl(el, val) {
        restoring = true
        try {
          if (el.isContentEditable) el.textContent = val
          else el.value = val
          el.dispatchEvent(new Event('input', { bubbles: true }))
          el.dispatchEvent(new Event('change', { bubbles: true }))
        } finally { restoring = false }
      }
      function controlSnapshot() {
        const values = new Map()
        for (const el of document.querySelectorAll('textarea, input, [contenteditable]'))
          if (isDraftableControl(el)) values.set(controlKey(el), readControl(el))
        return values
      }
      function postDraft(data) {
        available.then(port => {
          try { port.postMessage(data) } catch {}
        })
      }
      function notifyDraftState(unsaved) {
        postDraft({ draftState: { unsaved: !!unsaved } })
      }
      function scheduleGenericWrite() {
        clearTimeout(genericTimer)
        genericTimer = setTimeout(flushGenericNow, 400)
      }
      // A-188..190. The only clean receipt is for the last edit. A new input may
      // arrive while a read, a debounced write or a formal save is still pending.
      async function flushGenericNow() {
        clearTimeout(genericTimer)
        try {
          if (genericRead) await genericRead
          if (formalSave) await formalSave.catch(() => {})
          while (savedEpoch !== inputEpoch) {
            if (pendingConflictDraft) throw new Error('DRAFT_CHANGED')
            if (lifetime.signal.aborted) throw new Error('DENIED')
            if (!genericInFlight) genericInFlight = writeGenericDraft().finally(() => { genericInFlight = null })
            await genericInFlight
          }
          notifyDraftState(false)
          return { saved:true, hasUnsaved:false }
        } catch (err) {
          return { saved:false, hasUnsaved:dirtyFields.size > 0, reason:err.message }
        }
      }
      async function writeGenericDraft() {
        const epoch = inputEpoch
        if (dirtyFields.size) {
          const payload = JSON.stringify({ kind:'longe.dom.v1', baseRevision:knownRevision, fields:Object.fromEntries(dirtyFields) })
          await call('draft.write', payload)
          genericHasDraft = true
        } else if (genericHasDraft) {
          await call('draft.clear')
          genericHasDraft = false
        }
        savedEpoch = epoch
      }
      function restoreFields(fields) {
        for (const [key, value] of Object.entries(fields)) {
          const el = findControl(key)
          if (!el || typeof value !== 'string' || value === initialValues.get(key)) continue
          writeControl(el, value)
          dirtyFields.set(key, value)
        }
      }
      function applyPendingGenericDraft() {
        if (!pendingConflictDraft || lifetime.signal.aborted) return
        restoreFields(pendingConflictDraft.fields)
        pendingConflictDraft = null
        postDraft({ draftResolved:true })
        inputEpoch++
        notifyDraftState(true)
        scheduleGenericWrite()
      }
      async function discardPendingGenericDraft() {
        const epoch = inputEpoch
        try { await call('draft.clear') }
        catch { postDraft({ draftError:'草稿未能放弃。请保留当前内容，重新打开后再试。' }); return }
        genericHasDraft = false
        if (!pendingConflictDraft && epoch === inputEpoch) {
          for (const key of dirtyFields.keys()) {
            const el = findControl(key)
            if (el) writeControl(el, initialValues.get(key) ?? '')
          }
          dirtyFields.clear()
          savedEpoch = inputEpoch
        }
        pendingConflictDraft = null
        postDraft({ draftResolved:true })
        notifyDraftState(savedEpoch !== inputEpoch)
        if (savedEpoch !== inputEpoch) scheduleGenericWrite()
      }
      function initGenericDraft() {
        if (!genericRead && !checking && !isWorkbench && !draftFlushHandler && !lifetime.signal.aborted)
          genericRead = readGenericDraft()
      }
      async function readGenericDraft() {
        if (!inputEpoch) initialValues = controlSnapshot()
        let parsed
        try {
          const res = await call('draft.read')
          if (!res?.exists || typeof res.payload !== 'string') return
          parsed = JSON.parse(res.payload)
        } catch { return }
        if (draftFlushHandler || lifetime.signal.aborted || parsed?.kind !== 'longe.dom.v1' || !parsed.fields || typeof parsed.fields !== 'object') return
        genericHasDraft = true
        if (inputEpoch || (Number.isSafeInteger(parsed.baseRevision) && parsed.baseRevision !== knownRevision)) {
          pendingConflictDraft = parsed
          postDraft({ draftConflict: { fields:parsed.fields, edited:inputEpoch > 0 } })
          return
        }
        restoreFields(parsed.fields)
        if (dirtyFields.size) postDraft({ draftConflict:{ restored:true } })
      }
      function onGenericInput(e) {
        if (checking || isWorkbench || draftFlushHandler || restoring) return
        const el = e.target
        if (!isDraftableControl(el)) return
        const key = controlKey(el)
        const val = readControl(el)
        const base = initialValues.get(key) ?? ''
        if (val === (dirtyFields.get(key) ?? base)) return
        if (val === base) dirtyFields.delete(key)
        else dirtyFields.set(key, val)
        inputEpoch++
        notifyDraftState(dirtyFields.size > 0)
        if (!lifetime.signal.aborted) scheduleGenericWrite()
      }
      document.addEventListener('input', onGenericInput, true)
      document.addEventListener('change', onGenericInput, true)
      // Only use the load fallback for static HTML apps or apps that never call Longe.ready().
      addEventListener('load', () => {
        if (document.scripts.length === 1) void initGenericDraft()
        else setTimeout(() => { if (!readyCalled && !genericRead) void initGenericDraft() }, 600)
      }, { once: true })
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
      const notifyPointer = (force = false, press = false) => {
        const now = Date.now()
        if (!force && now - lastPointer < 120) return
        lastPointer = now
        available.then(port => { if (!lifetime.signal.aborted) port.postMessage(press ? { pointer:true, press:true } : { pointer:true }) })
      }
      document.addEventListener('pointerenter',()=>notifyPointer(true),true)
      document.addEventListener('pointermove',()=>notifyPointer(false),{passive:true})
      window.addEventListener('pointerdown',e=>{ if (e.isTrusted) notifyPointer(true,true) },{capture:true,passive:true})
      document.addEventListener('pointerleave',()=>{ lastPointer = 0 },true)
      Object.defineProperty(window,'Longe',{value:Object.freeze({
        signal:lifetime.signal, checking, theme:'${dark?'dark':'light'}', startNew:${startNew}, showTutorial:${!checking && preferences.showTutorial},
        hasRightPanel:${!!hasRightPanel},
        identity:${JSON.stringify(checking ? '' : (identity || ''))},
        sendShortcut:'${preferences.sendShortcut==='mod-enter'?'mod-enter':'enter'}',
        chatWidth:'${preferences.chatWidth==='wide'?'wide':'standard'}',
        service:(operation,input={})=>call('service',operation,input),
        present:(view,session,task,material,anchor)=>call('authority',view,{session,task,material,anchor}),
        clear:()=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ blank:true }) }) },
        rail:name=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ rail:name }) }) },
        panel:(name,options)=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ panel:name,...(options?{panelOptions:options}:{}) }) }) },
        panelTrace:data=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ panelTrace:data }) }) },
        // S-52. Asks the Host window to offer the agent shells. This page cannot install one or see the outcome.
        desk:name=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ desk:name }) }) },
        // M6 #229. Explicitly opens an already-installed provider app side pane on user click (never silently).
        openProvider:key=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ openProvider:key }) }) },
        // M15 #332. Asks the trusted Host window to open the explicit cross-identity Shiye migration dialog.
        openShiyeMigration:()=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ openShiyeMigration:true }) }) },
        // M15 #339 Part 2. Host-trusted manuscript typeset status, consent, revoke & file-based relay.
        typesetStatus:manuscriptId=>call('typesetStatus',{manuscriptId}),
        typesetManuscript:manuscriptId=>call('typesetManuscript',{manuscriptId}),
        revokeTypesetConsent:manuscriptId=>call('revokeTypesetConsent',{manuscriptId}),
        openTypesetSetup:(manuscriptId,mode='all')=>call('typesetSetup',{manuscriptId,mode}),
        // D-145, Shiye S-33 / S-34 / R-25 / R-26. One-click Agent Suban typesetting & global Agent cache.
        noteSubanAgents:()=>call('noteSubanAgents',{}),
        saveNoteSubanAgent:patch=>call('saveNoteSubanAgent',patch),
        typesetNoteSuban:payload=>call('typesetNoteSuban',payload),
        // M15 #340. Host-trusted external publish confirmation, unknown-outcome reconcile, group change & withdraw (never exposed to Agent).
        publishManuscript:(manuscriptId,action='submit_and_publish')=>call('publishManuscript',{manuscriptId,action}),
        reconcilePublish:manuscriptId=>call('reconcilePublish',{manuscriptId}),
        changePublishGroups:manuscriptId=>call('changePublishGroups',{manuscriptId}),
        withdrawPublish:manuscriptId=>call('withdrawPublish',{manuscriptId}),
        // M15 #333. User-triggered one-click capture of one Workbench Q&A answer into Shiye Notes via trusted Host flow.
        replayMaterial:(session,uri,acceptedSeq,open)=>call('replayMaterial',{session,uri,acceptedSeq,open}),
        captureNote:(session,answerSeq)=>call('noteCapture',{session,answerSeq}),
        // Skills S-8. No caller-supplied prompt, target, path or document crosses this bridge.
        createSkill:()=>call('createSkill'),
        previewSkill:(session,seq)=>call('previewSkill',{session,seq}),
        openReviewedSkill:(session,seq,index)=>call('openReviewedSkill',{session,seq,index}),
        copyGeneratedUi:(action,session,answerSeq,state)=>call('surfaceCopy',{action,session,answerSeq,state}),
        // D-121, D-138. Host-trusted Calendar <-> Memory, Footprint, Vibe Coding Traces, Session & Reminder confirmation bridges.
        calendarFootprint:date=>call('calendarFootprint',{date}),
        calendarVibeStatus:()=>call('calendarVibeStatus',{}),
        calendarVibeQuery:payload=>call('calendarVibeQuery',payload),
        calendarOpenGithubUrl:url=>call('calendarOpenGithubUrl',{url}),
        calendarSaveToMemory:payload=>call('calendarSaveToMemory',payload),
        calendarDistillWithAgent:payload=>call('calendarDistillWithAgent',payload),
        calendarOpenSession:sessionId=>call('calendarOpenSession',{sessionId}),
        calendarExportIcs:(text,name)=>call('calendarExportIcs',{text,name}),
        calendarResolveReminder:(id,action)=>call('calendarResolveReminder',{id,action}),
        calendarOpenLedgerSubscription:subscriptionId=>call('calendarOpenLedgerSubscription',{subscriptionId}),
        calendarChanged:()=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ calendarChanged:true }) }) },
        // D-150 / Ledger R-10. Host-trusted Ledger <-> Calendar subscription reminder sync & deep link.
        ledgerCalendarStatus:()=>call('ledgerCalendarStatus',{}),
        ledgerCalendarSync:payload=>call('ledgerCalendarSync',payload),
        ledgerOpenCalendar:date=>call('ledgerOpenCalendar',{date}),
        // M15 #334 (S-82, R-87). Open a registered longe:// pointer via the Host kind registry (never spoofed apps).
        openReference:uri=>call('openReference',uri),
        // S-27. Asks the Host window to check again or to show the details. It can change nothing else.
        storage:action=>call('storage',action),
        focus:()=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ focus:true }) }) },
        panelSummary:summary=>{ available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ panelSummary:summary }) }) },
        ready:()=>{
          readyCalled = true
          announce(true)
          if (!readyToReceive) {
            readyToReceive = true
            while (queued.length && !lifetime.signal.aborted)
              window.dispatchEvent(new CustomEvent('longe:workspace',{detail:queued.shift()}))
          }
          void initGenericDraft()
        },
        read:()=>call('data.read').then(data => {
          if (Number.isSafeInteger(data?.revision)) knownRevision = data.revision
          return data
        }),
        save:(text,revision)=>{
          if (checking || isWorkbench || draftFlushHandler) return call('data.write',text,revision)
          const submitted = controlSnapshot(), epoch = inputEpoch
          const save = call('data.write',text,revision).then(data => {
            if (Number.isSafeInteger(data?.revision)) knownRevision = data.revision
            initialValues = submitted
            if (epoch === inputEpoch) dirtyFields.clear()
            else {
              for (const [key, before] of submitted) {
                const el = findControl(key)
                if (!el) continue
                const value = readControl(el)
                if (value === before) dirtyFields.delete(key)
                else dirtyFields.set(key, value)
              }
            }
            if (!pendingConflictDraft) postDraft({ draftResolved:true })
            // Also invalidate an older temporary write which is still in transit.
            inputEpoch++
            if (!dirtyFields.size && pendingConflictDraft) savedEpoch = inputEpoch
            notifyDraftState(dirtyFields.size > 0)
            void flushGenericNow()
            return data
          })
          formalSave = save
          return save.finally(() => { if (formalSave === save) formalSave = null })
        },
        // D-127, R-103. Host-isolated per-application temporary UI scratchpad.
        draft: Object.freeze({
          read: () => call('draft.read'),
          write: value => call('draft.write', typeof value === 'string' ? value : JSON.stringify(value)),
          clear: () => call('draft.clear'),
          setDirty: notifyDraftState,
          onFlush: fn => { draftFlushHandler = typeof fn === 'function' ? fn : null }
        }),
        // R-36. provide({ [interface]: { [operation]: async input => output } }) answers calls from now on.
        // call() reaches whoever the user wired; a refusal carries a code, never who that is.
        provide:table=>{
          handlers = table
          available.then(port => { if (!lifetime.signal.aborted) port.postMessage({ provide:true }) })
        },
        call:(name,operation,input={},connection)=>call('wiring',{interface:name,operation,input,connection}),
        // R-39. Asks this application's own worker. There is no way to name another one.
        worker:(operation,input={})=>call('wiring',{operation,input},'worker'),
        connections:name=>call('wiring',{interface:name},'connections'),
        // R-79, R-80, R-85. Proxied HTTP/HTTPS request strictly to a manifest-declared destination ID,
        // with optional account slot ID for Host-side blind token injection, plus minimal slot status query.
        request:(destination,options={})=>call('network',destination,options),
        accountStatus:slot=>call('accountStatus',slot),
        // M19 #440 (R-115). Closed Host GitHub write action channel (only admitted for ai.longe.github).
        githubAction:(action,input={})=>call('githubAction',action,input),
        githubReconcile:recordId=>call('githubReconcile',recordId),
        githubPending:()=>call('githubPending'),
        githubMergeCheck:(target={})=>call('githubMergeCheck',target),
        githubOpenUrl:url=>call('githubOpenUrl',url)
      })})
    })()</script>`
  // As with the bridge, only Host-owned static markup is added. The signed
  // archive stays unchanged. Neither trial pages nor other apps get this theme.
  const appearance=workbench && !checking ? el('workbenchAppearance').innerHTML : ''
  return '<!doctype html><meta charset="utf-8">' + bridge + appearance + html.replace(/<!doctype html>/i,'')
}
function runTrial(copy) {
  if (connection.ended || !/<!doctype html>/i.test(copy.html)) return Promise.resolve(false)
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
      activeTrials.delete(stop)
      clearTimeout(deadline)
      window.removeEventListener('message',connect)
      port?.close()
      frame.remove()
      resolve(ready)
    }
    activeTrials.add(stop)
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
        // R-34, R-38, R-79, R-103. Nothing is wired and no outbound network or scratchpad request is allowed during trial.
        if (data.operation === 'wiring') return reply({error:data.revision === 'worker' ? 'PROVIDER_STOPPED' : 'WIRING_MISSING'})
        if (data.operation === 'network' || data.operation === 'accountStatus' ||
            data.operation === 'draft.read' || data.operation === 'draft.write' || data.operation === 'draft.clear' ||
            data.operation === 'githubAction' || data.operation === 'githubReconcile' ||
            data.operation === 'githubPending' || data.operation === 'githubMergeCheck')
          return reply({error:'DENIED'})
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
async function commit(input,name,source) {
  if (isBusy() || outstanding().has(input.key) || connection.ended) return
  mutationPhase = 'committing'
  el('modal').querySelectorAll('button').forEach(b => { b.disabled = true })
  let refusal = null, applied = false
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
    applied = receipt.phase === 'applied'
  } catch (e) {
    el('modal').close()
    const sent = unansweredId(input.key) === input.change.requestId
    if (e.confirmed && sent) remember(input.key,null)
    // R-21. The Host checks again at commit time; a refusal there is explained like the one before it.
    if (e.confirmed && (explained.has(e.code) || e.code === 'TAKEOVER_CHANGED' && input.package)) refusal = e
    else if (!sent || e.code !== 'OFFLINE') report(e)
  } finally {
    if (mutationPhase === 'committing') mutationPhase = 'idle'
    el('dismiss').disabled = false
    renderPending()
    await refresh()
  }
  if (connection.ended || el('modal').open || isBusy()) return
  // S-30, R-32. An upgrade says which wirings carried on, and each can be withdrawn there.
  if (applied && input.change.action === 'upgrade') await wirings.upgraded(input.key,name)
  // S-35, R-34. Back to the preview with the list as it is now. Nothing was installed.
  else if (refusal?.code === 'TAKEOVER_CHANGED') await reviewAgain(input.package,name,source)
  else if (refusal) {
    const app = snapshot.applications.find(item => item.key === input.key)
    modal('无法'+actionNames[input.change.action]+'「'+name+'」',
      explanation(refusal.code,refusal.info,{ context:input.change.action,subject:app?.installation }),
      [button('取消',close,'secondary')])
  }
}
async function reviewAgain(bundle,name,source) {
  mutationPhase = 'previewing'
  try {
    const review = await api('preview',bundle)
    if (!connection.ended && !el('modal').open) showReview(review,bundle,source,'接替清单刚刚变了，还没有安装。请按现在的清单再看一次。')
  } catch (e) {
    if (connection.ended || el('modal').open) return
    modal('无法添加应用',explanation(e.code,e.info,{ context:'preview' }),[button('取消',close,'secondary')])
  } finally {
    if (mutationPhase === 'previewing') mutationPhase = 'idle'
    renderPacking()
    renderPending()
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
    const op = pendingOps.get(key)
    if (outstanding().get(key) === id && unfound && op?.local && op.requestId === id) {
      op.status = 'missing'
    } else if (outstanding().get(key) === id) {
      if (op?.requestId === id) op.status = 'delayed'
      else pendingOps.set(key, { requestId: id, local: false, status: 'delayed', command: null })
      if (error.code !== 'OFFLINE' && !isBusy() && !el('modal').open) report(error)
    }
  } finally {
    const op = pendingOps.get(key)
    if (op?.requestId === id && op.status === 'checking') {
      if (op.local) op.status = 'idle'
      else pendingOps.delete(key)
    }
  }
  await refresh()
}
async function query(onlyKey) {
  if (isBusy()) return
  const entries = [...outstanding()].filter(([key]) => (!onlyKey || onlyKey === key) && !isCheckingOp(key))
  if (!entries.length) return
  for (const [key,id] of entries) {
    const existing = pendingOps.get(key)
    if (existing?.requestId === id) existing.status = 'checking'
    else pendingOps.set(key, { requestId: id, local: false, status: 'checking', command: null })
  }
  renderPending()
  if (current === 'library') renderList()
  await Promise.all(entries.map(([key,id]) => queryOne(key,id)))
}
// R-10, S-4. The Host decides in the same exclusive update as execution: it voids the request only
// if it was never accepted and nothing is pending. If it was accepted first, its own receipt is
// the answer. After a void the person sees the current version and confirms again, or not.
async function reconfirm(key) {
  const op = pendingOps.get(key)
  if (isBusy() || !canReconfirm(key)) return
  const requestId = op.requestId, record = op.command
  mutationPhase = 'reconfirming'
  notice()
  renderPending()
  if (current === 'library') renderList()
  let receipt, code
  try {
    receipt = await api('void',{ key,change:record.change })
  } catch (e) {
    // STALE: the confirmation can no longer execute, since the revision never goes back.
    if (e.code !== 'STALE') {
      if (e.code === 'PENDING' && pendingOps.get(key)?.requestId === requestId) pendingOps.get(key).status = 'idle'
      report(e)
      return
    }
    code = 'STALE'
  } finally {
    if (mutationPhase === 'reconfirming') mutationPhase = 'idle'
    renderPending()
  }
  if (receipt && receipt.requestId === requestId && ['applied','failed'].includes(receipt.phase)) {
    completed(key,requestId,receipt,false,record.name)
    return refresh()
  }
  if (receipt && receipt.requestId === requestId && receipt.code === 'PENDING') {
    // Accepted after the window's query and still running: keep checking the original only.
    if (pendingOps.get(key)?.requestId === requestId) pendingOps.get(key).status = 'idle'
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
// R-79..R-81, R-85, R-114. Proxied page network request helper shared by main shell and detached window.
const forbiddenNetworkKeys = new Set(['url','headers','origin','host','proxy','credentials','redirect'])
const allowedNetworkKeys = new Set(['path','query','method','body','contentType','account','ifNoneMatch','queryId','variables'])
async function proxyNetworkCall(key, generation, leaseToken, data, signal) {
  const destination = data.text
  const opts = data.revision ?? {}
  if (typeof destination !== 'string' || !destination || !opts || typeof opts !== 'object' || Array.isArray(opts))
    throw failure('BAD_INPUT')
  for (const k of Object.keys(opts)) {
    if (forbiddenNetworkKeys.has(k) || !allowedNetworkKeys.has(k)) throw failure('BAD_INPUT')
  }
  const { path, query = null, method = 'GET', body = null, contentType = null, account = null, ifNoneMatch = null, queryId = null, variables = null } = opts
  if (typeof path !== 'string' || !path || typeof method !== 'string' ||
      (body !== null && typeof body !== 'string') ||
      (contentType !== null && typeof contentType !== 'string') ||
      (account !== null && (typeof account !== 'string' || !account)) ||
      (ifNoneMatch !== null && typeof ifNoneMatch !== 'string') ||
      (queryId !== null && (typeof queryId !== 'string' || !queryId)) ||
      (variables !== null && (typeof variables !== 'object' || Array.isArray(variables))) ||
      (query !== null && (typeof query !== 'object' || Array.isArray(query))))
    throw failure('BAD_INPUT')
  const payload = { key, generation, token: leaseToken, destination, path, method }
  if (query !== null) payload.query = query
  if (body !== null) payload.body = body
  if (contentType !== null) payload.contentType = contentType
  if (account !== null) payload.account = account
  if (ifNoneMatch !== null) payload.ifNoneMatch = ifNoneMatch
  if (queryId !== null) payload.queryId = queryId
  if (variables !== null) payload.variables = variables
  if (connection.ended) throw failure('UNAUTHORIZED')
  const headers = { 'X-Longe-Client':'ui', 'Content-Type':'application/json' }
  if (token) headers.Authorization = 'Bearer ' + token
  const timer = AbortSignal.timeout(35000)
  const combined = signal ? AbortSignal.any([signal, timer]) : timer
  let response, value
  try {
    response = await fetch('/api/network/request', {
      method: 'POST', credentials: 'omit', redirect: 'error', cache: 'no-store',
      headers, body: JSON.stringify(payload), signal: combined
    })
    value = await response.json()
  } catch {
    if (signal?.aborted) throw failure('NETWORK_CANCELLED')
    if (timer.aborted) throw failure('NETWORK_TIMEOUT')
    throw failure('OFFLINE')
  }
  if (connection.ended) throw failure('UNAUTHORIZED')
  if (!response.ok) {
    const code = value?.code || 'NETWORK_UNREACHABLE'
    const error = Object.assign(failure(code), { status: response.status, info: value?.detail })
    if (code === 'ACCOUNT_SIGNIN_REQUIRED') {
      readAccounts().catch(() => {})
      notifyPagesAccountChanged()
    }
    if (error.code === 'UNAUTHORIZED') {
      if (onUnauthorized) onUnauthorized(error)
      else stopped(error)
    }
    throw error
  }
  return value
}
// M19 #440 (R-115). The same path for a page in this window and one in its own.
// D-144 Q3. Looks for the local gh only because the owner just clicked; never on its own.
function githubMergeCheck(target) {
  if (!userActed()) throw failure('DENIED')
  const query = new URLSearchParams()
  for (const name of ['owner','repo','number','headSha'])
    if (target?.[name] != null) query.set(name, String(target[name]))
  return api('github/merge/gh-check?' + query)
}
async function runGitHubActionBridge(appKey, generation, leaseToken, action, input, signal) {
  if (typeof action !== 'string' || !action || !input || typeof input !== 'object' || Array.isArray(input))
    throw failure('BAD_INPUT')
  const res = await api('github/action/execute', {
    key: appKey, generation, token: leaseToken, action, input
  })
  if (res.phase === 'confirmation_required' && res.confirmation) {
    const ok = await confirmGitHubWrite(res.confirmation, signal)
    if (!ok) {
      await api('github/action/cancel', { ticketId: res.confirmation.ticketId }).catch(() => {})
      throw Object.assign(failure('GITHUB_CONFIRMATION_INVALID'), { detail: '你取消了本次 GitHub 发送确认。' })
    }
    return await api('github/action/confirm', {
      ticketId: res.confirmation.ticketId,
      expectedDigest: res.confirmation.digest
    })
  }
  return res
}

// A page can be visible, beside another one, or parked in the same window. Closing the
// page is the only navigation action that destroys it. Deactivation stops its authority.
let flushSeq = 0
// D-127. Ephemeral in-memory Web Locks presence guard (zero browser storage, immune to background-tab throttling).
function holdDraftPresence(key) {
  if (!navigator.locks?.request) return { ready: Promise.resolve(), release() {} }
  let releaseLock = null
  let released = false
  let markReady
  const ready = new Promise(r => { markReady = r })
  navigator.locks.request('longe:draft-open:' + key, { mode: 'shared' }, () => {
    markReady()
    if (released) return
    return new Promise(r => { releaseLock = r })
  }).catch(() => { markReady() })
  return {
    ready,
    release() {
      released = true
      if (releaseLock) { releaseLock(); releaseLock = null }
    }
  }
}
async function isAppOpenElsewhere(key, ownReady) {
  if (!navigator.locks?.query) return false
  try {
    if (ownReady) await ownReady
    const state = await navigator.locks.query()
    const lockName = 'longe:draft-open:' + key
    return (state.held || []).filter(item => item.name === lockName).length > 1
  } catch {
    return false
  }
}
// A-190. Track only a bounded Host request, never a promise supplied by the app.
function trackDraftWrite(page, operation, input, task) {
  if (operation !== 'draft' && !(operation === 'create' && typeof input?.initialDraft === 'string')) return task
  page.draftWrite = task
  const done = () => { if (page.draftWrite === task) page.draftWrite = null }
  task.then(done, done)
  return task
}
// R-103. Keep the revision on the Host side. A page may only replace a draft it
// read or wrote itself. Queue each page's calls so the next write sees its receipt.
function draftOperation(page, data) {
  const operation = data.operation.slice(6)
  const work = (page.draftQueue || Promise.resolve()).then(async () => {
    if (page.expired || connection.ended || !page.port) throw failure('DENIED')
    if (operation === 'read' && await isAppOpenElsewhere(page.key, page.draftPresence.ready))
      return { exists:false, payload:null, updatedAt:null }
    if (operation === 'write' && typeof data.text !== 'string') throw failure('BAD_INPUT')
    const request = api('draft', {
      ...page.lease, operation, payload:operation === 'write' ? data.text : null,
      expectedRevision:page.draftRevision ?? null
    })
    const value = await (operation === 'read' ? request : trackDraftWrite(page, 'draft', null, request))
    page.draftRevision = value.revision ?? null
    return value
  })
  page.draftQueue = work.catch(() => {})
  return work
}
function draftMessage(page, data) {
  if (data?.flushAck != null) page.flushWaiters?.get(data.flushAck)?.ack()
  else if (data?.flushReply != null) {
    page.flushWaiters?.get(data.flushReply)?.finish({
      saved:data.saved !== false, hasUnsaved:!!data.hasUnsaved, reason:data.reason || null
    })
  } else if (data?.draftState) page.lastKnownUnsaved = !!data.draftState.unsaved
  else if (data?.draftConflict) showDraftConflict(page, data.draftConflict)
  else if (data?.draftResolved) {
    page.conflictBanner.hidden = true
    page.conflictBanner.replaceChildren()
  } else if (data?.draftError) {
    const status = page.conflictBanner.querySelector('p')
    if (status) status.textContent = data.draftError
  } else return false
  return true
}
function settleFlushWaiters(page, result) {
  if (!page.flushWaiters) return
  for (const waiter of page.flushWaiters.values()) waiter.finish(result)
  page.flushWaiters.clear()
}
function askPageFlush(page, { closing = false } = {}) {
  const timeoutMs = 300, activeTimeoutMs = 1500
  if (!page.port) return Promise.resolve({ saved: !page.lastKnownUnsaved, hasUnsaved: !!page.lastKnownUnsaved, reason: 'OFFLINE' })
  return new Promise(resolve => {
    const reqId = ++flushSeq
    if (!page.flushWaiters) page.flushWaiters = new Map()
    let settled = false, acknowledged = false, waitedForWrite = false
    const onTimeout = () => {
      // A-190, A-192. A pending Host write is bounded by api() timeout, not a
      // failed handshake (even if debounce started it before flushAck arrived).
      // Wait for this one bounded API call and allow activeTimeoutMs for flushReply.
      // Native shutdown has a separate deadline and must get our result first.
      if (closing && !waitedForWrite && page.draftWrite && !page.expired) {
        waitedForWrite = true
        const delivered = () => { if (!settled) timer = setTimeout(onTimeout, activeTimeoutMs) }
        page.draftWrite.then(delivered, delivered)
        return
      }
      // Unresponsive page with no known unsaved edits closes cleanly; if edits were known unsaved, warn.
      finish(page.lastKnownUnsaved
        ? { saved: false, hasUnsaved: true, reason: 'TIMEOUT' }
        : { saved: true, hasUnsaved: false, reason: null })
    }
    let timer = setTimeout(onTimeout, timeoutMs)
    const finish = result => {
      if (settled) return
      settled = true
      clearTimeout(timer)
      page.flushWaiters?.delete(reqId)
      resolve(result)
    }
    const ack = () => {
      if (settled || acknowledged) return
      acknowledged = true
      clearTimeout(timer)
      timer = setTimeout(onTimeout, activeTimeoutMs)
    }
    page.flushWaiters.set(reqId, { finish, ack })
    try {
      page.port.postMessage({ flushDraft: reqId })
    } catch {
      finish(page.lastKnownUnsaved
        ? { saved: false, hasUnsaved: true, reason: 'OFFLINE' }
        : { saved: true, hasUnsaved: false, reason: null })
    }
  })
}
// D-127. Expose bounded flush hook for native macOS shell before Cmd+Q shutdown.
window.__longeFlushDrafts = async () => {
  const results = await Promise.all([...pages].map(page => askPageFlush(page)))
  return results.every(result => !result.hasUnsaved || result.saved)
}
window.addEventListener('pagehide', () => {
  for (const page of pages) {
    if (page.port && !page.expired) {
      try { page.port.postMessage({ flushDraft: 0 }) } catch {}
    }
  }
})
function releasePage(page) {
  settleFlushWaiters(page, { saved: true, hasUnsaved: false, reason: null })
  page.draftPresence?.release()
  page.networkAbort?.abort()
  dismissAuthority(page)
  page.wiring?.leave()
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
    page.draftPresence?.release()
    page.networkAbort?.abort()
    dismissAuthority(page)
    page.wiring?.leave()
    page.port?.postMessage({stopped:true})
    page.banner.hidden = connection.ended
    if (page===active) notice()
  }
}
function closePageNow(page) {
  if (!pages.has(page)) return
  const wasActive = active===page
  // Continue with the next tab, or the previous one at the end of the list.
  // Closing a main document should never take a visible companion out of its slot.
  const candidates = [...pages].filter(p=>p!==companion || !workspace.side)
  const index = candidates.indexOf(page)
  const neighbor = candidates[index+1] || candidates[index-1]
  if (page===companion) {
    sideRequest++
    companion = null
    workspace.showSide(false)
  }
  releasePage(page)
  if (!wasActive) draw()
  else if (neighbor) activate(neighbor)
  else navigate('library')
  el('title').focus({preventScroll:true})
}
// D-127, R-103. Flush temporary draft before closing and close directly with no modal.
// Only prompt when unpersisted input genuinely failed to save (storage paused, disconnected, expired or oversized).
async function requestClose(page) {
  if (isBusy() || !pages.has(page) || page.closing) return
  el('pagesMenu').hidePopover()
  let flushResult = { saved: true, hasUnsaved: false, reason: null }
  if (page.port) {
    page.closing = true
    try { flushResult = await askPageFlush(page, { closing:true }) }
    finally { page.closing = false }
  }
  if (!pages.has(page)) return
  if (!flushResult.hasUnsaved || flushResult.saved) {
    closePageNow(page)
    return
  }
  confirmDraftLoss(page, flushResult, () => closePageNow(page))
}
function confirmDraftLoss(page, flushResult, onClose) {
  const detail =
    flushResult.reason === 'DRAFT_CHANGED' ? '草稿已在另一扇窗口更新。' :
    flushResult.reason === 'STORAGE_PAUSED' ? '本机已暂停写入。' :
    flushResult.reason === 'DRAFT_TOO_LARGE' ? '内容超出了草稿容量。' :
    page.expired ? '应用已停止。' : connection.ended || flushResult.reason === 'OFFLINE' ? '连接已断开。' : ''
  const stay = button('留下',close,'primary')
  const uncertain = flushResult.reason === 'TIMEOUT'
  modal('「'+page.name+'」' + (uncertain ? '的草稿还未确认存好' : '有内容未能暂存'),[
    node('p',uncertain ? '现在关闭可能丢失刚输入的内容。可以留下来，稍后再试。'
      : detail + '现在关闭会丢失刚输入的内容。可以留下来，先复制一份。')
  ],[button('仍要关闭',() => {
    if (isBusy()) return
    close()
    onClose()
  },'secondary'),stay])
  stay.focus()
}
function showDraftConflict(page, conflict) {
  if (!page.conflictBanner) return
  const text = Object.values(conflict?.fields || {}).filter(v => typeof v === 'string' && v).join('\n\n')
  const copyBtn = button('复制草稿', async () => {
    if (!text) return
    try {
      await navigator.clipboard.writeText(text)
      copyBtn.textContent = '已复制草稿'
    } catch { notice('复制失败，请恢复到编辑区后手动复制。', true) }
  }, 'secondary')
  const actions = node('div', null, 'draftConflictActions')
  if (!conflict.restored) actions.append(button('恢复到编辑区', () => {
    page.port?.postMessage({ applyGenericDraft:true })
  }, 'primary'), copyBtn)
  actions.append(button('放弃草稿', () => {
    page.port?.postMessage({ discardGenericDraft:true })
  }, 'secondary'))
  const detail = conflict.restored ? '已恢复未保存的草稿。' : conflict.edited
    ? '此处已有新输入。恢复草稿会替换当前输入。' : '正式内容已在别处更新。可以恢复或复制之前的草稿。'
  page.conflictBanner.replaceChildren(node('p', detail), actions)
  page.conflictBanner.hidden = false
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
  const inSide = workspace.side && companion===page
  tab.classList.toggle('selected',active===page)
  tab.classList.toggle('inSide',inSide)
  const select = button(null,() => activate(page),'placeName')
  select.title = inSide ? name+'，在并排栏' : name
  select.append(glyph(page),node('span',name,'truncate'))
  mark(select,active===page)
  // D-124. Clearly badge the page currently visible in the side pane.
  if (inSide) {
    const tag = node('span',null,'sideTag')
    tag.append(icon('beside'),node('span','并排'))
    select.append(tag)
    select.setAttribute('aria-label',name+'，在并排栏')
  }
  tab.append(select)
  const canSide = !page.expired && !connection.ended && page!==active && !inSide
  if (showDetach && !page.expired && !connection.ended) {
    if (canSide) tab.append(namedIcon('pair','并排打开'+page.name,() => activate(page,true)))
    tab.append(namedIcon('detach','在新窗口打开'+page.name,() => detachPage(page)))
  } else if (!showDetach) {
    tab.oncontextmenu = e => {
      e.preventDefault()
      commandMenu(select, [
        ...(canSide ? [['并排打开', () => activate(page, true)]] : []),
        ...(!page.expired && !connection.ended ? [['在新窗口打开', () => detachPage(page)]] : []),
        ['关闭页面', () => requestClose(page)]
      ], 'start')
    }
  }
  tab.append(namedIcon('close','关闭'+name+'的页面',() => requestClose(page)))
  return tab
}
let pageSignature, documentNumber = 0
const displaysPage = (page,app) => page?.key===app.key && !page.expired
function sideCandidates(usable) {
  return usable.filter(app => !displaysPage(active,app) && !displaysPage(companion,app))
}
function focusSide(pulse = false) {
  const head = el('sideHead')
  el('sideTitle').focus({preventScroll:true})
  if (!pulse) return
  head.classList.remove('sidePulse')
  void head.offsetWidth
  head.classList.add('sidePulse')
  clearTimeout(sidePulseTimer)
  sidePulseTimer = setTimeout(() => head.classList.remove('sidePulse'), 600)
}
function exitSide() {
  // A newer user choice also cancels an in-flight first open, before a pane exists.
  sideRequest++
  if (!workspace.side && !companion) return
  companion = null
  workspace.showSide(false)
  renderPages()
}
function swapSideWithMain() {
  if (!companion || !pages.has(companion)) return
  const target = companion
  navigationId++
  sideRequest++
  if (active && pages.has(active)) {
    companion = active
  } else {
    companion = null
    workspace.showSide(false)
  }
  active = target
  current = 'surface'
  notice()
  draw()
  el('title').focus({preventScroll:true})
}
function renderPages() {
  if (!snapshot) return
  renderNavigation()
  const usable = connection.ended ? [] : snapshot.applications.filter(activeEntry)
  const side = workspace.side ? companion : null
  const choices = sideCandidates(usable)
  const hasPages = pages.size>0
  const opened = el('opened')
  const tabs = workspace.tabs && hasPages
  el('showPages').hidden = !hasPages
  el('pageCount').textContent = pages.size
  el('showPages').title = '已打开的页面，'+pages.size+' 个'
  el('showPages').setAttribute('aria-label',el('showPages').title)
  const toggleBtn = el('toggleSide')
  toggleBtn.hidden = !side && connection.ended
  toggleBtn.disabled = !side && !choices.length
  if (!side && choices.length > 1) toggleBtn.setAttribute('aria-haspopup','menu')
  else toggleBtn.removeAttribute('aria-haspopup')
  el('sideHead').hidden = !side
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
    // Skills R-12. Hiding an iframe does not change its document.visibilityState.
    const hidden = page!==active && page!==side
    if (page.pane.hidden && !hidden && !page.expired && usable.some(a => a.key===page.key && a.id==='ai.longe.jineng'))
      page.port?.postMessage({active:true})
    page.pane.hidden = hidden
    page.pane.dataset.slot = page===side?'side':'main'
  }
  // A background status refresh must not replace focused controls or scroll a tab list.
  const signature = JSON.stringify([current,workspace.side,workspace.tabs,
    usable.map(a=>[a.key,a.name,a.installation.generation]),
    [...pages].map(p=>[p.key,p.generation,p.expired,p===active,p===side])])
  syncChrome()
  if (pageSignature===signature) return
  pageSignature=signature
  const previous=transitions.anchor()
  opened.replaceChildren(...[...pages].map(p => tabFor(p,false)))
  el('pageList').replaceChildren(...[...pages].map(p => tabFor(p,true)))
  workspace.pagesChanged()
  syncChrome()
  transitions.show(active?.pane || el(current),side?.pane,previous)
  for (const id of ['toggleSide','sideGrip','hideSide'])
    el(id).setAttribute('aria-controls',side ? 'sideHead '+side.pane.id : 'sideHead')
  const title = el('sideTitle')
  title.title = side ? pageName(side) : ''
  if (side) title.replaceChildren(glyph(side),node('span',pageName(side),'truncate'))
  else title.textContent = '并排栏'
}
function toggleSide(visible) {
  if (!visible) {
    exitSide()
    return
  }
  pickSide(el('toggleSide'))
}
// D-124. A single candidate opens immediately only when starting a split.
function pickSide(trigger) {
  if (!snapshot || connection.ended) return
  const choices = sideCandidates(snapshot.applications.filter(activeEntry))
  const open = app => openApp(app,true).catch(report)
  if (!choices.length) return
  if (!companion && choices.length===1) return open(choices[0])
  commandMenu(trigger,choices.map(app => [app.name,() => open(app)]),'end')
}
function activate(page,side=false,keepRailFocus=false) {
  if (!pages.has(page)) return
  el('pagesMenu').hidePopover()
  workspace.dismissDrawer(!side && keepRailFocus)
  if (side) {
    if (active===page) return
    sideRequest++
    companion = page
    workspace.showSide(true)
  } else {
    // D-124 (1A). Clicking an app already open in the side pane focuses & highlights it in place instead of swapping.
    if (workspace.side && companion===page) {
      // A click on the current document supersedes a pending replacement.
      sideRequest++
      focusSide(true)
      return
    }
    navigationId++
    active = page
    current = 'surface'
    notice()
  }
  draw()
  if (side) focusSide(false)
  else if (!keepRailFocus) el('title').focus({preventScroll:true})
}
// D-117 / S-97. Resolve both endpoints from Host state, then relay the original offer exactly once.
async function prepareReaderOffer(reader) {
  const live=()=>pages.has(reader) && !reader.expired && (reader===active || reader===companion)
  const dialog=el('modal')
  const closed=()=>new Promise(resolve=>dialog.addEventListener('close',resolve,{once:true}))
  const desk=homeApp()
  if (!desk) return false
  async function ensureWire(user,provider,name) {
    const find=async()=>{
      const view=await api('wiring')
      const matches=view.rows.filter(row=>row.user.key===user && row.interface===name)
      return matches.find(row=>row.provider?.key===provider) || matches[0]
    }
    const connected=row=>row?.provider?.key===provider && ['OK','NO_APP','PROVIDER_STOPPED'].includes(row.code)
    const row=await find()
    if (connected(row)) return row
    const candidate=row?.candidates.find(c=>c.key===provider)
    if (!live() || !candidate || !wirings.promptConnection(row,candidate)) return null
    await closed()
    const updated=await find()
    return connected(updated) ? updated : null
  }
  const ask=await ensureWire(reader.key,desk.key,'ai.longe.workbench.ask@1')
  if (!ask || !live()) return false
  if (!await ensureWire(desk.key,reader.key,'longe.resource.read@1') || !live()) return false
  if (ask.code==='OK') return true
  if (dialog.open || isBusy()) return false
  let approved=false
  modal('打开工作台并交材料？',[node('p','材料会放进工作台输入区，核对后由你发送。')],[
    button('取消',close,'secondary'),
    button('打开工作台并交材料',()=>{ approved=true; close() },'primary')
  ])
  await closed()
  if (!approved || !live()) return false
  await openApp(desk,reader===active)
  const until=Date.now()+30000
  while (live() && Date.now()<until) {
    const view=await api('wiring')
    if (view.rows.some(row=>row.user.key===reader.key && row.provider?.key===desk.key &&
        row.interface==='ai.longe.workbench.ask@1' && row.code==='OK')) return live()
    await new Promise(resolve=>setTimeout(resolve,250))
  }
  return false
}

async function openApp(app,side=false,startNew=false,keepRailFocus=false) {
  if (isBusy() || waiting(app)) return
  const seq = side ? ++sideRequest : ++navigationId
  const outdated = () => seq!==(side ? sideRequest:navigationId)
  const existing = () => [...pages].find(p=>!p.expired && p.key===app.key &&
    p.generation===app.installation.generation)
  const shown = existing()
  if (shown) return activate(shown,side,keepRailFocus && railKeys.held)
  let payload
  try { payload = await api('open/'+app.key) }
  catch (error) { if (!outdated()) throw error;return }
  if (outdated()) return
  const same = existing()
  if (same) return activate(same,side,keepRailFocus && railKeys.held)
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
  const conflictBanner = node('div',null,'draftConflict')
  conflictBanner.setAttribute('role','status')
  conflictBanner.hidden = true
  pane.hidden = true
  const nonce = nextId()
  const target = { key:app.key, name:app.name, generation:payload.generation,pane,banner,conflictBanner,
    draftPresence:holdDraftPresence(app.key),
    networkAbort:new AbortController(),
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
      if (data?.pointer === true) {
        hideRailTooltip()
        if (data.press === true && !target.expired && (target === active || target === companion))
          dismissPopoversOnFramePress()
        return
      }
      if (draftMessage(target, data)) return
      if (data?.blank === true && target === homePage() && !target.expired) {
        if (target.tutorial) dismissAuthority(target)
        delete target.pendingDraft
        target.tutorial = false
        target.panelSummary = null
        rightPanel.setSummary(null)
        rightPanel.setTrace(null)
        if (target.selected !== null) {
          target.selected = null
          // D-33. An answer asked for before the page went blank must not bring back what it left.
          target.moved = target.asked || 0
          renderNavigation()
        }
        syncChrome()
        return
      }
      if (data?.rail === 'search' && target === homePage() && target === active && !target.expired) return findSessions()
      if (data?.desk === 'agents' && target === homePage() && target === active && !target.expired) {
        deskband.addAgent().catch(report)
        return
      }
      if (typeof data?.openProvider === 'string' && /^[a-f0-9]{64}$/.test(data.openProvider) &&
          target === homePage() && target === active && !target.expired) {
        const provider = snapshot?.applications?.find(a => a.key === data.openProvider && a.installation?.state === 'active')
        if (provider) openApp(provider, true).catch(report)
        return
      }
      if (data?.openShiyeMigration === true && app.id === 'ai.longe.biji' &&
          snapshot?.bundled?.some(item => item.key === target.key) && target === active && !target.expired) {
        openShiyeMigrationModal(target).catch(report)
        return
      }
      if (data?.calendarChanged === true && !target.expired &&
          (target === homePage() || (app.id === 'ai.longe.rili' && snapshot?.bundled?.some(item => item.key === target.key)))) {
        refreshCalendarAlert().catch(() => {})
        if (target === homePage()) notifyBundledCalendar({ calendarUpdated: true })
        return
      }
      if (data?.panel && isAllowedSandboxPanelSlot(data.panel) && target === homePage() && target === active && !target.expired) {
        rightPanel.openKind(data.panel, data.panelOptions && typeof data.panelOptions === 'object' ? data.panelOptions : {})
        return
      }
      // R-23, D-96. The page asks before it takes the keyboard back. Someone may be typing in the terminal or
      // another field here, choosing from a menu or working the rail from the keyboard, and the next keys
      // would land in the conversation. Enter there sends the draft.
      if (data?.focus === true) {
        if (target === homePage() && target === active && !target.expired && !settingsPage?.openState && !document.querySelector('dialog[open],:popover-open') &&
            !document.activeElement?.closest('input,textarea,[contenteditable],#projectPanel') && !railKeys.held) {
          // Move focus to the frame synchronously so a late focus message cannot steal focus back from the rail (#147).
          target.pane.querySelector('iframe')?.focus({preventScroll:true})
          target.port.postMessage({selection:{action:'focus'}})
        }
        return
      }
      // D-142. An explicit null clears the panel, so the previous conversation never stays on show.
      if (data && typeof data === 'object' && 'panelTrace' in data && typeof data.panelTrace === 'object' && target === homePage() && !target.expired) {
        rightPanel.setTrace(data.panelTrace)
        return
      }
      if (data?.panelSummary && typeof data.panelSummary === 'object' && target === homePage() && !target.expired) {
        target.panelSummary = data.panelSummary
        rightPanel.setSummary(data.panelSummary)
        wakeAdopt?.()
        syncChrome()
        return
      }
      if (target.expired) return
      const reply = result => {
        if (pages.has(target) && !target.expired) target.port.postMessage({ id:data.id,...result })
        if (data?.operation === 'wiring' && data?.text?.interface === 'longe.note.capture@1' &&
            result?.value && (result.value.status === 'created' || result.value.status === 'updated')) {
          const shiyeApp = snapshot?.applications?.find(a => a.id === 'ai.longe.biji' && snapshot?.bundled?.some(b => b.key === a.key))
          const shiyePage = shiyeApp ? [...pages].find(p => p.key === shiyeApp.key && !p.expired) : null
          shiyePage?.port?.postMessage({ noteCaptured: { pointer: result.value.pointer, passive: true } })
        }
      }
      if (data?.operation==='wiring' && data.text?.interface==='ai.longe.workbench.ask@1' &&
          data.text.operation==='offer' && !data.revision && app.id==='ai.dengxia.reader' &&
          (target===active || target===companion) && userActed()) {
        try {
          if (!await prepareReaderOffer(target)) return reply({value:{accepted:false,reason:'UNAVAILABLE'}})
        } catch (error) { return reply({error:error.code || 'UNAVAILABLE'}) }
      }
      if (relayWiring(target.wiring,data,reply)) return
      if (!Number.isSafeInteger(data?.id)) return
      const operation = data.operation
      if (operation==='createSkill' || operation==='previewSkill' || operation==='openReviewedSkill') {
        if ((target!==active && target!==companion) || target.pane.hidden || !userActed() || document.querySelector('dialog[open]'))
          return reply({error:'DENIED'})
        try {
          await openSkillView(target,operation,data.text)
          reply({value:{ok:true}})
        } catch (e) { reply({error:e.code || 'UNAVAILABLE'}) }
        return
      }
      if (operation==='storage') {
        if (target !== homePage()) return reply({error:'DENIED'})
        if (data.text==='recheck') {
          if (!userActed()) return reply({error:'DENIED'})
          try { reply({value:brief(await storage.recheck())}) }
          catch (e) { reply({error:e.code || 'OFFLINE'}) }
        } else {
          if (data.text==='details') openStorage(el('openSettings'),false)
          else if (data.text==='cleanup') openStorage(el('openSettings'),true)
          reply({value:null})
        }
        return
      }
      if (operation==='replayMaterial') {
        if (target!==homePage() || target.expired) return reply({error:'DENIED'})
        const {session,uri,acceptedSeq,open}=data.text||{}
        const visible=()=>target===active||target===companion
        if (open && (!visible() || !userActed())) return reply({error:'DENIED'})
        if (!Number.isSafeInteger(acceptedSeq)) return reply({error:'BAD_INPUT'})
        try {
          const res=await api('references/resolve',{key:target.key,generation:target.generation,token:payload.token,session,uri,acceptedSeq})
          if (res.status!=='card' || target.expired) return reply({value:false})
          if (open) {
            if (!visible()) return reply({value:false})
            const result=await handleOpenReference(uri,target)
            return reply({value:result.ok})
          }
          reply({value:true})
        } catch { reply({value:false}) }
        return
      }
      if (operation==='surfaceCopy') {
        const current=()=>target===homePage() && !target.expired && (target===active || target===companion) &&
          target.selected===data.text?.session
        if (!current() || !userActed()) return reply({error:'DENIED'})
        try { reply({value:await surfaceCopies.copy(data.text,current)}) }
        catch (error) { reply({error:error.code||'UNAVAILABLE'}) }
        return
      }
      if (operation==='noteCapture') {
        if (target !== homePage() || target.expired) return reply({error:'DENIED'})
        const session = data.text?.session, answerSeq = data.text?.answerSeq
        if (typeof session !== 'string' || !/^[a-f0-9]{32}$/.test(session) || !Number.isSafeInteger(answerSeq) || answerSeq <= 0)
          return reply({error:'BAD_INPUT'})
        try { reply({value:await handleNoteCapture(session,answerSeq)}) }
        catch (e) { reply({error:e.code || 'UNAVAILABLE', ...(typeof e.detail === 'string' && e.detail ? {detail:e.detail} : {})}) }
        return
      }
      if (operation==='calendarFootprint' || operation==='calendarVibeStatus' || operation==='calendarVibeQuery' || operation==='calendarOpenGithubUrl' || operation==='calendarSaveToMemory' || operation==='calendarDistillWithAgent' || operation==='calendarOpenSession' || operation==='calendarExportIcs' || operation==='calendarOpenLedgerSubscription') {
        const isBundledCalendar = app.id === 'ai.longe.rili' && snapshot?.bundled?.some(item => item.key === target.key)
        if (target.expired || !isBundledCalendar) return reply({error:'DENIED'})
        if (operation === 'calendarFootprint') {
          const date = typeof data.text?.date === 'string' ? data.text.date.trim() : ''
          if (!/^20\d{2}-\d{2}-\d{2}$/.test(date)) return reply({error:'BAD_INPUT'})
          try { reply({value:await api('calendar/footprint?date=' + encodeURIComponent(date))}) }
          catch (e) { reply({error:e.code || 'UNAVAILABLE'}) }
          return
        }
        if (operation === 'calendarVibeStatus') {
          if (target !== active && target !== companion) return reply({error:'DENIED'})
          try { reply({value:await api('calendar/vibe/status')}) }
          catch (e) { reply({error:e.code || 'UNAVAILABLE'}) }
          return
        }
        if (operation === 'calendarVibeQuery') {
          if (target !== active && target !== companion) return reply({error:'DENIED'})
          const payload = data.text && typeof data.text === 'object' ? data.text : null
          const date = typeof payload?.date === 'string' ? payload.date.trim() : ''
          if (!/^20\d{2}-\d{2}-\d{2}$/.test(date)) return reply({error:'BAD_INPUT'})
          try { reply({value:await api('calendar/vibe/query', payload)}) }
          catch (e) { reply({error:e.code || 'UNAVAILABLE', ...(typeof e.detail === 'string' && e.detail ? {detail:e.detail} : {})}) }
          return
        }
        if ((target !== active && target !== companion) || !userActed()) return reply({error:'DENIED'})
        if (operation === 'calendarOpenGithubUrl') {
          const url = typeof data.text?.url === 'string' ? data.text.url.trim() : ''
          if (!/^https:\/\/github\.com\//.test(url) || url.length > 2048) return reply({error:'BAD_INPUT'})
          try { reply({value:await api('calendar/vibe/open', { url })}) }
          catch (e) { reply({error:e.code || 'UNAVAILABLE'}) }
          return
        }
        if (operation === 'calendarExportIcs') {
          const text = typeof data.text?.text === 'string' ? data.text.text : ''
          if (!text || text.length > 2 * 1024 * 1024 || !text.startsWith('BEGIN:VCALENDAR')) return reply({error:'BAD_INPUT'})
          const rawName = typeof data.text?.name === 'string' ? data.text.name.replace(/[^a-zA-Z0-9._-]/g, '') : ''
          const fileName = rawName.endsWith('.ics') && rawName.length <= 64 ? rawName : 'longe-calendar.ics'
          save(new Blob([text], { type: 'text/calendar;charset=utf-8' }), fileName)
          return reply({value:{ ok:true }})
        }
        if (operation === 'calendarOpenSession') {
          const sid = typeof data.text?.sessionId === 'string' ? data.text.sessionId.trim() : ''
          if (!/^[a-f0-9]{32}$/.test(sid)) return reply({error:'BAD_INPUT'})
          const wb = homePage()
          if (wb && !wb.expired) {
            activate(wb)
            wb.port?.postMessage({ selection:{ action:'open', session:sid } })
            return reply({value:{ ok:true }})
          }
          return reply({error:'UNAVAILABLE'})
        }
        if (operation === 'calendarSaveToMemory') {
          try { reply({value:await handleCalendarSaveToMemory(data.text || {}, target)}) }
          catch (e) { reply({error:e.code || 'UNAVAILABLE', ...(typeof e.detail === 'string' && e.detail ? {detail:e.detail} : {})}) }
          return
        }
        if (operation === 'calendarDistillWithAgent') {
          try { reply({value:await handleCalendarDistillWithAgent(data.text || {})}) }
          catch (e) { reply({error:e.code || 'UNAVAILABLE', ...(typeof e.detail === 'string' && e.detail ? {detail:e.detail} : {})}) }
          return
        }
        if (operation === 'calendarOpenLedgerSubscription') {
          if ((target !== active && target !== companion) || !userActed()) return reply({error:'DENIED'})
          const subId = typeof data.text?.subscriptionId === 'string' ? data.text.subscriptionId.trim() : ''
          if (subId.length > 80 || /[\u0000-\u001f\u007f]/.test(subId)) return reply({error:'BAD_INPUT'})
          const ledgerApp = bundledLedgerApp()
          if (!ledgerApp || !ledgerApp.running) return reply({error:'UNAVAILABLE'})
          try {
            await openApp(ledgerApp)
            notifyBundledLedger({ openSubscription: subId })
            reply({value:{ ok:true }})
          } catch (e) {
            reply({error:e.code || 'UNAVAILABLE'})
          }
          return
        }
      }
      if (operation==='ledgerCalendarStatus' || operation==='ledgerCalendarSync' || operation==='ledgerOpenCalendar') {
        const isBundledLedger = app.id === 'ai.longe.zhangben' && snapshot?.bundled?.some(item => item.key === target.key)
        if (target.expired || !isBundledLedger) return reply({error:'DENIED'})
        if (operation === 'ledgerCalendarStatus') {
          try { reply({value:await api('ledger/calendar/status')}) }
          catch (e) { reply({error:e.code || 'UNAVAILABLE'}) }
          return
        }
        if (operation === 'ledgerCalendarSync') {
          const payload = data.text && typeof data.text === 'object' ? data.text : null
          if (!payload || !Array.isArray(payload.items)) return reply({error:'BAD_INPUT'})
          try {
            const res = await api('ledger/calendar/sync', { items: payload.items })
            scheduleCalendarAlertRefresh()
            notifyBundledCalendar({ refresh: true })
            reply({value:res})
          } catch (e) {
            reply({error:e.code || 'UNAVAILABLE', ...(typeof e.detail === 'string' && e.detail ? {detail:e.detail} : {})})
          }
          return
        }
        if ((target !== active && target !== companion) || !userActed()) return reply({error:'DENIED'})
        const date = typeof data.text?.date === 'string' ? data.text.date.trim() : ''
        if (date && !/^20\d{2}-\d{2}-\d{2}$/.test(date)) return reply({error:'BAD_INPUT'})
        const cal = bundledCalendarApp()
        if (!cal || !cal.running) return reply({error:'UNAVAILABLE'})
        try {
          await openApp(cal)
          notifyBundledCalendar(date ? { openDate: date } : { openToday: true })
          reply({value:{ ok:true }})
        } catch (e) {
          reply({error:e.code || 'UNAVAILABLE'})
        }
        return
      }
      if (operation==='calendarResolveReminder') {
        if (target !== homePage() || target.expired) return reply({error:'DENIED'})
        if ((target !== active && target !== companion) || !userActed()) return reply({error:'DENIED'})
        const remId = typeof data.text?.id === 'string' ? data.text.id.trim() : ''
        const act = data.text?.action
        if (!remId || !['accept','dismiss'].includes(act)) return reply({error:'BAD_INPUT'})
        try {
          const res = await api('calendar/reminder/resolve', { id:remId, action:act })
          refreshCalendarAlert().catch(() => {})
          notifyBundledCalendar({ reminderResolved:{ id:remId, action:act, status:res.status } })
          reply({value:res})
        } catch (e) {
          reply({error:e.code || 'UNAVAILABLE', ...(typeof e.detail === 'string' && e.detail ? {detail:e.detail} : {})})
        }
        return
      }
      if (operation==='noteSubanAgents' || operation==='saveNoteSubanAgent' || operation==='typesetNoteSuban') {
        const isBundledShiye = app.id === 'ai.longe.biji' && snapshot?.bundled?.some(item => item.key === target.key)
        if (target.expired || !isBundledShiye) return reply({error:'DENIED'})
        if (operation === 'noteSubanAgents') {
          try { reply({value:await api('shiye/suban/agents')}) }
          catch (e) { reply({error:e.code || 'UNAVAILABLE', detail:typeof e.info === 'string' && e.info ? e.info : message(e.code || 'UNAVAILABLE')}) }
          return
        }
        if ((target !== active && target !== companion) || !userActed()) return reply({error:'DENIED'})
        try {
          if (operation === 'saveNoteSubanAgent') {
            const p = data.text && typeof data.text === 'object' ? data.text : {}
            const body = {}
            if (typeof p.selectAgentId === 'string' && p.selectAgentId.trim()) body.selectAgentId = p.selectAgentId.trim()
            if (p.clearRecent === true) body.clearRecent = true
            if (typeof p.autoRunOnPick === 'boolean') body.autoRunOnPick = p.autoRunOnPick
            reply({value:await api('shiye/suban/agent-preference', body)})
          } else {
            const p = data.text && typeof data.text === 'object' ? data.text : {}
            const bookId = typeof p.bookId === 'string' ? p.bookId.trim() : ''
            const noteId = typeof p.noteId === 'string' ? p.noteId.trim() : ''
            if (!/^[A-Za-z0-9_-]{1,80}$/.test(bookId) || !/^[A-Za-z0-9_-]{1,80}$/.test(noteId))
              return reply({error:'BAD_INPUT'})
            const body = { bookId, noteId }
            if (typeof p.agentId === 'string' && p.agentId.trim()) body.agentId = p.agentId.trim()
            if (typeof p.profileHint === 'string' && p.profileHint.trim()) body.profileHint = p.profileHint.trim()
            reply({value:await api('shiye/suban/typeset', body)})
          }
        } catch (e) {
          reply({error:e.code || 'UNAVAILABLE', detail:typeof e.info === 'string' && e.info ? e.info : message(e.code || 'UNAVAILABLE')})
        }
        return
      }
      if (operation==='typesetStatus' || operation==='typesetManuscript' || operation==='revokeTypesetConsent' || operation==='typesetSetup') {
        const isBundledShiye = app.id === 'ai.longe.biji' && snapshot?.bundled?.some(item => item.key === target.key)
        const isWorkbench = target === homePage()
        if (target.expired || (!isBundledShiye && !isWorkbench)) return reply({error:'DENIED'})
        const manuscriptId = data.text?.manuscriptId
        if (typeof manuscriptId !== 'string' || !/^ms_[A-Za-z0-9_-]{1,76}$/.test(manuscriptId))
          return reply({error:'BAD_INPUT'})
        if (operation === 'typesetStatus') {
          try { reply({value:await api('shiye/typeset/status', { manuscriptId })}) }
          catch (e) { reply({error:e.code || 'UNAVAILABLE', detail:message(e.code || 'UNAVAILABLE')}) }
          return
        }
        if ((target !== active && target !== companion) || !userActed()) return reply({error:'DENIED'})
        try {
          if (operation === 'typesetSetup') {
            reply({value:await handleTypesetSetup(manuscriptId, data.text?.mode || 'all')})
          } else if (operation === 'revokeTypesetConsent') {
            reply({value:await handleRevokeTypesetConsent(manuscriptId)})
          } else {
            if (!isBundledShiye) return reply({error:'DENIED'})
            reply({value:await handleTypesetManuscript(manuscriptId)})
          }
        } catch (e) {
          reply({error:e.code || 'UNAVAILABLE', detail:message(e.code || 'UNAVAILABLE')})
        }
        return
      }
      if (operation==='publishManuscript' || operation==='reconcilePublish' || operation==='changePublishGroups' || operation==='withdrawPublish') {
        const isBundledShiye = app.id === 'ai.longe.biji' && snapshot?.bundled?.some(item => item.key === target.key)
        if (target.expired || !isBundledShiye) return reply({error:'DENIED'})
        const manuscriptId = data.text?.manuscriptId
        if (typeof manuscriptId !== 'string' || !/^ms_[A-Za-z0-9_-]{1,76}$/.test(manuscriptId))
          return reply({error:'BAD_INPUT'})
        if ((target !== active && target !== companion) || !userActed()) return reply({error:'DENIED'})
        try {
          if (operation === 'publishManuscript') {
            const action = data.text?.action === 'publish_only' ? 'publish_only' : 'submit_and_publish'
            reply({value:await handlePublishManuscript(manuscriptId, action)})
          } else if (operation === 'reconcilePublish') {
            reply({value:await handleReconcilePublish(manuscriptId)})
          } else if (operation === 'changePublishGroups') {
            reply({value:await handleChangePublishGroups(manuscriptId)})
          } else {
            reply({value:await handleWithdrawPublish(manuscriptId)})
          }
        } catch (e) {
          reply({error:e.code || 'UNAVAILABLE', detail:typeof e.info === 'string' && e.info ? e.info : message(e.code || 'UNAVAILABLE')})
        }
        return
      }
      if (operation==='openReference') {
        if (target.expired || typeof data.text !== 'string' || !data.text) return reply({error:'BAD_INPUT'})
        // R-87. Navigation follows a user's click on a page they can see; a page alone can neither steal the view nor probe installed applications.
        if ((target !== active && target !== companion) || !userActed()) return reply({error:'DENIED'})
        try { reply({value:await handleOpenReference(data.text,target)}) }
        catch (e) { reply({error:e.code || 'UNAVAILABLE', ...(typeof e.detail === 'string' && e.detail ? {detail:e.detail} : {})}) }
        return
      }
      if (operation==='service' || operation==='authority') {
        // Input events do not cross a frame boundary. Settle the rail when
        // the workbench starts work; initial reads and polling are not edits.
        if (target===homePage() && !['list','snapshot','pending','files','find'].includes(data.text)) season.settle()
        try { reply({value:await scoped(target,payload,data)}) }
        catch(e) { reply({error:e.code || 'DENIED', ...(typeof e.info === 'string' && e.info ? {detail:e.info} : {})}) }
        return
      }
      if (operation==='network') {
        try {
          const value = await proxyNetworkCall(target.key,target.generation,payload.token,data,target.networkAbort.signal)
          if (pages.has(target) && !target.expired) reply({ value })
        } catch (error) {
          if (error.code === 'NETWORK_CANCELLED' && !runningVersion(target)) expirePages()
          reply({ error:error.code || 'NETWORK_UNREACHABLE', detail:message(error.code || 'NETWORK_UNREACHABLE') })
        }
        return
      }
      if (operation==='accountStatus') {
        const slot = data.text
        if (typeof slot !== 'string' || !slot) return reply({ error:'BAD_INPUT', detail:message('BAD_INPUT') })
        try {
          const value = await api('accounts/status',{ key:target.key,generation:target.generation,token:payload.token,slot })
          if (pages.has(target) && !target.expired) reply({ value })
        } catch (error) {
          if (error.code === 'NETWORK_CANCELLED' && !runningVersion(target)) expirePages()
          reply({ error:error.code || 'DENIED', detail:message(error.code || 'DENIED') })
        }
        return
      }
      if (operation==='draft.read' || operation==='draft.write' || operation==='draft.clear') {
        if (target.expired || connection.ended) return reply({ error:'DENIED' })
        try {
          reply({ value:await draftOperation(target, data) })
        } catch (error) {
          if (error.code === 'DENIED' && !runningVersion(target)) expirePages()
          reply({ error:error.code || 'UNAVAILABLE' })
        }
        return
      }
      // R-115. Write records name repositories and accounts; only the bundled GitHub page may ask for them.
      if (['githubAction','githubReconcile','githubPending','githubMergeCheck','githubOpenUrl'].includes(operation) &&
          !(app.id === 'ai.longe.github' && snapshot?.bundled?.some(item => item.key === target.key)))
        return reply({ error:'DENIED', detail:message('DENIED') })
      if (operation==='githubOpenUrl') {
        if ((target !== active && target !== companion) || !userActed())
          return reply({ error:'DENIED', detail:message('DENIED') })
        const url = typeof data.text === 'string' ? data.text.trim() : ''
        if (!/^https:\/\/github\.com\//.test(url) || url.length > 2048)
          return reply({ error:'BAD_INPUT', detail:message('BAD_INPUT') })
        try {
          const value = await api('calendar/vibe/open', { url })
          if (pages.has(target) && !target.expired) reply({ value })
        } catch (error) {
          const code = error.code || 'UNAVAILABLE'
          reply({ error:code, detail:message(code) })
        }
        return
      }
      if (operation==='githubAction') {
        try {
          const value = await runGitHubActionBridge(target.key, target.generation, payload.token, data.text, data.revision, target.networkAbort.signal)
          if (pages.has(target) && !target.expired) reply({ value })
        } catch (error) {
          const code = error.code || 'BAD_INPUT'
          reply({ error:code, detail:error.detail || message(code), info:error.info })
        }
        return
      }
      if (operation==='githubReconcile') {
        const recordId = data.text
        if (typeof recordId !== 'string' || !recordId) return reply({ error:'BAD_INPUT', detail:message('BAD_INPUT') })
        try {
          const value = await api('github/action/reconcile', { recordId })
          if (pages.has(target) && !target.expired) reply({ value })
        } catch (error) {
          const code = error.code || 'BAD_INPUT'
          reply({ error:code, detail:message(code) })
        }
        return
      }
      if (operation==='githubMergeCheck') {
        try { reply({ value:await githubMergeCheck(data.text) }) }
        catch (error) { reply({ error:error.code || 'DENIED', detail:message(error.code || 'DENIED') }) }
        return
      }
      if (operation==='githubPending') {
        try {
          const value = await api('github/action/pending')
          if (pages.has(target) && !target.expired) reply({ value })
        } catch (error) {
          const code = error.code || 'DENIED'
          reply({ error:code, detail:message(code) })
        }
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
        if (edit) {
          if (!isDetachedWindow) deskband.saved(target.key)
          changes.postMessage({ type:'saved',key:target.key })
        }
      } catch (error) { reply({ error:error.code || 'DENIED' }) }
    }
    frame.contentWindow.postMessage({ bind:nonce },'*',[channel.port2])
    // Deactivation can win the race with the frame's first binding message.
    if (target.expired) target.port.postMessage({stopped:true})
    else {
      if (payload.wired) target.wiring = wiring.attend(target.lease,request => target.port.postMessage({request}))
      syncChrome()
      if (target===homePage() && preferences.revision>=0) target.port.postMessage({preferences:sandboxPreferences()})
      if (target===homePage() && storage.current) target.port.postMessage({storage:brief(storage.current)})
      if (app.id === 'ai.longe.biji' && snapshot?.bundled?.some(item => item.key === target.key))
        syncShiyeMigrationSignal(target).catch(() => {})
      if (target.pendingSelection) {
        const pendingSelection = target.pendingSelection
        delete target.pendingSelection
        deliverSelection(target,pendingSelection)
      }
      if (target.pendingReference) {
        const pendingReference = target.pendingReference
        delete target.pendingReference
        deliverReference(target,pendingReference)
      }
      if (target.pendingCalendarUpdated) {
        const pendingCalendarUpdated = target.pendingCalendarUpdated
        delete target.pendingCalendarUpdated
        try { target.port.postMessage({ calendarUpdated: pendingCalendarUpdated }) } catch {}
      }
      if (target.pendingLedgerFocus) {
        const pendingLedgerFocus = target.pendingLedgerFocus
        delete target.pendingLedgerFocus
        try { target.port.postMessage({ ledgerFocus: pendingLedgerFocus }) } catch {}
      }
    }
  }
  window.addEventListener('message',target.bind)
  let frameLoads = 0
  frame.addEventListener('load',() => {
    if (++frameLoads <= 1 || !pages.has(target)) return
    target.wiring?.leave()
    target.wiring = null
    target.port?.close()
    target.port = null
  })
  const selfIdentity = app.id && app.installation?.fingerprint ? app.id + '@' + app.installation.fingerprint : ''
  frame.srcdoc = applicationDocument(payload.html,nonce,false,startNew,app.key===snapshot.home?.key,selfIdentity,app.key===snapshot.home?.key)
  pane.append(banner,conflictBanner,frame)
  el('surface').append(pane)
  activate(target,side,keepRailFocus && railKeys.held)
}
// Skills R-10. Only the signed pair can open these views. The workbench gets its own
// live selection ticket. A return trip reads the exact proposal from the owner journal.
async function openSkillView(source,operation,input) {
  const library = snapshot.applications.find(a => a.id==='ai.longe.jineng' && snapshot.bundled.some(b => b.key===a.key))
  const creating = operation==='createSkill'
  if (creating ? !library || source.key!==library.key || source.generation!==library.installation.generation : source!==homePage())
    throw failure('DENIED')
  if (!library || !activeEntry(library)) throw failure('UNAVAILABLE')
  let destination,selection
  if (creating) {
    if (!homeApp() && snapshot.home?.action==='prepare') await launchHome()
    destination = homeApp()
    if (!destination) throw failure('UNAVAILABLE')
    selection = {action:'createSkill',provider:library.id+'@'+library.installation.fingerprint}
  } else {
    const {session,seq} = input || {}
    if (typeof session!=='string' || !/^[a-f0-9]{32}$/.test(session) || session!==source.selected || !Number.isSafeInteger(seq) || seq<=0)
      throw failure('BAD_INPUT')
    const journal = await api('service',{...source.lease,operation:'snapshot',input:{session,after:seq-1}})
    const entry = journal.history?.[0]
    if (entry?.seq!==seq) throw failure('BAD_INPUT')
    if (operation==='openReviewedSkill') {
      // R-13. The page can point only to a finding in this session. Never resolve caller-supplied paths.
      const index = input.index
      if (entry.item.kind!=='skillReviewed' || !Number.isSafeInteger(index) || index<0) throw failure('BAD_INPUT')
      const row = entry.item.skillReview?.findings?.[index]
      if (!row || !/^[a-f0-9]{64}$/.test(row.id) || !/^[a-f0-9]{64}$/.test(row.digest)) throw failure('BAD_INPUT')
      selection = {action:'locateSkill',id:row.id,digest:row.digest}
    } else {
      const markdown = entry.item.skillProposal?.markdown
      if (entry.item.kind!=='skillProposed' || typeof markdown!=='string' || !markdown || new TextEncoder().encode(markdown).length>12*1024)
        throw failure('BAD_INPUT')
      selection = {action:'previewSkill',markdown}
    }
    const wiring = await api('wiring')
    if (!wiring.rows.some(r => r.interface==='ai.longe.skills.library@1' && r.user.key===source.key && r.provider?.key===library.key && r.code==='OK'))
      throw failure('REVOKED')
    if (source.selected!==session || source!==homePage() || source.pane.hidden) throw failure('STALE')
    destination = library
  }
  if (!pages.has(source) || source.expired) throw failure('STALE')
  await openApp(destination)
  const page = active
  if (!page || page.expired || page.key!==destination.key || page.generation!==destination.installation.generation || source.expired || !pages.has(source))
    throw failure('UNAVAILABLE')
  if (page.port) page.port.postMessage({selection})
  else page.pendingSelection = selection
}
// M15 #334 (S-82, R-56, R-87, A-143). Dispatch pointer clicks through the kind registry,
// strictly verifying package ID + publisher fingerprint ownership; never opens spoofed apps.
function liveReferenceRegistry() {
  return createStandardRegistry({
    dengxiaPublisherFingerprint: packing.useLocalDengxiaPublisher === true ? packing.fingerprint || '' : '',
    // Host R-116. Only the copy that came with this build may open GitHub pointers.
    githubPublisherFingerprint: snapshot?.applications?.find(app => app.id === 'ai.longe.github' &&
      snapshot.bundled?.some(item => item.key === app.key))?.installation?.fingerprint ?? ''
  })
}
function deliverReference(target,reference) {
  if (!target || target.expired || !pages.has(target)) return
  if (target.port) target.port.postMessage({ reference })
  else target.pendingReference = reference
}
async function handleOpenReference(uri,sourcePage) {
  const reg = liveReferenceRegistry()
  const parsed = parseReferenceUri(uri,reg)
  if (!parsed.ok || !parsed.reference) {
    const msg = '指针格式无效，无法打开：' + uri
    notice(msg,true)
    return { ok:false, code:parsed.error || 'INVALID_PATH', message:msg }
  }
  const ref = parsed.reference
  const spec = reg.get(ref.kind)
  const apps = snapshot?.applications || []
  let matched = null
  let requiredPkg = null
  let requiredName = spec?.label || ref.kind
  if (spec?.owner) {
    requiredPkg = spec.owner.packageId
    requiredName = spec.owner.displayName || spec.label || ref.kind
    matched = apps.find(a =>
      a.id === spec.owner.packageId &&
      matchesReferenceOwner(spec,a.id,a.installation?.fingerprint || ''))
  } else if (ref.kind === 'app' && (ref.id === 'ai.longe.jineng' || ref.id === 'ai.longe.skills')) {
    // Skills R-13. This URL is navigation only, never a general package launcher or a write.
    requiredPkg = 'ai.longe.jineng'
    requiredName = '技能'
    matched = apps.find(a => a.id === requiredPkg && snapshot.bundled.some(b => b.key === a.key))
  } else if (ref.kind === 'note') {
    requiredPkg = 'ai.longe.biji'
    requiredName = '笔记'
    // Shiye R-8. The bundled notes application comes first, whatever order the list arrives in.
    const named = apps.filter(a => a.id === 'ai.longe.biji' || a.id === 'ai.longe.shiye')
    const bundled = a => a.id === 'ai.longe.biji' && snapshot?.bundled?.some(item => item.key === a.key) === true
    matched = named.find(a => bundled(a) && activeEntry(a)) || named.find(activeEntry) || named.find(bundled) || named[0]
  } else {
    const msg = '当前指针类型「' + requiredName + '」不支持直接跳转。'
    notice(msg,true)
    return { ok:false, code:'UNSUPPORTED_KIND', message:msg }
  }
  if (!matched || matched.installation?.state === 'removed') {
    const msg = '未安装「' + requiredName + '」（' + requiredPkg + '），无法打开此指针。请先到应用管理安装该应用。'
    notice(msg,true)
    return { ok:false, code:'APP_NOT_INSTALLED', message:msg, requiredApp:{ packageId:requiredPkg, name:requiredName } }
  }
  if (!activeEntry(matched)) {
    const st = labels[matched.installation?.state] || '未启用'
    const msg = '「' + (matched.name || requiredName) + '」（' + requiredPkg + '）当前' + st + '，无法打开此指针。请先到应用管理启用或修复。'
    notice(msg,true)
    return { ok:false, code:'APP_NOT_ACTIVE', message:msg, requiredApp:{ packageId:requiredPkg, name:matched.name || requiredName } }
  }
  const refPayload = {
    raw:ref.raw,
    kind:ref.kind,
    id:ref.id,
    itemId:ref.itemId,
    span:ref.span ? { start:ref.span.start, end:ref.span.end } : null
  }
  const openSide = sourcePage === homePage() && !isDetachedWindow
  await openApp(matched,openSide)
  const dest = [...pages].find(p => !p.expired && p.key === matched.key && p.generation === matched.installation.generation)
  // Opening yields to other work in progress or to a newer choice; say so instead of claiming success.
  if (!dest || (dest !== active && dest !== companion)) {
    const msg = '「' + (matched.name || requiredName) + '」没有打开，请稍后再点一次。'
    notice(msg,true)
    return { ok:false, code:'NOT_OPENED', message:msg }
  }
  deliverReference(dest,refPayload)
  return { ok:true, opened:matched.id, reference:refPayload }
}
el('pickSide').onclick = () => pickSide(el('pickSide'))
el('promote').onclick = () => swapSideWithMain()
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
// R-98. Notify only the bundled editors that display local-only state. No container data crosses windows.
function notifyAgentAccessChanged() {
  for (const page of pages) {
    if (page.expired || !page.port || !snapshot?.bundled?.some(b => b.key === page.key)) continue
    const id = snapshot.applications.find(a => a.key === page.key)?.id
    if (id === 'ai.longe.baiban' || id === 'ai.longe.biji') page.port.postMessage({ agentAccessChanged: true })
  }
}
changes.addEventListener('message', event => {
  if (!connection.ended && event.data === 'agentAccess') notifyAgentAccessChanged()
})
function notifyWiringChanged() {
  for (const page of pages) {
    if (!page.expired && page.port && page.wiring) page.port.postMessage({ wiringChanged: true })
  }
}
function acceptState(data) {
  snapshot = data
  const live = outstanding()
  for (const [key, op] of [...pendingOps]) {
    if (!op.local && live.get(key) !== op.requestId) pendingOps.delete(key)
  }
  expirePages()
  wirings.outdated()
  notifyWiringChanged()
  // R-93. Another window can revoke a module while Settings covers the workbench.
  if (settingsPage?.openState && ['providers', 'usage'].includes(settingsPage.activeTab))
    refreshWorkbenchModules().catch(() => {})
  // S-6, R-6. Only the visible accounts tab needs a new projection on each state refresh.
  if (settingsPage?.openState && settingsPage.activeTab === 'accounts') readAccounts().catch(() => {})
  draw()
}
// M15 #333, Shiye R-11..R-13, Workbench R-61.
// Host-trusted one-click note capture from Workbench answers into bundled Shiye.
// In-memory only: tracks which incognito sessions have already seen the first-time copy warning.
const incognitoCaptureNotified = new Set()

function confirmNoteCaptureDialog(prep, { needInstall, needEnable, needWire, needUnshared, needIncognitoNotice }) {
  return new Promise(resolve => {
    const dialogEl = el('modal')
    if (dialogEl.open) { resolve(false); return }
    let settled = false
    const finish = ok => {
      if (settled) return
      settled = true
      dialogEl.removeEventListener('close', onClose)
      if (dialogEl.open) dialogEl.close()
      resolve(ok)
    }
    const onClose = () => finish(false)
    dialogEl.addEventListener('close', onClose)

    const title = needInstall ? '装上拾页笔记并收进'
      : needEnable ? '启用拾页笔记并收进'
      : needWire ? '接上拾页笔记并收进'
      : needUnshared ? '确认将其他应用材料存进拾页笔记'
      : '无痕会话：收进拾页笔记'
    const primaryLabel = needInstall ? '装上并收进'
      : needEnable ? '启用并收进'
      : needWire ? '接上并收进'
      : '确认收进'

    const content = []
    if (needIncognitoNotice) {
      content.push(node('p', '会在拾页留下这一条的副本。收进的内容不带指回本会话的指针，也不会在本会话日志或足迹中留下新痕迹。', 'warning'))
    }
    if (needUnshared) {
      content.push(node('p', '本次回答用到了尚未授权给拾页笔记的其他应用材料。确认后将把下列应用的相关内容副本存进拾页笔记：', 'warning'))
      const ul = node('ul', null, 'relations')
      for (const src of prep.unsharedSources || []) {
        const li = node('li')
        li.append(node('strong', src.appName || src.providerIdentity),
          node('div', `发布者：${src.publisher || '未知'}`, 'relationMeta'))
        ul.append(li)
      }
      content.push(ul)
    }
    if (needInstall) {
      content.push(node('p', `拾页笔记当前未安装。确认后将安装随附的「${prep.shiyeName || '笔记'}」，建立 Agent 工作台到拾页的收进笔记接线（longe.note.capture@1），并立即收进这一条。`))
    } else if (needEnable) {
      content.push(node('p', `拾页笔记当前已停用。确认后将启用「${prep.shiyeName || '笔记'}」，确认收进笔记接线，并立即收进这一条。`))
    } else if (needWire) {
      content.push(node('p', `Agent 工作台与「${prep.shiyeName || '笔记'}」的收进笔记接线（longe.note.capture@1）尚未接上或已撤回。确认之前不会向拾页写入任何内容；点「接上并收进」后将建立接线并完成本次收取。`))
    }
    const metaRows = [
      ['目标应用', `${prep.shiyeName || '笔记'}${prep.shiyePublisher ? ' · ' + prep.shiyePublisher : ''}`],
      ['归类笔记本', prep.targetBookLabel || '未归类']
    ]
    if (prep.sourceKey) metaRows.push(['来源书目键', prep.sourceKey])
    content.push(rows(metaRows))

    modal(title, content, [
      button('取消', () => finish(false), 'secondary'),
      button(primaryLabel, () => finish(true), 'primary')
    ])
  })
}

async function handleNoteCapture(session, answerSeq) {
  const prep = await api('shiye/capture/prepare', { session, answerSeq })
  if (prep.tooLarge) throw failure('CAPTURE_TOO_LARGE')
  if (prep.shiyeState === 'storage_paused') throw failure('STORAGE_PAUSED')
  if (prep.shiyeState === 'provider_stopped') throw failure('PROVIDER_STOPPED')
  if (prep.shiyeState === 'unavailable') throw failure('UNAVAILABLE')

  const needInstall = prep.shiyeState === 'not_installed'
  const needEnable = prep.shiyeState === 'disabled'
  const needWire = prep.shiyeState === 'wiring_missing' || prep.shiyeState === 'wiring_reconfirm'
  const needUnshared = Array.isArray(prep.unsharedSources) && prep.unsharedSources.length > 0
  const needIncognitoNotice = !!prep.incognito && !incognitoCaptureNotified.has(session)

  if (needInstall || needEnable || needWire || needUnshared || needIncognitoNotice) {
    const confirmed = await confirmNoteCaptureDialog(prep, {
      needInstall, needEnable, needWire, needUnshared, needIncognitoNotice
    })
    if (!confirmed) return { cancelled: true }
  }

  const result = await api('shiye/capture', {
    session,
    answerSeq,
    confirmInstall: needInstall,
    confirmEnable: needEnable,
    confirmWire: needWire || needInstall || needEnable,
    confirmUnsharedSources: needUnshared,
    confirmIncognito: !!prep.incognito
  })
  if (prep.incognito) incognitoCaptureNotified.add(session)
  if (needInstall || needEnable || needWire) {
    await refresh().catch(() => {})
    wirings?.outdated?.()
  }
  for (const p of pages) {
    if (!p.expired && p.port && p.key === result.shiyeKey) {
      try { p.port.postMessage({ noteCaptured: { pointer: result.pointer } }) } catch {}
    }
  }
  return result
}

// D-121, Calendar R-4, R-5, S-5, S-6, S-8, S-9.
// Trusted Host helpers for Calendar <-> Memory, Agent distillation draft, and zero-spawn top-bar alert badge.
function bundledCalendarApp() {
  return snapshot?.applications?.find(a => a.id === 'ai.longe.rili' && snapshot?.bundled?.some(b => b.key === a.key)) || null
}
function bundledLedgerApp() {
  return snapshot?.applications?.find(a => a.id === 'ai.longe.zhangben' && snapshot?.bundled?.some(b => b.key === a.key)) || null
}
function notifyBundledCalendar(payload) {
  const cal = bundledCalendarApp()
  if (!cal) return
  for (const p of pages) {
    if (!p.expired && p.key === cal.key) {
      if (p.port) {
        try { p.port.postMessage({ calendarUpdated: payload }) } catch {}
      } else {
        // A plain refresh must not replace the day somebody asked to see.
        if (!p.pendingCalendarUpdated?.openDate && !p.pendingCalendarUpdated?.openToday || payload.openDate || payload.openToday)
          p.pendingCalendarUpdated = payload
      }
    }
  }
}
function notifyBundledLedger(payload) {
  const ledgerApp = bundledLedgerApp()
  if (!ledgerApp) return
  for (const p of pages) {
    if (!p.expired && p.key === ledgerApp.key) {
      if (p.port) {
        try { p.port.postMessage({ ledgerFocus: payload }) } catch {}
      } else {
        p.pendingLedgerFocus = payload
      }
    }
  }
}
let calAlertTimer = 0, calAlertLast = 0
function scheduleCalendarAlertRefresh() {
  if (isDetachedWindow || !snapshot) return
  const now = Date.now()
  if (now - calAlertLast < 1500) {
    if (!calAlertTimer) calAlertTimer = setTimeout(() => { calAlertTimer = 0; scheduleCalendarAlertRefresh() }, 1600)
    return
  }
  calAlertLast = now
  refreshCalendarAlert().catch(() => {})
}
async function refreshCalendarAlert() {
  const btn = el('calendarAlert'), label = el('calendarAlertText')
  if (!btn || !label || isDetachedWindow || !snapshot) return
  const cal = bundledCalendarApp()
  if (!cal || !cal.running) { btn.hidden = true; return }
  try {
    const now = new Date()
    const y = now.getFullYear(), m = String(now.getMonth() + 1).padStart(2, '0'), d = String(now.getDate()).padStart(2, '0')
    const sum = await api('calendar/summary?date=' + `${y}-${m}-${d}`)
    const due = Number(sum?.dueTodayCount || 0)
    const pending = Number(sum?.pendingCount || 0)
    const total = due + pending
    if (!sum?.available || total <= 0) {
      btn.hidden = true
      return
    }
    const parts = []
    if (due > 0) parts.push(`今日提醒 ${due}`)
    if (pending > 0) parts.push(`待收 ${pending}`)
    label.textContent = parts.join(' · ')
    btn.title = `打开日历（${parts.join('，')}）`
    btn.setAttribute('aria-label', btn.title)
    btn.hidden = false
  } catch {
    btn.hidden = true
  }
}
if (el('calendarAlert')) {
  el('calendarAlert').onclick = () => {
    const cal = bundledCalendarApp()
    if (!cal || !cal.running) return
    // 新打开的页面本来就停在今天，已经开着的要请它翻回今天。
    openApp(cal).then(() => notifyBundledCalendar({ openToday:true })).catch(report)
  }
}

async function handleCalendarSaveToMemory(input) {
  const date = typeof input?.date === 'string' ? input.date.trim() : ''
  const rawContent = typeof input?.content === 'string' ? input.content.trim() : ''
  const localOnly = input?.localOnly === true
  const momentId = typeof input?.momentId === 'string' ? input.momentId.trim() : null
  if (!/^20\d{2}-\d{2}-\d{2}$/.test(date) || !rawContent) throw failure('BAD_INPUT')
  const dlg = el('modal')
  if (dlg.open) throw failure('BUSY')

  const choice = await new Promise(resolve => {
    let settled = false
    const finish = val => {
      if (settled) return
      settled = true
      close()
      resolve(val)
    }
    dlg.addEventListener('close', () => {
      if (!settled) { settled = true; resolve(null) }
    }, { once: true })

    const form = node('div', null, 'calForm')
    const textArea = node('textarea')
    textArea.rows = 4
    textArea.maxLength = 4000
    const clipped = rawContent.length > 4000
    textArea.value = clipped ? rawContent.slice(0, 4000).replace(/[\uD800-\uDBFF]$/, '') : rawContent
    const textLabel = node('label', `拟存入全局个人记忆的正文（按 ${date} 锚定相对日期）`)
    textLabel.append(textArea)

    const grid = node('div', null, 'calGrid2')
    const catSelect = node('select')
    for (const [val, txt] of [['context','背景（个人与近况）'],['preference','偏好（习惯与风格）'],['lesson','经验（复盘与避坑）'],['status','状态（阶段性进度）']]) {
      const opt = node('option', txt)
      opt.value = val
      catSelect.append(opt)
    }
    const catLabel = node('label', '记忆分类')
    catLabel.append(catSelect)

    const sensSelect = node('select')
    // 「仅本机」的日志记住以后仍然只留在本机，宿主落库时会再核对一次。
    for (const [val, txt] of localOnly ? [['Secret','仅本机（这篇日志已加锁）']] : [['Public','公开（已配模型均可召回）'],['Internal','内部（仅本机/高信任模型）'],['Confidential','机密（仅高信任/本机模型）']]) {
      const opt = node('option', txt)
      opt.value = val
      sensSelect.append(opt)
    }
    const sensLabel = node('label', '敏感密级')
    sensLabel.append(sensSelect)
    grid.append(catLabel, sensLabel)

    const pinWrap = node('label', null, 'calCheck')
    const pinInput = node('input')
    pinInput.type = 'checkbox'
    pinWrap.append(pinInput, node('span', '置顶为核心记忆（常驻每轮顶部，总限 2 KiB）'))

    form.append(textLabel, grid, pinWrap)
    modal('将日志存入 Longe 记忆', [
      node('p', `确认后将作为你主动保存的长期记忆写入桌面统一记忆库，原日志保留在日历并标上「已入记忆」印记。`),
      ...(clipped ? [node('p', '原文较长，这里只带入了前 4000 字，请改写成要点后再存。')] : []),
      form
    ], [
      button('取消', () => finish(null), 'secondary'),
      button('存入记忆', () => finish({
        content: textArea.value.trim(),
        category: catSelect.value,
        sensitivityLevel: sensSelect.value,
        pinned: !!pinInput.checked
      }), 'primary')
    ])
  })

  if (!choice || !choice.content) return { cancelled: true }
  const res = await api('calendar/memory', {
    date,
    content: choice.content,
    category: choice.category,
    sensitivityLevel: choice.sensitivityLevel,
    pinned: choice.pinned,
    momentId
  })
  if (res?.ok) {
    notice('已存入 Longe 记忆' + (res.anchoredSummary ? `（${res.anchoredSummary}）` : ''))
  }
  return res
}

async function handleCalendarDistillWithAgent(input) {
  const fromDate = typeof input?.fromDate === 'string' ? input.fromDate.trim() : ''
  const toDate = typeof input?.toDate === 'string' ? input.toDate.trim() : ''
  const days = Array.isArray(input?.days) ? input.days : []
  const skippedSecret = Number(input?.skippedSecret || 0)
  // 只放完整的篇目。放不下时先舍较早的，并在确认前说明少了几篇。
  const blocks = []
  let room = 21000
  for (const d of [...days].reverse()) {
    const block = `### ${d.date}${d.title ? ' · ' + d.title : ''}\n${d.text || ''}${d.truncated ? '\n（本篇较长，后文未带入）' : ''}`
    if (blocks.length && block.length + 2 > room) break
    room -= block.length + 2
    blocks.unshift(block)
  }
  const omitted = Number(input?.omittedDays || 0) + days.length - blocks.length
  if (!/^20\d{2}-\d{2}-\d{2}$/.test(fromDate) || !/^20\d{2}-\d{2}-\d{2}$/.test(toDate)) throw failure('BAD_INPUT')
  if (days.length === 0) return { empty: true }
  const dlg = el('modal')
  if (dlg.open) throw failure('BUSY')

  const confirmed = await new Promise(resolve => {
    let settled = false
    const finish = ok => {
      if (settled) return
      settled = true
      close()
      resolve(ok)
    }
    dlg.addEventListener('close', () => {
      if (!settled) { settled = true; resolve(false) }
    }, { once: true })

    const info = [
      node('p', `将把 ${fromDate} 至 ${toDate} 共 ${blocks.length} 篇日志整理为工作台草稿，由你核对后再发送给 Agent 提炼。`),
      node('p', 'Agent 提炼出的长期记忆只会进入「建议记住」待确认队列，不会直接写入正式记忆；本操作不会自动发送或消耗模型额度。')
    ]
    if (omitted > 0) info.push(node('p', `篇幅有限，另有 ${omitted} 篇较早的日志未带入，可缩小日期范围后再试。`))
    if (skippedSecret > 0) {
      info.push(node('p', `已自动跳过 ${skippedSecret} 篇标记为「仅本机」的高敏日志。`))
    }
    modal('请 Agent 从日志提炼记忆', info, [
      button('取消', () => finish(false), 'secondary'),
      button('带入工作台草稿', () => finish(true), 'primary')
    ])
  })

  if (!confirmed) return { cancelled: true }
  const draftText = [
    `请帮我审阅以下 ${fromDate} 至 ${toDate} 的日历日志，提炼出值得长期保留的个人偏好（preference）、个人/项目背景（context）、经验避坑（lesson）或重要阶段状态（status）。`,
    `请逐条使用 propose_memory 提交到「建议记住」待确认队列（不要使用 save_memory），流水账和一次性琐事无需入库；如发现明确的待办截止事项，可用 propose_calendar_reminder 提议提醒。`,
    '',
    blocks.join('\n\n')
  ].join('\n')

  await openAgent(null, draftText)
  return { ok: true, count: blocks.length }
}

// M15 #332, Shiye R-9. Host-trusted cross-identity migration UI. Only the Host window inspects legacy
// pure-page Shiye drafts; the bundled Shiye iframe receives only a boolean availability flag.
async function syncShiyeMigrationSignal(target) {
  const info = await api('shiye/migration')
  if (pages.has(target) && !target.expired && target.port)
    target.port.postMessage({ legacyMigration: { available: !!info?.available } })
}

async function openShiyeMigrationModal(callerPage = null) {
  if (document.querySelector('dialog[open]')) return
  let info
  try { info = await api('shiye/migration') }
  catch (err) { notice(message(err.code), true); return }
  const content = []
  const sources = info?.sources || []
  const target = info?.target
  if (!sources.length) {
    content.push(node('p', '本机未发现包含已保存笔记的旧身份拾页应用。'))
    modal('搬运旧拾页笔记', content, [button('关闭', close, 'secondary')])
    return
  }
  content.push(node('p', '由 Longe 宿主把旧身份拾页已保存的笔记复制到随附拾页私有目录。不授予应用跨应用读权限，不搬运旧授权与旧接线（D-8），旧应用与旧内容原样保留。'))
  if (target) {
    const destFp = target.identity?.split('@')[1] || ''
    content.push(rows([
      ['去向应用', `${target.name}（随附 · ${target.publisher || 'Longe'}）`],
      ['去向指纹', destFp ? destFp.slice(0, 16) + '…' : '—']
    ]))
  }
  const outcomeBox = node('div')
  for (const src of sources) {
    const card = node('section', null, 'migrationSource')
    const fp = src.identity?.split('@')[1] || ''
    card.append(rows([
      ['来源应用', `${src.name}（旧身份 · ${src.publisher || '本机签名'}）`],
      ['来源状态', labels[src.state] || src.state],
      ['来源指纹', fp ? fp.slice(0, 16) + '…' : '—']
    ]))
    if (src.corrupted) {
      card.append(node('p', src.error || '旧拾页文本格式损坏，无法解析。已拦下搬运，未生成空笔记本。', 'warning'))
      const rowActions = node('div', null, 'split')
      rowActions.append(button('原样导出旧文本', async () => {
        try {
          const { text } = await api('export/' + src.key)
          save(new Blob([text], { type: 'text/plain;charset=utf-8' }), 'legacy-shiye-raw.txt')
          notice('已原样导出旧拾页文本。')
        } catch (err) { notice(message(err.code), true) }
      }, 'secondary'))
      const disabledBtn = button('确认搬运', () => {}, 'primary')
      disabledBtn.disabled = true
      rowActions.append(disabledBtn)
      card.append(rowActions)
    } else {
      card.append(node('p', `共 ${src.bookCount} 本笔记本、${src.noteCount} 篇笔记：`))
      const ul = node('ul', null, 'relations')
      for (const b of src.books || []) {
        const li = node('li')
        li.append(node('strong', b.name), node('div', `${b.noteCount} 条 · 编号 ${b.id}`, 'relationMeta'))
        ul.append(li)
      }
      card.append(ul)
      const rowActions = node('div', null, 'split')
      const runBtn = button('确认搬运', async () => {
        if (!target?.ready) { notice('随附拾页尚未就绪，请先启用随附拾页。', true); return }
        runBtn.disabled = true
        outcomeBox.textContent = ''
        outcomeBox.append(node('p', '正在搬运旧笔记…'))
        try {
          const res = await api('shiye/migrate', { sourceKey: src.key, targetKey: target.key })
          outcomeBox.textContent = ''
          if (res.corrupted) {
            outcomeBox.append(node('p', res.error || '旧拾页文本格式损坏，已拦下搬运，未生成空笔记本。', 'warning'))
            outcomeBox.append(button('原样导出旧文本', async () => {
              const { text } = await api('export/' + src.key)
              save(new Blob([text], { type: 'text/plain;charset=utf-8' }), 'legacy-shiye-raw.txt')
            }, 'secondary'))
          } else {
            const collisions = (res.booksCollided || 0) + (res.notesCollided || 0)
            const msg = `搬运完成：新增 ${res.booksImported} 本笔记本、${res.notesImported} 篇笔记，跳过重复 ${res.notesSkipped} 篇` +
              (collisions ? `，编号冲突双留 ${collisions} 项` : '') + '。旧应用与旧内容未改动。'
            outcomeBox.append(node('p', msg, 'note'))
            notice(msg)
            for (const p of pages) {
              if (p.key === target.key && !p.expired && p.port)
                p.port.postMessage({ legacyMigration: { available: true, migrated: true } })
            }
            if (callerPage && !callerPage.expired && callerPage.port && callerPage.key !== target.key)
              callerPage.port.postMessage({ legacyMigration: { available: true, migrated: true } })
          }
        } catch (err) {
          outcomeBox.textContent = ''
          outcomeBox.append(node('p', message(err.code), 'warning'))
        } finally {
          runBtn.disabled = false
        }
      }, 'primary')
      if (!target?.ready) runBtn.disabled = true
      rowActions.append(runBtn)
      card.append(rowActions)
    }
    content.push(card)
  }
  content.push(outcomeBox)
  modal('搬运旧拾页笔记', content, [button('关闭', close, 'secondary')])
}

function notifyPagesTypesetChanged(manuscriptId) {
  for (const p of pages) {
    if (!p.expired) p.port?.postMessage({ typesetChanged: { manuscriptId } })
  }
}

// M15-11 (#339 Part 2), Shiye R-21, Workbench R-65. Trusted Host dialogs for Dengxia account login
// and per-manuscript typeset consent (strictly independent of model egress, never authorizes publish).
function promptAccountConnectModal(status) {
  return new Promise(resolve => {
    let settled = false
    let pollTimer = null
    let activeLoginId = null
    const finish = result => {
      if (settled) return
      settled = true
      el('modal').removeEventListener('close', dismissed)
      if (pollTimer) clearInterval(pollTimer)
      close()
      resolve(result)
    }
    // Escape and the close button end the request too. A close event left over from the dialog before
    // this one arrives while this one is open.
    const dismissed = () => {
      if (el('modal').open) return
      if (activeLoginId) void cancelAccountLogin(activeLoginId).catch(() => {})
      finish({ ok: false, cancelled: true, status })
    }
    const statusLine = node('p', status.blockingMessage || '请先登录并连接灯下账户，才能进行书稿试排。', 'note')
    const detail = rows([
      ['身份提供方', status.issuer || 'https://id.xnoetic.com'],
      ['试排目的地', status.destinationOrigin || 'https://dengxia.ai'],
      ['申请范围', 'dengxia:works（仅用于书稿试排，不替你发布）']
    ])
    const startBtn = button(status.accountSignedIn ? '确认连接灯下账户' : '登录并连接灯下账户', async () => {
      startBtn.disabled = true
      statusLine.textContent = status.accountSignedIn ? '正在确认账户连接…' : '已打开系统浏览器登录，请在浏览器完成登录…'
      try {
        const started = await connectAccount(status.shiyeKey, status.accountSlotId)
        if (started.phase === 'completed') {
          const next = await api('shiye/typeset/status', { manuscriptId: status.manuscriptId })
          finish({ ok: true, status: next })
          return
        }
        activeLoginId = started.loginId
        pollTimer = setInterval(async () => {
          if (!activeLoginId || settled) return
          try {
            const poll = await pollAccountLogin(activeLoginId)
            if (poll.phase === 'completed') {
              await readAccounts()
              notifyPagesAccountChanged()
              const next = await api('shiye/typeset/status', { manuscriptId: status.manuscriptId })
              finish({ ok: true, status: next })
            } else if (poll.phase === 'failed' || poll.phase === 'cancelled' || poll.phase === 'timeout') {
              clearInterval(pollTimer); pollTimer = null
              activeLoginId = null
              statusLine.textContent = poll.phase === 'cancelled' ? '已取消登录。' : '登录未完成，请重试。'
              startBtn.disabled = false
            }
          } catch { /* wait next tick */ }
        }, 250)
      } catch (err) {
        statusLine.textContent = message(err.code) || '无法启动登录，请重试。'
        startBtn.disabled = false
      }
    }, 'primary')
    const cancelBtn = button('取消', async () => {
      if (activeLoginId) {
        try { await cancelAccountLogin(activeLoginId) } catch {}
      }
      finish({ ok: false, cancelled: true, status })
    }, 'secondary')
    modal('连接灯下账户', [detail, statusLine], [cancelBtn, startBtn])
    el('modal').addEventListener('close', dismissed)
  })
}

function promptManuscriptTypesetConsentModal(status) {
  return new Promise(resolve => {
    let settled = false
    const finish = result => {
      if (settled) return
      settled = true
      el('modal').removeEventListener('close', dismissed)
      close()
      resolve(result)
    }
    const dismissed = () => { if (!el('modal').open) finish({ ok: false, cancelled: true, status }) }
    const detail = rows([
      ['书稿编号', status.manuscriptId],
      ['试排目的地', `${status.destinationOrigin || 'https://dengxia.ai'}（格式说明与试排检查）`],
      ['登录账户', status.accountDisplayName || status.accountSubject || status.issuer || '灯下账户']
    ])
    const warn = node('p', '确认后，本机拾页只把这份书稿经 Longe 宿主发往灯下试排；绝不替你发布，也与发往模型的外发授权互相独立。换账户、换目的地或收回同意后会重新询问。', 'note')
    const okBtn = button('同意试排', async () => {
      okBtn.disabled = true
      try {
        const next = await api('shiye/typeset/consent', { manuscriptId: status.manuscriptId })
        notifyPagesTypesetChanged(status.manuscriptId)
        finish({ ok: true, status: next })
      } catch (err) {
        warn.textContent = message(err.code) || '保存试排同意失败。'
        okBtn.disabled = false
      }
    }, 'primary')
    const cancelBtn = button('取消', () => finish({ ok: false, cancelled: true, status }), 'secondary')
    modal('把这份书稿发到灯下试排', [detail, warn], [cancelBtn, okBtn])
    el('modal').addEventListener('close', dismissed)
  })
}

async function handleTypesetSetup(manuscriptId, mode = 'all') {
  let status = await api('shiye/typeset/status', { manuscriptId })
  if (status.shiyeState !== 'active') return { ok: false, status }
  if ((!status.accountSignedIn || !status.accountSlotConsented) && mode !== 'consent') {
    const loginRes = await promptAccountConnectModal(status)
    if (!loginRes.ok) return { ok: false, cancelled: true, status: loginRes.status || status }
    status = loginRes.status
  }
  if (mode === 'login') return { ok: status.accountSignedIn && status.accountSlotConsented, status }
  if (status.accountSignedIn && status.accountSlotConsented && !status.manuscriptConsented) {
    const consentRes = await promptManuscriptTypesetConsentModal(status)
    if (!consentRes.ok) return { ok: false, cancelled: true, status: consentRes.status || status }
    status = consentRes.status
  }
  return { ok: !!status.ready, status }
}

async function handleTypesetManuscript(manuscriptId) {
  let status = await api('shiye/typeset/status', { manuscriptId })
  if (!status.ready) {
    const setup = await handleTypesetSetup(manuscriptId, 'all')
    if (!setup.ok) return { ok: false, cancelled: !!setup.cancelled, status: setup.status }
    status = setup.status
  }
  const result = await api('shiye/typeset', { manuscriptId })
  const nextStatus = await api('shiye/typeset/status', { manuscriptId })
  notifyPagesTypesetChanged(manuscriptId)
  return { ok: true, result, status: nextStatus }
}

async function handleRevokeTypesetConsent(manuscriptId) {
  const nextStatus = await api('shiye/typeset/revoke', { manuscriptId })
  notifyPagesTypesetChanged(manuscriptId)
  return { ok: true, status: nextStatus }
}

// M15-12 / M15-13 (#340), Host R-95..R-97, Shiye R-23..R-24. Generic Host-trusted external publish confirmation,
// live remote group picker, verbatim manifest notice acknowledgement, edit-while-open reconfirm,
// unknown-outcome read-only reconciliation, group change, and withdraw dialogs.
function notifyPagesPublishChanged(manuscriptId) {
  for (const p of pages) {
    if (!p.expired) p.port?.postMessage({ publishChanged: { manuscriptId } })
  }
}

function promptUnknownPublishModal(preflight) {
  return new Promise(resolve => {
    let settled = false
    const finish = result => {
      if (settled) return
      settled = true
      el('modal').removeEventListener('close', dismissed)
      close()
      resolve(result)
    }
    const dismissed = () => { if (!el('modal').open) finish({ ok: false, cancelled: true }) }
    const stageText = preflight.unknownStage === 'publish' ? '上架请求' : '提交书稿'
    const box = node('div', null, 'flagNote')
    const copy = node('div')
    copy.append(
      node('strong', `上次${stageText}没有得到明确答复，结果不明`),
      node('p', 'Longe 已阻止自动重发，避免产生重复版本。请先查询远端真实状态，再决定继续上架或重新确认。')
    )
    box.append(icon('alert'), copy)
    const statusLine = node('p', '', 'note')
    const queryBtn = button('查询远端状态', async () => {
      queryBtn.disabled = true
      statusLine.textContent = '正在向远端只读查询当前状态…'
      try {
        const reconciled = await api('publish/reconcile', { manuscriptId: preflight.manuscriptId })
        notifyPagesPublishChanged(preflight.manuscriptId)
        finish({ ok: true, reconciled })
      } catch (err) {
        statusLine.textContent = (typeof err.info === 'string' && err.info) || message(err.code) || '查询远端状态失败，请确认网络恢复后再试。'
        queryBtn.disabled = false
      }
    }, 'primary')
    const cancelBtn = button('关闭', () => finish({ ok: false, cancelled: true }), 'secondary')
    modal('查询远端发布状态', [box, statusLine], [cancelBtn, queryBtn])
    el('modal').addEventListener('close', dismissed)
  })
}

function promptExternalPublishConfirmModal(preflight) {
  return new Promise(resolve => {
    let settled = false
    let consumedOrSent = false
    const finish = result => {
      if (settled) return
      settled = true
      el('modal').removeEventListener('close', dismissed)
      if (!consumedOrSent && preflight.ticketId) {
        void api('publish/cancel', { ticketId: preflight.ticketId }).catch(() => {})
      }
      close()
      resolve(result)
    }
    // Closing the window does not take back a request already sent, and a refusal already shown is not a cancellation.
    let inFlight = false
    let failure = ''
    const dismissal = () => inFlight ? { ok: false, background: true }
      : failure ? { ok: false, failed: true, detail: failure } : { ok: false, cancelled: true }
    const dismissed = () => { if (!el('modal').open) finish(dismissal()) }

    const modelTotal = preflight.totalParagraphs || 0
    const modelInvolved = (preflight.modelParagraphs || 0) + (preflight.modelEditedParagraphs || 0)
    const ratioPct = Math.round((preflight.modelRatio || 0) * 100)
    const modelSummary = modelTotal === 0
      ? '无段落'
      : `共 ${modelTotal} 段：模型写 ${preflight.modelParagraphs || 0} 段、模型写经人修改 ${preflight.modelEditedParagraphs || 0} 段（模型参与 ${modelInvolved} 段，占比 ${ratioPct}%）`

    const summaryRows = [
      ['书名', preflight.title || '未命名书稿'],
      ['署名', preflight.byline || '未填'],
      ['卷数与字数', `${preflight.volumeCount} 卷 · ${preflight.totalChars} 字`],
      ['目标站点', `${preflight.destinationOrigin}（${preflight.destinationId}）`],
      ['登录账户', preflight.accountDisplayName || preflight.accountSubject || preflight.issuer],
      ['模型写作占比', modelSummary],
      ['书稿摘要', (preflight.manuscriptDigest || '').slice(0, 16) + '…']
    ]
    if (preflight.existingWorkId) {
      summaryRows.push(['已有远端编号', `${preflight.existingWorkId}（当前第 ${preflight.existingVersion || 1} 版）`])
    }
    const detail = rows(summaryRows)

    // Live groups checkboxes (fetched fresh from remote, never cached or inferred directLive)
    const groupSection = node('fieldset', null, 'publishSection')
    groupSection.append(node('legend', '发布到以下分组（实时从远端读取，是否需要审核以远端回执为准）'))
    const groupList = node('div', null, 'publishCheckList')
    const defaultIds = new Set(
      (preflight.existingGroupIds && preflight.existingGroupIds.length)
        ? preflight.existingGroupIds
        : (preflight.groups && preflight.groups.length ? [preflight.groups[0].id] : [])
    )
    const groupBoxes = []
    for (const g of preflight.groups || []) {
      const lbl = node('label', null, 'publishCheckRow')
      const cb = document.createElement('input')
      cb.type = 'checkbox'
      cb.value = String(g.id)
      cb.checked = defaultIds.has(g.id)
      cb.dataset.groupId = String(g.id)
      lbl.append(cb, node('span', g.name))
      groupBoxes.push(cb)
      groupList.append(lbl)
    }
    groupSection.append(groupList)

    // Verbatim manifest confirmNotice
    const notices = Array.isArray(preflight.notice) ? preflight.notice : []
    let noticeCb = null
    const content = [detail, groupSection]
    if (notices.length > 0) {
      const noticeBox = node('div', null, 'publishNoticeBox')
      noticeBox.append(node('strong', '发布须知'))
      const ul = node('ul', null, 'points')
      for (const line of notices) ul.append(node('li', line))
      noticeBox.append(ul)
      const ackLbl = node('label', null, 'publishCheckRow publishNoticeAck')
      noticeCb = document.createElement('input')
      noticeCb.type = 'checkbox'
      noticeCb.id = 'publishNoticeCheck'
      ackLbl.append(noticeCb, node('span', '我已阅读并确认以上发布须知'))
      noticeBox.append(ackLbl)
      content.push(noticeBox)
    }

    const feedbackBox = node('div', null, 'publishFeedback')
    feedbackBox.hidden = true
    content.push(feedbackBox)

    const isPublishOnly = preflight.action === 'publish_only'
    const submitBtn = button(isPublishOnly ? '确认补办上架' : '确认发布', async () => {
      const chosen = groupBoxes.filter(c => c.checked).map(c => Number(c.value))
      if (!chosen.length) return
      submitBtn.disabled = true
      cancelBtn.disabled = true
      feedbackBox.hidden = false
      feedbackBox.className = 'publishFeedback'
      feedbackBox.textContent = isPublishOnly ? '正在向远端发送上架请求…' : '正在将书稿提交并请求上架…'
      try {
        consumedOrSent = true
        inFlight = true
        const res = await api('publish/execute', {
          ticketId: preflight.ticketId,
          groups: chosen,
          noticeChecked: noticeCb ? noticeCb.checked : true
        })
        notifyPagesPublishChanged(preflight.manuscriptId)
        finish({ ok: true, result: res })
      } catch (err) {
        inFlight = false
        notifyPagesPublishChanged(preflight.manuscriptId)
        cancelBtn.disabled = false
        feedbackBox.hidden = false
        feedbackBox.className = 'publishFeedback error'
        if (err.code === 'PUBLISH_DRAFT_CHANGED') {
          feedbackBox.textContent = '确认界面打开期间书稿已被改动，本次确认已作废且未发出任何请求。请点击「重新核对最新稿」重新确认。'
          submitBtn.hidden = true
          recheckBtn.hidden = false
          recheckBtn.disabled = false
        } else if (err.code === 'PUBLISH_OUTCOME_UNKNOWN') {
          failure = '提交或上架后没有得到明确答复，结果不明，已阻止自动重发。请先查询远端状态再决定下一步。'
          feedbackBox.textContent = failure
          submitBtn.hidden = true
          reconcileBtn.hidden = false
          reconcileBtn.disabled = false
        } else {
          feedbackBox.textContent = (typeof err.info === 'string' && err.info) || message(err.code) || '发布未完成，请重试。'
          if (err.code === 'PUBLISH_NOTICE_REQUIRED') {
            consumedOrSent = false
            syncSubmitEnabled()
          } else {
            failure = feedbackBox.textContent
          }
        }
      }
    }, 'primary')
    submitBtn.id = 'publishConfirmSubmitBtn'

    const recheckBtn = button('重新核对最新稿', () => finish({ ok: false, reconfirm: true }), 'primary')
    recheckBtn.hidden = true

    const reconcileBtn = button('查询远端状态', async () => {
      reconcileBtn.disabled = true
      feedbackBox.className = 'publishFeedback'
      feedbackBox.textContent = '正在向远端只读查询当前状态…'
      try {
        const reconciled = await api('publish/reconcile', { manuscriptId: preflight.manuscriptId })
        notifyPagesPublishChanged(preflight.manuscriptId)
        finish({ ok: true, reconciled })
      } catch (err) {
        feedbackBox.className = 'publishFeedback error'
        feedbackBox.textContent = (typeof err.info === 'string' && err.info) || message(err.code) || '查询远端状态失败，请稍后再试。'
        reconcileBtn.disabled = false
      }
    }, 'primary')
    reconcileBtn.hidden = true

    const cancelBtn = button('取消', () => finish(dismissal()), 'secondary')

    const syncSubmitEnabled = () => {
      const anyGroup = groupBoxes.some(c => c.checked)
      const noticeOk = !noticeCb || noticeCb.checked
      submitBtn.disabled = !(anyGroup && noticeOk)
    }
    for (const cb of groupBoxes) cb.addEventListener('change', syncSubmitEnabled)
    if (noticeCb) noticeCb.addEventListener('change', syncSubmitEnabled)
    syncSubmitEnabled()

    modal(isPublishOnly ? '补办上架确认' : '对外发布确认', content, [cancelBtn, recheckBtn, reconcileBtn, submitBtn])
    el('modal').addEventListener('close', dismissed)
  })
}

async function handlePublishManuscript(manuscriptId, action = 'submit_and_publish') {
  while (true) {
    const preflight = await api('publish/preflight', { manuscriptId, action })
    if (preflight.needsLogin || preflight.needsAccountConsent) {
      const tsStatus = await api('shiye/typeset/status', { manuscriptId })
      const loginRes = await promptAccountConnectModal(tsStatus)
      notifyPagesTypesetChanged(manuscriptId)
      if (!loginRes.ok) return { ok: false, cancelled: true, status: loginRes.status || tsStatus }
      // Logged in now: check if typeset already passed so we can continue smoothly, else inform user to typeset first.
      try {
        const nextPre = await api('publish/preflight', { manuscriptId, action })
        if (!nextPre.ready) {
          if (nextPre.unknownOutcome) return await promptUnknownPublishModal(nextPre)
          return { ok: false, loggedInNow: true, status: loginRes.status }
        }
        const outcome = await promptExternalPublishConfirmModal(nextPre)
        if (outcome.reconfirm) continue
        return outcome
      } catch (err) {
        return { ok: false, loggedInNow: true, code: err.code, detail: (typeof err.info === 'string' && err.info) || message(err.code), status: loginRes.status }
      }
    }
    if (preflight.unknownOutcome) {
      return await promptUnknownPublishModal(preflight)
    }
    const outcome = await promptExternalPublishConfirmModal(preflight)
    if (outcome.reconfirm) continue
    return outcome
  }
}

async function handleReconcilePublish(manuscriptId) {
  const reconciled = await api('publish/reconcile', { manuscriptId })
  notifyPagesPublishChanged(manuscriptId)
  return { ok: true, reconciled }
}

async function handleChangePublishGroups(manuscriptId) {
  const prep = await api('publish/groups/prepare', { manuscriptId })
  return new Promise(resolve => {
    let settled = false
    let sent = false
    const finish = result => {
      if (settled) return
      settled = true
      el('modal').removeEventListener('close', dismissed)
      if (!sent && prep.ticketId) {
        void api('publish/cancel', { ticketId: prep.ticketId }).catch(() => {})
      }
      close()
      resolve(result)
    }
    // Closing the window does not take back a request already sent, and a refusal already shown is not a cancellation.
    let inFlight = false
    let failure = ''
    const dismissal = () => inFlight ? { ok: false, background: true }
      : failure ? { ok: false, failed: true, detail: failure } : { ok: false, cancelled: true }
    const dismissed = () => { if (!el('modal').open) finish(dismissal()) }

    const detail = rows([
      ['书名', prep.title || '未命名书稿'],
      ['远端编号', prep.workId],
      ['访问地址', prep.url],
      ['目标站点', prep.destinationOrigin]
    ])
    const groupSection = node('fieldset', null, 'publishSection')
    groupSection.append(node('legend', '选择调整后的分组（实时从远端读取）'))
    const groupList = node('div', null, 'publishCheckList')
    const currentSet = new Set(prep.currentGroupIds || [])
    const boxes = []
    for (const g of prep.groups || []) {
      const lbl = node('label', null, 'publishCheckRow')
      const cb = document.createElement('input')
      cb.type = 'checkbox'
      cb.value = String(g.id)
      cb.checked = currentSet.has(g.id)
      lbl.append(cb, node('span', g.name))
      boxes.push(cb)
      groupList.append(lbl)
    }
    groupSection.append(groupList)
    const statusLine = node('p', '', 'note')
    statusLine.hidden = true
    const okBtn = button('确认修改分组', async () => {
      const chosen = boxes.filter(c => c.checked).map(c => Number(c.value))
      if (!chosen.length) return
      okBtn.disabled = true
      statusLine.hidden = true
      try {
        sent = true
        inFlight = true
        const result = await api('publish/groups/execute', { ticketId: prep.ticketId, groups: chosen })
        notifyPagesPublishChanged(manuscriptId)
        finish({ ok: true, result })
      } catch (err) {
        // This confirmation is spent either way; the owner starts over from the manuscript.
        inFlight = false
        notifyPagesPublishChanged(manuscriptId)
        failure = (typeof err.info === 'string' && err.info) || message(err.code) || '修改分组失败。'
        statusLine.hidden = false
        statusLine.textContent = failure
        cancelBtn.textContent = '关闭'
      }
    }, 'primary')
    const cancelBtn = button('取消', () => finish(dismissal()), 'secondary')
    const sync = () => { okBtn.disabled = !boxes.some(c => c.checked) }
    for (const cb of boxes) cb.addEventListener('change', sync)
    sync()
    modal('修改发布分组', [detail, groupSection, statusLine], [cancelBtn, okBtn])
    el('modal').addEventListener('close', dismissed)
  })
}

async function handleWithdrawPublish(manuscriptId) {
  const prep = await api('publish/withdraw/prepare', { manuscriptId })
  return new Promise(resolve => {
    let settled = false
    let sent = false
    const finish = result => {
      if (settled) return
      settled = true
      el('modal').removeEventListener('close', dismissed)
      if (!sent && prep.ticketId) {
        void api('publish/cancel', { ticketId: prep.ticketId }).catch(() => {})
      }
      close()
      resolve(result)
    }
    // Closing the window does not take back a request already sent, and a refusal already shown is not a cancellation.
    let inFlight = false
    let failure = ''
    const dismissal = () => inFlight ? { ok: false, background: true }
      : failure ? { ok: false, failed: true, detail: failure } : { ok: false, cancelled: true }
    const dismissed = () => { if (!el('modal').open) finish(dismissal()) }

    const detail = rows([
      ['书名', prep.title || '未命名书稿'],
      ['远端编号', `${prep.workId}（第 ${prep.version} 版）`],
      ['访问地址', prep.url],
      ['目标站点', prep.destinationOrigin]
    ])
    const warnBox = node('div', null, 'flagNote')
    const warnCopy = node('div')
    warnCopy.append(
      node('strong', prep.isRecall ? '撤回审核申请' : '撤回已发布书稿'),
      node('p', prep.warning || '已经被读到的收不回。')
    )
    warnBox.append(icon('alert'), warnCopy)
    const statusLine = node('p', '', 'note')
    statusLine.hidden = true
    const okBtn = button(prep.isRecall ? '确认撤回审核' : '确认撤回下架', async () => {
      okBtn.disabled = true
      statusLine.hidden = true
      try {
        sent = true
        inFlight = true
        const result = await api('publish/withdraw/execute', { ticketId: prep.ticketId, confirmed: true })
        notifyPagesPublishChanged(manuscriptId)
        finish({ ok: true, result })
      } catch (err) {
        // This confirmation is spent either way; the owner starts over from the manuscript.
        inFlight = false
        notifyPagesPublishChanged(manuscriptId)
        failure = (typeof err.info === 'string' && err.info) || message(err.code) || '撤回失败。'
        statusLine.hidden = false
        statusLine.textContent = failure
        cancelBtn.textContent = '关闭'
      }
    }, 'danger')
    const cancelBtn = button('取消', () => finish(dismissal()), 'secondary')
    modal(prep.isRecall ? '撤回审核申请' : '撤回已发布书稿', [detail, warnBox, statusLine], [cancelBtn, okBtn])
    el('modal').addEventListener('close', dismissed)
  })
}

// The decision to install a bundled copy, from its preview. Null when that is no longer a first install.
async function firstInstall({key,bundle}) {
  const review=await api('preview',bundle)
  return review.key===key && review.action==='install' && review.revision===0 && review.generation===0 ?
    {key,change:{action:'install',digest:review.digest,revision:0,generation:0,requestId:nextId()},package:bundle,seal:review.seal} : null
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
    const input=await firstInstall(item)
    if (input) await commit(input,item.name)
    else await refresh()
  }
  if (snapshot.home?.action==='prepare') {
    // The Host still validates the sealed revision and generation if two browsers race.
    if (navigator.locks) await navigator.locks.request('longe:prepare-home',prepare)
    else await prepare()
  }
  const app=homeApp()
  if (snapshot.home?.action!=='open' || !app || connection.unavailable) return
  await openApp(app)
  // The workbench does not wait for the rest. What went wrong there is on its own row in 应用管理.
  launchBeside().catch(error => { if (error.code==='UNAUTHORIZED') report(error) })
}
// R-44, S-46. The rest of what came with Longe, once the workbench is open. The Host names what may be installed
// without asking, and names it once. Each goes through the normal preview, trial and receipt. None of it opens a
// dialog, takes the focus or holds up the page. Nobody confirmed anything, so nothing here is remembered as the
// owner's unanswered request: the next state says what became of it.
async function launchBeside() {
  const wanted=()=>(snapshot.bundled || []).filter(item=>item.prepare).map(item=>item.key)
  if (!wanted().length) return
  async function install() {
    await refresh()
    const keys=wanted()
    if (!keys.length || connection.unavailable) return
    for (const row of (await api('catalogue')).filter(item=>keys.includes(item.key))) {
      try {
        const input=await firstInstall(row)
        if (!input) continue
        const copy=await api('trial',input)
        input.trial={stamp:copy.stamp,ready:await runTrial(copy)}
        if (connection.ended) return
        unasked.set(row.key,input.change.requestId)
        await api('actions',input)
      } catch (error) {
        // One that cannot be installed stops neither the workbench nor the next one.
        if (error.code==='UNAUTHORIZED') throw error
      } finally {
        unasked.delete(row.key)
        changes.postMessage('changed')
        await refresh()
      }
    }
  }
  // Two windows at once: the second finds it done. Where there is no such lock, the Host refuses the second.
  if (navigator.locks) await navigator.locks.request('longe:prepare-beside',install)
  else await install()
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
      viewId, api, getToken: () => token, message, failure, applicationDocument, wiring,
      drafts: { holdDraftPresence, askPageFlush, draftMessage, draftOperation, trackDraftWrite, confirmDraftLoss },
      present, dismissAuthority, runGitHubActionBridge, githubMergeCheck, changes, storage,
      captureNote: (session, answerSeq) => handleNoteCapture(session, answerSeq),
      copyGeneratedUi:surfaceCopies.copy,
      onUnauthorized: fn => { onUnauthorized = fn },
      getDark: () => dark,
      syncTheme(mode) {
        if (!['light','dark','system'].includes(mode)) return
        themeMode = mode
        dark = resolveDark()
      },
      setDark(next) {
        dark = !!next
        themeMode = dark ? 'dark' : 'light'
        document.documentElement.dataset.bootTheme = themeMode
        notifyShellTheme(themeMode)
        // D-67, R-63. The theme lives in the owner's profile, so the main window keeps this choice.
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
          // Earlier builds kept the identifier only: such a request can still be checked.
          const c = record.change
          const command = (c && c.requestId === record.requestId && typeof c.action === 'string' && c.action.length <= 32 &&
              Number.isSafeInteger(c.revision) && c.revision >= 0 && Number.isSafeInteger(c.generation) &&
              c.generation >= 0 && (c.digest === null || /^[a-f0-9]{64}$/.test(c.digest ?? '')))
            ? { change:c, name:typeof record.name === 'string' ? record.name.slice(0,48) : undefined }
            : null
          pendingOps.set(record.key, { requestId: record.requestId, local: true, status: 'idle', command })
        }
      }
    } catch { sessionStorage.removeItem(pendingKey) }
  }
  // A first failed state read has no list to preserve. Retry that read from
  // the gate without redeeming the one-time launcher ticket a second time.
  el('retryOpen').onclick = () => openWindow(home).catch(stopped)
  await openWindow(home)
}
let mainPresenceId = null
let mainLeaveDialog = null
let mainRegistration = null
let mainHidden = false
let checkingMainClose = false
let leavingMain = false
let pendingLayoutSession = null
let layoutWritable = false
let layoutSaveRev = 0

function sendMainPresenceCloseKeepalive() {
  if (!token || !mainPresenceId) return
  const id = mainPresenceId
  mainPresenceId = null
  try {
    fetch('/api/windows/close', {
      method: 'POST',
      keepalive: true,
      credentials: 'omit',
      headers: {
        'X-Longe-Client': 'ui',
        Authorization: 'Bearer ' + token,
        'Content-Type': 'application/json'
      },
      body: JSON.stringify({ windowId: id })
    }).catch(() => {})
  } catch { /* best-effort unload */ }
}

function registerMainPresence() {
  if (mainPresenceId || mainRegistration) return
  mainRegistration = api('windows/register?kind=main', {})
    .then(res => {
      mainPresenceId = res?.windowId || null
      if (mainHidden) sendMainPresenceCloseKeepalive()
    })
    .catch(() => {})
    .finally(() => { mainRegistration = null })
}

function hasMainLeaveWork() {
  const sessions = homePage()?.sessions || []
  const hasSessionWork = sessions.some(r => r.busy || r.pending)
  const hasHostPending = (snapshot?.applications || []).some(a => a.installation?.pending)
  return hasSessionWork || hasHostPending
}

// S-11. Selecting a session crosses the app message channel. Do not put its tabs in
// the workspace that happened to be active before the matching snapshot came back.
function restoreSessionReference(page) {
  const entry = pendingLayoutSession
  if (!entry || entry.opening || !page?.sessions || !page.port) return
  const match = page.sessions.find(row => row.session === entry.objectId &&
    (row.workspace || '') === entry.workspace && !row.broken && !row.archived && !row.tutorial)
  if (!match) {
    pendingLayoutSession = null
    el('barBrand')?.focus({ preventScroll: true })
    notice('上次的会话已不可用，请重新选择会话或前往应用管理。')
    return
  }
  entry.opening = true
  if (page.selected === entry.objectId) finishLayoutRestore(page)
  else page.port.postMessage({ selection: { action: 'open', session: match.session } })
}

function finishLayoutRestore(page) {
  const entry = pendingLayoutSession
  const selected = page.layoutSelection
  if (!entry?.opening || !selected || selected.session !== entry.objectId || page.selected !== entry.objectId) return
  pendingLayoutSession = null
  if (page.expired || selected.workspace !== entry.workspace ||
      (entry.workspace && !selected.folder) || workbenchContext()?.workspace !== entry.workspace) {
    el('barBrand')?.focus({ preventScroll: true })
    notice('上次的工作区不可用，请重新选择目录或前往应用管理。', true)
    return
  }
  if (entry.panel) rightPanel.restoreLayout(entry.panel)
  if (page !== active || document.querySelector('dialog[open]')) return
  if (entry.focusTarget === SLOTS.focusManagement) el('barBrand')?.focus({ preventScroll: true })
  else if (entry.focusTarget === SLOTS.focusComposer) page.port.postMessage({ selection: { action: 'compose' } })
  else if (rightPanel.open) el('projectPanel')?.querySelector('[role=tab][aria-selected=true]')?.focus({ preventScroll: true })
}

async function restoreBundledLayout() {
  try {
    const res = await api('layout/restore', {
      scope: 'bundled',
      displays: currentDisplays(),
      availableFocusTargets: [SLOTS.focusManagement, SLOTS.focusComposer, SLOTS.panelFiles, SLOTS.panelTrace, SLOTS.panelInfo, SLOTS.panelResults]
    })
    layoutSaveRev = Number.isInteger(res?.revision) ? res.revision : 0
    layoutWritable = !!res && !res.corrupted && !res.skippedCount && res.entries.every(e => e.slotId === SLOTS.windowMain)
    if (res?.corrupted) {
      notice('布局记录已损坏，已使用默认布局；原有会话和文件未被改动。应用管理入口仍可使用。', true)
      return res
    }
    if (res?.skippedCount > 0) {
      notice('已跳过 ' + res.skippedCount + ' 条无法识别的布局条目，其余已照常恢复。')
    }
    const mainEntry = (res?.entries || []).find(e => e.slotId === SLOTS.windowMain)
    if (mainEntry) {
      if (mainEntry.outcome === 'dropToManagement') {
        navigate('library')
        notice('上次保存的应用当前不可用，已回到应用管理，未恢复旧授权。')
        return res
      }
      if (mainEntry.bounds && homePage() && !document.fullscreenElement) applyWindowBounds(mainEntry.bounds)
      if (mainEntry.objectKind === 'session' && (mainEntry.outcome !== 'fallbackFocus' || mainEntry.reason === 'focus_missing') && homePage()) {
        pendingLayoutSession = { ...mainEntry, opening: false }
        restoreSessionReference(homePage())
      }
      if (mainEntry.outcome === 'fallbackFocus') {
        const target = resolveFocusTarget(mainEntry.focusTarget, res.availableFocusTargets || [SLOTS.focusManagement])
        if (target === SLOTS.focusManagement) el('barBrand')?.focus({ preventScroll: true })
        else el('title')?.focus({ preventScroll: true })
        if (mainEntry.reason === 'workspace_revoked' || mainEntry.reason === 'workspace_missing') {
          notice('上次的工作区已失效或已撤回授权，请重新选择目录或前往应用管理；未重新授权或覆盖文件。', true)
        }
      }
    }
    return res
  } catch {
    return null
  }
}

function saveMainLayoutSnapshot() {
  if (!layoutWritable || pendingLayoutSession || !token || connection.ended || connection.unavailable || !homePage()) return
  const page = homePage()
  const row = page.sessions?.find(r => r.session === page.selected)
  if (!row || row.tutorial || row.archived || row.broken) return
  const ws = row.workspace || ''
  const panel = rightPanel?.getLayoutState?.() || null
  const focusTarget = document.activeElement === el('barBrand') ? SLOTS.focusManagement
    : el('projectPanel')?.contains(document.activeElement) && panel?.activeSlot ? panel.activeSlot : SLOTS.focusComposer
  const entry = buildLayoutEntry({
    appIdentity: 'ai.longe.workbench',
    slotId: SLOTS.windowMain,
    objectKind: 'session',
    objectId: page.selected,
    bounds: { x: window.screenX, y: window.screenY, width: window.outerWidth, height: window.outerHeight },
    workspace: ws,
    focusTarget, panel
  })
  if (!entry) return
  try {
    fetch('/api/layout', {
      method: 'POST', keepalive: true, credentials: 'omit', redirect: 'error',
      headers: { 'X-Longe-Client': 'ui', Authorization: 'Bearer ' + token, 'Content-Type': 'application/json' },
      body: JSON.stringify({ revision: layoutSaveRev, entries: [entry] })
    }).catch(() => {})
  } catch { /* Non-fatal; layout persistence must never block work. */ }
}

// D-77. Unregister only on pagehide. Browsers may refuse to close a tab the user opened.
function closeMainWindow() {
  leavingMain = true
  window.close()
  setTimeout(() => {
    if (mainHidden) return
    leavingMain = false
    notice('请用浏览器的关闭按钮关闭此窗口。')
  }, 400)
}

async function requestCloseMainWindow() {
  if (mainLeaveDialog?.open || checkingMainClose || leavingMain) return
  checkingMainClose = true
  try {
    await mainRegistration
    const page = homePage()
    const selectedRow = page?.sessions?.find(row => row.session === page.selected)
    const workspace = selectedRow?.workspace || ''
    const workspaceName = selectedRow?.alias || selectedRow?.project || ''
    const query = new URLSearchParams({ windowId: mainPresenceId || '', workspace })
    const summary = await api('windows/leave-summary?' + query)
    if (mainHidden) return
    const hasItems = (summary?.running?.length || 0) + (summary?.pending?.length || 0) + (summary?.unresolved?.length || 0) > 0
    if (summary?.isLastWindow && hasItems) {
      mainLeaveDialog = renderLeaveDialog({
        node,
        summary,
        onLeave: () => {
          mainLeaveDialog = null
          closeMainWindow()
        },
        onStay: () => { mainLeaveDialog = null },
        resolveWorkspaceLabel: ws => (ws && workspace && ws === workspace ? (workspaceName || '当前工作区') : ''),
        canStop: item => !!homePage()?.lease && item.workspace != null,
        onStopTask: async item => {
          const page = homePage()
          if (!page?.lease) throw failure('STALE')
          const result = await stopListedTask(item, input => api('service', {
            key: page.key, generation: page.generation, token: page.lease.token, operation: 'stop', input
          }))
          changes.postMessage('sessions')
          return result
        }
      })
      return
    }
  } catch { /* Never block leaving if summary lookup fails (D-77). */ }
  finally { checkingMainClose = false }
  closeMainWindow()
}

if (!isDetachedWindow) {
  el('closeMainWindow').onclick = () => {
    closeRuntimeDialog(true)
    requestCloseMainWindow()
  }
  window.addEventListener('longe:request-close', requestCloseMainWindow)
  window.addEventListener('pagehide', () => {
    mainHidden = true
    saveMainLayoutSnapshot()
    sendMainPresenceCloseKeepalive()
  })
  window.addEventListener('pageshow', event => {
    if (!event.persisted) return
    mainHidden = leavingMain = false
    registerMainPresence()
  })
  window.addEventListener('beforeunload', e => {
    if (!leavingMain && hasMainLeaveWork()) e.preventDefault()
  })
}

async function openWindow(home) {
  const retry = el('retryOpen')
  if (retry.disabled || connection.ended || snapshot) return
  retry.disabled = true
  retry.textContent = '连接中…'
  if (!retry.hidden) el('hint').textContent = '正在连接…'
  windowPhase = home ? 'launching' : 'booting'
  try {
    const [state] = await Promise.all([api('state'),readPreferences(),readRail(),readRailGroups(),readPacking(),readLoopback(),readAccounts(),remote.refresh()])
    if (connection.ended) return
    // R-61. This isolated Host has never held a profile lease. A damaged
    // existing profile has view=diagnostics and retains the recovery UI.
    if (state.view === 'management' && state.diagnostic === 'READ_ONLY' && !state.applications.length) {
      windowPhase = 'ready'
      pageTitle('应用管理')
      showGate('应用管理', '还没有本机档案。请先打开 Longe，再重新打开应用管理。')
      return
    }
    registerMainPresence()
    // Preparing the home app can take longer than the read. Retire the
    // recovery action before the first launch or it could start a second one.
    if (!retry.hidden) showGate('正在打开 Longe…','')
    acceptState(state)
  } catch (error) {
    if (!connection.ended) windowPhase = 'booting'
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
  if (windowPhase === 'launching') {
    try {
      if (!hasLocalPending()) await launchHome()
    } catch (error) {
      if (error.code==='UNAUTHORIZED') throw error
      await refresh()
      report(error)
    } finally {
      if (!connection.ended) windowPhase = 'ready'
      if (token && snapshot) draw()
    }
  } else if (!connection.ended) {
    windowPhase = 'ready'
  }
  if (hasLocalPending()) query().catch(report)
  await restoreBundledLayout()
}
// R-46, D-124. Top-left Longe brand is the single top-bar entry to application management.
function openManagement() {
  history.replaceState(null,'','/apps')
  navigate('library')
  refresh().catch(report)
}
el('barBrand').onclick = openManagement
el('storageCleanup').onclick = e => openStorage(e.currentTarget,true)
el('storageCheck').onclick = () => recheckStorage().catch(report)
el('storageDetails').onclick = e => openStorage(e.currentTarget,false)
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
el('first').onclick = el('add').onclick = () => addApplication()
el('bundled').onclick = el('firstBundled').onclick = async () => {
  if (isBusy() || storage.paused || connection.ended) return
  mutationPhase = 'previewing'
  renderPacking()
  let available = null
  try {
    if (snapshot?.home?.action==='prepare') {
      mutationPhase = 'idle'
      await launchHome()
      return
    }
    await refresh()
    const offered = bundledOffers()
    available = (await api('catalogue')).filter(row => offered.some(item => item.key === row.key))
    if (!available.length) throw failure('UNAVAILABLE')
  } catch(e) {
    if (mutationPhase === 'previewing') mutationPhase = 'idle'
    renderPacking()
    report(e)
    return
  }
  if (mutationPhase === 'previewing') mutationPhase = 'idle'
  renderPacking()
  if (connection.ended) return
  expectedKey=null
  const select=row=>preview(new File([JSON.stringify(row.bundle)],row.name+' · 随附签名包'),
    snapshot.applications.find(app=>app.key===row.key)?.installation ?? {fingerprint:row.keyFingerprint})
  try {
    if (available.length===1) await select(available[0])
    else modal('随附应用',[bundledList(available,select)],[button('取消',close,'secondary')])
  } catch(e) { report(e) }
}
el('file').onchange = e => preview(e.target.files[0]).catch(report)
el('search').oninput = renderList
el('query').onclick = () => query().catch(report)
el('exportOld').onclick = () => exportData(null).catch(report)
el('dismiss').onclick = close
el('modal').oncancel = e => { if (isBusy()) e.preventDefault() }
el('modal').addEventListener('close', () => { detailView = null; appWorkers.closed() })
backdropClose(el('modal'), close)
function autoRefresh(changed=false) {
  if (!isBusy() && snapshot && (!el('modal').open || detailView)) connection.refresh(changed).catch(report)
}
if (!isDetachedWindow) {
  window.addEventListener('focus',() => autoRefresh())
  window.addEventListener('online',() => { if (connection.unavailable) autoRefresh() })
}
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
if (!isDetachedWindow) {
  changes.onmessage = event => {
    if (connection.ended) return
    if (event.data?.type === 'reattach') { reattachView(event.data.view).catch(report); return }
    if (event.data?.type === 'storage') { storage.accept(event.data.snapshot);return }
    if (event.data?.type === 'saved') { deskband.saved(event.data.key);return }
    if (event.data?.type === 'desk' && event.data.name === 'agents') { window.focus();deskband.addAgent().catch(report);return }
    if (event.data==='preferences') { readPreferences();return }
    if (event.data==='packing') { readPacking().catch(report);return }
    if (event.data==='loopback') { readLoopback().then(() => settingsPage.sync({reason:'state'})).catch(report);return }
    if (event.data==='rail') { readRail();return }
    if (event.data==='railGroups') { readRailGroups();return }
    if (event.data==='remote') { remote.refresh().catch(report);return }
    if (event.data==='accounts') { readAccounts().then(() => notifyPagesAccountChanged(false)).catch(report);return }
    if (event.data==='sessions') { homePage()?.port?.postMessage({selection:{action:'refresh',reason:'sync'}});return }
    pollUsageBadges()
    autoRefresh(true)
  }
}

// R-66, R-68: Receive allowlisted five-capability events from the isolated WKContentWorld native shell bridge.
window.addEventListener('longe:shell-event', async event => {
  const detail = event?.detail
  if (!detail || typeof detail !== 'object') return
  const { capability, action, payload } = detail
  if (capability === 'appearance' && action === 'platform' && payload?.platform) {
    document.documentElement.dataset.platform = String(payload.platform)
    return
  }
  if (capability === 'menu' && action === 'apps') {
    if (!connection.ended && !isDetachedWindow) openManagement()
    return
  }
  if (capability === 'menu' && action === 'settings') {
    if (!connection.ended && !isDetachedWindow) {
      if (settingsPage?.isOpen?.()) settingsPage.close(true)
      else settingsPage.open('general', { trigger: el('openSettings') })
    }
    return
  }
  if (capability === 'hostExited') {
    stopped(failure('OFFLINE'))
    return
  }
  if (capability === 'session' && action === 'renew' && typeof payload?.ticket === 'string') {
    if (connection.ended || !token) return
    try {
      const response = await fetch('/api/session', {
        method: 'POST',
        credentials: 'omit',
        cache: 'no-store',
        headers: { 'X-Longe-Client': 'ui', 'Content-Type': 'application/json' },
        body: JSON.stringify({ ticket: payload.ticket })
      })
      if (!response.ok) return
      const granted = await response.json()
      if (!granted?.session || connection.ended) return
      token = granted.session
      sessionStorage.setItem(credential, token)
      wiring.renewSession?.()
      terminals.renewStream?.()
    } catch { /* Next scheduled renewal or wake will retry without forcing stopped(). */ }
    return
  }
  if (capability === 'update') {
    window.dispatchEvent(new CustomEvent('longe:update-event', { detail: { action, payload } }))
  }
})
start().catch(stopped)
