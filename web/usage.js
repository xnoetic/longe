// D-43 / D-44 / D-67 / D-75 / R-33. Single-screen trusted Host "用量与额度" panel with fixed-size single-strip cards,
// trailing circular quota rings, click-to-open full quota detail popover, and left-rail status badge sync.
// Communicates strictly through Host POST /api/usage with live workbench lease credentials.
import {
  backdropClose, closePopup, commandMenu, confirmSheet, entry, icon, iconButton,
  node, picker, searchBox, sheet, toggle
} from './controls.js'

const STATUS_META = {
  ok: { label: '正常', tone: 'ok' },
  refreshing: { label: '同步中', tone: 'sync' },
  never: { label: '待刷新', tone: '' },
  paused: { label: '已暂停', tone: '' },
  auth: { label: '凭据失效', tone: 'bad' },
  'rate-limited': { label: '限流退避', tone: 'warn' },
  error: { label: '查询失败', tone: 'warn' }
}

const RING_CIRCUMFERENCE = 53.407 // 2 * Math.PI * 8.5

// Monochrome ink-on-paper monograms aligned with DESIGN.md.
const PROVIDER_GLYPH = {
  codex: 'Cx',
  claude: 'Cl',
  'opencode-go': 'Go',
  commandcode: 'CC',
  kimi: 'Km',
  bigmodel: '智',
  zai: 'Z',
  devin: 'Dv',
  kiro: 'Kr',
  grok: 'Gk',
  deepseek: 'DS',
  antigravity: 'Ag',
  sub2api: 'S2'
}

function providerMark(providerId, providerName) {
  if (PROVIDER_GLYPH[providerId]) return PROVIDER_GLYPH[providerId]
  const raw = (providerName || providerId || '?').trim()
  return [...raw].slice(0, 2).join('')
}

function currencyMark(currency) {
  const code = String(currency || '').trim().toUpperCase()
  if (code === 'USD') return '$'
  if (code === 'CNY' || code === 'RMB' || code === 'JPY') return '¥'
  if (code === 'EUR') return '€'
  return '¤'
}

function isExhausted(item) {
  return item?.account?.enabled && Array.isArray(item.reading?.windows)
    && item.reading.windows.some(w => w.remainingPercent === 0)
}

function accountStatusInfo(item) {
  if (!item?.account?.enabled) return STATUS_META.paused
  if (item.status !== 'ok') return STATUS_META[item.status] || { label: item.status || '未知', tone: '' }
  if (isExhausted(item)) return { label: '额度耗尽', tone: 'bad' }
  const alerts = item.account.alerts || {}
  const crit = alerts.criticalPercent ?? 5
  const warn = alerts.warningPercent ?? 20
  const balWarn = alerts.balanceWarning ?? 5
  const windows = item.reading?.windows || []
  const balances = item.reading?.balances || []
  if (windows.some(w => w.remainingPercent != null && w.remainingPercent <= crit) || balances.some(b => b.remaining <= 0))
    return { label: '额度告急', tone: 'bad' }
  if (windows.some(w => w.remainingPercent != null && w.remainingPercent <= warn) || balances.some(b => b.remaining <= balWarn))
    return { label: '额度预警', tone: 'warn' }
  return STATUS_META.ok
}

function collectExhausted(accounts) {
  const items = []
  for (const item of accounts || []) {
    if (!item?.account?.enabled) continue
    for (const w of item.reading?.windows || []) {
      if (w.remainingPercent === 0) items.push({ item, window: w })
    }
  }
  return items.sort((a, b) => {
    const ta = a.window.resetsAt ? Date.parse(a.window.resetsAt) : Number.POSITIVE_INFINITY
    const tb = b.window.resetsAt ? Date.parse(b.window.resetsAt) : Number.POSITIVE_INFINITY
    return ta - tb
  })
}

export function summarizeUsage(snapshot) {
  const accounts = snapshot?.accounts || []
  const alerts = snapshot?.alerts || []
  const exhausted = collectExhausted(accounts).length
  const criticalAlerts = alerts.filter(a => a.severity === 'critical').length
  const actionableAlerts = alerts.filter(a => a.severity !== 'info').length
  return {
    total: accounts.length,
    alerts: actionableAlerts,
    critical: criticalAlerts,
    exhausted
  }
}

function formatNumber(n) {
  if (n == null || Number.isNaN(Number(n))) return ''
  const v = Number(n)
  if (Math.abs(v) >= 1_000_000) return (v / 1_000_000).toFixed(2).replace(/\.?0+$/, '') + 'M'
  if (Math.abs(v) >= 10_000) return (v / 1_000).toFixed(1).replace(/\.0$/, '') + 'K'
  return Number.isInteger(v) ? String(v) : v.toFixed(2).replace(/\.?0+$/, '')
}

function formatPercent(n) {
  if (n == null || Number.isNaN(Number(n))) return '未知'
  const v = Math.max(0, Math.min(100, Number(n)))
  if (v > 0 && v < 0.1) return '不足 0.1%' // Only an exhausted window reads 0%.
  return (Number.isInteger(v) ? String(v) : v.toFixed(1).replace(/\.0$/, '')) + '%'
}

function formatClock(iso, withSeconds = false) {
  if (!iso) return ''
  const d = new Date(iso)
  if (Number.isNaN(d.getTime())) return ''
  const now = new Date()
  const sameDay = d.getFullYear() === now.getFullYear() && d.getMonth() === now.getMonth() && d.getDate() === now.getDate()
  const hh = String(d.getHours()).padStart(2, '0')
  const mm = String(d.getMinutes()).padStart(2, '0')
  const ss = String(d.getSeconds()).padStart(2, '0')
  const time = withSeconds ? `${hh}:${mm}:${ss}` : `${hh}:${mm}`
  if (sameDay) return time
  return `${d.getMonth() + 1}/${d.getDate()} ${time}`
}

function formatCountdown(iso, nowMs, detailed = false) {
  if (!iso) return { text: '平台未提供重置时间', overdue: false }
  const target = Date.parse(iso)
  if (Number.isNaN(target)) return { text: '平台未提供重置时间', overdue: false }
  const diffSec = Math.floor((target - nowMs) / 1000)
  if (diffSec <= 0) return { text: detailed ? '已到重置时间，等待平台确认' : '已到重置时间', overdue: true }
  const days = Math.floor(diffSec / 86400)
  const hours = Math.floor((diffSec % 86400) / 3600)
  const mins = Math.floor((diffSec % 3600) / 60)
  const secs = diffSec % 60
  if (detailed) {
    if (days > 0) return { text: `${days} 天 ${hours} 小时 ${String(mins).padStart(2, '0')} 分`, overdue: false }
    if (hours > 0) return { text: `${hours} 小时 ${String(mins).padStart(2, '0')} 分 ${String(secs).padStart(2, '0')} 秒`, overdue: false }
    if (mins > 0) return { text: `${mins} 分 ${String(secs).padStart(2, '0')} 秒`, overdue: false }
    return { text: `${secs} 秒`, overdue: false }
  }
  if (days > 0) return { text: `${days}天${hours}小时后重置`, overdue: false }
  if (hours > 0) return { text: `${hours}小时${mins}分后重置`, overdue: false }
  if (mins > 0) return { text: `${mins}分钟后重置`, overdue: false }
  return { text: `${secs}秒后重置`, overdue: false }
}

function safeHttps(url) {
  return typeof url === 'string' && /^https:\/\//i.test(url.trim())
}

function windowTone(remaining, alerts) {
  if (remaining == null) return 'unknown'
  const crit = alerts?.criticalPercent ?? 5
  const warn = alerts?.warningPercent ?? 20
  if (remaining <= crit) return 'bad'
  if (remaining <= warn) return 'warn'
  return ''
}

function pickPrimaryWindow(windows, alerts) {
  if (!windows || windows.length === 0) return null
  const exhausted = windows.find(w => w.remainingPercent === 0)
  if (exhausted) return exhausted
  const warn = alerts?.warningPercent ?? 20
  let urgent = null
  for (const w of windows) {
    if (w.remainingPercent != null && Number(w.remainingPercent) <= warn) {
      if (!urgent || Number(w.remainingPercent) < Number(urgent.remainingPercent)) urgent = w
    }
  }
  return urgent || windows[0]
}

function hostOf(endpoint) {
  if (!endpoint) return ''
  try { return new URL(endpoint).host } catch { return endpoint }
}

function parseError(err) {
  if (!err) return '用量服务暂时不可用，请稍后重试。'
  if (err.code === 'conflict') return '账号刚刚在别处改过，已载入最新状态，请核对后再操作。'
  if (err.detail) return err.detail
  switch (err.code) {
    case 'not_found': return '账号不存在或已被移除。'
    case 'rate_limited': return '刷新过于频繁，请稍后再试。'
    case 'no_keychain': return '当前环境缺少设备安全存储，无法保存手动账号凭据。'
    case 'invalid': return '账号或字段格式不正确，请核对后重试。'
    case 'DENIED': return '当前工作台会话已失效，请重新打开工作台。'
    default: return err.message || '用量服务暂时不可用，请稍后重试。'
  }
}

/**
 * Opens the single-screen trusted Host Usage Centre modal.
 * Returns a controller handle { close, reload } so shell.js can dismiss on revocation or reload on provider edits.
 */
