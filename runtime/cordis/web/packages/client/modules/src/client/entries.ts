/** Page-owned Loader entries; transport-independent reconciliation, retries and code replacement. */
import type { FiberState } from '@longe/cordis'
import type { Entry, Loader } from '@longe/cordis-plugin-loader'
import type { ObservableSnapshot } from '@longe/client-store'
import { parseBootManifest } from './manifest.ts'
import type { BootManifest, ClientModuleLoader } from './manifest.ts'
import { ClientModuleIdentity } from './identity.ts'
import type { OwnerHandoverToken, OwnerRegistrationIdentity } from './identity.ts'
import { removeOwnedStyles, tearDownEntryFiber } from './entry-lifecycle.ts'
import { expandFailureReasons, isContractRejection } from './contract-rejection.ts'

/** One failed package in the latest reconciliation: message plus the structured reasons. */
export interface ClientEntryFailure {
  /** 注册方显式声明可隔离（#1039），且窗口内无 cleanup/未归因错误；缺省 = 必需行。 */
  readonly isolatable?: boolean
  /** Package id (entry name). */
  readonly id: string
  /** Human-readable summary (`String(error)`), unchanged from before. */
  readonly message: string
  /**
   * Structured failure reasons of this package in this reconciliation generation.
   * `fiber.await()` rejections are expanded (`AggregateError.errors` flattened) so a
   * caller can classify **every** reason instead of only the last one.
   */
  readonly reasons: readonly unknown[]
  /**
   * True when this failure is a pure contract-version rejection (non-empty failure set,
   * every reason carries the versioned rejection marker). Such a package is kept out of
   * the boot/graph instead of taking the host down; any other failure stays fatal.
   */
  readonly quarantined: boolean
  /**
   * Present when the entry is **waiting for a service that currently does not exist**
   * (a provider row was withdrawn, or it is not mounted yet). The fact comes from the
   * real fiber state (`pending`) plus the services still missing on this Context, not
   * from the message text. A later frame may legitimately resolve it, so a live graph
   * transport keeps streaming instead of failing; boot activation still requires every
   * entry to be active.
   */
  readonly pending?: { readonly missing: readonly string[] }
}

/** Page-local failures do not change the Host's bundle enablement. */
export interface ClientEntryState {
  /** True while a snapshot, retry or code replacement is being applied. */
  readonly syncing: boolean
  /** Package ids and errors from the latest reconciliation. */
  readonly failures: readonly ClientEntryFailure[]
}

/** Module-table capabilities used within serialized entry operations. */
interface ModuleIndex {
  update(manifest: BootManifest, managed: Iterable<string>): void
  invalidateForReplacement(id: string, rev: string): void
  prune(roots: Iterable<string>): void
}

/** Numeric values mirror Cordis's const enum, which bundle loaders cannot import as a runtime object. */
const ACTIVE = 2 as FiberState.ACTIVE
const FAILED = 3 as FiberState.FAILED
const PENDING = 0 as FiberState.PENDING

/** State names for fatal not-active messages (mirrors Cordis's const enum order). */
const STATE_NAMES = ['pending', 'loading', 'active', 'failed', 'disposed', 'unloading'] as const

/**
 * Revisions, requests and the host registration identity identify the desired
 * instance; URLs only select its immutable delivery resource. The identity is
 * part of the target so a same-rev reinstall (new generation, same incarnation)
 * still replaces the mounted entry instead of only relabeling the graph.
 */
function entryTargets(manifest: BootManifest): string {
  return JSON.stringify([
    manifest.sourceIncarnation ?? null,
    manifest.modules.map(row => [row.id, row.rev, row.inject, row.external, row.generation ?? null, row.isolatable ?? false]),
  ])
}

/** A non-empty failure set is quarantinable only when every reason is a contract rejection. */
function isQuarantinedFailure(reasons: readonly unknown[]): boolean {
  return reasons.length > 0 && reasons.every(isContractRejection)
}

/**
 * Build one **fallback** failure record for a task that failed with no window facts (before the
 * window opens or after it closed, e.g. a rejected `seed`/`start`). It carries no reasons from
 * attribution, so it can never be quarantined or isolatable: the only safe reading of such a
 * throw is "this entry failed", not "this entry's failure may be ignored". Records produced from
 * a live window (see `finalizeFailures`) carry the real contract/cleanup facts instead.
 */
function failureRecord(id: string, error: unknown): ClientEntryFailure {
  return {
    id,
    message: String(error),
    reasons: expandFailureReasons(error),
    // 没有窗口事实 ⇒ 不做契约判定、也不声明可隔离；cleanup/归因信息不可得时保守地保持致命。
    quarantined: false,
  }
}

/** 平台只读来源事实的类型（擦除式引用，不触发运行时求值）。 */
/**
 * 平台只读来源事实的**结构**类型（擦除式）。
 *
 * 不从 `@longe/cordis` 取类型：包类型入口指向构建产物（`lib/types`），可能落后于 vendor
 * 源码；这里只声明运行时用到的形状，真实可信性仍由平台 `lifecycleOriginOf`（WeakSet）保证。
 */
interface LifecycleOrigin {
  readonly phase: 'apply' | 'cleanup'
  readonly fiber: { deref(): unknown }
}

/**
 * 取某窗口快照里该模块的目标 revision。
 * @param manifest - 窗口快照。
 * @param id - 模块 id。
 * @returns 目标 rev，或 `undefined`。
 */
function windowTargetRev(manifest: BootManifest, id: string): string | undefined {
  return manifest.modules.find(row => row.id === id)?.rev
}

/** Cordis fiber 状态（`web/vendor/cordis/src/fiber.ts` 的 `const enum FiberState`）。 */
const FIBER_PENDING = 0
const FIBER_LOADING = 1
const FIBER_ACTIVE = 2

/** 窗口级未归因错误的记录 id（它不是某个真实模块）。 */
const WINDOW_FAILURE_ID = '<client-modules window>'

/** 平台只读来源访问器的结构类型。 */
type LifecycleOriginOf = (message: unknown) => LifecycleOrigin | undefined

/** A failure observed during one window; records are finalized after the window closes. */
interface ObservedFailure {
  readonly id: string
  readonly message: string
  /** Absent for "waiting for activation" (not an error, never quarantinable). */
  readonly error?: unknown
  /** Services the fiber is still waiting for; present only from the waiting branch. */
  readonly waiting?: readonly string[]
}

/**
 * Finalize observed failures with every error-level value logged during the same window.
 * A waiting entry is only reported as a tolerable {@link ClientEntryFailure.pending} when
 * the window logged nothing unclassified: an unrelated crash keeps the whole frame fatal
 * (same conservative direction as quarantine).
 */
