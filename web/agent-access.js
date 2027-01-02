// D-130 / Host R-98. "Agent 权限" interactive flow-ribbon permission control surface.
// Lets the user inspect at a glance what Longe Agent can touch across apps and containers,
// see real 7/30/90-day usage counts, and toggle per-app or per-container permissions live.
import { node } from './controls.js'

const SVG_NS = 'http://www.w3.org/2000/svg'

const SOURCE_META = [
  { id: 'bundled_default', label: '随附默认' },
  { id: 'per_session', label: '单次授权' },
  { id: 'manual_wiring', label: '手动接线' },
  { id: 'off', label: '已关闭' }
]

const CAP_META = [
  { id: 'read', label: '读取' },
  { id: 'write', label: '提议写入' },
  { id: 'remind', label: '提议提醒' },
  { id: 'skills', label: '使用技能' }
]

const APP_TONES = {
  'ai.longe.whiteboard': 0,
  'ai.longe.shiye': 1,
  'ai.longe.calendar': 3,
  'ai.longe.skills': 2
}

const APP_GLYPH_CHAR = {
  'ai.longe.whiteboard': '板',
  'ai.longe.shiye': '页',
  'ai.longe.calendar': '历',
  'ai.longe.skills': '技'
}

function appTone(pkg) {
  if (pkg in APP_TONES) return APP_TONES[pkg]
  let h = 0
  for (let i = 0; i < pkg.length; i++) h = (h * 31 + pkg.charCodeAt(i)) >>> 0
  return h % 6
}

function appGlyph(pkg, name) {
  if (pkg in APP_GLYPH_CHAR) return APP_GLYPH_CHAR[pkg]
  const clean = (name || pkg || '?').trim()
  return [...clean][0] || '?'
}

function svgEl(tag, attrs = {}) {
  const el = document.createElementNS(SVG_NS, tag)
  for (const [k, v] of Object.entries(attrs)) {
    if (v !== null && v !== undefined) el.setAttribute(k, String(v))
  }
  return el
}

function formatRelative(iso) {
  if (!iso) return '未用'
  const t = Date.parse(iso)
  if (!Number.isFinite(t)) return '未用'
  const diffMs = Math.max(0, Date.now() - t)
  const mins = Math.floor(diffMs / 60000)
  if (mins < 2) return '刚刚'
  if (mins < 60) return `${mins} 分钟前`
  const hrs = Math.floor(mins / 60)
  if (hrs < 24) return `${hrs} 小时前`
  const days = Math.floor(hrs / 24)
  if (days === 1) return '昨天'
  if (days < 14) return `${days} 天前`
  const weeks = Math.floor(days / 7)
  if (weeks < 8) return `${weeks} 周前`
  return `${Math.floor(days / 30)} 个月前`
}

function appLabel(entry) {
  return entry.isBundled ? entry.appName : entry.appName + ' · ' + (entry.publisher || entry.appKey).slice(0, 8)
}

function unavailableLabel(entry) {
  if (entry.appState !== 'active') return '已停用'
  if (entry.wiringStatus === 'reconfirm') return '待确认'
  if (entry.wiringStatus === 'stopped') return '暂不可用'
  return '已关'
}

function describeSource(entry) {
  if (!entry.effectiveEnabled) {
    if (entry.appState !== 'active') return '应用当前已停用，Agent 无法访问'
    if (entry.wiringStatus === 'reconfirm') return '接线已变化，请在应用管理中重新确认。'
    if (entry.wiringStatus === 'stopped') return '暂时无法连接应用，请在应用管理中查看运行状态。'
    return '已关闭，Agent 无法使用这项权限。'
  }
  if (entry.grantSource === 'bundled_default') {
    if (entry.interfaceId === 'longe.resource.read@1') {
      return '默认允许读取。云端模型会跳过标为「仅本机」的内容。'
    }
    if (entry.interfaceId === 'longe.calendar.reminder@1') {
      return '随附应用默认开放 · Agent 只能提交待确认提醒，不会直接改日程'
    }
    if (entry.interfaceId === 'ai.longe.skills.library@1') {
      return '随附应用默认开放 · Agent 可读取已安装的语义技能'
    }
    return '随附应用默认开放 · 每次写入均生成差异卡待你确认'
  }
  if (entry.grantSource === 'per_session') {
    return entry.isBundled
      ? '需在会话中点「授权外部资料」，选择这次允许读取的内容。'
      : '第三方应用仅支持按会话单次授权，不提供默认读取'
  }
  return '已在应用管理中接线。'
}

function headlineFor(entry) {
  const verb = entry.effectiveEnabled ? '可' : '不可'
  return `${entry.agentName} ${verb}${entry.capabilityLabel} ${appLabel(entry)}`
}

function unusedMetric(entry) {
  if (!entry.effectiveEnabled) return { text: unavailableLabel(entry), cls: 'is-off' }
  if (entry.supportsContainers && entry.containerCount > 0) {
    const unusedOpen = entry.containers.filter(c => !c.blocked && c.usedCount === 0).length
    if (entry.usedCount > 0 && unusedOpen === 0) return { text: '✓', cls: 'is-used' }
    if (unusedOpen > 0) return { text: String(unusedOpen), cls: entry.usedCount > 0 ? 'is-used' : 'is-warn' }
  }
  if (entry.usedCount > 0) return { text: '✓', cls: 'is-used' }
  return { text: '未用', cls: 'is-warn' }
}

// Gently curved vertical track math matching the four parallel arcs in the reference UI.
function arcX(baseX, y, yTop, yBot, bow) {
  const t = Math.max(0, Math.min(1, (y - yTop) / Math.max(1, yBot - yTop)))
  return baseX - bow * 4 * t * (1 - t)
}

function trackBandPath(baseX, y0, y1, halfW, yTop, yBot, bow) {
  const steps = 10
  const left = []
  const right = []
  for (let i = 0; i <= steps; i++) {
    const y = y0 + ((y1 - y0) * i) / steps
    const x = arcX(baseX, y, yTop, yBot, bow)
    left.push(`${(x - halfW).toFixed(1)},${y.toFixed(1)}`)
    right.push(`${(x + halfW).toFixed(1)},${y.toFixed(1)}`)
  }
  return `M${left[0]} L${left.slice(1).join(' L')} L${right.reverse().join(' L')} Z`
}

