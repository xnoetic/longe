import type { ConsoleBoundaryEntry, ConsoleBoundaryProjection, ConsoleInvocationEvidenceEntry, ConsoleInvocationEvidenceProjection } from '../../../client-cordis-console/src/client/shared.js'

/**
 * 边界行的展示 key：身份 + 快照内稳定 index。同一 snapshot 的注册顺序稳定；
 * Wasm 同 runtime 多包可能共用 instanceId，单靠 adapterKind:instanceId 会撞 key。
 */
export function boundaryRowKey(
  entry: Pick<ConsoleBoundaryEntry, 'adapterKind' | 'instanceId'>,
  index: number,
): string {
  return `${entry.adapterKind}:${entry.instanceId}:${index}`
}

/**
 * 证据行的展示 key：优先来源盖章的 rowKey（如 session id + seq），否则退回
 * operationId:attempt:index。两个会话可合法拥有同一 callId/attempt，不把
 * operationId 当全局唯一。
 */
export function evidenceRowKey(
  entry: Pick<ConsoleInvocationEvidenceEntry, 'operationId' | 'attempt' | 'rowKey'>,
  index: number,
): string {
  return entry.rowKey ?? `${entry.operationId}:${entry.attempt}:${index}`
}

/** 本客户端能渲染的边界/证据投影版本；不认识的版本必须提示升级，不得猜测语义。 */
export const CONSOLE_BOUNDARY_VERSION = 1

export type ConsoleBadge = 'ok' | 'warn' | 'bad' | 'muted' | 'info'

export interface ProjectionAvailability {
  /** 投影可用且版本受支持；false 时条目不得渲染为成功。 */
  usable: boolean
  /** 需要升级控制台：版本不受支持，不得渲染条目。 */
  upgradeRequired: boolean
  /** 不可用原因（服务端结构化 reason），由面板映射文案。 */
  reason: string | null
}

/**
 * 边界投影的可用性判定。缺字段（旧服务端）与显式不可用都返回 `usable: false`：
 * 观察不到不是「没有边界」，更不能渲染成绿色。
 */
export function boundaryAvailability(
  projection: ConsoleBoundaryProjection | null | undefined,
): ProjectionAvailability {
  if (projection === null || projection === undefined) {
    return { usable: false, upgradeRequired: false, reason: 'projection-absent' }
  }
  if (projection.version !== CONSOLE_BOUNDARY_VERSION) {
    return { usable: false, upgradeRequired: true, reason: 'unsupported-projection-version' }
  }
  if (!projection.available) {
    return { usable: false, upgradeRequired: false, reason: projection.reason ?? 'boundary-unavailable' }
  }
  return { usable: true, upgradeRequired: false, reason: null }
}

/** 边界生命周期状态的徽章；ready 才是绿色，未识别状态按未知警告。 */
export function boundaryStateBadge(state: string): ConsoleBadge {
  switch (state) {
    case 'ready': return 'ok'
    case 'starting': return 'info'
    case 'retiring': return 'warn'
    case 'unavailable': return 'bad'
    case 'disposed': return 'muted'
    default: return 'warn'
  }
}

/**
 * 调用证据投影的可用性判定。不可用时 `historyRetained` 为 null（不可观察）——
 * 不能把来源缺席渲染成「历史未保留」，更不能渲染成空集成功。
 */
export function evidenceAvailability(
  projection: ConsoleInvocationEvidenceProjection | null | undefined,
): ProjectionAvailability & { historyRetained: boolean | null } {
  if (projection === null || projection === undefined) {
    return { usable: false, upgradeRequired: false, historyRetained: null, reason: 'projection-absent' }
  }
  if (projection.version !== CONSOLE_BOUNDARY_VERSION) {
    return { usable: false, upgradeRequired: true, historyRetained: null, reason: 'unsupported-projection-version' }
  }
  if (!projection.available) {
    return {
      usable: false,
      upgradeRequired: false,
      historyRetained: null,
      reason: projection.reason ?? 'evidence-unavailable',
    }
  }
  return { usable: true, upgradeRequired: false, historyRetained: projection.historyRetained === true, reason: null }
}

export interface EvidenceEntryView {
  /** execution certainty 为未执行证明之外的不确定：远端可能已执行。 */
  mayHaveExecuted: boolean
  /** 仅作展示的徽章；不构成任何动作许可。 */
  badge: ConsoleBadge
  /** 摘要文案键，由面板映射到 locale；不是可执行动作。 */
  disposition: string
}

/** 证据条目与当前活动边界的关联判定；不判定可复用，也不提供任何动作。 */
export type EvidenceBoundaryStatus = 'current' | 'stale-epoch' | 'unverified'

/** 关联判定只看这三个已知字段；两侧均可缺省。 */
type IdentityFields = Pick<ConsoleBoundaryEntry, 'mountId' | 'activationGeneration' | 'connectionEpoch'>

