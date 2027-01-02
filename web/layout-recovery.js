// S-11 / S-32 (D-72, D-77). Pure layout slot registry, forbidden-field filtering, display clamping,
// and focus-fallback helpers shared by shell.js, rightpanel.js, and detached.js.
// Mirrors Longe.Core.LayoutRecovery and Formal.Views.

export const SLOTS = Object.freeze({
  panelTerminal: 'longe.panel.terminal',
  panelFiles: 'longe.panel.files',
  panelTrace: 'longe.panel.trace',
  panelLiupei: 'longe.panel.liupei',
  panelInfo: 'longe.panel.info',
  panelResults: 'longe.panel.results',
  windowMain: 'longe.window.main',
  windowDetachedSession: 'longe.window.detached.session',
  windowDetachedTools: 'longe.window.detached.tools',
  windowDetachedReview: 'longe.window.detached.review',
  windowDetachedTutorial: 'longe.window.detached.tutorial',
  windowDetachedApplication: 'longe.window.detached.application',
  focusManagement: 'longe.focus.management',
  focusComposer: 'longe.focus.composer'
})

const LEGACY_PANEL_MAP = Object.freeze({
  terminal: SLOTS.panelTerminal,
  files: SLOTS.panelFiles,
  trace: SLOTS.panelTrace,
  liupei: SLOTS.panelLiupei,
  info: SLOTS.panelInfo,
  results: SLOTS.panelResults
})

const BARE_PANEL_MAP = Object.freeze({
  [SLOTS.panelTerminal]: 'terminal',
  [SLOTS.panelFiles]: 'files',
  [SLOTS.panelTrace]: 'trace',
  [SLOTS.panelLiupei]: 'liupei',
  [SLOTS.panelInfo]: 'info',
  [SLOTS.panelResults]: 'results'
})

const LONGE_SLOT_RE = /^longe\.[a-z0-9][a-z0-9_-]{0,47}(\.[a-z0-9][a-z0-9_-]{0,47})*$/
// D-72. Use the full installation package ID and one final slot component.
function isAppSlot(value) {
  if (typeof value !== 'string' || value.length > 181 || !value.startsWith('app.')) return false
  const split = value.lastIndexOf('.')
  const pkg = value.slice(4, split)
  return pkg.length <= 128 && pkg.includes('.') &&
    pkg.split('.').every(label => /^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?$/.test(label)) &&
    /^[a-z0-9][a-z0-9_-]{0,47}$/.test(value.slice(split + 1))
}

const FORBIDDEN_KEYS = new Set([
  'viewid', 'generation', 'token', 'lease', 'ticket', 'draft', 'body', 'text',
  'content', 'credential', 'apikey', 'secret', 'password', 'approval', 'decision',
  'receipt', 'authorization', 'commandhistory', 'messages'
])

export const MIN_WINDOW_WIDTH = 320
export const MIN_WINDOW_HEIGHT = 240

export function isValidSlotId(slotId) {
  return (typeof slotId === 'string' && slotId.length <= 128 && LONGE_SLOT_RE.test(slotId)) || isAppSlot(slotId)
}

export function normalizePanelSlot(raw) {
  if (typeof raw !== 'string') return null
  if (Object.hasOwn(LEGACY_PANEL_MAP, raw)) return LEGACY_PANEL_MAP[raw]
  if (Object.hasOwn(BARE_PANEL_MAP, raw)) return raw
  return isAppSlot(raw) ? raw : null
}

export function barePanelKind(slotId) {
  return Object.hasOwn(BARE_PANEL_MAP, slotId) ? BARE_PANEL_MAP[slotId] : null
}

// R-23: sandboxed pages may never request the terminal slot.
export function isAllowedSandboxPanelSlot(raw) {
  const normalized = normalizePanelSlot(raw)
  return !!normalized && normalized !== SLOTS.panelTerminal
}

export function hasForbiddenLayoutKey(value) {
  if (!value || typeof value !== 'object') return false
  if (Array.isArray(value)) return value.some(hasForbiddenLayoutKey)
  for (const [k, v] of Object.entries(value)) {
    if (FORBIDDEN_KEYS.has(k.toLowerCase())) return true
    if (hasForbiddenLayoutKey(v)) return true
  }
  return false
}

export function windowSlotForKind(objectKind) {
  switch (objectKind) {
    case 'session': return SLOTS.windowDetachedSession
    case 'tools': return SLOTS.windowDetachedTools
    case 'review': return SLOTS.windowDetachedReview
    case 'tutorial': return SLOTS.windowDetachedTutorial
    case 'application': return SLOTS.windowDetachedApplication
    default: return SLOTS.windowMain
  }
}

export function clampSpan(pos, size, displayStart, displaySize) {
  if (!(displaySize > 0)) return { pos: displayStart, size: 0 }
  const clampedSize = Math.min(Math.max(1, Math.round(size)), Math.round(displaySize))
  const maxPos = Math.round(displayStart) + (Math.round(displaySize) - clampedSize)
  const clampedPos = Math.min(Math.max(Math.round(pos), Math.round(displayStart)), maxPos)
  return { pos: clampedPos, size: clampedSize }
}

