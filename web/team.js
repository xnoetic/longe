import { createScopedBackend, PUBLIC_MENTION_DISCLOSURE } from './team-ledger.js'

// R-1, R-8..12. The page talks only to its own Host. Team credentials, the
// team listener and model dispatch live outside this document.
const el = id => document.getElementById(id)
function node(tag, text, className) {
  const item = document.createElement(tag)
  if (text != null) item.textContent = text
  if (className) item.className = className
  return item
}
function show(id, value) { el(id).hidden = !value }
function message(id, text) { el(id).textContent = text; show(id, !!text) }
function notice(text = '', error = false) {
  message('notice', text)
  el('notice').toggleAttribute('data-error', error)
}
const errors = {
  INVALID_TARGET: '请从本机应用管理重新打开团队协作。',
  BAD_INPUT: '请检查团队地址、署名和输入内容。',
  BAD_INVITE: '邀请码格式不正确，请复制完整的一次性邀请。',
  INVITE_INVALID: '邀请无效，请向组织者索取新的邀请。',
  FORBIDDEN: '当前成员没有执行此操作的权限。',
  SECRET_UNAVAILABLE: '本机安全存储不可用。请解锁后重试。',
  OUTBOUND_SECRET_BLOCKED: '可能含有密钥或令牌，已拦截。请先移除敏感内容，草稿已保留。',
  LOCAL_MEMORY_LEAK_BLOCKED: '请先移除本机记忆块。没有提交，草稿已保留。',
  UNSANITIZED_SNIPPET: '请先移除本机路径或隐私标记，草稿已保留。',
  UNMATERIALIZED_LOCAL_URI: '请先把本机引用整理为可见的摘录。',
  UNKNOWN_HOST_REFERENCE: '团队引用不存在或不可用。请刷新后核对。',
  MODEL_CHANGED: '本机模型已变更，请刷新并重新选择。',
  MODEL_UNAVAILABLE: '本机模型暂时不可用，草稿已保留。',
  TOO_LONG: '内容超过本机模型的输入上限，请缩短后重试。',
  STALE_SLOT: '团队消息有新版本，请刷新后重新摘入。',
  PREVIEW_EXPIRED: '预览已失效，请重新核对后再提交。',
  PUBLIC_MENTION_REQUIRED: '请以 @team-agent 开头，空一格后输入要公开提问的内容。',
  HOST_CHANGED: '本机团队状态已更改。请重新打开团队协作。',
  STORAGE: '写入状态未确认。请重新打开团队空间后核对。'
}
function describe(e) {
  return errors[e.code] || (e.status === 429 ? '操作太频繁，请稍后重试。' :
    e.status === 401 ? '身份已失效。请重新打开团队空间。' :
      '连接未完成，请核对主机地址和网络后重试。')
}
function problem(code) { return Object.assign(new Error(code), { code }) }

let session = sessionStorage.getItem('longe:session')
let state = null
let latest = null
let active = false
let checking = null
let review = null
let edit = null
let conflict = null
let quote = null
let sending = false
let busy = 0
let refreshing = false
let writeEpoch = 0
let initialData = false
let feedStamp = ''
let pollTimer
let inviteTimer
const selected = new Map()
const hold = new Set()
const model = () => el('model').value || null
const organizer = () => state?.member?.role === 'organizer'
const dirty = () => !!(el('previousDraft').value || el('teamInput').value || el('localInput').value || selected.size || edit || sending || review || quote)

async function api(path, body, context = state?.context) {
  const headers = { 'X-Longe-Client': 'ui' }
  if (session && path !== 'session') headers.Authorization = 'Bearer ' + session
  if (context) headers['X-Longe-Team'] = context
  const options = { headers, credentials: 'omit', redirect: 'error', cache: 'no-store', referrerPolicy: 'no-referrer' }
  if (body !== undefined) {
    options.method = 'POST'
    options.body = JSON.stringify(body)
    headers['Content-Type'] = 'application/json'
  }
  const response = await fetch('/api/' + path, options)
  const result = await response.json()
  if (!response.ok) throw Object.assign(problem(result.code || 'TEAM_UNAVAILABLE'),
    { status: response.status, currentSlot: result.currentSlot })
  return result
}