/** 三个已知字段全部相等（任一未知即不成立）。 */
function allKnownEqual(a: IdentityFields, b: IdentityFields): boolean {
  return a.mountId !== null && b.mountId !== null && a.mountId === b.mountId
    && a.activationGeneration !== null && b.activationGeneration !== null
    && a.activationGeneration === b.activationGeneration
    && a.connectionEpoch !== null && b.connectionEpoch !== null
    && a.connectionEpoch === b.connectionEpoch
}

/** 存在至少一个已知且不相等的字段（明确异代/异挂载）。 */
function hasKnownDifference(a: IdentityFields, b: IdentityFields): boolean {
  return (a.mountId !== null && b.mountId !== null && a.mountId !== b.mountId)
    || (a.activationGeneration !== null && b.activationGeneration !== null
      && a.activationGeneration !== b.activationGeneration)
    || (a.connectionEpoch !== null && b.connectionEpoch !== null && a.connectionEpoch !== b.connectionEpoch)
}

/**
 * 把一条证据关联到当前活动边界：
 * - 先按 adapter kind + instance 收集候选（Wasm 同 runtime 多包会共用 instance）。
 *   候选里有 mount 与证据一致的，只在一致子集里判断；无一致子集且所有候选的
 *   mount 已知但不匹配才判 stale，否则歧义/未知一律 unverified。
 * - 在候选集里：恰有一个候选三个字段已知且全等才 current；多个全等候选是歧义，
 *   unverified；所有候选都有已知不等字段才 stale-epoch；其余含未知字段的候选
 *   不得冒认 stale 或 current。
 * - instance 完全无候选时（MCP 重连会换 session token），可沿稳定真实 mount
 *   找到当前边界：找到即 stale（旧实例/旧代次仅历史），找不到则 unverified；
 *   不把逻辑名伪关联成 current。
 * - 候选按数组顺序无依赖：交换候选顺序结果不变；不做任何动作授权，UI 不提供
 *   “复用/重试”控件。
 */
export function evidenceBoundaryStatus(
  entry: Pick<ConsoleInvocationEvidenceEntry, 'boundary'>,
  boundaries: ConsoleBoundaryEntry[],
): EvidenceBoundaryStatus {
  const identity = entry.boundary
  if (identity === null || identity === undefined) return 'unverified'
  const sameInstance = boundaries.filter(b =>
    b.adapterKind === identity.adapterKind && b.instanceId === identity.instanceId)
  if (sameInstance.length === 0) {
    if (identity.mountId === null) return 'unverified'
    const byMount = boundaries.find(b =>
      b.adapterKind === identity.adapterKind && b.mountId !== null && b.mountId === identity.mountId)
    return byMount === undefined ? 'unverified' : 'stale-epoch'
  }

  let candidates = sameInstance
  if (identity.mountId !== null) {
    const byMount = sameInstance.filter(b => b.mountId === identity.mountId)
    if (byMount.length > 0) {
      candidates = byMount
    } else if (sameInstance.every(b => b.mountId !== null)) {
      // 同 instance 的候选挂载都已知且都不是证据的挂载：明确异挂载。
      return 'stale-epoch'
    } else {
      // 有候选挂载未知：可能匹配，不得冒认 stale。
      return 'unverified'
    }
  }

  const identityAsFields: IdentityFields = {
    mountId: identity.mountId,
    activationGeneration: identity.activationGeneration,
    connectionEpoch: identity.connectionEpoch,
  }
  const equal = candidates.filter(b => allKnownEqual(identityAsFields, b))
  if (equal.length === 1) return 'current'
  if (equal.length > 1) return 'unverified'
  if (candidates.every(b => hasKnownDifference(identityAsFields, b))) return 'stale-epoch'
  return 'unverified'
}

/**
 * 单条证据的展示判定。两轴保持独立：业务完成但交付失败仍显示业务完成，
 * 不因交付失败改写成「远端未执行」；Unknown 永不渲染为成功，也不产生重试动作。
 */
export function evidenceEntryView(entry: {
  executionCertainty: string
  deliveryStatus: string
  businessOutcome: string | null
}): EvidenceEntryView {
  if (entry.executionCertainty === 'outcome-unknown') {
    return { mayHaveExecuted: true, badge: 'warn', disposition: 'outcome-unknown' }
  }
  if (entry.executionCertainty === 'completed') {
    const delivered = entry.deliveryStatus === 'delivered'
    return {
      mayHaveExecuted: true,
      badge: delivered ? 'info' : 'warn',
      disposition: delivered ? 'completed' : 'completed-delivery-failed',
    }
  }
  if (entry.executionCertainty === 'definitely-not-dispatched') {
    return { mayHaveExecuted: false, badge: 'muted', disposition: 'not-dispatched' }
  }
  // 未知或未来枚举：只能保守记为 Unknown，不得放大成「未派发」或成功。
  return { mayHaveExecuted: true, badge: 'warn', disposition: 'unknown-certainty' }
}
