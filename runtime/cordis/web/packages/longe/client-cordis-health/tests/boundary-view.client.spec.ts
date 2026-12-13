import { expect, it } from 'vitest'
import {
  boundaryAvailability, boundaryRowKey, boundaryStateBadge, evidenceAvailability, evidenceBoundaryStatus,
  evidenceEntryView, evidenceRowKey,
} from '../src/client/boundary-view.ts'
import type { ConsoleBoundaryEntry, ConsoleBoundaryProjection, ConsoleInvocationEvidenceProjection } from '../../../client-cordis-console/src/client/shared.js'

const boundaryEntry = (overrides: Partial<ConsoleBoundaryEntry> = {}): ConsoleBoundaryEntry => ({
  adapterKind: 'mcp',
  instanceId: 'session-token-a',
  mountId: 'fiber-7',
  activationGeneration: 42,
  connectionEpoch: 'session-token-a',
  contractVersion: 'mcp/2025-06-18',
  state: 'ready',
  observedAt: '2026-10-24T12:00:00Z',
  source: 'Longe.Mcp.McpServerConnection',
  lastErrorCode: null,
  ...overrides,
})

const boundaryProjection = (overrides: Partial<ConsoleBoundaryProjection> = {}): ConsoleBoundaryProjection => ({
  version: 1,
  available: true,
  collectedAt: '2026-10-24T12:00:00Z',
  entries: [],
  ...overrides,
})

const evidenceProjection = (overrides: Partial<ConsoleInvocationEvidenceProjection> = {}): ConsoleInvocationEvidenceProjection => ({
  version: 1,
  available: true,
  authority: 'session-event-store',
  historyRetained: true,
  collectedAt: '2026-10-24T12:00:00Z',
  entries: [],
  ...overrides,
})

it('absent or unsupported boundary projections are never rendered as usable', () => {
  expect(boundaryAvailability(undefined)).toMatchObject({ usable: false, upgradeRequired: false, reason: 'projection-absent' })
  expect(boundaryAvailability(null)).toMatchObject({ usable: false, reason: 'projection-absent' })
  expect(boundaryAvailability(boundaryProjection({ version: 2 }))).toMatchObject({ usable: false, upgradeRequired: true })
  expect(boundaryAvailability(boundaryProjection({ available: false, reason: 'boundary-registry-absent' })))
    .toMatchObject({ usable: false, upgradeRequired: false, reason: 'boundary-registry-absent' })
  expect(boundaryAvailability(boundaryProjection())).toMatchObject({ usable: true, upgradeRequired: false })
})

it('boundary lifecycle badge only marks ready as ok and unrecognized states as unknown', () => {
  expect(boundaryStateBadge('ready')).toBe('ok')
  expect(boundaryStateBadge('starting')).toBe('info')
  expect(boundaryStateBadge('retiring')).toBe('warn')
  expect(boundaryStateBadge('unavailable')).toBe('bad')
  expect(boundaryStateBadge('disposed')).toBe('muted')
  expect(boundaryStateBadge('reconnected')).toBe('warn')
})

it('unavailable evidence sources never claim history is not retained', () => {
  expect(evidenceAvailability(undefined)).toMatchObject({ usable: false, historyRetained: null, reason: 'projection-absent' })
  expect(evidenceAvailability(evidenceProjection({ version: 2 }))).toMatchObject({ usable: false, upgradeRequired: true })
  const unavailable = evidenceProjection({ available: false, reason: 'evidence-source-absent', historyRetained: undefined })
  expect(evidenceAvailability(unavailable)).toMatchObject({ usable: false, historyRetained: null, reason: 'evidence-source-absent' })
  expect(evidenceAvailability(evidenceProjection({ historyRetained: false })))
    .toMatchObject({ usable: true, historyRetained: false })
  expect(evidenceAvailability(evidenceProjection())).toMatchObject({ usable: true, historyRetained: true })
})

