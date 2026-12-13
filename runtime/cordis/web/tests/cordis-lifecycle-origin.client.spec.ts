// #1039：Cordis 生命周期来源事实的正式回归（真 Context / 真 Logger / 真实 apply→自动 rollback）。
//
// 合同：`_reload`（apply）与 `_unload`（cleanup）的真实 catch 里，每次记录都新建一个
// logger facade，并在其 meta 上携带 `origin = { phase, fiber }`；传给 logger 的仍是**原 reason**
// （原 args[0]、message/stack、cause/AggregateError 展开都不变）。`lifecycleOriginOf` 只认可
// 本模块真实创建并登记进内部 WeakSet 的**那个对象**——复制后篡改 phase/fiber 的必须被拒。
import { describe, expect, it } from 'vitest'
import { Context, Logger, lifecycleOriginOf } from '@longe/cordis'

/** 一次真实 apply→自动回滚的生命周期样本。 */
interface Sample {
  readonly messages: readonly { args: readonly unknown[], fiber?: WeakRef<unknown> }[]
  readonly exactFiber: unknown
  readonly applied: number
  readonly disposed: number
  readonly caught: unknown
}

/**
 * 用真 Context 跑一次「apply 里注册 disposer 再抛错」的插件，收集它产生的全部日志。
 * @param reason - apply 与 cleanup 共同抛出的原因（会按 Cordis 既有归一合同处理）。
 * @returns 真实样本。
 */
async function lifecycle(reason: unknown): Promise<Sample> {
  const ctx = new Context()
  const messages: { args: readonly unknown[], fiber?: WeakRef<unknown> }[] = []
  const remove = ctx.logger.exporter({ export: (message: { args: readonly unknown[], fiber?: WeakRef<unknown> }) => { messages.push(message) } })
  let exactFiber: unknown
  let applied = 0
  let disposed = 0
  const task = ctx.plugin({
    apply(c: { fiber: unknown, effect: (fn: () => () => void) => void }) {
      exactFiber = c.fiber
      applied += 1
      c.effect(() => () => { disposed += 1; throw reason })
      throw reason
    },
  } as never)
  let caught: unknown
  try { await task } catch (error) { caught = error }
  remove()
  await ctx.fiber.dispose()
  await ctx.fiber.await()
  return { messages, exactFiber, applied, disposed, caught }
}

/** 取某阶段的全部来源事实（无来源的日志会被过滤掉）。 */
function originsOf(sample: Sample, phase: 'apply' | 'cleanup') {
  return sample.messages
    .map((message) => ({ message, origin: lifecycleOriginOf(message) }))
    .filter((row) => row.origin?.phase === phase)
}