export function clampBoundsToDisplays(bounds, displays) {
  if (!bounds || !Array.isArray(displays)) return bounds
  const valid = displays.filter(d => d && Number.isFinite(d.x) && Number.isFinite(d.y) &&
    Number.isFinite(d.width) && d.width > 0 && Number.isFinite(d.height) && d.height > 0)
  if (!valid.length) return bounds
  const reqW = Math.max(MIN_WINDOW_WIDTH, Math.round(bounds.width || MIN_WINDOW_WIDTH))
  const reqH = Math.max(MIN_WINDOW_HEIGHT, Math.round(bounds.height || MIN_WINDOW_HEIGHT))
  const bx = Math.round(bounds.x || 0)
  const by = Math.round(bounds.y || 0)
  let target = valid[0]
  let bestArea = 0
  for (const d of valid) {
    const overlapW = Math.max(0, Math.min(bx + reqW, d.x + d.width) - Math.max(bx, d.x))
    const overlapH = Math.max(0, Math.min(by + reqH, d.y + d.height) - Math.max(by, d.y))
    const area = overlapW * overlapH
    if (area > bestArea) {
      bestArea = area
      target = d
    }
  }
  const h = clampSpan(bx, reqW, target.x, target.width)
  const v = clampSpan(by, reqH, target.y, target.height)
  return { x: h.pos, y: v.pos, width: h.size, height: v.size }
}

export function currentDisplays() {
  const s = window.screen
  if (s && Number.isFinite(s.availWidth) && s.availWidth > 0 && Number.isFinite(s.availHeight) && s.availHeight > 0) {
    return [{
      x: Number.isFinite(s.availLeft) ? Math.round(s.availLeft) : 0,
      y: Number.isFinite(s.availTop) ? Math.round(s.availTop) : 0,
      width: Math.round(s.availWidth),
      height: Math.round(s.availHeight)
    }]
  }
  return [{
    x: 0,
    y: 0,
    width: Math.max(MIN_WINDOW_WIDTH, window.innerWidth || 1024),
    height: Math.max(MIN_WINDOW_HEIGHT, window.innerHeight || 768)
  }]
}

export function applyWindowBounds(bounds, displays = currentDisplays()) {
  if (!bounds) return null
  const clamped = clampBoundsToDisplays(bounds, displays)
  if (!clamped) return null
  try {
    if (typeof window.moveTo === 'function' && Number.isFinite(clamped.x) && Number.isFinite(clamped.y))
      window.moveTo(clamped.x, clamped.y)
    if (typeof window.resizeTo === 'function' && Number.isFinite(clamped.width) && Number.isFinite(clamped.height))
      window.resizeTo(clamped.width, clamped.height)
  } catch { /* Browser may deny programmatic resize/move for non-popup windows. */ }
  return clamped
}

export function resolveFocusTarget(requested, available, fallback = SLOTS.focusManagement) {
  if (!Array.isArray(available) || !available.length) return fallback
  if (requested && available.includes(requested)) return requested
  for (const candidate of available) {
    if (isValidSlotId(candidate)) return candidate
  }
  return fallback
}

// D-72 point 2: strips any forbidden volatile/secret keys before sending layout metadata to Host.
export function buildLayoutEntry({ appIdentity, slotId, objectKind, objectId = '', workspace = '', bounds = null, focusTarget = null, panel = null }) {
  if (!appIdentity || !isValidSlotId(slotId) || !objectKind) return null
  const clean = {
    appIdentity,
    slotId,
    objectKind,
    objectId: typeof objectId === 'string' ? objectId : '',
    workspace: typeof workspace === 'string' ? workspace : ''
  }
  if (bounds && Number.isFinite(bounds.width) && Number.isFinite(bounds.height)) {
    clean.bounds = {
      x: Math.round(bounds.x || 0),
      y: Math.round(bounds.y || 0),
      width: Math.max(1, Math.round(bounds.width)),
      height: Math.max(1, Math.round(bounds.height))
    }
  }
  if (focusTarget && isValidSlotId(focusTarget)) clean.focusTarget = focusTarget
  if (panel && ['closed', 'open', 'maximized'].includes(panel.mode)) {
    const openSlots = Array.isArray(panel.openSlots)
      ? [...new Set(panel.openSlots.map(normalizePanelSlot).filter(Boolean))]
      : []
    const activeSlot = normalizePanelSlot(panel.activeSlot)
    clean.panel = {
      mode: panel.mode,
      ...(Number.isInteger(panel.width) && panel.width >= 0 ? { width: panel.width } : {}),
      ...(activeSlot ? { activeSlot } : {}),
      openSlots
    }
  }
  if (hasForbiddenLayoutKey(clean)) return null
  return clean
}