function channel(scope, allowed) {
  return createScopedBackend({ baseScope: scope, apiClient: async (name, body) => {
    if (!allowed.includes(name)) throw problem('FORBIDDEN')
    const context = state?.context
    try {
      const value = await api('team/' + name, body, context)
      if (!active || state?.context !== context) throw problem('STALE_RESPONSE')
      return value
    } catch (error) {
      if (!active || state?.context !== context) throw problem('STALE_RESPONSE')
      throw error
    }
  } })
}
const team = channel('team', ['snapshot', 'invite', 'revoke', 'policy', 'object', 'decision'])
const local = channel('local', ['quote', 'private', 'preview'])
function action(button, work, status = '正在处理…') {
  button.addEventListener('click', async () => {
    if (hold.has(button)) return
    busy++
    hold.add(button)
    const old = button.textContent
    button.textContent = status
    button.disabled = true
    button.setAttribute('aria-busy', 'true')
    try { await work() }
    catch (e) { failed(e) }
    finally {
      busy--
      hold.delete(button)
      button.textContent = old
      button.disabled = false
      button.removeAttribute('aria-busy')
      sync()
    }
  })
}
function button(label, work) {
  const item = node('button', label, 'secondary')
  item.type = 'button'
  action(item, work)
  return item
}
function ask(title, detail) {
  if (el('ask').open) return Promise.resolve(false)
  message('askTitle', title)
  message('askDetail', detail)
  const dialog = el('ask')
  dialog.returnValue = ''
  dialog.showModal()
  el('askCancel').focus()
  return new Promise(resolve => dialog.addEventListener('close',
    () => resolve(dialog.returnValue === 'confirmed'), { once: true }))
}
el('askAgree').onclick = () => el('ask').close('confirmed')
el('askCancel').onclick = () => el('ask').close()
function dark(flag) {
  document.documentElement.classList.toggle('teamDark', flag)
  el('themeToggle').textContent = flag ? '浅色' : '深色'
  el('themeToggle').setAttribute('aria-pressed', String(flag))
}
dark(matchMedia('(prefers-color-scheme: dark)').matches)
el('themeToggle').onclick = () => dark(!document.documentElement.classList.contains('teamDark'))
function tab(scope, focus = false) {
  el('panes').dataset.activeMobile = scope
  for (const item of el('teamScopes').querySelectorAll('button')) {
    const current = item.dataset.show === scope
    item.setAttribute('aria-selected', String(current))
    item.tabIndex = current ? 0 : -1
    if (focus && current) item.focus()
  }
}
for (const item of el('teamScopes').querySelectorAll('button')) {
  item.onclick = () => tab(item.dataset.show)
  item.onkeydown = event => {
    if (!['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return
    event.preventDefault()
    tab(event.key === 'Home' ? 'team' : event.key === 'End' ? 'local' : item.dataset.show === 'team' ? 'local' : 'team', true)
  }
}
function sync() {
  const allowed = active && initialData
  const drafting = allowed && !!model()
  const disabled = (id, value) => { el(id).disabled = !!value || hold.has(el(id)) }
  disabled('teamSubmitBtn', !allowed || !!checking || !!conflict || !el('teamInput').value.trim() || sending || review)
  disabled('teamInput', !el('teamInput').readOnly && (!allowed || sending))
  disabled('model', !allowed || sending || !!review || (!!edit && !!model()))
  // Preserve drafts for copying even if the local provider disappears mid-edit.
  el('localInput').readOnly = !drafting && !!el('localInput').value
  disabled('localInput', !el('localInput').readOnly && !drafting)
  const feed = el('localFeed')
  if (!feed.querySelector('article')) {
    if (drafting && !feed.firstElementChild)
      feed.append(node('p', '先在这里私聊。要和团队分享时，勾选片段，预览后再提交。', 'emptyCopy'))
    if (!drafting) feed.replaceChildren()
  }
  disabled('localSendBtn', !drafting || !el('localInput').value.trim() || sending)
  disabled('previewSubmitBtn', !drafting || !!checking || !selected.size || sending || review || edit)
  disabled('previewConfirmBtn', !allowed || !review || sending)
  disabled('policySaveBtn', !organizer() || !allowed)
  disabled('people', !organizer() || !allowed)
  disabled('policyBtn', !allowed)
  disabled('disconnect', sending)
  for (const id of ['create', 'host', 'resume', 'forget', 'join']) disabled(id, !state || !!active || busy > 0)
  el('selectedCount').textContent = '已勾选 ' + selected.size + ' 条片段'
  el('teamInput').placeholder = model() ? '写下打算向团队公开的内容' : '@team-agent 空一格后输入公开问题'
  show('publicHint', active)
  el('teamEditingMeta').textContent = !active ? '连接失效 · 仅可复制' : edit ? '修订 v' + edit.version : model() ? '待预览' : '仅可公开 @ 提问'
  show('teamCancelEdit', !!edit)
  show('localDisabledBanner', !drafting)
  el('localDisabledBanner').textContent = el('model').options.length > 1
    ? '选择一个本机模型后才能私聊或整理摘录。'
    : '未配置本机模型，私聊已停用。可在团队公域公开 @ 团队 Agent 提问。'
}
function models(list) {
  const old = model()
  el('model').replaceChildren(new Option('不使用模型', ''))
  for (const item of list) el('model').add(new Option(item.name + ' · ' + item.origin, item.choice))
  if (old && list.some(x => x.choice === old)) el('model').value = old
  show('modelRow', list.length > 0)
  if (old !== model()) {
    if (edit) notice('本机模型已变更，请复制草稿并重新选择。', true)
    feedStamp = ''
  }
  sync()
}
el('model').onchange = () => { feedStamp = ''; updateFeed(); sync() }
function hideInvite() {
  clearTimeout(inviteTimer)
  el('joinAddress').value = el('joinCode').value = ''
  show('inviteBox', false)
}
function failed(e) {
  if (e.code === 'STALE_RESPONSE') return
  if (active && (e.status === 401 || ['TEAM_CHANGED', 'DISCONNECTED', 'REVOKED'].includes(e.code))) {
    active = false
    writeEpoch++
    latest = null
    initialData = false
    checking = review = conflict = quote = null
    if (edit) {
      const prior = team.ledger.getDraft('composer')?.text || ''
      if (el('teamInput').value === edit.original) {
        el('teamInput').value = prior
      } else if (prior) {
        el('previousDraft').value = prior
        show('recoverPrevious', true)
      }
      edit = null
    }
    hideInvite()
    for (const d of document.querySelectorAll('dialog[open]')) d.close()
    team.ledger.applySnapshot([], { reason: 'reset' })
    for (const id of ['teamFeed', 'memberRows', 'memberOptions', 'previewSnippets', 'quoteText', 'conflictDetail'])
      el(id).replaceChildren()
    show('teamConflictBanner', false)
    show('quote', false)
    el('previewBody').value = ''
    el('teamInput').readOnly = el('localInput').readOnly = true
    message('identity', '连接已失效')
    notice('团队连接已失效，公域内容已清除。请先复制未提交的草稿，再断开连接。', true)
    sync()
    // Read-only fields remain selectable even after revocation.
    el('teamInput').disabled = el('localInput').disabled = false
    return
  }
  const text = describe(e)
  if (el('policyDialog').open) message('policyError', text)
  else if (el('members').open) message('memberError', text)
  else if (el('previewDialog').open) message('previewSecretError', text)
  else notice(text, true)
}
function bind(info) {
  state = info
  active = info.connected
  initialData = false
  latest = null
  feedStamp = ''
  writeEpoch++
  show('welcome', !active)
  show('panes', active)
  show('teamScopes', active)
  show('hosted', info.canHost)
  show('saved', !!info.saved)
  if (info.saved) message('savedName', info.saved.teamName + ' · ' + info.saved.displayName + ' · ' + info.saved.teamHostUrl)
  show('onboard', !info.canHost || !info.saved)
  show('createPanel', !info.canHost)
  show('joinPanel', !info.saved)
  show('people', active && organizer())
  for (const id of ['refresh', 'disconnect', 'policyBtn']) show(id, active)
  message('identity', active ? info.member.teamName + ' · ' + info.member.displayName + (organizer() ? ' · 组织者' : ' · 成员') : '')
  el('teamInput').readOnly = el('localInput').readOnly = false
  models(info.models || [])
  tab('team')
  notice()
  sync()
}

function clearDrafts() {
  checking = edit = conflict = review = quote = null
  el('previousDraft').value = ''
  show('recoverPrevious', false)
  selected.clear()
  team.ledger.applySnapshot([], { reason: 'reset' })
  local.ledger.applySnapshot([], { reason: 'reset' })
  for (const id of ['teamInput', 'localInput', 'previewBody', 'inviteCode']) el(id).value = ''
  for (const id of ['quote', 'teamConflictBanner', 'teamSecretBanner']) show(id, false)
  for (const id of ['teamFeed', 'localFeed', 'previewSnippets', 'quoteText', 'memberRows', 'memberOptions', 'conflictDetail']) el(id).replaceChildren()
  hideInvite()
}

for (const mode of ['join', 'create', 'host', 'resume']) {
  action(el(mode), async () => {
    const value = { mode }
    if (mode === 'create' || mode === 'join') value.displayName = el('displayName').value.trim()
    if (mode === 'create') value.teamName = el('teamName').value.trim()
    if (mode === 'join') {
      value.origin = el('origin').value.trim()
      value.invite = el('inviteCode').value.trim()
    }
    try {
      const connected = await api('team/connect', value)
      clearDrafts()
      bind(connected)
      await refresh()
    } catch (e) {
      if (!active) bind(await api('team/status'))
      throw e
    }
  }, '正在连接…')
}
action(el('disconnect'), async () => {
  const reason = dirty() ? '未提交的文字会从此页面清除，请先复制保留。' : '此操作不会删除团队流水。'
  if (!await ask(state.hosting ? '关闭本机团队主机？' : '断开团队连接？',
    reason + (state.hosting ? '其他成员将暂时无法访问本机团队。' : ''))) return
  try { await api('team/disconnect', {}) }
  catch (e) { if (e.code !== 'TEAM_CHANGED') throw e }
  clearDrafts()
  bind(await api('team/status'))
})
action(el('forget'), async () => {
  if (await ask('移除本机连接？', '设备安全存储中的成员凭据将移除。再次加入需要新邀请。'))
    bind(await api('team/forget', {}))
})
window.addEventListener('beforeunload', event => {
  if (dirty()) { event.preventDefault(); event.returnValue = true }
})
window.addEventListener('pagehide', () => {
  clearTimeout(pollTimer)
  hideInvite()
  active = false
  writeEpoch++
})
window.addEventListener('pageshow', e => {
  if (e.persisted && state?.connected) failed(problem('DISCONNECTED'))
})

function updatePolicy() {
  const policy = latest.policy
  const readOnly = !organizer()
  el('policyMode').value = policy.mode
  el('policyAllowOther').checked = policy.allowOtherMemberRevision
  el('rate').value = String(policy.topicRateLimitPerHour)
  for (const id of ['policyMode', 'policyAllowOther', 'rate']) el(id).disabled = readOnly
  const controls = el('memberOptions')
  controls.replaceChildren()
  for (const member of latest.members.filter(m => m.status === 'active')) {
    const option = node('input')
    option.type = 'checkbox'
    option.value = member.memberId
    option.checked = policy.designatedMemberIds.includes(member.memberId)
    option.disabled = readOnly
    const label = node('label')
    label.append(option, document.createTextNode(member.displayName))
    controls.append(label)
  }
  if (readOnly) controls.append(node('p', '由组织者管理指定成员'))
  show('policySaveBtn', !readOnly)
  message('policyError', '')
  policyFields()
}
function policyFields() {
  show('rateRow', el('policyMode').value === 'topic_rate_limit')
  show('designated', el('policyMode').value === 'designated_members')
}
el('policyMode').onchange = policyFields
el('policyBtn').onclick = () => { updatePolicy(); el('policyDialog').showModal() }
for (const id of ['policyClose', 'policyCancelBtn']) el(id).onclick = () => el('policyDialog').close()
action(el('policySaveBtn'), async () => {
  const rate = Number(el('rate').value)
  if (!Number.isInteger(rate) || rate < 1 || rate > 120) {
    message('policyError', '请输入 1 到 120 之间的整数。')
    return
  }
  const members = [...el('memberOptions').querySelectorAll('input:checked')].map(n => n.value)
  if (el('policyMode').value === 'designated_members' && !members.length) {
    message('policyError', '请至少勾选一名成员。')
    return
  }
  await team.apiClient('policy', { mode: el('policyMode').value, allowOtherMemberRevision: el('policyAllowOther').checked,
    topicRateLimitPerHour: rate, designatedMemberIds: members })
  el('policyDialog').close()
  writeEpoch++
  await refresh()
  notice('参与策略已保存。')
}, '正在保存…')

function members() {
  const rows = el('memberRows')
  rows.replaceChildren()
  for (const member of latest.members) {
    const row = node('div')
    const label = member.displayName + ' · ' + (member.status !== 'active' ? '已撤销' :
      member.role === 'organizer' ? '组织者' : '成员')
    row.append(node('span', label))
    if (member.status === 'active' && member.memberId !== state.member.memberId) {
      row.append(button('撤销权限', async () => {
        if (!await ask('撤销 ' + member.displayName + ' 的权限？', '该成员将无法读写团队空间。已提交的记录和署名会保留。')) return
        await team.apiClient('revoke', { memberId: member.memberId })
        writeEpoch++
        await refresh()
        members()
      }))
    }
    rows.append(row)
  }
}
el('people').onclick = () => {
  members()
  hideInvite()
  message('memberError', '')
  el('members').showModal()
}
el('closePeople').onclick = () => el('members').close()
el('members').onclose = hideInvite
action(el('invite'), async () => {
  hideInvite()
  const invitation = await team.apiClient('invite', {})
  if (!el('members').open || !active) return
  show('inviteBox', true)
  el('joinAddress').value = state.member.teamHostUrl
  el('joinCode').value = invitation.inviteCode
  el('expiry').textContent = '有效期至 ' + new Date(invitation.expiresAtUtc).toLocaleTimeString('zh-CN')
  el('joinCode').select()
  inviteTimer = setTimeout(hideInvite, 300000)
}, '正在生成…')

function appendExcerpt(container, snippet, stripped) {
  const card = node('section', null, 'snippetCard')
  const head = node('div', null, 'snippetHead')
  head.append(node('strong', snippet.displayTitle, 'snippetTitle'),
    node('span', snippet.sourceLabel + '（未经主机核验）', 'excerptLabel'))
  card.append(head, node('p', snippet.excerptText, 'snippetText'))
  if (stripped?.length) {
    const fields = { rawUri:'本机引用', sessionId:'会话标识', memoryId:'记忆标识', absolutePath:'本机路径',
      localTags:'标签', sensitivityTag:'敏感等级' }
    card.append(node('p', '已移除' + stripped.map(f => fields[f] || '本机信息').join('、'), 'bubbleMeta'))
  }
  container.append(card)
}
function bubble(author, text) {
  const item = node('article', null, 'bubble')
  const heading = node('div', null, 'bubbleHead')
  heading.append(node('strong', author, 'attributionTag'))
  item.append(heading, node('p', text, 'bubbleBody'))
  return item
}
function beginEdit(slot) {
  team.ledger.saveDraft('composer', { text: el('teamInput').value })
  edit = { slotId: slot.slotId, version: slot.currentVersion, snippets: slot.snippets, original: slot.body }
  conflict = null
  show('teamConflictBanner', false)
  show('teamSecretBanner', false)
  el('teamInput').value = slot.body
  el('teamInput').focus()
  sync()
}
function endEdit() {
  edit = conflict = null
  el('teamInput').value = team.ledger.getDraft('composer')?.text || ''
  team.ledger.clearDraft('revision')
  show('teamConflictBanner', false)
  sync()
}
el('teamCancelEdit').onclick = async () => {
  if (await ask('取消修订？', '原先的新提交草稿会恢复。当前修订文字会清除。')) endEdit()
}
el('conflictKeepDraft').onclick = () => {
  if (!conflict || !edit) return
  edit.version = conflict.currentVersion
  edit.snippets = conflict.snippets
  conflict = null
  show('teamConflictBanner', false)
  sync()
  el('teamInput').focus()
}
el('conflictUseLatest').onclick = async () => {
  if (!conflict || !edit || !await ask('载入最新版本？', '会覆盖当前修订草稿。请先复制你要保留的文字。')) return
  edit.original = conflict.body
  el('teamInput').value = conflict.body
  el('conflictKeepDraft').click()
}
function updateFeed() {
  if (!latest || !active) return
  const slots = team.ledger.snapshot().items
  const stamp = JSON.stringify([slots.map(s => [s.slotId, s.currentVersion]), !!model(), latest.policy.allowOtherMemberRevision])
  if (feedStamp === stamp) return
  feedStamp = stamp
  const list = el('teamFeed')
  const last = list.scrollHeight - list.clientHeight - list.scrollTop < 16
  const top = list.scrollTop
  const focused = document.activeElement?.closest('#teamFeed button')
  const focusIndex = focused && [...list.querySelectorAll('button')].indexOf(focused)
  list.replaceChildren()
  if (!slots.length) list.append(node('p', '还没有公开提交。写好问题并确认后，团队成员会在这里看到。', 'emptyCopy'))
  for (const slot of slots) {
    const item = bubble(slot.attributionLabel, slot.body)
    item.querySelector('.bubbleHead').append(node('time', new Date(slot.updatedAtUtc).toLocaleString('zh-CN'), 'bubbleMeta'))
    for (const excerpt of slot.snippets) appendExcerpt(item, excerpt)
    if (slot.currentVersion > 1) {
      const history = node('details')
      history.append(node('summary', '查看历史版本'))
      for (const version of slot.versions.slice(0, -1)) {
        history.append(node('p', version.editorDisplayName + ' · v' + version.version, 'bubbleMeta'),
          node('p', version.body, 'bubbleBody'))
        for (const excerpt of version.snippets) appendExcerpt(history, excerpt)
      }
      item.append(history)
    }
    if (model()) {
      const actions = node('div', null, 'bubbleActions')
      if (slot.authorMemberId === state.member.memberId || latest.policy.allowOtherMemberRevision) {
        actions.append(button('修订', async () => {
          if (edit) { notice('请先保存或取消当前修订。', true); return }
          beginEdit(slot)
        }))
      }
      actions.append(button('摘入本机私聊', async () => {
        const ref = { slotId: slot.slotId, version: slot.currentVersion }
        const { text } = await local.apiClient('quote', ref)
        quote = ref
        message('quoteText', text)
        show('quote', true)
        tab('local')
        el('localInput').focus()
      }))
      item.append(actions)
    }
    list.append(item)
  }
  list.scrollTop = last ? list.scrollHeight : top
  if (focused) list.querySelectorAll('button')[focusIndex]?.focus({ preventScroll: true })
}
function schedule() {
  clearTimeout(pollTimer)
  if (active) pollTimer = setTimeout(async () => {
    if (!document.hidden && !busy && !document.querySelector('dialog[open]')) {
      try { await refresh(true) } catch (error) { failed(error) }
    }
    schedule()
  }, 5000)
}
async function refresh(background = false) {
  if (!active || background && refreshing) return
  const epoch = writeEpoch
  const stamp = team.ledger.stamp()
  refreshing = true
  try {
    const data = await team.apiClient('snapshot')
    if (!active || epoch !== writeEpoch) return
    if (!team.ledger.applySnapshot(data.feed.slots.map((slot, index) =>
      ({ ...slot, seq: index + 1, version: slot.currentVersion })), { stamp }).applied) return
    const changed = !initialData || JSON.stringify(latest.models) !== JSON.stringify(data.models)
    latest = data
    initialData = true
    if (changed) models(data.models)
    updateFeed()
    sync()
    if (!background) notice()
  } catch (e) {
    if (epoch === writeEpoch) throw e
  } finally {
    refreshing = false
    schedule()
  }
}
action(el('refresh'), () => refresh(), '正在刷新…')

function errorText() {
  return '提交结果暂时无法确认，请先刷新团队流水。草稿仍在，请勿重复提交。'
}
function stopReview() {
  review = null
  el('previewDialog').close()
  el('previewBody').value = ''
  el('previewSnippets').replaceChildren()
  message('previewSecretError', '')
  sync()
}
async function preview(payload, fromSelection = false) {
  if (!active || sending || review || checking) return
  show('teamSecretBanner', false)
  const draft = el('teamInput').value
  const source = edit
  const ids = fromSelection ? [...selected.keys()] : []
  const attempt = {}
  checking = attempt
  sync()
  let data
  try {
    data = await local.apiClient('preview', payload)
    if (!active || checking !== attempt) return
    if (source !== edit || payload.expectedSlotVersion !== edit?.version ||
        payload.model !== model() || conflict || (!fromSelection && el('teamInput').value !== draft) ||
        (fromSelection && (ids.length !== selected.size || ids.some(id => !selected.has(id))))) {
      await team.apiClient('decision', { id: data.id, confirm: false })
      notice('内容已变化，旧预览已取消。请核对后重新预览。', true)
      return
    }
  } finally {
    if (checking === attempt) checking = null
    sync()
  }
  review = { id: data.id, fromSelection, draft }
  el('previewBody').value = data.body
  el('previewSnippets').replaceChildren()
  for (const source of data.sources) appendExcerpt(el('previewSnippets'), source.snippet, source.strippedFields)
  if (edit?.snippets.length) {
    for (const excerpt of edit.snippets) appendExcerpt(el('previewSnippets'), excerpt)
  }
  message('previewSecretError', '')
  message('previewTitle', data.slotId ? '确认修订团队公域的 v' + data.expectedSlotVersion + '？' : '提交至团队公域？')
  el('previewDialog').showModal()
  el('previewCancelBtn').focus()
  sync()
}
action(el('teamSubmitBtn'), async () => {
  const body = el('teamInput').value.trim()
  const mention = !edit && /^@team-agent\s+\S/.test(body)
  if (!model() && !mention) {
    message('teamSecretBanner', errors.PUBLIC_MENTION_REQUIRED)
    el('teamInput').focus()
    return
  }
  try {
    await preview({ model: model(), body, slotId: edit?.slotId, expectedSlotVersion: edit?.version, publicMention: mention })
  } catch (e) {
    if (e.status === 400 || e.code === 'PUBLIC_MENTION_REQUIRED') message('teamSecretBanner', describe(e))
    else throw e
  }
}, '正在检查…')

async function cancelReview() {
  if (!review || sending) return
  const { id } = review
  stopReview()
  try { await team.apiClient('decision', { id, confirm: false }) }
  catch (error) { if (error.code !== 'PREVIEW_EXPIRED') failed(error) }
}
for (const id of ['previewCancelBtn', 'previewClose']) el(id).onclick = cancelReview
el('previewDialog').oncancel = e => { e.preventDefault(); cancelReview() }
el('previewDialog').onclick = e => {
  if (e.target !== el('previewDialog')) return
  const r = el('previewDialog').getBoundingClientRect()
  if (e.clientX < r.left || e.clientX > r.right || e.clientY < r.top || e.clientY > r.bottom) cancelReview()
}
action(el('previewConfirmBtn'), async () => {
  if (!review || sending) return
  const request = review
  const key = team.ledger.registerSendKey(request.id, { revision: edit?.version })
  const context = state.context
  writeEpoch++
  sending = true
  sync()
  let accepted = false
  try {
    const slot = await team.apiClient('decision', { id: request.id, confirm: true })
    if (!active || state.context !== context) return
    accepted = true
    team.ledger.finishSend(key)
    stopReview()
    if (request.fromSelection) {
      for (const entry of selected.values()) entry.checked = false
      selected.clear()
      tab('team')
    } else if (el('teamInput').value === request.draft) {
      if (edit) endEdit()
      else { el('teamInput').value = ''; team.ledger.clearDraft('composer') }
    }
    try {
      await refresh()
      notice('已提交 · ' + slot.attributionLabel)
      el('teamFeed').scrollTop = el('teamFeed').scrollHeight
    } catch (error) {
      if (error.status === 401 || error.code === 'TEAM_CHANGED') failed(error)
      else notice('提交已确认，流水暂未刷新。', true)
    }
  } catch (error) {
    stopReview()
    const unsure = !error.status || error.status >= 500
    team.ledger.finishSend(key, unsure)
    if (error.status === 409 && error.code === 'SLOT_VERSION_CONFLICT' && edit &&
        error.currentSlot?.slotId === edit.slotId) {
      conflict = error.currentSlot
      el('conflictTitle').textContent = '已有人修订到 v' + conflict.currentVersion + '，你的文字已保留'
      el('conflictDetail').textContent = conflict.attributionLabel + '\n' + conflict.body
      show('teamConflictBanner', true)
      el('conflictKeepDraft').focus()
      return
    }
    if (accepted || unsure) notice(accepted ? '提交已确认，请刷新。' : errorText(), true)
    else failed(error)
  } finally { sending = false; sync() }
}, '正在提交…')

el('teamInput').oninput = () => {
  team.ledger.saveDraft(edit ? 'revision' : 'composer', { text: el('teamInput').value })
  message('teamSecretBanner', '')
  sync()
}
el('localInput').oninput = () => {
  local.ledger.saveDraft('composer', { text: el('localInput').value })
  sync()
}
function dropQuote() {
  quote = null
  show('quote', false)
  el('quoteText').textContent = ''
}
el('dropQuote').onclick = dropQuote
function addPrivate(author, text) {
  const seq = local.ledger.snapshot().highWaterSeq + 1
  const id = crypto.randomUUID()
  local.ledger.applySnapshot([{ id, seq, author, text }])
  const item = bubble(author, text)
  const checkbox = node('input')
  checkbox.type = 'checkbox'
  checkbox.onchange = () => {
    if (checkbox.checked) selected.set(id, checkbox)
    else selected.delete(id)
    sync()
  }
  const label = node('label', null, 'selectSnippetLabel')
  label.append(checkbox, document.createTextNode('勾选片段'))
  item.append(label)
  el('localFeed').querySelector('.emptyCopy')?.remove()
  el('localFeed').append(item)
  el('localFeed').scrollTop = el('localFeed').scrollHeight
}
action(el('localSendBtn'), async () => {
  if (!active || !model()) return
  const input = el('localInput').value
  const ref = quote
  const choice = model()
  const key = local.ledger.registerSendKey(crypto.randomUUID(), {})
  try {
    const reply = await local.apiClient('private', { choice, text: input, quotedSlot: ref?.slotId, quotedVersion: ref?.version })
    if (!active || model() !== choice) return
    if (ref === quote) dropQuote()
    if (input === el('localInput').value) {
      el('localInput').value = ''
      local.ledger.clearDraft('composer')
    }
    addPrivate('我的输入', input)
    addPrivate('本机模型', reply.text)
    notice()
  } finally { local.ledger.finishSend(key) }
}, '正在生成…')
action(el('previewSubmitBtn'), async () => {
  const choice = model()
  if (!choice || !active || !selected.size) return
  const items = local.ledger.snapshot().items.filter(s => selected.has(s.id))
  if (items.length > 16 || items.some(row => row.text.length > 8000)) {
    notice('每次最多选择 16 条、每条最多 8,000 个字符。未截断你的文字。', true)
    return
  }
  const snippets = items.map(row => ({ displayTitle: row.author + ' · 第 ' + row.seq + ' 条', excerptText: row.text }))
  const { text } = await local.apiClient('private', { choice, text: items.map(row => row.text).join('\n\n'), organize: true })
  if (!active || choice !== model() || !items.every(s => selected.has(s.id)) || selected.size !== items.length) {
    notice('选择已变化，请重新整理。', true)
    return
  }
  await preview({ model: choice, body: text, snippets }, true)
}, '本机整理中…')

async function start() {
  const ticket = new URLSearchParams(location.hash.slice(1)).get('ticket')
  if (ticket !== null) {
    history.replaceState(null, '', '/team')
    session = (await api('session', { ticket })).session
    sessionStorage.setItem('longe:session', session)
  }
  if (!session) throw problem('INVALID_TARGET')
  bind(await api('team/status'))
  if (active) await refresh()
}
for (const id of ['teamFeed', 'localFeed']) el(id).tabIndex = 0
el('publicHint').textContent = PUBLIC_MENTION_DISCLOSURE
sync()
start().catch(failed)