function finalizeFailures(
  observed: readonly ObservedFailure[],
  logged: readonly { readonly message: unknown, readonly origin: LifecycleOrigin | undefined }[],
  isolatableOf: (id: string) => boolean,
  fiberIdOf: (fiber: unknown) => string | undefined,
): ClientEntryFailure[] {
  // 逐条把日志归到它自己的 owner（exact fiber → id）；归不到的是**窗口级**致命。
  interface Bucket { reasons: unknown[]; applyOrigin: boolean; cleanup: boolean }
  const buckets = new Map<string, Bucket>()
  const bucketOf = (id: string): Bucket => {
    let bucket = buckets.get(id)
    if (bucket === undefined) { bucket = { reasons: [], applyOrigin: false, cleanup: false }; buckets.set(id, bucket) }
    return bucket
  }
  const unattributed: unknown[] = []
  let unattributedMessages = 0
  for (const row of logged) {
    const args = (row.message as { args?: readonly unknown[] }).args ?? []
    const owner = row.origin === undefined ? undefined : fiberIdOf(row.origin.fiber.deref())
    if (row.origin === undefined || owner === undefined) {
      // 记录“发生过一条未归因 error 消息”这个事实——即使 args 为空（`logger.error()`）。
      unattributedMessages += 1
      unattributed.push(...args)
      continue
    }
    const bucket = bucketOf(owner)
    bucket.reasons.push(...args)
    if (row.origin.phase === 'cleanup') bucket.cleanup = true
    else bucket.applyOrigin = true
  }

  // 全窗口安全口径：只要**任何**行出现 cleanup 来源，整个窗口都不干净。
  const anyCleanup = [...buckets.values()].some(bucket => bucket.cleanup)
  const safeWindow = !anyCleanup && unattributedMessages === 0

  const byId = new Map(observed.map(item => [item.id, item]))
  for (const id of byId.keys()) bucketOf(id)
  // 有日志但**没有** ObservedFailure 的行（例如只打了日志、或移除时 cleanup 抛错）
  // 同样要产出记录：它们不能因为“没有失败 entry”而消失。

  const failures: ClientEntryFailure[] = []
  for (const [id, bucket] of buckets) {
    const item = byId.get(id)
    const applyError = item?.error
    if (applyError === undefined && bucket.reasons.length === 0) {
      // 只有等待项：按既有 pending 语义处理。
      if (item === undefined) continue
      const missing = item.waiting ?? []
      failures.push({
        id,
        message: item.message,
        reasons: [],
        quarantined: false,
        ...(missing.length > 0 ? { pending: { missing } } : {}),
      })
      continue
    }
    // cleanup 或未归因之外的真实 apply 失败：只有显式声明 + 自己的 apply 来源 + 全程无 cleanup 才可隔离。
    const error = applyError ?? bucket.reasons[0]
    const reasons = [...expandFailureReasons(error), ...bucket.reasons.filter(value => value !== error)]
    failures.push({
      id,
      message: String(error),
      reasons,
      // cleanup 事实同时否决两种降级：不能因为 reason 带契约标记就把“清理没干净”当安全。
      quarantined: !bucket.cleanup && isQuarantinedFailure(reasons),
      // 窗口里只要出现一条**未归因**错误日志，整窗都不干净：任何行都不得借它拿隔离资格
      // （P1：可隔离 apply 里夹一条普通 `logger.error` 必须仍然 fatal）。
      ...(isolatableOf(id) && bucket.applyOrigin && safeWindow
        ? { isolatable: true }
        : {}),
    })
  }
  // 未归因日志：明确的窗口级致命记录（不污染任何具体行，也不丢失）。
  if (unattributedMessages > 0) {
    failures.push({
      id: WINDOW_FAILURE_ID,
      message: unattributed.length > 0 ? String(unattributed[0]) : 'unattributed error log in this window',
      reasons: unattributed,
      quarantined: false,
    })
  }
  return failures
}


/**
 * Observe one entry that did not activate. `await()` only drains inertia and rethrows the
 * startup error, so a disposed or failed fiber resolves normally: the state must be
 * re-read **after** the await. Only a stable `PENDING` fiber with services still missing on
 * this Context is a recoverable dependency wait; every other not-active state is a terminal
 * failure (a disposed entry is dead, not waiting for a provider).
 * @param loader - root Loader owning this Context.
 * @param id - package id.
 * @param fiber - the entry's fiber (already awaited).
 * @returns the observed record: a wait (quarantinable never), a fatal error, or `undefined`
 *   when the entry re-read **ACTIVE** after the await (it recovered during the window, so it is
 *   healthy and must not be recorded as a failure).
 */
function observeInactiveEntry(loader: Loader, id: string, fiber: {
  readonly state: number
  readonly inject: Record<string, unknown>
}): ObservedFailure | undefined {
  // await 期间恢复成 ACTIVE 的 entry 是健康的：跳过，不产出任何记录。
  if (fiber.state === ACTIVE) return undefined
  if (fiber.state === PENDING) {
    const missing = missingServices(loader, fiber)
    // 只有“稳定的 PENDING + 仍缺服务”才是真实依赖等待；空缺失集合不是等待。
    if (missing.length > 0) {
      return { id, message: `client-modules: ${id} is waiting for activation`, waiting: missing }
    }
    return { id, message: `client-modules: ${id} is pending without a missing service`, error: new Error(`client-modules: ${id} is pending without a missing service`) }
  }
  const name = STATE_NAMES[fiber.state] ?? `state ${String(fiber.state)}`
  return { id, message: `client-modules: ${id} is ${name}`, error: new Error(`client-modules: ${id} is ${name}`) }
}

/**
 * Services an entry's fiber is still waiting for. Read from the live fiber (`inject`) and
 * this Context, so "waiting" is a real state rather than a message convention.
 */
function missingServices(loader: Loader, fiber: { readonly inject: Record<string, unknown> }): string[] {
  return Object.keys(fiber.inject).filter(service => loader.ctx.get(service) === undefined)
}

/** Exact host registration identity of one graph row, when the host provides it. */
function identityOf(manifest: BootManifest, id: string): OwnerRegistrationIdentity | undefined {
  const incarnation = manifest.sourceIncarnation
  const row = manifest.modules.find(candidate => candidate.id === id)
  if (incarnation === undefined || row?.generation === undefined) return undefined
  return { id, sourceIncarnation: incarnation, generation: row.generation }
}

/** Manages only entries created from the Host manifest; other Loader contributors retain ownership. */
export class ClientEntries {
  /** Stable observable consumed by page diagnostics through the renderer's injected hook. */
  readonly state: ObservableSnapshot<ClientEntryState> = {
    getSnapshot: () => this.snapshot,
    subscribe: (listener) => {
      this.listeners.add(listener)
      return () => { this.listeners.delete(listener) }
    },
  }
  // The modules bootstrap factory cannot request platform libraries before the shell supplies its seed.
  private snapshot: ClientEntryState = { syncing: false, failures: [] }
  private readonly listeners = new Set<() => void>()
  private readonly managed = new Map<string, Entry>()
  private readonly revisions = new Map<string, string>()
  /**
   * 每个 id **最近一次真正发起 apply** 的目标键（revision + incarnation + generation）。
   * 隔离事实以它为“实际失败的目标”；retarget（真正未激活）会让下一次 apply 读新身份，
   * 因此那一刻也要改写这里（B14-1）。
   */
  private readonly attempts = new Map<string, string>()
  /**
   * 已结算的**同目标隔离事实**：id → 确切失败目标 + 该次失败记录。
   *
   * 它是隔离抑制的唯一权威，原因有三：
   * - UI 诊断快照（`snapshot.failures`）会被中间帧的 `syncing` 发布清空，不能作为“已隔离”
   *   的依据（B14-3）；
   * - 失败目标必须绑定**实际 apply 的目标**（`attempts`），不能拿当前目标顶替（B14-1）；
   * - 抑制判定必须先于 `revisionChanged` 的替换分支（B14-2）。
   * 成功安装 / 行被移除 / 目标变化时按真实合同清除。
   */
  private readonly quarantineFacts = new Map<string, { readonly key: string, readonly failure: ClientEntryFailure }>()
  private loader: Loader | undefined
  private queue: Promise<void> = Promise.resolve()
  private desired: BootManifest
  private generation = 0
  private stopped = false

