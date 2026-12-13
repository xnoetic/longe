/**
 * 契约拒收的跨 bundle 结构化标记（#1040）。
 *
 * 第三方浏览器包声明了宿主不支持的契约版本时，登记面必须**大声**拒收；但这类拒收
 * 不该让健康的宿主失效。判据不能是 `instanceof`（跨 bundle / 跨 realm 会失配），也不能
 * 是 `message` 正则（文案可被模仿）：它是一个**带版本的结构化标记**，由生产方（ui-modes
 * 的契约 guard）把它挂到抛错的 `cause` 上，由本模块按**精确字段**校验。
 *
 * 本模块是低层模块系统的一部分（不依赖任何 UI 包）：只做形状校验与从失败原因里提取，
 * 不认识模式/视图的语义。标记的字段语义由生产方（`@longe/client-ui-modes`）负责。
 * @module @longe/client-modules/client
 */

/** 标记名：任何携带它的对象都声称“一次契约版本拒收”。 */
export const CONTRACT_REJECTION_MARKER = 'longe/contract-rejection'
/** 标记版本；新增字段必须递增并同时更新校验面。 */
export const CONTRACT_REJECTION_VERSION = 1

/** 一次契约版本拒收的结构化原因（精确形状，跨 bundle 可校验）。 */
export interface ContractRejectionCause {
  /** 固定标记名。 */
  readonly marker: typeof CONTRACT_REJECTION_MARKER
  /** 标记版本。 */
  readonly markerVersion: typeof CONTRACT_REJECTION_VERSION
  /** 被拒收的契约种类。 */
  readonly contract: 'mode' | 'view'
  /** 被拒收的贡献 id（模式 id / 视图 id），用于诊断。 */
  readonly id: string
  /** 贡献声明的契约版本。 */
  readonly declared: number
  /** 宿主支持的契约版本。 */
  readonly supported: number
}

/**
 * 按精确字段校验一次契约拒收标记。
 * @param value - 待校验的值（失败原因、`Error.cause` 等）。
 * @returns 结构化的拒收原因；任何字段缺失/类型不符/版本未知都返回 `undefined`。
 */
export function contractRejectionOf(value: unknown): ContractRejectionCause | undefined {
  if (typeof value !== 'object' || value === null) return undefined
  const cause = value as Record<string, unknown>
  if (cause.marker !== CONTRACT_REJECTION_MARKER) return undefined
  if (cause.markerVersion !== CONTRACT_REJECTION_VERSION) return undefined
  if (cause.contract !== 'mode' && cause.contract !== 'view') return undefined
  if (typeof cause.id !== 'string' || cause.id === '') return undefined
  if (!isVersion(cause.declared) || !isVersion(cause.supported)) return undefined
  return value as ContractRejectionCause
}

function isVersion(value: unknown): value is number {
  return typeof value === 'number' && Number.isSafeInteger(value) && value >= 0
}

/**
 * 把一个失败原因展开成“同一次失败的全部原因”：`AggregateError.errors` 的每个子错误加上
 * 自身；其余原因保持原样（含普通 `Error`、非 `Error` 值）。用于“同一 entry 同代的所有
 * 失败都必须被核清”，不允许只读最后一条。
 * @param reason - fiber 抛出的失败原因。
 * @returns 展开后的原因列表（恒非空）。
 */
export function expandFailureReasons(reason: unknown): readonly unknown[] {
  const errors = (reason as { errors?: unknown } | null)?.errors
  if (Array.isArray(errors) && errors.length > 0) return errors.flatMap(error => expandFailureReasons(error))
  return [reason]
}

/**
 * 一条失败原因是否是**纯粹的**契约版本拒收：原因是标记本身，或原因（含聚合子错误）的
 * `cause` 链上带标记；任何一个非标记原因都会让它判为 `false`。
 * @param reason - 单条失败原因。
 * @returns 是否为契约版本拒收。
 */
export function isContractRejection(reason: unknown): boolean {
  if (contractRejectionOf(reason) !== undefined) return true
  const cause = (reason as { cause?: unknown } | null | undefined)?.cause
  return contractRejectionOf(cause) !== undefined
}

/**
 * Structured rejection behind one failure reason: the reason itself or its `cause`.
 * Kept here so the static shell reaches it through
 * {@link ClientModuleLoader.classifyFailures} instead of importing the dynamic
 * `./client` bundle for values.
 * @param reason - one failure reason (an Error carrying a rejection `cause`, a marker object, …).
 * @returns the structured cause, or `undefined` when the reason is not a contract rejection.
 */
export function rejectionCauseOf(reason: unknown): ContractRejectionCause | undefined {
  return contractRejectionOf(reason)
    ?? contractRejectionOf((reason as { cause?: unknown } | null | undefined)?.cause)
}