function ribbonSegmentPath(x1, y1a, y1b, x2, y2a, y2b) {
  const dx = (x2 - x1) * 0.46
  const c1x = (x1 + dx).toFixed(1)
  const c2x = (x2 - dx).toFixed(1)
  return (
    `M${x1.toFixed(1)},${y1a.toFixed(1)} ` +
    `C${c1x},${y1a.toFixed(1)} ${c2x},${y2a.toFixed(1)} ${x2.toFixed(1)},${y2a.toFixed(1)} ` +
    `L${x2.toFixed(1)},${y2b.toFixed(1)} ` +
    `C${c2x},${y2b.toFixed(1)} ${c1x},${y1b.toFixed(1)} ${x1.toFixed(1)},${y1b.toFixed(1)} Z`
  )
}

function ribbonTopCurve(x1, y1, x2, y2) {
  const dx = (x2 - x1) * 0.46
  return `M${x1.toFixed(1)},${y1.toFixed(1)} C${(x1 + dx).toFixed(1)},${y1.toFixed(1)} ${(x2 - dx).toFixed(1)},${y2.toFixed(1)} ${x2.toFixed(1)},${y2.toFixed(1)}`
}

function layoutColumn(items, yTop, yBot, gap) {
  if (!items.length) return []
  const totalGap = gap * Math.max(0, items.length - 1)
  const avail = Math.max(60, yBot - yTop - totalGap)
  const minH = Math.min(34, avail / Math.max(1, items.length))
  const totalW = items.reduce((s, it) => s + Math.max(1, it.weight || 1), 0)
  const rawHeights = items.map(it => Math.max(minH, (avail * Math.max(1, it.weight || 1)) / totalW))
  const sumRaw = rawHeights.reduce((s, h) => s + h, 0)
  const scale = sumRaw > avail ? avail / sumRaw : 1
  let cur = yTop
  return items.map((it, idx) => {
    const h = rawHeights[idx] * scale
    const y0 = cur
    const y1 = cur + h
    cur = y1 + gap
    return { ...it, y0, y1, ym: (y0 + y1) / 2, h }
  })
}

