import type {
  ConsoleFact, ConsoleIncident, ConsoleLogLine,
  ConsoleState, ConsoleStore, ConsoleStreamStatus,
} from './shared.js'

const FACT_CAP = 512
const LOG_CAP = 500
const RECONNECT_MS = 1500

/** 一个客户端只调用共同 ConsoleApi；不调用旧 Typert 或其他浏览器载体。 */
export async function call<T>(operation: string, body?: object, signal?: AbortSignal): Promise<T> {
  const response = await fetch(`api/cordis/${operation}`, {
    method: body === undefined ? 'GET' : 'POST', credentials: 'same-origin', ...(signal === undefined ? {} : { signal }),
    ...(body === undefined ? {} : { headers: { 'content-type': 'application/json' }, body: JSON.stringify(body) }),
  })
  const value: unknown = await response.json()
  if (!response.ok) throw new Error(typeof value === 'object' && value !== null && 'error' in value ? String(value.error) : `HTTP ${response.status}`)
  return value as T
}

interface ServerFrame {
  epoch?: string
  firstSeq?: number
  lastSeq?: number
  reason?: string
}

/**
 * `/api/cordis/events` 的客户端半边（#194 范围 2）：
 * - 连接永远带 `?from=<lastSeq>&epoch=<epoch>`——浏览器 EventSource 自动重连只回送
 *   `Last-Event-ID`，丢 epoch 会退成 resync；所以 error 后走手动重连保留 epoch，
 *   让服务端的 subscribe-before-snapshot 回放真正续上。
 * - `ready`/`resync` 帧更新 epoch 与游标；resync 时重拉 state（revision/health 已变）。
 * - 可增量的事实就地合并进 state（fiber/log/incident），结构性事实
 *   （update/package/未知 fiberId）合并一次去抖的 refresh——不是每事件全量拉。
 */
