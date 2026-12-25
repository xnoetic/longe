import {
  CAPABILITY_BOUNDARY_NOTICE,
  PRIVATE_DISABLED_NOTICE,
  PUBLIC_MENTION_DISCLOSURE,
  canWriteTeamEventToLocalMemory,
  createScopedBackend,
  formatDualAttribution,
  screenOutboundPreview,
  wrapUntrustedTeamExcerpt
} from './team-ledger.js'

// M13 Team #243 dual-backend frontend:
// Left pane: 'team' (团队公域 · 已提交) | Right pane: 'local' (本机私域 · 草稿).
// Strictly isolated ThreadStateLedger, caches, drafts, event streams, and SendKey maps per baseScope.

const MEMBER_PROFILES = {
  organizer: { id: 'mem-alice', name: 'Alice', role: 'organizer' },
  member: { id: 'mem-bob', name: 'Bob', role: 'member' },
  editor: { id: 'mem-carol', name: 'Carol', role: 'member' }
}

const el = id => document.getElementById(id)

// Separate API client wrappers — never share caches, connections, or draft boxes.
const teamTransport = {
  calls: [],
  policy: { mode: 'mention', allowOtherMemberRevision: false },
  slots: [
    {
      slotId: 'slot-1001',
      seq: 1,
      authorMemberId: 'mem-alice',
      authorDisplayName: 'Alice',
      lastEditorMemberId: 'mem-alice',
      lastEditorDisplayName: 'Alice',
      version: 1,
      body: '已将架构方案结论提交到团队公域，欢迎补充修订。',
      snippets: [
        {
          displayTitle: 'team-note.md',
          excerptText: '团队主机仅接收显式提交，不反连成员本机。',
          originKind: 'local_excerpt',
          sourceLabel: '由 Alice 从本机摘录提交'
        }
      ],
      recordedAtUtc: '2026-12-25T10:00:00Z'
    }
  ],
  submit(payload, actor) {
    this.calls.push({ kind: 'submit', payload })
    const seq = this.slots.length + 1
    const slot = {
      slotId: `slot-${1000 + seq}`,
      seq,
      authorMemberId: actor.id,
      authorDisplayName: actor.name,
      lastEditorMemberId: actor.id,
      lastEditorDisplayName: actor.name,
      version: 1,
      body: payload.body,
      snippets: payload.snippets ?? [],
      recordedAtUtc: new Date().toISOString()
    }
    this.slots.push(slot)
    return { ok: true, slot }
  },
  revise(slotId, expectedSlotVersion, body, actor) {
    this.calls.push({ kind: 'revise', slotId, expectedSlotVersion })
    const slot = this.slots.find(s => s.slotId === slotId)
    if (!slot) return { ok: false, status: 404, code: 'NOT_FOUND', message: '未找到槽位。' }
    if (slot.authorMemberId !== actor.id && !this.policy.allowOtherMemberRevision) {
      return { ok: false, status: 403, code: 'FORBIDDEN', message: '当前团队策略不允许修订他人提交。' }
    }
    if (slot.version !== expectedSlotVersion) {
      return {
        ok: false,
        status: 409,
        code: 'SLOT_VERSION_CONFLICT',
        message: `版本冲突：主机当前版本为 v${slot.version}，请比对合并后再提交。`,
        currentSlot: { ...slot }
      }
    }
    const updated = {
      ...slot,
      version: slot.version + 1,
      lastEditorMemberId: actor.id,
      lastEditorDisplayName: actor.name,
      body,
      recordedAtUtc: new Date().toISOString()
    }
    const idx = this.slots.findIndex(s => s.slotId === slotId)
    this.slots[idx] = updated
    return { ok: true, slot: updated }
  },
  updatePolicy(nextPolicy, actor) {
    this.calls.push({ kind: 'policy', nextPolicy, actorRole: actor.role })
    if (actor.role !== 'organizer') {
      return { ok: false, status: 403, code: 'FORBIDDEN', message: '仅组织者可修改参与策略（403）。' }
    }
    this.policy = { ...this.policy, ...nextPolicy }
    return { ok: true, policy: { ...this.policy } }
  }
}

