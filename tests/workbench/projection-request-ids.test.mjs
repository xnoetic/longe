// D-112 (#302): Offline Node unit tests for trajectory projection, search, and read-only
// inspector rendering/copying of providerRequestId and providerTraceId.
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { test } from 'node:test'
import vm from 'node:vm'

const root = join(dirname(fileURLToPath(import.meta.url)), '../..')

function loadWorkbenchTrajectory() {
  const projectionSrc = readFileSync(join(root, 'apps/workbench/projection.js'), 'utf8')
  const renderSrc = readFileSync(join(root, 'apps/workbench/render.js'), 'utf8')
  const trajectorySrc = readFileSync(join(root, 'apps/workbench/trajectory.js'), 'utf8')

  const copied = []
  const makeEl = (tag, text, cls) => {
    const attrs = new Map()
    const classes = new Set(cls ? cls.split(/\s+/).filter(Boolean) : [])
    const el = {
      localName: tag,
      tagName: tag.toUpperCase(),
      textContent: text ?? '',
      value: '',
      title: '',
      type: '',
      hidden: false,
      disabled: false,
      tabIndex: 0,
      scrollTop: 0,
      dataset: {},
      style: {},
      children: [],
      classList: {
        add: (...c) => c.forEach(x => classes.add(x)),
        remove: (...c) => c.forEach(x => classes.delete(x)),
        toggle: (c, force) => {
          const on = force === undefined ? !classes.has(c) : !!force
          if (on) classes.add(c); else classes.delete(c)
        },
        contains: c => classes.has(c)
      },
      get className() { return [...classes].join(' ') },
      set className(v) { classes.clear(); String(v || '').split(/\s+/).filter(Boolean).forEach(x => classes.add(x)) },
      setAttribute: (k, v) => attrs.set(k, String(v)),
      getAttribute: k => attrs.get(k) ?? null,
      removeAttribute: k => attrs.delete(k),
      append: (...nodes) => {
        for (const n of nodes) {
          if (n == null) continue
          el.children.push(typeof n === 'string' ? { nodeType: 3, textContent: n } : n)
        }
      },
      prepend: (...nodes) => {
        const mapped = nodes.filter(n => n != null).map(n => typeof n === 'string' ? { nodeType: 3, textContent: n } : n)
        el.children.unshift(...mapped)
      },
      replaceChildren: (...nodes) => {
        el.children = []
        el.append(...nodes)
      },
      querySelector: () => null,
      querySelectorAll: () => [],
      scrollIntoView: () => {},
      focus: () => {},
      select: () => {},
      remove: () => {},
      addEventListener: () => {},
      contains: () => false
    }
    return el
  }

  const byId = new Map()
  const $ = id => {
    if (!byId.has(id)) byId.set(id, makeEl('div'))
    return byId.get(id)
  }

  const ctx = {
    URL,
    Date,
    Set,
    Map,
    JSON,
    Number,
    String,
    Array,
    Object,
    RegExp,
    Math,
    isFinite,
    performance: { now: () => 1 },
    document: {
      activeElement: null,
      body: makeEl('body'),
      hasFocus: () => false,
      createElementNS: (_, tag) => makeEl(tag),
      querySelectorAll: () => [],
      execCommand: () => true
    },
    window: { addEventListener: () => {} },
    ResizeObserver: class { observe() {} },
    matchMedia: () => ({ matches: false }),
    $,
    node: (tag, text, cls) => makeEl(tag, text, cls),
    guard: fn => (...args) => fn(...args),
    click: () => {},
    causes: { TIMEOUT: '超时', CANCELLED: '已停止', SERVER: '服务端错误' },
    noteLabels: { accepted: '用户', answer: '答复', attemptFailed: '已中断的片段' },
    stepLabels: { modelIntent: '准备请求', dispatch: '发出请求', settled: '收到回复', attemptFailed: '请求失败', modelInterrupted: '请求已中断' },
    isProjectTool: () => false,
    state: { sources: [], hasTurns: true },
    goMessage: () => {},
    fileList: () => makeEl('div'),
    todoLines: () => makeEl('div'),
    modal: () => {},
    setTimeout: () => 1,
    clearTimeout: () => {}
  }

  vm.runInNewContext(`${renderSrc}\n${projectionSrc}\n${trajectorySrc}\n`, ctx)
  ctx.copyValue = val => { copied.push(val) }
  return { ctx, $, copied }
}

