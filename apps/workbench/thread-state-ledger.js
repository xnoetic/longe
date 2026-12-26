// #226, R-5, R-15, R-16.
// Zero-dependency pure JS single ledger for conversation message reconciliation and stable SendKey rows.
// Compatible with:
//   1. build/PrepareBundledApp inline concat inside a strict <script> in opaque null-origin srcdoc
//   2. Longe.Worker classic <script> / IIFE page loading
//   3. Node.js offline unit tests (require / vm)
// Hard constraints:
//   - NEVER instantiate BroadcastChannel (cross-window sync stays in same-origin web/shell.js).
//   - NEVER use Date.now() for snapshot reconciliation; use single-window performance.now() + monotonic tie-breaker.
//   - Authoritative ordering/dedup key is monotonic server seq (and optional Worker eventEpoch).

function createThreadStateLedger(options) {
  const opts = options || {}
  const defaultTtlMs = Number.isFinite(opts.replacementTtlMs) && opts.replacementTtlMs > 0
    ? opts.replacementTtlMs
    : 15000
  const clockFn = typeof opts.now === 'function'
    ? opts.now
    : () => (typeof performance !== 'undefined' && typeof performance.now === 'function' ? performance.now() : 0)
  const onAssert = typeof opts.onAssert === 'function' ? opts.onAssert : null

  let tieBreaker = 0
  let currentEpoch = 0
  let headSeq = 0
  let lastReset = null

  const entries = new Map() // canonicalKey -> record
  const sendKeyToCanonical = new Map() // sendKey -> canonicalKey
  const seqToCanonical = new Map() // `${epoch}:${seq}` -> canonicalKey
  const tombstones = new Set() // canonicalKey | sendKey | `${epoch}:${seq}`
  const pendingReplacements = new Map() // oldKey -> { newKey, expiresAt, reason }

  const live = {
    active: false,
    key: null,
    sendKey: null,
    afterSeq: 0,
    epoch: 0,
    text: '',
    lastWrite: { t: -1, n: 0 }
  }

  const stats = {
    staleRemovalsPrevented: 0,
    tombstoneBlocks: 0,
    emptyResetIgnored: 0,
    patchOnlyIgnored: 0,
    domReuses: 0,
    resetCount: 0,
    replacementProtected: 0
  }

  function stamp() {
    tieBreaker += 1
    return { t: Number(clockFn()), n: tieBreaker }
  }

  function compareStamp(a, b) {
    if (!a && !b) return 0
    if (!a) return -1
    if (!b) return 1
    if (a.t !== b.t) return a.t < b.t ? -1 : 1
    if (a.n !== b.n) return a.n < b.n ? -1 : 1
    return 0
  }

  function seqKey(epoch, seq) {
    return `${Number(epoch) || 0}:${Number(seq) || 0}`
  }

  function normalizeEpoch(value) {
    const num = Number(value)
    return Number.isFinite(num) && num >= 0 ? num : currentEpoch
  }

  function pruneExpiredReplacements(nowTime) {
    for (const [oldKey, info] of pendingReplacements) {
      if (nowTime >= info.expiresAt) pendingReplacements.delete(oldKey)
    }
  }

  function hasActiveReplacement(key, nowTime) {
    pruneExpiredReplacements(nowTime)
    return pendingReplacements.has(key)
  }

  function isTombstoned(recordOrKey, epoch, seq) {
    if (typeof recordOrKey === 'string') {
      return tombstones.has(recordOrKey)
    }
    const r = recordOrKey
    if (!r) return false
    if (r.rowKey && tombstones.has(r.rowKey)) return true
    if (r.sendKey && tombstones.has(r.sendKey)) return true
    const sk = seqKey(epoch !== undefined ? epoch : r.epoch, seq !== undefined ? seq : r.seq)
    if (Number.isFinite(Number(seq !== undefined ? seq : r.seq)) && Number(seq !== undefined ? seq : r.seq) > 0 && tombstones.has(sk)) {
      return true
    }
    return false
  }

  function reportAssert(code, detail) {
    if (onAssert) onAssert({ code, detail, at: stamp() })
  }

  function clearAll(keepTombstones) {
    entries.clear()
    sendKeyToCanonical.clear()
    seqToCanonical.clear()
    if (!keepTombstones) tombstones.clear()
    pendingReplacements.clear()
    live.active = false
    live.key = null
    live.sendKey = null
    live.epoch = 0
    live.afterSeq = 0
    live.text = ''
    live.lastWrite = stamp()
  }

  function setCursor(epoch, seq) {
    const nextEpoch = normalizeEpoch(epoch)
    const nextSeq = Number.isFinite(Number(seq)) ? Number(seq) : 0
    if (nextEpoch > currentEpoch) {
      currentEpoch = nextEpoch
      headSeq = nextSeq
    } else if (nextEpoch === currentEpoch && nextSeq > headSeq) {
      headSeq = nextSeq
    }
  }

  function parseCursor(cursor) {
    if (typeof cursor !== 'string' || !cursor.includes(':')) return null
    const parts = cursor.split(':')
    const ep = Number(parts[0])
    const sq = Number(parts[1])
    if (!Number.isFinite(ep) || !Number.isFinite(sq)) return null
    return { epoch: ep, seq: sq }
  }

  function beginSnapshotFetch(meta) {
    const m = meta || {}
    return {
      startedAt: stamp(),
      eventEpoch: m.eventEpoch !== undefined ? normalizeEpoch(m.eventEpoch) : currentEpoch,
      headSeq
    }
  }

  function upsertServerEntry(raw, epoch, writeStamp) {
    if (epoch < currentEpoch || !raw || typeof raw !== 'object') return null
    const seq = Number(raw.seq)
    const hasSeq = Number.isSafeInteger(seq) && seq > 0
    if (!hasSeq) return null
    const sendKey = raw.sendKey || raw.request || (raw.item?.kind === 'accepted' && raw.item.request) || null
    const sk = hasSeq ? seqKey(epoch, seq) : null

    if (isTombstoned({ rowKey: sendKey || sk, sendKey }, epoch, hasSeq ? seq : 0)) {
      stats.tombstoneBlocks += 1
      return null
    }

    let existingKey = null
    if (sendKey && sendKeyToCanonical.has(sendKey)) {
      existingKey = sendKeyToCanonical.get(sendKey)
    } else if (sk && seqToCanonical.has(sk)) {
      existingKey = seqToCanonical.get(sk)
    }

    if (existingKey && entries.has(existingKey)) {
      const existing = entries.get(existingKey)
      // A single server row cannot acquire two send keys, or move an already
      // accepted key to another sequence in the same epoch.
      if ((sk && seqToCanonical.has(sk) && seqToCanonical.get(sk) !== existingKey) ||
          (existing.sendKey && sendKey && existing.sendKey !== sendKey) ||
          (existing.status === 'accepted' && existing.epoch === epoch && existing.seq !== seq)) {
        reportAssert('inconsistent_server_identity', { epoch, seq })
        return null
      }
      if (existing.status === 'accepted' && compareStamp(writeStamp, existing.lastLiveWrite) < 0) return existing
      if (existing.seq !== null && existing.epoch !== epoch) {
        seqToCanonical.delete(seqKey(existing.epoch, existing.seq))
      }
      const prevStatus = existing.status
      existing.epoch = epoch
      if (hasSeq) {
        existing.seq = seq
        seqToCanonical.set(sk, existing.rowKey)
        setCursor(epoch, seq)
      }
      if (sendKey) {
        existing.sendKey = sendKey
        sendKeyToCanonical.set(sendKey, existing.rowKey)
      }
      existing.status = 'accepted'
      existing.data = raw
      existing.lastLiveWrite = compareStamp(writeStamp, existing.lastLiveWrite) >= 0 ? writeStamp : existing.lastLiveWrite
      if (prevStatus === 'pending' || prevStatus === 'unsure') {
        stats.domReuses += 1
      }
      return existing
    }

    const rowKey = sendKey || sk || `local:${++tieBreaker}`
    const record = {
      rowKey,
      sendKey: sendKey || null,
      epoch,
      seq: hasSeq ? seq : null,
      order: tieBreaker + 1,
      status: 'accepted',
      data: raw,
      lastLiveWrite: writeStamp
    }
    tieBreaker += 1
    entries.set(rowKey, record)
    if (sendKey) sendKeyToCanonical.set(sendKey, rowKey)
    if (sk) {
      seqToCanonical.set(sk, rowKey)
      setCursor(epoch, seq)
    }
    return record
  }

  function applySnapshot(snapshotEntries, meta) {
    const m = meta || {}
    const list = Array.isArray(snapshotEntries) ? snapshotEntries : []
    if (m.patchOnly === true) {
      stats.patchOnlyIgnored += 1
      return getOrderedEntries()
    }
    const hasFetchStamp = !!m.startedAt && Number.isFinite(m.startedAt.t) && Number.isFinite(m.startedAt.n)
    if (lastReset && hasFetchStamp && compareStamp(m.startedAt, lastReset) <= 0) return getOrderedEntries()
    const isReset = m.reason === 'reset'

    if (isReset) {
      stats.resetCount += 1
      lastReset = stamp()
      clearAll(!!m.keepTombstones)
      currentEpoch = m.eventEpoch !== undefined ? normalizeEpoch(m.eventEpoch) : 0
      headSeq = 0
      const nowStamp = stamp()
      if (m.headEventSeq !== undefined) setCursor(currentEpoch, m.headEventSeq)
      for (const item of list) upsertServerEntry(item, normalizeEpoch(m.eventEpoch), nowStamp)
      return getOrderedEntries()
    }

    // R-16. Even a snapshot containing a known send key must not rewrite
    // an accepted message when its cursor predates the latest server state.
    const epoch = m.eventEpoch !== undefined ? normalizeEpoch(m.eventEpoch) : currentEpoch
    if (epoch < currentEpoch || (m.headEventSeq !== undefined &&
        (!Number.isSafeInteger(m.headEventSeq) || m.headEventSeq < 0 ||
          (epoch === currentEpoch && m.headEventSeq < headSeq)))) {
      stats.staleRemovalsPrevented += 1
      return getOrderedEntries()
    }
    const incomingTombstones = Array.isArray(m.tombstones) ? m.tombstones : []
    for (const key of incomingTombstones) addTombstone(key, epoch)

    // A tombstone-only response is meaningful. An unmarked empty list
    // cannot otherwise reset live entries or advance the cursor past them.
    if (list.length === 0 && (entries.size > 0 || live.active)) {
      if (incomingTombstones.length === 0) {
        stats.emptyResetIgnored += 1
        reportAssert('empty_snapshot_without_reset', { existingCount: entries.size, liveActive: live.active })
      }
      return getOrderedEntries()
    }
    if (m.headEventSeq !== undefined) setCursor(epoch, m.headEventSeq)
    const nowTime = Number(clockFn())
    const nowStamp = stamp()

    const seenKeys = new Set()
    for (const item of list) {
      const rec = upsertServerEntry(item, epoch, hasFetchStamp ? m.startedAt : nowStamp)
      if (rec) seenKeys.add(rec.rowKey)
    }

    // Removal invariant: a snapshot may remove an existing client entry ONLY if:
    //   (a) it is explicitly tombstoned, OR
    //   (b) the snapshot carries a monotonic fetch stamp strictly newer than the item's lastLiveWrite
    //       AND the item is not protected by an active pendingReplacement window.
    if (hasFetchStamp && m.authoritative === true) {
      for (const [rowKey, rec] of [...entries]) {
        if (seenKeys.has(rowKey)) continue
        const explicitlyTombstoned = isTombstoned(rec, rec.epoch, rec.seq)
        if (explicitlyTombstoned) {
          removeInternal(rowKey)
          continue
        }
        // Keep unconfirmed optimistic pending/unsure rows until explicitly accepted/voided/reset.
        if (rec.status === 'pending' || rec.status === 'unsure') {
          stats.staleRemovalsPrevented += 1
          continue
        }
        if (hasActiveReplacement(rowKey, nowTime)) {
          stats.replacementProtected += 1
          continue
        }
        const newerFetch = compareStamp(m.startedAt, rec.lastLiveWrite) > 0
        const newerEpoch = epoch > rec.epoch
        const olderSeqRemoved = rec.seq !== null && m.headEventSeq !== undefined && epoch === rec.epoch && Number(m.headEventSeq) >= rec.seq
        if (newerFetch && (olderSeqRemoved || m.headEventSeq === undefined || newerEpoch)) {
          removeInternal(rowKey)
        } else {
          stats.staleRemovalsPrevented += 1
          reportAssert('stale_snapshot_removal_prevented', { rowKey, seq: rec.seq })
        }
      }

      // Same invariant for live streaming buffer.
      if (live.active && compareStamp(m.startedAt, live.lastWrite) <= 0) {
        stats.staleRemovalsPrevented += 1
      }
    } else if (!hasFetchStamp) {
      // No fetch timestamp -> merge/append only, never remove.
      for (const [rowKey, rec] of [...entries]) {
        if (!seenKeys.has(rowKey) && isTombstoned(rec, rec.epoch, rec.seq)) {
          removeInternal(rowKey)
        }
      }
    }

    return getOrderedEntries()
  }

  function removeInternal(rowKey) {
    const rec = entries.get(rowKey)
    if (!rec) return false
    entries.delete(rowKey)
    if (rec.sendKey && sendKeyToCanonical.get(rec.sendKey) === rowKey) {
      sendKeyToCanonical.delete(rec.sendKey)
    }
    if (rec.seq !== null) {
      const sk = seqKey(rec.epoch, rec.seq)
      if (seqToCanonical.get(sk) === rowKey) seqToCanonical.delete(sk)
    }
    return true
  }

  function upsertPending(sendKey, data) {
    if (!sendKey || typeof sendKey !== 'string') throw new Error('sendKey required')
    if (tombstones.has(sendKey)) return null
    const writeStamp = stamp()
    if (sendKeyToCanonical.has(sendKey)) {
      const existing = entries.get(sendKeyToCanonical.get(sendKey))
      if (existing) {
        if (existing.status === 'accepted') return existing
        existing.data = data
        existing.status = 'pending'
        existing.lastLiveWrite = writeStamp
        return existing
      }
    }
    const record = {
      rowKey: sendKey,
      sendKey,
      epoch: currentEpoch,
      seq: null,
      order: tieBreaker,
      status: 'pending',
      data,
      lastLiveWrite: writeStamp
    }
    entries.set(sendKey, record)
    sendKeyToCanonical.set(sendKey, sendKey)
    return record
  }

  function setPendingState(sendKey, status) {
    const canonical = sendKeyToCanonical.get(sendKey)
    if (!canonical) return null
    const rec = entries.get(canonical)
    if (!rec || rec.status === 'accepted' || !['pending', 'unsure'].includes(status)) return null
    rec.status = status
    rec.lastLiveWrite = stamp()
    return rec
  }

  function acceptPending(sendKey, serverSeq, data, epoch) {
    const ep = epoch !== undefined ? normalizeEpoch(epoch) : currentEpoch
    const seq = Number(serverSeq)
    if (!sendKey || !Number.isSafeInteger(seq) || seq < 1) return null
    return upsertServerEntry({ ...(data || {}), seq, sendKey }, ep, stamp())
  }

  function reconcilePendingFailure(sendKey, code) {
    const canonical = sendKeyToCanonical.get(sendKey)
    const rec = canonical ? entries.get(canonical) : null
    if (!rec || rec.status === 'accepted') return { action: 'none', sendKey, code }
    if (code === 'unsure' || code === 'OFFLINE' || code === 'STORAGE') {
      rec.status = 'unsure'
      rec.lastLiveWrite = stamp()
      return { action: 'verify_banner', sendKey, code, rowKey: rec.rowKey, data: rec.data }
    }
    // STORAGE_PAUSED, STALE, FOLDER, voided, etc.: restore draft cleanly without faking persistence.
    const payload = rec.data
    removeInternal(rec.rowKey)
    return { action: 'restore_draft', sendKey, code, data: payload }
  }

  function addTombstone(keyOrSeq, epoch) {
    if (typeof keyOrSeq === 'number' && Number.isFinite(keyOrSeq) && keyOrSeq > 0) {
      const sk = seqKey(epoch !== undefined ? epoch : currentEpoch, keyOrSeq)
      tombstones.add(sk)
      const canonical = seqToCanonical.get(sk)
      if (canonical) removeInternal(canonical)
      return
    }
    if (typeof keyOrSeq !== 'string' || !keyOrSeq) return
    tombstones.add(keyOrSeq)
    if (entries.has(keyOrSeq)) removeInternal(keyOrSeq)
    if (sendKeyToCanonical.has(keyOrSeq)) removeInternal(sendKeyToCanonical.get(keyOrSeq))
  }

  function registerReplacement(oldKey, newKey, ttlMs, reason) {
    if (!oldKey) return
    const nowTime = Number(clockFn())
    const boundedTtl = Math.min(Math.max(100, Number(ttlMs) || defaultTtlMs), 60000)
    pendingReplacements.set(oldKey, {
      newKey: newKey || null,
      expiresAt: nowTime + boundedTtl,
      reason: reason || 'retry'
    })
  }

  function clearReplacement(oldKey) {
    return pendingReplacements.delete(oldKey)
  }

  function writeLiveDelta(textOrDelta, meta) {
    const m = meta || {}
    const writeStamp = stamp()
    const ep = m.epoch !== undefined ? normalizeEpoch(m.epoch) : currentEpoch
    if (ep < currentEpoch || ep < live.epoch) return getLiveState()
    if (m.mode === 'replace') {
      live.text = String(textOrDelta || '')
    } else {
      live.text += String(textOrDelta || '')
    }
    live.active = true
    live.epoch = ep
    if (m.key !== undefined) live.key = m.key
    if (m.sendKey !== undefined) live.sendKey = m.sendKey
    if (m.afterSeq !== undefined && Number.isFinite(Number(m.afterSeq))) {
      live.afterSeq = Number(m.afterSeq)
    }
    live.lastWrite = writeStamp
    return { ...live }
  }

  function commitLive(serverSeq, entry, meta) {
    const m = meta || {}
    const ep = m.epoch !== undefined ? normalizeEpoch(m.epoch) : live.epoch
    const writeStamp = stamp()
    if (ep < currentEpoch || ep < live.epoch) return null
    const rec = entry
      ? upsertServerEntry({ ...entry, seq: serverSeq, sendKey: m.sendKey || entry.sendKey }, ep, writeStamp)
      : null
    if (!m.key || m.key === live.key) {
      live.active = false
      live.key = null
      live.sendKey = null
      live.text = ''
      live.lastWrite = writeStamp
    }
    return rec
  }

  function clearLive(meta) {
    const m = meta || {}
    if (m.startedAt && compareStamp(m.startedAt, live.lastWrite) <= 0) {
      stats.staleRemovalsPrevented += 1
      return false
    }
    live.active = false
    live.key = null
    live.sendKey = null
    live.text = ''
    live.lastWrite = stamp()
    return true
  }

  function getOrderedEntries() {
    return [...entries.values()].sort((a, b) => {
      const aHasSeq = a.seq !== null
      const bHasSeq = b.seq !== null
      if (aHasSeq && bHasSeq) {
        if (a.epoch !== b.epoch) return a.epoch - b.epoch
        if (a.seq !== b.seq) return a.seq - b.seq
        return a.order - b.order
      }
      if (aHasSeq !== bHasSeq) return aHasSeq ? -1 : 1
      return a.order - b.order
    })
  }

  function getLiveState() {
    return { ...live, lastWrite: { ...live.lastWrite } }
  }

  function getCursor() {
    return { epoch: currentEpoch, headSeq }
  }

  function getBySendKey(sendKey) {
    const canonical = sendKeyToCanonical.get(sendKey)
    return canonical ? entries.get(canonical) || null : null
  }

  function getBySeq(seq, epoch) {
    const canonical = seqToCanonical.get(seqKey(epoch !== undefined ? epoch : currentEpoch, seq))
    return canonical ? entries.get(canonical) || null : null
  }

  function getDebugStats() {
    pruneExpiredReplacements(Number(clockFn()))
    return {
      ...stats,
      entryCount: entries.size,
      tombstoneCount: tombstones.size,
      replacementsActive: pendingReplacements.size
    }
  }

  return {
    beginSnapshotFetch,
    applySnapshot,
    upsertPending,
    setPendingState,
    acceptPending,
    reconcilePendingFailure,
    addTombstone,
    registerReplacement,
    clearReplacement,
    writeLiveDelta,
    commitLive,
    clearLive,
    setCursor,
    parseCursor,
    getCursor,
    getLiveState,
    getOrderedEntries,
    getBySendKey,
    getBySeq,
    getDebugStats
  }
}

if (typeof globalThis !== 'undefined') {
  globalThis.createThreadStateLedger = createThreadStateLedger
}
if (typeof module === 'object' && module && module.exports) {
  module.exports = { createThreadStateLedger }
}
