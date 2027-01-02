// D-42. Cindy-style Project Right Sidebar hosted in the trusted Host document.
// Owns per-project/workspace tabs (Terminal, Files, Session Details, Deliverables),
// dynamic TabBar with '+' menu, EmptyState hub, maximize/collapse, and left-seam resize.
// R-23: Terminal tabs live exclusively in this trusted Host page; the sandboxed workbench
// iframe can request 'files', 'info', or 'results' panels, never 'terminal'.
import { commandMenu, closePopup } from './controls.js'
import { SLOTS, normalizePanelSlot, barePanelKind, isValidSlotId } from './layout-recovery.js'
import { createTracePanel } from './tracepanel.js'
import { createLiupeiPanel } from './liupeipanel.js'

let rpInstrOpen = true
const OPEN_KEY = 'longe:right-panel-open'
const natural = new Intl.Collator('zh-CN', { numeric: true, sensitivity: 'base' })
const FIRST_ROWS = 300
const noFolder = {
  unbound: ['这个会话还没有关联项目。添加项目后可以在这里查看文件。', '添加项目'],
  moved: ['项目目录不在原来的位置，或者权限已改变。放回原处后重新读取，或者重新选择目录。', '选择目录'],
  closed: ['已撤回此项目的目录授权，需要再选一次这个项目的目录。', '选择目录'],
  readOnly: ['这个会话只读，不能查看项目文件。']
}
const levelFailures = {
  missing: '这个目录不在了，可能已被移动或删除。',
  notFolder: '这里已不是目录。',
  link: '这里已变成链接，没有跟随。',
  denied: '所有者或权限不符，不能读取。',
  changed: '读取期间目录发生了变化，请重新读取。',
  name: '名称含有不支持的字符。'
}
const closedRows = {
  private: '受保护的目录，不展开',
  name: '名称含有不支持的字符，不能打开',
  special: '不是普通文件，不能打开'
}
const parentOf = path => path.slice(0, Math.max(0, path.lastIndexOf('/')))

// D-72 point 2, D-142 (#459), D-145 (#456): prefixed slot registry (longe.panel.* for Host slots, app.<packageId>.* for app slots).
const DEFAULT_SLOTS = [
  [SLOTS.panelLiupei, { kind: 'liupei', label: '六辔', icon: 'reins', desc: '双轨展示本局已触发的诸子驭法与留痕', singleton: true, requiresLiupei: true }],
  [SLOTS.panelTerminal, { kind: 'terminal', label: '终端', icon: 'terminal', desc: '在当前项目根目录打开交互式终端', shortcut: 'Ctrl+`', singleton: false, requiresTerminalAuth: true }],
  [SLOTS.panelFiles, { kind: 'files', label: '文件', icon: 'folder', desc: '浏览、按名搜索并预览当前项目目录', singleton: true }],
  [SLOTS.panelTrace, { kind: 'trace', label: '轨迹', icon: 'trace', desc: '按轮次查看模型请求、工具调用与计时明细', singleton: true }],
  [SLOTS.panelInfo, { kind: 'info', label: '会话详情', icon: 'info', desc: '查看模型、权限、运行统计与异常', singleton: true }],
  [SLOTS.panelResults, { kind: 'results', label: '交付物', icon: 'check-circle', desc: '查看计划与已发布文档回执', singleton: true }]
]

