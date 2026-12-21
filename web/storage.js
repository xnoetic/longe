// Host R-26 to R-28, S-26, S-27. The one place in a window that knows how much room is left. Every page in
// the window, and the workbench inside it, shows this snapshot. Nothing else asks the Host or keeps a timer.
const PERIOD = 20000
const STATES = ['unknown', 'normal', 'notice', 'severe', 'paused']

// Short label, colour and sign. Colour never carries the state alone.
export const LEVELS = {
  unknown: { label: '未确认', tone: 'warn', icon: 'alert' },
  normal: { label: '正常', tone: 'ok', icon: 'done' },
  notice: { label: '空间偏少', tone: 'warn', icon: 'alert' },
  severe: { label: '空间很少', tone: 'bad', icon: 'alert' },
  paused: { label: '已暂停保护', tone: 'bad', icon: 'alert' }
}
const NEXT = '请清理不用的大文件或清空废纸篓，再点「重新检查」。'
const PLACES = { sessions: '会话', artifacts: '工具结果', publication: '文件', applications: '应用记录', settings: '设置' }

export function size(bytes) {
  if (!Number.isFinite(bytes)) return '未知'
  for (const [unit, name] of [[1e12, 'TB'], [1e9, 'GB'], [1e6, 'MB']])
    if (bytes >= unit) return (bytes / unit).toLocaleString('zh-CN', { maximumFractionDigits: bytes / unit < 100 ? 1 : 0 }) + ' ' + name
  return '不到 1 MB'
}

export function detailedSize(bytes) {
  if (!Number.isFinite(bytes) || bytes <= 0) return '暂无占用'
  if (bytes >= 1e9) return (bytes / 1e9).toLocaleString('zh-CN', { maximumFractionDigits: 2 }) + ' GB'
  if (bytes >= 1e6) return (bytes / 1e6).toLocaleString('zh-CN', { maximumFractionDigits: 1 }) + ' MB'
  if (bytes >= 1e3) return (bytes / 1e3).toLocaleString('zh-CN', { maximumFractionDigits: 1 }) + ' KB'
  return bytes.toLocaleString('zh-CN') + ' B'
}

export function cause(s) {
  switch (s.reason) {
    case 'writeFailed': return '保存' + (PLACES[s.failureDomain] || '内容') + '时，系统报告磁盘已满'
    case 'threshold': return s.status === 'paused' ? '可用空间低于 64 MB' : '可用空间低于提醒线'
    case 'restored': return '上次运行时已经暂停，还没有重新检查通过'
    case 'probeFailed': return '系统没有返回可用空间'
    case 'checkFailed': return '试写没有成功，磁盘可能只读或没有写入权限'
    case 'recheck': return '重新检查已通过'
    default: return ''
  }
}

// One sentence of fact and one next step. Never a path, a user name or the system's own error text.
export function explain(s) {
  const left = Number.isFinite(s.freeBytes) ? '，剩余 ' + size(s.freeBytes) : ''
  switch (s.status) {
    case 'notice': return '本机可用空间偏少' + left + '。' + NEXT
    case 'severe': return '本机可用空间很少' + left + '。仍可发送，自动重试已停。' + NEXT
    case 'paused': return '本机存储空间不足，已暂停新的写入和请求。草稿会留在输入框，历史仍可查看和导出。' + NEXT
    case 'unknown': return '暂时读不到可用空间，不能确认是否够用。可以重新检查。'
    default: return '本机可用空间充足。'
  }
}
export const RESUMED = '存储已恢复，可以继续新工作。'

export function checkedAt(s) {
  const at = s.checkedAt && new Date(s.checkedAt)
  return at && Number.isFinite(+at) ? at.toLocaleString('zh-CN') : '尚未检查'
}

// R-28. A click inside a frame also activates the windows around it. A check that a page starts by itself does not.
export const userActed = () => navigator.userActivation?.isActive === true

// What a page inside a frame may know.
export const brief = (s, details = true) => ({ status: s.status, paused: s.admissionPaused, text: explain(s), label: LEVELS[s.status].label, details })

function valid(s) {
  return s && STATES.includes(s.status) && typeof s.admissionPaused === 'boolean' &&
    Number.isSafeInteger(s.operationGeneration) && Number.isSafeInteger(s.snapshotRevision)
}

export function createStorage({ read, check, relay, ended = () => false }) {
  let lifecycle = 'active' // 'active' | 'disposed'
  let snapshot = null, reading = null, checking = null
  const listeners = new Set()

  const inactive = () => lifecycle === 'disposed' || ended()

  // R-26. A reply that was overtaken never replaces a newer one. A new Host process always does.
  function accept(next, fresh = false) {
    if (inactive()) return snapshot
    if (!valid(next) || snapshot && (next.operationGeneration < snapshot.operationGeneration ||
        next.operationGeneration === snapshot.operationGeneration && next.snapshotRevision <= snapshot.snapshotRevision)) return snapshot
    const before = snapshot
    snapshot = next
    if (fresh) relay?.({ type: 'storage', snapshot: next })
    const resumed = !!before?.admissionPaused && !next.admissionPaused
    for (const listener of [...listeners]) listener(next, { resumed, changed: before?.status !== next.status })
    return snapshot
  }
  function refresh() {
    if (inactive()) return Promise.resolve(snapshot)
    return reading ||= read().then(next => inactive() ? snapshot : accept(next, true), () => snapshot).finally(() => { reading = null })
  }
  // R-28. Only a click ends here. It sends, retries and replays nothing.
  function recheck() {
    if (inactive()) return Promise.reject(Object.assign(new Error('UNAUTHORIZED'), { code: 'UNAUTHORIZED' }))
    return checking ||= check().then(next => inactive() ? snapshot : accept(next, true)).finally(() => { checking = null })
  }
  const onVisible = () => { if (!document.hidden) refresh() }
  const onFocus = () => { refresh() }
  const pollTimer = setInterval(onVisible, PERIOD)
  document.addEventListener('visibilitychange', onVisible)
  window.addEventListener('focus', onFocus)

  function dispose() {
    if (lifecycle === 'disposed') return
    lifecycle = 'disposed'
    clearInterval(pollTimer)
    document.removeEventListener('visibilitychange', onVisible)
    window.removeEventListener('focus', onFocus)
    listeners.clear()
    reading = null
    checking = null
  }

  return {
    get current() { return snapshot },
    get paused() { return !!snapshot?.admissionPaused },
    get disposed() { return lifecycle === 'disposed' },
    accept, refresh, recheck, dispose,
    subscribe(listener) {
      if (lifecycle === 'disposed') return () => {}
      listeners.add(listener)
      return () => listeners.delete(listener)
    }
  }
}