  /**
   * Observe error-level logger values for one reconciliation window. Both the first boot and
   * every later graph frame use this same collector, so "all failures of this generation"
   * means the same thing everywhere; scope cleanup throws (arbitrary values, not only
   * `Error`) are included and keep the package fatal.
   */
  /**
   * 尚未满足“成功激活”的身份交接（由窗口收尾统一提交或放弃）。
   * 记录只持有 **exact fiber + exact token**：在飞身份的唯一权威是 identity 台账——未激活实例
   * 的目标代次可以在原实例上重定向（`retargetHandover`），把身份副本存在这里只会读到旧代。
   */
  private pendingHandovers: {
    readonly id: string
    /** 这条交接描述的 **exact fiber**：操作代际变化（retry/调度）不代表同一实例结束。 */
    readonly fiber: object | undefined
    /** 这条交接的 **exact token**：只有它还能提交/撤销；同 id 新交接不会被子旧记录清掉。 */
    readonly token: OwnerHandoverToken
  }[] = []

  /** 本窗口涉及的全部 exact fiber → 模块 id（含新建、被替换旧 fiber、被移除 fiber）。 */
  private windowFibers: { readonly fiber: unknown, readonly id: string, readonly window: number }[] = []
  private windowSerial = 0

  /**
   * 记录一个 exact fiber 的归属（创建/替换/移除时都必须调用）。
   * @param id - 模块 id。
   * @param fiber - 该时刻的真实 fiber（可能已不再存活）。
   */
  private noteFiber(id: string, fiber: unknown): void {
    if (fiber === undefined || fiber === null) return
    // 同一 (window, fiber) 只登记一次；窗口结束会被整体释放（不是永久数组）。
    if (this.windowFibers.some(row => row.window === this.windowSerial && row.fiber === fiber)) return
    this.windowFibers.push({ fiber, id, window: this.windowSerial })
  }

  /**
   * 由 exact fiber 反查窗口内的模块 id（同一 fiber 后记的归属覆盖先前的）。
   * @param fiber - exact fiber 引用。
   * @returns 模块 id，或 `undefined`（不在本窗口内 ⇒ 不可归因）。
   */
  private fiberIdIn(fiber: unknown): string | undefined {
    let found: string | undefined
    for (const row of this.windowFibers) {
      if (row.window === this.windowSerial && row.fiber === fiber) found = row.id
    }
    return found
  }

  /**
   * 开启一个新窗口：清掉旧窗口记录，并以**本轮仍存活的** managed fibers 作为初值
   * （未变动的活 fiber 也要能归属自己的日志）。
   */
  private openWindow(): void {
    this.windowSerial += 1
    this.windowFibers = []
    for (const [id, entry] of this.managed) this.noteFiber(id, entry.fiber)
  }

  /**
   * 结束窗口：结算本轮挂起的身份交接，然后释放 exact fiber 记录。
   *
   * 结算规则（与 `create`/`replace` 共用同一语义）：
   * - 已 ACTIVE → 提交（mounted）；
   * - 仍存活但未激活（loading/pending）→ **保留 pending 身份**，不 abort：
   *   它之后可能被真实激活（例如依赖后来被提供），abort 会让它永远没有身份；
   * - 实例已不在 managed / 代际过期 / 窗口停止 → abort（真正的生命周期结束）。
   */
  private closeWindow(): void {
    this.settlePendingHandovers()
    this.windowFibers = []
  }

  /**
   * 结算本轮挂起的身份交接（发布终态前也会调用，保证订阅者看到一致的 mounted 事实）。
   * @param terminate - root 正在停止：该 root 的全部交接都结束，存活实例也不再等待激活。
   */
  private settlePendingHandovers(terminate = false): void {
    for (const pending of this.pendingHandovers.splice(0)) {
      // **先核 exact token**：台账里的在飞交接已被同 id 的更新实例接管时，这条旧记录
      // 必须整体丢弃——否则按 id 的 abort/commit 会清掉新实例的 pending（幽灵 owner）。
      if (!this.identity.pendingHandoverIs(pending.token)) continue
      const entry = this.managed.get(pending.id)
      // **按 exact 实例判断存活**：只要 managed 里仍是同一条 fiber，跨窗口（retry）也要保留；
      // 同 id 换了新实例时旧记录不得提交或撤销新交接。
      // `terminate`（root 停止）：该 root 的全部交接都结束，存活实例也不再等待激活。
      const live = !terminate && entry !== undefined && entry.fiber === pending.fiber
      if (!live) {
        this.identity.abortHandover(pending.token)
        continue
      }
      const state = entry.fiber?.state
      if (state === FIBER_ACTIVE /* ACTIVE */) {
        this.identity.commitHandover(pending.token)
        continue
      }
      if (state === FIBER_PENDING || state === FIBER_LOADING) {
        // 合法等待/正在激活：跨窗口保留身份（之后 ACTIVE 才 mounted，失败/移除/停止时结束）。
        this.pendingHandovers.push(pending)
        continue
      }
      // FAILED / DISPOSED / UNLOADING：终态，不能留幽灵 owner。
      this.identity.abortHandover(pending.token)
    }
  }

  /** 平台只读来源访问器（仅 `start()` 在 seed 就绪后取得一次）。 */
  private lifecycleOriginOf?: LifecycleOriginOf

  private escrowErrors(): {
    readonly messages: readonly { readonly message: unknown, readonly origin: LifecycleOrigin | undefined }[]
    dispose: () => void
  } {
    const messages: { message: unknown, origin: LifecycleOrigin | undefined }[] = []
    const ctx = this.loader?.ctx
    if (ctx === undefined) return { messages, dispose: () => {} }
    const dispose = ctx.logger.exporter({
      // exporter 只收消息：不调 logger、不遍历 loader、不做 await。
      export: (message) => {
        if (message.type !== 'error') return
        // origin 可能为 undefined（普通插件日志/未归因）：必须**保留**这条配对，
        // 否则窗口会误判为“全是可信 apply”。
        const read = this.lifecycleOriginOf
        messages.push({ message, origin: typeof read === 'function' ? read(message) : undefined })
      },
    })
    return { messages, dispose }
  }

  /**
   * Construct the page controller before Cordis boot.
   * @param modules - Module arrival and materialization owner.
   * @param index - Private descriptor replacement and unused-module cleanup.
   */
  constructor(
    private readonly modules: ClientModuleLoader,
    private readonly index: ModuleIndex,
    private readonly identity: ClientModuleIdentity,
  ) {
    this.desired = modules.manifest
  }