function walkElements(el, out = []) {
  if (!el || typeof el !== 'object') return out
  out.push(el)
  if (Array.isArray(el.children)) {
    for (const c of el.children) walkElements(c, out)
  }
  return out
}

function textOf(el) {
  if (!el) return ''
  if (el.nodeType === 3) return el.textContent || ''
  return (el.textContent || '') + (el.children || []).map(textOf).join('')
}

test('buildTrace projects providerRequestId and providerTraceId across settled, attemptFailed, and modelInterrupted and makes them searchable', () => {
  const { ctx } = loadWorkbenchTrajectory()
  const t0 = '2026-12-26T16:00:00.000Z'
  const t1 = '2026-12-26T16:00:01.000Z'
  const events = [
    { seq: 1, time: t0, item: { kind: 'accepted', task: 'task1', text: '测试' } },
    { seq: 2, time: t0, item: { kind: 'modelIntent', task: 'task1', step: '1/1/s1', model: 'deepseek/deepseek-flash', options: { external: true, label: 'DeepSeek', instruction: 'sys', tools: [] } } },
    { seq: 3, time: t0, item: { kind: 'dispatch', task: 'task1', step: '1/1/s1' } },
    { seq: 4, time: t1, item: { kind: 'attemptFailed', task: 'task1', step: '1/1/s1', code: 'SERVER', providerRequestId: 'ds-req-fail-1', providerTraceId: 'ds-trace-fail-1' } },
    { seq: 5, time: t1, item: { kind: 'modelIntent', task: 'task1', step: '1/2/s2', model: 'deepseek/deepseek-flash', options: { external: true, label: 'DeepSeek', instruction: 'sys', tools: [] } } },
    { seq: 6, time: t1, item: { kind: 'dispatch', task: 'task1', step: '1/2/s2' } },
    { seq: 7, time: t1, item: { kind: 'settled', task: 'task1', step: '1/2/s2', code: 'PROVIDER', usage: { input: 10, output: 5 }, providerRequestId: 'ds-req-ok-2', providerTraceId: 'ds-trace-ok-2' } },
    { seq: 8, time: t1, item: { kind: 'modelIntent', task: 'task1', step: '2/1/s3', model: 'deepseek/deepseek-flash', options: { external: true, label: 'DeepSeek', instruction: 'sys', tools: [] } } },
    { seq: 9, time: t1, item: { kind: 'dispatch', task: 'task1', step: '2/1/s3' } },
    { seq: 10, time: t1, item: { kind: 'modelInterrupted', task: 'task1', step: '2/1/s3', code: 'MODEL_OUTCOME_UNKNOWN', providerRequestId: 'ds-req-int-3' } }
  ]

  const model = ctx.buildTrace(events, {})
  assert.equal(model.requests.length, 3)

  const [r1, r2, r3] = model.requests
  assert.equal(r1.providerRequestId, 'ds-req-fail-1')
  assert.equal(r1.providerTraceId, 'ds-trace-fail-1')
  assert.equal(r2.providerRequestId, 'ds-req-ok-2')
  assert.equal(r2.providerTraceId, 'ds-trace-ok-2')
  assert.equal(r3.providerRequestId, 'ds-req-int-3')
  assert.equal(r3.providerTraceId, undefined)

  // Searchable by request ID and trace ID (case-insensitive)
  assert.ok(ctx.searchable(r1).includes('ds-req-fail-1'))
  assert.ok(ctx.searchable(r1).includes('ds-trace-fail-1'))
  assert.ok(ctx.searchable(r2).includes('ds-req-ok-2'))
  assert.ok(ctx.searchable(r2).includes('ds-trace-ok-2'))
  assert.ok(ctx.searchable(r3).includes('ds-req-int-3'))
  assert.equal(ctx.searchable(r2).includes('ds-req-fail-1'), false)
})

