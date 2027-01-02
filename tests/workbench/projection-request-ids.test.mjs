// D-112 (#302): Offline Node unit tests for trajectory projection, search, and read-only
// inspector rendering/copying of providerRequestId and providerTraceId.
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { test } from 'node:test'
import vm from 'node:vm'
import { buildTrace as buildHostTrace, searchable as hostSearchable } from '../../web/tracepanel.js'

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

test('D-142 / Host tracepanel buildTrace & searchable preserve D-112 request/trace ID parity', () => {
  const t0 = '2027-01-02T07:00:00.000Z'
  const t1 = '2027-01-02T07:00:01.000Z'
  const events = [
    { seq: 1, time: t0, item: { kind: 'accepted', task: 'task1', text: '对照测试' } },
    { seq: 2, time: t0, item: { kind: 'modelIntent', task: 'task1', step: '1/1/s1', model: 'deepseek/deepseek-flash', options: { external: true, label: 'DeepSeek', instruction: 'sys', tools: [] } } },
    { seq: 3, time: t0, item: { kind: 'dispatch', task: 'task1', step: '1/1/s1' } },
    { seq: 4, time: t1, item: { kind: 'settled', task: 'task1', step: '1/1/s1', code: 'PROVIDER', usage: { input: 10, output: 5 }, providerRequestId: 'host-req-1', providerTraceId: 'host-trace-1' } }
  ]
  const model = buildHostTrace(events, {})
  assert.equal(model.requests.length, 1)
  assert.equal(model.requests[0].providerRequestId, 'host-req-1')
  assert.equal(model.requests[0].providerTraceId, 'host-trace-1')
  assert.ok(hostSearchable(model.requests[0]).includes('host-req-1'))
  assert.ok(hostSearchable(model.requests[0]).includes('host-trace-1'))
})

// D-142. The Host panel carries its own copy of the projection, because a trusted page cannot load the sandboxed
// script. These two tests fail as soon as one copy changes alone.
function literal(file, name, scope = {}) {
  const text = readFileSync(join(root, file), 'utf8')
  const found = text.match(new RegExp(`^const ${name} ?= ?(\\{[\\s\\S]*?\\})$`, 'm'))
  assert.ok(found, `${file} has no ${name}`)
  return new Function(...Object.keys(scope), `return ${found[1]}`)(...Object.values(scope))
}
const labels = {
  causes: literal('apps/workbench/workbench.js', 'causes'),
  noteLabels: literal('apps/workbench/workbench.js', 'noteLabels'),
  stepLabels: literal('apps/workbench/workbench.js', 'stepLabels')
}

test('D-142 / both trace views use the same wording', () => {
  for (const [theirs, file, ours] of [['CAUSES', 'workbench', 'causes'], ['NOTE_LABELS', 'workbench', 'noteLabels'],
    ['STEP_LABELS', 'workbench', 'stepLabels'], ['KIND_NAMES', 'projection', 'kindNames'],
    ['EFFECT_STATES', 'projection', 'effectStates'], ['MISSING_OUTPUT_REASONS', 'project', 'missingOutputReasons']])
    assert.deepEqual(literal('web/tracepanel.js', theirs), literal(`apps/workbench/${file}.js`, ours), ours)
})