  /**
   * Create the initial roster and retain its entry identities for subsequent reconciliation.
   * @param loader - Page Loader, already configured with the module system.
   * @param manifest - Initial roster audited by the boot caller.
   * @returns after initial entries and their activation settle; boot owns its activation audit.
   */
  start(loader: Loader, manifest: BootManifest): Promise<void> {
    if (this.loader !== undefined) throw new Error('client-modules: entries already started')
    this.loader = loader
    this.desired = manifest
    loader.ctx.effect(() => () => {
      this.stopped = true
      this.generation++
      // 停止：等已开始的队列收束，然后**结束该 root 仍未完成的交接**（不依赖未来操作，
      // 也不能把已空闲的 pending 留给下一个窗口）。
      return this.queue.then(() => {
        this.settlePendingHandovers(true)
        this.windowFibers = []
      })
    }, 'client-modules: entry reconciliation')
    return this.enqueue(async () => {
      // 窗口与其代际必须在**本操作真正开始执行时**成对固定：排队期间到达的新图已把
      // `this.desired` 与代际推进，此时还拿排队前的代际去核窗口就会把新一代的窗口
      // 误判成过期（或反之，用新一代代际掩盖旧窗口的副作用）。窗口内部 await 之后
      // 一律读这份快照，不再读 `this.desired`/`this.generation`。
      const generation = this.generation
      const window = this.desired
      const platform = await this.modules.import('@longe/cordis', '', {}) as Record<string, unknown>
      const readOrigin = platform['lifecycleOriginOf']
      if (typeof readOrigin !== 'function') {
        throw new Error('client-modules: platform seed is missing lifecycleOriginOf (isolation cannot be trusted)')
      }
      this.lifecycleOriginOf = readOrigin as LifecycleOriginOf
      // 平台 seed 是**必要初始化**：它本身没有按行的副作用，所以先完成并保存访问器。
      // 但它仍然是一个 await 边界：排队期间到达的新图或 root 停止会让本窗口过期，此后
      // 一行 create 都不得再开始（`Loader.create` 会真的启动 apply，不能靠事后 drop 掩盖）。
      if (!this.current(generation)) return
      this.openWindow()
      const escrow = this.escrowErrors()
      const observed: ObservedFailure[] = []
      try {
        // 并行创建：**先全部收束再 finalize**。一个 create 早失败不能让兄弟创建/清理仍在跑时
        // 就拆 collector；但仍保留并抛出真实错误（不用 allSettled 吞错）。
        const created = window.plugins.map(({ id }) => this.create(loader, id, windowTargetRev(window, id) ?? '', identityOf(window, id), generation))
        const settled = await Promise.allSettled(created)
        // 每个失败都要按**自己的 id** 纳入本窗口归因（不能只取第一条就丢其余）。
        const createFailures: { id: string, reason: unknown }[] = []
        settled.forEach((result, index) => {
          if (result.status === 'rejected') createFailures.push({ id: window.plugins[index]!.id, reason: result.reason })
        })
        const failed = settled.find((result): result is PromiseRejectedResult => result.status === 'rejected')
        await loader.await()
        // 成败都记录本轮真实应用的 revision（下一个窗口靠它判断是否需要替换）；
        // 但过期窗口不得把「已不再登记」的目的写进去。
        if (this.current(generation)) {
          for (const row of window.modules) this.revisions.set(row.id, row.rev)
        }
        for (const { id, reason } of createFailures) observed.push({ id, message: String(reason), error: reason })
        // create 已经失败的 id 不再用“import failed”笼统记录覆盖（byId 是 last-wins，会丢原原因）。
        const failedIds = new Set(createFailures.map(failure => failure.id))
        for (const [id, entry] of this.managed) {
          if (failedIds.has(id)) continue
          if (entry.fiber?.state === ACTIVE) continue
          try {
            if (entry.fiber === undefined) throw new Error(`client-modules: ${id} import failed (see console)`)
            await entry.fiber.await()
            const record = observeInactiveEntry(loader, id, entry.fiber)
            if (record !== undefined) observed.push(record)
          } catch (error) {
            observed.push({ id, message: String(error), error })
          }
        }
        // **终态发布前**结算身份交接：订阅者在这次 publish 里就要读到一致的 mounted 事实。
        this.settlePendingHandovers()
        const failures = finalizeFailures(
          observed,
          escrow.messages,
          // 声明只认**本窗口快照**；过期结果由 generation fence 丢弃，而不是拼两代 policy。
          id => this.isolatableIn(window, id),
          fiber => this.fiberIdIn(fiber),
        )
        this.markFinalized()
        if (this.current(generation)) {
          this.publish({ syncing: false, failures: this.withQuarantineFacts(window, failures) })
        }
        // 真实错误仍然抛回给调用方（身份不变）。
        if (failed !== undefined) throw failed.reason
      } finally {
        escrow.dispose()
        this.closeWindow()
      }
    })
  }

  /**
   * Validate and apply the latest full Host graph. Changed targets cancel obsolete mounts; identical targets share pending loads.
   * @param graph - JSON-decoded graph received from the Host.
   * @returns after the queued reconciliation; per-package failures remain available in {@link state}.
   */
  sync(graph: unknown): Promise<void> {
    const manifest = parseBootManifest(graph)
    if (entryTargets(manifest) !== entryTargets(this.desired)) this.generation++
    this.desired = manifest
    const generation = this.generation
    return this.enqueue(() => this.reconcile(generation))
  }

  /**
   * Retry failed entries against the latest graph, including an unchanged revision.
   * @returns after retry settlement, with remaining errors in {@link state}.
   */
  retry(): Promise<void> {
    const generation = ++this.generation
    // 显式 retry 与“重复同一帧”不是一回事：它必须重新尝试隔离的 FAILED fiber
    //（合同：“including an unchanged revision”）。意图绑定在**这一次**排队请求上
    //（闭包参数），不放进共享状态：同时排队的过期帧即使先运行，也拿不走别人的意图。
    return this.enqueue(() => this.reconcile(generation, { explicitRetry: true }))
  }

