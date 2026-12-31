// M3 #48, Host S-10, Workbench R-15. Standalone OS window controller for detached views.
// Explicit phase machine: attaching -> active -> (closed | revoked). First terminal reason wins.
// Never persists user drafts, message text, paths or credentials in browser storage.
import { brief, userActed } from './storage.js'
import { relayWiring } from './wiring.js'
const el = id => document.getElementById(id)
const kindLabels = {
  application: '应用',
  session: '会话',
  tools: '工具与轨迹',
  review: '待审操作',
  tutorial: '教程'
}
const taskPhases = {
  accepted: '已受理',
  running: '运行中',
  waiting: '等待决定',
  stopping: '停止中',
  completed: '已完成',
  declined: '未采纳',
  failed: '执行失败',
  stopped: '已终止',
  interrupted: '已中断'
}
const eventLabels = {
  accepted: '任务与来源',
  running: '开始执行',
  grant: '授权范围',
  revoke: '已撤回授权',
  access: '访问模式',
  actionReview: '待批准操作',
  actionApproved: '已批准操作',
  actionDenied: '已拒绝操作',
  modelIntent: '准备模型请求',
  dispatch: '发出请求',
  settled: '用量',
  tool: '工具请求',
  toolStarted: '开始读取',
  toolResult: '材料来源',
  toolInterrupted: '读取已中断',
  plan: '待确认计划',
  approvedPlan: '已接受计划',
  revisePlan: '要求修改计划',
  question: '向用户提问',
  answered: '用户已回答',
  retry: '重试或切换',
  turnCheckpoint: '分段检查点',
  review: '文档提案',
  confirmed: '已记录文档决定',
  approved: '已批准',
  intent: '准备写入',
  issuing: '提交文档',
  published: '已发布文档',
  receipt: '发布回执',
  declined: '未采纳',
  answer: '完成回复',
  stopping: '停止中',
  stopped: '已终止',
  failed: '执行失败',
  interrupt: '执行中断'
}

function node(tag, text, cls) {
  const item = document.createElement(tag)
  if (text != null) item.textContent = text
  if (cls) item.className = cls
  return item
}

function currentHelpState() {
  const reader = el('helpReader')
  const topic = reader?.dataset.view === 'intro' ? 'cover' :
    (reader?.querySelector('#helpReading article:not([hidden])')?.id?.slice('guide'.length).toLowerCase() || 'start')
  const pressed = reader?.querySelector('#guideLesson [data-gap][aria-pressed="true"]')
  const gap = (topic === 'lesson' || topic === 'terms') && pressed ? Number(pressed.dataset.gap) : null
  return { topic, gap }
}

