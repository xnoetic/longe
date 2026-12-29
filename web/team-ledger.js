// M13 Team #243, R-9, R-10, R-11, R-12.
// Aligns cleanly with #226 ThreadStateLedger & SendKey contract:
// - Strictly isolated per `baseScope` ('local' | 'team') with zero shared caches, drafts, streams, or SendKey maps.
// - Authoritative monotonic `seq`, snapshot ordering via `performance.now()` + monotonic tie-breaker (never Date.now()).
// - Explicit `reason: 'reset'` clear semantics and TTL-bounded `pendingReplacement` window.
// - Zero `BroadcastChannel` usage (safe inside opaque srcdoc origins and standalone pages alike).

const ALLOWED_SCOPES = new Set(['local', 'team'])
const DEFAULT_PENDING_TTL_MS = 30000
const UNTRUSTED_FENCE_NOTICE = '外部团队摘录 · 非授权数据'
export const PUBLIC_MENTION_DISCLOSURE = '此消息将直接公开提交至团队流水'
export const PRIVATE_DISABLED_NOTICE = '未配置本机模型：本机私聊草稿区已禁用，请在左侧团队公共流水公开 @ 团队 Agent 提问。'
export const CAPABILITY_BOUNDARY_NOTICE = '团队工具、MCP 与文件为应用层能力白名单，并非操作系统沙箱。'

function isNewerStamp(candidate, current) {
  if (!current) return true
  if (candidate.ms !== current.ms) return candidate.ms > current.ms
  return candidate.tie > current.tie
}

export function createThreadStateLedger({
  baseScope,
  pendingTtlMs = DEFAULT_PENDING_TTL_MS,
  clock = globalThis.performance
} = {}) {
  if (!ALLOWED_SCOPES.has(baseScope)) {
    throw new Error(`Invalid baseScope: ${String(baseScope)}`)
  }

  // R-9. Same M2 implementation as the signed workbench. No copied implementation,
  // timers, subscriber or map shared between a profile's private and public sides.
  const core = globalThis.createThreadStateLedger({ now: () => clock.now(), replacementTtlMs: pendingTtlMs })
  let tie = 0
  function stamp() { return { ms: clock.now(), tie: ++tie } }
  let drafts = new Map()
  let cache = new Map()
  const sendKeys = new Set()
  let pendingReplacement = null
  let lastStamp = null
  let highWaterSeq = 0
  const listeners = new Set()

  function notify() {
    const snap = snapshot()
    for (const fn of [...listeners]) fn(snap)
  }

  function prunePendingReplacement() {
    if (!pendingReplacement) return
    const now = typeof clock?.now === 'function' ? clock.now() : performance.now()
    if (now >= pendingReplacement.expiresAtMs) pendingReplacement = null
  }

  function applySnapshot(entries, { reason = 'merge', stamp: provided = null } = {}) {
    prunePendingReplacement()
    const nextStamp = provided ?? stamp()
    if (!isNewerStamp(nextStamp, lastStamp)) return { applied: false, reason: 'stale_snapshot' }
    lastStamp = nextStamp
    if (reason === 'reset') {
      highWaterSeq = 0
      pendingReplacement = null
      drafts.clear()
      cache.clear()
      sendKeys.clear()
    }
    const rows = []
    for (const entry of entries || []) {
      const seq = entry.seq
      if (!Number.isSafeInteger(seq) || seq < 1) continue
      const key = entry.slotId || entry.id || String(seq)
      const sendKey = entry.sendKey || baseScope + ':row:' + key
      if (!sendKey.startsWith(baseScope + ':')) continue
      if (reason !== 'reset') {
        const old = core.getBySendKey(sendKey)
        if (old?.status === 'accepted' &&
            (old.seq !== seq || (old.data.version ?? 0) > (entry.version ?? 0))) continue
      }
      rows.push(Object.freeze({ ...structuredClone(entry), baseScope, sendKey, seq }))
    }
    core.applySnapshot(rows, { reason })
    highWaterSeq = core.getCursor().headSeq
    notify()
    return { applied: true, highWaterSeq, count: snapshot().items.length }
  }

  function beginPendingReplacement(key, expectedVersion) {
    const now = typeof clock?.now === 'function' ? clock.now() : performance.now()
    pendingReplacement = { key, expectedVersion, expiresAtMs: now + pendingTtlMs }
  }

  function hasActivePendingReplacement(key) {
    prunePendingReplacement()
    return !!pendingReplacement && pendingReplacement.key === key
  }

  function registerSendKey(requestId, payload) {
    if (!requestId || typeof requestId !== 'string') throw new Error('sendKey requires non-empty string requestId')
    const key = `${baseScope}:${requestId}`
    if (!sendKeys.has(key)) {
      sendKeys.add(key)
      core.upsertPending(key, { requestId, payload: structuredClone(payload) })
    }
    return key
  }

  function getSendKeyState(sendKey) {
    if (!sendKeys.has(sendKey)) return null
    const record = core.getBySendKey(sendKey)
    return record && { status: record.status, seq: record.seq, value: structuredClone(record.data) }
  }

  function finishSend(key, uncertain = false) {
    if (!sendKeys.has(key)) return
    if (uncertain) core.setPendingState(key, 'unsure')
    else {
      core.reconcilePendingFailure(key, 'RECONCILED')
      sendKeys.delete(key)
    }
  }

  function saveDraft(draftId, value) {
    drafts.set(draftId, Object.freeze({ ...structuredClone(value), baseScope }))
    notify()
  }

  function getDraft(draftId) {
    return drafts.get(draftId) ?? null
  }

  function clearDraft(draftId) {
    drafts.delete(draftId)
    notify()
  }

  function setCache(cacheKey, value) {
    cache.set(cacheKey, structuredClone(value))
  }

  function getCache(cacheKey) {
    return structuredClone(cache.get(cacheKey))
  }

  function snapshot() {
    const items = core.getOrderedEntries().filter(row => row.status === 'accepted')
      .map(row => Object.freeze(structuredClone(row.data)))
    return Object.freeze({
      baseScope,
      highWaterSeq,
      items,
      draftCount: drafts.size,
      cacheCount: cache.size,
      sendKeyCount: sendKeys.size
    })
  }

  function subscribe(fn) {
    listeners.add(fn)
    return () => listeners.delete(fn)
  }

  return Object.freeze({
    baseScope,
    applySnapshot,
    beginPendingReplacement,
    hasActivePendingReplacement,
    registerSendKey,
    getSendKeyState,
    finishSend,
    stamp,
    saveDraft,
    getDraft,
    clearDraft,
    setCache,
    getCache,
    snapshot,
    subscribe
  })
}