  /**
   * Replace one entry's code in the same queue as graph updates; duplicate revisions are ignored.
   * Entries missing after a failed import are reconciled; bootstrap replacement fails before teardown.
   * @param id - Package id from a rebuilt frame.
   * @param rev - Opaque revision selecting the rebuilt artifact.
   * @returns after queued work; replacement errors reject, while per-package reconciliation errors remain in {@link state}.
   */
  reload(id: string, rev: string): Promise<void> {
    this.desired = {
      ...this.desired,
      modules: this.desired.modules.map(row => row.id === id ? { ...row, rev } : row),
    }
    return this.enqueue(async () => {
      // **窗口目标一次性固定**：manifest 与 generation 必须在任何可能触发订阅者重入的
      // publish **之前**取；后面的 desired/targetRev/identity/policy 全部派生自这份快照。
      const manifest = this.desired
      const windowGeneration = this.generation
      const targetRev = windowTargetRev(manifest, id)
      if (this.stopped || targetRev === undefined) return
      const loader = this.loader
      if (loader === undefined) throw new Error('client-modules: entries have not started')
      const entry = this.managed.get(id)
      if (entry === undefined) {
        this.modules.invalidate(id, targetRev)
        removeOwnedStyles(id)
        await this.reconcile(windowGeneration)
        return
      }
      if (this.revisions.get(id) === targetRev) return
      // HMR 会自动重放同一条 rebuilt 帧：同目标已隔离时**不重新 apply**，也不发布清除诊断的
      // syncing 帧（被抑制的重放不得伪装成健康）。新 revision/身份与显式 retry 仍会尝试。
      const targetKey = this.attemptKey(targetRev, identityOf(manifest, id))
      if (this.quarantinedTarget(id, targetKey)) return
      this.publish({ syncing: true, failures: this.snapshot.failures.filter(failure => failure.id !== id) })
      // 订阅者可能在 publish 期间同步 sync 到新图：只能与**捕获的** generation/targetRev 比较，
      // 过期就放弃（新目标由队列接手），不能再读 this.desired/this.generation 现场拼一代。
      if (!this.current(windowGeneration) || windowTargetRev(this.desired, id) !== targetRev) return
      // reload 也是一个**完整窗口**：与 start/reconcile 用同一套 escrow/归因，
      // 否则 replace 里 apply 与 cleanup 带来的事实会被 enqueue 的通用 catch 丢掉。
      this.openWindow()
      const escrow = this.escrowErrors()
      try {
        await this.replace(loader, entry, id, targetRev, identityOf(manifest, id), windowGeneration)
        // **成功返回不等于无日志**：本窗口可能只打了普通 error，或替换时旧行的 disposer
        // 抛了 cleanup。两种情况都必须 finalize 成记录（隔离资格仍由全窗安全口径决定）。
        const settled = finalizeFailures(
          [],
          escrow.messages,
          target => this.isolatableIn(manifest, target),
          fiber => this.fiberIdIn(fiber),
        )
        this.settlePendingHandovers()
        this.markFinalized()
        if (this.current(windowGeneration)) {
          this.publish({
            syncing: false,
            failures: this.withQuarantineFacts(manifest, [
              ...this.snapshot.failures.filter(failure => !settled.some(entryFailure => entryFailure.id === failure.id)),
              ...settled,
            ]),
          })
        }
      } catch (error) {
        const observed: ObservedFailure[] = [{ id, message: String(error), error }]
        const failures = [
          ...this.snapshot.failures.filter(failure => failure.id !== id),
          ...finalizeFailures(
            observed,
            escrow.messages,
            target => this.isolatableIn(manifest, target),
            fiber => this.fiberIdIn(fiber),
          ),
        ]
        this.markFinalized()
        // 过期窗口（已换图/已停止）不得把旧失败发布到当前诊断。
        if (this.current(windowGeneration)) {
          this.publish({ syncing: false, failures: this.withQuarantineFacts(manifest, failures) })
        }
        throw error
      } finally {
        escrow.dispose()
        this.closeWindow()
      }
    }, id)
  }

  /**
   * 目标图里该模块是否**显式**声明可隔离（缺省/未知 = false = 必需行）。
   * @param manifest - 本窗口的目标图快照（**不是** await 之后的 `desired`）。
   * @param id - 模块 id。
   * @returns 是否可隔离。
   */
  private isolatableIn(manifest: BootManifest, id: string): boolean {
    return manifest.modules.find(row => row.id === id)?.isolatable === true
  }

  /**
   * 该模块最近一次失败是否允许隔离（供 Web 壳的 boot 审计与 SSE 使用）。
   * @param id - 模块 id。
   * @returns 允许隔离时为 true。
   */
  failureIsolatable(id: string): boolean {
    return this.snapshot.failures.some(row => row.id === id && row.isolatable === true)
  }

  /**
   * 该模块最近一次失败记录是否带 `quarantined: true`（boot 审计与 SSE 的**同一权威**）。
   * 记录的 `quarantined` 已经包含 cleanup 否决与未归因检查，从原因重新推导会与图帧矛盾。
   * @param id - 模块 id。
   * @returns 记录存在且 `quarantined === true` 时为 true；未知/无记录为 false。
   */
  failureQuarantined(id: string): boolean {
    return this.snapshot.failures.some(row => row.id === id && row.quarantined === true)
  }

  /** 本次**操作**（一个 enqueue 任务）自己的终态标记（不是全局发布计数）。 */
  private activeOperation: { finalized: boolean, generation: number } | undefined

  /** 标记本次操作已经产出**最终事实**（enqueue 的通用 catch 不再伪造记录）。 */
  private markFinalized(): void {
    if (this.activeOperation !== undefined) this.activeOperation.finalized = true
  }

  private publish(snapshot: ClientEntryState): void {
    this.snapshot = snapshot
    for (const listener of [...this.listeners]) {
      try {
        listener()
      } catch (error) {
        // The page controller has no owning plugin Context for a scoped logger.
        console.error('client-modules: synchronization subscriber failed', error)
      }
    }
  }

  private enqueue(task: () => Promise<void>, subject = 'graph'): Promise<void> {
    // 每个任务一个**自己的**终态标记与**入队时**的代际：串行队列里后一个任务不能继承
    // 前一个的发布事实，早于新目标入队的操作也不得在失败后才“借用”新代际发布。
    const operation = { finalized: false, generation: this.generation }
    const run = this.queue.then(() => { this.activeOperation = operation; return task() })
    // Each operation reports its own failure; later operations must still run.
    this.queue = run.then(() => undefined, (error: unknown) => {
      // 操作自己已经发布过**带窗口归因**的记录（例如 reload 的 cleanup 事实）时不能覆盖它：
      // 通用兜底只用于完全没有记录的情况，否则会把“cleanup 不干净”重新洗成 quarantined。
      // 只有**本次操作自己的**终态事实已经发布时才不覆盖（不是“任何 publish”，也不是旧记录推断）。
      if (operation.finalized) return
      // 过期（已被更新目标取代）/停止后的通用兜底不得发布：此时 `this.snapshot` 属于新一代
      //（或页面已停），把旧请求的失败写上只会误导诊断。
      if (!this.current(operation.generation)) return
      // 同一 subject 只保留**本次操作**的错误（旧的同 id 记录不得留下，否则 find 会读到旧值）。
      // 兜底记录没有窗口事实，因此永远不是 quarantined/isolatable（见 failureRecord）。
      this.publish({
        syncing: false,
        failures: this.withQuarantineFacts(this.desired, [
          ...this.snapshot.failures.filter(failure => failure.id !== subject),
          failureRecord(subject, error),
        ]),
      })
    })
    return run
  }

  private current(generation: number): boolean {
    return !this.stopped && generation === this.generation
  }

  /**
   * 一次 apply 尝试的目标键：revision + 精确登记身份（缺席身份时只有 revision）。
   * @param rev - package revision the attempt compiles.
   * @param identity - target registration identity for this attempt, when the host provides one.
   */
  private attemptKey(rev: string, identity: OwnerRegistrationIdentity | undefined): string {
    return JSON.stringify([rev, identity?.sourceIncarnation ?? null, identity?.generation ?? null])
  }