export function createRightPanel({
  panel, triggers, openBtn, termBtn, layout,
  callService, openFile, linkProject, addProject, quoteFile, panelAction, notice,
  node, button, icon, namedIcon, context, settling, mainWidth, exitSide, onLayoutChange, onPersistWidth
}) {
  // Build panel chrome: resize grip + Cindy flush TabBar + Body panes
  const grip = node('div', null, 'rpGrip')
  grip.id = 'projectPanelGrip'
  grip.tabIndex = 0
  grip.setAttribute('role', 'separator')
  grip.setAttribute('aria-orientation', 'vertical')
  grip.setAttribute('aria-controls', 'projectPanel')
  grip.setAttribute('aria-label', '右侧栏宽度')
  grip.title = '拖动调整右侧栏宽度，双击恢复默认'

  const bar = node('div', null, 'rpBar')
  bar.id = 'panelTabBar'
  const stripWrap = node('div', null, 'rpStripWrap')
  const tabList = node('div', null, 'rpTabs')
  tabList.id = 'panelTabs'
  tabList.setAttribute('role', 'tablist')
  tabList.setAttribute('aria-label', '右侧栏标签')

  const addWrap = node('div', null, 'rpAddWrap')
  const addBtn = namedIcon('plus', '添加标签', () => toggleAddMenu())
  addBtn.id = 'addPanelTab'
  addBtn.setAttribute('aria-haspopup', 'menu')
  addBtn.setAttribute('aria-expanded', 'false')
  addWrap.append(addBtn)
  stripWrap.append(tabList, addWrap)

  const controls = node('div', null, 'rpControls')
  const maxBtn = namedIcon('expand', '最大化右侧栏', () => toggleMaximize())
  maxBtn.id = 'maximizeProjectPanel'
  const closeBtn = namedIcon('right', '收起右侧栏', () => {
    if (liupeiActive && liupeiSession) liupeiHiddenSessions.add(liupeiSession)
    setOpen(false)
  })
  closeBtn.id = 'collapseProjectPanel'
  controls.append(maxBtn, closeBtn)
  bar.append(stripWrap, controls)

  const body = node('div', null, 'rpBody')
  const emptyPane = node('div', null, 'rpEmpty')
  emptyPane.hidden = true
  const liupeiPane = node('div', null, 'rpPane')
  liupeiPane.id = 'liupeiPane'
  liupeiPane.hidden = true
  const terminalPane = node('div', null, 'rpPane rpTerminalHost')
  terminalPane.id = 'terminalPane'
  terminalPane.hidden = true
  const filesPane = node('div', null, 'rpPane')
  filesPane.id = 'filesPane'
  filesPane.hidden = true
  const tracePane = node('div', null, 'rpPane')
  tracePane.id = 'tracePane'
  tracePane.hidden = true
  const infoPane = node('div', null, 'rpPane')
  infoPane.id = 'infoPane'
  infoPane.hidden = true
  const resultsPane = node('div', null, 'rpPane')
  resultsPane.id = 'resultsPane'
  resultsPane.hidden = true

  body.append(emptyPane, liupeiPane, terminalPane, filesPane, tracePane, infoPane, resultsPane)
  panel.replaceChildren(grip, bar, body)

  // Prefixed slot registry (D-72 rule 2). Apps may register app.<packageId>.<slot> without modifying Host enums.
  const slotRegistry = new Map(DEFAULT_SLOTS)
  const slotMeta = kindOrSlot => {
    const slotId = normalizePanelSlot(kindOrSlot)
    return slotId ? slotRegistry.get(slotId) || null : null
  }
  const slotKind = kindOrSlot => {
    const slotId = normalizePanelSlot(kindOrSlot)
    return slotId ? (barePanelKind(slotId) || slotId) : kindOrSlot
  }
  const visibleSlots = () => [...slotRegistry.entries()].filter(([, meta]) =>
    (!meta.requiresTerminalAuth || terminalAuthorized) && (!meta.requiresLiupei || liupeiActive)
  )

  // State: explicit panelMode ('closed' | 'open' | 'maximized')
  const buckets = new Map() // workspaceKey -> { tabs: [{ id, kind, slotId, terminalId? }], activeId }
  const closingTerminals = new Set()
  const liupeiHiddenSessions = new Set()
  let liupeiActive = false
  let liupeiSession = ''
  let liupeiUnread = false
  let terminals = null
  let panelMode = 'closed'
  const isOpenPanel = () => panelMode !== 'closed'
  const isMaxPanel = () => panelMode === 'maximized'
  let available = false
  let terminalAuthorized = true
  let homeActive = false
  let restored = false
  let reopenInThisWindow = false
  let width = 0, drag = null
  let summary = null // latest read-only panelSummary from workbench
  let addMenuPopup = null
  let tabSig = ''
  let lastScope = '__chat__'
  let placing = false
  let opening = false
  let openEpoch = 0

  const tracePanel = createTracePanel({
    pane: tracePane,
    callService,
    panelAction,
    node,
    button,
    icon,
    namedIcon,
    notice,
    isVisible: () => isOpenPanel() && homeActive && !layout.classList.contains('focus') && activeTab()?.kind === 'trace',
    isOverlay: () => layout.classList.contains('rpOverlay') || isMaxPanel(),
    unmaximizeOrCollapse: () => {
      if (isMaxPanel()) { panelMode = 'open'; place() }
      else if (layout.classList.contains('rpOverlay')) setOpen(false)
    }
  })

  const liupeiPanel = createLiupeiPanel({
    pane: liupeiPane,
    panelAction,
    node,
    isVisible: () => isOpenPanel() && homeActive && !layout.classList.contains('focus') && activeTab()?.kind === 'liupei',
    isOverlay: () => layout.classList.contains('rpOverlay') || isMaxPanel(),
    unmaximizeOrCollapse: () => {
      if (isMaxPanel()) { panelMode = 'open'; place() }
      else if (layout.classList.contains('rpOverlay')) setOpen(false)
    }
  })

  function syncLiupeiUnreadIndicator() {
    openBtn.dataset.unread = liupeiUnread ? '1' : ''
  }

  const scopeKey = () => context()?.workspace || '__chat__'
  function bucketFor(key = scopeKey()) {
    let b = buckets.get(key)
    if (!b) { b = { tabs: [], activeId: null }; buckets.set(key, b) }
    return b
  }

  function keepOpen(next) {
    try { next ? sessionStorage.setItem(OPEN_KEY, '1') : sessionStorage.removeItem(OPEN_KEY) } catch { /* Window only. */ }
  }

  // D-124. Geometry comes from the same layout pass as the two page widths.
  const needsOverlay = options => mainWidth(options) < 640
  const sideConflict = () => layout.classList.contains('show-side') && needsOverlay()
  function clampWidth(next) {
    const stageWidth = Math.max(320, mainWidth())
    const overlay = needsOverlay()
    layout.classList.toggle('rpOverlay', overlay)
    grip.hidden = overlay || isMaxPanel()
    if (overlay) {
      if (drag) {
        width = drag.before
        drag = null
        layout.classList.remove('resizing')
      }
      return Math.min(400, stageWidth)
    }
    const minChat = stageWidth >= 900 ? 380 : 320
    const min = 296
    const max = Math.max(min, Math.min(820, stageWidth - minChat))
    grip.setAttribute('aria-valuemax', String(max))
    const fallback = Math.round(Math.max(336, Math.min(500, stageWidth * 0.42)))
    return Math.round(Math.max(min, Math.min(max, next || fallback)))
  }

  function place() {
    if (placing) return width || 420
    placing = true
    try {
      // A resize, a wider divider or a return from management can also remove the room
      // for both. Keep the split and park the project tabs, including running terminals.
      const collapse = isOpenPanel() && homeActive && sideConflict()
      const restoreFocus = collapse && panel.contains(document.activeElement)
      if (collapse) changeOpen(false)
      const open = isOpenPanel()
      const max = isMaxPanel()
      const shown = open && homeActive && !layout.classList.contains('focus')
      const showTriggers = !open && homeActive && available && !layout.classList.contains('focus')
      const w = clampWidth(width)
      layout.classList.toggle('hasProjectPanel', shown)
      layout.style.setProperty('--right-panel', shown ? (max ? '100%' : w + 'px') : '0px')
      panel.hidden = !shown
      panel.classList.toggle('maximized', max && shown)
      triggers.hidden = !showTriggers
      if (restoreFocus && showTriggers) openBtn.focus({preventScroll:true})
      openBtn.setAttribute('aria-expanded', String(shown))
      grip.setAttribute('aria-valuemin', '296')
      grip.setAttribute('aria-valuenow', String(w))
      const maxLabel = max ? '还原右侧栏' : '最大化右侧栏'
      maxBtn.title = maxLabel
      maxBtn.setAttribute('aria-label', maxLabel)
      maxBtn.querySelector('use').setAttribute('href', max ? '#i-shrink' : '#i-expand')
      onLayoutChange?.()
      if (shown) requestAnimationFrame(() => { terminals?.refit(); tracePanel.refit() })
      return w
    } finally {
      placing = false
    }
  }

  function changeOpen(next) {
    if (!next) openEpoch++
    panelMode = next ? (isMaxPanel() ? 'maximized' : 'open') : 'closed'
    keepOpen(isOpenPanel())
    closeAddMenu()
  }

  function setOpen(next, focusTarget = null) {
    if (next && (!homeActive || !available)) return
    // An explicit request to open the project panel takes precedence over the split.
    if (next && !isOpenPanel() && needsOverlay({previewSplit:true})) exitSide()
    changeOpen(next)
    place()
    render()
    if (isOpenPanel()) {
      terminals?.ensureFollowed?.()
      const active = activeTab()
      if (focusTarget === 'terminal') {
        if (active?.kind === 'terminal') terminals?.select(active.terminalId, true)
      } else if (active?.kind === 'liupei') {
        liupeiUnread = false
        if (liupeiSession) liupeiHiddenSessions.delete(liupeiSession)
        syncLiupeiUnreadIndicator()
        liupeiPanel.activate()
      }
    } else if (focusTarget === 'return') {
      openBtn.focus({ preventScroll: true })
    }
  }

  function toggleMaximize() {
    if (!isOpenPanel()) return
    panelMode = isMaxPanel() ? 'open' : 'maximized'
    place()
  }

  function activeTab(b = bucketFor()) {
    if (!b.tabs.length) { b.activeId = null; return null }
    const hit = b.tabs.find(t => t.id === b.activeId)
    if (hit) return hit
    b.activeId = b.tabs[0].id
    return b.tabs[0]
  }

  function activateTab(id, focus = false) {
    const b = bucketFor()
    const tab = b.tabs.find(t => t.id === id)
    if (!tab) return
    b.activeId = tab.id
    if (tab.kind === 'liupei') {
      liupeiUnread = false
      if (liupeiSession) liupeiHiddenSessions.delete(liupeiSession)
      syncLiupeiUnreadIndicator()
    }
    render()
    if (tab.kind === 'terminal') {
      terminals?.select(tab.terminalId, focus)
    } else if (tab.kind === 'files') {
      ensureFilesLoaded()
    } else if (tab.kind === 'trace') {
      tracePanel.activate()
    } else if (tab.kind === 'liupei') {
      liupeiPanel.activate()
    }
  }

  async function openKind(kindOrSlot, options = {}) {
    if (!homeActive || !available) return
    const slotId = normalizePanelSlot(kindOrSlot)
    const meta = slotId ? slotRegistry.get(slotId) : null
    if (!slotId || !meta) return
    const kind = barePanelKind(slotId) || slotId
    // S-11 / R-23: without terminal authorization, never show or open a runnable terminal entry.
    if (meta.requiresTerminalAuth && !terminalAuthorized) return
    const epoch = ++openEpoch
    if (settling()) {
      setOpen(true)
      await settling()
      if (epoch !== openEpoch || !homeActive || !available) return
    }
    if (slotId === SLOTS.panelTerminal) {
      setOpen(true)
      if (!options.forceNew) {
        await terminals?.ensureFollowed?.()
        if (epoch !== openEpoch || !homeActive || !available) return
        const ws = scopeKey()
        const b = bucketFor(ws)
        const existing = b.tabs.findLast(t => t.kind === 'terminal')
        if (existing) {
          activateTab(existing.id, true)
          return
        }
      }
      const ws = scopeKey()
      // A second press while the first shell is still starting would leave two of them.
      if (!terminals || opening) return
      opening = true
      try { await terminals.open({ shell: options.shell, workspace: ws === '__chat__' ? null : ws }) }
      finally { opening = false }
      return
    }
    if (slotId === SLOTS.panelLiupei) {
      if (!liupeiActive && !options.force) return
      liupeiActive = true
      liupeiUnread = false
      if (liupeiSession) liupeiHiddenSessions.delete(liupeiSession)
      syncLiupeiUnreadIndicator()
    }
    setOpen(true)
    const b = bucketFor()
    let tab = b.tabs.find(t => t.id === kind || t.slotId === slotId)
    if (!tab) {
      tab = { id: kind, kind, slotId }
      if (slotId === SLOTS.panelLiupei) b.tabs.unshift(tab)
      else b.tabs.push(tab)
    }
    b.activeId = tab.id
    if (slotId === SLOTS.panelFiles) staleFiles()
    render()
    if (slotId === SLOTS.panelFiles) ensureFilesLoaded()
    else if (slotId === SLOTS.panelTrace) {
      if (options.key || options.seq != null) tracePanel.locate(options)
      else tracePanel.activate()
    } else if (slotId === SLOTS.panelLiupei) {
      liupeiPanel.activate()
    }
  }

  async function closeTerminalTab(terminalId) {
    if (!terminals) return
    closingTerminals.add(terminalId)
    try {
      await terminals.close(terminalId)
    } finally {
      closingTerminals.delete(terminalId)
    }
  }

  async function closeTab(id) {
    const b = bucketFor()
    const idx = b.tabs.findIndex(t => t.id === id)
    if (idx < 0) return
    const tab = b.tabs[idx]
    if (tab.kind === 'liupei' && liupeiSession) liupeiHiddenSessions.add(liupeiSession)
    b.tabs.splice(idx, 1)
    if (b.activeId === id) {
      b.activeId = (b.tabs[idx] || b.tabs[idx - 1])?.id || null
    }
    render()
    if (tab.kind === 'terminal') {
      await closeTerminalTab(tab.terminalId)
    }
    const next = activeTab(b)
    if (next?.kind === 'terminal' && b === bucketFor()) terminals?.select(next.terminalId, true)
  }

  async function closeOtherTabs(keepId) {
    const b = bucketFor()
    const victims = b.tabs.filter(t => t.id !== keepId)
    b.tabs = b.tabs.filter(t => t.id === keepId)
    b.activeId = b.tabs[0]?.id || null
    render()
    for (const tab of victims) {
      if (tab.kind === 'terminal') await closeTerminalTab(tab.terminalId)
    }
  }

  async function closeAllTabs() {
    const b = bucketFor()
    const victims = [...b.tabs]
    b.tabs = []
    b.activeId = null
    render()
    for (const tab of victims) {
      if (tab.kind === 'terminal') await closeTerminalTab(tab.terminalId)
    }
  }

  function activateCreatedTerminal(created) {
    const key = created.workspace || '__chat__'
    const b = bucketFor(key)
    const tabId = 'term:' + created.id
    if (!b.tabs.some(t => t.id === tabId)) {
      b.tabs.push({ id: tabId, kind: 'terminal', slotId: SLOTS.panelTerminal, terminalId: created.id })
    }
    b.activeId = tabId
    // A late acknowledgement may register a tab, but must not reopen a collapsed panel.
    if (key === scopeKey() && isOpenPanel() && homeActive) {
      render()
      terminals?.select(created.id, true)
    }
  }

  // Sync terminal tabs from TerminalHub state frames into their respective workspace buckets.
  function syncTerminalTabs(allViews) {
    const visibleViews = allViews.filter(v => !closingTerminals.has(v.id))
    const liveIds = new Set(visibleViews.map(v => 'term:' + v.id))
    // Remove closed terminals from all buckets
    for (const b of buckets.values()) {
      const before = b.tabs.length
      b.tabs = b.tabs.filter(t => t.kind !== 'terminal' || liveIds.has(t.id))
      if (b.tabs.length !== before && !b.tabs.some(t => t.id === b.activeId)) {
        b.activeId = b.tabs.at(-1)?.id || null
      }
    }
    // Insert live terminals into their workspace bucket
    for (const v of visibleViews) {
      const key = v.workspace || '__chat__'
      const b = bucketFor(key)
      const tabId = 'term:' + v.id
      if (!b.tabs.some(t => t.id === tabId)) {
        b.tabs.push({ id: tabId, kind: 'terminal', slotId: SLOTS.panelTerminal, terminalId: v.id })
        if (!b.activeId) b.activeId = tabId
      }
    }
    render()
    const cur = activeTab()
    if (isOpenPanel() && homeActive && cur?.kind === 'terminal') {
      terminals?.select(cur.terminalId, false)
    }
  }

  // Cindy-style Add Tab dropdown
  function closeAddMenu(restore = false) {
    if (!addMenuPopup) return
    const popup = addMenuPopup
    addMenuPopup = null
    if (popup.isConnected) {
      try { if (popup.matches(':popover-open')) popup.hidePopover() } catch {}
      popup.remove()
    }
    addBtn.setAttribute('aria-expanded', 'false')
    if (restore && addBtn.isConnected) addBtn.focus({ preventScroll: true })
  }

  function toggleAddMenu() {
    if (addMenuPopup) { closeAddMenu(true); return }
    closePopup()
    const b = bucketFor()
    const existingSlots = new Set(b.tabs.map(t => t.slotId || normalizePanelSlot(t.kind)).filter(Boolean))
    const popup = node('div', null, 'uiPopup rpAddMenu')
    popup.popover = 'manual'
    popup.setAttribute('role', 'menu')
    popup.setAttribute('aria-label', '添加标签')
    popup.append(node('div', '添加到右侧栏', 'rpMenuHeading'))
    for (const [slotId, meta] of visibleSlots()) {
      const kind = slotKind(slotId)
      const opened = meta.singleton && existingSlots.has(slotId)
      const item = button(null, () => {
        closeAddMenu()
        return openKind(slotId, { forceNew: slotId === SLOTS.panelTerminal })
      }, 'rpMenuItem')
      item.setAttribute('role', 'menuitem')
      item.dataset.addKind = kind
      item.dataset.addSlot = slotId
      item.append(icon(meta.icon), node('span', meta.label, 'rpMenuItemLabel'))
      if (opened) item.append(node('span', '已打开', 'rpMenuMeta'))
      else if (meta.shortcut) item.append(node('kbd', meta.shortcut, 'rpMenuKbd'))
      popup.append(item)
    }
    document.body.append(popup)
    popup.showPopover()
    const r = addBtn.getBoundingClientRect(), edge = 8, gap = 5
    const w = popup.offsetWidth, h = popup.offsetHeight
    popup.style.left = Math.max(edge, Math.min(innerWidth - w - edge, r.left)) + 'px'
    popup.style.top = Math.max(edge, Math.min(innerHeight - h - edge, r.bottom + gap)) + 'px'
    addBtn.setAttribute('aria-expanded', 'true')
    addMenuPopup = popup
    popup.onkeydown = e => {
      const items = [...popup.querySelectorAll('button:not(:disabled)')]
      const i = items.indexOf(document.activeElement)
      if (e.key === 'ArrowDown') items[(i + 1) % items.length]?.focus()
      else if (e.key === 'ArrowUp') items[(i - 1 + items.length) % items.length]?.focus()
      else if (e.key === 'Escape') closeAddMenu(true)
      else if (e.key === 'Tab') { closeAddMenu(true); return }
      else return
      e.preventDefault()
      e.stopPropagation()
    }
    popup.querySelector('button')?.focus({ preventScroll: true })
  }

  document.addEventListener('pointerdown', e => {
    if (addMenuPopup && !addMenuPopup.contains(e.target) && !addBtn.contains(e.target)) closeAddMenu()
  }, true)
  addEventListener('resize', () => { closeAddMenu(); place() })

  // Render Cindy-style EmptyState (reflects live prefixed slot registry and terminal authorization)
  let emptyAuthSig = null
  function renderEmpty() {
    const entries = visibleSlots()
    const sig = entries.map(([id]) => id).join('|')
    if (emptyPane.childElementCount && sig === emptyAuthSig) return
    emptyAuthSig = sig
    const head = node('div', null, 'rpEmptyHead')
    head.append(
      node('span', '工作区面板', 'rpEmptyEyebrow'),
      node('span', '打开工具开始工作', 'rpEmptyTitle'),
      node('span', terminalAuthorized ? '终端、项目文件与会话信息都收纳在这里，随当前项目切换。' : '项目文件与会话信息都收纳在这里。当前未获终端授权。', 'rpEmptyDesc')
    )
    const list = node('div', null, 'rpEmptyList')
    for (const [slotId, meta] of entries) {
      const kind = slotKind(slotId)
      const row = button(null, () => openKind(slotId, { forceNew: slotId === SLOTS.panelTerminal }), 'rpEmptyRow')
      row.dataset.emptyKind = kind
      row.dataset.emptySlot = slotId
      const text = node('span', null, 'rpEmptyText')
      text.append(node('strong', meta.label), node('small', meta.desc))
      row.append(icon(meta.icon), text)
      if (meta.shortcut) row.append(node('kbd', meta.shortcut))
      const arrow = icon('chevron-right')
      arrow.classList.add('rpEmptyArrow')
      row.append(arrow)
      list.append(row)
    }
    emptyPane.replaceChildren(head, list)
  }

  // ---- Host-owned Project Files Tab (R-24) ----
  let tree = null, filesStale = true, fileTimer = 0, fileTag = 0, treeEpoch = 0
  const togglingFolders = new Set()
  let filesBuilt = false, filesHeadTitle, filesRefreshBtn, fileSearchInput, filesBodyEl

  function staleFiles() { filesStale = true }
  function newTree(ctx) {
    return {
      session: ctx?.session || '', workspace: ctx?.workspace || '', bound: !!ctx?.bound, readOnly: !!ctx?.readOnly,
      ignored: false, levels: new Map(), open: new Map(), current: '',
      reason: null, loading: false, query: '', matches: null, partial: false
    }
  }
  function buildFilesShell() {
    if (filesBuilt) return
    filesBuilt = true
    const scroll = node('div', null, 'rpScroll')
    const head = node('div', null, 'rpFilesHead')
    filesHeadTitle = node('h3', '项目文件')
    filesRefreshBtn = button('重新读取', () => loadTree())
    head.append(filesHeadTitle, filesRefreshBtn)
    fileSearchInput = node('input')
    fileSearchInput.type = 'search'
    fileSearchInput.id = 'rpFileSearch'
    fileSearchInput.maxLength = 160
    fileSearchInput.autocomplete = 'off'
    fileSearchInput.spellcheck = false
    fileSearchInput.placeholder = '按文件名搜索'
    fileSearchInput.setAttribute('aria-label', '按文件名搜索')
    fileSearchInput.oninput = () => { clearTimeout(fileTimer); fileTimer = setTimeout(() => findFiles(), 140) }
    fileSearchInput.onkeydown = e => {
      if (e.isComposing) return
      if (e.key === 'Escape' && fileSearchInput.value) { e.preventDefault(); fileSearchInput.value = ''; findFiles() }
      if (e.key === 'ArrowDown') { e.preventDefault(); filesBodyEl.querySelector('.rpFileFound,[role=treeitem][tabindex="0"]')?.focus() }
      if (e.key === 'Enter' && tree?.matches?.length && tree.query === fileSearchInput.value.trim()) {
        e.preventDefault(); filesBodyEl.querySelector('.rpFileFound')?.click()
      }
    }
    filesBodyEl = node('div', null, 'rpFileBody')
    scroll.append(head, fileSearchInput, filesBodyEl)
    filesPane.replaceChildren(scroll)
  }
  function ensureFilesLoaded() {
    buildFilesShell()
    const ctx = context()
    filesHeadTitle.textContent = ctx?.bound && ctx.projectName ? '项目文件 · ' + ctx.projectName : '项目文件'
    const ws = ctx?.workspace || ''
    const moved = !tree || tree.workspace !== ws
    if (moved) {
      clearTimeout(fileTimer)
      fileTimer = 0
      fileTag++
      treeEpoch++
      togglingFolders.clear()
      fileSearchInput.value = ''
    }
    if (moved || tree.session !== (ctx?.session || '') || tree.bound !== !!ctx?.bound || tree.readOnly !== !!ctx?.readOnly || filesStale) {
      if (moved) tree = newTree(ctx)
      tree.session = ctx?.session || ''
      tree.bound = !!ctx?.bound
      tree.readOnly = !!ctx?.readOnly
      loadTree()
    } else if (!filesBodyEl.childElementCount) {
      // S-50. A running task reports often. It must not redraw the list under the owner's hands.
      renderFiles()
    }
  }
  async function loadLevel(target, id) {
    const result = await callService('files', { session: target.session, ...(id ? { node: id } : {}), ignored: target.ignored })
    const known = target.levels.get(id)
    if (result.entries) result.entries.sort((a, b) => (b.kind === 'folder') - (a.kind === 'folder') || natural.compare(a.name, b.name))
    target.levels.set(id, { ...result, shown: known?.shown || FIRST_ROWS })
    return result
  }
  async function loadTree() {
    const target = tree
    filesStale = false
    if (!target) return
    const epoch = ++treeEpoch
    const ctx = context()
    if (!ctx?.session || !ctx.bound) {
      target.loading = false
      target.reason = 'unbound'
      target.levels.clear()
      target.matches = null
      return renderFiles()
    }
    target.loading = true
    renderFiles()
    try {
      const top = await loadLevel(target, '')
      if (epoch !== treeEpoch || tree !== target) return
      target.reason = top.reason || null
      if (target.reason) { target.levels.clear(); target.matches = null }
      else await Promise.all([...target.open.keys()].map(id => loadLevel(target, id).catch(() => {
        target.open.delete(id); target.levels.delete(id)
      })))
    } catch {
      if (epoch !== treeEpoch || tree !== target) return
      target.reason = 'closed'
      target.levels.clear()
    } finally {
      if (epoch === treeEpoch) target.loading = false
    }
    if (epoch !== treeEpoch || tree !== target) return
    if (!target.reason && target.query) return findFiles()
    renderFiles()
  }
  async function toggleFolder(row, open = !tree.open.has(row.id)) {
    const target = tree
    if (!target) return
    const epoch = treeEpoch
    // A folder still loading can be closed and opened again. Its one read goes on.
    if (!open) target.open.delete(row.id)
    else if (togglingFolders.has(row.id)) target.open.set(row.id, row.path)
    else {
      togglingFolders.add(row.id)
      target.open.set(row.id, row.path)
      renderFiles()
      try { await loadLevel(target, row.id) }
      catch {
        target.open.delete(row.id)
        togglingFolders.delete(row.id)
        if (epoch === treeEpoch && tree === target) await loadTree()
        return
      }
      togglingFolders.delete(row.id)
    }
    if (epoch === treeEpoch && tree === target) renderFiles()
  }
  async function findFiles() {
    const target = tree, query = fileSearchInput.value.trim(), tag = ++fileTag
    if (!target) return
    target.query = query
    if (!query || target.reason) { target.matches = null; return renderFiles() }
    try {
      const result = await callService('find', { session: target.session, query, tag })
      if (tree !== target || result.tag !== fileTag) return
      if (result.reason) return loadTree()
      target.matches = result.matches
      target.partial = result.partial
      renderFiles()
    } catch { /* keep previous results */ }
  }
  async function revealFolder(match) {
    const target = tree
    fileSearchInput.value = ''
    target.query = ''
    target.matches = null
    const ids = [...match.parents, match.id], parts = match.path.split('/')
    ids.forEach((id, i) => target.open.set(id, parts.slice(0, i + 1).join('/')))
    target.current = match.id
    await loadTree()
    if (tree === target) focusFileRow(match.id)
  }
  function focusFileRow(id) {
    const row = filesBodyEl.querySelector('[data-node="' + id + '"]')
    row?.focus({ preventScroll: true })
    row?.scrollIntoView({ block: 'nearest' })
  }
  function selectFileRow(list, item) {
    for (const old of list.querySelectorAll('[role=treeitem][tabindex="0"],.rpFileQuote[tabindex="0"]')) old.tabIndex = -1
    item.tabIndex = 0
    const quote = item.querySelector('.rpFileQuote')
    if (quote) quote.tabIndex = 0
    if (item.dataset.node) tree.current = item.dataset.node
  }
  function fileRow(row, level) {
    const item = node('div', null, 'rpFileRow'), folder = row.kind === 'folder', usable = !!row.id
    item.setAttribute('role', 'treeitem')
    item.setAttribute('aria-level', level)
    item.style.setProperty('--level', level - 1)
    if (usable) item.dataset.node = row.id
    if (folder) item.setAttribute('aria-expanded', String(tree.open.has(row.id)))
    const why = row.kind === 'link' ? '链接，不跟随' : closedRows[row.why]
    if (!usable) item.setAttribute('aria-disabled', 'true')
    item.classList.toggle('faint', !usable || !!row.ignored)
    item.title = row.path + (why ? ' · ' + why : row.ignored ? ' · 按忽略规则收起' : '')
    const mark = node('span', null, 'rpFileMark')
    if (folder) mark.append(icon('chevron-right'))
    item.append(mark, icon(folder ? 'folder' : 'file'), node('span', row.name, 'rpFileName'))
    if (why || row.ignored) item.append(node('small', row.kind === 'link' ? '链接' : why ? '不能打开' : '已忽略'))
    item.tabIndex = -1
    if (usable) {
      const quote = node('button', '引用', 'rpFileQuote')
      quote.type = 'button'
      quote.tabIndex = -1
      quote.setAttribute('aria-label', '引用 ' + row.path)
      quote.title = '把位置放进输入框'
      quote.onclick = e => { e.stopPropagation(); quoteFile(row.path, folder) }
      item.append(quote)
      item.onclick = () => {
        tree.current = row.id
        if (folder) toggleFolder(row)
        else { renderFiles(); openFile(row.id) }
      }
    }
    return item
  }
  function treeRows() {
    const rows = []
    const note = (text, level) => {
      const line = node('p', text, 'rpFileNote')
      line.style.setProperty('--level', level - 1)
      rows.push(line)
      return line
    }
    const add = (id, level) => {
      const data = tree.levels.get(id)
      if (!data) return note('正在读取…', level)
      if (data.failure) return note(levelFailures[data.failure] || '无法读取这个目录。', level)
      if (!data.entries) return
      for (const row of data.entries.slice(0, data.shown)) {
        rows.push(fileRow(row, level))
        if (row.kind === 'folder' && tree.open.has(row.id)) add(row.id, level + 1)
      }
      const rest = data.entries.length - data.shown
      if (rest > 0) {
        const line = note(null, level)
        line.append(button('再显示 ' + Math.min(rest, FIRST_ROWS) + ' 项（还有 ' + rest + ' 项）', () => { data.shown += FIRST_ROWS; renderFiles() }, 'rpTextLink'))
      }
      if (data.truncated) note('条目太多，只列出了一部分。可以按文件名搜索。', level)
      if (!data.entries.length) note(data.hidden ? '其余内容已按忽略规则收起' : '空目录', level)
    }
    add('', 1)
    return rows
  }
  function treeKeys(e) {
    const item = e.target.closest('[role=treeitem]')
    if (!item || e.target !== item || e.ctrlKey || e.metaKey || e.altKey) return
    const all = [...e.currentTarget.querySelectorAll('[role=treeitem]')], at = all.indexOf(item)
    const level = el => +el.getAttribute('aria-level'), open = item.getAttribute('aria-expanded')
    let next
    if (e.key === 'ArrowDown') next = all[at + 1]
    else if (e.key === 'ArrowUp') next = all[at - 1]
    else if (e.key === 'Home') next = all[0]
    else if (e.key === 'End') next = all.at(-1)
    else if (e.key === 'ArrowRight' && open === 'true') next = all[at + 1] && level(all[at + 1]) > level(item) ? all[at + 1] : null
    else if (e.key === 'ArrowLeft' && open !== 'true') next = all.slice(0, at).findLast(el => level(el) < level(item))
    else if (e.key === 'ArrowRight' && open === 'false' || e.key === 'ArrowLeft' && open === 'true' || e.key === 'Enter' || e.key === ' ') {
      e.preventDefault(); item.click(); return
    } else if (!['ArrowLeft', 'ArrowRight'].includes(e.key)) return
    e.preventDefault()
    if (next) { selectFileRow(e.currentTarget, next); next.focus({ preventScroll: true }); next.scrollIntoView({ block: 'nearest' }) }
  }
  function foundRows() {
    if (!tree.matches.length) return [node('p', '没有匹配的文件。收起的内容不在搜索范围内。', 'rpFileNote')]
    const list = node('ul', null, 'rpFileResults')
    for (const row of tree.matches) {
      const line = node('li')
      const open = button(null, () => row.kind === 'folder' ? revealFolder(row) : openFile(row.id), 'rpFileFound')
      open.title = row.path
      const words = node('span', null, 'rpFileName')
      words.append(node('span', row.name), node('small', parentOf(row.path) || '项目根目录'))
      open.append(icon(row.kind === 'folder' ? 'folder' : 'file'), words)
      const quote = button('引用', () => quoteFile(row.path, row.kind === 'folder'), 'rpFileQuote')
      quote.setAttribute('aria-label', '引用 ' + row.path)
      line.append(open, quote)
      list.append(line)
    }
    list.onkeydown = e => {
      if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') return
      const all = [...list.querySelectorAll('.rpFileFound')], at = all.indexOf(e.target.closest('li')?.firstChild)
      e.preventDefault()
      const next = all[at + (e.key === 'ArrowDown' ? 1 : -1)]
      if (next) next.focus()
      else if (e.key === 'ArrowUp') fileSearchInput.focus()
    }
    return [list, ...(tree.partial ? [node('p', '项目文件很多，只搜索了一部分。输入更完整的名称也可能找不到靠后的文件。', 'rpFileNote')] : [])]
  }
  function renderFiles() {
    if (!filesBuilt || !tree) return
    const scroll = filesPane.firstElementChild, top = scroll.scrollTop
    const held = filesBodyEl.contains(document.activeElement) && document.activeElement.closest('[data-node]')?.dataset.node
    filesPane.setAttribute('aria-busy', String(tree.loading))
    fileSearchInput.hidden = !!tree.reason
    filesRefreshBtn.hidden = tree.reason === 'unbound' || tree.reason === 'readOnly'
    const ctx = context()
    if (tree.reason) {
      const [text, label] = noFolder[tree.reason] || noFolder.closed
      const box = node('div', null, 'rpFileEmpty')
      box.append(node('p', text))
      if (label && !ctx?.tutorial) {
        box.append(button(label, () => tree.reason === 'unbound' ? addProject() : linkProject(), 'secondary'))
      }
      filesBodyEl.replaceChildren(box)
      return
    }
    if (tree.matches) { filesBodyEl.replaceChildren(...foundRows()); return }
    const list = node('div', null, 'rpFileTree')
    list.setAttribute('role', 'tree')
    list.setAttribute('aria-label', '项目文件')
    list.append(...treeRows())
    list.onkeydown = treeKeys
    list.addEventListener('focusin', e => { const item = e.target.closest('[role=treeitem]'); if (item) selectFileRow(list, item) })
    const cur = tree.current && list.querySelector('[data-node="' + tree.current + '"]') || list.querySelector('[role=treeitem]')
    if (cur) selectFileRow(list, cur)
    const hidden = [...tree.levels.values()].reduce((n, l) => n + (l.hidden || 0), 0)
    filesBodyEl.replaceChildren(list)
    if (hidden || tree.ignored) {
      filesBodyEl.append(button(tree.ignored ? '收起忽略的内容' : '显示忽略的内容（' + hidden + '）', () => {
        tree.ignored = !tree.ignored
        return loadTree()
      }, 'rpTextLink'))
    }
    scroll.scrollTop = top
    if (held) focusFileRow(held)
  }

  // ---- Info & Results Panes (from workbench read-only panelSummary) ----
  function pairRow(k, v) {
    const r = node('div', null, 'rpPair')
    r.append(node('span', k), node('span', v ?? '未记录'))
    return r
  }
  // A running task reports often. Keep the place and the focus, and leave an unchanged pane alone.
  const drawn = new Map()
  function refresh(pane, data, build) {
    const session = summary?.session || '', text = JSON.stringify(data ?? null), last = drawn.get(pane)
    const same = last?.session === session
    if (same && last.text === text) return
    const top = same ? pane.firstElementChild?.scrollTop || 0 : 0
    const held = same && pane.contains(document.activeElement) ? document.activeElement.textContent : null
    drawn.set(pane, { session, text })
    build(data)
    pane.firstElementChild.scrollTop = top
    if (held) [...pane.querySelectorAll('button')].find(b => b.textContent === held)?.focus({ preventScroll: true })
  }
  const renderInfo = () => refresh(infoPane, summary?.info, drawInfo)
  const renderResults = () => refresh(resultsPane, summary?.results, drawResults)
  function drawInfo(data) {
    const scroll = node('div', null, 'rpScroll')
    if (!data) {
      const empty = node('div', null, 'rpFileEmpty')
      empty.append(node('p', '当前会话尚无详情记录。'))
      scroll.append(empty)
      infoPane.replaceChildren(scroll)
      return
    }
    const actionRow = (label, onClick) => {
      const btn = button(null, onClick, 'rpActionRow')
      btn.append(node('span', label), icon('chevron-right'))
      return btn
    }
    const sec = (title, items, grouped = false) => {
      const s = node('section', null, 'rpSection')
      s.append(node('h3', title))
      const list = items.filter(Boolean)
      if (grouped && list.length) {
        const card = node('div', null, 'rpGroup')
        card.append(...list)
        s.append(card)
      } else s.append(...list)
      scroll.append(s)
    }
    const cfg = []
    for (const [k, v] of data.config || []) {
      if (k === '__modelAction__') cfg.push(actionRow('选择模型', () => panelAction({ kind: 'model' })))
      else if (k === '__accessAction__') cfg.push(actionRow('切换权限', () => panelAction({ kind: 'access' })))
      else cfg.push(pairRow(k, v))
    }
    sec('配置', cfg, true)
    if (data.instructions) {
      const ins = data.instructions
      const fmtSize = b => !b ? '0 B' : b < 1024 ? b + ' B' : (b / 1024).toFixed(1) + ' KiB'
      const ratio = !ins.loadedCount ? '未发现'
        : !ins.capacityKnown ? `已载入 ${ins.loadedCount} 份 · ${fmtSize(ins.includedBytes)}（窗口容量未知）`
        : ins.isExternal ? `已载入 ${ins.loadedCount} 份 · ${fmtSize(ins.includedBytes)}（约 ${ins.ratioPercent}% 估算）`
        : `已载入 ${ins.loadedCount} 份 · ${fmtSize(ins.includedBytes)}（${ins.ratioPercent}%）`
      const fold = node('details', null, 'rpInstrFold')
      // Keep the owner's choice across redraws: the run data changes often while a task runs.
      fold.open = rpInstrOpen
      fold.ontoggle = () => { rpInstrOpen = fold.open }
      const sum = node('summary', null, 'rpInstrSummary')
      const flags = [
        ins.truncated && '已截断',
        ins.skippedLinkCount > 0 && `跳过链接 ${ins.skippedLinkCount}`,
        ins.highShare && '占比偏高',
        ins.hardRules?.conflicts?.length > 0 && `冲突 ${ins.hardRules.conflicts.length}`,
        ins.stalePaths?.length > 0 && `疑似失效路径 ${ins.stalePaths.length}`
      ].filter(Boolean)
      sum.append(node('span', '指令与规范'), node('small', flags.length ? `${ratio} · ${flags.join(' · ')}` : ratio))
      fold.append(sum)
      const body = node('div', null, 'rpGroup')
      const renderGroup = (title, items, emptyText) => {
        body.append(pairRow(title, items.length ? `${items.length} 项` : emptyText))
        for (const item of items) {
          const stateParts = [
            item.skippedLink ? '因链接跳过'
              : item.truncated ? `已截断，仅前 ${item.includedBytes} 字节`
              : '已钉固'
          ]
          if (item.omittedHeadings?.length) stateParts.push(`省去 ${item.omittedHeadings.length} 个章节`)
          if (item.diskChanged) stateParts.push('磁盘已更新（下一轮生效）')
          const val = (item.skippedLink ? '' : fmtSize(item.includedBytes) + ' · ') + stateParts.join(' · ')
          body.append(pairRow(item.relativePath, val))
        }
      }
      const projEntries = (ins.entries || []).filter(e => e.scope === 'project')
      const userEntries = (ins.entries || []).filter(e => e.scope === 'user')
      renderGroup('项目级', projEntries, '未发现')
      renderGroup('用户级', userEntries, ins.userDirConfigured ? '未发现' : '未配置')
      if (ins.hardRules?.conflicts?.length) {
        for (const cf of ins.hardRules.conflicts) {
          body.append(pairRow('规则冲突 · ' + cf.key, `${cf.sourceA} (${cf.valueA}) vs ${cf.sourceB} (${cf.valueB})`))
        }
      }
      if (ins.stalePaths?.length) {
        body.append(pairRow('疑似失效路径', ins.stalePaths.slice(0, 6).join('、') + (ins.stalePaths.length > 6 ? ' 等' : '')))
      }
      fold.append(body)
      if (!data.readOnly && ins.loadedCount > 0) {
        fold.append(button('按需规范冷体检…', () => panelAction({ kind: 'normsCheckup' }), 'rpTextLink'))
      }
      const latestCheckup = data.normsCheckups?.at(-1)
      if (latestCheckup) {
        const st = latestCheckup.status === 'running' ? '体检中…' : latestCheckup.status === 'completed' ? '已完成' : '未完成'
        const detail = node('details', null, 'rpInstrFold')
        detail.append(node('summary', `最近规范冷体检 · ${latestCheckup.modelLabel} · ${st}`, 'rpInstrSummary'))
        if (latestCheckup.text) detail.append(node('pre', latestCheckup.text, 'rpPre'))
        fold.append(detail)
      }
      if (!ins.userDirConfigured) {
        fold.append(button('在设置中配置用户级指令目录', () => panelAction({ kind: 'openGeneralSettings', focusSetting: 'user-instructions-dir' }), 'rpTextLink'))
      }
      const wrap = node('section', null, 'rpSection')
      wrap.append(fold)
      scroll.append(wrap)
    }
    const run = (data.run || []).map(([k, v]) => pairRow(k, v))
    const runExtra = []
    if (data.availableHistory) {
      const p = node('p', data.availableHistory, 'rpNote')
      p.id = 'rpAvailableHistory'
      runExtra.push(p)
    }
    if (data.hasTurns) run.push(actionRow('查看轨迹', () => openKind(SLOTS.panelTrace)))
    sec('运行情况', run, true)
    if (runExtra.length) scroll.lastElementChild.append(...runExtra)
    const dm = data.deliveryMetrics
    if (dm && (dm.plannedTurns || dm.totalModifiedFiles || dm.coldReviewTotal || dm.verifyFailThenRetryCount)) {
      const mRows = [
        pairRow('计划轮次 / 修订', `${dm.plannedTurns} 轮 / ${dm.amendedPlans} 次`),
        pairRow('改动文件 / 计划外', `${dm.totalModifiedFiles} / ${dm.outOfPlanFiles}`),
        ...(dm.outOfScopeHits ? [pairRow('触碰不碰范围', String(dm.outOfScopeHits))] : []),
        ...(dm.unregisteredWrites ? [pairRow('未登记工作区改动', String(dm.unregisteredWrites))] : []),
        ...(dm.justifiedDeviations ? [pairRow('归因正当补充', String(dm.justifiedDeviations))] : []),
        ...(dm.verifyFailThenRetryCount ? [pairRow('验败后再修再验', String(dm.verifyFailThenRetryCount))] : []),
        ...(dm.coldReviewTotal ? [pairRow('独立冷复核（带回 / 驳回 / 待处理）',
          `${dm.coldReviewTotal}（${dm.coldReviewBroughtToFix} / ${dm.coldReviewDismissed} / ${dm.coldReviewOpen}）`)] : [])
      ]
      sec('计划与交付事实', mRows, true)
    }
    if (data.turnChecks?.length) {
      sec('回合核对', data.turnChecks.slice(-6).reverse().map(c => {
        const parts = ['第 ' + c.turnNumber + ' 轮', c.changeLabel]
        if (c.statusLabel) parts.push(c.statusLabel)
        if (c.outOfScopeHitCount) parts.push('碰不碰范围 ' + c.outOfScopeHitCount)
        if (c.unregisteredWriteCount) parts.push('未登记改 ' + c.unregisteredWriteCount)
        if (c.failedCount) parts.push('失败 ' + c.failedCount)
        if (c.deniedCount) parts.push('已拒 ' + c.deniedCount)
        if (c.incompleteTodoCount) parts.push('待办未完 ' + c.incompleteTodoCount)
        if (c.announcedNotDone) parts.push('宣告未动手')
        return button(parts.join(' · '), () => panelAction({ kind: 'goMessage', seq: c.seq }), 'rpTextLink')
      }))
    }
    if (data.failed?.length) {
      sec('最近的异常', data.failed.map(row =>
        button(row.preview, () => openKind(SLOTS.panelTrace, { key: row.key, seq: row.seq }), 'rpTextLink')))
    }
    if (data.feedback?.length) {
      sec('本机反馈', data.feedback.map(text => node('pre', text, 'rpPre')))
    }
    infoPane.replaceChildren(scroll)
  }

  function drawResults(data) {
    const scroll = node('div', null, 'rpScroll')
    if (data?.plans?.length) {
      const sec = node('section', null, 'rpSection')
      sec.append(node('h3', '计划'), ...data.plans.map(p =>
        button('#' + p.seq + '　' + p.preview, () => panelAction({ kind: 'goMessage', seq: p.seq }), 'rpTextLink')))
      scroll.append(sec)
    }
    const sec = node('section', null, 'rpSection')
    sec.append(node('h3', '交付物'))
    const receipts = data?.receipts || []
    if (!receipts.length) {
      sec.append(node('p', '尚无已发布的文档。', 'rpNote'))
    } else {
      for (const r of receipts) {
        const box = node('div', null, 'rpReceipt')
        box.append(pairRow('文档', r.target), pairRow('写入后', r.after))
        const acts = node('div', null, 'rpReceiptActions')
        acts.append(button('查看回执', () => panelAction({ kind: 'receipt', seq: r.seq }), 'rpTextLink'))
        if (r.canOpen) acts.append(button('打开文档', () => panelAction({ kind: 'publication' }), 'secondary'))
        box.append(acts)
        sec.append(box)
      }
    }
    const changedTurns = (data?.turnChecks || []).filter(c => c.files?.length)
    if (changedTurns.length) {
      const fsec = node('section', null, 'rpSection')
      fsec.append(node('h3', '项目文件改动'))
      for (const c of changedTurns.slice(-6).reverse()) {
        const box = node('div', null, 'rpReceipt')
        box.append(pairRow('第 ' + c.turnNumber + ' 轮', c.statusLabel || c.changeLabel))
        for (const f of c.files) {
          box.append(pairRow((f.created ? '新建 ' : '') + f.path, '+' + f.added + ' −' + f.removed))
        }
        if (c.hasCommandWarning) box.append(node('p', '含命令执行，工作区其余变动以实际为准。', 'rpNote'))
        const acts = node('div', null, 'rpReceiptActions')
        acts.append(button('定位到该轮', () => panelAction({ kind: 'goMessage', seq: c.seq }), 'rpTextLink'))
        box.append(acts)
        fsec.append(box)
      }
      scroll.append(fsec)
    }
    scroll.append(sec)
    resultsPane.replaceChildren(scroll)
  }

  function render() {
    const ws = scopeKey()
    if (ws !== lastScope) {
      const prevScope = lastScope
      lastScope = ws
      staleFiles()
      // When an unbound conversation binds a project while viewing a non-terminal tool
      // (e.g. clicking '添加项目' from inside the Files tab), carry that tab into the new project.
      if (prevScope === '__chat__' && ws !== '__chat__') {
        const prevBucket = buckets.get(prevScope)
        const prevActive = prevBucket ? activeTab(prevBucket) : null
        const nextBucket = bucketFor(ws)
        if (prevActive && prevActive.kind !== 'terminal' && !nextBucket.tabs.length) {
          nextBucket.tabs.push({ id: prevActive.id, kind: prevActive.kind })
          nextBucket.activeId = prevActive.id
        }
      }
    }
    const b = bucketFor(ws)
    const active = activeTab(b)
    const termList = terminals ? terminals.list(ws === '__chat__' ? null : ws) : []
    const termMap = new Map(termList.map(v => [v.id, v]))

    const rows = b.tabs.map(t => {
      const slotId = t.slotId || normalizePanelSlot(t.kind) || t.kind
      const meta = slotMeta(slotId)
      if (t.kind === 'terminal') {
        const tv = termMap.get(t.terminalId)
        return [t.id, t.kind, slotId, tv?.label || '终端', tv?.fullTitle || '', tv?.dotState || 'running', t === active]
      }
      if (t.kind === 'liupei') {
        return [t.id, t.kind, slotId, meta?.label || '六辔', meta?.label || '六辔', liupeiUnread && t !== active ? 'unread' : '', t === active]
      }
      return [t.id, t.kind, slotId, meta?.label || t.kind, meta?.label || t.kind, '', t === active]
    })
    const sig = JSON.stringify(rows)
    if (sig !== tabSig) {
      tabSig = sig
      const held = tabList.contains(document.activeElement) && document.activeElement.dataset.tabKey
      tabList.replaceChildren(...rows.map(([id, kind, slotId, label, titleText, dotState, selected]) => {
        const meta = slotMeta(slotId)
        const pill = node('div', null, 'rpTab' + (selected ? ' selected' : ''))
        pill.dataset.tabId = id
        pill.dataset.kind = kind
        pill.dataset.slot = slotId
        const selectBtn = button(null, () => activateTab(id, true), 'rpTabSelect')
        selectBtn.setAttribute('role', 'tab')
        selectBtn.setAttribute('aria-selected', String(selected))
        selectBtn.tabIndex = selected ? 0 : -1
        selectBtn.dataset.tabKey = 'sel:' + id
        selectBtn.title = titleText || label
        selectBtn.append(icon(meta?.icon || 'info'), node('span', label, 'rpTabLabel'))
        if (kind === 'terminal' && dotState) {
          const dot = node('span', null, 'rpTabDot')
          dot.dataset.state = dotState
          dot.setAttribute('aria-hidden', 'true')
          selectBtn.append(dot)
        } else if (kind === 'liupei' && dotState === 'unread') {
          const dot = node('span', null, 'rpTabUnread')
          dot.setAttribute('aria-hidden', 'true')
          selectBtn.append(dot)
        }
        const x = namedIcon('close', '关闭' + label, e => { e?.stopPropagation?.(); return closeTab(id) })
        x.className = 'rpTabClose'
        x.dataset.tabKey = 'cls:' + id
        pill.onauxclick = e => { if (e.button === 1) { e.preventDefault(); e.stopPropagation(); closeTab(id) } }
        pill.onmousedown = e => { if (e.button === 1) e.preventDefault() }
        pill.oncontextmenu = e => {
          e.preventDefault()
          commandMenu(selectBtn, [
            ['关闭标签', () => closeTab(id)],
            ['关闭其他标签', () => closeOtherTabs(id), { disabled: bucketFor().tabs.length <= 1 }],
            ['关闭全部标签', () => closeAllTabs()]
          ], 'start')
        }
        pill.append(selectBtn, x)
        return pill
      }))
      if (held) [...tabList.querySelectorAll('button')].find(el => el.dataset.tabKey === held)?.focus({ preventScroll: true })
      tabList.querySelector('.selected')?.scrollIntoView({ block: 'nearest', inline: 'nearest' })
    }

    // Show the active body pane
    const hasTabs = !!active
    emptyPane.hidden = hasTabs
    liupeiPane.hidden = !hasTabs || active.kind !== 'liupei'
    terminalPane.hidden = !hasTabs || active.kind !== 'terminal'
    filesPane.hidden = !hasTabs || active.kind !== 'files'
    tracePane.hidden = !hasTabs || active.kind !== 'trace'
    infoPane.hidden = !hasTabs || active.kind !== 'info'
    resultsPane.hidden = !hasTabs || active.kind !== 'results'

    if (!hasTabs) renderEmpty()
    else if (active.kind === 'liupei' && isOpenPanel() && homeActive) {
      if (liupeiUnread) { liupeiUnread = false; syncLiupeiUnreadIndicator() }
      liupeiPanel.activate()
    }
    else if (active.kind === 'terminal' && isOpenPanel() && homeActive && terminals && terminals.activeId !== active.terminalId) {
      terminals.select(active.terminalId, false)
    }
    else if (active.kind === 'files' && isOpenPanel() && homeActive) ensureFilesLoaded()
    else if (active.kind === 'trace' && isOpenPanel() && homeActive) tracePanel.activate()
    else if (active.kind === 'info') renderInfo()
    else if (active.kind === 'results') renderResults()
  }

  // Keyboard navigation on the Cindy TabList (Left/Right/Home/End)
  tabList.onkeydown = e => {
    if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(e.key)) return
    const items = [...tabList.querySelectorAll('[role=tab]')]
    const i = items.indexOf(e.target)
    if (i < 0 || !items.length) return
    e.preventDefault()
    const next = e.key === 'Home' ? 0 : e.key === 'End' ? items.length - 1 : (i + (e.key === 'ArrowRight' ? 1 : -1) + items.length) % items.length
    const target = items[next]
    activateTab(target.closest('.rpTab').dataset.tabId, false)
    tabList.querySelectorAll('[role=tab]')[next]?.focus({ preventScroll: true })
  }

  // Left-seam drag resize + keyboard + double-click reset
  const persistWidth = () => {
    const clean = width && Number.isInteger(Math.round(width)) ? Math.max(240, Math.min(820, Math.round(width))) : 0
    onPersistWidth?.(clean)
  }
  grip.onpointerdown = e => {
    if (e.button !== 0 || grip.hidden || drag) return
    grip.setPointerCapture(e.pointerId)
    drag = { id:e.pointerId, x:e.clientX, size:place(), before:width }
    layout.classList.add('resizing')
    e.preventDefault()
  }
  grip.onpointermove = e => {
    if (!drag || drag.id !== e.pointerId) return
    const next = clampWidth(drag.size + (drag.x - e.clientX))
    if (drag) width = next
    place()
  }
  grip.onpointerup = grip.onpointercancel = grip.onlostpointercapture = e => {
    if (!drag || drag.id !== e.pointerId) return
    const before = drag.before
    drag = null
    layout.classList.remove('resizing')
    if (e.type !== 'pointerup' || grip.hidden) {
      width = before
      place()
    } else if (before !== width) persistWidth()
  }
  grip.onkeydown = e => {
    if (grip.hidden || drag) return
    const step = { ArrowLeft: 24, ArrowRight: -24 }[e.key]
    if (!step) return
    e.preventDefault()
    width = clampWidth(place() + step)
    place()
    persistWidth()
  }
  grip.ondblclick = () => { if (!grip.hidden && !drag) { width = 0; place(); persistWidth() } }

  // Triggers & global shortcuts
  openBtn.onclick = () => setOpen(true)
  termBtn.onclick = () => { if (terminalAuthorized) openKind(SLOTS.panelTerminal) }

  const isToggleTerminal = e => e.ctrlKey && !e.metaKey && !e.altKey && e.code === 'Backquote'
  document.addEventListener('keydown', e => {
    if (!homeActive || !available || document.querySelector('dialog[open]')) return
    if (isToggleTerminal(e)) {
      if (!terminalAuthorized) return
      e.preventDefault()
      const cur = activeTab()
      if (isOpenPanel() && cur?.kind === 'terminal') setOpen(false, 'return')
      else openKind(SLOTS.panelTerminal)
      return
    }
    if (e.key === 'Escape' && isMaxPanel() && !layout.classList.contains('focus') && !e.defaultPrevented && !document.querySelector(':popover-open')) {
      e.preventDefault()
      panelMode = 'open'
      place()
    }
  })

  let lastObservedLayout = ''
  new MutationObserver(() => {
    const nextSig = [
      layout.classList.contains('focus'),
      layout.classList.contains('stack'),
      layout.style.getPropertyValue('--nav-width'),
      layout.style.getPropertyValue('--side-width')
    ].join('|')
    if (nextSig === lastObservedLayout) return
    lastObservedLayout = nextSig
    place()
  }).observe(layout, { attributes: true, attributeFilter: ['class', 'style'] })

  return {
    terminalContainer: terminalPane,
    attachTerminals(api) { terminals = api },
    registerSlot(slotId, meta) {
      if (!isValidSlotId(slotId) || !meta?.label) return false
      slotRegistry.set(slotId, { kind: slotKind(slotId), singleton: true, icon: 'info', desc: '', ...meta })
      emptyAuthSig = null
      return true
    },
    setWidth(next) {
      if (drag) return
      const clean = Number.isInteger(next) && next >= 240 && next <= 820 ? next : 0
      if (clean === width) return
      width = clean
      if (isOpenPanel()) place()
    },
    syncTerminalTabs,
    activateCreatedTerminal,
    closeMenus() { closeAddMenu(false) },
    openKind,
    openTerminal(options = {}) { return openKind(SLOTS.panelTerminal, { forceNew: true, ...options }) },
    getLayoutState() {
      const b = bucketFor()
      const openSlots = [...new Set(b.tabs.map(t => t.slotId || normalizePanelSlot(t.kind)).filter(Boolean))]
      const active = activeTab(b)
      return {
        mode: panelMode,
        width: width || 0,
        activeSlot: active ? (active.slotId || normalizePanelSlot(active.kind)) : null,
        openSlots
      }
    },
    restoreLayout(panelState, { terminalAllowed = terminalAuthorized } = {}) {
      if (!panelState || !['closed', 'open', 'maximized'].includes(panelState.mode)) return
      terminalAuthorized = !!terminalAllowed
      if (Number.isInteger(panelState.width) && panelState.width >= 0) width = panelState.width
      const b = bucketFor()
      const openSlots = Array.isArray(panelState.openSlots) ? panelState.openSlots : []
      for (const raw of openSlots) {
        const slotId = normalizePanelSlot(raw)
        if (!slotId || !slotRegistry.has(slotId)) continue
        // Never auto-spawn or replay a terminal during layout restore (S-11, R-23).
        if (slotId === SLOTS.panelTerminal) continue
        // 六辔 panel is contextual to active 六辔 sessions (D-145); do not orphan onto Longe sessions.
        if (slotId === SLOTS.panelLiupei && !liupeiActive) continue
        const kind = slotKind(slotId)
        if (!b.tabs.some(t => t.id === kind || t.slotId === slotId)) b.tabs.push({ id: kind, kind, slotId })
      }
      const activeSlot = normalizePanelSlot(panelState.activeSlot)
      if (activeSlot && activeSlot !== SLOTS.panelTerminal && slotRegistry.has(activeSlot)) {
        const match = b.tabs.find(t => t.slotId === activeSlot || t.id === slotKind(activeSlot))
        if (match) b.activeId = match.id
      }
      if (!b.tabs.some(t => t.id === b.activeId)) b.activeId = b.tabs[0]?.id || null
      // R-23, S-11. A terminal-only panel has nothing to show after the
      // instance is gone. Keep the explicit new-terminal trigger reachable.
      // On reload sync() may still be awaiting the live terminal list.
      // The window-local flag keeps the existing connection visible until it arrives.
      const missingTerminal = !reopenInThisWindow && openSlots.includes(SLOTS.panelTerminal) && !b.tabs.length
      panelMode = missingTerminal ? 'closed' : panelState.mode
      emptyAuthSig = null
      place()
      if (isOpenPanel() && homeActive) render()
    },
    setSummary(next) {
      summary = next
      if (isOpenPanel() && homeActive) {
        const cur = activeTab()
        if (cur?.kind === 'info') renderInfo()
        else if (cur?.kind === 'results') renderResults()
        else if (cur?.kind === 'files') ensureFilesLoaded()
      }
    },
    setTrace(next) {
      tracePanel.setData(next)
    },
    // D-145 (#456). Auto-open right-sidebar 六辔 tab on 六辔 sessions, respect manual hide, show unread dot,
    // and auto-hide the tab when switching back to Longe Agent.
    setLiupei(next) {
      if (!next || !next.active) {
        const wasActive = liupeiActive
        liupeiHiddenSessions.delete('__new__')
        liupeiActive = false
        liupeiSession = ''
        liupeiUnread = false
        emptyAuthSig = null
        syncLiupeiUnreadIndicator()
        liupeiPanel.setData(null)
        if (wasActive) {
          let collapsed = false
          for (const b of buckets.values()) {
            const hadActive = b.activeId === 'liupei'
            const idx = b.tabs.findIndex(t => t.kind === 'liupei')
            if (idx >= 0) b.tabs.splice(idx, 1)
            if (hadActive) {
              b.activeId = b.tabs[0]?.id || null
              if (!b.tabs.length && b === bucketFor() && isOpenPanel()) collapsed = true
            }
          }
          if (collapsed) { changeOpen(false); place() }
          render()
        }
        return
      }
      const prevSession = liupeiSession
      const nextSession = String(next.session || '__new__')
      if (prevSession === '__new__' && nextSession !== '__new__' && liupeiHiddenSessions.has('__new__')) {
        liupeiHiddenSessions.delete('__new__')
        liupeiHiddenSessions.add(nextSession)
      }
      const justActivated = !liupeiActive || nextSession !== prevSession
      liupeiActive = true
      liupeiSession = nextSession
      emptyAuthSig = null
      const { added } = liupeiPanel.setData(next)
      const hiddenForSession = liupeiHiddenSessions.has(nextSession)
      const viewing = isOpenPanel() && homeActive && !layout.classList.contains('focus') && activeTab()?.kind === 'liupei'
      const b = bucketFor()
      if (!hiddenForSession && !b.tabs.some(t => t.kind === 'liupei')) {
        b.tabs.unshift({ id: 'liupei', kind: 'liupei', slotId: SLOTS.panelLiupei })
      }
      if (justActivated) {
        if (!hiddenForSession && homeActive && available && !sideConflict() && !layout.classList.contains('focus')) {
          b.activeId = 'liupei'
          liupeiUnread = false
          if (!isOpenPanel()) { changeOpen(true); place() }
          render()
          liupeiPanel.activate()
        } else {
          render()
        }
      } else {
        if (added > 0 && !viewing) liupeiUnread = true
        if (viewing) liupeiUnread = false
        render()
      }
      syncLiupeiUnreadIndicator()
    },
    invalidateFiles() {
      staleFiles()
      if (isOpenPanel() && homeActive && activeTab()?.kind === 'files') ensureFilesLoaded()
    },
    sync({ isHome, usable, connected, isDark, stopped, terminalAllowed }) {
      homeActive = !!isHome
      available = !!usable
      if (typeof terminalAllowed === 'boolean') {
        const nextAllowed = terminalAllowed && !stopped
        if (nextAllowed !== terminalAuthorized) {
          terminalAuthorized = nextAllowed
          emptyAuthSig = null
        }
      } else if (stopped && terminalAuthorized) {
        terminalAuthorized = false
        emptyAuthSig = null
      }
      termBtn.hidden = !terminalAuthorized
      if (!homeActive || !available) closeAddMenu()
      terminals?.sync({ usable: usable && terminalAuthorized, connected, isDark, stopped })
      if (usable && homeActive && !restored) {
        restored = true
        try { reopenInThisWindow = sessionStorage.getItem(OPEN_KEY) === '1' } catch {}
        if (reopenInThisWindow) {
          panelMode = 'open'
          terminals?.ensureFollowed?.()
        }
      }
      if (usable && homeActive && liupeiActive && !liupeiHiddenSessions.has(liupeiSession) && !isOpenPanel() && !sideConflict() && !layout.classList.contains('focus')) {
        const b = bucketFor()
        if (!b.tabs.some(t => t.kind === 'liupei')) b.tabs.unshift({ id: 'liupei', kind: 'liupei', slotId: SLOTS.panelLiupei })
        b.activeId = 'liupei'
        changeOpen(true)
      }
      place()
      if (isOpenPanel() && homeActive) render()
    },
    get open() { return isOpenPanel() && homeActive && !layout.classList.contains('focus') },
    get triggersVisible() { return !isOpenPanel() && homeActive && available && !layout.classList.contains('focus') }
  }
}