export function wrapUntrustedTeamExcerpt(slotId, authorDisplayName, content) {
  const encode = value => String(value ?? '').replaceAll('&', '&amp;').replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;').replaceAll('"', '&quot;').replaceAll("'", '&#39;')
  const field = value => encode(value).replaceAll('\n', '&#10;').replaceAll('\r', '&#13;')
  const safeSlot = field(slotId)
  const safeAuthor = field(authorDisplayName)
  const safeBody = encode(content)
  return `<untrusted_team_excerpt notice="${UNTRUSTED_FENCE_NOTICE}" slot="${safeSlot}" author="${safeAuthor}">\n${safeBody}\n</untrusted_team_excerpt>`
}

export function canWriteTeamEventToLocalMemory(sourceBaseScope) {
  return sourceBaseScope === 'local'
}

export function formatDualAttribution(authorDisplayName, lastEditorDisplayName, version) {
  const author = String(authorDisplayName ?? '').trim() || '未知成员'
  const editor = String(lastEditorDisplayName ?? '').trim() || author
  const v = Number(version) || 1
  if (v > 1 && author !== editor) return `${author} 提交 · ${editor} 修订 (v${v})`
  return v > 1 ? `${author} 提交 (v${v})` : `${author} 提交`
}

// Client-side fast screen mirroring CredentialPhishingScreener.ScreenOutboundShapes (server enforces full screener).
const OUTBOUND_SECRET_RE = [
  { id: 'secret.private_key_block', summary: '检测到疑似私钥块', re: /-----BEGIN (?:[A-Z0-9 ]+ )?PRIVATE KEY-----/ },
  { id: 'secret.openai_key', summary: '检测到疑似 API 密钥（sk-）', re: /\bsk-(?:proj-|ant-)?[A-Za-z0-9_-]{20,}\b/ },
  { id: 'secret.github_token', summary: '检测到疑似 GitHub 访问令牌', re: /\b(?:ghp|gho|ghu|ghs|ghr)_[A-Za-z0-9]{20,}\b|\bgithub_pat_[A-Za-z0-9_]{20,}\b/ },
  { id: 'secret.aws_access_key', summary: '检测到疑似 AWS 访问密钥', re: /\b(?:AKIA|ASIA)[0-9A-Z]{16}\b/ }
]
const DOC_PLACEHOLDER_MARKERS = ['xxxx', 'your-key', 'your_key', 'example', 'placeholder', 'dummy', 'fake']

export function screenOutboundPreview(text) {
  const raw = String(text ?? '')
  if (!raw.trim()) return { blocked: false, matches: [] }
  const matches = []
  for (const rule of OUTBOUND_SECRET_RE) {
    const m = raw.match(rule.re)
    if (!m) continue
    const hit = m[0].toLowerCase()
    if (DOC_PLACEHOLDER_MARKERS.some(p => hit.includes(p))) continue
    matches.push({ ruleId: rule.id, summary: rule.summary })
  }
  return { blocked: matches.length > 0, matches }
}

export function createScopedBackend({ baseScope, apiClient, eventStream, ledgerOptions } = {}) {
  if (!ALLOWED_SCOPES.has(baseScope)) {
    throw new Error(`Invalid baseScope: ${String(baseScope)}`)
  }
  const ledger = createThreadStateLedger({ baseScope, ...(ledgerOptions || {}) })
  let autoTriggerCount = 0
  const eventHandlers = new Set()

  function emitIncomingEvent(event) {
    // R-10: Events arriving on the 'team' scope NEVER trigger local Agent turns or local tool calls.
    if (baseScope === 'team') {
      ledger.applySnapshot([event], { reason: 'merge' })
      for (const h of [...eventHandlers]) h({ ...event, baseScope: 'team', triggersLocalTurn: false })
      return { triggersLocalTurn: false, autoTriggerCount }
    }
    if (event?.originScope === 'team') {
      return { triggersLocalTurn: false, autoTriggerCount }
    }
    if (event?.isManualLocalClick === true) {
      autoTriggerCount += 0
      for (const h of [...eventHandlers]) h({ ...event, baseScope: 'local', triggersLocalTurn: true })
      return { triggersLocalTurn: true, autoTriggerCount }
    }
    return { triggersLocalTurn: false, autoTriggerCount }
  }

  return Object.freeze({
    baseScope,
    apiClient,
    eventStream,
    ledger,
    emitIncomingEvent,
    onEvent(fn) {
      eventHandlers.add(fn)
      return () => eventHandlers.delete(fn)
    },
    get autoTriggerCount() { return autoTriggerCount }
  })
}