const localTransport = {
  localMemoryQueue: [],
  ingestMemory(sourceBaseScope, content) {
    // M11 #217: Team feed events NEVER enter local auto-memory or PendingCandidate.
    if (!canWriteTeamEventToLocalMemory(sourceBaseScope)) return false
    this.localMemoryQueue.push(content)
    return true
  }
}

// Physically distinct scoped backends (zero shared ledger, cache, drafts, stream, or SendKey map).
const teamBackend = createScopedBackend({
  baseScope: 'team',
  apiClient: teamTransport,
  eventStream: { kind: 'team-readonly-sse' }
})
const localBackend = createScopedBackend({
  baseScope: 'local',
  apiClient: localTransport,
  eventStream: { kind: 'local-host-sse' }
})

// Seed isolated initial state.
teamBackend.ledger.applySnapshot(teamTransport.slots, { reason: 'reset' })
localBackend.ledger.applySnapshot([
  {
    id: 'loc-1',
    seq: 1,
    displayTitle: '/Users/alice/private/plan.md',
    absolutePath: '/Users/alice/private/plan.md',
    sessionId: 'sess-local-priv-100',
    memoryId: 'mem-local-priv-200',
    sensitivityTag: 'secret',
    body: '本机私有草稿：验证方案包含回环双实例审计与脱敏预览。'
  },
  {
    id: 'loc-2',
    seq: 2,
    displayTitle: '/Users/alice/private/notes.md',
    absolutePath: '/Users/alice/private/notes.md',
    sessionId: 'sess-local-priv-101',
    memoryId: 'mem-local-priv-201',
    sensitivityTag: 'internal',
    body: '整理建议：保留草稿不出机作为首要红线，不自动发送。'
  }
], { reason: 'reset' })

const state = {
  roleKey: 'organizer',
  hasLocalModel: true,
  selectedLocalIds: new Set(),
  editingSlot: null, // { slotId, expectedSlotVersion }
  pendingConflictSlot: null,
  pendingPreviewSnippets: []
}

function currentActor() {
  return MEMBER_PROFILES[state.roleKey] ?? MEMBER_PROFILES.member
}