export function openUsage({ call, openModels, trigger, onSummary, onClose, container = null }) {
  // D-67 / D-75: Settings hosts the same single-screen panel inside its own page; it has no modal or close button.
  const embedded = !!container
  // Explicit view lifecycle: 'loading' | 'ready' | 'error' | 'closed'
  let viewPhase = 'loading'
  let snapshot = null
  let snapshotEpoch = 0
  let lastAcceptedEpoch = 0
  let loadingFlight = null
  let refreshingAll = false
  const refreshing = new Set()
  const refreshNext = new Set()
  const changing = new Set()
  let filterToggled = null // null = auto (open when >= 5 accounts); boolean when user explicitly toggles
  let searchText = ''
  let providerFilter = 'all'
  let actionError = '' // The last action that failed. Reloading the state keeps it on screen.
  let loadError = ''
  let cardNote = null
  let pendingFocus = null
  let highlightId = null
  let suppressScrollCloseUntil = 0
  let flashTimer = 0
  let noteTimer = 0
  let clockOffsetMs = 0
  let initialHydrated = false
  let deferredMenuEl = null
  let detailId = null
  let detailEl = null
  const isClosed = () => viewPhase === 'closed'
  const isLoading = () => viewPhase === 'loading'
  const seenRatios = new Map()
  const seenStamps = new Map()
  const freshIds = new Set()
  const freshTimers = new Map()

  const dialog = embedded ? node('div', null, 'usageCentre embedded') : node('dialog', null, 'usageCentre')
  // Menus opened from the panel stay inside it, so redraws know a menu is open and wait for it to close.
  if (embedded) dialog.dataset.popupHost = ''
  dialog.setAttribute('aria-labelledby', 'usageCentreTitle')

  // Header: single-row instrument bar with live telemetry capsule
  const header = node('header')
  const titles = node('div', null, 'ucHeadTitles')
  const heading = node('h2', '用量与额度')
  heading.id = 'usageCentreTitle'

  const livePill = node('div', null, 'ucLivePill')
  const liveDot = node('span', null, 'ucPulseDot')
  liveDot.setAttribute('aria-hidden', 'true')
  const subtitle = node('span', '正在同步额度…', 'ucHeadSub')
  const updatedHint = node('span', '', 'ucHeadUpdated')
  livePill.append(liveDot, subtitle, updatedHint)
  titles.append(heading, livePill)

  const actions = node('div', null, 'ucHeadActions')
  const filterBtn = iconButton('search', '筛选账号', () => toggleFilterBar(), 'ucFilterBtn')
  filterBtn.dataset.act = 'filter'
  filterBtn.setAttribute('aria-pressed', 'false')

  const refreshBtn = node('button', null, 'secondary ucHeadBtn')
  refreshBtn.type = 'button'
  refreshBtn.append(icon('refresh'), node('span', '刷新用量'))
  refreshBtn.onclick = e => { if (e.isTrusted) doRefresh(null) }

  const addBtn = node('button', null, 'primary ucHeadBtn')
  addBtn.type = 'button'
  addBtn.append(icon('plus'), node('span', '添加账号'))
  addBtn.onclick = e => {
    if (e.isTrusted && snapshot) {
      closeDetail(false)
      openAccountSheet(null)
    }
  }

  const closeBtn = iconButton('close', '关闭用量与额度', () => close(), 'ucCloseBtn')
  actions.append(filterBtn, refreshBtn, addBtn)
  if (embedded) closeBtn.hidden = true
  header.append(titles, actions, closeBtn)

  // Inline problem / vault notices
  const banners = node('div', null, 'ucBannerWrap')

  // Single-screen canvas
  const body = node('div', null, 'ucBody')

  dialog.append(header, banners, body)

  // Cmd+F / Ctrl+F opens and focuses the on-demand filter bar when accounts exist.
  dialog.addEventListener('keydown', e => {
    if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 'f' && (snapshot?.accounts?.length || 0) > 0) {
      e.preventDefault()
      closeDetail(false)
      if (!isFilterOpen()) {
        filterToggled = true
        renderAll(true)
      }
      body.querySelector('.ucToolbar input')?.focus()
    }
  })

  // Dismiss open detail popover when clicking outside it (except card trigger clicks, which toggle/switch cleanly).
  const pointerScope = embedded ? document : dialog
  const onOutsidePointer = e => {
    if (!detailEl || detailEl.contains(e.target)) return
    if (e.target.closest('.ucCardTrigger') || e.target.closest('.ucExhaustedLead')) return
    const r = dialog.getBoundingClientRect()
    const onBackdrop = e.target === dialog && (e.clientX < r.left || e.clientX > r.right || e.clientY < r.top || e.clientY > r.bottom)
    if (!onBackdrop) closeDetail(false)
  }
  pointerScope.addEventListener('pointerdown', onOutsidePointer, true)
  // In Settings, Esc first folds the detail popover; Settings itself closes only on the next Esc.
  if (embedded) {
    dialog.addEventListener('keydown', e => {
      if (e.key === 'Escape' && !e.defaultPrevented && detailId && !closePopup(true)) {
        e.preventDefault()
        closeDetail(true)
      }
    })
  }

  const onViewportResize = () => { if (detailEl) positionDetail() }
  addEventListener('resize', onViewportResize)
  body.addEventListener('scroll', () => { if (detailEl) positionDetail() }, { passive: true })

  // Live 1-second countdown ticker (updates cards AND open detail popover in place without stealing focus)
  const tickTimer = setInterval(() => {
    if (isClosed() || !snapshot) return
    const now = nowMs()
    for (const el of dialog.querySelectorAll('[data-reset-at]')) {
      const iso = el.dataset.resetAt
      const detailed = el.dataset.resetDetail === '1'
      const { text, overdue } = formatCountdown(iso, now, detailed)
      el.textContent = text
      el.classList.toggle('overdue', overdue)
      const exRow = el.closest('.ucExhaustedCard')
      if (exRow) {
        exRow.classList.toggle('overdue', overdue)
        const dot = exRow.querySelector('.ucPulseDot')
        if (dot) {
          dot.classList.toggle('warn', overdue)
          dot.classList.toggle('bad', !overdue)
        }
      }
    }
  }, 1000)

  function nowMs() {
    return Date.now() + clockOffsetMs
  }

  function isFilterOpen() {
    const count = snapshot?.accounts?.length || 0
    if (count === 0) return false
    if (searchText.trim() || providerFilter !== 'all') return true
    if (filterToggled !== null) return filterToggled
    return count >= 7
  }

  function toggleFilterBar() {
    closeDetail(false)
    const next = !isFilterOpen()
    filterToggled = next
    if (!next) clearFilters(false)
    renderAll(true)
    if (next) body.querySelector('.ucToolbar input')?.focus()
  }

  function action(label, act, onclick, cls = 'ucBtn') {
    const btn = node('button', label, cls)
    btn.type = 'button'
    btn.dataset.act = act
    btn.onclick = onclick
    return btn
  }

  const isBusy = item => item.account.enabled
    && (refreshingAll || refreshing.has(item.account.id) || item.status === 'refreshing')

  // Every redraw replaces the rows. The same control keeps the keyboard, and the canvas stays where it was.
  function focusKey() {
    const at = document.activeElement
    if (!at) return null
    if (detailEl && detailEl.contains(at)) {
      const dAct = at.closest('[data-detail-act]')?.dataset.detailAct
      return dAct ? { scope: 'detail', act: dAct } : { scope: 'detail', act: 'close' }
    }
    if (!body.contains(at)) return null
    if (at.matches('.ucToolbar input')) return { act: 'search', from: at.selectionStart, to: at.selectionEnd }
    const act = at.closest('[data-act]')?.dataset.act
    return act ? { act, row: at.closest('[data-row]')?.dataset.row } : null
  }
  function restoreFocus(key) {
    pendingFocus = null
    if (!key) return
    if (key.scope === 'detail') {
      if (!detailEl) return
      const target = detailEl.querySelector(`[data-detail-act="${CSS.escape(key.act)}"]`)
      if (target && !target.disabled) target.focus({ preventScroll: true })
      else if (target) pendingFocus = key
      return
    }
    if (key.act === 'search') {
      const input = body.querySelector('.ucToolbar input')
      input?.focus({ preventScroll: true })
      input?.setSelectionRange(key.from, key.to)
      return
    }
    const root = key.row ? body.querySelector(`[data-row="${CSS.escape(key.row)}"]`) : body
    const target = root?.querySelector(`[data-act="${CSS.escape(key.act)}"]`)
    if (target && !target.disabled) target.focus({ preventScroll: true })
    else if (target) pendingFocus = key // A busy button takes the keyboard back once it is usable.
  }

  function syncOpenCardAttributes() {
    for (const card of body.querySelectorAll('.ucCard')) {
      const active = card.dataset.accountId === detailId
      card.classList.toggle('is-open', active)
      card.querySelector('.ucCardTrigger')?.setAttribute('aria-expanded', String(active))
    }
  }

  function closeDetail(restore = false) {
    if (!detailId) return false
    const prevId = detailId
    detailId = null
    if (detailEl) {
      detailEl.remove()
      detailEl = null
    }
    syncOpenCardAttributes()
    if (restore && !isClosed()) {
      body.querySelector(`[data-row="${CSS.escape(prevId)}"] .ucCardTrigger`)?.focus({ preventScroll: true })
    }
    return true
  }

  function positionDetail() {
    if (!detailEl || !detailId) return
    const dbox = dialog.getBoundingClientRect()
    const anchor = body.querySelector(`[data-row="${CSS.escape(detailId)}"]`)
    const edge = 16
    detailEl.style.maxHeight = Math.min(440, innerHeight - edge * 2) + 'px'
    const w = detailEl.offsetWidth, h = detailEl.offsetHeight
    if (!anchor) {
      detailEl.style.left = Math.max(edge, Math.round(dbox.left + (dbox.width - w) / 2)) + 'px'
      detailEl.style.top = Math.max(edge, Math.round(dbox.top + (dbox.height - h) / 2)) + 'px'
      detailEl.dataset.place = 'below'
      return
    }
    const r = anchor.getBoundingClientRect()
    const bbox = body.getBoundingClientRect()
    if (r.bottom <= bbox.top + 8 || r.top >= bbox.bottom - 8) {
      if (performance.now() < suppressScrollCloseUntil) return
      closeDetail(false)
      return
    }
    const sideGap = 10, vGap = 8
    const isTwoCol = r.width < dbox.width * 0.72
    const preferRight = (r.left - dbox.left) <= (dbox.right - r.right)
    const canRight = r.right + sideGap + w <= innerWidth - edge
    const canLeft = r.left - sideGap - w >= edge

    if (isTwoCol && ((preferRight && canRight) || (!preferRight && canLeft))) {
      const goRight = preferRight ? canRight : !canLeft
      const left = goRight ? Math.round(r.right + sideGap) : Math.round(r.left - sideGap - w)
      const anchorMid = (r.top + r.bottom) / 2
      let top = Math.round(anchorMid - h / 2)
      if (bbox.height >= h + 20) {
        top = Math.max(Math.round(bbox.top + 10), Math.min(Math.round(bbox.bottom - h - 10), top))
      } else {
        top = Math.max(edge, Math.min(innerHeight - h - edge, top))
      }
      detailEl.style.left = left + 'px'
      detailEl.style.top = top + 'px'
      detailEl.dataset.place = goRight ? 'side-right' : 'side-left'
      return
    }

    const below = innerHeight - r.bottom - vGap - edge
    const above = r.top - vGap - edge
    const left = innerWidth <= 680
      ? Math.max(edge, Math.min(innerWidth - w - edge, Math.round(dbox.left + (dbox.width - w) / 2)))
      : Math.max(edge, Math.min(innerWidth - w - edge, Math.round(r.left)))
    let top, place = 'below'
    if (below >= h) {
      top = Math.round(r.bottom + vGap)
    } else if (above >= h) {
      top = Math.round(r.top - vGap - h)
      place = 'above'
    } else {
      top = Math.max(edge, Math.min(innerHeight - h - edge, Math.round(dbox.top + (dbox.height - h) / 2)))
    }
    detailEl.style.left = left + 'px'
    detailEl.style.top = top + 'px'
    detailEl.dataset.place = place
  }

  function openDetail(accountId) {
    closePopup()
    if (detailId === accountId && detailEl) {
      closeDetail(true)
      return
    }
    detailId = accountId
    syncOpenCardAttributes()
    if (!detailEl) {
      detailEl = node('div', null, 'ucDetail')
      detailEl.popover = 'manual'
      detailEl.setAttribute('role', 'dialog')
      detailEl.addEventListener('keydown', e => {
        if (e.key === 'Escape') {
          e.preventDefault()
          e.stopPropagation()
          closeDetail(true)
        }
      })
      dialog.append(detailEl)
      detailEl.showPopover()
    }
    paintDetail()
    positionDetail()
    detailEl.querySelector('[data-detail-act="close"]')?.focus({ preventScroll: true })
  }

  function paintDetail() {
    if (!detailEl || !detailId) return
    const item = (snapshot?.accounts || []).find(a => a.account.id === detailId)
    if (!item) {
      closeDetail(false)
      return
    }
    const acct = item.account
    const def = providerMap().get(acct.provider)
    const reading = item.reading
    const busy = isBusy(item)
    const statusInfo = busy ? STATUS_META.refreshing : accountStatusInfo(item)

    detailEl.setAttribute('aria-label', `${acct.name} 完整额度`)
    detailEl.replaceChildren()

    // Detail Header
    const head = node('div', null, 'ucDetailHead')
    const glyph = node('div', providerMark(acct.provider, def?.name), 'ucGlyph')
    glyph.setAttribute('aria-hidden', 'true')

    const h4 = node('h3', acct.name, 'ucDetailName truncate')
    const sub = node('div', null, 'ucDetailSub')
    if (reading?.plan) sub.append(node('span', reading.plan, 'ucPlan'))
    const metaTrail = [def?.name || acct.provider]
    if (acct.link) metaTrail.push(acct.link.explicit ? '已标记' : '自动关联')
    const endpointHost = hostOf(acct.endpoint) || acct.link?.host || ''
    if (endpointHost) metaTrail.push(endpointHost)
    else if (reading?.accountLabel) metaTrail.push(reading.accountLabel)
    sub.append(node('span', metaTrail.join(' · '), 'ucDetailMetaText truncate'))

    const tools = node('div', null, 'ucDetailTools')
    tools.append(node('span', statusInfo.label, 'ucStatus' + (statusInfo.tone ? ' ' + statusInfo.tone : '')))

    const rbtn = iconButton(
      'refresh',
      busy ? `正在刷新 ${acct.name}` : `刷新 ${acct.name}`,
      () => doRefresh(acct.id),
      'ucIconBtn' + (busy ? ' spinning' : '')
    )
    rbtn.dataset.detailAct = 'refresh'
    rbtn.disabled = !acct.enabled || busy

    const ebtn = iconButton('edit', `编辑 ${acct.name}`, () => {
      closeDetail(false)
      openAccountSheet(acct)
    }, 'ucIconBtn')
    ebtn.dataset.detailAct = 'edit'

    const xbtn = iconButton('close', '关闭额度详情', () => closeDetail(true), 'ucIconBtn')
    xbtn.dataset.detailAct = 'close'

    tools.append(rbtn, ebtn, xbtn)
    head.append(glyph, h4, tools, sub)
    detailEl.append(head)

    // Detail Body: complete list of quota windows & wallet balances
    const dbody = node('div', null, 'ucDetailBody')
    const windows = reading?.windows || []
    const balances = reading?.balances || []
    const warnThreshold = acct.alerts?.balanceWarning ?? 5

    if (windows.length > 0) {
      const winList = node('div', null, 'ucDetailWindows')
      const now = nowMs()
      windows.forEach((w, idx) => {
        const wbox = node('div', null, 'ucDetailWin')
        wbox.style.setProperty('--flow-delay', `${(idx * 0.35).toFixed(2)}s`)
        const wtone = windowTone(w.remainingPercent, acct.alerts)

        const wtop = node('div', null, 'ucWinTop')
        const wlead = node('div', null, 'ucWinLead')
        wlead.append(node('span', w.label, 'ucWinLabel'))
        if (w.used != null && w.limit != null) {
          wlead.append(node('span', `${formatNumber(w.used)} / ${formatNumber(w.limit)}${w.unit ? ' ' + w.unit : ''}`, 'ucWinUsed'))
        } else if (w.used != null) {
          wlead.append(node('span', `已用 ${formatNumber(w.used)}${w.unit ? ' ' + w.unit : ''}`, 'ucWinUsed'))
        }
        wtop.append(wlead, node(
          'span',
          w.remainingPercent != null ? `剩余 ${formatPercent(w.remainingPercent)}` : '未知',
          'ucWinPct' + (wtone ? ' ' + wtone : '')
        ))

        const track = node('div', null, 'ucTrack')
        track.setAttribute('role', 'progressbar')
        track.setAttribute('aria-label', `${acct.name} ${w.label}`)
        track.setAttribute('aria-valuemin', '0')
        track.setAttribute('aria-valuemax', '100')
        if (w.remainingPercent != null) track.setAttribute('aria-valuenow', String(Math.round(w.remainingPercent)))

        const fill = node('div', null, 'ucFill' + (wtone ? ' ' + wtone : ''))
        if (w.remainingPercent != null) {
          bindSmoothRatio(fill, `detail:${acct.id}:${w.id}`, Number(w.remainingPercent) / 100)
        }
        track.append(fill)
        wbox.append(wtop, track)

        if (w.resetsAt) {
          const cd = formatCountdown(w.resetsAt, now, true)
          const rline = node('div', null, 'ucDetailReset')
          const rcd = node('span', cd.text, cd.overdue ? 'overdue' : '')
          rcd.dataset.resetAt = w.resetsAt
          rcd.dataset.resetDetail = '1'
          rline.append(rcd, node('span', `· 重置时间 ${formatClock(w.resetsAt, true)}`))
          wbox.append(rline)
        }
        winList.append(wbox)
      })
      dbody.append(winList)
    }

    if (balances.length > 0) {
      const bList = node('div', null, 'ucDetailBalances')
      for (const b of balances) {
        const row = node('div', null, 'ucBalanceRow')
        const btone = b.remaining <= 0 ? ' bad' : b.remaining <= warnThreshold ? ' warn' : ''
        row.append(
          node('span', b.label || '可用余额', 'ucBalanceLabel'),
          node('span', `${formatNumber(b.remaining)} ${b.currency}`, 'ucBalanceVal' + btone)
        )
        bList.append(row)
      }
      dbody.append(bList)
    }

    if (item.error) {
      const note = node('div', null, 'ucCardNote ' + (item.errorCode === 'auth' ? 'bad' : 'warn'))
      note.append(node('span', item.error))
      if (item.errorCode === 'auth') {
        const fix = action(acct.link ? '模型提供方' : '更新凭据', 'fix', () => {
          closeDetail(false)
          if (acct.link && openModels) { leaveForModels() }
          else openAccountSheet(acct)
        }, 'ucInlineBtn')
        fix.dataset.detailAct = 'fix'
        note.append(fix)
      }
      dbody.append(note)
    } else if (!acct.enabled) {
      const note = node('div', null, 'ucCardNote')
      note.append(node('span', '已暂停自动巡检与提醒。'))
      const resumeBtn = action('启用', 'toggle', () => doToggleEnabled(acct), 'ucInlineBtn')
      resumeBtn.dataset.detailAct = 'toggle'
      resumeBtn.disabled = changing.has(acct.id)
      note.append(resumeBtn)
      dbody.append(note)
    } else if (windows.length === 0 && balances.length === 0) {
      const note = node('div', null, 'ucCardNote' + (busy ? ' is-syncing' : ''))
      note.append(node('span', busy ? '正在向平台同步最新额度…' : '尚未获取额度读数。'))
      if (!busy) {
        const qbtn = action('立即查询', 'refresh', () => doRefresh(acct.id), 'ucInlineBtn')
        qbtn.dataset.detailAct = 'query'
        note.append(qbtn)
      }
      dbody.append(note)
    }

    if (cardNote?.id === acct.id) {
      const toast = node('p', cardNote.text, 'ucCardToast')
      toast.setAttribute('role', 'status')
      dbody.append(toast)
    }

    detailEl.append(dbody)

    // Detail Footer
    const foot = node('div', null, 'ucDetailFoot')
    const al = acct.alerts || {}
    const stamp = item.updatedAt
      ? `更新于 ${formatClock(item.updatedAt, true)}${item.stale ? '（旧数据）' : ''}`
      : '尚未更新'
    foot.append(
      node('span', stamp),
      node('span', `预警 ≤${al.warningPercent ?? 20}% · 严重 ≤${al.criticalPercent ?? 5}%`)
    )
    detailEl.append(foot)
  }

  function leaveForModels() {
    if (!embedded) close()
    openModels()
  }

  function close() {
    if (isClosed()) return
    viewPhase = 'closed'
    deferredMenuEl = null
    removeEventListener('resize', onViewportResize)
    pointerScope.removeEventListener('pointerdown', onOutsidePointer, true)
    clearInterval(tickTimer)
    clearTimeout(flashTimer)
    clearTimeout(noteTimer)
    for (const timer of freshTimers.values()) clearTimeout(timer)
    freshTimers.clear()
    closeDetail(false)
    closePopup()
    for (const d of document.querySelectorAll('.uiDialog')) d.dispatchEvent(new Event('cancel', { cancelable: true }))
    if (!embedded && dialog.open) dialog.close()
    dialog.remove()
    onClose?.()
    if (!embedded && trigger && document.contains(trigger) && !trigger.hidden) {
      try { trigger.focus({ preventScroll: true }) } catch { /* ignore */ }
    }
  }

  if (!embedded) {
    dialog.oncancel = e => {
      e.preventDefault()
      if (e.target === dialog && !closePopup(true) && !closeDetail(true)) close()
    }
    dialog.addEventListener('close', () => close())
    backdropClose(dialog, () => {
      if (!closeDetail(true)) close()
    })
    document.body.append(dialog)
    dialog.showModal()
  } else {
    container.replaceChildren(dialog)
  }

  function markFresh(id) {
    freshIds.add(id)
    clearTimeout(freshTimers.get(id))
    freshTimers.set(id, setTimeout(() => {
      freshIds.delete(id)
      freshTimers.delete(id)
      body.querySelector(`[data-row="${CSS.escape(id)}"]`)?.classList.remove('just-updated')
    }, 900))
  }

  function acceptSnapshot(next, reqEpoch = ++snapshotEpoch) {
    if (isClosed()) return
    // Replies can arrive out of order. An older timestamp or superseded epoch never replaces a newer one.
    const nextMs = Date.parse(next?.now)
    const prevMs = Date.parse(snapshot?.now)
    if (snapshot) {
      if (Number.isFinite(nextMs) && Number.isFinite(prevMs) && nextMs < prevMs) return
      if (Number.isFinite(nextMs) && Number.isFinite(prevMs) && nextMs === prevMs && reqEpoch < lastAcceptedEpoch) return
    }
    lastAcceptedEpoch = Math.max(lastAcceptedEpoch, reqEpoch)
    for (const a of next?.accounts || []) {
      const id = a.account.id
      const prev = seenStamps.get(id)
      if (initialHydrated && a.updatedAt && a.updatedAt !== prev) markFresh(id)
      if (a.updatedAt) seenStamps.set(id, a.updatedAt)
    }
    initialHydrated = true
    snapshot = next
    viewPhase = 'ready'
    if (next?.now && Number.isFinite(nextMs)) clockOffsetMs = nextMs - Date.now()
    onSummary?.(next)
  }

  function providerMap() {
    const map = new Map()
    for (const p of snapshot?.providers || []) map.set(p.id, p)
    return map
  }

  function updateHeader() {
    const accounts = snapshot?.accounts || []
    const unlinked = snapshot?.unlinkedRoutes || []
    const summary = summarizeUsage(snapshot)
    const enabledCount = accounts.filter(a => a.account.enabled).length
    const loading = isLoading()
    const anySyncing = loading || refreshingAll || refreshing.size > 0
      || accounts.some(a => a.account.enabled && a.status === 'refreshing')

    const latestUpdated = accounts
      .map(a => a.updatedAt ? Date.parse(a.updatedAt) : 0)
      .reduce((m, t) => Math.max(m, t), 0)

    const isEmptyScreen = !loading && snapshot && accounts.length === 0
    dialog.classList.toggle('is-empty', isEmptyScreen && unlinked.length === 0)
    dialog.classList.toggle('is-syncing', anySyncing)

    let dotTone = 'ok'
    if (anySyncing) dotTone = 'sync'
    else if (accounts.length === 0 || enabledCount === 0) dotTone = 'idle'
    else if (summary.exhausted > 0 || summary.critical > 0) dotTone = 'bad'
    else if (summary.alerts > 0) dotTone = 'warn'
    liveDot.className = 'ucPulseDot ' + dotTone

    if (loading) {
      subtitle.textContent = '正在同步额度…'
      updatedHint.textContent = ''
    } else if (accounts.length === 0) {
      subtitle.textContent = '13 家平台只读关联'
      updatedHint.textContent = ''
    } else {
      const parts = [`${accounts.length} 个账号`]
      if (anySyncing) parts.push('同步中')
      else if (summary.exhausted > 0) parts.push(`${summary.exhausted} 项耗尽`)
      else if (summary.alerts > 0) parts.push(`${summary.alerts} 项提醒`)
      subtitle.textContent = parts.join(' · ')
      updatedHint.textContent = latestUpdated > 0
        ? `· ${formatClock(new Date(latestUpdated).toISOString())} 更新`
        : '· 每 5 分钟巡检'
    }

    const filterVisible = isFilterOpen()
    const filterActive = Boolean(searchText.trim()) || providerFilter !== 'all'
    filterBtn.hidden = loading || accounts.length === 0
    filterBtn.setAttribute('aria-pressed', String(filterVisible))
    filterBtn.classList.toggle('is-active', filterVisible || filterActive)

    refreshBtn.hidden = loading || accounts.length === 0
    refreshBtn.disabled = loading || refreshingAll || enabledCount === 0
    refreshBtn.classList.toggle('ucSpinning', refreshingAll)
    addBtn.hidden = loading || isEmptyScreen
    addBtn.disabled = loading || !snapshot

    // Banners
    banners.replaceChildren()
    for (const text of new Set([actionError, loadError].filter(Boolean))) {
      const box = node('div', null, 'ucProblem')
      box.setAttribute('role', 'alert')
      box.append(node('span', text))
      const dismiss = iconButton('close', '关闭提示', () => { actionError = loadError = ''; updateHeader() })
      box.append(dismiss)
      banners.append(box)
    }
    if (snapshot && snapshot.vaultAvailable === false) {
      const box = node('div', null, 'ucNotice')
      box.append(icon('alert'), node('span', '当前环境未检测到设备安全存储：自动关联的模型提供方仍可正常查询，手动添加账号需先启用系统钥匙串。'))
      banners.append(box)
    }
  }

  function renderAll(force = false) {
    if (isClosed()) return
    updateHeader()
    const openMenuEl = dialog.querySelector('.uiPopup:popover-open')
    if (openMenuEl && openMenuEl.isConnected && !force) {
      if (deferredMenuEl !== openMenuEl) {
        deferredMenuEl = openMenuEl
        openMenuEl.addEventListener('toggle', () => {
          if (deferredMenuEl === openMenuEl && (!openMenuEl.isConnected || !openMenuEl.matches(':popover-open'))) {
            deferredMenuEl = null
            if (!isClosed()) renderBody()
          }
        }, { once: true })
      }
      return
    }
    deferredMenuEl = null
    renderBody()
  }

  function renderBody() {
    const top = body.scrollTop
    const key = focusKey() || (document.activeElement === document.body || document.activeElement === dialog ? pendingFocus : null)
    drawBody()
    body.scrollTop = top
    if (detailId && detailEl) {
      paintDetail()
      positionDetail()
    }
    restoreFocus(key)
    showHighlighted()
  }

  function drawBody() {
    body.replaceChildren()
    if (isLoading()) {
      body.append(renderSkeleton())
      return
    }
    if (!snapshot) {
      const box = node('div', null, 'ucEmpty')
      box.append(node('h3', '未能读取用量状态'), node('p', loadError || '请稍后重试。'),
        action('重新加载', 'reload', () => loadState(true), 'primary'))
      body.append(box)
      return
    }
    renderSingleScreen()
  }

  function renderSkeleton() {
    const grid = node('div', null, 'ucSkeletonGrid')
    grid.setAttribute('aria-label', '正在加载用量数据')
    for (let i = 0; i < 2; i++) {
      const card = node('div', null, 'ucSkeletonCard')
      const head = node('div', null, 'ucSkelHead')
      head.append(node('div', null, 'ucSkelGlyph'), node('div', null, 'ucSkelBar title'), node('div', null, 'ucSkelBar pill'))
      const strip = node('div', null, 'ucSkelStrip')
      strip.append(node('div', null, 'ucSkelBar track'), node('div', null, 'ucSkelRing'), node('div', null, 'ucSkelRing'))
      card.append(head, strip)
      grid.append(card)
    }
    return grid
  }

  function renderSingleScreen() {
    const accounts = snapshot.accounts || []
    const unlinked = snapshot.unlinkedRoutes || []
    const pmap = providerMap()

    if (accounts.length === 0) {
      closeDetail(false)
      body.append(renderEmptyState(unlinked))
      return
    }

    // 1. Compact single-row Exhausted Quota live countdown ribbon
    const exhausted = collectExhausted(accounts)
    if (exhausted.length > 0) {
      const board = node('section', null, 'ucExhausted')
      board.setAttribute('aria-label', '额度耗尽倒计时')
      const now = nowMs()
      for (const { item, window: w } of exhausted) {
        const def = pmap.get(item.account.provider)
        const cd = formatCountdown(w.resetsAt, now, true)
        const row = node('article', null, 'ucExhaustedCard' + (cd.overdue ? ' overdue' : ''))
        row.dataset.row = `exhausted ${item.account.id} ${w.id}`

        const lead = node('button', null, 'ucExhaustedLead')
        lead.type = 'button'
        lead.title = `查看 ${item.account.name} 完整额度`
        lead.onclick = () => {
          highlightId = item.account.id
          if (searchText || providerFilter !== 'all') {
            clearFilters(true)
            renderAll(true)
          } else {
            showHighlighted()
          }
          openDetail(item.account.id)
        }
        const dot = node('span', null, 'ucPulseDot ' + (cd.overdue ? 'warn' : 'bad'))
        dot.setAttribute('aria-hidden', 'true')
        const reason = w.resetsAt && cd.overdue ? `${w.label}待重置` : `${w.label}已耗尽`
        lead.append(
          dot,
          node('span', item.account.name, 'ucExhaustedName truncate'),
          node('span', reason, 'ucExhaustedMeta truncate')
        )

        const tail = node('div', null, 'ucExhaustedTail')
        const quickRefresh = action('刷新', 'refresh', () => doRefresh(item.account.id), 'ucBtn ucHoverReveal')
        quickRefresh.disabled = isBusy(item)
        const timerEl = node('span', cd.text, 'ucCountdown')
        if (w.resetsAt) {
          timerEl.dataset.resetAt = w.resetsAt
          timerEl.dataset.resetDetail = '1'
        }
        tail.append(quickRefresh, timerEl)

        row.append(lead, tail)
        board.append(row)
      }
      body.append(board)
    }

    // 2. On-demand filter toolbar (auto-open at >= 5 accounts or toggled from header)
    if (isFilterOpen()) {
      body.append(filterToolbar(accounts, pmap))
    }

    // 3. Unified 2-column Fixed-Size Single-Strip Quota Card grid
    body.append(cardsHost)
    renderCards()

    // 4. Inline unlinked Model Provider routes strip (rendered only when unlinked routes exist)
    if (unlinked.length > 0) {
      body.append(renderUnlinkedSection(unlinked))
    }
  }

  // The toolbar outlives a redraw while the platforms stay the same, so typing or an open list is not cut off.
  const cardsHost = node('div', null, 'ucCardsHost')
  let toolbar = null, toolbarFor = ''
  function filterToolbar(accounts, pmap) {
    const activeProviderIds = [...new Set(accounts.map(a => a.account.provider))]
    if (providerFilter !== 'all' && !activeProviderIds.includes(providerFilter)) providerFilter = 'all'
    const options = [
      { value: 'all', label: `全部平台 (${accounts.length})` },
      ...activeProviderIds.map(pid => ({
        value: pid,
        label: pmap.get(pid)?.name || pid,
        meta: String(accounts.filter(a => a.account.provider === pid).length)
      }))
    ]
    const key = JSON.stringify(options)
    if (toolbar && toolbarFor === key) return toolbar
    toolbarFor = key
    const search = searchBox('搜索账号、平台或套餐', () => {
      searchText = search.item.value
      closeDetail(false)
      updateHeader()
      renderCards()
    })
    search.item.value = searchText
    const clear = search.box.querySelector('.uiIcon')
    if (clear) clear.hidden = !searchText
    const platform = picker('筛选平台', options, {
      value: providerFilter,
      onchange: val => {
        providerFilter = val
        closeDetail(false)
        updateHeader()
        renderCards()
      }
    })
    platform.dataset.act = 'platform'
    toolbar = node('div', null, 'ucToolbar')
    toolbar.append(search.box, platform)
    return toolbar
  }

  function clearFilters(keepOpen = true) {
    searchText = ''
    providerFilter = 'all'
    toolbar = null
    if (!keepOpen) filterToggled = false
  }

  function orderedAccounts(list) {
    const providerOrder = new Map((snapshot?.providers || []).map((p, idx) => [p.id, idx]))
    return [...list].sort((a, b) => {
      const pa = providerOrder.get(a.account.provider) ?? 999
      const pb = providerOrder.get(b.account.provider) ?? 999
      return pa - pb
    })
  }

  function renderCards() {
    const accounts = snapshot?.accounts || []
    const pmap = providerMap()
    const term = searchText.trim().toLocaleLowerCase()
    cardsHost.replaceChildren()

    const filtered = orderedAccounts(accounts).filter(item => {
      if (providerFilter !== 'all' && item.account.provider !== providerFilter) return false
      if (!term) return true
      const def = pmap.get(item.account.provider)
      const hay = [
        item.account.name,
        item.account.provider,
        def?.name,
        item.reading?.plan,
        item.reading?.accountLabel,
        item.account.link?.route,
        item.account.link?.routeDisplayName,
        item.account.link?.host,
        item.account.endpoint
      ].filter(Boolean).join(' ').toLocaleLowerCase()
      return hay.includes(term)
    })

    if (filtered.length === 0) {
      const empty = node('div', null, 'ucEmpty ucFilterEmpty')
      empty.append(node('h3', '没有符合筛选条件的账号'), node('p', '清空搜索词或切换回「全部平台」查看全部额度卡片。'))
      empty.append(action('清除筛选', 'clear', () => {
        clearFilters(true)
        renderAll(true)
        body.querySelector('.ucToolbar input')?.focus()
      }, 'secondary'))
      cardsHost.append(empty)
      return
    }

    const grid = node('div', null, 'ucGrid')
    for (const item of filtered) {
      grid.append(renderAccountCard(item, pmap.get(item.account.provider)))
    }
    cardsHost.append(grid)
  }

  function showHighlighted() {
    if (!highlightId) return
    const target = cardsHost.querySelector(`[data-row="${CSS.escape(highlightId)}"]`)
    highlightId = null
    if (!target) return
    suppressScrollCloseUntil = performance.now() + 550
    target.scrollIntoView({ behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth', block: 'nearest' })
    target.classList.add('flash')
    clearTimeout(flashTimer)
    flashTimer = setTimeout(() => target.classList.remove('flash'), 1600)
  }

  function openCardMenu(triggerBtn, acct) {
    closeDetail(false)
    const rows = [
      ['查看完整额度…', () => openDetail(acct.id)],
      ['编辑账号…', () => openAccountSheet(acct)],
      [acct.enabled ? '暂停查询' : '启用查询', () => doToggleEnabled(acct)]
    ]
    if (!acct.link) {
      rows.push(null, ['删除账号…', () => doRemove(acct), { danger: true }])
    } else if (acct.link.explicit) {
      rows.push(null, ['取消标记…', () => doUnlink(acct), { danger: true }])
    } else if (openModels) {
      rows.push(null, ['打开模型提供方…', () => { leaveForModels() }])
    }
    commandMenu(triggerBtn, rows, 'end')
  }

  function bindSmoothRatio(fill, key, ratio) {
    const clamped = Math.max(0, Math.min(1, ratio))
    const prev = seenRatios.get(key)
    seenRatios.set(key, clamped)
    if (prev === undefined) {
      fill.style.setProperty('--pct', '0')
      requestAnimationFrame(() => fill.style.setProperty('--pct', clamped.toFixed(4)))
    } else if (Math.abs(prev - clamped) > 0.0005) {
      fill.style.setProperty('--pct', prev.toFixed(4))
      requestAnimationFrame(() => fill.style.setProperty('--pct', clamped.toFixed(4)))
    } else {
      fill.style.setProperty('--pct', clamped.toFixed(4))
    }
  }

  function createSvgNode(tag, attrs = {}) {
    const el = document.createElementNS('http://www.w3.org/2000/svg', tag)
    for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, String(v))
    return el
  }

  function renderWindowRing(acct, w) {
    const wtone = windowTone(w.remainingPercent, acct.alerts)
    const ring = node('span', null, 'ucRing' + (w.remainingPercent === 0 ? ' is-empty' : ''))
    const pctText = w.remainingPercent != null ? `剩余 ${formatPercent(w.remainingPercent)}` : '未知'
    ring.title = `${w.label}：${pctText}`

    const svg = createSvgNode('svg', { viewBox: '0 0 20 20', class: 'ucRingSvg', 'aria-hidden': 'true' })
    svg.append(createSvgNode('circle', { class: 'ucRingTrack', cx: 10, cy: 10, r: 8.5 }))

    const arc = createSvgNode('circle', {
      class: 'ucRingArc' + (wtone ? ' ' + wtone : ''),
      cx: 10,
      cy: 10,
      r: 8.5,
      'stroke-dasharray': RING_CIRCUMFERENCE.toFixed(2)
    })
    const ratio = w.remainingPercent != null ? Math.max(0, Math.min(1, Number(w.remainingPercent) / 100)) : 0
    const key = `ring:${acct.id}:${w.id}`
    const prev = seenRatios.get(key)
    seenRatios.set(key, ratio)
    const offsetFor = r => (RING_CIRCUMFERENCE * (1 - r)).toFixed(2)
    if (prev === undefined) {
      arc.style.setProperty('--ring-offset', RING_CIRCUMFERENCE.toFixed(2))
      requestAnimationFrame(() => arc.style.setProperty('--ring-offset', offsetFor(ratio)))
    } else if (Math.abs(prev - ratio) > 0.0005) {
      arc.style.setProperty('--ring-offset', offsetFor(prev))
      requestAnimationFrame(() => arc.style.setProperty('--ring-offset', offsetFor(ratio)))
    } else {
      arc.style.setProperty('--ring-offset', offsetFor(ratio))
    }
    svg.append(arc)

    if (w.remainingPercent === 0) {
      svg.append(createSvgNode('circle', { class: 'ucRingZero', cx: 10, cy: 10, r: 2 }))
    }
    ring.append(svg)
    return ring
  }

  function renderBalanceRing(b, warnThreshold) {
    const btone = b.remaining <= 0 ? ' bad' : b.remaining <= warnThreshold ? ' warn' : ''
    const ring = node('span', currencyMark(b.currency), 'ucRing is-balance' + btone)
    ring.title = `${b.label || '可用余额'}：${formatNumber(b.remaining)} ${b.currency}`
    return ring
  }

  function renderAccountCard(item, def) {
    const acct = item.account
    const reading = item.reading
    const busy = isBusy(item)
    const statusInfo = busy ? STATUS_META.refreshing : accountStatusInfo(item)
    const isOpen = detailId === acct.id
    const card = node('article', null, [
      'ucCard',
      !acct.enabled ? 'is-paused' : '',
      busy ? 'is-busy' : '',
      isOpen ? 'is-open' : '',
      freshIds.has(acct.id) ? 'just-updated' : ''
    ].filter(Boolean).join(' '))
    card.dataset.accountId = card.dataset.row = acct.id
    card.onclick = e => {
      if (!e.target.closest('button, a')) openDetail(acct.id)
    }

    // Row 1 (Fixed 26px): Monochrome monogram + clickable card title trigger + status & quick icon tools
    const head = node('div', null, 'ucCardHead')
    const glyph = node('div', providerMark(acct.provider, def?.name), 'ucGlyph')
    glyph.setAttribute('aria-hidden', 'true')

    const cardTrigger = node('button', null, 'ucCardTrigger')
    cardTrigger.type = 'button'
    cardTrigger.dataset.act = 'detail'
    cardTrigger.setAttribute('aria-haspopup', 'dialog')
    cardTrigger.setAttribute('aria-expanded', String(isOpen))
    cardTrigger.setAttribute('aria-label', `${acct.name}，点击查看完整额度`)
    cardTrigger.onclick = () => openDetail(acct.id)

    const metaParts = [def?.name || acct.provider]
    if (reading?.plan) metaParts.push(reading.plan)
    cardTrigger.title = `${acct.name} · ${metaParts.join(' · ')}（点击查看完整额度）`
    cardTrigger.append(node('span', acct.name, 'ucCardName'))

    const tools = node('div', null, 'ucCardTools')
    // Hide redundant "正常" pill on resting healthy cards; show quiet borderless status only for noteworthy states.
    if (statusInfo.tone !== 'ok') {
      tools.append(node('span', statusInfo.label, 'ucStatus' + (statusInfo.tone ? ' ' + statusInfo.tone : '')))
    }

    const hoverTools = node('div', null, 'ucCardHoverTools')
    const rbtn = iconButton(
      'refresh',
      busy ? `正在刷新 ${acct.name}` : `刷新 ${acct.name}`,
      () => doRefresh(acct.id),
      'ucIconBtn' + (busy ? ' spinning' : '')
    )
    rbtn.dataset.act = 'refresh'
    rbtn.disabled = !acct.enabled || busy

    const mbtn = iconButton('more', `管理 ${acct.name}`, () => openCardMenu(mbtn, acct), 'ucIconBtn')
    mbtn.dataset.act = 'menu'
    mbtn.setAttribute('aria-haspopup', 'menu')
    mbtn.disabled = changing.has(acct.id)

    hoverTools.append(rbtn, mbtn)
    tools.append(hoverTools)
    head.append(glyph, cardTrigger, tools)
    card.append(head)

    // Row 2 (Fixed 30px): Single primary quota strip + trailing circular rings for additional quotas
    const strip = node('div', null, 'ucCardStrip')
    const windows = reading?.windows || []
    const balances = reading?.balances || []
    const warnThreshold = acct.alerts?.balanceWarning ?? 5
    const noteText = cardNote?.id === acct.id ? cardNote.text : ''

    if (windows.length > 0) {
      const primary = pickPrimaryWindow(windows, acct.alerts)
      const extras = windows.filter(w => w !== primary)
      const wtone = windowTone(primary.remainingPercent, acct.alerts)

      const meter = node('div', null, 'ucPrimaryMeter')
      const meta = node('div', null, 'ucPrimaryMeta')
      const lead = node('div', null, 'ucPrimaryLead')

      if (noteText) {
        const toast = node('span', noteText, 'ucStripNote truncate')
        toast.title = noteText
        toast.setAttribute('role', 'status')
        lead.append(toast)
      } else {
        lead.append(node('span', primary.label, 'ucWinLabel truncate'))
        if (primary.resetsAt) {
          const cd = formatCountdown(primary.resetsAt, nowMs(), false)
          const rspan = node('span', cd.text, 'ucWinSub ucWinReset truncate' + (cd.overdue ? ' overdue' : ''))
          rspan.dataset.resetAt = primary.resetsAt
          rspan.dataset.resetDetail = '0'
          lead.append(rspan)
        } else if (primary.used != null && primary.limit != null && primary.unit && primary.unit !== '%') {
          lead.append(node('span', `${formatNumber(primary.used)}/${formatNumber(primary.limit)} ${primary.unit}`, 'ucWinSub ucWinUsed truncate'))
        }
      }

      meta.append(
        lead,
        node('span', primary.remainingPercent != null ? `剩余 ${formatPercent(primary.remainingPercent)}` : '未知', 'ucWinPct' + (wtone ? ' ' + wtone : ''))
      )

      const track = node('div', null, 'ucTrack')
      track.setAttribute('role', 'progressbar')
      track.setAttribute('aria-label', `${acct.name} ${primary.label}`)
      track.setAttribute('aria-valuemin', '0')
      track.setAttribute('aria-valuemax', '100')
      if (primary.remainingPercent != null) track.setAttribute('aria-valuenow', String(Math.round(primary.remainingPercent)))

      const fill = node('div', null, 'ucFill' + (wtone ? ' ' + wtone : ''))
      if (primary.remainingPercent != null) {
        bindSmoothRatio(fill, `${acct.id}:${primary.id}`, Number(primary.remainingPercent) / 100)
      }
      track.append(fill)
      meter.append(meta, track)
      strip.append(meter)

      // Trailing circular rings for all secondary windows & wallet balances
      const ringItems = [
        ...extras.map(w => ({ kind: 'window', w })),
        ...balances.map(b => ({ kind: 'balance', b }))
      ]
      if (ringItems.length > 0) {
        const rings = node('div', null, 'ucRings')
        const limit = ringItems.length > 4 ? 3 : ringItems.length
        for (let i = 0; i < limit; i++) {
          const entryItem = ringItems[i]
          rings.append(entryItem.kind === 'window'
            ? renderWindowRing(acct, entryItem.w)
            : renderBalanceRing(entryItem.b, warnThreshold))
        }
        if (ringItems.length > limit) {
          const more = node('span', `+${ringItems.length - limit}`, 'ucRing is-more')
          more.title = `另有 ${ringItems.length - limit} 项额度，点击查看完整明细`
          rings.append(more)
        }
        strip.append(rings)
      }
    } else if (balances.length > 0) {
      const first = balances[0]
      const btone = first.remaining <= 0 ? ' bad' : first.remaining <= warnThreshold ? ' warn' : ''
      const bstrip = node('div', null, 'ucPrimaryMeter')
      const bmeta = node('div', null, 'ucPrimaryMeta')
      if (noteText) {
        const toast = node('span', noteText, 'ucStripNote truncate')
        toast.title = noteText
        toast.setAttribute('role', 'status')
        bmeta.append(toast)
      } else {
        bmeta.append(node('span', first.label || '可用余额', 'ucBalanceLabel truncate'))
      }
      bmeta.append(node('span', `${formatNumber(first.remaining)} ${first.currency}`, 'ucBalanceVal' + btone))
      const rule = node('div', null, 'ucTrack is-balance-line')
      bstrip.append(bmeta, rule)
      strip.append(bstrip)

      if (balances.length > 1) {
        const rings = node('div', null, 'ucRings')
        const rest = balances.slice(1)
        const limit = rest.length > 4 ? 3 : rest.length
        for (let i = 0; i < limit; i++) rings.append(renderBalanceRing(rest[i], warnThreshold))
        if (rest.length > limit) rings.append(node('span', `+${rest.length - limit}`, 'ucRing is-more'))
        strip.append(rings)
      }
    } else {
      const stateRow = node('div', null, 'ucStateStrip' + (busy ? ' is-syncing' : ''))
      const msgText = noteText || item.error || (!acct.enabled ? '已暂停自动巡检与提醒。' : busy ? '正在同步最新额度…' : '尚未获取额度读数。')
      const msg = node('span', msgText, 'ucStateMsg truncate')
      msg.title = msgText
      if (noteText) msg.setAttribute('role', 'status')
      stateRow.append(msg)

      if (item.error && item.errorCode === 'auth') {
        stateRow.append(action(acct.link ? '模型提供方' : '更新凭据', 'fix', () => {
          closeDetail(false)
          if (acct.link && openModels) { leaveForModels() }
          else openAccountSheet(acct)
        }, 'ucInlineBtn ucAboveOverlay'))
      } else if (!acct.enabled) {
        const resumeBtn = action('启用', 'toggle', () => doToggleEnabled(acct), 'ucInlineBtn ucAboveOverlay')
        resumeBtn.disabled = changing.has(acct.id)
        stateRow.append(resumeBtn)
      } else if (!busy && !item.error) {
        stateRow.append(action('立即查询', 'refresh', () => doRefresh(acct.id), 'ucInlineBtn ucAboveOverlay'))
      }
      strip.append(stateRow)
    }

    card.append(strip)
    return card
  }

  function renderUnlinkedSection(unlinked) {
    const sec = node('section', null, 'ucUnlinked')
    sec.setAttribute('aria-label', '未识别的模型路由')
    const head = node('div', null, 'ucUnlinkedHead')
    const title = node('span', `未识别的模型路由 · ${unlinked.length}`, 'ucUnlinkedTitle')
    head.append(title)
    if (openModels) {
      head.append(action('模型提供方', 'models', () => { leaveForModels() }, 'ucQuietLink'))
    }
    sec.append(head)

    const list = node('div', null, 'ucRouteList')
    for (const route of unlinked) {
      const row = node('div', null, 'ucRouteRow')
      row.dataset.row = 'route ' + route.route
      const info = node('div', null, 'ucRouteInfo')
      info.append(
        node('span', route.displayName || route.route, 'ucRouteName'),
        node('span', route.host, 'ucRouteHost mono')
      )
      const markBtn = action('标记为 sub2api', 'link', () => doLink(route.route, 'sub2api'), 'ucBtn')
      markBtn.disabled = changing.has('link:' + route.route)
      row.append(info, markBtn)
      list.append(row)
    }
    sec.append(list)
    return sec
  }

  function renderEmptyState(unlinked) {
    const wrap = node('div', null, 'ucEmptyWrap')
    const box = node('div', null, 'ucEmpty')
    const mark = node('div', null, 'ucEmptyMark')
    mark.append(icon('usage'))
    box.append(
      mark,
      node('h3', '还没有配置用量账号'),
      node('p', '添加平台只读凭据，或在「模型提供方」配置 DeepSeek、Kimi\u00A0Code、BigModel、z.ai、OpenCode\u00A0Go 后自动关联。')
    )
    const acts = node('div', null, 'ucEmptyActions')
    const add = node('button', null, 'primary')
    add.type = 'button'
    add.append(icon('plus'), node('span', '添加账号'))
    add.onclick = () => openAccountSheet(null)
    acts.append(add)
    if (openModels) {
      const modelsBtn = node('button', '打开模型提供方', 'secondary')
      modelsBtn.type = 'button'
      modelsBtn.onclick = () => { leaveForModels() }
      acts.append(modelsBtn)
    }
    box.append(acts)
    wrap.append(box)

    if (unlinked.length > 0) {
      wrap.append(renderUnlinkedSection(unlinked))
    }
    return wrap
  }

  async function loadState(activate = false, { coalesce = false } = {}) {
    if (isClosed()) return
    if (coalesce && loadingFlight) return loadingFlight
    const reqEpoch = ++snapshotEpoch
    let flight
    const run = (async () => {
      try {
        const next = await call(activate ? { operation: 'state', activate: true } : { operation: 'state' })
        if (isClosed()) return
        loadError = ''
        acceptSnapshot(next, reqEpoch)
        renderAll()
        // On first open, automatically refresh enabled accounts that have never been fetched or are stale.
        if (activate && (next.accounts || []).some(a => a.account.enabled && (a.status === 'never' || a.stale))) {
          doRefresh(null)
        }
      } catch (err) {
        if (isClosed()) return
        if (!snapshot) viewPhase = 'error'
        loadError = parseError(err)
        renderAll(true)
      }
    })()
    flight = run.finally(() => { if (loadingFlight === flight) loadingFlight = null })
    loadingFlight = flight
    return flight
  }

  async function doRefresh(id) {
    if (isClosed() || (id && refreshing.has(id))) return
    if (refreshingAll) {
      // An account saved while all are being read still needs its own reading with the new credential.
      if (id) refreshNext.add(id)
      return
    }
    const reqEpoch = ++snapshotEpoch
    const attempt = () => snapshot?.accounts?.find(a => a.account.id === id)
    const before = attempt()?.lastAttemptAt
    if (id) refreshing.add(id)
    else refreshingAll = true
    actionError = ''
    if (!id || cardNote?.id === id) {
      cardNote = null
      clearTimeout(noteTimer)
    }
    renderAll(true)
    // One slow platform must not hold back the readings that already arrived.
    const progress = id ? 0 : setInterval(() => loadState(false, { coalesce: true }), 1500)
    try {
      const next = await call(id ? { operation: 'refresh', id } : { operation: 'refresh' })
      if (isClosed()) return
      loadError = ''
      acceptSnapshot(next, reqEpoch)
      const now = attempt()
      if (id && now?.account.enabled && now.lastAttemptAt && now.lastAttemptAt === before) {
        // The notice borrows the card's single strip, so it steps aside and the account's own state shows again.
        const note = { id, text: now.status === 'rate-limited' ? '平台正在限流，稍后才会再次查询。' : '刚刚查询过，每个账号 15 秒内只查询一次。' }
        cardNote = note
        noteTimer = setTimeout(() => {
          if (isClosed() || cardNote !== note) return
          cardNote = null
          renderAll(true)
        }, 6000)
      }
    } catch (err) {
      if (isClosed()) return
      actionError = parseError(err)
      if (err?.code === 'conflict' || err?.code === 'not_found') await loadState()
    } finally {
      clearInterval(progress)
      if (id) refreshing.delete(id)
      else refreshingAll = false
      if (!isClosed()) renderAll(true)
      if (!id) {
        const next = [...refreshNext]
        refreshNext.clear()
        for (const one of next) doRefresh(one)
      }
    }
  }

  // One change at a time per account. A failure stays on screen after the state has been read again.
  async function change(id, request) {
    if (isClosed() || changing.has(id)) return null
    changing.add(id)
    actionError = ''
    renderAll(true)
    let result = null
    try {
      result = await call(request)
    } catch (err) {
      if (!isClosed()) actionError = parseError(err)
    } finally {
      if (!isClosed()) await loadState()
      changing.delete(id)
      if (!isClosed()) renderAll(true)
    }
    return result
  }

  function doToggleEnabled(acct) {
    const account = { provider: acct.provider, name: acct.name, enabled: !acct.enabled, alerts: acct.alerts }
    if (!acct.link && acct.endpoint) account.endpoint = acct.endpoint
    return change(acct.id, { operation: 'save', id: acct.id, expectedRevision: acct.revision, account })
  }

  async function doRemove(acct) {
    const ok = await confirmSheet(
      `删除「${acct.name}」？`,
      '将从本机移除该用量账号并清除其在设备安全存储中的只读凭据，不影响任何模型提供方或聊天记录。',
      '删除账号',
      true
    )
    if (ok) await change(acct.id, { operation: 'remove', id: acct.id, expectedRevision: acct.revision })
  }

  async function doLink(route, provider) {
    const linked = await change('link:' + route, { operation: 'link', route, provider })
    if (linked?.id) doRefresh(linked.id)
  }

  async function doUnlink(acct) {
    const ok = await confirmSheet(
      `取消标记「${acct.name}」？`,
      '将停止把此模型路由按 sub2api 查询额度；模型提供方本身的连接与密钥不受影响。',
      '取消标记',
      true
    )
    if (ok) await change(acct.id, { operation: 'unlink', id: acct.id, expectedRevision: acct.revision })
  }

  function openAccountSheet(existing) {
    const isEdit = !!existing
    let revision = existing?.revision
    const isLinked = !!existing?.link
    const providers = snapshot?.providers || []
    if (providers.length === 0) return

    sheet(isEdit ? `编辑「${existing.name}」` : '添加用量账号', 'wide ucForm', ({ body: sbody, footer, close: closeSheet }) => {
      let selectedProvider = existing?.provider || providers[0].id
      let saving = false

      const errBox = node('p', '', 'mcProblem')
      errBox.setAttribute('role', 'alert')
      errBox.hidden = true

      const setErr = msg => {
        errBox.textContent = msg
        errBox.hidden = !msg
      }

      const providerSelect = picker('选择平台', providers.map(p => ({
        value: p.id,
        label: p.name,
        hint: p.description
      })), {
        value: selectedProvider,
        onchange: val => {
          selectedProvider = val
          renderDynamicFields()
        }
      })
      if (isLinked) providerSelect.disabled = true

      const fieldRow = (label, control, hint = '') => {
        const box = node('div', null, 'mcField')
        box.append(node('span', label), control)
        if (hint) box.append(node('small', hint))
        return box
      }

      const guideHost = node('div')
      const nameInput = entry('账号别名', {
        placeholder: '例如：个人主号 / 公司账号',
        value: existing?.name || ''
      })
      if (isLinked) nameInput.disabled = true

      const endpointHost = node('div')
      let endpointInput = null

      const credHost = node('div')
      const credInputs = new Map()

      const warnInput = entry('预警比例 (%)', { value: String(existing?.alerts?.warningPercent ?? 20), mono: true })
      const critInput = entry('严重比例 (%)', { value: String(existing?.alerts?.criticalPercent ?? 5), mono: true })
      const balInput = entry('余额预警 (原币种)', { value: String(existing?.alerts?.balanceWarning ?? 5), mono: true })
      const alertGrid = node('div', null, 'ucAlertGrid')
      alertGrid.append(
        fieldRow('预警比例 (%)', warnInput),
        fieldRow('严重比例 (%)', critInput),
        fieldRow('余额预警 (原币种)', balInput)
      )

      const enabledCheck = toggle('启用此账号的用量查询与提醒', existing ? !!existing.enabled : true)

      function currentDef() {
        return providers.find(p => p.id === selectedProvider) || providers[0]
      }

      function renderDynamicFields() {
        const def = currentDef()
        guideHost.replaceChildren()
        const guide = node('div', null, 'ucProviderGuide')
        guide.append(node('span', def.description))
        if (safeHttps(def.dashboardUrl)) {
          const link = node('a', null)
          link.href = def.dashboardUrl
          link.target = '_blank'
          link.rel = 'noopener noreferrer'
          link.append(node('span', '打开平台用量页面'), icon('external'))
          guide.append(link)
        }
        guideHost.append(guide)

        endpointHost.replaceChildren()
        endpointInput = null
        if (def.supportsEndpoint && !isLinked) {
          endpointInput = entry('部署地址', {
            placeholder: 'https://your-sub2api.example.com',
            value: existing?.provider === def.id ? (existing.endpoint || '') : '',
            mono: true
          })
          endpointHost.append(fieldRow('部署地址', endpointInput, '仅支持 HTTPS 或本机回环 HTTP，不含查询参数与凭据。'))
        }

        credHost.replaceChildren()
        credInputs.clear()
        if (isLinked) {
          const info = node('div', null, 'ucLinkInfo')
          info.append(node('span', '此账号派生自「模型提供方」，凭据实时复用已保存密钥，无需重复录入。'))
          if (openModels) {
            const go = node('button', '管理模型提供方', 'secondary')
            go.type = 'button'
            go.onclick = () => { closeSheet(); leaveForModels() }
            info.append(go)
          }
          credHost.append(info)
        } else {
          const sameProviderEdit = isEdit && existing.provider === def.id
          for (const f of def.fields || []) {
            const inp = entry(f.label, {
              type: f.secret ? 'password' : 'text',
              placeholder: sameProviderEdit ? '留空则保留已保存的凭据' : (f.placeholder || ''),
              mono: f.secret
            })
            credInputs.set(f.id, { input: inp, field: f })
            const title = sameProviderEdit ? f.label : f.label + (f.required ? ' *' : '（可选）')
            credHost.append(fieldRow(title, inp, f.help))
          }
        }
      }

      renderDynamicFields()

      sbody.append(
        errBox,
        fieldRow('平台', providerSelect),
        guideHost,
        fieldRow('账号别名', nameInput, isLinked ? '派生账号的名称跟随「模型提供方」中的显示名称。' : '用于区分同一平台的多个账号。'),
        endpointHost,
        credHost,
        alertGrid,
        enabledCheck.box
      )

      const cancelBtn = node('button', '取消', 'secondary')
      cancelBtn.type = 'button'
      cancelBtn.onclick = () => closeSheet(false)

      const saveBtn = node('button', isEdit ? '保存更改' : '保存账号', 'primary')
      saveBtn.type = 'button'

      async function submit() {
        if (saving) return
        setErr('')
        const def = currentDef()
        const name = isLinked ? existing.name : nameInput.value.trim()
        if (!name) { setErr('请填写账号别名。'); nameInput.focus(); return }

        const warnVal = Number(warnInput.value)
        const critVal = Number(critInput.value)
        const balVal = Number(balInput.value)
        if (!Number.isFinite(warnVal) || !Number.isFinite(critVal) || !Number.isFinite(balVal)
          || warnVal < 0 || warnVal > 100 || critVal < 0 || critVal > warnVal || balVal < 0) {
          setErr('阈值设置不正确：预警需在 0–100 之间且不小于严重比例，余额预警不能为负。')
          return
        }

        const endpoint = endpointInput ? endpointInput.value.trim() : null
        if (def.supportsEndpoint && !isLinked && !endpoint) {
          setErr('请填写部署地址。')
          endpointInput?.focus()
          return
        }

        // Before the secrets are read and wiped: nothing typed may be lost to another change still running.
        if (isEdit && changing.has(existing.id)) {
          setErr('这个账号的上一项更改还没完成，请稍后再保存。')
          return
        }

        const sameProviderEdit = isEdit && existing.provider === def.id
        let credentials
        if (!isLinked) {
          credentials = {}
          for (const [fid, { input, field, retype }] of credInputs) {
            const val = input.value
            if (val.trim()) credentials[fid] = val
            else if ((retype && (field.required || sameProviderEdit)) || (field.required && !sameProviderEdit)) {
              setErr(retype ? `「${field.label}」已清空，请重新填写。` : `请填写必填字段「${field.label}」。`)
              input.focus()
              return
            }
          }
          // Immediately wipe secret inputs from DOM once read into the in-memory request object.
          // Until a save succeeds an emptied field must be typed again, or the old credential would quietly stay.
          for (const item of credInputs.values()) {
            if (!item.field.secret || !item.input.value) continue
            item.input.value = ''
            if (item.field.required || sameProviderEdit) item.retype = true
          }
        }

        const account = {
          provider: def.id,
          name,
          enabled: enabledCheck.item.checked,
          alerts: { warningPercent: warnVal, criticalPercent: critVal, balanceWarning: balVal }
        }
        if (endpoint) account.endpoint = endpoint
        if (credentials && Object.keys(credentials).length > 0) account.credentials = credentials

        const payload = isEdit
          ? { operation: 'save', id: existing.id, expectedRevision: revision, account }
          : { operation: 'save', account }

        if (isEdit) changing.add(existing.id)
        saving = true
        saveBtn.disabled = true
        saveBtn.textContent = '保存中…'
        try {
          let saved
          try {
            saved = await call(payload)
          } finally {
            // Released before the state is drawn again, or the card would keep a disabled menu.
            if (isEdit) changing.delete(existing.id)
          }
          closeSheet(true)
          await loadState()
          if (!isClosed() && saved?.id && saved.enabled && (!isEdit || !sameProviderEdit || (credentials && Object.keys(credentials).length > 0))) {
            doRefresh(saved.id)
          }
        } catch (err) {
          const emptied = [...credInputs.values()].some(c => c.retype)
          setErr(parseError(err) + (emptied ? ' 凭据输入框已清空，请重新填写。' : ''))
          if (err?.code === 'conflict') {
            await loadState()
            revision = snapshot?.accounts?.find(a => a.account.id === existing.id)?.account.revision ?? revision
          }
        } finally {
          saving = false
          saveBtn.disabled = false
          saveBtn.textContent = isEdit ? '保存更改' : '保存账号'
        }
      }

      saveBtn.onclick = e => { if (e.isTrusted) submit() }
      sbody.addEventListener('keydown', e => {
        if (e.key === 'Enter' && !e.isComposing && e.target.tagName === 'INPUT') {
          e.preventDefault()
          submit()
        }
      })

      footer.append(cancelBtn, saveBtn)
    })
  }

  // Kick off initial state fetch (activates 5-min poller on Host)
  renderAll(true)
  loadState(true)

  return {
    close,
    reload: () => { if (!isClosed()) loadState() }
  }
}
