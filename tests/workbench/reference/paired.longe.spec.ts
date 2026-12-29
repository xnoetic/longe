// W12. Run a copy at the root of the pinned DSH checkout. Only test inputs and
// assertions are shared. These are DSH's production services and original test driver.
import { Context } from '@deepseek-ai/cordis'
import { createUserMessage, createMessage, createToolResultMessage, resolveRetryPolicy } from '@deepseek-ai/dsh-llm'
import { createLiveSession, mountAgentLoopTestDependencies, mountAgentLoopTestHarness } from '@deepseek-ai/dsh-agent-loop-testkit'
import { defineContentToolFixture } from '@deepseek-ai/dsh-tool-testkit'
import { ToolCallRecovery } from '@deepseek-ai/dsh-session'
import { toolPairingBalancedAfter } from '@deepseek-ai/dsh-compaction'
import { TOOL_ORDER_REST } from '@deepseek-ai/dsh-system-prompt'
import ApprovalService from '@deepseek-ai/dsh-user-approval'
import { it, expect, onTestFinished } from 'vitest'
import { z } from 'zod'
import { MockAdapter, textResponse } from './packages/core/agent-loop/tests/mock-adapter.ts'
import { resolveForkBoundary } from './packages/api/session-controller/src/fork-cut.ts'
import { SubmitMachine } from './packages/client/ui-conversation/src/client/input/machine.ts'
import { translate } from './packages/llm/llm-deepseek/src/translate.ts'
import { parseSse } from './packages/llm/llm-deepseek/src/sse.ts'
import { chunks, end, MODEL, sse, start } from './packages/llm/llm-deepseek/tests/helpers.ts'
import matrix from './paired.longe.json'

async function services(order?: string[]) {
  const ctx = new Context()
  onTestFinished(() => ctx.fiber.dispose())
  await mountAgentLoopTestDependencies(ctx, { systemPrompt: { includeHarnessIdentity: false, toolOrder: order ? [...order, TOOL_ORDER_REST] : undefined } })
  return ctx
}

const id = 'comparison'
const route = { provider: 'mock', model: 'practice' }

async function loop(script, names: string[] = [], order?: string[]) {
  const ctx = await services(order)
  const driver = await mountAgentLoopTestHarness(ctx)
  const adapter = new MockAdapter(script)
  ctx.llm.registerAdapter(['mock'], adapter)
  for (const name of names) {
    ctx.tools.register(defineContentToolFixture({
      name, description: name, parameters: { id: { type: 'string', required: true } },
      isConcurrencySafe: () => true,
      async execute(args) { return [{ type: 'text', text: args.id }] },
    }))
  }
  const agent = await driver.create(id, route)
  const send = async (text: string) => {
    const done = agent.whenIdle()
    agent.followup(createUserMessage({ source: { kind: 'user' }, content: [{ type: 'text', text }] }))
    await done
    return agent.session.snapshotEvents()
  }
  return { agent, adapter, send }
}

function tools(input) {
  return [...input.ids.flatMap((key, index) => [
    { type: 'block-start', index, blockType: 'tool-call' },
    { type: 'block-end', index, block: { type: 'tool-call', id: key, name: input.tool, arguments: JSON.stringify({ id: key }) } },
  ]), { type: 'usage', usage: { inputTokens: 8, outputTokens: 6 } },
  { type: 'finish', reason: { kind: 'tool-calls' } }]
}