  /**
   * Record the target of an apply that is about to start. The failed target stays here after a
   * failure, so a later quarantine decision can tell "same frame again" from "a new target".
   * @param id - module id.
   * @param key - target key of the attempt (`attemptKey`).
   */
  private noteAttempt(id: string, key: string): void {
    this.attempts.set(id, key)
  }

  /**
   * 同一确切目标的**自动帧**是否已被隔离事实抑制。
   *
   * 这是 reconcile 与 reload（HMR rebuilt）共用的唯一规则：fiber 仍是那次失败的 FAILED，
   * 且已结算事实的目标键就是这次要尝试的目标。显式 retry 不走这里（它的入口永不被抑制），
   * 新 revision / 新 identity 会算出不同的键，因此照常尝试。
   * @param id - module id.
   * @param key - target key of the apply this frame would start (`attemptKey`).
   */
  private quarantinedTarget(id: string, key: string): boolean {
    return this.managed.get(id)?.fiber?.state === FAILED && this.quarantineFacts.get(id)?.key === key
  }

  /**
   * Settle the window's quarantine facts and merge the ones that still describe the current
   * target into the published diagnostics.
   *
   * - 本窗口结算出 quarantined 失败 → 事实绑定 **`attempts`**（那次 apply 实际跑的目标，
   *   不是当前图随手取的目标）；非隔离失败 → 清掉该 id 的旧事实；
   * - 仍命中当前 target 且 fiber 依然 FAILED 的旧事实 → 随本窗口继续发布（诊断与抑制都要
   *   跨窗口一致，B14-3）；目标变化 / 行消失 / 已不 FAILED → 按真实合同清除。
   * @param manifest - this window's graph snapshot.
   * @param failures - failures finalized by this window.
   * @returns the failure list to publish (window failures + carried quarantine facts).
   */
  private withQuarantineFacts(manifest: BootManifest, failures: readonly ClientEntryFailure[]): ClientEntryFailure[] {
    const presented = new Map<string, ClientEntryFailure>()
    for (const failure of failures) {
      presented.set(failure.id, failure)
      if (failure.quarantined !== true) {
        this.quarantineFacts.delete(failure.id)
        continue
      }
      const row = manifest.modules.find(candidate => candidate.id === failure.id)
      if (row === undefined) continue
      // 事实绑定实际失败的目标；`attempts` 缺席（无身份宿主）时退回本窗口的目标。
      const key = this.attempts.get(failure.id) ?? this.attemptKey(row.rev, identityOf(manifest, failure.id))
      this.quarantineFacts.set(failure.id, { key, failure })
    }
    for (const [id, fact] of [...this.quarantineFacts]) {
      const row = manifest.modules.find(candidate => candidate.id === id)
      const fiber = this.managed.get(id)?.fiber
      if (row === undefined || fiber?.state !== FAILED
        || this.attemptKey(row.rev, identityOf(manifest, id)) !== fact.key) {
        this.quarantineFacts.delete(id)
        continue
      }
      if (!presented.has(id)) presented.set(id, fact.failure)
    }
    return [...presented.values()]
  }

  /** Keep ownership even when Loader rejects a module's plugin exports after inserting its entry. */
  private async create(
    loader: Loader,
    id: string,
    rev: string,
    identity: OwnerRegistrationIdentity | undefined,
    generation: number,
  ): Promise<void> {
    // 入口 fence：过期/停止的窗口不得开始一次新的 apply（`Loader.create` 会启动 fiber）。
    if (!this.current(generation)) return
    // 这次 apply 的目标必须在它开始前就记账（失败后靠它判断隔离抑制的范围）。
    this.noteAttempt(id, this.attemptKey(rev, identity))
    const options = { name: id }
    const entryId = loader.ensureId(options)
    // Bind before the plugin's apply runs so the instance reads its own exact identity;
    // commit only after the entry exists, abort without claiming it on failure.
    const token = identity === undefined ? undefined : this.identity.beginHandover(id, identity)
    try {
      await loader.create(options)
    } catch (error) {
      if (token !== undefined) this.identity.abortHandover(token)
      throw error
    } finally {
      const resolved = loader.resolve(entryId)
      this.managed.set(id, resolved)
      // 创建/失败时刻就记住 exact fiber（不依赖窗口结束后再读 managed）。
      this.noteFiber(id, resolved.fiber)
    }
    if (token === undefined) return
    // `loader.create` 只启动 fiber（vendor/loader 的 init 不等激活）：await 之后必须核窗口代际，
    // 过期窗口不得提交身份，也不得把一个「apply 时读不到自己身份」的实例留给下一窗口。
    if (!this.current(generation)) {
      this.identity.abortHandover(token)
      // 已建出的 entry 属于本窗口已开始的副作用，必须收束；但 root 正在停止时由根
      // teardown 统一回收，这里不再启动新的删除（也不能在 dispose 中重入 Loader）。
      if (!this.stopped) await this.dropUnclaimedEntry(loader, id)
      return
    }
    // 身份契约是“**成功激活后**才是 mounted”：`loader.create` 返回时 fiber 可能仍在
    // loading/pending。这种情况下把交接挂起到本窗口激活观测之后（见 start 的收尾）。
    const entry = this.managed.get(id)
    if (entry?.fiber?.state === 2 /* ACTIVE */) {
      this.identity.commitHandover(token)
      return
    }
    this.pendingHandovers.push({ id, fiber: entry?.fiber, token })
  }

  /**
   * 收束过期窗口里**已经建出**却不可能再属于自己的实例。
   * 它的 apply 已经看到（或没看到）自己那一代身份，无法在没有交接的情况下被下一窗口
   * 认领；保留它只会留下“有 fiber、无 owner”的幽灵，所以按已开始的副作用收束。
   * @param loader - root Loader owning the entry.
   * @param id - module id whose stale instance must be dropped.
   */
  private async dropUnclaimedEntry(loader: Loader, id: string, exact?: Entry): Promise<void> {
    // `exact` 是调用方手里那一个 Entry（replace 的已替换对象）；缺省取 managed 的当前值。
    const entry = exact ?? this.managed.get(id)
    if (entry === undefined) return
    const fiber = entry.fiber
    this.noteFiber(id, fiber)
    try {
      loader.remove(entry.id)
    } finally {
      // exact 实例守卫：managed 已被别的实例接管时不得顺手删掉它。
      if (this.managed.get(id) === entry) this.managed.delete(id)
      if (this.managed.get(id) === undefined) this.revisions.delete(id)
    }
    // Removed fibers no longer appear in Loader.getTasks(): drain this one exactly.
    while (fiber?.inertia !== undefined) await fiber.inertia
    // 工厂拥有的样式与其 fiber 的 cleanup 同步收束：留下的 style 会被下一窗口重复挂载。
    removeOwnedStyles(id)
  }

