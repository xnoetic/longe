import { useSyncExternalStore, type ComponentType } from 'react'
import type { Translate } from '@longe/client-ui-slots'

declare module '@longe/cordis' {
  interface Context {
    /** cordis console 壳提供的面板注册表服务（inject 门控后为非空）。 */
    'cordis.console.panels': ConsolePanelRegistry
    /** cordis console 壳提供的权威数据服务（inject 门控后为非空）。 */
    'cordis.console.store': ConsoleStore
  }
}

/**
 * cordis console 面板契约（#194）：壳提供 `cordis.console.panels`（注册表）与
 * `cordis.console.store`（权威数据）两个 ctx 服务，各面板包 inject 后注册自己。
 * 契约只有纯数据与字符串 key——每个面板 bundle 各自编译本文件不产生身份问题。
 */

export const CONSOLE_PANELS = 'cordis.console.panels'
export const CONSOLE_STORE = 'cordis.console.store'

/** `/api/cordis/events` 的一条 ledger 事实；`seq` 是进程内单调位次。 */
export interface ConsoleFact {
  seq: number
  event: string
  data: Record<string, unknown>
}

// 服务端用 JsonSerializerDefaults.Web 序列化：可空字段以显式 null 到达，
// 不是缺席。对应字段一律声明 `| null`——`!== undefined` 判空对 null 恒真，
// 是错的守卫（曾因 rowId!==undefined 给非组合 fiber 渲染 restart 按钮）。

export interface ConsoleRow {
  id: string
  name: string
  enabled: boolean
  configYaml: string | null
  source: string
  fiberId: string | null
}

export interface ConsoleFiber {
  fiberId: string
  pluginTypeName: string
  rowId: string | null
  generation: number
  phase: string
  bucket: string
  failure: string | null
  inject: string[]
  missing: string[]
  parentFiberId: string | null
}

export interface ConsoleService {
  key: string
  ownerFiberId: string | null
  generation: number
  published: boolean
}

export interface ConsolePackage {
  pluginId: string
  running: boolean
  phase: string
  generation: number
  lastFailure: { message: string } | null
  runId: string | null
  /** 已定义版本号清单（按 define 顺序，1 起）。 */
  versions: number[]
  current: { version: number; serverSource: string } | null
  next: { version: number; serverSource: string } | null
}

/** `packages/source` 的返回：一个已定义版本的不可变 source 记录。 */
export interface ConsolePackageVersion {
  version: number
  serverSource: string
  clientSource: string | null
}

/** state.retired 的一项：packages/hmr 两个 tracker 的统一投影（overGrace 由服务端算好）。 */
export interface ConsoleRetiredArtifact {
  owner: string
  source: string
  packageId: string | null
  generation: number
  retiredAt: string
  retained: boolean
  overGrace: boolean
  retentionLimitExceeded: boolean
}

/** state.hmr：watcher 簿记的 detached 快照；宿主未开 --watch 时为 null。 */
export interface ConsoleHmrSnapshot {
  running: boolean
  faulted: boolean
  fault: string | null
  converged: boolean
  pendingFiles: number
  pendingCleanups: number
  retentionGraceMilliseconds: number
  files: { file: string; generation: number; active: boolean }[]
}

/** `patch/env` 的返回：渲染后 YAML 或 apply 同一输入会遇到的失败。 */
export interface ConsoleEnvPreview {
  resolvedYaml: string | null
  error: string | null
  variables: { name: string; fallback: string | null; isSet: boolean; resolved: string | null }[]
}

/** `patch/preview` 的返回；`renderedYaml` 是候选完整规范化 YAML（无效时为 null）。 */
export interface ConsolePatchPreview {
  baseRevision: number
  valid: boolean
  error: string | null
  renderedYaml: string | null
  rows: { id: string; name: string; change: string; enabled: boolean }[]
}

export interface ConsoleLogLine {
  seq: number
  source: string
  line: string
  at: string
}

export interface ConsoleIncident {
  seq: number
  timestamp: string
  severity: string
  source: string
  summary: string
  fiberId: string | null
  fiberGeneration: number | null
  serviceId: string | null
  serviceGeneration: number | null
  updateId: string | null
  packageId: string | null
  packageGeneration: number | null
  artifactId: string | null
  artifactGeneration: number | null
  correlationId: string | null
  recoverability: string
  requiredAction: string
}

export interface ConsoleLastUpdate {
  updateId: string
  outcome: string
  baseRevision: number
  revision: number
  generation: number
  failure: string | null
  disposalRequired: boolean
}

