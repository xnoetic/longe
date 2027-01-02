// M3 #48 / #50 / #51, Host S-10 / S-11, Workbench R-15 / R-17 / S-31 / S-32.
// Standalone OS window controller for detached views with trusted review context,
// original-operation-only reconciliation (D-25), D-72 layout safety, and D-77 last-window leave.
import { brief, userActed } from './storage.js'
import { relayWiring } from './wiring.js'
import { clampBoundsToDisplays, currentDisplays, applyWindowBounds, renderLeaveDialog, stopListedTask } from './layout-recovery.js'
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

// S-31. Snapshots contain at most one page and may omit drafts. Follow the Host's
// cursor, not the number of visible rows. Stop at the first observed head so an
// active task cannot keep a refresh spinning. Polls then need just the new tail.
export function inspectorReader(snapshot) {
  let through = 0
  const events = []
  return async () => {
    let state = await snapshot(through)
    const head = state.seq
    while (true) {
      if (!Number.isSafeInteger(state.through) || state.through < through || (state.through === through && through < head)) {
        throw Object.assign(new Error('STALE'), { code: 'STALE' })
      }
      for (const entry of state.history || []) {
        if (Object.hasOwn(eventLabels, entry.item?.kind)) events.push(entry)
      }
      through = state.through
      if (through >= head) return { state, events }
      state = await snapshot(through)
    }
  }
}