  /**
   * 在**新一次 apply 开始前**绑定目标 exact identity（失败实例的重试路径）。
   *
   * - 已有在飞交接（同实例）：只把它的目标身份重定向（句柄/令牌不变；异步 pending 也适用）；
   * - 只有挂载身份（同一实例原地重试失败）：先把这份 FAILED 实例的身份退役成墓碑，
   *   再开一次新交接（`retire` + `beginHandover`，**不是** adoption：FAILED 实例不是 live）；
   * - 都没有（上次失败已放弃交接）：开一次新交接并挂到本窗口的挂起表，
   *   由 `settlePendingHandovers` 在 ACTIVE 时提交、再次失败/过期/停止时放弃。
   * @param id - module id.
   * @param identity - target identity from this window's graph row.
   * @param entry - the exact entry whose fiber is about to apply again.
   */
  private bindTargetIdentity(id: string, identity: OwnerRegistrationIdentity | undefined, entry: Entry): void {
    if (identity === undefined) return
    const pending = this.identity.pendingHandoverToken(id)
    if (pending !== undefined) {
      this.identity.retargetHandover(pending, identity)
      return
    }
    if (this.identity.mountedRegistration(id) !== undefined) {
      // FAILED 实例不是 live：旧身份先退役成墓碑，重试成功后再提交新的。
      this.identity.retire(id)
    }
    const token = this.identity.beginHandover(id, identity)
    this.pendingHandovers.push({ id, fiber: entry.fiber, token })
  }

  private async replace(
    loader: Loader,
    entry: Entry,
    id: string,
    rev: string,
    identity: OwnerRegistrationIdentity | undefined,
    generation: number,
  ): Promise<void> {
    // 入口处核一次代际：过期窗口不得开始替换（prefetch/import/身份提交全部跳过）。
    if (!this.current(generation)) return
    // 台账里的 exact 实例（可能是上一窗口保留下来的 pending）。退役只针对它：同 id 已有
    // 更新实例时，本次 teardown 的 retire 不得抹掉新实例的 pending/挂载身份。
    const retiring = this.identity.registrationHandle(id)?.instance
    this.index.invalidateForReplacement(id, rev)
    // Prefetch registers the new factory without touching the live instance;
    // the old identity stays current for the whole (possibly deferred) fetch.
    await this.modules.prefetch(id)
    if (!this.current(generation)) return
    this.noteFiber(id, entry.fiber)
    await tearDownEntryFiber(entry)
    removeOwnedStyles(id)
    // The old fiber is gone; keep its identity as the bounded tombstone. If the
    // new apply fails, no newer generation is ever claimed live.
    this.identity.retire(id, retiring)
    if (!this.current(generation)) return
    const token = identity === undefined ? undefined : this.identity.beginHandover(id, identity)
    try {
      await this.modules.import(id, '', {})
      if (!this.current(generation)) {
        if (token !== undefined) this.identity.abortHandover(token)
        // 新 fiber 尚未产生（refresh 未跑），但 entry 已无 fiber：统一收束，让下一窗口
        // 按 create 重新建出并绑定它自己的交接（而不是留下一个“无 fiber 的幽灵 entry”）。
        if (!this.stopped) await this.dropUnclaimedEntry(loader, id, entry)
        return
      }
      // refresh 才会跑新代码的 apply：它的目标在这里记账（失败/隔离判断都按这一代）。
      this.noteAttempt(id, this.attemptKey(rev, identity))
      await entry.refresh()
      // refresh 才是新 fiber 产生的地方：立刻登记，失败出口同样要留有归属。
      this.noteFiber(id, entry.fiber)
      // refresh 也是 await 边界：窗口在这一刻过期时，新 fiber 可能已开始 apply，同样只能收束。
      if (!this.current(generation)) {
        if (token !== undefined) this.identity.abortHandover(token)
        if (!this.stopped) await this.dropUnclaimedEntry(loader, id, entry)
        return
      }
      await entry.fiber?.await()
      if (entry.fiber === undefined) throw new Error(`client-modules: ${id} import failed (see console)`)
      // await 之后必须核代际：换图/停止后旧窗口不得提交身份或 revision。过期时新实例
      // 已经 apply 过（它读到的是本窗口必须放弃的交接），没有任何后续窗口能认领它：
      // 必须收束掉，否则下一窗口只会 reuse（revision 未变 + mounted 缺失）→ 永久幽灵 owner。
      if (!this.current(generation)) {
        if (token !== undefined) this.identity.abortHandover(token)
        if (!this.stopped) await this.dropUnclaimedEntry(loader, id, entry)
        return
      }
      // 与 `create` 同一语义：`await fiber.await()` 收束不等于 ACTIVE。
      if (token !== undefined && identity !== undefined) {
        if (entry.fiber?.state === ACTIVE) this.identity.commitHandover(token)
        else this.pendingHandovers.push({ id, fiber: entry.fiber, token })
      }
      this.revisions.set(id, rev)
    } catch (error) {
      // 失败出口：新 fiber 可能已存在（apply 抛错），也必须归到本 id，不能变成 unknown。
      this.noteFiber(id, entry.fiber)
      if (token !== undefined) this.identity.abortHandover(token)
      throw error
    }
  }