describe('cordis lifecycle origin (#1039)', () => {
  it('a same-Error apply failure and its automatic cleanup rollback are both attributed to the exact fiber', async () => {
    const shared = new Error('same apply cleanup')
    const sample = await lifecycle(shared)
    expect(sample.applied).toBe(1)
    expect(sample.disposed).toBe(1)
    expect(sample.caught).toBe(shared)
    const applyOrigins = originsOf(sample, 'apply')
    const cleanupOrigins = originsOf(sample, 'cleanup')
    expect(applyOrigins.length).toBeGreaterThan(0)
    expect(cleanupOrigins.length).toBeGreaterThan(0)
    // 同一 Error 在两阶段各有一条**原对象**日志，且来源各自正确（不会被后一次覆写）。
    expect(applyOrigins[0]!.message.args[0]).toBe(shared)
    expect(cleanupOrigins[0]!.message.args[0]).toBe(shared)
    // exact fiber 归属：origin.fiber 与 logger 的 message.fiber 都指向本次 fiber。
    for (const row of [...applyOrigins, ...cleanupOrigins]) {
      expect(row.origin!.fiber.deref()).toBe(sample.exactFiber)
    }
  })

  it('a fresh cleanup Error keeps its own original identity and cleanup phase', async () => {
    const applyReason = new Error('apply failed')
    const cleanupReason = new Error('cleanup exploded')
    const ctx = new Context()
    const messages: { args: readonly unknown[] }[] = []
    const remove = ctx.logger.exporter({ export: (message: { args: readonly unknown[] }) => { messages.push(message) } })
    try {
      await ctx.plugin({
        apply(c: { effect: (fn: () => () => void) => void }) {
          c.effect(() => () => { throw cleanupReason })
          throw applyReason
        },
      } as never)
    } catch { /* 期望失败 */ }
    remove()
    await ctx.fiber.dispose()
    await ctx.fiber.await()
    const applyRow = messages.map((message) => ({ message, origin: lifecycleOriginOf(message) })).find((row) => row.origin?.phase === 'apply')
    const cleanupRow = messages.map((message) => ({ message, origin: lifecycleOriginOf(message) })).find((row) => row.origin?.phase === 'cleanup')
    expect(applyRow?.message.args[0]).toBe(applyReason)
    expect(cleanupRow?.message.args[0]).toBe(cleanupReason)
  })

  it('non-Error reasons follow the existing composeError normalization and stay attributed', async () => {
    for (const reason of ['plain string', { plain: 'object' }]) {
      const sample = await lifecycle(reason)
      expect(sample.applied).toBe(1)
      expect(sample.disposed).toBe(1)
      // 既有合同：非 Error 原因会被归一成 `Error(String(reason))`。
      expect(sample.caught).toBeInstanceOf(Error)
      expect((sample.caught as Error).message).toBe(String(reason))
      const rows = [...originsOf(sample, 'apply'), ...originsOf(sample, 'cleanup')]
      expect(rows.length).toBeGreaterThan(0)
      for (const row of rows) {
        expect(row.message.args[0]).toBeInstanceOf(Error)
        expect(typeof (row.message.args[0] as Error).stack).toBe('string')
      }
    }
  })

  it('cause and AggregateError expansion keep original args identity and per-line origin', async () => {
    const inner = new Error('inner cause')
    const outer = new Error('outer error', { cause: inner })
    const sample = await lifecycle(outer)
    const applyMessages = sample.messages.filter((message) => lifecycleOriginOf(message)?.phase === 'apply')
    expect(applyMessages.length).toBe(2)
    expect(applyMessages.map((message) => message.args[0])).toEqual([inner, outer])

    const one = new Error('aggregate child one')
    const two = new Error('aggregate child two')
    const aggregate = await lifecycle(new AggregateError([one, two], 'aggregate parent'))
    const aggregateApply = aggregate.messages.filter((message) => lifecycleOriginOf(message)?.phase === 'apply')
    expect(aggregateApply.map((message) => message.args[0])).toEqual([one, two])
  })

  it('ordinary same-shape logs carry no trusted origin, and later logs stay unmarked', async () => {
    const ctx = new Context()
    const messages: { origin?: unknown, args: readonly unknown[] }[] = []
    const remove = ctx.logger.exporter({ export: (message: { args: readonly unknown[] }) => { messages.push(message as never) } })
    // 普通插件自造同形 origin（含真实 fiber 引用）——不得被认可。
    const logger = ctx.logger('ordinary-plugin')
    logger.meta = { ...logger.meta, origin: { phase: 'apply', fiber: new WeakRef(ctx.fiber) } }
    logger.error(new Error('ordinary same-shape log'))
    expect(lifecycleOriginOf(messages[0])).toBeUndefined()
    // 生命周期 catch 之后再打普通日志：不得继承上一次的来源。
    try { await ctx.plugin({ apply() { throw new Error('boot failure') } } as never) } catch { /* 期望失败 */ }
    ctx.logger.error(new Error('plain log after lifecycle'))
    expect(lifecycleOriginOf(messages[messages.length - 1])).toBeUndefined()
    remove()
    await ctx.fiber.dispose()
    await ctx.fiber.await()
  })

  it('a copied-and-mutated real cleanup origin is rejected', async () => {
    const sample = await lifecycle(new Error('real cleanup source'))
    const cleanupRow = originsOf(sample, 'cleanup')[0]
    expect(cleanupRow).toBeDefined()
    const ctx = new Context()
    const messages: { origin?: unknown }[] = []
    const remove = ctx.logger.exporter({ export: (message: { origin?: unknown }) => { messages.push(message) } })
    const logger = ctx.logger('forger')
    // 复制真实来源后篡改 phase 与 fiber（模拟 Lead v13 的反例）。
    logger.meta = { ...logger.meta, origin: { ...(cleanupRow!.origin as object), phase: 'apply', fiber: new WeakRef(ctx.fiber) } }
    logger.error(new Error('forged lifecycle origin'))
    expect(lifecycleOriginOf(messages[0])).toBeUndefined()
    // 正向对照：未篡改的真实来源仍可读。
    expect(lifecycleOriginOf(cleanupRow!.message)?.phase).toBe('cleanup')
    remove()
    await ctx.fiber.dispose()
    await ctx.fiber.await()
  })
})

// Logger 仅用于格式化对照：确保原 message/stack 仍在（不依赖 origin）。
describe('cordis lifecycle origin formatting', () => {
  it('keeps the original message and stack in the formatted line', async () => {
    const reason = new Error('formatted failure')
    const ctx = new Context()
    const messages: { args: readonly unknown[] }[] = []
    const exporter = { export: (message: { args: readonly unknown[] }) => { messages.push(message) } }
    const remove = ctx.logger.exporter(exporter)
    try { await ctx.plugin({ apply() { throw reason } } as never) } catch { /* 期望失败 */ }
    remove()
    await ctx.fiber.dispose()
    await ctx.fiber.await()
    const formatted = messages.map((message) => Logger.format(exporter as never, message as never)).join('\n')
    expect(formatted).toContain('formatted failure')
    expect(formatted).toContain(reason.stack!.split('\n')[0]!)
  })
})