/** `GET /api/cordis/state` 的形状：同一 revision 的一致性快照加进程事实。 */
export interface ConsoleState {
  source: string
  yaml: string
  revision: number
  generation: number
  registryGeneration: number
  health: string
  disposalRequired: boolean
  lastUpdate: ConsoleLastUpdate | null
  selfRowId: string
  catalog: string[] | null
  supervisor: { health: string; incidents: ConsoleIncident[] } | null
  /** #1030 边界状态投影；旧服务端缺席时不可观察，不表示「没有边界」。 */
  boundary?: ConsoleBoundaryProjection | null
  /** #1030 调用证据投影；缺席/不可用表示不可观察，不能据此断言历史未保留或「无调用」。 */
  invocationEvidence?: ConsoleInvocationEvidenceProjection | null
  rows: ConsoleRow[]
  fibers: ConsoleFiber[]
  services: ConsoleService[]
  packages: ConsolePackage[]
  retired: ConsoleRetiredArtifact[]
  hmr: ConsoleHmrSnapshot | null
  logs: ConsoleLogLine[]
}

/** 一条外部边界的只读投影；activation generation 与 connection epoch 并列不互替。 */
export interface ConsoleBoundaryEntry {
  adapterKind: string
  instanceId: string
  mountId: string | null
  activationGeneration: number | null
  connectionEpoch: string | null
  contractVersion: string | null
  /** starting / ready / retiring / unavailable / disposed；未识别值按未知展示。 */
  state: string
  observedAt: string
  source: string
  lastErrorCode: string | null
}

/** `state.boundary`：版本化可选投影；`available:false` 时 `reason` 说明不可用原因。 */
export interface ConsoleBoundaryProjection {
  version: number
  available: boolean
  reason?: string
  detail?: string
  collectedAt: string
  entries: ConsoleBoundaryEntry[]
}

/** 证据条目归属的边界身份投影。 */
export interface ConsoleEvidenceBoundary {
  adapterKind: string
  instanceId: string
  mountId: string | null
  activationGeneration: number | null
  connectionEpoch: string | null
  contractVersion: string | null
}

/** 一条外部调用证据；两轴（execution certainty × delivery/publication）分开记录。 */
export interface ConsoleInvocationEvidenceEntry {
  operationId: string
  /** 同一 operation 内的尝试序号（从 1 开始）。 */
  attempt: number
  /** 来源盖章的稳定行身份（如 session id + seq）；仅用于展示 key，不是 operation 全局唯一性。 */
  rowKey: string | null
  boundary: ConsoleEvidenceBoundary | null
  dispatchStage: string | null
  /** 记录该阶段证据的实时观察点来源类别。 */
  observationSource: string | null
  /** definitely-not-dispatched / outcome-unknown / completed。 */
  executionCertainty: string
  /** not-delivered / delivered / delivery-failed / delivery-unknown。 */
  deliveryStatus: string
  businessOutcome: string | null
  /** 重试裁决类别；仅作展示，不是自动重试动作。 */
  retryDisposition: string
  /** 可信业务查询入口（仅 provider 支持时非空）；null = 不提供。 */
  queryEntry: string | null
  cause: string | null
  observedAt: string
}

/** `state.invocationEvidence`：不可用时不带 historyRetained——不可观察不等于历史未保留。 */
export interface ConsoleInvocationEvidenceProjection {
  version: number
  available: boolean
  /** 事实权威描述；仅 available 时存在，不含凭据。 */
  authority?: string
  /** 权威是否保留可投影历史；仅 available 时有意义。 */
  historyRetained?: boolean
  reason?: string
  detail?: string
  collectedAt: string
  entries: ConsoleInvocationEvidenceEntry[]
}

/** SSE 游标状态：`resync` 表示服务端判定游标过旧，刚重放过权威快照。 */
export type ConsoleStreamStatus = 'connecting' | 'live' | 'reconnecting' | 'resync'

// ---- #196 playground：事件追踪 / scope 检查器 / 场景运行器 ----

/** `events/listeners` 的一项监听器投影。 */
export interface ConsoleEventListener {
  event: string
  ownerFiberId: string | null
  scoped: boolean
  filtered: boolean
}

/** 允许手动派发的 demo 事件契约（服务端白名单）。 */
export interface ConsoleEventContract {
  event: string
  summary: string
  minArgs: number
  maxArgs: number
}

/** `events/listeners` 的返回。 */
export interface ConsoleListenersSnapshot {
  listeners: ConsoleEventListener[]
  contracts: ConsoleEventContract[]
}

/** `events/traces` 里的一次监听器调用投影（有界纯数据）。 */
export interface ConsoleEventTrace {
  event: string
  mode: string
  listenerIndex: number
  listenerFiberId: string | null
  elapsedMicroseconds: number
  fault: string | null
}

