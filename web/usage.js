// D-43 / R-33. Trusted Host "用量与额度" centre and left-rail status badge sync.
// Communicates strictly through Host POST /api/usage with live workbench lease credentials.
// Uses web/controls.js widgets (picker, searchBox, entry, toggle, sheet, confirmSheet, backdropClose).
import {
  backdropClose, closePopup, confirmSheet, entry, icon, iconButton,
  node, picker, searchBox, sheet, toggle
} from './controls.js'

const STATUS_META = {
  ok: { label: '正常', tone: 'ok' },
  refreshing: { label: '更新中', tone: '' },
  never: { label: '待刷新', tone: '' },
  paused: { label: '已暂停', tone: '' },
  auth: { label: '凭据失效', tone: 'bad' },
  'rate-limited': { label: '限流退避', tone: 'warn' },
  error: { label: '查询失败', tone: 'warn' }
}

const SEVERITY_LABEL = { critical: '严重', warning: '预警', info: '提示' }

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
  if (diffSec <= 0) return { text: detailed ? '已到重置时间' : '已到重置时间，等待确认', overdue: true }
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

function cardTone(item) {
  if (!item.account.enabled) return ''
  if (item.status === 'auth' || isExhausted(item)) return 'tone-bad'
  if (item.status === 'rate-limited' || item.status === 'error') return 'tone-warn'
  const alerts = item.account.alerts || {}
  const crit = alerts.criticalPercent ?? 5
  const warn = alerts.warningPercent ?? 20
  const balWarn = alerts.balanceWarning ?? 5
  if ((item.reading?.windows || []).some(w => w.remainingPercent != null && w.remainingPercent <= crit)) return 'tone-bad'
  if ((item.reading?.balances || []).some(b => b.remaining <= 0)) return 'tone-bad'
  if ((item.reading?.windows || []).some(w => w.remainingPercent != null && w.remainingPercent <= warn)) return 'tone-warn'
  if ((item.reading?.balances || []).some(b => b.remaining <= balWarn)) return 'tone-warn'
  return ''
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
 * Opens the trusted Host Usage Centre (embedded inside full-screen Settings when `container` is passed,
 * or as a standalone modal dialog otherwise).
 * Returns a controller handle { close, reload } so shell.js can dismiss on revocation or reload on provider edits.
 */
export function openUsage({ call, openModels, trigger, onSummary, onClose, container = null }) {
  const embedded = !!container
  let snapshot = null
  let loading = true
  let refreshingAll = false
  const refreshing = new Set()
  const changing = new Set()
  let tab = 'overview'
  let searchText = ''
  let providerFilter = 'all'
  let actionError = '' // The last action that failed. Reloading the state keeps it on screen.
  let loadError = ''
  let cardNote = null
  let pendingFocus = null
  let closed = false
  let highlightId = null
  let flashTimer = 0
  let clockOffsetMs = 0

  const dialog = embedded ? node('div', null, 'usageCentre embedded') : node('dialog', null, 'usageCentre')
  dialog.setAttribute('aria-labelledby', 'usageCentreTitle')

  // Header
  const header = node('header')
  const titles = node('div', null, 'ucHeadTitles')
  const heading = node('h2', '用量与额度')
  heading.id = 'usageCentreTitle'
  const subtitle = node('p', '正在加载平台额度…', 'ucHeadSub')
  titles.append(heading, subtitle)

  const actions = node('div', null, 'ucHeadActions')
  const refreshBtn = node('button', null, 'secondary')
  refreshBtn.type = 'button'
  refreshBtn.append(icon('refresh'), node('span', '刷新用量'))
  refreshBtn.onclick = e => { if (e.isTrusted) doRefresh(null) }

  const addBtn = node('button', null, 'primary')
  addBtn.type = 'button'
  addBtn.append(icon('plus'), node('span', '添加账号'))
  addBtn.onclick = e => { if (e.isTrusted && snapshot) openAccountSheet(null) }

  const closeBtn = iconButton('close', '关闭用量与额度', () => close(), 'ucCloseBtn')
  if (embedded) closeBtn.hidden = true
  actions.append(refreshBtn, addBtn)
  header.append(titles, actions, closeBtn)

  // Inline notices
  const banners = node('div', null, 'ucBannerWrap')

  // Clean single-row tab bar (no duplicate summary strip)
  const bar = node('div', null, 'ucBar')
  const tablist = node('div', null, 'ucTabs')
  tablist.setAttribute('role', 'tablist')
  tablist.setAttribute('aria-label', '用量视图')

  const tabDefs = [
    ['overview', '总览'],
    ['alerts', '提醒'],
    ['accounts', '账号']
  ]
  const tabButtons = new Map()
  const tabCounts = new Map()
  for (const [id, label] of tabDefs) {
    const btn = node('button', null, 'ucTab')
    btn.type = 'button'
    btn.setAttribute('role', 'tab')
    btn.setAttribute('aria-selected', String(id === tab))
    btn.dataset.tab = id
    btn.append(node('span', label))
    const count = node('span', '', 'ucTabCount')
    count.hidden = true
    btn.append(count)
    btn.onclick = () => showTab(id)
    tabButtons.set(id, btn)
    tabCounts.set(id, count)
    tablist.append(btn)
  }

  bar.append(tablist)

  // Scrollable body
  const body = node('div', null, 'ucBody')
  body.setAttribute('role', 'tabpanel')

  dialog.append(header, banners, bar, body)

  // Live 1-second countdown ticker (updates text in place without re-rendering controls or stealing focus)
  const tickTimer = setInterval(() => {
    if (closed || !snapshot) return
    const nowMs = Date.now() + clockOffsetMs
    for (const el of dialog.querySelectorAll('[data-reset-at]')) {
      const iso = el.dataset.resetAt
      const detailed = el.dataset.resetDetail === '1'
      const { text, overdue } = formatCountdown(iso, nowMs, detailed)
      el.textContent = text
      el.classList.toggle('overdue', overdue)
      const card = el.closest('.ucExhaustedCard')
      if (card) card.classList.toggle('overdue', overdue)
    }
  }, 1000)

  function nowMs() {
    return Date.now() + clockOffsetMs
  }

  const scroller = () => (embedded ? container.closest('.spMain') : null) || body

  function showTab(id) {
    if (tab === id) return
    tab = id
    scroller().scrollTop = 0
    updateTabSelection()
    renderBody()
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

  // Every redraw replaces the rows. The same control keeps the keyboard, and the list stays where it was.
  function focusKey() {
    const at = document.activeElement
    if (!at || !body.contains(at)) return null
    if (at.matches('.ucToolbar input')) return { act: 'search', from: at.selectionStart, to: at.selectionEnd }
    const act = at.closest('[data-act]')?.dataset.act
    return act ? { act, row: at.closest('[data-row]')?.dataset.row } : null
  }
  function restoreFocus(key) {
    pendingFocus = null
    if (!key) return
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

  function close() {
    if (closed) return
    closed = true
    clearInterval(tickTimer)
    clearTimeout(flashTimer)
    closePopup()
    for (const d of document.querySelectorAll('.uiDialog')) d.dispatchEvent(new Event('cancel', { cancelable: true }))
    if (!embedded) dialog.close()
    dialog.remove()
    onClose?.()
    if (!embedded && trigger && document.contains(trigger) && !trigger.hidden) {
      try { trigger.focus({ preventScroll: true }) } catch { /* ignore */ }
    }
  }

  if (!embedded) {
    dialog.oncancel = e => {
      e.preventDefault()
      if (e.target === dialog && !closePopup(true)) close()
    }
    backdropClose(dialog, () => close())
    document.body.append(dialog)
    dialog.showModal()
  } else {
    container.replaceChildren(dialog)
  }

  function acceptSnapshot(next) {
    // Replies can arrive out of order. An older one never replaces a newer one.
    if (snapshot && Date.parse(next?.now) < Date.parse(snapshot.now)) return
    snapshot = next
    loading = false
    if (next?.now) {
      const serverMs = Date.parse(next.now)
      if (!Number.isNaN(serverMs)) clockOffsetMs = serverMs - Date.now()
    }
    onSummary?.(next)
  }

  function providerMap() {
    const map = new Map()
    for (const p of snapshot?.providers || []) map.set(p.id, p)
    return map
  }

  function updateHeaderAndBar() {
    const accounts = snapshot?.accounts || []
    const alerts = snapshot?.alerts || []
    const unlinked = snapshot?.unlinkedRoutes || []
    const enabledCount = accounts.filter(a => a.account.enabled).length
    const providersUsed = new Set(accounts.map(a => a.account.provider)).size

    const latestUpdated = accounts
      .map(a => a.updatedAt ? Date.parse(a.updatedAt) : 0)
      .reduce((m, t) => Math.max(m, t), 0)

    const isEmptyOverview = !loading && snapshot && accounts.length === 0 && tab === 'overview'
    dialog.classList.toggle('is-empty', !loading && snapshot && accounts.length === 0 && unlinked.length === 0)

    if (loading) {
      subtitle.textContent = '正在加载平台额度…'
    } else if (accounts.length === 0) {
      subtitle.textContent = '支持 13 家平台只读查询，自动关联模型提供方'
    } else if (latestUpdated > 0) {
      subtitle.textContent = `${accounts.length} 个账号 · ${providersUsed} 个平台 · 更新于 ${formatClock(new Date(latestUpdated).toISOString())} · 每 5 分钟巡检`
    } else {
      subtitle.textContent = `${accounts.length} 个账号 · ${providersUsed} 个平台 · 每 5 分钟巡检`
    }

    // Avoid duplicate primary button or useless disabled refresh button on loading/empty overview screen
    refreshBtn.hidden = loading || accounts.length === 0
    refreshBtn.disabled = loading || refreshingAll || enabledCount === 0
    refreshBtn.classList.toggle('ucSpinning', refreshingAll)
    addBtn.hidden = loading || isEmptyOverview
    addBtn.disabled = loading || !snapshot

    // Banners
    banners.replaceChildren()
    for (const text of new Set([actionError, loadError].filter(Boolean))) {
      const box = node('div', null, 'ucProblem')
      box.setAttribute('role', 'alert')
      box.append(node('span', text))
      const dismiss = iconButton('close', '关闭提示', () => { actionError = loadError = ''; updateHeaderAndBar() })
      box.append(dismiss)
      banners.append(box)
    }
    if (snapshot && snapshot.vaultAvailable === false) {
      const box = node('div', null, 'ucNotice')
      box.append(icon('alert'), node('span', '当前环境未检测到设备安全存储：自动关联的模型提供方仍可正常查询，手动添加账号需先启用系统钥匙串。'))
      banners.append(box)
    }

    // Tab counts
    const alertBadge = tabCounts.get('alerts')
    alertBadge.textContent = String(alerts.length)
    alertBadge.hidden = alerts.length === 0
    alertBadge.className = 'ucTabCount' + (alerts.some(a => a.severity === 'critical') ? ' bad' : alerts.some(a => a.severity === 'warning') ? ' warn' : '')

    const acctTotal = accounts.length + unlinked.length
    const acctBadge = tabCounts.get('accounts')
    acctBadge.textContent = String(acctTotal)
    acctBadge.hidden = acctTotal === 0
  }

  function updateTabSelection() {
    for (const [id, btn] of tabButtons) {
      btn.setAttribute('aria-selected', String(id === tab))
    }
  }

  function renderAll() {
    if (closed) return
    updateHeaderAndBar()
    updateTabSelection()
    renderBody()
  }

  function renderBody() {
    const view = scroller()
    const top = view.scrollTop
    const key = focusKey() || (document.activeElement === document.body || document.activeElement === dialog ? pendingFocus : null)
    drawBody()
    view.scrollTop = top
    restoreFocus(key)
    showHighlighted()
  }

  function drawBody() {
    body.replaceChildren()
    if (loading) {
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
    if (tab === 'overview') renderOverview()
    else if (tab === 'alerts') renderAlerts()
    else renderAccounts()
  }

  function renderSkeleton() {
    const grid = node('div', null, 'ucSkeletonGrid')
    grid.setAttribute('aria-label', '正在加载用量数据')
    for (let i = 0; i < 3; i++) {
      const card = node('div', null, 'ucSkeletonCard')
      card.append(
        node('div', null, 'ucSkelBar title'),
        node('div', null, 'ucSkelBar short'),
        node('div', null, 'ucSkelBar track'),
        node('div', null, 'ucSkelBar track'),
        node('div', null, 'ucSkelBar short')
      )
      grid.append(card)
    }
    return grid
  }

  function renderOverview() {
    const accounts = snapshot.accounts || []
    const unlinked = snapshot.unlinkedRoutes || []
    const pmap = providerMap()

    if (accounts.length === 0) {
      body.append(renderEmptyState(unlinked))
      return
    }

    // 1. Pinned single-layer compact Exhausted Quota strip
    const exhausted = collectExhausted(accounts)
    if (exhausted.length > 0) {
      const board = node('section', null, 'ucExhausted')
      board.setAttribute('aria-label', '额度耗尽倒计时')
      const head = node('div', null, 'ucExhaustedHead')
      const title = node('div', null, 'ucExhaustedTitle')
      title.append(icon('alert'), node('span', `额度耗尽 · ${exhausted.length}`))
      head.append(title, node('span', '剩余 0%，按平台重置时间实时倒计时', 'ucExhaustedNote'))
      board.append(head)

      const grid = node('div', null, 'ucExhaustedGrid')
      const now = nowMs()
      for (const { item, window: w } of exhausted) {
        const def = pmap.get(item.account.provider)
        const cd = formatCountdown(w.resetsAt, now, true)
        const card = node('article', null, 'ucExhaustedCard' + (cd.overdue ? ' overdue' : ''))
        card.dataset.row = `exhausted ${item.account.id} ${w.id}`
        const left = node('div', null, 'ucExhaustedLeft')
        const top = node('div', null, 'ucExhaustedTop')
        top.append(
          node('div', item.account.name, 'ucExhaustedName'),
          node('span', `${def?.name || item.account.provider} · ${w.label}`, 'ucExhaustedTag')
        )
        const resetLabel = w.resetsAt
          ? (cd.overdue ? '等待平台确认更新' : `重置于 ${formatClock(w.resetsAt)}`)
          : '重置时间未知'
        left.append(top, node('span', resetLabel, 'ucExhaustedMeta'))

        const right = node('div', null, 'ucExhaustedRight')
        const timerEl = node('div', cd.text, 'ucCountdown')
        if (w.resetsAt) {
          timerEl.dataset.resetAt = w.resetsAt
          timerEl.dataset.resetDetail = '1'
        }
        const quickRefresh = action('刷新', 'refresh', () => doRefresh(item.account.id))
        quickRefresh.disabled = isBusy(item)
        right.append(timerEl, quickRefresh)

        card.append(left, right)
        grid.append(card)
      }
      board.append(grid)
      body.append(board)
    }

    // 2. Filter toolbar (search + custom platform picker)
    body.append(filterToolbar(accounts, pmap), groupsHost)
    renderGroups()
  }

  // The toolbar outlives a redraw while the platforms stay the same, so typing or an open list is not cut off.
  const groupsHost = node('div', null, 'ucGroups')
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
      renderGroups()
    })
    search.item.value = searchText
    const clear = search.box.querySelector('.uiIcon')
    if (clear) clear.hidden = !searchText
    const platform = picker('筛选平台', options, {
      value: providerFilter,
      onchange: val => {
        providerFilter = val
        renderGroups()
      }
    })
    platform.dataset.act = 'platform'
    toolbar = node('div', null, 'ucToolbar')
    toolbar.append(search.box, platform)
    return toolbar
  }
  function clearFilters() {
    searchText = ''
    providerFilter = 'all'
    toolbar = null
  }

  function renderGroups() {
    const accounts = snapshot?.accounts || []
    const pmap = providerMap()
    const term = searchText.trim().toLocaleLowerCase()
    groupsHost.replaceChildren()
    const filtered = accounts.filter(item => {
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
        item.account.link?.host,
        item.account.endpoint
      ].filter(Boolean).join(' ').toLocaleLowerCase()
      return hay.includes(term)
    })

    if (filtered.length === 0) {
      const empty = node('div', null, 'ucEmpty')
      empty.append(node('h3', '没有符合筛选条件的账号'), node('p', '尝试清空搜索词或切换回「全部平台」。'))
      empty.append(action('清除筛选', 'clear', () => {
        clearFilters()
        renderBody()
        body.querySelector('.ucToolbar input')?.focus()
      }, 'secondary'))
      groupsHost.append(empty)
      return
    }

    // Group in provider catalog order
    const byProvider = new Map()
    for (const item of filtered) {
      const list = byProvider.get(item.account.provider) || []
      list.push(item)
      byProvider.set(item.account.provider, list)
    }
    const order = (snapshot.providers || []).map(p => p.id).filter(id => byProvider.has(id))
    for (const id of byProvider.keys()) if (!order.includes(id)) order.push(id)

    for (const pid of order) {
      const def = pmap.get(pid)
      const list = byProvider.get(pid)
      const group = node('section', null, 'ucGroup')
      const ghead = node('div', null, 'ucGroupHead')
      const gtitle = node('div', null, 'ucGroupTitle')
      gtitle.append(node('h3', def?.name || pid), node('span', String(list.length), 'ucTabCount'))
      ghead.append(gtitle)
      if (def?.description) ghead.append(node('span', def.description, 'ucGroupDesc'))
      group.append(ghead)

      const grid = node('div', null, 'ucGrid')
      for (const item of list) grid.append(renderAccountCard(item, def))
      group.append(grid)
      groupsHost.append(group)
    }
  }

  function showHighlighted() {
    if (!highlightId || tab !== 'overview') return
    const target = groupsHost.querySelector(`[data-row="${CSS.escape(highlightId)}"]`)
    highlightId = null
    if (!target) return
    target.scrollIntoView({ behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth', block: 'center' })
    target.classList.add('flash')
    clearTimeout(flashTimer)
    flashTimer = setTimeout(() => target.classList.remove('flash'), 1800)
  }

  function renderAccountCard(item, def) {
    const acct = item.account
    const reading = item.reading
    const busy = isBusy(item)
    const statusInfo = busy ? STATUS_META.refreshing : accountStatusInfo(item)
    const tone = cardTone(item)
    const card = node('article', null, ['ucCard', tone, !acct.enabled ? 'is-paused' : ''].filter(Boolean).join(' '))
    card.dataset.accountId = card.dataset.row = acct.id

    // Card header
    const head = node('div', null, 'ucCardHead')
    const ident = node('div', null, 'ucCardIdentity')
    ident.append(node('h4', acct.name, 'ucCardName'))

    const meta = node('div', null, 'ucCardMeta')
    if (reading?.plan) meta.append(node('span', reading.plan, 'ucChip'))
    if (acct.link) {
      const chip = node('span', null, 'ucChip')
      chip.append(icon('link'), node('span', acct.link.explicit ? `已标记 · ${acct.link.route}` : `模型提供方 · ${acct.link.route}`))
      meta.append(chip)
    }
    if (acct.endpoint) {
      let hostLabel = acct.endpoint
      try { hostLabel = new URL(acct.endpoint).host } catch { /* raw */ }
      meta.append(node('span', hostLabel, 'ucChip mono'))
    } else if (acct.link?.host) {
      meta.append(node('span', acct.link.host, 'ucChip mono'))
    }
    if (reading?.accountLabel) meta.append(node('span', reading.accountLabel, 'ucChip'))
    if (meta.childNodes.length > 0) ident.append(meta)

    const statusWrap = node('div', null, 'ucStatusWrap')
    statusWrap.append(node('span', statusInfo.label, 'ucStatus' + (statusInfo.tone ? ' ' + statusInfo.tone : '')))
    if (item.stale) statusWrap.append(node('span', '旧数据', 'ucChip'))
    head.append(ident, statusWrap)
    card.append(head)

    // Quota windows
    const windows = reading?.windows || []
    if (windows.length > 0) {
      const winList = node('div', null, 'ucWindows')
      const now = nowMs()
      for (const w of windows) {
        const wbox = node('div', null, 'ucWindow')
        const wtone = windowTone(w.remainingPercent, acct.alerts)
        const wtop = node('div', null, 'ucWinTop')
        wtop.append(
          node('span', w.label, 'ucWinLabel'),
          node('span', w.remainingPercent != null ? `剩余 ${formatPercent(w.remainingPercent)}` : '未知', 'ucWinPct' + (wtone ? ' ' + wtone : ''))
        )
        const track = node('div', null, 'ucTrack' + (w.remainingPercent === 0 ? ' is-empty' : ''))
        track.setAttribute('role', 'progressbar')
        track.setAttribute('aria-label', `${acct.name} ${w.label}`)
        track.setAttribute('aria-valuemin', '0')
        track.setAttribute('aria-valuemax', '100')
        if (w.remainingPercent != null) track.setAttribute('aria-valuenow', String(Math.round(w.remainingPercent)))
        const fill = node('div', null, 'ucFill' + (wtone ? ' ' + wtone : ''))
        if (w.remainingPercent != null) fill.style.width = `${Math.max(0, Math.min(100, Number(w.remainingPercent)))}%`
        track.append(fill)

        const wmeta = node('div', null, 'ucWinMeta')
        if (w.used != null && w.limit != null) {
          wmeta.append(node('span', `已用 ${formatNumber(w.used)} / ${formatNumber(w.limit)}${w.unit ? ' ' + w.unit : ''}`))
        } else if (w.used != null) {
          wmeta.append(node('span', `已用 ${formatNumber(w.used)}${w.unit ? ' ' + w.unit : ''}`))
        } else {
          wmeta.append(node('span', ''))
        }
        if (w.resetsAt) {
          const cd = formatCountdown(w.resetsAt, now, false)
          const rspan = node('span', null, 'ucWinReset' + (cd.overdue ? ' overdue' : ''))
          const rtext = node('span', cd.text)
          rtext.dataset.resetAt = w.resetsAt
          rtext.dataset.resetDetail = '0'
          rspan.append(icon('clock'), rtext)
          rspan.title = `重置时间：${formatClock(w.resetsAt, true)}`
          wmeta.append(rspan)
        }
        wbox.append(wtop, track)
        if (w.used != null || w.limit != null || w.resetsAt) wbox.append(wmeta)
        winList.append(wbox)
      }
      card.append(winList)
    }

    // Separate balances
    const balances = reading?.balances || []
    if (balances.length > 0) {
      const bList = node('div', null, 'ucBalances')
      const warnThreshold = acct.alerts?.balanceWarning ?? 5
      for (const b of balances) {
        const row = node('div', null, 'ucBalanceRow')
        const btone = b.remaining <= 0 ? ' bad' : b.remaining <= warnThreshold ? ' warn' : ''
        row.append(
          node('span', b.label || '余额', 'ucBalanceLabel'),
          node('span', `${formatNumber(b.remaining)} ${b.currency}`, 'ucBalanceVal' + btone)
        )
        bList.append(row)
      }
      card.append(bList)
    }

    // Inline error or idle note
    if (item.error) {
      const note = node('p', item.error, 'ucCardNote ' + (item.errorCode === 'auth' ? 'bad' : 'warn'))
      card.append(note)
    } else if (!acct.enabled) {
      card.append(node('p', '已暂停查询，启用后将恢复刷新与提醒。', 'ucCardNote'))
    } else if (windows.length === 0 && balances.length === 0) {
      card.append(node('p', busy ? '正在向平台查询最新额度…' : '尚未查询额度，点击下方刷新获取读数。', 'ucCardNote'))
    }
    if (cardNote?.id === acct.id) {
      const note = node('p', cardNote.text, 'ucCardNote')
      note.setAttribute('role', 'status')
      card.append(note)
    }

    // Footer
    const foot = node('div', null, 'ucCardFoot')
    const stamp = item.updatedAt ? `更新于 ${formatClock(item.updatedAt, true)}` : '尚未更新'
    foot.append(node('span', stamp, 'ucCardTime'))
    const acts = node('div', null, 'ucCardActions')
    const rbtn = action(busy ? '刷新中…' : '刷新', 'refresh', () => doRefresh(acct.id))
    rbtn.disabled = !acct.enabled || busy
    acts.append(rbtn, action('编辑', 'edit', () => openAccountSheet(acct)))
    foot.append(acts)
    card.append(foot)

    return card
  }

  function renderEmptyState(unlinked) {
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
      modelsBtn.onclick = () => { if (!embedded) close(); openModels() }
      acts.append(modelsBtn)
    }
    box.append(acts)

    if (unlinked.length > 0) {
      const hint = node('div', null, 'ucEmptyHint')
      hint.append(node('span', `检测到 ${unlinked.length} 条可标记为 sub2api 的模型路由`))
      hint.append(action('前往账号页标记', 'jump', () => { showTab('accounts'); tabButtons.get('accounts').focus() }))
      box.append(hint)
    }
    return box
  }

  function renderAlerts() {
    const alerts = snapshot.alerts || []
    const accounts = snapshot.accounts || []
    const acctMap = new Map(accounts.map(a => [a.account.id, a]))
    const pmap = providerMap()

    if (alerts.length === 0) {
      const box = node('div', null, 'ucEmpty')
      const mark = node('div', null, 'ucEmptyMark')
      mark.append(icon('check'))
      box.append(
        mark,
        node('h3', '当前没有告警或提醒'),
        node('p', '当配额低于阈值、余额不足、凭据失效或读数过期时，提醒会按严重程度列在这里。')
      )
      body.append(box)
      return
    }

    // Unified single-container hairline list (matches 账号 tab and DESIGN.md)
    const list = node('div', null, 'ucList')
    for (const a of alerts) {
      const state = acctMap.get(a.accountId)
      const acct = state?.account
      const def = acct ? pmap.get(acct.provider) : null
      const card = node('article', null, `ucAlertCard sev-${a.severity}`)
      card.dataset.row = [a.accountId, a.kind, a.windowId || ''].join(' ')
      const main = node('div', null, 'ucAlertMain')
      const head = node('div', null, 'ucAlertHead')
      head.append(
        node('span', SEVERITY_LABEL[a.severity] || a.severity, `ucSeverity sev-${a.severity}`),
        node('span', acct?.name || a.accountId, 'ucAlertWho')
      )
      if (def) head.append(node('span', def.name, 'ucAlertProvider'))
      main.append(head, node('p', a.message, 'ucAlertMsg'))

      const acts = node('div', null, 'ucAlertActions')
      if (acct) {
        if (a.kind === 'auth') {
          acts.append(action(acct.link ? '模型提供方' : '更新凭据', 'fix', () => {
            if (acct.link && openModels) { if (!embedded) close(); openModels() }
            else openAccountSheet(acct)
          }))
        }
        acts.append(action('查看账号', 'view', () => {
          highlightId = acct.id
          clearFilters()
          showTab('overview')
          tabButtons.get('overview').focus({ preventScroll: true })
        }))
      }
      card.append(main, acts)
      list.append(card)
    }
    body.append(list)
  }

  function renderAccounts() {
    const accounts = snapshot.accounts || []
    const unlinked = snapshot.unlinkedRoutes || []
    const pmap = providerMap()

    // Section 1: Configured & derived accounts
    const sec1 = node('section', null, 'ucSection')
    const h1 = node('div', null, 'ucSectionHead')
    h1.append(node('h3', `用量账号 (${accounts.length})`))
    sec1.append(h1)

    if (accounts.length === 0) {
      const list = node('div', null, 'ucList')
      const row = node('div', null, 'ucAcctRow')
      row.append(node('span', '暂无手动或自动关联的用量账号。', 'ucSectionDesc'))
      list.append(row)
      sec1.append(list)
    } else {
      const list = node('div', null, 'ucList')
      for (const item of accounts) {
        const acct = item.account
        const def = pmap.get(acct.provider)
        const statusInfo = accountStatusInfo(item)
        const row = node('div', null, 'ucAcctRow')
        row.dataset.row = acct.id
        const info = node('div', null, 'ucAcctInfo')
        const top = node('div', null, 'ucAcctTop')
        top.append(
          node('span', acct.name, 'ucAcctName'),
          node('span', statusInfo.label, 'ucStatus' + (statusInfo.tone ? ' ' + statusInfo.tone : '')),
          node('span', def?.name || acct.provider, 'ucChip')
        )
        if (acct.link) {
          const src = node('span', null, 'ucChip')
          src.append(icon('link'), node('span', acct.link.explicit ? `已标记 · ${acct.link.route}` : `自动关联 · ${acct.link.route}`))
          top.append(src)
        } else {
          top.append(node('span', '手动账号', 'ucChip'))
        }
        info.append(top)

        const sub = node('div', null, 'ucAcctSub')
        const al = acct.alerts || {}
        sub.append(node('span', `预警 ≤${al.warningPercent ?? 20}% · 严重 ≤${al.criticalPercent ?? 5}% · 余额 ≤${al.balanceWarning ?? 5}（原币种）`))
        if (acct.endpoint) sub.append(node('span', '·'), node('span', acct.endpoint, 'mono'))
        else if (acct.link?.host) sub.append(node('span', '·'), node('span', acct.link.host, 'mono'))
        info.append(sub)

        const controls = node('div', null, 'ucAcctControls')
        const toggleBtn = action(acct.enabled ? '暂停' : '启用', 'toggle', () => doToggleEnabled(acct))
        controls.append(action('编辑', 'edit', () => openAccountSheet(acct)), toggleBtn)
        if (!acct.link) controls.append(action('删除', 'remove', () => doRemove(acct), 'ucBtn danger'))
        else if (acct.link.explicit) controls.append(action('取消标记', 'unlink', () => doUnlink(acct), 'ucBtn danger'))
        if (changing.has(acct.id)) for (const b of controls.children) b.disabled = true

        row.append(info, controls)
        list.append(row)
      }
      sec1.append(list)
    }
    body.append(sec1)

    // Section 2: Unlinked Model Provider routes
    const sec2 = node('section', null, 'ucSection')
    const h2 = node('div', null, 'ucSectionHead')
    h2.append(node('h3', `未识别的模型路由 (${unlinked.length})`))
    if (openModels) {
      h2.append(action('管理模型提供方', 'models', () => { if (!embedded) close(); openModels() }))
    }
    sec2.append(h2)
    sec2.append(node('p', unlinked.length > 0
      ? '以下已在「模型提供方」配置的路由未被内置规则自动识别；如果该地址运行的是 sub2api 部署，可一键标记并复用其地址与已保存密钥。'
      : '没有需要手动关联的模型路由。', 'ucSectionDesc'))

    if (unlinked.length > 0) {
      const list = node('div', null, 'ucList')
      for (const route of unlinked) {
        const row = node('div', null, 'ucAcctRow')
        row.dataset.row = 'route ' + route.route
        const info = node('div', null, 'ucAcctInfo')
        const top = node('div', null, 'ucAcctTop')
        top.append(node('span', route.displayName || route.route, 'ucAcctName'), node('span', route.kind, 'ucChip'))
        const sub = node('div', null, 'ucAcctSub')
        sub.append(node('span', `路由：${route.route}`, 'mono'), node('span', route.host, 'mono'))
        info.append(top, sub)

        const markBtn = action('标记为 sub2api', 'link', () => doLink(route.route, 'sub2api'), 'secondary')
        markBtn.disabled = changing.has('link:' + route.route)
        row.append(info, markBtn)
        list.append(row)
      }
      sec2.append(list)
    }
    body.append(sec2)
  }

  async function loadState(activate = false) {
    try {
      const next = await call(activate ? { operation: 'state', activate: true } : { operation: 'state' })
      if (closed) return
      loadError = ''
      acceptSnapshot(next)
      renderAll()
      // On first open, automatically refresh enabled accounts that have never been fetched or are stale.
      if (activate && (next.accounts || []).some(a => a.account.enabled && (a.status === 'never' || a.stale))) {
        doRefresh(null)
      }
    } catch (err) {
      if (closed) return
      loading = false
      loadError = parseError(err)
      renderAll()
    }
  }

  async function doRefresh(id) {
    if (closed || (id ? refreshing.has(id) : refreshingAll)) return
    const attempt = () => snapshot?.accounts?.find(a => a.account.id === id)
    const before = attempt()?.lastAttemptAt
    if (id) refreshing.add(id)
    else refreshingAll = true
    actionError = ''
    cardNote = null
    renderAll()
    // One slow platform must not hold back the readings that already arrived.
    const progress = id ? 0 : setInterval(() => loadState(), 1500)
    try {
      const next = await call(id ? { operation: 'refresh', id } : { operation: 'refresh' })
      if (closed) return
      loadError = ''
      acceptSnapshot(next)
      const now = attempt()
      if (id && now?.account.enabled && now.lastAttemptAt && now.lastAttemptAt === before)
        cardNote = { id, text: now.status === 'rate-limited' ? '平台正在限流，稍后才会再次查询。' : '刚刚查询过，每个账号 15 秒内只查询一次。' }
    } catch (err) {
      if (closed) return
      actionError = parseError(err)
      if (err?.code === 'conflict' || err?.code === 'not_found') await loadState()
    } finally {
      clearInterval(progress)
      if (id) refreshing.delete(id)
      else refreshingAll = false
      renderAll()
    }
  }

  // One change at a time per account. A failure stays on screen after the state has been read again.
  async function change(id, request) {
    if (closed || changing.has(id)) return null
    changing.add(id)
    actionError = ''
    renderAll()
    let result = null
    try {
      result = await call(request)
    } catch (err) {
      actionError = parseError(err)
    }
    await loadState()
    changing.delete(id)
    renderAll()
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
            go.onclick = () => { closeSheet(); if (!embedded) close(); openModels() }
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

        const sameProviderEdit = isEdit && existing.provider === def.id
        let credentials
        if (!isLinked) {
          credentials = {}
          for (const [fid, { input, field, retype }] of credInputs) {
            const val = input.value
            if (val.trim()) credentials[fid] = val
            else if (retype || (field.required && !sameProviderEdit)) {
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
            item.retype = true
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

        saving = true
        saveBtn.disabled = true
        saveBtn.textContent = '保存中…'
        try {
          const saved = await call(payload)
          closeSheet(true)
          await loadState()
          if (saved?.id && saved.enabled && (!isEdit || !sameProviderEdit || (credentials && Object.keys(credentials).length > 0))) {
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
  renderAll()
  loadState(true)

  return {
    close,
    reload: () => { if (!closed) loadState() }
  }
}