// D-77. A stale sheet must never redirect a stop request to a newer task in the same session.
export async function stopListedTask(item, stop) {
  if (!item.task) return '任务已结束'
  try {
    await stop({ session: item.id, task: item.task })
    return '已请求停止'
  } catch (error) {
    if (error.code === 'STALE') return '任务已结束'
    throw error
  }
}

// D-77 leave sheet shared by the main and detached shells.
export function renderLeaveDialog({ node, summary, onLeave, onStay, onStopTask, canStop = () => true, resolveWorkspaceLabel = null, title = '关闭最后一扇窗口' }) {
  const dlg = node('dialog', null, 'leaveSheet')
  dlg.setAttribute('aria-labelledby', 'leaveHeading')
  const head = node('div', null, 'leaveBar')
  const heading = node('h2', title)
  heading.id = 'leaveHeading'
  heading.tabIndex = -1
  const closeBtn = node('button', null, 'icon leaveClose')
  closeBtn.type = 'button'
  closeBtn.setAttribute('aria-label', '关闭')
  const closeSvg = document.createElementNS('http://www.w3.org/2000/svg', 'svg')
  closeSvg.setAttribute('aria-hidden', 'true')
  const closeUse = document.createElementNS('http://www.w3.org/2000/svg', 'use')
  closeUse.setAttribute('href', '#i-close')
  closeSvg.append(closeUse)
  closeBtn.append(closeSvg)
  head.append(heading, closeBtn)

  const body = node('div', null, 'leaveBody')
  body.append(node('p', '关闭后，任务会在后台继续，仍可能产生费用。重新打开窗口可查看进展。', 'leaveLead'))
  body.append(node('p', '离开（仅收起窗口）不会停止任务。请求停止后，请等到显示「已终止」。', 'leaveHint'))

  const sections = [
    ['仍在运行的任务', summary?.running || []],
    ['待处理', summary?.pending || []],
    ['结果待核对的操作（切勿重发）', summary?.unresolved || []]
  ]
  for (const [label, items] of sections) {
    if (!items.length) continue
    const sec = node('section', null, 'leaveSection')
    sec.append(node('h3', label + '（' + items.length + '）'))
    const ul = node('ul', null, 'leaveList')
    for (const item of items) {
      const li = node('li', null, 'leaveItem')
      const dot = node('span', null, 'leaveDot')
      dot.dataset.kind = item.kind || 'session'
      dot.setAttribute('aria-hidden', 'true')
      const text = node('div', null, 'leaveItemText')
      const status = item.phase === 'stopping' ? '停止中'
        : item.kind === 'session' ? '运行中'
        : item.kind === 'approval' ? '等待决定'
        : item.kind === 'operation' ? '结果待核对' : '办理中'
      const workspaceLabel = item.workspace
        ? ((typeof resolveWorkspaceLabel === 'function' ? resolveWorkspaceLabel(item.workspace) : '') || '当前工作区')
        : ''
      text.append(
        node('strong', item.label || item.id),
        node('span', [status, workspaceLabel].filter(Boolean).join(' · '), 'leaveItemMeta')
      )
      li.append(dot, text)
      if ((item.kind === 'session' || item.kind === 'approval') && item.task && item.phase !== 'stopping' && canStop(item) && typeof onStopTask === 'function') {
        const stopBtn = node('button', '请求停止', 'remove')
        stopBtn.type = 'button'
        stopBtn.onclick = async () => {
          stopBtn.disabled = true
          try {
            const result = await onStopTask(item)
            stopBtn.textContent = result
            const next = result === '已请求停止' ? '停止中' : result
            text.querySelector('.leaveItemMeta').textContent = [next, workspaceLabel].filter(Boolean).join(' · ')
          } catch {
            stopBtn.disabled = false
            stopBtn.textContent = '停止未确认，请重试'
          }
        }
        li.append(stopBtn)
      }
      ul.append(li)
    }
    sec.append(ul)
    body.append(sec)
  }

  const actions = node('div', null, 'leaveActions')
  const stayBtn = node('button', '留在这里', 'secondary')
  stayBtn.type = 'button'
  const leaveBtn = node('button', '直接离开（任务继续）', 'primary')
  leaveBtn.type = 'button'
  let settled = false
  const finish = action => {
    if (settled) return
    settled = true
    if (dlg.open) dlg.close()
    dlg.remove()
    if (action === 'leave') onLeave?.()
    else onStay?.()
  }
  closeBtn.onclick = () => finish('stay')
  stayBtn.onclick = () => finish('stay')
  leaveBtn.onclick = () => finish('leave')
  dlg.oncancel = e => { e.preventDefault(); finish('stay') }
  dlg.addEventListener('click', e => { if (e.target === dlg) finish('stay') })
  actions.append(stayBtn, leaveBtn)
  dlg.append(head, body, actions)
  document.body.append(dlg)
  dlg.showModal()
  leaveBtn.focus({ preventScroll: true })
  return dlg
}