export async function startDetachedWindow({
  viewId, api, getToken, message, failure, applicationDocument, wiring, present, dismissAuthority, changes, storage, captureNote, getDark, syncTheme, setDark, onUnauthorized
}) {
  const root = el('layout')
  root.classList.add('detachedWindow')
  el('gate').hidden = true
  root.hidden = false
  for (const id of ['rail', 'navGrip', 'sideGrip', 'sideHead', 'sideChoices', 'workbar', 'desk', 'horizon', 'terrain', 'leaveFocus', 'projectPanelTriggers', 'projectPanel'])
    if (el(id)) el(id).hidden = true
  el('detachedBar').hidden = false

  // Explicit lifecycle phase machine matching Formal.Views.ViewPhase plus setup/teardown sub-phases:
  // attaching -> loadingPrefs -> openingApp -> active -> (failed | revoked) -> closing -> closed
  let phase = 'attaching'
  let view = null
  let payload = null
  let wired = null
  let port = null
  let bindHandler = null
  let pollTimer = null
  let autoReviewOpened = false
  let returning = false
  let flushWaiter = null
  let draftPresence = null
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
  let verifying = null
  let verifyAgain = false
  let inspectorEpoch = 0
  let inspectorFlight = null
  let inspectorQueued = false
  let lastInspectorSig = ''
  let unsubStorage = null
  const networkAbort = new AbortController()
  const ownerToken = {}
  const isLive = () => phase === 'attaching' || phase === 'loadingPrefs' || phase === 'openingApp' || phase === 'active'
  const isAttachedLive = () => phase === 'loadingPrefs' || phase === 'openingApp' || phase === 'active'
  const isTerminal = () => phase === 'failed' || phase === 'revoked' || phase === 'closing' || phase === 'closed'

  function applyTheme() {
    const dark = getDark()
    root.classList.toggle('dark', dark)
    const btn = el('detachedTheme')
    const label = dark ? '切换浅色模式' : '切换深色模式'
    btn.title = label
    btn.setAttribute('aria-label', label)
    btn.querySelector('use').setAttribute('href', dark ? '#i-sun' : '#i-moon')
    if (port && phase === 'active')
      port.postMessage({ preferences: { ...(view?.objectKind === 'session' ? { chrome: 0 } : {}), theme: dark ? 'dark' : 'light' } })
  }
  el('detachedTheme').onclick = () => { setDark(!getDark()); applyTheme() }
  applyTheme()

  // S-19 / R-22. This window's top bar also says, in words, that developer mode is on.
  // Reading it never waits on the view itself; the badge follows the owner's switch in any window.
  function readDeveloper() {
    api('developer').then(mode => { el('detachedDeveloper').hidden = mode?.enabled !== true }).catch(() => {})
  }
  readDeveloper()

  function showBanner(text) {
    const banner = el('detachedBanner')
    banner.textContent = text
    banner.hidden = !text
  }

  function updateIdentity(v, projectName = null, sessionTitle = null) {
    el('detachedTitle').textContent = v.objectKind === 'tutorial' ? '帮助与教程' : v.appName
    const kind = el('detachedKind')
    kind.textContent = kindLabels[v.objectKind] || v.objectKind
    kind.hidden = false
    const scope = el('detachedScope')
    const scopeText = projectName ? projectName : (v.workspace ? '工作区 ' + v.workspace.slice(0, 6) : '')
    scope.textContent = scopeText
    scope.hidden = !scopeText
    const gen = el('detachedGen')
    gen.textContent = v.generation > 0 ? '第 ' + v.generation + ' 代' : ''
    gen.hidden = !(v.generation > 0)
    const parts = []
    if (scopeText) parts.push(scopeText)
    if (sessionTitle) parts.push(sessionTitle)
    else parts.push(v.objectKind === 'tutorial' ? '帮助与教程' : v.appName)
    parts.push(kindLabels[v.objectKind] || '独立窗口')
    document.title = parts.join(' · ') + ' · Longe Host'
  }

  function cleanup() {
    networkAbort.abort()
    clearInterval(pollTimer)
    pollTimer = null
    inspectorEpoch++
    inspectorQueued = false
    dismissAuthority(ownerToken)
    if (bindHandler) {
      window.removeEventListener('message', bindHandler)
      bindHandler = null
    }
    wired?.leave()
    wired = null
    if (port) {
      try { port.close() } catch { /* already closed */ }
      port = null
    }
    if (unsubStorage) {
      unsubStorage()
      unsubStorage = null
    }
    storage.dispose?.()
    window.removeEventListener('focus', onFocus)
    changes.onmessage = null
    if (draftPresence) { draftPresence.release(); draftPresence = null }
  }

  function revoke(reasonText) {
    if (isTerminal()) return
    phase = 'revoked'
    if (port) {
      try { port.postMessage({ stopped: true }) } catch { /* already closed */ }
    }
    cleanup()
    el('reattachView').disabled = true
    showBanner(reasonText)
    for (const btn of el('detachedInspector').querySelectorAll('button')) btn.disabled = true
  }

  onUnauthorized?.(() => revoke('宿主连接已结束。请复制未保存的内容后重新打开。'))

  function sendCloseKeepalive(reason) {
    const token = getToken()
    if (!token) return
    try {
      fetch('/api/views/' + encodeURIComponent(viewId) + '/close', {
        method: 'POST',
        keepalive: true,
        credentials: 'omit',
        headers: {
          'X-Longe-Client': 'ui',
          Authorization: 'Bearer ' + token,
          'Content-Type': 'application/json'
        },
        body: JSON.stringify({ reason })
      }).catch(() => {})
    } catch { /* unload best-effort */ }
  }

  async function closeAndExit(reason, reattach) {
    if (phase === 'closing' || phase === 'closed') return
    // D-127, R-103. Flush any pending draft before tearing down the detached iframe (bounded 300ms / 1500ms if actively saving).
    if (port && isLive()) {
      await new Promise(resolve => {
        let done = false
        const finish = () => { if (!done) { done = true; clearTimeout(t); flushWaiter = null; resolve() } }
        let t = setTimeout(finish, 300)
        flushWaiter = {
          finish,
          ack() { if (!done) { clearTimeout(t); t = setTimeout(finish, 1500) } }
        }
        try { port.postMessage({ flushDraft: 1 }) } catch { finish() }
      })
    }
    if (reattach && view && isLive()) {
      const target = {
        appKey: view.appKey,
        objectKind: view.objectKind,
        objectId: view.objectId,
        workspace: view.workspace,
        gap: view.gap
      }
      // Before the reader is on screen it holds defaults, not the chapter this window was opened for.
      if (view.objectKind === 'tutorial' && el('helpReader').open) {
        const live = currentHelpState()
        target.objectId = live.topic
        target.gap = live.gap
      }
      changes.postMessage({ type: 'reattach', view: target })
    }
    const shouldNotifyHost = isLive()
    phase = 'closing'
    cleanup()
    try {
      if (shouldNotifyHost) await api('views/' + encodeURIComponent(viewId) + '/close', { reason }).catch(() => {})
    } finally {
      phase = 'closed'
    }
    window.close()
  }

  el('reattachView').onclick = () => {
    if (isTerminal()) return
    // Until it is attached, this window does not know which view to hand back. The click waits for that.
    if (phase === 'attaching') returning = true
    else if (isAttachedLive()) closeAndExit('reattached', true)
  }
  el('closeView').onclick = () => closeAndExit('window_closed', false)
  window.addEventListener('pagehide', () => {
    const shouldClose = isLive()
    if (!isTerminal()) phase = 'closed'
    cleanup()
    if (shouldClose) sendCloseKeepalive('window_closed')
  }, { once: true })

  async function verifyLiveGeneration() {
    if (phase !== 'active' || !view || view.objectKind === 'tutorial') return true
    // Asked again during a read: that answer may be older than the change, so it is read once more.
    if (verifying) { verifyAgain = true; return verifying }
    verifying = (async () => {
      try {
        let state
        do {
          verifyAgain = false
          state = await api('state')
        } while (verifyAgain && phase === 'active')
        if (phase !== 'active') return false
        const app = state.applications.find(a => a.key === view.appKey)
        if (!app || !app.running || app.installation.state !== 'active' || app.installation.generation !== view.generation) {
          revoke('应用已停止或版本已改变。当前独立窗口的权限已撤销，迟到操作不会生效。未保存的内容仍可复制，请回到主窗口重新打开。')
          return false
        }
        return true
      } catch (error) {
        if (error.code === 'UNAUTHORIZED') {
          revoke('宿主连接已结束。请复制未保存的内容后重新打开。')
          return false
        }
        return true
      }
    })().finally(() => { verifying = null })
    return verifying
  }

  async function serviceCall(path, operation, input) {
    if (phase !== 'active' || !payload) throw failure('DENIED')
    return api(path, { key: view.appKey, generation: view.generation, token: payload.token, operation, input })
  }

  function renderInspector(force = false) {
    if (phase !== 'active' || !view || !payload) return Promise.resolve()
    if (inspectorFlight) {
      inspectorQueued = true
      return inspectorFlight
    }
    const run = async () => {
      const epoch = ++inspectorEpoch
      const container = el('detachedInspector')
      let s
      try {
        s = await serviceCall('service', 'snapshot', { session: view.objectId, after: 0 })
      } catch (error) {
        if (phase !== 'active' || epoch !== inspectorEpoch) return
        if (error.code === 'DENIED' || error.code === 'STALE') {
          revoke('应用已停止或版本已改变。当前独立窗口的权限已撤销，迟到操作不会生效。')
          return
        }
        showBanner(message(error.code))
        return
      }
      if (phase !== 'active' || epoch !== inspectorEpoch) return
      const projectLabel = s.tutorial ? '练习项目' : (s.project || null)
      updateIdentity(view, projectLabel, s.title || '会话')

      const events = (s.history || []).filter(entry => eventLabels[entry.item?.kind])
      const sig = JSON.stringify([
        projectLabel, s.title, s.orphan, s.phase, s.label, s.task, s.pending, s.busy, s.seq,
        events.length, events.at(-1)?.seq
      ])
      if (force || sig !== lastInspectorSig) {
        lastInspectorSig = sig
        const header = node('section', null, 'inspectorSummary')
        const meta = node('div', null, 'inspectorMeta')
        const phaseName = s.orphan ? '上次执行已中断' : (taskPhases[s.phase] || '空闲')
        const facts = node('div', null, 'inspectorFacts')
        for (const part of [
          projectLabel || (s.workspace ? '工作区 ' + s.workspace.slice(0, 6) : '未关联项目'),
          '状态：' + phaseName,
          s.label ? '模型：' + s.label : '',
          s.task ? '任务 ' + s.task.slice(0, 8) : ''
        ].filter(Boolean)) {
          facts.append(node('span', part, 'inspectorFact'))
        }
        meta.append(
          node('h2', s.title || '新会话'),
          facts,
          node('p', '关闭此独立窗口只解除订阅，不会停止任务或停用应用。', 'inspectorHint')
        )
        const controls = node('div', null, 'inspectorControls')
        const refreshBtn = node('button', '刷新状态', 'secondary')
        refreshBtn.type = 'button'
        refreshBtn.onclick = () => renderInspector(true)
        controls.append(refreshBtn)

        if ((s.pending === 'plan' || s.pending === 'document' || s.pending === 'action') && s.task) {
          const reviewBtn = node('button', s.pending === 'plan' ? '审阅计划' : s.pending === 'action' ? '审阅操作' : '审阅文档修改', 'primary')
          reviewBtn.type = 'button'
          reviewBtn.onclick = () => openTrustedReview(s)
          controls.append(reviewBtn)
        } else if (s.pending === 'question' && s.task) {
          meta.append(node('p', '当前任务正在等待回答，请在会话窗口中回复。', 'inspectorHint'))
        }
        if (s.busy && s.task && s.phase !== 'stopping') {
          const stopBtn = node('button', '请求停止任务', 'secondary remove')
          stopBtn.type = 'button'
          stopBtn.onclick = async () => {
            if (phase !== 'active') return
            stopBtn.disabled = true
            try {
              await serviceCall('service', 'stop', { session: view.objectId, task: s.task })
              if (phase !== 'active') return
              changes.postMessage('sessions')
              await renderInspector(true)
            } catch (error) {
              if (phase === 'active') {
                stopBtn.disabled = false
                showBanner(message(error.code))
              }
            }
          }
          controls.append(stopBtn)
        }
        header.append(meta, controls)

        const ledger = node('section', null, 'inspectorLedger')
        ledger.append(node('h3', '任务、工具与审批记录（共 ' + events.length + ' 条）'))
        if (!events.length) {
          ledger.append(node('p', '当前会话暂无工具调用或待审操作。', 'inspectorEmpty'))
        } else {
          const list = node('ol', null, 'inspectorList')
          for (const entry of events) {
            const item = entry.item
            const li = node('li', null, 'inspectorRow')
            const head = node('div', null, 'inspectorRowHead')
            head.append(...[
              node('span', '#' + entry.seq, 'mono'),
              node('strong', eventLabels[item.kind]),
              item.step ? node('span', item.step, 'mono muted') : null,
              item.code ? node('span', item.code, 'viewChip') : null
            ].filter(Boolean))
            li.append(head)
            if (item.text) li.append(node('p', item.text))
            if (item.document) {
              li.append(node('p', '文档目标：' + item.document.target + ' · 状态：' + item.document.state + ' · 操作号 ' + item.document.id, 'mono'))
            }
            if (item.usage) {
              li.append(node('p', '用量：输入 ' + item.usage.input + ' / 输出 ' + item.usage.output, 'mono'))
            }
            list.append(li)
          }
          ledger.append(list)
        }
        container.replaceChildren(header, ledger)
      }

      if (s.busy && !pollTimer) pollTimer = setInterval(() => { renderInspector() }, 450)
      else if (!s.busy && pollTimer) { clearInterval(pollTimer); pollTimer = null }

      if (view.objectKind === 'review' && !autoReviewOpened && (s.pending === 'plan' || s.pending === 'document' || s.pending === 'action') && s.task) {
        autoReviewOpened = true
        openTrustedReview(s)
      }
    }
    inspectorFlight = run().finally(() => {
      inspectorFlight = null
      if (inspectorQueued && phase === 'active') {
        inspectorQueued = false
        renderInspector()
      }
    })
    return inspectorFlight
  }

  async function openTrustedReview(s) {
    if (phase !== 'active' || !s?.pending || !s?.task) return
    const ok = await present({
      owner: ownerToken,
      view: 'review',
      session: view.objectId,
      task: s.task,
      pageName: view.appName + ' · 独立窗口',
      snapshot: (after = 0) => serviceCall('service', 'snapshot', { session: view.objectId, after }),
      call: (method, args = {}) => serviceCall(method === 'picker' ? 'picker' : 'authority', method, args)
    })
    if (phase === 'active') {
      if (ok) changes.postMessage('sessions')
      await renderInspector()
    }
  }

  function onFocus() {
    if (phase !== 'active') return
    verifyLiveGeneration().then(live => {
      if (live && (view?.objectKind === 'tools' || view?.objectKind === 'review')) renderInspector()
    })
  }
  window.addEventListener('focus', onFocus)
  // S-27. This window has no settings page, so it offers the check alone.
  unsubStorage = storage.subscribe(next => {
    if (port && phase === 'active' && view?.objectKind === 'session') port.postMessage({ storage: brief(next, false) })
  })
  changes.onmessage = event => {
    if (isTerminal()) return
    if (event.data?.type === 'storage') { storage.accept(event.data.snapshot); return }
    if (event.data === 'developer') return readDeveloper()
    if (phase !== 'active') return
    if (event.data === 'sessions') {
      if (view?.objectKind === 'session' && port) port.postMessage({ selection: { action: 'refresh' } })
      else if (view?.objectKind === 'tools' || view?.objectKind === 'review') renderInspector()
      return
    }
    if (event.data === 'preferences') {
      api('preferences').then(next => {
        if (isTerminal()) return
        if (next.themeMode) syncTheme?.(next.themeMode)
        applyTheme()
      }).catch(() => {})
      return
    }
    if (event.data === 'changed') verifyLiveGeneration()
  }

  // Step 1: Attach to Host view registration (pending -> active).
  try {
    view = await api('views/' + encodeURIComponent(viewId) + '/attach', {})
  } catch (error) {
    if (isTerminal()) return
    let info = null
    try { info = await api('views/' + encodeURIComponent(viewId)) } catch { /* unknown id */ }
    if (isTerminal()) return
    if (info) updateIdentity(info)
    phase = info?.phase === 'revoked' ? 'revoked' : 'failed'
    cleanup()
    el('reattachView').disabled = true
    showBanner(info?.phase === 'revoked'
      ? '应用已停止或版本已改变，旧视图已撤销且不能复活。请从主窗口重新打开。'
      : message(error.code || 'NO_VIEW'))
    return
  }

  if (phase !== 'attaching') return // Closed or revoked meanwhile.
  updateIdentity(view)
  if (returning) return closeAndExit('reattached', true)

  phase = 'loadingPrefs'
  let prefs = { revision: 0, showTutorial: false }
  try { prefs = await api('preferences') } catch { /* defaults */ }
  if (phase !== 'loadingPrefs') return
  document.documentElement.dataset.tutorial = String(!!prefs.showTutorial)
  window.dispatchEvent(new CustomEvent('longe:preferences', { detail: prefs }))

  // Step 2: Mount the detached view surface according to its verified objectKind.
  if (view.objectKind === 'tutorial') {
    phase = 'active'
    if (returning) return closeAndExit('reattached', true)
    el('surface').hidden = true
    el('detachedInspector').hidden = true
    window.dispatchEvent(new CustomEvent('longe:open-help', {
      detail: { topic: view.objectId, gap: view.gap, standalone: true }
    }))
    return
  }

  phase = 'openingApp'
  try {
    payload = await api('open/' + view.appKey)
  } catch (error) {
    if (phase === 'openingApp') revoke('应用已停止或版本已改变。当前独立窗口无法连接，请回到主窗口核对。')
    return
  }
  if (phase !== 'openingApp') return
  if (payload.generation !== view.generation) {
    revoke('应用版本已改变（第 ' + view.generation + ' 代已失效）。请回到主窗口重新打开。')
    return
  }

  phase = 'active'
  if (returning) return closeAndExit('reattached', true)

  if (view.objectKind === 'tools' || view.objectKind === 'review') {
    el('surface').hidden = true
    el('detachedInspector').hidden = false
    await renderInspector(true)
    return
  }

  // Application or Session detached iframe view.
  el('detachedInspector').hidden = true
  el('surface').hidden = false
  const frame = node('iframe')
  frame.setAttribute('sandbox', 'allow-scripts')
  frame.referrerPolicy = 'no-referrer'
  frame.title = view.appName
  const pane = node('section', null, 'appPane')
  pane.id = 'detached-pane'
  pane.dataset.slot = 'main'
  pane.setAttribute('aria-label', view.appName)
  const conflictBanner = node('div', null, 'draftConflict')
  conflictBanner.setAttribute('role', 'status')
  conflictBanner.hidden = true
  const nonce = crypto.randomUUID().replaceAll('-', '')
  draftPresence = holdDraftPresence(view.appKey)

  function showDetachedConflict(conflict) {
    const text = Object.values(conflict?.fields || {}).filter(v => typeof v === 'string' && v).join('\n\n')
    const mkBtn = (label, fn, cls) => {
      const b = node('button', label, cls)
      b.type = 'button'
      b.onclick = fn
      return b
    }
    const copyBtn = mkBtn('复制草稿', async () => {
      if (!text) return
      try { await navigator.clipboard.writeText(text); copyBtn.textContent = '已复制草稿' }
      catch { showBanner('复制失败，请恢复到编辑区后手动复制。') }
    }, 'secondary')
    const applyBtn = mkBtn('恢复到编辑区', () => {
      conflictBanner.hidden = true
      conflictBanner.replaceChildren()
      port?.postMessage({ applyGenericDraft: true })
    }, 'primary')
    const discardBtn = mkBtn('放弃草稿', () => {
      conflictBanner.hidden = true
      conflictBanner.replaceChildren()
      port?.postMessage({ discardGenericDraft: true })
    }, 'secondary')
    const actions = node('div', null, 'draftConflictActions')
    actions.append(applyBtn, copyBtn, discardBtn)
    conflictBanner.replaceChildren(
      node('p', '检测到此前未保存的草稿，但正式内容已在别处更新。未覆盖当前正式内容。'),
      actions
    )
    conflictBanner.hidden = false
  }

  bindHandler = event => {
    if (phase !== 'active' || port || event.source !== frame.contentWindow ||
      event.origin !== 'null' || event.data?.hello !== nonce) return
    window.removeEventListener('message', bindHandler)
    bindHandler = null
    const channel = new MessageChannel()
    port = channel.port1
    port.onmessage = async ({ data }) => {
      if (phase !== 'active') return
      if (data?.flushAck != null) { flushWaiter?.ack(); return }
      if (data?.flushReply != null) { flushWaiter?.finish(); return }
      if (data?.draftState) return
      if (data?.draftConflict && typeof data.draftConflict === 'object') { showDetachedConflict(data.draftConflict); return }
      if (data?.blank === true) return
      if (data?.desk === 'agents' && view.objectKind === 'session') { changes.postMessage({ type: 'desk', name: 'agents' }); return }
      const reply = result => { if (phase === 'active' && port) port.postMessage({ id: data.id, ...result }) }
      const wiringReply = result => {
        if (result?.error === 'DENIED') verifyLiveGeneration()
        reply(result)
      }
      if (relayWiring(wired, data, wiringReply)) return
      if (!Number.isSafeInteger(data?.id)) return
      const operation = data.operation
      if (operation === 'storage') {
        if (view.objectKind !== 'session' || data.text !== 'recheck' || !userActed()) return reply({ error: 'DENIED' })
        try { reply({ value: brief(await storage.recheck(), false) }) }
        catch (error) { reply({ error: error.code || 'OFFLINE' }) }
        return
      }
      // R-87. Applications open in the main window; a window on its own has no place to show one.
      if (operation === 'openReference')
        return reply({ value: { ok: false, code: 'DETACHED_WINDOW', message: '请回到主窗口点击这个指针。' } })
      if (operation === 'noteCapture') {
        if (view.objectKind !== 'session' || phase !== 'active' || !captureNote) return reply({ error: 'DENIED' })
        const sId = data.text?.session, seq = data.text?.answerSeq
        if (typeof sId !== 'string' || !/^[a-f0-9]{32}$/.test(sId) || !Number.isSafeInteger(seq) || seq <= 0)
          return reply({ error: 'BAD_INPUT' })
        try { reply({ value: await captureNote(sId, seq) }) }
        catch (error) { reply({ error: error.code || 'UNAVAILABLE', ...(typeof error.detail === 'string' && error.detail ? { detail: error.detail } : {}) }) }
        return
      }
      if (operation === 'service' || operation === 'authority') {
        if (!payload.capabilities.includes('sessions@1')) return reply({ error: 'DENIED' })
        const op = data.text, input = data.revision
        const sessionId = input?.session
        const valid = typeof sessionId === 'string' && /^[a-f0-9]{32}$/.test(sessionId)
        if (operation === 'authority') {
          if ((!valid && op !== 'taskBoardAuth') || document.querySelector('dialog[open]') ||
              !['taskBoardAuth', 'materials', 'model', 'models', 'editor', 'review', 'publication', 'project', 'access', 'material', 'file', 'export', 'agent', 'resourceGrant', 'resourceRevoke', 'resourceWriteGrant', 'resourceWriteRevoke', 'resourceWriteReview'].includes(op))
            return reply({ error: 'DENIED' })
          const r = frame.getBoundingClientRect()
          const at = input.anchor
          const anchor = at && ['left', 'top', 'right', 'bottom'].every(k => Number.isFinite(at[k]))
            ? {
                left: Math.max(r.left, Math.min(r.right, r.left + at.left)),
                right: Math.max(r.left, Math.min(r.right, r.left + at.right)),
                top: Math.max(r.top, Math.min(r.bottom, r.top + at.top)),
                bottom: Math.max(r.top, Math.min(r.bottom, r.top + at.bottom))
              }
            : null
          try {
            const value = await present({
              owner: ownerToken,
              view: op,
              session: sessionId,
              task: input.task,
              material: input.material,
              anchor,
              pageName: view.appName + ' · 独立窗口',
              snapshot: op === 'taskBoardAuth'
                ? () => serviceCall('service', 'taskBoard', { action: 'snapshot' })
                : (after = 0) => serviceCall('service', 'snapshot', { session: sessionId, after }),
              call: (method, args = {}) => serviceCall(method === 'picker' ? 'picker' : 'authority', method, args)
            })
            if (phase === 'active' && !['export', 'material', 'file'].includes(op)) changes.postMessage('sessions')
            reply({ value })
          } catch (error) { reply({ error: error.code || 'DENIED' }) }
          return
        }
        if (!valid && !['list', 'search', 'skills', 'organization', 'memoryList', 'memorySave', 'memoryDelete', 'memoryMaintain', 'taskBoard'].includes(op)) return reply({ error: 'DENIED' })
        if (op === 'pending') return reply({ value: null })
        if (!['list', 'search', 'organize', 'organization', 'fork', 'reference', 'create', 'snapshot', 'draft', 'attach', 'detach', 'attachment', 'erase', 'lookup',
          'submit', 'steer', 'void', 'stop', 'answer', 'output', 'compress', 'reconcile', 'reattach', 'resourceState', 'resourceWriteState', 'skills', 'files', 'find',
          'memoryList', 'memorySave', 'memoryDelete', 'memoryMaintain', 'taskBoard'].includes(op)) return reply({ error: 'DENIED' })
        try {
          const value = await serviceCall('service', op, input)
          if (phase === 'active' && op === 'snapshot' && sessionId === view.objectId) {
            updateIdentity(view, value.tutorial ? '练习项目' : (value.project || null), value.title || '会话')
          }
          if (phase === 'active' && ['create', 'draft', 'attach', 'detach', 'erase', 'submit', 'steer', 'fork', 'organize', 'organization', 'stop', 'answer', 'taskBoard'].includes(op))
            if (op !== 'taskBoard' || input?.action !== 'snapshot') changes.postMessage('sessions')
          reply({ value })
        } catch (error) {
          if (error.code === 'DENIED' || error.code === 'STALE') verifyLiveGeneration()
          reply({ error: error.code || 'DENIED', ...(typeof error.info === 'string' && error.info ? { detail: error.info } : {}) })
        }
        return
      }
      if (operation === 'network') {
        const destination = data.text
        const opts = data.revision ?? {}
        const allowedKeys = new Set(['path', 'query', 'method', 'body', 'contentType', 'account'])
        if (typeof destination !== 'string' || !destination || !opts || typeof opts !== 'object' || Array.isArray(opts) ||
            Object.keys(opts).some(k => !allowedKeys.has(k)))
          return reply({ error: 'BAD_INPUT', detail: message('BAD_INPUT') })
        const { path, query = null, method = 'GET', body = null, contentType = null, account = null } = opts
        if (typeof path !== 'string' || !path || typeof method !== 'string' ||
            (body !== null && typeof body !== 'string') ||
            (contentType !== null && typeof contentType !== 'string') ||
            (account !== null && (typeof account !== 'string' || !account)) ||
            (query !== null && (typeof query !== 'object' || Array.isArray(query))))
          return reply({ error: 'BAD_INPUT', detail: message('BAD_INPUT') })
        const reqBody = { key: view.appKey, generation: view.generation, token: payload.token, destination, path, method }
        if (query !== null) reqBody.query = query
        if (body !== null) reqBody.body = body
        if (contentType !== null) reqBody.contentType = contentType
        if (account !== null) reqBody.account = account
        const timer = AbortSignal.timeout(35000)
        const combined = AbortSignal.any([networkAbort.signal, timer])
        try {
          const authToken = getToken()
          const headers = { 'X-Longe-Client': 'ui', 'Content-Type': 'application/json' }
          if (authToken) headers.Authorization = 'Bearer ' + authToken
          const resp = await fetch('/api/network/request', {
            method: 'POST', credentials: 'omit', redirect: 'error', cache: 'no-store',
            headers, body: JSON.stringify(reqBody), signal: combined
          })
          const val = await resp.json()
          if (phase !== 'active') return
          if (!resp.ok) {
            const code = val?.code || 'NETWORK_UNREACHABLE'
            if (code === 'NETWORK_CANCELLED' || code === 'DENIED') verifyLiveGeneration()
            if (code === 'ACCOUNT_SIGNIN_REQUIRED') {
              changes.postMessage('accounts')
              port?.postMessage({ accountChanged: true })
            }
            return reply({ error: code, detail: message(code) })
          }
          reply({ value: val })
        } catch {
          if (phase !== 'active') return
          const code = networkAbort.signal.aborted ? 'NETWORK_CANCELLED' : timer.aborted ? 'NETWORK_TIMEOUT' : 'OFFLINE'
          reply({ error: code, detail: message(code) })
        }
        return
      }
      if (operation === 'accountStatus') {
        const slot = data.text
        if (typeof slot !== 'string' || !slot)
          return reply({ error: 'BAD_INPUT', detail: message('BAD_INPUT') })
        try {
          const val = await api('accounts/status', { key: view.appKey, generation: view.generation, token: payload.token, slot })
          if (phase === 'active') reply({ value: val })
        } catch (error) {
          if (phase !== 'active') return
          const code = error.code || 'DENIED'
          if (code === 'NETWORK_CANCELLED' || code === 'DENIED') verifyLiveGeneration()
          reply({ error: code, detail: message(code) })
        }
        return
      }
      if (operation === 'draft.read' || operation === 'draft.write' || operation === 'draft.clear') {
        if (phase !== 'active') return reply({ error: 'DENIED' })
        const opName = operation.slice(6)
        if (opName === 'write' && typeof data.text !== 'string') return reply({ error: 'BAD_INPUT' })
        try {
          if (opName === 'read' && await isAppOpenElsewhere(view.appKey, draftPresence?.ready)) {
            if (phase === 'active') reply({ value: { exists: false, payload: null, updatedAt: null } })
            return
          }
          const val = await api('draft', {
            key: view.appKey, generation: view.generation, token: payload.token,
            operation: opName, payload: opName === 'write' ? data.text : null
          })
          if (phase === 'active') reply({ value: val })
        } catch (error) {
          if (phase !== 'active') return
          if (error.code === 'DENIED') verifyLiveGeneration()
          reply({ error: error.code || 'UNAVAILABLE' })
        }
        return
      }
      if (!['data.read', 'data.write'].includes(operation)) return reply({ error: 'DENIED' })
      const edit = operation === 'data.write'
        ? { text: data.text, revision: data.revision, generation: view.generation }
        : null
      if (edit && (typeof edit.text !== 'string' || edit.text.length > 24000 || !Number.isSafeInteger(edit.revision)))
        return reply({ error: 'BAD_INPUT' })
      try {
        const value = await api('call', { key: view.appKey, generation: view.generation, token: payload.token, operation, edit })
        reply({ value })
        // R-46. The desk in the main window shows what was just stored.
        if (edit) changes.postMessage({ type: 'saved', key: view.appKey })
      } catch (error) {
        if (error.code === 'DENIED' || error.code === 'STALE') verifyLiveGeneration()
        reply({ error: error.code || 'DENIED' })
      }
    }
    frame.contentWindow.postMessage({ bind: nonce }, '*', [channel.port2])
    // R-36. A page in its own window answers and calls like one in the main window.
    if (payload.wired) wired = wiring.attend({ key: view.appKey, generation: view.generation, token: payload.token },
      request => port?.postMessage({ request }))
    if (view.objectKind === 'session') {
      port.postMessage({ preferences: { chrome: 0, theme: getDark() ? 'dark' : 'light', showTutorial: !!prefs.showTutorial,
        sendShortcut: prefs.sendShortcut === 'mod-enter' ? 'mod-enter' : 'enter', chatWidth: prefs.chatWidth === 'wide' ? 'wide' : 'standard' } })
      if (storage.current) port.postMessage({ storage: brief(storage.current, false) })
      port.postMessage({ selection: { action: 'open', session: view.objectId } })
    }
  }
  window.addEventListener('message', bindHandler)
  let frameLoads = 0
  frame.addEventListener('load', () => {
    if (++frameLoads <= 1 || phase !== 'active') return
    wired?.leave()
    wired = null
    if (port) {
      try { port.close() } catch { /* already closed */ }
      port = null
    }
  })
  frame.srcdoc = applicationDocument(payload.html, nonce, false, false, view.objectKind === 'session')
  pane.append(conflictBanner, frame)
  el('surface').replaceChildren(pane)
}