export function mountAgentAccess({
  container,
  getSnapshot,
  setMode,
  setContainer,
  turnOffUnused,
  onChanged,
  openApps
}) {
  let destroyed = false
  let days = 30
  let snapshot = null
  let selectedId = null
  let selectedIsolatedAgent = null
  let hoveredId = null
  let busy = false
  let refreshing = false
  let notice = ''
  let noticeError = false
  let epoch = 0

  const root = node('div', null, 'aaRoot')
  root.id = 'agentAccessPanel'
  container.replaceChildren(root)

  function currentEntry() {
    if (!snapshot?.entries?.length) return null
    return snapshot.entries.find(e => e.id === selectedId) || snapshot.entries[0]
  }

  function ensureSelection(snap) {
    if (!snap?.entries?.length) {
      selectedId = null
      return
    }
    if (selectedId && snap.entries.some(e => e.id === selectedId)) return
    selectedId = snap.entries[0].id
  }

  async function load(nextDays = days, { keepNotice = false, silent = false } = {}) {
    if (silent && (busy || refreshing)) return
    if (silent) refreshing = true
    const previous = snapshot
    const myEpoch = ++epoch
    if (!keepNotice) {
      notice = ''
      noticeError = false
    }
    if (!silent) {
      busy = true
      render()
    }
    try {
      const data = await getSnapshot(nextDays)
      if (destroyed || myEpoch !== epoch) return
      if (silent && JSON.stringify(snapshot) === JSON.stringify(data)) return
      days = data.days
      snapshot = data
      ensureSelection(data)
    } catch (err) {
      if (destroyed || myEpoch !== epoch) return
      if (!silent) {
        notice = err?.detail || err?.message || '无法加载 Agent 权限状态，请稍后重试。'
        noticeError = true
      }
    } finally {
      if (silent) refreshing = false
      if (!destroyed && myEpoch === epoch) {
        if (!silent) busy = false
        if (!silent || snapshot !== previous) render()
      }
    }
  }

  async function mutate(work, okNotice = '') {
    if (busy || destroyed) return
    const myEpoch = ++epoch
    busy = true
    notice = ''
    noticeError = false
    render()
    try {
      const data = await work()
      // The panel may have closed while the host was writing. Editors still need the change.
      onChanged?.()
      if (destroyed || myEpoch !== epoch) return
      snapshot = data
      ensureSelection(data)
      if (okNotice) {
        notice = okNotice
        noticeError = false
      }
    } catch (err) {
      if (destroyed || myEpoch !== epoch) return
      const code = err?.code || ''
      notice = code === 'STORAGE_PAUSED'
        ? '本机磁盘空间不足，已暂停新的写入；释放空间后重试。'
        : code === 'DENIED'
          ? '第三方应用不允许开启默认读取，请保留按会话单次授权或关闭。'
          : (err?.detail || err?.message || '更新权限失败，请稍后重试。')
      noticeError = true
    } finally {
      if (!destroyed && myEpoch === epoch) {
        busy = false
        render()
      }
    }
  }

  function buildFlowSvg(snap, focusEntry) {
    const W = 540
    const H = 520
    const yTop = 44
    const yBot = 498
    const bow = 20
    const halfW = 7.5
    const cols = [
      { id: 'source', title: '授权方式', x: 46 },
      { id: 'agent', title: 'Agent', x: 174 },
      { id: 'app', title: '应用', x: 320 },
      { id: 'cap', title: '能做', x: 444 }
    ]

    const entries = snap.entries || []
    const enabledEntries = entries.filter(e => e.effectiveEnabled)
    const activeEntry = !selectedIsolatedAgent ? (entries.find(e => e.id === hoveredId) || focusEntry) : null

    // Build column node lists
    const sourceKeys = SOURCE_META.filter(s =>
      entries.some(e => e.grantSource === s.id) || (s.id === 'bundled_default')
    )
    const sourceNodes = layoutColumn(
      sourceKeys.map(s => ({
        ...s,
        weight: Math.max(1, entries.filter(e => e.grantSource === s.id).length)
      })),
      yTop, yBot, 10
    )

    const agents = snap.agents?.length
      ? snap.agents
      : [{ id: 'longe', name: 'Longe Agent', canAccessApps: true }, { id: 'liupei', name: '六辔 Agent', canAccessApps: false }]
    const agentNodes = layoutColumn(
      agents.map(a => ({
        id: a.id,
        label: a.name,
        isolated: !a.canAccessApps,
        weight: a.canAccessApps ? Math.max(2, enabledEntries.length) : 1.15
      })),
      yTop, yBot, 14
    )

    const appMap = new Map()
    for (const e of entries) {
      if (!appMap.has(e.appKey)) {
        appMap.set(e.appKey, { id: e.appKey, packageId: e.packageId, label: appLabel(e), weight: 0 })
      }
      appMap.get(e.appKey).weight += Math.max(1, e.containerCount > 0 ? Math.min(3, 1 + e.containerCount * 0.25) : 1)
    }
    const appNodes = layoutColumn([...appMap.values()], yTop, yBot, 10)

    const capKeys = CAP_META.filter(c => entries.some(e => e.capabilityKind === c.id))
    const capNodes = layoutColumn(
      capKeys.map(c => ({
        ...c,
        weight: Math.max(1, entries.filter(e => e.capabilityKind === c.id).length)
      })),
      yTop, yBot, 10
    )

    const nodeLookup = {
      source: Object.fromEntries(sourceNodes.map(n => [n.id, n])),
      agent: Object.fromEntries(agentNodes.map(n => [n.id, n])),
      app: Object.fromEntries(appNodes.map(n => [n.id, n])),
      cap: Object.fromEntries(capNodes.map(n => [n.id, n]))
    }

    // Allocate ribbon slots within each node so ribbons stack neatly without collapsing on one line
    function allocateSlots(list, keyFn, nodesMap) {
      const buckets = new Map()
      for (const e of list) {
        const k = keyFn(e)
        if (!buckets.has(k)) buckets.set(k, [])
        buckets.get(k).push(e)
      }
      const slots = new Map()
      for (const [k, items] of buckets) {
        const n = nodesMap[k]
        if (!n) continue
        const pad = Math.min(6, n.h * 0.14)
        const usable = Math.max(8, n.h - pad * 2)
        const band = Math.max(6, Math.min(18, usable / Math.max(1, items.length)))
        const total = band * items.length
        let cur = n.ym - total / 2
        for (const it of items) {
          slots.set(it.id, { y0: cur, y1: cur + band, ym: cur + band / 2 })
          cur += band
        }
      }
      return slots
    }

    const sSlots = allocateSlots(enabledEntries, e => e.grantSource, nodeLookup.source)
    const aSlots = allocateSlots(enabledEntries, e => e.agentId, nodeLookup.agent)
    const pSlots = allocateSlots(enabledEntries, e => e.appKey, nodeLookup.app)
    const cSlots = allocateSlots(enabledEntries, e => e.capabilityKind, nodeLookup.cap)

    const svg = svgEl('svg', {
      class: 'aaSvg drawing',
      viewBox: `0 0 ${W} ${H}`,
      preserveAspectRatio: 'xMidYMid meet',
      role: 'group',
      'aria-label': 'Agent 权限流向图'
    })

    // Gradients for the active capability kind
    const defs = svgEl('defs')
    for (const kind of ['read', 'write', 'remind', 'skills']) {
      const grad = svgEl('linearGradient', {
        id: `aaGrad-${kind}`,
        gradientUnits: 'userSpaceOnUse',
        x1: cols[0].x,
        y1: 0,
        x2: cols[3].x,
        y2: 0
      })
      grad.append(
        svgEl('stop', { offset: '0%', 'stop-color': `var(--aa-${kind}-0)` }),
        svgEl('stop', { offset: '36%', 'stop-color': `var(--aa-${kind}-1)` }),
        svgEl('stop', { offset: '70%', 'stop-color': `var(--aa-${kind}-2)` }),
        svgEl('stop', { offset: '100%', 'stop-color': `var(--aa-${kind}-3)` })
      )
      defs.append(grad)
    }
    svg.append(defs)

    // Column headings
    for (const col of cols) {
      const tx = svgEl('text', {
        x: col.x - 4,
        y: 26,
        'text-anchor': 'middle',
        class: 'aaColTitle'
      })
      tx.textContent = col.title
      svg.append(tx)
    }

    // Layer 1: Background curved track segments for all 4 columns
    const allCols = [
      { col: cols[0], nodes: sourceNodes, colKind: 'source' },
      { col: cols[1], nodes: agentNodes, colKind: 'agent' },
      { col: cols[2], nodes: appNodes, colKind: 'app' },
      { col: cols[3], nodes: capNodes, colKind: 'cap' }
    ]

    const trackLayer = svgEl('g')
    for (const { col, nodes, colKind } of allCols) {
      for (const n of nodes) {
        const isActiveNode = activeEntry && (
          (colKind === 'source' && activeEntry.grantSource === n.id) ||
          (colKind === 'agent' && activeEntry.agentId === n.id) ||
          (colKind === 'app' && activeEntry.appKey === n.id) ||
          (colKind === 'cap' && activeEntry.capabilityKind === n.id)
        )
        const isIsoActive = colKind === 'agent' && selectedIsolatedAgent && selectedIsolatedAgent.id === n.id
        const seg = svgEl('path', {
          d: trackBandPath(col.x, n.y0, n.y1, halfW, yTop, yBot, bow),
          class: (isActiveNode && activeEntry.effectiveEnabled)
            ? 'aaTrackActive aaTrackHit'
            : (isIsoActive ? 'aaTrackActive is-iso aaTrackHit' : 'aaTrackIdle aaTrackHit')
        })
        if (isActiveNode && activeEntry.effectiveEnabled) {
          const idx = cols.findIndex(c => c.id === colKind)
          seg.style.fill = `var(--aa-${activeEntry.capabilityKind}-${idx})`
        }
        seg.onclick = () => selectByNode(colKind, n.id)
        trackLayer.append(seg)
      }
    }
    svg.append(trackLayer)

    // Layer 2: Idle ribbons for all enabled entries
    const ribbonLayer = svgEl('g')
    function drawEntryRibbon(entry, active) {
      const s = sSlots.get(entry.id)
      const a = aSlots.get(entry.id)
      const p = pSlots.get(entry.id)
      const c = cSlots.get(entry.id)
      if (!s || !a || !p || !c) return
      const pts = [
        { xL: arcX(cols[0].x, s.ym, yTop, yBot, bow) - halfW, xR: arcX(cols[0].x, s.ym, yTop, yBot, bow) + halfW, y0: s.y0, y1: s.y1 },
        { xL: arcX(cols[1].x, a.ym, yTop, yBot, bow) - halfW, xR: arcX(cols[1].x, a.ym, yTop, yBot, bow) + halfW, y0: a.y0, y1: a.y1 },
        { xL: arcX(cols[2].x, p.ym, yTop, yBot, bow) - halfW, xR: arcX(cols[2].x, p.ym, yTop, yBot, bow) + halfW, y0: p.y0, y1: p.y1 },
        { xL: arcX(cols[3].x, c.ym, yTop, yBot, bow) - halfW, xR: arcX(cols[3].x, c.ym, yTop, yBot, bow) + halfW, y0: c.y0, y1: c.y1 }
      ]
      const g = svgEl('g', {
        class: 'aaRibbon',
        'data-entry-id': entry.id
      })
      const segs = [
        [pts[0].xR, pts[0].y0, pts[0].y1, pts[1].xL, pts[1].y0, pts[1].y1],
        [pts[1].xR, pts[1].y0, pts[1].y1, pts[2].xL, pts[2].y0, pts[2].y1],
        [pts[2].xR, pts[2].y0, pts[2].y1, pts[3].xL, pts[3].y0, pts[3].y1]
      ]
      const kind = entry.capabilityKind in { read: 1, write: 1, remind: 1, skills: 1 } ? entry.capabilityKind : 'read'
      if (active) {
        // Continuous bridge segments across each of the 4 curved column tracks so the highlighted ribbon never breaks
        for (let ci = 0; ci < 4; ci++) {
          const bridge = svgEl('path', {
            d: trackBandPath(cols[ci].x, pts[ci].y0, pts[ci].y1, halfW, yTop, yBot, bow),
            class: 'aaRibbonActive'
          })
          bridge.style.fill = `url(#aaGrad-${kind})`
          g.append(bridge)
        }
      }
      for (const seg of segs) {
        const path = svgEl('path', {
          d: ribbonSegmentPath(...seg),
          class: active ? 'aaRibbonActive' : 'aaRibbonIdle'
        })
        if (active) path.style.fill = `url(#aaGrad-${kind})`
        g.append(path)
      }
      if (active) {
        // Crisp highlight contour along the upper edge across all 3 spans + track bridges
        for (let ci = 0; ci < 4; ci++) {
          const bx = arcX(cols[ci].x, pts[ci].y0, yTop, yBot, bow)
          g.append(svgEl('path', {
            d: `M${(bx - halfW).toFixed(1)},${pts[ci].y0.toFixed(1)} L${(bx + halfW).toFixed(1)},${pts[ci].y0.toFixed(1)}`,
            class: 'aaRibbonEdge',
            stroke: `url(#aaGrad-${kind})`
          }))
        }
        for (const [x1, y1, , x2, y2] of segs) {
          g.append(svgEl('path', {
            d: ribbonTopCurve(x1, y1, x2, y2),
            class: 'aaRibbonEdge',
            stroke: `url(#aaGrad-${kind})`
          }))
        }
      }
      g.onclick = () => {
        selectedIsolatedAgent = null
        selectedId = entry.id
        render()
      }
      g.onmouseenter = () => {
        if (hoveredId !== entry.id) {
          hoveredId = entry.id
          renderGraphOnly()
        }
      }
      g.onmouseleave = () => {
        if (hoveredId === entry.id) {
          hoveredId = null
          renderGraphOnly()
        }
      }
      ribbonLayer.append(g)
    }

    for (const e of enabledEntries) {
      if (!activeEntry || e.id !== activeEntry.id) drawEntryRibbon(e, false)
    }
    if (activeEntry) {
      if (activeEntry.effectiveEnabled) {
        drawEntryRibbon(activeEntry, true)
      } else {
        // Selected entry is turned off: draw subtle dashed line so user sees the disconnected path
        const n0 = nodeLookup.source[activeEntry.grantSource]
        const n1 = nodeLookup.agent[activeEntry.agentId]
        const n2 = nodeLookup.app[activeEntry.appKey]
        const n3 = nodeLookup.cap[activeEntry.capabilityKind]
        if (n0 && n1 && n2 && n3) {
          const pairs = [
            [arcX(cols[0].x, n0.ym, yTop, yBot, bow) + halfW, n0.ym, arcX(cols[1].x, n1.ym, yTop, yBot, bow) - halfW, n1.ym],
            [arcX(cols[1].x, n1.ym, yTop, yBot, bow) + halfW, n1.ym, arcX(cols[2].x, n2.ym, yTop, yBot, bow) - halfW, n2.ym],
            [arcX(cols[2].x, n2.ym, yTop, yBot, bow) + halfW, n2.ym, arcX(cols[3].x, n3.ym, yTop, yBot, bow) - halfW, n3.ym]
          ]
          for (const p of pairs) {
            ribbonLayer.append(svgEl('path', { d: ribbonTopCurve(...p), class: 'aaRibbonOff' }))
          }
        }
      }
    }
    svg.append(ribbonLayer)

    // Layer 3: Interactive floating node label pills
    const labelLayer = svgEl('g')
    for (const { col, nodes, colKind } of allCols) {
      for (const n of nodes) {
        const isActiveNode = activeEntry && (
          (colKind === 'source' && activeEntry.grantSource === n.id) ||
          (colKind === 'agent' && activeEntry.agentId === n.id) ||
          (colKind === 'app' && activeEntry.appKey === n.id) ||
          (colKind === 'cap' && activeEntry.capabilityKind === n.id)
        )
        const isIsoActive = colKind === 'agent' && selectedIsolatedAgent && selectedIsolatedAgent.id === n.id
        const cx = arcX(col.x, n.ym, yTop, yBot, bow)
        const displayLabel = n.label.length > 12 ? n.label.slice(0, 11) + '…' : n.label
        const textLen = [...displayLabel].reduce((w, ch) => w + (ch.charCodeAt(0) > 127 ? 12 : 7.2), 0)
        const hasDot = colKind === 'app' || colKind === 'cap'
        const chipW = Math.min(116, Math.max(54, textLen + (hasDot ? 28 : 20)))
        const chipH = 26
        const chipX = colKind === 'cap' ? Math.min(W - chipW - 2, cx + halfW + 7) : cx + halfW + 7
        const chipY = n.ym - chipH / 2

        const g = svgEl('g', {
          class: 'aaNodeChip' + (isActiveNode || isIsoActive ? ' is-active' : ' is-muted') + (n.isolated ? ' is-isolated' : ''),
          role: 'button',
          tabindex: '0',
          'data-node': colKind + '-' + n.id,
          'aria-label': `${col.title}：${n.label}`
        })
        g.append(svgEl('rect', {
          x: chipX.toFixed(1),
          y: chipY.toFixed(1),
          width: chipW.toFixed(1),
          height: chipH,
          rx: 8,
          class: 'aaChipBg'
        }))
        if (hasDot) {
          const dotColor = colKind === 'cap'
            ? `var(--aa-${n.id in { read: 1, write: 1, remind: 1, skills: 1 } ? n.id : 'read'}-3)`
            : `var(--glyph-${appTone(n.packageId || n.id)}-fg)`
          g.append(svgEl('circle', {
            cx: (chipX + 11).toFixed(1),
            cy: n.ym.toFixed(1),
            r: '3.5',
            fill: dotColor,
            class: 'aaChipDot'
          }))
        }
        const labelEl = svgEl('text', {
          x: (chipX + (hasDot ? 19 : 10)).toFixed(1),
          y: n.ym.toFixed(1),
          class: 'aaChipText'
        })
        labelEl.textContent = displayLabel
        g.append(labelEl)
        const activate = () => selectByNode(colKind, n.id)
        g.onclick = activate
        g.onkeydown = e => {
          if (e.key === 'Enter' || e.key === ' ') {
            e.preventDefault()
            activate()
          }
        }
        labelLayer.append(g)
      }
    }
    svg.append(labelLayer)

    return svg
  }

  function selectByNode(colKind, nodeId) {
    if (!snapshot) return
    if (colKind === 'agent') {
      const ag = snapshot.agents?.find(a => a.id === nodeId)
      if (ag && !ag.canAccessApps) {
        selectedIsolatedAgent = ag
        render()
        return
      }
      selectedIsolatedAgent = null
      render()
      return
    }
    selectedIsolatedAgent = null
    const matches = (snapshot.entries || []).filter(e =>
      (colKind === 'source' && e.grantSource === nodeId) ||
      (colKind === 'app' && e.appKey === nodeId) ||
      (colKind === 'cap' && e.capabilityKind === nodeId)
    )
    if (!matches.length) return
    const curIdx = matches.findIndex(e => e.id === selectedId)
    selectedId = matches[(curIdx + 1) % matches.length].id
    render()
  }

  let graphStageEl = null
  function renderGraphOnly() {
    if (!graphStageEl || !snapshot) return
    graphStageEl.replaceChildren(buildFlowSvg(snapshot, currentEntry()))
  }

  function renderInspector(snap, entry) {
    const col = node('aside', null, 'aaDetailCol')
    col.setAttribute('aria-label', '权限详情与调整')

    if (selectedIsolatedAgent) {
      const head = node('div', null, 'aaDetailHead')
      const title = node('div', null, 'aaDetailTitle')
      title.append(
        node('h3', `${selectedIsolatedAgent.name} · 严格隔离`),
        node('p', selectedIsolatedAgent.summary, 'aaDetailSub')
      )
      const kpis = node('div', null, 'aaKpiGrid')
      const k1 = node('div', null, 'aaKpi')
      k1.append(node('span', '0', 'aaKpiValue'), node('span', '默认可访问应用', 'aaKpiLabel'))
      const k2 = node('div', null, 'aaKpi')
      k2.append(node('span', '隔离', 'aaKpiValue'), node('span', '执行模式', 'aaKpiLabel'))
      kpis.append(k1, k2)
      head.append(title, kpis)

      const box = node('div', null, 'aaInfoBox')
      box.append(
        node('strong', '为什么六辔 Agent 没有连线？'),
        node('p', '六辔 Agent 是独立可选执行者，不接收随附应用的默认读取或写入权限，也不能代你修改文件或提交提醒。'),
        node('p', '只有用户在会话中显式交给它的材料与只读探针会进入六辔流程。')
      )
      const foot = node('div', null, 'aaColFoot')
      const backBtn = node('button', '查看 Longe Agent 权限', 'secondary')
      backBtn.type = 'button'
      backBtn.onclick = () => {
        selectedIsolatedAgent = null
        render()
      }
      foot.append(backBtn)
      col.append(head, box, foot)
      return col
    }

    if (!entry) return col

    const head = node('div', null, 'aaDetailHead')
    const title = node('div', null, 'aaDetailTitle')
    title.append(
      node('h3', headlineFor(entry)),
      node('p', describeSource(entry), 'aaDetailSub')
    )

    const kpis = node('div', null, 'aaKpiGrid')
    const k1 = node('div', null, 'aaKpi')
    const k1Val = entry.supportsContainers
      ? String(entry.effectiveEnabled ? entry.allowedContainerCount : 0)
      : (entry.effectiveEnabled ? '已开' : unavailableLabel(entry))
    const k1Lab = entry.supportsContainers ? '可访问项' : '当前状态'
    k1.append(node('span', k1Val, 'aaKpiValue'), node('span', k1Lab, 'aaKpiLabel'))

    const k2 = node('div', null, 'aaKpi')
    k2.append(node('span', String(entry.usedCount), 'aaKpiValue'), node('span', `近 ${snap.days} 天使用`, 'aaKpiLabel'))
    kpis.append(k1, k2)

    // Live mode selector
    const modeBlock = node('div', null, 'aaModeBlock')
    const modeSeg = node('div', null, 'aaModeSeg')
    modeSeg.setAttribute('role', 'group')
    modeSeg.setAttribute('aria-label', `${entry.appName} ${entry.capabilityLabel} 权限模式`)

    const modeOptions = entry.supportsModeChoice
      ? [
          { value: 'default', label: '默认开放' },
          { value: 'manual', label: '仅单次' },
          { value: 'off', label: '关闭', danger: true }
        ]
      : entry.interfaceId === 'longe.resource.read@1'
        ? [
            { value: 'manual', label: '仅单次' },
            { value: 'off', label: '关闭', danger: true }
          ]
        : [
            { value: 'on', label: '允许' },
            { value: 'off', label: '关闭', danger: true }
          ]

    for (const opt of modeOptions) {
      const btn = node('button', opt.label, opt.danger ? 'is-danger' : '')
      btn.type = 'button'
      const active = entry.mode === opt.value
      btn.setAttribute('aria-pressed', String(active))
      btn.disabled = busy || entry.appState !== 'active' ||
        (opt.value !== 'off' && ['reconfirm', 'stopped'].includes(entry.wiringStatus))
      btn.dataset.aaMode = opt.value
      btn.onclick = () => {
        if (active || busy) return
        mutate(() => setMode({ appKey: entry.appKey, packageId: entry.packageId, interfaceId: entry.interfaceId, mode: opt.value, days }))
      }
      modeSeg.append(btn)
    }
    modeBlock.append(modeSeg)

    if (entry.appState !== 'active') {
      modeBlock.append(node('span', '该应用当前已停用，请先在「应用管理」启用后再调整权限。', 'aaModeNote'))
    } else if (entry.interfaceId === 'longe.resource.read@1' && !entry.isBundled) {
      modeBlock.append(node('span', '第三方应用受单次授权保护，不可设为默认开放。', 'aaModeNote'))
    } else if (entry.localOnlyContainerCount > 0) {
      modeBlock.append(node('span', `其中 ${entry.localOnlyContainerCount} 项标为「仅本机」，云端模型会自动跳过。`, 'aaModeNote'))
    }

    head.append(title, kpis, modeBlock)
    col.append(head)

    // Container list or capability explanation
    const bodyWrap = node('div', null, 'aaContainerWrap')
    if (entry.supportsContainers) {
      const cHead = node('div', null, 'aaContainerHead')
      cHead.append(node('span', entry.appName), node('span', '权限与最近使用'))
      bodyWrap.append(cHead)

      const list = node('div', null, 'aaContainerList')
      if (!entry.containers.length) {
        const emptyBox = node('div', null, 'aaInfoBox')
        emptyBox.append(
          node('strong', '暂无可显示的内容'),
          node('p', entry.effectiveEnabled
            ? '新建白板、笔记或日志后会自动出现在这里，你可以逐项设置「云端可读」「仅本机」或「关闭」。'
            : '重新开启权限后即可在此查看并逐项控制容器访问。')
        )
        list.append(emptyBox)
      } else {
        for (const c of entry.containers) {
          const r = node('div', null, 'aaContainerRow' + (c.blocked ? ' is-off' : ''))
          r.dataset.containerId = c.id

          const info = node('div', null, 'aaContainerInfo')
          const nameEl = node('span', c.name, 'aaContainerName')
          nameEl.title = `${c.name}（${c.id}）`
          const metaParts = [`${c.itemCount} 项`, formatRelative(c.lastUsedAt)]
          info.append(nameEl, node('span', metaParts.join(' · '), 'aaContainerMeta'))

          const mini = node('div', null, 'aaMiniSeg')
          mini.setAttribute('role', 'group')
          mini.setAttribute('aria-label', `${c.name} 访问级别`)
          const currentAccess = c.blocked ? 'off' : (c.sensitivity === 'secret' ? 'secret' : 'public')
          const choices = c.supportsSensitivity
            ? [
                { value: 'public', label: '云端', title: '云端与本机模型均可只读', cls: '' },
                { value: 'secret', label: '本机', title: '仅本机模型可读，云端模型跳过', cls: 'is-secret' },
                { value: 'off', label: '关', title: '禁止 Agent 读取此项', cls: 'is-off' }
              ]
            : [
                { value: 'public', label: '允许', title: '按原密级允许 Agent 读取', cls: '' },
                { value: 'off', label: '关', title: '禁止 Agent 读取此项', cls: 'is-off' }
              ]

          for (const ch of choices) {
            const b = node('button', ch.label, ch.cls)
            b.type = 'button'
            b.title = ch.title
            const isNow = currentAccess === ch.value || (!c.supportsSensitivity && ch.value === 'public' && !c.blocked)
            b.setAttribute('aria-pressed', String(isNow))
            b.disabled = busy || !entry.effectiveEnabled
            b.dataset.aaAccess = ch.value
            b.onclick = () => {
              if (isNow || busy) return
              mutate(() => setContainer({ appKey: entry.appKey, packageId: entry.packageId, containerId: c.id, access: ch.value, days }))
            }
            mini.append(b)
          }
          r.append(info, mini)
          list.append(r)
        }
      }
      bodyWrap.append(list)
    } else {
      const box = node('div', null, 'aaInfoBox')
      if (entry.interfaceId === 'longe.resource.write@1') {
        box.append(
          node('strong', '写入保护机制'),
          node('p', '读取权限绝不会自动赋予写入权限。开启此接线后，仍需在具体会话中单独授权目标容器；每次修改只生成待决差异卡，经你点击接受后才落盘。')
        )
      } else if (entry.interfaceId === 'longe.calendar.reminder@1') {
        box.append(
          node('strong', '提醒提议机制'),
          node('p', 'Agent 可向日历提交新的日程提醒提议，每条提议都会先进入待确认收件箱，由你在日历或会话中确认后才生效。')
        )
      } else if (entry.interfaceId === 'ai.longe.skills.library@1') {
        box.append(
          node('strong', '技能库只读机制'),
          node('p', '开启后工作台可列出并调用你装在技能库里的只读语义技能；关闭接线后不会再读取技能库内容。')
        )
      } else {
        box.append(
          node('strong', '接线信息'),
          node('p', `接口：${entry.interfaceId} · 状态：${entry.wiringStatus}`)
        )
      }
      bodyWrap.append(box)
    }
    col.append(bodyWrap)

    // Bottom quick button
    const foot = node('div', null, 'aaColFoot')
    const unusedContainers = entry.effectiveEnabled && entry.supportsContainers
      ? entry.containers.filter(c => !c.blocked && c.usedCount === 0).length
      : 0

    let footBtn
    if (!entry.effectiveEnabled && (entry.appState !== 'active' || ['stopped', 'reconfirm'].includes(entry.wiringStatus))) {
      footBtn = node('button', '前往应用管理', 'secondary')
      footBtn.onclick = openApps
    } else if (!entry.effectiveEnabled) {
      const restoreMode = entry.supportsModeChoice ? 'default' : (entry.interfaceId === 'longe.resource.read@1' ? 'manual' : 'on')
      footBtn = node('button', '重新开启此权限', 'primary')
      footBtn.disabled = busy || entry.appState !== 'active'
      footBtn.onclick = () => mutate(
        () => setMode({ appKey: entry.appKey, packageId: entry.packageId, interfaceId: entry.interfaceId, mode: restoreMode, days }),
        `已重新开启「${entry.appName} · ${entry.capabilityLabel}」。`
      )
    } else if (unusedContainers > 0) {
      footBtn = node('button', `关闭本应用未用项（${unusedContainers}）`, 'secondary')
      footBtn.disabled = busy
      footBtn.onclick = () => mutate(
        () => turnOffUnused({ days, appKey: entry.appKey, packageId: entry.packageId, interfaceId: entry.interfaceId }),
        `已按近 ${days} 天的使用记录更新「${entry.appName}」的读取权限。`
      )
    } else {
      footBtn = node('button', '关闭此权限', 'secondary')
      footBtn.disabled = busy
      footBtn.onclick = () => mutate(
        () => setMode({ appKey: entry.appKey, packageId: entry.packageId, interfaceId: entry.interfaceId, mode: 'off', days }),
        `已关闭「${entry.appName} · ${entry.capabilityLabel}」。`
      )
    }
    footBtn.type = 'button'
    foot.append(footBtn)
    col.append(foot)

    return col
  }

  // Keep tab position through host refreshes, including a disabled control during a mutation.
  let pendingFocus = null
  function focusKey(el) {
    const d = el.dataset
    if (d.aaAccess) return 'access-' + el.closest('.aaContainerRow').dataset.containerId + '-' + d.aaAccess
    return d.entryId || d.aaMode || d.aaDays || d.node || el.id || el.getAttribute('aria-label') || el.textContent
  }

  function render() {
    if (destroyed) return
    const active = document.activeElement
    const owned = root.contains(active)
    const key = owned ? focusKey(active) : (active === document.body ? pendingFocus : null)
    const scroll = ['.aaCard', '.aaListScroll', '.aaContainerList'].map(selector => [selector, root.querySelector(selector)?.scrollTop])
    renderCard()
    root.setAttribute('aria-busy', String(busy))
    for (const [selector, top] of scroll) {
      const el = root.querySelector(selector)
      if (el && top) el.scrollTop = top
    }
    pendingFocus = busy ? key : null
    if (!busy && key) {
      const target = [...root.querySelectorAll('button, .aaNodeChip')].find(el => focusKey(el) === key)
      if (target && !target.disabled) target.focus({ preventScroll: true })
      else root.querySelector('.aaRow.is-selected')?.focus({ preventScroll: true })
    }
  }

  function renderCard() {
    const card = node('div', null, 'aaCard')

    // Header
    const header = node('header', null, 'aaHeader')
    const left = node('div', null, 'aaHeaderLeft')
    const titleRow = node('div', null, 'aaTitleRow')
    titleRow.append(node('h2', 'Agent 权限'))
    if (snapshot) {
      const pillText = snapshot.allowedCount === 0 ? '暂无已启用权限' : snapshot.unusedCount > 0 ? `${snapshot.unusedCount} 项未用` : '均已使用'
      const pill = node('span', pillText, 'aaUnusedPill' + (snapshot.unusedCount === 0 ? ' is-clean' : ''))
      titleRow.append(pill)
    }
    left.append(titleRow)

    const stats = node('div', null, 'aaStatsRow')
    if (snapshot) {
      const addStat = (num, text) => {
        const s = node('span', null, 'aaStatItem')
        s.append(node('strong', String(num)), node('span', text))
        stats.append(s)
      }
      addStat(snapshot.allowedCount, '项允许')
      addStat(snapshot.usedCount, `次使用（近 ${snapshot.days} 天）`)
      const unavailable = snapshot.entries.filter(e => !e.effectiveEnabled && unavailableLabel(e) !== '已关').length
      addStat(snapshot.turnedOffCount - unavailable, '项已关')
      if (unavailable) addStat(unavailable, '项不可用')
    } else {
      stats.append(node('span', busy ? '正在读取各应用权限与使用记录…' : '暂无权限数据'))
    }
    left.append(stats)

    const right = node('div', null, 'aaHeaderRight')
    const seg = node('div', null, 'aaWindowSeg')
    seg.setAttribute('role', 'group')
    seg.setAttribute('aria-label', '统计时间窗口')
    for (const d of [7, 30, 90]) {
      const b = node('button', `${d} 天`)
      b.type = 'button'
      b.dataset.aaDays = String(d)
      b.setAttribute('aria-pressed', String(days === d))
      b.disabled = busy
      b.onclick = () => {
        if (days === d || busy) return
        load(d, { keepNotice: false })
      }
      seg.append(b)
    }
    const refreshBtn = node('button', null, 'secondary aaRefreshBtn')
    refreshBtn.type = 'button'
    refreshBtn.title = '刷新权限与容器清单'
    refreshBtn.setAttribute('aria-label', '刷新')
    refreshBtn.disabled = busy
    const refSvg = svgEl('svg', { 'aria-hidden': 'true' })
    refSvg.append(svgEl('use', { href: '#i-refresh' }))
    refreshBtn.append(refSvg)
    refreshBtn.onclick = () => load(days, { keepNotice: false })

    right.append(seg, refreshBtn)
    header.append(left, right)
    card.append(header)

    if (notice) {
      const banner = node('div', null, 'aaBanner' + (noticeError ? ' is-error' : ''))
      banner.setAttribute('role', noticeError ? 'alert' : 'status')
      banner.append(node('span', notice))
      const dismiss = node('button', '知道了', 'secondary')
      dismiss.type = 'button'
      dismiss.style.minHeight = '28px'
      dismiss.style.padding = '0 10px'
      dismiss.onclick = () => {
        notice = ''
        noticeError = false
        render()
      }
      banner.append(dismiss)
      card.append(banner)
    }

    if (!snapshot) {
      const empty = node('div', null, 'aaEmpty')
      empty.append(
        node('h3', busy ? '正在载入 Agent 权限视图…' : '未能读取权限数据'),
        node('p', busy ? '正在读取应用和使用记录。' : '请点击右上角刷新重试。')
      )
      card.append(empty)
      root.replaceChildren(card)
      return
    }

    if (!snapshot.entries?.length) {
      const empty = node('div', null, 'aaEmpty')
      empty.append(
        node('h3', '还没有可由 Agent 访问的应用'),
        node('p', '安装或启用随附应用（如思维白板、拾页笔记、日历、技能库）后，这里会展示每项权限的流向、使用记录与逐项开关。')
      )
      if (openApps) {
        const goApps = node('button', '前往应用管理', 'primary')
        goApps.type = 'button'
        goApps.onclick = openApps
        empty.append(goApps)
      }
      card.append(empty)
      root.replaceChildren(card)
      return
    }

    const focusEntry = currentEntry()
    const body = node('div', null, 'aaBody')

    // Column 1: Left capability list
    const listCol = node('section', null, 'aaListCol')
    listCol.setAttribute('aria-label', '应用权限列表')
    const listHead = node('div', null, 'aaColHead')
    listHead.append(node('span', '应用权限'), node('span', '未用 / 状态'))
    listCol.append(listHead)

    const listScroll = node('div', null, 'aaListScroll')
    for (const entry of snapshot.entries) {
      const isSelected = !selectedIsolatedAgent && focusEntry?.id === entry.id
      const btn = node('button', null, 'aaRow' + (isSelected ? ' is-selected' : '') + (!entry.effectiveEnabled ? ' is-off' : ''))
      btn.type = 'button'
      btn.dataset.entryId = entry.id
      btn.setAttribute('aria-current', isSelected ? 'true' : 'false')

      const glyphs = node('span', null, 'aaRowGlyphs')
      const dot = node('span', appGlyph(entry.packageId, entry.appName), 'aaAppDot')
      dot.dataset.tone = String(appTone(entry.packageId))
      glyphs.append(dot)

      const label = node('span', null, 'aaRowLabel')
      label.append(
        node('span', entry.capabilityLabel, 'aaRowCap'),
        node('span', '·', 'aaRowSep'),
        node('span', appLabel(entry))
      )

      const metric = unusedMetric(entry)
      const badge = node('span', metric.text, 'aaRowMetric ' + metric.cls)

      btn.append(glyphs, label, badge)
      btn.onclick = () => {
        selectedIsolatedAgent = null
        selectedId = entry.id
        render()
      }
      btn.onmouseenter = () => {
        if (!selectedIsolatedAgent && hoveredId !== entry.id) {
          hoveredId = entry.id
          renderGraphOnly()
        }
      }
      btn.onmouseleave = () => {
        if (hoveredId === entry.id) {
          hoveredId = null
          renderGraphOnly()
        }
      }
      listScroll.append(btn)
    }
    listCol.append(listScroll)

    const listFoot = node('div', null, 'aaColFoot')
    const turnOffAllBtn = node('button', '关闭全部未用', 'secondary')
    turnOffAllBtn.id = 'agentAccessTurnOffUnused'
    turnOffAllBtn.type = 'button'
    turnOffAllBtn.disabled = busy || snapshot.unusedCount === 0
    turnOffAllBtn.onclick = () => mutate(
      () => turnOffUnused({ days }),
      `已关闭近 ${days} 天内未使用的全部权限，需要时可随时重新开启。`
    )
    listFoot.append(turnOffAllBtn)
    listCol.append(listFoot)

    // Column 2: Center curved flow-ribbon graph
    const graphCol = node('section', null, 'aaGraphCol')
    graphCol.setAttribute('aria-label', '权限流向可视化')
    graphStageEl = node('div', null, 'aaGraphStage')
    graphStageEl.append(buildFlowSvg(snapshot, focusEntry))
    const legend = node('div', null, 'aaGraphLegend')
    const addLegend = (cls, text) => {
      const it = node('span', null, 'aaLegendItem')
      it.append(node('span', null, 'aaLegendSwatch ' + cls), node('span', text))
      legend.append(it)
    }
    addLegend('read', '只读')
    addLegend('write', '提议写入')
    addLegend('remind', '提议提醒')
    addLegend('skills', '技能')
    graphCol.append(graphStageEl, legend)

    // Column 3: Right inspector
    const detailCol = renderInspector(snapshot, focusEntry)

    body.append(listCol, graphCol, detailCol)
    card.append(body)
    root.replaceChildren(card)
  }

  load(days, { keepNotice: false })

  return {
    reload() {
      if (!destroyed) load(days, { keepNotice: true, silent: true })
    },
    close() {
      destroyed = true
      graphStageEl = null
      root.remove()
    }
  }
}