test('inspectRow displays providerRequestId and providerTraceId with one-click copy only when present', () => {
  const { ctx, $, copied } = loadWorkbenchTrajectory()
  const t0 = '2026-12-26T16:00:00.000Z'
  const events = [
    { seq: 1, time: t0, item: { kind: 'accepted', task: 't1', text: '问' } },
    { seq: 2, time: t0, item: { kind: 'modelIntent', task: 't1', step: '1/1/a', model: 'deepseek/deepseek-flash', options: { external: true, label: 'DeepSeek', instruction: 'sys', tools: [] } } },
    { seq: 3, time: t0, item: { kind: 'settled', task: 't1', step: '1/1/a', code: 'PROVIDER', usage: { input: 5, output: 3 }, providerRequestId: 'ds-req-copy-1', providerTraceId: 'ds-trace-copy-2' } },
    { seq: 4, time: t0, item: { kind: 'modelIntent', task: 't1', step: '1/2/b', model: 'practice', options: { external: false, label: '离线练习', instruction: 'sys', tools: [] } } },
    { seq: 5, time: t0, item: { kind: 'settled', task: 't1', step: '1/2/b', code: 'LOCAL_BYTES', usage: { input: 5, output: 3 } } }
  ]

  const model = ctx.buildTrace(events, {})
  ctx.traceModel = model

  // Row with both IDs
  ctx.inspectRow(model.requests[0])
  const body0 = $('detailBody')
  const summaryText0 = textOf(body0)
  assert.ok(summaryText0.includes('提供方请求号'))
  assert.ok(summaryText0.includes('ds-req-copy-1'))
  assert.ok(summaryText0.includes('提供方追踪号'))
  assert.ok(summaryText0.includes('ds-trace-copy-2'))

  const copyButtons = walkElements(body0).filter(e => e.localName === 'button' && e.classList?.contains('copyIdBtn'))
  assert.equal(copyButtons.length, 2)
  assert.equal(copyButtons[0].getAttribute('aria-label'), '复制提供方请求号')
  assert.equal(copyButtons[1].getAttribute('aria-label'), '复制提供方追踪号')
  copyButtons[0].onclick()
  copyButtons[1].onclick()
  assert.deepEqual(copied, ['ds-req-copy-1', 'ds-trace-copy-2'])

  // Row without IDs (practice / incognito / local agent) omits both labels
  ctx.inspectRow(model.requests[1])
  const summaryText1 = textOf($('detailBody'))
  assert.equal(summaryText1.includes('提供方请求号'), false)
  assert.equal(summaryText1.includes('提供方追踪号'), false)
})

test('buildTrace projects skillProposed and skillReviewed events and workbench defines labels for both', () => {
  const { ctx } = loadWorkbenchTrajectory()
  const workbenchSrc = readFileSync(join(root, 'apps/workbench/workbench.js'), 'utf8')
  assert.match(workbenchSrc, /skillProposed:'[^']+',skillReviewed:'[^']+'/)

  const t0 = '2026-12-21T10:00:00Z'
  const events = [
    { seq: 1, time: t0, item: { kind: 'accepted', task: 't1', text: '审查本机技能' } },
    { seq: 2, time: t0, item: { kind: 'skillReviewed', task: 't1', text: '本机技能审查报告', skillReview: {
      total: 3, examined: 3, readCount: 2, partial: false, summary: '发现重复说明。',
      findings: [{ id: 'a'.repeat(64), digest: 'b'.repeat(64), name: 'weekly', tools: ['Codex'], estimatedTokens: 400, repeatedTokens: 80, read: true, action: 'improve', reason: '重复', suggestion: '合并' }]
    } } },
    { seq: 3, time: t0, item: { kind: 'skillProposed', task: 't1', text: '待确认的技能草稿', skillProposal: {
      markdown: '---\nname: weekly-clean\ndescription: 整理周报\n---\n# 周报\n'
    } } }
  ]

  const model = ctx.buildTrace(events, {})
  const reviewed = model.bySeq.get(2)
  const proposed = model.bySeq.get(3)
  assert.ok(reviewed, 'skillReviewed should appear in trajectory rows')
  assert.equal(reviewed.kind, 'context')
  assert.match(reviewed.text, /已看 3\/3 份/)
  assert.match(reviewed.text, /1 条建议/)
  assert.match(reviewed.text, /发现重复说明/)
  assert.ok(proposed, 'skillProposed should appear in trajectory rows')
  assert.equal(proposed.kind, 'decision')
  assert.match(proposed.text, /weekly-clean/)
})