export async function startDetachedWindow({
  viewId, api, getToken, message, failure, applicationDocument, wiring, drafts, present, dismissAuthority, runGitHubActionBridge, githubMergeCheck, changes, storage, captureNote, copyGeneratedUi, uiStyles, getDark, syncTheme, setDark, onUnauthorized
}) {
  const root = el('layout')
  root.classList.add('detachedWindow')
  el('gate').hidden = true
  root.hidden = false
  for (const id of ['rail', 'navGrip', 'sideGrip', 'sideHead', 'workbar', 'desk', 'horizon', 'terrain', 'leaveFocus', 'projectPanelTriggers', 'projectPanel'])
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
  // R-103. Share the tab's revision guard, dirty tracking and close decision.
  const draftPage = { get port() { return port } }
  let flushing = false
  window.__longeFlushDrafts = async () => {
    const result = await drafts.askPageFlush(draftPage)
    return result.saved || !result.hasUnsaved
  }
  let verifying = null
  let verifyAgain = false
  let inspectorEpoch = 0
  let inspectorFlight = null
  let inspectorQueued = false
  let lastInspectorSig = ''
  let visibleHistory = 240
  let unsubStorage = null
  let presenceId = null
  let activeReview = null
  let leaveDialog = null
  let checkingClose = false
  let lastProjectLabel = ''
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

  function showBanner(text) {
    const banner = el('detachedBanner')
    banner.textContent = text
    banner.hidden = !text
  }

  function updateIdentity(v, projectName = null, sessionTitle = null) {
    if (projectName) lastProjectLabel = projectName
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

  function cleanup(keepDraftStatus = false) {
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
    if (port && !keepDraftStatus) {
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
    draftPage.draftPresence?.release()
  }

  function revoke(reasonText) {
    if (isTerminal()) return
    phase = 'revoked'
    draftPage.expired = true
    if (port) {
      try { port.postMessage({ stopped: true }) } catch { /* already closed */ }
    }
    if (leaveDialog?.open) { leaveDialog.close(); leaveDialog.remove(); leaveDialog = null }
    // R-3 revokes every application operation immediately. Keep only the
    // draft status channel so a last edit in the stopped page can be copied.
    cleanup(true)
    el('reattachView').disabled = true
    showBanner(reasonText)
    for (const btn of el('detachedInspector').querySelectorAll('button')) btn.disabled = true
  }

  function ensureVisibleBounds() {
    const displays = currentDisplays()
    const raw = {
      x: Number.isFinite(window.screenX) ? window.screenX : 0,
      y: Number.isFinite(window.screenY) ? window.screenY : 0,
      width: window.outerWidth || window.innerWidth || 880,
      height: window.outerHeight || window.innerHeight || 640
    }
    const clamped = clampBoundsToDisplays(raw, displays)
    if (clamped && (clamped.x !== raw.x || clamped.y !== raw.y || clamped.width !== raw.width || clamped.height !== raw.height)) {
      applyWindowBounds(clamped, displays)
    }
  }

  function sendPresenceCloseKeepalive() {
    const token = getToken()
    if (!token || !presenceId) return
    const id = presenceId
    presenceId = null
    try {
      fetch('/api/windows/close', {
        method: 'POST',
        keepalive: true,
        credentials: 'omit',
        headers: {
          'X-Longe-Client': 'ui',
          Authorization: 'Bearer ' + token,
          'Content-Type': 'application/json'
        },
        body: JSON.stringify({ windowId: id })
      }).catch(() => {})
    } catch { /* unload best-effort */ }
  }

  function registerPresence() {
    return api('windows/register?kind=detached', {})
      .then(res => {
        if (isTerminal() && res?.windowId) {
          presenceId = res.windowId
          sendPresenceCloseKeepalive()
          return
        }
        presenceId = res?.windowId || null
      })
      .catch(() => { /* presence check is best-effort */ })
  }
  const registration = registerPresence()
  window.addEventListener('resize', ensureVisibleBounds)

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
    if (flushing) return
    flushing = true
    const result = await drafts.askPageFlush(draftPage, { closing:true })
    flushing = false
    if (!result.saved && result.hasUnsaved) {
      drafts.confirmDraftLoss(draftPage, result, () => finishClose(reason, reattach))
      return
    }
    await finishClose(reason, reattach)
  }

  async function finishClose(reason, reattach) {
    if (phase === 'closing' || phase === 'closed') return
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
    const closingPresence = presenceId
    presenceId = null
    phase = 'closing'
    window.removeEventListener('resize', ensureVisibleBounds)
    if (leaveDialog?.open) { leaveDialog.close(); leaveDialog.remove(); leaveDialog = null }
    cleanup()
    try {
      if (closingPresence) await api('windows/close', { windowId: closingPresence }).catch(() => {})
      if (shouldNotifyHost) await api('views/' + encodeURIComponent(viewId) + '/close', { reason }).catch(() => {})
    } finally {
      phase = 'closed'
    }
    window.close()
  }

  async function requestCloseView(reattach = false) {
    if (phase === 'closing' || phase === 'closed' || leaveDialog?.open || checkingClose) return
    if (phase === 'revoked' || phase === 'failed') return closeAndExit('window_closed', false)
    // D-77 / R-17 / S-32: when closing the LAST open window while tasks are running/pending/unresolved,
    // list them and allow leaving directly (tasks continue and remain inspectable on reopen).
    // Closing a non-last window unsubscribes immediately with zero prompt.
    checkingClose = true
    try {
      await registration
      const qs = 'windowId=' + encodeURIComponent(presenceId || '') + '&workspace=' + encodeURIComponent(view?.workspace || '')
      const summary = await api('windows/leave-summary?' + qs)
      if (isTerminal()) return
      if (reattach) {
        if (summary?.hasMainWindow) return closeAndExit('reattached', true)
        showBanner('主窗口已关闭。请先重新打开主窗口，或点「关闭视图」离开。')
        return
      }
      const hasItems = (summary?.running?.length || 0) + (summary?.pending?.length || 0) + (summary?.unresolved?.length || 0) > 0
      if (summary?.isLastWindow && hasItems) {
        leaveDialog = renderLeaveDialog({
          node,
          summary,
          onLeave: () => { leaveDialog = null; closeAndExit('window_closed', false) },
          onStay: () => { leaveDialog = null },
          resolveWorkspaceLabel: ws => (ws && view?.workspace && ws === view.workspace ? (lastProjectLabel || '当前工作区') : ''),
          canStop: item => item.id === view?.objectId,
          onStopTask: async item => {
            if (!view || item.id !== view.objectId) throw failure('STALE')
            const result = await stopListedTask(item, input => serviceCall('service', 'stop', input))
            changes.postMessage('sessions')
            if (view.objectKind === 'tools' || view.objectKind === 'review') await renderInspector(true)
            return result
          }
        })
        return
      }
    } catch {
      // A failed read cannot block closing, but must not lose a view being handed back.
      if (reattach) {
        showBanner('未能确认主窗口是否打开，当前视图已保留。')
        return
      }
    } finally { checkingClose = false }
    await closeAndExit('window_closed', false)
  }

  el('reattachView').onclick = () => {
    if (isTerminal()) return
    // Until it is attached, this window does not know which view to hand back. The click waits for that.
    if (phase === 'attaching') returning = true
    else if (isAttachedLive()) requestCloseView(true)
  }
  el('closeView').onclick = () => { requestCloseView() }
  window.addEventListener('pagehide', () => {
    const shouldClose = isLive()
    if (shouldClose && port) {
      try { port.postMessage({ flushDraft: 0 }) } catch { /* best effort during unload */ }
    }
    if (!isTerminal()) phase = 'closed'
    window.removeEventListener('resize', ensureVisibleBounds)
    cleanup()
    sendPresenceCloseKeepalive()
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

  const readInspector = inspectorReader(after => serviceCall('service', 'snapshot', { session: view.objectId, after }))

  function renderInspector(force = false) {
    if (phase !== 'active' || !view || !payload) return Promise.resolve()
    if (inspectorFlight) {
      inspectorQueued = true
      return inspectorFlight
    }
    const run = async () => {
      const epoch = ++inspectorEpoch
      const container = el('detachedInspector')
      let s, events
      try {
        ({ state: s, events } = await readInspector())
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

      const unresolved = Array.isArray(s.unresolved) ? s.unresolved : []
      // S-31: dismiss a stale trusted approval sheet immediately when write capability is revoked or the wait ends.
      if (activeReview) {
        if (activeReview.kind === 'document' && s.editor !== 'enabled') {
          dismissAuthority(ownerToken)
          showBanner('文档编辑能力已撤下，旧批准已不可用；读取与对话仍可继续。')
        } else if (!s.busy || activeReview.kind !== s.pending || activeReview.task !== s.task) {
          dismissAuthority(ownerToken)
          showBanner('当前待审操作已不再等待决定，请核对下方最新状态与回执。')
        }
      }
      const usageTotals = events.reduce((acc, entry) => {
        if (entry.item?.kind === 'settled' && entry.item.usage) {
          acc.count++
          acc.input += entry.item.usage.input || 0
          acc.output += entry.item.usage.output || 0
        }
        return acc
      }, { count: 0, input: 0, output: 0 })
      const planLabel = s.pending === 'projectPlan' ? '待确认计划契约'
        : s.pending === 'projectPlanAmend' ? '待确认计划修订'
        : s.pending === 'plan' ? '待确认计划'
        : s.activePlan ? '已锁定计划 #' + s.activePlan.planSeq
        : events.some(e => e.item.task === s.task && e.item.kind === 'approvedPlan') ? '已接受计划'
        : '未生成计划'
      const currentAction = s.pending === 'action'
        ? s.action || events.findLast(e => e.item.task === s.task && e.item.kind === 'actionReview')?.item.text
        : null
      const targetLabel = currentAction || s.pendingProjectPlan?.draft?.goal || s.document?.target ||
        s.target || unresolved[0]?.target || s.activePlan?.goal || '无目标文件'
      const opLabel = unresolved.length ? '待核对操作号 ' + unresolved.map(u => u.id).join('、')
        : s.document?.id ? s.document.id + '（' + s.document.state + '）'
        : s.pending === 'action' ? '待批准工具操作'
        : s.pending ? '等待 ' + s.pending + ' 决定'
        : '无活跃操作'
      const editorLabel = s.editor === 'enabled' ? '已启用'
        : s.editor === 'disabled' ? '已撤下（保留读取与对话）'
        : s.editor === 'absent' ? '未安装（保留读取与对话）'
        : '不可用'
      const toolStateLabel = unresolved.length ? '结果未知，待按原操作号核对'
        : s.orphan ? '上次执行已中断'
        : s.pending === 'action' ? '等待批准工具调用'
        : s.pending === 'document' ? '等待批准文档写入'
        : s.pending === 'plan' || s.pending === 'projectPlan' || s.pending === 'projectPlanAmend' ? '等待确认计划'
        : s.phase === 'stopping' ? '停止中（等待执行者确认）'
        : s.phase === 'stopped' ? '已终止'
        : s.busy ? '执行中'
        : '空闲'
      const usageLabel = usageTotals.count > 0
        ? `已结算 ${usageTotals.count} 次 · 输入 ${usageTotals.input} / 输出 ${usageTotals.output}`
        : '暂无用量记录'

      const reviewable = s.pending === 'plan' || s.pending === 'projectPlan' || s.pending === 'projectPlanAmend' || s.pending === 'document' || s.pending === 'action'
      const sig = JSON.stringify([
        projectLabel, s.title, s.orphan, s.phase, s.label, s.destination, s.task, s.pending, s.busy, s.seq,
        s.editor, s.target, s.action, s.document?.id, s.document?.state, unresolved.map(u => [u.id, u.state]),
        events.length, events.at(-1)?.seq, usageTotals.count, usageTotals.input, usageTotals.output
      ])
      if (force || sig !== lastInspectorSig) {
        lastInspectorSig = sig
        const header = node('section', null, 'inspectorSummary')
        header.setAttribute('aria-label', '受信审阅信息')
        const headRow = node('div', null, 'inspectorHead')
        const titleGroup = node('div', null, 'inspectorTitleGroup')
        const phaseName = s.orphan ? '上次执行已中断' : (taskPhases[s.phase] || '空闲')
        const statusTone = s.pending || unresolved.length ? 'waiting'
          : (s.orphan || s.phase === 'stopped' || s.phase === 'stopping') ? 'stopped'
          : s.busy ? 'running' : 'idle'
        const facts = node('div', null, 'inspectorFacts')
        const statusFact = node('span', null, 'inspectorFact')
        const dot = node('span', null, 'inspectorStatusDot')
        dot.dataset.tone = statusTone
        dot.setAttribute('aria-hidden', 'true')
        statusFact.append(dot, document.createTextNode('状态：' + phaseName))
        facts.append(statusFact)
        for (const part of [
          projectLabel || (s.workspace ? '当前工作区' : '未关联项目'),
          s.label ? '模型：' + s.label : ''
        ].filter(Boolean)) {
          facts.append(node('span', '·', 'inspectorSep'), node('span', part, 'inspectorFact'))
        }
        titleGroup.append(node('h2', s.title || '新会话'), facts)

        const controls = node('div', null, 'inspectorControls')
        const refreshBtn = node('button', '刷新状态', 'ghost')
        refreshBtn.type = 'button'
        refreshBtn.onclick = () => renderInspector(true)
        controls.append(refreshBtn)

        const footHints = []
        if (s.busy && s.task) {
          if (s.phase === 'stopping') {
            const stoppingBtn = node('button', '停止中…', 'secondary')
            stoppingBtn.type = 'button'
            stoppingBtn.disabled = true
            controls.append(stoppingBtn)
          } else {
            const stopBtn = node('button', '请求停止任务', 'remove')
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
        }
        if (reviewable && s.task) {
          const canReviewDoc = s.pending !== 'document' || s.editor === 'enabled'
          if (canReviewDoc) {
            const label = s.pending === 'plan' || s.pending === 'projectPlan' || s.pending === 'projectPlanAmend'
              ? '审阅计划'
              : s.pending === 'action' ? '审阅操作' : '审阅文档修改'
            const reviewBtn = node('button', label, 'primary')
            reviewBtn.type = 'button'
            reviewBtn.onclick = () => openTrustedReview(s)
            controls.append(reviewBtn)
          } else {
            footHints.push('文档编辑能力已撤下，旧写入批准不可用；读取和对话仍可继续。')
          }
        } else if (s.pending === 'question' && s.task) {
          footHints.push('当前任务正在等待回答，请在会话窗口中回复。')
        }
        headRow.append(titleGroup, controls)

        const sourceParts = []
        for (const raw of [view.appName, s.label, s.destination]) {
          for (const seg of String(raw || '').split(' · ').map(x => x.trim()).filter(Boolean)) {
            if (sourceParts.at(-1) !== seg) sourceParts.push(seg)
          }
        }
        const trustedGrid = node('dl', null, 'inspectorGrid')
        for (const [k, v, wide] of [
          ['来源', sourceParts.join(' · ') || view.appName, true],
          ['工作区', projectLabel || (s.workspace ? '当前工作区' : '未关联项目'), false],
          ['目标', targetLabel, false],
          ['计划', planLabel, false],
          ['操作', opLabel, false],
          ['工具状态', toolStateLabel, false],
          ['编辑能力', editorLabel, false],
          ['用量提示', usageLabel, true]
        ]) {
          const field = node('div', null, wide ? 'inspectorField wide' : 'inspectorField')
          field.append(node('dt', k), node('dd', v, k === '操作' ? 'mono' : ''))
          trustedGrid.append(field)
        }

        const foot = node('div', null, 'inspectorFoot')
        foot.append(node('p', '关闭此独立窗口只解除订阅，不停止任务、不批准、不重试。应用内容不能替代本受信区域的确认。', 'inspectorHint'))
        for (const extra of footHints) foot.append(node('p', extra, 'inspectorHint'))
        header.append(headRow, trustedGrid, foot)

        const nodes = [header]
        // S-31 / D-25: lost replies remain explicitly unknown until checked by original operation ID only.
        if (unresolved.length) {
          const card = node('section', null, 'inspectorUnknown')
          card.setAttribute('role', 'alert')
          card.append(
            node('h3', '写入结果待核对（' + unresolved.length + ' 项）'),
            node('p', '批准后可能已写入但回信丢失。刷新、重开、迟到拒绝或其他请求的成功回执都不能消除未知状态；请仅按原操作号查证，切勿换号或重试写入。')
          )
          const ul = node('ul', null, 'inspectorUnknownList')
          for (const op of unresolved) {
            ul.append(node('li', `操作号 ${op.id} · 目标 ${op.target} · 状态 ${op.state}`, 'mono'))
          }
          const reconcileBtn = node('button', '按原操作号核对', 'primary')
          reconcileBtn.type = 'button'
          reconcileBtn.disabled = !!s.busy
          reconcileBtn.onclick = async () => {
            if (phase !== 'active') return
            reconcileBtn.disabled = true
            try {
              await serviceCall('service', 'reconcile', { session: view.objectId, expected: s.seq })
              if (phase !== 'active') return
              changes.postMessage('sessions')
              await renderInspector(true)
            } catch (error) {
              if (phase === 'active') {
                reconcileBtn.disabled = false
                showBanner(message(error.code))
              }
            }
          }
          card.append(ul, reconcileBtn)
          nodes.push(card)
        }

        const ledger = node('section', null, 'inspectorLedger')
        const ledgerHead = node('div', null, 'inspectorLedgerHead')
        const visibleEvents = events.slice(-visibleHistory)
        ledgerHead.append(
          node('h3', '任务、工具与审批记录'),
          node('span', (events.length > visibleEvents.length ? '最近 ' + visibleEvents.length + ' 条 · ' : '') + '共 ' + events.length + ' 条', 'inspectorLedgerCount')
        )
        ledger.append(ledgerHead)
        if (!events.length) {
          ledger.append(node('p', '当前会话暂无工具调用或待审操作。', 'inspectorEmpty'))
        } else {
          if (events.length > visibleEvents.length) {
            const earlier = node('button', '查看更早记录', 'ghost')
            earlier.type = 'button'
            earlier.onclick = () => {
              visibleHistory += 240
              renderInspector(true)
            }
            ledgerHead.append(earlier)
          }
          const list = node('ol', null, 'inspectorList')
          for (const entry of visibleEvents) {
            const item = entry.item
            const li = node('li', null, 'inspectorRow')
            const head = node('div', null, 'inspectorRowHead')
            let stepEl = null
            if (item.step) {
              const shortStep = String(item.step).replace(/\/[a-f0-9]{16,}$/i, '')
              stepEl = node('span', shortStep, 'inspectorRowStep')
              stepEl.title = item.step
            }
            head.append(...[
              node('span', '#' + entry.seq, 'inspectorRowSeq'),
              node('strong', eventLabels[item.kind]),
              stepEl,
              item.code ? node('span', item.code, 'inspectorRowCode') : null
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
        nodes.push(ledger)
        container.replaceChildren(...nodes)
      }

      if (s.busy && !pollTimer) pollTimer = setInterval(() => { renderInspector() }, 450)
      else if (!s.busy && pollTimer) { clearInterval(pollTimer); pollTimer = null }

      if (view.objectKind === 'review' && !autoReviewOpened && reviewable && s.task) {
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
    activeReview = { kind: s.pending, task: s.task }
    try {
      const ok = await present({
        owner: ownerToken,
        view: 'review',
        session: view.objectId,
        task: s.task,
        pageName: view.appName + ' · 独立窗口',
        snapshot: (after = 0) => serviceCall('service', 'snapshot', { session: view.objectId, after }),
        call: (method, args = {}) => serviceCall(method === 'picker' ? 'picker' : method === 'externalAgUiList' ? 'service' : 'authority', method, args)
      })
      if (phase === 'active') {
        if (ok) changes.postMessage('sessions')
        await renderInspector()
      }
    } finally {
      activeReview = null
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
    if (event.data === 'appUiStyles') { uiStyles.read(); return }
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
  ensureVisibleBounds()
  phase = 'loadingPrefs'
  if (returning) {
    returning = false
    await requestCloseView(true)
    if (phase !== 'loadingPrefs') return
  }
  let prefs = { revision: 0, showTutorial: false }
  try { prefs = await api('preferences') } catch { /* defaults */ }
  if (phase !== 'loadingPrefs') return
  document.documentElement.dataset.tutorial = String(!!prefs.showTutorial)
  window.dispatchEvent(new CustomEvent('longe:preferences', { detail: prefs }))

  // Step 2: Mount the detached view surface according to its verified objectKind.
  if (view.objectKind === 'tutorial') {
    phase = 'active'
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

  // D-151. An application in its own window opens in the style the owner chose for it.
  const stylePage = { appId: '', uiStyle: 'qingliu', get port() { return phase === 'active' ? port : null } }
  if (view.objectKind === 'application') {
    try {
      const [state] = await Promise.all([api('state'), uiStyles.read()])
      stylePage.appId = state.applications.find(a => a.key === view.appKey)?.id || ''
    } catch { /* The window opens in the default style. */ }
    if (phase !== 'openingApp') return
    uiStyles.pages.add(stylePage)
  }

  phase = 'active'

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
  Object.assign(draftPage, {
    key: view.appKey, name: view.appName, conflictBanner,
    lease: { key: view.appKey, generation: view.generation, token: payload.token },
    draftPresence: drafts.holdDraftPresence(view.appKey)
  })

  bindHandler = event => {
    if (phase !== 'active' || port || event.source !== frame.contentWindow ||
      event.origin !== 'null' || event.data?.hello !== nonce) return
    window.removeEventListener('message', bindHandler)
    bindHandler = null
    const channel = new MessageChannel()
    port = channel.port1
    port.onmessage = async ({ data }) => {
      if (phase === 'revoked' && (data?.draftState || data?.flushReply != null || data?.flushAck != null)) {
        drafts.draftMessage(draftPage, data)
        return
      }
      if (phase !== 'active') return
      if (drafts.draftMessage(draftPage, data)) return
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
      if (operation === 'setUiStyle') {
        if (!userActed()) return reply({ error: 'DENIED', detail: message('DENIED') })
        try { reply({ value: await uiStyles.save(stylePage, data.text?.style) }) }
        catch (error) { reply({ error: error.code || 'UNAVAILABLE', detail: message(error.code || 'UNAVAILABLE') }) }
        return
      }
      // R-87. Applications open in the main window; a window on its own has no place to show one.
      if (operation === 'openReference')
        return reply({ value: { ok: false, code: 'DETACHED_WINDOW', message: '请回到主窗口点击这个指针。' } })
      if (operation === 'surfaceCopy') {
        const current=()=>view.objectKind==='session' && phase==='active' && data.text?.session===view.objectId
        if (!current() || !copyGeneratedUi || !navigator.userActivation?.isActive) return reply({error:'DENIED'})
        try { reply({value:await copyGeneratedUi(data.text,current)}) }
        catch (error) { reply({error:error.code||'UNAVAILABLE'}) }
        return
      }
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
              !['externalAgUi', 'taskBoardAuth', 'materials', 'model', 'models', 'editor', 'review', 'publication', 'project', 'access', 'material', 'file', 'export', 'agent', 'resourceGrant', 'resourceRevoke', 'resourceWriteGrant', 'resourceWriteRevoke', 'resourceWriteReview'].includes(op))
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
              call: (method, args = {}) => serviceCall(method === 'picker' ? 'picker' : method === 'externalAgUiList' ? 'service' : 'authority', method, args)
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
          const value = await drafts.trackDraftWrite(draftPage, op, input, serviceCall('service', op, input))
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
        const allowedKeys = new Set(['path', 'query', 'method', 'body', 'contentType', 'account', 'ifNoneMatch', 'queryId', 'variables'])
        if (typeof destination !== 'string' || !destination || !opts || typeof opts !== 'object' || Array.isArray(opts) ||
            Object.keys(opts).some(k => !allowedKeys.has(k)))
          return reply({ error: 'BAD_INPUT', detail: message('BAD_INPUT') })
        const { path, query = null, method = 'GET', body = null, contentType = null, account = null, ifNoneMatch = null, queryId = null, variables = null } = opts
        if (typeof path !== 'string' || !path || typeof method !== 'string' ||
            (body !== null && typeof body !== 'string') ||
            (contentType !== null && typeof contentType !== 'string') ||
            (account !== null && (typeof account !== 'string' || !account)) ||
            (ifNoneMatch !== null && typeof ifNoneMatch !== 'string') ||
            (queryId !== null && (typeof queryId !== 'string' || !queryId)) ||
            (variables !== null && (typeof variables !== 'object' || Array.isArray(variables))) ||
            (query !== null && (typeof query !== 'object' || Array.isArray(query))))
          return reply({ error: 'BAD_INPUT', detail: message('BAD_INPUT') })
        const reqBody = { key: view.appKey, generation: view.generation, token: payload.token, destination, path, method }
        if (query !== null) reqBody.query = query
        if (body !== null) reqBody.body = body
        if (contentType !== null) reqBody.contentType = contentType
        if (account !== null) reqBody.account = account
        if (ifNoneMatch !== null) reqBody.ifNoneMatch = ifNoneMatch
        if (queryId !== null) reqBody.queryId = queryId
        if (variables !== null) reqBody.variables = variables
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
        try {
          reply({ value: await drafts.draftOperation(draftPage, data) })
        } catch (error) {
          if (phase !== 'active') return
          if (error.code === 'DENIED') verifyLiveGeneration()
          reply({ error: error.code || 'UNAVAILABLE' })
        }
        return
      }
      if (['githubAction', 'githubReconcile', 'githubPending', 'githubMergeCheck', 'githubOpenUrl'].includes(operation)) {
        // R-115. Write records name repositories and accounts; only the bundled GitHub page may ask for them.
        let owner = null
        try {
          const state = await api('state')
          owner = state.bundled?.some(item => item.key === view.appKey) && state.applications.find(a => a.key === view.appKey)
        } catch {}
        if (phase !== 'active') return
        if (owner?.id !== 'ai.longe.github') return reply({ error: 'DENIED', detail: message('DENIED') })
      }
      if (operation === 'githubOpenUrl') {
        if (!userActed()) return reply({ error: 'DENIED', detail: message('DENIED') })
        const url = typeof data.text === 'string' ? data.text.trim() : ''
        if (!/^https:\/\/github\.com\//.test(url) || url.length > 2048)
          return reply({ error: 'BAD_INPUT', detail: message('BAD_INPUT') })
        try {
          const val = await api('calendar/vibe/open', { url })
          if (phase === 'active') reply({ value: val })
        } catch (error) {
          if (phase === 'active') reply({ error: error.code || 'UNAVAILABLE', detail: message(error.code || 'UNAVAILABLE') })
        }
        return
      }
      if (operation === 'githubAction') {
        try {
          const value = await runGitHubActionBridge(view.appKey, view.generation, payload.token, data.text, data.revision, networkAbort.signal)
          if (phase === 'active') reply({ value })
        } catch (error) {
          if (phase !== 'active') return
          const code = error.code || 'BAD_INPUT'
          reply({ error: code, detail: error.detail || message(code), info: error.info })
        }
        return
      }
      if (operation === 'githubReconcile') {
        const recordId = data.text
        if (typeof recordId !== 'string' || !recordId) return reply({ error: 'BAD_INPUT', detail: message('BAD_INPUT') })
        try {
          const val = await api('github/action/reconcile', { recordId })
          if (phase === 'active') reply({ value: val })
        } catch (error) {
          if (phase === 'active') reply({ error: error.code || 'BAD_INPUT', detail: message(error.code || 'BAD_INPUT') })
        }
        return
      }
      if (operation === 'githubMergeCheck') {
        try { reply({ value: await githubMergeCheck(data.text) }) }
        catch (error) { reply({ error: error.code || 'DENIED', detail: message(error.code || 'DENIED') }) }
        return
      }
      if (operation === 'githubPending') {
        try {
          const val = await api('github/action/pending')
          if (phase === 'active') reply({ value: val })
        } catch (error) {
          if (phase === 'active') reply({ error: error.code || 'DENIED', detail: message(error.code || 'DENIED') })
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
    uiStyles.sync()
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
  stylePage.uiStyle = uiStyles.of(stylePage.appId)
  frame.srcdoc = applicationDocument(payload.html, nonce, false, false, view.objectKind === 'session', '', false, stylePage.uiStyle)
  pane.append(conflictBanner, frame)
  el('surface').replaceChildren(pane)
}