  /**
   * Apply the latest graph for one queued request.
   * @param generation - Target generation; an obsolete request returns without touching state.
   * @param request - Intent owned by this queued request (`explicitRetry` re-applies even a
   * quarantined failure, including an unchanged revision). Never shared between requests.
   */
  private async reconcile(generation: number, request: { readonly explicitRetry?: boolean } = {}): Promise<void> {
    const retryFailed = request.explicitRetry === true
    if (!this.current(generation)) return
    const loader = this.loader
    if (loader === undefined) throw new Error('client-modules: entries have not started')
    const manifest = this.desired
    // 同一窗口的错误日志收集：首屏（start）与每个后到帧用同一个收集器，所以“同代全部
    // 失败”在两条路径上含义一致（含 failed scope 的 cleanup 抛值，任意类型）。
    this.openWindow()
    const escrow = this.escrowErrors()
    try {
      this.publish({ syncing: true, failures: [] })
      // publish 期间订阅者可能同步 sync 回别的图：先核捕获代际，再动索引/删除等副作用。
      if (!this.current(generation)) return
      const observed: ObservedFailure[] = []
      this.index.update(manifest, this.managed.keys())
      const wanted = new Set(manifest.plugins.map(row => row.id))
      for (const [id, entry] of this.managed) {
        // **每一项启动删除前**核窗口：上一次清理 await 返回后旧窗口可能已过期，
        // 此时只能收束已开始的清理，不能再启动后续行的删除（b 必须保留原 instance）。
        if (!this.current(generation)) break
        if (wanted.has(id)) continue
        const fiber = entry.fiber
        // 先捕获要退役的 exact 实例：清理 await 期间台账可能已被更新实例接管。
        const retiring = this.identity.registrationHandle(id)?.instance
        this.noteFiber(id, fiber)
        loader.remove(entry.id)
        this.managed.delete(id)
        this.revisions.delete(id)
        this.attempts.delete(id)
        this.quarantineFacts.delete(id)
        // Removed fibers no longer appear in Loader.getTasks().
        while (fiber?.inertia !== undefined) await fiber.inertia
        // 清理 await 之后仍然收束本项（上面的 retire 已发生），但后续项由循环头的窗口核验把关。
        // Keep the exact last live identity for a late graph-removal notification.
        this.identity.retire(id, retiring)
      }
      for (const row of manifest.modules) {
        if (!this.current(generation)) break
        try {
          const entry = this.managed.get(row.id)
          const targetIdentity = identityOf(manifest, row.id)
          // 目标必须和**在册**身份比较（pending 优先）。只读 `mountedRegistration` 会把
          // “尚未激活、正等依赖的实例”当成没有身份：同 rev 的新 generation 既不替换也不
          // 重定向，apply 之后读到的永远是旧代（B12-3）。
          const registered = this.identity.registration(row.id)
          const pendingToken = this.identity.pendingHandoverToken(row.id)
          // 台账里的 pending token **不等于** fiber 还没 apply：激活或 apply 进行中都可以
          // 发生在两次窗口结算之间（依赖被外部提供、异步 apply 还在闸门里）。只有真实
          // fiber 仍停在 PENDING（当前 load 周期尚无 apply）才允许就地重定向；LOADING /
          // ACTIVE / FAILED 说明这一代 apply 已经开始过，同 incarnation 换代必须走真实
          // 替换（teardown + 新 apply），不能给旧 apply 贴新代标签（B13-1 / B13-1b）。
          const fiberState = entry?.fiber?.state
          const notStarted = fiberState === FIBER_PENDING
          // A registry restart (new source incarnation) renumbers rows and generations
          // while keeping byte-identical artifacts: the live instance adopts the refreshed
          // exact identity (unsettled handover → retarget in place, mounted → adoption),
          // because the bootstrap module cannot be replaced in place. A same-incarnation
          // generation change is a reinstall: it replaces the real fiber.
          const revisionChanged = this.revisions.get(row.id) !== row.rev
          const incarnationChanged = targetIdentity !== undefined && registered !== undefined
            && targetIdentity.sourceIncarnation !== registered.sourceIncarnation
          const generationChanged = targetIdentity !== undefined && registered !== undefined
            && targetIdentity.generation !== registered.generation
          const identityChanged = incarnationChanged || generationChanged
          // 隔离抑制的范围是这个 id **上一次真正尝试的目标**，不是 id 本身（B13-2）。
          const targetKey = this.attemptKey(row.rev, targetIdentity)
          // **先**判隔离事实，再进 revisionChanged/替换分支（B14-2：替换失败后 `revisions`
          // 仍是旧值，若先走替换分支就会绕过同目标抑制）。事实必须命中本次 target，
          // 且 fiber 仍是那次失败的 FAILED；显式 retry 永不抑制。
          if (!retryFailed && this.quarantinedTarget(row.id, targetKey)) continue
          if (entry === undefined) {
            await this.modules.prefetch(row.id)
            if (!this.current(generation)) break
            await this.modules.import(row.id, '', {})
            if (!this.current(generation)) break
            await this.create(loader, row.id, row.rev, targetIdentity, generation)
            // create 内部已收束过期窗口的实例：这里不得再把那一代的 revision 写下去，
            // 否则下一窗口会因为“revision 未变且 entry 已存在”而永远不重建它。
            if (!this.current(generation)) break
            this.revisions.set(row.id, row.rev)
          } else if (entry.fiber === undefined || revisionChanged) {
            await this.replace(loader, entry, row.id, row.rev, targetIdentity, generation)
          } else if (targetIdentity !== undefined && identityChanged) {
            if (incarnationChanged) {
              // registry 重启：同一个实例采用新身份。未结算的交接就地重定向（同 fiber、
              // 同句柄），已挂载的走 adoption——都不重跑 apply。
              if (pendingToken !== undefined) {
                this.identity.retargetHandover(pendingToken, targetIdentity)
                // 未激活实例的下一次 apply 会读新身份（ACTIVE 的 adoption 不重跑 apply，
                // 保持它实际跑过的那一代记账不变）。
                if (notStarted) this.noteAttempt(row.id, targetKey)
              } else this.identity.adoptRegistration(row.id, targetIdentity)
            } else if (pendingToken !== undefined && notStarted) {
              // 真正未激活（fiber PENDING）：同实例同句柄，只更新它自己的目标身份
              //（跨调度 retry 仍保留，见 R9-2）。**下一次 apply 会读这个新身份**，所以
              // attempted target 必须一起改写，否则失败会被记到旧代上（B14-1）。
              this.identity.retargetHandover(pendingToken, targetIdentity)
              this.noteAttempt(row.id, targetKey)
            } else {
              // 同 incarnation 换代且这一代 apply 已经开始/完成：真实重装。
              await this.replace(loader, entry, row.id, row.rev, targetIdentity, generation)
              continue
            }
          }
          if (revisionChanged) continue
          // 同目标隔离已在循环头拦下（自动帧）；走到这里的 FAILED 只可能是新目标或显式 retry，
          // 都必须真的尝试一次：apply 前先绑定它自己的目标身份。
          if (entry !== undefined && entry.fiber !== undefined && entry.fiber.state === FAILED) {
            // 失败实例的在册身份已被那次失败结算放弃（或只剩过期墓碑）：新一次 apply
            // 开始前必须先绑定它自己的目标 exact identity，否则 apply 读不到身份、
            // 成功了也无人提交（B12-1 / B12-2）。绑定发生在 `fiber.update` 之前。
            this.bindTargetIdentity(row.id, targetIdentity, entry)
            this.noteAttempt(row.id, this.attemptKey(row.rev, targetIdentity))
            entry.fiber.update(entry.options.config)
          }
        } catch (error) {
          observed.push({ id: row.id, message: String(error), error })
        }
      }
      await loader.await()
      for (const [id, entry] of this.managed) {
        if (observed.some(item => item.id === id)) continue
        if (entry.fiber?.state === ACTIVE) continue
        try {
          if (entry.fiber === undefined) throw new Error(`client-modules: ${id} import failed (see console)`)
          await entry.fiber.await()
          const record = observeInactiveEntry(loader, id, entry.fiber)
          if (record !== undefined) observed.push(record)
        } catch (error) {
          // 同一 entry 同代的**全部**失败原因（聚合错误展开），供调用方分类；不再只留下字符串。
          observed.push({ id, message: String(error), error })
        }
      }
      // prune 会删掉模块表里的未用描述符：过期窗口不得动新一代刚登记的表。
      if (!this.current(generation)) return
      this.index.prune([...loader.entries()].map(entry => entry.options.name))
      // **终态发布前**结算身份交接：订阅者在这次 publish 里就要读到一致的 mounted 事实。
      this.settlePendingHandovers()
      const failures = finalizeFailures(
        observed,
        escrow.messages,
        // 声明只认**本窗口的目标快照**（`manifest` 在窗口开始时固定）：窗口内到达的
        // 新图属于下一个窗口，不在这里拼两代 policy。
        id => this.isolatableIn(manifest, id),
        fiber => this.fiberIdIn(fiber),
      )
      this.markFinalized()
      if (this.current(generation)) {
        this.publish({ syncing: false, failures: this.withQuarantineFacts(manifest, failures) })
      }
    } finally {
      // 收集器的存活区间就是整个窗口：任何出口（正常/抛错/取消/停止）都必须拆除它，
      // 否则 logger exporter 会随每帧泄漏一个。
      escrow.dispose()
      this.closeWindow()
    }
  }
}