it('unknown outcomes stay unknown and completed results keep their delivery axis', () => {
  expect(evidenceEntryView({ executionCertainty: 'outcome-unknown', deliveryStatus: 'delivery-unknown', businessOutcome: null }))
    .toMatchObject({ mayHaveExecuted: true, disposition: 'outcome-unknown' })
  expect(evidenceEntryView({ executionCertainty: 'completed', deliveryStatus: 'delivered', businessOutcome: 'succeeded' }))
    .toMatchObject({ mayHaveExecuted: true, disposition: 'completed' })
  expect(evidenceEntryView({ executionCertainty: 'completed', deliveryStatus: 'delivery-failed', businessOutcome: 'succeeded' }))
    .toMatchObject({ mayHaveExecuted: true, disposition: 'completed-delivery-failed' })
  expect(evidenceEntryView({ executionCertainty: 'definitely-not-dispatched', deliveryStatus: 'not-delivered', businessOutcome: null }))
    .toMatchObject({ mayHaveExecuted: false, disposition: 'not-dispatched' })
})

it('future or invalid certainty values never amplify into not-dispatched', () => {
  for (const certainty of ['future-certainty', '', 'DEFINITELY-NOT-DISPATCHED', 'canceled']) {
    expect(evidenceEntryView({ executionCertainty: certainty, deliveryStatus: 'not-delivered', businessOutcome: null }))
      .toMatchObject({ mayHaveExecuted: true, badge: 'warn', disposition: 'unknown-certainty' })
  }
})

it('row keys stay distinct for identical call ids across sessions and same-instance boundaries', () => {
  expect(evidenceRowKey({ operationId: 'call-1', attempt: 1, rowKey: 'session-a:7' }, 0))
    .not.toBe(evidenceRowKey({ operationId: 'call-1', attempt: 1, rowKey: 'session-b:7' }, 1))
  // 没有来源 rowKey 时至少靠快照 index 区分；绝不把 callId 当全局唯一。
  expect(evidenceRowKey({ operationId: 'call-1', attempt: 1, rowKey: null }, 0))
    .not.toBe(evidenceRowKey({ operationId: 'call-1', attempt: 1, rowKey: null }, 1))
  // Wasm 同 runtime 多包可能共用 instanceId：index 必须参与 key。
  expect(boundaryRowKey({ adapterKind: 'wasm', instanceId: 'runtime-guid' }, 0))
    .not.toBe(boundaryRowKey({ adapterKind: 'wasm', instanceId: 'runtime-guid' }, 1))
})

it('evidence correlation requires known-equal mount, activation and epoch', () => {
  const entries = [boundaryEntry()]
  const evidence = (overrides: { instanceId?: string; mountId?: string | null; activation?: number | null; epoch?: string | null } = {}) => ({
    operationId: 'op-1', attempt: 1,
    boundary: {
      adapterKind: 'mcp', instanceId: overrides.instanceId ?? 'session-token-a',
      mountId: overrides.mountId === undefined ? 'fiber-7' : overrides.mountId,
      activationGeneration: overrides.activation === undefined ? 42 : overrides.activation,
      connectionEpoch: overrides.epoch === undefined ? 'session-token-a' : overrides.epoch,
      contractVersion: null,
    },
    dispatchStage: 'request-sent', observationSource: null, executionCertainty: 'outcome-unknown',
    deliveryStatus: 'delivery-unknown', businessOutcome: null, retryDisposition: 'manual-verification',
    queryEntry: null, cause: null, observedAt: '2026-10-24T12:00:01Z',
  })
  expect(evidenceBoundaryStatus(evidence(), entries)).toBe('current')
  // 同一 instance 但 activation 不同：不得显示为 current。
  expect(evidenceBoundaryStatus(evidence({ activation: 43 }), entries)).toBe('stale-epoch')
  // 同一 instance 但 mount 不同：不得显示为 current。
  expect(evidenceBoundaryStatus(evidence({ mountId: 'fiber-8' }), entries)).toBe('stale-epoch')
  // 同一 instance 但 epoch 不同：旧代次。
  expect(evidenceBoundaryStatus(evidence({ epoch: 'session-token-b' }), entries)).toBe('stale-epoch')
  // 任一字段未知：保守 unverified，不冒认 current。
  expect(evidenceBoundaryStatus(evidence({ epoch: null }), entries)).toBe('unverified')
  expect(evidenceBoundaryStatus(evidence({ mountId: null }), entries)).toBe('unverified')
  expect(evidenceBoundaryStatus(evidence({ activation: null }), entries)).toBe('unverified')
  expect(evidenceBoundaryStatus({ ...evidence(), boundary: null }, entries)).toBe('unverified')
  expect(evidenceBoundaryStatus(evidence(), [])).toBe('unverified')
})