test('D-142 / both trace views project every recorded event kind alike', () => {
  const icons = readFileSync(join(root, 'apps/workbench/project.js'), 'utf8').match(/^const projectIcons ?= ?(\{[\s\S]*?\})$/m)[1]
  const isProjectTool = name => Object.hasOwn(new Function(`return ${icons}`)(), name)
  const source = readFileSync(join(root, 'apps/workbench/projection.js'), 'utf8')
  const scope = { ...labels, isProjectTool }
  const sandboxed = new Function(...Object.keys(scope), `${source}\nreturn {buildTrace,searchable}`)(...Object.values(scope))

  const events = []
  const add = (kind, data = {}) => events.push({ seq: events.length + 1,
    time: new Date(Date.UTC(2027, 0, 2, 7, 0, events.length)).toISOString(), item: { kind, task: 't1', ...data } })
  const usage = { input: 120, output: 30, reasoning: 4, cacheRead: 20, write5m: 0, write1h: 0 }
  const request = (step, data = {}) => {
    add('modelIntent', { step, model: 'deepseek/deepseek-v4', options: { external: true, label: 'DeepSeek', instruction: 'sys ' + step[0], tools: [], ...data } })
    add('dispatch', { step })
  }
  add('accepted', { text: '第一轮', sources: [{ id: 's1', name: '材料.md' }],
    runtimeContext: { at: '2027-01-02T15:00:00.5+08:00', zone: 'Asia/Shanghai', platform: 'macOS', gapMinutes: 3 } })
  for (const code of ['SERVER', 'MODEL_NOT_STARTED', 'MODEL_OUTCOME_UNKNOWN', 'CANCELLED']) {
    request('1/' + code + '/a')
    add(code === 'SERVER' ? 'attemptFailed' : 'modelInterrupted', { step: '1/' + code + '/a', code, detail: '说明', usage })
    add('retry', { step: '1/' + code + '/a', text: '重试', code: 'OVERFLOW_COMPACT_RETRY' })
  }
  request('2/1/b')
  add('settled', { step: '2/1/b', code: 'PROVIDER', usage, timing: { elapsedMs: 300, firstTextMs: 80 }, providerRequestId: 'r', providerTraceId: 't' })
  const names = ['find_files', 'search_text', 'read_file', 'read_tool_output', 'write_file', 'edit_file', 'run_command', 'update_todos',
    'typeset_manuscript', 'ui_guide', 'draw_ui', 'run_liupei_harness', 'analyze_dependencies', 'read_material', 'web_search']
  names.forEach((code, i) => {
    const step = '2/1/b/' + i + '/' + code
    add('tool', { step, code, text: '调用 ' + code, sources: [{ id: 's1', name: '材料.md' }] })
    add('toolStarted', { step })
    if (i % 3 < 2) add('toolResult', { step, text: '结果', code: i % 3 ? 'TOOL_FAILED' : undefined })
    else add('toolInterrupted', { step, code: i % 2 ? 'TOOL_NOT_STARTED' : 'OTHER' })
  })
  add('toolResult', { step: '9/9/z/0/lost' })
  for (const state of ['review', 'approved', 'prepared', 'issuing', 'published', 'rejected', 'expired', 'notExecuted', 'unknown'])
    add('receipt', { step: '2/1/b', document: { id: 'd-' + state, state, target: '稿.md', before: 'a', after: 'b', format: 'md' } })
  add('steerAccepted', { request: 'q1', text: '插话' })
  add('steerDelivered', { request: 'q1', step: '2/1/b' })
  add('steerAccepted', { request: 'q2', text: '又一句' })
  add('steerNotDelivered', { request: 'q2', code: 'STOPPED' })
  request('3/1/c')
  add('answer', { step: '3/1/c', text: '答复', phase: 'completed' })
  add('rating', { references: [events.length], text: 'up' })
  // Every kind either view names, with the fields any branch reads. A new label joins the comparison by itself.
  add('accepted', { task: 't2', text: '第二轮' })
  const kinds = new Set([...Object.keys(labels.stepLabels), ...Object.keys(labels.noteLabels),
    ...[...source.matchAll(/k===?'(\w+)'/g)].map(m => m[1])])
  for (const kind of kinds) if (kind !== 'accepted')
    for (const code of [undefined, 'FAILED', 'TOOL_FAILED', 'SOURCE_SWITCH'])
      add(kind, { task: 't2', step: '1/1/' + kind, code, text: code && '文字 ' + kind, model: 'm', usage, references: [1], options: { label: 'L', external: false },
        hostVerify: { command: 'make test' }, workspaceDiff: { gitAvailable: !code, changedPaths: ['a'] },
        resourceWriteCard: code ? undefined : { appName: '拾页', containerName: '本', afterTitle: '题', itemId: 'i', proposer: 'p', decision: 'd' } })

  for (const state of [{}, { busy: true, stream: '流式', attempt: '1/1/modelIntent' }, { orphan: true }]) {
    const ours = sandboxed.buildTrace(events, state), theirs = buildHostTrace(events, state)
    assert.ok(ours.rows.length > 100)
    assert.deepEqual(theirs, ours)
    assert.deepEqual(theirs.rows.map(hostSearchable), ours.rows.map(sandboxed.searchable))
  }
})