export function createConsoleStore(): ConsoleStore & { start(): void; dispose(): void } {
  let state: ConsoleState | undefined
  let facts: ConsoleFact[] = []
  let stream: { status: ConsoleStreamStatus; error?: string } = { status: 'connecting' }
  let epoch: string | undefined
  let lastSeq = 0
  let appliedSeq = 0
  let events: EventSource | undefined
  let reconnectTimer: ReturnType<typeof setTimeout> | undefined
  let refreshSeq = 0
  let refreshing: Promise<void> | undefined
  let refreshAgain = false
  let disposed = false
  const listeners = new Set<() => void>()

  const notify = () => { for (const listener of listeners) listener() }

  async function refresh(): Promise<void> {
    if (refreshing) { refreshAgain = true; return refreshing }
    const seq = ++refreshSeq
    refreshing = (async () => {
      try {
        const next = await call<ConsoleState>('state')
        if (!disposed && seq === refreshSeq) { state = next; notify() }
      } finally {
        refreshing = undefined
        if (refreshAgain && !disposed) { refreshAgain = false; void refresh() }
      }
    })()
    return refreshing
  }

  function mergeFiber(fact: ConsoleFact): boolean {
    if (!state) return true
    const data = fact.data as { fiberId?: string; generation?: number; phase?: string; failure?: string | null }
    if (typeof data.fiberId !== 'string') return true
    const index = state.fibers.findIndex(fiber => fiber.fiberId === data.fiberId)
    if (index < 0) return false // 未知 fiberId：fiber 集合结构变了，走 refresh。
    const fibers = state.fibers.slice()
    const next = { ...fibers[index]! }
    if (typeof data.generation === 'number') next.generation = data.generation
    if (typeof data.phase === 'string') next.phase = data.phase
    if (data.failure !== undefined) {
      // wire 上 null = 服务端显式清空 failure；undefined（字段缺席）= 本事实不涉及。
      next.failure = data.failure === null ? null : data.failure
    }
    fibers[index] = next
    state = { ...state, fibers }
    return true
  }

  function mergeLog(fact: ConsoleFact) {
    const line = fact.data as unknown as ConsoleLogLine
    if (typeof line?.line !== 'string') return
    if (!state) return
    if (state.logs.some(existing => existing.seq === line.seq)) return
    state = { ...state, logs: [...state.logs, line].slice(-LOG_CAP) }
  }

  function mergeIncident(fact: ConsoleFact) {
    const incident = fact.data as unknown as ConsoleIncident
    if (typeof incident?.seq !== 'number' || !state?.supervisor) return
    const incidents = state.supervisor.incidents.filter(item => item.seq !== incident.seq)
    incidents.push(incident)
    incidents.sort((a, b) => a.seq - b.seq)
    state = { ...state, supervisor: { ...state.supervisor, incidents } }
  }

  function onFact(event: string, raw: MessageEvent) {
    const seq = Number(raw.lastEventId || 0)
    if (seq > 0) {
      if (seq <= appliedSeq) return // 手动重连后的回放重叠区：ledger 已按 seq>from 精确续读。
      appliedSeq = seq
      if (seq > lastSeq) lastSeq = seq
    }
    let data: Record<string, unknown> = {}
    try { data = JSON.parse(raw.data) } catch { /* 纯数据事实；解析失败只丢这一条。 */ }
    const fact: ConsoleFact = { seq, event, data }
    facts = [...facts, fact].slice(-FACT_CAP)
    switch (event) {
      case 'log': mergeLog(fact); break
      case 'incident': mergeIncident(fact); break
      case 'fiber': if (!mergeFiber(fact)) void refresh(); break
      case 'update': case 'package': void refresh(); break
      default: break // internal-error / hmr 只进事实环，面板自取。
    }
    notify()
  }

  function open() {
    if (disposed) return
    const params = new URLSearchParams()
    if (lastSeq > 0) params.set('from', String(lastSeq))
    if (epoch) params.set('epoch', epoch)
    const source = new EventSource(`api/cordis/events${params.size ? `?${params}` : ''}`)
    events = source
    for (const event of ['fiber', 'update', 'internal-error', 'incident', 'log', 'package', 'hmr'])
      source.addEventListener(event, raw => onFact(event, raw as MessageEvent))
    source.addEventListener('ready', raw => {
      const frame = JSON.parse((raw as MessageEvent).data) as ServerFrame
      if (frame.epoch) epoch = frame.epoch
      stream = { status: 'live' }
      notify()
    })
    source.addEventListener('resync', raw => {
      const frame = JSON.parse((raw as MessageEvent).data) as ServerFrame
      if (frame.epoch) epoch = frame.epoch
      if (typeof frame.lastSeq === 'number') lastSeq = Math.max(lastSeq, frame.lastSeq)
      stream = { status: 'resync', ...(frame.reason ? { error: `resync: ${frame.reason}` } : {}) }
      notify()
      void refresh().then(() => { if (!disposed) { stream = { status: 'live' }; notify() } })
    })
    source.onerror = () => {
      // 自动重连只带 Last-Event-ID（丢 epoch ⇒ 服务端只能 resync）。手动重开
      // 保住 epoch，正常断线恢复走 replay 而不是全量重放。
      source.close()
      if (disposed) return
      stream = { status: 'reconnecting', error: 'Live stream disconnected; reconnecting.' }
      notify()
      reconnectTimer = setTimeout(open, RECONNECT_MS)
    }
  }

  return {
    getState: () => state,
    getFacts: () => facts,
    getStream: () => stream,
    call: <T,>(operation: string, body?: object) => call<T>(operation, body),
    refresh,
    subscribe(listener) { listeners.add(listener); return () => { listeners.delete(listener) } },
    start() {
      open()
      void refresh().catch(reason => {
        if (disposed) return
        stream = { status: stream.status, error: String(reason) }
        notify()
      })
    },
    dispose() {
      disposed = true
      events?.close()
      if (reconnectTimer !== undefined) clearTimeout(reconnectTimer)
      listeners.clear()
    },
  }
}