it('two wasm packages sharing a runtime instance match by mount, order-independent', () => {
  const pkgA = boundaryEntry({
    adapterKind: 'wasm', instanceId: 'runtime-1', mountId: 'pkg-a',
    activationGeneration: 1, connectionEpoch: 'epoch-a',
  })
  const pkgB = boundaryEntry({
    adapterKind: 'wasm', instanceId: 'runtime-1', mountId: 'pkg-b',
    activationGeneration: 2, connectionEpoch: 'epoch-b',
  })
  const evidenceForB = {
    operationId: 'op-1', attempt: 1,
    boundary: {
      adapterKind: 'wasm', instanceId: 'runtime-1', mountId: 'pkg-b',
      activationGeneration: 2, connectionEpoch: 'epoch-b', contractVersion: null,
    },
    dispatchStage: 'request-sent', observationSource: null, executionCertainty: 'outcome-unknown',
    deliveryStatus: 'delivery-unknown', businessOutcome: null, retryDisposition: 'manual-verification',
    queryEntry: null, cause: null, observedAt: '2026-10-24T12:00:01Z',
  }
  // 命中的是第二个包：不能因第一个（不同 mount）被误判 stale。
  expect(evidenceBoundaryStatus(evidenceForB, [pkgA, pkgB])).toBe('current')
  expect(evidenceBoundaryStatus(evidenceForB, [pkgB, pkgA])).toBe('current')
  // 证据 mount 未知时候选歧义：不冒认确定性。
  expect(evidenceBoundaryStatus({ ...evidenceForB, boundary: { ...evidenceForB.boundary, mountId: null } }, [pkgA, pkgB]))
    .toBe('unverified')
  // 同 instance 但没有候选 mount 匹配且都已知：明确异挂载。
  expect(evidenceBoundaryStatus({ ...evidenceForB, boundary: { ...evidenceForB.boundary, mountId: 'pkg-c' } }, [pkgA, pkgB]))
    .toBe('stale-epoch')
})

it('a changed session token under the same real mount is stale, not current', () => {
  // MCP 重连会换 instanceId/epoch，但真实 Cordis mount 不变。
  const entries = [boundaryEntry({ instanceId: 'session-token-new', connectionEpoch: 'session-token-new' })]
  const oldAttempt = {
    operationId: 'op-2', attempt: 1,
    boundary: { adapterKind: 'mcp', instanceId: 'session-token-old', mountId: 'fiber-7', activationGeneration: 42, connectionEpoch: 'session-token-old', contractVersion: null },
    dispatchStage: 'request-sent', observationSource: null, executionCertainty: 'outcome-unknown',
    deliveryStatus: 'delivery-unknown', businessOutcome: null, retryDisposition: 'manual-verification',
    queryEntry: null, cause: null, observedAt: '2026-10-24T12:00:01Z',
  }
  expect(evidenceBoundaryStatus(oldAttempt, entries)).toBe('stale-epoch')
  // 挂载也不存在或未知：unverified，不靠逻辑名伪关联。
  expect(evidenceBoundaryStatus(oldAttempt, [])).toBe('unverified')
  expect(evidenceBoundaryStatus({ ...oldAttempt, boundary: { ...oldAttempt.boundary, mountId: null } }, entries)).toBe('unverified')
})