/** `events/trace` 开关与 `events/traces` 读取的共享状态字段。 */
export interface ConsoleTraceStatus {
  /** 本控制台的 recorder 当前挂在总线上。 */
  tracing: boolean
  /** 总线上装着非本控制台的 tracer——不被覆盖、不被卸载。 */
  foreign: boolean
  count: number
  total: number
}

/** `events/traces` 的返回。 */
export interface ConsoleTracesResult extends ConsoleTraceStatus {
  traces: ConsoleEventTrace[]
}

/** `events/dispatch` 的返回；`fault` 非空表示派发把 listener 故障传播了回来。 */
export interface ConsoleDispatchResult {
  event: string
  mode: string
  /** contained 是 fire-and-forget：响应时 listener 未必跑完。 */
  settled: boolean
  elapsedMicroseconds: number
  result: unknown | null
  fault: string | null
  faultType: string | null
  traced: boolean
  traces: ConsoleEventTrace[] | null
}

/** `scopes` 的递归 scope 快照节点；children/disposers 均按真实回收顺序排列。 */
export interface ConsoleScopeNode {
  scopeId: number
  fiberId: string | null
  state: string
  cancellationRequested: boolean
  /** 真实 dispose 顺序（注册逆序）：在 children 全部回收之后执行。 */
  disposers: string[]
  cleanupResidue: number
  childCleanupResidue: number
  children: ConsoleScopeNode[]
}

/** `scopes` 的返回；bounded context 拿不到 root 时 `rooted=false`、scope 为自身。 */
export interface ConsoleScopesResult {
  rooted: boolean
  scope: ConsoleScopeNode
}

/** `scenarios/list` 的一项内置场景描述。 */
export interface ConsoleScenario {
  id: string
  title: string
  summary: string
}

/** `scenarios/run` 的返回；`evidence` 是场景自己收集的事实，可导出。 */
export interface ConsoleScenarioReport {
  id: string
  outcome: string
  durationMs: number
  steps: { seq: number; label: string; detail: string }[]
  evidence: unknown | null
}

export interface ConsoleStore {
  /** 最近一次 `state` 调用的快照；尚未返回时为 `undefined`。 */
  getState(): ConsoleState | undefined
  /** 有界事实环（新→旧不需要；按 seq 升序保留最近窗口）。 */
  getFacts(): readonly ConsoleFact[]
  getStream(): { status: ConsoleStreamStatus; error?: string }
  /** useSyncExternalStore 订阅：state/facts/stream 任何变化都通知。 */
  subscribe(listener: () => void): () => void
  call<T>(operation: string, body?: object): Promise<T>
  /** 主动重拉权威快照（SSE 无法判断的结构性变化走这条路）。 */
  refresh(): Promise<void>
}

/** 面板注册的展示面；`component` 只接 `store`，其余依赖在注册闭包里捕获。 */
export interface ConsolePanelProps {
  store: ConsoleStore
}

export interface ConsolePanelRegistration {
  key: string
  /** tab 顺序：小值在前，缺省 100；同序按注册先后。 */
  order?: number
  title: { en: string; zh: string }
  component: ComponentType<ConsolePanelProps>
}

export interface ConsolePanelRegistry {
  list(): readonly ConsolePanelRegistration[]
  register(panel: ConsolePanelRegistration): () => void
  subscribe(listener: () => void): () => void
}

/* 面板共享的订阅钩子：纯函数组合，跨包各自打包无身份语义。 */

/** 订阅权威快照（`undefined` 直到第一次 `state` 返回）。 */
export function useConsoleState(store: ConsoleStore): ConsoleState | undefined {
  return useSyncExternalStore(store.subscribe, store.getState)
}

/** 订阅有界事实环（fiber/log/incident 时间线与 internal/error feed 的数据源）。 */
export function useConsoleFacts(store: ConsoleStore): readonly ConsoleFact[] {
  return useSyncExternalStore(store.subscribe, store.getFacts)
}

/** `ctx.locale` 的结构化视图——不引上游路径，跨 project-reference 边界安全。 */
export interface ConsoleLocale {
  subscribe(listener: () => void): () => void
  getSnapshot(): unknown
  bind(ns: string): Translate
}

/** 订阅 locale 快照并返回本面板命名空间的翻译函数。 */
export function useLocaleBind(locale: ConsoleLocale, ns: string): Translate {
  useSyncExternalStore(fn => locale.subscribe(fn), () => locale.getSnapshot())
  return locale.bind(ns)
}