function sanitizeLocalSnippet(item, memberName) {
  const rawTitle = String(item.displayTitle ?? '')
  const normalized = rawTitle.replace(/\\/g, '/')
  const baseName = normalized.split('/').pop() || '本机摘录'
  const cleanText = String(item.body ?? '')
    .replace(/(?<!\w)\/(?:Users|home)\/[^\s"'<>\\]+/g, '[已剥离本机路径]')
    .replace(/[A-Za-z]:\\Users\\[^\s"'<>]+/gi, '[已剥离本机路径]')
    .replace(/longe:\/\/(?!team-(?:message|file|project)\/)[a-z0-9-]+\/[^\s"'<>]+/gi, '[本机引用已摘录]')
  const stripped = []
  if (item.absolutePath) stripped.push('absolutePath')
  if (item.sessionId) stripped.push('sessionId')
  if (item.memoryId) stripped.push('memoryId')
  if (item.sensitivityTag) stripped.push('sensitivityTag')
  return {
    snippet: {
      displayTitle: baseName,
      excerptText: cleanText,
      originKind: 'local_excerpt',
      sourceLabel: `由 ${memberName} 从本机摘录提交`
    },
    stripped
  }
}

function setTeamStatus(msg) {
  const bar = el('teamStatus')
  if (!msg) {
    bar.hidden = true
    bar.textContent = ''
    return
  }
  bar.textContent = msg
  bar.hidden = false
}

function showSecretError(targetId, matches) {
  const node = el(targetId)
  if (!matches || matches.length === 0) {
    node.hidden = true
    node.textContent = ''
    return
  }
  const summary = matches.map(m => m.summary).join('；')
  node.textContent = `已拦截提交：${summary}。草稿已保留，请删除或脱敏后再提交。`
  node.hidden = false
}

function renderTeamFeed() {
  const list = el('teamFeed')
  list.replaceChildren()
  const { items } = teamBackend.ledger.snapshot()
  for (const slot of items) {
    const card = document.createElement('article')
    card.className = 'bubble'
    const versionNum = Number(slot.version) > 0 ? Number(slot.version) : 1
    card.dataset.slotId = slot.slotId
    card.dataset.version = String(versionNum)

    const head = document.createElement('div')
    head.className = 'bubbleHead'
    const attr = document.createElement('span')
    attr.className = 'attributionTag'
    attr.textContent = formatDualAttribution(slot.authorDisplayName, slot.lastEditorDisplayName, versionNum)
    const meta = document.createElement('span')
    meta.className = 'bubbleMeta'
    meta.textContent = `${slot.slotId} · 已提交`
    head.append(attr, meta)
    card.append(head)

    const body = document.createElement('div')
    body.className = 'bubbleBody'
    body.textContent = slot.body
    card.append(body)

    for (const snip of slot.snippets || []) {
      const box = document.createElement('div')
      box.className = 'snippetCard'
      const sh = document.createElement('div')
      sh.className = 'snippetHead'
      const title = document.createElement('span')
      title.className = 'snippetTitle'
      title.textContent = snip.displayTitle
      const label = document.createElement('span')
      label.className = 'excerptLabel'
      label.textContent = snip.sourceLabel || `由 ${slot.authorDisplayName} 从本机摘录提交`
      sh.append(title, label)
      const st = document.createElement('p')
      st.className = 'snippetText'
      st.textContent = snip.excerptText
      box.append(sh, st)
      card.append(box)
    }

    const actions = document.createElement('div')
    actions.className = 'bubbleActions'

    const reviseBtn = document.createElement('button')
    reviseBtn.type = 'button'
    reviseBtn.className = 'secondary'
    reviseBtn.textContent = `修订 (基于 v${versionNum})`
    reviseBtn.addEventListener('click', () => beginRevision({ ...slot, version: versionNum }))

    const quoteBtn = document.createElement('button')
    quoteBtn.type = 'button'
    quoteBtn.className = 'secondary'
    quoteBtn.textContent = '摘入本机私聊'
    quoteBtn.disabled = !state.hasLocalModel
    quoteBtn.addEventListener('click', () => quoteToLocalDraft(slot))

    actions.append(reviseBtn, quoteBtn)
    card.append(actions)
    list.append(card)
  }
}

function renderLocalFeed() {
  const list = el('localFeed')
  list.replaceChildren()
  const { items } = localBackend.ledger.snapshot()
  for (const item of items) {
    const card = document.createElement('article')
    card.className = 'bubble'
    card.dataset.localId = item.id

    const head = document.createElement('div')
    head.className = 'bubbleHead'
    const label = document.createElement('label')
    label.className = 'selectSnippetLabel'
    const cb = document.createElement('input')
    cb.type = 'checkbox'
    cb.checked = state.selectedLocalIds.has(item.id)
    cb.disabled = !state.hasLocalModel
    cb.addEventListener('change', () => {
      if (cb.checked) state.selectedLocalIds.add(item.id)
      else state.selectedLocalIds.delete(item.id)
      updateSelectionSummary()
    })
    const name = document.createElement('span')
    name.textContent = `勾选摘录：${item.displayTitle}`
    label.append(cb, name)

    const meta = document.createElement('span')
    meta.className = 'bubbleMeta'
    meta.textContent = '仅存本机'
    head.append(label, meta)
    card.append(head)

    const body = document.createElement('div')
    body.className = 'bubbleBody'
    body.textContent = item.body
    card.append(body)
    list.append(card)
  }
  updateSelectionSummary()
}

function updateSelectionSummary() {
  const count = state.selectedLocalIds.size
  el('selectedCount').textContent = `已勾选 ${count} 条片段`
  el('previewSubmitBtn').disabled = !state.hasLocalModel || count === 0
}

function applyLocalModelGate() {
  const disabled = !state.hasLocalModel
  el('localDisabledBanner').hidden = !disabled
  el('localDisabledBanner').textContent = PRIVATE_DISABLED_NOTICE
  el('localInput').disabled = disabled
  el('localSendBtn').disabled = disabled
  el('previewSubmitBtn').disabled = disabled || state.selectedLocalIds.size === 0
  renderTeamFeed()
  renderLocalFeed()
}

function beginRevision(slot) {
  state.editingSlot = { slotId: slot.slotId, expectedSlotVersion: slot.version }
  el('teamInput').value = slot.body
  el('teamEditingMeta').textContent = `正在修订 ${slot.slotId}（expectedSlotVersion: v${slot.version}）`
  el('teamSubmitBtn').textContent = '提交修订'
  el('teamCancelEdit').hidden = false
  el('teamConflictBanner').hidden = true
  showSecretError('teamSecretBanner', [])
  el('teamInput').focus()
}

function cancelRevision() {
  state.editingSlot = null
  state.pendingConflictSlot = null
  el('teamEditingMeta').textContent = '新公开提交'
  el('teamSubmitBtn').textContent = '公开提交'
  el('teamCancelEdit').hidden = true
  el('teamConflictBanner').hidden = true
  el('teamInput').value = teamBackend.ledger.getDraft('composer')?.text ?? ''
}

function quoteToLocalDraft(slot) {
  if (!state.hasLocalModel) return
  const fenced = wrapUntrustedTeamExcerpt(slot.slotId, slot.authorDisplayName, slot.body)
  const existing = el('localInput').value
  const next = existing ? `${existing}\n\n${fenced}` : fenced
  el('localInput').value = next
  localBackend.ledger.saveDraft('composer', { text: next })
  setTeamStatus('已将团队片段裹入不可信外部数据围栏并放入本机草稿（未触发本机回合）。')
}

function handleTeamSubmit() {
  const text = el('teamInput').value
  if (!text.trim()) return

  // R-12 (#237): Screen outbound secret shapes before calling transport; preserve draft on block.
  const screen = screenOutboundPreview(text)
  if (screen.blocked) {
    showSecretError('teamSecretBanner', screen.matches)
    teamBackend.ledger.saveDraft('composer', { text })
    return
  }
  showSecretError('teamSecretBanner', [])

  // M11 #217: Reject accidental local memory fences from entering team submissions.
  if (/<\s*\/?\s*(?:pinned_memory|personal_memory)\b/i.test(text)) {
    el('teamSecretBanner').textContent = '已拦截提交：向团队公域提交禁止注入本机 <pinned_memory> 或 <personal_memory>。草稿已保留。'
    el('teamSecretBanner').hidden = false
    return
  }

  const actor = currentActor()
  if (state.editingSlot) {
    const res = teamTransport.revise(state.editingSlot.slotId, state.editingSlot.expectedSlotVersion, text.trim(), actor)
    if (!res.ok) {
      if (res.status === 409) {
        state.pendingConflictSlot = res.currentSlot
        el('conflictTitle').textContent = '版本冲突（409）'
        el('conflictDetail').textContent = `${res.message} 你的编辑稿已保留在输入框中。`
        el('teamConflictBanner').hidden = false
        teamBackend.ledger.saveDraft('composer', { text })
        return
      }
      el('teamSecretBanner').textContent = res.message
      el('teamSecretBanner').hidden = false
      return
    }
    teamBackend.ledger.applySnapshot([res.slot], { reason: 'merge' })
    teamBackend.ledger.clearDraft('composer')
    el('teamInput').value = ''
    cancelRevision()
    setTeamStatus(`已更新 ${res.slot.slotId} → v${res.slot.version}`)
    return
  }

  const sendKey = teamBackend.ledger.registerSendKey(`sub-${Date.now()}`, { text: text.trim() })
  const res = teamTransport.submit({ body: text.trim(), snippets: [], sendKey }, actor)
  teamBackend.ledger.applySnapshot([{ ...res.slot, sendKey, state: 'accepted' }], { reason: 'merge' })
  // R-9: Verify team feed NEVER writes to local memory queue.
  localTransport.ingestMemory('team', res.slot.body)
  teamBackend.ledger.clearDraft('composer')
  el('teamInput').value = ''
  setTeamStatus(`${PUBLIC_MENTION_DISCLOSURE}：${res.slot.slotId}`)
}

function openPreviewDialog() {
  if (!state.hasLocalModel || state.selectedLocalIds.size === 0) return
  const actor = currentActor()
  const localItems = localBackend.ledger.snapshot().items.filter(i => state.selectedLocalIds.has(i.id))
  const list = el('previewSnippets')
  list.replaceChildren()
  state.pendingPreviewSnippets = []

  for (const item of localItems) {
    const { snippet, stripped } = sanitizeLocalSnippet(item, actor.name)
    state.pendingPreviewSnippets.push(snippet)
    const card = document.createElement('div')
    card.className = 'snippetCard'
    const head = document.createElement('div')
    head.className = 'snippetHead'
    const title = document.createElement('span')
    title.className = 'snippetTitle'
    title.textContent = snippet.displayTitle
    const badge = document.createElement('span')
    badge.className = 'excerptLabel'
    badge.textContent = snippet.sourceLabel
    head.append(title, badge)
    const text = document.createElement('p')
    text.className = 'snippetText'
    text.textContent = snippet.excerptText
    const strippedNote = document.createElement('span')
    strippedNote.className = 'bubbleMeta'
    strippedNote.textContent = stripped.length ? `已剥离字段：${stripped.join(', ')}` : '无私有字段'
    card.append(head, text, strippedNote)
    list.append(card)
  }

  el('previewBody').value = `汇总 ${state.pendingPreviewSnippets.length} 条本机摘录供团队讨论。`
  showSecretError('previewSecretError', [])
  el('previewDialog').showModal()
}

function confirmPreviewSubmit() {
  const body = el('previewBody').value.trim()
  const combined = [body, ...state.pendingPreviewSnippets.map(s => `${s.displayTitle}\n${s.excerptText}`)].join('\n')
  const screen = screenOutboundPreview(combined)
  if (screen.blocked) {
    showSecretError('previewSecretError', screen.matches)
    return
  }
  const actor = currentActor()
  const res = teamTransport.submit({ body, snippets: state.pendingPreviewSnippets }, actor)
  teamBackend.ledger.applySnapshot([res.slot], { reason: 'merge' })
  state.selectedLocalIds.clear()
  state.pendingPreviewSnippets = []
  el('previewDialog').close()
  renderLocalFeed()
  setTeamStatus(`已确认提交 ${res.slot.slotId}（含脱敏摘录）。`)
}

function handleLocalSave() {
  if (!state.hasLocalModel) return
  const text = el('localInput').value.trim()
  if (!text) return
  const seq = localBackend.ledger.snapshot().highWaterSeq + 1
  localBackend.ledger.applySnapshot([
    {
      id: `loc-${seq}`,
      seq,
      displayTitle: `草稿-${seq}.md`,
      body: text
    }
  ], { reason: 'merge' })
  localBackend.ledger.clearDraft('composer')
  el('localInput').value = ''
}

function bindDialogBackdropClose(dialog, onClose) {
  dialog.addEventListener('click', event => {
    if (event.target === dialog) {
      dialog.close()
      onClose?.()
    }
  })
}

function wireEvents() {
  el('capabilityNotice').textContent = CAPABILITY_BOUNDARY_NOTICE
  teamBackend.ledger.subscribe(renderTeamFeed)
  localBackend.ledger.subscribe(renderLocalFeed)

  el('teamInput').addEventListener('input', e => teamBackend.ledger.saveDraft('composer', { text: e.target.value }))
  el('localInput').addEventListener('input', e => localBackend.ledger.saveDraft('composer', { text: e.target.value }))

  el('teamSubmitBtn').addEventListener('click', handleTeamSubmit)
  el('teamCancelEdit').addEventListener('click', cancelRevision)
  el('localSendBtn').addEventListener('click', handleLocalSave)
  el('previewSubmitBtn').addEventListener('click', openPreviewDialog)
  el('previewConfirmBtn').addEventListener('click', confirmPreviewSubmit)
  el('previewCancelBtn').addEventListener('click', () => {
    state.pendingPreviewSnippets = []
    el('previewDialog').close()
  })
  el('previewClose').addEventListener('click', () => el('previewDialog').close())
  bindDialogBackdropClose(el('previewDialog'), () => { state.pendingPreviewSnippets = [] })

  el('conflictUseLatest').addEventListener('click', () => {
    if (!state.pendingConflictSlot) return
    beginRevision(state.pendingConflictSlot)
    teamBackend.ledger.applySnapshot([state.pendingConflictSlot], { reason: 'merge' })
    state.pendingConflictSlot = null
  })
  el('conflictKeepDraft').addEventListener('click', () => {
    el('teamConflictBanner').hidden = true
  })

  el('roleSelect').addEventListener('change', e => {
    state.roleKey = e.target.value
  })
  el('localModelSwitch').addEventListener('change', e => {
    state.hasLocalModel = e.target.checked
    applyLocalModelGate()
  })

  el('policyBtn').addEventListener('click', () => {
    el('policyMode').value = teamTransport.policy.mode
    el('policyAllowOther').checked = teamTransport.policy.allowOtherMemberRevision
    el('policyError').hidden = true
    el('policyDialog').showModal()
  })
  el('policyClose').addEventListener('click', () => el('policyDialog').close())
  el('policyCancelBtn').addEventListener('click', () => el('policyDialog').close())
  bindDialogBackdropClose(el('policyDialog'))
  el('policySaveBtn').addEventListener('click', () => {
    const res = teamTransport.updatePolicy({
      mode: el('policyMode').value,
      allowOtherMemberRevision: el('policyAllowOther').checked
    }, currentActor())
    if (!res.ok) {
      el('policyError').textContent = `${res.code}: ${res.message}`
      el('policyError').hidden = false
      return
    }
    el('policyDialog').close()
    setTeamStatus(`参与策略已更新：${res.policy.mode}`)
  })

  el('themeToggle').addEventListener('click', () => {
    const shell = el('teamShell')
    const dark = shell.dataset.theme === 'dark'
    shell.dataset.theme = dark ? 'light' : 'dark'
    el('themeToggle').textContent = dark ? '深色' : '浅色'
  })

  for (const tab of [el('tabTeam'), el('tabLocal')]) {
    tab.addEventListener('click', () => {
      const target = tab.dataset.show
      document.querySelector('.dualPane').dataset.activeMobile = target
      el('tabTeam').setAttribute('aria-selected', String(target === 'team'))
      el('tabLocal').setAttribute('aria-selected', String(target === 'local'))
    })
  }

  // Expose strictly read-only test hooks for Playwright verification without leaking secrets.
  window.__longeTeamTest = Object.freeze({
    simulateConcurrentRevision(slotId, newBody, editorKey = 'editor') {
      const editor = MEMBER_PROFILES[editorKey] ?? MEMBER_PROFILES.editor
      const prevAllow = teamTransport.policy.allowOtherMemberRevision
      teamTransport.policy.allowOtherMemberRevision = true
      const slot = teamTransport.slots.find(s => s.slotId === slotId)
      const res = teamTransport.revise(slotId, slot.version, newBody, editor)
      teamTransport.policy.allowOtherMemberRevision = prevAllow
      if (res.ok) teamBackend.ledger.applySnapshot([res.slot], { reason: 'merge' })
      return res
    },
    injectTeamEvent(payload) {
      return teamBackend.emitIncomingEvent({
        version: 1,
        authorDisplayName: '外部成员',
        ...payload,
        slotId: payload.slotId || `slot-inj-${Date.now()}`
      })
    },
    getStats() {
      return {
        teamCallCount: teamTransport.calls.length,
        teamCalls: teamTransport.calls.map(c => c.kind),
        localMemoryCount: localTransport.localMemoryQueue.length,
        localAutoTriggerCount: localBackend.autoTriggerCount,
        teamScope: teamBackend.baseScope,
        localScope: localBackend.baseScope
      }
    }
  })

  renderTeamFeed()
  renderLocalFeed()
  applyLocalModelGate()
  el('localTriggerMeta').textContent = `团队事件自动触发本机回合：${localBackend.autoTriggerCount}`
}

wireEvents()