async function observe(key, x) {
  switch (key) {
    case 'A01': {
      const ctx = await services()
      const driver = await mountAgentLoopTestHarness(ctx)
      const first = await driver.create(id, { ...route, model: x.initial })
      const second = await driver.create('second', { ...route, model: x.initial })
      first.model.select({ ...route, model: x.next })
      return { first: first.model.current().model, second: second.model.current().model }
    }
    case 'A02': {
      const machine = new SubmitMachine()
      const enter = draft => machine.dispatch({ type: 'enter', mode: 'queue', draft, occurrences: [], quotes: [], attachmentIds: [] })
      const blank = enter(x.empty)
      const first = enter(x.draft)
      const second = enter(x.next)
      const settled = machine.dispatch({ type: 'sink-settled', attempt: first[0].attempt, ok: true, outcome: { kind: 'success' } })
      expect(settled.map(effect => effect.type)).toContain('commit-draft')
      const next = enter(x.next)
      return { emptyAccepted: blank.length > 0, accepted: first.length + second.length, nextPreserved: next[0].draft === x.next }
    }
    case 'A03':
    case 'A05': {
      const { adapter, send, agent } = await loop([tools(x), textResponse('end')], [x.tool])
      const log = await send(x.question)
      const calls = log.filter(e => e.type === 'tool/call').map(e => e.data.callId)
      const results = agent.session.deriveMessages().filter(m => m.role === 'tool').map(m => m.toolCallId)
      if (key === 'A05') return { calls, results }
      return { requests: adapter.requests.length, tools: calls.length, results: results.length,
        final: log.filter(e => e.type === 'turn/end' && e.data.reason.kind === 'completed').length }
    }
    case 'A04': {
      const ctx = await services()
      await ctx.plugin(ApprovalService)
      const session = await createLiveSession(ctx, { id })
      if (x.open) session.append('turn/start', { turn: 1 })
      await expect(ctx.approval.request({ agent: { session }, toolName: x.tool })).rejects.toThrow(/outside an open turn/)
      return { accepted: session.snapshotEvents().some(e => e.type === 'approval/asked'),
        decisions: session.snapshotEvents().filter(e => e.type === 'approval/decided').length }
    }
    case 'A06': {
      const ctx = await services()
      const session = await createLiveSession(ctx, { id })
      session.append('turn/start', { turn: 1 })
      session.append('step/start', { turn: 1, step: 1 })
      const leave = ctx.systemPrompt.section({ name: 'material', order: 1, text: x.marker, retirement: 'retired' })
      const assemble = async () => {
        const updates = (await ctx.systemPrompt.assemble({ session })).systemUpdates(false)
        for (const { message, intent } of updates) session.append('system/message', { turn: 1, step: 1, message }, intent)
        return updates.map(u => u.message.content.map(c => c.text)).flat()
      }
      const first = await assemble()
      leave()
      const next = await assemble()
      return { admitted: first.includes(x.marker), retired: next.includes('retired') && !next.includes(x.marker) }
    }
    case 'A07': {
      const session = await createLiveSession(await services(), { id })
      const action = session.append('assistant/message', { turn: 1, step: 1, stream: [], message: createMessage({
        role: 'assistant', source: { kind: 'model', ...route },
        content: [{ type: 'tool-call', id: x.call, name: x.tool, arguments: '{}' }],
      }) }, { surfaceOp: 'append' })
      const result = session.append('tool/result', { turn: 1, step: 1, message: createToolResultMessage({
        callId: x.call, content: [{ type: 'text', text: 'result' }], isError: false,
      }) }, { surfaceOp: 'append' })
      return { afterCall: toolPairingBalancedAfter(session, action.seq), afterResult: toolPairingBalancedAfter(session, result.seq) }
    }
    case 'A08': {
      const frames = [start, { type: 'content_block_start', index: 0, content_block: { type: 'text', text: '' } },
        { type: 'content_block_delta', index: 0, delta: { type: 'text_delta', text: x.text } },
        { type: 'content_block_stop', index: 0 }, ...end()]
      const read = async data => {
        const raw = new TextEncoder().encode(sse(data))
        const body = new ReadableStream({ start(ctrl) {
          for (let i = 0; i < raw.length; i += x.chunk) ctrl.enqueue(raw.slice(i, i + x.chunk))
          ctrl.close()
        } })
        return chunks(translate(parseSse(body, () => {}), MODEL))
      }
      const events = await read(frames)
      const part = await read(frames.slice(0, -1)).then(() => false, e => e.code === 'STREAM_CLOSED')
      return { reassembled: events.filter(e => e.type === 'text-delta').map(e => e.text).join('') === x.text,
        committed: events.filter(e => e.type === 'finish').length, eofRejected: part }
    }
    case 'A09': {
      const { agent, adapter, send } = await loop([textResponse('end')])
      agent.cancel({ kind: 'user' })
      const log = await send(x.question)
      return { requests: adapter.requests.length, completed: log.some(e => e.type === 'turn/end' && e.data.reason.kind === 'completed') }
    }
    case 'A10': {
      let recordedBeforeDispatch = false
      const { agent, adapter, send } = await loop([() => {
        const log = agent.session.snapshotEvents()
        recordedBeforeDispatch = ['request/header', 'request/context'].every(type => log.some(e => e.type === type))
        return textResponse('end')
      }])
      const storedTurn1 = await send(x.question)
      const turn1End = storedTurn1.findLast(e => e.type === 'turn/end')!
      const crashedMsg = createUserMessage({ source: { kind: 'user' }, content: [{ type: 'text', text: x.crashedQuestion }] })
      const withCrashedTurn2 = [
        ...storedTurn1,
        { type: 'turn/start', seq: storedTurn1.length, time: turn1End.time + 1, data: { turn: 2 } },
        { type: 'user/message', seq: storedTurn1.length + 1, time: turn1End.time + 2, surfaceOp: 'append', data: { turn: 2, step: 1, message: crashedMsg } },
      ]
      const cutTwoTurns = resolveForkBoundary(withCrashedTurn2 as any, { kind: 'latest-completed-turn' })
      const onlyCrashed = [
        { type: 'turn/start', seq: 0, time: 1, data: { turn: 1 } },
        { type: 'user/message', seq: 1, time: 2, surfaceOp: 'append', data: { turn: 1, step: 1, message: crashedMsg } },
      ]
      const cutSingleCrashed = resolveForkBoundary(onlyCrashed as any, { kind: 'latest-completed-turn' })
      return {
        recordedBeforeDispatch,
        requests: adapter.requests.length,
        forkOmitsUnrecoveredTurn: cutTwoTurns === storedTurn1.at(-1)!.seq && cutTwoTurns < storedTurn1.length,
        forkRejectsOnlyUnrecoveredTurn: cutSingleCrashed === undefined,
      }
    }
    case 'A11': {
      const tracker = new ToolCallRecovery()
      const common = { turn: 1, step: 1 }
      tracker.observe({ type: 'step/start', seq: 1, time: 10, data: common })
      const content = [x.started, x.pending].map(call => ({ type: 'tool-call', id: call, name: x.tool, arguments: '{}' }))
      tracker.observe({ type: 'assistant/message', seq: 2, time: 11, surfaceOp: 'append',
        data: { ...common, stream: [], message: createMessage({ role: 'assistant', source: { kind: 'model', ...route }, content }) } })
      tracker.observe({ type: 'tool/call', seq: 3, time: 12, data: { ...common, callId: x.started, name: x.tool, arguments: '{}' } })
      const repairs = tracker.results()
      const codes = Object.fromEntries(repairs.map(e => [e.data.message.toolCallId, e.data.error.code]))
      for (const e of repairs) tracker.observe(e)
      return { started: codes[x.started], pending: codes[x.pending], duplicate: tracker.results().length }
    }
    case 'A12': {
      const policy = resolveRetryPolicy({ mode: x.mode }, 'provider.retryPolicy')
      return { retry: [...policy.retryableCodes], retries: policy.maxRetries, maximum: policy.maxDelayMs,
        delays: Array.from({ length: policy.maxRetries }, (_, i) => Math.min(policy.maxDelayMs, policy.initialDelayMs * 2 ** i)) }
    }
    case 'A13': {
      const ctx = await services()
      const session = await createLiveSession(ctx, { id })
      for (const key of [x.valid, x.bad]) {
        await ctx.sessionProjections.register({
          key: 'test/' + key, stateSchema: z.number(), stateVersion: 1, init: () => 0,
          apply: n => n + 1,
          wire: { viewSchema: z.number(), view: n => key === x.bad && n ? 'invalid' : n },
        })
      }
      const seen: string[] = []
      ctx.sessionProjections.onEventChanged((_s, changes) => seen.push(...changes.map(c => c.key)))
      session.append('turn/start', { turn: 1 })
      return { healthy: seen.includes('test/' + x.valid), failedViewPublished: seen.includes('test/' + x.bad) }
    }
    case 'A14': {
      const { send, adapter } = await loop([textResponse('end')], [...x.order].reverse(), x.order)
      await send(x.question)
      return { tools: adapter.requests[0].tools.map(t => t.name) }
    }
    default: throw new Error('Unexpected comparison ' + key)
  }
}

it.each(Object.entries(matrix))('%s compares observable facts', async (key, row) => {
  expect(await observe(key, row.input)).toEqual(row.facts)
})
